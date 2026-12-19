#!/usr/bin/env python3
"""check-timeout-reported.py — a job killed at its own `timeout-minutes` is a RED that reaches a person.

(The name on this first line is load-bearing: node-repo-validate.yml fetches this file at the lane's
scripts ref and refuses a body whose first 400 bytes do not name it.)

WHY (MeshWeaver#8994)
---------------------
Every CI job in the fleet is hard-cut at 45 minutes (check-workflow-timeouts.py), and a job cut at its
`timeout-minutes` ends with conclusion `cancelled` — never `failure`. Two places then turned that red
into silence on `main`:

  1. THE LEDGER REPORTER. A `ci-failure` job calling `node-repo-ci-failure.yml` gated on `failure()`
     alone never fires, because nothing FAILED; and `ci-green`'s `success()` is false too. Red in an
     empty room. Core's lane header carries the fixed template since #8633 (fire also on
     `!cancelled() && contains(needs.*.result, 'cancelled')`, the success half on the complement);
     measured 2026-12-17, four of the five satellites still called it with the bare `failure()`.

  2. THE VERDICT / SKIP-DETECTION JOB (`gates-executed`, `mesh-gate`, …). It runs under `always()`, reads
     every gate's result, and exited 0 on ANY `cancelled` result ("the run was cancelled — the skips
     behind it are the cancellation"). A step with the implicit `success()` does not even run on a run
     that IS cancelled, so in practice that branch fired only when the run was NOT cancelled — exactly
     on a timeout — and the verdict job turned the one red into a green. Because `failure()` is
     transitive, a verdict job that reds is also what makes a timeout BEHIND it (a gate the reporter
     does not name directly) reach the ledger at all.

WHAT TELLS THE TWO APART — MEASURED, NOT ASSUMED (2026-12-17, scratch probes on MeshWeaver.Plugins, runs
50086877897 / 50086887541 / 50087568098 / 50087575968 / 50087583012):

  * JOB-LEVEL `cancelled()` does. A job `if: !cancelled() && contains(needs.*.result, 'cancelled')`
    RAN after a need was cut at `timeout-minutes: 1`, and was NOT run when the run was cancelled through
    the API. A companion job `if: cancelled()` is the mirror: `skipped` on the timeout, `success` on
    the cancelled run.
  * `job.status` does NOT. Inside an `always()` verdict job it read `success` in BOTH runs, and its
    implicit-success() step ran in both — so neither a step's status nor `job.status` can excuse a
    cancelled need.
  * `${{ cancelled() }}` outside an `if:` is a workflow error: the run failed with zero jobs.
  * The RUN's conclusion is `cancelled` in both cases, so it tells nothing apart either.

So a verdict job learns "the run was cancelled" from a companion job — `run-cancelled: {needs: <the
verdict's needs>, if: cancelled()}` — whose result it reads: `success` means the run was cancelled.

THE RULES (over every workflow under `.github/workflows/`)
----------------------------------------------------------
  A. A job calling `node-repo-ci-failure.yml` with `outcome: failure` FIRES on a run on `main` where ONE
     direct need is `cancelled`, the others `success`, and the run is not cancelled. Its `outcome: success`
     twin stays SILENT whenever a direct need is `cancelled`. (Whether a reporter ALSO fires on a run
     cancelled as a whole is its own design — the template guards its clause with `!cancelled()` so a
     superseded run stays silent; a scheduled lane under `always()` may report one. Not judged here.) Evaluated over every value of any free identifier (`needs.<n>.outputs.*`, `vars.*`,
     `github.event.*`) drawn from the literals the expression compares it with, on every event the
     workflow's own `on:` admits that can carry a red main (`main_events()`: `push`, `schedule`,
     `workflow_dispatch`, `repository_dispatch`, `workflow_call`).

  B. A step that ends a verdict early with success on a `cancelled` result (`exit 0` / `sys.exit(0)`
     within four lines of a line that TESTS for `cancelled`) must read, in its `env:`, the result — or
     an output, which is empty exactly when the companion was skipped (#9315) — of a
     job of the same workflow whose `if:` REQUIRES `cancelled()` (alone, or `&&`-narrowed) — and that job must be one of its
     job's direct needs. `job.status` does not count (measured above).

USAGE
-----
  check-timeout-reported.py [--root DIR]     gate the tree at DIR (default: cwd)
  check-timeout-reported.py --self-test      prove the gate fires (the pre-fix shapes) and stays silent

Exit 1 on any violation, each an `::error` annotation naming the file and the job. Prints the
denominator: workflows read, ledger calls checked, verdict steps checked.
"""
from __future__ import annotations

