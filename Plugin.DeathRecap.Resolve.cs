using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.RaidManager;

// Death Recap — turning the raw hits of ONE death into display strings + a state (spec states A–E). Runs once per death
// (never per hit), so table lookups and the cold reflection paths (.Tables.cs) are fine here.
// Name sources (Entity-Attributes-DeadState.md "Who killed me?"):
//   monster = GameData.World.GetMonsterByEntity (MonsterTable, + IsBoss); player = CombatLookup.GetEntityName;
//   skill = GameData.Combat.GetSkill; DoT tick (SourceKind Buff) = GetBuff (SkillId is then a buff id).
//   Untranslated placeholder (CJK text on a non-CJK client) or no name → DbmTable[id*100+1].Content (skills only) →
//   the row's NameDesign (developer name, Chinese) → "Skill <id>" / "Buff <id>".
public sealed partial class Plugin
{
    private enum DrState { Boss, Monster, Player, Dot, Fall, Drown, Unknown }

    private sealed class DrHit
    {
        public long   Ts;
        public long   Src;
        public int    Id;            // skill id, or buff id when IsBuff
        public bool   IsBuff;
        public int    Amount;
        public bool   Crit, Lethal;
        public string Time = "";     // "-4.1s" / "0.0s"
        public string Name = "";     // skill / buff name
        public string NameSrc = "";  // where Name came from: name | dbm | design | design-en | id | fall (logged)
        public string Source = "";   // killer name (+ " · DoT")
        public bool   HideSource;    // Source is Thai and Name CJK: one TMP string can't draw both (see DrScriptClash)
        public string Amt = "";      // "12,040"
        public string AmtCell = "";  // the row's amount text: bold rich text when the hit crit (no separate CRIT column)
        public string Carrier = "";  // raid-mechanic carrier guess: "Reika" / "Lusticia or Reika" / "you" ("" = none)
        public bool   CarrierMe;     // the guess is me alone → amber "you" + "Killed by your own …"
        public bool   CarrierTried;  // part of an attributed wave (logged even when Carrier stayed blank)
        public string CarrierDist = "";   // "8.4m" / "12.7m/17.3m" (log only)
        public object? Tex;          // icon texture once loaded (GameAssets caches the load itself)
        public int     TexTries;     // lookups so far — a missing icon stops being asked for after DrIconTries
        public UvRect  Uv = new(0f, 0f, 1f, 1f);
        public string RichCache = "";   // row name text (bold when lethal), built once on first draw
    }

    private sealed class DrDeath
    {
        public DrState State;
        public DateTime At;
        public string Title = "", Tag = "", Subtitle = "", Glyph = "✕";
        public int    IconId; public bool IconIsBuff;   // header icon (0 = tinted tile + glyph)
        public object? Tex; public int TexTries; public UvRect Uv = new(0f, 0f, 1f, 1f);
        public DrHit[] Hits = Array.Empty<DrHit>();
        public string Hint = "";                          // "total 92,330 in 4.1 s"
        public string HhMm = "", Line1Plain = "", Line1Bold = "", Line2 = "";
        public string Line1Cache = "";
    }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string N0(long v) => v.ToString("N0", Inv);

