using System;
using System.Collections.Generic;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — GENERIC scene facts from the recording: which map to load, where the arena centre is, which
// mechanic objects belong to it ───────────────────────────────────────────────────────────────────────────────────────
//
// Map: SceneTable[session.scene].SceneResourceId → SceneResourceTable[id].SceneFile (13031 → "scenes/dng_raid_004"),
// read from the game's own config tables at load (Bokura.<X>TableBase.GetTable(bool) → ZTable<int, X>.TryGetValue(id,
// out row, false); columns are IL2CPP PROPERTIES — the Death Recap / Boss-DBM pattern). SceneLoadType 1 / 2 (streamed
// open-world / multi-part scenes) are not specially supported: the main SceneFile is loaded and the type is logged.
// No row / no file → the Map row says so and the rest of the replay works without it.
// Centre (the recorded point that lands on the anchor — rings, actors, players and the map all use it): there is no
// arena centre in the tables (BornId unusable, MonsterFightArea 0), so it comes from the recording:
//   1. the first position of the boss (a monster whose MonsterTable row is a boss — IGameDataWorld.GetMonster.IsBoss);
//   2. else the first position of the most-sampled non-player monster;
//   3. else the centroid of the monsters' first positions;
//   4. else the local player's median x / z at their first recorded height (the old non-Twilight fallback).
// Player summons (MonsterTable DefaultCamp 999 — Resonance / talent pets, plus the arena marker 103202) never count.
// Twilight's Edge: Lampsis 103400 spawns at (0, 350, 0) = the old fixed centre exactly.
// Mechanic objects: per-scene DATA (RpObjSets) — the monster ids drawn as local models with the map (Twilight's Edge: the
// three rune-wheel rings + their glyphs). Another raid's objects are one more entry, no code.
// All cold: once per load (a few dozen table reads, cached).
public sealed partial class Plugin
{
    private const int RpCampPlayerSummon = 999;               // MonsterTable.DefaultCamp of player Resonance / talent summons

    /// <summary>Mechanic objects of a scene range: monster ids (ModelID = the same id for these ESimple models) + whether the
    /// rune-wheel glyphs (Runes.cs, exactly three rings inner → outer) apply.</summary>
    private sealed class RpObjSet
    {
        public int SceneLo, SceneHi;
        public int[] Bases = Array.Empty<int>();
        public bool Runes;
    }
    private static readonly RpObjSet[] RpObjSets =
    {
        new() { SceneLo = 13031, SceneHi = 13033, Bases = new[] { 103401, 103402, 103403 }, Runes = true },   // Twilight's Edge
    };

    private RpObjSet? _rpObj;                                 // the loaded recording's set (null = none)
    private bool[] _rpObjPresent = Array.Empty<bool>();      // per _rpObj.Bases index: the recording has that entity
    private Vector3 _rpCentre;
    private string _rpMapAddr = "", _rpMapScene = "";         // "scenes/dng_raid_004" / "dng_raid_004"; "" = no map
    private string _rpSceneName = "";

    private static RpObjSet? RpObjSetFor(int scene)
    {
        foreach (var s in RpObjSets) if (scene >= s.SceneLo && scene <= s.SceneHi) return s;
        return null;
    }

    private static bool RpIsObjectBase(int baseId)
    {
        foreach (var s in RpObjSets) if (Array.IndexOf(s.Bases, baseId) >= 0) return true;
        return false;
    }

    // ── on load (OnReplayLoaded, game thread) ─────────────────────────────────────────────────────────────────────
    private void RpResolveScene()
    {
        var d = _rp!;
        _rpObj = RpObjSetFor(d.Scene);
        // Only the listed bases that ACTUALLY appear in this recording (user 12-22: the Midnight Sun recording 195120 has no
        // 103401–03 ring entity, yet the Phase I rings were always spawned for scenes 13031–13033). World.cs then keeps a
        // model out only while an entity of that base is alive at the replay time (spawn → despawn, follows a seek).
        if (_rpObj != null)
        {
            _rpObjPresent = new bool[_rpObj.Bases.Length];
            var have = new List<int>();
            for (int i = 0; i < _rpObj.Bases.Length; i++)
                if (d.Of(_rpObj.Bases[i]).Length > 0) { _rpObjPresent[i] = true; have.Add(_rpObj.Bases[i]); }
            _services.Log.Info($"[MechReplay] mechanic models: {(have.Count > 0 ? string.Join("/", have) : "none")} from the recording " +
                               $"({have.Count} of {_rpObj.Bases.Length} listed)");
            if (have.Count == 0) _rpObj = null;
        }
        _rpSceneName = d.SceneName;
        if (_rpSceneName.Length == 0) try { _rpSceneName = _services.GameData.World.GetScene(d.Scene)?.Name ?? ""; } catch { }
        if (_rpSceneName.Length == 0) _rpSceneName = d.Scene.ToString();
        _rpMapAddr = _rpMapScene = "";
        int res = RpTblScene.Int(d.Scene, "SceneResourceId");
        string file = res > 0 ? RpTblRes.Str(res, "SceneFile") : "";
        int type = res > 0 ? RpTblRes.Int(res, "SceneLoadType") : -1;
        if (file.Length > 0)
        {
            _rpMapAddr = file;
            int slash = file.LastIndexOf('/');
            _rpMapScene = slash >= 0 ? file.Substring(slash + 1) : file;
        }
        _services.Log.Info($"[MechReplay] scene {d.Scene} \"{_rpSceneName}\": SceneResourceId {res}, map " +
                           (file.Length > 0 ? $"\"{file}\" (SceneLoadType {type}{(type is 1 or 2 ? " — multi-part / streamed: only the main file loads" : "")})"
                                            : "not found (Load map off)") +
                           $"; mechanic objects {(_rpObj != null ? string.Join("/", _rpObj.Bases) : "none")}");
    }

