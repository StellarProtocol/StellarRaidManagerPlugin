using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 1 VORTEX (tips 1009001/02; recording t 187 and 452). Vortex 103509 at the centre carries 829623 for the whole phase;
// the boss carries the 54 s bar 829658 (= the row timer — at 0 the vortex collapses). Light Constructs 103508 (first
// vortex) / 103511 (second) — 3 at a triangle r ≈ 12.4 — are alive while they carry 829635; losing it, despawning or HP ≤ 0
// = dead (any one is enough — see VortexRules).
//   Expand: 829624 pull (0.5 s) on the vortex, then 829627 (warn 829627 Ø 21 → r 10.5, 5 s warn / 6 s buff): red circle +
//   "OUT n"; card GET OUT only while the viewed player is inside. No guide line (spec).
//   Meteors: 829626 on 3 players (6.5 s); each drops 3 warns 1035001901 (r 5, 2.7 s) 2 s apart, ≈ 1.85 s after the mark.
//   Dashed orange r 5 ring follows each meteor player; a dropped warn = solid red r 5 circle (NO number — user 12-21) that fades out over 1 s after its impact.
//   Card METEORS ON YOU for the target (red "PARTY IN RANGE" when a teammate is within 5 m).
// The "line laser" 10350020 was never seen → not drawn (spec).
internal sealed partial class MidnightSun
{
    private bool _vxOn;
    private long _vxStart, _vxUuid;
    private struct Lc { public long Uuid; public float X, Z; public bool Alive; }
    private readonly List<Lc> _lc = new();
    private readonly HashSet<long> _lcDead = new();       // constructs seen dying (any vortex); cleared by Reset() only
    private const long VxLcSlackMs = 5000;                 // a construct's 829635 may start a little before the vortex buff
    private long _mtStart;                               // the current meteor wave's mark start
    private readonly List<long> _mtPlayers = new();
    private long _vxExpandLogged, _mtLogged;

    private void ResetVortex()
    {
        _vxOn = false; _vxStart = _vxUuid = 0; _lc.Clear(); _mtStart = 0; _mtPlayers.Clear(); _vxExpandLogged = _mtLogged = 0;
    }

    private void VortexRules()
    {
        int vi = -1;
        MsBuff vb = default;
        for (int i = 0; i < _f.Ents.Count; i++)
            if (_f.Ents[i].Base == Vortex && BuffOn(_f.Ents[i].Uuid, BVortex, out vb)) { vi = i; break; }
        if (vi < 0)
        {
            if (_vxOn) { Log?.Invoke($"vortex end ({Alive()}/{VxConstructs} constructs alive)"); ResetVortex(); }
            Meteors(0f, 0f);                             // drops can outlive the vortex buff by a moment
            return;
        }
        var v = _f.Ents[vi];
        if (!_vxOn || _vxUuid != v.Uuid)
        {
            _vxOn = true; _vxUuid = v.Uuid; _vxStart = StartOf(vb); _lc.Clear();
            Log?.Invoke($"vortex start at {Pose(v.HasPos, v.X, v.Z, float.NaN)}");
        }
        float cx = v.HasPos ? v.X : 0f, cz = v.HasPos ? v.Z : 0f;

        // Light Constructs: alive = present, carries 829635, HP > 0 (MsEnt.Dead: replay `hp` events / live framework vitals),
        // and its 829635 began with THIS vortex (≥ start − VxLcSlackMs). Dead (grey ×) on ANY of: despawned (not in the frame),
        // 829635 removed, HP ≤ 0 — recording 195120's last construct of vortex 2 hit HP 0 at 501.0 with neither a despawn
        // nor a 829635 removal. A dead uuid never comes back (_lcDead; only a full Reset clears it), so nothing of vortex 1
        // can leak into vortex 2.
        foreach (var e in _f.Ents)
        {
            if (e.Base != LcA && e.Base != LcB || !e.HasPos || e.Dead || !BuffOn(e.Uuid, BLcActive, out var lb)) continue;
            if (_lcDead.Contains(e.Uuid) || StartOf(lb) < _vxStart - VxLcSlackMs) continue;
            int k = LcIndex(e.Uuid);
            if (k < 0) _lc.Add(new Lc { Uuid = e.Uuid, X = e.X, Z = e.Z, Alive = true });
            else { var l = _lc[k]; l.X = e.X; l.Z = e.Z; l.Alive = true; _lc[k] = l; }
        }
        for (int k = 0; k < _lc.Count; k++)
        {
            var l = _lc[k];
            if (!l.Alive) continue;
            string why = !TryEnt(l.Uuid, out var le) ? "despawned" : le.Dead ? "HP 0" : !HasBuff(l.Uuid, BLcActive) ? "829635 removed" : "";
            if (why.Length == 0) continue;
            l.Alive = false; _lc[k] = l;
            _lcDead.Add(l.Uuid);
            Log?.Invoke($"light construct dead ({why}) at ({l.X:0.0},{l.Z:0.0}) → {Alive()}/{VxConstructs} alive");
        }
        int alive = Alive();

        // Timer = the boss's 54 s bar.
        long end = 0;
        for (int i = 0; i < _f.Ents.Count; i++)
            if (!_f.Ents[i].IsPlayer && BuffOn(_f.Ents[i].Uuid, BVortexBar, out var bar)) { end = EndOf(bar); break; }

        // Expanding.
        long expEnd = 0;
        if (BuffOn(v.Uuid, BExpand, out var eb))
        {
            long s = StartOf(eb);
            expEnd = WarnFor(WExpand, v.Uuid, s - 2000, s + 500, out var w) ? w.Tick + VxExpandWarnMs : s + VxExpandBuffMs;
            if (expEnd <= _now) expEnd = 0;
            else if (_vxExpandLogged != s) { _vxExpandLogged = s; Log?.Invoke($"vortex expand r {VxExpandR} for {(expEnd - _now) / 1000f:0.0}s"); }
        }

        string label = F2("rm.mech.ms.vortexLc", alive, VxConstructs);
        string detail = expEnd > 0 ? ExpandDetail(Secs(expEnd)) : L("rm.mech.ms.vortexHint");
        Row("ms:vortex", label, CYellow, 400, end > 0 ? StartOf(vb) : 0, end, detail);

        // Map: marker (not while the red circle shows), constructs, expansion.
        if (expEnd > 0)
        {
            Circle(Shapes, cx, cz, VxExpandR, CRed, 0.28f);
            Text(Shapes, cx, cz + VxExpandR + 2f, MapSec("OUT", expEnd), CRed, 2.6f);
            if (_selfOk && InCircle(_sx, _sz, cx, cz, VxExpandR))
                Card("ms:vx:out", 10, L("rm.mech.ms.n.vortex"), L("rm.mech.ms.getOut"), L("rm.mech.ms.getOutLine"), CRed, true,
                     expEnd - VxExpandWarnMs, expEnd);
        }
        else
        {
            Circle(Shapes, cx, cz, VxMarkR, CYellow, 0.12f, dashed: true);
            Circle(Shapes, cx, cz, 0.7f, CYellow, 1f);
            Text(Shapes, cx, cz + VxMarkR + 1.7f, "VORTEX", CYellow);
        }
        foreach (var l in _lc)
        {
            if (l.Alive) { Mark(MsShapeKind.Diamond, l.X, l.Z, CYellow); Text(Shapes, l.X, l.Z + 3.1f, "LC", CYellow, 2f); }
            else Mark(MsShapeKind.Cross, l.X, l.Z, CGrey);
        }
        Meteors(cx, cz);
    }