    private DrDeath DrBuildRecord(List<DrRawHit> raw, bool haveLethal, long deadType)
    {
        var rec = new DrDeath { At = DateTime.Now };
        rec.HhMm = rec.At.ToString("HH:mm", Inv);
        string zone = DrZoneName();
        bool cjkClient = HasCjk(zone);   // a CJK-language client: CJK skill names are real names, not placeholders

        long deathMs = _drDeathServerMs;
        var hits = new DrHit[raw.Count];
        long total = 0;
        for (int i = 0; i < raw.Count; i++)
        {
            var r = raw[i];
            var h = new DrHit
            {
                Ts = r.Ts, Src = r.Src, Id = r.Skill, IsBuff = r.Kind == DamageSourceKind.Buff, Amount = r.Amount,
                Crit = r.Crit, Lethal = haveLethal && r.Dead && i == raw.Count - 1,
            };
            h.Time = ((deathMs - r.Ts) <= 50 ? "0.0" : "-" + ((deathMs - r.Ts) / 1000f).ToString("0.0", Inv)) + "s";
            h.Amt = N0(r.Amount);
            h.AmtCell = r.Crit ? "<b>" + h.Amt + "</b>" : h.Amt;
            if (r.Kind == DamageSourceKind.Fall) { h.Name = L("rm.deathrecap.fallDamage"); h.NameSrc = "fall"; }
            else h.Name = DrSkillName(r.Skill, h.IsBuff, cjkClient, out h.NameSrc);
            string src = r.Kind == DamageSourceKind.Fall ? "" : DrSourceName(r.Src, out _);
            h.Source = h.IsBuff ? (src.Length > 0 ? src + " · " + L("rm.deathrecap.dot") : L("rm.deathrecap.dot")) : src;
            h.HideSource = DrScriptClash(h.Name, h.Source);
            total += r.Amount;
            hits[i] = h;
        }
        rec.Hits = hits;
        DrAttributeCarriers(hits, deathMs);   // Carrier on Decay/Share/Spread hits (.Carriers.cs) — before the header
        if (hits.Length > 0)
            rec.Hint = _loc.TFormat("rm.deathrecap.total", N0(total), ((deathMs - hits[0].Ts) / 1000f).ToString("0.0", Inv));

        DrHit? lethal = haveLethal && hits.Length > 0 && hits[^1].Lethal ? hits[^1] : null;
        DrHit? last   = hits.Length > 0 ? hits[^1] : null;
        string time   = rec.At.ToString("HH:mm:ss", Inv);

        if (lethal != null && raw[^1].Kind == DamageSourceKind.Fall)
            SetFall(rec, lethal.Amt, zone);
        else if (lethal != null && lethal.IsBuff)
        {
            string from = DrSourceName(lethal.Src, out _);
            rec.State = DrState.Dot; rec.Tag = L("rm.deathrecap.dot");
            rec.Title = _loc.TFormat(lethal.CarrierMe ? "rm.deathrecap.killedByOwn" : "rm.deathrecap.killedBy", lethal.Name);
            rec.Subtitle = DrCarriedBy(lethal) + DrFrom(from) + _loc.TFormat("rm.deathrecap.damage", lethal.Amt);
            rec.IconId = lethal.Id; rec.IconIsBuff = true;
            rec.Line1Bold = lethal.Name; rec.Line1Plain = " (" + L("rm.deathrecap.dot") + ")";
            rec.Line2 = from.Length > 0 ? $"{lethal.Amt} · {from}" : lethal.Amt;
        }
        else if (lethal != null)
        {
            string killer = DrSourceName(lethal.Src, out bool boss);
            rec.State = boss ? DrState.Boss : new EntityId(lethal.Src).IsPlayer ? DrState.Player : DrState.Monster;
            rec.Tag = boss ? L("rm.deathrecap.tag.boss") : "";
            rec.Title = lethal.CarrierMe ? _loc.TFormat("rm.deathrecap.killedByOwn", lethal.Name)
                                         : _loc.TFormat("rm.deathrecap.killedBy", killer.Length > 0 ? killer : L("rm.deathrecap.unknown"));
            rec.Subtitle = DrCarriedBy(lethal) + $"{lethal.Name} · {_loc.TFormat("rm.deathrecap.damage", lethal.Amt)} · {time}";
            rec.IconId = lethal.Id;
            rec.Line1Bold = killer.Length > 0 ? killer : L("rm.deathrecap.unknown");
            rec.Line1Plain = DrScriptClash(rec.Line1Bold, lethal.Name) ? "" : " — " + lethal.Name;   // one TMP string
            rec.Line2 = Join(lethal.Amt, zone);
        }
        else if (deadType == 3)
        {
            rec.State = DrState.Drown; rec.Tag = L("rm.deathrecap.tag.water"); rec.Title = L("rm.deathrecap.drowned");
            rec.Subtitle = last != null ? _loc.TFormat("rm.deathrecap.lastHitBefore", LastHitText(last)) : L("rm.deathrecap.lastHitNone");
            rec.Line1Bold = rec.Title; rec.Line2 = zone;
        }
        else if (deadType == 2)
            SetFall(rec, last != null && raw[^1].Kind == DamageSourceKind.Fall ? last.Amt : "", zone);
        else if (hits.Length > 0)
            SetLikely(rec, DrLikelyHit(hits, deathMs), deathMs, zone);
        else
        {
            // Death by state only and not one hit in the window: genuinely nothing to point at (scripted kill?).
            rec.State = DrState.Unknown; rec.Tag = L("rm.deathrecap.tag.scripted"); rec.Title = L("rm.deathrecap.causeUnknown"); rec.Glyph = "?";
            rec.Subtitle = L("rm.deathrecap.noHitsBefore");
            rec.Line1Bold = rec.Title; rec.Line2 = zone;
        }
        return rec;
    }

