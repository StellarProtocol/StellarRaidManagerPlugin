using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Twilight's Edge WARN-START + TIP feed — the Mirror Judgment / Moonveil production sinks of McWarnPatch extended to
// this raid (bound by MirrorWarnGate in Rules.Mirror.Warns.cs while the player is in 13031–13033; cold: once per
// telegraph / tip, show-id filtered before the host read). Every hit is timed from here (Mechanic-Callouts.md "Timing
// rules"). Each warn keeps its host's pose AT the warn (live model position + yaw, one typed read, only for the three
// show ids): the Pacman fan sits on the scissors dummy along ITS yaw, the chop / cleave start at the boss.
// Tips (CallLuaBridge.ShowTips configId): 1008011 Rune Wheel start, 1008013 wheel success, 1008015 Phantom Ring,
// 1008006/08/10/21 Dormant Ember (Nightmare — logged only). Only the latest tick per tip id is kept.
internal sealed partial class MechanicCalloutTracker
{
    private const long TeWPacman = 339515901, TeWChop = 339511901, TeWCleave = 339516301;
    // + the Phase II (Midnight Sun) and III (Polar Night) shows their rules read (MechanicCalloutTracker.Midnight.cs / .Polar.Holes.cs).
    private static readonly HashSet<long> TeWarnShows = TeShows();
    private static HashSet<long> TeShows() { var s = new HashSet<long> { TeWPacman, TeWChop, TeWCleave }; s.UnionWith(MidnightSun.WarnShows); s.UnionWith(PolarNight.WarnShows); return s; }
    private const int TeTipWheel = 1008011, TeTipWheelDone = 1008013, TeTipRing = 1008015;

    private struct TeWarn { public long Show, Host, Tick; public int Seq, Cat; public bool HasPos; public float X, Z, Yaw; }
    private readonly List<TeWarn> _teWarns = new();     // oldest first; ≤ TeWarnCap entries, ≤ TeWarnKeepMs old
    private int _teWarnSeq;
    private const int  TeWarnCap = 128;                 // Phase II meteors add 9 drop warns per volley
    private const long TeWarnKeepMs = 30_000;

    private long _teTipWheel, _teTipWheelDone, _teTipRing, _teTipEmber;

    private void ResetTwilightWarns()
    {
        _teWarns.Clear(); _teWarnSeq = 0; _teTipWheel = _teTipWheelDone = _teTipRing = _teTipEmber = 0;
    }

    // Game thread, inside the Init postfix (the tracker poll runs on the same thread — no locking).
    private void OnTwilightWarn(long show, long host, int cat)
    {
        long now = Environment.TickCount64;
        while (_teWarns.Count > 0 && (_teWarns.Count >= TeWarnCap || now - _teWarns[0].Tick > TeWarnKeepMs)) _teWarns.RemoveAt(0);
        var w = new TeWarn { Show = show, Host = host, Tick = now, Seq = ++_teWarnSeq, Cat = cat, Yaw = float.NaN };
        if (Ent(host) is { } e)
        {
            if (e.GoComp != null && TryGoPos(e.GoComp, out var p) && !(p.x == 0f && p.z == 0f)) { w.HasPos = true; w.X = p.x; w.Z = p.z; }
            else if (e.HasPos) { w.HasPos = true; w.X = e.Pos.x; w.Z = e.Pos.z; }
            if (e.GoComp != null && TryGoYaw(e.GoComp, out float yaw)) w.Yaw = yaw;
            else w.Yaw = e.Facing;
        }
        _teWarns.Add(w);
        // Developer Mode: the warn yaw — the Pacman notch direction is NOT verified (spec), this line is how we check it.
        if (McDiag.Logs)
            TeLog($"warn {show} cat={cat} host={(Ent(host)?.MonsterId ?? 0)}/{host} pose={(w.HasPos ? $"({MjF1(w.X)},{MjF1(w.Z)}) yaw={(float.IsNaN(w.Yaw) ? "?" : MjF1(w.Yaw))}" : "none")}");
    }

    private void OnTwilightTip(int id)
    {
        long now = Environment.TickCount64;
        switch (id)
        {
            case TeTipWheel:     _teTipWheel = now; break;
            case TeTipWheelDone: _teTipWheelDone = now; break;
            case TeTipRing:      _teTipRing = now; break;
            case 1008006: case 1008008: case 1008010: case 1008021: _teTipEmber = now; break;   // Dormant Ember (Nightmare)
            default: return;
        }
        if (McDiag.Logs) TeLog($"tip {id}");
    }

    // A warn whose host was not scanned at its warn (a dummy that spawns with it) takes the host's scan pose later.
    private void TeResolvePose(ref TeWarn w)
    {
        if (w.HasPos || Ent(w.Host) is not { HasPos: true } e) return;
        w.X = e.Pos.x; w.Z = e.Pos.z; w.HasPos = true;
        if (float.IsNaN(w.Yaw)) w.Yaw = e.Facing;
    }
}
