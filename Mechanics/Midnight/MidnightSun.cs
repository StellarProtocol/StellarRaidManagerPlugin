using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Twilight's Edge Phase II — "Lampsis: Midnight Sun" (MonsterTable 103500; 103510 / 103520 = the same boss on the other
// difficulties). Approved spec _scratch/s4dungeons/raid13031/SPEC_midnight_sun.md + prototypes twilight-p2-*.html (user
// 2026-12-21); data ANALYSIS_p2_midnight_sun.md (recording mechrec_13031_20261221_195120_replay, Brutal).
// THIS file = every manual size / timing constant (Rule 12: MEASURED from that recording unless tagged `// EST`, never
// auto-learned), the ids, and the tick dispatcher. The rules read only an MsFrame (MsFrame.cs) — the same code runs live
// and in the Mechanic Replay. Mechanics:
//   .Vortex.cs    1 Vortex (Light Constructs, expanding vortex, meteors)
//   .Judgment.cs  2 Judgment (no-entry centre, rotating pillars, yellow circles) + My Sin / Ultimate Sin
//   .Phantom.cs   3 Phantoms (spawn spots, first-skill shapes, dodged / missed)
//   .Tank.cs      4 Tank buster + Fragile          .Strips.cs  5 Strips (10350008 / 09 boxes)
//   .Sky.cs       6 Sky phase (Flare Orbs, strike circles, boss red circle)
//   .Out.cs       outputs (rows / cards / shapes), cached texts, geometry helpers
// Map words are ENGLISH only (map font); rows and cards are localized (McText).
internal sealed partial class MidnightSun
{
    // ── Arena ───────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const float ArenaR = 34.7f;                    // same platform as Phase I (bossroom edge walk)

    // ── Ids ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const int Boss = 103500, BossB = 103510, BossC = 103520;
    internal const int Vortex = 103509, LcA = 103508, LcB = 103511;
    internal const int Domain = 10350021, Pillar = 10350052, Yellow = 10350029;
    internal const int PhK = 103501, PhS = 103502, PhL = 103503, PhB = 103504;
    internal const int Orb = 10350012, SkyDomain = 10350017, Strike = 829653, OrbBoom = 10350013;   // OrbBoom: an orb's raid explosion
    internal const int DropHost = 10350019, SpotHost = 10350005, StripCaster = 1000;

    internal const int BVortex = 829623, BVortexBar = 829658, BLcActive = 829635, BPull = 829624, BExpand = 829627,
                       BMeteor = 829626, BDomain = 829633, BYellowEnd = 829643, BPillar = 829620, BYellow = 829644,
                       BHits = 829604, BStacks = 829602, BUltSin = 829603, BMarkFake = 829640, BMarkReal = 829641,
                       BPraise = 829607, BTank = 829639, BFragile = 829654, BStripMark = 829609, BOrbUp = 829612,
                       BOrbCalled = 829618, BStrike = 829653, BAbsorbed = 829613, BAir = 829616, BSky = 829621, BOrbFall = 829614;   // 829614: the orb falls (not taken)

    internal const long WExpand = 829627, WDrop = 1035001901, WYellow = 1035002901, WSpot = 1035000501,
                        WPhK = 109051101, WPhS = 109061101, WPhL = 109071101, WPhB = 109081101,
                        WTank = 829639, WStrike = 829653, WBossCircle = 1035001501;
    internal const int  CStripA = 10350008, CStripB = 10350009, CPhK2 = 1090512, CPhS2 = 1090612, CPhL2 = 1090712, CPhB2 = 1090812;

    /// <summary>Config ids the sources must deliver (besides every player).</summary>
    internal static readonly int[] Bases =
        { Boss, BossB, BossC, Vortex, LcA, LcB, Domain, Pillar, Yellow, PhK, PhS, PhL, PhB, Orb, SkyDomain, Strike, DropHost,
          SpotHost, StripCaster, OrbBoom };
    internal static readonly int[] BuffIds =
        { BVortex, BVortexBar, BLcActive, BPull, BExpand, BMeteor, BDomain, BYellowEnd, BPillar, BYellow, BHits, BStacks, BUltSin,
          BMarkFake, BMarkReal, BPraise, BTank, BFragile, BStripMark, BOrbUp, BOrbCalled, BStrike, BAbsorbed, BAir, BSky, BOrbFall };
    internal static readonly long[] WarnShows =
        { WExpand, WDrop, WYellow, WSpot, WPhK, WPhS, WPhL, WPhB, WTank, WStrike, WBossCircle };
    internal static readonly int[] CastSkills = { CStripA, CStripB, CPhK2, CPhS2, CPhL2, CPhB2 };

