using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Twilight's Edge Phase III "Lampsis: Polar Night" — the LIVE side of the rules in Mechanics/Polar (spec SPEC_polar_night.md).
// As MechanicCalloutTracker.Midnight.cs: one MsFrame per scan (≈ 5 Hz) from this tracker's own inputs — players + the rule
// config ids (PolarNight.Bases, in the Twilight SceneDef) + the hole / sword dummies and warns (Polar.Holes.cs), the scan's rule buffs with their start converted once
// (StableTickFromServer − bias, 0 = not convertible yet), self = the local player, clock = Environment.TickCount64. Core
// death = HP 0 (BcBossHpZero, framework vitals). Phases I / II pay one entity loop.
// Outputs: rows → Upsert (Detail + the MsRow extras), cards → the shared MsCard slots, map → MsRegion.
internal sealed partial class MechanicCalloutTracker
{
    internal const string PnGroup = "Polar Night";

    private readonly PolarNight _pn = new();
    private readonly MsFrame _pnFrame = new();
    private static readonly HashSet<int> PnBaseSet = new(PolarNight.Bases), PnBuffSet = new(PolarNight.BuffIds);
    private Action<string>? _pnLog;

    private void ResetPolar() { _pn.Reset(); _pnWarnSent = 0; DetachPolarHits(); }   // _teWarnSeq restarts with it (ResetTwilight)

    // TwilightRows (Rules.Twilight.cs), after MidnightRows — which has just published or cleared the shared card slots.
    private void PolarRows(long now)
    {
        if (!FillPolarFrame(now)) { if (_pn.Active) _pn.Reset(); DetachPolarHits(); return; }
        AttachPolarHits();                                   // Polar.Holes.cs
        _pn.Log = McDiag.Logs ? (_pnLog ??= s => McDiag.Info($"[MechPolar] {MjClock()} {s}")) : null;
        _pn.Tick(_pnFrame);
        foreach (var r in _pn.Rows) PnUpsert(r, r.Start);
        if (_pn.Cards.Count > 0) PublishMsCards(_pn.Cards, -1);
    }

    private void PnUpsert(MsRow r, long startTick)
    {
        long dur = r.End > r.Start ? r.End - r.Start : 0;
        var a = Upsert(r.Key, PnGroup, r.Label, r.Color, r.Order, 0, dur, dur > 0 ? startTick : 0);
        a.Detail = r.Detail; a.Outline = r.Outline; a.Seg = r.Seg; a.Bar = r.Bar; a.Right = r.Right;
    }

    private bool FillPolarFrame(long now)
    {
        var f = _pnFrame;
        f.Clear();
        f.Now = now; f.Replay = false; f.Self = 0;
        f.Name = _msName ??= NameFor;
        long local = _services.CombatSnapshot.LocalEntityId.Value;
        bool boss = false;
        FillPolarEvents(f);                                  // hole / sword casts, warns, hits (Polar.Holes.cs)
        bool holes = _pn.Holes.Count > 0 || _pnNewDummies.Count > 0;
        foreach (var e in _ents.Values)
        {
            long own = 0;
            if (!e.IsPlayer && !PnBaseSet.Contains(e.MonsterId) && !PnDummyEnt(e, out own)) continue;
            bool core = !e.IsPlayer && PolarNight.IsCore(e.MonsterId);
            boss |= core || (!e.IsPlayer && e.MonsterId == PolarNight.Caster);
            if (e.IsPlayer && local != 0 && (e.Uuid >> 16) == (local >> 16)) f.Self = e.Uuid;   // the scan's uuid (no isClient bit)
            f.Ents.Add(new MsEnt { Uuid = e.Uuid, Base = e.IsPlayer ? 0 : e.MonsterId, IsPlayer = e.IsPlayer, HasPos = e.HasPos,
                                   X = e.Pos.x, Z = e.Pos.z, Yaw = e.Facing, Dead = core ? BcBossHpZero(e) : e.IsDead,
                                   Own = own, Tank = holes && e.IsPlayer && PnIsTank(e.Uuid, local) });
        }
        if (!boss) return false;
        f.SelfHp = PnSelfHp(f.Self);
        foreach (var b in _buffs)
        {
            if (!PnBuffSet.Contains(b.BaseId)) continue;
            long st = StableTickFromServer(b.Create);
            f.Buffs.Add(new MsBuff { Target = b.Target, Fire = b.Fire, Id = b.BaseId, Layer = b.Layer,
                                     Start = st > 0 ? st - ClockBiasMs : 0, Dur = b.Dur });
        }
        return true;
    }

    // The local player's HP from the framework vitals (as MsLcHpZero), −1 = not reported yet.
    private long PnSelfHp(long uuid)
    {
        if (uuid == 0) return -1;
        try
        {
            var v = _services.CombatLookup.GetVitals(new Stellar.Abstractions.Domain.EntityId(uuid));
            return v.HasHpObservation && v.MaxHp > 0 ? v.Hp : -1;
        }
        catch { return -1; }
    }

    // ── Minimap ─────────────────────────────────────────────────────────────────────────────────────────────────────
    internal static void PnMapRegions(MinimapView v, PolarNight pn)
    {
        if (!pn.Active) return;
        foreach (var s in pn.Shapes)
        {
            if (s.Kind == MsShapeKind.Line)
            {
                var l = MinimapRegion.Line(s.X, s.Z, s.X2, s.Z2, s.Color, s.W);
                l.Style = 1;                                 // every Polar Night line is a dashed guide
                v.Regions.Add(l);
                continue;
            }
            var r = MsRegion(s);
            if (s.Kind == MsShapeKind.Ring) { r.RInner = s.RIn; r.ClipR = PolarNight.ArenaR; }
            else if (s.Kind == MsShapeKind.Poly) r.Points = s.Pts;
            else if (s.Kind == MsShapeKind.Dart) { r.X2 = s.X2; r.Z2 = s.Z2; }
            else if (s.Kind == MsShapeKind.Text && s.R > 0f) { r.Style = 5; r.ROuter = s.R; }   // R m above the point on screen, kept in the map
            v.Regions.Add(r);
        }
    }
}
