using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// S4 dungeon "Mirror Judgment" (scenes 6591-6594) — the approved spec `_scratch/s4dungeons/SPEC_mirror_judgment.md`
// (user "go" 2026-11-24) built as rules. THIS file = ids, every manual size/timing constant (one place, `// EST` = an
// estimate to be replaced by a measured value from the next run's [MechSize] / recorder `scale`/`offset` — Rule 12, never
// auto-learned), the dispatcher, the polled on-me MOVE state and the plain-math geometry helpers. The mechanics:
//   .Mirror.Mobbing.cs  Blame Mark, Guilt Line, Worthiness Donut (room 1, no minimap)
//   .Mirror.Marks.cs    Spread, Tank Buster, Clone Strike, Blizzard Mark, Ice Tether (buff-on-player rows)
//   .Mirror.Star.cs     B5 Star-Track Clones (safe-zone squares)
//   .Mirror.Ice.cs      Ice Tornado → Ice Wall, Big floor circles, Ground fire
//   .Mirror.Mirrors.cs  mirror slots (lit), Mirror Ring, Mirror Beam (2 steps)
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
    private const float MjBlameDropSec = 3.0f;           // mark → drop at the player's spot (warn 884852 3 s)
    private const float MjGuiltLineSec = 3.0f;           // warn 340006201 dur 3 s
    private const float MjGuiltLineWidthM = 2.5f;        // EST
    private const float MjGuiltLineLenM = 30f;           // EST
    private const float MjWorthOuterInM = 8f;            // EST outer band inner radius
    private const float MjWorthOuterOutM = 13f;          // EST outer band outer radius
    private const float MjWorthInnerM = 3.4f;            // EST small inner circle
    private const float MjWorthOuterFireSec = 2.0f;      // EST outer ring erupts first (ring warns dur 2.0 s)
    private const float MjWorthInnerFireSec = 3.75f;     // EST inner circle ≈1.5–2 s after the outer (video)

    // ── Boss: player marks ───────────────────────────────────────────────────────────────────────────────────
    private const float MjSpreadSec = 6.0f;              // buff 884807 dur 6 s (fallback when the live dur is 0)
    private const float MjSpreadR = 3f;                  // EST minimap circle on each marked player
    private const float MjTankSec = 5.0f;                // hit "Frost Thrust" ≈ buff end (5 s)
    private const float MjTankR = 4f;                    // EST danger circle on the target (others → MOVE OUT)
    private const float MjCloneStrikeSec = 3.0f;         // warn circle 3 s → clone spawns and thrusts
    private const float MjBlizzardSec = 6.0f;            // warn 884857 6 s → storm placed at the player
    private const float MjBlizzardStormR = 3f;           // EST storm preview circle

    // ── B5 Star-Track Clones ─────────────────────────────────────────────────────────────────────────────────
    private const float MjStarStripW = 10f;              // EST strip width (= strip spacing)
    private const float MjStarFireSec = 5.0f;            // warn 340000601 dur 5 s → strip fires
    private const long  MjStarJoinMs = 500;              // casts within this of a group's first = same group
    private const float MjStarMoveLeadSec = 2.0f;        // on-me MOVE only when the next group fires within this
    private const int   MjStarGroups = 3;                // groups per wave (2–3 clones each, 2 s apart) — the "n/3"

    // ── B6 Ice Tornado → Ice Wall, B7/B11 big circles, B12 ground fire ──────────────────────────────────────
    private const float MjTornadoR = 3f;                 // EST tornado / storm radius (damage every second inside)
    private const float MjIceWallAfterSec = 6.0f;        // EST tornado spawn → wall (run 2 Blizzard storms: ~6 s)
    private const float MjIceWallPhaseSec = 3.0f;        // EST last part of that shown as "Ice Wall in Xs"
    private const float MjIceWallHalfM = 1.5f;           // EST wall block half-size on the minimap
    private const float MjBigCircleR = 4.5f;             // EST
    private const float MjBigCircleSec = 4.0f;           // warn 340005401 dur 4 s
    private const float MjGroundFireR = 5f;              // EST
    private const float MjGroundFireSec = 5.0f;          // warn 884843 dur 5 s

    // ── Mirrors: Mirror Ring, Mirror Beam ────────────────────────────────────────────────────────────────────
    private const float MjRingBlockM = 6f;               // EST ice wall within this of a lit mirror (centre side) = blocked
    private const float MjRingOuterM = 30f;              // EST ring danger outer radius around the mirror
    private const float MjRingInnerM = 12f;              // EST ring danger inner radius (warn shape[1] 0.4)
    private const float MjRingSec = 3.0f;                // warn 340006801 dur 3 s → instant kill
    private const float MjRingPlanHoldSec = 20f;         // EST planning markers shown this long after the last Blizzard / Tether buff
    private const float MjBeamSec = 3.0f;                // step 1: warn 340001401 dur 3 s
    private const float MjBeamWidthM = 2f;               // EST step-1 line width
    private const float MjBeamAimDeg = 5f;               // target = a player within ± this of the clone's yaw (nearest)
    private const long  MjBeamJoinMs = 1000;             // step-1 casts within this = one cycle
    private const float MjRepeatAfterSec = 10f;          // EST cycle start → step-2 fire until the repeat dummies are seen
    private const float MjRepeatSec = 5.0f;              // step 2: warn 340005701 dur 5 s ("Frostbeam")
    private const float MjRepeatWidthM = 8f;             // EST one wide strip per lit mirror, through the centre
    private const float MjRepeatLenM = 50f;              // EST strip length from the mirror across the room

    // ── Ids ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const int MjBlameBuff = 884852, MjSpreadBuff = 884807, MjTankBuff = 884800, MjCloneStrike1 = 884841,
                      MjCloneStrike2 = 884804, MjBlizzardBuff = 884857, MjTetherBuff = 884840, MjLitBuff = 884827,
                      MjCircleBuff = 884831, MjFireBuff = 884843;
    private const int MjStarClone = 34001, MjTetherClone = 34003, MjBeamClone = 34031, MjCircleCaster = 34005, MjFireCaster = 34014;
    private const int MjGuiltDummy = 3400012, MjWorthDummy = 3400014, MjTornadoA = 3400005, MjTornadoB = 3400008,
                      MjTornadoC = 3400009, MjWallDummy = 3400011, MjRingDummy = 3400019, MjRepeatDummy = 3400007;
    private const int MjGuiltSkill = 3400062, MjWorthSkill = 3400064, MjStarSkill = 3400006, MjBeamSkill = 3400014;
    private static bool MjIsMirror(int id) => id == 34007 || id == 34008 || id == 34030;
    private static bool MjIsTornado(int id) => id == MjTornadoA || id == MjTornadoB || id == MjTornadoC;

    // Row keys (constant strings — no per-scan formatting). Buff-backed keys start with the buff id (see header).
    internal const string MjKeyBlame = "884852:mj", MjKeySpread = "884807:mj", MjKeyTank = "884800:mj",
                          MjKeyClone1 = "884841:mj", MjKeyClone2 = "884804:mj", MjKeyBlizzard = "884857:mj",
                          MjKeyTether = "884840:mj";
    private const string MjKeyGuilt = "mj:guilt", MjKeyWorth = "mj:worth", MjKeyStar = "mj:star", MjKeyTornado = "mj:tornado",
                         MjKeyCircles = "mj:circles", MjKeyFire = "mj:fire", MjKeyRing = "mj:ring";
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
        _mjSince.Clear(); ResetMirrorStar(); ResetMirrorMirrors(); ResetMirrorDiag(); ClearMirrorMove();
    }

    private void MirrorJudgmentRows()
    {
        long now = Environment.TickCount64;
        MjTrackSpawns(now);
        MjBeginMove();
        MirrorSlotsUpdate();          // lit mirrors (.Mirrors.cs) — the Ring / Beam / Blizzard hint read it
        MirrorMobbingRows(now);
        MirrorMarkRows(now);
        MirrorStarRows(now);
        MirrorIceRows(now);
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
