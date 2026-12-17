using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — "Hide town" › virtual cameras stay eligible (fix 12-17: free camera frozen with Hide town ON) ──────
// Cinemachine 2.9 only lets a brain consider virtual cameras whose GameObject LAYER is in the brain camera's cullingMask
// (CinemachineBrain priority queue + CinemachineCore.UpdateAllActiveVirtualCameras(layerMask, …) both filter by it). Hide
// town clears the world layers from that mask, so every vcam on DEFAULT (0) — the framework's "StellarFreeCamera" and most
// likely the game's own follow rigs — dropped out: the brain reported active vcam "none" and the real camera stood still.
// Fix: each vcam GameObject (not its children) that sits on a culled layer is moved to the keep layer, original recorded,
// and put back by RpTownRestore like the raid map's renderers.
// Cost: the count read is a bound delegate (no allocation). The list is walked only when the count changes, right after
// hiding starts / the free camera is acquired, and as a backstop every RpTownVcamEvery-th 400 ms check (a swap — one rig
// off, another on — keeps the count equal). A walk allocates one interop wrapper per vcam (a handful, ≤ every 2 s, dev-only).
public sealed partial class Plugin
{
    private const int RpTownVcamEvery = 5;                    // backstop walk every 5 × 400 ms = 2 s

    private static bool _rpVcamBound;
    private static Func<int>? _rpVcamCount;
    private static Func<int, Component>? _rpVcamAt;

    private readonly List<GameObject> _rpTownVGo = new();
    private readonly List<byte> _rpTownVGoLayer = new();
    private int _rpTownVcamSeen = -1, _rpTownVcamTicks;
    private bool _rpTownVcamLogged;

    // CinemachineCore.Instance (singleton for the process) → VirtualCameraCount / GetVirtualCamera(int) bound as delegates.
    // GetVirtualCamera returns CinemachineVirtualCameraBase (: MonoBehaviour) → bound to Func<int, Component> by return
    // type covariance. Cold: once per plugin session.
    private bool RpTownVcamBind()
    {
        if (_rpVcamBound) return _rpVcamCount != null;
        _rpVcamBound = true;
        try
        {
            var core = StellarInterop.FindType("Cinemachine.CinemachineCore");
            var inst = core?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var cnt = core?.GetProperty("VirtualCameraCount", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
            var at = core?.GetMethod("GetVirtualCamera", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
            if (inst == null || cnt == null || at == null)
            {
                _services.Log.Warning($"[MechMap] hide town: CinemachineCore unresolved (type {core != null}, instance {inst != null}, " +
                                      $"count {cnt != null}, GetVirtualCamera {at != null}) — virtual camera layers unchanged");
                return false;
            }
            _rpVcamCount = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), inst, cnt);
            _rpVcamAt = (Func<int, Component>)Delegate.CreateDelegate(typeof(Func<int, Component>), inst, at);
            return true;
        }
        catch (Exception ex)
        {
            _rpVcamCount = null; _rpVcamAt = null;
            _services.Log.Warning($"[MechMap] hide town: CinemachineCore bind failed ({ex.InnerException?.Message ?? ex.Message}) — " +
                                  "virtual camera layers unchanged");
            return false;
        }
    }

    /// <summary>Moves culled-layer vcam GameObjects to the keep layer. <paramref name="force"/>: walk now (hide start, free
    /// camera acquire); otherwise only on a count change or the backstop tick. No-op unless the town is hidden.</summary>
    private void RpTownVcams(bool force)
    {
        if (!_rpTownHidden || _rpTownKeep < 0 || !RpTownVcamBind()) return;
        try { RpTownVcamsWalk(force); }
        catch (Exception ex)                                   // never fatal: worst case the view stays frozen, as before
        {
            _services.Log.Warning($"[MechMap] hide town: virtual camera walk failed ({ex.InnerException?.Message ?? ex.Message})");
        }
    }

    private void RpTownVcamsWalk(bool force)
    {
        int n = _rpVcamCount!();
        if (!force && n == _rpTownVcamSeen && ++_rpTownVcamTicks < RpTownVcamEvery) return;
        _rpTownVcamSeen = n; _rpTownVcamTicks = 0;
        int cull = _rpTownCullBits, keep = _rpTownKeep, moved = 0;
        StringBuilder? names = null;
        for (int i = 0; i < n; i++)
        {
            var c = _rpVcamAt!(i);
            if (c == null) continue;
            var go = c.gameObject;
            int l = go.layer;
            if ((cull & (1 << l)) == 0) continue;              // already eligible (or already moved: l == keep)
            go.layer = keep;
            _rpTownVGo.Add(go); _rpTownVGoLayer.Add((byte)l);
            moved++;
            (names ??= new StringBuilder()).Append(names.Length == 0 ? "" : ", ").Append('"').Append(go.name).Append("\" ").Append(l);
        }
        if (!_rpTownVcamLogged)
        {
            _rpTownVcamLogged = true;
            _services.Log.Info($"[MechMap] hide town: {moved} virtual camera(s) moved to keep layer {keep} of {n} active " +
                               $"({(names != null ? names.ToString() : "none on a culled layer")})");
        }
        else if (moved > 0)
            _services.Log.Info($"[MechMap] hide town: +{moved} vcam(s) moved to keep layer {keep} ({names})");
    }

    // Called by RpTownRestore (every trigger). Destroyed vcams (raid map unloaded) count as gone.
    private void RpTownVcamsBack(ref int back, ref int gone)
    {
        RpTownLayersBack(_rpTownVGo, _rpTownVGoLayer, ref back, ref gone);
        _rpTownVGo.Clear(); _rpTownVGoLayer.Clear();
        _rpTownVcamSeen = -1; _rpTownVcamTicks = 0; _rpTownVcamLogged = false;
    }
}
