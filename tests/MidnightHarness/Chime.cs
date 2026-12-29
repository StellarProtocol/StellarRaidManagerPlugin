using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// Card chimes. --chimes plays a recording through the rules at the live scan rate (200 ms) and counts the chimes of the shipped
// logic (Mechanics/CardChime.cs) and of the logic before it, and checks every new chime against the slots on its own.
// --chime-check = hand-made sequences (no recording needed). Exit code 1 on any mismatch.
internal static class Chime
{
    private static int _bad;
    private static void Expect(bool ok, string what) { Console.WriteLine($"  {(ok ? "ok      " : "MISMATCH")} {what}"); if (!ok) _bad++; }
    private static string T(long ms) => $"{ms / 60000}:{ms / 1000 % 60:00}.{ms % 1000 / 100}";

    public static int Play(ReplayData d, long view)
    {
        bool barren = d.Scene == 6615;
        long self = view != 0 ? view : d.Local;
        var src = new MsReplaySource(d) { ViewAs = view };
        var bsrc = barren ? new BarrenSource(d, self) : null;
        var ms = new MidnightSun(); var pn = new PolarNight(); var bc = new BarrenCourtyard();
        var f = new MsFrame();
        var chime = new CardChime();
        string? old0 = null, old1 = null;
        var requests = new List<long>();
        var chimes = new List<(long T, string Key)>();
        var slots = new List<(long T, string? A, string? B)>();
        for (int t = 0; t <= d.DurationMs; t += 200)
        {
            List<MsCard> cards; bool fight;
            if (bsrc != null) { bsrc.Fill(t); bc.Tick(bsrc.F, bsrc.In); cards = bc.Cards; fight = bc.Active; }
            else
            {
                src.T = t; if (src.Jumped) { ms.Reset(); pn.Reset(); }
                src.Fill(f); ms.Tick(f); pn.Tick(f);
                cards = pn.Cards.Count > 0 ? pn.Cards : ms.Cards; fight = ms.Active || pn.Active;
            }
            string? a = cards.Count > 0 ? cards[0].Key : null, b = cards.Count > 1 ? cards[1].Key : null;
            if (a != null && a != old0) requests.Add(t);       // before: "fresh" per slot
            if (b != null && b != old1) requests.Add(t);
            old0 = a; old1 = b;
            slots.Add((t, a, b));
            chime.Observe(t, fight, a, b);
            if (chime.Take(t) is { } key) chimes.Add((t, key));
        }
        var before = OldPlayer(requests);
        Console.WriteLine($"# chimes as {d.Ent(self)?.Name}: before {before.Count} ({requests.Count} requests), now {chimes.Count}");
        Console.WriteLine("before: " + string.Join(" ", before.Select(T)));
        Console.WriteLine("now:    " + string.Join("  ", chimes.Select(c => $"{T(c.T)} {c.Key}")));
        foreach (var g in chimes.GroupBy(c => c.Key).OrderBy(g => g.Key)) Console.WriteLine($"  {g.Key,-14} {g.Count()}");

        // Every chime: its card is up and was in neither slot for 4 s; 1.5 s apart. Every new card without one: inside the gap.
        bool Up((long T, string? A, string? B) s, string k) => s.A == k || s.B == k;
        bool Fresh(long t, string k) => !slots.Any(s => s.T < t && s.T > t - 4000 && Up(s, k));
        Expect(chimes.All(c => Fresh(c.T, c.Key) && slots.Any(s => s.T == c.T && Up(s, c.Key))), "every chime is for a card that was in neither slot for 4 s");
        Expect(chimes.Zip(chimes.Skip(1), (x, y) => y.T - x.T).All(g => g >= 1500), "chimes are 1.5 s apart or more");
        var dropped = slots.SelectMany(s => new[] { (s.T, K: s.A), (s.T, K: s.B) }).Where(s => s.K != null && Fresh(s.T, s.K)
                           && !chimes.Contains((s.T, s.K))).Select(s => $"{T(s.T)} {s.K}");
        Console.WriteLine("new cards without their own chime (inside the 1.5 s gap): " + string.Join("  ", dropped));
        var silent = slots.SelectMany(s => new[] { (s.T, K: s.A), (s.T, K: s.B) }).Where(s => s.K != null && Fresh(s.T, s.K)
                          && !chimes.Any(c => c.T <= s.T && c.T > s.T - 1500)).Select(s => $"{T(s.T)} {s.K}").ToList();
        Expect(silent.Count == 0, "every new card has a chime at most 1.5 s before it " + string.Join(", ", silent));
        return _bad == 0 ? 0 : 1;
    }

