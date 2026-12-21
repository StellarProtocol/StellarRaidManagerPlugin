using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Illusory Moonveil Wilds — "Hidden Bomb" mobbing minigame (Nappo dungeon, outside the boss room, Master and up).
// Recording mechrec_1723_20261221_172120 (scene 1723, a FAILED run) + tables:
//   • start = tip 2003313 "Locate the footprints…" (also 2003312). Same instant: monster 1960 "Nappo's Bomb" spawns
//     hidden at its final, static spot (buffs 702117, 833018 / 833019 dur −1, 960303, 620701 1 s); 10 scene objects
//     5040 "Invisible Footprints" (type 3, buff 833009 dur −1, fire = itself) lie as a ~30 m curved trail ending ~4 m
//     from the bomb; every player gets 833017 (dur 0, server create = the event start).
//   • players use the given skill 300487 "Revelation Potion" (~3 s cadence) near a footprint → it "opens". Any order;
//     SHARED by the party. All open → the bomb appears → players break it (tip 2003314 "Bomb located!" likely then).
//   • fail = tip 2003311 ~60 s after start; the bomb loses 833019 at +58.6 s, 833018 + despawns at +59.1 s; the
//     footprints lose 833009 / despawn ~1 s later.
// In-game success run 12-21 (Mechanic-Callouts.md "In-game success run"): a footprint is opened ONLY when the footprint
// object gains 833020 and / or loses 833009 (0.7–1 s after the potion); the potion reveals within ≈ 2.3 m (opened at
// ≤ 2.2 m, nothing at 2.5–2.9 m) and opens one footprint per cast at most. So (v1 guessed from casts within 3 m, which
// turned footprints green that the game had not opened — sometimes two at once):
//   cast   — any party member's 300487 edge: LOG ONLY (distance to the nearest footprint; the player's ZStateSkillComp
//            current-skill edge, ReadCurrentSkill — exactly what the recorder writes as `pcast`);
//   buff   — the footprint gains 833020 or loses 833009 → opened (every other buff change: log only) — .HiddenBomb.Probe.cs;
//   gone   — the footprint despawns while the bomb lives;
//   out    — tip 2003314, the bomb losing 833018 / 833019, a new buff on the bomb, or every footprint open → all open.
// Footprint / bomb-buff signals only count while the bomb lives and before MvbOutGuardSec (the fail teardown above
// would otherwise read as a reveal). Event = a NEW bomb / footprint uuid (never presence — Mechanic-Callouts.md
// "presence-based triggers stick"); joining mid-event works (timing from the bomb's 833018 server create).
// Row "Hidden Bomb · n/N" + 60 s countdown + a distance / hint line; minimap event view = Minimap.Moonveil.Bomb.cs.
internal sealed partial class MechanicCalloutTracker
{
    internal const float MvFootRevealR = 2.3f;     // reveal radius — measured 12-21 (opened ≤ 2.2 m, nothing at 2.5–2.9 m)
    private const float MvbEventSec = 60f;         // tip 2003313 → fail tip 2003311 (bomb despawn at +59 s)
    private const float MvbOutGuardSec = 57f;      // bomb / footprint buff loss after this = the fail teardown, not a reveal
    private const float MvbBuffAddGraceSec = 3f;   // spawn-time buff churn on the bomb (620701 1 s) is not "out"
    private const long  MvbGoneMs = 800;           // bomb missing from the scan this long = despawned
    private const long  MvbEndGraceMs = 3000;      // hard end: start + 60 s + this (no end signal seen)
    private const long  MvbTipStartMs = 5000;      // a start tip this recent = the start time (no server create yet)
    private const int   MvbMaxFeet = 32;           // safety cap (10 seen)

    private const int MvbBomb = 1960, MvbFootBuff = 833009, MvbStartBuff = 833017, MvbBombBuffA = 833018,
                      MvbBombBuffB = 833019, MvbPotion = 300487,
                      MvbFootOpenBuff = 833020;   // gained by a footprint the game opened (12-21 success run)
    private const int MvbTipLocate = 2003313, MvbTipLocate2 = 2003312, MvbTipOut = 2003314, MvbTipFail = 2003311;
    private const string MvKeyHiddenBomb = "mv:hiddenbomb";

