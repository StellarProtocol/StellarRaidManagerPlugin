using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// B5 Star-Track Clones — 8 clones 34001 (buff 884801) at fixed edge slots; each casts 3400006 = a 10 × 60 m strip across
// the room (warn 340000601 box 5 s): VERTICAL strips x = 175/185/195/205 (clones at z = ±25), HORIZONTAL strips
// z = −15/−5/5/15 (clones at x = 165/215). Warns come in groups of 2–3, 2 s apart; each strip fires at its WARN START
// + 5 s (fix 7 — the clones spawn + cast ~1.8 s BEFORE their warn, and a spawn-based grouping even mixed the groups);
// the ORDER is random → a group = warns within MjStarJoinMs of the group's first (the host clone's position decides
// the strip; resolved on a later scan if the clone is not in the scan yet). Without the warn feed: the old casts.
// Approved minimap = SAFE ZONE (option A): for the NEXT group to fire, each 10×10 square whose vertical AND horizontal
// strip are both outside that group is GREEN, every other square hatched danger; recomputed after each group fires;
// cleared after the last. Row "Star-Track Clones · n/3" counting to the next group. On-me MOVE while the local player
// stands in one of the next group's strips and it fires within MjStarMoveLeadSec.
// Strip of a clone = its cast-time position (fallback live position): |dz| ≥ |dx| from the centre → vertical strip at the
// nearest x centre, else horizontal at the nearest z centre.
internal sealed partial class MechanicCalloutTracker
{
    private static readonly float[] MjStarX = { 175f, 185f, 195f, 205f };
    private static readonly float[] MjStarZ = { -15f, -5f, 5f, 15f };

    private sealed class StarGroup
    {
        public long T0;
        public readonly bool[] V = new bool[4], H = new bool[4];   // strips in this group (vertical by x, horizontal by z)
        public readonly List<long> Pending = new();                // warn hosts not placed yet (clone not in the scan)
        public long Fire => T0 + (long)(MjStarFireSec * 1000f);
    }
    private readonly List<StarGroup> _star = new();
    private readonly HashSet<(long Caster, long Tick)> _starSeen = new();
    private int _starSeq;                                       // warn watermark
    private StarGroup? _starNext;
    private int _starNextIdx;                                   // 1-based position of _starNext in the wave

    private void ResetMirrorStar() { _star.Clear(); _starSeen.Clear(); _starSeq = 0; _starNext = null; _starNextIdx = 0; }

    private void MirrorStarRows(long now)
    {
        if (MjWarnFeedOk)
        {
            // New strip warns → groups (host = the clone); hosts are placed now or on a later scan.
            foreach (var w in _mjWarns)
                if (w.Seq > _starSeq && w.Show == MjWStar) StarGroupFor(w.Tick).Pending.Add(w.Host);
            _starSeq = _mjWarnSeq;
            foreach (var g in _star)
                for (int i = g.Pending.Count - 1; i >= 0; i--)
                {
                    if (Ent(g.Pending[i]) is not { HasPos: true } e) continue;
                    StarPlace(g, e.Pos.x, e.Pos.z);
                    g.Pending.RemoveAt(i);
                }
        }
        else
            // Fallback (no warn feed): casts — they come at the clone SPAWN, ~1.8 s before the warn (runs early).
            foreach (var c in _casts)
            {
                if (c.SkillId != MjStarSkill || now - c.Tick > 10_000 || _starSeen.Contains((c.Caster, c.Tick))) continue;
                if (Ent(c.Caster) is not { MonsterId: MjStarClone } e) continue;
                _starSeen.Add((c.Caster, c.Tick));
                if (!c.HasPos && !e.HasPos) continue;
                StarPlace(StarGroupFor(c.Tick), c.HasPos ? c.X : e.Pos.x, c.HasPos ? c.Z : e.Pos.z);
            }
        if (_starSeen.Count > 64) _starSeen.Clear();

        // The next group to fire.
        _starNext = null; _starNextIdx = 0;
        for (int i = 0; i < _star.Count; i++)
            if (_star[i].Fire > now) { _starNext = _star[i]; _starNextIdx = i + 1; break; }
        var n = _starNext;
        if (n == null) return;
        Upsert(MjKeyStar, MjGroup, StepLabel("Star-Track Clones", _starNextIdx, MjStarGroups), 3, 140, 0, (long)(MjStarFireSec * 1000f), n.T0);
        if (MjLocalOk && n.Fire - now <= (long)(MjStarMoveLeadSec * 1000f) && InStarStrip(n, _localPos.x, _localPos.z))
            MjOffer("Star-Track Clones", MjKeyStar, n.Fire);
    }

    // The group a strip starting at `tick` joins: the last one when within MjStarJoinMs of its start, else a new one (a
    // start long after the previous wave's last fire clears the old wave first).
    private StarGroup StarGroupFor(long tick)
    {
        if (_star.Count > 0 && tick - _star[^1].Fire > 3000) _star.Clear();
        if (_star.Count > 0 && tick - _star[^1].T0 <= MjStarJoinMs) return _star[^1];
        var g = new StarGroup { T0 = tick };
        _star.Add(g);
        return g;
    }

    private void StarPlace(StarGroup g, float x, float z)
    {
        if (MathF.Abs(z - MjCz) >= MathF.Abs(x - MjCx)) g.V[Nearest(MjStarX, x)] = true;
        else g.H[Nearest(MjStarZ, z)] = true;
        if (McDiag.Logs) MjLogStarCast(_star.IndexOf(g) + 1, g, x, z);
    }

    private static bool InStarStrip(StarGroup g, float x, float z)
    {
        float hw = MjStarStripW / 2f;
        for (int i = 0; i < 4; i++)
            if ((g.V[i] && MathF.Abs(x - MjStarX[i]) <= hw) || (g.H[i] && MathF.Abs(z - MjStarZ[i]) <= hw)) return true;
        return false;
    }

    private static int Nearest(float[] centres, float v)
    {
        int best = 0;
        for (int i = 1; i < centres.Length; i++)
            if (MathF.Abs(v - centres[i]) < MathF.Abs(v - centres[best])) best = i;
        return best;
    }

    // "<name> · n/N" (rm.mech.fmt.step — Star-Track, Ice Spikes, Big Circles) — cached per (name, n, N) and language:
    // the scan runs at 5 Hz, so a label is formatted once per step, not per scan.
    private readonly Dictionary<(string Name, int N, int Of), string> _stepLabels = new();
    private string? _stepLabelLang;

    private string StepLabel(string nameEn, int n, int of)
    {
        if (McText.Loc?.Language != _stepLabelLang) { _stepLabels.Clear(); _stepLabelLang = McText.Loc?.Language; }
        if (of < n) of = n;
        if (_stepLabels.TryGetValue((nameEn, n, of), out var s)) return s;
        if (_stepLabels.Count > 64) _stepLabels.Clear();
        return _stepLabels[(nameEn, n, of)] = McText.F("rm.mech.fmt.step", McText.T(nameEn), n, of);
    }

    // Minimap: the 4×4 squares for the next group — green safe / hatched danger (Minimap.Mirror.cs calls this).
    private void AddStarRegions()
    {
        var n = _starNext;
        if (n == null) return;
        float h = MjStarStripW / 2f;
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                bool safe = !n.V[i] && !n.H[j];
                _map.Regions.Add(new MinimapRegion
                {
                    Kind = MinimapRegionKind.Rect, X = MjStarX[i], Z = MjStarZ[j], HalfX = h, HalfZ = h,
                    Color = safe ? 1 : 3, Style = safe ? 0 : 3,
                });
            }
    }
}
