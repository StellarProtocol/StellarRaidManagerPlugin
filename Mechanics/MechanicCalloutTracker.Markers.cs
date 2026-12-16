using System;
using System.Collections.Generic;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// Party markers (digits 0..9) for the minimap. SEASON 4 (release_4.7) replaced the S3 punctuate-skill marks with
// server-synced "scene marks" (Marker-and-Raid-Coordination.md, top section): Lua SceneMarkService draws every placed
// party mark (all placers, teammates' included) via ZIndicatorMgr.SetSceneMarkEffect(markType, …) and removes them via
// RemoveSceneMarkEffect / ClearSceneMarkEffects. The C# side keeps them in
//   Panda.ZGame.ZIndicatorMgr (ZSingleton — namespace Panda.ZGame, NOT global) → private readonly Dictionary<int markType, SceneMarkEffectInfo>
//   sceneMarkEffects_, SceneMarkEffectInfo { long EffectUid; GameObject Root }.
// markType 1..10 shows digit markType−1 (tables/SceneMarkType.json: icon num0..num9, effect p_fx_dungeonsmask0(N−1)),
// so everything downstream (MinimapView.Markers, the recorder) carries the DIGIT 0..9. Position = Root.transform.position.
// No Lua. The old S3 path (ZEffectManager.EffectDict GameObjects named "dungeonsmask0N") is gone — the effect names no
// longer map to the S3 slot and EffectDict BelongUuid no longer identifies anything useful.
//
// Cost: runs at the scan cadence (~200 ms), only while the minimap + "Show party markers" are on in a supported scene.
// Type / field / dictionary methods resolve once; the dictionary wrapper is cached per scene (the field is readonly).
// A poll is one Count read (no marks placed → done) plus ContainsKey/get_Item probes over the 10 mark types with
// pre-boxed key args — no enumerator, no LINQ, no strings.
internal sealed partial class MechanicCalloutTracker
{
    public bool ShowMarkers { get; set; } = true;

    private const int MarkTypeCount = 10;                 // SceneMarkType.json markType 1..10 → digits 0..9

    private bool          _mkResolved;
    private Type?         _mkMgrType;
    private PropertyInfo? _mkIsCreated, _mkEffectsField, _mkDictCount, _mkInfoRoot;
    private MethodInfo?   _mkContainsKey, _mkGetItem;
    private object?       _mkDict;                        // cached sceneMarkEffects_ wrapper; dropped on ResetScene
    private readonly object[][] _mkKeyArgs = BuildMarkKeyArgs();

    private static object[][] BuildMarkKeyArgs()
    {
        var a = new object[MarkTypeCount + 1][];
        for (int t = 1; t <= MarkTypeCount; t++) a[t] = new object[] { t };   // boxed once, reused every poll
        return a;
    }

    private void ReadMarkers()
    {
        _map.Markers.Clear();
        if (!ShowMarkers) return;
        WalkMarkers(_markerScratch);
        MarkersFound = _markerScratch.Count;    // developer readout (Readout.cs)
        foreach (var m in _markerScratch) _map.Markers.Add((m.Digit, m.Pos.x, m.Pos.z));
    }

    private readonly List<(int Digit, Vector3 Pos)> _markerScratch = new();

    // Every placed scene mark as (digit 0..9, world position). Unresolvable → logs once (McDiag) and yields nothing.
    private void WalkMarkers(List<(int Digit, Vector3 Pos)> outList)
    {
        outList.Clear();
        try
        {
            if (!_mkResolved)
            {
                _mkResolved = true;
                _mkMgrType = StellarInterop.FindType("Panda.ZGame.ZIndicatorMgr");
                if (_mkMgrType != null)
                {
                    // ZSingleton<T>.IsCreated is a static on the generic base → FlattenHierarchy. GetSingleton's Instance
                    // getter LAZILY CREATES T, so never call it before the game has made its own (Interop-Foundation §1).
                    _mkIsCreated = _mkMgrType.GetProperty("IsCreated",
                        BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                    _mkEffectsField = StellarInterop.FindPropertyUp(_mkMgrType, "sceneMarkEffects_");   // IL2CPP field = property
                }
                if (McDiag.Logs) McDiag.Info($"[MechMinimap] markers: ZIndicatorMgr={_mkMgrType != null} isCreated={_mkIsCreated != null} sceneMarkEffects_={_mkEffectsField != null}");
            }
            if (_mkMgrType == null || _mkEffectsField == null) return;

            if (_mkDict == null)
            {
                if (_mkIsCreated != null && _mkIsCreated.GetValue(null) is bool created && !created) return;
                var mgr = StellarInterop.GetSingleton(_mkMgrType);
                var dict = mgr != null ? _mkEffectsField.GetValue(mgr) : null;
                if (dict == null) return;
                if (_mkContainsKey == null)
                {
                    var dt = dict.GetType();
                    _mkDictCount = dt.GetProperty("Count");
                    _mkGetItem = dt.GetProperty("Item")?.GetGetMethod();
                    foreach (var m in dt.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        if (m.Name == "ContainsKey" && m.GetParameters().Length == 1) { _mkContainsKey = m; break; }
                    if (McDiag.Logs) McDiag.Info($"[MechMinimap] markers dict: count={_mkDictCount != null} containsKey={_mkContainsKey != null} item={_mkGetItem != null}");
                }
                _mkDict = dict;
            }
            if (_mkDictCount == null || _mkContainsKey == null || _mkGetItem == null) return;

            int count = _mkDictCount.GetValue(_mkDict) is int c ? c : 0;
            if (count <= 0) return;                                             // common case: nothing placed
            for (int t = 1; t <= MarkTypeCount && outList.Count < count; t++)
            {
                var arg = _mkKeyArgs[t];
                if (!(_mkContainsKey.Invoke(_mkDict, arg) is bool has && has)) continue;
                var info = _mkGetItem.Invoke(_mkDict, arg);
                if (info == null) continue;
                _mkInfoRoot ??= StellarInterop.FindPropertyUp(info.GetType(), "Root");
                // Unity null check: the effect root can be destroyed (scene unload / effect recycle) before the dict entry goes.
                if (_mkInfoRoot?.GetValue(info) is GameObject root && root != null)
                    outList.Add((t - 1, root.transform.position));
            }
        }
        catch (Exception ex) { LogErrOnce("markers: " + (ex.InnerException?.Message ?? ex.Message)); }
    }
}
