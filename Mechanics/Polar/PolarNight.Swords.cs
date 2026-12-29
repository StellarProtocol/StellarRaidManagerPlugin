using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 4 TWIN SWORDS 10360005 (approved twilight-p3-swords.html, spec § 4). Two dummies at (0, ±30), each a 120° fan r 60 fired
// 10.5 s after its own cast 10360095. A sword keeps facing the middle until a player comes near (~17 m), then its yaw follows
// the nearest player and freezes at +9.8 s → someone standing BEHIND it (edge side) turns the fan off the raid.
//   AIM      always the dummy's live yaw, never computed from players (it followed a 10-stack body once).
//   TARGET   the nearest living player, and only once the sword has turned away from the middle (Tracking) and points at them
//            within AimTolDeg. A target that outruns the turning sword is kept AimKeepMs while it stays the nearest,
//            if the sword has turned with it: not a player who only walks past a sword that aims at a body (504.1).
//            Kept from the freeze on: the sword no longer follows.
//   MIDDLE   the area r CoreAreaR around the arena centre, where the raid stands, touches the fan.
// Identity: base 1000 is shared with player skill objects → a dummy that cast 10360095 or hosts the warning 1036009501 and is
// not player-owned. The warning comes ~0.1 s before the cast is seen; the cast's own time replaces it.
internal sealed partial class PolarNight
{
    internal sealed class Sword
    {
        public long  Uuid, Cast, Seen, Target;              // Target = the player it aims at, 0 = none
        public long  AimedAt;                               // last time it pointed at Target within AimTolDeg
        public bool  Sure, HasPos, Present, Tracking, Middle;   // Sure: Cast is the cast's own time
        public bool  Follows, Lags;                         // it turned since it first pointed at Target; the yaw is behind a kept Target
        public float X, Z, Yaw = float.NaN, AimYaw;         // AimYaw: when it first pointed at Target
        public long  HitAt => Cast + SwordHitMs;
        public long  FreezeAt => Cast + SwordFreezeMs;
    }

    internal readonly List<Sword> Swords = new();
    private bool  _swordOnMe;                               // a live sword aims at the viewed player: no FAN / RING ON YOU
    private bool  _swordRun;                                // SWORD FAN card is up
    private int   _swordMiddle;                             // live swords whose fan goes through the middle
    private Sword? _swordTurn;                              // TURN THE SWORD: this one
    private float _runX, _runZ;                             // where the SWORD FAN line goes
    private bool  _runOk;
    private long  _runHit;                                  // when the sword behind that card hits

    private void ResetSwords() { Swords.Clear(); _swordOnMe = _swordRun = _runOk = false; _swordTurn = null; _swordMiddle = 0; }

    private Sword? SwordOf(long uuid)
    {
        for (int i = 0; i < Swords.Count; i++) if (Swords[i].Uuid == uuid) return Swords[i];
        return null;
    }

    private void SwordSeen(long uuid, long cast, bool sure)
    {
        var s = SwordOf(uuid);
        if (s == null)
        {
            if (!TryEnt(uuid, out var e) || e.IsPlayer || OwnedByPlayer(e)) return;
            Swords.Add(s = new Sword { Uuid = uuid, Cast = cast, Seen = _now });
            Log?.Invoke($"twin sword at ({e.X:0.0},{e.Z:0.0})");
        }
        if (sure && !s.Sure) { s.Sure = true; s.Cast = cast; }
    }

    private bool SwordLive(Sword s) => s.Present && s.HasPos && _now < s.HitAt + SwordHoldMs;

    private void SwordRules()
    {
        _swordOnMe = _swordRun = false; _swordTurn = null; _swordMiddle = 0;
        foreach (var c in _f.Casts) if (c.Skill == CSword) SwordSeen(c.Caster, c.Tick, true);
        if (Swords.Count == 0) return;
        Sword? next = null, bait = null; int live = 0, middle = 0;
        for (int i = Swords.Count - 1; i >= 0; i--)
        {
            var s = Swords[i];
            s.Present = TryEnt(s.Uuid, out var e);
            if (s.Present) s.Seen = _now;
            else if (_now - s.Seen > HoleForgetMs) { Swords.RemoveAt(i); continue; }
            if (s.Present && e.HasPos) { s.HasPos = true; s.X = e.X; s.Z = e.Z; if (!float.IsNaN(e.Yaw)) s.Yaw = e.Yaw; }
            if (!SwordLive(s)) continue;
            Aim(s);
            live++; if (s.Middle) middle++;
            if (_now < s.HitAt && (next == null || s.Cast < next.Cast)) next = s;   // cast 0.3 s apart: the row runs on to the last hit
            if (!_meUp || s.Target != _self) continue;
            _swordOnMe = true;
            if (!s.Middle) bait = s; else if (_now < s.FreezeAt) _swordTurn = s;
        }
        _swordMiddle = middle;
        if (live == 0) { _runOk = false; return; }
        if (next != null)
            Row("pn:sword", L("rm.mech.pn.n.swords"), middle > 0 ? CRed : CSoak, 403, next.Cast, next.HitAt,
                middle > 0 ? SwordsMiddle(middle) : L("rm.mech.pn.sword.out"));
        SwordCards(bait);
        SwordFans();
    }

