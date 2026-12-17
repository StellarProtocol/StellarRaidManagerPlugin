using System;
using System.Linq.Expressions;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Names: a name above each replay character, drawn by us ─────────────────────────
//
// Our local models have no entity, so the game never draws a nameplate for them. The names are labels on OUR OWN
// screen-space uGUI canvas (Names.Overlay.cs — the MinimalNameplate / legacy ClassIconOverlay pattern), moved every
// frame over the character's head: world = its last written position + its head height, projected with
// ICameraOverride.TryProjectToScreen (the free camera or the game camera, whichever renders), screen px → anchoredPosition.
// ⚠️ NOT framework windows: they were one passive window per name moved with IWindowControl.SetRect, and SetRect PERSISTS
// the rect to the layout config — a moving camera = one cfg-save per label per frame, ~200 ms frames (2026-12-17,
// Plugin-Performance-Rules §5). Never track world positions with SetRect.
// Look: bold 13 pt (scaled like the window canvas) with a dark outline — players white, the boss gold (#FFCC73, as the
// approved prototype rm-replay-real.html), a downed player grey (#93AEAB, Step 2 Deaths.cs). Adds get no name. Our own HP
// bars (when the game's overhead bar is not usable, Vitals.Overlay.cs) are placed by this same pass, right under the name.
// Head height: ModelGoComp.HeadPos.y − the written position, read at most once a second until it gives a sane value
// (0.5–20 m), then kept; until then 1.8 m (players) / 2 m × ModelScale (boss).
// Hidden: behind the camera, off screen, character not out, chip OFF, replay unloaded (RpNamesSync). The canvas is made
// on the first ON and destroyed with the replay window (RpNamesRemove).
// PERFORMANCE EXCEPTION (Plugin-Performance-Rules §1): per frame ONLY while a replay is loaded + Developer Mode + Names ON +
// something is out — a dev tool; the camera can move while the replay is paused, so this is not tied to playback. Per
// frame: ≤ RpNameMax projections; anchoredPosition only when a label moved > 0.5 px, text / colour only when they change,
// SetActive only on a state change. Strings are the recorded / table names already held, so nothing allocates.
public sealed partial class Plugin
{
    private const int   RpNameMax = 24;
    private const float RpNameMargin = 200f, RpNameMoveEps = 0.5f, RpNameLift = 0.35f;
    private const float RpNamePlayerH = 1.8f, RpNameBossH = 2f;
    private const int   RpNameColWhite = 0, RpNameColGold = 1, RpNameColGrey = 2;   // players / the boss / a downed player
    private static readonly ColorRgba RpNamePill = new(0f, 0f, 0f, 0.5f);       // Tips.cs banner fill
    private static readonly Color RpNameGold = new(1f, 0.8f, 0.45f, 1f), RpNameWhite = Color.white,
                                  RpNameGrey = new(0.576f, 0.682f, 0.671f, 1f);  // prototype muted #93aeab (Deaths.cs)

    private readonly string[] _rpNameText = CreateEmpty(RpNameMax);   // what each label shows now (reference compare)
    private readonly int[] _rpNameCol = new int[RpNameMax];           // label colour now (RpNameCol*)
    private readonly bool[] _rpNameOn = new bool[RpNameMax];          // label GameObject active now
    private readonly Vector2[] _rpNameAt = new Vector2[RpNameMax];    // label anchoredPosition now
    private bool _rpNames = true, _rpNamesSub;               // IN THE REPLAY "Names" chip (session only, default ON)
    private long _rpNameFrame = -1;                          // last frame drawn (the canvas hook can fire twice)

    private static string[] CreateEmpty(int n) { var a = new string[n]; Array.Fill(a, ""); return a; }

    // State-based subscription (called from the 10 Hz tick, the chip and UnloadReplay): no double hook, nothing while off.
    // The same per-frame pass also places our own HP bars when the game's overhead bar is not usable (Vitals.Overlay.cs).
    private void RpNamesSync()
    {
        bool want = _rp != null && _devMode && (_rpNames || RpHpSelfOn) && (_rpPlLive > 0 || _rpActLive > 0);
        if (want == _rpNamesSub) return;
        _rpNamesSub = want;
        if (want) RpNameDriverOn();                          // Names.Overlay.cs: canvas + per-frame hook
        else { RpNameDriverOff(); RpNamesHideFrom(0); RpBarsHideFrom(0); }
    }

    private void RpSetNames(bool on) { _rpNames = on; RpNamesSync(); }

