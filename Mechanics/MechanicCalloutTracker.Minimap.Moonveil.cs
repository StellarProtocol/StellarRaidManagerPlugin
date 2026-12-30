using System;

namespace Stellar.RaidManager;

// Illusory Moonveil Wilds boss-room minimap (spec SPEC_moonveil.md "Minimap" + the approved Hide and Seek prototype §3).
// View = the measured circular boss-room wall (MinimapArenas.Moonveil; edge walk 2026-11-30, test 2); dots and prop
// icons outside it are drawn ON the wall (MinimapView.ClampR → painter). Icons keep their pixel
// size (pre-drawn at that exact size); world-sized circles simply draw smaller. The WINDOW only renders while the local
// player is inside the boss ROOM
// (HideOutside gate = the wall + 4 m — the same per-arena opt-in as Mirror Judgment). Mobbing rooms: no map.
// Layer order (first = bottom): Valor Cyclone "stand here" circle (last 5 s: hatched red + "OUT n") → Hide and Seek need / avoid circles → Iaido strips →
// Guitar Rings → bomb circles + Big Circle → gift markers → Illusion Clone lines → prop icons (decoys, then teammates')
// → the local player's dashed verdict ring → dots (boss red, party sky-blue, you = white arrow). Each shape lives exactly
// as long as its countdown (fired from its warn start — Rules.Moonveil*.cs). Colours follow the palette rule: shapes on
// a player are red / yellow / green-red lines (never blue / white); the Silver Gift is an object → white allowed.
internal sealed partial class MechanicCalloutTracker
{
    private bool BuildMoonveilMap()
    {
        if (MvbMapWanted()) return BuildMoonveilBombMap();   // Hidden Bomb event view takes over while live + near (.Bomb.cs)
        ClearMap();
        var spec = MinimapArenas.Moonveil;
        if (spec.HideOutside && !(_hasLocalPos && spec.InGate(_localPos.x, _localPos.y, _localPos.z))) return false;
        spec.Apply(_map);
        _map.ClampR = MvRoomR;                             // dots / icons beyond the wall → on it
        _mjPolyUsed = 0;                                   // pooled strip polygons (Minimap.Mirror.cs MjPoly)
        long now = Environment.TickCount64;

        if (_mvBlast.Hot && _mvBlast.HasPos)
        {
            // About to explode: hatched danger disc + the seconds left above the boss (words on the map stay English).
            var hot = MinimapRegion.Disc(_mvBlast.X, _mvBlast.Z, CycloneBlast.RadiusM, 3);
            hot.Style = 4;
            _map.Regions.Add(hot);
            var t = MinimapRegion.Text(_mvBlast.X - spec.Cx, _mvBlast.Z - spec.Cz, MvOutText[Math.Min(_mvBlast.Secs, MvOutText.Length) - 1]);
            t.Style = 5; t.ROuter = MvCycloneOutTextM; t.Color = MechanicCalloutData.IceSlot;   // Style 5 = lifted on screen, any map rotation
            _map.Regions.Add(t);
        }
        else if (_mvBlast.Live && _mvBlast.HasPos)
        {
            // NON-danger "stand here": mechanic-colour outline + light fill, never hatched. Style 6 = full-circle outline;
            // the default sector style outlines the apex too, which drew a centre→edge radius line (test 1).
            var cyc = MinimapRegion.Disc(_mvBlast.X, _mvBlast.Z, CycloneBlast.RadiusM, 9);   // purple (user)
            cyc.Style = 6;
            _map.Regions.Add(cyc);
        }
        bool hide = MvHideLive(now);
        if (hide) { CollectProps(); AddPropCircles(); }
        AddIaidoRegions(now);
        AddRingRegionsMv(now);
        AddBombRegions(now);
        foreach (var g in _mvGifts)
        {
            var m = MinimapRegion.Disc(g.X, g.Z, MvGiftMarkR, g.Silver ? MechanicCalloutData.IceSlot : 11);
            m.Style = 6;                                   // outline marker (Mirror Judgment plan-marker style)
            _map.Regions.Add(m);
        }
        AddCloneLines(now);
        AddCycloneExit();
        if (hide) AddPropIcons();

        // Boss = red; an Illusion Clone = a small red enemy marker, only while its arrow line is drawn (_mvLineClones).
        AddDots(e => InSpecArena(spec, e), e => e.MonsterId == MvBoss || _mvLineClones.Contains(e.Uuid) ? 3 : -1,
                smallMonster: e => e.MonsterId == MvClone);
        return true;
    }

    private static readonly string[] MvOutText = { "OUT 1", "OUT 2", "OUT 3", "OUT 4", "OUT 5" };   // no per-scan formatting

    // GET OUT's nearest way out: green dashed line from the player, only while that card is the one showing.
    private void AddCycloneExit()
    {
        if (MoonveilMoveAct != MvActGetOut || MoonveilMoveName.Length == 0 || !_hasLocalPos) return;
        var (x, z) = _mvBlast.Exit(_localPos.x, _localPos.z, MvRoomCx, MvRoomCz, MvRoomWalkR);
        var l = MinimapRegion.Line(_localPos.x, _localPos.z, x, z, 1);
        l.Style = 1;
        _map.Regions.Add(l);
    }

