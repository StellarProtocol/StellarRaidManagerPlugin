using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 3 PHANTOMS (recording t 277, 363, 373, 410, 563, 622). Players get marks 829640 (fake) / 829641 (real), 5 s; the REAL
// spawn spots are the warns 1035000501 (Ø 10 → r 5) — drawn as purple dashed circles + "P" + countdown; the fakes
// (1035000401) are not drawn. A wave with a single 829641 and no 829640 = the 3-Sin-stack extra summon → its target gets
// PHANTOM COMING TO YOU. Phantoms: 103501 katana K, 103502 staff S, 103503 spear L, 103504 bow B — purple diamond + letter.
// Their FIRST skill is their own warn (shape per type, MidnightSun.cs PhWarnMs / PhR / PhFwd): countdown on the map, card
// DODGE IN only while the viewed player is inside. Dodged = Praise 829607 on a player whose fire is that phantom → the
// phantom leaves the map ("Dodged by <name>"). Missed = its warn ended (+ grace), no Praise, phantom still up → red diamond
// + "RAID n" until its second skill (109x12 cast) — the raid hit (+1 Sin count for everyone).
internal sealed partial class MidnightSun
{
    private struct Ph
    {
        public long Uuid, WarnT, WarnEnd, Dodger;
        public int  Type;                    // 0 K, 1 S, 2 L, 3 B
        public bool Warned, Dodged, Gone, Hit;
        public float X, Z, Yaw;              // warn pose (fixed at the warn)
    }
    private readonly List<Ph> _ph = new();
    private long _phIdleSince;
    private int  _phSpotsLogged;
    private static readonly string[] PhLetter = { "K", "S", "L", "B" };
    private static readonly string[] PhTypeKey = { "rm.mech.ms.ph.katana", "rm.mech.ms.ph.staff", "rm.mech.ms.ph.spear", "rm.mech.ms.ph.bow" };

    private void ResetPhantom() { _ph.Clear(); _phIdleSince = 0; _phSpotsLogged = 0; }

    private static int PhType(int baseId) => baseId switch { PhK => 0, PhS => 1, PhL => 2, PhB => 3, _ => -1 };

    private static int PhTypeOfWarn(long show) => show switch { WPhK => 0, WPhS => 1, WPhL => 2, WPhB => 3, _ => -1 };

    private void PhantomRules()
    {
        // Spawn spots (real only) + marks.
        int coming = 0; long spotEnd = 0, spotStart = 0;
        foreach (var w in _warns)
        {
            if (w.Show != WSpot || w.Tick + SpotMs <= _now || !w.HasPos) continue;
            coming++;
            if (w.Tick + SpotMs > spotEnd) { spotEnd = w.Tick + SpotMs; spotStart = w.Tick; }
            Circle(Shapes, w.X, w.Z, SpotR, CPurple, 0.15f, dashed: true);
            Text(Shapes, w.X, w.Z, "P", CPurple, 2.4f);
            Text(Shapes, w.X, w.Z + SpotR + 1.7f, MapSec("", w.Tick + SpotMs), CPurple, 2.2f);
        }
        if (coming != _phSpotsLogged) { if (coming > 0) Log?.Invoke($"phantoms: {coming} spawn spot(s) (r {SpotR})"); _phSpotsLogged = coming; }
        int real = 0, fake = 0; long realTarget = 0; MsBuff realBuff = default;
        foreach (var b in _f.Buffs)
        {
            if (b.Id == BMarkReal) { real++; realTarget = b.Target; realBuff = b; }
            else if (b.Id == BMarkFake) fake++;
        }
        if (real == 1 && fake == 0 && IsSelf(realTarget))
            Card("ms:ph:coming", 25, L("rm.mech.ms.n.phantoms"), L("rm.mech.ms.phantomComing"), L("rm.mech.ms.phComingLine"),
                 CPurple, false, StartOf(realBuff), EndOf(realBuff));

        TrackPhantoms();

        // Map + cards per phantom.
        int up = 0, dodged = 0, missed = 0; long upEnd = long.MaxValue, raidEnd = 0;
        for (int i = 0; i < _ph.Count; i++)
        {
            var p = _ph[i];
            if (p.Dodged) { dodged++; continue; }
            if (p.Gone || p.Hit) continue;
            if (!TryEnt(p.Uuid, out var e) || !e.HasPos) continue;
            bool warnLive = p.Warned && _now < p.WarnEnd;
            bool miss = p.Warned && _now >= p.WarnEnd + PhDodgeGraceMs;
            if (miss)
            {
                missed++;
                long hit = p.WarnEnd + PhRaidHitMs;
                if (hit > raidEnd) raidEnd = hit;
                Mark(MsShapeKind.Diamond, e.X, e.Z, CRed, PhLetter[p.Type]);
                Text(Shapes, e.X, e.Z + 4.5f, MapSec("RAID", hit), CRed, 2.2f);
                continue;
            }
            up++;
            if (warnLive)
            {
                if (p.WarnEnd < upEnd) upEnd = p.WarnEnd;
                PhShape(p);
                if (_selfOk && PhInside(p))
                    Card("ms:ph:dodge", 5, L("rm.mech.ms.n.phantoms"), L("rm.mech.ms.dodgeIn"), L("rm.mech.ms.dodgeLine"), CRed, true,
                         p.WarnT, p.WarnEnd);
            }
            Mark(MsShapeKind.Diamond, e.X, e.Z, CPurple, PhLetter[p.Type]);
        }

        // Row.
        int total = _ph.Count;
        if (coming > 0)
            Row("ms:ph", F1("rm.mech.ms.phComing", coming), CPurple, 450, spotStart, spotEnd, L("rm.mech.ms.phComingHint"));
        else if (up > 0)
            Row("ms:ph", F1("rm.mech.ms.phUp", up), CPurple, 450, upEnd != long.MaxValue ? _now : 0,
                upEnd != long.MaxValue ? upEnd : 0, UpDetail());
        else if (total > 0 && (dodged > 0 || missed > 0) && (missed > 0 || _now - _phIdleSince < 3000 || _phIdleSince == 0))
            Row("ms:ph", F2("rm.mech.ms.phDodged", dodged, total), missed > 0 ? CRed : CPurple, 450,
                raidEnd > _now ? _now : 0, raidEnd > _now ? raidEnd : 0, ResultDetail(missed > 0 ? Secs(raidEnd) : -1));
    }

