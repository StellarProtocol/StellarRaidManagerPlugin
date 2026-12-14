using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Twilight's Edge pictograms (approved prototype _scratch/prototypes/raidmanager-twilights-edge-p1.html), drawn through the
// shared SVG rasteriser (MinimapSvgArt) at the exact pixel size asked for — never a big bitmap shrunk (house rule).
//   Spear      — the minimap "Light Spear landed" icon (prototype <g> at r 8.5, moved onto a 24-unit grid centred on 12,12;
//                <line>/<polygon> written as the equivalent <path>).
// Cached for the session per (icon, size); first render well under a millisecond at these sizes.
internal static class MinimapTwilightIcons
{
    public const int Spear = 0;

    private static readonly string[] Art =
    {
        @"<circle cx=""12"" cy=""12"" r=""8.5"" fill=""rgba(10,12,14,.78)"" stroke=""#f5d76e"" stroke-width=""1.3""/>
          <path d=""M8 17 L15 9"" fill=""none"" stroke=""#e8e0c0"" stroke-width=""1.6""/>
          <path d=""M17.5 6.5 L13 8.4 L15.6 11 Z"" fill=""#f5d76e"" stroke=""#5a4a10"" stroke-width="".6""/>
          <path d=""M7 14.5 L10 17.5"" fill=""none"" stroke=""#f5d76e"" stroke-width=""1.4""/>",
    };
    private static readonly float[] Units = { 24f };

    private static readonly object Gate = new();
    private static List<MinimapSvgArt.Op>[]? _ops;
    private static readonly Dictionary<int, ColorRgba[]> Cache = new();

    /// <summary>Sprite `icon` at d×d px (row 0 = top), straight alpha. Rendered once per (icon, d).</summary>
    public static ColorRgba[] Get(int icon, int d)
    {
        lock (Gate)
        {
            int key = icon * 4096 + d;
            if (Cache.TryGetValue(key, out var spr)) return spr;
            if (_ops == null)
            {
                _ops = new List<MinimapSvgArt.Op>[Art.Length];
                for (int i = 0; i < Art.Length; i++) _ops[i] = MinimapSvgArt.Compile(Art[i]);
            }
            spr = new ColorRgba[d * d];
            MinimapSvgArt.Render(_ops[icon], d, spr, Units[icon]);
            Cache[key] = spr;
            return spr;
        }
    }

    // First parse + JIT off the game thread (like MinimapPropIcons.Warm) — called once when the raid is entered.
    private static int _warmed;

    public static void Warm()
    {
        if (System.Threading.Interlocked.Exchange(ref _warmed, 1) != 0) return;
        System.Threading.Tasks.Task.Run(() =>
        {
            try { Get(Spear, 24); }
            catch { /* a failed warm-up only means the first paint renders them */ }
        });
    }
}
