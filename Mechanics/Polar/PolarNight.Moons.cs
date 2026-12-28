using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 2 MOON FANS + RINGS 10360010 (approved twilight-p3-moons.html, spec § 2b). A light and a dark moon stand on the edge, 90°
// apart. Both fire the same 90° fan r 35 six times (every 6.5 s, each time ~86° further clockwise) and a ring every 5 s that
// hits everywhere beyond 45 m. Everything is timed from the boss's own ground warnings, per moon:
//   fan  category 0 = aiming (the moon turns, its yaw AT the warn is the previous direction) · 1 = locked, hit 2.2 s later
//   ring category 0 = ring, hit 2.0 s later · 829710 with category 1 = the collision (Moon Crash, .Crash.cs has its own clock) → ignored
// A locked fan is drawn from the moon's LIVE yaw (it still settles up to 4° after the lock), the next one from the last
// settled yaw + the step. The volleys are over when the moon leaves its spot (Orbit), after six, or when no aim follows.
//   GREEN PATCH = 36–44 m from both moons, in the arena (.Moons.Map.cs): no recorded hit ever landed there.
//   LIGHT FAN with stacks: it clears Dark Corrosion → yellow on the map; above SafeHp no FAN ON YOU for it, and from
//     CorDanger stacks a yellow LIGHT FAN card instead, which also takes the place of the red "next hit can kill" card.
//     HP unknown = treated as low.
//   TWIN SWORDS   while a sword fan in its last seconds covers the green patch, the patch is not safe: not drawn, no FAN ON YOU
//     (it sends you there), and the row says what the swords do. A player a sword aims at gets no FAN / RING ON YOU either.
internal sealed partial class PolarNight
{
    internal sealed class Moon
    {
        public long  Uuid, Seen, Aim, Lock, Ring;           // ticks of the last aim / lock / ring warning, 0 = none yet
        public long  Spawn;                                 // when it appeared, 0 = it was there at the rules' first tick
        public bool  Light, HasPos, Orbit, Present;
        public float X, Z, Yaw = float.NaN;                 // live pose
        public float SX, SZ, Rest = float.NaN;              // where it spawned · settled yaw before the running aim
        public int   Volleys;                               // locked fans so far
        public int   Dir;                                   // Orbit: 1 = clockwise from above, −1 = the other way

        /// <summary>Direction of the volley after the last locked one.</summary>
        public float NextYaw => (Aim > Lock && !float.IsNaN(Rest) ? Rest : Yaw) + FanStepDeg;
    }

    /// <summary>The moons that are here, also while they orbit (Orbit, spawn spot kept) — Moon Crash.</summary>
    internal readonly List<Moon> Moons = new();
    private readonly Dictionary<long, Moon> _lostMoons = new();
    private long _warnSeq = -1;
    private bool _moonsRan;                                 // the rules have seen the frame before: a moon that is new now has just spawned
    private bool _lightCard, _guide;                        // LIGHT FAN card is up · FAN / RING ON YOU wants the green guide (not next to SWORD FAN's own line)

    private void ResetMoons() { Moons.Clear(); _lostMoons.Clear(); _warnSeq = -1; _lightCard = _guide = _patchCut = _moonsRan = false; _patch = null; _patchA = _patchB = 0; }

    private void ReadWarns()
    {
        foreach (var w in _f.Warns)
        {
            if (w.Seq <= _warnSeq) continue;
            _warnSeq = w.Seq;
            if (w.Show == WSword) { SwordSeen(w.Host, w.Tick, false); continue; }
            bool light = w.Show is WFanLight or WRingLight;
            if (light || w.Show is WFanDark or WRingDark) MoonWarn(w, light);
        }
    }

    private void MoonWarn(in MsWarn w, bool light)
    {
        bool fan = w.Show is WFanLight or WFanDark;
        if (!fan && w.Cat != 0) return;                     // the collision
        var m = MoonOf(w.Host) ?? AddMoon(w.Host, light, w.HasPos, w.X, w.Z);
        if (!fan) m.Ring = w.Tick;
        else if (w.Cat == 0) { m.Aim = w.Tick; m.Rest = float.IsNaN(w.Yaw) ? m.Yaw : w.Yaw; }
        else
        {
            m.Lock = w.Tick; m.Volleys++;
            if (float.IsNaN(m.Yaw)) m.Yaw = w.Yaw;
            if (Log != null) Log($"{(light ? "light" : "dark")} moon fan {m.Volleys} locked, yaw {m.Yaw:0}");
        }
    }

