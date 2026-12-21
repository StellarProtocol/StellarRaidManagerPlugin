using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Replay — the window (approved prototype 2026-12-16, rm-mech-replay.html) ──────────────────────────────
//
// 520 px, ToolHeader "Mechanic Replay" + status ("No recording loaded" muted / "Loading…" / "Playing · mm:ss / mm:ss · 1×"
// bold accent / "Paused · …") + ✕, then:
//   RECORDING (hint "local file only · nothing is sent to the server"): file dropdown + Primary "Load" / Danger "Unload".
//   PLAYBACK — nothing loaded: recessed -10s / Play / +10s + "--:-- / --:--" (as the prototype's state 1);
//              loaded: timeline slider + event ticks (ReplayTickStrip) + legend; -10s / Play|Pause (Primary) / +10s,
//              Speed dropdown, time; "Jump to" dropdown of the mechanic events.
//   SHOW IN WORLD (loaded only; approved prototype 2026-12-17 rm-replay-real.html): Map "Load map" + the recording's scene
//   name "… · from the recording" (Map.cs / Scene.cs; "No map found for this scene" when it can't be resolved), Place at
//   "My position" (recessed + "locked while camera is on" while the camera is held), Hide town chip + status (Map.Town.cs;
//   rm-replay-hidetown-APPROVED.html, map loaded only), Lift above town chip + "+30 m" (World.cs, default OFF), Camera:
//   Primary "Free camera" ↔ Danger "Exit camera" + Neutral "Overview" (Camera.cs; rm-replay-freecam-APPROVED.html).
//   IN THE REPLAY (loaded only, same prototype + Step 2 rm-replay-step2-APPROVED.html; chip + muted status + "?" each):
//   View as + Callouts (Callouts.cs, rm-replay-viewas.html), Players (Players.cs), Names (Names.cs), HP bars (Vitals*.cs), Deaths (Deaths.cs), Player skills (PlayerSkills.cs),
//   Damage numbers (DamageNumbers.cs, OFF), Boss & adds (Actors.cs), NPCs & pets (Npcs.cs, OFF), Mechanic objects (World.cs +
//   Fields.cs ground zones), Debuff effects (Debuffs.cs), Warnings (Warnings.cs), Announcements (Tips.cs). A Step 2 row the
//   recording has no data for is recessed with "not in this recording".
// Opened from Mechanic Developer › TOOLS › Replay recording › Open, centred on it. ✕ = Unload (nothing lingers).
public sealed partial class Plugin
{
    private IWindowControl? _rpWindow;
    private WindowCenterer? _rpCenter;
    private ReplayTickStrip? _rpTicks;

    private const float RpWidth   = 520f;
    private const float RpInner   = RpWidth - 24f - 20f;   // window padding 12 + panel padding 10, each side = 476
    private const float RpLabelW  = 170f;                  // SHOW IN WORLD / Jump to labels (prototype 130; wider for ja / th / fil)
    private const float RpTickH   = 8f;
    private const float RpTickInset = 8f;                  // the slider knob's half width: its centre never reaches the track ends
    private const string RpRecSection = "rm.mech.replay.rec.title", RpPlaySection = "rm.mech.replay.play.title",
                         RpWorldSection = "rm.mech.replay.world.title", RpInSection = "rm.mech.replay.in.title";

    private HelpTip RpTip(string titleKey, string section, string bodyKey)
        => new(titleKey, section, HelpText(bodyKey), () => _rpWindow);

    private void RegisterReplayWindow()
    {
        if (_rpWindow != null) return;
        _rpTicks ??= new ReplayTickStrip((int)RpInner, (int)RpTickH);
        _rpWindow = _services.Windows.Register(new WindowRegistration(
            Spec: ToolSpec("raidmanager.mech.replay", "rm.mech.replay.title", new WindowRect(820f, 260f, RpWidth, 0f)),
            Root: BuildReplayRoot(),
            OnClose: CloseReplayWindow));
        RegisterReplayCamHint();                               // Camera.Hint.cs: the bottom-centre key hint
        _rpCenter = _mechDevWindow != null
            ? new WindowCenterer(_services.Framework, _rpWindow, WindowCenterer.CentreOf(_mechDevWindow)) : null;
    }

