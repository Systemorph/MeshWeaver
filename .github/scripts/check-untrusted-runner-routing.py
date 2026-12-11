#!/usr/bin/env python3
"""check-untrusted-runner-routing.py — a pull-request job never lands on a TRUSTED self-hosted runner set.

(The name on this first line is load-bearing: node-repo-validate.yml fetches this file at the lane's scripts
ref and refuses a body whose first 400 bytes do not name it — the same shape as check-workflow-timeouts.py.)

WHY THIS EXISTS (Systemorph/Memex#1287, follow-up hardening)
-----------------------------------------------------------
The Docker runner sets run a PRIVILEGED `dind` sidecar: a job on them is root on its node. Until this change
pull-request jobs and trusted jobs (default-branch pushes, schedules, dispatches — the runs that publish
bundles, write the trunk caches and seal artifacts) ran on the SAME sets, on the SAME nodes, with the SAME
writable shared stores mounted (`/ci-artifacts`, `/nuget-shelf`). The read-side seals of MeshWeaver#8838 hold
what a trusted run READS to something a pull request cannot write, but they cannot defend a trusted job from
a co-tenant that is root on the node it runs on.

The estate (Systemorph/Memex `deployments/aks/ci-runners/`) therefore runs UNTRUSTED work on separate runner
sets (`aks-silos-pr`, `aks-silos-dind-pr`) whose pods schedule only onto a separate, tainted node pool that no
trusted set tolerates, and that mount no shared store writable. This guard is the workflow half of that
boundary: every job a pull request can start must be ROUTED there.

THE RULE
--------
A workflow is PULL-REQUEST-REACHABLE when its `on:` names `pull_request*` or `merge_group`, or it is a
reusable workflow (`workflow_call` — its caller may be a pull request). In such a workflow:

  1. no job's `runs-on:` names a trusted self-hosted label LITERALLY (`aks-silos`, `aks-silos-dind`, the
     retiring trunk/gate/proof/ops labels);
  2. every expression that reads a trusted runner variable (`vars.MW_RUNNER`, `vars.MW_RUNNER_DOCKER`,
     `_HEAVY`, `_GATE`, `_CORE_GATE`, `_TRUNK`, `_TRUNK_DOCKER`) reads it ONLY inside the canonical
     routing form, which sends an untrusted event to the matching untrusted variable first:

        (UNTRUSTED && (vars.MW_RUNNER_UNTRUSTED || vars.MW_RUNNER || 'aks-silos') || vars.MW_RUNNER || 'aks-silos')

     where UNTRUSTED is exactly
        (startsWith(github.event_name, 'pull_request') || github.event_name == 'merge_group')
     and a Docker-kind variable (`_DOCKER`, `_GATE`, `_CORE_GATE`, `_TRUNK_DOCKER`) pairs with
     `vars.MW_RUNNER_DOCKER_UNTRUSTED`, a plain one with `vars.MW_RUNNER_UNTRUSTED`.

The check reads the PARSED workflow, so a body YAML folds across lines is judged whole, and it reads every string
value, not only `runs-on:`: a trusted label as a whole value (a matrix entry, an env var, an input default) or
quoted inside an expression outside the form is refused too, as are an index read `vars['MW_RUNNER']`, an
undeclared `vars.MW_RUNNER_*`, and a negated form.

The fallback chain is the switch-over: while `MW_RUNNER_UNTRUSTED` is unset, an untrusted job resolves
exactly as before, so routing can land BEFORE the untrusted sets exist and no pull-request job is ever left
without a runner. Setting the two org variables (after the sets are applied) moves pull-request work over.

What this guard does NOT do, said plainly: the label a job asks for is chosen by the workflow, and a
same-repository pull request controls its own workflow files — a malicious author can name a trusted label
and the job runs before this check reds the pull request. The enforcing boundary for that author is the
runner GROUP (trusted sets in a group restricted to default-branch workflows); see Memex
`docs/ci-runner-trust.md`. This guard keeps every honest pull-request job off the trusted pool and makes a
dishonest one visible in review.

`--fix` rewrites every `vars.MW_RUNNER* || <fallback>` it can into the canonical form, in place, in every
pull-request-reachable workflow (the others resolve the same either way and are left alone).

USAGE
-----
  check-untrusted-runner-routing.py [--root DIR]          gate the workflows under DIR/.github/workflows
  check-untrusted-runner-routing.py --fix [--root DIR]    rewrite to the canonical form, then gate
  check-untrusted-runner-routing.py --self-test           prove the gate fires and stays silent
Exit 1 on any violation; each is a `::error` naming the file and the YAML path of the value.
"""
from __future__ import annotations

