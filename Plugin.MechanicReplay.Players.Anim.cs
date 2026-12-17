using System;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Replay › Players: walk / run loops on the summons, driven by the recorded speed ─────────────────────────
//
// A summon is a bare model (no ZEntity), so the game's locomotion (ZStateMoveComp.setMoveAnim → PlayBaseState(EWalk/ERun))
// never runs on it (Mechanic-Callouts.md "Replay players walk/run"). We lay the game's own locomotion clips on body layer 0
// ourselves, the way the framework's ISummoned.PlayIdle lays the base idle (SummonIdleClips.cs):
//   ECSModelResourceManager.LoadClip(FixedString128Bytes, ZCancelSource) → UniTask<ExternalBlobPtr<AnimationClipBlob>>
//     (dump.cs ~1442211) — never awaited: Status polled at the 10 Hz tick, GetAwaiter().GetResult() once. HELD for the
//     session, NEVER released (ECS-Animation-Rukhanka.md: a released clip can leave the cache while a layer plays it).
//   PlayClip(uid, layer 0, clip, fade 0.2, normT −1, speed 1, weight 1, mask −1, normEnd 1) (~1442288) — on a STATE CHANGE
//     only (a re-play of the clip restarts it).
//   SetAnimatorLayerData(uid, 0, rate, 1) (~1442298) — the stride rate, only when it moved by > RpAnRateEps.
//   Back to idle = ISummoned.PlayIdle() (layer speed reset to 1 first) — never StopAnimatorLayer alone (frozen pose).
// Clips per body (ZModel.ModelGender: 1 EM / 2 EF; unknown → the female set, else the male one):
//   walk: as_{g}_base_emo_walk_loop; none → the run clip at the walk rate.
//   run:  as_{g}_base_emo_run_loop → as_{g}_base_run → as_f_base_run.   Nothing loads → the old idle slide.
// Speed: the replay knows the FUTURE, so it is measured over a CENTRED window — horizontal distance between the recording
// at t − 150 ms and t + 150 ms, over that REPLAY time (a seek or the playback speed never shows up as a speed spike); an
// end off the real samples (spawn / despawn / a hole) shrinks to t. EMA in real time, asymmetric: falling τ 60 ms, rising
// τ 150 ms. State: Idle | Walk < 3.0 m/s ≤ Run (±0.25 hysteresis); Idle is left above 0.6 m/s and entered below 0.4 m/s.
// Look-ahead (only on real samples — a held sample reads as standing): moved < 0.15 m from t to t + 250 ms → Idle AT ONCE
// (no EMA wait, no dwell); idle and moved ≥ 0.25 m next → the look-ahead speed may lift it to Walk / Run. Into Idle has
// no dwell; walk / run changes hold 150 ms. The 0.2 s crossfade is the clip blend. A paused replay → Idle at once.
// (Was a backward t − 250 ms window + symmetric τ 200 ms + idle at < 0.05 m/s + 200 ms dwell: ~1–1.3 s late stops.)
// Rate = speed / clip speed (ModelTable 100001/100002: Walk 1.75, Run 4.0 m/s) clamped 0.6–1.5, × playback speed,
// clamped ≤ 3. All values are manual defaults (Rule 12), never learned.
// Performance (§7): per tick per summon = three binary-searched samples (+ their Covers checks), one MathF.Exp,
// compares; the layer-rate call is a compiled delegate (no boxing). PlayClip / PlayIdle run only on a state change;
// LoadClip polling only while a load is pending; uid + gender resolved once per Ready (cold reflection).
public sealed partial class Plugin
{
    private const int   RpAnIdle = 0, RpAnWalk = 1, RpAnRun = 2;
    private const int   RpAnHalfMs = 150;                        // speed window = t ± this (replay time, centred)
    private const int   RpAnAheadMs = 250;                       // look-ahead for the stop / start rule (replay time)
    private const float RpAnStopM = 0.15f, RpAnGoM = 0.25f;      // m moved over the look-ahead: < stop = Idle now; ≥ go = may start
    private const float RpAnEmaUpMs = 150f, RpAnEmaDownMs = 60f; // speed smoothing τ (real time): rising / falling
    private const float RpAnIdleEnter = 0.4f, RpAnIdleLeave = 0.6f;   // m/s: walk/run → Idle below enter; Idle → walk above leave
    private const float RpAnWalkMax = 3.0f, RpAnHyst = 0.25f;    // m/s: walk ↔ run line ± hysteresis
    private const long  RpAnDwellMs = 150;                       // a new walk / run state must hold this long (real time); Idle: 0
    private const float RpAnWalkSpeed = 1.75f, RpAnRunSpeed = 4.0f;   // m/s the clips are authored for (ModelTable)
    private const float RpAnRateMin = 0.6f, RpAnRateMax = 1.5f, RpAnRateCap = 3f, RpAnRateFloor = 0.1f, RpAnRateEps = 0.05f;
    private const float RpAnFade = 0.2f;
    private const long  RpAnLoadTimeoutMs = 10_000;

