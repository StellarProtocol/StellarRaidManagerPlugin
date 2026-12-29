using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Replay (Developer Mode) — one loaded Mechanic Recorder file, as compact time-sorted arrays. Built OFF the main
// thread by MechReplayLoader (pure managed data, no IL2CPP), handed to the game thread with IFramework.Post, then only
// READ there: every query below is a binary search + a lerp, nothing allocates while it plays.
// Times are the recorder's "t" (ms since the recording started).

/// <summary>One recorded player / monster / dummy: spawn + despawn and its 200 ms position samples (x, y, z, yaw).</summary>
internal sealed partial class ReplayEnt
{
    public long   Uuid;
    public int    Base;                  // monster / dummy config id (ZEntity.BaseId); 0 = player
    public bool   IsPlayer;
    /// <summary>EEntityType from the uuid ((uuid &gt;&gt; 6) &amp; 31): 1 = monster (11 = dummy, 10 = player).</summary>
    public bool   IsMonster => ((Uuid >> 6) & 31) == 1;
    /// <summary>ent_spawn "own": the top summoner uuid read once at spawn (0 = none / not synced yet) — Dummies.cs drops
    /// dummies whose owner is a player.</summary>
    public long   Own;
    public string Name = "";
    public int    SpawnT, DespawnT = int.MaxValue;
    // Samples (only while the entity was within the recorder's 80 m of the local player). Yaw = degrees, 0 = +Z, growing
    // clockwise from above (the recorder's TryGoYaw convention); NaN = not known.
    public int[]   T = Array.Empty<int>();
    public float[] X = Array.Empty<float>(), Y = Array.Empty<float>(), Z = Array.Empty<float>(), Yaw = Array.Empty<float>();
    // Phantom Ring (MechanicCalloutTracker.PrepareReplay): wave id + spawn angle, and "gone far out = killed" (BREACH).
    public int   Wave;
    public float Angle;
    public bool  Killed;
    // This entity's own kept buffs (MechReplayLoader.BuffIds), sorted by Start. The rune-wheel RINGS carry their state
    // here: arrangement 829502 / 03 / 04 (one per ring), lit runes 829513-15 / 829521-23 — see BuffAt and the future
    // rune-effect hook in Plugin.MechanicReplay.World.cs (RpRingState).
    public ReplayBuff[] Buffs = Array.Empty<ReplayBuff>();
    // Monsters only: each recorded skill cast (time, skill id), sorted by time (the boss / adds' skill clip, Actors.Anim.cs).
    public int[] CastT = Array.Empty<int>(), CastSkill = Array.Empty<int>();

    /// <summary>The first of this entity's buffs with an id in [idLo, idHi] live at t (false = none).</summary>
    public bool BuffAt(int idLo, int idHi, int t, out ReplayBuff buff)
    {
        foreach (var b in Buffs)
        {
            if (b.Start > t) break;
            if (b.Id >= idLo && b.Id <= idHi && t < b.End) { buff = b; return true; }
        }
        buff = default;
        return false;
    }

    // A sample older / newer than this around t = the entity was out of range there (no position).
    private const int MaxGapMs = 1500;

    /// <summary>Position + yaw at t (lerp between the two samples around it). False before the first sample, after the
    /// last one (beyond the gap), or inside a hole in the samples.</summary>
    public bool TrySample(int t, out float x, out float y, out float z, out float yaw)
    {
        x = y = z = 0f; yaw = float.NaN;
        if (Static) return StaticAt(out x, out y, out z, out yaw);      // one spawn sample (MechReplayData.Vitals.cs)
        int n = T.Length;
        if (n == 0 || t < T[0] - MaxGapMs) return false;
        int i = Floor(t);
        if (i < 0) { x = X[0]; y = Y[0]; z = Z[0]; yaw = Yaw[0]; return true; }   // just before the first sample
        if (i == n - 1 || T[i + 1] - T[i] > MaxGapMs)
        {
            if (t - T[i] > MaxGapMs) return false;
            x = X[i]; y = Y[i]; z = Z[i]; yaw = Yaw[i];
            return true;
        }
        float f = (t - T[i]) / (float)Math.Max(1, T[i + 1] - T[i]);
        x = X[i] + (X[i + 1] - X[i]) * f;
        y = Y[i] + (Y[i + 1] - Y[i]) * f;
        z = Z[i] + (Z[i + 1] - Z[i]) * f;
        yaw = LerpYaw(Yaw[i], Yaw[i + 1], f);
        return true;
    }

