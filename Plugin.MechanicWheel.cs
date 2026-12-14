using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Twilight's Edge "Rune Wheel" close-up panel (approved prototype raidmanager-twilights-edge-p1.html §5): a card with the
// caption "RUNE WHEEL · TARGET RUNE n", the dial (Mechanics/MechanicWheelPainter.cs, a plugin-owned texture like the
// minimap) and one row per ring, outer → middle → inner:
//   name | error vs the solved relation (amber > 5°, green ≤ 5°, inner = "ref") | "N on" (players in its zone, blue)
//   | observed turn icon + CW / CCW / stopped | "~3.7s to align" (amber "wrong way · ~30s" when it turns away).
// Part of the MINIMAP feature: exists while the map toggle is on, renders only while a wheel is live (or in the layout
// editor, with a sample), follows "Minimap size" (re-registered with the map, same id → saved position kept).
// HUD category, Borderless, EditModeDragOnly, Passive — like the map. No BringToFront (CLAUDE.md rule 5).
// Per-refresh cost: every text reads arrays rebuilt only when the tracker's Wheel.Version (≤ 5 Hz) or the language
// changes; the dial repaints on the same trigger.
public sealed partial class Plugin
{
    private const float WheelBaseDial = 210f, WheelBaseW = 290f;
    private IWindowControl? _mechWheelWindow;
    private MechanicWheelPainter? _mechWheelPainter;
    private readonly object?[] _wheelIcon = new object?[4];
    private MinimapRaster?[] _wheelIconRaster = new MinimapRaster?[4];
    private int _wheelIconPx;

