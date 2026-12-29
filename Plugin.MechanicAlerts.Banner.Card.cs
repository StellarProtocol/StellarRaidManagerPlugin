using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// The on-me alert CARD (approved mockup §5; port of Experiment 877eed8): a rounded dark translucent BubbleElement with a
// thick ring (fw 2.33 OutlineWidth), a small bold caption over a large bold action on the left, a large bold timer
// right-aligned in a fixed column. Same family as the countdown card (Plugin.Hud.Card.cs).
//
// SIZE: fonts, ring width, radius and padding are fixed at BUILD on the Menu surface, and "Banner size" moves in 11
// discrete 0.5 steps (1–6). So every slot is built once PER STEP, each variant a whole-card ConditionalElement gated on
// "this slot shows AND this step is selected" (WindowBuilder-Patterns.md "Size setting on a Menu-surface overlay"): a
// size change just shows another branch next refresh — no re-register, saved position safe — and a branch builds lazily
// the first time it shows, so unused steps cost nothing. The Conditional wraps the WHOLE card (never inside the bubble).
// Card scale = Banner size × 1.0 (Experiment × 0.75 — its default size is 4, Raid Manager's 1.5): the default 1.5 →
// 1.5× the base card (caption 15 / action 32 / timer 42 px, 780 px wide) — the old 42 px headline's height, a
// moderate card, not a screen-wide strip. Base width 520 (AlertCardW): up to 4.5× (2340 px) fits the 2400 window;
// 5–6× (2600–3120 px) would be wider than it, so AlertCardWidth clamps the card to the window minus the column padding
// (2380 px, user-approved 2026-12-22): the text column absorbs it, fonts / paddings / timer column stay at scale.
//
// Fixed card width (the text column and the timer column both have fixed widths, the texts Ellipsize), so the bubble
// never resizes with its text. The per-tick timer sits in its own fixed-width inner bubble, so the card bubble
// re-measures only when a different banner takes the slot (WindowBuilder.BubbleOwner.cs).
//
// Per-refresh state (AlertFrame): the first poll of a refresh resolves the 3 slots once (ShownAt walks the MOVE OFF /
// ring / spin / on-me lists) and computes timer text + colours; every binding reads the arrays. No allocation: timer
// strings from the shared tables (Plugin.MechanicHudText.cs), colours are structs, captions are built once per banner.
public sealed partial class Plugin
{
    private static readonly float[] AlertSizes = { 1f, 1.5f, 2f, 2.5f, 3f, 3.5f, 4f, 4.5f, 5f, 5.5f, 6f };
    private const float AlertCardScale = 1f;
    private const float AlertCardFillA = 0.82f;
    // Base card width (design px, × the Banner size). 340 in the mockup; widened to 520 (user 2026-12-22) because the
    // third "rule" line ("Your mark: White [Black] White · stand in the same orb", ~52 bold 12 px chars ≈ 390 px in
    // game) was cut with "…". Fonts, paddings, gap and the 74 px timer column are unchanged — only the text column grew.
    private const float AlertCardW = 520f;

    private long _alertFrameTick = -1;
    private readonly Banner?[]   _alertShown    = new Banner?[AlertSlots];
    private readonly string[]    _alertTimer    = new string[AlertSlots];
    private readonly ColorRgba[] _alertTimerCol = new ColorRgba[AlertSlots];
    private readonly ColorRgba[] _alertRing     = new ColorRgba[AlertSlots];
    private readonly ColorRgba[] _alertCapCol   = new ColorRgba[AlertSlots];
    private readonly int[]       _alertFit      = new int[AlertSlots];   // action-line shrink step per slot (AlertActFit)

    // Shrink-to-fit for the big action line (user 2026-11-30: "Moonblade Drop — YOU" was cut with "…"): the line
    // drops to 85 % / 70 % of its font before it may ellipsize. Styled font sizes are fixed at BUILD on the Menu
    // surface, so each step is its own whole-card variant (like Banner size); the step is chosen per banner text
    // with the shared width estimate (+5 % for bold, as AlertNowText), cached on the banner (re-estimated only when its text
    // or the Banner size changes). The line keeps its full-size height, so the card never changes height.
    private static readonly float[] AlertActFit = { 1f, 0.85f, 0.7f };

    private const int AlertColPad = 10;      // BuildAlertHudRoot column padding (each side; ColumnElement.Padding is int)

