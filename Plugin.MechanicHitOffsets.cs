using System;
using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// ── Hit Offsets (Developer Mode sub-window, approved prototype 2026-11-24) ─────────────────────────────────────────
//
// Opened from Mechanic Developer → "Hit offsets (this scene)" → "Edit…", centred on it and in front. Lists ONLY the
// current scene's mechanics: the scene table's buff mechanics (key b<baseId>, in table order), then each rule group as
// one mechanic (key g_<group>), minus mechanics known never to show a countdown (an offset is meaningless there).
// Row = [label 220][round-knob slider 0–4 s, step 0.1][value "x.x s"][?]; a value different from the built-in default
// draws its label + value in bold AMBER (theme Caution). Header: "<scene> · N overridden" + Neutral "Reset all" + ✕.
// Overrides go to config mechhit_<key> and apply only while Developer Mode is on (HitOffset.Dev.cs); the built-in
// defaults are the shipped table (HitOffset.cs). Ported from the Experiment Hit Offsets window.
public sealed partial class Plugin
{
    private IWindowControl? _hitWindow;                     // registered with the developer window (dev mode only)
    private WindowCenterer? _hitCenter;
    private const int   HitSlots   = 40;
    private const float HitWidth   = 640f;
    private const float HitLabelW  = 220f;
    private const float HitListH   = 520f;
    private const float HitResetW  = 96f;                   // "I-reset lahat" (fil) ≈ 92 px bold-13

    // Rule-produced groups per scene (the static table's groups come from MechanicCalloutData) — the Experiment voice
    // cue list, kept here for the hit-offset keys g_<group>.
    private static readonly Dictionary<SceneKind, string[]> HitRuleGroups = new()
    {
        [SceneKind.Raid]           = new[] { "Phase Mapping — Danger", "Divine Scale - Preset Return", "Pinball", "Electromagnetic Ring Sequence" },
        [SceneKind.CursedTomb]     = new[] { "Blue Tower", "Charge Clone" },
        [SceneKind.GiantTower]     = new[] { "Portal", "Gravity Blast" },
        [SceneKind.Tina]           = new[] { "Tina · Mechanic", "Pizza Danger Zone" },
        [SceneKind.SeaReef]        = new[] { "Nabo Matrix Callout", "Ice/Sea Wave Safe Zone", "Pizza Danger Zone" },
        [SceneKind.WastelandCourt] = new[] { MechanicCalloutTracker.BcGroup, "Shadow of Heluga", "Near/Far Chain" },   // Barren module rows share one group (Barren.cs)
        [SceneKind.MirrorJudgment] = new[] { MechanicCalloutTracker.MjGroup },   // every row shares the scene group (Rules.Mirror.cs)
    };

    private sealed class HitMech
    {
        public string Key = "", Group = "", English = "";
        public string? Shown, ShownLang;                    // localized label, re-made on a language change
    }

    private SceneDef? _hitDef;
    private HitMech[] _hitAll = Array.Empty<HitMech>();
    private HitMech[] _hitVisible = Array.Empty<HitMech>();
    private long _hitVisibleAt = -10_000;

    private void RegisterHitOffsetsWindow()
    {
        if (_hitWindow != null) return;
        _hitWindow = _services.Windows.Register(new WindowRegistration(
            Spec: ToolSpec("raidmanager.mech.hitoffsets", "rm.mech.hit.title", new WindowRect(900f, 240f, HitWidth, 0f)),
            Root: BuildHitOffsetsRoot(),
            OnClose: () => _hitWindow?.SetVisible(false)));
        _hitCenter = _mechDevWindow != null
            ? new WindowCenterer(_services.Framework, _hitWindow, WindowCenterer.CentreOf(_mechDevWindow)) : null;
    }

    private void RemoveHitOffsetsWindow()
    {
        _hitCenter?.Stop(); _hitCenter = null;
        if (_hitWindow != null && _openTip != null && ReferenceEquals(_openTip.Owner(), _hitWindow)) CloseHelp();
        _hitWindow?.Remove(); _hitWindow = null;
    }

    private void OpenHitOffsets(WindowRect _) => _hitCenter?.OpenCentred();

    // The current scene's mechanic list (rebuilt on a scene change) filtered to timed ones, refreshed 4×/s while shown.
    private HitMech[] HitList()
    {
        long now = Environment.TickCount64;
        var def = _mechTracker.CurrentScene;
        if (!ReferenceEquals(def, _hitDef)) { _hitDef = def; _hitAll = BuildHitMechs(def); _hitVisibleAt = -10_000; }
        if (now - _hitVisibleAt >= 250)
        {
            _hitVisibleAt = now;
            _hitVisible = _hitAll.Where(m => _mechTracker.HitMechanicTimed(m.Key, m.Group)).ToArray();
        }
        return _hitVisible;
    }

