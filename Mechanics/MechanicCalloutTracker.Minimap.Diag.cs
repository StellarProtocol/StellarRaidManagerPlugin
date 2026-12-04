using System.Globalization;
using System.Text;
using UnityEngine;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// Minimap developer readout + log (the readout/log half of Experiment's MechanicCalloutTracker.Minimap.Diag.cs; the
// behaviour half is Arena.cs). The Mechanic Developer window shows the local world position, the arena + how it was
// chosen, and the region count with the first region's world centre → projected pixel box (and whether it's clipped /
// entirely off-canvas — an off-canvas region rasterises to nothing, so it must be visible here rather than silently
// lost). With "Mechanic logs" on, a [MechMinimap] line is written once per arena change and once per new region set,
// and the local position once on raid entry. DescribeMap runs only while Developer Mode is on (McDiag.Readout).
internal sealed partial class MechanicCalloutTracker
{
    public int MapPx { get; set; } = 300;                 // painter canvas size (projected-rect readout)
    public int MapUserQuarters { get; set; }              // user "Map rotation" (so the projected rects match the painter)

    private int    _arenaViaId;
    private string _arenaViaKind = "-";
    private string _reefVia = "-";
    private bool   _raidEntryLogged;
    private string _lastMapLog = "";

    public string ArenaLabel => _scene?.Kind switch
    {
        SceneKind.Raid    => $"{_raidArena} via {_arenaViaKind}{(_arenaViaId != 0 ? _arenaViaId.ToString(CultureInfo.InvariantCulture) : "")}",
        SceneKind.SeaReef => _reefVia,
        null              => "-",
        _                 => "single arena",
    };
    public string LocalPosText => _hasLocalPos ? Fmt(_localPos) : "unknown";
    public string RegionsText { get; private set; } = "-";

    private static string F1(float v) => v.ToString("0.0", CultureInfo.InvariantCulture);
    private static string Fmt(Vector3 p) => $"({F1(p.x)}, {F1(p.y)}, {F1(p.z)})";

    private void LogRaidEntry()
    {
        if (!_hasLocalPos || _raidEntryLogged) return;
        _raidEntryLogged = true;
        McDiag.Info($"[MechMinimap] raid scene {SceneId} entry: local pos={Fmt(_localPos)} (upstream ring Y≈150, grid Y≈400)");
    }

    private void ResetMapDiag() { _raidEntryLogged = false; _lastMapLog = ""; RegionsText = "-"; _arenaViaKind = "-"; _arenaViaId = 0; }

    // Readout + change-gated log line for the freshly built view.
    private void DescribeMap()
    {
        var p = MinimapProjector.For(_map, MapPx, MapUserQuarters);
        int off = 0;
        foreach (var r in _map.Regions)
            if (r.Kind == MinimapRegionKind.Rect && p.RectPx(r).Clip == 2) off++;

        string first = "none", clipped = "-";
        if (_map.Regions.Count > 0)
        {
            var r = _map.Regions[0];
            if (r.Kind == MinimapRegionKind.Rect)
            {
                var (x, y, w, h, clip) = p.RectPx(r);
                first = $"({F1(r.X)},{F1(r.Z)})->px({F1(x)},{F1(y)},{F1(w)},{F1(h)})";
                clipped = clip == 0 ? "false" : clip == 1 ? "partial" : "OFF-CANVAS";
            }
            else first = $"{r.Kind} at ({F1(r.X)},{F1(r.Z)})";
        }
        RegionsText = _map.Regions.Count == 0 ? "0"
            : $"{_map.Regions.Count} ({off} off-canvas); first {first} clipped={clipped}";
        if (!McDiag.Logs) return;

        // Log once per arena change and once per new region set (signature = kind/centre/colour/label of each).
        var sig = new StringBuilder($"{SceneId}|{ArenaLabel}|");
        foreach (var r in _map.Regions) sig.Append(r.Kind).Append(r.X).Append(',').Append(r.Z).Append(',').Append(r.Color).Append(r.Label).Append(';');
        string key = sig.ToString();
        if (key == _lastMapLog) return;
        _lastMapLog = key;
        McDiag.Info($"[MechMinimap] scene={SceneId} arena={ArenaLabel} pos={LocalPosText} " +
                    $"regions={_map.Regions.Count} offCanvas={off} first={first} clipped={clipped}");
    }
}
