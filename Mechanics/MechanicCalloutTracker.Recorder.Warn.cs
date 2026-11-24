using System;
using System.Text;
using UnityEngine;

namespace Stellar.RaidManager;

// Mechanic Recorder — ground-warning telegraphs + tip calls (McWarnPatch's hooks), in ANY scene while recording.
// The hook is installed on recording start (not only on the first raid poll); its sinks are set here and cleared on
// stop. McWarnPatch's own [MechWarn] LOG stays raid-only and rate-limited (McWarnPatch.Active) — these events are
// neither: every call becomes one line. Postfix → sink runs on the game thread, so it only formats + enqueues
// (MechRecWriter's background thread does the IO). Events:
//   warn {show, cat, host, hostBase, from, fromBase, tp:[[x,y,z],...], tid:[...], delay:[...], dur, clip?, shape?}
//        ZWarningEffectShowInfo.Init. tp = raw target positions (Unity world space = the recorder's `pos` frame);
//        dur = WarningEffectData.BaseShare.duration (s; ring bodies read 5.0), clip = ShowInfo.ClipDurationTime (s);
//        shape = Share2 [WarningType, CircleRange, LineWidth, SectorRange, SectorNum]; *Base = BaseId (players/0 → 0).
//        Size (added 2026-11-24, all optional — older captures lack them): face/fixRot = Share2 FaceToTarget/FixRot
//        (0/1), tgtType = warningTargetType, wcount = WarningCount (with shape); scale/offset = ShowInfo scale_/offset_
//        [x,y,z] (scale_ = the real world size, Boss-Telegraph-Geometry.md); pos [x,y,z] + yaw = caster pose at Init.
//   warn_fb {host, show, cat}   — NormalShowComp.warningEffect fallback, only while Init has never fired (AOT-inline tell)
//   tip {id}                    — CallLuaBridge.ShowTips configId (MessageTable; C#→Lua only, Lua-side banners missed)
internal sealed partial class MechanicCalloutTracker
{
    private void AttachWarnRecorder()
    {
        try { EnsureWarnPatch(); }
        catch (Exception ex) { _services.Log.Warning($"[MechRec] warn hook install failed: {ex.Message}"); return; }
        McWarnPatch.RecInit = RecWarn;
        McWarnPatch.RecFallback = RecWarnFallback;
        McWarnPatch.RecTip = RecTip;
    }

    private static void DetachWarnRecorder()
    {
        McWarnPatch.RecInit = null; McWarnPatch.RecFallback = null; McWarnPatch.RecTip = null;
    }

    private void RecWarn(WarnRecord w)
    {
        if (_rec == null) return;
        var sb = Ev("warn");
        Kv(sb, "show", w.ShowId); Kv(sb, "cat", w.Cat);
        Kv(sb, "host", w.Host); Kv(sb, "hostBase", RecBaseOf(w.Host));
        Kv(sb, "from", w.From); Kv(sb, "fromBase", RecBaseOf(w.From));
        Key(sb, "tp"); sb.Append('[');
        for (int i = 0; i < w.Tp.Length; i++)
        {
            if (i > 0) sb.Append(',');
            var p = w.Tp[i];
            sb.Append('['); Num(sb, p.x); sb.Append(','); Num(sb, p.y); sb.Append(','); Num(sb, p.z); sb.Append(']');
        }
        sb.Append(']');
        Key(sb, "tid"); sb.Append('[');
        for (int i = 0; i < w.Tid.Length; i++) { if (i > 0) sb.Append(','); sb.Append(w.Tid[i]); }
        sb.Append(']');
        Key(sb, "delay"); sb.Append('[');
        for (int i = 0; i < w.Delay.Length; i++) { if (i > 0) sb.Append(','); Num(sb, w.Delay[i]); }
        sb.Append(']');
        Kv(sb, "dur", w.Dur);
        if (!float.IsNaN(w.Clip)) Kv(sb, "clip", w.Clip);
        if (w.Shape >= 0)
        {
            Key(sb, "shape"); sb.Append('[').Append(w.Shape).Append(','); Num(sb, w.Circle); sb.Append(',');
            Num(sb, w.Line); sb.Append(','); Num(sb, w.Sector); sb.Append(',').Append(w.SecNum).Append(']');
            if (w.Face >= 0) Kv(sb, "face", w.Face);
            if (w.FixRot >= 0) Kv(sb, "fixRot", w.FixRot);
            Kv(sb, "tgtType", w.TgtType); Kv(sb, "wcount", w.WCount);
        }
        if (w.Scale is { } sc) Vec(sb, "scale", sc);
        if (w.Offset is { } of) Vec(sb, "offset", of);
        // Caster pose at Init (from, else host) — the anchor scale_/offset_ apply to. One live read at most, only
        // while recording.
        var pose = SizePose(w.From != 0 ? w.From : w.Host);
        if (pose.Ok) { Vec(sb, "pos", pose.Pos); if (!float.IsNaN(pose.Yaw)) Kv(sb, "yaw", pose.Yaw); }
        Emit(sb);
    }

    private static void Vec(StringBuilder sb, string k, Vector3 v)
    {
        Key(sb, k); sb.Append('['); Num(sb, v.x); sb.Append(','); Num(sb, v.y); sb.Append(','); Num(sb, v.z); sb.Append(']');
    }

    private void RecWarnFallback(long host, long showId, int cat)
    {
        if (_rec == null) return;
        var sb = Ev("warn_fb"); Kv(sb, "host", host); Kv(sb, "hostBase", RecBaseOf(host)); Kv(sb, "show", showId); Kv(sb, "cat", cat);
        Emit(sb);
    }

    private void RecTip(int id)
    {
        if (_rec == null) return;
        var sb = Ev("tip"); Kv(sb, "id", id); Emit(sb);
    }

    // BaseId of a telegraph host/caster: the recorder's per-uuid cache first (no reflection), else one live read.
    // Players and unknown/out-of-AOI uuids → 0.
    private int RecBaseOf(long uuid)
    {
        if (uuid == 0 || ((uuid >> 6) & 31) == EntChar) return 0;
        if (_recEnts.TryGetValue(uuid, out var re) && re.BaseId != 0) return re.BaseId;
        try
        {
            var ent = re?.Obj ?? GetEntity(uuid);
            return ent != null ? ReadMonsterId(ent) : 0;
        }
        catch { return 0; }
    }
}
