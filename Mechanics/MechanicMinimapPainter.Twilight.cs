using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Painter additions for Twilight's Edge, Phase I (approved prototype raidmanager-twilights-edge-p1.html). Every size is
// base px × _k like the rest of the painter; dispatch lives in MechanicMinimapPainter.cs.
//   • Static wheel-zone BANDS (MinimapView.Bands) — faint teal annuli + a small label, baked into the cached base layer
//     (drawn once per layout key, never per frame: three full annuli would cost ~200k px per repaint). While a Rune Wheel
//     runs they are swapped for the emphasised look (MechanicMinimapPainter.Wheel.cs, also baked).
//   • Sector Style 7  marker DISC (phantoms): solid region colour, dark rim, fixed px radius (HalfX, default 4.6).
//     Sector Style 8  DASHED-outline sector, light fill (Pacman fan following its marked player, prototype 5/4 dashes).
//     Sector Style 9  solid sector, fill 0.28 + outline (Pacman fan dropped, until it fires).
//     Sector Style 10 safe NOTCH: green light fill + thin 3/3 dashed outline.
//   • Line Style 2 grey stroke (the dead-phantom ×), 3 strong 0.85 (links of a ring around you), 4 dim 0.3 (links of a
//     ring you are already outside).
//   • Text Style 3 label in the REGION colour at an arena-local point (BREACH / SAFE; HalfX = scale, default 2.2);
//     Text Style 4 small white label 14 px UNDER the point (spear countdown) — px offset, so it stays under the icon
//     whatever the map rotation.
//   • Icon Style ≥ TeIconBase = a MinimapTwilightIcons sprite (TeIconBase + icon index), centred on the point.
internal sealed partial class MechanicMinimapPainter
{
    public const int TeIconBase = 100;
    private static readonly ColorRgba BandC = Rgba(120, 210, 200, 1f), BandLabelC = Rgba(143, 216, 207, 1f);
    private static readonly ColorRgba MarkRimC = Rgba(42, 22, 64, 1f), DeadGreyC = Rgba(138, 138, 138, 1f);
    private const float BandA = 0.10f;

    private void DrawBands(MinimapView v)
    {
        if (v.Bands.Count == 0) return;
        if (v.Wheel != null) { DrawWheelBands(v); return; }   // Rune Wheel live: emphasised zones (.Wheel.cs)
        var (ox, oy) = L(0, 0);
        foreach (var b in v.Bands) _r.FillAnnulus(ox, oy, b.RIn * _scale, b.ROut * _scale, BandC, BandA);
        foreach (var b in v.Bands)
        {
            if (string.IsNullOrEmpty(b.Label)) continue;
            var (lx, ly) = L(0f, -(b.RIn + b.ROut) / 2f);   // south side of each band (north-up arena)
            _r.Text(b.Label, lx, ly, K(1.8f), BandLabelC, outline: true);
        }
    }

    private void DrawTwilightSector(in MinimapRegion reg, ColorRgba c)
    {
        if (reg.Style == 7)
        {
            var (x, y) = PDot(reg.X, reg.Z);
            float r = K(reg.HalfX > 0f ? reg.HalfX : 4.6f);
            _r.FillCircle(x, y, r, c, 1f);
            _r.StrokeCircle(x, y, r, K(1f), MarkRimC, 0.95f);
            return;
        }
        int n = SectorPoly(reg.X, reg.Z, reg.ROuter, reg.StartDeg, reg.EndDeg);
        switch (reg.Style)
        {
            case 9:
                FillStroke(n, c, 0.28f, 1f);
                return;
            case 10:
                _r.FillPolygon(_poly, n, c, 0.14f);
                DashedOutline(n, K(1f), K(3f), K(3f), c);
                return;
            default:   // 8
                _r.FillPolygon(_poly, n, c, 0.13f);
                DashedOutline(n, K(1.5f), K(5f), K(4f), c);
                return;
        }
    }

    // Dashed outline of the closed _poly (n points): the dash pattern runs on along the whole outline.
    private void DashedOutline(int n, float w, float dash, float gap, ColorRgba c)
    {
        float phase = 0f;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            float sx = _poly[2 * j], sy = _poly[2 * j + 1], ex = _poly[2 * i], ey = _poly[2 * i + 1];
            float dx = ex - sx, dy = ey - sy, len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3f) continue;
            dx /= len; dy /= len;
            float t = 0f;
            while (t < len)
            {
                float period = dash + gap, at = phase % period;
                if (at < dash)
                {
                    float seg = MathF.Min(dash - at, len - t);
                    _r.Line(sx + dx * t, sy + dy * t, sx + dx * (t + seg), sy + dy * (t + seg), w, c, 1f);
                    t += seg; phase += seg;
                }
                else { float skip = MathF.Min(period - at, len - t); t += skip; phase += skip; }
            }
        }
    }

    private void DrawTwilightLine(in MinimapRegion reg, float sx, float sy, float ex, float ey, ColorRgba c)
    {
        float w = K(reg.WidthPx > 0 ? reg.WidthPx : 2f);
        if (reg.Style == 2) { _r.Line(sx, sy, ex, ey, w, DeadGreyC, 0.9f); return; }
        _r.Line(sx, sy, ex, ey, w, c, reg.Style == 3 ? 0.85f : 0.3f);
    }

    private void DrawTwilightText(in MinimapRegion reg)
    {
        if (string.IsNullOrEmpty(reg.Label)) return;
        var (lx, ly) = L(reg.X, reg.Z);
        if (reg.Style == 4) { _r.Text(reg.Label!, lx, ly + K(14f), K(2f), White, outline: true); return; }
        _r.Text(reg.Label!, lx, ly, K(reg.HalfX > 0f ? reg.HalfX : 2.2f), MechanicCalloutData.SlotColor(reg.Color), outline: true);
    }

    private void DrawTwilightIcon(in MinimapRegion reg)
    {
        var (cx, cy) = PDot(reg.X, reg.Z);
        int d = Math.Max(8, (int)MathF.Round(K(24f)));
        var spr = MinimapTwilightIcons.Get(reg.Style - TeIconBase, d);
        int x0 = (int)MathF.Round(cx - d / 2f), y0 = (int)MathF.Round(cy - d / 2f);
        for (int y = 0; y < d; y++)
            for (int x = 0; x < d; x++)
            {
                var p = spr[y * d + x];
                if (p.A > 0f) _r.BlendPixel(x0 + x, y0 + y, p, p.A);
            }
    }
}
