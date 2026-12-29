using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Replay loader — Step 2 events (Recorder modes 2026-12-17, MechanicCalloutTracker.Recorder.Tick.cs header):
//   hp {u, hp, max, sh}   death {u, src?, skill?, by}   revive {u}   pcast {u, skill, cu, tgt?, p}   pskill {u, skill, ts}
//   dmg {src, u, skill, amt, abs?, heal?, crit?, lucky?, dead?, el?, sk?, ts}  — kept only when the TARGET is a player
//   ent_spawn of kind type2 / type8 / type14 / type23 (Npc / Pet / Field / VanityPet) — one static sample from its "p"
// Same worker thread and rules as MechReplayLoader.cs: bytes in place, no string per line (hp / dmg are the bulk of a
// Replay-mode file). Mech-mode and older files simply have none of these (ReplayData.Has* stay false).
internal static partial class MechReplayLoader
{
    private const int PskMergeMs = 400;        // pcast (200 ms edge) + pskill (wire) of the same skill this close = one cast
    private static readonly int[] OtherTypes = { 2, 8, 14, 23 };   // Npc, Pet, Field, VanityPet (EEntityType)

    private sealed class VitBuild
    {
        public List<int>? HpT; public List<long>? Hp, Max, Sh;
        public List<int>? Down, Up;
        public List<(int T, int Id)>? Psk;
    }

    private sealed partial class State
    {
        public readonly Dictionary<long, VitBuild> Vit = new();
        public readonly List<ReplayDmg> Dmg = new();
        public readonly Dictionary<long, ReplayEnt> Others = new();
    }

    private static VitBuild VitOf(State st, long u)
    {
        if (!st.Vit.TryGetValue(u, out var v)) st.Vit[u] = v = new VitBuild();
        return v;
    }

    private static void HpLine(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || !TryLong(s, "\"hp\":"u8, out long hp) || !TryLong(s, "\"max\":"u8, out long max)) return;
        TryLong(s, "\"sh\":"u8, out long sh);
        var v = VitOf(st, u);
        (v.HpT ??= new List<int>()).Add(t);
        (v.Hp ??= new List<long>()).Add(hp);
        (v.Max ??= new List<long>()).Add(max);
        (v.Sh ??= new List<long>()).Add(sh);
    }

    // death: a new down only when not already down (the recorder writes one per life; a stray duplicate is ignored).
    private static void DeathLine(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u)) return;
        var v = VitOf(st, u);
        v.Down ??= new List<int>(); v.Up ??= new List<int>();
        if (v.Up.Count > 0 && v.Up[^1] == int.MaxValue) return;
        v.Down.Add(t); v.Up.Add(int.MaxValue);
    }

    private static void ReviveLine(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || !st.Vit.TryGetValue(u, out var v) || v.Up == null || v.Up.Count == 0) return;
        if (v.Up[^1] == int.MaxValue) v.Up[^1] = t;
    }

    // pcast / pskill of a PLAYER (type 10).
    private static void PCastLine(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || ((u >> 6) & 31) != 10 || !TryLong(s, "\"skill\":"u8, out long sk) || sk <= 0) return;
        (VitOf(st, u).Psk ??= new List<(int, int)>()).Add((t, (int)sk));
    }

    // dmg: only hits whose TARGET is a player (the "what killed people" view; DPS on the boss is not kept).
    private static void DmgLine(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || ((u >> 6) & 31) != 10 || !TryLong(s, "\"amt\":"u8, out long amt)) return;
        HoleHit(st, s, t, u);                                    // Polar.cs
        TryLong(s, "\"abs\":"u8, out long abs);
        byte f = 0;
        if (TryLong(s, "\"heal\":"u8, out long h) && h != 0) f |= ReplayDmg.Heal;
        if (TryLong(s, "\"crit\":"u8, out long c) && c != 0) f |= ReplayDmg.Crit;
        if (TryLong(s, "\"lucky\":"u8, out long l) && l != 0) f |= ReplayDmg.Lucky;
        if (TryLong(s, "\"el\":"u8, out long el) && el is > 0 and < 9) f |= ReplayDmg.Magic;   // DamageElement: 0 = General (physical)
        if (amt <= 0 && abs <= 0) return;
        st.Dmg.Add(new ReplayDmg { T = t, Target = u, Amt = amt, Abs = abs, Flags = f });
    }

    // ent_spawn of an NPC / pet / ground zone: a static entity at its spawn position. False = not one of those kinds.
    private static bool OtherSpawn(State st, ReadOnlySpan<byte> s, long u, int t)
    {
        if (!TryLong(s, "\"type\":"u8, out long type) || Array.IndexOf(OtherTypes, (int)type) < 0) return false;
        int i = s.IndexOf("\"p\":["u8);
        if (i < 0) return false;
        i += 5;
        if (!Num(s, ref i, out double x) || !Num(s, ref i, out double y) || !Num(s, ref i, out double z)) return false;
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z)) return false;
        Num(s, ref i, out double f);
        if (!st.Others.TryGetValue(u, out var e)) st.Others[u] = e = new ReplayEnt { Uuid = u, Static = true };
        e.SpawnT = t; e.DespawnT = int.MaxValue;
        e.T = new[] { t }; e.X = new[] { (float)x }; e.Y = new[] { (float)y }; e.Z = new[] { (float)z }; e.Yaw = new[] { (float)f };
        if (TryLong(s, "\"base\":"u8, out long bs)) e.Base = (int)bs;
        return true;
    }

    private static void OtherDespawn(State st, long u, int t)
    {
        if (st.Others.TryGetValue(u, out var e) && e.DespawnT == int.MaxValue) e.DespawnT = t;
    }

    private static void OthersEndAll(State st, int t)
    {
        foreach (var e in st.Others.Values) if (e.DespawnT == int.MaxValue) e.DespawnT = t;
    }

    private static void FinishVitals(ReplayData d, State st)
    {
        foreach (var kv in st.Vit)
        {
            if (!d.ByUuid.TryGetValue(kv.Key, out var e)) continue;   // bullets / unrecorded: nothing to show it on
            var v = kv.Value;
            if (v.HpT != null) { e.HpT = v.HpT.ToArray(); e.Hp = v.Hp!.ToArray(); e.HpMax = v.Max!.ToArray(); e.HpSh = v.Sh!.ToArray(); d.HasHp = true; }
            if (v.Down != null && v.Down.Count > 0) { e.DownT = v.Down.ToArray(); e.UpT = v.Up!.ToArray(); d.HasDeaths = true; }
            if (v.Psk != null && v.Psk.Count > 0)
            {
                v.Psk.Sort((a, b) => a.T.CompareTo(b.T));
                var t = new List<int>(v.Psk.Count); var id = new List<int>(v.Psk.Count);
                foreach (var (pt, pid) in v.Psk)
                {
                    bool dup = false;                              // same skill just before = the other signal of this cast
                    for (int k = t.Count - 1; k >= 0 && pt - t[k] <= PskMergeMs; k--) if (id[k] == pid) { dup = true; break; }
                    if (dup) continue;
                    t.Add(pt); id.Add(pid);
                }
                e.PskT = t.ToArray(); e.PskId = id.ToArray();
                d.HasPSkills = true;
            }
        }
        st.Dmg.Sort((a, b) => a.T.CompareTo(b.T));
        d.Dmg = st.Dmg.ToArray();
        var others = new ReplayEnt[st.Others.Count];
        st.Others.Values.CopyTo(others, 0);
        Array.Sort(others, (a, b) => a.SpawnT.CompareTo(b.SpawnT));
        d.Others = others;
    }
}