    private void RemoveReplayWindow()
    {
        RpTownRestore("window removed", raidGoing: true);     // Map.Town.cs: town back first (the map goes next)
        RpMapRelease("window removed", final: true);          // Map.cs: no watcher survives this — release now
        UnloadReplay();
        _rpCenter?.Stop(); _rpCenter = null;
        if (_rpWindow != null && _openTip != null && ReferenceEquals(_openTip.Owner(), _rpWindow)) CloseHelp();
        _rpWindow?.Remove(); _rpWindow = null;
        _rpTicks?.Dispose(); _rpTicks = null;
        RemoveReplayCamHint();
        RpNamesRemove();                                       // Names.Overlay.cs: the name overlay canvas
        RpLinksDispose();                                      // Links.cs: pooled beams + mesh (before the shared material goes)
        RpWarningsDispose();                                   // Warnings.cs: pooled objects, cached meshes + material
        RpTipsRemove();                                        // Tips.cs: the fallback banner window
    }

    private void OpenReplay() { _rpFilesAt = -10_000; _rpCenter?.OpenCentred(); }

    // ✕ / framework close: the replay ends with its window (approved: "removed on … closing the window").
    private void CloseReplayWindow()
    {
        // The Esc that just ended the free camera (Camera.cs stamps the frame) must not also close this window: the camera
        // reads Esc in its own frame callback, in no fixed order vs anything else reading the same press (±1 frame).
        if (_services.Framework.FrameCount - _rpCamEscFrame <= 1) return;
        UnloadReplay();
        _rpWindow?.SetVisible(false);
    }

    private HudElement BuildReplayRoot()
    {
        Func<bool> loaded = () => _rp != null;
        Func<bool> canLoad = () => !_rpLoading && _rpFiles.Length > 0;
        return new ColumnElement(new HudElement[]
        {
            ToolHeader("callouts", () => _loc.T("rm.mech.replay.title"), RpStatus, CloseReplayWindow,
                statusLive: () => _rp != null && _rpPlaying),
            SectionPanel(() => _loc.T(RpRecSection), () => _loc.T("rm.mech.replay.rec.hint"),
                new RowElement(new HudElement[]
                {
                    PillDropdown(() => _rpFileIdx, RpFileOptions, i => _rpFileIdx = i, RpInner - 80f - RowGap),
                    new ConditionalElement(loaded,
                        DangerButton(() => _loc.T("rm.mech.replay.unload"), UnloadReplay, LabelIn(80f)),
                        PrimaryButton(() => _loc.T("rm.mech.replay.load"), LoadReplay, LabelIn(80f), canLoad)),
                }, Gap: RowGap)),
            new ConditionalElement(loaded, BuildReplayPlayback(), BuildReplayPlaybackIdle()),
            new ConditionalElement(loaded, BuildReplayWorldPanel(), new SpacerElement(0f, 0.01f)),
            new ConditionalElement(loaded, BuildReplayInPanel(), new SpacerElement(0f, 0.01f)),
        }, Gap: 10f);
    }

    // Nothing loaded: the prototype's state 1 — the transport row recessed, no timeline.
    private HudElement BuildReplayPlaybackIdle()
    {
        Func<bool> off = () => false;
        return SectionPanel(() => _loc.T(RpPlaySection), null,
            new RowElement(new HudElement[]
            {
                NeutralButton(() => _loc.T("rm.mech.replay.back"), NoClick, LabelIn(56f), off),
                NeutralButton(() => _loc.T("rm.mech.replay.play"), NoClick, LabelIn(72f), off),
                NeutralButton(() => _loc.T("rm.mech.replay.fwd"), NoClick, LabelIn(56f), off),
                new SpacerElement(0f),
                new TextElement(() => "--:-- / --:--", Color: () => MutedColor(), NoWrap: true, FontSize: 13) { Bold = true },
            }, Gap: RowGap));
    }

