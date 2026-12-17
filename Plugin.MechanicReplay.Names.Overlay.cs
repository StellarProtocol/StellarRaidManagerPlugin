using System;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.UI;

namespace Stellar.RaidManager;

// ── Mechanic Replay — Names overlay: our own screen-space canvas + pooled labels + the per-frame hook ─────────────────
//
// The pattern of MinimalNameplate's ClassIconOverlay (legacy uGUI build, StellarExperimentLegacy/ClassIconOverlay.cs):
//  • one ScreenSpaceOverlay Canvas on a DontDestroyOnLoad + HideAndDontSave GameObject, NO CanvasScaler (1 unit = 1 screen
//    px, so a projected point is the anchoredPosition) and NO GraphicRaycaster (never takes a click);
//  • sortingOrder RpNameSorting: above the game's UI, below every Stellar canvas (HUD 32750, windows 32755, the lowest
//    framework one is 32749) — our windows and menus stay on top of the names;
//  • labels = Text + Outline, AddComponent'ed (AddComponent hands back typed wrappers; a cast of go.transform fails), no
//    layout group / ContentSizeFitter: Overflow + LowerCenter alignment, so a name of any length needs no sizing;
//  • font: an OS dynamic font with a fallback chain (the framework's OverlayFontFamilies + the Windows CJK / Thai faces),
//    made once and never destroyed (a shared OS binding — WindowThemeAssets explains why);
//  • driven from Canvas.willRenderCanvases — the uGUI commit point, after the game (and the free camera) moved the camera
//    this frame, so labels never trail a frame behind. Deduped per frame; IFramework.Update is the fallback if the hook
//    can't be installed.
// Thai names: legacy Text has no Thai shaping (the framework routes Thai to a TMP twin) — marks may overlap. Dev tool; OK.
public sealed partial class Plugin
{
    private const int RpNameSorting = 32740, RpNameBasePx = 13;
    private static readonly string[] RpNameFonts =
    {
        "Noto Sans", "NotoSans", "Noto Sans CJK JP", "Noto Sans CJK SC", "Noto Sans Thai", "Noto Sans Thai UI",
        "DejaVu Sans", "Liberation Sans", "Arial",           // Latin first — a CJK face must never supply Latin glyphs
        "Yu Gothic UI", "Microsoft YaHei UI", "Leelawadee UI", "Noto Sans CJK KR", "Malgun Gothic",
    };
    private static Font? _rpNameFont;

    private GameObject? _rpNameCanvas;
    private readonly GameObject?[] _rpNameGo = new GameObject?[RpNameMax];
    private readonly RectTransform?[] _rpNameRt = new RectTransform?[RpNameMax];   // cached: .rectTransform = new wrapper per read
    private readonly Text?[] _rpNameTx = new Text?[RpNameMax];
    private Canvas.WillRenderCanvases? _rpNameHook;          // made once, added / removed with the subscription
    private bool _rpNameHooked, _rpNameOnUpdate;
    private int _rpNamePx;                                   // font px the labels have now (0 = not set)

