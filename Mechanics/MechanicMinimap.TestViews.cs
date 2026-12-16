using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Positioning / preview views for the Mechanic Minimap outside the dungeons: one per scene layout. The layout editor
// shows All[0] (the raid grid sample) for everyone; in Developer Mode the Mechanic Developer window's "Test map" pill
// cycles the others (Plugin.MechanicDev.cs). Each uses the real arena data + a few sample regions and dots placed
// relative to the arena origin, so every shape kind and rotation can be eyeballed without being in the instance.
internal static class MinimapTestViews
{
    public static readonly (string Name, Func<MinimapView> Build)[] All =
    {
        ("Raid (grid)",      Raid),
        ("Raid ring (Purge, shared band)", RingPurge),
        ("Raid ring (Inner x3)",  () => RingAllOne(10310062)),
        ("Raid ring (Middle x3)", () => RingAllOne(10310063)),
        ("Reef (boss)",      ReefBoss),
        ("Reef (matrix)",    ReefMatrix),
        ("Tina's Mindrealm", Tina),
        ("Cursed Radiant Tomb", Tomb),
        ("Wasteland Court",  Wasteland),
        ("Towering Ruin",    Giant),
        ("Twilight's Edge (Rune Wheel)", TwilightWheel),
    };

    private static void Team(MinimapView v, float ox, float oz, float spread)
    {
        v.Dots.Add(new MinimapDot { X = ox + 0.1f * spread, Z = oz - 0.15f * spread, Kind = MinimapDotKind.Local,    Slot = -1, Facing = 30f, HasFacing = true });
        v.Dots.Add(new MinimapDot { X = ox + 0.5f * spread, Z = oz + 0.2f * spread,  Kind = MinimapDotKind.Teammate, Slot = 1 });
        v.Dots.Add(new MinimapDot { X = ox - 0.3f * spread, Z = oz + 0.4f * spread,  Kind = MinimapDotKind.Teammate, Slot = -1 });
        v.Dots.Add(new MinimapDot { X = ox - 0.6f * spread, Z = oz - 0.35f * spread, Kind = MinimapDotKind.Teammate, Slot = -1, Dead = true });   // dead teammate → ×
        v.Markers.Add((1, ox + 0.7f * spread, oz + 0.6f * spread));
        v.Markers.Add((3, ox - 0.7f * spread, oz - 0.1f * spread));
        v.Markers.Add((0, ox - 0.1f * spread, oz + 0.75f * spread));   // S4 digits 0..9: white "0" badge
        v.Markers.Add((5, ox + 3f * spread, oz));   // far off-canvas → drawn clamped to the edge
    }

    private static MinimapView Spec(MinimapArenaSpec s)
    {
        var v = new MinimapView();
        s.Apply(v);
        v.LayoutKey = "test:" + v.LayoutKey;
        return v;
    }

    public static MinimapView Raid()
    {
        var v = new MinimapView();
        RaidArena.Layout(RaidArena.Kind.Grid, v);
        v.LayoutKey = "test:" + v.LayoutKey;
        // Floor damage first (under the mechanic cells): bottom-middle cracked, center destroyed.
        var cracked = RaidArena.CellRect(RaidArena.CellIndex("bottomMid"), 5); cracked.Style = 1; v.Regions.Add(cracked);
        var hole = RaidArena.CellRect(RaidArena.CellIndex("center"), 5); hole.Style = 2; v.Regions.Add(hole);
        // Corner Explosion = DANGER tiles (Style 3), same no-go look as Phase Mapping (live: Minimap.cs DangerCell).
        foreach (var c in RaidArena.CornerCells) { var ex = RaidArena.CellRect(RaidArena.CellIndex(c), 3); ex.Style = 3; v.Regions.Add(ex); }
        var danger = RaidArena.CellRect(RaidArena.CellIndex("midLeft"), 3); danger.Style = 3; v.Regions.Add(danger);   // Phase Mapping danger
        v.Regions.Add(RaidArena.CellRect(RaidArena.CellIndex("topMid"), 1, "2F"));   // tile label beside a badge
        v.Markers.Add((2, 0f, 8f));   // party-marker badge "2" right beside the "2F" tile label, for comparison
        Team(v, 0f, 0f, 30f);
        v.Dots.Add(new MinimapDot { X = 0f, Z = 0f, Kind = MinimapDotKind.Monster, Slot = -1 });
        return v;
    }

