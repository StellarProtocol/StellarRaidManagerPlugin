using System;
using System.Reflection;
using System.Text;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — LINK LINES drawn with the GAME'S OWN line prefab (Links.cs owns pairing / pool / gating) ──────────
//
// User feedback 12-20: our crossed-quad beams "don't look like the real ones" (real raid: a bright yellow glowing,
// lightning-like beam). Buff 829438's LineRendererData names the prefab (lineFxpath
// `effect/monster/shuangzijiaoyang/p_fx_huanhuaboss_light_xushi_line`, attach `ep_buff01_point` on both ends). The game's
// own path (ZLineRendererShowInfo → an EffectContext of type Line with entity-bound EndPointInfo) stays unusable for us
// (no entities, EffectContext.Rent = TempStruct), so we spawn the SAME prefab as a plain effect with the helper every other
// replay effect uses — ZEffectManager.AddWeaponEffect(start model, Default, path, "ep_buff01_point", …) (Runes.cs
// _rpFxAddAt) — one per shown link, and drive its end points ourselves:
//   • the prefab has LineRenderer(s) (expected: line prefabs carry a ZEffectLineCtrl whose `lines_` are LineRenderers)
//     → useWorldSpace = true, keep the prefab's own positionCount (interior points lerped), material and width;
//     positions = start model's ep_buff01_point → end model's ep_buff01_point (world), else the chest points of Links.cs.
//   • no LineRenderer but some Renderer (a stretched mesh / particle beam) → the effect root looks at the end point and
//     its local +Z is scaled to the distance (1 m default length ASSUMED — logged).
// ZEffectLineCtrl.Update (refreshLineEffect) may rewrite the positions every frame. We do not know that offline, so the
// 10 Hz tick checks that the first line still holds OUR first point; if it does not, every ZEffectLineCtrl on our links
// is disabled (enabled = false, logged once) and re-enabled before the effect goes back to the game's pool, together with
// the original useWorldSpace / positionCount (stretch: localRotation / localScale) — a pooled effect must never return
// changed.
// FALLBACK to Links.cs's own beams (logged once per load, with the reason): the effect helper is unbound,
// AddWeaponEffect throws / returns 0, the first effect reports ELoadErr or vanishes before it loads, nothing loaded
// within RpLnTryMs of the first spawn, or the loaded prefab has no renderer at all.
// The prefab's structure (children + component types, LineRenderer settings, ZEffectLineCtrl fields) is logged ONCE.
// Performance (§7): spawns / removals only when a link starts / ends (≤ RpLnPerTick a tick); the per-frame pass reads two
// cached transforms and writes ≤ positionCount points per line only past the 2 mm epsilon; bone lookups (name walk) are
// cold, ≤ 1 Hz, ≤ RpLnBoneTries per end; nothing allocates per frame.
public sealed partial class Plugin
{
    private const int RpLnTry = 0, RpLnGame = 1, RpLnOwn = 2;
    private const string RpLnFxPath = "effect/monster/shuangzijiaoyang/p_fx_huanhuaboss_light_xushi_line";
    private const string RpLnPoint = "ep_buff01_point";
    private const long RpLnTryMs = 2000, RpLnBoneRetryMs = 1000;
    private const int RpLnBoneTries = 5;

    private sealed partial class RpLnSlot
    {
        public long Fx;                                         // game effect uid (0 = none)
        public object? FxOn, EndOn;                             // the models the effect / the end bone belong to
        public GameObject? FxGo;
        public bool Hooked;                                     // loaded + inspected + driven
        public LineRenderer[]? Lr;
        public int[]? LrN;                                      // point count we drive per line (the prefab's own, ≥ 2)
        public bool[]? LrWorld;                                 // original useWorldSpace (restored before removal)
        public int[]? LrCount;                                  // original positionCount
        public Vector3 RootScale; public Quaternion RootRot;   // stretch mode: originals
        public Transform? StartT, EndT;
        public long BoneAt; public int BoneTries;
        public Behaviour[]? Ctrl;                               // ZEffectLineCtrl(s) we disabled (re-enabled before removal)
    }

