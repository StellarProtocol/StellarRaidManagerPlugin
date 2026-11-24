namespace Stellar.RaidManager;

// Mirror Judgment boss — buff-on-PLAYER marks (only player carriers count; fire = boss / clone):
//   B1 Spread        884807 (6 s) on 2 players → row 6.0 s; on-me "Spread — YOU" only; minimap yellow circle per player.
//   B2 Tank Buster   884800 (5 s) on 1 player  → row 5.0 s (hit ≈ buff end); target "Tank Buster — YOU"; any OTHER
//                    player inside the target's circle → MOVE OUT card; minimap red circle on the target.
//   B4 Clone Strike  884841 (1 player) / 884804 (2 players), 10 s buff, warn 3 s → row 3.0 s; on-me "Clone Strike — YOU"
//                    only; NO warning for others (non-lethal thrust). The clone's ice tornado is B6 (.Mirror.Ice.cs).
//   Blizzard Mark    884857 (20 s; warn 6 s) on 2 players → row 6.0 s to the storm placement; on-me "Blizzard Mark — YOU"
//                    / "Place it in front of a lit mirror"; minimap purple storm preview + dashed hint to the nearest lit
//                    mirror (Minimap.Mirror.cs).
//   Ice Tether       884840 on the player, fire = tether clone 34003 (at an UNLIT mirror slot) → row (live duration);
//                    on-me "Ice Tether — YOU" / "Point it at a storm"; minimap clone→player line green when it passes
//                    through a live storm circle, red when not (TetherThroughStorm).
// Row countdowns that end before the buff (Blizzard, Clone Strike) simply expire there (Expiry.cs PruneExpired) and the
// minimap shapes follow the row (drawn only while its countdown runs).
internal sealed partial class MechanicCalloutTracker
{
    private void MirrorMarkRows(long now)
    {
        foreach (var b in _buffs)
        {
            if (Ent(b.Target) is not { IsPlayer: true } t) continue;
            switch (b.BaseId)
            {
                case MjSpreadBuff:
                    AddTarget(Upsert(MjKeySpread, MjGroup, "Spread", 0, 130, b.Create, b.Dur > 0 ? b.Dur : (long)(MjSpreadSec * 1000f)), b.Target);
                    if (McDiag.Logs) MjLogBuff("Spread", b);
                    break;
                case MjTankBuff:
                {
                    long dur = b.Dur > 0 ? b.Dur : (long)(MjTankSec * 1000f);
                    AddTarget(Upsert(MjKeyTank, MjGroup, "Tank Buster", 3, 131, b.Create, dur), b.Target);
                    if (McDiag.Logs) MjLogBuff("Tank Buster", b);
                    // Others inside the target's circle: MOVE OUT (the target itself gets the YOU card instead).
                    if (MjLocalOk && t.HasPos && !MjIsLocal(b.Target)
                        && MjInCircle(_localPos.x, _localPos.z, t.Pos.x, t.Pos.z, MjTankR))
                        MjOffer("Tank Buster", MjKeyTank, MjBuffTick(b, now) + dur, moveOut: true);
                    break;
                }
                case MjCloneStrike1:
                case MjCloneStrike2:
                    AddTarget(Upsert(b.BaseId == MjCloneStrike1 ? MjKeyClone1 : MjKeyClone2, MjGroup, "Clone Strike", 6, 132,
                                     b.Create, (long)(MjCloneStrikeSec * 1000f)), b.Target);
                    if (McDiag.Logs) MjLogBuff("Clone Strike", b);
                    break;
                case MjBlizzardBuff:
                    AddTarget(Upsert(MjKeyBlizzard, MjGroup, "Blizzard Mark", 9, 133, b.Create, (long)(MjBlizzardSec * 1000f)), b.Target);
                    if (McDiag.Logs) MjLogBuff("Blizzard Mark", b);
                    break;
                case MjTetherBuff:
                    AddTarget(Upsert(MjKeyTether, MjGroup, "Ice Tether", 8, 134, b.Create, b.Dur), b.Target);
                    if (McDiag.Logs) { MjLogBuff("Ice Tether", b); MjLogTether(b, TetherThroughStorm(b)); }
                    break;
            }
        }
    }

    // True when the clone→player tether segment passes through a live storm (tornado 3400005 / 3400008) circle; null when
    // the clone or the player has no position (no line to judge).
    private bool? TetherThroughStorm(in McBuff b)
    {
        if (Ent(b.Fire) is not { HasPos: true, MonsterId: MjTetherClone } c || Ent(b.Target) is not { HasPos: true } p) return null;
        foreach (var e in _ents.Values)
        {
            if (!e.HasPos || (e.MonsterId != MjTornadoA && e.MonsterId != MjTornadoB)) continue;
            if (MjSegHitsCircle(c.Pos.x, c.Pos.z, p.Pos.x, p.Pos.z, e.Pos.x, e.Pos.z, MjTornadoR)) return true;
        }
        return false;
    }

    // Row still counting (the minimap draws a mark's shape only while its row's countdown runs — Blizzard / Clone Strike
    // buffs outlive their rows).
    private bool MjRowLive(string key) => _acc.TryGetValue(key, out _);
}
