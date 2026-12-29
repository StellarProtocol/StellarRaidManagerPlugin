using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// SEGMENTED callout row (approved prototype _scratch/prototypes/twilight-p3-stackbar.html option A, user 2026-12-28): a third
// line of 10 small cells under the detail line for a stack count ("Dark Corrosion · 4/10"). Opt-in per row through
// McRow.Seg (filled cells, −1 = none): such a row has NO background drain fill, its cells use the row colour, and its ring
// is only McRow.Outline — the red ≤ 3 s ring would say "danger" where running out is the good end. Every other row: the
// Conditional stays closed, the cells are never built, nothing changes.
// Cells = window BarElements (rounded track + fill, exact 5 px height; a bubble's 9-slice border would make it taller). Each
// carries the framework's own small canvas, so a stack gain re-batches only the cells that changed; built lazily, only in the
// slot that shows such a row. The strip height is part of the row strut (MechRowStack) and of the fit (Overflow.cs).
public sealed partial class Plugin
{
    private const int MechSegCells = 10;
    private const float MechSegTop = 4f, MechSegBar = 5f, MechSegBottom = 2f, MechSegGap = 3f, MechSegRadius = 2f;   // prototype px @ 1.0×
    private static readonly ColorRgba MechSegEmpty = new(1f, 1f, 1f, 0.13f);

    private readonly int[] _mechSeg = new int[MechHudSlots];                 // filled cells, −1 = not a segmented row
    private readonly ColorRgba[] _mechSegCol = new ColorRgba[MechHudSlots];

    private float MechSegTopH => MathF.Round(MS(MechSegTop));
    private float MechSegBarH => MathF.Max(3f, MathF.Round(MS(MechSegBar)));
    /// <summary>Extra height of a segmented row: top margin + cells + bottom margin.</summary>
    private float MechSegH => MechSegTopH + MechSegBarH + MathF.Round(MS(MechSegBottom));

    private bool MechIsSeg(int i) { MechHudFrame(); return i < _mechVisible && _mechSeg[i] >= 0; }

    private HudElement MechSegStrut(int i) => new ConditionalElement(() => MechIsSeg(i), new SpacerElement(0f, MechSegH));

    private HudElement MechSegLine(int i)
    {
        var cells = new HudElement[MechSegCells];
        for (int c = 0; c < MechSegCells; c++)
        {
            int n = c;
            cells[c] = new BarElement(() => { MechHudFrame(); return n < _mechSeg[i] ? 1f : 0f; }, MechClear)
            {
                FillWidth = true, Height = MechSegBarH, CornerRadius = MathF.Max(1f, MathF.Round(MS(MechSegRadius))),
                FillColorFn = () => { MechHudFrame(); return _mechSegCol[i]; }, TrackColorFn = () => MechSegEmpty,
            };
        }
        return new ConditionalElement(() => MechIsSeg(i), new ColumnElement(new HudElement[]
        {
            new SpacerElement(0f, MechSegTopH),
            new RowElement(cells, Gap: MechGap(MechSegGap)),
        }, Gap: 0.01f));
    }

    // MechHudFrame, after the row's normal state: cells on, drain fill and the automatic ring off.
    private void MechSegState(int k, McRow row)
    {
        _mechSeg[k] = Math.Min(row.Seg, MechSegCells);
        if (row.Seg < 0) return;
        _mechSegCol[k] = MechanicCalloutData.SlotColor(row.Color);
        _mechFrac[k] = 0f; _mechFill[k] = MechClear; _mechRing[k] = false;
    }
}
