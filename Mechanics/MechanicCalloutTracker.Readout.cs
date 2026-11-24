using System.Collections.Generic;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// Developer readout + the scan-side developer logs (Mechanic Developer window, Plugin.MechanicDev.Readout.cs). Ported
// from the Experiment diagnostics lab (its Plugin.MechanicCallouts.cs readout + Scan/WideScan/MonsterId diag lines).
// The counters are plain field writes the scan does anyway (no allocation); every string here is built only when the
// developer window polls it (≤ its refresh rate) or when a McDiag switch is on. Values stay English (developer readout).
internal sealed partial class MechanicCalloutTracker
{
    // ── Readout values (set by PollCore / ScanEntities / SampleCasts / ReadMarkers) ──
    public string SceneLabel      { get; private set; } = "";
    public bool   SceneSupported  { get; private set; }
    public int    EntitiesScanned { get; private set; }
    public int    MonstersScanned { get; private set; }
    public int    MatchedBuffs    { get; private set; }
    public int    CastsSeen       { get; private set; }
    public int    MarkersFound    { get; private set; }
    public string LastError       { get; private set; } = "";

    /// <summary>Death Recap carrier memory (Carriers.cs) — on only while Developer Mode + Death Recap are on.</summary>
    public bool CarriersOn { get; set; }

    public string EffectCaptureText =>
        $"OnAddBuff {McBuffEffectPatch.HitsAddBuff} / OnBuffEffectSync {McBuffEffectPatch.HitsEffectSync} / " +
        $"parseBuff {McBuffEffectPatch.HitsParseBuff} / {McBuffEffectPatch.WatchBuffId} hits {McBuffEffectPatch.HitsWatch}";

    // "Monster ids: resolved N/M" — candidates are only collected in Developer Mode (MonsterId.cs).
    private readonly HashSet<long> _monsterCandidates = new();
    private readonly HashSet<long> _loggedIdTypes = new();
    public string MonsterIdsText => McDiag.Readout ? $"{_monsterIds.Count}/{_monsterCandidates.Count}" : $"{_monsterIds.Count}";

    // Wide scan (WideScan.cs) — one pass per second.
    private int _wideChecked, _wideHits;
    private long _wideTicks0;
    private double _wideMs;
    public string WideScanText => _scene != null
        ? $"{_wideChecked} other entities, {_wideHits} mechanic-buff hits, {_wideMs:0.00} ms (every 1 s)"
        : "-";

    // Raid floor grid (Floor.cs) — tiles seen + damaged cells.
    public string FloorText
    {
        get
        {
            if (_scene?.Kind != SceneKind.Raid) return "-";
            int tiles = 0, cr = 0, de = 0;
            foreach (var c in _floor)
            {
                if (c.TileUuid != 0) tiles++;
                if (c.State == FloorState.Cracked) cr++; else if (c.State == FloorState.Destroyed) de++;
            }
            return $"{tiles} tiles, {cr} cracked, {de} destroyed";
        }
    }

    /// <summary>The supported scene being tracked (null outside one) — the developer Hit Offsets list.</summary>
    internal SceneDef? CurrentScene => _scene;

    // ── Scan-side developer logs ────────────────────────────────────────────────────────────────────────────────
    private readonly HashSet<int> _loggedUnknown = new();
    private readonly HashSet<int> _loggedRaidRange = new();
    private readonly HashSet<(int, string)> _loggedCarrier = new();
    private readonly Dictionary<int, string> _monsterKindText = new(), _otherKindText = new();

    private void ResetDevScene()
    {
        _monsterCandidates.Clear(); _loggedIdTypes.Clear(); _loggedUnknown.Clear(); _loggedRaidRange.Clear();
        _loggedCarrier.Clear(); CastsSeen = 0; MarkersFound = 0; ResetMapDiag(); ResetRingDiag();
        if (McDiag.Logs) McDiag.Info($"[MechCallout] scene {SceneId} (framework {FrameworkSceneId}) — per-scene diagnostics reset");
    }

    // A full-list buff that isn't a scene mechanic id (Scan.cs, only while Mechanic logs / Log unknown buffs is on).
    private void DevUnlistedBuff(long uuid, int baseId, object item, object comp, bool isPlayer)
    {
        if (McDiag.Logs) LogRaidRange(uuid, baseId, item, isPlayer ? "player" : "monster");
        if (!McDiag.Unknown || !isPlayer || _loggedUnknown.Count >= 512 || _loggedUnknown.Contains(baseId)) return;
        int buffUuid = _piItemUuid != null ? ReadInt(_piItemUuid, item) : 0;
        if (buffUuid != 0 && ReadShownUuids(comp).Contains(buffUuid)) return;   // on the game's own buff bar → not a mechanic
        if (!_loggedUnknown.Add(baseId)) return;
        int layer = _piItemLayer != null ? ReadInt(_piItemLayer, item) : 1;
        McDiag.Info($"[MechCallout] unknown hidden buff {baseId} on {NameFor(uuid)} (scene {SceneId}, " +
                    $"layer {layer}, dur {ReadLong(_piItemDuration, item)}ms, fire {ReadLong(_piItemFire, item)})");
    }

    // Raid range 829100-829399 buffs the table doesn't list — once per id per scene.
    private void LogRaidRange(long uuid, int baseId, object item, string carrier)
    {
        if (baseId < 829100 || baseId > 829399 || _scene == null || _scene.MechanicBuffs.Contains(baseId)) return;
        if (!_loggedRaidRange.Add(baseId)) return;
        McDiag.Info($"[MechMinimap] unlisted raid buff {baseId} on {carrier} uuid={uuid} " +
                    $"layer={(_piItemLayer != null ? ReadInt(_piItemLayer, item) : 0)} fire={ReadLong(_piItemFire, item)}");
    }

    // First sighting of each (mechanic buff, carrier kind) in the scene — where a mechanic actually lives.
    private void LogGridCarriers()
    {
        foreach (var b in _buffs)
        {
            var e = Ent(b.Target);
            string kind = e != null ? (e.IsPlayer ? "player" : KindText(_monsterKindText, e.MonsterId, "monster id="))
                                    : KindText(_otherKindText, (int)((b.Target >> 6) & 31), "other type=");
            if (!_loggedCarrier.Add((b.BaseId, kind))) continue;
            McDiag.Info($"[MechMinimap] {(RaidGridSignals.Contains(b.BaseId) ? "grid" : "mechanic")} buff {b.BaseId} on {kind} " +
                        $"uuid={b.Target} fire={b.Fire}");
        }
    }

    private static string KindText(Dictionary<int, string> cache, int id, string prefix)
    {
        if (!cache.TryGetValue(id, out var s)) cache[id] = s = prefix + id;
        return s;
    }

    // Buff uuids on the game's own (showed) buff bar — the "unknown buff" filter.
    private readonly HashSet<int> _shownScratch = new();
    private HashSet<int> ReadShownUuids(object comp)
    {
        _shownScratch.Clear();
        try
        {
            var list = Ref(_piShowedList, comp);
            if (list == null || _piItemUuid == null) return _shownScratch;
            int n = ListCount(list);
            for (int i = 0; i < n; i++)
            {
                var item = ListItem(list, i);
                if (item != null) _shownScratch.Add(ReadInt(_piItemUuid, item));
            }
        }
        catch { }
        return _shownScratch;
    }
}
