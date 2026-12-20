using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace Stellar.RaidManager;

// ── Mechanic Replay — Debuff effects › LINK LINES (Twilight's Edge Phantom Ring "Link (Raid)") ─────────────────────────
//
// HOW THE GAME DRAWS IT (offline show_data decode 12-17, Mechanic-Callouts.md "Replay part 3"): buff 829438's show entry
// has NO EffectData — it is a MaterialData + a LineRendererData (ZShowDataSourceRuntime.lineRenderer). Its share:
// lineFxpath `effect/monster/shuangzijiaoyang/p_fx_huanhuaboss_light_xushi_line`, start / end attach `ep_buff01_point`,
// width 0.1, colour (1, 1, 0.532), dataFrom = ELineRendererDataFromType.EBuffTargetList (2) — the game's
// ZLineRendererShowInfo stretches that prefab from the holder to every uuid in the BUFF'S TARGET LIST
// (SetLineTarget(isDelete, RepeatedField<long>)), as an EffectContext of type Line whose end points (EndPointInfo) are bound
// to target ENTITIES. That is why Debuffs.cs logs "no effect" for it.
// 12-20: each link is now FIRST drawn with the game's own line PREFAB spawned as a plain effect with driven end points
// (Links.Game.cs — user: our beams "don't look like the real ones"); the beams below are the FALLBACK when that fails.
// WHY OUR OWN BEAM (not the game's line): the line effect needs entity-bound end points and an EffectContext.Rent(address)
// (the TempStruct path we avoid); our replay models have no entity, and the target list is not recorded (BuffInfo has no
// such field — it comes through a logic effect; recorded since 2026-12-17 as buff_add / buff_change "tgt"). So each link is a
// plugin-drawn glowing beam: two crossed quads (one flat,
// one upright) stretched between the two models' chest height, bright warm core fading to transparent at the sides, vertex
// colours from the show data colour (read at runtime once; the offline value as default), Warnings.cs's material.
// PAIRING, RECORDED (files from 2026-12-17 on, both recorder modes): the buff's own target list (ReplayDebuff.Tgt, decoded
// from the wire LinkingInfo by McBuffEffectPatch.Linking.cs) — holder → each recorded target that is an actor, shown while
// the holder's record (a list change starts a new record) and, when the target holds a link buff too, the target's own
// buff range both cover t; A→B and B→A collapse into one beam. Used whenever ANY link buff in the file carries a list.
// PAIRING, FALLBACK (older files; INFERRED — the minimap's rule, Minimap.Twilight.cs PhantomRegions): holders of a link buff grouped by phantom
// wave (ReplayEnt.Wave from MechanicCalloutTracker.PrepareReplay), sorted by spawn angle, each linked to its next angular
// neighbour (cyclic) when the two spawn slots are ≤ RpLnMaxGapDeg apart. A link shows while the buff is live on BOTH (the
// intersection of their recorded buff ranges — a phantom killed early loses its buff, so its 2 links go = the breach).
// Precomputed once on load into flat arrays sorted by start.
// Gate: the "Debuff effects" chip (and "Boss & adds" — the ends are actor models). Own pool of RpLnMax objects, so the links
// never count against the debuff-effect cap (RpDbMax). State-based at 10 Hz (a seek out of the range hides them); end points
// follow the models per frame while playing (Frame.cs → RpLinksMove). Destroyed on Unload / window close / scene change /
// Developer Mode off / dispose (UnloadReplay → RpLinksClear); the mesh with the window (RpLinksDispose). Hide town keeps them
// drawn (Map.Town.Keep.cs → RpLinksKeepMark).
// Performance (§7): the tick walks the precomputed links (start order, stops at the first one in the future) with int
// compares; the frame pass writes a transform only when an end moved; nothing allocates once the pool objects exist.
public sealed partial class Plugin
{
    private const int   RpLnMax = 16, RpLnPerTick = 8;
    private const float RpLnMaxGapDeg = 67f;                  // same neighbour rule as the minimap (≈ 1.5 × the 45° slots)
    private const float RpLnChestM = 1.1f;                    // ep_buff01_point height × ModelScale when no head height is known
    private const float RpLnChestOfHead = 0.62f;              // chest = this × the measured head height (Names.cs)
    private const float RpLnWidthM = 0.32f, RpLnMoveEps = 0.002f;
    private static readonly int[] RpLnBuffs = { 829438 };     // link-line buffs (show data: LineRendererData, EBuffTargetList)
    private static readonly Color RpLnDefaultColor = new(1f, 1f, 0.532f, 1f);   // 829438 LineRendererDataShare.color (offline)

