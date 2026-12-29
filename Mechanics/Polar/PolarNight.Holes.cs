using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 3 BLACK HOLES 10360004 (approved twilight-p3-black-holes.html, spec § 3; user: no card that tells tanks to soak). Four
// dummies r 13, each: spawn (its own cast 10360096) → armed 3.1 s later (829713 on the dummy) → fires ONCE at the first
// player inside, hits everyone inside, +4 Dark Corrosion each → despawns 3.0 s later. Untouched = stays for 35+ s.
//   IDENTITY  base id 1000 is shared with player skill objects → a hole = a dummy that cast 10360096 or carries 829713, and
//             whose summoner is not a player (0 = not synced yet: accepted, both ids are the boss's own).
//   FIRED     three signals, all readable live: a player's 829721 whose source is that hole (certain) · a 10360096 hit on a
//             player (its source is the core → the hole nearest to the victim) · +4 stacks on a player who already had some
//             (the game keeps the FIRST source on such a buff → nearest hole again; covers a hit without a damage event).
//             "A player stands inside" alone is NOT used: bodies of 10-stack deaths read as alive, and a hole shown as spent
//             while it is not is the dangerous mistake. For the same reason a nearest-hole match is taken back when the hole
//             is still there HoleRevertMs later.
//   DEAD      never inside, no cards; a 10-stack death counts as dead until that player has moved (Downed).
internal sealed partial class PolarNight
{
    internal sealed class Hole
    {
        public long  Uuid, Spawn, Fired, Seen;              // Fired 0 = not yet
        public float X, Z;
        public bool  HasPos, Armed, HadBuff, Present, Sure, NoGuess;
        public bool  Me, TankIn;                            // this tick: the viewed player / a living tank stands inside
        public long  ArmAt => Spawn + HoleArmMs;
        public bool  Live => Present && Fired == 0;
    }

    internal readonly List<Hole> Holes = new();
    private readonly Dictionary<long, (int Layer, long At)> _lay = new();   // stacks per player, At = the tick it was read
    private readonly Dictionary<long, (float X, float Z)> _down = new();    // died at 10 stacks → where the body lies
    private long _hitSeq = -1, _lastTick = -1;

    /// <summary>A base-1000 dummy the rules already follow: the live source keeps it in the frame without asking its owner.</summary>
    internal bool IsKnownDummy(long uuid) => FindHole(uuid) != null || SwordOf(uuid) != null;

    private void ResetHoles() { Holes.Clear(); _lay.Clear(); _down.Clear(); _hitSeq = _lastTick = -1; }

    private void HoleRules()
    {
        FindHoles();
        UpdateHoles();
        StackSignals();
        HitSignals();
        _lastTick = _now;
        _meUp = _selfPos && !_down.ContainsKey(_self) && _corN < CorMax;
        if (Holes.Count == 0) return;
        WhoIsInside();
        HoleRow();
        HoleCards();
        HoleMap();
    }

    private Hole? FindHole(long uuid)
    {
        for (int i = 0; i < Holes.Count; i++) if (Holes[i].Uuid == uuid) return Holes[i];
        return null;
    }

    private void FindHoles()
    {
        foreach (var c in _f.Casts)
            if (c.Skill == CHole && FindHole(c.Caster) == null && TryEnt(c.Caster, out var e) && !OwnedByPlayer(e))
                AddHole(c.Caster, c.Tick, e.HasPos || c.HasPos, e.HasPos ? e.X : c.X, e.HasPos ? e.Z : c.Z);
        foreach (var b in _f.Buffs)                         // its cast was missed (or a replay seek): armed already
            if (b.Id == BHole && FindHole(b.Target) == null && TryEnt(b.Target, out var e) && !e.IsPlayer && !OwnedByPlayer(e))
                AddHole(b.Target, (b.Start != 0 ? b.Start : _now) - HoleArmMs, e.HasPos, e.X, e.Z);
    }

    private static bool OwnedByPlayer(in MsEnt e) => ((e.Own >> 6) & 31) == 10;   // EEntityType 10 = player