    // ── clips: [gender slot 0 = male, 1 = female][0 walk, 1 run]; each a fallback chain loaded one name at a time ──
    private sealed class RpClipChain
    {
        public string[] Names = Array.Empty<string>();
        public int Next;                                         // the next name to try
        public object? Task, Clip;                               // pending UniTask / held ExternalBlobPtr (never released)
        public long Deadline;
        public bool Done => Clip != null || (Task == null && Next >= Names.Length);
    }
    private readonly RpClipChain?[,] _rpAnClips = new RpClipChain?[2, 2];
    private bool _rpAnPending;

    private static RpClipChain RpAnChain(params string[] names) => new() { Names = names };

    // Starts the chains of one body the first time a summon of it is Ready (session-held afterwards).
    private void RpAnEnsureClips(int slot)
    {
        if (_rpAnClips[slot, 0] != null || !RpAnBind()) return;
        string g = slot == 0 ? "m" : "f";
        _rpAnClips[slot, 0] = RpAnChain($"as_{g}_base_emo_walk_loop");
        _rpAnClips[slot, 1] = RpAnChain($"as_{g}_base_emo_run_loop", $"as_{g}_base_run", "as_f_base_run");
        RpAnStep(_rpAnClips[slot, 0]!);
        RpAnStep(_rpAnClips[slot, 1]!);
    }

    // Polls the pending loads (10 Hz, only while one is pending).
    private void RpAnPoll()
    {
        if (!_rpAnPending) return;
        bool any = false;
        foreach (var c in _rpAnClips) if (c != null) { RpAnStep(c); any |= c.Task != null; }
        _rpAnPending = any;
    }

