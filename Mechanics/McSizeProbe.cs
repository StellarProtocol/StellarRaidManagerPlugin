using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

/// <summary>
/// Telegraph SIZE measurement (Developer Mode only, LOG-ONLY — Rule 12: nothing here feeds the drawing; we bake values
/// in after the user approves). ANY scene, ANY show id (was raid-only with 4 hard-coded ids until 2026-11-24 — a Mirror
/// Judgment run logged nothing). Method = Boss-Telegraph-Geometry.md:
/// <list type="bullet">
/// <item>At <c>ZWarningEffectShowInfo.Init</c> (McWarnPatch postfix): the pooled instance's <c>scale_</c> /
/// <c>offset_</c> + Share2 shape fields + BaseShare duration are read NOW (the instance is reused after).</item>
/// <item>A follow-up a little later (the decal loads async — <c>runtimeData_[0].EffectId</c> populates a frame late):
/// the decal <c>ZEffect.GetGo().transform</c> lossyScale / rotation y (sector radius = lossyScale.x, wedge phase =
/// rotation y vs the caster yaw).</item>
/// <item>Boxes (WarningType 0, e.g. golem carpet / cannon laser) are invisible markers (lossyScale 0) → the VISIBLE beam is
/// another <c>p_fx_*</c> effect: <c>ZEffectManager.EffectDict</c> is snapshotted at Init and diffed at the follow-up;
/// NEW effects near the caster (GO position ≤ <see cref="NearM"/>, or world bounds containing the caster) log their
/// <c>Renderer.bounds</c> (union of child renderers), localScale and rotation, plus a corridor length × width solved
/// from the axis-aligned bounds along the caster's facing.</item>
/// </list>
/// Every reflection read is try/catch'd; a failure logs once per field and never reaches the tracker. Armed by
/// McWarnPatch.SizeActive; at most <see cref="MaxPerWindow"/> instances per show id and <see cref="MaxTotalPerWindow"/>
/// overall per 10 s (a busy fight can't spam the log or pay the box effect-dict snapshot more often than that).
/// </summary>
internal static class McSizeProbe
{
    // Raid ids that get the "ours{…}" constants comparison (SizeDiag.cs SizeOurs) and a (box)/(fan) tag. Any other id
    // is measured too; it's a box when Share2.WarningType == 0.
    private static readonly HashSet<long> BoxShows = new() { 1033010601, 1032002901 };   // cannon laser, golem line
    private static readonly HashSet<long> FanShows = new() { 1031006701, 829133 };       // spin fan stop, spin warn
    private const float NearM = 8f;
    private const int   MaxPerWindow = 6, MaxTotalPerWindow = 40;
    private static readonly long[] FollowUpMs = { 400, 1500 };

    /// <summary>(uuid) → caster pose for the follow-up (tracker: scan snapshot or direct read).</summary>
    public static Func<long, (bool Ok, Vector3 Pos, float Yaw)>? Pose;
    /// <summary>(showId) → "our constants" text for a side-by-side comparison; "" = not one of ours (nothing printed).</summary>
    public static Func<long, string>? Ours;
    /// <summary>(uuid) → monster BaseId (players / unknown → 0), same reader as the recorder's hostBase.</summary>
    public static Func<long, int>? BaseOf;
    private static Action<string>? _log;
    public static void Bind(Action<string> log) => _log = log;
    /// <summary>Drops pending follow-ups (they hold pooled ShowInfo references) — the hook is being uninstalled.</summary>
    public static void Reset() { _pending.Clear(); _rate.Clear(); _total = default; }

    private sealed class Pending
    {
        public object Info = null!;
        public long ShowId, Caster, InitTick;
        public int  N, Step;
        public bool Box;
        public HashSet<IntPtr> Before = new();
    }
    private static readonly List<Pending> _pending = new();
    private static readonly Dictionary<long, (long Win, int N)> _rate = new();
    private static (long Win, int N) _total;
    private static int _seq;

