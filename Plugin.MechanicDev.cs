using System;
using System.Diagnostics;
using System.IO;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Developer — the Developer Mode gate + state (UI approved 2026-11-24) ─────────────────────────────────
//
// Everything the Experiment diagnostics lab had for Mechanic Callouts now lives here, and ONLY while the framework's
// Developer Mode is on (IFramework.DeveloperMode / DeveloperModeChanged): the Mechanic Recorder, the diagnostic log
// switches (McDiag), hit-offset overrides, the minimap test views, the live readout, and Death Recap.
//
// User rules (2026-11-24):
//   • Every developer switch defaults OFF (Mechanic logs, Log unknown buffs, Telegraph sizes + warnings, Countdown vs
//     game timers, Death Recap). The recorder Mode (a recording option, inert without a recording) defaults to Replay.
//   • Developer Mode OFF — at startup or switched off later — turns every switch OFF and SAVES it off, stops a running
//     recording ("developer mode off"), uninstalls the telegraph hook and removes the developer windows + Death Recap
//     overlay. Switching Developer Mode back on restores NOTHING: everything starts off again. The recorder Mode keeps
//     its value; stored hit-offset overrides (mechhit_*) are kept but ignored while Developer Mode is off.
//   • Normal players pay ~nothing: no windows registered, no hotkey declared, no Harmony hook, no combat subscription,
//     no per-frame work (Plugin-Performance-Rules §7). The only cost is a handful of static bool reads in the engine.
//
// Config keys (plugin "settings" section): mechdev_logs / mechdev_unknown / mechdev_telegraph / mechdev_timer /
// mechdev_rec_mode ("mech" | "replay"), deathrecap_enabled / deathrecap_auto_open (Plugin.DeathRecap.cs), mechhit_<key> (HitOffset.Dev.cs).
// Windows: raidmanager.mech.dev (this tool, Plugin.MechanicDev.Ui.cs), raidmanager.mech.hitoffsets
// (Plugin.MechanicHitOffsets.cs), raidmanager.deathrecap(.session) (Plugin.DeathRecap*.cs), raidmanager.mech.replay
// (Mechanic Replay, Plugin.MechanicReplay*.cs).
public sealed partial class Plugin
{
    private bool _devMode;                                   // framework Developer Mode, followed live
    private bool _devLogs, _devUnknown, _devTelegraph, _devTimer;   // switches (effective only with _devMode)
    private IWindowControl? _mechDevWindow;                  // null while Developer Mode is off (not registered)
    private WindowCenterer? _mechDevCenter;
    private IDisposable? _mechRecHotkey;
    private Action<bool>? _onDevModeChanged;
    private int _devTestIdx;                                 // MinimapTestViews.All index ("Test map" pill)

    private void InitMechanicDev()
    {
        _mechTracker.Cfg = _cfg;
        _mechTracker.ReplayMode = !string.Equals(_cfg.Get<string>("mechdev_rec_mode", "replay"), "mech", StringComparison.Ordinal);
        _devLogs      = _cfg.Get<bool>("mechdev_logs", false);
        _devUnknown   = _cfg.Get<bool>("mechdev_unknown", false);
        _devTelegraph = _cfg.Get<bool>("mechdev_telegraph", false);
        _devTimer     = _cfg.Get<bool>("mechdev_timer", false);
        LoadDeathRecapSettings();                            // Plugin.DeathRecap.cs

        bool dev;
        try { dev = _services.Framework.DeveloperMode; } catch { dev = false; }
        _onDevModeChanged = OnDevModeChanged;
        try { _services.Framework.DeveloperModeChanged += _onDevModeChanged; } catch { }
        SetDevMode(dev);
    }

