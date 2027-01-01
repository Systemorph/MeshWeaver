#!/usr/bin/env python3
"""Which commit does a reconcile deliver? The newest state its line REALLY had that CI vouched for.

    python3 .github/scripts/cd-target.py --line main
    python3 .github/scripts/cd-target.py --check SHA      # only that commit's required check
    python3 .github/scripts/cd-target.py --self-test

WHY (MeshWeaver#10114)
----------------------
`commits?sha=main` lists every commit REACHABLE from main, so right after a merge it offers the merged
branch's own head, whose pull request run is green, before the previous state of main. That tree was
never main and can lack commits main already had. Measured 2026-12-22 21:05Z to 12-24 21:20Z: 13 of the
55 sets the reconcile built came from such a commit, and twice the next higher-numbered set lacked the
change of the one before it (4.0.16659 then 16663, 4.0.16748 then 16751).

THE RULE
--------
Start at the line's tip and follow FIRST parents only: each of those commits is a state the line had.
Take the first whose required check is completed/success. The walk is bounded at WINDOW commits. When
none is green the answer is the tip itself, which the gate then declines: deliver later, never something
the line never was.

HELD: `held_minutes` is how long the OLDEST commit passed over has been waiting (0 when the tip is
green). At HELD_AFTER minutes it is a warning here, and `delivery-verdict` turns a run red that
published nothing. A check needs about 15 minutes, so two hours without one is a standstill, not a queue.

WHERE THE CHECK IS READ (MeshWeaver#10511)
------------------------------------------
From the Build-and-Test runs of that commit, each asked through its own check suite. Never from
`commits/<sha>/check-runs`: that listing covers only the 1,000 most recent check suites of a commit (GitHub
documents the limit and does not say when it bites). Every scheduled run adds a suite to the line's tip,
about 26 an hour here, so on a tip that stays the tip for some 38 hours the green check drops out and reads
as "never ran". Measured 2027-01-01: 1,248 suites on the tip, its check green for 43 hours, listing empty.

An unreadable or incomplete answer is an ERROR (exit 1), never "not green" and never green: the answer
decides what ships. A commit with no Build-and-Test run, or whose run has no such job yet, is `absent`.

OUTPUT: reason lines, then `sha=`, `tip=`, `held_minutes=`; with `--check`, `status=` and `conclusion=`.
"""
from __future__ import annotations

import argparse
import datetime
import os
import sys
import time
from typing import Callable, NamedTuple

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import ghrest  # noqa: E402

CHECK = "Consolidate test results"
WORKFLOW = "dotnet-test.yml"                 # the workflow whose job CHECK is
WINDOW = 40
HELD_AFTER = 120


class Commit(NamedTuple):
    sha: str
    first_parent: str | None
    epoch: float


class Choice(NamedTuple):
    sha: str
    tip: str
    green: bool
    passed_over: list[str]
    held_minutes: int


def choose(tip: str, commit_of: Callable[[str], Commit], check_of: Callable[[str], tuple[str, str]],
           now: float, say: Callable[[str], None] = lambda _: None) -> Choice:
    """The newest first-parent commit with a green check, or the tip when WINDOW holds none. Pure."""
    passed: list[Commit] = []
    at: str | None = tip
    while at and len(passed) < WINDOW:
        commit = commit_of(at)
        status, conclusion = check_of(commit.sha)
        say(f"  candidate {commit.sha[:7]} → {status}/{conclusion}")
        if (status, conclusion) == ("completed", "success"):
            return Choice(commit.sha, tip, True, [c.sha for c in passed], held(passed, now))
        passed.append(commit)
        at = commit.first_parent
    return Choice(tip, tip, False, [c.sha for c in passed], held(passed, now))


