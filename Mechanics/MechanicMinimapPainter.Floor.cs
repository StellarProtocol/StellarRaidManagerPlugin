using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Raid floor-grid cell styles (floor damage, Phase Mapping danger tiles, Preset Return pressed tiles) and the Preset
// Return crystal glyph — split out of MechanicMinimapPainter.cs (500-line cap); dispatch stays in DrawRegion there.
internal sealed partial class MechanicMinimapPainter
{
    // Raid floor damage (Floor.cs): cracked = amber fill with diagonal crack hatching; destroyed = near-black fill with
    // an X outline. Drawn before the mechanic regions, so Phase / Preset cells stay on top. Style 3 = Phase Mapping
    // danger tile (PhaseMapping.cs), drawn after floor damage.
    private static readonly ColorRgba CrackC = Rgba(245, 158, 11, 1f), HoleC = Rgba(8, 8, 10, 1f), HoleEdge = Rgba(120, 120, 130, 1f);

    private void DrawFloorCell(int style, float ax, float ay, float bx, float by, string? label)
    {
        float x0 = MathF.Min(ax, bx), y0 = MathF.Min(ay, by), x1 = MathF.Max(ax, bx), y1 = MathF.Max(ay, by);
        if (style == 3)
        {
            // Phase Mapping DANGER tile: strong red fill + 45° hazard stripes + heavy red outline (no-go).
            var red = MechanicCalloutData.SlotColor(3);
            _r.FillRect(x0, y0, x1, y1, red, 0.35f);
            float h = y1 - y0;
            float step = K(9f), i1 = K(1f);
            // 0 / NaN step or a NaN / ∞ cell would loop forever (MechanicMinimapPainter.Twilight.cs loop guards).
            int cap = step > DashEps && float.IsFinite(x1 - x0 + h) ? DashCap(x1 - x0 + h, step) : 0;
            int it = 0;
            for (float sx = x0 - h; sx < x1 && it < cap; sx += step, it++)
            {
                // stripe from (sx, y1) to (sx + h, y0), clipped to the cell by its x range
                float ax0 = sx, ay0 = y1, ax1 = sx + h, ay1 = y0;
                if (ax0 < x0) { ay0 -= x0 - ax0; ax0 = x0; }
                if (ax1 > x1) { ay1 += ax1 - x1; ax1 = x1; }
                if (ax1 > ax0) _r.Line(ax0, ay0, ax1, ay1, K(2f), red, 0.75f);
            }
            _r.StrokeRect(x0 + i1, y0 + i1, x1 - i1, y1 - i1, K(2.5f), red, 1f);
            return;
        }
        if (style == 4) { DrawPressedCell(x0, y0, x1, y1, label); return; }
        float lw = K(1.5f);
        if (style == 1)
        {
            _r.FillRect(x0, y0, x1, y1, CrackC, 0.28f);
            float w = x1 - x0, h = y1 - y0;
            // Three jagged crack strokes across the cell.
            _r.Line(x0 + w * 0.10f, y0 + h * 0.20f, x0 + w * 0.45f, y0 + h * 0.55f, lw, CrackC, 0.95f);
            _r.Line(x0 + w * 0.45f, y0 + h * 0.55f, x0 + w * 0.35f, y0 + h * 0.90f, lw, CrackC, 0.95f);
            _r.Line(x0 + w * 0.45f, y0 + h * 0.55f, x0 + w * 0.85f, y0 + h * 0.35f, lw, CrackC, 0.95f);
            _r.Line(x0 + w * 0.85f, y0 + h * 0.35f, x0 + w * 0.95f, y0 + h * 0.75f, lw, CrackC, 0.95f);
            _r.StrokeRect(x0, y0, x1, y1, lw, CrackC, 0.9f);
            return;
        }
        float i3 = K(3f);
        _r.FillRect(x0, y0, x1, y1, HoleC, 0.78f);
        _r.Line(x0 + i3, y0 + i3, x1 - i3, y1 - i3, K(2f), HoleEdge, 0.9f);
        _r.Line(x1 - i3, y0 + i3, x0 + i3, y1 - i3, K(2f), HoleEdge, 0.9f);
        _r.StrokeRect(x0, y0, x1, y1, lw, HoleEdge, 0.9f);
    }

    // Preset Return crystals (Crystals.cs). Colours avoid the raid's other meanings: 1F/2F/3F cells are palette yellow /
    // GREEN / violet, danger is red, cracked amber, destroyed near-black — so "pressed" is a NEUTRAL slate tint with a
    // pale-mint check in the cell's top-right corner (clear of the centred "1F" label, which stays readable when the
    // pressed tile is also a Preset Return target: the overlay is drawn after it, light enough to keep its colour).
    // Crystal glyph = pale-cyan diamond with a white outline (circles = players, triangles = monsters); dimmed once
    // pressed while it is still present. Cyan is fine here: an object, not a player highlight (palette rule).
    private static readonly ColorRgba PressedC = Rgba(148, 163, 184, 1f), CheckC = Rgba(187, 247, 208, 1f),
                                      CrystalC = Rgba(165, 243, 252, 1f), Shadow = Rgba(10, 10, 12, 1f);

    private void DrawPressedCell(float x0, float y0, float x1, float y1, string? order)
    {
        _r.FillRect(x0, y0, x1, y1, PressedC, 0.22f);
        float i2 = K(2f);
        _r.StrokeRect(x0 + i2, y0 + i2, x1 - i2, y1 - i2, K(1.5f), PressedC, 0.85f);
        // ✓ in the top-right corner: short stroke down-right, long stroke up-right; dark under-stroke for contrast.
        float s = K(5f), cx = x1 - K(11f), cy = y0 + K(10f);
        float ax = cx - s, ay = cy, bx = cx - s * 0.3f, by = cy + s * 0.75f, ex = cx + s, ey = cy - s * 0.9f;
        _r.Line(ax, ay, bx, by, K(4f), Shadow, 0.7f); _r.Line(bx, by, ex, ey, K(4f), Shadow, 0.7f);
        _r.Line(ax, ay, bx, by, K(2.2f), CheckC, 1f); _r.Line(bx, by, ex, ey, K(2.2f), CheckC, 1f);
        if (string.IsNullOrEmpty(order)) return;
        // Press order "#N" on the check's row, just left of it (3 px gap): top band of the tile, so it never touches
        // the crystal glyph or the "1F" label (both centred in the cell). Text scale 2.5 (12.5 px tall at base) —
        // MinimapRaster.TextWidth gives its right edge exactly (tracks the 5×7 font).
        float ts = K(2.5f), w = MinimapRaster.TextWidth(order!, ts);
        _r.Text(order, ax - K(3f) - w / 2f, cy, ts, CheckC, outline: true);
    }

    private void DrawCrystal(in MinimapRegion reg)
    {
        var (x, y) = P(reg.X, reg.Z);
        float hw = K(5f), hh = K(7.5f), a = reg.Style == 1 ? 0.35f : 1f;
        _r.FillTriangle(x, y - hh - K(1.5f), x + hw + K(1.5f), y, x - hw - K(1.5f), y, White, a * 0.9f);   // outline
        _r.FillTriangle(x, y + hh + K(1.5f), x + hw + K(1.5f), y, x - hw - K(1.5f), y, White, a * 0.9f);
        _r.FillTriangle(x, y - hh, x + hw, y, x - hw, y, CrystalC, a);
        _r.FillTriangle(x, y + hh, x + hw, y, x - hw, y, CrystalC, a);
        _r.Line(x - hw * 0.5f, y, x + hw * 0.5f, y, K(1f), White, a * 0.8f);                             // facet
    }
}
