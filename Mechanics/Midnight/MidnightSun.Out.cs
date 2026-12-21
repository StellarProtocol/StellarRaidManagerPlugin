using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Midnight Sun OUTPUTS + text caches + geometry. Rows / cards are pooled per key; every text is cached and rebuilt only
// when what it says changes (seconds, a count, a name set, the UI language) — the rules run at ≤ 10 Hz and must not
// allocate per tick (Plugin-Performance-Rules §2). Map labels are English (map font) and come from per-prefix tables.
internal sealed partial class MidnightSun
{
    // Palette slots (MechanicCalloutData.Palette): spec colours yellow / green / red / orange / purple.
    internal const int CYellow = 0, CGreen = 1, CRed = 3, COrange = 5,
                       CWhite = 14, CGrey = 15, CPurple = 16;   // = MechanicCalloutData.IceSlot / GreySlot / PurpleSlot (literal: the harness compiles this file alone)
    private const string HexYellow = "#FACC15", HexGreen = "#22C55E", HexRed = "#EF4444", HexOrange = "#F97316";

    public readonly List<MsRow>   Rows   = new();
    public readonly List<MsCard>  Cards  = new();      // lowest Prio first
    public readonly List<MsShape> Shapes = new();
    /// <summary>Map marks that stay put for a whole phase (no-entry centre, solid yellow circles): the painter bakes them into
    /// its cached base layer, keyed by StaticKey (changes only when the set changes).</summary>
    public readonly List<MsShape> Static = new();
    public string StaticKey { get; private set; } = "";

    private readonly Dictionary<string, MsRow>  _rowPool  = new();
    private readonly Dictionary<string, MsCard> _cardPool = new();
    private string? _lang;

    private void BeginOut()
    {
        Rows.Clear(); Cards.Clear(); Shapes.Clear();
        string? lang = McText.Loc?.Language;
        if (lang != _lang) { _lang = lang; _f1.Clear(); _f2.Clear(); _fs.Clear(); _names.Clear(); _detail.Clear(); }
    }

    private void EndOut()
    {
        // Insertion sort by priority (≤ a handful of cards).
        for (int i = 1; i < Cards.Count; i++)
        {
            var c = Cards[i]; int j = i - 1;
            while (j >= 0 && Cards[j].Prio > c.Prio) { Cards[j + 1] = Cards[j]; j--; }
            Cards[j + 1] = c;
        }
    }

    private void ClearOut()
    {
        Rows.Clear(); Cards.Clear(); Shapes.Clear(); Static.Clear(); StaticKey = "";
    }

    private MsRow Row(string key, string label, int color, int order, long start = 0, long end = 0, string detail = "")
    {
        if (!_rowPool.TryGetValue(key, out var r)) _rowPool[key] = r = new MsRow { Key = key };
        r.Label = label; r.Color = color; r.Order = order; r.Start = start; r.End = end; r.Detail = detail;
        Rows.Add(r);
        return r;
    }

    private void Card(string key, int prio, string caption, string headline, string line, int color, bool danger,
                      long start = 0, long end = 0, bool calm = false)
    {
        if (!_cardPool.TryGetValue(key, out var c)) _cardPool[key] = c = new MsCard { Key = key };
        c.Prio = prio; c.Caption = caption; c.Headline = headline; c.Line = line; c.Color = color; c.Danger = danger;
        c.Calm = calm && !danger;
        c.Start = start; c.End = end;
        Cards.Add(c);
    }

