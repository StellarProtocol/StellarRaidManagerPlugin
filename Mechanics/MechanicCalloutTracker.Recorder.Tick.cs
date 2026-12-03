using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using UnityEngine;

namespace Stellar.RaidManager;

// Mechanic Recorder — the 200 ms sampling tick (only while recording). Events written:
//   session {scene, sceneName, local, auto}          end {reason, events}
//   scene_change {scene, sceneName, from}
//   ent_spawn {u, kind, type, base, name, p:[x,y,z,facing]}   ent_despawn {u}
//   pos {e:[[u,x,y,z,facing], ...]}  — players + monsters/dummies + bullets within 80 m of the local player
//   buff_add {u, bu, id, fire, layer, dur, create, fx?}   buff_change {u, bu, id, layer, dur, create}
//   buff_fx {u, bu, id, fx}   buff_remove {u, bu, id}     — buffs on ALL recorded entities (bullets included)
//   cast {u, base, skill, cu, p}   — monster/dummy current-skill edges within 80 m
//   marker {slot (S4: digit 0..9), op: placed|moved|removed, p?}        user_mark {n, x, y, z}
//   warn / warn_fb / tip — pushed from McWarnPatch's hooks, see Recorder.Warn.cs
// Kinds: player / monster / dummy / bullet (EntBullet 6 + EntClientBullet 7) / type<N> (EEntityType).
// `base` = ZEntity.BaseId (monster config id; for a bullet presumably its BulletTable id — name left empty, the
// analyzer resolves it). "Record bullets" off (RecordBullets) = the old behaviour: only the pinball ball (DummyTable
// 10330051, entity type unverified) gets through.
internal sealed partial class MechanicCalloutTracker
{
    private const float RecNearDist = 80f;

    private sealed class RecEnt
    {
        public object? Obj, Comp;
        public bool CompTried;
        public bool Skip;          // "Record bullets" off: bullet that isn't the pinball ball — ignored for its life
        public object? Go;         // bullets: cached ModelGoComp — they can be numerous, so skip entity→model→go per tick
        public long Type;
        public int  BaseId;
    }

    private sealed class RecBuff { public int BaseId, Layer, FxHash; public long Dur, Create; public bool Live; }

    private readonly Dictionary<long, RecEnt> _recEnts = new();
    private readonly Dictionary<(long, int), RecBuff> _recBuffs = new();
    private readonly Dictionary<long, (int Id, int Uuid)> _recCast = new();
    private readonly Dictionary<int, Vector3> _recMarks = new();
    private readonly HashSet<long> _recLive = new();
    private readonly List<long> _recGone = new();
    private readonly List<(long, int)> _recBuffGone = new();
    private readonly List<(int Digit, Vector3 Pos)> _recMarkScratch = new();

    private void ResetRecorderState()
    {
        _recEnts.Clear(); _recBuffs.Clear(); _recCast.Clear(); _recMarks.Clear();
    }

