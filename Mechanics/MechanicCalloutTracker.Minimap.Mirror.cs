using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mirror Judgment boss-room minimap (approved prototype, SPEC_mirror_judgment.md "Minimap"). The disc outline (r 21.4)
// comes from MinimapArenas.Mirror; the WINDOW only renders while the local player is inside the arena gate
// (MinimapArenaSpec.HideOutside — false → no view → the map window's ShouldRender hides it; layout editing still shows
// the test view). Layer order (first = bottom): area dangers (star-track squares, ring / beam areas, circles, fire,
// tornadoes, walls) → mirror slots + lit outlines + ring plan markers → per-player mark shapes and lines → dots.
// Colours follow the palette rule: shapes ON a player are yellow / red / purple / green-red tether (never blue / white);
// mirrors are objects → blue allowed, lit = amber outline.
// Polygons reuse pooled float[8] arrays (one per strip, recycled every build — the view is rebuilt wholesale and painted
// on the same thread), so a build allocates nothing per scan.
internal sealed partial class MechanicCalloutTracker
{
    private const float MjMirrorLongM = 2.4f, MjMirrorShortM = 0.8f;   // mirror rectangle half-size (tangent × radial)
    private const float MjPlanMarkerR = 3f;                             // Mirror Ring plan marker ring radius
    private readonly List<float[]> _mjPolys = new();
    private int _mjPolyUsed;

    private bool BuildMirrorMap()
    {
        ClearMap();
        var spec = MinimapArenas.Mirror;
        if (spec.HideOutside && !(_hasLocalPos && spec.InGate(_localPos.x, _localPos.y, _localPos.z))) return false;
        spec.Apply(_map);
        _mjPolyUsed = 0;
        long now = Environment.TickCount64;

        AddStarRegions();                         // B5 safe-zone squares (.Mirror.Star.cs)
        AddRingRegions(now);                      // Mirror Ring live danger annuli
        AddBeamRegions(now);                      // Mirror Beam step-1 lines / step-2 strips
        AddIceRegions(now);                       // tornadoes, walls, big circles, ground fire (.Mirror.Ice.cs)
        AddMirrorSlots(now);                      // mirrors + lit outline + ring plan markers
        AddMarkRegions();                         // Spread / Tank / Blizzard (+ hint) / Ice Tether

        AddDots(e => InSpecArena(spec, e), e => e.MonsterId == 34000 ? 3 : -1);
        return true;
    }

    private float[] MjPoly()
    {
        if (_mjPolyUsed == _mjPolys.Count) _mjPolys.Add(new float[8]);
        return _mjPolys[_mjPolyUsed++];
    }

    // Strip polygon of width w from (x0, z0) along unit (dx, dz) for len, into a pooled array.
    private float[] MjStripPoly(float x0, float z0, float dx, float dz, float len, float w)
    {
        var p = MjPoly();
        float hw = w / 2f, nx = dz * hw, nz = -dx * hw, ex = x0 + dx * len, ez = z0 + dz * len;
        p[0] = x0 + nx; p[1] = z0 + nz; p[2] = ex + nx; p[3] = ez + nz;
        p[4] = ex - nx; p[5] = ez - nz; p[6] = x0 - nx; p[7] = z0 - nz;
        return p;
    }

