using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// A localized single arena — the shared shape of upstream's per-scene arena.ts (every scene but the raid):
// ARENA_CENTER (x, y, z), WORLD_HALF_X/Z, rotationQuarters, layout shapes (arena-local), Y_HALF_RANGE (yInArena) and
// BOSS_AREA_MARGIN (inBossArea). Apply() writes the layout + origin into a MinimapView; the view builders use
// YIn/InBossArea for upstream's visibleEntities filter.
internal sealed class MinimapArenaSpec
{
    public string Key = "";
    public float  Cx, Cy, Cz;              // world centre
    public float  HalfX, HalfZ;            // world half-extents (view fit)
    public int    Rot;                     // rotationQuarters
    public float  YRange = 18f;            // |y − Cy| ≤ YRange ⇒ on this arena's floor
    public float  Margin = 4f;             // inBossArea margin beyond the half-extents
    // Per-arena opt-in (new dungeons only, user 2026-11-24): the minimap WINDOW renders only while the LOCAL player is
    // inside the arena gate — |x−Cx|, |z−Cz| ≤ GateHalf (or, with GateR > 0, within GateR of the centre) and
    // |y−Cy| ≤ YRange. Existing arenas leave it false (unchanged).
    public bool   HideOutside;
    public float  GateHalf;
    public float  GateR;                   // > 0: circular gate (Moonveil's round room) instead of the square
    public readonly List<(float X1, float Z1, float X2, float Z2)> Lines = new();
    public readonly List<float> Circles = new();
    public readonly List<float> Squares = new();
    public readonly List<(float RIn, float ROut, string Label)> Bands = new();   // faint static bands (MinimapView.Bands)

    public bool YIn(float y) => MathF.Abs(y - Cy) <= YRange;

    public bool InBossArea(float x, float z) =>
        MathF.Abs(x - Cx) <= HalfX + Margin && MathF.Abs(z - Cz) <= HalfZ + Margin;

    public bool InGate(float x, float y, float z) =>
        (GateR > 0f ? (x - Cx) * (x - Cx) + (z - Cz) * (z - Cz) <= GateR * GateR
                    : MathF.Abs(x - Cx) <= GateHalf && MathF.Abs(z - Cz) <= GateHalf) && YIn(y);

    public void Apply(MinimapView v)
    {
        v.HalfX = HalfX; v.HalfZ = HalfZ; v.RotationQuarters = Rot;
        v.OriginX = Cx; v.OriginZ = Cz; v.LayoutKey = Key;
        v.Lines.AddRange(Lines); v.Circles.AddRange(Circles); v.Squares.AddRange(Squares); v.Bands.AddRange(Bands);
    }

    // Layout helpers (arena-local).
    public MinimapArenaSpec Rect(float hx, float hz)
    {
        Lines.Add((-hx, -hz, hx, -hz)); Lines.Add((hx, -hz, hx, hz));
        Lines.Add((hx, hz, -hx, hz));   Lines.Add((-hx, hz, -hx, -hz));
        return this;
    }

    public MinimapArenaSpec Radial(float radius, int count)
    {
        for (int i = 0; i < count; i++)
        {
            float rad = MathF.PI * 2f * i / count;
            Lines.Add((0f, 0f, MathF.Cos(rad) * radius, MathF.Sin(rad) * radius));
        }
        return this;
    }
}

// Arena data per scene (ported constants; comments name the upstream file).
internal static class MinimapArenas
{
    // ── s3-sea-ringed-reef/arena.ts: two arenas told apart by Y (nearest centre Y) ───────────────────────────
    // matrix: centre (−74, 75, 12), 24×24, rotation 2, ring r16 + 8 radial spokes.
    // boss:   centre (−330, 27, 101), 33×27 (walls cropped 5/6), rotation 3, outline rect. Unknown → boss, rotation 0.
    // Upstream reef visibleEntities filters by arena Y only (no boss-area box) → effectively unlimited Margin.
    public static readonly MinimapArenaSpec ReefMatrix = new MinimapArenaSpec
    { Key = "reef:matrix", Cx = -74f, Cy = 75f, Cz = 12f, HalfX = 24f, HalfZ = 24f, Rot = 2, YRange = 24f, Margin = 1e4f }
        .Radial(16f, 8);
    public static readonly MinimapArenaSpec ReefBoss = new MinimapArenaSpec
    { Key = "reef:boss", Cx = -330f, Cy = 27f, Cz = 101f, HalfX = 33f, HalfZ = 27f, Rot = 3, YRange = 24f, Margin = 1e4f }
        .Rect(33f, 27f);