    // Raid ring arena (boss 1), Purge step labels — the layout + draw order fixed 2026-10-09: steps sharing a safe band
    // must sit apart and paint OVER the dots. Labels come from the tracker's own MechanicCalloutTracker.RingStepLabel.
    private static readonly (int Id, float RIn, float ROut)[] RingBands = { (10310062, 0f, 12.5f), (10310063, 12.5f, 17.5f), (10310064, 18.5f, 30f) };

    private static MinimapView RingArena(int safe, int curStep, params int[] stepSafe)
    {
        var v = new MinimapView();
        RaidArena.Layout(RaidArena.Kind.Ring, v);
        v.LayoutKey = "test:" + v.LayoutKey;
        foreach (var b in RingBands)   // current step: its two danger bands (Style 3) + the safe outline (Style 1)
        {
            var reg = MinimapRegion.Ring(b.RIn, b.ROut, b.Id == safe ? 1 : 3);
            reg.Style = b.Id == safe ? 1 : 3;
            v.Regions.Add(reg);
        }
        for (int i = 0; i < stepSafe.Length; i++)
            v.Regions.Add(MechanicCalloutTracker.RingStepLabel(i + 1, stepSafe[i], i + 1 == curStep ? 2 : 1));
        return v;
    }

    // Shared band: Inner → Outer → Inner (seen in the 2026-10-09 Purge log), step 2 current. Dots sit right on the
    // step-1 / step-3 / step-2 labels to show the numbers paint over the party.
    private static MinimapView RingPurge()
    {
        var v = RingArena(10310064, 2, 10310062, 10310064, 10310062);
        v.Dots.Add(new MinimapDot { X = 0f,     Z = 7.5f,  Kind = MinimapDotKind.Local,    Slot = -1, Facing = 90f, HasFacing = true });
        v.Dots.Add(new MinimapDot { X = 0.5f,   Z = -7.5f, Kind = MinimapDotKind.Teammate, Slot = -1 });
        v.Dots.Add(new MinimapDot { X = -24.25f, Z = 0f,   Kind = MinimapDotKind.Teammate, Slot = 1 });
        v.Dots.Add(new MinimapDot { X = 0f,     Z = 0f,    Kind = MinimapDotKind.Monster,  Slot = -1 });
        return v;
    }

    // All three steps in one safe band (the tightest fits: Inner = 12.5 disc, Middle = 5-unit-wide band), step 2 current.
    private static MinimapView RingAllOne(int safe)
    {
        var v = RingArena(safe, 2, safe, safe, safe);
        Team(v, 0f, 0f, 15f);
        return v;
    }

