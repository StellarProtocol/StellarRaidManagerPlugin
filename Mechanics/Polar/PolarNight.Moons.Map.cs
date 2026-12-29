using System;

namespace Stellar.RaidManager;

// MOONS on the minimap (approved twilight-p3-moons.html): the next volley dashed, a locked fan solid (red; the light moon's
// yellow while the viewed player has stacks), a ring = the whole arena beyond 45 m of its moon red for its 2 s, the green
// patch from the spawn to the last volley, the two moons as discs, and a dashed green guide to the patch while a FAN / RING ON
// YOU card is up. While a fan is locked its follower is drawn only when it goes through the middle (prototype state 2).
internal sealed partial class PolarNight
{
    // The patch outline, built once per pair of moons (world x,z pairs, MsShape.Pts) + its middle = the guide's end.
    private float[]? _patch;
    private bool  _patchCut;                                // a sword fan about to land covers it: not safe, not drawn
    private long  _patchA, _patchB;
    private float _patchX, _patchZ;
    private const int PatchSteps = 8;                       // points per side

    private void MoonMap()
    {
        bool live = false;
        foreach (var m in Moons)
        {
            if (!m.HasPos) continue;
            int c = m.Light && HasStacks ? CYellow : CRed;
            bool over = FansOver(m), locked = FanLocked(m);
            live |= !over || RingLive(m);
            if (RingLive(m))
                Shapes.Add(new MsShape { Kind = MsShapeKind.Ring, X = m.X, Z = m.Z, RIn = RingIn, R = 2f * RingIn, Color = CRed, Fill = 0.34f, W = 2f, Clip = true });
            if (over) continue;
            if (locked) Fan(m.X, m.Z, m.Yaw, FanR, FanHalf, c, c == CYellow ? 0.30f : 0.34f, 2f, false);
            float next = m.NextYaw;
            if (m.Volleys < FanVolleys && (!locked || InFan(0f, 0f, m.X, m.Z, next, FanR + 1f, FanHalf)))
                Fan(m.X, m.Z, next, FanR, FanHalf, c, 0f, 1.5f, true, faint: true);
        }
        if (live && _patch != null && !_patchCut && !_crashRed)
            Shapes.Add(new MsShape { Kind = MsShapeKind.Poly, Pts = _patch, Color = CSoak, Fill = 0.38f, W = 2.5f });
        foreach (var m in Moons)
        {
            if (!m.HasPos || !m.Present) continue;
            Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = m.X, Z = m.Z, R = MoonR, Color = m.Light ? CYellow : CPurple, Fill = 1f, W = -1f });
            Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = m.X, Z = m.Z, R = MoonR, Color = CWhite, W = 1.5f });
        }
        if (_guide && live && _patch != null && !_patchCut) Guide(_patchX, _patchZ);
    }

    private void Fan(float x, float z, float yaw, float r, float half, int color, float fill, float px, bool dashed, bool faint = false)
    {
        if (!float.IsNaN(yaw))
            Shapes.Add(new MsShape { Kind = MsShapeKind.Fan, X = x, Z = z, R = r, Yaw = yaw, Half = half, Color = color, Fill = fill, W = px,
                                     Dashed = dashed, Faint = faint, Clip = true });
    }

    /// <summary>Dashed green line from the viewed player to (x, z).</summary>
    private void Guide(float x, float z) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Line, X = _sx, Z = _sz, X2 = x, Z2 = z, Color = CSoak, W = 2f, Dashed = true });

    // 36–44 m from both moons, on the side of the arena centre: walk the four arcs corner to corner. Only for exactly two
    // moons (Challenge has two light moons, never recorded): with another number there is no patch, no guide.
    private void BuildPatch()
    {
        if (Moons.Count != 2 || !Moons[0].HasPos || !Moons[1].HasPos) { if (Moons.Count != 2) { _patch = null; _patchA = _patchB = 0; } return; }
        Moon a = Moons[0], b = Moons[1];
        if (a.Uuid == _patchA && b.Uuid == _patchB) return;
        _patchA = a.Uuid; _patchB = b.Uuid; _patch = null;
        const float mid = (PatchNear + PatchFar) / 2f, wide = PatchFar - PatchNear;
        if (!PatchPoint(a, b, mid, mid, out _patchX, out _patchZ) || Dist2(_patchX, _patchZ, 0f, 0f) > ArenaR * ArenaR) return;
        var pts = new float[2 * 4 * PatchSteps];
        for (int i = 0; i < 4 * PatchSteps; i++)
        {
            float t = (i % PatchSteps) * wide / PatchSteps, ra, rb;
            switch (i / PatchSteps)
            {
                case 0:  ra = PatchNear;     rb = PatchNear + t; break;
                case 1:  ra = PatchNear + t; rb = PatchFar;      break;
                case 2:  ra = PatchFar;      rb = PatchFar - t;  break;
                default: ra = PatchFar - t;  rb = PatchNear;     break;
            }
            if (!PatchPoint(a, b, ra, rb, out float x, out float z)) return;
            float d = MathF.Sqrt(x * x + z * z);
            if (d > ArenaR) { x *= ArenaR / d; z *= ArenaR / d; }
            pts[2 * i] = x; pts[2 * i + 1] = z;
        }
        _patch = pts;
        Log?.Invoke($"green patch around ({_patchX:0.0},{_patchZ:0.0})");
    }

    // The point ra from moon a and rb from moon b on the arena centre's side of the line between them.
    private static bool PatchPoint(Moon a, Moon b, float ra, float rb, out float x, out float z)
    {
        x = z = 0f;
        float ex = b.SX - a.SX, ez = b.SZ - a.SZ, d = MathF.Sqrt(ex * ex + ez * ez);
        if (d < 1f) return false;
        ex /= d; ez /= d;
        float u = (ra * ra - rb * rb + d * d) / (2f * d), h2 = ra * ra - u * u;
        if (!(h2 > 0f)) return false;
        float h = MathF.Sqrt(h2);
        if (ez * a.SX - ex * a.SZ < 0f) h = -h;               // the origin lies on the other side of a → b
        x = a.SX + u * ex - h * ez; z = a.SZ + u * ez + h * ex;
        return true;
    }
}
