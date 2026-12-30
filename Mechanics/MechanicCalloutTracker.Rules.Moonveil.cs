using System;

namespace Stellar.RaidManager;

// S4 dungeon "Illusory Moonveil Wilds" (boss Nappo 33420; scenes 1401-1723, MechanicCallouts.Data.cs) — the approved spec
// `_scratch/s4dungeons/moonveil/SPEC_moonveil.md` (user 2026-11-30; decision log design_moonveil.md, ids ANALYSIS.md),
// built with the Mirror Judgment patterns. THIS file = every manual size / timing constant (one place; MEASURED from the
// recorder warn `scale` / `dur` unless tagged `// EST` — Rule 12, never auto-learned), ids, row keys, the dispatcher and
// the polled on-me MOVE / GET IN / JUMP state. ⭐ Every hit is timed from the game's WARN START (Rules.Moonveil.Warns.cs),
// never a spawn; no row lives on a dur-0 buff (the Hide and Seek buffs are dur 0 → its row is the measured 16 s).
//   .Moonveil.Warns.cs    warn-start feed (McWarnPatch production sink, + the Hide and Seek verdict category)
//   .Moonveil.Mobbing.cs  M2 Moonblade Drop, M4 Archer Line, Sonic Wave (no minimap)
//   .Moonveil.Boss.cs     B1 Valor Cyclone, B2 Iaido Slash ×5, B6 Piercing Arrow, B8 Guitar Rings
//   .Moonveil.Bombs.cs    B3 Nappo Bombs ×5 + Big Circle, B7 Illusion Clones, B4 / B9 gifts
//   .Moonveil.HideSeek.cs B5 Hide and Seek (props, rules, game verdict)
//   .Moonveil.HiddenBomb*.cs  mobbing "Hidden Bomb" footprint minigame (row + Minimap.Moonveil.Bomb.cs event view)
//   Minimap.Moonveil.cs   the boss-room minimap;  Plugin.MechanicAlerts.Moonveil.cs  the on-me cards
// Groups: boss rows "Nappo" (the approved list card's header), mobbing rows "Illusory Moonveil Wilds". Rows from a player
// buff key as "<buffId>:mv" so the per-local-instance on-me join and the b<id> hit-offset key work unchanged.
// Skipped per spec: M1 Moonblade Ring, M3 Rage interrupt, 3340101/3/4/5/6, 3340108 shield, 510571 heal block, the
// end-of-Hide-and-Seek purple AoE, Guardian Gift's protection effect.
internal sealed partial class MechanicCalloutTracker
{
    internal const string MvGroup = "Nappo", MvMobGroup = "Illusory Moonveil Wilds";

    // ── Arena (boss room; NavmeshBake geometry + recordings) ─────────────────────────────────────────────────
    // Boss room = a CIRCULAR invisible wall, measured from the user's edge walk 2026-11-30, test 2 (157 points, centre
    // (−54.76, −578.71), walked r 27.0 / max 27.58). Replaces the 22 m fight circle and the test-1 geometry square.
    internal const float MvRoomCx = -54.8f, MvRoomCz = -578.7f;    // wall centre
    internal const float MvRoomR = 27.5f;                          // wall = walked radius 27.0 + ≈0.5 m body (outline + clamp)
    private const float MvRoomWalkR = 27f;                         // the walked radius itself: a way out must end inside it
    internal const float MvViewHalf = 29.5f;                       // view half-extent: wall + 2 m margin

    // ── Mobbing ──────────────────────────────────────────────────────────────────────────────────────────────
    private const float MvDropSec = 2.5f;                  // warn 19050201 dur 2.5 s (dummy 190502 at the marked player)
    private const long  MvDropWaveMs = 1500;               // 833048 creates within this = one drop wave
    private const float MvArcherSec = 1.5f;                // warn 334016001 dur 1.5 s
    private const float MvArcherWidthM = 4f;               // EST box 4 × 20 from the Archer Soul (recorder scale; lossyScale
    private const float MvArcherLenM = 20f;                // EST   not confirmed yet — check [MechSize] next run)
    private const float MvSonicWaveSec = 1.42f;            // warn 334016301 dur 1.42 s → the wave hits (JUMP)
    private const float MvSonicWaveLeadSec = 1.2f;         // EST mark 833036 create → wave warn start (fallback until it arrives)
    private const float MvSonicSpreadSec = 3.35f;          // EST mark create → marks explode (dummies 190506) — measure
    private const long  MvSonicWaveMs = 6000;              // marks created this long after the last = a new attack

