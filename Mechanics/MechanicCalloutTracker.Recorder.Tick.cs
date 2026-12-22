using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using UnityEngine;

namespace Stellar.RaidManager;

// Mechanic Recorder — the 200 ms sampling tick (only while recording). Every line: {"t", "srv", "ev", ...}. Events:
//   session {scene, sceneName, local, auto, mode: "mech"|"replay"}          end {reason, events}
//   scene_change {scene, sceneName, from}
//   ent_spawn {u, kind, type, base, name, own?, p:[x,y,z,facing]}   ent_despawn {u}
//        own = top summoner uuid (AttrTopSummonerId 91, else AttrSummonerId 90) of a non-player entity, when non-zero
//   pos {e:[[u,x,y,z,facing], ...]}  — players + monsters/dummies + bullets (see the modes below)
//   buff_add {u, bu, id, fire, layer, dur, create, fx?, tgt?}   buff_change {u, bu, id, layer, dur, create, tgt?}
//   buff_fx {u, bu, id, fx}   buff_remove {u, bu, id}
//        tgt = the buff's TARGET LIST (uuids; LinkingInfo via McBuffEffectPatch — Phantom Ring link 829438 links its
//        holder to these). buff_change carries tgt only when the list changed ([] = cleared).
//   buff_raw {via, u, bu, id, kind, type, f, logic} — FULL BuffInfo / BuffEffect contents (every scalar prop, every
//        LogicEffect entry as hex + a generic protobuf walk) for RawWatch ids (884608, 884659) and any buff carrying
//        extra parameters; once per distinct payload (McBuffEffectPatch.Raw.cs). pos facing (5th value) = model yaw.
//   cast {u, base, skill, cu, p}   — monster/dummy current-skill edges (ZStateSkillComp curSkillId_/curSkillUuid_)
//   marker {slot (S4: digit 0..9), op: placed|moved|removed, p?}        user_mark {n, x, y, z}
//   warn / warn_fb / tip — pushed from McWarnPatch's hooks, see Recorder.Warn.cs
// New 2026-12-17 (Recorder.Vitals.cs / Recorder.Combat.cs):
//   hp {u, hp, max, sh}           — on change, ≤ 4/s per entity (framework wire vitals; typed GetAttr<long> fallback)
//   death {u, src?, skill?, by: "state"|"hit"|"hp"}   revive {u}
//   pcast {u, skill, cu, tgt?, p} — PLAYER current-skill edges (same signal as cast), tgt = AttrTargetId (30) at the edge
//   pskill {u, skill, ts}         — framework CombatEvent.SkillUsed Begin of a player (wire; ts = server ms)
//   dmg {src, u, skill, amt, abs?, heal?, crit?, lucky?, dead?, el?, sk?, ts} — CombatEvent.DamageDealt (amt = Amount,
//        the gross value; ActualAmount is ~always 0 on the wire, CombatEvent-API.md), abs = ShieldAbsorbed
// MODES (fixed at Start):
//   Mech   — positions / casts of players, monsters, dummies, bullets within 80 m of the local player; spawns of every
//            kind EXCEPT player-owned objects (bullets / dummies / summons whose top summoner is a player — the pinball
//            ball is always kept); buffs whose source is not a player (monster / dummy / mechanic / fire 0 / unrecorded
//            fire), plus the SurvivalBuffs allow-list on players (Recorder.Buffs.cs); boss HP only; deaths / revives of
//            everyone; warns, tips, markers, marks.
//   Replay — everything: all entities and buffs (player→player, self, player→monster, every change), positions and
//            casts with no distance limit, player casts, HP + shield of players and monsters, damage / heal hits.
// Kinds: player / monster / dummy / bullet (EntBullet 6 + EntClientBullet 7) / type<N> (EEntityType).
// `base` = ZEntity.BaseId (monster config id; for a bullet presumably its BulletTable id — name left empty, the
// analyzer resolves it). Files: mechrec_<scene>_<yyyyMMdd_HHmmss>_<mech|replay>.jsonl.gz (MechRecWriter.cs).
internal sealed partial class MechanicCalloutTracker
{
    private const float RecNearDist = 80f;

    private sealed class RecEnt
    {
        public object? Obj, Comp;
        public bool CompTried;
        public bool Skip;          // Mech mode: player-owned object — ignored for its life (never / no longer in the file)
        public object? Go;         // bullets: cached ModelGoComp — they can be numerous, so skip entity→model→go per tick
        public long Type;
        public int  BaseId;
        public long Owner;         // top summoner uuid (non-players), 0 = none / not synced yet
        public int  OwnerTries;    // Mech mode: re-reads of a 0 owner on the first ticks (the attr may sync late)
        public bool IsBoss;        // MonsterTable boss (Mech mode records HP for these only)
        public long Hp = -1, Max = -1, Sh = -1;   // last written hp event (Recorder.Vitals.cs)
        public bool Dead;          // death written, no revive yet
    }

