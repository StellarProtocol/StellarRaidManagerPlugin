using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// ── Mechanic Replay › Boss & adds: the BORN skill (MonsterTable.BornSkillId) played at the actor's spawn ──────────────
//
// User 12-20: the Phantom aura "is not like this". The game plays a monster's born skill CLIENT-SIDE at spawn, so it never
// appears in a recording as a `cast`. Twilight's Edge Phantom 33962: BornSkillId 3395169 → effect id 339516901 (show data:
// clip `as_npc_m_middle_weakwalk` repeated + many `effect/boss/lapuxisi/p_fx_lampsis_xuli` @root_point + `p_fx_lampsis_bigrune`)
// — most likely the golden aura they walk in with (static research 12-20, NOT seen in game yet).
// What plays, from the data alone (Rule 12): RpSkShowOf(born skill) (PlayerSkills.cs — SkillEffectId key via RpSkEffectId,
// actions + the skill core's EEffect list) + each action clip's show data (SkillFx.cs RpCfxOf), de-duplicated by
// path + attach, loop entries first, ≤ RpBornFx per actor. Clip = the first action clip, held for the show's TotalMs.
//   • fired once per model life, at the first tick the model is placed:
//       playing AND ≤ RpBornLateMs after the recorded spawn → full play: clip + every effect at spawn + its start;
//       otherwise (a seek into the actor's life, paused) → only the LOOP effects, from now — the aura is there, no burst.
//   • loop = BaseShare.IsLoop or a path ending in "_loop" → lives until the actor's recorded despawn; others their own
//     duration (SkillFx.cs RpCfxLife), skipped beyond RpCfxRange from the camera (loops never — they are the aura).
//   • a seek back before the fire time re-arms it (its effects leave the pool by the same rule, SkillFx.cs RpCfxTick).
//   • the clip name contains "walk" → it also becomes that actor's locomotion clip while it moves (Actors.Anim.cs
//     RpActWalkClipCode; idle stays EAnimBase idle). The clip plays at its authored speed; INFERRED that it loops.
// Pool, gates and clears are SkillFx.cs's (≤ RpCfxMax shared with the casts, "Boss & adds" / "NPCs & pets", Unload,
// model release → RpCfxDropModel, Hide town keep). Performance (§7): resolved once per skill id (cold, cached); the per
// tick cost is two int compares per placed actor.
public sealed partial class Plugin
{
    private const int RpBornLateMs = 1000, RpBornFx = 4, RpActWalkClipCode = -2;

    private sealed class RpBorn
    {
        public string Clip = "";
        public bool Walk;
        public int TotalMs;
        public RpDbFx[] Fx = RpDbNone;
        public int[] At = Array.Empty<int>();                  // each effect's clip start in the show (ms)
    }
    private readonly Dictionary<int, RpBorn?> _rpBorn = new();  // born skill id → what it plays (null = nothing)

    private void RpActBorn(RpActor a, int t)
    {
        if (a.BornSkill <= 0 || a.Model == null || !a.Placed) return;
        if (a.BornAt >= 0)
        {
            if (t < a.BornAt - 500) a.BornAt = -1;             // seek back before it: re-arm
            return;
        }
        var b = RpBornOf(a.BornSkill, a.Ent.Base);
        bool fresh = _rpPlaying && t - a.Ent.SpawnT <= RpBornLateMs && t >= a.Ent.SpawnT;
        a.BornAt = fresh ? a.Ent.SpawnT : t;
        if (b == null) return;
        if (b.Walk) a.WalkClip = b.Clip;
        byte kind = a.Npc ? RpCfxKindNpc : RpCfxKindActor;
        double end = Math.Max(a.BornAt + RpCfxMinMs, (double)a.Ent.DespawnT);
        for (int i = 0; i < b.Fx.Length; i++)
        {
            var d = b.Fx[i];
            bool loop = RpBornLoop(d);
            if (!fresh && !loop) continue;
            double s = fresh ? a.Ent.SpawnT + b.At[i] + Math.Max(0, d.StartMs) : t;
            if (!loop && RpCfxFar(a.Last)) { _rpCfxFar++; continue; }
            if (!RpCfxAdd(a.Model, d, s, loop ? end : s + RpCfxLife(d), b.Clip, kind)) break;
        }
        if (!fresh || b.Clip.Length == 0) return;
        try
        {
            _rpActClip!(a.Model, b.Clip);
            a.CastUntil = a.Ent.SpawnT + b.TotalMs;
            a.AnimSent = -1;                                   // locomotion re-sent when the clip is over
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] born skill clip '{b.Clip}' failed: {ex.InnerException?.Message ?? ex.Message}"); }
    }

