using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// S4 dungeon "Mirror Judgment" (scenes 6591-6594) — the approved spec `_scratch/s4dungeons/SPEC_mirror_judgment.md`
// (user "go" 2026-11-24) + the round-1 fix list `FIXES_mirror_judgment_round1.md` (after test run 3), built as rules.
// THIS file = ids, every manual size/timing constant (one place; sizes MEASURED from the recorder warn `scale` / the
// p_fx box unless tagged `// EST`; timings = warn durations / recorder deltas — Rule 12, never auto-learned), the
// dispatcher, the polled on-me MOVE state and the plain-math geometry helpers. ⭐ Every hit is timed from the game's
// WARN START (Rules.Mirror.Warns.cs), never a spawn / light-up / buff create; no row lives on a dur-0 / never-removed buff.
//   .Mirror.Warns.cs    warn-start feed (McWarnPatch production sink) + MjWarnTick / MjMarkDur
//   .Mirror.Mobbing.cs  Blame Mark, Guilt Line, Worthiness Donut (room 1, no minimap)
//   .Mirror.Marks.cs    Tank Buster, Clone Strike, Blizzard Mark (buff-on-player rows)
//   .Mirror.Spikes.cs   Ice Spikes (ex "Spread", 2 hits per wave)     .Mirror.Tether.cs  Ice Tether (8.6 s cycle)
//   .Mirror.Star.cs     B5 Star-Track Clones (safe-zone squares)
//   .Mirror.Ice.cs      Ice Tornado (countdown to the spawn), Ground fire, Zero-Degree Burst
//   .Mirror.Circles.cs  Big Circles (pairs / singles + centre, n/N)
//   .Mirror.Mirrors.cs  mirror slots (lit), Mirror Ring      .Mirror.Beam.cs  Mirror Beam (2 steps)
//   .Mirror.Diag.cs     [MechMirror] developer lines;  Minimap.Mirror.cs  the boss-room minimap
// All rows share the group "Mirror Judgment" (one header, rows named per mechanic — like Tina's scene group); rows from a
// player buff key as "<buffId>:mj" so the per-local-instance on-me join and the b<id> hit-offset key work unchanged.
// Skipped per spec: B8 knockback (884814 / root 884835), mobbing Frost Mage AoE / Heavy Guardian cloak / rooms 2-3.
// Parked: B3 half-room slash (884842, seen once).
internal sealed partial class MechanicCalloutTracker
{
    internal const string MjGroup = "Mirror Judgment";

    // ── Arena (boss room, measured from spawns / geometry) ───────────────────────────────────────────────────
    internal const float MjCx = 190.3f, MjCz = -0.1f;
    internal const float MjArenaR = 21.4f;               // disc outline radius (geometry measured)
    private const float MjMirrorSlotR = 25f;             // mirror slots r ≈ 25 around the centre (measured spawns)
    private const float MjMirrorSnapM = 6f;              // a mirror / repeat dummy within this of a slot = that slot

    // ── Mobbing ──────────────────────────────────────────────────────────────────────────────────────────────
    private const float MjBlameDropSec = 3.0f;           // warn 884852 start → drop at the player's spot (warn dur 3 s)
    private const float MjGuiltLineSec = 3.0f;           // warn 340006201 dur 3 s
    private const float MjGuiltLineWidthM = 2f;          // warn box 2 × 40 from the dummy
    private const float MjGuiltLineLenM = 40f;
    private const float MjWorthCentreR = 6.25f;          // centre circle (warn 340006401 Ø 12.5, 1.5 s)
    private const float MjWorthCentreSec = 1.5f;
    private const float MjWorthRingSec = 2.0f;           // the 3 rings (2 s). All 4 warns start together (game data; the
    private static readonly float[] MjWorthRingIn  = { 6.3f, 13.3f, 22.9f };    // video showed the outer first — re-check)
    private static readonly float[] MjWorthRingOut = { 13.5f, 23.0f, 37.5f };

