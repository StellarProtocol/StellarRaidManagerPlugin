using System;
using System.Collections.Generic;
using System.Linq;

namespace Stellar.RaidManager;

// Hand-made Cavern Zero cases: what the one recording does not contain.
internal static partial class Cavern
{
    private static long Pl(int i) => ((long)i << 16) | (10 << 6);
    private static long Mob(int i, int type = 1) => ((long)i << 16) | ((long)type << 6);

    /// <summary>A small fight, 200 ms per step. Everything in the lists is present every scan; warns / casts are sent once.</summary>
    private sealed class Sim
    {
        public readonly CavernZero Z = new(); public readonly MsFrame F = new();
        public long Now = 1_000_000; public bool Boss = true, BossDead; public float BossYaw; public int BossBase = CavernZero.Boss;
        public readonly Dictionary<int, (float X, float Z)> Players = new() { [1] = (0, -3) }; public readonly HashSet<int> Dead = new();
        public readonly List<MsEnt> Ents = new(); public readonly List<MsBuff> Buffs = new();
        private readonly List<MsWarn> _warns = new(); private readonly List<MsCast> _casts = new(); private long _seq;
        public readonly CardChime Chime = new(); public readonly List<string> Chimes = new();
        public Sim(bool pre = true) { Z.Reset(); if (pre) Run(4000); }
        public void Warn(long show, float x = 0, float z = 0, float yaw = 0, long host = 0, bool pos = true) =>
            _warns.Add(new MsWarn { Seq = _seq++, Show = show, Host = host == 0 ? Mob(1) : host, Tick = Now, HasPos = pos, X = x, Z = z, Yaw = yaw });
        public void Cast(int skill) => _casts.Add(new MsCast { Seq = _seq++, Skill = skill, Tick = Now, Caster = Mob(1) });
        public void Step()
        {
            F.Clear(); F.Now = Now; F.Self = Pl(1);
            foreach (var p in Players) F.Ents.Add(new MsEnt { Uuid = Pl(p.Key), IsPlayer = true, HasPos = true, X = p.Value.X, Z = p.Value.Z, Dead = Dead.Contains(p.Key) });
            if (Boss) F.Ents.Add(new MsEnt { Uuid = Mob(1), Base = BossBase, HasPos = true, Yaw = BossYaw, Dead = BossDead });
            F.Ents.AddRange(Ents); F.Buffs.AddRange(Buffs); F.Warns.AddRange(_warns); F.Casts.AddRange(_casts);
            _warns.Clear(); _casts.Clear();
            Z.Tick(F);
            var c = Card; Chime.Observe(Now, Z.Active, c is { Quiet: false } ? c.Key : null, null);
            if (Chime.Take(Now) is { } k) Chimes.Add(k);
            Now += Scan;
        }
        public void Run(int ms) { for (int t = 0; t < ms; t += Scan) Step(); }
        public MsCard? Card => Z.Cards.Count > 0 ? Z.Cards[0] : null;
        public string Row(string key) => Z.Rows.FirstOrDefault(r => r.Key == key) is { } r ? r.Label + (r.Detail.Length > 0 ? " / " + r.Detail : "") : "";
        public bool Empty => Z.Rows.Count + Z.Cards.Count + Z.Shapes.Count == 0;
        public int Lines(bool dashed) => Z.Shapes.Count(s => s.Kind == MsShapeKind.Line && s.Dashed == dashed);
        public string Labels => string.Join(",", Z.Shapes.Where(s => s.Kind == MsShapeKind.Text).Select(s => s.Label));
        public void Phantoms(int n) { for (int i = 0; i < n; i++) Ents.Add(new MsEnt { Uuid = Mob(100 + i), Base = CavernZero.Phantom, HasPos = true, X = 11 * MathF.Sin(i * MathF.PI / 4), Z = 11 * MathF.Cos(i * MathF.PI / 4) }); }
        public void Order(int player, int n, long start) => Buffs.Add(new MsBuff { Target = Pl(player), Id = n == 1 ? 829410 : 829411 + n, Start = start });
    }

