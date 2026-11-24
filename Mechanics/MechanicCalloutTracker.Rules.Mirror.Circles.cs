using System.Collections.Generic;

namespace Stellar.RaidManager;

// B7 / B11 Big Circles — floor circles r 8.4 that SWEEP (run 3): each circle = a warn 340005401 on a caster 34005 (warn
// arrives 0.1-0.2 s BEFORE the caster spawns; casters are pooled — the same uuids every wave), fire = its own WARN START
// + 4.0 s. Wave 1: 4 PAIRS 1 s apart (opposite positions, both warns on one tick). Wave 2: 8 SINGLES ~0.3 s apart, then a
// CENTRE circle — caster 34035 at the arena centre, warn 340006901 (same r 8.4, 4 s) — as the last step (user 13b).
// A step = warns within MjCircleJoinMs of its first; the wave's step count shows as "n/N" (N = 4 when the first step is a
// pair, 9 when it is a single — or the count seen, if larger). Row "Big Circles · n/N" counting to the NEXT step's fire;
// each minimap circle disappears when its own step fires; on-me MOVE only for circles firing within MjCircleMoveLeadSec.
// Without the warn feed (hook down) the old buff-create circles run instead (Ice.cs MjCasterCircles, show 0).
internal sealed partial class MechanicCalloutTracker
{
    private sealed class CircleStep
    {
        public long T0, H1, H2;                                   // first warn start; 1–2 host (caster) uuids
        public long Fire => T0 + (long)(MjBigCircleSec * 1000f);
    }
    private readonly List<CircleStep> _circ = new();
    private int _circSeq;                                         // warn watermark

    private void ResetMirrorCircles() { _circ.Clear(); _circSeq = 0; }

    private void MirrorCircleRows(long now)
    {
        if (!MjWarnFeedOk)
        {
            MjCasterCircles(now, MjCircleCaster, MjCircleBuff, 0, MjBigCircleSec, MjBigCircleR, MjKeyCircles, "Big Circles", 151);
            return;
        }
        foreach (var w in _mjWarns)
        {
            if (w.Seq <= _circSeq || (w.Show != MjWCircle && w.Show != MjWCircleMid)) continue;
            if (_circ.Count > 0 && w.Tick - _circ[^1].Fire > 1000) _circ.Clear();          // long after the last fire: new wave
            var last = _circ.Count > 0 ? _circ[^1] : null;
            if (last != null && last.H2 == 0 && w.Tick - last.T0 <= MjCircleJoinMs) last.H2 = w.Host;
            else _circ.Add(new CircleStep { T0 = w.Tick, H1 = w.Host });
            if (McDiag.Logs)
                MjLogT($"Big Circles step {_circ.Count}{(w.Show == MjWCircleMid ? " (CENTRE 34035)" : "")}: warn +{w.Tick - _circ[0].T0}ms " +
                       $"after the wave start → fires in {MjF1(MjBigCircleSec)}s");
        }
        _circSeq = _mjWarnSeq;

        int next = -1;
        for (int i = 0; i < _circ.Count; i++) if (_circ[i].Fire > now) { next = i; break; }
        if (next < 0) return;
        int of = _circ[0].H2 != 0 ? MjCirclePairSteps : MjCircleSingleSteps;
        var n = _circ[next];
        Upsert(MjKeyCircles, MjGroup, StepLabel("Big Circles", next + 1, of), 3, 151, 0, n.Fire - _circ[0].T0, _circ[0].T0);
        if (!MjLocalOk) return;
        long lead = (long)(MjCircleMoveLeadSec * 1000f);
        for (int i = next; i < _circ.Count; i++)
        {
            var s = _circ[i];
            if (s.Fire - now > lead) break;
            if (MjInCircleHost(s.H1) || MjInCircleHost(s.H2)) { MjOffer("Big Circles", MjKeyCircles, s.Fire); break; }
        }
    }

    // Local player inside the circle of this caster (0 / not spawned yet → false).
    private bool MjInCircleHost(long host) =>
        host != 0 && Ent(host) is { HasPos: true } e && MjInCircle(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z, MjBigCircleR);

    // Minimap: every circle whose step has not fired yet (hatched danger disc at its caster).
    private void AddCircleRegions(long now)
    {
        if (!MjWarnFeedOk) { AddCasterCircleRegions(now, MjCircleCaster, MjCircleBuff, 0, MjBigCircleSec, MjBigCircleR); return; }
        foreach (var s in _circ)
        {
            if (s.Fire <= now) continue;
            AddCircleHost(s.H1);
            AddCircleHost(s.H2);
        }
    }

    private void AddCircleHost(long host)
    {
        if (host == 0 || Ent(host) is not { HasPos: true } e) return;
        var d = MinimapRegion.Disc(e.Pos.x, e.Pos.z, MjBigCircleR, 3);
        d.Style = 4;
        _map.Regions.Add(d);
    }
}
