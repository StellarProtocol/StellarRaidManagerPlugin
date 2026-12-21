using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 4 TANK BUSTER (boss 10350028; recording t 297 / 356 / 584): mark 829639 on the tank, warn 829639 (Ø 10 → r 5, 4.1 s). A
// red r 5 circle follows the tank + "TANK n"; cards MOVE AWAY FROM THE TANK (others inside) / TANK BUSTER ON YOU (the
// tank). Then Fragile 829654 (45 s) on the tank: a row only (the other tank holds the boss), no map marker.
// 5 STRIPS (boss 10350010; t 324 / 608): 5 players marked 829609 (3 s) ~1 s apart; no recorded warn. Each cast of 10350008
// (A) / 10350009 (B) — by a dummy at the marked player, its own pose — drops a box (show data effshare 1006–1009):
// corner = caster + right·(−8) + forward·(−8 A / +8 B), direction = yaw + 35° (A) / + 125° (B), 20 m along it and 4.5 m to
// its right (size ESTIMATED from the recorded hits: along 2–20 m, side 0–4.1 m — logged, confirm in game). Hit ≈ 1.7 s after the cast: dashed until < 1 s
// left, then solid + countdown. Marked players get a red ring; card OUT OF THE STRIP only while inside (no "on you" card).
internal sealed partial class MidnightSun
{
    private long _tbLogged;

