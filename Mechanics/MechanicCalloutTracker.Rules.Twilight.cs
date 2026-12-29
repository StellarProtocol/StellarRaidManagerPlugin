using System;

namespace Stellar.RaidManager;

// S4 raid "Twilight's Edge", Phase I (boss Lampsis 103400; scenes 13031 Hard, 13032 / 13033 share the arena —
// MechanicCallouts.Data.cs). The approved spec `_scratch/s4dungeons/raid13031/SPEC_twilights_edge_p1.md` (user
// 2026-12-14; ids / sizes / timings ANALYSIS.md, wheel geometry RUNE_WHEEL.txt), built with the Mirror Judgment /
// Moonveil patterns. THIS file = every manual size / timing constant (MEASURED from the recorder unless tagged `// EST`
// — Rule 12, never auto-learned), ids, row keys, the dispatcher and the polled on-me state (Scissor Chop / Frontal
// Cleave cards only while you stand inside).
//   .Twilight.Warns.cs    warn-start + tip feed (McWarnPatch production sinks)
//   .Twilight.Pacman.cs   Pacman (Summon Giant Scissors marks → 270° fans)
//   .Twilight.Spear.cs    Light Spear (marks → spears → self-explode countdowns, DoT stacks)
//   .Twilight.Phantom.cs  Phantom Ring waves / links / BREACH, local enclosure; dormant Ember rules
//   .Twilight.Boss.cs     Scissor Chop box, Frontal Cleave cone
//   .Twilight.Wheel.cs    Rune Wheel (ring yaws, zone counts, errors vs the solved relation)
//   Minimap.Twilight.cs   the boss-room minimap;  Plugin.MechanicAlerts.Twilight.cs  the on-me cards;
//   MechanicMinimapPainter.Wheel.cs  the Rune Wheel overlay drawn inside the boss-room minimap.
// Phase II (Midnight Sun) = Mechanics/Midnight + MechanicCalloutTracker.Midnight*.cs; Phase III (Polar Night) =
// Mechanics/Polar + MechanicCalloutTracker.Polar.cs. Out of scope (spec): Nightmare's own
// Phase I skills (3395173-79), Enrage, Destruction Ray, Full-screen
// Burst, Blink Pursuit.
internal sealed partial class MechanicCalloutTracker
{
    internal const string TeGroup = "Lampsis · Phase I";

    // ── Arena (bossroom_points.json edge walk: circle r 34.7 at (0, 0), floor y 350) ────────────────────────────────
    internal const float TeArenaR = 34.7f, TeFloorY = 350f;
    internal const float TeViewHalf = 36.5f;                       // view half-extent: wall + ≈2 m margin
    // Rune wheel turning zones (fitted from the recording, ±0.5 m — RUNE_WHEEL.txt §1): inner / middle / outer.
    internal static readonly float[] TeZoneIn  = { 5f, 15f, 25f };
    internal static readonly float[] TeZoneOut = { 10.25f, 20.25f, 30.25f };
    // Minimap band labels: the 3×5 raster font has Latin capitals only → English, like the other map words.
    internal static readonly string[] TeZoneLabel = { "INNER", "MIDDLE", "OUTER" };

    // ── Pacman (Summon Giant Scissors 3395171) ──────────────────────────────────────────────────────────────────
    private const float TePacMarkSec = 4.0f;                // marks 829524 / 829525 dur 4.0 s → the scissors drop
    private const float TePacFireSec = 0.98f;               // fan warn 339515901 dur 0.98 s → it fires
    private const float TePacR = 15f;                       // warn Ø 30
    private const float TePacHalfDeg = 135f;                // 270° fan (sector 0.75)
    // Dummy 2002414 yaw recorded at the drop: mark 1 = 0°, mark 2 = 180°. Used ONLY until the live warn yaw is known (the
    // fan follows its player before the drop, when no warn exists yet) — the live warn yaw always wins (spec: not verified).
    private static readonly float[] TePacYawDefault = { 0f, 180f };
    private const float TePacJoinM = 5f;                    // a fan warn within this of a mark's last spot = that mark's drop
    private const long  TePacCastMs = 6000;                 // a mark created this long after the last = a new cast

