using System;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// ── Mechanic Replay › Players: the weapon IN HAND (drawn), not on the back ─────────────────────────────────────────────
//
// fw 2.40 SummonOptions.ShowWeapon made the weapon visible, but it hung on the back mount (ProfessionTable Mount[0]
// `ep_buff01_point`): in game a player draws it in combat (TakeWeaponInBattle; Mount[1] = hand `ap_r_weapon01_point`) and
// that is driven by the entity's WeaponComp (dump 225664: changeWeaponOnHand / updateWeaponState / setModelAnimWeaponState(in
// WeaponOriginData) — in-struct, AVOIDED) — a summon has no entity, so nobody draws it. A raid replay = always in combat →
// every replay player holds it for the whole replay. Dead players: left as they are (no special case).
// Routes on the bare MODEL (static research only; which one works is logged — `weapons: drawn via <route> on <name>`):
//   a. ZModel.SetLuaAttr(EAttrModelType.EModelWeaponIsTake = 1508, true) (dump 178763 / the plain bool overload 262411);
//      INFERRED: AnimTakeWeaponAttrWatcher (243654) watches it → AnimWeaponComp.RefreshMountToHand → MountComp.takeWeapon.
//   b. ZModel.AnimWeaponComp (AnimWeaponCompBase, 248553) .RefreshMountToHand(forceRefresh: true) (248627).
//   b2. b with the comp's protected `forceMountToHand_` (0x41) set true first (an IL2CPP field = a PROPERTY in the interop).
//   c. ZModel.MountComp (MountCompBase, 250349) .RefreshWeapon() (250445) — re-places the mounted weapon (takeWeapon).
// Check after each step (next tick, ≥ RpWpCheckMs): AnimWeaponCompBase.IsMountToHand. ⚠️ ASSUMED that flag = "weapon in the
// hand"; it is a flag, not the mesh's parent bone — the in-game look is the real proof. Each later route only runs when the
// earlier one left the flag false; the route that worked is applied first on the next models (one ladder per model).
// Re-assert: once drawn, the flag is re-read ≤ 1 Hz; false again (the game reverted it) → the winning route again + a log.
// Release (ours): `forceMountToHand_` back to false and the attr to false BEFORE the framework recycles the pooled model (a
// recycled model must not keep a forced hand mount). ⚠️ A framework-side release (scene change / SceneBound) recycles first —
// nothing can be undone then; only route b2 leaves anything behind that the attr reset does not cover.
// Performance (§7): cold per model (≤ 5 steps, then one bool getter per second per player through compiled delegates on the
// cached wrappers — no allocation, no reflection per call).
public sealed partial class Plugin
{
    private const long RpWpCheckMs = 250, RpWpAssertMs = 1000;
    private const int  RpAttrModelWeaponIsTake = 1508;
    private const byte RpWpNone = 0, RpWpAttr = 1, RpWpRefresh = 2, RpWpForce = 3, RpWpMount = 4, RpWpDone = 10, RpWpGaveUp = 11;
    private static readonly string[] RpWpNames = { "-", "attr EModelWeaponIsTake", "RefreshMountToHand(force)", "forceMountToHand_ + RefreshMountToHand", "MountComp.RefreshWeapon" };

    private byte _rpWpBest = RpWpAttr;                        // the route that worked last (first tried on the next model)
    private bool _rpWpFirstLogged;
    private int _rpWpDrawn, _rpWpFailed, _rpWpReverts;        // per load (summary at Unload)
    private readonly int[] _rpWpByRoute = new int[5];

    /// <summary>10 Hz, per Ready player summon (RpPlayersTick).</summary>
    private void RpWpTick(RpPlayer p, long now)
    {
        if (p.WpStep == RpWpGaveUp || now < p.WpAt || p.H == null) return;
        if (!RpWpBind()) { p.WpStep = RpWpGaveUp; return; }
        if (p.WpModel == null)
        {
            try { p.WpModel = p.H.Model is { } m ? RpDbMatAsModel(m) : null; } catch { p.WpModel = null; }
            if (p.WpModel == null) return;                      // model not there yet → next tick
        }
        if (p.WpStep == RpWpNone) { p.WpTried = 0; RpWpStep(p, _rpWpBest, now, null); return; }
        bool inHand;
        try { inHand = RpWpInHand(p); } catch { inHand = false; }
        if (p.WpStep == RpWpDone)
        {
            p.WpAt = now + RpWpAssertMs;
            if (inHand) return;
            _rpWpReverts++;
            if (p.WpReverts++ == 0)
                _services.Log.Info($"[MechReplay] weapons: {p.Ent.Name} lost the hand mount (game reverted it) → re-applying {RpWpNames[p.WpRoute]}");
            RpWpTry(p, p.WpRoute, out _);
            if (p.WpRoute != RpWpMount) RpWpTry(p, RpWpMount, out _);
            return;
        }
        // A route step was applied last tick: did it work?
        if (inHand)
        {
            p.WpStep = RpWpDone; p.WpAt = now + RpWpAssertMs;
            _rpWpBest = p.WpRoute; _rpWpDrawn++; _rpWpByRoute[p.WpRoute]++;
            // c also after a flag route: re-places the weapon object on the (new) mount, in case the flag alone does not.
            if (p.WpRoute != RpWpMount) RpWpTry(p, RpWpMount, out _);
            if (!_rpWpFirstLogged)
            {
                _rpWpFirstLogged = true;
                _services.Log.Info($"[MechReplay] weapons: drawn via {RpWpNames[p.WpRoute]} on {p.Ent.Name} (IsMountToHand true)");
            }
            return;
        }
        RpWpStep(p, RpWpNext((byte)(p.WpTried | (1 << p.WpRoute))), now, "IsMountToHand still false");
    }

