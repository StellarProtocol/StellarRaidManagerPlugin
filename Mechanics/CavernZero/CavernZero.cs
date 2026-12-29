using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Cavern Zero (5-player dungeon, scenes 1931 / 1932), boss Lampsis 33951. Approved spec _scratch/s4dungeons/cavernzero/SPEC.md +
// prototype _scratch/prototypes/cavern-zero.html (2026-12-30); facts ANALYSIS.md in the same folder (one recording, one kill:
// mechrec_1932_20261229_231201). Same shape as Polar Night / Barren Courtyard: the rules read only an MsFrame
// (Mechanics/Midnight/MsFrame.cs) and write rows / cards / map shapes, so the same code runs live
// (MechanicCalloutTracker.Cavern.cs), in the Mechanic Replay and in the offline harness.
// The raid Twilight's Edge has the same boss with the same kit and SHARES ids (warn 339511901, buffs 829405 / 829406 / 829435):
// the two never meet, because each has its own scene kind with its own id lists, and these rules need boss 33951.
// THIS file = every manual size / timing constant (MEASURED unless tagged `// EST`, never auto-learned), the ids, the tick.
//   .Lockdown.cs    1 Lockdown: safe inside one circle after the other
//   .Phantom.cs     2 Phantom Ring: blast circle, phantoms and the lines between them, embers
//   .Refraction.cs  3 Light Refraction: numbers 1 to 5
//   .Lock.cs        4 Light Lock, lightshapers, Light Scar
//   .Hits.cs        5 Big Scissors, Scissor Chop · 6 front cone (map only)
//   .Out.cs         outputs (rows / the ONE card / shapes), cached texts
internal sealed partial class CavernZero
{
    // ── Ids ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const int Scene = 1931, SceneB = 1932;
    internal const int Boss = 33951, Phantom = 33952, Shaper = 33954, LdHost = 2002400;
    internal const int Ember = 3600;                        // a scene object (type 3): the sources add it from its buff BEmber
    internal const int BEmber = 829406, BLock = 829430, BScar = 829432;
    internal const int BFirst = 829410;                     // number 1; STAYS on its player after the mechanic
    private static readonly int[] OrderBuffs = { BFirst, 829413, 829414, 829415, 829416 };   // numbers 1–5
    internal const int CRefract = 3395110, CRefractEnd = 3395112;
    internal const long WLockdown = 339515101, WRing = 339510801, WScissors = 339510301, WChop = 339511901, WCone = 339510401;

    /// <summary>Config ids the sources must deliver (besides every player and the embers).</summary>
    internal static readonly int[] Bases = { Boss, Phantom, Shaper, LdHost };
    internal static readonly int[] BuffIds = { BEmber, BLock, BScar, BFirst, 829413, 829414, 829415, 829416 };
    internal static readonly int[] CastSkills = { CRefract, CRefractEnd };
    internal static readonly long[] WarnShows = { WLockdown, WRing, WScissors, WChop, WCone };

    // ── Room ────────────────────────────────────────────────────────────────────────────────────────────────────────
    internal const float ViewR = 20f;                       // the map: this far around (0, 0), everything happens here (user)
    internal const float RoomR = 40f, FloorY = 323.8f;      // players seen out to r 35.6; the rest of the dungeon is at y 293
    private const float MarkR = 18.6f;                      // a number / "!" of someone farther out sits on the map edge

    // ── 1 Lockdown ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const float LdR = 6f;                           // safe inside (all 5 players × 3 hits fit)
    private const long  LdMs = 6_000;                       // warn → hit
    private const long  LdCardMs = 3_000;                   // card in the last seconds only (user)
    private const long  LdSetMs = 6_000;                    // a warn this long after the last one = a new Lockdown (they come 2.3 s apart)
    private const long  LdSeenMs = 3_000;                   // boss seen this long before the first warn = we did not join in the middle
    private const int   LdTotal = 3;                        // seen once; a 4th circle raises the total
    private const float LdInM = 0.5f;                       // the green line ends this far inside the edge

    // ── 2 Phantom Ring ──────────────────────────────────────────────────────────────────────────────────────────────
    private const float RingR = 15f;                        // warn Ø 30
    private const long  RingMs = 11_900;
    private const float LinkMaxDeg = 67f;                   // 8 phantoms 45° apart: more than this = one between them is gone

    // ── 3 Light Refraction ──────────────────────────────────────────────────────────────────────────────────────────
    private const long  RfMs = 30_000;                      // cast bar
    private const long  RfOldMs = 3_000;                    // an order buff this much older than the start is a leftover
    private const long  RfGoneMs = 600;                     // numbers 2–5 missing this long = over (not one bad scan)

    // ── 4 Light Lock ────────────────────────────────────────────────────────────────────────────────────────────────
    private const int   ScarMax = 2;                        // the 2nd stack kills

