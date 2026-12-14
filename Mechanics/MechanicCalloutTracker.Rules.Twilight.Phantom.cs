using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Phantom Ring: Lampsis blinks to the centre and pulls everyone in (tip 1008015, lockout 829435 14 s, jump ban 829526;
// controller dummy 2002413). Then 3 waves of 8 phantoms 33962 spawn on an r 20 ring at 45° steps, 11 s apart, and walk
// in at ≈0.95 m/s for ≈19.6 s — so TWO waves overlap (the new one at r 20, the previous at r ≈ 9–10). Links between
// neighbouring phantoms of the SAME wave kill ("Link (Raid)"); killing one phantom removes its 2 links = a BREACH.
// To get out you must pass every wave ring that still encloses you (user 2026-12-14): a ring encloses the local player
// when their distance from (0, 0) is below that wave's current radius (mean distance of its alive phantoms).
//   Row "Phantom Ring · Wave n/3" counting to the next wave (wave 3: to its despawn), second line
//   "Kill one phantom to break the line · Rings around you: N · open M".
//   Minimap (Minimap.Twilight.cs): phantom dots + links per wave (never across waves), rings around you strong, the others
//   dimmed; a phantom gone well before its natural life (< 15 s EST) = killed → grey × + green BREACH at the gap.
// Dormant Ember rules (Nightmare / 5-player — never seen on Hard): holder buff 829405 "Lightshaper" → row with the holder;
// ember tips 1008006/08/10/21 are logged (Warns.cs). The ember pickup object 3600 is not drawn (no data yet).
internal sealed partial class MechanicCalloutTracker
{
    private struct TePh { public long Uuid, Spawn; public int Wave; public float Angle, X, Z; public bool Alive; }
    private readonly List<TePh> _tePh = new();           // this ring's phantoms: alive + killed-early (for the BREACH)
    private readonly List<long> _teWaveStart = new();    // spawn tick per wave (index = wave − 1)
    private readonly float[] _teWaveR = new float[8];    // current radius per wave (mean alive distance), 0 = none alive
    private readonly bool[]  _teWaveAround = new bool[8], _teWaveOpen = new bool[8];
    private long _teRingTrig, _teRingIdle;
    private int  _teWaveSeq;                             // global wave id (TePh.Wave); arrays above are indexed id % 8

    private void ResetTwilightPhantom()
    {
        _tePh.Clear(); _teWaveStart.Clear(); _teWaveSeq = 0; _teRingTrig = 0; _teRingIdle = 0; _teRingSig = -1; _teRingDetail = "";
    }

    private void TwilightPhantomRows(long now)
    {
        PhantomTrigger(now);
        PhantomTrack(now);
        PhantomWaveState();
        PhantomRow(now);
        foreach (var b in _buffs)
        {
            if (b.BaseId != TeHolderBuff || Ent(b.Target) is not { IsPlayer: true }) continue;
            AddTarget(Upsert(TeKeyHolder, TeGroup, "Lightshaper", 1, 304, b.Create, b.Dur), b.Target);
        }
    }

    private void PhantomTrigger(long now)
    {
        long t = _teTipRing;
        foreach (var b in _buffs)
            if (b.BaseId == TeLockBuff) { long ct = MjBuffTick(b, now); if (ct > t) t = ct; }
        if (t == 0 && TeFind(TeRingCtl) != null) t = now;
        if (t > _teRingTrig && now - t < TeRingTriggerMs) _teRingTrig = t;
    }

    private void PhantomTrack(long now)
    {
        // Gone phantoms: killed early → kept (alive = false) for the BREACH; natural despawn → dropped.
        for (int i = _tePh.Count - 1; i >= 0; i--)
        {
            var p = _tePh[i];
            if (!p.Alive)
            {
                if (now > p.Spawn + (long)((TePhantomLifeSec + 1f) * 1000f)) _tePh.RemoveAt(i);   // its wave is over
                continue;
            }
            if (Ent(p.Uuid) is { } e)
            {
                if (e.HasPos) { p.X = e.Pos.x; p.Z = e.Pos.z; _tePh[i] = p; }
                continue;
            }
            if (now - p.Spawn < (long)(TePhantomEarlySec * 1000f))
            {
                p.Alive = false; _tePh[i] = p;
                if (McDiag.Logs) TeLog($"phantom killed early (wave {p.Wave}, {MjF1((now - p.Spawn) / 1000f)}s) at ({MjF1(p.X)},{MjF1(p.Z)}) → BREACH");
            }
            else _tePh.RemoveAt(i);
        }
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != TePhantom || !e.HasPos || TePhKnown(e.Uuid)) continue;
            // A new wave = phantoms first seen > TeWaveJoinMs after the last wave started; a 4th wave starts a new ring.
            if (_teWaveStart.Count == 0 || now - _teWaveStart[^1] > TeWaveJoinMs)
            {
                // A 4th wave = the next ring (enrage loop): the label restarts at 1, older phantoms keep their own wave id.
                if (_teWaveStart.Count >= TeWaves) _teWaveStart.Clear();
                _teWaveStart.Add(now);
                _teWaveSeq++;
                if (McDiag.Logs) TeLog($"phantom wave {_teWaveStart.Count} spawned");
            }
            _tePh.Add(new TePh { Uuid = e.Uuid, Spawn = now, Wave = _teWaveSeq, X = e.Pos.x, Z = e.Pos.z,
                                 Angle = MathF.Atan2(e.Pos.x, e.Pos.z), Alive = true });
        }
        if (_tePh.Count > 0) _teRingIdle = 0;
        else if (_teWaveStart.Count > 0)
        {
            if (_teRingIdle == 0) _teRingIdle = now;
            else if (now - _teRingIdle > 3000) { _teWaveStart.Clear(); _teRingTrig = 0; }   // ring over
        }
    }

    private bool TePhKnown(long uuid)
    {
        foreach (var p in _tePh) if (p.Uuid == uuid) return true;
        return false;
    }

    // Per wave: current radius (mean alive distance), "encloses the local player", "has a breach".
    private void PhantomWaveState()
    {
        float lr = _hasLocalPos ? MathF.Sqrt(_localPos.x * _localPos.x + _localPos.z * _localPos.z) : -1f;
        for (int w = 0; w < _teWaveR.Length; w++)
        {
            float sum = 0f; int n = 0; bool open = false;
            foreach (var p in _tePh)
            {
                if (p.Wave % _teWaveR.Length != w) continue;
                if (!p.Alive) { open = true; continue; }
                sum += MathF.Sqrt(p.X * p.X + p.Z * p.Z); n++;
            }
            _teWaveR[w] = n > 0 ? sum / n : 0f;
            _teWaveOpen[w] = open;
            _teWaveAround[w] = n > 0 && lr >= 0f && !_localDead && lr < _teWaveR[w];
        }
    }

    private void PhantomRow(long now)
    {
        int waves = _teWaveStart.Count;
        bool live = _tePh.Count > 0 || (_teRingTrig > 0 && waves == 0 && now - _teRingTrig < 10_000);
        if (!live) return;
        int n = Math.Max(1, waves);
        long start = 0, dur = 0;
        if (waves > 0)
        {
            long ws = _teWaveStart[waves - 1];
            long end = ws + (long)((waves < TeWaves ? TeWaveGapSec : TePhantomLifeSec) * 1000f);
            if (now < end) { start = ws; dur = end - ws; }
            else if (waves < TeWaves) n = waves + 1;   // next wave overdue: its number, untimed (never a guess)
        }
        var a = Upsert(TeKeyPhantom, TeGroup, RingWaveLabel(n), 9, 303, 0, dur, start);
        a.Detail = PhantomDetail();
    }

    private readonly string?[] _teWaveLabel = new string?[TeWaves + 1];
    private string? _teWaveLabelLang;

    private string RingWaveLabel(int n)
    {
        if (McText.Loc?.Language != _teWaveLabelLang) { Array.Clear(_teWaveLabel); _teWaveLabelLang = McText.Loc?.Language; }
        n = Math.Clamp(n, 1, TeWaves);
        return _teWaveLabel[n] ??= McText.F("rm.mech.te.ringWave", n, TeWaves);
    }

    // "Kill one phantom to break the line · Rings around you: N · open M" — rebuilt only when N / M / language change.
    private long _teRingSig = -1;
    private string _teRingDetail = "";
    private string? _teRingLang;

    private string PhantomDetail()
    {
        int around = 0, open = 0;
        for (int w = 0; w < _teWaveR.Length; w++)
            if (_teWaveAround[w]) { around++; if (_teWaveOpen[w]) open++; }
        long sig = around * 16 + open;
        if (sig == _teRingSig && McText.Loc?.Language == _teRingLang) return _teRingDetail;
        _teRingSig = sig; _teRingLang = McText.Loc?.Language;
        string status = around == 0 ? McText.F("rm.mech.te.ringsNone", 0) : McText.F("rm.mech.te.ringsAround", around, open);
        return _teRingDetail = McText.L("rm.mech.te.ringHint") + " · " + status;
    }
}
