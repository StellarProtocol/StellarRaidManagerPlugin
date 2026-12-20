using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.RaidManager;

/// <summary>
/// Raid "warning telegraph" diagnostic (Developer Mode only, log-only — ported from the Experiment diagnostics lab). Goal: find where the buff-LESS lightning dodge
/// phase ("Watch out for the warnings and weave through", MessageTable 1331156) comes from — no buff fires during it
/// (Mechanic-Callouts.md "Raid tip banners"), so the ground telegraphs themselves are the only signal.
/// <list type="bullet">
/// <item><c>Panda.ZGame.ZWarningEffectShowInfo.Init(WarningEffectData, long showId, int categoryId, long fromUuid,
/// ZList&lt;Vector3&gt; targetPos, ZList&lt;long&gt; targetId, ZList&lt;float&gt; delayTime)</c> (dump.cs 188122) — the
/// per-telegraph setup. POSTFIX (Init must have stored CurData / clip timing first), but the ShowInfo is POOLED
/// (OnRent/OnRecycle) → everything is read INSIDE the postfix, nothing kept. Plain ref/value params — no <c>in</c>
/// struct (no trampoline crash).</item>
/// <item>Fallback <c>NormalShowComp.warningEffect(ZShowDataCore, long, int)</c> (dump.cs 185120, private) — logs host +
/// time only, and only while Init has never fired (the tell for an AOT-inlined Init, Boss-Cast-Bar-Tracking.md).</item>
/// <item><c>Panda.CallLuaBridge.ShowTips(int configId, LuaTable)</c> (dump.cs 121560) — the C#→Lua tip call. Cheap to hook,
/// but server/Lua-originated banners never pass through it, so silence here proves nothing.</item>
/// </list>
/// LOG output is gated by <see cref="Active"/> (tracker: raid scenes 13021-13023 only) and rate-limited. Independently,
/// the Mechanic Recorder sets the <c>Rec*</c> sinks while recording (ANY scene, MechanicCalloutTracker.Recorder.Warn.cs):
/// every call is handed over un-throttled — the sink only builds a line and enqueues it (writer thread does the IO).
/// The [MechSize] probe (<see cref="SizeActive"/>, McSizeProbe) is a third, independent consumer: ANY scene, any show id,
/// while Developer Mode + "Telegraph sizes + warnings" is on (MechanicCalloutTracker.SizeDiag.cs's own 10 Hz tick).
/// Installed on first need (World tick with "Telegraph sizes + warnings" on, or a recording start) and UNINSTALLED again
/// (<see cref="Uninstall"/>, user decision 2026-11-24) once neither needs it / Developer Mode turns off — so a normal
/// player never carries these postfixes. The targets are cold (once per telegraph / tip, no <c>in</c> params), not the
/// per-frame hot methods the "never unpatch at runtime" rule (Framework-Interop-Foundation.md §3) guards against.
/// The framework's IHarmonyHost still unpatches whatever is left on plugin dispose.
/// </summary>
internal static class McWarnPatch
{
    public static bool Active;
    /// <summary>[MechSize] probe armed (any scene, World + not loading, Developer Mode + Telegraph switch).</summary>
    public static bool SizeActive;
    public static bool Installed { get; private set; }
    public static int  InitCalls, FallbackCalls, TipCalls;

    // Recorder sinks (null = not recording). Called synchronously inside the postfix, on the game thread.
    public static Action<WarnRecord>? RecInit;
    public static Action<long, long, int>? RecFallback;   // (host uuid, showId, cat)
    public static Action<int>? RecTip;                    // ShowTips configId
    private static bool _initLogged, _fallbackLogged;

    // PRODUCTION sink — the non-developer consumer (Mirror Judgment / Moonveil rules, MechanicCalloutTracker.Rules.Mirror.Warns.cs):
    // (show id, host uuid, category id) for the show ids in LiveShows, set only while the player is in one of those scenes (the
    // rules time every hit from the telegraph START — Mechanic-Callouts.md "Timing rules"). Filtered on the show id BEFORE
    // the host read, so other telegraphs cost one HashSet lookup. Cold: once per telegraph, a few per second at most.
    // The category id carries the Moonveil Hide and Seek verdict (warn 881909: 0 = red / rule not met, 1 = green).
    public static Action<long, long, int>? Live;
    public static HashSet<long>? LiveShows;
    // Tip sink of the same production consumer (Twilight's Edge: Rune Wheel start / success, Phantom Ring, Ember tips —
    // the ShowTips configId). Cold: once per tip banner.
    public static Action<int>? LiveTip;

