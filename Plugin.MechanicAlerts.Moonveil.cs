using System;
using System.Globalization;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Illusory Moonveil Wilds on-me cards (spec SPEC_moonveil.md; tracker Mechanics/MechanicCalloutTracker.Rules.Moonveil*.cs).
//   • MOVE / GET IN / JUMP — polled from tracker state (MoonveilMove*), same model as the Mirror Judgment MOVE card (slot
//     after it). Big line = the action ("MOVE" rm.mech.alert.move, "GET IN" / "JUMP" rm.mech.mv.*); small caption = the
//     spec's detail line when it has one ("Getting hit lowers the Assist gauge", "Two hits can be fatal", "Your damage
//     is reduced outside"), else the mechanic name. GET IN (Valor Cyclone) is a REMINDER, not an alarm: row colour, no
//     chime. GET OUT (the Cyclone's explosion, "It explodes · step out or mitigate") is a danger card that chimes once per
//     cyclone, also when it follows a MOVE card (CycloneBlast.TakeChime). While JUMP shows, the marked player's "Spread — YOU" card steps aside (MvHideOnMe) — spec "then JUMP".
//   • Hide and Seek — one polled card for the whole 16 s phase, exactly the approved prototype §1: caption "ON YOU ·
//     <PROP>" in the prop colour, big line "MOVE" (red ring) / "OK · stay" (green ring) from the GAME's verdict
//     ("<Prop> — YOU", orange ring, while no verdict has arrived), the row timer, and the NEW optional third line
//     "Near <green names> · Avoid <red names>" ("Avoid …" alone for Rock / Grass). Rebuilt only on a prop / verdict /
//     row change; the rule line is cached per (prop, language). One chime when the phase starts.
//   • "<name> — YOU" cards for marked players — the normal occurrence path; only the TEXT is replaced (MoonveilOnMeText).
public sealed partial class Plugin
{
    private Banner? _mvBanner;
    private string _mvBannerName = "";
    private int _mvBannerAct = -1;

    private Banner? MoonveilBanner()
    {
        string name = _mechTracker.MoonveilMoveName;
        if (!_alertOn || name.Length == 0) { _mvBanner = null; _mvBannerName = ""; _mvBannerAct = -1; return null; }
        var row = _mechTracker.MoonveilMoveRow;
        int act = _mechTracker.MoonveilMoveAct;
        if (_mvBanner == null || name != _mvBannerName || act != _mvBannerAct
            || (row != null && !ReferenceEquals(_mvBanner.Occ.Row, row)))
        {
            bool entering = _mvBanner == null;
            _mvBannerName = name; _mvBannerAct = act;
            string detail = _mechTracker.MoonveilMoveDetail;
            int color = _mechTracker.MoonveilMoveColor;
            _mvBanner = new Banner
            {
                Occ = new McOccurrence { Key = "mv:move", Color = color, Row = row ?? new McRow() },
                Caption = (detail.Length > 0 ? _loc.T(detail) : McText.T(name)).ToUpperInvariant(),
                Action = _loc.T(act == MechanicCalloutTracker.MvActGetIn ? "rm.mech.mv.getIn"
                              : act == MechanicCalloutTracker.MvActGetOut ? "rm.mech.ms.getOut"
                              : act == MechanicCalloutTracker.MvActJump ? "rm.mech.mv.jump" : "rm.mech.alert.move"),
                Color = color, Reminder = act == MechanicCalloutTracker.MvActGetIn,   // GET IN: Cyclone purple at every time
            };
            if (McDiag.Logs) McDiag.Info($"[MechAlert] moonveil {_mvBanner.Action} banner: \"{_mvBanner.Caption}\"");
            bool chime = act == MechanicCalloutTracker.MvActGetOut ? _mechTracker.TakeCycloneChime()
                                                                   : entering && act != MechanicCalloutTracker.MvActGetIn;
            if (chime && _alertSound) PlayAlertSound();
        }
        return _mvBanner;
    }

    // The marked player's "Spread — YOU" card steps aside while everyone's JUMP card shows; a Bomb / Piercing Arrow / Clone
    // Arrow that hits after the Cyclone's blast steps aside for GET OUT and returns when that card goes.
    private bool MvHideOnMe(Banner b) =>
        _mechTracker.MoonveilMarkWaits && MvMarkCard(b.Occ.Key)
        || b.Occ.Key == MechanicCalloutTracker.MvKeySonic && _mechTracker.MoonveilMoveAct == MechanicCalloutTracker.MvActJump
        && _mechTracker.MoonveilMoveName.Length > 0;

    private static bool MvMarkCard(string key) =>
        key == MechanicCalloutTracker.MvKeyArrow || key == MechanicCalloutTracker.MvKeyClones
        || key.StartsWith("881921:mv:", StringComparison.Ordinal);

    // ── Hide and Seek ────────────────────────────────────────────────────────────────────────────────────────
    private Banner? _hsBanner;
    private int _hsProp = -1, _hsVerdict = -2;
    private bool _hsChimed;

