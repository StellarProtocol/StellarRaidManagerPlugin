using System;
using System.Collections.Generic;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Mechanic Replay › IN THE REPLAY › "View as" + "Callouts" (spec SPEC_midnight_sun.md §7, approved prototype
// _scratch/prototypes/rm-replay-viewas.html — the two new rows at the top of the section):
//   View as  — pill dropdown of the recording's players: the recorder first ("<name> · recorder"), then A–Z. Every "on you"
//              check of the replayed callouts (on-me cards, My Sin, inside red / yellow / strip) and the minimap's white arrow
//              use this player. Switchable while it plays (the rules rebuild from the recording at once).
//   Callouts — chip, ON by default (session only): the Lampsis: Midnight Sun rules run on the recording with the replay clock
//              (MechanicCalloutTracker.Midnight.Replay.cs) and own the callout list / cards / map marks; OFF, a recording of
//              any scene but Twilight's Edge / Cavern Zero (its rules run the same way), unloading the replay or Developer Mode off → back to live. Older mechanics are not replayed (spec).
// The replay has no camera "follow" target today (free camera / overview only), so View as changes nothing there.
public sealed partial class Plugin
{
    private bool _rpCallouts = true;
    private long _rpViewAs;                                    // 0 = the recorder
    private long[] _rpViewUuids = Array.Empty<long>();
    private string[] _rpViewLabels = Array.Empty<string>();
    private string? _rpViewLang;
    private ReplayData? _rpViewData;
    private int _rpCoT = -1;
    private long _rpCoView = -1;
    private string _rpTag = "";
    private long _rpTagView = -1;
    private string? _rpTagLang;

    // 10 Hz (ReplayTick, before RpBuildView): run the replay rules when the shown time / player moved.
    private void RpCalloutsTick()
    {
        if (_rp == null || !_rpCallouts || !(_rp.IsTwilight || _rp.IsCavern)) { RpCalloutsOff(); return; }
        int t = (int)_rpT;
        long view = RpViewUuid();
        if (_mechTracker.ReplayOwnsOutput && t == _rpCoT && view == _rpCoView) return;   // paused: nothing to redo
        _rpCoT = t; _rpCoView = view;
        _mechTracker.ReplayCalloutsTick(_rp, t, view, RpTag(view));
        _rpViewBuiltT = -1;                                    // the map's marks come from the same tick
    }

    private void RpCalloutsOff()
    {
        _mechTracker.ReplayCalloutsEnd();
        _rpCoT = -1; _rpCoView = -1;
    }

    private long RpViewUuid() => _rpViewAs != 0 ? _rpViewAs : _rp?.Local ?? 0;

    private string RpTag(long view)
    {
        if (view == _rpTagView && string.Equals(_loc.Language, _rpTagLang, StringComparison.Ordinal)) return _rpTag;
        _rpTagView = view; _rpTagLang = _loc.Language;
        string name = _rp?.Ent(view)?.Name ?? "";
        return _rpTag = _loc.TFormat("rm.mech.ms.replayTag", name.Length > 0 ? name : "?");
    }

    private void RpSetCallouts(bool on)
    {
        _rpCallouts = on;
        if (!on) RpCalloutsOff();
        _rpViewBuiltT = -1;
    }

    // ── View as ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private string[] RpViewOptions()
    {
        if (_rp == null) return _rpViewLabels;
        if (ReferenceEquals(_rp, _rpViewData) && string.Equals(_loc.Language, _rpViewLang, StringComparison.Ordinal)) return _rpViewLabels;
        _rpViewData = _rp; _rpViewLang = _loc.Language;
        var list = new List<ReplayEnt>();
        ReplayEnt? rec = _rp.Ent(_rp.Local);
        foreach (var p in _rp.Players) if (p != rec && p.Name.Length > 0) list.Add(p);
        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        if (rec != null) list.Insert(0, rec);
        _rpViewUuids = new long[list.Count];
        _rpViewLabels = new string[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            _rpViewUuids[i] = list[i].Uuid;
            string name = list[i].Name.Length > 0 ? list[i].Name : _loc.TFormat("rm.mech.player", list[i].Uuid >> 16);
            _rpViewLabels[i] = list[i] == rec ? _loc.TFormat("rm.mech.replay.in.viewAs.recorder", name) : name;
        }
        if (_rpViewLabels.Length == 0) _rpViewLabels = new[] { "—" };
        return _rpViewLabels;
    }

    private int RpViewSelected()
    {
        RpViewOptions();
        long view = RpViewUuid();
        int i = Array.IndexOf(_rpViewUuids, view);
        return i < 0 ? 0 : i;
    }

    private void RpSetViewAs(int i)
    {
        RpViewOptions();
        if (_rp == null || (uint)i >= (uint)_rpViewUuids.Length) return;
        _rpViewAs = _rpViewUuids[i] == _rp.Local ? 0 : _rpViewUuids[i];
        _rpViewBuiltT = -1;                                    // white arrow + marks follow at once
        if (McDiag.Logs) McDiag.Info($"[MechReplay] view as {_rp.Ent(RpViewUuid())?.Name ?? "?"}");
    }

    // New recording → the recorder again.
    private void RpViewReset() { _rpViewAs = 0; _rpViewData = null; _rpCoT = -1; _rpCoView = -1; _rpTagView = -1; }

    // The two new rows at the top of IN THE REPLAY (approved prototype).
    private HudElement[] RpCalloutRows() => new HudElement[]
    {
        SettingRow("rm.mech.replay.in.viewAs", RpLabelW, RpTip("rm.mech.replay.in.viewAs", RpInSection, "rm.mech.replay.help.viewAs"),
            null, false, PillDropdown(RpViewSelected, RpViewOptions, RpSetViewAs, 230f)),
        RpInRow("rm.mech.replay.in.callouts", "rm.mech.replay.help.callouts", "rm.mech.replay.in.callouts.st", () => _rpCallouts,
            RpSetCallouts),
    };
}
