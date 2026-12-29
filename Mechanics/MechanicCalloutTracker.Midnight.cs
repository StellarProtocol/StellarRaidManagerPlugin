using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Twilight's Edge Phase II "Lampsis: Midnight Sun" — the LIVE side of the rules in Mechanics/Midnight (spec
// SPEC_midnight_sun.md). The LIVE SOURCE fills one MsFrame from this tracker's own inputs each scan (≈ 5 Hz):
//   entities = the scan's players + the rule config ids (MidnightSun.Bases, in the Twilight SceneDef monster list),
//   buffs    = the scan's buffs with a rule id; start = the server create time converted ONCE (StableTickFromServer) − bias,
//              0 when the clock can't convert it yet (the rules then use their first-seen tick — never `now` as a trigger),
//   warns    = the Twilight warn-start feed (_teWarns, Rules.Twilight.Warns.cs) newer than the last one sent; a warn whose
//              host (a dummy that spawns with it) has no pose yet waits ≤ 1 s for the scan to place it,
//   casts    = the cast sampler's new rule casts (Casts.cs, with the caster pose at detection),
//   self     = the local player (its scanned uuid), clock = Environment.TickCount64.
// Rules only run while a Midnight Sun boss is scanned (or a rule is still finishing) — Phase I pays one entity loop.
// Outputs: rows → Upsert (target-less, Detail line), cards → MsCard / MsCardRows (Plugin.MechanicAlerts.Midnight.cs),
// minimap → MsMapRegions (shapes per scan; the static no-entry / yellow circles baked into the painter's base layer).
// The REPLAY side (same rules on a recording) is MechanicCalloutTracker.Midnight.Replay.cs.
internal sealed partial class MechanicCalloutTracker
{
    internal const string MsGroup = "Lampsis · Midnight Sun";
    private const int MsCardSlots = 2;

    private readonly MidnightSun _ms = new();
    private readonly MsFrame _msFrame = new();
    private static readonly HashSet<int>  MsBaseSet = new(MidnightSun.Bases), MsBuffSet = new(MidnightSun.BuffIds),
                                          MsCastSet = new(MidnightSun.CastSkills);
    private static readonly HashSet<long> MsWarnSet = new(MidnightSun.WarnShows);
    private int  _msWarnSent;
    private long _msCastSent;
    private Action<string>? _msLog;
    private Func<long, string>? _msName;

    internal static bool IsMidnightBoss(int monsterId) =>
        monsterId == MidnightSun.Boss || monsterId == MidnightSun.BossB || monsterId == MidnightSun.BossC;

    // ── Cards (polled by the alert HUD) ─────────────────────────────────────────────────────────────────────────────
    private readonly MsCard?[] _msCards = new MsCard?[MsCardSlots];
    /// <summary>Each shown card's countdown as a list-less row (live: snapped once like _teCleaveRow; replay: frozen).</summary>
    internal readonly McRow[] MsCardRows = { new() { Key = "ms:card0" }, new() { Key = "ms:card1" } };

    /// <summary>The k-th Midnight Sun card (0 = most important), or null.</summary>
    internal MsCard? MidnightCard(int k) => (uint)k < MsCardSlots ? _msCards[k] : null;

    private void ResetMidnight() { _ms.Reset(); _msWarnSent = 0; _msCastSent = 0; ClearMidnightCards(); }

    private void ClearMidnightCards() { for (int k = 0; k < MsCardSlots; k++) _msCards[k] = null; }

    // TwilightRows (Rules.Twilight.cs) → here, every scan in 13031–13033.
    private void MidnightRows(long now)
    {
        if (!FillLiveFrame(now)) { if (_ms.Active) _ms.Reset(); ClearMidnightCards(); return; }
        _ms.Log = McDiag.Logs ? (_msLog ??= s => McDiag.Info($"[MechMidnight] {MjClock()} {s}")) : null;
        _ms.Tick(_msFrame);
        foreach (var r in _ms.Rows)
        {
            long dur = r.End > r.Start ? r.End - r.Start : 0;
            var a = Upsert(r.Key, MsGroup, r.Label, r.Color, r.Order, 0, dur, dur > 0 ? r.Start : 0);
            a.Detail = r.Detail;
        }
        PublishMidnightCards(_ms, -1);
    }