    // ── Shapes ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void Circle(List<MsShape> to, float x, float z, float r, int color, float fill, bool dashed = false, bool clip = true,
                        bool faint = false) =>
        to.Add(new MsShape { Kind = MsShapeKind.Circle, X = x, Z = z, R = r, Color = color, Fill = fill, Dashed = dashed,
                             Clip = clip, Faint = faint });

    private void Text(List<MsShape> to, float x, float z, string? label, int color, float scale = 2.2f)
    {
        if (string.IsNullOrEmpty(label)) return;
        to.Add(new MsShape { Kind = MsShapeKind.Text, X = x, Z = z, Label = label, Color = color, Scale = scale });
    }

    private void Mark(MsShapeKind kind, float x, float z, int color, string? label = null) =>
        Shapes.Add(new MsShape { Kind = kind, X = x, Z = z, Color = color, Label = label });

    // ── Localized text caches ───────────────────────────────────────────────────────────────────────────────────────
    private readonly Dictionary<(string, int), string> _f1 = new();
    private readonly Dictionary<(string, int, int), string> _f2 = new();
    private readonly Dictionary<(string, string), string> _fs = new();

    private static string L(string key) => McText.L(key);

    private string F1(string key, int a)
    {
        if (_f1.TryGetValue((key, a), out var s)) return s;
        if (_f1.Count > 512) _f1.Clear();
        return _f1[(key, a)] = McText.F(key, a);
    }

    private string F2(string key, int a, int b)
    {
        if (_f2.TryGetValue((key, a, b), out var s)) return s;
        if (_f2.Count > 512) _f2.Clear();
        return _f2[(key, a, b)] = McText.F(key, a, b);
    }

    private string FS(string key, string a)
    {
        if (_fs.TryGetValue((key, a), out var s)) return s;
        if (_fs.Count > 512) _fs.Clear();
        return _fs[(key, a)] = McText.F(key, a);
    }

    /// <summary>Whole seconds left (rounded up), ≥ 0.</summary>
    private int Secs(long end) => end <= _now ? 0 : (int)((end - _now + 999) / 1000);

    // Display name: "You" for the viewed player, else the source's cached name.
    private readonly Dictionary<long, string> _names = new();

    private string NameOf(long uuid)
    {
        if (IsSelf(uuid)) return L("rm.mech.ms.you");
        if (_names.TryGetValue(uuid, out var n)) return n;
        n = _f.Name?.Invoke(uuid) ?? "";
        if (n.Length == 0) return McText.F("rm.mech.player", uuid >> 16);
        if (_names.Count > 64) _names.Clear();
        return _names[uuid] = n;
    }

    // "On: <b>You</b>, Anya, Cecil" (+ " · <suffix>") for a uuid set — rebuilt only when the set (or self) changes.
    private readonly Dictionary<string, (long Sig, string Text)> _detail = new();

    private string OnList(string cacheKey, List<long> ids, string suffix = "")
    {
        long sig = ids.Count * 7919L + _self * 31 + suffix.GetHashCode();
        foreach (long u in ids) sig = sig * 1_000_003L + u;
        if (_detail.TryGetValue(cacheKey, out var c) && c.Sig == sig) return c.Text;
        var sb = new System.Text.StringBuilder();
        foreach (long u in ids)
            if (IsSelf(u)) { sb.Append("<b><color=").Append(HexYellow).Append('>').Append(NameOf(u)).Append("</color></b>"); break; }
        foreach (long u in ids)
        {
            if (IsSelf(u)) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(NameOf(u));
        }
        string text = McText.F("rm.mech.ms.on", sb.ToString());
        if (suffix.Length > 0) text += " · " + suffix;
        _detail[cacheKey] = (sig, text);
        return text;
    }

    /// <summary>Cache any composed detail by an explicit signature (a count, seconds, uuids …).</summary>
    private bool Cached(string cacheKey, long sig, out string text)
    {
        if (_detail.TryGetValue(cacheKey, out var c) && c.Sig == sig) { text = c.Text; return true; }
        text = ""; return false;
    }

    private string Store(string cacheKey, long sig, string text) { _detail[cacheKey] = (sig, text); return text; }

    private static string Col(string hex, string s) => "<color=" + hex + ">" + s + "</color>";

    // ── Map labels (English, map font): "OUT 4", "TANK 2.6", "STAND 2.1" … from lazily filled tables ─────────────────
    private static readonly Dictionary<(string, int), string> MapTexts = new();

    /// <summary>prefix + whole seconds (rounded up).</summary>
    private string MapSec(string prefix, long end)
    {
        int s = Secs(end);
        if (MapTexts.TryGetValue((prefix, s), out var t)) return t;
        return MapTexts[(prefix, s)] = prefix.Length > 0 ? prefix + " " + s : s.ToString();
    }

    /// <summary>prefix + seconds with one decimal (e.g. "TANK 2.6"); the map font has a '.' glyph.</summary>
    private string MapDec(string prefix, long end)
    {
        int d = end <= _now ? 0 : (int)Math.Min(999, (end - _now + 99) / 100);
        if (MapTexts.TryGetValue((prefix, -1 - d), out var t)) return t;
        string v = (d / 10) + "." + (d % 10);
        return MapTexts[(prefix, -1 - d)] = prefix.Length > 0 ? prefix + " " + v : v;
    }

    private static readonly string[] Digits = { "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" };
    private static string Digit(int n) => (uint)n < 10u ? Digits[n] : "?";

    // ── Geometry (yaw: 0 = +Z, 90 = +X, clockwise from above; forward = (sin, cos)) ──────────────────────────────────
    private static (float X, float Z) Fwd(float yawDeg)
    {
        float r = yawDeg * MathF.PI / 180f;
        return (MathF.Sin(r), MathF.Cos(r));
    }

    private static bool InCircle(float px, float pz, float cx, float cz, float r)
    {
        float dx = px - cx, dz = pz - cz;
        return dx * dx + dz * dz <= r * r;
    }

    /// <summary>Inside a box that starts at (ox, oz) and runs `len` along yaw, `w` wide.</summary>
    private static bool InBox(float px, float pz, float ox, float oz, float yaw, float w, float len)
    {
        var (fx, fz) = Fwd(yaw);
        float dx = px - ox, dz = pz - oz;
        float along = dx * fx + dz * fz, side = dx * fz - dz * fx;
        return along >= 0f && along <= len && MathF.Abs(side) <= w / 2f;
    }

    private static bool InFan(float px, float pz, float cx, float cz, float r, float yaw, float half)
    {
        float dx = px - cx, dz = pz - cz;
        if (dx * dx + dz * dz > r * r) return false;
        if (dx * dx + dz * dz < 1e-4f) return true;
        float ang = MathF.Atan2(dx, dz) * 180f / MathF.PI;
        return MathF.Abs(Wrap(ang - yaw)) <= half;
    }

    internal static float Wrap(float d)
    {
        d %= 360f;
        if (d > 180f) d -= 360f; else if (d <= -180f) d += 360f;
        return d;
    }

    private static float Bearing(float x, float z) => MathF.Atan2(x, z) * 180f / MathF.PI;
}