    private void AddHole(long uuid, long spawn, bool hasPos, float x, float z)
    {
        Holes.Add(new Hole { Uuid = uuid, Spawn = spawn, Seen = _now, HasPos = hasPos, X = x, Z = z });
        Log?.Invoke($"black hole at ({x:0.0},{z:0.0}), arms in {(spawn + HoleArmMs - _now) / 1000f:0.0}s");
    }

    private void UpdateHoles()
    {
        for (int i = Holes.Count - 1; i >= 0; i--)
        {
            var h = Holes[i];
            bool here = TryEnt(h.Uuid, out var e), buff = here && HasBuff(h.Uuid, BHole);
            if (here) h.Seen = _now;
            else if (_now - h.Seen > HoleForgetMs) { Holes.RemoveAt(i); continue; }   // hidden at once, forgotten later: a missed scan keeps its state
            if (!h.HasPos && here && e.HasPos) { h.HasPos = true; h.X = e.X; h.Z = e.Z; }   // they never move
            h.HadBuff |= buff;
            if (!h.Armed && here && (buff || _now >= h.ArmAt)) { h.Armed = true; Log?.Invoke($"black hole ({h.X:0.0},{h.Z:0.0}) armed"); }
            bool was = h.Present;
            h.Present = here && (buff || !h.HadBuff);       // 829713 goes when the hole does, up to 0.2 s before the dummy
            if (was && !h.Present) Log?.Invoke($"black hole ({h.X:0.0},{h.Z:0.0}) gone");
            if (h.Fired == 0 || h.Sure || !h.Present || _now - h.Fired <= HoleRevertMs) continue;
            h.Fired = 0; h.NoGuess = true;
            Log?.Invoke($"black hole ({h.X:0.0},{h.Z:0.0}) is still there: not fired after all");
        }
    }

    // ── Fired ───────────────────────────────────────────────────────────────────────────────────────────────────────
    private void FireHole(Hole h, bool sure, string why)
    {
        h.Sure |= sure;
        if (h.Fired != 0) return;
        h.Fired = _now;
        if (Log != null) Log($"black hole ({h.X:0.0},{h.Z:0.0}) fired ({why})");
    }

