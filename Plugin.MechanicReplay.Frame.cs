using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — the per-frame VISUAL pass (smooth motion while playing) ────────────────────────────────────────
//
// At 10 Hz alone the replay stepped visibly at 60 fps (a runner moved ~40 cm per tick, the outer ring ~48 cm of arc). So
// while a replay is PLAYING, one IFramework.Update handler advances the clock (RpAdvance — the same Stopwatch the 10 Hz
// tick reads, so _rpT stays the single authoritative time and nothing double-counts; seek / pause / speed / end-of-file
// keep working through the existing RpSeek / RpTogglePlay / RpSetSpeed) and then:
//   • writes each ring's recorded yaw (linear, World.cs RpRingsApply);
//   • moves every Ready + already-placed player summon to ReplayEnt.TrySampleSmooth (curve through the samples) with a
//     gently turning yaw (RpPlSmoothYaw).
// Everything else stays at 10 Hz in ReplayTick: summon requests / presence / release, walk-run choice (Players.Anim.cs),
// the first placement of a new summon, ring model load + placement, rune glyphs, the minimap and the UI.
// PERFORMANCE EXCEPTION (Plugin-Performance-Rules §1 "≤ 10 Hz"): per-frame work is allowed here ONLY because this is a
// Developer-Mode dev tool, and the handler is subscribed only while a replay is loaded AND playing AND Developer Mode is on
// AND something is out in the world (objects, summons or actors) — never during normal raid play. Cost: ≤ 20 MoveTo + 3
// rotation writes + ≤ 24 actor position / rotation writes per frame; no allocation (fixed arrays, foreach over arrays, bound delegates, Position3D by value).
// Paused → unsubscribed, the 10 Hz tick does the (epsilon-gated) writes, so a paused replay costs nothing per frame.
// Subscription is STATE-based (RpSyncFrame compares want vs _rpFrameSub): called on load / unload / play-pause and every
// 10 Hz tick, so Developer Mode off, scene change, window close and dispose (all → UnloadReplay) drop it; no double +=.
public sealed partial class Plugin
{
    private const float RpPlFrameMoveEps = 0.001f, RpPlFrameYawEps = 0.05f;   // per-frame: tiny, so no visible stepping
    private const float RpRingFrameEps = 0.01f, RpRingTickEps = 0.05f;        // ring yaw (degrees)
    private const float RpPlYawTauMs = 120f;                 // yaw follow time constant, in REPLAY ms (scales with speed)
    private const double RpPlYawSnapMs = 500;                // replay time jumped more than this (seek) → snap the yaw

    private bool _rpFrameSub;

    private void RpSyncFrame()
    {
        bool want = _rp != null && _devMode && _rpPlaying && (_rpWorldOn || _rpPlLive > 0 || _rpActLive > 0 || _rpDmLive > 0);
        if (want == _rpFrameSub) return;
        _rpFrameSub = want;
        if (want) _services.Framework.Update += OnRpFrame;
        else      _services.Framework.Update -= OnRpFrame;
    }

    private void OnRpFrame(float dt)
    {
        try
        {
            // State may have flipped since the last RpSyncFrame (end of file, Developer Mode off before the tick unloads):
            // do nothing — the next 10 Hz tick unsubscribes.
            if (_rp == null || !_rpPlaying || !_devMode) return;
            RpAdvance();
            double t = _rpT;
            RpRingsApply((int)t, RpRingFrameEps);
            RpPlayersMove(t);
            RpActorsMove(t);                                   // Actors.cs: boss / adds
            RpDummiesMove(t);                                // Dummies.cs: mechanic-dummy carriers
            RpLinksMove();                                     // Links.cs: link lines follow those models
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] frame pass failed: {ex.Message}"); UnloadReplay(); }
    }

    // Per frame: every Ready summon that the 10 Hz tick already placed (a fresh one is placed by the tick first).
    private void RpPlayersMove(double t)
    {
        if (_rpPl.Length == 0 || !_rpPlayers || !_rpHasAnchor) return;
        Vector3 origin = RpOrigin();
        foreach (var p in _rpPl)
        {
            var h = p.H;
            if (h == null || !p.Placed || h.State != SummonState.Ready) continue;
            if (t < p.Ent.SpawnT || t >= p.Ent.DespawnT) continue;   // the tick releases it after the grace
            RpPlMove(p, t, origin, RpPlFrameMoveEps, RpPlFrameYawEps);
        }
    }

    // One summon to the smooth sample at t (shared by the frame pass and the 10 Hz tick). MoveTo only past the epsilons.
    private void RpPlMove(RpPlayer p, double t, Vector3 origin, float eps, float yawEps)
    {
        if (!p.Ent.TrySampleSmooth(t, out float x, out float y, out float z, out float yaw)) return;
        yaw = RpPlSmoothYaw(p, yaw, t);
        var at = RpAnchorEff + new Vector3(x - origin.x, y - origin.y - p.Sink, z - origin.z);   // Sink: Deaths.cs fallback
        if (p.Placed && (at - p.Last).sqrMagnitude < eps * eps
            && MathF.Abs(ReplayEnt.LerpYaw(p.LastYaw, yaw, 1f) - p.LastYaw) < yawEps) return;
        p.Last = at; p.LastYaw = yaw; p.Placed = true;
        p.H!.MoveTo(new Position3D(at.x, at.y, at.z), yaw);
    }

    // Gentle turning: exponential approach (shortest arc) toward the recorded yaw, time constant RpPlYawTauMs of REPLAY
    // time — so it is frame-rate independent, scales with the playback speed, and freezes while paused (Δt = 0). Snaps on a
    // fresh placement, a backwards / large seek, or before any yaw is known. NaN target (yaw not recorded) → keep turning
    // state as is.
    private static float RpPlSmoothYaw(RpPlayer p, float target, double t)
        => RpSmoothYaw(ref p.YawS, ref p.YawT, p.Placed, p.LastYaw, target, t);

    // The same rule for any replay character (players here, boss / adds in Actors.cs): yawS / yawT = its smoothing state.
    private static float RpSmoothYaw(ref float yawS, ref double yawT, bool placed, float lastYaw, float target, double t)
    {
        double dt = t - yawT;
        yawT = t;
        if (float.IsNaN(target)) return float.IsNaN(yawS) ? (yawS = lastYaw) : yawS;
        if (!placed || float.IsNaN(yawS) || dt < 0 || dt > RpPlYawSnapMs) return yawS = ReplayEnt.WrapYaw(target);
        float k = 1f - MathF.Exp(-(float)dt / RpPlYawTauMs);
        return yawS = ReplayEnt.WrapYaw(ReplayEnt.LerpYaw(yawS, target, k));
    }
}
