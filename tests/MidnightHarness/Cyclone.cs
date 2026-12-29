using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace Stellar.RaidManager;

// Moonveil Valor Cyclone explosion (Mechanics/CycloneBlast.cs). --cyclone-check <recording> feeds the recorded buff 881950, boss
// and player positions through it at the live scan rate (200 ms), once per recorded player, and compares with what the
// recording says happened: the blast cast 3340184 (time + place) and the deaths to it. Hand-made cases first, for what the recordings do not
// contain (buff or boss gone early, boss dead, wipe). Exit code 1 on any mismatch.
// NOT covered: the tracker side — which card wins against Iaido / Bomb / Arrow marks, the row, the map drawing, the sound itself.
internal static class Cyclone
{
    private const int Boss = 33420, Clone = 33412, Buff = 881950, Lock = 881951, CloneCast = 3340124, Blast = 3340184;
    private const float RoomX = -54.8f, RoomZ = -578.7f, RoomR = 27f;      // Rules.Moonveil.cs MvRoom* (that file needs the game)
    private const int Scan = 200;
    private static int _bad;
    private static void Expect(bool ok, string what) { Console.WriteLine($"  {(ok ? "ok      " : "MISMATCH")} {what}"); if (!ok) _bad++; }
    private static string S(double ms) => (ms / 1000).ToString("0.00");

    private sealed class Rec
    {
        public readonly Dictionary<long, (int Base, string Name, bool Player)> Ents = new();
        public readonly Dictionary<long, List<(int T, float X, float Z)>> Pos = new();
        public readonly List<(long U, int Id, int From, int To, long Create, int End)> Buffs = new();
        public readonly List<(int T, int Skill, float X, float Z)> Casts = new();
        public readonly List<(int T, long U, int Skill)> Deaths = new();
        public readonly List<(int T, long U, bool Here)> Alive = new();     // spawn / revive = true, despawn / death = false
        public readonly List<(int T, long U, bool Here)> Seen = new();      // spawn / despawn only
    }

