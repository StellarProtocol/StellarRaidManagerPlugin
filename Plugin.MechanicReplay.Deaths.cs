using System;
using Stellar.Abstractions.Services;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Deaths (approved Step 2 prototype, rm-replay-step2-APPROVED.html) ────────────
//
// At a recorded `death` the model falls and stays down until the recorded `revive` (ReplayEnt.DownT / UpT, MechReplayLoader
// .Vitals.cs), then stands up and walks / runs again. Mech-mode files record deaths too, so this works for them.
// PLAYERS (summons = ECS models, the walk / run path of Players.Anim.cs): the base clips through Clips.cs —
//   fall  "as_f_base_dead_d"       (plays once, holds its last frame = lying) when playing forward within RpDeadFallMs
//   lying "as_f_base_deathidle03"  (loop) when the replay lands inside a death (seek / load / paused) — falls back to the fall
//   up    "as_f_base_standup_u"    on a revive crossed while playing, owns the body RpStandMs, then walk / run again
// "as_m_…" twins for male bodies first (Clips.cs RpClipFor). While a death owns the body, Players.cs skips walk / run /
// idle (RpPlOverride) — locomotion never overrides a dead model. The name turns grey (Names.cs).
// MONSTERS (boss / adds / NPCs, GenerateModel models): ZModel.SetLuaAnimBase(AnimBaseData.Rent(EAnimBase.EDead = 5, −1,
// default, −1, stayLastFrame: true)) (dump.cs 176826), held until the revive / despawn; casts and locomotion wait.
// FALLBACK (no ECS uid, the clips never load, or the EDead call fails): the model sinks RpDeadSink and fades to RpDeadAlpha
// through ZModelHelper.SetAlpha(model, EModelRenderMask.All, a, EModelAlphaSourceType.EDisappear, true) (dump.cs ~263747);
// alpha is put back to 1 before the model is released / recycled (a pooled model must not keep our fade).
// Logged once each: the first fall / lying / stand-up clip played, the first monster EDead, the fallback.
// All timings are manual constants (Rule 12). Performance (§7): per player per tick a short scan of its death pairs; clip
// plays only on a state change; no allocation.
public sealed partial class Plugin
{
    private const int RpOvNone = 0, RpOvDead = 1, RpOvStand = 2, RpOvSkill = 3;
    private const int RpDeadFallMs = 1500, RpStandMs = 1500;    // replay ms
    private const float RpDeadSink = 0.6f, RpDeadAlpha = 0.5f, RpOvFade = 0.15f;
    private const string RpClipFall = "as_f_base_dead_d", RpClipLie = "as_f_base_deathidle03", RpClipStand = "as_f_base_standup_u";
    private const int RpEAnimDead = 5;

    private bool _rpDeaths = true;                             // IN THE REPLAY "Deaths" (session only, default ON)
    private int _rpDeathPre;                                   // bodies whose death clips were queued (bit 1 male, 2 female)
    private bool _rpDeadLogged, _rpLieLogged, _rpStandLogged, _rpDeadFbLogged, _rpActDeadLogged, _rpActDeadFbLogged;

    // ── players (Players.cs RpPlayersTick, Ready only) ─────────────────────────────────────────────────────────────
    /// <summary>True = a death / stand-up / skill clip owns the body this tick (no walk / run / idle).</summary>
    private bool RpPlOverride(RpPlayer p, int t)
    {
        if (!p.AnReady) RpAnResolve(p);                         // Players.Anim.cs: ECS uid + gender (once per Ready)
        var e = p.Ent;
        if (_rpDeaths && e.DownT.Length > 0)
        {
            RpDeathPreload(p);
            if (e.DeadAt(t, out int since)) return RpPlDown(p, t, since);
        }
        if (p.Ov == RpOvDead) RpPlGetUp(p, t);                  // revived (or the chip went off): stand up / walk again
        if (p.Ov == RpOvStand)
        {
            if (_rpPlaying && t >= p.OvFrom && t < p.OvUntil) return true;
            RpPlOvEnd(p);
        }
        return RpPskOverride(p, t);                              // PlayerSkills.cs
    }

    // Queue the death clips of this body once, so the first death of the replay has them ready.
    private void RpDeathPreload(RpPlayer p)
    {
        if (p.Uid == 0) return;
        int bit = p.Gender == 1 ? 1 : 2;
        if ((_rpDeathPre & bit) != 0) return;
        _rpDeathPre |= bit;
        RpClipFor(RpClipFall, p.Gender, out _); RpClipFor(RpClipLie, p.Gender, out _); RpClipFor(RpClipStand, p.Gender, out _);
    }

