using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace Stellar.RaidManager;

// Moon fans + rings (Mechanics/Polar/PolarNight.Moons*.cs) part of --polar-check: volleys + moons against the facts read by hand
// from mechrec_13031_20261228_194707_replay, every recorded fan / ring hit against the shapes on the map at that moment, the
// cards of EVERY player against expectations from the recorded warnings, and hand-made frames.
internal static partial class Polar
{
    internal struct RawHit { public int T, Skill; public long Target; }

    /// <summary>Hits on players by these skills, straight from the file (ReplayDmg does not keep the skill).</summary>
    private static List<RawHit> RawHits(string path, params int[] skills)
    {
        var l = new List<RawHit>();
        using Stream fs = File.OpenRead(path);
        using var sr = new StreamReader(path.EndsWith(".gz") ? new GZipStream(fs, CompressionMode.Decompress) : fs);
        while (sr.ReadLine() is { } s)
        {
            if (!s.Contains("\"ev\":\"dmg\"") || !skills.Any(k => s.Contains($"\"skill\":{k},"))) continue;
            using var j = JsonDocument.Parse(s);
            var e = j.RootElement;
            long u = e.GetProperty("u").GetInt64();
            if (((u >> 6) & 31) == 10) l.Add(new RawHit { T = e.GetProperty("t").GetInt32(), Skill = e.GetProperty("skill").GetInt32(), Target = u });
        }
        return l;
    }

    private static float Off(float a) { a %= 360f; return MathF.Abs(a > 180f ? a - 360f : a < -180f ? a + 360f : a); }
    private static float Dir(float ax, float az, float x, float z) => MathF.Atan2(x - ax, z - az) * 180f / MathF.PI;
    private static float Far(float ax, float az, float x, float z) => MathF.Sqrt((x - ax) * (x - ax) + (z - az) * (z - az));

    /// <summary>Metres (x, z) lies outside the FILLED shape (0 = inside); angle error counts as arc length.</summary>
    private static float Miss(in MsShape s, float x, float z)
    {
        float d = Far(s.X, s.Z, x, z);
        if (s.Kind == MsShapeKind.Ring) return Math.Max(0f, s.RIn - d);
        return Math.Max(Math.Max(0f, d - s.R), Math.Max(0f, Off(Dir(s.X, s.Z, x, z) - s.Yaw) - s.Half) * MathF.PI / 180f * d);
    }

    private static bool InPoly(float[] p, float x, float z)
    {
        bool c = false;
        for (int i = 0, j = p.Length / 2 - 1; i < p.Length / 2; j = i++)
            if (p[2 * i + 1] > z != p[2 * j + 1] > z && x < (p[2 * j] - p[2 * i]) * (z - p[2 * i + 1]) / (p[2 * j + 1] - p[2 * i + 1]) + p[2 * i]) c = !c;
        return c;
    }