    // One step of a chain: finish the pending load, or start the next name. Every outcome is logged once per clip.
    private void RpAnStep(RpClipChain c)
    {
        long now = Environment.TickCount64;
        while (true)
        {
            if (c.Task != null)
            {
                string name = c.Names[c.Next - 1];
                int status;
                try { status = Convert.ToInt32(StellarInterop.FindPropertyUp(c.Task.GetType(), "Status")?.GetValue(c.Task), CultureInfo.InvariantCulture); }
                catch (Exception ex) { status = -1; _services.Log.Warning($"[MechReplay] anim clip {name}: Status read failed: {ex.Message}"); }
                if (status == 0)                                 // Pending
                {
                    if (now < c.Deadline) { _rpAnPending = true; return; }
                    _services.Log.Info($"[MechReplay] anim clip {name}: still loading after {RpAnLoadTimeoutMs / 1000}s — skipped");
                    c.Task = null; continue;
                }
                object? res = null;
                string err = "";
                if (status > 0)
                {
                    try { res = RpAnCall(RpAnCall(c.Task, "GetAwaiter"), "GetResult"); }
                    catch (Exception ex) { err = (ex.InnerException ?? ex).Message; }
                }
                c.Task = null;
                IntPtr root = res != null ? RpAnRoot(res) : IntPtr.Zero;
                if (root == IntPtr.Zero)
                {
                    _services.Log.Info($"[MechReplay] anim clip {name}: FAILED (status {status}{(err.Length > 0 ? ", " + err : "")})");
                    continue;
                }
                c.Clip = res;
                uint flags = RpAnFlags(root, out bool gated);
                _services.Log.Info($"[MechReplay] anim clip {name}: ok, flags " + (gated
                    ? $"0x{flags:X} (looped {((flags & 0x2) != 0 ? "yes" : "NO — plays once and holds its last frame")}, root motion {((flags & 0x8) != 0 ? "yes" : "no")})"
                    : "unread (blob header gate failed)"));
                return;
            }
            if (c.Done) return;
            string next = c.Names[c.Next++];
            try
            {
                var cancel = _rpAnRent?.Invoke(null, null);
                var fs = _rpAnFs!.Invoke(null, new object[] { next });
                c.Task = _rpAnLoad!.Invoke(null, new[] { fs, cancel });
                c.Deadline = now + RpAnLoadTimeoutMs;
            }
            catch (Exception ex) { c.Task = null; _services.Log.Info($"[MechReplay] anim clip {next}: FAILED to start ({(ex.InnerException ?? ex).Message})"); }
        }
    }

    // The held clip of a body for a state (walk falls back to the run clip); null = none (yet).
    private object? RpAnClip(int slot, int state, out bool walkOnRun)
    {
        walkOnRun = false;
        var walk = _rpAnClips[slot, 0]?.Clip;
        var run = _rpAnClips[slot, 1]?.Clip;
        if (state == RpAnRun) return run;
        if (walk != null) return walk;
        walkOnRun = run != null;
        return run;
    }

    // The body slot for a summon: its gender's clips, else (unknown or none loaded) female, then male.
    private int RpAnSlot(RpPlayer p, int state)
    {
        int own = p.Gender == 1 ? 0 : 1;
        if (RpAnClip(own, state, out _) != null || p.Gender != 0) return own;
        return RpAnClip(1, state, out _) != null ? 1 : 0;
    }

