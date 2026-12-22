using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 7 NEAR / FAR outputs (approved barren-chains-APPROVED.html + barren-chains-line-APPROVED.html; map labels =
// barren-nearfar-label.html option A, progressive order = barren-nearfar-progressive.html): map, cards, row.
internal sealed partial class BarrenCourtyard
{
    private static readonly string[] NfNumber = { "1", "2", "3", "4" };
    private const string NfGuess = "2?";
    private const float NfNumR = NfPudR * 1.25f;                // a numbered crystal: prototype r 8 → 10 (option A)
    private const float NfRingIn = 0.2f, NfRingW = 0.35f;       // the NEXT crystal's red ring: gap + band (world m)
    private const float NfDigitScale = 2.6f, NfGuessScale = 2.0f, NfTimerScale = 2.6f;   // prototype 12 px vs IN/OUT 10 px
    private static readonly string?[] NfSecS = new string?[1000];   // "9.5S" by tenths, built once per value

    private void ChainOut(long next)
    {
        long from = _nfHits == 0 ? _nfStart : _nfLastHit;
        int n = Math.Min(NfHits, _nfHits + 1);
        bool guess = !_nfOrderOk && _nfNext.Count > 1;
        // Next colour: the next puddle's, else (after a hit) the opposite of the last one — the puddles alternate W B W B.
        // A next puddle whose type the game has not assigned yet (-2) → no detail, just the count (never the spawn guess).
        int nextBlack = _nfNext.Count > 0 ? (!_nfNext[0].Typed ? -2 : _nfNext[0].Black ? 1 : 0)
                      : _nfHits > 0 ? (_nfLastBlack ? 0 : 1) : -1;
        string detail = nextBlack == -2 ? "" : nextBlack < 0 ? L("rm.mech.bc.nf.before")
                      : L(nextBlack == 1 ? "rm.mech.bc.nf.nextBlack" : "rm.mech.bc.nf.nextWhite");
        Row("bc:nf", F2("rm.mech.bc.nf.row", n, NfHits), CRed, 235, from, next, detail);

        // Chain line (ONLY from the read order, as far as it is known): centre (the clone, else the arena centre) → 1 → 2 →
        // 3 → 4, purple 3 px, segments into a puddle already hit dim; the inferred last segment (3 known → the one left)
        // dashed until its real link arrives.
        if (_nfKnown > 0)
        {
            int ci = FindBase(Clone);
            float px = ci >= 0 && _f.Ents[ci].HasPos ? _f.Ents[ci].X : Cx, pz = ci >= 0 && _f.Ents[ci].HasPos ? _f.Ents[ci].Z : Cz;
            for (int i = 0; i < _nfKnown; i++)
            {
                var p = _nfOrder[i];
                if (p == null) break;
                Line(px, pz, p.X, p.Z, CPurple, 3f, dashed: _nfInfer && i == NfHits - 1, strong: !p.Hit, dim: p.Hit);
                px = p.X; pz = p.Z;
            }
        }
        // Next hit area(s) (red, dashed — the game warns only 0.5 s before). Type not assigned yet: no area, no danger test,
        // no guide line (the shape IS the type) — the red ring + timer on the crystal below still say "next".
        bool inDanger = false;
        NfPud? cardP = null;                                      // the first next puddle with a known type drives the card
        foreach (var p in _nfNext)
        {
            if (!p.Typed) continue;
            cardP ??= p;
            if (p.Black) Ring(p.X, p.Z, NearR, 0f, CRed, 0.25f, dashed: true, clip: true);
            else Ring(p.X, p.Z, FarOuterR, FarHoleR, CRed, 0.25f, dashed: true, clip: true);
            if (_selfOk) inDanger |= p.Black ? InCircle(_sx, _sz, p.X, p.Z, NearR) : !InCircle(_sx, _sz, p.X, p.Z, FarHoleR);
            if (!p.Black && _selfOk && !InCircle(_sx, _sz, p.X, p.Z, FarHoleR)) Line(_sx, _sz, p.X, p.Z, CYellow, 2f, dashed: true);
        }
        // Crystals (option A): the fill keeps the TYPE (white = IN, black = OUT; untyped = the neutral dashed silver outline
        // with no IN / OUT — user: the spawn colour was wrong for two of four crystals in the 12-22 18:05 run). A crystal with
        // a known order number is drawn bigger with the digit INSIDE (dark on white, white on black, silver on untyped); the
        // NEXT one gets a red ring + its countdown "9.5S" ABOVE, IN / OUT stays BELOW. Unknown order → today's marker, no
        // digit. A crystal already hit dims, no text.
        foreach (var p in _nfPuds)
        {
            if (!p.Present) continue;
            int k = Array.IndexOf(_nfOrder, p);                   // only the known prefix is non-null
            bool isNext = !p.Hit && _nfNext.Contains(p);
            string? num = k >= 0 ? NfNumber[k] : isNext ? (guess ? NfGuess : NfNumber[n - 1]) : null;
            float r = num != null ? NfNumR : NfPudR, rTop = isNext ? r + NfRingIn + NfRingW : r;
            if (isNext) Ring(p.X, p.Z, rTop, r + NfRingIn, CRed, 1f, dashed: false);
            float fill = p.Hit ? 0.35f : 1f;
            if (!p.Typed) Circle(p.X, p.Z, r, CSilver, 0f, dashed: true, ghost: p.Hit);
            else if (p.Black) { Circle(p.X, p.Z, r, CInk, fill); Circle(p.X, p.Z, r, CSilver, 0f, ghost: p.Hit); }
            else Circle(p.X, p.Z, r, CWhite, fill, ghost: p.Hit);
            if (p.Hit) continue;
            if (num != null)
            {
                float sc = num.Length > 1 ? NfGuessScale : NfDigitScale;
                if (!p.Typed) Label(p.X, p.Z, num, CSilver, 0f, 0f, sc);   // on the bare map: keep the dark rim (Style 5)
                else Digit(p.X, p.Z, num, p.Black ? CWhite : CInk, sc);
            }
            if (p.Typed) Label(p.X, p.Z, p.Black ? "OUT" : "IN", p.Black ? CSilver : CWhite, -rTop, -8f);
            if (isNext) Label(p.X, p.Z, NfSec(next), CRed, rTop, 9f, NfTimerScale);
        }
        // Card timing as before the progressive order: from the REAL full chain (the old all-4-links read, +11.7 s) or a hit
        // — the earlier prefix shows on the map / row only.
        if (!inDanger || cardP == null || (!(_nfOrderOk && !_nfInfer) && _nfHits == 0)) return;
        long cardFrom = Math.Max(from, next - NfStepMs);
        if (cardP.Black)
            Card("bc:nf:near", 3, L("rm.mech.bc.n.nearFar"), L("rm.mech.bc.nf.near"), L("rm.mech.bc.nf.nearLine"), CRed, true, cardFrom, next);
        else
            Card("bc:nf:far", 3, L("rm.mech.bc.n.nearFar"), L("rm.mech.bc.nf.far"), L("rm.mech.bc.nf.farLine"), CRed, true, cardFrom, next);
    }

    // Centred text with NO dark rim (Faint Text → painter Style 6): the order digit inside a filled crystal.
    private void Digit(float x, float z, string label, int color, float scale) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = x, Z = z, Label = label, Color = color, Scale = scale, Faint = true });

    // Map countdown "9.5S": seconds left with one decimal + 'S' (rounded up to the tenth, like MapDec).
    private string NfSec(long end)
    {
        int d = end <= _now ? 0 : (int)Math.Min(999, (end - _now + 99) / 100);
        return NfSecS[d] ??= (d / 10) + "." + (d % 10) + "S";
    }
}
