using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — ONE guarded entry for every ZEffectManager.AddWeaponEffect the replay makes ─────────────────────────
//
// WHY (crash 2026-12-22, BepInEx\crash_20261222_0003): the game crashed natively twice while a replay sat PAUSED after a
// seek. Player.log: 2,784 × "[特效]没找到挂点：ep_weapon_effect01_point … ModelID=100002" (mount point missing on the player
// summon body — no weapon mount on a bare summon) from AddWeaponEffect, ~500/min, still ~170/min while paused. Source:
// PlayerSkills.cs (player skill show-data effects, e.g. the talent / weapon fx mounted on ep_weapon_effect01_point) and the
// same shape in SkillFx.cs: an entry whose AddWeaponEffect gave no effect kept Uid 0 and was retried EVERY 10 Hz tick until
// its end time — and a paused replay never reaches the end time, so it retried forever.
// Rules here (every caller goes through RpFxAddGuarded, Runes.cs through RpFxSpawnAllowed too):
//   1. Failure cache per (model, path, mount): an exception, uid 0, or an effect the game already dropped right after the
//      call (GetEffect → none) marks the key failed for the replay session (cleared on Unload) — never retried, logged once
//      per (path, mount).
//   2. PAUSED → no AddWeaponEffect at all, except inside a one-time REBUILD window (RpFxRebuildMs of real time) armed by a
//      load, a seek and a chip / world change (RpFxArmRebuild), so a seek while paused still shows the right state once.
//   3. Safety net: ≤ RpFxPerSec calls per real-time second over all callers; over it → skipped (callers retry later), a
//      log line at most once a minute.
// A blocked call returns 0 with blocked = true: callers must treat that as "not now" (keep / retry), never as a failure.
// Performance (§7): O(1) per call (a HashSet lookup + counters); the key uses the model's identity hash, no allocation
// beyond the tuple on the stack.
public sealed partial class Plugin
{
    private const int  RpFxPerSec = 20;
    private const long RpFxRebuildMs = 3000;                     // ≥ 3 s × RpFxPerSec = room for a full rebuild (debuffs, glyphs, warnings)

    private readonly HashSet<(int, string, string)> _rpFxFailed = new();
    private readonly HashSet<(string, string)> _rpFxFailLogged = new();
    private long _rpFxRebuildUntil, _rpFxWinStart, _rpFxCapLogAt;
    private int _rpFxWinN, _rpFxCalls, _rpFxBlockedPaused, _rpFxBlockedCap, _rpFxBlockedFailed;

    /// <summary>A load / seek / chip or world change: allow spawning for one short rebuild window even while paused.</summary>
    private void RpFxArmRebuild() => _rpFxRebuildUntil = Environment.TickCount64 + RpFxRebuildMs;

    /// <summary>True when the replay may spawn effects now (playing, or inside the rebuild window).</summary>
    private bool RpFxSpawnAllowed() => _rpPlaying || Environment.TickCount64 <= _rpFxRebuildUntil;

    /// <summary>Calls left in the current second (Runes.cs spawns 4 glyphs as one unit: it checks before starting).</summary>
    private int RpFxQuotaLeft()
    {
        long now = Environment.TickCount64;
        if (now - _rpFxWinStart >= 1000) { _rpFxWinStart = now; _rpFxWinN = 0; }
        return RpFxPerSec - _rpFxWinN;
    }

