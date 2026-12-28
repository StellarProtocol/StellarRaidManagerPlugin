using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// Black holes (Mechanics/Polar/PolarNight.Holes.cs) part of --polar-check: the life of every hole as the rules saw it next to
// the recorded one, the rows / cards of EVERY player against expectations taken straight from the recording, the facts read by
// hand from mechrec_13031_20261228_194707_replay, and hand-made frames for what that recording does not hold.
internal static partial class Polar
{
    private sealed class Life { public long Uuid; public int Spawn = -1, Armed = -1, Fired = -1, Gone = -1; public bool Reverted; }

    private static void HoleCheck(ReplayData d)
    {
        // Recorded truth: spawn = the cast, armed / gone = 829713 added / removed.
        var rec = d.MsCasts.Where(c => c.Skill == PolarNight.CHole).Select(c =>
        {
            var b = d.MsBuffs.FirstOrDefault(x => x.Id == PolarNight.BHole && x.Target == c.Caster);
            return new Life { Uuid = c.Caster, Spawn = c.T, Armed = b.Id != 0 ? b.Start : -1, Gone = b.Id != 0 ? b.End : -1 };
        }).ToList();
        var tanks = d.Players.Where(p => PolarNight.IsTankClass(p.ClassAt(d.DurationMs))).ToList();
        Console.WriteLine($"# holes: {rec.Count} recorded; class known for {d.Players.Count(p => p.ClassT.Length > 0)}/{d.Players.Length} players, tanks: {string.Join(", ", tanks.Select(p => p.Name))}");

        List<Life>? first = null;
        int outTicks = 0, waitTicks = 0, rowTicks = 0;
        foreach (var p in d.Players)
        {
            var src = new MsReplaySource(d) { ViewAs = p.Uuid };
            var pn = new PolarNight(); var f = new MsFrame();
            var seen = new Dictionary<long, Life>();
            var mine = d.MsBuffs.Where(b => b.Target == p.Uuid && b.Id == PolarNight.BCorrosion).ToArray();
            int ten = -1;                                    // last tick with 10 stacks: that body reads as alive for a while
            for (int t = 0; t <= d.DurationMs; t += 100)
            {
                src.T = t; if (src.Jumped) pn.Reset();
                src.Fill(f); pn.Tick(f);
                foreach (var h in pn.Holes)
                {
                    if (!seen.TryGetValue(h.Uuid, out var l)) seen[h.Uuid] = l = new Life { Uuid = h.Uuid, Spawn = (int)h.Spawn };
                    if (h.Armed && l.Armed < 0) l.Armed = t;
                    if (h.Fired != 0 && l.Fired < 0) l.Fired = t;
                    if (h.Fired == 0 && l.Fired >= 0) { l.Fired = -1; l.Reverted = true; }
                    if (!h.Present && l.Gone < 0) l.Gone = t;
                }
                var cor = mine.LastOrDefault(b => b.Start <= t && t < b.End);
                if (cor.Layer >= 10) ten = t;
                var live = pn.Holes.Where(h => h.Present && h.Fired == 0).ToList();
                var row = pn.Rows.FirstOrDefault(r => r.Key == "pn:hole");
                string at = $"{T(t)} {p.Name}";
                Expect(row != null == live.Count > 0, $"{at}: hole row {row != null}, {live.Count} holes");
                if (row != null)
                {
                    rowTicks++;
                    Expect((row.Right.Length > 0 ? row.Right : row.Detail).Contains(live.Count.ToString()), $"{at}: row says {row.Detail} / {row.Right}, {live.Count} holes");
                }
                if (ten >= 0 && t - ten < 15_000 && t != ten) continue;                   // checked by the hand-made case
                bool up = t >= p.SpawnT && t < p.DespawnT && !p.DeadAt(t, out _) && cor.Layer < 10;
                bool pos = p.TrySample(t, out float x, out _, out float z, out _);
                float D(PolarNight.Hole h) => MathF.Sqrt((x - h.X) * (x - h.X) + (z - h.Z) * (z - h.Z));
                bool tank = tanks.Contains(p), stacks = cor.Layer >= 6 && t < cor.Create + 15_000;
                bool wantOut = up && pos && !tank && live.Any(h => D(h) <= 13f);
                bool wantWait = up && pos && tank && stacks && live.Any(h => D(h) <= 16f);
                var card = pn.Cards.FirstOrDefault(c => c.Key == "pn:hole:out");
                Expect(card != null == wantOut, $"{at}: BLACK HOLE card {card != null}, expected {wantOut}");
                Expect(pn.Cards.Any(c => c.Key == "pn:hole:wait") == wantWait, $"{at}: DON'T SOAK card, expected {wantWait}");
                Expect(pn.Shapes.Any(s => s.Color == PolarNight.CRed && s.R == 13f) == (wantOut || (up && pos && tank && stacks && live.Any(h => D(h) <= 13f))), $"{at}: red hole");
                if (wantOut) outTicks++;
                if (wantWait) waitTicks++;
            }
            var lives = seen.Values.OrderBy(l => l.Spawn).ToList();
            if (first == null) first = lives;
            else Expect(lives.Count == first.Count && lives.Zip(first).All(z => z.First.Uuid == z.Second.Uuid && z.First.Fired == z.Second.Fired && z.First.Gone == z.Second.Gone),
                        $"{p.Name} sees other holes than {d.Players[0].Name}");
        }
        first ??= new List<Life>();
        Expect(first.Count == rec.Count, $"{first.Count} holes in the rules, {rec.Count} recorded");
        Console.WriteLine("    hole          spawn   armed (829713)   fired    gone (829713 off)   gone - fired");
        int unfired = 0;
        foreach (var l in first)
        {
            var r = rec.First(x => x.Uuid == l.Uuid);
            Console.WriteLine($"    {l.Uuid,-10} {T(l.Spawn)} {T(l.Armed)} ({T(r.Armed)})  {(l.Fired < 0 ? "     -" : T(l.Fired))}  {T(l.Gone)} ({T(r.Gone)})  " +
                              $"{(l.Fired < 0 ? "never seen firing" : $"{(l.Gone - l.Fired) / 1000f:0.0}")}{(l.Reverted ? "  REVERTED" : "")}");
            Expect(l.Spawn == r.Spawn, $"hole {l.Uuid} spawn {l.Spawn}, recorded {r.Spawn}");
            Expect(r.Armed - r.Spawn is >= 3000 and <= 3750, $"hole {l.Uuid} 829713 at spawn + {r.Armed - r.Spawn}");
            Expect(l.Armed - l.Spawn >= 3000 && l.Armed <= r.Armed + 100, $"hole {l.Uuid} armed at spawn + {l.Armed - l.Spawn}, 829713 at + {r.Armed - r.Spawn}");
            Expect(l.Gone - r.Gone is >= 0 and <= 100, $"hole {l.Uuid} gone {l.Gone}, recorded {r.Gone}");
            Expect(!l.Reverted, $"hole {l.Uuid} was called fired too early");
            if (l.Fired < 0) unfired++;
            else Expect(r.Gone - l.Fired is >= 2500 and <= 3500, $"hole {l.Uuid} fired {(r.Gone - l.Fired) / 1000f:0.0} s before it went");
        }
        Console.WriteLine($"# holes: {first.Count - unfired} fired as recorded, {unfired} went without a fire signal; row {rowTicks / 10f / d.Players.Length:0.0} s, " +
                          $"BLACK HOLE card {outTicks / 10f:0.0} s, DON'T SOAK card {waitTicks / 10f:0.0} s (all players)");
        if (d.Path.Contains("20261228_194707"))
        {
            HoleFacts(first);
            Expect(d.Players.All(p => p.ClassT.Length > 0) && tanks.Count == 3, "class of every player, 3 tanks");
        }
        HoleCases();
    }