    private void TankRules()
    {
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BTank || !TryEnt(b.Target, out var t) || !t.IsPlayer) continue;
            long s = StartOf(b);
            long hit = WarnFor(WTank, 0, s - 1500, s + 500, out var w) ? w.Tick + TankMs : s + TankMs;
            if (hit <= _now) continue;
            if (_tbLogged != s) { _tbLogged = s; Log?.Invoke($"tank buster on {NameOf(b.Target)} (r {TankR}, {(hit - _now) / 1000f:0.0}s)"); }
            Row("ms:tb", FS("rm.mech.ms.tankBuster", NameOf(b.Target)), CRed, 420, hit - TankMs, hit, L("rm.mech.ms.tbHint"));
            if (!t.HasPos) continue;
            Circle(Shapes, t.X, t.Z, TankR, CRed, 0.30f);
            Text(Shapes, t.X, t.Z - TankR - 3f, MapDec("TANK", hit), CRed, 2.4f);
            if (IsSelf(b.Target))
                Card("ms:tb:me", 3, L("rm.mech.ms.n.tankBuster"), L("rm.mech.ms.tbMe"), L("rm.mech.ms.tbMeLine"), CRed, true, hit - TankMs, hit);
            else if (_selfOk && InCircle(_sx, _sz, t.X, t.Z, TankR))
                Card("ms:tb:away", 9, L("rm.mech.ms.n.tankBuster"), L("rm.mech.ms.tbAway"), L("rm.mech.ms.tbAwayLine"), CRed, true, hit - TankMs, hit);
        }
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BFragile || !TryEnt(b.Target, out var t) || !t.IsPlayer) continue;
            string name = NameOf(b.Target);
            Row("ms:frag", FS("rm.mech.ms.fragile", name), CYellow, 421, StartOf(b), EndOf(b), FS("rm.mech.ms.fragileHint", name));
        }
    }

    // ── Strips ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private struct Strip { public long Hit; public float OX, OZ, Yaw; public bool Logged; }
    private readonly List<Strip> _strips = new();
    private long _stLast;                  // tick of the latest strip cast (sequence join)
    private int  _stCount;                 // strips cast in the current sequence

    private void ResetStrips() { _strips.Clear(); _stLast = 0; _stCount = 0; }

    // A strip cast (from Index → OnCast, once per cast).
    private void StripCast(in MsCast c)
    {
        if (!c.HasPos || float.IsNaN(c.Yaw)) { Log?.Invoke($"strip cast {c.Skill} without a pose — not drawn"); return; }
        bool a = c.Skill == CStripA;
        var (fx, fz) = Fwd(c.Yaw);
        float rx = fz, rz = -fx;                             // right = (cos yaw, −sin yaw)
        float ox = c.X - rx * StripBack + fx * (a ? -StripBack : StripBack);
        float oz = c.Z - rz * StripBack + fz * (a ? -StripBack : StripBack);
        float yaw = c.Yaw + (a ? StripRotA : StripRotB);
        // The origin is the box CORNER: the strip runs 20 m along `yaw` and 4.5 m to its RIGHT (every recorded hit sat at
        // side 0 … +4.1 m, along 2 … 20 m). The box is kept as a centred strip, so its centre line moves right by W / 2.
        var (dx, dz) = Fwd(yaw);
        ox += dz * StripW / 2f; oz -= dx * StripW / 2f;
        if (c.Tick - _stLast > StripSeqGapMs) _stCount = 0;
        _stLast = c.Tick; _stCount++;
        _strips.Add(new Strip { Hit = c.Tick + StripHitMs, OX = ox, OZ = oz, Yaw = yaw });
        Log?.Invoke($"strip {_stCount}/{StripCount} {(a ? "A" : "B")}: caster ({c.X:0.0},{c.Z:0.0}) yaw {c.Yaw:0.0} → box centre line from ({ox:0.0},{oz:0.0}) dir {Wrap(yaw):0.0}, {StripL} × {StripW} m (EST)");
    }

    private void StripRules()
    {
        int live = 0;
        if (_now - _stLast > StripSeqGapMs) _stCount = 0;
        for (int i = _strips.Count - 1; i >= 0; i--)
        {
            var s = _strips[i];
            if (_now > s.Hit + 300) { _strips.RemoveAt(i); continue; }
            if (_now >= s.Hit)
            {
                if (!s.Logged) { s.Logged = true; _strips[i] = s; StripHitLog(s); }
                continue;
            }
            live++;
            bool solid = s.Hit - _now <= StripSolidMs;
            Shapes.Add(new MsShape { Kind = MsShapeKind.Box, X = s.OX, Z = s.OZ, Yaw = s.Yaw, W = StripW, L = StripL, Color = CRed,
                                     Fill = solid ? 0.30f : 0.10f, Dashed = !solid });
            if (solid)
            {
                var (fx, fz) = Fwd(s.Yaw);
                Text(Shapes, s.OX + fx * StripL / 2f, s.OZ + fz * StripL / 2f, MapDec("", s.Hit), CWhite, 2.4f);
            }
            if (_selfOk && InBox(_sx, _sz, s.OX, s.OZ, s.Yaw, StripW, StripL))
                Card("ms:st:out", 8, L("rm.mech.ms.n.strips"), L("rm.mech.ms.outStrip"), L("rm.mech.ms.stripLine"), CRed, true,
                     s.Hit - StripHitMs, s.Hit);
        }
        bool marked = false;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BStripMark || !TryEnt(b.Target, out var p) || !p.IsPlayer || !p.HasPos) continue;
            marked = true;
            Mark(MsShapeKind.PxRing, p.X, p.Z, CRed);
        }
        if (live == 0 && !marked) return;
        int left = Math.Max(0, StripCount - _stCount);
        Row("ms:strips", F2("rm.mech.ms.strips", Math.Min(_stCount, StripCount), StripCount), CRed, 430, 0, 0,
            F1("rm.mech.ms.stripsHint", left));
    }

    // Developer: who stood in the box when it fired (the source's positions at the hit) — checks the estimated size.
    private void StripHitLog(in Strip s)
    {
        if (Log == null) return;
        var sb = new System.Text.StringBuilder();
        foreach (var e in _f.Ents)
            if (e.IsPlayer && e.HasPos && InBox(e.X, e.Z, s.OX, s.OZ, s.Yaw, StripW, StripL))
                sb.Append(sb.Length > 0 ? ", " : "").Append(NameOf(e.Uuid));
        Log($"strip fired at ({s.OX:0.0},{s.OZ:0.0}) dir {Wrap(s.Yaw):0.0}: inside = {(sb.Length > 0 ? sb.ToString() : "nobody")}");
    }
}
