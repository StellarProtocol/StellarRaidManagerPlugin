using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Twilight's Edge Phase III — "Lampsis: Polar Night" (hittable core MonsterTable 103601; 103610 / 103620 = the other
// difficulties; caster 103600). Approved spec _scratch/s4dungeons/raid13031/SPEC_polar_night.md (one mechanic at a time) +
// prototypes twilight-p3-*.html (user 2026-12-28); facts Knowledge Base/Mechanic-Callouts.md "Twilight's Edge Phase III"
// (recording mechrec_13031_20261228_194707_replay, Hard). Same shape as Midnight Sun / Barren Courtyard: the rules read only
// an MsFrame (Mechanics/Midnight/MsFrame.cs) and write rows / cards / map shapes — the same code runs live
// (MechanicCalloutTracker.Polar.cs), in the Mechanic Replay and in the offline harness.
// THIS file = every manual size / timing constant (Rule 12: MEASURED unless tagged `// EST`, never auto-learned), the ids and
// the tick dispatcher. Mechanics:
//   .Corrosion.cs     1 Dark Corrosion stacks (row, cards) + Dark Annihilation
//   .Moons.cs         2 Moon Fans + rings (row, cards, warnings, fan geometry), .Moons.Map.cs map shapes + green patch
//   .Swords.cs        4 Twin Swords (row, cards, aim, way out, map)
//   .Holes.cs         3 Black Holes (row, cards, fired / inside rules), .Holes.Map.cs their map circles
//   .Crash.cs         5 Moon Crash (row, card, safe side, way out)
//   .Darkfall.cs      6 Darkfall (row, card, the 4 lights and who is in them)
//   .Out.cs           outputs (rows / cards / shapes), cached texts
internal sealed partial class PolarNight
{
    // ── Ids ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const int Core = 103601, CoreB = 103610, CoreC = 103620, Caster = 103600, LightMoon = 103602, DarkMoon = 103603;
    internal const int BCorrosion = 829721, BAnnihilation = 829722, BDarkfall = 829719, BInLight = 829715, BHole = 829713;
    internal const int BLight = 829714, BHome = 829716;     // on a Darkfall light: it is there · it is home
    internal const int CHole = 10360096;                    // a hole dummy's own cast = its spawn
    internal const int CSword = 10360095;                   // a Twin Sword dummy's own cast = its spawn
    internal const int CCrash = 10360011, CDark = 10360012; // the boss's own casts: Moon Crash, Darkfall
    internal const int DarkLight = 10360097;                // a Darkfall light (dummy)
    internal const long WFanLight = 1036009901, WFanDark = 1036009801, WRingLight = 829710, WRingDark = 829711, WSword = 1036009501;
    internal const float ArenaR = MidnightSun.ArenaR;       // same platform

    /// <summary>Config ids the sources must deliver (besides every player).</summary>
    internal static readonly int[] Bases = { Core, CoreB, CoreC, Caster, LightMoon, DarkMoon, DarkLight };
    internal static readonly int[] BuffIds = { BCorrosion, BAnnihilation, BDarkfall, BInLight, BHole, BLight, BHome };
    internal static readonly int[] CastSkills = { CHole, CSword, CCrash, CDark };
    internal static readonly long[] WarnShows = { WFanLight, WFanDark, WRingLight, WRingDark, WSword };
    /// <summary>Config id of a hole / sword dummy: shared by many player skill objects, so NOT in Bases. The sources add a
    /// base-1000 dummy to the frame only when it cast CHole / CSword, carries BHole, hosts WSword, or is known (IsKnownDummy).</summary>
    internal const int HoleBase = 1000;

    /// <summary>Tank classes (ProfessionSystemTable Talent 3): 9 Heavy Guardian, 12 Shield Knight. 0 / anything else = not a tank.</summary>
    internal static bool IsTankClass(int profession) => profession is 9 or 12;

    internal static bool IsCore(int baseId) => baseId == Core || baseId == CoreB || baseId == CoreC;

    // ── 1 Dark Corrosion / Dark Annihilation ────────────────────────────────────────────────────────────────────────
    private const int   CorMax = 10;                        // 10 stacks = instant death (BuffTable 829721)
    private const int   CorDanger = 6;                      // a black hole gives +4 → 6 is one hit from death
    private const int   CorLightCard = 3;                   // GET INTO A LIGHT card from this many stacks (Darkfall)
    private const long  CorMs = 15_000;                     // every gain restarts the full 15 s; expiry drops ALL stacks
    private const long  CorCardMs = 3_000;                  // "next hit can kill" card after a gain
    private const long  LightGraceMs = 1_200;               // 829715 is refreshed every ~0.9 s for 1 s → outside only after this
    private const float AnniR = 5f;                         // Dark Annihilation spread radius, never seen // EST
    private const long  AnniMs = 5_000;                     // BuffTable 829722 DestroyParam

