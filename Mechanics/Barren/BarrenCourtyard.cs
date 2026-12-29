using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Barren Courtyard (Wasteland Court) 6615 — boss Wirda 4711. Approved spec _scratch/s4dungeons/barren/ANALYSIS_6615.md
// ("Mechanic N … APPROVED" sections) + prototypes barren-{voidmark,tankbuster,voidscar-waves,hruga-shadow,stack,wheels,
// chains,chains-line}-APPROVED.html (user 2026-12-22); data mechrec_6615_20261215_220333.jsonl (old recorder format) + video.
// Same shape as Midnight Sun (Mechanics/Midnight): the rules read only an MsFrame (MsFrame.cs) + BcInputs (Void Mark fx
// codes, DBM countdowns, the boss shield, the 884608 chain links), and write rows / cards / map shapes. Live source =
// MechanicCalloutTracker.Barren.cs. THIS file = every manual size / timing constant (Rule 12: MEASURED from that recording
// unless tagged `// EST`, never auto-learned), the ids and the tick dispatcher. Mechanics:
//   .VoidMark.cs (+ .VoidMark.Plan.cs / .VoidMark.Out.cs)  1 Void Mark swaps (orbs, swap plan, cards, row, map)
//   .Tank.cs        2 Tank buster
//   .Puddles.cs     1→3 Voidscar Rend carriers, puddles, wave rings, moving-puddle hazard, Phantom Shade, Disorder
//   .Shadow.cs (+ .Shadow.Map.cs)  4 Hruga's Shadow: raid hit, boss shield, Engram rings, orbs, Omens
//   .Stack.cs       5 Stack / share
//   .Wheels.cs      6 Wheels (Fate / Misery / Despair) + Devour
//   .Chains.cs (+ .Out / .Order)     7 Near/Far chains (clone 4702 puddles, hit order, chain line; a finished round's
//                   crystals are released to .Puddles.cs — they orbit + wave in the next Hruga's Shadow)
//   .Out.cs         outputs (rows / cards / shapes), cached texts, geometry helpers
// Map words are ENGLISH only (the map's 5×7 font: A–Z, digits, . / · + -); rows and cards are localized (McText).
internal sealed partial class BarrenCourtyard
{
    // ── Arena (boss spawn = centre; 99 % of player positions within r 20) ───────────────────────────────────────────
    internal const float Cx = -25.05f, Cz = 39.86f, ArenaR = 20f;

    // ── Ids ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const int Boss = 4711, BossA = 4701, Clone = 4702, Orb = 470131, VmCast = 470132, PudBlack = 884606, PudWhite = 884607;
    internal const int BMark = 884659, BSettle = 884660, BDisorder = 884661, BSwap = 884664, BOrbIdle = 884665,
                       BTank = 884603, BRendBlack = 884618, BRendWhite = 884619, BShade = 884647;
    internal static readonly int[] BWaves = { 884643, 884644, 884645, 884646 };   // ring 1..4 warn buffs on the puddle dummy
    internal const int DbmResolve = 47013201;               // DbmTable "Voidscar Dissolution" (虚痕の剥解)
    // 4 Hruga's Shadow: cast, DBM, raid hit / freeze, phase buff, boss Emergence, orb-follow, Engram pool dummy, Omen add.
    internal const int HsCast = 470119, DbmShadow = 47011901, BHsHit = 884631, BHsFreeze = 884633, BHsPhase = 884634,
                       BEmergence = 884636, BOrbFollow = 884641, Pool = 884642, Omen = 4703, PoolCast = 470121, OmenCast = 170402;
    internal static readonly int[] HsOrbs = { 884640, 884668, 884669, 884670, 884671 };   // energy-ball dummies (884640 seen)
    // 5 Stack · 6 Wheels · 7 Near/Far chains.
    internal const int BStack = 884604, BFate = 884614, BMisery = 884615, BDespair = 884616, BDevour = 884617,
                       BChain = 884608, BNear = 884609, BFar = 884610, NearCast = 470112, FarCast = 470113, CloneCast = 470111;

