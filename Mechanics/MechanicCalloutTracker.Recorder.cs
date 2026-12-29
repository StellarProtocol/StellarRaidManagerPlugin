using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Stellar.RaidManager;

// Mechanic Recorder — session layer (Developer Mode only; ported from the Experiment diagnostics lab, minus its
// "auto-record in any dungeon" option — the session line keeps "auto":false so the JSONL format is unchanged). Captures a dungeon's raw mechanic signals (entities, positions, buffs with
// effect ids, monster casts, party markers, user marks) to a JSON Lines file for offline analysis
// (tools/mechrec_analyze.py) and for authoring new callout tables / minimap arenas.
//
// It's a tracker partial so it REUSES the tracker's cached reflection (entity walk, BaseId, model positions, buff
// lists, current skill, names, marker walk, McBuffEffectPatch ids), but runs its OWN 200 ms tick in ANY scene and
// only while recording. Output: <plugin data folder>/mechrec/mechrec_<sceneId>_<yyyyMMdd_HHmmss>_<mech|replay>.jsonl.gz,
// written by MechRecWriter's background thread (gzip-compressed there; the game thread only enqueues finished low-volume
// lines and small value records for the high-volume events; local file only, no network).
// Two modes (approved prototype rm-recorder-modes.html, 2026-12-17), picked before Start (locked while recording):
//   Mech   — compact, for mechanic development: what a mechanic does (see the Recorder.Tick.cs header for the exact cut).
//   Replay — everything the client has, for an accurate replay: all buffs, player objects, no 80 m limit, player casts,
//            HP + shield, damage / heal hits.
//
// Every line: {"t": ms since start, "srv": CombatSnapshot.ServerNowMs, "ev": "<type>", ...}. Event types and their
// fields are listed in RecorderTick (Recorder.Tick.cs: entities incl. bullets, positions, buffs, casts, markers),
// Recorder.Warn.cs (warn / warn_fb / tip — ground telegraphs + tip calls via McWarnPatch) and the analyzer's docstring.
internal sealed partial class MechanicCalloutTracker
{
    private MechRecWriter? _rec;
    private IDisposable? _recTickSub, _recVitalsSub;
    private readonly Stopwatch _recClock = new();
    private int _recScene, _recMarkNo;
    private long _recEvents;
    private double _recTickMsAvg;
    private string _recFolder = "";

    public bool   Recording => _rec != null;
    // The mode for the NEXT Start (plugin config mechdev_rec_mode); _recReplay is the running recording's, fixed at Start.
    public bool   ReplayMode { get; set; } = true;
    private bool  _recReplay;
    public string RecordingFile => _rec != null ? System.IO.Path.GetFileName(_rec.Path) : "";

    // Status parts for the developer window (formatted there, only when a part changes).
    public TimeSpan RecordingElapsed => _recClock.Elapsed;
    public long     RecordingEvents  => _recEvents;
    public long     RecordingBytes   => _rec?.Bytes ?? 0;      // on disk = the compressed size
    public string?  RecordingError   => _rec?.Error;
    public double   RecordingTickMs  => _recTickMsAvg;

    public void StartRecording(string folder)
    {
        if (_rec != null) return;
        if (!EnsureApi()) { _services.Log.Warning("[MechRec] api not ready — not recording"); return; }
        _recFolder = folder;
        int scene = ReadSceneId();
        _recReplay = ReplayMode;
        string mode = _recReplay ? "replay" : "mech";
        string file = System.IO.Path.Combine(folder, $"mechrec_{scene}_{DateTime.Now:yyyyMMdd_HHmmss}_{mode}.jsonl.gz");
        _rec = new MechRecWriter(file);
        _recClock.Restart();
        _recEvents = 0; _recMarkNo = 0; _recScene = scene; _recTickMsAvg = 0;
        ResetRecorderState();
        EnsureEffectPatch();
        McBuffEffectPatch.Active = true;                 // capture PlayEffect ids in any scene while recording
        McBuffEffectPatch.RecRaw = RecBuffRaw;           // full BuffInfo / BuffEffect dumps (buff_raw, McBuffEffectPatch.Raw.cs)
        AttachWarnRecorder();                            // ground telegraphs + tips in any scene (Recorder.Warn.cs)

        var sb = Ev("session");
        Kv(sb, "scene", scene); Kv(sb, "sceneName", SceneName(scene));
        Kv(sb, "local", _services.CombatSnapshot.LocalEntityId.Value);
        Kv(sb, "auto", false);                          // auto-record is not ported; kept for the analyzer's format
        Kv(sb, "mode", mode);
        Emit(sb);
        _recTickSub = _services.Framework.Every(TimeSpan.FromMilliseconds(200), RecorderTick);
        _recVitalsSub = _services.Framework.Every(TimeSpan.FromMilliseconds(VitalsMs), RecVitalsTick);   // Recorder.Vitals.cs
        AttachCombatRecorder();                          // Recorder.Combat.cs: deaths (both modes), hits + player skills (Replay)
        _services.Log.Info($"[MechRec] recording ({mode} mode) → {file}");
    }

