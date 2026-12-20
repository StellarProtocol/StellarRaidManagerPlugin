using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Lampsis telegraphs read from the boss (spec, both agreed A/A/A):
//   Scissor Chop (3395119) — warn 339511901: a 5.76 × 43.2 m box from the boss along its facing, 2.57 s. Row with the
//     countdown; on-me card ONLY while the local player stands inside the box; minimap the box.
//   Frontal Cleave (3395163) — warn 339516301: r 18, 120° cone in front of the boss, 1.98 s, every ≈14 s. NO row (too
//     frequent); on-me card ONLY while the local player stands in the cone (whoever it is — the tank included, approved);
//     minimap the cone. Its card timer runs on a list-less row of its own (_teCleaveRow).
// Both are timed from the WARN START. While a warn is live its pose FOLLOWS the boss (live position + model yaw — the
// same reads the scan already makes; Moonveil Iaido lesson: a warn frozen at its start drifted from the game's box),
// then stays frozen at the hit. Box / cone and the on-me test read this one pose, so the card matches the drawing.
internal sealed partial class MechanicCalloutTracker
{
    private struct TeHit { public long T0, Host; public bool HasPos; public float X, Z, Yaw; }
    private readonly List<TeHit> _teChops = new(), _teCleaves = new();
    private int _teBossWarnSeq;
    private readonly McRow _teCleaveRow = new() { Key = "te:cleave", Group = TeGroup, Color = 6 };

    private void ResetTwilightBoss() { _teChops.Clear(); _teCleaves.Clear(); _teBossWarnSeq = 0; }

    private void TwilightBossRows(long now)
    {
        foreach (var w in _teWarns)
        {
            if (w.Seq <= _teBossWarnSeq || (w.Show != TeWChop && w.Show != TeWCleave)) continue;
            var list = w.Show == TeWChop ? _teChops : _teCleaves;
            list.Add(new TeHit { T0 = w.Tick, Host = w.Host, HasPos = w.HasPos, X = w.X, Z = w.Z, Yaw = w.Yaw });
        }
        _teBossWarnSeq = _teWarnSeq;
        long chopMs = (long)(TeChopSec * 1000f), cleaveMs = (long)(TeCleaveSec * 1000f);
        FollowBoss(_teChops, now, chopMs);
        FollowBoss(_teCleaves, now, cleaveMs);

        // ── Scissor Chop ──
        foreach (var c in _teChops)
        {
            long hit = c.T0 + chopMs;
            if (hit <= now) continue;
            Upsert(TeKeyChop, TeGroup, "Scissor Chop", MechanicCalloutData.CyanSlot, 305, 0, chopMs, c.T0);
            if (!MjLocalOk || !c.HasPos || float.IsNaN(c.Yaw)) continue;
            var (dx, dz) = MjDir(c.Yaw);
            if (MjInStrip(_localPos.x, _localPos.z, c.X, c.Z, dx, dz, TeChopLenM, TeChopWidthM / 2f)) TeOffer(TeActChop, hit);
        }

        // ── Frontal Cleave (no row) ──
        foreach (var c in _teCleaves)
        {
            long hit = c.T0 + cleaveMs;
            if (hit <= now || !MjLocalOk || !c.HasPos || float.IsNaN(c.Yaw)) continue;
            if (!TeInSector(_localPos.x, _localPos.z, c.X, c.Z, TeCleaveR, c.Yaw, TeCleaveHalfDeg)) continue;
            if (_teCleaveRow.StartTick != c.T0)
            {
                // Same timing fields Reconcile sets for a StartTick row (Rows.cs) — the card reads RemainSec off it.
                _teCleaveRow.StartTick = c.T0; _teCleaveRow.DurationMs = cleaveMs;
                _teCleaveRow.SnapTick = c.T0; _teCleaveRow.SnapRemain = cleaveMs / 1000f;
                _teCleaveRow.Label = McText.T("Frontal Cleave");
            }
            TeOffer(TeActCleave, hit);
        }
        Prune(_teChops, now, chopMs);
        Prune(_teCleaves, now, cleaveMs);
    }

    private void FollowBoss(List<TeHit> list, long now, long ms)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            if (s.T0 + ms <= now) continue;
            var boss = Ent(s.Host) is { HasPos: true } h ? h : TeFind(TeBoss);
            if (boss is not { HasPos: true }) continue;
            s.X = boss.Pos.x; s.Z = boss.Pos.z; s.HasPos = true;
            if (!float.IsNaN(boss.Facing)) s.Yaw = boss.Facing;
            list[i] = s;
        }
    }

    // Keep a finished hit 1 s (nothing reads it any more), then drop it — the lists stay a handful long.
    private static void Prune(List<TeHit> list, long now, long ms)
    {
        for (int i = list.Count - 1; i >= 0; i--) if (list[i].T0 + ms + 1000 < now) list.RemoveAt(i);
    }
}
