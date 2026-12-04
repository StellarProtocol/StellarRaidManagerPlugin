using System;

namespace Stellar.RaidManager;

// Ice Spikes (was "Spread"; renamed to what players see, user 2026-11-24) — buff 884807 (6 s) on 2 players, fire = boss.
// A wave = TWO spikes under each marked player: spike warn 340005201 (1.5 s, dummies 3400002 at the player's spot) at
// mark +0 and ≈ +2.0 s → each hit lands at its spike WARN START + 1.5 s (≈ mark +1.5 s / +3.5 s — user-confirmed in game,
// fix 1d). No third hit at the buff end. ONE phased row "Ice Spikes · 1/2" counting to spike 1, then "Ice Spikes · 2/2"
// counting to spike 2 (phase split = the gap; both phase words empty, the label carries the step); the row and the
// minimap circles end at the 2nd hit, not the 6 s buff end. Identity = the buff create (Warns.cs MjMarkDur: the on-me
// "Ice Spikes — YOU" card must not refire when a warn shows up a scan after the buff). Until the 2nd spike's warn
// arrives it is predicted at spike 1 + MjSpikeGapSec; without any warn (feed down) spike 1 = the buff create.
internal sealed partial class MechanicCalloutTracker
{
    private long _spikeW1, _spikeW2;      // current wave's spike warn starts (0 = not seen)
    private int  _spikeSeq;               // warn watermark (each warn processed once)
    private long _spikeEndLogged;         // developer log: the wave (W1) whose end was logged

    private void ResetMirrorSpikes() { _spikeW1 = _spikeW2 = 0; _spikeSeq = 0; _spikeEndLogged = 0; }

    private void MirrorSpikeRows(long now)
    {
        foreach (var w in _mjWarns)
        {
            if (w.Seq <= _spikeSeq || w.Show != MjWSpike) continue;
            if (_spikeW1 == 0 || w.Tick - _spikeW1 > MjSpikeWaveMs)
            {
                _spikeW1 = w.Tick; _spikeW2 = 0;
                if (McDiag.Logs) MjLogT($"Ice Spikes: spike 1 warn → hit in {MjF1(MjSpikeHitSec)}s");
            }
            else if (_spikeW2 == 0 && w.Tick - _spikeW1 >= MjSpikeJoinMs)
            {
                _spikeW2 = w.Tick;
                if (McDiag.Logs) MjLogT($"Ice Spikes: spike 2 warn +{w.Tick - _spikeW1}ms after spike 1 (predicted +{(long)(MjSpikeGapSec * 1000f)}ms) → hit in {MjF1(MjSpikeHitSec)}s");
            }
        }
        _spikeSeq = _mjWarnSeq;

        bool any = false;
        long create = 0, ct = 0;
        foreach (var b in _buffs)
        {
            if (b.BaseId != MjSpreadBuff || Ent(b.Target) is not { IsPlayer: true }) continue;
            if (!any || (b.Create > 0 && (create <= 0 || b.Create < create))) { create = b.Create; ct = MjBuffTick(b, now); }
            any = true;
        }
        if (!any) return;

        long spikeMs = (long)(MjSpikeHitSec * 1000f);
        bool fromWarn = _spikeW1 > 0 && Math.Abs(_spikeW1 - ct) <= MjSpikeWaveMs;
        long w1 = fromWarn ? _spikeW1 : ct;
        long w2 = fromWarn && _spikeW2 > 0 ? _spikeW2 : w1 + (long)(MjSpikeGapSec * 1000f);
        long hit1 = w1 + spikeMs, hit2 = w2 + spikeMs;
        if (now >= hit2)
        {
            if (McDiag.Logs && _spikeEndLogged != w1)
            {
                _spikeEndLogged = w1;
                MjLogT($"Ice Spikes: wave over at the 2nd hit (+{hit2 - ct}ms after the buff create; buff still up, " +
                       $"timing from {(fromWarn ? "warns" : "the buff create — no warn")})");
            }
            return;
        }
        var a = Upsert(MjKeySpread, MjGroup, StepLabel("Ice Spikes", now < hit1 ? 1 : 2, 2), 0, 130, create, Math.Max(1, hit2 - ct));
        a.PhaseSplitSec = (hit2 - hit1) / 1000f;
        a.Phase1 = ""; a.Phase2 = "";
        foreach (var b in _buffs)
            if (b.BaseId == MjSpreadBuff && Ent(b.Target) is { IsPlayer: true }) AddTarget(a, b.Target);
    }
}
