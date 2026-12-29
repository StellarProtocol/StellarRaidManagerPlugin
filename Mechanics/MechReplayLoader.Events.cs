using System;
using System.Buffers.Text;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Replay loader — the replay part 2 events: monster-sourced buffs ("Debuff effects", Plugin.MechanicReplay.Debuffs.cs)
// and ground warnings ("Warnings", Plugin.MechanicReplay.Warnings.cs). Same worker thread, same rules as MechReplayLoader.cs:
// bytes in place, numbers through Utf8Parser, no string per line; everything lands in compact struct arrays.
// Tips ("Announcements") need nothing new: ReplayData.Tips already holds every `tip {id}`.
internal static partial class MechReplayLoader
{
    // Rune Wheel ring buffs: Runes.cs already plays their glyph effects on the ring models — never twice (explicit, Rule 12).
    private static readonly HashSet<int> DebuffSkip = new()
    {
        829502, 829503, 829504, 829513, 829514, 829515, 829521, 829522, 829523,
    };

    // buff_add {u, bu, id, fire, layer, dur, create} (+ the line's srv): kept when the SOURCE is a MONSTER (EEntityType 1 — a
    // mechanic, not a player's own buff) and the target a player / monster. NOT dummies (11): in the 12-16 raid file they are
    // players' skill objects (buff 44701 "镰车伤害" scythe-cart damage ×5297, 2207141 "双重旋律治疗" Double Melody heal ×4305 —
    // their fire uuids are dummies), i.e. player buffs. Player Resonance / talent summons are monsters too: Debuffs.cs drops their
    // buffs on the game thread (MonsterTable.DefaultCamp 999 needs the game's table).
    // End = its own remaining duration when it has one (dur − (srv − create): the recorder may see a buff long after it was
    // made, e.g. when the target walks into its 80 m), else open until a remove / despawn / scene change / end of file.
    // MECHANIC DUMMIES (2026-12-21, Plugin.MechanicReplay.Dummies.cs): a buff ON a dummy is kept too when its source is not a
    // player — a monster, a dummy (often the dummy itself) or unknown (fire 0): the Midnight Sun pillars 829620, domain 829633,
    // yellow circles 829644, strike circles 829653, orbs 829612 / 829618 carry their whole look as buff effects. Whether the
    // dummy itself is player-owned (ent_spawn "own") is decided on the game thread; the two known player skill-object buffs
    // are dropped here already (explicit, Rule 12).
    private static readonly HashSet<int> PlayerDummyBuffs = new() { 44701, 2207141 };   // scythe cart, Double Melody heal

    private static void DebuffAdd(State st, ReadOnlySpan<byte> s, int t, long u, int bu, int id)
    {
        var key = (u, bu);
        if (st.OpenDebuffs.TryGetValue(key, out int old)) { Close(st, old, t); st.OpenDebuffs.Remove(key); }
        if (DebuffSkip.Contains(id)) return;
        TryLong(s, "\"fire\":"u8, out long fire);
        long ft = (fire >> 6) & 31, ut = (u >> 6) & 31;            // EEntityType: 1 monster, 10 player, 11 dummy
        if (ut == 11) { if ((fire != 0 && ft != 1 && ft != 11) || PlayerDummyBuffs.Contains(id)) return; }
        else if (fire == 0 || ft != 1 || (ut != 1 && ut != 10)) return;
        int end = int.MaxValue;
        if (TryLong(s, "\"dur\":"u8, out long dur) && dur > 0)
        {
            if (TryLong(s, "\"srv\":"u8, out long srv) && TryLong(s, "\"create\":"u8, out long create) && create > 0)
                dur -= Math.Max(0L, srv - create);
            if (dur <= 0) return;                                     // already over when the recorder saw it
            end = (int)Math.Min(int.MaxValue, t + dur);
        }
        st.OpenDebuffs[key] = st.Debuffs.Count;
        st.Debuffs.Add(new ReplayDebuff { Target = u, Fire = fire, Id = id, Start = t, End = end, Tgt = Longs(s, "\"tgt\":["u8) });
    }

    // buff_change {u, bu, id, …, tgt?}: only a changed TARGET LIST matters to the replay (link lines). The open debuff is
    // closed here and continues as a new record carrying the new list (same id / fire / planned end). Rare: a few per link buff.
    private static void DebuffTargets(State st, ReadOnlySpan<byte> s, int t)
    {
        if (s.IndexOf("\"tgt\":["u8) < 0) return;
        if (!TryLong(s, "\"u\":"u8, out long u) || !TryLong(s, "\"bu\":"u8, out long bu)) return;
        var key = (u, (int)bu);
        if (!st.OpenDebuffs.TryGetValue(key, out int i)) return;
        var r = st.Debuffs[i];
        var tgt = Longs(s, "\"tgt\":["u8);
        if (r.Start == t) { r.Tgt = tgt; st.Debuffs[i] = r; return; }   // same tick as its add: just replace
        int plannedEnd = r.End;
        Close(st, i, t);
        st.OpenDebuffs[key] = st.Debuffs.Count;
        st.Debuffs.Add(new ReplayDebuff { Target = r.Target, Fire = r.Fire, Id = r.Id, Start = t, End = plannedEnd, Tgt = tgt });
    }

