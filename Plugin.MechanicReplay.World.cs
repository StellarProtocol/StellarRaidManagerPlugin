using System;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — SHOW IN WORLD: the rune-wheel rings as the game's own models, spawned LOCALLY ──────────────────
//
// "Rings (game models)" ON + a Twilight's Edge recording: the three ring models 103401 / 103402 / 103403 (MonsterTable
// ModelID = the monster id; ESimple → a classic ZModelSimple, so the Normal creator — never ECS) are made with
// ZSingleton<Panda.ZGame.ZModelManager>.GenerateModel(modelId, inCutscene false, EModelCreator.Normal, null,
// EModelLod.ELod0, isManualUpdate false) (dump.cs 264409). Nothing goes to the server: a local model, no entity.
// Placement: once Loaded, ONE position write — the recording's arena centre (0, floor 350, 0) maps to the EFFECTIVE anchor
// (RpAnchorEff: "My position" = 12 m ahead of the local player, on their ground height, + 30 m while "Lift above town" is
// on), each ring at its recorded offset from the centre. Rings, rune glyphs (on the rings), player summons and the raid map
// (Map.Move.cs) all place through RpAnchorEff — never _rpAnchor directly.
// Rotation: Quaternion.Euler(0, recordedYaw, 0) — the recorder's yaw IS Unity's: forward = (sin yaw, 0, cos yaw), 0 = +Z,
// clockwise from above (MechanicCalloutTracker.TryGoYaw) — written per frame while playing (Plugin.MechanicReplay.Frame.cs),
// at 10 Hz while paused, each time only when it moved past a small epsilon (RpRingsApply).
// Writes go through the INSTANCE ZModel.SetAttrGoPosition(Vector3) / SetAttrGoRotation(Quaternion) (by value, dump.cs
// 262560 / 262568 — the KB-recommended form, ECS-Animation-Rukhanka.md "Repositioning a photo copy"), bound once into
// typed delegates (no per-frame Invoke / boxing). The static EntityAttrExtensions overloads take `in` structs; the
// ZEntity ones would touch a real entity — neither is used. Nothing is Harmony-patched.
// Visibility: after load, ZModelHelper.SetRenderLayerMaskByRenderType(model, RENDERING_LAYER_MASK_DEFAULT, All) once
// (harmless if already default). If the models still don't draw, the next step is the layer fix (SetAttrGoLayer) from
// ECS-Animation-Rukhanka.md — not applied blind because a wrong layer changes collisions. The collision floor 103404 /
// 103405 is never spawned. Players: summoned as their real characters (Plugin.MechanicReplay.Players.cs, same anchor
// transform). Phantoms: not in v1.
// Every model is recycled (RecycleModelByLua, RecycleModel fallback) on Unload / window close / scene change /
// Developer Mode off / dispose (UnloadReplay → RemoveReplayWorld).
public sealed partial class Plugin
{
    private const float RpAnchorAhead = 12f;
    private const float RpLiftM = 30f;                        // "Lift above town": town buildings stop poking through
    private const long  RpLoadTimeoutMs = 10_000;
    private static readonly int[] RpRingModels = { 103401, 103402, 103403 };

    private sealed class RpModel { public object? Model; public bool Placed, Shown; public float LastYaw = float.NaN; public long Born; }
    private readonly RpModel[] _rpModels = { new(), new(), new() };
    private readonly ReplayEnt?[] _rpRingEnt = new ReplayEnt?[3];
    private Vector3 _rpAnchor;
    private bool _rpHasAnchor, _rpWorldOn;                    // _rpWorldOn = the ring models are wanted / out
    private bool _rpLift = true;                              // SHOW IN WORLD "Lift above town" (session only, like the chips)

    /// <summary>Where the recording's arena centre lands in the world: the anchor, lifted while "Lift above town" is on.
    /// The ONE accessor every placement uses (rings, summons, raid map, camera Overview).</summary>
    private Vector3 RpAnchorEff => _rpLift ? _rpAnchor + new Vector3(0f, RpLiftM, 0f) : _rpAnchor;

