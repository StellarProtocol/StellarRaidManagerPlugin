namespace Stellar.RaidManager;

// Mirror Judgment ground hazards:
//   B6 Ice Tornado — tornado dummy 3400009 (Clone Strike 884841: spawns at the clone's spot ≈ the mark's WARN START +
//      6.8 s) and the Blizzard storms 3400005 (placed at the marked players ≈ Blizzard WARN START + 6.1 s); buff 884810.
//      ONE row: while a mark's tornado is still to come it counts DOWN TO THE SPAWN (0 = it appears — user fix 6); while
//      one stands it reads "Ice Tornado" with no timer (the freeze into an ice wall is triggered by a boss attack touching
//      it — Star-Track strip / Ice Tether beam — not a timer, user 6b); the row ends when none stands any more (it froze:
//      the tornado despawns as wall dummy 3400011 / scene object 4900 + the ~0.4 s freeze effect 3400008 appear). The
//      2-player Clone Strike 884804 makes no tornado (runs 1-3). On-me MOVE while inside a live tornado (damage every
//      second — untimed card). Walls = blockers, no alert (minimap slate block; they also decide Mirror Ring "blocked").
//   B12 Ground fire — casters 34014 carrying 884843 (warn 884843 5 s, 3 patches): hatched circles, MOVE when inside.
//   Zero-Degree Burst — the boss 34000 casts 3400021 "月环": warn 340002101 AT THE BOSS, donut hole r 4.2 / outer r 11.25,
//      2.2 s (right after the 2-player Clone Strike, runs 1-3; user screenshot 17:56:53). Row + minimap hatched donut
//      around the boss (safe = inside the hole or beyond 11.25 m) + on-me MOVE while in the ring.
// Big Circles: .Mirror.Circles.cs. Circle starts = the caster's WARN START, else its buff create, else its presence.
internal sealed partial class MechanicCalloutTracker
{
    private long _burstT0;                         // Zero-Degree Burst warn start (0 = none)
    private float _burstX, _burstZ;                // the boss position at that start
    private int  _burstSeq;                        // warn watermark
    private long _burstCastSeen;                   // cast watermark (fallback without warns)
    private long _tornadoLogAnchor;                // developer log: latest mark start a tornado is predicted from

    private void ResetMirrorIce()
    {
        _burstT0 = 0; _burstSeq = 0; _burstCastSeen = 0; _mjBlizAnchor = 0; _tornadoLogAnchor = 0;
    }

    private void MirrorIceRows(long now)
    {
        // B6: the earliest predicted tornado spawn still ahead whose tornado has not appeared yet.
        long pAnchor = 0, pSpawn = 0;
        foreach (var b in _buffs)
        {
            long show; float sec; int mon;
            if (b.BaseId == MjCloneStrike1) { show = MjWClone; sec = MjCloneTornadoSec; mon = MjTornadoC; }
            else if (b.BaseId == MjBlizzardBuff) { show = MjWBlizzard; sec = MjBlizzardTornadoSec; mon = MjTornadoA; }
            else continue;
            if (Ent(b.Target) is not { IsPlayer: true }) continue;
            long ct = MjBuffTick(b, now), w = MjWarnTick(show, b.Target, ct - 2000, ct + 1000);
            long anchor = w > 0 ? w : ct, spawn = anchor + (long)(sec * 1000f);
            if (now >= spawn || MjSpawnedSince(mon, anchor + 3000)) continue;
            if (pSpawn == 0 || spawn < pSpawn) { pSpawn = spawn; pAnchor = anchor; }
            if (McDiag.Logs && anchor > _tornadoLogAnchor + 1000)
                MjLogT($"Ice Tornado predicted from {(b.BaseId == MjCloneStrike1 ? "Clone Strike" : "Blizzard Mark")} " +
                       $"{(w > 0 ? "warn" : "buff create — no warn")} → spawn in {MjF1((spawn - now) / 1000f)}s");
            if (anchor > _tornadoLogAnchor) _tornadoLogAnchor = anchor;
        }
        bool standing = false, inTornado = false;
        foreach (var e in _ents.Values)
        {
            if (!e.HasPos || !MjIsTornado(e.MonsterId)) continue;
            standing = true;
            if (McDiag.Logs && _mjSince.TryGetValue(e.Uuid, out long s) && MjOnce("tornado+", e.Uuid, s))
                MjLogT($"Ice Tornado {e.MonsterId} appeared +{s - _tornadoLogAnchor}ms after the latest mark start (predicted " +
                       $"{(long)((e.MonsterId == MjTornadoC ? MjCloneTornadoSec : MjBlizzardTornadoSec) * 1000f)}ms) " +
                       $"pos=({MjF1(e.Pos.x)},{MjF1(e.Pos.z)})");
            if (MjLocalOk && MjInCircle(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z, MjTornadoRadius(e.MonsterId))) inTornado = true;
        }
        if (pSpawn > 0) Upsert(MjKeyTornado, MjGroup, "Ice Tornado", MechanicCalloutData.IceSlot, 150, 0, pSpawn - pAnchor, pAnchor);
        else if (standing) Upsert(MjKeyTornado, MjGroup, "Ice Tornado", MechanicCalloutData.IceSlot, 150, 0, 0);
        if (inTornado) MjOffer("Ice Tornado", "", 0);
        if (McDiag.Logs)
            foreach (var e in _ents.Values) if (e.MonsterId == MjWallDummy) MjLogEnt("Ice Wall", e, MjSince(e));

        // B12 ground fire.
        MjCasterCircles(now, MjFireCaster, MjFireBuff, MjWFire, MjGroundFireSec, MjGroundFireR, MjKeyFire, "Ground Fire", 152);
        MirrorBurstRows(now);
    }

