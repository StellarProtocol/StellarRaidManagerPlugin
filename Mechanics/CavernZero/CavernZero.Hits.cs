using System;

namespace Stellar.RaidManager;

// 5 BIG SCISSORS (warn 339510301: 270°, r 11.25; the quarter behind it is safe) and SCISSOR CHOP (warn 339511901: a box from the
// boss forward): shape, row, card only while inside. 6 the FRONT CONE (339510401, 11 times in one kill): the shape only.
// The boss can still be turning when the warning starts (32° at one cone) and settles within half a second, so the shapes
// follow its live place and direction and use the warn's only while the boss is not in the frame.
internal sealed partial class CavernZero
{
    private struct Hit { public long Start, End, Host; public float X, Z, Yaw; public bool HasPos; }
    private readonly Hit[] _hits = new Hit[3];              // scissors, chop, cone: one boss, one of each at a time

    private void ResetHits() => Array.Clear(_hits);

    private void StartHit(int k, in MsWarn w, long ms) =>
        _hits[k] = new Hit { Start = w.Tick, End = w.Tick + ms, Host = w.Host, X = w.X, Z = w.Z, Yaw = w.Yaw, HasPos = w.HasPos };

    private void HitRules()
    {
        if (Live(2, out var c)) Fan(c, ConeR, ConeHalf);
        if (Live(0, out var s))
        {
            Fan(s, ScissorsR, ScissorsHalf);
            float back = (s.Yaw + 180f) * MathF.PI / 180f;
            if (s.HasPos) Text(s.X + MathF.Sin(back) * ScissorsR * 0.55f, s.Z + MathF.Cos(back) * ScissorsR * 0.55f, "SAFE", CGreen);
        }
        if (Live(1, out var b) && b.HasPos)
            Shapes.Add(new MsShape { Kind = MsShapeKind.Box, X = b.X, Z = b.Z, Yaw = b.Yaw, W = ChopW, L = ToEdge(b), Color = CRed, Fill = 0.34f });
        Warn(0, "cz:scissors", "rm.mech.cz.n.scissors", 406);
        Warn(1, "cz:chop", "rm.mech.n.scissorChop", 407);
    }

    private bool Live(int k, out Hit h)
    {
        ref var x = ref _hits[k];
        if (_now < x.End && TryEnt(x.Host, out var e) && e.HasPos && !float.IsNaN(e.Yaw)) { x.X = e.X; x.Z = e.Z; x.Yaw = e.Yaw; x.HasPos = true; }
        if (float.IsNaN(x.Yaw)) x.HasPos = false;
        h = x;
        return _now < x.End;
    }

    private void Warn(int k, string key, string name, int order)
    {
        var h = _hits[k];
        if (_now >= h.End) return;
        Row(key, L(name), CRed, order, h.Start, h.End, "");
        if (_me && h.HasPos && Inside(k, h)) Offer(key, h.Start, L("rm.mech.cz.move"), L(name), h.Start, h.End);
    }

    private bool Inside(int k, in Hit h)
    {
        float dx = _sx - h.X, dz = _sz - h.Z, d = MathF.Sqrt(dx * dx + dz * dz), a = h.Yaw * MathF.PI / 180f;
        if (k == 0) return d <= ScissorsR && (d < 0.01f || MathF.Abs(Wrap(MathF.Atan2(dx, dz) * 180f / MathF.PI - h.Yaw)) <= ScissorsHalf);
        float fwd = dx * MathF.Sin(a) + dz * MathF.Cos(a), side = dx * MathF.Cos(a) - dz * MathF.Sin(a);
        return fwd >= 0f && fwd <= ChopL && MathF.Abs(side) <= ChopW / 2f;
    }

    private void Fan(in Hit h, float r, float half)
    {
        if (h.HasPos) Shapes.Add(new MsShape { Kind = MsShapeKind.Fan, X = h.X, Z = h.Z, R = r, Yaw = h.Yaw, Half = half, Color = CRed, Fill = 0.34f, Clip = true });
    }

    // How much of the box lies inside the round map (the painter cuts circles and fans itself, not boxes).
    private static float ToEdge(in Hit h)
    {
        float a = h.Yaw * MathF.PI / 180f, b = h.X * MathF.Sin(a) + h.Z * MathF.Cos(a), disc = b * b - (h.X * h.X + h.Z * h.Z - ViewR * ViewR);
        return disc > 0f ? Math.Clamp(MathF.Sqrt(disc) - b, 0f, ChopL) : ChopL;
    }
}