    // ── 2 Moon fans + rings ─────────────────────────────────────────────────────────────────────────────────────────
    private const float FanR = 35f, FanHalf = 45f;          // warn Ø 70, sector 0.25; hits ≤ 35.2 m from the moon
    private const float FanCardR = 35.5f;                   // FAN ON YOU a little past the drawn edge (hits up to 35.2 m)
    private const float FanStepDeg = 86f;                   // clockwise per volley (77–87 measured)
    private const long  FanFirstMs = 4_600;                 // first aim warning → first hit
    private const long  FanHitMs = 2_200;                   // lock warning → hit (2.1–2.34 s)
    private const long  FanHoldMs = 2_400;                  // a locked fan stays drawn until the last victim's hit is in
    private const long  FanPeriodMs = 6_500;
    private const long  FanNoAimMs = 5_000;                 // the next aim comes 4.0 s after a lock; none by now = volleys over
    private const int   FanVolleys = 6;
    private const float RingIn = 45f;                       // a ring hits beyond this (≥ 45.2 m)
    private const long  RingHitMs = 2_000, RingHoldMs = 2_150;
    private const float PatchNear = 36f, PatchFar = 44f;    // from both moons: 1004 player samples there, no hit
    private const float MoonMovedM = 3f;                    // moved this far from its spawn spot = orbiting
    private const float MoonR = 3f;                         // drawn size (prototype)
    private const long  SafeHp = 200_000;                   // above this the light fan (104–176k) is worth taking (user)
    private const float LightNearM = 15f;                   // LIGHT FAN card within this of the fan // EST

    // ── 3 Black Holes ───────────────────────────────────────────────────────────────────────────────────────────────
    private const float HoleR = 13f;                        // hits ≤ 13.8 m at the arming (position lag included)
    private const long  HoleArmMs = 3_100;                  // spawn → armed (829713)
    private const float HoleNearM = 3f;                     // DON'T SOAK from this far outside the edge
    private const int   HoleStacks = 4;                     // Dark Corrosion per hit
    private const float HoleHitR = 17f;                     // victim → its hole: 14–16 m measured (they run, positions lag)
    private const long  HoleEarlyMs = 250;                  // earliest hit = spawn + 3.0 s (20 holes)
    private const long  HoleSameHitMs = 800;                // victims of one shot arrive within this
    private const long  HoleRevertMs = 4_500;               // a fired hole is gone 3.0–3.3 s later; still there = wrong match
    private const long  HoleForgetMs = 1_000;               // dummy missing this long = despawned
    private const float DownMoveM = 3f;                     // a 10-stack body that moved this far = that player is up again // EST

    // ── 4 Twin Swords ───────────────────────────────────────────────────────────────────────────────────────────────
    private const float SwordR = 60f, SwordHalf = 60f;      // warn Ø 120, 120°
    private const long  SwordHitMs = 10_500;                // cast → hit (10.33–10.54 s, 3 casts)
    private const long  SwordHoldMs = 200;                  // stays drawn this long after the hit
    private const long  SwordFreezeMs = 9_800;              // cast → the yaw stops following
    private const long  SwordSolidMs = 4_000;               // last seconds: solid fan, SWORD FAN card (user)
    private const float SwordTurnedDeg = 2f;                // off its spawn direction (the middle) by this = following someone
    private const float AimTolDeg = 15f;                    // yaw vs the nearest player's bearing
    private const long  AimKeepMs = 500;                    // a sword turns slower than its target runs: still aimed at this long after it last pointed at them
    private const float CoreAreaR = 5f;                     // the raid stands on the core
    private const float BaitR = 34.3f, BaitCircleR = 2.2f;  // bait spot, from the arena centre (prototype)
    private const float RunMarginM = 1f, RunWallM = 0.5f;   // way out: past the fan's edge · inside the wall
    private const float RunSpeed = 6f, RunSpareM = 3f;      // way out past the moons too: metres per second on foot · picked only this much inside the reach (0.5 s to react) // EST
    private const float RunKeepM = 0.5f;                    // a chosen spot is kept until this near a fan / ring (swords and a locked moon still turn a little)

    // ── 5 Moon Crash ────────────────────────────────────────────────────────────────────────────────────────────────
    private const long  CrashSpawnMs = 42_800, CrashCastMs = 6_900;   // moon spawn / boss cast → hit (2 pulls, ± 0.1 s)
    private const long  CrashSoonMs = 12_000;               // the safe side is announced (prototype)
    private const long  CrashRunMs = 5_800;                 // the last fan / ring lands here: run (measured)
    private const long  CrashHoldMs = 300;
    private const long  CrashLateMs = 4_000;                // the moons run from hit − 5.2 s; standing still now = wrong time
    private const float CrashDeg = 74f, CrashR = 34.7f;     // light moon start → blast centre
    private const float CrashBlastR = 52f;                  // died ≤ 50.1 m, survived ≥ 56.8 m
    private const float CrashMarkR = 2.6f;                  // drawn size (prototype)

