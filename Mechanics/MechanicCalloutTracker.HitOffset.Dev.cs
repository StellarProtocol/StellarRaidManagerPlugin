using System;
using System.Collections.Generic;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Hit-offset OVERRIDES — Developer Mode only (Mechanic Developer → "Hit offsets (this scene)", Plugin.MechanicHitOffsets.cs;
// ported from the Experiment tuning tool). The built-in table (HitOffset.cs HitOffsets) stays the shipped value; a
// developer can override one mechanic's offset by eye in a real raid and tell us the number, which we then bake into the
// table (no auto-learning, CLAUDE.md Rule 12).
//   • Config: mechhit_<key> = manual seconds (e.g. mechhit_b829304, mechhit_g_charge_clone); missing / negative = no
//     override (the config API can't delete a key, so "reset" writes −1). Values stay STORED when Developer Mode goes off
//     (the user's tuning isn't wiped) but are IGNORED: HitOverridesOn = false ⇒ every row uses the built-in table, and
//     this file does nothing else (no tracking, no config reads).
//   • While on, rows also record which mechanics were seen with / without a countdown, so the window can hide mechanics
//     that never show one (an offset is meaningless there).
internal sealed partial class MechanicCalloutTracker
{
    public IConfigSection? Cfg { get; set; }

    /// <summary>Developer Mode on → manual overrides apply (plugin-set). Off → built-in table only.</summary>
    public bool HitOverridesOn
    {
        get => _hitOverridesOn;
        set { if (_hitOverridesOn == value) return; _hitOverridesOn = value; _hitManual.Clear(); }
    }
    private bool _hitOverridesOn;

    private readonly Dictionary<string, float> _hitManual = new();      // key → manual seconds, or −1 (not set) — cache
    private readonly Dictionary<string, string> _hitNames = new();      // key → "Group · Label" (readout)
    private readonly HashSet<string> _hitSeenTimed = new(), _hitSeenUntimed = new();

    // Rule groups that never show a countdown (untimed rows by construction).
    private static readonly HashSet<string> UntimedRuleGroups = new()
    {
        "Electromagnetic Ring Sequence", "Portal", "Pizza Danger Zone", "Ice/Sea Wave Safe Zone",
    };

    public static float DefaultHitOffset(string key) => HitOffsets.TryGetValue(key, out float d) ? d : 0f;

    // Manual value, or −1 when none is stored. Read from config once per key, then cached.
    private float ManualHitOffset(string key)
    {
        if (_hitManual.TryGetValue(key, out float v)) return v;
        v = Cfg?.Get<float>("mechhit_" + key, -1f) ?? -1f;
        return _hitManual[key] = v < 0f ? -1f : v;
    }

    /// <summary>The offset in effect: the override while Developer Mode is on and one is set, else the built-in default.</summary>
    public float HitOffset(string key)
    {
        if (!_hitOverridesOn) return DefaultHitOffset(key);
        float m = ManualHitOffset(key);
        return m >= 0f ? m : DefaultHitOffset(key);
    }

    public bool HitOffsetOverridden(string key) =>
        _hitOverridesOn && ManualHitOffset(key) is var m && m >= 0f && MathF.Abs(m - DefaultHitOffset(key)) > 0.01f;

    public void SetManualHitOffset(string key, float sec)
    {
        _hitManual[key] = sec;
        if (Cfg == null) return;
        Cfg.Set<float>("mechhit_" + key, sec);
        Cfg.Save();
    }

    // Back to the built-in default: −1 = "not set" (the config API has no key removal).
    public void ResetHitOffset(string key)
    {
        _hitManual[key] = -1f;
        if (Cfg == null) return;
        Cfg.Set<float>("mechhit_" + key, -1f);
        Cfg.Save();
    }

    // False when the mechanic is known never to show a countdown: an untimed rule group, or only ever seen untimed.
    public bool HitMechanicTimed(string key, string group) =>
        !(key.StartsWith("g_", StringComparison.Ordinal) && UntimedRuleGroups.Contains(group))
        && !(_hitSeenUntimed.Contains(key) && !_hitSeenTimed.Contains(key));

    // Rows.cs: the offset for a live timed row (+ the dev-only bookkeeping).
    private float RowHitOffset(McRow r)
    {
        string key = MechKey(r);
        if (!_hitOverridesOn) return DefaultHitOffset(key);
        _hitNames[key] = $"{r.Group} · {r.Label}";
        _hitSeenTimed.Add(key);
        return HitOffset(key);
    }

    // Rows.cs: an untimed row (dev only — keeps never-timed mechanics out of the Hit Offsets window).
    private void NoteUntimedRow(McRow r)
    {
        if (_hitOverridesOn) _hitSeenUntimed.Add(MechKey(r));
    }

    // Readout: mechanics whose offset is a manual override of the built-in default (first 4).
    public string HitOffsetsText
    {
        get
        {
            if (!_hitOverridesOn) return "built-in defaults";
            var sb = new System.Text.StringBuilder();
            int n = 0;
            foreach (var kv in _hitManual)
            {
                if (kv.Value < 0f || MathF.Abs(kv.Value - DefaultHitOffset(kv.Key)) <= 0.01f) continue;
                if (n++ >= 4) break;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(_hitNames.TryGetValue(kv.Key, out var nm) ? nm : kv.Key).Append(' ')
                  .Append(kv.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append('s');
            }
            return n > 0 ? "manual: " + sb : "defaults (no manual overrides seen)";
        }
    }
}
