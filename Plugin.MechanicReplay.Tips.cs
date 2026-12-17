using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Announcements: the game's mid-screen text at the recorded moment ────────────────
//
// Each recorded `tip {id}` (ReplayData.Tips — CallLuaBridge.ShowTips configId = a MessageTable id, e.g. 1008014 "When the
// Light Spear reaches 0 HP …", Type 110 → tips type 11 DungeonRedTips → the "noticetip_pop" view) is shown by the GAME
// itself, client-only: one-way Lua (Lua-Injection-from-CSharp.md) runs the same steps as AllTipsVM.OpenMessageView minus
// its AddSystemTipInfo (a replayed tip must not land in the player's own tip history):
//   cfg = Z.TableMgr.GetTable("MessageTableMgr").GetRow(id); text = Z.Placeholder.ReplaceMessageValue(
//   Z.TableMgr.DecodeLineBreak(cfg.Content)); Z.TipsVM.OpenMessageViewByContextAndConfig(text, id)
// inside a pcall; the result comes back as a boolean global (ILua.TryReadGlobalBool — type-strict). The text is the game's
// own localized string — no Lang key per tip.
// Fallback (the Lua call failed / Lua not ready): our own centred banner near the top (HudOverlay, passive) — gold text on a
// dark pill with the MessageTable Content read through Bokura.MessageTableBase (Scene.cs RpTable), for RpTipShowMs. Once
// the Lua path failed, the banner is used for the rest of the session (logged once).
// When: only while the playhead moves FORWARD by a small step (playing, or a short forward nudge ≤ RpTipStepMs) and crosses
// the tip's time — at most RpTipPerTick per tick. A seek / big jump / scrub backwards re-indexes silently (no burst, no
// re-fire). Unload / window close / scene change / Developer Mode off / chip OFF hide the banner (RpTipsClear).
// Performance: a cursor over the time-sorted tips, int compares per tick; the Lua chunk string is built once per tip id
// (cached), cold (a few per minute).
public sealed partial class Plugin
{
    private const int  RpTipStepMs = 3000, RpTipPerTick = 2;
    private const long RpTipShowMs = 3500;
    private static readonly RpTable RpTblMsg = new("Bokura.MessageTableBase");
    private const string RpTipOkGlobal = "__rm_rp_tip_ok";

    private int  _rpTipIdx, _rpTipPrevT = -1;
    private bool _rpTipLuaDead;
    private readonly Dictionary<int, string> _rpTipChunk = new();
    private readonly HashSet<int> _rpTipLogged = new();

    // Fallback banner.
    private IWindowControl? _rpTipWin;
    private string _rpTipText = "";
    private long _rpTipUntil;

    // 10 Hz (ReplayTick).
    private void RpTipsTick()
    {
        var tips = _rp?.Tips;
        long now = Environment.TickCount64;
        if (_rpTipWin is { IsShown: true } w && now >= _rpTipUntil) w.SetVisible(false);
        if (tips == null || tips.Length == 0) return;
        int t = (int)_rpT;
        if (!_rpAnnounce || !_devMode || _rpTipPrevT < 0 || t < _rpTipPrevT || t - _rpTipPrevT > RpTipStepMs)
        {
            _rpTipIdx = RpTipFirstAfter(tips, t);                     // first / seek / backwards / OFF: re-index, fire nothing
            _rpTipPrevT = t;
            return;
        }
        int fired = 0;
        while (_rpTipIdx < tips.Length && tips[_rpTipIdx].T <= t)
        {
            if (fired < RpTipPerTick) { RpTipShow(tips[_rpTipIdx].Id); fired++; }
            _rpTipIdx++;
        }
        _rpTipPrevT = t;
    }