    // ── Boss ─────────────────────────────────────────────────────────────────────────────────────────────────
    // B1 Valor Cyclone: radius, 5 s blast lead, 8 s GET IN cut-off, way-out margin = Mechanics/CycloneBlast.cs (the harness
    // compiles that file alone).
    private const float MvCycloneOutTextM = 5f;            // "OUT n" this far above the centre on the map (display only)
    private const long  MvCloneCastMs = 8000;              // Illusion Clones cast this recent = clones up (cast → first locks ≈ 3.5 s)
    private const float MvIaidoSec = 2.0f;                 // warn 334012001 dur 2.0 s → each slash
    private const float MvIaidoWidthM = 7f;                // box 7 × 42 m from the boss (recorder 1×6 × the ×7 parent —
    private const float MvIaidoLenM = 42f;                 //   the visible decal, as for the Mirror Judgment boxes)
    private const float MvIaidoGapSec = 2.8f;              // EST warn-to-warn (≈2.8 s) — only to bridge the gap to the next warn
    private const int   MvIaidoSteps = 5;
    private const float MvBombSec = 2.0f;                  // warn 881921 dur 2.0 s → the bomb lands (user-confirmed)
    private const float MvBombR = 7f;                      // warn Ø 14, follows the marked player until it lands
    private const int   MvBombSteps = 5;
    private const float MvBigCircleSec = 2.07f;            // warn 334011001 dur 2.07 s
    private const float MvBigCircleR = 9.8f;               // warn Ø 19.6 on the boss
    private const float MvArrowSec = 2.0f;                 // mark 881919 dur 2.0 s (no warn)
    private const float MvCloneSec = 4.0f;                 // lock 881951 dur 4.0 s → the arrow reaches its target
    private const float MvCloneFireSec = 3.0f;             // user-measured (test-2 video): the arrow FIRES at create + 3.0 s;
                                                           //   the line can be lined up only until then, then it is locked
    private const float MvCloneLineM = 1.5f;               // EST a teammate within this of the clone→target segment blocks it
    private const float MvRingSec = 1.0f;                  // Guitar Rings warns 1.0 s each
    private const float MvRingGapSec = 1.5f;               // EST warn-to-warn (≈1.5 s) — only to bridge the gap
    private const int   MvRingSteps = 4;
    private static readonly float[] MvRingIn  = { -1f, 3.96f, 9f };   // inner disc r 4 (Ø 8) / middle Ø 18 share .44 /
    private static readonly float[] MvRingOut = { 4f, 9f, 20f };      //   outer Ø 40 share .45 (warn scale + shape)
    private const long  MvWaveGapMs = 6000;                // Iaido / Bombs / Rings warns this long after the last = new wave
    private const float MvHideSec = 16.0f;                 // Hide and Seek: 881910 create → end (measured 3×)
    private const float MvPropR = 5f;                      // EST need / avoid / own ring radius (= the game ring, warn Ø 10)
    private const long  MvVerdictStaleMs = 1000;           // verdict warn 881909 re-sent every 0.5 s; older = no verdict
    private const float MvGiftMarkR = 1.6f;                // gift marker radius on the minimap (display only)

    // ── Ids ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const int MvDropBuff = 833048, MvSonicBuff = 833036, MvCycloneBuff = 881950, MvArrowBuff = 881919,
                      MvCloneBuff = 881951, MvHideBuff = 881910, MvPropBuff0 = 881900, MvSilverBuff = 881961,
                      MvGuardianBuff = 881962;
    private const int MvBoss = 33420, MvClone = 33412, MvDecoy0 = 33406;
    private const int MvCloneCast = 3340124;               // Illusion Clones, cast by the boss (it vanishes with it)

    // Row keys (constant strings — no per-scan formatting). Buff-backed keys start with the buff id (see header).
    internal const string MvKeyDrop = "833048:mv", MvKeySonic = "833036:mv", MvKeyArrow = "881919:mv",
                          MvKeyClones = "881951:mv", MvKeyCyclone = "881950:mv";
    // One key per bomb step (each bomb = its own occurrence → its own "Bomb — YOU" card, ending at its hit).
    internal static readonly string[] MvKeyBombs = { "881921:mv:1", "881921:mv:2", "881921:mv:3", "881921:mv:4", "881921:mv:5" };
    private const string MvKeyBig = "mv:bigcircle", MvKeyArcher = "mv:archer", MvKeyIaido = "mv:iaido", MvKeyRings = "mv:rings",
                         MvKeyHide = "mv:hide", MvKeySilver = "mv:gift:silver", MvKeyGuardian = "mv:gift:guardian";

    private void ResetMoonveil()
    {
        ResetMoonveilWarns(); ResetMoonveilMobbing(); ResetMoonveilBoss(); ResetMoonveilBombs(); ResetMoonveilHide();
        ResetMoonveilHiddenBomb();
        ClearMoonveilOutput();
    }

    private void MoonveilRows()
    {
        long now = Environment.TickCount64;
        MinimapPropIcons.Warm();                 // once per session: icon parse/JIT on a worker thread, never on a paint
        MvBeginMove();
        MoonveilMobbingRows(now);
        MoonveilHiddenBombRows(now);
        MoonveilBossRows(now);
        MoonveilBombRows(now);
        MoonveilCloneRows(now);
        MoonveilGiftRows();
        MoonveilHideRows(now);
        MvEndMove();
    }

