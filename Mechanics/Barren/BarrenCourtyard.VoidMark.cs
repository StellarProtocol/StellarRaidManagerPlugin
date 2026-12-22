using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 1 VOID MARK (approved ANALYSIS_6615 "Mechanic 1" + barren-voidmark-APPROVED.html). Boss 470125 → 884659 on everyone;
// the swappers' marks carry 4 effect codes [slot1, slot2, slot3, lock]: 1-3 = black in slot 1-3, 4-6 = white in slot 1-3,
// lock 7/8/9 = slot 1/2/3 locked (target = that slot's colour). The tank gets 884659 WITHOUT codes → no card, not in the
// row (user). 6 orbs (dummy 470131, r 3): 884665 is removed when someone steps in, 884664 (swap) ~3.1 s later, the fx
// codes change ~0.4 s after, the orb despawns ~2.2 s later; single-use. Resolve 470132 → 884660 on all; mismatched →
// Disorder 884661 (+1 s). Timer = the game's DBM countdown 47013201 (BcInputs.DbmResolveEnd), fallback 25 s. ⚠️ The DBM end is
// the expected resolve CAST, not the hit: the cast 470132 came 1.5–2.4 s AFTER it (2 recordings), the orbs despawn at
// cast + 0.9 s, Disorder / Rend land at cast + 2.0 s. So the round outlives `_vmEnd` by a few seconds: the TOO LATE card
// latches for the rest of the round (never back to SWAP while the orbs still lie there) and shows NOW past `_vmEnd`, the
// row turns untimed "NOW" (a timed row at 0 is pruned), and every card goes off at the cast (no swap can finish then).
// THIS file = the round state: window open / close, mark parsing, real-swap detection, orb states, the plan (Plan.cs).
// Rows / cards / map: .VoidMark.Out.cs.
internal sealed partial class BarrenCourtyard
{
    private sealed class VmMark { public int Bits, Lock, Done; public bool Black; public long MatchedAt; }
    private sealed class OrbSt { public bool Seen665, Used, Present; public long ChargeStart, UsedAt; public float X, Z; }

    private bool _vmOn;
    private long _vmStart, _vmEnd, _vmClosedStart = long.MinValue;
    private long _vmLateFor;                                    // the _vmEnd the TOO LATE card latched for (0 = not late)
    private long _vmCastAt;                                     // resolve cast 470132 seen this round (0 = not yet)
    private readonly Dictionary<long, VmMark> _vmMarks = new();
    private readonly List<long> _vmIds = new();                 // swappers in uuid order = planner indices
    private readonly Dictionary<long, OrbSt> _orbs = new();
    private readonly List<(long A, long B)> _vmDonePairs = new();
    private List<VmRound> _vmPlan = new();
    private long _vmPlanSig = long.MinValue;
    private int _vmOrbsLeft;
    private readonly List<(long U, int Old, int New, long T)> _vmChanged = new();   // fx changes not yet paired
    private readonly List<long> _vmGone = new();

    private void ResetVoidMark()
    {
        _vmOn = false; _vmClosedStart = long.MinValue;
        ClearVmRound();
    }

    private void ClearVmRound()
    {
        _vmMarks.Clear(); _vmIds.Clear(); _orbs.Clear(); _vmDonePairs.Clear(); _vmChanged.Clear();
        _vmPlan = new List<VmRound>(); _vmPlanSig = long.MinValue; _vmOrbsLeft = 0;
        _vmLateFor = 0; _vmCastAt = 0;
    }

