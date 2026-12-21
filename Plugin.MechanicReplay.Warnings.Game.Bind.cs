using System;
using Stellar.Abstractions.Services;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — game warning decal: the WarningEffectData per show id, the EffectBinder_Runtime calls (exact route)
// and the MaterialPropertyBlock writes (fallback) — Warnings.Game.cs drives them.
//
// • WarningEffectData: the recorded `show` id is the ShowInfo's show id; its kind is not recorded, so ESkill (0), EBuff (1)
//   and EBullet (2) cores are tried in that order (1035001901-style ids are skill effect ids, 829517-style ids buffs),
//   EShowDataAssetType.EWarningEffect = 32, TryCast<Panda.ZGame.WarningEffectData>; the entry whose Share2.WarningType
//   matches the recorded type wins, else the first. Cold: once per show id per session (cached incl. misses, one log line).
// • Panda.ZEffect.EffectBinder_Runtime (dump.cs 156686) SetWarningParam(WarningEffectData) / SetWarningOverlayPercent(data,
//   float) / SetWarningAlpha(float) are `internal` in the game — bound with NonPublic and compiled into delegates (Expression
//   lambdas skip visibility checks). The component is looked up under the effect GameObject with
//   GetComponentInChildren(Il2CppType, true) + TryCast. Not on the prefab (the game may add it only for its Warning-type
//   contexts) → the property-block route, and the first-drawn log line says which route ran.
// • Property IDs: Shader.PropertyToID once (lazily, on the game thread). Shader property kinds (warnshader.py dump of
//   BlueProtocol/EarlyWarning): colours = Color; _WarmingParms = Vector; _CenterPos / _BaseLineScale / _WarningFade = Range
//   (float) → SetFloat; _WarmingFlag = float array (12).
public sealed partial class Plugin
{
    private sealed class RpWnLook
    {
        public object? Data;                                        // Panda.ZGame.WarningEffectData, null = not found
        public int Count;                                           // Share2.WarningCount (0 = unknown → recorded wcount / 1)
        public bool HasColors;
        public Color Base, Line, Ovl, OvlLine, Center;
        public float LineW;
        public string Why = "";
    }
    private readonly Dictionary<long, RpWnLook> _rpWnLooks = new();
    private static readonly int[] RpWnKinds = { 0, 1, 2 };          // EBattleDataType ESkill, EBuff, EBullet
    private static readonly string[] RpWnKindNames = { "skill", "buff", "bullet" };

    private RpWnLook RpWnLookOf(long show, byte type)
    {
        if (_rpWnLooks.TryGetValue(show, out var l)) return l;
        l = new RpWnLook();
        try { l.Why = RpWnReadData(show, type, l); }
        catch (Exception ex) { l.Why = "error " + (ex.InnerException?.Message ?? ex.Message); l.Data = null; }
        _rpWnLooks[show] = l;
        _services.Log.Info($"[MechReplay] warnings: game decal show {show} → {l.Why}");
        return l;
    }