import argparse
import itertools
import re
import sys
import tempfile
from pathlib import Path

try:
    import yaml
except ImportError:  # pragma: no cover - the CI step installs PyYAML; locally `pip install pyyaml`
    print("::error::check-timeout-reported.py needs PyYAML (pip install pyyaml)")
    sys.exit(2)

LEDGER_LANE = re.compile(r"(?:^|/)node-repo-ci-failure\.ya?ml(?:@.*)?$")
STATUS_FUNCS = ("success", "failure", "cancelled", "always")
_TOKEN = re.compile(
    r"\s*(?:(?P<str>'(?:[^']|'')*')|(?P<op>==|!=|&&|\|\||!|\(|\)|,)|(?P<id>[A-Za-z_][\w.\-*]*))")
MAX_FREE = 8


class Unreadable(ValueError):
    pass


def tokens(expr: str) -> list[str]:
    out: list[str] = []
    i = 0
    while i < len(expr):
        if expr[i:].strip() == "":
            break
        m = _TOKEN.match(expr, i)
        if not m:
            raise Unreadable(f"cannot tokenize at {expr[i:i + 30]!r}")
        out.append(m.group(m.lastgroup))
        i = m.end()
    return out


def strip_braces(raw: str) -> str:
    raw = (raw or "").strip()
    if raw.startswith("${{") and raw.endswith("}}"):
        raw = raw[3:-2]
    return raw.strip()


def evaluate(toks: list[str], ctx: dict) -> bool:
    """GitHub's expression subset a job `if:` uses here: literals, `!`, `==`/`!=` (case-insensitive on
    strings), `&&`, `||`, parentheses, the four status functions, `contains(needs.*.result, '<r>')` and
    identifiers read from `ctx`. `ctx['status']` maps each status function to its value."""
    pos = 0

    def peek():
        return toks[pos] if pos < len(toks) else None

    def take():
        nonlocal pos
        if pos >= len(toks):
            raise Unreadable("unexpected end")
        pos += 1
        return toks[pos - 1]

    def atom():
        tok = take()
        if tok == "(":
            v = orx()
            if take() != ")":
                raise Unreadable("unbalanced")
            return v
        if tok == "!":
            return not truthy(atom())
        if tok.startswith("'"):
            return tok[1:-1].replace("''", "'")
        if tok in STATUS_FUNCS and peek() == "(":
            take()
            if take() != ")":
                raise Unreadable(f"{tok}() takes no argument")
            return ctx["status"][tok]
        if tok in ("contains", "startsWith", "endsWith") and peek() == "(":
            take()
            hay = take()
            if take() != ",":
                raise Unreadable(f"{tok}(…) needs two arguments")
            needle = atom()
            if take() != ")":
                raise Unreadable("unbalanced call")
            if tok == "contains" and hay == "needs.*.result" and isinstance(needle, str):
                return needle.lower() in [r.lower() for r in ctx["needs"].values()]
            raise Unreadable(f"{tok}({hay}, …) is not a form this guard reads")
        if tok in ("true", "false", "null"):
            return {"true": True, "false": False, "null": None}[tok]
        m = re.fullmatch(r"needs\.([\w\-]+)\.result", tok)
        if m:
            if m.group(1) not in ctx["needs"]:
                raise Unreadable(f"{tok} names a job that is not a direct need")
            return ctx["needs"][m.group(1)]
        if tok in ctx["vars"]:
            return ctx["vars"][tok]
        raise Unreadable(f"unsupported token {tok!r}")

    def cmp():
        left = atom()
        while peek() in ("==", "!="):
            op = take()
            right = atom()
            norm = lambda v: v.lower() if isinstance(v, str) else v
            eq = norm(left) == norm(right)
            left = eq if op == "==" else not eq
        return left

    def andx():
        v = cmp()
        while peek() == "&&":
            take()
            r = cmp()
            v = truthy(v) and truthy(r)
        return v

    def orx():
        v = andx()
        while peek() == "||":
            take()
            r = andx()
            v = truthy(v) or truthy(r)
        return v

    v = orx()
    if pos != len(toks):
        raise Unreadable("trailing tokens")
    return truthy(v)


