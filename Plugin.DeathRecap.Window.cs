using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Death Recap — the recap window (mockup §2, states A–E), house style (Plugin.Style.cs):
//   [40 px icon tile]  "Killed by Tina" [BOSS]            ← title + tag chip (tag hidden when empty)
//                      Lightning Storm · 48,210 damage · 21:42:07
//   LAST HITS                         total 92,330 in 4.1 s
//   -4.1s [ico] Thunder Lance   Reika        Tina          12,040   ← 26 px rows: name | carrier | source | amount;
//                                                                    the lethal one = red wash + 3 px red bar
//   [ Close ]
// Carrier column (Plugin.DeathRecap.Carriers.cs): blue party colour, amber "you", blank on ordinary hits. With a carrier
// the subtitle reads "carried by <b>Name</b> · from <source> · <amt> damage"; mine → "Killed by your own <buff>".
// The element tree is fixed at registration, so the rows are a pool of DrRingSize Conditionals bound to _drShown.Hits[i].
// Every Func reads strings cached on the record at death time; the only per-refresh work is reading them and, until it
// loads, the icon lookup.
public sealed partial class Plugin
{
    private const float DrWindowWidth = 640f;
    // Top-centre of the 2560-wide reference canvas, a constant (WindowBuilder-Patterns §"DefaultRect must be a CONSTANT").
    private const float DrRecapX = (2560f - DrWindowWidth) / 2f, DrRecapY = 60f;
    private const float DrSessionX = 2540f - DrWindowWidth, DrSessionY = 1100f;   // the Experiment slot (index 27)
    private const float DrRowHeight = 26f, DrIcon = 18f, DrHeaderIcon = 40f;
    private const float DrNameW = 175f, DrCarrierW = 150f;   // hit row columns (carrier mockup A); source takes the rest
    // The texture Funcs run every frame while visible; an icon the game never resolves (no row / no art) stops being
    // looked up after this many frames (~5 s) instead of costing a lookup per frame for as long as the window is open.
    private const int DrIconTries = 300;

    // Semantic tag colours (mockup tokens; fixed like StatusOn — they mean something, they don't follow the theme).
    private static readonly ColorRgba DrRed    = Rgb(0xff4d4f);
    private static readonly ColorRgba DrPurple = Rgb(0xb385ff);
    private static readonly ColorRgba DrBlue   = Rgb(0x9cc8ff);
    private static readonly ColorRgba DrAmber  = Rgb(0xffcc73);
    private static readonly ColorRgba ErrorText = Rgb(0xff8a8b);   // the Experiment kit's light red (lethal amount, glyph)
    private static readonly ColorRgba DrSkillTile = Rgb(0xa85d4b);   // icon placeholder until the game icon loads
    private static readonly ColorRgba DrBuffTile  = Rgb(0x7b5bb0);

    private IWindowControl? _drRecapWindow;       // null while Death Recap is off (not registered)
    private DrDeath? _drShown;                    // the death the recap window shows

    private void DrShow(DrDeath rec)
    {
        _drShown = rec;
        if (_drRecapWindow == null) return;
        // Re-opening an already-visible child from its parent (session row) → front it (CLAUDE.md Rule 5 exception);
        // from hidden it remounts on top by itself.
        if (_drRecapWindow.IsShown) _drRecapWindow.BringToFront();
        else _drRecapWindow.SetVisible(true);
    }

    private ColorRgba DrAccentOf(DrDeath? r) => r?.State switch
    {
        DrState.Dot                  => DrPurple,
        DrState.Fall or DrState.Drown => DrBlue,
        DrState.Unknown              => DrAmber,
        _                            => DrRed,
    };

    private ColorRgba DrTagText(DrDeath? r) => r?.State == DrState.Boss ? ErrorText : DrAccentOf(r);

    // Header tile per state (approved mockup): wash = state colour at this alpha over the window background; glyph =
    // the light red #ff8a8b on the red states (boss / monster / player), the state colour itself otherwise.
    private static float DrTileAlpha(DrDeath? r) => r?.State switch
    {
        DrState.Dot                                     => 0.20f,
        DrState.Fall or DrState.Drown or DrState.Unknown => 0.18f,
        _                                               => 0.22f,
    };

    private ColorRgba DrTileFill() => Over(DrAccentOf(_drShown) with { A = DrTileAlpha(_drShown) }, Menu.MenuBackground);

