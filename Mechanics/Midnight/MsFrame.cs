using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Twilight's Edge Phase II "Lampsis: Midnight Sun" (spec _scratch/s4dungeons/raid13031/SPEC_midnight_sun.md) — the RULE
// INPUTS, abstracted so the same rules run on the live game AND on a Mechanic Replay recording (spec §7):
//   IMsSource.Fill(frame)  — a Live source (MechanicCalloutTracker.Midnight.cs: the tracker's scan, warn feed, cast
//                            sampling, local player) and a Replay source (MsReplaySource.cs: a loaded recording at time t,
//                            "self" = the View-as player) fill ONE reused MsFrame per tick;
//   MidnightSun.Tick(frame) — the rules (MidnightSun*.cs) read only the frame, and produce rows / cards / map shapes.
// Everything here is plain managed data: no Unity, no IL2CPP — the offline harness (tests/MidnightHarness) compiles these
// files alone and plays a recording through them.
// Clock: every tick / start / end is in the SOURCE's millisecond clock (live: Environment.TickCount64; replay: the
// recording's t). Rules never read a clock of their own.

/// <summary>One entity present now: a player, or a non-player whose config id the rules use (MidnightSun.Bases).</summary>
internal struct MsEnt
{
    public long  Uuid;
    public int   Base;                 // monster / dummy config id; 0 = player
    public bool  IsPlayer, HasPos, Dead;
    public float X, Z, Yaw;            // yaw degrees, 0 = +Z, clockwise from above; NaN = unknown
    public bool  Tank;                 // player with a tank class; false = not a tank OR unknown (Polar Night black holes)
    public long  Own;                  // summoner uuid of a Polar Night hole dummy, 0 = none / not read
}

/// <summary>One buff (an id in MidnightSun.BuffIds) on a present entity. Start = the buff's own start in the source clock
/// (server create time converted), 0 = unknown (the rules then fall back to the tick they first saw it).</summary>
internal struct MsBuff
{
    public long Target, Fire, Start, Dur;   // Dur ms; ≤ 0 = no duration (permanent / until removed)
    public int  Id, Layer;
}

/// <summary>A ground-warning START (McWarnPatch / recorder "warn"). Seq grows with every warn the source has seen — the
/// rules keep the ones newer than the last Seq they read. Pose = the host's (or caster's) position + yaw at the warn.</summary>
internal struct MsWarn
{
    public long  Seq, Show, Host, Tick;
    public bool  HasPos;
    public float X, Z, Yaw;
    public int   Cat;                  // the warning's category id (Polar Night: fan 0 = aiming, 1 = locked; ring 0, collision 1)
}

/// <summary>A monster / dummy skill cast with the caster's pose at the cast (Seq: as MsWarn).</summary>
internal struct MsCast
{
    public long  Seq, Caster, Tick;
    public int   Base, Skill;
    public bool  HasPos;
    public float X, Z, Yaw;
}

/// <summary>A black hole hit (10360096) on a player (Seq: as MsWarn).</summary>
internal struct MsHit { public long Seq, Target, Tick; }

/// <summary>One tick's inputs. Reused: sources Clear() and refill it, the rules only read it.</summary>
internal sealed class MsFrame
{
    public long Now;                   // source clock (ms)
    public long Self;                  // the "on you" player's uuid (live: the local player; replay: View as), 0 = none
    public long SelfHp = -1;           // that player's HP, -1 = unknown (filled for Polar Night only)
    public bool Replay;                // replay frame (logs say so)
    public readonly List<MsEnt>  Ents  = new();
    public readonly List<MsBuff> Buffs = new();
    public readonly List<MsWarn> Warns = new();   // recent warns (≤ MidnightSun.WarnKeepMs old), any order of Seq ≥ 0
    public readonly List<MsCast> Casts = new();   // recent casts, same rule
    public readonly List<MsHit>  Hits  = new();   // recent black hole hits (Polar Night), same rule
    public Func<long, string>? Name;              // player display name (cached by the source)

    public void Clear() { SelfHp = -1; Ents.Clear(); Buffs.Clear(); Warns.Clear(); Casts.Clear(); Hits.Clear(); }
}

/// <summary>Fills a frame. Live and replay implementations.</summary>
internal interface IMsSource
{
    /// <summary>False = nothing to run this tick (not in the arena / no data).</summary>
    bool Fill(MsFrame f);
}

