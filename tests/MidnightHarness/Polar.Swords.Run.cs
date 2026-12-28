using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// SWORD FAN's way out in --polar-check: for EVERY player of a recording the end of the green line against a search of the whole
// arena (is there a spot free of swords, locked moon fans and warned rings that a runner reaches in time?), how often the end
// jumps, also at the uneven live scan rate, and hand-made frames.
internal static partial class Polar
{
    private static bool RunSword(PolarNight pn, float x, float z, float margin) =>
        pn.Shapes.Any(s => s.Kind == MsShapeKind.Fan && s.R == 60f && Miss(s, x, z) <= margin);
    private static bool RunMoon(PolarNight pn, float x, float z, float margin) =>
        pn.Shapes.Any(s => ((s.Kind == MsShapeKind.Fan && s.R == 35f && s.Fill > 0f) || (s.Kind == MsShapeKind.Ring && s.RIn == 45f)) && Miss(s, x, z) <= margin);

    /// <summary>Metres to the nearest arena spot free of everything drawn solid (half-metre grid), or 999.</summary>
    private static float RunNearest(PolarNight pn, float px, float pz)
    {
        float best = 999f;
        for (float x = -34f; x <= 34f; x += 0.5f)
            for (float z = -34f; z <= 34f; z += 0.5f)
                if (Far(0f, 0f, x, z) <= 34f && Far(px, pz, x, z) < best && !RunSword(pn, x, z, 1.6f) && !RunMoon(pn, x, z, 1.6f)) best = Far(px, pz, x, z);
        return best;
    }

    private static void RunCheck(ReplayData d)
    {
        int free = 0, forced = 0, jumps = 0, back = 0; long worst = 0, bytes = 0; var per = new List<string>();
        foreach (var p in d.Players)
            for (int seed = 0; seed <= 5; seed++)            // 0 = every 100 ms, else about 5 uneven scans a second
            {
                var rnd = new Random(seed); var src = new MsReplaySource(d) { ViewAs = p.Uuid }; var pn = new PolarNight(); var f = new MsFrame();
                bool under = false;
                var ends = new List<(int T, float X, float Z)>();
                for (int t = 0; t <= d.DurationMs; t += seed == 0 ? 100 : rnd.Next(150, 260))
                {
                    src.T = t; if (src.Jumped) pn.Reset();
                    src.Fill(f);
                    pn.Tick(f);
                    var card = pn.Cards.FirstOrDefault(c => c.Key == "pn:sword:fan");
                    if (card == null) continue;
                    if (seed == 0 && ends.Count % 5 == 4)    // cost of this frame, warm
                    {
                        for (int i = 0; i < 20; i++) pn.Tick(f);
                        long b0 = GC.GetAllocatedBytesForCurrentThread(), best = long.MaxValue;
                        for (int k = 0; k < 10; k++)         // the fastest of ten: the others measure what else the PC does
                        {
                            long s0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            for (int i = 0; i < 10; i++) pn.Tick(f);
                            best = Math.Min(best, System.Diagnostics.Stopwatch.GetTimestamp() - s0);
                        }
                        worst = Math.Max(worst, best); bytes += GC.GetAllocatedBytesForCurrentThread() - b0;
                    }
                    var line = pn.Shapes.First(s => s.Kind == MsShapeKind.Line);
                    string at = $"{T(t)} {p.Name}{(seed > 0 ? " scan run " + seed : "")}";
                    float ex = line.X2, ez = line.Z2, reach = 6f * (card.End - t) / 1000f;
                    Expect(!RunSword(pn, ex, ez, 0f), $"{at}: way out in a sword fan");
                    bool hit = RunMoon(pn, ex, ez, 0f);
                    if (seed == 0) { if (hit) forced++; else free++; }
                    if (hit) Expect(RunNearest(pn, line.X, line.Z) > reach - 2f, $"{at}: way out ({ex:0},{ez:0}) under a moon, free spot {RunNearest(pn, line.X, line.Z):0.0} m away, reach {reach:0.0}");
                    if (ends.Count > 0 && t - ends[^1].T < 400 && Far(ends[^1].X, ends[^1].Z, ex, ez) > 3f)
                    {
                        if (seed == 0) { jumps++; per.Add($"jump {at} ({ends[^1].X:0},{ends[^1].Z:0}) → ({ex:0},{ez:0}), {(card.End - t) / 1000f:0.0} s left, from ({line.X:0},{line.Z:0}){(hit ? ", under a moon" : "")}"); }
                        // Straight back is a flip — unless the last end is in a sword fan now, or too far for the time left.
                        bool late = hit && Far(ends[^1].X, ends[^1].Z, line.X, line.Z) > reach;
                        if (!late && !RunSword(pn, ends[^1].X, ends[^1].Z, 0.45f) && ends.Any(e => t - e.T < 1000 && Far(e.X, e.Z, ex, ez) < 1f)) { back++; Expect(false, $"{at}: way out flips back to ({ex:0},{ez:0})"); }
                    }
                    if (seed == 0 && hit && !under) per.Add($"{at} from ({line.X:0},{line.Z:0}) to ({ex:0},{ez:0}) under a moon: nearest free spot {RunNearest(pn, line.X, line.Z):0.0} m, reach {reach:0.0} m");
                    under = hit;
                    ends.Add((t, ex, ez));
                }
            }
        Console.WriteLine($"# SWORD FAN way out: {free / 10f:0.0} s clear of the moons, {forced / 10f:0.0} s under one because nothing free is in reach; {jumps} jumps, {back} straight back (also at ~5 scans/s) (all players)");
        Console.WriteLine($"# SWORD FAN tick: at most {worst * 1e5 / System.Diagnostics.Stopwatch.Frequency:0} us, {bytes} bytes allocated");
        Expect(bytes == 0, "SWORD FAN ticks allocate");
        foreach (var j in per) Console.WriteLine("    " + j);
        RunCases();
    }

