using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Rasterises a MinimapView — port of upstream minimap-canvas.svelte's draw(): same projection (rotationQuarters,
// PADDING 10, scale = min fit of the rotated half-extents, canvas x = cx − z·scale, canvas y = cy − x·scale, i.e.
// world +X points UP and world +Z points LEFT at rotation 0), same layer order (cached arena base → regions →
// entities) and the same colours/alphas/sizes as its defaults (settings-store.ts minimap defaults). Departures:
// the canvas is square (upstream sizes its canvas to the view aspect — here the view is letterboxed), and the soft
// shadow glow on mechanic-coloured dots is a translucent halo disc, and Text regions are painted after the entities.
internal sealed partial class MechanicMinimapPainter : IDisposable
{
    private static readonly ColorRgba Bg       = Rgba(15, 23, 42, 1f);
    private static readonly ColorRgba Border   = Rgba(203, 213, 225, 1f);
    private static readonly ColorRgba SquareC  = Rgba(148, 163, 184, 1f);
    private static readonly ColorRgba LayoutC  = Rgba(226, 232, 240, 1f);
    private static readonly ColorRgba LocalC   = Rgba(248, 250, 252, 1f);   // #f8fafc
    private static readonly ColorRgba MateC    = Rgba(56, 189, 248, 1f);    // #38bdf8
    private static readonly ColorRgba BossC    = Rgba(239, 68, 68, 1f);     // #ef4444
    private static readonly ColorRgba White    = Rgba(255, 255, 255, 1f);
    private const float DeadAlpha = 0.35f;
    // Dot sizes, scaled with the canvas ("Minimap size"): the base values below are px at the 300-px base canvas.
    private readonly float LocalR, MateR, MonsterR, LocalRingW;

    private readonly MinimapRaster _r;
    private readonly float _k;            // canvas size / MinimapProjector.BasePx — every px size in here is × _k
    private string _baseKey = "";
    private MinimapProjector _p;
    private float _scale;

    // "Minimap size" re-creates the painter at the new size (a fresh raster rendered 1:1 — never a stretched 300-px
    // texture), so all drawn sizes — dot radii, ring/arrow, marker badges, line/stroke widths, hatching step, insets,
    // bitmap-text scale — are base px × _k and the whole picture grows proportionally with the map.
    public MechanicMinimapPainter(int size)
    {
        _r = new MinimapRaster(size);
        _k = size / (float)MinimapProjector.BasePx;
        LocalR = 4f * _k; MateR = 4f * _k; MonsterR = 10f * _k; LocalRingW = 2f * _k;
    }

    private float K(float basePx) => basePx * _k;

    public object? Texture => _r.Texture;

    // Display options (settings toggles), applied at paint time so live and test views behave the same.
    public bool ShowMarkers = true;
    // hideNormalTeammates: teammates with no mechanic colour (incl. safe-zone status) aren't drawn — dead ones too; the
    // local player is always drawn.
    public bool HideNormalTeammates;
    // "Camera view cone" (default OFF): soft white wedge from the local marker along the camera yaw (dot.CamYaw), like
    // the game's own minimap. Fixed 90° (yaw ± CamConeHalfDeg); length is a fixed canvas fraction (CamConeRadiusPx at
    // the base canvas, × _k) converted back to world units, so it reads the same at every arena scale while its
    // DIRECTION goes through the projector (origin / rotationQuarters / axis flip) exactly like the facing arrow.
    public bool ShowCameraCone;
    // "Map rotation" (dropdown): extra quarter turns on top of the arena's own RotationQuarters — goes through the
    // projector, so every layer (art, grid, regions, dots, arrow, cone, labels, markers) turns together. Part of the
    // static layer key → a change re-bakes once.
    public int UserQuarters;
    private const float CamConeHalfDeg = 45f, CamConeRadiusPx = 70f, CamConeAlpha = 0.2f;
    // Developer Mechanic Replay (Plugin.MechanicReplay.cs): the view is RECORDED data → a yellow "REPLAY" tag in the top-left
    // corner (approved prototype), so it can never be mistaken for the live map. Set per paint by the plugin.
    public bool ReplayTag;
    private static readonly ColorRgba ReplayTagC = Rgba(255, 204, 115, 1f);     // #ffcc73 (prototype --warn)
    private static readonly ColorRgba ReplayTagText = Rgba(6, 33, 30, 1f);      // #06211e

