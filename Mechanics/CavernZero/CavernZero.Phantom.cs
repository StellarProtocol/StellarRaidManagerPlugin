using System;

namespace Stellar.RaidManager;

// 2 PHANTOM RING. The boss pulls everyone in; 8 phantoms 33952 on r 12.5 walk in at 0.45 m/s with a deadly line between
// neighbours, and the r 15 circle of warn 339510801 explodes after 11.9 s. Neutral on purpose: the map shows the circle, the
// phantoms, the lines and the embers; no text tells anyone to dash or to take an ember (user).
// The raid's Phantom Ring (Rules.Twilight.Phantom.cs) has 3 overlapping waves of another phantom, keeps its state in the
// tracker and calls BREACH; only its neighbour rule (45° slots, a wider gap = one is gone) is the same here.
//   No warn seen (joined in the middle, phantoms walking): circle and row without a countdown until the phantoms are gone.
internal sealed partial class CavernZero
{
    private long  _ringStart, _ringEnd;                     // 0 = none
    private float _ringX, _ringZ;
    private bool  _ringSeen;                                // these phantoms belong to a warn we saw
    private readonly float[] _phX = new float[16], _phZ = new float[16], _phA = new float[16];

    private void ResetPhantom() { _ringStart = _ringEnd = 0; _ringSeen = false; }

    private void StartRing(in MsWarn w)
    {
        _ringStart = w.Tick; _ringEnd = w.Tick + RingMs; _ringSeen = true;
        _ringX = w.HasPos ? w.X : 0f; _ringZ = w.HasPos ? w.Z : 0f;   // the boss, in the middle of the room
        Log?.Invoke("phantom ring");
    }

    private void PhantomRules()
    {
        int n = Phantoms();
        bool timed = _now < _ringEnd, on = timed || (n > 0 && !_ringSeen);
        if (n == 0 && !timed) _ringSeen = false;
        if (on)
        {
            if (!timed) _ringX = _ringZ = 0f;
            Circle(_ringX, _ringZ, RingR, CRed, 0.34f, 2f);
            Row("cz:ring", L("rm.mech.n.phantomRing"), CRed, 402, timed ? _ringStart : 0, timed ? _ringEnd : 0, L("rm.mech.cz.ring.detail"));
            if (_me && Dist(_sx, _sz, _ringX, _ringZ) < RingR)
                Offer("cz:ring", timed ? _ringStart : 1, L("rm.mech.cz.ring.card"), L("rm.mech.cz.ring.line"), timed ? _ringStart : 0, timed ? _ringEnd : 0);
        }
        for (int i = 0; i < n && n > 1; i++)
        {
            int j = (i + 1) % n;
            if (n == 2 && i == 1) break;                    // one pair = one line
            if (MathF.Abs(Wrap(_phA[j] - _phA[i])) <= LinkMaxDeg) Line(_phX[i], _phZ[i], _phX[j], _phZ[j], CYellow);
        }
        for (int i = 0; i < n; i++) Dot(_phX[i], _phZ[i]);
        if (on || n > 0) Embers();
    }

    // Living phantoms sorted by their bearing from the middle (they walk straight in, so the order is stable).
    private int Phantoms()
    {
        int n = 0;
        for (int i = 0; i < _f.Ents.Count && n < _phA.Length; i++)
        {
            var e = _f.Ents[i];
            if (e.Base != Phantom || e.IsPlayer || e.Dead || !e.HasPos) continue;
            float a = MathF.Atan2(e.X, e.Z) * 180f / MathF.PI;
            int k = n++;
            for (; k > 0 && _phA[k - 1] > a; k--) { _phA[k] = _phA[k - 1]; _phX[k] = _phX[k - 1]; _phZ[k] = _phZ[k - 1]; }
            _phA[k] = a; _phX[k] = e.X; _phZ[k] = e.Z;
        }
        return n;
    }

    // Yellow diamonds; returns whether one is up (its place can be unknown).
    private bool Embers()
    {
        bool any = false;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var e = _f.Ents[i];
            if (e.Base != Ember || e.IsPlayer) continue;
            any = true;
            if (e.HasPos) Shapes.Add(new MsShape { Kind = MsShapeKind.Diamond, X = e.X, Z = e.Z, Color = CYellow });
        }
        return any;
    }
}
