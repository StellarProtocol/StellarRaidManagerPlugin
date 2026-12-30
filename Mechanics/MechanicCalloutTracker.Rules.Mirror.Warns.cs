using System;
using System.Collections.Generic;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// Mirror Judgment WARN-START feed (fix round 1, 2026-11-24). Test run 3 showed every step timed from a spawn / mirror
// light-up / buff create ran early: Star-Track and Mirror Beam telegraphs start ~1.8 s AFTER their clones spawn, Tank
// Buster hits at its warn end (3 s) not its buff end (5 s), Big Circles' warns lead their casters. So every Mirror hit is
// timed from the game's ground-telegraph START (+ its duration / a measured offset) — Mechanic-Callouts.md "Timing rules".
// The only place that start exists is ZWarningEffectShowInfo.Init (McWarnPatch's postfix); this partial is its one
// PRODUCTION consumer: the hook is installed on the first poll inside a Mirror Judgment scene (cold: once per telegraph)
// and released again when the player leaves (unless a developer consumer still wants it). The postfix filters on
// MjWarnShows before reading the host, so every other telegraph costs a HashSet lookup.
// Rules read the buffer two ways: MjWarnTick (latest start of a show id on a host, e.g. Tank Buster on its target) and a
// per-rule sequence watermark (each warn processed once — groupings: Ice Spikes, Star-Track, Big Circles, Mirror Beam).
// Before the first Mirror warn of the scene arrives (MjWarnFeedOk false — hook failed / not yet fired) the rules fall
// back to their old sources (casts, buff creates, spawns).
internal sealed partial class MechanicCalloutTracker
{
    // Show ids (= warn config ids). Mobbing: Guilt Line, Blame Mark, Worthiness Donut (4 warns at once).
    private const long MjWGuilt = 340006201, MjWBlame = 884852, MjWWorth = 340006401;
    // Boss: Ice Spikes (2 per wave, dummies 3400002), Tank Buster (on the target), Clone Strike (1-player mark; the
    // 2-player 884804 has NO warn), Blizzard Mark (2 warns per player, 6 s + 4 s), Star-Track strip, Zero-Degree Burst
    // (boss donut), Big Circles (34005) + centre circle (34035), Ground Fire, Mirror Ring, Mirror Beam step 1 / step 2.
    private const long MjWSpike = 340005201, MjWTank = 884800, MjWClone = 884841, MjWBlizzard = 884857,
                       MjWStar = 340000601, MjWBurst = 340002101, MjWCircle = 340005401, MjWCircleMid = 340006901,
                       MjWFire = 884843, MjWRing = 340006801, MjWBeam = 340001401, MjWRepeat = 340005701;
    private static readonly HashSet<long> MjWarnShows = new()
    {
        MjWGuilt, MjWBlame, MjWWorth, MjWSpike, MjWTank, MjWClone, MjWBlizzard, MjWStar, MjWBurst, MjWCircle,
        MjWCircleMid, MjWFire, MjWRing, MjWBeam, MjWRepeat,
    };

    private struct MjWarn { public long Show, Host, Tick; public int Seq; }
    private readonly List<MjWarn> _mjWarns = new();     // oldest first; ≤ MjWarnCap entries, ≤ MjWarnKeepMs old
    private int _mjWarnSeq;                               // sequence of the newest warn (0 = none this scene)
    private const int  MjWarnCap = 128;
    private const long MjWarnKeepMs = 30_000;

    /// <summary>At least one Mirror telegraph arrived this scene → the hook works; else rules use their fallbacks.</summary>
    private bool MjWarnFeedOk => _mjWarnSeq > 0;

    private void ResetMirrorWarns() { _mjWarns.Clear(); _mjWarnSeq = 0; }

