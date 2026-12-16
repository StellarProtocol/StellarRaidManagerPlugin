using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.RaidManager;

// Illusory Moonveil Wilds — Hide and Seek prop PICTOGRAMS for the minimap (approved prototype
// _scratch/prototypes/raidmanager-moonveil-hideseek.html, §3/§4). The art is the prototype generator's SVG `ART` table
// copied VERBATIM (hideseek_proto.py — a 24×24 grid centred on (12,12), on a dark r 12 backdrop disc), so what the
// user approved is literally what is drawn.
//
// House rule "pre-draw icons per size, never scale one down": every sprite is RASTERISED FROM THE VECTORS at the exact
// pixel diameter the minimap asks for (one per prop × diameter — the "Minimap size" slider gives 16 sizes, decoys and
// teammates' props use two diameters each), 4×4 supersampled — never a big bitmap shrunk. Cached for the session
// (static: a painter re-created on a size change reuses the sizes it already has), so each sprite costs one render
// (scanline fill, well under a millisecond at ≤ 40 px) the first time that size is drawn, then a plain blit.
//
// Renderer: MinimapSvgArt (the shared SVG-subset rasteriser — the prototype bonfire logs are round-capped; the few miter
// corners differ by a sub-pixel at these sizes).
internal static class MinimapPropIcons
{
    public const int Chest = 0, Bonfire = 1, Rock = 2, Tree = 3, Grass = 4, Bench = 5, Count = 6;

    // hideseek_proto.py ART, in prop order. Do not edit without a new approved prototype.
    private static readonly string[] Art =
    {
        // chest
        @"<path d=""M3 10 Q3 4 12 4 Q21 4 21 10 Z"" fill=""#c98a2b""/><rect x=""3"" y=""10"" width=""18"" height=""10"" rx=""1"" fill=""#a0661c""/>
          <rect x=""3"" y=""9"" width=""18"" height=""2.4"" fill=""#ffd24a""/><rect x=""6"" y=""4.6"" width=""2"" height=""15.4"" fill=""#ffd24a""/><rect x=""16"" y=""4.6"" width=""2"" height=""15.4"" fill=""#ffd24a""/>
          <rect x=""10"" y=""9"" width=""4"" height=""5"" rx=""1"" fill=""#fff3b0"" stroke=""#5a3a10"" stroke-width="".8""/>
          <path d=""M3 10 Q3 4 12 4 Q21 4 21 10 L21 20 L3 20 Z"" fill=""none"" stroke=""#2a1a08"" stroke-width=""1.4""/>",
        // bonfire
        @"<path d=""M3 20 L21 15 M3 15 L21 20"" stroke=""#6b3f1f"" stroke-width=""3.2"" stroke-linecap=""round""/>
          <path d=""M12 2 C16 7 19 10 17 15 C16 18 8 18 7 15 C5.5 11 9 9 9 6 C11 8 11 9 12 10 C13 7 12 5 12 2 Z"" fill=""#ff7a1f"" stroke=""#2a1205"" stroke-width=""1""/>
          <path d=""M12 9 C14 11 15 13 14 15 C13 16.5 11 16.5 10 15 C9.5 13 11 12 12 9 Z"" fill=""#ffe066""/>",
        // rock
        @"<path d=""M2.5 19 L4.5 11 L9 6 L15.5 5.5 L20 10 L21.5 19 Z"" fill=""#9a9a9a"" stroke=""#202020"" stroke-width=""1.3"" stroke-linejoin=""round""/>
          <path d=""M9 6 L11 12 L4.5 11 M11 12 L15.5 5.5 M11 12 L14 19"" stroke=""#5e5e5e"" stroke-width=""1"" fill=""none""/>
          <path d=""M10 7 L14.5 6.5 L12 10 Z"" fill=""#cfcfcf""/>",
        // tree
        @"<rect x=""10.3"" y=""14"" width=""3.4"" height=""8"" fill=""#6b3f1f"" stroke=""#2a1205"" stroke-width="".8""/>
          <circle cx=""12"" cy=""8.5"" r=""6.5"" fill=""#2f9a4a"" stroke=""#0f3a1a"" stroke-width=""1.2""/><circle cx=""7"" cy=""12"" r=""4"" fill=""#2f9a4a"" stroke=""#0f3a1a"" stroke-width=""1.2""/>
          <circle cx=""17"" cy=""12"" r=""4"" fill=""#2f9a4a"" stroke=""#0f3a1a"" stroke-width=""1.2""/><circle cx=""10"" cy=""6.5"" r=""2"" fill=""#6fd38a""/>",
        // grass
        @"<path d=""M4 21 C4 15 2.5 11 1.5 8 C5 11 6.5 15 7 21 Z M8 21 C8.5 13 8 8 6.5 3 C10 7 11.5 13 11 21 Z M11.5 21 C12 14 13.5 9 16 5 C15.5 10 14.5 15 14.5 21 Z M15 21 C16 16 18.5 12 22 10 C19.5 14 18 17 18 21 Z""
          fill=""#a6e35a"" stroke=""#2f5a10"" stroke-width=""1"" stroke-linejoin=""round""/><rect x=""2"" y=""20.5"" width=""20"" height=""1.8"" rx="".9"" fill=""#2f5a10""/>",
        // stone bench
        @"<rect x=""2"" y=""5"" width=""20"" height=""3.2"" rx=""1"" fill=""#b07a4a"" stroke=""#3a2210"" stroke-width=""1""/>
          <rect x=""2"" y=""11"" width=""20"" height=""3.2"" rx=""1"" fill=""#c48a55"" stroke=""#3a2210"" stroke-width=""1""/>
          <rect x=""4"" y=""8"" width=""2.6"" height=""13"" fill=""#7a7a7a"" stroke=""#2a2a2a"" stroke-width="".8""/><rect x=""17.4"" y=""8"" width=""2.6"" height=""13"" fill=""#7a7a7a"" stroke=""#2a2a2a"" stroke-width="".8""/>",
    };
    // The prototype's icon(): every pictogram sits on this dark disc.
    private const string Backdrop = @"<circle cx=""12"" cy=""12"" r=""12"" fill=""rgba(10,12,14,.72)""/>";