import argparse
import re
import sys
import tempfile
from pathlib import Path

try:
    import yaml
except ImportError:  # pragma: no cover - the CI step installs PyYAML; locally `pip install pyyaml`
    print("::error::check-untrusted-runner-routing.py needs PyYAML (pip install pyyaml)")
    sys.exit(2)

UNTRUSTED_TEST = "(startsWith(github.event_name, 'pull_request') || github.event_name == 'merge_group')"
PLAIN_UNTRUSTED = "MW_RUNNER_UNTRUSTED"
DOCKER_UNTRUSTED = "MW_RUNNER_DOCKER_UNTRUSTED"
# Every trusted runner variable the fleet has used, with the untrusted variable that stands in for it.
TRUSTED_VARS = {
    "MW_RUNNER": PLAIN_UNTRUSTED,
    "MW_RUNNER_HEAVY": PLAIN_UNTRUSTED,
    "MW_RUNNER_TRUNK": PLAIN_UNTRUSTED,
    "MW_RUNNER_DOCKER": DOCKER_UNTRUSTED,
    "MW_RUNNER_GATE": DOCKER_UNTRUSTED,
    "MW_RUNNER_CORE_GATE": DOCKER_UNTRUSTED,
    "MW_RUNNER_TRUNK_DOCKER": DOCKER_UNTRUSTED,
}
# The trusted self-hosted labels (Memex deployments/aks/ci-runners/). A pull-request job never names one.
TRUSTED_LABELS = {
    "aks-silos", "aks-silos-dind", "aks-silos-dind-gate", "aks-silos-trunk", "aks-silos-dind-trunk",
    "aks-silos-ops", "aks-silos-proof", "aks-silos-dind-proof",
}
UNTRUSTED_EVENTS_PREFIX = "pull_request"

_VAR = r"vars\.(MW_RUNNER(?:_[A-Z]+)*)"
_FALLBACK = r"(?:'[^']*'|inputs\.[A-Za-z0-9_-]+)"
# A trusted variable read (any MW_RUNNER* that is not one of the untrusted ones).
TRUSTED_READ = re.compile(r"vars\.(MW_RUNNER(?:_[A-Z]+)*)\b")
# The canonical routing form, captured so the pairing can be checked.
CANONICAL = re.compile(
    r"\(\s*" + re.escape(UNTRUSTED_TEST) + r"\s*&&\s*\(\s*vars\.(MW_RUNNER(?:_[A-Z]+)*)\s*\|\|\s*" + _VAR
    + r"\s*\|\|\s*(" + _FALLBACK + r")\s*\)\s*\|\|\s*" + _VAR + r"\s*\|\|\s*(" + _FALLBACK + r")\s*\)")
# What --fix rewrites: `vars.MW_RUNNER* || <fallback>` not already inside the canonical form.
FIXABLE = re.compile(_VAR + r"\s*\|\|\s*(" + _FALLBACK + r")")
EXPRESSION = re.compile(r"\$\{\{(.*?)\}\}")
# The check reads PARSED values, so a body YAML folded across lines (`>-`, `|`) is one string here.
EXPRESSION_ANY = re.compile(r"\$\{\{(.*?)\}\}", re.S)
# `vars['MW_RUNNER']` is the same read as `vars.MW_RUNNER`; the routing form never uses it, so it is always refused.
BRACKET_READ = re.compile(r"vars\s*\[\s*['\"](MW_RUNNER[A-Z_]*)['\"]\s*\]")
QUOTED = re.compile(r"'([^']*)'")


