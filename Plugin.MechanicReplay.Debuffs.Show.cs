using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — Debuff effects: which world effects a buff plays, read from the game's show_data at runtime ─────
//
// ZSingleton<ZBattleDataMgr>.TryGetShowDataCore(buffId, EBattleDataType.EBuff = 1, out ZShowDataCore) (dump.cs 183641; the
// buff id IS its show id — the offline show_data decode finds each buff under its own id, Mechanic-Callouts.md "Rune Wheel
// absolute glyph angles"). ZBattleDataMgr.InitAsync loads the whole ZShowDataSourceTotal and builds the cores in one task
// list, so the raid's buffs are expected to be there in town too (INFERRED — the log line per id says what was found).
// Effects with their attach point: core.TryGetShowDataList(0, EShowDataAssetType.EEffect = 2, out ZList<ShowDataBase>)
// (dump.cs 184658; the uuid argument picks a skin group — 0 = the base data, INFERRED) → each item TryCast to
// Panda.ZGame.EffectData: fxpath (with the `effect/` prefix, as the rune glyphs), attach (a mount point: root_point,
// ep_buff01_point, cfg_ep_sd_hip_j_point …), Share (EffectDataShare: scale / rotate / offset) and BaseShare.IsLoop.
// Fallback when the list call fails but the core exists: core.EffectList (the preload path list) on "root_point".
// Choice rule (explicit, Rule 12): when any entry loops (BaseShare.IsLoop) only the looping ones are played — the start /
// end bursts (e.g. "…_buff_end") would otherwise all fire at once; else every entry; de-duplicated by path + attach, at
// most RpDbFxPerBuff. Everything cold: once per buff id per session, cached hit or miss.
// No plain effect → the log line names the other show kinds the buff has (RpDbOtherKinds): link lines (LineRendererData)
// are drawn by Links.cs, the warning-effect buffs by Warnings.cs from the recorded warn rows.
public sealed partial class Plugin
{
    private const int RpDbFxPerBuff = 4;
    private const string RpDbDefaultPoint = "root_point";

    private sealed class RpDbFx
    {
        public string Path = "", Point = RpDbDefaultPoint;
        public Vector3 Off, Scale = Vector3.one;
        public Quaternion Rot = Quaternion.identity;
        public bool Scaled, Loop;
        public int StartMs, DurMs;                               // BaseShare start / duration (player skills: when to play)
    }
    private static readonly RpDbFx[] RpDbNone = Array.Empty<RpDbFx>();
    private readonly Dictionary<int, RpDbFx[]> _rpDbDefs = new();   // buff id → its effects (empty = none)
    private readonly HashSet<int> _rpDbSpawnLogged = new(), _rpDbFailLogged = new();
    private readonly Dictionary<int, string> _rpDbWhy = new();          // buff id → how it resolved (Dummies.cs log line)

    private RpDbFx[] RpDbResolve(int buffId)
    {
        var list = RpDbNone;
        string why;
        try { list = RpDbRead(buffId, out why); }
        catch (Exception ex) { why = "error " + (ex.InnerException?.Message ?? ex.Message); }
        _rpDbDefs[buffId] = list;
        _rpDbWhy[buffId] = why;
        if (list.Length == 0) _services.Log.Info($"[MechReplay] debuff {buffId}: no effect ({why})");
        else
        {
            var sb = new StringBuilder();
            foreach (var d in list) sb.Append(' ').Append(d.Path).Append(" @").Append(d.Point).Append(d.Loop ? " loop" : "");
            _services.Log.Info($"[MechReplay] debuff {buffId}: {list.Length} effect(s) ({why}):{sb}");
        }
        return list;
    }

    private RpDbFx[] RpDbRead(int buffId, out string why)
    {
        if (!RpDbBind()) { why = "show data API not found"; return RpDbNone; }
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) { why = "ZBattleDataMgr unavailable"; return RpDbNone; }
        var args = new object?[] { (long)buffId, _rpDbEBuff, null };
        if (_rpDbTryShow!.Invoke(mgr, args) is not true || args[2] is not { } core) { why = "no show data loaded"; return RpDbNone; }

