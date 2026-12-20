using System;
using Stellar.Abstractions.Services;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.RaidManager;

// ── Mechanic Replay — named ECS clips for the player summons (Step 2: death / stand-up in Deaths.cs, skills in
// PlayerSkills.cs) ──────────────────────────────────────────────────────────────────────────────────────────────────
//
// The same clip path as the walk / run loops (Players.Anim.cs — ECSModelResourceManager.LoadClip → PlayClip on layer 0),
// generalised to any clip NAME: RpClip(name) answers the held clip, or null and queues its load. At most RpClipBusyMax
// loads run at once (the rest wait in order); a load is polled at 10 Hz (RpClipPoll, from ReplayTick) and given up after
// RpAnLoadTimeoutMs. Every clip is HELD for the session and never released (ECS-Animation-Rukhanka.md: a released clip can
// leave the cache while a layer still plays it) — the same rule as the walk / run clips; a miss is cached too.
// Gender: the show data / base clip names are the female body's ("as_f_…"); a male summon (ZModel.ModelGender 1) asks for
// the "as_m_…" twin first (RpClipFor) and falls back to the female clip when the male one does not exist. There is no
// AnimBaseData clipsCheckGender on this path (the summon is an ECS model, not driven by SetLuaAnimBase).
// Each outcome is logged once per clip name ([MechReplay] clip …).
// Performance (§7): a dictionary lookup per ask; the poll touches only the ≤ RpClipBusyMax pending loads (cold reflection
// on the UniTask status, like Players.Anim.cs); male names are made once per base name and cached.
public sealed partial class Plugin
{
    private const int RpClipBusyMax = 4;

    private sealed class RpNClip { public string Name = ""; public object? Task, Clip; public bool Failed; public long Deadline; }
    private readonly Dictionary<string, RpNClip> _rpNClips = new(StringComparer.Ordinal);
    private readonly List<RpNClip> _rpNClipWait = new(), _rpNClipBusy = new();
    private readonly Dictionary<string, string> _rpMaleName = new(StringComparer.Ordinal);

    /// <summary>The held clip, or null (queued on the first ask, failed, or still loading).</summary>
    private object? RpClip(string name)
    {
        if (name.Length == 0) return null;
        if (_rpNClips.TryGetValue(name, out var c)) return c.Clip;
        if (!RpAnBind()) return null;
        c = new RpNClip { Name = name };
        _rpNClips[name] = c;
        _rpNClipWait.Add(c);
        return null;
    }

    private bool RpClipFailed(string name) => _rpNClips.TryGetValue(name, out var c) && c.Failed;

    /// <summary>The clip for a body: gender 1 (male) → the "as_m_" twin, else (or when that one failed) the name as given.
    /// null while loading. done = nothing more will come (both failed / not available).</summary>
    private object? RpClipFor(string femaleName, int gender, out bool done)
    {
        done = false;
        if (gender == 1)
        {
            string m = RpMaleOf(femaleName);
            if (!ReferenceEquals(m, femaleName))
            {
                var mc = RpClip(m);
                if (mc != null) return mc;
                if (!RpClipFailed(m)) return null;               // the male twin is still loading: wait for it
            }
        }
        var fc = RpClip(femaleName);
        done = fc == null && (RpClipFailed(femaleName) || !_rpAnBindOk);
        return fc;
    }

    private string RpMaleOf(string name)
    {
        if (_rpMaleName.TryGetValue(name, out var m)) return m;
        int i = name.IndexOf("_f_", StringComparison.Ordinal);
        m = i >= 0 ? string.Concat(name.AsSpan(0, i), "_m_", name.AsSpan(i + 3)) : name;
        _rpMaleName[name] = m;
        return m;
    }

    // 10 Hz (ReplayTick): finish / time out the running loads, start waiting ones.
    private void RpClipPoll()
    {
        if (_rpNClipBusy.Count == 0 && _rpNClipWait.Count == 0) return;
        long now = Environment.TickCount64;
        for (int i = _rpNClipBusy.Count - 1; i >= 0; i--)
            if (RpClipStep(_rpNClipBusy[i], now)) _rpNClipBusy.RemoveAt(i);
        while (_rpNClipBusy.Count < RpClipBusyMax && _rpNClipWait.Count > 0)
        {
            var c = _rpNClipWait[0];
            _rpNClipWait.RemoveAt(0);
            try
            {
                var cancel = _rpAnRent?.Invoke(null, null);
                var fs = _rpAnFs!.Invoke(null, new object[] { c.Name });
                c.Task = _rpAnLoad!.Invoke(null, new[] { fs, cancel });
                c.Deadline = now + RpAnLoadTimeoutMs;
                _rpNClipBusy.Add(c);
            }
            catch (Exception ex)
            {
                c.Failed = true;
                _services.Log.Info($"[MechReplay] clip {c.Name}: FAILED to start ({(ex.InnerException ?? ex).Message})");
            }
        }
    }

    // True = finished (loaded or failed).
    private bool RpClipStep(RpNClip c, long now)
    {
        int status;
        try { status = Convert.ToInt32(StellarInterop.FindPropertyUp(c.Task!.GetType(), "Status")?.GetValue(c.Task), CultureInfo.InvariantCulture); }
        catch { status = -1; }
        if (status == 0)                                         // Pending
        {
            if (now < c.Deadline) return false;
            c.Failed = true; c.Task = null;
            _services.Log.Info($"[MechReplay] clip {c.Name}: still loading after {RpAnLoadTimeoutMs / 1000}s — skipped");
            return true;
        }
        object? res = null;
        if (status > 0)
        {
            try { res = RpAnCall(RpAnCall(c.Task, "GetAwaiter"), "GetResult"); }
            catch { res = null; }
        }
        c.Task = null;
        if (res == null || RpAnRoot(res) == IntPtr.Zero)
        {
            c.Failed = true;
            _services.Log.Info($"[MechReplay] clip {c.Name}: not found (status {status})");
            return true;
        }
        c.Clip = res;
        if (McDiag.Logs) McDiag.Info($"[MechReplay] clip {c.Name}: ok");   // the users (Deaths.cs / PlayerSkills.cs) log what played
        return true;
    }
}