    // Applies the next untried route (a route that throws counts as failed → the one after it, same tick); none left → give up.
    private void RpWpStep(RpPlayer p, byte route, long now, string? prevWhy)
    {
        while (true)
        {
            if (p.WpRoute != RpWpNone && prevWhy != null) p.WpTried |= (byte)(1 << p.WpRoute);
            if (route == RpWpNone)
            {
                p.WpStep = RpWpGaveUp;
                if (_rpWpFailed++ == 0)
                    _services.Log.Warning($"[MechReplay] weapons: every route failed on {p.Ent.Name} (last: {prevWhy}) — the weapon stays on the back");
                return;
            }
            if (prevWhy != null && _rpWpDrawn + _rpWpFailed == 0)   // the ladder is logged until the first model settles (per load)
                _services.Log.Info($"[MechReplay] weapons: {RpWpNames[p.WpRoute]} failed ({prevWhy} on {p.Ent.Name}) → trying {RpWpNames[route]}");
            p.WpRoute = route;
            if (RpWpTry(p, route, out var err)) { p.WpStep = route; p.WpAt = now + RpWpCheckMs; return; }
            prevWhy = "threw: " + err;
            route = RpWpNext((byte)(p.WpTried | (1 << route)));
        }
    }

    // Untried routes in ladder order a → b → b2 → c.
    private static byte RpWpNext(byte tried)
    {
        for (byte r = RpWpAttr; r <= RpWpMount; r++) if ((tried & (1 << r)) == 0) return r;
        return RpWpNone;
    }

    private bool RpWpTry(RpPlayer p, byte route, out string err)
    {
        err = "";
        try
        {
            var m = p.WpModel!;
            switch (route)
            {
                case RpWpAttr: _rpWpSetTake!(m, true); break;
                case RpWpRefresh: _rpWpRefreshHand!(RpWpComp(p) ?? throw new InvalidOperationException("no AnimWeaponComp"), true); break;
                case RpWpForce:
                    var c = RpWpComp(p) ?? throw new InvalidOperationException("no AnimWeaponComp");
                    _rpWpForceFlag!.SetValue(c, true); p.WpForced = true;
                    _rpWpRefreshHand!(c, true);
                    break;
                case RpWpMount: _rpWpRefreshWeapon!(_rpWpGetMount!(m) ?? throw new InvalidOperationException("no MountComp")); break;
            }
            return true;
        }
        catch (Exception ex) { err = ex.InnerException?.Message ?? ex.Message; return false; }
    }

    private bool RpWpInHand(RpPlayer p) => RpWpComp(p) is { } c && _rpWpIsHand!(c);

    // AnimWeaponComp wrapper cached per model (a getter would allocate a fresh wrapper every call).
    private object? RpWpComp(RpPlayer p) => p.WpComp ??= _rpWpGetComp!(p.WpModel!);

    /// <summary>Our own release (RpPlRelease), model still alive: undo what we set, then forget the model.</summary>
    private void RpWpUndo(RpPlayer p)
    {
        if (p.WpModel != null && p.WpStep != RpWpNone && _rpWpBindOk)
        {
            try { if (p.WpForced && RpWpComp(p) is { } c) _rpWpForceFlag!.SetValue(c, false); } catch { }
            try { _rpWpSetTake!(p.WpModel, false); } catch { }
        }
        RpWpForget(p);
    }

    /// <summary>A fresh / recycled model: start the ladder again.</summary>
    private static void RpWpForget(RpPlayer p)
    {
        p.WpModel = p.WpComp = null; p.WpStep = RpWpNone; p.WpTried = 0; p.WpRoute = RpWpNone; p.WpForced = false; p.WpAt = 0; p.WpReverts = 0;
    }

