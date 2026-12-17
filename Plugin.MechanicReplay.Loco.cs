using System;

namespace Stellar.RaidManager;

// ── Mechanic Replay — idle / walk / run from the recorded speed (shared by the player summons and the boss / adds) ────
// Split from Plugin.MechanicReplay.Players.Anim.cs (500-LoC cap) so the boss & adds (Actors.cs) pick their locomotion
// state with exactly the rule the players use. This file only DECIDES the state; playing it is per kind (players lay ECS
// clips, Players.Anim.cs; actors go through ZModel.SetLuaAnimBase, Actors.Anim.cs).
// Speed: the replay knows the FUTURE, so it is measured over a CENTRED window — horizontal distance between the recording
// at t − 150 ms and t + 150 ms, over that REPLAY time (a seek or the playback speed never shows up as a speed spike); an
// end off the real samples (spawn / despawn / a hole) shrinks to t. EMA in real time, asymmetric: falling τ 60 ms, rising
// τ 150 ms. State: Idle | Walk < 3.0 m/s ≤ Run (±0.25 hysteresis); Idle is left above 0.6 m/s and entered below 0.4 m/s.
// Look-ahead (only on real samples — a held sample reads as standing): moved < 0.15 m from t to t + 250 ms → Idle AT ONCE
// (no EMA wait, no dwell); idle and moved ≥ 0.25 m next → the look-ahead speed may lift it to Walk / Run. Into Idle has
// no dwell; walk / run changes hold 150 ms. A paused replay → Idle at once.
// (Was a backward t − 250 ms window + symmetric τ 200 ms + idle at < 0.05 m/s + 200 ms dwell: ~1–1.3 s late stops.)
// All values are manual defaults (Rule 12), never learned.
// Performance (§7): per call = three binary-searched samples (+ their Covers checks), one MathF.Exp, compares.
public sealed partial class Plugin
{
    private const int   RpAnIdle = 0, RpAnWalk = 1, RpAnRun = 2;
    private const int   RpAnHalfMs = 150;                        // speed window = t ± this (replay time, centred)
    private const int   RpAnAheadMs = 250;                       // look-ahead for the stop / start rule (replay time)
    private const float RpAnStopM = 0.15f, RpAnGoM = 0.25f;      // m moved over the look-ahead: < stop = Idle now; ≥ go = may start
    private const float RpAnEmaUpMs = 150f, RpAnEmaDownMs = 60f; // speed smoothing τ (real time): rising / falling
    private const float RpAnIdleEnter = 0.4f, RpAnIdleLeave = 0.6f;   // m/s: walk/run → Idle below enter; Idle → walk above leave
    private const float RpAnWalkMax = 3.0f, RpAnHyst = 0.25f;    // m/s: walk ↔ run line ± hysteresis
    private const long  RpAnDwellMs = 150;                       // a new walk / run state must hold this long (real time); Idle: 0

    /// <summary>Locomotion state of one replay character: the applied state, a pending one + since when, the smoothed
    /// speed and when it was last stepped (real time).</summary>
    private sealed class RpLoco
    {
        public int Anim, PendAnim;
        public long PendSince, SpeedAt;
        public float Speed;

        public void Reset() { Anim = PendAnim = RpAnIdle; PendSince = SpeedAt = 0; Speed = 0f; }
    }

    /// <summary>The state the character should be in at replay time t (x / z = its position at t). Steps the speed EMA
    /// and the pending-state dwell; the caller applies a change and then sets <c>s.Anim = s.PendAnim = want</c>.</summary>
    private int RpLocoWant(RpLoco s, ReplayEnt e, float x, float z, int t, long now)
    {
        // Speed over a CENTRED replay window [t − RpAnHalfMs, t + RpAnHalfMs] (the replay knows the future, so no lag);
        // an end with no real samples (spawn / despawn / a hole / the recording's edge) shrinks to t itself.
        float v0 = 0f;
        if (_rpPlaying)
        {
            int ta = t - RpAnHalfMs, tb = t + RpAnHalfMs;
            float xa = x, za = z, xb = x, zb = z;
            if (!RpAnAt(e, ta, out xa, out za)) { ta = t; xa = x; za = z; }
            if (!RpAnAt(e, tb, out xb, out zb)) { tb = t; xb = x; zb = z; }
            if (tb - ta >= RpAnHalfMs) v0 = RpAnDist(xa, za, xb, zb) / ((tb - ta) / 1000f);
        }
        // Asymmetric EMA in real time: slowing down follows fast (τ RpAnEmaDownMs), speeding up stays smooth (τ RpAnEmaUpMs).
        if (s.SpeedAt == 0) s.Speed = v0;
        else s.Speed += (v0 - s.Speed) * (1f - MathF.Exp(-(now - s.SpeedAt) / (v0 < s.Speed ? RpAnEmaDownMs : RpAnEmaUpMs)));
        s.SpeedAt = now;

        if (!_rpPlaying) return RpAnIdle;                        // paused: stand at once
        // Look-ahead: where the character is RpAnAheadMs from now (only on real samples — a held sample reads as standing).
        float ahead = -1f;                                       // m moved over the look-ahead; < 0 = unknown
        if (RpAnAt(e, t + RpAnAheadMs, out float xf, out float zf)) ahead = RpAnDist(x, z, xf, zf);
        int target;
        if (ahead >= 0f && ahead < RpAnStopM)
        {
            target = RpAnIdle;                                   // stopped / about to stop: no EMA wait
            if (v0 < s.Speed) s.Speed = v0;
        }
        else
        {
            float a = s.Anim >= RpAnWalk ? RpAnIdleEnter : RpAnIdleLeave;
            float b = RpAnWalkMax + (s.Anim == RpAnRun ? -RpAnHyst : RpAnHyst);
            // Starting: clearly moving next → the faster of the two readings may lift it off Idle (normal dwell).
            float v = s.Anim == RpAnIdle && ahead >= RpAnGoM ? MathF.Max(s.Speed, ahead / (RpAnAheadMs / 1000f)) : s.Speed;
            target = v < a ? RpAnIdle : v < b ? RpAnWalk : RpAnRun;
        }
        if (target == s.Anim) { s.PendAnim = s.Anim; return s.Anim; }
        if (target != s.PendAnim) { s.PendAnim = target; s.PendSince = now; }
        // Into Idle at once; any other change must hold RpAnDwellMs.
        return target == RpAnIdle || now - s.PendSince >= RpAnDwellMs ? target : s.Anim;
    }

    // Position at replay time t, only where the entity exists AND the recording has real samples (ReplayEnt.Covers).
    private static bool RpAnAt(ReplayEnt e, int t, out float x, out float z)
    {
        x = z = 0f;
        return t >= e.SpawnT && t < e.DespawnT && e.Covers(t) && e.TrySample(t, out x, out _, out z, out _);
    }

    private static float RpAnDist(float x0, float z0, float x1, float z1)
    {
        float dx = x1 - x0, dz = z1 - z0;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private static string RpAnName(int a) => a == RpAnRun ? "run" : a == RpAnWalk ? "walk" : "idle";
}
