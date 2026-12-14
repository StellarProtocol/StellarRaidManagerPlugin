using System;
using System.Text;

namespace Stellar.RaidManager;

// What the Rune Wheel close-up panel (Plugin.MechanicWheel.cs) and the row show — refreshed every scan while a wheel is live.
// Ring index 0 inner (the REFERENCE), 1 middle, 2 outer.
internal sealed class TeWheelView
{
    public bool Active, Done;                          // Done = success seen: "ALIGNED" for a moment, then the wheel ends
    public int  Rune;                                   // target rune 1 / 4 (0 = not known yet)
    public readonly float[] Yaw = new float[3];         // ring model yaw (0 = +Z = north, growing clockwise from above)
    public readonly bool[]  HasYaw = new bool[3];
    public readonly int[]   Count = new int[3];         // living players in the ring's turning zone
    public readonly int[]   Dir = new int[3];           // OBSERVED turn: +1 CW, −1 CCW, 0 stopped
    public readonly float[] Err = new float[3];         // error vs the solved relation (inner = 0): + = ahead (turn CCW)
    public readonly float[] Eta = new float[3];         // seconds to align at 10°/s along the observed turn, −1 = none
    public readonly bool[]  Wrong = new bool[3];        // turning away → Eta is the long way round (amber)
    public bool Aligned;
    public int  Version;                                // bumps every update (panel repaint trigger)

    // Solved offsets vs the inner ring (RUNE_WHEEL.txt §3, 4 successes): rune 1 mid +180 / outer −90; rune 4 mid +90 / outer −90.
    public static float Offset(int rune, int ring) =>
        ring == 0 ? 0f : rune == 1 ? (ring == 1 ? 180f : -90f) : rune == 4 ? (ring == 1 ? 90f : -90f) : 0f;
}

// Rune Wheel (3395164): the boss gets a target rune (buff 829506 = rune 1 / 829509 = rune 4, dur 0 — no timer, spec option
// B); each of the 3 rings (103401/02/03) turns at 10°/s while players stand in its zone (odd = CW, even = CCW, none =
// stops). Success = the rings at fixed offsets from each other within ≈5° (RUNE_WHEEL.txt). Row "Rune Wheel · Rune N",
// untimed, second line "Target rune N · Middle +37° · Outer -58°" → "Target rune N · ALIGNED".
// Starts: tip 1008011, boss cast 3395164, or the target / ring-layout buffs. ENDS (never sticks — user 2026-12-14), first of:
// success (tip 1008013 / lit buffs 829513-15 / 829521-23 → "ALIGNED" 2 s, then removed), the boss target buff removed,
// the ring-layout buffs 829502-04 removed, the boss gone (died / despawned / wipe), scene change (ResetScene), 180 s cap.
// Yaw = rendered model rotation (Quick reference: ModelGoComp.Rotation). Direction = OBSERVED yaw rate (not the predicted
// parity — other players' render lag makes our count ±0.2 s off the server's, RUNE_WHEEL.txt §5).
internal sealed partial class MechanicCalloutTracker
{
    public readonly TeWheelView Wheel = new();
    private readonly float[] _teRate = new float[3], _tePrevYaw = new float[3];
    private readonly long[] _tePrevTick = new long[3];
    private long _teWheelStart, _teWheelDoneAt, _teWheelLog, _teWheelEndAt;
    private long _teWheelCastSeen;                       // newest wheel cast tick handled (the cast log keeps 64)
    private bool _teSawTarget, _teSawLayout;

    private void ResetTwilightWheel() { WheelEnd(""); _teWheelCastSeen = 0; }