    /// <summary>Config ids the source must deliver (besides every player).</summary>
    internal static readonly int[] Bases =
        { Boss, BossA, Clone, Orb, PudBlack, PudWhite, Pool, Omen, 884640, 884668, 884669, 884670, 884671 };
    internal static readonly int[] BuffIds =
        { BMark, BSettle, BDisorder, BSwap, BOrbIdle, BTank, BRendBlack, BRendWhite, BShade, 884643, 884644, 884645, 884646,
          BHsHit, BHsFreeze, BHsPhase, BEmergence, BOrbFollow, BStack, BFate, BMisery, BDespair, BDevour, BChain, BNear, BFar };
    /// <summary>Skill casts the rules read (MsFrame.Casts).</summary>
    internal static readonly int[] CastSkills = { VmCast, HsCast, PoolCast, OmenCast, NearCast, FarCast, CloneCast };

    // ── 1 Void Mark ─────────────────────────────────────────────────────────────────────────────────────────────────
    private const long  VmFallbackMs = 25_000;              // marks → resolve (884660) when no DBM countdown was pushed (21.4–
                                                            // 40.6 s seen) — already past the orbs' despawn, used as the deadline
    private const long  VmDbmMs = 15_000;                   // DbmTable 47013201 CountCDTime 15 s (countdown → ≈ resolve CAST)
    private const long  VmDeadlineMs = 1_800;               // swap deadline = DBM end + this: the swap orbs vanish (cast 470132
                                                            // + 0.9–1.2 s = DBM end + 1.8 / 2.4 / 3.3 s) // EST: earliest orb despawn of 3 runs
    private const long  VmCloseGraceMs = 3_000;             // past the DEADLINE with no 884660 / Disorder seen → the window
                                                            // closes = DBM end + 4.8 s; the real resolve closes it first (884660 at
                                                            // cast + 0.9 s, Disorder cast + 2.0 s = DBM end + 3.5–4.4 s, 2 runs)
    private const long  VmDeadlineLogMs = 1_000;            // dev log: orb despawn / your swap this close to the deadline
    private const float OrbR = 3f;                          // orb warn 47013101 scale 6 (Ø)
    private const long  OrbChargeMs = 3_100;                // 884665 removed (a player entered) → 884664 swap ~3.1 s later
    private const long  OrbFadeMs = 2_000;                  // a used orb fades out green (map only, approved)
    private const long  VmMatchedCardMs = 3_000;            // MATCHED card (approved: 3 s, then the row is enough)
    private const long  VmTooLateMs = 3_500;                // a swap takes ≈ 3.5 s (entry → fx change)
    private const long  VmSwapPairMs = 1_500;               // two players' fx changing this close together (and fitting the
                                                            // swap rule) = one swap
    private const int   VmOrbs = 6;                         // orbs per round (when none is scanned yet)
    private const int   VmMaxRounds = 4;                    // planner depth (search cap; real rounds needed 1–2)

    // ── 2 Tank buster ───────────────────────────────────────────────────────────────────────────────────────────────
    private const float TankR = 3f;                         // warn 470106 scale 6 (Ø)
    private const long  TankMs = 5_100;                     // buff 884603 → hit 470107: 5.1 s (2 samples)

    // ── 1→3 Puddles / waves ─────────────────────────────────────────────────────────────────────────────────────────
    private const long  RendMs = 4_000;                     // Voidscar Rend 884618 / 884619 dur 4.0 s (→ puddle at +4.2 s)
    private const float RendR = 2f;                         // dashed carrier circle (prototype 14 px at 7.25 px/m) // EST map size
    private const float PuddleR = 1.5f;                     // puddle marker (prototype 11 px) // EST map size
    private const float PuddleHazardR = 3f;                 // moving puddle hurts within ~3 m (hit at 1.0–1.9 m, not 3.2 m) // EST
    private const float PuddleMergeR = 1f;                  // puddles closer than this are one spot ("BLACK ×2")
    private const float PuddleMoveM = 0.5f;                 // moved this far from its drop spot = orbiting
    private const long  PuddleGraceMs = 800;                // a new 884606/884607 dummy waits this long before it can be a Voidscar
                                                            // puddle: the near/far crystals share the ids and spawn ~0.2 s BEFORE
                                                            // the clone that classifies them (log 12-22 18:08:26.415 → .623)
    private static readonly float[] WaveOuterR = { 5.25f, 8.25f, 12.5f, 16.5f };   // warn scale 10.5 / 16.5 / 25 / 33 (Ø)
    private static readonly float[] WaveInner  = { 0.6f, 0.75f, 0.76f, 0.83f };    // warn shape inner ratio
    private const long  WaveWarnMs = 4_000;                 // ring warn dur 4.0 s (buff dur reads 5.0 — the warn is the hit)
    private const long  WaveSolidMs = 1_000;                // dashed until this much is left, then solid
    private const int   BlackDir = -1, WhiteDir = 1;        // orbit sense before it is measured: −1 = bearing falls (counter-
                                                            // clockwise seen from above, +Z up / +X right), 15°/s
    private const float OrbitArrowDeg = 20f;                // arrow arc length on the map
    private const long  ShadeCardMs = 4_000;                // VOIDSCAR HIT card
    private const long  DisorderCardMs = 4_000;             // WRONG COLOUR card
    private const int   ShadePct = 10;                      // −10 % damage dealt per Phantom Shade stack

