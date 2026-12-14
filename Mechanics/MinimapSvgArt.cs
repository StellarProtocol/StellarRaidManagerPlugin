using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Tiny SVG-subset rasteriser for minimap pictograms (moved out of MinimapPropIcons so other pre-drawn icon sets can
// share it). Art is authored on a square grid of `units` art units (the prop icons use 24) with (0,0) top-left;
// Compile turns it into fill/stroke ops once, Render draws the ops at an exact pixel diameter (4×4 supersampled) —
// the house rule "pre-draw icons per size, never scale one down".
//
// Subset: <path d> with absolute M/L/Q/C/A/Z, <rect x y width height rx>, <circle cx cy r>; fill (#rrggbb / rgba() /
// none, default black — an open line path has no area so draws nothing), stroke + stroke-width. Fills use the nonzero
// rule; a stroke is the union of one quad per segment + a disc at every vertex (= round joins and caps).
internal static class MinimapSvgArt
{
    internal sealed class Op { public ColorRgba C; public readonly List<float[]> Polys = new(); }   // nonzero union, art units

    private static readonly Regex ElemRx = new(@"<(path|rect|circle)\s([^>]*?)/>", RegexOptions.Singleline);
    private static readonly Regex AttrRx = new(@"([\w-]+)=""([^""]*)""");
    private const int SS = 4;                     // supersampling per axis

    /// <summary>Parses one art string (any number of elements) into its ops, in paint order.</summary>
    public static List<Op> Compile(string art)
    {
        var ops = new List<Op>();
        foreach (Match m in ElemRx.Matches(art))
        {
            var at = new Dictionary<string, string>();
            foreach (Match a in AttrRx.Matches(m.Groups[2].Value)) at[a.Groups[1].Value] = a.Groups[2].Value;
            var subs = Geometry(m.Groups[1].Value, at);
            string fill = at.TryGetValue("fill", out var f) ? f : "#000000";
            if (fill != "none")
            {
                var op = new Op { C = ParseColor(fill) };
                foreach (var s in subs) if (s.Pts.Count >= 6) op.Polys.Add(s.Pts.ToArray());   // ≥ 3 points
                if (op.Polys.Count > 0) ops.Add(op);
            }
            if (at.TryGetValue("stroke", out var st) && st != "none")
            {
                float w = at.TryGetValue("stroke-width", out var sw) ? Num(sw) : 1f;
                var op = new Op { C = ParseColor(st) };
                foreach (var s in subs) StrokePolys(s.Pts, s.Closed, w / 2f, op.Polys);
                ops.Add(op);
            }
        }
        return ops;
    }
    private sealed class Sub { public readonly List<float> Pts = new(); public bool Closed; }

    private static List<Sub> Geometry(string tag, Dictionary<string, string> at)
    {
        var list = new List<Sub>();
        float A(string k) => at.TryGetValue(k, out var v) ? Num(v) : 0f;
        if (tag == "circle")
        {
            var s = new Sub { Closed = true };
            Arc(s.Pts, A("cx"), A("cy"), A("r"), 0f, MathF.PI * 2f, 32, includeEnd: false);
            list.Add(s);
            return list;
        }
        if (tag == "rect")
        {
            float x = A("x"), y = A("y"), w = A("width"), h = A("height"), r = MathF.Min(A("rx"), MathF.Min(w, h) / 2f);
            var s = new Sub { Closed = true };
            if (r <= 0f) { s.Pts.AddRange(new[] { x, y, x + w, y, x + w, y + h, x, y + h }); }
            else
            {
                const float H = MathF.PI / 2f;
                Arc(s.Pts, x + w - r, y + r, r, -H, 0f, 4, true);
                Arc(s.Pts, x + w - r, y + h - r, r, 0f, H, 4, true);
                Arc(s.Pts, x + r, y + h - r, r, H, 2f * H, 4, true);
                Arc(s.Pts, x + r, y + r, r, 2f * H, 3f * H, 4, true);
            }
            list.Add(s);
            return list;
        }
        // path: absolute M / L / Q / C / A / Z only (all the ART uses; A = elliptical arc, Twilight turn icons).
        var tok = Regex.Matches(at.TryGetValue("d", out var d) ? d : "", @"[MLQCAZ]|-?\d*\.?\d+");
        Sub? cur = null;
        char cmd = 'M';
        float cx = 0f, cy = 0f;
        int i = 0;
        float Next() => Num(tok[i++].Value);
        while (i < tok.Count)
        {
            string t = tok[i].Value;
            if (char.IsLetter(t[0])) { cmd = t[0]; i++; if (cmd != 'Z') continue; }
            switch (cmd)
            {
                case 'M':
                    cur = new Sub(); list.Add(cur);
                    cx = Next(); cy = Next(); cur.Pts.Add(cx); cur.Pts.Add(cy);
                    cmd = 'L';
                    break;
                case 'L':
                    cx = Next(); cy = Next(); cur!.Pts.Add(cx); cur.Pts.Add(cy);
                    break;
                case 'Q':
                {
                    float qx = Next(), qy = Next(), ex = Next(), ey = Next();
                    for (int k = 1; k <= 8; k++)
                    {
                        float u = k / 8f, v = 1f - u;
                        cur!.Pts.Add(v * v * cx + 2f * v * u * qx + u * u * ex);
                        cur.Pts.Add(v * v * cy + 2f * v * u * qy + u * u * ey);
                    }
                    cx = ex; cy = ey;
                    break;
                }
                case 'C':
                {
                    float ax = Next(), ay = Next(), bx = Next(), by = Next(), ex = Next(), ey = Next();
                    for (int k = 1; k <= 10; k++)
                    {
                        float u = k / 10f, v = 1f - u;
                        cur!.Pts.Add(v * v * v * cx + 3f * v * v * u * ax + 3f * v * u * u * bx + u * u * u * ex);
                        cur.Pts.Add(v * v * v * cy + 3f * v * v * u * ay + 3f * v * u * u * by + u * u * u * ey);
                    }
                    cx = ex; cy = ey;
                    break;
                }
                case 'A':
                {
                    float rx = Next(), ry = Next(), rot = Next(), fa = Next(), fs = Next(), ex = Next(), ey = Next();
                    ArcTo(cur!.Pts, cx, cy, rx, ry, rot, fa != 0f, fs != 0f, ex, ey);
                    cx = ex; cy = ey;
                    break;
                }
                case 'Z':
                    if (cur != null) { cur.Closed = true; cx = cur.Pts[0]; cy = cur.Pts[1]; }
                    cmd = 'M';
                    break;
            }
        }
        return list;
    }

    // SVG elliptical arc (endpoint → centre parameterisation, SVG 1.1 F.6.5) appended as 16 points, end included.
    private static void ArcTo(List<float> pts, float x1, float y1, float rx, float ry, float rotDeg, bool large, bool sweep,
                              float x2, float y2)
    {
        rx = MathF.Abs(rx); ry = MathF.Abs(ry);
        if (rx < 1e-4f || ry < 1e-4f) { pts.Add(x2); pts.Add(y2); return; }
        float phi = rotDeg * MathF.PI / 180f, cp = MathF.Cos(phi), sp = MathF.Sin(phi);
        float hx = (x1 - x2) / 2f, hy = (y1 - y2) / 2f;
        float x1p = cp * hx + sp * hy, y1p = -sp * hx + cp * hy;
        float lam = x1p * x1p / (rx * rx) + y1p * y1p / (ry * ry);
        if (lam > 1f) { float s = MathF.Sqrt(lam); rx *= s; ry *= s; }
        float num = rx * rx * ry * ry - rx * rx * y1p * y1p - ry * ry * x1p * x1p;
        float den = rx * rx * y1p * y1p + ry * ry * x1p * x1p;
        float coef = (large == sweep ? -1f : 1f) * MathF.Sqrt(MathF.Max(0f, den > 0f ? num / den : 0f));
        float cxp = coef * rx * y1p / ry, cyp = -coef * ry * x1p / rx;
        float ccx = cp * cxp - sp * cyp + (x1 + x2) / 2f, ccy = sp * cxp + cp * cyp + (y1 + y2) / 2f;
        static float Ang(float ux, float uy, float vx, float vy) => MathF.Atan2(ux * vy - uy * vx, ux * vx + uy * vy);
        float ux = (x1p - cxp) / rx, uy = (y1p - cyp) / ry, vx = (-x1p - cxp) / rx, vy = (-y1p - cyp) / ry;
        float t1 = Ang(1f, 0f, ux, uy), dt = Ang(ux, uy, vx, vy);
        if (!sweep && dt > 0f) dt -= 2f * MathF.PI;
        else if (sweep && dt < 0f) dt += 2f * MathF.PI;
        const int n = 16;
        for (int k = 1; k <= n; k++)
        {
            float t = t1 + dt * k / n, ct = MathF.Cos(t), st = MathF.Sin(t);
            pts.Add(ccx + rx * ct * cp - ry * st * sp);
            pts.Add(ccy + rx * ct * sp + ry * st * cp);
        }
    }

    private static void Arc(List<float> pts, float cx, float cy, float r, float a0, float a1, int steps, bool includeEnd)
    {
        int n = includeEnd ? steps + 1 : steps;
        for (int k = 0; k < n; k++)
        {
            float a = a0 + (a1 - a0) * k / steps;
            pts.Add(cx + MathF.Cos(a) * r); pts.Add(cy + MathF.Sin(a) * r);
        }
    }

    // One quad per segment + a disc per vertex, each re-oriented to the same winding so the nonzero union never cancels.
    private static void StrokePolys(List<float> p, bool closed, float hw, List<float[]> outPolys)
    {
        int n = p.Count / 2;
        int segs = closed ? n : n - 1;
        for (int k = 0; k < segs; k++)
        {
            float x0 = p[2 * k], y0 = p[2 * k + 1], x1 = p[2 * ((k + 1) % n)], y1 = p[2 * ((k + 1) % n) + 1];
            float dx = x1 - x0, dy = y1 - y0, len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1e-4f) continue;
            float nx = -dy / len * hw, ny = dx / len * hw;
            outPolys.Add(Oriented(new[] { x0 + nx, y0 + ny, x1 + nx, y1 + ny, x1 - nx, y1 - ny, x0 - nx, y0 - ny }));
        }
        for (int k = 0; k < n; k++)
        {
            var disc = new List<float>(24);
            Arc(disc, p[2 * k], p[2 * k + 1], hw, 0f, MathF.PI * 2f, 12, includeEnd: false);
            outPolys.Add(Oriented(disc.ToArray()));
        }
    }

    private static float[] Oriented(float[] xy)
    {
        float area = 0f;
        int n = xy.Length / 2;
        for (int i = 0, j = n - 1; i < n; j = i++) area += xy[2 * j] * xy[2 * i + 1] - xy[2 * i] * xy[2 * j + 1];
        if (area >= 0f) return xy;
        var r = new float[xy.Length];
        for (int i = 0; i < n; i++) { r[2 * i] = xy[2 * (n - 1 - i)]; r[2 * i + 1] = xy[2 * (n - 1 - i) + 1]; }
        return r;
    }

    // ── Raster ───────────────────────────────────────────────────────────────────────────────────────────────
    // Per op: nonzero scanline fill on SS sub-rows per pixel row, SS sample columns per pixel → coverage count →
    // source-over composite (straight alpha) into the sprite.
    public static void Render(List<Op> ops, int d, ColorRgba[] dst, float units = 24f)
    {
        float s = d / units;
        int n = d * SS;
        var cnt = new int[d * d];
        var xs = new float[64];
        var dir = new int[64];
        foreach (var op in ops)
        {
            Array.Clear(cnt, 0, cnt.Length);
            for (int j = 0; j < n; j++)
            {
                float yc = (j + 0.5f) / SS / s;                   // sub-row centre in art units
                int k = 0;
                foreach (var poly in op.Polys)
                {
                    int m = poly.Length / 2;
                    for (int a = 0, b = m - 1; a < m; b = a++)
                    {
                        float ay = poly[2 * a + 1], by = poly[2 * b + 1];
                        if ((ay > yc) == (by > yc)) continue;
                        float ax = poly[2 * a], bx = poly[2 * b];
                        if (k == xs.Length) { Array.Resize(ref xs, k * 2); Array.Resize(ref dir, k * 2); }
                        xs[k] = (ax + (yc - ay) / (by - ay) * (bx - ax)) * s;   // → px
                        dir[k++] = by > ay ? 1 : -1;
                    }
                }
                if (k < 2) continue;
                Array.Sort(xs, dir, 0, k);
                int w = 0, row = j / SS * d;
                for (int c = 0; c < k - 1; c++)
                {
                    w += dir[c];
                    if (w == 0) continue;
                    int i0 = Math.Max(0, (int)MathF.Ceiling(xs[c] * SS - 0.5f));
                    int i1 = Math.Min(n - 1, (int)MathF.Ceiling(xs[c + 1] * SS - 0.5f) - 1);
                    for (int i = i0; i <= i1; i++) cnt[row + i / SS]++;
                }
            }
            float inv = 1f / (SS * SS);
            for (int q = 0; q < cnt.Length; q++)
            {
                if (cnt[q] == 0) continue;
                float a = op.C.A * MathF.Min(1f, cnt[q] * inv);
                var o = dst[q];
                float oa = a + o.A * (1f - a);
                if (oa <= 0f) continue;
                dst[q] = new ColorRgba((op.C.R * a + o.R * o.A * (1f - a)) / oa, (op.C.G * a + o.G * o.A * (1f - a)) / oa,
                                       (op.C.B * a + o.B * o.A * (1f - a)) / oa, oa);
            }
        }
    }

    // ── Values ───────────────────────────────────────────────────────────────────────────────────────────────
    private static float Num(string v) => float.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static ColorRgba ParseColor(string v)
    {
        v = v.Trim();
        if (v.StartsWith("rgba(", StringComparison.Ordinal))
        {
            var p = v.Substring(5, v.Length - 6).Split(',');
            return new ColorRgba(Num(p[0]) / 255f, Num(p[1]) / 255f, Num(p[2]) / 255f, Num(p[3]));
        }
        return MinimapPropIcons.Hex(uint.Parse(v.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }
}
