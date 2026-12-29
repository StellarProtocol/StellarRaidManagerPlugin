using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.RaidManager;

// 1→3 VOIDSCAR (approved barren-voidmark-APPROVED.html §3 + barren-voidscar-waves-APPROVED.html):
//   Rend    the resolve puts Voidscar Rend 884618 (black) / 884619 (white) on the matched players (4 s) → a puddle dummy
//           (884606 black / 884607 white) drops where each stands. Dashed circle in the colour on each carrier + "BLACK n";
//           card BLACK / WHITE PUDDLE IN n; option A: same-colour carriers get a thin line from you + their name; row
//           "Voidscar puddles" (Black: … · White: …).
//   Puddles still ~22 s (harmless), then on 470117 they orbit the boss at their drop radius, ~15°/s, black and white in
//           OPPOSITE senses. Drawn in colour, merged per spot ("BLACK X2" — the map font has no ×), an arc arrow for the
//           sense (measured once moving, else Black/WhiteDir), a faint orbit path; while moving a purple r 3 hazard
//           (it hurts) + card VOIDSCAR UNDER YOU. Row "Voidscar puddles · waiting" until they move.
//   Waves   every 4 s a ring warn buff 884643–884646 on each puddle → a donut CENTRED ON THE PUDDLE's live position
//           (Ø 10.5 / 16.5 / 25 / 33, inner .6 / .75 / .76 / .83), filled with the safe hole clear, dashed until < 1 s
//           then solid, seconds outside; card OUT OF THE WAVE RING only on the red band; row "Voidscar waves · ring n/4".
//   Shade   a hit = Phantom Shade 884647 (10 s, re-hit +1 stack and resets): card VOIDSCAR HIT · PHANTOM SHADE ×n (4 s),
//           yellow row "Phantom Shade · names ×stacks" (shared with the near/far chains, mechanic 7).
//   Disorder 884661 (wrong colour at the resolve, stays after death): card WRONG COLOUR · DISORDER (4 s), row "Disorder · names".
//   Crystals a FINISHED near/far round's 4 crystals (same ids) stay and orbit + wave in the next Hruga's Shadow (12-22 18:05) →
//           released by .Chains.cs, then taken here as ordinary puddles (base colour, same visuals). Released ones never
//           raise the "waiting" row (they sit still ~50 s first; the map dots stay).
internal sealed partial class BarrenCourtyard
{
    private sealed class Pud { public bool Black, Moving, Present, Released; public float X0, Z0, X, Z, Bear, Turn; public int Dir; }
    private struct Spot { public float X, Z, R; public bool Black, Moving, Released; public int Count, Dir; }

    private readonly Dictionary<long, Pud> _puds = new();
    private readonly List<Spot> _spots = new();
    private readonly List<(float X, float Z, int K)> _waveDrawn = new();
    private readonly List<float> _orbitR = new();
    private readonly List<long> _blackIds = new(), _whiteIds = new(), _pudGone = new();
    private bool _pudSeen;
    private long _shadeMeStart, _shadeCardUntil, _disMeStart, _disCardUntil;
    private int _shadeMeLayer;

    private void ResetPuddles()
    {
        _puds.Clear(); _spots.Clear(); _pudSeen = false;
        _shadeMeStart = _shadeCardUntil = _disMeStart = _disCardUntil = 0; _shadeMeLayer = 0;
    }

    private void PuddleRules()
    {
        bool rend = RendRules();
        UpdatePuddles();
        if (_spots.Count == 0) return;
        bool moving = false, waiting = false;
        foreach (var s in _spots) { moving |= s.Moving; waiting |= !s.Moving && !s.Released; }
        DrawSpots();
        bool wave = WaveRules();
        if (_selfOk)
            foreach (var s in _spots)
                if (s.Moving && InCircle(_sx, _sz, s.X, s.Z, PuddleHazardR))
                {
                    Card("bc:pud:under", 6, L("rm.mech.bc.n.waves"), L("rm.mech.bc.wave.under"), L("rm.mech.bc.wave.underLine"), CRed, true);
                    break;
                }
        if (!moving && !wave && !rend && waiting)                // released near/far crystals alone: no "waiting" row
            Row("bc:pud:wait", L("rm.mech.bc.pud.waiting"), CYellow, 220, 0, 0,
                FS2("rm.mech.bc.pud.dirs", L(BlackDir < 0 ? "rm.mech.bc.ccw" : "rm.mech.bc.cw"), L(WhiteDir < 0 ? "rm.mech.bc.ccw" : "rm.mech.bc.cw")));
    }

