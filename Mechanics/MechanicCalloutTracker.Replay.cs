using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Replay (Developer Mode) — the MINIMAP SEAM. A replay builds its own MinimapView from recorded data at a given
// time, and Plugin.MechanicMinimap paints it with the SAME MechanicMinimapPainter (+ a yellow REPLAY tag) instead of the
// live view. What is shared with live, so the replay shows what the live map would draw from the same inputs:
//   • arena: MinimapArenas.Twilight.Apply (same layout key → same baked base layer, zone bands);
//   • Rune Wheel: a TeWheelView filled from the recorded ring yaws (103401-03) + target-rune buff (829506 / 829509),
//     then the live math — WheelDir / WheelSolve / WheelPills (Rules.Twilight.Wheel.cs) — and the painter's Wheel overlay;
//   • Phantom Ring: TePh entries from the recorded phantoms (33962), then the live PhantomRegions (Minimap.Twilight.cs);
//   • dots / markers: MinimapDot (local = the recording player's arrow, teammates, boss red slot 3) and S4 marker digits.
// NOT replayed through the live rules (they read the live scan + Environment.TickCount64 and keep cross-scan state):
// the callout rows, Pacman fans, Light Spear, Scissor Chop / Cleave shapes, and the wheel/ring START/END state machines —
// the replay derives wheel runs from the tips / buffs instead (MechReplayLoader.BuildWheels). Runs on the game thread at
// ≤ 10 Hz; every list here is reused (no allocation once warm).
internal sealed partial class MechanicCalloutTracker
{
    private readonly MinimapView _rpMap = new();
    private readonly TeWheelView _rpWheel = new();
    private readonly float[] _rpRate = new float[3];
    private readonly List<TePh> _rpPh = new();
    private readonly List<int> _rpPhOrder = new();
    private TePhAngleCmp? _rpPhCmp;
    private readonly bool[] _rpWaveAround = new bool[8];
    private readonly float[] _rpWaveSum = new float[8];
    private readonly int[] _rpWaveN = new int[8];
    private readonly float[] _rpMarkX = new float[10], _rpMarkZ = new float[10];
    private readonly bool[] _rpMarkOn = new bool[10];
    private const int RpRateWindowMs = 400;             // ring yaw rate = yaw change over this window (2 recorder samples)

    /// <summary>Phantom waves + kills, computed once per file on the LOADER thread (pure managed, static): waves = spawns
    /// more than TeWaveJoinMs apart (as the live first-seen rule); killed = despawned farther out than TePhantomKillR, unless
    /// TePhantomMassGone or more went in the same recorder tick (wipe / AOI loss, as live).</summary>
    internal static void PrepareReplay(ReplayData d)
    {
        var ph = new List<ReplayEnt>(d.Of(TePhantom));
        ph.Sort((a, b) => a.SpawnT.CompareTo(b.SpawnT));
        int wave = 0; int waveSeen = int.MinValue / 2;
        foreach (var e in ph)
        {
            if (e.SpawnT - waveSeen > TeWaveJoinMs) { wave++; waveSeen = e.SpawnT; }
            e.Wave = wave;
            e.Angle = e.X.Length > 0 ? MathF.Atan2(e.X[0], e.Z[0]) : 0f;
        }
        foreach (var e in ph)
        {
            if (e.DespawnT == int.MaxValue || !e.TryLast(e.DespawnT, out float x, out float z)) continue;
            int same = 0;
            foreach (var o in ph) if (o.DespawnT != int.MaxValue && Math.Abs(o.DespawnT - e.DespawnT) <= 100) same++;
            e.Killed = same < TePhantomMassGone && MathF.Sqrt(x * x + z * z) > TePhantomKillR;
        }
    }