    private sealed class MvbFoot
    {
        public long Uuid;
        public float X, Z;
        public bool HasPos, Opened, Gone;
    }

    private readonly List<MvbFoot> _mvbFeet = new();
    private readonly HashSet<long> _mvbUsed = new();                         // uuids of this / past events (never re-trigger)
    private readonly Dictionary<long, (int Id, int Cu)> _mvbCast = new();    // player → last current-skill (edge detect)
    private bool  _mvbLive, _mvbOut, _mvbStartExact, _mvbBombPos, _mvbHadA, _mvbHadB;
    private long  _mvbBomb, _mvbStart, _mvbBombSeen, _mvbTipStart, _mvbTipOut, _mvbTipFail;
    private float _mvbBombX, _mvbBombZ;
    private int   _mvbOpened;

    private void ResetMoonveilHiddenBomb()
    {
        MvbEndEvent();
        _mvbUsed.Clear(); _mvbTipStart = _mvbTipOut = _mvbTipFail = 0;
    }

    private void MvbEndEvent()
    {
        _mvbFeet.Clear(); _mvbCast.Clear(); _mvbSig.Clear();
        _mvbLive = _mvbOut = _mvbStartExact = _mvbBombPos = _mvbHadA = _mvbHadB = false;
        _mvbBomb = _mvbStart = _mvbBombSeen = 0; _mvbOpened = 0; _mvbR = 0f; _mvbViewN = -1; _mvbProbeAt = 0;
    }

    // Production tip sink (McWarnPatch.LiveTip while in Moonveil — Rules.Mirror.Warns.cs). Game thread, cold.
    private void OnMoonveilTip(int id)
    {
        long now = Environment.TickCount64;
        switch (id)
        {
            case MvbTipLocate: case MvbTipLocate2: _mvbTipStart = now; break;
            case MvbTipOut:  _mvbTipOut = now; break;
            case MvbTipFail: _mvbTipFail = now; break;
            default: return;
        }
        if (McDiag.Logs) MvLog($"bomb tip {id}{(_mvbLive ? $" +{MvbElapsedMs(now)}ms" : " (no event)")}");
    }

    private long MvbElapsedMs(long now) => _mvbStart > 0 ? now - _mvbStart : 0;
    private bool MvbBombAlive(long now) => _mvbBomb == 0 || now - _mvbBombSeen <= MvbGoneMs;
    // Footprint / bomb-buff signals count: the bomb lives, it is not out yet, and the fail teardown has not begun.
    private bool MvbSignalsCount(long now) =>
        _mvbLive && !_mvbOut && MvbBombAlive(now) && MvbElapsedMs(now) < (long)(MvbOutGuardSec * 1000f);

    private void MoonveilHiddenBombRows(long now)
    {
        McEnt? bomb = null;
        foreach (var e in _ents.Values) if (e.MonsterId == MvbBomb) { bomb = e; break; }
        bool started = false;
        if (!_mvbLive && !(started = MvbTryStart(bomb, now))) return;

        if (bomb != null && (_mvbBomb == 0 || bomb.Uuid == _mvbBomb)) MvbTrackBomb(bomb, now);
        MvbCollectFeet(now);
        if (!_mvbStartExact) MvbRefineStart(now);
        if (started && McDiag.Logs)
            MvLog($"bomb event start ({(bomb != null ? $"bomb {bomb.Uuid}" : "footprints first")}) " +
                  $"timing={(_mvbStartExact ? "server create" : _mvbStart != now ? "tip" : "first seen")} age={now - _mvbStart}ms");
        MvbProbe(now);                                     // full buff sets of the bomb + footprints (.Probe.cs)
        MvbCasts(now);
        if (!_mvbOut && _mvbTipOut > 0 && _mvbTipOut >= _mvbStart) MvbSetOut("tip 2003314", now);
        if (!_mvbOut && _mvbFeet.Count > 0 && _mvbOpened >= _mvbFeet.Count) MvbSetOut("every footprint open", now);
        if (MvbCheckEnd(now)) return;
        MvbUpdateView();                                   // minimap centre / radius / trail order (Minimap.Moonveil.Bomb.cs)
        MvbRow(now);
    }

