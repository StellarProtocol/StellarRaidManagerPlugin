using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.RaidManager;

// 7 NEAR / FAR — the hit ORDER from the 884608 tethers ("接受参数和目标连线": receives a parameter + draws a line to its
// target). In game the lines form ONE chain from the centre: clone → 1st → 2nd → 3rd → 4th puddle (user). Validated 12-22
// 15:42: LogicEffect Linking on 884608 (host = from-node, target = next node), added ONE LINK PER ~2 s from clone +5.6 s
// (clone→1st +5.6, →2nd +7.6, →3rd +9.7, →4th +11.7; hit 1 at +21.5), each removed again at its hit.
// PROGRESSIVE (approved barren-nearfar-progressive.html) — the order is shown one link at a time; a wrong line is worse
// than none, so only CONSISTENT steps count:
//   A  forward targets   walked from the clone as far as every step is unambiguous: the clone (a non-puddle host) targets
//                        exactly one puddle = 1st; each puddle's 884608 targets exactly one not-yet-visited puddle = the
//                        next link (Linking target list, McBuffEffectPatch.Linking). 3 known over exactly 4 puddles → the
//                        one left is the 4th, certain (its line is dashed until the real link arrives, then solid).
//   B  backward targets  full-chain fallback only: each puddle's tether targets the PREVIOUS link: the one targeting the
//                        clone = 1st, then the one targeting it = 2nd …
//   C  firer chain       full-chain fallback only: each puddle's 884608 was fired by the previous link (clone → 1st …). The
//                        one recording shows all four fired by the clone → this stays ambiguous there, by design
//   D  index param       full-chain fallback only: each puddle's tether carries one effect / customize value, the 4 are
//                        distinct and consecutive from 0 or 1 → that is the order
// A shown number is LATCHED for the round: never changed, never cleared. The tethers are removed again at each hit, so a
// later, shorter walk is normal and ignored; a later walk that CONTRADICTS a shown number is logged (Developer Mode) and
// ignored as a whole (keep, don't extend) — re-numbering a crystal the raid is already moving to is worse than a missing
// suffix, and the dev log tells us if it ever happens.
// Runs only when the tether inputs change (a signature), never per tick otherwise; Developer Mode logs what it saw.
internal sealed partial class BarrenCourtyard
{
    private long _nfLinkSig = long.MinValue;
    private int  _nfKnown;                                         // order[0 .. _nfKnown-1] shown (latched)
    private bool _nfInfer;                                         // order[3] = the inferred "one left" (no real link yet)
    private readonly NfPud?[] _nfTmp = new NfPud?[NfHits], _nfTmp2 = new NfPud?[NfHits];

    private void ResetChainOrder() { _nfLinkSig = long.MinValue; _nfKnown = 0; _nfInfer = false; }

    private void TryChainOrderTick()
    {
        long sig = 17;
        foreach (var l in _in.Links)
        {
            sig = sig * 1_000_003L + l.Host * 31 + l.Fire * 7 + l.BuffUuid;
            if (l.Targets != null) foreach (long t in l.Targets) sig = sig * 131 + t;
            if (l.Fx != null) foreach (int v in l.Fx) sig = sig * 137 + v;
        }
        foreach (var p in _nfPuds) sig = sig * 31 + p.U;
        if (sig == _nfLinkSig) return;
        _nfLinkSig = sig;
        if (Log != null) Log($"near/far tethers: {LinkDump()}");
        if (_in.Links.Count == 0 || _nfPuds.Count == 0) return;
        Array.Clear(_nfTmp);
        int k = ForwardPrefix(_in.Links, _nfPuds, _nfTmp);
        bool real = k == NfHits;                                  // every link of the prefix is a real tether
        string how = "A forward targets";
        if (k < NfHits && _nfPuds.Count == NfHits && FullFallback(_in.Links, _nfPuds, _nfTmp2, out string fb))
        {
            Array.Copy(_nfTmp2, _nfTmp, NfHits); k = NfHits; real = true; how = fb;
        }
        else if (k == NfHits - 1 && _nfPuds.Count == NfHits && LastLeft(_nfTmp, k) is { } last)
            _nfTmp[k++] = last;                                   // 3 of 4 known → the one left is certain (inferred)
        int shown = _nfKnown;
        for (int i = 0; i < Math.Min(k, shown); i++)
            if (_nfTmp[i] != _nfOrder[i])
            {
                Log?.Invoke($"near/far ORDER conflict at link {i + 1}: shown {HostTag(_nfOrder[i]!.U)}, tethers now say "
                            + $"{HostTag(_nfTmp[i]!.U)} — kept what was shown");
                return;
            }
        if (k <= shown)                                           // nothing new (or a shorter walk after hits remove links)
        {
            if (_nfInfer && k == NfHits && real) { _nfInfer = false; Log?.Invoke($"near/far ORDER 4th link confirmed ({how})"); }
            return;
        }
        for (int i = shown; i < k; i++) _nfOrder[i] = _nfTmp[i];
        _nfKnown = k;
        _nfInfer = k == NfHits && !real;
        _nfOrderOk = k == NfHits;
        Log?.Invoke($"near/far ORDER {k}/{NfHits} ({how}{(_nfInfer ? ", 4th inferred" : "")}): {OrderText()}");
    }

