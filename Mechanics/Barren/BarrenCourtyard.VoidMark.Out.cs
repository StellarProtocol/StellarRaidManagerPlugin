using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.RaidManager;

// 1 VOID MARK outputs (approved barren-voidmark-APPROVED.html):
//   map   orbs at true size (r 3) orange; an orb with a player in it charges → yellow + seconds ABOVE it (from the 884665
//         removal, ≈ 3.1 s); a used orb fades out as faint green dashes for 2 s, then is gone. Your partner: yellow dashed
//         line + yellow rings on both dots + their name above; the other pair(s) of the current round: magenta rings; a
//         player who just matched: green ring (3 s).
//   cards SWAP WITH <name> / SWAP n OF m · WITH <name> (yellow, "Your mark: White [Black] White · …"), MATCHED · ALL
//         <colour> (green, 3 s), TOO LATE TO SWAP (red, from < 3.5 s before the swap deadline while unmatched to the end
//         of the round; past the deadline just the NOW timer, empty rule line). No card once the resolve cast 470132 is out.
//   row   "Void Mark · d/p swapped" (one round) or "Void Mark · swap r of R" (several), timer to the swap deadline (the
//         orbs vanish, DBM end + 1.8 s), then untimed "NOW" until the round closes; detail = the pairs ("Now: … , Next: …"
//         when several rounds) + "n orbs left".
internal sealed partial class BarrenCourtyard
{
    private readonly List<long> _myPartners = new();
    private readonly Dictionary<long, string> _upper = new();

    private string UpperName(long uuid)
    {
        if (_upper.TryGetValue(uuid, out var s)) return s;
        if (_upper.Count > 64) _upper.Clear();
        return _upper[uuid] = NameOf(uuid).ToUpperInvariant();
    }

    private void VoidMarkOut()
    {
        VoidMarkMap();
        if (_vmIds.Count == 0) return;
        VoidMarkRow();
        if (_self != 0 && _vmMarks.TryGetValue(SelfKey(), out var me)) VoidMarkCard(me);
    }

    // The viewer's uuid as the marks are keyed (the frame's player uuid).
    private long SelfKey()
    {
        foreach (var u in _vmIds) if (IsSelf(u)) return u;
        return _self;
    }

    // ── Row ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    private void VoidMarkRow()
    {
        int doneMax = 0, planPairs = 0;
        foreach (var m in _vmMarks.Values) doneMax = Math.Max(doneMax, m.Done);
        foreach (var r in _vmPlan) planPairs += r.Pairs.Count;
        int rounds = doneMax + _vmPlan.Count;
        bool multi = rounds > 1;
        string label = multi ? F2("rm.mech.bc.vm.swapOf", Math.Min(doneMax + 1, rounds), rounds)
                             : F2("rm.mech.bc.vm.swapped", _vmDonePairs.Count, _vmDonePairs.Count + planPairs);
        // Past the deadline the round still runs until 884660 / Disorder (≈ 1–2 s later): a timed row at 0 would be PRUNED
        // by the tracker (Expiry.cs) and vanish, so it turns untimed with NOW in the timer column + the red ≤ 3 s ring.
        // Switched 50 ms early: the tracker's prune reads its own clock a few ms after this tick's `_now`.
        bool past = _vmEnd - _now <= 50;
        var row = Row("bc:vm", label, CYellow, 200, _vmStart, past ? 0 : _vmEnd, VoidMarkDetail(multi));
        if (past) { row.Right = L("rm.mech.now"); row.Outline = CRed; row.Bar = 0f; }
    }