    // Consecutive samples further apart than this = a teleport / respawn / cutscene move: snap, never curve through it.
    private const float TeleportM = 8f;

    /// <summary>Like <see cref="TrySample"/> but on a CURVE through the samples (only the summoned replay players use it;
    /// the minimap, rings and rule logic keep the raw linear one). Position = a time-parameterised monotone cubic Hermite
    /// (PCHIP, Fritsch–Butland tangents) per axis: it passes through every sample, has no corners at the ~4.5 Hz sample
    /// points, and never overshoots a sample on any axis (a tangent is 0 where an axis turns back or stands still). Same
    /// MaxGapMs semantics as TrySample; a segment longer than TeleportM is held at its start and snaps at its end, and is
    /// never used as a neighbour for the tangents. Yaw = the shortest-arc lerp (the player pass smooths it further).
    /// Allocation-free: binary search + a few multiplies.</summary>
    public bool TrySampleSmooth(double t, out float x, out float y, out float z, out float yaw)
    {
        x = y = z = 0f; yaw = float.NaN;
        if (Static) return StaticAt(out x, out y, out z, out yaw);
        int n = T.Length;
        if (n == 0 || t < T[0] - MaxGapMs) return false;
        int i = Floor((int)Math.Floor(t));
        if (i < 0) { x = X[0]; y = Y[0]; z = Z[0]; yaw = Yaw[0]; return true; }
        if (i == n - 1 || T[i + 1] - T[i] > MaxGapMs)
        {
            if (t - T[i] > MaxGapMs) return false;
            x = X[i]; y = Y[i]; z = Z[i]; yaw = Yaw[i];
            return true;
        }
        if (Jump(i)) { x = X[i]; y = Y[i]; z = Z[i]; yaw = Yaw[i]; return true; }   // teleport: hold, snap at T[i+1]
        float h = Math.Max(1, T[i + 1] - T[i]);
        float u = Math.Clamp((float)((t - T[i]) / h), 0f, 1f);
        bool prev = i > 0 && Linked(i - 1), next = i + 2 < n && Linked(i + 1);
        x = Hermite(X, i, u, h, prev, next);
        y = Hermite(Y, i, u, h, prev, next);
        z = Hermite(Z, i, u, h, prev, next);
        yaw = LerpYaw(Yaw[i], Yaw[i + 1], u);
        return true;
    }

    // Segment k → k+1 is a normal stretch: no out-of-range hole and no teleport.
    private bool Linked(int k) => T[k + 1] - T[k] <= MaxGapMs && !Jump(k);

    private bool Jump(int k)
    {
        float dx = X[k + 1] - X[k], dy = Y[k + 1] - Y[k], dz = Z[k + 1] - Z[k];
        return dx * dx + dy * dy + dz * dz > TeleportM * TeleportM;
    }

    // Cubic Hermite on segment i (h = its length in ms). Missing neighbour → the segment's own slope as that end's tangent.
    private float Hermite(float[] v, int i, float u, float h, bool prev, bool next)
    {
        float d = (v[i + 1] - v[i]) / h;
        float m0 = prev ? Tangent((v[i] - v[i - 1]) / Math.Max(1, T[i] - T[i - 1]), Math.Max(1, T[i] - T[i - 1]), d, h) : d;
        float m1 = next ? Tangent(d, h, (v[i + 2] - v[i + 1]) / Math.Max(1, T[i + 2] - T[i + 1]), Math.Max(1, T[i + 2] - T[i + 1])) : d;
        float u2 = u * u, u3 = u2 * u;
        return (2f * u3 - 3f * u2 + 1f) * v[i] + (u3 - 2f * u2 + u) * h * m0
             + (-2f * u3 + 3f * u2) * v[i + 1] + (u3 - u2) * h * m1;
    }

