using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Painter additions for Twilight's Edge Phase II "Lampsis: Midnight Sun" (approved prototypes twilight-p2-*.html). One
// region kind, MinimapRegionKind.Ms, Style = MsShapeKind (Mechanics/Midnight/MsFrame.cs); sizes are base px × _k like the
// rest of the painter, world shapes go through the projector.
//   Circle   fill FillA + 2 px outline (MsShape.W = other width, −1 = none; solid, or dashed 6/4 when MsFlags 1; 0.7 alpha when MsFlags 4),
//            clipped to the arena circle (MsFlags 2 — the prototypes' clip-path) by pulling outside points in onto the arena edge.
//   Box      a strip from (X, Z) along StartDeg, HalfX × 2 wide, HalfZ long — same fill / outline rules.
//   Fan      sector ROuter around StartDeg ± EndDeg (katana phantom), fill + outline; MsFlags 2 = cut to the arena circle.
//   Poly     Points filled + outlined.     Sword  fixed-size blade, tip down, white rim (Polar Night).
//   Diamond  fixed-size marker (8 px half-diagonal), white rim, the letter inside in dark ink (phantoms K / S / L / B, "LC" = none).
//   Sun      fixed-size orb disc (9 px), white rim, number inside in dark ink.
//   Cross    grey × (dead Light Construct, taken orb).     PxRing  red ring around a marked player's dot (strips).
//   Arrow    clockwise arc around the arena centre at ROuter from StartDeg over EndDeg degrees + an arrow head (pillars).
//   Ring     Barren Courtyard wave: band RInner…ROuter filled FillA, both edges outlined (dashed with MsFlags 1).
// Every dashed outline goes through DashedOutline (.Twilight.cs) — explicit dash state + iteration caps (the float-step
// freeze lesson, Plugin-Performance-Rules).
internal sealed partial class MechanicMinimapPainter
{
    private static readonly ColorRgba MsInk = Rgba(29, 26, 34, 1f);           // #1d1a22 (prototype dark letter ink)
    private const int MsCircleSteps = 48;
    private float _msClipR = MidnightSun.ArenaR;                              // what MsFlags 2 cuts to (MinimapView.MsClipR)

