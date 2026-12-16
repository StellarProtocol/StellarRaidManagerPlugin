using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.RaidManager;

// Light Spear (3395166): mark 829517 on 4 players (3 s, r 7.2 warn) → +3.1 s a killable spear 103404 lands on each spot.
// A broken spear explodes → raid DoT 829520 (10 s, +1 stack per explosion); an unkilled spear self-explodes ≈41.5 s
// after landing (EST, verify). Raids drop 2 at the boss and 2 far — team-assigned, so no role guidance (spec).
//   Row "Light Spear" (4 names) to the landing; on-me "Light Spear — YOU" headline only.
//   Then row "Spears: N left" counting to the SOONEST self-explosion, second line "#1 41s · #2 41s …" (+ "DoT stacks: N").
//   Minimap: red r 7.2 circle on each marked player → spear icon (+ its countdown) after landing → gone when broken.
// Spears are timed from their first appearance in the CURRENT scan streak (never the scene-wide first-seen — a recycled
// uuid would inherit a stale start; Mechanic-Callouts.md Mirror gotcha 2).
internal sealed partial class MechanicCalloutTracker
{
    private struct TeMark { public long Target, Create; public bool HasPos; public float X, Z; }
    private readonly List<TeMark> _teSpearMarks = new();
    private long _teSpearCast;

    private struct TeSpearEnt { public long Land; public int Index; public bool HasPos; public float X, Z; }
    private readonly Dictionary<long, TeSpearEnt> _teSpears = new();
    private readonly List<long> _teSpearGone = new();
    private int _teSpearNext;          // next spear number (#1..) — restarts when no spear is left

    // Detail line cache: rebuilt only when a shown second / stack count changes (≤ 1 per second, never per scan).
    private readonly StringBuilder _teSb = new(96);
    private long _teSpearSig = -1;
    private string _teSpearDetail = "";
    private string? _teSpearLang;

    private void ResetTwilightSpear()
    {
        _teSpearMarks.Clear(); _teSpearCast = 0; _teSpears.Clear(); _teSpearNext = 0; _teSpearSig = -1; _teSpearDetail = "";
    }

    private void TwilightSpearRows(long now)
    {
        SpearMarkRow(now);
        SpearTrack(now);
        SpearsRow(now);
    }

    // ── Marks → landing ─────────────────────────────────────────────────────────────────────────────────────────
    private long TeSpearLand => _teSpearCast + (long)(TeSpearLandSec * 1000f);

    private void SpearMarkRow(long now)
    {
        foreach (var b in _buffs)
        {
            if (b.BaseId != TeSpearBuff || Ent(b.Target) is not { IsPlayer: true } p) continue;
            long ct = MjBuffTick(b, now);
            if (_teSpearCast == 0 || ct - _teSpearCast > TeSpearCastMs) { _teSpearMarks.Clear(); _teSpearCast = ct; }
            int i = -1;
            for (int k = 0; k < _teSpearMarks.Count; k++) if (_teSpearMarks[k].Target == b.Target) { i = k; break; }
            var mk = i >= 0 ? _teSpearMarks[i] : new TeMark { Target = b.Target, Create = ct };
            if (p.HasPos) { mk.X = p.Pos.x; mk.Z = p.Pos.z; mk.HasPos = true; }   // follows until the buff ends, then frozen
            if (i >= 0) _teSpearMarks[i] = mk; else _teSpearMarks.Add(mk);
        }
        if (_teSpearMarks.Count == 0 || now >= TeSpearLand) return;
        var a = Upsert(TeKeySpear, TeGroup, "Light Spear", 0, 301, 0, Math.Max(1, TeSpearLand - _teSpearCast), _teSpearCast);
        foreach (var m in _teSpearMarks) AddTarget(a, m.Target);
    }

