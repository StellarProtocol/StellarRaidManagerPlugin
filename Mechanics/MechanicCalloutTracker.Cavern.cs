using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// Cavern Zero (1931 / 1932) — the LIVE side of the rules in Mechanics/CavernZero (spec _scratch/s4dungeons/cavernzero/SPEC.md). As
// MechanicCalloutTracker.Polar.cs: one MsFrame per scan (≈ 5 Hz) from this tracker's own inputs.
//   players, boss 33951, phantoms 33952, lightshapers 33954, Lockdown dummies 2002400 = the scan (_ents; CavernZero.Bases);
//   dead = live HP for players, framework vitals at HP 0 for the others;
//   buffs on players = the scan; the ember's own 829406 on its scene object (type 3) = the wide scan, once a second. The normal
//     scan never holds type 3, so the ember's place is read here, only while one is up;
//   warns = the raid's warn-start buffer (_teWarns) with this scene's show ids (MirrorWarnGate), pose of the host at the warn;
//     the Lockdown dummy spawns with its warn → the rules take its place from the next scan;
//   boss casts 3395110 / 3395112 = the cast sampler (Casts.cs, 10 Hz);
//   self = the local player, clock = Environment.TickCount64.
// Outputs: rows → Upsert, the card → the shared MsCard slots, map → BuildCavernMap.
internal sealed partial class MechanicCalloutTracker
{
    internal const string CzGroup = "Cavern Zero";

    private readonly CavernZero _cz = new();
    private readonly MsFrame _czFrame = new();
    private static readonly HashSet<int>  CzBuffSet = new(CavernZero.BuffIds), CzCastSet = new(CavernZero.CastSkills);
    private static readonly HashSet<long> CzWarnShows = new(CavernZero.WarnShows);
    private Action<string>? _czLog;
    private int  _czWarnSent;
    private long _czCastSent;

    private void ResetCavern() { _cz.Reset(); _czWarnSent = 0; _czCastSent = _castSeqN; }   // _teWarnSeq restarts too (ResetTwilight)

    // ApplyRules, every scan in 1931 / 1932.
    private void CavernRows()
    {
        FillCavernFrame(Environment.TickCount64);
        _cz.Log = McDiag.Logs ? (_czLog ??= s => McDiag.Info($"[MechCavern] {MjClock()} {s}")) : null;
        _cz.Tick(_czFrame);                                  // also without a boss: a short gap must not lose a Lockdown
        foreach (var r in _cz.Rows) CzUpsert(r, r.Start);
        PublishMsCards(_cz.Cards, -1);                       // Midnight.cs: the shared card slots
    }

    private void CzUpsert(MsRow r, long startTick)
    {
        long dur = r.End > r.Start ? r.End - r.Start : 0;
        Upsert(r.Key, CzGroup, r.Label, r.Color, r.Order, 0, dur, dur > 0 ? startTick : 0).Detail = r.Detail;
    }

    private void FillCavernFrame(long now)
    {
        var f = _czFrame;
        f.Clear();
        f.Now = now; f.Replay = false; f.Self = 0;
        f.Name = _msName ??= NameFor;
        long local = _services.CombatSnapshot.LocalEntityId.Value;
        foreach (var e in _ents.Values)                      // the scene def scans players + CavernZero.Bases only
        {
            if (e.IsPlayer && local != 0 && (e.Uuid >> 16) == (local >> 16)) f.Self = e.Uuid;   // the scan's uuid (no isClient bit)
            f.Ents.Add(new MsEnt { Uuid = e.Uuid, Base = e.IsPlayer ? 0 : e.MonsterId, IsPlayer = e.IsPlayer, HasPos = e.HasPos,
                                   X = e.Pos.x, Z = e.Pos.z, Yaw = e.Facing,
                                   Dead = e.IsPlayer ? e.IsDead : e.MonsterId != CavernZero.LdHost && BcBossHpZero(e) });
        }
        foreach (var b in _buffs)
        {
            if (!CzBuffSet.Contains(b.BaseId)) continue;
            if (b.BaseId == CavernZero.BEmber) { AddEmber(f, b.Target); continue; }
            long st = StableTickFromServer(b.Create);
            f.Buffs.Add(new MsBuff { Target = b.Target, Fire = b.Fire, Id = b.BaseId, Layer = b.Layer,
                                     Start = st > 0 ? st - ClockBiasMs : 0, Dur = b.Dur });
        }
        for (int i = 0; i < _teWarns.Count; i++)
        {
            var w = _teWarns[i];
            if (w.Seq <= _czWarnSent) continue;
            _czWarnSent = w.Seq;
            f.Warns.Add(new MsWarn { Seq = w.Seq, Show = w.Show, Host = w.Host, Tick = w.Tick, HasPos = w.HasPos, X = w.X, Z = w.Z, Yaw = w.Yaw });
        }
        foreach (var c in _casts)
        {
            if (c.Seq <= _czCastSent) continue;
            _czCastSent = c.Seq;
            if (CzCastSet.Contains(c.SkillId)) f.Casts.Add(new MsCast { Seq = c.Seq, Caster = c.Caster, Skill = c.SkillId, Tick = c.Tick });
        }
    }

    // ≤ 2 at a time, for seconds: one entity lookup + position read per scan each. Not readable = still counted, not drawn.
    private void AddEmber(MsFrame f, long uuid)
    {
        var e = new MsEnt { Uuid = uuid, Base = CavernZero.Ember, Yaw = float.NaN };
        var obj = GetEntity(uuid);
        if (obj == null) return;                             // gone since the last wide pass
        if (TryReadPos(obj, out var p, out _) && !(p.x == 0f && p.y == 0f && p.z == 0f)) { e.HasPos = true; e.X = p.x; e.Z = p.z; }
        f.Ents.Add(e);
    }

    // ── Minimap ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private bool BuildCavernMap()
    {
        ClearMap();
        var spec = MinimapArenas.Cavern;
        if (!(_hasLocalPos && spec.InGate(_localPos.x, _localPos.y, _localPos.z))) return false;
        CzMap(_map, _cz);
        AddDots(e => InSpecArena(spec, e), e => e.MonsterId == CavernZero.Boss ? 3 : -1);
        return true;
    }

    /// <summary>Arena + the rules' marks (live and replay).</summary>
    internal static void CzMap(MinimapView v, CavernZero cz)
    {
        MinimapArenas.Cavern.Apply(v);
        v.ClampR = v.MsClipR = CavernZero.ViewR;
        foreach (var s in cz.Shapes)
        {
            MinimapRegion r;
            if (s.Kind == MsShapeKind.Line)
            {
                r = MinimapRegion.Line(s.X, s.Z, s.X2, s.Z2, s.Color, 2f);
                r.Style = s.Dashed ? 1 : 3;
            }
            else if (s.Kind == MsShapeKind.Dot)
            {
                r = MinimapRegion.Disc(s.X, s.Z, 1f, s.Color);
                r.Style = 7; r.HalfX = s.R;                  // fixed-px marker disc
            }
            else
            {
                r = MsRegion(s);
                if (s.Kind == MsShapeKind.Text && s.Faint) r.Style = 6;   // centred on its disc, no dark rim
            }
            v.Regions.Add(r);
        }
    }
}