    private void RpWpSummary()
    {
        if (_rpWpDrawn + _rpWpFailed > 0)
            _services.Log.Info($"[MechReplay] weapons: {_rpWpDrawn} player model(s) drawn (attr {_rpWpByRoute[RpWpAttr]}, refresh {_rpWpByRoute[RpWpRefresh]}, " +
                               $"force {_rpWpByRoute[RpWpForce]}, mount {_rpWpByRoute[RpWpMount]}), {_rpWpFailed} failed, {_rpWpReverts} revert(s) re-applied");
        _rpWpDrawn = _rpWpFailed = _rpWpReverts = 0;
        Array.Clear(_rpWpByRoute);
        _rpWpFirstLogged = false;
    }

    // ── reflection, bound once (compiled delegates) ──────────────────────────────────────────────────────────────────
    private static bool _rpWpBound, _rpWpBindOk;
    private static Action<object, bool>? _rpWpSetTake;             // model.SetLuaAttr(EAttrModelType.EModelWeaponIsTake, b)
    private static Func<object, object?>? _rpWpGetComp, _rpWpGetMount;   // model.AnimWeaponComp / model.MountComp
    private static Func<object, bool>? _rpWpIsHand;                // animWeaponComp.IsMountToHand
    private static Action<object, bool>? _rpWpRefreshHand;         // animWeaponComp.RefreshMountToHand(force)
    private static Action<object>? _rpWpRefreshWeapon;             // mountComp.RefreshWeapon()
    private static PropertyInfo? _rpWpForceFlag;                   // animWeaponComp.forceMountToHand_ (protected IL2CPP field)

    private bool RpWpBind()
    {
        if (_rpWpBound) return _rpWpBindOk;
        _rpWpBound = true;
        try
        {
            if (!RpDbMatBind()) throw new InvalidOperationException("ZModel cast unavailable");   // RpDbMatAsModel needs it
            const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
            var zm = _rpMatModelT!;
            var eam = StellarInterop.FindType("Panda.ZGame.EAttrModelType") ?? throw new InvalidOperationException("EAttrModelType not found");
            var awT = StellarInterop.FindType("Panda.ZGame.AnimWeaponCompBase") ?? throw new InvalidOperationException("AnimWeaponCompBase not found");
            var mcT = StellarInterop.FindType("Panda.ZGame.MountCompBase") ?? throw new InvalidOperationException("MountCompBase not found");
            var setAttr = zm.GetMethod("SetLuaAttr", I, null, new[] { eam, typeof(bool) }, null)
                          ?? throw new InvalidOperationException("ZModel.SetLuaAttr(EAttrModelType, bool) not found");
            var getComp = zm.GetProperty("AnimWeaponComp", I)?.GetGetMethod() ?? throw new InvalidOperationException("ZModel.AnimWeaponComp not found");
            var getMount = zm.GetProperty("MountComp", I)?.GetGetMethod() ?? throw new InvalidOperationException("ZModel.MountComp not found");
            var isHand = awT.GetProperty("IsMountToHand", I)?.GetGetMethod() ?? throw new InvalidOperationException("IsMountToHand not found");
            var refresh = awT.GetMethod("RefreshMountToHand", I, null, new[] { typeof(bool) }, null) ?? throw new InvalidOperationException("RefreshMountToHand(bool) not found");
            var refreshW = mcT.GetMethod("RefreshWeapon", I, null, Type.EmptyTypes, null) ?? throw new InvalidOperationException("MountCompBase.RefreshWeapon() not found");
            _rpWpForceFlag = awT.GetProperty("forceMountToHand_", I | BindingFlags.NonPublic)
                             ?? throw new InvalidOperationException("forceMountToHand_ not found");

            var o = Expression.Parameter(typeof(object), "o");
            var b = Expression.Parameter(typeof(bool), "b");
            var asModel = Expression.Convert(o, zm);
            _rpWpSetTake = Expression.Lambda<Action<object, bool>>(Expression.Call(asModel, setAttr,
                Expression.Constant(Enum.ToObject(eam, RpAttrModelWeaponIsTake), eam), b), o, b).Compile();
            _rpWpGetComp = Expression.Lambda<Func<object, object?>>(Expression.Convert(Expression.Call(asModel, getComp), typeof(object)), o).Compile();
            _rpWpGetMount = Expression.Lambda<Func<object, object?>>(Expression.Convert(Expression.Call(asModel, getMount), typeof(object)), o).Compile();
            var asComp = Expression.Convert(o, awT);
            _rpWpIsHand = Expression.Lambda<Func<object, bool>>(Expression.Call(asComp, isHand), o).Compile();
            _rpWpRefreshHand = Expression.Lambda<Action<object, bool>>(Expression.Call(asComp, refresh, b), o, b).Compile();
            _rpWpRefreshWeapon = Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(o, mcT), refreshW), o).Compile();
            _rpWpBindOk = true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MechReplay] weapons: drawing unavailable ({ex.Message}) — weapons stay on the back"); }
        return _rpWpBindOk;
    }
}
