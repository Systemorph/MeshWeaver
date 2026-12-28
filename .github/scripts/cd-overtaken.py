#!/usr/bin/env python3
"""Did a HIGHER-numbered delivery run choose its commit before this one did?

    python3 .github/scripts/cd-overtaken.py --run-number N --run-id ID --line main [--renumbered K]
    python3 .github/scripts/cd-overtaken.py --self-test

WHY (MeshWeaver#9936)
---------------------
A platform set's number is the number of the main-cd run that built it. GitHub gives a run that
number when the run is CREATED; the commit is chosen later, when the run's `gate` job starts. The
push, reconcile and rebuild lanes queue separately, so a run can wait behind its own lane while a
run created after it, in another lane, starts first. The waiting run then picks a NEWER commit and
publishes it under the LOWER number.

Measured on 2026-12-22 (UTC): run 16524 was created 13:20:08 and its gate started 13:34:43. Runs
16525 (gate 13:25:07) and 16527 (gate 13:31:55) had already taken older commits. Every consumer takes
the highest number, so nobody took 16524's commit until 16532 was published.

THE RULE
--------
A run may publish under its number only while no higher-numbered run that is publishing chose its
commit first. An overtaken run publishes nothing: `delivery-verdict` dispatches a fresh run, which
gets a number above all of them and resolves the newest green commit itself. A run never waits for
another run's success, and the highest-numbered run is never overtaken, so somebody always publishes.

"Is publishing" is read from the first job that needs the gate's decision (PUBLISHES): absent means
GitHub has not settled it yet and counts as publishing; `skipped` means that run declined to publish.

BOUNDED: `--renumbered K` is how often this delivery already changed its number. At MAX_RENUMBERED it
publishes anyway and says so: a number out of order is repaired by the next set, a delivery that
never happens is not. An API failure also publishes, with a warning, as before this check existed.

OUTPUT: one reason line, then `overtaken_by=<run number>` (empty when it may publish).
"""
from __future__ import annotations

import argparse
import itertools
import os
import sys
from typing import Callable

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import ghrest  # noqa: E402

WORKFLOW = "main-cd.yml"
# Job names in main-cd.yml. The self-test reads the workflow and fails when either is renamed. The second
# ends in the commit it publishes, ` (for <short sha>)`, which `cd-live-publisher.py` reads.
GATE = "Resolve the target commit and decide whether to publish"
PUBLISHES = "Ensure the portal-ai base this tree describes"
MAX_RENUMBERED = 3
PAGES = 3


def job(jobs: list[dict], name: str) -> dict | None:
    return next((j for j in jobs if str(j.get("name", "")).startswith(name)), None)


def chose_first(own_gate_start: str, jobs: list[dict]) -> bool:
    """Whether the run with `jobs` is publishing and its gate started before `own_gate_start`."""
    gate = job(jobs, GATE)
    if gate is None or not gate.get("started_at") or gate.get("status") == "queued":
        return False                                   # it has not chosen a commit
    if gate["started_at"] >= own_gate_start:           # ISO-8601 UTC, one format: text order is time order
        return False
    if gate.get("status") == "completed" and gate.get("conclusion") != "success":
        return False                                   # its gate died, so it publishes nothing
    decided = job(jobs, PUBLISHES)
    return decided is None or decided.get("conclusion") != "skipped"


def overtaken_by(number: int, own_jobs: list[dict], page_of: Callable[[int], list[dict]],
                 jobs_of: Callable[[dict], list[dict]]) -> int | None:
    """The newest higher-numbered run that chose its commit first, or None. Pure."""
    own = job(own_jobs, GATE)
    if own is None or not own.get("started_at"):
        raise ValueError("this run's own gate job is not in its job list")
    for page in range(1, PAGES + 1):
        runs = page_of(page)
        for run in runs:                               # newest first
            if int(run["run_number"]) <= number:
                return None
            if chose_first(own["started_at"], jobs_of(run)):
                return int(run["run_number"])
        if not runs:
            return None
    raise ValueError(f"more than {PAGES} pages of runs are newer than {number}")


def answer(number: int, by: int | None, times: int) -> tuple[int | None, str]:
    """(who overtakes this delivery, the reason line) after the bound. Pure."""
    if by is None:
        return None, f"no higher-numbered run chose its commit before {number}"
    if times >= MAX_RENUMBERED:
        return None, (f"::warning::run {by} chose its commit before {number}, but this delivery already changed its "
                      f"number {times} times; publishing out of order, the next set repairs it")
    return by, f"run {by} chose its commit before {number} did, so {number} would put newer code under a lower number"


def live(repo: str, line: str) -> tuple[Callable[[int], list[dict]], Callable[[dict], list[dict]]]:
    def page_of(page: int) -> list[dict]:
        return ghrest.gh_json(f"repos/{repo}/actions/workflows/{WORKFLOW}/runs?branch={line}&per_page=100&page={page}")["workflow_runs"]

    def jobs_of(run: dict) -> list[dict]:
        return ghrest.gh_json(f"repos/{repo}/actions/runs/{run['id']}/jobs?per_page=100")["jobs"]
    return page_of, jobs_of


