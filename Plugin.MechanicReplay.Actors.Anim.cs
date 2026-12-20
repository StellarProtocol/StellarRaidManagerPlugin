using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay › Boss & adds: animation without an entity, the skill clip on a cast, the model scale ──────────────
//
// A GenerateModel model has no ZEntity, so the game's locomotion never runs on it. We drive the model's own animation
// state the way the monster handbook does (explore_monster_window_view.lua): ZModel.SetLuaAnimBase(AnimBaseData.Rent(
// EAnimBase.X)) (dump.cs 262515 / 176826) with X = EIdle 1 / EWalk 112 / ERun 113, picked by the players' rule
// (Loco.cs RpLocoWant — speed over a centred window, stop look-ahead, hysteresis, dwell). Sent only on a state change.
// No stride-rate control on this path (the clip plays at its authored speed).
// Skill clip on a recorded `cast` (playing forward only, a cast crossed since the last tick): ZSingleton<ZBattleDataMgr>
// .TryGetShowDataCore(effectId, EBattleDataType.ESkill = 0, out ZShowDataCore) (dump.cs 183641) → AnimList (ZList<string>
// of clip names, 184601) → the first name → SetLuaAttrModelPreloadClip(clip) + SetLuaAnimBase(AnimBaseData.Rent(clip))
// (176835). The show-data key is the SkillEffectId, NOT the recorded skill id (CONFIRMED: SkillEffectId.cs RpSkEffectId,
// 3395170 → 339517001); a skill with no show data keeps its locomotion state. Looked up once per skill id (hits and
// misses cached) and logged once. The clip owns the model for RpActClipMs of REPLAY time (no duration is recorded), then
// the locomotion state is re-sent. A seek re-indexes the casts silently (nothing fires on a jump).
// Scale (once per model, after it loaded): see Actors.cs; GetLuaAttrGoScale / SetLuaAttrGoScale (262588 / 262584).
// Reflection: delegates bound once (no per-tick Invoke / boxing); the show-data lookup is a cold Invoke per skill id.
public sealed partial class Plugin
{
    private const int RpActClipMs = 2000;                      // a skill clip holds the model this long (replay time)
    private static readonly int[] RpActAnimBase = { 1, 112, 113 };   // EAnimBase for RpAnIdle / RpAnWalk / RpAnRun

    private readonly Dictionary<int, string> _rpSkillClip = new();   // skill id → clip ("" = none)

