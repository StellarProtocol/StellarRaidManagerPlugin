#!/usr/bin/env python3
"""Analyze a Mechanic Recorder capture (mechrec_<scene>_<time>[_<mode>].jsonl[.gz]) into a Markdown report.

Usage:
    python tools/mechrec_analyze.py <capture.jsonl> [-o report.md] [--resources DIR] [--scene-config]

Input: JSON Lines written by Raid Manager's Mechanic Recorder (Developer Mode; <plugin data folder>/mechrec/). Every line has
  t (ms since start), srv (server epoch ms, 0 = unsynced), ev (event type), and per type:
  session {scene, sceneName, local, auto}   scene_change {scene, sceneName, from}   end {reason, events}
  ent_spawn {u, kind, type, base, name, p:[x,y,z,facing]}   ent_despawn {u}
  pos {e:[[u,x,y,z,facing], ...]}
  buff_add {u, bu, id, fire, layer, dur, create, fx?}   buff_change {u, bu, id, layer, dur, create}
  buff_fx {u, bu, id, fx}   buff_remove {u, bu, id}
  cast {u, base, skill, cu, p}   marker {slot, op, p?}   user_mark {n, x, y, z}
  warn {show, cat, host, hostBase, from, fromBase, tp:[[x,y,z],...], tid:[...], delay:[...], dur, clip?, shape?}
       ground-warning telegraph (ZWarningEffectShowInfo.Init); tp in the same world frame as pos; dur/clip seconds;
       shape = [WarningType, CircleRange, LineWidth, SectorRange, SectorNum]
       optional (2026-11-24+): face, fixRot, tgtType, wcount (Share2), scale/offset [x,y,z] (ShowInfo scale_/offset_ =
       real world size), pos [x,y,z] + yaw (caster pose at Init)
  warn_fb {host, hostBase, show, cat}   (NormalShowComp.warningEffect fallback, only while Init never fired)
  tip {id}   (CallLuaBridge.ShowTips configId = MessageTable id)
  ent_spawn kinds: player / monster / dummy / bullet (EEntityType 6/7; base = bullet id) / type<N>.
  Older captures (no bullets / warn / tip events) still analyze; the new sections just report "none".

Output (stdout or -o): (1) buff ids ranked by count with carrier breakdown, durations, layers, targets per
occurrence and names; (2) casts per caster BaseId with the buff ids that follow within 0-5 s; (3) arena: player
bounding box / centre / Y bands and clustered spawn positions per monster BaseId; (4) a +/-5 s event window around
each user_mark; (5) monster BaseIds with names; (6) warn showIds ranked by count (first/last time, caster base,
typical dur, targets per telegraph, shape) + fallback hosts; (7) tips by id with MessageTable text; (8) bullets by
base id with count and lifetime. --scene-config also prints a draft C# snippet in the shape of
MechanicCallouts.Data.cs. Names come from <resources>/Translated/BuffTable.json (fallback tables/BuffTable.json),
tables/MonsterTable.json, tables/BulletTable.json and tables/MessageTable.json; --resources defaults to the
workspace's Knowledge Base/Resources/release_3.7.
Stdlib only.
"""
import argparse
import gzip
import json
import os
import statistics
import sys
from collections import Counter, defaultdict

DEFAULT_RES = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..",
                           "Knowledge Base", "Resources", "release_3.7")
OCCURRENCE_GAP_MS = 1000      # buff adds of the same id within this gap = one "occurrence"
CORRELATE_MS = 5000           # cast → buff correlation window
MARK_WINDOW_MS = 5000         # ± window around user marks
CLUSTER_M = 3.0               # spawn clustering grid (metres)


def load_json(path):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def load_tables(res):
    buffs = load_json(os.path.join(res, "Translated", "BuffTable.json")) or load_json(os.path.join(res, "tables", "BuffTable.json"))
    mons = load_json(os.path.join(res, "Translated", "MonsterTable.json")) or load_json(os.path.join(res, "tables", "MonsterTable.json"))
    return buffs, mons


