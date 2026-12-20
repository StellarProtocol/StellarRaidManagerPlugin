using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Developer — the window (approved prototype 2026-11-24) ────────────────────────────────────────────────
//
// ToolHeader ("Mechanic Developer", status "Scene <id> · <name> · supported/unsupported", ✕) over two top-aligned columns:
//   left  = RECORDER (Mode Mech | Replay, status, Start→Stop, Mark moment, Open recordings folder — prototype
//           rm-recorder-modes.html, 2026-12-17),
//           DIAGNOSTIC LOGS (Mechanic logs, Log unknown buffs, Telegraph sizes + warnings, Countdown vs game timers),
//           TUNING + TOOLS (Hit offsets → sub-window, Test map cycle, Replay recording → Mechanic Replay window,
//           Death Recap on/off + Open last);
//   right = LIVE READOUT (recessed key/value list, Plugin.MechanicDev.Readout.cs).
// Every row ends in "?" (the shared help popover). Rows never appear/disappear, so the window keeps its height.
// Label widths: the longest label in any locale ("Ukuran telegraf + peringatan" id ≈ 200 px bold-13) fits 210. The
// widest row (Death Recap: label 210 + chip 64 + pill 124 + ? 24 + 4 gaps) = 446 of the 450 px column interior.
public sealed partial class Plugin
{
    private const float DevWidth   = 920f;
    private const float DevColGap  = 8f;
    private const float DevLeftW   = 470f;
    private const float DevRightW  = DevWidth - 24f - DevColGap - DevLeftW;   // 418
    private const float DevLabelW  = 210f;
    private const float DevPillW   = 100f;   // Start / Stop / Mark / Open / Edit… / Open last label box ("Buka terakhir" id ≈ 95)
    private const float DevToolPillW = 196f; // "Edit…", test-map name, "Open last" label box

    private const string RecSection   = "rm.mech.dev.rec.title";
    private const string LogsSection  = "rm.mech.dev.logs.title";
    private const string ToolsSection = "rm.mech.dev.tools.title";

    private HelpTip DevTip(string titleKey, string section, string bodyKey)
        => new(titleKey, section, HelpText(bodyKey), () => _mechDevWindow);