    // An int64 array value after the key (which ends with '['), exact (Utf8Parser long, not double); null when absent / empty.
    private static long[]? Longs(ReadOnlySpan<byte> s, ReadOnlySpan<byte> key)
    {
        int i = s.IndexOf(key);
        if (i < 0) return null;
        i += key.Length;
        List<long>? list = null;
        while (i < s.Length && s[i] != (byte)']')
        {
            if (!Utf8Parser.TryParse(s.Slice(i), out long v, out int used)) break;
            (list ??= new List<long>(4)).Add(v);
            i += used;
            if (i < s.Length && s[i] == (byte)',') i++;
        }
        return list?.ToArray();
    }

    private static void DebuffEnd(State st, (long, int) key, int t)
    {
        if (!st.OpenDebuffs.TryGetValue(key, out int i)) return;
        Close(st, i, t);
        st.OpenDebuffs.Remove(key);
    }

    // The target despawned (or the scene changed): its open debuffs end here.
    private static void DebuffsEndFor(State st, long u, int t)
    {
        st.Gone.Clear();
        foreach (var kv in st.OpenDebuffs) if (kv.Key.Item1 == u) { Close(st, kv.Value, t); st.Gone.Add(kv.Key); }
        foreach (var k in st.Gone) st.OpenDebuffs.Remove(k);
    }

    private static void Close(State st, int i, int t)
    {
        var r = st.Debuffs[i];
        if (t < r.End) { r.End = t; st.Debuffs[i] = r; }
    }

    // warn {show, host, dur, shape:[type, circle, line, sector, num], fixRot, scale:[x,y,z], offset:[x,y,z], pos:[x,y,z], yaw}
    // Older captures without scale (pre 2026-11-24) cannot be sized → skipped.
    private static void Warn(State st, ReadOnlySpan<byte> s, int t)
    {
        if (!TryLong(s, "\"show\":"u8, out long show)) return;
        if (!Vec(s, "\"scale\":["u8, out float sx, out _, out float sz) || !(sx > 0f) || !(sz > 0f)) return;
        var w = new ReplayWarn { T = t, Show = show, Type = 255, ScaleX = sx, ScaleZ = sz };
        if (TryLong(s, "\"host\":"u8, out long host)) w.Host = host;
        if (TryLong(s, "\"cat\":"u8, out long cat)) w.Cat = (int)cat;
        w.DurMs = TryNum(s, "\"dur\":"u8, out double dur) && dur > 0 ? (int)Math.Min(60_000, dur * 1000) : 2000;
        int i = s.IndexOf("\"shape\":["u8);
        if (i >= 0)
        {
            i += 9;
            if (Num(s, ref i, out double type) && Num(s, ref i, out double circle) && Num(s, ref i, out double line) && Num(s, ref i, out double sector))
            {
                w.Type = type is >= 0 and < 255 ? (byte)type : (byte)255;
                w.Sector = double.IsNaN(sector) ? 1f : (float)Math.Clamp(sector, 0.01, 1.0);
                w.Circle = double.IsNaN(circle) ? 0f : (float)circle;
                w.Line = double.IsNaN(line) ? 0f : (float)line;
                if (Num(s, ref i, out double num) && num is >= 1 and <= 12) w.Num = (byte)num;   // SectorNum (≤ 12 _WarmingFlag slots)
            }
        }
        w.FixRot = TryLong(s, "\"fixRot\":"u8, out long fix) && fix == 1;
        if (TryLong(s, "\"wcount\":"u8, out long wc) && wc is >= 1 and <= 50) w.Count = (byte)wc;
        if (Vec(s, "\"offset\":["u8, out float ox, out float oy, out float oz)) { w.OffX = ox; w.OffY = oy; w.OffZ = oz; }
        if (Vec(s, "\"pos\":["u8, out float px, out float py, out float pz))
        {
            w.HasPos = true; w.PX = px; w.PY = py; w.PZ = pz;
            w.Yaw = TryNum(s, "\"yaw\":"u8, out double yaw) && !double.IsNaN(yaw) ? (float)yaw : float.NaN;
        }
        st.Warns.Add(w);
    }

    private static void FinishEvents(ReplayData d, State st)
    {
        for (int i = 0; i < st.Debuffs.Count; i++)
            if (st.Debuffs[i].End == int.MaxValue) { var r = st.Debuffs[i]; r.End = st.LastT; st.Debuffs[i] = r; }
        st.Debuffs.Sort((a, b) => a.Start.CompareTo(b.Start));
        d.Debuffs = st.Debuffs.ToArray();
        st.Warns.Sort((a, b) => a.T.CompareTo(b.T));
        d.Warns = st.Warns.ToArray();
        foreach (var w in d.Warns) if (w.DurMs > d.WarnMaxMs) d.WarnMaxMs = w.DurMs;
    }

    // A number after `key` (null → NaN). False when the key is absent.
    private static bool TryNum(ReadOnlySpan<byte> s, ReadOnlySpan<byte> key, out double v)
    {
        v = double.NaN;
        int i = s.IndexOf(key);
        if (i < 0) return false;
        i += key.Length;
        return Num(s, ref i, out v);
    }

    // [x, y, z] after `key` (which ends with '['). False when absent or any part is not a number.
    private static bool Vec(ReadOnlySpan<byte> s, ReadOnlySpan<byte> key, out float x, out float y, out float z)
    {
        x = y = z = 0f;
        int i = s.IndexOf(key);
        if (i < 0) return false;
        i += key.Length;
        if (!Num(s, ref i, out double a) || !Num(s, ref i, out double b) || !Num(s, ref i, out double c)) return false;
        if (double.IsNaN(a) || double.IsNaN(b) || double.IsNaN(c)) return false;
        x = (float)a; y = (float)b; z = (float)c;
        return true;
    }
}
