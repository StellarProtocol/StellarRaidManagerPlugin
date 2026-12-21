using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — "Hide town" keeps OUR models and their effects drawn ───────────────────────────────────────────
//
// Hide town clears the world layers from the game camera's cullingMask (Map.Town.cs). Anything of ours that sits on one
// of those layers vanishes with the town, so every renderer under each of our objects is moved to the keep layer:
//   • the locally spawned models (mechanic-object rings, World.cs; boss / adds, Actors.cs) — via ModelGoComp.UGo;
//   • the effects we spawn on them (rune glyphs, Runes.cs; debuff effects, Debuffs.cs) — via ZEffectManager.GetEffect(uid)
//     .GetGo(). ⚠️ User-confirmed bug (12-17): with Hide town ON the glyphs were invisible — only the ring models were
//     moved before, and the old note "glyph effects sit on FX (never culled)" was wrong. Where the effect GO actually sits
//     (layer, parent, under the ring or not) is logged once for the first glyph.
//   • our own plain GameObjects (the warning meshes, Warnings.cs) — the GameObject itself (RpKeepMarkGo / RpKeepForgetGo).
// Effects load async and particle children appear later, so each object is RE-CHECKED: every 1 s for its first 10 s,
// then every 2 s (≈1–2 Hz, inside the 400 ms Hide-town check; one GetComponentsInChildren per due object — a dev-tool
// cost, nothing while Hide town is off). A renderer moved again on a later check (the game re-layered it, or it is new)
// is counted and logged (1st, then every 25th).
// Each object keeps its own (GameObject, original layer) record. Restore: Hide town off / every RpTownRestore path
// (RpKeepRestoreAll), and per object right BEFORE we recycle a model or remove an effect (RpKeepForget / RpKeepForgetFx)
// — a pooled GameObject must never go back to the game's pool on our keep layer.
public sealed partial class Plugin
{
    private const long RpKeepFastMs = 1000, RpKeepSlowMs = 2000, RpKeepFastForMs = 10_000;

    private sealed class RpKeepItem
    {
        public object? Model;                                  // a ZModel of ours, or null for an effect
        public long Fx;                                        // effect uid (Model == null)
        public string What = "";                               // static label for the log ("ring", "glyph", "actor")
        public GameObject? Go;
        public long Born, NextAt;
        public int Renderers = -1, Walks;
        public bool Live;
        public readonly List<GameObject> Gos = new();
        public readonly List<byte> Layers = new();
    }
    private readonly List<RpKeepItem> _rpKeep = new();
    private bool _rpKeepFxLogged, _rpKeepGoLogged;            // first effect / first plain GameObject: logged once
    private int _rpKeepRemoves;

    // Inside the 400 ms Hide-town check (and once on hide): collect what is out now, drop what is gone, walk what is due.
    private void RpTownKeepTick(long now)
    {
        for (int i = 0; i < _rpKeep.Count; i++) _rpKeep[i].Live = false;
        for (int i = 0; i < _rpModels.Length; i++) if (_rpModels[i].Model is { } m) RpKeepMark(m, 0, "ring", now);
        RpActorsKeepMark(now);                                 // Actors.cs: boss / adds models
        RpPskKeepMark(now);                                    // PlayerSkills.cs: skill effects on the summons
        RpCfxKeepMark(now);                                    // SkillFx.cs: clip effects on summons / boss / adds
        RpFieldsKeepMark(now);                                 // Fields.cs: ground-zone models + effects
        RpDummiesKeepMark(now);                              // Dummies.cs: mechanic-dummy carriers
        for (int i = 0; i < 3; i++)                            // Runes.cs: glyph effects on the rings
        {
            var ids = _rpFxBase[i];
            for (int k = 0; k < ids.Length; k++) if (ids[k] != 0) RpKeepMark(null, ids[k], "glyph", now);
            if (_rpFxLit[i] != 0) RpKeepMark(null, _rpFxLit[i], "glyph", now);
        }
        RpDebuffsKeepMark(now);                                // Debuffs.cs: buff effects on players / boss / adds
        RpWarningsKeepMark(now);                               // Warnings.cs: our own warning meshes (plain GameObjects)
        RpLinksKeepMark(now);                                  // Links.cs: our link-line beams (plain GameObjects)
        for (int i = _rpKeep.Count - 1; i >= 0; i--)
        {
            var it = _rpKeep[i];
            if (it.Live) continue;
            int back = 0, gone = 0;
            RpTownLayersBack(it.Gos, it.Layers, ref back, ref gone);
            _rpKeep.RemoveAt(i);
        }
        for (int i = 0; i < _rpKeep.Count; i++)
        {
            var it = _rpKeep[i];
            if (now >= it.NextAt) RpKeepWalk(it, now);
        }
    }

    private void RpKeepMark(object? model, long fx, string what, long now)
    {
        for (int i = 0; i < _rpKeep.Count; i++)
        {
            var it = _rpKeep[i];
            if (model != null ? ReferenceEquals(it.Model, model) : it.Model == null && it.Fx == fx) { it.Live = true; return; }
        }
        _rpKeep.Add(new RpKeepItem { Model = model, Fx = fx, What = what, Born = now, NextAt = now, Live = true });
    }

    // A plain GameObject of ours (the warning meshes): Model null, Fx 0, Go preset — identity is the Go itself.
    private void RpKeepMarkGo(GameObject go, string what, long now)
    {
        for (int i = 0; i < _rpKeep.Count; i++)
        {
            var it = _rpKeep[i];
            if (it.Model == null && it.Fx == 0 && ReferenceEquals(it.Go, go)) { it.Live = true; return; }
        }
        _rpKeep.Add(new RpKeepItem { Go = go, What = what, Born = now, NextAt = now, Live = true });
    }

