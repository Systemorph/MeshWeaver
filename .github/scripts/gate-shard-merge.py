#!/usr/bin/env python3
"""gate-shard-merge.py — fold a sharded node-repo gate's logs into ONE, and refuse a fan-out
whose parts do not add up to the whole.

    gate-shard-merge.py --logs <dir> --shards N --gate-result <result> --out <file>
    gate-shard-merge.py --self-test

═══ WHY A FOLD RATHER THAN A CONCATENATION ═══

The gate log is not just a transcript: a caller's Tests-area ratchet READS it
(MeshWeaver.Plugins' `scripts/check-test-suites.py --gate-log`, MeshWeaver.Manufacturing's
equivalent), and that parser takes **the LAST** `=== mw-plugin-test summary ===` block in the file
— deliberately, so a re-run appended to one log reads as the current one. Concatenating N shard
logs would therefore ratchet 1/N of the NodeTypes and report a clean sweep over the rest: a FALSE
PASS, produced silently, by the very step that was supposed to make sharding invisible.

So the shards' summaries are MERGED into a single block with a single terminal verdict, and this
file is where the invariant that makes that honest is enforced.

═══ THE INVARIANT: the slices must be a DISJOINT COVER ═══

Every shard prints, BEFORE it installs anything, a line built by `GateShardPlan.Describe`:

    shard 2/4: gating 15 of 59 discovered package(s) — A, B, …; installing 3 support package(s)
    gated on another shard: Store, AI, Maps[; installing 2 upstream package(s) gated by the repo that
    owns them: Edu, Publish]

The total counts the packages this repository OWNS. A package seeded from an upstream publication is
installed and judged by no shard, so it belongs in no slice and not in the total; it is named apart
(MeshWeaver#10270). A tester that still counts it in the total is refused below, as before.

That line is the shard's RECEIPT. Reading all N of them answers the one question no single shard
can: was every discovered package gated, exactly once? Three ways that can fail, each of which
otherwise renders as a green wall:

  * a shard's log is MISSING          → that slice was never gated, and an absent artifact is the
                                        same shape as "nothing to check";
  * two shards claim the same package → one of them double-judged it (and its verdict is then a
                                        coin toss between two meshes);
  * the union is SHORT of the total   → a package fell between the slices;
  * one shard GATES what another calls upstream → they disagree about what this repository owns, and
                                        the total can no longer be trusted.

A shard that discovered a DIFFERENT total is its own failure: the shards ran against one commit, so
disagreeing about how many packages exist means one of them read a different tree.

🚨 An unsharded run (`--shards 1`) carries no plan line at all — that is the pre-fan-out tester,
which prints no such line — so a single shard is folded as a straight copy and the cover check is
satisfied by construction. Never extend that exemption to N>1: it is the one case where "no
receipt" genuinely means "no fan-out".

Stdlib only. Exit 0 = the fold is sound; 1 = it is not, with the reason as a ::error:: annotation.
"""
from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

SUMMARY_HEADER = "=== mw-plugin-test summary ==="

# `GateReport.WriteSummary` writes exactly one of these, last.
VERDICT_RE = re.compile(r"^(ALL GREEN\.|GREEN — |GATE FAILED)")

# `GateShardPlan.Describe`.
PLAN_RE = re.compile(
    r"^shard (?P<index>\d+)/(?P<total>\d+): gating (?P<gated>\d+) of (?P<discovered>\d+) "
    r"discovered package\(s\) — (?P<names>.*?); installing \d+ support package\(s\)"
    r"(?:.*?; installing \d+ upstream package\(s\) gated by the repo that owns them: (?P<upstream>.*))?")

# The platform receipt `node-repo-gate.yml` writes as the FIRST line of every shard's log:
#     gate platform: set 4.0.14446 (re-resolved: the set this run resolved was overtaken …)
PLATFORM_RE = re.compile(r"^gate platform: set (?P<set>\S+)")