    private void DrawMs(in MinimapRegion reg)
    {
        var c = MechanicCalloutData.SlotColor(reg.Color);
        bool dashed = (reg.MsFlags & 1) != 0, clip = (reg.MsFlags & 2) != 0;
        float lineA = (reg.MsFlags & 8) != 0 ? 0.35f : (reg.MsFlags & 4) != 0 ? 0.7f : 1f;   // 8 = ghost (hidden reminder), 4 = faint
        switch ((MsShapeKind)reg.Style)
        {
            case MsShapeKind.Circle:
            {
                int n = MsCirclePoly(reg.X, reg.Z, reg.ROuter, clip);
                if (reg.HalfX < 0f) { if (reg.FillA > 0f) _r.FillPolygon(_poly, n, c, reg.FillA); return; }   // W −1: no outline
                MsOutline(n, c, reg.FillA, dashed, lineA, 2f * reg.HalfX);                                   // W 0: the default 2 px
                return;
            }
            case MsShapeKind.Box:
                MsOutline(MsBoxPoly(reg.X, reg.Z, reg.StartDeg, reg.HalfX, reg.HalfZ), c, reg.FillA, dashed, lineA);
                return;
            case MsShapeKind.Fan:
                if (clip) MsOutline(MsFanClipPoly(reg), c, reg.FillA, dashed, lineA, 2f * reg.HalfX, _edgeOff);
                else MsOutline(SectorPoly(reg.X, reg.Z, reg.ROuter, reg.StartDeg - reg.EndDeg, reg.StartDeg + reg.EndDeg), c, reg.FillA,
                               dashed, lineA, 2f * reg.HalfX);
                return;
            case MsShapeKind.Poly:
            {
                var pts = reg.Points;
                if (pts == null || pts.Length < 6) return;
                int n = pts.Length / 2;
                if (_poly.Length < 2 * n) _poly = new float[2 * n];
                for (int i = 0; i < n; i++) (_poly[2 * i], _poly[2 * i + 1]) = P(pts[2 * i], pts[2 * i + 1]);
                MsOutline(n, c, reg.FillA, dashed, lineA, 2f * reg.HalfX);
                return;
            }
            case MsShapeKind.Sword:
            {
                var (x, y) = P(reg.X, reg.Z);
                float hw = K(4f), hh = K(9f);
                _poly[0] = x - hw; _poly[1] = y - hh; _poly[2] = x + hw; _poly[3] = y - hh; _poly[4] = x; _poly[5] = y + hh;
                _r.FillPolygon(_poly, 3, c, 1f);
                for (int i = 0, j = 2; i < 3; j = i++) _r.Line(_poly[2 * j], _poly[2 * j + 1], _poly[2 * i], _poly[2 * i + 1], K(1.2f), White, 1f);
                return;
            }
            case MsShapeKind.Diamond:
            {
                var (x, y) = P(reg.X, reg.Z);
                float h = K(8f);
                _poly[0] = x; _poly[1] = y - h; _poly[2] = x + h; _poly[3] = y; _poly[4] = x; _poly[5] = y + h; _poly[6] = x - h; _poly[7] = y;
                _r.FillPolygon(_poly, 4, c, 1f);
                for (int i = 0, j = 3; i < 4; j = i++) _r.Line(_poly[2 * j], _poly[2 * j + 1], _poly[2 * i], _poly[2 * i + 1], K(1.5f), White, 1f);
                if (!string.IsNullOrEmpty(reg.Label)) _r.Text(reg.Label!, x, y + K(0.5f), K(1.5f), MsInk, outline: false);
                return;
            }
            case MsShapeKind.Sun:
            {
                var (x, y) = P(reg.X, reg.Z);
                float r = K(9f);
                _r.FillCircle(x, y, r, c, 1f);
                _r.StrokeCircle(x, y, r, K(1.5f), White, 1f);
                if (!string.IsNullOrEmpty(reg.Label)) _r.Text(reg.Label!, x, y + K(0.5f), K(1.6f), MsInk, outline: false);
                return;
            }
            case MsShapeKind.Cross:
            {
                var (x, y) = P(reg.X, reg.Z);
                float h = K(4.5f);
                _r.Line(x - h, y - h, x + h, y + h, K(2.2f), c, 1f);
                _r.Line(x - h, y + h, x + h, y - h, K(2.2f), c, 1f);
                return;
            }
            case MsShapeKind.PxRing:
            {
                var (x, y) = P(reg.X, reg.Z);
                _r.StrokeCircle(x, y, K(6.5f), K(2f), c, 1f);
                return;
            }
            case MsShapeKind.Arrow:
                MsArrow(reg.X, reg.Z, reg.ROuter, reg.StartDeg, reg.EndDeg, c);
                return;
            case MsShapeKind.Arc:
                DashedArc(reg.X, reg.Z, reg.ROuter, reg.StartDeg, reg.EndDeg, c, K(2f * reg.HalfX));   // .Polar.cs
                return;
            case MsShapeKind.Dart:
                DrawDart(reg, c);
                return;
            case MsShapeKind.Ring:
            {
                // Barren Courtyard wave ring (approved barren-voidscar-waves-APPROVED.html): filled band between RInner and
                // ROuter (the hole stays clear = safe), outer + inner outline, both dashed while MsFlags 1.
                if (reg.ClipR > 0f) { MsClippedRing(reg, c, dashed, lineA); return; }   // near/far hit area (below)
                var (x, y) = P(reg.X, reg.Z);
                if (reg.FillA > 0f) _r.FillAnnulus(x, y, reg.RInner * _scale, reg.ROuter * _scale, c, reg.FillA);
                MsOutline(MsCirclePoly(reg.X, reg.Z, reg.ROuter, clip), c, 0f, dashed, lineA);
                if (reg.RInner > 0f) MsOutline(MsCirclePoly(reg.X, reg.Z, reg.RInner, clip), c, 0f, dashed, lineA);
                return;
            }
        }
    }

    // Circle polygon (world → px) into _poly; clip = points farther than the arena radius from the arena centre are pulled
    // in onto it, so a circle overlapping the wall ends at the wall like the prototypes' clip-path.
    private int MsCirclePoly(float cx, float cz, float r, bool clip)
    {
        int n = MsCircleSteps;
        if (_poly.Length < 2 * n) _poly = new float[2 * n];
        float lim = _msClipR;
        for (int i = 0; i < n; i++)
        {
            float a = i * (MathF.PI * 2f / n);
            float x = cx + MathF.Sin(a) * r, z = cz + MathF.Cos(a) * r;
            if (clip)
            {
                float d2 = x * x + z * z;
                if (d2 > lim * lim) { float f = lim / MathF.Sqrt(d2); x *= f; z *= f; }
            }
            (_poly[2 * i], _poly[2 * i + 1]) = P(x, z);
        }
        return n;
    }

