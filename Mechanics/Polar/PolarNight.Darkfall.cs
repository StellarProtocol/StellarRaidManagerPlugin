using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 6 DARKFALL 10360012 (approved twilight-p3-darkfall.html, spec § 6). 2.3 s after the cast four lights r 5 appear at
// (±10, ±10). A light walks (4 m/s) while enough living players stand in it, stops at once without them, and ends on the core;
// Darkfall is over when all four are home. Outside a light Dark Corrosion grows (its card "Get into a light" is .Corrosion.cs).
//   MOVING    from the light's own steps, not from the head count (Nightmare needs more players): a step = DarkStepM away from
//             the last noted spot. The live scan reads ~5 positions a second = 0.8 m per scan while it walks; no step for
//             DarkStillMs = standing still = red. A gap between two scans counts as DarkScanMs at most: after a long hitch a light
//             may have walked off and come back to the same spot, so a hitch alone never makes it red.
//   HOME      829716 on the light. Without that buff: at the core and standing still — lights also walk ACROSS the core.
//   INSIDE    living players within DarkR; bodies of 10-stack deaths (_down) read alive and do not count.
internal sealed partial class PolarNight
{
    internal sealed class DarkLit
    {
        public long  Uuid, Seen, Step, Read, Idle;          // Step: tick of the last step · Read: of the last scan · Idle: ms without a step
        public float X, Z, NoteX, NoteZ, DirX, DirZ;        // Note = where the last step ended · Dir = its direction (0,0 = none yet)
        public bool  HasPos, Present, HadBuff, Home, Still; // Still: no step for DarkStillMs, not home
        public int   Inside;                                // living players in it
    }

    internal readonly List<DarkLit> Lights = new();
    private long _dkCast;                                   // the boss cast's tick, 0 = none seen
    private bool _dkLit;                                    // the lights of this cast have been seen
    private bool _dkGone;                                   // the lights were here and are gone, 829719 still runs (~2.5 s): no light to get into
    private long _dkGoal;                                   // the light the green line leads to

    private void ResetDarkfall() { Lights.Clear(); _dkCast = _dkGoal = 0; _dkLit = _dkGone = false; }

    /// <summary>Cast seen, lights not there yet.</summary>
    private bool DarkComing => _dkCast != 0 && !_dkLit && _now < _dkCast + DarkSpawnMs + DarkSpawnLateMs;

    private void LightRules()
    {
        foreach (var c in _f.Casts)
            if (c.Skill == CDark && c.Tick > _dkCast) { _dkCast = c.Tick; _dkLit = _dkGone = false; Log?.Invoke("darkfall: cast"); }
        foreach (var e in _f.Ents)
            if (!e.IsPlayer && e.Base == DarkLight && LightOf(e.Uuid) == null)
            {
                Lights.Add(new DarkLit { Uuid = e.Uuid, Seen = _now, Step = _now, Read = _now, HasPos = e.HasPos, X = e.X, Z = e.Z, NoteX = e.X, NoteZ = e.Z });
                Log?.Invoke($"light at ({e.X:0.0},{e.Z:0.0})");
            }
        bool any = false, were = false;
        for (int i = Lights.Count - 1; i >= 0; i--)
        {
            var l = Lights[i];
            bool here = TryEnt(l.Uuid, out var e), buff = here && HasBuff(l.Uuid, BLight);
            if (here) l.Seen = _now;
            else if (_now - l.Seen > HoleForgetMs) { Lights.RemoveAt(i); continue; }
            were |= l.Present;
            l.HadBuff |= buff;
            l.Present = here && (buff || !l.HadBuff);
            any |= l.Present;
            if (here) MoveLight(l, e);
        }
        _dkLit |= any;
        if (any) _dkGone = false; else if (were) _dkGone = true;
        if (any || DarkComing) Circle(0f, 0f, ArenaR, CInk, 0.45f, -1f);
    }

    private DarkLit? LightOf(long uuid)
    {
        for (int i = 0; i < Lights.Count; i++) if (Lights[i].Uuid == uuid) return Lights[i];
        return null;
    }

    private void MoveLight(DarkLit l, in MsEnt e)
    {
        l.Idle += Math.Min(_now - l.Read, DarkScanMs); l.Read = _now;
        if (e.HasPos)
        {
            if (!l.HasPos) { l.HasPos = true; l.NoteX = e.X; l.NoteZ = e.Z; l.Idle = 0; }
            l.X = e.X; l.Z = e.Z;
            float dx = l.X - l.NoteX, dz = l.Z - l.NoteZ, d2 = dx * dx + dz * dz;
            if (d2 >= DarkStepM * DarkStepM)
            {
                float d = MathF.Sqrt(d2);
                l.DirX = dx / d; l.DirZ = dz / d; l.NoteX = l.X; l.NoteZ = l.Z; l.Step = _now; l.Idle = 0;
            }
        }
        bool idle = l.Idle > DarkStillMs, was = l.Still, home = l.Home;
        l.Home = HasBuff(l.Uuid, BHome) || (idle && l.HasPos && Dist2(l.X, l.Z, 0f, 0f) <= DarkHomeM * DarkHomeM);
        l.Still = idle && !l.Home;
        if (Log == null) return;
        if (l.Home && !home) Log($"light {l.Uuid} home");
        else if (l.Still != was) Log($"light {l.Uuid} {(l.Still ? "stands still" : "walks")} at ({l.X:0.0},{l.Z:0.0})");
    }