    private void RpNameDriverOn()
    {
        if (!RpNameEnsureCanvas()) { _rpNames = false; _rpNamesSub = false; return; }
        try
        {
            _rpNameHook ??= DelegateSupport.ConvertDelegate<Canvas.WillRenderCanvases>(new Action(OnRpNamesWillRender));
            Canvas.willRenderCanvases += _rpNameHook;
            _rpNameHooked = true;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechReplay] names: willRenderCanvases hook failed ({ex.Message}) — using IFramework.Update");
            _services.Framework.Update += OnRpNamesUpdate; _rpNameOnUpdate = true;
        }
    }

    private void RpNameDriverOff()
    {
        if (_rpNameHooked) { _rpNameHooked = false; try { Canvas.willRenderCanvases -= _rpNameHook; } catch { } }
        if (_rpNameOnUpdate) { _rpNameOnUpdate = false; _services.Framework.Update -= OnRpNamesUpdate; }
    }

    // Called by native code: nothing may escape (OnRpNamesFrame already catches; this guards its own catch path).
    private void OnRpNamesWillRender() { try { OnRpNamesFrame(); } catch { } }
    private void OnRpNamesUpdate(float dt) => OnRpNamesFrame();

    private bool RpNameEnsureCanvas()
    {
        if (_rpNameCanvas != null) return true;
        try
        {
            var go = new GameObject("StellarRaidManagerReplayNames") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.layer = 5;                                    // UI (irrelevant to an overlay canvas; tidy in the hierarchy)
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = RpNameSorting;
            _rpNameCanvas = go;
            _rpNamePx = 0;
            return true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] names: overlay canvas failed ({ex.Message}) — Names off"); return false; }
    }

    // Slot i's Text, made on first use (inactive; RpNamePlace activates it). Null = no canvas / no font.
    private Text? RpNameLabel(int i)
    {
        if (_rpNameTx[i] is { } t) return t;
        var canvas = _rpNameCanvas;
        var font = RpNameFont();
        if (canvas == null || font == null) return null;
        var go = new GameObject("name" + i);
        go.layer = canvas.layer;
        go.transform.SetParent(canvas.transform, false);
        go.SetActive(false);
        var txt = go.AddComponent<Text>();
        txt.font = font;
        txt.fontStyle = FontStyle.Bold;
        txt.fontSize = Math.Max(_rpNamePx, RpNameBasePx);
        txt.alignment = TextAnchor.LowerCenter;
        txt.horizontalOverflow = HorizontalWrapMode.Overflow;
        txt.verticalOverflow = VerticalWrapMode.Overflow;
        txt.supportRichText = false;                         // player names are data: a "<" must not open a tag
        txt.raycastTarget = false;
        txt.color = RpNameWhite;                             // matches _rpNameCol[i] = RpNameColWhite
        var outline = go.AddComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.9f);
        outline.effectDistance = RpNameOutline(Math.Max(_rpNamePx, RpNameBasePx));
        var rt = txt.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);    // top-left: anchoredPosition = (screen x, −screen y)
        rt.pivot = new Vector2(0.5f, 0f);                    // bottom-centre on the head point
        rt.sizeDelta = new Vector2(400f, 40f);
        rt.anchoredPosition = Vector2.zero;
        _rpNameGo[i] = go; _rpNameRt[i] = rt; _rpNameTx[i] = txt;
        _rpNameText[i] = ""; _rpNameCol[i] = RpNameColWhite; _rpNameOn[i] = false;
        return txt;
    }

    // 13 pt in the framework window canvas's units (the old window labels' size): px per unit = ScreenHeight / CanvasHeight.
    // Re-applied only when the resolution / UI scale changes — two float reads a frame otherwise.
    private void RpNameApplyScale()
    {
        var fw = _services.Framework;
        float ch = fw.CanvasHeight;
        int px = ch > 0f && fw.ScreenHeight > 0 ? Math.Max(8, (int)MathF.Round(RpNameBasePx * fw.ScreenHeight / ch)) : RpNameBasePx;
        if (px == _rpNamePx) return;
        _rpNamePx = px;
        var d = RpNameOutline(px);
        for (int i = 0; i < RpNameMax; i++)
        {
            if (_rpNameTx[i] is not { } t) continue;
            t.fontSize = px;
            var o = _rpNameGo[i]!.GetComponent<Outline>();
            if (o != null) o.effectDistance = d;
        }
    }

    private static Vector2 RpNameOutline(int px) { float d = Math.Max(1f, MathF.Round(px / 13f)); return new Vector2(d, -d); }

    private Font? RpNameFont()
    {
        if (_rpNameFont != null) return _rpNameFont;
        try
        {
            _rpNameFont = Font.CreateDynamicFontFromOSFont(RpNameFonts, 32);
            if (_rpNameFont == null) _rpNameFont = Font.CreateDynamicFontFromOSFont("Arial", 32);
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] names: no OS font ({ex.Message})"); _rpNameFont = null; }
        return _rpNameFont;
    }

    // Replay window removed (and so on Developer Mode off / plugin unload): hook off, canvas + labels destroyed.
    private void RpNamesRemove()
    {
        _rpNamesSub = false;
        RpNameDriverOff();
        if (_rpNameCanvas != null) { try { UnityEngine.Object.Destroy(_rpNameCanvas); } catch { } _rpNameCanvas = null; }
        for (int i = 0; i < RpNameMax; i++)
        {
            _rpNameGo[i] = null; _rpNameRt[i] = null; _rpNameTx[i] = null;
            _rpNameText[i] = ""; _rpNameCol[i] = RpNameColWhite; _rpNameOn[i] = false;
        }
        _rpNamePx = 0;
        RpBarsForget();                                      // Vitals.Overlay.cs: HP bars + boss bar lived on this canvas
    }
}
