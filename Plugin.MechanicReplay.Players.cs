using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — SHOW IN WORLD › Players: the recorded players as their REAL characters (proof of concept) ───────
//
// "Players" ON + a recording loaded + an anchor placed: every recorded player present at the replay time is summoned
// through the framework summon service (IPluginServices.Summons, framework ≥ 2.38 — Framework-Summon-Service.md): a LOCAL
// model with the player's own look (one look read from the server per summon, nobody else sees it). charId = uuid >> 16
// (a player uuid is charId << 16 | 640 — the framework's SummonHideCounts.PlayerUuid; the recorder's "local" uuid
// 14650049152 → charId 223542, low 16 bits 640). Options: no Unique (we track our own handles), no HideReal (the real
// players are usually not around — and the local player stays visible), SceneBound (a cutscene / zone change ends it; the
// next tick summons again).
// Placement = the ring transform (World.cs): world = anchor + (recorded − origin); origin = the replay centre computed from
// the recording (Scene.cs RpComputeCentre — the boss's first position, …). Yaw = the recorded yaw as is
// (same convention as ISummoned.MoveTo: 0 = +Z, 90 = +X). Motion: ReplayEnt.TrySampleSmooth (a curve through the samples)
// + a gently following yaw — per frame while playing (Plugin.MechanicReplay.Frame.cs), from this 10 Hz tick for the first
// placement and while paused; MoveTo only past a small epsilon, so a paused replay costs nothing. Presence and the walk /
// run speed still use the raw linear TrySample. Walk / run loops from the recorded speed: Plugin.MechanicReplay.Players.Anim.cs. PlayIdle after Ready and on every return to Idle (retried each
// tick while the idle clip still loads).
// Presence: alive in the recording (SpawnT ≤ t < DespawnT) AND sampled at t (the recorder only samples within 80 m).
// Absent for > RpPlGraceMs (real time) → released; present again → summoned again. New requests are staggered: at most ONE
// per tick, ≤ SummonOptions.MaxSummons (20, every plugin together; a null answer backs off 3 s).
// Released on: chip OFF, Unload / window close / scene change / Developer Mode off / dispose (all through UnloadReplay →
// RpPlayersClear). A framework release (StateChanged → Released) only drops our handle — no game call on it (the model is
// already recycled, Framework-Summon-Service.md "Released fires AFTER the model was recycled").
// Performance (Plugin-Performance-Rules §7): the per-tick loop walks a fixed array, binary-searches the samples and writes
// a Position3D by value — nothing allocates once the summons exist; Summon / StateChanged closures are per request (cold).
public sealed partial class Plugin
{
    private const long  RpPlGraceMs = 2000;                  // absent this long (real time) → release
    private const long  RpPlRetryMs = 3000;                  // Summon answered null (cap / not available) → wait
    private const long  RpPlFailRetryMs = 15_000;            // a failed build → try that player again much later
    private const float RpPlMoveEps = 0.02f, RpPlYawEps = 0.5f;
    private const int   RpPlayerType = 640;                  // low 16 bits of a player uuid

    private sealed class RpPlayer
    {
        public ReplayEnt Ent = null!;
        public long CharId;
        public ISummoned? H;
        public Action? OnState;
        public bool Idled, Placed;
        public Vector3 Last;
        public float LastYaw;
        public float YawS = float.NaN;                      // smoothed yaw + the replay time it was last stepped at (Frame.cs)
        public double YawT;
        public long AbsentSince, RetryAt;
        public float NameH = -1f;                            // head height for the name label (Names.cs); −1 = not read yet
        public long NameHAt;
        // walk / run (Players.Anim.cs)
        public readonly RpLoco Lo = new();                    // idle / walk / run state (Loco.cs)
        public bool AnReady;
        public uint Uid;
        public int Gender;
        public float Rate = float.NaN;
        public object? Clip;
        // Step 2: HP bar (Vitals.cs); what owns the body instead of walk / run — dead / standing up (Deaths.cs) or a skill
        // clip (PlayerSkills.cs), RpOv*; the death fallback's sink (Frame.cs RpPlMove) + fade.
        public readonly RpHpState Hp = new();
        public int Ov, OvAct = -1, PskIdx, PskPrevT = -1, PskPre;
        public double OvFrom, OvUntil;
        public RpSkShow? OvShow;
        public object? OvClip;
        public float Sink;
        public bool Faded;
        // weapon drawn in hand (Players.Weapon.cs): ladder step / routes tried / route in use, cached model + comp wrappers
        public byte WpStep, WpTried, WpRoute;
        public long WpAt;
        public object? WpModel, WpComp;
        public bool WpForced;
        public int WpReverts;
    }
    private RpPlayer[] _rpPl = Array.Empty<RpPlayer>();
    private int _rpPlLive;                                   // handles we hold (loading or ready)

