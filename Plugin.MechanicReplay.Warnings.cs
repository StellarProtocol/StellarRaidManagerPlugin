using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Warnings: the recorded red danger areas on the replay floor ───────────────────
//
// 2026-12-21: the FIRST choice is now the GAME'S OWN decal prefab (Plugin.MechanicReplay.Warnings.Game.cs — the
// `p_fx_yujing_*` prefab spawned with AddWeaponEffect on an invisible carrier, its shader parameters set through the
// game's EffectBinder_Runtime.SetWarningParam or a MaterialPropertyBlock). The flat meshes below are the automatic
// FALLBACK when that route can't run (prefab not loaded within 2 s, carrier model not loaded, every parameter route
// failed — logged once with the reason). Both share the pose rule (RpWnPose), the slot pool and the 10 Hz state loop.
//
// WHY OUR OWN DRAWING (the original reasoning, still the fallback): the game's telegraph is a POOLED ZWarningEffectShowInfo that only lives
// inside a host's show component (ZShow → NormalShowComp.warningEffect → ShowInfo.Init → private createSingleWarning /
// createSectorArrow / createBoxArrow), and the sector angle / colours / breathing are material parameters those private
// create* methods set on the `p_fx_yujing_*` prefab — there is no public "warning at (pos, yaw, size, time)" call, our local
// models have no entity behind them, and the box kind (WarningType 0) is an invisible marker in game anyway
// (Boss-Telegraph-Geometry.md). Spawning just the prefab (ZEffectManager.PlayAttackAreaEffect(path, x, y, z, radius, time))
// would lose the sector angle → wrong shapes. So each recorded `warn` (MechReplayLoader.Events.cs) is a flat mesh of our
// own: red translucent fill + a brighter rim, Sprites/Default (vertex colours; proven in MinimalNameplate), no collider.
// Shape (Boss-Telegraph-Geometry.md, in-game confirmed for sectors): WarningType 1 = a fan of SectorRange × 360° centred on
// the facing (SectorRange 1 = a full circle), radius = scale_.x / 2 (the recorded scale is the DIAMETER for circles and
// fans — Mechanic-Callouts.md quick reference, confirmed by hit distances); WarningType 0 = a box scale_.x wide and scale_.z long,
// running FORWARD from the anchor (INFERRED — BoxDiffuseType is not recorded). Other / unknown types → a circle.
// Place: the HOST's recorded position at the warning's start (the ShowInfo belongs to its host — 829524 / 829525 / 829517
// sit on players while the boss casts them), else the recorded caster pose; + offset_ turned by the yaw; 6 cm above it.
// Yaw: FixRot → the recorded caster yaw, else the host's yaw at the start, else the recorded yaw. Fixed for the warning's
// life (not re-read while it runs). Same transform as everything else: RpAnchorEff + (recorded − _rpCentre).
// Lifetime: state-based at 10 Hz — a warning shows while T ≤ replay time < T + dur (a seek / scrub out of the range hides it
// on the next tick), pooled GameObjects (≤ RpWnMax, ≤ RpWnPerTick new per tick), unit meshes cached per shape. Destroyed on
// Unload / window close / scene change / Developer Mode off / dispose (UnloadReplay → RpWarningsClear); meshes + material
// with the window (RpWarningsDispose). Hide town keeps them drawn (Map.Town.Keep.cs RpWarningsKeepMark).
// Performance (§7): binary search for the first warning that can still be live (T ≥ t − WarnMaxMs), int compares, no
// allocation per tick (a mesh is built once per shape, a GameObject once per pool slot).
public sealed partial class Plugin
{
    private const int   RpWnMax = 24, RpWnPerTick = 6;
    private const float RpWnLift = 0.06f, RpWnRim = 0.05f;
    private static readonly Color RpWnFill = new(1f, 0.16f, 0.12f, 0.30f), RpWnEdge = new(1f, 0.30f, 0.22f, 0.90f);

    private sealed partial class RpWnSlot { public GameObject? Go; public MeshFilter? Mf; public int Warn = -1; public bool Seen; }
    private readonly RpWnSlot[] _rpWn = RpWnSlots();
    private static RpWnSlot[] RpWnSlots() { var a = new RpWnSlot[RpWnMax]; for (int i = 0; i < a.Length; i++) a[i] = new RpWnSlot(); return a; }
    private readonly Dictionary<int, Mesh> _rpWnMesh = new();          // shape key → unit mesh
    private Material? _rpWnMat;
    private bool _rpWnMatTried, _rpWnLogged;

