using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Void Mark SWAP PLANNER (approved ANALYSIS_6615 "Mechanic 1"). Facts: a mark = 3 slots black/white + one LOCKED slot (the
// colour the player must end with = the locked slot's colour); two players in one orb each take the PARTNER'S colour on
// every slot but their OWN locked slot (ApplySwap); each orb works once. Plan = the fewest ROUNDS (a round = disjoint
// pairs swapping at the same time, one orb each), then the fewest swaps; if the orbs left can't fix everyone, the plan
// that matches the MOST players (a swap can also UN-match a player, the search covers that). Deterministic: the
// players are indexed in uuid order and moves are enumerated in a fixed order, so every client computes the same plan.
// Recomputed only when a mark or the orb count changes (after every real swap) — never per tick.
// State = 3 bits per player (bit 3·i + s set = slot s of player i is BLACK). ≤ 6 players → ≤ 2^18 states, in practice
// 4 swappers → ≤ 4096 states × ≤ 9 moves per round, depth ≤ VmMaxRounds.
internal sealed partial class BarrenCourtyard
{
    /// <summary>One planned round: pairs of player indices.</summary>
    private sealed class VmRound { public readonly List<(int A, int B)> Pairs = new(); }

    private static bool PlayerMatched(int state, int i, int lockSlot)
    {
        int b = (state >> (3 * i)) & 7;
        bool black = ((b >> lockSlot) & 1) != 0;
        return black ? b == 7 : b == 0;
    }

    private static int MatchedCount(int state, int[] locks)
    {
        int n = 0;
        for (int i = 0; i < locks.Length; i++) if (PlayerMatched(state, i, locks[i])) n++;
        return n;
    }

    // A swap: each player takes the partner's colour on every slot EXCEPT their own locked slot, both from the PRE-swap
    // states: i'[s] = s == lock_i ? i[s] : j[s], j'[s] = s == lock_j ? j[s] : i[s]. Same locks → the two unlocked slots
    // are exchanged; different locks → a locked colour gets COPIED (colours are NOT conserved). Fits all 12 swaps of the
    // human-party recording + run 12-22 (Miyuki B W W [lock 3] + Remember W W B [lock 1] → both W W W in ONE swap).
    // ⚠️ The old rule "trade only the slots unlocked for BOTH" predicted no change there (only slot 2 free, both white).
    private static int ApplySwap(int state, int i, int j, int[] locks)
    {
        int bi = (state >> (3 * i)) & 7, bj = (state >> (3 * j)) & 7;
        int ni = SwapResult(bi, bj, locks[i]), nj = SwapResult(bj, bi, locks[j]);
        return (state & ~((7 << (3 * i)) | (7 << (3 * j)))) | (ni << (3 * i)) | (nj << (3 * j));
    }

    /// <summary>One player's 3 slot bits after a swap with `partner`: own locked slot kept, every other slot = partner's.</summary>
    private static int SwapResult(int own, int partner, int lockSlot)
    {
        int keep = 1 << lockSlot;
        return (own & keep) | (partner & ~keep & 7);
    }

    // Every non-empty set of disjoint pairs among n players (fixed order: fewer pairs first, then lexicographic).
    private static List<(int A, int B)[]> Matchings(int n)
    {
        var all = new List<(int, int)[]>();
        var cur = new List<(int, int)>();
        void Rec(int from, bool[] used)
        {
            for (int a = from; a < n; a++)
            {
                if (used[a]) continue;
                for (int b = a + 1; b < n; b++)
                {
                    if (used[b]) continue;
                    used[a] = used[b] = true; cur.Add((a, b));
                    all.Add(cur.ToArray());
                    Rec(a + 1, used);
                    cur.RemoveAt(cur.Count - 1); used[a] = used[b] = false;
                }
            }
        }
        Rec(0, new bool[n]);
        return all;
    }

    private static readonly Dictionary<int, List<(int A, int B)[]>> _matchings = new();

    /// <summary>Plan from `state` (bits) with per-player locks, at most `orbs` swaps. Empty = nothing to do / possible.</summary>
    private static List<VmRound> PlanSwaps(int state, int[] locks, int orbs)
    {
        int n = locks.Length;
        var plan = new List<VmRound>();
        if (n < 2 || orbs <= 0 || MatchedCount(state, locks) == n) return plan;
        if (!_matchings.TryGetValue(n, out var moves)) _matchings[n] = moves = StableMatchings(n);

        // Layered BFS by rounds; per state the fewest swaps at its (first) round depth.
        var info = new Dictionary<int, (int Rounds, int Swaps, int Parent, int Move, int Order)>();
        info[state] = (0, 0, -1, -1, 0);
        var frontier = new List<int> { state };
        int order = 1;
        bool solved = false;
        for (int round = 1; round <= VmMaxRounds && frontier.Count > 0 && !solved; round++)
        {
            var next = new List<int>();
            foreach (int s in frontier)
            {
                var si = info[s];
                for (int m = 0; m < moves.Count; m++)
                {
                    var mv = moves[m];
                    int swaps = si.Swaps + mv.Length;
                    if (swaps > orbs) continue;
                    int ns = s;
                    bool noop = false;
                    foreach (var (a, b) in mv)
                    {
                        int t = ApplySwap(ns, a, b, locks);
                        if (t == ns) { noop = true; break; }      // a pair that changes nothing wastes an orb
                        ns = t;
                    }
                    if (noop) continue;
                    if (info.TryGetValue(ns, out var old))
                    {
                        if (old.Rounds == round && swaps < old.Swaps) info[ns] = (round, swaps, s, m, old.Order);
                        continue;
                    }
                    info[ns] = (round, swaps, s, m, order++);
                    next.Add(ns);
                    if (MatchedCount(ns, locks) == n) solved = true;   // finish this layer (fewer swaps may still come)
                }
            }
            frontier = next;
        }

        // Best: most matched, then fewest rounds, then fewest swaps, then discovery order.
        int best = state; var bi = info[state]; int bm = MatchedCount(state, locks);
        foreach (var kv in info)
        {
            int mc = MatchedCount(kv.Key, locks);
            var v = kv.Value;
            if (mc > bm || (mc == bm && (v.Rounds < bi.Rounds || (v.Rounds == bi.Rounds
                && (v.Swaps < bi.Swaps || (v.Swaps == bi.Swaps && v.Order < bi.Order))))))
            { best = kv.Key; bi = v; bm = mc; }
        }
        for (int s = best; info[s].Parent >= 0; s = info[s].Parent)
        {
            var r = new VmRound();
            r.Pairs.AddRange(moves[info[s].Move]);
            plan.Insert(0, r);
        }
        return plan;
    }

    // Matchings sorted by pair count with a deterministic lexicographic tie-break (List.Sort is unstable).
    private static List<(int A, int B)[]> StableMatchings(int n)
    {
        var all = Matchings(n);
        all.Sort((x, y) =>
        {
            if (x.Length != y.Length) return x.Length.CompareTo(y.Length);
            for (int i = 0; i < x.Length; i++)
            {
                int c = x[i].A != y[i].A ? x[i].A.CompareTo(y[i].A) : x[i].B.CompareTo(y[i].B);
                if (c != 0) return c;
            }
            return 0;
        });
        return all;
    }
}