def load_extra_tables(res):
    bullets = load_json(os.path.join(res, "Translated", "BulletTable.json")) or load_json(os.path.join(res, "tables", "BulletTable.json"))
    msgs = load_json(os.path.join(res, "Translated", "MessageTable.json")) or load_json(os.path.join(res, "tables", "MessageTable.json"))
    return bullets, msgs


# Untranslated placeholder Name shared by most rows (Buff-Tracking.md §9) → use NameDesign instead.
PLACEHOLDER_NAMES = {"Spirit Blade Thrust count", "气刃突刺计数"}


def buff_name(buffs, bid):
    row = buffs.get(str(bid)) or {}
    name, design = row.get("Name") or "", row.get("NameDesign") or ""
    if name in PLACEHOLDER_NAMES:
        name = ""
    if design and design != name and design not in PLACEHOLDER_NAMES:
        return f"{name} / {design}" if name else design
    return name or "?"


def monster_name(mons, base, fallback=""):
    row = mons.get(str(base)) or {}
    return row.get("Name") or fallback or "?"


def read_events(path):
    # .jsonl.gz (Recorder modes, 2026-12-17): a file cut short (crash / still recording) ends at its last flushed block —
    # gzip raises EOFError there; keep what was read. Event types this report doesn't use (hp, death, revive, dmg, pcast,
    # pskill) are simply never counted.
    events = []
    opener = gzip.open if path.endswith(".gz") else open
    with opener(path, "rt", encoding="utf-8") as f:
        try:
            for n, line in enumerate(f, 1):
                line = line.strip()
                if not line:
                    continue
                try:
                    events.append(json.loads(line))
                except ValueError:
                    print(f"warning: line {n} is not valid JSON, skipped", file=sys.stderr)
        except EOFError:
            print("warning: compressed file ends early (truncated) — read up to the last complete block", file=sys.stderr)
    return events


class Capture:
    def __init__(self, events):
        self.events = events
        self.scenes = []                    # (scene id, name)
        self.ents = {}                      # uuid → spawn record
        self.adds = []                      # buff_add events
        self.lifetimes = defaultdict(list)  # buff id → observed lifetimes (ms)
        self.casts = []
        self.marks = []
        self.player_pos = []                # (x, y, z)
        self.warns = []                     # warn events (ground telegraphs)
        self.warn_fbs = []                  # warn_fb events (fallback hook)
        self.tips = []                      # tip events
        self.ent_life = defaultdict(list)   # uuid → [spawn t, despawn t or None] per life (uuids can recycle)
        open_buffs = {}
        for e in events:
            ev = e.get("ev")
            if ev in ("session", "scene_change"):
                self.scenes.append((e.get("scene"), e.get("sceneName", "")))
            elif ev == "ent_spawn":
                self.ents.setdefault(e["u"], e)
                self.ent_life[e["u"]].append([e["t"], None, e.get("base", 0), e.get("kind")])
            elif ev == "ent_despawn":
                lives = self.ent_life.get(e["u"])
                if lives and lives[-1][1] is None:
                    lives[-1][1] = e["t"]
            elif ev == "warn":
                self.warns.append(e)
            elif ev == "warn_fb":
                self.warn_fbs.append(e)
            elif ev == "tip":
                self.tips.append(e)
            elif ev == "buff_add":
                self.adds.append(e)
                open_buffs[(e["u"], e["bu"])] = e
            elif ev == "buff_remove":
                a = open_buffs.pop((e["u"], e["bu"]), None)
                if a:
                    self.lifetimes[a["id"]].append(e["t"] - a["t"])
            elif ev == "cast":
                self.casts.append(e)
            elif ev == "user_mark":
                self.marks.append(e)
            elif ev == "pos":
                for u, x, y, z, *_ in e.get("e", []):
                    if self.kind(u) == "player":
                        self.player_pos.append((x, y, z))

    def kind(self, u):
        return (self.ents.get(u) or {}).get("kind", "?")

    def base(self, u):
        return (self.ents.get(u) or {}).get("base", 0)

    def carrier_label(self, u):
        k = self.kind(u)
        return f"{k} {self.base(u)}" if k in ("monster", "dummy", "bullet") else k


