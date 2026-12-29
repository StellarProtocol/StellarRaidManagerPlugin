using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.RaidManager;

// Barren Courtyard OUTPUTS + text caches + geometry (same pattern as MidnightSun.Out.cs). Rows / cards are pooled per key;
// every text is cached and rebuilt only when what it says changes (seconds, a count, a name set, the UI language) — the
// rules run at ≤ 10 Hz and must not allocate per tick (Plugin-Performance-Rules §2). Map labels are English (map font).
internal sealed partial class BarrenCourtyard
{
    // Palette slots (MechanicCalloutData.Palette): approved prototype colours.
    internal const int CYellow = 0, CGreen = 1, CRed = 3, CMagenta = 4, COrange = 5, CBlue = 12, CCyan = 13, CPurple = 16,
                       CWhite = 14, CInk = 17, CSilver = 18;   // = MechanicCalloutData.IceSlot / InkSlot / SilverSlot
    private const string HexYellow = "#FACC15";

    public readonly List<MsRow>   Rows   = new();
    public readonly List<MsCard>  Cards  = new();      // lowest Prio first
    public readonly List<MsShape> Shapes = new();

    private readonly Dictionary<string, MsRow>  _rowPool  = new();
    private readonly Dictionary<string, MsCard> _cardPool = new();
    private string? _lang;

    private void BeginOut()
    {
        Rows.Clear(); Cards.Clear(); Shapes.Clear();
        string? lang = McText.Loc?.Language;
        if (lang != _lang) { _lang = lang; _f1.Clear(); _f2.Clear(); _fs.Clear(); _fs2.Clear(); _names.Clear(); _detail.Clear(); }
    }

    private void EndOut()
    {
        for (int i = 1; i < Cards.Count; i++)
        {
            var c = Cards[i]; int j = i - 1;
            while (j >= 0 && Cards[j].Prio > c.Prio) { Cards[j + 1] = Cards[j]; j--; }
            Cards[j + 1] = c;
        }
    }

    private void ClearOut() { Rows.Clear(); Cards.Clear(); Shapes.Clear(); }

    private MsRow Row(string key, string label, int color, int order, long start = 0, long end = 0, string detail = "")
    {
        if (!_rowPool.TryGetValue(key, out var r)) _rowPool[key] = r = new MsRow { Key = key };
        r.Label = label; r.Color = color; r.Order = order; r.Start = start; r.End = end; r.Detail = detail;
        r.Bar = -1f; r.BarColor = -1; r.Right = ""; r.Outline = -1;   // phase-B extras: set by the caller per tick
        Rows.Add(r);
        return r;
    }

    private void Card(string key, int prio, string caption, string headline, string line, int color, bool danger,
                      long start = 0, long end = 0, bool calm = false, bool now = false)
    {
        if (!_cardPool.TryGetValue(key, out var c)) _cardPool[key] = c = new MsCard { Key = key };
        c.Prio = prio; c.Caption = caption; c.Headline = headline; c.Line = line; c.Color = color; c.Danger = danger;
        c.Calm = calm && !danger;
        c.Start = start; c.End = end; c.Now = now;
        Cards.Add(c);
    }

