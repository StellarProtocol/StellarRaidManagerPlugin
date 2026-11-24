using System;

namespace Stellar.RaidManager;

// Mirror Judgment mirrors — 6 fixed slots around the disc; a slot is LIT while its mirror monster (34007 / 34008 /
// 34030) carries 884827 (lit sets alternate {0°, 120°, −120°} ↔ {180°, 60°, −60°}).
//   Mirror Ring — dummies 3400019 spawn at the LIT mirrors (yaw → centre), cast 3400068 "镜子月环", warn 340006801 (donut:
//     Ø 52, inner fraction 0.4 → hole r 10.4 / outer r 26 around the mirror, 3 s; it arrives ~0.05 s before the dummy)
//     → instant kill. An ice wall in front of a lit mirror stops its ring from spawning at all.
//     PLANNING (after a Blizzard Mark / Ice Tether, before any 3400019): each lit mirror gets a marker, green = blocked (a
//     wall within MjRingBlockM on the centre side) / red = will fire. The plan is armed for MjRingPlanHoldSec from the
//     mark's CREATE (not "while the buff is up": the tether 884840 is dur 0 and never removed — fix 14). LIVE: each
//     spawned ring's danger annulus (around the mirror, clipped to the disc) so the safe gaps show; row "Mirror Ring"
//     3.0 s from the WARN START; MOVE inside a spawned area.
//   Mirror Beam: .Mirror.Beam.cs.
internal sealed partial class MechanicCalloutTracker
{
    private readonly bool[] _mjLit = new bool[6];
    private int _mjLitMask = -1;                       // last logged lit set (developer log on change)

    // Mirror Ring planning: until this tick (armed from each Blizzard Mark / Ice Tether create); 0 = off.
    private long _ringPlanUntil;
    private readonly bool[] _ringBlocked = new bool[6];
    private int _ringBlockedMask = -1;
    private long _ringT0;                              // earliest live ring start (0 = none)
    private long _ringLastSpawn;                       // latest ring start ever seen this scene (0 = none)

    private void ResetMirrorMirrors()
    {
        Array.Clear(_mjLit); _mjLitMask = -1; _ringPlanUntil = 0; Array.Clear(_ringBlocked); _ringBlockedMask = -1;
        _ringT0 = 0; _ringLastSpawn = 0;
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

    // Start of a ring dummy's telegraph: its warn (from shortly before its presence), else its presence start.
    private long MjRingStart(McEnt e)
    {
        long since = MjSince(e), w = MjWarnTick(MjWRing, e.Uuid, since - 2000);
        return w > 0 ? w : since;
    }

    // ── Mirror Ring ──────────────────────────────────────────────────────────────────────────────────────────
    private void MirrorRingRows(long now)
    {
        // Only marks applied AFTER the last ring spawn arm the plan (the 20 s Blizzard buff outlives the ring it set up),
        // each for MjRingPlanHoldSec from its own create — a never-removed tether buff can't keep the markers up.
        long hold = (long)(MjRingPlanHoldSec * 1000f);
        foreach (var b in _buffs)
        {
            if ((b.BaseId != MjBlizzardBuff && b.BaseId != MjTetherBuff) || Ent(b.Target) is not { IsPlayer: true }) continue;
            long t = MjBuffTick(b, now);
            if ((_ringLastSpawn == 0 || t > _ringLastSpawn + 1000) && t + hold > _ringPlanUntil) _ringPlanUntil = t + hold;
        }

        long ms = (long)(MjRingSec * 1000f);
        _ringT0 = 0;
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjRingDummy || !e.HasPos) continue;
            long t0 = MjRingStart(e);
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
}