    // ── Boss: player marks ───────────────────────────────────────────────────────────────────────────────────
    private const float MjSpikeHitSec = 1.5f;            // Ice Spikes: each spike warn 340005201 (1.5 s) → its hit
    private const float MjSpikeGapSec = 2.0f;            // 2nd spike warn ≈ 2.0 s after the 1st (runs 2+3: 1.92-2.01)
    private const long  MjSpikeJoinMs = 1000;            // spike warns closer than this = the same spike (one per player)
    private const long  MjSpikeWaveMs = 3000;            // a spike warn this long after the wave's first = a new wave
    private const float MjSpikeR = 2.15f;                // spike circle (warn Ø 4.3) on each marked player
    private const float MjTankSec = 3.0f;                // warn 884800 start → hit (warn dur 3 s; NOT the 5 s buff end)
    private const float MjTankR = 3.15f;                 // warn Ø 6.3 on the target (others → MOVE OUT)
    private const float MjCloneStrikeSec = 3.0f;         // warn 884841 3 s → clone spawns and thrusts
    private const float MjBlizzardSec = 6.0f;            // warn 884857 6 s → storm placed at the player
    private const float MjBlizzardStormR = 4.2f;         // storm (warn Ø 8.4) — preview on the marked player + placed storm
    private const float MjTetherFireSec = 8.6f;          // tether start (884840 add) → beam fires / storms freeze (runs 2+3)
    private const long  MjTetherGraceMs = 3000;          // no fire seen this long after the predicted one → cycle over
    private const long  MjTetherCycleMs = 15_000;        // a tether create this long after the cycle start = a new cycle

    // ── B5 Star-Track Clones ─────────────────────────────────────────────────────────────────────────────────
    private const float MjStarStripW = 10f;              // strip 10 × 60 from the clone (= strip spacing)
    private const float MjStarFireSec = 5.0f;            // warn 340000601 START + 5 s → strip fires
    private const long  MjStarJoinMs = 500;              // warns within this of a group's first = same group
    private const float MjStarMoveLeadSec = 2.0f;        // on-me MOVE only when the next group fires within this
    private const int   MjStarGroups = 3;                // groups per wave (2–3 clones each, 2 s apart) — the "n/3"

    // ── B6 Ice Tornado, B7/B11 big circles, B12 ground fire, Zero-Degree Burst ──────────────────────────────
    private const float MjCloneTornadoSec = 6.8f;        // Clone Strike warn 884841 start → tornado 3400009 (6.66-6.91)
    private const float MjBlizzardTornadoSec = 6.1f;     // Blizzard warn 884857 start → storm 3400005 (6.1)
    private const float MjTornadoR = 3f;                 // EST tornado 3400009 radius (damage every second inside)
    private const float MjIceWallHalfM = 1.5f;           // EST wall block half-size on the minimap
    private const float MjBigCircleR = 8.4f;             // warn Ø 16.8 (outer 34005 and centre 34035)
    private const float MjBigCircleSec = 4.0f;           // warn 340005401 / 340006901 START + 4 s
    private const long  MjCircleJoinMs = 150;            // warns within this = one step (wave-1 pairs share a tick)
    private const float MjCircleMoveLeadSec = 2.0f;      // on-me MOVE only for circles firing within this
    private const int   MjCirclePairSteps = 4;           // wave of pairs: 4 steps 1 s apart
    private const int   MjCircleSingleSteps = 9;         // wave of singles: 8 outer ~0.3 s apart + the centre circle
    private const float MjGroundFireR = 5f;              // EST
    private const float MjGroundFireSec = 5.0f;          // warn 884843 dur 5 s
    private const float MjBurstOuterM = 11.25f;          // Zero-Degree Burst donut at the boss: warn Ø 22.5,
    private const float MjBurstInnerM = 4.2f;            //   inner fraction 0.37 → hole r 4.2
    private const float MjBurstSec = 2.2f;               // warn 340002101 dur 2.2 s

