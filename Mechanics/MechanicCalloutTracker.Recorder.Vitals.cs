using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Mechanic Recorder — HP / shield and revives, on its own 250 ms tick (= the "≤ 4 per second per entity" cap, one write per
// tick at most, only when hp / max / shield changed). Source: the framework's wire vitals mirror
// (ICombatLookup.GetVitals: AttrHp 11310 / AttrMaxHp 11320 / AttrShieldList 60050 summed — every AOI entity), a keyed
// dictionary read per entity: no game object is touched here, so there is no reflection at all and no risk of calling
// into an entity that left between two 200 ms recorder ticks. An entity the wire never reported HP for writes nothing.
//   Mech   — bosses only (MonsterTable IsBoss): phase timing.
//   Replay — players and monsters (boss, adds, summons). Dummies / bullets have no meaningful HP.
// Also drives revive {u} (a dead-latched entity whose HP is back above 0, both modes — players only in practice) and the
// HP-0 death fallback (by "hp") for an entity whose death the combat stream didn't report.
internal sealed partial class MechanicCalloutTracker
{
    private const int VitalsMs = 250;

    private void RecVitalsTick()
    {
        if (_rec == null || _recEnts.Count == 0) return;
        if (_services.ClientState.Phase != GamePhase.World || (_services.ClientState.UiState & GameUIState.Loading) != 0) return;
        try
        {
            bool replay = _recReplay;
            var lookup = _services.CombatLookup;
            foreach (var kv in _recEnts)                   // fields only change — no add/remove while enumerating
            {
                var re = kv.Value;
                if (re.Skip) continue;
                bool isPlayer = re.Type == EntChar, isMonster = re.Type == EntMonster;
                bool wantHp = replay ? isPlayer || isMonster : isMonster && re.IsBoss;
                if (!wantHp && !re.Dead && !isPlayer) continue;   // players: the death fallback / revive in both modes
                var v = lookup.GetVitals(new EntityId(kv.Key));
                if (!v.HasHpObservation) continue;
                long hp = v.Hp, max = v.MaxHp, sh = v.Shield;
                if (re.Dead && hp > 0)
                {
                    re.Dead = false;
                    var r = Item(RecKind.Revive); r.U = kv.Key; Put(r);
                }
                else if (!re.Dead && hp <= 0 && max > 0 && !v.LeftAoi) RecDeath(kv.Key, 2);
                if (!wantHp || (hp == re.Hp && max == re.Max && sh == re.Sh)) continue;
                re.Hp = hp; re.Max = max; re.Sh = sh;
                var it = Item(RecKind.Hp);
                it.U = kv.Key; it.A = hp; it.B = max; it.C = sh;
                Put(it);
            }
        }
        catch (System.Exception ex) { LogErrOnce("recorder vitals: " + ex.Message); }
    }
}
