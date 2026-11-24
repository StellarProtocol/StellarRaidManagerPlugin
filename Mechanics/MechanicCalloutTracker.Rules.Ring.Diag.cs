using System;
using System.Globalization;
using System.Linq;

namespace Stellar.RaidManager;

// Developer [MechMinimap] ring / [MechRing] danger + purge / [MechSpin] log lines (Developer Mode + "Mechanic logs",
// McDiag.Logs). Ported from the Experiment copies of Rules.Ring / RingDanger / RingPurge / SpinFan, where they were woven
// into the rule code; here the rules call these one-liners at the same edges, each behind `if (McDiag.Logs)`, so the
// shipped behaviour is untouched. Ring names stay English in the log (Inner / Middle / Outer).
internal sealed partial class MechanicCalloutTracker
{
    private bool _ringModeLogged, _ringCentreLogged;
    private int  _rdLoggedWave, _rdLoggedInside = -1, _rpLoggedCur = -2, _spinLogN;
    private bool _spinFireLogged, _spinInLogged;
    private SpinWave? _spinLogged;

    private void ResetRingDiag()
    {
        _ringModeLogged = _ringCentreLogged = false;
        _rdLoggedWave = 0; _rdLoggedInside = -1; _rpLoggedCur = -2;
        _spinLogged = null; _spinFireLogged = _spinInLogged = false;
    }

    private static string RingNow() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string RingShort(int id) => id switch
    {
        RingInnerId => "Inner", RingMiddleId => "Middle", RingOuterId => "Outer", _ => "?",
    };

    private string RingSeqText() =>
        string.Join(",", _ringWaves.Select(w => !w.Decided ? "…" : w.Safe == 0 ? "?" : RingShort(w.Safe)));

    // ── Rules.Ring.cs ──
    private void LogRingMode()
    {
        if (_ringModeLogged) return;
        _ringModeLogged = true;
        McDiag.Info(SceneId switch
        {
            13021 => $"[MechMinimap] ring difficulty: scene {SceneId} = Clash (live)",
            13022 => $"[MechMinimap] ring difficulty: scene {SceneId} = Brutal (live)",
            13023 => $"[MechMinimap] ring difficulty: scene {SceneId} = Purge (preview → explode)",
            _     => $"[MechMinimap] ring difficulty unknown (scene {SceneId}) — preview rules for the row, live minimap shading",
        });
    }

    private void LogRingReset(bool preview) =>
        McDiag.Info($"[MechMinimap] ring sequence reset ({(preview ? "preview: hold / new preview" : "live: gap / despawn")}) " +
                    $"after [{RingSeqText()}] t={RingNow()}");

    private void LogRingIgnored(McEnt e) =>
        McDiag.Info($"[MechMinimap] ring body {e.MonsterId} ({RingShort(e.MonsterId)}) uuid={e.Uuid} t={RingNow()} after a full " +
                    $"{RingPreviewWaves}-wave preview — not counted (explode phase?) pos={(e.HasPos ? Fmt(e.Pos) : "?")} seq=[{RingSeqText()}]");

    private void LogRingJoin(McEnt e, RingWave w, long now, bool opened)
    {
        long type = (e.Uuid >> 6) & 31;
        McDiag.Info($"[MechMinimap] ring body {e.MonsterId} ({RingShort(e.MonsterId)}) uuid={e.Uuid} t={RingNow()} " +
                    $"{(opened ? "opens" : "joins")} wave #{w.N} (+{now - w.StartTick} ms) type={type} pos={(e.HasPos ? Fmt(e.Pos) : "?")}");
    }

    private void LogRingDecide(RingWave w, int distinctIds) =>
        McDiag.Info($"[MechMinimap] ring wave #{w.N} bodies=[{string.Join(",", w.Ids.Select(RingShort))}] " +
                    $"safe={(w.Safe == 0 ? "?" : RingShort(w.Safe))} " +
                    $"({(distinctIds == 2 ? "decided: pair → missing ring is safe" : distinctIds >= 3 ? "UNDECIDED: all 3 rings spawned" : "UNDECIDED: lone ring id")}) " +
                    $"t={RingNow()} seq=[{RingSeqText()}]");

    private void LogRingCentre()
    {
        if (_ringCentreLogged) return;
        _ringCentreLogged = true;
        McDiag.Info("[MechMinimap] ring band skipped: no ring body near world (0,0) — ring centre unknown in our coords");
    }