    // A NEW bomb uuid, or a NEW footprint (833009 carrier) uuid → an event starts (mid-event joins included).
    private bool MvbTryStart(McEnt? bomb, long now)
    {
        bool fresh = bomb != null && !_mvbUsed.Contains(bomb.Uuid);
        if (!fresh)
            foreach (var b in _buffs)
                if (b.BaseId == MvbFootBuff && !_mvbUsed.Contains(b.Target)) { fresh = true; break; }
        if (!fresh) return false;
        MvbEndEvent();
        _mvbLive = true;
        _mvbStart = now;
        return true;
    }

    // Start time: the bomb's 833018 server create, else the local player's 833017 (dur 0 — only one created within the
    // last event length counts, a stale one from an earlier event never), else a recent start tip, else first seen
    // (retried every scan until a server time is found — the bomb / buffs can arrive a scan later).
    private void MvbRefineStart(long now)
    {
        long local = 0, maxAge = (long)(MvbEventSec * 1000f) + MvbEndGraceMs;
        foreach (var b in _buffs)
        {
            bool bombBuff = b.BaseId == MvbBombBuffA && _mvbBomb != 0 && b.Target == _mvbBomb;
            if (!bombBuff && !(b.BaseId == MvbStartBuff && MjIsLocal(b.Target))) continue;
            long t = MjBuffTick(b, 0);
            if (t <= 0 || t > now) continue;
            if (bombBuff) { _mvbStart = t; _mvbStartExact = true; return; }
            if (now - t <= maxAge && t > local) local = t;
        }
        if (local > 0) { _mvbStart = local; _mvbStartExact = true; return; }
        if (_mvbTipStart > 0 && now - _mvbTipStart < MvbTipStartMs && _mvbTipStart < _mvbStart) _mvbStart = _mvbTipStart;
    }

    private void MvbTrackBomb(McEnt bomb, long now)
    {
        if (_mvbBomb == 0)
        {
            _mvbBomb = bomb.Uuid; _mvbUsed.Add(bomb.Uuid);
            if (McDiag.Logs) MvLog($"bomb 1960 uuid={bomb.Uuid} at ({(bomb.HasPos ? $"{MjF1(bomb.Pos.x)},{MjF1(bomb.Pos.y)},{MjF1(bomb.Pos.z)}" : "?")})");
        }
        _mvbBombSeen = now;
        if (bomb.HasPos) { _mvbBombX = bomb.Pos.x; _mvbBombZ = bomb.Pos.z; _mvbBombPos = true; }
        // The bomb's own reveal buffs from the 5 Hz scan (the probe logs the full set): losing one = OUT.
        bool a = HasBuff(bomb.Uuid, MvbBombBuffA), b = HasBuff(bomb.Uuid, MvbBombBuffB);
        if (!_mvbOut && MvbSignalsCount(now) && ((_mvbHadA && !a) || (_mvbHadB && !b)))
            MvbSetOut(_mvbHadB && !b ? "bomb lost 833019" : "bomb lost 833018", now);
        _mvbHadA = a; _mvbHadB = b;
    }

