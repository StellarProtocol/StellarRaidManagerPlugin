using System.Collections.Generic;

namespace Stellar.RaidManager;

// 1 DARK CORROSION 829721 (approved twilight-p3-stackbar.html option A = the row, twilight-p3-dark-corrosion.html = the cards)
// — black hole +4, sword +3, dark moon fan +2, Darkfall +1 per second outside a light; 10 stacks = death. The row shows only
// while the viewed player has it: 10 cells, yellow at 1–5, red + outline from 6 (or at any count while Darkfall runs and they
// stand outside every light; 829719 outlives the lights by ~2.5 s, there is nothing to get into any more then). Its second line = the first that applies: outside the light · a light moon is up (its fan
// clears the stacks) · next hit can kill · gone if you take no hits.
//   DARK ANNIHILATION 829722 (Nightmare+, twilight-p3-dark-annihilation.html; never recorded) — the holder dies after 5 s and
// spreads Corrosion: same treatment as Midnight Sun's Ultimate Sin (own card + row, red ring round every holder, STAY AWAY
// card for a viewed player inside it).
// A dead viewed player gets nothing — except that a body killed by 10 stacks still reads as alive (see CorrosionRules): new
// stacks landing on it show again. No live signal for that death's revive is known.
internal sealed partial class PolarNight
{
    private int  _corN;                                    // stacks last tick (0 = none)
    private long _corEnd;                                   // when the stacks run out (while _corN > 0)
    private long _corSeen, _corGain;                       // tick the last gain was seen · that gain's start (the 3 s card)
    private long _dfAt, _litAt;                            // Darkfall first seen (0 = not running) · last tick in a light
    private bool _outside, _corKill;                       // _corKill: NEXT HIT CAN KILL is due this tick
    private readonly HashSet<(long, long)> _anniLogged = new();

    private void ResetCorrosion()
    {
        _corN = 0; _corEnd = _corSeen = _corGain = _dfAt = _litAt = 0; _outside = false;
        _anniLogged.Clear();
    }

    private void CorrosionRules()
    {
        _corKill = false;
        if (!_selfAlive) { _corN = 0; _dfAt = _litAt = 0; _outside = false; return; }
        bool darkfall = HasBuff(_self, BDarkfall);
        if (!darkfall) { _dfAt = 0; _dkGone = false; } else if (_dfAt == 0) _dfAt = _now;
        if (HasBuff(_self, BInLight)) _litAt = _now;
        bool outside = darkfall && !_dkGone && _now - System.Math.Max(_dfAt, _litAt) > LightGraceMs;
        if (outside != _outside) { _outside = outside; Log?.Invoke(outside ? "darkfall: outside every light" : "darkfall: in a light / lights gone / over"); }

        int n = BuffOn(_self, BCorrosion, out var b) ? System.Math.Clamp(b.Layer, 0, CorMax) : 0;
        bool gain = n > _corN;
        _corN = n;
        // 10 = dead. Checked here because the game leaves such a body's HP above 0 (recording 202.3: HP 1157655 after the
        // death), so Dead stays false. Dark Annihilation still runs: it may be what 10 stacks starts on Nightmare+.
        if (n == 0 || n >= CorMax) return;
        if (gain) { _corSeen = _now; Log?.Invoke($"corrosion {n}/{CorMax}"); }
        long start = b.Start != 0 ? b.Start : _corSeen, end = start + CorMs;
        _corEnd = end;
        if (gain) _corGain = start;                         // the gain's own time: an old gain (revived, seek) shows no card
        if (end <= _now) return;                            // run out, removal not seen yet

        bool red = outside || n >= CorDanger;
        string detail = L(outside ? "rm.mech.pn.cor.outside" : HasBase(LightMoon) ? "rm.mech.pn.cor.moon"
                          : n >= CorDanger ? "rm.mech.pn.cor.kill" : "rm.mech.pn.cor.gone");
        var row = Row("pn:cor", F2("rm.mech.pn.cor.row", n, CorMax), red ? CRed : CYellow, 400, start, end, detail);
        row.Seg = n;
        if (red) row.Outline = CRed;

        // One Dark Corrosion card at a time: same headline, the light is the thing to act on first.
        if (outside && n >= CorLightCard)
            Card("pn:cor:light", PCorLight, F2("rm.mech.pn.cor.card", n, CorMax), L("rm.mech.pn.cor.lightLine"));
        else if (n >= CorDanger && _now - _corGain < CorCardMs)
            _corKill = true;
    }

    private void CorrosionKillCard()
    {
        if (_corKill && !_lightCard) Card("pn:cor:kill", PCorKill, F2("rm.mech.pn.cor.card", _corN, CorMax), L("rm.mech.pn.cor.killLine"));
    }

    private void AnnihilationRules()
    {
        if (!_selfAlive) return;
        long nearUuid = 0, nearStart = 0, nearEnd = 0;
        float nearD2 = AnniR * AnniR;
        foreach (var b in _f.Buffs)
        {
            if (b.Id != BAnnihilation || !TryEnt(b.Target, out var p) || !p.IsPlayer || p.Dead) continue;
            long start = b.Start != 0 ? b.Start : AnniSeen(b.Target), end = start + (b.Dur > 0 ? b.Dur : AnniMs);
            if (end <= _now) continue;
            if (_anniLogged.Add((b.Target, start))) Log?.Invoke($"dark annihilation on {NameOf(b.Target)}, dur {b.Dur}");
            bool me = IsSelf(b.Target);
            if (me)
            {
                Card("pn:anni", PAnni, L("rm.mech.pn.anni.card"), L("rm.mech.pn.anni.line"), start, end);
                Row("pn:anni", L("rm.mech.pn.n.anni"), CRed, 401, start, end, L("rm.mech.pn.anni.detail")).Outline = CRed;
            }
            if (!p.HasPos) continue;
            Circle(p.X, p.Z, AnniR, CRed, 0.15f);
            if (me || !_selfPos) continue;
            float dx = _sx - p.X, dz = _sz - p.Z, d2 = dx * dx + dz * dz;
            if (d2 <= nearD2) { nearD2 = d2; nearUuid = b.Target; nearStart = start; nearEnd = end; }
        }
        if (nearUuid != 0)                                  // one card: the nearest holder (Card pools by key)
            Card("pn:anni:away", PAnniAway, FS("rm.mech.ms.usinAway", NameOf(nearUuid)), L("rm.mech.pn.n.anni"), nearStart, nearEnd);
        AnniForget();
    }

    // First-seen tick of a holder whose buff has no usable start (server clock not synced yet).
    private readonly Dictionary<long, long> _anniSeen = new();
    private readonly List<long> _anniGone = new();

    private long AnniSeen(long uuid) => _anniSeen.TryGetValue(uuid, out long t) ? t : _anniSeen[uuid] = _now;

    private void AnniForget()
    {
        if (_anniSeen.Count == 0) return;
        _anniGone.Clear();
        foreach (long u in _anniSeen.Keys) if (!HasBuff(u, BAnnihilation)) _anniGone.Add(u);
        foreach (long u in _anniGone) _anniSeen.Remove(u);
    }
}
