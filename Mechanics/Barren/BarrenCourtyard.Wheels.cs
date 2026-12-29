using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.RaidManager;

// 6 WHEELS (approved barren-wheels-APPROVED.html): boss casts 470114 (884674 on everyone) → wheel buffs on some players:
// Fate 884614 (blue r 4.25, needs a teammate inside), Misery 884615 (red r 2.1, must be alone — anyone inside → Devour for
// both), Despair 884616 (all 5 inside, holder death = wipe; never seen → size EST). Resolve 7 s after the buffs (1 sample;
// the game warn is only 1.9 s). Several holders at once. Pass / fail is judged on LIVE positions every tick.
//   map    circles follow the holders: "FATE 4.1" / "ALONE 4.1" / "ALL 5 · 3/5" above, the holder's Latin name below
//   cards  priority = what causes Devour for you: in someone's red circle LEAVE <NAME>'S RED CIRCLE · Devour for both;
//          holders FATE ON YOU · Get a teammate inside (gone when satisfied) / MISERY ON YOU · Keep everyone out /
//          DESPAIR ON YOU · Everyone inside · don't die; outside a Despair circle GO TO <NAME> · All 5 inside
//   row    "Wheels · n s" + "Fate: <name> OK · Misery: <name> FAIL" (OK / FAIL: the UI font has no ✓ / ✗), red if any FAIL
// Devour 884617 (−50 % damage dealt, 10 s): card DEVOUR (4 s) + yellow row "Devour · names".
internal sealed partial class BarrenCourtyard
{
    private struct Wheel { public long U; public int Kind; public long End; public bool Ok; public int In, Total; }   // Kind 0 Fate / 1 Misery / 2 Despair

    private readonly List<Wheel> _wheels = new();
    private readonly List<long> _devour = new();
    private long _devMeStart, _devCardUntil, _whLogged;

    private void ResetWheels() { _wheels.Clear(); _devMeStart = _devCardUntil = _whLogged = 0; }

    private void WheelRules()
    {
        _wheels.Clear();
        long soon = 0, start = 0;
        int alive = 0;
        foreach (var e in _f.Ents) if (e.IsPlayer && !e.Dead) alive++;
        foreach (var b in _f.Buffs)
        {
            int kind = b.Id == BFate ? 0 : b.Id == BMisery ? 1 : b.Id == BDespair ? 2 : -1;
            if (kind < 0 || !TryEnt(b.Target, out var h) || !h.IsPlayer) continue;
            long s = StartOf(b), end = s + WheelResolveMs;
            if (end <= _now) continue;
            float r = WheelR(kind);
            int inside = 0;                                       // other living players inside (holder excluded)
            if (h.HasPos)
                foreach (var e in _f.Ents)
                    if (e.IsPlayer && !e.Dead && e.Uuid != h.Uuid && e.HasPos && InCircle(e.X, e.Z, h.X, h.Z, r)) inside++;
            int total = Math.Max(1, Math.Min(PartySize, alive));
            bool ok = kind == 0 ? inside >= 1 : kind == 1 ? inside == 0 : inside + 1 >= total;
            _wheels.Add(new Wheel { U = b.Target, Kind = kind, End = end, Ok = ok, In = inside + 1, Total = total });
            if (soon == 0 || end < soon) { soon = end; start = s; }
        }
        if (_wheels.Count == 0) return;
        if (_whLogged != start) { _whLogged = start; Log?.Invoke($"wheels: {_wheels.Count} holder(s), resolve in {(soon - _now) / 1000f:0.0}s"); }
        bool fail = false;
        foreach (var w in _wheels) fail |= !w.Ok;
        Row("bc:wheel", L("rm.mech.bc.wheel.row"), fail ? CRed : CYellow, 214, start, soon, WheelDetail());
        WheelMap();
        WheelCards();
    }

    private static float WheelR(int kind) => kind == 0 ? FateR : kind == 1 ? MiseryR : DespairR;
    private static int WheelColor(int kind) => kind == 0 ? CBlue : kind == 1 ? CRed : CPurple;

    private void WheelMap()
    {
        foreach (var w in _wheels)
        {
            if (!TryEnt(w.U, out var h) || !h.HasPos) continue;
            float r = WheelR(w.Kind);
            int c = WheelColor(w.Kind);
            Circle(h.X, h.Z, r, c, 0.15f);
            string top = w.Kind == 2 ? DespairLabel(w.In, w.Total) : MapDec(w.Kind == 0 ? "FATE" : "ALONE", w.End);
            Label(h.X, h.Z, top, c, r, 6f);
            if (!IsSelf(w.U)) Label(h.X, h.Z, MapName(w.U), CWhite, -r, -10f);
        }
    }

