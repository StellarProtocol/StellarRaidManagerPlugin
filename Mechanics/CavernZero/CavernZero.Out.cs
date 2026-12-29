using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Cavern Zero OUTPUTS + text caches (as PolarNight.Out.cs: pooled rows / cards, every text built once per value and language).
// ONE card at a time (user): the danger that hits first wins, YOU ARE n gives way to any danger. ONE chime per mechanic: each card
// is offered with the start of its mechanic; one that comes back (walked in again, or another card was up in between) is marked
// Quiet, which keeps it away from the chime (MechanicCalloutTracker.CardChime.cs).
internal sealed partial class CavernZero
{
    internal const int CYellow = 0, CRed = 3, CWhite = 14, CInk = 17, CGreen = 19, CMate = 21;   // MechanicCalloutData.Palette slots

    public readonly List<MsRow>   Rows   = new();
    public readonly List<MsCard>  Cards  = new();           // none or one
    public readonly List<MsShape> Shapes = new();

    private readonly Dictionary<string, MsRow> _rowPool = new();
    private readonly MsCard _card = new();
    private (string Key, long Id, string Head, string Line, long Start, long End, long Hit, bool Info) _best;
    private bool _has;
    private string _upKey = ""; private long _upId;         // the card of the last tick
    private readonly (string Key, long Id)[] _shown = new (string, long)[16];   // cards that had their chime
    private int _shownN;
    private string? _lang;

    private void BeginOut()
    {
        ClearOut();
        string? lang = McText.Loc?.Language;
        if (lang != _lang) { _lang = lang; _f1.Clear(); _f2.Clear(); _fs.Clear(); _names.Clear(); _noName.Clear(); }
    }

    private void ClearOut() { Rows.Clear(); Cards.Clear(); Shapes.Clear(); _has = false; }

    private void ResetCards() { _upKey = ""; _upId = 0; _shownN = 0; Array.Clear(_shown); }

    private void Row(string key, string label, int color, int order, long start, long end, string detail)
    {
        if (!_rowPool.TryGetValue(key, out var r)) _rowPool[key] = r = new MsRow { Key = key };
        r.Label = label; r.Color = color; r.Order = order; r.Start = start; r.End = end; r.Detail = detail;
        Rows.Add(r);
    }

    /// <summary>A card that applies now. id = the start of its mechanic (what "one chime" counts), end = the countdown, 0 = none; hit = when it hits, if not at the end.</summary>
    private void Offer(string key, long id, string headline, string line, long start, long end, long hit = 0, bool info = false)
    {
        if (hit == 0) hit = end == 0 ? long.MaxValue : end;
        if (_has && (info != _best.Info ? info : hit >= _best.Hit)) return;
        _best = (key, id, headline, line, start, end, hit, info);
        _has = true;
    }

    private void EndOut()
    {
        if (!_has) { _upKey = ""; return; }
        bool same = _best.Key == _upKey && _best.Id == _upId;
        var c = _card;
        if (!same)
        {
            c.Quiet = false;
            for (int i = 0; i < _shown.Length; i++) if (_shown[i].Key == _best.Key && _shown[i].Id == _best.Id) c.Quiet = true;
            if (!c.Quiet) _shown[_shownN++ % _shown.Length] = (_best.Key, _best.Id);
            _upKey = _best.Key; _upId = _best.Id;
        }
        c.Key = _best.Key; c.Caption = L("rm.mech.n.cavernZero"); c.Headline = _best.Head; c.Line = _best.Line;
        c.Start = _best.Start; c.End = _best.End;
        c.Color = _best.Info ? CYellow : CRed; c.Danger = !_best.Info; c.Calm = _best.Info;
        Cards.Add(c);
    }

    // ── Map ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>px = outline width (−1 = fill only).</summary>
    private void Circle(float x, float z, float r, int color, float fill, float px, bool dashed = false) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Circle, X = x, Z = z, R = r, Color = color, Fill = fill, W = px, Dashed = dashed, Clip = true });

    private void Line(float x, float z, float x2, float z2, int color, bool dashed = false) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Line, X = x, Z = z, X2 = x2, Z2 = z2, Color = color, Dashed = dashed, Fill = 0.85f });

    private void Text(float x, float z, string label, int color) =>
        Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = x, Z = z, Label = label, Color = color, Scale = 2.2f });

    private void Dot(float x, float z) => Shapes.Add(new MsShape { Kind = MsShapeKind.Dot, X = x, Z = z, R = 7f, Color = CYellow });

    // A player marker. The label is its own text shape: text is painted after the player dots, which sit on the disc.
    private void Disc(float x, float z, int color, string label)
    {
        Shapes.Add(new MsShape { Kind = MsShapeKind.Sun, X = x, Z = z, Color = color });
        Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = x, Z = z, Label = label, Color = CInk, Scale = 2.2f, Faint = true });
    }

    private static readonly string[] Digits = { "1", "2", "3", "4", "5" };

    // Someone outside the view: on its edge, like the player dots.
    private static (float X, float Z) OnMap(float x, float z)
    {
        float d = MathF.Sqrt(x * x + z * z);
        return d <= MarkR ? (x, z) : (x * MarkR / d, z * MarkR / d);
    }

    // ── Localized text caches ───────────────────────────────────────────────────────────────────────────────────────
    private readonly Dictionary<(string, int), string> _f1 = new();
    private readonly Dictionary<(string, int, int), string> _f2 = new();
    private readonly Dictionary<(string, string), string> _fs = new();
    private readonly Dictionary<long, string> _names = new();

    private static string L(string key) => McText.L(key);

    private string F1(string key, int a) => _f1.TryGetValue((key, a), out var s) ? s : _f1[(key, a)] = McText.F(key, a);

    private string F2(string key, int a, int b) => _f2.TryGetValue((key, a, b), out var s) ? s : _f2[(key, a, b)] = McText.F(key, a, b);

    private string FS(string key, string a)
    {
        if (_fs.TryGetValue((key, a), out var s)) return s;
        if (_fs.Count > 64) _fs.Clear();
        return _fs[(key, a)] = McText.F(key, a);
    }

    private readonly Dictionary<long, string> _noName = new();   // "Player n" until the name is known

    private string NameOf(long uuid)
    {
        if (_names.TryGetValue(uuid, out var n)) return n;
        n = _f.Name?.Invoke(uuid) ?? "";
        if (n.Length == 0) return _noName.TryGetValue(uuid, out n!) ? n : _noName[uuid] = McText.F("rm.mech.player", uuid >> 16);
        if (_names.Count > 64) _names.Clear();
        return _names[uuid] = n;
    }
}
