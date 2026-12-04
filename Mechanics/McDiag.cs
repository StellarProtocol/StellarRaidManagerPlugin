using System;

namespace Stellar.RaidManager;

// Developer diagnostics switches for the Mechanic Callouts engine (Mechanic Developer window, Plugin.MechanicDev*.cs).
// Each flag is the EFFECTIVE value = framework Developer Mode on AND the window's switch on — the plugin recomputes them
// on every switch / DeveloperModeChanged, so the engine reads one static bool and never asks the framework itself. All
// default false: a normal player (Developer Mode off) pays one bool read per guarded site and logs nothing.
//   Logs      — the general [MechCallout]/[MechMinimap]/[MechRing]/[MechFloor]/[MechCrystal]/[MechAlert]/[MechSpin]…
//               lines (ported from the Experiment diagnostics lab) + McPerf's [MechPerf] window.
//   Unknown   — "unknown hidden buff" lines for hidden player buffs that aren't in the scene table.
//   Telegraph — the raid ground-telegraph hook (McWarnPatch → [MechWarn]) + size probe (McSizeProbe → [MechSize]).
//   Timer     — countdown-vs-game lines ([MechTimer] new / fixed / resnap / ended / release).
internal static class McDiag
{
    public static bool Logs, Unknown, Telegraph, Timer;
    // Readout = Developer Mode on: the Mechanic Developer window's live readout strings are kept up to date
    // (projected-region text, monster-id candidates). No log output of its own.
    public static bool Readout;

    // Info sink (IPluginLog.Info), set once by the tracker. Call sites test the flag FIRST so a disabled line builds no
    // string: `if (McDiag.Logs) McDiag.Info($"…")`.
    private static Action<string>? _info;
    public static void Bind(Action<string>? info) => _info = info;
    public static void Info(string line) => _info?.Invoke(line);
}