    // ── Rules.RingDanger.cs (+ Purge steps): enter / leave / explode edges of the armed window ──
    private void LogRingDangerTick(long now, bool exploded)
    {
        if (_rdWave == 0) return;
        float r = _hasLocalPos ? MathF.Sqrt(_localPos.x * _localPos.x + _localPos.z * _localPos.z) : -1f;
        string rText = r < 0f ? "?" : F1(r);
        string wave = _rdStep > 0 ? $"wave #{_rdWave} (purge step {_rdStep}/{RingPreviewWaves})" : $"wave #{_rdWave}";
        string sets = $"danger=[{string.Join(",", _rdDanger.Select(RingShort))}] safe={RingShort(_rdSafe)}";
        if (exploded)
        {
            McDiag.Info($"[MechRing] explode {wave} local r={rText} inDanger={RingLocalInDanger()} {sets}");
            _rdLoggedInside = -1;
            return;
        }
        int inside = RingLocalInDanger() ? 1 : 0;
        if (_rdLoggedWave == _rdWave && inside == _rdLoggedInside) return;
        _rdLoggedWave = _rdWave; _rdLoggedInside = inside;
        McDiag.Info($"[MechRing] danger {(inside == 1 ? "enter" : "leave")} {wave} r={rText} {sets}");
    }

    // ── Rules.RingPurge.cs: the current step changed / the sequence ended ──
    private void LogPurgeStep(long now)
    {
        if (_rpCur == _rpLoggedCur) return;
        _rpLoggedCur = _rpCur;
        if (_rpCur < 0)
        {
            if (_rpSteps.Count > 0) McDiag.Info($"[MechRing] purge: all {_rpSteps.Count} known step(s) exploded t={RingNow()}");
            return;
        }
        var s = _rpSteps[_rpCur];
        McDiag.Info($"[MechRing] purge step {_rpCur + 1}/{RingPreviewWaves} wave #{s.N} safe={(s.Safe == 0 ? "?" : RingShort(s.Safe))} " +
                    $"explode in {s.StartTick + RingPurgeExplodeMs - now} ms danger=[{string.Join(",", s.Danger.Select(RingShort))}] t={RingNow()}");
    }

    private void LogPurgeEnd() =>
        McDiag.Info($"[MechRing] purge sequence over: all {_rpSteps.Count} step(s) exploded — row, step numbers and bands cleared t={RingNow()}");

    // ── Rules.SpinFan.cs: wave start / fire / local wedge enter-leave / stop dummy ──
    private void LogSpin(long now)
    {
        var s = _spin;
        if (s == null) return;
        if (!ReferenceEquals(s, _spinLogged))
        {
            _spinLogged = s; _spinFireLogged = false; _spinInLogged = false; _spinLogN++;
            McDiag.Info($"[MechSpin] wave #{_spinLogN} start ({(s.Dir > 0 ? "yaw+ / clockwise" : "yaw- / counter-clockwise")}) " +
                        $"T0 create={s.Create} seen=+{(now - s.T0) / 1000f:0.00}s centre=({F1(s.Cx)},{F1(s.Cz)}) pred stop={SpinF(s.PredYaw)}");
        }
        if (!_spinFireLogged && now >= s.FireTick)
        {
            _spinFireLogged = true;
            McDiag.Info($"[MechSpin] wave #{_spinLogN} fire at +{(now - s.T0) / 1000f:0.00}s ({(s.Stopped ? "real stop" : "FALLBACK stop")}) " +
                        $"local in wedge={LocalSpinDanger} shape yaw={SpinF(s.ShapeYaw)}");
        }
        else if (now < s.FireTick && LocalSpinDanger != _spinInLogged)
        {
            _spinInLogged = LocalSpinDanger;
            McDiag.Info($"[MechSpin] wave #{_spinLogN} local {(LocalSpinDanger ? "ENTER" : "leave")} wedge shape yaw={SpinF(s.ShapeYaw)} " +
                        $"({(s.Stopped ? "actual" : "predicted")}) at +{(now - s.T0) / 1000f:0.00}s");
        }
    }

    private void LogSpinStop(long uuid, float yaw, long now)
    {
        var s = _spin;
        if (s == null) return;
        McDiag.Info($"[MechSpin] wave #{_spinLogN} STOP dummy={uuid} at +{(now - s.T0) / 1000f:0.00}s (const {SpinFanStopSec:0.0}) " +
                    $"yaw={SpinF(yaw)} pred={SpinF(s.PredYaw)}");
    }

    private static string SpinF(float v) => float.IsNaN(v) ? "?" : v.ToString("0.0", CultureInfo.InvariantCulture);
}