    private ColorRgba DrTileGlyph()
    {
        var r = _drShown;
        return r?.State is DrState.Dot or DrState.Fall or DrState.Drown or DrState.Unknown ? DrAccentOf(r) : ErrorText;
    }

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement BuildDrRecapRoot()
    {
        var rows = new HudElement[DrRingSize];
        for (int i = 0; i < DrRingSize; i++) rows[i] = DrHitRow(i);

        return new ColumnElement(new HudElement[]
        {
            new RowElement(new HudElement[]
            {
                DrHeaderIconTile(),
                new ColumnElement(new HudElement[]
                {
                    new RowElement(new HudElement[]
                    {
                        new TextElement(() => _drShown?.Title ?? "", Color: () => TextColor(), NoWrap: true, FontSize: 15)
                            { Bold = true, Ellipsize = true },
                        new ConditionalElement(() => (_drShown?.Tag.Length ?? 0) > 0, DrTagChip()),
                    }, Gap: 6f),
                    new TextElement(() => _drShown?.Subtitle ?? "", Color: () => MutedColor(), NoWrap: true, FontSize: 12)
                        { RichEmoji = true, Ellipsize = true },
                }, Gap: 3f),
            }, Gap: 10f),

            SectionPanel(() => _loc.T("rm.deathrecap.lastHits"), () => _drShown?.Hint ?? "",
                new ColumnElement(rows, Gap: 4f),
                new ConditionalElement(() => (_drShown?.Hits.Length ?? 0) == 0,
                    new TextElement(() => _loc.T("rm.deathrecap.noHits"), Color: () => MutedColor()))),

            NeutralButton(() => _loc.T("rm.ui.close"), () => _drRecapWindow?.SetVisible(false)),
        }, Gap: 8f);
    }

    // 40 px tile: the killing skill/buff icon once the game has loaded it, else a tinted tile with ✕ (or ? for E).
    // Plain-weight glyph on purpose: bold "✕" draws blank in the game font (Stellar-Design-Language §6).
    private HudElement DrHeaderIconTile() => new BubbleElement(new CellElement(new RowElement(new HudElement[]
        {
            new SpacerElement(1f, DrHeaderIcon),
            new ConditionalElement(() => DrHeaderTex() != null,
                new GameTextureElement(DrHeaderTex, (int)DrHeaderIcon - 2, (int)DrHeaderIcon - 2,
                    () => _drShown?.Uv ?? new UvRect(0f, 0f, 1f, 1f)),
                new TextElement(() => _drShown?.Glyph ?? "✕", Color: () => DrTileGlyph(),
                    Width: DrHeaderIcon - 2f, Align: TextAlign.Center, NoWrap: true)),
        }, Gap: 0.01f, Justify: RowJustify.Center), Width: DrHeaderIcon))
    {
        FillColorFn = () => DrTileFill(),
        CornerRadius = 9f, PaddingX = 0f, PaddingY = 0f,
    };

    private object? DrHeaderTex()
    {
        var r = _drShown;
        if (r == null || r.IconId == 0) return null;
        if (r.Tex == null && r.TexTries < DrIconTries) { r.TexTries++; r.Tex = DrLoadIcon(r.IconId, r.IconIsBuff, out var uv); r.Uv = uv; }
        return r.Tex;
    }

    private object? DrLoadIcon(int id, bool buff, out UvRect uv)
    {
        uv = new UvRect(0f, 0f, 1f, 1f);
        try
        {
            var a = _services.GameAssets;
            if (buff) return a.LoadBuffIcon(id, out uv);
            // Imagine (aoyi) skills use their own loader; it returns null for everything else (WindowBuilder-Patterns).
            return a.LoadImagineIcon(id, out uv) ?? a.LoadSkillIcon(id, out uv);
        }
        catch { return null; }
    }