    // Card width at scale f, never wider than the banner window minus the column padding (Banner size 5–6× would be
    // 2600–3120 px in the 2400 window). The ONE place the clamp lives: AlertCard's MaxWidth and AlertTextW (text column
    // + shrink-to-fit estimate) both derive from it, so the fit step matches the column actually drawn.
    private static float AlertCardWidth(float f) => MathF.Min(MathF.Round(AlertCardW * f), BannerW - 2f * AlertColPad);

    private static float AlertTextW(float f) =>
        AlertCardWidth(f) - 2f * MathF.Round(14f * f) - MathF.Round(14f * f) - MathF.Round(74f * f);

    private int AlertFitStep(Banner b)
    {
        string t = b.ActionNow;
        if (ReferenceEquals(t, b.FitText) && b.FitScale == _alertScale) return b.FitStep;
        float f = _alertScale * AlertCardScale, textW = AlertTextW(f);
        int k = 0;
        while (k < AlertActFit.Length - 1 && EstWidth(t, MathF.Round(21f * f * AlertActFit[k])) * 1.05f > textW) k++;
        b.FitText = t; b.FitScale = _alertScale; b.FitStep = k;
        return k;
    }

    private void AlertFrame()
    {
        long now = Environment.TickCount64;
        if (now == _alertFrameTick) return;
        _alertFrameTick = now;
        var c = Hud;
        for (int i = 0; i < AlertSlots; i++)
        {
            var b = _alertShown[i] = ShownAt(i);
            if (b == null) continue;
            _alertFit[i] = AlertFitStep(b);
            var mc = b.DangerTile ? c.Danger : MechanicCalloutData.SlotColor(b.Color);
            _alertCapCol[i] = b.HasCapColor ? b.CapColor : mc;
            // Ring override (Moonveil Hide and Seek: the game's verdict) — also wins over the ≤ 3 s Danger ring below.
            if (b.RingMode == 1) mc = c.Danger; else if (b.RingMode == 2) mc = c.Success;
            if (b.Sample) { _alertTimer[i] = MechTenths[80]; _alertTimerCol[i] = c.HudText; _alertRing[i] = mc; continue; }
            var row = b.Occ.Row;
            if (b.DangerTile || !MechRowTime(row, out float shown, out _))
            {
                _alertTimer[i] = ""; _alertTimerCol[i] = c.HudText; _alertRing[i] = mc;
                continue;
            }
            int step = row.IsHitNow ? 2 : MechStep(shown);
            _alertTimer[i] = row.IsHitNow ? AlertNowText() : MechSecText(shown);
            _alertTimerCol[i] = b.Reminder ? c.HudText : b.RingMode == 3 ? mc : MechStepColor(step, c.HudText);
            _alertRing[i] = step == 2 && b.RingMode == 0 && !b.Reminder ? c.Danger : mc;
        }
    }

    // The hit moment (McRow.IsHitNow) in the card's 74-wide timer column: the localized NOW when it fits ("NOW", "今！"),
    // else "0.0s" ("SEKARANG" / "NGAYON" would ellipsize; the red ring + Danger colour already say "now"). Same
    // estimate as the name lines (+5 % for bold), cached per language.
    private string? _alertNowLang;
    private string _alertNow = "";

    private string AlertNowText()
    {
        var lang = _loc.Language;
        if (!string.Equals(lang, _alertNowLang, StringComparison.Ordinal))
        {
            _alertNowLang = lang;
            string now = MechNowText;
            _alertNow = EstWidth(now, 28f) * 1.05f <= 74f ? now : MechTenths[0];
        }
        return _alertNow;
    }

    private bool AlertSlotShown(int i) { AlertFrame(); return _alertShown[i] != null; }
    private bool AlertSlotRule(int i) { AlertFrame(); return _alertShown[i] is { Rule.Length: > 0 }; }
    private int  AlertSlotFit(int i)  { AlertFrame(); return _alertFit[i]; }

