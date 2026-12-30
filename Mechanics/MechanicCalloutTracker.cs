using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;
using static Stellar.RaidManager.MechanicCalloutData;

namespace Stellar.RaidManager;

// One rendered callout row: `● <label>   <countdown>   <names>`. Targets are pre-split into the local player's name
// (highlighted) and the comma-joined rest, so the HUD row lambdas never build strings per frame.
// Group = the ENGLISH group name (row grouping + the hit-offset key g_<slug> stay language-independent); Label is
// already localized (Upsert runs it through McText.T). The HUD localizes the group header via McText.T.
internal sealed class McRow
{
    public string Key = "", Group = "", Label = "";
    public int    Color, Order;
    public long   CreateMs, DurationMs;          // merged: min create (non-zero), max duration — upstream upsertRow
    public long   StartTick;                     // local-event rows (first-seen / skill cast): TickCount64 start
    public long   SnapTick;                      // Environment.TickCount64 at the last (re)snap
    public long   Arrival;                       // arrival sequence (Order.cs) — set once when the row first appears
    public long   SeenTick;                      // TickCount64 when this row object was created (developer [MechTimer] untimed log)
    public float  SnapRemain = -1f;              // seconds at SnapTick; -1 = no timer
    public string LocalName = "", OtherNames = "";
    // Just the suffix of LocalName after the player name (" ×2", " <color=…>(out)</color>"; "" = none): the list card
    // shows the local player as a YOU tag, so it needs the suffix without the name (Plugin.MechanicCalloutsHud.Names.cs).
    public string LocalTag = "";
    // Free-text second line of a target-less row (Twilight's Edge "#3 31s · #4 31s", the Rune Wheel "ALIGNED"), rich text,
    // already localized. Rows.cs FinishTargets hands it to the HUD in the names' place (OtherNames), so the list needs
    // no new path. "" = none.
    public string Detail = "";
    // What LocalName/OtherNames were last built from (Rows.cs SameNameSource) — skips the per-poll rebuild.
    internal readonly List<(long Uuid, int Safe, int Count)> NameSrc = new();
    internal long    NameSrcLocal;
    internal string? NameSrcLang;
    internal bool    NameSrcValid;
    // Raid ring sequence row only: the step pills + their timing (MechanicCalloutTracker.Rules.RingSeq.cs); null otherwise.
    public McRingSeq? Ring;
    // Two-phase countdown (raid Golem Line "Locks N.Ns" → "Dash N.Ns"): the timer runs to the SECOND event; the first
    // phase ends PhaseSplitSec before it. -1 = a plain countdown. Phase1/Phase2 = catalog FORMAT keys ("{0}" = seconds),
    // resolved at display time so a live language switch applies.
    public float  PhaseSplitSec = -1f;
    public string Phase1 = "", Phase2 = "";
    // Barren Courtyard rule rows (MsRow → here, MechanicCalloutTracker.Barren.cs): Bar ≥ 0 = the row's fill fraction instead
    // of the time drain (boss shield, "in circle n/5") in palette slot BarColor (−1 = the row colour); Right = text in the
    // timer column instead of the countdown ("Rings 2/4", "OMEN +15"); Outline = a palette-slot ring around the row (the
    // Omen-arrival flash), −1 = the normal red ≤ 3 s ring. Defaults leave every other row unchanged.
    public float  Bar = -1f;
    public int    BarColor = -1, Outline = -1;
    public string Right = "";
    // Segmented row (Plugin.MechanicCalloutsHud.Segments.cs): filled cells of its 10-cell line, −1 = a normal row.
    public int    Seg = -1;
    public bool  IsPhased    => PhaseSplitSec > 0f && HasTimer;
    public bool  InFirstPhase => IsPhased && ShownRemainSec > PhaseSplitSec;
    public float PhaseRemainSec => InFirstPhase ? ShownRemainSec - PhaseSplitSec : ShownRemainSec;
    public string PhaseText   => McText.F(InFirstPhase ? Phase1 : Phase2, $"{PhaseRemainSec:0.0}");

