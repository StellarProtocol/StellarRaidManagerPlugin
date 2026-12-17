using System;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// Mechanic Recorder — per-entity identity (base id, owner, boss) read ONCE when an entity is first seen, the Mech-mode
// "player-owned object" drop, and the Replay-mode player cast edge. All attr reads go through the tracker's typed
// GetAttr<long> delegates (ReadAttrLong → FastReflection.cs AttrSlot, bound once per attr) — never GetAttr<object>.
internal sealed partial class MechanicCalloutTracker
{
    private const int RecOwnerRetries = 3;               // ticks (≈ 0.6 s) to wait for a late-synced summoner attr

    private bool _recBoxesTried;
    private object? _boxAttrTopSummoner, _boxAttrSummoner, _boxAttrTarget;   // EAttrType 91 / 90 / 30

    private void EnsureRecBoxes()
    {
        if (_recBoxesTried) return;
        _recBoxesTried = true;
        try
        {
            var attrEnum = StellarInterop.FindType("Zproto.EAttrType");
            if (attrEnum == null) return;
            _boxAttrTopSummoner = Enum.ToObject(attrEnum, 91);   // AttrTopSummonerId (proto enum_e_attr_type)
            _boxAttrSummoner    = Enum.ToObject(attrEnum, 90);   // AttrSummonerId
            _boxAttrTarget      = Enum.ToObject(attrEnum, 30);   // AttrTargetId (Target-Tracking.md)
        }
        catch { }
    }

    // Top summoner of a bullet / dummy / summoned monster: AttrTopSummonerId, else AttrSummonerId; 0 = none or not synced.
    private long RecOwnerOf(object ent)
    {
        long o = _boxAttrTopSummoner != null ? ReadAttrLong(ent, _boxAttrTopSummoner) : 0;
        if (o == 0 && _boxAttrSummoner != null) o = ReadAttrLong(ent, _boxAttrSummoner);
        return o;
    }

    private void RecIdentify(long uuid, RecEnt re, bool isMob)
    {
        re.BaseId = isMob ? MonsterIdOf(uuid, re.Obj!) : ReadMonsterId(re.Obj!);
        re.Owner = RecOwnerOf(re.Obj!);
        if (re.Type == EntMonster && re.BaseId != 0)
            try { re.IsBoss = _services.GameData.World.GetMonster(re.BaseId)?.IsBoss ?? false; } catch { }
    }

    // Mech mode: true = this entity is (now) a player-owned object → skipped for its life. The raid pinball ball (DummyTable
    // 10330051) is a mechanic whatever its owner reads. A 0 owner is re-read for RecOwnerRetries ticks; an entity that turns
    // out player-owned after it was spawned in the file gets an ent_despawn (the replay / analyzer then drop it).
    private bool RecDropOwned(long uuid, RecEnt re, bool isNew)
    {
        if (re.BaseId == PinballBallId) return false;
        if (re.Owner == 0 && !isNew && re.OwnerTries < RecOwnerRetries) { re.OwnerTries++; re.Owner = RecOwnerOf(re.Obj!); }
        if (re.Owner == 0 || ((re.Owner >> 6) & 31) != EntChar) return false;
        re.Skip = true;
        if (!isNew)
        {
            var d = Ev("ent_despawn"); Kv(d, "u", uuid); Emit(d);
            _recCast.Remove(uuid);
        }
        return true;
    }

    // Replay mode: a PLAYER's current-skill edge (the monster `cast` signal, ZStateSkillComp curSkillId_/curSkillUuid_) →
    // pcast. The target (AttrTargetId) is read only on an edge. A skill shorter than the 200 ms tick can fall between two
    // samples — pskill (Recorder.Combat.cs, framework SkillUsed Begin) is the event-driven companion.
    private void RecPlayerCast(long uuid, RecEnt re, bool hasPos, Vector3 p, float facing)
    {
        var (id, cu) = ReadCurrentSkill(re.Obj!);
        _recCast.TryGetValue(uuid, out var last);
        _recCast[uuid] = (id, cu);
        if (id <= 0 || (id == last.Id && cu == last.Uuid)) return;
        var it = Item(RecKind.PCast);
        it.U = uuid; it.I1 = id; it.I2 = cu;
        it.U2 = _boxAttrTarget != null ? ReadAttrLong(re.Obj!, _boxAttrTarget) : 0;
        if (hasPos) { it.X = p.x; it.Y = p.y; it.Z = p.z; it.F = facing; }
        else it.X = it.Y = it.Z = it.F = float.NaN;
        Put(it);
    }
}