    private sealed partial class RpLnSlot { public GameObject? Go; public int Link = -1; public bool Seen; public Vector3 A, B; }   // + Links.Game.cs
    private readonly RpLnSlot[] _rpLn = RpLnSlots();
    private static RpLnSlot[] RpLnSlots() { var a = new RpLnSlot[RpLnMax]; for (int i = 0; i < a.Length; i++) a[i] = new RpLnSlot(); return a; }
    private int[] _rpLnA = Array.Empty<int>(), _rpLnB = Array.Empty<int>(), _rpLnStart = Array.Empty<int>(), _rpLnEnd = Array.Empty<int>();
    private Mesh? _rpLnMesh;
    private bool _rpLnLogged, _rpLnResolved;
    private Color _rpLnColor = RpLnDefaultColor;

    // On load (OnReplayLoaded, after RpActorsInit — the ends are actor slots). Cold.
    private void RpLinksInit()
    {
        RpLinksClear();
        _rpLnA = _rpLnB = _rpLnStart = _rpLnEnd = Array.Empty<int>();
        _rpLnMode = RpLnTry; _rpLnTryAt = 0; _rpLnLogged = false;   // Links.Game.cs: each load tries the game prefab again
        if (_rp == null || _rp.Debuffs.Length == 0 || _rpAct.Length == 0) return;
        var slot = new Dictionary<long, int>();
        for (int i = 0; i < _rpAct.Length; i++) slot[_rpAct[i].Ent.Uuid] = i;
        // Per actor slot holding a link buff: its live ranges (normally one — the phantom's whole life).
        var ranges = new Dictionary<int, List<(int S, int E)>>();
        foreach (ref readonly var r in _rp.Debuffs.AsSpan())
        {
            if (Array.IndexOf(RpLnBuffs, r.Id) < 0 || !slot.TryGetValue(r.Target, out int s) || r.End <= r.Start) continue;
            if (!ranges.TryGetValue(s, out var l)) ranges[s] = l = new List<(int, int)>(1);
            l.Add((r.Start, r.End));
        }
        if (ranges.Count == 0) return;
        var links = new List<(int A, int B, int S, int E)>();
        if (RpLinksRecorded(slot, ranges, links)) { RpLinksPublish(links, $"from the recorded target lists ({ranges.Count} holder(s))"); return; }
        var waves = new Dictionary<int, List<int>>();
        int noWave = 0;
        foreach (var s in ranges.Keys)
        {
            int w = _rpAct[s].Ent.Wave;
            if (w <= 0) { noWave++; continue; }                // not a Phantom Ring phantom: no pairing rule known
            if (!waves.TryGetValue(w, out var l)) waves[w] = l = new List<int>(8);
            l.Add(s);
        }
        foreach (var l in waves.Values)
        {
            l.Sort((a, b) => _rpAct[a].Ent.Angle.CompareTo(_rpAct[b].Ent.Angle));
            int n = l.Count;
            for (int k = 0; n > 1 && k < n; k++)
            {
                if (n == 2 && k == 1) break;                   // two phantoms: one link, not two
                int a = l[k], b = l[(k + 1) % n];
                float gap = (_rpAct[b].Ent.Angle - _rpAct[a].Ent.Angle) * 180f / MathF.PI;
                gap = MathF.Abs(((gap % 360f) + 540f) % 360f - 180f);
                if (gap > RpLnMaxGapDeg) continue;
                foreach (var ra in ranges[a])
                    foreach (var rb in ranges[b])
                    {
                        int st = Math.Max(ra.S, rb.S), en = Math.Min(ra.E, rb.E);
                        if (en > st) links.Add((a, b, st, en));
                    }
            }
        }
        RpLinksPublish(links, $"between {ranges.Count - noWave} phantom(s) in {waves.Count} wave(s) (neighbour rule — no recorded target list)" +
                              (noWave > 0 ? $", {noWave} link-buff holder(s) without a wave skipped" : ""));
    }

