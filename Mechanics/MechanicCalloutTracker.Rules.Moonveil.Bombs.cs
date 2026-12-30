using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Nappo — player-carried mechanics (spec "Boss"):
//   B3 Nappo Bombs ×5 + Big Circle — 5 marks one after another ≈1.8 s apart: warn 881921 (r 7, 2.0 s) HOSTED ON the
//      marked player; the circle FOLLOWS that player until it lands (user-confirmed) → drawn on the target's live
//      position; hit = warn start + 2.0 s. Then warn 334011001 r 9.8 on the boss, 2.07 s. Row "Nappo Bombs · n/5" + the
//      current target (one row KEY per bomb, so each bomb is its own occurrence → its own "Bomb — YOU" card that ends at
//      that bomb), then "Big Circle". On-me: the target "Bomb — YOU" / "Drop it away from teammates" (occurrence card);
//      anyone else inside a live bomb circle or the boss circle MOVE + "Two hits can be fatal".
//   B7 Illusion Clones — three clones 33412 each lock buff 881951 (4 s, fire = the clone) on a player (one player can be
//      locked twice → "×2"). The arrow hits the FIRST player on its line; usual play = line them up through the tank.
//      Row + locked names to create + 4.0 s; on-me (locked) "Clone Arrow — YOU" / "Line it up behind the tank"; minimap
//      clone → target line GREEN when another party member stands on it (within 1.5 m EST, between the two), else RED.
//      No role detection.
//   B4 / B9 Silver / Guardian Gift — the pickup is a type-3 scene object (3405 / 3406) carrying its own buff 881961 /
//      881962 (dur −1) from its spawn until it is picked up / despawns (recordings 11-27) → found by the 1 s wide scan.
//      Untimed row "Silver / Guardian Gift dropped" + a minimap marker at the pickup while it lies there. No on-me.
internal sealed partial class MechanicCalloutTracker
{
    private readonly List<MvStep> _mvBombs = new();
    private int _mvBombSeq;
    private long _mvBigT0, _mvBigHost;
    private bool _mvBigPos;
    private float _mvBigX, _mvBigZ;
    private readonly Dictionary<long, int> _mvCloneCounts = new();
    private readonly Dictionary<long, (float X, float Z)> _mvGiftPos = new();    // pickup uuid → position (static object)
    private readonly List<(float X, float Z, bool Silver)> _mvGifts = new();     // this scan's pickups (minimap)

    private void ResetMoonveilBombs()
    {
        _mvBombs.Clear(); _mvBombSeq = 0; _mvBigT0 = 0; _mvBigHost = 0; _mvBigPos = false;
        _mvCloneCounts.Clear(); _mvGiftPos.Clear(); _mvGifts.Clear();
    }

    private long MvBombMs => (long)(MvBombSec * 1000f);
    private long MvBigMs => (long)(MvBigCircleSec * 1000f);
    private bool MvBigLive(long now) => _mvBigT0 > 0 && now < _mvBigT0 + MvBigMs;

