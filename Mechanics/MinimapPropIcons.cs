using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Illusory Moonveil Wilds — Hide and Seek prop PICTOGRAMS for the minimap (approved prototype
// _scratch/prototypes/raidmanager-moonveil-hideseek.html, §3/§4). The art is the prototype generator's SVG `ART` table
// copied VERBATIM (hideseek_proto.py — a 24×24 grid centred on (12,12), on a dark r 12 backdrop disc), so what the
// user approved is literally what is drawn.
//
// House rule "pre-draw icons per size, never scale one down": every sprite is RASTERISED FROM THE VECTORS at the exact
// pixel diameter the minimap asks for (one per prop × diameter — the "Minimap size" slider gives 16 sizes, decoys and
// teammates' props use two diameters each), 4×4 supersampled — never a big bitmap shrunk. Cached for the session
// (static: a painter re-created on a size change reuses the sizes it already has), so each sprite costs one render
// (scanline fill, well under a millisecond at ≤ 40 px) the first time that size is drawn, then a plain blit.
//
// Renderer: a tiny SVG subset — <path d> with absolute M/L/Q/C/Z, <rect x y width height rx>, <circle cx cy r>; fill
// (#rrggbb / rgba() / none, default black — an open line path has no area so draws nothing), stroke + stroke-width.
// Fills use the nonzero rule; a stroke is the union of one quad per segment + a disc at every vertex (= round joins and
// caps — the prototype's bonfire logs are round-capped; the few miter corners differ by a sub-pixel at these sizes).
internal static class MinimapPropIcons
{
    public const int Chest = 0, Bonfire = 1, Rock = 2, Tree = 3, Grass = 4, Bench = 5, Count = 6;

    // hideseek_proto.py ART, in prop order. Do not edit without a new approved prototype.
    private static readonly string[] Art =
    {
        // chest
        @"<path d=""M3 10 Q3 4 12 4 Q21 4 21 10 Z"" fill=""#c98a2b""/><rect x=""3"" y=""10"" width=""18"" height=""10"" rx=""1"" fill=""#a0661c""/>
          <rect x=""3"" y=""9"" width=""18"" height=""2.4"" fill=""#ffd24a""/><rect x=""6"" y=""4.6"" width=""2"" height=""15.4"" fill=""#ffd24a""/><rect x=""16"" y=""4.6"" width=""2"" height=""15.4"" fill=""#ffd24a""/>
          <rect x=""10"" y=""9"" width=""4"" height=""5"" rx=""1"" fill=""#fff3b0"" stroke=""#5a3a10"" stroke-width="".8""/>
          <path d=""M3 10 Q3 4 12 4 Q21 4 21 10 L21 20 L3 20 Z"" fill=""none"" stroke=""#2a1a08"" stroke-width=""1.4""/>",
        // bonfire
        @"<path d=""M3 20 L21 15 M3 15 L21 20"" stroke=""#6b3f1f"" stroke-width=""3.2"" stroke-linecap=""round""/>
          <path d=""M12 2 C16 7 19 10 17 15 C16 18 8 18 7 15 C5.5 11 9 9 9 6 C11 8 11 9 12 10 C13 7 12 5 12 2 Z"" fill=""#ff7a1f"" stroke=""#2a1205"" stroke-width=""1""/>
          <path d=""M12 9 C14 11 15 13 14 15 C13 16.5 11 16.5 10 15 C9.5 13 11 12 12 9 Z"" fill=""#ffe066""/>",
        // rock
        @"<path d=""M2.5 19 L4.5 11 L9 6 L15.5 5.5 L20 10 L21.5 19 Z"" fill=""#9a9a9a"" stroke=""#202020"" stroke-width=""1.3"" stroke-linejoin=""round""/>
          <path d=""M9 6 L11 12 L4.5 11 M11 12 L15.5 5.5 M11 12 L14 19"" stroke=""#5e5e5e"" stroke-width=""1"" fill=""none""/>
          <path d=""M10 7 L14.5 6.5 L12 10 Z"" fill=""#cfcfcf""/>",
        // tree
        @"<rect x=""10.3"" y=""14"" width=""3.4"" height=""8"" fill=""#6b3f1f"" stroke=""#2a1205"" stroke-width="".8""/>
          <circle cx=""12"" cy=""8.5"" r=""6.5"" fill=""#2f9a4a"" stroke=""#0f3a1a"" stroke-width=""1.2""/><circle cx=""7"" cy=""12"" r=""4"" fill=""#2f9a4a"" stroke=""#0f3a1a"" stroke-width=""1.2""/>
          <circle cx=""17"" cy=""12"" r=""4"" fill=""#2f9a4a"" stroke=""#0f3a1a"" stroke-width=""1.2""/><circle cx=""10"" cy=""6.5"" r=""2"" fill=""#6fd38a""/>",
        // grass
        @"<path d=""M4 21 C4 15 2.5 11 1.5 8 C5 11 6.5 15 7 21 Z M8 21 C8.5 13 8 8 6.5 3 C10 7 11.5 13 11 21 Z M11.5 21 C12 14 13.5 9 16 5 C15.5 10 14.5 15 14.5 21 Z M15 21 C16 16 18.5 12 22 10 C19.5 14 18 17 18 21 Z""
          fill=""#a6e35a"" stroke=""#2f5a10"" stroke-width=""1"" stroke-linejoin=""round""/><rect x=""2"" y=""20.5"" width=""20"" height=""1.8"" rx="".9"" fill=""#2f5a10""/>",
        // stone bench
        @"<rect x=""2"" y=""5"" width=""20"" height=""3.2"" rx=""1"" fill=""#b07a4a"" stroke=""#3a2210"" stroke-width=""1""/>
          <rect x=""2"" y=""11"" width=""20"" height=""3.2"" rx=""1"" fill=""#c48a55"" stroke=""#3a2210"" stroke-width=""1""/>
          <rect x=""4"" y=""8"" width=""2.6"" height=""13"" fill=""#7a7a7a"" stroke=""#2a2a2a"" stroke-width="".8""/><rect x=""17.4"" y=""8"" width=""2.6"" height=""13"" fill=""#7a7a7a"" stroke=""#2a2a2a"" stroke-width="".8""/>",
    };
    // The prototype's icon(): every pictogram sits on this dark disc.
    private const string Backdrop = @"<circle cx=""12"" cy=""12"" r=""12"" fill=""rgba(10,12,14,.72)""/>";

    // Prop colours of the prototype (caption on the on-me card, `col` in hideseek_proto.py).
    public static readonly uint[] PropHex = { 0xFFD24A, 0xFF8A3D, 0xB9B9B9, 0x3FAE5A, 0xA6E35A, 0xB07A4A };

    private sealed class Op { public ColorRgba C; public readonly List<float[]> Polys = new(); }   // nonzero union, art units

    private static List<Op>[]? _ops;
    private static readonly Dictionary<int, ColorRgba[]> Cache = new();
    private const int SS = 4;

    /// <summary>Sprite for `prop` at `d`×`d` px (row 0 = top), straight alpha in A. Rendered once per (prop, d).</summary>
    public static ColorRgba[] Get(int prop, int d)
    {
        lock (Gate)
        {
            int key = prop * 4096 + d;
            if (Cache.TryGetValue(key, out var spr)) return spr;
            _ops ??= Parse();
            spr = new ColorRgba[d * d];
            Render(_ops[prop], d, spr);
            Cache[key] = spr;
            return spr;
        }
    }

    // Warm-up OFF the game thread (pure managed code, no Unity calls): the first parse + regex + JIT measured ≈50 ms in a
    // test harness — a visible hitch if it landed on the first Hide and Seek paint. Called once when a Moonveil scene is
    // entered; also pre-renders the default-size (1.0×) sprites. Get() locks, so a paint racing the warm-up just waits.
    private static readonly object Gate = new();
    private static int _warmed;

    public static void Warm()
    {
        if (System.Threading.Interlocked.Exchange(ref _warmed, 1) != 0) return;
        System.Threading.Tasks.Task.Run(() =>
        {
            try { for (int p = 0; p < Count; p++) { Get(p, 20); Get(p, 18); } }
            catch { /* a failed warm-up only means the first paint renders them */ }
        });
    }

    // ── SVG subset → ops ─────────────────────────────────────────────────────────────────────────────────────
    private static readonly Regex ElemRx = new(@"<(path|rect|circle)\s([^>]*?)/>", RegexOptions.Singleline);
    private static readonly Regex AttrRx = new(@"([\w-]+)=""([^""]*)""");

    private static List<Op>[] Parse()
    {
        var all = new List<Op>[Count];
        for (int p = 0; p < Count; p++)
        {
            var ops = new List<Op>();
            foreach (Match m in ElemRx.Matches(Backdrop + Art[p]))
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
            all[p] = ops;
        }
        return all;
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
        // path: absolute M / L / Q / C / Z only (all the ART uses).
        var tok = Regex.Matches(at.TryGetValue("d", out var d) ? d : "", @"[MLQCZ]|-?\d*\.?\d+");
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
                case 'Z':
                    if (cur != null) { cur.Closed = true; cx = cur.Pts[0]; cy = cur.Pts[1]; }
                    cmd = 'M';
                    break;
            }
        }
        return list;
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
    private static void Render(List<Op> ops, int d, ColorRgba[] dst)
    {
        float s = d / 24f;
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
        return Hex(uint.Parse(v.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    public static ColorRgba Hex(uint rgb) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);
}
