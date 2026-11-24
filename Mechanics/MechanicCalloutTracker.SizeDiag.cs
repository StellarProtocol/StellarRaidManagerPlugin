using System.Globalization;

namespace Stellar.RaidManager;

// [MechSize] telegraph size measurement (Developer Mode + "Telegraph sizes + warnings") (McSizeProbe.cs) — tracker side: the caster pose reader and "our constants"
// text printed next to every measurement, so the log compares them directly. LOG-ONLY (Rule 12): nothing measured
// here changes the drawing; values are baked into the constants after the user approves.
internal sealed partial class MechanicCalloutTracker
{
    private void BindSizeProbe()
    {
        McSizeProbe.Bind(_services.Log.Info);
        McSizeProbe.Pose = uuid =>
        {
            if (!TryEntPose(uuid, out float x, out float z, out float yaw)) return (false, default, float.NaN);
            float y = GetEntity(uuid) is { } o && TryReadPos(o, out var p, out _) ? p.y : float.NaN;   // display only
            return (true, new UnityEngine.Vector3(x, y, z), yaw);
        };
        McSizeProbe.Ours = SizeOurs;
    }

    private string SizeOurs(long showId)
    {
        static string N(float v) => float.IsNaN(v) ? "?" : v.ToString("0.##", CultureInfo.InvariantCulture);
        switch (showId)
        {
            case 1032002901:
                return $"GolemLineWidthM={N(GolemLineWidthM)} lock={N(GolemLineLockSec)}s dash={N(GolemLineDashSec)}s edge=±{N(GridEdgeX)}×±{N(GridEdgeZ)}";
            case 1033010601:
                return $"CannonLaserWidthM={N(CannonLaserWidthM)} lock={N(CannonLaserLockSec)}s fire={N(CannonLaserFireSec)}s edge=±{N(CannonEdge)}";
            default:   // 1031006701 / 829133 — Spin Fan
                var s = _spin;
                string wave = s == null ? "no wave" :
                    $"wave shapeYaw={N(s.ShapeYaw)} ({(s.Stopped ? "actual" : "predicted")}) predYaw={N(s.PredYaw)}";
                return $"SpinFanBlades={SpinFanBlades} SpinFanBladeDeg={N(SpinFanBladeDeg)} SpinFanOffsetDeg={N(SpinFanOffsetDeg)} " +
                       $"radius={N(SpinFanRadiusM)} {wave}";
        }
    }
}
