using System;

namespace Stellar.RaidManager;

// 3 LIGHT REFRACTION (cast 3395110, bar 30 s). Order buffs give the living players the numbers 1–5; the boss beam has to go
// 1 → 2 → … → last → boss. No progress is shown: the recording does not say whom the beam has reached.
//   START  the newest number-2-to-5 buff (its own create time, so joining in the middle works), else the cast.
//   END    cast 3395112, numbers 2–5 gone, 30 s, boss death or wipe. NEVER number 1 alone: 829410 stays on its player until
//          the boss dies. For the same reason 829410 alone never starts anything, and one from an earlier round is ignored.
//   FEWER  a dead or absent player's number is left out: the chain runs over the numbers that are left (the texts too).
internal sealed partial class CavernZero
{
    private long _rfStart, _rfOver, _rfOthersAt;            // start (0 = not running) · last end · numbers 2–5 last seen
    private readonly long[]  _rfWho = new long[5];          // this tick's living holder per number, 0 = none
    private readonly float[] _rfX = new float[5], _rfZ = new float[5];

    private void ResetRefraction() { _rfStart = _rfOver = _rfOthersAt = 0; }

    private void RefractionRules()
    {
        long born = 0; bool others = false;
        for (int i = 0; i < _f.Buffs.Count; i++)
        {
            var b = _f.Buffs[i];
            if (b.Id == BFirst || Number(b.Id) < 0) continue;
            others = true;
            if (b.Start > born) born = b.Start;
        }
        long over = Math.Max(_rfOver, _clearAt);
        if (born > over && _now - born < RfMs && (_rfStart == 0 || born < _rfStart - 1000 || born > _rfStart + 5000)) Begin(born);
        for (int i = 0; i < _f.Casts.Count; i++)
        {
            var c = _f.Casts[i];
            if (c.Tick <= over) continue;
            if (c.Skill == CRefract && _rfStart == 0 && _now - c.Tick < RfMs) Begin(c.Tick);
            else if (c.Skill == CRefractEnd && _rfStart != 0 && c.Tick > _rfStart) { End(c.Tick, "cast"); return; }
        }
        if (_rfStart == 0) return;
        if (others) _rfOthersAt = _now;
        else if (_rfOthersAt != 0 && _now - _rfOthersAt >= RfGoneMs) { End(_now, "numbers gone"); return; }
        if (_now >= _rfStart + RfMs) { End(_now, "time"); return; }

        int first = -1, last = -1, me = -1, prev = -1, next = -1;
        Holders();
        for (int n = 0; n < 5; n++)
        {
            if (_rfWho[n] == 0) continue;
            if (first < 0) first = n;
            if (me >= 0 && next < 0) next = n;
            if (IsSelf(_rfWho[n])) { me = n; prev = last; }
            last = n;
        }
        Row("cz:refract", L("rm.mech.cz.n.refract"), CYellow, 403, _rfStart, _rfStart + RfMs,
            last > first ? F2("rm.mech.cz.refract.detail", first + 1, last + 1) : "");
        if (first < 0) return;

        // The path: solid from the boss to the first, dashed along the numbers and back to the boss.
        Line(_bx, _bz, _rfX[first], _rfZ[first], CYellow);
        for (int n = first, p = first; n <= last; n++)
        {
            if (_rfWho[n] == 0) continue;
            if (n != p) Line(_rfX[p], _rfZ[p], _rfX[n], _rfZ[n], CYellow, dashed: true);
            p = n;
        }
        Line(_rfX[last], _rfZ[last], _bx, _bz, CYellow, dashed: true);
        for (int n = first; n <= last; n++) if (_rfWho[n] != 0) Disc(_rfX[n], _rfZ[n], n == me ? CWhite : CMate, Digits[n]);

        if (me < 0 || !_me) return;
        string line = first == last ? L("rm.mech.cz.refract.only")
                    : me == first ? F1("rm.mech.cz.refract.first", next + 1)
                    : me == last ? L("rm.mech.cz.refract.last")
                    : F2("rm.mech.cz.refract.mid", prev + 1, next + 1);
        Offer("cz:refract", _rfStart, F1("rm.mech.cz.refract.card", me + 1), line, _rfStart, _rfStart + RfMs, info: true);
    }

    private void Begin(long start)
    {
        if (_rfStart == 0) Log?.Invoke("light refraction");
        _rfStart = start; _rfOthersAt = 0;
    }

    private void End(long at, string why)
    {
        Log?.Invoke($"light refraction over ({why})");
        _rfStart = _rfOthersAt = 0; _rfOver = Math.Max(at, _now);   // buffs still listed are older than this
    }

    // Per number the living player with the newest buff of THIS round (Start 0 = its time is not known yet).
    private void Holders()
    {
        Span<long> born = stackalloc long[5];
        Array.Clear(_rfWho);
        for (int i = 0; i < _f.Buffs.Count; i++)
        {
            var b = _f.Buffs[i];
            int n = Number(b.Id);
            if (n < 0 || (b.Start != 0 && b.Start < _rfStart - RfOldMs) || (_rfWho[n] != 0 && b.Start <= born[n])) continue;
            if (!TryEnt(b.Target, out var e) || !e.IsPlayer || e.Dead || !e.HasPos) continue;
            _rfWho[n] = b.Target; born[n] = b.Start; (_rfX[n], _rfZ[n]) = OnMap(e.X, e.Z);
        }
    }

    private static int Number(int buff)
    {
        for (int n = 0; n < OrderBuffs.Length; n++) if (OrderBuffs[n] == buff) return n;
        return -1;
    }
}