    private void DarkfallRules()
    {
        if (DarkComing) { DarkSoon(); return; }
        int here = 0, home = 0, still = 0; bool inside = false;
        foreach (var l in Lights)
        {
            l.Inside = 0;
            if (!l.Present || !l.HasPos) continue;
            here++; if (l.Home) home++; if (l.Still) still++;
            inside |= _meUp && Dist2(_sx, _sz, l.X, l.Z) <= DarkR * DarkR;
        }
        if (here == 0) { _dkGoal = 0; return; }
        foreach (var p in _f.Ents)
        {
            if (!p.IsPlayer || p.Dead || !p.HasPos || _down.ContainsKey(p.Uuid)) continue;
            foreach (var l in Lights) if (Dist2(p.X, p.Z, l.X, l.Z) <= DarkR * DarkR) l.Inside++;
        }
        int all = Math.Max(DarkLights, here), left = all - home;
        long end = _dkCast + DarkMs; bool timed = _dkCast != 0 && _now < end;   // cast missed or already over the limit: no countdown
        Row("pn:dark", L("rm.mech.pn.n.dark"), still > 0 ? CRed : CYellow, 402, timed ? _dkCast : 0, timed ? end : 0,
            still == 1 ? F2("rm.mech.pn.dark.still1", home, all) : still > 1 ? F3("rm.mech.pn.dark.stillN", still, home, all)
            : left == 1 ? F2("rm.mech.pn.dark.left1", home, all) : F3("rm.mech.pn.dark.leftN", home, all, left));
        DarkMap();
        if (!_meUp || inside) { _dkGoal = 0; return; }
        DarkGuide();
    }

    // The four spots before the lights are there.
    private void DarkSoon()
    {
        long at = _dkCast + DarkSpawnMs;
        float bx = 0f, bz = 0f, best = float.MaxValue;
        for (int i = 0; i < DarkLights; i++)
        {
            float x = (i & 1) == 0 ? -DarkSpot : DarkSpot, z = i < 2 ? -DarkSpot : DarkSpot, d = Dist2(_sx, _sz, x, z);
            Circle(x, z, DarkR, CYellow, 0.10f, 2f, dashed: true);
            if (d < best) { best = d; bx = x; bz = z; }
        }
        Row("pn:dark", L("rm.mech.pn.n.dark"), CYellow, 402, _dkCast, at, L("rm.mech.pn.dark.soon"));
        if (!_meUp) return;
        Calm(Card("pn:dark", PDark, L("rm.mech.pn.dark.card"), L("rm.mech.pn.dark.line"), _dkCast, at, _now >= at), CYellow);
        if (best > DarkR * DarkR) Guide(bx, bz);
    }

    private void DarkMap()
    {
        bool core = false;                                  // lights that are home lie on each other: drawn once
        foreach (var l in Lights)
        {
            if (!l.Present || !l.HasPos || (l.Home && core)) continue;
            core |= l.Home;
            Circle(l.X, l.Z, DarkR, l.Home ? CSoak : l.Still ? CRed : CYellow, l.Home || l.Still ? 0.22f : 0.32f, 2.5f);
            Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = l.X, Z = l.Z, R = DarkR + 1.8f, Label = Count(l.Inside), Color = CWhite, Scale = 2.2f });
            if (l.Home || (l.DirX == 0f && l.DirZ == 0f) || _now - l.Step > DarkArrowMs) continue;
            Shapes.Add(new MsShape { Kind = MsShapeKind.Dart, X = l.X + l.DirX * 5.6f, Z = l.Z + l.DirZ * 5.6f,
                                     X2 = l.X + l.DirX * 9.5f, Z2 = l.Z + l.DirZ * 9.5f, Color = CYellow });
        }
    }

    private void DarkGuide()
    {
        DarkLit? to = null; float best = float.MaxValue;
        foreach (var l in Lights)
        {
            if (!l.Present || !l.HasPos) continue;
            float d = MathF.Sqrt(Dist2(_sx, _sz, l.X, l.Z)) - (l.Still ? DarkPreferM : 0f) - (l.Uuid == _dkGoal ? DarkKeepM : 0f);
            if (d < best) { best = d; to = l; }
        }
        if (to == null) return;
        _dkGoal = to.Uuid;
        Guide(to.X, to.Z);
    }

    private static readonly string?[] Counts = new string?[41];
    private static string Count(int n) => Counts[Math.Min(n, 40)] ??= Math.Min(n, 40).ToString();
}