        var found = new List<RpDbFx>();
        if (RpDbEffectsOf(core, found)) why = $"show data, {found.Count} effect entr{(found.Count == 1 ? "y" : "ies")}";
        else
        {
            var paths = _rpDbEffectList?.GetValue(core);
            for (int i = 0, n = paths != null ? StellarInterop.Count(paths) : 0; i < n; i++)
                if (StellarInterop.Item(paths!, i) is string p && p.Length > 0) found.Add(new RpDbFx { Path = p });
            why = $"effect list fallback on '{RpDbDefaultPoint}', {found.Count} path(s)";
        }
        if (found.Count == 0) why += RpDbOtherKinds(core);
        return RpDbChoose(found);
    }

    /// <summary>Every EffectData of a show-data core (a buff's here, a player skill's / ground zone's in PlayerSkills.cs /
    /// Fields.cs) with its mount point, Share offset / rotate / scale and BaseShare loop + start / duration (seconds in the
    /// data → ms). False = the list call is unavailable / failed (the caller falls back).</summary>
    private static bool RpDbEffectsOf(object core, List<RpDbFx> found)
    {
        var largs = new object?[] { 0L, _rpDbEEffect, null };
        if (_rpDbTryList == null || _rpDbTryList.Invoke(core, largs) is not true || largs[2] == null) return false;
        var items = largs[2]!;
        for (int i = 0, n = StellarInterop.Count(items); i < n; i++)
        {
            var ed = StellarInterop.Item(items, i) is Il2CppObjectBase o ? _rpDbCast!.Invoke(o, null) : null;
            if (ed == null) continue;
            var d = new RpDbFx { Path = _rpDbFxPath!.GetValue(ed) as string ?? "" };
            if (d.Path.Length == 0) continue;
            if (_rpDbAttach!.GetValue(ed) is string at && at.Length > 0) d.Point = at;
            var share = _rpDbShare?.GetValue(ed);
            if (share != null)
            {
                if (_rpDbOffset?.GetValue(share) is Vector3 off) d.Off = off;
                if (_rpDbRotate?.GetValue(share) is Vector3 rot) d.Rot = Quaternion.Euler(rot);
                if (_rpDbScale?.GetValue(share) is Vector3 sc && sc.x > 0f && sc.y > 0f && sc.z > 0f)
                { d.Scale = sc; d.Scaled = (sc - Vector3.one).sqrMagnitude > 1e-4f; }
            }
            var bs = _rpDbBaseShare?.GetValue(ed);
            if (bs != null)
            {
                d.Loop = _rpDbIsLoop?.GetValue(bs) is true;
                if (_rpDbStart?.GetValue(bs) is float s0) d.StartMs = (int)(s0 * 1000f);
                if (_rpDbDur?.GetValue(bs) is float d0) d.DurMs = (int)(d0 * 1000f);
            }
            found.Add(d);
        }
        return true;
    }

    // No plain effect: say which other show kinds the buff has (diagnostic, cold). The two seen on Twilight's Edge:
    // ELineRenderer = 37 (829438 phantom links → Links.cs) and EWarningEffect = 32 (829517 / 829524 / 829525 = the red
    // `p_fx_yujing_shanxing` sector on the holder — the recorded `warn` rows, drawn by Warnings.cs).
    private static string RpDbOtherKinds(object core)
    {
        if (_rpDbTryList == null || _rpDbEEffect == null) return "";
        var et = _rpDbEEffect.GetType();
        var sb = new StringBuilder();
        foreach (var (kind, what) in RpDbKinds)
        {
            var a = new object?[] { 0L, Enum.ToObject(et, kind), null };
            bool has;
            try { has = _rpDbTryList.Invoke(core, a) is true && a[2] != null && StellarInterop.Count(a[2]!) > 0; }
            catch { has = false; }
            if (has) sb.Append(sb.Length == 0 ? "; has " : ", ").Append(what);
        }
        return sb.ToString();
    }
    private static readonly (int Kind, string What)[] RpDbKinds =
    {
        (37, "a line renderer (drawn as link lines when known — Links.cs)"), (32, "a warning effect (Warnings.cs)"),
        (25, "a multi-effect"), (29, "a bullet"), (4, "a material"),
    };

    /// <summary>The first LineRendererData of a buff (Links.cs): a readable summary + its colour. Cold, once per session.</summary>
    private string RpDbLineInfo(int buffId, out Color? color)
    {
        color = null;
        if (!RpDbBind() || _rpDbTryList == null || _rpDbEEffect == null) return "API not found";
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) return "ZBattleDataMgr unavailable";
        var args = new object?[] { (long)buffId, _rpDbEBuff, null };
        if (_rpDbTryShow!.Invoke(mgr, args) is not true || args[2] is not { } core) return "not loaded";
        var la = new object?[] { 0L, Enum.ToObject(_rpDbEEffect.GetType(), 37), null };   // ELineRenderer
        if (_rpDbTryList.Invoke(core, la) is not true || la[2] is not { } items || StellarInterop.Count(items) == 0) return "has no line renderer";
        var lrT = StellarInterop.FindType("Panda.ZGame.LineRendererData");
        if (lrT == null || StellarInterop.Item(items, 0) is not Il2CppObjectBase o) return "line renderer type not found";
        var lr = typeof(Il2CppObjectBase).GetMethod("TryCast", BindingFlags.Public | BindingFlags.Instance)!.MakeGenericMethod(lrT).Invoke(o, null);
        var share = lr != null ? lrT.GetProperty("Share")?.GetValue(lr) : null;
        if (share == null) return "line renderer without share data";
        var st = share.GetType();
        object? P(string n) => st.GetProperty(n)?.GetValue(share);
        if (P("color") is Color c) color = c;
        return $"line renderer '{P("lineFxpath")}' {P("startAttach")} → {P("endAttach")}, dataFrom {P("dataFrom")}, width {P("width")}, " +
               $"colour {(color is { } k ? $"{k.r:0.###}/{k.g:0.###}/{k.b:0.###}" : "?")}";
    }

    // Loops only when there are any; de-duplicated by path + attach; at most RpDbFxPerBuff.
    private static RpDbFx[] RpDbChoose(List<RpDbFx> found)
    {
        bool anyLoop = false;
        foreach (var d in found) if (d.Loop) { anyLoop = true; break; }
        var keep = new List<RpDbFx>(RpDbFxPerBuff);
        foreach (var d in found)
        {
            if (anyLoop && !d.Loop) continue;
            bool dup = false;
            foreach (var k in keep) if (k.Path == d.Path && k.Point == d.Point) { dup = true; break; }
            if (dup) continue;
            keep.Add(d);
            if (keep.Count >= RpDbFxPerBuff) break;
        }
        return keep.Count == 0 ? RpDbNone : keep.ToArray();
    }

    // ── reflection (bound once; every call above is cold) ──────────────────────────────────────────────────────────
    private static bool _rpDbBound, _rpDbBindOk;
    private static Type? _rpDbBdmType;
    private static MethodInfo? _rpDbTryShow, _rpDbTryList, _rpDbCast;
    private static object? _rpDbEBuff, _rpDbEEffect;
    private static PropertyInfo? _rpDbFxPath, _rpDbAttach, _rpDbShare, _rpDbOffset, _rpDbRotate, _rpDbScale,
                                 _rpDbBaseShare, _rpDbIsLoop, _rpDbStart, _rpDbDur, _rpDbEffectList;

    private bool RpDbBind()
    {
        if (_rpDbBound) return _rpDbBindOk;
        _rpDbBound = true;
        try
        {
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
            _rpDbBdmType = StellarInterop.FindType("Panda.ZGame.ZBattleDataMgr") ?? throw new InvalidOperationException("ZBattleDataMgr not found");
            Type? coreT = null;
            foreach (var mi in _rpDbBdmType.GetMethods(I))
                if (mi.Name == "TryGetShowDataCore" && mi.GetParameters() is { Length: 3 } ps && ps[0].ParameterType == typeof(long))
                {
                    _rpDbTryShow = mi;
                    _rpDbEBuff = Enum.ToObject(ps[1].ParameterType, 1);            // EBattleDataType.EBuff
                    coreT = ps[2].ParameterType.GetElementType();
                    break;
                }
            if (_rpDbTryShow == null || coreT == null) throw new InvalidOperationException("TryGetShowDataCore not found");
            _rpDbEffectList = coreT.GetProperty("EffectList", I);
            foreach (var mi in coreT.GetMethods(I))
                if (mi.Name == "TryGetShowDataList" && mi.GetParameters() is { Length: 3 } ps && ps[0].ParameterType == typeof(long))
                {
                    _rpDbTryList = mi;
                    _rpDbEEffect = Enum.ToObject(ps[1].ParameterType, 2);         // EShowDataAssetType.EEffect
                    break;
                }
            var edT = StellarInterop.FindType("Panda.ZGame.EffectData");
            if (_rpDbTryList != null && edT != null)
            {
                _rpDbCast = typeof(Il2CppObjectBase).GetMethod("TryCast", I)!.MakeGenericMethod(edT);
                _rpDbFxPath = edT.GetProperty("fxpath", I);
                _rpDbAttach = edT.GetProperty("attach", I);
                _rpDbShare = edT.GetProperty("Share", I);
                _rpDbBaseShare = StellarInterop.FindPropertyUp(edT, "BaseShare");
                var shT = _rpDbShare?.PropertyType;
                _rpDbOffset = shT?.GetProperty("offset", I);
                _rpDbRotate = shT?.GetProperty("rotate", I);
                _rpDbScale = shT?.GetProperty("scale", I);
                _rpDbIsLoop = _rpDbBaseShare?.PropertyType.GetProperty("IsLoop", I);
                _rpDbStart = _rpDbBaseShare?.PropertyType.GetProperty("start", I);
                _rpDbDur = _rpDbBaseShare?.PropertyType.GetProperty("duration", I);
            }
            if (_rpDbFxPath == null || _rpDbAttach == null)
            {
                _rpDbTryList = null;                                               // list unusable → EffectList fallback
                _services.Log.Warning("[MechReplay] debuff effects: EffectData fxpath / attach not found — paths on root_point only");
            }
            _rpDbBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] debuff effects unavailable: {ex.Message}"); _rpDbBindOk = false; }
        return _rpDbBindOk;
    }
}
