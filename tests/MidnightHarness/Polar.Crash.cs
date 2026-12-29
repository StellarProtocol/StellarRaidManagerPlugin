using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// Moon Crash (Mechanics/Polar/PolarNight.Crash.cs) part of --polar-check: the recorded hits against the drawn safe side, card and
// line of EVERY player against the recorded positions, and hand-made frames.
internal static partial class Polar
{
    /// <summary>Alive for the cards, from the recording: not dead, position known, not a 10-stack body (one until it moves 3 m).</summary>
    private sealed class Living
    {
        private readonly ReplayEnt _p; private readonly ReplayMsBuff[] _tens; private bool _body; private float _bx, _bz;
        public float X, Z;
        public Living(ReplayData d, ReplayEnt p) { _p = p; _tens = d.MsBuffs.Where(b => b.Target == p.Uuid && b.Id == PolarNight.BCorrosion && b.Layer >= 10).ToArray(); }
        public bool At(int t)
        {
            bool pos = _p.TrySample(t, out X, out _, out Z, out _), ten = false;
            foreach (var b in _tens) ten |= b.Start <= t && t < b.End;
            if (_p.DeadAt(t, out _)) { _body = false; return false; }
            if (pos && ten && !_body) { _body = true; _bx = X; _bz = Z; }
            else if (pos && _body && !ten && Far(_bx, _bz, X, Z) > 3f) _body = false;
            return pos && !_body && t >= _p.SpawnT && t < _p.DespawnT;
        }
    }

    private static void CrashCheck(ReplayData d)
    {
        var hits = RawHits(d.Path, 829710).Where(h => d.Warns.Any(w => w.Show == PolarNight.WRingLight && w.Cat == 1 && h.T - w.T is >= 0 and < 1500)).ToList();
        var casts = d.MsCasts.Where(c => c.Skill == PolarNight.CCrash).Select(c => c.T).ToArray();
        var at = casts.Select(c => hits.FirstOrDefault(h => h.T > c).T).ToArray();
        var first = new int[casts.Length]; var centre = new (float X, float Z)[casts.Length];
        var dead = casts.Select(_ => new List<string>()).ToArray(); var ok = casts.Select(_ => new List<string>()).ToArray();
        var seekOk = true;
        foreach (var p in d.Players)
        {
            var src = new MsReplaySource(d) { ViewAs = p.Uuid };
            var pn = new PolarNight(); var f = new MsFrame(); var life = new Living(d, p);
            for (int t = 0; t <= d.DurationMs; t += 100)
            {
                src.T = t; if (src.Jumped) pn.Reset();
                src.Fill(f); pn.Tick(f);
                bool up = life.At(t);
                int k = Array.FindIndex(at, h => t > h - 16_000 && t < h + 5_000);
                bool card = pn.Cards.Any(c => c.Key == "pn:crash");
                string who = $"{T(t)} {p.Name}";
                if (k < 0) { Expect(!card && pn.Rows.All(r => r.Key != "pn:crash"), $"{who}: moon crash outside its time"); continue; }
                int hit = casts[k] + 6900;
                var safe = pn.Shapes.FirstOrDefault(s => s.Kind == MsShapeKind.Ring && s.RIn == 52f);
                bool drawn = safe.RIn > 0f, run = t >= hit - 5800 && t < hit + 300;
                Expect(drawn == (t >= hit - 12_000 + 200 && t < hit + 300) || Math.Abs(t - hit + 12_000) <= 200, $"{who}: safe side drawn {drawn}");
                if (!drawn) { Expect(!card, $"{who}: card without a safe side"); continue; }
                centre[k] = (safe.X, safe.Z);
                bool inside = Far(safe.X, safe.Z, life.X, life.Z) >= 52f;
                Expect(card == (run && up && !inside), $"{who}: MOON CRASH {card}, expected {run && up && !inside}");
                Expect(!card || (pn.Cards[0].Key == "pn:crash" && pn.Cards.All(c => c.Key is not ("pn:fan" or "pn:ring" or "pn:light"))), $"{who}: MOON CRASH is not the first card");
                if (card && (first[k] == 0 || t < first[k])) first[k] = t;
                var row = pn.Rows.First(r => r.Key == "pn:crash");
                Expect(row.Detail == (!run ? "Next: run to the green side" : up && inside ? "You are safe" : "One hit kills · run to green"), $"{who}: row {row.Detail}");
                Expect(run || t < hit - 10_800 || pn.Shapes.Any(s => s.Kind == MsShapeKind.Poly), $"{who}: no green patch before the run");   // a sword fan covers it until 167.8
                Expect(!run || pn.Rows.All(r => r.Key != "pn:moon") && pn.Shapes.All(s => s.Kind != MsShapeKind.Poly), $"{who}: the green spot is still offered in the run stage");
                if (card)
                {
                    var l = pn.Shapes.Last(s => s.Kind == MsShapeKind.Line);
                    float len = Far(l.X, l.Z, l.X2, l.Z2), best = 999f;
                    for (float x = -34f; x <= 34f; x += 0.5f)
                        for (float z = -34f; z <= 34f; z += 0.5f)
                            if (x * x + z * z <= 34.2f * 34.2f && Far(safe.X, safe.Z, x, z) >= 53f) best = Math.Min(best, Far(l.X, l.Z, x, z));
                    Expect(Far(safe.X, safe.Z, l.X2, l.Z2) >= 52.9f && Far(0f, 0f, l.X2, l.Z2) <= 34.3f && len <= best + 0.05f, $"{who}: line of {len:0.0} m, nearest safe point {best:0.0} m");
                }
                if (t <= at[k] - 100 || t > at[k]) continue;
                p.TrySample(at[k], out float hx, out _, out float hz, out _);
                float far = Far(safe.X, safe.Z, hx, hz);
                bool died = up && Enumerable.Range(0, 12).Any(i => p.DeadAt(at[k] + i * 100, out _));
                if (died) { dead[k].Add($"{p.Name} {far:0.0}"); Expect(far < 52f, $"{who}: died {far:0.0} m from the centre = inside the drawn safe side"); }
                else if (up && far >= 52f) ok[k].Add($"{p.Name} {far:0.0}");
                else if (up) Console.WriteLine($"    {T(at[k])} {p.Name} lives, {far:0.0} m from the centre (outside the safe side)");
            }
            // A seek into the run stage: the moons' spawn is unknown, the cast alone must do.
            if (casts.Length > 0)
            {
                pn.Reset(); var s2 = new MsReplaySource(d) { ViewAs = p.Uuid, T = casts[0] + 3000 };
                s2.Fill(f); pn.Tick(f); seekOk &= pn.Rows.Any(r => r.Key == "pn:crash");
                pn.Reset(); s2.T = casts[0] - 2000; s2.Fill(f); pn.Tick(f); seekOk &= pn.Rows.All(r => r.Key != "pn:crash");
            }
        }
        Expect(seekOk, "seek into / before the crash");
        for (int k = 0; k < casts.Length; k++)
            Console.WriteLine($"# crash: cast {T(casts[k]).Trim()}, hit {at[k] / 1000f:0.00} (expected by the rules {(casts[k] + 6900) / 1000f:0.00}), centre ({centre[k].X:0.0},{centre[k].Z:0.0}), " +
                              $"first card {first[k] / 1000f:0.0} = {(at[k] - first[k]) / 1000f:0.00} s before; died, m from the centre: {string.Join(", ", dead[k])}; safe: {string.Join(", ", ok[k])}");
        if (d.Path.Contains("20261228_194707"))
        {
            Expect(casts.Length == 2 && Math.Abs(at[0] - 178_880) <= 20 && Math.Abs(at[1] - 520_980) <= 20, "hits at 178.88 and 520.98");
            Expect(casts.Length == 2 && Far(centre[0].X, centre[0].Z, -9.6f, 33.4f) < 0.2f && Far(centre[1].X, centre[1].Z, 9.6f, -33.4f) < 0.2f, "centres");
            for (int k = 0; k < casts.Length; k++) Expect(at[k] - first[k] <= 5900, $"card {(at[k] - first[k]) / 1000f:0.00} s before the hit");
            Expect(ok.Length == 2 && ok[1].Any(s => s.StartsWith("Teava")) && ok[1].Any(s => s.StartsWith("Cecil")), "Teava and Cecil inside the safe side");
        }
        CrashCases();
    }