    // ── B3 ───────────────────────────────────────────────────────────────────────────────────────────────────
    private void MoonveilBombRows(long now)
    {
        CollectSteps(_mvBombs, ref _mvBombSeq, MvWBomb, 0, 0);
        for (int i = _mvWarns.Count - 1; i >= 0; i--)
        {
            var w = _mvWarns[i];
            if (w.Show != MvWBig) continue;
            if (w.Tick != _mvBigT0) { _mvBigT0 = w.Tick; _mvBigHost = w.Host; _mvBigPos = w.HasPos; _mvBigX = w.X; _mvBigZ = w.Z; }
            break;
        }
        if (_mvBigT0 > 0 && !_mvBigPos && MvPos(_mvBigHost, out _mvBigX, out _mvBigZ)) _mvBigPos = true;

        long ms = MvBombMs;
        int next = NextStep(_mvBombs, ms, now, out _);
        if (next >= 0)
        {
            var s = _mvBombs[next];
            var a = Upsert(MvKeyBombs[Math.Min(next, MvKeyBombs.Length - 1)], MvGroup, StepLabel("Nappo Bombs", next + 1, MvBombSteps),
                           0, 212, 0, ms, s.T0);
            if (Ent(s.Host) is { IsPlayer: true }) AddTarget(a, s.Host);
        }
        else if (MvBigLive(now)) Upsert(MvKeyBig, MvGroup, "Big Circle", 3, 212, 0, MvBigMs, _mvBigT0);

        if (!MjLocalOk) return;
        long fire = long.MaxValue;
        foreach (var s in _mvBombs)
        {
            long f = s.T0 + ms;
            if (f <= now || MjIsLocal(s.Host) || !MvPos(s.Host, out float x, out float z)) continue;
            if (MjInCircle(_localPos.x, _localPos.z, x, z, MvBombR) && f < fire) fire = f;
        }
        if (MvBigLive(now) && _mvBigPos && MjInCircle(_localPos.x, _localPos.z, _mvBigX, _mvBigZ, MvBigCircleR))
            fire = Math.Min(fire, _mvBigT0 + MvBigMs);
        if (fire != long.MaxValue)
        {
            bool big = next < 0;
            MvOffer(big ? "Big Circle" : "Nappo Bombs", big ? MvKeyBig : MvKeyBombs[Math.Min(next, MvKeyBombs.Length - 1)],
                    fire, MvActMove, "rm.mech.mv.twoHits");
        }
    }

    // ── B7 ───────────────────────────────────────────────────────────────────────────────────────────────────
    private bool MvCloneLive(in McBuff b, long now) =>
        b.BaseId == MvCloneBuff && now < MjBuffTick(b, now) + (long)(MvCloneSec * 1000f);

    private void MoonveilCloneRows(long now)
    {
        _mvCloneCounts.Clear();
        RowAcc? a = null;
        bool twice = false;
        foreach (var b in _buffs)
        {
            if (!MvCloneLive(b, now) || Ent(b.Target) is not { IsPlayer: true }) continue;
            a = Upsert(MvKeyClones, MvGroup, "Illusion Clones", 2, 215, b.Create, (long)(MvCloneSec * 1000f));
            AddTarget(a, b.Target);
            int c = _mvCloneCounts.TryGetValue(b.Target, out int k) ? k + 1 : 1;
            _mvCloneCounts[b.Target] = c;
            if (c > 1) twice = true;
        }
        if (a != null && twice) a.Counts = _mvCloneCounts;   // "Name ×2" (one player locked by two clones)
        if (a == null) return;
        // Two phases (user, test 2): "Fire" to the arrow firing (create + 3.0 s), then a short "Fired" to the hit (+4.0 s).
        a.PhaseSplitSec = MvCloneSec - MvCloneFireSec;
        a.Phase1 = "rm.mech.fmt.fire"; a.Phase2 = "rm.mech.fmt.fired";
    }

    // Clone → target segment blocked by another living party member within MvCloneLineM of it (strictly between the
    // two). null = no line (clone or target position unknown).
    private bool? CloneLineBlocked(in McBuff b, out float cx, out float cz, out float tx, out float tz)
    {
        cx = cz = tx = tz = 0f;
        if (Ent(b.Fire) is not { HasPos: true } c || Ent(b.Target) is not { HasPos: true } t) return null;
        cx = c.Pos.x; cz = c.Pos.z; tx = t.Pos.x; tz = t.Pos.z;
        float dx = tx - cx, dz = tz - cz, len2 = dx * dx + dz * dz;
        if (len2 < 1e-4f) return false;
        foreach (var e in _ents.Values)
        {
            if (!e.IsPlayer || !e.HasPos || e.IsDead || e.Uuid == b.Target || !IsTeam(e.Uuid)) continue;
            float u = ((e.Pos.x - cx) * dx + (e.Pos.z - cz) * dz) / len2;
            if (u <= 0f || u >= 1f) continue;
            if (MjInCircle(e.Pos.x, e.Pos.z, cx + u * dx, cz + u * dz, MvCloneLineM)) return true;
        }
        return false;
    }

