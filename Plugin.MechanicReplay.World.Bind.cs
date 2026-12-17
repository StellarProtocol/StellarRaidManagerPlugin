using System;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — local world models: reflection binding + the cold GenerateModel / show / recycle calls ─────────
// Split from Plugin.MechanicReplay.World.cs (500-LoC cap). Shared by every locally spawned model of the replay (the
// mechanic objects in World.cs and the boss / adds in Actors.cs). Bound once into typed delegates — the per-frame
// position / rotation writes never Invoke or box.
public sealed partial class Plugin
{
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
        RpKeepForget(model);                                   // Map.Town.Keep.cs: Hide town layers back BEFORE it is pooled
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