    private void TwilightWheelRows(long now)
    {
        int rune = 0; bool layout = false, lit = false;
        foreach (var b in _buffs)
        {
            if (b.BaseId == TeRune1Buff && Ent(b.Target)?.MonsterId == TeBoss) rune = 1;
            else if (b.BaseId == TeRune4Buff && Ent(b.Target)?.MonsterId == TeBoss) rune = 4;
            else if (b.BaseId >= 829502 && b.BaseId <= 829504) layout = true;
            else if ((b.BaseId >= 829513 && b.BaseId <= 829515) || (b.BaseId >= 829521 && b.BaseId <= 829523)) lit = true;
        }
        bool cast = false;
        for (int i = 0; i < _casts.Count; i++)
        {
            var c = _casts[i];
            if (c.SkillId != TeWheelCast || c.Tick <= _teWheelCastSeen) continue;
            cast = true; _teWheelCastSeen = c.Tick;
        }
        bool tipStart = _teTipWheel > 0 && now - _teTipWheel < 3000;
        var w = Wheel;

        if (!w.Active)
        {
            if (!(tipStart || cast || rune != 0 || layout) || lit) return;
            // Buffs lingering a scan past an end must not revive the wheel (only a fresh tip / cast may, right away).
            if (!tipStart && !cast && now - _teWheelEndAt < 5000) return;
            w.Active = true; w.Done = false; _teWheelStart = now; _teSawTarget = _teSawLayout = false; _teWheelDoneAt = 0;
            for (int r = 0; r < 3; r++) { _teRate[r] = 0f; _tePrevTick[r] = 0; }
            if (McDiag.Logs) TeLog($"rune wheel start ({(tipStart ? "tip" : cast ? "cast" : rune != 0 ? "target buff" : "ring buffs")})");
        }
        if (rune != 0) { _teSawTarget = true; w.Rune = rune; }
        if (layout) _teSawLayout = true;

        // ── End checks (success first: it shows ALIGNED briefly) ──
        if (!w.Done && (lit || (_teTipWheelDone > _teWheelStart)))
        { w.Done = true; _teWheelDoneAt = now; if (McDiag.Logs) TeLog($"rune wheel success ({(lit ? "lit runes" : "tip")})"); }
        if (w.Done && now - _teWheelDoneAt > TeWheelDoneMs) { WheelEnd("success shown"); return; }
        if (!w.Done)
        {
            if (_teSawTarget && rune == 0) { WheelEnd("target buff removed"); return; }
            if (_teSawLayout && !layout) { WheelEnd("ring buffs removed"); return; }
            if (TeFind(TeBoss) == null) { WheelEnd("boss gone"); return; }
            if (now - _teWheelStart > TeWheelMaxMs) { WheelEnd("timeout"); return; }
            // Started by a tip / cast that never produced a wheel: give up after 15 s without any wheel buff.
            if (!_teSawTarget && !_teSawLayout && now - _teWheelStart > 15_000) { WheelEnd("no wheel buffs"); return; }
        }

        if (!w.Done) WheelMeasure(now);
        w.Version++;
        Upsert(TeKeyWheel, TeGroup, WheelLabel(w.Rune), 10, 306, 0, 0).Detail = WheelDetail();
        if (McDiag.Logs && now - _teWheelLog >= 1000)
        {
            _teWheelLog = now;
            TeLog($"wheel rune={w.Rune} yaw=({MjF1(w.Yaw[0])},{MjF1(w.Yaw[1])},{MjF1(w.Yaw[2])}) on=({w.Count[0]},{w.Count[1]},{w.Count[2]}) " +
                  $"dir=({w.Dir[0]},{w.Dir[1]},{w.Dir[2]}) err mid={MjF1(w.Err[1])} out={MjF1(w.Err[2])} aligned={w.Aligned}");
        }
    }

    private void WheelEnd(string why)
    {
        if (Wheel.Active && McDiag.Logs) TeLog($"rune wheel end: {why}");
        if (Wheel.Active) _teWheelEndAt = Environment.TickCount64;
        Wheel.Active = false; Wheel.Done = false; Wheel.Rune = 0; Wheel.Aligned = false; Wheel.Version++;
        _teSawTarget = _teSawLayout = false; _teWheelDoneAt = 0;
    }

