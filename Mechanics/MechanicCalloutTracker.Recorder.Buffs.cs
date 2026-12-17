using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Recorder — the buff diff (split from Recorder.Tick.cs): buff_add / buff_change / buff_fx per recorded entity;
// buff_remove is written by the tick once a buff is no longer seen.
internal sealed partial class MechanicCalloutTracker
{
    // Buff diff for one entity (full list, every buff id).
    private void RecBuffs(long uuid, RecEnt re)
    {
        if (!re.CompTried) { re.CompTried = true; try { re.Comp = Ref(_piBuffComp, re.Obj!); } catch { re.Comp = null; } }
        if (re.Comp == null) return;
        if (!_listsResolved) ResolveLists(re.Comp);
        var list = Ref(_piFullList, re.Comp);
        if (list == null) return;
        int n = ListCount(list);
        for (int i = 0; i < n; i++)
        {
            var item = ListItem(list, i);
            if (item == null) continue;
            if (!_itemResolved) ResolveItemFields(item);
            if (_piItemBaseId == null || _piItemUuid == null) return;
            int bu = ReadInt(_piItemUuid, item), id = ReadInt(_piItemBaseId, item);
            if (id == 0) continue;
            int layer = _piItemLayer != null ? ReadInt(_piItemLayer, item) : 1;
            long dur = ReadLong(_piItemDuration, item), create = ReadLong(_piItemCreate, item);
            int[] fx = bu != 0 && McBuffEffectPatch.TryGet(uuid, bu, out var ids) ? ids : Array.Empty<int>();
            int fxHash = FxHash(fx);
            var key = (uuid, bu);
            if (!_recBuffs.TryGetValue(key, out var b) || b.BaseId != id)
            {
                _recBuffs[key] = b = new RecBuff { BaseId = id, Layer = layer, Dur = dur, Create = create, FxHash = fxHash };
                var sb = Ev("buff_add");
                Kv(sb, "u", uuid); Kv(sb, "bu", bu); Kv(sb, "id", id); Kv(sb, "fire", ReadLong(_piItemFire, item));
                Kv(sb, "layer", layer); Kv(sb, "dur", dur); Kv(sb, "create", create);
                if (fx.Length > 0) Ints(sb, "fx", fx);
                Emit(sb);
            }
            else
            {
                if (b.Layer != layer || b.Dur != dur || b.Create != create)
                {
                    b.Layer = layer; b.Dur = dur; b.Create = create;
                    var sb = Ev("buff_change");
                    Kv(sb, "u", uuid); Kv(sb, "bu", bu); Kv(sb, "id", id); Kv(sb, "layer", layer); Kv(sb, "dur", dur); Kv(sb, "create", create);
                    Emit(sb);
                }
                if (b.FxHash != fxHash && fx.Length > 0)
                {
                    b.FxHash = fxHash;
                    var sb = Ev("buff_fx"); Kv(sb, "u", uuid); Kv(sb, "bu", bu); Kv(sb, "id", id); Ints(sb, "fx", fx); Emit(sb);
                }
            }
            b.Live = true;
        }
    }

    private static int FxHash(int[] fx)
    {
        int h = 17;
        foreach (int v in fx) h = h * 31 + v;
        return fx.Length == 0 ? 0 : h;
    }
}