    // ── anchor ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void RpPlaceAnchor()
    {
        _rpHasAnchor = false;
        if (!_mechTracker.TryLocalPose(out var p, out float yaw)) { _services.Log.Warning("[MechReplay] no local position — rings not placed"); return; }
        float r = yaw * MathF.PI / 180f;
        _rpAnchor = new Vector3(p.x + MathF.Sin(r) * RpAnchorAhead, p.y, p.z + MathF.Cos(r) * RpAnchorAhead);
        _rpHasAnchor = true;
    }

    // "My position": re-anchor 12 m ahead of where I stand now; placed models move there on the next tick. Locked while the
    // free camera is on (the camera's start pose and leash were taken from this anchor / my position).
    private void RpPlaceHere()
    {
        if (_rp == null || RpCamActive) return;
        RpPlaceAnchor();
        RpAnchorMoved("my position");
    }

    // "Lift above town" chip.
    private void RpSetLift(bool on)
    {
        if (on == _rpLift) return;
        _rpLift = on;
        if (_rp != null) RpAnchorMoved(on ? "lift on" : "lift off");
    }

    // The effective anchor moved: rings re-place on the next tick, summons follow on their next move (the target moved past
    // the move epsilon), the raid map shifts by the difference (Map.Move.cs).
    private void RpAnchorMoved(string why)
    {
        foreach (var m in _rpModels) m.Placed = false;
        ApplyReplayWorld();                                    // spawns them if the first anchor read had failed
        RpMapApplyOffset(why);
    }

    // ── spawn / remove ────────────────────────────────────────────────────────────────────────────────────────────
    private void ApplyReplayWorld()
    {
        bool want = _rp != null && _rp.IsTwilight && _rpRings && _rpHasAnchor && _devMode;
        if (!want) { RemoveReplayWorld(); return; }
        if (!RpBind()) return;
        long now = Environment.TickCount64;
        for (int i = 0; i < 3; i++)
        {
            var m = _rpModels[i];
            if (m.Model != null) continue;
            m.Model = RpGenerate(RpRingModels[i]);
            m.Placed = m.Shown = false; m.LastYaw = float.NaN; m.Born = now;
        }
        _rpWorldOn = true;
        RpSyncFrame();                                         // Frame.cs: per-frame pass if playing
    }

    private void RemoveReplayWorld()
    {
        _rpWorldOn = false;                                    // the frame pass skips the rings from now on
        RpRunesClear();                                       // glyph effects off BEFORE their models are recycled
        foreach (var m in _rpModels)
        {
            if (m.Model != null) RpRecycle(m.Model);
            m.Model = null; m.Placed = m.Shown = false; m.LastYaw = float.NaN;
        }
        Array.Clear(_rpRingEnt); Array.Clear(_rpRingLayout); Array.Clear(_rpRingLit);
    }

    // 10 Hz part (ReplayTick): which recorded ring entity is live now, load timeouts, the one-time placement.
    private void RpWorldTick()
    {
        if (!_rpWorldOn || _rp == null) return;
        int t = (int)_rpT;
        long now = Environment.TickCount64;
        for (int i = 0; i < 3; i++)
        {
            _rpRingEnt[i] = _rp.FindBase(RpRingModels[i], t) ?? _rpRingEnt[i];
            RpRingState(i, _rpRingEnt[i], t);
            var m = _rpModels[i];
            if (m.Model == null || m.Placed) continue;
            bool loaded;
            try { loaded = _rpLoaded!(m.Model); } catch { loaded = false; }
            if (!loaded)
            {
                if (now - m.Born > RpLoadTimeoutMs)
                { _services.Log.Warning($"[MechReplay] ring model {RpRingModels[i]} did not load"); RpRecycle(m.Model); m.Model = null; }
                continue;
            }
            var ring = _rpRingEnt[i] ?? _rp.FindBase(RpRingModels[i], int.MaxValue / 2) ?? FirstOfBase(RpRingModels[i]);
            Vector3 off = Vector3.zero;
            if (ring != null && ring.X.Length > 0)
                off = new Vector3(ring.X[0], ring.Y[0] - MechanicCalloutTracker.TeFloorY, ring.Z[0]);   // centre (0, 350, 0)
            try
            {
                if (!m.Shown) { m.Shown = true; RpShow(m.Model); }          // first placement: visibility pass once
                _rpSetPos!(m.Model, RpAnchorEff + off);
                m.Placed = true;
            }
            catch (Exception ex) { _services.Log.Warning($"[MechReplay] place failed: {ex.Message}"); RpRecycle(m.Model); m.Model = null; }
        }
        RpRunesTick(now);                                      // Runes.cs: glyph effects follow the recorded ring buffs
    }