    /// <summary>Full-chain fallbacks B / C / D (A is walked progressively above): fills all 4 of `order` when ONE
    /// consistent chain over exactly the 4 near/far puddles is found; false otherwise (`order` is scratch).</summary>
    private bool FullFallback(List<BcLink> links, List<NfPud> puds, NfPud?[] order, out string how)
    {
        how = "";
        Array.Clear(order);
        if (ChainBackward(links, puds, order)) { how = "B backward targets"; return true; }
        Array.Clear(order);
        if (ChainByFire(links, puds, order)) { how = "C firer chain"; return true; }
        if (ChainByIndex(links, puds, order)) { how = "D index param"; return true; }   // clears `order` itself
        return false;
    }

    // The single near/far puddle not among order[0 .. n-1]; null when not exactly one.
    private NfPud? LastLeft(NfPud?[] order, int n)
    {
        NfPud? left = null;
        foreach (var p in _nfPuds)
        {
            if (Visited(order, n, p)) continue;
            if (left != null) return null;
            left = p;
        }
        return left;
    }

    private NfPud? PudOf(List<NfPud> puds, long u)
    {
        foreach (var p in puds) if (IsSame(p.U, u)) return p;
        return null;
    }

    private static bool Visited(NfPud?[] order, int n, NfPud p)
    {
        for (int i = 0; i < n; i++) if (order[i] == p) return true;
        return false;
    }

    // The single not-yet-visited puddle among the targets of every tether hosted on `host` (non-puddle host when host = 0
    // → any non-puddle host); null when none or more than one.
    private NfPud? OnlyTarget(List<BcLink> links, List<NfPud> puds, long host, NfPud?[] order, int n)
    {
        NfPud? found = null;
        foreach (var l in links)
        {
            bool mine = host != 0 ? IsSame(l.Host, host) : PudOf(puds, l.Host) == null;
            if (!mine || l.Targets == null) continue;
            foreach (long t in l.Targets)
            {
                var p = PudOf(puds, t);
                if (p == null || Visited(order, n, p) || p == found) continue;
                if (found != null) return null;                   // two candidates → ambiguous
                found = p;
            }
        }
        return found;
    }

    // Path A: how many links are known, walking forward from the clone while every step is unambiguous.
    private int ForwardPrefix(List<BcLink> links, List<NfPud> puds, NfPud?[] order)
    {
        for (int i = 0; i < NfHits; i++)
        {
            var p = OnlyTarget(links, puds, i == 0 ? 0 : order[i - 1]!.U, order, i);
            if (p == null) return i;
            order[i] = p;
        }
        return NfHits;
    }

