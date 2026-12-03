using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Stellar.RaidManager;

// ── Punctuate Mark Presets — the game bridge (Season 4 "scene marks") ─────────────────────────────────────────────
//
// Season 4 (release_4.7) replaced the old punctuate marks with SERVER-SIDE scene marks: the leader sends the marks in
// one RPC and the server shares them with the whole party. Everything here goes through the game's own view-model
// Z.VMMgr.GetVM('scene_mark') (ui\view_model\scene_mark_vm.lua; GetVM, not require, so no path-separator ambiguity):
//   AsyncSetSceneMarks({ {markType=N, position={x,y,z,dir}}, … }, token)  — one batch RPC (leader only)
//   AsyncRemoveSceneMark(markType, token)
//   GetSceneMarks()  → table keyed by markType: {markType, position={x,y,z,dir}} — what is on the field right now
// Both Async* calls return checkError(errCode): false + the game's own error tip when the server refuses
// (e.g. not the leader). They must run inside Z.CoroUtil.create_coro_xpcall with a Z.CancelSource token.
// Placement mirrors the game's own main_place_window_view.applySceneMarkPlan: IsDungeonStage gate → remove every
// current mark type not in the target → ONE AsyncSetSceneMarks batch (dir = 0).
//
// markType 1..10 (tables\SceneMarkType.json) shows digit markType-1 (icons num0..num9), so MarkPos.Slot is the
// DISPLAYED digit 0..9 and markType = Slot + 1. S3 presets/codes stored slots 1..6, which displayed digits 1..6,
// so they keep the same visuals with no migration.
//
// The Season 3 skill-cast path (ZIndicatorMgr.BeginIndicator + indicatorPos_ write + FireSkill / isAIPress replica,
// EffectDict "dungeonsmask" read, StopSkill(1101..1106) clear, FlagSkillState popcount) is GONE: S4 no longer
// places anything through it. Old code: RaidManager v2.9.1 (ab50429) Plugin.Marks.Interop.cs / .AutoCombo.cs.
//
// Performance (Plugin-Performance-Rules §4): the Lua functions are compiled ONCE into _G (__rm_mk_*) and called with
// one-line chunks; MkEnsureLua re-defines them if a Lua reset dropped them. Values come back as parked globals
// (rawset — _G writes are guarded). Native Lua→C# callbacks crash IL2CPP, so C# polls results, never subscribes.
public sealed partial class Plugin
{
    private const int MkMinSlot = 0, MkMaxSlot = 9;   // displayed digits; markType = slot + 1

