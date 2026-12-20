using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › HP bars (approved Step 2 prototype, option A "Bars in the world") ───────────────
//
// Per replay character with recorded HP (ReplayEnt.HpAt — the recorder's `hp {u, hp, max, sh}`, written on change ≤ 4/s,
// so a STEP between samples): the displayed fraction follows the step value with an exponential approach (τ RpHpTauMs of
// REPLAY time — frame-rate independent, frozen while paused, snapped on a seek), and HP + shield go to:
//   A) the game's OWN overhead bar (Vitals.Game.cs): HudTitleRender.RegisterTitle(negative id, head height, Func<Vector3> =
//      our model's head, isFront false) → HudTitle.PushBlood(EPlayerBlood 2000 | EInitiativeMonsterBlood 2002, in
//      HudBloodLogicData{Blood, MaxBlood, Shield, IsGray = down}, title.groups_, isBattle true) once, then SetBloodPos(in data)
//      on change (≤ 10 Hz, only past RpHpSendEps); ReleaseTitle when the character goes / the chip goes OFF / Unload.
//   B) FALLBACK when any of A fails (bind, RegisterTitle, GetTitle null, a push throws): our own bar under the name on the
//      names overlay canvas (Vitals.Overlay.cs), same look as the prototype — green, red below 40 %, white shield after it.
//      Which path is used is logged once.
// Boss bar at the top of the screen (ours in both cases — the game's ZUIBossBlood is entity-bound): the first recorded boss
// (MonsterTable boss, not a player summon) alive at t with HP data; gold name + red bar (Vitals.Overlay.cs). Mech-mode
// files record boss HP only → the boss bar works, per-character bars only where HP exists.
// Lifetime: state-based at 10 Hz (ReplayTick → RpHpTick); everything released on Unload / window close / scene change /
// Developer Mode off (UnloadReplay → RpHpClear) and when the chip goes OFF.
// Performance (§7): per character per tick one binary search + one MathF.Exp; a game call only on a visible change; the
// Func the game calls per frame reads two fields of our slot (no allocation, never throws).
public sealed partial class Plugin
{
    private const float RpHpTauMs = 150f, RpHpSendEps = 0.002f, RpHpLift = 0.05f, RpHpRed = 0.4f;
    private const double RpHpSnapMs = 1000;
    private const long RpHpIdBase = -7_300_000_000_000L;      // our titles: negative ids, never an entity uuid
    private const int RpHpActorIds = 1000;                    // actor slot i → id base − 1000 − i (players: base − i)

    private sealed class RpHpState
    {
        public long Id;                                       // registered game title id (0 = none)
        public object? Title, Groups, Fn;                     // HudTitle, its groups_, the Il2Cpp Func (kept alive)
        public Func<Vector3>? Head;                           // our managed head-point getter (made once per slot)
        public bool On, Gray, Pushed;                         // On = has a bar at the replay time
        public float Frac = -1f, Sh;                          // displayed hp / max, shield / max
        public long Max;
        public double At;
        public float SentFrac = -2f, SentSh = -2f;
        public bool SentGray;
    }

    private bool _rpHp = true;                                // IN THE REPLAY "HP bars" (session only, default ON)
    private bool _rpHpSelf;                                   // the game's bar failed → ours (Vitals.Overlay.cs)
    private bool _rpHpPathLogged;
    private readonly List<RpHpState> _rpHpReg = new();
    private ReplayEnt[] _rpBossEnts = Array.Empty<ReplayEnt>();
    private string[] _rpBossNames = Array.Empty<string>();
    private readonly RpHpState _rpBossHp = new();

    private bool RpHpSelfOn => _rpHp && _rpHpSelf && _rp != null && _rp.HasHp;

    // On load: the recorded bosses with HP (top bar candidates). Cold.
    private void RpHpInit()
    {
        RpHpClear();
        var ents = new List<ReplayEnt>(); var names = new List<string>();
        if (_rp != null)
            foreach (var e in _rp.Ents)
            {
                if (!e.IsMonster || e.HpT.Length == 0 || e.Base == 0 || !RpMonBoss(e.Base)) continue;
                if (RpTblMon.Int(e.Base, "DefaultCamp") == RpCampPlayerSummon) continue;
                string n = "";
                try { n = _services.GameData.World.GetMonster(e.Base)?.Name ?? ""; } catch { }
                ents.Add(e); names.Add(n.Length > 0 ? n : e.Name);
            }
        _rpBossEnts = ents.ToArray(); _rpBossNames = names.ToArray();
        if (_rp != null && _rp.HasHp)
            _services.Log.Info($"[MechReplay] HP bars: recording has HP data ({_rpBossEnts.Length} boss(es) with HP for the top bar)");
    }

    /// <summary>Every game title released, our bars + boss bar hidden (Unload and everything that ends the replay).</summary>
    private void RpHpClear()
    {
        RpHpReleaseAll();
        foreach (var p in _rpPl) p.Hp.On = false;
        foreach (var a in _rpAct) a.Hp.On = false;
        _rpBossHp.On = false; _rpBossHp.Frac = -1f;
        RpBossBarHide();                                      // Vitals.Overlay.cs
    }

