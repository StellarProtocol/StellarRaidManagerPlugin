using System;

namespace Stellar.RaidManager;

// Mechanic Replay Step 2 (approved prototype 2026-12-17 `_scratch/prototypes/rm-replay-step2-APPROVED.html`, option A) —
// what a Replay-mode recording adds per entity: HP + shield samples, deaths / revives, the players' skill casts, the
// static "other" entities (NPCs, pets, ground zones), and the hits on players. Built by MechReplayLoader.Vitals.cs on the
// worker thread; read-only on the game thread (binary search / short linear scans, nothing allocates).

internal sealed partial class ReplayEnt
{
    /// <summary>Only one recorded sample (its ent_spawn position): present there for its whole life. NPCs / pets / ground
    /// zones — the recorder writes no pos lines for them (Recorder.Tick.cs: pos = players, monsters, dummies, bullets).</summary>
    public bool Static;
    /// <summary>EEntityType from the uuid ((uuid &gt;&gt; 6) &amp; 31): 2 Npc, 8 Pet, 14 Field, 23 VanityPet, …</summary>
    public int EntType => (int)((Uuid >> 6) & 31);

    // hp {u, hp, max, sh}: written on change, ≤ 4/s per entity (Recorder.Vitals.cs) — a STEP function between samples.
    public int[]  HpT = Array.Empty<int>();
    public long[] Hp = Array.Empty<long>(), HpMax = Array.Empty<long>(), HpSh = Array.Empty<long>();
    // death → revive pairs, sorted; UpT = int.MaxValue when it never got up in the recording.
    public int[] DownT = Array.Empty<int>(), UpT = Array.Empty<int>();
    // Players only: skill casts (pcast + pskill merged, the same skill within PskMergeMs kept once), sorted by time.
    public int[] PskT = Array.Empty<int>(), PskId = Array.Empty<int>();

    /// <summary>The last HP sample at or before t (a step: the recorder writes on change). False before the first one.</summary>
    public bool HpAt(int t, out long hp, out long max, out long sh)
    {
        hp = max = sh = 0;
        int lo = 0, hi = HpT.Length - 1, i = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (HpT[mid] <= t) { i = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (i < 0) return false;
        hp = Hp[i]; max = HpMax[i]; sh = HpSh[i];
        return max > 0;
    }

    /// <summary>Down at t (a death at or before t, its revive after t). since = the death time.</summary>
    public bool DeadAt(int t, out int since)
    {
        since = 0;
        for (int i = 0; i < DownT.Length; i++)
        {
            if (DownT[i] > t) break;
            if (t < UpT[i]) { since = DownT[i]; return true; }
        }
        return false;
    }

    private bool StaticAt(out float x, out float y, out float z, out float yaw)
    {
        if (T.Length == 0) { x = y = z = 0f; yaw = float.NaN; return false; }
        x = X[0]; y = Y[0]; z = Z[0]; yaw = Yaw[0];
        return true;
    }
}

/// <summary>A hit on a PLAYER (recorder dmg, Replay mode): time, target, gross amount, shield-absorbed part, flags.</summary>
internal struct ReplayDmg
{
    public const byte Heal = 1, Crit = 2, Lucky = 4, Magic = 8;
    public int T;
    public long Target, Amt, Abs;
    public byte Flags;
}

internal sealed partial class ReplayData
{
    public ReplayDmg[] Dmg    = Array.Empty<ReplayDmg>();      // hits on players, sorted by T (DamageNumbers.cs)
    public ReplayEnt[] Others = Array.Empty<ReplayEnt>();      // Static NPCs / pets / vanity pets / ground zones, by SpawnT
    // Which Step 2 event kinds the file holds at all ("not in this recording" on the window when false).
    public bool HasHp, HasDeaths, HasPSkills;
}