# `[PASS] Store (116 node(s), 10 type(s))`, optionally trailed by `[N/M content asset(s) served]`
# (GateReport.WriteSummary, for a package that ships content assets — a GATED package still),
# then optionally by an `[upstream: …]` / `[support: …]` marker. ONLY the marker says a line is
# NOT this shard's verdict. 🚨 Until MeshWeaver#4155 `marker` was `.*` — everything after the
# counts — so the content-asset annotation read as a support marker and the first real
# `shards: 4` run (MeshWeaver.Plugins#1765, run 34745137329) was refused as "gated 49 of 69":
# the 20 packages with content assets, every one of them judged, counted as fallen between the
# slices. The annotation is matched by NAME here so an unknown trailer cannot be mistaken for
# either; `_summary_blocks` refuses a trailer it does not recognise, out loud.
PACKAGE_RE = re.compile(
    r"^\[(?P<label>PASS|FAIL|DEBT)\] (?P<id>\S+) "
    r"(?:\((?P<nodes>\d+) node\(s\), (?P<types>\d+) type\(s\)\)|\(counts unavailable[^)]*\))"
    r"(?P<assets> \[\d+/\d+ content asset\(s\) served\])?"
    r"(?P<marker> \[(?:upstream|support): [^\]]*\])*"
    r"(?P<rest>.*)$")


class ShardLog:
    """One shard's parsed evidence."""

    def __init__(self, path: Path, text: str):
        self.path = path
        self.text = text
        self.plan = None
        for line in text.splitlines():
            match = PLAN_RE.match(line)
            if match:
                self.plan = match
                break
        self.platform = None
        for line in text.splitlines():
            match = PLATFORM_RE.match(line)
            if match:
                self.platform = match["set"]
                break
        self.blocks, self.verdict = _summary_blocks(text)

    @property
    def gated_ids(self) -> list[str]:
        """Package ids this shard JUDGED — support/upstream entries excluded."""
        return [pid for pid, marker, _ in self.blocks if not marker]


def _summary_blocks(text: str) -> tuple[list[tuple[str, str, list[str]]], str | None]:
    """(package id, marker, its summary lines) for the LAST summary block, plus the verdict line.

    The marker is '' for a package this shard gated, and the `[upstream: …]` / `[support: …]`
    text otherwise. Raises ValueError when the log cannot be read as evidence at all — a
    truncated summary must never fold into a clean one.
    """
    if SUMMARY_HEADER not in text:
        raise ValueError(
            f"carries no '{SUMMARY_HEADER}' line, so it is not a gate log this fold can read. "
            f"Refusing: an unreadable shard must never disappear into a merged summary.")
    body = text.rsplit(SUMMARY_HEADER, 1)[1]

    blocks: list[tuple[str, str, list[str]]] = []
    verdict: str | None = None
    current: list[str] | None = None
    for line in body.splitlines():
        if VERDICT_RE.match(line):
            verdict = line
            break
        package = PACKAGE_RE.match(line)
        if package:
            if package["rest"].strip():
                raise ValueError(
                    f"carries a package line with a trailer this fold does not recognise — "
                    f"{package['rest'].strip()!r} on {package['id']!r}. A trailer is either the "
                    f"content-asset annotation or an [upstream: …]/[support: …] marker; anything "
                    f"else would be silently read as one or the other (MeshWeaver#4155).")
            current = [line]
            blocks.append((package["id"], (package["marker"] or "").strip(), current))
            continue
        if line.startswith("FATAL:"):
            # Kept with the block that follows it — it is the run's own fatal, not a package's.
            blocks.append(("", "FATAL", [line]))
            current = None
            continue
        if current is not None:
            current.append(line)
    if verdict is None:
        raise ValueError(
            "ends without its terminal verdict line (ALL GREEN. / GREEN — … / GATE FAILED …), so "
            "its summary is TRUNCATED. A partial summary folded into the merged log would read as "
            "'those types were not gated', silently excusing every one of them.")
    return blocks, verdict


def _shard_index(path: Path) -> int:
    """The shard number from `gate-log-<sha>-shard-<i>/gate.log`'s directory name."""
    match = re.search(r"-shard-(\d+)$", path.parent.name)
    return int(match.group(1)) if match else 0


