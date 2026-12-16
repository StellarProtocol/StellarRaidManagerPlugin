using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Twilight's Edge Rune Wheel drawn INSIDE the boss-room minimap (approved prototype raidmanager-twilights-edge-p1.html §5,
// user 2026-12-14 — replaced the separate close-up window). Normal map scale, no zoom; sizes are prototype px (its 300
// viewBox = the 300-px base canvas) × _k like the rest of the painter. MinimapView.Wheel != null while a wheel runs.
//   • Bands: the 3 turning zones EMPHASISED (teal fill 0.24 + 1 px edge lines 0.5) instead of the faint idle bands —
//     baked into the cached BASE layer (the wheel flag is in the base key), so the ~200k px of annuli cost one re-bake
//     when the wheel starts / ends, never per paint.
//   • Under the dots (DrawWheelUnder): the dashed target SPOKE from the centre through the inner ring's diamond out to the
//     arena wall, and an amber ARC on each off ring from its diamond back to the spoke (= its error).
//   • Over everything (DrawWheelOver, last — after the party markers, so they stay readable while other mechanics draw
//     on the same map): a numbered DIAMOND per ring at its target glyph (ring yaw − its solved offset vs inner + the
//     inner glyph's base angle, TeWheelView.GlyphBase — game data, not yaw 0), green when that ring is
//     within 5° (all three + "ALIGNED" near the centre once aligned), teal otherwise; then a dark 2-line PILL per ring
//     on its band's edge — inner north, middle left, outer right (SCREEN directions, so they stay put under the user's
//     "Map rotation" and clear of the diamonds' usual spots); amber outline + text for a ring turning the wrong way,
//     green outline + "OK" within 5°, grey "REF" for the inner ring.
// Bearings: 0 = +Z (north), clockwise from above — the ring yaw convention; arena-local point (sin·r, cos·r) through the
// projector. Strings come pre-built from the tracker (TeWheelView.Pill1/2) — nothing here allocates.
internal sealed partial class MechanicMinimapPainter
{
    private static readonly ColorRgba WheelTeal = Rgba(95, 211, 200, 1f), WheelGreen = Rgba(95, 211, 141, 1f),
                                      WheelAmber = Rgba(255, 204, 115, 1f), WheelInk = Rgba(13, 26, 26, 1f),
                                      WheelSpokeC = Rgba(230, 240, 238, 1f), PillFillC = Rgba(8, 10, 12, 1f),
                                      PillRefC = Rgba(201, 211, 210, 1f);

    // Emphasised wheel zones (base layer, from DrawBands): no band labels — the prototype's wheel map has none.
    private void DrawWheelBands(MinimapView v)
    {
        var (ox, oy) = L(0, 0);
        foreach (var b in v.Bands)
        {
            float ri = b.RIn * _scale, ro = b.ROut * _scale;
            _r.FillAnnulus(ox, oy, ri, ro, WheelTeal, 0.24f);
            _r.StrokeCircle(ox, oy, ri, K(1f), WheelTeal, 0.5f);
            _r.StrokeCircle(ox, oy, ro, K(1f), WheelTeal, 0.5f);
        }
    }

    private static bool WheelReady(TeWheelView w) => w.Rune != 0 && w.HasYaw[0];

    private static float RingMid(int ring) =>
        (MechanicCalloutTracker.TeZoneIn[ring] + MechanicCalloutTracker.TeZoneOut[ring]) / 2f;

    private (float X, float Y) Bearing(float deg, float radius)
    {
        float rad = deg * MathF.PI / 180f;
        return L(MathF.Sin(rad) * radius, MathF.Cos(rad) * radius);
    }

    private void DrawWheelUnder(TeWheelView w)
    {
        if (!WheelReady(w)) return;
        float spoke = w.Yaw[0] + TeWheelView.GlyphBase(w.Rune);   // the inner ring's target glyph, not its yaw-0 point
        var (ox, oy) = L(0, 0);
        var (ex, ey) = Bearing(spoke, MechanicCalloutTracker.TeArenaR);
        DashedSegment(ox, oy, ex, ey, K(1.2f), K(4f), K(3f), WheelSpokeC, 0.35f);
        for (int r = 1; r < 3; r++)
        {
            if (!w.HasYaw[r] || w.Tone[r] == TeWheelView.PillOk) continue;
            // The diamond sits at spoke + error (yaw − offset = inner yaw + error): the arc spans exactly the error.
            float a0 = spoke + w.Err[r], a1 = spoke, rm = RingMid(r);
            int n = Math.Max(2, (int)MathF.Ceiling(MathF.Abs(a1 - a0) / 3f));
            var (px, py) = Bearing(a0, rm);
            for (int k = 1; k <= n; k++)
            {
                var (qx, qy) = Bearing(a0 + (a1 - a0) * k / n, rm);
                _r.Line(px, py, qx, qy, K(3.5f), WheelAmber, 0.85f);
                px = qx; py = qy;
            }
        }
    }

    private void DrawWheelOver(TeWheelView w)
    {
        if (!WheelReady(w)) return;
        bool aligned = w.Done || w.Aligned;
        for (int r = 0; r < 3; r++)
        {
            if (!w.HasYaw[r]) continue;
            var (x, y) = Bearing(w.Yaw[r] - TeWheelView.Offset(w.Rune, r) + TeWheelView.GlyphBase(w.Rune), RingMid(r));
            bool green = aligned || (r > 0 && w.Tone[r] == TeWheelView.PillOk);
            WheelDiamond(x, y, green ? WheelGreen : WheelTeal, w.Rune == 4 ? DigitText[4] : DigitText[1]);
        }
        var (ox, oy) = L(0, 0);
        if (aligned) _r.Text("ALIGNED", ox, oy + K(5f), K(2.8f), WheelGreen, outline: true);
        WheelPill(ox, oy - RingMid(0) * _scale, w, 0);   // inner: north edge
        WheelPill(ox - RingMid(1) * _scale, oy, w, 1);   // middle: left
        WheelPill(ox + RingMid(2) * _scale, oy, w, 2);   // outer: right
    }