    private bool FillLiveFrame(long now)
    {
        var f = _msFrame;
        f.Clear();
        f.Now = now; f.Replay = false;
        f.Name = _msName ??= NameFor;
        long local = _services.CombatSnapshot.LocalEntityId.Value;
        f.Self = 0;
        bool boss = false;
        foreach (var e in _ents.Values)
        {
            if (!e.IsPlayer && !MsBaseSet.Contains(e.MonsterId)) continue;
            if (!e.IsPlayer && IsMidnightBoss(e.MonsterId)) boss = true;
            if (e.IsPlayer && local != 0 && (e.Uuid >> 16) == (local >> 16)) f.Self = e.Uuid;   // the scan's uuid (no isClient bit)
            f.Ents.Add(new MsEnt { Uuid = e.Uuid, Base = e.IsPlayer ? 0 : e.MonsterId, IsPlayer = e.IsPlayer, HasPos = e.HasPos,
                                   X = e.Pos.x, Z = e.Pos.z, Yaw = e.Facing, Dead = e.IsDead || MsLcHpZero(e) });
        }
        if (!boss && !_ms.Active) { f.Clear(); return false; }
        foreach (var b in _buffs)
        {
            if (!MsBuffSet.Contains(b.BaseId)) continue;
            long st = StableTickFromServer(b.Create);
            f.Buffs.Add(new MsBuff { Target = b.Target, Fire = b.Fire, Id = b.BaseId, Layer = b.Layer,
                                     Start = st > 0 ? st - ClockBiasMs : 0, Dur = b.Dur });
        }
        for (int i = 0; i < _teWarns.Count; i++)
        {
            var w = _teWarns[i];
            if (w.Seq <= _msWarnSent) continue;
            if (MsWarnSet.Contains(w.Show))
            {
                TeResolvePose(ref w);
                // A dummy host (meteor drop, spawn spot, yellow circle, strike circle) is placed by the next scan.
                if (!w.HasPos && now - w.Tick < 1000 && Ent(w.Host) is not { IsPlayer: true }) break;
                _teWarns[i] = w;
                f.Warns.Add(new MsWarn { Seq = w.Seq, Show = w.Show, Host = w.Host, Tick = w.Tick, HasPos = w.HasPos,
                                         X = w.X, Z = w.Z, Yaw = w.Yaw });
            }
            _msWarnSent = w.Seq;
        }
        foreach (var c in _casts)
        {
            if (c.Seq <= _msCastSent) continue;
            _msCastSent = c.Seq;
            if (!MsCastSet.Contains(c.SkillId)) continue;
            f.Casts.Add(new MsCast { Seq = c.Seq, Caster = c.Caster, Base = Ent(c.Caster)?.MonsterId ?? 0, Skill = c.SkillId,
                                     Tick = c.Tick, HasPos = c.HasPos, X = c.X, Z = c.Z, Yaw = c.Facing });
        }
        return true;
    }

    // Cards → the alert HUD's slots, each with a list-less McRow carrying its countdown. replayT < 0 = live (snap once, tick
    // locally); replay = the row is FROZEN at the replay's remaining time (re-set every replay tick, follows pause / seek).
    private void PublishMidnightCards(MidnightSun ms, long replayT) => PublishMsCards(ms.Cards, replayT);

    // Shared by Barren Courtyard (MechanicCalloutTracker.Barren.cs): same slots, same banners.
    private void PublishMsCards(List<MsCard> cards, long replayT)
    {
        for (int k = 0; k < MsCardSlots; k++)
        {
            var c = k < cards.Count ? cards[k] : null;
            _msCards[k] = c;
            if (c == null) continue;
            var row = MsCardRows[k];
            long dur = c.End > c.Start ? c.End - c.Start : 0;
            row.Label = c.Headline;
            row.HitNowUntil = c.Now ? long.MaxValue : 0;   // re-set every publish: the slot row is shared by every card
            if (replayT >= 0)
            {
                row.Frozen = true;
                row.StartTick = Environment.TickCount64 - (replayT - c.Start);
                row.DurationMs = dur;
                row.SnapTick = Environment.TickCount64;
                row.SnapRemain = dur > 0 ? MathF.Max(0f, (c.End - replayT) / 1000f) : -1f;
                continue;
            }
            row.Frozen = false;
            if (row.StartTick == c.Start && row.DurationMs == dur) continue;   // same countdown: keep ticking locally
            row.StartTick = c.Start; row.DurationMs = dur;
            row.SnapTick = c.Start; row.SnapRemain = dur > 0 ? dur / 1000f : -1f;
        }
    }

    // A Light Construct at HP ≤ 0 (the Vortex rule counts it dead even without a despawn / 829635 removal). Framework vitals
    // = the wire mirror of AttrHp / AttrMaxHp (ICombatLookup.GetVitals, as the recorder): no game object touched, O(1),
    // only for the ≤ 3 construct entities per 10 Hz tick.
    private bool MsLcHpZero(McEnt e)
    {
        if (e.IsPlayer || (e.MonsterId != MidnightSun.LcA && e.MonsterId != MidnightSun.LcB)) return false;
        try
        {
            var v = _services.CombatLookup.GetVitals(new Stellar.Abstractions.Domain.EntityId(e.Uuid));
            return v.HasHpObservation && v.MaxHp > 0 && v.Hp <= 0;
        }
        catch { return false; }
    }

    // ── Minimap ─────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The rules' map marks → regions of `v` (dynamic) + its static list / key (painter base layer).</summary>
    internal static void MsMapRegions(MinimapView v, MidnightSun ms)
    {
        if (!ms.Active) return;
        foreach (var s in ms.Shapes) v.Regions.Add(MsRegion(s));
        if (ms.Static.Count == 0) return;
        foreach (var s in ms.Static) v.StaticRegions.Add(MsRegion(s));
        v.StaticKey = ms.StaticKey;
    }

    private static MinimapRegion MsRegion(in MsShape s)
    {
        if (s.Kind == MsShapeKind.Text)
            return new MinimapRegion { Kind = MinimapRegionKind.Text, X = s.X, Z = s.Z, Style = 3, Color = s.Color, HalfX = s.Scale,
                                       Label = s.Label };
        byte flags = (byte)((s.Dashed ? 1 : 0) | (s.Clip ? 2 : 0) | (s.Faint ? 4 : 0) | (s.Ghost ? 8 : 0));
        return new MinimapRegion
        {
            Kind = MinimapRegionKind.Ms, Style = (int)s.Kind, X = s.X, Z = s.Z, ROuter = s.R, HalfX = s.W / 2f, HalfZ = s.L,
            StartDeg = s.Yaw, EndDeg = s.Half, Color = s.Color, FillA = s.Fill, MsFlags = flags, Label = s.Label,
        };
    }
}
