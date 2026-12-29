using System;

namespace Stellar.RaidManager;

// BLACK HOLES on the minimap (approved twilight-p3-black-holes.html):
//   waiting  purple dashed, light fill, seconds to its own arming ("2.1S")     armed  solid purple, stronger fill
//   red      you stand in it and must not (PolarNight.MustStayOut)              green  outline: a living tank stands in it
//   fired    grey dashed, no fill, until it despawns
// Map words / numbers are English (map font).
internal sealed partial class PolarNight
{
    private void HoleMap()
    {
        foreach (var h in Holes)
        {
            if (!h.Present || !h.HasPos) continue;
            if (h.Fired != 0) { Circle(h.X, h.Z, HoleR, CSpent, 0f, 1.5f, dashed: true); continue; }
            float fill = h.Armed ? 0.34f : 0.16f;
            if (h.Me && MustStayOut) Circle(h.X, h.Z, HoleR, CRed, 0.36f, 2.5f);
            else if (h.TankIn)
            {
                Circle(h.X, h.Z, HoleR, CPurple, fill, -1f);            // fill only, under the green outline
                Circle(h.X, h.Z, HoleR, CSoak, 0f, 3f);
            }
            else if (h.Armed) Circle(h.X, h.Z, HoleR, CPurple, fill, 2.5f);
            else Circle(h.X, h.Z, HoleR, CPurple, fill, 2f, dashed: true);
            if (!h.Armed)
                Shapes.Add(new MsShape { Kind = MsShapeKind.Text, X = h.X, Z = h.Z, Label = MapSec(h.ArmAt), Color = CWhite, Scale = 2.2f });
        }
    }

    private static readonly string?[] MapSecs = new string?[100], MapWhole = new string?[60];

    /// <summary>"2.1S" (rounded up to the tenth), from 10 s on "11S"; built once per value.</summary>
    private string MapSec(long end)
    {
        if (end - _now > 9_900) { int s = (int)Math.Min(59, (end - _now + 999) / 1000); return MapWhole[s] ??= s + "S"; }
        int d = end <= _now ? 0 : (int)Math.Min(99, (end - _now + 99) / 100);
        return MapSecs[d] ??= (d / 10) + "." + (d % 10) + "S";
    }
}
