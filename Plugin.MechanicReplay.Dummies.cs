using System;
using Stellar.Abstractions.Services;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Mechanic objects: NON-player dummies (EEntityType 11) and their buff visuals ──────
//
// Until 2026-12-21 the replay dropped every dummy as a player skill object (scythe cart 44701, Double Melody 2207141 — see
// Mechanic-Callouts.md "Replay part 2"). But raid mechanics are dummies too, and their whole look is buff show data: Midnight
// Sun pillars 10350052 (buff 829620), domain 10350021 (829633), yellow circles 10350029 (829644), strike circles 829653
// (829653), orbs 10350012 (829612 / 829618). Those dummies carry `own` = the BOSS uuid (recording 195120).
// Kept (explicit rule, Rule 12):
//   • the dummy is NOT player-owned: ent_spawn `own` (top summoner, read once at spawn) is 0 or not a player (EEntityType 10),
//     and when it is a recorded monster, not a player summon (MonsterTable DefaultCamp 999); a dummy owner is checked the same;
//   • the buff record (MechReplayLoader.Events.cs DebuffAdd keeps dummy-targeted buffs whose source is a monster, a dummy or
//     unknown; 44701 / 2207141 dropped there) has a source that is unknown (0), the dummy itself, a non-player-owned dummy or
//     a recorded monster that is not a player summon;
//   • the dummy has position samples (TrySample needs them).
// Look: an INVISIBLE carrier model (ModelTable 4 "虚拟体", the same host Fields.cs uses for ground zones) placed and moved from
// the recorded positions — TrySampleSmooth + the recorded yaw, per frame while playing (Frame.cs RpDummiesMove), else at
// 10 Hz — and its buffs' show-data effects through the debuff-effect path (Debuffs.Show.cs RpDbResolve: EffectData fxpath /
// attach / offset / scale; only the LOOPING entries when a buff has any, so they last while the buff is live). The effects
// share the debuff pool and its caps (≤ RpDbMax at once, ≤ RpDbPerTick spawns / ≤ RpDbResolvePerTick resolutions per tick):
// the dummy pass runs FIRST and evicts a player / boss / add debuff effect when the pool is full (mechanics win).
// Hidden: while the dummy carries RpDmHideBuffs (829643 "hidden at phase switch" — the Judgment-1 yellow circles during the
// sky phase) it shows no effect.
// Gate: the "Mechanic objects" chip. State-based: a seek / scrub out of a dummy's life (or out of a buff record) drops it on
// the next tick; Unload / scene change / Developer Mode off / dispose (UnloadReplay → RpDummiesClear) recycle every carrier,
// its effects first (RpDbDropModel).
// Performance (§7): 10 Hz loop over a fixed array (one binary-searched sample per dummy), the effect pass walks only the dummy
// records (start order, stops at the first future one); per-frame moves are bound delegates on Vector3 / Quaternion by value.
public sealed partial class Plugin
{
    private const int   RpDmMax = 16, RpDmPerTick = 2;
    private const long  RpDmGraceMs = 1500, RpDmRetryMs = 15_000;
    private const float RpDmMoveEps = 0.02f, RpDmYawEps = 0.5f, RpDmFrameMoveEps = 0.001f, RpDmFrameYawEps = 0.05f;
    private static readonly int[] RpDmHideBuffs = { 829643 };  // "hidden at phase switch" (Midnight Sun yellow circles)

    private sealed class RpDummy
    {
        public ReplayEnt Ent = null!;
        public int[] Ids = Array.Empty<int>();                 // distinct buff ids of its kept records
        public object? Model;
        public bool Placed;
        public long Born, AbsentSince, RetryAt;
        public Vector3 Last;
        public float LastYaw;
    }
    private RpDummy[] _rpDm = Array.Empty<RpDummy>();
    private int[] _rpDmRec = Array.Empty<int>();              // kept indices into _rp.Debuffs (start order)
    private int[] _rpDmWho = Array.Empty<int>();              // → _rpDm slot
    private int _rpDmLive;
    private readonly HashSet<int> _rpDmLogged = new();         // dummy bases logged once

