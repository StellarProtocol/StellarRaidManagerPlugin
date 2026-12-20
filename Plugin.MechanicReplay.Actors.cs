using System;
using System.Collections.Generic;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — IN THE REPLAY › Boss & adds: the recorded monsters as the game's own models, spawned LOCALLY ────
//
// Every non-player MONSTER of the recording (EEntityType 1 — dummies have no ModelID and are not shown in part 1) whose
// MonsterTable row has a model: MonsterTable[base].ModelID → ZSingleton<ZModelManager>.GenerateModel(modelId, false,
// EModelCreator.Normal, null, ELod 1, false) — the call proven for the ESimple ring models (World.Bind.cs); the game's
// monster handbook builds WpNpc / Npc monster models the same way (explore_monster_window_view.lua showModel →
// Z.UnrealSceneMgr:GenModelByLua(…, monsterCfg.ModelID, …)). A local model, no entity, nothing sent to the server.
// SKIPPED (explicit constants, Rule 12 — never learned):
//   • player Resonance / talent summons: MonsterTable DefaultCamp 999 (3000xxx / 3100xxx / 3110xxx / 210107 …, and the
//     arena marker 103202);
//   • empty / collision models: RpActSkipBases (103404 light-spear collision → ModelID 102151, 103405), RpActSkipModels,
//     and any ModelTable row whose ModelDesc contains "空模型" ("empty model", e.g. 102151 "…有碰撞空模型");
//   • the scene's mechanic objects (Scene.cs RpObjSets — drawn by World.cs);
//   • no MonsterTable row / ModelID 0 / no ModelTable row.
// Twilight's Edge: Lampsis 103400 (ModelID 33923, WpNpc, ModelScale 1.8) + the Phantom minions 33962 (33921, Npc, 1.3).
// Lifetime per recorded entity: a model while it is alive in the recording AND sampled (SpawnT ≤ t < DespawnT), recycled
// after RpActGraceMs absent (real time) — so a phantom wave comes and goes like in the fight. At most RpActPerTick new
// GenerateModel calls per tick and RpActMax models at once.
// Placement: the shared transform world = RpAnchorEff + (recorded − _rpCentre) (Scene.cs), position = TrySampleSmooth +
// the players' gently-turning yaw (Frame.cs RpSmoothYaw); per frame while playing (Frame.cs RpActorsMove), from this
// 10 Hz tick while paused / for the first placement — each write only past a small epsilon.
// Scale: ModelTable.ModelScale is applied with ZModel.SetLuaAttrGoScale ONLY when neither the model's GoScale attr nor its
// GameObject's localScale already shows it (no double scaling); what was seen is logged once per model id.
// Animation (idle / walk / run, skill clips): Actors.Anim.cs. Names (boss in gold): Names.cs. Hide town keeps the models
// drawn: Map.Town.Keep.cs (RpActorsKeepMark).
// Recycled (World.Bind.cs RpRecycle — Hide town layers back first) on: the chip OFF, Unload / window close / scene change /
// Developer Mode off / dispose (UnloadReplay → RpActorsClear).
// Performance (§7): the 10 Hz loop walks a fixed array (one binary-searched sample per entity alive at t); per-frame writes
// are bound delegates on Vector3 / Quaternion by value — no allocation once the models exist.
public sealed partial class Plugin
{
    private const int   RpActMax = 24;                         // models out at once (boss + a full phantom wave = 9)
    private const int   RpActPerTick = 2;                      // new GenerateModel calls per 10 Hz tick
    private const long  RpActGraceMs = 1500;                   // absent this long (real time) → recycled
    private const long  RpActRetryMs = 15_000;                 // a model that did not load → try that entity again much later
    private const float RpActMoveEps = 0.02f, RpActYawEps = 0.5f;
    private const float RpActFrameMoveEps = 0.001f, RpActFrameYawEps = 0.05f;
    private const string RpEmptyModelTag = "空模型";            // ModelTable.ModelDesc of the empty / collision-only models
    private static readonly int[] RpActSkipBases = { 103404, 103405 };   // light-spear collision floor / its partner
    private static readonly int[] RpActSkipModels = { 102151 };          // "冰龙-人体冰块-有碰撞空模型" (ch_mon_empty_humanoid)

