using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Hidden Bomb minimap EVENT VIEW (approved prototype _scratch/prototypes/moonveil-hidden-bomb.html, with the user's later
// changes: footprints open in ANY order → no numbers, the target is the NEAREST unopened footprint). It takes over the
// Moonveil minimap only while an event is live and the local player is within MvbGateR of the view centre; the boss-room
// view (Minimap.Moonveil.cs) is untouched otherwise. View = centre of the footprints + bomb bounding box, radius = the
// farthest of them + MvbViewMargin (min MvbViewMinR), north as in the boss room (rotation 0), party dots clamped onto
// the view circle (ClampR). Recomputed only when a position joins (_mvbViewN), so the painter's base layer re-bakes
// once per change, not per scan. Layer order (first = bottom):
//   faint grey dashed trail bomb → footprints (nearest-neighbour chain from the footprint nearest the bomb, outward)
//   → green links between consecutive OPENED chain neighbours → green dots (opened) → grey rings (unopened)
//   → yellow reveal circle (r MvFootRevealR, Style 6 full circle — no radius line) + yellow dot on the nearest unopened
//   → yellow line you → that footprint (→ the bomb once it is out) → bomb: grey dashed ring + "?" while hidden, red
//   ring + light fill + "B" when out → party dots (sky-blue) / you (white arrow). Map words stay English (house rule).
internal sealed partial class MechanicCalloutTracker
{
    private const float MvbViewMinR = 20f, MvbViewMargin = 5f, MvbGateR = 40f;
    private const float MvbBombMarkR = 1.6f;            // bomb marker ring radius (world m, display only)
    private const float MvbFootDotPx = 4.5f, MvbTargetDotPx = 5f, MvbFootRingPx = 4.5f;   // base px (prototype r 5 / 4.5)
    private const float MvbTextScale = 2.4f;            // "?" / "B" raster-font scale

    private float _mvbCx, _mvbCz, _mvbR;
    private int _mvbViewN = -1;                          // positioned points the view / chain were built from
    private readonly List<int> _mvbChain = new();        // footprint indices, bomb end first
    private readonly bool[] _mvbUsedIdx = new bool[MvbMaxFeet];
    private Func<McEnt, bool>? _mvbInArea;                // cached AddDots filter (no per-scan delegate allocation)

    // Event view wanted this scan (Minimap.Moonveil.cs checks it before the boss-room view).
    private bool MvbMapWanted() =>
        _mvbLive && _mvbR > 0f && _hasLocalPos && MjInCircle(_localPos.x, _localPos.z, _mvbCx, _mvbCz, MvbGateR);

    private void MvbUpdateView()
    {
        int n = _mvbBombPos ? 1 : 0;
        foreach (var f in _mvbFeet) if (f.HasPos) n++;
        if (n == _mvbViewN) return;
        _mvbViewN = n;
        if (n == 0) { _mvbR = 0f; _mvbChain.Clear(); return; }
        float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        void Grow(float x, float z) { x0 = MathF.Min(x0, x); x1 = MathF.Max(x1, x); z0 = MathF.Min(z0, z); z1 = MathF.Max(z1, z); }
        if (_mvbBombPos) Grow(_mvbBombX, _mvbBombZ);
        foreach (var f in _mvbFeet) if (f.HasPos) Grow(f.X, f.Z);
        _mvbCx = (x0 + x1) / 2f; _mvbCz = (z0 + z1) / 2f;
        float far = _mvbBombPos ? MjDist(_mvbCx, _mvbCz, _mvbBombX, _mvbBombZ) : 0f;
        foreach (var f in _mvbFeet) if (f.HasPos) far = MathF.Max(far, MjDist(_mvbCx, _mvbCz, f.X, f.Z));
        _mvbR = MathF.Max(MvbViewMinR, far + MvbViewMargin);
        MvbBuildChain();
        if (McDiag.Logs) MvLog($"bomb view centre ({MjF1(_mvbCx)},{MjF1(_mvbCz)}) r={MjF1(_mvbR)} points={n}");
    }

    // Trail order: start at the footprint nearest the bomb (or the first one while the bomb is unknown), then walk to the
    // nearest unvisited footprint each step.
    private void MvbBuildChain()
    {
        _mvbChain.Clear();
        Array.Clear(_mvbUsedIdx);
        int cur = _mvbBombPos ? MvbNearest(_mvbBombX, _mvbBombZ, false, out _) : MvbFirstPositioned();
        while (cur >= 0)
        {
            _mvbChain.Add(cur);
            _mvbUsedIdx[cur] = true;
            var c = _mvbFeet[cur];
            int next = -1;
            float bd = float.MaxValue;
            for (int i = 0; i < _mvbFeet.Count; i++)
            {
                var f = _mvbFeet[i];
                if (_mvbUsedIdx[i] || !f.HasPos) continue;
                float dx = f.X - c.X, dz = f.Z - c.Z, d2 = dx * dx + dz * dz;
                if (d2 < bd) { bd = d2; next = i; }
            }
            cur = next;
        }
    }

    private int MvbFirstPositioned()
    {
        for (int i = 0; i < _mvbFeet.Count; i++) if (_mvbFeet[i].HasPos) return i;
        return -1;
    }

    private bool BuildMoonveilBombMap()
    {
        ClearMap();
        _map.HalfX = _map.HalfZ = _mvbR;
        _map.OriginX = _mvbCx; _map.OriginZ = _mvbCz;
        _map.RotationQuarters = 0;
        _map.LayoutKey = "moonveil:bomb";
        _map.ClampR = _mvbR;
        const int green = 1, yellow = 0, red = 3, grey = MechanicCalloutData.GreySlot;

        // Trail (orientation only): bomb → chain, dashed grey.
        bool hasPrev = _mvbBombPos;
        float px = _mvbBombX, pz = _mvbBombZ;
        foreach (int i in _mvbChain)
        {
            var f = _mvbFeet[i];
            if (hasPrev) _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Line, X = px, Z = pz, X2 = f.X, Z2 = f.Z,
                                                              WidthPx = 1.5f, Color = grey, Style = 1 });
            px = f.X; pz = f.Z; hasPrev = true;
        }
        // Solid green links between consecutive opened neighbours.
        for (int k = 1; k < _mvbChain.Count; k++)
        {
            var a = _mvbFeet[_mvbChain[k - 1]]; var b = _mvbFeet[_mvbChain[k]];
            if (a.Opened && b.Opened)
                _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Line, X = a.X, Z = a.Z, X2 = b.X, Z2 = b.Z,
                                                     WidthPx = 2.5f, Color = green, Style = 3 });
        }
        foreach (var f in _mvbFeet)
        {
            if (!f.HasPos) continue;
            var d = MinimapRegion.Disc(f.X, f.Z, 0.5f, f.Opened ? green : grey);
            d.Style = f.Opened ? 7 : 11;                 // 7 = solid marker dot, 11 = px outline ring (painter .Moonveil.cs)
            d.HalfX = f.Opened ? MvbFootDotPx : MvbFootRingPx;
            _map.Regions.Add(d);
        }

        // Target: the nearest unopened footprint (yellow circle + dot), or the bomb once it is out.
        bool line = false;
        float tx = 0f, tz = 0f;
        int t = !_mvbOut && _hasLocalPos ? MvbNearest(_localPos.x, _localPos.z, true, out _) : -1;
        if (t >= 0)
        {
            var f = _mvbFeet[t];
            var c = MinimapRegion.Disc(f.X, f.Z, MvFootRevealR, yellow);
            c.Style = 6;                                 // light fill + outline, full circle (no radius line)
            _map.Regions.Add(c);
            var d = MinimapRegion.Disc(f.X, f.Z, 0.5f, yellow);
            d.Style = 7; d.HalfX = MvbTargetDotPx;
            _map.Regions.Add(d);
            tx = f.X; tz = f.Z; line = true;
        }
        else if (_mvbOut && _mvbBombPos) { tx = _mvbBombX; tz = _mvbBombZ; line = true; }
        if (line && _hasLocalPos)
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Line, X = _localPos.x, Z = _localPos.z, X2 = tx, Z2 = tz,
                                                 WidthPx = 2f, Color = yellow, Style = 3 });

        if (_mvbBombPos)
        {
            var m = MinimapRegion.Disc(_mvbBombX, _mvbBombZ, MvbBombMarkR, _mvbOut ? red : grey);
            m.Style = _mvbOut ? 6 : 5;                   // red ring + light fill / grey dashed ring
            _map.Regions.Add(m);
            var label = MinimapRegion.Text(_mvbBombX - _mvbCx, _mvbBombZ - _mvbCz, _mvbOut ? "B" : "?");
            label.Style = 3; label.Color = _mvbOut ? red : grey; label.HalfX = MvbTextScale;   // region-colour label
            _map.Regions.Add(label);
        }

        AddDots(_mvbInArea ??= e => e.IsPlayer);         // party sky-blue, you = white arrow; monsters never drawn here
        return true;
    }
}