def fmt_ms(v):
    return "-" if v is None else f"{v / 1000:.1f}s"


def section_buffs(cap, buffs, out):
    out.append("## 1. Buff ids by count\n")
    out.append("| id | name | adds | carriers (kind/base) | observed life (median) | dur field (median) | max layer | targets/occurrence |")
    out.append("|---|---|---|---|---|---|---|---|")
    by_id = defaultdict(list)
    for a in cap.adds:
        by_id[a["id"]].append(a)
    for bid, adds in sorted(by_id.items(), key=lambda kv: -len(kv[1])):
        carriers = Counter(cap.carrier_label(a["u"]) for a in adds)
        durs = [a.get("dur", 0) for a in adds if a.get("dur", 0) > 0]
        life = cap.lifetimes.get(bid)
        occ, cur, last_t = [], set(), None
        for a in sorted(adds, key=lambda a: a["t"]):
            if last_t is not None and a["t"] - last_t > OCCURRENCE_GAP_MS:
                occ.append(len(cur)); cur = set()
            cur.add(a["u"]); last_t = a["t"]
        if cur:
            occ.append(len(cur))
        carr = ", ".join(f"{k}×{n}" for k, n in carriers.most_common(4))
        out.append(f"| {bid} | {buff_name(buffs, bid)} | {len(adds)} | {carr} | "
                   f"{fmt_ms(statistics.median(life)) if life else '-'} | "
                   f"{fmt_ms(statistics.median(durs)) if durs else '-'} | {max(a.get('layer', 1) for a in adds)} | "
                   f"{statistics.median(occ) if occ else '-'} (max {max(occ) if occ else '-'}) |")
    out.append("")


def section_casts(cap, buffs, mons, out):
    out.append("## 2. Casts per caster BaseId, with buffs added within 0-5 s\n")
    by_base = defaultdict(Counter)
    follow = defaultdict(Counter)
    adds = sorted(cap.adds, key=lambda a: a["t"])
    for c in cap.casts:
        by_base[c.get("base", 0)][c["skill"]] += 1
        for a in adds:
            if a["t"] < c["t"]:
                continue
            if a["t"] - c["t"] > CORRELATE_MS:
                break
            follow[(c.get("base", 0), c["skill"])][a["id"]] += 1
    for base, skills in sorted(by_base.items(), key=lambda kv: -sum(kv[1].values())):
        out.append(f"### {base} — {monster_name(mons, base)}\n")
        out.append("| skill | casts | buffs within 5 s (id×n) |")
        out.append("|---|---|---|")
        for skill, n in skills.most_common():
            f = follow.get((base, skill), Counter())
            top = ", ".join(f"{bid} {buff_name(buffs, bid)}×{k}" for bid, k in f.most_common(5)) or "-"
            out.append(f"| {skill} | {n} | {top} |")
        out.append("")


def section_arena(cap, mons, out):
    out.append("## 3. Arena\n")
    if cap.player_pos:
        xs, ys, zs = zip(*cap.player_pos)
        out.append(f"Player positions: {len(cap.player_pos)} samples. "
                   f"x {min(xs):.1f}..{max(xs):.1f}, z {min(zs):.1f}..{max(zs):.1f}, "
                   f"centre ({(min(xs) + max(xs)) / 2:.1f}, {(min(zs) + max(zs)) / 2:.1f}), "
                   f"half-extents {(max(xs) - min(xs)) / 2:.1f} x {(max(zs) - min(zs)) / 2:.1f}\n")
        bands = Counter(round(y / 5) * 5 for y in ys)
        out.append("Y bands (5 m bins, samples): " + ", ".join(f"{b}:{n}" for b, n in sorted(bands.items())) + "\n")
    else:
        out.append("No player positions recorded.\n")
    spawns = defaultdict(Counter)
    for u, s in cap.ents.items():
        if s.get("kind") in ("monster", "dummy") and s.get("p"):
            x, y, z = s["p"][:3]
            spawns[s.get("base", 0)][(round(x / CLUSTER_M) * CLUSTER_M, round(y / CLUSTER_M) * CLUSTER_M,
                                      round(z / CLUSTER_M) * CLUSTER_M)] += 1
    out.append("| monster base | name | spawns | clusters (x, y, z ×n) |")
    out.append("|---|---|---|---|")
    for base, cl in sorted(spawns.items(), key=lambda kv: -sum(kv[1].values())):
        name = monster_name(mons, base, next((s.get("name", "") for s in cap.ents.values() if s.get("base") == base), ""))
        pts = "; ".join(f"({x:.0f}, {y:.0f}, {z:.0f})×{n}" for (x, y, z), n in cl.most_common(6))
        out.append(f"| {base} | {name} | {sum(cl.values())} | {pts} |")
    out.append("")