    // ── s3-tina-mindrealm/arena.ts: centre (0, 110, 0), view 20×20 (cabinet ring r16 + buffer), rotation 3 (upstream 1, flipped 180° by user request),
    // Y band ±15 (excludes the layer-1 sub-bosses at Y≈79), boss-area margin 6.
    public static readonly MinimapArenaSpec Tina = new MinimapArenaSpec
    { Key = "tina", Cx = 0f, Cy = 110f, Cz = 0f, HalfX = 20f, HalfZ = 20f, Rot = 3, YRange = 15f, Margin = 6f };

    // ── s3-cursed-tomb/arena.ts: centre (69, 62.2, −307), 32×30, rotation 3 (upstream 1, flipped 180° by user request), Y ±18, margin 4; outline rect + a 3×3
    // floor grid of 13.5-unit cells (edges ±20.25, ±6.75).
    public static readonly MinimapArenaSpec Tomb = TombSpec();

    private static MinimapArenaSpec TombSpec()
    {
        var s = new MinimapArenaSpec { Key = "tomb", Cx = 69f, Cy = 62.2f, Cz = -307f, HalfX = 32f, HalfZ = 30f, Rot = 3, YRange = 18f, Margin = 4f }
            .Rect(32f, 30f);
        const float sp = 13.5f, half = sp * 1.5f;
        foreach (float e in new[] { -half, -sp / 2f, sp / 2f, half })
        {
            s.Lines.Add((e, -half, e, half));
            s.Lines.Add((-half, e, half, e));
        }
        return s;
    }

    // ── s4-wasteland-court/arena.ts: centre (−25.05, 129.06, 39.86) = the boss spawn, view 22×22, rotation 0, Y ±18, margin 4.
    // Outline = circle r 20 (Barren Courtyard analysis 2026-12-22: 99 % of recorded player positions lie within r 20 of the
    // boss; the CN port drew a 22×22 rect). Orientation unchanged. Boss-room-only (user 2026-12-22): the window shows only
    // while the local player is within the r 20 circle + 4 m (HideOutside; GateR, a round gate matching the round arena).
    public static readonly MinimapArenaSpec Wasteland = new MinimapArenaSpec
    { Key = "wasteland", Cx = -25.05f, Cy = 129.06f, Cz = 39.86f, HalfX = 22f, HalfZ = 22f, Rot = 0, YRange = 18f, Margin = 4f,
      HideOutside = true, GateR = BarrenCourtyard.ArenaR + 4f };

    // ── s3-giant-tower/arena.ts: centre (−187.5, 89, −385), 28×28, rotation 3 (upstream 1, flipped 180° by user request), Y ±22, margin 4; outline rect + portal
    // ring r20. Upstream draws NO regions in this scene (portals / gravity are dot colours and rows only).
    public static readonly MinimapArenaSpec Giant = new MinimapArenaSpec
    { Key = "giant", Cx = -187.5f, Cy = 89f, Cz = -385f, HalfX = 28f, HalfZ = 28f, Rot = 3, YRange = 22f, Margin = 4f }
        .Rect(28f, 28f);

    // ── S4 Mirror Judgment boss room (spec SPEC_mirror_judgment.md, geometry measured from the recordings): floating disc
    // centre (190.3, 93.0, −0.1), outline circle r 21.4, floor y ≈ 92.98, Y band ±8; view half-extent 28 so the
    // off-platform mirror slots (r ≈ 25) fit; rotation 0. Window only while the local player is on the disc
    // (HideOutside, gate = r + 4 m margin). Margin 0: dots are filtered by the 28 m view box.
    public static readonly MinimapArenaSpec Mirror = new MinimapArenaSpec
    { Key = "mirror", Cx = 190.3f, Cy = 93.0f, Cz = -0.1f, HalfX = 28f, HalfZ = 28f, Rot = 0, YRange = 8f, Margin = 0f,
      HideOutside = true, GateHalf = MechanicCalloutTracker.MjArenaR + 4f };