    // First tip strictly after t.
    private static int RpTipFirstAfter(ReplayTip[] tips, int t)
    {
        int lo = 0, hi = tips.Length;
        while (lo < hi) { int mid = (lo + hi) >> 1; if (tips[mid].T <= t) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private void RpTipShow(int id)
    {
        if (!_rpTipLuaDead && RpTipLua(id))
        {
            if (_rpTipLogged.Add(id)) _services.Log.Info($"[MechReplay] announcement {id}: shown by the game (noticetip)");
            return;
        }
        string text = RpTblMsg.Str(id, "Content").Replace("\\n", " ").Replace("\n", " ");
        if (text.Length == 0)
        {
            if (_rpTipLogged.Add(id)) _services.Log.Info($"[MechReplay] announcement {id}: no MessageTable text — skipped");
            return;
        }
        _rpTipText = text;
        _rpTipUntil = Environment.TickCount64 + RpTipShowMs;
        var win = _rpTipWin ??= RpTipRegister();
        if (!win.IsShown) win.SetVisible(true);
        if (_rpTipLogged.Add(id)) _services.Log.Info($"[MechReplay] announcement {id}: shown on our banner");
    }

    // The game's own tip view through one-way Lua. False = the call failed (→ banner from now on).
    private bool RpTipLua(int id)
    {
        try
        {
            if (!_services.Lua.Ready) return false;
            if (!_rpTipChunk.TryGetValue(id, out var chunk))
            {
                string n = id.ToString(CultureInfo.InvariantCulture);
                chunk = RpTipOkGlobal + " = pcall(function() local cfg = Z.TableMgr.GetTable(\"MessageTableMgr\").GetRow(" + n +
                        ") if cfg == nil then error(\"no row\") end local c = Z.Placeholder.ReplaceMessageValue(Z.TableMgr.DecodeLineBreak(cfg.Content)) " +
                        "Z.TipsVM.OpenMessageViewByContextAndConfig(c, " + n + ") end)";
                _rpTipChunk[id] = chunk;
            }
            _services.Lua.DoString(chunk);
            if (_services.Lua.TryReadGlobalBool(RpTipOkGlobal, out bool ok) && ok) return true;
            _services.Log.Warning($"[MechReplay] announcement {id}: the game's tip call failed — using our own banner for this session");
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] announcement Lua failed: {ex.Message} — using our own banner for this session"); }
        _rpTipLuaDead = true;
        return false;
    }

    private void RpSetAnnounce(bool on)
    {
        _rpAnnounce = on;
        if (!on) RpTipsClear();
    }

    /// <summary>Hides the banner and forgets the cursor (Unload and everything that ends the replay; the chip OFF).</summary>
    private void RpTipsClear()
    {
        _rpTipPrevT = -1; _rpTipIdx = 0; _rpTipUntil = 0;
        if (_rpTipWin is { IsShown: true } w) w.SetVisible(false);
    }

    private void RpTipsRemove()
    {
        _rpTipWin?.Remove(); _rpTipWin = null;
    }

    // Fallback banner: passive, click-through, top-centre; gold bold text on a dark translucent pill (the toolkit has no
    // horizontal gradient — the approved prototype's fading strip becomes a pill).
    private IWindowControl RpTipRegister()
    {
        var fw = _services.Framework;
        float w = 760f, h = 34f, x = (fw.CanvasWidth > 0 ? fw.CanvasWidth : 1920f) / 2f - w / 2f;
        return _services.Windows.Register(new WindowRegistration(
            new WindowSpec("raidmanager.mech.replay.tip", _loc.T("rm.mech.replay.in.announce"), new WindowRect(x, 120f, w, h),
                WindowCategory.HUD, WindowPanelStyle.Borderless)
            {
                Surface = SurfaceStyle.HudOverlay, ShowTitleBar = false, StartVisible = false, Draggable = false,
                Passive = true, Anchor = WindowAnchor.TopLeft, ShouldRender = () => _rp != null && _devMode,
            },
            new RowElement(new HudElement[]
            {
                new SpacerElement(0f),
                new BubbleElement(new TextElement(() => _rpTipText, Color: () => RpTipGold, NoWrap: true, FontSize: 15) { Bold = true })
                    { FillColor = RpNamePill, CornerRadius = 6f, PaddingX = 24f, PaddingY = 4f },
                new SpacerElement(0f),
            }, Gap: 0f)));
    }

    private static readonly ColorRgba RpTipGold = new(1f, 0.9f, 0.63f, 1f);   // #FFE6A0 (prototype .tipbar)
}
