using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Nappo — area mechanics read from the boss / its telegraphs (spec "Boss"):
//   B1 Valor Cyclone (heal check) — boss buff 881950 (30 s): everyone inside r 8.5 (EST) around the boss's LIVE position
//      takes ticks, standing outside cuts your damage → everyone stays in, healers sustain. Row "Valor Cyclone · heal
//      check" counting to the buff end; minimap a NON-danger "stand here" circle (Minimap.Moonveil.cs); on-me GET IN +
//      "Your damage is reduced outside" only while the local player is OUTSIDE (a reminder: row colour, no chime), until
//      8 s before the end. The end is an EXPLOSION at the boss's spot: in the last 5 s the circle turns red ("OUT n"), the
//      row becomes "Valor Cyclone · explosion", and a player inside gets GET OUT + the nearest way out (CycloneBlast.cs).
//   B2 Iaido Slash ×5 — 5 box warns 334012001 (2.0 s each, ≈2.8 s apart), each a 7 × 42 m strip from the boss's spot AT
//      that warn along its yaw then. Row "Iaido Slash · n/5" to the next hit; MOVE + "Getting hit lowers the Assist gauge"
//      inside a live strip; minimap hatched strips.
//   B6 Piercing Arrow — mark 881919 (2 s, no warn) on ONE player (whoever carries it — no role logic). Row + name to
//      create + 2.0 s; on-me for the marked only ("Piercing Arrow — YOU" / "Use a damage-reduction skill").
//   B8 Guitar Rings — 1.0 s warns on dummies at the boss's spot: inner disc r 4 (334018001), middle 4–9 (…101), outer
//      9–20 (…201), ≈1.5 s apart, ORDER RANDOM → each warn handled as it arrives. Row "Guitar Rings · n/4" to the next
//      ring; minimap the ring(s) about to hit hatched; MOVE inside one (no detail).
// Iaido / Rings steps arrive one warn at a time: in the short gap between one step's hit and the next warn the row
// counts to the next PREDICTED warn (+ gap EST) so it does not blink; the real warn only corrects the end. Each step
// is its OWN countdown (start = step 1's warn, later steps the previous hit; ONE fill per step): drain = remain / duration,
// so a series-long duration left the bar part-empty at "3/5" (in-game test 1).
internal sealed partial class MechanicCalloutTracker
{
    private struct MvStep { public long T0, Host, Show; public bool HasPos; public float X, Z, Yaw; }
    private readonly List<MvStep> _mvIaido = new(), _mvRings = new();
    private int _mvIaidoSeq, _mvRingSeq;

    private void ResetMoonveilBoss() { _mvIaido.Clear(); _mvRings.Clear(); _mvIaidoSeq = 0; _mvRingSeq = 0; }

    private void MoonveilBossRows(long now)
    {
        CycloneRow(now);
        CollectSteps(_mvIaido, ref _mvIaidoSeq, MvWIaido, 0, 0);
        CollectSteps(_mvRings, ref _mvRingSeq, MvWRingIn, MvWRingMid, MvWRingOut);
        IaidoRow(now);
        RingsRow(now);
        foreach (var b in _buffs)
        {
            if (b.BaseId != MvArrowBuff || Ent(b.Target) is not { IsPlayer: true }) continue;
            AddTarget(Upsert(MvKeyArrow, MvGroup, "Piercing Arrow", 6, 214, b.Create, (long)(MvArrowSec * 1000f)), b.Target);
        }
    }

    // ── B1 ───────────────────────────────────────────────────────────────────────────────────────────────────
    // Phase, centre, inside / outside and the GET OUT chime = CycloneBlast (Mechanics/CycloneBlast.cs); this side only feeds it
    // the scan and turns its answers into the row and the card (circle, "OUT n" and way out: Minimap.Moonveil.cs).
    private readonly CycloneBlast _mvBlast = new();

