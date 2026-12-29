using System.Collections.Generic;

namespace Stellar.RaidManager;

// Polar Night OUTPUTS + text caches (same pattern as BarrenCourtyard.Out.cs). Rows / cards are pooled per key; every text is
// cached and rebuilt only when what it says changes (a count, a name, the UI language) — the rules run at ≤ 10 Hz and must
// not allocate per tick (Plugin-Performance-Rules §2).
internal sealed partial class PolarNight
{
    internal const int CYellow = 0, CRed = 3, COrange = 5, CWhite = 14, CPurple = 16, CInk = 17, CSoak = 19, CSpent = 20, CBlue = 21;   // MechanicCalloutData.Palette slots

    public readonly List<MsRow>   Rows   = new();
    public readonly List<MsCard>  Cards  = new();           // lowest Prio first
    public readonly List<MsShape> Shapes = new();

    private readonly Dictionary<string, MsRow>  _rowPool  = new();
    private readonly Dictionary<string, MsCard> _cardPool = new();
    private string? _lang;

    private void BeginOut()
    {
        ClearOut();
        string? lang = McText.Loc?.Language;
        if (lang != _lang) { _lang = lang; _f1.Clear(); _f2.Clear(); _f3.Clear(); _fs.Clear(); _names.Clear(); }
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

    private MsRow Row(string key, string label, int color, int order, long start, long end, string detail)
    {
        if (!_rowPool.TryGetValue(key, out var r)) _rowPool[key] = r = new MsRow { Key = key };
        r.Label = label; r.Color = color; r.Order = order; r.Start = start; r.End = end; r.Detail = detail;
        r.Seg = -1; r.Outline = -1; r.Bar = -1f; r.Right = "";   // extras: set by the caller per tick
        Rows.Add(r);
        return r;
    }

    // Card order, lowest first (the HUD shows two): one hit kills everyone, what kills now, then what pushes you out, then the stack advice.
    private const int PCrash = 0, PSword = 1, PAnni = 2, PAnniAway = 3, PHole = 4, PHoleWait = 5, PFan = 6, PRing = 7, PCorLight = 8, PCorKill = 9, PLight = 10, PBait = 11,
                      PDark = 12;

    // Red unless Calm() follows. Caption (the card's small top line) = the boss phase; the prototypes' inline
    // "n s" is the card's timer column, as on the Midnight Sun cards. End ≤ Start = no timer.
    private MsCard Card(string key, int prio, string headline, string line, long start = 0, long end = 0, bool now = false)
    {
        if (!_cardPool.TryGetValue(key, out var c)) _cardPool[key] = c = new MsCard { Key = key };
        c.Color = CRed; c.Danger = true; c.Calm = false;
        c.Prio = prio; c.Caption = L("rm.mech.n.polarNight"); c.Headline = headline; c.Line = line; c.Start = start; c.End = end; c.Now = now;
        Cards.Add(c);
        return c;
    }

    private static void Calm(MsCard c, int color) { c.Color = color; c.Danger = false; c.Calm = true; }

    private void Circle(float x, float z, float r, int color, float fill) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = x, Z = z, R = r, Color = color, Fill = fill, Clip = true });

    /// <summary>px = outline width (−1 = fill only).</summary>
    private void Circle(float x, float z, float r, int color, float fill, float px, bool dashed = false) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = x, Z = z, R = r, Color = color, Fill = fill, W = px, Dashed = dashed, Clip = true });

    // ── Localized text caches ───────────────────────────────────────────────────────────────────────────────────────
    private readonly Dictionary<(string, int), string> _f1 = new();
    private readonly Dictionary<(string, int, int, int), string> _f3 = new();
    private readonly Dictionary<(string, int, int), string> _f2 = new();
    private readonly Dictionary<(string, string), string> _fs = new();
    private readonly Dictionary<long, string> _names = new();

    private static string L(string key) => McText.L(key);

    private string F1(string key, int a) => _f1.TryGetValue((key, a), out var s) ? s : _f1[(key, a)] = McText.F(key, a);

    private string F3(string key, int a, int b, int c) =>
        _f3.TryGetValue((key, a, b, c), out var s) ? s : _f3[(key, a, b, c)] = McText.F(key, a, b, c);

    private string F2(string key, int a, int b) => _f2.TryGetValue((key, a, b), out var s) ? s : _f2[(key, a, b)] = McText.F(key, a, b);

    private string FS(string key, string a)
    {
        if (_fs.TryGetValue((key, a), out var s)) return s;
        if (_fs.Count > 64) _fs.Clear();
        return _fs[(key, a)] = McText.F(key, a);
    }

    private string NameOf(long uuid)
    {
        if (_names.TryGetValue(uuid, out var n)) return n;
        n = _f.Name?.Invoke(uuid) ?? "";
        if (n.Length == 0) return McText.F("rm.mech.player", uuid >> 16);
        if (_names.Count > 64) _names.Clear();
        return _names[uuid] = n;
    }
}