    // ── 4 Hruga's Shadow ────────────────────────────────────────────────────────────────────────────────────────────
    private const long  HsDbmMs = 15_000;                   // DbmTable 47011901 CountCDTime 15 s: its end = the CAST 470119
                                                            // (1.5–4 s before it, 2 runs), NOT the raid hit
    private const long  HsHitMs = 15_000;                   // cast 470119 → raid hit 884631 / 884633: +15.1 / +14.9 s (2 runs)
    private const long  HsNoCastMs = 10_000;                // DBM-only phase: no cast / hit buffs / pools this long past the
                                                            // estimated hit → the phase closes // EST
    private const long  HsPulseMs = 6_400;                  // first raid pulse at cast + 6.3-6.5 s (4 recordings, damage events)
                                                            // (pulses repeat ~1.5 s until the hit) → card + row count to it
    private const long  HsRowLeadMs = 10_000;               // the pre-hit row shows only this close to the first pulse (user
                                                            // decision 12-22: the DBM push alone is ~24 s ahead = too early)
    private const long  HsMaxMs = 120_000;                  // after the hit with no end signal → the phase closes // EST (seen 41 s)
    private const long  HsRejoinMs = 30_000;                // pools seen this long after a phase ended = a new phase (joined late)
    internal const long ShieldReadMs = 500;                 // boss shield read rate (2 Hz, only while the phase wants it)
    private const float HsPoolR = 2f;                       // Engram pool ring (prototype 15 px; no table size) // EST
    private const float HsOrbR = 1.5f;                      // energy-ball disc + white rim (CN port r 1.2; bigger = option B)
    private const float HsOrbEnterR = HsPoolR + 1f;         // an orb that vanished this close to a pool went into it // EST
    private const float HsOmenR = 0.8f;                     // Omen dot
    private const float HsOmenLineM = 3f;                   // short dashed line from an Omen toward the boss
    private const int   HsRings = 4;                        // Engram pools per phase
    private const int   HsOmenStack = 15;                   // an Omen reaching the boss = Emergence +15 (rec 1433.9)
    private const int   HsOmenMinJump = 12;                 // one tick's Emergence rise ≥ this = an arrival (the cast ramp is +3)
    private const long  HsOmenFlashMs = 3_000;              // shield row orange outline + "OMEN +n" (approved option A)

    // ── 5 Stack ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private const float StackR = 5f;                        // warn 470108 scale 10 (Ø)
    private const long  StackMs = 5_000;                    // 884604 (4.9 s) → hit 470109 at the 5 s warn end (1 sample)
    private const int   PartySize = 5;                      // "n/5" denominators (fewer living players → their count)

    // ── 6 Wheels ────────────────────────────────────────────────────────────────────────────────────────────────────
    private const float FateR = 4.25f;                      // warn scale 8.5 (Ø)
    private const float MiseryR = 2.1f;                     // warn scale 4.25 (Ø)
    private const float DespairR = 6f;                      // never seen; the live warn feed carries no scale here // EST
    private const long  WheelResolveMs = 7_000;             // wheel buffs → Devour 884617 7.0 s later (1 sample)
    private const long  DevourCardMs = 4_000;               // DEVOUR card (like Disorder / Phantom Shade)
    private const int   DevourPct = 50;                     // −50 % damage dealt, 10 s

