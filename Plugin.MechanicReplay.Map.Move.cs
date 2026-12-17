using System;
using System.Collections.Generic;
using System.Globalization;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — raid map SPIKE: the loaded arena is MOVED onto the replay (approved prototype 2026-12-17,
// `_scratch/prototypes/rm-replay-freecam-APPROVED.html`: "Loaded · around the replay") ─────────────────────────────────
//
// The scene loads at its own world coordinates (arena centre (0, floor 350, 0) — far from town). Each ROOT GameObject of
// every scene we loaded is shifted by delta = RpAnchorEff − (0, TeFloorY, 0): the SAME mapping the rings and summons use
// (World.cs / Players.cs: anchor + (pos − (0, 350, 0))), so map, rings and players line up. Each root remembers the offset
// already applied to it, so an anchor change ("My position", "Lift above town") moves it by the DIFFERENCE only, and a
// scene scanned later than another still gets the full offset.
// ⚠️ Static batching: renderers baked into a static batch draw a combined mesh in WORLD space — moving their transform
// does not move what is drawn. Not fixed here (spike): the first move logs how many renderers are static-batched plus one
// static-batched and one normal sample's bounds.center before / after the move (same frame and next frame), so the log
// shows whether the arena actually moved. Occlusion data and light probes of the raid scene are world-space too (unknown).
// Cost: cold only — once per scene load and once per anchor change (a handful of root Transforms, ≤ 2 GetComponentsInChildren
// per root for the one-time diagnostics). Nothing per tick.
public sealed partial class Plugin
{
    private readonly List<Transform> _rpMapRoots = new();
    private readonly List<Vector3> _rpMapRootOff = new();     // offset already applied, per root (same index)
    private bool _rpMapDiagDone;
    private Renderer? _rpMapSampleStatic, _rpMapSampleDyn;

    private static readonly Vector3 RpMapArenaCentre = new(0f, MechanicCalloutTracker.TeFloorY, 0f);

    private void RpMapTrackRoots(Il2CppReferenceArray<GameObject> roots)
    {
        for (int r = 0; r < roots.Length; r++)
        {
            var root = roots[r];
            if (root == null) continue;
            _rpMapRoots.Add(root.transform);
            _rpMapRootOff.Add(Vector3.zero);
        }
    }

    private void RpMapForgetRoots()
    {
        _rpMapRoots.Clear(); _rpMapRootOff.Clear();
        _rpMapDiagDone = false; _rpMapSampleStatic = null; _rpMapSampleDyn = null;
    }

    /// <summary>Moves every tracked root so the arena centre sits on the effective anchor. Cold: scene scanned, "My
    /// position", "Lift above town". A no-op with no map loaded.</summary>
    private void RpMapApplyOffset(string why)
    {
        if (_rpMapRoots.Count == 0 || _rpMap is not (RpMapState.Loading or RpMapState.Loaded)) return;
        if (!_rpHasAnchor) { _services.Log.Warning($"[MechMap] not moved ({why}): no replay anchor (my position unknown)"); return; }
        try
        {
            if (!_rpMapDiagDone) RpMapDiagPick();
            string before = RpMapSampleText();
            Vector3 want = RpAnchorEff - RpMapArenaCentre;
            int moved = 0;
            Vector3 last = Vector3.zero;
            for (int i = 0; i < _rpMapRoots.Count; i++)
            {
                var t = _rpMapRoots[i];
                if (t == null) continue;                       // destroyed (Unity null)
                Vector3 d = want - _rpMapRootOff[i];
                if (d.sqrMagnitude < 1e-6f) continue;
                t.position += d;
                _rpMapRootOff[i] = want;
                last = d; moved++;
            }
            if (moved == 0) return;
            _services.Log.Info($"[MechMap] moved by {V(last)} ({why}): {moved} root(s), arena centre now at {V(RpAnchorEff)}" +
                               $" (offset {V(want)}); sample bounds before {before}, after {RpMapSampleText()}");
            _services.Framework.Post(() =>
            {
                if (_rpMapRoots.Count > 0) _services.Log.Info($"[MechMap] sample bounds next frame ({why}): {RpMapSampleText()}");
            });
        }
        catch (Exception ex) { _services.Log.Warning($"[MechMap] move failed ({why}): {ex.InnerException?.Message ?? ex.Message}"); }
    }

    // One-time: how many renderers are static-batched, and one static-batched + one normal sample to watch across moves.
    private void RpMapDiagPick()
    {
        _rpMapDiagDone = true;
        if (_rpMapRendererType == null) return;
        int total = 0, statics = 0;
        foreach (var t in _rpMapRoots)
        {
            if (t == null) continue;
            var comps = t.gameObject.GetComponentsInChildren(_rpMapRendererType, true);
            for (int c = 0; c < comps.Length; c++)
            {
                var r = comps[c]?.TryCast<Renderer>();
                if (r == null) continue;
                total++;
                bool st = r.isPartOfStaticBatch;
                if (st) statics++;
                if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (st) _rpMapSampleStatic ??= r;
                else _rpMapSampleDyn ??= r;
            }
        }
        _services.Log.Info($"[MechMap] renderers {total}, static-batched {statics}" +
                           (statics > 0 ? " — static-batched meshes may NOT follow the move (combined world-space mesh)" : ""));
    }

    private string RpMapSampleText()
        => $"static-batched {RpMapBoundsText(_rpMapSampleStatic)} · normal {RpMapBoundsText(_rpMapSampleDyn)}";

    private static string RpMapBoundsText(Renderer? r)
    {
        try { return r == null ? "n/a" : $"\"{r.gameObject.name}\" {V(r.bounds.center)}"; }
        catch { return "gone"; }
    }

    private static string V(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"({v.x:0.0}, {v.y:0.0}, {v.z:0.0})");
}