    // ── 10 Hz (ReplayTick) ──────────────────────────────────────────────────────────────────────────────────────────
    private void RpWarningsTick()
    {
        var warns = _rp?.Warns;
        if (warns == null || warns.Length == 0 || !_rpWarnings || !_rpHasAnchor || !_devMode) { RpWarningsHide(); return; }
        int t = (int)_rpT, spawned = 0;
        if (RpWnGameTick(warns, t)) return;                       // Warnings.Game.cs: the game's decal (or waiting for its carrier)
        if (!RpWnMaterial()) return;
        for (int s = 0; s < RpWnMax; s++) _rpWn[s].Seen = false;
        for (int i = RpWnFirst(warns, t - _rp!.WarnMaxMs); i < warns.Length; i++)
        {
            ref readonly var w = ref warns[i];
            if (w.T > t) break;
            if (t >= w.T + w.DurMs) continue;
            int at = RpWnFind(i);
            if (at >= 0) { _rpWn[at].Seen = true; continue; }
            if (spawned >= RpWnPerTick) continue;
            int free = RpWnFree();
            if (free < 0) continue;                                   // all slots busy: shown once one ends
            if (RpWnPlace(_rpWn[free], in w)) { _rpWn[free].Warn = i; _rpWn[free].Seen = true; spawned++; }
        }
        for (int s = 0; s < RpWnMax; s++)
        {
            var sl = _rpWn[s];
            if (sl.Warn < 0 || sl.Seen) continue;
            sl.Warn = -1;
            if (sl.Go != null) sl.Go.SetActive(false);
        }
    }