    private void VoidMarkRules()
    {
        long first = 0;
        foreach (var b in _f.Buffs)
            if (b.Id == BMark && TryEnt(b.Target, out var p) && p.IsPlayer) { long s = StartOf(b); if (first == 0 || s < first) first = s; }
        if (first == 0) { if (_vmOn) CloseVm("marks gone"); return; }
        if (!_vmOn)
        {
            if (first <= _vmClosedStart + 1000) return;           // the closed round's marks still linger
            _vmOn = true; _vmStart = first;
            ClearVmRound();
            Log?.Invoke("void mark: round opened");
        }
        _vmEnd = _in.DbmResolveEnd > 0 && _in.DbmResolveEnd - VmDbmMs >= _vmStart - 2000 ? _in.DbmResolveEnd : _vmStart + VmFallbackMs;
        foreach (var b in _f.Buffs)
            if ((b.Id == BSettle && StartOf(b) >= _vmStart - 500) || (b.Id == BDisorder && StartOf(b) >= _vmStart))
            { CloseVm(b.Id == BSettle ? "resolve" : "disorder"); return; }
        if (_now > _vmEnd + VmCloseGraceMs) { CloseVm("timer"); return; }
        foreach (var c in _f.Casts)                               // each cast arrives in one frame only (Seq-filtered source)
            if (c.Skill == VmCast && c.Tick >= _vmStart && _vmCastAt == 0)
            {
                _vmCastAt = c.Tick;
                Log?.Invoke($"void mark: resolve cast ({c.Tick - _vmEnd:+0;-0} ms vs DBM end)");
            }

        UpdateMarks();
        PairChanges();
        UpdateOrbs();
        Replan();
        VoidMarkOut();                                            // .VoidMark.Out.cs
    }

    private void CloseVm(string why)
    {
        Log?.Invoke($"void mark: round closed ({why}), swaps done {_vmDonePairs.Count}, unmatched {UnmatchedCount()}");
        _vmOn = false; _vmClosedStart = _vmStart;
        ClearVmRound();
    }

    private int UnmatchedCount()
    {
        int n = 0;
        foreach (var m in _vmMarks.Values) if (!MarkMatched(m)) n++;
        return n;
    }

    private static bool MarkMatched(VmMark m) => m.Black ? m.Bits == 7 : m.Bits == 0;

    // [slot1, slot2, slot3, lock] → bits (black = 1) + lock slot 0..2; false = not a colour mark.
    private static bool ParseMark(int[] fx, out int bits, out int lockSlot)
    {
        bits = 0; lockSlot = -1;
        if (fx.Length < 4) return false;
        for (int i = 0; i < 3; i++)
        {
            if (fx[i] == i + 1) bits |= 1 << i;                   // black in slot i+1
            else if (fx[i] != i + 4) return false;                // white in slot i+1, anything else = not a mark
        }
        lockSlot = fx[3] - 7;
        return lockSlot is >= 0 and <= 2;
    }

    private void UpdateMarks()
    {
        _vmGone.Clear();
        foreach (var u in _vmMarks.Keys) if (!HasBuff(u, BMark)) _vmGone.Add(u);
        foreach (var u in _vmGone) { _vmMarks.Remove(u); _vmIds.Remove(u); }
        foreach (var kv in _in.MarkFx)
        {
            if (!HasBuff(kv.Key, BMark) || !ParseMark(kv.Value, out int bits, out int lk)) continue;
            if (!_vmMarks.TryGetValue(kv.Key, out var m))
            {
                _vmMarks[kv.Key] = m = new VmMark { Bits = bits, Lock = lk, Black = ((bits >> lk) & 1) != 0 };
                int at = 0;
                while (at < _vmIds.Count && _vmIds[at] < kv.Key) at++;
                _vmIds.Insert(at, kv.Key);
            }
            else if (m.Bits != bits)
            {
                _vmChanged.Add((kv.Key, m.Bits, bits, _now));
                m.Bits = bits;
            }
            bool ok = MarkMatched(m);
            if (ok && m.MatchedAt == 0) m.MatchedAt = _now;
            else if (!ok) m.MatchedAt = 0;
        }
    }

    // Two players whose codes flipped the SAME slots within VmSwapPairMs = one real swap (their pair is "done"); a change
    // whose partner never shows (other player out of range) still counts as that player's swap.
    private void PairChanges()
    {
        for (int i = 0; i < _vmChanged.Count; i++)
        {
            var a = _vmChanged[i];
            int flipA = a.Old ^ a.New;
            for (int j = i + 1; j < _vmChanged.Count; j++)
            {
                var b = _vmChanged[j];
                if ((b.Old ^ b.New) != flipA || Math.Abs(a.T - b.T) > VmSwapPairMs) continue;
                SwapDone(a.U, b.U);
                _vmChanged.RemoveAt(j); _vmChanged.RemoveAt(i); i--;
                break;
            }
        }
        for (int i = _vmChanged.Count - 1; i >= 0; i--)
            if (_now - _vmChanged[i].T > VmSwapPairMs) { SwapDone(_vmChanged[i].U, 0); _vmChanged.RemoveAt(i); }
    }

