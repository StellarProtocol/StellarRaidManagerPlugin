using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace Stellar.RaidManager;

// Cavern Zero (Mechanics/CavernZero). --cavern-check <recording> plays the 2026-12-29 kill as each of its 5 players at the live scan
// rate (200 ms) and the way the LIVE side delivers it: every warn / cast once, a Lockdown warn without a place, no Replay flag.
// Expectations come from the recorded buffs, positions and warns, not from the rules. Hand-made cases (Cavern.Cases.cs) first.
// --cavern <recording> [player] prints everything for one player. Any other recording: the rules must stay silent.
// Exit code 1 on any mismatch. NOT covered: the tracker's reading of the game, the painter, the HUD, the sound itself.
internal static partial class Cavern
{
    private const int Scan = 200;
    private static int _bad;
    private static void Expect(bool ok, string what) { Console.WriteLine($"  {(ok ? "ok      " : "MISMATCH")} {what}"); if (!ok) _bad++; }
    private static string S(double ms) => (ms / 1000).ToString("0.00");

    /// <summary>The replay frame cut down to what one live scan delivers.</summary>
    private sealed class LiveFeed
    {
        private readonly MsReplaySource _src; private long _w = -1, _c = -1;
        public readonly MsFrame F = new();
        public LiveFeed(ReplayData d, long view) => _src = new MsReplaySource(d) { ViewAs = view };
        public void Fill(int t)
        {
            _src.T = t; _src.Fill(F);
            F.Replay = false;
            F.Warns.RemoveAll(w => w.Seq <= _w); F.Casts.RemoveAll(c => c.Seq <= _c);
            for (int i = 0; i < F.Warns.Count; i++)
            {
                var w = F.Warns[i]; _w = Math.Max(_w, w.Seq);
                if (w.Show == CavernZero.WLockdown) { w.HasPos = false; w.X = w.Z = 0f; F.Warns[i] = w; }
            }
            foreach (var c in F.Casts) _c = Math.Max(_c, c.Seq);
        }
    }

    private static string Sig(CavernZero z) =>
        string.Join("|", z.Rows.Select(r => $"{r.Key} {r.Label} / {r.Detail} [{r.End}]")) + " # " + string.Join("|", z.Cards.Select(c => $"{c.Key} {c.Headline} / {c.Line} [{c.End}]"))
        + " # " + string.Join(" ", z.Shapes.GroupBy(s => s.Kind + (s.Dashed ? "~" : "") + s.Color).OrderBy(g => g.Key).Select(g => $"{g.Key}x{g.Count()}"));

    public static void Play(ReplayData d, long view)
    {
        long self = view != 0 ? view : d.Local;
        Console.WriteLine($"# as {d.Ent(self)?.Name}");
        var feed = new LiveFeed(d, view); var z = new CavernZero(); z.Reset();
        int now = 0; string last = "";
        z.Log = s => Console.WriteLine($"{now / 1000f,7:0.0}   [MechCavern] {s}");
        for (int t = 0; t <= d.DurationMs; t += Scan)
        {
            now = t; feed.Fill(t); z.Tick(feed.F);
            string sig = Sig(z);
            if (sig != last) Console.WriteLine($"{t / 1000f,7:0.0} {sig}");
            last = sig;
        }
    }

    private sealed class Truth
    {
        public readonly List<(int T, long U, int Id)> Adds = new();
        public readonly List<(int T, long Show, float X, float Z)> Warns = new();
        public int SceneChange = int.MaxValue;
    }

    private static Truth Raw(string path)
    {
        var r = new Truth();
        using var sr = new StreamReader(path.EndsWith(".gz") ? new GZipStream(File.OpenRead(path), CompressionMode.Decompress) : File.OpenRead(path));
        for (string? line; (line = sr.ReadLine()) != null;)
        {
            if (!(line.Contains("\"warn\"") || line.Contains("\"buff_add\"") || line.Contains("\"scene_change\""))) continue;
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement; int t = e.GetProperty("t").GetInt32();
            switch (e.GetProperty("ev").GetString())
            {
                case "warn": r.Warns.Add((t, e.GetProperty("show").GetInt64(), e.GetProperty("pos")[0].GetSingle(), e.GetProperty("pos")[2].GetSingle())); break;
                case "buff_add": r.Adds.Add((t + (int)(e.GetProperty("create").GetInt64() - e.GetProperty("srv").GetInt64()), e.GetProperty("u").GetInt64(), e.GetProperty("id").GetInt32())); break;
                case "scene_change": r.SceneChange = t; break;
            }
        }
        return r;
    }

