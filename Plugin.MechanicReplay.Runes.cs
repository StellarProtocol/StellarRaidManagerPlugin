using System;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — the Rune Wheel GLYPHS on the locally spawned ring models ───────────────────────────────────────
//
// The ring meshes carry no glyphs: in game they are BUFF EFFECTS on the ring entities (Mechanic-Callouts.md "Rune Wheel
// absolute glyph angles"). Layout buffs 829502 / 03 / 04 (inner / middle / outer) each play the four base glyphs
// `effect/boss/lapuxisi/p_fx_lampsis_illusiong01..04` (rune 1..4) on the ring's `lookat_point` at a local offset; the lit
// buffs 829513-15 (rune 1) / 829521-23 (rune 4) play `p_fx_lampsis_illusiongjihuo01` / `…04` 0.30 m above that glyph.
// The recorder keeps those buffs per ring entity (ReplayEnt.Buffs; the 12-16 file has them on 103401 / 02 / 03 = the
// matching ring), and RpRingState resolves them at the replay time into _rpRingLayout / _rpRingLit at 10 Hz. This file
// mirrors that state onto our local models with ZEffectManager.AddWeaponEffect(model, Default, path, "lookat_point", 0,
// EBody, offset, rot, isVisible true, 0) (dump.cs 157693) → an effect uid, RemoveEffect(uid) to stop. Never
// ZBuffShow.PlayBuff (`in` struct param → trampoline crash) and no EffectContext.Rent (TempStruct).
// The effect loads async. Whether the path wants the `effect/` prefix is unverified: the first spawned glyph is probed
// (GetEffect(uid).LoadStatus, ≤ 1 Hz, ≤ 8 s); ELoadErr / gone before ELoaded / timeout → retry everything with the
// `boss/lapuxisi/` form; failing that too, glyphs are off for the session. Both outcomes are logged once.
// Performance: effects are added / removed only when a ring's state changes (a run start / end, a scrub across one);
// the 10 Hz check compares ints. Spawns go through delegates bound once (no Invoke / boxing); paths are static strings.
// Every uid is removed before the ring models are recycled (RemoveReplayWorld → RpRunesClear), which covers Unload,
// the "Rings" chip off, window close, Developer Mode off, scene change and dispose.
// Scale: game show_data (EffectDataShare) plays every base AND lit glyph at scale (4,4,4); AddWeaponEffect has no scale
// param, so right after the spawn we set it the game's own way — ZEffectManager.GetEffectContext(uid).Scale (dump.cs
// EffectContext.Scale → TransformDataComp.Scale, applied by ZEffect.calculateTransform's doScale on load, which also
// drives ZEffectScale particle/texture scaling). OffsetModel is pinned to None so the lookat_point offset is NOT
// multiplied by the scale (the radii above are already metres). If the effect is somehow already loaded at that point
// (the init transform pass ran before our set), the effect root's localScale is set directly as well — the offset lives
// on that same root's localPosition, so scaling its localScale never moves it.
public sealed partial class Plugin
{
    private static readonly string[] RpFxPrefix = { "effect/boss/lapuxisi/", "boss/lapuxisi/" };
    private const string RpFxPoint = "lookat_point";
    private const long RpFxProbeTimeoutMs = 8_000;
    private const float GlyphScale = 4f;                       // show_data scale (4,4,4) for illusiong01..04 + illusiongjihuo01/04
    private static readonly Vector3 RpFxScale = new(GlyphScale, GlyphScale, GlyphScale);
    private bool _rpFxScaleWarned;

    // [variant][rune 1..4 → 0..3] base glyph paths; [variant][0 = rune 1, 1 = rune 4] lit glyph paths.
    private static readonly string[][] RpFxBasePath = BuildPaths("p_fx_lampsis_illusiong0", 1, 2, 3, 4);
    private static readonly string[][] RpFxLitPath  = BuildPaths("p_fx_lampsis_illusiongjihuo0", 1, 4);

    private static string[][] BuildPaths(string stem, params int[] runes)
    {
        var r = new string[RpFxPrefix.Length][];
        for (int v = 0; v < r.Length; v++)
        {
            r[v] = new string[runes.Length];
            for (int k = 0; k < runes.Length; k++) r[v][k] = RpFxPrefix[v] + stem + runes[k];
        }
        return r;
    }

