using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 7 NEAR / FAR CHAINS (approved barren-chains-APPROVED.html + barren-chains-line-APPROVED.html): the boss casts 470111 →
// clone 4702 + 4 NEW puddles at r 12 (884606 black / 884607 white — the Voidscar puddle ids, so ChainClassify takes them
// away from the Voidscar rules), marks 884609 near (black) / 884610 far (white), tethers 884608 chaining clone → 1st → 2nd
// → 3rd → 4th. Hits one by one every 4 s, the first ~21.5 s after the clone: a WHITE = far hit 470113 (everything except
// r 12.4 around it → stand IN), a BLACK = near hit 470112 (r 12 around it → get OUT). Hits feed Phantom Shade (.Puddles.cs).
// Order: (a) the 884608 chain links (LogicEffect Linking, one per ~2 s from clone +5.6 s, .Chains.Order.cs) → numbers ONE
// LINK AT A TIME (approved barren-nearfar-progressive.html; 3 known → the 4th too) + the purple chain line; (b) fallback
// (approved): nothing as "next" before hit 1, after hit 1 both neighbouring blacks "2?", after hit 2 the direction is known
// → 3 and 4 exact. A wrong line is worse than none: the chain line is drawn ONLY from (a). The hit TYPE (colour / IN / OUT)
// is shown only once 884609 / 884610 is on the puddle (user); before that a puddle is a dashed silver outline with no
// label, no next-hit area and no card — order numbers still show.
//   map    (approved barren-nearfar-label.html option A) puddles in colour, the order digit INSIDE, IN / OUT below; the
//          next hit: red ring round the puddle + "9.5S" above + a dashed red area (far = arena minus the r 12.4 hole,
//          near = r 12 disc); a dashed yellow line from you to the white puddle when the next is far and you are outside
//   cards  inside the next red area: INTO THE WHITE PUDDLE · Far hit / AWAY FROM BLACK PUDDLES · Near hit
//   row    "Near/Far · n/4 · s" + "Next: White · stand in" / "Next: Black · get out"; before hit 1 "White: stand IN ·
//          Black: get OUT"
//   after  the crystals do NOT despawn after hit 4 (12-22 18:05): they sit still, then orbit + carry the wave rings in the
//          next Hruga's Shadow. So when the round is OVER (4 hits seen, or the clone gone and hit 4's time passed, or the
//          round timed out past hit 4) its crystals are RELEASED (ReleaseChainPuddles): out of the chain set into
//          _nfReleased, and UpdatePuddles takes them as ordinary Voidscar puddles (base colour). A later round never
//          re-classifies a released uuid; its fresh crystals are chain crystals as usual.
internal sealed partial class BarrenCourtyard
{
    // HitNo 1..4, 0 = not hit. Typed = the game has assigned the hit type (884609 / 884610 seen, latched); until then Black
    // is only the spawn-colour guess and is never SHOWN (map / row / card treat the puddle as type-unknown).
    private sealed class NfPud { public long U; public bool Black, Typed, Present, Hit; public int HitNo; public float X, Z, Bear; }

    private bool _nfOn, _nfOrderOk;
    private long _nfStart, _nfEndedAt, _nfLastHit, _nfClone;
    private int  _nfHits;
    private bool _nfLastBlack;
    private readonly List<NfPud> _nfPuds = new();
    private readonly NfPud?[] _nfOrder = new NfPud?[NfHits];
    private readonly List<NfPud> _nfNext = new();
    private readonly HashSet<long> _nfChainSet = new();            // chain puddle uuids (the Voidscar rules skip them)
    private readonly HashSet<long> _nfReleased = new();            // finished-round crystals handed to the Voidscar rules
    private readonly Dictionary<long, long> _pudFirst = new();     // puddle uuid → first-seen tick (classification only)
    private readonly List<long> _nfGone = new();

    private void ResetChains()
    {
        ResetChainPhase();
        _nfEndedAt = _nfClone = 0;
        _nfChainSet.Clear(); _nfReleased.Clear(); _pudFirst.Clear();
    }

    // One near/far round's state (the puddle first-seen times survive: the puddles spawn 0.2 s BEFORE the clone).
    private void ResetChainPhase()
    {
        _nfOn = _nfOrderOk = false; _nfStart = _nfLastHit = 0; _nfHits = 0;
        _nfPuds.Clear(); _nfNext.Clear(); ResetChainOrder();
        Array.Clear(_nfOrder);
    }

    private bool IsChainPuddle(long u) => _nfChainSet.Contains(u);
    private bool IsReleasedCrystal(long u) => _nfReleased.Contains(u);