def fold(logs: dict[int, str], shards: int) -> tuple[str, list[str]]:
    """(merged log text, problems). An empty problem list means the cover holds."""
    problems: list[str] = []
    parsed: dict[int, ShardLog] = {}
    for index in range(1, shards + 1):
        if index not in logs:
            problems.append(
                f"shard {index}/{shards} produced NO gate log. Its slice of the packages was "
                f"therefore never gated — and an absent artifact reads exactly like 'nothing to "
                f"check', which is why this is an error rather than a shorter merge.")
            continue
        try:
            parsed[index] = ShardLog(Path(f"shard-{index}"), logs[index])
        except ValueError as error:
            problems.append(f"shard {index}/{shards}'s log {error}")

    # ── the cover, from the shards' own plan receipts ──
    if shards > 1:
        discovered: set[int] = set()
        claimed: dict[str, list[int]] = {}
        upstream: set[str] = set()
        for index, shard in sorted(parsed.items()):
            if shard.plan is None:
                problems.append(
                    f"shard {index}/{shards} printed no shard plan line. Either it did not run "
                    f"with --shard (it gated the WHOLE set, so some package was judged twice) or "
                    f"the pinned image predates the flag. Refusing to fold evidence whose "
                    f"provenance cannot be read.")
                continue
            if int(shard.plan["index"]) != index or int(shard.plan["total"]) != shards:
                problems.append(
                    f"shard {index}/{shards}'s log says it gated shard "
                    f"{shard.plan['index']}/{shard.plan['total']} — the artifact and its contents "
                    f"disagree about which slice this is.")
                continue
            discovered.add(int(shard.plan["discovered"]))
            upstream.update(p.strip() for p in (shard.plan["upstream"] or "").split(",") if p.strip())
            for pid in shard.gated_ids:
                claimed.setdefault(pid, []).append(index)

        if len(discovered) > 1:
            problems.append(
                f"the shards disagree about how many packages exist: {sorted(discovered)}. They "
                f"ran against ONE commit, so one of them read a different tree — no cover can be "
                f"checked against a moving total.")
        elif discovered and not problems:
            total = discovered.pop()
            duplicated = sorted(p for p, owners in claimed.items() if len(owners) > 1)
            if duplicated:
                problems.append(
                    f"{len(duplicated)} package(s) were gated by MORE THAN ONE shard "
                    f"({', '.join(duplicated)}) — a verdict must belong to exactly one shard.")
            contradicted = sorted(upstream & claimed.keys())
            if contradicted:
                problems.append(
                    f"{len(contradicted)} package(s) were gated by one shard and called UPSTREAM by "
                    f"another ({', '.join(contradicted)}) — the shards disagree about which packages "
                    f"this repository owns, so the total they were counted against means nothing.")
            if len(claimed) != total:
                missing = total - len(claimed)
                problems.append(
                    f"the shards gated {len(claimed)} package(s) between them but discovered "
                    f"{total} — {missing} fell between the slices and NOTHING judged them.")

    # ── ONE PLATFORM: every shard gated against the SAME set ──
    # A fan-out whose parts disagree must never report green. Each shard resolves its own platform
    # (a newer sealed set is taken, and a set overtaken while a shard waited is re-resolved), so two
    # shards of one run CAN end on different sets; the verdicts of the two halves are then judged
    # against two platforms and no longer add up to one gate. The receipt makes that visible.
    if shards > 1:
        sets = {index: shard.platform for index, shard in sorted(parsed.items())}
        named = {v for v in sets.values() if v}
        if named and any(v is None for v in sets.values()):
            silent = [i for i, v in sets.items() if v is None]
            problems.append(
                f"shard(s) {silent} printed no `gate platform:` receipt while the others did — "
                f"which platform they gated against cannot be read, so the shards cannot be shown "
                f"to have gated one set.")
        elif len(named) > 1:
            problems.append(
                f"the shards gated against DIFFERENT platform sets: "
                f"{', '.join(f'shard {i}={v}' for i, v in sets.items())}. A set sealed (or a set "
                f"overtaken) while the fan-out was running moved some shards and not others, so "
                f"the slices were judged against two platforms. Re-run the whole gate: every "
                f"shard then resolves the same newest sealed set.")

    # ── the merged log ──
    out: list[str] = []
    for index in sorted(parsed):
        out.append(f"───────── shard {index}/{shards} ─────────")
        out.append(parsed[index].text.rsplit(SUMMARY_HEADER, 1)[0].rstrip())
        out.append("")
    out.append(SUMMARY_HEADER)
    seen: set[str] = set()
    support: list[tuple[str, list[str]]] = []
    for index in sorted(parsed):
        for pid, marker, lines in parsed[index].blocks:
            if marker and pid:
                support.append((pid, lines))
                continue
            if pid and pid in seen:
                continue
            if pid:
                seen.add(pid)
            out.extend(lines)
    # 🚨 A support/upstream entry is emitted ONLY for a package no shard gated. Emitting it beside
    # the owner's entry would list the package twice, and the ratchet's own
    # "declared N type(s) but M per-type lines parsed" invariant would then reject the merged log —
    # correctly, since a package cannot have two verdicts.
    for pid, lines in support:
        if pid not in seen:
            seen.add(pid)
            out.extend(lines)
    verdicts = [parsed[i].verdict for i in sorted(parsed) if parsed[i].verdict]
    failed = [v for v in verdicts if v and v.startswith("GATE FAILED")]
    debt = [v for v in verdicts if v and v.startswith("GREEN — ")]
    if problems:
        out.append(f"GATE FAILED — the shard fold refused this run: {problems[0]}")
    elif failed:
        out.append(failed[0])
    elif debt:
        out.append(debt[0])
    else:
        out.append("ALL GREEN.")
    return "\n".join(out) + "\n", problems


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("--logs", type=Path, help="directory holding the downloaded shard logs")
    parser.add_argument("--shards", type=int, help="how many shards the plan job scheduled")
    parser.add_argument("--gate-result", default="success",
                        help="the matrix job's aggregate result, for the report")
    parser.add_argument("--out", type=Path, help="where to write the folded gate.log")
    parser.add_argument("--self-test", action="store_true", dest="self_test")
    args = parser.parse_args()

    if args.self_test:
        return self_test()
    for name in ("logs", "shards", "out"):
        if getattr(args, name) is None:
            parser.error(f"--{name} is required (or use --self-test)")

    logs: dict[int, str] = {}
    if args.logs.is_dir():
        for path in sorted(args.logs.rglob("gate.log")):
            index = _shard_index(path)
            if index:
                logs[index] = path.read_text(encoding="utf-8", errors="replace")
            elif args.shards == 1:
                logs[1] = path.read_text(encoding="utf-8", errors="replace")

    merged, problems = fold(logs, args.shards)
    args.out.write_text(merged, encoding="utf-8")
    print(f"folded {len(logs)} of {args.shards} shard log(s) into {args.out} "
          f"({len(merged.splitlines())} line(s); gate job result: {args.gate_result})")
    for problem in problems:
        print(f"::error title=Sharded gate did not cover its packages::{problem}", file=sys.stderr)
    return 1 if problems else 0


