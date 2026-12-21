using System;
using Stellar.Abstractions.Services;
using System.Collections.Generic;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Player skills (approved Step 2 prototype, rm-replay-step2-APPROVED.html) ──────
//
// Each recorded player cast (ReplayEnt.PskT / PskId — pcast + pskill merged, MechReplayLoader.Vitals.cs) crossed while
// PLAYING forward plays that skill's animation and effects on the replay summon, then the player walks / runs again.
// Source = the game's show data (Mechanic-Callouts.md "Replay Step 2"): ZSingleton<ZBattleDataMgr>.TryGetShowDataCore(effectId,
// EBattleDataType.ESkill = 0, out core) (dump.cs 183641) →
//   core.TryGetShowDataList(0, EShowDataAssetType.EAction = 0, out list) (184657) → each Panda.ZGame.ActionData: `motion`
//     (the clip name, female body), Share.actionLayer, BaseShare.start / duration (seconds) — body-layer (0) entries when
//     there are any, by start, ≤ RpSkActs; the clip that covers the time since the cast plays (Clips.cs, ECS PlayClip
//     on layer 0 — the walk / run path; male bodies get the "as_m_" twin first);
//   core.TryGetShowDataList(0, EEffect = 2) → EffectData fxpath / attach (+ start / duration), ≤ RpSkFx, spawned with the
//     same ZEffectManager.AddWeaponEffect helper as the debuff effects (Runes.cs _rpFxAddAt), removed after their duration,
//     kept drawn under Hide town (Map.Town.Keep.cs RpPskKeepMark). ⚠️ In game 12-20 this list was EMPTY for every skill
//     core: the VFX live on the action CLIPS' show data instead → SkillFx.cs (RpCfxShow / RpCfxWarm).
// The show-data key is the SkillEffectId, NOT the recorded skill id (CONFIRMED 12-20: SkillEffectId.cs RpSkEffectId,
// 1241 → 124101; the raw ids all missed in game). Every id is resolved once (hit or miss cached) and logged once. ONE
// diagnostic at load (RpPskDiag): skill 1241 (Frostbeam, effect 124101) → its first clip, the check of the "every class's
// show data is loaded after login" assumption (ZBattleDataMgr.InitAsync loads ZShowDataSourceTotal).
// Clips are requested RpSkAheadMs of replay time BEFORE each cast (look-ahead), so a cast usually finds its clip loaded; a
// cast whose clip is not there yet keeps walking (no stall). A seek re-indexes silently (nothing fires on a jump).
// Rule 12: all counts / times are manual constants. Performance (§7): per player per tick int compares over its cast
// array; show-data reflection is cold (once per skill id, ≤ RpSkResolvePerTick a tick); effects ≤ RpSkFxMax live.
public sealed partial class Plugin
{
    private const int RpSkActs = 4, RpSkFx = 3, RpSkFxMax = 24, RpSkFxPerTick = 4, RpSkResolvePerTick = 4;
    private const int RpSkAheadMs = 5000, RpSkMinMs = 300, RpSkMaxMs = 4000, RpSkDefMs = 1200, RpSkFxDefMs = 1500;
    private const int RpSkDiagId = 1241;                         // Frostbeam (boyce) — the load-time show-data check

    private sealed class RpSkShow
    {
        public string[] Clips = Array.Empty<string>();
        public int[] StartMs = Array.Empty<int>();
        public RpDbFx[] Fx = Array.Empty<RpDbFx>();
        public int TotalMs;
    }
    private readonly Dictionary<int, RpSkShow?> _rpSkShows = new();   // skill id → show (null = no animation / effect)
    private bool _rpPSkills = true;                                  // IN THE REPLAY "Player skills" (session only, default ON)
    private int _rpSkResolved;                                       // resolutions this tick
    private readonly HashSet<int> _rpSkPlayLogged = new();

    private struct RpSkLive { public long Uid; public object? Model; public double SpawnAt, EndAt; public RpDbFx Def; public int Skill; }
    private readonly RpSkLive[] _rpSkLive = new RpSkLive[RpSkFxMax];
    private int _rpSkLiveN;

    private void RpSetPSkills(bool on)
    {
        _rpPSkills = on;
        if (!on) RpPskClear();
    }