    // Recorded pairing (see the header). False = no link buff in this file carries a target list → the neighbour rule.
    private bool RpLinksRecorded(Dictionary<long, int> slot, Dictionary<int, List<(int S, int E)>> ranges, List<(int A, int B, int S, int E)> links)
    {
        bool any = false;
        var seen = new HashSet<(int, int, int, int)>();
        foreach (ref readonly var r in _rp!.Debuffs.AsSpan())
        {
            if (r.Tgt == null || Array.IndexOf(RpLnBuffs, r.Id) < 0 || !slot.TryGetValue(r.Target, out int a) || r.End <= r.Start) continue;
            any = true;
            foreach (long tu in r.Tgt)
            {
                if (!slot.TryGetValue(tu, out int b) || b == a) continue;
                int lo = Math.Min(a, b), hi = Math.Max(a, b);
                if (!ranges.TryGetValue(b, out var rb)) { if (seen.Add((lo, hi, r.Start, r.End))) links.Add((lo, hi, r.Start, r.End)); continue; }
                foreach (var x in rb)
                {
                    int st = Math.Max(r.Start, x.S), en = Math.Min(r.End, x.E);
                    if (en > st && seen.Add((lo, hi, st, en))) links.Add((lo, hi, st, en));
                }
            }
        }
        return any;
    }

    private void RpLinksPublish(List<(int A, int B, int S, int E)> links, string how)
    {
        links.Sort((x, y) => x.S.CompareTo(y.S));
        int c = links.Count;
        _rpLnA = new int[c]; _rpLnB = new int[c]; _rpLnStart = new int[c]; _rpLnEnd = new int[c];
        for (int i = 0; i < c; i++) { _rpLnA[i] = links[i].A; _rpLnB[i] = links[i].B; _rpLnStart[i] = links[i].S; _rpLnEnd[i] = links[i].E; }
        _services.Log.Info($"[MechReplay] link lines: {c} link(s) {how}");
    }