def held(passed: list[Commit], now: float) -> int:
    return max(0, int((now - passed[-1].epoch) // 60)) if passed else 0


def explain(choice: Choice, line: str) -> list[str]:
    n = len(choice.passed_over)
    if not n:
        return [f"{line}'s tip {choice.tip[:7]} has a green required check"]
    if choice.green:
        text = (f"{line}'s tip {choice.tip[:7]} has no green required check yet; targeting {choice.sha[:7]}, the newest "
                f"state of {line} CI has vouched for ({n} newer, the oldest waiting {choice.held_minutes} min)")
    else:
        text = (f"none of the newest {n} states of {line} has a green required check (the oldest has waited "
                f"{choice.held_minutes} min), so there is nothing to deliver; no branch head is delivered instead")
    level = "warning title=Delivery is held" if choice.held_minutes >= HELD_AFTER else "notice"
    return [f"::{level}::{text}"]


def latest_check(payload: dict) -> tuple[str, str]:
    runs = sorted((r for r in payload["check_runs"] if r.get("name") == CHECK), key=lambda r: r.get("started_at") or "")
    last = runs[-1] if runs else {}
    return last.get("status") or "absent", last.get("conclusion") or "none"


def whole(payload: dict, key: str) -> list[dict]:
    """The items of a listing that holds all of them; a page that holds fewer is not an answer."""
    items = payload[key]
    if len(items) < payload["total_count"]:
        raise ValueError(f"the listing holds {len(items)} of {payload['total_count']} {key}")
    return items


def required_check(repo: str, sha: str, read: Callable[[str], dict]) -> tuple[str, str]:
    """(status, conclusion) of the newest CHECK that a WORKFLOW run of `sha` produced."""
    found: list[dict] = []
    for run in whole(read(f"repos/{repo}/actions/workflows/{WORKFLOW}/runs?head_sha={sha}&per_page=100"), "workflow_runs"):
        suite = f"repos/{repo}/check-suites/{run['check_suite_id']}/check-runs"
        found += whole(read(f"{suite}?per_page=100&check_name={CHECK.replace(' ', '%20')}"), "check_runs")
    return latest_check({"check_runs": found})


def target(repo: str, line: str, read: Callable[[str], dict], now: float,
           say: Callable[[str], None] = lambda _: None) -> Choice:
    return choose(read(f"repos/{repo}/commits/{line}")["sha"], lambda s: read_commit(read(f"repos/{repo}/commits/{s}")),
                  lambda s: required_check(repo, s, read), now, say)


def read_commit(payload: dict) -> Commit:
    stamp = datetime.datetime.fromisoformat(payload["commit"]["committer"]["date"].replace("Z", "+00:00"))
    parents = payload["parents"]
    return Commit(payload["sha"], parents[0]["sha"] if parents else None, stamp.timestamp())


def self_test() -> int:
    failures = 0

    def check(name: str, got: object, want: object) -> None:
        nonlocal failures
        ok = got == want
        failures += not ok
        print(f"{'✓' if ok else '✗'} {name}" + ("" if ok else f": got {got!r}, want {want!r}"))

    ok, pending, red = ("completed", "success"), ("in_progress", "none"), ("completed", "failure")

    def ask(tip: str, graph: dict[str, tuple[list[str], int]], checks: dict[str, tuple[str, str]], now: int = 0) -> Choice:
        def commit_of(sha: str) -> Commit:
            parents, minute = graph[sha]
            return read_commit({"sha": sha, "parents": [{"sha": p} for p in parents], "commit": {"committer": {
                "date": datetime.datetime.fromtimestamp(minute * 60, datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")}}})
        return choose(tip, commit_of, lambda s: checks.get(s, ("absent", "none")), now * 60)

    # The measured shape: main e4e19a3 <- merge cd6303a -> branch head bef7788, which is green and is
    # listed before e4e19a3 because it is newer.
    graph = {"cd6303a": (["e4e19a3", "bef7788"], 100), "e4e19a3": (["d00d000"], 90),
             "bef7788": (["d00d000"], 95), "d00d000": ([], 10)}
    got = ask("cd6303a", graph, {"cd6303a": pending, "bef7788": ok, "e4e19a3": ok}, 101)
    check("right after a merge the previous state of main is chosen, never the branch head", got.sha, "e4e19a3")
    check("...and one minute of waiting is not a standstill", got.held_minutes, 1)
    got = ask("cd6303a", graph, {"cd6303a": ok, "bef7788": ok, "e4e19a3": ok}, 900)
    check("a green tip is chosen, and nothing is held", (got.sha, got.held_minutes, got.passed_over), ("cd6303a", 0, []))
    got = ask("cd6303a", graph, {"cd6303a": red, "bef7788": ok}, 300)
    check("only a branch head is green: the tip is the answer (declined by the gate), not the branch head",
          (got.sha, got.green), ("cd6303a", False))
    check("...held since the oldest state passed over", got.held_minutes, 290)
    text = explain(got, "main")[0]
    check("...said as a warning that names the reason", text.startswith("::warning") and "nothing to deliver" in text, True)
    check("a short wait is a notice", explain(ask("cd6303a", graph, {"e4e19a3": ok}, 101), "main")[0].startswith("::notice::"), True)
    chain = {f"c{i}": ([f"c{i - 1}"] if i else [], i) for i in range(100)}
    got = ask("c99", chain, {"c0": ok}, 200)
    check("the walk is bounded, and past the bound it answers the tip", (got.sha, len(got.passed_over)), ("c99", WINDOW))
    check("the root commit ends the walk", ask("c3", chain, {}, 4).passed_over, ["c3", "c2", "c1", "c0"])
    runs = [{"name": CHECK, "status": "completed", "conclusion": "failure", "started_at": "2026-12-24T10:00:00Z"},
            {"name": CHECK, "status": "completed", "conclusion": "success", "started_at": "2026-12-24T11:00:00Z"},
            {"name": "other", "status": "completed", "conclusion": "failure", "started_at": "2026-12-24T12:00:00Z"}]
    check("the latest run of the required check counts, and no other check", latest_check({"check_runs": runs}), ok)
    check("no such check is absent, not green", latest_check({"check_runs": runs[2:]}), ("absent", "none"))

    # #10511: GitHub as it answered for the quiet tip. Its check is green, and the commit's own listing of
    # check runs no longer holds it. `suites` is the check runs of each Build-and-Test run of the tip.
    def github(suites: list[list[dict]], runs_total: int | None = None, checks_total: int | None = None) -> Callable[[str], dict]:
        def read(path: str) -> dict:
            path = path.removeprefix("repos/o/r/")
            if path.startswith("commits/") and "/check-runs" in path:
                return {"total_count": 0, "check_runs": []}
            if path.startswith("commits/"):
                return {"sha": "4a10d8e", "parents": [], "commit": {"committer": {"date": "2026-12-30T22:50:17Z"}}}
            if path.startswith(f"actions/workflows/{WORKFLOW}/runs?head_sha=4a10d8e&"):
                return {"total_count": len(suites) if runs_total is None else runs_total,
                        "workflow_runs": [{"check_suite_id": i} for i in range(len(suites))]}
            if path.startswith("check-suites/"):
                listed = suites[int(path.split("/")[1])]
                return {"total_count": len(listed) if checks_total is None else checks_total, "check_runs": listed}
            raise AssertionError(f"unexpected read {path}")
        return read

    def refused(read: Callable[[str], dict]) -> str:
        try:
            return f"answered {required_check('o/r', '4a10d8e', read)}"
        except ValueError:
            return "refused"

    failed, passed = runs[:1], runs[1:2]
    late = datetime.datetime(2027, 1, 1, 18, 0, tzinfo=datetime.timezone.utc).timestamp()
    got = target("o/r", "main", github([passed]), late)
    check("a tip that was quiet for 43 hours is still green, and nothing is held", (got.sha, got.green, got.held_minutes), ("4a10d8e", True, 0))
    got = target("o/r", "main", github([failed]), late)
    check("...a red one is still held", (got.green, got.held_minutes), (False, 2589))
    for name, suites, want in (("the newest check decides across runs: red, then green", [failed, passed], ok),
                               ("...whichever run is listed first", [passed, failed], ok),
                               ("a later red beats an earlier green", [passed, [dict(runs[0], started_at="2026-12-24T12:00:00Z")]], red),
                               ("no Build-and-Test run at all is absent, not green", [], ("absent", "none")),
                               ("a run without that job yet is absent, not green", [runs[2:], []], ("absent", "none"))):
        check(name, required_check("o/r", "4a10d8e", github(suites)), want)
    check("an incomplete list of runs is refused, although it shows a green check", refused(github([passed], runs_total=101)), "refused")
    check("an incomplete list of checks is refused, although it shows a green check", refused(github([passed], checks_total=2)), "refused")

    def broken(_: str) -> tuple[str, str]:
        raise OSError("503")
    try:
        choose("c3", lambda s: Commit(s, None, 0), broken, 0)
        check("an unreadable check is an error", "answered", "raised")
    except OSError:
        check("an unreadable check is an error", "raised", "raised")
    print(f"\n{'✗' if failures else '✓'} {failures} self-test failure(s)")
    return 1 if failures else 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    what = ap.add_mutually_exclusive_group()
    what.add_argument("--line")
    what.add_argument("--check", metavar="SHA")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if not (args.line or args.check):
        ap.error("--line or --check is required")
    repo = os.environ["GITHUB_REPOSITORY"]
    if args.check:
        try:
            status, conclusion = required_check(repo, args.check, ghrest.gh_json)
        except Exception as error:  # noqa: BLE001 - whatever failed, there is no answer to give
            print(f"could not read the required check '{CHECK}' of {args.check} ({error})")
            return 1
        print(f"status={status}\nconclusion={conclusion}")
        return 0
    try:
        choice = target(repo, args.line, ghrest.gh_json, time.time(), print)
    except Exception as error:  # noqa: BLE001 - whatever failed, there is no answer to give
        print(f"::error::could not read {args.line}'s own states and their required check ({error}); refusing to guess what to deliver")
        return 1
    print("\n".join(explain(choice, args.line)))
    print(f"sha={choice.sha}\ntip={choice.tip}\nheld_minutes={choice.held_minutes}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