    // ── per actor, 10 Hz (RpActorsTick, placed only) ───────────────────────────────────────────────────────────────
    private void RpActAnim(RpActor a, float x, float z, int t, long now)
    {
        if (!RpActAnimBind() || a.Model == null) return;
        if (RpActDeath(a, t)) return;                          // Deaths.cs: down until the recorded revive
        RpActCasts(a, t);
        RpActBorn(a, t);                                       // Actors.Born.cs: the spawn skill (after the cast re-index)
        if (a.CastUntil > t) return;                           // a skill clip plays
        int want = RpLocoWant(a.Lo, a.Ent, x, z, t, now);
        if (want != a.Lo.Anim)
        {
            if (McDiag.Logs) McDiag.Info($"[MechReplay] actor {a.Ent.Base}: {RpAnName(a.Lo.Anim)} → {RpAnName(want)} at {a.Lo.Speed:0.00} m/s (t {t / 1000}s)");
            a.Lo.Anim = a.Lo.PendAnim = want;
        }
        int code = RpActAnimBase[a.Lo.Anim];
        if (a.WalkClip.Length > 0 && a.Lo.Anim != RpAnIdle) code = RpActWalkClipCode;   // the born skill's walk clip
        if (code == a.AnimSent) return;
        try
        {
            if (code == RpActWalkClipCode) _rpActClip!(a.Model, a.WalkClip); else _rpActBase!(a.Model, code);
            a.AnimSent = code;
        }
        catch (Exception ex) { a.AnimSent = code; _services.Log.Warning($"[MechReplay] actor SetLuaAnimBase({code}) failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    private void RpActCasts(RpActor a, int t)
    {
        var ct = a.Ent.CastT;
        if (ct.Length == 0) return;
        if (a.CastPrevT < 0 || t < a.CastPrevT || t - a.CastPrevT > 3000)
        {
            int i = 0;                                         // first / seek: re-index, fire nothing
            while (i < ct.Length && ct[i] <= t) i++;
            a.CastIdx = i; a.CastPrevT = t;
            if (a.CastUntil > 0) { a.CastUntil = 0; a.AnimSent = -1; }
            return;
        }
        int fire = -1;
        while (a.CastIdx < ct.Length && ct[a.CastIdx] <= t) fire = a.CastIdx++;
        a.CastPrevT = t;
        if (fire < 0 || !_rpPlaying) return;
        string clip = RpSkillClip(a.Ent.CastSkill[fire], a.Ent.Base);
        if (clip.Length == 0) return;
        try
        {
            _rpActClip!(a.Model!, clip);
            a.CastUntil = ct[fire] + RpActClipMs;
            a.AnimSent = -1;                                   // locomotion re-sent when the clip is over
            RpCfxCast(a.Model, clip, ct[fire], ct[fire] + RpActClipMs, a.Last, a.Npc ? RpCfxKindNpc : RpCfxKindActor);   // SkillFx.cs
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] actor skill clip '{clip}' failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // Skill → its first show-data animation clip, "" when the game has no show data for it (cold, cached, logged once).
    private string RpSkillClip(int skill, int monster)
    {
        if (_rpSkillClip.TryGetValue(skill, out var hit)) return hit;
        string clip = "", why;
        int eff = skill;
        try
        {
            eff = RpSkEffectId(skill);                         // SkillEffectId.cs: show data is keyed by the effect id
            var mgr = _rpActBdmType != null ? StellarInterop.GetSingleton(_rpActBdmType) : null;
            if (mgr == null || _rpActTryShow == null) why = "ZBattleDataMgr unavailable";
            else
            {
                var args = new object?[] { (long)eff, _rpActESkill, null };
                if (_rpActTryShow.Invoke(mgr, args) is true && args[2] is { } core)
                {
                    var list = _rpActAnimList?.GetValue(core);
                    int n = list != null ? StellarInterop.Count(list) : 0;
                    for (int i = 0; i < n && clip.Length == 0; i++) clip = StellarInterop.Item(list!, i) as string ?? "";
                    why = $"{n} anim(s)";
                }
                else why = "no show data loaded";
            }
        }
        catch (Exception ex) { why = "error " + (ex.InnerException?.Message ?? ex.Message); }
        _rpSkillClip[skill] = clip;
        _services.Log.Info($"[MechReplay] skill {skill} (effect {eff}, monster {monster}): " +
                           (clip.Length > 0 ? $"clip '{clip}' ({why})" : $"no clip ({why}) — keeps idle / walk / run"));
        return clip;
    }

    // Once per model after it loaded: apply ModelTable.ModelScale only if neither the GoScale attr nor the GameObject
    // already shows it (no double scaling). Logged once per model id.
    private void RpActScale(RpActor a)
    {
        if (!RpActAnimBind() || a.Model == null) return;
        float attr = float.NaN, go = float.NaN;
        bool applied = false;
        try { attr = _rpActGetScale!(a.Model); } catch { }
        try { var g = RpActModelGo(a.Model); if (g != null) go = g.transform.localScale.x; } catch { }
        bool shown = MathF.Abs(attr - a.Scale) < 0.02f || MathF.Abs(go - a.Scale) < 0.02f;
        if (!shown && MathF.Abs(a.Scale - 1f) > 0.01f)
        {
            try { _rpActSetScale!(a.Model, a.Scale); applied = true; }
            catch (Exception ex) { _services.Log.Warning($"[MechReplay] actor SetLuaAttrGoScale failed: {ex.InnerException?.Message ?? ex.Message}"); }
        }
        if (_rpActScaleLogged.Add(a.ModelId))
            _services.Log.Info($"[MechReplay] actor model {a.ModelId} (monster {a.Ent.Base}{(a.Boss ? ", boss" : "")}): scale seen attr {attr:0.###} / " +
                               $"GameObject {go:0.###}, ModelTable {a.Scale:0.###} → {(applied ? "applied" : shown ? "already applied" : "left as is")}");
    }

    // ModelGoComp.UGo (the model's root GameObject), null while not built.
    private static GameObject? RpActModelGo(object model)
    {
        if (_rpActMgcType == null || _rpActUGo == null) return null;
        var comp = StellarInterop.FindPropertyUp(model.GetType(), "ModelGoComp")?.GetValue(model) as Il2CppObjectBase;
        if (comp == null) return null;
        var mgc = Activator.CreateInstance(_rpActMgcType, comp.Pointer);
        return _rpActUGo.GetValue(mgc) as GameObject;
    }

    // ── reflection, bound once ─────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpActBound, _rpActBindOk;
    private static Action<object, int>? _rpActBase;           // model.SetLuaAnimBase(AnimBaseData.Rent((EAnimBase)s, −1, 0, −1, false))
    private static Action<object, string>? _rpActClip;        // model.SetLuaAttrModelPreloadClip(c); SetLuaAnimBase(Rent(c, −1, 0, false, false))
    private static Func<object, float>? _rpActGetScale;
    private static Action<object, float>? _rpActSetScale;
    private static Type? _rpActBdmType, _rpActMgcType;
    private static MethodInfo? _rpActTryShow;
    private static PropertyInfo? _rpActAnimList, _rpActUGo;
    private static object? _rpActESkill;

    private bool RpActAnimBind()
    {
        if (_rpActBound) return _rpActBindOk;
        _rpActBound = true;
        try
        {
            var model = StellarInterop.FindType("Panda.ZGame.ZModel") ?? throw new InvalidOperationException("ZModel not found");
            var abd = StellarInterop.FindType("Panda.ZGame.AnimBaseData") ?? throw new InvalidOperationException("AnimBaseData not found");
            var eab = StellarInterop.FindType("Panda.ZAnim.EAnimBase") ?? throw new InvalidOperationException("EAnimBase not found");
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
            var setBase = model.GetMethod("SetLuaAnimBase", I, null, new[] { abd }, null) ?? throw new InvalidOperationException("SetLuaAnimBase not found");
            var preload = model.GetMethod("SetLuaAttrModelPreloadClip", I, null, new[] { typeof(string) }, null)
                          ?? throw new InvalidOperationException("SetLuaAttrModelPreloadClip not found");
            var rentState = abd.GetMethod("Rent", BindingFlags.Public | BindingFlags.Static, null,
                                new[] { eab, typeof(float), typeof(Vector2), typeof(float), typeof(bool) }, null)
                            ?? throw new InvalidOperationException("AnimBaseData.Rent(EAnimBase, …) not found");
            var rentClip = abd.GetMethod("Rent", BindingFlags.Public | BindingFlags.Static, null,
                               new[] { typeof(string), typeof(float), typeof(float), typeof(bool), typeof(bool) }, null)
                           ?? throw new InvalidOperationException("AnimBaseData.Rent(string, …) not found");
            var getScale = model.GetMethod("GetLuaAttrGoScale", I, null, Type.EmptyTypes, null) ?? throw new InvalidOperationException("GetLuaAttrGoScale not found");
            var setScale = model.GetMethod("SetLuaAttrGoScale", I, null, new[] { typeof(float) }, null) ?? throw new InvalidOperationException("SetLuaAttrGoScale not found");

            var o = Expression.Parameter(typeof(object), "o");
            var m = Expression.Convert(o, model);
            var st = Expression.Parameter(typeof(int), "s");
            _rpActBase = Expression.Lambda<Action<object, int>>(Expression.Call(m, setBase,
                Expression.Call(rentState, Expression.Convert(st, eab), Expression.Constant(-1f), Expression.Default(typeof(Vector2)),
                    Expression.Constant(-1f), Expression.Constant(false))), o, st).Compile();
            var clip = Expression.Parameter(typeof(string), "c");
            _rpActClip = Expression.Lambda<Action<object, string>>(Expression.Block(
                Expression.Call(m, preload, clip),
                Expression.Call(m, setBase, Expression.Call(rentClip, clip, Expression.Constant(-1f), Expression.Constant(0f),
                    Expression.Constant(false), Expression.Constant(false)))), o, clip).Compile();
            _rpActGetScale = Expression.Lambda<Func<object, float>>(Expression.Call(m, getScale), o).Compile();
            var f = Expression.Parameter(typeof(float), "f");
            _rpActSetScale = Expression.Lambda<Action<object, float>>(Expression.Call(m, setScale, f), o, f).Compile();

            // Optional parts: skill clips (show data) and the GameObject scale read. Missing → logged, the rest works.
            try
            {
                _rpActBdmType = StellarInterop.FindType("Panda.ZGame.ZBattleDataMgr");
                foreach (var mi in _rpActBdmType?.GetMethods(I) ?? Array.Empty<MethodInfo>())
                    if (mi.Name == "TryGetShowDataCore" && mi.GetParameters() is { Length: 3 } ps && ps[0].ParameterType == typeof(long))
                    {
                        _rpActTryShow = mi;
                        _rpActESkill = Enum.ToObject(ps[1].ParameterType, 0);   // EBattleDataType.ESkill
                        _rpActAnimList = ps[2].ParameterType.GetElementType()?.GetProperty("AnimList", I);
                        break;
                    }
            }
            catch (Exception ex) { _rpActTryShow = null; _services.Log.Warning($"[MechReplay] skill clips unavailable: {ex.Message}"); }
            if (_rpActTryShow == null || _rpActAnimList == null) _services.Log.Warning("[MechReplay] ZBattleDataMgr.TryGetShowDataCore / AnimList not found — no skill clips");
            _rpActMgcType = StellarInterop.FindType("Panda.ZGame.ModelGoComp");
            _rpActUGo = _rpActMgcType?.GetProperty("UGo", I);
            _rpActBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] boss / add animation unavailable — models stand in their default pose: {ex.Message}"); }
        return _rpActBindOk;
    }
}
