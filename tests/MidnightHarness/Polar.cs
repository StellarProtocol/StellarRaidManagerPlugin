using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// Polar Night (Mechanics/Polar) part of the harness: --polar plays a recording through the rules at 10 Hz for one player and
// prints the recorded Dark Corrosion layers next to the rows / cards; --polar-check runs the recording for EVERY player with
// independent expectations (straight from the recorded buffs) and then the cases no recording has (Dark Annihilation, core
// killed, dead viewer) on hand-made frames; the black holes are in Polar.Holes.cs. Exit code 1 on any mismatch.
internal static partial class Polar
{
    private static string T(long ms) => $"{ms / 1000,4}.{ms % 1000 / 100}";

    public static void Play(ReplayData d, long view)
    {
        long self = view != 0 ? view : d.Local;
        Console.WriteLine($"# view as {d.Ent(self)?.Name} ({self})");
        var src = new MsReplaySource(d) { ViewAs = view };
        var pn = new PolarNight(); var f = new MsFrame();
        int now = 0;
        pn.Log = s => Console.WriteLine($"{T(now)}   [MechPolar] {s}");
        var shown = new Dictionary<string, string>();
        var seen = new HashSet<string>();
        for (int t = 0; t <= d.DurationMs; t += 100)
        {
            now = t; src.T = t;
            if (src.Jumped) pn.Reset();
            src.Fill(f); pn.Tick(f);
            foreach (var b in d.MsBuffs)
                if (b.Id == PolarNight.BCorrosion && b.Target == self && b.Start > t - 100 && b.Start <= t)
                    Console.WriteLine($"{T(t)} REC  829721 layer {b.Layer}{(d.Ent(self)!.DeadAt(t, out _) ? " (dead)" : "")}");
            seen.Clear();
            foreach (var r in pn.Rows)
                Show("ROW  " + r.Key, $"{r.Label} | {r.Detail} | cells {r.Seg} colour {r.Color} outline {r.Outline}{(r.Right.Length > 0 ? " right " + r.Right : "")}", r.Start, r.End);
            foreach (var c in pn.Cards) Show("CARD " + c.Key, $"{c.Caption} / {c.Headline} / {c.Line}", c.Start, c.End);
            foreach (var k in shown.Keys.Where(k => !seen.Contains(k)).ToList()) { shown.Remove(k); Console.WriteLine($"{T(t)} {k} gone"); }

            void Show(string key, string text, long start, long end)
            {
                seen.Add(key);
                string sig = text + start;
                if (shown.TryGetValue(key, out var old) && old == sig) return;
                shown[key] = sig;
                Console.WriteLine($"{T(t)} {key} {text}{(end > start ? $"  [{(end - t) / 1000f:0.0}s]" : "")}");
            }
        }
    }

    private static int _bad;
    private static void Expect(bool ok, string what) { if (ok) return; if (_bad++ < 30) Console.WriteLine("MISMATCH " + what); }

    public static int Check(ReplayData d)
    {
        int rows = 0, gains = 0, cards = 0, active = 0, ticks = 0;
        var sw = new System.Diagnostics.Stopwatch(); long bytes = 0;
        int tail = 0; var lights = d.Of(PolarNight.DarkLight).ToArray();
        foreach (var p in d.Players)
        {
            var mine = d.MsBuffs.Where(b => b.Target == p.Uuid).ToArray();
            var src = new MsReplaySource(d) { ViewAs = p.Uuid };
            var pn = new PolarNight(); var f = new MsFrame();
            int prev = 0; long lit = 0, df = 0; string lastRow = "";
            for (int t = 0; t <= d.DurationMs; t += 100)
            {
                src.T = t; if (src.Jumped) pn.Reset();
                src.Fill(f);
                long b0 = GC.GetAllocatedBytesForCurrentThread();
                sw.Start(); pn.Tick(f); sw.Stop();
                bytes += GC.GetAllocatedBytesForCurrentThread() - b0; ticks++;
                bool here = t >= p.SpawnT && t < p.DespawnT && !p.DeadAt(t, out _);
                bool Has(int id) => mine.Any(b => b.Id == id && b.Start <= t && t < b.End);
                bool boss = pn.Active; if (boss && p == d.Players[0]) active++;
                var cor = mine.LastOrDefault(b => b.Id == PolarNight.BCorrosion && b.Start <= t && t < b.End);
                int n = here && boss ? cor.Layer : 0;
                if (n > prev) gains++;
                prev = n;
                if (!here || !boss || !Has(PolarNight.BDarkfall)) df = 0; else if (df == 0) df = t;
                if (here && boss && Has(PolarNight.BInLight)) lit = t;
                // This Darkfall's lights have come and gone (recorded entities): no light to get into any more.
                bool gone = df != 0 && lights.Any(l => l.DespawnT <= t && l.DespawnT > df) && !lights.Any(l => t >= l.SpawnT && t < l.DespawnT);
                bool outside = df != 0 && !gone && t - Math.Max(df, lit) > 1200;
                if (gone && n is > 0 and < 10) tail++;
                bool on = n is > 0 and < 10 && t < cor.Create + 15_000;
                var row = pn.Rows.FirstOrDefault(r => r.Key == "pn:cor");
                string at = $"{T(t)} {p.Name}";
                Expect(row != null == on, $"{at}: row {(row != null)} expected {on} (layer {n})");
                if (row != null)
                {
                    if (row.Label != lastRow) { rows++; lastRow = row.Label; }
                    Expect(row.Seg == n && row.Label.EndsWith($" {n}/10"), $"{at}: {row.Label} cells {row.Seg}, recorded {n}");
                    Expect(row.End == cor.Create + 15_000, $"{at}: ends {row.End}, gain created {cor.Create}");
                    bool red = outside || n >= 6;
                    Expect((row.Color == 3) == red && (row.Outline == 3) == red, $"{at}: red look");
                    bool moon = d.FindBase(PolarNight.LightMoon, t) != null;
                    string want = McText.L("rm.mech.pn.cor." + (outside ? "outside" : moon ? "moon" : n >= 6 ? "kill" : "gone"));
                    Expect(row.Detail == want, $"{at}: detail {row.Detail}, expected {want}");
                }
                bool light = on && outside && n >= 3, kill = on && !light && n >= 6 && t - cor.Create < 3000 && !pn.Cards.Any(c => c.Key == "pn:light");
                Expect(pn.Cards.Any(c => c.Key == "pn:cor:light") == light, $"{at}: light card");
                Expect(pn.Cards.Any(c => c.Key == "pn:cor:kill") == kill, $"{at}: kill card");
                if (light || kill) cards++;
                Expect(pn.Shapes.All(s => s.Kind is not (MsShapeKind.Circle or MsShapeKind.Text) || pn.Holes.Any(h => h.X == s.X && h.Z == s.Z) || pn.Moons.Any(m => m.X == s.X && m.Z == s.Z) || (pn.Swords.Count > 0 && s.R == 2.2f) || pn.Rows.Any(r => r.Key is "pn:crash" or "pn:dark")), $"{at}: map mark without Dark Annihilation / black hole / moon");
            }
        }
        Console.WriteLine($"# {d.Players.Length} players: rules active {active / 10f:0.0} s, {gains} stack gains, {rows} row texts, {cards / 10f:0.0} s of cards, {tail / 10f:0.0} s with stacks under Darkfall after its lights are gone (no 'Get into a light')");
        Console.WriteLine($"# rules: {sw.Elapsed.TotalMilliseconds * 1000 / ticks:0.0} us and {(double)bytes / ticks:0.0} bytes per tick");
        Synthetic();
        HoleCheck(d);                                        // Polar.Holes.cs
        MoonCheck(d);                                        // Polar.Moons.cs
        SwordCheck(d);                                       // Polar.Swords.cs
        CrashCheck(d);                                       // Polar.Crash.cs
        DarkCheck(d);                                        // Polar.Darkfall.cs
        Console.WriteLine(_bad == 0 ? "# polar check OK" : $"# polar check FAILED: {_bad} mismatches");
        return _bad == 0 ? 0 : 1;
    }

