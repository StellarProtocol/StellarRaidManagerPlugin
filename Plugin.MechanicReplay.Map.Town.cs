using System;
using System.Collections.Generic;
using System.Diagnostics;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Stellar.RaidManager;

// ── Mechanic Replay — SHOW IN WORLD › "Hide town" (approved prototype 2026-12-17, rm-replay-hidetown-APPROVED.html, with
// the user's amendment: it only takes effect WHILE THE RAID MAP IS LOADED) ──────────────────────────────────────────────
//
// Active while (raid map Loaded) AND chip ON AND Developer Mode. Hides the town on this client only.
// ⚠️ Disabling Renderers does NOT work (first try, cc2c372: 883 renderers off, town still fully drawn): the town's static
// props / buildings are streamed by Panda.Streaming into ECS entities drawn by Unity Entities Graphics — not Renderers.
// Entities Graphics filters by RenderFilterSettings.Layer against the camera's cullingMask, so the CAMERA MASK is the lever:
//   1. the raid map's renderers that sit on a world layer are moved to a "keep" layer first (Town.Diag.cs RpTownPickKeep;
//      gameObject.layer per Renderer GO, time-sliced 3 ms/tick, originals recorded) — otherwise culling hides it too;
//   2. the world layers (ZLayerUtils DEFAULT, SCENE_OBJECT, SMALL_OBJECT, FARVIEW, WATER, BLOCK, CULL) are cleared from the
//      game camera's cullingMask (the keep layer is added if the mask lacked it);
//   3. terrain is a GPU render pass that ignores the mask → ZScriptableRendererPassSingleton<ZTerrainGpuDrawPass>
//      .IsRuntimeActive = false; vegetation → ZVegetationMgr.ForceInvisible = true.
// The sky is drawn by a pass (untouched). Characters / summons / FX / UI layers are never culled. Colliders keep working
// (camera culling is render-only) — you still stand on the real ground.
// The game recomputes the mask when UI opens / closes (CameraManager.RefreshCameraCullingMask) → every 400 ms (2.5 Hz) the
// mask and both flags are compared (no allocation) and re-applied only when they differ.
// Restore puts back ONLY the mask bits we removed / added (game changes to other bits survive), both flags, and the raid
// map's layers (skipped when the map is about to unload). Restore runs on: chip OFF, the raid map unloading (Map.cs
// RpMapReset — every release / failure path goes through it), replay Unload, window close / remove, scene change / loading
// screen / Developer Mode off (ReplayTick → UnloadReplay) and plugin dispose (RemoveDevWindows → RemoveReplayWindow) — with
// or without the free camera (the mask lives on the game camera either way).
public sealed partial class Plugin
{
    private const long   RpTownCheckMs = 400;
    private const double RpTownSliceMs = 3.0;