    public void StopRecording(string reason = "stop")
    {
        if (_rec == null) return;
        _recTickSub?.Dispose(); _recTickSub = null;
        _recVitalsSub?.Dispose(); _recVitalsSub = null;
        DetachWarnRecorder();
        McBuffEffectPatch.RecRaw = null;
        DetachCombatRecorder();
        var sb = Ev("end"); Kv(sb, "reason", reason); Kv(sb, "events", _recEvents + 1); Emit(sb);
        // The background thread drains, finishes the gzip stream (trailer) and closes. Stop doesn't wait; dispose / unload
        // waits up to 2 s so the plugin going away can't cut the .gz short.
        _rec.Close(reason == "dispose" ? 2000 : 0);
        _services.Log.Info($"[MechRec] stopped ({reason}) {_rec.Path} — {_recEvents} events, " +
                           $"{_rec.RawBytes / 1024} KB JSON, {_rec.Bytes / 1024} KB on disk at the last flush{(_rec.Error is { } e ? " — error: " + e : "")}");
        _rec = null;
        _recClock.Stop();
        McBuffEffectPatch.Active = SceneSupported && Enabled;   // back to the tracker's own gating
        ReleaseWarnPatchIfUnused();                             // uninstall the telegraph hook unless the diag still wants it
    }

    // buff_raw: one full BuffInfo / BuffEffect dump (body built by McBuffEffectPatch.Raw.cs, game thread, rare + de-duplicated).
    private void RecBuffRaw(string body)
    {
        if (_rec == null) return;
        var sb = Ev("buff_raw");
        sb.Append(body);
        Emit(sb);
    }

    // "Mark moment" (button / unbound hotkey): a numbered user_mark event.
    public void MarkMoment()
    {
        if (_rec == null) return;
        var sb = Ev("user_mark"); Kv(sb, "n", ++_recMarkNo);
        if (_hasLocalPos) { Kv(sb, "x", _localPos.x); Kv(sb, "y", _localPos.y); Kv(sb, "z", _localPos.z); }
        Emit(sb);
        _rec.Flush();
    }

    public int RecordingMarks => _recMarkNo;
    public int CurrentSceneId => ReadSceneId();

    private string SceneName(int id)
    {
        try { return _services.GameData.World.GetScene(id)?.Name ?? ""; } catch { return ""; }
    }

    // ── JSON building (hand-rolled, invariant culture, compact) ──────────────────────────────────────────────
    private StringBuilder Ev(string type)
    {
        var sb = new StringBuilder(128);
        sb.Append("{\"t\":").Append(_recClock.ElapsedMilliseconds)
          .Append(",\"srv\":").Append(_services.CombatSnapshot.ServerNowMs)
          .Append(",\"ev\":\"").Append(type).Append('"');
        return sb;
    }

    private void Emit(StringBuilder sb)
    {
        if (_rec == null) return;
        sb.Append('}');
        _rec.Enqueue(sb.ToString());
        _recEvents++;
    }

    // High-volume events: a value record, formatted on the writer thread (MechRecWriter.Format.cs). No string here.
    private RecItem Item(RecKind kind)
        => new() { Kind = kind, T = _recClock.ElapsedMilliseconds, Srv = _services.CombatSnapshot.ServerNowMs };

    private void Put(in RecItem item)
    {
        if (_rec == null) return;
        _rec.Enqueue(item);
        _recEvents++;
    }

    private static void Key(StringBuilder sb, string k) => sb.Append(",\"").Append(k).Append("\":");
    private static void Kv(StringBuilder sb, string k, long v) { Key(sb, k); sb.Append(v); }
    private static void Kv(StringBuilder sb, string k, bool v) { Key(sb, k); sb.Append(v ? "true" : "false"); }
    private static void Kv(StringBuilder sb, string k, float v) { Key(sb, k); Num(sb, v); }
    private static void Kv(StringBuilder sb, string k, string v) { Key(sb, k); Str(sb, v); }

    private static void Num(StringBuilder sb, float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) sb.Append("null");
        else sb.Append(v.ToString("0.##", CultureInfo.InvariantCulture));
    }

    private static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        sb.Append('"');
    }

    private static void Ints(StringBuilder sb, string k, int[] v)
    {
        Key(sb, k); sb.Append('[');
        for (int i = 0; i < v.Length; i++) { if (i > 0) sb.Append(','); sb.Append(v[i]); }
        sb.Append(']');
    }

    private static void Pos(StringBuilder sb, Vector3 p, float facing)
    {
        Key(sb, "p"); sb.Append('['); Num(sb, p.x); sb.Append(','); Num(sb, p.y); sb.Append(','); Num(sb, p.z);
        sb.Append(','); Num(sb, facing); sb.Append(']');
    }
}