def section_marks(cap, buffs, out):
    out.append("## 4. Around each user mark (±5 s, positions omitted)\n")
    if not cap.marks:
        out.append("No user marks.\n")
        return
    for m in cap.marks:
        out.append(f"### Mark #{m.get('n')} at {fmt_ms(m['t'])}\n")
        for e in cap.events:
            if e.get("ev") in ("pos", "user_mark") or abs(e["t"] - m["t"]) > MARK_WINDOW_MS:
                continue
            d = e["t"] - m["t"]
            desc = {k: v for k, v in e.items() if k not in ("t", "srv", "ev")}
            extra = ""
            if e.get("ev", "").startswith("buff"):
                extra = f" — {buff_name(buffs, e.get('id'))} on {cap.carrier_label(e.get('u'))}"
            out.append(f"- `{d:+6d} ms` **{e['ev']}** {json.dumps(desc, ensure_ascii=False)}{extra}")
        out.append("")


def section_monsters(cap, mons, out):
    out.append("## 5. Monster BaseIds seen\n")
    out.append("| base | name | kind | MonsterType | count |")
    out.append("|---|---|---|---|---|")
    seen = Counter((s.get("base", 0), s.get("kind")) for s in cap.ents.values() if s.get("kind") in ("monster", "dummy"))
    for (base, kind), n in sorted(seen.items(), key=lambda kv: -kv[1]):
        row = mons.get(str(base)) or {}
        out.append(f"| {base} | {monster_name(mons, base)} | {kind} | {row.get('MonsterType', '-')} | {n} |")
    out.append("")


def median_or_dash(vals, fmt="{:.2f}"):
    vals = [v for v in vals if isinstance(v, (int, float))]
    return fmt.format(statistics.median(vals)) if vals else "-"


def vec_xz(ws, key):
    """Median x / z of an optional [x,y,z] field ('-' when no event carries it — older captures)."""
    vs = [w[key] for w in ws if isinstance(w.get(key), list) and len(w[key]) >= 3]
    if not vs:
        return "-"
    return f"{median_or_dash([v[0] for v in vs])} / {median_or_dash([v[2] for v in vs])}"


def share_text(ws):
    """Median Share2 circle/line/sector + most common secNum, then the most common face/fixRot/tgtType."""
    sh = [w["shape"] for w in ws if isinstance(w.get("shape"), list) and len(w["shape"]) >= 5]
    if not sh:
        return "-"
    num = Counter(s[4] for s in sh).most_common(1)[0][0]
    txt = (f"{median_or_dash([s[1] for s in sh])}/{median_or_dash([s[2] for s in sh])}/"
           f"{median_or_dash([s[3] for s in sh])}/{num}")
    flags = [(w.get("face"), w.get("fixRot"), w.get("tgtType")) for w in ws if "tgtType" in w]
    if flags:
        f, r, t = Counter(flags).most_common(1)[0][0]
        txt += f", {'-' if f is None else f}/{'-' if r is None else r}/{t}"
    return txt


