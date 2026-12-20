using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Damage numbers (approved Step 2 prototype; default OFF) ─────────────────────────
//
// The game's OWN floating numbers over the replay player who was HIT (ReplayData.Dmg — only hits whose target is a player
// are even loaded, MechReplayLoader.Vitals.cs), so it shows what hurt / killed people and never floods with DPS on the boss.
// Panda.Hud.HudNumberRender (ZSingleton, dump.cs 172793).AddHudNumber(HudNumberAddParam) (172821) — a plain class with a
// public ctor (174264): HudParam = HudNumberParam{Number, Pos = WORLD point over the head (INFERRED — the game's HudComp
// passes a world hit point), Offset 0}, EffectType (EHudNumberEffectType 171521): Physical 1 / PhysCrit 2 / Magic 3 /
// MagicCrit 4 / Heal 5 / HealCrit 6 / AbsorptionPlayer 8 / PhysLuck 14 / MagicLuck 15; DamageType ECommon 0, SubCount 1
// (INFERRED defaults). Never HudComp.OnDamage / addHudNumberEntry (in-params, entity-bound).
// Numbers: amt = the recorded gross Amount (CombatEvent-API.md: ActualAmount is ~0 on the wire); a hit fully absorbed by a
// shield (abs ≥ amt) shows the absorbed value as an absorb number; magic = element ≠ General.
// ONLY during normal playback: a hit fires when playing forward crosses it in a step ≤ RpDmgMaxStepMs; a seek / scrub /
// pause re-indexes silently. Rate cap (Rule 12, manual): ≤ RpDmgPerSec numbers per real second (token bucket) and
// ≤ RpDmgPerTick per 10 Hz tick — the rest of a burst is skipped (counted in the log). One cold allocation per number
// (the param object), bounded by the cap.
public sealed partial class Plugin
{
    private const int RpDmgPerSec = 20, RpDmgPerTick = 4, RpDmgMaxStepMs = 1000;

    private bool _rpDmg;                                      // IN THE REPLAY "Damage numbers" (session only, default OFF)
    private int _rpDmgIdx;
    private double _rpDmgPrevT = -1;
    private float _rpDmgTokens = RpDmgPerSec;
    private long _rpDmgTokAt;
    private int _rpDmgShown, _rpDmgSkipped;
    private bool _rpDmgLogged;
    private readonly Dictionary<long, int> _rpPlSlot = new();   // player uuid → _rpPl index (built on load)

    private void RpDmgInit()
    {
        _rpPlSlot.Clear();
        for (int i = 0; i < _rpPl.Length; i++) _rpPlSlot[_rpPl[i].Ent.Uuid] = i;
        _rpDmgPrevT = -1; _rpDmgShown = _rpDmgSkipped = 0;
    }

    private void RpSetDmg(bool on)
    {
        _rpDmg = on;
        _rpDmgPrevT = -1;
        if (!on && _rpDmgShown + _rpDmgSkipped > 0)
            _services.Log.Info($"[MechReplay] damage numbers: {_rpDmgShown} shown, {_rpDmgSkipped} skipped by the rate cap (Damage numbers off)");
    }

