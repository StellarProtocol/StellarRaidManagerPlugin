namespace Stellar.RaidManager;

// Mirror Judgment room 1 (mobbing around story Boyce 34016) — no minimap here (boss room only, user 2026-11-24).
//   1. Blame Mark — buff 884852 (5 s) on 2 players, fire = Reminiscence: Blame 34018. The drop lands ≈3 s after the mark
//      at the player's spot (warn 884852 circle 3 s) → row countdown 3.0 s to the DROP, not the buff; on-me for the
//      marked only ("Blame Mark — YOU" / "Drop it away from the group", Plugin.MechanicAlerts.Mirror.cs). Every 10 s.
//   2. Guilt Line — dummy 3400012 spawns at Guilt's spot and casts 3400062 (warn box 3 s); its yaw = bearing to the
//      targeted player → a line from the dummy along its yaw. Row for everyone; MOVE only while the local player is in it.
//   3. Worthiness Donut — dummy 3400014 at Worthiness casts 3400064: the OUTER band erupts first, the small inner circle
//      ≈1.5–2 s later (video). Safe = between them. Row "Worthiness Donut" counting to each eruption ("Fire"); MOVE only
//      while the local player is in the band that fires next.
internal sealed partial class MechanicCalloutTracker
{
    private void MirrorMobbingRows(long now)
    {
        // 1) Blame Mark
        foreach (var b in _buffs)
        {
            if (b.BaseId != MjBlameBuff || Ent(b.Target) is not { IsPlayer: true }) continue;
            var a = Upsert(MjKeyBlame, MjGroup, "Blame Mark", 5, 120, b.Create, (long)(MjBlameDropSec * 1000f));
            AddTarget(a, b.Target);
            if (McDiag.Logs) MjLogBuff("Blame Mark", b);
        }

        foreach (var e in _ents.Values)
        {
            if (!e.HasPos) continue;
            if (e.MonsterId == MjGuiltDummy) GuiltLine(e, now);
            else if (e.MonsterId == MjWorthDummy) WorthinessDonut(e, now);
        }
    }

    // 2) Guilt Line: the dummy's rendered yaw (its spawn facing = bearing to the target).
    private void GuiltLine(McEnt e, long now)
    {
        long t0 = MjSince(e, MjGuiltSkill), ms = (long)(MjGuiltLineSec * 1000f);
        if (now - t0 >= ms || float.IsNaN(e.Facing)) return;
        Upsert(MjKeyGuilt, MjGroup, "Guilt Line", 3, 121, 0, ms, t0);
        if (McDiag.Logs) MjLogEnt("Guilt Line", e, t0);
        if (!MjLocalOk) return;
        var (dx, dz) = MjDir(e.Facing);
        if (MjInStrip(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z, dx, dz, MjGuiltLineLenM, MjGuiltLineWidthM / 2f))
            MjOffer("Guilt Line", MjKeyGuilt, t0 + ms);
    }

    // 3) Worthiness Donut: two eruptions → a two-phase row (both phases "Fire N.Ns": outer, then inner).
    private void WorthinessDonut(McEnt e, long now)
    {
        long t0 = MjSince(e, MjWorthSkill);
        long outer = t0 + (long)(MjWorthOuterFireSec * 1000f), inner = t0 + (long)(MjWorthInnerFireSec * 1000f);
        if (now >= inner) return;
        var a = Upsert(MjKeyWorth, MjGroup, "Worthiness Donut", 3, 122, 0, inner - t0, t0);
        a.PhaseSplitSec = MjWorthInnerFireSec - MjWorthOuterFireSec;
        a.Phase1 = "rm.mech.fmt.fire"; a.Phase2 = "rm.mech.fmt.fire";
        if (McDiag.Logs) MjLogEnt("Worthiness Donut", e, t0);
        if (!MjLocalOk) return;
        float d = MjDist(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z);
        bool danger = now < outer ? d >= MjWorthOuterInM && d <= MjWorthOuterOutM : d <= MjWorthInnerM;
        if (danger) MjOffer("Worthiness Donut", MjKeyWorth, now < outer ? outer : inner);
    }
}
