using System;

namespace Stellar.RaidManager;

// Mirror Judgment on-me cards (spec SPEC_mirror_judgment.md "On-me"; tracker Mechanics/MechanicCalloutTracker.Rules.Mirror*.cs).
//   • MOVE / MOVE OUT — polled from tracker state (MirrorMove*), same model as the Spin Fan card: slot after the spin
//     card, above the on-me cards, clears by itself when the player leaves the danger or it fires. Caption = mechanic
//     name (its row colour family: red), action = "MOVE" (rm.mech.alert.move) or "MOVE OUT" (rm.mech.alert.moveOut —
//     someone else's Tank Buster circle / Mirror Beam strip). Timer = the mechanic's live row (untimed for a tornado).
//     One chime per entry; a different mechanic or row builds a new card.
//   • "<name> — YOU" cards for the marked player — the normal occurrence path (ShowOnMeAlert); only the TEXT is replaced
//     (MirrorOnMeText): the large action line = "<name> — YOU" (rm.mech.fmt.nameYou), the small caption = the spec's
//     detail line when it has one ("Drop it away from the group", …), else empty. Large = headline because the card's
//     large line only fits ~18 characters at the default size and the detail lines are longer.
public sealed partial class Plugin
{
    private Banner? _mirrorBanner;
    private string _mirrorBannerName = "";
    private bool _mirrorBannerOut;

    private Banner? MirrorBanner()
    {
        string name = _mechTracker.MirrorMoveName;
        if (!_alertOn || name.Length == 0) { _mirrorBanner = null; _mirrorBannerName = ""; return null; }
        var row = _mechTracker.MirrorMoveRow;
        bool moveOut = _mechTracker.MirrorMoveOut;
        if (_mirrorBanner == null || name != _mirrorBannerName || moveOut != _mirrorBannerOut
            || (row != null && !ReferenceEquals(_mirrorBanner.Occ.Row, row)))
        {
            bool entering = _mirrorBanner == null;
            _mirrorBannerName = name; _mirrorBannerOut = moveOut;
            _mirrorBanner = new Banner
            {
                Occ = new McOccurrence { Key = "mj:move", Color = 3, Row = row ?? new McRow() },
                Caption = McText.T(name).ToUpperInvariant(),
                Action = _loc.T(moveOut ? "rm.mech.alert.moveOut" : "rm.mech.alert.move"), Color = 3,
            };
            if (McDiag.Logs) McDiag.Info($"[MechAlert] mirror {_mirrorBanner.Action} banner: \"{_mirrorBanner.Caption}\"");
            if (entering && _alertSound) PlayAlertSound();
        }
        return _mirrorBanner;
    }

    // "<name> — YOU" text for a Mirror Judgment target row; false for every other row (normal BannerText).
    private bool MirrorOnMeText(McOccurrence o, out string caption, out string action)
    {
        caption = action = "";
        string? detail;
        switch (o.Key)
        {
            case MechanicCalloutTracker.MjKeyBlame:    detail = "rm.mech.mj.dropAway"; break;
            case MechanicCalloutTracker.MjKeyBlizzard: detail = "rm.mech.mj.litMirror"; break;
            case MechanicCalloutTracker.MjKeyTether:   detail = "rm.mech.mj.aimStorm"; break;
            case MechanicCalloutTracker.MjKeySpread:
                // The row label carries the step ("Ice Spikes · 1/2"); the headline is the plain name.
                action = _loc.TFormat("rm.mech.fmt.nameYou", McText.T("Ice Spikes"));
                return true;
            case MechanicCalloutTracker.MjKeyTank:
            case MechanicCalloutTracker.MjKeyClone1:
            case MechanicCalloutTracker.MjKeyClone2:   detail = null; break;
            default:
                if (!o.Key.StartsWith(MechanicCalloutTracker.MjKeyBeamPrefix, StringComparison.Ordinal)) return false;
                detail = null;                     // Mirror Beam target: info only (the line follows you)
                break;
        }
        // Row labels are already localized (Upsert → McText.T).
        action = _loc.TFormat("rm.mech.fmt.nameYou", o.Label);
        caption = detail != null ? _loc.T(detail).ToUpperInvariant() : "";
        return true;
    }
}
