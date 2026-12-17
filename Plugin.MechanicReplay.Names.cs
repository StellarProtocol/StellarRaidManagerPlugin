using System;
using System.Linq.Expressions;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Names: a name above each replay character, drawn by us ─────────────────────────
//
// Our local models have no entity, so the game never draws a nameplate for them. Each name is one small PASSIVE overlay
// window (click-through, HudOverlay surface, borderless — the Photo Studio lamp-marker pattern, Plugin.LampMarkers.cs)
// moved every frame over the character's head: world = its last written position + its head height, projected with
// ICameraOverride.TryProjectToScreen (the free camera or the game camera, whichever renders), screen px → canvas units.
// Look: bold 13 px text on a dark translucent pill (the toolkit has no text outline) — players white, the boss gold
// (#FFCC73, as the approved prototype rm-replay-real.html). Adds get no name.
// Head height: ModelGoComp.HeadPos.y − the written position, read at most once a second until it gives a sane value
// (0.5–20 m), then kept; until then 1.8 m (players) / 2 m × ModelScale (boss).
// Hidden: behind the camera, off screen, character not out, chip OFF, replay unloaded (RpNamesSync). Windows are made
// lazily per slot (≤ RpNameMax) and removed with the replay window.
// PERFORMANCE EXCEPTION (Plugin-Performance-Rules §1): per frame ONLY while a replay is loaded + Developer Mode + Names ON +
// something is out — a dev tool; the camera can move while the replay is paused, so this is not tied to playback. Per
// frame: ≤ RpNameMax projections + a SetRect only when a label moved > 0.5 canvas units; strings are the recorded / table
// names already held (no formatting), so nothing allocates.
public sealed partial class Plugin
{
    private const int   RpNameMax = 24;
    private const float RpNameW = 200f, RpNameH = 26f, RpNameMoveEps = 0.5f, RpNameLift = 0.35f;
    private const float RpNamePlayerH = 1.8f, RpNameBossH = 2f;
    private static readonly ColorRgba RpNameGold = new(1f, 0.8f, 0.45f, 1f), RpNameWhite = new(1f, 1f, 1f, 1f),
                                      RpNamePill = new(0f, 0f, 0f, 0.5f);

    private readonly IWindowControl?[] _rpNameWin = new IWindowControl?[RpNameMax];
    private readonly string[] _rpNameText = CreateEmpty(RpNameMax);
    private readonly bool[] _rpNameBoss = new bool[RpNameMax];
    private readonly (float X, float Y)[] _rpNameAt = new (float, float)[RpNameMax];
    private bool _rpNames = true, _rpNamesSub;               // IN THE REPLAY "Names" chip (session only, default ON)

    private static string[] CreateEmpty(int n) { var a = new string[n]; Array.Fill(a, ""); return a; }

    // State-based subscription (called from the 10 Hz tick, the chip and UnloadReplay): no double +=, nothing while off.
    private void RpNamesSync()
    {
        bool want = _rp != null && _devMode && _rpNames && (_rpPlLive > 0 || _rpActLive > 0);
        if (want == _rpNamesSub) return;
        _rpNamesSub = want;
        if (want) _services.Framework.Update += OnRpNamesFrame;
        else { _services.Framework.Update -= OnRpNamesFrame; RpNamesHideFrom(0); }
    }

    private void RpSetNames(bool on) { _rpNames = on; RpNamesSync(); }

    private void OnRpNamesFrame(float dt)
    {
        try
        {
            if (_rp == null || !_rpNames || !_devMode) { RpNamesHideFrom(0); return; }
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
        if (sp.X < -RpNameW || sp.Y < -RpNameH || (sw > 0 && sp.X > sw + RpNameW) || (sh > 0 && sp.Y > sh + RpNameH)) return false;
        float cx = sw > 0 ? sp.X * fw.CanvasWidth / sw : sp.X, cy = sh > 0 ? sp.Y * fw.CanvasHeight / sh : sp.Y;
        _rpNameText[i] = name; _rpNameBoss[i] = boss;
        var w = _rpNameWin[i] ??= RpNameRegister(i);
        float x = cx - RpNameW / 2f, y = cy - RpNameH;      // bottom-centre of the label on the head point
        if (MathF.Abs(x - _rpNameAt[i].X) > RpNameMoveEps || MathF.Abs(y - _rpNameAt[i].Y) > RpNameMoveEps || !w.IsShown)
        {
            w.SetRect(new WindowRect(x, y, RpNameW, RpNameH));
            _rpNameAt[i] = (x, y);
        }
        if (!w.IsShown) w.SetVisible(true);
        return true;
    }

    private void RpNamesHideFrom(int from)
    {
        for (int i = from; i < RpNameMax; i++) if (_rpNameWin[i] is { IsShown: true } w) w.SetVisible(false);
    }

    private IWindowControl RpNameRegister(int i) => _services.Windows.Register(new WindowRegistration(
        new WindowSpec($"raidmanager.mech.replay.name.{i}", _loc.T("rm.mech.replay.in.names"), new WindowRect(0f, 0f, RpNameW, RpNameH),
            WindowCategory.HUD, WindowPanelStyle.Borderless)
        {
            Surface = SurfaceStyle.HudOverlay, ShowTitleBar = false, StartVisible = false, Draggable = false,
            Passive = true, Anchor = WindowAnchor.TopLeft, ShouldRender = () => _rpNamesSub,
        },
        new RowElement(new HudElement[]
        {
            new SpacerElement(0f),
            new BubbleElement(new TextElement(() => _rpNameText[i], Color: () => _rpNameBoss[i] ? RpNameGold : RpNameWhite,
                                              NoWrap: true, FontSize: 13) { Bold = true })
                { FillColor = RpNamePill, CornerRadius = 6f, PaddingX = 6f, PaddingY = 1f },
            new SpacerElement(0f),
        }, Gap: 0f)));

    private void RpNamesRemove()
    {
        if (_rpNamesSub) { _rpNamesSub = false; _services.Framework.Update -= OnRpNamesFrame; }
        for (int i = 0; i < RpNameMax; i++) { _rpNameWin[i]?.Remove(); _rpNameWin[i] = null; }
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