    private Moon? MoonOf(long uuid)
    {
        for (int i = 0; i < Moons.Count; i++) if (Moons[i].Uuid == uuid) return Moons[i];
        return null;
    }

    private Moon AddMoon(long uuid, bool light, bool hasPos, float x, float z)
    {
        if (_lostMoons.Remove(uuid, out var old)) { old.Seen = _now; Moons.Add(old); return old; }   // out of the scan for a while: same start, same clock
        var m = new Moon { Uuid = uuid, Light = light, HasPos = hasPos, X = x, Z = z, SX = x, SZ = z, Seen = _now, Spawn = _moonsRan ? _now : 0, Present = true };
        Moons.Add(m);
        Log?.Invoke($"{(light ? "light" : "dark")} moon at ({x:0.0},{z:0.0})");
        return m;
    }

    private void MoonRules()
    {
        _lightCard = _guide = false;
        foreach (var e in _f.Ents)
            if (!e.IsPlayer && e.Base is LightMoon or DarkMoon && MoonOf(e.Uuid) == null) AddMoon(e.Uuid, e.Base == LightMoon, e.HasPos, e.X, e.Z);
        _moonsRan = true;
        if (Moons.Count == 0) { _crashHit = 0; _crashRed = false; return; }
        for (int i = Moons.Count - 1; i >= 0; i--)
        {
            var m = Moons[i];
            m.Present = TryEnt(m.Uuid, out var e);
            if (m.Present) m.Seen = _now;
            else if (_now - m.Seen > HoleForgetMs) { _lostMoons[m.Uuid] = m; Moons.RemoveAt(i); continue; }
            if (!m.Present || !e.HasPos) continue;
            if (!m.HasPos) { m.HasPos = true; m.SX = e.X; m.SZ = e.Z; }
            m.X = e.X; m.Z = e.Z;
            if (!float.IsNaN(e.Yaw)) m.Yaw = e.Yaw;
            if (!m.Orbit && Dist2(m.X, m.Z, m.SX, m.SZ) > MoonMovedM * MoonMovedM) { m.Orbit = true; m.Dir = Wrap(Bearing(0f, 0f, m.X, m.Z) - Bearing(0f, 0f, m.SX, m.SZ)) < 0f ? -1 : 1; Log?.Invoke($"{(m.Light ? "light" : "dark")} moon orbits, {(m.Dir > 0 ? "clockwise" : "counter-clockwise")}"); }
        }
        BuildPatch();
        _patchCut = _patch != null && SwordOver(_patch);
        CrashRules();                                       // .Crash.cs: its safe side lies under the moons
        if (!_crashRed) { MoonRow(); MoonCards(); }         // from the run stage on only the crash counts
        MoonMap();
        CrashMarks();
    }

    // ── Timing ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private bool FanLocked(Moon m) => m.Lock != 0 && !m.Orbit && _now < m.Lock + FanHoldMs;
    private bool FanAiming(Moon m) => m.Aim > m.Lock && !FansOver(m);
    private bool RingLive(Moon m) => m.Ring != 0 && !m.Orbit && _now < m.Ring + RingHoldMs;

    private bool FansOver(Moon m)
    {
        if (m.Orbit || (m.Aim == 0 && m.Lock == 0)) return true;   // no warning seen yet = nothing to time
        if (FanLocked(m)) return false;
        return m.Volleys >= FanVolleys || _now > NextHit(m) + FanHoldMs || (m.Aim <= m.Lock && _now > m.Lock + FanNoAimMs);
    }

    /// <summary>The next fan hit of a moon whose volleys are not over.</summary>
    private long NextHit(Moon m) =>
        m.Lock == 0 ? m.Aim + FanFirstMs : _now < m.Lock + FanHitMs || m.Volleys >= FanVolleys ? m.Lock + FanHitMs : m.Lock + FanHitMs + FanPeriodMs;