    public bool  HasTimer  => DurationMs > 0;
    // Replay rows (Midnight Sun callouts on a recording, MechanicCalloutTracker.Midnight.Replay.cs): the countdown is the
    // REPLAY clock's, re-set every replay tick — frozen in between, so a paused replay holds its numbers.
    public bool  Frozen;
    public float RemainSec => DurationMs <= 0 ? -1f : Frozen ? MathF.Max(0f, SnapRemain)
        : MathF.Max(0f, SnapRemain - (Environment.TickCount64 - SnapTick) / 1000f);
    // Per-mechanic hit offset (HitOffset.cs): the mechanic lands this long BEFORE the debuff expires. The DISPLAYED
    // countdown reaches 0 at the hit; the row itself still lives as long as the buff (RemainSec).
    public float OffsetSec;
    public float ShownRemainSec => DurationMs <= 0 ? -1f : IsHitNow ? 0f : MathF.Max(0f, RemainSec - OffsetSec);
    // Set when the boss "release" buff marks the actual hit (Release.cs): the countdown shows NOW briefly.
    public long  HitNowUntil;
    // …and while the hit-offset window runs (shown countdown reached 0, debuff still up) — never a static "0.0 s".
    public bool  IsHitNow => HitNowUntil > Environment.TickCount64
                             || (OffsetSec > 0f && DurationMs > 0 && RemainSec > 0f && RemainSec <= OffsetSec);
}

// A flattened HUD line: a group header (localized) or a row. The HUD binds a fixed slot pool over this list.
internal readonly struct McLine
{
    public readonly string? Header;
    public readonly McRow?  Row;
    public McLine(string header) { Header = header; Row = null; }
    public McLine(McRow row)     { Header = null;   Row = row; }
}

// One scanned entity this poll: a player, or a non-player whose monster id is in the scene's relevant-monster list.
internal sealed class McEnt
{
    public long    Uuid;
    public int     MonsterId;                // ZEntity.BaseId (MonsterId.cs); 0 for players
    public bool    IsPlayer;
    public long    FirstSeenTick;            // TickCount64 when first seen in this scene (upstream entityFirstSeen)
    public bool    HasPos;
    public Vector3 Pos;                      // ZEntity.Model.ModelGoComp.Position (only read where a rule needs it)
    public object? GoComp;                   // the ModelGoComp itself (minimap per-frame position refresh)
    public bool    IsDead;                   // players: live HP == 0 with MaxHp > 0 (Entity-Attributes-DeadState.md)
    // Facing (yaw degrees, upstream convention: 0 = +Z, 90 = +X, forward = (sin f, cos f)). Non-players: the RENDERED
    // model rotation when readable (FacingFromRot), else AttrDir (EAttrType 50) / 100 — in game AttrDir read the same
    // value for every Tina pizza dummy (→ one overlapped slice), so the rotation wins.
    public float   Facing = float.NaN;
    public bool    FacingFromRot;
}

// One mechanic-relevant buff (base id in SceneDef.MechanicBuffs) on a scanned entity.
internal readonly struct McBuff
{
    public readonly long Target, Create, Dur, Fire;
    public readonly int  BaseId, Layer, BuffUuid;
    public McBuff(long target, int baseId, int layer, int buffUuid, long create, long dur, long fire)
    { Target = target; BaseId = baseId; Layer = layer; BuffUuid = buffUuid; Create = create; Dur = dur; Fire = fire; }
}

/// <summary>
/// "Mechanic Callouts" poller (ported from StellarExperimentPlugin; its diagnostics + Mechanic Recorder are Developer Mode
/// only — McDiag, Recorder*.cs, WarnDiag.cs, TimerDiag.cs, Readout.cs). ONLY while enabled
/// + in-world + in a scene listed in <see cref="MechanicCalloutData.Scenes"/>: walks the AOI entities
/// (ZEntityMgr.entityDict_) — players plus the scene's relevant monsters/dummies — reads each one's FULL unfiltered
/// server buff list (pBuffList_/buffList_; mechanic debuffs are hidden/NotShow — Buff-Tracking.md §2), keeps the
/// scene's mechanic buff ids, then builds rows: the static buff→label table (MechanicCallouts.Data.cs) plus the
/// per-scene rules (MechanicCalloutTracker.Rules*.cs: monster buffs, buff casters, PlayEffect ids, monster presence,
/// skill casts). Rows merge by key (upstream upsertRow), local player first. Outside a supported scene it does
/// nothing but read the scene id. See Knowledge Base/Mechanic-Callouts.md for the validated findings behind it.
/// </summary>
internal sealed partial class MechanicCalloutTracker : IDisposable
{
    private const int EntMonster = 1, EntChar = 10, EntDummy = 11;   // EEntityType, = (uuid >> 6) & 31

