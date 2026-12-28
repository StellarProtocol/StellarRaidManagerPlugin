using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// Darkfall (Mechanics/Polar/PolarNight.Darkfall.cs) part of --polar-check: the lights' life, stops and homecoming against the
// recorded positions / buffs, heads in them, lines of EVERY player, the same at the live scan rate, and hand-made frames.
internal static partial class Polar
{
    private static void DarkCheck(ReplayData d)
    {
        var lights = d.Of(PolarNight.DarkLight).OrderBy(e => e.SpawnT).ToArray();
        var casts = d.MsCasts.Where(c => c.Skill == PolarNight.CDark).Select(c => c.T).ToArray();
        int HomeAt(long u) => d.MsBuffs.Where(b => b.Id == PolarNight.BHome && b.Target == u).Select(b => b.Start).DefaultIfEmpty(int.MaxValue).First();
        // Recorded truth: no 0.3 m in the last second (and older than that), not home.
        bool Stands(ReplayEnt e, int t)
        {
            if (t < e.SpawnT + 1000 || t >= HomeAt(e.Uuid)) return false;
            e.TrySample(t, out float x, out _, out float z, out _);
            for (int i = 100; i <= 1000; i += 100) if (e.TrySample(t - i, out float a, out _, out float b, out _) && Far(a, b, x, z) >= 0.3f) return false;
            return true;
        }
        var lives = d.Players.ToDictionary(p => p.Uuid, p => new Living(d, p));
        int inside = 0, lines = 0, soon = 0, last = -1;
        var ends = new List<int>(); var order = new List<(int T, long U)>(); var stops = new SortedDictionary<long, List<string>>();
        foreach (var p in d.Players)
        {
            var src = new MsReplaySource(d) { ViewAs = p.Uuid };
            var pn = new PolarNight(); var f = new MsFrame(); var life = new Living(d, p); var was = new Dictionary<long, bool>(); var home = new HashSet<long>();
            for (int t = 0; t <= d.DurationMs; t += 100)
            {
                src.T = t; if (src.Jumped) pn.Reset();
                src.Fill(f); pn.Tick(f);
                bool up = life.At(t), lead = p == d.Players[0];
                var here = lights.Where(l => t >= l.SpawnT && t < l.DespawnT).ToArray();
                bool coming = here.Length == 0 && casts.Any(c => t >= c && t < c + 2600);
                string at = $"{T(t)} {p.Name}";
                var row = pn.Rows.FirstOrDefault(r => r.Key == "pn:dark");
                Expect(row != null == (here.Length > 0 || coming), $"{at}: darkfall row {row != null}, {here.Length} lights");
                Expect(pn.Cards.Any(c => c.Key == "pn:dark") == (coming && up), $"{at}: DARKFALL card");
                if (coming && up) soon++;
                if (lead) { if (here.Length == 0 && last > 0) ends.Add(t); last = here.Length; foreach (var kv in lives) kv.Value.At(t); }
                if (here.Length == 0) continue;
                Expect(pn.Lights.Count(l => l.Present) == here.Length, $"{at}: {pn.Lights.Count} lights in the rules");
                int still = 0;
                foreach (var l in pn.Lights)
                {
                    var e = d.Ent(l.Uuid)!;
                    bool sure = Enumerable.Range(-3, 7).Select(i => Stands(e, t + 100 * i)).Distinct().Count() == 1;   // 0.3 s around a change: either
                    if (sure) Expect(l.Still == Stands(e, t), $"{at}: light {l.Uuid} still {l.Still}, recorded {Stands(e, t)}");
                    Expect(l.Home == t >= HomeAt(l.Uuid), $"{at}: light {l.Uuid} home {l.Home}, recorded {HomeAt(l.Uuid)}");
                    if (l.Still) still++;
                    if (l.Home && home.Add(l.Uuid) && lead) order.Add((t, l.Uuid));
                    if (!lead) continue;
                    int n = lives.Count(kv => Alive(kv.Key, t) && Far(kv.Value.X, kv.Value.Z, l.X, l.Z) <= 5f);
                    Expect(n == l.Inside, $"{at}: {l.Inside} players in light {l.Uuid}, recorded {n}");
                    if (l.Still != was.GetValueOrDefault(l.Uuid))
                    {
                        was[l.Uuid] = l.Still;
                        if (!stops.TryGetValue(l.Uuid, out var s)) stops[l.Uuid] = s = new List<string>();
                        s.Add((l.Still ? "red " : "walks ") + T(t).Trim());
                    }
                }
                int done = here.Count(l => t >= HomeAt(l.Uuid));
                Expect(row!.Detail.Contains($"{done}/4 home") && row.Color == (still > 0 ? 3 : 0) && (still == 0 || row.Detail.StartsWith(still + " light")), $"{at}: row {row.Detail}, {still} still, {done} home");
                Expect(row.End == casts.Last(c => c <= t) + 33_000, $"{at}: row ends {row.End}");
                bool isIn = up && pn.Lights.Any(l => Far(life.X, life.Z, l.X, l.Z) <= 5f);
                if (isIn) inside++;
                var line = pn.Shapes.Where(s => s.Kind == MsShapeKind.Line && pn.Lights.Any(l => l.X == s.X2 && l.Z == s.Z2)).ToList();
                Expect(line.Count == (up && !isIn ? 1 : 0), $"{at}: {line.Count} lines to a light, up {up}, inside {isIn}");
                if (line.Count == 0) continue;
                lines++;
                float len = Far(life.X, life.Z, line[0].X2, line[0].Z2), min = pn.Lights.Min(l => Far(life.X, life.Z, l.X, l.Z));
                Expect(len <= min + 5.05f, $"{at}: line to a light {len:0.0} m away, nearest {min:0.0}");
            }
            bool Alive(long u, int t) => !d.Ent(u)!.DeadAt(t, out _) && lives[u].At(t);
        }
        foreach (var g in lights.GroupBy(l => l.SpawnT / 1000))
        {
            Console.WriteLine($"# darkfall: lights at {g.Min(l => l.SpawnT) / 1000f:0.00}, over {string.Join(", ", ends.Where(e => e >= g.First().SpawnT).Take(1).Select(e => T(e).Trim()))}");
            foreach (var l in g)
            {
                l.TrySample(l.SpawnT, out float x, out _, out float z, out _);
                Console.WriteLine($"    light ({x:0},{z:0}): {(stops.TryGetValue(l.Uuid, out var s) ? string.Join(", ", s) : "never red")}; home {T(HomeAt(l.Uuid)).Trim()}");
            }
        }
        Console.WriteLine($"# darkfall: living players {inside / 10f:0.0} s in a light, {lines / 10f:0.0} s with a line to one, DARKFALL card {soon / 10f:0.0} s (all players)");
        Expect(order.Select(o => o.U).SequenceEqual(lights.Where(l => HomeAt(l.Uuid) != int.MaxValue).OrderBy(l => l.SpawnT).ThenBy(l => HomeAt(l.Uuid)).Select(l => l.Uuid))
               || order.Zip(order.Skip(1)).All(z => HomeAt(z.First.U) <= HomeAt(z.Second.U)), "lights come home in the recorded order");
        if (d.Path.Contains("20261228_194707"))
        {
            Expect(lights.Length == 8 && lights.Take(4).All(l => Math.Abs(l.SpawnT - 216_350) <= 20) && lights.Skip(4).All(l => Math.Abs(l.SpawnT - 558_370) <= 20), "lights spawn at 216.35 and 558.37");
            Expect(ends.Count == 2 && Math.Abs(ends[0] - 241_500) <= 100 && Math.Abs(ends[1] - 574_600) <= 100, "ends at 241.5 and 574.6: " + string.Join(", ", ends));
        }
        ScanRate(d, lights, Stands);
        DarkCases();
    }