    // ── Row + cards ─────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The viewed player has stacks a light fan would clear.</summary>
    private bool HasStacks => _meUp && _corN > 0;
    private bool LightIsSafe => HasStacks && _f.SelfHp > SafeHp;

    private void MoonRow()
    {
        long next = long.MaxValue; bool light = false;
        foreach (var m in Moons)
        {
            if (FansOver(m)) continue;
            next = Math.Min(next, NextHit(m));
            light |= m.Light;
        }
        if (next == long.MaxValue || next <= _now) return;
        Row("pn:moon", L("rm.mech.pn.n.moons"), CRed, 405, next - FanPeriodMs, next,
            light && HasStacks ? L("rm.mech.pn.moon.clears") : _patchCut ? SwordsMiddle(Math.Max(1, _swordMiddle)) : _patch != null ? L("rm.mech.pn.moon.green") : "");
    }

    private void MoonCards()
    {
        if (!_meUp) return;
        Moon? fan = null, ring = null, near = null;
        foreach (var m in Moons)
        {
            if (!m.HasPos) continue;
            if (!_swordOnMe && !_patchCut && FanLocked(m) && !(m.Light && LightIsSafe) && InFan(_sx, _sz, m.X, m.Z, m.Yaw, FanCardR, FanHalf)) fan = m;
            if (!_swordOnMe && RingLive(m) && Dist2(_sx, _sz, m.X, m.Z) > RingIn * RingIn) ring = m;
            if (m.Light && LightIsSafe && _corN >= CorDanger && (FanLocked(m) || FanAiming(m))
                && FanDist(_sx, _sz, m.X, m.Z, FanLocked(m) ? m.Yaw : m.NextYaw, FanR, FanHalf) <= LightNearM) near = m;
        }
        if (fan != null)
            Card("pn:fan", PFan, L("rm.mech.pn.moon.fan"), L("rm.mech.pn.moon.fanLine"), fan.Lock, fan.Lock + FanHitMs, _now >= fan.Lock + FanHitMs);
        if (ring != null)
            Card("pn:ring", PRing, L("rm.mech.pn.moon.ring"), L("rm.mech.pn.moon.ringLine"), ring.Ring, ring.Ring + RingHitMs, _now >= ring.Ring + RingHitMs);
        _guide = (fan != null || ring != null) && !_swordRun && _swordTurn == null;
        if (near == null) return;
        _lightCard = true;
        long hit = NextHit(near);
        Calm(Card("pn:light", PLight, L("rm.mech.pn.moon.light"), L("rm.mech.pn.moon.lightLine"), hit - FanPeriodMs, hit), CYellow);
    }

    // ── Fan geometry (also the Twin Swords) ─────────────────────────────────────────────────────────────────────────
    private static float Wrap(float deg)
    {
        deg %= 360f;
        return deg > 180f ? deg - 360f : deg <= -180f ? deg + 360f : deg;
    }

    private static float Bearing(float fromX, float fromZ, float x, float z) => MathF.Atan2(x - fromX, z - fromZ) * 180f / MathF.PI;

    /// <summary>(x, z) lies in the fan at (ax, az): radius r, yaw ± half degrees. An unknown yaw is never inside.</summary>
    private static bool InFan(float x, float z, float ax, float az, float yaw, float r, float half)
    {
        float d2 = Dist2(x, z, ax, az);
        return d2 <= r * r && (d2 < 1e-4f || MathF.Abs(Wrap(Bearing(ax, az, x, z) - yaw)) <= half);
    }

    /// <summary>Metres from (x, z) to that fan, 0 = inside. NaN with an unknown yaw.</summary>
    private static float FanDist(float x, float z, float ax, float az, float yaw, float r, float half)
    {
        float d = MathF.Sqrt(Dist2(x, z, ax, az));
        if (d < 0.01f) return 0f;
        float off = MathF.Abs(Wrap(Bearing(ax, az, x, z) - yaw)) - half;    // degrees outside the nearer side
        if (off <= 0f) return MathF.Max(0f, d - r);
        float rad = off * MathF.PI / 180f, along = off < 90f ? MathF.Min(r, d * MathF.Cos(rad)) : 0f;
        float px = d * MathF.Cos(rad) - along, pz = d * MathF.Sin(rad);     // relative to the nearest point of that side
        return MathF.Sqrt(px * px + pz * pz);
    }
}