    // On load (OnReplayLoaded, after RpDebuffsInit). Cold.
    private void RpDummiesInit()
    {
        RpDummiesClear();
        _rpDm = Array.Empty<RpDummy>(); _rpDmRec = Array.Empty<int>(); _rpDmWho = Array.Empty<int>();
        _rpDmLogged.Clear();
        if (_rp == null || _rp.Debuffs.Length == 0) return;
        var slot = new Dictionary<long, int>();
        var list = new List<RpDummy>();
        var ids = new List<HashSet<int>>();
        var rec = new List<int>(); var on = new List<int>();
        var dmOk = new Dictionary<long, bool>();
        int playerOwned = 0, badSource = 0, noSamples = 0, total = 0;
        var all = _rp.Debuffs;
        for (int i = 0; i < all.Length; i++)
        {
            long tg = all[i].Target;
            if (((tg >> 6) & 31) != 11) continue;
            total++;
            if (!dmOk.TryGetValue(tg, out bool ok)) dmOk[tg] = ok = RpDmMechanic(tg);
            if (!ok) { playerOwned++; continue; }
            if (!RpDmSourceOk(all[i].Fire, tg, dmOk)) { badSource++; continue; }
            if (!slot.TryGetValue(tg, out int k))
            {
                var e = _rp.Ent(tg);
                if (e == null || e.T.Length == 0) { noSamples++; continue; }
                slot[tg] = k = list.Count;
                list.Add(new RpDummy { Ent = e });
                ids.Add(new HashSet<int>());
            }
            if (Array.IndexOf(RpDmHideBuffs, all[i].Id) < 0) ids[k].Add(all[i].Id);   // hide markers aren't looks
            rec.Add(i); on.Add(k);
        }
        for (int k = 0; k < list.Count; k++) { var a = new int[ids[k].Count]; ids[k].CopyTo(a); list[k].Ids = a; }
        _rpDm = list.ToArray(); _rpDmRec = rec.ToArray(); _rpDmWho = on.ToArray();
        if (total == 0) return;
        var bases = new HashSet<int>();
        foreach (var d in _rpDm) bases.Add(d.Ent.Base);
        _services.Log.Info($"[MechReplay] mechanic dummies: {_rpDm.Length} dummy(s) over {bases.Count} kind(s), {_rpDmRec.Length} of {total} " +
                           $"dummy buff record(s) kept ({playerOwned} on player-owned dummies, {badSource} from player sources, " +
                           $"{noSamples} on never-sampled dummies) — shown under Mechanic objects");
    }

    // The dummy is not player-owned (its recorded top summoner).
    private bool RpDmMechanic(long uuid)
    {
        var e = _rp?.Ent(uuid);
        long own = e?.Own ?? 0;
        if (own == 0) return true;                             // unknown owner (Mech recordings never hold player objects)
        long ot = (own >> 6) & 31;
        if (ot == 10) return false;                            // a player's skill object
        if (ot == 1) { var m = _rp!.Ent(own); return m == null || m.Base == 0 || RpTblMon.Int(m.Base, "DefaultCamp") != RpCampPlayerSummon; }
        if (ot == 11) { var o = _rp!.Ent(own); return o == null || o.Own == 0 || ((o.Own >> 6) & 31) != 10; }
        return true;
    }

    private bool RpDmSourceOk(long fire, long target, Dictionary<long, bool> dmOk)
    {
        if (fire == 0 || fire == target) return true;          // unknown, or the dummy's own buff
        long ft = (fire >> 6) & 31;
        if (ft == 11)
        {
            if (!dmOk.TryGetValue(fire, out bool ok)) dmOk[fire] = ok = RpDmMechanic(fire);
            return ok;
        }
        if (ft != 1) return false;
        var e = _rp!.Ent(fire);
        return e == null || e.Base == 0 || RpTblMon.Int(e.Base, "DefaultCamp") != RpCampPlayerSummon;
    }

    /// <summary>Recycles every carrier (its effects first). Unload / chip off / everything that ends the replay.</summary>
    private void RpDummiesClear()
    {
        if (_rpDmLive == 0) return;
        foreach (var d in _rpDm) if (d.Model != null) RpDmRelease(d);
        _rpDmLive = 0;
    }

    private void RpDmRelease(RpDummy d)
    {
        RpDbDropModel(d.Model);                                // Debuffs.cs: its effects go first
        if (d.Model != null) RpRecycle(d.Model);               // World.Bind.cs (Hide town layers back first)
        d.Model = null; d.Placed = false; d.AbsentSince = 0;
        _rpDmLive = Math.Max(0, _rpDmLive - 1);
    }