    // Local offsets on the ring's lookat_point (game show_data, radii 7.52 / 17.40 / 27.70 m) and the yaw of each glyph.
    // [ring 0 inner / 1 middle / 2 outer][rune 1..4 → 0..3]. Bearings match the KB table (0 = +Z, clockwise).
    private static readonly Vector3[][] RpFxBaseOff =
    {
        new[] { new Vector3(0, 0, -7.52f),  new Vector3(0, 0, 7.52f),   new Vector3(7.52f, 0, 0),   new Vector3(-7.52f, 0, 0) },
        new[] { new Vector3(0, 0, 17.40f),  new Vector3(17.40f, 0, 0),  new Vector3(-17.40f, 0, 0), new Vector3(0, 0, -17.40f) },
        new[] { new Vector3(-27.70f, 0, 0), new Vector3(27.70f, 0, 0),  new Vector3(0, 0, -27.70f), new Vector3(0, 0, 27.70f) },
    };
    private static readonly float[][] RpFxBaseYaw = { new[] { 0f, 90f, 0f, 0f }, new[] { 90f, 0f, 0f, 0f }, new[] { 0f, 0f, 0f, 0f } };
    // Lit glyphs: [ring][0 = rune 1, 1 = rune 4] — the base glyph's spot, lifted 0.30 m.
    private static readonly Vector3[][] RpFxLitOff =
    {
        new[] { new Vector3(0, 0.3f, -7.52f),  new Vector3(-7.52f, 0.3f, 0) },
        new[] { new Vector3(0, 0.3f, 17.40f),  new Vector3(0, 0.3f, -17.40f) },
        new[] { new Vector3(-27.70f, 0.3f, 0), new Vector3(0, 0.3f, 27.70f) },
    };
    private static readonly float[][] RpFxLitYaw = { new[] { 0f, 0f }, new[] { 90f, 0f }, new[] { 0f, 0f } };

    // Applied state per ring (what is spawned right now), compared against _rpRingLayout / _rpRingLit each tick.
    private readonly long[][] _rpFxBase = { new long[4], new long[4], new long[4] };
    private readonly bool[] _rpFxBaseOn = new bool[3];
    private readonly long[] _rpFxLit = new long[3];
    private readonly int[]  _rpFxLitRune = new int[3];
    private readonly object?[] _rpFxModel = new object?[3];

    // Path variant + its one-time load probe. Session-wide: once a variant is known it is kept.
    private int  _rpFxVariant;
    private bool _rpFxVerified, _rpFxDead;
    private long _rpFxProbeUid, _rpFxProbeAt, _rpFxProbeLast;

    // 10 Hz (RpWorldTick, after placement): converge each placed ring's glyph effects to its recorded buff state.
    private void RpRunesTick(long now)
    {
        if (_rpFxDead || _rpModels.Length < 3 || !RpFxBind()) return;   // exactly three rings (inner → outer)
        for (int i = 0; i < 3; i++)
        {
            var m = _rpModels[i];
            object? model = m.Placed ? m.Model : null;
            if (!ReferenceEquals(model, _rpFxModel[i])) { RpFxClearRing(i); _rpFxModel[i] = model; }
            bool wantBase = model != null && _rpRingLayout[i] != 0;
            int lit = _rpRingLit[i];
            int wantLit = model == null ? 0 : lit >= 829513 && lit <= 829515 ? 1 : lit >= 829521 && lit <= 829523 ? 4 : 0;

            // Spawning only while playing or in a rebuild window (FxGuard.cs) and with room for a whole unit (4 base glyphs).
            bool canSpawn = RpFxSpawnAllowed() && RpFxQuotaLeft() >= 4;
            if (wantBase != _rpFxBaseOn[i] && (!wantBase || canSpawn))
            {
                if (wantBase) RpFxSpawnBase(i, model!); else RpFxRemoveBase(i);
                if (_rpFxDead) return;
            }
            if (wantLit != _rpFxLitRune[i] && (wantLit == 0 || canSpawn))
            {
                RpFxRemove(ref _rpFxLit[i]);
                _rpFxLitRune[i] = 0;
                if (wantLit != 0) RpFxSpawnLit(i, model!, wantLit);
                if (_rpFxDead) return;
            }
        }
        RpFxProbeTick(now);
    }

    private void RpFxSpawnBase(int i, object model)
    {
        var mgr = StellarInterop.GetSingleton(_rpFxMgrType!);
        if (mgr == null) return;                               // try again next tick
        var paths = RpFxBasePath[_rpFxVariant];
        var ids = _rpFxBase[i];
        for (int k = 0; k < 4; k++)
            if (!RpFxAddOne(mgr, model, paths[k], RpFxBaseOff[i][k], RpFxBaseYaw[i][k], out ids[k])) return;
        _rpFxBaseOn[i] = true;
        RpFxStartProbe(ids[0]);
        if (McDiag.Logs)
            McDiag.Info($"[MechReplay] ring {i} base glyphs via '{RpFxPrefix[_rpFxVariant]}': uids {ids[0]},{ids[1]},{ids[2]},{ids[3]}");
    }