    private Banner? HideSeekBanner()
    {
        if (!_alertOn || !_mechTracker.HideSeekActive) { _hsBanner = null; _hsProp = -1; _hsVerdict = -2; _hsChimed = false; return null; }
        int prop = _mechTracker.HideSeekProp, verdict = _mechTracker.HideSeekVerdict;
        var row = _mechTracker.HideSeekRow;
        if (_hsBanner == null || prop != _hsProp || verdict != _hsVerdict || (row != null && !ReferenceEquals(_hsBanner.Occ.Row, row)))
        {
            _hsProp = prop; _hsVerdict = verdict;
            string propName = McText.T(MechanicCalloutTracker.MvPropNames[prop]);
            _hsBanner = new Banner
            {
                Occ = new McOccurrence { Key = "mv:hide", Color = 5, Row = row ?? new McRow() },
                Caption = _loc.TFormat("rm.mech.alert.onYou", propName).ToUpperInvariant(),
                Action = verdict == 1 ? _loc.T("rm.mech.mv.okStay") : verdict == 0 ? _loc.T("rm.mech.alert.move")
                       : _loc.TFormat("rm.mech.fmt.nameYou", propName),
                Color = 5, CapColor = MinimapPropIcons.Hex(MinimapPropIcons.PropHex[prop]), HasCapColor = true,
                RingMode = verdict == 1 ? 2 : verdict == 0 ? 1 : 0,
                Rule = HideSeekRule(prop),
            };
            if (McDiag.Logs) McDiag.Info($"[MechAlert] hide and seek card: \"{_hsBanner.Caption} | {_hsBanner.Action}\"");
            if (!_hsChimed && _alertSound) PlayAlertSound();
            _hsChimed = true;
        }
        return _hsBanner;
    }

    // "Near <green> · Avoid <red>" (Window surface rich text — the card's third line has RichEmoji on, so the colour
    // tags render and its ellipsis never splits a tag). Near names are alternatives → " / "; avoid names → ", ".
    private int _hsRuleProp = -1;
    private string? _hsRuleLang;
    private string _hsRule = "";

    private string HideSeekRule(int prop)
    {
        if (prop == _hsRuleProp && string.Equals(_loc.Language, _hsRuleLang, StringComparison.Ordinal)) return _hsRule;
        _hsRuleProp = prop; _hsRuleLang = _loc.Language;
        string near = PropList(MechanicCalloutTracker.MvNeed(prop), " / "), avoid = PropList(MechanicCalloutTracker.MvAvoid(prop), ", ");
        string g = Tag(Hud.Success, near), r = Tag(Hud.Danger, avoid);
        _hsRule = near.Length > 0 ? _loc.TFormat("rm.mech.mv.nearAvoid", g, r) : _loc.TFormat("rm.mech.mv.avoid", r);
        return _hsRule;
    }

    private static string PropList(int mask, string sep)
    {
        string s = "";
        for (int i = 0; i < MinimapPropIcons.Count; i++)
            if ((mask & (1 << i)) != 0) s = s.Length == 0 ? McText.T(MechanicCalloutTracker.MvPropNames[i]) : s + sep + McText.T(MechanicCalloutTracker.MvPropNames[i]);
        return s;
    }

    private static string Tag(ColorRgba c, string text)
    {
        static int B(float v) => (int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);
        return string.Format(CultureInfo.InvariantCulture, "<b><color=#{0:X2}{1:X2}{2:X2}>{3}</color></b>", B(c.R), B(c.G), B(c.B), text);
    }

    // ── "<name> — YOU" for Moonveil target rows ─────────────────────────────────────────────────────────────
    private bool MoonveilOnMeText(McOccurrence o, out string caption, out string action)
    {
        caption = action = "";
        string? detail;
        string name;
        switch (o.Key)
        {
            case MechanicCalloutTracker.MvKeyDrop:   name = o.Label; detail = "rm.mech.mj.dropAway"; break;
            case MechanicCalloutTracker.MvKeySonic:  name = McText.T("Spread"); detail = null; break;          // headline only
            case MechanicCalloutTracker.MvKeyArrow:  name = o.Label; detail = "rm.mech.mv.dmgReduction"; break;
            case MechanicCalloutTracker.MvKeyClones: name = McText.T("Clone Arrow"); detail = "rm.mech.mv.behindTank"; break;
            default:
                if (!o.Key.StartsWith("881921:mv:", StringComparison.Ordinal)) return false;
                name = McText.T("Bomb"); detail = "rm.mech.mv.dropTeammates";                                    // Nappo Bombs step
                break;
        }
        action = _loc.TFormat("rm.mech.fmt.nameYou", name);
        caption = detail != null ? _loc.T(detail).ToUpperInvariant() : "";
        return true;
    }

    // Clone Arrow card, phase 2 (user, test 2): once the arrow has FIRED (create + 3.0 s) the line is locked, so the
    // "Line it up behind the tank" detail is replaced by the "Fired" phase word (rm.mech.fmt.fired minus its "{0}s").
    // Same banner object → no new chime. "" for every other row.
    private string MoonveilCaptionP2(McOccurrence o) =>
        o.Key == MechanicCalloutTracker.MvKeyClones ? MechPhaseWord("rm.mech.fmt.fired").ToUpperInvariant() : "";
}
