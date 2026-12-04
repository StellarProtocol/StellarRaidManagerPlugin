using System;
using System.Collections.Generic;
using UnityEngine;

namespace Stellar.RaidManager;

/// <summary>One player carrying (or who just lost) a scene mechanic buff, snapshotted at the death moment (Death Recap
/// carrier attribution, Plugin.DeathRecap.Carriers.cs). Plain struct in a preallocated array — no alloc.</summary>
internal struct McCarrier
{
    public long    Uuid;
    public int     BaseId;
    public bool    Held;        // seen in the latest full scan
    public long    LostMs;      // !Held: ms since it was last seen (upper bound — scans are ~200 ms apart)
    public long    RemainMs;    // Held: create + dur − server now (long.MinValue = unknown)
    public bool    HasPos;
    public Vector3 Pos;
    public float   Dist;        // to my position at the death (NaN = unknown)
}

// "Which Decay carrier's explosion killed me?" (Death Recap). Reuses the scan's merged _buffs snapshot — no extra game
// walk: after every full scan the player-carried mechanic buffs are stamped into a small (uuid, baseId) → last-seen
// memory, kept CarrierForgetMs past their last sighting (the explosion happens AT the buff's expiry, so the carrier has
// usually just lost it when the hit lands, and the recap finalizes ~400 ms after the death).
// Steady state allocates nothing (existing keys are overwritten; the gone list is reused).
// 2026-11-23: the per-hit SnapshotCarriers (fed by the raw ZEntity.Hurt / SetEffectData hooks) is gone with those hooks
// — both recorded zero calls in a whole S4 raid; attribution now ranks carriers by distance at death.
internal sealed partial class MechanicCalloutTracker
{
    private const long CarrierLostKeepMs = 1000, CarrierForgetMs = 1500;

    private struct CarrierSeen { public long Tick, Create, Dur; }

    private readonly Dictionary<(long Uuid, int BaseId), CarrierSeen> _carrierSeen = new();
    private readonly List<(long Uuid, int BaseId)> _carrierGone = new();
    private long _carrierScanTick;

    // End of ScanEntities (Scan.cs): stamp this pass's player carriers, forget the stale ones.
    private void UpdateCarrierMemory(long now)
    {
        _carrierScanTick = now;
        for (int i = 0; i < _buffs.Count; i++)
        {
            var b = _buffs[i];
            if (((b.Target >> 6) & 31) != EntChar) continue;
            _carrierSeen[(b.Target, b.BaseId)] = new CarrierSeen { Tick = now, Create = b.Create, Dur = b.Dur };
        }
        if (_carrierSeen.Count == 0) return;
        foreach (var kv in _carrierSeen)
            if (now - kv.Value.Tick > CarrierForgetMs) _carrierGone.Add(kv.Key);
        for (int i = 0; i < _carrierGone.Count; i++) _carrierSeen.Remove(_carrierGone[i]);
        _carrierGone.Clear();
    }

    private void ResetCarrierMemory() { _carrierSeen.Clear(); _carrierGone.Clear(); _carrierScanTick = 0; }

    private static long Remain(in CarrierSeen s, long srv) =>
        s.Create > 0 && s.Dur > 0 && srv > 0 ? s.Create + s.Dur - srv : long.MinValue;

    private void Fill(ref McCarrier c, (long Uuid, int BaseId) key, in CarrierSeen s, bool held, long remain, long now,
                      bool hasMe, Vector3 me)
    {
        c.Uuid = key.Uuid; c.BaseId = key.BaseId; c.Held = held;
        c.LostMs = held ? 0 : now - s.Tick;
        c.RemainMs = remain;
        c.HasPos = GetEntity(key.Uuid) is { } ent && TryReadPos(ent, out c.Pos, out _);
        c.Dist = c.HasPos && hasMe ? Vector3.Distance(c.Pos, me) : float.NaN;
    }

    /// <summary>Rendered position by uuid (one ZEntityMgr.GetEntity + ModelGoComp, Mechanic-Callouts.md quick
    /// reference). Rare: once per death.</summary>
    internal bool TryEntityPos(long uuid, out Vector3 pos)
    {
        pos = default;
        return uuid != 0 && GetEntity(uuid) is { } ent && TryReadPos(ent, out pos, out _);
    }

    /// <summary>
    /// Every remembered player carrier (held now, or lost within CarrierForgetMs) with its live position and distance to
    /// <paramref name="me"/> — Death Recap attribution + the [DeathRecap.Carriers] carriersAtDeath= list. Cold: once per death.
    /// </summary>
    internal int SnapshotAllCarriers(bool hasMe, Vector3 me, McCarrier[] dst)
    {
        if (_carrierSeen.Count == 0) return 0;
        long now = Environment.TickCount64;
        long srv = 0;
        try { srv = _services.CombatSnapshot.ServerNowMs; } catch { }
        bool fresh = now - _carrierScanTick < CarrierLostKeepMs;
        int n = 0;
        foreach (var kv in _carrierSeen)
        {
            if (n >= dst.Length) break;
            bool held = fresh && kv.Value.Tick == _carrierScanTick;
            Fill(ref dst[n++], kv.Key, kv.Value, held, Remain(kv.Value, srv), now, hasMe, me);
        }
        return n;
    }

    /// <summary>Player display name (party roster → CombatLookup → self → "Player &lt;id&gt;"), cached per scene.</summary>
    internal string CarrierName(long uuid) => NameFor(uuid);
}