    // The live scan: about 5 reads a second, not evenly, now and then a hitch. A light that walks must never turn red, one that
    // stands must be red soon after its second is over (0.3 s around a change: either, as above).
    private static void ScanRate(ReplayData d, ReplayEnt[] lights, Func<ReplayEnt, int, bool> stands)
    {
        int falseRed = 0, late = 0, reads = 0;
        for (int seed = 1; seed <= 40; seed++)
        {
            var rnd = new Random(seed); var src = new MsReplaySource(d) { ViewAs = d.Local }; var pn = new PolarNight(); var f = new MsFrame();
            foreach (int from in lights.Select(l => l.SpawnT / 1000 * 1000 - 4000).Distinct())
            {
                pn.Reset(); int back = 0;
                for (int t = from + rnd.Next(200); t < from + 32_000; t += rnd.Next(20) == 0 ? rnd.Next(600, 1400) : rnd.Next(150, 260))
                {
                    src.T = t; src.Fill(f); pn.Tick(f); reads++;
                    foreach (var l in pn.Lights)
                    {
                        var e = d.Ent(l.Uuid)!;
                        if (!l.Present) continue;
                        if (l.Still && !Enumerable.Range(-3, 8).Any(i => stands(e, t - 100 * i))) { falseRed++; Console.WriteLine($"    red but walking: {T(t)} light {l.Uuid} ({l.X:0.0},{l.Z:0.0}) noted ({l.NoteX:0.0},{l.NoteZ:0.0}), last scan {t - back} ms ago, idle {l.Idle}"); }
                        if (!l.Still && !l.Home && Enumerable.Range(-3, 25).All(i => stands(e, t - 100 * i))) { late++; Console.WriteLine($"    not red yet: {T(t)} light {l.Uuid} ({l.X:0.0},{l.Z:0.0}), last scan {t - back} ms ago, idle {l.Idle}"); }
                    }
                    back = t;
                }
            }
        }
        Console.WriteLine($"# darkfall at ~5 uneven scans/s with 0.6-1.4 s hitches, 40 runs: {reads} scans, {falseRed} walking lights shown red, {late} standing lights not red 2.2 s after their second");
        Expect(falseRed == 0 && late == 0, "movement state at the live scan rate");
    }

