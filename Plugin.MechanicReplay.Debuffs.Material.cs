using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace Stellar.RaidManager;

// ── Mechanic Replay — Debuff effects: buff MATERIALS on the replay models (e.g. the golden Twilight's Edge Phantoms) ──
//
// The Phantoms' gold look is not in MonsterTable / ModelTable (ModelTable 33921 ModelEffect "", prefab 130151 = the plain
// soldier armour shared with NPCs) — the game applies it at runtime from a buff's show data (MaterialData, read and
// logged in Debuffs.Material.Read.cs). Offline decode (show_data materials[1218]): buff 829438 = EOutLine, colour
// (3.31, 2.705, 0.52) HDR gold, power 1.038 — a golden OUTLINE glow, not a material swap (user 12-20: "golden aura").
// Four channels per model, each driven by the data alone (Rule 12 — no guessing by monster id):
//   Mat   EChangeMat (4), changedMatId > 0 → ZModel.SetLuaIntAttr(EModelMatId 1330, id); off = (1330, 0) — UNVERIFIED
//         that 0 = MaterialModelComp.ResetMat.
//   Shape EOutlineShape (16) → EntityAttrExtensions.SetAttrModelOutlineShape(ZModel, renderType, colour, power) = the
//         game's own ZMaterialOutlineShapeShowInfo.OnShow call (on the host entity there; the ZModel overload is the same
//         attr one level down). Off = SetAttrModelOutlineShape(ZModel, renderType) (= the game's OnStop).
//         renderType = ZEntityHelper.GetRenderTypeByFlag(affectRangeFlag) as the game.
//   Em    EEmission (12) with BaseShare.modelBelongFlags 1 → EntityAttrExtensions.SetModelEmissionColor(ZModel, colour)
//         (the game's ZMaterialEmissionColorShowInfo.OnShow; any other flag the game logs an error and skips). The game
//         never clears it (OnStop is empty) → we restore the colour read with GetModelEmissionColor before our first write.
//   Ol    EOutLine (0) → the game's own SetAttrModelOutline(ZModel, mask, in ModelOutlineData, index) / ...Remove(index)
//         (Debuffs.Outline.cs; until 12-20 it was drawn through the shape pass = the wrong look). Short buffs FLASH (Power
//         fades to 0 over ≤ 1.5 s, then removed) — never held (the players' wrong auras, user 12-20).
// Several material buffs on one model at once → per channel the one with the latest start wins (start-order walk).
// Lifetime: state-based at 10 Hz from RpDebuffsTick (same gates as the effects: "Debuff effects" chip, model out + placed);
// a model leaving every window, a seek out of the range, the chip OFF, Unload / scene change / Developer Mode off
// (RpDebuffsClear) and a model about to be recycled (RpDbDropModel) all reset it. Writes only on change, ≤ RpDbMatPerTick.
// Performance (§7): the walk is int compares + one Dictionary<int,…> lookup per covering record; the live set is a fixed
// array searched linearly (≤ RpDbMatMax); the setters are delegates bound once; nothing allocates per tick.
public sealed partial class Plugin
{
    private const int RpDbMatMax = 32, RpDbMatPerTick = 8, RpDbMatResolvePerTick = 4;
    private const int RpChMat = 0, RpChShape = 1, RpChEm = 2, RpChOl = 3;

    /// <summary>What one buff's MaterialData asks for, per channel (resolved once per buff id; null = nothing).</summary>
    private sealed class RpDbMatDef
    {
        public int MatId;                                             // Mat channel (0 = none)
        public bool Shape; public uint ShapeRt; public Vector4 ShapeCol; public float ShapeW;
        public bool Em; public Color EmCol;
        public bool Ol; public uint OlRt; public object? OlData; public int FlashMs;   // true EOutLine (Debuffs.Outline.cs); FlashMs > 0 = short buff
    }

    // Per model: the buff id each channel wants / has applied (0 = none) + the record index for the log line.
    private struct RpDbMatLive
    {
        public object? Model;
        public int MatWant, MatApplied, ShapeWant, ShapeApplied, EmWant, EmApplied, Rec;
        public Color EmOrig;
        public int OlWant, OlApplied, OlIdx, OlFrom, OlLen;   // outline: game index (−1 none), flash start + length (0 = hold)
        public float OlK;                                     // Power scale last written
    }
    private readonly RpDbMatLive[] _rpDbMatLive = new RpDbMatLive[RpDbMatMax];
    private int _rpDbMatCount;
    private readonly Dictionary<int, RpDbMatDef?> _rpDbMatDefs = new();
    private readonly HashSet<int> _rpDbMatApplyLogged = new();       // (buff id << 2) | channel
    private readonly bool[] _rpDbMatResetLogged = new bool[4];
    private bool _rpDbMatCapLogged;