    private static bool RpBornLoop(RpDbFx d) => d.Loop || d.Path.EndsWith("_loop", StringComparison.OrdinalIgnoreCase);

    // Cold: once per born skill id (hit or miss cached), logged once.
    private RpBorn? RpBornOf(int skill, int monster)
    {
        if (_rpBorn.TryGetValue(skill, out var hit)) return hit;
        RpBorn? b = null;
        string why = "";
        try
        {
            var show = RpSkShowOf(skill, force: true);
            if (show == null) why = "no show data";
            else
            {
                var fx = new List<(RpDbFx D, int At)>();
                foreach (var d in show.Fx) fx.Add((d, 0));                         // skill core EEffect list (times from the cast)
                for (int i = 0; i < show.Clips.Length; i++)
                    foreach (var d in RpCfxOf(show.Clips[i])) fx.Add((d, show.StartMs[i]));   // clip show data
                var keep = new List<(RpDbFx D, int At)>();
                foreach (var f in fx)
                {
                    bool dup = false;
                    foreach (var k in keep) if (k.D.Path == f.D.Path && k.D.Point == f.D.Point) { dup = true; break; }
                    if (!dup) keep.Add(f);
                }
                // Loops first (the persistent aura must not be crowded out), then by start.
                keep.Sort((x, y) => RpBornLoop(x.D) != RpBornLoop(y.D) ? (RpBornLoop(x.D) ? -1 : 1) : (x.At + x.D.StartMs).CompareTo(y.At + y.D.StartMs));
                if (keep.Count > RpBornFx) keep.RemoveRange(RpBornFx, keep.Count - RpBornFx);
                string clip = show.Clips.Length > 0 ? show.Clips[0] : "";
                if (clip.Length > 0 || keep.Count > 0)
                {
                    b = new RpBorn { Clip = clip, TotalMs = show.TotalMs, Walk = clip.Contains("walk", StringComparison.OrdinalIgnoreCase),
                                     Fx = new RpDbFx[keep.Count], At = new int[keep.Count] };
                    for (int i = 0; i < keep.Count; i++) { b.Fx[i] = keep[i].D; b.At[i] = keep[i].At; }
                }
                why = $"{fx.Count} effect entr{(fx.Count == 1 ? "y" : "ies")}, {keep.Count} kept";
            }
        }
        catch (Exception ex) { b = null; why = "error " + (ex.InnerException?.Message ?? ex.Message); }
        _rpBorn[skill] = b;
        _services.Log.Info(b != null
            ? $"[MechReplay] born skill {skill} (effect {RpSkEffectId(skill)}) on monster {monster}: clip '{b.Clip}', {b.Fx.Length} fx" +
              (b.Fx.Length > 0 ? $" (first '{b.Fx[0].Path}'{(RpBornLoop(b.Fx[0]) ? " loop" : "")})" : "") +
              $"{(b.Walk ? ", walk clip used as its locomotion" : "")}; {why}"
            : $"[MechReplay] born skill {skill} (effect {RpSkEffectId(skill)}) on monster {monster}: nothing to play ({why})");
        return b;
    }
}
