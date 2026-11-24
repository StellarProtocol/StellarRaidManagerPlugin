namespace Stellar.RaidManager;

// Mirror Judgment boss — buff-on-PLAYER marks (only player carriers count; fire = boss). Each countdown runs from the
// mark's WARN START (Rules.Mirror.Warns.cs MjMarkDur — duration relative to the buff create, so the row keeps the buff
// as its identity), falling back to the buff create when no warn arrived:
//   B2 Tank Buster   884800 (5 s buff) on 1 player; warn 884800 3 s → the hit lands at WARN START + 3.0 s (user, run 3:
//                    the hit came while the old buff-end row still showed 2.0 s). Row, target "Tank Buster — YOU", any
//                    OTHER player inside the target's circle → MOVE OUT, minimap red circle — all end at the hit.
//   B4 Clone Strike  884841 (1 player, warn 884841 3 s) / 884804 (2 players — NO warn in any run: its clones 34002 spawn
//                    with the buff, so the create is the only start) → row 3.0 s; on-me "Clone Strike — YOU" only; NO
//                    warning for others (non-lethal thrust). Its ice tornado is B6 (.Mirror.Ice.cs).
//   Blizzard Mark    884857 (20 s buff; warn 884857 6 s) on 2 players → row 6.0 s to the storm placement; on-me
//                    "Blizzard Mark — YOU" / "Place it in front of a lit mirror"; minimap dashed purple storm preview
//                    (r 4.2) + dashed hint to the nearest lit mirror (Minimap.Mirror.cs). Its predicted DROP (warn start +
//                    MjBlizzardTornadoSec) is kept for Ice Tether: before it the tether aims at the marked players.
//   Ice Spikes (.Mirror.Spikes.cs), Ice Tether (.Mirror.Tether.cs).
// Rows that end before the buff simply expire there (Expiry.cs PruneExpired) and the minimap shapes follow the row
// (drawn only while its countdown runs).
internal sealed partial class MechanicCalloutTracker
{
    private long _mjBlizAnchor;                        // latest Blizzard Mark warn start (fallback buff create), 0 = none
    private long MjBlizDrop => _mjBlizAnchor > 0 ? _mjBlizAnchor + (long)(MjBlizzardTornadoSec * 1000f) : 0;

    private void MirrorMarkRows(long now)
    {
        foreach (var b in _buffs)
        {
            if (Ent(b.Target) is not { IsPlayer: true } t) continue;
            switch (b.BaseId)
            {
                case MjTankBuff:
                {
                    long dur = MjMarkDur(b, MjWTank, MjTankSec, now, out long hit, out bool fw);
                    AddTarget(Upsert(MjKeyTank, MjGroup, "Tank Buster", 3, 131, b.Create, dur), b.Target);
                    if (McDiag.Logs) MjLogMark("Tank Buster", b, hit, fw);
                    // Others inside the target's circle: MOVE OUT (the target itself gets the YOU card instead).
                    if (now < hit && MjLocalOk && t.HasPos && !MjIsLocal(b.Target)
                        && MjInCircle(_localPos.x, _localPos.z, t.Pos.x, t.Pos.z, MjTankR))
                        MjOffer("Tank Buster", MjKeyTank, hit, moveOut: true);
                    break;
                }
                case MjCloneStrike1:
                case MjCloneStrike2:
                {
                    bool one = b.BaseId == MjCloneStrike1;
                    long dur = MjMarkDur(b, one ? MjWClone : 0, MjCloneStrikeSec, now, out long hit, out bool fw);
                    AddTarget(Upsert(one ? MjKeyClone1 : MjKeyClone2, MjGroup, "Clone Strike", 6, 132, b.Create, dur), b.Target);
                    if (McDiag.Logs) MjLogMark("Clone Strike", b, hit, fw);
                    break;
                }
                case MjBlizzardBuff:
                {
                    long dur = MjMarkDur(b, MjWBlizzard, MjBlizzardSec, now, out long hit, out bool fw);
                    AddTarget(Upsert(MjKeyBlizzard, MjGroup, "Blizzard Mark", 9, 133, b.Create, dur), b.Target);
                    long anchor = hit - (long)(MjBlizzardSec * 1000f);
                    // Newest wave (both players share it); within a wave the earliest start wins (a warn found a scan
                    // after the buff moves the anchor back to the real start).
                    if (_mjBlizAnchor == 0 || anchor > _mjBlizAnchor + 5000
                        || (anchor < _mjBlizAnchor && _mjBlizAnchor - anchor < 5000)) _mjBlizAnchor = anchor;
                    if (McDiag.Logs) MjLogMark("Blizzard Mark", b, hit, fw);
                    break;
                }
            }
        }
    }

    // Row still counting (the minimap draws a mark's shape only while its row's countdown runs — Blizzard / Clone Strike
    // / Tank / spike buffs outlive their rows).
    private bool MjRowLive(string key) => _acc.TryGetValue(key, out _);
}