    private static Rec Read(string path)
    {
        var r = new Rec();
        var open = new Dictionary<(long, int), int>();
        using var sr = new StreamReader(path.EndsWith(".gz") ? new GZipStream(File.OpenRead(path), CompressionMode.Decompress) : File.OpenRead(path));
        for (string? line; (line = sr.ReadLine()) != null;)
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            int t = e.GetProperty("t").GetInt32();
            long U() => e.GetProperty("u").GetInt64();
            int I(string k) => e.TryGetProperty(k, out var v) ? v.GetInt32() : 0;
            void At(long u, float x, float z) { if (!r.Pos.TryGetValue(u, out var l)) r.Pos[u] = l = new(); l.Add((t, x, z)); }
            switch (e.GetProperty("ev").GetString())
            {
                case "ent_spawn":
                    r.Ents[U()] = (I("base"), e.GetProperty("name").GetString() ?? "", e.GetProperty("kind").GetString() == "player");
                    r.Alive.Add((t, U(), true)); r.Seen.Add((t, U(), true));
                    if (e.TryGetProperty("p", out var sp) && sp.ValueKind == JsonValueKind.Array) At(U(), sp[0].GetSingle(), sp[2].GetSingle());
                    break;
                case "ent_despawn": r.Alive.Add((t, U(), false)); r.Seen.Add((t, U(), false)); break;
                case "revive": r.Alive.Add((t, U(), true)); break;
                case "death": r.Alive.Add((t, U(), false)); r.Deaths.Add((t, U(), I("skill"))); break;
                case "pos": foreach (var p in e.GetProperty("e").EnumerateArray()) At(p[0].GetInt64(), p[1].GetSingle(), p[3].GetSingle()); break;
                case "cast":
                    if (e.TryGetProperty("p", out var c) && c.ValueKind == JsonValueKind.Array) r.Casts.Add((t, I("skill"), c[0].GetSingle(), c[2].GetSingle()));
                    break;
                case "buff_add" when I("id") is Buff or Lock:
                    open[(U(), I("bu"))] = r.Buffs.Count;
                    long create = e.GetProperty("create").GetInt64();
                    r.Buffs.Add((U(), I("id"), t, int.MaxValue, create, (int)(t + create - e.GetProperty("srv").GetInt64()) + I("dur")));
                    break;
                case "buff_remove" when open.Remove((U(), I("bu")), out int i): r.Buffs[i] = r.Buffs[i] with { To = t }; break;
            }
        }
        return r;
    }

    private static bool State(List<(int T, long U, bool Here)> l, long u, int t)
    {
        bool on = false;
        foreach (var s in l) { if (s.T > t) break; if (s.U == u) on = s.Here; }
        return on;
    }

    // Newest sample at or before t, as a live scan sees it; none for 1.5 s = no position.
    private static bool PosAt(Rec r, long u, int t, out float x, out float z)
    {
        x = z = 0f;
        if (!r.Pos.TryGetValue(u, out var l)) return false;
        int i = l.FindLastIndex(p => p.T <= t);
        if (i < 0 || t - l[i].T > 1500) return false;
        (x, z) = (l[i].X, l[i].Z);
        return true;
    }

    public static int Check(string path)
    {
        Cases();
        var r = Read(path);
        var cyc = r.Buffs.Where(b => b.Id == Buff).ToList();
        var players = r.Ents.Where(e => e.Value.Player).Select(e => e.Key).ToList();
        var blasts = r.Casts.Where(c => c.Skill == Blast).ToList();
        Console.WriteLine($"# {Path.GetFileName(path)}: {cyc.Count} cyclones, {blasts.Count} blasts, {r.Deaths.Count(d => d.Skill == Blast)} deaths to them, {players.Count} players");
        Expect(cyc.Count > 0 && cyc.Count == blasts.Count, "every cyclone has its blast");
        foreach (var b in cyc)
        {
            var hit = blasts.OrderBy(c => Math.Abs(c.T - b.End)).First();
            Console.WriteLine($"cyclone {S(b.From)} → buff end {S(b.End)}, blast cast {S(hit.T)}");
            One(r, b, hit, players);
        }
        Console.WriteLine(_bad == 0 ? "# cyclone check OK" : $"# cyclone check FAILED: {_bad} mismatches");
        return _bad == 0 ? 0 : 1;
    }

    private static void One(Rec r, (long U, int Id, int From, int To, long Create, int End) b, (int T, int Skill, float X, float Z) hit, List<long> players)
    {
        Expect(Math.Abs(hit.T - b.End) <= 200, $"countdown reaches 0 {S(hit.T - b.End)} s before the blast cast (limit ±0.20)");
        int hotAt = 0, lastLive = 0, firstChime = 0, jump = 0; float cx = 0f, cz = 0f, moved = 0f; var secs = new List<int>();
        bool early = false, late = false;
        var atDeath = new Dictionary<long, bool>();
        var getOut = new Dictionary<long, List<int>>(); var chimes = new Dictionary<long, int>(); int shows = 0;
        foreach (long p in players)
        {
            var c = new CycloneBlast();
            bool up = false; getOut[p] = new(); chimes[p] = 0;
            for (int t = b.From - 1000; t <= b.End + 3000; t += Scan)
            {
                bool buff = b.From <= t && t < b.To, boss = State(r.Seen, b.U, t);
                var f = new CycloneBlast.Frame
                {
                    Now = t, Buff = buff, Create = buff ? b.Create : 0, End = buff ? b.End : 0, Dur = buff ? 30_100 : 0,
                    Boss = boss, BossDead = boss && !State(r.Alive, b.U, t), HasPos = PosAt(r, b.U, t, out float bx, out float bz), X = bx, Z = bz,
                    Clones = r.Casts.Any(k => k.Skill == CloneCast && k.T <= t && t - k.T <= 8000) || r.Buffs.Any(k => k.Id == Lock && k.From <= t && t < k.To)
                             || r.Ents.Any(e => e.Value.Base == Clone && State(r.Seen, e.Key, t)),
                    Over = !players.Any(q => State(r.Alive, q, t)),
                };
                var (ox, oz, had) = (c.X, c.Z, c.HasPos);
                c.Observe(f);
                bool here = PosAt(r, p, t, out float x, out float z) && State(r.Alive, p, t);
                bool show = here && c.GetOut(x, z);
                if (show) { getOut[p].Add(t); if (!up) { shows++; if (c.TakeChime()) { chimes[p]++; if (firstChime == 0 || t < firstChime) firstChime = t; } } }
                up = show;
                // The death falls between two scans: ask with the circle of the last scan and the victim's own last position.
                foreach (var d in r.Deaths)
                    if (d.U == p && d.Skill == Blast && t <= d.T && d.T < t + Scan && PosAt(r, p, d.T, out float dx, out float dz)) atDeath[p] = c.GetOut(dx, dz);
                if (here && c.GetIn(x, z) && b.End - t <= 8000) early = true;                    // GET IN in the last 8 s
                if (t >= b.End && (c.Live || c.Hot || show)) late = true;
                if (p != players[0] || !c.Live) continue;
                if (c.Hot)
                {
                    if (hotAt == 0) hotAt = t;
                    if (secs.Count == 0 || secs[^1] != c.Secs) secs.Add(c.Secs);
                    float d = had ? MathF.Sqrt((c.X - ox) * (c.X - ox) + (c.Z - oz) * (c.Z - oz)) : 0f;
                    if (d > moved) { moved = d; jump = t; }
                }
                lastLive = t; cx = c.X; cz = c.Z;
            }
        }
        Expect(b.End - hotAt is > 5000 - Scan and <= 5000, $"red phase starts {S(b.End - hotAt)} s before the end (first scan inside 5 s)");
        Expect(secs.SequenceEqual(new[] { 5, 4, 3, 2, 1 }), "OUT " + string.Join(" ", secs));
        float off = MathF.Sqrt((cx - hit.X) * (cx - hit.X) + (cz - hit.Z) * (cz - hit.Z));
        Expect(off <= 0.5f, $"last circle centre is {off:0.00} m from the blast cast");
        Console.WriteLine($"           circle in the red phase: biggest move between two scans {moved:0.0} m{(moved > 0.5f ? $", {S(b.End - jump)} s before the end" : "")}");
        Expect(!early, "no GET IN in the last 8 s");
        Expect(!late && b.End - lastLive is > 0 and <= Scan, "gone with the blast tick, for every player");
        foreach (var d in r.Deaths.Where(d => d.Skill == Blast && Math.Abs(d.T - hit.T) < 1000))
        {
            // Inside at the moment of death; and for how long the card had been up without a break (0 = he came back in after the last scan).
            var g = getOut[d.U];
            int run = 0;
            for (int t = g.Count > 0 && d.T - g[^1] < Scan ? g[^1] : 0; t > 0 && g.Contains(t); t -= Scan) run += Scan;
            Expect(atDeath.TryGetValue(d.U, out bool on) && on, $"death {S(d.T)}: inside, GET OUT due at that moment");
            Console.WriteLine($"           card up before the death: {(run > 0 ? S(run) + " s without a break" : "NO, came back in less than one scan (0.2 s) before the blast")}" +
                              (run == 0 && g.Count > 0 ? $"; it was up earlier, until {S(d.T - g[^1])} s before" : ""));
        }
        Expect(players.All(p => chimes[p] == (getOut[p].Count > 0 ? 1 : 0)),
               $"one chime per player who got the card ({chimes.Values.Sum()} of {players.Count}; the card came up {shows}×)");
    }

    // ── Hand-made ───────────────────────────────────────────────────────────────────────────────────────────
    // A boss at (0, 0), buff create 1, end 30100; `f` edits each frame. Returns the last tick that was live and the tracker.
    private delegate void Edit(int t, ref CycloneBlast.Frame f);
    private static (int Last, CycloneBlast C) Run(Edit edit, int until = 33_000)
    {
        var c = new CycloneBlast(); int last = -1;
        for (int t = 100; t <= until; t += Scan)
        {
            var f = new CycloneBlast.Frame { Now = t, Buff = t < 30_300, Create = 1, End = 30_100, Dur = 30_100, Boss = true, HasPos = true };
            edit(t, ref f);
            if (!f.Buff) f.Create = f.End = f.Dur = 0;
            c.Observe(f);
            if (c.Live) last = t;
        }
        return (last, c);
    }

    private static void Cases()
    {
        Console.WriteLine("# hand-made cases (blast at 30.1 s)");
        const int end = 29_900;                                  // the last scan before the blast tick
        void Ends(string name, int want, Edit e) { int got = Run(e).Last; Expect(got == want, $"{name}: live until {S(got)}{(got == want ? "" : $", expected {S(want)}")}"); }
        Ends("plain", end, (int t, ref CycloneBlast.Frame f) => { });
        Ends("buff gone at 28 s, clones up", end, (int t, ref CycloneBlast.Frame f) => { if (t >= 28_000) { f.Buff = false; f.Clones = true; } });
        Ends("boss and buff gone at 28 s", end, (int t, ref CycloneBlast.Frame f) => { if (t >= 28_000) f.Buff = f.Boss = f.HasPos = false; });
        Ends("buff gone at 28 s, boss alive, no clones", 27_900, (int t, ref CycloneBlast.Frame f) => { if (t >= 28_000) f.Buff = false; });
        Ends("boss dead at 20 s, buff still listed", 19_900, (int t, ref CycloneBlast.Frame f) => { if (t >= 20_000) f.BossDead = true; });
        Ends("wipe at 28 s, boss gone, clones up", 27_900, (int t, ref CycloneBlast.Frame f) => { if (t >= 28_000) { f.Buff = f.Boss = f.HasPos = false; f.Clones = f.Over = true; } });
        Ends("buff never removed", end, (int t, ref CycloneBlast.Frame f) => f.Buff = true);
        Ends("server clock unknown until 3 s", end, (int t, ref CycloneBlast.Frame f) => { if (t < 3000) f.End = 0; });

        var held = Run((int t, ref CycloneBlast.Frame f) => { if (t >= 28_000) f.HasPos = false; f.X = t >= 28_000 ? 999f : 2f; }, 29_900).C;
        Expect(held.Live && held.X == 2f && held.Z == 0f, "boss position lost at 28 s: circle stays");

        // Out and back in: the card returns, the chime does not; the next cyclone chimes again.
        var c = new CycloneBlast(); int n = 0;
        for (int k = 0; k < 2; k++)
        {
            bool up = false;
            for (int t = 100; t <= 31_000; t += Scan)
            {
                long now = k * 60_000 + t;
                bool buff = t < 30_300;
                c.Observe(new CycloneBlast.Frame { Now = now, Buff = buff, Create = buff ? k + 1 : 0, End = buff ? k * 60_000 + 30_100 : 0, Dur = 30_100, Boss = true, HasPos = true });
                bool show = c.GetOut(t % 1200 < 600 ? 3f : 12f, 0f);
                if (show && !up && c.TakeChime()) n++;
                up = show;
            }
        }
        Expect(n == 2, $"two cyclones, in and out all the time: {n} chimes");

        // The way out: always ExitM outside, reachable (inside the walked room radius).
        c = new CycloneBlast(); bool good = true, straight = true; int around = 0;
        var rnd = new Random(1);
        for (int i = 0; i < 20_000; i++)
        {
            double a = rnd.NextDouble() * Math.Tau, d = rnd.NextDouble() * 25, a2 = rnd.NextDouble() * Math.Tau, d2 = rnd.NextDouble() * 8.5;
            float bx = RoomX + (float)(Math.Cos(a) * d), bz = RoomZ + (float)(Math.Sin(a) * d);
            float px = bx + (float)(Math.Cos(a2) * d2), pz = bz + (float)(Math.Sin(a2) * d2);
            if (Dist(px, pz, RoomX, RoomZ) > RoomR || Dist(px, pz, bx, bz) < 0.05f) continue;    // on the very centre any way is as good
            c.Reset(); c.Observe(new CycloneBlast.Frame { Now = 1, Buff = true, Create = i + 1, End = 4000, Dur = 30_100, Boss = true, HasPos = true, X = bx, Z = bz });
            var (ex, ez) = c.Exit(px, pz, RoomX, RoomZ, RoomR);
            if (MathF.Abs(Dist(ex, ez, bx, bz) - 9.5f) > 0.05f || Dist(ex, ez, RoomX, RoomZ) > RoomR + 0.05f) good = false;
            float d1 = Dist(px, pz, bx, bz), sx = bx + (px - bx) / d1 * 9.5f, sz = bz + (pz - bz) / d1 * 9.5f;     // straight away
            if (Dist(sx, sz, RoomX, RoomZ) > RoomR) { around++; if (MathF.Abs(Dist(ex, ez, RoomX, RoomZ) - RoomR) > 0.05f) straight = false; }
            else if (Dist(sx, sz, ex, ez) > 0.05f) straight = false;
        }
        Expect(good && straight && around > 0, $"way out: 1 m outside the circle and inside the room, straight away or around at the wall ({around} of 20000)");
        c.Reset(); c.Observe(new CycloneBlast.Frame { Now = 1, Buff = true, Create = 1, End = 4000, Boss = true, HasPos = true, X = RoomX, Z = RoomZ });
        var (qx, qz) = c.Exit(RoomX, RoomZ, RoomX, RoomZ, RoomR);
        Expect(MathF.Abs(Dist(qx, qz, RoomX, RoomZ) - 9.5f) < 0.05f, "way out from the exact centre");

        long b0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            c.Observe(new CycloneBlast.Frame { Now = i, Buff = true, Create = 5, End = 9000, Dur = 30_100, Boss = true, HasPos = true });
            if (c.GetOut(1f, 1f)) { c.TakeChime(); c.Exit(1f, 1f, 0f, 0f, 27f); }
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - b0;
        Expect(bytes == 0, $"10000 scans allocate {bytes} bytes");
    }

    private static float Dist(float ax, float az, float bx, float bz) => MathF.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));
}