    // The single unvisited puddle whose tether targets `prev` (prev 0 = any non-puddle entity, i.e. the clone / boss).
    private bool ChainBackward(List<BcLink> links, List<NfPud> puds, NfPud?[] order)
    {
        for (int i = 0; i < NfHits; i++)
        {
            NfPud? found = null;
            foreach (var l in links)
            {
                var host = PudOf(puds, l.Host);
                if (host == null || Visited(order, i, host) || host == found || l.Targets == null) continue;
                bool hits = false;
                foreach (long t in l.Targets)
                    hits |= i == 0 ? (t != 0 && PudOf(puds, t) == null) : IsSame(t, order[i - 1]!.U);
                if (!hits) continue;
                if (found != null) return false;
                found = host;
            }
            if (found == null) return false;
            order[i] = found;
        }
        return true;
    }

    private bool ChainByFire(List<BcLink> links, List<NfPud> puds, NfPud?[] order)
    {
        for (int i = 0; i < NfHits; i++)
        {
            NfPud? found = null;
            foreach (var l in links)
            {
                var host = PudOf(puds, l.Host);
                if (host == null || Visited(order, i, host) || host == found || l.Fire == 0) continue;
                bool ok = i == 0 ? PudOf(puds, l.Fire) == null : IsSame(l.Fire, order[i - 1]!.U);
                if (!ok) continue;
                if (found != null) return false;
                found = host;
            }
            if (found == null) return false;
            order[i] = found;
        }
        return true;
    }

    private bool ChainByIndex(List<BcLink> links, List<NfPud> puds, NfPud?[] order)
    {
        Array.Clear(order);
        int min = int.MaxValue, max = int.MinValue, seen = 0;
        foreach (var p in puds)
        {
            int v = int.MinValue;
            foreach (var l in links)
            {
                if (!IsSame(l.Host, p.U) || l.Fx == null || l.Fx.Length != 1) continue;
                if (v != int.MinValue && v != l.Fx[0]) return false;   // two different values on one puddle
                v = l.Fx[0];
            }
            if (v == int.MinValue) return false;
            min = Math.Min(min, v); max = Math.Max(max, v); seen++;
        }
        if (seen != NfHits || (min != 0 && min != 1) || max - min != NfHits - 1) return false;
        foreach (var p in puds)
            foreach (var l in links)
                if (IsSame(l.Host, p.U) && l.Fx is { Length: 1 })
                {
                    int k = l.Fx[0] - min;
                    if (order[k] != null && order[k] != p) return false;   // duplicate value
                    order[k] = p;
                    break;
                }
        foreach (var p in order) if (p == null) return false;
        return true;
    }

    // ── Developer Mode log text (only built when Log is set, and only when the tethers change) ──────────────────────────
    private string LinkDump()
    {
        var sb = new StringBuilder();
        sb.Append(_in.Links.Count).Append(" link(s), ").Append(_nfPuds.Count).Append(" puddle(s)");
        foreach (var l in _in.Links)
        {
            sb.Append(" | host ").Append(HostTag(l.Host)).Append(" fire ").Append(HostTag(l.Fire)).Append(" bu ").Append(l.BuffUuid);
            sb.Append(" tgt [");
            if (l.Targets != null) for (int i = 0; i < l.Targets.Length; i++) sb.Append(i > 0 ? "," : "").Append(HostTag(l.Targets[i]));
            sb.Append("] fx [");
            if (l.Fx != null) for (int i = 0; i < l.Fx.Length; i++) sb.Append(i > 0 ? "," : "").Append(l.Fx[i]);
            sb.Append(']');
        }
        return sb.ToString();
    }

    // "W@-121" / "B@148" for a near/far puddle, "clone" / "boss" / the entity id otherwise.
    private string HostTag(long u)
    {
        if (u == 0) return "0";
        if (PudOf(_nfPuds, u) is { } p) return (p.Black ? "B@" : "W@") + p.Bear.ToString("0");
        if (IsSame(u, _nfClone)) return "clone";
        return TryEnt(u, out var e) && (e.Base == Boss || e.Base == BossA) ? "boss" : (u >> 16).ToString();
    }

    private string OrderText()
    {
        var sb = new StringBuilder();
        foreach (var p in _nfOrder) if (p != null) sb.Append(sb.Length > 0 ? " → " : "").Append(HostTag(p.U));
        return sb.ToString();
    }
}
