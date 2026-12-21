using System;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Mechanic objects: the scene's mechanic objects as the game's own models, LOCAL ──
//
// "Mechanic objects" ON + a recording whose scene has an object set (Scene.cs RpObjSets — today Twilight's Edge: the three
// rune-wheel ring models 103401 / 103402 / 103403; MonsterTable ModelID = the monster id; ESimple → a classic
// ZModelSimple, so the Normal creator — never ECS). They come out with the recording (no separate step) and are made with
// ZSingleton<Panda.ZGame.ZModelManager>.GenerateModel(modelId, inCutscene false, EModelCreator.Normal, null,
// EModelLod.ELod0, isManualUpdate false) (dump.cs 264409). Nothing goes to the server: a local model, no entity.
// Placement: once Loaded, ONE position write — the replay centre (Scene.cs _rpCentre) maps to the EFFECTIVE anchor
// (RpAnchorEff: "My position" = 12 m ahead of the local player, on their ground height, + 30 m while "Lift above town" is
// on), each ring at its recorded offset from the centre. Rings, rune glyphs (on the rings), player summons and the raid map
// (Map.Move.cs) all place through RpAnchorEff — never _rpAnchor directly.
// Rotation: Quaternion.Euler(0, recordedYaw, 0) — the recorder's yaw IS Unity's: forward = (sin yaw, 0, cos yaw), 0 = +Z,
// clockwise from above (MechanicCalloutTracker.TryGoYaw) — written per frame while playing (Plugin.MechanicReplay.Frame.cs),
// at 10 Hz while paused, each time only when it moved past a small epsilon (RpRingsApply).
// Writes go through the INSTANCE ZModel.SetAttrGoPosition(Vector3) / SetAttrGoRotation(Quaternion) (by value, dump.cs
// 262560 / 262568 — the KB-recommended form, ECS-Animation-Rukhanka.md "Repositioning a photo copy"), bound once into
// typed delegates (no per-frame Invoke / boxing). The static EntityAttrExtensions overloads take `in` structs; the
// ZEntity ones would touch a real entity — neither is used. Nothing is Harmony-patched.
// Visibility: after load, ZModelHelper.SetRenderLayerMaskByRenderType(model, RENDERING_LAYER_MASK_DEFAULT, All) once
// (harmless if already default). If the models still don't draw, the next step is the layer fix (SetAttrGoLayer) from
// ECS-Animation-Rukhanka.md — not applied blind because a wrong layer changes collisions. The collision floor 103404 /
// 103405 is never spawned. Players: summoned as their real characters (Plugin.MechanicReplay.Players.cs, same anchor
// transform). Boss / adds: Actors.cs (same model binding, World.Bind.cs).
// Every model is recycled (RecycleModelByLua, RecycleModel fallback) on Unload / window close / scene change /
// Developer Mode off / dispose (UnloadReplay → RemoveReplayWorld).
public sealed partial class Plugin
{
    private const float RpAnchorAhead = 12f;
    private const float RpLiftM = 30f;                        // "Lift above town": town buildings stop poking through
    private const long  RpLoadTimeoutMs = 10_000;

    private sealed class RpModel { public object? Model; public bool Placed, Shown; public float LastYaw = float.NaN; public long Born, RetryAt; }
    // One per object of the loaded set (_rpObj.Bases, same index); sized on spawn, emptied with the world.
    private RpModel[] _rpModels = Array.Empty<RpModel>();
    private ReplayEnt?[] _rpRingEnt = Array.Empty<ReplayEnt?>();
    private Vector3 _rpAnchor;
    private bool _rpHasAnchor, _rpWorldOn;                    // _rpWorldOn = the ring models are wanted / out
    private bool _rpLift = false;                             // SHOW IN WORLD "Lift above town" (session only, like the chips)

    /// <summary>Where the recording's arena centre lands in the world: the anchor, lifted while "Lift above town" is on.
    /// The ONE accessor every placement uses (rings, summons, raid map, camera Overview).</summary>
    private Vector3 RpAnchorEff => _rpLift ? _rpAnchor + new Vector3(0f, RpLiftM, 0f) : _rpAnchor;

