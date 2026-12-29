using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — free camera: ALT = SHOW THE CURSOR ───────────────────────────────────────────────────────────
// The camera's input shield blocks every game key, and the game's own "Alt = show mouse" is one of them. So after a
// click on the world hid the cursor, Alt did nothing and the Replay window was out of reach until Esc. We read Alt
// through the shield handle and ask for the cursor the way the game's own panels do: a key of our own in Z.UIMgr's
// show-mouse set (Harmony-Rewired-Input-Patching.md "Game free-cursor"; same class as the layout editor's fix).
//  • Alt held = cursor free, Alt released = back. The framework's sticky cursor has its OWN key in the same set, so
//    Alt + click on a window still keeps the cursor after our key is gone, and a world click ends only the sticky one.
//  • Never switched during an RMB look drag (either way): locking / freeing the cursor mid-drag could jerk the view. The
//    change is applied when the drag ends; an Alt tapped and let go within the drag does nothing.
//  • An Alt press while a Stellar text field has focus is ignored until Alt is pressed again.
//  • Focus lost (Alt-Tab) counts as Alt up, even mid-drag. After refocus the handle's reading decides again.
//  • RpCamEnd always releases the key. If Lua isn't ready right then, a 4 Hz timer retries until it is, then stops. (Plugin
//    dispose stops timers too, but the key only ever got in through a ready Lua, and the framework never un-readies it.)
// Cost: per frame a few bool compares; Lua runs only on a change (constant chunks). A not-ready Lua is asked at 4 Hz.
public sealed partial class Plugin
{
    private const string RpCamCursorAddLua =
        "pcall(function() if Z and Z.UIMgr then Z.UIMgr:AddShowMouseView(\"stellar_rm_replay_cam\") end end)";
    private const string RpCamCursorRemoveLua =
        "pcall(function() if Z and Z.UIMgr then Z.UIMgr:RemoveShowMouseView(\"stellar_rm_replay_cam\") end end)";
    private const float RpCamCursorRetrySec = 0.25f;

    private bool _rpCamAltDown;                              // Alt last frame (focus lost = up)
    private bool _rpCamCursorWant;                           // an accepted Alt press is still held
    private bool _rpCamCursorOn;                             // our key is in the game's show-mouse set
    private float _rpCamCursorNextTry;                       // Framework.TimeNow before which a failed switch isn't retried
    private IDisposable? _rpCamCursorRetry;                  // only while a release at camera end is still owed

    // Every camera frame. looking = an RMB look drag is running. An Alt already held when the camera starts counts as a
    // press: the shield has just taken that key from the game.
    private void RpCamCursorStep(ModifierKeys mods, bool typing, bool looking)
    {
        bool alt = (mods & ModifierKeys.Alt) != 0 && Application.isFocused;
        if (!alt) _rpCamCursorWant = false;
        else if (!_rpCamAltDown && !typing) _rpCamCursorWant = true;
        _rpCamAltDown = alt;

        if (_rpCamCursorWant == _rpCamCursorOn) return;
        if (looking && Application.isFocused) return;
        float now = _services.Framework.TimeNow;
        if (now < _rpCamCursorNextTry) return;
        if (!RpCamCursorSet(_rpCamCursorWant)) _rpCamCursorNextTry = now + RpCamCursorRetrySec;
    }

    // RpCamEnd only (the one release path).
    private void RpCamCursorEnd()
    {
        _rpCamAltDown = _rpCamCursorWant = false;
        _rpCamCursorNextTry = 0f;
        if (!_rpCamCursorOn || RpCamCursorSet(false)) return;
        _rpCamCursorRetry ??= _services.Framework.Every(TimeSpan.FromSeconds(RpCamCursorRetrySec), RpCamCursorRetryTick);
    }

    // Camera started again meanwhile → its own step owns the key (want ≠ on → it removes it), so the timer just stops.
    private void RpCamCursorRetryTick()
    {
        if (_rpCam == null && _rpCamCursorOn && !RpCamCursorSet(false)) return;
        _rpCamCursorRetry?.Dispose(); _rpCamCursorRetry = null;
    }

    // False = not done (Lua not ready), the caller retries. The set is keyed, so a repeated add / remove is harmless.
    private bool RpCamCursorSet(bool on)
    {
        try
        {
            if (!_services.Lua.Ready) return false;
            if (on) _rpCamCursorOn = true;                   // before the call: whatever happens, the release is owed
            _services.Lua.DoString(on ? RpCamCursorAddLua : RpCamCursorRemoveLua);
            _rpCamCursorOn = on;
            _services.Log.Info(on ? "[MechCam] cursor free (Alt)" : "[MechCam] cursor back (Alt released or camera ended)");
            return true;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechCam] cursor switch failed: {ex.Message}");
            return false;
        }
    }
}
