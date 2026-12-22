using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 5 STACK / SHARE (approved barren-stack-APPROVED.html): boss casts 470108 → 884604 on one player (4.9 s) + warn r 5 (scale
// 10) → hit 470109 at the 5 s warn end; the party shares it inside the circle. Map: a GREEN r 5 circle follows the target
// (go in — unlike the red avoid circles) + "STACK n/5 · s" below it; a dashed yellow line from you to it while you are
// outside. Cards: outside "STACK WITH <name> · Share the damage" (green, gone once inside); target "STACK ON YOU · Go to
// your party". Row "Stack · <name> · n s" + "In circle: n/5" with a green value bar. The minimum count is unknown (no
// damage data) → count only, no pass / fail.
internal sealed partial class BarrenCourtyard
{
    private readonly Dictionary<(int, int), string> _stackPrefix = new();
    private long _stLogged;

    private void StackRules()
    {
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BStack || !TryEnt(b.Target, out var t) || !t.IsPlayer) continue;
            long s = StartOf(b), hit = s + StackMs;
            if (hit <= _now) continue;
            int alive = 0, inside = 0;
            foreach (var e in _f.Ents)
            {
                if (!e.IsPlayer || e.Dead) continue;
                alive++;
                if (t.HasPos && e.HasPos && InCircle(e.X, e.Z, t.X, t.Z, StackR)) inside++;
            }
            int total = Math.Max(1, Math.Min(PartySize, alive));
            if (_stLogged != s) { _stLogged = s; Log?.Invoke($"stack on {NameOf(b.Target)} ({(hit - _now) / 1000f:0.0}s)"); }
            var r = Row("bc:stack", FS("rm.mech.bc.stack.row", NameOf(b.Target)), CGreen, 212, s, hit,
                        F2("rm.mech.bc.stack.detail", inside, total));
            r.Bar = MathF.Min(1f, inside / (float)total); r.BarColor = CGreen;
            if (!t.HasPos) return;
            Circle(t.X, t.Z, StackR, CGreen, 0.18f);
            Label(t.X, t.Z, MapDec(StackPrefix(inside, total), hit), CGreen, -StackR, -10f);
            string cap = L("rm.mech.bc.n.stack");
            if (IsSelf(b.Target))
                Card("bc:stack:me", 4, cap, L("rm.mech.bc.stack.me"), L("rm.mech.bc.stack.meLine"), CGreen, false, s, hit, calm: true);
            else if (_selfOk && !InCircle(_sx, _sz, t.X, t.Z, StackR))
            {
                Line(_sx, _sz, t.X, t.Z, CYellow, 2f, dashed: true);
                Card("bc:stack:go", 4, cap, FS("rm.mech.bc.stack.with", UpperName(b.Target)), L("rm.mech.bc.stack.withLine"),
                     CGreen, false, s, hit, calm: true);
            }
            return;                                              // one stack at a time (seen once)
        }
    }

    // "STACK 3/5 ·" — the seconds are appended by MapDec (cached per tenth).
    private string StackPrefix(int n, int total)
    {
        if (_stackPrefix.TryGetValue((n, total), out var s)) return s;
        return _stackPrefix[(n, total)] = "STACK " + n + "/" + total + " ·";
    }
}