    // ── 1 Vortex ────────────────────────────────────────────────────────────────────────────────────────────────────
    private const float VxMarkR = 5f;                       // centre MARKER only (spec: not its reach — it hurts everyone)
    private const float VxExpandR = 10.5f;                  // warn 829627 scale 21 (Ø)
    private const long  VxExpandWarnMs = 5000;              // warn 829627 dur 5.0 s (the hit is timed from the warn start)
    private const long  VxExpandBuffMs = 6000;              // buff 829627 dur 6.0 s (fallback when no warn was seen)
    private const int   VxConstructs = 3;
    private const float MeteorR = 5f;                       // drop warn 1035001901 scale 10 (Ø)
    private const long  DropMs = 2700;                      // drop warn dur 2.7 s
    private const long  DropStepMs = 2000;                  // drops every 2 s (first ≈ 1.85 s after 829626)
    private const long  DropFadeMs = 1000;                  // a drop circle fades out over this after its impact (map only)
    private const int   MeteorDrops = 3;
    private const float PartyNearM = 5f;                    // a teammate this close to the meteor player = PARTY IN RANGE

    // ── 2 Judgment ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const float CentreR = 15.5f;                    // domain warn 1035002101 scale 31 (Ø)
    private const float PillarR = 6f;                       // pillar warn 829620 scale 12 (Ø)
    private const float PillarRate = 7.5f;                  // °/s clockwise (yaw grows) — measured 7.48–7.54 (spec ~7.3)
    private const float PillarLookSec = 2f;                 // PILLAR COMING when one reaches you within this
    private const float YellowR = 15.5f;                    // yellow warn 1035002901 scale 31 (Ø)
    private const long  YellowArmMs = 5000;                 // yellow warn dur 5.0 s → solid
    private const int   SinBoxes = 5;                       // hits per stack / stacks to Ultimate Sin (the "n/5" counts)
    private const int   UltSinAt = 4;                       // stacks: the next one is Ultimate Sin

    // ── 3 Phantoms ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const float SpotR = 5f;                         // spawn-spot warn 1035000501 scale 10 (Ø)
    private const long  SpotMs = 5000;                      // spawn-spot warn dur 5.0 s
    // First skill per phantom type (index 0 K katana, 1 S staff, 2 L spear, 3 B bow): warn dur, shape size, offset.
    private static readonly long[]  PhWarnMs = { 3000, 2600, 1400, 2000 };
    private static readonly float[] PhR      = { 5.25f, 4.5f, 0f, 4.25f };       // circle / fan radius (scale / 2)
    private static readonly float[] PhFwd    = { 0f, 1.0f, 0f, 2.2f };            // warn offset_.z (recorded)
    private const float PhFanHalf = 120f;                   // katana: sector 0.67 → 240° (120° gap behind = safe)
    private const float PhSpearW = 4f, PhSpearL = 8f;       // spear box 4 × 8 m forward (spec)
    private const long  PhDodgeGraceMs = 1000;              // Praise lands 0.3–0.7 s after the warn ends → not "missed" yet
    private const long  PhRaidHitMs = 2700;                 // EST warn end → second skill (raid hit); measured 0.9–2.7 s
    private const long  PhWaveIdleMs = 3000;                // nothing left this long → the phantom wave is over

    // ── 4 Tank buster ───────────────────────────────────────────────────────────────────────────────────────────────
    private const float TankR = 5f;                         // warn 829639 scale 10 (Ø)
    private const long  TankMs = 4100;                      // warn 829639 dur 4.1 s

    // ── 5 Strips ────────────────────────────────────────────────────────────────────────────────────────────────────
    private const float StripBack = 8f;                     // origin = caster + right·(−8) + forward·(∓8) (show data)
    private const float StripRotA = 35f, StripRotB = 125f;  // direction = caster yaw + this
    private const float StripL = 20f, StripW = 3.5f;        // EST from 66 recorded hits on the SETTLED caster pose (confirm in game)
    private const float StripSideShift = 0.25f;             // centre line right of the origin line (hits at side −1.5 … +2.0)
    private const long  StripHitMs = 1700;                  // cast → hit
    private const long  StripSolidMs = 1000;                // dashed until this much is left
    private const int   StripCount = 5;
    private const long  StripSeqGapMs = 6000;               // a cast this long after the last = a new sequence

    // ── 6 Sky ───────────────────────────────────────────────────────────────────────────────────────────────────────
    private const float StrikeR = 3f;                       // warn 829653 scale 6 (Ø)
    private const long  StrikeMs = 7000;                    // warn 829653 dur 7.0 s → launches whoever stands in it
    private const long  OrbExplodeMs = 2600;                // Flare Absorption → explosion 10350013 on the raid
    private const long  BossCircleMs = 8500;                // warn 1035001501 dur 8.5 s
    private const int   OrbCount = 5;

    // ── Warn / cast history ─────────────────────────────────────────────────────────────────────────────────────────
    internal const long WarnKeepMs = 15_000;                // sources deliver warns / casts this far back (replay seek rebuild)