    // ── Light Spear (3395166) ───────────────────────────────────────────────────────────────────────────────────
    private const float TeSpearLandSec = 3.1f;              // mark 829517 create → spear 103404 lands
    private const float TeSpearR = 7.2f;                    // warn Ø 14.4 on each marked player
    private const float TeSpearExplodeSec = 41.5f;          // EST unkilled spear self-explodes this long after landing (verify)
    private const long  TeSpearCastMs = 6000;

    // ── Phantom Ring ────────────────────────────────────────────────────────────────────────────────────────────
    private const float TeWaveGapSec = 11f;                 // waves of 8 phantoms 33962, 11 s apart
    private const float TePhantomLifeSec = 19.6f;           // a phantom despawns 19.6–20.1 s after spawning
    private const float TePhantomSpawnR = 20f;              // phantoms spawn on this ring around (0, 0)…
    private const float TePhantomSpeed = 0.95f;             // …and walk inward at this m/s → natural despawn at r ≈ 1–2 m
    private const float TePhantomKillR = 4f;                // gone while farther out than this = killed → BREACH (manual default)
    private const int   TePhantomMassGone = 4;              // this many gone in ONE scan = wipe / relog / AOI loss, not kills
    private const long  TePhantomDeadKeepMs = 6000;         // a killed phantom's grey × + BREACH stays this long
    private const long  TeWaveJoinMs = 1000;                // phantoms first seen within this = one wave
    private const int   TeWaves = 3;
    private const long  TeRingTriggerMs = 60_000;           // a tip / lockout older than this no longer starts a ring
    private const float TeBreachLabelM = 8f;                // BREACH label this far outward of the dead phantom (display)

    // ── Scissor Chop (3395119) / Frontal Cleave (3395163) ───────────────────────────────────────────────────────
    private const float TeChopSec = 2.57f;                  // warn 339511901 dur 2.57 s
    private const float TeChopWidthM = 5.76f;               // box 5.76 × 43.2 m from the boss (decal lossyScale)
    private const float TeChopLenM = 43.2f;
    private const float TeCleaveSec = 1.98f;                // warn 339516301 dur 1.98 s
    private const float TeCleaveR = 18f;                    // warn Ø 36, sector 0.33 = 120°
    private const float TeCleaveHalfDeg = 60f;

    // ── Rune Wheel (3395164) ────────────────────────────────────────────────────────────────────────────────────
    internal const float TeWheelRate = 10f;                 // ring turn speed °/s (constant, any player count)
    internal const float TeAlignTolDeg = 5f;                // success fired with both errors ≤ ~5°, not at 8.4°
    private const float TeWheelStopRate = 2f;               // |observed °/s| below this = stopped
    private const long  TeWheelDoneMs = 2000;               // success → "ALIGNED" shown this long, then removed
    private const long  TeWheelMaxMs = 180_000;             // safety: a wheel never lives longer (longest seen 95 s)

    // ── Ids ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private const int TePac1Buff = 829524, TePac2Buff = 829525, TeSpearBuff = 829517, TeDotBuff = 829520,
                      TeLockBuff = 829435, TeHolderBuff = 829405, TeRune1Buff = 829506, TeRune4Buff = 829509;
    private const int TeBoss = 103400, TeRingIn = 103401, TeRingMid = 103402, TeRingOut = 103403, TeSpear = 103404,
                      TePhantom = 33962, TeRingCtl = 2002413, TeScissors = 2002414;
    private const int TeWheelCast = 3395164;

    // Row keys. "te:pacman" has no leading buff id ON PURPOSE: the row carries both marks (829524 + 829525), and the
    // occurrence's local-join identity (Occurrence.cs) would read only the first id → mark 2 = "?" (no card).
    internal const string TeKeyPacman = "te:pacman", TeKeySpear = "te:spear", TeKeySpears = "te:spears",
                          TeKeyPhantom = "te:phantom", TeKeyChop = "te:chop", TeKeyWheel = "te:wheel",
                          TeKeyHolder = "829405:te";