    private void RegisterMechWheelHud()
    {
        float f = _mechMapScale;
        int dial = (int)MathF.Round(WheelBaseDial * f);
        _mechWheelPainter?.Dispose();
        _mechWheelPainter = new MechanicWheelPainter(dial);
        _wheelStateVer = int.MinValue;
        BuildWheelIcons((int)MathF.Round(16f * f));
        float w = MathF.Round(WheelBaseW * f);
        int font = (int)MathF.Round(12f * f), cap = (int)MathF.Round(10f * f);
        HudElement T(Func<string> text, Func<ColorRgba?> col, float width, TextAlign align = TextAlign.Left) =>
            new TextElement(text, Color: col, Width: width, Align: align, NoWrap: true, FontSize: font)
            { Bold = true, Ellipsize = true, Height = MathF.Round(22f * f) };

        var rows = new HudElement[3];
        for (int k = 0; k < 3; k++)
        {
            int ring = 2 - k;   // outer, middle, inner
            rows[k] = new RowElement(new HudElement[]
            {
                new CellElement(T(() => WheelText(ring, 0), () => Hud.HudText, MathF.Round(50f * f)), Width: MathF.Round(50f * f)),
                new CellElement(T(() => WheelText(ring, 1), () => WheelErrColor(ring), MathF.Round(40f * f), TextAlign.Right), Width: MathF.Round(40f * f)),
                new CellElement(T(() => WheelText(ring, 2), () => MechNameBlue, MathF.Round(40f * f)), Width: MathF.Round(40f * f)),
                new CellElement(new GameTextureElement(() => WheelIcon(ring), _wheelIconPx, _wheelIconPx), Width: _wheelIconPx),
                new CellElement(T(() => WheelText(ring, 3), () => Hud.HudText, MathF.Round(58f * f)), Width: MathF.Round(58f * f)),
                new CellElement(T(() => WheelText(ring, 4), () => WheelTimeColor(ring), 0f, TextAlign.Right), Weight: 1f),
            }, Gap: MathF.Round(6f * f));
        }
        var card = new BubbleElement(new ColumnElement(new HudElement[]
        {
            new TextElement(WheelCaption, Color: () => Hud.HudText, NoWrap: true, FontSize: cap)
                { Bold = true, Ellipsize = true, Height = MathF.Round(cap * 1.5f) },
            new RowElement(new HudElement[] { new GameTextureElement(WheelDial, dial, dial) }, Justify: RowJustify.Center),
            new ColumnElement(rows, Gap: 0.01f),
        }, Gap: MathF.Round(4f * f)))
        {
            FillColorFn = () => MechCardFill(0.78f),
            CornerRadius = MathF.Round(10f * f), PaddingX = MathF.Round(8f * f), PaddingY = MathF.Round(6f * f), MaxWidth = w,
        };
        _mechWheelWindow = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          "raidmanager.mech.wheel",
                Title:       _loc.T("rm.mech.hud.wheel"),
                // Constant 1440p-calibrated rect, under the minimap's default spot.
                DefaultRect: new WindowRect(540f, 760f, w + 4f, 0f),
                Category:    WindowCategory.HUD,
                Style:       WindowPanelStyle.Borderless)
            {
                Draggable = true, EditModeDragOnly = true, Closable = false, StartVisible = false, Passive = true,
                ShouldRender = () => _mechMapEnabled && MechInWorld
                                  && (_services.ClientState.UiState & GameUIState.Blocking) == 0
                                  && (_services.Windows.IsLayoutEditing || _mechTracker.Wheel.Active),
            },
            Root: new ColumnElement(new HudElement[] { card }, Gap: 0.01f),
            OnClose: () => { }));
        _mechWindows.Add(_mechWheelWindow);
        _mechWheelWindow.SetVisible(true);   // always "shown"; ShouldRender does the real gating
    }

    private void DisposeMechWheel()
    {
        _mechWheelPainter?.Dispose(); _mechWheelPainter = null;
        for (int i = 0; i < _wheelIconRaster.Length; i++) { _wheelIconRaster[i]?.Dispose(); _wheelIconRaster[i] = null; _wheelIcon[i] = null; }
    }

    // The 3 turn icons (CW / CCW / stopped) as tiny textures at this exact size — pre-drawn, never scaled (house rule).
    private void BuildWheelIcons(int px)
    {
        if (px == _wheelIconPx && _wheelIcon[1] != null) return;
        _wheelIconPx = Math.Max(8, px);
        for (int i = 1; i < 4; i++)
        {
            _wheelIconRaster[i]?.Dispose();
            var r = new MinimapRaster(_wheelIconPx);
            var spr = MinimapTwilightIcons.Get(i, _wheelIconPx);
            for (int y = 0; y < _wheelIconPx; y++)
                for (int x = 0; x < _wheelIconPx; x++)
                {
                    var p = spr[y * _wheelIconPx + x];
                    if (p.A > 0f) r.BlendPixel(x, y, p, p.A);
                }
            r.Upload();
            _wheelIconRaster[i] = r; _wheelIcon[i] = r.Texture;
        }
    }

    // ── Live / sample state, rebuilt on Wheel.Version or language change ─────────────────────────────────────
    private static readonly TeWheelView WheelSample = MakeWheelSample();
    private static TeWheelView MakeWheelSample()
    {
        // Prototype state A: rune 1, middle +37° turning CCW (2 on), outer −58° turning CW (3 on), inner stopped.
        var s = new TeWheelView { Active = true, Rune = 1 };
        float[] yaw = { 30f, 247f, -118f };
        int[] on = { 0, 2, 3 }, dir = { 0, -1, 1 };
        float[] err = { 0f, 37f, -58f }, eta = { -1f, 3.7f, 5.8f };
        for (int i = 0; i < 3; i++) { s.Yaw[i] = yaw[i]; s.HasYaw[i] = true; s.Count[i] = on[i]; s.Dir[i] = dir[i]; s.Err[i] = err[i]; s.Eta[i] = eta[i]; }
        return s;
    }

    private TeWheelView WheelNow => _mechTracker.Wheel.Active || !_services.Windows.IsLayoutEditing ? _mechTracker.Wheel : WheelSample;

    private int _wheelStateVer = int.MinValue;
    private string? _wheelStateLang;
    private bool _wheelStateSample;
    private readonly string[,] _wheelText = new string[3, 5];
    private string _wheelCaption = "", _wheelRuneWord = "", _wheelAlignedWord = "";

    private void WheelState()
    {
        var w = WheelNow;
        bool sample = ReferenceEquals(w, WheelSample);
        if (w.Version == _wheelStateVer && sample == _wheelStateSample && string.Equals(_loc.Language, _wheelStateLang, StringComparison.Ordinal))
            return;
        _wheelStateVer = w.Version; _wheelStateSample = sample; _wheelStateLang = _loc.Language;
        _wheelCaption = (w.Rune != 0 ? _loc.TFormat("rm.mech.te.wheelTitle", w.Rune) : McText.T("Rune Wheel")).ToUpperInvariant();
        string rw = _loc.TFormat("rm.mech.te.mapRune", w.Rune), al = _loc.T("rm.mech.te.aligned");
        _wheelRuneWord = w.Rune == 0 ? "" : MinimapRaster.CanDraw(rw) ? rw.ToUpperInvariant() : "RUNE " + w.Rune;
        _wheelAlignedWord = MinimapRaster.CanDraw(al) ? al.ToUpperInvariant() : "ALIGNED";
        for (int r = 0; r < 3; r++)
        {
            _wheelText[r, 0] = _loc.T(r == 0 ? "rm.mech.ring.inner" : r == 1 ? "rm.mech.ring.middle" : "rm.mech.ring.outer");
            int e = (int)MathF.Round(w.Err[r]);
            _wheelText[r, 1] = r == 0 ? _loc.T("rm.mech.te.ref") : w.Rune == 0 || !w.HasYaw[r] ? MechNoTimer : (e > 0 ? "+" : "") + e + "°";
            _wheelText[r, 2] = _loc.TFormat("rm.mech.te.onCount", w.Count[r]);
            _wheelText[r, 3] = _loc.T(w.Dir[r] > 0 ? "rm.mech.te.cw" : w.Dir[r] < 0 ? "rm.mech.te.ccw" : "rm.mech.te.stopped");
            string sec = w.Eta[r] >= 0f ? w.Eta[r].ToString(w.Eta[r] < 10f ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) : "";
            _wheelText[r, 4] = r == 0 || w.Eta[r] < 0f || WheelOk(w, r) ? ""
                             : _loc.TFormat(w.Wrong[r] ? "rm.mech.te.wrongWay" : "rm.mech.te.toAlign", sec);
        }
        if (_mechWheelPainter != null) _mechWheelPainter.Paint(w, _wheelRuneWord, _wheelAlignedWord);
    }

    private static bool WheelOk(TeWheelView w, int r) => w.Done || MathF.Abs(w.Err[r]) <= MechanicCalloutTracker.TeAlignTolDeg;

    private string WheelCaption() { WheelState(); return _wheelCaption; }
    private string WheelText(int ring, int col) { WheelState(); return _wheelText[ring, col] ?? ""; }
    private object? WheelDial() { WheelState(); return _mechWheelPainter?.Texture; }
    private object? WheelIcon(int ring) { var w = WheelNow; return _wheelIcon[w.Dir[ring] > 0 ? 1 : w.Dir[ring] < 0 ? 2 : 3]; }

    private static readonly ColorRgba WheelAmber = new(1f, 0.8f, 0.451f, 1f), WheelGreen = new(0.373f, 0.827f, 0.553f, 1f);

    private ColorRgba? WheelErrColor(int ring)
    {
        var w = WheelNow;
        if (ring == 0 || w.Rune == 0) return Hud.MenuMuted;
        return WheelOk(w, ring) ? WheelGreen : WheelAmber;
    }

    private ColorRgba? WheelTimeColor(int ring) => WheelNow.Wrong[ring] ? WheelAmber : Hud.HudText;
}