    // ── 10 Hz (ReplayTick, before RpDebuffsTick) ──────────────────────────────────────────────────────────────────────
    private void RpDummiesTick()
    {
        if (_rpDm.Length == 0) return;
        if (_rp == null || !_rpObjects || !_rpHasAnchor || !_devMode || !RpBind()) { RpDummiesClear(); return; }
        int t = (int)_rpT, spawned = 0;
        long now = Environment.TickCount64;
        foreach (var d in _rpDm)
        {
            var e = d.Ent;
            bool present = t >= e.SpawnT && t < e.DespawnT && e.TrySample(t, out _, out _, out _, out _);
            if (!present)
            {
                if (d.Model == null) continue;
                if (d.AbsentSince == 0) d.AbsentSince = now;
                else if (now - d.AbsentSince > RpDmGraceMs) RpDmRelease(d);
                continue;
            }
            d.AbsentSince = 0;
            if (d.Model == null)
            {
                if (spawned >= RpDmPerTick || _rpDmLive >= RpDmMax || now < d.RetryAt) continue;
                spawned++;
                d.Model = RpGenerate(RpModelVirtual);
                if (d.Model == null) { d.RetryAt = now + RpDmRetryMs; continue; }
                d.Born = now; d.Placed = false; _rpDmLive++;
                continue;
            }
            if (!d.Placed)
            {
                bool loaded;
                try { loaded = _rpLoaded!(d.Model); } catch { loaded = false; }
                if (!loaded)
                {
                    if (now - d.Born <= RpLoadTimeoutMs) continue;
                    _services.Log.Warning($"[MechReplay] mechanic dummy {e.Base}: carrier model did not load");
                    RpDmRelease(d);
                    d.RetryAt = now + RpDmRetryMs;
                    continue;
                }
                RpDmMove(d, _rpT, RpDmMoveEps, RpDmYawEps);
                continue;
            }
            if (!_rpFrameSub) RpDmMove(d, _rpT, RpDmMoveEps, RpDmYawEps);   // paused / scrubbing (playing: per frame)
        }
    }

    // Per frame while playing (Frame.cs).
    private void RpDummiesMove(double t)
    {
        if (_rpDmLive == 0 || !_rpObjects || !_rpHasAnchor) return;
        foreach (var d in _rpDm)
        {
            if (d.Model == null || !d.Placed) continue;
            if (t < d.Ent.SpawnT || t >= d.Ent.DespawnT) continue;
            RpDmMove(d, t, RpDmFrameMoveEps, RpDmFrameYawEps);
        }
    }

