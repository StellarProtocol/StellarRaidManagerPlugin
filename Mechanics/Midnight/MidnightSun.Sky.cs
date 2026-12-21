using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 6 SKY PHASE (boss 10350011; recording t 391–447). Five Flare Orbs = dummies 10350012 (829612 while up) in a 12 m pentagon
// ~28 m up; domain 10350017 (829621). The game CALLS them one by one: 829618 lands on the orb and a strike circle dummy
// 829653 (warn 829653 Ø 6 → r 3, 7 s) spawns under it; whoever stands in it when it fires is launched toward that orb and
// must jump again in the air (829616) to take it. TAKEN = Flare Absorption 829613 on a player whose fire is the orb (nothing
// else) → grey ×, counted. FALLEN = the orb got 829614 (fall signal), or lost 829612 / despawned with no 829613 within
// OrbTakeGraceMs: NOT counted, stays drawn RED until its explosion 10350013 (spawned near it, gone again ≈ 2.9 s after the
// 829612 removal; fallback OrbFallBoomMs) and counts as "still up" for the boss card. Recording 195120: orb 4 got 829614 at
// 438.6, lost 829612 at 444.4 with no absorption, exploded at (0,12) 446.7–447.35 → the row must read 4/5, not 5/5.
//   Orb number = the order the game called it (829618 start order). An orb not called yet has no number — except the last
//   one, which can only be number 5.
//   Map: orange numbered suns from spawn until taken (grey ×) or, fallen (red), until its explosion (a call never hides one); every
//   pending strike circle yellow under them, the CURRENT one (next to fire) stronger + "STAND n".
//   Boss red circle = warn 1035001501 (Sky Awakening, Ø 120, 8.5 s): whole-map red tint + "BOSS n", orbs still up turn red;
//   a card for EVERYONE only while it runs AND an orb is still up (together they kill); with no orb left the row just counts.
internal sealed partial class MidnightSun
{
    // Taken = absorbed by a player (counted); Fallen = 829614 / lost without an absorption; GoneAt = 829612 removed or
    // despawned (0 = still up); Boom = its explosion was seen near it; Done = gone for good (taken, or fallen + exploded).
    private struct OrbSt { public long Uuid, Called, GoneAt; public float X, Z; public bool Taken, Fallen, Boom, Done; public int Num; }
    private const long OrbTakeGraceMs = 500, OrbFallBoomMs = 3500;
    private const float OrbBoomNearM = 4f;
    private readonly List<OrbSt> _orbs = new();
    private bool _skyOn;
    private long _skyLastStrike;           // orb uuid of the last strike circle that fired (JUMP AGAIN target)
    private long _skyLaunchOrb;
    private readonly List<long> _skyCalled = new();

    private static readonly string[] DirKeys =
        { "rm.mech.ms.dir.n", "rm.mech.ms.dir.ne", "rm.mech.ms.dir.e", "rm.mech.ms.dir.se",
          "rm.mech.ms.dir.s", "rm.mech.ms.dir.sw", "rm.mech.ms.dir.w", "rm.mech.ms.dir.nw" };

    private void ResetSky() { _orbs.Clear(); _skyOn = false; _skyLastStrike = 0; _skyLaunchOrb = 0; }

