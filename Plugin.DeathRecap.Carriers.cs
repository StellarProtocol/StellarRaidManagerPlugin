using System;
using System.Collections.Generic;
using System.Text;
using Stellar.Abstractions.Domain;
using UnityEngine;

namespace Stellar.RaidManager;

// Death Recap — "whose Decay killed me?" (user-approved 2026-11-23, mockup _scratch/prototypes/death-recap-carrier.html).
// DamageDealt credits a raid Decay/Share/Spread explosion (8293xx) to the BOSS, and the raw wire hooks that could have
// named the carrier (ZEntity.Hurt, DamageDataMgr.SetEffectData) recorded ZERO calls in a whole S4 raid — so the carrier
// is inferred from distance instead. Live evidence 11-23: four Decay (Phantom) hits 124,507 / 14,780 / 4,959 / 4,959 on
// me with the four carriers at 8.4 / 12.7 / 17.3 / 31.7 m — the biggest hit came from the nearest carrier.
// Method (once per death, cold path — allocation here is fine):
//   • snapshot every remembered carrier with its distance to me (MechanicCalloutTracker.Carriers.cs);
//   • per buff id among the recap hits that some carriers hold — but never a raid-wide buff (more than
//     DrCarrierMaxPerBuff carriers; Causality Warp Ricochet 829316 sat on all 12 players) — take the LATEST wave of
//     that buff's hits (within DrWaveMs of its newest hit; only if that wave is ≤ DrWaveMaxAgeMs before the death,
//     because the carrier memory forgets 1.5 s after a loss and an older wave's carriers are gone);
//   • carriers nearest first (me = 0 m), hits biggest first, paired rank for rank. Hits within DrTiePct of each other
//     can't be told apart, so their rank range shares one label "A or B". Extra hits (more hits than carriers) stay blank.
// Logged as ONE line per death:
//   [DeathRecap.Carriers] hits=[ <time> buff=<id> amt=<n> carrier="<label>" dist=<m>[/<m>…]; … ] skipped=[<id>(<n>) …]
//     me=(x,y,z) carriersAtDeath=[<name> <uuid> buff=<id> dist=<m> held rem=<n>ms|lost <n>ms pos=(x,y,z); …]
public sealed partial class Plugin
{
    private const int   DrDeathCarriers = 32;     // Causality Warp alone is 12 entries; Decay/Share/Spread add a few more
    private const int   DrCarrierMaxPerBuff = 6;  // more carriers than this = a raid-wide buff, not a carrier mechanic
    private const long  DrWaveMs = 1000, DrWaveMaxAgeMs = 2000;
    private const float DrTiePct = 0.01f;

    // Fixed semantic colours (Stellar-Design-Language chips: Party #66d9ff; "you" = the amber DrAmber).
    private static readonly ColorRgba DrParty = Rgb(0x66d9ff);

    private readonly McCarrier[] _drDeathCarriers = new McCarrier[DrDeathCarriers];
    private int _drDeathCarrierN;
    private bool _drDeathHasMe;
    private Vector3 _drDeathMe;
    private string _drCarrierSkipped = "";

    private struct DrRanked { public int Idx; public float Dist; public bool Me; }

    // From DrBuildRecord, after the hits are resolved and before the header is chosen (the header reads Carrier).
    private void DrAttributeCarriers(DrHit[] hits, long deathMs)
    {
        _drDeathCarrierN = 0; _drDeathHasMe = false; _drCarrierSkipped = "";
        long local = DrLocal();
        try
        {
            _drDeathHasMe = _mechTracker.TryEntityPos(local, out _drDeathMe);
            _drDeathCarrierN = _mechTracker.SnapshotAllCarriers(_drDeathHasMe, _drDeathMe, _drDeathCarriers);
        }
        catch { _drDeathCarrierN = 0; }
        if (_drDeathCarrierN == 0 || hits.Length == 0) return;

        var seen = new List<int>(4);
        var skipped = new StringBuilder();
        for (int i = hits.Length - 1; i >= 0; i--)     // newest first: hits[i] is then the newest hit of its id
        {
            int id = hits[i].Id;
            if (id == 0 || seen.Contains(id)) continue;
            seen.Add(id);
            var carriers = DrCarriersOf(id, local);
            if (carriers.Count == 0) continue;
            if (carriers.Count > DrCarrierMaxPerBuff)
            {
                skipped.Append(skipped.Length > 0 ? " " : "").Append(id).Append('(').Append(carriers.Count).Append(')');
                continue;
            }
            if (deathMs - hits[i].Ts > DrWaveMaxAgeMs) continue;
            var wave = new List<DrHit>(hits.Length);
            for (int k = i; k >= 0; k--)
                if (hits[k].Id == id && hits[i].Ts - hits[k].Ts <= DrWaveMs) wave.Add(hits[k]);
            DrPairWave(wave, carriers);
        }
        _drCarrierSkipped = skipped.ToString();
    }

