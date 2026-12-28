using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

/// <summary>A recorded black hole hit (10360096) on a player — ReplayDmg does not keep the skill.</summary>
internal struct ReplayHoleHit { public int T; public long Target; }

internal sealed partial class ReplayData
{
    public ReplayHoleHit[] HoleHits = Array.Empty<ReplayHoleHit>();   // sorted by T
}

internal sealed partial class ReplayEnt
{
    // Players: class over time, from the recorded spec talent buffs (MechReplayLoader.Polar.cs). Empty = unknown.
    public int[] ClassT = Array.Empty<int>(), ClassId = Array.Empty<int>();

    /// <summary>Class (profession id) at t; before the first sighting = the first one seen; 0 = not in the recording.</summary>
    public int ClassAt(int t)
    {
        if (ClassT.Length == 0) return 0;
        int i = ClassT.Length - 1;
        while (i > 0 && ClassT[i] > t) i--;
        return ClassId[i];
    }
}

// Mechanic Replay loader — what the Polar Night black holes need on top of the Midnight Sun inputs: the 10360096 hits on
// players, and every player's class. Recordings hold no class field, but every spec has one root talent buff that its
// owner always carries — the same signal the framework's ICombatSpec uses live (its SpecRootBuffs map: spec = class × 10000 + n).
internal static partial class MechReplayLoader
{
    private static readonly Dictionary<int, int> SpecBuffClass = new()
    {
        { 2200320, 1 }, { 2200590, 1 }, { 2204300, 2 }, { 2204120, 2 }, { 2208130, 3 }, { 2208430, 3 },
        { 2205300, 4 }, { 2205290, 4 }, { 2202110, 5 }, { 2202340, 5 }, { 2201330, 9 }, { 2201320, 9 },
        { 2203260, 11 }, { 2203290, 11 }, { 2206090, 12 }, { 2206190, 12 }, { 2207090, 13 }, { 2207180, 13 },
    };

    private sealed partial class State
    {
        public readonly List<ReplayHoleHit> HoleHits = new();
        public readonly Dictionary<long, List<(int T, int Id)>> Classes = new();
    }

    private static void ClassBuff(State st, int t, long u, int id)
    {
        if (((u >> 6) & 31) != 10 || !SpecBuffClass.TryGetValue(id, out int cls)) return;
        if (!st.Classes.TryGetValue(u, out var l)) st.Classes[u] = l = new List<(int, int)>(1);
        if (l.Count == 0 || l[^1].Id != cls) l.Add((t, cls));
    }

    private static void HoleHit(State st, ReadOnlySpan<byte> s, int t, long target)
    {
        if (TryLong(s, "\"skill\":"u8, out long sk) && sk == PolarNight.CHole) st.HoleHits.Add(new ReplayHoleHit { T = t, Target = target });
    }

    private static void FinishPolar(ReplayData d, State st)
    {
        st.HoleHits.Sort((a, b) => a.T.CompareTo(b.T));
        d.HoleHits = st.HoleHits.ToArray();
        foreach (var kv in st.Classes)
            if (d.ByUuid.TryGetValue(kv.Key, out var e))
            {
                e.ClassT = kv.Value.ConvertAll(c => c.T).ToArray();
                e.ClassId = kv.Value.ConvertAll(c => c.Id).ToArray();
            }
    }
}
