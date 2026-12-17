using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Mechanic Recorder — the framework combat stream (ICombatEvents.CombatEventOccurred, main thread), subscribed only while
// recording. Handlers are O(1): a type test, one dictionary write and at most one value-record enqueue — the JSON is
// built on the writer thread (Plugin-Performance-Rules §1). A 20-player raid fires hundreds of hits per second.
//   DamageDealt      → dmg (Replay mode) + the target's last hit (both modes: the killer of a later death) + death on IsDead
//   EntityStateChanged(Dead) → death  (the client's own death signal: EntityCtrlDead.OnEnter, also scripted kills)
//   SkillUsed(Begin) of a player → pskill (Replay mode)
// Revives and HP-only deaths come from the vitals tick (Recorder.Vitals.cs).
internal sealed partial class MechanicCalloutTracker
{
    private const long RecKillWindowMs = 5000;            // a death names the last hit on its target within this window

    private readonly Dictionary<long, (long Src, int Skill, long At)> _recLastHit = new();
    private Action<CombatEvent>? _onRecCombat;

    private void AttachCombatRecorder()
    {
        if (_onRecCombat != null) return;
        _onRecCombat = OnRecCombat;
        try { _services.CombatEvents.CombatEventOccurred += _onRecCombat; }
        catch (Exception ex) { _services.Log.Warning($"[MechRec] combat events unavailable: {ex.Message}"); _onRecCombat = null; }
    }

    private void DetachCombatRecorder()
    {
        if (_onRecCombat == null) return;
        try { _services.CombatEvents.CombatEventOccurred -= _onRecCombat; } catch { }
        _onRecCombat = null;
    }

    private void OnRecCombat(CombatEvent evt)
    {
        if (_rec == null) return;
        try
        {
            if (evt is CombatEvent.DamageDealt d)
            {
                long src = d.SourceId.Value, tgt = d.TargetId.Value;
                if (!d.IsHeal)
                {
                    if (_recLastHit.Count > 4096) _recLastHit.Clear();   // safety valve (despawns remove entries)
                    _recLastHit[tgt] = (src, d.SkillId, _recClock.ElapsedMilliseconds);
                }
                if (_recReplay)
                {
                    var it = Item(RecKind.Dmg);
                    it.U = src; it.U2 = tgt; it.I1 = d.SkillId; it.A = d.Amount; it.B = d.ShieldAbsorbed; it.C = d.TimestampMs;
                    it.I3 = (int)d.Element; it.I4 = (int)d.SourceKind;
                    it.Flags = (d.IsHeal ? RecFlags.Heal : 0) | (d.IsCrit ? RecFlags.Crit : 0) | (d.IsLucky ? RecFlags.Lucky : 0)
                             | (d.IsDead ? RecFlags.Dead : 0);
                    Put(it);
                }
                if (d.IsDead && !d.IsHeal) RecDeath(tgt, 1);
            }
            else if (evt is CombatEvent.EntityStateChanged { State: ActorState.Dead } sc) RecDeath(sc.TargetId.Value, 0);
            else if (evt is CombatEvent.SkillUsed { Phase: SkillEventPhase.Begin } su && _recReplay && su.CasterId.IsPlayer)
            {
                var it = Item(RecKind.PSkill);
                it.U = su.CasterId.Value; it.I1 = su.SkillId; it.A = su.TimestampMs;
                Put(it);
            }
        }
        catch (Exception ex) { LogErrOnce("recorder combat: " + ex.Message); }
    }

    // death {u, src?, skill?, by}: once per life (a revive re-arms it). by 0 = state machine, 1 = killing hit, 2 = HP 0.
    // Mech mode skips player-owned objects; an entity the tick hasn't seen yet is kept when it's a player / monster.
    private void RecDeath(long uuid, int by)
    {
        if (_recEnts.TryGetValue(uuid, out var re))
        {
            if (re.Skip || re.Dead) return;
            re.Dead = true;
        }
        else
        {
            long type = (uuid >> 6) & 31;
            if (type != EntChar && type != EntMonster && type != EntDummy) return;
        }
        var it = Item(RecKind.Death);
        it.U = uuid; it.I3 = by;
        if (_recLastHit.TryGetValue(uuid, out var h) && it.T - h.At <= RecKillWindowMs) { it.U2 = h.Src; it.I1 = h.Skill; }
        Put(it);
    }
}