    // ── Shapes (Clip off: the arena centre is not the world origin MsCirclePoly clips around) ────────────────────────
    private void Circle(float x, float z, float r, int color, float fill, bool dashed = false, bool faint = false, bool ghost = false) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = x, Z = z, R = r, Color = color, Fill = fill, Dashed = dashed,
                                 Faint = faint, Ghost = ghost });

    private void Ring(float x, float z, float rOut, float rIn, int color, float fill, bool dashed, bool clip = false) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Ring, X = x, Z = z, R = rOut, RIn = rIn, Color = color, Fill = fill, Dashed = dashed,
                                 Clip = clip });

    // strong = 0.85 alpha (chain / orb lines), dim = 0.3 (a chain segment already hit), else the plain 0.5 line.
    private void Line(float x1, float z1, float x2, float z2, int color, float px, bool dashed, bool strong = false, bool dim = false) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Line, X = x1, Z = z1, X2 = x2, Z2 = z2, W = px, Color = color, Dashed = dashed,
                                 Fill = strong ? 1f : 0f, Ghost = dim });

    private void Text(float x, float z, string? label, int color, float scale = 2.2f)
    {
        if (string.IsNullOrEmpty(label)) return;
        Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = x, Z = z, Label = label, Color = color, Scale = scale });
    }

    private void PxRing(float x, float z, int color) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.PxRing, X = x, Z = z, Color = color });

    // Arc arrow around the arena centre at radius r: from bearing `from`, `sweep` degrees (negative = bearing falls).
    private void Arrow(float r, float from, float sweep, int color) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Arrow, X = Cx, Z = Cz, R = r, Yaw = from, Half = sweep, Color = color });

    // ── Localized text caches ───────────────────────────────────────────────────────────────────────────────────────
    private readonly Dictionary<(string, int), string> _f1 = new();
    private readonly Dictionary<(string, int, int), string> _f2 = new();
    private readonly Dictionary<(string, string), string> _fs = new();
    private readonly Dictionary<(string, string, string), string> _fs2 = new();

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

    private string FS2(string key, string a, string b)
    {
        if (_fs2.TryGetValue((key, a, b), out var s)) return s;
        if (_fs2.Count > 512) _fs2.Clear();
        return _fs2[(key, a, b)] = McText.F(key, a, b);
    }

    /// <summary>Whole seconds left (rounded up), ≥ 0.</summary>
    private int Secs(long end) => end <= _now ? 0 : (int)((end - _now + 999) / 1000);

    /// <summary>Seconds left in the card / list TIMER format (Plugin.MechanicHudText.cs MechSecText): "12s" from 9.95 s up,
    /// else one decimal "4.6s", clamped at "0.0s" — for prose that quotes the timer ("Resolve in 0.6s"). Built once per value.</summary>
    private static readonly string?[] SecTenths = new string?[100], SecWhole = new string?[1000];

    private string SecText(long end)
    {
        long ms = end > _now ? end - _now : 0;
        if (ms < 9_950) { int d = (int)((ms + 50) / 100); return SecTenths[d] ??= (d / 10) + "." + (d % 10) + "s"; }
        int n = (int)Math.Min(999, ms / 1000);
        return SecWhole[n] ??= n + "s";
    }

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

    // Map label of a player name: the 5×7 map font draws A–Z / digits only → other characters dropped; nothing left (a
    // kana / Thai name) → no label (toolkit limit, reported).
    private readonly Dictionary<long, string?> _mapNames = new();

    private string? MapName(long uuid)
    {
        if (_mapNames.TryGetValue(uuid, out var n)) return n;
        var raw = _f.Name?.Invoke(uuid) ?? "";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(char.ToUpperInvariant(c));
        n = sb.Length > 0 ? sb.ToString() : null;
        if (_mapNames.Count > 64) _mapNames.Clear();
        return _mapNames[uuid] = n;
    }

    /// <summary>Cache any composed detail by an explicit signature (a count, seconds, uuids …).</summary>
    private readonly Dictionary<string, (long Sig, string Text)> _detail = new();

    private bool Cached(string cacheKey, long sig, out string text)
    {
        if (_detail.TryGetValue(cacheKey, out var c) && c.Sig == sig) { text = c.Text; return true; }
        text = ""; return false;
    }

    private string Store(string cacheKey, long sig, string text) { _detail[cacheKey] = (sig, text); return text; }

    private static string Col(string hex, string s) => "<color=" + hex + ">" + s + "</color>";

    // ── Map labels (English, map font) ──────────────────────────────────────────────────────────────────────────────
    private static readonly Dictionary<(string, int), string> MapTexts = new();

    /// <summary>prefix + whole seconds (rounded up).</summary>
    private string MapSec(string prefix, long end)
    {
        int s = Secs(end);
        if (MapTexts.TryGetValue((prefix, s), out var t)) return t;
        return MapTexts[(prefix, s)] = prefix.Length > 0 ? prefix + " " + s : s.ToString();
    }

    /// <summary>prefix + seconds with one decimal ("TANK 3.2", "2.1").</summary>
    private string MapDec(string prefix, long end)
    {
        int d = end <= _now ? 0 : (int)Math.Min(999, (end - _now + 99) / 100);
        if (MapTexts.TryGetValue((prefix, -1 - d), out var t)) return t;
        string v = (d / 10) + "." + (d % 10);
        return MapTexts[(prefix, -1 - d)] = prefix.Length > 0 ? prefix + " " + v : v;
    }

    // ── Geometry (yaw / bearing: 0 = +Z, 90 = +X, clockwise from above) ─────────────────────────────────────────────
    private static bool InCircle(float px, float pz, float cx, float cz, float r)
    {
        float dx = px - cx, dz = pz - cz;
        return dx * dx + dz * dz <= r * r;
    }

    private static float Dist(float ax, float az, float bx, float bz) => MathF.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));

    internal static float Wrap(float d)
    {
        d %= 360f;
        if (d > 180f) d -= 360f; else if (d <= -180f) d += 360f;
        return d;
    }

    /// <summary>Bearing of a world point around the arena centre.</summary>
    private static float Bearing(float x, float z) => MathF.Atan2(x - Cx, z - Cz) * 180f / MathF.PI;
}