def canonical(var: str, fallback: str) -> str:
    return (f"({UNTRUSTED_TEST} && (vars.{TRUSTED_VARS[var]} || vars.{var} || {fallback})"
            f" || vars.{var} || {fallback})")


def is_comment(line: str) -> bool:
    return line.lstrip().startswith("#")


def pr_reachable(doc) -> bool:
    if not isinstance(doc, dict):
        return False
    # PyYAML reads the bare key `on` as the boolean True.
    on = doc.get("on", doc.get(True))
    if isinstance(on, str):
        names = {on}
    elif isinstance(on, list):
        names = {str(x) for x in on}
    elif isinstance(on, dict):
        names = {str(k) for k in on}
    else:
        return False
    return any(n.startswith(UNTRUSTED_EVENTS_PREFIX) or n in ("merge_group", "workflow_call") for n in names)


def expression_problems(expr: str) -> list[str]:
    """Why one `${{ … }}` body routes untrusted work to a trusted runner, or []."""
    problems = []
    for m in BRACKET_READ.finditer(expr):
        problems.append(f"reads `vars['{m.group(1)}']` by index — write the dot form inside the untrusted routing form")
    for m in CANONICAL.finditer(expr):
        # A negated form is a boolean, never a label: refuse it rather than reason about what it feeds.
        if expr[:m.start()].rstrip().endswith("!"):
            problems.append(f"the routing form is negated (`!{m.group(0)[:60]}…`)")
            continue
        untrusted, inner, fb1, outer, fb2 = m.groups()
        if inner not in TRUSTED_VARS or inner != outer or fb1 != fb2:
            problems.append(f"malformed routing form `{m.group(0)}` (inner and outer variable/fallback differ)")
        elif TRUSTED_VARS[inner] != untrusted:
            problems.append(f"`vars.{inner}` is paired with `vars.{untrusted}`, not `vars.{TRUSTED_VARS[inner]}`")
    rest = CANONICAL.sub("", expr)
    for m in TRUSTED_READ.finditer(rest):
        var = m.group(1)
        if var in (PLAIN_UNTRUSTED, DOCKER_UNTRUSTED):
            continue
        how = (f"write {canonical(var, chr(39) + '<fallback>' + chr(39))}" if var in TRUSTED_VARS
               else "it is not a declared runner variable; name a declared one in the routing form")
        problems.append(f"reads `vars.{var}` outside the untrusted routing form — a pull-request job would run on "
                        f"the trusted set; {how}")
    for m in QUOTED.finditer(rest):
        if m.group(1) in TRUSTED_LABELS:
            problems.append(f"names the trusted label '{m.group(1)}' outside the untrusted routing form")
    return problems


def walk(node, where: str = ""):
    """Every string scalar of a parsed workflow, with a dotted path to it."""
    if isinstance(node, dict):
        for k, v in node.items():
            yield from walk(v, f"{where}.{k}" if where else str(k))
    elif isinstance(node, list):
        for i, v in enumerate(node):
            yield from walk(v, f"{where}[{i}]")
    elif isinstance(node, str):
        yield where, node


def literal_labels(runs_on) -> list[str]:
    if isinstance(runs_on, str):
        return [] if "${{" in runs_on else [runs_on.strip()]
    if isinstance(runs_on, list):
        return [x.strip() for x in runs_on if isinstance(x, str) and "${{" not in x]
    if isinstance(runs_on, dict):
        labels = runs_on.get("labels")
        return literal_labels(labels) if labels is not None else []
    return []