    private void DrawReplayTag()
    {
        const string word = "REPLAY";
        float x0 = K(6f), y0 = K(6f), w = MinimapRaster.TextWidth(word, K(2f)) + K(10f), h = K(16f);
        _r.FillRect(x0, y0, x0 + w, y0 + h, ReplayTagC, 1f);
        _r.Text(word, x0 + w / 2f, y0 + h / 2f, K(2f), ReplayTagText, outline: false);
    }

    // Party markers (Season 4 scene-mark DIGITS 0..9) as BADGES ("pins", not text — so they can't be confused with the
    // white "1F" tile labels): a filled disc (r 8 ≈ 16 px) in the marker colour, dark outline, soft drop shadow, the
    // digit inside in black or white by contrast. A mark outside the canvas is CLAMPED to a 10 px inset edge so
    // you still see which way it lies (upstream just lets it fall off-canvas).
    private static readonly ColorRgba[] MarkerC =
    {
        // Indexed by digit 0..9 = the game's own S4 scene-mark digit colours (sampled from the in-game mark picker,
        // user 2026-12-16 option B: coloured disc + dark/white digit by luma): magenta, yellow, orange, lime, aqua,
        // violet, blue, pink-red, red-orange, green.
        Rgba(255, 59, 253, 1f),
        Rgba(255, 225, 59, 1f), Rgba(255, 124, 58, 1f), Rgba(189, 255, 59, 1f),
        Rgba(59, 255, 225, 1f), Rgba(133, 59, 255, 1f), Rgba(59, 147, 255, 1f),
        Rgba(255, 59, 133, 1f), Rgba(255, 73, 59, 1f), Rgba(59, 255, 137, 1f),
    };

    private static readonly string[] DigitText = { "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" };   // no per-frame ToString

    private void DrawMarker(int digit, float x, float z)
    {
        if ((uint)digit >= (uint)MarkerC.Length) return;
        var (px, py) = P(x, z);
        float lo = K(10f), hi = _r.Size - K(10f);
        px = MathF.Min(hi, MathF.Max(lo, px)); py = MathF.Min(hi, MathF.Max(lo, py));
        var c = MarkerC[digit];
        float R = K(8f);
        _r.FillCircle(px + K(1.5f), py + K(2f), R + K(0.5f), Rgba(0, 0, 0, 1f), 0.45f);       // drop shadow
        _r.FillCircle(px, py, R, c, 1f);
        _r.StrokeCircle(px, py, R, K(1.5f), Rgba(15, 15, 20, 1f), 0.95f);
        float luma = 0.299f * c.R + 0.587f * c.G + 0.114f * c.B;
        _r.Text(DigitText[digit], px, py + K(0.5f), K(2f), luma > 0.55f ? Rgba(10, 10, 12, 1f) : White, outline: false);
    }
    public void Dispose() => _r.Dispose();

    private static ColorRgba Rgba(int r, int g, int b, float a) => new(r / 255f, g / 255f, b / 255f, a);