    private void RpSetHp(bool on)
    {
        _rpHp = on;
        if (!on) RpHpClear();
        RpNamesSync();                                        // the overlay driver also carries our own bars
    }

    // ── 10 Hz (ReplayTick, after players / actors) ────────────────────────────────────────────────────────────────
    private void RpHpTick()
    {
        if (_rp == null) return;
        if (!_rpHp || !_rp.HasHp || !_rpHasAnchor || !_devMode)
        {
            if (_rpHpReg.Count > 0 || _rpBossHp.On) RpHpClear();
            return;
        }
        double t = _rpT;
        int ti = (int)t;
        long now = Environment.TickCount64;
        for (int i = 0; i < _rpPl.Length; i++)
        {
            var p = _rpPl[i];
            var h = p.H;
            bool shown = h != null && p.Placed && h.State == SummonState.Ready && ti >= p.Ent.SpawnT && ti < p.Ent.DespawnT;
            if (shown && p.NameH < 0f && now >= p.NameHAt) { p.NameHAt = now + 1000; p.NameH = RpHeadHeight(h!.Model, p.Last); }
            p.Hp.Head ??= () => RpPlHead(p);
            RpHpStep(p.Hp, p.Ent, t, shown, p.Ov == RpOvDead, RpHpIdBase - i, true, p.NameH > 0f ? p.NameH : RpNamePlayerH, p.Ent.Name);
        }
        for (int i = 0; i < _rpAct.Length; i++)
        {
            var a = _rpAct[i];
            bool shown = a.Model != null && a.Placed && RpActOn(a);
            if (shown && a.Height < 0f && now >= a.HeightAt) { a.HeightAt = now + 1000; a.Height = RpHeadHeight(a.Model, a.Last); }
            a.Hp.Head ??= () => RpActHead(a);
            RpHpStep(a.Hp, a.Ent, t, shown, a.Dead, RpHpIdBase - RpHpActorIds - i, false, RpActHeadH(a), a.Name);
        }
        RpBossTick(t);
    }

    // One character: smooth toward the recorded step value; push to the game's bar (or leave it to our overlay).
    private void RpHpStep(RpHpState s, ReplayEnt e, double t, bool shown, bool gray, long id, bool player, float headH, string who)
    {
        if (!shown || !e.HpAt((int)t, out long hp, out long max, out long sh))
        {
            if (s.Id != 0) RpHpRelease(s);
            s.On = false; s.Frac = -1f;
            return;
        }
        RpHpSmooth(s, t, Math.Clamp(hp / (float)max, 0f, 1f), Math.Clamp(sh / (float)max, 0f, 1f));
        s.Max = max; s.Gray = gray; s.On = true;
        if (_rpHpSelf) return;                                // our overlay reads Frac / Sh per frame
        if (s.Id == 0 && !RpHpRegister(s, id, headH, who)) return;
        if (MathF.Abs(s.Frac - s.SentFrac) < RpHpSendEps && MathF.Abs(s.Sh - s.SentSh) < RpHpSendEps && gray == s.SentGray) return;
        RpHpPush(s, player);                                  // Vitals.Game.cs
    }

    private static void RpHpSmooth(RpHpState s, double t, float target, float shield)
    {
        double dt = t - s.At;
        s.At = t;
        if (s.Frac < 0f || dt < 0 || dt > RpHpSnapMs) { s.Frac = target; s.Sh = shield; return; }
        float k = 1f - MathF.Exp(-(float)dt / RpHpTauMs);
        s.Frac += (target - s.Frac) * k;
        s.Sh += (shield - s.Sh) * k;
        if (MathF.Abs(target - s.Frac) < 0.001f) s.Frac = target;
        if (MathF.Abs(shield - s.Sh) < 0.001f) s.Sh = shield;
    }

    // Head points (the game calls these per frame through the title's Func — plain field reads, never throw).
    private Vector3 RpPlHead(RpPlayer p) => p.Last + new Vector3(0f, (p.NameH > 0f ? p.NameH : RpNamePlayerH) + RpHpLift, 0f);
    private Vector3 RpActHead(RpActor a) => a.Last + new Vector3(0f, RpActHeadH(a) + RpHpLift, 0f);
    private static float RpActHeadH(RpActor a) => a.Height > 0f ? a.Height : RpNameBossH * a.Scale;

    // ── boss bar (top of the screen; Vitals.Overlay.cs draws it) ──────────────────────────────────────────────────
    private void RpBossTick(double t)
    {
        int ti = (int)t, pick = -1;
        long hp = 0, max = 0, sh = 0;
        for (int i = 0; i < _rpBossEnts.Length && pick < 0; i++)
        {
            var e = _rpBossEnts[i];
            if (ti >= e.SpawnT && ti < e.DespawnT && e.HpAt(ti, out hp, out max, out sh)) pick = i;
        }
        if (pick < 0) { if (_rpBossHp.On) { _rpBossHp.On = false; _rpBossHp.Frac = -1f; RpBossBarHide(); } return; }
        RpHpSmooth(_rpBossHp, t, Math.Clamp(hp / (float)max, 0f, 1f), Math.Clamp(sh / (float)max, 0f, 1f));
        _rpBossHp.On = true;
        RpBossBarShow(_rpBossNames[pick], _rpBossHp.Frac, _rpBossHp.Sh);
    }
}
