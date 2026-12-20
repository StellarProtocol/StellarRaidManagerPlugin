using System;
using System.Collections.Generic;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Replay › skill id → SkillEffectId (the key of a skill's show data) ──────────────────────────────────────
//
// ZBattleDataMgr.TryGetShowDataCore(id, EBattleDataType.ESkill = 0, …) is keyed by the SkillEffectId, NOT the skill id
// (CONFIRMED offline: the show_data blob holds 124101 / 220101 / 339517001, never 1241 / 3395170; and the 12-20 in-game
// log had every raw skill id miss with "no show data loaded"). Buffs (EBuff = 1) ARE keyed by the buff id — unchanged.
// Mapping, first hit wins:
//   1. Bokura.SkillTableBase row → EffectIDs[0] (Int32Array: Length + GetValue(int)) — 1241 → 124101, 3395170 → 339517001;
//   2. static Panda.ZGame.ZBattleUtils.GetSkillEffectId(int skillId) (dump.cs 191596);
//   3. skillId * 100 + 1 (the pattern every row above follows).
// Only for RECORDED SKILL IDS (pcast / pskill, monster `cast`, FieldTable.SkillId — a SkillTable id, e.g. 100503).
// Damage events (dmg.skill) already carry the effect id: never pass those through here.
// Cold: resolved once per skill id (cached for the session — static config data), reflection bound once.
public sealed partial class Plugin
{
    private static readonly RpTable RpTblSkill = new("Bokura.SkillTableBase");
    private readonly Dictionary<int, int> _rpSkEffect = new();   // skill id → SkillEffectId

    private static bool _rpSkEffBound;
    private static PropertyInfo? _rpSkEffIds;                    // SkillTableBase.EffectIDs
    private static MethodInfo? _rpSkEffLen, _rpSkEffAt;          // Int32Array.get_Length() / GetValue(int)
    private static MethodInfo? _rpSkEffUtil;                     // ZBattleUtils.GetSkillEffectId(int)

    /// <summary>The show-data key (SkillEffectId) of a recorded skill id. Cached; logs once per id when it falls back.</summary>
    private int RpSkEffectId(int skill)
    {
        if (skill <= 0) return skill;
        if (_rpSkEffect.TryGetValue(skill, out int e)) return e;
        RpSkEffBind();
        string src = "SkillTable";
        e = 0;
        try
        {
            if (RpTblSkill.Row(skill) is { } row && _rpSkEffIds?.GetValue(row) is { } arr)
            {
                _rpSkEffLen ??= RpSkEffMethod(arr.GetType(), "get_Length", Type.EmptyTypes);
                _rpSkEffAt  ??= RpSkEffMethod(arr.GetType(), "GetValue", new[] { typeof(int) });
                if (_rpSkEffLen?.Invoke(arr, null) is int n && n > 0 && _rpSkEffAt?.Invoke(arr, new object[] { 0 }) is int v) e = v;
            }
        }
        catch { e = 0; }
        if (e <= 0)
        {
            src = "ZBattleUtils";
            try { if (_rpSkEffUtil?.Invoke(null, new object[] { skill }) is int v) e = v; } catch { e = 0; }
        }
        if (e <= 0) { src = "id×100+1"; e = skill < int.MaxValue / 100 ? skill * 100 + 1 : skill; }
        _rpSkEffect[skill] = e;
        if (src != "SkillTable") _services.Log.Info($"[MechReplay] skill {skill}: effect id {e} via {src} (no SkillTable EffectIDs)");
        return e;
    }

    private static void RpSkEffBind()
    {
        if (_rpSkEffBound) return;
        _rpSkEffBound = true;
        const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
        try { _rpSkEffIds = StellarInterop.FindType("Bokura.SkillTableBase")?.GetProperty("EffectIDs", I); } catch { }
        try
        {
            _rpSkEffUtil = StellarInterop.FindType("Panda.ZGame.ZBattleUtils")?
                .GetMethod("GetSkillEffectId", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
        }
        catch { }
    }

    // The most-derived public instance method (Int32Array overrides TableArray<int>'s virtuals — avoid an ambiguous match).
    private static MethodInfo? RpSkEffMethod(Type t, string name, Type[] ps)
    {
        for (var c = t; c != null; c = c.BaseType)
        {
            var m = c.GetMethod(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, ps, null);
            if (m != null) return m;
        }
        return null;
    }
}