    private static HitMech[] BuildHitMechs(SceneDef? def)
    {
        if (def == null) return Array.Empty<HitMech>();
        var list = def.Buffs.OrderBy(kv => kv.Value.Order)
            .Select(kv => new HitMech { Key = "b" + kv.Key, Group = kv.Value.Group, English = kv.Value.Label }).ToList();
        var tableGroups = new HashSet<string>(list.Select(m => m.Group));
        if (HitRuleGroups.TryGetValue(def.Kind, out var rules))
            foreach (var g in rules)
                if (!tableGroups.Contains(g))
                    list.Add(new HitMech { Key = MechanicCalloutTracker.GroupHitKey(g), Group = g, English = g });
        return list.ToArray();
    }

    private HitMech? HitAt(int i) { var l = HitList(); return i >= 0 && i < l.Length ? l[i] : null; }

    private string HitLabel(int i)
    {
        var m = HitAt(i);
        if (m == null) return string.Empty;
        var lang = _loc.Language;
        if (m.Shown == null || !string.Equals(lang, m.ShownLang, StringComparison.Ordinal)) { m.ShownLang = lang; m.Shown = McText.T(m.English); }
        return m.Shown;
    }

    private bool HitOverridden(int i) => HitAt(i) is { } m && _mechTracker.HitOffsetOverridden(m.Key);

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildHitOffsetsRoot()
    {
        var rows = new HudElement[HitSlots];
        for (int s = 0; s < HitSlots; s++) rows[s] = BuildHitRow(s);
        return new ColumnElement(new HudElement[]
        {
            ToolHeader("callouts", () => _loc.T("rm.mech.hit.title"), HitStatus, () => _hitWindow?.SetVisible(false),
                trailing: NeutralButton(() => _loc.T("rm.mech.hit.resetAll"), ResetAllHitOffsets, HitResetW)),
            SectionPanel(() => _loc.T("rm.mech.hit.section"), () => _loc.T("rm.mech.hit.hint"),
                new ConditionalElement(() => HitList().Length > 0,
                    new ScrollElement(new ColumnElement(rows, Gap: 4f), HitListH) { FixedHeight = true },
                    FixedLine(() => _loc.T(_mechTracker.CurrentScene == null ? "rm.mech.hit.noScene" : "rm.mech.hit.none"),
                        () => MutedColor()))),
        }, Gap: 10f);
    }

    // [label][slider][value][?] — label + value bold amber while the mechanic is overridden (two text variants swapped
    // by a Conditional: the colour is live, but keeping both bold keeps the geometry identical).
    private HudElement BuildHitRow(int i)
    {
        var amber = new ContrastCache();
        ColorRgba Ink() => HitOverridden(i) ? amber.Get(Menu.Caution, PanelColor(), PillMinContrast) : TextColor();
        var tip = new HelpTip("rm.mech.hit.rowTitle", "rm.mech.hit.title", HelpText("rm.mech.hit.help"), () => _hitWindow);
        return new ConditionalElement(() => HitAt(i) != null, new RowElement(new HudElement[]
        {
            new TextElement(() => HitLabel(i), Color: () => Ink(), Width: HitLabelW, NoWrap: true, FontSize: 13)
                { Bold = true, Ellipsize = true },
            new CellElement(new SliderElement(
                () => HitAt(i) is { } m ? _mechTracker.HitOffset(m.Key) : 0f,
                v => { if (HitAt(i) is { } m) _mechTracker.SetManualHitOffset(m.Key, MathF.Round(Math.Clamp(v, 0f, 4f) * 10f) / 10f); },
                0f, 4f) { SquareHandle = true, HandleSize = 14f }, Weight: 1f),
            new TextElement(HitValueText(i), Color: () => Ink(), Width: ValueW, Align: TextAlign.Right, NoWrap: true, FontSize: 12)
                { Bold = true },
            HelpDot(tip),
        }, Gap: RowGap));
    }

    // "x.x s", re-formatted only when the value changes.
    private Func<string> HitValueText(int i)
    {
        float last = float.NaN;
        string text = string.Empty;
        return () =>
        {
            float v = HitAt(i) is { } m ? _mechTracker.HitOffset(m.Key) : 0f;
            if (v != last) { last = v; text = v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s"; }
            return text;
        };
    }

    private void ResetAllHitOffsets()
    {
        foreach (var m in _hitAll) _mechTracker.ResetHitOffset(m.Key);
    }

    // "<scene> · N overridden" — re-made when the count / scene / language changes.
    private int _hitStatusN = -1;
    private SceneDef? _hitStatusDef;
    private string? _hitStatusLang;
    private string _hitStatus = string.Empty;

    private string HitStatus()
    {
        var def = _mechTracker.CurrentScene;
        int n = 0;
        foreach (var m in _hitAll) if (_mechTracker.HitOffsetOverridden(m.Key)) n++;
        var lang = _loc.Language;
        if (n == _hitStatusN && ReferenceEquals(def, _hitStatusDef) && string.Equals(lang, _hitStatusLang, StringComparison.Ordinal))
            return _hitStatus;
        _hitStatusN = n; _hitStatusDef = def; _hitStatusLang = lang;
        _hitStatus = _loc.TFormat("rm.mech.hit.status", def != null ? McText.T(def.Name) : _loc.T("rm.mech.hit.noSceneShort"), n);
        return _hitStatus;
    }
}
