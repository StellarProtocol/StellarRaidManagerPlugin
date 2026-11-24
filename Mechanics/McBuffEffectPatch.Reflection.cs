using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace Stellar.RaidManager;

// McBuffEffectPatch — the reflection side (split out of McBuffEffectPatch.cs, 500-LoC cap): compiled property getters
// for the pooled buff protobufs, the RepeatedField walk, ByteString → bytes and the BuffComp host uuid.
internal static partial class McBuffEffectPatch
{
    // ── Reflection helpers (IL2CPP fields surface as properties; RepeatedField isn't IEnumerable to us) ─────
    // These run inside the buff prefixes, which are hot in raids. PropertyInfo.GetValue / MethodInfo.Invoke allocate an
    // object[] and box every value per call (Plugin-Performance-Rules.md §2), so each (type, member) is bound ONCE into a
    // compiled delegate; integral/enum members get an unboxed long getter. If binding throws, the reflection call is
    // kept as the fallback (same result, just slower). Install() pre-binds the known proto types so the Expression
    // compiles happen on scene entry, not on the first buff mid-fight.
    private sealed class Acc
    {
        public Func<object, object?>?      Obj;   // reference-typed property, or ByteString.ToByteArray()
        public Func<object, long>?         Num;   // integral / enum property, widened to long, no box
        public Func<object, int, object?>? Item;  // RepeatedField indexer
    }
    private const string ToBytes = "ToByteArray()", Indexer = "[]";
    private const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Dictionary<(Type, string), Acc?> _acc = new();

    private static Acc? Get(Type t, string name)
    {
        if (!_acc.TryGetValue((t, name), out var a)) _acc[(t, name)] = a = Bind(t, name);
        return a;
    }

    private static Acc? Bind(Type t, string name)
    {
        if (name == ToBytes)
        {
            var m = t.GetMethod("ToByteArray", Type.EmptyTypes);
            if (m == null) return null;
            try
            {
                var p = Expression.Parameter(typeof(object));
                return new Acc { Obj = Expression.Lambda<Func<object, object?>>(
                    Expression.Convert(Expression.Call(Expression.Convert(p, t), m), typeof(object)), p).Compile() };
            }
            catch { return new Acc { Obj = o => m.Invoke(o, null) }; }
        }
        if (name == Indexer)
        {
            var pi = t.GetProperty("Item");                     // same lookup the reflection path always used
            if (pi == null) return null;
            try
            {
                var p = Expression.Parameter(typeof(object)); var i = Expression.Parameter(typeof(int));
                return new Acc { Item = Expression.Lambda<Func<object, int, object?>>(
                    Expression.Convert(Expression.Property(Expression.Convert(p, t), pi, i), typeof(object)), p, i).Compile() };
            }
            catch { return new Acc { Item = (o, i) => pi.GetValue(o, new object[] { i }) }; }
        }
        var prop = t.GetProperty(name, Inst);
        return prop == null ? null : BindProp(t, prop);
    }

    // Widening to long is exact for these types, so PInt/PLong return what Convert.ToInt32/64 on the boxed value did
    // (ulong is excluded — it could wrap — and stays on the boxed path).
    private static bool IsNum(Type pt)
    {
        if (pt.IsEnum) pt = Enum.GetUnderlyingType(pt);
        return pt == typeof(int) || pt == typeof(long) || pt == typeof(uint) || pt == typeof(short)
            || pt == typeof(ushort) || pt == typeof(byte) || pt == typeof(sbyte);
    }

    private static Acc BindProp(Type t, PropertyInfo pi)
    {
        try
        {
            var p = Expression.Parameter(typeof(object));
            var get = Expression.Property(Expression.Convert(p, t), pi);
            return IsNum(pi.PropertyType)
                ? new Acc { Num = Expression.Lambda<Func<object, long>>(Expression.Convert(get, typeof(long)), p).Compile() }
                : new Acc { Obj = Expression.Lambda<Func<object, object?>>(Expression.Convert(get, typeof(object)), p).Compile() };
        }
        catch { return new Acc { Obj = o => pi.GetValue(o) }; }
    }

