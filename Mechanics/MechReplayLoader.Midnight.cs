using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

/// <summary>A Midnight Sun rule buff (MidnightSun.BuffIds) on a recorded entity: from its add (or a LAYER change — the record
/// splits there, so the hidden Sin counter 829604 / Sin stacks 829602 replay layer by layer) to its remove / the target's
/// despawn / the end of the file. Create = the buff's own server create time on the recording's clock (t + create − srv);
/// Dur ms (≤ 0 = none); Fire = the source uuid (Praise 829607 → the dodged phantom, Absorption 829613 → the orb).</summary>
internal struct ReplayMsBuff { public long Target, Fire; public int Id, Layer, Start, End, Create, Dur; }

/// <summary>A recorded cast of a Midnight Sun rule skill (MidnightSun.CastSkills) by ANY monster / dummy, with its pose — the
/// strip boxes are anchored on the casting dummy (base 1000), which MechReplayLoader.Cast does not keep.</summary>
internal struct ReplayMsCast { public int T, Base, Skill; public long Caster; public bool HasPos; public float X, Z, Yaw; }

internal sealed partial class ReplayData
{
    public ReplayMsBuff[] MsBuffs = Array.Empty<ReplayMsBuff>();   // sorted by Start
    public ReplayMsCast[] MsCasts = Array.Empty<ReplayMsCast>();   // sorted by T

    // Midnight Sun timeline events (ticks + "Jump to"), after Rune Wheel / Phantom Ring / Pacman (MechReplayData.cs).
    public const byte EvMsVortex = 3, EvMsJudgment = 4, EvMsPhantoms = 5, EvMsTank = 6, EvMsStrips = 7, EvMsSky = 8;
}

// Mechanic Replay loader — the Midnight Sun rule inputs (spec SPEC_midnight_sun.md §7: the callouts run on the recording).
// Same worker thread and byte-span rules as MechReplayLoader.cs; a few hundred records per raid (the Sin counter changes the
// most: ~300 layer steps).
internal static partial class MechReplayLoader
{
    private static readonly HashSet<int> MsBuffSet = RuleBuffs();
    private static HashSet<int> RuleBuffs() { var s = new HashSet<int>(MidnightSun.BuffIds); s.UnionWith(PolarNight.BuffIds); s.UnionWith(CavernZero.BuffIds); return s; }
    private static readonly HashSet<int> MsCastSet = RuleCasts();
    private static HashSet<int> RuleCasts() { var s = new HashSet<int>(MidnightSun.CastSkills); s.UnionWith(PolarNight.CastSkills); s.UnionWith(CavernZero.CastSkills); return s; }

    private sealed partial class State
    {
        public readonly List<ReplayMsBuff> MsBuffs = new();
        public readonly Dictionary<(long, int), int> OpenMs = new();     // (target, buff uuid) → index in MsBuffs
        public readonly List<ReplayMsCast> MsCasts = new();
        public readonly List<(long, int)> MsGone = new();
    }

    // buff_add {u, bu, id, fire, layer, dur, create} + srv.
    private static void MsBuffAdd(State st, ReadOnlySpan<byte> s, int t, long u, int bu, int id)
    {
        var key = (u, bu);
        if (st.OpenMs.TryGetValue(key, out int old)) { MsClose(st, old, t); st.OpenMs.Remove(key); }
        if (!MsBuffSet.Contains(id)) return;
        TryLong(s, "\"fire\":"u8, out long fire);
        st.OpenMs[key] = st.MsBuffs.Count;
        st.MsBuffs.Add(MsRecord(s, t, u, fire, id, 1));
    }