    /// <summary>Developer log sink ([MechMidnight] lines) — null when the diagnostics gate is off.</summary>
    public Action<string>? Log;
    /// <summary>A boss (or a running mechanic) is here — the rules produced something this tick.</summary>
    public bool Active { get; private set; }

    private MsFrame _f = null!;
    private long _now, _self;
    private bool _selfOk;                                  // self position known and alive
    private float _sx, _sz;
    private long _lastWarnSeq = -1, _lastCastSeq = -1;
    private readonly List<MsWarn> _warns = new();          // relevant warns, oldest first
    private readonly List<MsCast> _casts = new();
    private readonly Dictionary<long, int> _entIx = new();
    private readonly Dictionary<(long, int), int> _buffIx = new();
    private readonly Dictionary<(long, int), long> _buffSeen = new();   // first-seen tick of a buff with no start
    private static readonly HashSet<long> WarnSet = new(WarnShows);
    private static readonly HashSet<int> CastSet = new(CastSkills);

    /// <summary>Drop every rule state (scene change, replay seek / View-as switch): the next tick rebuilds from the frame.</summary>
    public void Reset()
    {
        _lastWarnSeq = _lastCastSeq = -1;
        _warns.Clear(); _casts.Clear(); _buffSeen.Clear();
        ResetVortex(); _lcDead.Clear(); ResetJudgment(); ResetPhantom(); ResetStrips(); ResetSky();
        _usinLogged.Clear();
        ClearOut();
        Active = false;
    }

    public void Tick(MsFrame f)
    {
        _f = f; _now = f.Now; _self = f.Self;
        BeginOut();
        Index();
        bool boss = FindBase(Boss) >= 0 || FindBase(BossB) >= 0 || FindBase(BossC) >= 0;
        Active = boss;
        if (!boss)
        {
            // Wipe / kill / left the arena: nothing to show; start clean next time (a new pull).
            if (_warns.Count > 0 || _vxOn || _jOn || _skyOn) Reset();
            EndOut();
            return;
        }
        VortexRules();
        JudgmentRules();
        SinRules();
        PhantomRules();
        TankRules();
        StripRules();
        SkyRules();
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
        // New warns / casts (Seq beyond the last read), kept ≤ WarnKeepMs.
        foreach (var w in _f.Warns)
            if (w.Seq > _lastWarnSeq && WarnSet.Contains(w.Show)) { _warns.Add(w); OnWarn(w); }
        foreach (var w in _f.Warns) if (w.Seq > _lastWarnSeq) _lastWarnSeq = w.Seq;
        foreach (var c in _f.Casts)
            if (c.Seq > _lastCastSeq && CastSet.Contains(c.Skill)) { _casts.Add(c); OnCast(c); }
        foreach (var c in _f.Casts) if (c.Seq > _lastCastSeq) _lastCastSeq = c.Seq;
        while (_warns.Count > 0 && (_now - _warns[0].Tick > WarnKeepMs || _warns.Count > 128)) _warns.RemoveAt(0);
        while (_casts.Count > 0 && (_now - _casts[0].Tick > WarnKeepMs || _casts.Count > 64)) _casts.RemoveAt(0);
    }

    private void OnWarn(in MsWarn w)
    {
        if (Log == null) return;
        if (w.Show == WDrop || w.Show == WSpot) return;          // logged as groups by their rules
        Log($"warn {w.Show} host {w.Host} at {Pose(w.HasPos, w.X, w.Z, w.Yaw)}");
    }

    private void OnCast(in MsCast c)
    {
        if (c.Skill == CStripA || c.Skill == CStripB) StripCast(c);
        else Log?.Invoke($"cast {c.Skill} by {c.Base}/{c.Caster}");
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

    private long EndOf(in MsBuff b) => b.Dur > 0 ? StartOf(b) + b.Dur : 0;

    /// <summary>Latest warn of this show (host = 0: any) started in [from, to].</summary>
    private bool WarnFor(long show, long host, long from, long to, out MsWarn w)
    {
        for (int i = _warns.Count - 1; i >= 0; i--)
        {
            var x = _warns[i];
            if (x.Show != show || x.Tick < from || x.Tick > to || (host != 0 && x.Host != host)) continue;
            w = x; return true;
        }
        w = default; return false;
    }

    private static bool IsSame(long a, long b) => a != 0 && b != 0 && (a >> 16) == (b >> 16);   // isClient bit
    private bool IsSelf(long uuid) => IsSame(uuid, _self);

    private static string Pose(bool has, float x, float z, float yaw) =>
        has ? $"({x:0.0},{z:0.0}) yaw {(float.IsNaN(yaw) ? "?" : yaw.ToString("0.0"))}" : "no pose";
}