    private void AddRingRegions(long now)
    {
        long ms = (long)(MjRingSec * 1000f);
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjRingDummy || !e.HasPos || now - MjSince(e) >= ms) continue;
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Ring, X = e.Pos.x, Z = e.Pos.z, RInner = MjRingInnerM,
                                                 ROuter = MjRingOuterM, ClipR = MjArenaR, Color = 3, Style = 4 });
        }
    }

    private void AddBeamRegions(long now)
    {
        var cy = _beam;
        if (cy != null && now < cy.Fire1)
            foreach (var kv in cy.Target)
            {
                if (Ent(kv.Key) is not { HasPos: true } c) continue;
                float dx, dz, len;
                if (kv.Value != 0 && Ent(kv.Value) is { HasPos: true } t)
                {
                    dx = t.Pos.x - c.Pos.x; dz = t.Pos.z - c.Pos.z; len = MathF.Sqrt(dx * dx + dz * dz);
                    if (len < 0.5f) continue;
                    dx /= len; dz /= len;
                }
                else if (!float.IsNaN(c.Facing)) { (dx, dz) = MjDir(c.Facing); len = MjRepeatLenM; }   // no target yet: its aim
                else continue;
                _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon,
                                                     Points = MjStripPoly(c.Pos.x, c.Pos.z, dx, dz, len, MjBeamWidthM), Color = 3, Style = 3 });
            }
        if (_repeatT0 <= 0) return;
        long repMs = (long)(MjRepeatSec * 1000f);
        int done = 0;                                // one strip per mirror slot (3 dummies per lit mirror)
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != MjRepeatDummy || !e.HasPos || now - MjSince(e) >= repMs) continue;
            int s = MjSlotOf(e.Pos.x, e.Pos.z);
            if (s >= 0) { if ((done & (1 << s)) != 0) continue; done |= 1 << s; }
            if (!RepeatStrip(e.Pos.x, e.Pos.z, out float x0, out float z0, out float dx, out float dz)) continue;
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon,
                                                 Points = MjStripPoly(x0, z0, dx, dz, MjRepeatLenM, MjRepeatWidthM), Color = 3, Style = 4 });
        }
    }

    // Six mirror rectangles (tangent to the slot circle), amber outline while lit; ring plan markers while planning.
    private void AddMirrorSlots(long now)
    {
        bool plan = now < _ringPlanUntil && _ringT0 == 0;
        for (int s = 0; s < 6; s++)
        {
            float x = MjSlotX[s], z = MjSlotZ[s];
            float rx = x - MjCx, rz = z - MjCz, rl = MathF.Sqrt(rx * rx + rz * rz);
            rx /= rl; rz /= rl;                                  // radial unit; tangent = (−rz, rx)
            float tx = -rz, tz = rx;
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon, Points = MjRectPoly(x, z, tx, tz, rx, rz, MjMirrorLongM, MjMirrorShortM),
                                                 Color = MechanicCalloutData.BlueSlot });
            if (_mjLit[s])
                _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon, Style = 5, Color = 11,
                                                     Points = MjRectPoly(x, z, tx, tz, rx, rz, MjMirrorLongM + 0.8f, MjMirrorShortM + 0.8f) });
            if (plan && _mjLit[s])
            {
                var m = MinimapRegion.Disc(x, z, MjPlanMarkerR, _ringBlocked[s] ? 1 : 3);
                m.Style = 6;
                _map.Regions.Add(m);
            }
        }
    }

    private float[] MjRectPoly(float x, float z, float tx, float tz, float rx, float rz, float ht, float hr)
    {
        var p = MjPoly();
        p[0] = x + tx * ht + rx * hr; p[1] = z + tz * ht + rz * hr;
        p[2] = x - tx * ht + rx * hr; p[3] = z - tz * ht + rz * hr;
        p[4] = x - tx * ht - rx * hr; p[5] = z - tz * ht - rz * hr;
        p[6] = x + tx * ht - rx * hr; p[7] = z + tz * ht - rz * hr;
        return p;
    }

    // Shapes on marked players — drawn only while each mark's row is counting.
    private void AddMarkRegions()
    {
        foreach (var b in _buffs)
        {
            if (Ent(b.Target) is not { IsPlayer: true, HasPos: true } p) continue;
            switch (b.BaseId)
            {
                case MjSpreadBuff when MjRowLive(MjKeySpread):
                    _map.Regions.Add(MinimapRegion.Disc(p.Pos.x, p.Pos.z, MjSpreadR, 0));
                    break;
                case MjTankBuff when MjRowLive(MjKeyTank):
                    _map.Regions.Add(MinimapRegion.Disc(p.Pos.x, p.Pos.z, MjTankR, 3));
                    break;
                case MjBlizzardBuff when MjRowLive(MjKeyBlizzard):
                {
                    _map.Regions.Add(MinimapRegion.Disc(p.Pos.x, p.Pos.z, MjBlizzardStormR, 9));
                    int s = NearestLitSlot(p.Pos.x, p.Pos.z);
                    if (s >= 0)
                    {
                        var l = MinimapRegion.Line(p.Pos.x, p.Pos.z, MjSlotX[s], MjSlotZ[s], 9, 2f);
                        l.Style = 1;                                         // dashed hint
                        _map.Regions.Add(l);
                    }
                    break;
                }
                case MjTetherBuff:
                {
                    var through = TetherThroughStorm(b);
                    if (through == null || Ent(b.Fire) is not { } c) break;
                    _map.Regions.Add(MinimapRegion.Line(c.Pos.x, c.Pos.z, p.Pos.x, p.Pos.z, through.Value ? 1 : 3, 3f));
                    break;
                }
            }
        }
    }

    private int NearestLitSlot(float x, float z)
    {
        int best = -1; float bestD = float.MaxValue;
        for (int s = 0; s < 6; s++)
        {
            if (!_mjLit[s]) continue;
            float d = MjDist(x, z, MjSlotX[s], MjSlotZ[s]);
            if (d < bestD) { bestD = d; best = s; }
        }
        return best;
    }
}
