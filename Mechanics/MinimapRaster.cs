using System;
using System.Runtime.InteropServices;
using Stellar.Abstractions.Domain;
using UnityEngine;

namespace Stellar.RaidManager;

/// <summary>
/// Tiny CPU rasteriser into a plugin-owned RGBA32 <see cref="Texture2D"/>, shown through the framework's
/// <c>GameTextureElement</c> (which binds any boxed <c>UnityEngine.Texture</c> onto a RawImage — no framework change).
/// Coordinates are canvas-style (x right, y DOWN, pixel centres at +0.5); rows are flipped on write because a
/// Texture2D's row 0 is the bottom. Shapes are anti-aliased by 1-px distance coverage and source-over blended.
/// <para>Upload is allocation-free: the pixel buffer is a managed byte[] PINNED for the raster's lifetime and handed
/// to <c>Texture2D.LoadRawTextureData(IntPtr, int)</c> (dump.cs 1062399) — SetPixels32(Color32[]) would marshal a new
/// IL2CPP array every upload. A second buffer caches the static base layer (arena outline) so a redraw is one
/// BlockCopy plus the dynamic shapes.</para>
/// </summary>
internal sealed class MinimapRaster : IDisposable
{
    public readonly int Size;
    private readonly byte[] _px, _base;
    private GCHandle _pin;
    private Texture2D? _tex;

    public MinimapRaster(int size)
    {
        Size = size;
        _px = new byte[size * size * 4];
        _base = new byte[_px.Length];
        _pin = GCHandle.Alloc(_px, GCHandleType.Pinned);
    }

    // Boxed texture for GameTextureElement (created lazily on the main thread at first upload).
    public object? Texture => _tex;

