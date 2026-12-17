using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// McBuffEffectPatch — a buff's TARGET LIST (the uuids a "Linking" buff draws its line to; Twilight's Edge Phantom Ring
// link 829438, whose show data is a LineRendererData with dataFrom = EBuffTargetList). The list is on NO client object a
// poll can read: BuffItem has no such field, the BuffComp's LineRendererProcess keeps only its buff uuid, and
// ZLineRendererShowInfo keeps only effect uids (research 2026-12-17, dump.cs 176586 / 182566 / 187955). It arrives as a
// BuffEffectLogicInfo { EffectType = EBuffEffectLogicPbType.Linking (3), RawData = zproto.LinkingInfo } inside the same
// BuffInfo.LogicEffect / BuffEffect.LogicEffect lists the three prefixes already walk for PlayEffect ids, so it is
// decoded there (no new hook):
//   LinkingInfo { bool is_delete = 1; int32 effectid = 2; int32 buff_uuid = 3; repeated int64 target_uuids = 4; }
//   (proto/zproto/stru_linking_info.proto).
// INFERRED semantics (from ZLineRendererShowInfo.SetLineTarget(bool isDelete, RepeatedField<long>)): is_delete = false
// ADDS these targets to the buff's list, true REMOVES them; a BuffEventRemove drops the whole list. Keyed like the effect
// ids: (host entId = uuid >> 16, buff uuid). The stored array is replaced, never mutated (the recorder hands it to its
// writer thread as is). Cost: only Linking entries are decoded; one small array per change.
internal static partial class McBuffEffectPatch
{
    private const int LogicLinking = 3;

    private static readonly Dictionary<(long Host, int Buff), long[]> _tgts = new();
    private static readonly List<long> _tgtScratch = new();

    public static bool TryGetTargets(long host, int buffUuid, out long[] targets)
        => _tgts.TryGetValue((host >> 16, buffUuid), out targets!);

    private static void Linking(long host, int buff, object logicInfo)
    {
        var raw = Bytes(Prop(logicInfo, "RawData"));
        if (raw == null || !TryDecodeLinking(raw, out bool isDelete, out int inner, _tgtScratch)) return;
        if (inner != 0) buff = inner;
        if (buff == 0) return;
        var key = (host >> 16, buff);
        _tgts.TryGetValue(key, out var old);
        var merged = new List<long>(old ?? Array.Empty<long>());
        foreach (long u in _tgtScratch)
        {
            if (isDelete) merged.Remove(u);
            else if (!merged.Contains(u)) merged.Add(u);
        }
        if (merged.Count == 0) { _tgts.Remove(key); return; }
        if (_tgts.Count > 4096) _tgts.Clear();           // safety valve, as the effect ids
        _tgts[key] = merged.ToArray();
    }

    // Whole-buffer walk (same guards as TryReadVarintField): field 1 varint bool, field 3 varint int32, field 4 int64s —
    // packed (wire type 2, proto3 default) or one varint per entry (wire type 0). False on a malformed buffer.
    private static bool TryDecodeLinking(byte[] b, out bool isDelete, out int buffUuid, List<long> targets)
    {
        isDelete = false; buffUuid = 0;
        targets.Clear();
        int i = 0;
        while (i < b.Length)
        {
            if (!Varint(b, ref i, out ulong tag)) return false;
            int field = (int)(tag >> 3), wt = (int)(tag & 7);
            if (field == 0) return false;
            switch (wt)
            {
                case 0:
                    if (!Varint(b, ref i, out ulong v)) return false;
                    if (field == 1) isDelete = v != 0;
                    else if (field == 3) buffUuid = (int)v;
                    else if (field == 4) targets.Add((long)v);
                    break;
                case 1: i += 8; break;
                case 2:
                    if (!Varint(b, ref i, out ulong len) || len > (ulong)(b.Length - i)) return false;
                    if (field == 4)
                    {
                        int end = i + (int)len;
                        while (i < end) { if (!Varint(b, ref i, out ulong u)) return false; targets.Add((long)u); }
                        if (i != end) return false;
                    }
                    else i += (int)len;
                    break;
                case 5: i += 4; break;
                default: return false;
            }
            if (i > b.Length) return false;
        }
        return true;
    }
}
