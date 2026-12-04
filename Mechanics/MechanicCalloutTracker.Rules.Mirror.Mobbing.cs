namespace Stellar.RaidManager;

// Mirror Judgment room 1 (mobbing around story Boyce 34016) — no minimap here (boss room only, user 2026-11-24).
// Every countdown runs from the WARN START (Rules.Mirror.Warns.cs; fallback = the old source when no warn arrived):
//   1. Blame Mark — buff 884852 (5 s) on 2 players, fire = Reminiscence: Blame 34018; warn 884852 (on the player) 3 s →
//      the drop lands at the player's spot at WARN START + 3.0 s → row 3.0 s to the DROP, not the buff; on-me for the
//      marked only ("Blame Mark — YOU" / "Drop it away from the group", Plugin.MechanicAlerts.Mirror.cs). Every 10 s.
//   2. Guilt Line — dummy 3400012 spawns at Guilt's spot and casts 3400062 (warn box 340006201 2 × 40 m, 3 s, ~0.1 s
//      after the spawn); its yaw = bearing to the targeted player → a line from the dummy along its yaw. Row for everyone;
//      MOVE only while the local player is in it.
//   3. Worthiness Donut — dummy 3400014 at Worthiness casts 3400064: FOUR warns 340006401 start together (the dummy
//      spawns ~0.1-0.2 s after them): a centre circle r 6.25 (1.5 s) + rings 6.3–13.5 / 13.3–23.0 / 22.9–37.5 (2.0 s).
//      Game data (3b) → the centre fires first (+1.5 s), the rings at +2.0 s (the run-2 video looked like outer first —
//      re-check next run). Row "Worthiness Donut" two phases "Fire" (centre, then rings); MOVE while in the centre until
//      it fires, then while in any ring until they fire.
internal sealed partial class MechanicCalloutTracker
{
    private void MirrorMobbingRows(long now)
    {
        // 1) Blame Mark
        foreach (var b in _buffs)
        {
            if (b.BaseId != MjBlameBuff || Ent(b.Target) is not { IsPlayer: true }) continue;
            long dur = MjMarkDur(b, MjWBlame, MjBlameDropSec, now, out long hit, out bool fw);
            var a = Upsert(MjKeyBlame, MjGroup, "Blame Mark", 5, 120, b.Create, dur);
            AddTarget(a, b.Target);
            if (McDiag.Logs) MjLogMark("Blame Mark", b, hit, fw);
        }

        foreach (var e in _ents.Values)
        {
            if (!e.HasPos) continue;
            if (e.MonsterId == MjGuiltDummy) GuiltLine(e, now);
            else if (e.MonsterId == MjWorthDummy) WorthinessDonut(e, now);
        }
    }

    // Start of a dummy's telegraph: its warn (from shortly before its presence started), else its cast / presence start.
    private long MjDummyStart(McEnt e, long show, int skill)
    {
        long since = MjSince(e);
        long w = MjWarnTick(show, e.Uuid, since - 2000);
        return w > 0 ? w : MjSince(e, skill);
    }

    // 2) Guilt Line: the dummy's rendered yaw (its spawn facing = bearing to the target).
    private void GuiltLine(McEnt e, long now)
    {
        long t0 = MjDummyStart(e, MjWGuilt, MjGuiltSkill), ms = (long)(MjGuiltLineSec * 1000f);
        if (now - t0 >= ms || float.IsNaN(e.Facing)) return;
        Upsert(MjKeyGuilt, MjGroup, "Guilt Line", 3, 121, 0, ms, t0);
        if (McDiag.Logs) MjLogEnt("Guilt Line", e, t0);
        if (!MjLocalOk) return;
        var (dx, dz) = MjDir(e.Facing);
        if (MjInStrip(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z, dx, dz, MjGuiltLineLenM, MjGuiltLineWidthM / 2f))
            MjOffer("Guilt Line", MjKeyGuilt, t0 + ms);
    }

    // 3) Worthiness Donut: two eruptions → a two-phase row (both phases "Fire N.Ns": centre, then the rings).
    private void WorthinessDonut(McEnt e, long now)
    {
        long t0 = MjDummyStart(e, MjWWorth, MjWorthSkill);
        long centre = t0 + (long)(MjWorthCentreSec * 1000f), rings = t0 + (long)(MjWorthRingSec * 1000f);
        if (now >= rings) return;
        var a = Upsert(MjKeyWorth, MjGroup, "Worthiness Donut", 3, 122, 0, rings - t0, t0);
        a.PhaseSplitSec = MjWorthRingSec - MjWorthCentreSec;
        a.Phase1 = "rm.mech.fmt.fire"; a.Phase2 = "rm.mech.fmt.fire";
        if (McDiag.Logs) MjLogEnt("Worthiness Donut", e, t0);
        if (!MjLocalOk) return;
        float d = MjDist(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z);
        if (now < centre)
        {
            if (d <= MjWorthCentreR) MjOffer("Worthiness Donut", MjKeyWorth, centre);
            return;
        }
        for (int i = 0; i < MjWorthRingIn.Length; i++)
            if (d >= MjWorthRingIn[i] && d <= MjWorthRingOut[i]) { MjOffer("Worthiness Donut", MjKeyWorth, rings); return; }
    }
}
