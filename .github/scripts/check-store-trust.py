#!/usr/bin/env python3
"""check-store-trust.py — a trusted run reads nothing from the shared CI store that a pull request could have written.

WHY (Systemorph/Memex#1287). Every job on the self-hosted runners mounts the artifact store
(`file:/ci-artifacts`) READ-WRITE, pull requests included, and no mount can tell them apart: a runner
pod exists before GitHub hands it a job, the runner user holds sudo, and the Docker set's privileged
`dind` sidecar is root on the node. A `pull_request` job of a same-repository branch controls its own
workflow file, so whatever its workflow says it may write anywhere on the share — under the key a
`push` run computes a moment later. A trusted run (any event but `pull_request`) is therefore safe
only when every byte it READS from the share is vouched for by something a pull request cannot make:

  * named artifacts   — the source run's SEALS (ci-run-artifacts.py): a GitHub artifact list only
                        that run can add to. The two shared actions must keep writing and reading them.
  * cache/<family>/   — either a TRUNK SIGNATURE (an Ed25519 key in a `main`-only environment,
                        ci_cache_signature.py), or the family is never READ on a trusted event.

This check holds both halves statically, so the regression is a red build rather than a silent hole:
a NEW `cache/<family>` on the share that is not declared in FAMILIES below is RED — whoever adds a
cross-run cache decides, here, how a trusted run trusts it — and a declared pull-request-only family
whose reading step lost its `pull_request` gate is RED.

What it cannot see: a step that reads the share through a path this scan does not recognise (a
variable assembled elsewhere). The seal and signature checks hold at RUN time whatever the scan saw.

  check-store-trust.py [--root DIR]     the check (exit 1 naming each finding)
  check-store-trust.py --self-test
"""
from __future__ import annotations

import argparse
import re
import sys
import tempfile
from pathlib import Path

# How a trusted run trusts each cache family on the shared store. `signed`: the reader verifies a trunk
# signature (named file). `pull-request-only`: (file, reading step's name) — that step must test the
# event and read only on `pull_request`.
FAMILIES: dict[str, tuple] = {
    "workspace-compile": ("signed", ".github/scripts/workspace-compile-cache.py"),
    "compile-check-verdicts": ("signed", ".github/scripts/compile-check.py"),
    "nodetype-compile": ("pull-request-only", ".github/workflows/node-repo-gate.yml",
                         'elif [ "${GITHUB_EVENT_NAME:-}" != pull_request ]; then'),
    "module-pack-tool": ("pull-request-only", ".github/workflows/node-repo-module-pack.yml",
                         'if [ "$GITHUB_EVENT_NAME" != pull_request ]; then'),
}

# The seal halves the two shared actions must keep (ci-run-artifacts.py holds what they mean).
ACTIONS = {
    ".github/actions/upload-artifact/action.yml": ("--seal-out", "steps.own.outputs.seal-name"),
    ".github/actions/download-artifact/action.yml": ("--seals-dir", "github.event_name != 'pull_request'"),
}

CACHE_RE = re.compile(r"(?<![\w.-])cache/([a-z0-9][a-z0-9-]*)/")


def scanned(root: Path) -> list[Path]:
    paths = sorted((root / ".github/workflows").glob("*.yml")) + sorted((root / ".github/actions").glob("*/action.yml"))
    return [p for p in paths if p.is_file()]


def check(root: Path) -> list[str]:
    findings: list[str] = []
    seen: dict[str, list[str]] = {}
    for path in scanned(root):
        for number, line in enumerate(path.read_text().splitlines(), 1):
            if line.lstrip().startswith("#"):
                continue
            for match in CACHE_RE.finditer(line):
                seen.setdefault(match.group(1), []).append(f"{path.relative_to(root)}:{number}")
    for family, where in sorted(seen.items()):
        if family not in FAMILIES:
            findings.append(f"cache/{family}/ on the shared store ({', '.join(where[:3])}) is not declared in "
                            "check-store-trust.py FAMILIES: say whether a trusted run verifies a trunk signature "
                            "on it or never reads it (Systemorph/Memex#1287)")
    for family, spec in FAMILIES.items():
        kind, file = spec[0], root / spec[1]
        if not file.is_file():
            if family in seen:
                findings.append(f"cache/{family}/ is declared {kind} by {spec[1]}, which does not exist")
            continue
        if kind == "pull-request-only" and spec[2] not in file.read_text():
            findings.append(f"cache/{family}/ is pull-request-only, but {spec[1]} no longer carries its gate "
                            f"`{spec[2]}` — a trusted run would read bytes a pull request wrote")
    for action, needles in ACTIONS.items():
        path = root / action
        text = path.read_text() if path.is_file() else ""
        for needle in needles:
            if needle not in text:
                findings.append(f"{action} lost `{needle}` — the seal half of the shared store's trust "
                                "(ci-run-artifacts.py: a trusted run reads only what its source run sealed)")
    return findings


def self_test() -> int:
    failures: list[str] = []

    def expect(label: str, ok: bool) -> None:
        print(("  ok   " if ok else "  FAIL ") + label)
        if not ok:
            failures.append(label)

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / ".github/workflows").mkdir(parents=True)
        for action, needles in ACTIONS.items():
            (root / action).parent.mkdir(parents=True, exist_ok=True)
            (root / action).write_text("\n".join(needles) + "\n")
        gate = root / FAMILIES["nodetype-compile"][1]
        gate.write_text(f"run: |\n  {FAMILIES['nodetype-compile'][2]}\n  d=$S/cache/nodetype-compile/x\n")
        expect("a declared, gated family passes", check(root) == [])
        wf = root / ".github/workflows/new.yml"
        wf.write_text("run: get $S/cache/brand-new/key\n")
        expect("an undeclared family is red", any("cache/brand-new/" in f for f in check(root)))
        wf.write_text("# a comment naming cache/brand-new/ reads nothing\n")
        expect("a comment is not a read", check(root) == [])
        gate.write_text("run: |\n  d=$S/cache/nodetype-compile/x\n")
        expect("a pull-request-only family that lost its gate is red",
               any("no longer carries its gate" in f for f in check(root)))
        gate.write_text(f"run: |\n  {FAMILIES['nodetype-compile'][2]}\n")
        (root / ".github/actions/upload-artifact/action.yml").write_text("no seal here\n")
        expect("an upload action that stopped sealing is red", any("--seal-out" in f for f in check(root)))
    print(f"check-store-trust self-test: {'FAILED ' + str(len(failures)) if failures else 'all green'}")
    return 1 if failures else 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--root", default=str(Path(__file__).resolve().parents[2]))
    ap.add_argument("--self-test", action="store_true")
    a = ap.parse_args()
    if a.self_test:
        return self_test()
    findings = check(Path(a.root))
    for finding in findings:
        print(f"::error title=Shared store trust::{finding}")
    if not findings:
        print("store trust: every cache family on the shared store is signed or pull-request-only; both "
              "artifact actions seal (Systemorph/Memex#1287)")
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