    private void SwapDone(long a, long b)
    {
        if (_vmMarks.TryGetValue(a, out var ma)) ma.Done++;
        if (b != 0 && _vmMarks.TryGetValue(b, out var mb)) mb.Done++;
        if (b != 0) _vmDonePairs.Add((a, b));
        Log?.Invoke(b != 0 ? $"void mark: swap {NameOf(a)} + {NameOf(b)}" : $"void mark: {NameOf(a)} changed (partner not seen)");
    }

    // Orb states: idle (884665 on it) → charging (884665 gone, a player inside) → used (884664) → fade → gone.
    private void UpdateOrbs()
    {
        foreach (var o in _orbs.Values) o.Present = false;
        foreach (var e in _f.Ents)
        {
            if (e.Base != Orb || e.IsPlayer || !e.HasPos) continue;
            if (!_orbs.TryGetValue(e.Uuid, out var o)) _orbs[e.Uuid] = o = new OrbSt();
            o.Present = true; o.X = e.X; o.Z = e.Z;
            if (o.Used) continue;
            if (HasBuff(e.Uuid, BSwap)) { o.Used = true; o.UsedAt = _now; o.ChargeStart = 0; continue; }
            if (HasBuff(e.Uuid, BOrbIdle)) { o.Seen665 = true; o.ChargeStart = 0; }
            else if (o.Seen665 && o.ChargeStart == 0) o.ChargeStart = _now;
        }
        _vmOrbsLeft = 0;
        bool any = false;
        foreach (var o in _orbs.Values)
        {
            if (o.Present) any = true;
            if (o.Present && !o.Used) _vmOrbsLeft++;
        }
        if (!any) _vmOrbsLeft = Math.Max(0, VmOrbs - _vmDonePairs.Count);   // orbs not scanned (yet)
    }

    // Recompute the plan only when a mark or the orb count changed.
    private void Replan()
    {
        int n = _vmIds.Count;
        if (n == 0) { _vmPlan.Clear(); return; }
        int state = 0;
        var locks = _vmLocks.Length == n ? _vmLocks : _vmLocks = new int[n];
        long sig = n * 7919L + _vmOrbsLeft;
        for (int i = 0; i < n; i++)
        {
            var m = _vmMarks[_vmIds[i]];
            state |= m.Bits << (3 * i);
            locks[i] = m.Lock;
            sig = sig * 1_000_003L + _vmIds[i] * 31 + m.Bits * 4 + m.Lock;
        }
        if (sig == _vmPlanSig) return;
        _vmPlanSig = sig;
        _vmPlan = PlanSwaps(state, locks, _vmOrbsLeft);
        if (Log != null) Log($"void mark: plan {DescribePlan()} ({_vmOrbsLeft} orbs left)");
    }
    private int[] _vmLocks = Array.Empty<int>();

    private string DescribePlan()
    {
        if (_vmPlan.Count == 0) return "none";
        var sb = new System.Text.StringBuilder();
        for (int r = 0; r < _vmPlan.Count; r++)
        {
            if (r > 0) sb.Append(" | ");
            foreach (var (a, b) in _vmPlan[r].Pairs) sb.Append(NameOf(_vmIds[a])).Append('+').Append(NameOf(_vmIds[b])).Append(' ');
        }
        return sb.ToString();
    }

    // The viewer's planned swaps: partner uuids in plan order.
    private void MyPartners(long me, List<long> into)
    {
        into.Clear();
        int mi = _vmIds.IndexOf(me);
        if (mi < 0) return;
        foreach (var r in _vmPlan)
            foreach (var (a, b) in r.Pairs)
                if (a == mi) into.Add(_vmIds[b]); else if (b == mi) into.Add(_vmIds[a]);
    }
}