    private string SwordsMiddle(int n) => n > 1 ? F1("rm.mech.pn.sword.many", n) : L("rm.mech.pn.sword.one");

    /// <summary>A sword fan in its last seconds covers any corner of this outline (world x,z pairs).</summary>
    private bool SwordOver(float[] pts)
    {
        foreach (var s in Swords)
        {
            if (!SwordLive(s) || _now < s.HitAt - SwordSolidMs) continue;
            for (int i = 0; i + 1 < pts.Length; i += 2) if (InFan(pts[i], pts[i + 1], s.X, s.Z, s.Yaw, SwordR, SwordHalf)) return true;
        }
        return false;
    }

    private void Aim(Sword s)
    {
        float centre = Bearing(s.X, s.Z, 0f, 0f), d = MathF.Sqrt(Dist2(s.X, s.Z, 0f, 0f));
        s.Tracking |= MathF.Abs(Wrap(s.Yaw - centre)) > SwordTurnedDeg;
        float wide = d > CoreAreaR ? MathF.Asin(CoreAreaR / d) * 180f / MathF.PI : 180f;
        s.Middle = d - CoreAreaR <= SwordR && MathF.Abs(Wrap(centre - s.Yaw)) <= SwordHalf + wide;
        if (_now >= s.FreezeAt && s.Target != 0 && !s.Lags) return;
        long was = s.Target;
        s.Target = 0; s.Lags = false;
        if (!s.Tracking) return;
        float best = float.MaxValue; int ix = -1;
        for (int i = 0; i < _f.Ents.Count; i++)
        {
            var p = _f.Ents[i];
            if (!p.IsPlayer || p.Dead || !p.HasPos || _down.ContainsKey(p.Uuid)) continue;
            float d2 = Dist2(p.X, p.Z, s.X, s.Z);
            if (d2 < best) { best = d2; ix = i; }
        }
        if (ix < 0) return;
        var near = _f.Ents[ix];
        if (MathF.Abs(Wrap(Bearing(s.X, s.Z, near.X, near.Z) - s.Yaw)) > AimTolDeg)
        {
            if (was == near.Uuid && s.Follows && _now - s.AimedAt <= AimKeepMs) { s.Target = was; s.Lags = true; }
            return;
        }
        s.Target = near.Uuid; s.AimedAt = _now;
        if (was != s.Target) { s.AimYaw = s.Yaw; s.Follows = false; }
        s.Follows |= MathF.Abs(Wrap(s.Yaw - s.AimYaw)) > SwordTurnedDeg;
        if (Log != null && was != s.Target) Log($"twin sword ({s.X:0},{s.Z:0}) aims at {NameOf(near.Uuid)}, yaw {s.Yaw:0}{(s.Middle ? ", through the middle" : "")}");
    }

    private void SwordCards(Sword? bait)
    {
        if (!_meUp) return;
        if (_swordTurn is { } t)
        {
            Card("pn:sword:turn", PSword, L("rm.mech.pn.sword.turn"), L("rm.mech.pn.sword.turnLine"), t.Cast, t.HitAt);
            return;
        }
        if (bait != null)
        {
            Calm(Card("pn:sword:bait", PBait, L("rm.mech.pn.sword.bait"), L("rm.mech.pn.sword.baitLine"), bait.Cast, bait.HitAt, _now >= bait.HitAt), CBlue);
            return;
        }
        Sword? hit = null;
        foreach (var s in Swords)
            if (SwordLive(s) && _now >= s.HitAt - SwordSolidMs && InFan(_sx, _sz, s.X, s.Z, s.Yaw, SwordR, SwordHalf) && (hit == null || s.Cast < hit.Cast)) hit = s;
        if (hit == null) { _runOk = false; return; }
        _swordRun = true;
        Card("pn:sword:fan", PSword, L("rm.mech.pn.sword.fan"), L("rm.mech.pn.sword.fanLine"), hit.Cast, hit.HitAt, _now >= hit.HitAt);
        _runHit = hit.HitAt;
    }

