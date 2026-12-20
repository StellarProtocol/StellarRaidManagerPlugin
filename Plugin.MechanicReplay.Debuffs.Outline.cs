using System;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — buff OUTLINE (EOutLine, type 0) on the replay models: the game's own call ──────────────────────
//
// User 12-20: the Phantom aura "is not like this" + players wrongly had auras. Two causes, both fixed here:
//  1. ca499c3 drew EOutLine through SetAttrModelOutlineShape — a SEPARATE silhouette stroke pass (the photo-mode party
//     highlight), not the EOutLine glow. The game's EOutLine (ZMaterialOutLineShowInfo.OnUpdate, Mechanic-Callouts.md
//     "buff AURA") calls EntityAttrExtensions.SetAttrModelOutline(ZModel, renderMask, in ModelOutlineData, index = −1,
//     onlyUpdatePower = false) → int index (dump.cs 206916; ModelOutlineComponent's ZMixItem stack), and stops with
//     SetAttrModelOutlineRemove(ZModel, renderMask, index) (206920). We now call exactly that. CALLING a method with an
//     `in` struct parameter is fine (only Harmony-PATCHING one crashes): Il2CppInterop exposes it as `ModelOutlineData&`,
//     so the compiled delegate passes a local by ref. ModelOutlineData (260632) is a plain blittable value type (fields
//     IsMix, Power, Power2, Power3, Color, Color2, FresnelMode, FresnelWidth, Weight, IsInit — checked in the interop
//     assembly). Template per buff, built once: the game's ctor(MaterialData, power, infoUuid 0) when callable, else the
//     fields filled from MaterialDataShare (IsInit = true). A miss of either call → EOutLine is LOG ONLY (never the shape
//     pass again). EOutlineShape (16) stays on the shape pass (that one IS the game's call for it).
//  2. Short hit buffs (e.g. 2203624 "lightning chain hit", BuffTable DestroyParam [[0, 1.0]] = 1 s — buff_vm.lua reads
//     DestroyParam[1][2] as the buff time) were held as a constant outline for the whole recorded window. The game plays an
//     outline with power × powerCurve(progress) — on a 1 s buff that is a flash. Rule (explicit, Rule 12): a buff whose
//     BuffTable time OR recorded window is ≤ RpOlFlashMaxMs plays as a FLASH — full power at its start, Power faded
//     linearly to 0 over that window (onlyUpdatePower = true writes at the 10 Hz tick), then removed. Never held.
// Performance (§7): template + flash time resolved once per buff id (cold); a write = one compiled delegate call on an
// unboxed struct local (no allocation), ≤ RpDbMatPerTick writes a tick shared with the other channels.
public sealed partial class Plugin
{
    private const int RpOlFlashMaxMs = 1500;
    private static readonly RpTable RpTblBuff = new("Bokura.BuffTableBase");

    // ── resolve (cold, once per buff id — from Debuffs.Material.Read.cs) ────────────────────────────────────────────
    /// <summary>The boxed ModelOutlineData for one EOutLine MaterialData (null = unavailable; <paramref name="how"/> says why).</summary>
    private object? RpOlBuild(object md, Func<string, object?> share, out string how)
    {
        if (_rpOlSet == null || _rpOlDataT == null) { how = "SetAttrModelOutline not bound"; return null; }
        float power = share("power") is float pw ? pw : 0f;
        object? data = null;
        how = "";
        if (_rpOlCtor != null)
        {
            try { data = _rpOlCtor.Invoke(new object[] { md, power, 0L }); how = "ctor(MaterialData)"; }
            catch (Exception ex) { how = $"ctor failed ({ex.InnerException?.Message ?? ex.Message}) → "; data = null; }
            // A ctor that left the colour empty while the data has one → the fields are trusted instead.
            if (data != null && RpOlGet(data, "Color") is Color c0 && c0 == default && share("colour") is Color sc && sc != default)
            { how = "ctor gave no colour → "; data = null; }
        }
        if (data == null)
        {
            data = Activator.CreateInstance(_rpOlDataT)!;
            RpOlPut(data, "IsMix", share("isMix") is true);
            RpOlPut(data, "Power", power);
            RpOlPut(data, "Power2", share("power2") is float p2 ? p2 : 0f);
            RpOlPut(data, "Power3", share("power3") is float p3 ? p3 : 0f);
            RpOlPut(data, "Color", share("colour") is Color c1 ? c1 : default);
            RpOlPut(data, "Color2", share("colour2") is Color c2 ? c2 : default);
            RpOlPut(data, "FresnelMode", share("fresnelMode") is float fm ? fm : 0f);
            RpOlPut(data, "FresnelWidth", share("fresnelWidth") is float fw ? fw : 0f);
            RpOlPut(data, "Weight", share("weight") is int w ? w : 0);
            RpOlPut(data, "IsInit", true);
            how += "fields from MaterialDataShare";
        }
        how += $" = {{IsMix {RpOlGet(data, "IsMix")}, Power {RpOlGet(data, "Power")}, Power2 {RpOlGet(data, "Power2")}, Power3 {RpOlGet(data, "Power3")}, " +
               $"Color {RpMatFmt(RpOlGet(data, "Color"))}, Color2 {RpMatFmt(RpOlGet(data, "Color2"))}, Fresnel {RpOlGet(data, "FresnelMode")}/{RpOlGet(data, "FresnelWidth")}, " +
               $"Weight {RpOlGet(data, "Weight")}, IsInit {RpOlGet(data, "IsInit")}}}";
        return data;
    }

