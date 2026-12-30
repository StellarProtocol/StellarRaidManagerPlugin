using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// The REPLAY source of the Midnight Sun (and Polar Night) rules (spec §7): a loaded recording at time T, "self" = the View-as player. The
// frame clock is the recording's t (ms). Entities = players + the rule config ids alive at T (sampled positions); buffs =
// the Midnight Sun records covering T (ReplayData.MsBuffs, start = the buff's own create time); warns / casts = those of
// the last MidnightSun.WarnKeepMs, Seq = their index (monotonic in time). The caller resets the rules on a seek (Jumped).
// Pure managed (no game objects) — the offline harness drives it too. ≤ 10 Hz; lists are reused (no per-tick allocation).
internal sealed partial class MsReplaySource : IMsSource
{
    private readonly ReplayData _d;
    private readonly Func<long, string> _name;
    private readonly List<ReplayEnt> _pnDummies = new();   // the recording's Polar Night dummies: black holes (6 sets of 4 per kill), Twin Swords
    public int T;                          // recording time to fill for
    public long ViewAs;                    // 0 = the recorder
    private int _lastT = -1;
    private long _lastView = -1;

    // Entity ids the replay needs (MidnightSun.Bases minus the casters / warn hosts whose pose comes with their event; a
    // strip caster joins per cast in Fill).
    private static readonly int[] ReplayBases =
    {
        MidnightSun.Boss, MidnightSun.BossB, MidnightSun.BossC, MidnightSun.Vortex, MidnightSun.LcA, MidnightSun.LcB,
        MidnightSun.Domain, MidnightSun.Pillar, MidnightSun.Yellow, MidnightSun.PhK, MidnightSun.PhS, MidnightSun.PhL,
        MidnightSun.PhB, MidnightSun.Orb, MidnightSun.SkyDomain, MidnightSun.Strike, MidnightSun.OrbBoom,
        PolarNight.Core, PolarNight.CoreB, PolarNight.CoreC, PolarNight.Caster, PolarNight.LightMoon, PolarNight.DarkMoon, PolarNight.DarkLight,   // Phase III (Mechanics/Polar)
    };
    private const int StripFollowMs = 2500;   // a strip caster stays in the frame this long after its cast (hit at 1.7 s)
    private static readonly HashSet<long> Shows = RuleShows();
    private static HashSet<long> RuleShows() { var s = new HashSet<long>(MidnightSun.WarnShows); s.UnionWith(PolarNight.WarnShows); return s; }

    public MsReplaySource(ReplayData d)
    {
        _d = d;
        _name = u => _d.Ent(u)?.Name ?? "";
        foreach (var c in d.MsCasts)
            if (c.Skill is PolarNight.CHole or PolarNight.CSword && d.Ent(c.Caster) is { } e && !_pnDummies.Contains(e)) _pnDummies.Add(e);
    }

    public long SelfUuid => ViewAs != 0 ? ViewAs : _d.Local;

    /// <summary>True when the time / View-as moved in a way the rules can't follow incrementally (a seek, a jump back, a
    /// different player): the caller Reset()s the rules before this Fill.</summary>
    public bool Jumped => _lastT < 0 || T < _lastT || T - _lastT > 1500 || _lastView != SelfUuid;