def section_warns(cap, mons, out):
    out.append("## 6. Ground-warning telegraphs (warn) by showId\n")
    if not cap.warns:
        out.append("No warn events (capture predates the telegraph hook, or none fired).\n")
    else:
        by_show = defaultdict(list)
        for w in cap.warns:
            by_show[w.get("show", 0)].append(w)
        if len(by_show) > 0.8 * len(cap.warns) and len(cap.warns) > 10:
            out.append("_Most showIds occur once — showId looks per-instance; see the (cat, caster) table below._\n")
        out.append("| showId | n | first | last | caster base (from / host) | dur (median s) | clip (median s) | targets/telegraph (median, max) | shape type | scale x/z (median) | offset x/z (median) | share (circle/line/sector/secNum, face/fixRot/tgtType) |")
        out.append("|---|---|---|---|---|---|---|---|---|---|---|---|")
        for show, ws in sorted(by_show.items(), key=lambda kv: (-len(kv[1]), kv[0])):
            casters = Counter(w.get("fromBase") or w.get("hostBase") or 0 for w in ws)
            ntgt = [max(len(w.get("tp", [])), len(w.get("tid", []))) for w in ws]
            shapes = Counter((w.get("shape") or [None])[0] for w in ws)
            cstr = ", ".join(f"{b} {monster_name(mons, b) if b else '(player/none)'}×{n}" for b, n in casters.most_common(3))
            out.append(f"| {show} | {len(ws)} | {fmt_ms(ws[0]['t'])} | {fmt_ms(ws[-1]['t'])} | {cstr} | "
                       f"{median_or_dash([w.get('dur') for w in ws])} | {median_or_dash([w.get('clip') for w in ws])} | "
                       f"{statistics.median(ntgt)} ({max(ntgt)}) | "
                       f"{', '.join(f'{s}×{n}' for s, n in shapes.most_common(2))} | "
                       f"{vec_xz(ws, 'scale')} | {vec_xz(ws, 'offset')} | {share_text(ws)} |")
        out.append("")
        out.append("By (cat, caster base):\n")
        out.append("| cat | caster base | n | first | last | dur (median s) |")
        out.append("|---|---|---|---|---|---|")
        by_cc = defaultdict(list)
        for w in cap.warns:
            by_cc[(w.get("cat", 0), w.get("fromBase") or w.get("hostBase") or 0)].append(w)
        for (cat, base), ws in sorted(by_cc.items(), key=lambda kv: -len(kv[1])):
            out.append(f"| {cat} | {base} {monster_name(mons, base) if base else ''} | {len(ws)} | {fmt_ms(ws[0]['t'])} | "
                       f"{fmt_ms(ws[-1]['t'])} | {median_or_dash([w.get('dur') for w in ws])} |")
        out.append("")
    if cap.warn_fbs:
        out.append(f"Fallback warn_fb events: {len(cap.warn_fbs)} (Init never fired → AOT-inlined?). By host base: " +
                   ", ".join(f"{b}×{n}" for b, n in Counter(f.get("hostBase", 0) for f in cap.warn_fbs).most_common(8)) + "\n")


def section_tips(cap, msgs, out):
    out.append("## 7. Tips (ShowTips configId)\n")
    if not cap.tips:
        out.append("No tip events.\n")
        return
    by_id = defaultdict(list)
    for e in cap.tips:
        by_id[e.get("id", 0)].append(e["t"])
    out.append("| id | n | first | last | text (MessageTable) |")
    out.append("|---|---|---|---|---|")
    for tid, ts in sorted(by_id.items(), key=lambda kv: kv[1][0]):
        text = ((msgs.get(str(tid)) or {}).get("Content") or "?").replace("|", "/").replace("\n", " ")
        out.append(f"| {tid} | {len(ts)} | {fmt_ms(ts[0])} | {fmt_ms(ts[-1])} | {text[:120]} |")
    out.append("")


def section_bullets(cap, bullets, out):
    out.append("## 8. Bullets by base id\n")
    by_base = defaultdict(list)    # base → lifetimes (ms, None = still alive at the end)
    for lives in cap.ent_life.values():
        for start, end, base, kind in lives:
            if kind == "bullet":
                by_base[base].append(None if end is None else end - start)
    if not by_base:
        out.append("No bullet entities (capture predates bullet recording, or the toggle was off).\n")
        return
    out.append("| base | name (BulletTable) | count | life median | life max | table Duration |")
    out.append("|---|---|---|---|---|---|")
    for base, lifes in sorted(by_base.items(), key=lambda kv: -len(kv[1])):
        row = bullets.get(str(base)) or {}
        done = [v for v in lifes if v is not None]
        out.append(f"| {base} | {row.get('Name', '?')} | {len(lifes)} | "
                   f"{fmt_ms(statistics.median(done)) if done else '-'} | {fmt_ms(max(done)) if done else '-'} | "
                   f"{row.get('Duration', '-')} |")
    out.append("")


