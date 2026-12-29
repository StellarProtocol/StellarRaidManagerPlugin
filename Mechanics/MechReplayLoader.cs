using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Stellar.RaidManager;

// Mechanic Replay loader: reads one Mechanic Recorder JSONL file (format: MechanicCalloutTracker.Recorder*.cs) into
// ReplayData. Runs on a WORKER thread (Task.Run) — pure managed data, never an IL2CPP object (Plugin-Performance-Rules §3).
// Recordings reach 70+ MB / ~1M lines, so it parses BYTES in place: one reused 1 MB read buffer, lines are spans, numbers
// go through Utf8Parser — no string per line (a string per line = ~70 MB of garbage = gen0 GCs, which stop the game
// thread too). Only the parts the replay shows are kept: players / monsters / dummies (bullets and other entity types are
// skipped), the buffs in BuffIds, tips, party markers, the Pacman fan warns (event ticks), and — MechReplayLoader.Events.cs —
// the monster-sourced buffs (Debuff effects) and every ground warning (Warnings).
// The writer is ours (compact, no spaces, invariant numbers, NaN → null), so a field lookup is a plain key search.
// Compressed recordings (.jsonl.gz, Recorder modes 2026-12-17) are detected by the gzip magic (1f 8b) and decompressed by a
// GZipStream into the SAME byte pipeline. A .gz cut short (game crash, or a recording still being written) ends at its
// last ~2 s sync-flush block: the decompressor's end / error there is the end of the file, and the trailing partial line
// is dropped (our writer ends every line with '\n'). Step 2 kinds (hp, death, revive, dmg, pcast, pskill, NPC / pet /
// ground-zone spawns) are read by MechReplayLoader.Vitals.cs; a buff_change without a target list falls through.
internal static partial class MechReplayLoader
{
    // Buffs the replay reads: Rune Wheel target rune (829506 = rune 1, 829509 = rune 4) + ring layout / lit runes, Phantom
    // Ring lockout 829435 (its event ticks), Pacman marks.
    private static readonly HashSet<int> BuffIds = new()
    {
        829506, 829509, 829502, 829503, 829504, 829513, 829514, 829515, 829521, 829522, 829523, 829435, 829524, 829525,
    };
    private const int TipWheel = 1008011, TipWheelDone = 1008013;
    private const long WarnPacman = 339515901;

    private sealed class EntBuild
    {
        public ReplayEnt E = null!;
        public readonly List<int> T = new();
        public readonly List<float> X = new(), Y = new(), Z = new(), Yaw = new();
        public List<int>? CastT, CastSkill;                          // monsters only, allocated on the first cast
    }

    private sealed partial class State
    {
        public readonly ReplayData D = new();
        public readonly Dictionary<long, EntBuild> Ents = new();
        public readonly HashSet<long> Skip = new();                  // bullets / other types: ignored for their life
        public readonly Dictionary<(long, int), int> OpenBuffs = new();   // (target, buff uuid) → index in Buffs
        public readonly List<ReplayBuff> Buffs = new();
        public readonly List<ReplayTip> Tips = new();
        public readonly List<ReplayMarker> Markers = new();
        public readonly List<int> PacWarns = new();
        public readonly List<ReplayWarn> Warns = new();                    // Events.cs
        public readonly List<ReplayDebuff> Debuffs = new();
        public readonly Dictionary<(long, int), int> OpenDebuffs = new(); // (target, buff uuid) → index in Debuffs
        public readonly List<float> LocalX = new(), LocalZ = new();
        public readonly List<(long, int)> Gone = new();             // RemoveOpenFor scratch
        public int LastT;
    }

