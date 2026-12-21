using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 2 JUDGMENT (recording t 230–392 and 516–639). Domain dummy 10350021 at the centre carries 829633 for the whole phase
// (warn 1035002101 Ø 31): red centre r 15.5 "NO ENTRY" until 829633 goes. Three pillars = dummies 10350052 (829620, warn
// Ø 12 → r 6) at r ≈ 32 turning clockwise ≈ 7.3 °/s: red circles at their LIVE positions + clockwise arrows. Yellow
// circles = dummies 10350029 (829644) dropped UNDER THE BOSS: warn 1035002901 (5 s) → dashed + "OUT n" (+ card for players
// inside), then solid. A yellow circle is ACTIVE (drawn, counted, "inside" checks) while it has 829644 AND NOT 829643 —
// nothing else: recording 195120 — Judgment 1 circles get 829643 ("hidden at phase switch") at the sky phase (392.3), it is
// REMOVED at the Judgment 2 domain start (516.2) so the three old circles are live again, two new ones join (548.2, 593.6),
// all five lose 829644 at the kill (639.2). (The first build kept only circles whose 829644 started after this domain —
// wrong: the old ones DO come back.) The row count = active circles.
// Static marks (centre + solid yellow) are baked into the painter's base layer (Static / StaticKey) — redrawn only when
// that set changes, never per paint (Plugin-Performance-Rules §5).
// My Sin (viewed player, whole fight): 829604 layers = hits toward a stack (yellow "n/5"), 829602 layers = Sin's
// Punishment stacks (red "n/5", 120 s timer); at 4 stacks a red "next stack = Ultimate Sin". Ultimate Sin 829603 (12 s,
// forced walk + death): row for everyone, card for the holder; it also hits allies within 5 m of the holder → red r 5 ring
// on the map at the holder's live spot + "STAY AWAY FROM <name>" for the viewed player while inside it. The pizza AOE 10350032 is raid-wide → no callout (spec).
internal sealed partial class MidnightSun
{
    private bool _jOn;
    private long _jUuid, _jStart;
    private long _jStaticSig = -1;
    private int _jYellowLogged;
    private long _jPillarLogT;
    private float _jPillarLogYaw = float.NaN;

    private void ResetJudgment()
    {
        _jOn = false; _jUuid = _jStart = 0; _jStaticSig = -1; _jYellowLogged = 0; _jPillarLogT = 0; _jPillarLogYaw = float.NaN;
        Static.Clear(); StaticKey = "";
    }