    private void OnRpNamesFrame()
    {
        long f = _services.Framework.FrameCount;
        if (f == _rpNameFrame) return;                       // once per frame
        _rpNameFrame = f;
        try
        {
            bool names = _rpNames, bars = RpHpSelfOn;
            if (_rp == null || (!names && !bars) || !_devMode) { RpNamesHideFrom(0); RpBarsHideFrom(0); return; }
            RpNameApplyScale();                              // Names.Overlay.cs: font px only when the UI scale changed
            int n = 0, b = 0, t = (int)_rpT;
            long now = Environment.TickCount64;
            foreach (var p in _rpPl)
            {
                if (n >= RpNameMax && b >= RpBarMax) break;
                var h = p.H;
                if (h == null || !p.Placed || h.State != SummonState.Ready || t < p.Ent.SpawnT || t >= p.Ent.DespawnT) continue;
                bool bar = bars && p.Hp.On && b < RpBarMax, name = names && n < RpNameMax && p.Ent.Name.Length > 0;
                if (!bar && !name) continue;
                if (p.NameH < 0f && now >= p.NameHAt) { p.NameHAt = now + 1000; p.NameH = RpHeadHeight(h.Model, p.Last); }
                if (!RpOverlayAt(p.Last, p.Last.y + (p.NameH > 0f ? p.NameH : RpNamePlayerH), out var at)) continue;
                if (name && RpNamePlace(n, at, p.Ent.Name, p.Ov == RpOvDead ? RpNameColGrey : RpNameColWhite)) n++;
                if (bar) RpBarPlace(b++, at, p.Hp);          // Vitals.Overlay.cs: right under the name
            }
            foreach (var a in _rpAct)
            {
                if (n >= RpNameMax && b >= RpBarMax) break;
                if (a.Model == null || !a.Placed) continue;
                bool bar = bars && a.Hp.On && b < RpBarMax, name = names && n < RpNameMax && a.Boss && a.Name.Length > 0;
                if (!bar && !name) continue;
                if (a.Height < 0f && now >= a.HeightAt) { a.HeightAt = now + 1000; a.Height = RpHeadHeight(a.Model, a.Last); }
                if (!RpOverlayAt(a.Last, a.Last.y + (a.Height > 0f ? a.Height : RpNameBossH * a.Scale), out var at)) continue;
                if (name && RpNamePlace(n, at, a.Name, RpNameColGold)) n++;
                if (bar) RpBarPlace(b++, at, a.Hp);
            }
            RpNamesHideFrom(n);
            RpBarsHideFrom(b);
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechReplay] names failed: {ex.Message} — Names off");
            _rpNames = false;
            if (_rpHpSelf) _rpHp = false;                    // our bars ride on the same pass
            RpNamesSync();
        }
    }

    // The overlay point over a character's head (screen px → canvas units: anchor top-left, so (x, −y)). False = behind
    // the camera / far off screen.
    private bool RpOverlayAt(Vector3 feet, float headY, out Vector2 at)
    {
        at = default;
        if (!_services.CameraOverride.TryProjectToScreen(new Position3D(feet.x, headY + RpNameLift, feet.z), out var sp) || !sp.InFront)
            return false;
        var fw = _services.Framework;
        int sw = fw.ScreenWidth, sh = fw.ScreenHeight;
        if (sp.X < -RpNameMargin || sp.Y < -RpNameMargin || (sw > 0 && sp.X > sw + RpNameMargin) || (sh > 0 && sp.Y > sh + RpNameMargin))
            return false;
        at = new Vector2(sp.X, -sp.Y);
        return true;
    }

    // One label at slot i (pivot bottom-centre on the head point). False = no label could be made.
    private bool RpNamePlace(int i, Vector2 at, string name, int col)
    {
        var text = RpNameLabel(i);                           // Names.Overlay.cs: pooled, made on first use
        if (text == null) return false;
        if (!ReferenceEquals(_rpNameText[i], name)) { _rpNameText[i] = name; text.text = name; }
        if (_rpNameCol[i] != col) { _rpNameCol[i] = col; text.color = col == RpNameColGold ? RpNameGold : col == RpNameColGrey ? RpNameGrey : RpNameWhite; }
        if (!_rpNameOn[i] || MathF.Abs(at.x - _rpNameAt[i].x) > RpNameMoveEps || MathF.Abs(at.y - _rpNameAt[i].y) > RpNameMoveEps)
        {
            _rpNameRt[i]!.anchoredPosition = at;
            _rpNameAt[i] = at;
        }
        if (!_rpNameOn[i]) { _rpNameOn[i] = true; _rpNameGo[i]!.SetActive(true); }
        return true;
    }

    private void RpNamesHideFrom(int from)
    {
        for (int i = from; i < RpNameMax; i++)
            if (_rpNameOn[i]) { _rpNameOn[i] = false; try { _rpNameGo[i]?.SetActive(false); } catch { } }
    }

    // ── head height: ModelGoComp.HeadPos (abstract on ModelGoCompBase, virtual dispatch natively) ───────────────────
    private static bool _rpHeadBound;
    private static Func<object, Vector3>? _rpHeadPos;

    // HeadPos.y − feet.y when sane (0.5–20 m), else 0 = "keep the default" (−1 = not readable yet → asked again later).
    private float RpHeadHeight(object? model, Vector3 feet)
    {
        if (model == null) return -1f;
        if (!_rpHeadBound)
        {
            _rpHeadBound = true;
            try
            {
                var zm = StellarInterop.FindType("Panda.ZGame.ZModel") ?? throw new InvalidOperationException("ZModel not found");
                var o = Expression.Parameter(typeof(object), "o");
                var comp = Expression.Variable(zm.GetProperty("ModelGoComp")!.PropertyType, "c");
                var body = Expression.Block(new[] { comp },
                    Expression.Assign(comp, Expression.Property(Expression.Convert(o, zm), "ModelGoComp")),
                    Expression.Condition(Expression.Equal(comp, Expression.Constant(null, comp.Type)),
                        Expression.Constant(new Vector3(float.NaN, float.NaN, float.NaN)),
                        Expression.Property(comp, "HeadPos")));
                _rpHeadPos = Expression.Lambda<Func<object, Vector3>>(body, o).Compile();
            }
            catch (Exception ex) { _services.Log.Warning($"[MechReplay] names: HeadPos unavailable ({ex.Message}) — default heights"); }
        }
        if (_rpHeadPos == null) return 0f;
        try
        {
            float h = _rpHeadPos(model).y - feet.y;
            if (float.IsNaN(h)) return -1f;
            return h is >= 0.5f and <= 20f ? h : -1f;
        }
        catch { return 0f; }                                   // not a ZModel (or gone): default height for good
    }
}
