#!/usr/bin/env python3
"""Which delivery run that is still going will publish this commit?

    python3 .github/scripts/cd-live-publisher.py --sha SHA --run-id ID --line main
    python3 .github/scripts/cd-live-publisher.py --self-test

WHY
---
Between a commit's green check and the end of its image build, its set is missing and nothing is wrong.
main-cd asks "is another run already on it?" in four places, and asked it with
`actions/runs?head_sha=<commit>`. That question misses the run it is looking for in two ways, both
measured on all ten "incomplete image set" alarms of 2026-12-20 to 12-27 (none of them a gap):

  * A run's `head_sha` is the line's tip when the run was CREATED, not the commit it delivers. The gate
    picks that later (`cd-target.py`). On 2026-12-27 run 17194 was building 9a723ed with head 05b78c6, so
    run 17196 did not see it, raised the alarm (#10377) and built the same set a second time.
  * The listing holds EVERY workflow's runs, newest first, and the probe read one page of 30 to 60. A
    commit of main collects more than a hundred within the hour: on 2026-12-26 run 16971 was building
    fbfa22c with that very head and was not on the page (#10245).

THE RULE
--------
Only runs of main-cd itself are listed, and each unfinished one is judged by its jobs:

  publishes  its gate decided to publish, and the commit in the name of the job PUBLISHES is this commit
             or a later state that contains it.
  may        it has not decided yet (or its job names no commit) and its `head_sha` is this commit.
  neither    its gate declined or failed, its promotion ended without success, it delivers another
             commit, or it is older than BOUND minutes.

BOUND is counted from the start of the gate, or from the run's creation while it waits. A promotion ends
about 20 minutes after its gate starts; a run that needs two hours is not a publication to wait for.

OUTPUT: reason lines, then two answers, each empty or `<run id> <status> <since> <url>`:
  defer_to=  stand down for this run. Any run that `publishes`; of those that only `may`, OLDER ones
             alone, so two runs that ask at the same moment never both stand down.
  live=      this commit has a publisher. Every run that `publishes` or `may`. Never a reason to decline.

An unreadable answer is exit 1. The caller decides what that means: publish, or alarm; never "wait".
Manual: Doc/Architecture/CdLedgerRecordsFailures.
"""
from __future__ import annotations

import argparse
import datetime
import importlib.util
import os
import re
import sys
from typing import Callable, NamedTuple

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import ghrest  # noqa: E402

_spec = importlib.util.spec_from_file_location("cd_overtaken", os.path.join(HERE, "cd-overtaken.py"))
assert _spec and _spec.loader
overtaken = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(overtaken)          # the job names and how a job is found live there, once

PROMOTES = "Promote: tag the full set (all-or-nothing)"
TARGET = re.compile(r"\(for ([0-9a-f]{7,40})\)$")
BOUND = 120                                  # minutes
PAGES = 5


class Live(NamedTuple):
    run_id: int
    status: str
    since: str
    url: str
    publishes: bool

    def __str__(self) -> str:
        return f"{self.run_id} {self.status} {self.since} {self.url}"


def epoch(stamp: str) -> float:
    return datetime.datetime.fromisoformat(stamp.replace("Z", "+00:00")).timestamp()