    private string VoidMarkDetail(bool multi)
    {
        long sig = (multi ? 1 : 2) * 7919L + _vmOrbsLeft * 131L + _self;
        foreach (var r in _vmPlan) foreach (var (a, b) in r.Pairs) sig = sig * 1_000_003L + _vmIds[a] * 17 + _vmIds[b];
        sig = sig * 31 + 977;
        foreach (var (a, b) in _vmDonePairs) sig = sig * 1_000_003L + a * 13 + b;
        if (Cached("vm:detail", sig, out var text)) return text;
        string orbs = F1("rm.mech.bc.vm.orbsLeft", _vmOrbsLeft);
        var sb = new StringBuilder();
        if (!multi)
        {
            foreach (var (a, b) in _vmDonePairs) Sep(sb).Append(PairText(a, b, true));
            if (_vmPlan.Count > 0) foreach (var (a, b) in _vmPlan[0].Pairs) Sep(sb).Append(PairText(_vmIds[a], _vmIds[b], false));
            Sep(sb).Append(orbs);
        }
        else
        {
            // Two parts joined by ", " — the list's name lines split there, so "Next" goes to the second line when long.
            if (_vmPlan.Count > 0) sb.Append(FS("rm.mech.bc.vm.now", RoundText(_vmPlan[0])));
            if (_vmPlan.Count > 1) sb.Append(", ").Append(FS("rm.mech.bc.vm.next", RoundText(_vmPlan[1])));
            Sep(sb).Append(orbs);
        }
        return Store("vm:detail", sig, sb.ToString());
    }

    private static StringBuilder Sep(StringBuilder sb) => sb.Length > 0 ? sb.Append(" · ") : sb;

    private string RoundText(VmRound r)
    {
        var sb = new StringBuilder();
        foreach (var (a, b) in r.Pairs) Sep(sb).Append(PairText(_vmIds[a], _vmIds[b], false));
        return sb.ToString();
    }

    // "You + Shino" (the viewer first), "+ done" for a finished pair.
    private string PairText(long a, long b, bool done)
    {
        if (IsSelf(b)) (a, b) = (b, a);
        return McText.F(done ? "rm.mech.bc.vm.pairDone" : "rm.mech.bc.vm.pair", NameOf(a), NameOf(b));
    }

    // ── Card ────────────────────────────────────────────────────────────────────────────────────────────────────────
    private void VoidMarkCard(VmMark me)
    {
        if (_vmCastAt > 0) return;                                // resolve cast out (even before the deadline): too late
        string cap = L("rm.mech.bc.n.voidMark");
        bool ok = MarkMatched(me);
        // TOO LATE from deadline − 3.5 s (= DBM end − 1.7 s) and latched for the rest of the round: the round outlives the
        // deadline (884660 / Disorder come ≈ 1–2 s later), and falling back to SWAP then told the player to swap when no
        // swap can finish. Latched per `_vmEnd` value, so a later DBM push (deadline moved out, e.g. the 25 s fallback
        // replaced) un-latches it. Past the deadline: just the NOW timer (user: "just NOW is enough") — empty rule line,
        // never "Resolve in 0.0s".
        if (!ok && (_vmLateFor == _vmEnd || _vmEnd - _now < VmTooLateMs))
        {
            _vmLateFor = _vmEnd;
            bool past = _now >= _vmEnd;
            Card("bc:vm:late", 7, cap, L("rm.mech.bc.vm.late"), past ? string.Empty : FS("rm.mech.bc.vm.lateLine", SecText(_vmEnd)),
                 CRed, true, _vmEnd - VmTooLateMs, _vmEnd, now: past);
            return;
        }
        if (ok)
        {
            if (_now - me.MatchedAt < VmMatchedCardMs)
                Card("bc:vm:ok", 11, cap, L(me.Black ? "rm.mech.bc.vm.matchedBlack" : "rm.mech.bc.vm.matchedWhite"),
                     L("rm.mech.bc.vm.matchedLine"), CGreen, false, calm: true);
            return;
        }
        MyPartners(SelfKey(), _myPartners);
        if (_myPartners.Count == 0) return;                       // no fix for you with the orbs left: the row says it
        int total = me.Done + _myPartners.Count, n = me.Done + 1;
        long p = _myPartners[0];
        string headline = total <= 1 ? FS("rm.mech.bc.vm.swapWith", UpperName(p))
            : Cached("vm:head", n * 7919L + total * 131L + p, out var h) ? h
            : Store("vm:head", n * 7919L + total * 131L + p, McText.F("rm.mech.bc.vm.swapNofM", n, total, UpperName(p)));
        string suffix = total <= 1 ? L("rm.mech.bc.vm.sameOrb")
            : _myPartners.Count > 1 ? FS("rm.mech.bc.vm.thenSwap", NameOf(_myPartners[1])) : L("rm.mech.bc.vm.oneMore");
        Card("bc:vm:swap", 12, cap, headline, FS2("rm.mech.bc.vm.mark", Pattern(me), suffix), CYellow, false, calm: true);
    }

