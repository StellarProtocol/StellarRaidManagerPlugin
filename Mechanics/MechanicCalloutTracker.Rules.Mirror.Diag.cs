using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Stellar.RaidManager;

// [MechMirror] developer lines (Developer Mode + "Mechanic logs" only — every call site tests McDiag.Logs first, so a
// normal player builds no string). One line per NEW mechanic instance (kind, target(s), start), B5 group order,
// mirror lit-set changes, Mirror Ring plan (blocked / will fire per lit mirror) and which mirrors really fired, Ice
// Tether green/red changes, Mirror Beam cycle / targets / step 2, and on-me MOVE edges — enough for the next run to
// validate detection + the EST timings (Rules.Mirror.cs) against the video. Round 1 (2026-11-24) adds the TIMING trail:
// every Mirror warn as it starts ("warn <name>"), then per instance the predicted hit (from that warn, or the fallback
// source) and the real end event where one is observable (tornado spawn, tether freeze, repeat dummies / warn, …).
internal sealed partial class MechanicCalloutTracker
{
    private readonly HashSet<long> _mjLogged = new();
    private readonly Dictionary<int, int> _mjTetherState = new();     // buff uuid → 1 green / 0 red / −1 no line

    private void ResetMirrorDiag() { _mjLogged.Clear(); _mjTetherState.Clear(); }

    private static string MjF1(float v) => v.ToString("0.0", CultureInfo.InvariantCulture);
    private static string MjClock() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private bool MjOnce(string kind, long a, long b)
    {
        if (_mjLogged.Count > 1024) _mjLogged.Clear();
        return _mjLogged.Add(((long)kind.GetHashCode() << 32) ^ (a * 31) ^ b);
    }

    private void MjLogBuff(string kind, in McBuff b)
    {
        if (!MjOnce(kind, b.Target, b.Create)) return;
        var src = Ent(b.Fire);
        long start = MjBuffTick(b, 0), now = Environment.TickCount64;
        McDiag.Info($"[MechMirror] {MjClock()} {kind}: target={NameFor(b.Target)} buff={b.BaseId} dur={b.Dur}ms " +
                    $"fire={(src != null ? src.MonsterId.ToString(CultureInfo.InvariantCulture) : b.Fire == 0 ? "-" : "?")} " +
                    $"create={b.Create} startAge={(start > 0 ? (now - start).ToString(CultureInfo.InvariantCulture) + "ms" : "?")}");
    }

    private void MjLogEnt(string kind, McEnt e, long t0)
    {
        if (!MjOnce(kind, e.Uuid, t0)) return;
        float r = MjDist(e.Pos.x, e.Pos.z, MjCx, MjCz);
        McDiag.Info($"[MechMirror] {MjClock()} {kind}: base={e.MonsterId} uuid={e.Uuid} pos=({MjF1(e.Pos.x)},{MjF1(e.Pos.y)},{MjF1(e.Pos.z)}) " +
                    $"r={MjF1(r)} yaw={(float.IsNaN(e.Facing) ? "?" : MjF1(e.Facing))} startAge={Environment.TickCount64 - t0}ms");
    }

    private void MjLogT(string msg) => McDiag.Info($"[MechMirror] {MjClock()} {msg}");

    // Every Mirror telegraph start (Warns.cs sink) — the raw timeline the predictions are checked against.
    private void MjLogWarn(long show, long host)
    {
        var e = Ent(host);
        string name = show switch
        {
            MjWGuilt => "Guilt Line", MjWBlame => "Blame Mark", MjWWorth => "Worthiness Donut", MjWSpike => "Ice Spikes",
            MjWTank => "Tank Buster", MjWClone => "Clone Strike", MjWBlizzard => "Blizzard Mark", MjWStar => "Star-Track",
            MjWBurst => "Zero-Degree Burst", MjWCircle => "Big Circle", MjWCircleMid => "Big Circle (centre)",
            MjWFire => "Ground Fire", MjWRing => "Mirror Ring", MjWBeam => "Mirror Beam step 1", MjWRepeat => "Mirror Beam step 2",
            _ => "?",
        };
        string who = e == null ? "not in scan yet" : e.IsPlayer ? NameFor(host)
                   : $"base={e.MonsterId} pos=({MjF1(e.Pos.x)},{MjF1(e.Pos.z)})";
        McDiag.Info($"[MechMirror] {MjClock()} warn {show} {name}: host={host} {who}");
    }

