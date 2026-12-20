using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Il2CppInterop.Runtime;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — raid map: the scene's OWN camera rigs (free-camera "can't move after Load raid map" bug, 12-17) ──
// The free camera is a framework Cinemachine vcam at priority 10000 on a DontDestroyOnLoad "StellarFreeCamera". It flies
// before the map loads and freezes after, so the raid scene is suspected of bringing its own Cinemachine rig: a vcam
// (priority above ours, or a SoloCamera), a CinemachineBrain, or a PlayableDirector whose Cinemachine track overrides the
// brain through ICameraOverrideStack — an override BEATS every priority. All three are disabled here (plus an Animator on
// a camera object: an intro fly-through that keeps animating a vcam/camera transform). Types come from interop
// Cinemachine.dll (Cinemachine 2.9: namespace "Cinemachine") and Unity.Timeline/UnityEngine.DirectorModule, resolved by
// name. "Camera"-named MonoBehaviours are only LOGGED (top 10 type names) — the game's camera zones / triggers could
// re-drive CameraManager, but disabling unknown game scripts blind could break the arena itself.
// Cold: one GetComponentsInChildren per root per type, ONCE when the scene reports loaded (same rule as Map.Scan.cs).
public sealed partial class Plugin
{
    private static bool _rpCineBound;
    private static Il2CppSystem.Type? _rpCineVcamT, _rpCineBrainT, _rpCineDirectorT, _rpCineAnimatorT, _rpCineCameraT, _rpCineMonoT;

    private static Il2CppSystem.Type? RpCineType(string name)
    {
        try { var t = StellarInterop.FindType(name); return t != null ? Il2CppType.From(t, false) : null; }
        catch { return null; }
    }

    private void RpMapCineScan(GameObject[] roots)
    {
        try
        {
            if (!_rpCineBound)
            {
                _rpCineBound = true;
                _rpCineVcamT     = RpCineType("Cinemachine.CinemachineVirtualCameraBase");   // dump.cs 1485250 (abstract base)
                _rpCineBrainT    = RpCineType("Cinemachine.CinemachineBrain");               // 1480792
                _rpCineDirectorT = RpCineType("UnityEngine.Playables.PlayableDirector");
                _rpCineAnimatorT = RpCineType("UnityEngine.Animator");
                _rpCineCameraT   = RpCineType("UnityEngine.Camera");
                _rpCineMonoT     = RpCineType("UnityEngine.MonoBehaviour");
            }
            var vcams = new List<string>();
            int vcamOff = 0, brains = 0, directors = 0, camAnims = 0;
            var camTypes = new Dictionary<string, int>();
            for (int r = 0; r < roots.Length; r++)
            {
                var root = roots[r];
                if (root == null) continue;
                if (_rpCineVcamT != null)
                    foreach (var c in root.GetComponentsInChildren(_rpCineVcamT, true))
                    {
                        if (c == null) continue;
                        if (vcams.Count < 10) vcams.Add(c.gameObject.name + " [" + c.GetIl2CppType().Name + "]");
                        if (RpCineDisable(c)) vcamOff++;
                    }
                if (_rpCineBrainT != null)
                    foreach (var c in root.GetComponentsInChildren(_rpCineBrainT, true))
                        if (c != null && RpCineDisable(c)) brains++;
                if (_rpCineDirectorT != null)
                    foreach (var c in root.GetComponentsInChildren(_rpCineDirectorT, true))
                    {
                        if (c == null) continue;
                        RpCineStopDirector(c);
                        if (RpCineDisable(c)) directors++;
                    }
                if (_rpCineCameraT != null && _rpCineAnimatorT != null)
                    foreach (var cam in root.GetComponentsInChildren(_rpCineCameraT, true))
                    {
                        var an = cam == null ? null : cam.gameObject.GetComponent(_rpCineAnimatorT);
                        if (an != null && RpCineDisable(an)) camAnims++;
                    }
                if (_rpCineMonoT != null)
                    foreach (var c in root.GetComponentsInChildren(_rpCineMonoT, true))
                    {
                        if (c == null) continue;
                        string tn = c.GetIl2CppType().FullName;
                        if (tn.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        camTypes[tn] = camTypes.TryGetValue(tn, out int n) ? n + 1 : 1;
                    }
            }
            var sb = new StringBuilder("[MechMap] camera rigs: vcams ");
            sb.Append(_rpCineVcamT == null ? "n/a" : vcamOff.ToString()).Append(" off");
            if (vcams.Count > 0) sb.Append(" (").Append(string.Join(", ", vcams)).Append(')');
            sb.Append(", brains ").Append(_rpCineBrainT == null ? "n/a" : brains.ToString()).Append(" off");
            sb.Append(", PlayableDirectors ").Append(_rpCineDirectorT == null ? "n/a" : directors.ToString()).Append(" off");
            sb.Append(", camera Animators ").Append(camAnims).Append(" off");
            sb.Append("; Camera-named scripts (log only): ");
            if (camTypes.Count == 0) sb.Append("none");
            else sb.Append(string.Join(", ", camTypes.OrderByDescending(kv => kv.Value).Take(10).Select(kv => kv.Key + " ×" + kv.Value)));
            _services.Log.Info(sb.ToString());
            _rpCamDiagBrainTried = false;                      // Camera.Diag.cs: re-pick the brain after the scene arrived
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] camera-rig scan failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // PlayableDirector.Stop() by reflection (UnityEngine.DirectorModule isn't referenced) — cold, once per director.
    private static void RpCineStopDirector(Component c)
    {
        try
        {
            var t = StellarInterop.FindType("UnityEngine.Playables.PlayableDirector");
            var stop = t?.GetMethod("Stop", Type.EmptyTypes);
            if (stop != null) stop.Invoke(Activator.CreateInstance(t!, c.Pointer), null);
        }
        catch { }
    }

    // Behaviour off only — the GameObject stays (a vcam may share it with renderers / arena logic).
    private bool RpCineDisable(Component c)
    {
        try
        {
            var b = c.TryCast<Behaviour>();
            if (b == null) return false;
            if (b.enabled) b.enabled = false;
            return true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] camera-rig disable failed: {ex.Message}"); return false; }
    }
}
