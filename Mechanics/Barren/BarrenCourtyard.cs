using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Barren Courtyard (Wasteland Court) 6615 — boss Wirda 4711. Approved spec _scratch/s4dungeons/barren/ANALYSIS_6615.md
// ("Mechanic N … APPROVED" sections) + prototypes barren-{voidmark,tankbuster,voidscar-waves}-APPROVED.html (user
// 2026-12-22); data mechrec_6615_20261215_220333.jsonl (old recorder format) + its video.
// Same shape as Midnight Sun (Mechanics/Midnight): the rules read only an MsFrame (MsFrame.cs) + BcInputs (the Void Mark
// fx codes and the DBM resolve countdown), and write rows / cards / map shapes. Live source =
// MechanicCalloutTracker.Barren.cs. THIS file = every manual size / timing constant (Rule 12: MEASURED from that recording
// unless tagged `// EST`, never auto-learned), the ids and the tick dispatcher. Mechanics (phase A):
//   .VoidMark.cs (+ .VoidMark.Plan.cs / .VoidMark.Out.cs)  1 Void Mark swaps (orbs, swap plan, cards, row, map)
//   .Tank.cs        2 Tank buster
//   .Puddles.cs     1→3 Voidscar Rend carriers, puddles, wave rings, moving-puddle hazard, Phantom Shade, Disorder
//   .Out.cs         outputs (rows / cards / shapes), cached texts, geometry helpers
// Map words are ENGLISH only (the map's 5×7 font: A–Z, digits); rows and cards are localized (McText).
internal sealed partial class BarrenCourtyard
{
    // ── Arena (boss spawn = centre; 99 % of player positions within r 20) ───────────────────────────────────────────
    internal const float Cx = -25.05f, Cz = 39.86f, ArenaR = 20f;

    // ── Ids ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const int Boss = 4711, BossA = 4701, Clone = 4702, Orb = 470131, PudBlack = 884606, PudWhite = 884607;
    internal const int BMark = 884659, BSettle = 884660, BDisorder = 884661, BSwap = 884664, BOrbIdle = 884665,
                       BTank = 884603, BRendBlack = 884618, BRendWhite = 884619, BShade = 884647;
    internal static readonly int[] BWaves = { 884643, 884644, 884645, 884646 };   // ring 1..4 warn buffs on the puddle dummy
    internal const int DbmResolve = 47013201;               // DbmTable "Voidscar Dissolution" (虚痕の剥解)

    /// <summary>Config ids the source must deliver (besides every player).</summary>
    internal static readonly int[] Bases = { Boss, BossA, Clone, Orb, PudBlack, PudWhite };
    internal static readonly int[] BuffIds =
        { BMark, BSettle, BDisorder, BSwap, BOrbIdle, BTank, BRendBlack, BRendWhite, BShade, 884643, 884644, 884645, 884646 };

    // ── 1 Void Mark ─────────────────────────────────────────────────────────────────────────────────────────────────
    private const long  VmFallbackMs = 25_000;              // marks → resolve when no DBM countdown was pushed (21.4–40.6 s seen)
    private const long  VmDbmMs = 15_000;                   // DbmTable 47013201 CountCDTime 15 s (countdown → resolve cast)
    private const long  VmCloseGraceMs = 3_000;             // past the resolve time with no 884660 seen → the window closes
    private const float OrbR = 3f;                          // orb warn 47013101 scale 6 (Ø)
    private const long  OrbChargeMs = 3_100;                // 884665 removed (a player entered) → 884664 swap ~3.1 s later
    private const long  OrbFadeMs = 2_000;                  // a used orb fades out green (map only, approved)
    private const long  VmMatchedCardMs = 3_000;            // MATCHED card (approved: 3 s, then the row is enough)
    private const long  VmTooLateMs = 3_500;                // a swap takes ≈ 3.5 s (entry → fx change)
    private const long  VmSwapPairMs = 1_500;               // two players' fx changing this close together = one swap
    private const int   VmOrbs = 6;                         // orbs per round (when none is scanned yet)
    private const int   VmMaxRounds = 4;                    // planner depth (the hard case needs 2)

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
        ResetVoidMark(); ResetPuddles();
        ClearOut();
        Active = false;
    }

    public void Tick(MsFrame f, BcInputs x)
    {
        _f = f; _in = x; _now = f.Now; _self = f.Self;
        BeginOut();
        Index();
        bool boss = FindBase(Boss) >= 0 || FindBase(BossA) >= 0;
        Active = boss || _vmOn || _pudSeen;
        if (!Active) { EndOut(); return; }
        VoidMarkRules();
        TankRules();
        PuddleRules();
        ShadeRules();
        DisorderRules();
        EndOut();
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
    /// <summary>Resolve time from the game's DBM countdown (source clock), 0 = no countdown pushed.</summary>
    public long DbmResolveEnd;
}