    private ReplayEnt? FirstOfBase(int baseId)
    {
        var all = _rp?.Of(baseId);
        return all != null && all.Length > 0 ? all[0] : null;
    }

    // ── rune state per ring (drives the glyph effects, Plugin.MechanicReplay.Runes.cs) ─────────────────────────────
    // The bare ring models show NO rune glyphs: in game the glyphs appear only while the mechanic runs, played by the
    // ring entity's buffs (user 2026-12-16). The recording keeps each ring entity's buffs over time (ReplayEnt.Buffs:
    // arrangement 829502 / 03 / 04, lit 829513-15 / 829521-23), and this tick resolves them per ring at the replay time;
    // RpRunesTick then adds / removes the matching game effects on _rpModels[i].Model when the state changed.
    private readonly int[] _rpRingLayout = new int[3], _rpRingLit = new int[3];

    private void RpRingState(int i, ReplayEnt? ring, int t)
    {
        int layout = ring != null && ring.BuffAt(829502, 829504, t, out var a) ? a.Id : 0;
        int lit = ring != null && (ring.BuffAt(829513, 829515, t, out var b) || ring.BuffAt(829521, 829523, t, out b)) ? b.Id : 0;
        if (layout == _rpRingLayout[i] && lit == _rpRingLit[i]) return;
        _rpRingLayout[i] = layout; _rpRingLit[i] = lit;
        if (McDiag.Logs) McDiag.Info($"[MechReplay] ring {i} t={t / 1000}s layout={layout} lit={lit}");
    }

    // Writes each placed ring's recorded yaw (LINEAR — the rings turn at a constant rate) when it moved by ≥ eps degrees.
    // Per frame while playing (Frame.cs), else from the 10 Hz tick (paused / scrubbing).
    private void RpRingsApply(int t, float eps)
    {
        if (!_rpWorldOn) return;
        for (int i = 0; i < 3; i++)
        {
            var m = _rpModels[i];
            var ring = _rpRingEnt[i];
            if (m.Model == null || !m.Placed || ring == null) continue;
            if (!ring.TrySample(t, out _, out _, out _, out float yaw) || float.IsNaN(yaw)) continue;
            if (!float.IsNaN(m.LastYaw) && MathF.Abs(yaw - m.LastYaw) < eps) continue;
            m.LastYaw = yaw;
            _rpSetRot!(m.Model, Quaternion.Euler(0f, yaw, 0f));
        }
    }

    // ── reflection (bound once; GenerateModel / Recycle are cold Invokes, the per-frame writes are delegates) ─────────
    private static bool _rpBound, _rpBindOk;
    private static MethodInfo? _rpMiGenerate, _rpMiRecycleLua, _rpMiRecycle, _rpMiMask;
    private static object[]? _rpGenArgs;                     // [id, false, Normal, null, ELod0, false] — id slot rewritten
    private static object? _rpMaskAll;
    private static uint _rpMaskDefault;
    private static Func<object, bool>? _rpLoaded;
    private static Action<object, Vector3>? _rpSetPos;
    private static Action<object, Quaternion>? _rpSetRot;

