using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Rules that need a buff instance's PlayEffect / customize ids (McBuffEffectPatch): Tina's Wudi-Slash order (ported from
// s3-tina-mindrealm/mechanics.ts addWudiSlashRows). The Wasteland Court Void-Mark pairing (CN port) was replaced by the
// approved Barren Courtyard swap plan (Mechanics/Barren/BarrenCourtyard.VoidMark*.cs); EffectIds feeds it too.
internal sealed partial class MechanicCalloutTracker
{
    private int[] EffectIds(in McBuff b) =>
        b.BuffUuid != 0 && McBuffEffectPatch.TryGet(b.Target, b.BuffUuid, out var ids) ? ids : Array.Empty<int>();

    // ── Tina: Wudi-Slash mark with slash order ───────────────────────────────────────────────────────────────
    // 841509's FIRST PlayEffect effect id is the player's 0-indexed slash order; colour = order % 12 so the in-group
    // colour sort renders rows in slash order. No ids (yet) → "?" in amber, like upstream's null order.
    private void TinaWudiRows()
    {
        foreach (var b in _buffs)
        {
            if (b.BaseId != 841509) continue;
            var ids = EffectIds(b);
            int? order = ids.Length > 0 ? ids[0] : null;
            string n = order.HasValue ? (order.Value + 1).ToString() : "?";
            // Localized "Wudi-Slash Mark · Slash N" — every locale keeps the " · " separator (the on-me banner splits
            // a scene-generic group's label there: Plugin.MechanicAlerts.Banner.cs).
            var a = Upsert($"tina:wudi:{b.Target}", "Tina · Mechanic", McText.F("rm.mech.fmt.wudiSlash", n),
                           order.HasValue ? ((order.Value % 12) + 12) % 12 : 11, 2, b.Create, b.Dur);
            AddTarget(a, b.Target);
        }
    }
}
