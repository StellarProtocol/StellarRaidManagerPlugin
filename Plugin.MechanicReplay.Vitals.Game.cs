using System;
using Stellar.Abstractions.Services;
using System.Linq.Expressions;
using System.Reflection;
using Il2CppInterop.Runtime;

namespace Stellar.RaidManager;

// ── Mechanic Replay › HP bars: the game's OWN overhead bar without an entity (Vitals.cs path A) ────────────────────────
//
// Panda.Hud.HudTitleRender (ZSingleton, dump.cs 173773): RegisterTitle(long titleId, float goHeight, Func<Vector3>
// getHudPos, bool isFront) / GetTitle(id) → HudTitle / ReleaseTitle(id). HudTitle (173371): public field groups_
// (HudLayoutGroups), PushBlood(EHudTitleType, in HudBloodLogicData, HudLayoutGroups, bool isBattle) (173558) and
// SetBloodPos(in HudBloodLogicData, bool isBattle, bool isFirst) (173564). HudBloodLogicData {long Blood, MaxBlood, Shield,
// Rainbow; bool IsVulnerability, IsGray} (173637).
// `in` parameters may be CALLED (never patch them — trampoline crash class): bound once into compiled delegates that build
// the struct in a local and pass it by reference. The Func is an Il2Cpp delegate (DelegateSupport.ConvertDelegate of our
// managed Func — kept referenced on the slot until its title is released); the game calls it every LateUpdate.
// INFERRED (to be confirmed in the game): getHudPos = the WORLD point the bar hangs at (the game's HudComp returns its
// hudPos_ = head bone + 0.2 m), goHeight = the model height. Title ids are negative (RpHpIdBase) so they can never collide
// with an entity uuid.
// Any failure (type / method missing, a throw, GetTitle null) switches the session to our own bars (RpHpFallback) — logged.
public sealed partial class Plugin
{
    private const int RpHudPlayerBlood = 2000, RpHudMonsterBlood = 2002;   // EHudTitleType EPlayerBlood / EInitiativeMonsterBlood

    private bool RpHpRegister(RpHpState s, long id, float headH, string who)
    {
        if (!RpHudBind()) { RpHpFallback("HudTitleRender API not found"); return false; }
        try
        {
            var mgr = StellarInterop.GetSingleton(_rpHudRenderT!);
            if (mgr == null) { RpHpFallback("HudTitleRender unavailable"); return false; }
            var fn = _rpHudConv!.Invoke(null, new object[] { s.Head! });
            _rpHudRegister!.Invoke(mgr, new object?[] { id, headH, fn, false });
            s.Id = id; s.Fn = fn;                               // registered: released on every path from here
            _rpHpReg.Add(s);
            var title = _rpHudGetTitle!.Invoke(mgr, new object[] { id });
            var groups = title != null ? _rpHudGroups!(title) : null;
            if (title == null || groups == null) { RpHpFallback($"GetTitle({id}) gave {(title == null ? "no title" : "no groups_")}"); return false; }
            s.Title = title; s.Groups = groups; s.Pushed = false;
            s.SentFrac = s.SentSh = -2f;
            if (!_rpHpPathLogged)
            {
                _rpHpPathLogged = true;
                _services.Log.Info($"[MechReplay] HP bars: the game's own overhead bar (HudTitleRender title {id} on {who}, head {headH:0.##} m)");
            }
            return true;
        }
        catch (Exception ex) { RpHpFallback("RegisterTitle failed: " + (ex.InnerException?.Message ?? ex.Message)); return false; }
    }

    private void RpHpPush(RpHpState s, bool player)
    {
        long max = Math.Max(1L, s.Max);
        long hp = (long)Math.Round(s.Frac * (double)max), sh = (long)Math.Round(s.Sh * (double)max);
        try
        {
            if (!s.Pushed) { _rpHudPush!(s.Title!, s.Groups!, player ? RpHudPlayerBlood : RpHudMonsterBlood, hp, max, sh, s.Gray); s.Pushed = true; }
            else _rpHudSetPos!(s.Title!, hp, max, sh, s.Gray);
            s.SentFrac = s.Frac; s.SentSh = s.Sh; s.SentGray = s.Gray;
        }
        catch (Exception ex) { RpHpFallback((s.Pushed ? "SetBloodPos" : "PushBlood") + " failed: " + (ex.InnerException?.Message ?? ex.Message)); }
    }

    private void RpHpRelease(RpHpState s)
    {
        long id = s.Id;
        s.Id = 0; s.Title = s.Groups = null; s.Pushed = false;
        _rpHpReg.Remove(s);
        if (id == 0) return;
        try
        {
            var mgr = _rpHudRenderT != null ? StellarInterop.GetSingleton(_rpHudRenderT) : null;
            if (mgr != null) _rpHudRelease!.Invoke(mgr, new object[] { id });
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] HP bars: ReleaseTitle({id}) failed: {ex.InnerException?.Message ?? ex.Message}"); }
        s.Fn = null;                                          // the game no longer calls it: let it go
    }

    private void RpHpReleaseAll()
    {
        for (int i = _rpHpReg.Count - 1; i >= 0; i--) RpHpRelease(_rpHpReg[i]);
        _rpHpReg.Clear();
    }

