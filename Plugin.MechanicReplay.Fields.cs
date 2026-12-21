using System;
using Stellar.Abstractions.Services;
using System.Collections.Generic;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — ground zones (EEntityType 14 Field) under IN THE REPLAY › "Mechanic objects" (approved Step 2) ─────
//
// Fields are recorded as a spawn "p" + despawn only (ReplayData.Others, a Static single sample, MechReplayLoader.Vitals.cs).
// Their look comes from Bokura.FieldTableBase (dump.cs 795393) by the entity's config id:
//   • ModelId — when it is a real visible model (Npcs.cs RpModelShowable) we spawn it (GenerateModel, like the actors);
//     otherwise (0 / 4 "虚拟体" / empty) an invisible model-4 host carries the effects (INFERRED: model 4 loads and
//     AddWeaponEffect mounts on its "root_point" like on any model — check the log);
//   • the effects — SkillId's show data (ZBattleDataMgr.TryGetShowDataCore(effect id, ESkill), Debuffs.Show.cs
//     RpDbEffectsOf; SkillId is a SkillTable id, e.g. 100503, so it goes through SkillEffectId.cs RpSkEffectId first)
//     + BirthEffect; BeHitEffect only when nothing else was found (it is the hit reaction, not the zone).
//     ≤ RpFldFx per zone, dedup by path + point. Same ZEffectManager.AddWeaponEffect helper as the debuffs (_rpFxAddAt).
// Placed at the recorded spawn position / yaw (shared transform: RpAnchorEff + (recorded − _rpCentre)); everything goes on
// despawn, seek out of its life, the chip off, Unload. A zone with neither a real model nor an effect is not shown.
// Show data is resolved lazily on the first spawn of a kind (the game may only load it with the encounter), cached per kind
// (misses too), logged once per kind. Performance (§7): 10 Hz, ≤ RpFldPerTick spawns per tick, ≤ RpFldMax out at once.
public sealed partial class Plugin
{
    private const int RpFldMax = 12, RpFldPerTick = 2, RpFldFx = 3;
    private const long RpFldRetryMs = 15_000;

    private sealed class RpFldKind { public int ModelId; public bool Real; public RpDbFx[] Fx = RpDbNone; public string Name = ""; }
    private sealed class RpField
    {
        public ReplayEnt Ent = null!;
        public object? Model;
        public bool Placed;
        public long Born, RetryAt;
        public readonly long[] Fx = new long[RpFldFx];
    }
    private RpField[] _rpFld = Array.Empty<RpField>();
    private readonly Dictionary<int, RpFldKind?> _rpFldKinds = new();   // FieldTable id → look (null = not shown)
    private int _rpFldLive;

    private void RpFieldsInit()
    {
        RpFieldsClear();
        _rpFldKinds.Clear();
        if (_rp == null) return;
        var list = new List<RpField>();
        foreach (var e in _rp.Others) if (e.EntType == 14 && e.Base > 0) list.Add(new RpField { Ent = e });
        _rpFld = list.ToArray();
        if (_rpFld.Length > 0) _services.Log.Info($"[MechReplay] ground zones: {_rpFld.Length} recorded (shown under Mechanic objects)");
    }

    /// <summary>Every zone model + effect off (Unload, chip off, anchor lost). Slots are kept.</summary>
    private void RpFieldsClear()
    {
        if (_rpFldLive == 0) return;
        var mgr = _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
        foreach (var f in _rpFld) if (f.Model != null) RpFldRelease(f, mgr);
        _rpFldLive = 0;
    }

    private void RpFldRelease(RpField f, object? mgr)
    {
        for (int k = 0; k < f.Fx.Length; k++)
        {
            long uid = f.Fx[k];
            if (uid == 0) continue;
            f.Fx[k] = 0;
            RpKeepForgetFx(uid);                               // Map.Town.Keep.cs: layers back before it is pooled
            try { if (mgr != null) _rpFxRemove!(mgr, uid); } catch { }
        }
        if (f.Model != null) RpRecycle(f.Model);
        f.Model = null; f.Placed = false;
        _rpFldLive = Math.Max(0, _rpFldLive - 1);
    }

