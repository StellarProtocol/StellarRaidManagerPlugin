using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Wasteland Court (Barren Courtyard) minimap. Every mechanic mark comes from the approved Barren rules (BcMapRegions,
// MechanicCalloutTracker.Barren.cs): Void Mark orbs / partners, tank buster, Voidscar puddles + waves, Hruga's Shadow pools /
// energy balls / Omens, stack circle, wheels, near/far puddles + hit areas + chain line. The CN-port star pools, energy-ball
// lines and near/far chain-monster colours were replaced by them. Here only the dots: boss red, clone orange.
internal sealed partial class MechanicCalloutTracker
{
    private const int WlBossA = 4701, WlBossB = 4711, WlClone = 4702;

    private bool BuildWastelandMap()
    {
        ClearMap();
        var spec = MinimapArenas.Wasteland;
        if (spec.HideOutside && !(_hasLocalPos && spec.InGate(_localPos.x, _localPos.y, _localPos.z))) return false;
        spec.Apply(_map);
        BcMapRegions(_map, _bc, spec.Cx, spec.Cz);       // every Barren mechanic mark (Barren rules)
        AddDots(e => InSpecArena(spec, e), e =>
            e.MonsterId == WlBossA || e.MonsterId == WlBossB ? 3
            : e.MonsterId == WlClone ? 5
            : -1);
        return true;
    }
}