    private void CycloneRow(long now)
    {
        var f = new CycloneBlast.Frame { Now = now };
        McEnt? boss = null;
        foreach (var b in _buffs)
        {
            if (b.BaseId != MvCycloneBuff || Ent(b.Target) is not { MonsterId: MvBoss } e) continue;
            long t = MjBuffTick(b, 0);
            boss = e; f.Buff = true; f.Create = b.Create; f.Dur = b.Dur;
            f.End = t > 0 ? t + (b.Dur > 0 ? b.Dur : CycloneBlast.DurMs) : 0;
            break;
        }
        if (!f.Buff && !_mvBlast.Live) return;                               // no cyclone: nothing else to read
        if (!f.Buff) { boss = FindBoss(); f.Clones = MvClonesUp(now); f.Over = MvWipedOrLeft(); }
        if (boss != null)
        {
            f.Boss = true; f.BossDead = BcBossHpZero(boss);
            // A vanished boss may be parked anywhere: only a spot in the room moves the circle.
            f.HasPos = boss.HasPos && MinimapArenas.Moonveil.InGate(boss.Pos.x, boss.Pos.y, boss.Pos.z);
            f.X = boss.Pos.x; f.Z = boss.Pos.z;
        }
        _mvBlast.Observe(f);
        if (!_mvBlast.Live) return;
        if (_mvBlast.Hot)
        {
            // Same row key: the row stays where it is and restarts as a 5 s countdown to the blast.
            Upsert(MvKeyCyclone, MvGroup, "Valor Cyclone · explosion", 3, 210, 0, CycloneBlast.LeadMs, _mvBlast.End - CycloneBlast.LeadMs);
            if (MjLocalOk && _mvBlast.GetOut(_localPos.x, _localPos.z))
                MvOffer("Valor Cyclone · explosion", MvKeyCyclone, _mvBlast.End, MvActGetOut, "rm.mech.mv.explodes");
            return;
        }
        Upsert(MvKeyCyclone, MvGroup, "Valor Cyclone · heal check", 9, 210, _mvBlast.Create, _mvBlast.Dur);
        if (MjLocalOk && _mvBlast.GetIn(_localPos.x, _localPos.z))
            MvOffer("Valor Cyclone · heal check", MvKeyCyclone, _mvBlast.End, MvActGetIn, "rm.mech.mv.dmgOutside", 9);
    }

    // The fight around a cyclone whose buff is gone is over: nobody alive here, or the local player is out of the boss room.
    private bool MvWipedOrLeft()
    {
        if (_hasLocalPos && !MinimapArenas.Moonveil.InGate(_localPos.x, _localPos.y, _localPos.z)) return true;
        foreach (var e in _ents.Values) if (e.IsPlayer && !e.IsDead) return false;
        return true;
    }