    private sealed class RpActor
    {
        public ReplayEnt Ent = null!;
        public int ModelId;
        public float Scale = 1f;
        public bool Boss;
        public string Name = "";
        public object? Model;
        public bool Placed, Shown;
        public long Born, AbsentSince, RetryAt, HeightAt;     // HeightAt: next head-height read (Names.cs)
        public Vector3 Last;
        public float LastYaw, YawS = float.NaN, Height = -1f;
        public double YawT;
        // animation (Actors.Anim.cs)
        public readonly RpLoco Lo = new();
        public int AnimSent = -1;                              // EAnimBase last sent; −1 = none (re-send)
        public int CastIdx, CastPrevT = -1;
        public double CastUntil;                               // replay ms: a skill clip plays until then
        // born skill (Actors.Born.cs): MonsterTable.BornSkillId, the replay ms it fired at (−1 = not yet), its walk clip
        public int BornSkill, BornAt = -1;
        public string WalkClip = "";
        // Step 2: "NPCs & pets" slot (Npcs.cs — its own chip, not "Boss & adds"); HP bar (Vitals.cs); down (Deaths.cs) with
        // the fallback's sink (RpActMove) + fade.
        public bool Npc, Dead, Faded;
        public float Sink;
        public readonly RpHpState Hp = new();
    }
    private RpActor[] _rpAct = Array.Empty<RpActor>();
    private int _rpActLive;
    private bool _rpActors = true;                             // IN THE REPLAY "Boss & adds" (session only, default ON)
    private readonly HashSet<int> _rpActScaleLogged = new();

    // On load (OnReplayLoaded, after the centre): one slot per showable monster entity. Cold (table reads cached per base).
    private void RpActorsInit()
    {
        RpActorsClear("reload");
        if (_rp == null) return;
        var list = new List<RpActor>();
        var perBase = new Dictionary<int, RpActor?>();          // base → template (null = skipped)
        int skipped = 0;
        foreach (var e in _rp.Ents)
        {
            if (e.IsPlayer || !e.IsMonster || e.T.Length == 0) continue;
            if (!perBase.TryGetValue(e.Base, out var tpl)) perBase[e.Base] = tpl = RpActTemplate(e);
            if (tpl == null) { skipped++; continue; }
            list.Add(new RpActor { Ent = e, ModelId = tpl.ModelId, Scale = tpl.Scale, Boss = tpl.Boss, BornSkill = tpl.BornSkill,
                                   Name = tpl.Name.Length > 0 ? tpl.Name : e.Name });
        }
        RpNpcsAppend(list);                                    // Npcs.cs: players' summons, NPCs, pets (their own chip)
        _rpAct = list.ToArray();
        int bases = 0;
        foreach (var kv in perBase) if (kv.Value != null) bases++;
        _services.Log.Info($"[MechReplay] boss & adds: {_rpAct.Length} recorded monster(s) over {bases} kind(s) shown, " +
                           $"{skipped} skipped (player summons / empty models / mechanic objects / no model)");
    }

