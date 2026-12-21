using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay › skill VFX from the CLIP show data (players' `pcast` and boss / adds' `cast`) ─────────────────────
//
// A skill's own show-data core (ESkill, keyed by the SkillEffectId) holds its ACTIONS but no effects: in game 12-20 every
// skill core had 0 EEffect entries and an empty EffectList. The VFX sit on the CLIPS instead: ZShowDataSourceTotal.ClipDict
// (dump.cs 1497656) is loaded by ZBattleDataMgr into animClipShowDataDict_ (ZDictionary<Hash128, ZShowDataCore>, 183566),
// and the game plays a clip's show through ZAnimShow when the anim state starts (doPlay(core, layer, passedTime, stateSpeed,
// clipHash), 189313) → effect start times are relative to the CLIP start. Offline: the show_data blob holds
// `effect/skill/boyce/p_fx_boyce_spattack01_{charge,release,loop,laser,hit,laser_end}` right next to the
// `as_f_boyce-01_spattack01_{start,loop,end}` clip names.
// Lookup: ZSingleton<ZBattleDataMgr>.TryGetAnimShow(Hash128 clipHash, out ZShowDataCore) (183660 — Hash128 by VALUE, safe)
// with the hash of the clip name from (INFERRED, the log says which one hits):
//   A. ECSModel.FixedStringExtensions.CalculateHash128(string) (1444534 — the string overload, NOT the `in` one; it returns
//      Unity.Entities.Hash128 → converted word-for-word to the UnityEngine.Hash128 key, see RpCfxBindHashA), else
//   B. UnityEngine.Hash128.Compute(string) (1074885). Each attempt is guarded on its own (a throw tries the other one).
// The function that hits first is tried first from then on. Then the same EffectData reader as the debuffs
// (Debuffs.Show.cs RpDbEffectsOf, uuid 0 = base / non-skin data). AVOIDED (in / ref struct params): playClipShow,
// ForcePlayClipShow, OnAnimStateStartEnd, CalculateHash128(in FixedString128Bytes), tryGetEffectReplace.
// Choice (Rule 12, explicit): entries whose path contains "_hit" are skipped (hit effects belong on the TARGET — not
// drawn); de-duplicated by path + attach; ≤ RpCfxPerClip per clip. Loop entries (BaseShare.IsLoop) last until the action
// ends; the others for their BaseShare duration (RpCfxDefMs when 0, ≤ RpCfxMaxMs). Clip speed is not applied (1×).
// Times: action start (players: castT + ActionData start; boss: castT) + the entry's start, all in REPLAY ms.
// State-based like Debuffs.cs: spawned at ≤ RpCfxPerTick a tick, removed when the replay time leaves the window (seek
// back / forward), never spawned more than RpCfxLateMs late (a jump), skipped for casters > RpCfxRange m from the camera.
// Gates: "Player skills" (players), "Boss & adds" (monsters), "NPCs & pets" (NPC slots). Unload (= scene change /
// Developer Mode off) clears; Hide town keeps them drawn (Map.Town.Keep.cs → RpCfxKeepMark).
// Performance (§7): the clip lookup is cold (once per clip name, hit or miss cached for the session, reflection bound
// once); a cast = dictionary lookups + struct writes into a fixed pool (no allocation); the 10 Hz tick walks ≤ RpCfxMax.
public sealed partial class Plugin
{
    private const int RpCfxMax = 48, RpCfxPerTick = 6, RpCfxPerClip = 6;
    private const int RpCfxDefMs = 1500, RpCfxMaxMs = 8000, RpCfxMinMs = 300, RpCfxLateMs = 1000;
    private const float RpCfxRange = 60f;
    private const byte RpCfxKindPlayer = 0, RpCfxKindActor = 1, RpCfxKindNpc = 2;

    private readonly Dictionary<string, RpDbFx[]> _rpCfx = new();   // clip name → its effects (RpDbNone = none)

    private struct RpCfxLive { public long Uid; public object? Model; public double SpawnAt, EndAt; public RpDbFx Def; public string Clip; public byte Kind; }
    private readonly RpCfxLive[] _rpCfxLive = new RpCfxLive[RpCfxMax];
    private int _rpCfxLiveN;

