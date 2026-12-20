using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Stellar.RaidManager;

// ── Mechanic Replay — "Hide town": binding, keep-layer choice, one-time diagnostics (cold paths only) ────────────────────
// Split from Map.Town.cs (500-LoC cap). Everything here runs once per bind / per start / per session, never per poll.
// ZLayerUtils' `static readonly int`s are PROPERTIES under Il2CppInterop (IL2CPP data-field gotcha) and are read at
// runtime — never hard-code the layer numbers.
public sealed partial class Plugin
{
    // Culled (the world). CULL is included — clearing a bit the mask doesn't have is a no-op.
    private static readonly string[] RpTownWorldLayers =
        { "LAYER_DEFAULT", "LAYER_SCENE_OBJECT", "LAYER_SMALL_OBJECT", "LAYER_FARVIEW", "LAYER_WATER", "LAYER_BLOCK", "LAYER_CULL" };
    // Never culled and never picked as the keep layer (characters / summons / effects / UI / special cameras).
    private static readonly string[] RpTownNeverLayers =
        { "LAYER_PLAYER", "LAYER_CHARACTER", "LAYER_BOSS", "LAYER_MONSTER", "LAYER_NPC", "LAYER_FX", "LAYER_UI", "LAYER_CUTSCENE",
          "LAYER_ULTCAMERA", "LAYER_UNREALSCENE", "LAYER_INVISIBLE" };
    // Keep-layer preference: game layers that hold scenery-like geometry elsewhere (homestead walls / snap targets) or are
    // render-neutral, so the game's draw passes (which filter by LayerMask, ZFilterSettings) most likely draw them.
    private static readonly string[] RpTownKeepPrefer =
        { "LAYER_HOME_WALL", "LAYER_HOME_ADSORB", "LAYER_FIELD", "LAYER_BULLET", "LAYER_IGNORE_RAY_CAST" };

    private static bool _rpTownBound, _rpTownBindOk, _rpTownDiagDone;
    private static int _rpTownCullBits, _rpTownNeverBits, _rpTownNamedBits;
    private static readonly string?[] _rpTownZName = new string?[32];
    private static readonly Dictionary<string, int> _rpTownZ = new(StringComparer.Ordinal);
    private static Type? _rpTownMgcType, _rpTownCamMgrType, _rpTownVegType;
    private static PropertyInfo? _rpTownUGo, _rpTownCamMain, _rpTownVegProp;
    private static Func<bool>? _rpTerPassGet;
    private static Action<bool>? _rpTerPassSet;