    // ── 7 Near/Far chains ───────────────────────────────────────────────────────────────────────────────────────────
    private const long  NfFirstMs = 21_500;                 // clone 4702 appears → hit 1 (1 sample)
    private const long  NfStepMs = 4_000;                   // hits one by one every 4 s (1853.6 / 1857.6 / 1861.5)
    private const long  NfSpawnWinMs = 3_000;               // puddles spawned this close to the clone = chain puddles (0.2 s seen)
    private const long  NfHitGraceMs = 1_500;               // a hit due this long ago with no cast seen → still waiting for it
    private const float NearR = 12f;                        // 470112 warn scale 24 (Ø)
    private const float FarHoleR = 12.4f;                   // 470113 warn scale 75, inner .33 → safe r 12.4 around the white
    private const float FarOuterR = 60f;                    // far band outer edge: beyond the arena from anywhere inside it
    private const float NfPudR = 1.4f;                      // puddle marker (prototype 10 px) // EST map size
    private const int   NfHits = 4;

    // ── Boss down ───────────────────────────────────────────────────────────────────────────────────────────────────
    private const long  BossGoneMs = 1_500;                 // boss (seen alive) missing from the scan this long = gone → every
                                                            // Barren row / card / map mark cleared until a new pull // EST

    /// <summary>Developer log sink ([MechBarren] lines) — null when the diagnostics gate is off.</summary>
    public Action<string>? Log;
    /// <summary>The boss (or a running mechanic) is here — the rules produced something this tick.</summary>
    public bool Active { get; private set; }

    private MsFrame _f = null!;
    private BcInputs _in = null!;
    private long _now, _self;
    private bool _selfOk;
    private float _sx, _sz;
    private readonly Dictionary<long, int> _entIx = new();
    private readonly Dictionary<(long, int), int> _buffIx = new();
    private readonly Dictionary<(long, int), long> _buffSeen = new();

    public void Reset()
    {
        _buffSeen.Clear();
        ResetVoidMark(); ResetPuddles(); ResetShadow(); ResetWheels(); ResetChains();
        ClearOut();
        Active = false;
        _down = _bossSeen = false; _downUuid = 0;
    }

    public void Tick(MsFrame f, BcInputs x)
    {
        _f = f; _in = x; _now = f.Now; _self = f.Self;
        BeginOut();
        Index();
        bool boss = false;
        long alive = 0, dead = 0;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var e = _f.Ents[i];
            if (e.IsPlayer || (e.Base != Boss && e.Base != BossA)) continue;
            boss = true;
            if (!e.Dead) { if (alive == 0) alive = e.Uuid; } else if (dead == 0) dead = e.Uuid;
        }
        if (BossDownCheck(boss, alive, dead)) { Active = false; EndOut(); return; }
        Active = boss || _vmOn || _pudSeen || _hsOn || _nfOn;
        if (!Active) { EndOut(); return; }
        VoidMarkRules();
        TankRules();
        ChainClassify();                 // before the Voidscar puddles: the near/far puddles share their config ids
        PuddleRules();
        ShadeRules();
        DisorderRules();
        ShadowRules(boss);
        StackRules();
        WheelRules();
        DevourRules();
        ChainRules(boss);
        EndOut();
    }

    // ── Boss down (kill or despawn) ─────────────────────────────────────────────────────────────────────────────────
    // Run 12-22: the boss died mid Void Mark round and through the kill cutscene the VM row kept counting, the Disorder row
    // (its buff outlives the fight) stayed and the map kept drawing. Boss DEAD (every boss entity Dead = HP ≤ 0) → down at
    // once; boss ABSENT from the scan (after it was seen alive) for BossGoneMs → down (wipe / reset despawn). Down = every
    // mechanic reset, no rows / cards / map until a NEW pull: a living boss that is not the one that died (a respawn after
    // a despawn counts — the body leaving the scan forgets its uuid). The live source also Reset()s once nothing is left.
    private bool _down, _bossSeen;
    private long _bossAliveAt, _downUuid;

    /// <summary>The boss died / left this pull; the rules stay silent until a new living boss shows.</summary>
    public bool BossDown => _down;

    private bool BossDownCheck(bool present, long alive, long dead)
    {
        if (_down)
        {
            if (!present) _downUuid = 0;
            if (alive == 0 || alive == _downUuid) return true;
            _down = false;                                        // a new pull: every mechanic was reset at the down
            Log?.Invoke("boss back: new pull");
        }
        if (alive != 0) { _bossSeen = true; _bossAliveAt = _now; return false; }
        bool isDead = present;                                    // boss entities here, none alive = killed
        if (!isDead && (!_bossSeen || _now - _bossAliveAt < BossGoneMs)) return false;
        Log?.Invoke(isDead ? "boss dead: Barren state cleared until a new pull" : "boss gone: Barren state cleared until a new pull");
        ResetVoidMark(); ResetPuddles(); ResetShadow(); ResetWheels(); ResetChains();
        ClearOut();
        _down = true; _downUuid = isDead ? dead : 0; _bossSeen = false;
        return true;
    }

    // ── Indexing (no allocation once warm) ──────────────────────────────────────────────────────────────────────────
    private void Index()
    {
        _entIx.Clear(); _buffIx.Clear();
        for (int i = 0; i < _f.Ents.Count; i++) _entIx[_f.Ents[i].Uuid] = i;
        for (int i = 0; i < _f.Buffs.Count; i++)
        {
            var b = _f.Buffs[i];
            var k = (b.Target, b.Id);
            if (!_buffIx.TryGetValue(k, out int old) || _f.Buffs[old].Start < b.Start) _buffIx[k] = i;   // newest wins
            if (b.Start == 0 && !_buffSeen.ContainsKey(k)) _buffSeen[k] = _now;
        }
        if (_buffSeen.Count > 512) _buffSeen.Clear();
        _selfOk = false;
        if (_self != 0 && TryEnt(_self, out var me) && me.HasPos && !me.Dead) { _selfOk = true; _sx = me.X; _sz = me.Z; }
    }

    private bool TryEnt(long uuid, out MsEnt e)
    {
        if (_entIx.TryGetValue(uuid, out int i)) { e = _f.Ents[i]; return true; }
        e = default; return false;
    }

    private int FindBase(int baseId)
    {
        for (int i = 0; i < _f.Ents.Count; i++) if (_f.Ents[i].Base == baseId && !_f.Ents[i].IsPlayer) return i;
        return -1;
    }

    private bool BuffOn(long target, int id, out MsBuff b)
    {
        if (_buffIx.TryGetValue((target, id), out int i)) { b = _f.Buffs[i]; return true; }
        b = default; return false;
    }

    private bool HasBuff(long target, int id) => _buffIx.ContainsKey((target, id));

    /// <summary>The buff's start in the source clock; its first-seen tick when the source had no start.</summary>
    private long StartOf(in MsBuff b) =>
        b.Start != 0 ? b.Start : _buffSeen.TryGetValue((b.Target, b.Id), out long t) ? t : _now;

    private static bool IsSame(long a, long b) => a != 0 && b != 0 && (a >> 16) == (b >> 16);   // isClient bit
    private bool IsSelf(long uuid) => IsSame(uuid, _self);
}