    private void RpKeepWalk(RpKeepItem it, long now)
    {
        it.NextAt = now + (now - it.Born < RpKeepFastForMs ? RpKeepFastMs : RpKeepSlowMs);
        if (it.Go == null)                                     // also true once Unity destroyed it (Unity null)
        {
            it.Go = it.Model != null ? RpTownModelGo(it.Model, out _) : RpFxGoOf(it.Fx);
            if (it.Go == null) return;                         // not there yet (async load): next check
        }
        var go = it.Go;
        var arr = go.GetComponentsInChildren(_rpMapRendererType!, true);
        int moved = 0, layers = 0;
        for (int k = 0; k < arr.Length; k++)
        {
            var c = arr[k];
            if (c == null) continue;
            var g = c.gameObject;
            int l = g.layer;
            layers |= 1 << l;
            if ((_rpTownCullBits & (1 << l)) == 0) continue;
            g.layer = _rpTownKeep;
            moved++;
            if (!RpKeepHas(it.Gos, g)) { it.Gos.Add(g); it.Layers.Add((byte)l); }
        }
        bool first = it.Walks++ == 0;
        if (it.Model == null && it.Fx != 0 && !_rpKeepFxLogged && arr.Length > 0) { _rpKeepFxLogged = true; RpKeepLogFx(it, go, arr.Length, layers, moved); }
        else if (first && (it.Model != null || (it.Fx == 0 && !_rpKeepGoLogged && (_rpKeepGoLogged = true))))
            _services.Log.Info($"[MechMap] hide town: {it.What} model GO layer {go.layer} ({RpTownLayerName(go.layer)}), " +
                               $"{arr.Length} renderer(s) on layers 0x{layers:X8}, {moved} moved to the keep layer");
        else if (!first && moved > 0 && (++_rpKeepRemoves == 1 || _rpKeepRemoves % 25 == 0))
            _services.Log.Info($"[MechMap] hide town: {moved} {it.What} renderer(s) on a culled layer again on re-check " +
                               $"(re-layered by the game or newly spawned) — moved back to the keep layer (#{_rpKeepRemoves})");
        if (moved > 0 || arr.Length != it.Renderers) it.NextAt = now + RpKeepFastMs;
        it.Renderers = arr.Length;
    }

    private static bool RpKeepHas(List<GameObject> gos, GameObject g)
    {
        IntPtr p = g.Pointer;
        for (int i = 0; i < gos.Count; i++) if (gos[i] is Il2CppObjectBase o && o.Pointer == p) return true;
        return false;
    }

    // Once: where the first glyph effect actually lives (the bug's diagnosis — is it under the ring model, which layer?).
    private void RpKeepLogFx(RpKeepItem it, GameObject go, int renderers, int layers, int moved)
    {
        string parent = "none", root = "none";
        bool underRing = false;
        try
        {
            var t = go.transform;
            parent = t.parent != null ? t.parent.gameObject.name : "none (scene root)";
            root = t.root != null ? t.root.gameObject.name : "none";
            for (int i = 0; i < _rpModels.Length && !underRing; i++)
            {
                var m = _rpModels[i].Model;
                var mg = m != null ? RpTownModelGo(m, out _) : null;
                if (mg != null && t.IsChildOf(mg.transform)) underRing = true;
            }
        }
        catch (Exception ex) { parent = "err " + ex.Message; }
        _services.Log.Info($"[MechMap] hide town: first {it.What} effect (uid {it.Fx}) GO \"{go.name}\" layer {go.layer} " +
                           $"({RpTownLayerName(go.layer)}), parent \"{parent}\", root \"{root}\", under a ring model {underRing}; " +
                           $"{renderers} renderer(s) on layers 0x{layers:X8}, {moved} moved to the keep layer {_rpTownKeep}");
    }

    /// <summary>Puts one model's renderers back on their own layers and forgets it — call BEFORE recycling the model.</summary>
    private void RpKeepForget(object model)
    {
        for (int i = _rpKeep.Count - 1; i >= 0; i--)
            if (ReferenceEquals(_rpKeep[i].Model, model)) { RpKeepDrop(i); return; }
    }

    /// <summary>Same for one of our plain GameObjects — call BEFORE destroying it.</summary>
    private void RpKeepForgetGo(GameObject go)
    {
        for (int i = _rpKeep.Count - 1; i >= 0; i--)
            if (_rpKeep[i].Model == null && _rpKeep[i].Fx == 0 && ReferenceEquals(_rpKeep[i].Go, go)) { RpKeepDrop(i); return; }
    }

    /// <summary>Same for one effect — call BEFORE RemoveEffect(uid).</summary>
    private void RpKeepForgetFx(long uid)
    {
        if (uid == 0) return;
        for (int i = _rpKeep.Count - 1; i >= 0; i--)
            if (_rpKeep[i].Model == null && _rpKeep[i].Fx == uid) { RpKeepDrop(i); return; }
    }

    private void RpKeepDrop(int i)
    {
        int back = 0, gone = 0;
        RpTownLayersBack(_rpKeep[i].Gos, _rpKeep[i].Layers, ref back, ref gone);
        _rpKeep.RemoveAt(i);
    }

    // RpTownRestore: every object back, the list cleared.
    private void RpKeepRestoreAll(ref int back, ref int gone)
    {
        for (int i = 0; i < _rpKeep.Count; i++) RpTownLayersBack(_rpKeep[i].Gos, _rpKeep[i].Layers, ref back, ref gone);
        _rpKeep.Clear();
    }
}
