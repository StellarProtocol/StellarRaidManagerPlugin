using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 4 HRUGA'S SHADOW (approved barren-hruga-shadow-APPROVED.html, option A): the game's DBM countdown 47011901 (15 s) → the
// boss casts 470119 (1.5–4 s after the countdown ends) → raid-wide damage PULSES from cast + 7.9–8.1 s, every ~1.5 s (~57 %
// HP each) → raid hit 884631 + freeze 884633 on everyone at cast + 15 s (the pulses stop, the orb phase starts). At the
// hit the boss gets a shield (AttrShieldList) and Emergence 884636 (−1 % damage taken per stack, starts at 99); 4 energy balls (884640 dummies) each follow a player
// (884641 fired by the ball) and must be walked into one of the 4 Engram pools (884642 dummies; the pool casts 470121 when
// filled, Emergence −25); Ill Omen adds 4703 walk to the boss and add Emergence +15 on arrival. Phase end = shield break
// (884634 removed, Omens despawn).
//   before the hit  row "Hruga's Shadow · n s" (to the first pulse) + "Raid damage · then lead orbs to rings", shown only
//                   in the last HsRowLeadMs (10 s) before the first pulse (estimated or exact; the DBM push alone is ~24 s
//                   ahead); card HEAVY RAID DAMAGE · Defensive now (everyone, from the seen cast, counting to the first
//                   pulse; not held to the 10 s rule). From the first pulse until the hit both hold with "NOW" in the
//                   timer (row untimed — a timed row at 0 gets pruned)
//   after the hit   row "Boss shield · n%" (cyan value bar = shield left vs its max seen this phase), right "Rings n/4",
//                   detail "Boss takes −n% damage · fill rings" → (4/4) "… · kill Omens" while Emergence > 0, else "Break
//                   the shield now"; option A: an Omen arrival (Emergence +15 in one tick) → orange outline 3 s + right
//                   "OMEN +15" (+30 / +45 when they arrive together); row "Omens · n alive"; card ORB FOLLOWS YOU (blue)
//   map             .Shadow.Map.cs
// Timing: a DBM push opens the phase "cast incoming" — the countdown end is the expected CAST, the row counts to the
// ESTIMATED first pulse (DBM end + HsPulseMs; hit est. DBM end + 15 s; row hidden until 10 s before it) but nothing
// is decided from it (no card, never "hit done"). The real cast sets the exact hit (cast + 15 s; first pulse = cast +
// HsPulseMs) and shows the card; hit done = that time passed, or the hit buffs on a player (covers a missed cast).
// `_hsHit` stays the HIT — the pulse is derived from it. Never the first sight of a dummy.
// Emergence: the first positive read after the hit is the BASELINE (99), never an Omen.
internal sealed partial class BarrenCourtyard
{
    private sealed class HsOrb { public float X, Z; public bool Present; }

    private bool _hsOn, _hsHitDone, _hsCastSeen, _hsPhaseSeen, _hsShieldSeen, _hsEmergBase;
    private long _hsHit, _hsFrom, _hsHitAt, _hsLastDbm, _hsEndedAt, _hsShieldMax, _hsOmenUntil;
    private int  _hsEmerg = -1, _hsOmenSum, _hsRings, _hsOmens;
    private readonly HashSet<long> _hsFilled = new();
    private readonly Dictionary<long, HsOrb> _hsOrbs = new();
    private readonly List<long> _hsGone = new();

    /// <summary>The live source reads the boss shield only while this is true (after the raid hit, until the break).</summary>
    public bool WantShield => _hsOn && _hsHitDone;

    private void ResetShadow()
    {
        _hsOn = _hsHitDone = _hsCastSeen = _hsPhaseSeen = _hsShieldSeen = _hsEmergBase = false;
        _hsHit = _hsFrom = _hsHitAt = _hsLastDbm = _hsEndedAt = _hsShieldMax = _hsOmenUntil = 0;
        _hsEmerg = -1; _hsOmenSum = _hsRings = _hsOmens = 0;
        _hsFilled.Clear(); _hsOrbs.Clear();
    }

