using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Region styles added for Mirror Judgment (approved minimap prototype, SPEC_mirror_judgment.md). Same "hatched =
// danger" language as the raid's Style 3 tiles (red fill 0.35 + 45° stripes every 9 px + heavy red edge), extended to
// discs, strips and an off-centre annulus; plus a few non-danger looks (dashed tornado ring, outline marker, wall block,
// dashed hint line). Every size is base px × _k like the rest of the painter. Dispatch lives in MechanicMinimapPainter.cs.
//
// Cost: the per-pixel shapes (hatched disc / clipped annulus) loop over their pixel box only. A floor circle is a few
// hundred px; the Mirror Ring annulus (clipped to the disc) is the big one — up to ~70k px at the 300 px base size,
// for the 3 s it is live (the raid ring danger band's FillAnnulus has the same order of cost).
internal sealed partial class MechanicMinimapPainter
{
    private static readonly ColorRgba WallC = Rgba(100, 116, 139, 1f), WallEdge = Rgba(203, 213, 225, 1f);
    private const float HatchStepPx = 9f, HatchLinePx = 2f, HatchFillA = 0.35f, HatchLineA = 0.75f;

    private static float Cv(float v) => v <= 0f ? 0f : v >= 1f ? 1f : v;

    // Ring Style 4 — Mirror Ring danger area: annulus centred at the region's WORLD X/Z (the mirror), clipped to the arena
    // circle (ClipR around the arena origin) so the safe gaps on the disc stay visible.
    private void DrawClippedAnnulus(in MinimapRegion reg)
    {
        var (cx, cy) = P(reg.X, reg.Z);
        var (ox, oy) = L(0, 0);
        HatchAnnulus(cx, cy, reg.RInner * _scale, reg.ROuter * _scale, ox, oy, reg.ClipR > 0f ? reg.ClipR * _scale : -1f);
    }

    // Hatched danger annulus/disc by pixel: inside (and inside the optional clip circle) → fill or stripe alpha; within
    // 1.25 px of the outer/inner edge → solid edge. rIn < 0 = full disc; rClip < 0 = no clip.
    private void HatchAnnulus(float cx, float cy, float rIn, float rOut, float ox, float oy, float rClip)
    {
        var red = MechanicCalloutData.SlotColor(3);
        float x0 = cx - rOut, x1 = cx + rOut, y0 = cy - rOut, y1 = cy + rOut;
        if (rClip > 0f)
        {
            x0 = MathF.Max(x0, ox - rClip); x1 = MathF.Min(x1, ox + rClip);
            y0 = MathF.Max(y0, oy - rClip); y1 = MathF.Min(y1, oy + rClip);
        }
        int ax = Math.Max(0, (int)MathF.Floor(x0) - 1), bx = Math.Min(_r.Size - 1, (int)MathF.Ceiling(x1) + 1);
        int ay = Math.Max(0, (int)MathF.Floor(y0) - 1), by = Math.Min(_r.Size - 1, (int)MathF.Ceiling(y1) + 1);
        float edge = K(1.25f), step = K(HatchStepPx), sw = K(HatchLinePx);
        for (int y = ay; y <= by; y++)
            for (int x = ax; x <= bx; x++)
            {
                float px = x + 0.5f, py = y + 0.5f, dx = px - cx, dy = py - cy;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                float cov = Cv(rOut + 0.5f - d);
                if (rIn >= 0f) cov = MathF.Min(cov, Cv(d - rIn + 0.5f));
                if (rClip > 0f)
                {
                    float ex = px - ox, ey = py - oy;
                    cov = MathF.Min(cov, Cv(rClip + 0.5f - MathF.Sqrt(ex * ex + ey * ey)));
                }
                if (cov <= 0f) continue;
                bool onEdge = d > rOut - edge || (rIn >= 0f && d < rIn + edge);
                float a = onEdge ? 1f : (x + y) % step < sw ? HatchLineA : HatchFillA;
                _r.BlendPixel(x, y, red, a * cov);
            }
    }