    private static void RunCases()
    {
        const long me = (1L << 16) | 640, n = (7L << 16) | 704, lu = (5L << 16) | 64; long seq = 0;
        var pn = new PolarNight(); var f = new MsFrame { Self = me };
        // One sword at (0, 30) facing south (free: beside it, bearings beyond ± 60°), hit at 11.5 s; a light moon where told.
        void Tick(long now, float x, float z, float mx = 0f, float mz = 0f, float yaw = 0f, long show = 0)
        {
            f.Clear(); f.Now = now; f.SelfHp = 300_000;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = PolarNight.Core, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, X = x, Z = z });
            f.Ents.Add(new MsEnt { Uuid = n, Base = PolarNight.HoleBase, HasPos = true, Z = 30f, Yaw = 180f });
            if (now == 1000) f.Casts.Add(new MsCast { Caster = n, Skill = PolarNight.CSword, Tick = now });
            if (mx != 0f || mz != 0f) f.Ents.Add(new MsEnt { Uuid = lu, Base = PolarNight.LightMoon, HasPos = true, X = mx, Z = mz, Yaw = yaw });
            if (show != 0) f.Warns.Add(new MsWarn { Seq = ++seq, Show = show, Cat = show == PolarNight.WFanLight ? 1 : 0, Host = lu, Tick = now, HasPos = true, X = mx, Z = mz, Yaw = yaw });
            pn.Tick(f);
        }
        MsShape Line() => pn.Shapes.FirstOrDefault(q => q.Kind == MsShapeKind.Line);
        bool Moon() => RunMoon(pn, Line().X2, Line().Z2, 0f);
        void Case(string name, bool ok) { var l = Line(); Console.WriteLine($"  {name,-26} ({l.X:0.0},{l.Z:0.0}) → ({l.X2:0.0},{l.Z2:0.0}){(Moon() ? " under the moon" : "")}"); Expect(ok, name); }

        Tick(1000, 5f, 22f); Tick(8000, 5f, 22f);
        Case("way out, no moon", Line().X2 > 5f && !RunSword(pn, Line().X2, Line().Z2, 0f));
        // The moon at (35, 25) fires west: over the right side of the sword, not as far as the left one.
        Tick(8200, 5f, 22f, 35f, 25f, -90f, PolarNight.WFanLight);
        Case("moon fan on it, 3.3 s", !Moon() && !RunSword(pn, Line().X2, Line().Z2, 0f) && Line().X2 < 0f);
        float kx = Line().X2, kz = Line().Z2;
        Tick(8400, 5.5f, 22f, 35f, 25f, -90f);
        Case("kept", Line().X2 == kx && Line().Z2 == kz);
        Tick(10_400, 5f, 22f, 35f, 25f, -90f);
        Case("1.1 s: nearest of all", Line().X2 > 5f && Moon());
        Tick(10_700, 5f, 22f, 35f, 25f, -90f);
        Case("fan over", Line().X2 > 5f && !Moon());
        pn.Reset(); Tick(1000, 5f, 22f); Tick(8000, 5f, 22f, -23f, -10f);
        Case("moon there, no warning", Line().X2 > 5f);
        Tick(8200, 5f, 22f, -23f, -10f, 0f, PolarNight.WRingLight);
        Case("ring on it", !Moon() && Line().X2 < 0f && !RunSword(pn, Line().X2, Line().Z2, 0f));
    }
}
