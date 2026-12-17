using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › NPCs & pets (approved Step 2 prototype; default OFF) ────────────────────────────
//
// Extra slots in the boss & adds actor array (Actors.cs — same GenerateModel spawn, placement, idle / walk / run, deaths,
// HP bar, Hide town keep), flagged RpActor.Npc so they follow THIS chip instead of "Boss & adds", with their own cap
// (RpNpcMax models at once). What they are (Mechanic-Callouts.md "Replay Step 2" / part 1):
//   • players' Resonance / talent summons — recorded as MONSTERS (EEntityType 1) with MonsterTable.DefaultCamp 999; model
//     = MonsterTable.ModelID; they have position samples (they move);
//   • Npc (2) → NpcTable.ModelID, Pet (8) → BattlePetTable.ModelID, VanityPet (23) → PetTable.ModelID — ReplayData.Others:
//     the recorder writes no pos lines for them, so they stand at their spawn position (ReplayEnt.Static).
// SKIPPED (explicit, Rule 12): model 4 ("虚拟体", the invisible virtual body), an empty / collision model (Actors.cs
// RpActSkipModels, ModelDesc "空模型"), no table row / ModelID 0; the arena marker 103202 (camp 999 but not a summon).
// Logged once on load: how many of each kind, how many skipped; per kind the spawn is logged by Actors.cs as usual.
public sealed partial class Plugin
{
    private const int RpNpcMax = 12;                           // NPC / pet / summon models out at once
    private const int RpModelVirtual = 4;                      // ModelTable 4 "虚拟体" — invisible
    private static readonly int[] RpNpcSkipBases = { 103202 }; // arena marker (DefaultCamp 999, not a player summon)
    private static readonly RpTable RpTblNpc = new("Bokura.NpcTableBase"), RpTblBattlePet = new("Bokura.BattlePetTableBase"),
                                    RpTblPet = new("Bokura.PetTableBase");

    private bool _rpNpcs;                                      // IN THE REPLAY "NPCs & pets" (session only, default OFF)
    private int _rpNpcLive, _rpNpcCount;

    private void RpSetNpcs(bool on)
    {
        _rpNpcs = on;
        if (on) return;
        int n = 0;
        foreach (var a in _rpAct) if (a.Npc && a.Model != null) { RpActRelease(a); n++; }
        if (n > 0) _services.Log.Info($"[MechReplay] recycled {n} NPC / pet model(s) (NPCs & pets off)");
    }

    // On load (RpActorsInit): append one slot per showable summon / NPC / pet. Cold (table reads cached per id).
    private void RpNpcsAppend(List<RpActor> list)
    {
        _rpNpcCount = 0;
        if (_rp == null) return;
        int summons = 0, npcs = 0, pets = 0, vanity = 0, skipped = 0;
        var models = new Dictionary<(int, int), int>();        // (entity type, base) → model id (0 = skipped)
        foreach (var e in _rp.Ents)
        {
            if (!e.IsMonster || e.T.Length == 0 || e.Base == 0) continue;
            if (RpTblMon.Row(e.Base) == null || RpTblMon.Int(e.Base, "DefaultCamp") != RpCampPlayerSummon) continue;
            if (Array.IndexOf(RpNpcSkipBases, e.Base) >= 0) { skipped++; continue; }
            int m = RpNpcModel(models, 1, e.Base, RpTblMon, "ModelID");
            if (m == 0) { skipped++; continue; }
            list.Add(RpNpcSlot(e, m)); summons++;
        }
        foreach (var e in _rp.Others)
        {
            int type = e.EntType;
            var tbl = type == 2 ? RpTblNpc : type == 8 ? RpTblBattlePet : type == 23 ? RpTblPet : null;
            if (tbl == null) continue;                         // ground zones (14): Fields.cs
            int m = e.Base > 0 ? RpNpcModel(models, type, e.Base, tbl, "ModelID") : 0;
            if (m == 0) { skipped++; continue; }
            list.Add(RpNpcSlot(e, m));
            if (type == 2) npcs++; else if (type == 8) pets++; else vanity++;
        }
        _rpNpcCount = summons + npcs + pets + vanity;
        if (_rpNpcCount + skipped > 0)
            _services.Log.Info($"[MechReplay] NPCs & pets: {_rpNpcCount} shown ({summons} player summon(s), {npcs} NPC(s), {pets} pet(s), " +
                               $"{vanity} vanity pet(s)) over {models.Count} kind(s), {skipped} skipped (model 4 / empty / no model)");
    }

    private RpActor RpNpcSlot(ReplayEnt e, int model)
    {
        float scale = RpTblModel.Float(model, "ModelScale");
        return new RpActor { Ent = e, ModelId = model, Scale = scale > 0f ? scale : 1f, Npc = true, Name = "" };
    }

    // The model of one (type, base), 0 = not shown. Cached per kind.
    private static int RpNpcModel(Dictionary<(int, int), int> cache, int type, int baseId, RpTable tbl, string col)
    {
        if (cache.TryGetValue((type, baseId), out int m)) return m;
        m = tbl.Int(baseId, col);
        if (!RpModelShowable(m)) m = 0;
        cache[(type, baseId)] = m;
        return m;
    }

    /// <summary>A real, visible model: not 0 / 4 (虚拟体), not an empty / collision model, has a ModelTable row.</summary>
    private static bool RpModelShowable(int model)
    {
        if (model <= 0 || model == RpModelVirtual || Array.IndexOf(RpActSkipModels, model) >= 0 || RpTblModel.Row(model) == null) return false;
        return !RpTblModel.Str(model, "ModelDesc").Contains(RpEmptyModelTag, StringComparison.Ordinal);
    }
}