    /// <summary>AddWeaponEffect through the three rules above. blocked = not called (paused / cap / known failure).</summary>
    private long RpFxAddGuarded(object mgr, object model, string path, string point, Vector3 off, Quaternion rot, string who, out bool blocked)
    {
        blocked = true;
        if (!RpFxSpawnAllowed()) { _rpFxBlockedPaused++; return 0; }
        var key = (RuntimeHelpers.GetHashCode(model), path, point);
        if (_rpFxFailed.Contains(key)) { _rpFxBlockedFailed++; return 0; }
        if (RpFxQuotaLeft() <= 0)
        {
            _rpFxBlockedCap++;
            long now = Environment.TickCount64;
            if (now - _rpFxCapLogAt >= 60_000)
            {
                _rpFxCapLogAt = now;
                _services.Log.Warning($"[MechReplay] effects: AddWeaponEffect cap ({RpFxPerSec}/s) reached ({who}) — the rest wait");
            }
            return 0;
        }
        if (!RpFxHasMount(model, point))                           // rule 1b: the mount point is not on this body
        {
            RpFxFail(key, path, point, who, "mount point missing on the model");
            _rpFxBlockedFailed++;
            return 0;
        }
        blocked = false;
        _rpFxWinN++; _rpFxCalls++;
        long uid;
        try { uid = _rpFxAddAt!(mgr, model, path, point, off, rot); }
        catch (Exception ex) { RpFxFail(key, path, point, who, "threw " + (ex.InnerException?.Message ?? ex.Message)); throw; }
        if (uid == 0) { RpFxFail(key, path, point, who, "returned no effect"); return 0; }
        return uid;
    }

    // Rule 1b: a weapon mount point must exist under the model's GameObject (a bare player summon has no ep_weapon_effect01_point
    // — the crash spam). Cold: one hierarchy walk per (model, point), cached for the session. A model
    // whose GameObject is not built yet passes (not cached) — the game then decides.
    private readonly Dictionary<(int, string), bool> _rpFxMount = new();
    private bool RpFxHasMount(object model, string point)
    {
        // Only WEAPON mounts are pre-checked: they are known to be absent on a bare summon body, while other mount names may be
        // resolved by the game in ways a transform-name walk cannot see (a false "missing" would hide valid effects).
        if (string.IsNullOrEmpty(point) || !point.StartsWith("ep_weapon", StringComparison.Ordinal)) return true;
        var key = (RuntimeHelpers.GetHashCode(model), point);
        if (_rpFxMount.TryGetValue(key, out bool has)) return has;
        GameObject? go;
        try { RpTownBindUGo(); go = RpTownModelGo(model, out _); } catch { go = null; }
        if (go == null) return true;
        has = RpFxFindChild(go.transform, point, 0);
        _rpFxMount[key] = has;
        return has;
    }

    // The ModelGoComp.UGo binding (Hide town binds it too; Links.Game.cs RpLnBone does the same lazily).
    private bool _rpFxUGoTried;
    private void RpTownBindUGo()
    {
        if (_rpTownUGo != null || _rpFxUGoTried) return;
        _rpFxUGoTried = true;
        _rpTownMgcType ??= StellarInterop.FindType("Panda.ZGame.ModelGoComp");
        _rpTownUGo = _rpTownMgcType?.GetProperty("UGo", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
    }

    private static bool RpFxFindChild(Transform t, string name, int depth)
    {
        if (t.name == name) return true;
        if (depth > 32) return false;
        for (int i = 0; i < t.childCount; i++) if (RpFxFindChild(t.GetChild(i), name, depth + 1)) return true;
        return false;
    }

    private void RpFxFail((int, string, string) key, string path, string point, string who, string why)
    {
        _rpFxFailed.Add(key);
        if (_rpFxFailLogged.Add((path, point)))
            _services.Log.Warning($"[MechReplay] effects: '{path}' @{point} ({who}) {why} — not retried on this model this session");
    }

    /// <summary>Unload: one summary line, then the session state goes.</summary>
    private void RpFxGuardReset()
    {
        if (_rpFxCalls + _rpFxBlockedPaused + _rpFxBlockedCap + _rpFxBlockedFailed > 0)
            _services.Log.Info($"[MechReplay] effects: {_rpFxCalls} AddWeaponEffect call(s), {_rpFxFailed.Count} failed key(s); skipped " +
                               $"{_rpFxBlockedPaused} while paused, {_rpFxBlockedCap} over the cap, {_rpFxBlockedFailed} known failures");
        _rpFxFailed.Clear(); _rpFxFailLogged.Clear(); _rpFxMount.Clear();
        _rpFxCalls = _rpFxBlockedPaused = _rpFxBlockedCap = _rpFxBlockedFailed = 0;
        _rpFxRebuildUntil = 0;
    }
}