    private bool RpTownBind()
    {
        if (_rpTownBound) return _rpTownBindOk;
        _rpTownBound = true;
        if (_rpMapRendererType == null) { _services.Log.Warning("[MechMap] hide town unavailable: Renderer type unresolved"); return false; }
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        var lu = StellarInterop.FindType("Panda.Utility.ZLayerUtils");
        if (lu != null)
            foreach (var p in lu.GetProperties(S))
            {
                if (!p.Name.StartsWith("LAYER_", StringComparison.Ordinal) || p.Name.StartsWith("LAYER_MASK_", StringComparison.Ordinal)) continue;
                try
                {
                    if (p.GetValue(null) is not int l || l < 0 || l >= 32) continue;
                    _rpTownZ[p.Name] = l;
                    _rpTownNamedBits |= 1 << l;
                    string n = p.Name.Substring(6);
                    _rpTownZName[l] = _rpTownZName[l] == null ? n : _rpTownZName[l] + "/" + n;
                }
                catch { }
            }
        foreach (var n in RpTownWorldLayers) if (_rpTownZ.TryGetValue(n, out int l)) _rpTownCullBits |= 1 << l;
        foreach (var n in RpTownNeverLayers) if (_rpTownZ.TryGetValue(n, out int l)) _rpTownNeverBits |= 1 << l;
        _rpTownNeverBits |= 1 << 5;                            // Unity's built-in "UI" layer, whatever the game says
        _rpTownCullBits &= ~_rpTownNeverBits;                  // paranoia: a shared index never gets culled
        if (_rpTownCullBits == 0)
        {
            _services.Log.Warning($"[MechMap] hide town unavailable: ZLayerUtils world layers unreadable ({_rpTownZ.Count} layers read)");
            return false;
        }

        try
        {
            _rpTownMgcType = StellarInterop.FindType("Panda.ZGame.ModelGoComp");
            _rpTownUGo = _rpTownMgcType?.GetProperty("UGo", BindingFlags.Public | BindingFlags.Instance);
        }
        catch { _rpTownMgcType = null; _rpTownUGo = null; }
        if (_rpTownUGo == null) _services.Log.Warning("[MechMap] hide town: ModelGoComp.UGo not found — ring model layers unchecked");

        _rpTownCamMgrType = StellarInterop.FindType("Panda.ZGame.CameraManager");
        _rpTownCamMain = _rpTownCamMgrType?.GetProperty("MainCamera", BindingFlags.Public | BindingFlags.Instance);

        _rpTownVegType = StellarInterop.FindType("ZVegetation.ZVegetationMgr");
        _rpTownVegProp = _rpTownVegType?.GetProperty("ForceInvisible", BindingFlags.Public | BindingFlags.Instance);

        // Static property of the generic base ZScriptableRendererPassSingleton<ZTerrainGpuDrawPass> (per-T static in IL2CPP).
        try
        {
            var pass = StellarInterop.FindType("Bokura.Rendering.ZTerrainGpuDrawPass");
            var p = pass?.GetProperty("IsRuntimeActive", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            if (p?.GetGetMethod() != null && p.GetSetMethod() != null)
            {
                _rpTerPassGet = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), p.GetGetMethod()!);
                _rpTerPassSet = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), p.GetSetMethod()!);
            }
        }
        catch (Exception ex) { _rpTerPassGet = null; _rpTerPassSet = null; _services.Log.Warning($"[MechMap] hide town: terrain pass bind failed ({ex.Message})"); }

        _services.Log.Info($"[MechMap] hide town bind: {_rpTownZ.Count} ZLayerUtils layers, cull 0x{_rpTownCullBits:X8}, never 0x{_rpTownNeverBits:X8}; " +
                           $"CameraManager.MainCamera {(_rpTownCamMain != null ? "ok" : "MISSING (Camera.main fallback)")}, " +
                           $"ZVegetationMgr.ForceInvisible {(_rpTownVegProp != null ? "ok" : "MISSING")}, " +
                           $"ZTerrainGpuDrawPass.IsRuntimeActive {(_rpTerPassGet != null ? "ok" : "MISSING")}");
        _rpTownBindOk = true;
        return true;
    }

    // Per start (the instance can change per scene). Delegates bound to the instance → zero-allocation polls.
    private void RpTownBindVeg()
    {
        _rpTownVeg = null; _rpTownVegGet = null; _rpTownVegSet = null;
        if (_rpTownVegType == null || _rpTownVegProp == null) return;
        try
        {
            var inst = StellarInterop.GetSingleton(_rpTownVegType);
            if (inst == null) return;
            _rpTownVegGet = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), inst, _rpTownVegProp.GetGetMethod()!);
            _rpTownVegSet = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), inst, _rpTownVegProp.GetSetMethod()!);
            _rpTownVeg = inst;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] hide town: ZVegetationMgr bind failed ({ex.Message})"); }
    }

    // The game's own camera (the free camera drives this same one through the framework override) → Camera.main fallback.
    private Camera? RpTownCamera(out string src)
    {
        try
        {
            var mgr = _rpTownCamMgrType != null && _rpTownCamMain != null ? StellarInterop.GetSingleton(_rpTownCamMgrType) : null;
            if (mgr != null && _rpTownCamMain!.GetValue(mgr) is Camera c && c != null) { src = "CameraManager.MainCamera"; return c; }
        }
        catch { }
        src = "Camera.main";
        var m = Camera.main;
        return m != null ? m : null;
    }

    // In the mask + not culled + not a character/FX/UI layer. 1) a preferred game layer already drawn; 2) an unnamed layer
    // (no Unity name, no ZLayerUtils name) already in the mask; 3) an unnamed layer we add to the mask; 4) a preferred game
    // layer we add. The caveat with 2-4: the game's draw passes filter by their own LayerMask and may not draw it.
    private int RpTownPickKeep(int mask, out string why)
    {
        int bad = _rpTownCullBits | _rpTownNeverBits;
        foreach (var n in RpTownKeepPrefer)
            if (_rpTownZ.TryGetValue(n, out int l) && (bad & (1 << l)) == 0 && (mask & (1 << l)) != 0)
            { why = $"ZLayerUtils {n}, in the mask"; return l; }
        int firstFree = -1;
        for (int l = 8; l < 32; l++)
        {
            if (((bad | _rpTownNamedBits) & (1 << l)) != 0 || !string.IsNullOrEmpty(LayerMask.LayerToName(l))) continue;
            if ((mask & (1 << l)) != 0) { why = "unnamed layer, in the mask"; return l; }
            if (firstFree < 0) firstFree = l;
        }
        if (firstFree >= 0) { why = "unnamed layer, not in the mask"; return firstFree; }
        foreach (var n in RpTownKeepPrefer)
            if (_rpTownZ.TryGetValue(n, out int l) && (bad & (1 << l)) == 0) { why = $"ZLayerUtils {n}, not in the mask"; return l; }
        why = "last resort 31";
        return 31;
    }

    private static string RpTownLayerName(int l)
    {
        if (l < 0 || l >= 32) return "?";
        string u = LayerMask.LayerToName(l);
        string? z = _rpTownZName[l];
        return string.IsNullOrEmpty(u) ? z ?? "unnamed" : z == null || string.Equals(u, z, StringComparison.OrdinalIgnoreCase) ? u : $"{u}|{z}";
    }

    private static string RpTownTop(int[] h, int n)
    {
        var sb = new StringBuilder();
        var used = 0;
        for (int k = 0; k < n; k++)
        {
            int best = -1;
            for (int l = 0; l < 32; l++) if ((used & (1 << l)) == 0 && h[l] > 0 && (best < 0 || h[l] > h[best])) best = l;
            if (best < 0) break;
            used |= 1 << best;
            sb.Append(k == 0 ? "" : ", ").Append(best).Append(' ').Append(RpTownLayerName(best)).Append('=').Append(h[best]);
        }
        return sb.Length == 0 ? "none" : sb.ToString();
    }

    private static string RpTownMaskNames(int mask)
    {
        var sb = new StringBuilder();
        for (int l = 0; l < 32; l++)
            if ((mask & (1 << l)) != 0) sb.Append(sb.Length == 0 ? "" : ", ").Append(l).Append(' ').Append(RpTownLayerName(l));
        return sb.ToString();
    }

    private int RpTownHistOf(GameObject root, int[] h)
    {
        var arr = root.GetComponentsInChildren(_rpMapRendererType!, true);
        for (int i = 0; i < arr.Length; i++) { var c = arr[i]; if (c != null) h[c.gameObject.layer]++; }
        return arr.Length;
    }

    // Once per plugin session (the first start): what the town is made of, so the next fix is data-driven.
    private void RpTownDiagnose(int mask)
    {
        if (_rpTownDiagDone) return;
        _rpTownDiagDone = true;
        var log = _services.Log;
        try
        {
            var sb = new StringBuilder();
            foreach (var kv in _rpTownZ) sb.Append(sb.Length == 0 ? "" : ", ").Append(kv.Key.Substring(6)).Append('=').Append(kv.Value);
            log.Info($"[MechMap] diag ZLayerUtils: {sb}");
            log.Info($"[MechMap] diag camera mask 0x{mask:X8}: {RpTownMaskNames(mask)}");
            var cams = Camera.allCameras;
            for (int i = 0; i < cams.Length; i++)
            {
                var c = cams[i];
                if (c != null)
                    log.Info($"[MechMap] diag camera[{i}] \"{c.name}\" enabled {c.enabled} depth {c.depth} mask 0x{c.cullingMask:X8}");
            }
        }
        catch (Exception ex) { log.Info($"[MechMap] diag camera failed: {ex.Message}"); }

        try
        {
            var em = StellarInterop.FindType("Panda.Streaming.EntityManager");
            var root = em?.GetProperty("EntityRoot", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as GameObject;
            if (root == null) log.Info("[MechMap] diag Streaming EntityRoot: null");
            else
            {
                var h = new int[32];
                int n = RpTownHistOf(root, h);
                var sc = root.scene;
                log.Info($"[MechMap] diag Streaming EntityRoot \"{root.name}\": scene \"{sc.name}\" (DDOL {sc.name == "DontDestroyOnLoad"}), " +
                         $"active {root.activeInHierarchy}, children {root.transform.childCount}, renderers {n}: {RpTownTop(h, 8)}");
            }
        }
        catch (Exception ex) { log.Info($"[MechMap] diag EntityRoot failed: {ex.InnerException?.Message ?? ex.Message}"); }

        try
        {
            var tmT = StellarInterop.FindType("Panda.ZGame.TerrainsMgr");
            var tm = StellarInterop.GetSingleton(tmT);
            var tp = tm != null ? tmT!.GetProperty("TerrainParent", BindingFlags.Public | BindingFlags.Instance)?.GetValue(tm) as GameObject : null;
            if (tp == null) log.Info($"[MechMap] diag TerrainsMgr {(tm == null ? "absent" : "TerrainParent null")}");
            else
            {
                var h = new int[32];
                int n = RpTownHistOf(tp, h);
                log.Info($"[MechMap] diag TerrainParent \"{tp.name}\": scene \"{tp.scene.name}\", active {tp.activeInHierarchy}, " +
                         $"children {tp.transform.childCount}, renderers {n}: {RpTownTop(h, 8)}");
            }
            log.Info($"[MechMap] diag terrain pass IsRuntimeActive {(_rpTerPassGet != null ? _rpTerPassGet().ToString() : "n/a")}; " +
                     $"ZVegetationMgr {(_rpTownVegType == null ? "type missing" : StellarInterop.GetSingleton(_rpTownVegType) is { } v && _rpTownVegProp != null ? $"present, ForceInvisible {_rpTownVegProp.GetValue(v)}" : "absent")}");
        }
        catch (Exception ex) { log.Info($"[MechMap] diag terrain/vegetation failed: {ex.InnerException?.Message ?? ex.Message}"); }

        try
        {
            var h = new int[32];
            int total = 0, scenes = 0;
            int sn = SceneManager.sceneCount;
            for (int i = 0; i < sn; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (!s.isLoaded || _rpMapOurs.Contains(s.handle)) continue;
                scenes++;
                var roots = s.GetRootGameObjects();
                for (int r = 0; r < roots.Length; r++) if (roots[r] != null) total += RpTownHistOf(roots[r], h);
            }
            log.Info($"[MechMap] diag town scenes ({scenes}, Unity Renderers only — ECS streamed props aren't counted) {total}: {RpTownTop(h, 8)}");
        }
        catch (Exception ex) { log.Info($"[MechMap] diag town scenes failed: {ex.Message}"); }
    }

    // ── ring model GameObject (ModelGoComp.UGo) ───────────────────────────────────────────────────────────────────────
    private GameObject? RpTownModelGo(object model, out bool final)
    {
        final = true;
        try
        {
            if (_rpTownMgcType == null || _rpTownUGo == null) return null;
            var comp = model.GetType().GetProperty("ModelGoComp", BindingFlags.Public | BindingFlags.Instance)?.GetValue(model)
                       as Il2CppObjectBase;
            if (comp == null) { final = false; return null; }
            var mgc = Activator.CreateInstance(_rpTownMgcType, comp.Pointer);
            if (_rpTownUGo.GetValue(mgc) is not GameObject go || go == null) { final = false; return null; }
            return go;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechMap] hide town: ring model GameObject unresolved ({ex.InnerException?.Message ?? ex.Message})");
            return null;
        }
    }
}