    // Tag chip: 20 px high, round (R1: 20/2 − 1 = 9), bold 11 text on an 18 % wash of the state colour.
    private HudElement DrTagChip() => new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(1f, 20f),
            new TextElement(() => _drShown?.Tag ?? "", Color: () => DrTagText(_drShown), NoWrap: true, FontSize: 11) { Bold = true },
        }, Gap: 0.01f, Justify: RowJustify.Center))
    {
        FillColorFn = () => Over(DrAccentOf(_drShown) with { A = 0.18f }, Menu.MenuBackground),
        CornerRadius = 9f, PaddingX = 6f, PaddingY = 0f,
    };

    // ── one LAST HITS row ─────────────────────────────────────────────────────────────────────────────────────────
    private DrHit? DrHitAt(int i)
    {
        var r = _drShown;
        return r != null && i < r.Hits.Length ? r.Hits[i] : null;
    }

    private HudElement DrHitRow(int i) => new ConditionalElement(() => DrHitAt(i) != null, new BubbleElement(new RowElement(
        new HudElement[]
        {
            // 3 px left bar (red on the lethal row, transparent otherwise) — also the row's 26 px height strut.
            new BubbleElement(new SpacerElement(3f, DrRowHeight))
            {
                FillColorFn = () => DrHitAt(i)?.Lethal == true ? DrRed : Transparent,
                CornerRadius = 1f, PaddingX = 0f, PaddingY = 0f,
            },
            new CellElement(new TextElement(() => DrHitAt(i)?.Time ?? "", Color: () => MutedColor(), NoWrap: true,
                FontSize: 12) { RichEmoji = true }, Width: 38f),
            DrHitIcon(i),
            // name | carrier | source as three cells (carrier mockup A, 560 px). Separate text elements also retire the
            // Thai-source + CJK-name clash of the old one-string "name <small source>" (DrScriptClash).
            new CellElement(new TextElement(() => DrHitName(i), Color: () => TextColor(), NoWrap: true, FontSize: 13)
                { RichEmoji = true, Ellipsize = true }, Width: DrNameW),
            new CellElement(new TextElement(() => DrHitAt(i)?.Carrier ?? "",
                Color: () => DrHitAt(i)?.CarrierMe == true ? DrAmber : DrParty, NoWrap: true, FontSize: 12)
                { Bold = true, Ellipsize = true }, Width: DrCarrierW),
            new CellElement(new TextElement(() => DrHitAt(i)?.Source ?? "", Color: () => MutedColor(), NoWrap: true,
                FontSize: 12) { Ellipsize = true }, Weight: 1f),
            // Amount, 70 px (carrier mockup A: no CRIT column, so the source gets that width). A crit is shown by bold
            // text — rich "<b>" baked at death (AmtCell), since TextElement.Bold is fixed at build time.
            new CellElement(new TextElement(() => DrHitAt(i)?.AmtCell ?? "",
                Color: () => DrHitAt(i)?.Lethal == true ? ErrorText : TextColor(),
                Align: TextAlign.Right, NoWrap: true, FontSize: 13) { RichEmoji = true }, Width: 70f),
            new SpacerElement(1f, 1f),
        }, Gap: 8f))
    {
        FillColorFn = () => DrHitAt(i)?.Lethal == true ? Over(DrRed with { A = 0.18f }, PanelColor()) : TileColor(),
        CornerRadius = 6f, PaddingX = 0f, PaddingY = 0f,
    });

    // 18 px icon over a tinted placeholder square (the mockup's gradient stand-in) until the game icon loads.
    private HudElement DrHitIcon(int i) => new CellElement(new RowElement(new HudElement[]
        {
            new BubbleElement(new GameTextureElement(() => DrHitTex(i), (int)DrIcon, (int)DrIcon,
                () => DrHitAt(i)?.Uv ?? new UvRect(0f, 0f, 1f, 1f)))
            {
                FillColorFn = () => DrHitAt(i)?.IsBuff == true ? DrBuffTile : DrSkillTile,
                CornerRadius = 4f, PaddingX = 0f, PaddingY = 0f,
            },
        }, Gap: 0.01f, Justify: RowJustify.Center), Width: DrIcon);

    private object? DrHitTex(int i)
    {
        var h = DrHitAt(i);
        if (h == null || h.Id == 0 || h.NameSrc == "fall") return null;
        if (h.Tex == null && h.TexTries < DrIconTries) { h.TexTries++; h.Tex = DrLoadIcon(h.Id, h.IsBuff, out var uv); h.Uv = uv; }
        return h.Tex;
    }

    // Hit name, bold on the lethal row — built once per hit (no theme colour inside, so it never needs a rebuild).
    private string DrHitName(int i)
    {
        var h = DrHitAt(i);
        if (h == null) return "";
        if (h.RichCache.Length == 0) h.RichCache = h.Lethal ? "<b>" + Esc(h.Name) + "</b>" : Esc(h.Name);
        return h.RichCache;
    }

    private static string Hex(ColorRgba c) =>
        $"{(int)(Math.Clamp(c.R, 0f, 1f) * 255f + 0.5f):x2}{(int)(Math.Clamp(c.G, 0f, 1f) * 255f + 0.5f):x2}{(int)(Math.Clamp(c.B, 0f, 1f) * 255f + 0.5f):x2}";

    private static ColorRgba Rgb(uint rgb, float a = 1f) =>
        new(((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f, a);

    // Names come from game tables / other players; a stray "<" must not open a rich-text tag.
    private static string Esc(string s) => s.IndexOf('<') < 0 ? s : s.Replace("<", "<noparse><</noparse>");
}
