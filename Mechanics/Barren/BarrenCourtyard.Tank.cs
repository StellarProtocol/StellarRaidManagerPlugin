using System;

namespace Stellar.RaidManager;

// 2 TANK BUSTER (approved barren-tankbuster-APPROVED.html): boss casts 470106 → 884603 on the tank (dur 4.9 s) + warn r 3
// (scale 6) → hit 470107 5.1 s after the buff (~50 % of the tank's HP; non-tanks inside DIE, user). A red r 3 circle
// follows the tank + "TANK n.n"; cards TANK BUSTER ON YOU (the tank) / MOVE AWAY FROM THE TANK (others inside); row
// "Tank buster · <name>" until the hit. No follow-up buff.
internal sealed partial class BarrenCourtyard
{
    private long _tbLogged;

    private void TankRules()
    {
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BTank || !TryEnt(b.Target, out var t) || !t.IsPlayer) continue;
            long s = StartOf(b), hit = s + TankMs;
            if (hit <= _now) continue;
            if (_tbLogged != s) { _tbLogged = s; Log?.Invoke($"tank buster on {NameOf(b.Target)} ({(hit - _now) / 1000f:0.0}s)"); }
            Row("bc:tb", FS("rm.mech.bc.tank.row", NameOf(b.Target)), CRed, 210, s, hit, L("rm.mech.bc.tank.hint"));
            if (!t.HasPos) continue;
            Circle(t.X, t.Z, TankR, CRed, 0.30f);
            Label(t.X, t.Z, MapDec("TANK", hit), CRed, TankR, 8f, 2.4f);
            string cap = L("rm.mech.bc.n.tank");
            if (IsSelf(b.Target))
                Card("bc:tb:me", 3, cap, L("rm.mech.bc.tank.me"), L("rm.mech.bc.tank.meLine"), CRed, true, s, hit);
            else if (_selfOk && InCircle(_sx, _sz, t.X, t.Z, TankR))
                Card("bc:tb:away", 4, cap, L("rm.mech.bc.tank.away"), L("rm.mech.bc.tank.awayLine"), CRed, true, s, hit);
        }
    }
}