    private string RpWnReadData(long show, byte type, RpWnLook l)
    {
        if (!RpDbBind() || _rpDbTryShow == null || _rpDbTryList == null || _rpDbEEffect == null || _rpDbEBuff == null) return "show data API not found";
        if (!RpWnBind() || _rpWnCast == null || _rpWnShare2 == null) return "WarningEffectData type not found";
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) return "ZBattleDataMgr unavailable";
        var kt = _rpDbEBuff.GetType();
        var at = _rpDbEEffect.GetType();
        for (int k = 0; k < RpWnKinds.Length; k++)
        {
            var args = new object?[] { show, Enum.ToObject(kt, RpWnKinds[k]), null };
            if (_rpDbTryShow.Invoke(mgr, args) is not true || args[2] is not { } core) continue;
            var la = new object?[] { 0L, Enum.ToObject(at, 32), null };   // EShowDataAssetType.EWarningEffect
            if (_rpDbTryList.Invoke(core, la) is not true || la[2] is not { } items) continue;
            object? pick = null, pickShare = null;
            int n = StellarInterop.Count(items);
            for (int i = 0; i < n; i++)
            {
                var wd = StellarInterop.Item(items, i) is Il2CppObjectBase o ? _rpWnCast.Invoke(o, null) : null;
                var sh = wd != null ? _rpWnShare2.GetValue(wd) : null;
                if (wd == null || sh == null) continue;
                bool match = RpWnShareInt(sh, "WarningType") == type;
                if (pick == null || match) { pick = wd; pickShare = sh; }
                if (match) break;
            }
            if (pick == null) continue;
            l.Data = pick;
            l.Count = RpWnShareInt(pickShare!, "WarningCount");
            l.LineW = RpWnShareFloat(pickShare!, "LineWidth");
            l.HasColors = RpWnShareColor(pickShare!, "WarningColor", out l.Base) & RpWnShareColor(pickShare!, "WarningLineColor", out l.Line)
                        & RpWnShareColor(pickShare!, "OverlayColor", out l.Ovl) & RpWnShareColor(pickShare!, "OverlayLineColor", out l.OvlLine)
                        & RpWnShareColor(pickShare!, "CenterLineColor", out l.Center);
            return $"WarningEffectData from the {RpWnKindNames[k]} show data ({n} entr{(n == 1 ? "y" : "ies")}; type {RpWnShareInt(pickShare!, "WarningType")}, " +
                   $"sector {RpWnF(RpWnShareFloat(pickShare!, "SectorRange"))} × {RpWnShareInt(pickShare!, "SectorNum")}, circle {RpWnF(RpWnShareFloat(pickShare!, "CircleRange"))}, " +
                   $"count {l.Count}, line {RpWnF(l.LineW)}, colour {(l.HasColors ? $"{RpWnF(l.Base.r)}/{RpWnF(l.Base.g)}/{RpWnF(l.Base.b)}/{RpWnF(l.Base.a)}" : "?")})";
        }
        return "no WarningEffectData in the skill / buff / bullet show data → recorded shape + the prefab's own colours";
    }

    private static int RpWnShareInt(object share, string name)
        => share.GetType().GetProperty(name)?.GetValue(share) is int v ? v : 0;
    private static float RpWnShareFloat(object share, string name)
        => share.GetType().GetProperty(name)?.GetValue(share) is float v ? v : 0f;
    private static bool RpWnShareColor(object share, string name, out Color c)
    {
        if (share.GetType().GetProperty(name)?.GetValue(share) is Color v) { c = v; return true; }
        c = default; return false;
    }

    // Exact route: the effect's EffectBinder_Runtime + SetWarningParam(data). Sets sl.Binder on success; returns the route
    // name for the log (with the reason when it fell back to the property block).
    private string RpWnTryBinder(RpWnSlot sl)
    {
        if (sl.Look?.Data == null) return "MaterialPropertyBlock (no WarningEffectData for this show id)";
        if (_rpWnBinderDead) return "MaterialPropertyBlock (the binder route failed earlier)";
        if (!RpWnBind() || _rpWnBinderIl == null || _rpWnBinderCast == null || _rpWnSetParam == null) return $"MaterialPropertyBlock ({_rpWnBindWhy})";
        object? b;
        try
        {
            var c = sl.FxGo!.GetComponentInChildren(_rpWnBinderIl, true);
            b = c != null ? _rpWnBinderCast(c) : null;
        }
        catch (Exception ex) { RpWnBinderFailed(ex); return "MaterialPropertyBlock (binder lookup threw)"; }
        if (b == null) return "MaterialPropertyBlock (no EffectBinder_Runtime under the decal)";
        try { _rpWnSetParam(b, sl.Look.Data); }
        catch (Exception ex) { RpWnBinderFailed(ex); return "MaterialPropertyBlock (SetWarningParam threw)"; }
        sl.Binder = b;
        return "EffectBinder_Runtime.SetWarningParam(WarningEffectData)";
    }

    // ── property block route ─────────────────────────────────────────────────────────────────────────────────────────
    private MaterialPropertyBlock? _rpWnMpb, _rpWnMpbEmpty;
    private Il2CppStructArray<float>? _rpWnFlags;
    private int _idWParms, _idWFlag, _idWCenter, _idWFade, _idWLineScale, _idWBase, _idWBaseLine, _idWOvl, _idWOvlLine, _idWCenterLine;

    private void RpWnMpbIds()
    {
        if (_rpWnMpb != null) return;
        _idWParms = Shader.PropertyToID("_WarmingParms"); _idWFlag = Shader.PropertyToID("_WarmingFlag");
        _idWCenter = Shader.PropertyToID("_CenterPos"); _idWFade = Shader.PropertyToID("_WarningFade");
        _idWLineScale = Shader.PropertyToID("_BaseLineScale"); _idWBase = Shader.PropertyToID("_BaseColor");
        _idWBaseLine = Shader.PropertyToID("_BaseColorLineColor"); _idWOvl = Shader.PropertyToID("_OverlayColor");
        _idWOvlLine = Shader.PropertyToID("_OverlayLineColor"); _idWCenterLine = Shader.PropertyToID("_CenterLineColor");
        _rpWnFlags = new Il2CppStructArray<float>(12);
        _rpWnMpbEmpty = new MaterialPropertyBlock();
        _rpWnMpb = new MaterialPropertyBlock();
    }

    // Once per warning (cold): every parameter on every renderer of the decal.
    private void RpWnMpbInit(RpWnSlot sl, in ReplayWarn w)
    {
        RpWnMpbIds();
        bool box = w.Type == 0;
        int n = box ? 1 : Math.Clamp(w.Num > 0 ? (int)w.Num : 1, 1, 12);
        float sector = box ? 1f : (w.Type == 1 ? w.Sector : 1f);
        sl.Parms = box ? new Vector4(1f, 1f, 0f, 0f) : new Vector4(n, 1f - sector, 0f, 0f);
        for (int i = 0; i < 12; i++) _rpWnFlags![i] = i < n ? 1f : 0f;
        // Donut: CircleRange is the inner cut-out fraction (0 = full disc). Outside 0..1 it can't be a fraction → none.
        float centre = !box && w.Circle > 0f && w.Circle < 1f ? w.Circle : 0f;
        var look = sl.Look;
        var mpb = _rpWnMpb!;
        foreach (var r in sl.Rends!)
        {
            if (r == null) continue;
            r.GetPropertyBlock(mpb);
            mpb.SetVector(_idWParms, sl.Parms);
            mpb.SetFloatArray(_idWFlag, _rpWnFlags);
            if (!box) mpb.SetFloat(_idWCenter, centre);
            mpb.SetFloat(_idWFade, 1f);
            if (look is { HasColors: true })
            {
                mpb.SetColor(_idWBase, look.Base); mpb.SetColor(_idWBaseLine, look.Line);
                mpb.SetColor(_idWOvl, look.Ovl); mpb.SetColor(_idWOvlLine, look.OvlLine); mpb.SetColor(_idWCenterLine, look.Center);
                if (look.LineW > 0f) mpb.SetFloat(_idWLineScale, look.LineW);
            }
            r.SetPropertyBlock(mpb);
        }
    }

    // 10 Hz: progress (z) + final alpha.
    private void RpWnMpbTick(RpWnSlot sl, float pct, float alpha)
    {
        var rs = sl.Rends;
        if (rs == null || _rpWnMpb == null) return;
        var p = sl.Parms; p.z = pct;
        foreach (var r in rs)
        {
            if (r == null) continue;
            r.GetPropertyBlock(_rpWnMpb);
            _rpWnMpb.SetVector(_idWParms, p);
            _rpWnMpb.SetFloat(_idWFade, alpha);
            r.SetPropertyBlock(_rpWnMpb);
        }
    }

    // Before RemoveEffect: an EMPTY block (= no overrides) on every renderer — covers the binder route too (it writes blocks).
    private void RpWnMpbClear(Renderer[] rs)
    {
        RpWnMpbIds();
        foreach (var r in rs) if (r != null) r.SetPropertyBlock(_rpWnMpbEmpty);
    }

    // First-drawn log only: what the renderer's block holds now (shows whether SetWarningParam really wrote parameters).
    private string RpWnReadBack(RpWnSlot sl)
    {
        try
        {
            if (sl.Rends is not { Length: > 0 } rs || rs[0] == null) return "";
            RpWnMpbIds();
            rs[0].GetPropertyBlock(_rpWnMpb);
            var v = _rpWnMpb!.GetVector(_idWParms);
            return $"; block read-back _WarmingParms ({RpWnF(v.x)}, {RpWnF(v.y)}, {RpWnF(v.z)}, {RpWnF(v.w)}) _WarningFade {RpWnF(_rpWnMpb.GetFloat(_idWFade))}" +
                   (_rpWnMpb.isEmpty ? " (block EMPTY)" : "");
        }
        catch (Exception ex) { return "; read-back failed: " + ex.Message; }
    }

    // ── reflection (bound once) ──────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpWnBound;
    private static string _rpWnBindWhy = "";
    private static MethodInfo? _rpWnCast;
    private static PropertyInfo? _rpWnShare2;
    private static Il2CppSystem.Type? _rpWnBinderIl;
    private static Func<Component, object?>? _rpWnBinderCast;
    private static Action<object, object>? _rpWnSetParam;
    private static Action<object, object, float>? _rpWnSetPct;
    private static Action<object, float>? _rpWnSetAlpha;

    private bool RpWnBind()
    {
        if (_rpWnBound) return _rpWnCast != null;
        _rpWnBound = true;
        const BindingFlags A = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        try
        {
            var dataT = StellarInterop.FindType("Panda.ZGame.WarningEffectData") ?? throw new InvalidOperationException("WarningEffectData not found");
            var tryCast = typeof(Il2CppObjectBase).GetMethod("TryCast", BindingFlags.Public | BindingFlags.Instance)!;
            _rpWnCast = tryCast.MakeGenericMethod(dataT);
            _rpWnShare2 = dataT.GetProperty("Share2", A);
            try
            {
                var binderT = StellarInterop.FindType("Panda.ZEffect.EffectBinder_Runtime") ?? throw new InvalidOperationException("EffectBinder_Runtime not found");
                var setParam = binderT.GetMethod("SetWarningParam", A, null, new[] { dataT }, null);
                var setPct = binderT.GetMethod("SetWarningOverlayPercent", A, null, new[] { dataT, typeof(float) }, null);
                var setAlpha = binderT.GetMethod("SetWarningAlpha", A, null, new[] { typeof(float) }, null);
                if (setParam == null || setPct == null || setAlpha == null)
                    throw new InvalidOperationException("SetWarningParam / SetWarningOverlayPercent / SetWarningAlpha not found");
                var b = Expression.Parameter(typeof(object), "b");
                var d = Expression.Parameter(typeof(object), "d");
                var f = Expression.Parameter(typeof(float), "f");
                var bc = Expression.Convert(b, binderT);
                var dc = Expression.Convert(d, dataT);
                _rpWnSetParam = Expression.Lambda<Action<object, object>>(Expression.Call(bc, setParam, dc), b, d).Compile();
                _rpWnSetPct = Expression.Lambda<Action<object, object, float>>(Expression.Call(bc, setPct, dc, f), b, d, f).Compile();
                _rpWnSetAlpha = Expression.Lambda<Action<object, float>>(Expression.Call(bc, setAlpha, f), b, f).Compile();
                var c = Expression.Parameter(typeof(Component), "c");
                _rpWnBinderCast = Expression.Lambda<Func<Component, object?>>(
                    Expression.Convert(Expression.Call(c, tryCast.MakeGenericMethod(binderT)), typeof(object)), c).Compile();
                _rpWnBinderIl = Il2CppType.From(binderT, false);
                if (_rpWnBinderIl == null) throw new InvalidOperationException("no Il2Cpp type for EffectBinder_Runtime");
            }
            catch (Exception ex)
            {
                _rpWnBindWhy = "binder unavailable: " + ex.Message;
                _rpWnSetParam = null; _rpWnBinderIl = null;
                _services.Log.Warning($"[MechReplay] warnings: EffectBinder_Runtime route unavailable ({ex.Message}) — property block only");
            }
        }
        catch (Exception ex)
        {
            _rpWnCast = null;
            _services.Log.Warning($"[MechReplay] warnings: WarningEffectData unavailable ({ex.Message}) — recorded shapes + prefab colours");
        }
        return _rpWnCast != null;
    }
}