    // Death by state only (no lethal hit seen — packet order, or the kill came in a hit we never got flagged) but hits
    // exist: name the biggest recent one instead of "Cause unknown" (user-approved 2026-11-23). Stays the amber "?" state
    // (it's a guess), without the SCRIPTED? tag; the header icon shows that hit's skill/buff.
    private void SetLikely(DrDeath rec, DrHit h, long deathMs, string zone)
    {
        bool fall = h.NameSrc == "fall";
        string from = fall ? "" : DrSourceName(h.Src, out _);
        rec.State = DrState.Unknown; rec.Tag = ""; rec.Glyph = "?";
        rec.Title = _loc.TFormat(h.CarrierMe ? "rm.deathrecap.likelyByOwn" : "rm.deathrecap.likelyBy", h.Name);
        rec.Subtitle = DrCarriedBy(h) + DrFrom(from) + _loc.TFormat("rm.deathrecap.damage", h.Amt) + " · "
                     + _loc.TFormat("rm.deathrecap.secondsBefore", ((deathMs - h.Ts) / 1000f).ToString("0.0", Inv));
        if (!fall) { rec.IconId = h.Id; rec.IconIsBuff = h.IsBuff; }
        rec.Line1Bold = h.Name; rec.Line1Plain = " (" + L("rm.deathrecap.likely") + ")"; rec.Line2 = Join(h.Amt, zone);
    }

    // The largest hit of the last DrLikelyMs before the death; the largest overall when none is that recent.
    private const long DrLikelyMs = 5_000;

    private static DrHit DrLikelyHit(DrHit[] hits, long deathMs)
    {
        DrHit? best = null, bestAny = null;
        foreach (var h in hits)
        {
            if (bestAny == null || h.Amount > bestAny.Amount) bestAny = h;
            if (deathMs - h.Ts <= DrLikelyMs && (best == null || h.Amount > best.Amount)) best = h;
        }
        return best ?? bestAny!;
    }

    private void SetFall(DrDeath rec, string amt, string zone)
    {
        rec.State = DrState.Fall; rec.Tag = L("rm.deathrecap.tag.fall"); rec.Title = L("rm.deathrecap.fellTitle");
        rec.Subtitle = amt.Length > 0 ? _loc.TFormat("rm.deathrecap.fallSub", amt) : L("rm.deathrecap.fallSubNone");
        rec.Line1Bold = L("rm.deathrecap.fell"); rec.Line2 = Join(amt, zone);
    }

    // Localized catalog text (rm.deathrecap.*) — read once per death, never per frame.
    private string L(string key) => _loc.T(key);

    // "from <source> · " for a subtitle, or "".
    private string DrFrom(string from) => from.Length > 0 ? _loc.TFormat("rm.deathrecap.from", from) + " · " : "";

    private static string LastHitText(DrHit h) =>
        h.Source.Length > 0 && !h.HideSource ? $"{h.Source} — {h.Name}" : h.Name;

    private static string Join(string a, string b) =>
        a.Length == 0 ? b : b.Length == 0 ? a : a + " · " + b;

    private string DrZoneName()
    {
        try
        {
            if (!int.TryParse(_services.ClientState.CurrentSceneName, out int id)) return "";
            return _services.GameData.World.GetScene(id)?.Name ?? "";
        }
        catch { return ""; }
    }

    // Killer name. Monsters first (MonsterTable via the cached attr-10 template id); players by wire name.
    private string DrSourceName(long src, out bool boss)
    {
        boss = false;
        if (src == 0) return "";
        var id = new EntityId(src);
        try
        {
            if (!id.IsPlayer)
            {
                if (_services.GameData.World.GetMonsterByEntity(id) is { } m && !string.IsNullOrEmpty(m.Name)) { boss = m.IsBoss; return m.Name; }
            }
            var n = _services.CombatLookup.GetEntityName(id);
            if (!string.IsNullOrEmpty(n)) return n!;
        }
        catch { }
        return L(id.IsPlayer ? "rm.deathrecap.player" : "rm.deathrecap.unknown");
    }