    private void RpDmMove(RpDummy d, double t, float eps, float yawEps)
    {
        if (!d.Ent.TrySampleSmooth(t, out float x, out float y, out float z, out float yaw)) return;
        if (float.IsNaN(yaw)) yaw = d.LastYaw;
        var at = RpAnchorEff + (new Vector3(x, y, z) - _rpCentre);
        bool first = !d.Placed;
        try
        {
            if (first || (at - d.Last).sqrMagnitude >= eps * eps) { _rpSetPos!(d.Model!, at); d.Last = at; }
            if (first || MathF.Abs(ReplayEnt.LerpYaw(d.LastYaw, yaw, 1f) - d.LastYaw) >= yawEps)
            { _rpSetRot!(d.Model!, Quaternion.Euler(0f, yaw, 0f)); d.LastYaw = yaw; }
            d.Placed = true;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechReplay] mechanic dummy {d.Ent.Base} place failed: {ex.Message}");
            RpDmRelease(d);
            d.RetryAt = Environment.TickCount64 + RpDmRetryMs;
        }
    }

    // ── effects: called from RpDebuffsTick FIRST (shared pool + caps). False = effect manager gone (stop this tick). ─────
    private bool RpDmFxPass(int t, ref int spawned, ref int resolved, ref object? mgr)
    {
        var recs = _rp!.Debuffs;
        RpDmHiddenAt(t);
        for (int k = 0; k < _rpDmRec.Length; k++)
        {
            ref readonly var r = ref recs[_rpDmRec[k]];
            if (r.Start > t) break;                            // start order: the rest lies in the future
            if (t >= r.End) continue;
            var d = _rpDm[_rpDmWho[k]];
            if (d.Model == null || !d.Placed) continue;
            if (_rpDmHid[_rpDmWho[k]]) continue;                // hidden at phase switch: no look
            if (!_rpDbDefs.TryGetValue(r.Id, out var defs))
            {
                if (resolved >= RpDbResolvePerTick) continue;  // next tick
                defs = RpDbResolve(r.Id);                      // Debuffs.Show.cs (cold, cached, logged once)
                resolved++;
            }
            if (!_rpDmLogged.Contains(d.Ent.Base)) RpDmLogBase(d);
            for (int f = 0; f < defs.Length; f++)
            {
                int at = RpDbFind(k, f, true);
                if (at >= 0 && ReferenceEquals(_rpDbLive[at].Model, d.Model)) { _rpDbLive[at].Seen = true; continue; }
                if (at >= 0) continue;                         // carrier replaced: the sweep removes it
                if (spawned >= RpDbPerTick) continue;
                if (_rpDbCount >= RpDbMax && !RpDbEvictForDummy(ref mgr))
                {
                    if (!_rpDbCapLogged) { _rpDbCapLogged = true; _services.Log.Info($"[MechReplay] debuff effects: {RpDbMax} at once — the rest wait"); }
                    continue;
                }
                mgr ??= StellarInterop.GetSingleton(_rpFxMgrType!);
                if (mgr == null) return false;
                long uid = RpDbSpawn(mgr, d.Model, defs[f], r.Id, k, true);
                spawned++;
                if (uid == 0) continue;
                _rpDbLive[_rpDbCount++] = new RpDbLive { Rec = k, Fx = f, Uid = uid, Model = d.Model, Seen = true, Dm = true };
            }
        }
        return true;
    }

    // Per tick: which dummies carry a live hide marker (829643) at t — one walk over the started records into a reused flag
    // array (so the effect loop stays O(records), not O(records²)). Hide-marker records themselves never play an effect.
    private bool[] _rpDmHid = Array.Empty<bool>();
    private void RpDmHiddenAt(int t)
    {
        if (_rpDmHid.Length != _rpDm.Length) _rpDmHid = new bool[_rpDm.Length];
        else Array.Clear(_rpDmHid);
        var recs = _rp!.Debuffs;
        for (int k = 0; k < _rpDmRec.Length; k++)
        {
            ref readonly var r = ref recs[_rpDmRec[k]];
            if (r.Start > t) break;
            if (t < r.End && Array.IndexOf(RpDmHideBuffs, r.Id) >= 0) _rpDmHid[_rpDmWho[k]] = true;
        }
    }

    // Once per dummy base: what its buffs play (resolves the rest of its buff ids now — cold, a few ids per base).
    private void RpDmLogBase(RpDummy d)
    {
        _rpDmLogged.Add(d.Ent.Base);
        int n = 0;
        var sb = new StringBuilder();
        foreach (int id in d.Ids)
        {
            if (!_rpDbDefs.TryGetValue(id, out var defs)) defs = RpDbResolve(id);
            n += defs.Length;
            sb.Append(sb.Length == 0 ? "" : "; ").Append("buff ").Append(id).Append(": ");
            if (defs.Length == 0) sb.Append(_rpDbWhy.TryGetValue(id, out var why) ? why : "no effect");
            else for (int i = 0; i < defs.Length; i++)
                sb.Append(i == 0 ? "" : ", ").Append(defs[i].Path).Append(" @").Append(defs[i].Point).Append(defs[i].Loop ? " loop" : "");
        }
        string owner = d.Ent.Own == 0 ? "no owner" : $"owner {d.Ent.Own} (type {(d.Ent.Own >> 6) & 31})";
        _services.Log.Info(n > 0
            ? $"[MechReplay] mechanic dummy {d.Ent.Base}: {n} effect(s) ({sb}) — {owner}"
            : $"[MechReplay] mechanic dummy {d.Ent.Base}: no effect ({sb}) — {owner}");
    }

    private string RpDmName(int rec)
    {
        int w = rec < _rpDmWho.Length ? _rpDmWho[rec] : -1;
        return w >= 0 && w < _rpDm.Length ? "mechanic dummy " + _rpDm[w].Ent.Base : "?";
    }

    // Hide town (Map.Town.Keep.cs): the carriers (their effects are marked by RpDebuffsKeepMark).
    private void RpDummiesKeepMark(long now)
    {
        foreach (var d in _rpDm) if (d.Model != null) RpKeepMark(d.Model, 0, "mechanic dummy", now);
    }
}