    // A buff-on-player mark's timing (once per instance): start source + predicted hit.
    private void MjLogMark(string kind, in McBuff b, long hit, bool fromWarn)
    {
        if (!MjOnce(kind + "#t", b.Target, b.Create)) return;
        long now = Environment.TickCount64, ct = MjBuffTick(b, 0);
        McDiag.Info($"[MechMirror] {MjClock()} {kind} timing: from {(fromWarn ? "WARN start" : "buff create (no warn)")} → hit in " +
                    $"{MjF1((hit - now) / 1000f)}s (= buff create +{(ct > 0 ? (hit - ct).ToString(CultureInfo.InvariantCulture) : "?")}ms) target={NameFor(b.Target)}");
    }

    private void MjLogMove(string name, bool moveOut) =>
        McDiag.Info(name.Length == 0 ? $"[MechMirror] {MjClock()} on-me danger cleared"
            : $"[MechMirror] {MjClock()} on-me {(moveOut ? "MOVE OUT" : "MOVE")}: {name} local=({MjF1(_localPos.x)},{MjF1(_localPos.z)})");

    private void MjLogTether(in McBuff b, bool? through)
    {
        int st = through == null ? -1 : through.Value ? 1 : 0;
        if (_mjTetherState.TryGetValue(b.BuffUuid, out int old) && old == st) return;
        _mjTetherState[b.BuffUuid] = st;
        McDiag.Info($"[MechMirror] {MjClock()} Ice Tether {NameFor(b.Target)}: {(st == 1 ? "GREEN (through a storm)" : st == 0 ? "RED (no storm on the line)" : "no line (clone/player position unknown)")}");
    }

    private void MjLogStarCast(int group, StarGroup g, float x, float z)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 4; i++) if (g.V[i]) sb.Append(" x=").Append(MjStarX[i].ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i < 4; i++) if (g.H[i]) sb.Append(" z=").Append(MjStarZ[i].ToString(CultureInfo.InvariantCulture));
        McDiag.Info($"[MechMirror] {MjClock()} Star-Track group #{group}: clone at ({MjF1(x)},{MjF1(z)}) +{Environment.TickCount64 - g.T0}ms " +
                    $"after group start → strips{sb} (fires in {MjF1((g.Fire - Environment.TickCount64) / 1000f)}s)");
    }

    private void MjLogLit()
    {
        int mask = 0;
        for (int s = 0; s < 6; s++) if (_mjLit[s]) mask |= 1 << s;
        if (mask == _mjLitMask) return;
        _mjLitMask = mask;
        McDiag.Info($"[MechMirror] {MjClock()} mirrors lit: {SlotList(mask)}");
    }

    private void MjLogRingPlan(bool planning)
    {
        int mask = 0;
        if (planning) for (int s = 0; s < 6; s++) if (_mjLit[s] && _ringBlocked[s]) mask |= 1 << s;
        if (!planning) { _ringBlockedMask = -1; return; }
        if (mask == _ringBlockedMask) return;
        _ringBlockedMask = mask;
        int fire = 0;
        for (int s = 0; s < 6; s++) if (_mjLit[s] && !_ringBlocked[s]) fire |= 1 << s;
        McDiag.Info($"[MechMirror] {MjClock()} Mirror Ring plan: blocked {SlotList(mask)} | will fire {SlotList(fire)}");
    }

    private void MjLogRingFired(McEnt e, long t0)
    {
        if (!MjOnce("ring", e.Uuid, t0)) return;
        int s = MjSlotOf(e.Pos.x, e.Pos.z);
        McDiag.Info($"[MechMirror] {MjClock()} Mirror Ring SPAWNED at {(s >= 0 ? MjSlotDeg[s] + "°" : "off-slot")} " +
                    $"pos=({MjF1(e.Pos.x)},{MjF1(e.Pos.z)}) yaw={(float.IsNaN(e.Facing) ? "?" : MjF1(e.Facing))} " +
                    $"(plan said {(s >= 0 && _ringBlocked[s] ? "BLOCKED" : "will fire")})");
    }

    private void MjLogBeamTarget(long t0, long clone, long target)
    {
        var c = Ent(clone);
        int s = c != null ? MjSlotOf(c.Pos.x, c.Pos.z) : -1;
        McDiag.Info($"[MechMirror] {MjClock()} Mirror Beam clone at {(s >= 0 ? MjSlotDeg[s] + "°" : "?")} → {NameFor(target)} " +
                    $"(+{Environment.TickCount64 - t0}ms after the clone warn)");
    }

    private static string SlotList(int mask)
    {
        if (mask == 0) return "none";
        var sb = new StringBuilder();
        for (int s = 0; s < 6; s++)
            if ((mask & (1 << s)) != 0) { if (sb.Length > 0) sb.Append(','); sb.Append(MjSlotDeg[s]).Append('°'); }
        return sb.ToString();
    }
}