    private readonly IPluginServices _services;
    private IDisposable? _tick;
    private int _tickCount;

    public bool Enabled { get; private set; }
    public int  SceneId { get; private set; }

    // ── Output ──
    private readonly List<McLine> _lines = new();
    public IReadOnlyList<McLine> Lines => _lines;
    public int RowCount { get; private set; }

    // ── Per-scene state (cleared on scene change) ──
    private SceneDef? _scene;
    private readonly Dictionary<long, McEnt>  _ents = new();         // present THIS poll
    private readonly List<McBuff>             _buffs = new();        // mechanic buffs on present entities
    private readonly Dictionary<long, long>   _firstSeen = new();    // uuid → TickCount64 first seen (kept while in scene)
    private readonly Dictionary<long, string> _names = new();        // uuid → resolved name

    public MechanicCalloutTracker(IPluginServices services)
    {
        _services = services;
        McDiag.Bind(services.Log.Info);   // developer diagnostics sink (McDiag.cs) — lines only while a switch is on
    }

    public void SetEnabled(bool on)
    {
        if (on == Enabled) return;
        Enabled = on;
        // 100 ms tick: skill-cast sampling runs every tick (casts are short attr flips), the buff/entity scan + row
        // build every 2nd tick (≈ 200 ms).
        if (on) _tick ??= _services.Framework.Every(TimeSpan.FromMilliseconds(100), Poll);
        else
        {
            _tick?.Dispose(); _tick = null;
            ClearOutput();
            _cardChime.Reset();
        }
        McBuffEffectPatch.Active = Recording;   // re-armed by the next poll in a supported scene (or kept for a recording)
    }

    public void Dispose()
    {
        _tick?.Dispose(); _tick = null;
        StopRecording("dispose");
        StopSizeTick();                          // [MechSize] any-scene tick (SizeDiag.cs)
        McWarnPatch.Active = false;
        McWarnPatch.Live = null; McWarnPatch.LiveShows = null; McWarnPatch.LiveTip = null;   // Mirror / Moonveil / Twilight feed (Rules.Mirror.Warns.cs)
        McBuffEffectPatch.Active = false;
        McBuffEffectPatch.Clear();
        McDiag.Bind(null);
        ClearOutput();
    }

    private void ClearOutput()
    {
        _rows.Clear(); _lines.Clear(); RowCount = 0; MatchedBuffs = 0; EntitiesScanned = 0; MonstersScanned = 0;
        _mapValid = false;
        ClearLocalDanger();                  // left the raid / loading: no stale MOVE OFF banner
        ClearRingDanger();                   // … nor a stale ring MOVE banner
        ClearMirrorMove();                   // … nor a stale Mirror Judgment MOVE card (Rules.Mirror.cs)
        ClearMoonveilOutput();               // … nor a stale Moonveil MOVE / GET IN / JUMP / Hide and Seek card (Rules.Moonveil.cs)
        ClearTwilightOutput();               // … nor a stale Twilight's Edge card / Rune Wheel map overlay (Rules.Twilight.cs)
    }

    private void ResetScene()
    {
        _names.Clear(); _rows.Clear(); _ents.Clear(); _buffs.Clear(); _firstSeen.Clear(); _keyCache.Clear();
        ResetMonsterIds(); _mkDict = null; _casts.Clear(); _castState.Clear(); _entColor.Clear(); _mapValid = false;
        ResetWide(); ResetOccurrences(); ResetPinballProbe(); ResetPinballBalls(); ResetExpiry(); ResetRing(); ResetFloor(); ResetCrystals(); ResetAimLines(); ResetSpinFan(); ResetMirror(); ResetMoonveil(); ResetTwilight(); ResetBarren(); ResetCavern(); _cardChime.Reset();
        ResetWarnDiag(); ResetCarrierMemory(); ResetDevScene();   // developer diagnostics (WarnDiag / Carriers / Readout)
        _raidArena = RaidArena.Kind.Unknown; ClearLocalDanger();
        McBuffEffectPatch.Clear();          // buff uuids are recycled across scenes (Buff-Tracking.md §8)
    }

