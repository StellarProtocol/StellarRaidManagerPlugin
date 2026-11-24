namespace Stellar.RaidManager;

// Mirror Judgment ground hazards:
//   B6 Ice Tornado → Ice Wall — tornado dummies 3400005 / 3400008 / 3400009 (buff 884810); the same spot later freezes
//      into an ice wall (scene object 4900 + dummy 3400011, buff 884809). ONE row, two phases: "Ice Tornado" → "Ice Wall
//      in Xs" (McRow.PhaseSplitSec; phase 1 has no word, phase 2 = rm.mech.fmt.iceWall), anchored on the earliest live
//      tornado whose (estimated) wall time is still ahead. On-me MOVE while inside a live tornado (damage every second —
//      untimed card). Walls = blockers, no alert (minimap grey block; they also decide Mirror Ring "blocked").
//   B7 / B11 Big floor circles — casters 34005 carrying 884831 (warn 340005401 4 s): hatched circles, MOVE when inside.
//   B12 Ground fire — casters 34014 carrying 884843 (warn 5 s, 3 patches): hatched circles, MOVE when inside.
// Circle start = the caster's buff create (server time, converted once), else its presence start; drawn and alerted only
// until it fires (a caster that lingers with the buff never re-arms).
internal sealed partial class MechanicCalloutTracker
{
    private void MirrorIceRows(long now)
    {
        // B6: earliest tornado still before its wall.
        long tAnchor = 0;
        long wallMs = (long)(MjIceWallAfterSec * 1000f);
        bool inTornado = false;
        foreach (var e in _ents.Values)
        {
            if (!e.HasPos || !MjIsTornado(e.MonsterId)) continue;
            long t0 = MjSince(e);
            if (McDiag.Logs) MjLogEnt("Ice Tornado", e, t0);
            if (now - t0 < wallMs && (tAnchor == 0 || t0 < tAnchor)) tAnchor = t0;
            if (MjLocalOk && MjInCircle(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z, MjTornadoR)) inTornado = true;
        }
        if (tAnchor > 0)
        {
            var a = Upsert(MjKeyTornado, MjGroup, "Ice Tornado", MechanicCalloutData.IceSlot, 150, 0, wallMs, tAnchor);
            a.PhaseSplitSec = MjIceWallPhaseSec;
            a.Phase1 = ""; a.Phase2 = "rm.mech.fmt.iceWall";
        }
        if (inTornado) MjOffer("Ice Tornado", "", 0);
        if (McDiag.Logs)
            foreach (var e in _ents.Values) if (e.MonsterId == MjWallDummy) MjLogEnt("Ice Wall", e, MjSince(e));

        // B7 / B11 big circles and B12 ground fire.
        MjCasterCircles(now, MjCircleCaster, MjCircleBuff, MjBigCircleSec, MjBigCircleR, MjKeyCircles, "Big Circles", 151);
        MjCasterCircles(now, MjFireCaster, MjFireBuff, MjGroundFireSec, MjGroundFireR, MjKeyFire, "Ground Fire", 152);
    }

    private void MjCasterCircles(long now, int caster, int buff, float sec, float r, string key, string name, int order)
    {
        long ms = (long)(sec * 1000f), first = 0;
        foreach (var b in _buffs)
        {
            if (b.BaseId != buff || Ent(b.Target) is not { HasPos: true } e || e.MonsterId != caster) continue;
            long t0 = MjBuffTick(b, MjSince(e));
            if (now - t0 >= ms) continue;
            if (first == 0 || t0 < first) first = t0;
            if (McDiag.Logs) MjLogEnt(name, e, t0);
            if (MjLocalOk && MjInCircle(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z, r)) MjOffer(name, key, t0 + ms);
        }
        if (first > 0) Upsert(key, MjGroup, name, 3, order, 0, ms, first);
    }

    // Minimap: live tornado dashed circles (white), wall blocks (slate), circles / fire as hatched danger discs.
    private void AddIceRegions(long now)
    {
        foreach (var e in _ents.Values)
        {
            if (!e.HasPos) continue;
            if (MjIsTornado(e.MonsterId))
            {
                var t = MinimapRegion.Disc(e.Pos.x, e.Pos.z, MjTornadoR, MechanicCalloutData.IceSlot);
                t.Style = 5;
                _map.Regions.Add(t);
            }
            else if (e.MonsterId == MjWallDummy)
                _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Rect, X = e.Pos.x, Z = e.Pos.z,
                                                     HalfX = MjIceWallHalfM, HalfZ = MjIceWallHalfM, Style = 5 });
        }
        AddCasterCircleRegions(now, MjCircleCaster, MjCircleBuff, MjBigCircleSec, MjBigCircleR);
        AddCasterCircleRegions(now, MjFireCaster, MjFireBuff, MjGroundFireSec, MjGroundFireR);
    }

    private void AddCasterCircleRegions(long now, int caster, int buff, float sec, float r)
    {
        long ms = (long)(sec * 1000f);
        foreach (var b in _buffs)
        {
            if (b.BaseId != buff || Ent(b.Target) is not { HasPos: true } e || e.MonsterId != caster) continue;
            if (now - MjBuffTick(b, MjSince(e)) >= ms) continue;
            var d = MinimapRegion.Disc(e.Pos.x, e.Pos.z, r, 3);
            d.Style = 4;
            _map.Regions.Add(d);
        }
    }
}