    // ── anchor ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void RpPlaceAnchor()
    {
        _rpHasAnchor = false;
        if (!_mechTracker.TryLocalPose(out var p, out float yaw)) { _services.Log.Warning("[MechReplay] no local position — rings not placed"); return; }
        float r = yaw * MathF.PI / 180f;
        _rpAnchor = new Vector3(p.x + MathF.Sin(r) * RpAnchorAhead, p.y, p.z + MathF.Cos(r) * RpAnchorAhead);
        _rpHasAnchor = true;
    }

    // "My position": re-anchor 12 m ahead of where I stand now; placed models move there on the next tick. Locked while the
    // free camera is on (the camera's start pose and leash were taken from this anchor / my position).
    private void RpPlaceHere()
    {
        if (_rp == null || RpCamActive) return;
        RpPlaceAnchor();
        RpAnchorMoved("my position");
    }

    // "Lift above town" chip.
    private void RpSetLift(bool on)
    {
        if (on == _rpLift) return;
        _rpLift = on;
        if (_rp != null) RpAnchorMoved(on ? "lift on" : "lift off");
    }

    // The effective anchor moved: rings re-place on the next tick, summons follow on their next move (the target moved past
    // the move epsilon), the raid map shifts by the difference (Map.Move.cs).
    private void RpAnchorMoved(string why)
    {
        foreach (var m in _rpModels) m.Placed = false;
        ApplyReplayWorld();                                    // spawns them if the first anchor read had failed
        RpMapApplyOffset(why);
    }

    // ── spawn / remove ────────────────────────────────────────────────────────────────────────────────────────────
    private void ApplyReplayWorld()
    {
        RpFxArmRebuild();                                      // FxGuard.cs: world / chip change → one rebuild window even while paused
        var set = _rpObj;
        bool want = _rp != null && set != null && _rpObjects && _rpHasAnchor && _devMode;
        if (!want) { RemoveReplayWorld(); return; }
        if (!RpBind()) return;
        if (_rpModels.Length != set!.Bases.Length)
        {
            _rpModels = new RpModel[set.Bases.Length];
            for (int i = 0; i < _rpModels.Length; i++) _rpModels[i] = new RpModel();
            _rpRingEnt = new ReplayEnt?[set.Bases.Length];
        }
        // Models are generated by RpWorldTick only while an entity of that base is alive at the replay time (12-22).
        _rpWorldOn = true;
        RpSyncFrame();                                         // Frame.cs: per-frame pass if playing
    }

    private void RemoveReplayWorld()
    {
        _rpWorldOn = false;                                    // the frame pass skips the rings from now on
        RpRunesClear();                                       // glyph effects off BEFORE their models are recycled
        foreach (var m in _rpModels)
        {
            if (m.Model != null) RpRecycle(m.Model);
            m.Model = null; m.Placed = m.Shown = false; m.LastYaw = float.NaN;
        }
        _rpModels = Array.Empty<RpModel>(); _rpRingEnt = Array.Empty<ReplayEnt?>();
        Array.Clear(_rpRingLayout); Array.Clear(_rpRingLit);
    }

