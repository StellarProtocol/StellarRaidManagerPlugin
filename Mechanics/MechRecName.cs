using System;
using System.IO;

namespace Stellar.RaidManager;

// Mechanic Recorder file names, one place for the recorder status count and the replay file picker:
//   mechrec_<scene>_<yyyyMMdd_HHmmss>.jsonl                       (before 2026-12-17)
//   mechrec_<scene>_<yyyyMMdd_HHmmss>_<mech|replay>.jsonl.gz      (Recorder modes, gzip — MechRecWriter.cs)
internal static class MechRecName
{
    /// <summary>Every recording in <paramref name="folder"/>: plain .jsonl and compressed .jsonl.gz.</summary>
    public static string[] Files(string folder)
    {
        var plain = Directory.GetFiles(folder, "mechrec_*.jsonl");
        var gz = Directory.GetFiles(folder, "mechrec_*.jsonl.gz");
        if (gz.Length == 0) return plain;
        var all = new string[plain.Length + gz.Length];
        plain.CopyTo(all, 0); gz.CopyTo(all, plain.Length);
        return all;
    }

    /// <summary>"mechrec_13031_20261217_120000" + its mode ("mech" / "replay", "" for an old file).</summary>
    public static string Stem(string path, out string mode)
    {
        string n = Path.GetFileName(path);
        if (n.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 3);
        if (n.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 6);
        mode = "";
        if (n.EndsWith("_replay", StringComparison.Ordinal)) { mode = "replay"; n = n.Substring(0, n.Length - 7); }
        else if (n.EndsWith("_mech", StringComparison.Ordinal)) { mode = "mech"; n = n.Substring(0, n.Length - 5); }
        return n;
    }
}