    private static object? RpOlGet(object box, string f) => _rpOlDataT!.GetField(f)?.GetValue(box);
    private static void RpOlPut(object box, string f, object v) => _rpOlDataT!.GetField(f)?.SetValue(box, v);   // mutates the box

    /// <summary>BuffTable time in ms when it is a short buff (≤ RpOlFlashMaxMs), else 0. DestroyParam[0][1] seconds
    /// (buff_vm.lua: <c>DestroyParam[1][2]</c>); empty = lasts until removed (e.g. the Phantom spawn buff 829402).</summary>
    private static int RpOlFlashMs(int buffId)
    {
        try
        {
            if (RpTblBuff.Row(buffId) is not { } row || row.GetType().GetProperty("DestroyParam")?.GetValue(row) is not { } tbl) return 0;
            var len = RpSkEffMethod(tbl.GetType(), "get_Length", Type.EmptyTypes);
            var item = RpSkEffMethod(tbl.GetType(), "get_Item", new[] { typeof(int) });
            if (len?.Invoke(tbl, null) is not int n || n < 1 || item?.Invoke(tbl, new object[] { 0 }) is not { } r0) return 0;
            var len0 = RpSkEffMethod(r0.GetType(), "get_Length", Type.EmptyTypes);
            var at0 = RpSkEffMethod(r0.GetType(), "get_Item", new[] { typeof(int) });
            if (len0?.Invoke(r0, null) is not int m || m < 2 || at0?.Invoke(r0, new object[] { 1 }) is not float sec || sec <= 0f) return 0;
            int ms = (int)(sec * 1000f);
            return ms <= RpOlFlashMaxMs ? ms : 0;
        }
        catch { return 0; }
    }

    // ── writes (Debuffs.Material.cs RpDbMatWrite / RpDbMatTick) ─────────────────────────────────────────────────────
    /// <summary>Apply / update / remove the true outline on one model. <paramref name="scale"/> multiplies Power (flash).</summary>
    private int RpOlApply(object model, RpDbMatDef d, float scale, int index, bool onlyPower)
        => _rpOlSet!(model, d.OlRt, d.OlData!, scale, index, onlyPower);

    private static void RpOlRemove(object model, RpDbMatDef d, int index)
    {
        if (index >= 0) _rpOlRemove!(model, d.OlRt, index);
    }

    /// <summary>Flash power scale at replay time <paramref name="t"/>: 1 at the start → 0 at the end (linear).</summary>
    private static float RpOlScale(in RpDbMatLive e, int t)
        => e.OlLen <= 0 ? 1f : Math.Clamp(1f - (t - e.OlFrom) / (float)e.OlLen, 0f, 1f);

