using System;
using System.Buffers.Text;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Replay loader — the derived timelines (Rune Wheel runs, event ticks) and the tiny field readers over our own
// compact JSON. Split from MechReplayLoader.cs (500-LoC cap); same worker thread, same rules (no string per line).
internal static partial class MechReplayLoader
{
    // Rune Wheel runs: start = tip 1008011 (or a target-rune buff on its own); success = the next 1008013 tip within 180 s;
    // end = success + 2 s ("ALIGNED" shown, as live), else the target-rune buff's end, capped at 180 s.
    private static void BuildWheels(ReplayData d)
    {
        var list = new List<ReplayWheel>();
        var starts = new List<int>();
        foreach (var tp in d.Tips) if (tp.Id == TipWheel) starts.Add(tp.T);
        foreach (var b in d.Buffs)
        {
            if (b.Id != 829506 && b.Id != 829509) continue;
            bool covered = false;
            foreach (int s0 in starts) if (b.Start >= s0 - 3000 && b.Start <= s0 + 60_000) { covered = true; break; }
            if (!covered) starts.Add(b.Start);
        }
        starts.Sort();
        foreach (int s0 in starts)
        {
            int success = 0;
            foreach (var tp in d.Tips) if (tp.Id == TipWheelDone && tp.T > s0 && tp.T <= s0 + 180_000) { success = tp.T; break; }
            int end = s0 + 180_000, rune = 0, runeT = 0;
            foreach (var b in d.Buffs)
                if ((b.Id == 829506 || b.Id == 829509) && b.Start >= s0 - 3000 && b.Start <= s0 + 60_000)
                {
                    rune = b.Id == 829506 ? 1 : 4; runeT = b.Start;
                    if (success == 0) end = Math.Min(end, b.End);
                    break;
                }
            if (success > 0) end = success + 2000;
            if (list.Count > 0 && s0 < list[^1].End) continue;   // a second start inside a run = the same run
            list.Add(new ReplayWheel { Start = s0, Success = success, End = Math.Min(end, d.DurationMs), Rune = rune, RuneT = runeT });
        }
        d.Wheels = list.ToArray();
    }

    // Ticks: each wheel start; Phantom Ring = waves of lockout 829435 applications (a gap > 10 s starts a new ring);
    // Pacman = its fan warns (a gap > 6 s starts a new cast); + the Midnight Sun mechanics (MechReplayLoader.Midnight.cs).
    private static void BuildEvents(ReplayData d, State st)
    {
        var ev = new List<ReplayEvent>();
        int n = 0;
        foreach (var w in d.Wheels) ev.Add(new ReplayEvent { T = w.Start, Kind = ReplayData.EvWheel, N = ++n });
        n = 0; int last = int.MinValue / 2;
        foreach (var b in d.Buffs)
        {
            if (b.Id != 829435) continue;
            if (b.Start - last > 10_000) ev.Add(new ReplayEvent { T = b.Start, Kind = ReplayData.EvRing, N = ++n });
            last = b.Start;
        }
        st.PacWarns.Sort();
        n = 0; last = int.MinValue / 2;
        foreach (int t in st.PacWarns)
        {
            if (t - last > 6000) ev.Add(new ReplayEvent { T = t, Kind = ReplayData.EvPacman, N = ++n });
            last = t;
        }
        BuildMidnightEvents(d, ev);                            // Midnight.cs: Vortex / Judgment / Phantoms / … (none elsewhere)
        ev.Sort((a, b) => a.T.CompareTo(b.T));
        d.Events = ev.ToArray();
    }

    // ── tiny field readers over our own compact JSON ──────────────────────────────────────────────────────────────
    private static bool TryLong(ReadOnlySpan<byte> s, ReadOnlySpan<byte> key, out long v)
    {
        v = 0;
        int i = s.IndexOf(key);
        return i >= 0 && Utf8Parser.TryParse(s.Slice(i + key.Length), out v, out _);
    }

    // The bytes of a string value after `key` (which ends with the opening quote), up to the closing quote.
    private static ReadOnlySpan<byte> Str(ReadOnlySpan<byte> s, ReadOnlySpan<byte> key)
    {
        int i = s.IndexOf(key);
        if (i < 0) return default;
        var rest = s.Slice(i + key.Length);
        int q = rest.IndexOf((byte)'"');
        return q < 0 ? default : rest.Slice(0, q);
    }

    // A number (or null → NaN) at s[i]; skips one following ',' / ']' so calls chain through an array.
    private static bool Num(ReadOnlySpan<byte> s, ref int i, out double v)
    {
        v = double.NaN;
        if (i >= s.Length) return false;
        if (s[i] == (byte)'n') { i += 4; }
        else
        {
            if (!Utf8Parser.TryParse(s.Slice(i), out v, out int used)) return false;
            i += used;
        }
        if (i < s.Length && (s[i] == (byte)',' || s[i] == (byte)']')) i++;
        return true;
    }
}