    // Tracker-side readers (same entity/position/BaseId paths the tracker scans with): (uuid, entity or null) → text.
    public static Func<long, object?, string>? Describe;

    private static Action<string>? _log;
    private const int MaxPerSec = 40;
    private static long _winStart;
    private static int  _winCalls, _suppressed;
    private static readonly Dictionary<long, int> _suppressedByHost = new();

    private static Harmony? _harmony;

    public static void Install(Harmony harmony, Action<string> log)
    {
        if (Installed) return;
        Installed = true;
        _harmony = harmony;
        _log = log;
        bool init = Patch(harmony, FindByArity("Panda.ZGame.ZWarningEffectShowInfo", "Init", 7), nameof(PostfixInit));
        bool fb   = Patch(harmony, FindByArity("Panda.ZGame.NormalShowComp", "warningEffect", 3), nameof(PostfixWarningEffect));
        bool tips = Patch(harmony, FindByArity("Panda.CallLuaBridge", "ShowTips", 2), nameof(PostfixShowTips));
        log($"[MechWarn] hook installed={init} (fallback warningEffect={fb}, CallLuaBridge.ShowTips={tips})");
    }

    /// <summary>Removes the three postfixes (this Harmony instance carries nothing else) and drops every sink.</summary>
    public static void Uninstall()
    {
        Active = false; SizeActive = false;
        RecInit = null; RecFallback = null; RecTip = null;
        if (!Installed) return;
        Installed = false;
        _initLogged = _fallbackLogged = false;
        InitCalls = FallbackCalls = TipCalls = 0;
        try { _harmony?.UnpatchSelf(); }
        catch (Exception ex) { _log?.Invoke($"[MechWarn] unpatch failed: {ex.Message}"); }
        _log?.Invoke("[MechWarn] hook uninstalled");
    }

    // Name + arity over Public|NonPublic|Instance|Static (warningEffect is private; ShowTips is static). Interop param
    // types are Il2Cpp wrappers, so an exact-signature GetMethod is not attempted.
    private static MethodInfo? FindByArity(string type, string name, int arity)
    {
        var t = StellarInterop.FindType(type);
        if (t == null) { _log?.Invoke($"[MechWarn] type {type} not found"); return null; }
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (m.Name == name && !m.IsGenericMethodDefinition && m.GetParameters().Length == arity) return m;
        _log?.Invoke($"[MechWarn] {type}.{name}/{arity} not found");
        return null;
    }

    private static bool Patch(Harmony h, MethodInfo? target, string postfix)
    {
        if (target == null) return false;
        try
        {
            h.Patch(target, postfix: new HarmonyMethod(typeof(McWarnPatch), postfix));
            _log?.Invoke($"[MechWarn] patched {target.DeclaringType?.Name}.{target.Name} (postfix)");
            return true;
        }
        catch (Exception ex) { _log?.Invoke($"[MechWarn] patch {target.Name} failed: {ex.Message}"); return false; }
    }

    // ── Hooks ────────────────────────────────────────────────────────────────────────────────────────────────
    // Recorder first (un-throttled, any scene), then the [MechSize] probe (any scene, own rate limit), then the raid-only
    // rate-limited [MechWarn] line.
    private static void PostfixInit(object __instance, object __0, long __1, int __2, long __3, object __4, object __5, object __6)
    {
        var rec = RecInit;
        var live = Live;
        var shows = LiveShows;
        bool wantLive = live != null && shows != null && shows.Contains(__1);
        if (!Active && !SizeActive && rec == null && !wantLive) return;
        try
        {
            InitCalls++;
            if (Active && !_initLogged) { _initLogged = true; _log?.Invoke($"[MechWarn] first call (ZWarningEffectShowInfo.Init) at {Now()}"); }
            var host = Get(__instance, "Host", "ShowInfo.Host");
            long hostUuid = Long(Get(host, "Uuid", "ZEntity.Uuid"));
            if (wantLive)
            {
                try { live!(__1, hostUuid, __2); }
                catch (Exception ex) { Fail("Live", ex.InnerException?.Message ?? ex.Message); }
            }
            if (rec != null)
            {
                try { rec(ReadRecord(__instance, hostUuid, __0, __1, __2, __3, __4, __5, __6)); }
                catch (Exception ex) { Fail("RecInit", ex.InnerException?.Message ?? ex.Message); }
            }
            if (SizeActive) McSizeProbe.OnInit(__instance, __0, __1, __2, hostUuid, __3);   // [MechSize] (log-only, own try/catch)
            if (!Active || Throttled(hostUuid)) return;
            _log?.Invoke(DescribeInit(__instance, host, hostUuid, __0, __1, __2, __3, __4, __5, __6));
        }
        catch (Exception ex) { Fail("PostfixInit", ex.InnerException?.Message ?? ex.Message); }
    }