    // On load (OnReplayLoaded): one slot per recorded player with a valid charId. No summons yet — the tick starts them.
    private void RpPlayersInit()
    {
        RpPlayersClear("reload");
        if (_rp == null) return;
        int n = 0;
        var slots = new RpPlayer[_rp.Players.Length];
        foreach (var e in _rp.Players)
        {
            if ((e.Uuid & 0xFFFF) != RpPlayerType || (e.Uuid >> 16) <= 0) continue;
            slots[n++] = new RpPlayer { Ent = e, CharId = e.Uuid >> 16 };
        }
        Array.Resize(ref slots, n);
        _rpPl = slots;
    }

    /// <summary>Releases every replay summon and forgets the slots (Unload and everything that ends the replay).</summary>
    private void RpPlayersClear(string why)
    {
        int released = RpPlayersReleaseAll();
        _rpPl = Array.Empty<RpPlayer>();
        if (released > 0) _services.Log.Info($"[MechReplay] released {released} player summon(s) ({why})");
    }

    private int RpPlayersReleaseAll()
    {
        int n = 0;
        foreach (var p in _rpPl) if (p.H != null) { RpPlRelease(p); n++; }
        _rpPlLive = 0;
        return n;
    }

    // Our own release: unsubscribe + drop the handle FIRST, then Release (its Released event must not reach our slot).
    private void RpPlRelease(RpPlayer p)
    {
        var h = p.H;
        if (h == null) return;
        RpDbDropModel(h.Model);                                 // Debuffs.cs: its buff effects go before the body
        RpPskDropModel(h.Model);                                // PlayerSkills.cs: its skill effects too
        RpCfxDropModel(h.Model);                                // SkillFx.cs: its clip effects
        RpPlUnfade(p);                                          // Deaths.cs: alpha back to 1 before the framework recycles it
        RpWpUndo(p);                                            // Players.Weapon.cs: hand-mount flags back before it is recycled
        if (p.OnState != null) h.StateChanged -= p.OnState;
        p.H = null; p.OnState = null; p.Idled = p.Placed = false; p.AbsentSince = 0;
        RpAnReset(p);
        RpOvForget(p);                                          // Deaths.cs: no override / sink on the next body
        _rpPlLive = Math.Max(0, _rpPlLive - 1);
        try { h.Release(); } catch (Exception ex) { _services.Log.Warning($"[MechReplay] summon release failed: {ex.Message}"); }
    }

    // Chip toggle: act now instead of on the next tick.
    private void RpSetPlayers(bool on)
    {
        _rpPlayers = on;
        RpBuildView();
        if (!on && _rpPlLive > 0) _services.Log.Info($"[MechReplay] released {RpPlayersReleaseAll()} player summon(s) (Players off)");
        else RpPlayersTick();
    }

    // The recorded point that maps onto the anchor (the same transform the objects / actors / map use; Scene.cs).
    private Vector3 RpOrigin() => _rpCentre;