    // Phantom bookkeeping: new phantoms join the wave; their first-skill warn, Praise (dodged), second skill (hit), gone.
    private void TrackPhantoms()
    {
        bool any = false;
        foreach (var e in _f.Ents)
        {
            int type = PhType(e.Base);
            if (type < 0) continue;
            any = true;
            if (PhIndex(e.Uuid) < 0)
            {
                _ph.Add(new Ph { Uuid = e.Uuid, Type = type });
                Log?.Invoke($"phantom {PhLetter[type]} up at ({e.X:0.0},{e.Z:0.0})");
            }
        }
        for (int i = 0; i < _ph.Count; i++)
        {
            var p = _ph[i];
            if (!p.Warned)
                for (int k = _warns.Count - 1; k >= 0; k--)
                {
                    var w = _warns[k];
                    if (w.Host != p.Uuid || PhTypeOfWarn(w.Show) < 0) continue;
                    int t = PhTypeOfWarn(w.Show);
                    p.Warned = true; p.WarnT = w.Tick; p.WarnEnd = w.Tick + PhWarnMs[t]; p.Type = t;
                    p.X = w.X; p.Z = w.Z; p.Yaw = w.Yaw;
                    if (!w.HasPos && TryEnt(p.Uuid, out var pe)) { p.X = pe.X; p.Z = pe.Z; p.Yaw = pe.Yaw; }
                    Log?.Invoke($"phantom {PhLetter[t]} first skill: {PhShapeText(t)} at {Pose(true, p.X, p.Z, p.Yaw)}, {PhWarnMs[t] / 1000f:0.0}s");
                    break;
                }
            if (!p.Dodged)
                foreach (var b in _f.Buffs)
                    if (b.Id == BPraise && b.Fire == p.Uuid)
                    {
                        p.Dodged = true; p.Dodger = b.Target;
                        Log?.Invoke($"phantom {PhLetter[p.Type]} dodged by {NameOf(b.Target)}");
                        break;
                    }
            if (!p.Hit)
                foreach (var c in _casts)
                    if (c.Caster == p.Uuid && (c.Skill == CPhK2 || c.Skill == CPhS2 || c.Skill == CPhL2 || c.Skill == CPhB2))
                    {
                        p.Hit = true;
                        if (!p.Dodged) Log?.Invoke($"phantom {PhLetter[p.Type]} missed → raid hit at {(c.Tick - p.WarnEnd) / 1000f:0.0}s after its warn");
                        break;
                    }
            if (!p.Gone && !TryEnt(p.Uuid, out _)) p.Gone = true;
            _ph[i] = p;
        }
        // Wave over: no phantom left up and no spot warn running for PhWaveIdleMs → forget it (the dodged list goes too).
        bool live = any;
        foreach (var w in _warns) if (w.Show == WSpot && w.Tick + SpotMs > _now) live = true;
        if (live) _phIdleSince = 0;
        else if (_ph.Count > 0)
        {
            if (_phIdleSince == 0) _phIdleSince = _now;
            else if (_now - _phIdleSince > PhWaveIdleMs) { Log?.Invoke($"phantom wave over ({_ph.Count} phantom(s))"); _ph.Clear(); _phIdleSince = 0; }
        }
    }