    // ── 10 Hz (ReplayTick) ──────────────────────────────────────────────────────────────────────────────────────────
    private void RpFieldsTick()
    {
        if (_rpFld.Length == 0) return;
        if (_rp == null || !_rpObjects || !_rpHasAnchor || !_devMode || !RpBind() || !RpFxBind()) { RpFieldsClear(); return; }
        int t = (int)_rpT, spawned = 0;
        long now = Environment.TickCount64;
        object? mgr = null;
        foreach (var f in _rpFld)
        {
            var e = f.Ent;
            bool present = t >= e.SpawnT && t < e.DespawnT;
            if (!present)
            {
                if (f.Model != null) { mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!); RpFldRelease(f, mgr); }
                continue;
            }
            if (f.Model == null)
            {
                if (spawned >= RpFldPerTick || _rpFldLive >= RpFldMax || now < f.RetryAt) continue;
                spawned++;
                var kind = RpFldKindOf(e.Base);
                if (kind == null) { f.RetryAt = long.MaxValue; continue; }
                f.Model = RpGenerate(kind.Real ? kind.ModelId : RpModelVirtual);
                if (f.Model == null) { f.RetryAt = now + RpFldRetryMs; continue; }
                f.Born = now; f.Placed = false; _rpFldLive++;
                continue;
            }
            if (f.Placed) continue;
            mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!);
            RpFldPlace(f, mgr, now);
        }
    }

    private void RpFldPlace(RpField f, object? mgr, long now)
    {
        bool loaded;
        try { loaded = _rpLoaded!(f.Model!); } catch { loaded = false; }
        if (!loaded)
        {
            if (now - f.Born <= RpLoadTimeoutMs) return;
            _services.Log.Warning($"[MechReplay] ground zone {f.Ent.Base}: host model did not load");
            RpFldRelease(f, mgr);
            f.RetryAt = now + RpFldRetryMs;
            return;
        }
        var kind = _rpFldKinds[f.Ent.Base]!;
        try
        {
            if (kind.Real) RpShow(f.Model!);
            f.Ent.TrySample(f.Ent.SpawnT, out float x, out float y, out float z, out float yaw);
            _rpSetPos!(f.Model!, RpAnchorEff + (new Vector3(x, y, z) - _rpCentre));
            _rpSetRot!(f.Model!, Quaternion.Euler(0f, float.IsNaN(yaw) ? 0f : yaw, 0f));
            f.Placed = true;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechReplay] ground zone {f.Ent.Base} place failed: {ex.Message}");
            RpFldRelease(f, mgr);
            f.RetryAt = now + RpFldRetryMs;
            return;
        }
        if (mgr == null) return;
        for (int k = 0; k < kind.Fx.Length && k < f.Fx.Length; k++)
        {
            var d = kind.Fx[k];
            try { f.Fx[k] = RpFxAddGuarded(mgr, f.Model!, d.Path, d.Point, d.Off, d.Rot, "ground zone", out _); }   // FxGuard.cs
            catch (Exception ex) { _services.Log.Warning($"[MechReplay] ground zone {f.Ent.Base}: AddWeaponEffect '{d.Path}' failed: {ex.InnerException?.Message ?? ex.Message}"); continue; }
            if (f.Fx[k] != 0 && d.Scaled) { try { _rpFxSetScale!(mgr, f.Fx[k], d.Scale); } catch { } }
        }
    }

    // The look of one FieldTable id (lazy, cached incl. misses, logged once).
    private RpFldKind? RpFldKindOf(int id)
    {
        if (_rpFldKinds.TryGetValue(id, out var k)) return k;
        k = null;
        string why;
        try
        {
            if (RpTblField.Row(id) == null) why = "no FieldTable row";
            else
            {
                int model = RpTblField.Int(id, "ModelId");
                bool real = RpModelShowable(model);
                var found = new List<RpDbFx>();
                long skill = RpTblField.Long(id, "SkillId");
                int eff = skill > 0 && skill <= int.MaxValue ? RpSkEffectId((int)skill) : 0;   // show data = effect id
                string sk = eff > 0 ? RpFldSkillFx(eff, found) : "no skill";
                RpFldAddPath(found, RpTblField.Str(id, "BirthEffect"));
                if (found.Count == 0) RpFldAddPath(found, RpTblField.Str(id, "BeHitEffect"));
                var keep = new List<RpDbFx>(RpFldFx);
                foreach (var d in found)
                {
                    if (keep.Count >= RpFldFx) break;
                    if (!keep.Exists(x => x.Path == d.Path && x.Point == d.Point)) keep.Add(d);
                }
                string name = RpTblField.Str(id, "Name");
                if (real || keep.Count > 0) k = new RpFldKind { ModelId = model, Real = real, Fx = keep.ToArray(), Name = name };
                why = $"'{name}' model {model} ({(real ? "shown" : "invisible host 4")}), skill {skill} (effect {eff}, {sk}), " +
                      $"{keep.Count} effect(s){(keep.Count > 0 ? ": " + string.Join(", ", keep.ConvertAll(d => d.Path + " @" + d.Point)) : "")}";
                if (k == null) why += " → nothing to show";
            }
        }
        catch (Exception ex) { why = "error " + (ex.InnerException?.Message ?? ex.Message); }
        _rpFldKinds[id] = k;
        _services.Log.Info($"[MechReplay] ground zone {id}: {why}");
        return k;
    }

    // The skill's show-data effects (ESkill = 0, keyed by the SkillEffectId — pass the effect id, never the skill id), via
    // the debuff reader. Returns a word for the log.
    private string RpFldSkillFx(long effectId, List<RpDbFx> found)
    {
        if (!RpDbBind() || _rpDbTryShow == null || _rpDbEBuff == null) return "show data API not found";
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) return "ZBattleDataMgr unavailable";
        var args = new object?[] { effectId, Enum.ToObject(_rpDbEBuff.GetType(), 0), null };   // EBattleDataType.ESkill
        if (_rpDbTryShow.Invoke(mgr, args) is not true || args[2] is not { } core) return "no show data loaded";
        int before = found.Count;
        RpDbEffectsOf(core, found);                            // Debuffs.Show.cs
        return $"{found.Count - before} show-data effect(s)";
    }

    private static void RpFldAddPath(List<RpDbFx> found, string path)
    {
        if (!string.IsNullOrEmpty(path)) found.Add(new RpDbFx { Path = path });
    }

    // Hide town (Map.Town.Keep.cs): zone models + their effects stay on the drawn layer.
    private void RpFieldsKeepMark(long now)
    {
        foreach (var f in _rpFld)
        {
            if (f.Model == null) continue;
            RpKeepMark(f.Model, 0, "zone", now);
            for (int k = 0; k < f.Fx.Length; k++) if (f.Fx[k] != 0) RpKeepMark(null, f.Fx[k], "zone", now);
        }
    }
}
