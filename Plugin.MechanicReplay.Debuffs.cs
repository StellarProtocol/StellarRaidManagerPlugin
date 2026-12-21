using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Debuff effects: the game's own buff effects on the replay characters ───────────
//
// A recorded buff (ReplayData.Debuffs — MechReplayLoader.Events.cs: SOURCE a monster, never a dummy = a player's skill
// object; target a player / monster; the rune ring buffs excluded because Runes.cs plays them) whose show_data has world
// effects plays those effects on the matching replay model for its recorded time, the same way Runes.cs plays the glyphs:
// ZEffectManager.AddWeaponEffect(model, Default, path, attach, 0, EBody, offset, rot, isVisible true, 0) (Runes.cs
// _rpFxAddAt) → uid, RemoveEffect(uid).
// The effect list per buff id comes from the game at runtime (Debuffs.Show.cs: ZBattleDataMgr.TryGetShowDataCore(id,
// EBuff) → ZShowDataCore.TryGetShowDataList(0, EEffect) → EffectData fxpath / attach / Share.offset·rotate·scale), resolved
// once per id (hit or miss cached, logged once). The recorder's buff_fx ids are NOT used: they are PlayEffect / customize
// payload values (0 / 1 in the 12-16 file), not effect paths.
// Filter (explicit, Rule 12): the source must be a RECORDED monster (not a dummy) that is not a player summon (MonsterTable
// DefaultCamp 999, as Actors.cs); the target must be a replay character we hold (a player summon slot or a boss / add slot).
// Players' own buffs and hidden "counter" buffs without effects show nothing; no icons (user decision).
// Lifetime: state-based at 10 Hz — every effect whose record covers the replay time and whose model is out is kept,
// everything else is removed (a seek / scrub out of the range, the chip OFF, the model gone or replaced). Removed BEFORE a
// model is recycled (RpDbDropModel from Actors.cs / Players.cs) and on Unload / window close / scene change / Developer Mode
// off / dispose (UnloadReplay → RpDebuffsClear). Hide town keeps them drawn (Map.Town.Keep.cs RpDebuffsKeepMark).
// Caps: RpDbMax effects at once, RpDbPerTick new spawns and RpDbResolvePerTick show-data resolutions per tick. Link-line
// buffs (829438 — show data is a LineRendererData, no effect, so they never take a slot here) are drawn by Links.cs from
// its own pool under this same chip; buff MATERIALS (the golden Phantoms) by Debuffs.Material.cs from this same tick.
// Performance (§7): the tick walks the kept record indices (sorted by start, stops at the first one in the future) with int
// compares; the live set is a fixed array; spawns go through delegates bound once; nothing allocates per tick.
public sealed partial class Plugin
{
    private const int RpDbMax = 32, RpDbPerTick = 4, RpDbResolvePerTick = 4;

    private struct RpDbLive { public int Rec, Fx; public long Uid; public object? Model; public bool Seen, Dm; }   // Dm: Rec indexes _rpDmRec (Dummies.cs)
    private readonly RpDbLive[] _rpDbLive = new RpDbLive[RpDbMax];
    private int _rpDbCount;
    private int[] _rpDbRec = Array.Empty<int>();             // kept indices into _rp.Debuffs (start order)
    private int[] _rpDbWho = Array.Empty<int>();             // ≥ 0: _rpPl slot; < 0: _rpAct slot −(i + 1)
    private bool _rpDbCapLogged;

    // On load (OnReplayLoaded, AFTER RpPlayersInit / RpActorsInit — it maps onto their slots). Cold.
    private void RpDebuffsInit()
    {
        RpDebuffsClear();
        _rpDbRec = Array.Empty<int>(); _rpDbWho = Array.Empty<int>();
        if (_rp == null || _rp.Debuffs.Length == 0) return;
        var who = new Dictionary<long, int>();
        for (int i = 0; i < _rpPl.Length; i++) who[_rpPl[i].Ent.Uuid] = i;
        for (int i = 0; i < _rpAct.Length; i++) who[_rpAct[i].Ent.Uuid] = -(i + 1);
        var srcOk = new Dictionary<long, bool>();
        var rec = new List<int>(); var on = new List<int>();
        int noSource = 0, noTarget = 0, onDummies = 0;
        var all = _rp.Debuffs;
        for (int i = 0; i < all.Length; i++)
        {
            if (((all[i].Target >> 6) & 31) == 11) { onDummies++; continue; }   // Dummies.cs (Mechanic objects)
            if (!who.TryGetValue(all[i].Target, out int w)) { noTarget++; continue; }
            long f = all[i].Fire;
            if (!srcOk.TryGetValue(f, out bool ok)) srcOk[f] = ok = RpDbSourceOk(f);
            if (!ok) { noSource++; continue; }
            rec.Add(i); on.Add(w);
        }
        _rpDbRec = rec.ToArray(); _rpDbWho = on.ToArray();
        _services.Log.Info($"[MechReplay] debuff effects: {_rpDbRec.Length} of {all.Length} monster-sourced buff(s) kept " +
                           $"({noTarget} on characters not shown, {noSource} from player summons / unrecorded sources, " +
                           $"{onDummies} on dummies → mechanic dummies)");
    }

