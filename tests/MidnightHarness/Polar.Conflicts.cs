using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// --polar-cards: the whole recording with every Polar Night mechanic, for every player: which two cards are SHOWN together (the
// HUD shows the first two), when and to whom; and cards that point at something the map does not show.
internal static partial class Polar
{
    public static int Conflicts(ReplayData d)
    {
        var open = new Dictionary<(string What, string Who), (int From, int To)>();
        var all = new List<(string What, string Who, int From, int To)>();
        foreach (var p in d.Players)
        {
            var src = new MsReplaySource(d) { ViewAs = p.Uuid };
            var pn = new PolarNight(); var f = new MsFrame();
            for (int t = 0; t <= d.DurationMs; t += 100)
            {
                src.T = t; if (src.Jumped) pn.Reset();
                src.Fill(f); pn.Tick(f);
                var cards = pn.Cards.Take(2).Select(c => c.Headline.StartsWith("DARK CORROSION") ? "DARK CORROSION " + c.Line : c.Headline).ToArray();
                if (cards.Length == 2) Note(cards[0] + "  +  " + cards[1]);
                if (pn.Cards.Count > 2) Note("(third card hidden: " + pn.Cards[2].Headline + ")");
                bool Has(string k) => pn.Cards.Take(2).Any(c => c.Key == k);
                if ((Has("pn:fan") || Has("pn:ring")) && pn.Shapes.All(s => s.Kind != MsShapeKind.Poly)) Note("map: 'green spot' card without a green spot");
                if (Has("pn:cor:light") && !pn.Lights.Any(l => l.Present)) Note("map: 'Get into a light' without any light");
                foreach (var s in pn.Shapes.Where(s => s.Kind == MsShapeKind.Line))
                {
                    if (pn.Holes.Any(h => h.Live && Far(h.X, h.Z, s.X2, s.Z2) <= 13f)) Note("map: green line ends in a black hole");
                    if (pn.Shapes.Any(q => q.Kind == MsShapeKind.Fan && q.R == 35f && q.Fill > 0f && Miss(q, s.X2, s.Z2) <= 0f)) Note($"map: {cards.FirstOrDefault()} line ends in a locked moon fan");
                    if (pn.Shapes.Any(q => q.Kind == MsShapeKind.Ring && q.RIn == 45f && Miss(q, s.X2, s.Z2) <= 0f)) Note($"map: {cards.FirstOrDefault()} line ends in a moon ring");
                }
                if (pn.Shapes.Count(s => s.Kind == MsShapeKind.Line) > 1) Note("map: two green lines");

                void Note(string what)
                {
                    var k = (what, p.Name);
                    if (open.TryGetValue(k, out var o)) { if (t - o.To <= 300) { open[k] = (o.From, t); return; } all.Add((what, p.Name, o.From, o.To)); }
                    open[k] = (t, t);
                }
            }
        }
        all.AddRange(open.Select(o => (o.Key.What, o.Key.Who, o.Value.From, o.Value.To)));
        foreach (var g in all.GroupBy(a => a.What).OrderBy(g => g.Key))
        {
            Console.WriteLine($"{g.Key}   {g.Sum(a => a.To - a.From + 100) / 1000f:0.0} s");
            foreach (var a in g.OrderBy(a => a.From)) Console.WriteLine($"    {T(a.From).Trim()}-{T(a.To + 100).Trim()} {a.Who}");
        }
        return 0;
    }
}