def scene_config(cap, buffs, mons):
    scenes = sorted({s for s, _ in cap.scenes if s})
    player_buffs = Counter(a["id"] for a in cap.adds if cap.kind(a["u"]) == "player")
    mob_buffs = Counter(a["id"] for a in cap.adds if cap.kind(a["u"]) in ("monster", "dummy"))

    def hidden(bid):
        row = buffs.get(str(bid)) or {}
        return row.get("Visible", 1) != 1 or not row.get("Icon")

    cand = sorted({b for b in player_buffs if hidden(b)} | {b for b in mob_buffs if hidden(b)})
    casters = {c.get("base", 0) for c in cap.casts}
    carriers = {cap.base(a["u"]) for a in cap.adds if a["id"] in cand and cap.kind(a["u"]) in ("monster", "dummy")}
    monsters = sorted(b for b in casters | carriers if b)
    bosses = sorted(b for b in {s.get("base", 0) for s in cap.ents.values()}
                    if (mons.get(str(b)) or {}).get("MonsterType") == 2)
    name = next((n for _, n in cap.scenes if n), "New scene")
    lines = ["// Draft — edit before use (MechanicCallouts.Data.cs shape).",
             f"// Candidate mechanic buffs = hidden (Visible != 1 or no icon) buffs seen on players/monsters.",
             "private static readonly (int Id, CalloutDef Def)[] NewScene =", "{"]
    for b in cand:
        if b in player_buffs:
            lines.append(f'    ({b}, new("Group", "{buff_name(buffs, b)}", 0)),   // on players ×{player_buffs[b]}')
    lines += ["};", "",
              f'Add("{name}", SceneKind.NEW, new[] {{ {", ".join(map(str, scenes))} }}, NewScene,',
              f"    new[] {{ {', '.join(map(str, cand))} }},",
              f"    new[] {{ {', '.join(map(str, monsters))} }},",
              f"    new[] {{ {', '.join(map(str, bosses))} }});"]
    return "\n".join(lines)


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("capture")
    ap.add_argument("-o", "--output", help="write the report here instead of stdout")
    ap.add_argument("--resources", default=DEFAULT_RES, help="Resources/release_3.7 folder (BuffTable / MonsterTable)")
    ap.add_argument("--scene-config", action="store_true", help="append a draft C# scene-table snippet")
    args = ap.parse_args()

    buffs, mons = load_tables(args.resources)
    bullets, msgs = load_extra_tables(args.resources)
    cap = Capture(read_events(args.capture))
    out = [f"# Mechanic capture: {os.path.basename(args.capture)}\n",
           f"Events: {len(cap.events)}; scenes: " + ", ".join(f"{s} {n}" for s, n in cap.scenes) +
           f"; entities: {len(cap.ents)}; buff adds: {len(cap.adds)}; casts: {len(cap.casts)}; marks: {len(cap.marks)}"
           f"; warns: {len(cap.warns)}; tips: {len(cap.tips)}"
           + ("" if buffs else "  \n_BuffTable not found — names unavailable (check --resources)._") + "\n"]
    section_buffs(cap, buffs, out)
    section_casts(cap, buffs, mons, out)
    section_arena(cap, mons, out)
    section_marks(cap, buffs, out)
    section_monsters(cap, mons, out)
    section_warns(cap, mons, out)
    section_tips(cap, msgs, out)
    section_bullets(cap, bullets, out)
    if args.scene_config:
        out += ["## Draft scene config\n", "```csharp", scene_config(cap, buffs, mons), "```", ""]
    text = "\n".join(out)
    if args.output:
        with open(args.output, "w", encoding="utf-8") as f:
            f.write(text)
        print(f"wrote {args.output}")
    else:
        sys.stdout.reconfigure(encoding="utf-8")
        print(text)


if __name__ == "__main__":
    main()