    private bool RpBind()
    {
        if (_rpBound) return _rpBindOk;
        _rpBound = true;
        try
        {
            var mgr = StellarInterop.FindType("Panda.ZGame.ZModelManager");
            var model = StellarInterop.FindType("Panda.ZGame.ZModel");
            if (mgr == null || model == null) throw new InvalidOperationException("ZModelManager / ZModel not found");
            foreach (var mi in mgr.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var p = mi.GetParameters();
                if (mi.Name == "GenerateModel" && p.Length == 6 && p[0].ParameterType == typeof(int) && p[1].ParameterType == typeof(bool))
                {
                    _rpMiGenerate = mi;
                    _rpGenArgs = new object?[] { 0, false, Enum.ToObject(p[2].ParameterType, 0), null,
                                                 Enum.ToObject(p[4].ParameterType, 1), false }!;
                }
                else if (mi.Name == "RecycleModelByLua" && p.Length == 1) _rpMiRecycleLua = mi;
                else if (mi.Name == "RecycleModel" && p.Length == 1 && p[0].ParameterType == model) _rpMiRecycle = mi;
            }
            if (_rpMiGenerate == null) throw new InvalidOperationException("GenerateModel(int, bool, …) not found");
            _rpLoaded = BindModelGetter(model, "Loaded");
            _rpSetPos = BindModelCall<Vector3>(model, "SetAttrGoPosition");
            _rpSetRot = BindModelCall<Quaternion>(model, "SetAttrGoRotation");

            var helper = StellarInterop.FindType("Panda.ZGame.ZModelHelper");
            var layers = StellarInterop.FindType("Panda.Utility.ZRenderingLayerUtils");
            foreach (var mi in helper?.GetMethods(BindingFlags.Public | BindingFlags.Static) ?? Array.Empty<MethodInfo>())
                if (mi.Name == "SetRenderLayerMaskByRenderType" && mi.GetParameters().Length == 3) { _rpMiMask = mi; break; }
            object? def = layers?.GetProperty("RENDERING_LAYER_MASK_DEFAULT", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                       ?? layers?.GetField("RENDERING_LAYER_MASK_DEFAULT", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (_rpMiMask != null && def is uint u)
            {
                _rpMaskDefault = u;
                _rpMaskAll = Enum.ToObject(_rpMiMask.GetParameters()[2].ParameterType, 0x3FFFFFFF);   // EModelRenderMask.All
            }
            else _rpMiMask = null;
            _rpBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] world models unavailable: {ex.Message}"); _rpBindOk = false; }
        return _rpBindOk;
    }

    private static Func<object, bool> BindModelGetter(Type model, string prop)
    {
        var o = Expression.Parameter(typeof(object), "o");
        var pi = model.GetProperty(prop, BindingFlags.Public | BindingFlags.Instance)
                 ?? throw new InvalidOperationException($"ZModel.{prop} not found");
        return Expression.Lambda<Func<object, bool>>(Expression.Property(Expression.Convert(o, model), pi), o).Compile();
    }

    private static Action<object, T> BindModelCall<T>(Type model, string name)
    {
        var mi = model.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(T) }, null)
                 ?? throw new InvalidOperationException($"ZModel.{name}({typeof(T).Name}) not found");
        var o = Expression.Parameter(typeof(object), "o");
        var v = Expression.Parameter(typeof(T), "v");
        return Expression.Lambda<Action<object, T>>(Expression.Call(Expression.Convert(o, model), mi, v), o, v).Compile();
    }

    private object? RpGenerate(int modelId)
    {
        try
        {
            var mgr = StellarInterop.GetSingleton(_rpMiGenerate!.DeclaringType!);
            if (mgr == null) return null;
            _rpGenArgs![0] = modelId;
            return _rpMiGenerate.Invoke(mgr, _rpGenArgs);
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechReplay] GenerateModel({modelId}) failed: {ex.InnerException?.Message ?? ex.Message}");
            return null;
        }
    }

    private void RpShow(object model)
    {
        if (_rpMiMask == null) return;
        try { _rpMiMask.Invoke(null, new[] { model, (object)_rpMaskDefault, _rpMaskAll! }); }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] render mask failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    private void RpRecycle(object model)
    {
        try
        {
            var mgr = StellarInterop.GetSingleton(_rpMiGenerate!.DeclaringType!);
            if (mgr == null) return;
            var mi = _rpMiRecycleLua ?? _rpMiRecycle;
            mi?.Invoke(mgr, new[] { model });
        }
        catch (Exception ex)
        {
            try { if (_rpMiRecycle != null && _rpMiRecycleLua != null) _rpMiRecycle.Invoke(StellarInterop.GetSingleton(_rpMiGenerate!.DeclaringType!), new[] { model }); }
            catch { }
            _services.Log.Warning($"[MechReplay] recycle failed: {ex.InnerException?.Message ?? ex.Message}");
        }
    }
}
