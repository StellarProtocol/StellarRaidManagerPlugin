using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// Raid buff-LESS dodge phase diagnostics (Developer Mode + "Telegraph sizes + warnings" only, log-only — Mechanic-Callouts.md "Raid tip banners", 1331156
// "Watch out for the warnings and weave through"). Two signals, raid scenes 13021-13023 only:
//   • McWarnPatch (ground-telegraph Init hook) — this partial gates it and lends it the tracker's entity readers
//     (BaseId / ModelGoComp position / name), so its host line uses the same world frame as every other diag.
//   • Dummy appear/gone for the P3 dummies 10330052-10330056 (10330051 = the pinball ball, already tracked): they are
//     NOT in the scene's relevant-monster list, so ScanEntities hands them here from its non-relevant branch — every
//     200 ms full pass while present. Same robust gone rule as the pooled balls/crystals (≥ 3 missed passes AND
//     ≥ 1 s absent). Buffs (full list, every id) are logged at appear and again whenever the set changes — a dummy
//     can get its 829322 (神之放逐aoe, 1.33 s) a pass after it spawns.
//   [MechWarn] dummy appear baseId=… uuid=… pos=… cell=… t=… buffs=[id dur/create …] appearance #N
//   [MechWarn] dummy buffs  baseId=… uuid=… t=… buffs=[…]
//   [MechWarn] dummy gone   baseId=… uuid=… t=… life=…ms absent=…ms
internal sealed partial class MechanicCalloutTracker
{
    private static readonly HashSet<int> WarnDummyIds = new() { 10330052, 10330053, 10330054, 10330055, 10330056 };
    private const long WarnDummyGoneMs = 1000;
    private const int  WarnDummyGoneMisses = 3;

    private sealed class WarnDummy
    {
        public int BaseId, N, Misses;
        public long LastSeen, Appear;
        public bool Gone = true;
        public string Buffs = "";
    }

    private readonly Dictionary<long, WarnDummy> _warnDummies = new();
    private readonly HashSet<long> _warnDummySeenPass = new();

    // Poll, inside a supported scene: hook only in the raid with the switch on (installed lazily on the first such poll;
    // uninstalled by ReleaseWarnPatchIfUnused when the switch / Developer Mode goes off and no recording needs it).
    private void WarnDiagGate(SceneDef def)
    {
        bool raid = McDiag.Telegraph && def.Kind == SceneKind.Raid;
        if (!raid) { McWarnPatch.Active = false; return; }
        EnsureWarnPatch();
        McWarnPatch.Active = true;
        McWarnPatch.Flush();
        // [MechSize] is NOT gated here — it runs in any scene on its own tick (SizeDiag.cs).
    }

    // Lazy install — first raid poll / any-scene [MechSize] tick with the switch on (SizeDiag.cs), or a Mechanic
    // Recorder start in any scene (Recorder.Warn.cs).
    // The Harmony instance is created once and reused across uninstall / re-install (it carries only these patches).
    private HarmonyLib.Harmony? _warnHarmony;

    private void EnsureWarnPatch()
    {
        if (McWarnPatch.Installed) return;
        McWarnPatch.Describe = WarnDescribe;
        BindSizeProbe();                          // [MechSize] (SizeDiag.cs)
        McWarnPatch.Install(_warnHarmony ??= _services.Harmony.Create("mechwarn"), _services.Log.Info);
    }

    /// <summary>Uninstalls the telegraph hook when neither a recording, the Telegraph switch nor the Mirror Judgment
    /// warn feed (Rules.Mirror.Warns.cs — production, while in that dungeon) needs it. Called by the plugin after any
    /// developer switch change, and by the Mirror feed when the player leaves the dungeon.</summary>
    public void ReleaseWarnPatchIfUnused()
    {
        if (Recording || McDiag.Telegraph || McWarnPatch.Live != null) return;
        McWarnPatch.Active = false;
        McSizeProbe.Reset();
        if (McWarnPatch.Installed) McWarnPatch.Uninstall();
        _warnDummies.Clear(); _warnDummySeenPass.Clear();
    }