    // The per-base facts, or null when this monster kind is not shown (see the SKIPPED list above).
    private RpActor? RpActTemplate(ReplayEnt e)
    {
        int b = e.Base;
        if (RpIsObjectBase(b) || Array.IndexOf(RpActSkipBases, b) >= 0) return null;
        if (RpTblMon.Row(b) == null || RpTblMon.Int(b, "DefaultCamp") == RpCampPlayerSummon) return null;
        int model = RpTblMon.Int(b, "ModelID");
        if (model <= 0 || Array.IndexOf(RpActSkipModels, model) >= 0 || RpTblModel.Row(model) == null) return null;
        if (RpTblModel.Str(model, "ModelDesc").Contains(RpEmptyModelTag, StringComparison.Ordinal)) return null;
        float scale = RpTblModel.Float(model, "ModelScale");
        string name = "";
        try { name = _services.GameData.World.GetMonster(b)?.Name ?? ""; } catch { }
        return new RpActor { ModelId = model, Scale = scale > 0f ? scale : 1f, Boss = RpMonBoss(b), Name = name,
                             BornSkill = Math.Max(0, RpTblMon.Int(b, "BornSkillId")) };
    }

    /// <summary>Recycles every actor model and forgets the slots (Unload and everything that ends the replay).</summary>
    private void RpActorsClear(string why)
    {
        int n = RpActorsReleaseAll();
        _rpAct = Array.Empty<RpActor>();
        if (n > 0) _services.Log.Info($"[MechReplay] recycled {n} boss / add model(s) ({why})");
    }

    private int RpActorsReleaseAll()
    {
        int n = 0;
        foreach (var a in _rpAct) if (a.Model != null) { RpActRelease(a); n++; }
        _rpActLive = 0; _rpNpcLive = 0;
        return n;
    }

    private void RpActRelease(RpActor a)
    {
        RpDbDropModel(a.Model);                                // Debuffs.cs: its buff effects go first
        RpCfxDropModel(a.Model);                               // SkillFx.cs: its skill effects too
        if (a.Model != null) { RpActUnfade(a); RpRecycle(a.Model); }   // Deaths.cs fade off; World.Bind.cs (Hide town layers back first)
        a.Model = null; a.Placed = a.Shown = false; a.AbsentSince = 0; a.YawS = float.NaN; a.Height = -1f;
        a.Lo.Reset(); a.AnimSent = -1; a.CastUntil = 0; a.CastPrevT = -1; a.Dead = false; a.Sink = 0f;
        a.BornAt = -1; a.WalkClip = "";
        _rpActLive = Math.Max(0, _rpActLive - 1);
        if (a.Npc) _rpNpcLive = Math.Max(0, _rpNpcLive - 1);
    }

    // The slot's own chip: "Boss & adds", or "NPCs & pets" for a Npcs.cs slot.
    private bool RpActOn(RpActor a) => a.Npc ? _rpNpcs : _rpActors;

    // "Boss & adds" chip (the "NPCs & pets" slots keep theirs).
    private void RpSetActors(bool on)
    {
        _rpActors = on;
        if (on) return;
        int n = 0;
        foreach (var a in _rpAct) if (!a.Npc && a.Model != null) { RpActRelease(a); n++; }
        if (n > 0) _services.Log.Info($"[MechReplay] recycled {n} boss / add model(s) (Boss & adds off)");
    }

    // ── 10 Hz (ReplayTick) ──────────────────────────────────────────────────────────────────────────────────────────
    private void RpActorsTick()
    {
        if (_rp == null || _rpAct.Length == 0) return;
        if ((!_rpActors && !_rpNpcs) || !_rpHasAnchor || !_devMode)
        {
            if (_rpActLive > 0) RpActorsReleaseAll();
            return;
        }
        if (!RpBind()) return;
        int t = (int)_rpT, spawned = 0;
        long now = Environment.TickCount64;
        foreach (var a in _rpAct)
        {
            var e = a.Ent;
            float x = 0f, z = 0f;
            bool present = RpActOn(a) && t >= e.SpawnT && t < e.DespawnT && e.TrySample(t, out x, out _, out z, out _);
            if (!present)
            {
                if (a.Model == null) continue;
                if (a.AbsentSince == 0) a.AbsentSince = now;
                else if (now - a.AbsentSince > RpActGraceMs) RpActRelease(a);
                continue;
            }
            a.AbsentSince = 0;
            if (a.Model == null)
            {
                if (spawned >= RpActPerTick || _rpActLive >= RpActMax + RpNpcMax || now < a.RetryAt) continue;
                if (a.Npc ? _rpNpcLive >= RpNpcMax : _rpActLive - _rpNpcLive >= RpActMax) continue;   // each chip its own cap
                a.Model = RpGenerate(a.ModelId);
                spawned++;
                if (a.Model == null) { a.RetryAt = now + RpActRetryMs; continue; }
                a.Born = now; a.Placed = a.Shown = false; _rpActLive++;
                if (a.Npc) _rpNpcLive++;
                continue;
            }
            if (!a.Placed && !RpActFirstPlace(a, now)) continue;
            RpActAnim(a, x, z, t, now);                        // Actors.Anim.cs
            if (!_rpFrameSub) RpActMove(a, _rpT, RpActMoveEps, RpActYawEps);   // paused / scrubbing (playing: per frame)
        }
    }