    // ── SWORD FAN: the nearest spot outside every sword's fan ───────────────────────────────────────────────────────
    // Rings of candidates around the player, 1 m apart, so the first free one is the nearest. Best = also outside the moons'
    // locked fans and warned rings, if a runner gets there before the swords hit; otherwise the nearest spot outside the
    // swords alone (a sword kills, a moon hit does not). The last spot is kept while it is still as good and not clearly
    // farther than the new one, so the line does not flip between two equal ways out; RunSpareM / RunKeepM do the same at the
    // edge of the reach and of a fan that still turns.
    private void FindRun()
    {
        const int dirs = 36;
        float reach = RunSpeed * MathF.Max(0f, (_runHit - _now) / 1000f);
        float bx = 0f, bz = 0f; int found = 0; bool safe = false;
        for (int r = 1; r <= 2 * (int)ArenaR && !safe && (found == 0 || r <= reach - RunSpareM); r++)
            for (int k = 0; k < dirs; k++)
            {
                var (ux, uz) = RunDirs[k];
                float x = _sx + ux * r, z = _sz + uz * r;
                if (!RunFree(x, z, RunMarginM)) continue;
                safe = r <= reach - RunSpareM && MoonFree(x, z, RunMarginM);
                if (!safe && found > 0) continue;
                bx = x; bz = z; found = r;
                if (safe || r > reach - RunSpareM) break;
            }
        if (_runOk && RunFree(_runX, _runZ, RunKeepM))
        {
            float d = MathF.Sqrt(Dist2(_sx, _sz, _runX, _runZ));
            bool good = MoonFree(_runX, _runZ, RunKeepM);
            if (safe ? good && d <= found + 2f : (good && d <= reach) || found == 0 || d <= found + 2f) return;
        }
        _runOk = found > 0; _runX = bx; _runZ = bz;
    }

    /// <summary>At least margin metres outside every locked moon fan and every warned ring (what the map draws solid).</summary>
    private bool MoonFree(float x, float z, float margin)
    {
        foreach (var m in Moons)
        {
            if (!m.HasPos) continue;
            if (FanLocked(m) && FanDist(x, z, m.X, m.Z, m.Yaw, FanR, FanHalf) < margin) return false;
            if (RingLive(m) && Dist2(x, z, m.X, m.Z) > (RingIn - margin) * (RingIn - margin)) return false;
        }
        return true;
    }

    private bool RunFree(float x, float z, float margin)
    {
        if (Dist2(x, z, 0f, 0f) > (ArenaR - RunWallM) * (ArenaR - RunWallM)) return false;
        foreach (var s in Swords)
            if (SwordLive(s) && !(FanDist(x, z, s.X, s.Z, s.Yaw, SwordR, SwordHalf) >= margin)) return false;
        return true;
    }

    private static readonly (float X, float Z)[] RunDirs = MakeDirs();
    private static (float, float)[] MakeDirs()
    {
        var d = new (float, float)[36];
        for (int i = 0; i < 36; i++) d[i] = (MathF.Sin(i * MathF.PI / 18f), MathF.Cos(i * MathF.PI / 18f));
        return d;
    }

    // ── Minimap ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // Fan soft + dashed, solid in the last 4 s; the blade; a green circle on the edge behind each sword that aims at the middle,
    // until it freezes; the green line = to that circle (TURN THE SWORD) or to the way out (SWORD FAN).
    private void SwordFans()
    {
        foreach (var s in Swords)
        {
            if (!SwordLive(s)) continue;
            bool solid = _now >= s.HitAt - SwordSolidMs;
            Fan(s.X, s.Z, s.Yaw, SwordR, SwordHalf, CRed, solid ? 0.34f : 0.20f, solid ? 2f : 1.5f, !solid);
        }
    }

    private void SwordMarks()
    {
        if (_swordRun) FindRun();                           // here, not with the card: needs this tick's moons
        foreach (var s in Swords)
        {
            if (!SwordLive(s)) continue;
            Shapes.Add(new MsShape { Kind = MsShapeKind.Sword, X = s.X, Z = s.Z, Color = COrange });
            if (!s.Middle || _now >= s.FreezeAt) continue;
            float k = BaitR / MathF.Max(1f, MathF.Sqrt(Dist2(s.X, s.Z, 0f, 0f)));
            Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = s.X * k, Z = s.Z * k, R = BaitCircleR, Color = CSoak, Fill = 0.25f, W = 2.5f });
            if (s == _swordTurn) Guide(s.X * k, s.Z * k);
        }
        if (_swordRun && _runOk) Guide(_runX, _runZ);
    }
}