    // ── per summon, 10 Hz (RpPlayersTick, Ready only) ──────────────────────────────────────────────────────────────
    private void RpPlAnim(RpPlayer p, float x, float z, int t, long now)
    {
        if (!p.AnReady && !RpAnResolve(p)) return;
        if (p.Uid == 0) return;                                  // not an ECS model: keep the idle slide

        // Speed over a CENTRED replay window [t − RpAnHalfMs, t + RpAnHalfMs] (the replay knows the future, so no lag);
        // an end with no real samples (spawn / despawn / a hole / the recording's edge) shrinks to t itself.
        var e = p.Ent;
        float s = 0f;
        if (_rpPlaying)
        {
            int ta = t - RpAnHalfMs, tb = t + RpAnHalfMs;
            float xa = x, za = z, xb = x, zb = z;
            if (!RpAnAt(e, ta, out xa, out za)) { ta = t; xa = x; za = z; }
            if (!RpAnAt(e, tb, out xb, out zb)) { tb = t; xb = x; zb = z; }
            if (tb - ta >= RpAnHalfMs) s = RpAnDist(xa, za, xb, zb) / ((tb - ta) / 1000f);
        }
        // Asymmetric EMA in real time: slowing down follows fast (τ RpAnEmaDownMs), speeding up stays smooth (τ RpAnEmaUpMs).
        if (p.SpeedAt == 0) p.Speed = s;
        else p.Speed += (s - p.Speed) * (1f - MathF.Exp(-(now - p.SpeedAt) / (s < p.Speed ? RpAnEmaDownMs : RpAnEmaUpMs)));
        p.SpeedAt = now;

        int want;
        if (!_rpPlaying) want = RpAnIdle;                        // paused: stand at once
        else
        {
            // Look-ahead: where the player is RpAnAheadMs from now (only on real samples — a held sample reads as standing).
            float ahead = -1f;                                   // m moved over the look-ahead; < 0 = unknown
            if (RpAnAt(e, t + RpAnAheadMs, out float xf, out float zf)) ahead = RpAnDist(x, z, xf, zf);
            int target;
            if (ahead >= 0f && ahead < RpAnStopM)
            {
                target = RpAnIdle;                               // stopped / about to stop: no EMA wait
                if (s < p.Speed) p.Speed = s;
            }
            else
            {
                float a = p.Anim >= RpAnWalk ? RpAnIdleEnter : RpAnIdleLeave;
                float b = RpAnWalkMax + (p.Anim == RpAnRun ? -RpAnHyst : RpAnHyst);
                // Starting: clearly moving next → the faster of the two readings may lift it off Idle (normal dwell).
                float v = p.Anim == RpAnIdle && ahead >= RpAnGoM ? MathF.Max(p.Speed, ahead / (RpAnAheadMs / 1000f)) : p.Speed;
                target = v < a ? RpAnIdle : v < b ? RpAnWalk : RpAnRun;
            }
            if (target != p.Anim)
            {
                if (target != p.PendAnim) { p.PendAnim = target; p.PendSince = now; }
                // Into Idle at once; any other change must hold RpAnDwellMs.
                want = target == RpAnIdle || now - p.PendSince >= RpAnDwellMs ? target : p.Anim;
            }
            else { want = p.Anim; p.PendAnim = p.Anim; }
        }

        if (want != RpAnIdle && RpAnClip(RpAnSlot(p, want), want, out _) == null) want = RpAnIdle;   // no clip: slide
        if (want != p.Anim) RpAnSwitch(p, want);
        if (p.Anim != RpAnIdle) RpAnRate(p);
    }

    private void RpAnSwitch(RpPlayer p, int want)
    {
        int from = p.Anim;
        p.Anim = p.PendAnim = want;
        if (want == RpAnIdle)
        {
            RpAnSetRate(p, 1f);
            p.Clip = null;
            p.Idled = false;                                     // RpPlayersTick plays the idle (retries while it loads)
        }
        else
        {
            var clip = RpAnClip(RpAnSlot(p, want), want, out _);
            if (!ReferenceEquals(clip, p.Clip))                  // walk-on-run → run: same clip, only the rate changes
            {
                try { _rpAnPlay!(p.Uid, clip!, RpAnFade); p.Clip = clip; }
                catch (Exception ex) { _services.Log.Warning($"[MechReplay] anim PlayClip failed: {ex.Message}"); }
            }
            p.Rate = float.NaN;                                  // RpAnRate sends the rate right after
        }
        if (McDiag.Logs)
            McDiag.Info($"[MechReplay] anim {p.Ent.Name}: {RpAnName(from)} → {RpAnName(want)} at {p.Speed:0.00} m/s (t {(int)_rpT / 1000}s)");
    }

    private void RpAnRate(RpPlayer p)
    {
        RpAnClip(RpAnSlot(p, p.Anim), p.Anim, out bool walkOnRun);
        float clipSpeed = p.Anim == RpAnRun || walkOnRun ? RpAnRunSpeed : RpAnWalkSpeed;
        float rate = Math.Clamp(p.Speed / clipSpeed, RpAnRateMin, RpAnRateMax) * RpSpeeds[_rpSpeedIdx];
        rate = Math.Clamp(rate, RpAnRateFloor, RpAnRateCap);
        if (float.IsNaN(p.Rate) || MathF.Abs(rate - p.Rate) > RpAnRateEps) RpAnSetRate(p, rate);
    }