    private HudElement BuildReplayPlayback()
    {
        return SectionPanel(() => _loc.T(RpPlaySection), null,
            new ColumnElement(new HudElement[]
            {
                new SliderElement(() => _rp != null && _rp.DurationMs > 0 ? (float)(_rpT / _rp.DurationMs) : 0f,
                    v => { if (_rp != null) RpSeek(Math.Clamp(v, 0f, 1f) * _rp.DurationMs); }, 0f, 1f)
                    { SquareHandle = true, HandleSize = 16f },
                new GameTextureElement(() => _rpTicks?.Texture!, (int)RpInner, (int)RpTickH),
            }, Gap: 0.01f),
            new RowElement(new HudElement[]
            {
                LegendItem(0, "rm.mech.n.runeWheel"), LegendItem(1, "rm.mech.n.phantomRing"), LegendItem(2, "rm.mech.n.pacman"),
            }, Gap: 12f),
            new RowElement(new HudElement[]
            {
                NeutralButton(() => _loc.T("rm.mech.replay.back"), () => RpSeek(_rpT - 10_000), LabelIn(56f)),
                new ConditionalElement(() => _rpPlaying,
                    PrimaryButton(() => _loc.T("rm.mech.replay.pause"), RpTogglePlay, LabelIn(72f)),
                    PrimaryButton(() => _loc.T("rm.mech.replay.play"), RpTogglePlay, LabelIn(72f))),
                NeutralButton(() => _loc.T("rm.mech.replay.fwd"), () => RpSeek(_rpT + 10_000), LabelIn(56f)),
                PillDropdown(() => _rpSpeedIdx, RpSpeedOptions, RpSetSpeed, 120f),
                new SpacerElement(0f),
                new TextElement(RpTimeNow, Color: () => TextColor(), NoWrap: true, FontSize: 13) { Bold = true },
            }, Gap: RowGap),
            new RowElement(new HudElement[]
            {
                RowLabel("rm.mech.replay.jump", RpLabelW, null),
                PillDropdown(RpEventSelected, () => _rpEventLabels, RpJumpTo, RpInner - RpLabelW - RowGap),
            }, Gap: RowGap));
    }

    // SHOW IN WORLD (approved prototype 2026-12-17, rm-replay-real.html): Map, Place at, Hide town, Lift above town, Camera.
    private HudElement BuildReplayWorldPanel() => SectionPanel(() => _loc.T(RpWorldSection), null,
        // Map (Map.cs): the recording scene's own map, loaded additively, client only. The whole window is Developer Mode only.
        new RowElement(new HudElement[]
        {
            RowLabel("rm.mech.replay.map", RpLabelW, null),
            new ConditionalElement(RpMapBusy,
                DangerButton(() => _loc.T("rm.mech.replay.map.unload"), () => RpMapRelease("button"), LabelIn(150f)),
                NeutralButton(() => _loc.T("rm.mech.replay.map.load"), RpMapLoad, LabelIn(150f), () => _rpMap != RpMapState.Abandon && _rpMapAddr.Length > 0)),
            new TextElement(RpMapStatus, Color: () => MutedColor(), NoWrap: true) { Ellipsize = true },
        }, Gap: RowGap),
        new RowElement(new HudElement[]
        {
            RowLabel("rm.mech.replay.world.place", RpLabelW, null),
            NeutralButton(() => _loc.T("rm.mech.replay.world.me"), RpPlaceHere, LabelIn(120f), () => !RpCamActive),
            new TextElement(() => _loc.T(RpCamActive ? "rm.mech.replay.world.locked" : "rm.mech.replay.world.ahead"),
                Color: () => MutedColor(), NoWrap: true) { Ellipsize = true },
        }, Gap: RowGap),
        // Hide town (Map.Town.cs): the town's scenery stops drawing on this screen — only while the map is loaded.
        SettingRow("rm.mech.replay.world.town", RpLabelW, RpTip("rm.mech.replay.world.town", RpWorldSection, "rm.mech.replay.help.town"),
            null, false, OnOffChip(() => _rpTown, RpSetTown),
            new TextElement(RpTownStatus, Color: () => MutedColor(), NoWrap: true) { Ellipsize = true }),
        // Lift above town (default OFF since Hide town): the whole replay (map + objects + actors + players) 30 m above my
        // position (World.cs RpAnchorEff).
        SettingRow("rm.mech.replay.world.lift", RpLabelW, RpTip("rm.mech.replay.world.lift", RpWorldSection, "rm.mech.replay.help.lift"),
            null, false, OnOffChip(() => _rpLift, RpSetLift),
            new TextElement(() => _loc.T("rm.mech.replay.world.liftValue"), Color: () => MutedColor(), NoWrap: true)),
        // Free camera (Camera.cs) — shown with or without the map.
        SettingRow("rm.mech.replay.cam", RpLabelW, RpTip("rm.mech.replay.cam", RpWorldSection, "rm.mech.replay.help.cam"),
            null, false,
            new ConditionalElement(() => RpCamActive,
                DangerButton(() => _loc.T("rm.mech.replay.cam.exit"), () => RpCamEnd("button"), LabelIn(120f)),
                PrimaryButton(() => _loc.T("rm.mech.replay.cam.free"), RpCamStart, LabelIn(120f))),
            NeutralButton(() => _loc.T("rm.mech.replay.cam.overview"), RpCamOverview, LabelIn(96f))));

