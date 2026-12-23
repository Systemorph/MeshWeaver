#!/usr/bin/env python3
"""module-pack-batch.py — the module-pack lane's BATCHING of sub-minute matrix legs, and the
per-module bookkeeping that keeps a batch from becoming a coupling.

(The name on this first line is load-bearing: the module-pack lane fetches this file at the
caller's `build-logic-ref` (falling back to the exact loaded workflow SHA) and its `select` job
self-tests it on every run. The framework checkout remains independently pinned by `platform-ref`.)

WHY THIS EXISTS (measured 2026-09-05..12)
------------------------------------------
GitHub bills every job rounded UP to a whole minute. `node-repo-module-pack.yml` fanned out ONE
job per module, and most of those jobs were shorter than the unit they were billed in:

    MeshWeaver.Plugins  Module bundles / Module bundle   4,975 sampled legs, MEDIAN 1.1 min (p90 8.4)
    MeshWeaver.Plugins  Module bundles (parent legs)     1,385 legs,          MEDIAN 1.1 min
    MeshWeaver.Plugins  Module bundles / Module tests    2,935 legs,          MEDIAN 4.0 min (p90 8.2)

Whole-minute rounding on the sub-minute legs was ≈12 % of Plugins' bill (~4,700 billed minutes a
day) and 25–40 % in Reinsurance / SocialMedia, whose modules are smaller still. Every leg
also pays its own checkout, SDK install and cache restores before it does a second of module work.

So the lane now packs (and tests) N modules per leg — `batch-size`, default 6, hard cap 10 — as a
RUNNER-SHARING DEVICE and nothing more. The observable per-module semantics are unchanged, and
this script is what makes that structural rather than hoped-for:

  * `chunk`   — a DETERMINISTIC split: the selection sorted by module name, STRIPED into
                ceil(n/N) legs of ≤N (module i → leg i mod k; see `chunk` for why not contiguous).
                A selection of ≤N modules is ONE leg; a single-module repository sees exactly the
                job name, the `module-bundle-<module>` artifact and the receipts it saw before.
  * the state — one JSON file per leg, one record per module: the matrix entry, the facts each
                phase produced (version, ledger plan, compiler, bundle path, …) and a status. A
                phase that fails for ONE module marks THAT module failed with the phase and the
                reason, and every later phase skips it (`list --ok`); the sibling modules in the
                leg still pack, test, and — when the call publishes — POST their own bundle after
                their own suite, exactly as they did in a leg of their own.
  * `verdict` — the leg's LAST step: one status line per module, in the log and the job summary,
                and a non-zero exit when any module failed. The leg is red for the same reason a
                single-module leg was red, and `verify` (`All selected bundles built`) still
                accounts every module by its OWN receipt — a module that failed dropped none.

What this deliberately does NOT do: it never decides WHAT to build (that is node-repo-scope.py
and the ledger, upstream in `select`), never talks to the registry or the ledger itself, and
never hides a failure — `fail` prints a `::error` naming the module and the phase, and `verdict`
refuses to exit 0 over one.

    python3 module-pack-batch.py --self-test --workflow node-repo-module-pack.yml
    python3 module-pack-batch.py chunk --modules @selection.json --size 6 --github-output "$GITHUB_OUTPUT"
    python3 module-pack-batch.py --state S init --batch @batch.json
    python3 module-pack-batch.py --state S list --ok --where decision=build
    python3 module-pack-batch.py --state S set --module M version=1.2.3 floor=3.1.0
    python3 module-pack-batch.py --state S get --module M ledger.key
    python3 module-pack-batch.py --state S entry --module M --phase publish   # the WHOLE entry
    python3 module-pack-batch.py --state S fail --module M --phase test --reason "…"
    python3 module-pack-batch.py --state S slots --max 10 --where bundle!=
    python3 module-pack-batch.py --state S verdict --summary "$GITHUB_STEP_SUMMARY"
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
import tempfile
from pathlib import Path

# The hard cap on `batch-size`. It is a LITERAL the workflow shares: the bundle artifact
# `module-bundle-<module>` is a per-module NAME every caller's `module-artifacts` pattern and
# every ledger record depends on, and `actions/upload-artifact` uploads one name per step — so
# the lane unrolls exactly this many upload slots, and a batch may never hold more modules.
MAX_BATCH_SIZE = 10
DEFAULT_BATCH_SIZE = 6
# Job names are display text; past this the list is cut and the count says how many are hidden.
LABEL_MAX = 160
# The phases a module can fail in — the ledger's own vocabulary (module-build-ledger.py).
PHASES = ("compile", "workspace", "pack", "test", "publish")


def die(msg: str) -> None:
    # 🚨 stderr, never stdout: every reading subcommand's stdout is a DATA channel the lane pipes
    # (`bk entry … | jq`) or captures (`PACKAGE="$(bk get …)"`). A diagnostic printed there is eaten
    # by the consumer — the stand-down step's `jq` swallowed it and answered `parse error`, naming
    # nothing — or assigned into the variable as if it were the value. The sibling lane scripts
    # (module-build-ledger.py, module-build-key.py) already write their `::error::` to stderr, which
    # the runner annotates and the log shows either way.
    print(f"::error::{msg}", file=sys.stderr)
    sys.exit(1)


def load_json_arg(value: str):
    """`@file` reads the file; anything else is inline JSON."""
    text = Path(value[1:]).read_text(encoding="utf-8") if value.startswith("@") else value
    return json.loads(text or "null")


# ── chunking ───────────────────────────────────────────────────────────────────────────────────

def batch_id(modules: list[str], index: int, total: int) -> str:
    """The artifact-name suffix of a batch: the module itself for a singleton (so a single-module
    repository's artifact names are byte-identical to before batching), else `batch-i-of-k`."""
    if len(modules) == 1:
        return modules[0]
    return f"batch-{index}-of-{total}"


def batch_label(modules: list[str], index: int, total: int, label_max: int = LABEL_MAX) -> str:
    """The job's display name inside `Module bundle (…)` / `Module tests (…)`. A singleton is the
    module name, unchanged; a batch names every module it carries, cut with a count when long."""
    if len(modules) == 1:
        return modules[0]
    head = f"batch {index}/{total}: "
    names = ", ".join(modules)
    if len(head) + len(names) <= label_max:
        return head + names
    shown: list[str] = []
    for m in modules:
        candidate = ", ".join(shown + [m])
        if len(head) + len(candidate) + len(f", … +{len(modules) - len(shown) - 1} more") > label_max:
            break
        shown.append(m)
    if not shown:
        shown = [modules[0]]
    hidden = len(modules) - len(shown)
    return head + ", ".join(shown) + (f", … +{hidden} more" if hidden else "")


def parse_solo(value: str | None) -> set[str]:
    """`solo-modules` is free text from a workflow input: module names separated by whitespace
    and/or commas. Empty (the default) means no module is set apart."""
    if not value:
        return set()
    return {tok for tok in re.split(r"[\s,]+", value) if tok}


def chunk(entries: list[dict], size: int, label_max: int = LABEL_MAX,
          solo: set[str] | None = None) -> list[dict]:
    """Sort by module name, then STRIPE into ceil(n/size) legs of ≤size: module i goes to leg
    i mod k. Deterministic — the same selection always yields the same legs with the same ids,
    whatever order the selector emitted it in — and balanced (leg sizes differ by at most one).

    Striped rather than cut into contiguous runs on purpose: alphabetical neighbours are usually
    a FAMILY (MeshWeaver.AI, MeshWeaver.AI.Anthropic, MeshWeaver.AI.OpenAI, …) whose suite cost is
    correlated, and every job is hard-cut at 45 minutes — six p90 (8.2 min) suites in one leg
    would be 49. Spreading a family over the legs is the one thing a chunker with no duration
    data can do about that; the `batch-size` input is the other.

    `solo` (the caller's `solo-modules` input) is the third: a module named there that IS in the
    selection gets a leg of its own — id and label are the module, exactly the singleton shape —
    and those legs come FIRST in the matrix so the heaviest suites start earliest; the remaining
    modules are striped as before. Measured 2026-09-12 on MeshWeaver.Plugins#1736: MeshWeaver.AI
    (1,992 tests, 2.5 min of suite + its own compile) was ~6 of the 8.6 min of the leg it shared
    with five modules whose suites run in seconds. A solo name that is NOT in the selection is
    simply not there — the selection is incremental, and an absent module is the normal case,
    never an error.
    """
    if not isinstance(size, int) or size < 1 or size > MAX_BATCH_SIZE:
        raise ValueError(f"batch-size must be an integer from 1 to {MAX_BATCH_SIZE}, got {size!r}")
    names = [e.get("module") for e in entries]
    if any(not isinstance(n, str) or not n for n in names):
        raise ValueError("every matrix entry must carry a non-empty `module`")
    if len(set(names)) != len(names):
        dup = sorted({n for n in names if names.count(n) > 1})
        raise ValueError(f"the selection names a module twice: {', '.join(dup)}")
    solo = solo or set()
    ordered = sorted(entries, key=lambda e: e["module"])
    apart = [e for e in ordered if e["module"] in solo]
    shared = [e for e in ordered if e["module"] not in solo]
    striped = -(-len(shared) // size) if shared else 0
    runs = [[e] for e in apart] + [shared[j::striped] for j in range(striped)]
    total = len(runs)
    out = []
    for i, run in enumerate(runs, start=1):
        mods = [e["module"] for e in run]
        out.append({
            "id": batch_id(mods, i, total),
            "index": i,
            "total": total,
            "label": batch_label(mods, i, total, label_max),
            "modules": mods,
            "entries": run,
        })
    return out


# ── the per-leg state ──────────────────────────────────────────────────────────────────────────

class State:
    def __init__(self, path: Path) -> None:
        self.path = path
        self.doc: dict = {"order": [], "modules": {}}

    def load(self) -> "State":
        if not self.path.is_file():
            die(f"no batch state at {self.path} — the leg's first step (`init`) did not run, so "
                "nothing below it can say which modules it owns. Refusing to guess.")
        self.doc = json.loads(self.path.read_text(encoding="utf-8"))
        return self

    def save(self) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        tmp = self.path.with_suffix(".tmp")
        tmp.write_text(json.dumps(self.doc, indent=1, sort_keys=True), encoding="utf-8")
        os.replace(tmp, self.path)

    def init(self, entries: list[dict]) -> None:
        names = [e.get("module") for e in entries]
        if any(not isinstance(n, str) or not n for n in names):
            die("every entry of the batch must carry a non-empty `module`")
        if len(set(names)) != len(names):
            die("the batch names a module twice — the chunker refuses that, so this is not its output")
        self.doc = {"order": names, "modules": {
            e["module"]: {"entry": e, "status": "ok", "phase": "", "reason": "", "facts": {}}
            for e in entries}}

    def record(self, module: str) -> dict:
        rec = self.doc["modules"].get(module)
        if rec is None:
            die(f"module `{module}` is not in this leg's batch ({', '.join(self.doc['order']) or '<empty>'})")
        return rec

    def entry_of(self, module: str, phase: str) -> dict:
        """The WHOLE matrix entry for one module — the object the selection built and the scope
        script reads (package/module/project/…).

        🚨 `get` cannot answer this, and must never be asked to: it resolves a fact, else a dotted
        path **INSIDE** the entry, so the key `entry` asks for a field named `entry` inside the
        matrix entry. No matrix entry carries one, so `get … entry` answered its `--default` for
        every module, on every runner, deterministically (#4140). There is no default here: an
        entry this leg does not hold is a red naming the module and the phase, because every reader
        downstream needs the package/module/project it names and can only refuse without them."""
        rec = self.record(module)
        e = rec["entry"]
        if not isinstance(e, dict) or not e:
            die(f"module `{module}` carries no matrix entry in this leg's state (needed in phase "
                f"`{phase}`) — `init` stored {json.dumps(e)} for it, which names no package, module "
                "or project. Nothing downstream can decide anything from that, so this is a red "
                "here rather than an empty object handed on as if it were an answer.")
        return e

    def get(self, module: str, key: str, default: str = "") -> str:
        """A fact this leg recorded, else a field of the matrix entry (dotted path allowed, e.g.
        `ledger.key`). Booleans print as `true`/`false`; null and absent print as the default.

        🚨 A FIELD, never the entry itself — `get … entry` walks INTO the entry looking for a field
        called `entry` and silently answers the default (#4140). Use `entry_of` for the whole one."""
        rec = self.record(module)
        if key in rec["facts"]:
            return rec["facts"][key]
        node = rec["entry"]
        for part in key.split("."):
            if isinstance(node, dict) and part in node:
                node = node[part]
            else:
                return default
        if node is None:
            return default
        if isinstance(node, bool):
            return "true" if node else "false"
        if isinstance(node, (dict, list)):
            return json.dumps(node, sort_keys=True)
        return str(node)

    def matches(self, module: str, where: list[str]) -> bool:
        for cond in where:
            if "!=" in cond:
                k, v = cond.split("!=", 1)
                if self.get(module, k) == v:
                    return False
            elif "=" in cond:
                k, v = cond.split("=", 1)
                if self.get(module, k) != v:
                    return False
            else:
                die(f"--where wants key=value or key!=value, got {cond!r}")
        return True

    def select(self, ok: bool | None, where: list[str]) -> list[str]:
        out = []
        for m in self.doc["order"]:
            rec = self.doc["modules"][m]
            if ok is True and rec["status"] != "ok":
                continue
            if ok is False and rec["status"] != "failed":
                continue
            if self.matches(m, where):
                out.append(m)
        return out


# ── commands ───────────────────────────────────────────────────────────────────────────────────

def cmd_chunk(a: argparse.Namespace) -> int:
    entries = load_json_arg(a.modules) or []
    if not isinstance(entries, list):
        die("--modules must be a JSON array of matrix entries")
    try:
        size = int(a.size)
    except ValueError:
        die(f"inputs.batch-size is {a.size!r}, which is not an integer. The only values are 1 to "
            f"{MAX_BATCH_SIZE} (default {DEFAULT_BATCH_SIZE}). A batch size that cannot be read "
            "must never resolve to 'one leg per module' quietly, nor to one giant leg.")
    solo = parse_solo(a.solo)
    try:
        batches = chunk(entries, size, a.label_max, solo)
    except ValueError as exc:
        die(str(exc))
    count = len(batches)
    per = ", ".join(f"{b['id']} ({len(b['modules'])})" for b in batches) or "<none>"
    apart = sorted(m for m in solo if any(e.get("module") == m for e in entries))
    solo_note = f"; solo: {', '.join(apart)}" if apart else (f"; solo-modules named {', '.join(sorted(solo))} — none selected" if solo else "")
    print(f"batch-size {size}: {len(entries)} module(s) -> {count} leg(s): {per}{solo_note}")
    for b in batches:
        print(f"  {b['id']}: {', '.join(b['modules'])}")
    if a.github_output:
        with open(a.github_output, "a", encoding="utf-8") as fh:
            fh.write(f"{a.prefix}batches={json.dumps(batches, separators=(',', ':'))}\n")
            fh.write(f"{a.prefix}batch-count={count}\n")
    else:
        print(json.dumps({"batches": batches, "count": count}))
    return 0


def state_of(a: argparse.Namespace) -> State:
    if not a.state:
        die("--state <file> is required before this subcommand")
    return State(Path(a.state))


def cmd_init(a: argparse.Namespace) -> int:
    batch = load_json_arg(a.batch)
    entries = batch.get("entries") if isinstance(batch, dict) else batch
    if not isinstance(entries, list) or not entries:
        die("init wants the matrix batch object (with `entries`) or a non-empty entries array")
    st = state_of(a)
    st.init(entries)
    st.save()
    label = batch.get("label") if isinstance(batch, dict) else ""
    print(f"this leg owns {len(entries)} module(s){' — ' + label if label else ''}:")
    for m in st.doc["order"]:
        e = st.doc["modules"][m]["entry"]
        print(f"  • {m}  (package {e.get('package', '?')}, build {e.get('build') or 'sdk'})")
    return 0


def cmd_list(a: argparse.Namespace) -> int:
    st = state_of(a).load()
    ok = True if a.ok else (False if a.failed else None)
    for m in st.select(ok, a.where or []):
        print(m)
    return 0


def cmd_get(a: argparse.Namespace) -> int:
    st = state_of(a).load()
    print(st.get(a.module, a.key, a.default))
    return 0


def cmd_entry(a: argparse.Namespace) -> int:
    """The whole matrix entry for one module, as JSON — the only reader of it. `--phase` names the
    phase that needs it so a missing entry reds where the ledger can say what stopped."""
    if a.phase not in PHASES:
        die(f"--phase must be one of {', '.join(PHASES)} (the ledger's vocabulary), got {a.phase!r}")
    st = state_of(a).load()
    print(json.dumps(st.entry_of(a.module, a.phase), sort_keys=True, separators=(",", ":")))
    return 0


def cmd_set(a: argparse.Namespace) -> int:
    st = state_of(a).load()
    rec = st.record(a.module)
    for pair in a.pairs:
        if "=" not in pair:
            die(f"set wants KEY=VALUE, got {pair!r}")
        k, v = pair.split("=", 1)
        if not k:
            die(f"set wants a non-empty key, got {pair!r}")
        rec["facts"][k] = v
    st.save()
    return 0


def cmd_fail(a: argparse.Namespace) -> int:
    st = state_of(a).load()
    rec = st.record(a.module)
    if a.phase not in PHASES:
        die(f"--phase must be one of {', '.join(PHASES)} (the ledger's vocabulary), got {a.phase!r}")
    if rec["status"] == "failed":
        # First failure wins: the phase a follower should read is the one that stopped the module.
        print(f"{a.module}: already failed in {rec['phase']} — keeping that verdict "
              f"(this later failure in {a.phase}: {a.reason})")
        return 0
    rec["status"] = "failed"
    rec["phase"] = a.phase
    rec["reason"] = a.reason
    st.save()
    # 🚨 MODULE_PACK_FAIL_LOG_ONLY=1: the CALLER annotates this failure itself, by name, within the
    # step's ten `::error` slots (the test steps' name-failing-tests.py — one annotation per red
    # suite, or one naming the rest). An `::error` here too would spend a slot per red suite before
    # the failing tests are named: six red suites → twelve, the last names dropped by GitHub. The
    # verdict is recorded either way and the leg's `verdict` step still reds it.
    if os.environ.get("MODULE_PACK_FAIL_LOG_ONLY") == "1":
        print(f"Module {a.module} failed ({a.phase}): {a.reason}")
    else:
        print(f"::error title=Module {a.module} failed ({a.phase})::{a.reason}")
    return 0


def cmd_slots(a: argparse.Namespace) -> int:
    st = state_of(a).load()
    mods = st.select(True, a.where or [])
    if len(mods) > a.max:
        die(f"{len(mods)} modules for {a.max} slots — the chunker caps a batch at {MAX_BATCH_SIZE} "
            "and the lane unrolls that many upload steps; this leg holds more than either.")
    lines = [f"{a.prefix}s{i}={mods[i - 1] if i <= len(mods) else ''}" for i in range(1, a.max + 1)]
    if a.github_output:
        with open(a.github_output, "a", encoding="utf-8") as fh:
            fh.write("\n".join(lines) + "\n")
    else:
        print("\n".join(lines))
    print(f"{len(mods)} of {a.max} slot(s) filled: {', '.join(mods) or '<none>'}")
    return 0


def cmd_paths(a: argparse.Namespace) -> int:
    """A JSON object module -> fact, for the modules that carry it. One expression for every step
    that reads the same fact (the bundle path the hand-over, the staging and the receipt share)."""
    st = state_of(a).load()
    out = {m: st.get(m, a.key) for m in st.select(True, a.where or []) if st.get(m, a.key)}
    print(json.dumps(out, sort_keys=True, separators=(",", ":")))
    return 0


def cmd_verdict(a: argparse.Namespace) -> int:
    st = state_of(a).load()
    rows = []
    failed = 0
    for m in st.doc["order"]:
        rec = st.doc["modules"][m]
        if rec["status"] == "ok":
            detail = ", ".join(f"{k}: {v}" for k, v in sorted(rec["facts"].items())
                               if k in ("version", "decision", "compiler", "tests", "publication"))
            rows.append((m, "✅ ok", detail))
        else:
            failed += 1
            rows.append((m, f"❌ failed in {rec['phase']}", rec["reason"]))
    width = max((len(m) for m, _, _ in rows), default=6)
    print(f"leg verdict — {len(rows) - failed} ok, {failed} failed:")
    for m, status, detail in rows:
        print(f"  {m.ljust(width)}  {status}  {detail}")
    if a.summary:
        with open(a.summary, "a", encoding="utf-8") as fh:
            fh.write(f"### Module legs in this batch — {len(rows) - failed} ok, {failed} failed\n\n")
            fh.write("| module | status | detail |\n|---|---|---|\n")
            for m, status, detail in rows:
                fh.write(f"| `{m}` | {status} | {detail.replace('|', '\\|')} |\n")
            fh.write("\n")
    if failed:
        print(f"::error title=Batch leg red::{failed} of {len(rows)} module(s) in this leg failed — "
              "each is named above with its phase; the others completed independently.")
        return 1
    return 0


# ── self-test ──────────────────────────────────────────────────────────────────────────────────

def workflow_script_ownership_problems(workflow: str) -> list[str]:
    """Keep lane orchestration on build-logic-ref and compilation on platform-ref.

    The two refs deliberately move independently. The 2026-09-12 batching rollout put this helper
    in a new lane while `pack` and `tests` still invoked it from the older platform checkout; every
    module-test batch then failed before its first suite. The caller passes the exact reusable
    workflow identified by `job.workflow_sha`, so this checks the YAML GitHub loaded rather than a
    copy beside either independently moving checkout.
    """
    problems: list[str] = []
    boundaries: dict[str, str | None] = {
        "select": "prepare",
        "prepare": "build-workspace",
        "build-workspace": "pack",
        "pack": "tests-build",
        "tests-build": "tests",
        "tests": "verify",
        "verify": None,
    }
    blocks: dict[str, str] = {}
    for job, next_job in boundaries.items():
        start_marker = f"\n  {job}:\n"
        end_marker = f"\n  {next_job}:\n" if next_job else None
        if start_marker not in workflow or (end_marker and end_marker not in workflow):
            problems.append(f"cannot find the {job} job boundary")
            continue
        block = workflow.split(start_marker, 1)[1]
        if end_marker:
            block = block.split(end_marker, 1)[0]
        blocks[job] = block
        steps = block.split("\n      - ")
        logic_ref = ("ref: ${{ inputs.build-logic-ref || steps.workflow.outputs.sha }}"
                     if job == "select"
                     else "ref: ${{ needs.select.outputs.build-logic-ref }}")
        platform_checkouts = [
            step for step in steps
            if "uses: actions/checkout@" in step
            and "repository: Systemorph/MeshWeaver" in step
            and "ref: ${{ inputs.platform-ref }}" in step
            and "path: meshweaver" in step
        ]
        logic_checkouts = [
            step for step in steps
            if "uses: actions/checkout@" in step
            and "repository: Systemorph/MeshWeaver" in step
            and logic_ref in step
            and "\n          path: build-logic\n" in f"\n{step}\n"
            and (job == "select" or "sparse-checkout: .github/scripts" in step)
        ]
        expected_platform = 1 if job in {"prepare", "pack", "tests-build", "tests"} else 0
        if len(platform_checkouts) != expected_platform:
            problems.append(f"{job} needs exactly {expected_platform} platform-ref checkout(s) at meshweaver")
        if len(logic_checkouts) != 1:
            problems.append(f"{job} needs exactly one build-logic-ref checkout at build-logic")
        elif job == "build-workspace" and "if: always()" not in logic_checkouts[0]:
            problems.append("build-workspace must fetch ledger tooling after a failed compiler step")
        elif job == "verify" and "if: needs.select.result == 'success'" not in logic_checkouts[0]:
            problems.append("verify must not resolve an empty tooling ref when select itself failed")
        declaration = ("MODULE_PACK_BATCH: ${{ github.workspace }}"
                        "/build-logic/.github/scripts/module-pack-batch.py")
        expected_declarations = 1 if job in {"select", "pack", "tests"} else 0
        if block.count(declaration) != expected_declarations:
            problems.append(
                f"{job} must declare its batching helper exactly {expected_declarations} time(s) from build-logic"
            )
        if "meshweaver/.github/scripts/module-pack-batch.py" in block:
            problems.append(f"{job} invokes the batching helper from platform-ref")
        required_calls = 3 if job == "select" else (2 if job in {"pack", "tests"} else 0)
        if required_calls and block.count('"$MODULE_PACK_BATCH"') < required_calls:
            problems.append(f"{job} does not drive its batch through MODULE_PACK_BATCH")
        if job == "select":
            workflow_checkouts = [
                step for step in steps
                if "uses: actions/checkout@" in step
                and "repository: ${{ steps.workflow.outputs.repository }}" in step
                and "ref: ${{ steps.workflow.outputs.sha }}" in step
                and "path: lane-definition" in step
                and "sparse-checkout: .github/workflows" in step
            ]
            if len(workflow_checkouts) != 1:
                problems.append("select must check out the exact job.workflow_sha at lane-definition")
            if block.count("JOB_CONTEXT: ${{ toJSON(job) }}") != 1:
                problems.append("select must resolve the reusable workflow from the job context")
            if ".workflow_repository // empty" not in block or ".workflow_sha // empty" not in block:
                problems.append("select must read both reusable-workflow identity fields")
            if ('echo "repository=$repository" >> "$GITHUB_OUTPUT"' not in block
                    or 'echo "sha=$sha" >> "$GITHUB_OUTPUT"' not in block):
                problems.append("select must expose the validated job workflow identity to checkout")
            resolved_logic = ("build-logic-ref: "
                              "${{ inputs.build-logic-ref || steps.workflow.outputs.sha }}")
            if block.count(resolved_logic) != 1:
                problems.append("select must expose one exact build-logic ref to downstream jobs")
            executing = ("EXECUTING_WORKFLOW: ${{ github.workspace }}"
                         "/lane-definition/.github/workflows/node-repo-module-pack.yml")
            if block.count(executing) != 1:
                problems.append("select must name the exact checked-out reusable workflow once")
            if block.count("JOB_WORKFLOW_SHA: ${{ steps.workflow.outputs.sha }}") != 1:
                problems.append("select must pass job.workflow_sha to its checkout verification")
            if "git -C lane-definition rev-parse HEAD" not in block:
                problems.append("select must verify the workflow checkout resolved job.workflow_sha")
            compatibility_contract = (
                '[ -f "$MODULE_PACK_BATCH" ]',
                'python3 "$MODULE_PACK_BATCH" --help > "$helper_help"',
                "grep -q -- '--workflow' \"$helper_help\"",
            )
            if any(fragment not in block for fragment in compatibility_contract):
                problems.append("select must fail clearly when an explicit tooling ref lacks the loaded workflow's helper contract")
            exact_self_test = ('python3 "$MODULE_PACK_BATCH" --self-test '
                               '--workflow "$EXECUTING_WORKFLOW"')
            if block.count(exact_self_test) != 1:
                problems.append("select must self-test the exact workflow that defines the job")
            elif max(block.find(part) for part in compatibility_contract) > block.find(exact_self_test):
                problems.append("select must validate the helper contract before invoking the exact workflow self-test")
            if "meshweaver/.github/scripts/" in block:
                problems.append("select invokes lane orchestration from the platform checkout")

    # Every script that implements this reusable workflow moves with the workflow. Only the two
    # scripts that interpret the platform itself stay on platform-ref: the SemVer floor comparator
    # is pinned against the runtime implementation, and module-owned-platform measures that exact
    # platform's shipped assembly set. This allow-list makes the audit executable: a new
    # meshweaver/.github/scripts consumer is a failure until its ownership is chosen deliberately.
    platform_scripts = re.findall(r"meshweaver/\.github/scripts/([A-Za-z0-9_.-]+)", workflow)
    expected_platform_scripts = {
        "check-module-platform-floor.py": 1,
        "module-owned-platform.sh": 3,
    }
    actual_platform_scripts = {name: platform_scripts.count(name) for name in set(platform_scripts)}
    if actual_platform_scripts != expected_platform_scripts:
        problems.append(
            "platform-ref script consumers must be exactly the floor comparator once and "
            f"module-owned-platform three times (found {actual_platform_scripts})"
        )

    orchestration_scripts = (
        "acr-login.sh",
        "module-build-key.py",
        "module-build-ledger.py",
        "module-pack-batch.py",
        "node-repo-pack-verify.py",
        "node-repo-publication-base.py",
        "node-repo-publication-reuse.py",
        "node-repo-scope.py",
        "workspace-build-verify.py",
    )
    for script in orchestration_scripts:
        if f"meshweaver/.github/scripts/{script}" in workflow:
            problems.append(f"lane orchestration {script} is invoked from platform-ref")

    build_workspace = blocks.get("build-workspace", "")
    login_checkout = (
        "ref: ${{ needs.select.outputs.build-logic-ref }}\n"
        "          path: build-logic-login\n"
        "          sparse-checkout: .github/scripts/acr-login.sh"
    )
    if build_workspace.count(login_checkout) != 1:
        problems.append("build-workspace must fetch its pre-build ACR helper from the resolved tooling ref")
    if build_workspace.count("rm -rf build-logic-login") != 1:
        problems.append("build-workspace must remove the pre-build tooling checkout before mounting the source tree")

    required_tool_paths = {
        "prepare": ("build-logic/.github/scripts/acr-login.sh",),
        "build-workspace": (
            "build-logic-login/.github/scripts/acr-login.sh",
            "build-logic/.github/scripts/workspace-build-verify.py",
            "build-logic/.github/scripts/module-build-ledger.py",
        ),
        "pack": (
            "build-logic/.github/scripts/module-build-ledger.py",
            "build-logic/.github/scripts/node-repo-scope.py",
        ),
        "tests": ("build-logic/.github/scripts/module-build-ledger.py",),
        "verify": ("build-logic/.github/scripts/node-repo-pack-verify.py",),
    }
    for job, paths in required_tool_paths.items():
        block = blocks.get(job, "")
        for path in paths:
            if path not in block:
                problems.append(f"{job} must invoke {path} from the resolved tooling checkout")
    return problems


def workflow_entry_handover_problems(workflow: str) -> list[str]:
    """The scope script that decides publish-newest-only is fed the WHOLE matrix entry, and `get`
    cannot produce one (#4140).

    `get` resolves a fact, else a DOTTED PATH **INSIDE** `rec["entry"]`, so the key `entry` asks for
    a field NAMED `entry` inside the matrix entry — which no matrix entry carries. It therefore
    answered its `--default` for every module, on every runner, deterministically; with
    `--default '{}'` the stand-down step handed `node-repo-scope.py` an empty object, the scope
    script refused it (`matrix entry missing package/module/project: {}`), and "cannot tell never
    publishes" stood every module of every batch down. The whole entry has exactly one reader — the
    `entry` subcommand, which reds naming the module and the phase instead of inventing a value.
    """
    problems: list[str] = []
    for module, key in re.findall(r"bk get --module (\S+) ([A-Za-z0-9_.]+)", workflow):
        if key == "entry" or key.startswith("entry."):
            problems.append(
                f"`bk get --module {module} {key}` asks `get` for the matrix entry itself, but `get` "
                "walks a dotted path INSIDE the entry — that key resolves nothing and silently "
                "answers the --default. Read the whole entry with `bk entry --module … --phase …`."
            )
    contract = 'python3 "$MODULE_PACK_BATCH" entry --help'
    if workflow.count(contract) != 1:
        problems.append(
            "select must preflight the `entry` subcommand on the RESOLVED helper (`python3 "
            '"$MODULE_PACK_BATCH" entry --help`) before the lane can reach the stand-down step. An '
            "explicit build-logic-ref may pin a helper OLDER than this workflow; without the "
            "preflight that surfaces as `invalid choice: 'entry'` once per module, inside a "
            "subshell whose recorded reason names neither the subcommand nor the helper."
        )
    handover = ('bk entry --module "$MODULE" --phase publish '
                "| jq '[.]' > \"$RUNNER_TEMP/mods/$MODULE/newer-entry.json\"")
    if workflow.count(handover) != 1:
        problems.append(
            "publish-newest-only must build its scope input from the whole matrix entry exactly "
            "once, through `bk entry --module \"$MODULE\" --phase publish` — and with NO default: a "
            "module whose entry is missing is a red naming it, never an empty object handed to "
            "node-repo-scope.py."
        )
    return problems


WITHHOLD_PLAN = 'withheld=true; need_publish=false'
WITHHOLD_MATCH = ('grep -qxF "$(bk get --module "$MODULE" package)" "$RUNNER_TEMP/publish-withhold.txt"')
WITHHOLD_PUBLISHED = '[ "$NEWER" != true ] && [ "$WITHHELD" != true ]; then PUBLISHED=true; fi'
WITHHOLD_RECEIPT = 'elif [ "$WITHHELD" = true ]; then PUBLICATION=withheld'
WITHHOLD_STAGED = ('elif [ "$WITHHELD" = "true" ]; then\n'
                   '                reason="no hand-over owed: the caller withholds package')


def workflow_publish_withhold_problems(workflow: str) -> list[str]:
    """`publish-withhold` holds a package back from the hand-over, and ONLY from the hand-over.

    A caller whose publication is decided per package (MeshWeaver.Plugins: an unsettled lock or an
    unstamped platform floor holds back its own dependency network, never the whole tree) names the
    packages this run must not hand over. The lane's part is three lines, and each one failing
    silently is a different defect: the plan must turn the hand-over off for the module (or a
    package the caller withheld is published), it must match the entry's `package` EXACTLY (a
    substring match withholds `AI.Codex` for `AI`, or publishes `Store` for `Stor`), and the receipt
    must neither claim a publication that did not happen nor leave the reason to be inferred.
    """
    problems: list[str] = []
    if len(re.findall(r"^      publish-withhold:$", workflow, re.M)) != 1:
        problems.append("the lane declares no `publish-withhold` input (exactly one is expected) — a caller "
                        "passing it would be refused as an unexpected input, or worse, silently ignored")
    if workflow.count("PUBLISH_WITHHOLD: ${{ inputs.publish-withhold }}") != 1:
        problems.append("the plan step does not read `inputs.publish-withhold` exactly once")
    if workflow.count(WITHHOLD_MATCH) != 1:
        problems.append("the plan step must match a withheld name against the entry's `package` as a WHOLE "
                        "LINE (`grep -qxF`), exactly once — a looser match withholds or publishes a neighbour")
    if workflow.count(WITHHOLD_PLAN) != 1:
        problems.append("the plan step must turn the hand-over off for a withheld module "
                        f"(`{WITHHOLD_PLAN}`), exactly once — otherwise the caller's withheld package is published")
    if workflow.count(WITHHOLD_PUBLISHED) != 1:
        problems.append("the receipt must not say `published: true` for a withheld module")
    if workflow.count(WITHHOLD_RECEIPT) != 1:
        problems.append("the receipt must name the reason (`publication: withheld`) — a withheld module must "
                        "never read as `direct`, `staged` or `superseded`")
    if workflow.count(WITHHOLD_STAGED) != 1:
        problems.append("the STAGED record of a withheld module must state its own reason (the caller withholds "
                        "the package) before the ledger branch — otherwise the publication lane prints 'the module "
                        "build ledger already serves this key' for a key no registry serves")
    return problems


FLOOR_IS_BUILT_SET = 'if [ -n "${PLATFORM_VERSION:-}" ]; then floor="$PLATFORM_VERSION"; fi\n'
FLOOR_FACT = 'bk set --module "$MODULE" "version=$version" "floor=$floor"'


def workflow_bundle_floor_problems(workflow: str) -> list[str]:
    """A bundle's floor is the platform set its bytes were COMPILED against, not the older one declared.

    `content.minMeshVersion` names the set an earlier run verified. A run that compiles on a newer image
    and packs the declared floor tells an instance between the two sets that the bundle is made for it.
    The raise must come AFTER the satisfiability check (which judges the DECLARED floor) and BEFORE the
    fact the packer and the manifest inspection both read.
    """
    check = workflow.find('--package "$PACKAGE" --floor "$floor" --platform-version "$platform"')
    raised = workflow.find(FLOOR_IS_BUILT_SET)
    fact = workflow.find(FLOOR_FACT)
    if workflow.count(FLOOR_IS_BUILT_SET) != 1 or workflow.count(FLOOR_FACT) != 1:
        return ["the pack step must raise the bundle's floor to the platform image it compiles against, exactly "
                f"once (`{FLOOR_IS_BUILT_SET.strip()}`), and record one `floor` fact"]
    if not 0 <= check < raised < fact:
        return ["the floor must be raised after the declared floor is checked and before the `floor` fact is "
                "recorded — otherwise the check judges the raised value, or the bundle carries the declared one"]
    return []


def self_test(workflow_path: Path | None = None) -> int:
    import subprocess

    failures: list[str] = []

    def check(name: str, ok: bool, detail: str = "") -> None:
        print(f"  {'ok  ' if ok else 'FAIL'} {name}" + (f" — {detail}" if detail and not ok else ""))
        if not ok:
            failures.append(name)

    def entry(m: str, **kw) -> dict:
        return {"package": m.split(".")[-1], "module": m, "project": f"src/{m}/{m}.csproj", **kw}

    print("== workflow: orchestration ref and platform ref stay separate")
    # Older pinned reusable workflows call `--self-test` without `--workflow`; retain that fallback
    # while current lanes pass the exact `job.workflow_sha` checkout explicitly. Dropping the
    # fallback would make an old lane fetch a new helper and fail before it could migrate.
    workflow_path = workflow_path or (
        Path(__file__).resolve().parents[1] / "workflows" / "node-repo-module-pack.yml"
    )
    if not workflow_path.is_file():
        check("the reusable workflow to inspect is present", False, str(workflow_path))
    else:
        workflow = workflow_path.read_text(encoding="utf-8")
        problems = workflow_script_ownership_problems(workflow)
        check("every lane job keeps workflow tooling and platform semantics on their owning refs",
              not problems, "; ".join(problems))
        wrong_ref = workflow.replace(
            "ref: ${{ needs.select.outputs.build-logic-ref }}\n          path: build-logic",
            "ref: ${{ inputs.platform-ref }}\n          path: build-logic",
            1,
        )
        check("the ownership guard catches a helper checkout moved onto platform-ref",
              bool(workflow_script_ownership_problems(wrong_ref)))
        wrong_default = workflow.replace(
            "ref: ${{ inputs.build-logic-ref || steps.workflow.outputs.sha }}\n          path: build-logic",
            "ref: ${{ inputs.build-logic-ref || inputs.platform-ref }}\n          path: build-logic",
            1,
        )
        check("the ownership guard catches the default tooling ref coupled to platform-ref",
              bool(workflow_script_ownership_problems(wrong_default)))
        wrong_workflow_ref = workflow.replace(
            "ref: ${{ steps.workflow.outputs.sha }}\n          path: lane-definition",
            "ref: ${{ inputs.build-logic-ref || inputs.platform-ref }}\n          path: lane-definition",
            1,
        )
        check("the ownership guard catches executing-workflow evidence moved onto another ref",
              bool(workflow_script_ownership_problems(wrong_workflow_ref)))
        wrong_path = workflow.replace(
            'python3 "$MODULE_PACK_BATCH" --self-test --workflow "$EXECUTING_WORKFLOW"',
            "python3 meshweaver/.github/scripts/module-pack-batch.py",
            1,
        )
        check("the ownership guard catches select invoking the platform checkout",
              bool(workflow_script_ownership_problems(wrong_path)))
        no_contract = workflow.replace(
            "          grep -q -- '--workflow' \"$helper_help\" || { echo \"::error::the resolved build-logic ref carries a module-pack-batch.py without the required --workflow contract. This workflow validates the exact YAML GitHub loaded; move an explicit build-logic-ref to a compatible commit, or omit it to use job.workflow_sha.\"; exit 1; }\n",
            "",
            1,
        )
        check("the ownership guard catches a missing explicit-tooling compatibility preflight",
              bool(workflow_script_ownership_problems(no_contract)))
        split_ledger = workflow.replace(
            "build-logic/.github/scripts/module-build-ledger.py record",
            "meshweaver/.github/scripts/module-build-ledger.py record",
            1,
        )
        check("the ownership guard catches one ledger writer moved back to platform-ref",
              bool(workflow_script_ownership_problems(split_ledger)))
        split_scope = workflow.replace(
            "build-logic/.github/scripts/node-repo-scope.py --for modules --root .",
            "meshweaver/.github/scripts/node-repo-scope.py --for modules --root .",
            1,
        )
        check("the ownership guard catches newest-only scope moved back to platform-ref",
              bool(workflow_script_ownership_problems(split_scope)))
        split_verifier = workflow.replace(
            "build-logic/.github/scripts/node-repo-pack-verify.py \\",
            "meshweaver/.github/scripts/node-repo-pack-verify.py \\",
            1,
        )
        check("the ownership guard catches the production verifier moved back to platform-ref",
              bool(workflow_script_ownership_problems(split_verifier)))
        split_postcondition = workflow.replace(
            "build-logic/.github/scripts/workspace-build-verify.py --self-test",
            "meshweaver/.github/scripts/workspace-build-verify.py --self-test",
            1,
        )
        check("the ownership guard catches the workspace postcondition moved back to platform-ref",
              bool(workflow_script_ownership_problems(split_postcondition)))
        wrong_platform_semantics = workflow.replace(
            "meshweaver/.github/scripts/check-module-platform-floor.py",
            "build-logic/.github/scripts/check-module-platform-floor.py",
            1,
        )
        check("the ownership guard keeps the runtime-parity floor check on platform-ref",
              bool(workflow_script_ownership_problems(wrong_platform_semantics)))

        # #4140: the stand-down step read the WHOLE matrix entry through `get`, which can only walk
        # a path INSIDE it — so it answered `{}` for every module on every runner and every publish
        # was stood down. The entry has its own reader now; `get` may never be asked for it.
        handover_problems = workflow_entry_handover_problems(workflow)
        check("publish-newest-only reads the WHOLE matrix entry through `entry`, never `get`",
              not handover_problems, "; ".join(handover_problems))
        # Judged on the lane file of THIS script's own commit, not on `--workflow`: a run freezes its
        # lane when it is created and may resolve this script later, so a rule the lane gained in
        # between would red a run that never loaded it.
        own = Path(__file__).resolve().parents[1] / "workflows" / "node-repo-module-pack.yml"
        lane = own.read_text(encoding="utf-8") if own.is_file() else workflow
        floor_problems = workflow_bundle_floor_problems(lane)
        check("a bundle's platform floor is the set it was compiled against", not floor_problems,
              "; ".join(floor_problems))
        check("NEGATIVE CONTROL: a lane that packs the declared floor is caught",
              bool(workflow_bundle_floor_problems(lane.replace(FLOOR_IS_BUILT_SET, "", 1))))
        check("NEGATIVE CONTROL: a floor raised after the fact was recorded is caught",
              bool(workflow_bundle_floor_problems(lane.replace(FLOOR_IS_BUILT_SET, "", 1).replace(
                  FLOOR_FACT, FLOOR_FACT + "\n" + FLOOR_IS_BUILT_SET, 1))))
        # `publish-withhold` (per-package publication): the caller withholds packages; the lane
        # must leave exactly their hand-over out and say so on the receipt.
        withhold_problems = workflow_publish_withhold_problems(workflow)
        check("publish-withhold turns the hand-over off for a withheld package, by exact name, and the receipt says so",
              not withhold_problems, "; ".join(withhold_problems))
        check("NEGATIVE CONTROL: a plan that keeps the hand-over ON for a withheld package is caught",
              any("hand-over off" in w for w in workflow_publish_withhold_problems(
                  workflow.replace(WITHHOLD_PLAN, "withheld=true", 1))))
        check("NEGATIVE CONTROL: a substring match on the package name is caught",
              any("WHOLE" in w for w in workflow_publish_withhold_problems(
                  workflow.replace("grep -qxF \"$(bk get --module", "grep -qF \"$(bk get --module", 1))))
        check("NEGATIVE CONTROL: a receipt that reports a withheld module as published is caught",
              any("published: true" in w for w in workflow_publish_withhold_problems(
                  workflow.replace(' && [ "$WITHHELD" != true ]; then PUBLISHED=true', '; then PUBLISHED=true', 1))))
        check("NEGATIVE CONTROL: a receipt that does not name `withheld` is caught",
              any("publication: withheld" in w for w in workflow_publish_withhold_problems(
                  workflow.replace(WITHHOLD_RECEIPT, 'elif false; then :', 1))))
        check("NEGATIVE CONTROL: a staged record that blames the ledger for a withheld module is caught",
              any("STAGED record" in w for w in workflow_publish_withhold_problems(
                  workflow.replace('elif [ "$WITHHELD" = "true" ]; then\n', 'elif false; then\n', 1))))
        check("NEGATIVE CONTROL: a lane without the input is caught",
              any("declares no" in w for w in workflow_publish_withhold_problems(
                  workflow.replace("      publish-withhold:\n", "      publish-withheld:\n", 1))))
        regressed_handover = workflow.replace(
            'bk entry --module "$MODULE" --phase publish',
            "bk get --module \"$MODULE\" entry --default '{}'",
            1,
        )
        check("that guard catches the #4140 shape — `bk get … entry --default '{}'`",
              bool(workflow_entry_handover_problems(regressed_handover)))
        dropped_handover = workflow.replace(
            'bk entry --module "$MODULE" --phase publish | jq \'[.]\'',
            "printf '{}' | jq '[.]'",
            1,
        )
        check("that guard catches the scope input coming from anywhere but the entry reader",
              bool(workflow_entry_handover_problems(dropped_handover)))
        dropped_contract = workflow.replace(
            'python3 "$MODULE_PACK_BATCH" entry --help', "true", 1)
        check("that guard catches select no longer preflighting `entry` on the RESOLVED helper — a "
              "pinned build-logic-ref can be older than this workflow",
              bool(workflow_entry_handover_problems(dropped_contract)))

    print("== chunk: deterministic, sorted, ≤N is one leg, singleton unchanged")
    sel = [entry("MeshWeaver.Zeta"), entry("MeshWeaver.AI"), entry("MeshWeaver.Maps"),
           entry("MeshWeaver.Blazor"), entry("MeshWeaver.Mcp"), entry("MeshWeaver.Import"),
           entry("MeshWeaver.Teams")]
    b6 = chunk(sel, 6)
    names = sorted(e["module"] for e in sel)
    check("7 modules at N=6 → 2 legs", len(b6) == 2, str([b["modules"] for b in b6]))
    check("sorted by module name, then STRIPED (i mod k), so the legs are balanced 4 + 3",
          b6[0]["modules"] == names[0::2] and b6[1]["modules"] == names[1::2], str([b["modules"] for b in b6]))
    check("ids are batch-i-of-k for multi-module legs", [b["id"] for b in b6] == ["batch-1-of-2", "batch-2-of-2"])
    check("label names every module in the leg", b6[0]["label"] == "batch 1/2: " + ", ".join(names[0::2]), b6[0]["label"])
    fam = [entry(f"MeshWeaver.AI.{s}") for s in ("Anthropic", "AzureOpenAI", "Gemini", "OpenAI")] + [entry("MeshWeaver.AI")] + [entry(f"MeshWeaver.Z{i}") for i in range(7)]
    legs = chunk(fam, 6)
    check("a family of alphabetical neighbours is spread over the legs, never stacked in one",
          all(sum(m.startswith("MeshWeaver.AI") for m in b["modules"]) <= 3 for b in legs), str([b["modules"] for b in legs]))
    check("a trailing singleton leg is named by its module",
          chunk(sel[:7], 6)[1]["id"] == "batch-2-of-2" and chunk([entry("MeshWeaver.A"), entry("MeshWeaver.B")], 1)[1]["id"] == "MeshWeaver.B")
    check("the same input in another order chunks identically",
          chunk(list(reversed(sel)), 6) == b6)
    check("≤N modules is ONE leg", len(chunk(sel, 7)) == 1 and len(chunk(sel, 10)) == 1)
    one = chunk([entry("MeshWeaver.Social")], 6)
    check("a single-module repo: one leg, id and label are the module", one[0]["id"] == "MeshWeaver.Social" and one[0]["label"] == "MeshWeaver.Social")
    check("N=1 is one leg per module, each named by its module",
          [b["id"] for b in chunk(sel, 1)] == sorted(e["module"] for e in sel))
    check("an empty selection is zero legs", chunk([], 6) == [])
    long_names = [entry(f"MeshWeaver.Some.Rather.Long.Module.Name.Number{i:02d}") for i in range(10)]
    lbl = chunk(long_names, 10)[0]["label"]
    check("a long label is cut with a count, never past the cap", len(lbl) <= LABEL_MAX and "more" in lbl, lbl)
    check("every entry is carried verbatim", all(e in sel for b in b6 for e in b["entries"]))
    for bad, why in ((0, "0"), (11, "11"), ("6", "a string")):
        try:
            chunk(sel, bad)  # type: ignore[arg-type]
            check(f"batch-size {why} is refused", False)
        except ValueError:
            check(f"batch-size {why} is refused", True)
    try:
        chunk(sel + [entry("MeshWeaver.AI")], 6)
        check("a duplicate module is refused", False)
    except ValueError:
        check("a duplicate module is refused", True)

    print("== chunk --solo: a named module is a leg of its own, first; the rest stripe as before")
    solo = chunk(sel, 6, solo={"MeshWeaver.AI"})
    rest = sorted(n for n in names if n != "MeshWeaver.AI")
    check("7 modules, AI solo, N=6 → AI alone + ONE leg of the other 6",
          len(solo) == 2 and solo[0]["modules"] == ["MeshWeaver.AI"] and solo[1]["modules"] == rest, str([b["modules"] for b in solo]))
    check("the solo leg has the SINGLETON shape — id and label are the module, so its artifact names are unchanged",
          solo[0]["id"] == "MeshWeaver.AI" and solo[0]["label"] == "MeshWeaver.AI", str(solo[0]))
    check("the shared legs are numbered over the WHOLE matrix (batch-2-of-2), so ids stay unique",
          solo[1]["id"] == "batch-2-of-2" and solo[1]["index"] == 2 and solo[1]["total"] == 2, str(solo[1]["id"]))
    two = chunk(sel, 3, solo={"MeshWeaver.AI", "MeshWeaver.Zeta"})
    check("two solo modules come first, then the remaining 5 striped over ceil(5/3)=2 legs",
          [b["modules"] for b in two][:2] == [["MeshWeaver.AI"], ["MeshWeaver.Zeta"]] and len(two) == 4
          and sorted(m for b in two[2:] for m in b["modules"]) == sorted(n for n in names if n not in ("MeshWeaver.AI", "MeshWeaver.Zeta")),
          str([b["modules"] for b in two]))
    check("a solo name absent from the selection changes nothing — incremental selections mostly lack it",
          chunk(sel, 6, solo={"MeshWeaver.NotSelected"}) == b6)
    check("solo is deterministic in the input order too",
          chunk(list(reversed(sel)), 6, solo={"MeshWeaver.AI"}) == solo)
    check("parse_solo reads whitespace and commas, ignores empties",
          parse_solo(" MeshWeaver.AI, MeshWeaver.Zeta\n") == {"MeshWeaver.AI", "MeshWeaver.Zeta"} and parse_solo("") == set() and parse_solo(None) == set())
    check("every entry is still carried verbatim with solo", sorted(e["module"] for b in two for e in b["entries"]) == names)

    print("== state: facts, filters, per-module failure isolation, verdict")
    with tempfile.TemporaryDirectory() as td:
        s = Path(td) / "state.json"
        st = State(s)
        st.init([entry("MeshWeaver.AI", build="container", ledger={"key": "k1", "decision": "build"}),
                 entry("MeshWeaver.Maps", test=False),
                 entry("MeshWeaver.Mcp", ledger={"key": "", "decision": "build"})])
        st.save()
        st = State(s).load()
        check("entry fields read through get", st.get("MeshWeaver.AI", "build") == "container")
        check("dotted entry paths read through get", st.get("MeshWeaver.AI", "ledger.key") == "k1")
        check("a boolean false prints as `false`", st.get("MeshWeaver.Maps", "test") == "false")
        check("an absent field prints the default", st.get("MeshWeaver.Mcp", "build", "sdk") == "sdk" and st.get("MeshWeaver.Mcp", "test") == "")
        check("an empty ledger key prints empty", st.get("MeshWeaver.Mcp", "ledger.key") == "")
        st.record("MeshWeaver.AI")["facts"]["decision"] = "build"
        st.record("MeshWeaver.Maps")["facts"]["decision"] = "reuse"
        st.record("MeshWeaver.Mcp")["facts"]["decision"] = "build"
        st.save()
        check("facts override entry fields and filter", st.select(True, ["decision=build"]) == ["MeshWeaver.AI", "MeshWeaver.Mcp"])
        check("key!=value filters", st.select(True, ["decision!=build"]) == ["MeshWeaver.Maps"])
        check("key!= (empty) selects the non-empty", st.select(True, ["ledger.key!="]) == ["MeshWeaver.AI"])
        check("order is the batch's order", st.select(None, []) == ["MeshWeaver.AI", "MeshWeaver.Maps", "MeshWeaver.Mcp"])

        # The CLI, end to end, the way the workflow drives it.
        here = str(Path(__file__).resolve())

        def run(*args: str, expect: int = 0) -> str:
            p = subprocess.run([sys.executable, here, "--state", str(s), *args], capture_output=True, text=True)
            check(f"`{' '.join(args[:3])}` exits {expect}", p.returncode == expect, p.stdout + p.stderr)
            return p.stdout + p.stderr

        run("set", "--module", "MeshWeaver.AI", "version=1.2.3", "bundle=/tmp/b/MeshWeaver.AI/x.nupkg")
        out = run("get", "--module", "MeshWeaver.AI", "version")
        check("set/get round-trips a fact", out.strip() == "1.2.3", out)
        out = run("fail", "--module", "MeshWeaver.Maps", "--phase", "test", "--reason", "3 tests failed")
        check("fail prints a ::error naming module and phase", "::error title=Module MeshWeaver.Maps failed (test)::3 tests failed" in out, out)
        # A caller that annotates the failure itself (the test steps' failing-test report) keeps
        # the step's ten slots for the names: the verdict is recorded, the line is plain.
        p = subprocess.run([sys.executable, here, "--state", str(s), "fail", "--module", "MeshWeaver.Mcp",
                            "--phase", "test", "--reason", "1 test failed"], capture_output=True, text=True,
                           env=dict(os.environ, MODULE_PACK_FAIL_LOG_ONLY="1"))
        check("MODULE_PACK_FAIL_LOG_ONLY=1 records the failure and prints NO workflow command",
              p.returncode == 0 and "::" not in p.stdout + p.stderr
              and "Module MeshWeaver.Mcp failed (test): 1 test failed" in p.stdout
              and State(s).load().record("MeshWeaver.Mcp")["status"] == "failed", p.stdout + p.stderr)
        st2 = State(s).load()  # back to ok, so the cases below see the batch they expect
        st2.record("MeshWeaver.Mcp").update(status="ok", phase="", reason="")
        st2.save()
        out = run("list", "--ok")
        check("a failed module leaves the --ok list; siblings stay", out.split() == ["MeshWeaver.AI", "MeshWeaver.Mcp"], out)
        out = run("list", "--failed")
        check("--failed lists it", out.split() == ["MeshWeaver.Maps"], out)
        out = run("fail", "--module", "MeshWeaver.Maps", "--phase", "publish", "--reason", "later")
        check("a second failure keeps the FIRST phase", "keeping that verdict" in out and State(s).load().record("MeshWeaver.Maps")["phase"] == "test", out)
        run("fail", "--module", "MeshWeaver.Maps", "--phase", "bogus", "--reason", "x", expect=1)
        run("get", "--module", "MeshWeaver.Ghost", "version", expect=1)

        print("== entry: the WHOLE matrix entry, or a red naming the module and the phase (#4140)")

        def as_json(text: str):
            try:
                return json.loads(text.strip().splitlines()[-1])
            except (ValueError, IndexError):
                return None

        ai_entry = entry("MeshWeaver.AI", build="container", ledger={"key": "k1", "decision": "build"})
        check("`get` CANNOT answer the whole entry — it walks a path INSIDE it, so `entry` is a "
              "field name that no matrix entry carries, and the --default is all you ever get",
              st.get("MeshWeaver.AI", "entry", "{}") == "{}" and st.get("MeshWeaver.AI", "entry") == "")
        out = run("entry", "--module", "MeshWeaver.AI", "--phase", "publish")
        check("`entry` round-trips the whole matrix entry, verbatim", as_json(out) == ai_entry, out)
        out = run("entry", "--module", "MeshWeaver.Maps", "--phase", "publish")
        check("…for a module this leg failed too — the entry is what it WAS given, not a verdict",
              as_json(out) == entry("MeshWeaver.Maps", test=False), out)
        out = run("entry", "--module", "MeshWeaver.Ghost", "--phase", "publish", expect=1)
        check("a module outside this leg's batch is a RED naming it, never an empty object",
              "MeshWeaver.Ghost" in out and as_json(out) != {}, out)
        run("entry", "--module", "MeshWeaver.AI", "--phase", "bogus", expect=1)
        hollow = Path(td) / "hollow.json"
        hollow.write_text(json.dumps({"order": ["MeshWeaver.AI"], "modules": {"MeshWeaver.AI": {
            "entry": {}, "status": "ok", "phase": "", "reason": "", "facts": {}}}}), encoding="utf-8")
        p = subprocess.run([sys.executable, here, "--state", str(hollow), "entry",
                            "--module", "MeshWeaver.AI", "--phase", "publish"],
                           capture_output=True, text=True)
        check("an EMPTY matrix entry is a RED naming the module AND the phase — never `{}` handed "
              "downstream, which is exactly what stood every Plugins publish down (#4140)",
              p.returncode == 1 and "MeshWeaver.AI" in p.stderr and "publish" in p.stderr
              and as_json(p.stdout) != {}, p.stdout + p.stderr)
        check("…and that red travels on STDERR, leaving stdout empty — the lane pipes `entry` into "
              "`jq`, so a diagnostic on stdout is eaten by the consumer and names nothing",
              p.returncode == 1 and p.stdout.strip() == "" and "::error::" in p.stderr,
              f"stdout={p.stdout!r} stderr={p.stderr!r}")
        out = run("slots", "--max", "10", "--where", "bundle!=")
        check("slots fill s1.. from the --ok modules carrying the fact, rest empty",
              "s1=MeshWeaver.AI" in out and "s2=\n" in out and "s10=\n" in out, out)
        run("set", "--module", "MeshWeaver.Mcp", "bundle=/tmp/b/MeshWeaver.Mcp/y.nupkg")
        out = run("paths", "bundle")
        check("paths is a module->fact map of the --ok modules", json.loads(out.strip().splitlines()[-1]) == {
            "MeshWeaver.AI": "/tmp/b/MeshWeaver.AI/x.nupkg", "MeshWeaver.Mcp": "/tmp/b/MeshWeaver.Mcp/y.nupkg"}, out)
        summary = Path(td) / "summary.md"
        out = run("verdict", "--summary", str(summary), expect=1)
        check("verdict reds the leg over one failed module and names it",
              "1 failed" in out and "MeshWeaver.Maps" in out and "failed in test" in out, out)
        check("…and writes the per-module table to the summary",
              "| `MeshWeaver.Maps` | ❌ failed in test | 3 tests failed |" in summary.read_text(encoding="utf-8"))
        s2 = Path(td) / "green.json"
        st2 = State(s2)
        st2.init([entry("MeshWeaver.AI")])
        st2.save()
        p = subprocess.run([sys.executable, here, "--state", str(s2), "verdict"], capture_output=True, text=True)
        check("a leg with no failed module exits 0", p.returncode == 0 and "1 ok, 0 failed" in p.stdout, p.stdout)
        p = subprocess.run([sys.executable, here, "--state", str(Path(td) / "absent.json"), "list", "--ok"], capture_output=True, text=True)
        check("a missing state is a red, never an empty list",
              p.returncode == 1 and "did not run" in p.stderr, p.stdout + p.stderr)

        print("== chunk via the CLI, into GITHUB_OUTPUT")
        selp = Path(td) / "sel.json"
        selp.write_text(json.dumps(sel), encoding="utf-8")
        gho = Path(td) / "gho"
        p = subprocess.run([sys.executable, here, "chunk", "--modules", f"@{selp}", "--size", "6", "--github-output", str(gho)], capture_output=True, text=True)
        text = gho.read_text(encoding="utf-8")
        check("chunk writes batches= and batch-count=", p.returncode == 0 and "batch-count=2\n" in text and text.startswith("batches=["), p.stdout + p.stderr + text)
        check("the batches= line is one line of JSON (a GITHUB_OUTPUT value)", text.count("\n") == 2)
        p = subprocess.run([sys.executable, here, "chunk", "--modules", "[]", "--size", "6", "--github-output", str(gho)], capture_output=True, text=True)
        check("an empty selection writes batch-count=0", p.returncode == 0 and "batch-count=0\n" in gho.read_text(encoding="utf-8"))
        p = subprocess.run([sys.executable, here, "chunk", "--modules", f"@{selp}", "--size", "12"], capture_output=True, text=True)
        check("batch-size above the cap is RED", p.returncode == 1 and "1 to 10" in p.stderr, p.stdout + p.stderr)
        p = subprocess.run([sys.executable, here, "chunk", "--modules", f"@{selp}", "--size", "six"], capture_output=True, text=True)
        check("an unreadable batch-size is RED, not a default",
              p.returncode == 1 and "not an integer" in p.stderr, p.stdout + p.stderr)

    print()
    if failures:
        print(f"::error::{len(failures)} self-test case(s) FAILED: " + "; ".join(failures))
        return 1
    print("module-pack-batch: chunking, the per-module state, failure isolation and the verdict — all green")
    return 0


# ── main ───────────────────────────────────────────────────────────────────────────────────────

def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    ap.add_argument("--state", help="the leg's state file (every subcommand but chunk)")
    ap.add_argument("--self-test", action="store_true")
    ap.add_argument("--workflow", type=Path,
                    help="reusable workflow YAML to inspect during --self-test")
    sub = ap.add_subparsers(dest="cmd")

    c = sub.add_parser("chunk", help="split a selection into batches of ≤N")
    c.add_argument("--modules", required=True, help="JSON array of matrix entries, or @file")
    c.add_argument("--size", required=True, help=f"batch size, 1..{MAX_BATCH_SIZE}")
    c.add_argument("--solo", default="", help="module names (whitespace/comma separated) that get a leg of their own, first")
    c.add_argument("--label-max", type=int, default=LABEL_MAX)
    c.add_argument("--github-output", help="append batches=<json> and batch-count=<n> here")
    c.add_argument("--prefix", default="", help="prefix for the two output names (e.g. test-)")

    i = sub.add_parser("init", help="start a leg's state from its matrix batch")
    i.add_argument("--batch", required=True, help="the matrix batch object (or its entries), or @file")

    l = sub.add_parser("list", help="module names, in batch order")
    l.add_argument("--ok", action="store_true", help="only modules that have not failed")
    l.add_argument("--failed", action="store_true", help="only modules that failed")
    l.add_argument("--where", action="append", help="key=value or key!=value (repeatable)")

    g = sub.add_parser("get", help="one fact or entry FIELD of one module (never the entry itself)")
    g.add_argument("--module", required=True)
    g.add_argument("key")
    g.add_argument("--default", default="")

    en = sub.add_parser("entry", help="the WHOLE matrix entry of one module, as JSON; no default")
    en.add_argument("--module", required=True)
    en.add_argument("--phase", required=True, help="the phase that needs it, for the red")

    se = sub.add_parser("set", help="record facts for one module")
    se.add_argument("--module", required=True)
    se.add_argument("pairs", nargs="+", metavar="KEY=VALUE")

    f = sub.add_parser("fail", help="mark one module failed in a phase; the leg continues")
    f.add_argument("--module", required=True)
    f.add_argument("--phase", required=True)
    f.add_argument("--reason", required=True)

    sl = sub.add_parser("slots", help="s1..sN outputs for the unrolled per-module upload steps")
    sl.add_argument("--max", type=int, default=MAX_BATCH_SIZE)
    sl.add_argument("--where", action="append")
    sl.add_argument("--github-output")
    sl.add_argument("--prefix", default="")

    pa = sub.add_parser("paths", help="JSON map module -> fact for the --ok modules that carry it")
    pa.add_argument("key")
    pa.add_argument("--where", action="append")

    v = sub.add_parser("verdict", help="per-module status lines; exit 1 if any module failed")
    v.add_argument("--summary", help="append the table to this file (GITHUB_STEP_SUMMARY)")

    a = ap.parse_args(argv)
    if a.self_test:
        return self_test(a.workflow)
    if a.workflow:
        die("--workflow is only valid with --self-test")
    if not a.cmd:
        ap.print_help()
        return 2
    return {
        "chunk": cmd_chunk, "init": cmd_init, "list": cmd_list, "get": cmd_get, "set": cmd_set,
        "entry": cmd_entry, "fail": cmd_fail, "slots": cmd_slots, "paths": cmd_paths,
        "verdict": cmd_verdict,
    }[a.cmd](a)


if __name__ == "__main__":
    sys.exit(main())
