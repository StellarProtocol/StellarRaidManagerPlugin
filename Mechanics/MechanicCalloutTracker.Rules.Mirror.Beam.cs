using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mirror Beam — one row, two steps, every step timed from a WARN START (fix 11 / 11b; run 3: the clones spawn and cast
// 3400014 at the mirror light-up, but their warn 340001401 starts ~1.8 s later):
//   cycle start  clones 34031 at the previously-lit slots cast 3400014 → row "Mirror Beam" WITHOUT a timer (nothing aimed
//                yet; the clones spawn at yaw 0).
//   step 1       clone warn 340001401 START + MjBeamSec (3.7 s) — the user saw step 1 land exactly when the repeat dummies
//                appeared (clone warn → dummies +3.63 / +3.77 s; their own warn follows ~0.4 s later). So step 1 ends at
//                the FIRST sign of step 2 (repeat dummies 3400007 or their warn 340005701), else at the prediction. Each
//                clone's yaw turns to its target at the warn → target = the player within ±MjBeamAimDeg (nearest), drawn
//                LIVE as a 10 × 60 m strip from the clone THROUGH the target (fix 12: the beam crosses the whole disc, it
//                does not stop at the target); target = row name (on-me "Mirror Beam — YOU", info only); OTHERS inside
//                someone's strip → MOVE OUT.
//   step 2       the newly lit mirrors fire again — 3 dummies 3400007 per lit mirror, warn 340005701 START + 5.0 s
//                ("Frostbeam") = ONE 10 × 100 m strip per lit mirror, from it through the centre; phase "Mirror Repeat in
//                Xs"; MOVE inside a strip. Until that warn arrives: dummies + MjRepeatLagSec + 5 s.
// No warn feed (hook down): the clone warn is assumed MjBeamWarnLagSec after the cast.
internal sealed partial class MechanicCalloutTracker
{
    private const float MjBeamWarnLagSec = 1.8f;      // fallback only: cast → clone warn (runs 1-3: 1.76-1.94 s)

    private sealed class BeamCycle
    {
        public long T0, WarnT, RepT, RepWarnT;        // cycle start / clone warn / first step-2 sign / repeat warn (0 = not yet)
        public string Key = "";
        public readonly Dictionary<long, long> Target = new();   // clone uuid → target player uuid (0 = not matched yet)
        public long Fire1 => RepT > 0 ? RepT : WarnT > 0 ? WarnT + Ms(MjBeamSec) : 0;
        public long Fire2 => RepWarnT > 0 ? RepWarnT + Ms(MjRepeatSec)
                           : RepT > 0 ? RepT + Ms(MjRepeatLagSec + MjRepeatSec)
                           : WarnT > 0 ? WarnT + Ms(MjBeamSec + MjRepeatLagSec + MjRepeatSec) : 0;
        private static long Ms(float sec) => (long)(sec * 1000f);
    }
    private BeamCycle? _beam;
    private long _beamSeenTick;                        // last processed step-1 cast tick
    private int  _beamSeq;                             // warn watermark
    private long _beamLastRep;                         // last step-2 start used (a lingering dummy never restarts a cycle)

    private void ResetMirrorBeam() { _beam = null; _beamSeenTick = 0; _beamSeq = 0; _beamLastRep = 0; }

    private void MirrorBeamRows(long now)
    {
        // Step-1 casts → cycle. Each cast is processed once (the cast log keeps old entries — a finished cycle must
        // never resurrect).
        long maxTick = _beamSeenTick;
        foreach (var c in _casts)
        {
            if (c.SkillId != MjBeamSkill || c.Tick <= _beamSeenTick || Ent(c.Caster) is not { MonsterId: MjBeamClone }) continue;
            if (c.Tick > maxTick) maxTick = c.Tick;
            if (now - c.Tick > 3000) continue;                     // an old log entry (first scan of the scene)
            BeamCycleAt(c.Tick, "cast").Target.TryAdd(c.Caster, 0);
        }
        _beamSeenTick = maxTick;
        foreach (var w in _mjWarns)
        {
            if (w.Seq <= _beamSeq) continue;
            if (w.Show == MjWBeam)
            {
                var cy = BeamCycleAt(w.Tick, "clone warn");
                cy.Target.TryAdd(w.Host, 0);
                if (cy.WarnT == 0)
                {
                    cy.WarnT = w.Tick;
                    if (McDiag.Logs) MjLogT($"Mirror Beam clone warn +{w.Tick - cy.T0}ms after the cycle start → step 1 in {MjF1(MjBeamSec)}s");
                }
            }
            else if (w.Show == MjWRepeat) BeamStep2(w.Tick, true, now);
        }
        _beamSeq = _mjWarnSeq;
        // No clone warn (feed down, or this one missed after 3 s): assume it came MjBeamWarnLagSec after the cast.
        if (_beam is { WarnT: 0, RepT: 0 } nw && now >= nw.T0 + (MjWarnFeedOk ? 3000 : (long)(MjBeamWarnLagSec * 1000f)))
        {
            nw.WarnT = nw.T0 + (long)(MjBeamWarnLagSec * 1000f);
            if (McDiag.Logs) MjLogT($"Mirror Beam: no clone warn seen — assumed at the cast +{(long)(MjBeamWarnLagSec * 1000f)}ms");
        }

        // Step-2 repeat dummies: the earliest fresh presence is the first sign of step 2.
        long rep = 0;
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjRepeatDummy || !e.HasPos) continue;
            long s = MjSince(e);
            if (now - s < 1000 && (rep == 0 || s < rep)) rep = s;
        }
        if (rep > 0) BeamStep2(rep, false, now);

        var cyc = _beam;
        if (cyc == null) return;
        long f1 = cyc.Fire1, f2 = cyc.Fire2;
        if ((f2 > 0 && now >= f2) || now - cyc.T0 > 25_000)
        {
            if (McDiag.Logs) MjLogT($"Mirror Beam cycle end (+{now - cyc.T0}ms; step 2 {(cyc.RepWarnT > 0 ? "from its warn" : "predicted")})");
            _beam = null;
            return;
        }
        BeamMatchTargets(cyc, now);
        RowAcc a;
        if (f1 == 0) a = Upsert(cyc.Key, MjGroup, "Mirror Beam", 5, 161, 0, 0, cyc.T0);    // nothing aimed yet: no timer
        else
        {
            a = Upsert(cyc.Key, MjGroup, "Mirror Beam", 5, 161, 0, f2 - cyc.T0, cyc.T0);
            a.PhaseSplitSec = (f2 - f1) / 1000f;
            a.Phase1 = ""; a.Phase2 = "rm.mech.fmt.mirrorRepeat";
        }
        foreach (var t in cyc.Target.Values) if (t != 0) AddTarget(a, t);
        if (!MjLocalOk) return;
        if (f1 > 0 && now < f1) BeamMoveOut(cyc, f1);
        if (cyc.RepT > 0)
            foreach (var e in _ents.Values)
            {
                if (e.MonsterId != MjRepeatDummy || !e.HasPos || MjSince(e) < cyc.RepT - 1000) continue;
                if (InRepeatStrip(e.Pos.x, e.Pos.z, _localPos.x, _localPos.z)) { MjOffer("Mirror Beam", cyc.Key, f2); break; }
            }
    }

    // The cycle a step-1 event at `tick` belongs to: the current one while within MjBeamCycleMs of its start and before
    // its step 2, else a new one.
    private BeamCycle BeamCycleAt(long tick, string src)
    {
        var cy = _beam;
        if (cy != null && cy.RepT == 0 && tick >= cy.T0 - 1000 && tick - cy.T0 <= MjBeamCycleMs) return cy;
        cy = _beam = new BeamCycle { T0 = tick, Key = MjKeyBeamPrefix + tick };
        if (McDiag.Logs) MjLogT($"Mirror Beam cycle start ({src}) — row untimed until the clone warn");
        return cy;
    }

    // First sign of step 2 (repeat dummies, or their warn) → step 1 is over; the warn also fixes the step-2 fire time.
    private void BeamStep2(long tick, bool isWarn, long now)
    {
        var cy = _beam;
        // Joins the current cycle: before its step 2 a sign ≥ 1 s after the cycle start; once in step 2 the other sign
        // (dummies ↔ their warn, ~0.45 s apart).
        bool attach = cy != null && tick - cy.T0 <= 15_000
                      && (cy.RepT > 0 ? Math.Abs(tick - cy.RepT) < 3000 : tick >= cy.T0 + 1000);
        if (!attach || cy == null)
        {
            if (!isWarn && tick <= _beamLastRep + 3000) return;            // a lingering dummy of a finished cycle
            cy = _beam = new BeamCycle { T0 = tick, Key = MjKeyBeamPrefix + "r" + tick };   // step 2 without a step 1
            if (McDiag.Logs) MjLogT("Mirror Beam step 2 seen without a step-1 cycle");
        }
        if (cy.RepT == 0 || tick < cy.RepT)
        {
            cy.RepT = tick; _beamLastRep = tick;
            if (McDiag.Logs)
                MjLogT($"Mirror Beam step 1 over: {(isWarn ? "repeat warn" : "repeat dummies")} +{(cy.WarnT > 0 ? tick - cy.WarnT : 0)}ms after the clone warn (predicted +{(long)(MjBeamSec * 1000f)}ms)");
        }
        if (isWarn && cy.RepWarnT == 0)
        {
            cy.RepWarnT = tick;
            if (McDiag.Logs) MjLogT($"Mirror Beam repeat warn +{tick - cy.RepT}ms after the first step-2 sign → step 2 in {MjF1((tick + (long)(MjRepeatSec * 1000f) - now) / 1000f)}s");
        }
    }

    // Unmatched clones (after their warn — the yaw turns then): the player whose bearing from the clone is within
    // ±MjBeamAimDeg of the clone's yaw, nearest.
    private void BeamMatchTargets(BeamCycle cy, long now)
    {
        if (cy.WarnT == 0 || now >= cy.Fire1) return;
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
            if (McDiag.Logs) MjLogBeamTarget(cy.WarnT, clone, target);
        }
        _beamMatched.Clear();
    }
    private readonly List<(long Clone, long Target)> _beamMatched = new();

    // Step-1 strip of a clone: from the clone toward its target's LIVE position (else along the clone's yaw), 60 m on.
    private bool BeamStrip(KeyValuePair<long, long> kv, out float x0, out float z0, out float dx, out float dz)
    {
        x0 = z0 = dx = dz = 0f;
        if (Ent(kv.Key) is not { HasPos: true } c) return false;
        x0 = c.Pos.x; z0 = c.Pos.z;
        if (kv.Value != 0 && Ent(kv.Value) is { HasPos: true } t)
        {
            dx = t.Pos.x - x0; dz = t.Pos.z - z0;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.5f) return false;
            dx /= len; dz /= len;
            return true;
        }
        if (float.IsNaN(c.Facing)) return false;
        (dx, dz) = MjDir(c.Facing);
        return true;
    }

    // Someone else's strip under the local player → MOVE OUT.
    private void BeamMoveOut(BeamCycle cy, long fire1)
    {
        foreach (var kv in cy.Target)
        {
            if (kv.Value == 0 || MjIsLocal(kv.Value)) continue;
            if (!BeamStrip(kv, out float x0, out float z0, out float dx, out float dz)) continue;
            if (MjInStrip(_localPos.x, _localPos.z, x0, z0, dx, dz, MjBeamLenM, MjBeamWidthM / 2f))
            { MjOffer("Mirror Beam", cy.Key, fire1, moveOut: true); return; }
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

    // Minimap: step-1 strips (after the clone warn, until step 1 ends), step-2 strips (one per lit mirror, until it fires).
    private void AddBeamRegions(long now)
    {
        var cy = _beam;
        if (cy == null) return;
        long f1 = cy.Fire1;
        if (cy.WarnT > 0 && now < f1)
            foreach (var kv in cy.Target)
            {
                if (!BeamStrip(kv, out float x0, out float z0, out float dx, out float dz)) continue;
                _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon,
                                                     Points = MjStripPoly(x0, z0, dx, dz, MjBeamLenM, MjBeamWidthM), Color = 3, Style = 4 });
            }
        if (cy.RepT <= 0 || now >= cy.Fire2) return;
        int done = 0;                                // one strip per mirror slot (3 dummies per lit mirror)
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjRepeatDummy || !e.HasPos || MjSince(e) < cy.RepT - 1000) continue;
            int s = MjSlotOf(e.Pos.x, e.Pos.z);
            if (s >= 0) { if ((done & (1 << s)) != 0) continue; done |= 1 << s; }
            if (!RepeatStrip(e.Pos.x, e.Pos.z, out float x0, out float z0, out float dx, out float dz)) continue;
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon,
                                                 Points = MjStripPoly(x0, z0, dx, dz, MjRepeatLenM, MjRepeatWidthM), Color = 3, Style = 4 });
        }
    }
}