    private int PhIndex(long uuid)
    {
        for (int i = 0; i < _ph.Count; i++) if (_ph[i].Uuid == uuid) return i;
        return -1;
    }

    private static string PhShapeText(int t) => t switch
    {
        0 => $"fan r {PhR[0]} {PhFanHalf * 2:0}°", 2 => $"box {PhSpearW} × {PhSpearL} m",
        _ => $"circle r {PhR[t]} +{PhFwd[t]} m fwd",
    };

    private void PhShape(in Ph p)
    {
        string sec = MapDec("", p.WarnEnd);
        var (fx, fz) = Fwd(float.IsNaN(p.Yaw) ? 0f : p.Yaw);
        switch (p.Type)
        {
            case 0:
                Shapes.Add(new MsShape { Kind = MsShapeKind.Fan, X = p.X, Z = p.Z, R = PhR[0], Yaw = p.Yaw, Half = PhFanHalf,
                                         Color = CRed, Fill = 0.35f });
                Text(Shapes, p.X, p.Z + PhR[0] + 1.6f, sec, CWhite, 2.4f);
                break;
            case 2:
                Shapes.Add(new MsShape { Kind = MsShapeKind.Box, X = p.X, Z = p.Z, Yaw = p.Yaw, W = PhSpearW, L = PhSpearL,
                                         Color = CRed, Fill = 0.35f });
                Text(Shapes, p.X + fx * PhSpearL / 2f, p.Z + fz * PhSpearL / 2f, sec, CWhite, 2.4f);
                break;
            default:
                float cx = p.X + fx * PhFwd[p.Type], cz = p.Z + fz * PhFwd[p.Type];
                Circle(Shapes, cx, cz, PhR[p.Type], CRed, 0.35f);
                Text(Shapes, cx, cz, sec, CWhite, 2.4f);
                break;
        }
    }

    private bool PhInside(in Ph p)
    {
        float yaw = float.IsNaN(p.Yaw) ? 0f : p.Yaw;
        var (fx, fz) = Fwd(yaw);
        return p.Type switch
        {
            0 => InFan(_sx, _sz, p.X, p.Z, PhR[0], yaw, PhFanHalf),
            2 => InBox(_sx, _sz, p.X, p.Z, yaw, PhSpearW, PhSpearL),
            _ => InCircle(_sx, _sz, p.X + fx * PhFwd[p.Type], p.Z + fz * PhFwd[p.Type], PhR[p.Type]),
        };
    }

    // Still up and not (yet) missed.
    private bool PhUp(in Ph p) => !p.Dodged && !p.Gone && !p.Hit && !(p.Warned && _now >= p.WarnEnd + PhDodgeGraceMs);

    // "Staff, Staff: stand in the red and dodge the hit".
    private string UpDetail()
    {
        long sig = 0;
        foreach (var p in _ph) if (PhUp(p)) sig = sig * 5 + p.Type + 1;
        if (Cached("ph:up", sig, out var t)) return t;
        var sb = new System.Text.StringBuilder();
        foreach (var p in _ph)
        {
            if (!PhUp(p)) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(L(PhTypeKey[p.Type]));
        }
        return Store("ph:up", sig, FS("rm.mech.ms.phUpHint", sb.ToString()));
    }

    // "Dodged by Cecil · Missed: raid hit in 2 s (+1 Sin count for everyone)".
    private string ResultDetail(int missSecs)
    {
        long sig = missSecs + 1;
        foreach (var p in _ph) if (p.Dodged) sig = sig * 1_000_003L + p.Dodger;
        if (Cached("ph:res", sig, out var t)) return t;
        var sb = new System.Text.StringBuilder();
        foreach (var p in _ph)
        {
            if (!p.Dodged) continue;
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(Col(HexGreen, L("rm.mech.ms.dodged"))).Append(' ').Append(FS("rm.mech.ms.dodgedBy", NameOf(p.Dodger)));
        }
        if (missSecs >= 0)
        {
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(Col(HexRed, L("rm.mech.ms.missed"))).Append(": ").Append(F1("rm.mech.ms.missedLine", missSecs));
        }
        return Store("ph:res", sig, sb.ToString());
    }
}
