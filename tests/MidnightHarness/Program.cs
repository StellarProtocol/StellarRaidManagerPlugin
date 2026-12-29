using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Offline harness: plays a recording through MsReplaySource + MidnightSun at 10 Hz (the replay tick) and prints, in recording
// time, every row whose label / detail changes, every card that appears / goes, a map-mark summary when it changes, and the
// rules' own [MechMidnight] lines. Args: <recording> [view-as player name | --all-cards] [--lang xx] [--seek-test].
// Phase III: [view-as player name] --polar, --polar-check (Polar.cs) or --polar-cards (Polar.Conflicts.cs).
// Card chimes: [view-as player name] --chimes (Midnight Sun, Polar Night, Barren Courtyard), --chime-check alone (Chime.cs).
// Cavern Zero: <recording> [view-as player name] --cavern, <any recording> --cavern-check (Cavern.cs, Cavern.Cases.cs).
// Moonveil Valor Cyclone explosion: <recording> --cyclone-check (Cyclone.cs).
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Contains("--chime-check")) return Chime.Check();
        if (args.Length < 1) { Console.WriteLine("usage: MidnightHarness <mechrec.jsonl[.gz]> [viewAsName|--all-cards] [--lang en]"); return 1; }
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Contains("--cyclone-check")) return Cyclone.Check(args.First(a => !a.StartsWith("--")));
        string lang = "en";
        for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--lang") lang = args[i + 1];
        string langDir = Path.Combine(AppContext.BaseDirectory, "../../../../../Lang");
        McText.Loc = new JsonLoc(langDir, lang);

        if (args.Contains("--chimes")) MechReplayLoader.HarnessAddBarren();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var d = MechReplayLoader.Load(args[0], CancellationToken.None)!;
        Console.WriteLine($"# loaded {Path.GetFileName(args[0])}: scene {d.Scene}, {d.DurationMs / 1000} s, {d.Players.Length} players, " +
                          $"{d.MsBuffs.Length} rule buffs, {d.MsCasts.Length} rule casts, {d.Warns.Length} warns in {sw.ElapsedMilliseconds} ms");

        if (args.Contains("--events"))                     // the "Jump to" entries (kind, number, time)
        {
            foreach (var e in d.Events) Console.WriteLine($"{T(e.T)} EVENT kind {e.Kind} #{e.N}");
            return 0;
        }
        if (args.Contains("--all-cards")) { AllCards(d); return 0; }
        if (args.Contains("--dummies"))                    // replay "mechanic dummies": dummy-targeted buff records by dummy base
        {
            foreach (var g in d.Debuffs.Where(r => ((r.Target >> 6) & 31) == 11)
                                       .GroupBy(r => (d.Ent(r.Target)?.Base ?? -1, r.Id)).OrderBy(g => g.Key))
            {
                var owners = g.Select(r => d.Ent(r.Target)?.Own ?? 0).Distinct().Select(o => o == 0 ? "0" : $"type{(o >> 6) & 31}");
                var fires = g.Select(r => r.Fire == r.Target ? "self" : r.Fire == 0 ? "0" : $"type{(r.Fire >> 6) & 31}").Distinct();
                Console.WriteLine($"dummy {g.Key.Item1,-9} buff {g.Key.Item2,-8} ×{g.Count(),-5} dummies {g.Select(r => r.Target).Distinct().Count(),-3} " +
                                  $"own [{string.Join(",", owners)}] fire [{string.Join(",", fires)}]");
            }
            return 0;
        }
        long view = 0;
        if (args.Length > 1 && !args[1].StartsWith("--"))
            view = d.Players.FirstOrDefault(p => p.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase))?.Uuid ?? 0;
        if (args.Contains("--chimes")) return Chime.Play(d, view);
        if (args.Contains("--cavern-check")) return Cavern.Check(d, args[0]);
        if (args.Contains("--cavern")) { Cavern.Play(d, view); return 0; }
        if (args.Contains("--polar-check")) return Polar.Check(d);
        if (args.Contains("--polar-cards")) return Polar.Conflicts(d);
        if (args.Contains("--polar")) { Polar.Play(d, view); return 0; }
        Play(d, view, verbose: true, args.Contains("--seek-test"));
        return 0;
    }

    private static readonly Regex Tags = new("<[^>]+>");
    private static string Plain(string s) => Tags.Replace(s, "");
    private static string T(int ms) => $"{ms / 1000,4}.{ms % 1000 / 100}";

    private static Dictionary<string, List<int>> Play(ReplayData d, long view, bool verbose, bool seekTest = false)
    {
        var src = new MsReplaySource(d) { ViewAs = view };
        var ms = new MidnightSun();
        var f = new MsFrame();
        int now = 0;
        if (verbose) ms.Log = s => Console.WriteLine($"{T(now)}   [MechMidnight] {s}");
        var rows = new Dictionary<string, string>();
        var cards = new Dictionary<string, string>();
        var firstCard = new Dictionary<string, List<int>>();
        string mapSig = "";
        bool seeked = false;
        var seen = new HashSet<string>();
        if (verbose) Console.WriteLine($"# view as: {(view == 0 ? d.Ent(d.Local)?.Name + " (recorder)" : d.Ent(view)?.Name)}");
        for (int t = 0; t <= d.DurationMs; t += 100)
        {
            now = t;
            src.T = t;
            if (src.Jumped) ms.Reset();
            src.Fill(f);
            ms.Tick(f);
            if (seekTest && t == 300_000 && !seeked) { src.T = 290_000; ms.Reset(); src.Fill(f); ms.Tick(f); seeked = true; Console.WriteLine($"{T(t)} # seek back to 290 s"); t = 290_000; }
            seen.Clear();
            foreach (var r in ms.Rows)
            {
                seen.Add(r.Key);
                string text = $"{Plain(r.Label)} | {Plain(r.Detail)}";
                if (rows.TryGetValue(r.Key, out var old) && old == text) continue;
                rows[r.Key] = text;
                if (verbose)
                    Console.WriteLine($"{T(t)} ROW  {r.Key,-10} {text}{(r.End > r.Start ? $"  [timer {(r.End - t) / 1000f:0.0}s]" : "")}");
            }
            foreach (var k in rows.Keys.Where(k => !seen.Contains(k)).ToList())
            { rows.Remove(k); if (verbose) Console.WriteLine($"{T(t)} ROW- {k}"); }
            seen.Clear();
            foreach (var c in ms.Cards)
            {
                seen.Add(c.Key);
                string text = $"{c.Caption} / {c.Headline} / {Plain(c.Line)}";
                if (cards.TryGetValue(c.Key, out var old) && old == text) continue;
                cards[c.Key] = text;
                if (!firstCard.TryGetValue(c.Key, out var l)) firstCard[c.Key] = l = new List<int>();
                if (l.Count == 0 || t - l[^1] > 2000) l.Add(t);
                if (verbose)
                    Console.WriteLine($"{T(t)} CARD {c.Key,-12} {text}{(c.End > c.Start ? $"  [{(c.End - t) / 1000f:0.0}s]" : "")}");
            }
            foreach (var k in cards.Keys.Where(k => !seen.Contains(k)).ToList())
            { cards.Remove(k); if (verbose) Console.WriteLine($"{T(t)} CARD- {k}"); }
            string sig = string.Join(" ", ms.Shapes.Where(s => s.Kind != MsShapeKind.Text).GroupBy(s => s.Kind + (s.Dashed ? "~" : "") + (s.Ghost ? "ghost" : "") + "c" + s.Color)
                                                 .OrderBy(g => g.Key).Select(g => $"{g.Key}×{g.Count()}"))
                         + (ms.StaticKey.Length > 0 ? $" static×{ms.Static.Count}" : "")
                         + (ms.Shapes.Any(s => s.Kind == MsShapeKind.Sun) ? " suns[" + string.Join(",", ms.Shapes.Where(s => s.Kind == MsShapeKind.Sun).Select(s => s.Label ?? "-")) + "]" : "");
            if (verbose && sig != mapSig) { mapSig = sig; Console.WriteLine($"{T(t)} MAP  {(sig.Length > 0 ? sig : "-")}"); }
        }
        return firstCard;
    }

    // Every player as "View as": which cards each one would have seen, when.
    private static void AllCards(ReplayData d)
    {
        var all = new SortedDictionary<string, List<string>>();
        foreach (var p in d.Players)
        {
            var fc = Play(d, p.Uuid, verbose: false);
            foreach (var kv in fc)
            {
                if (!all.TryGetValue(kv.Key, out var l)) all[kv.Key] = l = new List<string>();
                foreach (int t in kv.Value) l.Add($"{t / 1000}s {p.Name}");
            }
        }
        foreach (var kv in all)
            Console.WriteLine($"{kv.Key,-14} {kv.Value.Count,3}×  " + string.Join(", ", kv.Value.OrderBy(s => int.Parse(s.Split('s')[0])).Take(40)));
    }

    private sealed class JsonLoc : ILocalization
    {
        private readonly Dictionary<string, string> _map = new(), _en = new();
        public JsonLoc(string dir, string lang)
        {
            Load(Path.Combine(dir, "en.json"), _en);
            Load(Path.Combine(dir, lang + ".json"), _map);
            Language = lang;
        }
        private static void Load(string path, Dictionary<string, string> into)
        {
            foreach (var p in JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) into[p.Name] = p.Value.GetString()!;
        }
        public string Language { get; }
        public event Action? LanguageChanged { add { } remove { } }
        public string T(string key) => _map.TryGetValue(key, out var v) ? v : _en.TryGetValue(key, out v) ? v : key;
        public string TFormat(string key, params object[] args)
        {
            string t = T(key);
            try { return string.Format(t, args); } catch { return t; }
        }
    }
}

// The plugin's tracker computes the Phase I phantom waves at load (MechanicCalloutTracker.PrepareReplay); not needed here.
internal sealed partial class MechanicCalloutTracker
{
    internal static void PrepareReplay(ReplayData d) { }
}