    // Once Loaded: visibility pass, scale, the first position write. False = not yet (or given up).
    private bool RpActFirstPlace(RpActor a, long now)
    {
        bool loaded;
        try { loaded = _rpLoaded!(a.Model!); } catch { loaded = false; }
        if (!loaded)
        {
            if (now - a.Born > RpLoadTimeoutMs)
            {
                _services.Log.Warning($"[MechReplay] boss / add model {a.ModelId} (monster {a.Ent.Base}) did not load");
                RpActRelease(a);
                a.RetryAt = now + RpActRetryMs;
            }
            return false;
        }
        try
        {
            if (!a.Shown) { a.Shown = true; RpShow(a.Model!); RpActScale(a); }
            RpActMove(a, _rpT, RpActMoveEps, RpActYawEps);
            return a.Placed;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MechReplay] boss / add place failed ({a.ModelId}): {ex.Message}");
            RpActRelease(a);
            a.RetryAt = now + RpActRetryMs;
            return false;
        }
    }

    // Per frame while playing (Frame.cs): every placed actor alive at t.
    private void RpActorsMove(double t)
    {
        if (_rpAct.Length == 0 || (!_rpActors && !_rpNpcs) || !_rpHasAnchor) return;
        foreach (var a in _rpAct)
        {
            if (a.Model == null || !a.Placed || !RpActOn(a)) continue;
            if (t < a.Ent.SpawnT || t >= a.Ent.DespawnT) continue;   // the tick recycles it after the grace
            RpActMove(a, t, RpActFrameMoveEps, RpActFrameYawEps);
        }
    }

    private void RpActMove(RpActor a, double t, float eps, float yawEps)
    {
        if (!a.Ent.TrySampleSmooth(t, out float x, out float y, out float z, out float yaw)) return;
        yaw = RpSmoothYaw(ref a.YawS, ref a.YawT, a.Placed, a.LastYaw, yaw, t);
        if (float.IsNaN(yaw)) yaw = a.LastYaw;
        var at = RpAnchorEff + (new Vector3(x, y - a.Sink, z) - _rpCentre);   // Sink: the death fallback (Deaths.cs)
        bool moved = !a.Placed || (at - a.Last).sqrMagnitude >= eps * eps;
        bool turned = !a.Placed || MathF.Abs(ReplayEnt.LerpYaw(a.LastYaw, yaw, 1f) - a.LastYaw) >= yawEps;
        if (moved) { _rpSetPos!(a.Model!, at); a.Last = at; }
        if (turned) { _rpSetRot!(a.Model!, Quaternion.Euler(0f, yaw, 0f)); a.LastYaw = yaw; }
        a.Placed = true;
    }

    // Hide town (Map.Town.Keep.cs): our actor models stay on the drawn layer.
    private void RpActorsKeepMark(long now)
    {
        foreach (var a in _rpAct) if (a.Model != null) RpKeepMark(a.Model, 0, "actor", now);
    }
}
