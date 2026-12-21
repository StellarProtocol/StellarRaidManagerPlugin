using System;
using Stellar.Abstractions.Services;
using System.Globalization;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — Warnings drawn with the GAME'S OWN decal (2026-12-21, static research, NOT in-game verified) ──────
//
// Boss-Telegraph-Geometry.md "Game warning decal prefabs + shader": the game's red telegraph is a prefab with the
// `BlueProtocol/EarlyWarning` projected-decal shader — circles / fans / donuts `p_fx_yujing_shanxing`, boxes
// `p_fx_yujing_juxing_1` (starts at its root and runs +Z). Recipe here:
//   • ONE invisible carrier model (ModelTable 4 "虚拟体", like Fields.cs) at the replay anchor, identity rotation. Each shown
//     warning = ZEffectManager.AddWeaponEffect(carrier, Default, prefab, "root_point", 0, EBody, offset, rot, true, 0) (Runes.cs
//     _rpFxAddAt) with offset = warning position − carrier position and rot = the warning yaw: the game's own mount path
//     places it (the rune glyphs proved offsets / rotation on a placed model), the carrier follows Place at / Lift.
//   • Size through the effect context (Runes.cs _rpFxSetScale: ctx.Scale + OffsetModel None so the offset is NOT scaled) and
//     again on the GameObject once loaded. Fan / circle: the shader draws inside object radius 0.48 → localScale =
//     (R / 0.48, 2, R / 0.48), R = recorded scale.x / 2 (the recorded scale is the DIAMETER). Box: (W, 4, L). The Y scale only
//     has to cover the floor (projector height; ≥ 1 needed for the up-facing test).
//   • Shader parameters — exact route first: the warning's own WarningEffectData (ZBattleDataMgr.TryGetShowDataCore(show,
//     ESkill / EBuff / EBullet) → TryGetShowDataList(0, EShowDataAssetType.EWarningEffect = 32) → TryCast) handed to the
//     effect's EffectBinder_Runtime.SetWarningParam(data) once loaded, then per tick SetWarningOverlayPercent(data, pct) +
//     SetWarningAlpha(a) — what ZEffect.updateWaring does for an entity-bound warning (Warnings.Game.Bind.cs).
//     Fallback (no data / no binder / the binder call threw): our own MaterialPropertyBlock writes (Get → modify → Set) of
//     _WarmingParms (N, 1 − SectorRange, progress, 0) fan / (1, 1, progress, 0) box, _WarmingFlag float[12] first N = 1
//     (REQUIRED or a fan draws nothing), _CenterPos (donut), _WarningFade, and the colours / _BaseLineScale only when the
//     data was read (otherwise the prefab material's own authored colours stay).
//   • Progress = frac((t − start) × WarningCount / duration) (the game's += dt × count / duration, wrapping) — computed from
//     the replay time so seek / pause stay exact; alpha fades to 0 over the last 0.2 s.
//   • Release (end, seek out, chip off, Unload): GameObject scale back to 1 and an EMPTY property block on every renderer
//     (the prefab instance is pooled — it must not come back red-and-scaled for the game), then RemoveEffect.
// FALLBACK to Warnings.cs's flat meshes, logged once with the reason (RpWnGameDead): the carrier does not load within
// RpLoadTimeoutMs, a prefab does not load within 2 s, AddWeaponEffect throws / returns 0, or the property-block route throws.
// Performance (§7): 10 Hz; per shown warning per tick two bound-delegate calls (binder) or one Get/Set per renderer (block);
// renderers are copied into a managed array once per warning (interop array indexers allocate); data looked up once per
// show id (cached incl. misses); ≤ RpWnPerTick spawns per tick; nothing written while paused (progress / alpha unchanged).
public sealed partial class Plugin
{
    private const string RpWnFxFan = "effect/common_new/warnning/p_fx_yujing_shanxing";
    private const string RpWnFxBox = "effect/common_new/warnning/p_fx_yujing_juxing_1";
    private const long   RpWnGameLoadMs = 2000;
    private const float  RpWnFanUnit = 0.48f, RpWnFanY = 2f, RpWnBoxY = 4f, RpWnFadeMs = 200f;