    // ── Init (inside McWarnPatch.PostfixInit, any scene while SizeActive) ────────────────────────────────────
    public static void OnInit(object info, object data, long showId, int cat, long hostUuid, long fromUuid)
    {
        try
        {
            long now = Environment.TickCount64;
            if (now - _total.Win >= 10_000) _total = (now, 0);
            if (_total.N >= MaxTotalPerWindow) return;
            if (_rate.Count > 256) _rate.Clear();              // long session over many scenes: keep the map bounded
            _rate.TryGetValue(showId, out var r);
            if (now - r.Win >= 10_000) r = (now, 0);
            if (r.N >= MaxPerWindow) { _rate[showId] = r; return; }
            _rate[showId] = (r.Win, r.N + 1);
            _total.N++;

            var share = Get(data, "Share2");
            object? wtype = share != null ? Get(share, "WarningType") : null;
            bool fan = FanShows.Contains(showId);
            bool box = BoxShows.Contains(showId) || (!fan && wtype is int wt && wt == 0);
            long caster = fromUuid != 0 ? fromUuid : hostUuid;
            var p = new Pending { Info = info, ShowId = showId, Caster = caster, InitTick = now, N = ++_seq, Box = box };
            var bs = Get(data, "BaseShare");
            var sb = new StringBuilder(320);
            sb.Append("[MechSize] #").Append(p.N).Append(" init show=").Append(showId)
              .Append(box ? " (box)" : fan ? " (fan)" : "").Append(" cat=").Append(cat)
              .Append(" host=").Append(hostUuid).Append(" from=").Append(fromUuid)
              .Append(" casterBase=").Append(SafeBase(caster))
              .Append(" dur=").Append(F(bs != null ? Get(bs, "duration") : null))
              .Append(" scale_=").Append(V(Get(info, "scale_"))).Append(" offset_=").Append(V(Get(info, "offset_")));
            if (share != null)
                sb.Append(" share{type=").Append(wtype).Append(" sector=").Append(F(Get(share, "SectorRange")))
                  .Append(" secNum=").Append(Get(share, "SectorNum")).Append(" circle=").Append(F(Get(share, "CircleRange")))
                  .Append(" line=").Append(F(Get(share, "LineWidth"))).Append(" faceTgt=").Append(Get(share, "FaceToTarget"))
                  .Append(" fixRot=").Append(Get(share, "FixRot")).Append(" tgtType=").Append(Get(share, "warningTargetType"))
                  .Append(" count=").Append(Get(share, "WarningCount")).Append('}');
            else sb.Append(" share=null");
            AppendPose(sb, caster);
            AppendOurs(sb, showId);
            _log?.Invoke(sb.ToString());
            if (box) foreach (var e in Effects()) { var ptr = PtrOf(e.Ze); if (ptr != IntPtr.Zero) p.Before.Add(ptr); }
            _pending.Add(p);
            if (_pending.Count > 16) _pending.RemoveAt(0);
        }
        catch (Exception ex) { Fail("OnInit", ex.InnerException?.Message ?? ex.Message); }
    }

