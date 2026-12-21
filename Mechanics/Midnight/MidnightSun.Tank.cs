using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 4 TANK BUSTER (boss 10350028; recording t 297 / 356 / 584): mark 829639 on the tank, warn 829639 (Ø 10 → r 5, 4.1 s). A
// red r 5 circle follows the tank + "TANK n"; cards MOVE AWAY FROM THE TANK (others inside) / TANK BUSTER ON YOU (the
// tank). Then Fragile 829654 (45 s) on the tank: a row only (the other tank holds the boss), no map marker.
// 5 STRIPS (boss 10350010; t 324 / 608): 5 players marked 829609 (3 s) ~1 s apart; no recorded warn. Each cast of 10350008
// (A) / 10350009 (B) — by a dummy (base 1000) at the marked player — drops a box (show data effshare 1006–1009): origin =
// caster + right·(−8) + forward·(−8 A / +8 B), direction = yaw + 35° (A) / + 125° (B), 20 m along it, side −1.5 … +2.0 m
// (3.5 m wide, centre 0.25 m right). The dummy keeps moving / turning ~1 s after the cast, so the box FOLLOWS its current
// pose until the hit — the SETTLED pose caught 66/66 recorded hits (cast pose: 60/66, 88 false). EST, confirm in game.
// Hit ≈ 1.7 s after the cast: dashed until < 1 s left, then solid + countdown. Marked players get a red ring; card OUT OF
// THE STRIP only while inside (no "on you" card).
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
            Row("ms:frag", FS("rm.mech.ms.fragile", name), CYellow, 421, StartOf(b), EndOf(b), L("rm.mech.ms.fragileHint"));
        }
    }

    // ── Strips ──────────────────────────────────────────────────────────────────────────────────────────────────────
    // CX/CZ/CYaw = the caster pose at the cast; PX/PZ/PYaw = the latest caster pose the box is drawn from (settles after
    // ~1 s). Moved = the box was re-anchored from a later caster pose (the hit log says "settled" vs "cast" pose).
    private struct Strip
    {
        public long Hit, Caster; public bool A, Logged, Moved;
        public float CX, CZ, CYaw, PX, PZ, PYaw, OX, OZ, Yaw;
    }
    private readonly List<Strip> _strips = new();
    private long _stLast;                  // tick of the latest strip cast (sequence join)
    private int  _stCount;                 // strips cast in the current sequence

    private void ResetStrips() { _strips.Clear(); _stLast = 0; _stCount = 0; }

    // A strip cast (from Index → OnCast, once per cast).
    private void StripCast(in MsCast c)
    {
        if (!c.HasPos || float.IsNaN(c.Yaw)) { Log?.Invoke($"strip cast {c.Skill} without a pose — not drawn"); return; }
        bool a = c.Skill == CStripA;
        var s = new Strip { Hit = c.Tick + StripHitMs, Caster = c.Caster, A = a, CX = c.X, CZ = c.Z, CYaw = c.Yaw };
        StripPlace(ref s, c.X, c.Z, c.Yaw);
        if (c.Tick - _stLast > StripSeqGapMs) _stCount = 0;
        _stLast = c.Tick; _stCount++;
        _strips.Add(s);
        Log?.Invoke($"strip {_stCount}/{StripCount} {(a ? "A" : "B")} by {c.Caster}: cast pose ({c.X:0.0},{c.Z:0.0}) yaw {c.Yaw:0.0} → box centre line from ({s.OX:0.0},{s.OZ:0.0}) dir {Wrap(s.Yaw):0.0}, {StripL} × {StripW} m (follows the caster until it settles)");
    }

    // Box from a caster pose (show data effshare 1006–1009): origin = pose + right·(−8) + forward·(−8 A / +8 B), direction
    // = yaw + 35° (A) / + 125° (B). The box is a centred strip whose centre line sits StripSideShift to the RIGHT of that
    // origin line (recorded hits at side −1.5 … +2.0 m from the SETTLED pose).
    private static void StripPlace(ref Strip s, float x, float z, float yaw)
    {
        var (fx, fz) = Fwd(yaw);
        float rx = fz, rz = -fx;                             // right = (cos yaw, −sin yaw)
        float ox = x - rx * StripBack + fx * (s.A ? -StripBack : StripBack);
        float oz = z - rz * StripBack + fz * (s.A ? -StripBack : StripBack);
        float by = yaw + (s.A ? StripRotA : StripRotB);
        var (dx, dz) = Fwd(by);
        s.OX = ox + dz * StripSideShift; s.OZ = oz - dx * StripSideShift; s.Yaw = by;
        s.PX = x; s.PZ = z; s.PYaw = yaw;
    }

    private void StripRules()
    {
        int live = 0;
        if (_now - _stLast > StripSeqGapMs) _stCount = 0;
        for (int i = _strips.Count - 1; i >= 0; i--)
        {
            var s = _strips[i];
            if (_now > s.Hit + 300) { _strips.RemoveAt(i); continue; }
            // The casting dummy keeps moving / turning ~1 s after the cast (1–2 m, +5…+20°), then holds still until the hit:
            // follow its CURRENT pose; not in the frame → keep the last box.
            if (_now < s.Hit && TryEnt(s.Caster, out var ce) && ce.HasPos && !float.IsNaN(ce.Yaw)
                && (ce.X != s.PX || ce.Z != s.PZ || ce.Yaw != s.PYaw))
            {
                StripPlace(ref s, ce.X, ce.Z, ce.Yaw);
                s.Moved = true;
                _strips[i] = s;
            }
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
        Row("ms:strips", F2("rm.mech.ms.strips", Math.Min(_stCount, StripCount), StripCount), CRed, 430, 0, 0,
            L("rm.mech.ms.stripsHint"));
    }

    // Developer: who stood in the box when it fired (the source's positions at the hit) — checks the estimated size.
    private void StripHitLog(in Strip s)
    {
        if (Log == null) return;
        var sb = new System.Text.StringBuilder();
        foreach (var e in _f.Ents)
            if (e.IsPlayer && e.HasPos && InBox(e.X, e.Z, s.OX, s.OZ, s.Yaw, StripW, StripL))
                sb.Append(sb.Length > 0 ? ", " : "").Append(NameOf(e.Uuid));
        string pose = s.Moved ? $"settled pose ({s.PX:0.0},{s.PZ:0.0}) yaw {s.PYaw:0.0}, cast was ({s.CX:0.0},{s.CZ:0.0}) yaw {s.CYaw:0.0}"
                              : $"cast pose ({s.CX:0.0},{s.CZ:0.0}) yaw {s.CYaw:0.0} (caster not followed)";
        Log($"strip {(s.A ? "A" : "B")} fired at ({s.OX:0.0},{s.OZ:0.0}) dir {Wrap(s.Yaw):0.0} from {pose}: inside = {(sb.Length > 0 ? sb.ToString() : "nobody")}");
    }
}
