using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// McBuffEffectPatch — developer diagnostics (Mechanic Developer window; ported from the Experiment capture extras):
// per-scene hook hit counters for the "Captures" readout, and one "[MechCallout] effect capture via …" line per
// (method, base id) while Mechanic logs is on. The counters are int increments; the decode + log only run under McDiag.Logs.
internal static partial class McBuffEffectPatch
{
    public static int Captured => _ids.Count;

    // Per scene (Clear() resets).
    public static int HitsAddBuff, HitsEffectSync, HitsParseBuff, HitsWatch;
    public const int WatchBuffId = 841509;                        // Tina Wudi-Slash — the "Slash ?" investigation
    private static readonly HashSet<(string, int)> _loggedVia = new();
    // Resolves (host uuid, buffUuid) → buff base id from the tracker's latest scan (set by the tracker); used when the
    // effect itself doesn't carry the base id (BuffEffect has only BuffUuid).
    public static Func<long, int, int>? BaseIdOf;

    private static void ClearDiag()
    {
        _loggedVia.Clear();
        HitsAddBuff = HitsEffectSync = HitsParseBuff = HitsWatch = 0;
    }

    // Counters + one log line per (method, base id): what arrived. baseId 0 = look it up from the last scan.
    private static void Observe(string via, long host, int buff, int baseId, int type, object? logic, List<int> ids)
    {
        if (baseId == 0) baseId = InnerBaseId(logic);
        if (baseId == 0) baseId = BaseIdOf?.Invoke(host, buff) ?? 0;
        if (baseId == WatchBuffId) HitsWatch++;
        if (_loggedVia.Count > 400 || !_loggedVia.Add((via, baseId))) return;
        McDiag.Info($"[MechCallout] effect capture via {via}: base={baseId} buff={buff} host={host} event={type} " +
                    $"logic=[{DescribeLogic(logic)}] storedIds=[{string.Join(",", ids)}]");
    }

    // base_id (BuffInfo field 2) of the first AddBuff entry's embedded BuffInfo, 0 if none.
    private static int InnerBaseId(object? logicList)
    {
        if (logicList == null) return 0;
        for (int i = 0, n = Count(logicList); i < n; i++)
        {
            var li = At(logicList, i);
            if (li != null && PInt(li, "EffectType") == LogicAddBuff && Bytes(Prop(li, "RawData")) is { } ab
                && TryReadVarintField(ab, 2, out long bid)) return (int)bid;
        }
        return 0;
    }

    // Log text for a LogicEffect list: "type:payload" per entry — PlayEffect → effect_id, AddBuff → inner base id,
    // anything else → raw byte count.
    private static string DescribeLogic(object? logicList)
    {
        if (logicList == null) return "";
        var parts = new List<string>();
        for (int i = 0, n = Count(logicList); i < n; i++)
        {
            var li = At(logicList, i);
            if (li == null) continue;
            int et = PInt(li, "EffectType");
            var raw = Bytes(Prop(li, "RawData"));
            string payload = raw == null ? "-"
                : et == LogicPlayEffect && TryDecodeEffectId(raw, out int id) ? $"effect={id}"
                : et == LogicAddBuff && TryReadVarintField(raw, 2, out long b) ? $"base={b}"
                : $"{raw.Length}B";
            parts.Add($"{et}:{payload}");
            if (parts.Count >= 12) { parts.Add("…"); break; }
        }
        return string.Join(" ", parts);
    }
}
