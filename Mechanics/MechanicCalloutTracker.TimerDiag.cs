using System;
using System.Collections.Generic;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// Countdown diagnostics — Developer Mode + "Countdown vs game timers" only (McDiag.Timer; no behaviour change — the countdown math in Rows.cs is untouched). User report: countdowns
// feel inaccurate. These lines tell "game vs us" apart:
//   [MechTimer] new <scene> <group>/<label> buff=<id> create=<ms> dur=<ms> serverNow=<ms> remainOurs=<ms> remainGame=n/a clockSynced=<bool>
//       — every NEW buff-based row occurrence. remainGame is n/a: BuffItem exposes only CreateTime + Duration (dump.cs
//       175582; Buff-Tracking.md §3/§7 — no remain/expire field), so "ours" = create + dur − serverNow is the only figure.
//   [MechTimer] fixed <scene> <group>/<label> dur=<ms> start=<cast|first-seen|buff-create> lag=<ms since start>
//       — fixed-duration rows (tower 40 s, clone 10 s, gravity 8.5 s, pinball 6 s [start=spawn|moving], shadow 15 s, hit 4 s, resolve 5 s).
//   [MechTimer] resnap <group>/<label> create <old>→<new> dur <old>→<new> remainOurs=<ms>
//   [MechTimer] ended <group>/<label> at remainOurs=<ms> serverSkew=<ms>
//       — remainOurs > 0 when the row vanished ⇒ we still showed time (our timer slow / buff removed early);
//         0 ⇒ we had already reached 0 (we hit 0 early, or the game kept it). serverSkew = (create + dur) − serverNow at
//         removal for buff rows (positive ⇒ the game removed it before our predicted expiry).
// Readout: "Server clock offset vs buffs: avg <ms> (n)" over the last 20 buff rows that ended — a constant skew
// shows up as a stable non-zero average (early cleanses / phase ends also land here, so read it as a trend).
internal sealed partial class MechanicCalloutTracker
{
    private const int SkewWindow = 20;
    private readonly Queue<long> _skews = new();

    public string TimerSkewText
    {
        get
        {
            if (_skews.Count == 0) return "no ended buff rows yet";
            long sum = 0;
            foreach (var v in _skews) sum += v;
            return $"avg {sum / _skews.Count} ms (n={_skews.Count})";
        }
    }

    private static string RowName(McRow r) => $"{r.Group}/{r.Label}";
    private static long Ms(float sec) => sec < 0f ? -1 : (long)(sec * 1000f);

    private static int BuffIdOfKey(string key)
    {
        int n = 0;
        while (n < key.Length && char.IsDigit(key[n])) n++;
        return n > 0 && int.TryParse(key.AsSpan(0, n), out int id) ? id : 0;
    }

    private void TimerNew(SceneDef def, McRow r)
    {
        if (r.StartTick > 0)
        {
            McDiag.Info($"[MechTimer] fixed {def.Name} {RowName(r)} dur={r.DurationMs} " +
                               $"lag={Environment.TickCount64 - r.StartTick}ms");
            return;
        }
        if (r.CreateMs <= 0 && r.DurationMs <= 0)               // untimed row: lifetime only (Expiry.cs)
        {
            McDiag.Info($"[MechTimer] untimed {def.Name} {RowName(r)} appeared");
            return;
        }
        long now = ServerNowMs();               // (the clock-bias sample itself is taken by Occurrence.cs, always)
        McDiag.Info($"[MechTimer] new {def.Name} {RowName(r)} buff={BuffIdOfKey(r.Key)} create={r.CreateMs} dur={r.DurationMs} " +
                           $"mech={MechKey(r)} offset={(long)(RowHitOffset(r) * 1000f)} bias={ClockBiasMs} " +
                           $"serverNow={_services.CombatSnapshot.ServerNowMs} remainOurs={Ms(r.RemainSec)} remainGame=n/a clockSynced={now > 0}");
    }

    private void TimerResnap(McRow r, long oldCreate, long oldDur)
    {
        if (!r.HasTimer) return;
        McDiag.Info($"[MechTimer] resnap {RowName(r)} create {oldCreate}→{r.CreateMs} dur {oldDur}→{r.DurationMs} " +
                           $"remainOurs={Ms(r.RemainSec)}");
    }

    private void TimerEnded(McRow r)
    {
        if (!r.HasTimer)
        {
            // A presence row living the whole fight = a pooled / persistent entity (audit RISK rows).
            if (r.CreateMs <= 0 && r.SeenTick > 0)
                McDiag.Info($"[MechTimer] untimed {RowName(r)} gone after {Environment.TickCount64 - r.SeenTick}ms");
            return;
        }
        string skew = "n/a";
        long now = ServerNowMs();
        if (r.StartTick <= 0 && r.CreateMs > 0 && now > 0)
        {
            long s = r.CreateMs + r.DurationMs - now;
            skew = s.ToString();
            _skews.Enqueue(s);
            if (_skews.Count > SkewWindow) _skews.Dequeue();
        }
        // Early removal 150 ms..3.5 s before expiry = a hit-offset candidate. LOG ONLY (no auto-learning, HitOffset.cs).
        string would = r.StartTick <= 0 && r.CreateMs > 0 && r.RemainSec > 0.15f && r.RemainSec < 3.5f
            ? $" would-learn={Ms(r.RemainSec)}" : "";
        McDiag.Info($"[MechTimer] ended {RowName(r)} at remainOurs={Ms(r.RemainSec)} serverSkew={skew} " +
                           $"mech={MechKey(r)} offset={(long)(r.OffsetSec * 1000f)} bias={ClockBiasMs}{would}");
    }
}