    private int LcIndex(long uuid)
    {
        for (int k = 0; k < _lc.Count; k++) if (_lc[k].Uuid == uuid) return k;
        return -1;
    }

    private int Alive()
    {
        int n = 0;
        foreach (var l in _lc) if (l.Alive) n++;
        return n;
    }

    private string ExpandDetail(int secs)
    {
        if (Cached("vx:exp", secs, out var t)) return t;
        return Store("vx:exp", secs, Col(HexRed, F1("rm.mech.ms.expandIn", secs)) + ": " + L("rm.mech.ms.expandHint"));
    }

    // ── Meteors ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private void Meteors(float cx, float cz)
    {
        _mtPlayers.Clear();
        long end = 0, start = 0;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BMeteor || !TryEnt(b.Target, out var p) || !p.IsPlayer) continue;
            _mtPlayers.Add(b.Target);
            long s = StartOf(b);
            if (start == 0 || s < start) start = s;
            if (EndOf(b) > end) end = EndOf(b);
            if (p.HasPos) Circle(Shapes, p.X, p.Z, MeteorR, COrange, IsSelf(b.Target) ? 0.10f : 0f, dashed: true,
                                 faint: !IsSelf(b.Target));
        }
        if (start > 0 && Math.Abs(start - _mtStart) > 1000)
        {
            _mtStart = start;
            if (_mtLogged != start) { _mtLogged = start; Log?.Invoke($"meteors on {_mtPlayers.Count} player(s)"); }
        }

        // Drops on the ground (their own 2.7 s warns); the step after the mark only feeds the card's "drops left".
        int maxStep = 0;
        foreach (var w in _warns)
        {
            if (w.Show != WDrop || !w.HasPos || _mtStart == 0 || w.Tick < _mtStart) continue;
            int step = Math.Clamp((int)((w.Tick - _mtStart) / DropStepMs) + 1, 1, MeteorDrops);
            if (step > maxStep) maxStep = step;
            long hit = w.Tick + DropMs;
            if (_now < hit) { Circle(Shapes, w.X, w.Z, MeteorR, CRed, 0.25f); continue; }   // no number (user 12-21)
            if (_now >= hit + DropFadeMs) continue;
            // After the impact: fade out (fill → 0, faint outline) over DropFadeMs instead of vanishing at once.
            Circle(Shapes, w.X, w.Z, MeteorR, CRed, 0.25f * (1f - (_now - hit) / (float)DropFadeMs), faint: true);
        }
        if (_mtPlayers.Count == 0) return;
        Row("ms:meteor", L("rm.mech.ms.meteors"), COrange, 401, end > 0 ? start : 0, end,
            OnList("mt", _mtPlayers, L("rm.mech.ms.meteorsHint")));

        if (!_selfOk) return;
        foreach (long u in _mtPlayers)
        {
            if (!IsSelf(u)) continue;
            bool near = false;
            foreach (var e in _f.Ents)
                if (e.IsPlayer && !e.Dead && e.HasPos && !IsSelf(e.Uuid) && InCircle(e.X, e.Z, _sx, _sz, PartyNearM)) { near = true; break; }
            int left = Math.Max(0, MeteorDrops - maxStep);
            Card("ms:vx:meteor", 12, L("rm.mech.ms.meteors"), L(near ? "rm.mech.ms.partyInRange" : "rm.mech.ms.meteorsOnYou"),
                 F1("rm.mech.ms.meteorLine", left), near ? CRed : COrange, near, start, end);
        }
    }
}
