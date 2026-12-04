using System.Collections.Generic;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Death Recap — string columns the framework's GameData does not expose, read straight off the game's config tables.
// Every Bokura.<X>TableBase has the same shape: static GetTable(bool AutoLoad) → ZTable<int, X>, whose 3-arg
// TryGetValue(id, out row, errorWhenNotFound) finds the row; the column is an IL2CPP property (never a FieldInfo).
// Mirrors TargetLens BossDbmTracker / Boss-DBM-Skill-Timers.md. Cold path: called only while building a death record
// (never per hit), and each id is looked up once (cached, misses too) — Plugin-Performance-Rules.md.
public sealed partial class Plugin
{
    private sealed class DrTableText
    {
        private readonly string _typeName, _column;
        private bool _resolved;
        private MethodInfo? _getTable, _tryGet;
        private object? _table;
        private PropertyInfo? _prop;
        private readonly Dictionary<int, string> _cache = new();

        public DrTableText(string typeName, string column) { _typeName = typeName; _column = column; }

        // The column's text for row `id`, or "" (no row / empty / table not loaded yet).
        public string Get(int id)
        {
            if (_cache.TryGetValue(id, out var hit)) return hit;
            if (!TryBindTable()) return "";          // table not loaded yet → not cached, asked again next death
            string text = "";
            try
            {
                var args = new object?[] { id, null, false };   // errorWhenNotFound = false: a miss must not log a game error
                if (_tryGet!.Invoke(_table, args) is true && args[1] is { } row)
                {
                    _prop ??= row.GetType().GetProperty(_column, BindingFlags.Public | BindingFlags.Instance);
                    text = _prop?.GetValue(row) as string ?? "";
                }
            }
            catch { }
            _cache[id] = text;
            return text;
        }

        private bool TryBindTable()
        {
            try
            {
                if (!_resolved)
                {
                    _resolved = true;
                    var t = StellarInterop.FindType(_typeName);
                    if (t != null)
                        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                            if (m.Name == "GetTable" && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(bool))
                            { _getTable = m; break; }
                }
                if (_getTable == null) return false;
                _table ??= _getTable.Invoke(null, new object[] { false });   // retried until the table is loaded
                if (_table == null) return false;
                if (_tryGet == null)
                    foreach (var m in _table.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                        if (m.Name == "TryGetValue" && m.GetParameters().Length == 3) { _tryGet = m; break; }
                return _tryGet != null;
            }
            catch { return false; }
        }
    }

    // DbmTable[skillId*100+1].Content = the boss countdown's name for that skill (pattern inferred, KB "Who killed me?").
    private readonly DrTableText _drDbmContent   = new("Bokura.DbmTableBase", "Content");
    // NameDesign = the developers' internal (Chinese) name, e.g. 300031 Name "场地标记01" / NameDesign "点名放毒".
    private readonly DrTableText _drSkillDesign  = new("Bokura.SkillTableBase", "NameDesign");
    private readonly DrTableText _drBuffDesign   = new("Bokura.BuffTableBase", "NameDesign");
}