    // The local player carries a live danger mark → its "— YOU" card is up (a live bomb on them, Piercing Arrow,
    // Clone Arrow lock): the Cyclone GET IN reminder must not show next to it (Rules.Moonveil.cs MvEndMove).
    private bool MvLocalMarked() => MvLocalMarkHit() != long.MaxValue;

    // Tick at which the first live danger mark on the local player hits (long.MaxValue = no mark).
    private long MvLocalMarkHit()
    {
        long now = Environment.TickCount64, ms = MvBombMs, first = long.MaxValue;
        foreach (var s in _mvBombs) if (s.T0 + ms > now && MjIsLocal(s.Host)) first = Math.Min(first, s.T0 + ms);
        foreach (var b in _buffs)
        {
            float sec = b.BaseId == MvArrowBuff ? MvArrowSec : b.BaseId == MvCloneBuff ? MvCloneSec : 0f;
            if (sec <= 0f || !MjIsLocal(b.Target)) continue;
            long hit = MjBuffTick(b, now) + (long)(sec * 1000f);
            if (now < hit) first = Math.Min(first, hit);
        }
        return first;
    }

    // Illusion Clones running: the boss's cast (it vanishes then), a clone in the room, or a lock on somebody.
    private bool MvClonesUp(long now)
    {
        foreach (var c in _casts) if (c.SkillId == MvCloneCast && now - c.Tick <= MvCloneCastMs) return true;
        if (AnyMonster(MvClone)) return true;
        foreach (var b in _buffs) if (MvCloneLive(b, now)) return true;
        return false;
    }

    // Any Moonveil danger mechanic produced a live row this scan (first warn / mark → last hit): an Iaido series incl.
    // its predicted gap steps, a bomb step / Big Circle, a Guitar Rings series, Illusion Clones, Piercing Arrow, Archer
    // Line, Sonic Wave. Rows are upserted only while their countdown runs, so the accumulator IS the "live" set (runs
    // after every rule, before Reconcile — MvEndMove). GET IN never shows next to any of them (user, test 2).
    private bool MvAnyDangerLive()
    {
        if (_acc.ContainsKey(MvKeyIaido) || _acc.ContainsKey(MvKeyRings) || _acc.ContainsKey(MvKeyBig)
            || _acc.ContainsKey(MvKeyClones) || _acc.ContainsKey(MvKeyArrow) || _acc.ContainsKey(MvKeyArcher)
            || _acc.ContainsKey(MvKeySonic)) return true;
        foreach (var k in MvKeyBombs) if (_acc.ContainsKey(k)) return true;
        return false;
    }

    // ── B4 / B9 ──────────────────────────────────────────────────────────────────────────────────────────────
    private void MoonveilGiftRows()
    {
        _mvGifts.Clear();
        foreach (var b in _buffs)
        {
            bool silver = b.BaseId == MvSilverBuff;
            if (!silver && b.BaseId != MvGuardianBuff) continue;
            Upsert(silver ? MvKeySilver : MvKeyGuardian, MvGroup, silver ? "Silver Gift dropped" : "Guardian Gift dropped",
                   silver ? MechanicCalloutData.IceSlot : 11, silver ? 217 : 218, 0, 0);
            // The pickup never moves: one live read per uuid (it is not in the scan — a type-3 object).
            if (!_mvGiftPos.TryGetValue(b.Target, out var p))
            {
                var obj = GetEntity(b.Target);
                if (obj == null || !TryReadPos(obj, out var v, out _) || (v.x == 0f && v.z == 0f)) continue;
                _mvGiftPos[b.Target] = p = (v.x, v.z);
                if (McDiag.Logs) MvLog($"{(silver ? "Silver" : "Guardian")} Gift pickup at ({MjF1(v.x)},{MjF1(v.z)})");
            }
            _mvGifts.Add((p.X, p.Z, silver));
        }
    }
}