    // ── Rend carriers ───────────────────────────────────────────────────────────────────────────────────────────────
    private bool RendRules()
    {
        _blackIds.Clear(); _whiteIds.Clear();
        long start = 0, end = 0;
        bool meBlack = false, meCarry = false;
        long meEnd = 0;
        foreach (var b in _f.Buffs)
        {
            if ((b.Id != BRendBlack && b.Id != BRendWhite) || !TryEnt(b.Target, out var p) || !p.IsPlayer) continue;
            long s = StartOf(b), e = s + (b.Dur > 0 ? b.Dur : RendMs);
            if (e <= _now) continue;
            bool black = b.Id == BRendBlack;
            (black ? _blackIds : _whiteIds).Add(b.Target);
            if (start == 0 || s < start) start = s;
            if (e > end) end = e;
            if (IsSelf(b.Target)) { meCarry = true; meBlack = black; meEnd = e; }
            if (!p.HasPos) continue;
            if (black) { Circle(p.X, p.Z, RendR, CInk, 0.75f); Circle(p.X, p.Z, RendR, CSilver, 0f, dashed: true); }
            else Circle(p.X, p.Z, RendR, CWhite, 0.35f, dashed: true);
            Label(p.X, p.Z, MapSec(black ? "BLACK" : "WHITE", e), black ? CSilver : CWhite, -RendR, -10f);
        }
        if (_blackIds.Count + _whiteIds.Count == 0) return false;
        Row("bc:pud", L("rm.mech.bc.pud.row"), CYellow, 220, start, end, RendDetail());
        if (!meCarry) return true;
        Card("bc:pud:me", 10, L("rm.mech.bc.n.puddles"), F1(meBlack ? "rm.mech.bc.pud.blackIn" : "rm.mech.bc.pud.whiteIn", Secs(meEnd)),
             L("rm.mech.bc.pud.line"), CYellow, false, calm: true);
        // Option A (approved): same-colour carriers get a thin line from you + their name, so you can join them.
        if (!_selfOk) return true;
        foreach (var u in meBlack ? _blackIds : _whiteIds)
        {
            if (IsSelf(u) || !TryEnt(u, out var o) || !o.HasPos) continue;
            Line(_sx, _sz, o.X, o.Z, meBlack ? CSilver : CWhite, 1.5f, dashed: false);
            Label(o.X, o.Z, MapName(u), meBlack ? CSilver : CWhite, 0f, 12f);
        }
        return true;
    }

    private string RendDetail()
    {
        long sig = 17 + _self;
        foreach (var u in _blackIds) sig = sig * 1_000_003L + u;
        sig = sig * 31 + 7;
        foreach (var u in _whiteIds) sig = sig * 1_000_003L + u;
        if (Cached("pud:detail", sig, out var t)) return t;
        return Store("pud:detail", sig, McText.F("rm.mech.bc.pud.detail", Names(_blackIds), Names(_whiteIds)));
    }

    private string Names(List<long> ids)
    {
        if (ids.Count == 0) return "-";
        var sb = new StringBuilder();
        foreach (var u in ids) if (IsSelf(u)) sb.Append(NameOf(u));
        foreach (var u in ids) { if (IsSelf(u)) continue; if (sb.Length > 0) sb.Append(", "); sb.Append(NameOf(u)); }
        return sb.ToString();
    }