    // Dark Annihilation etc.: not in any recording → hand-made frames.
    private static void Synthetic()
    {
        const long me = 1L << 16, ally = 2L << 16;
        var pn = new PolarNight(); var f = new MsFrame { Self = me, Name = u => u == ally ? "Player A" : "Me" };
        void Tick(long now, long holder, float allyX, int core = PolarNight.Core, bool coreDead = false, bool meDead = false, long start = 1000)
        {
            f.Clear(); f.Now = now;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = core, Dead = coreDead, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = 10, Base = PolarNight.Caster, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, Dead = meDead });
            f.Ents.Add(new MsEnt { Uuid = ally, IsPlayer = true, HasPos = true, X = allyX });
            f.Buffs.Add(new MsBuff { Target = holder, Id = PolarNight.BAnnihilation, Layer = 1, Start = start, Dur = 5000 });
            pn.Tick(f);
        }
        string Out() => string.Join(" ; ", pn.Rows.Select(r => $"{r.Label} | {r.Detail} | outline {r.Outline} until {r.End}")
            .Concat(pn.Cards.Select(c => $"[{c.Headline} / {c.Line} until {c.End}]")).Append($"rings {pn.Shapes.Count}"));
        void Case(string name, bool ok) { Console.WriteLine($"  {name,-26} {Out()}"); Expect(ok, name); }

        Tick(1800, me, 20f);
        Case("on me", pn.Rows.Count == 1 && pn.Rows[0].Outline == 3 && pn.Rows[0].Seg == -1 && pn.Cards.Count == 1
             && pn.Cards[0].End == 6000 && pn.Shapes.Count == 1);
        Tick(1900, ally, 4.9f);
        Case("ally 4.9 m", pn.Rows.Count == 0 && pn.Cards.Count == 1 && pn.Cards[0].Headline.Contains("Player A") && pn.Shapes.Count == 1);
        Tick(2000, ally, 5.1f);
        Case("ally 5.1 m", pn.Rows.Count == 0 && pn.Cards.Count == 0 && pn.Shapes.Count == 1);
        Tick(2100, ally, 4f, meDead: true);
        Case("viewer dead", pn.Rows.Count == 0 && pn.Cards.Count == 0);
        Tick(6100, me, 4f);
        Case("5 s over", pn.Rows.Count == 0 && pn.Cards.Count == 0 && pn.Shapes.Count == 0);
        foreach (int c in new[] { PolarNight.CoreB, PolarNight.CoreC }) { Tick(2200, me, 20f, core: c); Case("core " + c, pn.Rows.Count == 1); }
        Tick(2300, me, 20f, core: 1);
        Case("caster only", pn.Active && pn.Rows.Count == 1);
        Tick(2400, me, 20f, coreDead: true);
        Case("core killed", !pn.Active && pn.Rows.Count == 0 && pn.Cards.Count == 0 && pn.Shapes.Count == 0);
        Tick(7000, me, 20f, start: 0); Tick(9000, me, 20f, start: 0);
        Case("no server start", pn.Rows.Count == 1 && pn.Rows[0].End == 12_000);
    }
}