    public bool Fill(MsFrame f)
    {
        f.Clear();
        f.Now = T; f.Self = SelfUuid; f.Replay = true; f.Name = _name;
        _lastT = T; _lastView = f.Self;

        foreach (var e in _d.Players) AddEnt(f, e, 0);
        foreach (int b in ReplayBases) foreach (var e in _d.Of(b)) AddEnt(f, e, b);

        // Buffs live at T (sorted by Start → stop at the first one starting later).
        foreach (var b in _d.MsBuffs)
        {
            if (b.Start > T) break;
            if (T >= b.End) continue;
            f.Buffs.Add(new MsBuff { Target = b.Target, Fire = b.Fire, Id = b.Id, Layer = b.Layer,
                                     Start = b.Create != 0 ? b.Create : b.Start, Dur = b.Dur });
        }

        int from = T - (int)MidnightSun.WarnKeepMs;
        var warns = _d.Warns;
        var shows = _d.IsCavern ? CavernShows : Shows;
        for (int i = Lower(warns, from); i < warns.Length && warns[i].T <= T; i++)
        {
            var w = warns[i];
            if (!shows.Contains(w.Show)) continue;
            f.Warns.Add(new MsWarn { Seq = i, Show = w.Show, Host = w.Host, Tick = w.T, HasPos = w.HasPos, X = w.PX, Z = w.PZ,
                                     Yaw = w.Yaw, Cat = w.Cat });
        }
        var casts = _d.MsCasts;
        long lastCaster = 0;
        for (int i = 0; i < casts.Length && casts[i].T <= T; i++)
        {
            var c = casts[i];
            if (c.T < from) continue;
            f.Casts.Add(new MsCast { Seq = i, Caster = c.Caster, Base = c.Base, Skill = c.Skill, Tick = c.T, HasPos = c.HasPos,
                                     X = c.X, Z = c.Z, Yaw = c.Yaw });
            // A strip's casting dummy (generic base 1000 — not in ReplayBases: the raid records many) joins the frame while
            // its box is live, so the rules follow its pose as it settles after the cast (MidnightSun.Tank.cs).
            if ((c.Skill == MidnightSun.CStripA || c.Skill == MidnightSun.CStripB) && T - c.T <= StripFollowMs
                && c.Caster != lastCaster && _d.Ent(c.Caster) is { } ce)
            { AddEnt(f, ce, MidnightSun.StripCaster); lastCaster = c.Caster; }
        }
        FillPolar(f, from);
        if (_d.IsCavern) FillCavern(f);                      // CavernZero/MsReplaySource.Cavern.cs
        return true;
    }

    // Polar Night: the hole / sword dummies alive at T (base 1000 as well → only those with the rule casts), the hole hits, and
    // the viewed player's recorded HP.
    private void FillPolar(MsFrame f, int from)
    {
        foreach (var h in _pnDummies) AddEnt(f, h, PolarNight.HoleBase);
        if (_d.Ent(f.Self) is { } me && me.HpAt(T, out long hp, out _, out _)) f.SelfHp = hp;
        var hits = _d.HoleHits;
        for (int i = 0; i < hits.Length && hits[i].T <= T; i++)
            if (hits[i].T >= from) f.Hits.Add(new MsHit { Seq = i, Target = hits[i].Target, Tick = hits[i].T });
    }

    private void AddEnt(MsFrame f, ReplayEnt e, int baseId)
    {
        if (T < e.SpawnT || T >= e.DespawnT) return;
        // Dead: players from death / revive; others (Light Constructs) also at a recorded HP ≤ 0 (a construct can reach 0
        // without a death line, despawn or buff removal — recording 195120, 501.0).
        bool dead = e.DeadAt(T, out _) || (!e.IsPlayer && e.HpAt(T, out long hp, out _, out _) && hp <= 0);
        var m = new MsEnt { Uuid = e.Uuid, Base = baseId, IsPlayer = e.IsPlayer, Yaw = float.NaN, Dead = dead,
                            Own = e.Own, Tank = e.IsPlayer && PolarNight.IsTankClass(e.ClassAt(T)) };
        if (e.TrySample(T, out float x, out _, out float z, out float yaw)) { m.HasPos = true; m.X = x; m.Z = z; m.Yaw = yaw; }
        f.Ents.Add(m);
    }

    // First index with T ≥ t (warns sorted by T).
    private static int Lower(ReplayWarn[] a, int t)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (a[mid].T < t) lo = mid + 1; else hi = mid; }
        return lo;
    }
}