    private readonly float[] _wd = new float[8];

    // 13-px square turned 45° (half-diagonal 9.2), dark 1.2-px outline, the rune digit inside in the outline colour.
    private void WheelDiamond(float x, float y, ColorRgba fill, string digit)
    {
        float h = K(9.2f);
        _wd[0] = x; _wd[1] = y - h; _wd[2] = x + h; _wd[3] = y; _wd[4] = x; _wd[5] = y + h; _wd[6] = x - h; _wd[7] = y;
        _r.FillPolygon(_wd, 4, fill, 1f);
        for (int i = 0, j = 3; i < 4; j = i++) _r.Line(_wd[2 * j], _wd[2 * j + 1], _wd[2 * i], _wd[2 * i + 1], K(1.2f), WheelInk, 1f);
        _r.Text(digit, x, y, K(1.9f), WheelInk, outline: false);
    }

    // Dark rounded pill (34 px tall, rx 6, fill 0.92), two centred lines in the 5×7 font (approved prototype
    // rm-wheel-pill-font.html, middle column): 2-px cells error word, 1.5-px cells turn / time ("CW ~5S"). Scales are
    // passed in the raster's old 3×5 units (2.8 / 2.1 × 5/7 = 2.0 / 1.5 px cells). The rect is snapped to whole pixels
    // like the snapped text, so the outline lands crisp.
    private void WheelPill(float cx, float cy, TeWheelView w, int r)
    {
        string l1 = w.Pill1[r], l2 = w.Pill2[r];
        int tone = w.Tone[r];
        float s1 = K(2.8f), s2 = K(2.1f);
        float tw = MathF.Max(MinimapRaster.TextWidth(l1, s1), MinimapRaster.TextWidth(l2, s2));
        float hw = MathF.Max(K(46f), tw + K(12f)) / 2f, hh = K(17f);
        float x0 = MathF.Floor(cx - hw + 0.5f), y0 = MathF.Floor(cy - hh + 0.5f),
              x1 = MathF.Floor(cx + hw + 0.5f), y1 = MathF.Floor(cy + hh + 0.5f);
        int n = RoundRectPoly(x0, y0, x1, y1, K(6f));
        _r.FillPolygon(_poly, n, PillFillC, 0.92f);
        ColorRgba edge = tone == TeWheelView.PillOk ? WheelGreen : tone == TeWheelView.PillWrong ? WheelAmber : White;
        float edgeA = tone == TeWheelView.PillOk || tone == TeWheelView.PillWrong ? 1f : 0.35f;
        for (int i = 0, j = n - 1; i < n; j = i++)
            _r.Line(_poly[2 * j], _poly[2 * j + 1], _poly[2 * i], _poly[2 * i + 1], K(1.1f), edge, edgeA);
        ColorRgba c1 = tone == TeWheelView.PillOk ? WheelGreen : tone == TeWheelView.PillWrong ? WheelAmber
                     : tone == TeWheelView.PillRef ? PillRefC : White;
        _r.Text(l1, cx, cy - K(7.5f), s1, c1, outline: false);
        _r.Text(l2, cx, cy + K(7.5f), s2, tone == TeWheelView.PillWrong ? WheelAmber : White, outline: false);
    }

    // Rounded rectangle outline into _poly (4 corner arcs × 5 points); returns the point count.
    private int RoundRectPoly(float x0, float y0, float x1, float y1, float rad)
    {
        const int steps = 4;
        int n = 4 * (steps + 1);
        if (_poly.Length < 2 * n) _poly = new float[2 * n];
        int k = 0;
        for (int c = 0; c < 4; c++)
        {
            // Corner centres clockwise from top-right (y down); each arc sweeps 90° starting at −90° + c·90°.
            float ccx = c == 0 || c == 1 ? x1 - rad : x0 + rad, ccy = c == 1 || c == 2 ? y1 - rad : y0 + rad;
            for (int i = 0; i <= steps; i++)
            {
                float t = (-90f + c * 90f + 90f * i / steps) * MathF.PI / 180f;
                _poly[2 * k] = ccx + MathF.Cos(t) * rad; _poly[2 * k + 1] = ccy + MathF.Sin(t) * rad; k++;
            }
        }
        return n;
    }

    // Straight dashed segment (pixel coords), the pattern starting at (sx, sy).
    private void DashedSegment(float sx, float sy, float ex, float ey, float wpx, float dash, float gap, ColorRgba c, float a)
    {
        float dx = ex - sx, dy = ey - sy, len = MathF.Sqrt(dx * dx + dy * dy);
        if (!(len >= DashEps) || !float.IsFinite(len)) return;
        float period = dash + gap;
        if (!(dash > DashEps) || !(period > DashEps) || !float.IsFinite(period)) return;   // 0 / NaN step = endless loop
        dx /= len; dy /= len;
        int cap = DashCap(len, period);   // also ends a huge `t` that `t += period` no longer advances
        float t = 0f;
        for (int it = 0; it < cap && t < len; it++, t += period)
        {
            float t1 = MathF.Min(len, t + dash);
            _r.Line(sx + dx * t, sy + dy * t, sx + dx * t1, sy + dy * t1, wpx, c, a);
        }
    }
}
