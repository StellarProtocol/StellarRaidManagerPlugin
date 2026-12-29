using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Twilight's Edge Phase II "Lampsis: Midnight Sun" on-me cards (spec SPEC_midnight_sun.md + approved prototypes
// twilight-p2-*.html; rules Mechanics/Midnight, tracker MechanicCalloutTracker.Midnight*.cs). POLLED like the Twilight /
// Mirror MOVE cards: the rules decide every tick which cards apply to the viewed player (GET OUT, METEORS ON YOU / PARTY IN
// RANGE, YELLOW CIRCLE ON THE BOSS, OUT OF THE YELLOW, LEAVE THE CENTRE, PILLAR COMING, ULTIMATE SIN, STAY AWAY FROM <name>, PHANTOM COMING TO
// YOU, DODGE IN, MOVE AWAY FROM THE TANK, TANK BUSTER ON YOU, OUT OF THE STRIP, STAY IN THE CIRCLE, JUMP AGAIN, ORB n
// ABSORBED, n ORB(S) STILL UP); the two most important show, in the existing Twilight card look: caption = the mechanic
// name in the card colour, big headline, third line, timer column (the prototypes' inline "n s" numbers live there).
// Danger cards keep the red ring at every time. One chime when a card appears that was in neither slot
// for 4 s (Mechanics/CardChime.cs; live only — the replay is silent).
// Mechanic Replay with Callouts ON (Plugin.MechanicReplay.Callouts.cs): the same cards come from the recording, and every
// card gets the small yellow "REPLAY · as <name>" tag above it (Banner.Card.cs).
public sealed partial class Plugin
{
    private readonly Banner?[] _msBanner = new Banner?[2];

    private Banner? MidnightBanner(int k)
    {
        var c = _alertOn ? _mechTracker.MidnightCard(k) : null;
        if (c == null) { _msBanner[k] = null; return null; }
        // Taken for both slots at once, so the slot polled first does not matter; also with the sound off (no late chime).
        if (_mechTracker.TakeCardChime() is { } chime && _alertSound)
        {
            if (McDiag.Logs) McDiag.Info($"[MechAlert] card chime: {chime}");
            PlayAlertSound();
        }
        var b = _msBanner[k];
        if (b == null || b.Occ.Key != c.Key || !ReferenceEquals(b.Action, c.Headline) || !ReferenceEquals(b.Rule, c.Line)
            || !ReferenceEquals(b.Occ.Row, _mechTracker.MsCardRows[k]))
        {
            _msBanner[k] = b = new Banner
            {
                Occ = new McOccurrence { Key = c.Key, Color = c.Color, Row = _mechTracker.MsCardRows[k] },
                Caption = c.Caption.ToUpperInvariant(), Action = c.Headline, Rule = c.Line,
                Color = c.Color, RingMode = c.Danger ? 1 : c.Calm ? 3 : 0,
                CapColor = MechanicCalloutData.SlotColor(c.Color), HasCapColor = true,
            };
            if (McDiag.Logs) McDiag.Info($"[MechAlert] midnight card: \"{b.Caption} | {b.Action} | {b.Rule}\"");
        }
        return b;
    }

    // ── "REPLAY · as <name>" tag above every card while the replay owns the callouts ─────────────────────────────────
    private static readonly ColorRgba MsTagFill = new(1f, 0.8f, 0.451f, 1f);      // #ffcc73 (prototype --warn, = map REPLAY tag)
    private static readonly ColorRgba MsTagInk  = new(0.024f, 0.129f, 0.118f, 1f); // #06211e

    private bool AlertReplayTag => _mechTracker.ReplayTag.Length > 0;

    private HudElement AlertTag(float f) => new ConditionalElement(() => AlertReplayTag,
        new RowElement(new HudElement[]
        {
            new BubbleElement(new TextElement(() => _mechTracker.ReplayTag, Color: () => MsTagInk, NoWrap: true,
                FontSize: (int)MathF.Round(10f * f)) { Bold = true })
            { FillColor = MsTagFill, CornerRadius = MathF.Round(4f * f), PaddingX = MathF.Round(6f * f), PaddingY = MathF.Round(1f * f) },
        }, Gap: 0.01f, Justify: RowJustify.Center));
}