    /// <summary>The replay's minimap at time t (ms since the recording start). Reused view — read it before the next call.</summary>
    internal MinimapView BuildReplayMap(ReplayData d, int t, bool players, long viewAs = 0)
    {
        var v = _rpMap;
        v.Clear();
        bool te = d.IsTwilight;
        if (te) MinimapArenas.Twilight.Apply(v);
        else if (d.IsCavern) CzMap(v, _rpCz);              // arena + marks (empty while the callouts are live)
        else
        {
            // Any other scene: a plain 80 m box around where the recording player mostly stood (players + markers only).
            v.HalfX = v.HalfZ = 40f; v.RotationQuarters = 3; v.OriginX = d.CenterX; v.OriginZ = d.CenterZ;
            v.LayoutKey = "replay:" + d.Scene;
        }
        long me = viewAs != 0 ? viewAs : d.Local;          // "View as" (Plugin.MechanicReplay.Callouts.cs): the white arrow
        ReplayEnt? local = d.Ent(me);
        bool hasLocal = false; float lx = 0f, lz = 0f;
        if (local != null && local.TrySample(t, out lx, out _, out lz, out _)) hasLocal = true;

        if (te)
        {
            // Rune Wheel bands / overlay only while the Phase I boss is in the recording at t (live rule, Minimap.Twilight.cs).
            bool p1 = d.FindBase(TeBoss, t) != null;
            TeWheelGate(v, p1);
            ReplayWheelAt(d, t);
            if (_rpWheel.Active && p1) v.Wheel = _rpWheel;
            ReplayPhantoms(d, t, hasLocal, lx, lz);
            if (_rpPh.Count > 0) PhantomRegions(v, _rpPh, _rpWaveAround, _rpPhOrder, _rpPhCmp ??= new TePhAngleCmp(_rpPh));
        }

        if (te) ReplayMidnightMap(v);                      // Midnight Sun marks while the replay owns the callouts
        if (te && (d.FindBase(TeBoss, t) ?? d.FindBase(MidnightSun.Boss, t) ?? d.FindBase(MidnightSun.BossB, t) ?? d.FindBase(MidnightSun.BossC, t))
                is { } boss && boss.TrySample(t, out float bx, out _, out float bz, out _))
            v.Dots.Add(new MinimapDot { X = bx, Z = bz, Slot = 3, Kind = MinimapDotKind.Monster });
        if (d.IsCavern && d.FindBase(CavernZero.Boss, t) is { } cb && cb.TrySample(t, out float cx, out _, out float cz, out _))
            v.Dots.Add(new MinimapDot { X = cx, Z = cz, Slot = 3, Kind = MinimapDotKind.Monster });
        foreach (var e in d.Players)
        {
            if (!players || t < e.SpawnT || t >= e.DespawnT || !e.TrySample(t, out float x, out _, out float z, out float yaw)) continue;
            bool isLocal = e.Uuid == me;
            var dot = new MinimapDot { X = x, Z = z, Slot = -1, Kind = isLocal ? MinimapDotKind.Local : MinimapDotKind.Teammate };
            if (isLocal && !float.IsNaN(yaw)) { dot.Facing = yaw; dot.HasFacing = true; }
            v.Dots.Add(dot);
        }
        ReplayMarkers(d, t, v);
        return v;
    }

    // Wheel state at t: the run containing t (loader), its target rune (boss buff), the ring yaws + observed rates from the
    // recorded samples, then the live math. Done = success shown ("ALIGNED"), not measured — as live.
    private void ReplayWheelAt(ReplayData d, int t)
    {
        var w = _rpWheel;
        w.Active = false;
        ReplayWheel run = default; bool found = false;
        foreach (var r in d.Wheels) if (t >= r.Start && t < r.End) { run = r; found = true; break; }
        if (!found) { w.Rune = 0; w.Done = false; w.Aligned = false; return; }
        w.Active = true;
        w.Done = run.Success > 0 && t >= run.Success;
        // Target rune: the boss buff live now, else the run's rune once it has shown (live keeps the last one seen).
        var boss = d.FindBase(TeBoss, t);
        long bu = boss?.Uuid ?? 0;
        int rune = d.HasBuff(TeRune1Buff, bu, t) ? 1 : d.HasBuff(TeRune4Buff, bu, t) ? 4 : 0;
        w.Rune = rune != 0 ? rune : run.Rune != 0 && t >= run.RuneT ? run.Rune : 0;
        if (!w.Done)
        {
            for (int r = 0; r < 3; r++)
            {
                var ring = d.FindBase(TeRingIn + r, t);
                w.HasYaw[r] = false; w.Dir[r] = 0; _rpRate[r] = 0f;
                if (ring == null || !ring.TrySample(t, out _, out _, out _, out float yaw) || float.IsNaN(yaw)) continue;
                w.HasYaw[r] = true; w.Yaw[r] = yaw;
                if (ring.TrySample(t - RpRateWindowMs, out _, out _, out _, out float y0) && !float.IsNaN(y0))
                    _rpRate[r] = DeltaDeg(yaw, y0) / (RpRateWindowMs / 1000f);
                w.Dir[r] = WheelDir(_rpRate[r]);
            }
            for (int r = 0; r < 3; r++) w.Count[r] = 0;
            foreach (var e in d.Players)
            {
                if (t < e.SpawnT || t >= e.DespawnT || !e.TrySample(t, out float x, out float y, out float z, out _)) continue;
                if (MathF.Abs(y - TeFloorY) > 8f) continue;
                float dist = MathF.Sqrt(x * x + z * z);
                for (int r = 0; r < 3; r++) if (dist >= TeZoneIn[r] && dist <= TeZoneOut[r]) { w.Count[r]++; break; }
            }
            WheelSolve(w, _rpRate);
        }
        WheelPills(w);
    }