    /// <summary>Opens a NEW phase (callers end a running one first). `from` = the row's countdown start.</summary>
    private void StartShadow(long hit, long from, bool castSeen, bool hitDone, string why)
    {
        _hsOn = true; _hsHit = hit; _hsFrom = from; _hsCastSeen = castSeen; _hsHitDone = hitDone; _hsHitAt = hitDone ? _now : 0;
        _hsPhaseSeen = _hsShieldSeen = _hsEmergBase = false; _hsShieldMax = 0; _hsEmerg = -1; _hsOmenSum = 0; _hsOmenUntil = 0;
        _hsFilled.Clear(); _hsOrbs.Clear();
        Log?.Invoke($"hruga's shadow start ({why}) hit in {(hit - _now) / 1000f:0.0}s{(castSeen || hitDone ? "" : " (est., cast not seen yet)")}");
    }

    private void EndShadow(string why)
    {
        Log?.Invoke($"hruga's shadow end ({why}) rings {_hsRings}/{HsRings} emergence {Math.Max(0, _hsEmerg)}");
        _hsEndedAt = _now;
        _hsOn = _hsHitDone = _hsCastSeen = false;
    }

    // Cast 470119: inside a "cast incoming" phase it only fixes the hit time (exact: cast + 15 s) — not a new phase, no
    // second hit. After the hit, a LATER cast = the next phase (enrage loop); no phase → it opens one.
    private void ShadowCast(long tick)
    {
        long hit = tick + HsHitMs;
        if (_hsOn && !_hsHitDone)
        {
            if (_hsCastSeen) return;                                  // the same cast seen again
            _hsCastSeen = true; _hsHit = hit;
            Log?.Invoke($"hruga's shadow cast seen, first pulse in {(tick + HsPulseMs - _now) / 1000f:0.0}s, hit in {(hit - _now) / 1000f:0.0}s");
            return;
        }
        if (_hsOn) { if (tick <= _hsHitAt) return; EndShadow("next cast"); }
        StartShadow(hit, tick, true, false, "cast");
    }

    // DBM 47011901 push: its end = the expected CAST. Before the cast a re-push refines the estimate; after the hit a newer
    // countdown = the next phase. Each countdown value is consumed once (the batch keeps it until the next push).
    private void ShadowDbm(long castDue)
    {
        _hsLastDbm = castDue;
        if (_hsOn && !_hsHitDone)
        {
            if (!_hsCastSeen) _hsHit = castDue + HsHitMs;
            return;
        }
        if (_hsOn) { if (castDue - HsDbmMs <= _hsHitAt) return; EndShadow("next countdown"); }
        StartShadow(castDue + HsHitMs, castDue - HsDbmMs, false, false, "dbm");
    }