    // Per-load summary (logged at Unload): clips looked up / with effects / without / missing, spawns, cap / range skips.
    private int _rpCfxHit, _rpCfxEmpty, _rpCfxMiss, _rpCfxSpawned, _rpCfxCapped, _rpCfxFar;
    private bool _rpCfxFirstLogged, _rpCfxFnLogged;
    private int _rpCfxFnFirst;                                   // 0 = CalculateHash128 first, 1 = Hash128.Compute first
    private readonly HashSet<string> _rpCfxFailLogged = new();

    private Vector3 _rpCfxCam;                                   // camera position, read ≤ 10 Hz (only when a cast needs it)
    private bool _rpCfxCamOk;
    private long _rpCfxCamAt;

    // ── casts ──────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>A player cast crossed while playing (PlayerSkills.cs RpPskStart): each action's clip effects.</summary>
    private void RpCfxShow(object model, RpSkShow show, int castT, Vector3 at)
    {
        for (int i = 0; i < show.Clips.Length; i++)
        {
            int start = show.StartMs[i];
            int end = i + 1 < show.Clips.Length ? show.StartMs[i + 1] : show.TotalMs;
            RpCfxCast(model, show.Clips[i], castT + start, castT + Math.Max(end, start + RpCfxMinMs), at, RpCfxKindPlayer);
        }
    }

    /// <summary>Schedules the clip's effects on a model: the clip starts at <paramref name="startT"/> and its action ends
    /// at <paramref name="endT"/> (replay ms). Playing forward only (the callers fire nothing on a seek).</summary>
    private void RpCfxCast(object? model, string clip, double startT, double endT, Vector3 at, byte kind)
    {
        if (model == null || clip.Length == 0 || !_rpPlaying) return;
        var fx = RpCfxOf(clip);
        if (fx.Length == 0) return;
        if (RpCfxFar(at)) { _rpCfxFar++; return; }
        foreach (var d in fx)
        {
            double s = startT + Math.Max(0, d.StartMs);
            if (!RpCfxAdd(model, d, s, d.Loop ? Math.Max(s + RpCfxMinMs, endT) : s + RpCfxLife(d), clip, kind)) return;
        }
    }

    // A non-loop entry's life: its own duration (RpCfxDefMs when 0), clamped.
    private static int RpCfxLife(RpDbFx d) => Math.Clamp(d.DurMs > 0 ? d.DurMs : RpCfxDefMs, RpCfxMinMs, RpCfxMaxMs);

    /// <summary>One effect into the pool, live from <paramref name="s"/> to <paramref name="e"/> (replay ms). False = pool full.</summary>
    private bool RpCfxAdd(object model, RpDbFx d, double s, double e, string clip, byte kind)
    {
        if (_rpCfxLiveN >= RpCfxMax) { _rpCfxCapped++; return false; }
        _rpCfxLive[_rpCfxLiveN++] = new RpCfxLive { Model = model, Def = d, SpawnAt = s, EndAt = e, Clip = clip, Kind = kind };
        return true;
    }

    /// <summary>Look-ahead warm-up (PlayerSkills.cs RpPskAhead): resolves a clip within the per-tick resolve budget.</summary>
    private void RpCfxWarm(string clip)
    {
        if (clip.Length == 0 || _rpCfx.ContainsKey(clip) || _rpSkResolved >= RpSkResolvePerTick) return;
        _rpSkResolved++;
        RpCfxOf(clip);
    }

    // Caster farther than RpCfxRange from the camera (free camera pose, else Camera.main). Unknown camera / caster → near.
    private bool RpCfxFar(Vector3 at)
    {
        long now = Environment.TickCount64;
        if (now - _rpCfxCamAt >= 100)
        {
            _rpCfxCamAt = now; _rpCfxCamOk = false;
            if (RpCamActive) { _rpCfxCam = _rpCamShownPos; _rpCfxCamOk = true; }
            else
            {
                try { var c = Camera.main; if (c != null) { _rpCfxCam = c.transform.position; _rpCfxCamOk = true; } } catch { }
            }
        }
        return _rpCfxCamOk && at != Vector3.zero && (at - _rpCfxCam).sqrMagnitude > RpCfxRange * RpCfxRange;
    }