    // Poll: inside a Mirror Judgment or Illusory Moonveil Wilds scene → hook installed (lazy, once) + that scene's sink
    // bound (Moonveil: Rules.Moonveil.Warns.cs); anywhere else → sink unbound and the hook released unless the recorder /
    // Telegraph diag still uses it. The two sinks are cached delegates (bound once — no per-poll allocation).
    private Action<long, long, int>? _mjSink, _mvSink, _teSink;
    private Action<int>? _teTipSink, _mvTipSink;

    private void MirrorWarnGate(SceneDef? def)
    {
        var kind = def?.Kind;
        if (kind == SceneKind.MirrorJudgment || kind == SceneKind.Moonveil || kind == SceneKind.Twilight || kind == SceneKind.CavernZero)
        {
            bool mv = kind == SceneKind.Moonveil, te = kind == SceneKind.Twilight, cz = kind == SceneKind.CavernZero;
            var sink = te || cz ? (_teSink ??= OnTwilightWarn) : mv ? (_mvSink ??= OnMoonveilWarn) : (_mjSink ??= OnMirrorWarn);
            // Cavern Zero shares the raid's sink and buffer (_teWarns), never its show ids → the id list is compared too.
            var shows = cz ? CzWarnShows : te ? TeWarnShows : mv ? MvWarnShows : MjWarnShows;
            if (ReferenceEquals(McWarnPatch.Live, sink) && ReferenceEquals(McWarnPatch.LiveShows, shows) && McWarnPatch.Installed) return;
            EnsureWarnPatch();
            McWarnPatch.LiveShows = shows;
            McWarnPatch.Live = sink;
            // Twilight's Edge also reads tip banners (Rune Wheel start / success, Phantom Ring) — Rules.Twilight.Warns.cs.
            // Moonveil reads the Hidden Bomb tips (start / bomb located / fail) — Rules.Moonveil.HiddenBomb.cs.
            McWarnPatch.LiveTip = te ? (_teTipSink ??= OnTwilightTip) : mv ? (_mvTipSink ??= OnMoonveilTip) : null;
            return;
        }
        if (McWarnPatch.Live == null) return;
        McWarnPatch.Live = null; McWarnPatch.LiveShows = null; McWarnPatch.LiveTip = null;
        ReleaseWarnPatchIfUnused();
    }

    // Game thread, inside the Init postfix (the tracker poll runs on the same thread — no locking). `cat` unused here.
    private void OnMirrorWarn(long show, long host, int cat)
    {
        long now = Environment.TickCount64;
        while (_mjWarns.Count > 0 && (_mjWarns.Count >= MjWarnCap || now - _mjWarns[0].Tick > MjWarnKeepMs)) _mjWarns.RemoveAt(0);
        _mjWarns.Add(new MjWarn { Show = show, Host = host, Tick = now, Seq = ++_mjWarnSeq });
        if (McDiag.Logs) MjLogWarn(show, host);
    }

    // Latest start tick of `show` hosted by `host` within [from, to] (0 = none). Newest first, stops below `from`.
    private long MjWarnTick(long show, long host, long from, long to = long.MaxValue)
    {
        for (int i = _mjWarns.Count - 1; i >= 0; i--)
        {
            var w = _mjWarns[i];
            if (w.Tick < from) break;
            if (w.Show == show && w.Host == host && w.Tick <= to) return w.Tick;
        }
        return 0;
    }

    // Buff-on-player mark timed from its warn: duration RELATIVE TO THE BUFF CREATE so the row keeps the buff's create as
    // its identity (a warn found a scan later only re-snaps the countdown — it never becomes a new occurrence that would
    // re-fire the "— YOU" card). show 0 = no warn exists for this mark → `sec` from the create. hitTick = the hit, local.
    private long MjMarkDur(in McBuff b, long show, float sec, long now, out long hitTick, out bool fromWarn)
    {
        long ct = MjBuffTick(b, now);
        long w = show != 0 ? MjWarnTick(show, b.Target, ct - 2000, ct + 1000) : 0;
        fromWarn = w > 0;
        hitTick = (fromWarn ? w : ct) + (long)(sec * 1000f);
        return Math.Max(1, hitTick - ct);
    }
}