    // Footprints = 833009 carriers from the wide scan (≤ 1 s old); static → position read once per uuid.
    private void MvbCollectFeet(long now)
    {
        foreach (var b in _buffs)
        {
            if (b.BaseId != MvbFootBuff || MvbFindFoot(b.Target) != null) continue;
            if (_mvbUsed.Contains(b.Target) || _mvbFeet.Count >= MvbMaxFeet) continue;   // a past event's leftovers
            _mvbUsed.Add(b.Target);
            var f = new MvbFoot { Uuid = b.Target };
            _mvbFeet.Add(f);
            var obj = GetEntity(b.Target);
            if (obj != null && TryReadPos(obj, out var v, out _) && !(v.x == 0f && v.z == 0f)) { f.X = v.x; f.Z = v.z; f.HasPos = true; }
            if (McDiag.Logs)
                MvLog($"bomb footprint #{_mvbFeet.Count} uuid={f.Uuid} at {(f.HasPos ? $"({MjF1(f.X)},{MjF1(f.Z)})" : "?")}" +
                      (f.HasPos && _mvbBombPos ? $" d(bomb)={MjF1(MjDist(f.X, f.Z, _mvbBombX, _mvbBombZ))}" : "") + $" +{MvbElapsedMs(now)}ms");
        }
        foreach (var f in _mvbFeet)
        {
            if (f.HasPos) continue;
            var obj = GetEntity(f.Uuid);
            if (obj != null && TryReadPos(obj, out var v, out _) && !(v.x == 0f && v.z == 0f)) { f.X = v.x; f.Z = v.z; f.HasPos = true; }
        }
    }

    private MvbFoot? MvbFindFoot(long uuid)
    {
        foreach (var f in _mvbFeet) if (f.Uuid == uuid) return f;
        return null;
    }

    private void MvbOpen(MvbFoot f, string why, long now)
    {
        if (f.Opened) return;
        f.Opened = true;
        _mvbOpened++;
        if (McDiag.Logs) MvLog($"bomb footprint uuid={f.Uuid} OPENED ({why}) {_mvbOpened}/{_mvbFeet.Count} +{MvbElapsedMs(now)}ms");
    }

    private void MvbSetOut(string why, long now)
    {
        if (_mvbOut) return;
        _mvbOut = true;
        foreach (var f in _mvbFeet) if (!f.Opened) { f.Opened = true; _mvbOpened++; }
        if (McDiag.Logs) MvLog($"bomb OUT ({why}) +{MvbElapsedMs(now)}ms");
    }

    // Party Revelation Potion casts: the current-skill EDGE of each scanned party player (the recorder's `pcast` signal).
    // ≤ 5 players × one component read per 5 Hz scan, only while an event is live.
    private void MvbCasts(long now)
    {
        foreach (var e in _ents.Values)
        {
            if (!e.IsPlayer) continue;
            var obj = GetEntity(e.Uuid);
            if (obj == null) continue;
            var (id, cu) = ReadCurrentSkill(obj);
            _mvbCast.TryGetValue(e.Uuid, out var last);
            _mvbCast[e.Uuid] = (id, cu);
            if (id != MvbPotion || (id == last.Id && cu == last.Cu) || !IsTeam(e.Uuid)) continue;
            MvbPotionCast(e, now);
        }
    }

    // LOG ONLY: the footprint opens on its own buff change (.Probe.cs), never on the cast — a cast near two footprints
    // opens at most one, and one out of range opens none.
    private void MvbPotionCast(McEnt e, long now)
    {
        float d = 0f;
        int near = e.HasPos ? MvbNearest(e.Pos.x, e.Pos.z, false, out d) : -1;
        if (McDiag.Logs)
            MvLog($"bomb potion 300487 by {e.Uuid}{(MjIsLocal(e.Uuid) ? " (you)" : "")} at " +
                  (e.HasPos ? $"({MjF1(e.Pos.x)},{MjF1(e.Pos.z)})" : "?") +
                  (near >= 0 ? $" nearest footprint uuid={_mvbFeet[near].Uuid} d={MjF1(d)} opened={_mvbFeet[near].Opened}" : " no footprint") +
                  $" +{MvbElapsedMs(now)}ms");
    }

    // Index of the nearest (optionally unopened) positioned footprint, -1 = none.
    private int MvbNearest(float x, float z, bool unopenedOnly, out float dist)
    {
        int best = -1;
        float bd = float.MaxValue;
        for (int i = 0; i < _mvbFeet.Count; i++)
        {
            var f = _mvbFeet[i];
            if (!f.HasPos || (unopenedOnly && f.Opened)) continue;
            float dx = f.X - x, dz = f.Z - z, d2 = dx * dx + dz * dz;
            if (d2 < bd) { bd = d2; best = i; }
        }
        dist = best >= 0 ? MathF.Sqrt(bd) : 0f;
        return best;
    }