    private void StackSignals()
    {
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BCorrosion || !TryEnt(b.Target, out var p) || !p.IsPlayer) continue;
            int prev = _lay.TryGetValue(b.Target, out var l) && l.At == _lastTick ? l.Layer : 0;
            _lay[b.Target] = (b.Layer, _now);
            if (b.Layer >= CorMax && !p.Dead && p.HasPos) _down.TryAdd(b.Target, (p.X, p.Z));
            if (Holes.Count == 0) continue;
            if (FindHole(b.Fire) is { Sure: false } src) { FireHole(src, true, "stacks from it"); continue; }
            if (prev == 0 || !p.HasPos) continue;
            int gain = b.Layer - prev;
            bool capped = b.Layer >= CorMax && gain > 0 && gain < HoleStacks;   // 7+ → 10: the +4 is cut, stand closer to count
            if (gain != HoleStacks && !capped) continue;
            if (HoleNear(p.X, p.Z, capped ? HoleR + 1f : HoleHitR) is { Fired: 0 } h) FireHole(h, false, "+4 stacks inside");
        }
        foreach (var kv in _down)                           // up again: HP 0 seen (the normal dead flag takes over) or moved
            if (TryEnt(kv.Key, out var p) && (p.Dead || (p.HasPos && Dist2(p.X, p.Z, kv.Value.X, kv.Value.Z) > DownMoveM * DownMoveM)))
                _down.Remove(kv.Key);
    }

    private void HitSignals()
    {
        foreach (var hit in _f.Hits)
        {
            if (hit.Seq <= _hitSeq) continue;
            _hitSeq = hit.Seq;
            if (_now - hit.Tick > 1000 || !TryEnt(hit.Target, out var p) || !p.HasPos) continue;   // too old: they have moved on
            if (HoleNear(p.X, p.Z, HoleHitR) is { Fired: 0 } h) FireHole(h, false, "hit");
        }
    }

    // The hole a hit at (x, z) came from: the nearest that can fire, or has JUST fired (one shot hits everyone inside at once
    // → the second victim must not spend the neighbour hole).
    private Hole? HoleNear(float x, float z, float max)
    {
        Hole? best = null; float bd = max * max;
        foreach (var h in Holes)
        {
            if (!h.Present || !h.HasPos || h.NoGuess || _now < h.ArmAt - HoleEarlyMs) continue;
            if (h.Fired != 0 && _now - h.Fired > HoleSameHitMs) continue;
            float d = Dist2(x, z, h.X, h.Z);
            if (d <= bd) { bd = d; best = h; }
        }
        return best;
    }

    private static float Dist2(float ax, float az, float bx, float bz) => (ax - bx) * (ax - bx) + (az - bz) * (az - bz);

    // ── Who stands where ────────────────────────────────────────────────────────────────────────────────────────────
    private bool _meUp, _meTank;                            // _meUp: alive for the cards (no 10-stack body), position known

    private void WhoIsInside()
    {
        _meTank = _meUp && TryEnt(_self, out var me) && me.Tank;
        foreach (var h in Holes) { h.Me = _meUp && h.HasPos && Dist2(_sx, _sz, h.X, h.Z) <= HoleR * HoleR; h.TankIn = false; }
        foreach (var p in _f.Ents)
        {
            if (!p.IsPlayer || !p.Tank || p.Dead || !p.HasPos || _down.ContainsKey(p.Uuid)) continue;
            foreach (var h in Holes) if (h.HasPos && Dist2(p.X, p.Z, h.X, h.Z) <= HoleR * HoleR) h.TankIn = true;
        }
    }

    /// <summary>The viewed player must stay out of the holes: not a tank (or role unknown), or a tank one hole from death.</summary>
    private bool MustStayOut => !_meTank || _corN >= CorDanger;

    // ── Row + cards ─────────────────────────────────────────────────────────────────────────────────────────────────
    private void HoleRow()
    {
        int left = 0; bool armed = false; Hole? first = null;
        foreach (var h in Holes)
        {
            if (!h.Present) continue;
            armed |= h.Armed || h.Fired != 0;
            if (h.Fired != 0) continue;
            left++;
            if (first == null || h.Spawn < first.Spawn) first = h;
        }
        if (first == null) return;
        if (!armed)
        {
            Row("pn:hole", L("rm.mech.pn.n.holes"), CPurple, 410, first.Spawn, first.ArmAt, F1("rm.mech.pn.hole.soak", left));
            return;
        }
        var r = Row("pn:hole", L("rm.mech.pn.n.holes"), CPurple, 410, 0, 0, L("rm.mech.pn.hole.stays"));
        r.Bar = 1f; r.Right = F1("rm.mech.pn.hole.left", left);
    }

    private void HoleCards()
    {
        if (!_meUp) return;
        if (!_meTank)
        {
            Hole? inside = null;                            // standing in two: the one that arms first
            foreach (var h in Holes) if (h.Live && h.Me && (inside == null || h.Spawn < inside.Spawn)) inside = h;
            if (inside != null)
                Card("pn:hole:out", PHole, L("rm.mech.pn.hole.card"), L("rm.mech.pn.hole.line"), inside.Spawn, inside.ArmAt, inside.Armed);
            return;
        }
        if (_corN < CorDanger || _corEnd <= _now) return;
        const float near = HoleR + HoleNearM;
        foreach (var h in Holes)
        {
            if (!h.Live || !h.HasPos || Dist2(_sx, _sz, h.X, h.Z) > near * near) continue;
            Card("pn:hole:wait", PHoleWait, L("rm.mech.pn.hole.dontSoak"),
                 F3("rm.mech.pn.hole.waitLine", _corN, CorMax, (int)((_corEnd - _now + 999) / 1000)));
            return;
        }
    }
}