    // IN THE REPLAY (same prototype + Step 2, rm-replay-step2-APPROVED.html): what of the recording is shown; session only.
    // A Step 2 row whose data the recording lacks (Mech-mode / older recordings) is recessed: chip OFF + "not in this recording".
    // View as + Callouts first (Plugin.MechanicReplay.Callouts.cs, approved rm-replay-viewas.html).
    private HudElement BuildReplayInPanel() => SectionPanel(() => _loc.T(RpInSection), null, RpJoin(RpCalloutRows(),
        RpInRow("rm.mech.replay.world.players", "rm.mech.replay.help.players", "rm.mech.replay.in.players.st", () => _rpPlayers, RpSetPlayers),
        RpInRow("rm.mech.replay.in.names", "rm.mech.replay.help.names", "rm.mech.replay.in.names.st", () => _rpNames, RpSetNames),
        RpInRow("rm.mech.replay.in.hp", "rm.mech.replay.help.hp", "rm.mech.replay.in.hp.st", () => _rpHp, RpSetHp,
            () => _rp != null && _rp.HasHp),
        RpInRow("rm.mech.replay.in.deaths", "rm.mech.replay.help.deaths", "rm.mech.replay.in.deaths.st", () => _rpDeaths,
            v => _rpDeaths = v, () => _rp != null && _rp.HasDeaths),             // Deaths.cs: the tick stands them up when off
        RpInRow("rm.mech.replay.in.pskills", "rm.mech.replay.help.pskills", "rm.mech.replay.in.pskills.st", () => _rpPSkills, RpSetPSkills,
            () => _rp != null && _rp.HasPSkills),
        RpInRow("rm.mech.replay.in.dmg", "rm.mech.replay.help.dmg", "rm.mech.replay.in.dmg.st", () => _rpDmg, RpSetDmg,
            () => _rp != null && _rp.Dmg.Length > 0),
        RpInRow("rm.mech.replay.in.actors", "rm.mech.replay.help.actors", "rm.mech.replay.in.actors.st", () => _rpActors, RpSetActors),
        RpInRow("rm.mech.replay.in.npcs", "rm.mech.replay.help.npcs", "rm.mech.replay.in.npcs.st", () => _rpNpcs, RpSetNpcs,
            () => _rpNpcCount > 0),
        RpInRow("rm.mech.replay.in.objects", "rm.mech.replay.help.objects", "rm.mech.replay.in.objects.st", () => _rpObjects,
            v => { _rpObjects = v; ApplyReplayWorld(); }),
        RpInRow("rm.mech.replay.in.debuffs", "rm.mech.replay.help.debuffs", "rm.mech.replay.in.debuffs.st", () => _rpDebuffs, RpSetDebuffs),
        RpInRow("rm.mech.replay.in.warnings", "rm.mech.replay.help.warnings", "rm.mech.replay.in.warnings.st", () => _rpWarnings,
            v => { _rpWarnings = v; if (!v) RpWarningsHide(); }),
        RpInRow("rm.mech.replay.in.announce", "rm.mech.replay.help.announce", "rm.mech.replay.in.announce.st", () => _rpAnnounce, RpSetAnnounce)));

    private static HudElement[] RpJoin(HudElement[] head, params HudElement[] rest)
    {
        var all = new HudElement[head.Length + rest.Length];
        head.CopyTo(all, 0); rest.CopyTo(all, head.Length);
        return all;
    }

    // Label + ON/OFF chip + muted status + "?" (the help title is the row label). `avail` (optional): false = the recording
    // has no such data → label faded, chip recessed showing OFF, status "not in this recording".
    private HudElement RpInRow(string labelKey, string helpKey, string statusKey, Func<bool> get, Action<bool> set,
        Func<bool>? avail = null)
        => SettingRow(labelKey, RpLabelW, RpTip(labelKey, RpInSection, helpKey), avail, false,
            OnOffChip(avail == null ? get : () => avail() && get(), v => { RpFxArmRebuild(); set(v); }, avail),   // FxGuard.cs: a chip change may rebuild effects while paused
            new TextElement(avail == null ? () => _loc.T(statusKey) : () => _loc.T(avail() ? statusKey : "rm.mech.replay.in.missing"),
                Color: () => MutedColor(), NoWrap: true) { Ellipsize = true });

    // Legend swatch (8 px, the tick colour) + muted 11 px name.
    private HudElement LegendItem(int kind, string key) => new RowElement(new HudElement[]
    {
        new BubbleElement(new SpacerElement(8f, 8f))
            { FillColorFn = () => ReplayTickStrip.Colors[kind], CornerRadius = 2f, PaddingX = 0f, PaddingY = 0f },
        new TextElement(() => _loc.T(key), Color: () => MutedColor(), NoWrap: true, FontSize: 11),
    }, Gap: 4f);