    private readonly Dictionary<(int, int), string> _despairLbl = new();
    private string DespairLabel(int n, int total)
    {
        if (_despairLbl.TryGetValue((n, total), out var s)) return s;
        return _despairLbl[(n, total)] = "ALL " + total + " · " + n + "/" + total;
    }

    private void WheelCards()
    {
        string cap = L("rm.mech.bc.n.wheels");
        foreach (var w in _wheels)
        {
            if (!TryEnt(w.U, out var h)) continue;
            long st = w.End - WheelResolveMs;
            if (IsSelf(w.U))
            {
                if (w.Kind == 1)
                    Card("bc:wh:misery", 2, cap, L("rm.mech.bc.wheel.misery"), L("rm.mech.bc.wheel.miseryLine"), CRed, true, st, w.End);
                else if (w.Kind == 2)
                    Card("bc:wh:despair", 2, cap, L("rm.mech.bc.wheel.despair"), L("rm.mech.bc.wheel.despairLine"), CPurple, true, st, w.End);
                else if (!w.Ok)
                    Card("bc:wh:fate", 3, cap, L("rm.mech.bc.wheel.fate"), L("rm.mech.bc.wheel.fateLine"), CBlue, false, st, w.End, calm: true);
                continue;
            }
            if (!_selfOk || !h.HasPos) continue;
            bool inMe = InCircle(_sx, _sz, h.X, h.Z, WheelR(w.Kind));
            if (w.Kind == 1 && inMe)
                Card("bc:wh:leave", 1, cap, FS("rm.mech.bc.wheel.leave", UpperName(w.U)), L("rm.mech.bc.wheel.leaveLine"), CRed, true, st, w.End);
            else if (w.Kind == 2 && !inMe)
                Card("bc:wh:goto", 3, cap, FS("rm.mech.bc.wheel.goTo", UpperName(w.U)), L("rm.mech.bc.wheel.goToLine"), CPurple, true, st, w.End);
        }
    }

    // "Fate: Nametake OK · Misery: Shino FAIL · Despair: Shino 3/5 FAIL" — cached on holders + verdicts + counts.
    private string WheelDetail()
    {
        long sig = 53 + _self;
        foreach (var w in _wheels) sig = sig * 1_000_003L + w.U * 7 + w.Kind * 3 + (w.Ok ? 1 : 0) + w.In * 101 + w.Total * 10007;
        if (Cached("wheel:detail", sig, out var t)) return t;
        var sb = new StringBuilder();
        foreach (var w in _wheels)
        {
            if (sb.Length > 0) sb.Append(" · ");
            string verdict = L(w.Ok ? "rm.mech.bc.wheel.ok" : "rm.mech.bc.wheel.fail");
            string kind = L(w.Kind == 0 ? "rm.mech.bc.wheel.kFate" : w.Kind == 1 ? "rm.mech.bc.wheel.kMisery" : "rm.mech.bc.wheel.kDespair");
            sb.Append(w.Kind == 2 ? McText.F("rm.mech.bc.wheel.itemCount", kind, NameOf(w.U), w.In, w.Total, verdict)
                                  : McText.F("rm.mech.bc.wheel.item", kind, NameOf(w.U), verdict));
        }
        return Store("wheel:detail", sig, sb.ToString());
    }

    // ── Devour ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void DevourRules()
    {
        _devour.Clear();
        long start = 0, end = 0;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BDevour || !TryEnt(b.Target, out var p) || !p.IsPlayer) continue;
            long s = StartOf(b), e = b.Dur > 0 ? s + b.Dur : 0;
            if (e != 0 && e <= _now) continue;
            _devour.Add(b.Target);
            if (e > end) { end = e; start = s; }
            if (!IsSelf(b.Target)) continue;
            if (s != _devMeStart) { _devMeStart = s; _devCardUntil = _now + DevourCardMs; Log?.Invoke("devour on you"); }
            if (_now < _devCardUntil)
                Card("bc:devour:me", 8, L("rm.mech.bc.n.wheels"), L("rm.mech.bc.devour.card"), F1("rm.mech.bc.devour.line", DevourPct),
                     CRed, false, s, e);
        }
        if (_devour.Count == 0) return;
        long sig = 61 + _self;
        foreach (var u in _devour) sig = sig * 1_000_003L + u;
        string label = Cached("dev:label", sig, out var t) ? t : Store("dev:label", sig, McText.F("rm.mech.bc.devour.row", Names(_devour)));
        Row("bc:devour", label, CYellow, 215, start, end, F1("rm.mech.bc.devour.line", DevourPct));
    }
}