    private static MinimapView ReefBoss()
    {
        var s = MinimapArenas.ReefBoss; var v = Spec(s);
        v.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Rect, X = s.Cx + 8f, Z = s.Cz, HalfX = 2f, HalfZ = s.HalfZ, Color = 1 });
        v.Regions.Add(MinimapRegion.Sector(s.Cx - 6f, s.Cz + 4f, 20f, 15f, 105f, 9));
        v.Regions.Add(MinimapRegion.Sector(s.Cx - 6f, s.Cz + 4f, 20f, 195f, 285f, 9));
        Team(v, s.Cx, s.Cz, 25f);
        v.Dots.Add(new MinimapDot { X = s.Cx, Z = s.Cz - 10f, Kind = MinimapDotKind.Monster, Slot = -1 });
        v.Dots.Add(new MinimapDot { X = s.Cx + 15f, Z = s.Cz + 12f, Kind = MinimapDotKind.Monster, Slot = MechanicCalloutData.IceSlot });
        return v;
    }

    private static MinimapView Tina()
    {
        var s = MinimapArenas.Tina; var v = Spec(s);
        v.Regions.Add(MinimapRegion.Sector(s.Cx, s.Cz, 16f, 37.5f, 82.5f, 3));
        v.Regions.Add(MinimapRegion.Sector(s.Cx, s.Cz, 16f, 217.5f, 262.5f, 5));
        Team(v, s.Cx, s.Cz, 12f);
        v.Dots.Add(new MinimapDot { X = s.Cx, Z = s.Cz, Kind = MinimapDotKind.Monster, Slot = 3 });
        return v;
    }

    private static MinimapView Tomb()
    {
        var s = MinimapArenas.Tomb; var v = Spec(s);
        // A charge half: the arena half left of a line through the centre heading +X.
        v.Regions.Add(MinimapRegion.Polygon(new[] { s.Cx - s.HalfX, s.Cz, s.Cx + s.HalfX, s.Cz, s.Cx + s.HalfX, s.Cz + s.HalfZ, s.Cx - s.HalfX, s.Cz + s.HalfZ }, 3));
        Team(v, s.Cx, s.Cz, 25f);
        v.Dots.Add(new MinimapDot { X = s.Cx + 5f,  Z = s.Cz - 4f,  Kind = MinimapDotKind.Monster, Slot = 3 });
        v.Dots.Add(new MinimapDot { X = s.Cx - 20f, Z = s.Cz - 20f, Kind = MinimapDotKind.Monster, Slot = MechanicCalloutData.BlueSlot });
        v.Dots.Add(new MinimapDot { X = s.Cx + 20f, Z = s.Cz - 20f, Kind = MinimapDotKind.Monster, Slot = MechanicCalloutData.CyanSlot });
        return v;
    }

    private static MinimapView Wasteland()
    {
        var s = MinimapArenas.Wasteland; var v = Spec(s);
        v.Regions.Add(MinimapRegion.Disc(s.Cx + 8f, s.Cz - 8f, 2.5f, 1));
        v.Regions.Add(MinimapRegion.Disc(s.Cx - 8f, s.Cz + 8f, 2.5f, 5));
        v.Regions.Add(MinimapRegion.Disc(s.Cx + 12f, s.Cz + 10f, 1.2f, 2));
        v.Regions.Add(MinimapRegion.Line(s.Cx + 12f, s.Cz + 10f, s.Cx + 2f, s.Cz - 2f, 2, 3f));
        v.Regions.Add(MinimapRegion.Disc(s.Cx - 14f, s.Cz - 12f, 1.5f, 1));
        Team(v, s.Cx, s.Cz, 18f);
        v.Dots.Add(new MinimapDot { X = s.Cx, Z = s.Cz + 4f, Kind = MinimapDotKind.Monster, Slot = 3 });
        return v;
    }

    private static MinimapView Giant()
    {
        var s = MinimapArenas.Giant; var v = Spec(s);
        Team(v, s.Cx, s.Cz, 20f);
        v.Dots.Add(new MinimapDot { X = s.Cx, Z = s.Cz, Kind = MinimapDotKind.Monster, Slot = -1 });
        v.Dots.Add(new MinimapDot { X = s.Cx + 20f, Z = s.Cz, Kind = MinimapDotKind.Monster, Slot = 6 });
        v.Dots.Add(new MinimapDot { X = s.Cx - 20f, Z = s.Cz, Kind = MinimapDotKind.Monster, Slot = MechanicCalloutData.BlueSlot });
        return v;
    }

    private static MinimapView ReefMatrix()
    {
        var s = MinimapArenas.ReefMatrix; var v = Spec(s);
        float mx = s.Cx + 12f, mz = s.Cz + 5f;
        v.Regions.Add(MinimapRegion.Line(mx, mz, mx - 40f, mz - 20f, 7, 10f));
        Team(v, s.Cx, s.Cz, 14f);
        v.Dots.Add(new MinimapDot { X = mx, Z = mz, Kind = MinimapDotKind.Monster, Slot = 7 });
        return v;
    }

    // Rune Wheel overlay, approved prototype §5 state B: target rune 1, inner = reference (stopped), middle −12° turned the
    // WRONG way (amber "CCW ~35S"), outer −34° turned CW ("CW ~3S"). Pills built by the tracker's own code (Count only
    // feeds the dev log — the pills no longer show it).
    private static readonly TeWheelView WheelSample = MakeWheelSample();

    private static TeWheelView MakeWheelSample()
    {
        var w = new TeWheelView { Active = true, Rune = 1 };
        // Yaws are the prototype's drawn bearings (210 / 18 / 86) minus GlyphBase(1) = 180, so the picture is unchanged.
        float[] yaw = { 30f, 198f, 266f }, err = { 0f, -12f, -34f }, eta = { -1f, 34.8f, 3.4f };
        int[] on = { 0, 2, 1 }, dir = { 0, -1, 1 };
        for (int i = 0; i < 3; i++)
        {
            w.Yaw[i] = yaw[i]; w.HasYaw[i] = true; w.Err[i] = err[i]; w.Eta[i] = eta[i]; w.Count[i] = on[i]; w.Dir[i] = dir[i];
        }
        w.Wrong[1] = true;
        MechanicCalloutTracker.WheelPills(w);
        return w;
    }

    private static MinimapView TwilightWheel()
    {
        var s = MinimapArenas.Twilight; var v = Spec(s);
        v.Wheel = WheelSample;
        Team(v, s.Cx, s.Cz, 24f);
        v.Dots.Add(new MinimapDot { X = s.Cx, Z = s.Cz + 32f, Kind = MinimapDotKind.Monster, Slot = 3 });
        return v;
    }
}
