using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — Debuff effects: buff MATERIALS on the replay models (e.g. the golden Twilight's Edge Phantoms) ──
//
// The Phantoms' gold look is not in MonsterTable / ModelTable (ModelTable 33921 ModelEffect "", prefab 130151 = the plain
// soldier armour shared with NPCs) — the game applies it at runtime from a buff's show data. A buff's show-data core
// (Debuffs.Show.cs RpDbBind: ZBattleDataMgr.TryGetShowDataCore(id, EBuff)) → TryGetShowDataList(0, EShowDataAssetType.
// EMaterial = 4) → each item TryCast to Panda.ZGame.MaterialData → .Share = MaterialDataShare (dump.cs 1491569):
// materialType (EShowMaterialType, 1496399), changedMatId (a MaterialPriorityTable row, e.g. 1011 "金色士兵" golden soldier),
// colour / colour2 / ghostColor / rimColor / fresnelColor, power. Resolved once per buff id (hit or miss cached), every
// entry logged once.
// Applied (explicit, Rule 12 — only what the data says, no guessing by monster id): EChangeMat (4) with changedMatId > 0 →
// ZModel.SetLuaIntAttr(EAttrModelType.EModelMatId = 1330, id) (dump.cs 262491, plain int, [ForceToLua]; the model's
// MaterialModelComp.SwitchMat). Back to normal: SetLuaIntAttr(1330, 0) — UNVERIFIED that 0 = MaterialModelComp.ResetMat
// (logged once per session). Every other material type is logged only (we decide after seeing the values).
// Several material buffs on one model at once → the one with the latest start wins (records are walked in start order).
// Lifetime: state-based at 10 Hz from RpDebuffsTick (same gates as the effects: "Debuff effects" chip, model out + placed);
// a model leaving every window, a seek out of the range, the chip OFF, Unload / scene change / Developer Mode off
// (RpDebuffsClear) and a model about to be recycled (RpDbDropModel) all reset it. Writes only on change, ≤ RpDbMatPerTick.
// Performance (§7): the walk is int compares + one Dictionary<int,…> lookup per covering record; the live set is a fixed
// array searched linearly (≤ RpDbMatMax); the setter is a delegate bound once; nothing allocates per tick.
public sealed partial class Plugin
{
    private const int RpDbMatMax = 32, RpDbMatPerTick = 8, RpDbMatResolvePerTick = 4;
    private const int RpMatChange = 4, RpAttrModelMatId = 1330;        // EShowMaterialType.EChangeMat / EAttrModelType.EModelMatId

    private struct RpDbMatLive { public object? Model; public int Applied, Want, Rec; }
    private readonly RpDbMatLive[] _rpDbMatLive = new RpDbMatLive[RpDbMatMax];
    private int _rpDbMatCount;
    private readonly Dictionary<int, int> _rpDbMatDefs = new();      // buff id → mat id to apply (0 = nothing to apply)
    private readonly HashSet<int> _rpDbMatApplyLogged = new();
    private bool _rpDbMatResetLogged, _rpDbMatCapLogged;

    // Called from RpDebuffsTick after its gates passed (same 10 Hz pass).
    private void RpDbMatTick()
    {
        if (!RpDbMatBind()) return;
        for (int i = 0; i < _rpDbMatCount; i++) _rpDbMatLive[i].Want = 0;
        int t = (int)_rpT, resolved = 0;
        var recs = _rp!.Debuffs;
        for (int k = 0; k < _rpDbRec.Length; k++)
        {
            ref readonly var r = ref recs[_rpDbRec[k]];
            if (r.Start > t) break;                                // start order: later starts overwrite → latest wins
            if (t >= r.End) continue;
            if (!_rpDbMatDefs.TryGetValue(r.Id, out int mat))
            {
                if (resolved >= RpDbMatResolvePerTick) continue;   // next tick
                mat = RpDbMatResolve(r.Id);
                resolved++;
            }
            if (mat <= 0) continue;
            object? model = RpDbModel(_rpDbWho[k]);
            if (model == null) continue;
            int at = RpDbMatFind(model);
            if (at < 0)
            {
                if (_rpDbMatCount >= RpDbMatMax)
                {
                    if (!_rpDbMatCapLogged) { _rpDbMatCapLogged = true; _services.Log.Info($"[MechReplay] buff materials: {RpDbMatMax} models at once — the rest wait"); }
                    continue;
                }
                at = _rpDbMatCount++;
                _rpDbMatLive[at] = new RpDbMatLive { Model = model };
            }
            _rpDbMatLive[at].Want = mat;
            _rpDbMatLive[at].Rec = k;
        }
        int writes = 0;
        for (int i = _rpDbMatCount - 1; i >= 0; i--)
        {
            ref var e = ref _rpDbMatLive[i];
            if (e.Want == e.Applied)
            {
                if (e.Want == 0) RpDbMatRemoveAt(i);
                continue;
            }
            if (writes >= RpDbMatPerTick) continue;                // next tick
            writes++;
            if (!RpDbMatSet(e.Model!, e.Want)) { RpDbMatRemoveAt(i); continue; }
            if (e.Want != 0 && _rpDbMatApplyLogged.Add(recs[_rpDbRec[e.Rec]].Id))
                _services.Log.Info($"[MechReplay] buff {recs[_rpDbRec[e.Rec]].Id}: material {e.Want} applied on {RpDbWhoName(e.Rec)}");
            if (e.Want == 0 && !_rpDbMatResetLogged)
            {
                _rpDbMatResetLogged = true;
                _services.Log.Info($"[MechReplay] buff materials: reset with EModelMatId 0 (was {e.Applied}) — check the model looks normal again");
            }
            e.Applied = e.Want;
            if (e.Applied == 0) RpDbMatRemoveAt(i);
        }
    }

    private int RpDbMatFind(object model)
    {
        for (int i = 0; i < _rpDbMatCount; i++) if (ReferenceEquals(_rpDbMatLive[i].Model, model)) return i;
        return -1;
    }

    private void RpDbMatRemoveAt(int i)
    {
        _rpDbMatLive[i] = _rpDbMatLive[--_rpDbMatCount];
        _rpDbMatLive[_rpDbMatCount] = default;
    }

    /// <summary>Every model back to its own material (RpDebuffsClear: Unload, chip OFF, gates off). Cheap when empty.</summary>
    private void RpDbMatClear()
    {
        for (int i = 0; i < _rpDbMatCount; i++)
            if (_rpDbMatLive[i].Applied != 0) RpDbMatSet(_rpDbMatLive[i].Model!, 0);
        Array.Clear(_rpDbMatLive);
        _rpDbMatCount = 0;
    }

    /// <summary>A model is about to be recycled (RpDbDropModel): reset first so the pooled model isn't returned golden.</summary>
    private void RpDbMatDropModel(object model)
    {
        int at = _rpDbMatCount > 0 ? RpDbMatFind(model) : -1;
        if (at < 0) return;
        if (_rpDbMatLive[at].Applied != 0) RpDbMatSet(model, 0);
        RpDbMatRemoveAt(at);
    }

    private bool RpDbMatSet(object model, int matId)
    {
        try
        {
            if (!_rpMatModelT!.IsInstanceOfType(model))
            {
                if (model is not Il2CppObjectBase o || _rpMatModelCast!.Invoke(o, null) is not { } m) return false;
                model = m;
            }
            _rpMatSet!(model, matId);
            return true;
        }
        catch (Exception ex)
        {
            if (!_rpDbMatSetFailLogged) { _rpDbMatSetFailLogged = true; _services.Log.Warning($"[MechReplay] buff materials: SetLuaIntAttr(EModelMatId, {matId}) failed: {ex.InnerException?.Message ?? ex.Message}"); }
            return false;
        }
    }
    private bool _rpDbMatSetFailLogged;

    // ── resolve (cold, once per buff id per session) ───────────────────────────────────────────────────────────────
    private int RpDbMatResolve(int buffId)
    {
        int apply = 0;
        try { apply = RpDbMatRead(buffId); }
        catch (Exception ex) { _services.Log.Info($"[MechReplay] buff {buffId} material: error {ex.InnerException?.Message ?? ex.Message}"); }
        _rpDbMatDefs[buffId] = apply;
        return apply;
    }

    private int RpDbMatRead(int buffId)
    {
        if (!RpDbBind() || _rpDbTryList == null || _rpDbEEffect == null || _rpMatDataCast == null) return 0;
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) return 0;
        var args = new object?[] { (long)buffId, _rpDbEBuff, null };
        if (_rpDbTryShow!.Invoke(mgr, args) is not true || args[2] is not { } core) return 0;
        var la = new object?[] { 0L, Enum.ToObject(_rpDbEEffect.GetType(), 4), null };   // EShowDataAssetType.EMaterial
        if (_rpDbTryList.Invoke(core, la) is not true || la[2] is not { } items) return 0;
        int apply = 0;
        for (int i = 0, n = StellarInterop.Count(items); i < n; i++)
        {
            var md = StellarInterop.Item(items, i) is Il2CppObjectBase o ? _rpMatDataCast.Invoke(o, null) : null;
            var sh = md != null ? _rpMatShare!.GetValue(md) : null;
            if (sh == null) continue;
            var st = sh.GetType();
            object? P(string name) => st.GetProperty(name)?.GetValue(sh);
            var typeObj = P("materialType");
            int type = typeObj != null ? Convert.ToInt32(typeObj) : -1;
            int matId = P("changedMatId") is int mi ? mi : 0;
            var sb = new StringBuilder();
            sb.Append($"[MechReplay] buff {buffId} material: type {typeObj}({type}) changedMatId {matId}")
              .Append(" colour ").Append(RpMatFmt(P("colour"))).Append(" colour2 ").Append(RpMatFmt(P("colour2")))
              .Append(" ghost ").Append(RpMatFmt(P("ghostColor"))).Append(" rim ").Append(RpMatFmt(P("rimColor")))
              .Append(" fresnel ").Append(RpMatFmt(P("fresnelColor"))).Append(" useFresnel ").Append(P("useFresnel"))
              .Append(" power ").Append(P("power")).Append(" tex '").Append(P("changeTextureAddr")).Append('\'');
            if (type == RpMatChange && matId > 0 && apply == 0) { apply = matId; sb.Append(" → applied"); }
            else sb.Append(" → log only");
            _services.Log.Info(sb.ToString());
        }
        return apply;
    }

    private static string RpMatFmt(object? v) => v switch
    {
        Color c => $"({c.r:0.###}, {c.g:0.###}, {c.b:0.###}, {c.a:0.###})",
        Vector4 w => $"({w.x:0.###}, {w.y:0.###}, {w.z:0.###}, {w.w:0.###})",
        null => "?",
        _ => v.ToString() ?? "?",
    };

    // ── reflection (bound once) ────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpMatBound, _rpMatBindOk;
    private static Type? _rpMatModelT;
    private static MethodInfo? _rpMatModelCast, _rpMatDataCast;
    private static PropertyInfo? _rpMatShare;
    private static Action<object, int>? _rpMatSet;                    // model.SetLuaIntAttr(EAttrModelType.EModelMatId, id)

    private bool RpDbMatBind()
    {
        if (_rpMatBound) return _rpMatBindOk;
        _rpMatBound = true;
        try
        {
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
            _rpMatModelT = StellarInterop.FindType("Panda.ZGame.ZModel") ?? throw new InvalidOperationException("ZModel not found");
            var eam = StellarInterop.FindType("Panda.ZGame.EAttrModelType") ?? throw new InvalidOperationException("EAttrModelType not found");
            var set = _rpMatModelT.GetMethod("SetLuaIntAttr", I, null, new[] { eam, typeof(int) }, null)
                      ?? throw new InvalidOperationException("ZModel.SetLuaIntAttr(EAttrModelType, int) not found");
            var mdT = StellarInterop.FindType("Panda.ZGame.MaterialData") ?? throw new InvalidOperationException("MaterialData not found");
            _rpMatShare = mdT.GetProperty("Share", I) ?? throw new InvalidOperationException("MaterialData.Share not found");
            var tryCast = typeof(Il2CppObjectBase).GetMethod("TryCast", I)!;
            _rpMatDataCast = tryCast.MakeGenericMethod(mdT);
            _rpMatModelCast = tryCast.MakeGenericMethod(_rpMatModelT);
            var o = Expression.Parameter(typeof(object), "o");
            var v = Expression.Parameter(typeof(int), "v");
            _rpMatSet = Expression.Lambda<Action<object, int>>(Expression.Call(Expression.Convert(o, _rpMatModelT), set,
                Expression.Constant(Enum.ToObject(eam, RpAttrModelMatId), eam), v), o, v).Compile();
            _rpMatBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] buff materials unavailable: {ex.Message}"); _rpMatBindOk = false; }
        return _rpMatBindOk;
    }
}