    // ── per player (Deaths.cs RpPlOverride → here) ────────────────────────────────────────────────────────────────
    /// <summary>True = a skill clip owns the body this tick.</summary>
    private bool RpPskOverride(RpPlayer p, int t)
    {
        var pt = p.Ent.PskT;
        if (!_rpPSkills || pt.Length == 0) { if (p.Ov == RpOvSkill) RpPlOvEnd(p); return false; }
        RpPskAhead(p, t);
        if (p.PskPrevT < 0 || t < p.PskPrevT || t - p.PskPrevT > 3000)
        {
            int i = 0;                                           // first / seek: re-index, fire nothing
            while (i < pt.Length && pt[i] <= t) i++;
            p.PskIdx = i; p.PskPrevT = t;
            if (p.Ov == RpOvSkill) RpPlOvEnd(p);
            return false;
        }
        int fire = -1;
        while (p.PskIdx < pt.Length && pt[p.PskIdx] <= t) fire = p.PskIdx++;
        p.PskPrevT = t;
        if (fire >= 0 && _rpPlaying) RpPskStart(p, fire);
        if (p.Ov != RpOvSkill || p.OvShow == null) return false;
        if (!_rpPlaying) return p.OvAct >= 0;                    // paused mid-cast: hold what plays
        var show = p.OvShow;
        double rel = t - p.OvFrom;
        if (rel >= show.TotalMs) { RpPlOvEnd(p); return false; }
        int act = 0;
        for (int k = 1; k < show.Clips.Length; k++) if (show.StartMs[k] <= rel) act = k;
        if (act != p.OvAct)
        {
            var clip = RpClipFor(show.Clips[act], p.Gender, out _);
            if (clip != null)
            {
                try { _rpAnPlay!(p.Uid, clip, RpOvFade); p.OvAct = act; p.OvClip = clip; }
                catch (Exception ex) { _services.Log.Warning($"[MechReplay] player skill PlayClip failed: {ex.Message}"); RpPlOvEnd(p); return false; }
            }
        }
        return p.OvAct >= 0;                                     // nothing played yet (clip loading): keep walking
    }

    // A cast crossed while playing: effects scheduled, the animation takes the body when the skill has one.
    private void RpPskStart(RpPlayer p, int fire)
    {
        int id = p.Ent.PskId[fire];
        var show = RpSkShowOf(id, force: true);
        if (show == null) return;
        int castT = p.Ent.PskT[fire];
        if (p.H?.Model is { } model)
        {
            foreach (var d in show.Fx) RpSkSchedule(model, d, castT, id);
            RpCfxShow(model, show, castT, p.Last);              // SkillFx.cs: the VFX live on the action CLIPS' show data
        }
        if (show.Clips.Length == 0 || p.Uid == 0 || p.Ov == RpOvDead) return;
        if (p.Ov == RpOvStand) p.Ov = RpOvNone;
        p.Ov = RpOvSkill; p.OvShow = show; p.OvFrom = castT; p.OvAct = -1;
        RpAnSetRate(p, RpSpeeds[_rpSpeedIdx]);
        if (_rpSkPlayLogged.Add(id))
            _services.Log.Info($"[MechReplay] player skill {id}: plays '{show.Clips[0]}'{(show.Clips.Length > 1 ? $" (+{show.Clips.Length - 1} more)" : "")} " +
                               $"for {show.TotalMs} ms, {show.Fx.Length} effect(s), on {p.Ent.Name}");
    }

    /// <summary>A death cut the cast: the clip index goes (the death clip replaces it); effects run out on their own.</summary>
    private static void RpPskStop(RpPlayer p) { p.OvAct = -1; }

    // Look-ahead: resolve + queue the clips of the casts in the next RpSkAheadMs (this body's gender).
    private void RpPskAhead(RpPlayer p, int t)
    {
        var pt = p.Ent.PskT;
        if (p.PskPre < pt.Length && pt[p.PskPre] < t - 1000)
            while (p.PskPre < pt.Length && pt[p.PskPre] < t) p.PskPre++;   // jumped forward: skip the past
        while (p.PskPre < pt.Length && pt[p.PskPre] <= t + RpSkAheadMs)
        {
            var show = RpSkShowOf(p.Ent.PskId[p.PskPre], force: false);
            if (show == null && !_rpSkShows.ContainsKey(p.Ent.PskId[p.PskPre])) return;   // resolve budget spent: next tick
            p.PskPre++;
            if (show == null) continue;
            foreach (var c in show.Clips)
            {
                if (p.Uid != 0) RpClipFor(c, p.Gender, out _);
                RpCfxWarm(c);                                    // SkillFx.cs: the clip's effects, within the resolve budget
            }
        }
    }

    // ── show data (cold, cached, logged once per id) ───────────────────────────────────────────────────────────────
    private RpSkShow? RpSkShowOf(int skill, bool force)
    {
        if (_rpSkShows.TryGetValue(skill, out var s)) return s;
        if (!force && _rpSkResolved >= RpSkResolvePerTick) return null;
        _rpSkResolved++;
        string why;
        try { s = RpSkResolve(skill, out why); }
        catch (Exception ex) { s = null; why = "error " + (ex.InnerException?.Message ?? ex.Message); }
        _rpSkShows[skill] = s;
        _services.Log.Info(s != null
            ? $"[MechReplay] player skill {skill} (effect {RpSkEffectId(skill)}): {s.Clips.Length} clip(s){(s.Clips.Length > 0 ? $" first '{s.Clips[0]}'" : "")}, {s.Fx.Length} effect(s), {s.TotalMs} ms ({why})"
            : $"[MechReplay] player skill {skill} (effect {RpSkEffectId(skill)}): nothing to play ({why}) — keeps walking");
        return s;
    }