    // ── Step feeds (each warn processed once) ───────────────────────────────────────────────────────────────
    private void CollectSteps(List<MvStep> steps, ref int seq, long s1, long s2, long s3)
    {
        foreach (var w in _mvWarns)
        {
            if (w.Seq <= seq || (w.Show != s1 && w.Show != s2 && w.Show != s3)) continue;
            if (steps.Count > 0 && w.Tick - steps[^1].T0 > MvWaveGapMs) steps.Clear();        // a new wave
            steps.Add(new MvStep { T0 = w.Tick, Host = w.Host, Show = w.Show, HasPos = w.HasPos, X = w.X, Z = w.Z, Yaw = w.Yaw });
            if (McDiag.Logs) MvLog($"step {steps.Count} warn {w.Show} → hit in {MjF1(StepHitSec(w.Show))}s");
        }
        seq = _mvWarnSeq;
        // A step whose host was not scanned at its warn: take the host's (boss: the boss's) position as soon as known.
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            if (s.HasPos) continue;
            MvResolvePose(ref s.X, ref s.Z, ref s.Yaw, ref s.HasPos, s.Host);
            if (!s.HasPos && s.Show != MvWIaido && FindBoss() is { HasPos: true } boss) { s.X = boss.Pos.x; s.Z = boss.Pos.z; s.HasPos = true; }
            steps[i] = s;
        }
    }

    // Warn start → hit of a step show id (developer log): Iaido 2.0 s, bombs 2.0 s, Guitar Rings 1.0 s.
    private static float StepHitSec(long show) =>
        show == MvWIaido ? MvIaidoSec : show == MvWBomb ? MvBombSec : MvRingSec;

    private McEnt? FindBoss()
    {
        foreach (var e in _ents.Values) if (e.MonsterId == MvBoss) return e;
        return null;
    }

    // Index of the first step that has not hit yet (−1 = none), and the tick of that hit.
    private static int NextStep(List<MvStep> steps, long hitMs, long now, out long hit)
    {
        for (int i = 0; i < steps.Count; i++)
            if (steps[i].T0 + hitMs > now) { hit = steps[i].T0 + hitMs; return i; }
        hit = 0;
        return -1;
    }

    // ── B2 ───────────────────────────────────────────────────────────────────────────────────────────────────
    private void IaidoRow(long now)
    {
        if (_mvIaido.Count == 0) return;
        long ms = (long)(MvIaidoSec * 1000f);
        FollowIaido(now, ms);
        int next = NextStep(_mvIaido, ms, now, out long hit), n = next + 1;
        // ONE fill per slash (user, test 2): step 1 starts at its own warn; every later step starts at the PREVIOUS hit and
        // ends at its own hit — predicted (previous warn + gap + 2.0) until its warn arrives, which only corrects the end.
        long t0 = next == 0 ? _mvIaido[0].T0 : next > 0 ? _mvIaido[next - 1].T0 + ms : _mvIaido[^1].T0 + ms;
        if (next < 0)
        {
            // Between a hit and the next warn: count to the predicted next slash.
            if (_mvIaido.Count >= MvIaidoSteps) return;
            hit = _mvIaido[^1].T0 + (long)(MvIaidoGapSec * 1000f) + ms;
            if (now >= hit) return;
            n = _mvIaido.Count + 1;
        }
        Upsert(MvKeyIaido, MvGroup, StepLabel("Iaido Slash", n, MvIaidoSteps), 3, 211, 0, hit - t0, t0);
        if (!MjLocalOk) return;
        foreach (var s in _mvIaido)
        {
            long f = s.T0 + ms;
            if (f <= now || !s.HasPos || float.IsNaN(s.Yaw)) continue;
            var (dx, dz) = MjDir(s.Yaw);
            if (MjInStrip(_localPos.x, _localPos.z, s.X, s.Z, dx, dz, MvIaidoLenM, MvIaidoWidthM / 2f))
            { MvOffer("Iaido Slash", MvKeyIaido, f, MvActMove, "rm.mech.mv.assistGauge"); break; }
        }
    }

    // In-game test 1: the game's Iaido box keeps TURNING during its 2 s warning to track its target (the furthest
    // player), so a pose frozen at the warn start was wrong. While a step is live (warn start → hit) its pose follows
    // the boss (= the warn host) every scan: live rendered position + model yaw (McEnt.Pos / Facing, the same reads
    // the scan already makes — no extra reflection). The step's stored pose is overwritten, so at the hit it simply
    // stays frozen at the last followed pose; boss not resolvable this scan → the previous (captured) pose is kept.
    // The minimap strip and the on-me MOVE test both read this one pose, so the card matches what is drawn.
    private void FollowIaido(long now, long ms)
    {
        for (int i = 0; i < _mvIaido.Count; i++)
        {
            var s = _mvIaido[i];
            if (s.T0 + ms <= now || Ent(s.Host) is not { HasPos: true } boss) continue;
            s.X = boss.Pos.x; s.Z = boss.Pos.z; s.HasPos = true;
            if (!float.IsNaN(boss.Facing)) s.Yaw = boss.Facing;
            _mvIaido[i] = s;
        }
    }

    // ── B8 ───────────────────────────────────────────────────────────────────────────────────────────────────
    private static int RingBand(long show) => show == MvWRingIn ? 0 : show == MvWRingMid ? 1 : 2;

    private void RingsRow(long now)
    {
        if (_mvRings.Count == 0) return;
        long ms = (long)(MvRingSec * 1000f);
        int next = NextStep(_mvRings, ms, now, out long hit), n = next + 1;
        long t0 = next == 0 ? _mvRings[0].T0 : next > 0 ? _mvRings[next - 1].T0 + ms : _mvRings[^1].T0 + ms;   // one fill per ring (see IaidoRow)
        if (next < 0)
        {
            if (_mvRings.Count >= MvRingSteps) return;
            hit = _mvRings[^1].T0 + (long)(MvRingGapSec * 1000f) + ms;
            if (now >= hit) return;
            n = _mvRings.Count + 1;
        }
        Upsert(MvKeyRings, MvGroup, StepLabel("Guitar Rings", n, MvRingSteps), 3, 216, 0, hit - t0, t0);
        if (!MjLocalOk) return;
        foreach (var s in _mvRings)
        {
            long f = s.T0 + ms;
            if (f <= now || !s.HasPos) continue;
            int band = RingBand(s.Show);
            float d = MjDist(_localPos.x, _localPos.z, s.X, s.Z);
            if (d <= MvRingOut[band] && d >= MvRingIn[band]) { MvOffer("Guitar Rings", MvKeyRings, f); break; }
        }
    }
}