    // Called from RpDebuffsTick after its gates passed (same 10 Hz pass).
    private void RpDbMatTick()
    {
        if (!RpDbMatBind()) return;
        for (int i = 0; i < _rpDbMatCount; i++)
        {
            ref var l = ref _rpDbMatLive[i];
            l.MatWant = 0; l.ShapeWant = 0; l.EmWant = 0; l.OlWant = 0;
        }
        int t = (int)_rpT, resolved = 0;
        var recs = _rp!.Debuffs;
        for (int k = 0; k < _rpDbRec.Length; k++)
        {
            ref readonly var r = ref recs[_rpDbRec[k]];
            if (r.Start > t) break;                                // start order: later starts overwrite → latest wins
            if (t >= r.End) continue;
            if (!_rpDbMatDefs.TryGetValue(r.Id, out var def))
            {
                if (resolved >= RpDbMatResolvePerTick) continue;   // next tick
                def = RpDbMatResolve(r.Id);
                resolved++;
            }
            if (def == null) continue;
            object? model = RpDbModel(_rpDbWho[k]);
            if (model == null) continue;
            int at = RpDbMatFind(model);
            if (at < 0)
            {
                if (_rpDbMatCount >= RpDbMatMax)
                {
                    if (!_rpDbMatCapLogged) { _rpDbMatCapLogged = true; _services.Log.Info($"[MechReplay] buff materials: {RpDbMatMax} models at once — the rest wait"); }
                    continue;
                }
                at = _rpDbMatCount++;
                _rpDbMatLive[at] = new RpDbMatLive { Model = model, OlIdx = -1 };
            }
            ref var e = ref _rpDbMatLive[at];
            if (def.MatId > 0) e.MatWant = r.Id;
            if (def.Shape) e.ShapeWant = r.Id;
            if (def.Em) e.EmWant = r.Id;
            if (def.Ol)
            {
                // Short buff → a flash over its BuffTable time (or its recorded window when that is short); past it, it never wins.
                long win = (long)r.End - r.Start;
                int len = def.FlashMs > 0 ? (int)Math.Min(def.FlashMs, Math.Max(1, win)) : win <= RpOlFlashMaxMs ? (int)Math.Max(1, win) : 0;
                if (len == 0 || t < r.Start + len) { e.OlWant = r.Id; e.OlFrom = r.Start; e.OlLen = len; }
            }
            e.Rec = k;
        }
        int writes = 0;
        for (int i = _rpDbMatCount - 1; i >= 0; i--)
        {
            ref var e = ref _rpDbMatLive[i];
            bool ok = true;
            if (e.MatWant != e.MatApplied && writes < RpDbMatPerTick) { writes++; ok &= RpDbMatWrite(ref e, RpChMat, e.MatWant); }
            if (e.ShapeWant != e.ShapeApplied && writes < RpDbMatPerTick) { writes++; ok &= RpDbMatWrite(ref e, RpChShape, e.ShapeWant); }
            if (e.EmWant != e.EmApplied && writes < RpDbMatPerTick) { writes++; ok &= RpDbMatWrite(ref e, RpChEm, e.EmWant); }
            if (e.OlWant != e.OlApplied && writes < RpDbMatPerTick) { writes++; ok &= RpDbMatWrite(ref e, RpChOl, e.OlWant); }
            else if (e.OlApplied != 0 && e.OlLen > 0 && writes < RpDbMatPerTick && MathF.Abs(RpOlScale(e, t) - e.OlK) > 0.02f)
            { writes++; ok &= RpOlFade(ref e, t); }
            if (!ok || (e.MatWant | e.MatApplied | e.ShapeWant | e.ShapeApplied | e.EmWant | e.EmApplied | e.OlWant | e.OlApplied) == 0) RpDbMatRemoveAt(i);
        }
    }