    public void Paint(MinimapView v)
    {
        SetProjector(v);
        _msClipR = v.MsClipR > 0f ? v.MsClipR : MidnightSun.ArenaR;
        _clampR = v.ClampR;                       // Moonveil wall-circle clamp for dots / icons (.Moonveil.cs)
        // The game-map layer is world-anchored (origin) and changes with the art load; the background opacity is baked
        // into the same layer → all three are in the key; so is a live Rune Wheel (emphasised zone bands, .Wheel.cs).
        string key = $"{v.LayoutKey}|{v.RotationQuarters + UserQuarters}|{v.HalfX}|{v.HalfZ}|{v.OriginX}|{v.OriginZ}|art{Art?.Version ?? 0}|bg{BgOpacity}|w{(v.Wheel != null ? 1 : 0)}|s{v.StaticKey}";
        if (key != _baseKey) { DrawBase(v); _r.SaveBase(); _baseKey = key; }
        else _r.RestoreBase();

        foreach (var reg in v.Regions) if (reg.Kind != MinimapRegionKind.Text) DrawRegion(reg);
        if (v.Wheel != null) DrawWheelUnder(v.Wheel);   // Rune Wheel spoke + error arcs: over the regions, under the dots (.Wheel.cs)
        // Camera cone: above arena + danger regions, under every dot / arrow.
        if (ShowCameraCone)
            foreach (var d in v.Dots) if (d.Kind == MinimapDotKind.Local && d.HasCamYaw && !d.Hidden) DrawCameraCone(d);
        // Monsters under the team, local player last (on top).
        foreach (var d in v.Dots) if (d.Kind == MinimapDotKind.Monster)  DrawDot(d);
        foreach (var d in v.Dots)
            if (d.Kind == MinimapDotKind.Teammate && !(HideNormalTeammates && d.Slot < 0)) DrawDot(d);
        foreach (var d in v.Dots) if (d.Kind == MinimapDotKind.Local)    DrawDot(d);
        // Text regions (raid ring step numbers) AFTER the dots: the party stands in the safe band right where the
        // numbers sit, and a number hidden under a dot is useless (user 2026-10-09). Their dark rim keeps them readable
        // over a dot. Party markers stay last (player-placed). Other regions keep their place under the dots.
        foreach (var reg in v.Regions) if (reg.Kind == MinimapRegionKind.Text) DrawRegion(reg);
        if (ShowMarkers) foreach (var m in v.Markers) DrawMarker(m.Digit, m.X, m.Z);
        if (v.Wheel != null) DrawWheelOver(v.Wheel);    // Rune Wheel diamonds + pills LAST, so they stay readable (.Wheel.cs)
        if (ReplayTag) DrawReplayTag();
        _r.Upload();
    }

    // ── Projection (MinimapProjector below) ─────────────────────────────────────────────────────────────────
    private void SetProjector(MinimapView v)
    {
        _p = MinimapProjector.For(v, _r.Size, UserQuarters);
        _scale = _p.Scale;
    }

    private (float X, float Y) P(float x, float z) => _p.Project(x, z);        // world
    private (float X, float Y) L(float x, float z) => _p.ProjectLocal(x, z);   // arena-local

    // ── Layers ───────────────────────────────────────────────────────────────────────────────────────────────
    private void DrawBase(MinimapView v)
    {
        _r.Clear();
        float s = _r.Size;
        _r.FillRect(0, 0, s, s, Bg, BgOpacity);   // "Background opacity" (.GameMap.cs), default 0.68 = upstream
        DrawGameMap();   // optional game radar art — bottom-most layer, over the background only (.GameMap.cs)
        _r.StrokeRect(K(1f), K(1f), s - K(1f), s - K(1f), K(2f), Border, 0.72f);
        var (ox, oy) = L(0, 0);
        foreach (float half in v.Squares)
        {
            float h = half * _scale;
            _r.StrokeRect(ox - h, oy - h, ox + h, oy + h, K(1f), SquareC, 0.45f);
        }
        DrawBands(v);                            // faint static bands under the outline (Twilight wheel zones, .Twilight.cs)
        foreach (float r in v.Circles) _r.StrokeCircle(ox, oy, r * _scale, K(1.5f), LayoutC, 0.85f);
        foreach (var l in v.Lines)
        {
            var (sx, sy) = L(l.X1, l.Z1); var (ex, ey) = L(l.X2, l.Z2);
            _r.Line(sx, sy, ex, ey, K(2f), LayoutC, 0.9f);
        }
        DrawMsStatic(v);                         // Midnight Sun no-entry centre + solid yellow circles (.Midnight.cs)
    }