    // MechAudioPlayer before the change: one request waits in the slot, one more is held by the thread until the 1 s gap is over.
    private static List<long> OldPlayer(List<long> requests)
    {
        const int gap = 1000, length = 340;
        var played = new List<long>();
        long free = 0, start = -gap; bool pending = false, held = false; int i = 0;
        long end = requests.Count > 0 ? requests[^1] + 10_000 : 0;
        for (long t = 0; t <= end; t += 10)
        {
            for (; i < requests.Count && requests[i] <= t; i++)
            {
                if (!pending && !held && t >= free) held = true;   // the idle thread takes it at once
                else pending = true;
            }
            if (!held && pending && t >= free) { held = true; pending = false; }
            if (held && t - start >= gap) { played.Add(t); start = t; free = t + length; held = false; }
        }
        return played;
    }

    // A script "time:slot0,slot1" → the slots hold that until the next entry; polled every 200 ms (the live scan).
    private static List<string> Run(string script, long until, bool fight = true, CardChime? c = null)
    {
        c ??= new CardChime();
        var steps = script.Split(' ').Select(s => (T: long.Parse(s.Split(':')[0]), K: s.Split(':')[1].Split(','))).ToArray();
        var got = new List<string>();
        for (long t = steps[0].T; t <= until; t += 200)
        {
            var k = steps.Last(s => s.T <= t).K;
            c.Observe(t, fight, k[0] == "" ? null : k[0], k.Length > 1 ? k[1] : null);
            for (int slot = 0; slot < 2; slot++)               // the HUD asks per slot: only the first ask may chime
                if (c.Take(t) is { } key) got.Add($"{t}:{key}{(slot > 0 ? "(second ask)" : "")}");
        }
        return got;
    }

    public static int Check()
    {
        void Case(string name, List<string> got, string want) =>
            Expect(string.Join(" ", got) == want, $"{name}: [{string.Join(" ", got)}]{(string.Join(" ", got) == want ? "" : $" expected [{want}]")}");

        // Log 12-28 22:19:43: DEVOUR up, NEAR/FAR comes in above it and goes again.
        Case("card above comes and goes", Run("0:dev 2000:near,dev 6000:dev", 9000), "0:dev 2000:near");
        Case("flicker", Run("0:a 1000: 1200:a 3000: 3600:a", 9000), "0:a");
        Case("gone for 4 s", Run("0:a 3000: 6800:", 6800), "0:a");
        Case("back after 4 s", Run("0:a 3000: 6800:a", 9000), "0:a 6800:a");
        Case("back just before 4 s", Run("0:a 3000: 6600:a", 9000), "0:a");
        Case("pushed out by two others", Run("0:a 2000:b,c 5000:a", 9000), "0:a 2000:b");
        Case("up longer than 4 s", Run("0:a 20000:b,a 22000:a", 30000), "0:a 20000:b");
        Case("two together", Run("0:a,b", 5000), "0:a");
        Case("second within 1.5 s: dropped, not late", Run("0:a 1400:b,a", 9000), "0:a");
        Case("second after 1.5 s", Run("0:a 1600:b,a", 9000), "0:a 1600:b");
        Case("swap places every scan", Run(string.Join(" ", Enumerable.Range(0, 40).Select(i => $"{i * 200}:{(i % 2 == 0 ? "a,b" : "b,a")}")), 9000), "0:a");

        var c = new CardChime();
        Run("0:a", 1000, c: c); c.Reset();
        Case("after Reset (scene / replay)", Run("1200:a", 3000, c: c), "1200:a");
        c = new CardChime();
        Run("0:a", 1000, c: c); Run("1200:", 2800, fight: false, c: c);
        Case("new pull 2 s later", Run("3000:a", 4000, c: c), "3000:a");
        c = new CardChime();
        Run("0:a", 1000, c: c); Run("1200:", 1400, fight: false, c: c);
        Case("boss missed for two scans", Run("1600:a", 4000, c: c), "");

        // The HUD not drawing (menu open): the chime waits for the first draw; a card that was already heard stays silent.
        c = new CardChime();
        for (long t = 0; t <= 9000; t += 200) c.Observe(t, true, "a", null);
        Expect(c.Take(9000) == "a", "first drawn after 9 s behind a menu: chimes then");
        for (long t = 9200; t <= 20000; t += 200) c.Observe(t, true, "a", null);
        Expect(c.Take(20000) == null, "behind a menu for 11 s after its chime: silent");

        // Bounded keys + no allocation.
        c = new CardChime();
        var keys = Enumerable.Range(0, 100).Select(i => "k" + i).ToArray();
        for (int i = 0; i < 100; i++) { c.Observe(i * 200, true, "stay", keys[i]); c.Take(i * 200); }
        c.Observe(20_000, true, "stay", null);
        Expect(c.Take(20_000) == null, "100 other keys do not push out a card that is up");
        long b0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) { long t = 21_000 + i * 200; c.Observe(t, true, keys[i / 30 % 100], keys[i / 7 % 100]); c.Take(t); c.Take(t); }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - b0;
        Expect(bytes == 0, $"10000 polls allocate {bytes} bytes");
        Console.WriteLine(_bad == 0 ? "# chime check OK" : $"# chime check FAILED: {_bad} mismatches");
        return _bad == 0 ? 0 : 1;
    }
}
