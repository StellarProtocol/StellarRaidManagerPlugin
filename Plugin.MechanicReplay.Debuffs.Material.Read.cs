using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — buff materials: reading a buff's MaterialData + binding the setters (cold, once) ──
//
// Show-data core (Debuffs.Show.cs RpDbBind: ZBattleDataMgr.TryGetShowDataCore(id, EBuff)) → TryGetShowDataList(0,
// EShowDataAssetType.EMaterial = 4) → each item TryCast to Panda.ZGame.MaterialData → .Share = MaterialDataShare (dump.cs
// 1491569) + .BaseShare (ShowDataBaseShare: modelBelongFlags). Every entry is logged once with the route it got. Routes
// per EShowMaterialType (static research 12-20, disassembly of each ZShowInfo's OnShow — see Debuffs.Material.cs head):
// 0 EOutLine → SetAttrModelOutline (Debuffs.Outline.cs), 16 EOutlineShape → outline shape, 4 EChangeMat → EModelMatId,
// 12 EEmission → emission colour. Log only:
// 8 ECharacterGhost (a MOVEMENT after-image: OnUpdate writes the struct attr ModelCharacterGhostData from the per-frame
// position delta — no plain API, and not an aura), 9 EPowerBody (ZMaterialPowerBodyShowInfo has no OnShow — the client
// draws nothing), 10 EDarkShadow (struct attr ModelDarkShadowData only). No EShowMaterialType reads useFresnel /
// fresnelColor in this build, and RenderCompBase.SetFresnelEffect's plain overload is only called from Lua UI.
public sealed partial class Plugin
{
    private const int RpMatOutLine = 0, RpMatChange = 4, RpMatGhost = 8, RpMatPowerBody = 9, RpMatDarkShadow = 10,
                      RpMatEmission = 12, RpMatOutlineShape = 16, RpAttrModelMatId = 1330;

    // ── resolve (cold, once per buff id per session) ───────────────────────────────────────────────────────────────
    private RpDbMatDef? RpDbMatResolve(int buffId)
    {
        RpDbMatDef? def = null;
        try { def = RpDbMatRead(buffId); }
        catch (Exception ex) { _services.Log.Info($"[MechReplay] buff {buffId} material: error {ex.InnerException?.Message ?? ex.Message}"); }
        _rpDbMatDefs[buffId] = def;
        return def;
    }

