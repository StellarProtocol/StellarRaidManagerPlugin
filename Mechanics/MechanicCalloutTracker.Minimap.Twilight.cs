using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Twilight's Edge boss-room minimap (spec "Boss-room minimap" + the approved prototype §0–§6). View = MinimapArenas.Twilight:
// circle r 34.7 at (0, 0), north up, the rune wheel's three turning zones as faint bands (static base layer). The WINDOW
// only renders while the local player is on the platform (HideOutside, like Mirror Judgment / Moonveil).
// Layer order (first = bottom): Frontal Cleave cone → Scissor Chop box → Light Spear circles → Pacman fans + safe notches
// → phantom links (per wave; rings around you strong, the others dimmed) → dead-phantom × → phantom dots → spear icons
// → dots (boss red, party sky-blue, you = white arrow) → labels (SAFE / mark numbers / BREACH / spear seconds).
// Rune Wheel (MinimapView.Wheel while one runs, MechanicMinimapPainter.Wheel.cs): emphasised zone bands in the base layer,
// spoke + error arcs over the regions, diamonds + pills on top of everything.
// Colours: shapes on a player are orange / red (never blue / white — palette rule); the chop box is a zone → cyan.
// Map words use the 3×5 raster font (Latin capitals only): a translation it cannot draw falls back to English.
internal sealed partial class MechanicCalloutTracker
{
    private bool BuildTwilightMap()
    {
        ClearMap();
        var spec = MinimapArenas.Twilight;
        if (spec.HideOutside && !(_hasLocalPos && spec.InGate(_localPos.x, _localPos.y, _localPos.z))) return false;
        spec.Apply(_map);
        // Rune Wheel overlay ON this map (approved prototype §5, user 2026-12-14 — replaced the separate close-up window):
        // emphasised zone bands + target-rune diamonds / spoke / arcs / pills, drawn by MechanicMinimapPainter.Wheel.cs.
        // Phase I only (spec SPEC_midnight_sun.md): the wheel bands are drawn only while Lampsis 103400 is here — the Phase
        // II boss (Midnight Sun) fights on the same platform, where the OUTER / MIDDLE / INNER bands mean nothing.
        bool p1 = TeFind(TeBoss) != null;
        TeWheelGate(_map, p1);
        if (Wheel.Active && p1) _map.Wheel = Wheel;
        _mjPolyUsed = 0;                                  // pooled strip polygons (Minimap.Mirror.cs MjPoly)
        long now = Environment.TickCount64;

        foreach (var c in _teCleaves)
            if (c.T0 + (long)(TeCleaveSec * 1000f) > now && c.HasPos && !float.IsNaN(c.Yaw))
                _map.Regions.Add(MinimapRegion.Sector(c.X, c.Z, TeCleaveR, c.Yaw - TeCleaveHalfDeg, c.Yaw + TeCleaveHalfDeg, 6));
        foreach (var c in _teChops)
        {
            if (c.T0 + (long)(TeChopSec * 1000f) <= now || !c.HasPos || float.IsNaN(c.Yaw)) continue;
            var (dx, dz) = MjDir(c.Yaw);
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Polygon, Color = MechanicCalloutData.CyanSlot,
                                                 Points = MjStripPoly(c.X, c.Z, dx, dz, TeChopLenM, TeChopWidthM) });
        }
        if (_teSpearMarks.Count > 0 && now < TeSpearLand)
            foreach (var m in _teSpearMarks)
            {
                float x = m.X, z = m.Z;
                if (Ent(m.Target) is { HasPos: true } p && now < m.Create + 3000) { x = p.Pos.x; z = p.Pos.z; }
                if (!m.HasPos && !(Ent(m.Target)?.HasPos ?? false)) continue;
                var d = MinimapRegion.Disc(x, z, TeSpearR, 3);
                d.Style = 6;                               // full circle + outline (the default sector draws an apex line)
                _map.Regions.Add(d);
            }
        AddPacmanRegions(now);
        AddPhantomRegions();
        foreach (var s in _teSpears.Values)
        {
            if (!s.HasPos) continue;
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Icon, X = s.X, Z = s.Z,
                                                 Style = MechanicMinimapPainter.TeIconBase + MinimapTwilightIcons.Spear });
            long sec = Math.Clamp((TeSpearExplode(s) - now + 999) / 1000, 0, TeSecText.Length - 1);
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Text, X = s.X, Z = s.Z, Style = 4, Label = TeSecText[sec] });
        }

        MsMapRegions(_map, _ms);                 // Phase II Midnight Sun marks + static layer (MechanicCalloutTracker.Midnight.cs)
        PnMapRegions(_map, _pn);                 // Phase III Polar Night marks (MechanicCalloutTracker.Polar.cs)
        AddDots(e => InSpecArena(spec, e), e => e.MonsterId == TeBoss || IsMidnightBoss(e.MonsterId) || PolarNight.IsCore(e.MonsterId) ? 3 : -1);
        return true;
    }

    // Pacman: per mark a 270° fan centred on its yaw (game sector convention — see Rules.Twilight.Pacman.cs) + the safe
    // 90° notch behind it (green), the mark number on the spot. Dashed + following its player until the drop, solid at
    // the drop spot until it fires.
    private void AddPacmanRegions(long now)
    {
        for (int i = 0; i < 2; i++)
        {
            var m = _tePac[i];
            if (!m.Live || now >= m.Fire) continue;
            float x = m.X, z = m.Z;
            if (!m.Dropped && Ent(m.Target) is { HasPos: true } p) { x = p.Pos.x; z = p.Pos.z; }
            else if (!m.HasPos) continue;
            float yaw = TePacYaw(i);
            var fan = MinimapRegion.Sector(x, z, TePacR, yaw - TePacHalfDeg, yaw + TePacHalfDeg, 5);
            fan.Style = m.Dropped ? 9 : 8;
            _map.Regions.Add(fan);
            var notch = MinimapRegion.Sector(x, z, TePacR, yaw + TePacHalfDeg, yaw + 360f - TePacHalfDeg, 1);
            notch.Style = 10;
            _map.Regions.Add(notch);
            var (dx, dz) = MjDir(yaw + 180f);
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Text, X = x + dx * TePacR * 0.62f, Z = z + dz * TePacR * 0.62f,
                                                 Style = 3, Color = 1, Label = TeMapSafe });
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Text, X = x, Z = z - 3.2f, Style = 3, Color = 14,
                                                 HalfX = 2f, Label = i == 0 ? "1" : "2" });
        }
    }

    // Phantom Ring: per wave, links between angular neighbours (8 spawn slots at 45°) that are both alive — never across
    // waves; a ring around the local player drawn strong, one you are already outside dimmed. Killed-early phantoms: grey ×
    // and a green BREACH just outside the gap. Sorting reuses one list (no per-scan allocation once warm).
    private readonly List<int> _tePhOrder = new();
    private TePhAngleCmp? _tePhCmp;

    private void AddPhantomRegions() => PhantomRegions(_map, _tePh, _teWaveAround, _tePhOrder, _tePhCmp ??= new TePhAngleCmp(_tePh));

    // Orders indices into one phantom list by spawn angle (a cached object, not a per-call closure).
    internal sealed class TePhAngleCmp : IComparer<int>
    {
        private readonly List<TePh> _ph;
        public TePhAngleCmp(List<TePh> ph) { _ph = ph; }
        public int Compare(int a, int b) => _ph[a].Angle.CompareTo(_ph[b].Angle);
    }

    // Static so the developer Mechanic Replay (Replay.cs) draws recorded phantoms with exactly the live recipe.
    // waveAround is indexed wave % its length; order / cmp are the caller's reused scratch (cmp must wrap `ph`).
    internal static void PhantomRegions(MinimapView map, List<TePh> ph, bool[] waveAround, List<int> order, TePhAngleCmp cmp)
    {
        if (ph.Count == 0) return;
        int lastWave = -1;
        for (int i = 0; i < ph.Count; i++)
        {
            int wave = ph[i].Wave;
            if (wave == lastWave) continue;
            bool done = false;
            for (int j = 0; j < i; j++) if (ph[j].Wave == wave) { done = true; break; }
            lastWave = wave;
            if (done) continue;
            order.Clear();
            for (int j = 0; j < ph.Count; j++) if (ph[j].Wave == wave) order.Add(j);
            order.Sort(cmp);
            int style = waveAround[wave % waveAround.Length] ? 3 : 4;
            int n = order.Count;
            for (int k = 0; n > 1 && k < n; k++)
            {
                var a = ph[order[k]]; var b = ph[order[(k + 1) % n]];
                if (n == 2 && k == 1) break;
                // Neighbours only: two slots more than ~1.5 × 45° apart had a phantom between them that is gone.
                float gap = MathF.Abs(TeWrap((b.Angle - a.Angle) * 180f / MathF.PI));
                if (!a.Alive || !b.Alive || gap > 67f) continue;
                var line = MinimapRegion.Line(a.X, a.Z, b.X, b.Z, 9, 2.2f);
                line.Style = style;
                map.Regions.Add(line);
            }
        }
        foreach (var p in ph)
        {
            if (p.Alive) continue;
            const float h = 1.1f;   // × half-size, world m (≈ 4 px at the default size)
            var l1 = MinimapRegion.Line(p.X - h, p.Z - h, p.X + h, p.Z + h, 9, 2f); l1.Style = 2; map.Regions.Add(l1);
            var l2 = MinimapRegion.Line(p.X - h, p.Z + h, p.X + h, p.Z - h, 9, 2f); l2.Style = 2; map.Regions.Add(l2);
            float d = MathF.Sqrt(p.X * p.X + p.Z * p.Z);
            float f = d > 0.5f ? MathF.Min(TeArenaR - 3f, d + TeBreachLabelM) / d : 0f;
            map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Text, X = p.X * f, Z = p.Z * f, Style = 3, Color = 1,
                                                Label = TeMapBreach });
        }
        foreach (var p in ph)
        {
            if (!p.Alive) continue;
            var dot = MinimapRegion.Disc(p.X, p.Z, 1f, 9);
            dot.Style = 7;                                  // marker disc, fixed px radius
            map.Regions.Add(dot);
        }
    }

    // Words drawn ON the map texture are English in every language (user decision 2026-12-14): the raster font is
    // capitals-only Latin, and one fixed word reads the same for the whole raid. Rows and cards stay localized.
    private const string TeMapSafe = "SAFE", TeMapBreach = "BREACH";

    // No Phase I boss → no wheel zone bands. A DIFFERENT constant layout key, so the painter's cached base layer (where the
    // bands are baked) is redrawn once on the switch, never per paint (Plugin-Performance-Rules: static overlays in the key).
    private const string TeNoWheelKey = "twilight:nowheel";

    internal static void TeWheelGate(MinimapView v, bool phase1Boss)
    {
        if (phase1Boss) return;
        v.Bands.Clear();
        v.LayoutKey = TeNoWheelKey;
    }
}