    private static void CrashCases()
    {
        const long me = (1L << 16) | 640;
        var pn = new PolarNight(); var f = new MsFrame { Self = me };
        // Moons as (base, bearing); start: light W (-90), dark S (180).
        void Tick(long now, float x, float z, (int Base, float Deg)[] moons, bool cast = false, bool dead = false, int stacks = 0, bool hole = false)
        {
            f.Clear(); f.Now = now; f.SelfHp = 300_000;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = PolarNight.Core, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, X = x, Z = z, Dead = dead });
            for (int i = 0; i < moons.Length; i++)
                f.Ents.Add(new MsEnt { Uuid = 100 + i, Base = moons[i].Base, HasPos = true, X = 35f * MathF.Sin(moons[i].Deg * MathF.PI / 180f), Z = 35f * MathF.Cos(moons[i].Deg * MathF.PI / 180f), Yaw = 0f });
            if (cast) f.Casts.Add(new MsCast { Caster = 10, Base = PolarNight.Caster, Skill = PolarNight.CCrash, Tick = now });
            if (stacks > 0) f.Buffs.Add(new MsBuff { Target = me, Id = PolarNight.BCorrosion, Layer = stacks, Start = now, Dur = 15_000 });
            if (hole) { f.Ents.Add(new MsEnt { Uuid = 50, Base = PolarNight.HoleBase, HasPos = true, X = x, Z = z }); f.Buffs.Add(new MsBuff { Target = 50, Id = PolarNight.BHole, Start = now }); }
            pn.Tick(f);
        }
        string Out() => string.Join(" ; ", pn.Rows.Where(r => r.Key == "pn:crash").Select(r => $"{r.Label} | {r.Detail} | colour {r.Color} until {r.End}")
            .Concat(pn.Cards.Select(c => $"[{c.Headline} / {c.Line} until {c.End} colour {c.Color}]"))
            .Append("map " + string.Join(",", pn.Shapes.Select(q => $"{q.Kind}{q.Color}{(q.Dashed ? "~" : "")}{q.Label}"))));
        void Case(string name, bool ok) { Console.WriteLine($"  {name,-26} {Out()}"); Expect(ok, name); }
        MsRow? Row() => pn.Rows.FirstOrDefault(r => r.Key == "pn:crash");
        bool Card() => pn.Cards.Any(c => c.Key == "pn:crash");
        MsShape Side() => pn.Shapes.FirstOrDefault(s => s.Kind == MsShapeKind.Ring);
        var none = Array.Empty<(int, float)>();
        (int, float)[] M(float l, float k) => new[] { (PolarNight.LightMoon, l), (PolarNight.DarkMoon, k) };
        void Start((int, float)[] moons) { pn.Reset(); Tick(1000, 0f, 0f, none); Tick(2000, 0f, 0f, moons); }

        Start(M(-90, 180));
        Tick(32_700, 0f, 0f, M(-90, 180));
        Case("12.1 s left", Row() == null && Side().Kind != MsShapeKind.Ring);
        Tick(33_000, 0f, 0f, M(-90, 180));
        Case("11.8 s left", Row() is { Color: 0, End: 44_800 } && Side() is { Dashed: true, Fill: < 0.2f } && !Card() && pn.Shapes.Any(s => s.Label == "12S")
             && pn.Shapes.Count(s => s.Kind == MsShapeKind.Arc) == 1 && pn.Shapes.All(s => s.Kind != MsShapeKind.Line));
        Tick(38_200, 0f, 0f, M(-90, 180), cast: true);
        Case("cast moves the hit", Row()?.End == 45_100 && !Card());
        Tick(39_200, 0f, 0f, M(-90, 180));
        Case("5.9 s left", !Card() && Row()?.Color == 0);
        Tick(39_300, 0f, 0f, M(-90, 180), stacks: 7, hole: true);
        Case("run, first of all cards", pn.Cards.Count == 3 && pn.Cards[0].Key == "pn:crash" && pn.Cards[1].Key == "pn:hole:out" && Row()?.Color == 3 && !Side().Dashed && pn.Shapes.All(s => s.Kind != MsShapeKind.Poly)
             && pn.Shapes.Count(s => s.Kind == MsShapeKind.Arc) == 2 && pn.Shapes.Any(s => s.Kind == MsShapeKind.Line));
        Tick(40_000, 0f, 0f, M(-80, -160), dead: true);
        Case("dead", !Card() && Row()?.Detail != "You are safe" && pn.Shapes.All(s => s.Kind is not (MsShapeKind.Line or MsShapeKind.Arc)));
        Tick(40_100, 6f, -20f, M(-80, -160));
        Case("inside the safe side", !Card() && Row() is { Color: PolarNight.CSoak, Detail: "You are safe" });
        Tick(40_200, 5f, -14f, M(-80, -160));
        Case("left it again", Card() && Row()?.Color == 3);
        Tick(45_500, 5f, -17f, M(-16, -29));
        Case("over", Row() == null && !Card() && Side().Kind != MsShapeKind.Ring);

        Start(M(-90, 180));
        Tick(39_100, 0f, 0f, M(-90, 180), cast: true);
        var before = Side();
        Tick(40_900, 0f, 0f, M(-90, 170));
        Case("the other way round", pn.Moons.Any(m => m.Dir == -1) && before.Z > 30f && Side().Z < -30f && Card());
        Start(M(-90, 180));
        Tick(41_000, 0f, 0f, M(-90, 180));
        Case("no cast, moons stand", Row() == null && !Card());
        Tick(41_100, 0f, 0f, M(-85, -170));
        Case("no cast, moons run", Row()?.End == 44_800 && Card());
        var three = new[] { (PolarNight.LightMoon, -90f), (PolarNight.DarkMoon, 180f), (PolarNight.LightMoon, 0f) };
        Start(three);
        Tick(39_100, 0f, 0f, three, cast: true); Tick(41_000, 0f, 0f, three);
        Case("three moons", Row() == null && !Card() && Side().Kind != MsShapeKind.Ring);
        var one = new[] { (PolarNight.LightMoon, -90f) };
        Start(one);
        Tick(39_100, 0f, 0f, one, cast: true); Tick(41_000, 0f, 0f, one);
        Case("one moon", Row() == null && !Card());
        Start(M(-90, 180));
        Tick(20_000, 0f, 0f, M(-90, 180)); Tick(20_500, 0f, 0f, none); Tick(22_000, 0f, 0f, none); Tick(23_000, 0f, 0f, M(-90, 180)); Tick(33_000, 0f, 0f, M(-90, 180));
        Case("out of the scan for 2.5 s", Row()?.End == 44_800);
    }
}