    // McWarnPatch → "uuid=… type=… baseId=… pos=(…) cell=…" (players: + name). Entity passed when the hook has it.
    private string WarnDescribe(long uuid, object? ent)
    {
        ent ??= uuid != 0 ? GetEntity(uuid) : null;
        long type = (uuid >> 6) & 31;
        if (ent == null) return $"uuid={uuid} type={type} not-in-aoi";
        int baseId = type == EntChar ? 0 : ReadMonsterId(ent);
        var sb = new StringBuilder();
        sb.Append("uuid=").Append(uuid).Append(" type=").Append(type).Append(" baseId=").Append(baseId);
        if (type == EntChar) sb.Append(" name=").Append(NameFor(uuid));
        if (TryReadPos(ent, out var p, out _))
        {
            int cell = RaidArena.NearestCell(p.x, p.z);
            sb.Append(" pos=").Append(Fmt(p)).Append(" cell=").Append(cell >= 0 ? RaidArena.Cells[cell].Name : "none");
        }
        else sb.Append(" pos=unknown");
        return sb.ToString();
    }

    // ScanEntities, non-relevant monster/dummy branch (id already resolved), every full pass in the raid.
    private void WarnDummyScan(long uuid, long type, int id, object obj, long now)
    {
        if (type != EntDummy || !WarnDummyIds.Contains(id)) return;
        _warnDummySeenPass.Add(uuid);
        if (!_warnDummies.TryGetValue(uuid, out var d)) _warnDummies[uuid] = d = new WarnDummy { BaseId = id };
        d.Misses = 0; d.LastSeen = now;
        string buffs = WarnBuffsText(obj);
        if (d.Gone)
        {
            d.Gone = false; d.N++; d.Appear = now; d.Buffs = buffs;
            bool has = TryReadPos(obj, out var p, out _);
            int cell = has ? RaidArena.NearestCell(p.x, p.z) : -1;
            McDiag.Info($"[MechWarn] dummy appear baseId={id} uuid={uuid} pos={(has ? Fmt(p) : "unknown")} " +
                               $"cell={(cell >= 0 ? RaidArena.Cells[cell].Name : "none")} t={WarnNow()} buffs=[{buffs}] " +
                               $"appearance #{d.N}");
        }
        else if (buffs != d.Buffs)
        {
            d.Buffs = buffs;
            McDiag.Info($"[MechWarn] dummy buffs baseId={id} uuid={uuid} t={WarnNow()} +{now - d.Appear}ms buffs=[{buffs}]");
        }
    }

    // After a full pass: misses + the gone rule.
    private void WarnDummyEndPass(long now)
    {
        foreach (var kv in _warnDummies)
        {
            var d = kv.Value;
            if (d.Gone || _warnDummySeenPass.Contains(kv.Key)) continue;
            d.Misses++;
            if (d.Misses < WarnDummyGoneMisses || now - d.LastSeen < WarnDummyGoneMs) continue;
            d.Gone = true;
            McDiag.Info($"[MechWarn] dummy gone baseId={d.BaseId} uuid={kv.Key} t={WarnNow()} " +
                               $"life={d.LastSeen - d.Appear}ms absent={now - d.LastSeen}ms passes={d.Misses}");
        }
        _warnDummySeenPass.Clear();
    }

    // Every buff on the entity's full list: "baseId dur create" — not filtered to the scene's mechanic ids (829322 isn't one).
    private string WarnBuffsText(object obj)
    {
        try
        {
            var comp = Ref(_piBuffComp, obj);
            if (comp == null) return "";
            if (!_listsResolved) ResolveLists(comp);
            var list = Ref(_piFullList, comp);
            if (list == null) return "";
            var sb = new StringBuilder();
            int n = ListCount(list);
            for (int i = 0; i < n; i++)
            {
                var item = ListItem(list, i);
                if (item == null) continue;
                if (!_itemResolved) ResolveItemFields(item);
                if (_piItemBaseId == null) return "";
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(ReadInt(_piItemBaseId, item)).Append(" dur=").Append(ReadLong(_piItemDuration, item))
                  .Append(" create=").Append(ReadLong(_piItemCreate, item));
            }
            return sb.ToString();
        }
        catch { return "?"; }
    }

    private static string WarnNow() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private void ResetWarnDiag()
    {
        if (McDiag.Telegraph && McWarnPatch.Installed && (McWarnPatch.InitCalls | McWarnPatch.FallbackCalls | McWarnPatch.TipCalls) != 0)
            McDiag.Info($"[MechWarn] scene change — hook calls so far: {McWarnPatch.SummaryText}");
        _warnDummies.Clear(); _warnDummySeenPass.Clear();
    }
}