    private bool RpPlDown(RpPlayer p, int t, int since)
    {
        if (p.Ov == RpOvDead && (p.OvClip != null || p.Faded)) return true;   // already down
        if (p.Ov == RpOvSkill) RpPskStop(p);                    // PlayerSkills.cs: a cast cut by the death
        p.Ov = RpOvDead; p.OvFrom = since; p.OvShow = null;
        if (p.Uid != 0)
        {
            bool fall = _rpPlaying && t - since < RpDeadFallMs;
            object? clip = RpClipFor(fall ? RpClipFall : RpClipLie, p.Gender, out bool done);
            bool done2 = true;
            if (clip == null && !fall && done) clip = RpClipFor(RpClipFall, p.Gender, out done2);   // no lying loop: the fall
            if (clip != null)
            {
                try
                {
                    _rpAnPlay!(p.Uid, clip, RpOvFade);
                    p.OvClip = clip;
                    RpAnSetRate(p, RpSpeeds[_rpSpeedIdx]);
                    if (fall ? !_rpDeadLogged : !_rpLieLogged)
                    {
                        if (fall) _rpDeadLogged = true; else _rpLieLogged = true;
                        _services.Log.Info($"[MechReplay] deaths: {p.Ent.Name} {(fall ? "falls" : "lies down")} with the game's clip " +
                                           $"({(fall ? RpClipFall : RpClipLie)}{(p.Gender == 1 ? ", male twin first" : "")})");
                    }
                    return true;
                }
                catch (Exception ex) { _services.Log.Warning($"[MechReplay] deaths: PlayClip failed: {ex.Message}"); }
            }
            else if (!done || !done2) return true;              // still loading: hold the body, try again next tick
        }
        RpPlFade(p, true);
        if (!_rpDeadFbLogged)
        {
            _rpDeadFbLogged = true;
            _services.Log.Info($"[MechReplay] deaths: no death clip for {p.Ent.Name} ({(p.Uid == 0 ? "not an ECS model" : "clips not found")}) " +
                               $"— the model sinks {RpDeadSink} m and fades to {RpDeadAlpha * 100:0}%");
        }
        return true;
    }

    // Revived: the stand-up clip when the revive was just crossed while playing, else straight back to walk / run.
    private void RpPlGetUp(RpPlayer p, int t)
    {
        RpPlFade(p, false);
        int up = -1;
        var e = p.Ent;
        for (int i = 0; i < e.UpT.Length; i++) if (e.UpT[i] <= t) up = e.UpT[i];
        object? clip = _rpDeaths && _rpPlaying && p.Uid != 0 && up >= 0 && t - up < RpStandMs ? RpClipFor(RpClipStand, p.Gender, out _) : null;
        if (clip == null) { RpPlOvEnd(p); return; }
        try
        {
            _rpAnPlay!(p.Uid, clip, RpOvFade);
            p.Ov = RpOvStand; p.OvFrom = up; p.OvUntil = up + RpStandMs; p.OvClip = clip;
            if (!_rpStandLogged) { _rpStandLogged = true; _services.Log.Info($"[MechReplay] deaths: {e.Name} stands up with the game's clip ({RpClipStand})"); }
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] deaths: stand-up PlayClip failed: {ex.Message}"); RpPlOvEnd(p); }
    }

    /// <summary>Back to walk / run: the next tick re-plays idle (PlayIdle) or the locomotion clip from scratch.</summary>
    private void RpPlOvEnd(RpPlayer p)
    {
        RpPlFade(p, false);
        p.Ov = RpOvNone; p.OvShow = null; p.OvClip = null; p.OvAct = -1;
        p.Lo.Reset(); p.Clip = null; p.Idled = false;
        if (p.Uid != 0) RpAnSetRate(p, 1f);
    }

    /// <summary>The body went away (released / a new Ready): forget the override — no game call (the model may be gone).</summary>
    private static void RpOvForget(RpPlayer p)
    {
        p.Ov = RpOvNone; p.OvShow = null; p.OvClip = null; p.OvAct = -1; p.PskPrevT = -1;
        p.Sink = 0f; p.Faded = false;
    }

    // Fallback on / off (alpha back to 1 before a release: Players.cs RpPlRelease).
    private void RpPlFade(RpPlayer p, bool on)
    {
        if (p.Faded == on) return;
        p.Faded = on;
        p.Sink = on ? RpDeadSink : 0f;
        if (p.H?.Model is { } m) RpSetAlpha(m, on ? RpDeadAlpha : 1f);
    }

    // ── monsters (Actors.Anim.cs RpActAnim) ───────────────────────────────────────────────────────────────────────
    /// <summary>True = down: EDead holds the model (or the fallback), casts and locomotion wait.</summary>
    private bool RpActDeath(RpActor a, int t)
    {
        if (_rpDeaths && a.Ent.DownT.Length > 0 && a.Ent.DeadAt(t, out _))
        {
            if (a.Dead) return true;
            a.Dead = true; a.CastUntil = 0;
            if (RpDeathBind() && _rpActDead != null)
            {
                try
                {
                    _rpActDead(a.Model!, RpEAnimDead);
                    a.AnimSent = RpEAnimDead;
                    if (!_rpActDeadLogged) { _rpActDeadLogged = true; _services.Log.Info($"[MechReplay] deaths: monster {a.Ent.Base} plays EDead (stay on the last frame)"); }
                    return true;
                }
                catch (Exception ex) { _services.Log.Warning($"[MechReplay] deaths: EDead failed: {ex.InnerException?.Message ?? ex.Message}"); }
            }
            RpActFade(a, true);
            if (!_rpActDeadFbLogged) { _rpActDeadFbLogged = true; _services.Log.Info($"[MechReplay] deaths: monster {a.Ent.Base} — no EDead, sinks + fades"); }
            return true;
        }
        if (a.Dead) { a.Dead = false; RpActFade(a, false); a.AnimSent = -1; a.Lo.Reset(); }
        return false;
    }

