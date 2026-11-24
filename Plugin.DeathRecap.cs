using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// "Death Recap" — DEVELOPER MODE ONLY in RaidManager (moved from the Experiment lab 2026-11-24, look unchanged; user-approved 2026-11-13, spec _scratch/prototypes/death-recap-APPROVED.md, option A = our own overlay;
// the game's death UI is never touched). The game never tells the client who killed you
// (Entity-Attributes-DeadState.md "Who killed me?"), so the recap is rebuilt from the damage stream:
//   • every DamageDealt with TargetId == local && !IsHeal goes into a FIXED ring of the last 10 hits (struct copy, no alloc);
//   • a death = the lethal hit (IsDead) OR EntityStateChanged(Dead) for the local id (scripted kills never set IsDead).
//     Both usually fire for one death and in either order, so the first one opens a short PENDING window (DrSettleMs) and the
//     tick finalizes ONE record after it — the lethal hit is attached if it lands inside the window;
//   • names/icons/classification are resolved only at that moment (Plugin.DeathRecap.Resolve.cs), never per hit, and so is the
//     raid-mechanic carrier guess (whose Decay explosion hit me — Plugin.DeathRecap.Carriers.cs);
//   • revive = no event exists for leaving Dead, so a 5 Hz tick (idle unless dead) watches the local HP (wire vitals) for
//     0 → >0, and any later hit/heal on me also counts. The auto-opened recap closes on revive.
// UI: Plugin.DeathRecap.Window.cs (recap) + Plugin.DeathRecap.Session.cs (session list, opened by "Open last" when no
// death is recorded yet). Runs only while Developer Mode is on AND the Mechanic Developer window's Death Recap switch is
// on (DeathRecapActive): only then are the windows registered, the combat subscription + 5 Hz tick live and the tracker's
// carrier memory filled. Config: deathrecap_enabled (default OFF, forced + saved off when Developer Mode is off),
// deathrecap_auto_open (default on). Window positions are persisted by the framework per window id (Draggable).
// User-facing text is localized (rm.deathrecap.*); the [DeathRecap] log lines stay English.
public sealed partial class Plugin
{
    private const int  DrRingSize   = 10;      // last 10 hits …
    private const long DrWindowMs   = 10_000;  // … within 10 s before the death
    private const long DrSettleMs   = 400;     // wait this long after the first death signal for the other one
    private const long DrSameDeathMs = 3_000;  // a second signal this soon after a death is the same death
    private const long DrReviveMinMs = 1_000;  // ignore revive evidence in the first second (late packets of the death)
    private const int  DrSessionMax = 30;      // session list cap (newest first)
    private const int  AttrDeadType = 78;      // EDeathType{Null=0, Skill=1, Fall=2, Drowning=3}

    // One incoming hit, copied out of the event (a struct in a fixed array: the hot path never allocates).
    private struct DrRawHit
    {
        public long Ts;                // server epoch ms
        public long Src;               // SourceId (summons already folded into the owner)
        public int  Skill;             // skill id, or a BUFF id when Kind == Buff
        public int  Amount;            // d.Amount (ActualAmount is ~always 0 on the wire, CombatEvent-API.md)
        public bool Crit, Dead;
        public DamageSourceKind Kind;
    }

    private readonly DrRawHit[] _drRing = new DrRawHit[DrRingSize];
    private int _drRingNext, _drRingCount;

    // Death state machine. Tick values are Environment.TickCount64 (local ms).
    private bool _drPending, _drDead, _drSawZeroHp;
    private long _drPendingTick, _drDeathTick, _drDeathServerMs;
    private bool _drSigHit, _drSigState;      // which signals fired for the pending death (log only)
    private bool _drHasLethal;
    private DrRawHit _drLethal;

    // AttrDeadType as last seen on an EntityAttributesChanged for me (fresh by construction), + when.
    private long _drDeadTypeVal, _drDeadTypeTick;

    private bool _drAutoOpen = true;
    private bool _drOn;                        // the Death Recap switch (Mechanic Developer window)
    private bool _drLive;                      // subscribed + windows registered (= DeathRecapActive, applied)
    private readonly List<DrDeath> _drSession = new(DrSessionMax);
    private DrDeath? _drCurrent;               // the latest death (the one a revive closes)
    private bool _drCurrentAutoOpened;
    private IDisposable? _drTick;

    private bool DeathRecapActive => _devMode && _drOn;

    private void LoadDeathRecapSettings()
    {
        _drAutoOpen = _cfg.Get<bool>("deathrecap_auto_open", true);
        _drOn       = _cfg.Get<bool>("deathrecap_enabled", false);
    }

    private void SetDeathRecapOn(bool on)
    {
        _drOn = on;
        _cfg.Set<bool>("deathrecap_enabled", on);
        _cfg.Save();
        ApplyDevSwitches();                    // Plugin.MechanicDev.cs → ApplyDeathRecapActive + tracker enable
    }

