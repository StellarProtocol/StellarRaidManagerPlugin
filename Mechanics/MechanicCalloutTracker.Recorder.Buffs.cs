using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Mechanic Recorder — the buff diff (split from Recorder.Tick.cs): buff_add / buff_change / buff_fx per recorded entity;
// buff_remove is written by the tick once a buff is no longer seen. buff_add / buff_change / buff_remove are value
// records formatted on the writer thread (69 % of a raid file's lines — no string built here); buff_fx (rare) stays a
// game-thread line. A buff the mode filters out is remembered as Skip, so its later changes / remove are dropped too
// and the filter runs once per buff instance, not per tick.
internal sealed partial class MechanicCalloutTracker
{
    // Players' SURVIVAL buffs kept in Mech mode even though a player is their source (explicit allow-list, Rule 12 — ids
    // from release_4.7 BuffTable.json NameDesign / SpecialAttr 723 AttrCantHit / 721 AttrCanLessenHP; NOT validated in
    // game which of them a raid actually shows). Everything else a player gives (class buffs, heals, party buffs, debuffs
    // on the boss) is Replay-mode only.
    private static readonly HashSet<int> SurvivalBuffs = new()
    {
        // dodge / Phantom Dash (the combat dodge's i-frames come from its skill state, not a buff — Parkour-Stamina.md)
        851375,   // 幻影冲刺后处理BUFF — Phantom Dash post-processing
        960110,   // 跑酷-虚化无敌 "Blurred State" — parkour invincibility (723 / 721)
        522101,   // 极限闪避成功反馈 — perfect-dodge success feedback
        683102,   // 极限闪避客户端BUFF — perfect dodge (IsClientBuff: probably never synced; harmless here)
        683106,   // 极限闪避后短时间无法恢复星源能量 — after a perfect dodge
        // invulnerability / cheat death
        500113,   // 复活无敌 — revive invincibility, 3 s (723 / 721)
        500115,   // 被救起来无敌 — invincible after being picked up
        521001,   // 无敌 — generic invincibility
        521003,   // 无敌 — generic invincibility (723 / 721)
        883622,   // 玩家-无敌buff — player invincibility
        851396,   // 无敌BUFF — generic
        510050,   // 通用-不可受击、无法被索敌 — can't be hit / targeted (723)
        521402,   // 不会掉血 — no HP loss (721)
        2100008,  // 3701输出小技能-冰箱 "Stasis" — damage immunity
        683101,   // 冰箱 — Stasis variant (723)
        50040,    // 嘲讽 "Taunt and Invincible" (tank)
        50056,    // 盾墙无敌二段 — Shield Wall invincibility (tank)
        900123,   // 护盾霸体 "Shield Invincibility"
        55405,    // 圣光守卫 "Aegis Ward" — prevents defeat once
        55433,    // 圣光守卫-免死 — cheat death
        2110061,  // 烈焰之心不死 "Heart of Flames" — HP floor
        // shields (the absorb amount itself is in the hp event's `sh`)
        21422, 21411,                    // 护盾 — natural / generic shield
        50005,                           // 大招护盾 — ultimate shield
        50024, 50041, 50043,             // 特攻A/B护盾, 不动如山护盾
        2100005, 2100006, 2100007,       // 格挡护盾 — block shields (DPS / tank / support)
        2100109, 2100115, 2100114,       // 生存小招-生命护盾 ×2, 献祭护盾 (tank)
        2100410, 2100411,                // 生命屏障护盾 / "Life Barrier" (healer)
        2202120, 2206152, 2201351, 2201561, 2202705,   // class-talent shields (自然护盾, 无畏之盾, 护盾, 愈战愈勇, 蓝花花)
        3003431,                         // 援护护盾 "Safeguard"
        55315,                           // 吉他大招衰减护盾 — guitar ultimate shield
        881399,                          // 玩家森系祝福护盾
        // death / revive
        2100412,  // 复苏祷言复活 — revive spell
        821046,   // 玩家复活次元切换 — player revive dimension switch
        829238,   // raid死亡传送在活着的队友身边 — raid death teleport to a living ally
        882616,   // 玩家转阶段倒计时 "On the Brink of Death"
    };

