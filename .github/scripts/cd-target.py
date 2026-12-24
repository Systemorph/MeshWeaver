#!/usr/bin/env python3
"""Which commit does a reconcile deliver? The newest state its line REALLY had that CI vouched for.

    python3 .github/scripts/cd-target.py --line main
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

An unreadable commit or check is an ERROR (exit 1), never "not green": the answer decides what ships.

OUTPUT: reason lines, then `sha=`, `tip=`, `held_minutes=`.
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
    ap.add_argument("--line")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if not args.line:
        ap.error("--line is required")
    repo = os.environ["GITHUB_REPOSITORY"]
    # `check_name=` filters SERVER-side: a commit of this repository carries hundreds of check runs, and
    # an unfiltered page of 100 answered "absent" for a green one (#4526).
    name = CHECK.replace(" ", "%20")
    try:
        tip = ghrest.gh_json(f"repos/{repo}/commits/{args.line}")["sha"]
        choice = choose(tip, lambda s: read_commit(ghrest.gh_json(f"repos/{repo}/commits/{s}")),
                        lambda s: latest_check(ghrest.gh_json(f"repos/{repo}/commits/{s}/check-runs?per_page=100&check_name={name}")),
                        time.time(), print)
    except Exception as error:  # noqa: BLE001 - whatever failed, there is no answer to give
        print(f"::error::could not read {args.line}'s own states and their required check ({error}); refusing to guess what to deliver")
        return 1
    print("\n".join(explain(choice, args.line)))
    print(f"sha={choice.sha}\ntip={choice.tip}\nheld_minutes={choice.held_minutes}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