    // ── Mirrors: Mirror Ring, Mirror Beam ────────────────────────────────────────────────────────────────────
    private const float MjRingBlockM = 6f;               // EST ice wall within this of a lit mirror (centre side) = blocked
    private const float MjRingOuterM = 26f;              // ring danger around the mirror: warn Ø 52,
    private const float MjRingInnerM = 10.4f;            //   inner fraction 0.4 → hole r 10.4
    private const float MjRingSec = 3.0f;                // warn 340006801 dur 3 s → instant kill
    private const float MjRingPlanHoldSec = 20f;         // EST planning markers shown this long after a Blizzard / Tether create
    private const float MjBeamSec = 3.7f;                // step 1: clone warn 340001401 START → fire (≈ repeat dummies spawn)
    private const float MjBeamWidthM = 10f;              // step-1 strip 10 × 60 from the clone THROUGH its target
    private const float MjBeamLenM = 60f;
    private const float MjBeamAimDeg = 5f;               // target = a player within ± this of the clone's yaw (nearest)
    private const long  MjBeamCycleMs = 6000;            // step-1 casts / warns within this of the cycle start = one cycle
    private const float MjRepeatLagSec = 0.45f;          // repeat dummies spawn → their warn 340005701 (run 3: 0.36-0.45)
    private const float MjRepeatSec = 5.0f;              // step 2: warn 340005701 START + 5 s ("Frostbeam")
    private const float MjRepeatWidthM = 10f;            // one strip 10 × 100 per lit mirror, from it through the centre
    private const float MjRepeatLenM = 100f;

    // ── Ids ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const int MjBlameBuff = 884852, MjSpreadBuff = 884807, MjTankBuff = 884800, MjCloneStrike1 = 884841,
                      MjCloneStrike2 = 884804, MjBlizzardBuff = 884857, MjTetherBuff = 884840, MjLitBuff = 884827,
                      MjCircleBuff = 884831, MjFireBuff = 884843, MjTetherCloneBuff = 884828;
    private const int MjStarClone = 34001, MjTetherClone = 34003, MjBeamClone = 34031, MjCircleCaster = 34005, MjFireCaster = 34014;
    private const int MjGuiltDummy = 3400012, MjWorthDummy = 3400014, MjTornadoA = 3400005, MjTornadoB = 3400008,
                      MjTornadoC = 3400009, MjWallDummy = 3400011, MjRingDummy = 3400019, MjRepeatDummy = 3400007;
    private const int MjGuiltSkill = 3400062, MjWorthSkill = 3400064, MjStarSkill = 3400006, MjBeamSkill = 3400014,
                      MjBurstSkill = 3400021, MjBoss = 34000;
    private static bool MjIsMirror(int id) => id == 34007 || id == 34008 || id == 34030;
    // A STANDING tornado / storm: 3400009 (Clone Strike) or 3400005 (Blizzard). 3400008 is only the ~0.4 s freeze effect
    // that spawns as one turns into an ice wall — never a tornado.
    private static bool MjIsTornado(int id) => id == MjTornadoA || id == MjTornadoC;
    private static float MjTornadoRadius(int id) => id == MjTornadoA ? MjBlizzardStormR : MjTornadoR;

    // Row keys (constant strings — no per-scan formatting). Buff-backed keys start with the buff id (see header).
    internal const string MjKeyBlame = "884852:mj", MjKeySpread = "884807:mj", MjKeyTank = "884800:mj",
                          MjKeyClone1 = "884841:mj", MjKeyClone2 = "884804:mj", MjKeyBlizzard = "884857:mj",
                          MjKeyTether = "884840:mj";
    private const string MjKeyGuilt = "mj:guilt", MjKeyWorth = "mj:worth", MjKeyStar = "mj:star", MjKeyTornado = "mj:tornado",
                         MjKeyCircles = "mj:circles", MjKeyFire = "mj:fire", MjKeyRing = "mj:ring", MjKeyBurst = "mj:burst";
    internal const string MjKeyBeamPrefix = "mj:beam:";        // + cycle start tick (one key per Mirror Beam cycle)

