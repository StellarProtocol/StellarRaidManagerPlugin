using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Replay "Callouts" (spec SPEC_midnight_sun.md §7, approved prototype rm-replay-viewas.html): the Midnight Sun rules
// run on the RECORDING with the replay clock — MsReplaySource (Mechanics/Midnight) fills the frame at the replay time,
// "self" = the View-as player — and their rows / cards / map marks REPLACE the live ones while the replay owns the output:
//   rows  → the same Upsert / Reconcile / Flatten path as live, each StartTick mapped onto TickCount64 (so the shared expiry
//           logic agrees), then FROZEN at the replay's remaining time (McRow.Frozen) — the numbers follow play, pause,
//           seek and speed instead of the wall clock;
//   cards → MsCardRows frozen the same way (PublishMidnightCards), plus ReplayTag "REPLAY · as <name>" above each card;
//   map   → BuildReplayMap adds the replay rules' shapes (+ static layer) and draws the View-as player as the white arrow.
// A seek / jump back / View-as change resets the rules (MsReplaySource.Jumped) and rebuilds them from the frame (warns and
// casts of the last 15 s). Poll() leaves the output alone meanwhile; ReplayCalloutsEnd hands it back to the live scan.
// Older mechanics are not replay-aware (spec). Runs on the replay's 10 Hz tick, only when the time / player / option moved.
internal sealed partial class MechanicCalloutTracker
{
    private MidnightSun? _rpMs;
    private readonly PolarNight _rpPn = new();               // Phase III on the same frame
    private readonly CavernZero _rpCz = new();               // Cavern Zero recordings, same frame
    private MsReplaySource? _rpMsSrc;
    private ReplayData? _rpMsData;
    private readonly MsFrame _rpMsFrame = new();

    /// <summary>The replay's Midnight Sun callouts own the list / cards / their map marks (Poll skips its output).</summary>
    internal bool ReplayOwnsOutput { get; private set; }
    /// <summary>"REPLAY · as &lt;name&gt;" while the replay owns the cards, else "".</summary>
    internal string ReplayTag { get; private set; } = "";

    /// <summary>The replay rules at recording time t, as `viewAs` (0 = the recorder). Game thread, ≤ 10 Hz.</summary>
    internal void ReplayCalloutsTick(ReplayData d, int t, long viewAs, string tag)
    {
        if (!ReferenceEquals(d, _rpMsData) || _rpMs == null || _rpMsSrc == null)
        {
            _rpMsData = d; _rpMs = new MidnightSun(); _rpMsSrc = new MsReplaySource(d); _rpPn.Reset(); _rpCz.Reset();
        }
        if (!ReplayOwnsOutput)
        {
            ReplayOwnsOutput = true;
            ClearOutput();
            _cardChime.Reset();
            if (McDiag.Logs) McDiag.Info("[MechMidnight] replay callouts ON (the list / cards follow the recording)");
        }
        ReplayTag = tag;
        var src = _rpMsSrc;
        src.T = t; src.ViewAs = viewAs;
        if (src.Jumped) { _rpMs.Reset(); _rpPn.Reset(); _rpCz.Reset(); _rpRowsReset = true; }
        src.Fill(_rpMsFrame);
        _rpMs.Log = McDiag.Logs ? (_rpMsLog ??= s => McDiag.Info($"[MechMidnight] replay {_rpMsFrame.Now / 60000:00}:{_rpMsFrame.Now / 1000 % 60:00} {s}")) : null;
        _rpMs.Tick(_rpMsFrame);
        _rpPn.Log = _rpMs.Log;
        _rpPn.Tick(_rpMsFrame);
        _rpCz.Log = _rpMs.Log;
        if (d.IsCavern) _rpCz.Tick(_rpMsFrame);

        // Rows: the live pipeline, then frozen at the replay countdowns.
        if (_rpRowsReset) { _rows.Clear(); _rpRowsReset = false; }
        _acc.Clear();
        long tick = Environment.TickCount64;
        foreach (var r in _rpMs.Rows)
        {
            long dur = r.End > r.Start ? r.End - r.Start : 0;
            var a = Upsert(r.Key, MsGroup, r.Label, r.Color, r.Order, 0, dur, dur > 0 ? tick - (t - r.Start) : 0);
            a.Detail = r.Detail;
        }
        foreach (var r in _rpPn.Rows) PnUpsert(r, tick - (t - r.Start));
        foreach (var r in _rpCz.Rows) CzUpsert(r, tick - (t - r.Start));
        Reconcile();
        FreezeRows(_rpMs.Rows, tick, t);
        FreezeRows(_rpPn.Rows, tick, t);
        FreezeRows(_rpCz.Rows, tick, t);
        Flatten();
        PublishMsCards(d.IsCavern ? _rpCz.Cards : _rpPn.Cards.Count > 0 ? _rpPn.Cards : _rpMs.Cards, t);
    }

    private void FreezeRows(List<MsRow> rows, long tick, int t)
    {
        foreach (var r in rows)
        {
            if (!_rows.TryGetValue(r.Key, out var row)) continue;
            row.Frozen = true;
            if (row.HasTimer) { row.SnapTick = tick; row.SnapRemain = MathF.Max(0f, (r.End - t) / 1000f); }
        }
    }

    private Action<string>? _rpMsLog;
    private bool _rpRowsReset;

    /// <summary>Back to live (replay unloaded / Callouts off / Developer Mode off): the next Poll rebuilds the live output.</summary>
    internal void ReplayCalloutsEnd()
    {
        if (!ReplayOwnsOutput) return;
        ReplayOwnsOutput = false; ReplayTag = "";
        _rpMs?.Reset(); _rpPn.Reset(); _rpCz.Reset();
        _rpMs = null; _rpMsSrc = null; _rpMsData = null;
        ClearOutput();
        ClearMidnightCards();
        _cardChime.Reset();                                    // back to live: its first card chimes
        if (McDiag.Logs) McDiag.Info("[MechMidnight] replay callouts OFF (back to live)");
    }

    // BuildReplayMap (Replay.cs): the replay rules' marks, when they own the output.
    private void ReplayMidnightMap(MinimapView v)
    {
        if (ReplayOwnsOutput && _rpMs != null) { MsMapRegions(v, _rpMs); PnMapRegions(v, _rpPn); }
    }
}