    // Path A failed: every game title released, our own bars from now on (this session).
    private void RpHpFallback(string why)
    {
        if (_rpHpSelf) return;
        _rpHpSelf = true;
        RpHpReleaseAll();
        _services.Log.Info($"[MechReplay] HP bars: the game's overhead bar is not usable ({why}) → drawn by RaidManager under the names");
        RpNamesSync();
    }

    // ── reflection, bound once ─────────────────────────────────────────────────────────────────────────────────────
    private static bool _rpHudBound, _rpHudBindOk;
    private static Type? _rpHudRenderT;
    private static MethodInfo? _rpHudRegister, _rpHudGetTitle, _rpHudRelease, _rpHudConv;
    private static Func<object, object?>? _rpHudGroups;
    private static Action<object, object, int, long, long, long, bool>? _rpHudPush;   // PushBlood(type, in data, groups, true)
    private static Action<object, long, long, long, bool>? _rpHudSetPos;             // SetBloodPos(in data, true, false)

    private bool RpHudBind()
    {
        if (_rpHudBound) return _rpHudBindOk;
        _rpHudBound = true;
        try
        {
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
            _rpHudRenderT = StellarInterop.FindType("Panda.Hud.HudTitleRender") ?? throw new InvalidOperationException("HudTitleRender not found");
            var titleT = StellarInterop.FindType("Panda.Hud.HudTitle") ?? throw new InvalidOperationException("HudTitle not found");
            foreach (var mi in _rpHudRenderT.GetMethods(I))
            {
                var ps = mi.GetParameters();
                if (mi.Name == "RegisterTitle" && ps.Length == 4 && ps[0].ParameterType == typeof(long)) _rpHudRegister = mi;
                else if (mi.Name == "GetTitle" && ps.Length == 1) _rpHudGetTitle = mi;
                else if (mi.Name == "ReleaseTitle" && ps.Length == 1) _rpHudRelease = mi;
            }
            if (_rpHudRegister == null || _rpHudGetTitle == null || _rpHudRelease == null) throw new InvalidOperationException("RegisterTitle / GetTitle / ReleaseTitle not found");
            var funcT = _rpHudRegister.GetParameters()[2].ParameterType;          // Il2CppSystem.Func<Vector3>
            _rpHudConv = typeof(DelegateSupport).GetMethod("ConvertDelegate", BindingFlags.Public | BindingFlags.Static)!.MakeGenericMethod(funcT);

            MethodInfo? push = null, setPos = null;
            foreach (var mi in titleT.GetMethods(I))
            {
                var ps = mi.GetParameters();
                if (mi.Name == "PushBlood" && ps.Length == 4 && ps[1].ParameterType.IsByRef) push = mi;
                else if (mi.Name == "SetBloodPos" && ps.Length == 3 && ps[0].ParameterType.IsByRef) setPos = mi;
            }
            if (push == null || setPos == null) throw new InvalidOperationException("PushBlood / SetBloodPos not found");
            var pp = push.GetParameters();
            var dataT = pp[1].ParameterType.GetElementType()!;
            var groupsT = pp[2].ParameterType;

            var oT = Expression.Parameter(typeof(object), "title");
            var oG = Expression.Parameter(typeof(object), "groups");
            var type = Expression.Parameter(typeof(int), "type");
            var hp = Expression.Parameter(typeof(long), "hp");
            var max = Expression.Parameter(typeof(long), "max");
            var sh = Expression.Parameter(typeof(long), "sh");
            var gray = Expression.Parameter(typeof(bool), "gray");
            var d = Expression.Variable(dataT, "d");
            Expression Fill() => Expression.Block(
                Expression.Assign(d, Expression.New(dataT)),
                Expression.Assign(Expression.PropertyOrField(d, "Blood"), hp),
                Expression.Assign(Expression.PropertyOrField(d, "MaxBlood"), max),
                Expression.Assign(Expression.PropertyOrField(d, "Shield"), sh),
                Expression.Assign(Expression.PropertyOrField(d, "IsGray"), gray));
            var title = Expression.Convert(oT, titleT);
            _rpHudPush = Expression.Lambda<Action<object, object, int, long, long, long, bool>>(Expression.Block(new[] { d }, Fill(),
                Expression.Call(title, push, Expression.Convert(type, pp[0].ParameterType), d, Expression.Convert(oG, groupsT),
                    Expression.Constant(true))), oT, oG, type, hp, max, sh, gray).Compile();
            _rpHudSetPos = Expression.Lambda<Action<object, long, long, long, bool>>(Expression.Block(new[] { d }, Fill(),
                Expression.Call(title, setPos, d, Expression.Constant(true), Expression.Constant(false))), oT, hp, max, sh, gray).Compile();

            var groupsPi = StellarInterop.FindPropertyUp(titleT, "groups_") ?? throw new InvalidOperationException("HudTitle.groups_ not found");
            _rpHudGroups = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(Expression.Property(Expression.Convert(oT, titleT), groupsPi), typeof(object)), oT).Compile();
            _rpHudBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] HP bars: game overhead bar API unavailable: {ex.Message}"); }
        return _rpHudBindOk;
    }
}