    // First index with T ≥ t (binary search; the array is sorted by T).
    private static int RpWnFirst(ReplayWarn[] w, int t)
    {
        int lo = 0, hi = w.Length;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (w[mid].T < t) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private int RpWnFind(int warn)
    {
        for (int s = 0; s < RpWnMax; s++) if (_rpWn[s].Warn == warn) return s;
        return -1;
    }

    private int RpWnFree()
    {
        for (int s = 0; s < RpWnMax; s++) if (_rpWn[s].Warn < 0) return s;
        return -1;
    }

    // Pose + shape onto one pooled GameObject. False = no place for it (no host sample and no recorded pose).
    private bool RpWnPlace(RpWnSlot sl, in ReplayWarn w)
    {
        if (!RpWnPose(in w, out var at, out float yaw, out bool hostRec)) return false;
        var rot = Quaternion.Euler(0f, yaw, 0f);
        at += new Vector3(0f, RpWnLift, 0f);
        bool box = w.Type == 0;
        float sector = w.Type == 1 ? w.Sector : 1f;
        var mesh = RpWnMeshFor(box, sector);
        try
        {
            if (sl.Go == null)                                        // first use of this slot (or Unity destroyed it)
            {
                sl.Go = new GameObject("RM_ReplayWarning") { hideFlags = HideFlags.DontSave };
                sl.Mf = sl.Go.AddComponent<MeshFilter>();
                var mr = sl.Go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = _rpWnMat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
            sl.Mf!.sharedMesh = mesh;
            var tr = sl.Go.transform;
            tr.position = at;
            tr.rotation = rot;
            // Box: width × length as recorded. Fan / circle: the recorded scale is the DIAMETER (KB quick reference, matched
            // by the recorded hit distances) and the unit fan mesh has radius 1 → half of it on both axes.
            tr.localScale = box ? new Vector3(w.ScaleX, 1f, w.ScaleZ) : new Vector3(w.ScaleX * 0.5f, 1f, w.ScaleX * 0.5f);
            sl.Go.SetActive(true);
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] warning draw failed: {ex.Message} — Warnings off"); _rpWarnings = false; RpWarningsClear(); return false; }
        if (!_rpWnLogged)
        {
            _rpWnLogged = true;
            _services.Log.Info($"[MechReplay] warnings: first drawn = show {w.Show} type {w.Type} sector {w.Sector:0.##} size {w.ScaleX:0.#}×{w.ScaleZ:0.#} " +
                               $"for {w.DurMs} ms at ({at.x:0.0}, {at.y:0.0}, {at.z:0.0}) yaw {yaw:0} (host {(hostRec ? "recorded" : "not recorded → caster pose")})");
        }
        return true;
    }

    // World pose of a warning (no lift): the HOST's recorded position at its start, else the recorded caster pose; yaw =
    // FixRot → the recorded caster yaw, else the host's yaw; + offset_ turned by the yaw. False = nowhere to put it.
    private bool RpWnPose(in ReplayWarn w, out Vector3 at, out float yaw, out bool hostRec)
    {
        float x, y, z;
        yaw = float.NaN; at = default; hostRec = false;
        var host = w.Host != 0 ? _rp!.Ent(w.Host) : null;
        if (host != null && host.TrySample(w.T, out x, out y, out z, out float hy)) { hostRec = true; yaw = w.FixRot && w.HasPos ? w.Yaw : hy; }
        else if (w.HasPos) { x = w.PX; y = w.PY; z = w.PZ; }
        else return false;
        if (float.IsNaN(yaw)) yaw = w.HasPos ? w.Yaw : 0f;
        if (float.IsNaN(yaw)) yaw = 0f;
        at = RpAnchorEff + (new Vector3(x, y, z) - _rpCentre) + Quaternion.Euler(0f, yaw, 0f) * new Vector3(w.OffX, w.OffY, w.OffZ);
        return true;
    }

    private void RpWarningsHide()
    {
        object? mgr = null;
        for (int s = 0; s < RpWnMax; s++)
        {
            var sl = _rpWn[s];
            if (sl.Warn < 0) continue;
            sl.Warn = -1;
            if (sl.Uid != 0) RpWnGameRelease(sl, ref mgr);         // Warnings.Game.cs: the game decal goes back to its pool
            if (sl.Go != null) sl.Go.SetActive(false);
        }
    }

    /// <summary>Destroys the pooled warning objects (Unload and everything that ends the replay).</summary>
    private void RpWarningsClear()
    {
        object? mgr = null;
        for (int s = 0; s < RpWnMax; s++)
        {
            var sl = _rpWn[s];
            if (sl.Uid != 0) RpWnGameRelease(sl, ref mgr);         // Warnings.Game.cs
            if (sl.Go != null) { RpKeepForgetGo(sl.Go); try { UnityEngine.Object.Destroy(sl.Go); } catch { } }
            sl.Go = null; sl.Mf = null; sl.Warn = -1; sl.Seen = false;
        }
        RpWnCarrierDrop();                                         // Warnings.Game.cs: the invisible carrier model
    }

    /// <summary>With the window (plugin dispose path): the cached meshes and the material too.</summary>
    private void RpWarningsDispose()
    {
        RpWarningsClear();
        foreach (var m in _rpWnMesh.Values) { try { if (m != null) UnityEngine.Object.Destroy(m); } catch { } }
        _rpWnMesh.Clear();
        if (_rpWnMat != null) { try { UnityEngine.Object.Destroy(_rpWnMat); } catch { } }
        _rpWnMat = null; _rpWnMatTried = false;
        _rpWnGame = 0;                                             // Warnings.Game.cs: the next window tries the game decal again
    }

    // Hide town (Map.Town.Keep.cs): the shown warnings stay on the drawn layer (game decal effects or our meshes).
    private void RpWarningsKeepMark(long now)
    {
        for (int s = 0; s < RpWnMax; s++)
        {
            var sl = _rpWn[s];
            if (sl.Warn < 0) continue;
            if (sl.Uid != 0) RpKeepMark(null, sl.Uid, "warning", now);
            else if (sl.Go != null) RpKeepMarkGo(sl.Go, "warning", now);
        }
        if (_rpWnCarrier != null) RpKeepMark(_rpWnCarrier, 0, "warning carrier", now);
    }

    private bool RpWnMaterial()
    {
        if (_rpWnMat != null) return true;
        if (_rpWnMatTried) return false;
        _rpWnMatTried = true;
        foreach (var n in new[] { "Sprites/Default", "Hidden/Internal-Colored" })
        {
            var sh = Shader.Find(n);
            if (sh == null) continue;
            _rpWnMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave, renderQueue = 3000 };
            if (n.StartsWith("Hidden/", StringComparison.Ordinal))
            {   // Internal-Colored: alpha blend, both faces, no depth write
                _rpWnMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                _rpWnMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                _rpWnMat.SetInt("_Cull", (int)CullMode.Off);
                _rpWnMat.SetInt("_ZWrite", 0);
            }
            _services.Log.Info($"[MechReplay] warnings drawn with shader '{n}'");
            return true;
        }
        _services.Log.Warning("[MechReplay] warnings: no usable shader (Sprites/Default, Hidden/Internal-Colored) — Warnings off");
        return false;
    }

    // ── unit meshes (built once per shape) ────────────────────────────────────────────────────────────────────────
    private Mesh RpWnMeshFor(bool box, float sector)
    {
        int key = box ? -1 : Math.Clamp((int)MathF.Round(sector * 360f), 4, 360);
        if (_rpWnMesh.TryGetValue(key, out var m) && m != null) return m;
        m = box ? RpWnBoxMesh() : RpWnFanMesh(key);
        _rpWnMesh[key] = m;
        return m;
    }

    // A fan of `deg` degrees centred on +Z, radius 1: fill (centre + inner arc) and a rim band (inner → outer arc).
    private static Mesh RpWnFanMesh(int deg)
    {
        int seg = Math.Max(6, (int)MathF.Ceiling(deg / 5f));
        float half = deg * 0.5f * MathF.PI / 180f, inner = 1f - RpWnRim;
        var v = new Il2CppStructArray<Vector3>(1 + (seg + 1) * 2);
        var c = new Il2CppStructArray<Color>(v.Length);
        var tri = new Il2CppStructArray<int>(seg * 9);
        v[0] = Vector3.zero; c[0] = RpWnFill;
        for (int i = 0; i <= seg; i++)
        {
            float a = -half + 2f * half * i / seg, sx = MathF.Sin(a), cz = MathF.Cos(a);
            v[1 + i * 2] = new Vector3(sx * inner, 0f, cz * inner); c[1 + i * 2] = RpWnFill;
            v[2 + i * 2] = new Vector3(sx, 0f, cz);                 c[2 + i * 2] = RpWnEdge;
        }
        int k = 0;
        for (int i = 0; i < seg; i++)
        {
            int a0 = 1 + i * 2, b0 = a0 + 1, a1 = a0 + 2, b1 = a0 + 3;
            tri[k++] = 0;  tri[k++] = a0; tri[k++] = a1;               // fill
            tri[k++] = a0; tri[k++] = b0; tri[k++] = b1;               // rim
            tri[k++] = a0; tri[k++] = b1; tri[k++] = a1;
        }
        return RpWnMesh(v, c, tri);
    }

    // A box 1 wide (x −0.5..0.5) running 0..1 forward (+Z): fill + a rim frame.
    private static Mesh RpWnBoxMesh()
    {
        float r = RpWnRim * 0.5f;
        var v = new Il2CppStructArray<Vector3>(8);
        var c = new Il2CppStructArray<Color>(8);
        v[0] = new Vector3(-0.5f, 0f, 0f); v[1] = new Vector3(0.5f, 0f, 0f); v[2] = new Vector3(0.5f, 0f, 1f); v[3] = new Vector3(-0.5f, 0f, 1f);
        v[4] = new Vector3(-0.5f + r, 0f, r); v[5] = new Vector3(0.5f - r, 0f, r); v[6] = new Vector3(0.5f - r, 0f, 1f - r); v[7] = new Vector3(-0.5f + r, 0f, 1f - r);
        for (int i = 0; i < 4; i++) { c[i] = RpWnEdge; c[i + 4] = RpWnFill; }
        int[] t =
        {
            4, 5, 6, 4, 6, 7,                                          // fill
            0, 1, 5, 0, 5, 4,  1, 2, 6, 1, 6, 5,  2, 3, 7, 2, 7, 6,  3, 0, 4, 3, 4, 7,   // rim frame
        };
        var tri = new Il2CppStructArray<int>(t.Length);
        for (int i = 0; i < t.Length; i++) tri[i] = t[i];
        return RpWnMesh(v, c, tri);
    }

    private static Mesh RpWnMesh(Il2CppStructArray<Vector3> v, Il2CppStructArray<Color> c, Il2CppStructArray<int> tri)
    {
        var m = new Mesh { hideFlags = HideFlags.HideAndDontSave, name = "RM_ReplayWarning" };
        m.vertices = v;
        m.colors = c;
        m.triangles = tri;
        m.RecalculateBounds();
        return m;
    }
}