    /// <summary>Move one channel of a live entry from its applied buff to <paramref name="want"/> (0 = off). False = the
    /// model is gone / not a ZModel (the entry is dropped).</summary>
    private bool RpDbMatWrite(ref RpDbMatLive e, int ch, int want)
    {
        int had = ch switch { RpChMat => e.MatApplied, RpChShape => e.ShapeApplied, RpChOl => e.OlApplied, _ => e.EmApplied };
        var model = RpDbMatAsModel(e.Model!);
        if (model == null) return false;
        RpDbMatDef? hd = had != 0 && _rpDbMatDefs.TryGetValue(had, out var x) ? x : null;
        RpDbMatDef? wd = want != 0 && _rpDbMatDefs.TryGetValue(want, out var y) ? y : null;
        string route;
        try
        {
            switch (ch)
            {
                case RpChMat:
                    _rpMatSet!(model, wd?.MatId ?? 0);
                    route = wd != null ? $"material {wd.MatId} (EModelMatId)" : $"EModelMatId 0 (was buff {had})";
                    e.MatApplied = want;
                    break;
                case RpChShape:
                    // A different render mask would leave the old outline open → close the old one first.
                    if (hd != null && (wd == null || wd.ShapeRt != hd.ShapeRt)) _rpMatShapeOff!(model, hd.ShapeRt);
                    if (wd != null) _rpMatShapeSet!(model, wd.ShapeRt, wd.ShapeCol, wd.ShapeW);
                    route = wd != null ? $"outline shape {RpMatFmt(wd.ShapeCol)} weight {wd.ShapeW:0.###} mask 0x{wd.ShapeRt:X}"
                                       : $"outline shape closed (was buff {had})";
                    e.ShapeApplied = want;
                    break;
                case RpChOl:
                    // Debuffs.Outline.cs: the game's own outline stack — the old entry leaves by its index first.
                    if (hd != null) RpOlRemove(model, hd, e.OlIdx);
                    e.OlIdx = -1;
                    if (wd != null)
                    {
                        e.OlK = e.OlLen > 0 ? RpOlScale(e, (int)_rpT) : 1f;
                        e.OlIdx = RpOlApply(model, wd, e.OlK, -1, false);
                        RpOlFirstLog(e, want);
                    }
                    route = wd != null ? $"true outline mask 0x{wd.OlRt:X} (idx {e.OlIdx}{(e.OlLen > 0 ? $", flash {e.OlLen} ms" : "")})"
                                       : $"outline removed (was buff {had})";
                    e.OlApplied = want;
                    break;
                default:
                    if (had == 0 && wd != null) e.EmOrig = _rpMatEmGet!(model);     // the model's own value, restored later
                    _rpMatEmSet!(model, wd != null ? wd.EmCol : e.EmOrig);
                    route = wd != null ? $"emission {RpMatFmt(wd.EmCol)}" : $"emission restored to {RpMatFmt(e.EmOrig)} (was buff {had})";
                    if (wd != null && had == 0 && !_rpDbMatEmCheckLogged)
                    {
                        // SetModelEmissionColor silently writes nothing when the model has no ModelAttrEmissionColorComponent.
                        _rpDbMatEmCheckLogged = true;
                        _services.Log.Info($"[MechReplay] buff materials: emission read back {RpMatFmt(_rpMatEmGet!(model))} after writing {RpMatFmt(wd.EmCol)} (equal = the model has the emission attr)");
                    }
                    e.EmApplied = want;
                    break;
            }
        }
        catch (Exception ex)
        {
            if (_rpDbMatSetFailLogged.Add(ch)) _services.Log.Warning($"[MechReplay] buff materials: channel {ch} write failed: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
        if (want != 0)
        {
            if (_rpDbMatApplyLogged.Add((want << 2) | ch))
                _services.Log.Info($"[MechReplay] buff {want}: {route} applied on {RpDbWhoName(e.Rec)}");
        }
        else if (!_rpDbMatResetLogged[ch])
        {
            _rpDbMatResetLogged[ch] = true;
            _services.Log.Info($"[MechReplay] buff materials: first reset — {route}; check the model looks normal again");
        }
        return true;
    }
    private readonly HashSet<int> _rpDbMatSetFailLogged = new();
    private bool _rpDbMatEmCheckLogged;

    private int RpDbMatFind(object model)
    {
        for (int i = 0; i < _rpDbMatCount; i++) if (ReferenceEquals(_rpDbMatLive[i].Model, model)) return i;
        return -1;
    }

    private void RpDbMatRemoveAt(int i)
    {
        _rpDbMatLive[i] = _rpDbMatLive[--_rpDbMatCount];
        _rpDbMatLive[_rpDbMatCount] = default;
    }

    /// <summary>Turn every channel of entry <paramref name="i"/> off (cold: clear / drop paths).</summary>
    private void RpDbMatOff(int i)
    {
        ref var e = ref _rpDbMatLive[i];
        if (e.MatApplied != 0) RpDbMatWrite(ref e, RpChMat, 0);
        if (e.ShapeApplied != 0) RpDbMatWrite(ref e, RpChShape, 0);
        if (e.EmApplied != 0) RpDbMatWrite(ref e, RpChEm, 0);
        if (e.OlApplied != 0) RpDbMatWrite(ref e, RpChOl, 0);
    }

    /// <summary>Every model back to its own look (RpDebuffsClear: Unload, chip OFF, gates off). Cheap when empty.</summary>
    private void RpDbMatClear()
    {
        for (int i = 0; i < _rpDbMatCount; i++) RpDbMatOff(i);
        Array.Clear(_rpDbMatLive);
        _rpDbMatCount = 0;
    }

    /// <summary>A model is about to be recycled (RpDbDropModel): reset first so the pooled model isn't returned golden.</summary>
    private void RpDbMatDropModel(object model)
    {
        int at = _rpDbMatCount > 0 ? RpDbMatFind(model) : -1;
        if (at < 0) return;
        RpDbMatOff(at);
        RpDbMatRemoveAt(at);
    }

    /// <summary>The interop model as the ZModel managed type (the setters' first parameter), or null.</summary>
    private static object? RpDbMatAsModel(object model)
    {
        if (_rpMatModelT!.IsInstanceOfType(model)) return model;
        return model is Il2CppObjectBase o ? _rpMatModelCast!.Invoke(o, null) : null;
    }
}