    private static void PostfixWarningEffect(object __instance, long __1, int __2)
    {
        var rec = RecFallback;
        if (!Active && rec == null) return;
        try
        {
            FallbackCalls++;
            if (Active && !_fallbackLogged)
            {
                _fallbackLogged = true;
                _log?.Invoke($"[MechWarn] first fallback call (NormalShowComp.warningEffect) at {Now()} initCalls={InitCalls}");
            }
            if (InitCalls > 0) return;                       // Init fires → it carries the full detail; fallback just counts
            // NormalShowComp.Show (ZShow).Model (ZModel).Host (internal ZEntity) — ZShowComp has no direct entity link.
            var host = Get(Get(Get(__instance, "Show", "ShowComp.Show"), "Model", "ZShow.Model"), "Host", "ZModel.Host");
            long uuid = Long(Get(host, "Uuid", "ZEntity.Uuid"));
            rec?.Invoke(uuid, __1, __2);
            if (!Active || Throttled(uuid)) return;
            _log?.Invoke($"[MechWarn] {Now()} fallback warningEffect showId={__1} cat={__2} host{{{Desc(uuid, host)}}}");
        }
        catch (Exception ex) { Fail("PostfixWarningEffect", ex.InnerException?.Message ?? ex.Message); }
    }

    private static void PostfixShowTips(int __0)
    {
        var rec = RecTip;
        var live = LiveTip;
        if (!Active && rec == null && live == null) return;
        TipCalls++;
        try { rec?.Invoke(__0); } catch (Exception ex) { Fail("RecTip", ex.Message); }
        try { live?.Invoke(__0); } catch (Exception ex) { Fail("LiveTip", ex.Message); }
        if (!Active) return;
        _log?.Invoke($"[MechWarn] {Now()} tip configId={__0}{(__0 >= 1331144 && __0 <= 1331159 ? " (raid mechanic banner)" : "")}");
    }

    // ── Recorder copy: everything read NOW (the ShowInfo and its ZLists are pooled and reused after Init) ──────
    private static WarnRecord ReadRecord(object info, long hostUuid, object data, long showId, int cat, long fromUuid,
                                         object? targetPos, object? targetId, object? delayTime)
    {
        var w = new WarnRecord { ShowId = showId, Cat = cat, Host = hostUuid, From = fromUuid,
                                 Clip = Flt(Get(info, "ClipDurationTime", "ShowInfo.ClipDurationTime")) };
        // Runtime instance size (Boss-Telegraph-Geometry.md: scale_ = the real world size, Share2 dims are shader params).
        if (Get(info, "scale_", "ShowInfo.scale_") is Vector3 sc) w.Scale = sc;
        if (Get(info, "offset_", "ShowInfo.offset_") is Vector3 of) w.Offset = of;
        var bs = Get(data, "BaseShare", "ShowDataBase.BaseShare");
        if (bs != null) w.Dur = Flt(Get(bs, "duration", "BaseShare.duration"));
        var share = Get(data, "Share2", "WarningEffectData.Share2");
        if (share != null)
        {
            w.Shape  = (int)Long(Get(share, "WarningType", "Share2.WarningType"));
            w.Circle = Flt(Get(share, "CircleRange", "Share2.CircleRange"));
            w.Line   = Flt(Get(share, "LineWidth", "Share2.LineWidth"));
            w.Sector = Flt(Get(share, "SectorRange", "Share2.SectorRange"));
            w.SecNum = (int)Long(Get(share, "SectorNum", "Share2.SectorNum"));
            w.Face    = Bit(Get(share, "FaceToTarget", "Share2.FaceToTarget"));
            w.FixRot  = Bit(Get(share, "FixRot", "Share2.FixRot"));
            w.TgtType = (int)Long(Get(share, "warningTargetType", "Share2.warningTargetType"));
            w.WCount  = (int)Long(Get(share, "WarningCount", "Share2.WarningCount"));
        }
        int nPos = Count(targetPos, "targetPos"), nId = Count(targetId, "targetId"), nDelay = Count(delayTime, "delayTime");
        w.Tp = new Vector3[nPos];
        for (int i = 0; i < nPos; i++) w.Tp[i] = Item(targetPos!, i, "targetPos") is Vector3 p ? p : new Vector3(float.NaN, float.NaN, float.NaN);
        w.Tid = new long[nId];
        for (int i = 0; i < nId; i++) w.Tid[i] = Long(Item(targetId!, i, "targetId"));
        w.Delay = new float[nDelay];
        for (int i = 0; i < nDelay; i++) w.Delay[i] = Flt(Item(delayTime!, i, "delayTime"));
        return w;
    }

