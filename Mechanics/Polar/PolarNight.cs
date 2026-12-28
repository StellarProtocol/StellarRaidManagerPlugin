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
//   .Holes.cs         3 Black Holes (row, cards, fired / inside rules), .Holes.Map.cs their map circles
//   .Out.cs           outputs (rows / cards / shapes), cached texts
internal sealed partial class PolarNight
{
    // ── Ids ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const int Core = 103601, CoreB = 103610, CoreC = 103620, Caster = 103600, LightMoon = 103602;
    internal const int BCorrosion = 829721, BAnnihilation = 829722, BDarkfall = 829719, BInLight = 829715, BHole = 829713;
    internal const int CHole = 10360096;                    // a hole dummy's own cast = its spawn

    /// <summary>Config ids the sources must deliver (besides every player).</summary>
    internal static readonly int[] Bases = { Core, CoreB, CoreC, Caster, LightMoon };
    internal static readonly int[] BuffIds = { BCorrosion, BAnnihilation, BDarkfall, BInLight, BHole };
    internal static readonly int[] CastSkills = { CHole };
    /// <summary>Config id of a hole dummy: shared by many player skill objects, so NOT in Bases. The sources add a base-1000
    /// dummy to the frame only when it cast CHole, carries BHole, or is a known hole (IsHole).</summary>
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
        CorrosionRules();
        AnnihilationRules();
        HoleRules();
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