    private RpDbMatDef? RpDbMatRead(int buffId)
    {
        if (!RpDbBind() || _rpDbTryList == null || _rpDbEEffect == null || _rpMatDataCast == null) return null;
        var mgr = StellarInterop.GetSingleton(_rpDbBdmType!);
        if (mgr == null) return null;
        var args = new object?[] { (long)buffId, _rpDbEBuff, null };
        if (_rpDbTryShow!.Invoke(mgr, args) is not true || args[2] is not { } core) return null;
        var la = new object?[] { 0L, Enum.ToObject(_rpDbEEffect.GetType(), 4), null };   // EShowDataAssetType.EMaterial
        if (_rpDbTryList.Invoke(core, la) is not true || la[2] is not { } items) return null;
        RpDbMatDef? def = null;
        for (int i = 0, n = StellarInterop.Count(items); i < n; i++)
        {
            var md = StellarInterop.Item(items, i) is Il2CppObjectBase o ? _rpMatDataCast.Invoke(o, null) : null;
            var sh = md != null ? _rpMatShare!.GetValue(md) : null;
            if (sh == null) continue;
            var st = sh.GetType();
            object? P(string name) => st.GetProperty(name)?.GetValue(sh);
            var typeObj = P("materialType");
            int type = typeObj != null ? Convert.ToInt32(typeObj) : -1;
            int matId = P("changedMatId") is int mi ? mi : 0;
            int range = P("affectRangeFlag") is int ar ? ar : 0;
            float power = P("power") is float pw ? pw : 0f;
            Color col = P("colour") is Color c ? c : default;
            bool fresnel = P("useFresnel") is true;
            int belong = -1;
            if (_rpMatBaseShare?.GetValue(md) is { } bs && bs.GetType().GetProperty("modelBelongFlags")?.GetValue(bs) is { } bf)
                belong = Convert.ToInt32(bf);
            var sb = new StringBuilder();
            sb.Append($"[MechReplay] buff {buffId} material: type {typeObj}({type}) changedMatId {matId} range {range} belong {belong}")
              .Append(" colour ").Append(RpMatFmt(P("colour"))).Append(" colour2 ").Append(RpMatFmt(P("colour2")))
              .Append(" ghost ").Append(RpMatFmt(P("ghostColor"))).Append(" rim ").Append(RpMatFmt(P("rimColor")))
              .Append(" fresnel ").Append(RpMatFmt(P("fresnelColor"))).Append(" useFresnel ").Append(fresnel)
              .Append(" power ").Append(power).Append(" power2 ").Append(P("power2")).Append(" tex '").Append(P("changeTextureAddr")).Append("' → ");
            def ??= new RpDbMatDef();
            switch (type)
            {
                case RpMatChange when matId > 0 && def.MatId == 0:
                    def.MatId = matId;
                    sb.Append($"applied via ZModel.SetLuaIntAttr(EModelMatId {RpAttrModelMatId}, {matId})");
                    break;
                case RpMatChange when matId <= 0:
                    sb.Append("log only (changedMatId 0)");
                    break;
                case RpMatOutLine when _rpOlSet != null && _rpMatRenderType != null && !def.Ol:
                    // Debuffs.Outline.cs: the game's own EOutLine call (never the shape pass — that was the wrong look).
                    var ol = RpOlBuild(md!, P, out var how);
                    if (ol == null) { sb.Append($"log only (ModelOutlineData: {how})"); break; }
                    def.Ol = true;
                    def.OlRt = _rpMatRenderType(range);
                    def.OlData = ol;
                    def.FlashMs = RpOlFlashMs(buffId);
                    sb.Append($"true EOutLine via EntityAttrExtensions.SetAttrModelOutline(model, mask 0x{def.OlRt:X} (range {range}), in ModelOutlineData {how})")
                      .Append(def.FlashMs > 0 ? $" — FLASH (BuffTable time {def.FlashMs} ms)" : "");
                    break;
                case RpMatOutlineShape when _rpMatShapeSet != null && !def.Shape:
                    def.Shape = true;
                    def.ShapeRt = _rpMatRenderType!(range);
                    def.ShapeCol = new Vector4(col.r, col.g, col.b, col.a);
                    def.ShapeW = power;
                    sb.Append($"aura via EntityAttrExtensions.SetAttrModelOutlineShape(model, renderType 0x{def.ShapeRt:X} (range {range}), colour {RpMatFmt(def.ShapeCol)}, weight = power {power:0.###}) — the game's own call");
                    break;
                case RpMatEmission when _rpMatEmSet != null && belong == 1 && !def.Em:
                    def.Em = true;
                    def.EmCol = col;
                    sb.Append($"aura via EntityAttrExtensions.SetModelEmissionColor(model, {RpMatFmt(col)})");
                    break;
                case RpMatEmission when belong != 1:
                    sb.Append($"log only (BaseShare.modelBelongFlags {belong} ≠ 1 — the game skips it too)");
                    break;
                case RpMatGhost:
                    sb.Append("log only (movement after-image via struct attr ModelCharacterGhostData — no plain API, not an aura)");
                    break;
                case RpMatPowerBody:
                    sb.Append("log only (ZMaterialPowerBodyShowInfo has no OnShow — the game draws nothing for it)");
                    break;
                case RpMatDarkShadow:
                    sb.Append("log only (struct attr ModelDarkShadowData only — no plain API)");
                    break;
                case RpMatOutLine or RpMatOutlineShape or RpMatEmission or RpMatChange:
                    bool unbound = type switch
                    {
                        RpMatEmission => _rpMatEmSet == null,
                        RpMatOutLine => _rpOlSet == null || _rpMatRenderType == null,
                        RpMatOutlineShape => _rpMatShapeSet == null,
                        _ => false,
                    };
                    sb.Append(unbound ? "log only (setter not bound — see the 'aura routes' warning)" : "log only (this channel already set by an earlier entry)");
                    break;
                default:
                    sb.Append("log only (not an aura type)");
                    break;
            }
            if (fresnel) sb.Append(" [useFresnel set — no show type in this build reads it]");
            _services.Log.Info(sb.ToString());
        }
        return def is { MatId: 0, Shape: false, Em: false, Ol: false } ? null : def;
    }

    private static string RpMatFmt(object? v) => v switch
    {
        Color c => $"({c.r:0.###}, {c.g:0.###}, {c.b:0.###}, {c.a:0.###})",
        Vector4 w => $"({w.x:0.###}, {w.y:0.###}, {w.z:0.###}, {w.w:0.###})",
        null => "?",
        _ => v.ToString() ?? "?",
    };

    // ── reflection (bound once) ────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpMatBound, _rpMatBindOk;
    private static Type? _rpMatModelT;
    private static MethodInfo? _rpMatModelCast, _rpMatDataCast;
    private static PropertyInfo? _rpMatShare, _rpMatBaseShare;
    private static Action<object, int>? _rpMatSet;                    // model.SetLuaIntAttr(EAttrModelType.EModelMatId, id)
    private static Action<object, uint, Vector4, float>? _rpMatShapeSet;   // EntityAttrExtensions.SetAttrModelOutlineShape(m, rt, col, w)
    private static Action<object, uint>? _rpMatShapeOff;              // EntityAttrExtensions.SetAttrModelOutlineShape(m, rt) = close
    private static Action<object, Color>? _rpMatEmSet;                // EntityAttrExtensions.SetModelEmissionColor(m, c)
    private static Func<object, Color>? _rpMatEmGet;                  // EntityAttrExtensions.GetModelEmissionColor(m)
    private static Func<int, uint>? _rpMatRenderType;                 // ZEntityHelper.GetRenderTypeByFlag(affectRangeFlag)