    private static int Bit(object? o) => o is bool b ? (b ? 1 : 0) : -1;   // -1 = unreadable

    private static float Flt(object? o)
    {
        try { return o == null ? float.NaN : Convert.ToSingle(o, CultureInfo.InvariantCulture); } catch { return float.NaN; }
    }

    // ── Init detail ──────────────────────────────────────────────────────────────────────────────────────────
    private static string DescribeInit(object info, object? host, long hostUuid, object data, long showId, int cat,
                                       long fromUuid, object? targetPos, object? targetId, object? delayTime)
    {
        var sb = new StringBuilder(256);
        sb.Append("[MechWarn] ").Append(Now()).Append(" init#").Append(InitCalls)
          .Append(" host{").Append(Desc(hostUuid, host)).Append('}')
          .Append(" from={").Append(fromUuid == 0 ? "0" : Desc(fromUuid, null)).Append('}')
          .Append(" showId=").Append(showId).Append(" cat=").Append(cat)
          .Append(" clipDur=").Append(F(Get(info, "ClipDurationTime", "ShowInfo.ClipDurationTime")));

        var share = Get(data, "Share2", "WarningEffectData.Share2");
        if (share != null)
            sb.Append(" share{type=").Append(Get(share, "WarningType", "Share2.WarningType"))
              .Append(" circle=").Append(F(Get(share, "CircleRange", "Share2.CircleRange")))
              .Append(" line=").Append(F(Get(share, "LineWidth", "Share2.LineWidth")))
              .Append(" sector=").Append(F(Get(share, "SectorRange", "Share2.SectorRange")))
              .Append(" secNum=").Append(Get(share, "SectorNum", "Share2.SectorNum"))
              .Append(" count=").Append(Get(share, "WarningCount", "Share2.WarningCount"))
              .Append(" tgtType=").Append(Get(share, "warningTargetType", "Share2.warningTargetType")).Append('}');
        else sb.Append(" share=null");
        var bs = Get(data, "BaseShare", "ShowDataBase.BaseShare");
        if (bs != null)
            sb.Append(" base{start=").Append(F(Get(bs, "start", "BaseShare.start")))
              .Append(" dur=").Append(F(Get(bs, "duration", "BaseShare.duration")))
              .Append(" effectId=").Append(Get(bs, "effectId", "BaseShare.effectId")).Append('}');
        else sb.Append(" base=null");
        sb.Append(" fx=").Append(Get(data, "fxpath", "EffectData.fxpath") ?? "-");

        int nPos = Count(targetPos, "targetPos"), nId = Count(targetId, "targetId"), nDelay = Count(delayTime, "delayTime");
        int n = Math.Max(nPos, Math.Max(nId, nDelay));
        sb.Append(" targets=").Append(nPos).Append('/').Append(nId).Append('/').Append(nDelay);
        for (int i = 0; i < n && i < 32; i++)
        {
            sb.Append(" [").Append(i).Append(':');
            if (i < nPos && Item(targetPos!, i, "targetPos") is Vector3 p)
            {
                int cell = RaidArena.NearestCell(p.x, p.z);
                sb.Append(" pos=(").Append(F(p.x)).Append(',').Append(F(p.y)).Append(',').Append(F(p.z)).Append(')')
                  .Append(" cell=").Append(cell >= 0 ? RaidArena.Cells[cell].Name : "none")
                  .Append(" arena=").Append(RaidArena.ByY(p.y));
            }
            if (i < nDelay) sb.Append(" delay=").Append(F(Item(delayTime!, i, "delayTime")));
            if (i < nId)    sb.Append(" id=").Append(Item(targetId!, i, "targetId"));
            sb.Append(']');
        }
        if (n > 32) sb.Append(" …+").Append(n - 32);
        return sb.ToString();
    }

    private static string Desc(long uuid, object? ent)
    {
        if (uuid == 0 && ent == null) return "none";
        try { return Describe?.Invoke(uuid, ent) ?? $"uuid={uuid}"; }
        catch (Exception ex) { Fail("Describe", ex.Message); return $"uuid={uuid}"; }
    }

    // ── Throttle: > 40 calls in a 1 s window → count only; the summary prints when the window rolls ──────────
    private static bool Throttled(long host)
    {
        long now = Environment.TickCount64;
        if (now - _winStart >= 1000) { FlushWindow(); _winStart = now; }
        if (++_winCalls <= MaxPerSec) return false;
        _suppressed++;
        _suppressedByHost.TryGetValue(host, out int c);
        _suppressedByHost[host] = c + 1;
        return true;
    }