def truthy(v) -> bool:
    return bool(v) and v != "" and v is not None


def free_identifiers(toks: list[str]) -> dict[str, set]:
    """Identifiers whose value the run decides (`needs.<n>.outputs.*`, `vars.*`, `github.event.*` other
    than the event name), each with the literals the expression compares it to, plus ''."""
    free: dict[str, set] = {}
    for i, t in enumerate(toks):
        if re.fullmatch(r"(?:needs\.[\w\-]+\.outputs\.[\w\-]+|vars\.[\w\-]+|github\.event\.[\w.\-]+|inputs\.[\w\-]+)", t):
            vals = free.setdefault(t, {""})
            for j in (i - 2, i + 2):
                if 0 <= j < len(toks) and toks[j].startswith("'") and (toks[min(i, j) + 1] in ("==", "!=")):
                    vals.add(toks[j][1:-1])
    return free


MAIN_EVENTS = ("push", "schedule", "workflow_dispatch", "repository_dispatch", "workflow_call")


def main_events(doc: dict) -> tuple[str, ...]:
    """The events this workflow can start on that can carry a red main (review on #9007: enumerate only
    what the workflow's own `on:` admits). PyYAML reads a bare `on:` key as True."""
    on = doc.get("on", doc.get(True)) if isinstance(doc, dict) else None
    if isinstance(on, str):
        names = [on]
    elif isinstance(on, list):
        names = [str(x) for x in on]
    elif isinstance(on, dict):
        names = [str(k) for k in on]
    else:
        names = []
    picked = tuple(e for e in MAIN_EVENTS if e in names)
    return picked or ("push", "schedule")   # unreadable triggers: the two that matter, never none


def scenarios(toks: list[str], needs: dict[str, str], status: dict[str, bool],
              events: tuple[str, ...] = ("push", "schedule")):
    free = free_identifiers(toks)
    if len(free) > MAX_FREE:
        raise Unreadable(f"{len(free)} free identifiers — more than the {MAX_FREE} this guard enumerates")
    keys = sorted(free)
    for event in events:
        for combo in itertools.product(*(sorted(free[k]) for k in keys)):
            vars_ = {"github.event_name": event, "github.ref": "refs/heads/main"}
            vars_.update(dict(zip(keys, combo)))
            yield event, dict(zip(keys, combo)), {"needs": needs, "status": status, "vars": vars_}


def needs_of(job: dict) -> list[str]:
    n = job.get("needs") or []
    return [n] if isinstance(n, str) else list(n)


# A need cut at its timeout: nothing failed, the run goes on, success() is false (a need is not green).
TIMEOUT_STATUS = {"success": False, "failure": False, "cancelled": False, "always": True}


def ledger_problem(job: dict, events: tuple[str, ...] = ("push", "schedule")) -> str | None:
    outcome = str((job.get("with") or {}).get("outcome", "")).strip()
    if outcome not in ("failure", "success"):
        return None
    raw = strip_braces(str(job.get("if", "")))
    direct = needs_of(job)
    if not direct:
        return None
    try:
        toks = tokens(raw) if raw else []
        for cut in direct:
            needs = {n: ("cancelled" if n == cut else "success") for n in direct}
            if not toks:
                fires_all = [False]   # implicit success(): false when a need is cancelled
            else:
                fires_all = [evaluate(toks, ctx) for _, _, ctx in scenarios(toks, needs, TIMEOUT_STATUS, events)]
            if outcome == "failure" and not all(fires_all):
                return (f"its `if:` stays false on a run on main where needs.{cut}.result == 'cancelled' (cut at its "
                        "timeout-minutes) and the run was not cancelled — that red never reaches the ledger. Add "
                        "`|| (!cancelled() && contains(needs.*.result, 'cancelled'))` (node-repo-ci-failure.yml's header)")
            if outcome == "success" and any(fires_all):
                return (f"its `if:` is true on a run on main where needs.{cut}.result == 'cancelled' — the success half "
                        "would CLOSE the ledger on a timed-out gate. Add `&& !contains(needs.*.result, 'cancelled')`")
    except Unreadable as e:
        return f"`if: {raw}` is not an expression this guard can read ({e})"
    return None


