using System;

namespace Stellar.RaidManager;

// 4 HRUGA'S SHADOW map (approved barren-hruga-shadow-APPROVED.html): the 4 Engram pools as yellow rings (~2 m, size not in
// any table) → green + a small filled green disc once filled (the map font has no ✓); the energy balls blue (r 1.2) with a
// blue line ball → the player it follows (+ their Latin name; not for you); a dashed yellow line from YOUR ball to the
// nearest empty pool; Omens as orange dots with a short dashed line toward the boss, the one closest to the boss labelled.
internal sealed partial class BarrenCourtyard
{
    private void ShadowMap()
    {
        // Pools.
        foreach (var p in _f.Ents)
        {
            if (p.IsPlayer || p.Base != Pool || !p.HasPos) continue;
            if (IsFilled(p.Uuid))
            {
                Circle(p.X, p.Z, HsPoolR, CGreen, 0.18f);
                Circle(p.X, p.Z, HsPoolR * 0.3f, CGreen, 1f);
            }
            else Circle(p.X, p.Z, HsPoolR, CYellow, 0.10f);
        }
        // Balls + who they follow (884641 fired by the ball).
        foreach (var o in _f.Ents)
        {
            if (o.IsPlayer || !IsOrb(o.Base) || !o.HasPos) continue;
            Circle(o.X, o.Z, HsOrbR, CBlue, 1f);
            if (!FollowedBy(o.Uuid, out long target) || !TryEnt(target, out var t) || !t.HasPos) continue;
            Line(o.X, o.Z, t.X, t.Z, CBlue, 2f, dashed: false, strong: true);
            if (IsSelf(target))
            {
                if (NearestEmptyPool(o.X, o.Z, out float px, out float pz)) Line(o.X, o.Z, px, pz, CYellow, 2f, dashed: true);
            }
            else Label(t.X, t.Z, MapName(target), CBlue, 0f, 12f);
        }
        // Omens walking to the boss.
        int bi = FindBase(Boss);
        if (bi < 0) bi = FindBase(BossA);
        float bx = bi >= 0 ? _f.Ents[bi].X : Cx, bz = bi >= 0 ? _f.Ents[bi].Z : Cz;
        int near = -1; float nd = float.MaxValue;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var e = _f.Ents[i];
            if (e.IsPlayer || e.Base != Omen || e.Dead || !e.HasPos) continue;
            Circle(e.X, e.Z, HsOmenR, COrange, 1f);
            float d = Dist(e.X, e.Z, bx, bz);
            if (d > 0.1f)
            {
                float k = MathF.Min(HsOmenLineM, d) / d;
                Line(e.X, e.Z, e.X + (bx - e.X) * k, e.Z + (bz - e.Z) * k, COrange, 2f, dashed: true);
            }
            if (d < nd) { nd = d; near = i; }
        }
        if (near >= 0) Label(_f.Ents[near].X, _f.Ents[near].Z, "OMEN", COrange, HsOmenR, 6f);
    }

    private bool IsFilled(long pool)
    {
        foreach (long u in _hsFilled) if (IsSame(u, pool)) return true;
        return false;
    }

    // The player an energy ball follows: the newest 884641 it fired.
    private bool FollowedBy(long orb, out long target)
    {
        target = 0; long best = long.MinValue;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BOrbFollow || !IsSame(b.Fire, orb)) continue;
            long s = StartOf(b);
            if (s > best) { best = s; target = b.Target; }
        }
        return target != 0;
    }

    private bool NearestEmptyPool(float x, float z, out float px, out float pz)
    {
        px = pz = 0f;
        float bd = float.MaxValue;
        foreach (var p in _f.Ents)
        {
            if (p.IsPlayer || p.Base != Pool || !p.HasPos || IsFilled(p.Uuid)) continue;
            float d = Dist(x, z, p.X, p.Z);
            if (d < bd) { bd = d; px = p.X; pz = p.Z; }
        }
        return bd < float.MaxValue;
    }
}