    private static void Cases()
    {
        Console.WriteLine("# hand-made cases");
        // Lockdown with a 4th circle.
        var s = new Sim(); var seen = new List<string>(); var heads = new List<string>();
        for (int t = 0; t < 14_000; t += Scan)
        {
            if (t % 2400 == 0 && t < 9600) { int i = t / 2400; long h = Mob(50 + i, 11); s.Ents.Add(new MsEnt { Uuid = h, Base = CavernZero.LdHost, HasPos = true, X = i % 2 == 0 ? 10 : -10 }); s.Warn(CavernZero.WLockdown, host: h, pos: false); }
            s.Step();
            if (s.Row("cz:lockdown") is { Length: > 0 } r && (seen.Count == 0 || seen[^1] != r)) seen.Add(r);
            if (s.Card is { } c && (heads.Count == 0 || heads[^1] != c.Headline)) heads.Add(c.Headline);
        }
        Expect(string.Join(" ", seen) == "Lockdown · 1/3 Lockdown · 2/3 Lockdown · 2/4 Lockdown · 3/4 Lockdown · 4/4", "4th Lockdown circle: " + string.Join(", ", seen));
        Expect(string.Join(",", heads) == "GET IN,GO TO 2,GO TO 3,GO TO 4" && s.Empty && s.Chimes.Count == 4, $"cards {string.Join(", ", heads)}, {s.Chimes.Count} chimes, then nothing");
        // A second Lockdown starts at 1 again.
        s.Run(8000); s.Warn(CavernZero.WLockdown, 0, 10); s.Step();
        Expect(s.Row("cz:lockdown") == "Lockdown · 1/3", "next Lockdown counts from 1");
        // Joined in the middle.
        s = new Sim(pre: false); s.Run(1000); s.Warn(CavernZero.WLockdown, 10, 0); s.Run(2400); s.Warn(CavernZero.WLockdown, -10, 0); s.Run(1600);
        Expect(s.Row("cz:lockdown") == "Lockdown" && s.Card?.Headline == "GET IN" && !s.Labels.Contains('·'), $"joined during Lockdown: no numbers ({s.Row("cz:lockdown")}, {s.Card?.Headline}, map {s.Labels})");
        // Player outside 3 s before, walks in and out.
        s = new Sim(); s.Warn(CavernZero.WLockdown, 10, 0); s.Run(2800); bool early = s.Card != null; s.Run(400); bool on = s.Card != null;
        s.Players[1] = (9, 1); s.Run(400); bool inside = s.Card == null; s.Players[1] = (0, 0); s.Run(400);
        Expect(!early && on && inside && s.Card != null && s.Chimes.Count == 1, "card in the last 3 s only, gone inside, back outside without a 2nd chime");

        // Fewer numbers.
        s = new Sim(); s.Players[2] = (5, 5); s.Players[3] = (30, 0); s.Order(2, 2, s.Now); s.Order(1, 4, s.Now); s.Order(3, 5, s.Now); s.Cast(CavernZero.CRefract); s.Step();
        Expect(s.Row("cz:refract") == "Light Refraction / 2 to 5, then the boss" && s.Card is { Headline: "YOU ARE 4", Line: "Beam comes from 2 · pass it to 5", Danger: false } && s.Labels == "2,4,5" && s.Lines(false) == 1 && s.Lines(true) == 3,
               $"numbers 2 4 5: {s.Card?.Headline} / {s.Card?.Line}; map {s.Labels}");
        Expect(s.Z.Shapes.Where(x => x.Kind == MsShapeKind.Sun).All(x => D(x.X, x.Z, 0, 0) <= CavernZero.ViewR), "number of a player at r 30 sits on the map edge");
        s.Dead.Add(3); s.Step(); Expect(s.Card?.Line == "Send it to the boss" && s.Labels == "2,4", "number 5 dies: " + s.Card?.Line);
        s.Dead.Add(2); s.Step(); Expect(s.Card?.Line == "Take the boss beam, send it back to the boss", "alone: " + s.Card?.Line);
        s.Run(29_000); bool still = s.Row("cz:refract") != ""; s.Run(1200); Expect(still && s.Row("cz:refract") == "" && s.Card == null, "30 s limit, buffs still listed: over"); s.Run(4000); Expect(s.Empty, "and does not start again");
        s = new Sim(); s.Order(1, 1, s.Now - 60_000); s.Players[2] = (5, 5); s.Run(2000); Expect(s.Empty, "a leftover 829410 alone shows nothing");
        s.Order(2, 1, s.Now); s.Order(1, 2, s.Now); s.Step(); Expect(s.Card is { Headline: "YOU ARE 2", Line: "Send it to the boss" } && s.Labels == "1,2", $"… and is ignored in the next round: {s.Card?.Headline}");
        s.Buffs.RemoveAll(b => b.Id == 829413); s.Run(1200); Expect(s.Empty, "numbers 2 to 5 gone, 829410 stays: over");
        s = new Sim(); s.Order(1, 1, s.Now); s.Cast(CavernZero.CRefract); s.Run(2000); Expect(s.Card?.Headline == "YOU ARE 1", "only number 1 exists (cast seen): " + s.Card?.Line); s.Cast(CavernZero.CRefractEnd); s.Step(); Expect(s.Empty, "cast 3395112 ends it");
        s = new Sim(pre: false); s.Players[2] = (5, 5); s.Order(1, 2, s.Now - 12_000); s.Order(2, 3, s.Now - 12_000); s.Cast(CavernZero.CRefract); s.Step(); s.Step();
        Expect(s.Z.Rows.Single().End == s.Now - 400 + 18_000, "joined 12 s in: 18 s left, from the buffs");

        // Phantoms.
        s = new Sim(); s.Phantoms(8); s.Warn(CavernZero.WRing); s.Step(); int l8 = s.Lines(false); s.Ents.RemoveAt(3); s.Step(); int l7 = s.Lines(false);
        s.Ents[4] = s.Ents[4] with { Dead = true }; s.Step();
        Expect(l8 == 8 && l7 == 6 && s.Lines(false) == 4 && s.Card?.Headline == "GET OUT", $"lines with 8 / 7 / 6 phantoms: {l8} / {l7} / {s.Lines(false)}");
        s.Players[1] = (0, 15.5f); s.Step(); Expect(s.Card == null && s.Row("cz:ring") != "", "outside r 15: card gone, row stays"); s.Players[1] = (0, 5); s.Run(5000); Expect(s.Card != null && s.Chimes.Count == 1, "back in: card without a 2nd chime");
        s.Run(6800); Expect(s.Row("cz:ring") == "" && s.Card == null && s.Lines(false) == 4, "after the blast: only the phantoms that still walk"); s.Ents.Clear(); s.Step(); Expect(s.Empty, "gone with them");
        s = new Sim(pre: false); s.Phantoms(8); s.Step(); Expect(s.Z.Rows is [{ Key: "cz:ring", End: 0 }] && s.Card is { End: 0 }, "joined during it: circle and row without a countdown"); s.Ents.Clear(); s.Step(); Expect(s.Empty, "gone with the phantoms");

        // Light Lock.
        s = new Sim(); s.Players[2] = (4, 4); s.Buffs.Add(new MsBuff { Target = Pl(2), Id = CavernZero.BLock, Start = s.Now, Dur = 10_000 }); s.Step();
        Expect(s.Row("cz:lock").StartsWith("Light Lock · ") && !s.Row("cz:lock").Contains('/') && s.Card == null && s.Labels == "!", "teammate locked, no lightshapers yet: " + s.Row("cz:lock"));
        s.Ents.Add(new MsEnt { Uuid = Mob(70), Base = CavernZero.Shaper, HasPos = true, X = 9 }); s.Ents.Add(new MsEnt { Uuid = Mob(71, 3), Base = CavernZero.Ember }); s.Step();
        Expect(s.Row("cz:lock").EndsWith("Lightshapers left: 1 · ember in the middle"), "ember without a readable place: " + s.Row("cz:lock"));
        s.Buffs.Clear(); s.Step(); Expect(s.Row("cz:lock") != "" && s.Lines(true) == 1 && s.Labels == "", "lock over, lightshaper still walking: row and line stay"); s.Ents.Clear(); s.Step(); Expect(s.Empty, "last one gone: nothing left");
        s = new Sim(pre: false); s.Ents.Add(new MsEnt { Uuid = Mob(70), Base = CavernZero.Shaper, HasPos = true, X = 9 }); s.Step(); Expect(s.Row("cz:lock") == "Light Lock / Lightshapers left: 1" && s.Lines(true) == 0, "joined after the lock: no name, no lines");

        // Two hazards at once; YOU ARE n gives way.
        s = new Sim { BossYaw = 180 }; s.Players[2] = (5, 5); s.Order(1, 2, s.Now); s.Order(2, 3, s.Now); s.Step(); string a = s.Card!.Key; s.Warn(CavernZero.WRing); s.Step(); string b1 = s.Card!.Key; s.Warn(CavernZero.WScissors, yaw: 180); s.Step(); string c1 = s.Card!.Key; int rowsN = s.Z.Rows.Count;
        s.Warn(CavernZero.WChop, yaw: 180); s.Step(); string d1 = s.Card!.Key; s.Run(1400); string e1 = s.Card!.Key; s.Run(1600); string f1 = s.Card!.Key;
        Expect(string.Join(" ", a, b1, c1, d1, e1, f1) == "cz:refract cz:ring cz:scissors cz:scissors cz:scissors cz:ring" && rowsN == 3, $"the first to hit wins: {string.Join(" ", a, b1, c1, d1, e1, f1)}; {rowsN} rows");
        Expect(s.Chimes.GroupBy(x => x).All(g => g.Count() == 1), "chimes " + string.Join(" ", s.Chimes));
        // Scissors: behind the boss is safe; the shape follows a boss that is still turning.
        s = new Sim(); s.Warn(CavernZero.WScissors, yaw: 0); s.Step(); Expect(s.Card == null && s.Row("cz:scissors") == "Big Scissors", "scissors: row, no card in the open quarter");
        s.BossYaw = 100; s.Step(); Expect(s.Card != null && s.Z.Shapes[0].Yaw == 100, "scissors: the boss turns after the warn, shape and card follow");
        s.Run(1600); s.BossYaw = 0; s.Step(); bool swept = s.Row("cz:scissors") == "Big Scissors · sweep" && s.Z.Shapes[0].Yaw == 100 && s.Card?.Line == "Big Scissors"; s.Run(400); bool two = s.Card != null; s.Run(800);
        Expect(swept && two && s.Empty && s.Chimes.Count == 1, "scissors: the boss turns in the sweep, shape and card stay; over after 3.1 s; one chime");
        s = new Sim(); s.Players[1] = (0, 5); s.Warn(CavernZero.WChop); s.Run(1000); s.Warn(CavernZero.WScissors); s.Step(); string first = s.Card!.Key; s.Run(1400); string second = s.Card!.Key; s.Run(800); Expect(first == "cz:chop" && second == "cz:chop" && s.Card?.Key == "cz:scissors" && s.Row("cz:chop") == "", $"chop warned 1 s before the scissors: {first}, {second}, then {s.Card?.Key}");
        s = new Sim(); s.Players[1] = (1.5f, 5); s.Warn(CavernZero.WChop); s.Step(); bool chopIn = s.Card?.Line == "Scissor Chop"; s.Players[1] = (1.7f, 5); s.Step(); Expect(chopIn && s.Card == null, "chop: card at 1.5 m from the middle line, none at 1.7 m");
        s = new Sim(); s.Players[1] = (0, 3); s.Warn(CavernZero.WCone); s.Step(); Expect(s.Z.Rows.Count == 0 && s.Card == null && s.Z.Shapes.Count == 1, "cone: one shape, no row, no card");

        // Ends.
        foreach (var (name, edit) in new (string, Action<Sim>)[] { ("wipe", x => x.Dead.Add(1)), ("boss dead", x => x.BossDead = true), ("boss gone", x => { x.Boss = false; x.Run(1200); }), ("scene change", x => x.Z.Reset()) })
        {
            s = new Sim(); Mess(s); s.Step(); int n = s.Z.Rows.Count; edit(s); if (name != "scene change") s.Step();
            bool empty = s.Empty; s.Dead.Clear(); s.Boss = true; s.BossDead = false; s.Ents.Clear(); s.Buffs.Clear(); s.Run(1000);
            Expect(n == 7 && empty && s.Empty, $"{name}: {n} rows cleared, none back when the boss is there again");
        }
        s = new Sim(); s.Warn(CavernZero.WLockdown, 10, 0); s.Step(); s.Boss = false; s.Run(600); bool kept = s.Row("cz:lockdown") != ""; s.Boss = true; s.Step(); Expect(kept && s.Row("cz:lockdown") != "", "boss missing for 3 scans: Lockdown stays");
        s = new Sim(); Mess(s); s.Players[2] = (1, 1); s.Dead.Add(1); s.Step(); Expect(s.Card == null && s.Z.Rows.Count == 6, "dead while the team fights: rows without the Scar, no card");
        // The raid: same warn, same ember buff, other boss.
        s = new Sim(pre: false) { BossBase = 103400 }; Mess(s); s.Run(1000); Expect(s.Empty && !s.Z.Active, "boss 103400 with the shared ids: nothing");
    }

    // Everything at once.
    private static void Mess(Sim s)
    {
        s.Warn(CavernZero.WLockdown, 10, 0); s.Warn(CavernZero.WRing); s.Warn(CavernZero.WScissors); s.Warn(CavernZero.WChop); s.Warn(CavernZero.WCone);
        s.Phantoms(8); s.Order(1, 2, s.Now); s.Cast(CavernZero.CRefract);
        s.Buffs.Add(new MsBuff { Target = Pl(1), Id = CavernZero.BScar, Start = s.Now, Dur = 50_000, Layer = 1 });
        s.Buffs.Add(new MsBuff { Target = Pl(1), Id = CavernZero.BLock, Start = s.Now, Dur = 10_000 });
        s.Ents.Add(new MsEnt { Uuid = Mob(70), Base = CavernZero.Shaper, HasPos = true, X = 9 });
    }
}