    /// <summary>A flash in progress: Power only (onlyUpdatePower = true on the game's index). False = the model is gone.</summary>
    private bool RpOlFade(ref RpDbMatLive e, int t)
    {
        var model = RpDbMatAsModel(e.Model!);
        if (model == null || !_rpDbMatDefs.TryGetValue(e.OlApplied, out var d) || d == null || e.OlIdx < 0) return model != null;
        float k = RpOlScale(e, t);
        try
        {
            int idx = RpOlApply(model, d, k, e.OlIdx, true);
            if (idx >= 0) e.OlIdx = idx;
            e.OlK = k;
        }
        catch (Exception ex)
        {
            if (_rpDbMatSetFailLogged.Add(RpChOl)) _services.Log.Warning($"[MechReplay] outline flash: power update failed: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
        return true;
    }

    private bool _rpOlFirstLogged;
    private readonly System.Collections.Generic.HashSet<int> _rpOlFlashLogged = new();

    private void RpOlFirstLog(in RpDbMatLive e, int buff)
    {
        if (!_rpOlFirstLogged)
        {
            _rpOlFirstLogged = true;
            _services.Log.Info($"[MechReplay] outline: true EOutLine via SetAttrModelOutline (idx {e.OlIdx}) on {RpDbWhoName(e.Rec)}" +
                               (e.OlIdx < 0 ? " — NEGATIVE index: the model may lack the outline component" : ""));
        }
        if (e.OlLen > 0 && _rpOlFlashLogged.Add(buff))
            _services.Log.Info($"[MechReplay] outline flash: buff {buff} {e.OlLen}ms (Power faded to 0, then removed) on {RpDbWhoName(e.Rec)}");
    }

    // ── reflection (bound once, from RpDbMatBindAura) ───────────────────────────────────────────────────────────────
    private static Type? _rpOlDataT;
    private static ConstructorInfo? _rpOlCtor;
    // (model, mask, boxed ModelOutlineData, power scale, index, onlyUpdatePower) → index
    private static Func<object, uint, object, float, int, bool, int>? _rpOlSet;
    private static Action<object, uint, int>? _rpOlRemove;

    private void RpOlBind(Type ext, Type zm)
    {
        try
        {
            const BindingFlags S = BindingFlags.Public | BindingFlags.Static;
            MethodInfo? set = null;
            foreach (var mi in ext.GetMethods(S))
                if (mi.Name == "SetAttrModelOutline" && mi.GetParameters() is { Length: 5 } ps && ps[0].ParameterType == zm
                    && ps[1].ParameterType == typeof(uint) && ps[2].ParameterType.IsByRef && ps[3].ParameterType == typeof(int))
                { set = mi; break; }
            if (set == null) throw new InvalidOperationException("SetAttrModelOutline(ZModel, uint, in ModelOutlineData, int, bool) not found");
            var rem = ext.GetMethod("SetAttrModelOutlineRemove", S, null, new[] { zm, typeof(uint), typeof(int) }, null)
                      ?? throw new InvalidOperationException("SetAttrModelOutlineRemove(ZModel, uint, int) not found");
            var dt = set.GetParameters()[2].ParameterType.GetElementType()!;
            if (!dt.IsValueType || dt.GetField("Power") == null) throw new InvalidOperationException($"{dt.FullName} is not the blittable struct expected");
            var mdT = StellarInterop.FindType("Panda.ZGame.MaterialData");
            _rpOlCtor = mdT != null ? dt.GetConstructor(new[] { mdT, typeof(float), typeof(long) }) : null;

            var o = Expression.Parameter(typeof(object), "o");
            var u = Expression.Parameter(typeof(uint), "u");
            var box = Expression.Parameter(typeof(object), "b");
            var k = Expression.Parameter(typeof(float), "k");
            var idx = Expression.Parameter(typeof(int), "i");
            var only = Expression.Parameter(typeof(bool), "p");
            var d = Expression.Variable(dt, "d");
            var pw = Expression.Field(d, "Power");
            _rpOlSet = Expression.Lambda<Func<object, uint, object, float, int, bool, int>>(Expression.Block(new[] { d },
                Expression.Assign(d, Expression.Unbox(box, dt)),                 // a copy: the template stays untouched
                Expression.Assign(pw, Expression.Multiply(pw, k)),
                Expression.Call(set, Expression.Convert(o, zm), u, d, idx, only)), o, u, box, k, idx, only).Compile();
            _rpOlRemove = Expression.Lambda<Action<object, uint, int>>(Expression.Call(rem, Expression.Convert(o, zm), u, idx), o, u, idx).Compile();
            _rpOlDataT = dt;
            _services.Log.Info($"[MechReplay] buff materials: true EOutLine route bound (SetAttrModelOutline, {dt.Name} by ref, " +
                               $"ctor(MaterialData) {(_rpOlCtor != null ? "available" : "missing — fields filled")})");
        }
        catch (Exception ex)
        {
            _rpOlSet = null; _rpOlRemove = null; _rpOlDataT = null;
            _services.Log.Warning($"[MechReplay] buff materials: SetAttrModelOutline unavailable ({ex.Message}) — EOutLine buffs log only");
        }
    }
}