def self_test() -> int:
    failures = 0

    def check(name: str, got: object, want: object) -> None:
        nonlocal failures
        ok = got == want
        failures += not ok
        print(f"{'✓' if ok else '✗'} {name}" + ("" if ok else f": got {got!r}, want {want!r}"))

    def jobs(start: str, publishes: str | None = "success", status: str = "completed",
             conclusion: str | None = "success") -> list[dict]:
        out = [{"name": GATE, "status": status, "conclusion": conclusion, "started_at": f"2026-12-22T{start}Z"}]
        if publishes is not None:
            out.append({"name": PUBLISHES, "status": "completed", "conclusion": publishes})
        return out

    def ask(number: int, own: str, others: dict[int, list[dict]], older: int = 1) -> int | None:
        runs = [{"run_number": n, "id": n} for n in sorted(others, reverse=True)]
        runs += [{"run_number": number - i, "id": number - i} for i in range(older + 1)]
        return overtaken_by(number, jobs(own, None, "in_progress", None),
                            lambda page: runs if page == 1 else [], lambda run: others[run["id"]])

    measured = {16525: jobs("13:25:07"), 16526: [], 16527: jobs("13:31:55")}
    check("the measured case: 16524 is overtaken", ask(16524, "13:34:43", measured), 16527)
    check("...16525, which started first, is not", ask(16525, "13:25:07", {16526: [], 16527: jobs("13:31:55")}), None)
    check("...and the highest number never is", ask(16527, "13:31:55", {}), None)
    check("only one of the two publishes: still overtaken",
          ask(16524, "13:34:43", {**measured, 16527: jobs("13:31:55", "skipped")}), 16525)
    check("a higher run that declined to publish overtakes nobody",
          ask(10, "13:34:43", {11: jobs("13:31:55", "skipped")}), None)
    check("a higher run that chose its commit later overtakes nobody", ask(10, "13:34:43", {11: jobs("13:36:00")}), None)
    check("a queued run that has no jobs overtakes nobody", ask(10, "13:34:43", {11: []}), None)
    check("a gate still deciding counts, when it started first",
          ask(10, "13:34:43", {11: jobs("13:33:00", None, "in_progress", None)}), 11)
    check("a gate that just finished, publication not settled yet, counts",
          ask(10, "13:34:43", {11: jobs("13:33:00", None)}), 11)
    check("a gate that failed publishes nothing",
          ask(10, "13:34:43", {11: jobs("13:33:00", None, "completed", "failure")}), None)
    check("a publication that failed later still counts: it may have written tags",
          ask(10, "13:34:43", {11: jobs("13:33:00") + [{"name": "x", "conclusion": "failure"}]}), 11)

    # The bound: a delivery that is overtaken every single time changes its number MAX_RENUMBERED times
    # and then publishes, saying so.
    outcomes = [answer(10, 11, times) for times in range(MAX_RENUMBERED + 2)]
    check("a delivery overtaken every time gives way three times, then publishes",
          [by for by, _ in outcomes], [11, 11, 11, None, None])
    check("...and publishing at the bound is a visible warning, not silence",
          [text.startswith("::warning::") for _, text in outcomes], [False, False, False, True, True])

    # A busy main: five deliveries that all want to publish, their gates starting in every possible order.
    # Whatever the order, the highest number publishes, and the published numbers follow the commits.
    silent, unordered = [], []
    for order in itertools.permutations(range(1, 6)):
        seen: dict[int, list[dict]] = {}
        published = []
        for minute, number in enumerate(order):
            start = f"13:{minute:02d}:00"
            by = overtaken_by(number, jobs(start, None, "in_progress", None),
                              lambda page: [{"run_number": n, "id": n} for n in range(5, 0, -1)],
                              lambda run: seen.get(run["id"], []))
            seen[number] = jobs(start, "skipped" if by else "success")
            published += [] if by else [number]
        silent += [] if 5 in published else [order]
        unordered += [] if published == sorted(published) else [order]
    check("a busy main always publishes: the highest number is never held back", silent, [])
    check("...and published numbers always follow the order the commits were chosen in", unordered, [])

    def refused(own: list[dict], page_of: Callable[[int], list[dict]]) -> bool:
        try:
            overtaken_by(10, own, page_of, lambda run: [])
        except ValueError:
            return True
        return False
    check("without its own gate start it refuses to answer", refused([], lambda page: []), True)
    check("a listing that never reaches this run is refused, not read as clear",
          refused(jobs("13:34:43"), lambda page: [{"run_number": 99, "id": 99}]), True)

    here = os.path.dirname(os.path.abspath(__file__))
    with open(os.path.join(here, "..", "workflows", WORKFLOW), encoding="utf-8") as fh:
        text = fh.read()
    for name in (GATE, PUBLISHES):
        check(f"main-cd.yml has one job named {name!r}", text.count(f'\n    name: "{name}'), 1)
    at = text.find(f'    name: "{PUBLISHES}')
    check("...and the second one runs exactly when the gate publishes",
          "needs: gate\n    if: needs.gate.outputs.publish == 'true'\n" in text[at:at + 250], True)
    check("...and is found with the commit it publishes in its name",
          ask(10, "13:34:43", {11: [*jobs("13:31:55", None), {"name": f"{PUBLISHES} (for 9a723ed)", "conclusion": "skipped"}]}), None)
    print(f"\n{'✗' if failures else '✓'} {failures} self-test failure(s)")
    return 1 if failures else 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--run-number", type=int)
    ap.add_argument("--run-id")
    ap.add_argument("--line")
    ap.add_argument("--renumbered", default="0")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if not args.run_number or not args.run_id or not args.line:
        ap.error("--run-number, --run-id and --line are required")
    page_of, jobs_of = live(os.environ["GITHUB_REPOSITORY"], args.line)
    try:
        by = overtaken_by(args.run_number, jobs_of({"id": args.run_id}), page_of, jobs_of)
        times = int(args.renumbered or 0)
    except Exception as error:  # any unreadable answer publishes, as before this check existed
        print(f"::warning::could not tell whether a higher-numbered run chose its commit first ({error}); publishing under {args.run_number}")
        by, times = None, 0
    by, reason = answer(args.run_number, by, times)
    print(reason)
    print(f"overtaken_by={by or ''}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