    // Barren Courtyard near/far hit area (approved barren-chains-APPROVED.html): the band RInner…ROuter around the puddle
    // (RInner 0 = a disc) CUT to the arena circle (ClipR around the view origin — the prototypes' clip-path), so the far hit
    // = "the whole arena except the hole around the white puddle". Fill by pixel (the band ∩ the arena disc), then the
    // outlines with every point pulled in onto the arena edge; an outer edge that lies wholly outside the arena (the far
    // hit's huge band) is not stroked, only the hole edge is.
    private void MsClippedRing(in MinimapRegion reg, ColorRgba c, bool dashed, float lineA)
    {
        var (cx, cy) = P(reg.X, reg.Z);
        var (ox, oy) = L(0, 0);
        float rIn = reg.RInner * _scale, rOut = reg.ROuter * _scale, rc = reg.ClipR * _scale;
        if (reg.FillA > 0f)
        {
            float x0 = MathF.Max(cx - rOut, ox - rc), x1 = MathF.Min(cx + rOut, ox + rc);
            float y0 = MathF.Max(cy - rOut, oy - rc), y1 = MathF.Min(cy + rOut, oy + rc);
            int ax = Math.Max(0, (int)MathF.Floor(x0) - 1), bx = Math.Min(_r.Size - 1, (int)MathF.Ceiling(x1) + 1);
            int ay = Math.Max(0, (int)MathF.Floor(y0) - 1), by = Math.Min(_r.Size - 1, (int)MathF.Ceiling(y1) + 1);
            for (int y = ay; y <= by; y++)
                for (int x = ax; x <= bx; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f, dx = px - cx, dy = py - cy, ex = px - ox, ey = py - oy;
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    float cov = MathF.Min(Cv(rOut + 0.5f - d), Cv(rc + 0.5f - MathF.Sqrt(ex * ex + ey * ey)));
                    if (rIn > 0f) cov = MathF.Min(cov, Cv(d - rIn + 0.5f));
                    if (cov > 0f) _r.BlendPixel(x, y, c, reg.FillA * cov);
                }
        }
        if (reg.HalfX > 0f)                                   // W set (Polar Night rings): only the hole's arc inside the arena, nothing along the wall
        {
            if (dashed) { DashedHole(cx, cy, rIn, ox, oy, rc, c, K(2f * reg.HalfX)); return; }   // .Polar.cs
            float qx = 0f, qy = 0f; bool was = false;
            for (int i = 0; i <= 2 * MsCircleSteps; i++)
            {
                float a = i * MathF.PI / MsCircleSteps, x = cx + MathF.Sin(a) * rIn, y = cy + MathF.Cos(a) * rIn;
                bool inside = (x - ox) * (x - ox) + (y - oy) * (y - oy) <= rc * rc;
                if (inside && was) _r.Line(qx, qy, x, y, K(2f * reg.HalfX), c, lineA);
                qx = x; qy = y; was = inside;
            }
            return;
        }
        float cd = MathF.Sqrt((cx - ox) * (cx - ox) + (cy - oy) * (cy - oy));
        if (rOut < cd + rc) MsOutline(MsClipPx(MsCirclePoly(reg.X, reg.Z, reg.ROuter, false), ox, oy, rc), c, 0f, dashed, lineA);
        if (rIn > 0f) MsOutline(MsClipPx(MsCirclePoly(reg.X, reg.Z, reg.RInner, false), ox, oy, rc), c, 0f, dashed, lineA);
    }

    // _poly points (px) farther than rc from (ox, oy) pulled in onto that circle.
    private int MsClipPx(int n, float ox, float oy, float rc)
    {
        for (int i = 0; i < n; i++)
        {
            float dx = _poly[2 * i] - ox, dy = _poly[2 * i + 1] - oy, d2 = dx * dx + dy * dy;
            if (d2 <= rc * rc || d2 <= 0f) continue;
            float f = rc / MathF.Sqrt(d2);
            _poly[2 * i] = ox + dx * f; _poly[2 * i + 1] = oy + dy * f;
        }
        return n;
    }

    // Fan ∩ arena circle into _poly (the prototypes' clip-path): per ray from the apex the stretch inside the circle, far ends
    // out, near ends back. Only the fan's own edges and arc are outlined; _edgeOff[i] = the edge into vertex i lies on the
    // arena wall and is not stroked. The apex may stand on or just outside the wall (Polar Night moons: r 35, arena 34.7).
    private bool[] _edgeOff = new bool[128];
    private float[] _near = new float[256];

