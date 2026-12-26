#!/usr/bin/env python3
"""test-gate-lane-support.py — node-repo-gate.yml installs the packages a pull request does not reach
without gating them, and gates EVERYTHING whenever it is not certain which those are
(MeshWeaver.Plugins#8811).

The `plan` job's two steps are EXECUTED with a stub selector, so each fallback is a run, not a reading.

    test-gate-lane-support.py [--workflow <path>]
"""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import subprocess
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("lane_steps", HERE / "test-gate-lane-forwards-the-callers-set.py")
steps = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(steps)


def run(script: str, env: dict[str, str], answer: object = None) -> tuple[int, dict[str, str], str]:
    """The step's bash in a scratch checkout whose selector prints `answer`."""
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "scripts").mkdir()
        (root / "answer.json").write_text(json.dumps(answer), encoding="utf-8")
        (root / "scripts/affected-modules.py").write_text("print(open('answer.json').read())\n", encoding="utf-8")
        out = root / "out"
        out.write_text("", encoding="utf-8")
        proc = subprocess.run(["bash", "-c", script], cwd=root, capture_output=True, text=True,
                              env={**os.environ, **env, "GITHUB_OUTPUT": str(out), "RUNNER_TEMP": tmp,
                                   "GITHUB_STEP_SUMMARY": str(root / "summary")})
        rows = dict(line.split("=", 1) for line in out.read_text(encoding="utf-8").splitlines() if "=" in line)
        return proc.returncode, rows, proc.stdout + proc.stderr


def support_block(text: str) -> str | None:
    """The shard's `SUPPORT_ARGS=()` … `fi` lines, de-indented at whatever column they stand; None when
    they are not there, so a moved block is a named failure and never a traceback."""
    found = re.search(r"^(?P<pad> *)SUPPORT_ARGS=\(\)\n(?:(?P=pad).*\n|\n)*?(?P=pad)fi$", text, re.M)
    return re.sub(rf"^{found['pad']}", "", found[0], flags=re.M) + "\n" if found else None


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--workflow", default=str(steps.DEFAULT))
    text = Path(ap.parse_args().workflow).read_text(encoding="utf-8")
    failures: list[str] = []

    def check(label: str, ok: bool, detail: str = "") -> None:
        print(f"  {'ok  ' if ok else 'FAIL'} {label}{'' if ok else ': ' + detail[-600:]}")
        if not ok:
            failures.append(label)

    affected = steps.run_block(steps.step(text, "Compute the affected module closure"))
    base = {"NARROWING": "true", "ADOPTED_VERDICT": "", "SCRIPTS_REF": "", "CALLER_WORKFLOW": "", "GH_TOKEN": "",
            "FRESH_MAIN": "tip", "EVENT": "pull_request", "BASE_REF": "main", "REF_NAME": "1/merge", "PUSH_BASE": "",
            "ABI_VERDICT": ""}
    good = {"mount": ["Store", "AI", "Crm"], "support": ["Store", "AI"], "runAll": False}
    for label, answer, env, want in (
            ("a narrowed pull request installs what it does not reach", good, {}, "Store AI"),
            ("FALLBACK: a selector without the field gates the whole mount", {"mount": ["Store", "Crm"], "runAll": False}, {}, ""),
            ("FALLBACK: a full run gates everything", {**good, "runAll": True}, {}, ""),
            ("FALLBACK: a runAll that is not a boolean", {**good, "runAll": "false"}, {}, ""),
            ("FALLBACK: a name that is not mounted", {**good, "support": ["Store", "Gone"]}, {}, ""),
            ("FALLBACK: a list that leaves nothing to gate", {**good, "support": ["Store", "AI", "Crm"]}, {}, ""),
            ("FALLBACK: a name listed twice (each entry would take a shard away)", {**good, "support": ["Store", "Store"]}, {}, ""),
            ("FALLBACK: a list that is no list", {**good, "support": "Store"}, {}, ""),
            ("FALLBACK: a name that is no string", {**good, "support": [None]}, {}, ""),
            ("FALLBACK: a name with a space or comma", {**good, "mount": ["A B", "Crm"], "support": ["A B"]}, {}, ""),
            ("FALLBACK: narrowing switched off", good, {"NARROWING": "false"}, ""),
            ("only a pull request narrows this way: a push gates its mount", good, {"EVENT": "push"}, "")):
        rc, rows, said = run(affected, {**base, **env}, answer)
        check(label, rc == 0 and rows.get("support") == want, f"rc={rc} {rows} {said}")

    plan = steps.run_block(steps.step(text, "Decide the shard matrix"))
    for label, support, want in (("three shards for one gated package of three collapse to one", "Store AI", "1"),
                                 ("without a support list all three are gated, on three shards", "", "3")):
        rc, rows, said = run(plan, {"SHARDS": "4", "MOUNT": "Store AI Crm", "RUN_ALL": "false", "SUPPORT": support})
        check(label, rc == 0 and rows.get("shards") == want, f"rc={rc} {rows} {said}")

    # The shard: the list reaches the tester as --support, and a tester that does not know it gates all.
    block = support_block(text)
    check("the shard's SUPPORT_ARGS block is where this test can execute it", block is not None,
          "no `SUPPORT_ARGS=()` followed by an `if … fi` at its own indentation in node-repo-gate.yml")
    for label, usage, support, want in (("the shard passes --support", "--shard --support", "Store AI", "--support Store,AI"),
                                        ("FALLBACK: a tester without the flag gates everything", "--shard", "Store AI", ""),
                                        ("FALLBACK: a tester that cannot print its usage", "", "Store AI", ""),
                                        ("no list, no flag", "--shard --support", "", "")) if block else ():
        stub = f"set -euo pipefail\nrun_tester() {{ {'echo ' + repr(usage) if usage else 'return 1'}; }}\n"
        rc, _, said = run(stub + block + 'echo "ARGS=${SUPPORT_ARGS[*]}"\n', {"SUPPORT": support})
        check(label, rc == 0 and f"ARGS={want}\n" in said, f"rc={rc} {said}")
    check("the gate command line carries the list", '"${SUPPORT_ARGS[@]}" --seed "$P_SEED"' in text)
    check("the shard reads plan's list", "SUPPORT: ${{ needs.plan.outputs.support }}" in text)

    if failures:
        print(f"::error::node-repo-gate.yml mishandles the packages a pull request does not reach: {'; '.join(failures)}")
        return 1
    print("node-repo-gate.yml installs the packages a pull request does not reach, and gates everything when unsure")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
