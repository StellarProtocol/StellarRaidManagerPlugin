using System;
using System.Reflection;
using HarmonyLib;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

/// <summary>
/// The game's DBM (boss deadly-skill countdown) push, for the Barren Courtyard Void Mark resolve timer ("Voidscar
/// Dissolution" 虚痕の剥解, DbmTable 47013201, CountCDTime 15 s — the countdown the game shows; the resolve lands 21–41 s
/// after the marks, moved by boss breaks, so a fixed timer is wrong). Port of TargetLens DbmPatch
/// (Boss-DBM-Skill-Timers.md): Harmony POSTFIX on the PRODUCER <c>Panda.ZUi.DBMMgr.onDBMDatacChanged(RepeatedField&lt;int&gt;
/// skillCds, long startTime)</c> — NOT a poll of <c>DbmInfoDict</c> (Init/UnInit-owned, null across whole encounters).
/// Cold (a few server pushes per encounter), plain params (no <c>in</c> struct → no trampoline crash). The postfix only
/// copies the batch (ids + the shared server-epoch-ms anchor + a version) into static fields; the tracker reads them on
/// its own tick (same main thread → a whole-batch field swap needs no lock). Installed on the first poll in Barren
/// Courtyard (a player who never goes there never carries it); the framework's IHarmonyHost unpatches on plugin dispose.
/// The postfix must never throw → fully guarded.
/// </summary>
internal static class McDbmPatch
{
    private static int[] _ids = Array.Empty<int>();
    private static long  _startTime;
    private static int   _version;

    public static bool Installed { get; private set; }
    private static bool _tried;

    /// <summary>Latest push: active DBM ids (read-only), the batch's server-epoch-ms anchor, and a capture version.</summary>
    public static void GetBatch(out int[] ids, out long startTime, out int version)
    {
        ids = _ids; startTime = _startTime; version = _version;
    }

    private static Action<string>? _log;
    private static PropertyInfo? _piCount;
    private static MethodInfo?   _miItem;
    private static bool          _walkResolved, _loggedError;

    public static void Install(Harmony harmony, Action<string> log)
    {
        if (_tried) return;
        _tried = true;
        _log = log;
        var t = StellarInterop.FindType("Panda.ZUi.DBMMgr");
        var target = t != null ? StellarInterop.FindMethod(t, "onDBMDatacChanged", 2) : null;
        if (target == null) { log("[MechDbm] DBMMgr.onDBMDatacChanged not found — Void Mark uses its fallback timer"); return; }
        try
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(McDbmPatch), nameof(OnDbmDataChanged)));
            Installed = true;
        }
        catch (Exception ex) { log($"[MechDbm] patch failed: {ex.Message}"); }
    }

    // Params bound BY NAME (skillCds, startTime). skillCds = Google.Protobuf RepeatedField<int>, walked by Count + get_Item.
    private static void OnDbmDataChanged(object skillCds, long startTime)
    {
        try
        {
            int[] ids = Array.Empty<int>();
            if (skillCds != null)
            {
                if (!_walkResolved) ResolveWalk(skillCds.GetType());
                if (_piCount != null && _miItem != null && _piCount.GetValue(skillCds) is int n && n > 0)
                {
                    ids = new int[n];
                    int w = 0;
                    for (int i = 0; i < n; i++)
                        if (_miItem.Invoke(skillCds, new object[] { i }) is int id) ids[w++] = id;
                    if (w != n) Array.Resize(ref ids, w);
                }
            }
            _ids = ids; _startTime = startTime; _version++;
            if (McDiag.Logs) McDiag.Info($"[MechDbm] push start={startTime} ids=[{string.Join(",", ids)}]");
        }
        catch (Exception ex)
        {
            if (_loggedError) return;
            _loggedError = true;
            _log?.Invoke($"[MechDbm] postfix: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static void ResolveWalk(Type t)
    {
        _walkResolved = true;
        _piCount = t.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (m.Name == "get_Item" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(int)) { _miItem = m; break; }
    }
}