    /// <summary>Parses the whole file. Throws on IO errors; returns null if cancelled.</summary>
    public static ReplayData? Load(string path, CancellationToken ct)
    {
        var st = new State();
        st.D.Path = path;
        byte[] buf = new byte[1 << 20];
        int have = 0;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        {
            bool gz = fs.ReadByte() == 0x1f && fs.ReadByte() == 0x8b;
            fs.Position = 0;
            using Stream src = gz ? new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true) : fs;
            while (true)
            {
                if (ct.IsCancellationRequested) return null;
                if (have == buf.Length) Array.Resize(ref buf, buf.Length * 2);   // a line longer than the buffer
                int read = gz ? ReadGz(src, buf, have, buf.Length - have) : src.Read(buf, have, buf.Length - have);
                int end = have + read;
                int start = 0;
                for (int i = have; i < end; i++)
                {
                    if (buf[i] != (byte)'\n') continue;
                    Line(st, new ReadOnlySpan<byte>(buf, start, i - start));
                    start = i + 1;
                }
                if (read == 0)
                {
                    if (end > start && !gz) Line(st, new ReadOnlySpan<byte>(buf, start, end - start));   // last line, no '\n'
                    break;
                }
                have = end - start;
                Buffer.BlockCopy(buf, start, buf, 0, have);
            }
        }
        return Finish(st);
    }

    // A truncated .gz (no final block / trailer) ends with an InvalidDataException or EndOfStreamException from the
    // decompressor, depending on the runtime: that is the end of the readable data, not a failed load.
    private static int ReadGz(Stream gz, byte[] buf, int off, int count)
    {
        try { return gz.Read(buf, off, count); }
        catch (InvalidDataException) { return 0; }
        catch (EndOfStreamException) { return 0; }
    }

    // ── one line ──────────────────────────────────────────────────────────────────────────────────────────────────
    private static void Line(State st, ReadOnlySpan<byte> s)
    {
        if (s.Length < 10) return;
        if (!TryLong(s, "\"t\":"u8, out long tl)) return;
        int t = (int)Math.Clamp(tl, 0, int.MaxValue);
        if (t > st.LastT) st.LastT = t;
        var ev = Str(s, "\"ev\":\""u8);
        if (ev.SequenceEqual("pos"u8)) Pos(st, s, t);
        else if (ev.SequenceEqual("buff_add"u8)) BuffAdd(st, s, t);
        else if (ev.SequenceEqual("buff_remove"u8)) BuffRemove(st, s, t);
        else if (ev.SequenceEqual("buff_change"u8)) { DebuffTargets(st, s, t); MsBuffChange(st, s, t); }   // Events.cs: target list · Midnight.cs: layer
        else if (ev.SequenceEqual("buff_fx"u8)) BuffFx(st, s);
        else if (ev.SequenceEqual("cast"u8)) Cast(st, s, t);
        else if (ev.SequenceEqual("ent_spawn"u8)) Spawn(st, s, t);
        else if (ev.SequenceEqual("ent_despawn"u8)) { if (TryLong(s, "\"u\":"u8, out long u)) Despawn(st, u, t); }
        else if (ev.SequenceEqual("tip"u8)) { if (TryLong(s, "\"id\":"u8, out long id)) st.Tips.Add(new ReplayTip { T = t, Id = (int)id }); }
        else if (ev.SequenceEqual("warn"u8)) { if (TryLong(s, "\"show\":"u8, out long show) && show == WarnPacman) st.PacWarns.Add(t); Warn(st, s, t); }
        else if (ev.SequenceEqual("marker"u8)) Marker(st, s, t);
        // Step 2 (Vitals.cs): HP, deaths, player casts, hits on players.
        else if (ev.SequenceEqual("hp"u8)) HpLine(st, s, t);
        else if (ev.SequenceEqual("dmg"u8)) DmgLine(st, s, t);
        else if (ev.SequenceEqual("pcast"u8) || ev.SequenceEqual("pskill"u8)) PCastLine(st, s, t);
        else if (ev.SequenceEqual("death"u8)) DeathLine(st, s, t);
        else if (ev.SequenceEqual("revive"u8)) ReviveLine(st, s, t);
        else if (ev.SequenceEqual("session"u8))
        {
            if (TryLong(s, "\"scene\":"u8, out long sc)) st.D.Scene = (int)sc;
            if (TryLong(s, "\"local\":"u8, out long lo)) st.D.Local = lo;
            st.D.SceneName = System.Text.Encoding.UTF8.GetString(Str(s, "\"sceneName\":\""u8));   // once per file
        }
        else if (ev.SequenceEqual("scene_change"u8))
        {
            // The recorder restarts its entity state on a scene change (re-spawns everything): close what is open here.
            foreach (var b in st.Ents.Values) if (b.E.DespawnT == int.MaxValue) Despawn(st, b.E.Uuid, t);
            OthersEndAll(st, t);                                     // Vitals.cs: NPCs / pets / ground zones
        }
    }

    private static EntBuild? EntFor(State st, long uuid, int t)
    {
        if (st.Skip.Contains(uuid)) return null;
        if (st.Ents.TryGetValue(uuid, out var b)) return b;
        long type = (uuid >> 6) & 31;                    // EEntityType: 1 monster, 10 player, 11 dummy
        if (type != 1 && type != 10 && type != 11) { st.Skip.Add(uuid); return null; }
        b = new EntBuild { E = new ReplayEnt { Uuid = uuid, IsPlayer = type == 10, SpawnT = t } };
        st.Ents[uuid] = b;
        return b;
    }

    private static void Spawn(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u)) return;
        var kind = Str(s, "\"kind\":\""u8);
        if (!(kind.SequenceEqual("player"u8) || kind.SequenceEqual("monster"u8) || kind.SequenceEqual("dummy"u8)))
        {
            if (!OtherSpawn(st, s, u, t)) { st.Skip.Add(u); EmberSpawn(st, s, u, t); }   // Vitals.cs: NPCs / pets / ground zones are kept apart · Cavern.cs
            return;
        }
        st.Skip.Remove(u);
        var b = EntFor(st, u, t);
        if (b == null) return;
        if (b.E.DespawnT != int.MaxValue)                 // seen again after a despawn / scene change
        {
            b.E.DespawnT = int.MaxValue;
            // A boss that respawns keeps its uuid and gets no "revive" line (Lampsis, Cavern Zero): it is alive again.
            if (b.E.IsMonster) ReviveLine(st, s, t);
        }
        if (TryLong(s, "\"base\":"u8, out long bs)) b.E.Base = (int)bs;
        if (TryLong(s, "\"own\":"u8, out long own) && own != 0) b.E.Own = own;   // top summoner (Dummies.cs: player-owned?)
        if (b.E.IsPlayer || b.E.IsMonster)                // players, and named monsters (the boss: "Lampsis")
        {
            var nm = Str(s, "\"name\":\""u8);
            if (nm.Length > 0 && b.E.Name.Length == 0) b.E.Name = System.Text.Encoding.UTF8.GetString(nm);
        }
    }

    private static void Despawn(State st, long u, int t)
    {
        if (st.Ents.TryGetValue(u, out var b) && b.E.DespawnT == int.MaxValue) b.E.DespawnT = t;
        else if (st.Others.Count > 0) OtherDespawn(st, u, t);   // Vitals.cs
        // Buffs on it end here (the recorder only removes them for live entities).
        foreach (var kv in st.OpenBuffs)
            if (kv.Key.Item1 == u) { var r = st.Buffs[kv.Value]; r.End = t; st.Buffs[kv.Value] = r; }
        if (st.OpenBuffs.Count > 0) RemoveOpenFor(st, u);
        if (st.OpenDebuffs.Count > 0) DebuffsEndFor(st, u, t);   // Events.cs
        MsEndFor(st, u, t);                                     // Midnight.cs
    }

    private static void RemoveOpenFor(State st, long u)
    {
        st.Gone.Clear();
        foreach (var k in st.OpenBuffs.Keys) if (k.Item1 == u) st.Gone.Add(k);
        foreach (var k in st.Gone) st.OpenBuffs.Remove(k);
    }

    // cast {u, base, skill, cu, p}: a monster's skill cast (the replay's boss / adds may play its clip, Actors.Anim.cs).
    // Players / dummies / bullets are not kept (the recorder logs every cast it sees — ~9k per raid).
    private static void Cast(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || !TryLong(s, "\"skill\":"u8, out long sk)) return;
        MsCastLine(st, s, t, u, (int)sk);                  // Midnight.cs: rule casts of ANY caster type, with the pose
        if (!st.Ents.TryGetValue(u, out var b) || !b.E.IsMonster) return;
        (b.CastT ??= new List<int>()).Add(t);
        (b.CastSkill ??= new List<int>()).Add((int)sk);
    }

    // pos {e:[[u,x,y,z,facing], ...]}
    private static void Pos(State st, ReadOnlySpan<byte> s, int t)
    {
        int i = s.IndexOf("\"e\":["u8);
        if (i < 0) return;
        i += 5;
        while (i < s.Length && s[i] == (byte)'[')
        {
            i++;
            if (!Num(s, ref i, out double u)) return;
            if (!Num(s, ref i, out double x) || !Num(s, ref i, out double y) || !Num(s, ref i, out double z) || !Num(s, ref i, out double f))
                return;
            // Num stops after the separator; the entry ends with ']' then ',' or the outer ']'.
            long uuid = (long)u;
            var b = EntFor(st, uuid, t);
            if (b != null)
            {
                b.T.Add(t); b.X.Add((float)x); b.Y.Add((float)y); b.Z.Add((float)z); b.Yaw.Add((float)f);
                if (uuid == st.D.Local && (st.LocalX.Count & 15) == 0) { st.LocalX.Add((float)x); st.LocalZ.Add((float)z); }
            }
            while (i < s.Length && s[i] != (byte)'[' && s[i] != (byte)'}') i++;
            if (i >= s.Length || s[i] == (byte)'}') return;
        }
    }

    private static void BuffAdd(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"id\":"u8, out long id) || !TryLong(s, "\"u\":"u8, out long u) || !TryLong(s, "\"bu\":"u8, out long bu)) return;
        var key = (u, (int)bu);
        if (st.OpenBuffs.TryGetValue(key, out int old))   // same buff uuid, new id: the old one ended here
        { var r = st.Buffs[old]; r.End = t; st.Buffs[old] = r; st.OpenBuffs.Remove(key); }
        DebuffAdd(st, s, t, u, (int)bu, (int)id);          // Events.cs: monster-sourced buffs (Debuff effects)
        MsBuffAdd(st, s, t, u, (int)bu, (int)id);          // Midnight.cs: Midnight Sun rule buffs (layer, fire, create)
        ClassBuff(st, t, u, (int)id);                      // Polar.cs: a player's class
        if (!BuffIds.Contains((int)id)) return;
        st.OpenBuffs[key] = st.Buffs.Count;
        st.Buffs.Add(new ReplayBuff { Target = u, Id = (int)id, Start = t, End = int.MaxValue, Fx = Ints(s, "\"fx\":["u8) });
    }

    // buff_fx {u, bu, id, fx:[...]}: effect ids captured after the add → onto the open buff.
    private static void BuffFx(State st, ReadOnlySpan<byte> s)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || !TryLong(s, "\"bu\":"u8, out long bu)) return;
        if (!st.OpenBuffs.TryGetValue((u, (int)bu), out int i)) return;
        var r = st.Buffs[i]; r.Fx = Ints(s, "\"fx\":["u8); st.Buffs[i] = r;
    }

    // An int array value after `key` (which ends with '['), null when absent / empty. Rare (buff effect ids only).
    private static int[]? Ints(ReadOnlySpan<byte> s, ReadOnlySpan<byte> key)
    {
        int i = s.IndexOf(key);
        if (i < 0) return null;
        i += key.Length;
        var list = new List<int>(4);
        while (i < s.Length && s[i] != (byte)']')
        {
            if (!Num(s, ref i, out double v) || double.IsNaN(v)) break;
            list.Add((int)v);
            if (s[i - 1] == (byte)']') break;
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static void BuffRemove(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"u\":"u8, out long u) || !TryLong(s, "\"bu\":"u8, out long bu)) return;
        var key = (u, (int)bu);
        DebuffEnd(st, key, t);                             // Events.cs
        MsBuffRemove(st, key, t);                          // Midnight.cs
        if (!st.OpenBuffs.TryGetValue(key, out int i)) return;
        var r = st.Buffs[i]; r.End = t; st.Buffs[i] = r;
        st.OpenBuffs.Remove(key);
    }

    // marker {slot, op: placed|moved|removed, p?:[x,y,z,facing]}
    private static void Marker(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"slot\":"u8, out long slot)) return;
        var m = new ReplayMarker { T = t, Digit = (int)slot, Removed = Str(s, "\"op\":\""u8).SequenceEqual("removed"u8) };
        if (!m.Removed)
        {
            int i = s.IndexOf("\"p\":["u8);
            if (i < 0) return;
            i += 5;
            if (!Num(s, ref i, out double x) || !Num(s, ref i, out _) || !Num(s, ref i, out double z)) return;
            m.X = (float)x; m.Z = (float)z;
        }
        st.Markers.Add(m);
    }

    // ── finish: arrays, wheels, events ────────────────────────────────────────────────────────────────────────────
    private static ReplayData Finish(State st)
    {
        var d = st.D;
        d.DurationMs = st.LastT;
        var ents = new ReplayEnt[st.Ents.Count];
        int k = 0;
        foreach (var b in st.Ents.Values)
        {
            var e = b.E;
            e.T = b.T.ToArray(); e.X = b.X.ToArray(); e.Y = b.Y.ToArray(); e.Z = b.Z.ToArray(); e.Yaw = b.Yaw.ToArray();
            if (b.CastT != null) { e.CastT = b.CastT.ToArray(); e.CastSkill = b.CastSkill!.ToArray(); }
            ents[k++] = e;
            d.ByUuid[e.Uuid] = e;
        }
        d.Ents = ents;
        var byBase = new Dictionary<int, List<ReplayEnt>>();
        foreach (var e in ents)
        {
            if (e.IsPlayer) continue;
            if (!byBase.TryGetValue(e.Base, out var l)) byBase[e.Base] = l = new List<ReplayEnt>();
            l.Add(e);
        }
        foreach (var kv in byBase) d.ByBase[kv.Key] = kv.Value.ToArray();
        d.Players = Array.FindAll(ents, e => e.IsPlayer);
        for (int i = 0; i < st.Buffs.Count; i++)
            if (st.Buffs[i].End == int.MaxValue) { var r = st.Buffs[i]; r.End = st.LastT; st.Buffs[i] = r; }
        st.Buffs.Sort((a, b) => a.Start.CompareTo(b.Start));
        d.Buffs = st.Buffs.ToArray();
        var perEnt = new Dictionary<long, List<ReplayBuff>>();
        foreach (var b in d.Buffs)
        {
            if (!d.ByUuid.ContainsKey(b.Target)) continue;
            if (!perEnt.TryGetValue(b.Target, out var l)) perEnt[b.Target] = l = new List<ReplayBuff>();
            l.Add(b);
        }
        foreach (var kv in perEnt) d.ByUuid[kv.Key].Buffs = kv.Value.ToArray();   // already sorted by Start
        d.Tips = st.Tips.ToArray();
        d.Markers = st.Markers.ToArray();
        FinishEvents(d, st);                               // Events.cs: debuffs + warnings
        FinishVitals(d, st);                               // Vitals.cs: HP, deaths, player casts, hits, NPCs / pets / zones
        FinishMidnight(d, st);                             // Midnight.cs: Midnight Sun rule buffs + casts
        FinishPolar(d, st);                                // Polar.cs: black hole hits, player classes
        d.Embers = st.Embers.ToArray();                    // Cavern.cs
        if (st.LocalX.Count > 0)
        {
            st.LocalX.Sort(); st.LocalZ.Sort();
            d.CenterX = st.LocalX[st.LocalX.Count / 2]; d.CenterZ = st.LocalZ[st.LocalZ.Count / 2];
        }
        BuildWheels(d);
        BuildEvents(d, st);
        MechanicCalloutTracker.PrepareReplay(d);           // phantom waves / kills (the live constants live there)
        return d;
    }
}