    private HudElement BuildMechDevRoot()
    {
        Func<bool> rec = () => _mechTracker.Recording;
        return new ColumnElement(new HudElement[]
        {
            ToolHeader("callouts", () => _loc.T("rm.mech.dev.title"), DevStatus, () => _mechDevWindow?.SetVisible(false)),
            new RowElement(new HudElement[]
            {
                TopColumn(DevLeftW, 8f,
                    SectionPanel(() => _loc.T(RecSection), () => _loc.T("rm.mech.dev.rec.hint"),
                        // Mode: two option chips (house single-choice, like Size Small/Medium/Large). Locked while recording:
                        // the running mode stays shown selected, the other one recessed (rule 22: shown, not clickable).
                        SettingRow("rm.mech.dev.rec.mode", DevLabelW, DevTip("rm.mech.dev.rec.mode", RecSection, "rm.mech.dev.help.mode"),
                            null, false,
                            OptionChip(() => _loc.T("rm.mech.dev.rec.mode.mech"), () => !_mechTracker.ReplayMode, () => SetRecMode(false),
                                enabled: () => !_mechTracker.Recording || !_mechTracker.ReplayMode),
                            OptionChip(() => _loc.T("rm.mech.dev.rec.mode.replay"), () => _mechTracker.ReplayMode, () => SetRecMode(true),
                                enabled: () => !_mechTracker.Recording || _mechTracker.ReplayMode)),
                        new ConditionalElement(rec,
                            FixedLine(RecStatusText, () => _recText.Get(Menu.Danger, PanelColor(), PillMinContrast), bold: true),
                            FixedLine(RecStatusText, () => MutedColor())),
                        new RowElement(new HudElement[]
                        {
                            new ConditionalElement(rec,
                                DangerButton(() => _loc.T("rm.mech.dev.rec.stop"), ToggleRecording, DevPillW),
                                PrimaryButton(() => _loc.T("rm.mech.dev.rec.start"), ToggleRecording, DevPillW)),
                            NeutralButton(MarkLabel, () => _mechTracker.MarkMoment(), DevPillW, rec),
                            new SpacerElement(0f),
                            HelpDot(DevTip("rm.mech.dev.rec.title", RecSection, "rm.mech.dev.help.rec")),
                        }, Gap: RowGap),
                        SettingRow("rm.mech.dev.rec.folder", DevLabelW, DevTip("rm.mech.dev.rec.folder", RecSection, "rm.mech.dev.help.folder"),
                            null, false, NeutralButton(() => _loc.T("rm.mech.dev.open"), OpenRecordingsFolder, DevPillW))),
                    SectionPanel(() => _loc.T(LogsSection), () => _loc.T("rm.mech.dev.logs.hint"),
                        DevChipRow("rm.mech.dev.logs.mech", "rm.mech.dev.help.logs", () => _devLogs,
                            v => SetDevSwitch("mechdev_logs", ref _devLogs, v)),
                        DevChipRow("rm.mech.dev.logs.unknown", "rm.mech.dev.help.unknown", () => _devUnknown,
                            v => SetDevSwitch("mechdev_unknown", ref _devUnknown, v)),
                        DevChipRow("rm.mech.dev.logs.telegraph", "rm.mech.dev.help.telegraph", () => _devTelegraph,
                            v => SetDevSwitch("mechdev_telegraph", ref _devTelegraph, v)),
                        DevChipRow("rm.mech.dev.logs.timer", "rm.mech.dev.help.timer", () => _devTimer,
                            v => SetDevSwitch("mechdev_timer", ref _devTimer, v))),
                    SectionPanel(() => _loc.T(ToolsSection), null,
                        SettingRow("rm.mech.dev.tools.hit", DevLabelW, DevTip("rm.mech.dev.tools.hit", ToolsSection, "rm.mech.dev.help.hit"),
                            null, false, NeutralButtonAt(() => _loc.T("rm.mech.dev.edit"), OpenHitOffsets, DevPillW)),
                        SettingRow("rm.mech.dev.tools.testMap", DevLabelW, DevTip("rm.mech.dev.tools.testMap", ToolsSection, "rm.mech.dev.help.testMap"),
                            null, false, NeutralButton(TestMapPillText, NextTestMap, DevToolPillW - 24f)),
                        SettingRow("rm.mech.dev.tools.replay", DevLabelW, DevTip("rm.mech.dev.tools.replay", ToolsSection, "rm.mech.dev.help.replay"),
                            null, false, NeutralButton(() => _loc.T("rm.mech.dev.open"), OpenReplay, DevPillW)),   // Plugin.MechanicReplay*.cs
                        SettingRow("rm.mech.dev.tools.deathRecap", DevLabelW, DevTip("rm.mech.dev.tools.deathRecap", ToolsSection, "rm.mech.dev.help.deathRecap"),
                            null, false, OnOffChip(() => _drOn, SetDeathRecapOn),
                            NeutralButton(() => _loc.T("rm.mech.dev.openLast"), OpenLastRecap, DevPillW, () => _drOn)))),
                TopColumn(DevRightW, 8f,
                    SectionPanel(() => _loc.T("rm.mech.dev.readout.title"), () => _loc.T("rm.mech.dev.readout.hint"),
                        BuildDevReadout())),             // Plugin.MechanicDev.Readout.cs
            }, Gap: DevColGap),
        }, Gap: 10f);
    }

    private HudElement DevChipRow(string labelKey, string helpKey, Func<bool> get, Action<bool> set)
        => SettingRow(labelKey, DevLabelW, DevTip(labelKey, LogsSection, helpKey), null, false, OnOffChip(get, set));

    private readonly ContrastCache _recText = new();

