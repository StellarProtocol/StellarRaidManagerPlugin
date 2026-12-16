using System;

namespace Stellar.RaidManager;

// Pacman (Summon Giant Scissors 3395171 — players call it "Pacman", spec): marks 829524 (mark 1) / 829525 (mark 2) on two
// players for 4 s; at the mark end giant scissors (dummy 2002414) drop on each marked spot and cut a 270° fan r 15
// (warn 339515901) 0.98 s later. Carry it away from the group; the open 90° slice is safe.
//   Row "Pacman" (both names) counting to the drop, then "Pacman · Fires" for the 0.98 s (two-phase row, approved).
//   Minimap: per mark the fan follows its player (dashed) until the drop, then stays solid at the drop spot until it fires.
// ⚠️ FAN DIRECTION (spec, NOT verified): the fan is drawn from the LIVE warn's host yaw with the game's own sector-warn
// convention — sector CENTRED on the facing (like the boss's Frontal Cleave), the notch behind it. Before the drop no warn
// exists yet, so the fan uses the recorded dummy yaw (mark 1 = 0°, mark 2 = 180°) under the same convention; the live
// warn yaw replaces it at the drop. Developer Mode logs both ([MechTwilight] pacman …) to verify in game.
internal sealed partial class MechanicCalloutTracker
{
    private struct TePac { public long Target, Create, End, Fire; public bool Live, Dropped, HasYaw, HasPos, SeenThisScan; public float X, Z, Yaw; }
    private readonly TePac[] _tePac = new TePac[2];
    private long _tePacCast;          // create tick of the current cast's first mark (0 = none)
    private int  _tePacWarnSeq;       // warn watermark (each fan warn matched once)

    /// <summary>The local player's Pacman mark (1 / 2) this scan, 0 = none — the on-me card caption.</summary>
    public int TwilightPacMark { get; private set; }

    private void ResetTwilightPacman() { _tePac[0] = default; _tePac[1] = default; _tePacCast = 0; _tePacWarnSeq = 0; }

    private void TwilightPacmanRows(long now)
    {
        _tePac[0].SeenThisScan = _tePac[1].SeenThisScan = false;
        foreach (var b in _buffs)
        {
            if ((b.BaseId != TePac1Buff && b.BaseId != TePac2Buff) || Ent(b.Target) is not { IsPlayer: true } p) continue;
            int slot = b.BaseId == TePac1Buff ? 0 : 1;
            long ct = MjBuffTick(b, now);
            if (_tePacCast == 0 || ct - _tePacCast > TePacCastMs) { ResetTwilightPacmanCast(); _tePacCast = ct; }
            ref var m = ref _tePac[slot];
            if (!m.Live || m.Target != b.Target || m.Create != ct)
            {
                m = new TePac { Target = b.Target, Create = ct, Live = true, Yaw = float.NaN };
                m.End = ct + (b.Dur > 0 ? b.Dur : (long)(TePacMarkSec * 1000f));
                m.Fire = m.End + (long)(TePacFireSec * 1000f);
            }
            m.SeenThisScan = true;
            if (!m.Dropped && p.HasPos) { m.X = p.Pos.x; m.Z = p.Pos.z; m.HasPos = true; }
        }
        TePacMatchWarns(now);
        long t0 = 0, fire = 0;
        TwilightPacMark = 0;
        for (int i = 0; i < 2; i++)
        {
            ref var m = ref _tePac[i];
            if (!m.Live) continue;
            // Mark gone at (or just before) its end and no warn yet → dropped at the last spot.
            if (!m.Dropped && !m.SeenThisScan && now >= m.End - 300) m.Dropped = true;
            if (now >= m.Fire + 300) { m.Live = false; continue; }
            if (t0 == 0 || m.Create < t0) t0 = m.Create;
            if (fire == 0 || m.Fire < fire) fire = m.Fire;
            if (MjIsLocal(m.Target)) TwilightPacMark = i + 1;
        }
        if (t0 == 0 || now >= fire) return;
        var a = Upsert(TeKeyPacman, TeGroup, "Pacman", 5, 300, 0, Math.Max(1, fire - t0), t0);
        a.PhaseSplitSec = TePacFireSec; a.Phase1 = ""; a.Phase2 = "rm.mech.te.fires";
        for (int i = 0; i < 2; i++) if (_tePac[i].Live) AddTarget(a, _tePac[i].Target);
    }

    private void ResetTwilightPacmanCast() { _tePac[0] = default; _tePac[1] = default; }

    // Each fan warn (339515901 on a scissors dummy) → the live mark whose last spot is nearest (≤ TePacJoinM), else the
    // mark whose end is nearest in time (dummy not positioned yet). Pins the drop spot, the live yaw and the fire tick.
    private void TePacMatchWarns(long now)
    {
        for (int k = 0; k < _teWarns.Count; k++)
        {
            var w = _teWarns[k];
            if (w.Seq <= _tePacWarnSeq || w.Show != TeWPacman) continue;
            TeResolvePose(ref w);
            int best = -1; float bestD = TePacJoinM; long bestT = long.MaxValue;
            for (int i = 0; i < 2; i++)
            {
                var m = _tePac[i];
                if (!m.Live || m.HasYaw) continue;
                if (w.HasPos && m.HasPos)
                {
                    float d = MjDist(w.X, w.Z, m.X, m.Z);
                    if (d <= bestD) { bestD = d; best = i; }
                }
                else if (best < 0 || !w.HasPos)
                {
                    long dt = Math.Abs(w.Tick - m.End);
                    if (dt < bestT && dt < 2000) { bestT = dt; best = i; }
                }
            }
            if (best < 0) continue;
            ref var mk = ref _tePac[best];
            mk.Dropped = true; mk.Fire = w.Tick + (long)(TePacFireSec * 1000f);
            if (w.HasPos) { mk.X = w.X; mk.Z = w.Z; mk.HasPos = true; }
            if (!float.IsNaN(w.Yaw)) { mk.Yaw = w.Yaw; mk.HasYaw = true; }
            if (McDiag.Logs)
                TeLog($"pacman mark {best + 1} dropped at ({MjF1(mk.X)},{MjF1(mk.Z)}) warn yaw={(mk.HasYaw ? MjF1(mk.Yaw) : "?")} " +
                      $"(default {MjF1(TePacYawDefault[best])}) → fan centred on the yaw, safe notch at yaw+180 — check in game");
        }
        _tePacWarnSeq = _teWarnSeq;
    }

    // Yaw the fan is drawn around: the live warn yaw once known, else the recorded default of its mark slot.
    private float TePacYaw(int slot) => _tePac[slot].HasYaw ? _tePac[slot].Yaw : TePacYawDefault[slot];
}