    private void RpActFade(RpActor a, bool on)
    {
        if (a.Faded == on) return;
        a.Faded = on;
        a.Sink = on ? RpDeadSink : 0f;
        if (a.Model != null) RpSetAlpha(a.Model, on ? RpDeadAlpha : 1f);
    }

    /// <summary>Alpha back to 1 before the model is recycled (Actors.cs RpActRelease).</summary>
    private void RpActUnfade(RpActor a) { if (a.Faded) RpActFade(a, false); }

    /// <summary>Same for a summon before its release (Players.cs RpPlRelease).</summary>
    private void RpPlUnfade(RpPlayer p) { if (p.Faded) RpPlFade(p, false); }

    private void RpSetAlpha(object model, float alpha)
    {
        if (!RpDeathBind() || _rpAlpha == null) return;
        try { _rpAlpha(model, alpha); }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] deaths: SetAlpha failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // ── reflection, bound once ─────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpDeathBound;
    private static Action<object, int>? _rpActDead;            // model.SetLuaAnimBase(AnimBaseData.Rent((EAnimBase)s, −1, default, −1, true))
    private static Action<object, float>? _rpAlpha;            // ZModelHelper.SetAlpha(model, All, a, EDisappear, true)

    private bool RpDeathBind()
    {
        if (_rpDeathBound) return _rpActDead != null || _rpAlpha != null;
        _rpDeathBound = true;
        const BindingFlags I = BindingFlags.Public | BindingFlags.Instance, S = BindingFlags.Public | BindingFlags.Static;
        var model = StellarInterop.FindType("Panda.ZGame.ZModel");
        var o = Expression.Parameter(typeof(object), "o");
        try
        {
            var abd = StellarInterop.FindType("Panda.ZGame.AnimBaseData") ?? throw new InvalidOperationException("AnimBaseData not found");
            var eab = StellarInterop.FindType("Panda.ZAnim.EAnimBase") ?? throw new InvalidOperationException("EAnimBase not found");
            var setBase = model?.GetMethod("SetLuaAnimBase", I, null, new[] { abd }, null) ?? throw new InvalidOperationException("SetLuaAnimBase not found");
            var rent = abd.GetMethod("Rent", S, null, new[] { eab, typeof(float), typeof(Vector2), typeof(float), typeof(bool) }, null)
                       ?? throw new InvalidOperationException("AnimBaseData.Rent(EAnimBase, …) not found");
            var st = Expression.Parameter(typeof(int), "s");
            _rpActDead = Expression.Lambda<Action<object, int>>(Expression.Call(Expression.Convert(o, model), setBase,
                Expression.Call(rent, Expression.Convert(st, eab), Expression.Constant(-1f), Expression.Default(typeof(Vector2)),
                    Expression.Constant(-1f), Expression.Constant(true))), o, st).Compile();
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] deaths: monster EDead unavailable ({ex.Message}) — sink + fade"); }
        try
        {
            var helper = StellarInterop.FindType("Panda.ZGame.ZModelHelper") ?? throw new InvalidOperationException("ZModelHelper not found");
            MethodInfo? set = null;
            foreach (var mi in helper.GetMethods(S))
                if (mi.Name == "SetAlpha" && mi.GetParameters() is { Length: 5 } ps && ps[0].ParameterType == model && ps[1].ParameterType.IsEnum)
                { set = mi; break; }
            if (set == null || model == null) throw new InvalidOperationException("SetAlpha(ZModel, EModelRenderMask, …) not found");
            var ps2 = set.GetParameters();
            var a = Expression.Parameter(typeof(float), "a");
            _rpAlpha = Expression.Lambda<Action<object, float>>(Expression.Call(set, Expression.Convert(o, model),
                Expression.Constant(Enum.ToObject(ps2[1].ParameterType, 0x3FFFFFFF), ps2[1].ParameterType), a,   // EModelRenderMask.All
                Expression.Constant(Enum.ToObject(ps2[3].ParameterType, 3), ps2[3].ParameterType),               // EDisappear
                Expression.Constant(true)), o, a).Compile();
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] deaths: fade unavailable ({ex.Message}) — the fallback only sinks"); }
        return _rpActDead != null || _rpAlpha != null;
    }
}