    // Mech-mode cut: keep unless a PLAYER is the source (a player, or a player-owned bullet / dummy / summon we know of);
    // fire 0 / an unrecorded fire = unknown source → kept. Player-sourced: only the survival allow-list, on players.
    private bool RecKeepBuff(bool targetIsPlayer, long fire, int id)
    {
        if (fire == 0) return true;
        bool srcPlayer = ((fire >> 6) & 31) == EntChar;
        if (!srcPlayer && _recEnts.TryGetValue(fire, out var fe) && fe.Owner != 0 && ((fe.Owner >> 6) & 31) == EntChar) srcPlayer = true;
        return !srcPlayer || (targetIsPlayer && SurvivalBuffs.Contains(id));
    }

    // Buff diff for one entity (full list, every buff id).
    private void RecBuffs(long uuid, RecEnt re, bool isPlayer, bool replay)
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
            var key = (uuid, bu);
            bool known = _recBuffs.TryGetValue(key, out var b) && b!.BaseId == id;
            if (known && b!.Skip) { b.Live = true; continue; }   // filtered by the mode: no reads, nothing written
            int layer = _piItemLayer != null ? ReadInt(_piItemLayer, item) : 1;
            long dur = ReadLong(_piItemDuration, item), create = ReadLong(_piItemCreate, item);
            int[] fx = bu != 0 && McBuffEffectPatch.TryGet(uuid, bu, out var ids) ? ids : Array.Empty<int>();
            long[]? tgt = bu != 0 && McBuffEffectPatch.TryGetTargets(uuid, bu, out var tl) ? tl : null;
            int fxHash = FxHash(fx), tgtHash = TgtHash(tgt);
            if (!known)
            {
                long fire = ReadLong(_piItemFire, item);
                _recBuffs[key] = b = new RecBuff { BaseId = id, Layer = layer, Dur = dur, Create = create, FxHash = fxHash, TgtHash = tgtHash };
                if (!replay && !RecKeepBuff(isPlayer, fire, id)) { b.Skip = true; b.Live = true; continue; }
                var it = Item(RecKind.BuffAdd);
                it.U = uuid; it.I1 = bu; it.I2 = id; it.U2 = fire; it.I3 = layer; it.A = dur; it.B = create;
                if (fx.Length > 0) it.R1 = fx;           // the patch's own array, replaced (never mutated) on change
                it.R2 = tgt;
                Put(it);
            }
            else
            {
                bool tgtChanged = b!.TgtHash != tgtHash;
                if (b.Layer != layer || b.Dur != dur || b.Create != create || tgtChanged)
                {
                    b.Layer = layer; b.Dur = dur; b.Create = create; b.TgtHash = tgtHash;
                    var it = Item(RecKind.BuffChange);
                    it.U = uuid; it.I1 = bu; it.I2 = id; it.I3 = layer; it.A = dur; it.B = create;
                    if (tgtChanged) it.R2 = tgt ?? Array.Empty<long>();   // present = changed; [] = cleared
                    Put(it);
                }
                if (b.FxHash != fxHash && fx.Length > 0)
                {
                    b.FxHash = fxHash;
                    var sb = Ev("buff_fx"); Kv(sb, "u", uuid); Kv(sb, "bu", bu); Kv(sb, "id", id); Ints(sb, "fx", fx); Emit(sb);
                }
            }
            b!.Live = true;
        }
    }

    private static int FxHash(int[] fx)
    {
        int h = 17;
        foreach (int v in fx) h = h * 31 + v;
        return fx.Length == 0 ? 0 : h;
    }

    private static int TgtHash(long[]? t)
    {
        if (t == null || t.Length == 0) return 0;
        long h = 17;
        foreach (long v in t) h = h * 31 + v;
        return (int)(h ^ (h >> 32)) | 1;                 // never 0 (0 = no list)
    }
}