    private void WheelMeasure(long now)
    {
        var w = Wheel;
        for (int r = 0; r < 3; r++)
        {
            var ring = TeFind(TeRingIn + r);
            w.HasYaw[r] = ring != null && !float.IsNaN(ring.Facing);
            if (!w.HasYaw[r]) { w.Dir[r] = 0; continue; }
            float yaw = ring!.Facing;
            if (_tePrevTick[r] > 0 && now > _tePrevTick[r])
            {
                float rate = DeltaDeg(yaw, _tePrevYaw[r]) / ((now - _tePrevTick[r]) / 1000f);
                _teRate[r] = 0.5f * _teRate[r] + 0.5f * rate;   // light smoothing over ~2 scans
            }
            _tePrevYaw[r] = yaw; _tePrevTick[r] = now; w.Yaw[r] = yaw;
            w.Dir[r] = _teRate[r] > TeWheelStopRate ? 1 : _teRate[r] < -TeWheelStopRate ? -1 : 0;
        }
        for (int r = 0; r < 3; r++) w.Count[r] = 0;
        foreach (var e in _ents.Values)
        {
            if (!e.IsPlayer || e.IsDead || !e.HasPos || MathF.Abs(e.Pos.y - TeFloorY) > 8f) continue;
            float d = MathF.Sqrt(e.Pos.x * e.Pos.x + e.Pos.z * e.Pos.z);
            for (int r = 0; r < 3; r++) if (d >= TeZoneIn[r] && d <= TeZoneOut[r]) { w.Count[r]++; break; }
        }
        w.Aligned = false;
        if (w.Rune == 0 || !w.HasYaw[0]) return;
        bool all = true;
        for (int r = 1; r < 3; r++)
        {
            w.Eta[r] = -1f; w.Wrong[r] = false;
            if (!w.HasYaw[r]) { all = false; continue; }
            float e = TeWrap(w.Yaw[r] - w.Yaw[0] - TeWheelView.Offset(w.Rune, r));
            w.Err[r] = e;
            if (MathF.Abs(e) <= TeAlignTolDeg) continue;
            all = false;
            float rel = _teRate[r] - _teRate[0];
            if (MathF.Abs(rel) < TeWheelStopRate) continue;
            bool toward = (rel > 0f) == (e < 0f);
            w.Wrong[r] = !toward;
            w.Eta[r] = (toward ? MathF.Abs(e) : 360f - MathF.Abs(e)) / TeWheelRate;
        }
        w.Aligned = all;
    }

    // ── Row text (cached; rebuilt only when the rune / rounded errors / language change) ──────────────────────
    private string? _teWheelLabelLang;
    private string _teWheelLabel0 = "", _teWheelLabel1 = "", _teWheelLabel4 = "";

    private string WheelLabel(int rune)
    {
        if (McText.Loc?.Language != _teWheelLabelLang)
        {
            _teWheelLabelLang = McText.Loc?.Language;
            _teWheelLabel0 = McText.T("Rune Wheel");
            _teWheelLabel1 = McText.F("rm.mech.te.wheelRune", 1);
            _teWheelLabel4 = McText.F("rm.mech.te.wheelRune", 4);
        }
        return rune == 1 ? _teWheelLabel1 : rune == 4 ? _teWheelLabel4 : _teWheelLabel0;
    }

    private long _teWheelSig = long.MinValue;
    private string _teWheelDetail = "";
    private string? _teWheelDetailLang;
    private readonly StringBuilder _teWheelSb = new(96);

    private string WheelDetail()
    {
        var w = Wheel;
        if (w.Rune == 0) return "";
        bool aligned = w.Done || w.Aligned;
        int em = (int)MathF.Round(w.Err[1]), eo = (int)MathF.Round(w.Err[2]);
        long sig = aligned ? -w.Rune : ((long)w.Rune * 1000 + em + 500) * 1000 + eo + 500;
        if (sig == _teWheelSig && McText.Loc?.Language == _teWheelDetailLang) return _teWheelDetail;
        _teWheelSig = sig; _teWheelDetailLang = McText.Loc?.Language;
        var sb = _teWheelSb.Clear().Append(McText.F("rm.mech.te.targetRune", w.Rune));
        if (aligned) sb.Append(" · <b><color=#5FD38D>").Append(McText.L("rm.mech.te.aligned")).Append("</color></b>");
        else
            for (int r = 1; r < 3; r++)
            {
                if (!w.HasYaw[r] || MathF.Abs(w.Err[r]) <= TeAlignTolDeg) continue;
                int e = r == 1 ? em : eo;
                sb.Append(" · ").Append(McText.L(r == 1 ? "rm.mech.ring.middle" : "rm.mech.ring.outer")).Append(' ')
                  .Append(e > 0 ? "+" : "").Append(e).Append('°');
            }
        return _teWheelDetail = sb.ToString();
    }
}
