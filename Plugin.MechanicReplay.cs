using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Stellar.RaidManager;

// ── Mechanic Replay (Developer Mode tool, approved prototype 2026-12-16 `_scratch/prototypes/rm-mech-replay.html`) ─────
//
// Plays a Mechanic Recorder file back: the minimap shows the recorded scene (yellow REPLAY tag; the drawing seam is
// MechanicCalloutTracker.Replay.cs); in the world, around a centre computed from the recording (Scene.cs), the scene's
// mechanic objects (World.cs — Twilight's Edge rune rings + glyphs), the boss / adds as game models (Actors.cs), the
// recorded players as their real characters (Players.cs) with names over their heads (Names.cs), the scene's own map
// (Map.cs), the recorded debuff effects (Debuffs.cs), warnings (Warnings.cs) and announcements (Tips.cs). Window:
// Plugin.MechanicReplay.Ui.cs. LOCAL ONLY — the file is read from disk and nothing is sent to the server (no network
// call; the only Lua is Tips.cs's one-way, client-only call into the game's own tip view).
//
// Lifecycle: Load parses OFF the main thread (MechReplayLoader on Task.Run → IFramework.Post back). Everything is torn
// down (playback stopped, models recycled, minimap back to live) on Unload, closing the window, a scene change / loading
// screen, logout, Developer Mode off and plugin dispose.
// Performance (Plugin-Performance-Rules §7): one 10 Hz tick while loaded (clock + minimap view + UI values); a per-frame
// Update only while PLAYING with rings or summons out (smooth motion, Plugin.MechanicReplay.Frame.cs — a dev-tool
// exception to the ≤ 10 Hz rule); nothing allocates per tick or frame once warm (labels are cached and re-made only when
// the shown second / speed / language change).
public sealed partial class Plugin
{
    private ReplayData? _rp;                                  // the loaded recording (game thread only)
    private bool _rpLoading;
    private bool _rpFailed;                                   // last load failed → status line says so
    private int  _rpLoadSeq;                                  // a newer load / unload invalidates an older load's result
    private CancellationTokenSource? _rpCts;
    private double _rpT;                                      // playback position, ms since the recording start
    private bool _rpPlaying;
    private int  _rpSpeedIdx = 2;                             // RpSpeeds index (1×)
    private static readonly float[] RpSpeeds = { 0.25f, 0.5f, 1f, 2f, 4f };
    private readonly Stopwatch _rpClock = new();              // real time since the last clock advance
    private IDisposable? _rpTick;
    private int _rpScene;                                     // scene the replay was loaded in (a change unloads it)
    private bool _rpObjects = true, _rpPlayers = true;        // IN THE REPLAY chips (session only, default ON)
    // IN THE REPLAY Debuff effects (Debuffs.cs) / Warnings (Warnings.cs) / Announcements (Tips.cs).
    private bool _rpDebuffs = true, _rpWarnings = true, _rpAnnounce = true;

    // Minimap: the replay view (rebuilt at ≤ 10 Hz) + its version vs what the painter last drew.
    private MinimapView? _rpView;
    private int _rpViewVersion, _rpViewPainted = -1;
    private int _rpViewBuiltT = -1;
    private bool _rpViewPlayers;

    private bool ReplayMapActive => _rp != null && _devMode;

    // ── recording list (the recorder's own folder) ────────────────────────────────────────────────────────────────
    private string[] _rpFiles = Array.Empty<string>();
    private string[] _rpFileLabels = Array.Empty<string>();
    private int _rpFileIdx;
    private long _rpFilesAt = -10_000;
    private string? _rpFilesLang;

    // Newest first; label "<scene> <name> · MM-DD HH:MM · NN MB". Re-listed at most every 3 s while the window asks
    // (a directory listing, not per refresh); scene names from game data, cached per scene id.
    private string[] RpFileOptions()
    {
        long now = Environment.TickCount64;
        if (now - _rpFilesAt < 3000 && string.Equals(_loc.Language, _rpFilesLang, StringComparison.Ordinal)) return _rpFileLabels;
        _rpFilesAt = now; _rpFilesLang = _loc.Language;
        string[] files;
        try
        {
            string folder = MechRecFolder();
            files = Directory.Exists(folder) ? MechRecName.Files(folder) : Array.Empty<string>();   // .jsonl + .jsonl.gz
        }
        catch { files = Array.Empty<string>(); }
        Array.Sort(files, (a, b) => string.CompareOrdinal(Stamp(b), Stamp(a)));
        if (SameFiles(files)) return _rpFileLabels;
        string? keep = _rpFileIdx >= 0 && _rpFileIdx < _rpFiles.Length ? _rpFiles[_rpFileIdx] : null;
        _rpFiles = files;
        _rpFileLabels = files.Length == 0 ? new[] { _loc.T("rm.mech.replay.noFiles") } : new string[files.Length];
        for (int i = 0; i < files.Length; i++) _rpFileLabels[i] = FileLabel(files[i]);
        _rpFileIdx = keep != null ? Math.Max(0, Array.IndexOf(files, keep)) : 0;
        return _rpFileLabels;
    }