    // ── Puddles ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private void UpdatePuddles()
    {
        foreach (var p in _puds.Values) p.Present = false;
        foreach (var e in _f.Ents)
        {
            if (e.IsPlayer || (e.Base != PudBlack && e.Base != PudWhite) || !e.HasPos || IsChainPuddle(e.Uuid)) continue;   // near/far (released = pass): .Chains.cs
            if (!_puds.TryGetValue(e.Uuid, out var p))
            {
                // Grace before claiming (no row / map / log yet): a near/far crystal gets its clone or 884608 inside it and
                // ChainClassify (run first) takes it. Voidscar puddles sit still ~22 s before they orbit, so this hides nothing.
                if (!_pudFirst.TryGetValue(e.Uuid, out long first) || _now - first < PuddleGraceMs) continue;
                _puds[e.Uuid] = p = new Pud { Black = e.Base == PudBlack, X0 = e.X, Z0 = e.Z, Bear = Bearing(e.X, e.Z),
                                              Released = IsReleasedCrystal(e.Uuid) };
                Log?.Invoke($"puddle {(p.Black ? "black" : "white")}{(p.Released ? " (near/far crystal)" : "")} at ({e.X:0.0},{e.Z:0.0}) r {Dist(e.X, e.Z, Cx, Cz):0.0}");
            }
            p.Present = true; p.X = e.X; p.Z = e.Z;
            if (!p.Moving && Dist(p.X0, p.Z0, e.X, e.Z) > PuddleMoveM) { p.Moving = true; Log?.Invoke($"puddle {(p.Black ? "black" : "white")} moving"); }
            float bear = Bearing(e.X, e.Z);
            if (p.Moving && p.Dir == 0)
            {
                p.Turn += Wrap(bear - p.Bear);
                if (MathF.Abs(p.Turn) > 2f) { p.Dir = p.Turn > 0 ? 1 : -1; Log?.Invoke($"puddle {(p.Black ? "black" : "white")} sense {(p.Dir > 0 ? "bearing rises (clockwise)" : "bearing falls (counter-clockwise)")}"); }
            }
            p.Bear = bear;
        }
        _pudGone.Clear();
        foreach (var kv in _puds) if (!kv.Value.Present) _pudGone.Add(kv.Key);
        foreach (var u in _pudGone) _puds.Remove(u);
        _pudSeen = _puds.Count > 0;
        // Merge per spot (same colour within PuddleMergeR).
        _spots.Clear();
        foreach (var p in _puds.Values)
        {
            int at = -1;
            for (int i = 0; i < _spots.Count; i++)
                if (_spots[i].Black == p.Black && Dist(_spots[i].X, _spots[i].Z, p.X, p.Z) < PuddleMergeR) { at = i; break; }
            if (at >= 0) { var s = _spots[at]; s.Count++; s.Moving |= p.Moving; s.Released &= p.Released; if (s.Dir == 0) s.Dir = p.Dir; _spots[at] = s; continue; }
            _spots.Add(new Spot { X = p.X, Z = p.Z, R = Dist(p.X, p.Z, Cx, Cz), Black = p.Black, Moving = p.Moving, Released = p.Released, Count = 1, Dir = p.Dir });
        }
    }

    private void DrawSpots()
    {
        _orbitR.Clear();
        foreach (var s in _spots)
        {
            bool dup = false;
            foreach (float r in _orbitR) if (MathF.Abs(r - s.R) < 1f) { dup = true; break; }
            if (!dup) { _orbitR.Add(s.R); Circle(Cx, Cz, s.R, CSilver, 0f, dashed: true, ghost: true); }
        }
        foreach (var s in _spots)
        {
            int ink = s.Black ? CSilver : CWhite;
            if (s.Moving) Circle(s.X, s.Z, PuddleHazardR, CMagenta, 0.22f);
            if (s.Black) { Circle(s.X, s.Z, PuddleR, CInk, 1f); Circle(s.X, s.Z, PuddleR, CSilver, 0f); }
            else Circle(s.X, s.Z, PuddleR, CWhite, 1f);
            int dir = s.Dir != 0 ? s.Dir : s.Black ? BlackDir : WhiteDir;
            float b = Bearing(s.X, s.Z);
            Arrow(s.R, b + dir * 8f, dir * OrbitArrowDeg, ink);
            if (!s.Moving && s.Count >= 2) Label(s.X, s.Z, SpotLabel(s.Black, s.Count), ink, PuddleR, 6f);
        }
    }

    private static readonly Dictionary<(bool, int), string> SpotTexts = new();
    private static string SpotLabel(bool black, int n)
    {
        if (SpotTexts.TryGetValue((black, n), out var s)) return s;
        return SpotTexts[(black, n)] = (black ? "BLACK X" : "WHITE X") + n;
    }