# ── self-test: the fold must be able to FAIL, and each way it can ────────────────────────────

def _log(index: int, total: int, discovered: int, gated: list[str],
         support: list[str] = (), verdict: str = "ALL GREEN.",
         assets: list[str] = (), platform: str = "") -> str:
    """`assets` names the packages whose line carries `[1/1 content asset(s) served]` — gated
    or support alike, exactly where GateReport puts it (before any marker)."""
    names = ", ".join(gated) or "(none)"
    sup = ", ".join(support) or "(none)"
    lines = ([f"gate platform: set {platform}"] if platform else []) + [
        f"shard {index}/{total}: gating {len(gated)} of {discovered} discovered package(s) — "
        f"{names}; installing {len(support)} support package(s) gated on another shard: {sup}",
        "",
        SUMMARY_HEADER,
    ]
    def annotation(pid: str) -> str:
        return " [1/1 content asset(s) served]" if pid in assets else ""
    for pid in gated:
        lines.append(f"[PASS] {pid} (3 node(s), 1 type(s)){annotation(pid)}")
        lines.append(f"    ok  {pid}/Type: compile=Ok render=ok tests=ok")
    for pid in support:
        lines.append(f"[PASS] {pid} (3 node(s), 0 type(s)){annotation(pid)}"
                     f" [support: installed, gated on another shard]")
    lines.append(verdict)
    return "\n".join(lines) + "\n"