    private int _rpLnMode;                                      // RpLnTry → RpLnGame (confirmed) | RpLnOwn (fallback)
    private long _rpLnTryAt;
    private bool _rpLnStructLogged, _rpLnCtrlOff, _rpLnStretch, _rpLnMgcTried;
    private static Il2CppSystem.Type? _rpLnCtrlType;
    private static Type? _rpLnCtrlManaged;
    private static bool _rpLnCtrlTried;

    // ── 10 Hz (from RpLinksTick while not on our own beams) ─────────────────────────────────────────────────────────
    private void RpLnGameTick()
    {
        if (!RpFxBind() || _rpFxAddAt == null || _rpFxStatus == null || _rpFxGo == null) { RpLnFallback("effect helper unavailable"); return; }
        var mgr = StellarInterop.GetSingleton(_rpFxMgrType!);
        if (mgr == null) return;
        long now = Environment.TickCount64;
        int t = (int)_rpT, spawned = 0;
        for (int s = 0; s < RpLnMax; s++) _rpLn[s].Seen = false;
        for (int i = 0; i < _rpLnA.Length; i++)
        {
            if (_rpLnStart[i] > t) break;                      // start order: the rest lies in the future
            if (t >= _rpLnEnd[i] || !RpLnEnds(i, out _, out _)) continue;
            object start = _rpAct[_rpLnA[i]].Model!;
            int at = RpLnFind(i);
            if (at >= 0)
            {
                var cur = _rpLn[at];
                if (cur.Fx != 0 && ReferenceEquals(cur.FxOn, start)) { cur.Seen = true; continue; }
                RpLnGameDrop(cur, mgr);                        // the start model was replaced: respawn on the new one
                cur.Link = -1;
            }
            if (spawned >= RpLnPerTick) continue;
            int free = RpLnFree();
            if (free < 0) continue;                            // pool full: shown once one ends
            long uid;
            bool blk;
            try { uid = RpFxAddGuarded(mgr, start, RpLnFxPath, RpLnPoint, Vector3.zero, Quaternion.identity, "link line", out blk); }   // FxGuard.cs
            catch (Exception ex) { RpLnFallback($"AddWeaponEffect failed: {ex.InnerException?.Message ?? ex.Message}"); return; }
            if (blk) continue;                                 // paused / cap / known failure: not now
            spawned++;
            if (uid == 0) { RpLnFallback("AddWeaponEffect returned no effect"); return; }
            if (_rpLnTryAt == 0) _rpLnTryAt = now;
            var sl = _rpLn[free];
            sl.Link = i; sl.Seen = true; sl.Fx = uid; sl.FxOn = start;
            sl.A = sl.B = new Vector3(float.NaN, 0f, 0f);
            if (!_rpLnLogged)
            {
                _rpLnLogged = true;
                _services.Log.Info($"[MechReplay] link lines: first game line spawned on {_rpAct[_rpLnA[i]].Name} → {_rpAct[_rpLnB[i]].Name} (uid {uid})");
            }
        }
        bool anyHooked = false;
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Link < 0) continue;
            if (!sl.Seen) { RpLnGameDrop(sl, mgr); sl.Link = -1; continue; }
            if (sl.Fx == 0) continue;
            int st;
            try { st = _rpFxStatus(mgr, sl.Fx); } catch { st = -1; }
            if (sl.Hooked)
            {
                if (st == -1 || sl.FxGo == null) { RpLnGameDrop(sl, mgr); sl.Link = -1; continue; }   // gone: next tick respawns
                anyHooked = true;
                RpLnBones(sl, now);
                RpLnCheckOwned(sl);
                continue;
            }
            if (st == 3) { if (!RpLnHook(sl, mgr)) return; anyHooked |= sl.Hooked; }
            else if (st == 4 || st == -1)
            {
                if (_rpLnMode == RpLnTry) { RpLnFallback(st == 4 ? "the prefab failed to load (ELoadErr)" : "the effect vanished before it loaded"); return; }
                RpLnGameDrop(sl, mgr); sl.Link = -1;           // confirmed mode: a one-off loss — respawn next tick
            }
        }
        if (_rpLnMode == RpLnTry && !anyHooked && _rpLnTryAt != 0 && now - _rpLnTryAt > RpLnTryMs)
            RpLnFallback($"nothing loaded within {RpLnTryMs / 1000} s of the first spawn");
    }

    // Per frame while playing (RpLinksMove): the driven lines follow the two models.
    private void RpLnGameMove()
    {
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Link < 0 || !sl.Hooked || !RpLnGameEnds(sl, out var a, out var b)) continue;
            RpLnGamePlace(sl, a, b);
        }
    }

    // ep_buff01_point of both models when found, else Links.cs's chest points.
    private bool RpLnGameEnds(RpLnSlot sl, out Vector3 a, out Vector3 b)
    {
        if (!RpLnEnds(sl.Link, out a, out b)) return false;
        if (sl.StartT != null) a = sl.StartT.position;
        if (sl.EndT != null) b = sl.EndT.position;
        return true;
    }

    private void RpLnGamePlace(RpLnSlot sl, Vector3 a, Vector3 b)
    {
        if ((a - sl.A).sqrMagnitude < RpLnMoveEps * RpLnMoveEps && (b - sl.B).sqrMagnitude < RpLnMoveEps * RpLnMoveEps) return;
        sl.A = a; sl.B = b;
        try
        {
            if (sl.Lr != null)
            {
                for (int k = 0; k < sl.Lr.Length; k++)
                {
                    var lr = sl.Lr[k];
                    if (lr == null) continue;
                    int n = sl.LrN![k];
                    if (lr.positionCount != n) lr.positionCount = n;
                    for (int p = 0; p < n; p++) lr.SetPosition(p, Vector3.Lerp(a, b, p / (float)(n - 1)));
                }
                return;
            }
            var tr = sl.FxGo!.transform;                       // stretch: root at a, +Z toward b, length on local Z
            var d = b - a;
            float len = d.magnitude;
            tr.position = a;
            if (len > 1e-3f) tr.rotation = Quaternion.LookRotation(d / len, Vector3.up);
            var parent = tr.parent;
            float pz = parent != null ? Math.Max(1e-3f, parent.lossyScale.z) : 1f;
            tr.localScale = new Vector3(sl.RootScale.x, sl.RootScale.y, Math.Max(len, 1e-3f) / pz);
        }
        catch { }
    }

    // First load of a slot's effect: inspect, remember originals, switch to world space. False = fell back.
    private bool RpLnHook(RpLnSlot sl, object mgr)
    {
        GameObject? go = null;
        try { go = _rpFxGo!(mgr, sl.Fx) as GameObject; } catch { }
        if (go == null) return true;                           // loaded but no GameObject yet: next tick
        var lrs = go.GetComponentsInChildren<LineRenderer>(true);
        int renderers = go.GetComponentsInChildren<Renderer>(true).Length;
        if (!_rpLnStructLogged) { _rpLnStructLogged = true; RpLnLogStructure(go, lrs); }
        if (lrs.Length == 0 && renderers == 0) { RpLnFallback("the loaded prefab has no renderer"); return false; }
        sl.FxGo = go;
        if (lrs.Length > 0)
        {
            int c = lrs.Length;
            sl.Lr = new LineRenderer[c]; sl.LrN = new int[c]; sl.LrWorld = new bool[c]; sl.LrCount = new int[c];
            for (int k = 0; k < c; k++)
            {
                var lr = lrs[k];
                sl.Lr[k] = lr;
                sl.LrWorld[k] = lr.useWorldSpace;
                sl.LrCount[k] = lr.positionCount;
                sl.LrN[k] = Math.Max(2, lr.positionCount);
                lr.useWorldSpace = true;
            }
        }
        else
        {
            sl.Lr = null;
            sl.RootScale = go.transform.localScale;
            sl.RootRot = go.transform.localRotation;
        }
        if (_rpLnCtrlOff) RpLnCtrlSet(sl, false);
        sl.Hooked = true;
        sl.A = sl.B = new Vector3(float.NaN, 0f, 0f);
        RpLnBones(sl, Environment.TickCount64);
        if (_rpLnMode == RpLnTry)
        {
            _rpLnMode = RpLnGame;
            _rpLnStretch = sl.Lr == null;
            _services.Log.Info($"[MechReplay] link lines: game prefab '{RpLnFxPath}' → driving " +
                               (sl.Lr != null ? $"LineRenderer ({sl.Lr.Length} line(s), world space, prefab points / width / material kept)"
                                              : "mesh stretch (root looks at the end, local +Z scaled to the distance — 1 m default length ASSUMED)"));
        }
        if (RpLnGameEnds(sl, out var a, out var b)) RpLnGamePlace(sl, a, b);
        return true;
    }

    // ZEffectLineCtrl may rewrite the points every frame; if our first point is no longer there, disable it on our links.
    private void RpLnCheckOwned(RpLnSlot sl)
    {
        if (_rpLnCtrlOff || sl.Lr == null || sl.Lr.Length == 0 || float.IsNaN(sl.A.x)) return;
        var lr = sl.Lr[0];
        if (lr == null) return;
        bool world = lr.useWorldSpace;
        int n = lr.positionCount;
        Vector3 p0 = n > 0 ? lr.GetPosition(0) : default;
        if (world && n == sl.LrN![0] && (p0 - sl.A).sqrMagnitude < 1e-4f) return;
        _rpLnCtrlOff = true;
        int found = 0;
        for (int s = 0; s < RpLnMax; s++)
        {
            var o = _rpLn[s];
            if (!o.Hooked || o.Lr == null) continue;
            found += RpLnCtrlSet(o, false);
            for (int k = 0; k < o.Lr.Length; k++) if (o.Lr[k] != null) o.Lr[k].useWorldSpace = true;
            o.A = o.B = new Vector3(float.NaN, 0f, 0f);         // rewrite on the next move / tick
            if (RpLnGameEnds(o, out var a, out var b)) RpLnGamePlace(o, a, b);
        }
        _services.Log.Info($"[MechReplay] link lines: our end points were overwritten (useWorldSpace {world}, {n} point(s), p0 {p0}) — " +
                           $"{found} ZEffectLineCtrl component(s) on our links disabled (re-enabled before removal)");
    }

    // Disable: every ZEffectLineCtrl under the effect that is enabled now (remembered on the slot). Enable: exactly those.
    private int RpLnCtrlSet(RpLnSlot sl, bool enabled)
    {
        if (enabled)
        {
            int back = 0;
            if (sl.Ctrl != null)
                foreach (var b in sl.Ctrl) { try { if (b != null) { b.enabled = true; back++; } } catch { } }
            sl.Ctrl = null;
            return back;
        }
        if (sl.FxGo == null || sl.Ctrl != null || !RpLnCtrlResolve()) return 0;
        var off = new System.Collections.Generic.List<Behaviour>(2);
        try
        {
            var comps = sl.FxGo.GetComponentsInChildren(_rpLnCtrlType!, true);
            for (int i = 0; i < comps.Length; i++)
                if (comps[i]?.TryCast<Behaviour>() is { enabled: true } b) { b.enabled = false; off.Add(b); }
        }
        catch { }
        sl.Ctrl = off.ToArray();
        return off.Count;
    }

    private static bool RpLnCtrlResolve()
    {
        if (!_rpLnCtrlTried)
        {
            _rpLnCtrlTried = true;
            _rpLnCtrlManaged = StellarInterop.FindType("Panda.ZEffect.ZEffectLineCtrl");
            try { _rpLnCtrlType = _rpLnCtrlManaged != null ? Il2CppType.From(_rpLnCtrlManaged, false) : null; } catch { _rpLnCtrlType = null; }
        }
        return _rpLnCtrlType != null;
    }

    // Cold: find ep_buff01_point under each model (≤ 1 Hz, ≤ RpLnBoneTries per end; the model may still be loading).
    private void RpLnBones(RpLnSlot sl, long now)
    {
        var endModel = sl.Link >= 0 && _rpLnB[sl.Link] < _rpAct.Length ? _rpAct[_rpLnB[sl.Link]].Model : null;
        if (!ReferenceEquals(sl.EndOn, endModel)) { sl.EndOn = endModel; sl.EndT = null; sl.BoneTries = 0; sl.BoneAt = 0; }
        if ((sl.StartT != null && sl.EndT != null) || sl.BoneTries >= RpLnBoneTries || now < sl.BoneAt) return;
        sl.BoneAt = now + RpLnBoneRetryMs;
        sl.BoneTries++;
        if (sl.StartT == null && sl.FxOn != null) sl.StartT = RpLnBone(sl.FxOn);
        if (sl.EndT == null && endModel != null) sl.EndT = RpLnBone(endModel);
        if (sl.StartT != null || sl.EndT != null) sl.A = sl.B = new Vector3(float.NaN, 0f, 0f);
    }

    private Transform? RpLnBone(object model)
    {
        if (_rpTownUGo == null && !_rpLnMgcTried)
        {
            _rpLnMgcTried = true;                              // the same ModelGoComp.UGo binding Hide town uses
            try
            {
                _rpTownMgcType ??= StellarInterop.FindType("Panda.ZGame.ModelGoComp");
                _rpTownUGo = _rpTownMgcType?.GetProperty("UGo", BindingFlags.Public | BindingFlags.Instance);
            }
            catch { }
        }
        try
        {
            var go = RpTownModelGo(model, out _);
            return go != null ? RpLnFindChild(go.transform, 0) : null;
        }
        catch { return null; }
    }

    private static Transform? RpLnFindChild(Transform t, int depth)
    {
        if (t.name == RpLnPoint) return t;
        if (depth > 32) return null;
        for (int i = 0; i < t.childCount; i++)
            if (RpLnFindChild(t.GetChild(i), depth + 1) is { } hit) return hit;
        return null;
    }

    /// <summary>Removes one slot's game effect, restoring what we changed first (pooled objects go back as they came).</summary>
    private void RpLnGameDrop(RpLnSlot sl, object? mgr)
    {
        if (sl.Fx == 0) return;
        if (sl.Hooked && sl.FxGo != null)
        {
            try
            {
                RpLnCtrlSet(sl, true);
                if (sl.Lr != null)
                    for (int k = 0; k < sl.Lr.Length; k++)
                    {
                        var lr = sl.Lr[k];
                        if (lr == null) continue;
                        lr.useWorldSpace = sl.LrWorld![k];
                        lr.positionCount = sl.LrCount![k];
                    }
                else { sl.FxGo.transform.localRotation = sl.RootRot; sl.FxGo.transform.localScale = sl.RootScale; }
            }
            catch { }
        }
        RpKeepForgetFx(sl.Fx);                                 // Map.Town.Keep.cs: layers back before it is pooled
        try
        {
            mgr ??= _rpFxMgrType != null ? StellarInterop.GetSingleton(_rpFxMgrType) : null;
            if (mgr != null) _rpFxRemove!(mgr, sl.Fx);
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] link line RemoveEffect failed: {ex.InnerException?.Message ?? ex.Message}"); }
        sl.Fx = 0; sl.FxOn = sl.EndOn = null; sl.FxGo = null; sl.Hooked = false;
        sl.Lr = null; sl.LrN = null; sl.LrWorld = null; sl.LrCount = null;
        sl.StartT = sl.EndT = null; sl.BoneAt = 0; sl.BoneTries = 0;
    }

    // Game lines unusable: remove what we spawned, log the reason once per load, Links.cs draws its own beams from now on.
    private void RpLnFallback(string why)
    {
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Fx == 0) continue;
            RpLnGameDrop(sl, null);
            sl.Link = -1;
        }
        _rpLnMode = RpLnOwn;
        _rpLnLogged = false;                                   // the own-beam "first drawn" line logs too
        _services.Log.Info($"[MechReplay] link lines: fallback to own beams ({why})");
    }

    // Once per session: what the prefab is made of (children + component types, LineRenderer / ZEffectLineCtrl settings).
    private void RpLnLogStructure(GameObject go, Il2CppArrayBase<LineRenderer> lrs)
    {
        var sb = new StringBuilder(512);
        try
        {
            var trs = go.GetComponentsInChildren<Transform>(true);
            sb.Append(trs.Length).Append(" transform(s): ");
            for (int i = 0; i < trs.Length && i < 24; i++)
            {
                var tr = trs[i];
                if (i > 0) sb.Append("; ");
                sb.Append(tr.name).Append(tr.gameObject.activeSelf ? "" : " (off)").Append(" [");
                var cs = tr.GetComponents<Component>();
                for (int k = 0; k < cs.Length; k++)
                {
                    if (cs[k] == null) continue;
                    if (k > 0) sb.Append(", ");
                    sb.Append(cs[k].GetIl2CppType().Name);
                }
                sb.Append(']');
            }
            if (trs.Length > 24) sb.Append("; …");
            for (int k = 0; k < lrs.Length; k++)
            {
                var lr = lrs[k];
                sb.Append(" | LineRenderer '").Append(lr.name).Append("': ").Append(lr.positionCount).Append(" pt, world ").Append(lr.useWorldSpace)
                  .Append(", width ").Append(lr.startWidth.ToString("0.###")).Append('→').Append(lr.endWidth.ToString("0.###"))
                  .Append(" ×").Append(lr.widthMultiplier.ToString("0.###"))
                  .Append(", loop ").Append(lr.loop).Append(", material '").Append(lr.sharedMaterial != null ? lr.sharedMaterial.name : "none").Append('\'');
            }
            RpLnLogCtrl(go, sb);
        }
        catch (Exception ex) { sb.Append(" (inspection stopped: ").Append(ex.Message).Append(')'); }
        _services.Log.Info($"[MechReplay] link lines: game prefab '{RpLnFxPath}' → {sb}");
    }

    private void RpLnLogCtrl(GameObject go, StringBuilder sb)
    {
        if (!RpLnCtrlResolve() || _rpLnCtrlManaged == null) { sb.Append(" | ZEffectLineCtrl type n/a"); return; }
        var comps = go.GetComponentsInChildren(_rpLnCtrlType!, true);
        sb.Append(" | ZEffectLineCtrl ×").Append(comps.Length);
        if (comps.Length == 0) return;
        try
        {
            var ctrl = Activator.CreateInstance(_rpLnCtrlManaged, comps[0].Pointer);
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            foreach (var n in new[] { "lengthType_", "length_", "radius_", "isCurve_", "sampleCount_", "lifeTime_", "starChangeTime_", "isHate_" })
                sb.Append(", ").Append(n).Append('=').Append(_rpLnCtrlManaged.GetProperty(n, F)?.GetValue(ctrl)?.ToString() ?? "?");
            var lines = _rpLnCtrlManaged.GetProperty("lines_", F)?.GetValue(ctrl);
            sb.Append(", lines_=").Append(lines?.GetType().GetProperty("Count")?.GetValue(lines)?.ToString() ?? "?");
        }
        catch (Exception ex) { sb.Append(" (fields unreadable: ").Append(ex.InnerException?.Message ?? ex.Message).Append(')'); }
    }
}