    private void DisposeMechanicDev()
    {
        try { if (_onDevModeChanged != null) _services.Framework.DeveloperModeChanged -= _onDevModeChanged; } catch { }
        _mechRecHotkey?.Dispose(); _mechRecHotkey = null;
        _mechDevCenter?.Stop(); _hitCenter?.Stop();
        DisposeDeathRecap();
        RemoveDevWindows();
        McDiag.Logs = McDiag.Unknown = McDiag.Telegraph = McDiag.Timer = McDiag.Readout = false;
        McPerf.Armed = false;
    }

    // Main thread (framework contract).
    private void OnDevModeChanged(bool on)
    {
        try { SetDevMode(on); }
        catch (Exception ex) { _services.Log.Warning($"[RaidManager] developer mode switch failed: {ex.Message}"); }
    }

    private void SetDevMode(bool on)
    {
        _devMode = on;
        if (!on)
        {
            // Rule: off ⇒ every switch off AND saved off (nothing comes back with Developer Mode).
            _devLogs = _devUnknown = _devTelegraph = _devTimer = false;
            _drOn = false;
            _cfg.Set<bool>("mechdev_logs", false); _cfg.Set<bool>("mechdev_unknown", false);
            _cfg.Set<bool>("mechdev_telegraph", false); _cfg.Set<bool>("mechdev_timer", false);
            _cfg.Set<bool>("deathrecap_enabled", false);
            _cfg.Save();
            if (_mechTracker.Recording) _mechTracker.StopRecording("developer mode off");
            _mechRecHotkey?.Dispose(); _mechRecHotkey = null;
            _devTestIdx = 0;
            _mechMapPaintedVersion = int.MinValue;           // layout-edit preview back to the raid sample
            RemoveDevWindows();
        }
        else
        {
            RegisterDevWindows();
            // Registered UNBOUND (null default key) — the user assigns it in the hotkey settings. Developer Mode only, so
            // normal players never see the action in their list.
            _mechRecHotkey ??= _services.Hotkeys.DeclareAction(
                new HotkeyAction("raidmanager.mechrec.mark", _loc.T("rm.mech.dev.hotkey.mark"), null),
                () => _mechTracker.MarkMoment());
        }
        ApplyDevSwitches();
    }

    // Recomputes every effective flag from Developer Mode × the switches. Called on any switch / mode change.
    private void ApplyDevSwitches()
    {
        McDiag.Readout   = _devMode;
        McDiag.Logs      = _devMode && _devLogs;
        McDiag.Unknown   = _devMode && _devUnknown;
        McDiag.Telegraph = _devMode && _devTelegraph;
        McDiag.Timer     = _devMode && _devTimer;
        McPerf.Armed     = McDiag.Logs;                      // [MechPerf] window with the general logs
        _mechTracker.HitOverridesOn = _devMode;              // stored overrides apply only in Developer Mode
        _mechTracker.CarriersOn = DeathRecapActive;
        _mechTracker.ApplyTelegraphDiag();                   // any-scene [MechSize] tick; switch/mode off ⇒ hook uninstalled
        ApplyDeathRecapActive();                             // Plugin.DeathRecap.cs: subscribe / unsubscribe + windows
        ApplyMechTrackerEnabled();                           // Death Recap needs the tracker scanning
    }

    private void SetDevSwitch(string key, ref bool field, bool v)
    {
        field = v;
        _cfg.Set<bool>(key, v);
        _cfg.Save();
        ApplyDevSwitches();
    }

    // ── windows ──────────────────────────────────────────────────────────────────────────────────────────────────
    private void RegisterDevWindows()
    {
        if (_mechDevWindow != null) return;
        _mechDevWindow = _services.Windows.Register(new WindowRegistration(
            Spec: ToolSpec("raidmanager.mech.dev", "rm.mech.dev.title", new WindowRect(700f, 200f, DevWidth, 0f)),
            Root: BuildMechDevRoot(),                        // Plugin.MechanicDev.Ui.cs
            OnClose: () => _mechDevWindow?.SetVisible(false)));
        _mechDevCenter = new WindowCenterer(_services.Framework, _mechDevWindow, WindowCenterer.CentreOf(_mechWindow));
        RegisterHitOffsetsWindow();                          // Plugin.MechanicHitOffsets.cs
        RegisterReplayWindow();                              // Plugin.MechanicReplay.Ui.cs
    }