    private void ShadowRules(bool boss)
    {
        // Start: the DBM countdown (cast incoming), the cast itself, or — joined late / both missed — the pools themselves
        // (already past the hit). Never re-open a phase from its own stale countdown / leftovers.
        foreach (var c in _f.Casts)
            if (c.Skill == HsCast) ShadowCast(c.Tick);
            else if (c.Skill == PoolCast && _hsOn) { _hsFilled.Add(c.Caster); Log?.Invoke($"engram pool filled (cast) {_hsFilled.Count}/{HsRings}"); }
        long dbm = _in.DbmShadowEnd;
        if (dbm > 0 && dbm != _hsLastDbm && dbm > _now - 1_000) ShadowDbm(dbm);
        if (!_hsOn && (_hsEndedAt == 0 || _now - _hsEndedAt > HsRejoinMs) && FindBase(Pool) >= 0)
            StartShadow(_now, _now, false, true, "pools present");
        if (!_hsOn) return;

        if (!_hsHitDone)
        {
            // Hit: the hit buffs (any time — a missed cast), the seen cast + 15 s, or — no cast seen — the pools after the
            // estimate. The DBM estimate alone never decides it; a DBM-only phase with no sign of a hit closes.
            bool buffs = AnyPlayerBuff(BHsHit) || AnyPlayerBuff(BHsFreeze);
            bool pools = !_hsCastSeen && _now >= _hsHit && FindBase(Pool) >= 0;
            if (buffs || pools || (_hsCastSeen && _now >= _hsHit))
            {
                _hsHitDone = true; _hsHitAt = _now;
                Log?.Invoke($"hruga's shadow raid hit ({(buffs ? "hit buffs" : pools ? "pools, cast missed" : "cast + 15 s")})");
            }
            else if (!_hsCastSeen && _now > _hsHit + HsNoCastMs) { EndShadow("no cast / hit seen"); return; }
        }
        if (!_hsHitDone) { ShadowBefore(); return; }

        // ── after the hit ──
        bool phaseBuff = AnyBuff(BHsPhase);
        _hsPhaseSeen |= phaseBuff;
        if (_in.ShieldOk && _in.ShieldCur > 0) { _hsShieldSeen = true; if (_in.ShieldCur > _hsShieldMax) _hsShieldMax = _in.ShieldCur; }
        if (_hsPhaseSeen && !phaseBuff) { EndShadow("884634 removed"); return; }
        if (_hsShieldSeen && _in.ShieldOk && _in.ShieldCur <= 0) { EndShadow("shield broken"); return; }
        if (!boss || _now - _hsHitAt > HsMaxMs) { EndShadow(boss ? "timeout" : "boss gone"); return; }

        // Emergence STARTS at 99 when it appears at the hit → the first positive read of the phase is the baseline, not an
        // Omen. Later rises are arrivals — also from 0 (all pools filled, then an Omen reaches the boss: 0 → 15).
        int em = EmergenceLayer();
        if (!_hsEmergBase)
        {
            if (em > 0) { _hsEmergBase = true; Log?.Invoke($"emergence baseline {em}"); }
        }
        else if (_hsEmerg >= 0 && em - _hsEmerg >= HsOmenMinJump)
        {
            int add = Math.Max(1, (int)MathF.Round((em - _hsEmerg) / (float)HsOmenStack)) * HsOmenStack;
            _hsOmenSum = _now < _hsOmenUntil ? _hsOmenSum + add : add;
            _hsOmenUntil = _now + HsOmenFlashMs;
            Log?.Invoke($"omen arrived: emergence {_hsEmerg} → {em} (+{_hsOmenSum})");
        }
        _hsEmerg = em;
        TrackOrbs();
        _hsRings = Math.Min(HsRings, _hsFilled.Count);
        _hsOmens = 0;
        foreach (var e in _f.Ents) if (!e.IsPlayer && e.Base == Omen && !e.Dead) _hsOmens++;
        ShadowRows(em);
        ShadowMap();
    }

    private void ShadowBefore()
    {
        // Counts to the first raid pulse (estimated until the cast is seen, then exact); the card from the seen cast. The
        // pulses run on until the hit, so past the pulse the row turns UNTIMED with NOW (a timed row at 0 would be pruned by
        // the tracker and vanish — Void Mark pattern, 50 ms early for the prune's clock) and the card holds with a NOW timer.
        // The row waits for the last HsRowLeadMs before the pulse (its bar starts there, full); the card does not.
        long pulse = _hsHit - HsHitMs + HsPulseMs;
        bool past = pulse - _now <= 50;
        if (pulse - _now <= HsRowLeadMs)
        {
            var row = Row("bc:hs", L("rm.mech.bc.hs.row"), CRed, 230, Math.Max(_hsFrom, pulse - HsRowLeadMs), past ? 0 : pulse,
                          L("rm.mech.bc.hs.hint"));
            if (past) { row.Right = L("rm.mech.now"); row.Outline = CRed; row.Bar = 0f; }
        }
        if (_hsCastSeen)
            Card("bc:hs:hit", 2, L("rm.mech.bc.n.shadow"), L("rm.mech.bc.hs.heavy"), L("rm.mech.bc.hs.heavyLine"), CRed, true,
                 _hsHit - HsHitMs, pulse, now: past);
    }

