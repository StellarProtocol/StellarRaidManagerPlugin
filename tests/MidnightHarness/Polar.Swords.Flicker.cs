using System;
using System.Linq;

namespace Stellar.RaidManager;

// Hand-made cases of --polar-check for the two sword flickers seen in mechrec_13031_20261229_194417_replay: the row between the
// hits of two swords cast 0.3 s apart (455.8), and the BAIT card while the sword turns slower than its target runs (451.9).
internal static partial class Polar
{
    private static void SwordFlickerCases()
    {
        const long me = (1L << 16) | 640, ally = (2L << 16) | 640, n = (7L << 16) | 704, s = (8L << 16) | 704;
        var pn = new PolarNight(); var f = new MsFrame { Self = me, Name = u => u == me ? "Me" : "Player A" };
        int logs = 0; pn.Log = l => { if (l.Contains("aims at")) logs++; };
        void Frame(long now, bool north = false, float yaw = 180f, float x = 0f, float z = -34f, float ax = 0f, float az = 5f, bool dead = false, long cast = 0)
        {
            f.Clear(); f.Now = now; f.SelfHp = 300_000;
            f.Ents.Add(new MsEnt { Uuid = 9, Base = PolarNight.Core, HasPos = true });
            f.Ents.Add(new MsEnt { Uuid = me, IsPlayer = true, HasPos = true, X = x, Z = z, Dead = dead });
            f.Ents.Add(new MsEnt { Uuid = ally, IsPlayer = true, HasPos = true, X = ax, Z = az });
            f.Ents.Add(new MsEnt { Uuid = s, Base = PolarNight.HoleBase, HasPos = true, Z = -30f, Yaw = yaw });
            if (north) f.Ents.Add(new MsEnt { Uuid = n, Base = PolarNight.HoleBase, HasPos = true, Z = 30f, Yaw = 180f });
            if (cast != 0) f.Casts.Add(new MsCast { Caster = cast, Skill = PolarNight.CSword, Tick = now });
            pn.Tick(f);
        }
        void Case(string name, bool ok, string got) { Console.WriteLine($"  {name,-34} {got}"); Expect(ok, name); }
        bool Card(string k) => pn.Cards.Any(c => c.Key == "pn:sword:" + k);

        // 0.3 s apart: hits at 11.5 and 11.8 s, one row all the way, its time = the next hit.
        long gap = 0, wrong = 0, last = 0;
        for (long t = 1000; t <= 12_200; t += 50)
        {
            Frame(t, north: t >= 1300, cast: t == 1000 ? s : t == 1300 ? n : 0);
            var r = pn.Rows.FirstOrDefault(q => q.Key == "pn:sword");
            if (r != null) last = t; else if (t < 11_800) gap++;
            if (r != null && r.End != (t < 11_500 ? 11_500 : 11_800)) wrong++;
        }
        Case("0.3 s apart: one row", gap == 0 && wrong == 0 && last == 11_750, $"{gap} gaps, {wrong} wrong times, last seen at {last}");

        // The sword points out at me (yaw 180). From 5.05 s I stand 45 deg beside that, still the nearest; the yaw follows late.
        const float side = 4f;
        (int Up, int Down, int Other, int Logs) Lag(long lag, bool dead = false, bool other = false, long from = 5000, long until = 0, bool follows = true)
        {
            pn.Reset(); logs = 0;
            Frame(1000, x: 0f, z: 3f, yaw: 0f, cast: s);
            for (long t = from - 1000; t <= from; t += 50) Frame(t, yaw: follows && t < from - 500 ? 172f : 180f);
            int up = 0, down = 0, wrongCard = 0;
            for (long t = from + 50; t <= (until > 0 ? until : from + 1500); t += 50)
            {
                Frame(t, yaw: t < from + lag ? 180f : 135f, x: side, z: -34f, dead: dead, ax: other ? 2f : 0f, az: other ? -31f : 5f);
                if (Card("bait")) up++; else down++;
                if (Card("turn")) wrongCard++;
            }
            return (up, down, wrongCard, logs);
        }
        var a = Lag(300);
        Case("yaw 0.3 s behind: kept", a == (30, 0, 0, 1), a.ToString());
        a = Lag(800);
        Case("yaw 0.8 s behind: off after 0.5 s", a == (25, 5, 0, 2), a.ToString());
        a = Lag(5000, until: 5500);
        Case("still up at 0.5 s", a == (10, 0, 0, 1), a.ToString());
        a = Lag(5000, other: true, until: 5050);
        Case("another player nearest: off at once", a is (0, 1, 0, _) && pn.Swords[0].Target != me, a.ToString());
        a = Lag(5000, follows: false, until: 5050);
        Case("walked past a fixed sword: at once", a is (0, 1, 0, _), a.ToString());
        a = Lag(5000, dead: true, until: 5050);
        Case("dead: off at once", a is (0, 1, 0, _) && pn.Swords[0].Target != me, a.ToString());
        a = Lag(5000, from: 10_600, until: 11_400);
        Case("behind at the freeze: off after 0.5 s", a == (10, 6, 0, 1), a.ToString());
    }
}