    // Before the Voidscar rules: start the phase on the clone, then mark the near/far puddles (a chain buff on them, or
    // spawned within NfSpawnWinMs of the clone — they appear 0.2 s before it, the marks come 2.5 s later).
    private void ChainClassify()
    {
        int ci = FindBase(Clone);
        if (ci >= 0 && !_nfOn && (_nfEndedAt == 0 || _now - _nfEndedAt > NfSpawnWinMs * 4) && _f.Ents[ci].Uuid != _nfClone)
        {
            ResetChainPhase();
            _nfOn = true; _nfStart = _now; _nfClone = _f.Ents[ci].Uuid;
            Log?.Invoke($"near/far: clone {_nfClone >> 16} appeared — hit 1 in {NfFirstMs / 1000f:0.0}s");
        }
        foreach (var c in _f.Casts)                               // the clone's own 470111 cast, when sampled earlier
            if (c.Skill == CloneCast && _nfOn && c.Tick < _nfStart && _nfStart - c.Tick < NfSpawnWinMs) _nfStart = c.Tick;
        _nfGone.Clear();
        foreach (var kv in _pudFirst) if (!TryEnt(kv.Key, out _)) _nfGone.Add(kv.Key);
        foreach (var u in _nfGone) { _pudFirst.Remove(u); _nfChainSet.Remove(u); _nfReleased.Remove(u); }
        foreach (var e in _f.Ents)
        {
            if (e.IsPlayer || (e.Base != PudBlack && e.Base != PudWhite)) continue;
            if (!_pudFirst.TryGetValue(e.Uuid, out long first)) _pudFirst[e.Uuid] = first = _now;
            // Released = an old round's crystal (now a Voidscar puddle): a lingering chain/type buff must not pull it back.
            if (_nfChainSet.Contains(e.Uuid) || _nfReleased.Contains(e.Uuid)) continue;
            bool chain = HasBuff(e.Uuid, BChain) || HasBuff(e.Uuid, BNear) || HasBuff(e.Uuid, BFar)
                         || (_nfOn && Math.Abs(first - _nfStart) <= NfSpawnWinMs);
            if (!chain) continue;
            _nfChainSet.Add(e.Uuid);
            Log?.Invoke($"near/far puddle {(e.Base == PudBlack ? "black" : "white")} at ({e.X:0.0},{e.Z:0.0}) bearing {Bearing(e.X, e.Z):0}");
        }
    }

    private void ChainRules(bool boss)
    {
        if (!_nfOn) return;
        SyncChainPuddles();
        foreach (var c in _f.Casts)
            if (c.Skill == NearCast || c.Skill == FarCast) ChainHit(c);
        if (!_nfOrderOk || _nfInfer) TryChainOrderTick();       // .Chains.Order.cs (progressive; until the 4th link is real)
        bool any = false;
        foreach (var p in _nfPuds) any |= p.Present;
        long next = _nfHits == 0 ? _nfStart + NfFirstMs : _nfLastHit + NfStepMs;
        bool cloneGone = FindBase(Clone) < 0;
        // Hit 4's due time: from the schedule, or later if the real hits ran late (each is 4 s after the last one seen).
        long hit4Due = _nfStart + NfFirstMs + NfStepMs * (NfHits - 1);
        if (_nfHits > 0) hit4Due = Math.Max(hit4Due, _nfLastHit + NfStepMs * (NfHits - _nfHits));
        // Round OVER = every hit seen, or hit 4's time has passed (+ grace) with the clone gone, or the timeout past hit 4.
        // A missed cast (3/4 seen) still ends via the clone / timeout, so its crystals are released all the same.
        bool over = _nfHits >= NfHits || (cloneGone && _now > hit4Due + NfHitGraceMs)
                    || _now - _nfStart > NfFirstMs + NfStepMs * NfHits + 6_000;
        if (over || !boss || (!any && cloneGone && _now - _nfStart > NfSpawnWinMs))
        {
            Log?.Invoke($"near/far end: {_nfHits}/{NfHits} hits");
            _nfOn = false; _nfEndedAt = _now;
            // Over → the crystals become Voidscar puddles (they orbit + wave in the next Hruga's Shadow). Any other end
            // (boss gone, nothing left) keeps them claimed: a boss down resets everything anyway.
            if (over) ReleaseChainPuddles();
            return;
        }
        // A hit due longer ago than the grace with no cast seen: with a known next link (order prefix) it is that one (inferred).
        if (_nfKnown > 0 && _now > next + NfHitGraceMs && NextInOrder() is { } miss)
        {
            MarkHit(miss, next, "inferred (no cast seen)");
            next = _nfLastHit + NfStepMs;
        }
        PickNext();
        ChainOut(next);
    }

    // The finished round's crystals leave the chain set (ChainRules no longer runs, so the near/far map / rows / cards
    // stop drawing them) and UpdatePuddles claims them next tick — their first-seen is long past the grace.
    private void ReleaseChainPuddles()
    {
        int n = _nfChainSet.Count;
        if (n == 0) return;
        foreach (var u in _nfChainSet) _nfReleased.Add(u);
        _nfChainSet.Clear();
        _nfPuds.Clear(); _nfNext.Clear();
        Log?.Invoke($"near/far crystals released to puddles: {n}");
    }