    // ── 10 Hz (ReplayTick, after the actors) ───────────────────────────────────────────────────────────────────────
    private void RpLinksTick()
    {
        if (_rp == null || _rpLnA.Length == 0 || !_rpDebuffs || !_rpActors || !_rpHasAnchor || !_devMode) { RpLinksHide(); return; }
        if (!_rpLnResolved) RpLnResolve();
        if (_rpLnMode != RpLnOwn)                              // Links.Game.cs: the game's own line prefab first
        {
            RpLnGameTick();
            if (_rpLnMode != RpLnOwn) return;                  // still the game prefab (or still trying it)
        }
        if (!RpWnMaterial() || RpLnMeshGet() == null) return;  // Warnings.cs material (logs its own failure once)
        int t = (int)_rpT, spawned = 0;
        for (int s = 0; s < RpLnMax; s++) _rpLn[s].Seen = false;
        for (int i = 0; i < _rpLnA.Length; i++)
        {
            if (_rpLnStart[i] > t) break;                      // start order: the rest lies in the future
            if (t >= _rpLnEnd[i] || !RpLnEnds(i, out var a, out var b)) continue;
            int at = RpLnFind(i);
            if (at >= 0) { _rpLn[at].Seen = true; RpLnPlace(_rpLn[at], a, b); continue; }
            if (spawned >= RpLnPerTick) continue;
            int free = RpLnFree();
            if (free < 0) continue;                            // pool full: shown once one ends
            var sl = _rpLn[free];
            if (!RpLnCreate(sl)) return;
            sl.Link = i; sl.Seen = true; sl.A = sl.B = new Vector3(float.NaN, 0f, 0f);
            RpLnPlace(sl, a, b);
            sl.Go!.SetActive(true);
            spawned++;
            if (!_rpLnLogged)
            {
                _rpLnLogged = true;
                _services.Log.Info($"[MechReplay] link lines: first drawn between {_rpAct[_rpLnA[i]].Name} and {_rpAct[_rpLnB[i]].Name} " +
                                   $"({(a - b).magnitude:0.0} m, colour {_rpLnColor.r:0.##}/{_rpLnColor.g:0.##}/{_rpLnColor.b:0.##})");
            }
        }
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Link < 0 || sl.Seen) continue;
            sl.Link = -1;
            if (sl.Go != null) sl.Go.SetActive(false);
        }
    }

    // Per frame while playing (Frame.cs, after RpActorsMove): the shown links follow their models.
    private void RpLinksMove()
    {
        if (_rpLnMode != RpLnOwn) { RpLnGameMove(); return; }
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Link < 0 || sl.Go == null || !RpLnEnds(sl.Link, out var a, out var b)) continue;
            RpLnPlace(sl, a, b);
        }
    }

    // Chest-height world points of both ends; false while either model is not out and placed.
    private bool RpLnEnds(int link, out Vector3 a, out Vector3 b)
    {
        a = b = default;
        int ia = _rpLnA[link], ib = _rpLnB[link];
        if (ia >= _rpAct.Length || ib >= _rpAct.Length) return false;
        var x = _rpAct[ia]; var y = _rpAct[ib];
        if (x.Model == null || !x.Placed || y.Model == null || !y.Placed) return false;
        a = x.Last + new Vector3(0f, x.Height > 0f ? x.Height * RpLnChestOfHead : RpLnChestM * x.Scale, 0f);
        b = y.Last + new Vector3(0f, y.Height > 0f ? y.Height * RpLnChestOfHead : RpLnChestM * y.Scale, 0f);
        return true;
    }

    // Stretch the unit beam (+Z 0..1) from a to b; writes only when an end moved.
    private static void RpLnPlace(RpLnSlot sl, Vector3 a, Vector3 b)
    {
        if (sl.Go == null) return;
        if ((a - sl.A).sqrMagnitude < RpLnMoveEps * RpLnMoveEps && (b - sl.B).sqrMagnitude < RpLnMoveEps * RpLnMoveEps) return;
        sl.A = a; sl.B = b;
        var d = b - a;
        float len = d.magnitude;
        var tr = sl.Go.transform;
        tr.position = a;
        if (len > 1e-3f) tr.rotation = Quaternion.LookRotation(d / len, Vector3.up);
        tr.localScale = new Vector3(RpLnWidthM, RpLnWidthM, Math.Max(len, 1e-3f));
    }

    private bool RpLnCreate(RpLnSlot sl)
    {
        if (sl.Go != null) return true;
        try
        {
            sl.Go = new GameObject("RM_ReplayLink") { hideFlags = HideFlags.DontSave };
            sl.Go.AddComponent<MeshFilter>().sharedMesh = _rpLnMesh;
            var mr = sl.Go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = _rpWnMat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return true;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechReplay] link line draw failed: {ex.Message} — link lines off for this replay");
            RpLinksClear();
            _rpLnA = _rpLnB = _rpLnStart = _rpLnEnd = Array.Empty<int>();
            return false;
        }
    }

    private int RpLnFind(int link)
    {
        for (int s = 0; s < RpLnMax; s++) if (_rpLn[s].Link == link) return s;
        return -1;
    }

    private int RpLnFree()
    {
        for (int s = 0; s < RpLnMax; s++) if (_rpLn[s].Link < 0) return s;
        return -1;
    }

    private void RpLinksHide()
    {
        if (_rpLnMode == RpLnTry) _rpLnTryAt = 0;              // Links.Game.cs: the 2 s load window restarts with the next spawn
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Link < 0) continue;
            sl.Link = -1;
            if (sl.Fx != 0) RpLnGameDrop(sl, null);            // Links.Game.cs: game line effect back to its pool
            if (sl.Go != null) sl.Go.SetActive(false);
        }
    }

    /// <summary>Destroys the pooled link objects (Unload and everything that ends the replay).</summary>
    private void RpLinksClear()
    {
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Fx != 0) RpLnGameDrop(sl, null);            // Links.Game.cs
            if (sl.Go != null) { RpKeepForgetGo(sl.Go); try { UnityEngine.Object.Destroy(sl.Go); } catch { } }
            sl.Go = null; sl.Link = -1; sl.Seen = false;
        }
    }

    /// <summary>With the window (plugin dispose path): the beam mesh too (the material belongs to Warnings.cs).</summary>
    private void RpLinksDispose()
    {
        RpLinksClear();
        if (_rpLnMesh != null) { try { UnityEngine.Object.Destroy(_rpLnMesh); } catch { } }
        _rpLnMesh = null;
    }

    // Hide town (Map.Town.Keep.cs): the shown links stay on the drawn layer.
    private void RpLinksKeepMark(long now)
    {
        for (int s = 0; s < RpLnMax; s++)
        {
            var sl = _rpLn[s];
            if (sl.Link < 0) continue;
            if (sl.Fx != 0) RpKeepMark(null, sl.Fx, "link", now);                  // game line effect (Links.Game.cs)
            else if (sl.Go != null && sl.Go.activeSelf) RpKeepMarkGo(sl.Go, "link", now);
        }
    }

    // ── the beam mesh: two crossed quads along +Z (0..1), 1 wide; across each: clear edge → warm glow → white core ────
    private Mesh? RpLnMeshGet()
    {
        if (_rpLnMesh != null) return _rpLnMesh;
        float[] across = { -0.5f, -0.14f, 0f, 0.14f, 0.5f };
        var glow = new Color(_rpLnColor.r, _rpLnColor.g, _rpLnColor.b, 0.55f);
        var core = new Color(1f, 1f, Math.Min(1f, _rpLnColor.b + 0.35f), 0.95f);
        var edge = new Color(_rpLnColor.r, _rpLnColor.g, _rpLnColor.b, 0f);
        Color[] col = { edge, glow, core, glow, edge };
        int cols = across.Length, perQuad = cols * 2;
        var v = new Il2CppStructArray<Vector3>(perQuad * 2);
        var c = new Il2CppStructArray<Color>(v.Length);
        var tri = new Il2CppStructArray<int>((cols - 1) * 6 * 2);
        int k = 0;
        for (int q = 0; q < 2; q++)
        {
            int o = q * perQuad;
            for (int i = 0; i < cols; i++)
            {
                var side = q == 0 ? new Vector3(across[i], 0f, 0f) : new Vector3(0f, across[i], 0f);   // flat, then upright
                v[o + i] = side;                           c[o + i] = col[i];
                v[o + cols + i] = side + Vector3.forward;  c[o + cols + i] = col[i];
            }
            for (int i = 0; i < cols - 1; i++)
            {
                int a0 = o + i, a1 = o + i + 1, b0 = o + cols + i, b1 = o + cols + i + 1;
                tri[k++] = a0; tri[k++] = b0; tri[k++] = b1;
                tri[k++] = a0; tri[k++] = b1; tri[k++] = a1;
            }
        }
        _rpLnMesh = RpWnMesh(v, c, tri);                       // Warnings.cs: HideAndDontSave mesh + bounds
        _rpLnMesh.name = "RM_ReplayLink";
        return _rpLnMesh;
    }

    // Once per session: the game's own line data for the first link buff (colour + what it is), logged. Cold.
    private void RpLnResolve()
    {
        _rpLnResolved = true;
        int id = RpLnBuffs[0];
        try
        {
            var info = RpDbLineInfo(id, out var color);       // Debuffs.Show.cs
            if (color is { } cl && cl.a > 0f) _rpLnColor = cl;
            _services.Log.Info($"[MechReplay] link lines: buff {id} show data {info} → drawn as our own beams");
        }
        catch (Exception ex) { _services.Log.Info($"[MechReplay] link lines: buff {id} show data unreadable ({ex.InnerException?.Message ?? ex.Message}) — default colour"); }
    }
}
