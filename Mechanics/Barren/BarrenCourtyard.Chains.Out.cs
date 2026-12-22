using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 7 NEAR / FAR outputs (approved barren-chains-APPROVED.html + barren-chains-line-APPROVED.html): map, cards, row.
internal sealed partial class BarrenCourtyard
{
    private static readonly string[] NfPrefix = { "1 ·", "2 ·", "3 ·", "4 ·" };
    private const string NfPrefixGuess = "2? ·";
    private static readonly string[] NfNumber = { "1", "2", "3", "4" };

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
        // Next hit area(s) + "n · s" (red, dashed — the game warns only 0.5 s before).
        // Type not assigned yet: only the "n · s" order label — no area, no danger test, no guide line (the shape IS the type).
        bool inDanger = false;
        NfPud? cardP = null;                                      // the first next puddle with a known type drives the card
        foreach (var p in _nfNext)
        {
            if (!p.Typed) { Label(p.X, p.Z, MapDec(guess ? NfPrefixGuess : NfPrefix[n - 1], next), CRed, NfPudR, 6f); continue; }
            cardP ??= p;
            if (p.Black) Ring(p.X, p.Z, NearR, 0f, CRed, 0.25f, dashed: true, clip: true);
            else Ring(p.X, p.Z, FarOuterR, FarHoleR, CRed, 0.25f, dashed: true, clip: true);
            Label(p.X, p.Z, MapDec(guess ? NfPrefixGuess : NfPrefix[n - 1], next), CRed, NfPudR, 6f);
            if (_selfOk) inDanger |= p.Black ? InCircle(_sx, _sz, p.X, p.Z, NearR) : !InCircle(_sx, _sz, p.X, p.Z, FarHoleR);
            if (!p.Black && _selfOk && !InCircle(_sx, _sz, p.X, p.Z, FarHoleR)) Line(_sx, _sz, p.X, p.Z, CYellow, 2f, dashed: true);
        }
        // Puddles: colour + IN / OUT below; a puddle already hit dims; with the read order, its number above (not on the next
        // one — its "n · s" label says it). Type not assigned yet → a neutral dashed silver outline, no IN / OUT (user: the
        // spawn colour was wrong for two of four crystals in the 12-22 18:05 run).
        foreach (var p in _nfPuds)
        {
            if (!p.Present) continue;
            float fill = p.Hit ? 0.35f : 1f;
            if (!p.Typed) Circle(p.X, p.Z, NfPudR, CSilver, 0f, dashed: true, ghost: p.Hit);
            else if (p.Black) { Circle(p.X, p.Z, NfPudR, CInk, fill); Circle(p.X, p.Z, NfPudR, CSilver, 0f, ghost: p.Hit); }
            else Circle(p.X, p.Z, NfPudR, CWhite, p.Hit ? 0.35f : 1f, ghost: p.Hit);
            if (p.Hit) continue;
            if (p.Typed) Label(p.X, p.Z, p.Black ? "OUT" : "IN", p.Black ? CSilver : CWhite, -NfPudR, -8f);
            if (_nfKnown > 0 && !_nfNext.Contains(p))
            {
                int k = Array.IndexOf(_nfOrder, p);
                if (k >= 0) Label(p.X, p.Z, NfNumber[k], CYellow, NfPudR, 6f, 2.8f);
            }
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
}
