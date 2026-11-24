using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mirror Judgment mirrors — 6 fixed slots around the disc; a slot is LIT while its mirror monster (34007 / 34008 /
// 34030) carries 884827 (lit sets alternate {0°, 120°, −120°} ↔ {180°, 60°, −60°}).
//   Mirror Ring — dummies 3400019 spawn at the LIT mirrors (yaw → centre), cast 3400068 "镜子月环" (warn 340006801, donut,
//     3 s) → instant kill ("Zero-Degree Burst"). An ice wall in front of a lit mirror stops its ring from spawning at all.
//     PLANNING (after a Blizzard Mark / Ice Tether, before any 3400019): each lit mirror gets a marker, green = blocked (a
//     wall within MjRingBlockM on the centre side) / red = will fire. LIVE: each spawned ring's danger annulus (around
//     the mirror, clipped to the disc) so the safe gaps show; row "Mirror Ring" 3.0 s; MOVE inside a spawned area.
//   Mirror Beam — one row, two phases. Step 1: clones 34031 at the previously-lit slots cast 3400014 (warn 3 s); each
//     clone's yaw = bearing to its target (the player within ±MjBeamAimDeg, nearest) and the line FOLLOWS the target →
//     drawn live clone → target; target = row name (on-me "Mirror Beam — YOU", info only), OTHERS on a line → MOVE OUT.
//     Step 2: the newly lit mirrors fire it again — 3 dummies 3400007 per lit mirror (warn 5 s, "Frostbeam") = ONE wide
//     strip per lit mirror through the centre; phase "Mirror Repeat in Xs"; MOVE inside a strip.
internal sealed partial class MechanicCalloutTracker
{
    private readonly bool[] _mjLit = new bool[6];
    private int _mjLitMask = -1;                       // last logged lit set (developer log on change)

    // Mirror Ring planning: until this tick (refreshed while a Blizzard Mark / Ice Tether buff is up); 0 = off.
    private long _ringPlanUntil;
    private readonly bool[] _ringBlocked = new bool[6];
    private int _ringBlockedMask = -1;
    private long _ringT0;                              // earliest live ring dummy spawn (0 = none)
    private long _ringLastSpawn;                       // latest ring dummy spawn ever seen this scene (0 = none)

    private sealed class BeamCycle
    {
        public long T0;
        public string Key = "";
        public readonly Dictionary<long, long> Target = new();   // clone uuid → target player uuid (0 = not matched yet)
        public long Fire1 => T0 + (long)(MjBeamSec * 1000f);
        public long Fire2;                                       // step-2 fire (estimate until the repeat dummies show)
        public bool RepeatSeen;
    }
    private BeamCycle? _beam;
    private long _beamSeenTick;                        // last processed step-1 cast tick
    private long _repeatT0;                           // earliest live repeat dummy spawn of the current step 2 (0 = none)

    private void ResetMirrorMirrors()
    {
        Array.Clear(_mjLit); _mjLitMask = -1; _ringPlanUntil = 0; Array.Clear(_ringBlocked); _ringBlockedMask = -1;
        _ringT0 = 0; _ringLastSpawn = 0; _beam = null; _beamSeenTick = 0; _repeatT0 = 0;
    }

    private void MirrorSlotsUpdate()
    {
        Array.Clear(_mjLit);
        foreach (var b in _buffs)
        {
            if (b.BaseId != MjLitBuff || Ent(b.Target) is not { HasPos: true } m || !MjIsMirror(m.MonsterId)) continue;
            int s = MjSlotOf(m.Pos.x, m.Pos.z);
            if (s >= 0) _mjLit[s] = true;
        }
        if (McDiag.Logs) MjLogLit();
    }

    // ── Mirror Ring ──────────────────────────────────────────────────────────────────────────────────────────
    private void MirrorRingRows(long now)
    {
        // Only marks applied AFTER the last ring spawn arm the plan: the 20 s Blizzard buff outlives the ring it set up,
        // and must not bring the markers back once that ring has gone.
        foreach (var b in _buffs)
            if ((b.BaseId == MjBlizzardBuff || b.BaseId == MjTetherBuff) && Ent(b.Target) is { IsPlayer: true }
                && (_ringLastSpawn == 0 || MjBuffTick(b, now) > _ringLastSpawn + 1000))
                _ringPlanUntil = now + (long)(MjRingPlanHoldSec * 1000f);

        long ms = (long)(MjRingSec * 1000f);
        _ringT0 = 0;
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjRingDummy || !e.HasPos) continue;
            long t0 = MjSince(e);
            if (now - t0 >= ms) continue;
            if (_ringT0 == 0 || t0 < _ringT0) _ringT0 = t0;
            if (t0 > _ringLastSpawn) _ringLastSpawn = t0;
            if (McDiag.Logs) MjLogRingFired(e, t0);
            if (MjLocalOk && InRingDanger(e.Pos.x, e.Pos.z, _localPos.x, _localPos.z)) MjOffer("Mirror Ring", MjKeyRing, t0 + ms);
        }
        if (_ringT0 > 0)
        {
            _ringPlanUntil = 0;                            // a ring spawned → planning is over
            Upsert(MjKeyRing, MjGroup, "Mirror Ring", 3, 160, 0, ms, _ringT0);
        }
        // Planning markers: blocked = an ice wall within MjRingBlockM of the lit mirror, on its centre side.
        if (now < _ringPlanUntil)
            for (int s = 0; s < 6; s++) _ringBlocked[s] = _mjLit[s] && SlotBlocked(s);
        if (McDiag.Logs) MjLogRingPlan(now < _ringPlanUntil);
    }

    private static bool InRingDanger(float mx, float mz, float px, float pz)
    {
        float d = MjDist(px, pz, mx, mz);
        return d >= MjRingInnerM && d <= MjRingOuterM;
    }

    private bool SlotBlocked(int s)
    {
        float mx = MjSlotX[s], mz = MjSlotZ[s], cx = MjCx - mx, cz = MjCz - mz;
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjWallDummy || !e.HasPos) continue;
            float wx = e.Pos.x - mx, wz = e.Pos.z - mz;
            if (wx * wx + wz * wz <= MjRingBlockM * MjRingBlockM && wx * cx + wz * cz > 0f) return true;
        }
        return false;
    }

    // ── Mirror Beam ──────────────────────────────────────────────────────────────────────────────────────────
    private void MirrorBeamRows(long now)
    {
        // Step-1 casts → cycle (casts within MjBeamJoinMs of its first join it). Each cast is processed once: the cast log
        // keeps old entries, so only casts after the last processed tick count (a finished cycle never resurrects).
        long maxTick = _beamSeenTick;
        foreach (var c in _casts)
        {
            if (c.SkillId != MjBeamSkill || c.Tick <= _beamSeenTick || Ent(c.Caster) is not { MonsterId: MjBeamClone }) continue;
            if (c.Tick > maxTick) maxTick = c.Tick;
            if (_beam == null || c.Tick - _beam.T0 > MjBeamJoinMs)
            {
                _beam = new BeamCycle { T0 = c.Tick, Key = MjKeyBeamPrefix + c.Tick };
                _beam.Fire2 = c.Tick + (long)(MjRepeatAfterSec * 1000f);
                if (McDiag.Logs) MjLogBeamCycle(_beam.T0);
            }
            _beam.Target.TryAdd(c.Caster, 0);
        }
        _beamSeenTick = maxTick;

        // Step-2 repeat dummies (any cycle): earliest live spawn; fire = spawn + 5 s.
        long repMs = (long)(MjRepeatSec * 1000f);
        _repeatT0 = 0;
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjRepeatDummy || !e.HasPos) continue;
            long t0 = MjSince(e);
            if (now - t0 >= repMs) continue;
            if (_repeatT0 == 0 || t0 < _repeatT0) _repeatT0 = t0;
        }

        var cy = _beam;
        if (cy != null)
        {
            if (_repeatT0 > cy.T0)
            {
                cy.Fire2 = _repeatT0 + repMs;
                if (!cy.RepeatSeen) { cy.RepeatSeen = true; if (McDiag.Logs) MjLogBeamRepeat(cy.T0, _repeatT0); }
            }
            if (now >= cy.Fire2) { _beam = cy = null; }
        }
        if (cy != null)
        {
            BeamMatchTargets(cy, now);
            var a = Upsert(cy.Key, MjGroup, "Mirror Beam", 5, 161, 0, cy.Fire2 - cy.T0, cy.T0);
            a.PhaseSplitSec = (cy.Fire2 - cy.Fire1) / 1000f;
            a.Phase1 = ""; a.Phase2 = "rm.mech.fmt.mirrorRepeat";
            foreach (var t in cy.Target.Values) if (t != 0) AddTarget(a, t);
            if (now < cy.Fire1 && MjLocalOk) BeamMoveOut(cy);
        }
        else if (_repeatT0 > 0)
        {
            // Step 2 seen without a step-1 cycle (casts missed): the repeat alone, phase 2 for its whole length.
            var a = Upsert(MjKeyBeamPrefix + "repeat", MjGroup, "Mirror Beam", 5, 161, 0, repMs, _repeatT0);
            a.PhaseSplitSec = MjRepeatSec; a.Phase1 = ""; a.Phase2 = "rm.mech.fmt.mirrorRepeat";
        }

        // Step-2 MOVE: inside a lit mirror's strip.
        if (_repeatT0 > 0 && MjLocalOk)
            foreach (var e in _ents.Values)
            {
                if (e.MonsterId != MjRepeatDummy || !e.HasPos || now - MjSince(e) >= repMs) continue;
                if (InRepeatStrip(e.Pos.x, e.Pos.z, _localPos.x, _localPos.z))
                { MjOffer("Mirror Beam", cy?.Key ?? MjKeyBeamPrefix + "repeat", _repeatT0 + repMs); break; }
            }
    }

    // Unmatched clones: the player whose bearing from the clone is within ±MjBeamAimDeg of the clone's yaw, nearest.
    private void BeamMatchTargets(BeamCycle cy, long now)
    {
        if (now >= cy.Fire1) return;
        foreach (var kv in cy.Target)
        {
            if (kv.Value != 0 || Ent(kv.Key) is not { HasPos: true } c || float.IsNaN(c.Facing)) continue;
            long best = 0; float bestD = float.MaxValue;
            foreach (var p in _ents.Values)
            {
                if (!p.IsPlayer || !p.HasPos || p.IsDead) continue;
                float dx = p.Pos.x - c.Pos.x, dz = p.Pos.z - c.Pos.z, d = MathF.Sqrt(dx * dx + dz * dz);
                if (d < 0.5f) continue;
                float bearing = MathF.Atan2(dx, dz) * 180f / MathF.PI;
                if (MathF.Abs(Norm180(bearing - c.Facing)) <= MjBeamAimDeg && d < bestD) { bestD = d; best = p.Uuid; }
            }
            if (best == 0) continue;
            _beamMatched.Add((kv.Key, best));
        }
        foreach (var (clone, target) in _beamMatched)
        {
            cy.Target[clone] = target;
            if (McDiag.Logs) MjLogBeamTarget(cy.T0, clone, target);
        }
        _beamMatched.Clear();
    }
    private readonly List<(long Clone, long Target)> _beamMatched = new();

    // Someone else's line (clone → that target's live position) under the local player → MOVE OUT.
    private void BeamMoveOut(BeamCycle cy)
    {
        float hw = MjBeamWidthM / 2f;
        foreach (var kv in cy.Target)
        {
            if (kv.Value == 0 || MjIsLocal(kv.Value)) continue;
            if (Ent(kv.Key) is not { HasPos: true } c || Ent(kv.Value) is not { HasPos: true } t) continue;
            float dx = t.Pos.x - c.Pos.x, dz = t.Pos.z - c.Pos.z, len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.5f) continue;
            if (MjInStrip(_localPos.x, _localPos.z, c.Pos.x, c.Pos.z, dx / len, dz / len, len, hw))
            { MjOffer("Mirror Beam", cy.Key, cy.Fire1, moveOut: true); return; }
        }
    }

    // Step-2 strip of a repeat dummy: from its mirror slot (the dummy's own spot when it is off every slot) toward the
    // arena centre and on across the room.
    private static bool RepeatStrip(float x, float z, out float x0, out float z0, out float dx, out float dz)
    {
        int s = MjSlotOf(x, z);
        x0 = s >= 0 ? MjSlotX[s] : x; z0 = s >= 0 ? MjSlotZ[s] : z;
        dx = MjCx - x0; dz = MjCz - z0;
        float len = MathF.Sqrt(dx * dx + dz * dz);
        if (len < 0.5f) return false;
        dx /= len; dz /= len;
        return true;
    }

    private static bool InRepeatStrip(float x, float z, float px, float pz) =>
        RepeatStrip(x, z, out float x0, out float z0, out float dx, out float dz)
        && MjInStrip(px, pz, x0, z0, dx, dz, MjRepeatLenM, MjRepeatWidthM / 2f);
}
