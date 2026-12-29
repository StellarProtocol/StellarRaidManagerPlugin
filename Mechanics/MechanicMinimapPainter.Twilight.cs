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
    // ⚠️ This once FROZE the game (Twilight's Edge, first Pacman): it kept an ever-growing `phase` and re-derived the
    // dash/gap state from `phase % period` each step. When that landed within float epsilon of a dash/gap boundary the
    // step came out ~0, `t += seg` stopped changing `t`, and `while (t < len)` spun forever on the main thread. Now the
    // state is explicit (on/off + remaining run length, carried across edges), a run under DashEps counts as finished,
    // and every edge has a hard iteration cap.
    // off (optional): off[i] = leave the edge into vertex i out (a clipped fan's wall side, .Midnight.cs MsFanClipPoly).
    private void DashedOutline(int n, float w, float dash, float gap, ColorRgba c, bool[]? off = null)
    {
        if (!(dash > DashEps) || !(gap > DashEps) || !float.IsFinite(dash + gap)) return;   // !(x > e) also rejects NaN
        bool on = true;
        float left = dash;   // remaining length of the current dash (on) or gap (off) run
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            if (off != null && off[i]) continue;
            float sx = _poly[2 * j], sy = _poly[2 * j + 1], ex = _poly[2 * i], ey = _poly[2 * i + 1];
            float dx = ex - sx, dy = ey - sy, len = MathF.Sqrt(dx * dx + dy * dy);
            if (!(len >= DashEps) || !float.IsFinite(len)) continue;
            dx /= len; dy /= len;
            int cap = DashCap(len, dash + gap);
            float t = 0f;
            for (int it = 0; it < cap && len - t > DashEps; it++)
            {
                float seg = MathF.Min(left, len - t);
                if (on) _r.Line(sx + dx * t, sy + dy * t, sx + dx * (t + seg), sy + dy * (t + seg), w, c, 1f);
                t += seg; left -= seg;
                if (left <= DashEps) { on = !on; left = on ? dash : gap; }
            }
        }
    }

    // Loop guards shared by every float-stepped dash / stripe loop in the painter partials: a step under DashEps px
    // counts as done, and no loop runs more than DashCap iterations (≈2 per pattern period + slack, hard-capped so a
    // huge / off-screen length can't turn into millions of Line calls or a float accumulator that stops advancing).
    private const float DashEps = 1e-3f;
    private const int DashMaxSteps = 4096;

    private static int DashCap(float len, float period)
    {
        float n = len / period * 2f + 4f;
        return n < DashMaxSteps ? (int)n : DashMaxSteps;   // NaN compares false → max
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
        // Style 5 (Barren Courtyard): lifted ROuter world m + WidthPx px ABOVE the point on screen (negative = below), so
        // "above the orb / tank circle" holds at any map rotation.
        // The text box (MinimapRaster.TextWidth × 5 cells high) is kept inside the map, so a label lifted off an edge
        // puddle never gets cut.
        if (reg.Style == 5)
        {
            float lift = reg.ROuter * _scale + K(reg.WidthPx), sc = K(reg.HalfX > 0f ? reg.HalfX : 2.2f);
            float hw = MinimapRaster.TextWidth(reg.Label!, sc) / 2f + K(2f), hh = 2.5f * sc + K(2f), ty = ly - lift;
            lx = MathF.Min(_r.Size - hw, MathF.Max(hw, lx)); ty = MathF.Min(_r.Size - hh, MathF.Max(hh, ty));
            _r.Text(reg.Label!, lx, ty, sc, MechanicCalloutData.SlotColor(reg.Color), outline: true);
            return;
        }
        // Style 6 (Barren near/far order digit inside the crystal, approved barren-nearfar-label.html A): centred, NO dark
        // rim (a dark digit on a white crystal would turn into a blob), +0.5 px like the numbered markers (DrawMarker).
        if (reg.Style == 6)
        {
            _r.Text(reg.Label!, lx, ly + K(0.5f), K(reg.HalfX > 0f ? reg.HalfX : 2.2f), MechanicCalloutData.SlotColor(reg.Color), outline: false);
            return;
        }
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
