using System.Collections.Generic;

namespace Stellar.RaidManager;

// B5 Hide and Seek (cast 3340130) — built like the approved prototype raidmanager-moonveil-hideseek.html. ≈1.3 s after the
// cast every player gets 881910 + ONE prop buff: chest 881900, bonfire 881901, rock 881902, tree 881903, grass 881904,
// stone bench 881905 (all dur 0 → never a row's life). The phase lasts 16.0 s (measured 3×) → timed from the 881910
// create; it ends at create + 16 s or when 881910 leaves the local player, whichever first.
// Decoys = monsters 33406 chest … 33411 bench (same prop order); other players' props = their prop buff.
// Rules (the game's tips 2003362-2003367): Chest near Rock or Tree, avoid other Chests · Bonfire near Stone bench, avoid
// Tree, Grass · Rock avoid Grass · Tree near Grass, avoid Bonfire · Grass avoid Bonfire · Stone bench near Bonfire,
// avoid Rock.
// Verdict = the GAME's own (warn 881909 r 5 around the LOCAL player, re-sent every 0.5 s; category 0 red = rule not met,
// 1 green = met — Rules.Moonveil.Warns.cs); stale after 1 s → no verdict. We never judge the rule ourselves.
// Output: row "Hide and Seek" 16 s (orange) for everyone; the on-me card state below (Plugin.MechanicAlerts.Moonveil.cs);
// the minimap props / need / avoid circles (Minimap.Moonveil.cs). Everything clears when the phase ends.
internal sealed partial class MechanicCalloutTracker
{
    // Prop index masks (MinimapPropIcons order: 0 chest, 1 bonfire, 2 rock, 3 tree, 4 grass, 5 bench).
    private static readonly int[] MvNeedMask  = { (1 << 2) | (1 << 3), 1 << 5, 0, 1 << 4, 0, 1 << 1 };
    private static readonly int[] MvAvoidMask = { 1 << 0, (1 << 3) | (1 << 4), 1 << 4, 1 << 1, 1 << 1, 1 << 2 };
    internal static int MvNeed(int prop)  => (uint)prop < 6u ? MvNeedMask[prop] : 0;
    internal static int MvAvoid(int prop) => (uint)prop < 6u ? MvAvoidMask[prop] : 0;
    internal static readonly string[] MvPropNames = { "Chest", "Bonfire", "Rock", "Tree", "Grass", "Stone bench" };

    private long _mvHideT0;                     // current phase start (0 = no phase)
    private readonly List<(float X, float Z, int Prop, bool Mate)> _mvProps = new();   // minimap: decoys + teammates

    /// <summary>The local player is in a Hide and Seek phase with a known prop (the on-me card shows).</summary>
    public bool   HideSeekActive { get; private set; }
    /// <summary>The local player's prop (0..5), −1 = unknown.</summary>
    public int    HideSeekProp { get; private set; } = -1;
    /// <summary>The game's verdict: 1 green (OK, stay), 0 red (MOVE), −1 none / stale.</summary>
    public int    HideSeekVerdict { get; private set; } = -1;
    public McRow? HideSeekRow => _rows.TryGetValue(MvKeyHide, out var r) ? r : null;

    private void ResetMoonveilHide() { _mvHideT0 = 0; _mvProps.Clear(); ClearHideSeekState(); }

    private void ClearHideSeekState() { HideSeekActive = false; HideSeekProp = -1; HideSeekVerdict = -1; }

    private void MoonveilHideRows(long now)
    {
        long t0 = 0, localT0 = 0;
        int prop = -1;
        foreach (var b in _buffs)
        {
            if (Ent(b.Target) is not { IsPlayer: true }) continue;
            if (b.BaseId == MvHideBuff)
            {
                long t = MjBuffTick(b, now);
                if (t > t0) t0 = t;                       // newest = the current phase (a stale old buff can't block it)
                if (MjIsLocal(b.Target)) localT0 = t;
            }
            else if (b.BaseId >= MvPropBuff0 && b.BaseId < MvPropBuff0 + 6 && MjIsLocal(b.Target)) prop = b.BaseId - MvPropBuff0;
        }
        long ms = (long)(MvHideSec * 1000f);
        if (t0 == 0 || now >= t0 + ms)
        {
            if (_mvHideT0 != 0 && McDiag.Logs) MvLog("Hide and Seek end");
            _mvHideT0 = 0; ClearHideSeekState();
            return;
        }
        if (_mvHideT0 != t0 && McDiag.Logs) MvLog($"Hide and Seek start: local prop={(prop >= 0 ? MvPropNames[prop] : "?")}");
        _mvHideT0 = t0;
        Upsert(MvKeyHide, MvGroup, "Hide and Seek", 5, 213, 0, ms, t0);
        bool local = localT0 > 0 && now < localT0 + ms && prop >= 0;
        int verdict = local ? MvVerdict(localT0 - 1000) : -1;
        if (McDiag.Logs && local && verdict != HideSeekVerdict) MvLog($"Hide and Seek on-me verdict {verdict} as {MvPropNames[prop]}");
        HideSeekActive = local; HideSeekProp = local ? prop : -1; HideSeekVerdict = verdict;
    }

    private bool MvHideLive(long now) => _mvHideT0 > 0 && now < _mvHideT0 + (long)(MvHideSec * 1000f);

    // Minimap props this scan: every decoy (by monster id) + every OTHER player's prop buff, with positions.
    private void CollectProps()
    {
        _mvProps.Clear();
        foreach (var e in _ents.Values)
        {
            if (!e.HasPos || e.IsPlayer || e.MonsterId < MvDecoy0 || e.MonsterId >= MvDecoy0 + 6) continue;
            _mvProps.Add((e.Pos.x, e.Pos.z, e.MonsterId - MvDecoy0, false));
        }
        foreach (var b in _buffs)
        {
            if (b.BaseId < MvPropBuff0 || b.BaseId >= MvPropBuff0 + 6 || MjIsLocal(b.Target)) continue;
            if (Ent(b.Target) is not { IsPlayer: true, HasPos: true } p) continue;
            _mvProps.Add((p.Pos.x, p.Pos.z, b.BaseId - MvPropBuff0, true));
        }
    }
}