    // Six fixed mirror slots, world (x, z): atan2(z−Cz, x−Cx) = 0°, 60°, 120°, 180°, −120°, −60° (r 25).
    private static readonly float[] MjSlotX = { 215.3f, 202.8f, 177.8f, 165.3f, 177.8f, 202.8f };
    private static readonly float[] MjSlotZ = { 0f, 21.6f, 21.6f, 0f, -21.6f, -21.6f };
    private static readonly int[]   MjSlotDeg = { 0, 60, 120, 180, -120, -60 };

    // Spawn tick of each timed Mirror Judgment entity's CURRENT presence (cleared the scan it disappears) — so a
    // recycled uuid never reuses a stale first-seen (Mechanic-Callouts.md timing rule).
    private readonly Dictionary<long, long> _mjSince = new();
    private readonly List<long> _mjGone = new();

    private void ResetMirror()
    {
        _mjSince.Clear(); ResetMirrorWarns(); ResetMirrorSpikes(); ResetMirrorTether(); ResetMirrorStar(); ResetMirrorIce();
        ResetMirrorCircles(); ResetMirrorMirrors(); ResetMirrorBeam(); ResetMirrorDiag(); ClearMirrorMove();
    }

    private void MirrorJudgmentRows()
    {
        long now = Environment.TickCount64;
        MjTrackSpawns(now);
        MjBeginMove();
        MirrorSlotsUpdate();          // lit mirrors (.Mirrors.cs) — the Ring / Beam / Blizzard hint read it
        MirrorMobbingRows(now);
        MirrorMarkRows(now);
        MirrorSpikeRows(now);
        MirrorTetherRows(now);
        MirrorStarRows(now);
        MirrorIceRows(now);
        MirrorCircleRows(now);
        MirrorRingRows(now);
        MirrorBeamRows(now);
        MjEndMove();
    }

    private void MjTrackSpawns(long now)
    {
        foreach (var e in _ents.Values)
            if (!e.IsPlayer && !_mjSince.ContainsKey(e.Uuid)) _mjSince[e.Uuid] = now;
        _mjGone.Clear();
        foreach (var k in _mjSince.Keys) if (!_ents.ContainsKey(k)) _mjGone.Add(k);
        foreach (var k in _mjGone) _mjSince.Remove(k);
    }

    // Spawn tick of a present entity: the latest cast of `skill` by it (when given and seen), else its presence start.
    private long MjSince(McEnt e, int skill = 0)
    {
        long since = _mjSince.TryGetValue(e.Uuid, out long s) ? s : e.FirstSeenTick;
        if (skill != 0)
            foreach (var c in _casts)
                if (c.Caster == e.Uuid && c.SkillId == skill && c.Tick >= since - 500) since = c.Tick;
        return since;
    }

    // A buff's local start tick (server create converted once, bias-corrected), else `fallback`.
    private long MjBuffTick(in McBuff b, long fallback)
    {
        long t = StableTickFromServer(b.Create);
        return t > 0 ? t - ClockBiasMs : fallback;
    }

    private bool MjIsLocal(long uuid)
    {
        long local = _services.CombatSnapshot.LocalEntityId.Value;
        return local != 0 && (uuid == local || (uuid >> 16) == (local >> 16));
    }

