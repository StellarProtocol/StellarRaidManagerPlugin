using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Illusory Moonveil Wilds WARN-START feed — the Mirror Judgment production sink of McWarnPatch extended to these scenes
// (spec "Normal-player telegraph source"; same cold Init postfix, show-id filtered, bound by MirrorWarnGate in
// Rules.Mirror.Warns.cs while the player is inside a Moonveil scene). Every Moonveil hit is timed from here.
// Each warn is stored with the host's pose AT the warn (live model position + yaw — one typed read, only for the few
// show ids below): Iaido Slash strips start at the boss's spot at THAT warn along its yaw, the Archer Line from the Archer
// Soul, the Guitar Rings centre on their dummy, the Big Circle on the boss. A host not scanned yet (a dummy that spawns
// just after its warn) has no pose → the rule resolves it from the scan later.
// The Hide and Seek verdict (warn 881909 around the LOCAL player, re-sent every 0.5 s, category 0 = red / 1 = green)
// is not buffered: only the latest category + tick is kept.
internal sealed partial class MechanicCalloutTracker
{
    private const long MvWDrop = 19050201, MvWArcher = 334016001, MvWSonic = 334016301, MvWIaido = 334012001,
                       MvWBomb = 881921, MvWBig = 334011001, MvWRingIn = 334018001, MvWRingMid = 334018101,
                       MvWRingOut = 334018201, MvWVerdict = 881909;
    private static readonly HashSet<long> MvWarnShows = new()
    {
        MvWDrop, MvWArcher, MvWSonic, MvWIaido, MvWBomb, MvWBig, MvWRingIn, MvWRingMid, MvWRingOut, MvWVerdict,
    };

    private struct MvWarn { public long Show, Host, Tick; public int Seq; public bool HasPos; public float X, Z, Yaw; }
    private readonly List<MvWarn> _mvWarns = new();      // oldest first; ≤ MvWarnCap entries, ≤ MvWarnKeepMs old
    private int _mvWarnSeq;
    private const int  MvWarnCap = 96;
    private const long MvWarnKeepMs = 30_000;

    // Hide and Seek verdict: latest category of warn 881909 on the local player (−1 = none) and when it arrived.
    private int  _mvVerdictCat = -1;
    private long _mvVerdictTick;

    private void ResetMoonveilWarns() { _mvWarns.Clear(); _mvWarnSeq = 0; _mvVerdictCat = -1; _mvVerdictTick = 0; }

    // Game thread, inside the Init postfix (the tracker poll runs on the same thread — no locking).
    private void OnMoonveilWarn(long show, long host, int cat)
    {
        long now = Environment.TickCount64;
        if (show == MvWVerdict)
        {
            if (!MjIsLocal(host)) return;
            if (McDiag.Logs && cat != _mvVerdictCat) MvLog($"Hide and Seek verdict cat={cat} ({(cat == 1 ? "green" : "red")})");
            _mvVerdictCat = cat; _mvVerdictTick = now;
            return;
        }
        while (_mvWarns.Count > 0 && (_mvWarns.Count >= MvWarnCap || now - _mvWarns[0].Tick > MvWarnKeepMs)) _mvWarns.RemoveAt(0);
        var w = new MvWarn { Show = show, Host = host, Tick = now, Seq = ++_mvWarnSeq, Yaw = float.NaN };
        if (Ent(host) is { } e)
        {
            if (e.GoComp != null && TryGoPos(e.GoComp, out var p) && !(p.x == 0f && p.z == 0f)) { w.HasPos = true; w.X = p.x; w.Z = p.z; }
            else if (e.HasPos) { w.HasPos = true; w.X = e.Pos.x; w.Z = e.Pos.z; }
            if (e.GoComp != null && TryGoYaw(e.GoComp, out float yaw)) w.Yaw = yaw;
            else w.Yaw = e.Facing;
        }
        _mvWarns.Add(w);
        if (McDiag.Logs)
            MvLog($"warn {show} host={(Ent(host)?.MonsterId ?? 0)}/{host} pose={(w.HasPos ? $"({MjF1(w.X)},{MjF1(w.Z)}) yaw={(float.IsNaN(w.Yaw) ? "?" : MjF1(w.Yaw))}" : "none")}");
    }

    // Latest start tick of `show` (any host) within [from, to] (0 = none).
    private long MvWarnTick(long show, long from, long to = long.MaxValue)
    {
        for (int i = _mvWarns.Count - 1; i >= 0; i--)
        {
            var w = _mvWarns[i];
            if (w.Tick < from) break;
            if (w.Show == show && w.Tick <= to) return w.Tick;
        }
        return 0;
    }

    // Fills a pose the warn lacked (host not scanned at the warn) from the scan — the host's position then.
    private void MvResolvePose(ref float x, ref float z, ref float yaw, ref bool hasPos, long host)
    {
        if (hasPos || Ent(host) is not { HasPos: true } e) return;
        x = e.Pos.x; z = e.Pos.z; hasPos = true;
        if (float.IsNaN(yaw)) yaw = e.Facing;
    }

    /// <summary>The game's Hide and Seek verdict for the local player: 1 green (rule met), 0 red, −1 none / stale.</summary>
    private int MvVerdict(long since) =>
        _mvVerdictCat >= 0 && _mvVerdictTick >= since && Environment.TickCount64 - _mvVerdictTick <= MvVerdictStaleMs ? _mvVerdictCat : -1;
}