    // Phantoms at t → TePh (alive at their sampled spot; killed ones keep their last spot for TePhantomDeadKeepMs), and
    // per wave "encloses the recording player" from the mean alive radius — the live PhantomWaveState rule.
    private void ReplayPhantoms(ReplayData d, int t, bool hasLocal, float lx, float lz)
    {
        _rpPh.Clear();
        Array.Clear(_rpWaveSum); Array.Clear(_rpWaveN);
        foreach (var e in d.Of(TePhantom))
        {
            if (t < e.SpawnT) continue;
            if (t < e.DespawnT)
            {
                if (!e.TrySample(t, out float x, out _, out float z, out _)) continue;
                _rpPh.Add(new TePh { Uuid = e.Uuid, Wave = e.Wave, Angle = e.Angle, X = x, Z = z, Alive = true });
                int wi = e.Wave % _rpWaveSum.Length;
                _rpWaveSum[wi] += MathF.Sqrt(x * x + z * z); _rpWaveN[wi]++;
            }
            else if (e.Killed && t - e.DespawnT < TePhantomDeadKeepMs && e.TryLast(e.DespawnT, out float kx, out float kz))
                _rpPh.Add(new TePh { Uuid = e.Uuid, Wave = e.Wave, Angle = e.Angle, X = kx, Z = kz, Alive = false, Dead = e.DespawnT });
        }
        float lr = hasLocal ? MathF.Sqrt(lx * lx + lz * lz) : -1f;
        for (int w = 0; w < _rpWaveAround.Length; w++)
            _rpWaveAround[w] = _rpWaveN[w] > 0 && lr >= 0f && lr < _rpWaveSum[w] / _rpWaveN[w];
    }

    /// <summary>The local player's rendered position + model yaw (0 = +Z, clockwise), one live read for the replay's world
    /// anchor ("My position") — cold, on a click / load only. Yaw falls back to AttrDir, then 0.</summary>
    internal bool TryLocalPose(out UnityEngine.Vector3 pos, out float yaw)
    {
        pos = default; yaw = 0f;
        try
        {
            if (!EnsureApi()) return false;
            ResolveFastPaths();
            long local = _services.CombatSnapshot.LocalEntityId.Value;
            var obj = local != 0 ? GetEntity(local) : null;
            if (obj == null || !TryReadPos(obj, out pos, out var go)) return false;
            if (!TryGoYaw(go, out yaw)) { yaw = ReadFacing(obj); if (float.IsNaN(yaw)) yaw = 0f; }
            return true;
        }
        catch { return false; }
    }

    // Party markers placed at t (S4 digits 0..9), replayed from the marker events up to t.
    private void ReplayMarkers(ReplayData d, int t, MinimapView v)
    {
        Array.Clear(_rpMarkOn);
        foreach (var m in d.Markers)
        {
            if (m.T > t) break;
            if ((uint)m.Digit >= 10u) continue;
            _rpMarkOn[m.Digit] = !m.Removed;
            if (!m.Removed) { _rpMarkX[m.Digit] = m.X; _rpMarkZ[m.Digit] = m.Z; }
        }
        for (int i = 0; i < 10; i++) if (_rpMarkOn[i]) v.Markers.Add((i, _rpMarkX[i], _rpMarkZ[i]));
    }
}