    // Sector Styles 4–6 (full discs in practice): 4 hatched danger disc, 5 dashed outline (tornado), 6 outline ring.
    private void DrawMirrorDisc(in MinimapRegion reg, ColorRgba c)
    {
        var (cx, cy) = P(reg.X, reg.Z);
        float r = reg.ROuter * _scale;
        switch (reg.Style)
        {
            case 4: HatchAnnulus(cx, cy, -1f, r, 0f, 0f, -1f); return;
            case 5:
            {
                _r.FillCircle(cx, cy, r, c, 0.12f);
                // Dashes ≈ 6 px long with equal gaps (≥ 12 per circle), stroke 2 px.
                int n = Math.Max(12, (int)(MathF.PI * 2f * r / K(6f)) & ~1);
                for (int k = 0; k < n; k += 2)
                {
                    float a0 = MathF.PI * 2f * k / n, a1 = MathF.PI * 2f * (k + 1) / n;
                    _r.Line(cx + MathF.Cos(a0) * r, cy + MathF.Sin(a0) * r, cx + MathF.Cos(a1) * r, cy + MathF.Sin(a1) * r,
                            K(2f), c, 0.95f);
                }
                return;
            }
            default:
                _r.FillCircle(cx, cy, r, c, 0.15f);
                _r.StrokeCircle(cx, cy, r, K(2.5f), c, 1f);
                return;
        }
    }

    // Polygon Styles 4–5 on the already-projected _poly (n points, convex): 4 hatched danger strip, 5 outline only.
    private void DrawMirrorPolygon(int n, int style, ColorRgba c)
    {
        if (style == 5)
        {
            for (int i = 0, j = n - 1; i < n; j = i++)
                _r.Line(_poly[2 * j], _poly[2 * j + 1], _poly[2 * i], _poly[2 * i + 1], K(2.5f), c, 1f);
            return;
        }
        var red = MechanicCalloutData.SlotColor(3);
        _r.FillPolygon(_poly, n, red, HatchFillA);
        // Stripes = lines x + y = k every HatchStepPx (same direction as the Style 3 tiles), clipped to the convex polygon
        // by intersecting each line with the polygon edges (min / max crossing x).
        float kMin = float.MaxValue, kMax = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            float s = _poly[2 * i] + _poly[2 * i + 1];
            if (s < kMin) kMin = s;
            if (s > kMax) kMax = s;
        }
        float step = K(HatchStepPx);
        // 0 / NaN step or a NaN / ∞ corner would loop forever: skip the stripes (cap 0), still draw the outline below.
        int cap = step > DashEps && float.IsFinite(kMax - kMin) ? DashCap(kMax - kMin, step) : 0;
        int it = 0;
        for (float k = MathF.Floor(kMin / step) * step + step; k < kMax && it < cap; k += step, it++)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                float ax = _poly[2 * j], ay = _poly[2 * j + 1], bx = _poly[2 * i], by = _poly[2 * i + 1];
                float fa = ax + ay - k, fb = bx + by - k;
                if ((fa > 0f) == (fb > 0f)) continue;
                float ix = ax + fa / (fa - fb) * (bx - ax);
                if (ix < lo) lo = ix;
                if (ix > hi) hi = ix;
            }
            if (hi > lo) _r.Line(lo, k - lo, hi, k - hi, K(HatchLinePx), red, HatchLineA);
        }
        for (int i = 0, j = n - 1; i < n; j = i++)
            _r.Line(_poly[2 * j], _poly[2 * j + 1], _poly[2 * i], _poly[2 * i + 1], K(2f), red, 1f);
    }

    // Rect Styles 5–6 (projected corners): 5 ice-wall block (slate, light edge), 6 outline only in the region colour.
    private void DrawMirrorRect(int style, float ax, float ay, float bx, float by, ColorRgba c)
    {
        float x0 = MathF.Min(ax, bx), y0 = MathF.Min(ay, by), x1 = MathF.Max(ax, bx), y1 = MathF.Max(ay, by);
        if (style == 5)
        {
            _r.FillRect(x0, y0, x1, y1, WallC, 0.9f);
            _r.StrokeRect(x0, y0, x1, y1, K(1.5f), WallEdge, 0.95f);
            return;
        }
        _r.StrokeRect(x0, y0, x1, y1, K(2.5f), c, 1f);
    }

    // Line Style 1 — dashed hint line: 6 px dashes, 4 px gaps, alpha 0.85.
    private void DrawDashedLine(float sx, float sy, float ex, float ey, float w, ColorRgba c)
    {
        float dx = ex - sx, dy = ey - sy, len = MathF.Sqrt(dx * dx + dy * dy);
        if (!(len >= 1f) || !float.IsFinite(len)) return;
        dx /= len; dy /= len;
        float dash = K(6f), gap = K(4f), period = dash + gap;
        if (!(dash > DashEps) || !(period > DashEps) || !float.IsFinite(period)) return;   // 0 / NaN step = endless loop
        int cap = DashCap(len, period);   // loop guards: MechanicMinimapPainter.Twilight.cs
        float t = 0f;
        for (int it = 0; it < cap && t < len; it++, t += period)
        {
            float t1 = MathF.Min(len, t + dash);
            _r.Line(sx + dx * t, sy + dy * t, sx + dx * t1, sy + dy * t1, w, c, 0.85f);
        }
    }
}