/// <summary>Barren-only inputs besides the shared MsFrame, refilled by the source every tick.</summary>
internal sealed class BcInputs
{
    /// <summary>Void Mark 884659 effect codes per carrier uuid ([slot1, slot2, slot3, lock], McBuffEffectPatch); a carrier
    /// without codes (the tank) is absent.</summary>
    public readonly Dictionary<long, int[]> MarkFx = new();
    /// <summary>Void Mark DBM countdown 47013201 end (source clock) ≈ the resolve CAST 470132 (seen 1.5–2.4 s after it; the
    /// orbs despawn at cast + 0.9 s, Disorder / Rend land at cast + 2.0 s), 0 = no countdown pushed. The swap deadline the
    /// rules count to is this + VmDeadlineMs.</summary>
    public long DbmResolveEnd;
    /// <summary>Hruga's Shadow DBM countdown 47011901 end (source clock) = the expected CAST 470119 (the raid hit is
    /// cast + 15 s), 0 = none pushed.</summary>
    public long DbmShadowEnd;
    /// <summary>Boss shield (Σ AttrShieldList Value), read only while the rules ask for it (WantShield). ShieldOk = the
    /// read path works this session (false → the row shows no %).</summary>
    public bool ShieldOk;
    public long ShieldCur;
    /// <summary>Every 884608 tether instance this tick (clone + near/far puddles): host, firer, the Linking target list and
    /// the PlayEffect / customize ids (McBuffEffectPatch) — input of TryReadChainOrder.</summary>
    public readonly List<BcLink> Links = new();
}

/// <summary>One 884608 buff instance. Arrays belong to McBuffEffectPatch (replaced, never mutated) — read only.</summary>
internal struct BcLink
{
    public long   Host, Fire;
    public int    BuffUuid;
    public long[] Targets;
    public int[]  Fx;
}