    // buff_change {u, bu, id, layer, dur, create} + srv: a new LAYER closes the record and opens the next one.
    private static void MsBuffChange(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || !TryLong(s, "\"bu\":"u8, out long bu)) return;
        if (!st.OpenMs.TryGetValue((u, (int)bu), out int i)) return;
        var r = st.MsBuffs[i];
        if (!TryLong(s, "\"layer\":"u8, out long layer) || layer == r.Layer) return;
        MsClose(st, i, t);
        st.OpenMs[(u, (int)bu)] = st.MsBuffs.Count;
        st.MsBuffs.Add(MsRecord(s, t, u, r.Fire, r.Id, r.Layer));
    }

    private static ReplayMsBuff MsRecord(ReadOnlySpan<byte> s, int t, long u, long fire, int id, int layerDefault)
    {
        var r = new ReplayMsBuff { Target = u, Fire = fire, Id = id, Start = t, End = int.MaxValue, Create = t, Layer = layerDefault };
        if (TryLong(s, "\"layer\":"u8, out long layer)) r.Layer = (int)layer;
        if (TryLong(s, "\"dur\":"u8, out long dur)) r.Dur = (int)Math.Clamp(dur, int.MinValue, int.MaxValue);
        if (TryLong(s, "\"create\":"u8, out long create) && create > 0 && TryLong(s, "\"srv\":"u8, out long srv))
            r.Create = (int)Math.Clamp(t + (create - srv), int.MinValue / 2, int.MaxValue / 2);
        return r;
    }

    private static void MsClose(State st, int i, int t) { var r = st.MsBuffs[i]; r.End = t; st.MsBuffs[i] = r; }

    private static void MsBuffRemove(State st, (long, int) key, int t)
    {
        if (!st.OpenMs.TryGetValue(key, out int i)) return;
        MsClose(st, i, t);
        st.OpenMs.Remove(key);
    }

    private static void MsEndFor(State st, long u, int t)
    {
        if (st.OpenMs.Count == 0) return;
        st.MsGone.Clear();
        foreach (var kv in st.OpenMs) if (kv.Key.Item1 == u) { MsClose(st, kv.Value, t); st.MsGone.Add(kv.Key); }
        foreach (var k in st.MsGone) st.OpenMs.Remove(k);
    }

    // cast {u, base, skill, cu, p:[x,y,z,yaw]} — any caster type.
    private static void MsCastLine(State st, ReadOnlySpan<byte> s, int t, long u, int skill)
    {
        if (!MsCastSet.Contains(skill)) return;
        var c = new ReplayMsCast { T = t, Caster = u, Skill = skill, Yaw = float.NaN };
        if (TryLong(s, "\"base\":"u8, out long bs)) c.Base = (int)bs;
        int i = s.IndexOf("\"p\":["u8);
        if (i >= 0)
        {
            i += 5;
            if (Num(s, ref i, out double x) && Num(s, ref i, out _) && Num(s, ref i, out double z))
            {
                c.HasPos = true; c.X = (float)x; c.Z = (float)z;
                if (Num(s, ref i, out double yaw) && !double.IsNaN(yaw)) c.Yaw = (float)yaw;
            }
        }
        st.MsCasts.Add(c);
    }

    private static void FinishMidnight(ReplayData d, State st)
    {
        for (int i = 0; i < st.MsBuffs.Count; i++)
            if (st.MsBuffs[i].End == int.MaxValue) MsClose(st, i, st.LastT);
        st.MsBuffs.Sort((a, b) => a.Start.CompareTo(b.Start));
        d.MsBuffs = st.MsBuffs.ToArray();
        st.MsCasts.Sort((a, b) => a.T.CompareTo(b.T));
        d.MsCasts = st.MsCasts.ToArray();
    }

    // ── "Jump to" / ticks: the Midnight Sun mechanics, from the same inputs the rules use ───────────────────────────
    // Each mechanic = a set of [start, end) spans (rule buffs on anyone, spawns of its entities, its casts); spans that
    // start within `gap` ms of the previous cluster's end join it, so one cast / phase = one entry (the Sin counter's layer
    // splits and the raid-wide DoT on every player collapse into one). Ends are capped (a record left open to the end of
    // the file must not swallow the next phases). Worker thread, once per load.
    private const int MsEvCapMs = 120_000;
    private static readonly List<(int S, int E)> MsSpans = new();

    private static void BuildMidnightEvents(ReplayData d, List<ReplayEvent> ev)
    {
        if (d.MsBuffs.Length == 0 && d.MsCasts.Length == 0) return;               // not a Midnight Sun recording
        MsEv(d, ev, ReplayData.EvMsVortex, 20_000, new[] { MidnightSun.BVortex }, new[] { MidnightSun.Vortex }, null);
        MsEv(d, ev, ReplayData.EvMsJudgment, 20_000, new[] { MidnightSun.BDomain }, null, null);
        MsEv(d, ev, ReplayData.EvMsPhantoms, 12_000, new[] { MidnightSun.BMarkReal, MidnightSun.BMarkFake },
             new[] { MidnightSun.PhK, MidnightSun.PhS, MidnightSun.PhL, MidnightSun.PhB }, null);
        MsEv(d, ev, ReplayData.EvMsTank, 8000, new[] { MidnightSun.BTank }, null, null);
        MsEv(d, ev, ReplayData.EvMsStrips, 8000, new[] { MidnightSun.BStripMark }, null, new[] { MidnightSun.CStripA, MidnightSun.CStripB });
        MsEv(d, ev, ReplayData.EvMsSky, 20_000, new[] { MidnightSun.BSky }, new[] { MidnightSun.SkyDomain }, null);
    }

    private static void MsEv(ReplayData d, List<ReplayEvent> ev, byte kind, int gap, int[] buffs, int[]? bases, int[]? casts)
    {
        var spans = MsSpans;
        spans.Clear();
        foreach (var b in d.MsBuffs)
            if (Array.IndexOf(buffs, b.Id) >= 0) spans.Add((b.Start, Math.Min(b.End, b.Start + MsEvCapMs)));
        if (bases != null)
            foreach (int id in bases)
                foreach (var e in d.Of(id)) spans.Add((e.SpawnT, (int)Math.Min((long)e.DespawnT, (long)e.SpawnT + MsEvCapMs)));
        if (casts != null)
            foreach (var c in d.MsCasts) if (Array.IndexOf(casts, c.Skill) >= 0) spans.Add((c.T, c.T + 1000));
        if (spans.Count == 0) return;
        spans.Sort((a, b) => a.S.CompareTo(b.S));
        int n = 0, end = int.MinValue / 2;
        foreach (var (s, e) in spans)
        {
            if (s > end + gap) ev.Add(new ReplayEvent { T = Math.Max(0, s), Kind = kind, N = ++n });
            if (e > end) end = e;
        }
    }
}
