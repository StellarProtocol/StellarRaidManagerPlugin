using System.Collections.Generic;

namespace Stellar.RaidManager;

// The recording side of Cavern Zero: its entities, and the embers whose buff 829406 is up at T. Only for its own scenes; there the
// raid's warn ids are replaced by its own (339511901 means another size in each).
internal sealed partial class MsReplaySource
{
    private static readonly HashSet<long> CavernShows = new(CavernZero.WarnShows);

    private void FillCavern(MsFrame f)
    {
        foreach (int b in CavernZero.Bases) foreach (var e in _d.Of(b)) AddEnt(f, e, b);
        for (int i = f.Buffs.Count - 1; i >= 0; i--)
        {
            if (f.Buffs[i].Id != CavernZero.BEmber) continue;
            foreach (var e in _d.Embers) if (e.Uuid == f.Buffs[i].Target) { AddEnt(f, e, CavernZero.Ember); break; }
        }
    }
}
