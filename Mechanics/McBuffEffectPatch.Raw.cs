using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Stellar.RaidManager;

// McBuffEffectPatch — Mechanic Recorder RAW buff dump (Developer Mode → Recorder only; `RecRaw` is null otherwise, so a
// normal player pays one null check per buff proto). Purpose (Barren Courtyard 6615, mechanic 7 near/far chains): buff
// 884608 "接受参数和目标连线" (receives a parameter + draws a line to the target) chains clone → puddle 1 → 2 → 3 → 4, and
// the next-link target is most likely a PARAMETER of the buff — in BuffInfo.LogicEffect or the BuffEffect payload. The
// normal buff_add line keeps only the decoded PlayEffect ids + Linking targets, so this writes EVERYTHING the proto
// carries, once per distinct payload:
//   buff_raw {via, u, bu, id, kind: "info"|"effect", type, f:{scalar props + one nested level}, logic:[{t, hex, pb}]}
//     via   = which prefix saw it (OnAddBuff / OnBuffEffectSync / parseBuff/…); type = BuffEffect event type (-1 = info)
//     f     = every scalar property of the BuffInfo / BuffEffect (IL2CPP fields surface as PROPERTIES), message-typed
//             properties one level deep (FightSourceInfo …), other repeated fields as counts / scalar items
//     logic = every LogicEffect entry: EffectType, RawData as hex, and a GENERIC protobuf field walk of it
//             (pb: [[field, wire, value]…] — varints as numbers, length-delimited as hex) so any parameter shape shows
// Recorded when the buff id is in RawWatch (884608 chains, 884659 Void Mark) or the proto carries "extra parameters":
// a LogicEffect entry that is not a plain PlayEffect / StopAll / AddBuff / BuffChange, or a Customize event (1002).
// De-duplicated by (host, buff uuid, event, payload hash). Runs inside the buff PREFIXES (pooled protos — read now, keep
// nothing); reflection here is PropertyInfo.GetValue (boxing) — acceptable for a dev-only, filtered, de-duplicated path.
internal static partial class McBuffEffectPatch
{
    /// <summary>Recorder sink: receives the JSON body of one buff_raw line (starts with ','), null = not recording.</summary>
    public static Action<string>? RecRaw;
    public static readonly HashSet<int> RawWatch = new() { 884608, 884659 };

    private static readonly HashSet<long> _rawSeen = new();
    private static readonly Dictionary<Type, PropertyInfo[]> _rawProps = new();
    private const int RawMaxBytes = 512;                  // hex cap per RawData entry (AddBuff payloads can be large)