    private void ShadowRows(int em)
    {
        bool omen = _now < _hsOmenUntil;
        bool known = _in.ShieldOk && _hsShieldMax > 0;
        int pct = known ? (int)Math.Clamp(Math.Round(100.0 * _in.ShieldCur / _hsShieldMax), 0, 100) : 0;
        string detail = _hsRings < HsRings ? F1("rm.mech.bc.hs.fill", em)
                      : em > 0 ? F1("rm.mech.bc.hs.kill", em) : L("rm.mech.bc.hs.break");
        var r = Row("bc:hs:shield", known ? F1("rm.mech.bc.hs.shield", pct) : L("rm.mech.bc.hs.shieldNo"), CCyan, 231, 0, 0, detail);
        if (known) { r.Bar = pct / 100f; r.BarColor = CCyan; }
        r.Right = omen ? F1("rm.mech.bc.hs.omen", _hsOmenSum) : F2("rm.mech.bc.hs.rings", _hsRings, HsRings);
        if (omen) r.Outline = COrange;
        if (_hsOmens > 0) Row("bc:hs:omens", F1("rm.mech.bc.hs.omens", _hsOmens), COrange, 232, 0, 0, L("rm.mech.bc.hs.omensHint"));
        // ORB FOLLOWS YOU (blue): 884641 on you fired by a ball that is still here (or by an unknown firer).
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BOrbFollow || !IsSelf(b.Target)) continue;
            if (b.Fire != 0 && !(TryEnt(b.Fire, out var o) && IsOrb(o.Base))) continue;
            Card("bc:hs:orb", 6, L("rm.mech.bc.n.shadow"), L("rm.mech.bc.hs.orb"), L("rm.mech.bc.hs.orbLine"), CBlue, false, calm: true);
            break;
        }
    }

    // Orbs present now; one that vanished this close to a pool went into it (backs up the pool's 470121 cast).
    private void TrackOrbs()
    {
        foreach (var o in _hsOrbs.Values) o.Present = false;
        foreach (var e in _f.Ents)
        {
            if (e.IsPlayer || !IsOrb(e.Base) || !e.HasPos) continue;
            if (!_hsOrbs.TryGetValue(e.Uuid, out var o)) _hsOrbs[e.Uuid] = o = new HsOrb();
            o.X = e.X; o.Z = e.Z; o.Present = true;
        }
        _hsGone.Clear();
        foreach (var kv in _hsOrbs) if (!kv.Value.Present) _hsGone.Add(kv.Key);
        foreach (var u in _hsGone)
        {
            var o = _hsOrbs[u];
            _hsOrbs.Remove(u);
            long best = 0; float bd = HsOrbEnterR;
            foreach (var p in _f.Ents)
            {
                if (p.IsPlayer || p.Base != Pool || !p.HasPos) continue;
                float d = Dist(o.X, o.Z, p.X, p.Z);
                if (d <= bd) { bd = d; best = p.Uuid; }
            }
            if (best != 0 && _hsFilled.Add(best)) Log?.Invoke($"engram pool filled (orb entered, {bd:0.0} m) {_hsFilled.Count}/{HsRings}");
        }
    }

    private int EmergenceLayer()
    {
        int em = 0;
        foreach (var b in _f.Buffs)
            if (b.Id == BEmergence && TryEnt(b.Target, out var e) && !e.IsPlayer) em = Math.Max(em, Math.Max(1, b.Layer));
        return em;
    }

    private static bool IsOrb(int baseId) => Array.IndexOf(HsOrbs, baseId) >= 0;

    private bool AnyBuff(int id)
    {
        foreach (var b in _f.Buffs) if (b.Id == id) return true;
        return false;
    }

    private bool AnyPlayerBuff(int id)
    {
        foreach (var b in _f.Buffs) if (b.Id == id && TryEnt(b.Target, out var p) && p.IsPlayer) return true;
        return false;
    }
}
