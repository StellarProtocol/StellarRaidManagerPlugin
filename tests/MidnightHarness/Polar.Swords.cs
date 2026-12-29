using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// Twin Swords (Mechanics/Polar/PolarNight.Swords.cs) part of --polar-check: casts, hits and final directions against the facts
// read by hand from mechrec_13031_20261228_194707_replay, every recorded hit against the fan on the map, target + cards of
// EVERY player against the recorded positions, and hand-made frames.
internal static partial class Polar
{
    private static void SwordCheck(ReplayData d)
    {
        var hits = RawHits(d.Path, PolarNight.CSword);
        var casts = d.MsCasts.Where(c => c.Skill == PolarNight.CSword).ToArray();
        var starts = casts.Select(c => c.T).Where((t, i) => i == 0 || t - casts[i - 1].T > 1000).ToArray();
        var ends = new List<(int Cast, float Z, bool Middle)>();
        var who = new SortedDictionary<string, int>();
        int inFan = 0; float worst = 0f;
        foreach (var p in d.Players)
        {
            var src = new MsReplaySource(d) { ViewAs = p.Uuid };
            var pn = new PolarNight(); var f = new MsFrame();
            bool body = false; float dx = 0f, dz = 0f;       // died at 10 stacks: a body until that player moves 3 m
            var aimed = new Dictionary<long, (int T, float Yaw, bool Turned)>();   // sword that aims at p: p last within 15 deg of its yaw, yaw when that began, turned since
            var tens = d.MsBuffs.Where(b => b.Target == p.Uuid && b.Id == PolarNight.BCorrosion && b.Layer >= 10).ToArray();
            for (int t = 0; t <= d.DurationMs; t += 100)
            {
                int cast = starts.LastOrDefault(s => t >= s - 20_000 && t <= s + 14_000);
                src.T = t; if (src.Jumped) pn.Reset();
                src.Fill(f); pn.Tick(f);
                bool pos = p.TrySample(t, out float x, out _, out float z, out _);
                if (cast == 0 && tens.Length == 0) continue;
                if (pos && !body && tens.Any(b => b.Start <= t && t < b.End)) { body = true; dx = x; dz = z; }
                else if (body && pos && Far(dx, dz, x, z) > 3f && !tens.Any(b => b.Start <= t && t < b.End)) body = false;
                if (cast == 0) continue;
                bool up = t >= p.SpawnT && t < p.DespawnT && pos && !p.DeadAt(t, out _) && !body;
                string at = $"{T(t)} {p.Name}";
                foreach (var h in hits.Where(h => h.Target == p.Uuid && h.T >= t && h.T < t + 100))
                {
                    p.TrySample(h.T, out float hx, out _, out float hz, out _);
                    float miss = pn.Shapes.Where(s => s.Kind == MsShapeKind.Fan && s.R == 60f && s.Fill > 0.3f).Select(s => Miss(s, hx, hz)).DefaultIfEmpty(999f).Min();
                    worst = Math.Max(worst, miss); inFan++;
                    Expect(miss <= 0.5f, $"{at}: hit by a sword {miss:0.0} m outside the solid fans");
                }
                if (t < cast) continue;
                // Every sword on its own cast (they can come 0.3 s apart). Seen up to 0.1 s after the cast, the warning up to 0.3 s before it.
                var own = casts.Where(c => c.T >= cast && c.T <= cast + 1000).ToDictionary(c => c.Caster, c => c.T);
                int Age(PolarNight.Sword s) => own.TryGetValue(s.Uuid, out int c) ? t - c : -1;
                bool Live(PolarNight.Sword s) => Age(s) < 10_700;
                bool Frozen(PolarNight.Sword s) => Age(s) >= 9_800;
                bool InFan(PolarNight.Sword s) => pos && Far(s.X, s.Z, x, z) <= 60f && Off(Dir(s.X, s.Z, x, z) - s.Yaw) <= 60f;
                if (p == d.Players[0] && t == cast + 10_400 / 100 * 100 - cast % 100 + 100)
                    foreach (var s in pn.Swords) ends.Add((cast, s.Z, s.Middle));
                int must = own.Values.Count(c => t >= c + 100 && t < c + 10_600), may = own.Values.Count(c => t >= c - 300 && t < c + 10_800), drawn = pn.Shapes.Count(s => s.Kind == MsShapeKind.Sword);
                Expect(own.Count == 2 && drawn >= must && drawn <= may, $"{at}: {drawn} swords on the map, expected {must}-{may}");
                bool row = pn.Rows.Any(r => r.Key == "pn:sword");  // no gap from the first cast to the last hit
                Expect(row ? t < own.Values.Max() + 10_600 : t < cast + 100 || t >= own.Values.Max() + 10_400, $"{at}: sword row {row}");
                foreach (var s in pn.Swords)
                {
                    if (Frozen(s)) continue;
                    // More than 15 deg off: still the target for 0.5 s, but only as the nearest living player and of a sword that turned with them.
                    float off = Off(Dir(s.X, s.Z, x, z) - s.Yaw);
                    bool keep = off > 15.01f && up && aimed.TryGetValue(s.Uuid, out var seen) && seen.Turned && t - seen.T <= 500 && NearestIs(s);
                    if (s.Target != p.Uuid) { Expect(!keep, $"{at}: target dropped {off:0} deg off the yaw"); aimed.Remove(s.Uuid); continue; }
                    Expect(up, $"{at}: dead, but a sword target");
                    Expect(off <= 15.01f || keep, $"{at}: target {off:0} deg off the yaw");
                    if (off <= 15.01f) { var a = aimed.GetValueOrDefault(s.Uuid, (T: t, Yaw: s.Yaw, Turned: false)); aimed[s.Uuid] = (t, a.Yaw, a.Turned || Off(s.Yaw - a.Yaw) > 2f); }
                    else if (keep) { string n = $"{T(cast).Trim()} kept {p.Name}"; who[n] = who.GetValueOrDefault(n) + 1; }
                }
                bool NearestIs(PolarNight.Sword s) => !f.Ents.Any(e => e.IsPlayer && !e.Dead && e.HasPos && e.Uuid != p.Uuid && Far(s.X, s.Z, e.X, e.Z) < Far(s.X, s.Z, x, z)
                                                          && !d.MsBuffs.Any(b => b.Target == e.Uuid && b.Id == PolarNight.BCorrosion && b.Layer >= 10 && b.Start <= t && t < b.End + 20_000));
                var mine = pn.Swords.Where(s => Live(s) && s.Target == p.Uuid).ToList();
                bool turn = up && mine.Any(s => s.Middle && !Frozen(s)), bait = up && !turn && mine.Any(s => !s.Middle);
                bool fan = up && !turn && !bait && pn.Swords.Any(s => Live(s) && Age(s) >= 6_500 && InFan(s));
                void Card(string k, bool want)
                {
                    bool have = pn.Cards.Any(c => c.Key == "pn:sword:" + k);
                    Expect(have == want || t > cast + 10_300, $"{at}: card {k} {have}, expected {want}");
                    if (have) { string n = $"{T(cast).Trim()} {k,-4} {p.Name}"; who[n] = who.GetValueOrDefault(n) + 1; }
                }
                Card("turn", turn); Card("bait", bait); Card("fan", fan);
                var line = pn.Shapes.FirstOrDefault(s => s.Kind == MsShapeKind.Line);
                if (fan && pn.Cards.Any(c => c.Key == "pn:sword:fan"))
                {
                    Expect(line.Kind == MsShapeKind.Line, $"{at}: no way out");
                    Expect(Far(0f, 0f, line.X2, line.Z2) < 34.7f && pn.Swords.All(s => Far(s.X, s.Z, line.X2, line.Z2) > 60.9f || Off(Dir(s.X, s.Z, line.X2, line.Z2) - s.Yaw) > 60f),
                           $"{at}: way out ({line.X2:0},{line.Z2:0}) is in a fan");
                }
            }
        }
        Console.WriteLine($"# swords: casts at {string.Join(", ", starts.Select(s => T(s).Trim()))}; {inFan} hits on players, worst {worst:0.00} m outside the drawn fan; first hits at " +
                          string.Join(", ", starts.Select(s => T(hits.FirstOrDefault(h => h.T > s).T).Trim())));
        foreach (var e in ends) Console.WriteLine($"    {T(e.Cast).Trim()} sword z {e.Z:0}: {(e.Middle ? "through the middle" : "outward")} at the end");
        foreach (var k in who) Console.WriteLine($"    card {k.Key}  {k.Value / 10f:0.0} s");
        if (d.Path.Contains("20261228_194707"))
        {
            double[] at = { 157.1, 281.4, 499.1 }, hit = { 167.68, 291.76, 509.53 };
            Expect(starts.Length == 3, "3 sword casts");
            for (int i = 0; i < Math.Min(3, starts.Length); i++)
            {
                Expect(Math.Abs(starts[i] / 1000.0 - at[i]) < 0.1, $"cast {i + 1} at {starts[i]}");
                Expect(Math.Abs(hit[i] - starts[i] / 1000.0 - 10.5) < 0.2, $"cast {i + 1} hit at + {hit[i] - starts[i] / 1000.0:0.00}");
            }
            bool Mid(int c, float z) => ends.Any(e => e.Cast == starts[c] && e.Z * z > 0 && e.Middle);
            Expect(ends.Count == 6, $"{ends.Count} sword ends");
            Expect(!Mid(0, 1) && Mid(0, -1), "157.1: only the south sword through the middle");
            Expect(!Mid(2, 1) && !Mid(2, -1), "499.1: both outward");
        }
        SwordCases();
        SwordFlickerCases();                                // Polar.Swords.Flicker.cs
        RunCheck(d);                                        // Polar.Swords.Run.cs
    }