    // Fritsch–Butland (PCHIP) tangent between slopes dA (segment length hA) and dB (hB): a weighted harmonic mean, 0 at a
    // local extremum or a flat side — the property that keeps the curve from overshooting the samples.
    private static float Tangent(float dA, float hA, float dB, float hB)
    {
        if (dA * dB <= 0f) return 0f;
        return 3f * (hA + hB) / ((2f * hB + hA) / dA + (hB + 2f * hA) / dB);
    }

    /// <summary>Last recorded sample at or before t (the phantom BREACH spot). False when there is none.</summary>
    public bool TryLast(int t, out float x, out float z)
    {
        int i = Floor(t);
        if (i < 0) { x = z = 0f; return false; }
        x = X[i]; z = Z[i];
        return true;
    }

    /// <summary>True when t lies on REAL samples: between the first and the last one, and not inside a hole (two samples
    /// more than MaxGapMs apart). TrySample also answers just outside / across those by holding a sample — right for
    /// drawing, wrong for "how far will it move next" (a held sample reads as standing still).</summary>
    public bool Covers(int t)
    {
        int n = T.Length;
        if (Static || n == 0 || t < T[0] || t > T[n - 1]) return false;   // a static entity never "moves"
        int i = Floor(t);
        return i == n - 1 || T[i + 1] - T[i] <= MaxGapMs;
    }

    // Index of the last sample with T ≤ t, −1 when t is before the first.
    private int Floor(int t)
    {
        int lo = 0, hi = T.Length - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (T[mid] <= t) { ans = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return ans;
    }

    // Shortest-arc lerp in degrees; a NaN end takes the other one.
    internal static float LerpYaw(float a, float b, float f)
    {
        if (float.IsNaN(a)) return b;
        if (float.IsNaN(b)) return a;
        float d = (b - a) % 360f;
        if (d > 180f) d -= 360f; else if (d < -180f) d += 360f;
        return a + d * f;
    }

    // Degrees into (−180, 180] (a repeatedly lerped yaw would otherwise drift without bound).
    internal static float WrapYaw(float a)
    {
        a %= 360f;
        if (a > 180f) a -= 360f; else if (a <= -180f) a += 360f;
        return a;
    }
}

/// <summary>A buff on a recorded entity from its add to its remove (or the entity's despawn / the end of the file).
/// Only the ids the replay needs (MechReplayLoader.BuffIds).</summary>
internal struct ReplayBuff
{
    public long Target; public int Id, Start, End;
    public int[]? Fx;              // PlayEffect ids the recorder captured for it (buff_add "fx" / buff_fx), null = none seen
}

internal struct ReplayTip { public int T, Id; }

/// <summary>A monster-sourced buff on a recorded player / monster (the replay's "Debuff effects"): from its add
/// to its remove, the target's despawn, its own remaining duration (dur − (srv − create)) or the end of the file. Rune
/// Wheel ring buffs are not here (Runes.cs plays those). Tgt = the buff's recorded target list (buff_add / buff_change "tgt",
/// recordings from 2026-12-17 on; null = none recorded) — the Phantom Ring link 829438 draws its line from Target to each of
/// these (Plugin.MechanicReplay.Links.cs). A target-list change splits the buff into consecutive records, each with its list.</summary>
internal struct ReplayDebuff { public long Target, Fire; public int Id, Start, End; public long[]? Tgt; }

/// <summary>One recorded ground warning (recorder <c>warn</c>, ZWarningEffectShowInfo.Init): start + duration, shape
/// (Share2.WarningType 0 = box, 1 = sector; Sector = SectorRange, a 0..1 fraction of 360° — 1 = a full circle), the
/// instance size ScaleX / ScaleZ (ShowInfo.scale_: x = the DIAMETER for circles / fans, box = x wide × z long), offset_, and the
/// caster pose at Init (P* + Yaw, "from, else host"; HasPos false = not recorded). Circle / Line / Num = the rest of the
/// recorded shape (Share2.CircleRange — the donut's inner fraction for the game decal —, LineWidth, SectorNum, WarningCount; 0 = not
/// recorded), used by the game-decal route (Warnings.Game.cs) when the warning's own WarningEffectData can't be resolved.</summary>
internal struct ReplayWarn
{
    public int T, DurMs;
    public long Show, Host;
    public byte Type, Num, Count;      // Count = Share2.WarningCount ("wcount", 0 = not recorded)
    public int  Cat;                   // the warning's category id (MsWarn.Cat)
    public bool FixRot, HasPos;
    public float Sector, Circle, Line, ScaleX, ScaleZ, OffX, OffY, OffZ, PX, PY, PZ, Yaw;
}

/// <summary>Party marker change: S4 scene-mark digit 0..9 (the recorder's "slot"), placed / moved (X, Z) or removed.</summary>
internal struct ReplayMarker { public int T, Digit; public bool Removed; public float X, Z; }

/// <summary>Rune Wheel run: start (tip 1008011 or a target-rune buff), success tip (0 = none), end, and its target rune
/// (1 / 4, 0 = never seen) from RuneT on (the boss buff 829506 / 829509 first showing in this run).</summary>
internal struct ReplayWheel { public int Start, Success, End, Rune, RuneT; }

/// <summary>Timeline event (ticks + "Jump to"): Kind 0 = Rune Wheel, 1 = Phantom Ring, 2 = Pacman,
/// 3..8 = Midnight Sun Vortex / Judgment / Phantoms / Tank buster / Strips / Sky phase (ReplayData.EvMs*); N = its number.</summary>
internal struct ReplayEvent { public int T; public byte Kind; public int N; }

internal sealed partial class ReplayData
{
    public const byte EvWheel = 0, EvRing = 1, EvPacman = 2;

