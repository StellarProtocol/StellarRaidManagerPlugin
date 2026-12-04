using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Stellar.RaidManager;

// Death Recap — English for the developers' (Chinese) NameDesign, used when a skill/buff has no real English name.
// The table is Data\DeathRecapDesignNames.en.tsv (`<chinese>\t<english>` per line), embedded in the DLL so the deploy
// folder doesn't change. Loaded lazily on the FIRST lookup (= the first death needing a design name), never at plugin
// init and never per frame: ~11.6k lines is a one-off parse we don't want on world entry (Plugin-Performance-Rules.md).
public sealed partial class Plugin
{
    private const string DrDesignEnResource = "Stellar.RaidManager.Data.DeathRecapDesignNames.en.tsv";   // LogicalName in the .csproj
    private Dictionary<string, string>? _drDesignEn;                                // null = not loaded yet

    // English for a design name, or null (no entry / table missing). Key is matched exactly after Trim().
    private string? DrTranslateDesign(string zh)
    {
        var map = _drDesignEn ??= DrLoadDesignEn();
        return map.TryGetValue(zh.Trim(), out var en) && en.Length > 0 ? en : null;
    }

    // Never throws: a missing resource or bad lines leave an empty (or partial) map + one warning.
    private Dictionary<string, string> DrLoadDesignEn()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        int bad = 0;
        try
        {
            using var s = typeof(Plugin).Assembly.GetManifestResourceStream(DrDesignEnResource);
            if (s == null)
            {
                _services.Log.Warning($"[DeathRecap] design-name translations missing (resource {DrDesignEnResource})");
                return map;
            }
            // UTF-8; detectEncoding also swallows a BOM if a regenerated file ever has one.
            using var r = new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = r.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                int tab = line.IndexOf('\t');
                if (tab <= 0) { bad++; continue; }
                string zh = line.Substring(0, tab).Trim(), en = line.Substring(tab + 1).Trim();
                if (zh.Length == 0 || en.Length == 0) { bad++; continue; }
                map[zh] = en;   // a duplicate key: last line wins
            }
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[DeathRecap] design-name translations failed to load: {ex.Message}");
            return map;
        }
        if (bad > 0) _services.Log.Warning($"[DeathRecap] design-name translations: {bad} malformed line(s) skipped");
        return map;
    }
}