    private void ResetTwilight()
    {
        ResetTwilightWarns(); ResetTwilightPacman(); ResetTwilightSpear(); ResetTwilightPhantom(); ResetTwilightBoss();
        ResetTwilightWheel(); ResetMidnight(); ResetPolar(); ClearTwilightOutput();
    }

    private void TwilightRows()
    {
        long now = Environment.TickCount64;
        MinimapTwilightIcons.Warm();             // once per session: icon parse/JIT on a worker thread
        TeBeginMove();
        TwilightPacmanRows(now);
        TwilightSpearRows(now);
        TwilightPhantomRows(now);
        TwilightBossRows(now);
        TwilightWheelRows(now);
        TeEndMove();
        MidnightRows(now);                       // Phase II Lampsis: Midnight Sun (MechanicCalloutTracker.Midnight.cs)
        PolarRows(now);                          // Phase III Lampsis: Polar Night (MechanicCalloutTracker.Polar.cs)
    }

    // ── On-me Scissor Chop / Frontal Cleave (polled by Plugin.MechanicAlerts.Twilight.cs) ───────────────────────────
    // Only while the local player stands INSIDE the live box / cone (spec A/A/A). The soonest hit wins.
    internal const int TeActChop = 0, TeActCleave = 1;
    /// <summary>-1 = no card; else TeActChop / TeActCleave.</summary>
    public int TwilightMoveAct { get; private set; } = -1;
    /// <summary>The live countdown for the card: the Scissor Chop row, or the Cleave's own (list-less) row.</summary>
    public McRow? TwilightMoveRow => TwilightMoveAct == TeActCleave ? _teCleaveRow
        : TwilightMoveAct == TeActChop && _rows.TryGetValue(TeKeyChop, out var r) ? r : null;

    private int  _teOfferAct = -1;
    private long _teOfferFire;

    private void TeBeginMove() { _teOfferAct = -1; _teOfferFire = long.MaxValue; }

    private void TeOffer(int act, long fireTick)
    {
        if (_teOfferAct >= 0 && fireTick >= _teOfferFire) return;
        _teOfferAct = act; _teOfferFire = fireTick;
    }

    private void TeEndMove()
    {
        if (McDiag.Logs && _teOfferAct != TwilightMoveAct)
            TeLog($"on-me {(_teOfferAct < 0 ? "clear" : _teOfferAct == TeActChop ? "Scissor Chop" : "Frontal Cleave")}" +
                  (_hasLocalPos ? $" local=({MjF1(_localPos.x)},{MjF1(_localPos.z)})" : ""));
        TwilightMoveAct = _teOfferAct;
    }

    private void ClearTwilightOutput()
    {
        TwilightMoveAct = -1; TwilightPacMark = 0;
        Wheel.Active = false;
        ClearMidnightCards();
        DetachPolarHits();                       // callouts off / left the raid: no combat handler (Polar.Holes.cs)
    }

    private void TeLog(string msg) => McDiag.Info($"[MechTwilight] {MjClock()} {msg}");

    private McEnt? TeFind(int monsterId)
    {
        foreach (var e in _ents.Values) if (e.MonsterId == monsterId) return e;
        return null;
    }

    // Wrap degrees into (−180, 180].
    private static float TeWrap(float d)
    {
        d %= 360f;
        if (d > 180f) d -= 360f; else if (d <= -180f) d += 360f;
        return d;
    }

    private static bool TeInSector(float px, float pz, float cx, float cz, float r, float yaw, float halfDeg)
    {
        float dx = px - cx, dz = pz - cz;
        if (dx * dx + dz * dz > r * r) return false;
        if (dx * dx + dz * dz < 1e-4f) return true;
        float ang = MathF.Atan2(dx, dz) * 180f / MathF.PI;   // same convention as yaw: 0 = +Z, 90 = +X
        return MathF.Abs(TeWrap(ang - yaw)) <= halfDeg;
    }
}
