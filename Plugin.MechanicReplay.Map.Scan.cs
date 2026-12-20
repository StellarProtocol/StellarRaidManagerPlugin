using System;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime;
using Stellar.Abstractions.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Stellar.RaidManager;

// ── Mechanic Replay — raid map SPIKE: the one-shot scan / neutralise of the loaded scene + the reflection bind ─────
// (Plugin.MechanicReplay.Map.cs has the load / watch / release flow and the why; Map.Move.cs moves the scanned roots.)
// One GetComponentsInChildren(type, includeInactive: true) per root per probe type, ONCE when the scene reports loaded —
// never per tick. Types the plugin doesn't reference (URP Volume, AudioListener, game MonoBehaviours) are resolved by name
// (StellarInterop.FindType → Il2CppType.From); an unresolved type is logged as "n/a" and skipped.
public sealed partial class Plugin
{
    private sealed record RpMapProbe(string Label, string TypeName, bool Neutralise);

    private static readonly RpMapProbe[] RpMapProbes =
    {
        new("Renderer",                   "UnityEngine.Renderer",                 false),
        new("Light",                      "UnityEngine.Light",                    true),   // town lighting must stay
        new("Camera",                     "UnityEngine.Camera",                   true),
        new("AudioListener",              "UnityEngine.AudioListener",            true),
        new("Volume",                     "UnityEngine.Rendering.Volume",         true),   // URP post-process
        new("ReflectionProbe",            "UnityEngine.ReflectionProbe",          true),
        new("BlueprotocolEnvMgr",         "BlueprotocolEnvMgr",                   true),   // dump.cs 1638923 (global ns)
        new("BlueprotocolEnvTimeOfDay",   "BlueprotocolEnvTimeOfDay",             true),   // 1639199: day / night driver
        new("ZGlobalParamsMono",          "Bokura.Rendering.ZGlobalParamsMono",   true),   // 1139870: global shader params
        new("ColliderRootBase",           "Panda.Physx.ColliderRootBase",         true),   // 168623: raid colliders → live PhysX
        new("SubScene",                   "Unity.Scenes.SubScene",                false),  // 1768531: log only (ECS entity scene)
        new("SceneStaticObjectCollector", "Cutscene.SceneStaticObjectCollector",  false),  // 115620: log only (static Instance)
    };
    private static Il2CppSystem.Type?[]? _rpMapProbeTypes;
    private static Il2CppSystem.Type? _rpMapRendererType;