    // ── On-me MOVE / MOVE OUT (polled by Plugin.MechanicAlerts.Mirror.cs) ───────────────────────────────────
    // Every scan the rules OFFER a danger the local player stands in; the soonest-firing one wins (untimed last).
    /// <summary>English mechanic name of the danger the local player stands in ("" = none).</summary>
    public string MirrorMoveName { get; private set; } = "";
    /// <summary>True → "MOVE OUT" (someone else's Tank Buster / Mirror Beam line), false → "MOVE".</summary>
    public bool   MirrorMoveOut { get; private set; }
    /// <summary>The mechanic's live row (countdown on the card) or null (untimed card).</summary>
    public McRow? MirrorMoveRow => _mjMoveKey.Length > 0 && _rows.TryGetValue(_mjMoveKey, out var r) ? r : null;

    private string _mjMoveKey = "", _mjOfferName = "", _mjOfferKey = "";
    private bool   _mjOfferOut;
    private long   _mjOfferFire;

    private void MjBeginMove() { _mjOfferName = ""; _mjOfferKey = ""; _mjOfferOut = false; _mjOfferFire = long.MaxValue; }

    private void MjOffer(string nameEn, string rowKey, long fireTick, bool moveOut = false)
    {
        long f = fireTick > 0 ? fireTick : long.MaxValue - 1;
        if (_mjOfferName.Length > 0 && f >= _mjOfferFire) return;
        _mjOfferName = nameEn; _mjOfferKey = rowKey; _mjOfferFire = f; _mjOfferOut = moveOut;
    }

    private void MjEndMove()
    {
        if (McDiag.Logs && _mjOfferName != MirrorMoveName) MjLogMove(_mjOfferName, _mjOfferOut);
        MirrorMoveName = _mjOfferName; MirrorMoveOut = _mjOfferOut; _mjMoveKey = _mjOfferKey;
    }

    private void ClearMirrorMove() { MirrorMoveName = ""; MirrorMoveOut = false; _mjMoveKey = ""; }

    // Local player usable for a danger test (position known, alive).
    private bool MjLocalOk => _hasLocalPos && !_localDead;

    // ── Geometry (plain math, world x/z) ─────────────────────────────────────────────────────────────────────
    private static bool MjInCircle(float px, float pz, float cx, float cz, float r)
    {
        float dx = px - cx, dz = pz - cz;
        return dx * dx + dz * dz <= r * r;
    }

    private static float MjDist(float ax, float az, float bx, float bz)
    {
        float dx = ax - bx, dz = az - bz;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    // Point inside the strip that starts at (x0, z0), runs `len` along unit (dx, dz), half-width hw.
    private static bool MjInStrip(float px, float pz, float x0, float z0, float dx, float dz, float len, float hw)
    {
        float rx = px - x0, rz = pz - z0, t = rx * dx + rz * dz;
        return t >= 0f && t <= len && MathF.Abs(rx * dz - rz * dx) <= hw;
    }

    // Segment a→b passes within r of (cx, cz).
    private static bool MjSegHitsCircle(float ax, float az, float bx, float bz, float cx, float cz, float r)
    {
        float dx = bx - ax, dz = bz - az, len2 = dx * dx + dz * dz;
        float t = len2 > 1e-6f ? Math.Clamp(((cx - ax) * dx + (cz - az) * dz) / len2, 0f, 1f) : 0f;
        return MjInCircle(ax + t * dx, az + t * dz, cx, cz, r);
    }

    // Unit vector of a yaw (0° = +Z, 90° = +X).
    private static (float Dx, float Dz) MjDir(float yawDeg)
    {
        float rad = yawDeg * MathF.PI / 180f;
        return (MathF.Sin(rad), MathF.Cos(rad));
    }

    // Nearest mirror slot to (x, z) within MjMirrorSnapM, else −1.
    private static int MjSlotOf(float x, float z)
    {
        int best = -1; float bestD = MjMirrorSnapM;
        for (int i = 0; i < MjSlotX.Length; i++)
        {
            float d = MjDist(x, z, MjSlotX[i], MjSlotZ[i]);
            if (d <= bestD) { bestD = d; best = i; }
        }
        return best;
    }
}
