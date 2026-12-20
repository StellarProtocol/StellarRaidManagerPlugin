using System;
using System.Reflection;
using Il2CppInterop.Runtime;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — free camera DIAGNOSTICS ("can't move after Load raid map", 12-17) ────────────────────────────────
// While the camera is held, one "[MechCam] diag" line per second tells the three failure shapes apart:
//   frames 0                    → ICameraControl.Frame isn't firing (framework driver / override lost)
//   frames > 0, no keys/RMB     → input isn't reaching the shield (or a text field holds focus: "typing" frames)
//   keys seen, pos moves, but the real camera position stays put / vcam ≠ StellarFreeCamera → another rig owns the view
// Runs on its own 1 Hz Every (NOT inside RpCamFrame — if frames stop, a per-frame logger would go silent too). Per frame
// RpCamFrame only bumps a few ints/floats (no allocation). The brain is resolved once per camera session; the 1 Hz line
// uses PropertyInfo.GetValue (a small allocation once a second, dev-only — acceptable per Plugin-Performance-Rules §7).
public sealed partial class Plugin
{
    private const string RpCamOwnVcam = "StellarFreeCamera";      // framework CinemachineCameraBackend's GameObject name

    private IDisposable? _rpCamDiagTick;
    private int _rpCamDiagFrames, _rpCamDiagTyping;
    private float _rpCamDiagDt;
    private bool _rpCamDiagMove, _rpCamDiagRmb, _rpCamDiagForeignWarned, _rpCamDiagBrainTried;
    private object? _rpCamDiagBrain;
    private static PropertyInfo? _rpCamPiActive, _rpCamPiSolo, _rpCamPiVcamGo;

    private void RpCamDiagStart()
    {
        _rpCamDiagFrames = _rpCamDiagTyping = 0; _rpCamDiagDt = 0f;
        _rpCamDiagMove = _rpCamDiagRmb = _rpCamDiagForeignWarned = _rpCamDiagBrainTried = false;
        _rpCamDiagBrain = null;
        _rpCamDiagTick ??= _services.Framework.Every(TimeSpan.FromSeconds(1), RpCamDiagTick);
    }

    private void RpCamDiagStop()
    {
        _rpCamDiagTick?.Dispose(); _rpCamDiagTick = null;
        _rpCamDiagBrain = null;
    }

    // Called by RpCamFrame — counters only.
    private void RpCamDiagFrame(float dt, bool typing, bool moveKey, bool rmb)
    {
        _rpCamDiagFrames++; _rpCamDiagDt += dt;
        if (typing) _rpCamDiagTyping++;
        if (moveKey) _rpCamDiagMove = true;
        if (rmb) _rpCamDiagRmb = true;
    }

    private void RpCamDiagTick()
    {
        if (_rpCam == null) { RpCamDiagStop(); return; }
        try
        {
            string vcam = RpCamDiagActiveVcam(out string vcamScene, out bool solo);
            var main = Camera.main;
            string real = main != null ? V(main.transform.position) : "no main camera";
            _services.Log.Info($"[MechCam] diag: frames {_rpCamDiagFrames} (dt sum {_rpCamDiagDt:0.00}, typing {_rpCamDiagTyping}), " +
                               $"keys {(_rpCamDiagMove ? "yes" : "no")}, RMB {(_rpCamDiagRmb ? "yes" : "no")}, pos {V(_rpCamPos)} " +
                               $"(leash d {(_rpCamPos - _rpCamLeashC).magnitude:0.0}/{RpCamLeash:0}), shown {V(_rpCamShownPos)}, " +
                               $"real cam {real}, brain vcam \"{vcam}\" ({vcamScene}){(solo ? ", SoloCamera SET" : "")}");
            if (!_rpCamDiagForeignWarned && vcam != RpCamOwnVcam && _rpCamDiagBrain != null)
            {
                _rpCamDiagForeignWarned = true;
                _services.Log.Warning($"[MechCam] another virtual camera owns the view while ours is held: \"{vcam}\" (scene {vcamScene})");
            }
        }
        catch (Exception ex) { _services.Log.Warning($"[MechCam] diag failed: {ex.InnerException?.Message ?? ex.Message}"); }
        _rpCamDiagFrames = _rpCamDiagTyping = 0; _rpCamDiagDt = 0f;
        _rpCamDiagMove = _rpCamDiagRmb = false;
    }

    // CinemachineBrain.ActiveVirtualCamera → ICinemachineCamera.VirtualCameraGameObject (dump.cs 1480792 / 1485727).
    private string RpCamDiagActiveVcam(out string scene, out bool solo)
    {
        scene = "-"; solo = false;
        if (!_rpCamDiagBrainTried) { _rpCamDiagBrainTried = true; RpCamDiagResolveBrain(); }
        if (_rpCamDiagBrain == null || _rpCamPiActive == null) return "no brain";
        if (_rpCamPiSolo?.GetValue(null) != null) solo = true;
        var active = _rpCamPiActive.GetValue(_rpCamDiagBrain);
        if (active == null) return "none";
        _rpCamPiVcamGo ??= active.GetType().GetProperty("VirtualCameraGameObject", BindingFlags.Public | BindingFlags.Instance);
        if (_rpCamPiVcamGo?.GetValue(active) is not GameObject go || go == null) return "?";
        scene = go.scene.name;
        return go.name;
    }

    // Once per camera session: the brain on Camera.main, else the first enabled brain in any scene (logs how many exist —
    // a second brain brought in by the raid scene would be news).
    private void RpCamDiagResolveBrain()
    {
        try
        {
            var mt = StellarInterop.FindType("Cinemachine.CinemachineBrain");
            if (mt == null) { _services.Log.Warning("[MechCam] diag: CinemachineBrain type not found"); return; }
            var it = Il2CppType.From(mt, false);
            _rpCamPiActive ??= mt.GetProperty("ActiveVirtualCamera", BindingFlags.Public | BindingFlags.Instance);
            _rpCamPiSolo ??= mt.GetProperty("SoloCamera", BindingFlags.Public | BindingFlags.Static);
            var all = UnityEngine.Object.FindObjectsOfType(it);
            Component? pick = Camera.main != null ? Camera.main.GetComponent(it) : null;
            string from = "Camera.main";
            if (pick == null)
            {
                from = "scene search";
                foreach (var o in all)
                {
                    var b = o?.TryCast<Behaviour>();
                    if (b != null && b.isActiveAndEnabled) { pick = b; break; }
                }
            }
            if (pick != null) _rpCamDiagBrain = Activator.CreateInstance(mt, pick.Pointer);
            _services.Log.Info($"[MechCam] diag: brains in scenes {all.Length}; using " +
                               (pick == null ? "none" : $"\"{pick.gameObject.name}\" ({pick.gameObject.scene.name}) via {from}"));
        }
        catch (Exception ex) { _services.Log.Warning($"[MechCam] diag: brain resolve failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }
}