    // Prop colours of the prototype (caption on the on-me card, `col` in hideseek_proto.py).
    public static readonly uint[] PropHex = { 0xFFD24A, 0xFF8A3D, 0xB9B9B9, 0x3FAE5A, 0xA6E35A, 0xB07A4A };

    private static List<MinimapSvgArt.Op>[]? _ops;
    private static readonly Dictionary<int, ColorRgba[]> Cache = new();

    /// <summary>Sprite for `prop` at `d`×`d` px (row 0 = top), straight alpha in A. Rendered once per (prop, d).</summary>
    public static ColorRgba[] Get(int prop, int d)
    {
        lock (Gate)
        {
            int key = prop * 4096 + d;
            if (Cache.TryGetValue(key, out var spr)) return spr;
            _ops ??= Parse();
            spr = new ColorRgba[d * d];
            MinimapSvgArt.Render(_ops[prop], d, spr);
            Cache[key] = spr;
            return spr;
        }
    }

    // Warm-up OFF the game thread (pure managed code, no Unity calls): the first parse + regex + JIT measured ≈50 ms in a
    // test harness — a visible hitch if it landed on the first Hide and Seek paint. Called once when a Moonveil scene is
    // entered; also pre-renders the default-size (1.0×) sprites. Get() locks, so a paint racing the warm-up just waits.
    private static readonly object Gate = new();
    private static int _warmed;

    public static void Warm()
    {
        if (System.Threading.Interlocked.Exchange(ref _warmed, 1) != 0) return;
        System.Threading.Tasks.Task.Run(() =>
        {
            try { for (int p = 0; p < Count; p++) { Get(p, 20); Get(p, 18); } }
            catch { /* a failed warm-up only means the first paint renders them */ }
        });
    }

    private static List<MinimapSvgArt.Op>[] Parse()
    {
        var all = new List<MinimapSvgArt.Op>[Count];
        for (int p = 0; p < Count; p++) all[p] = MinimapSvgArt.Compile(Backdrop + Art[p]);
        return all;
    }

    public static ColorRgba Hex(uint rgb) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);
}
