using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Painter additions for Polar Night (approved twilight-p3-crash.html / twilight-p3-darkfall.html), dispatched from DrawMs:
//   Arc      dashed arc on radius ROuter around (X, Z) from StartDeg over EndDeg degrees (− = counter-clockwise): a moon's path.
//   Dart     straight arrow (X, Z) → (X2, Z2), head at the end: where a light walks.
//   Ring     with its own outline width (HalfX) and MsFlags 1: the hole's arc inside the arena, dashed (Moon Crash safe side).
// All dashes go through DashedOutline (.Twilight.cs, capped loops) with _edgeOff cutting the closed outline open.
internal sealed partial class MechanicMinimapPainter
{
    private void DashedArc(float cx, float cy, float r, float start, float sweep, ColorRgba c, float w)   // px
    {
        const int n = 25;
        if (_poly.Length < 2 * n) _poly = new float[2 * n];
        for (int i = 0; i < n; i++)
        {
            float a = (start + sweep * i / (n - 1)) * MathF.PI / 180f;
            (_poly[2 * i], _poly[2 * i + 1]) = P(cx + MathF.Sin(a) * r, cy + MathF.Cos(a) * r);
            _edgeOff[i] = i == 0;
        }
        DashedOutline(n, w, K(5f), K(4f), c, _edgeOff);
    }

    private void DrawDart(in MinimapRegion reg, ColorRgba c)
    {
        var (sx, sy) = P(reg.X, reg.Z); var (ex, ey) = P(reg.X2, reg.Z2);
        float dx = ex - sx, dy = ey - sy, len = MathF.Sqrt(dx * dx + dy * dy);
        if (!(len > 1e-3f)) return;
        dx /= len; dy /= len;
        float head = K(8f), hw = K(6f), bx = ex - dx * head * 0.7f, by = ey - dy * head * 0.7f;
        _r.Line(sx, sy, bx, by, K(3f), c, 1f);
        _r.FillTriangle(ex + dx * head * 0.3f, ey + dy * head * 0.3f, bx - dy * hw, by + dx * hw, bx + dy * hw, by - dx * hw, c, 1f);
    }

    // The arc of the circle (cx, cy, rIn) that lies inside the arena circle (ox, oy, rc), all px.
    private void DashedHole(float cx, float cy, float rIn, float ox, float oy, float rc, ColorRgba c, float w)
    {
        const int n = 2 * MsCircleSteps + 1;
        if (_poly.Length < 2 * n) _poly = new float[2 * n];
        if (_edgeOff.Length < n) _edgeOff = new bool[n];
        int k = 0; bool was = false;
        for (int i = 0; i < n; i++)
        {
            float a = i * MathF.PI / MsCircleSteps, x = cx + MathF.Sin(a) * rIn, y = cy + MathF.Cos(a) * rIn;
            bool inside = (x - ox) * (x - ox) + (y - oy) * (y - oy) <= rc * rc;
            if (inside) { _poly[2 * k] = x; _poly[2 * k + 1] = y; _edgeOff[k++] = !was; }
            was = inside;
        }
        if (k > 1) DashedOutline(k, w, K(6f), K(5f), c, _edgeOff);
    }
}