    // ── 6 Darkfall ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const int   DarkLights = 4;
    private const float DarkSpot = 10f, DarkR = 5f;         // spawn at (±10, ±10); moves with a player ≤ 4.9 m, not at 5.2 m
    private const long  DarkSpawnMs = 2_300;                // cast → lights (2.2–2.4 s)
    private const long  DarkSpawnLateMs = 2_000;            // no lights this long after that = not coming
    private const long  DarkMs = 33_000;                    // cast → end, SkillTable 3 + 30 s
    private const float DarkStepM = 0.3f;                   // moved: 4 m/s = 0.8 m per live scan, 0 while it stands
    private const long  DarkStillMs = 1_000;                // no step this long = standing still (user)
    private const long  DarkScanMs = 300;                   // the live scan comes every ~200 ms; a longer gap proves nothing
    private const long  DarkArrowMs = 500;                  // the arrow goes this long after the last step (2 live scans)
    private const float DarkHomeM = 0.5f;                   // this near the core AND standing = home; lights also walk across it
    private const float DarkPreferM = 4f;                   // the line prefers a standing light up to this much farther (user)
    private const float DarkKeepM = 1f;                     // … and keeps its light until another is nearer by this

    /// <summary>Developer log sink ([MechPolar] lines) — null when the diagnostics gate is off.</summary>
    public Action<string>? Log;
    /// <summary>The core (alive) or the caster is here — the rules ran this tick.</summary>
    public bool Active { get; private set; }

    private MsFrame _f = null!;
    private long _now, _self;
    private bool _selfAlive, _selfPos;                      // self is in the frame and alive · … and its position is known
    private float _sx, _sz;
    private readonly Dictionary<long, int> _entIx = new();
    private readonly Dictionary<(long, int), int> _buffIx = new();

    /// <summary>Drop every rule state (scene change, boss gone / dead, replay seek): the next tick starts from the frame.</summary>
    public void Reset()
    {
        ResetCorrosion();
        ResetHoles();
        ResetMoons();
        ResetSwords();
        ResetCrash();
        ResetDarkfall();
        ClearOut();
        Active = false;
    }

    public void Tick(MsFrame f)
    {
        _f = f; _now = f.Now; _self = f.Self;
        BeginOut();
        if (!BossHere())                                    // wipe / kill / other phase: nothing shown, clean next pull
        {
            if (Active) { Log?.Invoke("boss gone: Polar Night state cleared"); Reset(); }
            return;
        }
        if (!Active) { Active = true; Log?.Invoke("boss here"); }
        Index();
        LightRules();                                       // first: Darkfall's dark floor lies under everything
        CorrosionRules();
        AnnihilationRules();
        HoleRules();
        DarkfallRules();
        ReadWarns();
        SwordRules();                                       // before the moons: a sword target gets no FAN / RING ON YOU
        MoonRules();
        SwordMarks();                                       // over the moons' fans and rings
        CorrosionKillCard();                                // after the moons: their LIGHT FAN card replaces it
        EndOut();
    }

    // A core at HP 0 (Dead) = killed, whatever else is still standing (the caster and the debuffs outlive it for a moment);
    // no core in the frame = the caster alone decides.
    private bool BossHere()
    {
        bool dead = false, caster = false;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var e = _f.Ents[i];
            if (e.IsPlayer) continue;
            if (IsCore(e.Base)) { if (!e.Dead) return true; dead = true; }
            else if (e.Base == Caster) caster = true;
        }
        return caster && !dead;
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
        }
        _selfAlive = _self != 0 && TryEnt(_self, out var me) && !me.Dead;
        _selfPos = false;
        if (_selfAlive && TryEnt(_self, out me) && me.HasPos) { _selfPos = true; _sx = me.X; _sz = me.Z; }
    }

    private bool TryEnt(long uuid, out MsEnt e)
    {
        if (_entIx.TryGetValue(uuid, out int i)) { e = _f.Ents[i]; return true; }
        e = default; return false;
    }

    private bool HasBase(int baseId)
    {
        for (int i = 0; i < _f.Ents.Count; i++) if (_f.Ents[i].Base == baseId && !_f.Ents[i].IsPlayer) return true;
        return false;
    }

    private bool BuffOn(long target, int id, out MsBuff b)
    {
        if (_buffIx.TryGetValue((target, id), out int i)) { b = _f.Buffs[i]; return true; }
        b = default; return false;
    }

    private bool HasBuff(long target, int id) => _buffIx.ContainsKey((target, id));

    private bool IsSelf(long uuid) => uuid != 0 && _self != 0 && (uuid >> 16) == (_self >> 16);   // isClient bit
}
