using System;

namespace Stellar.RaidManager;

// 5 MOON CRASH 10360011 (approved twilight-p3-crash.html, spec § 5). After the last fan the two moons run along the edge, the
// dark one catches the light one and everything within 50 m of that spot dies.
//   HIT     moon spawn + 42.8 s, replaced by the boss cast + 6.9 s once that is seen.
//   CENTRE  the light moon's START bearing + 74° clockwise on r 34.7; mirrored as soon as a moon is seen running the other way.
//   STAGES  from hit − 12 s: yellow row, safe side dashed ("not yet": the green patch still counts) · from hit − 5.8 s, right
//           after the last fan / ring: arena red, safe side solid, card + line for everyone who is not in it.
// Only for exactly one light and one dark moon (Challenge has two light moons, never recorded): otherwise nothing is shown.
// The same without a usable time: moons that were already there at the first tick (a replay seek) wait for the cast.
internal sealed partial class PolarNight
{
    private long  _crashCast;                               // the boss cast's tick, 0 = none seen
    private long  _crashHit;                                // this tick's hit time, 0 = nothing to show
    private bool  _crashRed;                                // the run stage: the moons' own cards and green patch are over
    private float _crashX, _crashZ;

    private void ResetCrash() { _crashCast = _crashHit = 0; _crashRed = false; }

    // After the moons are updated, before their row / cards / map: the safe side lies under them.
    private void CrashRules()
    {
        long was = _crashHit;
        _crashHit = 0; _crashRed = false;
        foreach (var c in _f.Casts)
            if (c.Skill == CCrash && c.Tick > _crashCast) { _crashCast = c.Tick; Log?.Invoke("moon crash: cast"); }
        if (Moons.Count != 2 || Moons[0].Light == Moons[1].Light || !Moons[0].HasPos || !Moons[1].HasPos) return;
        Moon light = Moons[0].Light ? Moons[0] : Moons[1], dark = Moons[0].Light ? Moons[1] : Moons[0];
        long hit = CrashTime(light, dark);
        if (hit == 0 || _now < hit - CrashSoonMs || _now >= hit + CrashHoldMs) return;
        _crashHit = hit; _crashRed = _now >= hit - CrashRunMs;

        int dir = light.Dir != 0 ? light.Dir : dark.Dir != 0 ? dark.Dir : 1;
        float at = Bearing(0f, 0f, light.SX, light.SZ) + dir * CrashDeg, rad = at * MathF.PI / 180f;
        _crashX = CrashR * MathF.Sin(rad); _crashZ = CrashR * MathF.Cos(rad);
        if (was == 0) Log?.Invoke($"moon crash in {(hit - _now) / 1000f:0.0}s at ({_crashX:0.0},{_crashZ:0.0})");

        bool safe = _meUp && Dist2(_sx, _sz, _crashX, _crashZ) >= CrashBlastR * CrashBlastR;
        Row("pn:crash", L("rm.mech.pn.n.crash"), !_crashRed ? CYellow : safe ? CSoak : CRed, 398, hit - CrashSoonMs, hit,
            L(!_crashRed ? "rm.mech.pn.crash.next" : safe ? "rm.mech.pn.crash.safe" : "rm.mech.pn.crash.run"));
        if (_crashRed) Circle(0f, 0f, ArenaR, CRed, 0.20f, -1f);
        Shapes.Add(new MsShape { Kind = MsShapeKind.Ring, X = _crashX, Z = _crashZ, RIn = CrashBlastR, R = 2f * CrashBlastR, Color = CSoak,
                                 Fill = _crashRed ? 0.34f : 0.13f, W = _crashRed ? 2.5f : 2f, Dashed = !_crashRed, Clip = true });
        if (!light.Orbit && !dark.Orbit)                    // where they are going to run
        {
            Path(light, dir * CrashDeg, CYellow);
            if (_crashRed && dir > 0) Path(dark, Wrap(Bearing(0f, 0f, light.SX, light.SZ) - Bearing(0f, 0f, dark.SX, dark.SZ)), CPurple);
        }
        if (_crashRed && _meUp && !safe)
            Card("pn:crash", PCrash, L("rm.mech.pn.crash.card"), L("rm.mech.pn.crash.line"), hit - CrashRunMs, hit, _now >= hit);
    }

    // Without the cast the spawn time decides; moons that still stand still when they must be running = that estimate is wrong.
    private long CrashTime(Moon light, Moon dark)
    {
        if (_crashCast > light.Spawn) return _crashCast + CrashCastMs;
        if (light.Spawn == 0) return 0;
        long hit = light.Spawn + CrashSpawnMs;
        return _now > hit - CrashLateMs && !light.Orbit && !dark.Orbit ? 0 : hit;
    }

    private void Path(Moon m, float sweep, int color) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Arc, R = CrashR, Yaw = Bearing(0f, 0f, m.SX, m.SZ), Half = sweep, Color = color, W = 2.5f, Dashed = true });

    // Over the moons: the spot, the seconds beside it (towards the middle), the way out.
    private void CrashMarks()
    {
        if (_crashHit == 0) return;
        Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = _crashX, Z = _crashZ, R = CrashMarkR, Color = CRed, Fill = 1f, W = -1f });
        Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = _crashX, Z = _crashZ, R = CrashMarkR, Color = CWhite, W = 1.5f });
        const float k = (CrashR - 6f) / CrashR;
        Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = _crashX * k, Z = _crashZ * k, Label = MapSec(_crashHit), Color = CWhite, Scale = 2.2f });
        if (!_crashRed || !_meUp || Dist2(_sx, _sz, _crashX, _crashZ) >= CrashBlastR * CrashBlastR) return;
        CrashWayOut(out float x, out float z);
        Guide(x, z);
    }

    // The nearest point 1 m past the blast edge and inside the wall: straight away from the centre, or, when the wall is in
    // the way there, the nearer of the two corners where the edge meets the wall.
    private void CrashWayOut(out float x, out float z)
    {
        const float r = CrashBlastR + RunMarginM, wall = ArenaR - RunWallM;
        float dx = _sx - _crashX, dz = _sz - _crashZ, d = MathF.Sqrt(dx * dx + dz * dz);
        if (d < 0.01f) { dx = -_crashX; dz = -_crashZ; d = CrashR; }
        x = _crashX + dx / d * r; z = _crashZ + dz / d * r;
        if (Dist2(x, z, 0f, 0f) <= wall * wall) return;
        float ux = -_crashX / CrashR, uz = -_crashZ / CrashR;           // centre → arena middle
        float along = (r * r - wall * wall + CrashR * CrashR) / (2f * CrashR), side = MathF.Sqrt(MathF.Max(0f, r * r - along * along));
        if (dx * -uz + dz * ux < 0f) side = -side;                      // the corner on the player's side
        x = _crashX + ux * along - uz * side; z = _crashZ + uz * along + ux * side;
    }
}