    // ── Follow-ups (SizeDiag.cs 10 Hz tick, any scene) ─────────────────────────────────────────────────
    public static void Tick()
    {
        if (_pending.Count == 0) return;
        long now = Environment.TickCount64;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var p = _pending[i];
            if (now - p.InitTick < FollowUpMs[p.Step]) continue;
            try { FollowUp(p, now); }
            catch (Exception ex) { Fail("FollowUp", ex.InnerException?.Message ?? ex.Message); }
            if (++p.Step >= FollowUpMs.Length) _pending.RemoveAt(i);
        }
    }

    private static void FollowUp(Pending p, long now)
    {
        bool box = p.Box;
        var pose = SafePose(p.Caster);
        var sb = new StringBuilder(256);
        sb.Append("[MechSize] #").Append(p.N).Append(" +").Append(now - p.InitTick).Append("ms show=").Append(p.ShowId);
        AppendPose(sb, p.Caster);
        // The pooled ShowInfo may already serve another warning — only trust its decal while ShowId still matches.
        long sid = Long(Get(p.Info, "ShowId"));
        if (sid == p.ShowId && DecalGo(p.Info, out long eid) is { } dgo)
        {
            var t = dgo.transform;
            float rotY = t.rotation.eulerAngles.y;
            sb.Append(" decal{eid=").Append(eid).Append(" name=").Append(dgo.name).Append(" pos=").Append(V(t.position))
              .Append(" lossyScale=").Append(V(t.lossyScale)).Append(" rotY=").Append(F(rotY));
            if (pose.Ok) sb.Append(" rotY-casterYaw=").Append(F(Norm180(rotY - pose.Yaw)));
            sb.Append(" radius(lossy.x)=").Append(F(t.lossyScale.x)).Append('}');
        }
        else sb.Append(sid == p.ShowId ? " decal=none(eid 0 / not loaded)" : $" decal=recycled(showId now {sid})");
        AppendOurs(sb, p.ShowId);
        _log?.Invoke(sb.ToString());
        if (box && pose.Ok) LogNewEffects(p, pose.Pos, pose.Yaw, now);
    }

    // NEW (not in the Init snapshot) p_fx_* effects near the caster: bounds + a length × width along the facing.
    private static void LogNewEffects(Pending p, Vector3 cpos, float yaw, long now)
    {
        int logged = 0, seen = 0;
        foreach (var (ze, go) in Effects())
        {
            if (go == null) continue;
            var ptr = PtrOf(ze);
            if (ptr == IntPtr.Zero || p.Before.Contains(ptr)) continue;
            seen++;
            string name;
            try { name = go.name ?? ""; } catch { continue; }
            if (!name.StartsWith("p_fx", StringComparison.OrdinalIgnoreCase)) continue;
            Vector3 gp; try { gp = go.transform.position; } catch { continue; }
            if (!TryBounds(go, out var b, out int rc)) continue;
            float dx = gp.x - cpos.x, dz = gp.z - cpos.z;
            bool near = dx * dx + dz * dz <= NearM * NearM;
            bool contains = cpos.x >= b.min.x && cpos.x <= b.max.x && cpos.z >= b.min.z && cpos.z <= b.max.z;
            if (!near && !contains) continue;
            if (logged++ >= 6) break;
            var t = go.transform;
            float rotY = t.rotation.eulerAngles.y;
            var (len, wid, ok) = SolveLw(b.size.x, b.size.z, yaw);
            var (len2, wid2, ok2) = SolveLw(b.size.x, b.size.z, rotY);
            _log?.Invoke($"[MechSize] #{p.N} +{now - p.InitTick}ms fx name={name} pos={V(gp)} dist={F(MathF.Sqrt(dx * dx + dz * dz))} " +
                         $"localScale={V(t.localScale)} lossyScale={V(t.lossyScale)} rotY={F(rotY)} rotY-casterYaw={F(Norm180(rotY - yaw))} " +
                         $"bounds.size={V(b.size)} bounds.center={V(b.center)} renderers={rc} " +
                         $"corridor@casterYaw L={F(len)} W={F(wid)}{(ok ? "" : " (≈45°: unreliable)")} " +
                         $"corridor@fxRotY L={F(len2)} W={F(wid2)}{(ok2 ? "" : " (≈45°: unreliable)")}{OursText(p.ShowId)}");
        }
        if (logged == 0) _log?.Invoke($"[MechSize] #{p.N} +{now - p.InitTick}ms no new p_fx effect near the caster ({seen} new effects total)");
    }

    // AABB of a rectangle L (along yaw θ) × W: X = L|sinθ| + W|cosθ|, Z = L|cosθ| + W|sinθ| → solve the 2×2.
    // Singular at θ = 45° (det = sin²−cos² → 0): flagged unreliable when |cos 2θ| < 0.2.
    private static (float L, float W, bool Ok) SolveLw(float sx, float sz, float yawDeg)
    {
        float th = yawDeg * MathF.PI / 180f, s = MathF.Abs(MathF.Sin(th)), c = MathF.Abs(MathF.Cos(th));
        float det = s * s - c * c;
        if (MathF.Abs(det) < 1e-3f) return (float.NaN, float.NaN, false);
        float l = (sx * s - sz * c) / det, w = (sz * s - sx * c) / det;
        return (l, w, MathF.Abs(det) >= 0.2f);
    }

    // ── Effect access (pattern: StellarExperimentLegacy TelegraphOverlay.Footprint/.Laser) ───────────────────
    private static Type? _effMgrType;
    private static PropertyInfo? _piEffectDict;
    private static MethodInfo? _miGetGo;
    private static bool _resolved;
    private static readonly List<(object Ze, GameObject? Go)> _fx = new();

    private static object? Dict()
    {
        if (!_resolved)
        {
            _resolved = true;
            try
            {
                _effMgrType = StellarInterop.FindType("Panda.ZEffect.ZEffectManager");
                if (_effMgrType != null) _piEffectDict = StellarInterop.FindPropertyUp(_effMgrType, "EffectDict");
            }
            catch (Exception ex) { Fail("resolve ZEffectManager", ex.Message); }
            if (_piEffectDict == null) Fail("ZEffectManager.EffectDict", "not found");
        }
        if (_effMgrType == null || _piEffectDict == null) return null;
        try { var mgr = StellarInterop.GetSingleton(_effMgrType); return mgr != null ? _piEffectDict.GetValue(mgr) : null; }
        catch (Exception ex) { Fail("EffectDict", ex.InnerException?.Message ?? ex.Message); return null; }
    }

    // ZDictionary<long,ZEffect>.Values via GetEnumerator/MoveNext/Current reflection (ZDictionary isn't a managed IEnumerable).
    private static List<(object Ze, GameObject? Go)> Effects()
    {
        _fx.Clear();
        var dict = Dict();
        if (dict == null) return _fx;
        try
        {
            object? values = StellarInterop.FindPropertyUp(dict.GetType(), "Values")?.GetValue(dict);
            if (values == null) return _fx;
            MethodInfo? getEnum = null;
            foreach (var m in values.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (m.Name == "GetEnumerator" && m.GetParameters().Length == 0) { getEnum = m; break; }
            object? en = getEnum?.Invoke(values, null);
            if (en == null) return _fx;
            MethodInfo? move = null;
            foreach (var m in en.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (m.Name == "MoveNext" && m.GetParameters().Length == 0) { move = m; break; }
            var cur = en.GetType().GetProperty("Current");
            if (move == null || cur == null) return _fx;
            int guard = 0;
            while (guard++ < 4096 && move.Invoke(en, null) is true)
                if (cur.GetValue(en) is { } ze) _fx.Add((ze, GoOf(ze)));
        }
        catch (Exception ex) { Fail("EffectDict enumerate", ex.InnerException?.Message ?? ex.Message); }
        return _fx;
    }

    private static GameObject? GoOf(object ze)
    {
        try
        {
            _miGetGo ??= ze.GetType().GetMethod("GetGo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                                                null, Type.EmptyTypes, null);
            if (_miGetGo?.Invoke(ze, null) is GameObject go && go != null) return go;
        }
        catch { }
        return null;
    }

    // runtimeData_[0].EffectId → EffectDict[EffectId] → GetGo(). null = not loaded yet / any miss.
    private static GameObject? DecalGo(object info, out long eid)
    {
        eid = 0;
        try
        {
            var rd = Get(info, "runtimeData_");
            if (rd == null) return null;
            var t = rd.GetType();
            if (Convert.ToInt32(t.GetProperty("Count")?.GetValue(rd) ?? 0) <= 0) return null;
            var elem = t.GetProperty("Item")?.GetValue(rd, new object[] { 0 });
            eid = Long(Get(elem, "EffectId"));
            if (eid == 0) return null;
            var dict = Dict();
            var item = dict?.GetType().GetProperty("Item");
            object? ze = null;
            try { ze = item?.GetValue(dict, new object[] { eid }); } catch { ze = null; }   // missing key throws
            return ze != null ? GoOf(ze) : null;
        }
        catch (Exception ex) { Fail("decal", ex.InnerException?.Message ?? ex.Message); return null; }
    }

    private static bool TryBounds(GameObject go, out Bounds bounds, out int count)
    {
        bounds = default; count = 0;
        try
        {
            var rends = go.GetComponentsInChildren<Renderer>(true);
            if (rends == null) return false;
            foreach (var r in rends)
            {
                if (r == null) continue;
                Bounds rb; try { rb = r.bounds; } catch { continue; }
                if (count++ == 0) bounds = rb; else bounds.Encapsulate(rb);
            }
            return count > 0;
        }
        catch { return false; }
    }

    private static IntPtr PtrOf(object o)
    {
        try { return ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)o).Pointer; } catch { return IntPtr.Zero; }
    }

    // ── Small helpers ────────────────────────────────────────────────────────────────────────────────────────
    private static void AppendPose(StringBuilder sb, long caster)
    {
        var pose = SafePose(caster);
        sb.Append(" caster=").Append(caster);
        if (pose.Ok) sb.Append(" casterPos=").Append(V(pose.Pos)).Append(" casterYaw=").Append(F(pose.Yaw));
        else sb.Append(" casterPos=unknown");
    }

    private static (bool Ok, Vector3 Pos, float Yaw) SafePose(long uuid)
    {
        try { return uuid != 0 && Pose != null ? Pose(uuid) : (false, default, float.NaN); }
        catch (Exception ex) { Fail("pose", ex.Message); return (false, default, float.NaN); }
    }

    // " ours{…}" for the raid ids the tracker has constants for; "" for every other show id.
    private static string OursText(long showId)
    {
        string s;
        try { s = Ours?.Invoke(showId) ?? ""; } catch { s = "?"; }
        return s.Length == 0 ? "" : " ours{" + s + "}";
    }
    private static void AppendOurs(StringBuilder sb, long showId) => sb.Append(OursText(showId));

    private static int SafeBase(long uuid)
    {
        try { return uuid != 0 && BaseOf != null ? BaseOf(uuid) : 0; }
        catch (Exception ex) { Fail("baseId", ex.Message); return 0; }
    }

    private static readonly Dictionary<(Type, string), PropertyInfo?> _props = new();
    private static readonly HashSet<string> _failed = new();

    private static object? Get(object? o, string name)
    {
        if (o == null) return null;
        try
        {
            var t = o.GetType();
            if (!_props.TryGetValue((t, name), out var pi)) _props[(t, name)] = pi = StellarInterop.FindPropertyUp(t, name);
            if (pi == null) { Fail(name, $"no property on {t.Name}"); return null; }
            return pi.GetValue(o);
        }
        catch (Exception ex) { Fail(name, ex.InnerException?.Message ?? ex.Message); return null; }
    }

    private static void Fail(string field, string msg)
    {
        if (_failed.Add(field)) _log?.Invoke($"[MechSize] read failed {field}: {msg}");
    }

    private static long Long(object? o) { try { return o == null ? 0 : Convert.ToInt64(o); } catch { return 0; } }
    private static float Norm180(float d) => ((d % 360f) + 540f) % 360f - 180f;
    private static string F(object? v) => v switch
    {
        float f  => float.IsNaN(f) ? "?" : f.ToString("0.00", CultureInfo.InvariantCulture),
        double d => d.ToString("0.00", CultureInfo.InvariantCulture),
        null     => "?",
        _        => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "?",
    };
    private static string V(object? v) => v is Vector3 p ? $"({F(p.x)},{F(p.y)},{F(p.z)})" : v == null ? "?" : Convert.ToString(v, CultureInfo.InvariantCulture) ?? "?";
}