    private static object? Prop(object o, string name)
    {
        var a = Get(o.GetType(), name);
        return a == null ? null : a.Obj != null ? a.Obj(o) : a.Num != null ? a.Num(o) : null;
    }
    private static int PInt(object o, string name)
    {
        var a = Get(o.GetType(), name);
        if (a?.Num == null) return Int(a?.Obj?.Invoke(o));
        long v = a.Num(o);
        return v is >= int.MinValue and <= int.MaxValue ? (int)v : 0;   // Convert.ToInt32 overflow → caught → 0
    }
    private static long PLong(object o, string name)
    {
        var a = Get(o.GetType(), name);
        return a?.Num != null ? a.Num(o) : Long(a?.Obj?.Invoke(o));
    }

    private static int     Count(object list)     => PInt(list, "Count");
    private static object? At(object list, int i) => Get(list.GetType(), Indexer)?.Item?.Invoke(list, i);

    // Pre-binds every member the hooks read, walking from the patched methods' parameter types into the nested proto
    // types (LogicEffect / BuffInfos / BuffEffects lists → their element type → RawData ByteString).
    private static readonly string[] _scalars = { "Count", "HostUuid", "BuffUuid", "BaseId", "Type", "Uuid", "EffectType" };
    private static readonly string[] _nested  = { "LogicEffect", "BuffInfos", "BuffEffects" };
    private static void Warm(Type? t, int depth = 0)
    {
        if (t == null || depth > 4 || t.IsValueType || _acc.ContainsKey((t, "Count"))) return;
        try
        {
            foreach (var m in _scalars) Get(t, m);
            if (Get(t, Indexer) != null) Warm(t.GetProperty("Item")?.PropertyType, depth + 1);
            foreach (var m in _nested)
                if (t.GetProperty(m, Inst) is { } pi) { Get(t, m); Warm(pi.PropertyType, depth + 1); }
            if (t.GetProperty("RawData", Inst) is { } raw) { Get(t, "RawData"); Get(raw.PropertyType, ToBytes); }
        }
        catch (Exception ex) { LogOnce("warm " + t.Name, ex); }
    }

    // ByteString → bytes via its own ToByteArray() (dump.cs: `public byte[] ToByteArray()`; the interop surfaces an
    // Il2CppStructArray<byte>). Never enumerate/index it element by element: Length / this[i] / CopyTo cost ~5 native
    // calls PER BYTE (Plugin-Performance-Rules.md §3). AsSpan() reads the length once and views the native buffer, so
    // ToArray() is one memcpy — byte-identical to the old per-element copy.
    private static byte[]? Bytes(object? bs)
    {
        if (bs == null) return null;
        var arr = Get(bs.GetType(), ToBytes)?.Obj?.Invoke(bs);
        if (arr is Il2CppStructArray<byte> sa) return sa.AsSpan().ToArray();
        if (arr is byte[] b) return b;
        if (arr is IEnumerable<byte> e) return new List<byte>(e).ToArray();
        if (arr is IEnumerable ne) { var l = new List<byte>(); foreach (var x in ne) l.Add(Convert.ToByte(x)); return l.ToArray(); }
        return null;
    }

    private static int  Int(object? o)  { try { return o == null ? 0 : Convert.ToInt32(o); } catch { return 0; } }
    private static long Long(object? o) { try { return o == null ? 0 : Convert.ToInt64(o); } catch { return 0; } }

    // BuffComp → ZComponent.Host (ZEntity) → Uuid (base-walk; mirrors TargetLens BuffTrackPatch.GetHostEntityUuid).
    private static Acc? _accHost, _accHostUuid;
    private static bool _hostResolved;
    private static long HostUuid(object comp)
    {
        if (!_hostResolved)
        {
            _hostResolved = true;
            PropertyInfo? piHost = null;
            for (var cur = comp.GetType(); cur != null && piHost == null; cur = cur.BaseType)
                piHost = cur.GetProperty("Host", Inst);
            var piUuid = piHost?.PropertyType.GetProperty("Uuid", BindingFlags.Public | BindingFlags.Instance);
            if (piHost != null) _accHost = BindProp(comp.GetType(), piHost);
            if (piUuid != null) _accHostUuid = BindProp(piHost!.PropertyType, piUuid);
        }
        try
        {
            var h = _accHost?.Obj?.Invoke(comp);
            if (h == null || _accHostUuid == null) return 0;
            return _accHostUuid.Num != null ? _accHostUuid.Num(h) : Long(_accHostUuid.Obj?.Invoke(h));
        }
        catch { return 0; }
    }
}