    private void RemoveDevWindows()
    {
        _mechDevCenter?.Stop(); _mechDevCenter = null;
        if (_mechDevWindow != null && _openTip != null && ReferenceEquals(_openTip.Owner(), _mechDevWindow)) CloseHelp();
        _mechDevWindow?.Remove(); _mechDevWindow = null;
        RemoveHitOffsetsWindow();
        RemoveReplayWindow();                                // unloads a replay + recycles its world models first
    }

    // The settings header's Developer pill: open centred on the Mechanic Callouts window and in front (re-fronts an
    // already-visible one — CLAUDE.md Rule 5 exception, house OpenCentred habit).
    private void OpenMechDev(WindowRect _) => _mechDevCenter?.OpenCentred();

    private void CloseDevWindowsOnLogout()
    {
        _mechDevCenter?.Stop(); _hitCenter?.Stop();
        _mechDevWindow?.SetVisible(false);
        _hitWindow?.SetVisible(false);
        if (_rpWindow != null) CloseReplayWindow();
        _drRecapWindow?.SetVisible(false);
        _drSessionWindow?.SetVisible(false);
    }

    // ── recorder ─────────────────────────────────────────────────────────────────────────────────────────────────
    // <plugin data folder>\mechrec\ (IPluginDownloads.DataFolder = the plugin's own data folder, append-capable IO).
    private string MechRecFolder()
    {
        string root;
        try { root = _services.Downloads.DataFolder; }
        catch { root = ""; }
        if (string.IsNullOrEmpty(root))
            root = Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? ".";   // next to the plugin DLL
        return Path.Combine(root, "mechrec");
    }

    private void ToggleRecording()
    {
        if (!_devMode) return;
        if (_mechTracker.Recording) _mechTracker.StopRecording();
        else _mechTracker.StartRecording(MechRecFolder());
    }

    // Mode for the next Start (Mech | Replay, Recorder.Tick.cs header). Locked while recording: the running file keeps the
    // mode it started with, so a click then does nothing (the chips show it recessed).
    private void SetRecMode(bool replay)
    {
        if (_mechTracker.Recording || _mechTracker.ReplayMode == replay) return;
        _mechTracker.ReplayMode = replay;
        _cfg.Set<string>("mechdev_rec_mode", replay ? "replay" : "mech");
        _cfg.Save();
    }

    // Explorer on the recordings folder (created first, so a fresh install opens an empty folder, not an error).
    private void OpenRecordingsFolder()
    {
        string folder = MechRecFolder();
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) { _services.Log.Warning($"[MechRec] open folder failed ({folder}): {ex.Message}"); }
    }

    // "N files in mechrec\" — counted at most every 2 s while the window asks (a directory listing, not per refresh).
    private long _recCountAt = -10_000;
    private int _recFileCount;

    private int RecordingFileCount()
    {
        long now = Environment.TickCount64;
        if (now - _recCountAt < 2000) return _recFileCount;
        _recCountAt = now;
        try
        {
            string folder = MechRecFolder();
            _recFileCount = Directory.Exists(folder) ? MechRecName.Files(folder).Length : 0;
        }
        catch { _recFileCount = 0; }
        return _recFileCount;
    }

    // ── test map (layout-edit preview of the minimap) ────────────────────────────────────────────────────────────
    private void NextTestMap()
    {
        _devTestIdx = (_devTestIdx + 1) % MinimapTestViews.All.Length;
        _mechMapPaintedVersion = int.MinValue;               // force a repaint of the new test view
    }

    private string TestMapName => MinimapTestViews.All[_devMode ? _devTestIdx : 0].Name;
}