    // ── S4 Illusory Moonveil Wilds boss room (spec SPEC_moonveil.md "Minimap"). The playable room is bounded by an
    // invisible CIRCULAR wall — measured from the user's edge walk 2026-11-30, test 2 (least-squares fit of 157 edge
    // points, mechrec_1722_20261130_144641.jsonl: centre (−54.76, −578.71), walked r 27.0, max 27.58; the boss spawn is
    // 0.7 m off centre). Replaces both the 22 m fight circle (spec choice B) and the ≈73 m geometry square (test 1).
    // Outline = circle r 27.5 (walked radius + ≈0.5 m body) around (−54.8, −578.7); view half-extent 29.5; dots / prop
    // icons beyond the wall are drawn ON it (MinimapView.ClampR); the window shows only while the local player is
    // within the wall + 4 m (HideOutside, GateR). Y band ±8, rotation 0. Guitar Rings (r 20) and the Cyclone fit inside.
    public static readonly MinimapArenaSpec Moonveil = new MinimapArenaSpec
    { Key = "moonveil", Cx = MechanicCalloutTracker.MvRoomCx, Cy = 86.0f, Cz = MechanicCalloutTracker.MvRoomCz,
      HalfX = MechanicCalloutTracker.MvViewHalf, HalfZ = MechanicCalloutTracker.MvViewHalf, Rot = 0, YRange = 8f, Margin = 2f,
      HideOutside = true, GateR = MechanicCalloutTracker.MvRoomR + 4f };

    // ── S4 raid Twilight's Edge, Phase I boss room (spec SPEC_twilights_edge_p1.md; raid13031/bossroom_points.json edge
    // walk: circle r 34.7 at (0, 0), floor y 350). Shared by 13031–13033. NORTH UP (+Z up, +X right = Rot 3), like the
    // approved prototype; outline circle r 34.7, the rune wheel's three turning zones as faint static bands. Window only
    // while the local player is on the platform (HideOutside, r + 4 m, y ±8 — Phases II / III sit lower, at y ≈ 290 / 250).
    public static readonly MinimapArenaSpec Twilight = new MinimapArenaSpec
    { Key = "twilight", Cx = 0f, Cy = MechanicCalloutTracker.TeFloorY, Cz = 0f, HalfX = MechanicCalloutTracker.TeViewHalf,
      HalfZ = MechanicCalloutTracker.TeViewHalf, Rot = 3, YRange = 8f, Margin = 2f,
      HideOutside = true, GateR = MechanicCalloutTracker.TeArenaR + 4f };

    // ── S4 dungeon Cavern Zero boss room (spec _scratch/s4dungeons/cavernzero/SPEC.md): only the r 20 around (0, 0) where every
    // mechanic happens; north up like the prototype. The wall is unknown (players were seen out to r 35.6): dots farther out sit
    // on the edge (ClampR, BuildCavernMap). Shown only on the boss floor (y 323.8; the rest of the dungeon is at y 293).
    public static readonly MinimapArenaSpec Cavern = new MinimapArenaSpec
    { Key = "cavern", Cx = 0f, Cy = CavernZero.FloorY, Cz = 0f, HalfX = CavernZero.ViewR, HalfZ = CavernZero.ViewR, Rot = 3, YRange = 12f,
      Margin = CavernZero.RoomR - CavernZero.ViewR, HideOutside = true, GateR = CavernZero.RoomR };

    static MinimapArenas()
    {
        Cavern.Circles.Add(CavernZero.ViewR);
        Twilight.Circles.Add(MechanicCalloutTracker.TeArenaR);
        for (int i = 0; i < 3; i++)
            Twilight.Bands.Add((MechanicCalloutTracker.TeZoneIn[i], MechanicCalloutTracker.TeZoneOut[i], MechanicCalloutTracker.TeZoneLabel[i]));
        ReefMatrix.Circles.Add(16f); Tina.Circles.Add(16f); Giant.Circles.Add(20f);
        Mirror.Circles.Add(MechanicCalloutTracker.MjArenaR);
        Wasteland.Circles.Add(BarrenCourtyard.ArenaR);
        Moonveil.Circles.Add(MechanicCalloutTracker.MvRoomR);
    }
}