def judge(run: dict, jobs: list[dict], sha: str, contains: Callable[[str, str], bool], now: float) -> tuple[Live | None, str]:
    """What one unfinished run is to `sha`, and why. Pure."""
    def is_(publishes: bool) -> Live | None:
        return Live(int(run["id"]), run["status"], since, run["html_url"], publishes)

    gate = overtaken.job(jobs, overtaken.GATE)
    started = gate is not None and gate.get("status") != "queued" and bool(gate.get("started_at"))
    since = gate["started_at"] if gate and started else run["created_at"]
    if (now - epoch(since)) / 60 > BOUND:
        return None, f"has been going since {since}, longer than {BOUND} min: not a publication to wait for"
    on_this_head = run.get("head_sha") == sha
    if not gate or not started:
        return (is_(False), "waits, on this commit") if on_this_head else (None, "waits, on another head")
    if gate.get("status") == "completed" and gate.get("conclusion") != "success":
        return None, f"its gate ended {gate.get('conclusion')}"
    decided = overtaken.job(jobs, overtaken.PUBLISHES)
    if decided is None:
        return (is_(False), "is deciding, on this commit") if on_this_head else (None, "is deciding, on another head")
    if decided.get("conclusion") == "skipped":
        return None, "declined to publish"
    promote = overtaken.job(jobs, PROMOTES)
    if promote and promote.get("status") == "completed" and promote.get("conclusion") != "success":
        return None, f"its promotion ended {promote.get('conclusion')}"
    named = TARGET.search(decided["name"])
    if named is None:
        return (is_(False), "publishes, on this head") if on_this_head else (None, "publishes, on another head")
    target = named.group(1)
    if sha.startswith(target):
        return is_(True), "publishes this commit"
    if contains(target, sha):
        return is_(True), f"publishes {target}, which contains this commit"
    return None, f"publishes {target}, which does not contain this commit"


def answer(sha: str, me: int, runs: list[dict], jobs_of: Callable[[dict], list[dict]],
           contains: Callable[[str, str], bool], now: float,
           say: Callable[[str], None] = lambda _: None) -> tuple[Live | None, Live | None]:
    """(the run to stand down for, any publisher of this commit). Pure."""
    found: list[Live] = []
    for run in sorted(runs, key=lambda r: int(r["id"])):
        if int(run["id"]) == me or run["status"] == "completed":
            continue
        verdict, why = judge(run, jobs_of(run), sha, contains, now)
        say(f"  run {run['id']} ({run['status']}) {why}")
        found += [verdict] if verdict else []
    found.sort(key=lambda v: not v.publishes)              # a run that publishes before one that may
    defer = next((v for v in found if v.publishes or v.run_id < me), None)
    return defer, next(iter(found), None)


def unfinished(page_of: Callable[[int], list[dict]], now: float) -> list[dict]:
    """The runs that have not finished, back to twice the bound. A listing that ends early is refused."""
    out: list[dict] = []
    for page in range(1, PAGES + 1):
        runs = page_of(page)
        out += [r for r in runs if r["status"] != "completed"]
        if not runs or epoch(runs[-1]["created_at"]) < now - 2 * BOUND * 60:
            return out
    raise ValueError(f"{PAGES} pages of runs do not reach back {2 * BOUND} min")