    private void DrawRegion(in MinimapRegion reg)
    {
        var c = MechanicCalloutData.SlotColor(reg.Color);
        if (reg.Kind == MinimapRegionKind.Ring)
        {
            var (ox, oy) = L(0, 0);
            if (reg.Style == 4) { DrawClippedAnnulus(reg); return; }   // Mirror Ring danger area (.Mirror.cs)
            float ri = reg.RInner * _scale, ro = reg.ROuter * _scale;
            if (reg.Style == 3)
            {
                // Raid ring DANGER band (the two rings spawned in a wave): strong red fill + heavy red edges.
                var red = MechanicCalloutData.SlotColor(3);
                _r.FillAnnulus(ox, oy, ri, ro, red, 0.35f);
                if (ri > 0f) _r.StrokeCircle(ox, oy, ri, K(2.5f), red, 1f);
                _r.StrokeCircle(ox, oy, ro, K(2.5f), red, 1f);
                return;
            }
            if (reg.Style == 1)
            {
                // Raid ring SAFE band: calm pale-mint outline only (no fill), so it never reads as a hazard.
                if (ri > 0f) _r.StrokeCircle(ox, oy, ri, K(1.5f), CheckC, 0.95f);
                _r.StrokeCircle(ox, oy, ro, K(1.5f), CheckC, 0.95f);
                return;
            }
            _r.FillAnnulus(ox, oy, ri, ro, c, 0.18f);
            _r.StrokeCircle(ox, oy, ro, K(1.5f), c, 0.9f);
            return;
        }
        if (reg.Kind == MinimapRegionKind.Sector)  { DrawSector(reg, c);  return; }
        if (reg.Kind == MinimapRegionKind.Polygon) { DrawPolygon(reg, c); return; }
        if (reg.Kind == MinimapRegionKind.Line)    { DrawLineRegion(reg, c); return; }
        if (reg.Kind == MinimapRegionKind.Crystal) { DrawCrystal(reg); return; }
        if (reg.Kind == MinimapRegionKind.Icon)    { if (reg.Style >= TeIconBase) DrawTwilightIcon(reg); else DrawPropIcon(reg); return; }   // .Moonveil / .Twilight
        if (reg.Kind == MinimapRegionKind.Ms)      { DrawMs(reg); return; }      // Midnight Sun marks (.Midnight.cs)
        if (reg.Kind == MinimapRegionKind.Text)
        {
            // Arena-local label (raid ring step numbers): white, dark-outlined, same size as the tile labels. Purge step
            // highlight: the CURRENT step is palette yellow and one size up, the other steps slate (dimmed).
            if (reg.Style >= 3) { DrawTwilightText(reg); return; }   // coloured / under-marker labels (.Twilight.cs)
            var (lx, ly) = L(reg.X, reg.Z);
            if (!string.IsNullOrEmpty(reg.Label))
                _r.Text(reg.Label!, lx, ly, K(reg.Style == 2 ? 5f : 4f),
                        reg.Style == 2 ? MechanicCalloutData.SlotColor(0) : reg.Style == 1 ? PressedC : White, outline: true);
            return;
        }
        var (ax, ay) = P(reg.X - reg.HalfX, reg.Z - reg.HalfZ);
        var (bx, by) = P(reg.X + reg.HalfX, reg.Z + reg.HalfZ);
        if (reg.Style >= 5) { DrawMirrorRect(reg.Style, ax, ay, bx, by, c); return; }   // wall block / outline (.Mirror.cs)
        if (reg.Style != 0) { DrawFloorCell(reg.Style, ax, ay, bx, by, reg.Label); return; }
        _r.FillRect(ax, ay, bx, by, c, 0.22f);
        _r.StrokeRect(MathF.Min(ax, bx), MathF.Min(ay, by), MathF.Max(ax, bx), MathF.Max(ay, by), K(1.5f), c, 0.9f);
        if (!string.IsNullOrEmpty(reg.Label))
        {
            var (tx, ty) = P(reg.X, reg.Z);
            // Tile labels ("1F".."3F"): plain white, dark-outlined, larger than the marker badges' numbers.
            _r.Text(reg.Label!, tx, ty, K(4f), White, outline: true);
        }
    }

