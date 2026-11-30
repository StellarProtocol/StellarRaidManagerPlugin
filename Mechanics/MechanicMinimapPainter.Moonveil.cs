using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Painter additions for Illusory Moonveil Wilds (approved prototype raidmanager-moonveil-hideseek.html §3):
//   • Room-square CLAMP (spec "anything outside clamps to the edge"; whole room since 2026-11-30): with
//     MinimapView.ClampHalfX/Z > 0, a dot or prop icon outside that square around the arena origin is drawn on its
//     edge (each axis clamped). Regions are not clamped (their geometry is real).
//   • Prop ICONS (MinimapRegionKind.Icon): the pre-drawn pictogram sprite (MinimapPropIcons — rasterised from the
//     approved SVG at this exact size, never scaled), centred on the prop; a teammate's prop gets the prototype's
//     sky-blue ring (r 11.5, 2.4 px) and the slightly smaller icon (r 9 vs a decoy's r 10). Base px × _k like
//     everything else in the painter.
internal sealed partial class MechanicMinimapPainter
{
    private float _clampX, _clampZ;
    private const float PropIconR = 10f, MatePropIconR = 9f, MatePropRingR = 11.5f, MatePropRingW = 2.4f;

    // World point → pixels, pulled onto the clamp square's edge when it lies outside (else exactly P()).
    private (float X, float Y) PDot(float x, float z)
    {
        if (_clampX <= 0f || _clampZ <= 0f) return P(x, z);
        float lx = x - _p.Ox, lz = z - _p.Oz;
        if (MathF.Abs(lx) <= _clampX && MathF.Abs(lz) <= _clampZ) return P(x, z);
        return _p.ProjectLocal(Math.Clamp(lx, -_clampX, _clampX), Math.Clamp(lz, -_clampZ, _clampZ));
    }

    // Minor enemy (MinimapDot.Small — Moonveil Illusion Clones at the start of their arrow lines): the boss's upward
    // triangle at the caller's reduced size (0.6×), same red, with a dark outline and no halo, so it reads as "an enemy,
    // not the boss". Drawn with the dots, i.e. above every region (the clone lines).
    private static readonly ColorRgba EnemyEdge = Rgba(15, 15, 20, 1f);

    private void DrawSmallEnemy(float x, float y, float r, ColorRgba c)
    {
        float ax = x, ay = y - r, bx = x + r * 0.866f, by = y + r * 0.5f, cx = x - r * 0.866f, cy = y + r * 0.5f;
        _r.FillTriangle(ax, ay, bx, by, cx, cy, c, 1f);
        float w = K(1.25f);
        _r.Line(ax, ay, bx, by, w, EnemyEdge, 0.95f);
        _r.Line(bx, by, cx, cy, w, EnemyEdge, 0.95f);
        _r.Line(cx, cy, ax, ay, w, EnemyEdge, 0.95f);
    }

    private void DrawPropIcon(in MinimapRegion reg)
    {
        if ((uint)reg.Style >= MinimapPropIcons.Count) return;
        var (cx, cy) = PDot(reg.X, reg.Z);
        bool mate = reg.HalfX > 0f;
        if (mate) _r.StrokeCircle(cx, cy, K(MatePropRingR), K(MatePropRingW), MateC, 1f);
        int d = Math.Max(6, (int)MathF.Round(2f * K(mate ? MatePropIconR : PropIconR)));
        var spr = MinimapPropIcons.Get(reg.Style, d);
        int x0 = (int)MathF.Round(cx - d / 2f), y0 = (int)MathF.Round(cy - d / 2f);
        for (int y = 0; y < d; y++)
            for (int x = 0; x < d; x++)
            {
                var c = spr[y * d + x];
                if (c.A > 0f) _r.BlendPixel(x0 + x, y0 + y, c, c.A);
            }
    }
}
