using System;

namespace Stellar.RaidManager;

// 4 HRUGA'S SHADOW map (approved barren-hruga-shadow-APPROVED.html, ball look per prototype A): colours follow the game —
// the 4 Engram pools as light-blue (cyan) rings (~2 m, size not in any table) → a faint dashed grey ring once filled (done, so
// it recedes; not green, which is the ball colour); the energy balls as a filled GREEN disc (r 1.5, green in game) with a
// white rim and a solid green line ball → the player it follows (no name label: the line already points at them); a dashed
// yellow line from YOUR ball to the nearest empty pool; Omens as orange dots with a short dashed line toward the boss, the
// one closest to the boss labelled.
internal sealed partial class BarrenCourtyard
{
    private void ShadowMap()
    {
        // Pools.
        foreach (var p in _f.Ents)
        {
            if (p.IsPlayer || p.Base != Pool || !p.HasPos) continue;
            // Filled = done, so it recedes to a faint dashed grey ring (green would read as a ball).
            if (IsFilled(p.Uuid)) Circle(p.X, p.Z, HsPoolR, CSilver, 0.15f, dashed: true);
            else Circle(p.X, p.Z, HsPoolR, CCyan, 0.10f);   // light blue, like the pools on the floor
        }
        // Balls + who they follow (884641 fired by the ball).
        foreach (var o in _f.Ents)
        {
            if (o.IsPlayer || !IsOrb(o.Base) || !o.HasPos) continue;
            // Filled green disc (the balls are green in game) + white rim so it stands out from the cyan pools and the floor.
            Circle(o.X, o.Z, HsOrbR, CGreen, 1f);
            Circle(o.X, o.Z, HsOrbR, CWhite, 0f);
            if (!FollowedBy(o.Uuid, out long target) || !TryEnt(target, out var t) || !t.HasPos) continue;
            Line(o.X, o.Z, t.X, t.Z, CGreen, 2f, dashed: false, strong: true);
            if (IsSelf(target) && NearestEmptyPool(o.X, o.Z, out float px, out float pz))
                Line(o.X, o.Z, px, pz, CYellow, 2f, dashed: true);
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