    private sealed partial class RpWnSlot
    {
        public long Uid, SpawnedAt;
        public bool Ready;
        public RpWnLook? Look;
        public object? Binder;                                  // EffectBinder_Runtime (exact route), null = property block
        public GameObject? FxGo;
        public Renderer[]? Rends;
        public Vector3 Scale;
        public Vector4 Parms;                                   // _WarmingParms without the progress (block route)
        public float Count = 1f, LastPct = -1f, LastAlpha = -1f;
    }

    private int _rpWnGame;                                      // 0 = not decided yet, 1 = game decal on, 2 = dead → flat meshes
    private object? _rpWnCarrier;
    private bool _rpWnCarrierPlaced;
    private long _rpWnCarrierBorn;
    private Vector3 _rpWnCarrierAt;
    private bool _rpWnGameLogged, _rpWnBinderDead;

    /// <summary>10 Hz from RpWarningsTick. True = handled here (drawn with the game decal, or waiting for its carrier);
    /// false = draw the flat meshes (the route is dead).</summary>
    private bool RpWnGameTick(ReplayWarn[] warns, int t)
    {
        if (_rpWnGame == 2) return false;
        if (!RpBind() || !RpFxBind() || _rpFxAddAt == null || _rpFxStatus == null || _rpFxGo == null || _rpFxSetScale == null)
        { RpWnGameDead("the model / effect helpers are unavailable"); return false; }
        long now = Environment.TickCount64;
        if (!RpWnCarrierReady(now)) return _rpWnGame != 2;
        var mgr = StellarInterop.GetSingleton(_rpFxMgrType!);
        if (mgr == null) return true;
        _rpWnGame = 1;
        for (int s = 0; s < RpWnMax; s++) _rpWn[s].Seen = false;
        int spawned = 0;
        for (int i = RpWnFirst(warns, t - _rp!.WarnMaxMs); i < warns.Length; i++)
        {
            ref readonly var w = ref warns[i];
            if (w.T > t) break;
            if (t >= w.T + w.DurMs) continue;
            int at = RpWnFind(i);
            if (at >= 0)
            {
                _rpWn[at].Seen = true;
                RpWnGameUpdate(_rpWn[at], in w, t, mgr, now);
                if (_rpWnGame == 2) return false;
                continue;
            }
            if (spawned >= RpWnPerTick) continue;
            int free = RpWnFree();
            if (free < 0) continue;                                 // all slots busy: shown once one ends
            spawned++;
            if (RpWnGameSpawn(_rpWn[free], in w, mgr, now)) { _rpWn[free].Warn = i; _rpWn[free].Seen = true; }
            if (_rpWnGame == 2) return false;
        }
        object? m = mgr;
        for (int s = 0; s < RpWnMax; s++)
        {
            var sl = _rpWn[s];
            if (sl.Warn < 0 || sl.Seen) continue;
            sl.Warn = -1;
            RpWnGameRelease(sl, ref m);
        }
        return true;
    }

    // The carrier: generated once, placed at the anchor with identity rotation once loaded, follows the anchor afterwards.
    private bool RpWnCarrierReady(long now)
    {
        if (_rpWnCarrier == null)
        {
            _rpWnCarrier = RpGenerate(RpModelVirtual);
            _rpWnCarrierBorn = now; _rpWnCarrierPlaced = false;
            if (_rpWnCarrier == null) RpWnGameDead($"carrier model {RpModelVirtual} could not be generated");
            return false;
        }
        var anchor = RpAnchorEff;
        if (!_rpWnCarrierPlaced)
        {
            bool loaded;
            try { loaded = _rpLoaded!(_rpWnCarrier); } catch { loaded = false; }
            if (!loaded)
            {
                if (now - _rpWnCarrierBorn > RpLoadTimeoutMs) RpWnGameDead($"carrier model {RpModelVirtual} did not load in {RpLoadTimeoutMs / 1000} s");
                return false;
            }
            try { _rpSetPos!(_rpWnCarrier, anchor); _rpSetRot!(_rpWnCarrier, Quaternion.identity); }
            catch (Exception ex) { RpWnGameDead("carrier place failed: " + ex.Message); return false; }
            _rpWnCarrierAt = anchor; _rpWnCarrierPlaced = true;
            return true;
        }
        if ((anchor - _rpWnCarrierAt).sqrMagnitude > 1e-4f)        // Place at / Lift moved the anchor: shown decals move along
        {
            try { _rpSetPos!(_rpWnCarrier, anchor); _rpWnCarrierAt = anchor; } catch { }
        }
        return true;
    }