_EARLY_OK = re.compile(r"\bexit\s+0\b|sys\.exit\(\s*0\s*\)")
# A line that TESTS a need's result for `cancelled` — a shell case glob (`*=cancelled*)`), a membership
# test (`"cancelled" in …`) or a comparison (`== cancelled`, `= 'cancelled'`). A message that merely says
# "cancelled" (main-cd's superseded notice) is not a test.
_CANCELLED_TEST = re.compile(r"=cancelled|\*cancelled|[\"']cancelled[\"']\s+in\b|[!=]=?\s*[\"']?cancelled\b")


def _top_level(toks: list[str], op: str) -> list[list[str]]:
    parts: list[list[str]] = [[]]
    depth = 0
    for t in toks:
        depth += t == "("
        depth -= t == ")"
        if t == op and depth == 0:
            parts.append([])
        else:
            parts[-1].append(t)
    return parts


def companion_jobs(jobs: dict) -> set[str]:
    """Jobs whose `if:` REQUIRES `cancelled()`: a top-level `&&` conjunct exactly `cancelled()` and no
    top-level `||` (a parenthesised narrowing conjunct is fine). Such a job runs only when the RUN was
    cancelled (measured)."""
    out = set()
    for jid, job in jobs.items():
        if not isinstance(job, dict):
            continue
        try:
            toks = tokens(strip_braces(str(job.get("if", ""))))
        except Unreadable:
            continue
        while len(toks) > 2 and toks[0] == "(" and toks[-1] == ")" and len(_top_level(toks[1:-1], "||")) == 1 \
                and all(p for p in _top_level(toks[1:-1], "&&")):
            toks = toks[1:-1]
        if len(_top_level(toks, "||")) != 1:
            continue
        if ["cancelled", "(", ")"] in _top_level(toks, "&&"):
            out.add(jid)
    return out


def verdict_step_problem(step: dict, job: dict | None = None, jobs: dict | None = None) -> str | None:
    run = step.get("run")
    if not isinstance(run, str):
        return None
    lines = run.splitlines()
    env = step.get("env") or {}
    direct = set(needs_of(job or {}))
    companions = direct & companion_jobs(jobs or {})
    # Env names bound to a companion's result: the early exit must CONSULT one of them (review on #9007 —
    # naming it in `env:` while the exit ignores it proves nothing).
    # A companion's OUTPUTS discriminate as well as its result (#9315): it is skipped, so they are
    # empty, exactly when the run was NOT cancelled.
    stripped = {str(k): re.sub(r"\s+", "", str(v)) for k, v in (env.items() if isinstance(env, dict) else [])}
    bound = {k for k, v in stripped.items()
             if any(f"needs.{c}.result" in v or f"needs.{c}.outputs." in v for c in companions)}
    for i, line in enumerate(lines):
        code = line.strip()
        if not code or code.startswith("#") or code.startswith("echo") or not _CANCELLED_TEST.search(code):
            continue
        block = lines[i:i + 5]
        exit_at = next((k for k, l in enumerate(block) if _EARLY_OK.search(l.split("#", 1)[0])), None)
        if exit_at is None:
            continue
        guard = "\n".join(block[:exit_at + 1])
        if any(re.search(rf"\b{re.escape(name)}\b", guard) for name in bound):
            continue
        return (f"line {i + 1} (`{code[:80]}`) ends the verdict with success on a `cancelled` result without "
                "consulting whether the RUN was cancelled — a need cut at its timeout-minutes is `cancelled` too "
                "while the run goes on (`job.status` reads `success` in both, measured). Add a companion job "
                "`run-cancelled: {needs: <these needs>, if: cancelled()}`, need it, bind its result in `env:` and "
                "exit 0 only when it is `success`")
    return None