    // Dead team member (upstream dead style, shape "x"): a dimmed × in the dead colour (#ef4444, opacity 0.35, stroke
    // max(1, r·0.5)), overriding mechanic colour / halo. The local player keeps its white ring and its arrow (dead colour).
    private void DrawDead(float x, float y, in MinimapDot d)
    {
        float r = d.Kind == MinimapDotKind.Local ? LocalR : MateR, half = r * 0.866f, w = MathF.Max(1f, r * 0.5f);
        _r.Line(x - half, y - half, x + half, y + half, w, BossC, DeadAlpha);
        _r.Line(x + half, y - half, x - half, y + half, w, BossC, DeadAlpha);
        if (d.Kind != MinimapDotKind.Local) return;
        _r.StrokeCircle(x, y, r + LocalRingW, LocalRingW, White, 1f);
        if (d.HasFacing) DrawFacing(x, y, d, BossC, r);
    }

    // drawLocalFacing: an arrowhead just outside the local ring pointing along the world facing. The screen heading
    // comes from projecting a point 1 world unit ahead (x + sin f, z + cos f) through the same projector, so the
    // scene's rotationQuarters / axis convention applies exactly as for positions. Base = r + ring + 3, length 7,
    // half-width 4 px, dot colour.
    private void DrawFacing(float x, float y, in MinimapDot d, ColorRgba c, float rr)
    {
        float rad = d.Facing * MathF.PI / 180f;
        var (ax, ay) = P(d.X + MathF.Sin(rad), d.Z + MathF.Cos(rad));
        float dx = ax - x, dy = ay - y, len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4f) return;
        dx /= len; dy /= len;
        float b = rr + LocalRingW + K(3f), tip = b + K(7f), hw = K(4f);
        _r.FillTriangle(x + dx * tip, y + dy * tip,
                        x + dx * b - dy * hw, y + dy * b + dx * hw,
                        x + dx * b + dy * hw, y + dy * b - dx * hw, c, 1f);
    }

    // drawSectorRegion: centre + arc points every ≤ 8° (≥ 6 steps), point = (x + sin·r, z + cos·r); fill 0.24,
    // outline 0.92 @ 1.5 px. A full 360° sector (orbs/pools) closes back through the centre like upstream's path.
    private float[] _poly = new float[2 * 64];

    // Style 3 = DANGER ZONE wedge (raid Spin Fan, approved option B): fill only at 0.45 in the region colour, no outline.
    private void DrawSector(in MinimapRegion reg, ColorRgba c)
    {
        if (reg.Style == 11) { DrawPxRing(reg, c); return; }          // px outline ring (Hidden Bomb footprint, .Moonveil.cs)
        if (reg.Style >= 7) { DrawTwilightSector(reg, c); return; }   // marker disc / dashed sector (.Twilight.cs)
        if (reg.Style >= 4) { DrawMirrorDisc(reg, c); return; }   // hatched / dashed / outline discs (.Mirror.cs)
        int n = SectorPoly(reg.X, reg.Z, reg.ROuter, reg.StartDeg, reg.EndDeg);
        if (reg.Style == 3) _r.FillPolygon(_poly, n, c, 0.45f);
        else FillStroke(n, c, 0.24f, 0.92f);
    }

    // Sector outline into _poly (apex + arc), world coords through the projector; returns the point count.
    private int SectorPoly(float x, float z, float radius, float startDeg, float endDeg)
    {
        int steps = Math.Max(6, (int)MathF.Ceiling(MathF.Abs(endDeg - startDeg) / 8f));
        int n = steps + 2;
        if (_poly.Length < 2 * n) _poly = new float[2 * n];
        (_poly[0], _poly[1]) = P(x, z);
        for (int i = 0; i <= steps; i++)
        {
            float rad = (startDeg + (endDeg - startDeg) * i / steps) * MathF.PI / 180f;
            (_poly[2 * (i + 1)], _poly[2 * (i + 1) + 1]) = P(x + MathF.Sin(rad) * radius, z + MathF.Cos(rad) * radius);
        }
        return n;
    }

    // Camera cone = the Sector path (same world-yaw convention / projection), fill only — no outline, so it stays a
    // soft hint under the dots instead of reading like a mechanic region.
    private void DrawCameraCone(in MinimapDot d)
    {
        if (_scale <= 0f) return;
        int n = SectorPoly(d.X, d.Z, K(CamConeRadiusPx) / _scale, d.CamYaw - CamConeHalfDeg, d.CamYaw + CamConeHalfDeg);
        _r.FillPolygon(_poly, n, White, CamConeAlpha);
    }

    private void DrawPolygon(in MinimapRegion reg, ColorRgba c)
    {
        var pts = reg.Points;
        if (pts == null || pts.Length < 6) return;
        int n = pts.Length / 2;
        if (_poly.Length < 2 * n) _poly = new float[2 * n];
        for (int i = 0; i < n; i++) (_poly[2 * i], _poly[2 * i + 1]) = P(pts[2 * i], pts[2 * i + 1]);
        // Style 3 = danger corridor (Golem Line, approved prototype B): translucent red fill only, like the danger tiles.
        if (reg.Style == 3) { _r.FillPolygon(_poly, n, MechanicCalloutData.SlotColor(3), 0.35f); return; }
        if (reg.Style >= 4) { DrawMirrorPolygon(n, reg.Style, c); return; }   // hatched strip / outline (.Mirror.cs)
        FillStroke(n, c, 0.24f, 0.92f);
    }

    private void FillStroke(int n, ColorRgba c, float fillA, float strokeA)
    {
        _r.FillPolygon(_poly, n, c, fillA);
        for (int i = 0, j = n - 1; i < n; j = i++)
            _r.Line(_poly[2 * j], _poly[2 * j + 1], _poly[2 * i], _poly[2 * i + 1], K(1.5f), c, strokeA);
    }

    // drawLineRegion: alpha 0.5, widthPx (default 2) — px at the base canvas, scaled like everything else.
    private void DrawLineRegion(in MinimapRegion reg, ColorRgba c)
    {
        var (sx, sy) = P(reg.X, reg.Z); var (ex, ey) = P(reg.X2, reg.Z2);
        if (reg.Style == 1) { DrawDashedLine(sx, sy, ex, ey, K(reg.WidthPx > 0 ? reg.WidthPx : 2f), c); return; }
        if (reg.Style >= 2) { DrawTwilightLine(reg, sx, sy, ex, ey, c); return; }   // grey × / strong / dim links (.Twilight.cs)
        _r.Line(sx, sy, ex, ey, K(reg.WidthPx > 0 ? reg.WidthPx : 2f), c, 0.5f);
    }

    // Team = circle (local white with a white ring, teammates sky-blue), mechanic colour overrides + halo;
    // everything else = upward triangle (boss red unless mechanic-coloured) — except the raid pinball ball, a large
    // outlined disc so it reads as a ball, not just another monster.
    private void DrawDot(in MinimapDot d)
    {
        if (d.Hidden) return;
        var (x, y) = PDot(d.X, d.Z);             // = P() unless the view clamps (Moonveil, .Moonveil.cs)
        if (d.Dead && d.Kind != MinimapDotKind.Monster) { DrawDead(x, y, d); return; }
        bool mech = d.Slot >= 0;
        var c = mech ? MechanicCalloutData.SlotColor(d.Slot)
              : d.Kind == MinimapDotKind.Local ? LocalC : d.Kind == MinimapDotKind.Teammate ? MateC : BossC;
        if (d.Kind == MinimapDotKind.Monster)
        {
            float r = MonsterR;
            if (d.Ball)
            {
                float br = r * 1.6f;
                _r.FillCircle(x, y, br + K(4f), c, 0.35f);                         // halo, like the player dots
                _r.FillCircle(x, y, br, c, 1f);
                _r.StrokeCircle(x, y, br, K(1.5f), Rgba(15, 15, 20, 1f), 0.95f);   // dark rim — reads on any tile
                return;
            }
            if (d.Small) { DrawSmallEnemy(x, y, r * 0.6f, c); return; }   // minor enemy marker (.Moonveil.cs)
            if (mech) _r.FillCircle(x, y, r + K(3f), c, 0.3f);
            _r.FillTriangle(x, y - r, x + r * 0.866f, y + r * 0.5f, x - r * 0.866f, y + r * 0.5f, c, 1f);
            return;
        }
        float rr = d.Kind == MinimapDotKind.Local ? LocalR : MateR;
        if (mech) _r.FillCircle(x, y, rr + K(4f), c, 0.35f);
        _r.FillCircle(x, y, rr, c, 1f);
        if (d.Kind == MinimapDotKind.Local)
        {
            _r.StrokeCircle(x, y, rr + LocalRingW, LocalRingW, White, 1f);
            if (d.HasFacing) DrawFacing(x, y, d, c, rr);
        }
    }
}