def self_test() -> int:
    failures = 0

    def check(name: str, got: object, want: object) -> None:
        nonlocal failures
        ok = got == want
        failures += not ok
        print(f"{'✓' if ok else '✗'} {name}" + ("" if ok else f": got {got!r}, want {want!r}"))

    def at(clock: str) -> str:
        return f"2026-12-27T{clock}Z"

    def run(rid: int, head: str, created: str, status: str = "in_progress") -> dict:
        return {"id": rid, "head_sha": head, "status": status, "created_at": at(created), "html_url": f"u/{rid}"}

    def jobs(gate: str, target: str | None, publishes: str | None = "in_progress", promote: str | None = None,
             gate_ends: str = "success") -> list[dict]:
        out = [{"name": overtaken.GATE, "status": "completed" if publishes or gate_ends != "success" else "in_progress",
                "conclusion": gate_ends if publishes or gate_ends != "success" else None, "started_at": at(gate)}]
        if publishes:
            name = overtaken.PUBLISHES + (f" (for {target})" if target else "")
            out.append({"name": name, "status": "completed" if publishes == "skipped" else publishes,
                        "conclusion": "skipped" if publishes == "skipped" else None, "started_at": at(gate)})
        if promote:
            out.append({"name": PROMOTES, "status": "completed", "conclusion": promote, "started_at": at(gate)})
        return out

    def ask(sha: str, me: int, clock: str, others: list[tuple[dict, list[dict]]],
            later: tuple[str, ...] = ()) -> tuple[int | None, int | None]:
        by_id = {r["id"]: j for r, j in others}
        defer, live = answer(sha, me, [r for r, _ in others] + [run(me, sha, clock)], lambda r: by_id[r["id"]],
                             lambda target, _: target in later, epoch(at(clock)))
        return defer and defer.run_id, live and live.run_id

    a723 = "9a723ed1a843f7016686e4ea1d666e1e8a56be14"
    aedd = "7aeddb3f3dba7d583c9c159b7ed6d321a55721c6"
    tip = "05b78c6b34760e905330a656c2fa07c7df1bc38c"
    f81d = "f81de5aae" + "0" * 31

    # The two alarms of 2026-12-27, from the API: ids, heads, gate starts, and the moment each was raised.
    first = (run(52161974686, tip, "19:46:40"), jobs("19:46:59", a723[:7]))
    check("#10377: 17196 stands down for 17194, which is building the same commit under another head",
          ask(a723, 52162948177, "20:03:39", [first]), (52161974686, 52161974686))
    check("...and so did 17193 before it, whose hand-over created 17196",
          ask(a723, 52160076743, "19:54:45", [first]), (52161974686, 52161974686))
    check("#10372: 17184 sees 17186, the NEWER run that is building the same commit",
          ask(aedd, 52152924556, "19:06:11", [(run(52154811406, f81d, "18:47:28"), jobs("18:47:49", aedd[:7]))]),
          (52154811406, 52154811406))

    # A real gap: nobody is on it, so the caller publishes and raises the alarm.
    gap = (None, None)
    check("nothing else is running: a gap", ask(a723, 9, "20:00:00", []), gap)
    check("the run that had it is over (failed or cancelled): a gap",
          ask(a723, 9, "20:00:00", [(run(5, tip, "19:40:00", "completed"), jobs("19:41:00", a723[:7]))]), gap)
    check("its promotion failed, while the run itself is still going: a gap",
          ask(a723, 9, "20:00:00", [(run(5, tip, "19:40:00"), jobs("19:41:00", a723[:7], promote="failure"))]), gap)
    check("...or was skipped, because an image build failed: a gap",
          ask(a723, 9, "20:00:00", [(run(5, tip, "19:40:00"), jobs("19:41:00", a723[:7], promote="skipped"))]), gap)
    check("...but one that has promoted and is still baking is not",
          ask(a723, 9, "20:00:00", [(run(5, tip, "19:40:00"), jobs("19:41:00", a723[:7], promote="success"))]), (5, 5))
    check("its gate declined: a gap, even on this very head",
          ask(a723, 9, "20:00:00", [(run(5, a723, "19:40:00"), jobs("19:41:00", None, "skipped"))]), gap)
    check("its gate failed: a gap",
          ask(a723, 9, "20:00:00", [(run(5, a723, "19:40:00"), jobs("19:41:00", None, None, gate_ends="failure"))]), gap)
    check("it publishes a commit without this one: a gap, although its head IS this commit",
          ask(a723, 9, "20:00:00", [(run(5, a723, "19:40:00"), jobs("19:41:00", "3153e9e"))]), gap)
    check("it publishes a later state that contains this commit: not a gap",
          ask(a723, 9, "20:00:00", [(run(5, tip, "19:40:00"), jobs("19:41:00", "05b78c6"))], later=("05b78c6",)), (5, 5))

    # The bound.
    for clock, want in (("20:00:00", (5, 5)), ("20:00:01", gap)):
        check(f"a gate that started 18:00:00 is waited for until 20:00:00 and not after (asked {clock})",
              ask(a723, 9, clock, [(run(5, tip, "17:59:00"), jobs("18:00:00", a723[:7]))]), want)
        check(f"...and so is a run that only waits, counted from its creation (asked {clock})",
              ask(a723, 9, clock, [(run(5, a723, "18:00:00", "pending"), [])]), want)
    check("a long wait before the gate does not count against the publication",
          ask(a723, 9, "20:00:00", [(run(5, tip, "17:00:00"), jobs("19:41:00", a723[:7]))]), (5, 5))

    # Runs that have not decided: no commit is known, so only their head speaks, and only the older one is
    # deferred to.
    for state, listed in (("waiting", []), ("deciding", jobs("19:59:00", None, None)), ("publishing, no commit named", jobs("19:50:00", None))):
        check(f"an OLDER run {state} on this head: stand down",
              ask(a723, 9, "20:00:00", [(run(5, a723, "19:40:00"), listed)]), (5, 5))
        check(f"a NEWER run {state} on this head: publish, and raise no alarm",
              ask(a723, 9, "20:00:00", [(run(12, a723, "19:40:00"), listed)]), (None, 12))
        check(f"a run {state} on another head says nothing about this commit",
              ask(a723, 9, "20:00:00", [(run(5, tip, "19:40:00"), listed)]), gap)
    check("a run that publishes is named before an older one that only may",
          ask(a723, 9, "20:00:00", [(run(5, a723, "19:40:00", "pending"), []), first]), (52161974686, 52161974686))

    deciding = {rid: (run(rid, a723, "19:40:00"), jobs("19:59:00", None, None)) for rid in (1, 2)}
    check("two runs deciding on one commit at once: the older publishes, the newer stands down",
          [ask(a723, me, "20:00:00", [deciding[3 - me]])[0] for me in (1, 2)], [None, 1])

    old = [run(1, tip, "10:00:00", "completed")]
    check("the listing is read back past the bound, and no further",
          [r["id"] for r in unfinished(lambda p: {1: [run(3, tip, "19:59:00"), run(2, tip, "19:00:00", "completed")], 2: old}[p],
                                       epoch(at("20:00:00")))], [3])
    try:
        unfinished(lambda p: [run(3, tip, "19:59:00")], epoch(at("20:00:00")))
        refused = False
    except ValueError:
        refused = True
    check("a listing that never reaches back to the bound is refused, not read as empty", refused, True)

    with open(os.path.join(HERE, "..", "workflows", overtaken.WORKFLOW), encoding="utf-8") as fh:
        text = fh.read()
    check("main-cd.yml names the commit in the job that starts a publication",
          text.count(f'    name: "{overtaken.PUBLISHES} (for ${{{{ needs.gate.outputs.short_sha }}}})"\n'), 1)
    check("...and has the promotion job this reads", text.count(f'    name: "{PROMOTES}"\n'), 1)
    check("no step asks for a delivery run by head_sha any more",
          [line.strip() for line in text.splitlines() if "actions/runs?head_sha=" in line and not line.strip().startswith("#")], [])
    print(f"\n{'✗' if failures else '✓'} {failures} self-test failure(s)")
    return 1 if failures else 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--sha")
    ap.add_argument("--run-id", type=int)
    ap.add_argument("--line")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if not args.sha or len(args.sha) != 40 or not args.run_id or not args.line:
        ap.error("--sha (all 40 characters), --run-id and --line are required")
    repo = os.environ["GITHUB_REPOSITORY"]
    page_of, jobs_of = overtaken.live(repo, args.line)

    def contains(target: str, sha: str) -> bool:
        return ghrest.gh_json(f"repos/{repo}/compare/{sha}...{target}")["status"] in ("ahead", "identical")

    now = datetime.datetime.now(datetime.timezone.utc).timestamp()
    try:
        defer, live = answer(args.sha, args.run_id, unfinished(page_of, now), jobs_of, contains, now, print)
    except Exception as error:  # noqa: BLE001 - whatever was unreadable, the caller must not take it for an answer
        print(f"the delivery runs of {args.line} could not be read: {error}", file=sys.stderr)
        return 1
    print(f"defer_to={defer or ''}")
    print(f"live={live or ''}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