    private void RecorderTick()
    {
        if (_rec == null) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (_services.ClientState.Phase != GamePhase.World || (_services.ClientState.UiState & GameUIState.Loading) != 0) return;
            if (!EnsureApi()) return;
            int scene = ReadSceneId();
            if (scene != _recScene)
            {
                var sc = Ev("scene_change"); Kv(sc, "scene", scene); Kv(sc, "sceneName", SceneName(scene)); Kv(sc, "from", _recScene);
                Emit(sc);
                _recScene = scene;
                ResetRecorderState();
                _rec.Flush();
            }

            long local = _services.CombatSnapshot.LocalEntityId.Value;
            var localObj = local != 0 ? GetEntity(local) : null;
            bool haveLocal = localObj != null && TryReadPos(localObj, out _localPos, out _);
            _hasLocalPos = haveLocal;

            _recLive.Clear();
            foreach (var b in _recBuffs.Values) b.Live = false;
            var pos = Ev("pos"); Key(pos, "e"); pos.Append('['); int nPos = 0;

            foreach (long uuid in EntityUuids(local, withMonsters: true, allTypes: true))
            {
                long type = (uuid >> 6) & 31;
                bool isBullet = type == 6 || type == 7;
                bool isNew = !_recEnts.TryGetValue(uuid, out var re);
                if (isNew) _recEnts[uuid] = re = new RecEnt { Type = type };
                if (re!.Skip) { _recLive.Add(uuid); continue; }
                re.Obj ??= GetEntity(uuid);
                if (re.Obj == null) continue;
                // "Record bullets" off: a bullet's id is checked ONCE and it is skipped unless it is the raid pinball
                // ball (DummyTable 10330051, entity type unverified). On (default): bullets are recorded like any entity.
                if (isNew && isBullet && !RecordBullets && ReadMonsterId(re.Obj) != PinballBallId) { re.Skip = true; _recLive.Add(uuid); continue; }
                _recLive.Add(uuid);
                bool isPlayer = type == EntChar, isMob = type == EntMonster || type == EntDummy;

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

                if (isNew) RecSpawn(uuid, re, isPlayer, isMob, isBullet, hasPos, p, facing);
                if (near && (isPlayer || isMob || isBullet))
                {
                    if (nPos++ > 0) pos.Append(',');
                    pos.Append('[').Append(uuid).Append(','); Num(pos, p.x); pos.Append(','); Num(pos, p.y); pos.Append(',');
                    Num(pos, p.z); pos.Append(','); Num(pos, facing); pos.Append(']');
                }
                RecBuffs(uuid, re);
                if (near && isMob) RecCast(uuid, re, p, facing);
            }
            pos.Append(']');
            if (nPos > 0) Emit(pos);

            _recGone.Clear();
            foreach (var k in _recEnts.Keys) if (!_recLive.Contains(k)) _recGone.Add(k);
            foreach (var k in _recGone)
            {
                bool skipped = _recEnts[k].Skip;
                _recEnts.Remove(k); _recCast.Remove(k);
                if (skipped) continue;                         // never spawned in the file
                var d = Ev("ent_despawn"); Kv(d, "u", k); Emit(d);
            }
            _recBuffGone.Clear();
            foreach (var kv in _recBuffs) if (!kv.Value.Live) _recBuffGone.Add(kv.Key);
            foreach (var k in _recBuffGone)
            {
                var b = _recBuffs[k];
                _recBuffs.Remove(k);
                var r = Ev("buff_remove"); Kv(r, "u", k.Item1); Kv(r, "bu", k.Item2); Kv(r, "id", b.BaseId); Emit(r);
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

    private void RecSpawn(long uuid, RecEnt re, bool isPlayer, bool isMob, bool isBullet, bool hasPos, Vector3 p, float facing)
    {
        string kind = isPlayer ? "player" : re.Type == EntMonster ? "monster" : re.Type == EntDummy ? "dummy"
                    : isBullet ? "bullet" : $"type{re.Type}";
        if (!isPlayer) re.BaseId = isMob ? MonsterIdOf(uuid, re.Obj!) : ReadMonsterId(re.Obj!);
        string name = "";
        if (isPlayer) name = NameFor(uuid);
        // Bullet ids live in BulletTable and collide with MonsterTable ids → no monster-name lookup (the analyzer names
        // them from BulletTable.json); the pinball ball (a DummyTable id) keeps its old lookup.
        else if (re.BaseId != 0 && (!isBullet || re.BaseId == PinballBallId))
        { try { name = _services.GameData.World.GetMonster(re.BaseId)?.Name ?? ""; } catch { } }
        var sb = Ev("ent_spawn");
        Kv(sb, "u", uuid); Kv(sb, "kind", kind); Kv(sb, "type", re.Type); Kv(sb, "base", re.BaseId); Kv(sb, "name", name);
        if (hasPos) Pos(sb, p, facing);
        Emit(sb);
    }

    // Buff diff for one entity (full list, every buff id).
    private void RecBuffs(long uuid, RecEnt re)
    {
        if (!re.CompTried) { re.CompTried = true; try { re.Comp = Ref(_piBuffComp, re.Obj!); } catch { re.Comp = null; } }
        if (re.Comp == null) return;
        if (!_listsResolved) ResolveLists(re.Comp);
        var list = Ref(_piFullList, re.Comp);
        if (list == null) return;
        int n = ListCount(list);
        for (int i = 0; i < n; i++)
        {
            var item = ListItem(list, i);
            if (item == null) continue;
            if (!_itemResolved) ResolveItemFields(item);
            if (_piItemBaseId == null || _piItemUuid == null) return;
            int bu = ReadInt(_piItemUuid, item), id = ReadInt(_piItemBaseId, item);
            if (id == 0) continue;
            int layer = _piItemLayer != null ? ReadInt(_piItemLayer, item) : 1;
            long dur = ReadLong(_piItemDuration, item), create = ReadLong(_piItemCreate, item);
            int[] fx = bu != 0 && McBuffEffectPatch.TryGet(uuid, bu, out var ids) ? ids : Array.Empty<int>();
            int fxHash = FxHash(fx);
            var key = (uuid, bu);
            if (!_recBuffs.TryGetValue(key, out var b) || b.BaseId != id)
            {
                _recBuffs[key] = b = new RecBuff { BaseId = id, Layer = layer, Dur = dur, Create = create, FxHash = fxHash };
                var sb = Ev("buff_add");
                Kv(sb, "u", uuid); Kv(sb, "bu", bu); Kv(sb, "id", id); Kv(sb, "fire", ReadLong(_piItemFire, item));
                Kv(sb, "layer", layer); Kv(sb, "dur", dur); Kv(sb, "create", create);
                if (fx.Length > 0) Ints(sb, "fx", fx);
                Emit(sb);
            }
            else
            {
                if (b.Layer != layer || b.Dur != dur || b.Create != create)
                {
                    b.Layer = layer; b.Dur = dur; b.Create = create;
                    var sb = Ev("buff_change");
                    Kv(sb, "u", uuid); Kv(sb, "bu", bu); Kv(sb, "id", id); Kv(sb, "layer", layer); Kv(sb, "dur", dur); Kv(sb, "create", create);
                    Emit(sb);
                }
                if (b.FxHash != fxHash && fx.Length > 0)
                {
                    b.FxHash = fxHash;
                    var sb = Ev("buff_fx"); Kv(sb, "u", uuid); Kv(sb, "bu", bu); Kv(sb, "id", id); Ints(sb, "fx", fx); Emit(sb);
                }
            }
            b.Live = true;
        }
    }

    private static int FxHash(int[] fx)
    {
        int h = 17;
        foreach (int v in fx) h = h * 31 + v;
        return fx.Length == 0 ? 0 : h;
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
        var seen = new HashSet<int>();
        foreach (var (slot, p) in _recMarkScratch)
        {
            seen.Add(slot);
            bool had = _recMarks.TryGetValue(slot, out var old);
            if (had && (old - p).sqrMagnitude <= 0.25f) continue;
            _recMarks[slot] = p;
            var sb = Ev("marker"); Kv(sb, "slot", slot); Kv(sb, "op", had ? "moved" : "placed"); Pos(sb, p, float.NaN); Emit(sb);
        }
        foreach (var slot in new List<int>(_recMarks.Keys))
        {
            if (seen.Contains(slot)) continue;
            _recMarks.Remove(slot);
            var sb = Ev("marker"); Kv(sb, "slot", slot); Kv(sb, "op", "removed"); Emit(sb);
        }
    }
}