    private void RpComputeCentre()
    {
        var d = _rp!;
        ReplayEnt? boss = null, most = null;
        int mostN = 0, n = 0;
        double sx = 0, sy = 0, sz = 0;
        foreach (var kv in d.ByBase)
        {
            var list = kv.Value;
            if (list.Length == 0 || !list[0].IsMonster || RpTblMon.Int(kv.Key, "DefaultCamp") == RpCampPlayerSummon) continue;
            bool isBoss = RpMonBoss(kv.Key);
            foreach (var e in list)
            {
                if (e.T.Length == 0) continue;
                if (isBoss && (boss == null || e.T[0] < boss.T[0])) boss = e;
                if (e.T.Length > mostN) { most = e; mostN = e.T.Length; }
                sx += e.X[0]; sy += e.Y[0]; sz += e.Z[0]; n++;
            }
        }
        string why;
        if (boss != null) { _rpCentre = new Vector3(boss.X[0], boss.Y[0], boss.Z[0]); why = $"boss {boss.Base} first position"; }
        else if (most != null) { _rpCentre = new Vector3(most.X[0], most.Y[0], most.Z[0]); why = $"most-present monster {most.Base}"; }
        else if (n > 0) { _rpCentre = new Vector3((float)(sx / n), (float)(sy / n), (float)(sz / n)); why = $"centroid of {n} monsters"; }
        else
        {
            var me = d.Ent(d.Local);
            _rpCentre = new Vector3(d.CenterX, me != null && me.Y.Length > 0 ? me.Y[0] : 0f, d.CenterZ);
            why = "no monsters — my median position";
        }
        _services.Log.Info($"[MechReplay] replay centre {V(_rpCentre)} ({why})");
    }

    private readonly Dictionary<int, bool> _rpBossCache = new();

    private bool RpMonBoss(int baseId)
    {
        if (_rpBossCache.TryGetValue(baseId, out bool b)) return b;
        try { b = _services.GameData.World.GetMonster(baseId)?.IsBoss ?? false; } catch { b = false; }
        _rpBossCache[baseId] = b;
        return b;
    }

    // ── game config tables (cold, cached per id; misses cached too) ───────────────────────────────────────────────
    private static readonly RpTable RpTblScene = new("Bokura.SceneTableBase"), RpTblRes = new("Bokura.SceneResourceTableBase"),
                                    RpTblMon = new("Bokura.MonsterTableBase"), RpTblModel = new("Bokura.ModelTableBase"),
                                    RpTblField = new("Bokura.FieldTableBase");

    /// <summary>One Bokura.&lt;X&gt;TableBase: row by id, then int / float / string columns by name. GetTable(false) first, then
    /// GetTable(true) once (loads a table the client never needed so far — cold, dev tool only).</summary>
    private sealed class RpTable
    {
        private readonly string _type;
        private bool _resolved, _autoTried;
        private MethodInfo? _getTable, _tryGet;
        private object? _table;
        private readonly Dictionary<int, object?> _rows = new();
        private readonly Dictionary<string, PropertyInfo?> _cols = new(StringComparer.Ordinal);

        public RpTable(string type) { _type = type; }

        public object? Row(int id)
        {
            if (_rows.TryGetValue(id, out var r)) return r;
            if (!Bind()) return null;                         // not cached: asked again later
            r = null;
            try
            {
                var args = new object?[] { id, null, false };  // errorWhenNotFound = false: a miss must not log a game error
                if (_tryGet!.Invoke(_table, args) is true) r = args[1];
            }
            catch { }
            _rows[id] = r;
            return r;
        }

        public int Int(int id, string col) => Row(id) is { } r && Col(r, col)?.GetValue(r) is int v ? v : 0;
        public float Float(int id, string col) => Row(id) is { } r && Col(r, col)?.GetValue(r) is float v ? v : 0f;
        public long Long(int id, string col) => Row(id) is { } r && Col(r, col)?.GetValue(r) is long v ? v : 0L;
        public string Str(int id, string col) => Row(id) is { } r ? Col(r, col)?.GetValue(r) as string ?? "" : "";

        private PropertyInfo? Col(object row, string col)
        {
            if (_cols.TryGetValue(col, out var p)) return p;
            p = row.GetType().GetProperty(col, BindingFlags.Public | BindingFlags.Instance);
            _cols[col] = p;
            return p;
        }

        private bool Bind()
        {
            try
            {
                if (!_resolved)
                {
                    _resolved = true;
                    var t = StellarInterop.FindType(_type);
                    if (t != null)
                        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                            if (m.Name == "GetTable" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(bool))
                            { _getTable = m; break; }
                }
                if (_getTable == null) return false;
                _table ??= _getTable.Invoke(null, new object[] { false });
                if (_table == null && !_autoTried) { _autoTried = true; _table = _getTable.Invoke(null, new object[] { true }); }
                if (_table == null) return false;
                if (_tryGet == null)
                    foreach (var m in _table.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        if (m.Name == "TryGetValue" && m.GetParameters().Length == 3) { _tryGet = m; break; }
                return _tryGet != null;
            }
            catch { return false; }
        }
    }
}