    private void RpMapScan(Scene s)
    {
        try
        {
            var roots = s.GetRootGameObjects();
            var found = new int[RpMapProbes.Length];
            var off = new int[RpMapProbes.Length];
            for (int r = 0; r < roots.Length; r++)
            {
                var root = roots[r];
                if (root == null) continue;
                for (int p = 0; p < RpMapProbes.Length; p++)
                {
                    var t = _rpMapProbeTypes![p];
                    if (t == null) continue;
                    var comps = root.GetComponentsInChildren(t, true);
                    found[p] += comps.Length;
                    if (!RpMapProbes[p].Neutralise) continue;
                    for (int c = 0; c < comps.Length; c++)
                        if (comps[c] != null && RpMapNeutralise(comps[c])) off[p]++;
                }
            }
            var sb = new StringBuilder();
            sb.Append($"[MechMap] scene \"{s.name}\" (handle {s.handle}): roots {roots.Length}");
            for (int p = 0; p < RpMapProbes.Length; p++)
            {
                sb.Append(", ").Append(RpMapProbes[p].Label).Append(' ');
                if (_rpMapProbeTypes![p] == null) { sb.Append("n/a"); continue; }
                sb.Append(found[p]);
                if (RpMapProbes[p].Neutralise) sb.Append(" (off ").Append(off[p]).Append(')');
            }
            _services.Log.Info(sb.ToString());

            IntPtr now = RpMapCollectorPtr();
            int collectors = found[RpMapProbes.Length - 1];
            if (collectors > 0 || now != _rpMapCollectorBefore)
                _services.Log.Warning($"[MechMap] SceneStaticObjectCollector: {collectors} in the raid scene; static Instance " +
                                      (now == _rpMapCollectorBefore ? "unchanged (town's kept)" : "CHANGED — the raid's Awake took it (town's lost; not restored)"));

            RpMapCineScan(roots);                              // Map.Cine.cs: the scene's own Cinemachine rigs off
            RpMapTrackRoots(roots);                          // Map.Move.cs: this scene's roots go onto the replay
            RpMapApplyOffset("scene \"" + s.name + "\" loaded");
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] scan failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // Disables the Behaviour; ALSO deactivates its GameObject when that subtree draws nothing (a pure camera / light /
    // env / collider holder). A GameObject that carries renderers stays active so the arena still shows.
    private bool RpMapNeutralise(Component c)
    {
        try
        {
            var b = c.TryCast<Behaviour>();
            if (b != null && b.enabled) b.enabled = false;
            var go = c.gameObject;
            if (go.activeSelf && go.GetComponentsInChildren(_rpMapRendererType!, true).Length == 0) go.SetActive(false);
            return true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] neutralise failed: {ex.Message}"); return false; }
    }

    // ── reflection (bound once; every call site is cold or a ≤ 10 Hz dev-only poll) ──────────────────────────────────
    private static bool _rpMapBound, _rpMapBindOk;
    private static Type? _rpMapLoaderType;
    private static MethodInfo? _rpMiLoad, _rpMiRelease, _rpMiGetAdditive, _rpMiRent, _rpMiCreateToken, _rpMiCancelToken, _rpMiGetAwaiter;
    private static PropertyInfo? _rpMapStatus;
    private static object? _rpMapAdditive;

    private bool RpMapBind()
    {
        if (_rpMapBound) return _rpMapBindOk;
        _rpMapBound = true;
        try
        {
            var loader = StellarInterop.FindType("ZResource.Loader.ZResLoader") ?? throw new InvalidOperationException("ZResLoader not found");
            var cancel = StellarInterop.FindType("ZUtil.ZCancelSource") ?? throw new InvalidOperationException("ZCancelSource not found");
            foreach (var mi in loader.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var p = mi.GetParameters();
                // dump.cs 1729541: (string address, uint token, LoadSceneMode, bool, int, IProgress<float>, bool, byte)
                if (mi.Name == "LoadSceneAsync" && p.Length == 8 && p[0].ParameterType == typeof(string) && p[1].ParameterType == typeof(uint))
                {
                    _rpMiLoad = mi;
                    _rpMapAdditive = Enum.ToObject(p[2].ParameterType, 1);            // LoadSceneMode.Additive — NEVER 0
                }
                else if (mi.Name == "ReleaseScene" && p.Length == 1 && p[0].ParameterType == typeof(int)) _rpMiRelease = mi;
                else if (mi.Name == "GetAdditiveScene" && p.Length == 0) _rpMiGetAdditive = mi;
            }
            if (_rpMiLoad == null || _rpMiRelease == null) throw new InvalidOperationException("LoadSceneAsync / ReleaseScene not found");
            _rpMiRent = cancel.GetMethod("Rent", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            _rpMiCreateToken = cancel.GetMethod("CreateToken", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            _rpMiCancelToken = cancel.GetMethod("CancelToken", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(uint) }, null);
            if (_rpMiRent == null || _rpMiCreateToken == null) throw new InvalidOperationException("ZCancelSource.Rent / CreateToken not found");
            var task = _rpMiLoad.ReturnType;                                           // UniTask<int>
            _rpMapStatus = task.GetProperty("Status", BindingFlags.Public | BindingFlags.Instance);
            _rpMiGetAwaiter = task.GetMethod("GetAwaiter", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (_rpMapStatus == null || _rpMiGetAwaiter == null) throw new InvalidOperationException($"{task.Name}.Status / GetAwaiter not found");
            _rpMapLoaderType = loader;

            _rpMapProbeTypes = new Il2CppSystem.Type?[RpMapProbes.Length];
            for (int i = 0; i < RpMapProbes.Length; i++)
            {
                try
                {
                    var t = StellarInterop.FindType(RpMapProbes[i].TypeName);
                    _rpMapProbeTypes[i] = t != null ? Il2CppType.From(t, false) : null;
                }
                catch { _rpMapProbeTypes[i] = null; }
            }
            _rpMapRendererType = _rpMapProbeTypes[0] ?? throw new InvalidOperationException("Renderer type unresolved");
            _rpMapBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] unavailable: {ex.Message}"); _rpMapBindOk = false; }
        return _rpMapBindOk;
    }
}