    private void RpAnSetRate(RpPlayer p, float rate)
    {
        try { _rpAnLayer!(p.Uid, 0, rate, 1f); p.Rate = rate; }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] anim SetAnimatorLayerData failed: {ex.Message}"); }
    }

    // Forget the animation of a summon (released / re-summoned / Ready again): the next Ready starts from the idle.
    private static void RpAnReset(RpPlayer p)
    {
        p.Anim = p.PendAnim = RpAnIdle;
        p.AnReady = false; p.Uid = 0; p.Gender = 0;
        p.Clip = null; p.Rate = float.NaN; p.Speed = 0f; p.SpeedAt = 0;
    }

    // Position at replay time t, only where the entity exists AND the recording has real samples (ReplayEnt.Covers).
    private static bool RpAnAt(ReplayEnt e, int t, out float x, out float z)
    {
        x = z = 0f;
        return t >= e.SpawnT && t < e.DespawnT && e.Covers(t) && e.TrySample(t, out x, out _, out z, out _);
    }

    private static float RpAnDist(float x0, float z0, float x1, float z1)
    {
        float dx = x1 - x0, dz = z1 - z0;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private static string RpAnName(int a) => a == RpAnRun ? "run" : a == RpAnWalk ? "walk" : "idle";

    // ── once per Ready: the model's ECS uid + body gender (cold reflection), and the clip loads for that body ──────────
    private bool RpAnResolve(RpPlayer p)
    {
        if (!RpAnBind()) { p.AnReady = true; return false; }   // no clip API: idle slide for good
        if (p.H?.Model is not { } model) return false;        // not there yet: next tick
        p.AnReady = true;
        try
        {
            var mt = model.GetType();
            if (StellarInterop.FindPropertyUp(mt, "ModelGender")?.GetValue(model) is { } g) p.Gender = Convert.ToInt32(g, CultureInfo.InvariantCulture);
            var comp = StellarInterop.FindPropertyUp(mt, "ModelGoComp")?.GetValue(model);
            var go = comp == null ? null : StellarInterop.FindPropertyUp(comp.GetType(), "ModelGameObject")?.GetValue(comp);
            object? ecs = go == null ? null : _rpAnEcsGo!.IsInstanceOfType(go) ? go : _rpAnTryCastEcs!.Invoke(go, null);
            p.Uid = ecs != null && StellarInterop.FindPropertyUp(_rpAnEcsGo!, "ECSUid")?.GetValue(ecs) is uint u ? u : 0;
        }
        catch (Exception ex) { p.Uid = 0; _services.Log.Warning($"[MechReplay] anim: uid / gender read failed for {p.Ent.Name}: {ex.Message}"); }
        if (p.Uid == 0) { _services.Log.Info($"[MechReplay] anim {p.Ent.Name}: no ECS uid — no walk / run (idle slide)"); return true; }
        // Unknown gender (0): load the female set and the male set; RpAnSlot picks f, then m.
        if (p.Gender != 1) RpAnEnsureClips(1);
        if (p.Gender != 2) RpAnEnsureClips(0);
        return true;
    }

    // ── reflection, bound once ─────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpAnBound, _rpAnBindOk;
    private static MethodInfo? _rpAnLoad, _rpAnFs, _rpAnRent, _rpAnTryCastEcs;
    private static PropertyInfo? _rpAnPtr;
    private static Type? _rpAnEcsGo;
    private static Action<uint, object, float>? _rpAnPlay;           // PlayClip(uid, 0, clip, fade, −1, 1, 1, −1, 1)
    private static Action<uint, int, float, float>? _rpAnLayer;      // SetAnimatorLayerData(uid, layer, speed, weight)

    private bool RpAnBind()
    {
        if (_rpAnBound) return _rpAnBindOk;
        _rpAnBound = true;
        try
        {
            var res = StellarInterop.FindType("ECSModel.ECSModelResourceManager") ?? throw new InvalidOperationException("ECSModelResourceManager not found");
            _rpAnEcsGo = StellarInterop.FindType("Panda.ZGame.ECSZModelGameObject") ?? throw new InvalidOperationException("ECSZModelGameObject not found");
            MethodInfo? load = null, play = null, layer = null;
            foreach (var m in res.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                var ps = m.GetParameters();
                if (m.Name == "LoadClip" && ps.Length == 2 && RpAnElem(ps[0].ParameterType).Name == "FixedString128Bytes") load = m;
                else if (m.Name == "PlayClip" && ps.Length == 9 && ps[0].ParameterType == typeof(uint)) play = m;
                else if (m.Name == "SetAnimatorLayerData" && ps.Length == 4 && ps[0].ParameterType == typeof(uint)
                         && ps[1].ParameterType == typeof(int) && ps[2].ParameterType == typeof(float)) layer = m;
            }
            if (load == null || play == null || layer == null) throw new InvalidOperationException($"LoadClip={load != null} PlayClip={play != null} SetAnimatorLayerData={layer != null}");
            var fsT = RpAnElem(load.GetParameters()[0].ParameterType);
            foreach (var m in fsT.GetMethods(BindingFlags.Public | BindingFlags.Static))
                if (m.Name == "op_Implicit" && m.ReturnType == fsT && m.GetParameters() is { Length: 1 } fp && fp[0].ParameterType == typeof(string)) _rpAnFs = m;
            if (_rpAnFs == null) throw new InvalidOperationException("FixedString128Bytes(string) not found");
            // ZCancelSource.Rent(): the pooled source the game's own callers pass; never cancelled by us (null when absent).
            _rpAnRent = RpAnElem(load.GetParameters()[1].ParameterType).GetMethod("Rent", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            _rpAnLoad = load;
            var pp = play.GetParameters();
            var ebp = RpAnElem(pp[2].ParameterType);
            _rpAnPtr = ebp.GetProperty("ptr", BindingFlags.Public | BindingFlags.Instance);
            _rpAnTryCastEcs = typeof(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase).GetMethod("TryCast")!.MakeGenericMethod(_rpAnEcsGo);

            var uid = Expression.Parameter(typeof(uint), "uid");
            var clip = Expression.Parameter(typeof(object), "clip");
            var fade = Expression.Parameter(typeof(float), "fade");
            var playCall = Expression.Call(play, uid, Expression.Constant((ushort)0), Expression.Convert(clip, ebp), fade,
                Expression.Constant(-1f), Expression.Constant(1f), Expression.Constant(1f), Expression.Constant(-1), Expression.Constant(1f));
            _rpAnPlay = Expression.Lambda<Action<uint, object, float>>(playCall, uid, clip, fade).Compile();
            _rpAnLayer = (Action<uint, int, float, float>)Delegate.CreateDelegate(typeof(Action<uint, int, float, float>), layer);
            _rpAnBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] anim clip API unavailable — players slide in idle: {ex.Message}"); }
        return _rpAnBindOk;
    }

    private static Type RpAnElem(Type t) => t.IsByRef ? t.GetElementType()! : t;

    private static object? RpAnCall(object? o, string name) =>
        o == null ? null : StellarInterop.FindMethod(o.GetType(), name, 0)?.Invoke(o, null);

    // ExternalBlobPtr<AnimationClipBlob>.ptr (void*, boxed as a System.Reflection.Pointer) → the blob root.
    private static unsafe IntPtr RpAnRoot(object ebp) =>
        _rpAnPtr?.GetValue(ebp) is { } boxed ? (IntPtr)Pointer.Unbox(boxed) : IntPtr.Zero;

    // AnimationClipBlob.flags@0x38 (0x2 looped, 0x8 root-motion curves), read only past the BlobAssetHeader gate: the
    // header sits right before the root and its ValidationPtr == root (Photo Studio MotionStudio.Engine.ClipBlob.cs).
    private static uint RpAnFlags(IntPtr root, out bool gated)
    {
        gated = false;
        try
        {
            if (Marshal.ReadIntPtr(root - 0x20) != root) return 0;
            gated = true;
            return (uint)Marshal.ReadInt32(root + 0x38);
        }
        catch { gated = false; return 0; }
    }
}