def check_file(path: Path, rel: str) -> list[str]:
    text = path.read_text()
    try:
        doc = yaml.safe_load(text)
    except yaml.YAMLError as e:
        return [f"{rel}: not YAML ({e})"]
    if not pr_reachable(doc):
        return []
    errors = []
    for where, value in walk(doc):
        # A trusted label as a whole value (a matrix entry, an env var, an input default, a step output) is how a
        # job can be routed without naming it in `runs-on:` — refused wherever it appears.
        if value.strip() in TRUSTED_LABELS:
            errors.append(f"{rel}: `{where}` is the trusted label `{value.strip()}` and the workflow can be started "
                          "by a pull request — route through the untrusted form instead")
        for m in EXPRESSION_ANY.finditer(value):
            for p in expression_problems(m.group(1)):
                errors.append(f"{rel}: `{where}`: {p}")
    for job_id, job in (doc.get("jobs") or {}).items():
        if not isinstance(job, dict) or "runs-on" not in job:
            continue
        for label in literal_labels(job["runs-on"]):
            if label in TRUSTED_LABELS:
                errors.append(f"{rel}: job `{job_id}` runs on the trusted label `{label}` LITERALLY and the workflow "
                              "can be started by a pull request — route it with the untrusted form instead")
    return errors


def fix_text(text: str) -> str:
    out = []
    for line in text.splitlines(keepends=True):
        if is_comment(line) or "vars.MW_RUNNER" not in line:
            out.append(line)
            continue

        def fix_expr(em: re.Match) -> str:
            body = em.group(1)
            keep = []

            def hold(cm: re.Match) -> str:
                keep.append(cm.group(0))
                return f"\x00{len(keep) - 1}\x00"

            body = CANONICAL.sub(hold, body)

            def rewrite(fm: re.Match) -> str:
                var, fb = fm.group(1), fm.group(2)
                if var not in TRUSTED_VARS:
                    return fm.group(0)
                return canonical(var, fb)

            body = FIXABLE.sub(rewrite, body)
            body = re.sub(r"\x00(\d+)\x00", lambda k: keep[int(k.group(1))], body)
            return "${{" + body + "}}"

        out.append(EXPRESSION.sub(fix_expr, line))
    return "".join(out)


def gate(root: Path, fix: bool = False) -> int:
    wf = root / ".github" / "workflows"
    files = sorted(list(wf.glob("*.yml")) + list(wf.glob("*.yaml"))) if wf.is_dir() else []
    errors, fixed, reachable = [], [], 0
    for f in files:
        if fix:
            before = f.read_text()
            try:
                reachable_here = pr_reachable(yaml.safe_load(before))
            except yaml.YAMLError:
                reachable_here = False
            # Only what a pull request can start is rewritten: a push/schedule/dispatch-only workflow resolves the
            # same either way, and a privileged lane's diff stays about its own subject.
            after = fix_text(before) if reachable_here else before
            if after != before:
                f.write_text(after)
                fixed.append(f.name)
        try:
            reachable += pr_reachable(yaml.safe_load(f.read_text()))
        except yaml.YAMLError:
            pass
        errors += check_file(f, str(f.relative_to(root)))
    for name in fixed:
        print(f"fixed: {name}")
    for e in errors:
        print(f"::error::{e}")
    if errors:
        print(f"\n✗ untrusted-runner routing: {len(errors)} violation(s) in {len(files)} workflow(s)")
        return 1
    print(f"✓ untrusted-runner routing: {len(files)} workflow(s), {reachable} pull-request-reachable — every job a pull "
          "request can start is routed to the untrusted runner sets")
    return 0