    /// <summary>Recycles the carrier (Unload / route dead). Its decals must be released first (callers do).</summary>
    private void RpWnCarrierDrop()
    {
        if (_rpWnCarrier == null) return;
        RpRecycle(_rpWnCarrier);                                    // World.Bind.cs (Hide town layers back first)
        _rpWnCarrier = null; _rpWnCarrierPlaced = false;
    }

    private bool RpWnGameSpawn(RpWnSlot sl, in ReplayWarn w, object mgr, long now)
    {
        if (!RpWnPose(in w, out var at, out float yaw, out _)) return false;
        bool box = w.Type == 0;
        var look = RpWnLookOf(w.Show, w.Type);                      // Warnings.Game.Bind.cs (cached per show id)
        float r = w.ScaleX * 0.5f;                                  // recorded scale = DIAMETER for circles / fans
        sl.Scale = box ? new Vector3(w.ScaleX, RpWnBoxY, w.ScaleZ) : new Vector3(r / RpWnFanUnit, RpWnFanY, r / RpWnFanUnit);
        string path = box ? RpWnFxBox : RpWnFxFan;
        long uid;
        bool blk;
        try { uid = RpFxAddGuarded(mgr, _rpWnCarrier!, path, RpDbDefaultPoint, at - _rpWnCarrierAt, Quaternion.Euler(0f, yaw, 0f), "warning decal", out blk); }   // FxGuard.cs
        catch (Exception ex) { RpWnGameDead($"AddWeaponEffect '{path}' failed: {ex.InnerException?.Message ?? ex.Message}"); return false; }
        if (blk) return false;                                      // paused / cap: try on a later tick
        if (uid == 0) { RpWnGameDead($"AddWeaponEffect '{path}' returned no effect"); return false; }
        try { _rpFxSetScale!(mgr, uid, sl.Scale); } catch { }       // ctx.Scale + OffsetModel None (Runes.cs)
        int count = look.Count > 0 ? look.Count : w.Count;
        sl.Uid = uid; sl.SpawnedAt = now; sl.Ready = false; sl.Look = look; sl.Count = Math.Max(1, count);
        sl.LastPct = sl.LastAlpha = -1f;
        return true;
    }

    // Each tick while shown: wait for the load (≤ 2 s), set the parameters once, then progress + fade.
    private void RpWnGameUpdate(RpWnSlot sl, in ReplayWarn w, int t, object mgr, long now)
    {
        if (!sl.Ready)
        {
            int st;
            try { st = _rpFxStatus!(mgr, sl.Uid); } catch { st = -1; }   // EEffectLoadStatus: 3 ELoaded, 4 ELoadErr; −1 = none
            if (st != 3)
            {
                if (st == 4 || now - sl.SpawnedAt > RpWnGameLoadMs)
                    RpWnGameDead($"prefab '{(w.Type == 0 ? RpWnFxBox : RpWnFxFan)}' did not load within {RpWnGameLoadMs / 1000} s (status {st})");
                return;
            }
            if (!RpWnGameInit(sl, in w, mgr)) return;
        }
        float pct = (float)((t - w.T) * (double)sl.Count / Math.Max(1, w.DurMs) % 1.0);
        float a = Math.Clamp((w.T + w.DurMs - t) / RpWnFadeMs, 0f, 1f);
        if (pct == sl.LastPct && a == sl.LastAlpha) return;         // paused: nothing to write
        sl.LastPct = pct; sl.LastAlpha = a;
        if (sl.Binder != null)
        {
            try { _rpWnSetPct!(sl.Binder, sl.Look!.Data!, pct); _rpWnSetAlpha!(sl.Binder, a); return; }
            catch (Exception ex) { RpWnBinderFailed(ex); sl.Binder = null; try { RpWnMpbInit(sl, in w); } catch { } }
        }
        try { RpWnMpbTick(sl, pct, a); }                            // Warnings.Game.Bind.cs
        catch (Exception ex) { RpWnGameDead("property-block update failed: " + (ex.InnerException?.Message ?? ex.Message)); }
    }