    public void Upload()
    {
        _tex ??= new Texture2D(Size, Size, TextureFormat.RGBA32, false)
            { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        _tex.LoadRawTextureData(_pin.AddrOfPinnedObject(), _px.Length);
        _tex.Apply(false);
    }

    public void SaveBase()    => Buffer.BlockCopy(_px, 0, _base, 0, _px.Length);
    public void RestoreBase() => Buffer.BlockCopy(_base, 0, _px, 0, _px.Length);
    public void Clear()       => Array.Clear(_px, 0, _px.Length);

    public void Dispose()
    {
        if (_tex != null) { UnityEngine.Object.Destroy(_tex); _tex = null; }
        if (_pin.IsAllocated) _pin.Free();
    }

    // ── Pixel blend ──────────────────────────────────────────────────────────────────────────────────────────
    private void Blend(int x, int y, ColorRgba c, float a)
    {
        if (a <= 0f || (uint)x >= (uint)Size || (uint)y >= (uint)Size) return;
        if (a > 1f) a = 1f;
        int i = ((Size - 1 - y) * Size + x) * 4;
        float da = _px[i + 3] / 255f, oa = a + da * (1f - a);
        if (oa <= 0f) return;
        _px[i]     = (byte)((c.R * 255f * a + _px[i]     * da * (1f - a)) / oa);
        _px[i + 1] = (byte)((c.G * 255f * a + _px[i + 1] * da * (1f - a)) / oa);
        _px[i + 2] = (byte)((c.B * 255f * a + _px[i + 2] * da * (1f - a)) / oa);
        _px[i + 3] = (byte)(oa * 255f);
    }

    // One canvas pixel (x right, y DOWN) — the painter's game-map layer, which samples its own colour per pixel.
    public void BlendPixel(int x, int y, ColorRgba c, float a) => Blend(x, y, c, a);

    private static float Cov(float v) => v <= 0f ? 0f : v >= 1f ? 1f : v;

    private void Bounds(float x0, float y0, float x1, float y1, out int ax, out int ay, out int bx, out int by)
    {
        ax = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, x1))); ay = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, y1)));
        bx = Math.Min(Size - 1, (int)MathF.Ceiling(MathF.Max(x0, x1))); by = Math.Min(Size - 1, (int)MathF.Ceiling(MathF.Max(y0, y1)));
    }

    // ── Primitives ───────────────────────────────────────────────────────────────────────────────────────────
    public void FillRect(float x0, float y0, float x1, float y1, ColorRgba c, float a)
    {
        Bounds(x0, y0, x1, y1, out int ax, out int ay, out int bx, out int by);
        float lx = MathF.Min(x0, x1), hx = MathF.Max(x0, x1), ly = MathF.Min(y0, y1), hy = MathF.Max(y0, y1);
        for (int y = ay; y <= by; y++)
        {
            float cy = Cov(MathF.Min(y + 1f, hy) - MathF.Max(y, ly));
            if (cy <= 0f) continue;
            for (int x = ax; x <= bx; x++)
                Blend(x, y, c, a * cy * Cov(MathF.Min(x + 1f, hx) - MathF.Max(x, lx)));
        }
    }

    public void StrokeRect(float x0, float y0, float x1, float y1, float w, ColorRgba c, float a)
    {
        Line(x0, y0, x1, y0, w, c, a); Line(x1, y0, x1, y1, w, c, a);
        Line(x1, y1, x0, y1, w, c, a); Line(x0, y1, x0, y0, w, c, a);
    }

    public void Line(float x0, float y0, float x1, float y1, float w, ColorRgba c, float a)
    {
        float h = w / 2f + 1f;
        Bounds(MathF.Min(x0, x1) - h, MathF.Min(y0, y1) - h, MathF.Max(x0, x1) + h, MathF.Max(y0, y1) + h,
               out int ax, out int ay, out int bx, out int by);
        float dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy;
        for (int y = ay; y <= by; y++)
            for (int x = ax; x <= bx; x++)
            {
                float px = x + 0.5f - x0, py = y + 0.5f - y0;
                float t = len2 > 0f ? Math.Clamp((px * dx + py * dy) / len2, 0f, 1f) : 0f;
                float ex = px - t * dx, ey = py - t * dy;
                Blend(x, y, c, a * Cov(w / 2f + 0.5f - MathF.Sqrt(ex * ex + ey * ey)));
            }
    }

    // Filled disc / annulus / circle outline, all by distance-from-centre coverage.
    public void FillCircle(float cx, float cy, float r, ColorRgba c, float a) => FillAnnulus(cx, cy, -1f, r, c, a);

    public void FillAnnulus(float cx, float cy, float rIn, float rOut, ColorRgba c, float a)
    {
        Bounds(cx - rOut - 1, cy - rOut - 1, cx + rOut + 1, cy + rOut + 1, out int ax, out int ay, out int bx, out int by);
        for (int y = ay; y <= by; y++)
            for (int x = ax; x <= bx; x++)
            {
                float ddx = x + 0.5f - cx, ddy = y + 0.5f - cy, d = MathF.Sqrt(ddx * ddx + ddy * ddy);
                float cov = Cov(rOut + 0.5f - d);
                if (rIn >= 0f) cov = MathF.Min(cov, Cov(d - rIn + 0.5f));
                Blend(x, y, c, a * cov);
            }
    }

    public void StrokeCircle(float cx, float cy, float r, float w, ColorRgba c, float a)
        => FillAnnulus(cx, cy, r - w / 2f, r + w / 2f, c, a);

    // Filled triangle (edge-function test on pixel centres, 4× supersampled for soft edges).
    public void FillTriangle(float x0, float y0, float x1, float y1, float x2, float y2, ColorRgba c, float a)
    {
        Bounds(MathF.Min(x0, MathF.Min(x1, x2)), MathF.Min(y0, MathF.Min(y1, y2)),
               MathF.Max(x0, MathF.Max(x1, x2)), MathF.Max(y0, MathF.Max(y1, y2)), out int ax, out int ay, out int bx, out int by);
        float area = (x1 - x0) * (y2 - y0) - (y1 - y0) * (x2 - x0);
        if (MathF.Abs(area) < 1e-4f) return;
        for (int y = ay; y <= by; y++)
            for (int x = ax; x <= bx; x++)
            {
                int hits = 0;
                for (int s = 0; s < 4; s++)
                {
                    float px = x + 0.25f + 0.5f * (s & 1), py = y + 0.25f + 0.5f * (s >> 1);
                    float w0 = (x1 - x0) * (py - y0) - (y1 - y0) * (px - x0);
                    float w1 = (x2 - x1) * (py - y1) - (y2 - y1) * (px - x1);
                    float w2 = (x0 - x2) * (py - y2) - (y0 - y2) * (px - x2);
                    if (area > 0 ? (w0 >= 0 && w1 >= 0 && w2 >= 0) : (w0 <= 0 && w1 <= 0 && w2 <= 0)) hits++;
                }
                Blend(x, y, c, a * hits / 4f);
            }
    }

    // Filled polygon (sectors, half-plane clips) — even-odd scanline fill: per pixel row, the edge crossings at the
    // row centre are sorted and the spans between pairs filled, with fractional coverage on the span ends (the
    // caller strokes the outline with AA lines). `xy` = pixel x,y pairs; `n` = point count. Scratch is reused.
    private float[] _xs = new float[64];

    public void FillPolygon(float[] xy, int n, ColorRgba c, float a)
    {
        if (n < 3) return;
        float minY = float.MaxValue, maxY = float.MinValue;
        for (int i = 0; i < n; i++) { minY = MathF.Min(minY, xy[2 * i + 1]); maxY = MathF.Max(maxY, xy[2 * i + 1]); }
        int y0 = Math.Max(0, (int)MathF.Floor(minY)), y1 = Math.Min(Size - 1, (int)MathF.Ceiling(maxY));
        if (_xs.Length < n) _xs = new float[n * 2];
        for (int y = y0; y <= y1; y++)
        {
            float yc = y + 0.5f;
            int k = 0;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                float ay = xy[2 * i + 1], by = xy[2 * j + 1];
                if ((ay > yc) == (by > yc)) continue;
                float ax = xy[2 * i], bx = xy[2 * j];
                _xs[k++] = ax + (yc - ay) / (by - ay) * (bx - ax);
            }
            Array.Sort(_xs, 0, k);
            for (int s = 0; s + 1 < k; s += 2)
            {
                float l = _xs[s], r = _xs[s + 1];
                int xa = Math.Max(0, (int)MathF.Floor(l)), xb = Math.Min(Size - 1, (int)MathF.Ceiling(r));
                for (int x = xa; x <= xb; x++)
                    Blend(x, y, c, a * Cov(MathF.Min(x + 1f, r) - MathF.Max(x, l)));
            }
        }
    }

    // ── 5×7 bitmap font: digits, A–Z, '?' / '#' / '+' / '-' / '°' / '~' / '.' / '/' / '·' / space (region labels "1F".."3F", markers 1..6,
    // map words, Rune Wheel pills). Replaced the 3×5 font (approved prototype rm-wheel-pill-font.html, middle column, user
    // 2026-12-16) on EVERY minimap. Callers keep passing the OLD 3×5 cell size as `scale` — the 5×7 cell is scale × 5/7, so
    // every label keeps its visual height (7 × cell = 5 × scale). Glyphs are row-major strings, 5 cols × 7 rows.
    // PIXEL-SNAPPED: the text origin is rounded to whole pixels and every cell edge is origin + round(index × cell), so
    // adjacent cells share an edge exactly — fractional cells no longer leave soft AA seams inside the strokes (the 3×5
    // font's fuzzy look at 1.3–2 px cells). With `outline` a dark rim (cell/4 rounded, ≥ 1 px) is drawn first so light
    // text stays legible on any fill.
    private const int GCols = 5, GRows = 7, GAdvance = GCols + 1;   // 1 blank column between glyphs
    private const float GCellPerScale = 5f / 7f;

    private static readonly string[] Glyphs =
    {
        "01110100011001110101110011000101110", "00100011000010000100001000010001110", "01110100010000100010001000100011111",   // 0 1 2
        "11110000010000101110000010000111110", "00010001100101010010111110001000010", "11111100001111000001000011000101110",   // 3 4 5
        "00110010001000011110100011000101110", "11111000010001000100010000100001000", "01110100011000101110100011000101110",   // 6 7 8
        "01110100011000101111000010001001100",                                                                                       // 9
    };
    private const string GlyphQ = "01110100010000100010001000000000100",
                         GlyphHash = "01010010101111101010111110101001010";   // '#' = raid crystal press order "#N"

    // Capital letters A–Z (Twilight's Edge map words: "BREACH", "SAFE", ring names, the Rune Wheel dial). Lower case draws
    // as upper case (like 'f' always did); space = a blank cell. Latin only, so every map/dial word is English in all
    // languages. A C E F K O P R S T W come from the prototype; the rest are classic 5×7 LCD shapes.
    private static readonly string[] Letters =
    {
        "01110100011000111111100011000110001", "11110100011000111110100011000111110", "01110100011000010000100001000101110",   // A B C
        "11100100101000110001100011001011100", "11111100001000011110100001000011111", "11111100001000011110100001000010000",   // D E F
        "01110100011000010111100011000101111", "10001100011000111111100011000110001", "01110001000010000100001000010001110",   // G H I
        "00111000100001000010000101001001100", "10001100101010011000101001001010001", "10000100001000010000100001000011111",   // J K L
        "10001110111010110101100011000110001", "10001100011100110101100111000110001", "01110100011000110001100011000101110",   // M N O
        "11110100011000111110100001000010000", "01110100011000110001101011001001101", "11110100011000111110101001001010001",   // P Q R
        "01111100001000001110000010000111110", "11111001000010000100001000010000100", "10001100011000110001100011000101110",   // S T U
        "10001100011000110001100010101000100", "10001100011000110101101011010101010", "10001100010101000100010101000110001",   // V W X
        "10001100011000101010001000010000100", "11111000010001000100010001000011111",                                          // Y Z
    };
    private const string GlyphSpace = "00000000000000000000000000000000000";
    // Rune Wheel map pills ("+12°", "-34°", "CW ~3S"): plus, ASCII minus, degree (top-left ring), tilde.
    private const string GlyphPlus  = "00000001000010011111001000010000000", GlyphMinus = "00000000000000011111000000000000000",
                         GlyphDeg   = "01100100101001001100000000000000000", GlyphTilde = "00000000000100010101000100000000000";
    // Midnight Sun map countdowns ("TANK 2.6", "STAND 2.1"): a 2×2 period on the baseline.
    private const string GlyphDot = "00000000000000000000000000110001100";
    // Barren Courtyard map labels ("STACK 3/5 · 3.1", "ALL 5 · 3/5", "1 · 3.1"): a slash and a 2×2 middle dot (rows 2–3).
    private const string GlyphSlash = "00001" + "00010" + "00010" + "00100" + "01000" + "01000" + "10000",
                         GlyphMid   = "00000" + "00000" + "01100" + "01100" + "00000" + "00000" + "00000",
                         GlyphBang  = "00100" + "00100" + "00100" + "00100" + "00100" + "00000" + "00100";   // Cavern Zero: locked teammate

    private static string? Glyph(char ch) =>
        ch >= '0' && ch <= '9' ? Glyphs[ch - '0'] : ch == '?' ? GlyphQ : ch == '#' ? GlyphHash : ch == ' ' ? GlyphSpace
        : ch == '+' ? GlyphPlus : ch == '-' ? GlyphMinus : ch == '°' ? GlyphDeg : ch == '~' ? GlyphTilde : ch == '.' ? GlyphDot
        : ch == '/' ? GlyphSlash : ch == '·' ? GlyphMid : ch == '!' ? GlyphBang
        : ch >= 'A' && ch <= 'Z' ? Letters[ch - 'A'] : ch >= 'a' && ch <= 'z' ? Letters[ch - 'a'] : null;

    // Round half up (JS Math.round, as the prototype) — MathF.Round's banker's rounding would make .5 edges alternate.
    private static float Snap(float v) => MathF.Floor(v + 0.5f);

    // Raster width in px of `text` at `scale` (old 3×5 cell size): glyphs × 6 − 1 cells of scale × 5/7. Callers that
    // size a box around a label (Rune Wheel pills, the "#N" press order) use this so they track the font.
    public static float TextWidth(string text, float scale)
    {
        int n = 0;
        foreach (char ch in text) if (Glyph(ch) != null) n++;
        return n == 0 ? 0f : (n * GAdvance - 1) * scale * GCellPerScale;
    }

    public void Digits(string text, float cx, float cy, float scale, ColorRgba c) => Text(text, cx, cy, scale, c, outline: true);

    public void Text(string text, float cx, float cy, float scale, ColorRgba c, bool outline)
    {
        float w = TextWidth(text, scale);
        if (w <= 0f || !(scale > 0f) || !float.IsFinite(cx) || !float.IsFinite(cy)) return;
        float cell = scale * GCellPerScale;
        float x0 = Snap(cx - w / 2f), y0 = Snap(cy - GRows * cell / 2f), rim = MathF.Max(1f, Snap(cell / 4f));
        var dark = new ColorRgba(0f, 0f, 0f, 1f);
        for (int pass = outline ? 0 : 1; pass < 2; pass++)
        {
            int k = 0;
            foreach (char ch in text)
            {
                string? g = Glyph(ch);
                if (g == null) continue;
                for (int r = 0; r < GRows; r++)
                {
                    // Shared integer edges: row r spans [y0 + round(r·cell), y0 + round((r+1)·cell)), ≥ 1 px.
                    float gy0 = y0 + Snap(r * cell), gy1 = MathF.Max(y0 + Snap((r + 1) * cell), gy0 + 1f);
                    for (int col = 0; col < GCols; col++)
                    {
                        if (g[r * GCols + col] != '1') continue;
                        int gc = k * GAdvance + col;
                        float gx0 = x0 + Snap(gc * cell), gx1 = MathF.Max(x0 + Snap((gc + 1) * cell), gx0 + 1f);
                        if (pass == 0) FillRect(gx0 - rim, gy0 - rim, gx1 + rim, gy1 + rim, dark, 0.85f);
                        else           FillRect(gx0, gy0, gx1, gy1, c, 1f);
                    }
                }
                k++;
            }
        }
    }
}
