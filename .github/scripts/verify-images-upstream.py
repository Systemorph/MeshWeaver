#!/usr/bin/env python3
"""Before `verify-images` asks ACR, say which upstream leg did not succeed (MeshWeaver#9142).

`verify-images` runs `always()` once `gate` decided to publish. When `promote` (or a build leg it
needs) did not succeed, no version or sha tag was ever written — the build legs push only
`staging-<sha>-<run>` tags, by design — so `check-image-set.sh` correctly answers "not found in ACR"
for every image, plus "--pointers was given an EMPTY version". Read alone, that sends a reader to
registry or push causes. This prints FIRST, as an `::error::`, that the images are absent because
`promote` / `<leg>` ended `<result>`, and names every such leg.

    verify-images-upstream.py '<toJSON(needs)>'   → prints the ::error lines; always exits 0
    verify-images-upstream.py --self-test

It never decides the job's verdict: `check-image-set.sh` still runs and still reds. It only puts
the cause above the symptom. `needs.<job>.result` is one of success / failure / cancelled /
skipped; a leg GitHub lost to a runner or an incident usually reads `cancelled` or `failure`, and a
leg that never got a runner can be absent from the run's job list altogether — both are named here.
"""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

# The legs whose success puts a tag in ACR. `promote` writes every identity tag and pointer; the
# others push the staging tags promote copies from. 🚨 Held in LOCKSTEP with `verify-images`' `needs:`
# in main-cd.yml (minus `gate`) by the self-test: a leg renamed or added there without this list would
# read 'absent' on every red run and print a false cause line.
LEGS = ("promote", "portal-image", "portal-image-mirror", "migration-image", "plugin-test-image",
        "core-tests-image", "core-tests-image-mirror")


def upstream_errors(needs: dict) -> list[str]:
    """`promote` first, then each build leg that failed / was cancelled / is absent — but ONLY when
    promote itself did not succeed. A promote that succeeded wrote the tags, so ACR's own answer is
    the truth and nothing is prepended (a mirror leg is legitimately `skipped` on some runs)."""
    result_of = lambda leg: ((needs.get(leg) or {}).get("result")) or "absent"
    promote = result_of("promote")
    if promote == "success":
        return []
    lines = [f"::error title=promote did not run to success::promote ended '{promote}', so no "
             "version/sha tag was written for this commit — every 'not found in ACR' below is a "
             "CONSEQUENCE of that, not a registry or push fault. Read promote's own result first "
             "(an incident or a lost runner reads cancelled/absent)."]
    for leg in LEGS[1:]:
        result = result_of(leg)
        if result in ("failure", "cancelled", "absent"):
            lines.append(f"::error title={leg} did not succeed::{leg} ended '{result}' — its staging "
                         "tag may never have been pushed, so promote had nothing to copy for it.")
    return lines


def self_test() -> int:
    ok = {leg: {"result": "success"} for leg in LEGS}
    cases = [
        ("every leg succeeded → silent", ok, 0, None),
        ("promote succeeded, a mirror leg skipped → silent (ACR's answer is the truth)",
         {**ok, "portal-image-mirror": {"result": "skipped"}}, 0, None),
        ("promote skipped → named first", {**ok, "promote": {"result": "skipped"}}, 1, "promote ended 'skipped'"),
        ("promote absent from needs → named as absent", {k: v for k, v in ok.items() if k != "promote"}, 1,
         "promote ended 'absent'"),
        ("a build leg cancelled and promote skipped → both, promote first",
         {**ok, "portal-image": {"result": "cancelled"}, "promote": {"result": "skipped"}}, 2,
         "promote ended 'skipped'"),
    ]
    failures = []
    # LOCKSTEP: LEGS == verify-images' needs (minus gate) — read from the workflow, never restated.
    workflow = Path(__file__).resolve().parent.parent / "workflows" / "main-cd.yml"
    block = re.search(r"^  verify-images:\n(?:    .*\n)*?    needs: \[([^\]]*)\]", workflow.read_text(encoding="utf-8"), re.M)
    declared = {n.strip() for n in block.group(1).split(",")} - {"gate"} if block else None
    if declared != set(LEGS):
        failures.append(f"LEGS {sorted(LEGS)} is out of lockstep with verify-images' needs {sorted(declared or [])}")
    for label, needs, count, first in cases:
        got = upstream_errors(needs)
        if len(got) != count or (first and first not in got[0]):
            failures.append(f"{label}: got {got}")
    if failures:
        print("✗ verify-images-upstream self-test:\n  " + "\n  ".join(failures))
        return 1
    print(f"✓ verify-images-upstream self-test: {len(cases)} case(s) — a skipped/absent promote is named "
          "first, a cancelled build leg is named, and a clean set prints nothing")
    return 0


def main(argv: list[str]) -> int:
    if argv[:1] == ["--self-test"]:
        return self_test()
    if len(argv) != 1:
        print("usage: verify-images-upstream.py '<toJSON(needs)>' | --self-test", file=sys.stderr)
        return 2
    try:
        needs = json.loads(argv[0] or "{}")
    except json.JSONDecodeError as exc:
        print(f"::warning::verify-images-upstream: unreadable needs JSON ({exc}); naming nothing")
        return 0
    for line in upstream_errors(needs if isinstance(needs, dict) else {}):
        print(line)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