    // ── On-me MOVE / GET IN / JUMP / GET OUT (polled by Plugin.MechanicAlerts.Moonveil.cs) ────────────────────────────
    // Every scan the rules OFFER what the local player should do now; the soonest-firing offer wins (GET IN's 30 s
    // Cyclone end therefore loses to any real danger, like the Mirror MOVE model). GET OUT (the Cyclone's blast) is a real
    // danger like MOVE: never suppressed the way GET IN is.
    internal const int MvActMove = 0, MvActGetIn = 1, MvActJump = 2, MvActGetOut = 3;
    /// <summary>English mechanic name of the current on-me action ("" = none).</summary>
    public string MoonveilMoveName { get; private set; } = "";
    /// <summary>MvActMove / MvActGetIn / MvActJump / MvActGetOut.</summary>
    public int    MoonveilMoveAct { get; private set; }
    /// <summary>Catalog key of the small detail caption ("" = the mechanic name instead).</summary>
    public string MoonveilMoveDetail { get; private set; } = "";
    /// <summary>Palette slot of the card (red danger; the Cyclone reminder uses its own row colour).</summary>
    public int    MoonveilMoveColor { get; private set; }
    /// <summary>GET OUT is up and the blast hits before the mark on the local player: that mark's "— YOU" card waits its turn.</summary>
    public bool   MoonveilMarkWaits { get; private set; }
    /// <summary>The GET OUT card came up: chime? (once per cyclone, CycloneBlast).</summary>
    public bool   TakeCycloneChime() => _mvBlast.TakeChime();
    /// <summary>The mechanic's live row (countdown on the card) or null.</summary>
    public McRow? MoonveilMoveRow => _mvMoveKey.Length > 0 && _rows.TryGetValue(_mvMoveKey, out var r) ? r : null;

    private string _mvMoveKey = "", _mvOfferName = "", _mvOfferKey = "", _mvOfferDetail = "";
    private int    _mvOfferAct, _mvOfferColor;
    private long   _mvOfferFire;

    private void MvBeginMove() { _mvOfferName = ""; _mvOfferKey = ""; _mvOfferDetail = ""; _mvOfferAct = 0; _mvOfferColor = 3; _mvOfferFire = long.MaxValue; }

    private void MvOffer(string nameEn, string rowKey, long fireTick, int act = MvActMove, string detailKey = "", int color = 3)
    {
        long f = fireTick > 0 ? fireTick : long.MaxValue - 1;
        // A reminder (GET IN) never beats a danger, whatever the fire times (user, in-game test 1: Iaido during Cyclone).
        if (_mvOfferName.Length > 0 && act == MvActGetIn && _mvOfferAct != MvActGetIn) return;
        if (_mvOfferName.Length > 0 && _mvOfferAct == MvActGetIn && act != MvActGetIn) _mvOfferName = "";
        if (_mvOfferName.Length > 0 && f >= _mvOfferFire) return;
        _mvOfferName = nameEn; _mvOfferKey = rowKey; _mvOfferFire = f; _mvOfferAct = act; _mvOfferDetail = detailKey; _mvOfferColor = color;
    }

    private void MvEndMove()
    {
        // ...nor shows next to a danger "— YOU" card (Bomb / Piercing Arrow / Clone Arrow on the local player).
        // GET IN is also hidden while ANY Moonveil danger mechanic is live (user, test 2: GET IN next to an Iaido series).
        if (_mvOfferAct == MvActGetIn && (MvLocalMarked() || MvAnyDangerLive())) { _mvOfferName = ""; _mvOfferKey = ""; }
        // GET OUT and a mark on the local player (Bomb / Piercing Arrow / Clone Arrow): one card, whichever hits first.
        MoonveilMarkWaits = false;
        if (_mvOfferName.Length > 0 && _mvOfferAct == MvActGetOut)
        {
            long mark = MvLocalMarkHit();
            if (mark < _mvOfferFire) { _mvOfferName = ""; _mvOfferKey = ""; }
            else MoonveilMarkWaits = mark != long.MaxValue;
        }
        if (McDiag.Logs && _mvOfferName != MoonveilMoveName)
            McDiag.Info($"[MechMoonveil] {MjClock()} on-me {(_mvOfferName.Length == 0 ? "clear" : $"act={_mvOfferAct} {_mvOfferName}")}" +
                        (_hasLocalPos ? $" local=({MjF1(_localPos.x)},{MjF1(_localPos.z)})" : ""));
        MoonveilMoveName = _mvOfferName; MoonveilMoveAct = _mvOfferAct; MoonveilMoveDetail = _mvOfferDetail;
        MoonveilMoveColor = _mvOfferColor; _mvMoveKey = _mvOfferKey;
    }

    private void ClearMoonveilOutput()
    {
        MoonveilMoveName = ""; MoonveilMoveAct = 0; MoonveilMoveDetail = ""; _mvMoveKey = ""; MoonveilMarkWaits = false;
        _mvBlast.Reset();
        ClearHideSeekState();
    }

    // Live position of an entity: the scan snapshot (players / scanned monsters), false when unknown.
    private bool MvPos(long uuid, out float x, out float z)
    {
        if (Ent(uuid) is { HasPos: true } e) { x = e.Pos.x; z = e.Pos.z; return true; }
        x = z = 0f;
        return false;
    }

    private void MvLog(string msg) => McDiag.Info($"[MechMoonveil] {MjClock()} {msg}");
}
