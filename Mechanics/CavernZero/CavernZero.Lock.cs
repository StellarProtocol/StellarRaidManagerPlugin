using System;

namespace Stellar.RaidManager;

// 4 LIGHT LOCK. Buff 829430 (10 s, no skills) on a player; ~3 s later 5 lightshapers 33954 walk to that player at 1.4 m/s. One
// that arrives gives everybody Light Scar 829432 (50 s), and a second Scar kills. The lightshapers outlive the lock (seen: 8 s
// longer), so the row and the map stay while any of them walks; the card and the "!" are about the lock itself.
internal sealed partial class CavernZero
{
    private long _lockWho;                                  // whom the lightshapers walk to: the last locked player, 0 = not seen

    private void ResetLock() => _lockWho = 0;

    private void LockRules()
    {
        MsBuff cur = default, scar = default;
        for (int i = 0; i < _f.Buffs.Count; i++)
        {
            var b = _f.Buffs[i];
            if (b.Id == BScar && IsSelf(b.Target) && b.Layer >= scar.Layer) scar = b;
            if (b.Id != BLock || !TryEnt(b.Target, out var p) || !p.IsPlayer || p.Dead) continue;
            if (cur.Target == 0 || (!IsSelf(cur.Target) && (IsSelf(b.Target) || b.Start > cur.Start))) cur = b;
        }
        if (cur.Target != 0)
        {
            if (cur.Target != _lockWho) Log?.Invoke("light lock on " + NameOf(cur.Target));
            _lockWho = cur.Target;
        }
        int left = Shapers();
        if (cur.Target == 0 && left == 0) _lockWho = 0;
        else LockRow(cur, left);

        if (_me && scar.Target != 0)
        {
            bool timed = scar.Start != 0 && scar.Dur > 0;
            Row("cz:scar", F2("rm.mech.cz.scar.row", Math.Clamp(scar.Layer, 1, ScarMax), ScarMax), CRed, 405, timed ? scar.Start : 0,
                timed ? scar.Start + scar.Dur : 0, L("rm.mech.cz.scar.detail"));
        }
    }

    private void LockRow(in MsBuff cur, int left)
    {
        bool ember = Embers(), timed = cur.Target != 0 && cur.Start != 0 && cur.Dur > 0;
        long start = timed ? cur.Start : 0, end = timed ? cur.Start + cur.Dur : 0;
        Row("cz:lock", _lockWho != 0 ? FS("rm.mech.cz.lock.row", NameOf(_lockWho)) : L("rm.mech.cz.n.lock"), CYellow, 404, start, end,
            left == 0 ? "" : F1(ember ? "rm.mech.cz.lock.leftEmber" : "rm.mech.cz.lock.left", left));   // none have come yet: no "0"
        if (cur.Target == 0) return;
        if (IsSelf(cur.Target))
        {
            if (_me) Offer("cz:lock", timed ? start : 1, L("rm.mech.cz.lock.card"), L("rm.mech.cz.lock.line"), start, end);
        }
        else if (TryEnt(cur.Target, out var p) && p.HasPos) { var (x, z) = OnMap(p.X, p.Z); Disc(x, z, CYellow, "!"); }
    }

    // Dots + dashed lines to the player they walk to; returns how many are up.
    private int Shapers()
    {
        bool to = _lockWho != 0 && TryEnt(_lockWho, out _);
        MsEnt who = default;
        if (to) { TryEnt(_lockWho, out who); to = who.HasPos && !who.Dead; }
        int n = 0;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var e = _f.Ents[i];
            if (e.Base != Shaper || e.IsPlayer || e.Dead) continue;
            n++;
            if (!e.HasPos) continue;
            if (to) { var (x, z) = OnMap(who.X, who.Z); Line(e.X, e.Z, x, z, CYellow, dashed: true); }
            Dot(e.X, e.Z);
        }
        return n;
    }
}
