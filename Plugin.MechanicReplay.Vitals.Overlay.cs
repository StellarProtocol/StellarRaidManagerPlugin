using System;
using UnityEngine;
using UnityEngine.UI;

namespace Stellar.RaidManager;

// ── Mechanic Replay › HP bars drawn by us: the boss bar at the top (always ours) + the per-character fallback bars ───────
//
// Both live on the Names overlay canvas (Names.Overlay.cs: ScreenSpaceOverlay, no scaler — 1 unit = 1 screen px, no
// raycaster) as plain uGUI Images (no sprite = a solid quad), sized in the window canvas's units × the names' px scale so
// they match the 13 pt names at any resolution / UI scale. Look = the approved prototype (option A): a dark track, green
// fill (red below RpHpRed), white shield right after the HP; the boss: gold name over a 300-unit red bar.
// Per-character bars (only when the game's overhead bar failed, Vitals.Game.cs RpHpFallback) are placed by the names
// per-frame pass right under each name (Names.cs OnRpNamesFrame); widths change only when the value moved > RpHpSendEps,
// position only past 0.5 px, SetActive only on a state change. The boss bar is set from the 10 Hz tick (RpBossTick).
// Destroyed with the canvas (RpNamesRemove → RpBarsForget). No allocation per frame once the pool exists.
public sealed partial class Plugin
{
    private const int   RpBarMax = 24;
    private const float RpBarW = 34f, RpBarH = 4f, RpBarGap = 2f;            // window-canvas units
    private const float RpBossW = 300f, RpBossBarH = 8f, RpBossTop = 64f, RpBossNameH = 20f;
    private static readonly Color RpBarTrack = new(0f, 0f, 0f, 0.6f), RpBarGreen = new(0.373f, 0.827f, 0.553f, 1f),
                                  RpBarRedCol = new(0.878f, 0.337f, 0.357f, 1f), RpBarShield = new(0.91f, 0.933f, 0.941f, 0.85f);

    private readonly GameObject?[] _rpBarGo = new GameObject?[RpBarMax];
    private readonly RectTransform?[] _rpBarRt = new RectTransform?[RpBarMax], _rpBarFill = new RectTransform?[RpBarMax],
                                      _rpBarSh = new RectTransform?[RpBarMax];
    private readonly Image?[] _rpBarImg = new Image?[RpBarMax];
    private readonly bool[] _rpBarOn = new bool[RpBarMax], _rpBarRed = new bool[RpBarMax];
    private readonly float[] _rpBarF = new float[RpBarMax], _rpBarS = new float[RpBarMax];
    private readonly Vector2[] _rpBarAt = new Vector2[RpBarMax];
    private int _rpBarPx;

    private GameObject? _rpBossGo;
    private RectTransform? _rpBossRt, _rpBossFill, _rpBossSh;
    private Text? _rpBossText;
    private bool _rpBossShown;
    private float _rpBossF = -1f, _rpBossS = -1f;
    private string _rpBossName = "";
    private int _rpBossPx;

    private float RpBarScale() => Math.Max(_rpNamePx, RpNameBasePx) / (float)RpNameBasePx;

    // ── per-character fallback bars (Names.cs per-frame pass) ──────────────────────────────────────────────────────
    private void RpBarPlace(int i, Vector2 at, RpHpState s)
    {
        if (_rpBarGo[i] == null && !RpBarMake(i)) return;
        if (_rpBarPx != _rpNamePx) RpBarResize();
        var pos = new Vector2(at.x, at.y - RpBarGap * RpBarScale());
        if (!_rpBarOn[i] || MathF.Abs(pos.x - _rpBarAt[i].x) > RpNameMoveEps || MathF.Abs(pos.y - _rpBarAt[i].y) > RpNameMoveEps)
        { _rpBarRt[i]!.anchoredPosition = pos; _rpBarAt[i] = pos; }
        RpBarSet(_rpBarFill[i]!, _rpBarSh[i]!, s.Frac, s.Sh, ref _rpBarF[i], ref _rpBarS[i]);
        bool red = s.Frac < RpHpRed;
        if (red != _rpBarRed[i]) { _rpBarRed[i] = red; _rpBarImg[i]!.color = red ? RpBarRedCol : RpBarGreen; }
        if (!_rpBarOn[i]) { _rpBarOn[i] = true; _rpBarGo[i]!.SetActive(true); }
    }

    private void RpBarsHideFrom(int from)
    {
        for (int i = from; i < RpBarMax; i++)
            if (_rpBarOn[i]) { _rpBarOn[i] = false; try { _rpBarGo[i]?.SetActive(false); } catch { } }
    }

    // Fill = [0, f], shield = [f, f + s] of the track; written only when a value moved.
    private static void RpBarSet(RectTransform fill, RectTransform sh, float f, float s, ref float lastF, ref float lastS)
    {
        if (MathF.Abs(f - lastF) < RpHpSendEps && MathF.Abs(s - lastS) < RpHpSendEps) return;
        lastF = f; lastS = s;
        fill.anchorMax = new Vector2(f, 1f);
        sh.anchorMin = new Vector2(f, 0f);
        sh.anchorMax = new Vector2(Math.Min(1f, f + s), 1f);
    }