    private bool RpWnGameInit(RpWnSlot sl, in ReplayWarn w, object mgr)
    {
        var go = _rpFxGo!(mgr, sl.Uid) as GameObject;
        if (go == null) { RpWnGameDead("the loaded decal has no GameObject"); return false; }
        sl.FxGo = go;
        string route;
        try
        {
            go.transform.localScale = sl.Scale;                      // ctx.Scale should already have done it — make sure
            var arr = go.GetComponentsInChildren<Renderer>(true);
            var rs = new Renderer[arr.Length];                       // managed copy: interop indexers allocate per access
            for (int i = 0; i < rs.Length; i++) rs[i] = arr[i];
            sl.Rends = rs;
            sl.Binder = null;
            route = RpWnTryBinder(sl);                               // Warnings.Game.Bind.cs: exact route, or why not
            if (sl.Binder == null) RpWnMpbInit(sl, in w);
        }
        catch (Exception ex) { RpWnGameDead("decal parameters failed: " + (ex.InnerException?.Message ?? ex.Message)); return false; }
        sl.Ready = true;
        if (!_rpWnGameLogged)
        {
            _rpWnGameLogged = true;
            var ls = sl.Rends.Length > 0 && sl.Rends[0] != null ? sl.Rends[0].transform.lossyScale : Vector3.zero;
            var p = go.transform.position;
            _services.Log.Info($"[MechReplay] warnings: game decal via {route} — first drawn: show {w.Show} type {w.Type} " +
                $"sector {w.Sector:0.##} num {w.Num} circle {w.Circle:0.##} count {sl.Count:0} size {w.ScaleX:0.##}×{w.ScaleZ:0.##} " +
                $"for {w.DurMs} ms → localScale ({sl.Scale.x:0.##}, {sl.Scale.y:0.##}, {sl.Scale.z:0.##}), {sl.Rends.Length} renderer(s), " +
                $"first renderer lossyScale ({ls.x:0.##}, {ls.y:0.##}, {ls.z:0.##}) → drawn radius 0.48 × {ls.x:0.##} = {0.48f * ls.x:0.##} m " +
                $"(recorded radius {w.ScaleX * 0.5f:0.##} m), at ({p.x:0.0}, {p.y:0.0}, {p.z:0.0}) yaw {go.transform.eulerAngles.y:0}; " +
                $"data: {sl.Look?.Why}{RpWnReadBack(sl)}");
        }
        return true;
    }

    /// <summary>One decal back to the game: scale 1 and an empty property block on its renderers (pooled), then RemoveEffect.</summary>
    private void RpWnGameRelease(RpWnSlot sl, ref object? mgr)
    {
        long uid = sl.Uid;
        if (uid == 0) return;
        try
        {
            if (sl.FxGo != null) sl.FxGo.transform.localScale = Vector3.one;
            if (sl.Rends != null) RpWnMpbClear(sl.Rends);
        }
        catch { }                                                   // the pooled object may already be gone
        RpKeepForgetFx(uid);                                        // Map.Town.Keep.cs: layers back before it is pooled
        try
        {
            mgr ??= _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
            if (mgr != null) _rpFxRemove!(mgr, uid);
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] warning decal RemoveEffect failed: {ex.InnerException?.Message ?? ex.Message}"); }
        sl.Uid = 0; sl.Ready = false; sl.Look = null; sl.Binder = null; sl.FxGo = null; sl.Rends = null;
    }

    // The game-decal route is off for this window: logged once, every decal released, the carrier recycled → flat meshes.
    private void RpWnGameDead(string why)
    {
        if (_rpWnGame == 2) return;
        _rpWnGame = 2;
        _services.Log.Warning($"[MechReplay] warnings: game decal unavailable ({why}) — drawing our own flat meshes");
        object? mgr = null;
        for (int s = 0; s < RpWnMax; s++)
        {
            var sl = _rpWn[s];
            if (sl.Uid == 0) continue;
            RpWnGameRelease(sl, ref mgr);
            sl.Warn = -1;
        }
        RpWnCarrierDrop();
    }

    private void RpWnBinderFailed(Exception ex)
    {
        if (_rpWnBinderDead) return;
        _rpWnBinderDead = true;
        _services.Log.Warning($"[MechReplay] warnings: EffectBinder_Runtime route failed ({ex.InnerException?.Message ?? ex.Message}) — " +
                              "writing the decal parameters through a MaterialPropertyBlock instead");
    }

    private static string RpWnF(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