    // ── Spears ──────────────────────────────────────────────────────────────────────────────────────────────────
    private void SpearTrack(long now)
    {
        foreach (var e in _ents.Values)
        {
            if (e.MonsterId != TeSpear) continue;
            if (!_teSpears.TryGetValue(e.Uuid, out var s))
            {
                s = new TeSpearEnt { Land = now, Index = ++_teSpearNext };
                if (McDiag.Logs) TeLog($"spear #{s.Index} landed uuid={e.Uuid}");
            }
            if (e.HasPos) { s.X = e.Pos.x; s.Z = e.Pos.z; s.HasPos = true; }
            _teSpears[e.Uuid] = s;
        }
        _teSpearGone.Clear();
        foreach (var kv in _teSpears) if (!_ents.ContainsKey(kv.Key)) _teSpearGone.Add(kv.Key);
        foreach (var u in _teSpearGone)
        {
            if (McDiag.Logs) TeLog($"spear #{_teSpears[u].Index} gone after {MjF1((now - _teSpears[u].Land) / 1000f)}s");
            _teSpears.Remove(u);
        }
        if (_teSpears.Count == 0) _teSpearNext = 0;
    }

    private long TeSpearExplode(in TeSpearEnt s) => s.Land + (long)(TeSpearExplodeSec * 1000f);

    private void SpearsRow(long now)
    {
        if (_teSpears.Count == 0) return;
        long first = long.MaxValue, land = 0;
        foreach (var s in _teSpears.Values)
        {
            long x = TeSpearExplode(s);
            if (x < first) { first = x; land = s.Land; }
        }
        if (first <= now) return;   // past the (EST) self-explode with the spear still there: no stale 0 s countdown
        var a = Upsert(TeKeySpears, TeGroup, SpearsLabel(_teSpears.Count), 0, 302, 0, first - land, land);
        a.Detail = SpearDetail(now);
    }

    // "Spears: N left" — cached per (count, language).
    private int _teLeftN = -1;
    private string? _teLeftLang;
    private string _teLeft = "";

    private string SpearsLabel(int n)
    {
        if (n == _teLeftN && McText.Loc?.Language == _teLeftLang) return _teLeft;
        _teLeftN = n; _teLeftLang = McText.Loc?.Language;
        return _teLeft = McText.F("rm.mech.te.spearsLeft", n);
    }

    // "#1 41s · #2 41s · DoT stacks: 2" — DoT stacks = the highest 829520 layer on any player (raid-wide debuff).
    private string SpearDetail(long now)
    {
        int stacks = 0;
        foreach (var b in _buffs) if (b.BaseId == TeDotBuff && b.Layer > stacks) stacks = b.Layer;
        long sig = stacks;
        foreach (var s in _teSpears.Values)
            sig = sig * 31 + s.Index * 1000 + Math.Max(0, (TeSpearExplode(s) - now + 999) / 1000);
        if (sig == _teSpearSig && McText.Loc?.Language == _teSpearLang) return _teSpearDetail;
        _teSpearSig = sig; _teSpearLang = McText.Loc?.Language;
        var sb = _teSb.Clear();
        for (int idx = 1; idx <= _teSpearNext; idx++)
            foreach (var s in _teSpears.Values)
            {
                if (s.Index != idx) continue;
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append('#').Append(idx).Append(' ').Append(Math.Max(0, (TeSpearExplode(s) - now + 999) / 1000)).Append('s');
            }
        if (stacks > 0)
            sb.Append(" · <b><color=#FFFFFF>").Append(McText.F("rm.mech.te.dotStacks", stacks)).Append("</color></b>");
        return _teSpearDetail = sb.ToString();
    }

    // Spear countdown label for the minimap ("41"), whole seconds — cached digit strings, no per-paint formatting.
    private static readonly string[] TeSecText = BuildSecText();
    private static string[] BuildSecText()
    {
        var t = new string[100];
        for (int i = 0; i < t.Length; i++) t[i] = i + "S";
        return t;
    }
}