    private sealed class RecBuff { public int BaseId, Layer, FxHash, TgtHash; public long Dur, Create; public bool Live, Skip; }

    private readonly Dictionary<long, RecEnt> _recEnts = new();
    private readonly Dictionary<(long, int), RecBuff> _recBuffs = new();
    private readonly Dictionary<long, (int Id, int Uuid)> _recCast = new();
    private readonly Dictionary<int, Vector3> _recMarks = new();
    private readonly HashSet<long> _recLive = new();
    private readonly List<long> _recGone = new();
    private readonly List<(long, int)> _recBuffGone = new();
    private readonly List<(int Digit, Vector3 Pos)> _recMarkScratch = new();
    private readonly HashSet<int> _recMarkSeen = new();
    private readonly List<int> _recMarkGone = new();
    private readonly List<(long U, Vector3 P, float F)> _recPos = new();

    private void ResetRecorderState()
    {
        _recEnts.Clear(); _recBuffs.Clear(); _recCast.Clear(); _recMarks.Clear(); _recLastHit.Clear();
    }

    private void RecorderTick()
    {
        if (_rec == null) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (_services.ClientState.Phase != GamePhase.World || (_services.ClientState.UiState & GameUIState.Loading) != 0) return;
            if (!EnsureApi()) return;
            EnsureRecBoxes();
            int scene = ReadSceneId();
            if (scene != _recScene)
            {
                var sc = Ev("scene_change"); Kv(sc, "scene", scene); Kv(sc, "sceneName", SceneName(scene)); Kv(sc, "from", _recScene);
                Emit(sc);
                _recScene = scene;
                ResetRecorderState();
                _rec.Flush();                                  // the file goes on; flush (sync block) at the boundary
            }

            long local = _services.CombatSnapshot.LocalEntityId.Value;
            var localObj = local != 0 ? GetEntity(local) : null;
            bool haveLocal = localObj != null && TryReadPos(localObj, out _localPos, out _);
            _hasLocalPos = haveLocal;
            bool replay = _recReplay;

            _recLive.Clear();
            _recPos.Clear();
            foreach (var b in _recBuffs.Values) b.Live = false;

            foreach (long uuid in EntityUuids(local, withMonsters: true, allTypes: true))
            {
                long type = (uuid >> 6) & 31;
                bool isBullet = type == 6 || type == 7;
                bool isNew = !_recEnts.TryGetValue(uuid, out var re);
                if (isNew) _recEnts[uuid] = re = new RecEnt { Type = type };
                if (re!.Skip) { _recLive.Add(uuid); continue; }
                re.Obj ??= GetEntity(uuid);
                if (re.Obj == null) continue;
                _recLive.Add(uuid);
                bool isPlayer = type == EntChar, isMob = type == EntMonster || type == EntDummy;
                if (isNew && !isPlayer) RecIdentify(uuid, re, isMob);          // Recorder.Ents.cs: base id, owner, boss
                // Mech mode drops player-owned objects (bullets / skill dummies / summons). An owner that read 0 at spawn
                // is re-read on the next ticks; if it turns out to be a player, the entity leaves the file (ent_despawn).
                if (!replay && !isPlayer && RecDropOwned(uuid, re, isNew)) continue;

                Vector3 p = default; float facing = float.NaN;
                object? go = null;
                bool hasPos;
                if (isBullet && re.Go != null)
                {
                    go = re.Go;
                    hasPos = TryGoPos(go, out p);
                    if (!hasPos) re.Go = null;                 // stale/recycled model → re-resolve next tick
                }
                else
                {
                    hasPos = (isPlayer || isMob || isBullet || isNew) && TryReadPos(re.Obj, out p, out go);
                    if (isBullet && hasPos) re.Go = go;
                }
                // Rendered model yaw first (players and monsters), AttrDir fallback for monsters — as the tracker.
                if (hasPos) facing = TryGoYaw(go, out float y) ? y : isPlayer ? float.NaN : ReadFacing(re.Obj);
                bool near = haveLocal && hasPos && (p - _localPos).sqrMagnitude <= RecNearDist * RecNearDist;
                bool inRange = replay ? hasPos : near;         // Replay: no 80 m limit

                if (isNew) RecSpawn(uuid, re, isPlayer, isMob, isBullet, hasPos, p, facing);
                if (inRange && (isPlayer || isMob || isBullet)) _recPos.Add((uuid, p, facing));
                RecBuffs(uuid, re, isPlayer, replay);                            // Recorder.Buffs.cs
                if (inRange && isMob) RecCast(uuid, re, p, facing);
                else if (replay && isPlayer) RecPlayerCast(uuid, re, hasPos, p, facing);   // Recorder.Ents.cs
            }
            RecPutPositions();

            _recGone.Clear();
            foreach (var k in _recEnts.Keys) if (!_recLive.Contains(k)) _recGone.Add(k);
            foreach (var k in _recGone)
            {
                bool skipped = _recEnts[k].Skip;
                _recEnts.Remove(k); _recCast.Remove(k); _recLastHit.Remove(k);
                if (skipped) continue;                         // never spawned in the file (or already despawned)
                var d = Ev("ent_despawn"); Kv(d, "u", k); Emit(d);
            }
            _recBuffGone.Clear();
            foreach (var kv in _recBuffs) if (!kv.Value.Live) _recBuffGone.Add(kv.Key);
            foreach (var k in _recBuffGone)
            {
                var b = _recBuffs[k];
                _recBuffs.Remove(k);
                if (b.Skip) continue;                          // filtered out by the mode: its add was never written
                var r = Item(RecKind.BuffRemove); r.U = k.Item1; r.I1 = k.Item2; r.I2 = b.BaseId; Put(r);
            }
            RecMarkers();
        }
        catch (Exception ex) { LogErrOnce("recorder: " + (ex.InnerException?.Message ?? ex.Message)); }
        finally
        {
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _recTickMsAvg = _recTickMsAvg <= 0 ? ms : _recTickMsAvg * 0.9 + ms * 0.1;
        }
    }

    // One pos line = PosBegin + one value record per entity + PosEnd, enqueued back to back (single producer: the game
    // thread) and joined into the line on the writer thread. Counted as one event.
    private void RecPutPositions()
    {
        if (_rec == null || _recPos.Count == 0) return;
        _rec.Enqueue(Item(RecKind.PosBegin));
        foreach (var (u, p, f) in _recPos)
            _rec.Enqueue(new RecItem { Kind = RecKind.Pos, U = u, X = p.x, Y = p.y, Z = p.z, F = f });
        _rec.Enqueue(new RecItem { Kind = RecKind.PosEnd });
        _recEvents++;
    }

    private void RecSpawn(long uuid, RecEnt re, bool isPlayer, bool isMob, bool isBullet, bool hasPos, Vector3 p, float facing)
    {
        string kind = isPlayer ? "player" : re.Type == EntMonster ? "monster" : re.Type == EntDummy ? "dummy"
                    : isBullet ? "bullet" : $"type{re.Type}";
        string name = "";
        if (isPlayer) name = NameFor(uuid);
        // Bullet ids live in BulletTable and collide with MonsterTable ids → no monster-name lookup (the analyzer names
        // them from BulletTable.json); the pinball ball (a DummyTable id) keeps its old lookup.
        else if (re.BaseId != 0 && (!isBullet || re.BaseId == PinballBallId))
        { try { name = _services.GameData.World.GetMonster(re.BaseId)?.Name ?? ""; } catch { } }
        var sb = Ev("ent_spawn");
        Kv(sb, "u", uuid); Kv(sb, "kind", kind); Kv(sb, "type", re.Type); Kv(sb, "base", re.BaseId); Kv(sb, "name", name);
        if (re.Owner != 0) Kv(sb, "own", re.Owner);
        if (hasPos) Pos(sb, p, facing);
        Emit(sb);
    }

    // Current-skill edge (same signal as the cast rules: ZStateSkillComp curSkillId_/curSkillUuid_, AttrSkillId fallback).
    private void RecCast(long uuid, RecEnt re, Vector3 p, float facing)
    {
        var (id, cu) = ReadCurrentSkill(re.Obj!);
        _recCast.TryGetValue(uuid, out var last);
        _recCast[uuid] = (id, cu);
        if (id <= 0 || (id == last.Id && cu == last.Uuid)) return;
        var sb = Ev("cast");
        Kv(sb, "u", uuid); Kv(sb, "base", re.BaseId); Kv(sb, "skill", id); Kv(sb, "cu", cu); Pos(sb, p, facing);
        Emit(sb);
    }

    // Party markers: placed / moved (> 0.5 m) / removed. Since Season 4 the "slot" key carries the scene-mark DIGIT
    // 0..9 (markType − 1, Markers.cs); S3 recordings hold slot 1..6. Key name kept so mechrec_analyze.py still reads it.
    private void RecMarkers()
    {
        WalkMarkers(_recMarkScratch);
        _recMarkSeen.Clear();
        foreach (var (slot, p) in _recMarkScratch)
        {
            _recMarkSeen.Add(slot);
            bool had = _recMarks.TryGetValue(slot, out var old);
            if (had && (old - p).sqrMagnitude <= 0.25f) continue;
            _recMarks[slot] = p;
            var sb = Ev("marker"); Kv(sb, "slot", slot); Kv(sb, "op", had ? "moved" : "placed"); Pos(sb, p, float.NaN); Emit(sb);
        }
        _recMarkGone.Clear();
        foreach (var slot in _recMarks.Keys) if (!_recMarkSeen.Contains(slot)) _recMarkGone.Add(slot);
        foreach (var slot in _recMarkGone)
        {
            _recMarks.Remove(slot);
            var sb = Ev("marker"); Kv(sb, "slot", slot); Kv(sb, "op", "removed"); Emit(sb);
        }
    }
}
