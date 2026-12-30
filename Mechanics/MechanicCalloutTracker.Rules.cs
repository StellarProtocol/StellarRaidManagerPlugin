using System;
using System.Collections.Generic;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// Per-scene rules that need more than "buff on a player ⇒ label": buffs on MONSTER entities and buff casters
// (FireUuid). Ported from resonance-logs-cn src/routes/minimap-overlay/scenes/<scene>/mechanics.ts; labels are its
// en-US strings, colours its colorSlot numbers, keys its row keys (prefixed per scene). Minimap-only output
// (regions, entity colour rings) has no text form and is dropped. Rules read the poll's snapshot (_ents/_buffs) and
// write through Upsert/AddTarget. Group order: table groups use 0..N, rule groups 100+.
internal sealed partial class MechanicCalloutTracker
{
    private void ApplyRules(SceneDef def)
    {
        switch (def.Kind)
        {
            case SceneKind.CursedTomb:     TombTowerRows(); TombChargeCloneRows(); break;
            case SceneKind.GiantTower:     GiantPortalRow(); GiantGravityRows(); break;
            case SceneKind.Tina:           TinaWudiRows(); TinaPizzaRows(); break;
            case SceneKind.Raid:
                if (!RaidRingGate(def)) { RaidPresetReturnRows(); RaidPhaseMappingRows(); }
                else { _raidPresetRegions.Clear(); _phaseDanger.Clear(); ClearLocalDanger(); }
                RaidPinballCastRows(); RaidPinballBallRows(); RaidRingRows(); RaidAimLineRows(); RaidSpinFanRows();
                break;
            case SceneKind.SeaReef:        ReefMatrixCalloutRows(); ReefWaveRows(); ReefPizzaRows(); break;
            case SceneKind.WastelandCourt: WastelandBuffRows(); break;
            case SceneKind.MirrorJudgment: MirrorJudgmentRows(); break;   // Rules.Mirror*.cs
            case SceneKind.Moonveil:       MoonveilRows(); break;         // Rules.Moonveil*.cs
            case SceneKind.Twilight:       TwilightRows(); break;         // Rules.Twilight*.cs
            case SceneKind.CavernZero:     CavernRows(); break;           // MechanicCalloutTracker.Cavern.cs
        }
    }

    // ── Cursed Tomb: blue tower activating (addTowerRows) ────────────────────────────────────────────────────
    // A tower monster with neither the gold (884103) nor blue (884102) "complete" buff is ACTIVATING; 40 s countdown.
    // Towers PERSIST all fight (audit: same class as the pinball ball), so entity first-seen is the wrong start — it
    // is long past by the 2nd activation and never re-arms. Start, per tower, best first:
    //   "buff-create" — its earliest activating buff's (884101/884106/884122) server create, converted ONCE
    //                   (StableTickFromServer — a per-scan conversion jitters and re-fires the occurrence);
    //   "transition"  — the tick we saw it go complete → not complete (a new activation without a buff);
    //   "first-seen"  — last resort (fight start); it now simply expires and hides (Expiry.cs), never sits at 0.0 s.
    private static readonly HashSet<int> TombTowers = new() { 33904, 33905 };
    private static readonly HashSet<int> TombTowerActivating = new() { 884101, 884106, 884122 };
    private readonly Dictionary<long, long> _towerSince = new();     // tower uuid → tick it LEFT the complete state
    private readonly Dictionary<long, bool> _towerComplete = new();  // tower uuid → complete at the last pass

    private void TombTowerRows()
    {
        long start = 0, now = Environment.TickCount64;
        foreach (var e in _ents.Values)
        {
            if (!TombTowers.Contains(e.MonsterId)) continue;
            bool complete = HasBuff(e.Uuid, 884103) || HasBuff(e.Uuid, 884102);   // gold / blue complete
            if (_towerComplete.TryGetValue(e.Uuid, out bool was) && was && !complete) _towerSince[e.Uuid] = now;
            _towerComplete[e.Uuid] = complete;
            if (complete) continue;
            long t = 0;
            foreach (var b in _buffs)
            {
                if (b.Target != e.Uuid || !TombTowerActivating.Contains(b.BaseId)) continue;
                long bt = StableTickFromServer(b.Create);
                if (bt > 0 && (t == 0 || bt < t)) t = bt;
            }
            if (t == 0 && _towerSince.TryGetValue(e.Uuid, out long since)) t = since;   // "transition"
            if (t == 0) t = e.FirstSeenTick;                                              // "first-seen"
            if (start == 0 || t > start) start = t;    // the NEWEST activation is the live one
        }
        if (start > 0) Upsert("tomb:tower:activating", "Blue Tower", "Blue Tower Activating", MechanicCalloutData.BlueSlot, 100, 0, 40_000, start);
    }

    // ── Raid: pinball cast (addPinballRows, buff half) — 829314 on any entity (usually the boss), no targets ─
    private void RaidPinballCastRows()
    {
        foreach (var b in _buffs)
            if (b.BaseId == 829314)
                Upsert("raid:pinball:cast", "Pinball", "Pinball Cast", 5, 100, b.Create, b.Dur);
    }

    // ── Sea-Ringed Reef: matrix callout (buildMatrixMechanicView) ────────────────────────────────────────────
    // 522602 on a player, cast BY a matrix monster (4639) — the row takes the colour of that matrix's rune buff
    // (883707-883710 = A/B/C/D on the matrix itself), one row per (source matrix, colour).
    private static readonly Dictionary<int, int> ReefRuneColor = new()
    { [883707] = 1, [883708] = 7, [883709] = 6, [883710] = 0 };   // B stays brown 7: it tints the TARGET PLAYER (row + beam)

    private void ReefMatrixCalloutRows()
    {
        foreach (var b in _buffs)
        {
            if (b.BaseId != 522602) continue;
            var src = Ent(b.Fire);
            int color = 0;
            if (src != null && src.MonsterId == 4639)
                foreach (var r in _buffs)
                    if (r.Target == src.Uuid && ReefRuneColor.TryGetValue(r.BaseId, out int c)) { color = c; break; }
            var a = Upsert($"reef:matrix:{src?.Uuid ?? 0}:{color}", "Nabo Matrix Callout", "Mechanism Callout",
                           color, 100, b.Create, b.Dur);
            AddTarget(a, b.Target);
        }
    }

    // ── Wasteland Court ──────────────────────────────────────────────────────────────────────────────────────
    // Every row is the approved Barren Courtyard module now (mechanics 1–7, MechanicCalloutTracker.Barren.cs): the CN-port
    // Shadow of Heluga phase / energy-orb tracking / near-far chain rows were replaced by its Hruga's Shadow and Near/Far rules.
    private void WastelandBuffRows() => BarrenRows();

    // ── Team helpers ─────────────────────────────────────────────────────────────────────────────────────────
    // Upstream "local or teammate": the local player plus PartyRoster members (by roleId) among the scanned players.
    private bool IsTeam(long uuid)
    {
        long local = _services.CombatSnapshot.LocalEntityId.Value;
        if (local != 0 && (uuid == local || (uuid >> 16) == (local >> 16))) return true;
        try
        {
            var members = _services.PartyRoster?.Members;
            if (members != null)
                foreach (var m in members) if (m.CharId == (uuid >> 16)) return true;
        }
        catch { }
        return false;
    }
}