    // ── Wave rings (on the puddle dummies) ──────────────────────────────────────────────────────────────────────────
    private bool WaveRules()
    {
        _waveDrawn.Clear();
        long soonest = 0; int ring = 0; long outHit = 0;
        foreach (var b in _f.Buffs)
        {
            int k = Array.IndexOf(BWaves, b.Id);
            if (k < 0 || !TryEnt(b.Target, out var p) || p.IsPlayer || !p.HasPos) continue;
            long hit = StartOf(b) + WaveWarnMs;
            if (hit <= _now) continue;
            bool dup = false;
            foreach (var d in _waveDrawn) if (d.K == k && Dist(d.X, d.Z, p.X, p.Z) < PuddleMergeR) { dup = true; break; }
            if (dup) continue;
            _waveDrawn.Add((p.X, p.Z, k));
            float rOut = WaveOuterR[k], rIn = rOut * WaveInner[k];
            bool solid = hit - _now <= WaveSolidMs;
            Ring(p.X, p.Z, rOut, rIn, CRed, 0.28f, dashed: !solid);
            // Seconds just outside the ring, on the side facing the arena centre (where the party stands).
            float dx = Cx - p.X, dz = Cz - p.Z, len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.1f) { dx = 0f; dz = 1f; len = 1f; }
            Text(p.X + dx / len * (rOut + 1.5f), p.Z + dz / len * (rOut + 1.5f), MapDec("", hit), CRed, 2.6f);
            if (soonest == 0 || hit < soonest) { soonest = hit; ring = k + 1; }
            if (_selfOk)
            {
                float d = Dist(_sx, _sz, p.X, p.Z);
                if (d > rIn && d <= rOut && (outHit == 0 || hit < outHit)) outHit = hit;
            }
        }
        if (soonest == 0) return false;
        Row("bc:wave", F2("rm.mech.bc.wave.row", ring, BWaves.Length), CRed, 225, soonest - WaveWarnMs, soonest,
            L(ring >= BWaves.Length ? "rm.mech.bc.wave.last" : "rm.mech.bc.wave.hint"));
        if (outHit > 0)
            Card("bc:wave:out", 5, L("rm.mech.bc.n.waves"), L("rm.mech.bc.wave.out"), L("rm.mech.bc.wave.outLine"), CRed, true,
                 outHit - WaveWarnMs, outHit);
        return true;
    }

    // ── Phantom Shade ───────────────────────────────────────────────────────────────────────────────────────────────
    private readonly List<(long U, int Layer)> _shade = new();

    private void ShadeRules()
    {
        _shade.Clear();
        long end = 0, start = 0;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BShade || !TryEnt(b.Target, out var p) || !p.IsPlayer) continue;
            long s = StartOf(b), e = b.Dur > 0 ? s + b.Dur : 0;
            if (e != 0 && e <= _now) continue;
            _shade.Add((b.Target, Math.Max(1, b.Layer)));
            if (e > end) { end = e; start = s; }
            if (!IsSelf(b.Target)) continue;
            int layer = Math.Max(1, b.Layer);
            if (s > _shadeMeStart || layer > _shadeMeLayer) _shadeCardUntil = _now + ShadeCardMs;
            _shadeMeStart = s; _shadeMeLayer = layer;
            if (_now < _shadeCardUntil)
                Card("bc:shade:me", 9, L("rm.mech.bc.n.shade"), F1("rm.mech.bc.shade.card", layer),
                     F1("rm.mech.bc.shade.line", layer * ShadePct), CRed, false, s, e);
        }
        if (_shade.Count == 0) { _shadeMeLayer = 0; return; }
        long sig = 29 + _self;
        foreach (var (u, l) in _shade) sig = sig * 1_000_003L + u * 7 + l;
        string label = Cached("shade:label", sig, out var t) ? t : Store("shade:label", sig, ShadeLabel());
        Row("bc:shade", label, CYellow, 240, start, end, L("rm.mech.bc.shade.hint"));
    }

    private string ShadeLabel()
    {
        var sb = new StringBuilder();
        foreach (var (u, l) in _shade)
        {
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(McText.F("rm.mech.bc.shade.stack", NameOf(u), l));
        }
        return McText.F("rm.mech.bc.shade.row", sb.ToString());
    }

    // ── Disorder ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void DisorderRules()
    {
        _blackIds.Clear();                                       // reused as the holder list (Rend is done for this tick)
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BDisorder || !TryEnt(b.Target, out var p) || !p.IsPlayer) continue;
            _blackIds.Add(b.Target);
            if (!IsSelf(b.Target)) continue;
            long s = StartOf(b);
            if (s != _disMeStart) { _disMeStart = s; _disCardUntil = _now + DisorderCardMs; }
            if (_now < _disCardUntil)
                Card("bc:dis:me", 8, L("rm.mech.bc.n.disorder"), L("rm.mech.bc.dis.card"), L("rm.mech.bc.dis.line"), CRed, true);
        }
        if (_blackIds.Count == 0) return;
        long sig = 41 + _self;
        foreach (var u in _blackIds) sig = sig * 1_000_003L + u;
        string label = Cached("dis:label", sig, out var t) ? t : Store("dis:label", sig, McText.F("rm.mech.bc.dis.row", Names(_blackIds)));
        Row("bc:dis", label, CRed, 245, 0, 0, L("rm.mech.bc.dis.hint"));
    }
}
