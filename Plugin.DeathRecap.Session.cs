using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Death Recap — the session window (mockup §3), opened by Mechanic Developer → "Open last" while no death is recorded:
//   [✕ tile]  Death Recap                                   [ON]   ← auto-open toggle chip (house ON/OFF, 64×24), persisted
//             ● Auto-open on death · 3 deaths this session
//   THIS SESSION                                   newest first
//   21:42  Tina — Lightning Storm / 48,210 · Raid: Tina's Spire  ›   ← 40 px rows, click → that recap
//   [ Clear ] [ Close ]
// Rows are a fixed pool (DrSessionMax) in a fixed-height scroll of 5 rows, bound to _drSession[i] (newest first).
public sealed partial class Plugin
{
    private const float DrSessionRowHeight = 40f, DrSessionGap = 4f;
    private const int   DrSessionVisible   = 5;

    private IWindowControl? _drSessionWindow;   // null while Death Recap is off (not registered)
    private readonly bool[] _drRowHover = new bool[DrSessionMax];

    // Status line cache: rebuilt only when its inputs change (count / toggle / muted colour).
    private string _drStatus = ""; private int _drStatusCount = -1; private bool _drStatusOn; private ColorRgba _drStatusKey;
    private string? _drStatusLang;

    private void OpenDeathRecapSession()
    {
        if (_drSessionWindow == null) return;
        if (_drSessionWindow.IsShown) _drSessionWindow.BringToFront();   // already visible: front it (Rule 5 exception)
        else _drSessionWindow.SetVisible(true);
    }

    private void SetDrAutoOpen(bool on)
    {
        _drAutoOpen = on;
        _cfg.Set<bool>("deathrecap_auto_open", on);
        _cfg.Save();
    }

    private void DrClearSession()
    {
        _drSession.Clear();
        Array.Clear(_drRowHover);
    }