    private bool _rpTown = true;                              // SHOW IN WORLD "Hide town" (session only, like the chips)
    private bool _rpTownActive, _rpTownHidden;                // active: started (walking or hidden); hidden: mask applied
    private long _rpTownCheckAt;
    private Camera? _rpTownCam;
    private int _rpTownKeep = -1, _rpTownAddBit;              // keep layer; its bit when the mask lacked it at start
    private int _rpTownRemoved, _rpTownAdded, _rpTownReapplies;
    private object? _rpTownVeg;                               // ZVegetationMgr instance (null = absent)
    private Func<bool>? _rpTownVegGet;
    private Action<bool>? _rpTownVegSet;
    private bool _rpTownVegOrig, _rpTownVegChanged, _rpTownTerOrig, _rpTownTerChanged;
    // renderer GameObjects moved to the keep layer, with their original layer: raid map / our ring models (kept apart so a
    // map unload can skip the first without touching the second)
    private readonly List<GameObject> _rpTownGo = new(), _rpTownMGo = new();
    private readonly List<byte> _rpTownGoLayer = new(), _rpTownMGoLayer = new();
    private readonly List<GameObject> _rpTownPending = new();
    private int _rpTownPendIdx, _rpTownArrIdx, _rpTownWalkTicks;
    private double _rpTownWalkMs;
    private Il2CppArrayBase<Component>? _rpTownArr;
    private readonly int[] _rpTownHist = new int[32];         // raid map renderers by layer (diagnostics)
    private readonly object?[] _rpTownModelFor = new object?[3];   // ring model already checked
    private readonly Stopwatch _rpTownSw = new();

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
            if (!_rpTownActive && !RpTownStart()) { _rpTown = false; return; }
            if (!_rpTownHidden)
            {
                if (RpTownWalk()) RpTownHide();                // raid map on the keep layer first, then cull
                return;
            }
            long now = Environment.TickCount64;
            if (now < _rpTownCheckAt) return;
            _rpTownCheckAt = now + RpTownCheckMs;
            RpTownModels();
            RpTownReassert();
            RpTownVcams(force: false);                       // Town.Vcam.cs: vcams on a culled layer → keep layer
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechMap] hide town failed: {ex.InnerException?.Message ?? ex.Message} — town restored, chip off");
            RpTownRestore("error");
            _rpTown = false;
        }
    }

    private bool RpTownStart()
    {
        if (!RpTownBind()) return false;                       // Town.Diag.cs
        _rpTownCam = RpTownCamera(out string camSrc);
        if (_rpTownCam == null) { _services.Log.Warning("[MechMap] hide town: no game camera — chip off"); return false; }
        int mask = _rpTownCam.cullingMask;
        _rpTownKeep = RpTownPickKeep(mask, out string why);    // Town.Diag.cs
        _rpTownAddBit = (mask & (1 << _rpTownKeep)) == 0 ? 1 << _rpTownKeep : 0;
        _services.Log.Info($"[MechMap] hide town: camera {camSrc} \"{_rpTownCam.name}\" mask 0x{mask:X8}, cull 0x{_rpTownCullBits:X8}, " +
                           $"keep layer {_rpTownKeep} ({RpTownLayerName(_rpTownKeep)}; {why}{(_rpTownAddBit != 0 ? "; added to the mask" : "")})");
        RpTownDiagnose(mask);                                  // Town.Diag.cs (once per session)
        RpTownBindVeg();                                       // Town.Diag.cs (the instance can change per scene)
        _rpTownActive = true; _rpTownHidden = false;
        _rpTownRemoved = _rpTownAdded = _rpTownReapplies = 0;
        Array.Clear(_rpTownHist); Array.Clear(_rpTownModelFor);
        _rpTownWalkMs = 0; _rpTownWalkTicks = 0;
        _rpTownPending.Clear(); _rpTownPendIdx = 0; _rpTownArr = null;
        int n = SceneManager.sceneCount;
        for (int i = 0; i < n; i++)
        {
            var s = SceneManager.GetSceneAt(i);
            if (!s.isLoaded || !_rpMapOurs.Contains(s.handle)) continue;
            var roots = s.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++) if (roots[r] != null) _rpTownPending.Add(roots[r]);
        }
        return true;
    }

    // Time-sliced: moves the raid map's renderers that sit on a culled layer to the keep layer. True when done.
    private bool RpTownWalk()
    {
        _rpTownSw.Restart();
        _rpTownWalkTicks++;
        int cull = _rpTownCullBits, keep = _rpTownKeep;
        bool done = false;
        while (_rpTownSw.Elapsed.TotalMilliseconds < RpTownSliceMs)
        {
            if (_rpTownArr == null)
            {
                if (_rpTownPendIdx >= _rpTownPending.Count) { done = true; break; }
                var root = _rpTownPending[_rpTownPendIdx++];
                if (root == null) continue;                    // destroyed while queued
                _rpTownArr = root.GetComponentsInChildren(_rpMapRendererType!, true);
                _rpTownArrIdx = 0;
            }
            var arr = _rpTownArr;
            int len = arr.Length;
            int stop = Math.Min(len, _rpTownArrIdx + 128);     // re-check the budget every 128 renderers
            for (; _rpTownArrIdx < stop; _rpTownArrIdx++)
            {
                var c = arr[_rpTownArrIdx];
                if (c == null) continue;
                var go = c.gameObject;
                int l = go.layer;
                _rpTownHist[l]++;
                if ((cull & (1 << l)) == 0) continue;          // not on a culled layer → stays visible as it is
                go.layer = keep;                               // a GO with two renderers is seen twice: 2nd time l == keep
                _rpTownGo.Add(go); _rpTownGoLayer.Add((byte)l);
            }
            if (_rpTownArrIdx >= len) _rpTownArr = null;
        }
        _rpTownWalkMs += _rpTownSw.Elapsed.TotalMilliseconds;
        if (!done) return false;
        _rpTownPending.Clear(); _rpTownPendIdx = 0;
        int total = 0;
        for (int i = 0; i < 32; i++) total += _rpTownHist[i];
        _services.Log.Info($"[MechMap] hide town: raid map {total} renderers, {_rpTownGo.Count} moved to layer {keep} " +
                           $"({_rpTownWalkMs:0.0} ms over {_rpTownWalkTicks} tick(s)); by layer {RpTownTop(_rpTownHist, 8)}");
        return true;
    }

    private void RpTownHide()
    {
        _rpTownHidden = true;
        _rpTownCheckAt = 0;
        RpTownModels();
        RpTownReassert();                                      // first apply = the same compare-and-set
        RpTownVcams(force: true);                              // Town.Vcam.cs: else the brain sees no vcam (frozen view)
        if (_rpTownVeg != null && _rpTownVegGet != null && _rpTownVegSet != null)
        {
            _rpTownVegOrig = _rpTownVegGet();
            _rpTownVegSet(true); _rpTownVegChanged = true;
        }
        if (_rpTerPassGet != null && _rpTerPassSet != null)
        {
            _rpTownTerOrig = _rpTerPassGet();
            _rpTerPassSet(false); _rpTownTerChanged = true;
        }
        _services.Log.Info($"[MechMap] hide town ON: mask 0x{(_rpTownCam != null ? _rpTownCam.cullingMask : 0):X8} (removed " +
                           $"0x{_rpTownRemoved:X8}, added 0x{_rpTownAdded:X8}); vegetation ForceInvisible " +
                           $"{(_rpTownVegChanged ? $"{_rpTownVegOrig}→True" : "n/a")}; terrain pass IsRuntimeActive " +
                           $"{(_rpTownTerChanged ? $"{_rpTownTerOrig}→False" : "n/a")}");
    }

    // Compare-and-set, zero allocation. Every 400 ms while hidden (the game rewrites the mask on UI open / close).
    private void RpTownReassert()
    {
        var cam = _rpTownCam;
        if (cam == null)                                       // camera destroyed / replaced → the new one starts clean
        {
            cam = _rpTownCam = RpTownCamera(out string src);
            _rpTownRemoved = _rpTownAdded = 0;
            if (cam == null) return;
            _services.Log.Info($"[MechMap] hide town: game camera replaced → {src} \"{cam.name}\"");
        }
        int m = cam.cullingMask;
        int want = (m & ~_rpTownCullBits) | _rpTownAddBit;
        if (want != m)
        {
            _rpTownRemoved |= m & _rpTownCullBits;
            _rpTownAdded |= _rpTownAddBit & ~m;
            cam.cullingMask = want;
            if (_rpTownHidden && (++_rpTownReapplies == 1 || _rpTownReapplies % 25 == 0))
                _services.Log.Info($"[MechMap] hide town: the game reset the camera mask (0x{m:X8}) — re-applied " +
                                   $"(#{_rpTownReapplies})");
        }
        if (_rpTownVegChanged && _rpTownVegGet != null && !_rpTownVegGet()) _rpTownVegSet!(true);
        if (_rpTownTerChanged && _rpTerPassGet != null && _rpTerPassGet()) _rpTerPassSet!(false);
    }

    // ── our ring models stay visible ──────────────────────────────────────────────────────────────────────────────
    // Once per ring model (cold, ≤ 2.5 Hz until its GameObject exists): logs its renderer layers and moves any renderer on
    // a culled layer to the keep layer (recorded like the raid map's). The rune glyph effects sit on FX (never culled).
    private void RpTownModels()
    {
        for (int i = 0; i < _rpModels.Length; i++)
        {
            var m = _rpModels[i].Model;
            if (m == null || ReferenceEquals(m, _rpTownModelFor[i])) continue;
            var go = RpTownModelGo(m, out bool final);         // Town.Diag.cs
            if (final) _rpTownModelFor[i] = m;
            if (go == null) continue;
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
                _rpTownMGo.Add(g); _rpTownMGoLayer.Add((byte)l);
                moved++;
            }
            _services.Log.Info($"[MechMap] hide town: ring model {i} GO layer {go.layer} ({RpTownLayerName(go.layer)}), " +
                               $"{arr.Length} renderer(s) on layers 0x{layers:X8}, {moved} moved to the keep layer");
        }
    }

    // ── restore ───────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Puts back exactly what "Hide town" changed. <paramref name="raidGoing"/>: the raid map is about to unload,
    /// so its layers aren't worth restoring (the ring models' still are). Safe to call any time.</summary>
    private void RpTownRestore(string why, bool raidGoing = false)
    {
        if (!_rpTownActive && _rpTownGo.Count == 0 && _rpTownMGo.Count == 0 && _rpTownVGo.Count == 0) return;
        _rpTownActive = false; _rpTownHidden = false;
        string mask = "-";
        try
        {
            var cam = _rpTownCam;
            if (cam != null && (_rpTownRemoved | _rpTownAdded) != 0)
            {
                int m = cam.cullingMask;
                cam.cullingMask = (m | _rpTownRemoved) & ~_rpTownAdded;
                mask = $"0x{m:X8}→0x{cam.cullingMask:X8}";
            }
        }
        catch (Exception ex) { mask = "err " + ex.Message; }
        try { if (_rpTownVegChanged && _rpTownVeg != null) _rpTownVegSet?.Invoke(_rpTownVegOrig); } catch { }
        try { if (_rpTownTerChanged) _rpTerPassSet?.Invoke(_rpTownTerOrig); } catch { }
        _rpTownSw.Restart();
        int back = 0, gone = 0;
        RpTownLayersBack(_rpTownMGo, _rpTownMGoLayer, ref back, ref gone);
        RpTownVcamsBack(ref back, ref gone);                   // Town.Vcam.cs (always: destroyed ones count as gone)
        if (!raidGoing) RpTownLayersBack(_rpTownGo, _rpTownGoLayer, ref back, ref gone);
        _services.Log.Info($"[MechMap] town restored ({why}): mask {mask}, vegetation {(_rpTownVegChanged ? _rpTownVegOrig : "n/a")}, " +
                           $"terrain pass {(_rpTownTerChanged ? _rpTownTerOrig : "n/a")}, layers back {back} " +
                           $"({(raidGoing ? "raid map unloading — skipped" : $"{_rpTownSw.Elapsed.TotalMilliseconds:0.0} ms")}; {gone} gone), " +
                           $"mask re-applied {_rpTownReapplies}×");
        _rpTownGo.Clear(); _rpTownGoLayer.Clear(); _rpTownMGo.Clear(); _rpTownMGoLayer.Clear(); _rpTownPending.Clear();
        _rpTownArr = null; _rpTownPendIdx = _rpTownArrIdx = 0;
        _rpTownCam = null; _rpTownVeg = null; _rpTownVegGet = null; _rpTownVegSet = null;
        _rpTownRemoved = _rpTownAdded = _rpTownAddBit = 0;
        _rpTownVegChanged = _rpTownTerChanged = false;
        Array.Clear(_rpTownModelFor);
    }

    private void RpTownLayersBack(List<GameObject> gos, List<byte> layers, ref int back, ref int gone)
    {
        for (int i = 0; i < gos.Count; i++)
        {
            try
            {
                var go = gos[i];
                if (go == null) { gone++; continue; }          // destroyed (Unity null)
                if (go.layer == _rpTownKeep) { go.layer = layers[i]; back++; }   // the game didn't re-layer it meanwhile
            }
            catch { gone++; }
        }
    }
}