    // Caster circles (ground fire; Big Circles without the warn feed): start = the caster's latest warn, else its buff.
    private void MjCasterCircles(long now, int caster, int buff, long show, float sec, float r, string key, string name, int order)
    {
        long ms = (long)(sec * 1000f), first = 0;
        foreach (var b in _buffs)
        {
            if (b.BaseId != buff || Ent(b.Target) is not { HasPos: true } e || e.MonsterId != caster) continue;
            long t0 = MjCasterStart(e, b, show, now);
            if (now - t0 >= ms) continue;
            if (first == 0 || t0 < first) first = t0;
            if (McDiag.Logs) MjLogEnt(name, e, t0);
            if (MjLocalOk && MjInCircle(_localPos.x, _localPos.z, e.Pos.x, e.Pos.z, r)) MjOffer(name, key, t0 + ms);
        }
        if (first > 0) Upsert(key, MjGroup, name, 3, order, 0, ms, first);
    }

    private long MjCasterStart(McEnt e, in McBuff b, long show, long now)
    {
        long w = show != 0 ? MjWarnTick(show, e.Uuid, now - 10_000) : 0;
        return w > 0 ? w : MjBuffTick(b, MjSince(e));
    }

    // ── Zero-Degree Burst ────────────────────────────────────────────────────────────────────────────────────
    private void MirrorBurstRows(long now)
    {
        foreach (var w in _mjWarns)
            if (w.Seq > _burstSeq && w.Show == MjWBurst) MjBurstStart(w.Tick, w.Host, "warn");
        _burstSeq = _mjWarnSeq;
        if (!MjWarnFeedOk)                                  // fallback: the boss cast (≈ 0.15 s after the warn)
            foreach (var c in _casts)
                if (c.SkillId == MjBurstSkill && c.Tick > _burstCastSeen && Ent(c.Caster) is { MonsterId: MjBoss })
                { _burstCastSeen = c.Tick; MjBurstStart(c.Tick, c.Caster, "cast (no warn)"); }

        long ms = (long)(MjBurstSec * 1000f);
        if (_burstT0 == 0 || now - _burstT0 >= ms) return;
        Upsert(MjKeyBurst, MjGroup, "Zero-Degree Burst", 3, 153, 0, ms, _burstT0);
        if (!MjLocalOk) return;
        float d = MjDist(_localPos.x, _localPos.z, _burstX, _burstZ);
        if (d >= MjBurstInnerM && d <= MjBurstOuterM) MjOffer("Zero-Degree Burst", MjKeyBurst, _burstT0 + ms);
    }

    private void MjBurstStart(long tick, long host, string src)
    {
        _burstT0 = tick;
        if (Ent(host) is { HasPos: true } e) { _burstX = e.Pos.x; _burstZ = e.Pos.z; }
        else { _burstX = MjCx; _burstZ = MjCz; }
        if (McDiag.Logs)
            MjLogT($"Zero-Degree Burst {src} at ({MjF1(_burstX)},{MjF1(_burstZ)}) → fires in {MjF1(MjBurstSec)}s (ring {MjF1(MjBurstInnerM)}-{MjF1(MjBurstOuterM)} m)");
    }

    // Minimap: tornado / storm dashed circles (white), wall blocks (slate), ground fire hatched discs, the burst donut.
    private void AddIceRegions(long now)
    {
        foreach (var e in _ents.Values)
        {
            if (!e.HasPos) continue;
            if (MjIsTornado(e.MonsterId))
            {
                var t = MinimapRegion.Disc(e.Pos.x, e.Pos.z, MjTornadoRadius(e.MonsterId), MechanicCalloutData.IceSlot);
                t.Style = 5;
                _map.Regions.Add(t);
            }
            else if (e.MonsterId == MjWallDummy)
                _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Rect, X = e.Pos.x, Z = e.Pos.z,
                                                     HalfX = MjIceWallHalfM, HalfZ = MjIceWallHalfM, Style = 5 });
        }
        AddCasterCircleRegions(now, MjFireCaster, MjFireBuff, MjWFire, MjGroundFireSec, MjGroundFireR);
        if (_burstT0 > 0 && now - _burstT0 < (long)(MjBurstSec * 1000f))
            _map.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Ring, X = _burstX, Z = _burstZ, RInner = MjBurstInnerM,
                                                 ROuter = MjBurstOuterM, ClipR = MjArenaR, Color = 3, Style = 4 });
    }

    private void AddCasterCircleRegions(long now, int caster, int buff, long show, float sec, float r)
    {
        long ms = (long)(sec * 1000f);
        foreach (var b in _buffs)
        {
            if (b.BaseId != buff || Ent(b.Target) is not { HasPos: true } e || e.MonsterId != caster) continue;
            if (now - MjCasterStart(e, b, show, now) >= ms) continue;
            var d = MinimapRegion.Disc(e.Pos.x, e.Pos.z, r, 3);
            d.Style = 4;
            _map.Regions.Add(d);
        }
    }
}