    // Effect-id capture (McBuffEffectPatch) is installed lazily on the first poll inside a supported scene, so a
    // player who never enters one never gets the Harmony prefixes.
    private void EnsureEffectPatch()
    {
        if (McBuffEffectPatch.Installed) return;
        McBuffEffectPatch.Install(_services.Harmony.Create("mechcallouts"), _services.Log.Warning);
        // (host, buffUuid) → base id from the latest scan, for the developer capture log (effects without a base id).
        McBuffEffectPatch.BaseIdOf = (host, buff) =>
        {
            foreach (var b in _buffs) if (b.BuffUuid == buff && (b.Target >> 16) == (host >> 16)) return b.BaseId;
            return 0;
        };
    }

    // ── Poll ─────────────────────────────────────────────────────────────────────────────────────────────────
    private void Poll()
    {
        McPerf.MaybeFlush(_services.Log.Info);   // [MechPerf] line every 10 s while armed (framework diagnostics / Mechanic logs)
        var pm = McPerf.Begin();
        _pollSeq++;                              // new poll → EntMgr() re-reads the singleton (FastReflection.cs)
        PollCore();
        ObserveCardChime();                      // card chime: both card slots, once per finished poll (CardChime.cs)
        McPerf.End(McPerf.Poll, pm);
    }

    private void PollCore()
    {
        try
        {
            if (_services.ClientState.Phase != GamePhase.World
                || (_services.ClientState.UiState & GameUIState.Loading) != 0)
            { McBuffEffectPatch.Active = Recording; McWarnPatch.Active = false; ClearOutput(); return; }

            int scene = ReadSceneId();
            if (scene != SceneId) { SceneId = scene; ResetScene(); }
            // Mechanic Replay "Callouts": the replay's rules own the list / cards (MechanicCalloutTracker.Midnight.Replay.cs).
            if (ReplayOwnsOutput) return;
            if (!Scenes.TryGetValue(scene, out var def))
            {
                _scene = null; SceneSupported = false; SceneLabel = "";
                McBuffEffectPatch.Active = Recording;   // the recorder captures ids in any scene
                McWarnPatch.Active = false;             // telegraph diag: raid only
                MirrorWarnGate(null);                   // Mirror Judgment / Moonveil warn feed off (Rules.Mirror.Warns.cs)
                ClearOutput();
                return;                         // unsupported scene: no entity/buff work at all
            }
            _scene = def; SceneSupported = true; SceneLabel = def.Name;
            if (!EnsureApi()) { LastError = "api not ready"; ClearOutput(); return; }
            ResolveFastPaths();                 // once: typed delegates over the hot reflection reads
            EnsureEffectPatch();
            McBuffEffectPatch.Active = true;    // record PlayEffect ids only while in a supported scene
            WarnDiagGate(def);                  // developer telegraph hook, raid only (WarnDiag.cs)
            MirrorWarnGate(def);                // Mirror Judgment / Moonveil warn-start feed (Rules.Mirror.Warns.cs)

            bool full = (_tickCount++ & 1) == 0 || _ents.Count == 0;
            var m = McPerf.Begin();
            if (full) { ScanEntities(def); McPerf.End(McPerf.Scan, m); m = McPerf.Begin(); }
            SampleCasts();
            McPerf.End(McPerf.Casts, m);
            if (full) { m = McPerf.Begin(); BuildRows(def); McPerf.End(McPerf.Rows, m); }
            LastError = "";
        }
        catch (Exception ex)
        {
            LastError = ex.InnerException?.Message ?? ex.Message;
            LogErrOnce(LastError);
        }
    }

    private bool _loggedErr;
    private void LogErrOnce(string msg)
    {
        if (_loggedErr) return;
        _loggedErr = true;
        _services.Log.Warning($"[MechCallout] {msg}");
    }
}