    // 10 Hz (ReplayTick): the hits crossed since the last tick while playing forward.
    private void RpDmgTick()
    {
        if (_rp == null || !_rpDmg || _rp.Dmg.Length == 0 || !_rpHasAnchor || !_devMode) { _rpDmgPrevT = -1; return; }
        var dmg = _rp.Dmg;
        double t = _rpT;
        if (!_rpPlaying || _rpDmgPrevT < 0 || t < _rpDmgPrevT || t - _rpDmgPrevT > RpDmgMaxStepMs)
        {
            int lo = 0, hi = dmg.Length;                      // first hit after t: nothing fires on a jump / pause
            while (lo < hi) { int mid = (lo + hi) >> 1; if (dmg[mid].T <= t) lo = mid + 1; else hi = mid; }
            _rpDmgIdx = lo; _rpDmgPrevT = _rpPlaying ? t : -1;
            return;
        }
        long now = Environment.TickCount64;
        _rpDmgTokens = Math.Min(RpDmgPerSec, _rpDmgTokens + (now - _rpDmgTokAt) * RpDmgPerSec / 1000f);
        _rpDmgTokAt = now;
        _rpDmgPrevT = t;
        int fired = 0;
        object? mgr = null;
        while (_rpDmgIdx < dmg.Length && dmg[_rpDmgIdx].T <= t)
        {
            ref readonly var d = ref dmg[_rpDmgIdx++];
            if (!_rpPlSlot.TryGetValue(d.Target, out int slot)) continue;
            var p = _rpPl[slot];
            if (p.H == null || !p.Placed || p.H.State != SummonState.Ready) continue;
            if (fired >= RpDmgPerTick || _rpDmgTokens < 1f) { _rpDmgSkipped++; continue; }
            if (!RpDmgBind()) return;
            mgr ??= StellarInterop.GetSingleton(_rpDmgRenderT!);
            if (mgr == null) return;
            bool absorbed = d.Abs > 0 && d.Abs >= d.Amt;
            long n = absorbed ? d.Abs : d.Amt;
            if (n <= 0) continue;
            var pos = p.Last + new Vector3(0f, (p.NameH > 0f ? p.NameH : RpNamePlayerH), 0f);
            try { _rpDmgAdd!(mgr, n, pos, RpDmgEffect(d.Flags, absorbed)); }
            catch (Exception ex)
            {
                _services.Log.Warning($"[MechReplay] damage numbers: AddHudNumber failed ({ex.InnerException?.Message ?? ex.Message}) — Damage numbers off");
                _rpDmg = false;
                return;
            }
            fired++; _rpDmgTokens -= 1f; _rpDmgShown++;
            if (!_rpDmgLogged)
            {
                _rpDmgLogged = true;
                _services.Log.Info($"[MechReplay] damage numbers: first shown by the game's HudNumberRender ({n} on {p.Ent.Name}, effect {RpDmgEffect(d.Flags, absorbed)})");
            }
        }
    }

    // EHudNumberEffectType for a recorded hit.
    private static int RpDmgEffect(byte f, bool absorbed)
    {
        bool magic = (f & ReplayDmg.Magic) != 0, crit = (f & ReplayDmg.Crit) != 0;
        if ((f & ReplayDmg.Heal) != 0) return crit ? 6 : 5;
        if (absorbed) return 8;
        if ((f & ReplayDmg.Lucky) != 0) return magic ? 15 : 14;
        if (crit) return magic ? 4 : 2;
        return magic ? 3 : 1;
    }

    // ── reflection, bound once into one delegate ────────────────────────────────────────────────────────────────────
    private static bool _rpDmgBound, _rpDmgBindOk;
    private static Type? _rpDmgRenderT;
    private static Action<object, long, Vector3, int>? _rpDmgAdd;   // mgr.AddHudNumber(new HudNumberAddParam{…})

    private bool RpDmgBind()
    {
        if (_rpDmgBound) return _rpDmgBindOk;
        _rpDmgBound = true;
        try
        {
            _rpDmgRenderT = StellarInterop.FindType("Panda.Hud.HudNumberRender") ?? throw new InvalidOperationException("HudNumberRender not found");
            var paramT = StellarInterop.FindType("Panda.ZGame.HudNumberAddParam") ?? throw new InvalidOperationException("HudNumberAddParam not found");
            var add = _rpDmgRenderT.GetMethod("AddHudNumber", BindingFlags.Public | BindingFlags.Instance, null, new[] { paramT }, null)
                      ?? throw new InvalidOperationException("AddHudNumber(HudNumberAddParam) not found");
            var oMgr = Expression.Parameter(typeof(object), "mgr");
            var num = Expression.Parameter(typeof(long), "n");
            var pos = Expression.Parameter(typeof(Vector3), "pos");
            var eff = Expression.Parameter(typeof(int), "e");
            var p = Expression.Variable(paramT, "p");
            var hudParam = Expression.PropertyOrField(p, "HudParam");
            var hp = Expression.Variable(hudParam.Type, "hp");
            var effM = Expression.PropertyOrField(p, "EffectType");
            var body = Expression.Block(new[] { p, hp },
                Expression.Assign(p, Expression.New(paramT)),
                Expression.Assign(hp, Expression.New(hp.Type)),
                Expression.Assign(Expression.PropertyOrField(hp, "Number"), num),
                Expression.Assign(Expression.PropertyOrField(hp, "Pos"), pos),
                Expression.Assign(hudParam, hp),
                Expression.Assign(effM, Expression.Convert(eff, effM.Type)),
                Expression.Assign(Expression.PropertyOrField(p, "SubCount"), Expression.Constant(1)),
                Expression.Call(Expression.Convert(oMgr, _rpDmgRenderT), add, p),
                Expression.Empty());
            _rpDmgAdd = Expression.Lambda<Action<object, long, Vector3, int>>(body, oMgr, num, pos, eff).Compile();
            _rpDmgBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] damage numbers unavailable: {ex.Message}"); }
        return _rpDmgBindOk;
    }
}
