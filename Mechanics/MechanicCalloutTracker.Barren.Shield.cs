using System;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Barren Courtyard boss SHIELD for the Hruga's Shadow row (approved barren-hruga-shadow-APPROVED.html "Boss shield · n%").
// Monster-Shield-Tracking.md: the shield is the REPEATED attr AttrShieldList = 60050 — RepeatedField<Zproto.ShieldInfo>
// (STRUCT: Uuid / ShieldType / Value / InitialValue / MaxValue), NOT a scalar like HP. ZEntity.GetLuaAttr hands back a bare
// IAttr interface proxy that managed reflection can't see into, so the read is the KB's in-game-validated technique 1
// (TargetLens TargetInfoTracker.ShieldRead.cs): close the open GetAttr<T> def (recovered from our GetAttr<long>) over the
// interop RepeatedField<ShieldInfo> → the concrete list, then Count + get_Item, Σ Value. Never GetAttr<object> (no IL2CPP
// class → throws / crashed the game once). Techniques 2/3 (native get_Value / value_ field) are NOT ported: if technique 1
// fails here the row simply shows no % (ShieldOk false) — reported in the dev log once.
// Cost: only while BarrenCourtyard.WantShield (the post-hit part of the phase), ≤ 2 Hz, one boss. The reflection calls reuse
// their argument arrays; the Count / item / member reads still box a few values per read — accepted at 2 Hz for one phase.
internal sealed partial class MechanicCalloutTracker
{
    private const int AttrShieldList = 60050;
    private bool        _shResolved, _shFailed, _shLogged;
    private MethodInfo? _miGetAttrShield;
    private object[]?   _shArgs;                              // { boxed EAttrType 60050, true } — reused
    private readonly object[] _shItemArg = new object[1];
    private PropertyInfo? _shCount;
    private MethodInfo?   _shItem;
    private Type?         _shListType, _shElemType;
    private PropertyInfo? _shValP;
    private FieldInfo?    _shValF;
    private long _shNext;

    private void ResetBarrenShield() { _shNext = 0; _bcIn.ShieldOk = false; _bcIn.ShieldCur = 0; }

    private void ReadBarrenShield(long now, long bossUuid)
    {
        if (!_bc.WantShield) { _bcIn.ShieldCur = 0; return; }   // no stale value from the last phase
        if (bossUuid == 0 || _shFailed) return;
        if (now < _shNext) return;
        _shNext = now + BarrenCourtyard.ShieldReadMs;
        if (!_shResolved) ResolveShield();
        if (_miGetAttrShield == null || _shArgs == null) return;
        var ent = GetEntity(bossUuid);
        if (ent == null) return;
        try
        {
            var list = _miGetAttrShield.Invoke(ent, _shArgs);
            long sum = 0;
            int n = 0;
            if (list != null && ResolveShieldList(list.GetType()) && _shCount!.GetValue(list) is int c)
            {
                n = c;
                for (int i = 0; i < n; i++)
                {
                    _shItemArg[0] = i;
                    var it = _shItem!.Invoke(list, _shItemArg);
                    if (it != null) sum += ShieldValue(it);
                }
            }
            _bcIn.ShieldOk = true;
            _bcIn.ShieldCur = sum;
            if (!_shLogged && McDiag.Logs && n > 0)
            {
                _shLogged = true;
                McDiag.Info($"[MechBarren] boss shield read ok: {n} entr{(n == 1 ? "y" : "ies")}, Σ value {sum}");
            }
        }
        catch (Exception ex)
        {
            _shFailed = true;
            _bcIn.ShieldOk = false;
            if (McDiag.Logs) McDiag.Info($"[MechBarren] boss shield read failed ({ex.InnerException?.Message ?? ex.Message}) — row without %");
        }
    }

    private void ResolveShield()
    {
        _shResolved = true;
        try
        {
            var info = StellarInterop.FindType("Zproto.ShieldInfo");
            var open = StellarInterop.FindType("Google.Protobuf.Collections.RepeatedField`1");
            var closed = info != null && open != null ? open.MakeGenericType(info) : null;
            if (closed != null && _miGetAttrLong != null)
                _miGetAttrShield = _miGetAttrLong.GetGenericMethodDefinition().MakeGenericMethod(closed);
            var enumType = _boxAttrHp?.GetType();
            if (enumType != null) _shArgs = new object[] { Enum.ToObject(enumType, AttrShieldList), true };
            _shElemType = info;
        }
        catch (Exception ex)
        {
            if (McDiag.Logs) McDiag.Info($"[MechBarren] shield interop: {ex.InnerException?.Message ?? ex.Message}");
        }
        if (_miGetAttrShield == null || _shArgs == null) _shFailed = true;
        if (McDiag.Logs) McDiag.Info($"[MechBarren] shield interop getAttr={_miGetAttrShield != null} attrBox={_shArgs != null}");
    }

    private bool ResolveShieldList(Type t)
    {
        if (t == _shListType) return _shCount != null && _shItem != null;
        _shListType = t;
        const BindingFlags inst = BindingFlags.Public | BindingFlags.Instance;
        _shCount = t.GetProperty("Count", inst);
        _shItem = null;
        foreach (var m in t.GetMethods(inst))
            if (m.Name == "get_Item" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(int)) { _shItem = m; break; }
        return _shCount != null && _shItem != null;
    }

    // ShieldInfo is a STRUCT: Il2CppInterop may surface Value as a property or a field → resolve both once per element type.
    private long ShieldValue(object it)
    {
        var t = it.GetType();
        if (t != _shElemType || (_shValP == null && _shValF == null))
        {
            _shElemType = t;
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            _shValP = t.GetProperty("Value", any);
            _shValF = _shValP == null ? t.GetField("Value", any) : null;
        }
        object? v = _shValP != null ? _shValP.GetValue(it) : _shValF?.GetValue(it);
        return v is long l ? l : v != null ? Convert.ToInt64(v) : 0;
    }
}