    private int MsFanClipPoly(in MinimapRegion reg)
    {
        float lim = _msClipR;
        int steps = Math.Clamp((int)MathF.Ceiling(reg.EndDeg / 2f), 6, 90), max = 2 * (steps + 1);
        if (_poly.Length < 2 * max) _poly = new float[2 * max];
        if (_near.Length < max) _near = new float[max];
        if (_edgeOff.Length < max) _edgeOff = new bool[max];
        int k = 0, first = -1, last = -1;
        bool wasArc = false;
        for (int i = 0; i <= steps; i++)
        {
            float a = (reg.StartDeg - reg.EndDeg + 2f * reg.EndDeg * i / steps) * MathF.PI / 180f, ux = MathF.Sin(a), uz = MathF.Cos(a);
            float b = reg.X * ux + reg.Z * uz, disc = b * b - (reg.X * reg.X + reg.Z * reg.Z - lim * lim);
            if (!(disc > 0f)) continue;
            float sq = MathF.Sqrt(disc), t0 = MathF.Max(0f, -b - sq), t1 = MathF.Min(reg.ROuter, sq - b);
            if (!(t1 > t0)) continue;
            bool arc = sq - b >= reg.ROuter;                  // the fan ends before the wall here
            (_poly[2 * k], _poly[2 * k + 1]) = P(reg.X + ux * t1, reg.Z + uz * t1);
            (_near[2 * k], _near[2 * k + 1]) = P(reg.X + ux * t0, reg.Z + uz * t0);
            _edgeOff[k] = !(arc && wasArc);
            wasArc = arc; last = i; if (first < 0) first = i;
            k++;
        }
        if (k < 2) return 0;
        for (int j = 0; j < k; j++)
        {
            _poly[2 * (k + j)] = _near[2 * (k - 1 - j)]; _poly[2 * (k + j) + 1] = _near[2 * (k - 1 - j) + 1];
            _edgeOff[k + j] = j > 0 || last != steps;         // far → near of the last ray = the fan's own side
        }
        _edgeOff[0] = first != 0;                             // near → far of the first ray = the other side
        return 2 * k;
    }

    // Strip from (x, z) along yaw: half width hw, length len.
    private int MsBoxPoly(float x, float z, float yaw, float hw, float len)
    {
        float rad = yaw * MathF.PI / 180f, fx = MathF.Sin(rad), fz = MathF.Cos(rad);
        float rx = fz * hw, rz = -fx * hw;                      // right = (cos yaw, −sin yaw)
        (_poly[0], _poly[1]) = P(x - rx, z - rz);
        (_poly[2], _poly[3]) = P(x + rx, z + rz);
        (_poly[4], _poly[5]) = P(x + rx + fx * len, z + rz + fz * len);
        (_poly[6], _poly[7]) = P(x - rx + fx * len, z - rz + fz * len);
        return 4;
    }

    private void MsOutline(int n, ColorRgba c, float fillA, bool dashed, float lineA, float px = 0f, bool[]? off = null)
    {
        if (fillA > 0f) _r.FillPolygon(_poly, n, c, fillA);
        if (dashed)
        {
            bool ghost = lineA < 0.5f;                     // hidden reminder (approved twilight-p2-hidden-yellow.html): thin 1.5, dash 5/5
            DashedOutline(n, K(px > 0f ? px : ghost ? 1.5f : 2f), K(ghost ? 5f : 6f), K(ghost ? 5f : 4f), lineA < 1f ? Fade(c, lineA) : c, off);
            return;
        }
        for (int i = 0, j = n - 1; i < n; j = i++)
            if (off == null || !off[i])
                _r.Line(_poly[2 * j], _poly[2 * j + 1], _poly[2 * i], _poly[2 * i + 1], K(px > 0f ? px : 2f), c, lineA);
    }

    private static ColorRgba Fade(ColorRgba c, float a) => new(c.R, c.G, c.B, c.A * a);

    // Clockwise arc (growing bearing) of `sweep` degrees from `start` at radius r around (cx, cz), arrow head at its end.
    private void MsArrow(float cx, float cz, float r, float start, float sweep, ColorRgba c)
    {
        const int steps = 6;
        float px = 0f, py = 0f, qx = 0f, qy = 0f;
        for (int i = 0; i <= steps; i++)
        {
            float a = (start + sweep * i / steps) * MathF.PI / 180f;
            var (x, y) = P(cx + MathF.Sin(a) * r, cz + MathF.Cos(a) * r);
            if (i > 0) _r.Line(px, py, x, y, K(2f), c, 1f);
            qx = px; qy = py; px = x; py = y;
        }
        float dx = px - qx, dy = py - qy, len = MathF.Sqrt(dx * dx + dy * dy);
        if (!(len > 1e-3f)) return;
        dx /= len; dy /= len;
        float tip = K(5f), hw = K(3.5f);
        _r.FillTriangle(px + dx * tip, py + dy * tip, px - dy * hw, py + dx * hw, px + dy * hw, py - dx * hw, c, 1f);
    }

    // Base layer: the map-static marks (MinimapView.StaticRegions) — drawn once per StaticKey (Paint's cache key).
    private void DrawMsStatic(MinimapView v)
    {
        foreach (var reg in v.StaticRegions) if (reg.Kind != MinimapRegionKind.Text) DrawRegion(reg);
        foreach (var reg in v.StaticRegions) if (reg.Kind == MinimapRegionKind.Text) DrawRegion(reg);
    }
}