    // Developer Mode × switch → register / remove the windows and (un)subscribe. Off = nothing left behind.
    private void ApplyDeathRecapActive()
    {
        bool want = DeathRecapActive;
        if (want == _drLive) return;
        _drLive = want;
        if (want)
        {
            _drRecapWindow   = RegisterDrWindow("raidmanager.deathrecap", BuildDrRecapRoot(), DrRecapX, DrRecapY);
            _drSessionWindow = RegisterDrWindow("raidmanager.deathrecap.session", BuildDrSessionRoot(), DrSessionX, DrSessionY);
            _services.CombatEvents.CombatEventOccurred += OnDrCombatEvent;
            _services.ClientState.Logout += OnDrLogout;
            // 5 Hz and idle (one bool check) unless a death is pending or I'm dead.
            _drTick = _services.Framework.Every(TimeSpan.FromMilliseconds(200), DrTickFn);
        }
        else DisposeDeathRecap();
    }

    // The Experiment overlay's spec, unchanged in look: GlassMenu with the framework title bar, in-world only.
    private IWindowControl RegisterDrWindow(string id, HudElement root, float x, float y)
    {
        IWindowControl w = null!;
        w = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(id, _loc.T("rm.deathrecap.title"), new WindowRect(x, y, DrWindowWidth, 0f),
                WindowCategory.Tools, WindowPanelStyle.GlassMenu)
            {
                TitleProvider = () => _loc.T("rm.deathrecap.title"),
                Draggable = true, Closable = true, StartVisible = false, ShouldRender = DrInWorld,
            },
            Root: root,
            OnClose: () => w.SetVisible(false)));
        return w;
    }

    private void DisposeDeathRecap()
    {
        _drLive = false;
        try { _services.CombatEvents.CombatEventOccurred -= OnDrCombatEvent; } catch { }
        try { _services.ClientState.Logout -= OnDrLogout; } catch { }
        _drTick?.Dispose(); _drTick = null;
        _drPending = false; _drDead = false; _drRingCount = 0; _drRingNext = 0;
        _drRecapWindow?.Remove(); _drRecapWindow = null;
        _drSessionWindow?.Remove(); _drSessionWindow = null;
        _drShown = null;
    }

    // Mechanic Developer "Open last": the latest death's recap, or the session list while none is recorded yet.
    private void OpenLastRecap()
    {
        if (!DeathRecapActive) return;
        if (_drSession.Count > 0) { _drCurrentAutoOpened = false; DrShow(_drSession[0]); }
        else OpenDeathRecapSession();
    }

    private bool DrInWorld() =>
        _services.ClientState.Phase == GamePhase.World && (_services.ClientState.UiState & GameUIState.Loading) == 0;

    // Logout: windows close at once (phase stays World through the transition) and any half-tracked death is dropped.
    // The session list is kept — it is cleared on game restart only (spec).
    private void OnDrLogout()
    {
        _drPending = false; _drDead = false; _drRingCount = 0; _drRingNext = 0;
        _drRecapWindow?.SetVisible(false);
        _drSessionWindow?.SetVisible(false);
    }

    private long DrLocal()
    {
        try { return _services.CombatSnapshot.LocalEntityId.Value; } catch { return 0; }
    }

    // ── hot path: O(1), allocation-free ──────────────────────────────────────────────────────────────────────────────
    private void OnDrCombatEvent(CombatEvent evt)
    {
        try
        {
            if (evt is CombatEvent.DamageDealt d) OnDrDamage(d);
            else if (evt is CombatEvent.EntityStateChanged s)
            {
                // Fires for scripted kills too (IsDead never does); no attacker on it — the ring supplies the hits.
                if (s.State == ActorState.Dead && s.TargetId.Value != 0 && s.TargetId.Value == DrLocal()) OnDrDeathSignal(false);
            }
            else if (evt is CombatEvent.EntityAttributesChanged a && a.TargetId.Value == DrLocal()) OnDrAttrs(a);
        }
        catch (Exception ex) { _services.Log.Warning($"[DeathRecap] event failed: {ex.Message}"); }
    }

    private void OnDrDamage(CombatEvent.DamageDealt d)
    {
        long local = DrLocal();
        if (local == 0 || d.TargetId.Value != local) return;
        long now = Environment.TickCount64;

        // While dead, a heal or a hit that doesn't kill me means I'm alive again (revive evidence beside the HP watch).
        if (_drDead && now - _drDeathTick > DrReviveMinMs && (d.IsHeal || !d.IsDead)) DrRevived("hit/heal");
        if (d.IsHeal) return;

        ref var h = ref _drRing[_drRingNext];
        h.Ts = d.TimestampMs; h.Src = d.SourceId.Value; h.Skill = d.SkillId; h.Amount = d.Amount;
        h.Crit = d.IsCrit; h.Dead = d.IsDead; h.Kind = d.SourceKind;
        _drRingNext = (_drRingNext + 1) % DrRingSize;
        if (_drRingCount < DrRingSize) _drRingCount++;

        if (d.IsDead) { _drLethal = h; _drHasLethal = true; OnDrDeathSignal(true); }
    }

    private void OnDrAttrs(CombatEvent.EntityAttributesChanged a)
    {
        var list = a.Attrs;
        for (int i = 0; i < list.Count; i++)
            if (list[i].AttrId == AttrDeadType) { _drDeadTypeVal = list[i].Value; _drDeadTypeTick = Environment.TickCount64; return; }
    }

    // First signal opens the pending window; the second one inside it only adds its flag (one recap per death).
    private void OnDrDeathSignal(bool fromHit)
    {
        long now = Environment.TickCount64;
        if (_drDead)
        {
            if (now - _drDeathTick < DrSameDeathMs) return;   // the other signal of the death we already recorded
            DrRevived("missed revive");                      // ZStateDead entered again → I must have revived
        }
        if (!_drPending)
        {
            _drPending = true; _drPendingTick = now;
            _drSigHit = false; _drSigState = false;
            if (!fromHit) _drHasLethal = false;              // a lethal hit from an older death must not leak in
        }
        if (fromHit) _drSigHit = true; else _drSigState = true;
        // A death is "now" on the server clock unless the lethal hit carries the exact time.
        _drDeathServerMs = _drHasLethal ? _drLethal.Ts : SafeServerNow();
    }

    private long SafeServerNow()
    {
        try { long ms = _services.CombatSnapshot.ServerNowMs; return ms > 0 ? ms : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
        catch { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
    }

    // ── 5 Hz tick: finalize a pending death, watch for the revive ────────────────────────────────────────────────────
    private void DrTickFn()
    {
        if (!_drPending && !_drDead) return;
        long now = Environment.TickCount64;
        try
        {
            if (_drPending && now - _drPendingTick >= DrSettleMs) DrFinalize(now);
            else if (_drDead && now - _drDeathTick > DrReviveMinMs)
            {
                var v = _services.CombatLookup.GetVitals(new EntityId(DrLocal()));
                if (!v.IsKnown) return;
                if (v.Hp <= 0) _drSawZeroHp = true;
                else if (_drSawZeroHp) DrRevived("hp");
            }
        }
        catch (Exception ex) { _drPending = false; _services.Log.Warning($"[DeathRecap] tick failed: {ex.Message}"); }
    }

    private void DrFinalize(long now)
    {
        _drPending = false;
        _drDead = true; _drDeathTick = _drPendingTick; _drSawZeroHp = false;

        // Ring → hits in the 10 s before the death, oldest first (the lethal hit, if any, is the last of them).
        var hits = new List<DrRawHit>(DrRingSize);
        for (int i = 0; i < _drRingCount; i++)
        {
            var h = _drRing[(_drRingNext - _drRingCount + i + DrRingSize) % DrRingSize];
            if (h.Ts <= _drDeathServerMs && _drDeathServerMs - h.Ts <= DrWindowMs) hits.Add(h);
        }
        _drRingCount = 0; _drRingNext = 0;   // the next death starts from a clean ring

        // Drowning has no hit; only AttrDeadType says so. Prefer the value pushed around this death; the cached sheet
        // value is a fallback and may be stale from an earlier death (only trusted when no lethal hit was seen).
        long dtFresh = now - _drDeadTypeTick <= DrWindowMs ? _drDeadTypeVal : -1;
        long dtSheet = -1;
        try { dtSheet = _services.EntityDetail.GetAttribute(new EntityId(DrLocal()), AttrDeadType); } catch { }

        var rec = DrBuildRecord(hits, _drHasLethal, dtFresh >= 0 ? dtFresh : dtSheet);   // Plugin.DeathRecap.Resolve.cs
        DrLog(rec, dtFresh, dtSheet);
        DrLogCarriers(rec);                                                              // [DeathRecap.Carriers] (.Carriers.cs)
        _drHasLethal = false;

        _drSession.Insert(0, rec);
        if (_drSession.Count > DrSessionMax) _drSession.RemoveAt(_drSession.Count - 1);
        _drCurrent = rec;
        _drCurrentAutoOpened = false;
        if (_drAutoOpen)
        {
            DrShow(rec);
            _drCurrentAutoOpened = true;
        }
    }

    private void DrRevived(string why)
    {
        _drDead = false; _drPending = false;
        _services.Log.Info($"[DeathRecap] revived ({why})");
        // Close only the recap this death opened by itself, and only while it still shows that death.
        if (_drCurrentAutoOpened && ReferenceEquals(_drShown, _drCurrent) && _drRecapWindow?.IsShown == true)
            _drRecapWindow.SetVisible(false);
        _drCurrentAutoOpened = false;
    }
}