    // ── cached texts (re-made only when the shown second / state / speed / language change) ──────────────────────
    private string? _rpStatusLang;
    private int _rpStatusSig = int.MinValue;
    private string _rpStatus = "";

    private string RpStatus()
    {
        int state = _rpLoading ? 1 : _rp == null ? (_rpFailed ? 2 : 0) : _rpPlaying ? 3 : 4;
        int sec = _rp != null ? (int)(_rpT / 1000) : 0;
        int sig = state * 1_000_000 + sec * 8 + _rpSpeedIdx;
        if (sig == _rpStatusSig && string.Equals(_loc.Language, _rpStatusLang, StringComparison.Ordinal)) return _rpStatus;
        _rpStatusSig = sig; _rpStatusLang = _loc.Language;
        _rpStatus = state switch
        {
            1 => _loc.T("rm.mech.replay.status.loading"),
            2 => _loc.T("rm.mech.replay.status.error"),
            0 => _loc.T("rm.mech.replay.status.none"),
            _ => _loc.TFormat(state == 3 ? "rm.mech.replay.status.playing" : "rm.mech.replay.status.paused",
                    Mmss(sec), Mmss(_rp!.DurationMs / 1000), RpSpeedText[_rpSpeedIdx]),
        };
        return _rpStatus;
    }

    private int _rpTimeSec = -1;
    private string _rpTimeText = "";

    private string RpTimeNow()
    {
        int sec = _rp != null ? (int)(_rpT / 1000) : 0;
        if (sec != _rpTimeSec) { _rpTimeSec = sec; _rpTimeText = Mmss(sec); }
        return _rpTimeText;
    }

    private static string Mmss(int sec) => (sec / 60).ToString("00", CultureInfo.InvariantCulture) + ":" +
                                          (sec % 60).ToString("00", CultureInfo.InvariantCulture);

    private static readonly string[] RpSpeedText = { "0.25×", "0.5×", "1×", "2×", "4×" };
    private string? _rpSpeedLang;
    private readonly string[] _rpSpeedOpts = new string[RpSpeedText.Length];

    private string[] RpSpeedOptions()
    {
        if (!string.Equals(_loc.Language, _rpSpeedLang, StringComparison.Ordinal))
        {
            _rpSpeedLang = _loc.Language;
            for (int i = 0; i < RpSpeedText.Length; i++) _rpSpeedOpts[i] = _loc.TFormat("rm.mech.replay.speed", RpSpeedText[i]);
        }
        return _rpSpeedOpts;
    }

    // "Jump to": one entry per event ("Rune Wheel 6 · 17:11"), built once per load (and on a language change); the shown
    // entry follows playback = the latest event at or before the current time.
    private string[] _rpEventLabels = Array.Empty<string>();
    private string? _rpEventLang;

    private static readonly string[] RpEventKeys =        // indexed by ReplayEvent.Kind
    {
        "rm.mech.n.runeWheel", "rm.mech.n.phantomRing", "rm.mech.n.pacman",
        "rm.mech.ms.n.vortex", "rm.mech.ms.n.judgment", "rm.mech.ms.n.phantoms", "rm.mech.ms.n.tankBuster",
        "rm.mech.ms.n.strips", "rm.mech.ms.n.skyPhase",
    };

    private void RpBuildEventOptions()
    {
        _rpEventLang = _loc.Language;
        var ev = _rp?.Events ?? Array.Empty<ReplayEvent>();
        if (ev.Length == 0) { _rpEventLabels = new[] { _loc.T("rm.mech.replay.noEvents") }; return; }
        var labels = new string[ev.Length];
        for (int i = 0; i < ev.Length; i++)
            labels[i] = _loc.TFormat("rm.mech.replay.event", _loc.T(RpEventKeys[ev[i].Kind]), ev[i].N, Mmss(ev[i].T / 1000));
        _rpEventLabels = labels;
    }

    private int RpEventSelected()
    {
        if (!string.Equals(_loc.Language, _rpEventLang, StringComparison.Ordinal)) RpBuildEventOptions();
        var ev = _rp?.Events;
        if (ev == null || ev.Length == 0) return 0;
        int t = (int)_rpT, sel = 0;
        for (int i = 0; i < ev.Length && ev[i].T <= t; i++) sel = i;
        return sel;
    }

    private void RpJumpTo(int i)
    {
        var ev = _rp?.Events;
        if (ev == null || i < 0 || i >= ev.Length) return;
        RpSeek(ev[i].T);                                       // exactly the tick: the dropdown keeps showing this event
    }
}