    private RpSkShow? RpSkResolve(int skill, out string why)
    {
        if (!RpDbBind() || _rpDbTryShow == null || _rpDbTryList == null || _rpDbEBuff == null || _rpDbEEffect == null)
        { why = "show data API not found"; return null; }
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) { why = "ZBattleDataMgr unavailable"; return null; }
        var args = new object?[] { (long)RpSkEffectId(skill), Enum.ToObject(_rpDbEBuff.GetType(), 0), null };   // ESkill: keyed by effect id
        if (_rpDbTryShow.Invoke(mgr, args) is not true || args[2] is not { } core) { why = "no show data loaded"; return null; }
        var acts = RpSkActions(core);
        var fx = new List<RpDbFx>();
        RpDbEffectsOf(core, fx);                                 // Debuffs.Show.cs
        var keep = new List<RpDbFx>(RpSkFx);
        foreach (var d in fx)
        {
            bool dup = false;
            foreach (var k in keep) if (k.Path == d.Path && k.Point == d.Point) { dup = true; break; }
            if (!dup) keep.Add(d);
            if (keep.Count >= RpSkFx) break;
        }
        why = $"show data, {acts.Count} action(s), {fx.Count} effect entr{(fx.Count == 1 ? "y" : "ies")}";
        if (acts.Count == 0 && keep.Count == 0) return null;
        int total = 0;
        foreach (var a in acts) total = Math.Max(total, a.Start + (a.Dur > 0 ? a.Dur : RpSkDefMs));
        if (acts.Count == 0) total = RpSkDefMs;
        var show = new RpSkShow { Fx = keep.ToArray(), TotalMs = Math.Clamp(total, RpSkMinMs, RpSkMaxMs),
                                  Clips = new string[acts.Count], StartMs = new int[acts.Count] };
        for (int i = 0; i < acts.Count; i++) { show.Clips[i] = acts[i].Clip; show.StartMs[i] = acts[i].Start; }
        return show;
    }

    // ActionData entries: body layer (0) only when there are any; by start; ≤ RpSkActs.
    private List<(string Clip, int Start, int Dur, int Layer)> RpSkActions(object core)
    {
        var res = new List<(string Clip, int Start, int Dur, int Layer)>();
        if (!RpSkBind()) return res;
        var la = new object?[] { 0L, Enum.ToObject(_rpDbEEffect!.GetType(), 0), null };   // EShowDataAssetType.EAction
        if (_rpDbTryList!.Invoke(core, la) is not true || la[2] is not { } items) return res;
        for (int i = 0, n = StellarInterop.Count(items); i < n; i++)
        {
            var ad = StellarInterop.Item(items, i) is Il2CppObjectBase o ? _rpSkCast!.Invoke(o, null) : null;
            if (ad == null || _rpSkMotion!.GetValue(ad) is not string clip || clip.Length == 0) continue;
            int start = 0, dur = 0, layer = 0;
            var bs = _rpDbBaseShare?.GetValue(ad);
            if (bs != null)
            {
                if (_rpDbStart?.GetValue(bs) is float s0) start = (int)(s0 * 1000f);
                if (_rpDbDur?.GetValue(bs) is float d0) dur = (int)(d0 * 1000f);
            }
            var sh = _rpSkShare?.GetValue(ad);
            if (sh != null && _rpSkLayer?.GetValue(sh) is int l) layer = l;
            res.Add((clip, Math.Max(0, start), dur, layer));
        }
        bool anyBody = res.Exists(a => a.Layer == 0);
        if (anyBody) res.RemoveAll(a => a.Layer != 0);
        res.Sort((a, b) => a.Start.CompareTo(b.Start));
        if (res.Count > RpSkActs) res.RemoveRange(RpSkActs, res.Count - RpSkActs);
        return res;
    }

    /// <summary>Load-time check of the show-data assumption (one log line).</summary>
    private void RpPskDiag()
    {
        string why;
        RpSkShow? s;
        try { s = RpSkResolve(RpSkDiagId, out why); }
        catch (Exception ex) { s = null; why = "error " + (ex.InnerException?.Message ?? ex.Message); }
        _services.Log.Info($"[MechReplay] player skills: show-data check — skill {RpSkDiagId} (Frostbeam, effect {RpSkEffectId(RpSkDiagId)}) " +
                           (s != null && s.Clips.Length > 0 ? $"first clip '{s.Clips[0]}' ({why}) → class show data IS loaded here"
                                                            : $"has no clip ({why}) → player skill animations will likely not play"));
    }

    // ── skill effects (10 Hz RpPskTick) ─────────────────────────────────────────────────────────────────────────────
    private void RpSkSchedule(object model, RpDbFx d, int castT, int skill)
    {
        if (_rpSkLiveN >= RpSkFxMax) return;
        double at = castT + Math.Max(0, d.StartMs);
        _rpSkLive[_rpSkLiveN++] = new RpSkLive { Model = model, Def = d, SpawnAt = at, EndAt = at + (d.DurMs > 0 ? d.DurMs : RpSkFxDefMs), Skill = skill };
    }

    private void RpPskTick()
    {
        _rpSkResolved = 0;
        if (_rpSkLiveN == 0) return;
        if (_rp == null || !_rpPSkills || !_devMode || !RpFxBind()) { RpPskClear(); return; }
        double t = _rpT;
        object? mgr = null;
        int spawned = 0;
        for (int i = _rpSkLiveN - 1; i >= 0; i--)
        {
            ref var l = ref _rpSkLive[i];
            bool over = t >= l.EndAt || t < l.SpawnAt - 500;     // ran out, or a seek back before it
            if (over) { mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!); RpSkRemoveAt(mgr, i); continue; }
            if (l.Uid != 0 || t < l.SpawnAt || spawned >= RpSkFxPerTick || l.Model == null) continue;
            mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!);
            if (mgr == null) return;
            spawned++;
            bool blk;
            try { l.Uid = RpFxAddGuarded(mgr, l.Model, l.Def.Path, l.Def.Point, l.Def.Off, l.Def.Rot, "player skill", out blk); }   // FxGuard.cs
            catch (Exception ex) { l.EndAt = 0; _services.Log.Warning($"[MechReplay] player skill {l.Skill}: AddWeaponEffect '{l.Def.Path}' failed: {ex.InnerException?.Message ?? ex.Message}"); continue; }
            if (l.Uid == 0 && !blk) { l.EndAt = 0; continue; }   // failed: dropped next tick, never retried (the crash: retried every tick)
            if (l.Uid != 0 && l.Def.Scaled) { try { _rpFxSetScale!(mgr, l.Uid, l.Def.Scale); } catch { } }
        }
    }

    private void RpSkRemoveAt(object? mgr, int i)
    {
        long uid = _rpSkLive[i].Uid;
        if (uid != 0)
        {
            RpKeepForgetFx(uid);                                 // Map.Town.Keep.cs: layers back before it is pooled
            try { if (mgr != null) _rpFxRemove!(mgr, uid); } catch { }
        }
        _rpSkLive[i] = _rpSkLive[--_rpSkLiveN];
        _rpSkLive[_rpSkLiveN] = default;
    }

    /// <summary>Every skill effect off (Unload, the chip OFF).</summary>
    private void RpPskClear()
    {
        if (_rpSkLiveN == 0) return;
        var mgr = _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
        for (int i = _rpSkLiveN - 1; i >= 0; i--) RpSkRemoveAt(mgr, i);
    }

    /// <summary>A summon is about to be released (Players.cs): its skill effects go first.</summary>
    private void RpPskDropModel(object? model)
    {
        if (model == null || _rpSkLiveN == 0) return;
        var mgr = _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
        for (int i = _rpSkLiveN - 1; i >= 0; i--) if (ReferenceEquals(_rpSkLive[i].Model, model)) RpSkRemoveAt(mgr, i);
    }

    // Hide town (Map.Town.Keep.cs): our skill effects stay on the drawn layer.
    private void RpPskKeepMark(long now)
    {
        for (int i = 0; i < _rpSkLiveN; i++) if (_rpSkLive[i].Uid != 0) RpKeepMark(null, _rpSkLive[i].Uid, "skill", now);
    }

    // ── reflection, bound once ─────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpSkBound, _rpSkBindOk;
    private static MethodInfo? _rpSkCast;
    private static PropertyInfo? _rpSkMotion, _rpSkShare, _rpSkLayer;

    private bool RpSkBind()
    {
        if (_rpSkBound) return _rpSkBindOk;
        _rpSkBound = true;
        try
        {
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
            var adT = StellarInterop.FindType("Panda.ZGame.ActionData") ?? throw new InvalidOperationException("ActionData not found");
            _rpSkCast = typeof(Il2CppObjectBase).GetMethod("TryCast", I)!.MakeGenericMethod(adT);
            _rpSkMotion = adT.GetProperty("motion", I) ?? throw new InvalidOperationException("ActionData.motion not found");
            _rpSkShare = adT.GetProperty("Share", I);
            _rpSkLayer = _rpSkShare?.PropertyType.GetProperty("actionLayer", I);
            _rpSkBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] player skills: action data unavailable ({ex.Message}) — effects only"); }
        return _rpSkBindOk;
    }
}