    private void SkyRules()
    {
        // Orbs: join while up; called (829618 start); GONE only when 829612 is removed from it (taken / fell) or it despawns
        // (left the frame). Being called never hides it (recording 195120: orbs are called 415.7…427.6, the first is taken only at
        // 423.9); the Flare Absorption 829613 below names the absorber but does not end the orb by itself.
        bool anyUp = false;
        foreach (var e in _f.Ents)
        {
            if (e.Base != Orb || !e.HasPos) continue;
            bool up = HasBuff(e.Uuid, BOrbUp);
            int k = OrbIndex(e.Uuid);
            if (k < 0) { if (!up) continue; _orbs.Add(new OrbSt { Uuid = e.Uuid, X = e.X, Z = e.Z }); k = _orbs.Count - 1; }
            if (up) anyUp = true;
            var o = _orbs[k];
            if (o.Called == 0 && BuffOn(e.Uuid, BOrbCalled, out var cb)) o.Called = StartOf(cb);
            if (!up && o.GoneAt == 0) o.GoneAt = _now;
            if (!o.Fallen && !o.Taken && HasBuff(e.Uuid, BOrbFall)) { o.Fallen = true; Log?.Invoke("orb falls (829614)"); }
            _orbs[k] = o;
        }
        for (int k = 0; k < _orbs.Count; k++)
            if (_orbs[k].GoneAt == 0 && !TryEnt(_orbs[k].Uuid, out _)) { var o = _orbs[k]; o.GoneAt = _now; _orbs[k] = o; }   // despawned
        bool dom = false;
        foreach (var e in _f.Ents) if (e.Base == SkyDomain && HasBuff(e.Uuid, BSky)) { dom = true; break; }
        long bossEnd = 0, bossStart = 0;
        if (WarnFor(WBossCircle, 0, _now - BossCircleMs, _now, out var bw)) { bossStart = bw.Tick; bossEnd = bw.Tick + BossCircleMs; }
        bool falling = false;                                    // a fallen orb that has not exploded yet keeps the phase on
        foreach (var o in _orbs) if (o.Fallen && !o.Done && !o.Taken) { falling = true; break; }
        if (!anyUp && !dom && bossEnd == 0 && !falling && !_skyOn) return;
        if (!anyUp && !dom && bossEnd == 0 && !falling)
        {
            Log?.Invoke($"sky phase end ({TakenCount()}/{OrbCount} orbs taken)");
            ResetSky();
            return;
        }
        if (!_skyOn) { _skyOn = true; Log?.Invoke($"sky phase start: {_orbs.Count} orb(s)"); }

        // Taken by a player (the absorber), and the pending raid explosions.
        Number();
        long explEnd = 0; long absorber = 0; int absorbedNum = 0;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BAbsorbed) continue;
            int k = OrbIndex(b.Fire);
            if (k >= 0 && !_orbs[k].Taken) { var o = _orbs[k]; o.Taken = true; o.Fallen = false; _orbs[k] = o; }   // the ONLY "taken"
            long ex = StartOf(b) + OrbExplodeMs;
            if (ex <= _now) continue;
            if (ex > explEnd) { explEnd = ex; absorber = b.Target; absorbedNum = k >= 0 ? NumOf(k) : 0; }
            if (IsSelf(b.Target))
                Card("ms:sky:abs", 7, L("rm.mech.ms.n.flareOrbs"), F1("rm.mech.ms.absorbed", k >= 0 ? NumOf(k) : 0),
                     L("rm.mech.ms.absLine"), COrange, false, StartOf(b), ex);
        }
        SkyFallen();

        // Strike circles: the next one to fire = current.
        int cur = -1; long curFire = long.MaxValue; float curX = 0f, curZ = 0f; long curStart = 0;
        foreach (var e in _f.Ents)
        {
            if (e.Base != Strike || !e.HasPos || !BuffOn(e.Uuid, BStrike, out var sb)) continue;
            long s = StartOf(sb);
            long fire = WarnFor(WStrike, e.Uuid, s - 2000, s + 500, out var w) ? w.Tick + StrikeMs : s + StrikeMs;
            if (fire <= _now)
            {
                int ko = NearestOrb(e.X, e.Z);
                if (fire > _skyLastStrike && ko >= 0) { _skyLastStrike = fire; _skyLaunchOrb = _orbs[ko].Uuid; }
                continue;
            }
            // EVERY pending strike circle is drawn (several are called before the first fires — 195120 has 2 at 418–421);
            // the next to fire gets the stronger fill + "STAND" below. Added BEFORE the orb suns, so they sit under them.
            Circle(Shapes, e.X, e.Z, StrikeR, CYellow, 0.15f);
            if (fire < curFire) { curFire = fire; cur = NearestOrb(e.X, e.Z); curX = e.X; curZ = e.Z; curStart = fire - StrikeMs; }
        }
        int curNum = cur >= 0 ? NumOf(cur) : 0;
        if (curFire != long.MaxValue)
        {
            Circle(Shapes, curX, curZ, StrikeR, CYellow, 0.15f);       // on top of its 0.15 above → the current reads stronger
            Text(Shapes, curX, curZ + StrikeR + 4f, MapDec("STAND", curFire), CYellow, 2.4f);
            if (_selfOk && InCircle(_sx, _sz, curX, curZ, StrikeR))
                Card("ms:sky:stand", 6, L("rm.mech.ms.n.flareOrbs"), L("rm.mech.ms.stand"), F1("rm.mech.ms.standLine", curNum),
                     CYellow, false, curStart, curFire);
        }
        if (_self != 0 && BuffOn(_self, BAir, out var air))
        {
            int k = OrbIndex(_skyLaunchOrb);
            Card("ms:sky:jump", 4, L("rm.mech.ms.n.flareOrbs"), L("rm.mech.ms.jump"), F1("rm.mech.ms.jumpLine", k >= 0 ? NumOf(k) : 0),
                 COrange, false, StartOf(air), EndOf(air));
        }

        // Orbs on the map: orange numbered suns (red while the boss circle runs), grey × once taken.
        int upCount = 0, firstUp = 0;
        for (int k = 0; k < _orbs.Count; k++)
        {
            var o = _orbs[k];
            if (o.Taken || o.Done) { Mark(MsShapeKind.Cross, o.X, o.Z, CGrey); continue; }
            upCount++;
            int n = NumOf(k);
            if (n > 0 && (firstUp == 0 || n < firstUp)) firstUp = n;
            Mark(MsShapeKind.Sun, o.X, o.Z, bossEnd > _now || o.Fallen ? CRed : COrange, n > 0 ? Digit(n) : null);
        }
        if (bossEnd > _now)
        {
            Circle(Shapes, 0f, 0f, ArenaR, CRed, 0.18f);
            Text(Shapes, 0f, ArenaR - 7f, MapSec("BOSS", bossEnd), CRed, 2.6f);
            if (upCount > 0)
                Card("ms:sky:boss", 2, L("rm.mech.ms.n.flareOrbs"),
                     upCount == 1 ? L("rm.mech.ms.orbsUp1") : F1("rm.mech.ms.orbsUpN", upCount),
                     F1("rm.mech.ms.bossOrbLine", firstUp), CRed, true, bossStart, bossEnd);
        }

        // Row: boss circle > raid explosion > the current strike circle.
        int taken = TakenCount();
        string label = F2("rm.mech.ms.orbs", taken, OrbCount);
        if (bossEnd > _now)
            Row("ms:sky", label, CRed, 440, bossStart, bossEnd, BossDetail(Secs(bossEnd), upCount > 0 ? firstUp : -1));
        else if (explEnd > _now)
            Row("ms:sky", label, COrange, 440, explEnd - OrbExplodeMs, explEnd, ExplDetail(absorbedNum, absorber, Secs(explEnd)));
        else if (curFire != long.MaxValue)
            Row("ms:sky", label, COrange, 440, curStart, curFire, OrbDetail(curNum, cur));
        else
            Row("ms:sky", label, COrange, 440);
    }

    // Not taken: lost 829612 / despawned without an absorption for OrbTakeGraceMs → fallen; a fallen orb is done once its
    // explosion 10350013 was seen within OrbBoomNearM of it and is gone again (or OrbFallBoomMs after it went, if never seen).
    private void SkyFallen()
    {
        for (int k = 0; k < _orbs.Count; k++)
        {
            var o = _orbs[k];
            if (o.Taken || o.Done) continue;
            if (!o.Fallen && o.GoneAt != 0 && _now - o.GoneAt > OrbTakeGraceMs) { o.Fallen = true; Log?.Invoke($"orb {o.Num} fell (no absorption)"); }
            if (o.Fallen)
            {
                bool near = false;
                foreach (var e in _f.Ents)
                    if (e.Base == OrbBoom && e.HasPos && InCircle(e.X, e.Z, o.X, o.Z, OrbBoomNearM)) { near = true; break; }
                if (near) o.Boom = true;
                else if (o.Boom || (o.GoneAt != 0 && _now - o.GoneAt > OrbFallBoomMs))
                { o.Done = true; Log?.Invoke($"orb {o.Num} exploded ({(o.Boom ? "10350013 seen" : "timeout")})"); }
            }
            _orbs[k] = o;
        }
    }

    private int OrbIndex(long uuid)
    {
        if (uuid == 0) return -1;
        for (int k = 0; k < _orbs.Count; k++) if (_orbs[k].Uuid == uuid) return k;
        return -1;
    }

    private int NearestOrb(float x, float z)
    {
        int best = -1; float bd = float.MaxValue;
        for (int k = 0; k < _orbs.Count; k++)
        {
            float dx = _orbs[k].X - x, dz = _orbs[k].Z - z, d = dx * dx + dz * dz;
            if (d < bd) { bd = d; best = k; }
        }
        return best;
    }

    private int TakenCount()
    {
        int n = 0;
        foreach (var o in _orbs) if (o.Taken) n++;
        return n;
    }

    private int NumOf(int k) => k >= 0 && k < _orbs.Count ? _orbs[k].Num : 0;

    // Numbers = call order (829618 start); the single uncalled orb left when the others are all called = the last number.
    private void Number()
    {
        _skyCalled.Clear();
        for (int k = 0; k < _orbs.Count; k++)
        {
            var o = _orbs[k];
            o.Num = 0; _orbs[k] = o;
            if (o.Called != 0) _skyCalled.Add(o.Called);
        }
        _skyCalled.Sort();
        int uncalled = -1, nUncalled = 0;
        for (int k = 0; k < _orbs.Count; k++)
        {
            var o = _orbs[k];
            if (o.Called == 0) { uncalled = k; nUncalled++; continue; }
            o.Num = _skyCalled.IndexOf(o.Called) + 1;
            _orbs[k] = o;
        }
        if (nUncalled == 1 && _orbs.Count == OrbCount) { var o = _orbs[uncalled]; o.Num = OrbCount; _orbs[uncalled] = o; }
    }

    // "Orb 4, north: healer/tank in yellow".
    private string OrbDetail(int num, int k)
    {
        int dir = 0;
        if (k >= 0) dir = (int)MathF.Round(((Bearing(_orbs[k].X, _orbs[k].Z) + 360f) % 360f) / 45f) % 8;
        long sig = num * 16 + dir;
        if (Cached("sky:orb", sig, out var t)) return t;
        string orb = num > 0 ? num.ToString() : "?";
        return Store("sky:orb", sig, McText.F("rm.mech.ms.orbHint", Col(HexYellow, orb), L(DirKeys[dir])));
    }

    // "Orb 4 by Cecil · boom in 3s".
    private string ExplDetail(int num, long who, int secs)
    {
        long sig = (num * 64 + secs) * 1_000_003L + who;
        if (Cached("sky:ex", sig, out var t)) return t;
        string orb = Col(HexGreen, F1("rm.mech.ms.orbN", num));
        return Store("sky:ex", sig, McText.F("rm.mech.ms.takenBy", orb, NameOf(who)) + " · " + Col(HexOrange, F1("rm.mech.ms.raidExpl", secs)));
    }

    // "Orb 4 still up: take it now" (no orb left: "Boss red circle in 6 s"). Row details stay ≤ 40 chars (one line).
    private string BossDetail(int secs, int orb)
    {
        long sig = secs * 16 + orb + 1;
        if (Cached("sky:boss", sig, out var t)) return t;
        string head = Col(HexRed, F1("rm.mech.ms.bossIn", secs));
        return Store("sky:boss", sig, orb < 0 ? head : Col(HexRed, F1("rm.mech.ms.bossOrbHint", orb)));   // ≤ 40 chars: the row timer has the seconds
    }
}