    // End: the bomb despawned (broken, or the fail teardown), the fail tip, every footprint gone with no bomb known,
    // or start + 60 s + grace. The event's uuids stay in _mvbUsed so leftovers never re-trigger. A still-HIDDEN bomb that
    // leaves the scan before the fail teardown while footprints remain = most likely out of the AOI (the player walked
    // away) → the event stays live (same uuid picks up again), ended by the footprints / fail tip / timeout instead.
    private bool MvbCheckEnd(long now)
    {
        string why = "";
        long el = MvbElapsedMs(now);
        bool guard = el >= (long)(MvbOutGuardSec * 1000f);
        if (_mvbTipFail > 0 && _mvbTipFail >= _mvbStart) why = "FAIL (tip 2003311)";
        else if (_mvbBomb != 0 && now - _mvbBombSeen > MvbGoneMs && (guard || _mvbOut || MvbAllFeetGone()))
            why = guard ? "FAIL (bomb despawned at the time limit)" : _mvbOut ? "bomb BROKEN (despawned)" : "bomb despawned";
        else if (_mvbFeet.Count > 0 && MvbAllFeetGone() && (_mvbBomb == 0 || now - _mvbBombSeen > MvbGoneMs))
            why = "footprints gone (bomb not in the scan)";
        else if (el > (long)(MvbEventSec * 1000f) + MvbEndGraceMs) why = "timeout";
        if (why.Length == 0) return false;
        if (McDiag.Logs) MvLog($"bomb event end: {why} opened {_mvbOpened}/{_mvbFeet.Count} +{el}ms");
        _mvbTipFail = _mvbTipOut = 0;
        MvbEndEvent();
        return true;
    }

    private bool MvbAllFeetGone()
    {
        foreach (var f in _mvbFeet) if (!f.Gone) return false;
        return true;
    }

    // ── Row ──────────────────────────────────────────────────────────────────────────────────────────────────
    private void MvbRow(long now)
    {
        int total = _mvbFeet.Count;
        string label = total > 0 ? StepLabel("Hidden Bomb", Math.Min(_mvbOpened, total), total) : McText.T("Hidden Bomb");
        var a = Upsert(MvKeyHiddenBomb, MvMobGroup, label, 0, 203, 0, (long)(MvbEventSec * 1000f), _mvbStart);
        a.Detail = MvbDetail();
    }

    // "<b><color=yellow>12 m</color></b>  Nearest footprint: …" / red distance to the bomb + "The bomb is out: hit it".
    // Rebuilt only when the whole metres / state / language change (≤ a few times per second while walking).
    private long _mvbDetailSig = -1;
    private string _mvbDetail = "";
    private string? _mvbDetailLang;

    private string MvbDetail()
    {
        int d = -1;
        if (_hasLocalPos)
        {
            if (_mvbOut) { if (_mvbBombPos) d = (int)MathF.Round(MjDist(_localPos.x, _localPos.z, _mvbBombX, _mvbBombZ)); }
            else if (MvbNearest(_localPos.x, _localPos.z, true, out float nd) >= 0) d = (int)MathF.Round(nd);
        }
        long sig = (_mvbOut ? 1L << 32 : 0L) + d + 1;
        if (sig == _mvbDetailSig && McText.Loc?.Language == _mvbDetailLang) return _mvbDetail;
        _mvbDetailSig = sig; _mvbDetailLang = McText.Loc?.Language;
        string hint = McText.L(_mvbOut ? "rm.mech.mv.bombOut" : "rm.mech.mv.footHint");
        if (d < 0) return _mvbDetail = hint;
        string tag = _mvbOut ? "#EF4444" : "#FACC15";   // palette red 3 / yellow 0
        return _mvbDetail = $"<b><color={tag}>{McText.F("rm.mech.mv.distM", d)}</color></b>  {hint}";
    }
}