    // ── header status "Scene 13023 · <name> · supported" — re-made only when the scene / support / language changes ──
    private int _devStatusScene = -1;
    private bool _devStatusSupported;
    private string? _devStatusLang;
    private string _devStatus = string.Empty;

    private string DevStatus()
    {
        int scene = _mechTracker.SceneId;
        bool sup = _mechTracker.SceneSupported;
        var lang = _loc.Language;
        if (scene == _devStatusScene && sup == _devStatusSupported && string.Equals(lang, _devStatusLang, StringComparison.Ordinal))
            return _devStatus;
        _devStatusScene = scene; _devStatusSupported = sup; _devStatusLang = lang;
        string name = "";
        try { name = scene != 0 ? _services.GameData.World.GetScene(scene)?.Name ?? "" : ""; } catch { }
        _devStatus = _loc.TFormat("rm.mech.dev.status", scene == 0 ? "?" : scene.ToString(), name.Length > 0 ? name : "-",
            _loc.T(sup ? "rm.mech.dev.supported" : "rm.mech.dev.unsupported"));
        return _devStatus;
    }

    // ── recorder status: idle "idle, N files in mechrec\" / recording "REC hh:mm:ss · N ev · X MB" — once a second ──
    // X = the size on disk (compressed; MechRecWriter updates it at every ~2 s flush).
    private long _recTextSec = -1;
    private bool _recTextRec;
    private int _recTextFiles = -1;
    private string? _recTextLang;
    private string _recTextCache = string.Empty;

    private string RecStatusText()
    {
        bool rec = _mechTracker.Recording;
        long sec = rec ? (long)_mechTracker.RecordingElapsed.TotalSeconds : -1;
        int files = rec ? -1 : RecordingFileCount();
        var lang = _loc.Language;
        if (rec == _recTextRec && sec == _recTextSec && files == _recTextFiles && string.Equals(lang, _recTextLang, StringComparison.Ordinal))
            return _recTextCache;
        _recTextRec = rec; _recTextSec = sec; _recTextFiles = files; _recTextLang = lang;
        if (!rec) _recTextCache = _loc.TFormat("rm.mech.dev.rec.idle", files);
        else
        {
            string mb = (_mechTracker.RecordingBytes / (1024.0 * 1024.0)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            _recTextCache = _loc.TFormat("rm.mech.dev.rec.status", _mechTracker.RecordingElapsed.ToString(@"hh\:mm\:ss"),
                _mechTracker.RecordingEvents, mb)
                + (_mechTracker.RecordingError is { } err ? " · " + err : "");
        }
        return _recTextCache;
    }

    // "Mark moment" while idle (recessed), "Mark #N" (the next mark's number) while recording.
    private int _markLabelN = -1;
    private string? _markLabelLang;
    private string _markLabel = string.Empty;

    private string MarkLabel()
    {
        int n = _mechTracker.Recording ? _mechTracker.RecordingMarks + 1 : 0;
        var lang = _loc.Language;
        if (n == _markLabelN && string.Equals(lang, _markLabelLang, StringComparison.Ordinal)) return _markLabel;
        _markLabelN = n; _markLabelLang = lang;
        _markLabel = n == 0 ? _loc.T("rm.mech.dev.rec.mark") : _loc.TFormat("rm.mech.dev.rec.markN", n);
        return _markLabel;
    }

    // "<test view name> · next" — the view names stay English (developer preview list, like the readout values).
    private int _testPillIdx = -1;
    private string? _testPillLang;
    private string _testPill = string.Empty;

    private string TestMapPillText()
    {
        var lang = _loc.Language;
        if (_devTestIdx == _testPillIdx && string.Equals(lang, _testPillLang, StringComparison.Ordinal)) return _testPill;
        _testPillIdx = _devTestIdx; _testPillLang = lang;
        _testPill = _loc.TFormat("rm.mech.dev.testMapNext", TestMapName);
        return _testPill;
    }
}
