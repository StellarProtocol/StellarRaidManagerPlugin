using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Developer — LIVE READOUT (port of the Experiment settings window's MechDiagRow list) ──────────────────
//
// A recessed key/value box, one fixed-height line per row (so a long / empty value never changes the window height).
// Keys are localized; VALUES stay English (developer readout, like the [Mech*] log lines they mirror). The values are
// rebuilt at most 4×/s and only while the window is on screen (the first row's Func drives it): the tracker strings are
// formatted on demand there, never on the tracker's own tick. Dev-only window, so the ~20 small strings per rebuild are
// the accepted cost (Plugin-Performance-Rules §7: ≤10 Hz, skipped while hidden).
public sealed partial class Plugin
{
    private const float DevKeyW = 104f;
    private const long  DevReadoutMs = 250;

    private static readonly string[] DevReadoutKeys =
    {
        "rm.mech.dev.r.scene", "rm.mech.dev.r.supported", "rm.mech.dev.r.scanned", "rm.mech.dev.r.matched",
        "rm.mech.dev.r.effectIds", "rm.mech.dev.r.captures", "rm.mech.dev.r.casts", "rm.mech.dev.r.localPos",
        "rm.mech.dev.r.arena", "rm.mech.dev.r.regions", "rm.mech.dev.r.monsterIds", "rm.mech.dev.r.wideScan",
        "rm.mech.dev.r.floor", "rm.mech.dev.r.mapFps", "rm.mech.dev.r.map", "rm.mech.dev.r.clockBias",
        "rm.mech.dev.r.hitOffsets", "rm.mech.dev.r.buffSkew", "rm.mech.dev.r.clock", "rm.mech.dev.r.error",
    };

    private readonly string[] _devVals = new string[DevReadoutKeys.Length];
    private long _devValsAt = -10_000;

    private static readonly ColorRgba ReadoutWell = new(0f, 0f, 0f, 0.22f);   // sunken box, drawn translucent over the panel

    private HudElement BuildDevReadout()
    {
        var rows = new HudElement[DevReadoutKeys.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            int k = i;
            string key = DevReadoutKeys[i];
            rows[i] = new RowElement(new HudElement[]
            {
                new CellElement(FixedLine(() => _loc.T(key), () => MutedColor()), Width: DevKeyW),
                new CellElement(FixedLine(() => DevVal(k), () => TextColor()), Weight: 1f),
            }, Gap: 6f);
        }
        return new BubbleElement(new ColumnElement(rows, Gap: 2f))
        {
            FillColorFn = () => ReadoutWell, CornerRadius = TileRadius, PaddingX = 8f, PaddingY = 6f,
        };
    }

    private string DevVal(int i)
    {
        long now = Environment.TickCount64;
        if (now - _devValsAt >= DevReadoutMs) { _devValsAt = now; RefreshDevReadout(); }
        return _devVals[i] ?? string.Empty;
    }

    private void RefreshDevReadout()
    {
        var t = _mechTracker;
        try
        {
            _devVals[0]  = t.SceneId == 0 ? "?" : $"{t.SceneId} (framework: {t.FrameworkSceneId})";
            _devVals[1]  = t.SceneSupported ? $"yes — {t.SceneLabel}" : "no";
            _devVals[2]  = $"{t.EntitiesScanned} players, {t.MonstersScanned} mechanic monsters";
            _devVals[3]  = $"{t.MatchedBuffs} buffs → {t.RowCount} rows";
            _devVals[4]  = McBuffEffectPatch.Installed ? $"capturing ({McBuffEffectPatch.Captured} buff instances)"
                                                       : "not installed yet (installs in a supported scene)";
            _devVals[5]  = t.EffectCaptureText;
            _devVals[6]  = $"{t.CastsSeen} mechanic-monster skill casts seen";
            _devVals[7]  = t.LocalPosText;
            _devVals[8]  = t.ArenaLabel;
            _devVals[9]  = t.RegionsText;
            _devVals[10] = $"resolved {t.MonsterIdsText}";
            _devVals[11] = t.WideScanText;
            _devVals[12] = t.FloorText;
            _devVals[13] = MechMapFpsText;
            _devVals[14] = t.Map != null ? $"{t.Map.Dots.Count} dots, {t.MarkersFound} party markers"
                                         : "not shown (map off, or no view for this scene)";
            _devVals[15] = $"+{t.ClockBiasMs} ms";
            _devVals[16] = t.HitOffsetsText;
            _devVals[17] = "Server clock offset vs buffs: " + t.TimerSkewText;
            _devVals[18] = _services.CombatSnapshot.ServerNowMs >= 1_600_000_000_000L ? "server synced" : "not synced (full-duration fallback)";
            _devVals[19] = t.LastError.Length > 0 ? t.LastError
                         : !t.Enabled ? "tracker idle (turn on a Mechanic Callouts HUD or Death Recap)" : "-";
        }
        catch (Exception ex) { _devVals[19] = "readout: " + ex.Message; }
    }
}
