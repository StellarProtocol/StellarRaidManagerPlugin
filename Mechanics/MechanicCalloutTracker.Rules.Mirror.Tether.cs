namespace Stellar.RaidManager;

// Ice Tether — 3 clones 34003 (buff 884828) spawn at the UNLIT mirror slots; ≈4 s later each tethers one player: buff
// 884840 on the player (fire = clone). ⚠️ 884840 has dur 0 and is NEVER removed (runs 2+3: the old row had no countdown
// and stayed to the dungeon end) → the row's life is a CYCLE, never the buff: start = the cycle's first 884840 create,
// countdown MjTetherFireSec (8.6 s, identical in runs 2+3: tether start → the beam fires and the storms freeze). The
// cycle ENDS at that fire (freeze effect 3400008 / ice-wall dummy 3400011 spawning after the start), else when the tether
// clones lose 884828 / despawn (≈ +10.8 s), else MjTetherGraceMs after the predicted fire. There is no tether warn, so
// the buff add IS the start (fix 14 audit). Row "Ice Tether" + names; on-me "Ice Tether — YOU" / "Point it at a storm";
// minimap clone→player line while the cycle runs: GREEN when it passes through an aim target, RED when not —
//   before the storms drop (Blizzard warn start + 6.1 s, Marks.cs MjBlizDrop) the aim targets are the Blizzard-MARKED
//   players' storm previews (r 4.2 at their live position; user 9b "the line should go to the Blizzard Mark"); after the
//   drop the placed storms 3400005. The tethered player's own mark never counts (the line ends on it).
internal sealed partial class MechanicCalloutTracker
{
    private long _tetherT0, _tetherEnd;   // cycle start tick (0 = none) / end tick (0 = still running)

    private void ResetMirrorTether() { _tetherT0 = 0; _tetherEnd = 0; }

    private bool MjTetherRunning => _tetherT0 > 0 && _tetherEnd == 0;

    // A tether buff of the CURRENT cycle (old cycles' never-removed buffs linger with their old create).
    private bool MjTetherCurrent(in McBuff b) => _tetherT0 > 0 && MjBuffTick(b, 0) >= _tetherT0 - 1000;

    private void MirrorTetherRows(long now)
    {
        foreach (var b in _buffs)
        {
            if (b.BaseId != MjTetherBuff || Ent(b.Target) is not { IsPlayer: true }) continue;
            long t = MjBuffTick(b, 0);
            if (t <= 0) continue;
            // The first create seen starts the cycle and stays its identity (the 3 tethers land within a few ms; moving
            // the start would re-key the row's occurrence and re-fire the "— YOU" card).
            if (_tetherT0 != 0 && t <= _tetherT0 + MjTetherCycleMs) continue;
            _tetherT0 = t; _tetherEnd = 0;
            if (McDiag.Logs) MjLogT($"Ice Tether cycle start (buff 884840 add) → fire predicted in {MjF1((t + (long)(MjTetherFireSec * 1000f) - now) / 1000f)}s");
        }
        if (!MjTetherRunning) return;

        long ms = (long)(MjTetherFireSec * 1000f), fire = _tetherT0 + ms;
        string? why = null;
        if (MjSpawnedSince(MjTornadoB, _tetherT0 + 2000) || MjSpawnedSince(MjWallDummy, _tetherT0 + 2000)) why = "fired (storm freeze 3400008 / wall 3400011)";
        else if (now >= _tetherT0 + 3000 && !MjTetherClonesUp()) why = "tether clones lost 884828 / despawned";
        else if (now >= fire + MjTetherGraceMs) why = "no fire seen (timeout)";
        if (why != null)
        {
            _tetherEnd = now;
            if (McDiag.Logs) MjLogT($"Ice Tether cycle end: {why} at +{now - _tetherT0}ms after the start (predicted +{ms}ms)");
            return;
        }
        var a = Upsert(MjKeyTether, MjGroup, "Ice Tether", 8, 134, 0, ms, _tetherT0);
        foreach (var b in _buffs)
        {
            if (b.BaseId != MjTetherBuff || !MjTetherCurrent(b) || Ent(b.Target) is not { IsPlayer: true }) continue;
            AddTarget(a, b.Target);
            if (McDiag.Logs) { MjLogBuff("Ice Tether", b); MjLogTether(b, TetherThroughStorm(b, now)); }
        }
    }

    private bool MjTetherClonesUp()
    {
        foreach (var b in _buffs)
            if (b.BaseId == MjTetherCloneBuff && Ent(b.Target) is { MonsterId: MjTetherClone }) return true;
        return false;
    }

    // Some entity of `monsterId` whose current presence started at/after `since`.
    private bool MjSpawnedSince(int monsterId, long since)
    {
        foreach (var e in _ents.Values)
            if (e.MonsterId == monsterId && _mjSince.TryGetValue(e.Uuid, out long s) && s >= since) return true;
        return false;
    }

    // True when the clone→player tether segment passes through an aim target (see header); null when the clone or the
    // player has no position (no line to judge).
    private bool? TetherThroughStorm(in McBuff b, long now)
    {
        if (Ent(b.Fire) is not { HasPos: true, MonsterId: MjTetherClone } c || Ent(b.Target) is not { HasPos: true } p) return null;
        long drop = MjBlizDrop;
        if (drop > 0 && now < drop)
        {
            foreach (var z in _buffs)
            {
                if (z.BaseId != MjBlizzardBuff || z.Target == b.Target || MjBuffTick(z, now) < _mjBlizAnchor - 2000) continue;
                if (Ent(z.Target) is not { IsPlayer: true, HasPos: true } m) continue;
                if (MjSegHitsCircle(c.Pos.x, c.Pos.z, p.Pos.x, p.Pos.z, m.Pos.x, m.Pos.z, MjBlizzardStormR)) return true;
            }
            return false;
        }
        foreach (var e in _ents.Values)
        {
            if (!e.HasPos || e.MonsterId != MjTornadoA) continue;
            if (MjSegHitsCircle(c.Pos.x, c.Pos.z, p.Pos.x, p.Pos.z, e.Pos.x, e.Pos.z, MjBlizzardStormR)) return true;
        }
        return false;
    }
}
