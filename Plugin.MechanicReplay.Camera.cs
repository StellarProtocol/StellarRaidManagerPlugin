using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — FREE CAMERA (approved prototype 2026-12-17, `_scratch/prototypes/rm-replay-freecam-APPROVED.html`) ──
//
// SHOW IN WORLD › Camera: "Free camera" takes the game camera through the framework ICameraOverride and flies it like Photo
// Studio's Fly mode (logic COPIED from StellarPhotoStudioPlugin/FreeCam FlyRig + CameraMath + FreeCamInput, not
// referenced): WASD along the view, Q / E down / up, hold RMB to mouse-look, wheel = fly speed, Shift fast, Ctrl slow,
// Esc exits. "Overview" (and the start pose) looks at the arena centre (RpAnchorEff) ~55° down from the player's side.
// Game input is blocked with an IInputShield handle while active (movement, camera, skills AND every game key — so Esc
// opens no game menu); keys and the mouse are read through that handle. That also blocks the game's own "Alt = show
// mouse", so Alt is read here too and frees the cursor while held (Camera.Cursor.cs). The local character is never
// moved and nothing is sent to the server — the camera is purely client-side.
// Leash: the framework clamps the camera to 60 m from the local player, so the fly position is kept inside RpCamLeash
// (58 m) around where the player stood at acquire (the shield keeps them still) — the clamp never kicks in silently.
// Ends (RpCamEnd, the ONE release path; state-based, no double acquire): Exit button, Esc, framework Released (any
// reason: zone change, cutscene, game photo mode, disconnect, error), replay Unload (→ window ✕, scene change / loading
// screen, Developer Mode off and plugin dispose all go through UnloadReplay).
// Esc ownership: a "?" tip open → Esc closes it and the camera stays. An Esc exit stamps Framework.FrameCount so the same
// press can't also act on the Replay window within ±1 frame (WindowBuilder-Patterns.md "plugin that ALSO reads Esc").
// PERFORMANCE EXCEPTION (Plugin-Performance-Rules §1 "≤ 10 Hz"): a camera must move every rendered frame, so the work
// runs in ICameraControl.Frame — subscribed ONLY while the camera is held, and only reachable in Developer Mode (the
// Replay window is a dev tool). Per frame: a few shield reads + vector maths + one SetPose; no allocation (cached
// delegates, structs only). The window hit-test runs only on a wheel turn or an RMB press, never every frame.
public sealed partial class Plugin
{
    private const float RpCamLeash = 58f;                    // < the framework's 60 m clamp
    private const float RpCamMaxFromMe = 55f;                // Overview pose distance cap from the local player
    private const float RpCamOverviewPitch = 55f, RpCamOverviewMaxDist = 60f, RpCamOverviewMinDist = 10f;
    private const float RpCamDegPerPixel = 0.15f, RpCamMaxPitch = 89f, RpCamTau = 0.1f;
    private const float RpCamSpeedDefault = 8f, RpCamSpeedMin = 1f, RpCamSpeedMax = 60f, RpCamWheelStep = 1.2f;

    private ICameraControl? _rpCam;
    private IInputShieldHandle? _rpCamShield;
    private Action<float>? _rpCamOnFrame;
    private Action<CameraReleaseReason>? _rpCamOnReleased;
    private Vector3 _rpCamPos, _rpCamShownPos, _rpCamLeashC;
    private float _rpCamYaw, _rpCamPitch, _rpCamShownYaw, _rpCamShownPitch;
    private float _rpCamSpeed = RpCamSpeedDefault;
    private bool _rpCamEscDown, _rpCamRmbDown, _rpCamLookBlocked;
    private long _rpCamEscFrame = -10;                       // frame an Esc ended the camera (-10 = none)

    private bool RpCamActive => _rpCam != null;

