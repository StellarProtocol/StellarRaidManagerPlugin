using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Stellar.RaidManager;

// ── Mechanic Replay — "Map": the recording's own scene loaded ADDITIVELY, client only ─────────────────────────────────
//
// GENERIC: the address is the recording scene's SceneResourceTable SceneFile (Scene.cs RpResolveScene — 13031 →
// `scenes/dng_raid_004`); no file → the button is off and the row says so. KB Mechanic-Callouts.md "Replay on the real
// raid map — local additive scene load".
// Load: ZSingleton<ZResource.Loader.ZResLoader>.LoadSceneAsync(address, token, LoadSceneMode.Additive = 1,
//   activateOnLoad true, priority 100, progress null, allowFail true, externalFlag 0) → UniTask<int> scene token
//   (dump.cs 1729541). ⚠️ mode 0 = Single would unload the town. The token is a FRESH ZUtil.ZCancelSource token —
//   Rent() (1612309) → CreateToken() (1612291): 0 is rejected and tokens are single-use (Collision-and-Navmesh-Bake.md).
// Unload: ReleaseScene(int sceneToken) (1729544). GetAdditiveScene() (1729556) is logged before / after.
// Nothing goes to the server and nothing is Harmony-patched (BepInEx-Backend-Harmony-Crash.md: no patches on load paths).
//
// Completion: TWO signals, both from the game thread.
//  • per frame while loading (Framework.Update, unsubscribed once done): SceneManager.sceneCount + GetSceneAt(i).handle
//    vs the handles present before the load; ANY handle that was not there before the load started is ours (in-game
//    12-17: Unity scenes went 2 → 3 but the new scene's name did NOT contain "dng_raid_004", so the old name filter never
//    scanned it). The name is only logged (once per new handle, with whether it matches — a hint, not a filter). Each new
//    scene is scanned + neutralised the first frame it reports isLoaded (= right after its Awake / OnEnable, before most of
//    its frames render), then moved onto the replay (Map.Move.cs). No other per-frame allocation.
//  • ≤ 10 Hz: the returned UniTask<int>.Status (instantiated for int, dump 1328323; UniTaskStatus 0 Pending /
//    1 Succeeded / 2 Faulted / 3 Canceled) → on Succeeded GetAwaiter().GetResult() (1328526 / 1325872) = the scene token
//    kept for ReleaseScene. Reflection Invoke here is a ≤ 60 s dev-only window at 10 Hz, not a steady hot path.
// Neutralise (each listed component): its GameObject is deactivated when its subtree draws nothing (no Renderer), else
// the Behaviour is just disabled — Camera, AudioListener, Light (town lighting must stay), URP Volume, ReflectionProbe,
// BlueprotocolEnvMgr (+ its TimeOfDay / ZGlobalParamsMono: the day-night + global shader params), ColliderRootBase
// (its OnDisable moves the PhysX actors away — no raid collision in town). SubScene / SceneStaticObjectCollector are
// only LOGGED (the collector's static Instance is compared before / after: a hijack is reported, never "fixed").
// Teardown: replay Unload / window close / scene change / loading screen / Developer Mode off / dispose all reach
// RpMapRelease through UnloadReplay / RemoveReplayWindow. A release during loading cancels the token and keeps watching
// ("abandon") so a late completion is released at once; 60 s load timeout, 120 s abandon cap.
public sealed partial class Plugin
{
    private const long RpMapTimeoutMs = 60_000, RpMapAbandonMs = 120_000, RpMapPollMs = 100;

    private enum RpMapState { Off, Loading, Loaded, Failed, Abandon }
    private RpMapState _rpMap;
    private object? _rpMapTask, _rpMapSource;                 // boxed UniTask<int>, the rented ZCancelSource
    private uint _rpMapCancelTok;
    private int _rpMapToken;                                  // ZResLoader scene token (valid while Loaded)
    private long _rpMapStart, _rpMapPollAt;
    private bool _rpMapFrameOn;
    private IntPtr _rpMapCollectorBefore;
    private readonly List<int> _rpMapKnown = new(), _rpMapOurs = new(), _rpMapScanned = new();

    private bool RpMapBusy() => _rpMap is RpMapState.Loading or RpMapState.Loaded;