    // Read by hand from the recording (task 2026-12-28).
    private static void HoleFacts(List<Life> h)
    {
        Expect(h.Count == 24, $"{h.Count} holes, expected 24");
        if (h.Count != 24) return;
        double[] sets = { 119.5, 193.4, 247.2, 461.5, 535.5, 587.7 };
        for (int s = 0; s < 6; s++)
        {
            Expect(Math.Abs(h[4 * s].Spawn / 1000.0 - sets[s]) <= 0.06, $"set {s + 1} first spawn {h[4 * s].Spawn}");
            Expect(h[4 * s + 3].Spawn - h[4 * s].Spawn < 1500, $"set {s + 1} is not 4 holes together");
        }
        var third = h.Skip(8).Take(4).ToList();
        Expect(third.All(l => l.Gone > 283_000 && (l.Fired < 0 || l.Fired >= 283_000)), "set 3 did not stay whole until 283");
        double[] gone = { 125.7, 128.6, 126.2, 126.4 };
        for (int i = 0; i < 4; i++) Expect(Math.Abs(h[i].Gone / 1000.0 - gone[i]) <= 0.11, $"set 1 hole {i + 1} gone {h[i].Gone}");
    }

    private static void HoleCases()
    {
        const long me = (1L << 16) | 640, ally = (2L << 16) | 640, a = (3L << 16) | 704, b2 = (4L << 16) | 704;
        var pn = new PolarNight(); var f = new MsFrame { Self = me };
        long seq = 0;
        void Tick(long now, float x, bool tank = false, int stacks = 0, bool dead = false, float allyX = 200f, bool allyTank = false, bool armed = false,
                  bool cast = false, long own = 0, long hit = 0, bool two = false, long fire = 0, long corStart = 0)
        {
            f.Clear(); f.Now = now;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = PolarNight.Core, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, X = x, Tank = tank, Dead = dead });
            f.Ents.Add(new MsEnt { Uuid = ally, IsPlayer = true, HasPos = true, X = allyX, Tank = allyTank });
            f.Ents.Add(new MsEnt { Uuid = a, Base = PolarNight.HoleBase, HasPos = true, Own = own });
            if (two) f.Ents.Add(new MsEnt { Uuid = b2, Base = PolarNight.HoleBase, HasPos = true, X = 24f });
            if (cast) f.Casts.Add(new MsCast { Caster = a, Skill = PolarNight.CHole, Tick = now });
            if (cast && two) f.Casts.Add(new MsCast { Caster = b2, Skill = PolarNight.CHole, Tick = now });
            if (armed) f.Buffs.Add(new MsBuff { Target = a, Id = PolarNight.BHole, Start = 4100 });
            if (armed && two) f.Buffs.Add(new MsBuff { Target = b2, Id = PolarNight.BHole, Start = 4100 });
            if (stacks > 0) f.Buffs.Add(new MsBuff { Target = me, Id = PolarNight.BCorrosion, Layer = stacks, Start = corStart != 0 ? corStart : now, Dur = 15_000, Fire = fire });
            if (hit != 0) f.Hits.Add(new MsHit { Seq = ++seq, Target = hit, Tick = now });
            pn.Tick(f);
        }
        string Out() => string.Join(" ; ", pn.Rows.Where(r => r.Key == "pn:hole").Select(r => $"{r.Label} | {r.Detail} | {(r.Right.Length > 0 ? r.Right : $"until {r.End}")} bar {r.Bar}")
            .Concat(pn.Cards.Where(c => c.Key.StartsWith("pn:hole")).Select(c => $"[{c.Headline} / {c.Line}{(c.Now ? " NOW" : c.End > c.Start ? $" until {c.End}" : "")}]"))
            .Append("map " + string.Join(",", pn.Shapes.Select(s => s.Kind == MsShapeKind.Text ? s.Label : $"c{s.Color}{(s.Dashed ? "~" : "")}"))));
        void Case(string name, bool ok) { Console.WriteLine($"  {name,-26} {Out()}"); Expect(ok, name); }
        bool Card(string k) => pn.Cards.Any(c => c.Key == "pn:hole:" + k);
        bool Map(int colour) => pn.Shapes.Any(s => s.Color == colour);

        Tick(1000, 0f, cast: true, own: me);
        Case("player's own dummy", pn.Holes.Count == 0 && pn.Rows.Count == 0);
        Tick(1000, 20f, cast: true);
        Case("waiting, outside", pn.Holes.Count == 1 && !Card("out") && pn.Rows[0].End == 4100 && pn.Shapes.Any(s => s.Label == "3.1S"));
        Tick(2000, 5f);
        Case("waiting, inside", Card("out") && !pn.Cards[0].Now && pn.Cards[0].End == 4100 && Map(PolarNight.CRed) && pn.Shapes.Any(s => s.Label == "2.1S"));
        Tick(2100, 5f, dead: true);
        Case("waiting, dead inside", !Card("out") && !Map(PolarNight.CRed));
        Tick(2200, 5f, tank: true);
        Case("waiting, tank inside", pn.Cards.Count == 0 && Map(PolarNight.CSoak) && !Map(PolarNight.CRed));
        Tick(2300, 20f, allyX: 3f, allyTank: true);
        Case("ally tank inside", pn.Cards.Count == 0 && Map(PolarNight.CSoak));
        Tick(4200, 5f, armed: true);
        Case("armed, inside", Card("out") && pn.Cards[0].Now && pn.Rows[0].Right.Length > 0 && pn.Rows[0].Bar == 1f);
        Tick(4300, 15f, tank: true, stacks: 8, armed: true, corStart: 1);
        Case("tank 8 stacks, 2 m out", Card("wait") && !Map(PolarNight.CRed));
        Tick(4400, 12f, tank: true, stacks: 8, armed: true, corStart: 1);
        Case("tank 8 stacks, inside", Card("wait") && Map(PolarNight.CRed));
        Tick(4500, 17f, tank: true, stacks: 8, armed: true, corStart: 1);
        Case("tank 8 stacks, 4 m out", !Card("wait"));
        Tick(4600, 12f, tank: true, stacks: 5, armed: true, corStart: 1);
        Case("tank 5 stacks, inside", !Card("wait") && Map(PolarNight.CSoak));
        Tick(4700, 20f, allyX: 2f, armed: true, hit: ally);
        Case("fired by a hit", pn.Holes[0].Fired == 4700 && pn.Rows.Count == 0 && Map(PolarNight.CSpent) && pn.Shapes.Count == 1);
        Tick(4800, 5f, armed: true);
        Case("inside a fired one", !Card("out"));
        Tick(9300, 5f, armed: true);
        Case("still there: taken back", pn.Holes[0].Fired == 0 && Card("out"));

        pn.Reset();
        Tick(1000, 60f, cast: true, two: true);
        Tick(4200, 14f, allyX: 5f, armed: true, two: true, hit: ally);
        Tick(4300, 11f, allyX: 5f, armed: true, two: true, hit: me);
        Case("2nd victim, same shot", pn.Holes.Count(h => h.Fired != 0) == 1);
        Tick(4400, 11f, armed: true, two: true, stacks: 4, fire: a);
        Tick(6400, 20f, armed: true, two: true, stacks: 8, fire: a);
        Case("+4 from the other hole", pn.Holes.All(h => h.Fired != 0));

        pn.Reset();
        Tick(1000, 5f, cast: true);
        Tick(4200, 5f, armed: true, stacks: 10);
        Case("10 stacks inside", !Card("out") && !Map(PolarNight.CRed));
        Tick(5300, 5f, armed: true);
        Case("its body, reads alive", !Card("out") && !Map(PolarNight.CRed));
        Tick(5400, 9f, armed: true);
        Case("up and moving again", Card("out"));
    }
}