    private bool SameFiles(string[] files)
    {
        if (files.Length != _rpFiles.Length || _rpFileLabels.Length == 0) return false;
        for (int i = 0; i < files.Length; i++) if (!string.Equals(files[i], _rpFiles[i], StringComparison.Ordinal)) return false;
        return true;
    }

    // mechrec_<scene>_<yyyyMMdd_HHmmss>[_<mode>].jsonl[.gz] → "<yyyyMMdd_HHmmss>" (the sort key: newest first across scenes).
    private static string Stamp(string path)
    {
        string n = MechRecName.Stem(path, out _);
        return n.Length >= 15 ? n.Substring(n.Length - 15) : n;
    }

    private string FileLabel(string path)
    {
        string n = MechRecName.Stem(path, out string mode);   // mechrec_13031_20261216_211642 (+ mode from the suffix)
        var parts = n.Split('_');
        string scene = parts.Length >= 4 ? parts[1] : "?";
        string when = parts.Length >= 4 && parts[2].Length == 8 && parts[3].Length >= 4
            ? $"{parts[2].Substring(4, 2)}-{parts[2].Substring(6, 2)} {parts[3].Substring(0, 2)}:{parts[3].Substring(2, 2)}" : "";
        string name = "";
        if (int.TryParse(scene, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            try { name = _services.GameData.World.GetScene(id)?.Name ?? ""; } catch { }
        long bytes = 0;
        try { bytes = new FileInfo(path).Length; } catch { }
        string mb = Math.Max(1L, (bytes + 512 * 1024) / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);
        string label = _loc.TFormat("rm.mech.replay.file", name.Length > 0 ? scene + " " + name : scene, when, mb);
        return mode.Length > 0 ? label + " · " + _loc.T(mode == "mech" ? "rm.mech.dev.rec.mode.mech" : "rm.mech.dev.rec.mode.replay") : label;
    }

    // ── load / unload ─────────────────────────────────────────────────────────────────────────────────────────────
    private void LoadReplay()
    {
        if (!_devMode || _rpLoading) return;
        RpFileOptions();
        if (_rpFileIdx < 0 || _rpFileIdx >= _rpFiles.Length) return;
        UnloadReplay();
        string path = _rpFiles[_rpFileIdx];
        int seq = ++_rpLoadSeq;
        var cts = _rpCts = new CancellationTokenSource();
        _rpLoading = true; _rpFailed = false;
        Task.Run(() =>
        {
            ReplayData? data = null; string? err = null;
            try { data = MechReplayLoader.Load(path, cts.Token); }
            catch (Exception ex) { err = ex.Message; }
            _services.Framework.Post(() => OnReplayLoaded(seq, data, err, path));
        });
    }

    // Game thread (IFramework.Post).
    private void OnReplayLoaded(int seq, ReplayData? data, string? err, string path)
    {
        if (seq != _rpLoadSeq) return;                         // unloaded / re-loaded meanwhile
        _rpLoading = false;
        _rpCts?.Dispose(); _rpCts = null;
        if (!_devMode || _rpWindow == null) return;
        if (data == null)
        {
            _rpFailed = err != null;
            if (err != null) _services.Log.Warning($"[MechReplay] load failed ({Path.GetFileName(path)}): {err}");
            return;
        }
        _rp = data;
        _rpT = 0; _rpPlaying = false; _rpClock.Reset();
        _rpScene = _mechTracker.CurrentSceneId;
        RpViewReset();                                         // Callouts.cs: View as = the recorder again
        _rpViewBuiltT = -1; _rpViewPainted = -1;
        _rpTicks?.Paint(data.Events, data.DurationMs, RpTickInset);
        RpBuildEventOptions();
        RpResolveScene();                                      // Scene.cs: map address, mechanic object set (game tables)
        RpComputeCentre();                                     // Scene.cs: the recorded point that lands on the anchor
        RpPlaceAnchor();                                       // world anchor = 12 m ahead of me (World.cs)
        _rpTick ??= _services.Framework.Every(TimeSpan.FromMilliseconds(100), ReplayTick);
        ApplyReplayWorld();
        RpPlayersInit();                                       // Players.cs: slots only — the tick summons
        RpActorsInit();                                        // Actors.cs: boss / adds slots — the tick spawns
        RpDebuffsInit();                                       // Debuffs.cs: monster-sourced buffs mapped onto those slots
        RpDummiesInit();                                      // Dummies.cs: non-player mechanic dummies + their buff records
        RpLinksInit();                                         // Links.cs: Phantom Ring link lines between those slots
        RpHpInit();                                            // Vitals.cs: HP bars + boss bar (after the slots)
        RpDmgInit();                                           // DamageNumbers.cs: uuid → player slot
        RpFieldsInit();                                        // Fields.cs: ground-zone slots (Mechanic objects)
        RpPskDiag();                                           // PlayerSkills.cs: one show-data check line
        RpTipsClear();                                         // Tips.cs: announcement cursor from the start
        RpFxArmRebuild();                                      // FxGuard.cs: the first state is built even while paused
        RpBuildView();
        _mechMapPaintedVersion = int.MinValue;
        _services.Log.Info($"[MechReplay] loaded {Path.GetFileName(path)}: scene {data.Scene}, {data.Ents.Length} entities, " +
                           $"{data.Events.Length} events, {data.DurationMs / 1000} s");
    }

    /// <summary>Stops everything: cancels a running load, playback, the ticks, the world models; the minimap goes live.</summary>
    private void UnloadReplay()
    {
        _rpLoadSeq++;
        if (_rpCts != null) { try { _rpCts.Cancel(); } catch { } _rpCts.Dispose(); _rpCts = null; }
        _rpLoading = false;
        _rpTick?.Dispose(); _rpTick = null;
        RpCamEnd("replay unload");                             // Camera.cs: the free camera ends with the replay
        RpTownRestore("replay unload", raidGoing: true);      // Map.Town.cs: town back (the map is released below)
        RpDebuffsClear();                                      // Debuffs.cs: buff effects off BEFORE their models go
        RpDummiesClear();                                     // Dummies.cs: carriers (their effects went just above)
        RpPskClear();                                          // PlayerSkills.cs: skill effects off BEFORE their models go
        RpCfxSummary(); RpCfxClear();                          // SkillFx.cs: one summary line, clip effects off
        RpWpSummary();                                         // Players.Weapon.cs: one line (drawn per route, failed, reverts)
        RpClipSummary();                                       // Clips.cs: loaded / missing / pending named clips
        RpFieldsClear();                                       // Fields.cs: ground-zone effects + models
        RpFxGuardReset();                                     // FxGuard.cs: one summary line; failure cache + rebuild window go
        RpHpClear();                                           // Vitals.cs: game overhead titles released, our bars hidden
        RpWarningsClear();                                     // Warnings.cs: our warning meshes
        RpLinksClear();                                        // Links.cs: our link-line beams
        RpCalloutsOff();                                       // Callouts.cs: the list / cards back to live
        RpTipsClear();                                         // Tips.cs: the fallback banner
        RemoveReplayWorld();                                   // World.cs: recycle models, drop the per-frame tick
        RpPlayersClear("unload");                              // Players.cs: release every player summon
        RpActorsClear("unload");                               // Actors.cs: recycle every boss / add model
        RpMapRelease("replay unload");                         // Map.cs: the additive raid map goes with the replay
        bool had = _rp != null;
        _rp = null; _rpView = null; _rpPlaying = false; _rpClock.Reset(); _rpT = 0;
        _rpObj = null; _rpMapAddr = _rpMapScene = "";
        RpSyncFrame();                                         // Frame.cs: drops the per-frame handler
        RpNamesSync();                                         // Names.cs: labels hidden, per-frame handler dropped
        _rpEventLabels = Array.Empty<string>();
        if (had)
        {
            _mechMapPaintedVersion = int.MinValue;             // repaint the live view (or the test view)
            _mechMapPainter.ReplayTag = false;
        }
    }

    // ── clock ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // Advances by real elapsed time × speed. Called from the 10 Hz tick and, while playing, every frame (Frame.cs) — both
    // read the same Stopwatch, so it never double-counts.
    private void RpAdvance()
    {
        if (_rp == null || !_rpPlaying) return;
        double dt = _rpClock.Elapsed.TotalMilliseconds;
        _rpClock.Restart();
        _rpT += dt * RpSpeeds[_rpSpeedIdx];
        if (_rpT >= _rp.DurationMs) { _rpT = _rp.DurationMs; _rpPlaying = false; _rpClock.Reset(); }
    }

    private void RpTogglePlay()
    {
        if (_rp == null) return;
        if (_rpPlaying) { RpAdvance(); _rpPlaying = false; _rpClock.Reset(); RpSyncFrame(); return; }
        if (_rpT >= _rp.DurationMs - 1) _rpT = 0;              // at the end: Play starts over
        _rpPlaying = true; _rpClock.Restart();
        RpSyncFrame();                                         // smooth per-frame motion from the next frame
    }

    private void RpSeek(double ms)
    {
        if (_rp == null) return;
        RpAdvance();
        _rpT = Math.Clamp(ms, 0, _rp.DurationMs);
        RpFxArmRebuild();                                      // FxGuard.cs: a seek rebuilds the effects once, even while paused
        if (_rpPlaying) _rpClock.Restart();
        // The map follows within one 10 Hz tick: a slider drag calls this every frame, so no view build here.
    }

    private void RpSetSpeed(int i)
    {
        RpAdvance();
        _rpSpeedIdx = Math.Clamp(i, 0, RpSpeeds.Length - 1);
        if (_rpPlaying) _rpClock.Restart();
    }

    // ── 10 Hz tick (only while a recording is loaded) ────────────────────────────────────────────────────────────
    private void ReplayTick()
    {
        try
        {
            if (_rp == null) return;
            // A scene change / loading screen / Developer Mode off ends the replay (the world models belong to the scene).
            if (!_devMode || !MechInWorld || _mechTracker.CurrentSceneId != _rpScene) { UnloadReplay(); return; }
            RpAdvance();
            RpCalloutsTick();                                  // Callouts.cs: Midnight Sun rules on the recording (View as)
            RpBuildView();
            RpWorldTick();                                     // World.cs: model load → place (10 Hz part)
            RpPlayersTick();                                   // Players.cs: summons follow the recording
            RpActorsTick();                                    // Actors.cs: boss / adds follow the recording
            RpClipPoll();                                      // Clips.cs: named clip loads (deaths / player skills)
            RpPskTick();                                       // PlayerSkills.cs: skill effects on / off by time
            RpCfxTick();                                       // SkillFx.cs: clip (skill VFX) effects on / off by time
            RpHpTick();                                        // Vitals.cs: HP bars + boss bar
            RpDmgTick();                                       // DamageNumbers.cs: the game's numbers over hit players
            RpFieldsTick();                                    // Fields.cs: ground zones
            RpDummiesTick();                                 // Dummies.cs: mechanic-dummy carriers (effects: RpDebuffsTick)
            RpDebuffsTick();                                   // Debuffs.cs: the game's buff effects on those models
            RpLinksTick();                                     // Links.cs: link lines between those models
            RpWarningsTick();                                  // Warnings.cs: the recorded danger areas
            RpTipsTick();                                      // Tips.cs: announcements crossed going forward
            RpTownTick();                                      // Map.Town.cs: "Hide town" (raid map loaded only)
            if (!_rpFrameSub) RpRingsApply((int)_rpT, RpRingTickEps);   // paused / scrubbing: rings at 10 Hz
            RpSyncFrame();                                     // Frame.cs: per-frame pass on / off by state
            RpNamesSync();                                     // Names.cs: name labels on / off by state
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] tick failed: {ex.Message}"); UnloadReplay(); }
    }

    // Rebuilds the minimap view only when the shown time or an option changed (a paused replay costs nothing).
    private void RpBuildView()
    {
        if (_rp == null) return;
        int t = (int)_rpT;
        if (t == _rpViewBuiltT && _rpPlayers == _rpViewPlayers && _rpView != null) return;
        _rpViewBuiltT = t; _rpViewPlayers = _rpPlayers;
        _rpView = _mechTracker.BuildReplayMap(_rp, t, _rpPlayers, RpViewUuid());   // white arrow = View as (Callouts.cs)
        _rpViewVersion++;
    }

    // Minimap texture getter hook (Plugin.MechanicMinimap.cs): paints the replay view instead of the live one while a
    // recording is loaded. The game-map art layer is dropped for it (it belongs to the scene you are standing in).
    private bool PaintReplayMapIfActive()
    {
        if (!ReplayMapActive || _rpView == null) return false;
        if (_rpViewVersion == _rpViewPainted && _mechMapPaintedVersion == int.MinValue + 1) return true;
        _mechMapPainter.Art = null;
        _mechMapPainter.ReplayTag = true;
        PaintMechMap(_rpView, int.MinValue + 1);               // a version the live map never has → it repaints after
        _mechMapPainter.ReplayTag = false;
        _rpViewPainted = _rpViewVersion;
        return true;
    }
}