    // A mechanic source: a recorded monster that is not a player Resonance / talent summon (DefaultCamp 999 — expected to
    // drop e.g. the bard heals 55302 / 55304 whose fire uuids are monsters in the 12-16 file).
    private bool RpDbSourceOk(long fire)
    {
        var e = _rp?.Ent(fire);
        if (e == null || !e.IsMonster) return false;
        return e.Base == 0 || RpTblMon.Int(e.Base, "DefaultCamp") != RpCampPlayerSummon;
    }

    /// <summary>Removes every debuff effect (Unload and everything that ends the replay; the chip OFF).</summary>
    private void RpDebuffsClear()
    {
        RpDbMatClear();                                            // Debuffs.Material.cs: models back to their own material
        if (_rpDbCount == 0) return;
        var mgr = _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
        for (int i = 0; i < _rpDbCount; i++) RpDbRemove(mgr, _rpDbLive[i].Uid);
        Array.Clear(_rpDbLive);
        _rpDbCount = 0;
    }

    private void RpSetDebuffs(bool on)
    {
        _rpDebuffs = on;
        if (!on) RpDebuffsClear();
    }

    /// <summary>A model is about to be recycled / released: its effects go first (Actors.cs / Players.cs).</summary>
    private void RpDbDropModel(object? model)
    {
        if (model == null) return;
        RpDbMatDropModel(model);                                   // Debuffs.Material.cs: reset before it is pooled
        if (_rpDbCount == 0) return;
        var mgr = _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
        for (int i = _rpDbCount - 1; i >= 0; i--)
            if (ReferenceEquals(_rpDbLive[i].Model, model)) { RpDbRemove(mgr, _rpDbLive[i].Uid); RpDbRemoveAt(i); }
    }