    private void JudgmentRules()
    {
        // Yellow circles HIDDEN by 829643 (sky phase / vortex 2 — 392.3–516.2 in recording 195120): a faint reminder on the
        // minimap only (user 12-21) — thin dashed yellow outline at 0.35 alpha, no fill, no label; never counted, no cards,
        // no inside checks (those loops below skip 829643). Back to solid when 829643 goes.
        foreach (var e in _f.Ents)
            if (e.Base == Yellow && e.HasPos && HasBuff(e.Uuid, BYellow) && HasBuff(e.Uuid, BYellowEnd))
                Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = e.X, Z = e.Z, R = YellowR, Color = CYellow, Dashed = true,
                                         Clip = true, Ghost = true });
        int di = -1;
        MsBuff db = default;
        for (int i = 0; i < _f.Ents.Count; i++)
            if (_f.Ents[i].Base == Domain && BuffOn(_f.Ents[i].Uuid, BDomain, out db)) { di = i; break; }
        if (di < 0)
        {
            if (_jOn) { Log?.Invoke("judgment end"); ResetJudgment(); }
            return;
        }
        var d = _f.Ents[di];
        if (!_jOn || _jUuid != d.Uuid)
        {
            _jOn = true; _jUuid = d.Uuid; _jStart = StartOf(db); _jYellowLogged = 0;
            Log?.Invoke($"judgment start, centre {Pose(d.HasPos, d.X, d.Z, float.NaN)} r {CentreR}");
        }
        float cx = d.HasPos ? d.X : 0f, cz = d.HasPos ? d.Z : 0f;

        // Yellow circles of THIS domain.
        int solid = 0, total = 0;
        long sig = _jUuid;
        bool rowUp = _now - _jStart < JRowIntroMs;               // the row: phase start, then around each yellow circle
        foreach (var e in _f.Ents)
        {
            if (e.Base != Yellow || !e.HasPos || !BuffOn(e.Uuid, BYellow, out var yb) || HasBuff(e.Uuid, BYellowEnd)) continue;
            long ys = StartOf(yb);
            total++;
            long arm = WarnFor(WYellow, e.Uuid, ys - 2000, ys + 500, out var w) ? w.Tick : ys;
            long solidAt = arm + YellowArmMs;
            if (_now >= arm && _now < solidAt + JRowAfterSolidMs) rowUp = true;
            if (_now < solidAt)
            {
                Circle(Shapes, e.X, e.Z, YellowR, CYellow, 0.08f, dashed: true);
                Text(Shapes, e.X, e.Z + YellowR - 1.7f, MapSec("OUT", solidAt), CYellow, 2.6f);
                if (_selfOk && InCircle(_sx, _sz, e.X, e.Z, YellowR))
                    Card("ms:j:arm", 14, L("rm.mech.ms.n.judgment"), L("rm.mech.ms.yellowArm"), L("rm.mech.ms.yellowArmLine"),
                         CYellow, false, arm, solidAt, calm: true);   // yellow at every time (prototype): not active yet
            }
            else
            {
                solid++;
                sig = sig * 1_000_003L + e.Uuid;
                if (_selfOk && InCircle(_sx, _sz, e.X, e.Z, YellowR))
                    Card("ms:j:yellow", 30, L("rm.mech.ms.n.judgment"), L("rm.mech.ms.outYellow"), L("rm.mech.ms.sinLine"), CRed, true);
            }
        }
        if (total > _jYellowLogged) { _jYellowLogged = total; Log?.Invoke($"yellow circle {total} dropped (r {YellowR})"); }
        if (_selfOk && InCircle(_sx, _sz, cx, cz, CentreR))
            Card("ms:j:centre", 29, L("rm.mech.ms.n.judgment"), L("rm.mech.ms.leaveCentre"), L("rm.mech.ms.sinLine"), CRed, true);
        BuildJudgmentStatic(sig, cx, cz);

        // Pillars at their live spots + clockwise arrows; PILLAR COMING when one reaches the viewed player within ~2 s.
        int threat = -1; float threatSec = float.MaxValue;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var p = _f.Ents[i];
            if (p.Base != Pillar || !p.HasPos || !HasBuff(p.Uuid, BPillar)) continue;
            Circle(Shapes, p.X, p.Z, PillarR, CRed, 0.35f);
            float r = MathF.Sqrt(p.X * p.X + p.Z * p.Z), b = Bearing(p.X, p.Z);
            Shapes.Add(new MsShape { Kind = MsShapeKind.Arrow, X = 0f, Z = 0f, R = r, Yaw = b + 12f, Half = 14f, Color = CRed });
            float sec = PillarReach(r, b);
            if (sec < threatSec) { threatSec = sec; threat = i; }
            LogPillar(p, b);
        }
        if (threat >= 0 && threatSec <= PillarLookSec)
        {
            var p = _f.Ents[threat];
            Circle(Shapes, p.X, p.Z, PillarR, CWhite, 0f, dashed: true);
            long hit = _now + (long)(threatSec * 1000f);
            Card("ms:j:pillar", 15, L("rm.mech.ms.n.judgment"), L("rm.mech.ms.pillar"), L("rm.mech.ms.pillarLine"), CRed, true,
                 _now, hit);
        }

        // The phase lasts ~2.5 min: a row for all of it blocks the view (user) → only for the first JRowIntroMs and from
        // each yellow circle's 5 s warning to JRowAfterSolidMs after it turns solid. Map marks and cards are unaffected.
        if (rowUp) Row("ms:judg", F1("rm.mech.ms.judgYellow", total), CRed, 410, 0, 0, L("rm.mech.ms.judgHint"));
    }

    private const long JRowIntroMs = 8000;                   // Judgment row after the phase starts
    private const long JRowAfterSolidMs = 3000;              // … and after each yellow circle turns solid

    // Seconds until a pillar at radius r / bearing b (turning clockwise at PillarRate) covers the viewed player; MaxValue =
    // not within the look-ahead, or the player already stands in it (that hit is already happening — no warning).
    private float PillarReach(float r, float b)
    {
        if (!_selfOk) return float.MaxValue;
        for (int k = 0; k <= 8; k++)
        {
            float tau = PillarLookSec * k / 8f;
            var (fx, fz) = Fwd(b + PillarRate * tau);
            if (!InCircle(_sx, _sz, fx * r, fz * r, PillarR)) continue;
            return k == 0 ? float.MaxValue : tau;
        }
        return float.MaxValue;
    }

    // Developer: the measured turn rate once per ~5 s (the spec's 7.3 °/s clockwise is to be confirmed).
    private void LogPillar(in MsEnt p, float b)
    {
        if (Log == null) return;
        if (float.IsNaN(_jPillarLogYaw) || _now - _jPillarLogT > 5000)
        {
            if (!float.IsNaN(_jPillarLogYaw) && _now - _jPillarLogT < 8000)
                Log($"pillar turn {Wrap(b - _jPillarLogYaw) / ((_now - _jPillarLogT) / 1000f):0.00} °/s (+ = clockwise), r {MathF.Sqrt(p.X * p.X + p.Z * p.Z):0.0}");
            _jPillarLogYaw = b; _jPillarLogT = _now;
        }
    }

    // Centre "NO ENTRY" + every SOLID yellow circle → the static list (painter base layer), rebuilt when the set changes.
    private void BuildJudgmentStatic(long sig, float cx, float cz)
    {
        if (sig == _jStaticSig) return;
        _jStaticSig = sig;
        Static.Clear();
        Circle(Static, cx, cz, CentreR, CRed, 0.22f);
        foreach (var e in _f.Ents)
        {
            if (e.Base != Yellow || !e.HasPos || !BuffOn(e.Uuid, BYellow, out var yb) || HasBuff(e.Uuid, BYellowEnd)) continue;
            long ys = StartOf(yb);
            long arm = WarnFor(WYellow, e.Uuid, ys - 2000, ys + 500, out var w) ? w.Tick : ys;
            if (_now >= arm + YellowArmMs) Circle(Static, e.X, e.Z, YellowR, CYellow, 0.22f);
        }
        Text(Static, cx, cz - 4.8f, "NO ENTRY", CRed, 2.4f);
        StaticKey = "ms" + sig.ToString("x");
    }

    // ── My Sin / Ultimate Sin ───────────────────────────────────────────────────────────────────────────────────────
    private readonly List<long> _usin = new();

    private void SinRules()
    {
        int hits = 0, stacks = 0;
        long sEnd = 0, sStart = 0;
        if (_self != 0)
        {
            if (BuffOn(_self, BHits, out var h)) hits = Math.Clamp(h.Layer, 0, SinBoxes);
            if (BuffOn(_self, BStacks, out var s)) { stacks = Math.Clamp(s.Layer, 0, SinBoxes); sEnd = EndOf(s); sStart = StartOf(s); }
        }
        // Only while there is something to count (user decision): no row at the fight start, after the stacks expire or a
        // death clears them — both 829604 and 829602 at 0 → no row (live and replay alike).
        if (hits > 0 || stacks > 0)
            Row("ms:sin", L("rm.mech.ms.mySin"), CYellow, 390, sEnd > _now ? sStart : 0, sEnd > _now ? sEnd : 0, SinDetail(hits, stacks));

        _usin.Clear(); _usinEnd.Clear();
        long end = 0, start = 0, nearUuid = 0, nearStart = 0, nearEnd = 0;
        float nearD2 = float.MaxValue;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BUltSin || !TryEnt(b.Target, out var p) || !p.IsPlayer || p.Dead) continue;   // dead → off the list
            if (EndOf(b) > 0 && EndOf(b) <= _now) continue;   // time up (buff not removed yet): no "Anya 0s" / negative timer
            _usin.Add(b.Target); _usinEnd.Add(EndOf(b));
            // Row timer = the SOONEST holder (whoever dies first) — a 2nd holder must not reset it (195120: 624.7 / 632.1).
            if (end == 0 || EndOf(b) < end) { end = EndOf(b); start = StartOf(b); }
            if (_usinLogged.Add(b.Target * 31 + StartOf(b))) Log?.Invoke($"ultimate sin on {NameOf(b.Target)}, ally ring r {UltSinAllyR}");
            if (IsSelf(b.Target))
                Card("ms:usin", 1, L("rm.mech.ms.n.ultSin"), L("rm.mech.ms.ultSinCard"), L("rm.mech.ms.ultSinLine"), CRed, true,
                     StartOf(b), EndOf(b));
            if (!p.HasPos) continue;
            // It also hits ALLIES within 5 m of the holder (BuffTable; warn 829603 Ø 10 on the holder; recorded hits
            // 2.1–4.6 m): red ring at the holder's live spot, and a card for the viewed player standing inside it.
            Circle(Shapes, p.X, p.Z, UltSinAllyR, CRed, 0.15f);
            if (IsSelf(b.Target) || !_selfOk) continue;
            float dx = _sx - p.X, dz = _sz - p.Z, d2 = dx * dx + dz * dz;
            if (d2 <= UltSinAllyR * UltSinAllyR && d2 < nearD2) { nearD2 = d2; nearUuid = b.Target; nearStart = StartOf(b); nearEnd = EndOf(b); }
        }
        if (nearUuid != 0)                                       // one card: the nearest holder (Card pools by key)
            Card("ms:usin:away", 2, L("rm.mech.ms.n.ultSin"), FS("rm.mech.ms.usinAway", NameOf(nearUuid)), L("rm.mech.ms.usinAwayLine"),
                 CRed, true, nearStart, nearEnd);
        if (_usin.Count > 0) Row("ms:usin", L("rm.mech.ms.n.ultSin"), CRed, 391, start, end, UsinDetail());
    }

    private const float UltSinAllyR = 5f;                    // Ultimate Sin ally damage (warn 829603 scale 10 = Ø)
    private readonly HashSet<long> _usinLogged = new();      // (holder, start) already logged
    private readonly List<long> _usinEnd = new();             // parallel to _usin: each holder's end
    private readonly List<int> _usinOrder = new();
    private Comparison<int>? _usinCmp;

    // "Anya 4s · Tiffany 11s" — every holder with their own seconds, soonest first ("You" for the viewed player). One
    // line: over 40 chars → the first two + " +n". Rebuilt only when a holder or a second changes (Cached).
    private string UsinDetail()
    {
        _usinOrder.Clear();
        for (int i = 0; i < _usin.Count; i++) _usinOrder.Add(i);
        _usinOrder.Sort(_usinCmp ??= (a, b) => _usinEnd[a].CompareTo(_usinEnd[b]));   // cached: no delegate per tick
        long sig = _self;
        foreach (int i in _usinOrder) sig = (sig * 1_000_003L + _usin[i]) * 64 + Secs(_usinEnd[i]);
        if (Cached("usin", sig, out var t)) return t;
        var sb = new System.Text.StringBuilder();
        int shown = 0;
        foreach (int i in _usinOrder)
        {
            string part = NameOf(_usin[i]) + " " + F1("rm.mech.ms.secShort", Secs(_usinEnd[i]));
            if (shown > 0) part = " · " + part;
            int rest = _usinOrder.Count - shown;
            if (shown >= 2 && sb.Length + part.Length > UsinMaxChars) { sb.Append(" +").Append(rest); break; }
            sb.Append(part);
            shown++;
        }
        return Store("usin", sig, sb.ToString());
    }
    private const int UsinMaxChars = 40;

    // "Hits 3/5 · Stacks 2/5" — hit count yellow, stack count red (+ red "Next stack = Ultimate Sin …" at 4 stacks).
    // NUMBERS, not boxes: the "■" glyph is missing from the game font (the first build's row read just "Hits  Stacks").
    // Built only when a count changes (Cached), so no per-poll string building.
    private string SinDetail(int hits, int stacks)
    {
        long sig = hits * 16 + stacks;
        if (Cached("sin", sig, out var t)) return t;
        string s = string.Format(L("rm.mech.ms.sinCounts"), Col(HexYellow, hits + "/" + SinBoxes), Col(HexRed, stacks + "/" + SinBoxes));
        if (stacks >= UltSinAt) s += " · " + Col(HexRed, L("rm.mech.ms.nextUlt"));
        return Store("sin", sig, s);
    }
}