    private string RpMapStatus() => _rpMap switch
    {
        RpMapState.Loading => _loc.T("rm.mech.replay.map.loading"),
        RpMapState.Loaded  => _loc.T("rm.mech.replay.map.loaded"),
        RpMapState.Failed  => _loc.T("rm.mech.replay.map.failed"),
        RpMapState.Abandon => _loc.T("rm.mech.replay.map.releasing"),
        _ => _rpMapAddr.Length == 0 ? _loc.T("rm.mech.replay.map.none") : RpMapFromText(),
    };

    // "Clash! Twilight's Edge · from the recording" — made once per scene name / language, not per refresh.
    private string _rpMapFrom = "", _rpMapFromKey = "";
    private string? _rpMapFromLang;

    private string RpMapFromText()
    {
        if (ReferenceEquals(_rpMapFromKey, _rpSceneName) && string.Equals(_rpMapFromLang, _loc.Language, StringComparison.Ordinal)) return _rpMapFrom;
        _rpMapFromKey = _rpSceneName; _rpMapFromLang = _loc.Language;
        return _rpMapFrom = _loc.TFormat("rm.mech.replay.map.from", _rpSceneName);
    }

    // ── load ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void RpMapLoad()
    {
        if (!_devMode || _rp == null || _rpMapAddr.Length == 0 || _rpMap is RpMapState.Loading or RpMapState.Loaded or RpMapState.Abandon) return;
        if (!RpMapBind()) { _rpMap = RpMapState.Failed; return; }
        try
        {
            var loader = StellarInterop.GetSingleton(_rpMapLoaderType!) ?? throw new InvalidOperationException("ZResLoader instance null");
            var src = _rpMiRent!.Invoke(null, null) ?? throw new InvalidOperationException("ZCancelSource.Rent null");
            uint tok = (uint)_rpMiCreateToken!.Invoke(src, null)!;
            if (tok == 0) throw new InvalidOperationException("ZCancelSource token 0");
            RpMapLogState("before load");
            _rpMapKnown.Clear(); _rpMapOurs.Clear(); _rpMapScanned.Clear();
            int n = SceneManager.sceneCount;
            for (int i = 0; i < n; i++) _rpMapKnown.Add(SceneManager.GetSceneAt(i).handle);
            _rpMapCollectorBefore = RpMapCollectorPtr();
            _rpMapTask = _rpMiLoad!.Invoke(loader, new object?[] { _rpMapAddr, tok, _rpMapAdditive, true, 100, null, true, (byte)0 })
                         ?? throw new InvalidOperationException("LoadSceneAsync returned null");
            _rpMapSource = src; _rpMapCancelTok = tok;
            _rpMap = RpMapState.Loading;
            _rpMapStart = Environment.TickCount64; _rpMapPollAt = 0;
            SetRpMapFrame(true);
            _services.Log.Info($"[MechMap] LoadSceneAsync(\"{_rpMapAddr}\", token {tok}, Additive) started");
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechMap] load failed: {ex.InnerException?.Message ?? ex.Message}");
            _rpMap = RpMapState.Failed; _rpMapTask = null;
        }
    }

    private void SetRpMapFrame(bool on)
    {
        if (on == _rpMapFrameOn) return;
        _rpMapFrameOn = on;
        if (on) _services.Framework.Update += OnRpMapFrame;
        else    _services.Framework.Update -= OnRpMapFrame;
    }

    // Per frame only while Loading / Abandon. Scene watch every frame (Loading); the UniTask poll at ≤ 10 Hz.
    private void OnRpMapFrame(float dt)
    {
        try
        {
            if (_rpMap == RpMapState.Loading) RpMapWatchScenes();
            long now = Environment.TickCount64;
            if (now < _rpMapPollAt) return;
            _rpMapPollAt = now + RpMapPollMs;
            int st = _rpMapTask != null ? Convert.ToInt32(_rpMapStatus!.GetValue(_rpMapTask)) : 2;
            long age = now - _rpMapStart;
            if (st == 0)
            {
                if (_rpMap == RpMapState.Loading && age > RpMapTimeoutMs)
                {
                    _services.Log.Warning($"[MechMap] still loading after {RpMapTimeoutMs / 1000} s — cancelling");
                    RpMapCancel();
                    _rpMap = RpMapState.Abandon; _rpMapStart = now;
                }
                else if (_rpMap == RpMapState.Abandon && age > RpMapAbandonMs)
                {
                    _services.Log.Warning("[MechMap] cancelled load never finished — gave up watching it");
                    RpMapReset(RpMapState.Failed);
                }
                return;
            }
            if (st == 1)
            {
                var aw = _rpMiGetAwaiter!.Invoke(_rpMapTask, null);
                int token = Convert.ToInt32(aw!.GetType().GetMethod("GetResult", Type.EmptyTypes)!.Invoke(aw, null));
                if (_rpMap == RpMapState.Abandon)
                {
                    _services.Log.Info($"[MechMap] load finished after release was asked (scene token {token}) — releasing");
                    RpMapReleaseToken(token);
                    RpMapReset(RpMapState.Off);
                    return;
                }
                _rpMapToken = token;
                _rpMap = RpMapState.Loaded;
                SetRpMapFrame(false);
                RpMapWatchScenes();
                if (_rpMapScanned.Count == 0) RpMapScanLate();        // never seen by the frame watch → scan late
                _services.Log.Info($"[MechMap] loaded in {age} ms, scene token {token}, scenes {_rpMapScanned.Count}");
                RpMapLogState("after load");
                return;
            }
            _services.Log.Warning($"[MechMap] load ended with UniTaskStatus {st} after {age} ms");
            RpMapReset(_rpMap == RpMapState.Abandon ? RpMapState.Off : RpMapState.Failed);
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechMap] watch failed: {ex.InnerException?.Message ?? ex.Message}");
            RpMapCancel();
            RpMapReset(RpMapState.Failed);
        }
    }

    private void RpMapWatchScenes()
    {
        int n = SceneManager.sceneCount;
        for (int i = 0; i < n; i++)
        {
            var s = SceneManager.GetSceneAt(i);
            int h = s.handle;
            if (_rpMapKnown.Contains(h) || _rpMapScanned.Contains(h)) continue;
            if (!_rpMapOurs.Contains(h)) RpMapAdopt(s, h);  // new since the load started → ours, whatever its name
            if (!s.isLoaded) continue;
            _rpMapScanned.Add(h);
            RpMapScan(s);
        }
    }

    // Same rule as the frame watch (any handle not in the pre-load set), for a load that finished between two watches.
    private void RpMapScanLate()
    {
        int n = SceneManager.sceneCount;
        for (int i = 0; i < n; i++)
        {
            var s = SceneManager.GetSceneAt(i);
            int h = s.handle;
            if (!s.isLoaded || _rpMapScanned.Contains(h) || _rpMapKnown.Contains(h)) continue;
            if (!_rpMapOurs.Contains(h)) RpMapAdopt(s, h);
            _rpMapScanned.Add(h);
            RpMapScan(s);
        }
        if (_rpMapScanned.Count == 0)
            _services.Log.Warning($"[MechMap] load finished but no new Unity scene was found (scenes {n}) — nothing scanned / moved");
    }

    private void RpMapAdopt(Scene s, int h)
    {
        string name = s.name ?? "";                           // once per new handle
        bool match = _rpMapScene.Length > 0 && name.IndexOf(_rpMapScene, StringComparison.OrdinalIgnoreCase) >= 0;
        _rpMapOurs.Add(h);
        _services.Log.Info($"[MechMap] scene appeared: \"{name}\" (handle {h}, path \"{s.path}\")" +
                           (match ? "" : $" — name lacks \"{_rpMapScene}\"; taken as ours (new since the load started)"));
    }

    // ── release ───────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Unloads the raid map (Loaded), or cancels a load in flight and releases it when it lands (Loading).
    /// <paramref name="final"/>: the plugin / window is going away — no watcher survives, so a loaded-but-untokened
    /// scene falls back to Unity's own UnloadSceneAsync.</summary>
    private void RpMapRelease(string why, bool final = false)
    {
        try
        {
            switch (_rpMap)
            {
                case RpMapState.Loaded:
                    _services.Log.Info($"[MechMap] release ({why}), scene token {_rpMapToken}");
                    RpMapLogState("before unload");
                    RpMapReleaseToken(_rpMapToken);
                    RpMapLogState("after unload (same frame — Unity unloads async)");
                    RpMapReset(RpMapState.Off);
                    break;
                case RpMapState.Loading:
                case RpMapState.Abandon when final:
                    _services.Log.Info($"[MechMap] release ({why}) while loading — cancelling");
                    RpMapCancel();
                    if (final)
                    {
                        RpMapUnityUnloadOurs();
                        RpMapReset(RpMapState.Off);
                    }
                    else { _rpMap = RpMapState.Abandon; _rpMapStart = Environment.TickCount64; }
                    break;
                case RpMapState.Failed:
                    _rpMap = RpMapState.Off;
                    break;
            }
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechMap] release failed: {ex.InnerException?.Message ?? ex.Message}");
            RpMapReset(RpMapState.Off);
        }
    }

    private void RpMapReleaseToken(int token)
    {
        try
        {
            var loader = StellarInterop.GetSingleton(_rpMapLoaderType!);
            if (loader != null) _rpMiRelease!.Invoke(loader, new object[] { token });
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] ReleaseScene({token}) failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    private void RpMapCancel()
    {
        try { if (_rpMapSource != null && _rpMiCancelToken != null) _rpMiCancelToken.Invoke(_rpMapSource, new object[] { _rpMapCancelTok }); }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] CancelToken failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // Last resort (final release with no ZResLoader token): unload our loaded scenes through Unity directly.
    private void RpMapUnityUnloadOurs()
    {
        int n = SceneManager.sceneCount;
        for (int i = n - 1; i >= 0; i--)
        {
            var s = SceneManager.GetSceneAt(i);
            if (!_rpMapOurs.Contains(s.handle) || !s.isLoaded) continue;
            try { SceneManager.UnloadSceneAsync(s); _services.Log.Info($"[MechMap] Unity UnloadSceneAsync(handle {s.handle})"); }
            catch (Exception ex) { _services.Log.Warning($"[MechMap] UnloadSceneAsync failed: {ex.Message}"); }
        }
    }

    private void RpMapReset(RpMapState to)
    {
        RpTownRestore("raid map unloaded", raidGoing: true);  // Map.Town.cs: every release / failure path ends here
        SetRpMapFrame(false);
        RpMapForgetRoots();                                   // Map.Move.cs: the moved roots go with the scene
        _rpMap = to;
        _rpMapTask = null; _rpMapSource = null; _rpMapCancelTok = 0; _rpMapToken = 0;
    }

    // ── diagnostics ───────────────────────────────────────────────────────────────────────────────────────────────
    private void RpMapLogState(string when)
    {
        string additive = "?";
        try
        {
            var loader = StellarInterop.GetSingleton(_rpMapLoaderType!);
            var list = loader != null ? _rpMiGetAdditive!.Invoke(loader, null) : null;
            if (list != null) additive = Convert.ToString(list.GetType().GetProperty("Count")?.GetValue(list)) ?? "?";
        }
        catch (Exception ex) { additive = "err " + (ex.InnerException?.Message ?? ex.Message); }
        long gc = GC.GetTotalMemory(false);
        long ua = RpMapUnityAllocated();
        int scenes = -1;
        try { scenes = SceneManager.sceneCount; } catch { }
        _services.Log.Info($"[MechMap] {when}: Unity scenes {scenes}, ZResLoader additive {additive}, " +
                           $"managed {gc / (1024 * 1024)} MB, Unity allocated {(ua < 0 ? "?" : (ua / (1024 * 1024)).ToString())} MB");
    }

    // Separate + NoInlining: a stripped Profiler ICall throws here (catchable) instead of failing the caller's JIT.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RpMapUnityAllocated()
    {
        try { return UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong(); } catch { return -1; }
    }

    private IntPtr RpMapCollectorPtr()
    {
        try
        {
            var t = StellarInterop.FindType("Cutscene.SceneStaticObjectCollector");
            var v = t?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as Il2CppObjectBase;
            return v?.Pointer ?? IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }
}