    // ── 10 Hz (ReplayTick, after the players / actors) ───────────────────────────────────────────────────────────
    private void RpDebuffsTick()
    {
        // Two sources share this pool + its caps: the "Debuff effects" chip (players / boss / adds) and the "Mechanic objects"
        // chip's mechanic dummies (Dummies.cs), whose pass runs FIRST and may evict a debuff effect when the cap is full.
        bool db = _rpDebuffs && _rpDbRec.Length > 0, dm = _rpObjects && _rpDmRec.Length > 0;
        if (_rp == null || (!db && !dm) || !_rpHasAnchor || !_devMode) { RpDebuffsClear(); return; }
        if (_rpDebuffs) RpDbMatTick();                             // Debuffs.Material.cs: buff materials (no effect API needed)
        else RpDbMatClear();
        if (!RpFxBind() || _rpFxAddAt == null) return;
        for (int i = 0; i < _rpDbCount; i++) _rpDbLive[i].Seen = false;
        int t = (int)_rpT, spawned = 0, resolved = 0;
        object? mgr = null;
        if (dm && !RpDmFxPass(t, ref spawned, ref resolved, ref mgr)) return;   // Dummies.cs
        var recs = _rp.Debuffs;
        for (int k = 0; db && k < _rpDbRec.Length; k++)
        {
            ref readonly var r = ref recs[_rpDbRec[k]];
            if (r.Start > t) break;                                // start order: the rest lies in the future
            if (t >= r.End) continue;
            if (!_rpDbDefs.TryGetValue(r.Id, out var defs))
            {
                if (resolved >= RpDbResolvePerTick) continue;      // next tick
                defs = RpDbResolve(r.Id);                          // Debuffs.Show.cs (cold, cached, logged once)
                resolved++;
            }
            if (defs.Length == 0) continue;
            object? model = RpDbModel(_rpDbWho[k]);
            if (model == null) continue;
            for (int f = 0; f < defs.Length; f++)
            {
                int at = RpDbFind(k, f, false);
                if (at >= 0 && ReferenceEquals(_rpDbLive[at].Model, model)) { _rpDbLive[at].Seen = true; continue; }
                if (at >= 0) continue;                             // the model was replaced: the sweep below removes it
                if (spawned >= RpDbPerTick) continue;
                if (_rpDbCount >= RpDbMax)
                {
                    if (!_rpDbCapLogged) { _rpDbCapLogged = true; _services.Log.Info($"[MechReplay] debuff effects: {RpDbMax} at once — the rest wait"); }
                    continue;
                }
                mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!);
                if (mgr == null) return;
                long uid = RpDbSpawn(mgr, model, defs[f], r.Id, k, false);
                spawned++;
                if (uid == 0) continue;
                _rpDbLive[_rpDbCount++] = new RpDbLive { Rec = k, Fx = f, Uid = uid, Model = model, Seen = true };
            }
        }
        for (int i = _rpDbCount - 1; i >= 0; i--)
        {
            if (_rpDbLive[i].Seen) continue;
            mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!);
            RpDbRemove(mgr, _rpDbLive[i].Uid);
            RpDbRemoveAt(i);
        }
    }

    private int RpDbFind(int rec, int fx, bool dm)
    {
        for (int i = 0; i < _rpDbCount; i++) if (_rpDbLive[i].Rec == rec && _rpDbLive[i].Fx == fx && _rpDbLive[i].Dm == dm) return i;
        return -1;
    }

    // Cap full and a mechanic dummy needs a slot: drop one player / boss / add debuff effect (mechanics win). False = none.
    private bool RpDbEvictForDummy(ref object? mgr)
    {
        for (int i = _rpDbCount - 1; i >= 0; i--)
        {
            if (_rpDbLive[i].Dm) continue;
            mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!);
            RpDbRemove(mgr, _rpDbLive[i].Uid);
            RpDbRemoveAt(i);
            return true;
        }
        return false;
    }

    private void RpDbRemoveAt(int i)
    {
        _rpDbLive[i] = _rpDbLive[--_rpDbCount];
        _rpDbLive[_rpDbCount] = default;
    }

    // The model of a replay character while it is out and placed, else null.
    private object? RpDbModel(int who)
    {
        if (who >= 0)
        {
            if (who >= _rpPl.Length) return null;
            var p = _rpPl[who];
            var h = p.H;
            return h != null && p.Placed && h.State == SummonState.Ready ? h.Model : null;
        }
        int a = -who - 1;
        if (a >= _rpAct.Length) return null;
        var act = _rpAct[a];
        return act.Model != null && act.Placed ? act.Model : null;
    }

    private long RpDbSpawn(object mgr, object model, RpDbFx d, int buffId, int rec, bool dm)
    {
        long uid = 0;
        try { uid = RpFxAddGuarded(mgr, model, d.Path, d.Point, d.Off, d.Rot, dm ? "mechanic dummy" : "debuff", out _); }   // FxGuard.cs
        catch (Exception ex)
        {
            if (_rpDbFailLogged.Add(buffId)) _services.Log.Warning($"[MechReplay] debuff {buffId}: AddWeaponEffect '{d.Path}' failed: {ex.InnerException?.Message ?? ex.Message}");
            return 0;
        }
        if (uid == 0) return 0;
        if (d.Scaled)
        {
            try { _rpFxSetScale!(mgr, uid, d.Scale); }              // show_data scale (also pins OffsetModel = None, Runes.cs)
            catch { }
        }
        if (_rpDbSpawnLogged.Add(buffId))
            _services.Log.Info($"[MechReplay] debuff {buffId}: first effect '{d.Path}' at '{d.Point}' (uid {uid}, on {(dm ? RpDmName(rec) : RpDbWhoName(rec))})");
        return uid;
    }

    private string RpDbWhoName(int rec)
    {
        int w = _rpDbWho[rec];
        if (w >= 0) return w < _rpPl.Length ? _rpPl[w].Ent.Name : "?";
        int a = -w - 1;
        return a < _rpAct.Length ? (_rpAct[a].Name.Length > 0 ? _rpAct[a].Name : "monster " + _rpAct[a].Ent.Base) : "?";
    }

    private void RpDbRemove(object? mgr, long uid)
    {
        if (uid == 0) return;
        RpKeepForgetFx(uid);                                       // Map.Town.Keep.cs: layers back before it is pooled
        try { if (mgr != null) _rpFxRemove!(mgr, uid); }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] debuff RemoveEffect failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // Hide town (Map.Town.Keep.cs): our debuff effects stay on the drawn layer.
    private void RpDebuffsKeepMark(long now)
    {
        for (int i = 0; i < _rpDbCount; i++) RpKeepMark(null, _rpDbLive[i].Uid, "debuff", now);
    }
}