// World → canvas pixels, exactly upstream minimap-canvas.svelte makeProjector / rotateMapPoint / rotatedHalfExtents:
// PADDING 10, scale = min fit of the rotated half-extents, px = cx − z·scale, py = cy − x·scale (rotation 0: world
// +X up, +Z left). Pixel y grows DOWN.
internal readonly struct MinimapProjector
{
    public const float Pad = 10f;      // at the BASE canvas; scaled with the canvas so a resized map is the same picture
    public const int BasePx = 300;     // base canvas size ("Minimap size" 1.0×)
    public readonly float Scale, Cx, Cy, Ox, Oz;
    public readonly int Rot, Size;

    private MinimapProjector(float scale, float cx, float cy, int rot, int size, float ox, float oz)
    { Scale = scale; Cx = cx; Cy = cy; Rot = rot; Size = size; Ox = ox; Oz = oz; }

    // extraQuarters = the user's "Map rotation" (same convention as RotationQuarters: +1 = 90° COUNTER-clockwise on
    // screen — rot 0 has world +X up, rot 1 puts +X left), added on top of the arena's own orientation.
    public static MinimapProjector For(MinimapView v, int size, int extraQuarters = 0)
    {
        int rot = (((v.RotationQuarters + extraQuarters) % 4) + 4) % 4;
        bool quarter = rot % 2 == 1;
        float halfW = quarter ? v.HalfX : v.HalfZ, halfH = quarter ? v.HalfZ : v.HalfX;
        float pad = Pad * size / BasePx;
        float scale = MathF.Min((size - pad * 2) / (halfW * 2), (size - pad * 2) / (halfH * 2));
        return new MinimapProjector(scale, size / 2f, size / 2f, rot, size, v.OriginX, v.OriginZ);
    }

    // WORLD point (regions, dots) → pixels: localize against the arena origin first (upstream toArenaLocal).
    public (float X, float Y) Project(float x, float z) => ProjectLocal(x - Ox, z - Oz);

    // ARENA-LOCAL point (layout shapes, rings) → pixels.
    public (float X, float Y) ProjectLocal(float x, float z)
    {
        (x, z) = Rot switch { 1 => (-z, x), 2 => (-x, -z), 3 => (z, -x), _ => (x, z) };
        return (Cx - z * Scale, Cy - x * Scale);
    }

    // Canvas pixel → WORLD x/z: the exact inverse of Project (undo scale/centre, inverse rotation, add the origin).
    public (float X, float Z) Unproject(float px, float py)
    {
        float zr = (Cx - px) / Scale, xr = (Cy - py) / Scale;
        var (x, z) = Rot switch { 1 => (zr, -xr), 2 => (-xr, -zr), 3 => (-zr, xr), _ => (xr, zr) };
        return (x + Ox, z + Oz);
    }

    // A rect region's projected pixel box + where it sits relative to the canvas: 0 = fully inside, 1 = partly
    // clipped, 2 = entirely off-canvas (it rasterises to nothing) — the developer "Regions" readout (Minimap.Diag.cs).
    public (float X, float Y, float W, float H, int Clip) RectPx(in MinimapRegion r)
    {
        var (ax, ay) = Project(r.X - r.HalfX, r.Z - r.HalfZ);
        var (bx, by) = Project(r.X + r.HalfX, r.Z + r.HalfZ);
        float x0 = MathF.Min(ax, bx), y0 = MathF.Min(ay, by), x1 = MathF.Max(ax, bx), y1 = MathF.Max(ay, by);
        int clip = x1 <= 0 || y1 <= 0 || x0 >= Size || y0 >= Size ? 2
                 : x0 < 0 || y0 < 0 || x1 > Size || y1 > Size ? 1 : 0;
        return (x0, y0, x1 - x0, y1 - y0, clip);
    }
}
