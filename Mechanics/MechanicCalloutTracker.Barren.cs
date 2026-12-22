using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Barren Courtyard (Wasteland Court, 6615) — the LIVE side of the rules in Mechanics/Barren (approved ANALYSIS_6615.md
// mechanics 1–3). Like MechanicCalloutTracker.Midnight.cs, one MsFrame is filled per scan (≈ 5 Hz) from this tracker's own
// inputs: players + the rule config ids (BarrenCourtyard.Bases), the scan's rule buffs with their start converted once
// (StableTickFromServer − bias, 0 = not convertible yet → the rules use their first-seen tick), self = the local player,
// clock = Environment.TickCount64. Plus BcInputs: the Void Mark 884659 effect codes per carrier (McBuffEffectPatch) and
// the resolve time from the game's DBM countdown (McDbmPatch, DbmTable 47013201 + CountCDTime 15 s).
// Outputs: rows → Upsert (target-less, Detail line); cards → the SAME card slots / banners as Midnight Sun (MsCards,
// Plugin.MechanicAlerts.Midnight.cs — the two never share a scene); map → MinimapRegions via BcMapRegions.
internal sealed partial class MechanicCalloutTracker
{
    internal const string BcGroup = "Barren Courtyard";

    private readonly BarrenCourtyard _bc = new();
    private readonly MsFrame _bcFrame = new();
    private readonly BcInputs _bcIn = new();
    private static readonly HashSet<int> BcBaseSet = new(BarrenCourtyard.Bases), BcBuffSet = new(BarrenCourtyard.BuffIds);
    private Action<string>? _bcLog;
    private int  _bcDbmVer = -1;
    private long _bcDbmEnd;

    private void ResetBarren() { _bc.Reset(); _bcDbmVer = -1; _bcDbmEnd = 0; }

    // WastelandBuffRows (Rules.cs) → here, every scan in 6615.
    private void BarrenRows()
    {
        long now = Environment.TickCount64;
        if (!McDbmPatch.Installed) McDbmPatch.Install(_services.Harmony.Create("mechdbm"), _services.Log.Warning);
        if (!FillBarrenFrame(now)) { if (_bc.Active) _bc.Reset(); ClearMidnightCards(); return; }
        _bc.Log = McDiag.Logs ? (_bcLog ??= s => McDiag.Info($"[MechBarren] {MjClock()} {s}")) : null;
        _bc.Tick(_bcFrame, _bcIn);
        foreach (var r in _bc.Rows)
        {
            long dur = r.End > r.Start ? r.End - r.Start : 0;
            var a = Upsert(r.Key, BcGroup, r.Label, r.Color, r.Order, 0, dur, dur > 0 ? r.Start : 0);
            a.Detail = r.Detail;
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
        foreach (var e in _ents.Values)
        {
            if (!e.IsPlayer && !BcBaseSet.Contains(e.MonsterId)) continue;
            if (!e.IsPlayer && (e.MonsterId == BarrenCourtyard.Boss || e.MonsterId == BarrenCourtyard.BossA)) boss = true;
            if (e.IsPlayer && local != 0 && (e.Uuid >> 16) == (local >> 16)) f.Self = e.Uuid;
            f.Ents.Add(new MsEnt { Uuid = e.Uuid, Base = e.IsPlayer ? 0 : e.MonsterId, IsPlayer = e.IsPlayer, HasPos = e.HasPos,
                                   X = e.Pos.x, Z = e.Pos.z, Yaw = e.Facing, Dead = e.IsDead });
        }
        if (!boss && !_bc.Active) { f.Clear(); return false; }
        _bcIn.MarkFx.Clear();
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
        }
        // DBM: re-read only on a new push; a batch carrying the resolve id = its countdown end (server ms → local tick).
        McDbmPatch.GetBatch(out var ids, out long start, out int ver);
        if (ver != _bcDbmVer)
        {
            _bcDbmVer = ver;
            _bcDbmEnd = 0;
            if (Array.IndexOf(ids, BarrenCourtyard.DbmResolve) >= 0)
            {
                long st = StableTickFromServer(start);
                if (st > 0) _bcDbmEnd = st - ClockBiasMs + 15_000;   // DbmTable 47013201 CountCDTime 15 s
            }
        }
        _bcIn.DbmResolveEnd = _bcDbmEnd;
        return true;
    }

    // ── Minimap ─────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The rules' map marks → regions of `v`. Text is ARENA-LOCAL in the painter (origin subtracted here); a Text
    /// with a px lift (W ≠ 0) becomes Style 5 (screen-anchored above / below its point, any map rotation); Line → a plain
    /// Line region (Style 1 = dashed).</summary>
    internal static void BcMapRegions(MinimapView v, BarrenCourtyard bc, float ox, float oz)
    {
        if (!bc.Active) return;
        foreach (var s in bc.Shapes)
        {
            switch (s.Kind)
            {
                case MsShapeKind.Text:
                    v.Regions.Add(new MinimapRegion { Kind = MinimapRegionKind.Text, X = s.X - ox, Z = s.Z - oz, Color = s.Color,
                                                      HalfX = s.Scale, Label = s.Label, Style = s.W != 0f ? 5 : 3,
                                                      ROuter = s.R, WidthPx = s.W });
                    break;
                case MsShapeKind.Line:
                    var l = MinimapRegion.Line(s.X, s.Z, s.X2, s.Z2, s.Color, s.W > 0f ? s.W : 2f);
                    l.Style = s.Dashed ? 1 : 0;
                    v.Regions.Add(l);
                    break;
                case MsShapeKind.Ring:
                    var r = MsRegion(s);
                    r.RInner = s.RIn;
                    v.Regions.Add(r);
                    break;
                default:
                    v.Regions.Add(MsRegion(s));
                    break;
            }
        }
    }
}