    // "White [Black] White" — the locked slot bracketed, colour words localized.
    private string Pattern(VmMark m)
    {
        long sig = m.Bits * 4 + m.Lock;
        if (Cached("vm:pat", sig, out var s)) return s;
        var sb = new StringBuilder();
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) sb.Append(' ');
            string w = L(((m.Bits >> i) & 1) != 0 ? "rm.mech.bc.black" : "rm.mech.bc.white");
            if (i == m.Lock) sb.Append('[').Append(w).Append(']'); else sb.Append(w);
        }
        return Store("vm:pat", sig, sb.ToString());
    }

    // ── Map ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    private void VoidMarkMap()
    {
        foreach (var o in _orbs.Values)
        {
            if (o.Used)
            {
                if (_now - o.UsedAt < OrbFadeMs) Circle(o.X, o.Z, OrbR, CGreen, 0f, dashed: true, faint: true);
                continue;
            }
            if (!o.Present) continue;
            bool charging = o.ChargeStart > 0 || (!o.Seen665 && AnyPlayerIn(o.X, o.Z, OrbR));
            if (!charging) { Circle(o.X, o.Z, OrbR, COrange, 0.18f); continue; }
            Circle(o.X, o.Z, OrbR, CYellow, 0.25f);
            if (o.ChargeStart > 0) Label(o.X, o.Z, MapDec("", o.ChargeStart + OrbChargeMs), CYellow, OrbR, 10f, 2.6f);
        }
        if (_vmIds.Count == 0) return;
        long me = SelfKey();
        int mi = _vmIds.IndexOf(me);
        if (mi >= 0 && !MarkMatched(_vmMarks[me]))
        {
            MyPartners(me, _myPartners);
            if (_myPartners.Count > 0 && TryEnt(_myPartners[0], out var pe) && pe.HasPos && TryEnt(me, out var se) && se.HasPos)
            {
                Line(se.X, se.Z, pe.X, pe.Z, CYellow, 3f, dashed: true);
                PxRing(se.X, se.Z, CYellow); PxRing(pe.X, pe.Z, CYellow);
                Label(pe.X, pe.Z, MapName(pe.Uuid), CYellow, 0f, 12f);
            }
        }
        if (_vmPlan.Count > 0)
            foreach (var (a, b) in _vmPlan[0].Pairs)
            {
                if (a == mi || b == mi) continue;
                if (TryEnt(_vmIds[a], out var ea) && ea.HasPos) PxRing(ea.X, ea.Z, CMagenta);
                if (TryEnt(_vmIds[b], out var eb) && eb.HasPos) PxRing(eb.X, eb.Z, CMagenta);
            }
        foreach (var kv in _vmMarks)
            if (kv.Value.MatchedAt > 0 && _now - kv.Value.MatchedAt < VmMatchedCardMs && kv.Value.Done > 0
                && TryEnt(kv.Key, out var e) && e.HasPos) PxRing(e.X, e.Z, CGreen);
    }

    private bool AnyPlayerIn(float x, float z, float r)
    {
        foreach (var e in _f.Ents) if (e.IsPlayer && e.HasPos && !e.Dead && InCircle(e.X, e.Z, x, z, r)) return true;
        return false;
    }

    // Screen-anchored label: drawn `liftM` world metres + `liftPx` px ABOVE the point on screen whatever the map rotation
    // (negative = below) — MsShape Text with W = px lift, R = metre lift (MechanicCalloutTracker.Barren.cs → Text Style 5).
    private void Label(float x, float z, string? label, int color, float liftM, float liftPx, float scale = 2.2f)
    {
        if (string.IsNullOrEmpty(label)) return;
        Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = x, Z = z, Label = label, Color = color, Scale = scale,
                                 R = liftM, W = liftPx == 0f ? 0.01f : liftPx });
    }
}