    private static void RawRecord(string via, long host, int buff, int baseId, int evType, object proto, object? logic)
    {
        var sink = RecRaw;
        if (sink == null) return;
        try
        {
            if (baseId == 0) baseId = InnerBaseId(logic);
            if (baseId == 0) baseId = BaseIdOf?.Invoke(host, buff) ?? 0;
            int n = logic != null ? Count(logic) : 0;
            bool extra = evType == EventCustomize;
            long hash = ((host >> 16) * 31 + buff) * 31 + evType;
            var raws = new byte[n][];
            var types = new int[n];
            for (int i = 0; i < n; i++)
            {
                var li = At(logic!, i);
                if (li == null) continue;
                int et = types[i] = PInt(li, "EffectType");
                if (et != LogicPlayEffect && et != LogicStopAll && et != LogicAddBuff && et != LogicBuffChange) extra = true;
                var raw = raws[i] = Bytes(Prop(li, "RawData")) ?? Array.Empty<byte>();
                hash = hash * 1_000_003L + et;
                foreach (byte b in raw) hash = hash * 131 + b;
            }
            if (!extra && !RawWatch.Contains(baseId)) return;
            if (_rawSeen.Count > 4096) _rawSeen.Clear();
            if (!_rawSeen.Add(hash)) return;

            var sb = new StringBuilder(256);
            sb.Append(",\"via\":\"").Append(via).Append("\",\"u\":").Append(host).Append(",\"bu\":").Append(buff)
              .Append(",\"id\":").Append(baseId).Append(",\"kind\":\"").Append(evType < 0 ? "info" : "effect")
              .Append("\",\"type\":").Append(evType).Append(",\"f\":{");
            RawProps(sb, proto, 0);
            sb.Append("},\"logic\":[");
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(',');
                var raw = raws[i] ?? Array.Empty<byte>();
                sb.Append("{\"t\":").Append(types[i]).Append(",\"hex\":\"");
                Hex(sb, raw);
                sb.Append("\",\"pb\":");
                RawPb(sb, raw, 0);
                sb.Append('}');
            }
            sb.Append(']');
            sink(sb.ToString());
        }
        catch (Exception ex) { LogOnce("raw dump", ex); }
    }

    // Scalar properties of a proto object as "name":value pairs; message-typed properties one level deep.
    private static void RawProps(StringBuilder sb, object o, int depth)
    {
        var t = o.GetType();
        if (!_rawProps.TryGetValue(t, out var props))
            _rawProps[t] = props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        bool first = true;
        foreach (var p in props)
        {
            if (p.GetIndexParameters().Length > 0 || p.Name is "Parser" or "Descriptor" or "LogicEffect" or "Pointer"
                || p.Name.StartsWith("ObjectClass", StringComparison.Ordinal) || p.Name == "WasCollected") continue;
            object? v;
            try { v = p.GetValue(o); } catch { continue; }
            if (v == null) continue;
            var vt = v.GetType();
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(p.Name).Append("\":");
            if (vt.IsEnum) sb.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture));
            else if (v is bool bo) sb.Append(bo ? "true" : "false");
            else if (v is float or double) sb.Append(Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("0.####", CultureInfo.InvariantCulture));
            else if (vt.IsPrimitive) sb.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture));
            else if (v is string s) { sb.Append('"'); foreach (char c in s) sb.Append(c is '"' or '\\' ? '_' : c < 0x20 ? ' ' : c); sb.Append('"'); }
            else if (vt.GetProperty("Count") != null && vt.GetProperty("Item") != null)
            {
                int c = Count(v);
                sb.Append('[');
                for (int i = 0; i < c && i < 16; i++)
                {
                    if (i > 0) sb.Append(',');
                    var it = At(v, i);
                    if (it == null) sb.Append("null");
                    else if (it.GetType().IsPrimitive) sb.Append(Convert.ToInt64(it, CultureInfo.InvariantCulture));
                    else if (depth < 1) { sb.Append('{'); RawProps(sb, it, depth + 1); sb.Append('}'); }
                    else sb.Append("\"…\"");
                }
                sb.Append(']');
            }
            else if (vt.Name.Contains("ByteString") && Bytes(v) is { } bytes) { sb.Append('"'); Hex(sb, bytes); sb.Append('"'); }
            else if (depth < 1) { sb.Append('{'); RawProps(sb, v, depth + 1); sb.Append('}'); }
            else sb.Append("\"…\"");
        }
    }

    // Generic protobuf walk: [[field, wire, value], …] — varint = number, fixed64/fixed32 = number, length-delimited =
    // hex (and, one level deep, its own walk when it parses as a message). Malformed → "bad".
    private static void RawPb(StringBuilder sb, byte[] b, int depth)
    {
        int start = sb.Length, i = 0;
        sb.Append('[');
        bool first = true;
        while (i < b.Length)
        {
            if (!Varint(b, ref i, out ulong tag) || (tag >> 3) == 0) { sb.Length = start; sb.Append("\"bad\""); return; }
            int field = (int)(tag >> 3), wt = (int)(tag & 7);
            if (!first) sb.Append(',');
            first = false;
            sb.Append('[').Append(field).Append(',').Append(wt).Append(',');
            switch (wt)
            {
                case 0:
                    if (!Varint(b, ref i, out ulong v)) { sb.Length = start; sb.Append("\"bad\""); return; }
                    sb.Append((long)v);
                    break;
                case 1:
                    if (i + 8 > b.Length) { sb.Length = start; sb.Append("\"bad\""); return; }
                    sb.Append(BitConverter.ToInt64(b, i)); i += 8;
                    break;
                case 5:
                    if (i + 4 > b.Length) { sb.Length = start; sb.Append("\"bad\""); return; }
                    sb.Append(BitConverter.ToInt32(b, i)); i += 4;
                    break;
                case 2:
                    if (!Varint(b, ref i, out ulong len) || len > (ulong)(b.Length - i)) { sb.Length = start; sb.Append("\"bad\""); return; }
                    var sub = new byte[(int)len];
                    Array.Copy(b, i, sub, 0, sub.Length);
                    i += sub.Length;
                    sb.Append("{\"hex\":\""); Hex(sb, sub); sb.Append('"');
                    if (depth < 1 && sub.Length > 0) { sb.Append(",\"pb\":"); RawPb(sb, sub, depth + 1); }
                    sb.Append('}');
                    break;
                default:
                    sb.Length = start; sb.Append("\"bad\""); return;
            }
            sb.Append(']');
        }
        sb.Append(']');
    }

    private static void Hex(StringBuilder sb, byte[] b)
    {
        const string digits = "0123456789abcdef";
        int n = Math.Min(b.Length, RawMaxBytes);
        for (int i = 0; i < n; i++) sb.Append(digits[b[i] >> 4]).Append(digits[b[i] & 15]);
        if (b.Length > n) sb.Append("..");
    }
}
