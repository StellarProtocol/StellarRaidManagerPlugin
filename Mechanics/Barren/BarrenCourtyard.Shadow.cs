using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 4 HRUGA'S SHADOW (approved barren-hruga-shadow-APPROVED.html, option A): the boss casts 470119 → the game's DBM countdown
// 47011901 (15 s) → raid hit 884631 + freeze 884633 on everyone. At the hit the boss gets a shield (AttrShieldList) and
// Emergence 884636 (−1 % damage taken per stack, ramps to 99); 4 energy balls (884640 dummies) each follow a player
// (884641 fired by the ball) and must be walked into one of the 4 Engram pools (884642 dummies; the pool casts 470121 when
// filled, Emergence −25); Ill Omen adds 4703 walk to the boss and add Emergence +15 on arrival. Phase end = shield break
// (884634 removed, Omens despawn).
//   before the hit  row "Hruga's Shadow · n s" + "Raid damage · then lead orbs to rings"; card HEAVY RAID DAMAGE ·
//                   Defensive now (everyone, last 5 s)
//   after the hit   row "Boss shield · n%" (cyan value bar = shield left vs its max seen this phase), right "Rings n/4",
//                   detail "Boss takes −n% damage · fill rings" → (4/4) "… · kill Omens" while Emergence > 0, else "Break
//                   the shield now"; option A: an Omen arrival (Emergence +15 in one tick) → orange outline 3 s + right
//                   "OMEN +15" (+30 / +45 when they arrive together); row "Omens · n alive"; card ORB FOLLOWS YOU (blue)
//   map             .Shadow.Map.cs
// Timing: the DBM end when pushed (it is what the game shows), else the cast + 15 s. Never the first sight of a dummy.
internal sealed partial class BarrenCourtyard
{
    private sealed class HsOrb { public float X, Z; public bool Present; }

    private bool _hsOn, _hsHitDone, _hsPhaseSeen, _hsShieldSeen;
    private long _hsHit, _hsHitAt, _hsLastHit, _hsEndedAt, _hsShieldMax, _hsOmenUntil;
    private int  _hsEmerg = -1, _hsOmenSum, _hsRings, _hsOmens;
    private readonly HashSet<long> _hsFilled = new();
    private readonly Dictionary<long, HsOrb> _hsOrbs = new();
    private readonly List<long> _hsGone = new();

    /// <summary>The live source reads the boss shield only while this is true (after the raid hit, until the break).</summary>
    public bool WantShield => _hsOn && _hsHitDone;

    private void ResetShadow()
    {
        _hsOn = _hsHitDone = _hsPhaseSeen = _hsShieldSeen = false;
        _hsHit = _hsHitAt = _hsLastHit = _hsEndedAt = _hsShieldMax = _hsOmenUntil = 0;
        _hsEmerg = -1; _hsOmenSum = _hsRings = _hsOmens = 0;
        _hsFilled.Clear(); _hsOrbs.Clear();
    }

    private void StartShadow(long hit, bool hitDone, string why)
    {
        bool fresh = !_hsOn;
        _hsOn = true; _hsHit = hit; _hsHitDone = hitDone;
        if (hitDone) _hsHitAt = _now;
        if (!fresh) return;
        _hsPhaseSeen = _hsShieldSeen = false; _hsShieldMax = 0; _hsEmerg = -1; _hsOmenSum = 0; _hsOmenUntil = 0;
        _hsFilled.Clear(); _hsOrbs.Clear();
        Log?.Invoke($"hruga's shadow start ({why}) hit in {(hit - _now) / 1000f:0.0}s");
    }

    private void EndShadow(string why)
    {
        Log?.Invoke($"hruga's shadow end ({why}) rings {_hsRings}/{HsRings} emergence {Math.Max(0, _hsEmerg)}");
        _hsLastHit = _hsHit; _hsEndedAt = _now;
        _hsOn = _hsHitDone = false;
    }

    private void ShadowRules(bool boss)
    {
        // Start: the cast (+15 s), the DBM countdown (wins: it is the game's own number), or — joined late / cast missed —
        // the pools themselves (already past the hit). Never re-open a phase from its own stale countdown / leftovers.
        foreach (var c in _f.Casts)
            if (c.Skill == HsCast && (!_hsOn || c.Tick > _hsHit)) StartShadow(c.Tick + HsHitMs, false, "cast");
            else if (c.Skill == PoolCast && _hsOn) { _hsFilled.Add(c.Caster); Log?.Invoke($"engram pool filled (cast) {_hsFilled.Count}/{HsRings}"); }
        long dbm = _in.DbmShadowEnd;
        if (dbm > 0 && dbm != _hsLastHit && dbm > _now - 1_000 && !_hsHitDone && (!_hsOn || dbm != _hsHit))
            StartShadow(dbm, false, "dbm");
        if (!_hsOn && (_hsEndedAt == 0 || _now - _hsEndedAt > HsRejoinMs) && FindBase(Pool) >= 0)
            StartShadow(_now, true, "pools present");
        if (!_hsOn) return;

        if (!_hsHitDone && (_now >= _hsHit || AnyPlayerBuff(BHsHit) || AnyPlayerBuff(BHsFreeze)))
        {
            _hsHitDone = true; _hsHitAt = _now;
            Log?.Invoke("hruga's shadow raid hit");
        }
        if (!_hsHitDone) { ShadowBefore(); return; }

        // ── after the hit ──
        bool phaseBuff = AnyBuff(BHsPhase);
        _hsPhaseSeen |= phaseBuff;
        if (_in.ShieldOk && _in.ShieldCur > 0) { _hsShieldSeen = true; if (_in.ShieldCur > _hsShieldMax) _hsShieldMax = _in.ShieldCur; }
        if (_hsPhaseSeen && !phaseBuff) { EndShadow("884634 removed"); return; }
        if (_hsShieldSeen && _in.ShieldOk && _in.ShieldCur <= 0) { EndShadow("shield broken"); return; }
        if (!boss || _now - _hsHitAt > HsMaxMs) { EndShadow(boss ? "timeout" : "boss gone"); return; }

        int em = EmergenceLayer();
        if (_hsEmerg >= 0 && em - _hsEmerg >= HsOmenMinJump)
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
        Row("bc:hs", L("rm.mech.bc.hs.row"), CRed, 230, _hsHit - HsHitMs, _hsHit, L("rm.mech.bc.hs.hint"));
        if (_hsHit - _now <= HsCardMs)
            Card("bc:hs:hit", 2, L("rm.mech.bc.n.shadow"), L("rm.mech.bc.hs.heavy"), L("rm.mech.bc.hs.heavyLine"), CRed, true,
                 _hsHit - HsCardMs, _hsHit);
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
