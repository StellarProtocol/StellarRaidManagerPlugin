using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Barren Courtyard (Wasteland Court, 6615) — the LIVE side of the rules in Mechanics/Barren (approved ANALYSIS_6615.md
// mechanics 1–7). Like MechanicCalloutTracker.Midnight.cs, one MsFrame is filled per scan (≈ 5 Hz) from this tracker's own
// inputs: players + the rule config ids (BarrenCourtyard.Bases), the scan's rule buffs with their start converted once
// (StableTickFromServer − bias, 0 = not convertible yet → the rules use their first-seen tick), the cast sampler's new rule
// casts (BarrenCourtyard.CastSkills, caster pose at detection), self = the local player, clock = Environment.TickCount64.
// Plus BcInputs: the Void Mark 884659 effect codes per carrier (McBuffEffectPatch), the DBM countdowns (McDbmPatch: Void
// Mark resolve 47013201, Hruga's Shadow 47011901 — both CountCDTime 15 s), the boss shield (.Barren.Shield.cs, only while
// the rules want it) and every 884608 chain tether (its Linking targets + effect ids, McBuffEffectPatch).
// Outputs: rows → Upsert (target-less, Detail line + the MsRow extras: value bar / right text / outline); cards → the SAME
// card slots / banners as Midnight Sun (MsCards, Plugin.MechanicAlerts.Midnight.cs — the two never share a scene); map →
// MinimapRegions via BcMapRegions.
internal sealed partial class MechanicCalloutTracker
{
    internal const string BcGroup = "Barren Courtyard";

    private readonly BarrenCourtyard _bc = new();
    private readonly MsFrame _bcFrame = new();
    private readonly BcInputs _bcIn = new();
    private static readonly HashSet<int> BcBaseSet = new(BarrenCourtyard.Bases), BcBuffSet = new(BarrenCourtyard.BuffIds),
                                         BcCastSet = new(BarrenCourtyard.CastSkills);
    private Action<string>? _bcLog;
    private int  _bcDbmVer = -1;
    private long _bcDbmEnd, _bcHsEnd, _bcCastSent;

    private void ResetBarren() { _bc.Reset(); _bcDbmVer = -1; _bcDbmEnd = _bcHsEnd = 0; _bcCastSent = _castSeqN; ResetBarrenShield(); }

    // WastelandBuffRows (Rules.cs) → here, every scan in 6615.
    private void BarrenRows()
    {
        long now = Environment.TickCount64;
        if (!McDbmPatch.Installed) McDbmPatch.Install(_services.Harmony.Create("mechdbm"), _services.Log.Warning);
        // Nothing left in the scan: a running or boss-down state resets, so the next boss (re-pull, respawn) starts clean.
        if (!FillBarrenFrame(now)) { if (_bc.Active || _bc.BossDown) _bc.Reset(); ClearMidnightCards(); return; }
        _bc.Log = McDiag.Logs ? (_bcLog ??= s => McDiag.Info($"[MechBarren] {MjClock()} {s}")) : null;
        _bc.Tick(_bcFrame, _bcIn);
        foreach (var r in _bc.Rows)
        {
            long dur = r.End > r.Start ? r.End - r.Start : 0;
            var a = Upsert(r.Key, BcGroup, r.Label, r.Color, r.Order, 0, dur, dur > 0 ? r.Start : 0);
            a.Detail = r.Detail;
            a.Bar = r.Bar; a.BarColor = r.BarColor; a.Right = r.Right; a.Outline = r.Outline;
        }
        PublishMsCards(_bc.Cards, -1);                    // Midnight.cs: the shared card slots
    }

    private bool FillBarrenFrame(long now)
    {
        var f = _bcFrame;
        f.Clear();
        f.Now = now; f.Replay = false;
        f.Name = _msName ??= NameFor;
        long local = _services.CombatSnapshot.LocalEntityId.Value;
        f.Self = 0;
        bool boss = false;
        long bossUuid = 0;
        foreach (var e in _ents.Values)
        {
            if (!e.IsPlayer && !BcBaseSet.Contains(e.MonsterId)) continue;
            bool dead = e.IsDead;                         // the scan reads IsDead for players only
            if (!e.IsPlayer && (e.MonsterId == BarrenCourtyard.Boss || e.MonsterId == BarrenCourtyard.BossA))
            {
                boss = true;
                if (bossUuid == 0 || e.MonsterId == BarrenCourtyard.Boss) bossUuid = e.Uuid;
                dead = BcBossHpZero(e);                   // boss killed → the rules clear every Barren row / card / mark
            }
            if (e.IsPlayer && local != 0 && (e.Uuid >> 16) == (local >> 16)) f.Self = e.Uuid;
            f.Ents.Add(new MsEnt { Uuid = e.Uuid, Base = e.IsPlayer ? 0 : e.MonsterId, IsPlayer = e.IsPlayer, HasPos = e.HasPos,
                                   X = e.Pos.x, Z = e.Pos.z, Yaw = e.Facing, Dead = dead });
        }
        if (!boss && !_bc.Active) { f.Clear(); _bcCastSent = _castSeqN; return false; }
        _bcIn.MarkFx.Clear();
        _bcIn.Links.Clear();
        foreach (var b in _buffs)
        {
            if (!BcBuffSet.Contains(b.BaseId)) continue;
            long st = StableTickFromServer(b.Create);
            f.Buffs.Add(new MsBuff { Target = b.Target, Fire = b.Fire, Id = b.BaseId, Layer = b.Layer,
                                     Start = st > 0 ? st - ClockBiasMs : 0, Dur = b.Dur });
            if (b.BaseId == BarrenCourtyard.BMark)
            {
                var fx = EffectIds(b);                    // Rules.Effects.cs (McBuffEffectPatch, the patch's own array)
                if (fx.Length >= 4) _bcIn.MarkFx[b.Target] = fx;
            }
            else if (b.BaseId == BarrenCourtyard.BChain)
            {
                // Near/far tether: its Linking target list + ids, as the patch keeps them (no copy) — TryReadChainOrder.
                long[] tg = b.BuffUuid != 0 && McBuffEffectPatch.TryGetTargets(b.Target, b.BuffUuid, out var t) ? t : Array.Empty<long>();
                _bcIn.Links.Add(new BcLink { Host = b.Target, Fire = b.Fire, BuffUuid = b.BuffUuid, Targets = tg, Fx = EffectIds(b) });
            }
        }
        foreach (var c in _casts)
        {
            if (c.Seq <= _bcCastSent) continue;
            _bcCastSent = c.Seq;
            if (!BcCastSet.Contains(c.SkillId)) continue;
            f.Casts.Add(new MsCast { Seq = c.Seq, Caster = c.Caster, Base = Ent(c.Caster)?.MonsterId ?? 0, Skill = c.SkillId,
                                     Tick = c.Tick, HasPos = c.HasPos, X = c.X, Z = c.Z, Yaw = c.Facing });
        }
        // DBM: re-read only on a new push; a batch carrying an id = its countdown end (server ms → local tick). Both rule
        // countdowns are CountCDTime 15 s (DbmTable 47013201 Voidscar Dissolution / 47011901 Hruga's Shadow — the latter
        // ends at the boss CAST 470119; the raid hit is 15 s after that, which the rules add — this stays the countdown end).
        McDbmPatch.GetBatch(out var ids, out long start, out int ver);
        if (ver != _bcDbmVer)
        {
            _bcDbmVer = ver;
            _bcDbmEnd = _bcHsEnd = 0;
            long st = StableTickFromServer(start);
            if (st > 0)
            {
                if (Array.IndexOf(ids, BarrenCourtyard.DbmResolve) >= 0) _bcDbmEnd = st - ClockBiasMs + 15_000;
                if (Array.IndexOf(ids, BarrenCourtyard.DbmShadow) >= 0) _bcHsEnd = st - ClockBiasMs + 15_000;
            }
        }
        _bcIn.DbmResolveEnd = _bcDbmEnd;
        _bcIn.DbmShadowEnd = _bcHsEnd;
        ReadBarrenShield(now, bossUuid);                  // .Barren.Shield.cs: 2 Hz, only while _bc.WantShield
        return true;
    }

    // Boss at HP ≤ 0 = killed (as MsLcHpZero): framework vitals = the wire mirror of AttrHp / AttrMaxHp, no game object
    // touched, O(1), only for the ≤ 2 boss entities per scan. No HP observation yet → alive.
    private bool BcBossHpZero(McEnt e)
    {
        try
        {
            var v = _services.CombatLookup.GetVitals(new Stellar.Abstractions.Domain.EntityId(e.Uuid));
            return v.HasHpObservation && v.MaxHp > 0 && v.Hp <= 0;
        }
        catch { return false; }
    }

    // ── Minimap ─────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The rules' map marks → regions of `v`. Text is ARENA-LOCAL in the painter (origin subtracted here); a Text
    /// with a px lift (W ≠ 0) becomes Style 5 (screen-anchored above / below its point, any map rotation), a Faint Text
    /// Style 6 (centred on its point, NO dark rim — the order digit inside a near/far crystal); Line → a plain
    /// Line region (Style 1 dashed, 3 strong, 4 dim, 0 plain); a clipped Ring → ClipR = the arena radius (near/far areas).</summary>
    internal static void BcMapRegions(MinimapView v, BarrenCourtyard bc, float ox, float oz)
    {
        if (!bc.Active) return;
        foreach (var s in bc.Shapes)
        {
            switch (s.Kind)
            {
                case MsShapeKind.Text:
                    v.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Text, X = s.X - ox, Z = s.Z - oz, Color = s.Color,
                                                      HalfX = s.Scale, Label = s.Label, Style = s.Faint ? 6 : s.W != 0f ? 5 : 3,
                                                      ROuter = s.R, WidthPx = s.W });
                    break;
                case MsShapeKind.Line:
                    var l = MinimapRegion.Line(s.X, s.Z, s.X2, s.Z2, s.Color, s.W > 0f ? s.W : 2f);
                    l.Style = s.Dashed ? 1 : s.Ghost ? 4 : s.Fill >= 0.8f ? 3 : 0;
                    v.Regions.Add(l);
                    break;
                case MsShapeKind.Ring:
                    var r = MsRegion(s);
                    r.RInner = s.RIn;
                    if (s.Clip) r.ClipR = BarrenCourtyard.ArenaR;
                    v.Regions.Add(r);
                    break;
                default:
                    v.Regions.Add(MsRegion(s));
                    break;
            }
        }
    }
}
