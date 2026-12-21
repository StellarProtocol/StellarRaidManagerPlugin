using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Hidden Bomb — FULL buff-set probe of the bomb (1960) and every footprint (5040), 2 Hz while an event is live. Every
// change to these entities' buff sets is a `[MechMoonveil] bomb` dev log line; only these count:
//   footprint: +833020 or −833009 → opened (the game's own signal, 12-21 success run — any other buff change is log
//              only); the entity despawning while the bomb lives → opened (gone).
//   bomb:      833018 / 833019 removed → OUT (also caught by the 5 Hz scan, Rules…HiddenBomb.cs MvbTrackBomb); a NEW
//              buff after the spawn churn (MvbBuffAddGraceSec) → OUT; other removals (620701 1 s spawn buff) log only.
// Signals count only while the bomb lives and before the fail teardown (MvbSignalsCount). The first read of an entity
// only records its set (and logs it). Cost: ≤ 11 entities × one buff-list walk per 500 ms for ≤ 60 s; the id/layer sets
// live in per-uuid int arrays allocated once (no per-probe allocation besides the IL2CPP item wrappers every scan has).
internal sealed partial class MechanicCalloutTracker
{
    private const long MvbProbeMs = 500;
    private const int  MvbSigMax = 24;                                     // buffs kept per entity (ids + layers)
    private long _mvbProbeAt;
    private readonly Dictionary<long, int[]> _mvbSig = new();             // uuid → [count, id0, layer0, id1, layer1, …]
    private readonly int[] _mvbCur = new int[1 + 2 * MvbSigMax];

    private void MvbProbe(long now)
    {
        if (now - _mvbProbeAt < MvbProbeMs) return;
        _mvbProbeAt = now;
        if (_mvbBomb != 0 && now - _mvbBombSeen <= MvbGoneMs) MvbProbeOne(_mvbBomb, null, now);
        foreach (var f in _mvbFeet) if (!f.Gone) MvbProbeOne(f.Uuid, f, now);
    }

    private void MvbProbeOne(long uuid, MvbFoot? foot, long now)
    {
        var obj = GetEntity(uuid);
        if (obj == null)
        {
            if (foot == null) return;                                     // the bomb: the 5 Hz scan decides it left
            foot.Gone = true;
            if (McDiag.Logs) MvLog($"bomb footprint uuid={uuid} DESPAWNED +{MvbElapsedMs(now)}ms");
            if (MvbSignalsCount(now)) MvbOpen(foot, "despawned while the bomb lives", now);
            return;
        }
        if (!MvbReadSet(obj)) return;
        if (!_mvbSig.TryGetValue(uuid, out var prev))
        {
            _mvbSig[uuid] = prev = new int[_mvbCur.Length];
            Array.Copy(_mvbCur, prev, _mvbCur.Length);
            if (McDiag.Logs) MvLog($"bomb {(foot == null ? "bomb" : "footprint")} uuid={uuid} buffs [{MvbSetText(prev)}]");
            return;
        }
        bool count = MvbSignalsCount(now);
        long el = MvbElapsedMs(now);
        // Added / layer-changed: in _mvbCur, not (or differently) in prev.
        for (int i = 0; i < _mvbCur[0]; i++)
        {
            int id = _mvbCur[1 + 2 * i], layer = _mvbCur[2 + 2 * i], pl = MvbLayerOf(prev, id);
            if (pl == layer) continue;
            string what = pl < 0 ? $"+{id} (layer {layer})" : $"~{id} layer {pl}→{layer}";
            if (McDiag.Logs) MvLog($"bomb {(foot == null ? "bomb" : "footprint")} uuid={uuid} buff {what} +{el}ms");
            if (!count) continue;
            if (foot != null) { if (id == MvbFootOpenBuff && pl < 0) MvbOpen(foot, "buff " + what, now); }
            else if (pl < 0 && el >= (long)(MvbBuffAddGraceSec * 1000f)) MvbSetOut("bomb buff " + what, now);
        }
        // Removed: in prev, gone from _mvbCur.
        for (int i = 0; i < prev[0]; i++)
        {
            int id = prev[1 + 2 * i];
            if (MvbLayerOf(_mvbCur, id) >= 0) continue;
            if (McDiag.Logs) MvLog($"bomb {(foot == null ? "bomb" : "footprint")} uuid={uuid} buff -{id} +{el}ms");
            if (!count) continue;
            if (foot != null) { if (id == MvbFootBuff) MvbOpen(foot, "833009 removed", now); }
            else if (id == MvbBombBuffA || id == MvbBombBuffB) MvbSetOut($"bomb buff -{id}", now);
        }
        Array.Copy(_mvbCur, prev, _mvbCur.Length);
    }

    // The entity's full server buff list → _mvbCur (count, then id / layer pairs). false = unreadable.
    private bool MvbReadSet(object obj)
    {
        _mvbCur[0] = 0;
        try
        {
            var comp = Ref(_piBuffComp, obj);
            if (comp == null) return true;                                // no BuffComp = an empty set
            if (!_listsResolved) ResolveLists(comp);
            var list = Ref(_piFullList, comp);
            if (list == null) return true;
            int n = ListCount(list);
            for (int i = 0; i < n && _mvbCur[0] < MvbSigMax; i++)
            {
                var item = ListItem(list, i);
                if (item == null) continue;
                if (!_itemResolved) ResolveItemFields(item);
                if (_piItemBaseId == null) return false;
                int id = ReadInt(_piItemBaseId, item);
                if (id == 0) continue;
                int k = _mvbCur[0]++;
                _mvbCur[1 + 2 * k] = id;
                _mvbCur[2 + 2 * k] = _piItemLayer != null ? ReadInt(_piItemLayer, item) : 1;
            }
            return true;
        }
        catch { return false; }
    }

    private static int MvbLayerOf(int[] set, int id)
    {
        for (int i = 0; i < set[0]; i++) if (set[1 + 2 * i] == id) return set[2 + 2 * i];
        return -1;
    }

    // Dev log only (built under McDiag.Logs).
    private static string MvbSetText(int[] set)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < set[0]; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(set[1 + 2 * i]);
            if (set[2 + 2 * i] != 1) sb.Append('x').Append(set[2 + 2 * i]);
        }
        return sb.ToString();
    }
}
