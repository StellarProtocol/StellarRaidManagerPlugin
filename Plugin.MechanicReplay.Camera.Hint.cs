using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Replay — the free camera's key hint (approved prototype 2026-12-17: bottom-centre rounded pill) ──────────
// "Free camera · WASD move · Q/E down/up · Right-drag look · Wheel speed · Shift fast · Ctrl slow · Esc exit", with
// "Free camera" and "Esc" bold in the accent colour (rich text). A HUD window anchored Bottom (framework WindowAnchor,
// canvas-unit offset), Borderless + Passive (no clicks, no blocker), shown only while the camera is held (Camera.cs
// SetVisible on start / end) and never on a loading screen. Theme-live: panel fill + outline + text colours; the cached
// string is re-made only when the language or the accent colour changes.
public sealed partial class Plugin
{
    private const float RpHintWidth = 1000f;                 // wide box (th / fil run long); the pill hugs its text, centred
    private IWindowControl? _rpCamHint;

    private void RegisterReplayCamHint()
    {
        if (_rpCamHint != null) return;
        _rpCamHint = _services.Windows.Register(new WindowRegistration(
            new WindowSpec(
                Id: "raidmanager.mech.replay.camhint",
                Title: _loc.T("rm.mech.replay.cam.free"),
                DefaultRect: new WindowRect(0f, -64f, RpHintWidth, 0f),
                Category: WindowCategory.HUD,
                Style: WindowPanelStyle.Borderless)
            {
                TitleProvider = () => _loc.T("rm.mech.replay.cam.free"),
                Anchor = WindowAnchor.Bottom, Draggable = false, Closable = false, StartVisible = false, Passive = true,
                ShowTitleBar = false,
                ShouldRender = () => _rpCam != null && ToolWindowsAllowed,
            },
            new RowElement(new HudElement[]
            {
                new BubbleElement(new TextElement(RpCamHintText, Color: () => TextColor(), NoWrap: true, FontSize: 11))
                {
                    FillColorFn = () => PanelColor() with { A = 0.9f },
                    OutlineColorFn = () => MutedColor() with { A = 0.4f }, OutlineWidth = 1f,
                    CornerRadius = 14f, PaddingX = 12f, PaddingY = 5f,
                },
            }, Gap: 0.01f, Justify: RowJustify.Center)));
    }

    private void RemoveReplayCamHint() { _rpCamHint?.Remove(); _rpCamHint = null; }

    private string? _rpHintLang;
    private ColorRgba _rpHintAccent;
    private string _rpHintText = "";

    private string RpCamHintText()
    {
        var acc = AccentColor();
        if (string.Equals(_loc.Language, _rpHintLang, StringComparison.Ordinal) && acc.Equals(_rpHintAccent)) return _rpHintText;
        _rpHintLang = _loc.Language; _rpHintAccent = acc;
        string hex = Hex(acc);
        _rpHintText = _loc.TFormat("rm.mech.replay.cam.hint",
            $"<b><color=#{hex}>{_loc.T("rm.mech.replay.cam.free")}</color></b>",
            $"<b><color=#{hex}>Esc</color></b>");
        return _rpHintText;
    }
}
