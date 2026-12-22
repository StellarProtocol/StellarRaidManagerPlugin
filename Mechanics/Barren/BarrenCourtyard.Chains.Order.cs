using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.RaidManager;

// 7 NEAR / FAR — the hit ORDER from the 884608 tethers ("接受参数和目标连线": receives a parameter + draws a line to its
// target). In game the lines form ONE chain from the centre: clone → 1st → 2nd → 3rd → 4th puddle (user). WHICH field holds
// the next link is NOT known yet (the old recorder kept only id / fire / create; phase A's buff_raw recorder dump,
// McBuffEffectPatch.Raw.cs, is how we will find it). So TryReadChainOrder tries every plausible source and accepts only a
// CONSISTENT 4-link chain over exactly the 4 near/far puddles — anything ambiguous returns false (a wrong line is worse than
// none; the approved fallback then runs):
//   A  forward targets   the clone (a non-puddle host) targets exactly one puddle = 1st; each puddle's 884608 targets
//                        exactly one not-yet-visited puddle = the next link (Linking target list, McBuffEffectPatch.Linking)
//   B  backward targets  each puddle's tether targets the PREVIOUS link: the one targeting the clone = 1st, then the one
//                        targeting it = 2nd …
//   C  firer chain       each puddle's 884608 was fired by the previous link (clone → 1st …). The one recording shows all
//                        four fired by the clone → this stays ambiguous there, by design
//   D  index param       each puddle's tether carries one effect / customize value, the 4 are distinct and consecutive
//                        from 0 or 1 → that is the order
// Runs only when the tether inputs change (a signature), never per tick otherwise; Developer Mode logs what it saw.
internal sealed partial class BarrenCourtyard
{
    private long _nfLinkSig = long.MinValue;
    private readonly List<NfPud> _nfWork = new();

    private void ResetChainOrder() => _nfLinkSig = long.MinValue;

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
        if (!TryReadChainOrder(_in.Links, _nfPuds, _nfOrder, out string how)) { Array.Clear(_nfOrder); return; }
        _nfOrderOk = true;
        Log?.Invoke($"near/far ORDER read ({how}): {OrderText()}");
    }

    /// <summary>Fills `order` (1st … 4th) from the 884608 tethers when ONE consistent chain over exactly the 4 near/far
    /// puddles is found; false otherwise (order left partial — the caller clears it).</summary>
    private bool TryReadChainOrder(List<BcLink> links, List<NfPud> puds, NfPud?[] order, out string how)
    {
        how = "";
        if (links.Count == 0 || puds.Count != NfHits) return false;
        if (ChainForward(links, puds, order)) { how = "A forward targets"; return true; }
        if (ChainBackward(links, puds, order)) { how = "B backward targets"; return true; }
        if (ChainByFire(links, puds, order)) { how = "C firer chain"; return true; }
        if (ChainByIndex(links, puds, order)) { how = "D index param"; return true; }
        return false;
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

    private bool ChainForward(List<BcLink> links, List<NfPud> puds, NfPud?[] order)
    {
        for (int i = 0; i < NfHits; i++)
        {
            var p = OnlyTarget(links, puds, i == 0 ? 0 : order[i - 1]!.U, order, i);
            if (p == null) return false;
            order[i] = p;
        }
        return true;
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