    private static void MoonCheck(ReplayData d)
    {
        var hits = RawHits(d.Path, 10360098, 10360099, 829710, 829711);
        var warns = d.Warns.Where(w => w.Show is PolarNight.WFanLight or PolarNight.WFanDark or PolarNight.WRingLight or PolarNight.WRingDark).ToArray();
        var locks = warns.Where(w => w.Show > 1_000_000 && w.Cat == 1).ToArray();
        var rings = warns.Where(w => w.Show < 1_000_000 && w.ScaleX > 110f).ToArray();
        var spans = d.Of(PolarNight.LightMoon).Select(m => (From: m.SpawnT - 20_000, To: Math.Min(m.DespawnT, d.DurationMs) + 2000)).ToArray();
        var volleys = new List<(int T, long Moon)>();
        var moons = new List<string>();
        int fanT = 0, ringT = 0, lightT = 0, cutT = 0, green = 0, inGreen = 0, checkedHits = 0; float worst = 0f;
        foreach (var p in d.Players)
        {
            var src = new MsReplaySource(d) { ViewAs = p.Uuid };
            var pn = new PolarNight(); var f = new MsFrame();
            var mine = hits.Where(h => h.Target == p.Uuid).ToList(); int hi = 0, ten = -1; float[]? green0 = null;
            var cors = d.MsBuffs.Where(b => b.Target == p.Uuid && b.Id == PolarNight.BCorrosion).ToArray();
            for (int t = 0; t <= d.DurationMs; t += 100)
            {
                if (!spans.Any(s => t >= s.From && t <= s.To)) continue;       // the rules restart 20 s before each pair of moons
                src.T = t; if (src.Jumped) pn.Reset();
                src.Fill(f); pn.Tick(f);
                if (p == d.Players[0])
                    foreach (var m in pn.Moons)
                    {
                        string s = $"{(m.Light ? "light" : "dark")} ({(int)MathF.Round(m.SX)},{(int)MathF.Round(m.SZ)})";
                        if (!moons.Contains(m.Uuid + s)) { moons.Add(m.Uuid + s); Console.WriteLine($"    moon {T(t)} {s}"); }
                        if (m.Lock != 0 && !volleys.Contains(((int)m.Lock + 2200, m.Uuid))) volleys.Add(((int)m.Lock + 2200, m.Uuid));
                    }
                bool pos = p.TrySample(t, out float x, out _, out float z, out _);
                var patch = pn.Shapes.FirstOrDefault(s => s.Kind == MsShapeKind.Poly).Pts;
                if (patch != null) green0 = patch;              // the last one drawn, to know what a sword covers
                var near = pn.Swords.Where(s => t >= s.Cast + 6500 && t < s.Cast + 10_700).ToList();
                bool cut = pn.Moons.Count == 2 && green0 != null && near.Any(s => Enumerable.Range(0, green0.Length / 2)
                           .Any(i => Far(s.X, s.Z, green0[2 * i], green0[2 * i + 1]) <= 60f && Off(Dir(s.X, s.Z, green0[2 * i], green0[2 * i + 1]) - s.Yaw) <= 60f));
                var cor = cors.LastOrDefault(b => b.Start <= t && t < b.End);
                if (cor.Layer >= 10) ten = t;
                bool up = t >= p.SpawnT && t < p.DespawnT && pos && !p.DeadAt(t, out _) && !(ten >= 0 && t - ten < 15_000);
                bool safe = patch != null && up && InPoly(patch, x, z);
                if (safe) green++;

                // Recorded hits of this tick: inside a filled shape, not in the green patch.
                for (; hi < mine.Count && mine[hi].T < t + 100; hi++)
                {
                    if (mine[hi].T < t) continue;
                    p.TrySample(mine[hi].T, out float hx, out _, out float hz, out _);
                    var solid = pn.Shapes.Where(s => s.Fill > 0f && (mine[hi].Skill > 1_000_000 ? s.Kind == MsShapeKind.Fan && s.R == 35f : s.Kind == MsShapeKind.Ring && s.RIn == 45f)).ToList();
                    bool boom = d.Warns.Any(w => w.Show == PolarNight.WRingLight && w.Cat == 1 && mine[hi].T - w.T is >= 0 and < 1500);
                    if (boom) continue;                      // Moon Crash (Polar.Crash.cs)
                    float miss = solid.Count == 0 ? 999f : solid.Min(s => Miss(s, hx, hz));
                    worst = Math.Max(worst, miss); checkedHits++;
                    Expect(miss <= 0.5f, $"{T(mine[hi].T)} {p.Name}: hit by {mine[hi].Skill} {miss:0.0} m outside every drawn shape");
                    if (safe) inGreen++;
                    Expect(!safe, $"{T(mine[hi].T)} {p.Name}: hit by {mine[hi].Skill} in the green patch");
                }
                if (ten >= 0 && t - ten < 15_000) { Expect(cor.Layer < 10 || pn.Cards.Count == 0, $"{T(t)} {p.Name}: card at 10 stacks"); continue; }

                // Cards, from the recorded warnings.
                long hp = p.HpAt(t, out long v, out _, out _) ? v : -1;
                bool stacks = cor.Layer > 0, clears = stacks && hp > 200_000, wantFan = false, wantRing = false;
                foreach (var w in locks)
                    if (w.T <= t && t < w.T + 2400 && d.Ent(w.Host)!.TrySample(t, out float mx, out _, out float mz, out float yaw) && up
                        && !(w.Show == PolarNight.WFanLight && clears))
                        wantFan |= Far(mx, mz, x, z) <= 35.5f && Off(Dir(mx, mz, x, z) - yaw) <= 45f;
                foreach (var w in rings) if (w.T <= t && t < w.T + 2150 && up) wantRing |= Far(w.PX, w.PZ, x, z) > 45f;
                if (pn.Swords.Any(s => s.Target == p.Uuid && t < s.Cast + 10_700)) wantFan = wantRing = false;   // baiting a sword (Polar.Swords.cs checks the target)
                if (d.MsCasts.Any(c => c.Skill == PolarNight.CCrash && t >= c.T + 1100 && t < c.T + 7200)) wantFan = wantRing = false;   // MOON CRASH took over
                if (cut)
                {
                    cutT++; wantFan = false;
                    Expect(patch == null, $"{T(t)} {p.Name}: green patch drawn under a sword fan");
                    var mr = pn.Rows.FirstOrDefault(r => r.Key == "pn:moon");
                    Expect(mr == null || !mr.Detail.Contains("always safe"), $"{T(t)} {p.Name}: row still says {mr?.Detail}");
                }
                string at = $"{T(t)} {p.Name}";
                bool fan = pn.Cards.Any(c => c.Key == "pn:fan"), ring = pn.Cards.Any(c => c.Key == "pn:ring"), light = pn.Cards.Any(c => c.Key == "pn:light");
                Expect(fan == wantFan, $"{at}: FAN ON YOU {fan}, expected {wantFan}");
                Expect(ring == wantRing, $"{at}: RING ON YOU {ring}, expected {wantRing}");
                Expect(!light || (clears && cor.Layer >= 6 && up), $"{at}: LIGHT FAN with {cor.Layer} stacks, HP {hp}");
                Expect(!safe || (!fan && !ring), $"{at}: FAN / RING card in the green patch");
                foreach (var s in pn.Shapes.Where(s => s.Kind == MsShapeKind.Fan && s.R == 35f))
                    Expect((s.Color == PolarNight.CYellow) == (stacks && up && pn.Moons.Any(m => m.Light && m.X == s.X && m.Z == s.Z)), $"{at}: fan colour {s.Color}, {cor.Layer} stacks");
                if (fan) fanT++; if (ring) ringT++; if (light) lightT++;
            }
        }
        Console.WriteLine($"# moons: {checkedHits} recorded fan / ring hits, worst {worst:0.00} m outside the drawn shape; green patch {green} living player ticks, {inGreen} hits; " +
                          $"FAN ON YOU {fanT / 10f:0.0} s, RING ON YOU {ringT / 10f:0.0} s, LIGHT FAN {lightT / 10f:0.0} s, patch under a sword fan {cutT / 10f:0.0} s (all players)");
        var sets = volleys.GroupBy(v => v.Moon).Select(g => g.Select(v => v.T).OrderBy(v => v).ToArray()).ToList();
        foreach (var s in sets) Console.WriteLine("    volley hits at " + string.Join(", ", s.Select(v => T(v).Trim())));
        if (d.Path.Contains("20261228_194707"))
        {
            Expect(moons.Count == 4 && moons[0].EndsWith("light (-35,0)") && moons[1].EndsWith("dark (0,-35)") && moons.Skip(2).Any(m => m.EndsWith("light (35,0)"))
                   && moons.Skip(2).Any(m => m.EndsWith("dark (0,35)")), "moons W light / S dark, then E light / N dark: " + string.Join("; ", moons));
            double[] at = { 140.6, 147.1, 153.6, 160.1, 166.6, 173.1 };
            Expect(sets.Count == 4 && sets.All(s => s.Length == 6), "6 volleys per moon");
            foreach (var s in sets)
                for (int i = 0; i < Math.Min(6, s.Length); i++)
                    Expect(Math.Abs(s[i] / 1000.0 - at[i] - (s[0] > 300_000 ? 342.3 : 0)) <= 0.25, $"volley {i + 1} hit at {s[i]}");
        }
        MoonCases();
    }