    // Need = green circle (default disc), avoid = hatched red (Style 4), both r 5 around each matching prop.
    private void AddPropCircles()
    {
        int prop = HideSeekProp;
        if (prop < 0) return;
        int need = MvNeed(prop), avoid = MvAvoid(prop);
        foreach (var p in _mvProps)
        {
            int bit = 1 << p.Prop;
            if ((avoid & bit) != 0)
            {
                var d = MinimapRegion.Disc(p.X, p.Z, MvPropR, 3);
                d.Style = 4;
                _map.Regions.Add(d);
            }
            if ((need & bit) != 0)
            {
                var n = MinimapRegion.Disc(p.X, p.Z, MvPropR, 1);
                n.Style = 6;   // full-circle outline; the default sector style drew a centre→edge line (test 3)
                _map.Regions.Add(n);
            }
        }
    }

    // Decoys first, teammates' props on top (with their sky-blue ring), then the local player's dashed 5 m ring in the
    // game's verdict colour (green / red; amber while there is no verdict).
    private void AddPropIcons()
    {
        foreach (var p in _mvProps) if (!p.Mate) _map.Regions.Add(MinimapRegion.Icon(p.X, p.Z, p.Prop, false));
        foreach (var p in _mvProps) if (p.Mate) _map.Regions.Add(MinimapRegion.Icon(p.X, p.Z, p.Prop, true));
        if (!HideSeekActive || !_hasLocalPos) return;
        var ring = MinimapRegion.Disc(_localPos.x, _localPos.z, MvPropR, HideSeekVerdict == 1 ? 1 : HideSeekVerdict == 0 ? 3 : 11);
        ring.Style = 5;
        _map.Regions.Add(ring);
    }

    private void AddIaidoRegions(long now)
    {
        long ms = (long)(MvIaidoSec * 1000f);
        foreach (var s in _mvIaido)
        {
            if (s.T0 + ms <= now || !s.HasPos || float.IsNaN(s.Yaw)) continue;
            var (dx, dz) = MjDir(s.Yaw);
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon, Style = 4, Color = 3,
                                                 Points = MjStripPoly(s.X, s.Z, dx, dz, MvIaidoLenM, MvIaidoWidthM) });
        }
    }

    // Guitar Rings: the live ring(s) hatched — inner disc as a hatched disc, middle / outer as hatched annuli (no clip —
    // the outer r 20 lies inside the r 27.5 wall).
    private void AddRingRegionsMv(long now)
    {
        long ms = (long)(MvRingSec * 1000f);
        foreach (var s in _mvRings)
        {
            if (s.T0 + ms <= now || !s.HasPos) continue;
            int band = RingBand(s.Show);
            if (MvRingIn[band] < 0f)
            {
                var d = MinimapRegion.Disc(s.X, s.Z, MvRingOut[band], 3);
                d.Style = 4;
                _map.Regions.Add(d);
                continue;
            }
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Ring, X = s.X, Z = s.Z, RInner = MvRingIn[band],
                                                 ROuter = MvRingOut[band], Color = 3, Style = 4 });   // no clip: the room view holds r 20
        }
    }

    private void AddBombRegions(long now)
    {
        long ms = MvBombMs;
        foreach (var s in _mvBombs)
        {
            if (s.T0 + ms <= now || !MvPos(s.Host, out float x, out float z)) continue;   // follows the target live
            var d = MinimapRegion.Disc(x, z, MvBombR, 3);
            d.Style = 4;
            _map.Regions.Add(d);
        }
        if (MvBigLive(now) && _mvBigPos)
        {
            var d = MinimapRegion.Disc(_mvBigX, _mvBigZ, MvBigCircleR, 3);
            d.Style = 4;
            _map.Regions.Add(d);
        }
    }

    // Illusion Clones: clone → target line, green when a teammate stands on it (arrow intercepted), red when not.
    // Clones whose line is drawn this build (their markers go on top as dots). Reused set — no per-scan allocation.
    private readonly System.Collections.Generic.HashSet<long> _mvLineClones = new();

    // Until the arrow FIRES (create + 3.0 s) each line follows live; from then on it is drawn FROZEN at its last live pose
    // and green / red state (the arrow is already flying — user, test 2). Keyed per lock buff (target, buff uuid);
    // entries are dropped once no lock is live (reused dictionary, cleared — no per-scan allocation).
    private readonly System.Collections.Generic.Dictionary<(long, int), (float Cx, float Cz, float Tx, float Tz, bool Blocked)> _mvCloneFrozen = new();

    private void AddCloneLines(long now)
    {
        _mvLineClones.Clear();
        bool any = false;
        foreach (var b in _buffs)
        {
            if (!MvCloneLive(b, now) || Ent(b.Target) is not { IsPlayer: true }) continue;
            any = true;
            var key = (b.Target, b.BuffUuid);
            bool fired = now >= MjBuffTick(b, now) + (long)(MvCloneFireSec * 1000f);
            float cx, cz, tx, tz; bool blk;
            if (fired && _mvCloneFrozen.TryGetValue(key, out var fz)) { cx = fz.Cx; cz = fz.Cz; tx = fz.Tx; tz = fz.Tz; blk = fz.Blocked; }
            else
            {
                var blocked = CloneLineBlocked(b, out cx, out cz, out tx, out tz);
                if (blocked == null) continue;
                blk = blocked.Value;
                if (!fired) _mvCloneFrozen[key] = (cx, cz, tx, tz, blk);
            }
            _map.Regions.Add(MinimapRegion.Line(cx, cz, tx, tz, blk ? 1 : 3, 3f));
            _mvLineClones.Add(b.Fire);
        }
        if (!any) _mvCloneFrozen.Clear();
    }
}