def check_tree(root: Path) -> tuple[list[str], dict]:
    problems: list[str] = []
    stats = {"workflows": 0, "ledger": 0, "verdict": 0}
    wf_dir = root / ".github" / "workflows"
    for path in sorted(list(wf_dir.glob("*.yml")) + list(wf_dir.glob("*.yaml"))) if wf_dir.is_dir() else []:
        try:
            doc = yaml.safe_load(path.read_text(encoding="utf-8")) or {}
        except yaml.YAMLError as e:
            problems.append(f"{path.relative_to(root)}: unreadable YAML ({e})")
            continue
        jobs = doc.get("jobs") if isinstance(doc, dict) else None
        if not isinstance(jobs, dict):
            continue
        stats["workflows"] += 1
        for jid, job in jobs.items():
            if not isinstance(job, dict):
                continue
            if LEDGER_LANE.search(str(job.get("uses", ""))):
                stats["ledger"] += 1
                p = ledger_problem(job, main_events(doc))
                if p:
                    problems.append(f"{path.relative_to(root)}: job `{jid}` (ledger outcome "
                                    f"{(job.get('with') or {}).get('outcome')}): {p}")
            for k, step in enumerate(job.get("steps") or []):
                if isinstance(step, dict) and isinstance(step.get("run"), str) and "cancelled" in step["run"]:
                    stats["verdict"] += 1
                    p = verdict_step_problem(step, job, jobs)
                    if p:
                        problems.append(f"{path.relative_to(root)}: job `{jid}` step "
                                        f"`{step.get('name') or k}`: {p}")
    return problems, stats


# ───────────────────────────── self-test ─────────────────────────────

FIXED_FAILURE = ("github.event_name != 'pull_request' && github.ref == 'refs/heads/main' && (failure() "
                 "|| (!cancelled() && contains(needs.*.result, 'cancelled')))")
FIXED_SUCCESS = ("github.event_name != 'pull_request' && github.ref == 'refs/heads/main' && success() "
                 "&& !contains(needs.*.result, 'cancelled')")
PRE_FIX_FAILURE = "github.event_name != 'pull_request' && github.ref == 'refs/heads/main' && failure()"
PRE_FIX_SUCCESS = "github.event_name != 'pull_request' && github.ref == 'refs/heads/main' && success()"

PRE_FIX_VERDICT = """set -euo pipefail
case " $RESULTS " in
  *=cancelled*)
    echo "the run was cancelled — the skips behind it are the cancellation, not a hole."
    exit 0 ;;
esac
"""
FIXED_VERDICT = """set -euo pipefail
case " $RESULTS " in
  *=cancelled*)
    if [ "$RUN_CANCELLED" = success ]; then echo "the run was cancelled"; exit 0; fi
    echo "::error::cancelled while the run was not: cut at timeout-minutes"; exit 1 ;;
esac
"""
PRE_FIX_PY = """python3 - <<'V'
import os, sys
results = dict(kv.split("=", 1) for kv in os.environ["RESULTS"].split())
if "cancelled" in results.values():
    print("the run was cancelled")
    sys.exit(0)
V
"""


def _wf(fail_if: str, ok_if: str, verdict_run: str, verdict_env: dict | None = None,
        needs=("gates-executed", "publish-bake"), companion: str | None = "${{ cancelled() }}",
        verdict_needs=("test-repos", "run-cancelled")) -> dict:
    lane = "Systemorph/MeshWeaver/.github/workflows/node-repo-ci-failure.yml@main"
    jobs = {
        "test-repos": {"runs-on": "x", "timeout-minutes": 45, "steps": [{"run": "true"}]},
        "gates-executed": {"needs": list(verdict_needs), "if": "${{ always() }}", "runs-on": "x",
                           "steps": [{"name": "A skipped gate is not a passed gate",
                                      "env": dict(verdict_env or {}, RESULTS="x"), "run": verdict_run}]},
        "publish-bake": {"needs": ["gates-executed"], "runs-on": "x", "steps": [{"run": "true"}]},
        "ci-failure": {"needs": list(needs), "if": fail_if, "uses": lane, "with": {"outcome": "failure"}},
        "ci-green": {"needs": list(needs), "if": ok_if, "uses": lane, "with": {"outcome": "success"}},
    }
    if companion is not None:
        jobs["run-cancelled"] = {"needs": ["test-repos"], "if": companion, "runs-on": "x", "steps": [{"run": "true"}]}
    return {"on": {"push": {"branches": ["main"]}}, "jobs": jobs}


