using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Polar Night black holes — the LIVE inputs (rules: Mechanics/Polar/PolarNight.Holes.cs).
//   dummies  base 1000. The Twilight SceneDef already lists that id (MidnightSun.StripCaster), so the scan and the 100 ms cast
//            sampler read these dummies anyway: nothing is widened. Only the ones that cast 10360096, carry 829713 or are a
//            known hole enter the frame; the summoner attr is read only until the rules know the hole.
//   hits     DamageDealt 10360096 on a player from the framework combat stream (the recorder's own source). Subscribed only
//            while the Polar Night boss is here; the handler is a type test + an int compare (raids fire hundreds per second).
//   tanks    ICombatSpec (talent buff) → party roster → self → cast-inferred spec, only while a hole is up. 0 = unknown = not a tank.
internal sealed partial class MechanicCalloutTracker
{
    private const int PnHitCap = 32;
    private readonly List<MsHit> _pnHits = new();
    private readonly HashSet<long> _pnNewHoles = new();
    private long _pnHitSeq, _pnCastSent;
    private Action<CombatEvent>? _onPnCombat;

    private void AttachPolarHits()
    {
        if (_onPnCombat != null) return;
        _onPnCombat = OnPolarCombat;
        try { _services.CombatEvents.CombatEventOccurred += _onPnCombat; }
        catch (Exception ex) { LogErrOnce("polar combat events: " + ex.Message); }   // the stack signals still find most hits
    }

    private void DetachPolarHits()
    {
        _pnHits.Clear();
        if (_onPnCombat == null) return;
        try { _services.CombatEvents.CombatEventOccurred -= _onPnCombat; } catch { }
        _onPnCombat = null;
    }

    private void OnPolarCombat(CombatEvent evt)
    {
        if (evt is not CombatEvent.DamageDealt { SkillId: PolarNight.CHole } d || d.IsHeal || ((d.TargetId.Value >> 6) & 31) != EntChar) return;
        if (_pnHits.Count < PnHitCap)
            _pnHits.Add(new MsHit { Seq = ++_pnHitSeq, Target = d.TargetId.Value, Tick = Environment.TickCount64 });
    }

    // Casts + hits since the last frame, and which dummies are new holes. Before the entities: they are filtered by it.
    private void FillPolarEvents(MsFrame f)
    {
        _pnNewHoles.Clear();
        foreach (var c in _casts)
        {
            if (c.Seq <= _pnCastSent) continue;
            _pnCastSent = c.Seq;
            if (c.SkillId != PolarNight.CHole) continue;
            _pnNewHoles.Add(c.Caster);
            f.Casts.Add(new MsCast { Seq = c.Seq, Caster = c.Caster, Base = PolarNight.HoleBase, Skill = c.SkillId, Tick = c.Tick,
                                     HasPos = c.HasPos, X = c.X, Z = c.Z, Yaw = c.Facing });
        }
        foreach (var b in _buffs) if (b.BaseId == PolarNight.BHole) _pnNewHoles.Add(b.Target);
        foreach (var h in _pnHits) f.Hits.Add(h with { Target = PnScanUuid(h.Target) });
        _pnHits.Clear();
    }

    // The combat stream's uuid may carry the isClient bit the scan's does not.
    private long PnScanUuid(long uuid)
    {
        if (_ents.ContainsKey(uuid)) return uuid;
        foreach (var e in _ents.Values) if (e.IsPlayer && (e.Uuid >> 16) == (uuid >> 16)) return e.Uuid;
        return uuid;
    }

    private bool PnHoleEnt(McEnt e, out long own)
    {
        own = 0;
        if (e.IsPlayer || e.MonsterId != PolarNight.HoleBase) return false;
        if (_pn.IsHole(e.Uuid)) return true;
        if (!_pnNewHoles.Contains(e.Uuid)) return false;
        EnsureRecBoxes();                                    // Recorder.Ents.cs: the summoner attr keys
        if (GetEntity(e.Uuid) is { } obj) own = RecOwnerOf(obj);
        return true;
    }

    private bool PnIsTank(long uuid, long local)
    {
        try
        {
            var id = new EntityId(uuid);
            if (_services.CombatSpec.TryGetTalentSpec(id, out int spec)) return PolarNight.IsTankClass(spec / 10000);
            if (local != 0 && (uuid >> 16) == (local >> 16) && _services.PlayerState.Profession is > 0 and var mine)
                return PolarNight.IsTankClass(mine);
            var members = _services.PartyRoster.Members;
            for (int i = 0; i < members.Count; i++)
                if (members[i].CharId == (uuid >> 16) && members[i].Profession > 0) return PolarNight.IsTankClass(members[i].Profession);
            return PolarNight.IsTankClass(_services.CombatSpec.GetSubProfession(id) / 10000);
        }
        catch { return false; }
    }
}