# GateShardPlan.Describe, verbatim: GateShardPlanTest pins the same text on the writer's side.
RECEIPT_WITH_UPSTREAM = (
    "shard 2/2: gating 1 of 2 discovered package(s) — Leaf; installing 1 support package(s) "
    "gated on another shard: Sibling; installing 1 upstream package(s) gated by the repo that owns them: Base")


def _seeded(index: int, total: int, discovered: int, gated: list[str], upstream: list[str]) -> str:
    """A shard log of a run with an upstream seed: the receipt names the upstreams apart and the
    summary carries each as `[upstream: …]`, as GateReport writes it."""
    head, tail = _log(index, total, discovered, gated).split("\n", 1)
    head += (f"; installing {len(upstream)} upstream package(s) gated by the repo that owns them: "
             f"{', '.join(upstream)}")
    lines = "".join(f"[PASS] {pid} (3 node(s), 0 type(s)) [upstream: installed, not gated here]\n"
                    for pid in upstream)
    return f"{head}\n{tail}".replace("ALL GREEN.", lines + "ALL GREEN.")


def self_test() -> int:
    failures: list[str] = []

    def check(name: str, condition: bool, detail: str = "") -> None:
        if not condition:
            failures.append(f"{name}: {detail}")

    # A sound fan-out folds green, lists every gated package exactly once, and drops the support
    # copies (whose owners are present).
    merged, problems = fold({
        1: _log(1, 2, 4, ["A", "C"], ["B"]),
        2: _log(2, 2, 4, ["B", "D"], ["A"]),
    }, 2)
    check("sound fan-out has no problems", not problems, str(problems))
    check("sound fan-out is green", merged.rstrip().endswith("ALL GREEN."), merged[-200:])
    for pid in "ABCD":
        check(f"{pid} appears once",
              merged.count(f"[PASS] {pid} (") == 1,
              f"count={merged.count(f'[PASS] {pid} (')}")
    check("no support marker survives when the owner is present",
          "[support:" not in merged.split(SUMMARY_HEADER)[-1], merged[-400:])

    # 🚨 MeshWeaver#4155: a GATED package whose line carries the content-asset annotation is
    # still this shard's verdict — it must not fall between the slices — and a SUPPORT package
    # carrying both the annotation and its marker is still support. The exact shape of
    # MeshWeaver.Plugins run 34745137329, where 20 such packages read as unjudged.
    merged, problems = fold({
        1: _log(1, 2, 4, ["A", "C"], ["B"], assets=["A", "B"]),
        2: _log(2, 2, 4, ["B", "D"], ["A"], assets=["A", "B"]),
    }, 2)
    check("a gated package with a content-asset annotation is gated", not problems, str(problems))
    check("the annotation survives on the owner's line",
          "[PASS] A (3 node(s), 1 type(s)) [1/1 content asset(s) served]" in merged, merged[-400:])
    check("a support package with the annotation is still dropped beside its owner",
          merged.split(SUMMARY_HEADER)[-1].count("[PASS] A (") == 1
          and "[support:" not in merged.split(SUMMARY_HEADER)[-1], merged[-400:])
    # The package no shard gated keeps its support copy — annotation and marker intact — so the
    # ratchet still sees it was installed and by whom.
    merged, problems = fold({
        1: _log(1, 2, 3, ["A"], ["C"], assets=["C"]),
        2: _log(2, 2, 3, ["B"], ["C"], assets=["C"]),
    }, 2)
    check("an ungated support package with the annotation is still a cover problem",
          any("fell between the slices" in p for p in problems), str(problems))
    # 🎯 MeshWeaver.Plugins#8811: packages the change does not reach are gated by no shard and are not in
    # the total, so the fold is green and still lists them once, marked. The tester's own receipt.
    mark = "[support: installed, not gated: this change does not reach it]"
    merged, problems = fold({i: _log(i, 2, 2, [own], ["Store"]).replace("[support: installed, gated on another shard]", mark)
                             for i, own in ((1, "AI"), (2, "Crm"))}, 2)
    summary = merged.split(SUMMARY_HEADER)[-1]
    check("packages the change does not reach fold green and are listed once, marked",
          not problems and summary.count("[PASS] Store (") == 1 and mark in summary, str(problems) + summary[-400:])
    receipt = PLAN_RE.match("shard 2/2: gating 1 of 2 discovered package(s) — Crm; installing 1 support package(s) gated on "
                            "another shard: AI; installing 1 package(s) this change does not reach, gated by no shard: Store; "
                            "installing 1 upstream package(s) gated by the repo that owns them: Edu")
    check("a receipt naming packages the change does not reach parses, and they are not upstream",
          receipt is not None and (receipt["discovered"], receipt["names"], receipt["upstream"]) == ("2", "Crm", "Edu"),
          str(receipt and receipt.groupdict()))
    # An unrecognised trailer is refused, never read as gated OR as support.
    unknown = _log(2, 2, 2, ["B"]).replace("[PASS] B (3 node(s), 1 type(s))",
                                           "[PASS] B (3 node(s), 1 type(s)) [something new]")
    _, problems = fold({1: _log(1, 2, 2, ["A"]), 2: unknown}, 2)
    check("an unrecognised trailer is refused by name",
          any("does not recognise" in p and "[something new]" in p for p in problems), str(problems))

    # 🚨 MeshWeaver#10270: a run with an upstream seed. 17 packages of the repo over four shards, 38
    # upstreams installed beside them: every package of the repo is judged once, so it folds green.
    receipt = PLAN_RE.match(RECEIPT_WITH_UPSTREAM)
    check("the tester's receipt with upstreams parses",
          receipt is not None and (receipt["discovered"], receipt["names"], receipt["upstream"])
          == ("2", "Leaf", "Base"), str(receipt and receipt.groupdict()))
    own = [f"P{i:02}" for i in range(17)]
    ups = [f"U{i:02}" for i in range(38)]
    merged, problems = fold({i: _seeded(i, 4, 17, own[i - 1::4], ups) for i in range(1, 5)}, 4)
    summary = merged.split(SUMMARY_HEADER)[-1]
    check("a seeded fan-out folds clean", not problems, str(problems))
    check("…judging every package of the repo once and listing every upstream once",
          all(summary.count(f"[PASS] {p} (") == 1 for p in own + ups), summary[-400:])
    # The refusal stays: a seeded run that really lost a package is still short…
    _, problems = fold({i: _seeded(i, 4, 17, own[i - 1:16:4], ups) for i in range(1, 5)}, 4)
    check("a package lost beside upstreams is refused",
          any("gated 16" in p and "1 fell between the slices" in p for p in problems), str(problems))
    # …a tester that still slices the upstreams (the total counts them) is refused, as it was…
    _, problems = fold({i: _seeded(i, 4, 55, own[i - 1::4], ups) for i in range(1, 5)}, 4)
    check("a total that counts upstreams is refused",
          any("38 fell between the slices" in p for p in problems), str(problems))
    # …and a package of the repo cannot be hidden by calling it upstream on another shard.
    _, problems = fold({1: _seeded(1, 2, 2, ["A"], ["B"]), 2: _seeded(2, 2, 2, ["B"], ["U"])}, 2)
    check("a package both gated and called upstream is refused",
          any("called UPSTREAM" in p and "(B)" in p for p in problems), str(problems))

    # A missing shard is the finding, not a shorter merge.
    _, problems = fold({1: _log(1, 2, 4, ["A", "C"], ["B"])}, 2)
    check("a missing shard is refused", any("produced NO gate log" in p for p in problems),
          str(problems))

    # A package claimed twice.
    _, problems = fold({
        1: _log(1, 2, 4, ["A", "C"]),
        2: _log(2, 2, 4, ["A", "D"]),
    }, 2)
    check("a double-gated package is refused",
          any("MORE THAN ONE shard" in p for p in problems), str(problems))

    # A package no shard gated.
    _, problems = fold({
        1: _log(1, 2, 4, ["A"]),
        2: _log(2, 2, 4, ["B"]),
    }, 2)
    check("a package between the slices is refused",
          any("fell between the slices" in p for p in problems), str(problems))

    # Shards that read different trees.
    _, problems = fold({
        1: _log(1, 2, 4, ["A", "C"]),
        2: _log(2, 2, 5, ["B", "D"]),
    }, 2)
    check("a disagreed total is refused",
          any("disagree about how many packages exist" in p for p in problems), str(problems))

    # A shard that ran WITHOUT --shard prints no plan line: its evidence cannot be attributed.
    _, problems = fold({
        1: _log(1, 2, 4, ["A", "C"]),
        2: SUMMARY_HEADER + "\n[PASS] B (3 node(s), 0 type(s))\nALL GREEN.\n",
    }, 2)
    check("a shard with no plan line is refused",
          any("printed no shard plan line" in p for p in problems), str(problems))

    # A truncated summary (no verdict) must not fold into a clean one.
    _, problems = fold({
        1: _log(1, 2, 4, ["A", "C"]),
        2: _log(2, 2, 4, ["B", "D"]).rsplit("ALL GREEN.", 1)[0],
    }, 2)
    check("a truncated shard log is refused",
          any("TRUNCATED" in p for p in problems), str(problems))

    # A red shard carries its verdict into the merged log.
    merged, problems = fold({
        1: _log(1, 2, 4, ["A", "C"], verdict="GATE FAILED — 1 package(s) failed"),
        2: _log(2, 2, 4, ["B", "D"]),
    }, 2)
    check("a red shard folds red", merged.rstrip().endswith("GATE FAILED — 1 package(s) failed"),
          merged[-200:])
    check("a red shard is not itself a cover problem", not problems, str(problems))

    # 🚨 ONE PLATFORM (Manufacturing#158). Shards that gated the same set fold green; shards that
    # gated different sets — the one that was overtaken and re-resolved vs one that was not — are
    # refused; a shard without the receipt beside shards that have one is refused; and a fan-out
    # that carries no receipt at all (the pre-receipt lane) is not judged on it.
    _, problems = fold({
        1: _log(1, 2, 4, ["A", "C"], platform="4.0.14446"),
        2: _log(2, 2, 4, ["B", "D"], platform="4.0.14446"),
    }, 2)
    check("shards on one set fold clean", not problems, str(problems))
    merged, problems = fold({
        1: _log(1, 2, 4, ["A", "C"], platform="4.0.14445"),
        2: _log(2, 2, 4, ["B", "D"], platform="4.0.14446"),
    }, 2)
    check("shards on different sets are refused",
          any("DIFFERENT platform sets" in p and "4.0.14445" in p and "4.0.14446" in p for p in problems), str(problems))
    check("…and the merged verdict is red", "GATE FAILED — the shard fold refused" in merged, merged[-200:])
    _, problems = fold({
        1: _log(1, 2, 4, ["A", "C"], platform="4.0.14446"),
        2: _log(2, 2, 4, ["B", "D"]),
    }, 2)
    check("a shard with no receipt beside shards that have one is refused",
          any("printed no `gate platform:` receipt" in p for p in problems), str(problems))
    _, problems = fold({
        1: _log(1, 2, 4, ["A", "C"]),
        2: _log(2, 2, 4, ["B", "D"]),
    }, 2)
    check("no receipt anywhere is not judged", not problems, str(problems))

    # The unsharded lane: no plan line, and that is correct — one shard IS the whole set.
    merged, problems = fold({1: SUMMARY_HEADER + "\n[PASS] A (3 node(s), 0 type(s))\nALL GREEN.\n"}, 1)
    check("shards=1 folds as a copy", not problems, str(problems))
    check("shards=1 keeps its package", "[PASS] A (" in merged, merged)

    for failure in failures:
        print(f"✗ {failure}", file=sys.stderr)
    print(f"{'✗' if failures else '✓'} gate-shard-merge self-test: "
          f"{len(failures)} failure(s)", file=sys.stderr)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
