using System;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Twilight's Edge on-me cards (spec SPEC_twilights_edge_p1.md + approved prototype; tracker Rules.Twilight*.cs). All use the
// three-line card (caption / big headline / WHY line) of Banner.Card.cs:
//   • "Pacman — YOU" — normal occurrence path (the local player is on the Pacman row), text replaced here: caption
//     "ON YOU · PACMAN · MARK n" (the tracker's TwilightPacMark), WHY "Carry it away from the group — the open slice is
//     safe". Row colour (orange); the card counts to the drop, then "Fires" with the row.
//   • "Light Spear — YOU" — headline only (teams decide boss vs far; spec), row colour (yellow), ends at the landing.
//   • Scissor Chop / Frontal Cleave — POLLED like the Mirror MOVE card (TwilightMoveAct), only while the local player
//     stands inside the box / cone: caption = the mechanic name in its map colour, red ring (danger), headline "Move out
//     of the line" / "Get out of the front", WHY "You are standing in the chop" / "You are inside the boss's front
//     cone". One chime per entry.
public sealed partial class Plugin
{
    private Banner? _teBanner;
    private int _teBannerAct = -1;

    private Banner? TwilightBanner()
    {
        int act = _mechTracker.TwilightMoveAct;
        if (!_alertOn || act < 0) { _teBanner = null; _teBannerAct = -1; return null; }
        var row = _mechTracker.TwilightMoveRow;
        if (_teBanner == null || act != _teBannerAct || (row != null && !ReferenceEquals(_teBanner.Occ.Row, row)))
        {
            bool entering = _teBanner == null;
            _teBannerAct = act;
            bool chop = act == MechanicCalloutTracker.TeActChop;
            int color = chop ? MechanicCalloutData.CyanSlot : 6;
            _teBanner = new Banner
            {
                Occ = new McOccurrence { Key = chop ? "te:chop:me" : "te:cleave:me", Color = color, Row = row ?? new McRow() },
                Caption = McText.T(chop ? "Scissor Chop" : "Frontal Cleave").ToUpperInvariant(),
                Action = _loc.T(chop ? "rm.mech.te.chopMove" : "rm.mech.te.cleaveMove"),
                Rule = _loc.T(chop ? "rm.mech.te.chopWhy" : "rm.mech.te.cleaveWhy"),
                Color = color, RingMode = 1,   // danger ring at every time (prototype)
                CapColor = MechanicCalloutData.SlotColor(color), HasCapColor = true,
            };
            if (McDiag.Logs) McDiag.Info($"[MechAlert] twilight card: \"{_teBanner.Caption} | {_teBanner.Action}\"");
            if (entering && _alertSound) PlayAlertSound();
        }
        return _teBanner;
    }

    // "<name> — YOU" (+ caption / WHY line) for Twilight's Edge target rows; false for every other row.
    private bool TwilightOnMeText(McOccurrence o, out string caption, out string action, out string rule)
    {
        caption = action = rule = "";
        switch (o.Key)
        {
            case MechanicCalloutTracker.TeKeyPacman:
            {
                string name = McText.T("Pacman");
                int mark = Math.Max(1, _mechTracker.TwilightPacMark);
                caption = _loc.TFormat("rm.mech.alert.onYou", _loc.TFormat("rm.mech.te.pacMark", name, mark)).ToUpperInvariant();
                action = _loc.TFormat("rm.mech.fmt.nameYou", name);
                rule = _loc.T("rm.mech.te.pacWhy");
                return true;
            }
            case MechanicCalloutTracker.TeKeySpear:
            {
                string name = McText.T("Light Spear");
                caption = _loc.TFormat("rm.mech.alert.onYou", name).ToUpperInvariant();
                action = _loc.TFormat("rm.mech.fmt.nameYou", name);
                return true;
            }
            default:
                return false;
        }
    }
}