    private static void SwordCases()
    {
        const long me = (1L << 16) | 640, ally = (2L << 16) | 640, n = (7L << 16) | 704, s = (8L << 16) | 704, lu = (5L << 16) | 64, da = (6L << 16) | 64; long seq = 0;
        var pn = new PolarNight(); var f = new MsFrame { Self = me, Name = u => u == me ? "Me" : "Player A" };
        void Tick(long now, float x, float z, float ny, float sy, bool dead = false, int stacks = 0, float ax = 0f, float az = 5f, bool cast = false, long own = 0, bool ring = false, bool moons = false)
        {
            f.Clear(); f.Now = now; f.SelfHp = 300_000;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = PolarNight.Core, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, X = x, Z = z, Dead = dead });
            f.Ents.Add(new MsEnt { Uuid = ally, IsPlayer = true, HasPos = true, X = ax, Z = az });
            f.Ents.Add(new MsEnt { Uuid = n, Base = PolarNight.HoleBase, HasPos = true, Z = 30f, Yaw = ny, Own = own });
            f.Ents.Add(new MsEnt { Uuid = s, Base = PolarNight.HoleBase, HasPos = true, Z = -30f, Yaw = sy, Own = own });
            if (cast) foreach (long u in new[] { n, s }) f.Casts.Add(new MsCast { Caster = u, Skill = PolarNight.CSword, Tick = now });
            if (stacks > 0) f.Buffs.Add(new MsBuff { Target = me, Id = PolarNight.BCorrosion, Layer = stacks, Start = now, Dur = 15_000 });
            if (ring)
            {
                f.Ents.Add(new MsEnt { Uuid = lu, Base = PolarNight.LightMoon, HasPos = true, Z = 35f, Yaw = 0f });
                f.Warns.Add(new MsWarn { Seq = now, Show = PolarNight.WRingLight, Host = lu, Tick = now, HasPos = true, Z = 35f, Yaw = 0f });
            }
            if (moons)
            {
                f.Ents.Add(new MsEnt { Uuid = lu, Base = PolarNight.LightMoon, HasPos = true, X = -35f, Yaw = 90f });
                f.Ents.Add(new MsEnt { Uuid = da, Base = PolarNight.DarkMoon, HasPos = true, Z = -35f, Yaw = 0f });
                foreach (var w in new[] { (PolarNight.WFanLight, lu, -35f, 0f, 90f), (PolarNight.WFanDark, da, 0f, -35f, 0f) })
                    f.Warns.Add(new MsWarn { Seq = ++seq, Show = w.Item1, Cat = 1, Host = w.Item2, Tick = now, HasPos = true, X = w.Item3, Z = w.Item4, Yaw = w.Item5 });
            }
            pn.Tick(f);
        }
        string Out() => string.Join(" ; ", pn.Rows.Where(r => r.Key == "pn:sword").Select(r => $"{r.Label} | {r.Detail} | colour {r.Color} until {r.End}")
            .Concat(pn.Cards.Select(c => $"[{c.Headline} / {c.Line} until {c.End} colour {c.Color}{(c.Calm ? " calm" : "")}]"))
            .Append("map " + string.Join(",", pn.Shapes.Select(q => $"{q.Kind}{q.Color}{(q.Dashed ? "~" : "")}"))));
        void Case(string name, bool ok) { Console.WriteLine($"  {name,-26} {Out()}"); Expect(ok, name); }
        bool Card(string k) => pn.Cards.Any(c => c.Key == "pn:" + k);
        string Detail() => pn.Rows.FirstOrDefault(r => r.Key == "pn:sword")?.Detail ?? "";
        int Baits() => pn.Shapes.Count(q => q.Kind == MsShapeKind.Circle);
        MsShape Line() => pn.Shapes.FirstOrDefault(q => q.Kind == MsShapeKind.Line);

        Tick(1000, 0f, 3f, 180f, 0f, cast: true, own: me);
        Case("player's own dummies", pn.Swords.Count == 0 && pn.Rows.Count == 0);
        Tick(1000, 0f, 3f, 180f, 0f, cast: true);
        Case("nobody baits yet", Detail().StartsWith("2 ") && pn.Cards.Count == 0 && Baits() == 2 && pn.Rows[0].End == 11_500);
        Tick(4000, 2f, -25f, 180f, 22f);
        Case("mine, wrong side", Card("sword:turn") && Line().Z2 < -34f && pn.Cards[0].Color == 3 && Detail().StartsWith("2 "));
        Tick(5000, 0f, -34f, 180f, 180f);
        Case("mine, outward", Card("sword:bait") && pn.Cards[0] is { Calm: true, Color: PolarNight.CBlue } && Baits() == 1 && Detail().StartsWith("1 "));
        Tick(5100, 0f, -34f, 180f, 180f, ring: true);
        Case("ring while baiting", Card("sword:bait") && !Card("ring"));
        Tick(5700, 8f, -34f, 180f, 180f, ring: true);              // past the 0.5 s a lagging sword keeps its target
        Case("ring, not a target", !Card("sword:bait") && Card("ring"));
        Tick(5800, 0f, -34f, 180f, 180f, dead: true);
        Case("dead", pn.Cards.Count == 0);
        Tick(6000, 0f, 3f, 10f, 180f);
        Case("both outward", Detail() == "Both face outward" && pn.Rows[0].Color == PolarNight.CSoak && Baits() == 0);
        Tick(7400, 4f, 5f, 180f, 180f);
        Case("in a fan, 4.1 s left", !Card("sword:fan"));
        Tick(7600, 4f, 5f, 180f, 180f);
        Case("in a fan, 3.9 s left", Card("sword:fan") && Line().Kind == MsShapeKind.Line && pn.Shapes.Any(q => q.Kind == MsShapeKind.Fan && !q.Dashed));
        Tick(7700, 4f, 5f, 180f, 180f, stacks: 10);
        Case("10 stacks", pn.Cards.Count == 0);
        pn.Reset();
        Tick(1000, 2f, -25f, 180f, 22f, cast: true);
        Tick(10_700, 2f, -25f, 180f, 22f);
        Case("before the freeze", Card("sword:turn"));
        Tick(10_900, 2f, -25f, 180f, 22f);
        Case("frozen: too late to turn", !Card("sword:turn") && Card("sword:fan") && Baits() == 0);
        Tick(11_800, 2f, -25f, 180f, 22f);
        Case("after the hit", pn.Rows.Count == 0 && pn.Cards.Count == 0 && pn.Shapes.Count == 0);
        // Moon fans at the same time: the green patch lies around (4.8, 4.8).
        bool Patch() => pn.Shapes.Any(q => q.Kind == MsShapeKind.Poly);
        string MoonDetail() => pn.Rows.FirstOrDefault(r => r.Key == "pn:moon")?.Detail ?? "";
        pn.Reset();
        Tick(1000, -5f, -5f, 180f, 0f, cast: true);
        Tick(7400, -5f, -5f, 180f, 0f, moons: true);
        Case("moon fan, 4.1 s left", Patch() && Card("fan") && MoonDetail().Contains("always safe"));
        Tick(7600, -5f, -5f, 180f, 0f, moons: true);
        Case("patch under 2 swords", !Patch() && !Card("fan") && Card("sword:fan") && MoonDetail().StartsWith("2 "));
        Tick(7700, -5f, -5f, 180f, 180f, moons: true);
        Case("patch under 1 sword", !Patch() && !Card("fan") && MoonDetail().StartsWith("1 "));
        Tick(7800, -5f, -5f, 0f, 180f, moons: true);
        Case("both outward: patch back", Patch() && Card("fan") && MoonDetail().Contains("always safe"));
        pn.Reset();
        Tick(1000, 2f, -25f, 180f, 180f, cast: true);
        Tick(5000, -0.5f, -33.5f, 180f, 180f, moons: true);
        Case("bait inside a moon fan", !Card("fan") && Card("sword:bait"));
        pn.Reset();
        Tick(1000, 2f, -25f, 180f, 22f, stacks: 10, cast: true);
        Tick(3000, 2f, -25f, 180f, 22f);
        Case("aims at my body", pn.Cards.Count == 0 && pn.Swords.All(q => q.Target != me));
    }
}