    private string DrStatusText()
    {
        var on = Menu.Success;                 // theme status green (was the fixed #5fd38d = the dark presets' Success)
        var lang = _loc.Language;
        if (_drStatusCount != _drSession.Count || _drStatusOn != _drAutoOpen || _drStatusKey != on || _drStatus.Length == 0
            || !string.Equals(lang, _drStatusLang, StringComparison.Ordinal))
        {
            _drStatusCount = _drSession.Count; _drStatusOn = _drAutoOpen; _drStatusKey = on; _drStatusLang = lang;
            string dot = _drAutoOpen ? $"<color=#{Hex(on)}>●</color>" : "●";
            string what = _loc.T(_drAutoOpen ? "rm.deathrecap.autoOn" : "rm.deathrecap.autoOff");
            string n = _drStatusCount == 1 ? _loc.T("rm.deathrecap.deaths1") : _loc.TFormat("rm.deathrecap.deathsN", _drStatusCount);
            _drStatus = $"{dot} {what} · {n}";
        }
        return _drStatus;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildDrSessionRoot()
    {
        var rows = new HudElement[DrSessionMax];
        for (int i = 0; i < DrSessionMax; i++) rows[i] = DrSessionRow(i);

        return new ColumnElement(new HudElement[]
        {
            new RowElement(new HudElement[]
            {
                DrAppTile(),
                new ColumnElement(new HudElement[]
                {
                    new TextElement(() => _loc.T("rm.deathrecap.title"), Color: () => TextColor(), NoWrap: true, FontSize: 15) { Bold = true },
                    new TextElement(DrStatusText, Color: () => MutedColor(), NoWrap: true, FontSize: 12) { RichEmoji = true },
                }, Gap: 3f),
                new SpacerElement(0f),   // flexible: pushes the chip to the right edge
                OnOffChip(() => _drAutoOpen, SetDrAutoOpen),
            }, Gap: 10f),

            SectionPanel(() => _loc.T("rm.deathrecap.session"), () => _loc.T("rm.deathrecap.newestFirst"),
                new ConditionalElement(() => _drSession.Count == 0,
                    new TextElement(() => _loc.T("rm.deathrecap.noDeaths"), Color: () => MutedColor()),
                    new ScrollElement(new ColumnElement(rows, Gap: DrSessionGap),
                        DrSessionVisible * DrSessionRowHeight + (DrSessionVisible - 1) * DrSessionGap) { FixedHeight = true })),

            DrPillPair(NeutralButton(() => _loc.T("rm.ui.clear"), DrClearSession, DrPillPairWidth),
                       NeutralButton(() => _loc.T("rm.ui.close"), () => _drSessionWindow?.SetVisible(false), DrPillPairWidth)),
        }, Gap: 8f);
    }

    // Accent icon tile with a plain ✕ (no art for this tool yet; bold ✕ draws blank — Stellar-Design-Language §6).
    private HudElement DrAppTile() => new BubbleElement(new CellElement(new RowElement(new HudElement[]
        {
            new SpacerElement(1f, DrHeaderIcon),
            new TextElement(() => "✕", Color: () => SolidLabel(AccentColor()), Width: DrHeaderIcon - 2f, Align: TextAlign.Center, NoWrap: true),
        }, Gap: 0.01f, Justify: RowJustify.Center), Width: DrHeaderIcon))
    {
        FillColorFn = () => AccentColor(), CornerRadius = 9f, PaddingX = 0f, PaddingY = 0f,
    };

    // Two pills side by side at equal widths (the Experiment kit's PillPair: both labels share DrPillPairWidth).
    private const float DrPillPairWidth = 96f;
    private static HudElement DrPillPair(HudElement left, HudElement right) => new RowElement(new HudElement[]
    {
        new CellElement(left,  Weight: 1f),
        new CellElement(right, Weight: 1f),
    }, Gap: 8f);

    private DrDeath? DrSessionAt(int i) => i < _drSession.Count ? _drSession[i] : null;

    // 40 px tile row: [time | bold killer — skill / muted amount · zone | ›]. Hover = a fill change on the round tile
    // (Bare selectable, R2); the death the recap window currently shows gets an accent ring.
    private HudElement DrSessionRow(int i) => new ConditionalElement(() => DrSessionAt(i) != null, new BubbleElement(
        new SelectableElement(new RowElement(new HudElement[]
        {
            new SpacerElement(1f, DrSessionRowHeight),
            new CellElement(new TextElement(() => DrSessionAt(i)?.HhMm ?? "", Color: () => MutedColor(), NoWrap: true,
                FontSize: 12) { RichEmoji = true }, Width: 44f),
            new CellElement(new ColumnElement(new HudElement[]
            {
                new TextElement(() => DrSessionLine1(i), Color: () => TextColor(), NoWrap: true, FontSize: 13)
                    { RichEmoji = true, Ellipsize = true },
                new TextElement(() => DrSessionAt(i)?.Line2 ?? "", Color: () => MutedColor(), NoWrap: true, FontSize: 12)
                    { RichEmoji = true, Ellipsize = true },
            }, Gap: 1f), Weight: 1f),
            new TextElement(() => "›", Color: () => MutedColor(), NoWrap: true, FontSize: 16) { Bold = true },
            new SpacerElement(2f, 1f),
        }, Gap: 8f), OnClick: () => DrOpenFromList(i))
        { Bare = true, OnHover = h => _drRowHover[i] = h })
    {
        FillColorFn = () => _drRowHover[i] ? Over(TextColor() with { A = 0.06f }, TileColor()) : TileColor(),
        OutlineColorFn = () => _drRecapWindow?.IsShown == true && DrSessionAt(i) != null && ReferenceEquals(DrSessionAt(i), _drShown)
            ? Menu.MenuAccent : (ColorRgba?)null,
        CornerRadius = 6f, PaddingX = 8f, PaddingY = 0f,
    });

    // Opened by hand → it is the user's window now: a revive must not close it.
    private void DrOpenFromList(int i)
    {
        var r = DrSessionAt(i);
        if (r == null) return;
        _drCurrentAutoOpened = false;
        DrShow(r);
    }

    // "<b>Tina</b> — Lightning Storm" — cached on the record (no colour inside, so no theme key needed).
    private string DrSessionLine1(int i)
    {
        var r = DrSessionAt(i);
        if (r == null) return "";
        if (r.Line1Cache.Length == 0) r.Line1Cache = "<b>" + Esc(r.Line1Bold) + "</b>" + Esc(r.Line1Plain);
        return r.Line1Cache;
    }
}