    private void RpFxSpawnLit(int i, object model, int rune)
    {
        var mgr = StellarInterop.GetSingleton(_rpFxMgrType!);
        if (mgr == null) return;
        int k = rune == 1 ? 0 : 1;
        if (!RpFxAddOne(mgr, model, RpFxLitPath[_rpFxVariant][k], RpFxLitOff[i][k], RpFxLitYaw[i][k], out _rpFxLit[i])) return;
        _rpFxLitRune[i] = rune;
        RpFxStartProbe(_rpFxLit[i]);
        if (McDiag.Logs)
            McDiag.Info($"[MechReplay] ring {i} lit rune {rune} via '{RpFxPrefix[_rpFxVariant]}': uid {_rpFxLit[i]}");
    }

    private bool RpFxAddOne(object mgr, object model, string path, Vector3 off, float yaw, out long uid)
    {
        uid = 0;
        bool blk = false;
        try { uid = RpFxAddGuarded(mgr, model, path, RpFxPoint, off, Quaternion.Euler(0f, yaw, 0f), "rune glyph", out blk); }   // FxGuard.cs
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] rune glyph AddWeaponEffect failed: {ex.InnerException?.Message ?? ex.Message} — glyphs off"); }
        if (uid == 0 && blk) return false;                     // paused / cap: not now (no "glyphs off")
        if (uid != 0)
        {
            // Once per uid, at spawn — never polled. A failure leaves the glyph at native size (still useful), logged once.
            try { _rpFxSetScale!(mgr, uid, RpFxScale); }
            catch (Exception ex)
            {
                if (!_rpFxScaleWarned) { _rpFxScaleWarned = true; _services.Log.Warning($"[MechReplay] rune glyph scale failed: {ex.InnerException?.Message ?? ex.Message}"); }
            }
            return true;
        }
        if (!_rpFxDead) { _rpFxDead = true; RpRunesClear(); }
        return false;
    }

    private void RpFxRemoveBase(int i)
    {
        var ids = _rpFxBase[i];
        for (int k = 0; k < 4; k++) RpFxRemove(ref ids[k]);
        _rpFxBaseOn[i] = false;
    }

    private void RpFxClearRing(int i)
    {
        RpFxRemoveBase(i);
        RpFxRemove(ref _rpFxLit[i]);
        _rpFxLitRune[i] = 0;
        _rpFxModel[i] = null;
    }

    private void RpFxRemove(ref long uid)
    {
        if (uid == 0) return;
        if (uid == _rpFxProbeUid) _rpFxProbeUid = 0;           // removed by us, not a load failure — re-probe on the next spawn
        RpKeepForgetFx(uid);                                   // Map.Town.Keep.cs: its layers back before it is pooled
        try
        {
            var mgr = StellarInterop.GetSingleton(_rpFxMgrType!);
            if (mgr != null) _rpFxRemove!(mgr, uid);
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] rune glyph RemoveEffect failed: {ex.InnerException?.Message ?? ex.Message}"); }
        uid = 0;
    }

    /// <summary>Removes every glyph effect (before the ring models are recycled, and on a path-variant switch).</summary>
    private void RpRunesClear()
    {
        if (_rpFxMgrType == null) return;                      // never bound → nothing was spawned
        for (int i = 0; i < 3; i++) RpFxClearRing(i);
        _rpFxProbeUid = 0;
    }

    // ── load probe: does this path variant load? ────────────────────────────────────────────────────────────────────
    private void RpFxStartProbe(long uid)
    {
        if (_rpFxVerified || _rpFxProbeUid != 0) return;
        _rpFxProbeUid = uid;
        _rpFxProbeAt = _rpFxProbeLast = Environment.TickCount64;
    }

    private void RpFxProbeTick(long now)
    {
        if (_rpFxVerified || _rpFxProbeUid == 0 || now - _rpFxProbeLast < 1000) return;
        _rpFxProbeLast = now;
        int status;                                            // EEffectLoadStatus: 3 ELoaded, 4 ELoadErr; −1 = no effect
        try
        {
            var mgr = StellarInterop.GetSingleton(_rpFxMgrType!);
            if (mgr == null) return;
            status = _rpFxStatus!(mgr, _rpFxProbeUid);
        }
        catch { status = -1; }
        if (status == 3)
        {
            _rpFxVerified = true; _rpFxProbeUid = 0;
            _services.Log.Info($"[MechReplay] rune glyph effects load with path '{RpFxPrefix[_rpFxVariant]}…'");
            return;
        }
        bool failed = status == 4 || status == -1 || now - _rpFxProbeAt > RpFxProbeTimeoutMs;
        if (!failed) return;
        string tried = RpFxPrefix[_rpFxVariant];
        RpRunesClear();                                        // the next tick respawns from the recorded state
        if (_rpFxVariant + 1 < RpFxPrefix.Length)
        {
            _rpFxVariant++;
            _services.Log.Warning($"[MechReplay] rune glyph effect did not load with '{tried}…' (status {status}) — trying '{RpFxPrefix[_rpFxVariant]}…'");
        }
        else
        {
            _rpFxDead = true;
            _services.Log.Warning($"[MechReplay] rune glyph effect did not load with '{tried}…' either (status {status}) — glyphs off");
        }
    }

    // ── reflection (bound once into typed delegates) ───────────────────────────────────────────────────────────────
    private static bool _rpFxBound, _rpFxBindOk;
    private static Type? _rpFxMgrType;
    private static Func<object, object, string, Vector3, Quaternion, long>? _rpFxAdd;
    private static Func<object, object, string, string, Vector3, Quaternion, long>? _rpFxAddAt;   // + mount point (Debuffs.cs)
    private static Action<object, long>? _rpFxRemove;
    private static Func<object, long, int>? _rpFxStatus;
    private static Action<object, long, Vector3>? _rpFxSetScale;
    private static Func<object, long, object?>? _rpFxGo;      // GetEffect(uid)?.GetGo() — Hide town keeps it drawn

    /// <summary>The GameObject of one of our effects (null while not loaded / gone). Cold: Hide town's 1–2 Hz re-check.</summary>
    private GameObject? RpFxGoOf(long uid)
    {
        try
        {
            var mgr = _rpFxGo != null && _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
            return mgr != null ? _rpFxGo!(mgr, uid) as GameObject : null;
        }
        catch { return null; }
    }

    private bool RpFxBind()
    {
        if (_rpFxBound) return _rpFxBindOk;
        _rpFxBound = true;
        try
        {
            var mgrT = StellarInterop.FindType("Panda.ZEffect.ZEffectManager") ?? throw new InvalidOperationException("ZEffectManager not found");
            var modelT = StellarInterop.FindType("Panda.ZGame.ZModel") ?? throw new InvalidOperationException("ZModel not found");
            MethodInfo? add = null, remove = null, get = null, getCtx = null;
            foreach (var mi in mgrT.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var p = mi.GetParameters();
                if (mi.Name == "AddWeaponEffect" && p.Length == 10 && p[0].ParameterType == modelT && p[2].ParameterType == typeof(string)
                    && p[6].ParameterType == typeof(Vector3) && p[7].ParameterType == typeof(Quaternion)) add = mi;
                else if (mi.Name == "RemoveEffect" && p.Length == 1 && p[0].ParameterType == typeof(long)) remove = mi;
                else if (mi.Name == "GetEffect" && p.Length == 1 && p[0].ParameterType == typeof(long)) get = mi;
                else if (mi.Name == "GetEffectContext" && p.Length == 1 && p[0].ParameterType == typeof(long)) getCtx = mi;
            }
            if (add == null || remove == null || get == null || getCtx == null)
                throw new InvalidOperationException("AddWeaponEffect / RemoveEffect / GetEffect / GetEffectContext not found");

            var ap = add.GetParameters();
            var oMgr = Expression.Parameter(typeof(object), "mgr");
            var oModel = Expression.Parameter(typeof(object), "model");
            var path = Expression.Parameter(typeof(string), "path");
            var off = Expression.Parameter(typeof(Vector3), "off");
            var rot = Expression.Parameter(typeof(Quaternion), "rot");
            var mgr = Expression.Convert(oMgr, mgrT);
            // belongType Default (0), point "lookat_point", layer 0, pointType EBody (0), isVisible true, height 0.
            var call = Expression.Call(mgr, add,
                Expression.Convert(oModel, modelT),
                Expression.Constant(Enum.ToObject(ap[1].ParameterType, 0), ap[1].ParameterType),
                path, Expression.Constant(RpFxPoint), Expression.Constant(0),
                Expression.Constant(Enum.ToObject(ap[5].ParameterType, 0), ap[5].ParameterType),
                off, rot, Expression.Constant(true), Expression.Constant(0f));
            _rpFxAdd = Expression.Lambda<Func<object, object, string, Vector3, Quaternion, long>>(call, oMgr, oModel, path, off, rot).Compile();
            // Same call with the mount point as a parameter (Debuffs.cs: the show_data attach of each buff effect).
            var point = Expression.Parameter(typeof(string), "point");
            var callAt = Expression.Call(mgr, add,
                Expression.Convert(oModel, modelT),
                Expression.Constant(Enum.ToObject(ap[1].ParameterType, 0), ap[1].ParameterType),
                path, point, Expression.Constant(0),
                Expression.Constant(Enum.ToObject(ap[5].ParameterType, 0), ap[5].ParameterType),
                off, rot, Expression.Constant(true), Expression.Constant(0f));
            _rpFxAddAt = Expression.Lambda<Func<object, object, string, string, Vector3, Quaternion, long>>(callAt, oMgr, oModel, path, point, off, rot).Compile();

            var uid = Expression.Parameter(typeof(long), "uid");
            _rpFxRemove = Expression.Lambda<Action<object, long>>(Expression.Call(mgr, remove, uid), oMgr, uid).Compile();

            var fx = Expression.Variable(get.ReturnType, "fx");
            var statusPi = get.ReturnType.GetProperty("LoadStatus", BindingFlags.Public | BindingFlags.Instance)
                           ?? throw new InvalidOperationException("ZEffect.LoadStatus not found");
            var body = Expression.Block(new[] { fx },
                Expression.Assign(fx, Expression.Call(mgr, get, uid)),
                Expression.Condition(Expression.Equal(fx, Expression.Constant(null, get.ReturnType)),
                    Expression.Constant(-1),
                    Expression.Convert(Expression.Property(fx, statusPi), typeof(int))));
            _rpFxStatus = Expression.Lambda<Func<object, long, int>>(body, oMgr, uid).Compile();

            // scale(mgr, uid, s): ctx = GetEffectContext(uid); ctx.Scale = s; ctx.OffsetModel = None;
            //                     if GetEffect(uid).LoadStatus == ELoaded (3) → GetGo().transform.localScale = s.
            var ctxT = getCtx.ReturnType;
            var scalePi = ctxT.GetProperty("Scale", BindingFlags.Public | BindingFlags.Instance)
                          ?? throw new InvalidOperationException("EffectContext.Scale not found");
            var offModelPi = ctxT.GetProperty("OffsetModel", BindingFlags.Public | BindingFlags.Instance)
                             ?? throw new InvalidOperationException("EffectContext.OffsetModel not found");
            var getGo = get.ReturnType.GetMethod("GetGo", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                        ?? throw new InvalidOperationException("ZEffect.GetGo not found");
            var s = Expression.Parameter(typeof(Vector3), "s");
            var ctx = Expression.Variable(ctxT, "ctx");
            var go = Expression.Variable(getGo.ReturnType, "go");
            var scaleBody = Expression.Block(new[] { ctx, fx, go },
                Expression.Assign(ctx, Expression.Call(mgr, getCtx, uid)),
                Expression.IfThen(Expression.NotEqual(ctx, Expression.Constant(null, ctxT)),
                    Expression.Block(
                        Expression.Assign(Expression.Property(ctx, scalePi), s),
                        Expression.Assign(Expression.Property(ctx, offModelPi),
                            Expression.Constant(Enum.ToObject(offModelPi.PropertyType, 0), offModelPi.PropertyType)))),
                Expression.Assign(fx, Expression.Call(mgr, get, uid)),
                Expression.IfThen(
                    Expression.AndAlso(Expression.NotEqual(fx, Expression.Constant(null, get.ReturnType)),
                        Expression.Equal(Expression.Convert(Expression.Property(fx, statusPi), typeof(int)), Expression.Constant(3))),
                    Expression.Block(
                        Expression.Assign(go, Expression.Call(fx, getGo)),
                        Expression.IfThen(Expression.NotEqual(go, Expression.Constant(null, getGo.ReturnType)),
                            Expression.Assign(Expression.Property(Expression.Property(go, "transform"), "localScale"), s)))));
            _rpFxSetScale = Expression.Lambda<Action<object, long, Vector3>>(scaleBody, oMgr, uid, s).Compile();

            var goBody = Expression.Block(new[] { fx },
                Expression.Assign(fx, Expression.Call(mgr, get, uid)),
                Expression.Condition(Expression.Equal(fx, Expression.Constant(null, get.ReturnType)),
                    Expression.Constant(null, typeof(object)),
                    Expression.Convert(Expression.Call(fx, getGo), typeof(object))));
            _rpFxGo = Expression.Lambda<Func<object, long, object?>>(goBody, oMgr, uid).Compile();

            _rpFxMgrType = mgrT;
            _rpFxBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] rune glyph effects unavailable: {ex.Message}"); _rpFxBindOk = false; }
        return _rpFxBindOk;
    }
}