    // ── clip show data (cold, cached, logged once per clip) ────────────────────────────────────────────────────────
    private RpDbFx[] RpCfxOf(string clip)
    {
        if (_rpCfx.TryGetValue(clip, out var hit)) return hit;
        var res = RpDbNone;
        string why, fn = "";
        bool found = false;
        try { res = RpCfxRead(clip, out found, out fn, out why); }
        catch (Exception ex) { why = "error " + (ex.InnerException?.Message ?? ex.Message); }
        _rpCfx[clip] = res;
        if (!found) _rpCfxMiss++; else if (res.Length == 0) _rpCfxEmpty++; else _rpCfxHit++;
        if (res.Length > 0)
            _services.Log.Info($"[MechReplay] skill fx: clip '{clip}' → {res.Length} effect(s) via {fn} " +
                               $"(first '{res[0].Path}' @{res[0].Point} t={res[0].StartMs} ms{(res[0].Loop ? " loop" : "")}; {why})");
        else
            _services.Log.Info(found ? $"[MechReplay] skill fx: clip '{clip}' → no effect via {fn} ({why})"
                                     : $"[MechReplay] skill fx: clip '{clip}' → no clip show data ({why})");
        return res;
    }

    private RpDbFx[] RpCfxRead(string clip, out bool found, out string fn, out string why)
    {
        found = false; fn = "";
        if (!RpDbBind() || !RpCfxBind()) { why = "clip show-data API not found"; return RpDbNone; }
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) { why = "ZBattleDataMgr unavailable"; return RpDbNone; }
        object? core = null;
        string errs = "";
        for (int k = 0; k < 2 && core == null; k++)
        {
            int f = (_rpCfxFnFirst + k) % 2;
            var h = f == 0 ? _rpCfxHashA : _rpCfxHashB;
            if (h == null) continue;
            // Each attempt is guarded on its own: one hash function throwing (12-20: the un-converted Entities hash) must
            // not abort the lookup before the other one is tried.
            object? hash;
            var args = new object?[2];
            bool ok;
            try { hash = h(clip); args[0] = hash; ok = _rpCfxTryAnim!.Invoke(mgr, args) is true; }
            catch (Exception ex) { errs += $" [{(f == 0 ? "CalculateHash128" : "Hash128.Compute")}: {ex.InnerException?.Message ?? ex.Message}]"; continue; }
            if (ok && args[1] is { } c)
            {
                core = c; fn = f == 0 ? "CalculateHash128" : "Hash128.Compute";
                _rpCfxFnFirst = f;
                if (!_rpCfxFnLogged)
                {
                    _rpCfxFnLogged = true;
                    _services.Log.Info($"[MechReplay] skill fx: clip show data found with {fn}(clip name) — first hit '{clip}'");
                }
            }
        }
        if (core == null) { why = "TryGetAnimShow missed with both hashes" + errs; return RpDbNone; }
        found = true;
        var all = new List<RpDbFx>();
        if (!RpDbEffectsOf(core, all)) { why = "effect list unavailable"; return RpDbNone; }
        var keep = new List<RpDbFx>(RpCfxPerClip);
        int hits = 0;
        foreach (var d in all)
        {
            if (d.Path.IndexOf("_hit", StringComparison.OrdinalIgnoreCase) >= 0) { hits++; continue; }
            bool dup = false;
            foreach (var k in keep) if (k.Path == d.Path && k.Point == d.Point) { dup = true; break; }
            if (!dup && keep.Count < RpCfxPerClip) keep.Add(d);
        }
        keep.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        why = $"{all.Count} entr{(all.Count == 1 ? "y" : "ies")}, {hits} hit effect(s) skipped";
        if (all.Count == 0) why += RpDbOtherKinds(core);
        return keep.Count == 0 ? RpDbNone : keep.ToArray();
    }

    // ── live effects (10 Hz, ReplayTick) ─────────────────────────────────────────────────────────────────────────────
    private void RpCfxTick()
    {
        if (_rpCfxLiveN == 0) return;
        if (_rp == null || !_devMode || !RpFxBind()) { RpCfxClear(); return; }
        double t = _rpT;
        object? mgr = null;
        int spawned = 0;
        for (int i = _rpCfxLiveN - 1; i >= 0; i--)
        {
            ref var l = ref _rpCfxLive[i];
            bool on = l.Kind == RpCfxKindPlayer ? _rpPSkills : l.Kind == RpCfxKindActor ? _rpActors : _rpNpcs;
            bool late = l.Uid == 0 && t - l.SpawnAt > RpCfxLateMs;          // a jump forward: no burst of old effects
            if (!on || late || t >= l.EndAt || t < l.SpawnAt - 500) { mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!); RpCfxRemoveAt(mgr, i); continue; }
            if (l.Uid != 0 || t < l.SpawnAt || spawned >= RpCfxPerTick || l.Model == null) continue;
            mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!);
            if (mgr == null) return;
            spawned++;
            bool blk;
            try { l.Uid = RpFxAddGuarded(mgr, l.Model, l.Def.Path, l.Def.Point, l.Def.Off, l.Def.Rot, "skill fx", out blk); }   // FxGuard.cs
            catch (Exception ex)
            {
                l.EndAt = 0;
                if (_rpCfxFailLogged.Add(l.Def.Path))
                    _services.Log.Warning($"[MechReplay] skill fx: AddWeaponEffect '{l.Def.Path}' (clip '{l.Clip}') failed: {ex.InnerException?.Message ?? ex.Message}");
                continue;
            }
            if (l.Uid == 0) { if (!blk) l.EndAt = 0; continue; }   // failed: dropped next tick, never retried (paused retry storm)
            _rpCfxSpawned++;
            if (l.Def.Scaled) { try { _rpFxSetScale!(mgr, l.Uid, l.Def.Scale); } catch { } }
            if (!_rpCfxFirstLogged)
            {
                _rpCfxFirstLogged = true;
                _services.Log.Info($"[MechReplay] skill fx: first spawned '{l.Def.Path}' @{l.Def.Point} (clip '{l.Clip}', uid {l.Uid}, " +
                                   $"{(l.Kind == RpCfxKindPlayer ? "player" : "monster")}, {(l.EndAt - l.SpawnAt) / 1000.0:0.0} s{(l.Def.Loop ? " loop" : "")})");
            }
        }
    }

    private void RpCfxRemoveAt(object? mgr, int i)
    {
        long uid = _rpCfxLive[i].Uid;
        if (uid != 0)
        {
            RpKeepForgetFx(uid);                                 // Map.Town.Keep.cs: layers back before it is pooled
            try { if (mgr != null) _rpFxRemove!(mgr, uid); } catch { }
        }
        _rpCfxLive[i] = _rpCfxLive[--_rpCfxLiveN];
        _rpCfxLive[_rpCfxLiveN] = default;
    }

    /// <summary>Every skill effect off (Unload — also scene change / Developer Mode off, both unload).</summary>
    private void RpCfxClear()
    {
        if (_rpCfxLiveN == 0) return;
        var mgr = _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
        for (int i = _rpCfxLiveN - 1; i >= 0; i--) RpCfxRemoveAt(mgr, i);
    }

    /// <summary>A summon / actor model is about to go (Players.cs / Actors.cs): its skill effects go first.</summary>
    private void RpCfxDropModel(object? model)
    {
        if (model == null || _rpCfxLiveN == 0) return;
        var mgr = _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
        for (int i = _rpCfxLiveN - 1; i >= 0; i--) if (ReferenceEquals(_rpCfxLive[i].Model, model)) RpCfxRemoveAt(mgr, i);
    }

    // Hide town (Map.Town.Keep.cs): our skill effects stay on the drawn layer.
    private void RpCfxKeepMark(long now)
    {
        for (int i = 0; i < _rpCfxLiveN; i++) if (_rpCfxLive[i].Uid != 0) RpKeepMark(null, _rpCfxLive[i].Uid, "skill fx", now);
    }

    /// <summary>One summary line per loaded replay (UnloadReplay), then the counters reset (the clip cache stays).</summary>
    private void RpCfxSummary()
    {
        if (_rpCfxHit + _rpCfxEmpty + _rpCfxMiss > 0)
            _services.Log.Info($"[MechReplay] skill fx: {_rpCfxHit + _rpCfxEmpty + _rpCfxMiss} new clip(s) looked up — {_rpCfxHit} with effects, " +
                               $"{_rpCfxEmpty} without, {_rpCfxMiss} no clip show data; {_rpCfxSpawned} effect(s) spawned, " +
                               $"{_rpCfxCapped} over the {RpCfxMax} cap, {_rpCfxFar} cast(s) skipped > {RpCfxRange:0} m from the camera");
        _rpCfxHit = _rpCfxEmpty = _rpCfxMiss = _rpCfxSpawned = _rpCfxCapped = _rpCfxFar = 0;
        _rpCfxFirstLogged = false;
    }

    // ── reflection, bound once ─────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpCfxBound, _rpCfxBindOk;
    private static MethodInfo? _rpCfxTryAnim;                    // ZBattleDataMgr.TryGetAnimShow(Hash128, out ZShowDataCore)
    // clip name → BOXED UnityEngine.Hash128 (the TryGetAnimShow key type), compiled once:
    //   A. FixedStringExtensions.CalculateHash128(string) returns Unity.Entities.Hash128 (dump 1127690: `uint4 Value`) — NOT
    //      the UnityEngine.Hash128 (1074842: u64_0/u64_1) TryGetAnimShow takes; passing it raw threw "Object of type
    //      'Unity.Entities.Hash128' cannot be converted to type 'UnityEngine.Hash128'" for every clip (12-20). Converted with
    //      the public ctor UnityEngine.Hash128(uint u32_0..u32_3) from Value.x..w — the same 16 bytes in the same order
    //      (ctor packs u64_0 = u32_1 << 32 | u32_0, i.e. a bit-for-bit reinterpretation of the uint4).
    //   B. UnityEngine.Hash128.Compute(string).
    private static Func<string, object>? _rpCfxHashA, _rpCfxHashB;

    private bool RpCfxBind()
    {
        if (_rpCfxBound) return _rpCfxBindOk;
        _rpCfxBound = true;
        try
        {
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance, S = BindingFlags.Public | BindingFlags.Static;
            Type? hashT = null;
            foreach (var mi in _rpDbBdmType!.GetMethods(I))
                if (mi.Name == "TryGetAnimShow" && mi.GetParameters() is { Length: 2 } ps && ps[0].ParameterType.Name == "Hash128")
                { _rpCfxTryAnim = mi; hashT = ps[0].ParameterType; break; }
            if (_rpCfxTryAnim == null || hashT == null) throw new InvalidOperationException("TryGetAnimShow(Hash128, out) not found");
            string whyA = "", whyB = "";
            try { _rpCfxHashA = RpCfxBindHashA(hashT); } catch (Exception ex) { whyA = $" ({ex.Message})"; }
            try
            {
                var compute = hashT.GetMethod("Compute", S, null, new[] { typeof(string) }, null)
                              ?? throw new InvalidOperationException("Hash128.Compute(string) not found");
                var s = Expression.Parameter(typeof(string), "s");
                _rpCfxHashB = Expression.Lambda<Func<string, object>>(Expression.Convert(Expression.Call(compute, s), typeof(object)), s).Compile();
            }
            catch (Exception ex) { whyB = $" ({ex.Message})"; }
            if (_rpCfxHashA == null && _rpCfxHashB == null) throw new InvalidOperationException($"no string → Hash128 function found{whyA}{whyB}");
            _rpCfxBindOk = true;
            _services.Log.Info($"[MechReplay] skill fx: TryGetAnimShow({hashT.FullName}) bound; hash functions: " +
                               $"CalculateHash128→{hashT.Name} {(_rpCfxHashA != null ? "ok" : "MISSING" + whyA)}, " +
                               $"Hash128.Compute {(_rpCfxHashB != null ? "ok" : "MISSING" + whyB)}");
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] skill fx unavailable: {ex.Message}"); }
        return _rpCfxBindOk;
    }

    // A: CalculateHash128(s) → (if it is not already the key type) new KeyHash128(v.Value.x, .y, .z, .w), boxed.
    // PropertyOrField: Il2CppInterop may expose a blittable struct's fields as fields or as properties.
    private static Func<string, object> RpCfxBindHashA(Type hashT)
    {
        var calc = StellarInterop.FindType("ECSModel.FixedStringExtensions")
                       ?.GetMethod("CalculateHash128", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null)
                   ?? throw new InvalidOperationException("CalculateHash128(string) not found");
        var s = Expression.Parameter(typeof(string), "s");
        Expression body = Expression.Call(calc, s);
        if (calc.ReturnType != hashT)
        {
            var ctor = hashT.GetConstructor(new[] { typeof(uint), typeof(uint), typeof(uint), typeof(uint) })
                       ?? throw new InvalidOperationException($"{hashT.FullName}(uint, uint, uint, uint) ctor not found");
            var h = Expression.Variable(calc.ReturnType, "h");
            var v = Expression.Variable(Expression.PropertyOrField(h, "Value").Type, "v");
            body = Expression.Block(new[] { h, v },
                Expression.Assign(h, body),
                Expression.Assign(v, Expression.PropertyOrField(h, "Value")),
                Expression.New(ctor, Expression.PropertyOrField(v, "x"), Expression.PropertyOrField(v, "y"),
                                     Expression.PropertyOrField(v, "z"), Expression.PropertyOrField(v, "w")));
        }
        return Expression.Lambda<Func<string, object>>(Expression.Convert(body, typeof(object)), s).Compile();
    }
}