    private void SyncChainPuddles()
    {
        foreach (var p in _nfPuds) p.Present = false;
        foreach (var e in _f.Ents)
        {
            if (e.IsPlayer || !IsChainPuddle(e.Uuid) || !e.HasPos) continue;
            NfPud? p = null;
            foreach (var q in _nfPuds) if (q.U == e.Uuid) { p = q; break; }
            if (p == null) { if (_nfPuds.Count >= NfHits * 2) continue; _nfPuds.Add(p = new NfPud { U = e.Uuid }); }
            p.Present = true; p.X = e.X; p.Z = e.Z; p.Bear = Bearing(e.X, e.Z);
            // The real hit type is 884609 near / 884610 far, added ~2.7 s after spawn — NOT the spawn base (12-22 18:05: two
            // crystals got the opposite type). Latched once seen, so a type buff dropping at the hit can't revert it to the guess.
            bool near = HasBuff(e.Uuid, BNear), far = HasBuff(e.Uuid, BFar);
            if (near || far) { p.Typed = true; p.Black = near; }
            else if (!p.Typed) p.Black = e.Base == PudBlack;     // guess: only for hit matching, never displayed
        }
    }

    private void ChainHit(in MsCast c)
    {
        bool black = c.Skill == NearCast;
        NfPud? hit = null;
        foreach (var p in _nfPuds) if (IsSame(p.U, c.Caster)) { hit = p; break; }
        if (hit == null && c.HasPos)                              // caster not a known puddle → nearest unhit of that colour
        {
            float bd = 4f;
            foreach (var p in _nfPuds)
                if (!p.Hit && p.Black == black && Dist(p.X, p.Z, c.X, c.Z) < bd) { bd = Dist(p.X, p.Z, c.X, c.Z); hit = p; }
        }
        if (hit == null || hit.Hit) { Log?.Invoke($"near/far {(black ? "near" : "far")} cast by {c.Caster >> 16} — no puddle matched"); return; }
        if (!hit.Typed) { hit.Typed = true; hit.Black = black; }   // the hit cast itself reveals the type (type buff missed)
        MarkHit(hit, c.Tick, black ? "near cast" : "far cast");
    }

    private void MarkHit(NfPud p, long tick, string why)
    {
        p.Hit = true; p.HitNo = ++_nfHits; _nfLastHit = tick; _nfLastBlack = p.Black;
        Log?.Invoke($"near/far hit {_nfHits}/{NfHits}: {(p.Black ? "black" : "white")} bearing {p.Bear:0} ({why})");
    }

    private NfPud? NextInOrder()
    {
        foreach (var p in _nfOrder) if (p != null && !p.Hit) return p;
        return null;
    }

    // The next hit's puddle(s): from the chain order (as soon as its prefix reaches the next hit — order[0] alone already
    // names hit 1), else the approved fallback (neighbours of hit 1 → "2?", then the sweep).
    private void PickNext()
    {
        _nfNext.Clear();
        if (_nfKnown > 0 && NextInOrder() is { } n) { _nfNext.Add(n); return; }
        if (_nfOrderOk) return;
        if (_nfHits == 0) return;
        NfPud? h1 = ByHitNo(1), h2 = ByHitNo(2);
        if (h1 == null) return;
        if (_nfHits == 1)
        {
            NfPud? a = Neighbour(h1, 1), b = Neighbour(h1, -1);
            if (a is { Hit: false }) _nfNext.Add(a);
            if (b is { Hit: false } && b != a) _nfNext.Add(b);
            return;
        }
        if (h2 == null) return;
        int dir = Neighbour(h1, 1) == h2 ? 1 : Neighbour(h1, -1) == h2 ? -1 : 0;
        if (dir == 0) return;                                     // not a sweep round the circle → draw nothing (approved)
        if (ByHitNo(_nfHits) is { } last && Neighbour(last, dir) is { Hit: false } nx) _nfNext.Add(nx);
    }

    private NfPud? ByHitNo(int n)
    {
        foreach (var p in _nfPuds) if (p.HitNo == n) return p;
        return null;
    }

    // The angular neighbour round the boss centre: dir +1 = bearing rises (clockwise from above), −1 = falls.
    private NfPud? Neighbour(NfPud p, int dir)
    {
        NfPud? best = null; float bd = 361f;
        foreach (var q in _nfPuds)
        {
            if (q == p) continue;
            float d = Wrap(q.Bear - p.Bear) * dir;
            if (d < 0f) d += 360f;
            if (d > 0.5f && d < bd) { bd = d; best = q; }
        }
        return best;
    }
}