    // Display name of a skill (or of a buff, for a DoT tick) + where it came from, for the log (nameSrc=...).
    private string DrSkillName(int id, bool isBuff, bool cjkClient, out string src)
    {
        string name = "";
        try { name = (isBuff ? _services.GameData.Combat.GetBuff(id)?.Name : _services.GameData.Combat.GetSkill(id)?.Name) ?? ""; }
        catch { }
        // The framework already substitutes "Skill 702205" / "Buff 855190" when the row has no usable name. That label is
        // non-empty and non-CJK, so without this it would win at nameSrc=name and starve the DBM / design-name fallbacks.
        if (IsSyntheticIdName(name)) name = "";
        src = "name";
        if (name.Length > 0 && (cjkClient || !HasCjk(name))) return name;
        // Untranslated boss rows hold a Chinese placeholder (e.g. 300031 "场地标记01") → the boss's countdown (DBM) name.
        src = "dbm";
        if (!isBuff && _drDbmContent.Get(id * 100 + 1) is { Length: > 0 } dbm && (cjkClient || !HasCjk(dbm))) return dbm;
        // Then the developers' own name (300031 → "点名放毒"). Chinese, but it says what the mechanic is, which beats an
        // id. Shown as its own CJK string: it is never put in one text element with Thai (DrScriptClash).
        // A non-CJK client gets the English from the embedded translation table when it has one (.Translate.cs).
        src = "design";
        string design = (isBuff ? _drBuffDesign : _drSkillDesign).Get(id).Trim();
        if (design.Length > 0)
        {
            if (!cjkClient && DrTranslateDesign(design) is { } en) { src = "design-en"; return en; }
            return design;
        }
        src = "id";
        return _loc.TFormat(isBuff ? "rm.deathrecap.buffId" : "rm.deathrecap.skillId", id.ToString(Inv));
    }

    // True for an id label rather than a name: "Skill 702205", "buff#855190", "Skill702205" (= ^(Skill|Buff)\s*#?\d+$,
    // case-insensitive, outer whitespace ignored). Hand-rolled so it allocates nothing.
    private static bool IsSyntheticIdName(string s)
    {
        int i = 0, end = s.Length;
        while (i < end && char.IsWhiteSpace(s[i])) i++;
        while (end > i && char.IsWhiteSpace(s[end - 1])) end--;
        if (string.Compare(s, i, "Skill", 0, 5, StringComparison.OrdinalIgnoreCase) == 0 && end - i >= 5) i += 5;
        else if (string.Compare(s, i, "Buff", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 && end - i >= 4) i += 4;
        else return false;
        while (i < end && char.IsWhiteSpace(s[i])) i++;
        if (i < end && s[i] == '#') i++;
        if (i >= end) return false;
        for (; i < end; i++)
            if (s[i] < '0' || s[i] > '9') return false;
        return true;
    }

    private static bool HasCjk(string s)
    {
        foreach (char c in s)
            if ((c >= '぀' && c <= 'ヿ') || (c >= '㐀' && c <= '鿿') || (c >= '가' && c <= '힯')) return true;
        return false;
    }

    private static bool HasThai(string s)
    {
        foreach (char c in s)
            if (c >= '฀' && c <= '๿') return true;
        return false;
    }

    // TMP picks ONE font face per string with no cross-script fallback, so Thai + CJK in one text element draws one of
    // them as tofu (Chat-System-Architecture.md). A CJK name next to a Thai player/monster name → show the name alone.
    private static bool DrScriptClash(string a, string b) =>
        (HasCjk(a) && HasThai(b)) || (HasThai(a) && HasCjk(b));

    // One line per death with the raw ids, so attribution can be checked against the log after a raid.
    private void DrLog(DrDeath rec, long dtFresh, long dtSheet)
    {
        var sb = new StringBuilder(256);
        sb.Append("[DeathRecap] state=").Append(rec.State)
          .Append(" signal=").Append(_drSigHit ? "hit" : "").Append(_drSigHit && _drSigState ? "+" : "").Append(_drSigState ? "state" : "")
          .Append(" title=\"").Append(rec.Title).Append("\" sub=\"").Append(rec.Subtitle).Append('"')
          .Append(" deadType=").Append(dtFresh).Append('/').Append(dtSheet)
          .Append(" deathMs=").Append(_drDeathServerMs).Append(" hits=[");
        foreach (var h in rec.Hits)
            sb.Append(' ').Append(h.Time).Append(" src=").Append(h.Src).Append(h.IsBuff ? " buff=" : " skill=").Append(h.Id)
              .Append(" \"").Append(h.Name).Append("\" nameSrc=").Append(h.NameSrc)
              // design-en: the original Chinese too, so a bad translation can be traced (cached lookup, log only)
              .Append(h.NameSrc == "design-en" ? " zh=\"" + (h.IsBuff ? _drBuffDesign : _drSkillDesign).Get(h.Id).Trim() + "\"" : "")
              .Append(" from=\"").Append(h.Source).Append("\" amt=").Append(h.Amount)
              .Append(h.Crit ? " crit" : "").Append(h.Lethal ? " LETHAL" : "").Append(';');
        sb.Append(" ]");
        _services.Log.Info(sb.ToString());
    }
}