    private static readonly int[] BossDead = { 223_900, 229_000 };        // recorded death 223.878, respawn 229.023

    public static int Check(ReplayData d, string path)
    {
        Cases();
        if (!d.IsCavern) return Silent(d);
        var truth = Raw(path);
        var players = d.Players.Where(p => p.SpawnT < 1000).ToArray();
        Console.WriteLine($"# {Path.GetFileName(path)}: {players.Length} players");
        Expect(players.Length == 5, "5 players");
        foreach (var p in players) One(d, truth, p);
        Others(d);
        Console.WriteLine(_bad == 0 ? "# cavern check OK" : $"# cavern check FAILED: {_bad} mismatches");
        return _bad == 0 ? 0 : 1;
    }

    private static bool Up(ReplayEnt p, int t) => t >= p.SpawnT && t < p.DespawnT && !p.DeadAt(t, out _);
    private static float D(float ax, float az, float bx, float bz) => MathF.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));

    private static void One(ReplayData d, Truth truth, ReplayEnt p)
    {
        Console.WriteLine($"as {p.Name}");
        var feed = new LiveFeed(d, p.Uuid); var z = new CavernZero(); z.Reset();
        var rep = new MsReplaySource(d) { ViewAs = p.Uuid }; var rz = new CavernZero(); var rf = new MsFrame();
        var chime = new CardChime(); var chimes = new List<(int T, string Key)>();
        var rows = new Dictionary<string, List<(int T, MsRow R)>>();
        var texts = new List<(int T, string Key, string Text)>();
        var cards = new List<(int T, string Key, string Head, string Line, long End)>();
        var circles = new Dictionary<long, (float X, float Z, string Label)>();        // hit time → the solid circle and its row text at the last scan
        var ld = truth.Warns.Where(w => w.Show == CavernZero.WLockdown).ToArray();
        var ring = truth.Warns.Single(w => w.Show == CavernZero.WRing);
        var scissors = truth.Warns.Where(w => w.Show == CavernZero.WScissors).ToArray();
        var sweeps = new Dictionary<int, string>();                                    // scan → what the scissors look like
        int same = 0, ticks = 0, late = 0, wrongCard = 0, wrongMove = 0, moves = 0, cones = 0, stuck = 0, lines8 = 0, ringTicks = 0; string first = "";
        var left = new List<string>(); var boss = d.Of(CavernZero.Boss)[0];
        for (int t = 0; t <= d.DurationMs; t += Scan)
        {
            feed.Fill(t); z.Tick(feed.F);
            rep.T = t; if (rep.Jumped) rz.Reset(); rep.Fill(rf); rz.Tick(rf);
            ticks++; if (Sig(z) == Sig(rz)) same++; else if (ld.Any(w => t >= w.T && t < w.T + 2 * Scan)) late++; else if (first == "") first = $"{S(t)}: {Sig(z)}  <>  {Sig(rz)}";
            var card = z.Cards.Count > 0 ? z.Cards[0] : null;
            chime.Observe(t, z.Active, card is { Quiet: false } ? card.Key : null, null);
            if (chime.Take(t) is { } ck) chimes.Add((t, ck));
            foreach (var r in z.Rows)
            {
                if (!rows.TryGetValue(r.Key, out var l)) rows[r.Key] = l = new();
                l.Add((t, r));
                string text = r.Label + (r.Detail.Length > 0 ? " / " + r.Detail : "");
                if (texts.LastOrDefault(x => x.Key == r.Key).Text != text) texts.Add((t, r.Key, text));
                if (r.Key == "cz:lock" && r.Detail.Length > 0 && (left.Count == 0 || left[^1] != r.Detail)) left.Add(r.Detail);
            }
            if (card != null) cards.Add((t, card.Key, card.Headline, card.Line, card.Key == "cz:scissors" ? scissors.Last(w => w.T <= t).T : card.End));   // two countdowns, one cast
            Expect2(z.Cards.Count <= 1);
            bool up = Up(p, t) && p.TrySample(t, out _, out _, out _, out _);
            p.TrySample(t, out float x, out _, out float zz, out _);

            // Expected danger cards, straight from the recorded warns and positions.
            var want = new List<(long Hit, string Key)>();
            if (up && !(t >= 223_878 && t < 229_023))
            {
                var c = ld.FirstOrDefault(w => t >= w.T && t < w.T + 6000);
                int ci = Array.FindIndex(ld, w => t >= w.T && t < w.T + 6000);
                if (ci >= 0 && c.T + 6000 - t <= 3000 && D(x, zz, c.X, c.Z) > 6f) want.Add((c.T + 6000, "cz:lockdown" + (ci + 1)));
                if (t >= ring.T && t < ring.T + 11_900 && D(x, zz, ring.X, ring.Z) < 15f) want.Add((ring.T + 11_900, "cz:ring"));
                foreach (var w in truth.Warns)
                {
                    int dur = w.Show == CavernZero.WScissors ? 3100 : w.Show == CavernZero.WChop ? 2570 : 0;
                    if (dur == 0 || t < w.T || t >= w.T + dur) continue;
                    boss.TrySample(t, out float bx, out _, out float bz, out float yaw);
                    double a = Math.Atan2(x - bx, zz - bz) - yaw * Math.PI / 180, r = D(x, zz, bx, bz);
                    bool inside = dur == 3100 ? r <= 11.25 && Math.Cos(a) >= Math.Cos(135 * Math.PI / 180)
                                              : Math.Cos(a) * r is >= 0 and <= 24 && Math.Abs(Math.Sin(a) * r) <= 1.6;
                    if (inside) want.Add(dur == 3100 ? (w.T + 1980, "cz:scissors") : (w.T + dur, "cz:chop"));   // hitting from the end of the floor on
                }
                foreach (var b in d.MsBuffs)
                    if (b.Id == CavernZero.BLock && b.Target == p.Uuid && b.Start <= t && t < b.End) want.Add((b.Create + b.Dur, "cz:lock"));
            }
            string wantKey = want.Count > 0 ? want.OrderBy(w => w.Hit).First().Key : "";
            string gotKey = card == null || !card.Danger ? "" : card.Key;
            if (gotKey is "cz:scissors" or "cz:chop") moves++;
            if (wantKey != gotKey) { wrongCard++; if (wantKey is "cz:scissors" or "cz:chop" || gotKey is "cz:scissors" or "cz:chop") wrongMove++; if (wrongCard < 6) Console.WriteLine($"           {S(t)} card want [{wantKey}] got [{gotKey}]"); }

            var fan = z.Shapes.Where(s => s.Kind == MsShapeKind.Fan && s.Half == 135f).ToArray();
            var srow = z.Rows.FirstOrDefault(r => r.Key == "cz:scissors");
            if (fan.Length > 0 || srow != null)
                sweeps[t] = $"{fan.Length} fan {(fan.Length > 0 ? fan[0].Yaw : 0):0.0}, {z.Shapes.Count(s => s.Label == "SAFE")} SAFE, {srow?.Label} to {S(srow?.End ?? 0)}";
            var solid = z.Shapes.Where(s => s.Kind == MsShapeKind.Circle && s.Color == CavernZero.CGreen && !s.Dashed).ToArray();
            if (solid.Length == 1) { var r = z.Rows.Single(r => r.Key == "cz:lockdown"); circles[r.End] = (solid[0].X, solid[0].Z, r.Label); }
            bool cone = z.Shapes.Any(s => s.Kind == MsShapeKind.Fan && s.Half == 45f);
            bool coneWarn = truth.Warns.Any(w => w.Show == CavernZero.WCone && t >= w.T && t < w.T + 1980) && !(t >= BossDead[0] && t < BossDead[1]);
            if (cone) cones++;
            if (cone != coneWarn) { _bad++; Console.WriteLine($"  MISMATCH {S(t)} cone on the map {cone}, warned {coneWarn}"); }
            if (t >= 74_000 && t < 85_000) { ringTicks++; if (z.Shapes.Count(s => s.Kind == MsShapeKind.Line && !s.Dashed) == 8 && z.Shapes.Count(s => s.Kind == MsShapeKind.Dot) == 8) lines8++; }
            if (((t >= BossDead[0] && t < BossDead[1]) || t >= truth.SceneChange + 1200) && (z.Rows.Count > 0 || z.Cards.Count > 0 || z.Shapes.Count > 0)) stuck++;
        }
        Expect(same + late == ticks && late <= 3, $"live feed and replay feed agree on {same} of {ticks} scans; {late} where a new circle has no place yet{(first == "" ? "" : ", first difference " + first)}");
        Expect(wrongCard == 0, $"the shown danger card is the expected one on every scan ({cards.Count(c => c.Key != "cz:refract")} scans with one, {moves} MOVE; {wrongCard} wrong, {wrongMove} of them MOVE)");

        // Lockdown.
        var real = new[] { 195_950, 198_100, 200_500 };
        Expect(circles.Count == 3, "Lockdown: 3 circles");
        int k = 0;
        foreach (var c in circles.OrderBy(c => c.Key))
        {
            int hit = (int)c.Key;
            // The recorded hit: the debuffs' own create time, else (nobody hit) the counted one.
            var got = truth.Adds.Where(b => b.Id is 829487 or 829472 && Math.Abs(b.T - real[k]) < 400).ToArray();
            int at = got.Length > 0 ? got[0].T : hit;
            p.TrySample(at, out float x, out _, out float zz, out _);
            float r = D(x, zz, c.Value.X, c.Value.Z);
            bool hurt = got.Any(b => b.U == p.Uuid);
            Expect(Math.Abs(hit - real[k]) <= 200 && c.Value.Label == $"Lockdown · {k + 1}/3" && r > 6f == hurt,
                   $"  {c.Value.Label} at ({c.Value.X:0},{c.Value.Z:0}): hit {S(hit)} (seen {S(real[k])}), {r:0.0} m from its middle, debuff {(hurt ? "yes" : "no")}");
            k++;
        }
        // Phantom Ring.
        var rr = rows["cz:ring"];
        Expect(rr[0].T is > 73_000 and <= 73_400 && rr[^1].T is > 84_800 and < 85_100 && rr.Count == (rr[^1].T - rr[0].T) / Scan + 1, $"Phantom Ring row {S(rr[0].T)} to {S(rr[^1].T)}, GET OUT on {cards.Count(c => c.Key == "cz:ring")} scans");
        Expect(lines8 == ringTicks, $"8 phantoms and 8 closed lines on {lines8} of {ringTicks} scans");
        // Light Refraction.
        int n = 1 + Array.FindIndex(new[] { 829410, 829413, 829414, 829415, 829416 }, id => d.MsBuffs.Any(b => b.Id == id && b.Target == p.Uuid));
        long locked = d.MsBuffs.Single(b => b.Id == CavernZero.BLock).Target;
        var yours = cards.Where(c => c.Key == "cz:refract").ToArray();
        Expect(yours.Length > 0 && yours.All(c => c.Head == "YOU ARE " + n), $"{p.Name}, {yours[0].Head}: {string.Join("  >  ", yours.Select(c => c.Line).Distinct())}");
        var rf2 = rows["cz:refract"];
        Expect(rf2[0].T <= 106_000 && rf2[^1].T <= 120_900 && yours[^1].T <= 120_900, $"Light Refraction row {S(rf2[0].T)} to {S(rf2[^1].T)}, card to {S(yours[^1].T)}; 829410 still up at 150 s: {d.MsBuffs.Any(b => b.Id == CavernZero.BFirst && b.Start <= 150_000 && b.End > 150_000)}");
        // Light Lock, Scar.
        var lk = rows["cz:lock"];
        Expect(texts.Where(x => x.Key == "cz:lock").All(x => x.Text.StartsWith("Light Lock · " + d.Ent(locked)!.Name)) && lk[0].T is >= 179_200 and <= 179_600, $"Light Lock row {S(lk[0].T)} to {S(lk[^1].T)}");
        var counts = left.Select(s => int.Parse(s.Split(':')[1].TrimStart().Split(' ')[0])).ToList();
        Expect(counts.Distinct().SequenceEqual(new[] { 3, 5, 4, 3, 2, 1 }.Distinct()) || counts.SequenceEqual(new[] { 5, 4, 3, 2, 1 }), "lightshapers left " + string.Join(" ", texts.Where(x => x.Key == "cz:lock" && x.Text.Contains(" / ")).Select(x => $"{S(x.T)}:{x.Text.Split(" / ")[1]}")));
        Expect(lk[^1].T is > 197_000 and < 197_600, "row gone with the last lightshaper = 0 left");
        Expect(cards.Any(c => c.Head == "LIGHT LOCK ON YOU") == (p.Uuid == locked), "LIGHT LOCK ON YOU only for the locked player");
        var sc = rows["cz:scar"];
        Expect(sc[0].T is > 187_800 and <= 188_400 && texts.Where(x => x.Key == "cz:scar").Select(x => x.Text).Distinct().Single() == "Light Scar · 1/2 / One more is fatal", $"Light Scar 1/2 from {S(sc[0].T)} to {S(sc[^1].T)}");
        // Attacks in front of the boss.
        Starts("cz:scissors", CavernZero.WScissors, 3100, 4);
        bool whole = true; int scans = 0;
        foreach (var w in scissors)
        {
            boss.TrySample(w.T + 1980, out _, out _, out _, out float yaw);
            for (int t = (w.T + Scan - 1) / Scan * Scan; t < w.T + 3100; t += Scan)
            {
                bool sweep = t >= w.T + 1980; scans++;
                string wantIt = $"1 fan {yaw:0.0}, 1 SAFE, Big Scissors{(sweep ? " · sweep" : "")} to {S(w.T + (sweep ? 3100 : 1980))}";
                if (sweeps.GetValueOrDefault(t) != wantIt) { whole = false; Console.WriteLine($"           {S(t)} want [{wantIt}] got [{sweeps.GetValueOrDefault(t)}]"); }
            }
        }
        Expect(whole && sweeps.Count == scans, $"scissors: floor, then sweep, fan and SAFE on all {scans} scans of 4 casts");
        // The recorded ATK debuff 829475 of the scissors (the cone gives it too): inside the fan = inside the warned time, with the card up.
        foreach (var h in truth.Adds.Where(b => b.Id == 829475 && b.U == p.Uuid))
        {
            var w = truth.Warns.Last(x => x.T <= h.T && x.Show is CavernZero.WScissors or CavernZero.WCone && x.T <= h.T);
            if (w.Show != CavernZero.WScissors || h.T - w.T > 5000) continue;
            p.TrySample(h.T, out float x, out _, out float zz, out _); boss.TrySample(h.T, out float bx, out _, out float bz, out float yaw);
            double r = D(x, zz, bx, bz), a = Math.Atan2(x - bx, zz - bz) * 180 / Math.PI - yaw; a -= 360 * Math.Round(a / 360);
            bool inside = r <= 11.25 && Math.Abs(a) <= 135, card = cards.Any(c => c.Key == "cz:scissors" && c.T <= h.T && h.T - c.T < Scan);
            Expect(!inside || (h.T - w.T is >= 1980 and < 3100 && card), $"  scissors hit at warn + {S(h.T - w.T)}, r {r:0.0}, {a:0} deg: {(inside ? "inside" : "OUTSIDE")} the fan, card {(card ? "up" : "not up")}");
        }
        Starts("cz:chop", CavernZero.WChop, 2570, 3);
        Expect(rows.Keys.All(key => key is "cz:lockdown" or "cz:ring" or "cz:refract" or "cz:lock" or "cz:scar" or "cz:scissors" or "cz:chop"), $"cone: on the map for {cones} scans, never a row or a card");
        // Chimes.
        Console.WriteLine("           chimes " + chimes.Count + ": " + string.Join("  ", chimes.Select(c => $"{S(c.T)} {c.Key[3..]}")));
        var runs = Mechanics(cards);
        // CardChime plays nothing within 1.5 s of the last chime: a mechanic may lose its chime that way, never get a second one.
        var silent = runs.Where(r => chimes.Count(c => c.Key == r.Key) < runs.Count(x => x.Key == r.Key)).ToList();
        Expect(chimes.GroupBy(c => c.Key).All(g => g.Count() <= runs.Count(r => r.Key == g.Key)) && runs.Count == chimes.Count + silent.Count
               && silent.All(r => { int t0 = cards.First(c => c.Key == r.Key && c.End == r.End).T; return chimes.Any(c => c.T < t0 && t0 - c.T < 1500); }),
               $"one chime per mechanic that gave a card ({runs.Count}: {string.Join(" ", runs.Select(r => r.Key[3..]))}{(silent.Count > 0 ? "; dropped, less than 1.5 s after the last chime: " + string.Join(" ", silent.Select(r => r.Key[3..])) : "")})");
        Expect(stuck == 0, "nothing up after the boss died (223.9 to 229) or after the scene change");

        void Starts(string key, long show, int dur, int count)
        {
            var ws = truth.Warns.Where(w => w.Show == show).ToArray();
            var ls = rows[key];
            bool ok = ws.Length == count;
            foreach (var w in ws)
            {
                var mine = ls.Where(r => r.T >= w.T && r.T < w.T + dur).ToArray();
                ok &= mine.Length > 0 && mine[0].T - w.T < Scan && mine[^1].T > w.T + dur - Scan - 1;
            }
            Expect(ok && ls.All(r => ws.Any(w => r.T >= w.T && r.T < w.T + dur)), $"{key[3..]}: {ws.Length} rows, {string.Join(" ", ws.Select(w => $"{S(w.T)}-{S(w.T + dur)}"))}");
        }
    }

    private static void Expect2(bool ok) { if (!ok) { _bad++; Console.WriteLine("  MISMATCH two cards at once"); } }

    // Card scans grouped by mechanic: key + hit time.
    private static List<(string Key, long End)> Mechanics(List<(int T, string Key, string Head, string Line, long End)> cards) =>
        cards.Select(c => (c.Key, c.End)).Distinct().ToList();

    // The raid's rules on this recording, shapes against the warns, allocations.
    private static void Others(ReplayData d)
    {
        Console.WriteLine("other");
        var src = new MsReplaySource(d); var f = new MsFrame(); var ms = new MidnightSun(); var pn = new PolarNight(); var z = new CavernZero(); z.Reset();
        bool raid = false; long bytes = 0; int ticks = 0; var fans = new HashSet<string>(); var boxes = new HashSet<string>(); int safe = 0, scis = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass == 1) z.Reset();
            for (int t = 0; t <= d.DurationMs; t += Scan)
            {
                src.T = t; if (src.Jumped) z.Reset();
                src.Fill(f);
                long b0 = GC.GetAllocatedBytesForCurrentThread();
                z.Tick(f);
                if (pass == 1) { bytes += GC.GetAllocatedBytesForCurrentThread() - b0; ticks++; continue; }
                ms.Tick(f); pn.Tick(f); raid |= ms.Active || pn.Active || ms.Rows.Count + pn.Rows.Count > 0;
                foreach (var s in z.Shapes)
                {
                    if (s.Kind == MsShapeKind.Fan) fans.Add($"r {s.R} x {s.Half * 2} deg");
                    if (s.Kind == MsShapeKind.Fan && s.Half == 135f) { scis++; safe += z.Shapes.Count(o => o.Label == "SAFE"); }
                    if (s.Kind == MsShapeKind.Box) boxes.Add($"{s.W} x {s.L:0.0} m");
                }
            }
        }
        Expect(!raid, "Midnight Sun / Polar Night rules stay silent on this recording");
        Expect(fans.SetEquals(new[] { "r 11.25 x 270 deg", "r 14.5 x 90 deg" }) && safe == scis && scis > 0, "fans " + string.Join(", ", fans) + "; SAFE in every scissors scan");
        Console.WriteLine("           chop boxes on the r 20 map: " + string.Join(", ", boxes));
        Expect(bytes < ticks * 8L, $"second pass allocates {bytes} bytes in {ticks} scans");
    }

    // Any other recording: these rules never wake up, whatever ids it shares.
    private static int Silent(ReplayData d)
    {
        var src = new MsReplaySource(d); var f = new MsFrame(); var z = new CavernZero(); z.Reset(); int on = 0, n = 0;
        for (int t = 0; t <= d.DurationMs; t += Scan) { src.T = t; src.Fill(f); z.Tick(f); n++; if (z.Active || z.Rows.Count + z.Cards.Count + z.Shapes.Count > 0) on++; }
        Console.WriteLine($"# scene {d.Scene}: {d.MsBuffs.Count(b => Array.IndexOf(CavernZero.BuffIds, b.Id) >= 0)} shared rule buffs, {d.Warns.Count(w => Array.IndexOf(CavernZero.WarnShows, w.Show) >= 0)} shared warns, {d.Of(CavernZero.Boss).Length} bosses 33951");
        Expect(on == 0, $"Cavern Zero rules silent on all {n} scans");
        Console.WriteLine(_bad == 0 ? "# cavern check OK" : $"# cavern check FAILED: {_bad} mismatches");
        return _bad == 0 ? 0 : 1;
    }
}