    public string Path = "";
    public int    Scene;
    public string SceneName = "";
    public long   Local;                 // the recording player's uuid (the minimap's white arrow)
    public int    DurationMs;
    public float  CenterX, CenterZ;      // non-Twilight recordings: the minimap is centred here (median local position)
    public ReplayEnt[] Ents = Array.Empty<ReplayEnt>();
    public readonly Dictionary<long, ReplayEnt> ByUuid = new();
    public readonly Dictionary<int, ReplayEnt[]> ByBase = new();   // config id → its entities (raids record ~8k entities)
    public ReplayEnt[] Players = Array.Empty<ReplayEnt>();

    /// <summary>Every recorded entity with this config id (empty when none) — the per-tick loops walk these, not Ents.</summary>
    public ReplayEnt[] Of(int baseId) => ByBase.TryGetValue(baseId, out var l) ? l : Array.Empty<ReplayEnt>();
    public ReplayBuff[]   Buffs   = Array.Empty<ReplayBuff>();     // sorted by Start
    public ReplayTip[]    Tips    = Array.Empty<ReplayTip>();      // sorted by T
    public ReplayMarker[] Markers = Array.Empty<ReplayMarker>();   // sorted by T
    public ReplayWheel[]  Wheels  = Array.Empty<ReplayWheel>();
    public ReplayEvent[]  Events  = Array.Empty<ReplayEvent>();    // sorted by T
    public ReplayDebuff[] Debuffs = Array.Empty<ReplayDebuff>();   // sorted by Start (Debuffs.cs)
    public ReplayWarn[]   Warns   = Array.Empty<ReplayWarn>();     // sorted by T (Warnings.cs)
    public int            WarnMaxMs;                               // the longest warning (the tick's look-back window)

    public bool IsTwilight => Scene >= 13031 && Scene <= 13033;

    public ReplayEnt? Ent(long uuid) => ByUuid.TryGetValue(uuid, out var e) ? e : null;

    /// <summary>The first entity with this config id alive at t, else null.</summary>
    public ReplayEnt? FindBase(int baseId, int t)
    {
        if (!ByBase.TryGetValue(baseId, out var list)) return null;
        foreach (var e in list) if (e.SpawnT <= t && t < e.DespawnT) return e;
        return null;
    }

    /// <summary>A buff with this id on `target` (0 = any target) live at t.</summary>
    public bool HasBuff(int id, long target, int t)
    {
        foreach (var b in Buffs)
        {
            if (b.Start > t) break;                            // sorted by start
            if (b.Id == id && t < b.End && (target == 0 || b.Target == target)) return true;
        }
        return false;
    }
}