    // This buff's carriers, nearest to me first (I am 0 m when I carry it; unknown positions last).
    private List<DrRanked> DrCarriersOf(int buffId, long local)
    {
        var list = new List<DrRanked>(8);
        for (int c = 0; c < _drDeathCarrierN; c++)
        {
            ref var cr = ref _drDeathCarriers[c];
            if (cr.BaseId != buffId) continue;
            bool me = DrIsMe(cr.Uuid, local);
            list.Add(new DrRanked { Idx = c, Me = me, Dist = me ? 0f : float.IsNaN(cr.Dist) ? float.MaxValue : cr.Dist });
        }
        list.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        return list;
    }

    // Same char-id compare the tracker uses (the low 16 bits of the two uuid forms may differ).
    private static bool DrIsMe(long uuid, long local) => local != 0 && (uuid >> 16) == (local >> 16);

    private void DrPairWave(List<DrHit> wave, List<DrRanked> carriers)
    {
        wave.Sort((a, b) => b.Amount.CompareTo(a.Amount));
        int nc = carriers.Count;
        for (int r = 0; r < wave.Count;)
        {
            int g = r;   // last rank of the tie group that starts at r
            while (g + 1 < wave.Count && wave[g + 1].Amount >= wave[r].Amount * (1f - DrTiePct)) g++;

            string label = "", dist = "";
            bool onlyMe = false;
            if (r < nc)
            {
                var names = new StringBuilder();
                var dists = new StringBuilder();
                int last = Math.Min(g, nc - 1), mine = 0;
                for (int k = r; k <= last; k++)
                {
                    var rk = carriers[k];
                    ref var cr = ref _drDeathCarriers[rk.Idx];
                    if (names.Length > 0) { names.Append(' ').Append(_loc.T("rm.deathrecap.or")).Append(' '); dists.Append('/'); }
                    names.Append(rk.Me ? _loc.T("rm.deathrecap.you") : _mechTracker.CarrierName(cr.Uuid));
                    dists.Append(rk.Me ? "0.0" : float.IsNaN(cr.Dist) ? "?" : cr.Dist.ToString("0.0", Inv)).Append('m');
                    if (rk.Me) mine++;
                }
                label = names.ToString(); dist = dists.ToString();
                onlyMe = mine == last - r + 1;
            }
            for (int k = r; k <= g; k++)
            {
                var h = wave[k];
                h.Carrier = label; h.CarrierMe = onlyMe; h.CarrierDist = dist; h.CarrierTried = true;
            }
            r = g + 1;
        }
    }

    // "carried by <b>Name</b> · " for a header subtitle (rich text, fixed colours → no theme rebuild needed), or "".
    private string DrCarriedBy(DrHit h) =>
        h.Carrier.Length == 0 ? ""
            : _loc.TFormat("rm.deathrecap.carriedBy", $"<b><color=#{(h.CarrierMe ? "ffcc73" : "66d9ff")}>{Esc(h.Carrier)}</color></b>") + " · ";

    // DrFinalize, right after the [DeathRecap] line. Cold (once per death).
    private void DrLogCarriers(DrDeath rec)
    {
        var sb = new StringBuilder(384);
        sb.Append("[DeathRecap.Carriers] hits=[");
        foreach (var h in rec.Hits)
        {
            if (!h.CarrierTried) continue;
            sb.Append(' ').Append(h.Time).Append(" buff=").Append(h.Id).Append(" amt=").Append(h.Amount)
              .Append(" carrier=\"").Append(h.Carrier).Append("\" dist=").Append(h.CarrierDist.Length > 0 ? h.CarrierDist : "-")
              .Append(';');
        }
        sb.Append(" ] skipped=[").Append(_drCarrierSkipped).Append("] me=").Append(_drDeathHasMe ? DrV(_drDeathMe) : "?")
          .Append(" carriersAtDeath=[");
        for (int c = 0; c < _drDeathCarrierN; c++)
        {
            if (c > 0) sb.Append("; ");
            ref var cr = ref _drDeathCarriers[c];
            sb.Append(_mechTracker.CarrierName(cr.Uuid)).Append(' ').Append(cr.Uuid).Append(" buff=").Append(cr.BaseId)
              .Append(" dist=").Append(float.IsNaN(cr.Dist) ? "?" : cr.Dist.ToString("0.0", Inv) + "m");
            if (cr.Held) sb.Append(" held").Append(cr.RemainMs == long.MinValue ? "" : " rem=" + cr.RemainMs + "ms");
            else sb.Append(" lost ").Append(cr.LostMs).Append("ms");
            if (cr.HasPos) sb.Append(" pos=").Append(DrV(cr.Pos));
        }
        sb.Append(']');
        _services.Log.Info(sb.ToString());
    }

    private static string DrV(Vector3 v) =>
        "(" + v.x.ToString("0.0", Inv) + "," + v.y.ToString("0.0", Inv) + "," + v.z.ToString("0.0", Inv) + ")";
}