    // ── 5 / 6 Attacks in front of the boss ──────────────────────────────────────────────────────────────────────────
    private const long  ConeMs = 1_980, ChopMs = 2_570;
    private const long  ScissorsWarnMs = 1_980;             // the red floor; nobody is hit yet
    private const long  ScissorsSweepMs = 3_100;            // warn → the two blades have met at the rear gap (hits at + 2.5 to 2.7 s, video 3.0 s)
    private const float ScissorsR = 11.25f, ScissorsHalf = 135f;
    private const float ConeR = 14.5f, ConeHalf = 45f;
    private const float ChopW = 3.2f, ChopL = 24f;          // warn scale here; the raid's Scissor Chop (same id) is 5.76 × 43.2

    private const long  BossGoneMs = 1_000;                 // boss missing this long = gone (one missed scan is not)

    /// <summary>Developer log sink ([MechCavern] lines) — null when the diagnostics gate is off.</summary>
    public Action<string>? Log;
    /// <summary>The boss is here and alive — the rules ran this tick.</summary>
    public bool Active { get; private set; }

    private MsFrame _f = null!;
    private long _now, _self;
    private bool _me;                                       // self is alive and its position is known
    private float _sx, _sz, _bx, _bz;                       // self · boss
    private long _bossAt, _bossSince;                       // last seen · first seen of this fight
    private long _clearAt;                                  // events up to here belong to a finished fight
    private long _warnSeq;                                  // newest warn read (a replay frame repeats the last 15 s)
    private readonly Dictionary<long, int> _entIx = new();

    /// <summary>Forget everything (scene change, replay seek): the next tick starts from the frame alone.</summary>
    public void Reset()
    {
        ClearFight();
        ClearOut();
        _clearAt = 0; _warnSeq = -1;
    }

    // Boss gone / dead / wipe: nothing of this fight may come back, also not from events still in the frame.
    private void EndFight(string why)
    {
        if (Active) Log?.Invoke(why + ": Cavern Zero state cleared");
        ClearFight();
        _clearAt = _now;
    }

    private void ClearFight()
    {
        Active = false; _bossAt = _bossSince = 0;
        ResetLockdown(); ResetPhantom(); ResetRefraction(); ResetLock(); ResetHits(); ResetCards();
    }

    public void Tick(MsFrame f)
    {
        _f = f; _now = f.Now; _self = f.Self;
        BeginOut();
        switch (Fight())
        {
            case 0: if (Active) EndFight("boss gone"); else _clearAt = _now; return;
            case 1: EndFight("boss dead"); return;
            case 2: EndFight("wipe"); return;
        }
        if (!Active) { Active = true; _bossSince = _now; Log?.Invoke("boss here"); }
        ReadWarns();
        LockdownRules();                                    // first: its red wash lies under everything
        HitRules();
        PhantomRules();
        RefractionRules();
        LockRules();
        LockdownMarks();
        EndOut();
    }

    // 0 no boss · 1 boss dead · 2 every player dead · 3 fighting. Indexes the frame on the way (no allocation once warm).
    private int Fight()
    {
        _entIx.Clear();
        _me = false;
        bool here = false, dead = false, player = false, alive = false;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var e = _f.Ents[i];
            _entIx[e.Uuid] = i;
            if (e.IsPlayer)
            {
                player = true;
                if (e.Dead) continue;
                alive = true;
                if (IsSelf(e.Uuid) && e.HasPos) { _me = true; _sx = e.X; _sz = e.Z; }
            }
            else if (e.Base == Boss)
            {
                if (e.Dead) { dead = true; continue; }
                here = true; _bossAt = _now;
                if (e.HasPos) { _bx = e.X; _bz = e.Z; }
            }
        }
        if (dead && !here) return 1;
        if (!here && (!Active || _now - _bossAt >= BossGoneMs)) return 0;
        return player && !alive ? 2 : 3;
    }

    private void ReadWarns()
    {
        long newest = _warnSeq;
        for (int i = 0; i < _f.Warns.Count; i++)
        {
            var w = _f.Warns[i];
            if (w.Seq <= _warnSeq) continue;
            if (w.Seq > newest) newest = w.Seq;
            if (_clearAt != 0 && w.Tick <= _clearAt) continue;
            switch (w.Show)
            {
                case WLockdown: AddCircle(w); break;
                case WRing:     StartRing(w); break;
                case WScissors: StartHit(0, w, ScissorsSweepMs); break;
                case WChop:     StartHit(1, w, ChopMs); break;
                case WCone:     StartHit(2, w, ConeMs); break;
            }
        }
        _warnSeq = newest;
    }

    private bool TryEnt(long uuid, out MsEnt e)
    {
        if (_entIx.TryGetValue(uuid, out int i)) { e = _f.Ents[i]; return true; }
        e = default; return false;
    }

    private bool IsSelf(long uuid) => uuid != 0 && _self != 0 && (uuid >> 16) == (_self >> 16);   // isClient bit

    private static float Dist(float ax, float az, float bx, float bz) => MathF.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));

    private static float Wrap(float d)                      // degrees into (−180, 180]
    {
        d %= 360f;
        return d > 180f ? d - 360f : d <= -180f ? d + 360f : d;
    }
}