    // 10 Hz (ReplayTick): presence, staggered summon requests, MoveTo on change.
    private void RpPlayersTick()
    {
        if (_rp == null || _rpPl.Length == 0) return;
        if (!_rpPlayers || !_rpHasAnchor || !_devMode)
        {
            if (_rpPlLive > 0) _services.Log.Info($"[MechReplay] released {RpPlayersReleaseAll()} player summon(s) (not shown)");
            return;
        }
        int t = (int)_rpT;
        long now = Environment.TickCount64;
        Vector3 origin = RpOrigin();
        // Not available (scene settling / loading): no request this tick, and no per-player "not started" log spam.
        bool requested = !_services.Summons.IsAvailable;
        RpAnPoll();                                          // walk / run clip loads (only while one is pending)
        foreach (var p in _rpPl)
        {
            var e = p.Ent;
            float x = 0f, y = 0f, z = 0f, yaw = float.NaN;
            bool present = t >= e.SpawnT && t < e.DespawnT && e.TrySample(t, out x, out y, out z, out yaw);
            if (!present)
            {
                if (p.H == null) continue;
                if (p.AbsentSince == 0) p.AbsentSince = now;
                else if (now - p.AbsentSince > RpPlGraceMs)
                {
                    RpPlRelease(p);
                    _services.Log.Info($"[MechReplay] summon {e.Name} (charId {p.CharId}): released (not in the recording at {t / 1000}s)");
                }
                continue;
            }
            p.AbsentSince = 0;
            if (float.IsNaN(yaw)) yaw = p.H != null && p.Placed ? p.LastYaw : 0f;
            var at = RpAnchorEff + new Vector3(x - origin.x, y - origin.y, z - origin.z);
            if (p.H == null)
            {
                if (!requested && now >= p.RetryAt && _rpPlLive < SummonOptions.MaxSummons) requested = RpPlSummon(p, at, yaw, now);
                continue;
            }
            if (p.H.State != SummonState.Ready) continue;
            // Deaths.cs / PlayerSkills.cs: a death, stand-up or skill clip owns the body → no walk / run / idle this tick.
            if (!RpPlOverride(p, t))
            {
                RpPlAnim(p, x, z, t, now);                    // Anim.cs: walk / run from the recorded speed
                if (!p.Idled && p.Lo.Anim == RpAnIdle) p.Idled = p.H.PlayIdle();   // false while the idle clip loads → next tick
            }
            RpWpTick(p, now);                                 // Players.Weapon.cs: weapon in hand (cold ladder, then ≤ 1 Hz check)
            if (p.Placed && _rpFrameSub) continue;           // playing: the per-frame pass moves it (Frame.cs)
            RpPlMove(p, _rpT, origin, RpPlMoveEps, RpPlYawEps); // first placement, or paused / scrubbing
        }
    }

    // One summon request (cold: one handle + one closure). True = a request was sent (the stagger counts it).
    private bool RpPlSummon(RpPlayer p, Vector3 at, float yaw, long now)
    {
        ISummoned? h;
        try
        {
            h = _services.Summons.Summon(p.CharId, new SummonOptions
            {
                Unique = false, HideReal = false, SceneBound = true,
                At = new Position3D(at.x, at.y, at.z), Yaw = yaw,
                // fw 2.40.0: keep the weapon visible (default false = the framework re-hides it every 0.4 s) — recorded
                // players should hold their weapons in the replay. Fixed per summon; no runtime toggle.
                ShowWeapon = true,
            });
        }
        catch (Exception ex) { h = null; _services.Log.Warning($"[MechReplay] summon {p.Ent.Name} failed: {ex.Message}"); }
        if (h == null)
        {
            p.RetryAt = now + RpPlRetryMs;
            _services.Log.Info($"[MechReplay] summon {p.Ent.Name} (charId {p.CharId}): not started (unavailable or cap) — retry in {RpPlRetryMs / 1000}s");
            return false;
        }
        p.H = h; p.Idled = p.Placed = false; p.AbsentSince = 0;
        RpAnReset(p); RpWpForget(p);
        p.Last = at; p.LastYaw = yaw;
        _rpPlLive++;
        p.OnState = () => RpPlStateChanged(p, h);
        h.StateChanged += p.OnState;
        _services.Log.Info($"[MechReplay] summon {p.Ent.Name} (charId {p.CharId}): requested ({h.State})");
        if (h.State != SummonState.Loading) RpPlStateChanged(p, h);   // answered synchronously (Ready / Failed)
        return true;
    }

    // Main thread (framework). Only bookkeeping on Failed / Released — the model may already be recycled.
    private void RpPlStateChanged(RpPlayer p, ISummoned h)
    {
        if (!ReferenceEquals(p.H, h)) return;                 // a handle we already let go of
        var st = h.State;
        _services.Log.Info($"[MechReplay] summon {p.Ent.Name} (charId {p.CharId}): {st}" +
                           (st == SummonState.Failed ? $" — {h.FailReason}" : ""));
        if (st == SummonState.Ready)
        {
            p.Placed = false;                                 // the tick writes the CURRENT replay spot next (it moved on)
            RpAnReset(p); RpOvForget(p); p.Idled = false;     // a fresh model: idle first, walk / run from the next tick
            RpWpForget(p);                                    // ... and the weapon ladder again on it
            return;
        }
        if (st != SummonState.Failed && st != SummonState.Released) return;
        if (p.OnState != null) h.StateChanged -= p.OnState;
        p.H = null; p.OnState = null; p.Idled = p.Placed = false; RpOvForget(p);
        RpWpForget(p);                                        // already recycled: nothing to undo on it (Players.Weapon.cs header)
        RpAnReset(p);
        _rpPlLive = Math.Max(0, _rpPlLive - 1);
        p.RetryAt = Environment.TickCount64 + (st == SummonState.Failed ? RpPlFailRetryMs : RpPlRetryMs);
    }
}