def _run(doc: dict) -> list[str]:
    with tempfile.TemporaryDirectory() as td:
        wf = Path(td) / ".github" / "workflows"
        wf.mkdir(parents=True)
        (wf / "ci.yml").write_text(yaml.safe_dump(doc, sort_keys=False), encoding="utf-8")
        return check_tree(Path(td))[0]


def self_test() -> int:
    failures = 0

    def check(name: str, cond: bool, detail=""):
        nonlocal failures
        print(f"  {'ok  ' if cond else 'FAIL'} {name}" + ("" if cond else f"  ← {detail}"))
        failures += 0 if cond else 1

    js = {"RUN_CANCELLED": "${{ needs.run-cancelled.result }}"}
    good = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js))
    check("the fixed template (ledger pair + verdict reading a cancelled() companion) passes", good == [], good)

    # NEGATIVE CONTROLS — each the exact pre-fix shape the fleet ran on 2026-12-17.
    p = _run(_wf(PRE_FIX_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js))
    check("a failure half gated on failure() alone is refused (a timeout never reaches the ledger)",
          len(p) == 1 and "ci-failure" in p[0] and "'cancelled'" in p[0], p)
    p = _run(_wf(FIXED_FAILURE, PRE_FIX_SUCCESS.replace("success()", "!failure()"), FIXED_VERDICT, js))
    check("a success half that runs past a cancelled need is refused (it would close the ledger on a timeout)",
          len(p) == 1 and "ci-green" in p[0], p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, PRE_FIX_VERDICT))
    check("a verdict step that exits 0 on any cancelled result, knowing nothing of the run, is refused",
          len(p) == 1 and "gates-executed" in p[0] and "run-cancelled" in p[0], p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, PRE_FIX_PY))
    check("the same early success in a Python heredoc is refused", len(p) == 1 and "run-cancelled" in p[0], p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js))
    check("the early exit is accepted once the step reads the companion's result", p == [], p)
    # #9315: the companion's OUTPUTS discriminate too — empty exactly when it was skipped.
    outputs_verdict = FIXED_VERDICT.replace('[ "$RUN_CANCELLED" = success ]', '[ -n "$RUN_CANCELLED" ]')
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, outputs_verdict,
                 {"RUN_CANCELLED": "${{ needs.run-cancelled.outputs.cancelled }}"}))
    check("the early exit is accepted when the step reads the companion's OUTPUT", p == [], p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, outputs_verdict,
                 {"RUN_CANCELLED": "${{ needs.test-repos.outputs.cancelled }}"}))
    check("an output of a job that is NOT a cancelled() companion does not count", len(p) == 1, p)
    # MEASURED (2026-12-17): job.status read `success` on a cancelled run too, so it excuses nothing.
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, PRE_FIX_VERDICT, {"JOB_STATUS": "${{ job.status }}"}))
    check("job.status is NOT accepted as the discriminator (it reads `success` on a cancelled run)", len(p) == 1, p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js, companion="${{ always() }}"))
    check("a 'companion' whose if is not exactly cancelled() does not count", len(p) == 1, p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js,
                 companion="${{ cancelled() && needs.platform-ref.outputs.wait-pending != 'true' }}"))
    check("a companion narrowed by a top-level && conjunct still counts", p == [], p)
    for bad in ("${{ cancelled() || failure() }}", "${{ !cancelled() }}", "${{ always() && (cancelled() || true) }}"):
        p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js, companion=bad))
        check(f"a companion `if: {bad}` does not count (it can run on a run that was not cancelled)", len(p) == 1, p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js, verdict_needs=("test-repos",)))
    check("a companion the verdict job does not NEED does not count (its result would read empty)", len(p) == 1, p)

    # A reporter that reads every direct need's result under always() fires on a timeout too.
    p = _run(_wf("${{ always() && (needs.gates-executed.result != 'success' || needs.publish-bake.result != 'success') }}",
                 FIXED_SUCCESS, FIXED_VERDICT, js))
    check("always() && every direct need != 'success' fires on a timeout — passes", p == [], p)
    p = _run(_wf("${{ always() && needs.gates-executed.result == 'failure' }}", FIXED_SUCCESS, FIXED_VERDICT, js))
    check("always() && a need == 'failure' is refused (combo-verify's pre-fix shape: silent on 'cancelled')",
          len(p) == 1 and "ci-failure" in p[0], p)
    p = _run(_wf("${{ !cancelled() && (needs.gates-executed.result != 'success' || needs.publish-bake.result != 'success') }}",
                 FIXED_SUCCESS, FIXED_VERDICT, js))
    check("!cancelled() over every direct need's result passes", p == [], p)

    # A free identifier must not open a hole: the clause has to fire for EVERY value it can take.
    gated = ("github.ref == 'refs/heads/main' && (failure() || (!cancelled() && contains(needs.*.result, 'cancelled') "
             "&& needs.publish-bake.outputs.held == 'true'))")
    p = _run(_wf(gated, FIXED_SUCCESS, FIXED_VERDICT, js))
    check("a cancelled-need clause that only fires for one value of an output is refused", len(p) == 1, p)
    # Plugins' real shape (several OR'd branches, an outputs conjunct) is read and passes.
    plugins = ("${{ github.event_name != 'pull_request' && github.ref == 'refs/heads/main' && (failure() "
               "|| (!cancelled() && contains(needs.*.result, 'cancelled')) || (!cancelled() && (((github.event_name == "
               "'push' && github.ref == 'refs/heads/main') || github.event_name == 'schedule') && "
               "needs.gates-executed.outputs.publish == 'true') && needs.publish-bake.result != 'success')) }}")
    p = _run(_wf(plugins, FIXED_SUCCESS, FIXED_VERDICT, js))
    check("MeshWeaver.Plugins' multi-branch failure half is read and passes", p == [], p)
    p = _run(_wf("${{ fromJSON(needs.x.outputs.y) }}", FIXED_SUCCESS, FIXED_VERDICT, js))
    check("an unreadable `if:` is a problem, never a pass", len(p) == 1 and "not an expression" in p[0], p)

    # Review on #9007: the bash `[[ … == *cancelled* ]]` test is a cancelled test too.
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, 'if [[ " $RESULTS " == *cancelled* ]]; then\n  exit 0\nfi\n'))
    check("a `[[ … == *cancelled* ]]` early exit is refused", len(p) == 1, p)
    # …and binding the companion while the exit ignores it proves nothing.
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, PRE_FIX_VERDICT, js))
    check("a step that binds the companion but exits 0 without consulting it is refused", len(p) == 1, p)
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, FIXED_VERDICT, js,
                 companion="${{ cancelled() && (github.event_name == 'schedule' || github.event_name == 'push') }}"))
    check("a companion narrowed by a parenthesised conjunct still counts", p == [], p)
    # Only the events the workflow can start on are enumerated.
    sched_only = "github.event_name == 'schedule' && (failure() || (!cancelled() && contains(needs.*.result, 'cancelled')))"
    d = _wf(sched_only, FIXED_SUCCESS, FIXED_VERDICT, js)
    d["on"] = {"schedule": [{"cron": "0 3 * * *"}]}
    p = _run(d)
    check("a schedule-only workflow's reporter guarded on the schedule event passes", p == [], p)
    d["on"] = {"schedule": [{"cron": "0 3 * * *"}], "push": {"branches": ["main"]}}
    p = _run(d)
    check("…and is refused once the workflow also runs on push (silent on a push-run timeout)", len(p) == 1, p)
    # A comment that mentions cancelled next to an exit 0 is not code.
    commented = ("# the run was cancelled — not a finding\necho \"superseded: its check was cancelled, not red\"\n"
                 "exit 0\n")
    p = _run(_wf(FIXED_FAILURE, FIXED_SUCCESS, commented))
    check("a comment or a message naming `cancelled` is not read as the early exit", p == [], p)

    print(f"self-test: {failures} failure(s)")
    return 1 if failures else 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--root", default=".")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    root = Path(args.root)
    problems, stats = check_tree(root)
    for p in problems:
        print(f"::error::{p}")
    print(f"check-timeout-reported: {stats['workflows']} workflow(s), {stats['ledger']} ci-failure ledger call(s), "
          f"{stats['verdict']} step(s) reading a cancelled result — {len(problems)} problem(s)")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
