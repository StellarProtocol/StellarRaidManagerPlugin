using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// [MechSize] telegraph size measurement (Developer Mode + "Telegraph sizes + warnings") (McSizeProbe.cs) — tracker side:
// the any-scene gate/tick, the caster pose + BaseId readers, and the "our constants" text printed next to the raid
// measurements, so the log compares them directly. LOG-ONLY (Rule 12): nothing measured here changes the drawing;
// values are baked into the constants after the user approves.
//
// Runs on its OWN 10 Hz tick (not Poll): Poll only runs while a callout feature is enabled and returns early in every
// scene the callouts don't know — exactly the new dungeons we want sizes for. The tick exists only while the switch is
// on (Developer Mode off ⇒ McDiag.Telegraph false ⇒ disposed), so a normal player never pays for it.
internal sealed partial class MechanicCalloutTracker
{
    private IDisposable? _sizeTick;

    /// <summary>Starts / stops the any-scene [MechSize] tick to match McDiag.Telegraph, then uninstalls the hook if
    /// nothing needs it any more. Called by the plugin after any developer switch / mode change.</summary>
    public void ApplyTelegraphDiag()
    {
        if (McDiag.Telegraph) _sizeTick ??= _services.Framework.Every(TimeSpan.FromMilliseconds(100), SizeTick);
        else StopSizeTick();
        ReleaseWarnPatchIfUnused();
    }

    private void StopSizeTick()
    {
        _sizeTick?.Dispose(); _sizeTick = null;
        McWarnPatch.SizeActive = false;
        McSizeProbe.Reset();                       // pending follow-ups hold pooled ShowInfo references
    }

    // World + not loading: hook installed (lazy, once), probe armed, follow-ups read. Elsewhere disarmed — a load
    // recycles every pooled ShowInfo, so pending follow-ups are dropped rather than read against reused instances.
    private void SizeTick()
    {
        try
        {
            if (_services.ClientState.Phase != GamePhase.World
                || (_services.ClientState.UiState & GameUIState.Loading) != 0)
            {
                if (McWarnPatch.SizeActive) { McWarnPatch.SizeActive = false; McSizeProbe.Reset(); }
                return;
            }
            if (!EnsureApi()) return;
            EnsureWarnPatch();
            McWarnPatch.SizeActive = true;
            McSizeProbe.Tick();
        }
        catch (Exception ex) { LogErrOnce("[MechSize] tick: " + (ex.InnerException?.Message ?? ex.Message)); }
    }

    private void BindSizeProbe()
    {
        McSizeProbe.Bind(_services.Log.Info);
        McSizeProbe.Pose = SizePose;
        McSizeProbe.BaseOf = RecBaseOf;            // Recorder.Warn.cs: recorder cache first, else one live read
        McSizeProbe.Ours = SizeOurs;
    }

    // Caster pose for [MechSize] and the recorder's warn event: the scan snapshot when the entity is in it, else one
    // live read (any scene — the snapshot is empty outside the callout scenes). Yaw = rendered model yaw (NaN if unknown).
    private (bool Ok, Vector3 Pos, float Yaw) SizePose(long uuid)
    {
        object? go;
        Vector3 p;
        if (Ent(uuid) is { HasPos: true } e) { p = e.Pos; go = e.GoComp; }
        else if (uuid == 0 || GetEntity(uuid) is not { } obj || !TryReadPos(obj, out p, out go)) return (false, default, float.NaN);
        return (true, p, TryGoYaw(go, out float y) ? y : float.NaN);
    }

    // Raid ids only; "" = not ours (McSizeProbe prints nothing for it).
    private string SizeOurs(long showId)
    {
        static string N(float v) => float.IsNaN(v) ? "?" : v.ToString("0.##", CultureInfo.InvariantCulture);
        switch (showId)
        {
            case 1032002901:
                return $"GolemLineWidthM={N(GolemLineWidthM)} lock={N(GolemLineLockSec)}s dash={N(GolemLineDashSec)}s edge=±{N(GridEdgeX)}×±{N(GridEdgeZ)}";
            case 1033010601:
                return $"CannonLaserWidthM={N(CannonLaserWidthM)} lock={N(CannonLaserLockSec)}s fire={N(CannonLaserFireSec)}s edge=±{N(CannonEdge)}";
            case 1031006701:
            case 829133:   // Spin Fan
                var s = _spin;
                string wave = s == null ? "no wave" :
                    $"wave shapeYaw={N(s.ShapeYaw)} ({(s.Stopped ? "actual" : "predicted")}) predYaw={N(s.PredYaw)}";
                return $"SpinFanBlades={SpinFanBlades} SpinFanBladeDeg={N(SpinFanBladeDeg)} SpinFanOffsetDeg={N(SpinFanOffsetDeg)} " +
                       $"radius={N(SpinFanRadiusM)} {wave}";
            default:
                return "";
        }
    }
}