    private static void DarkCases()
    {
        const long me = (1L << 16) | 640;
        var pn = new PolarNight(); var f = new MsFrame { Self = me };
        void Tick(long now, float x, float z, (float X, float Z)[] at, bool cast = false, bool dead = false, int stacks = 0, int home = 0, int others = 0, int bodies = 0, bool df = false, bool lit = false)
        {
            f.Clear(); f.Now = now; f.SelfHp = 300_000;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = PolarNight.Core, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, X = x, Z = z, Dead = dead });
            for (int i = 0; i < at.Length; i++)
            {
                f.Ents.Add(new MsEnt { Uuid = 200 + i, Base = PolarNight.DarkLight, HasPos = true, X = at[i].X, Z = at[i].Z });
                f.Buffs.Add(new MsBuff { Target = 200 + i, Id = PolarNight.BLight, Start = now });
                if (i < home) f.Buffs.Add(new MsBuff { Target = 200 + i, Id = PolarNight.BHome, Start = now });
            }
            for (int i = 0; i < others + bodies; i++)                 // in the first light
            {
                long u = ((long)(10 + i) << 16) | 640;
                f.Ents.Add(new MsEnt { Uuid = u, IsPlayer = true, HasPos = true, X = at[0].X + 1f, Z = at[0].Z });
                if (i >= others) f.Buffs.Add(new MsBuff { Target = u, Id = PolarNight.BCorrosion, Layer = 10, Start = now, Dur = 15_000 });
            }
            if (cast) f.Casts.Add(new MsCast { Caster = 10, Base = PolarNight.Caster, Skill = PolarNight.CDark, Tick = now });
            if (df) f.Buffs.Add(new MsBuff { Target = me, Id = PolarNight.BDarkfall, Layer = 1, Start = now });
            if (lit) f.Buffs.Add(new MsBuff { Target = me, Id = PolarNight.BInLight, Layer = 1, Start = now });
            if (stacks > 0) f.Buffs.Add(new MsBuff { Target = me, Id = PolarNight.BCorrosion, Layer = stacks, Start = now, Dur = 15_000 });
            pn.Tick(f);
        }
        string Out() => string.Join(" ; ", pn.Rows.Where(r => r.Key == "pn:dark").Select(r => $"{r.Label} | {r.Detail} | colour {r.Color} until {r.End}")
            .Concat(pn.Cards.Select(c => $"[{c.Headline} / {c.Line} until {c.End} colour {c.Color}{(c.Calm ? " calm" : "")}]"))
            .Append("map " + string.Join(",", pn.Shapes.Select(q => $"{q.Kind}{q.Color}{(q.Dashed ? "~" : "")}{q.Label}"))));
        void Case(string name, bool ok) { Console.WriteLine($"  {name,-26} {Out()}"); Expect(ok, name); }
        MsRow? Row() => pn.Rows.FirstOrDefault(r => r.Key == "pn:dark");
        MsShape Line() => pn.Shapes.FirstOrDefault(q => q.Kind == MsShapeKind.Line);
        var none = Array.Empty<(float, float)>();
        (float, float)[] four = { (-10, -10), (10, -10), (-10, 10), (10, 10) };

        Tick(1000, 4f, 1f, none, cast: true);
        Case("cast", Row() is { Color: 0, End: 3300 } && pn.Cards.Count == 1 && pn.Cards[0] is { Calm: true, Color: 0 } && Line() is { X2: 10f, Z2: 10f } && pn.Shapes.Count(s => s.Dashed && s.Kind == MsShapeKind.Circle) == 4);
        Tick(1100, 4f, 1f, none, dead: true);
        Case("cast, dead", pn.Cards.Count == 0 && Line().Kind != MsShapeKind.Line && Row() != null);
        Tick(3300, 4f, 1f, four, others: 2, bodies: 1);
        Case("lights, 2 in + a body", Row() is { Color: 0, End: 34_000 } && pn.Cards.Count == 0 && pn.Lights[0].Inside == 2 && Row()!.Detail == "0/4 home · 4 lights left");
        four[0] = (-10f, -14f); Tick(4250, 4f, 1f, four);
        Case("1 walks, 3 just stand", Row()?.Color == 0 && pn.Shapes.Count(s => s.Kind == MsShapeKind.Dart) == 1);
        for (long t = 4400; t <= 5000; t += 200) Tick(t, 4f, 1f, four);
        Case("3 without players", Row() is { Color: 3 } && Row()!.Detail == "3 lights have nobody · 0/4 home");
        four[0] = (-10f, -18f); four[1] = (6f, -10f); four[2] = (-10f, 6f); Tick(5200, 0f, -5f, four);
        Case("1 without players", Row()!.Detail == "1 light has nobody · 0/4 home" && Line() is { X2: 6f });
        four[1] = (0f, 0f); Tick(5400, -10f, 6f, four);
        Case("walks across the core", !pn.Lights.Any(l => l.Home) && Line().Kind != MsShapeKind.Line);
        four[0] = (-2f, -14f); four[1] = (-4f, 0f); Tick(5600, 4f, 1f, four);
        Case("line prefers the still one", Line() is { X2: 10f, Z2: 10f });
        four = new[] { (0f, 0f), (0f, 0f), (0f, 0f), (6f, 12f) }; Tick(6000, 1f, 1f, four, home: 3, stacks: 4);
        Case("last light", Row()!.Detail == "3/4 home · 1 light left" && Row()!.Color == 0 && pn.Shapes.Count(s => s.R == 5f && s.Color == PolarNight.CSoak) == 1 && Line().Kind != MsShapeKind.Line);
        Tick(6300, 1f, 1f, none);
        Case("over", Row() == null && pn.Shapes.Count == 0);
        pn.Reset(); Tick(1000, 4f, 1f, none, cast: true); Tick(5400, 4f, 1f, none);
        Case("lights never came", Row() == null && pn.Cards.Count == 0);
        pn.Reset(); Tick(1000, 4f, 1f, four);
        Case("cast not seen", Row() is { End: 0 } && Row()!.Detail.Contains("0/4"));

        // Dark Corrosion's "Get into a light": before the lights and beside them, never once they are gone.
        bool Get() => pn.Cards.Any(c => c.Key == "pn:cor:light");
        string Cor() => pn.Rows.FirstOrDefault(r => r.Key == "pn:cor")?.Detail ?? "";
        string outside = McText.L("rm.mech.pn.cor.outside");
        foreach (bool seen in new[] { true, false })         // the boss cast seen or missed: twice each, the second Darkfall starts clean
        {
            pn.Reset(); string how = seen ? "" : ", no cast";
            for (long t0 = 1000; t0 <= 101_000; t0 += 100_000)
            {
                Tick(t0, 0f, 0f, none, cast: seen, df: true, stacks: 4); Tick(t0 + 1500, 0f, 0f, none, df: true, stacks: 4);
                Case("before the lights" + how, Get() && Cor() == outside);
                Tick(t0 + 2500, 0f, 0f, four, df: true, stacks: 4);
                Case("beside the lights" + how, Get() && Cor() == outside);
                Tick(t0 + 9000, 0f, 0f, four, df: true, lit: true, stacks: 4); Tick(t0 + 10_500, 0f, 0f, four, df: true, stacks: 4);
                Case("left the light" + how, Get());
                Tick(t0 + 10_600, 0f, 0f, none, df: true, stacks: 4);
                Case("lights gone" + how, !Get() && Cor() != outside && Cor().Length > 0);
                Tick(t0 + 12_900, 0f, 0f, none, df: true, stacks: 4);
                Case("still gone" + how, !Get() && Cor() != outside);
                Tick(t0 + 13_000, 0f, 0f, none);
            }
        }
    }
}
