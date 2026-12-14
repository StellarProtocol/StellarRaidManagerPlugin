using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// The Rune Wheel close-up DIAL (approved prototype raidmanager-twilights-edge-p1.html §5, 240-unit viewBox, drawn at the
// panel's exact pixel size — px = units × size/240). Static layer (baked once, restored per paint): dark backdrop, the
// three ring tracks (inner r 42 / middle 76 / outer 110, 20 wide, teal) with a dashed centre line each, "N" at the top.
// Live layer, north up, bearing = yaw clockwise from north:
//   • each ring's TARGET-rune marker at  ring yaw − that ring's solved offset vs the inner ring (user correction
//     2026-12-14): an aligned wheel shows all three markers on ONE spoke, the way the runes line up in game; a ring that
//     is off sits visibly rotated away from the inner ring's spoke.
//   • a faint spoke from the centre through the inner (reference) marker = the target line; a dashed green diamond where
//     each other ring's marker must go (on that spoke) and an amber arc for the error.
//   • markers = filled diamonds with the rune number: green for the reference and for aligned rings, teal otherwise.
//   • centre: "RUNE n", or "ALIGNED" (green, larger). Words use the 3×5 raster font (Latin capitals; English fallback).
// Painted only when the tracker's Wheel.Version moved (≤ 5 Hz) and the panel is on screen.
internal sealed class MechanicWheelPainter : IDisposable
{
    private static readonly ColorRgba Back = C(10, 12, 14), Track = C(95, 211, 200), Grey = C(138, 148, 156),
                                      Green = C(95, 211, 141), Teal = C(95, 211, 200), Amber = C(255, 204, 115),
                                      Ink = C(13, 26, 26), Light = C(230, 239, 238);
    private static readonly float[] RingR = { 42f, 76f, 110f };

    private readonly MinimapRaster _r;
    private readonly float _s;            // px per viewBox unit
    private bool _baked;

    public MechanicWheelPainter(int size) { _r = new MinimapRaster(size); _s = size / 240f; }

    public object? Texture => _r.Texture;
    public void Dispose() => _r.Dispose();

    private static ColorRgba C(int r, int g, int b) => new(r / 255f, g / 255f, b / 255f, 1f);
    private float U(float units) => units * _s;

    private void Bake()
    {
        _r.Clear();
        float sz = _r.Size, c = sz / 2f;
        _r.FillRect(0, 0, sz, sz, Back, 0.55f);
        foreach (float rr in RingR)
        {
            _r.FillAnnulus(c, c, U(rr - 10f), U(rr + 10f), Track, 0.20f);
            int n = Math.Max(24, (int)(MathF.PI * 2f * U(rr) / U(7f)));   // "2 5" dashes ≈ every 7 units
            for (int k = 0; k < n; k++)
            {
                float a0 = MathF.PI * 2f * k / n, a1 = a0 + MathF.PI * 2f / n * (2f / 7f);
                _r.Line(c + MathF.Sin(a0) * U(rr), c - MathF.Cos(a0) * U(rr), c + MathF.Sin(a1) * U(rr), c - MathF.Cos(a1) * U(rr),
                        MathF.Max(1f, U(1f)), Track, 0.4f);
            }
        }
        _r.Text("N", c, U(6f), MathF.Max(1f, U(1.8f)), Grey, outline: false);
        _r.SaveBase();
        _baked = true;
    }