    private const string MkDefineChunk = @"
rawset(_G,'__rm_mk_vm',function()
  local ok,vm=pcall(function() return Z.VMMgr.GetVM('scene_mark') end)
  if ok then return vm end
  return nil
end)
rawset(_G,'__rm_mk_count',function()
  rawset(_G,'_rm_mk_n',nil)
  if not Z.StageMgr.IsDungeonStage() then return end
  local vm=__rm_mk_vm() if vm==nil then return end
  local n=0 for _ in pairs(vm.GetSceneMarks() or {}) do n=n+1 end
  rawset(_G,'_rm_mk_n',n)
end)
rawset(_G,'__rm_mk_read',function()
  rawset(_G,'_rm_mk_list',nil)
  local vm=__rm_mk_vm() if vm==nil then return end
  local q=function(v) return math.floor((tonumber(v) or 0)*100+0.5) end
  local t={}
  for mt,info in pairs(vm.GetSceneMarks() or {}) do
    local p=info and info.position
    if p then t[#t+1]=string.format('%d,%d,%d,%d',math.floor(mt),q(p.x),q(p.y),q(p.z)) end
  end
  rawset(_G,'_rm_mk_list',table.concat(t,';'))
end)
rawset(_G,'__rm_mk_apply',function(req)
  rawset(_G,'_rm_mk_res','pending')
  if not Z.StageMgr.IsDungeonStage() then rawset(_G,'_rm_mk_res','nodungeon') return end
  local vm=__rm_mk_vm() if vm==nil then rawset(_G,'_rm_mk_res','novm') return end
  local want={} for _,m in ipairs(req) do want[m.markType]=true end
  local drop={} for mt,_ in pairs(vm.GetSceneMarks() or {}) do if not want[mt] then drop[#drop+1]=mt end end
  if #drop==0 and #req==0 then rawset(_G,'_rm_mk_res','ok') return end
  local cs=Z.CancelSource.Rent()
  Z.CoroUtil.create_coro_xpcall(function()
    local ok=true
    for _,mt in ipairs(drop) do
      if not vm.AsyncRemoveSceneMark(mt,cs:CreateToken()) then ok=false end
    end
    if #req>0 and not vm.AsyncSetSceneMarks(req,cs:CreateToken()) then ok=false end
    cs:Recycle()
    rawset(_G,'_rm_mk_res',ok and 'ok' or 'fail')
  end,function(e)
    pcall(function() cs:Recycle() end)
    rawset(_G,'_rm_mk_res','err:'..tostring(e))
  end)()
end)
rawset(_G,'__rm_mk_def',true)";

    // One-line call chunks (constant strings — no per-poll allocation on the C# side).
    private const string MkCountChunk =
        "local f=rawget(_G,'__rm_mk_count') if f then pcall(f) else rawset(_G,'_rm_mk_n',nil) end";
    private const string MkReadChunk =
        "local f=rawget(_G,'__rm_mk_read') if f then pcall(f) else rawset(_G,'_rm_mk_list',nil) end";

    // Compile the __rm_mk_* functions once per Lua VM; cheap typed-bool check on every later call.
    private bool MkEnsureLua()
    {
        try
        {
            if (!_services.Lua.Ready) return false;
            if (_services.Lua.TryReadGlobalBool("__rm_mk_def", out bool d) && d) return true;
            _services.Lua.DoString(MkDefineChunk);
            bool ok = _services.Lua.TryReadGlobalBool("__rm_mk_def", out d) && d;
            if (!ok) _services.Log.Warning("[MarkPresets] scene-mark Lua helpers failed to define");
            return ok;
        }
        catch (Exception ex) { _services.Log.Warning($"[MarkPresets] Lua define threw: {ex.Message}"); return false; }
    }

    // ── Place: one batch mirroring applySceneMarkPlan. An EMPTY list clears every mark (Reset / Step 0). ──────────
    // Returns the immediate result: "nodungeon" / "novm" / "ok" (nothing to do) are decided synchronously; "pending"
    // means the RPC coroutine is in flight — MkTickApplyResult picks up "ok" / "fail" / "err:…" later.
    private string MkApplyMarks(IReadOnlyList<MarkPos> marks)
    {
        if (!MkEnsureLua()) return "nolua";
        var sb = new StringBuilder(64 + marks.Count * 80);
        sb.Append("rawset(_G,'_rm_mk_res','nofn') local f=rawget(_G,'__rm_mk_apply') if f then f({");
        var seen = new HashSet<int>();
        foreach (var m in marks)
        {
            // One mark per type (the server keys by markType); skip anything unrepresentable rather than fail the batch.
            if (m.Slot < MkMinSlot || m.Slot > MkMaxSlot || !seen.Add(m.Slot)) continue;
            if (!float.IsFinite(m.X) || !float.IsFinite(m.Y) || !float.IsFinite(m.Z)) continue;
            sb.Append("{markType=").Append((m.Slot + 1).ToString(CultureInfo.InvariantCulture))
              .Append(",position={x=").Append(MkNum(m.X))
              .Append(",y=").Append(MkNum(m.Y))
              .Append(",z=").Append(MkNum(m.Z))
              .Append(",dir=0}},");
        }
        sb.Append("}) end");
        try
        {
            _services.Lua.DoString(sb.ToString());
            return _services.Lua.ReadGlobalString("_rm_mk_res") ?? "nofn";
        }
        catch (Exception ex) { _services.Log.Warning($"[MarkPresets] apply threw: {ex.Message}"); return "err:" + ex.Message; }
    }

    // InvariantCulture always — a "1,5" from a comma-decimal locale would split the Lua table entry.
    private static string MkNum(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    // Clear = an empty batch: AsyncRemoveSceneMark for every markType currently in GetSceneMarks(), one coroutine.
    private string MkClearMarks() => MkApplyMarks(Array.Empty<MarkPos>());

    // Latest parked result of the in-flight apply coroutine (null = none / unreadable).
    private string? MkReadApplyResult()
    {
        try { return _services.Lua.ReadGlobalString("_rm_mk_res"); }
        catch { return null; }
    }

    // ── Read the scene marks currently on the field (on-demand — Save Step only) ─────────────────────────────────
    // Lua parks "type,xcm,ycm,zcm;…" (integer centimetres, so no decimal separator can ever reach the parser).
    // Scene marks are party-wide and leader-placed, so there is no own-uuid filter any more.
    private List<MarkPos> MkReadSceneMarks()
    {
        var outp = new List<MarkPos>();
        if (!MkEnsureLua()) return outp;
        string s;
        try
        {
            _services.Lua.DoString(MkReadChunk);
            s = _services.Lua.ReadGlobalString("_rm_mk_list") ?? "";
        }
        catch (Exception ex) { _services.Log.Warning($"[MarkPresets] read marks threw: {ex.Message}"); return outp; }

        foreach (var entry in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = entry.Split(',');
            if (f.Length != 4
                || !int.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int type)
                || !long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long x)
                || !long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long y)
                || !long.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long z)) continue;
            int slot = type - 1;
            if (slot < MkMinSlot || slot > MkMaxSlot || outp.Exists(m => m.Slot == slot)) continue;
            outp.Add(new MarkPos { Slot = slot, X = x / 100f, Y = y / 100f, Z = z / 100f });
        }
        outp.Sort((a, b) => a.Slot.CompareTo(b.Slot));   // stable order, like the game's own plan save
        return outp;
    }

    // ── Count (header "{1} marks on the field"). -1 = unknown / not in a dungeon. Throttled by the caller. ───────
    private int MkReadPlacedCount()
    {
        if (!MkEnsureLua()) return -1;
        try
        {
            _services.Lua.DoString(MkCountChunk);
            return _services.Lua.TryReadGlobalNumber("_rm_mk_n", out double n) ? (int)n : -1;
        }
        catch { return -1; }
    }
}