// ── Outputs ─────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>A target-less callout row: label + second line (rich text, already localized) + optional countdown in the
/// source clock. Pooled per key by the rules — the strings only change when what they say changes.</summary>
internal sealed class MsRow
{
    public string Key = "", Label = "", Detail = "";
    public int    Color, Order;
    public long   Start, End;          // End ≤ Start = untimed
    // Barren Courtyard extras (copied onto McRow — see McRow.Bar): value fill / its colour slot, timer-column text, ring slot.
    public float  Bar = -1f;
    public int    BarColor = -1, Outline = -1;
    public string Right = "";
    public int    Seg = -1;            // filled cells of a 10-cell stack line (McRow.Seg), −1 = a normal row
}

/// <summary>An on-me card (existing Twilight card look: caption / big headline / third line + timer column).</summary>
internal sealed class MsCard
{
    public string Key = "", Caption = "", Headline = "", Line = "";
    public int    Color, Prio;         // palette slot; lower Prio = shown first
    public bool   Danger;              // red ring at every time
    public bool   Quiet;               // this mechanic had its chime already (Cavern Zero: one per mechanic)
    public bool   Calm;                // (not Danger) card colour at every time: no red ring / timer in the last 3 s
    public long   Start, End;          // End ≤ Start = no timer
    public bool   Now;                 // timer shows NOW (McRow.IsHitNow) instead of a frozen "0.0s" — Barren Void Mark past
                                       // the DBM end, while the round runs on to the cast (BarrenCourtyard.VoidMark.Out.cs)
}

internal enum MsShapeKind : byte
{
    Circle,     // X,Z centre, R radius (world m)
    Box,        // X,Z = start of the box, Yaw = direction, W = width, L = length (forward from the start)
    Fan,        // X,Z apex, R radius, Yaw centre, Half = half angle (deg)
    Diamond,    // X,Z marker (fixed px size), Label = letter inside
    Sun,        // X,Z orb marker (fixed px size), Label = number inside
    Cross,      // X,Z grey × (fixed px size)
    PxRing,     // X,Z ring around a player dot (fixed px size)
    Arrow,      // clockwise arc arrow around the arena centre: R radius, Yaw = start bearing, Half = sweep (deg)
    Text,       // X,Z label (Label), Scale = font scale
    Ring,       // X,Z centre, R outer radius, RIn inner radius (the safe hole): filled band + both outlines (Barren Courtyard waves);
                // Clip = cut to the Barren arena circle (near/far hit areas — the far one is "everything but the hole")
    Line,       // X,Z → X2,Z2 (world), W = stroke px (0 → 2), Dashed (Barren Courtyard partner / same-colour lines);
                // Fill ≥ 0.8 = strong (0.85 alpha), Ghost = dim (0.3), else the plain 0.5 line
    Poly,       // Pts = world x,z pairs, filled + outlined (Polar Night green safe patch)
    Sword,      // X,Z sword marker, tip down (fixed px size, screen-upright)
    Arc,        // X,Z centre, R radius, Yaw = start bearing, Half = sweep (deg, − = counter-clockwise), W px: dashed path (Moon Crash)
    Dart,       // X,Z → X2,Z2 straight arrow (Darkfall lights)
    Dot,        // X,Z yellow disc with a dark rim, R = px radius: drawn as the raid's phantom marker (Sector Style 7), Cavern Zero only
}

/// <summary>One minimap mark (world coordinates; the tracker turns it into a MinimapRegion).</summary>
internal struct MsShape
{
    public MsShapeKind Kind;
    public float X, Z, R, W, L, Yaw, Half, Scale;   // Circle: W = outline px (0 → 2, −1 = fill only); Fan / Poly: outline px (0 → 2)
    public float RIn, X2, Z2;          // Ring inner radius · Line end (Barren Courtyard)
    public float Fill;                 // fill alpha (0 = none)
    public int   Color;                // palette slot (MechanicCalloutData.SlotColor)
    public bool  Dashed, Clip, Faint;  // dashed outline · clip to the arena circle · 0.7 alpha outline (prototype)
    public bool  Ghost;                // 0.35 alpha outline: a hidden reminder (yellow circles under 829643)
    public string? Label;
    public float[]? Pts;               // Poly: world x,z pairs, never changed once handed out
}
