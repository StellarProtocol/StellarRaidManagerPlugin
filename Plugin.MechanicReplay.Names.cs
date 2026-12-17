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
// approved prototype rm-replay-real.html). Adds get no name.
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
    private static readonly ColorRgba RpNamePill = new(0f, 0f, 0f, 0.5f);       // Tips.cs banner fill
    private static readonly Color RpNameGold = new(1f, 0.8f, 0.45f, 1f), RpNameWhite = Color.white;

    private readonly string[] _rpNameText = CreateEmpty(RpNameMax);   // what each label shows now (reference compare)
    private readonly bool[] _rpNameBoss = new bool[RpNameMax];        // label colour now (false = white)
    private readonly bool[] _rpNameOn = new bool[RpNameMax];          // label GameObject active now
    private readonly Vector2[] _rpNameAt = new Vector2[RpNameMax];    // label anchoredPosition now
    private bool _rpNames = true, _rpNamesSub;               // IN THE REPLAY "Names" chip (session only, default ON)
    private long _rpNameFrame = -1;                          // last frame drawn (the canvas hook can fire twice)

    private static string[] CreateEmpty(int n) { var a = new string[n]; Array.Fill(a, ""); return a; }

    // State-based subscription (called from the 10 Hz tick, the chip and UnloadReplay): no double hook, nothing while off.
    private void RpNamesSync()
    {
        bool want = _rp != null && _devMode && _rpNames && (_rpPlLive > 0 || _rpActLive > 0);
        if (want == _rpNamesSub) return;
        _rpNamesSub = want;
        if (want) RpNameDriverOn();                          // Names.Overlay.cs: canvas + per-frame hook
        else { RpNameDriverOff(); RpNamesHideFrom(0); }
    }

    private void RpSetNames(bool on) { _rpNames = on; RpNamesSync(); }

    private void OnRpNamesFrame()
    {
        long f = _services.Framework.FrameCount;
        if (f == _rpNameFrame) return;                       // once per frame
        _rpNameFrame = f;
        try
        {
            if (_rp == null || !_rpNames || !_devMode) { RpNamesHideFrom(0); return; }
            RpNameApplyScale();                              // Names.Overlay.cs: font px only when the UI scale changed
            int n = 0, t = (int)_rpT;
            long now = Environment.TickCount64;
            foreach (var p in _rpPl)
            {
                if (n >= RpNameMax) break;
                var h = p.H;
                if (h == null || !p.Placed || h.State != SummonState.Ready || t < p.Ent.SpawnT || t >= p.Ent.DespawnT) continue;
                if (p.NameH < 0f && now >= p.NameHAt) { p.NameHAt = now + 1000; p.NameH = RpHeadHeight(h.Model, p.Last); }
                if (RpNamePlace(n, p.Last.y + (p.NameH > 0f ? p.NameH : RpNamePlayerH), p.Last, p.Ent.Name, false)) n++;
            }
            foreach (var a in _rpAct)
            {
                if (n >= RpNameMax) break;
                if (!a.Boss || a.Model == null || !a.Placed || a.Name.Length == 0) continue;
                if (a.Height < 0f && now >= a.HeightAt) { a.HeightAt = now + 1000; a.Height = RpHeadHeight(a.Model, a.Last); }
                if (RpNamePlace(n, a.Last.y + (a.Height > 0f ? a.Height : RpNameBossH * a.Scale), a.Last, a.Name, true)) n++;
            }
            RpNamesHideFrom(n);
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] names failed: {ex.Message} — Names off"); _rpNames = false; RpNamesSync(); }
    }

    // One label at slot i. False = not on screen (the slot stays free for the next character).
    private bool RpNamePlace(int i, float headY, Vector3 feet, string name, bool boss)
    {
        if (name.Length == 0) return false;
        if (!_services.CameraOverride.TryProjectToScreen(new Position3D(feet.x, headY + RpNameLift, feet.z), out var sp) || !sp.InFront)
            return false;
        var fw = _services.Framework;
        int sw = fw.ScreenWidth, sh = fw.ScreenHeight;
        if (sp.X < -RpNameMargin || sp.Y < -RpNameMargin || (sw > 0 && sp.X > sw + RpNameMargin) || (sh > 0 && sp.Y > sh + RpNameMargin))
            return false;
        var text = RpNameLabel(i);                           // Names.Overlay.cs: pooled, made on first use
        if (text == null) return false;
        if (!ReferenceEquals(_rpNameText[i], name)) { _rpNameText[i] = name; text.text = name; }
        if (_rpNameBoss[i] != boss) { _rpNameBoss[i] = boss; text.color = boss ? RpNameGold : RpNameWhite; }
        // Overlay canvas, no scaler: 1 unit = 1 screen px. Anchor top-left + pivot bottom-centre → (x, −y) puts the label's
        // bottom-centre on the head point.
        var at = new Vector2(sp.X, -sp.Y);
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