def self_test() -> int:
    failures = []

    def check(name: str, ok: bool, detail: str = "") -> None:
        print(f"  {'✓' if ok else '✗'} {name}{'' if ok else ' — ' + detail}")
        if not ok:
            failures.append(name)

    def run(files: dict[str, str], fix: bool = False) -> tuple[int, str]:
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root / ".github" / "workflows").mkdir(parents=True)
            for n, body in files.items():
                (root / ".github" / "workflows" / n).write_text(body)
            import contextlib
            import io
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = gate(root, fix)
            texts = {n: (root / ".github" / "workflows" / n).read_text() for n in files}
            return rc, buf.getvalue() + "\n".join(texts.values())

    pr = "on:\n  pull_request:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: {r}\n    steps: [{{run: echo}}]\n"
    good = "${{ " + canonical("MW_RUNNER", "'aks-silos'") + " }}"
    rc, out = run({"a.yml": pr.format(r="${{ vars.MW_RUNNER || 'aks-silos' }}")})
    check("a bare trusted variable on a pull-request workflow is RED", rc == 1 and "MW_RUNNER" in out, out)
    rc, out = run({"a.yml": pr.format(r=good)})
    check("the canonical routing form passes", rc == 0, out)
    rc, out = run({"a.yml": pr.format(r="aks-silos-dind")})
    check("a literal trusted label on a pull-request workflow is RED", rc == 1 and "LITERALLY" in out, out)
    rc, out = run({"a.yml": pr.format(r="aks-silos-dind-pr")})
    check("a literal UNTRUSTED label passes", rc == 0, out)
    rc, out = run({"a.yml": pr.format(r="ubuntu-latest")})
    check("a GitHub-hosted label passes (hosted VMs are per-job)", rc == 0, out)
    swapped = "${{ " + canonical("MW_RUNNER", "'aks-silos'").replace(PLAIN_UNTRUSTED, DOCKER_UNTRUSTED) + " }}"
    rc, out = run({"a.yml": pr.format(r=swapped)})
    check("a plain variable paired with the DOCKER untrusted variable is RED", rc == 1 and "paired" in out, out)
    torn = "${{ " + canonical("MW_RUNNER", "'aks-silos'").replace("|| vars.MW_RUNNER || 'aks-silos')",
                                                                    "|| vars.MW_RUNNER_DOCKER || 'aks-silos')", 1) + " }}"
    rc, out = run({"a.yml": pr.format(r=torn)})
    check("inner and outer variables that differ are RED", rc == 1, out)
    push_only = "on:\n  push:\n    branches: [main]\njobs:\n  a:\n    runs-on: aks-silos\n    steps: [{run: echo}]\n"
    rc, out = run({"a.yml": push_only})
    check("a push-only workflow is not pull-request-reachable and passes", rc == 0, out)
    push_var = push_only.replace("runs-on: aks-silos", "runs-on: ${{ vars.MW_RUNNER || 'aks-silos' }}")
    rc, out = run({"a.yml": push_var}, fix=True)
    check("--fix leaves a workflow no pull request can start untouched", rc == 0 and PLAIN_UNTRUSTED not in out, out)
    call = ("on:\n  workflow_call:\n    inputs:\n      runner:\n        type: string\n"
            "        default: ${{ vars.MW_RUNNER_DOCKER || 'ubuntu-latest' }}\njobs:\n  a:\n"
            "    runs-on: ${{ inputs.runner }}\n    steps: [{run: echo}]\n")
    rc, out = run({"a.yml": call})
    check("a reusable workflow's trusted input DEFAULT is RED (its caller may be a pull request)", rc == 1, out)
    rc, out = run({"a.yml": call}, fix=True)
    check("--fix rewrites the input default to the canonical DOCKER form and then passes",
          rc == 0 and DOCKER_UNTRUSTED in out and "'ubuntu-latest'" in out, out)
    rc, out = run({"a.yml": pr.format(r="${{ vars.MW_RUNNER || 'aks-silos' }}")}, fix=True)
    check("--fix rewrites a plain runs-on and then passes", rc == 0 and PLAIN_UNTRUSTED in out, out)
    rc2, out2 = run({"a.yml": pr.format(r=good)}, fix=True)
    check("--fix is idempotent on the canonical form", rc2 == 0 and out2.count(PLAIN_UNTRUSTED) == 1, out2)
    env = pr.format(r=good).replace(
        "    steps:", "    env:\n      D: ${{ (vars.MW_RUNNER || 'ubuntu-latest') != 'ubuntu-latest' && 'x' || '' }}\n    steps:")
    rc, out = run({"a.yml": env}, fix=True)
    check("--fix rewrites a variable embedded in a larger expression", rc == 0 and out.count(PLAIN_UNTRUSTED) == 2, out)
    commented = pr.format(r=good) + "# runner: ${{ vars.MW_RUNNER || 'aks-silos' }}\n"
    rc, out = run({"a.yml": commented})
    check("a COMMENT that quotes a bare variable is not a violation", rc == 0, out)
    trunk = pr.format(r="${{ (github.event_name != 'pull_request' && vars.MW_RUNNER_TRUNK) || vars.MW_RUNNER || 'aks-silos' }}")
    rc, out = run({"a.yml": trunk}, fix=True)
    check("a trusted variable --fix cannot rewrite stays RED after --fix", rc == 1 and "MW_RUNNER_TRUNK" in out, out)
    mg = "on: [merge_group]\njobs:\n  a:\n    runs-on: aks-silos\n    steps: [{run: echo}]\n"
    rc, out = run({"a.yml": mg})
    check("merge_group counts as pull-request-reachable", rc == 1, out)
    prt = "on:\n  pull_request_target:\njobs:\n  a:\n    runs-on: [self-hosted, aks-silos]\n    steps: [{run: echo}]\n"
    rc, out = run({"a.yml": prt})
    check("pull_request_target with a trusted label in a runs-on LIST is RED", rc == 1, out)
    # Review of MeshWeaver#8840: the evasions and blind spots a reader found, each pinned.
    inverted = ("${{ !(startsWith(github.event_name, 'pull_request') || github.event_name == 'merge_group') && "
                "(vars.MW_RUNNER_UNTRUSTED || vars.MW_RUNNER || 'aks-silos') || vars.MW_RUNNER || 'aks-silos') }}")
    rc, out = run({"a.yml": pr.format(r=inverted)})
    check("an INVERTED untrusted test is RED (it is not the form, so its trusted reads are bare)", rc == 1, out)
    rc, out = run({"a.yml": pr.format(r="${{ !" + canonical("MW_RUNNER", "'aks-silos'") + " }}")})
    check("a NEGATED routing form is RED", rc == 1 and "negated" in out, out)
    folded = pr.format(r=">-\n      ${{ vars.MW_RUNNER\n      || 'aks-silos' }}")
    rc, out = run({"a.yml": folded})
    check("a bare variable FOLDED across lines (`>-`) is RED", rc == 1 and "MW_RUNNER" in out, out)
    rc, out = run({"a.yml": pr.format(r="${{ vars['MW_RUNNER'] || 'x-hosted' }}")})
    check("a BRACKET read `vars['MW_RUNNER']` is RED", rc == 1 and "by index" in out, out)
    rc, out = run({"a.yml": pr.format(r="${{ vars.MW_RUNNER_LEGACY || 'x-hosted' }}"),
                   "b.yml": pr.format(r="aks-silos")})
    check("an UNDECLARED runner variable is RED without aborting the scan of the other files",
          rc == 1 and "MW_RUNNER_LEGACY" in out and "b.yml" in out and "Traceback" not in out, out)
    matrix = ("on: [pull_request]\njobs:\n  a:\n    strategy:\n      matrix:\n        runner: [{l}]\n"
              "    runs-on: ${{{{ matrix.runner }}}}\n    steps: [{{run: echo}}]\n")
    rc, out = run({"a.yml": matrix.format(l="aks-silos-dind")})
    check("a trusted label reached through a MATRIX is RED", rc == 1 and "matrix" in out, out)
    rc, out = run({"a.yml": matrix.format(l="aks-silos-dind-pr")})
    check("an untrusted label through a matrix passes", rc == 0, out)
    rc, out = run({"a.yml": pr.format(r="${{ inputs.x || 'aks-silos' }}")})
    check("a trusted label QUOTED in an expression outside the form is RED", rc == 1 and "'aks-silos'" in out, out)
    if failures:
        print(f"\n✗ check-untrusted-runner-routing self-test: {len(failures)} failure(s)")
        return 1
    print("✓ check-untrusted-runner-routing self-test: literal and variable routes refused, the canonical form "
          "accepted, pairing enforced, --fix rewrites and is idempotent")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=".")
    ap.add_argument("--fix", action="store_true")
    ap.add_argument("--self-test", action="store_true")
    a = ap.parse_args()
    if a.self_test:
        return self_test()
    return gate(Path(a.root), a.fix)


if __name__ == "__main__":
    sys.exit(main())