    private bool RpBarMake(int i)
    {
        var canvas = _rpNameCanvas;
        if (canvas == null) return false;
        var go = RpUiRect(canvas.transform, "hp" + i, RpBarTrack, out var rt, out _);
        go.SetActive(false);
        rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);    // top-left: anchoredPosition = (screen x, −screen y)
        rt.pivot = new Vector2(0.5f, 1f);                     // top-centre just under the name
        RpUiRect(go.transform, "f", RpBarGreen, out var fill, out var img);
        RpUiRect(go.transform, "s", RpBarShield, out var sh, out _);
        RpUiStretch(fill, 0f, 0f); RpUiStretch(sh, 0f, 0f);
        _rpBarGo[i] = go; _rpBarRt[i] = rt; _rpBarFill[i] = fill; _rpBarSh[i] = sh; _rpBarImg[i] = img;
        _rpBarOn[i] = false; _rpBarRed[i] = false; _rpBarF[i] = _rpBarS[i] = -1f;
        rt.sizeDelta = new Vector2(RpBarW, RpBarH) * RpBarScale();
        return true;
    }

    private void RpBarResize()
    {
        _rpBarPx = _rpNamePx;
        var size = new Vector2(RpBarW, RpBarH) * RpBarScale();
        for (int i = 0; i < RpBarMax; i++) if (_rpBarRt[i] is { } rt) rt.sizeDelta = size;
    }

    // ── boss bar (10 Hz, Vitals.cs RpBossTick) ────────────────────────────────────────────────────────────────────
    private void RpBossBarShow(string name, float frac, float sh)
    {
        if (_rpBossGo == null && !RpBossMake()) return;
        RpNameApplyScale();                                   // the names' px (cheap when unchanged)
        if (_rpBossPx != _rpNamePx)
        {
            _rpBossPx = _rpNamePx;
            float k = RpBarScale();
            _rpBossRt!.anchoredPosition = new Vector2(0f, -RpBossTop * k);
            _rpBossRt.sizeDelta = new Vector2(RpBossW, RpBossBarH) * k;
            _rpBossText!.fontSize = Math.Max(_rpNamePx, RpNameBasePx);
            _rpBossText.rectTransform.sizeDelta = new Vector2(0f, RpBossNameH * k);
        }
        if (!ReferenceEquals(name, _rpBossName)) { _rpBossName = name; _rpBossText!.text = name; }
        RpBarSet(_rpBossFill!, _rpBossSh!, frac, sh, ref _rpBossF, ref _rpBossS);
        if (!_rpBossShown) { _rpBossShown = true; _rpBossGo!.SetActive(true); }
    }

    private void RpBossBarHide()
    {
        if (!_rpBossShown) return;
        _rpBossShown = false;
        try { _rpBossGo?.SetActive(false); } catch { }
    }

    private bool RpBossMake()
    {
        if (!RpNameEnsureCanvas() || _rpNameCanvas == null) return false;
        var font = RpNameFont();
        if (font == null) return false;
        var go = RpUiRect(_rpNameCanvas.transform, "boss", RpBarTrack, out var rt, out _);
        go.SetActive(false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);  // top-centre of the screen
        rt.pivot = new Vector2(0.5f, 1f);
        RpUiRect(go.transform, "f", RpBarRedCol, out var fill, out _);
        RpUiRect(go.transform, "s", RpBarShield, out var sh, out _);
        RpUiStretch(fill, 0f, 0f); RpUiStretch(sh, 0f, 0f);
        var tgo = new GameObject("name") { layer = go.layer };
        tgo.transform.SetParent(go.transform, false);
        var txt = tgo.AddComponent<Text>();
        txt.font = font; txt.fontStyle = FontStyle.Bold; txt.color = RpNameGold;
        txt.alignment = TextAnchor.LowerCenter;
        txt.horizontalOverflow = HorizontalWrapMode.Overflow; txt.verticalOverflow = VerticalWrapMode.Overflow;
        txt.supportRichText = false; txt.raycastTarget = false;
        tgo.AddComponent<Outline>().effectColor = new Color(0f, 0f, 0f, 0.9f);
        var trt = txt.rectTransform;
        trt.anchorMin = new Vector2(0f, 1f); trt.anchorMax = new Vector2(1f, 1f);   // full width, sitting on the bar
        trt.pivot = new Vector2(0.5f, 0f);
        trt.anchoredPosition = new Vector2(0f, 1f);
        _rpBossGo = go; _rpBossRt = rt; _rpBossFill = fill; _rpBossSh = sh; _rpBossText = txt;
        _rpBossPx = 0; _rpBossF = _rpBossS = -1f; _rpBossName = ""; _rpBossShown = false;
        return true;
    }

    /// <summary>The canvas is being destroyed (Names.Overlay.cs RpNamesRemove): forget every bar object.</summary>
    private void RpBarsForget()
    {
        for (int i = 0; i < RpBarMax; i++)
        {
            _rpBarGo[i] = null; _rpBarRt[i] = _rpBarFill[i] = _rpBarSh[i] = null; _rpBarImg[i] = null;
            _rpBarOn[i] = false;
        }
        _rpBarPx = 0;
        _rpBossGo = null; _rpBossRt = _rpBossFill = _rpBossSh = null; _rpBossText = null; _rpBossShown = false;
    }

    // A child GameObject with a solid Image (no sprite), never a raycast target.
    private static GameObject RpUiRect(Transform parent, string name, Color c, out RectTransform rt, out Image img)
    {
        var go = new GameObject(name);
        go.layer = parent.gameObject.layer;
        go.transform.SetParent(parent, false);
        img = go.AddComponent<Image>();
        img.color = c;
        img.raycastTarget = false;
        rt = img.rectTransform;
        return go;
    }

    // Stretched over [x0, x1] of the parent's width (anchors), full height, no offsets.
    private static void RpUiStretch(RectTransform rt, float x0, float x1)
    {
        rt.anchorMin = new Vector2(x0, 0f); rt.anchorMax = new Vector2(x1, 1f);
        rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
    }
}