    private static void MoonCases()
    {
        const long me = (1L << 16) | 640, lu = (5L << 16) | 64, da = (6L << 16) | 64;
        var pn = new PolarNight(); var f = new MsFrame { Self = me };
        long seq = 0;
        void Tick(long now, float x, float z, int stacks = 0, long hp = 300_000, bool dead = false, float lightYaw = 90f, float darkYaw = 90f, float lx = -35f, bool dark = true, params (long Show, int Cat)[] warns)
        {
            f.Clear(); f.Now = now; f.SelfHp = hp;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = PolarNight.Core, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, X = x, Z = z, Dead = dead });
            f.Ents.Add(new MsEnt { Uuid = lu, Base = PolarNight.LightMoon, HasPos = true, X = lx, Yaw = lightYaw });
            if (dark) f.Ents.Add(new MsEnt { Uuid = da, Base = PolarNight.DarkMoon, HasPos = true, Z = -35f, Yaw = darkYaw });
            if (stacks > 0) f.Buffs.Add(new MsBuff { Target = me, Id = PolarNight.BCorrosion, Layer = stacks, Start = now, Dur = 15_000 });
            foreach (var w in warns)
            {
                bool l = w.Show is PolarNight.WFanLight or PolarNight.WRingLight;
                f.Warns.Add(new MsWarn { Seq = seq++, Show = w.Show, Cat = w.Cat, Host = l ? lu : da, Tick = now, HasPos = true, X = l ? lx : 0f, Z = l ? 0f : -35f, Yaw = l ? lightYaw : darkYaw });
            }
            pn.Tick(f);
        }
        string Out() => string.Join(" ; ", pn.Rows.Where(r => r.Key == "pn:moon").Select(r => $"{r.Label} | {r.Detail} | until {r.End}")
            .Concat(pn.Cards.Select(c => $"[{c.Headline} / {c.Line} until {c.End} colour {c.Color}{(c.Calm ? " calm" : "")}]"))
            .Append("map " + string.Join(",", pn.Shapes.Select(s => $"{s.Kind}{s.Color}{(s.Dashed ? "~" : "")}"))));
        void Case(string name, bool ok) { Console.WriteLine($"  {name,-26} {Out()}"); Expect(ok, name); }
        bool Card(string k) => pn.Cards.Any(c => c.Key == "pn:" + k);
        MsRow? Row() => pn.Rows.FirstOrDefault(r => r.Key == "pn:moon");
        int Fans(bool solid) => pn.Shapes.Count(s => s.Kind == MsShapeKind.Fan && s.Fill > 0f == solid);
        bool Guide() => pn.Shapes.Any(s => s.Kind == MsShapeKind.Line);
        (long, int)[] aim = { (PolarNight.WFanLight, 0), (PolarNight.WFanDark, 0) }, lk = { (PolarNight.WFanLight, 1), (PolarNight.WFanDark, 1) };

        Tick(1000, -20f, 0f, lightYaw: 4f, darkYaw: 4f, warns: aim);
        Case("spawn: aiming", Row()?.End == 5600 && Fans(false) == 2 && Fans(true) == 0 && pn.Cards.Count == 0 && !Guide() && pn.Shapes.Any(s => s.Kind == MsShapeKind.Poly));
        Tick(3400, -20f, 0f, warns: lk);
        Case("locked, inside", Card("fan") && Fans(true) == 2 && Guide() && Row()?.End == 5600);
        Tick(3500, -20f, 0f, stacks: 3);
        Case("3 stacks, HP 300k", !Card("fan") && !Card("light") && pn.Shapes.Any(s => s.Kind == MsShapeKind.Fan && s.Color == 0) && Row()!.Detail.Contains("clears"));
        Tick(3600, -20f, 0f, stacks: 3, hp: 200_000);
        Case("3 stacks, HP 200k", Card("fan"));
        Tick(3700, -20f, 0f, stacks: 3, hp: -1);
        Case("3 stacks, HP unknown", Card("fan"));
        Tick(3800, -20f, 0f, stacks: 7);
        Case("7 stacks, inside", Card("light") && pn.Cards.First(c => c.Key == "pn:light") is { Calm: true, Danger: false, Color: 0 } && !Card("cor:kill"));
        Tick(3850, -20f, 0f, stacks: 8, hp: 100_000);
        Case("8 stacks, HP 100k", !Card("light") && Card("cor:kill") && Card("fan"));
        Tick(3900, 14f, 0f, stacks: 9);
        Case("9 stacks, 14 m away", Card("light") && !Card("cor:kill"));
        Tick(4000, 16f, 5f, stacks: 9);
        Case("9 stacks, 16 m away", !Card("light"));
        Tick(4100, 10f, -30f, stacks: 3);
        Case("3 stacks, dark fan", Card("fan"));
        Tick(4200, -20f, 0f, dead: true);
        Case("dead", pn.Cards.Count == 0 && Fans(true) == 2);
        Tick(4300, -20f, 0f, stacks: 10);
        Case("10 stacks", pn.Cards.Count == 0);
        Tick(4400, -20f, 0f);
        Case("its body, reads alive", pn.Cards.Count == 0);
        Tick(5700, -10f, 0f);
        Case("fan hit, still drawn", Fans(true) == 2 && Row()?.End == 12_100);
        Tick(5900, -10f, 0f, warns: new[] { (PolarNight.WRingLight, 0), (PolarNight.WRingDark, 0) });
        Case("ring, near", !Card("ring") && pn.Shapes.Count(s => s.Kind == MsShapeKind.Ring) == 2 && Fans(false) == 2);
        Tick(6000, 20f, 0f);
        Case("ring, 55 m", Card("ring") && Guide());
        Tick(8200, 20f, 0f, warns: new[] { (PolarNight.WRingLight, 1) });
        Case("collision warning", !Card("ring") && pn.Shapes.All(s => s.Kind != MsShapeKind.Ring));
        Tick(8300, 20f, 0f, dark: false, warns: new[] { (PolarNight.WFanLight, 0) });
        Tick(9400, 20f, 0f, dark: false);
        Case("one moon only", pn.Moons.Count == 1 && pn.Shapes.All(s => s.Kind != MsShapeKind.Poly) && Row()!.Detail == "");
        Tick(9500, 20f, 0f, lx: -31f, dark: false);
        Case("orbit: fans over", Row() == null && Fans(false) == 0 && pn.Moons[0].Orbit);
    }
}