    /// <summary>Paints `w` (runeText / alignedText = the centre words, already resolved to drawable text).</summary>
    public void Paint(TeWheelView w, string runeText, string alignedText)
    {
        if (!_baked) Bake(); else _r.RestoreBase();
        float c = _r.Size / 2f;
        bool done = w.Done || w.Aligned;
        if (w.Rune != 0 && w.HasYaw[0])
        {
            float spoke = w.Yaw[0];
            // Faint target spoke through the inner marker, out to the outer track.
            _r.Line(c, c, c + MathF.Sin(Rad(spoke)) * U(122f), c - MathF.Cos(Rad(spoke)) * U(122f), MathF.Max(1f, U(1.5f)), Green, 0.35f);
            for (int ring = 1; ring < 3; ring++)
            {
                if (!w.HasYaw[ring]) continue;
                bool ok = done || MathF.Abs(w.Err[ring]) <= MechanicCalloutTracker.TeAlignTolDeg;
                if (ok) continue;
                // The marker sits at spoke + error (yaw − offset = inner yaw + error): the arc spans exactly the error.
                Arc(c, U(RingR[ring]), spoke, spoke + w.Err[ring], Amber);
                DashedDiamond(c + MathF.Sin(Rad(spoke)) * U(RingR[ring]), c - MathF.Cos(Rad(spoke)) * U(RingR[ring]), Green);
            }
            for (int ring = 0; ring < 3; ring++)
            {
                if (!w.HasYaw[ring]) continue;
                float at = w.Yaw[ring] - TeWheelView.Offset(w.Rune, ring);
                bool green = ring == 0 || done || MathF.Abs(w.Err[ring]) <= MechanicCalloutTracker.TeAlignTolDeg;
                Diamond(c + MathF.Sin(Rad(at)) * U(RingR[ring]), c - MathF.Cos(Rad(at)) * U(RingR[ring]), green ? Green : Teal, w.Rune);
            }
        }
        if (done) _r.Text(alignedText, c, c, MathF.Max(1f, U(3f)), Green, outline: false);
        else if (runeText.Length > 0) _r.Text(runeText, c, c, MathF.Max(1f, U(2.1f)), Light, outline: false);
        _r.Upload();
    }

    private static float Rad(float deg) => deg * MathF.PI / 180f;

    // Arc on radius r from bearing a0 to a1 (degrees, the short way the error spans), 4 units wide, alpha 0.8.
    private void Arc(float c, float r, float a0, float a1, ColorRgba col)
    {
        int n = Math.Max(4, (int)(MathF.Abs(a1 - a0) / 4f));
        for (int k = 0; k < n; k++)
        {
            float t0 = Rad(a0 + (a1 - a0) * k / n), t1 = Rad(a0 + (a1 - a0) * (k + 1) / n);
            _r.Line(c + MathF.Sin(t0) * r, c - MathF.Cos(t0) * r, c + MathF.Sin(t1) * r, c - MathF.Cos(t1) * r, U(4f), col, 0.8f);
        }
    }

    private readonly float[] _d = new float[8];

    // 15-unit square rotated 45° (half-diagonal 10.6), dark outline, rune digit inside.
    private void Diamond(float x, float y, ColorRgba fill, int rune)
    {
        float h = U(10.6f);
        _d[0] = x; _d[1] = y - h; _d[2] = x + h; _d[3] = y; _d[4] = x; _d[5] = y + h; _d[6] = x - h; _d[7] = y;
        _r.FillPolygon(_d, 4, fill, 1f);
        for (int i = 0, j = 3; i < 4; j = i++) _r.Line(_d[2 * j], _d[2 * j + 1], _d[2 * i], _d[2 * i + 1], MathF.Max(1f, U(1.2f)), Ink, 1f);
        _r.Text(rune == 4 ? "4" : "1", x, y, MathF.Max(1f, U(2f)), Ink, outline: false);
    }

    // Target slot: 14-unit square rotated 45° (half-diagonal 9.9), dashed "3 2" green outline.
    private void DashedDiamond(float x, float y, ColorRgba col)
    {
        float h = U(9.9f), dash = U(3f), gap = U(2f), w = MathF.Max(1f, U(1.6f));
        _d[0] = x; _d[1] = y - h; _d[2] = x + h; _d[3] = y; _d[4] = x; _d[5] = y + h; _d[6] = x - h; _d[7] = y;
        for (int i = 0, j = 3; i < 4; j = i++)
        {
            float sx = _d[2 * j], sy = _d[2 * j + 1], dx = _d[2 * i] - sx, dy = _d[2 * i + 1] - sy, len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3f) continue;
            dx /= len; dy /= len;
            for (float t = 0f; t < len; t += dash + gap)
            {
                float t1 = MathF.Min(len, t + dash);
                _r.Line(sx + dx * t, sy + dy * t, sx + dx * t1, sy + dy * t1, w, col, 1f);
            }
        }
    }
}
