using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Stellar.Abstractions.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Stellar.RaidManager;

// ── Mechanic Replay — SHOW IN WORLD › "Hide town" (approved prototype 2026-12-17, rm-replay-hidetown-APPROVED.html, with
// the user's amendment: it only takes effect WHILE THE RAID MAP IS LOADED) ──────────────────────────────────────────────
//
// Active while (raid map Loaded) AND chip ON AND Developer Mode. Hides the town's scenery on this client only: for every
// loaded Unity scene that is NOT one of ours (Map.cs _rpMapOurs; SceneManager never lists DontDestroyOnLoad) each Renderer
// (Mesh / Skinned / particle / other) gets `enabled = false`, and each active Unity Terrain stops drawing
// (drawHeightmap / drawTreesAndFoliage = false). Colliders are never touched — you still stand on the real ground.
// Only items that were ENABLED are changed, and each one is recorded, so restore re-enables exactly those (a destroyed
// one is skipped by the Unity null check). Restore runs on: chip OFF, the raid map unloading (Map.cs RpMapReset — every
// release / failure path goes through it), replay Unload, window close / remove, scene change / loading screen / Developer
// Mode off (ReplayTick → UnloadReplay) and plugin dispose (RemoveDevWindows → RemoveReplayWindow).
// Not hidden: renderers on the game's character / effect / UI layers (Panda.Utility.ZLayerUtils LAYER_PLAYER, CHARACTER,
// BOSS, MONSTER, NPC, FX, UI, CUTSCENE, ULTCAMERA — read at runtime; static readonly → PROPERTIES under Il2CppInterop),
// anything named "*sky*" (a sky dome), and the whole hierarchy our ring models (+ their rune glyph effects) live under
// (ModelGoComp.UGo → transform.root). ECS characters have no Unity Renderer anyway (Model-Rendering-Control.md); uGUI draws
// through CanvasRenderer, not Renderer.
// Cost: the 10 Hz replay tick. Every 500 ms (≤ 2 Hz) a zero-allocation structure check (sceneCount + per-scene rootCount);
// only a scene whose rootCount changed has its roots fetched, and only roots never seen before are walked. Walking is
// time-sliced (3 ms per tick; one GetComponentsInChildren per root — a single huge root can't be split). Each 500 ms a
// slice of 256 recorded renderers is re-checked and re-hidden if the game re-enabled one (no allocation).
public sealed partial class Plugin
{
    private const long   RpTownCheckMs = 500;
    private const double RpTownSliceMs = 3.0;
    private const int    RpTownReassertPerCheck = 256;

    private bool _rpTown = true;                              // SHOW IN WORLD "Hide town" (session only, like the chips)
    private bool _rpTownActive, _rpTownBatchOpen, _rpTownFirstLogged;
    private long _rpTownCheckAt;
    private readonly List<Renderer> _rpTownR = new();
    private readonly HashSet<IntPtr> _rpTownRSet = new();
    private readonly List<Component> _rpTownTer = new();     // Terrain (TerrainModule isn't referenced → reflection)
    private readonly List<byte> _rpTownTerFlags = new();     // bit 0 drawHeightmap, bit 1 drawTreesAndFoliage (what WE turned off)
    private readonly HashSet<IntPtr> _rpTownTerSet = new();
    private readonly HashSet<int> _rpTownRoots = new();      // root GameObject instance ids already queued / skipped
    private readonly Dictionary<int, int> _rpTownRootCount = new();   // scene handle → rootCount at the last walk
    private readonly List<GameObject> _rpTownPending = new();
    private readonly HashSet<IntPtr> _rpTownSkipRoots = new();        // our ring models' hierarchy roots
    private readonly object?[] _rpTownSkipFor = new object?[3];       // ring model the skip root was resolved for
    private int _rpTownPendIdx, _rpTownArrIdx, _rpTownReIdx;
    private Il2CppArrayBase<Component>? _rpTownArr;
    private readonly Stopwatch _rpTownSw = new();
    // stats for the log (per batch = one run of the pending queue)
    private int _rpTownMesh, _rpTownSkin, _rpTownOther, _rpTownSkipLayer, _rpTownSkipSky, _rpTownBatchNew, _rpTownBatchTicks,
                _rpTownReasserted;
    private double _rpTownBatchMs;

    private int RpTownStatusIdx() => !_rpTown ? 0 : _rpTownActive ? 1 : 2;

    private string RpTownStatus() => RpTownStatusIdx() switch
    {
        1 => _loc.T("rm.mech.replay.world.townOn"),
        2 => _loc.T("rm.mech.replay.world.townWait"),
        _ => "",
    };

    private void RpSetTown(bool on)
    {
        if (on == _rpTown) return;
        _rpTown = on;
        if (!on) RpTownRestore("chip off");                    // ON: the next replay tick starts hiding (map loaded only)
    }