    private HudElement BuildAlertHudRoot()
    {
        // Variants per slot × size × fit step: the normal two-line card and the three-line one (a banner with a Rule line —
        // Moonveil Hide and Seek), each at 3 action-line shrink steps. All whole-card Conditionals (never one inside the
        // bubble), lazily built.
        var items = new HudElement[AlertSlots * AlertSizes.Length * 2 * AlertActFit.Length];
        int n = 0;
        for (int s = 0; s < AlertSlots; s++)
        {
            int i = s;
            foreach (float step in AlertSizes)
            {
                float st = step;   // compared with == on purpose: the setting only ever stores these exact values
                for (int fk = 0; fk < AlertActFit.Length; fk++)
                {
                    int k = fk;
                    items[n++] = new ConditionalElement(() => AlertSlotShown(i) && _alertScale == st && !AlertSlotRule(i) && AlertSlotFit(i) == k,
                                                        AlertCard(i, st * AlertCardScale, rule: false, fit: k));
                    items[n++] = new ConditionalElement(() => AlertSlotShown(i) && _alertScale == st && AlertSlotRule(i) && AlertSlotFit(i) == k,
                                                        AlertCard(i, st * AlertCardScale, rule: true, fit: k));
                }
            }
        }
        // Hidden no-else Conditionals leave the layout entirely, so the gap only sits between cards actually on screen.
        return new ColumnElement(items, Gap: 12f) { Padding = AlertColPad };
    }

    private HudElement AlertCard(int i, float f, bool rule, int fit)
    {
        // Timer column 74 (mockup) holds "8.8s" / "88s" / "NOW" at 28 px (a longer localized NOW → AlertNowText).
        float w = AlertCardWidth(f), padX = MathF.Round(14f * f), padY = MathF.Round(7f * f);
        float gap = MathF.Round(14f * f), tw = MathF.Round(74f * f);
        float textW = AlertTextW(f);
        int capFont = (int)MathF.Round(10f * f), actFont = (int)MathF.Round(21f * f), numFont = (int)MathF.Round(28f * f);
        int ruleFont = (int)MathF.Round(12f * f);            // prototype third line: 12 px, semi-bold, white + coloured names
        int actFit = (int)MathF.Round(21f * f * AlertActFit[fit]);   // shrink-to-fit step; the line height stays full-size

        var lines = new System.Collections.Generic.List<HudElement>
        {
            new TextElement(() => { AlertFrame(); return _alertShown[i]?.CaptionNow ?? ""; }, Color: () => { AlertFrame(); return _alertCapCol[i]; },
                Width: textW, NoWrap: true, FontSize: capFont) { Bold = true, Ellipsize = true, Height = MathF.Round(capFont * 1.35f) },
            new TextElement(() => { AlertFrame(); return _alertShown[i]?.ActionNow ?? ""; }, Color: () => Hud.HudText,
                Width: textW, NoWrap: true, FontSize: actFit) { Bold = true, Ellipsize = true, Height = MathF.Round(actFont * 1.2f) },
        };
        if (rule)
            lines.Add(new TextElement(() => { AlertFrame(); return _alertShown[i]?.Rule ?? ""; }, Color: () => Hud.HudText,
                Width: textW, NoWrap: true, FontSize: ruleFont)
                { Bold = true, Ellipsize = true, RichEmoji = true, Height = MathF.Round(ruleFont * 1.35f) });
        var text = new ColumnElement(lines.ToArray(), Gap: 0.01f);
        var timer = new BubbleElement(new TextElement(() => { AlertFrame(); return _alertTimer[i] ?? ""; },
            Color: () => { AlertFrame(); return _alertTimerCol[i]; }, Width: tw, Align: TextAlign.Right, NoWrap: true,
            FontSize: numFont) { Bold = true, Ellipsize = true, Height = MathF.Round(numFont * 1.15f) })
        { FillColor = MechClear, PaddingX = 0f, PaddingY = 0f, MaxWidth = tw };

        var card = new BubbleElement(new RowElement(new HudElement[]
        {
            new CellElement(text, Width: textW),
            new CellElement(timer, Width: tw),
        }, Gap: gap))
        {
            FillColorFn = () => MechCardFill(AlertCardFillA),
            OutlineColorFn = () => { AlertFrame(); return _alertRing[i]; }, OutlineWidth = 2.5f * f,
            CornerRadius = MathF.Round(12f * f), PaddingX = padX, PaddingY = padY, MaxWidth = w,
        };
        // Mechanic Replay callouts: a small yellow "REPLAY · as <name>" tag above the card (Plugin.MechanicAlerts.Midnight.cs).
        return new ColumnElement(new HudElement[]
        {
            AlertTag(f),
            new RowElement(new HudElement[] { card }, Gap: 0.01f, Justify: RowJustify.Center),
        }, Gap: MathF.Round(3f * f));
    }
}