    /// <summary>Tracker tick: print a pending throttle summary even when no further call rolls the window.</summary>
    public static void Flush()
    {
        if (_suppressed > 0 && Environment.TickCount64 - _winStart >= 1000) FlushWindow();
    }

    private static void FlushWindow()
    {
        if (_suppressed > 0)
        {
            var sb = new StringBuilder();
            foreach (var kv in _suppressedByHost) sb.Append(' ').Append(kv.Key).Append('×').Append(kv.Value);
            _log?.Invoke($"[MechWarn] {Now()} throttled: {_winCalls} calls in 1 s, {_suppressed} not detailed (by host:{sb})");
        }
        _winCalls = 0; _suppressed = 0; _suppressedByHost.Clear();
    }

    // ── Reflection (IL2CPP fields surface as PROPERTIES; base chain walked for inherited Host / BaseShare) ────
    private static readonly Dictionary<(Type, string), PropertyInfo?> _props = new();
    private static readonly Dictionary<Type, (PropertyInfo? Count, PropertyInfo? Item)> _listProps = new();
    private static readonly HashSet<string> _failed = new();

    private static object? Get(object? o, string name, string field)
    {
        if (o == null) return null;
        try
        {
            var t = o.GetType();
            if (!_props.TryGetValue((t, name), out var pi)) _props[(t, name)] = pi = FindProp(t, name);
            if (pi == null) { Fail(field, $"no property on {t.Name}"); return null; }
            return pi.GetValue(o);
        }
        catch (Exception ex) { Fail(field, ex.InnerException?.Message ?? ex.Message); return null; }
    }

    private static PropertyInfo? FindProp(Type t, string name)
    {
        for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            var p = cur.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null) return p;
        }
        return null;
    }

    // ZList<T> is not IEnumerable — Count + Item indexer (cached per list type).
    private static (PropertyInfo? Count, PropertyInfo? Item) ListProps(object list)
    {
        var t = list.GetType();
        if (!_listProps.TryGetValue(t, out var p)) _listProps[t] = p = (t.GetProperty("Count"), t.GetProperty("Item"));
        return p;
    }

    private static int Count(object? list, string field)
    {
        if (list == null) return 0;
        try { return Convert.ToInt32(ListProps(list).Count?.GetValue(list) ?? 0); }
        catch (Exception ex) { Fail(field + ".Count", ex.InnerException?.Message ?? ex.Message); return 0; }
    }

    private static object? Item(object list, int i, string field)
    {
        try { return ListProps(list).Item?.GetValue(list, new object[] { i }); }
        catch (Exception ex) { Fail(field + ".Item", ex.InnerException?.Message ?? ex.Message); return null; }
    }

    // Logged once per field, and only while a developer log consumer is armed (raid [MechWarn] or [MechSize]) — a plain
    // recording stays silent and the field is still reported the first time it fails with a log consumer on.
    private static void Fail(string field, string msg)
    {
        if ((Active || SizeActive) && _failed.Add(field)) _log?.Invoke($"[MechWarn] read failed {field}: {msg}");
    }

    private static long Long(object? o)
    {
        try { return o == null ? 0 : Convert.ToInt64(o); } catch { return 0; }
    }

    private static string F(object? v) => v switch
    {
        float f  => f.ToString("0.00", CultureInfo.InvariantCulture),
        double d => d.ToString("0.00", CultureInfo.InvariantCulture),
        null     => "?",
        _        => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "?",
    };

    private static string Now() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    public static string SummaryText => $"init={InitCalls} fallback={FallbackCalls} tips={TipCalls}";
}

/// <summary>One ground telegraph, copied out of the pooled ShowInfo inside the Init postfix (recorder <c>warn</c> event).
/// Target positions are the raw ZList&lt;Vector3&gt; values = Unity world space, the same frame as the recorder's
/// ModelGoComp positions. NaN = unreadable.</summary>
internal sealed class WarnRecord
{
    public long ShowId, Host, From;
    public int Cat, Shape = -1, SecNum, Face = -1, FixRot = -1, TgtType, WCount;
    public float Dur = float.NaN, Clip = float.NaN, Circle = float.NaN, Line = float.NaN, Sector = float.NaN;
    public Vector3? Scale, Offset;   // ShowInfo.scale_ / offset_ (null = unreadable)
    public Vector3[] Tp = Array.Empty<Vector3>();
    public long[] Tid = Array.Empty<long>();
    public float[] Delay = Array.Empty<float>();
}