    // ── 10 Hz (ReplayTick) ───────────────────────────────────────────────────────────────────────────────────────
    private void RpTownTick()
    {
        bool want = _rpTown && _devMode && _rpMap == RpMapState.Loaded;
        if (!want)
        {
            if (_rpTownActive) RpTownRestore(!_rpTown ? "chip off" : !_devMode ? "developer mode off" : "raid map not loaded");
            return;
        }
        try
        {
            if (!_rpTownActive)
            {
                if (!RpTownBind()) { _rpTown = false; return; }
                _rpTownActive = true; _rpTownFirstLogged = false; _rpTownCheckAt = 0;
            }
            long now = Environment.TickCount64;
            if (now >= _rpTownCheckAt)
            {
                _rpTownCheckAt = now + RpTownCheckMs;
                RpTownRefreshSkipRoots();
                RpTownFindNew();
                RpTownReassert();
            }
            if (_rpTownBatchOpen) RpTownWork();
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechMap] hide town failed: {ex.InnerException?.Message ?? ex.Message} — town restored, chip off");
            RpTownRestore("error");
            _rpTown = false;
        }
    }

    // Zero allocation unless a scene's root set changed (then: its roots, once).
    private void RpTownFindNew()
    {
        bool changed = false;
        int n = SceneManager.sceneCount;
        for (int i = 0; i < n; i++)
        {
            var s = SceneManager.GetSceneAt(i);
            int h = s.handle;
            if (!s.isLoaded || _rpMapOurs.Contains(h)) continue;
            int rc = s.rootCount;
            if (_rpTownRootCount.TryGetValue(h, out int seen) && seen == rc) continue;
            _rpTownRootCount[h] = rc;
            changed = true;
            var roots = s.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++)
            {
                var root = roots[r];
                if (root == null || !_rpTownRoots.Add(root.GetInstanceID())) continue;
                if (_rpTownSkipRoots.Contains(root.Pointer)) continue;
                if (root.name.IndexOf("sky", StringComparison.OrdinalIgnoreCase) >= 0) { _rpTownSkipSky++; continue; }
                _rpTownPending.Add(root);
            }
        }
        if (!changed) return;
        RpTownTerrains();
        if (_rpTownPendIdx < _rpTownPending.Count && !_rpTownBatchOpen)
        {
            _rpTownBatchOpen = true;
            _rpTownBatchNew = 0; _rpTownBatchMs = 0; _rpTownBatchTicks = 0;
        }
    }

    // Time-sliced: walks the pending roots, disables each enabled scenery renderer and records it.
    private void RpTownWork()
    {
        _rpTownSw.Restart();
        _rpTownBatchTicks++;
        int skipLayers = _rpTownSkipLayers;
        while (_rpTownSw.Elapsed.TotalMilliseconds < RpTownSliceMs)
        {
            if (_rpTownArr == null)
            {
                if (_rpTownPendIdx >= _rpTownPending.Count) { RpTownBatchDone(); break; }
                var root = _rpTownPending[_rpTownPendIdx++];
                if (root == null) continue;                    // destroyed while queued
                _rpTownArr = root.GetComponentsInChildren(_rpMapRendererType!, true);
                _rpTownArrIdx = 0;
            }
            var arr = _rpTownArr;
            int len = arr.Length;
            int stop = Math.Min(len, _rpTownArrIdx + 64);      // re-check the budget every 64 renderers
            for (; _rpTownArrIdx < stop; _rpTownArrIdx++)
            {
                var r = arr[_rpTownArrIdx]?.TryCast<Renderer>();
                if (r == null || !r.enabled) continue;         // only what is drawn now (and so ours to restore)
                var go = r.gameObject;
                if ((skipLayers & (1 << go.layer)) != 0) { _rpTownSkipLayer++; continue; }
                if (go.name.IndexOf("sky", StringComparison.OrdinalIgnoreCase) >= 0) { _rpTownSkipSky++; continue; }
                if (!_rpTownRSet.Add(r.Pointer)) continue;
                r.enabled = false;
                _rpTownR.Add(r);
                _rpTownBatchNew++;
                if (r.TryCast<MeshRenderer>() != null) _rpTownMesh++;
                else if (r.TryCast<SkinnedMeshRenderer>() != null) _rpTownSkin++;
                else _rpTownOther++;
            }
            if (_rpTownArrIdx >= len) _rpTownArr = null;
        }
        _rpTownBatchMs += _rpTownSw.Elapsed.TotalMilliseconds;
    }

    private void RpTownBatchDone()
    {
        _rpTownBatchOpen = false;
        _rpTownPending.Clear(); _rpTownPendIdx = 0;
        if (!_rpTownFirstLogged)
        {
            _rpTownFirstLogged = true;
            _services.Log.Info($"[MechMap] hide town: {_rpTownR.Count} renderers (mesh {_rpTownMesh}, skinned {_rpTownSkin}, " +
                               $"other/particle {_rpTownOther}), {_rpTownTer.Count} terrains, scan {_rpTownBatchMs:0.0} ms over " +
                               $"{_rpTownBatchTicks} tick(s); roots {_rpTownRoots.Count}, skipped character/fx/ui layers " +
                               $"{_rpTownSkipLayer}, sky {_rpTownSkipSky}, ring roots {_rpTownSkipRoots.Count}");
        }
        else if (_rpTownBatchNew > 0)
            _services.Log.Info($"[MechMap] hide town: +{_rpTownBatchNew} streamed-in renderers (total {_rpTownR.Count}), " +
                               $"scan {_rpTownBatchMs:0.0} ms");
    }

    // A slice of the record per check: the game may re-enable a renderer (streaming / culling scripts) → hide it again.
    private void RpTownReassert()
    {
        int n = _rpTownR.Count;
        if (n == 0) return;
        for (int k = 0; k < RpTownReassertPerCheck && k < n; k++)
        {
            if (_rpTownReIdx >= n) _rpTownReIdx = 0;
            var r = _rpTownR[_rpTownReIdx++];
            if (r != null && r.enabled) { r.enabled = false; _rpTownReasserted++; }
        }
    }

    // Unity Terrain: drawing off (its collider stays). Only on a structure change.
    private void RpTownTerrains()
    {
        if (_rpTerActive == null || _rpTerHeightmap == null || _rpTerTrees == null) return;
        if (_rpTerActive.GetValue(null) is not IEnumerable all) return;
        foreach (var o in all)
        {
            if (o is not Component t || t == null || !_rpTownTerSet.Add(t.Pointer)) continue;
            if (_rpMapOurs.Contains(t.gameObject.scene.handle)) continue;
            byte f = 0;
            if ((bool)_rpTerHeightmap.GetValue(t)!) { _rpTerHeightmap.SetValue(t, false); f |= 1; }
            if ((bool)_rpTerTrees.GetValue(t)!) { _rpTerTrees.SetValue(t, false); f |= 2; }
            if (f == 0) continue;
            _rpTownTer.Add(t); _rpTownTerFlags.Add(f);
        }
    }

    // ── restore ───────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Re-enables exactly what "Hide town" turned off; destroyed objects are skipped. Safe to call any time.</summary>
    private void RpTownRestore(string why)
    {
        if (!_rpTownActive && _rpTownR.Count == 0 && _rpTownTer.Count == 0) return;
        _rpTownActive = false;
        int back = 0, gone = 0;
        for (int i = 0; i < _rpTownR.Count; i++)
        {
            try
            {
                var r = _rpTownR[i];
                if (r == null) { gone++; continue; }           // destroyed (Unity null)
                if (!r.enabled) { r.enabled = true; back++; }
            }
            catch { gone++; }
        }
        int ter = 0;
        for (int i = 0; i < _rpTownTer.Count; i++)
        {
            try
            {
                var t = _rpTownTer[i];
                if (t == null) continue;
                if ((_rpTownTerFlags[i] & 1) != 0) _rpTerHeightmap?.SetValue(t, true);
                if ((_rpTownTerFlags[i] & 2) != 0) _rpTerTrees?.SetValue(t, true);
                ter++;
            }
            catch { }
        }
        _services.Log.Info($"[MechMap] town restored: {back} ({why}; {gone} gone, re-hidden after the game re-enabled them " +
                           $"{_rpTownReasserted}), terrains {ter}");
        _rpTownR.Clear(); _rpTownRSet.Clear(); _rpTownTer.Clear(); _rpTownTerFlags.Clear(); _rpTownTerSet.Clear();
        _rpTownRoots.Clear(); _rpTownRootCount.Clear(); _rpTownPending.Clear(); _rpTownSkipRoots.Clear();
        Array.Clear(_rpTownSkipFor);
        _rpTownArr = null; _rpTownPendIdx = _rpTownArrIdx = _rpTownReIdx = 0; _rpTownBatchOpen = false;
        _rpTownMesh = _rpTownSkin = _rpTownOther = _rpTownSkipLayer = _rpTownSkipSky = _rpTownReasserted = 0;
    }

    // ── our ring models stay visible ──────────────────────────────────────────────────────────────────────────────
    // Resolved once per ring model (cold reflection, retried at ≤ 2 Hz only until its GameObject exists). A root found after
    // its hierarchy was already hidden gets its renderers back.
    private void RpTownRefreshSkipRoots()
    {
        for (int i = 0; i < _rpModels.Length; i++)
        {
            var m = _rpModels[i].Model;
            if (m == null || ReferenceEquals(m, _rpTownSkipFor[i])) continue;
            IntPtr root = RpTownModelRoot(m, out bool final);
            if (final) _rpTownSkipFor[i] = m;
            if (root == IntPtr.Zero || !_rpTownSkipRoots.Add(root)) continue;
            RpTownUnhideUnder(root);
        }
    }

    private IntPtr RpTownModelRoot(object model, out bool final)
    {
        final = true;
        try
        {
            if (_rpTownMgcType == null || _rpTownUGo == null) return IntPtr.Zero;
            var comp = model.GetType().GetProperty("ModelGoComp", BindingFlags.Public | BindingFlags.Instance)?.GetValue(model)
                       as Il2CppObjectBase;
            if (comp == null) { final = false; return IntPtr.Zero; }
            var mgc = Activator.CreateInstance(_rpTownMgcType, comp.Pointer);
            if (_rpTownUGo.GetValue(mgc) is not GameObject go || go == null) { final = false; return IntPtr.Zero; }
            return go.transform.root.gameObject.Pointer;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechMap] hide town: ring model root unresolved ({ex.InnerException?.Message ?? ex.Message}) — its layer filter only");
            return IntPtr.Zero;
        }
    }

    private void RpTownUnhideUnder(IntPtr root)
    {
        int back = 0;
        for (int i = _rpTownR.Count - 1; i >= 0; i--)
        {
            var r = _rpTownR[i];
            try
            {
                if (r == null || r.transform.root.gameObject.Pointer != root) continue;
                r.enabled = true;
            }
            catch { continue; }
            _rpTownRSet.Remove(r.Pointer);
            _rpTownR.RemoveAt(i);
            back++;
        }
        if (back > 0) _services.Log.Info($"[MechMap] hide town: {back} renderer(s) under a ring model's root shown again");
    }

    // ── bind (once) ───────────────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpTownBound, _rpTownBindOk;
    private static int _rpTownSkipLayers;
    private static Type? _rpTownMgcType;
    private static PropertyInfo? _rpTownUGo, _rpTerActive, _rpTerHeightmap, _rpTerTrees;

    private static readonly string[] RpTownSkipLayerNames =
        { "LAYER_PLAYER", "LAYER_CHARACTER", "LAYER_BOSS", "LAYER_MONSTER", "LAYER_NPC", "LAYER_FX", "LAYER_UI", "LAYER_CUTSCENE", "LAYER_ULTCAMERA" };

    private bool RpTownBind()
    {
        if (_rpTownBound) return _rpTownBindOk;
        _rpTownBound = true;
        if (_rpMapRendererType == null) { _services.Log.Warning("[MechMap] hide town unavailable: Renderer type unresolved"); return false; }
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        int mask = 1 << 5;                                     // Unity's built-in "UI" layer, whatever the game says
        int found = 0;
        var lu = StellarInterop.FindType("Panda.Utility.ZLayerUtils");
        foreach (var name in RpTownSkipLayerNames)
        {
            try
            {
                object? v = lu?.GetProperty(name, S)?.GetValue(null) ?? lu?.GetField(name, S)?.GetValue(null);
                if (v is int l && l >= 0 && l < 32) { mask |= 1 << l; found++; }
            }
            catch { }
        }
        _rpTownSkipLayers = mask;
        _services.Log.Info($"[MechMap] hide town: skip-layer mask 0x{mask:X8} ({found}/{RpTownSkipLayerNames.Length} ZLayerUtils layers read)");

        try
        {
            _rpTownMgcType = StellarInterop.FindType("Panda.ZGame.ModelGoComp");
            _rpTownUGo = _rpTownMgcType?.GetProperty("UGo", BindingFlags.Public | BindingFlags.Instance);
        }
        catch { _rpTownMgcType = null; _rpTownUGo = null; }
        if (_rpTownUGo == null) _services.Log.Warning("[MechMap] hide town: ModelGoComp.UGo not found — ring models rely on the layer filter");

        try
        {
            var ter = StellarInterop.FindType("UnityEngine.Terrain");
            _rpTerActive = ter?.GetProperty("activeTerrains", BindingFlags.Public | BindingFlags.Static);
            _rpTerHeightmap = ter?.GetProperty("drawHeightmap", BindingFlags.Public | BindingFlags.Instance);
            _rpTerTrees = ter?.GetProperty("drawTreesAndFoliage", BindingFlags.Public | BindingFlags.Instance);
        }
        catch { _rpTerActive = null; }
        if (_rpTerActive == null) _services.Log.Info("[MechMap] hide town: UnityEngine.Terrain not found — terrains not handled");
        _rpTownBindOk = true;
        return true;
    }
}