    private bool RpDbMatBind()
    {
        if (_rpMatBound) return _rpMatBindOk;
        _rpMatBound = true;
        try
        {
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
            _rpMatModelT = StellarInterop.FindType("Panda.ZGame.ZModel") ?? throw new InvalidOperationException("ZModel not found");
            var eam = StellarInterop.FindType("Panda.ZGame.EAttrModelType") ?? throw new InvalidOperationException("EAttrModelType not found");
            var set = _rpMatModelT.GetMethod("SetLuaIntAttr", I, null, new[] { eam, typeof(int) }, null)
                      ?? throw new InvalidOperationException("ZModel.SetLuaIntAttr(EAttrModelType, int) not found");
            var mdT = StellarInterop.FindType("Panda.ZGame.MaterialData") ?? throw new InvalidOperationException("MaterialData not found");
            _rpMatShare = mdT.GetProperty("Share", I) ?? throw new InvalidOperationException("MaterialData.Share not found");
            _rpMatBaseShare = mdT.GetProperty("BaseShare", I);           // inherited from ShowDataBase; only gates EEmission
            var tryCast = typeof(Il2CppObjectBase).GetMethod("TryCast", I)!;
            _rpMatDataCast = tryCast.MakeGenericMethod(mdT);
            _rpMatModelCast = tryCast.MakeGenericMethod(_rpMatModelT);
            var o = Expression.Parameter(typeof(object), "o");
            var v = Expression.Parameter(typeof(int), "v");
            _rpMatSet = Expression.Lambda<Action<object, int>>(Expression.Call(Expression.Convert(o, _rpMatModelT), set,
                Expression.Constant(Enum.ToObject(eam, RpAttrModelMatId), eam), v), o, v).Compile();
            _rpMatBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] buff materials unavailable: {ex.Message}"); _rpMatBindOk = false; }
        if (_rpMatBindOk) RpDbMatBindAura();
        return _rpMatBindOk;
    }

    /// <summary>The outline / emission setters — optional: a miss only turns those routes into "log only".</summary>
    private void RpDbMatBindAura()
    {
        const BindingFlags S = BindingFlags.Public | BindingFlags.Static;
        var zm = _rpMatModelT!;
        try
        {
            var ext = StellarInterop.FindType("Panda.ZGame.EntityAttrExtensions") ?? throw new InvalidOperationException("EntityAttrExtensions not found");
            var helper = StellarInterop.FindType("Panda.ZGame.ZEntityHelper") ?? throw new InvalidOperationException("ZEntityHelper not found");
            var rt = helper.GetMethod("GetRenderTypeByFlag", S, null, new[] { typeof(int) }, null)
                     ?? throw new InvalidOperationException("ZEntityHelper.GetRenderTypeByFlag(int) not found");
            var f = Expression.Parameter(typeof(int), "f");
            _rpMatRenderType = Expression.Lambda<Func<int, uint>>(Expression.Call(rt, f), f).Compile();
            RpOlBind(ext, zm);                                         // Debuffs.Outline.cs: the true EOutLine call (own try)
            // Exact plain-parameter overloads only (the ZEntity overloads are skipped).
            var shapeOn = ext.GetMethod("SetAttrModelOutlineShape", S, null, new[] { zm, typeof(uint), typeof(Vector4), typeof(float) }, null)
                          ?? throw new InvalidOperationException("SetAttrModelOutlineShape(ZModel, uint, Vector4, float) not found");
            var shapeOff = ext.GetMethod("SetAttrModelOutlineShape", S, null, new[] { zm, typeof(uint) }, null)
                           ?? throw new InvalidOperationException("SetAttrModelOutlineShape(ZModel, uint) not found");
            var o = Expression.Parameter(typeof(object), "o");
            var m = Expression.Convert(o, zm);
            var u = Expression.Parameter(typeof(uint), "u");
            var c4 = Expression.Parameter(typeof(Vector4), "c");
            var w = Expression.Parameter(typeof(float), "w");
            _rpMatShapeOff = Expression.Lambda<Action<object, uint>>(Expression.Call(shapeOff, m, u), o, u).Compile();
            _rpMatShapeSet = Expression.Lambda<Action<object, uint, Vector4, float>>(Expression.Call(shapeOn, m, u, c4, w), o, u, c4, w).Compile();
            var emSet = ext.GetMethod("SetModelEmissionColor", S, null, new[] { zm, typeof(Color) }, null)
                        ?? throw new InvalidOperationException("SetModelEmissionColor(ZModel, Color) not found");
            var emGet = ext.GetMethod("GetModelEmissionColor", S, null, new[] { zm }, null)
                        ?? throw new InvalidOperationException("GetModelEmissionColor(ZModel) not found");
            var c = Expression.Parameter(typeof(Color), "c");
            _rpMatEmSet = Expression.Lambda<Action<object, Color>>(Expression.Call(emSet, m, c), o, c).Compile();
            _rpMatEmGet = Expression.Lambda<Func<object, Color>>(Expression.Call(emGet, m), o).Compile();
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] buff materials: aura routes partly unavailable ({ex.Message}) — those types log only"); }
    }
}
