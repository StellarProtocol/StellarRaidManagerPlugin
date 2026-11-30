using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Illusory Moonveil Wilds mobbing rooms (list + on-me only, no minimap — spec "Mobbing"):
//   M2 Moonblade Drop — buff 833048 (1 s) on 2 players (fire = Katana Soul 1955) → dummies 190502 spawn at them with warn
//      19050201 r 2.8, 2.5 s. The buff is gone long before the drop lands, so the wave is LATCHED (start = the marks'
//      create, targets kept) and the row counts to warn start + 2.5 s (fallback: create + 2.5 s). On-me (marked):
//      "Moonblade Drop — YOU" / "Drop it away from the group".
//   M4 Archer Line — box warn 334016001 from Archer Soul 1956 (4 × 20 m from the caster along its yaw at the warn), 1.5 s.
//      Row for everyone; on-me MOVE only while the local player is inside the strip.
//   Sonic Wave (one Guitar Soul 1957 attack) — marks 833036 (3 s) on 3 players; ≈1.2 s later warn 334016301 r 10 on the
//      Guitar Soul, 1.42 s → the wave (JUMP); the marks explode ≈3.35 s after their create (EST). ONE row, two phases:
//      "Jump" to the wave hit, then "Spread" to the explosion. On-me: marked "Spread — YOU" (headline only, normal
//      occurrence card); EVERYONE "JUMP" during the wave window (warn start → hit; it hides the Spread card meanwhile,
//      Plugin.MechanicAlerts.Moonveil.cs). A wave without marks gets a Jump-only row.
internal sealed partial class MechanicCalloutTracker
{
    private long _mvDropT0;                                   // latched Moonblade Drop wave start (0 = none)
    private readonly List<long> _mvDropTargets = new();
    private long _mvSonicT0;                                  // latched Sonic Wave marks start (0 = none)
    private readonly List<long> _mvSonicTargets = new();

    private void ResetMoonveilMobbing()
    {
        _mvDropT0 = 0; _mvDropTargets.Clear(); _mvSonicT0 = 0; _mvSonicTargets.Clear();
    }

    private void MoonveilMobbingRows(long now)
    {
        foreach (var b in _buffs)
        {
            if (b.BaseId != MvDropBuff && b.BaseId != MvSonicBuff) continue;
            if (Ent(b.Target) is not { IsPlayer: true }) continue;
            long t = MjBuffTick(b, now);
            bool drop = b.BaseId == MvDropBuff;
            long t0 = drop ? _mvDropT0 : _mvSonicT0;
            var list = drop ? _mvDropTargets : _mvSonicTargets;
            if (t0 == 0 || t > t0 + (drop ? MvDropWaveMs : MvSonicWaveMs))
            {
                if (drop) _mvDropT0 = t; else _mvSonicT0 = t;
                list.Clear();
                if (McDiag.Logs) MvLog($"{(drop ? "Moonblade Drop" : "Sonic Wave")} marks start (buff {b.BaseId})");
            }
            if (!list.Contains(b.Target) && list.Count < 8) list.Add(b.Target);
        }
        MoonbladeDropRow(now);
        ArcherLineRow(now);
        SonicWaveRow(now);
    }

    private void MoonbladeDropRow(long now)
    {
        if (_mvDropT0 == 0) return;
        long w = MvWarnTick(MvWDrop, _mvDropT0 - 1000, _mvDropT0 + 1500);
        long hit = (w > 0 ? w : _mvDropT0) + (long)(MvDropSec * 1000f);
        if (now >= hit) return;
        var a = Upsert(MvKeyDrop, MvMobGroup, "Moonblade Drop", 9, 200, 0, Math.Max(1, hit - _mvDropT0), _mvDropT0);
        foreach (var t in _mvDropTargets) AddTarget(a, t);
    }

    private void ArcherLineRow(long now)
    {
        long ms = (long)(MvArcherSec * 1000f);
        for (int i = _mvWarns.Count - 1; i >= 0; i--)
        {
            var w = _mvWarns[i];
            if (now - w.Tick >= ms) break;
            if (w.Show != MvWArcher) continue;
            Upsert(MvKeyArcher, MvMobGroup, "Archer Line", 3, 201, 0, ms, w.Tick);
            float x = w.X, z = w.Z, yaw = w.Yaw; bool ok = w.HasPos;
            MvResolvePose(ref x, ref z, ref yaw, ref ok, w.Host);
            if (!ok || float.IsNaN(yaw) || !MjLocalOk) return;
            var (dx, dz) = MjDir(yaw);
            if (MjInStrip(_localPos.x, _localPos.z, x, z, dx, dz, MvArcherLenM, MvArcherWidthM / 2f))
                MvOffer("Archer Line", MvKeyArcher, w.Tick + ms);
            return;                                            // newest live line only
        }
    }

    private void SonicWaveRow(long now)
    {
        long waveMs = (long)(MvSonicWaveSec * 1000f);
        if (_mvSonicT0 != 0)
        {
            long spread = _mvSonicT0 + (long)(MvSonicSpreadSec * 1000f);
            if (now < spread)
            {
                long w = MvWarnTick(MvWSonic, _mvSonicT0 - 500, spread);
                long jump = (w > 0 ? w : _mvSonicT0 + (long)(MvSonicWaveLeadSec * 1000f)) + waveMs;
                var a = Upsert(MvKeySonic, MvMobGroup, "Sonic Wave", 4, 202, 0, spread - _mvSonicT0, _mvSonicT0);
                if (jump < spread)
                {
                    a.PhaseSplitSec = (spread - jump) / 1000f;
                    a.Phase1 = "rm.mech.fmt.jump"; a.Phase2 = "rm.mech.fmt.spread";
                }
                foreach (var t in _mvSonicTargets) AddTarget(a, t);
                if (w > 0 && now < jump) MvOffer("Sonic Wave", MvKeySonic, jump, MvActJump);
                return;
            }
        }
        // A wave with no marks (or after them): Jump-only row from the warn.
        long ws = MvWarnTick(MvWSonic, now - waveMs);
        if (ws == 0) return;
        Upsert(MvKeySonic, MvMobGroup, "Sonic Wave", 4, 202, 0, waveMs, ws);
        MvOffer("Sonic Wave", MvKeySonic, ws + waveMs, MvActJump);
    }
}
