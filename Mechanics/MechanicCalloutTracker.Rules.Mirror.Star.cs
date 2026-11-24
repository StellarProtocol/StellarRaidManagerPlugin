using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// B5 Star-Track Clones — 8 clones 34001 (buff 884801) at fixed edge slots; each casts 3400006 = a 10 m strip across the
// room (warn 340000601 box 5 s): VERTICAL strips x = 175/185/195/205 (clones at z = ±25), HORIZONTAL strips
// z = −15/−5/5/15 (clones at x = 165/215). Clones cast in groups of 2–3, 2 s apart; each strip fires at its cast + 5 s;
// the ORDER is random → a group = casts within MjStarJoinMs of the group's first.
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
        public long Fire => T0 + (long)(MjStarFireSec * 1000f);
    }
    private readonly List<StarGroup> _star = new();
    private readonly HashSet<(long Caster, long Tick)> _starSeen = new();
    private StarGroup? _starNext;
    private int _starNextIdx;                                   // 1-based position of _starNext in the wave

    private void ResetMirrorStar() { _star.Clear(); _starSeen.Clear(); _starNext = null; _starNextIdx = 0; }

    private void MirrorStarRows(long now)
    {
        // New casts → groups.
        foreach (var c in _casts)
        {
            if (c.SkillId != MjStarSkill || now - c.Tick > 10_000 || _starSeen.Contains((c.Caster, c.Tick))) continue;
            if (Ent(c.Caster) is not { MonsterId: MjStarClone } e) continue;
            _starSeen.Add((c.Caster, c.Tick));
            // A cast long after the previous wave's last fire = a new wave.
            if (_star.Count > 0 && c.Tick - _star[^1].Fire > 3000) _star.Clear();
            float x = c.HasPos ? c.X : e.Pos.x, z = c.HasPos ? c.Z : e.Pos.z;
            if (!c.HasPos && !e.HasPos) continue;
            var g = _star.Count > 0 && c.Tick - _star[^1].T0 <= MjStarJoinMs ? _star[^1] : null;
            if (g == null) { g = new StarGroup { T0 = c.Tick }; _star.Add(g); }
            if (MathF.Abs(z - MjCz) >= MathF.Abs(x - MjCx)) g.V[Nearest(MjStarX, x)] = true;
            else g.H[Nearest(MjStarZ, z)] = true;
            if (McDiag.Logs) MjLogStarCast(_star.Count, g, x, z);
        }
        if (_starSeen.Count > 64) _starSeen.Clear();

        // The next group to fire.
        _starNext = null; _starNextIdx = 0;
        for (int i = 0; i < _star.Count; i++)
            if (_star[i].Fire > now) { _starNext = _star[i]; _starNextIdx = i + 1; break; }
        var n = _starNext;
        if (n == null) return;
        Upsert(MjKeyStar, MjGroup, StarLabel(_starNextIdx), 3, 140, 0, (long)(MjStarFireSec * 1000f), n.T0);
        if (MjLocalOk && n.Fire - now <= (long)(MjStarMoveLeadSec * 1000f) && InStarStrip(n, _localPos.x, _localPos.z))
            MjOffer("Star-Track Clones", MjKeyStar, n.Fire);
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

    // "Star-Track Clones · n/3" — cached per (n, language): the scan runs at 5 Hz.
    private readonly string?[] _starLabels = new string?[MjStarGroups + 2];
    private string? _starLabelLang;

    private string StarLabel(int n)
    {
        if (McText.Loc?.Language != _starLabelLang) { Array.Clear(_starLabels); _starLabelLang = McText.Loc?.Language; }
        int i = Math.Clamp(n, 0, _starLabels.Length - 1);
        return _starLabels[i] ??= McText.F("rm.mech.fmt.starTrack", McText.T("Star-Track Clones"), n, Math.Max(MjStarGroups, n));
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