    // 10 Hz part (ReplayTick): which recorded ring entity is live now, load timeouts, the one-time placement.
    private void RpWorldTick()
    {
        var set = _rpObj;
        if (!_rpWorldOn || _rp == null || set == null) return;
        int t = (int)_rpT;
        long now = Environment.TickCount64;
        for (int i = 0; i < _rpModels.Length; i++)
        {
            int baseId = set.Bases[i];
            var m = _rpModels[i];
            // A model only while the recording has an entity of this base ALIVE at t (spawn → despawn; a seek follows on the
            // next tick). Bases the recording never holds are never spawned (Scene.cs _rpObjPresent).
            var alive = i < _rpObjPresent.Length && _rpObjPresent[i] ? _rp.FindBase(baseId, t) : null;
            if (alive == null)
            {
                if (m.Model != null)
                {
                    if (set.Runes && i < 3) RpFxClearRing(i);  // Runes.cs: its glyph effects BEFORE the model is pooled
                    RpRecycle(m.Model);
                    m.Model = null; m.Placed = m.Shown = false; m.LastYaw = float.NaN;
                }
                _rpRingEnt[i] = null;
                if (set.Runes && i < 3) RpRingState(i, null, t);
                continue;
            }
            _rpRingEnt[i] = alive;
            if (set.Runes && i < 3) RpRingState(i, alive, t);
            if (m.Model == null)
            {
                if (now < m.RetryAt) continue;
                m.Model = RpGenerate(baseId);                  // ESimple object models: ModelID == the monster id
                m.Placed = m.Shown = false; m.LastYaw = float.NaN; m.Born = now;
                if (m.Model == null) m.RetryAt = now + 15_000;
                continue;
            }
            if (m.Placed) continue;
            bool loaded;
            try { loaded = _rpLoaded!(m.Model); } catch { loaded = false; }
            if (!loaded)
            {
                if (now - m.Born > RpLoadTimeoutMs)
                { _services.Log.Warning($"[MechReplay] object model {baseId} did not load"); RpRecycle(m.Model); m.Model = null; m.RetryAt = now + 15_000; }
                continue;
            }
            var ring = _rpRingEnt[i] ?? _rp.FindBase(baseId, int.MaxValue / 2) ?? FirstOfBase(baseId);
            Vector3 off = Vector3.zero;
            if (ring != null && ring.X.Length > 0)
                off = new Vector3(ring.X[0], ring.Y[0], ring.Z[0]) - _rpCentre;   // its recorded offset from the replay centre
            try
            {
                if (!m.Shown) { m.Shown = true; RpShow(m.Model); }          // first placement: visibility pass once
                _rpSetPos!(m.Model, RpAnchorEff + off);
                m.Placed = true;
            }
            catch (Exception ex) { _services.Log.Warning($"[MechReplay] place failed: {ex.Message}"); RpRecycle(m.Model); m.Model = null; m.RetryAt = now + 15_000; }
        }
        if (set.Runes) RpRunesTick(now);                       // Runes.cs: glyph effects follow the recorded ring buffs
    }

    private ReplayEnt? FirstOfBase(int baseId)
    {
        var all = _rp?.Of(baseId);
        return all != null && all.Length > 0 ? all[0] : null;
    }

    // ── rune state per ring (drives the glyph effects, Plugin.MechanicReplay.Runes.cs) ─────────────────────────────
    // The bare ring models show NO rune glyphs: in game the glyphs appear only while the mechanic runs, played by the
    // ring entity's buffs (user 2026-12-16). The recording keeps each ring entity's buffs over time (ReplayEnt.Buffs:
    // arrangement 829502 / 03 / 04, lit 829513-15 / 829521-23), and this tick resolves them per ring at the replay time;
    // RpRunesTick then adds / removes the matching game effects on _rpModels[i].Model when the state changed.
    private readonly int[] _rpRingLayout = new int[3], _rpRingLit = new int[3];

    private void RpRingState(int i, ReplayEnt? ring, int t)
    {
        int layout = ring != null && ring.BuffAt(829502, 829504, t, out var a) ? a.Id : 0;
        int lit = ring != null && (ring.BuffAt(829513, 829515, t, out var b) || ring.BuffAt(829521, 829523, t, out b)) ? b.Id : 0;
        if (layout == _rpRingLayout[i] && lit == _rpRingLit[i]) return;
        _rpRingLayout[i] = layout; _rpRingLit[i] = lit;
        if (McDiag.Logs) McDiag.Info($"[MechReplay] ring {i} t={t / 1000}s layout={layout} lit={lit}");
    }

    // Writes each placed ring's recorded yaw (LINEAR — the rings turn at a constant rate) when it moved by ≥ eps degrees.
    // Per frame while playing (Frame.cs), else from the 10 Hz tick (paused / scrubbing).
    private void RpRingsApply(int t, float eps)
    {
        if (!_rpWorldOn) return;
        for (int i = 0; i < _rpModels.Length; i++)
        {
            var m = _rpModels[i];
            var ring = _rpRingEnt[i];
            if (m.Model == null || !m.Placed || ring == null) continue;
            if (!ring.TrySample(t, out _, out _, out _, out float yaw) || float.IsNaN(yaw)) continue;
            if (!float.IsNaN(m.LastYaw) && MathF.Abs(yaw - m.LastYaw) < eps) continue;
            m.LastYaw = yaw;
            _rpSetRot!(m.Model, Quaternion.Euler(0f, yaw, 0f));
        }
    }
}