    // ── start / end ───────────────────────────────────────────────────────────────────────────────────────────────
    private void RpCamStart()
    {
        if (_rpCam != null || _rp == null || !_devMode || !MechInWorld) return;
        ICameraControl? control;
        try
        {
            if (!_services.CameraOverride.TryAcquire(out control) || control == null)
            {
                _services.Log.Warning("[MechCam] TryAcquire failed — " + (_services.CameraOverride.IsOverridden
                    ? "another plugin holds the camera" : "game camera not available / free camera off on this client"));
                return;
            }
        }
        catch (Exception ex) { _services.Log.Warning($"[MechCam] TryAcquire threw: {ex.Message}"); return; }
        _rpCam = control;
        try
        {
            _rpCamShield = _services.InputShield.Shield();
            _rpCamEscDown = _rpCamShield.IsHeld(StellarKeyCode.Escape);   // a held Esc never fires on the first frame
            _rpCamRmbDown = _rpCamLookBlocked = false;
            var gp = control.GamePose.Position;
            _rpCamLeashC = _mechTracker.TryLocalPose(out var me, out _) ? me : new Vector3(gp.X, gp.Y, gp.Z);
            RpCamPlaceOverview(snap: true);
            _rpCamOnFrame ??= RpCamFrame;
            _rpCamOnReleased ??= RpCamReleased;
            control.Frame += _rpCamOnFrame;
            _services.CameraOverride.Released += _rpCamOnReleased;
            _rpCamHint?.SetVisible(true);
            RpCamDiagStart();                                  // Camera.Diag.cs: 1 Hz "[MechCam] diag" line while held
            RpTownVcams(force: true);                          // Map.Town.Vcam.cs: our vcam must sit on a layer the brain sees
            _services.Log.Info($"[MechCam] acquired — overview of {V(RpAnchorEff)} from {V(_rpCamPos)}, me at {V(_rpCamLeashC)}");
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechCam] start failed: {ex.Message}");
            RpCamEnd("start failed");
        }
    }

    /// <summary>The one release path. Unsubscribes first (our own Dispose re-raises Released), then the shield (it blocks
    /// every game key — it must never stay up because a later step threw), then hands the camera back.</summary>
    private void RpCamEnd(string why, bool frameworkEnded = false)
    {
        if (_rpCam is not { } c) return;
        _rpCam = null;
        try { RpCamDiagStop(); } catch { }
        try { RpCamCursorEnd(); } catch (Exception ex) { _services.Log.Warning($"[MechCam] cursor release failed: {ex.Message}"); }
        try { if (_rpCamOnFrame != null) c.Frame -= _rpCamOnFrame; } catch { }
        try { if (_rpCamOnReleased != null) _services.CameraOverride.Released -= _rpCamOnReleased; } catch { }
        try { _rpCamShield?.Dispose(); } catch (Exception ex) { _services.Log.Warning($"[MechCam] shield release failed: {ex.Message}"); }
        _rpCamShield = null;
        try { if (!frameworkEnded) c.Dispose(); } catch (Exception ex) { _services.Log.Warning($"[MechCam] camera release failed: {ex.Message}"); }
        try { _rpCamHint?.SetVisible(false); } catch { }
        _services.Log.Info($"[MechCam] released ({why})");
    }

    // Framework: raised after ANY override ends — ours only if our control is no longer active.
    private void RpCamReleased(CameraReleaseReason reason)
    {
        if (_rpCam is { IsActive: false }) RpCamEnd("framework: " + reason, frameworkEnded: true);
    }

    // "Overview" pill: camera off → start it (it starts at the overview); on → fly back to the overview pose.
    private void RpCamOverview()
    {
        if (_rpCam == null) { RpCamStart(); return; }
        RpCamPlaceOverview(snap: false);                       // damped: a short glide, not a cut
    }

    // Looks at the arena centre, pitch 55° down, yaw from the player's side toward the arena; as far back as frames the
    // ~70 m arena (≤ 60 m) while the camera stays ≤ 55 m from the player (cold: a few dozen float steps).
    private void RpCamPlaceOverview(bool snap)
    {
        Vector3 a = RpAnchorEff, me = _rpCamLeashC;
        float dx = a.x - me.x, dz = a.z - me.z;
        float yaw = dx * dx + dz * dz > 0.01f ? MathF.Atan2(dx, dz) * 180f / MathF.PI : 0f;
        Vector3 back = -RpCamForward(yaw, RpCamOverviewPitch);
        float d = RpCamOverviewMaxDist;
        while (d > RpCamOverviewMinDist && (a + back * d - me).magnitude > RpCamMaxFromMe) d -= 1f;
        _rpCamPos = a + back * d;
        _rpCamYaw = yaw; _rpCamPitch = RpCamOverviewPitch;
        if (!snap) return;
        _rpCamShownPos = _rpCamPos; _rpCamShownYaw = yaw; _rpCamShownPitch = _rpCamPitch;
    }

    // ── per rendered frame (ICameraControl.Frame, only while held) ──────────────────────────────────────────────────
    private void RpCamFrame(float dt)
    {
        var h = _rpCamShield;
        var c = _rpCam;
        if (h == null || c == null) return;
        try
        {
            bool typing = h.TextFieldFocused;                  // a focused Stellar field owns the keys and the wheel
            RpCamDiagFrame(dt, typing, false, h.IsMouseHeld(1));
            bool esc = h.IsHeld(StellarKeyCode.Escape);
            bool escEdge = esc && !_rpCamEscDown;
            _rpCamEscDown = esc;
            if (escEdge && !typing)
            {
                if (_openTip != null) { CloseHelp(); }         // an open "?" tip takes this Esc; the camera stays
                else { _rpCamEscFrame = _services.Framework.FrameCount; RpCamEnd("Esc"); return; }
            }

            // Mouse-look: RMB held, unless the drag STARTED over one of our windows (then it belongs to the window).
            bool rmb = h.IsMouseHeld(1);
            if (rmb && !_rpCamRmbDown) _rpCamLookBlocked = RpCamPointerOverOwnWindow(h);
            _rpCamRmbDown = rmb;
            if (rmb && !_rpCamLookBlocked)
            {
                var (mx, my) = h.MouseDelta;                   // pixels; y down positive → mouse down looks down
                _rpCamYaw = RpCamWrap(_rpCamYaw + mx * RpCamDegPerPixel);
                _rpCamPitch = Math.Clamp(_rpCamPitch + my * RpCamDegPerPixel, -RpCamMaxPitch, RpCamMaxPitch);
            }

            var mods = h.Modifiers;
            RpCamCursorStep(mods, typing, looking: rmb && !_rpCamLookBlocked);   // Camera.Cursor.cs: Alt = show the cursor
            bool shift = (mods & ModifierKeys.Shift) != 0, ctrl = (mods & ModifierKeys.Ctrl) != 0;
            if (!typing)
            {
                float wheel = h.Wheel;
                if (wheel != 0f && !RpCamPointerOverOwnWindow(h))
                    _rpCamSpeed = Math.Clamp(_rpCamSpeed * MathF.Pow(RpCamWheelStep, wheel), RpCamSpeedMin, RpCamSpeedMax);
                float sx = RpCamAxis(h, StellarKeyCode.D, StellarKeyCode.A);
                float sy = RpCamAxis(h, StellarKeyCode.E, StellarKeyCode.Q);
                float sz = RpCamAxis(h, StellarKeyCode.W, StellarKeyCode.S);
                if (sx != 0f || sy != 0f || sz != 0f)
                {
                    _rpCamDiagMove = true;                     // Camera.Diag.cs counters (no allocation)
                    float step = _rpCamSpeed * (shift ? 3f : ctrl ? 0.25f : 1f) * dt;
                    Vector3 move = RpCamRight(_rpCamYaw) * sx + Vector3.up * sy + RpCamForward(_rpCamYaw, _rpCamPitch) * sz;
                    _rpCamPos = RpCamIntoSphere(_rpCamPos + move * step, _rpCamLeashC, RpCamLeash);
                }
            }

            // Light damping (Photo Studio's default smoothing ≈ 0.1 s): no visible stepping, still responsive.
            float k = 1f - MathF.Exp(-dt / RpCamTau);
            _rpCamShownPos += (_rpCamPos - _rpCamShownPos) * k;
            _rpCamShownYaw = RpCamWrap(_rpCamShownYaw + RpCamDeltaAngle(_rpCamShownYaw, _rpCamYaw) * k);
            _rpCamShownPitch += (_rpCamPitch - _rpCamShownPitch) * k;
            c.SetPose(new Position3D(_rpCamShownPos.x, _rpCamShownPos.y, _rpCamShownPos.z), _rpCamShownYaw, _rpCamShownPitch, 0f);
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechCam] frame failed: {ex.Message}");
            RpCamEnd("error");
        }
    }

    // Wheel / RMB-press only: is the pointer over the Replay window, the Mechanic Developer window or the "?" tip?
    private bool RpCamPointerOverOwnWindow(IInputShieldHandle h)
    {
        var fw = _services.Framework;
        float k = fw.CanvasWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        var (x, y) = h.Pointer;
        return RpCamOver(_rpWindow, x, y, k) || RpCamOver(_mechDevWindow, x, y, k) || RpCamOver(_helpWindow, x, y, k);
    }

    private static bool RpCamOver(IWindowControl? w, float x, float y, float pxPerUnit)
    {
        if (w == null || !w.IsShown || pxPerUnit <= 0f) return false;
        var r = w.Rect;
        float cx = x / pxPerUnit, cy = y / pxPerUnit;
        return r.Width > 0f && r.Height > 0f && cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height;
    }

    // ── maths (Unity axes: +Y up, yaw 0 = +Z, positive pitch looks down — Photo Studio CameraMath) ────────────────────
    private static Vector3 RpCamForward(float yaw, float pitch)
    {
        float y = yaw * MathF.PI / 180f, p = pitch * MathF.PI / 180f;
        return new Vector3(MathF.Sin(y) * MathF.Cos(p), -MathF.Sin(p), MathF.Cos(y) * MathF.Cos(p));
    }

    private static Vector3 RpCamRight(float yaw)
    {
        float y = yaw * MathF.PI / 180f;
        return new Vector3(MathF.Cos(y), 0f, -MathF.Sin(y));
    }

    private static Vector3 RpCamIntoSphere(Vector3 p, Vector3 centre, float radius)
    {
        Vector3 d = p - centre;
        float l = d.magnitude;
        return l <= radius || l < 1e-6f ? p : centre + d * (radius / l);
    }

    private static float RpCamDeltaAngle(float from, float to)
    {
        float d = (to - from) % 360f;
        if (d > 180f) d -= 360f;
        if (d < -180f) d += 360f;
        return d;
    }

    private static float RpCamWrap(float yaw)
    {
        float y = yaw % 360f;
        if (y > 180f) y -= 360f;
        if (y <= -180f) y += 360f;
        return y;
    }

    private static float RpCamAxis(IInputShieldHandle h, StellarKeyCode plus, StellarKeyCode minus)
        => (h.IsHeld(plus) ? 1f : 0f) - (h.IsHeld(minus) ? 1f : 0f);
}
