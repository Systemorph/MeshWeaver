#!/usr/bin/env python3
"""EXECUTE main-cd's pure-shell decision steps against fixtures. No Azure, no cluster, no secret.

WHY
---
`main-cd.yml` runs on `workflow_run`, `schedule` and `workflow_dispatch` — never on
`pull_request`. So the first execution of an edit to it is in production, on a schedule, and
its decision steps are exactly the ones whose verdict everyone downstream believes.

The release-version recovery step is the worked example, and it is the reason this file exists:
it had NEVER ONCE SUCCEEDED in its life. Nine consecutive scheduled reconciles (2026-08-28
22:12Z → 08-29 05:26Z, ~33 h) died in it, and every one of them accused promote — a component
that was working perfectly. MeshWeaver#2642 fixed it; this executes it.

HOW IT STAYS HONEST
-------------------
* The step is EXTRACTED FROM THE WORKFLOW by its `id:`, never copied here. A copy passes while
  the real thing rots.
* If the step cannot be found, or has grown a `${{ }}` expression this harness cannot supply, or
  has stopped calling the command being stubbed, the harness FAILS RED. It never reports a pass
  for a step it did not run — that is the same "a skipped gate ticks like a passed one" defect the
  thing being tested was full of.
* `az` is stubbed with a script that answers from a fixture using REAL jmespath — the same engine
  the azure-cli uses — so the null-throw is reproduced rather than asserted about.

THE FIXTURE is the live registry's shape on the day of the incident: 2101 manifests in
`memex-portal-ai`, 16 of them UNTAGGED (`tags: null` — the orphaned per-platform children an
index push leaves behind), and one digest carrying `aaf95af`, `main` and `3.0.0-rc8.ci.6360`.
"""

from __future__ import annotations

import datetime
import hashlib
import hmac
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from urllib.parse import urlsplit
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import workflow_yaml  # noqa: E402 — the ONE step extractor every harness shares

WORKFLOW = ".github/workflows/main-cd.yml"
MODULE_PACK_WORKFLOW = ".github/workflows/node-repo-module-pack.yml"
AVAILABILITY = ".github/scripts/check-release-availability.sh"
STEP_ID = "release"
# 🚨 The ACR read `release` used to do MOVED to `gate` (MeshWeaver#4539) so that the seal probe and
# the bake share ONE resolution of the release version. The cases moved with it — the harness
# executes the step wherever it lives, which is the whole point of extracting by `id:`.
BAKE_VERSION_STEP_ID = "bake_version"
DECIDE_STEP_ID = "decide"
VERDICT_STEP_ID = "verdict"
HEAL_STEP_ID = "heal"
# The registry probe the ledger's evidence comes from (MeshWeaver#4687). Extracted and EXECUTED
# like every other step here: injecting its output into `decide` would leave the probe itself —
# its `--query`, its repository list, its three branches — covered by nothing, which is the gap
# Copilot named on that pull request.
ATTEMPTED_STEP_ID = "attempted"
# The step that discharges a deferral instead of promising one (MeshWeaver#4652): when a run lets
# go of the delivery lane it asks whether main's HEAD still has a publisher, and creates one if not.
HANDOFF_STEP_ID = "handoff"
# A run whose number was overtaken while it waited publishes nothing (`number`, in the gate) and hands
# its delivery to a fresh run (`renumber`, in delivery-verdict) — MeshWeaver#9936.
NUMBER_STEP_ID = "number"
RENUMBER_STEP_ID = "renumber"
# The ONE answer to "which image set delivers this commit?" (MeshWeaver#8066), read by `decide`,
# `verdict` and `handoff` alike.
DELIVERED_BY_STEP_ID = "delivered_by"

SHORT_SHA = "aaf95af"
VERSION = "3.0.0-rc8.ci.6360"

# ── the stub `az` ───────────────────────────────────────────────────────────────────────────
# Reproduces the three behaviours that matter: a successful jmespath query, a query that THROWS
# on a null field (az's own message, exit 1), and a call that fails for an unrelated reason
# (auth). Nothing else about `az` is modelled, and the harness asserts the step still calls the
# subcommand being stubbed, so a step that grew a second az call cannot pass on this one.
AZ_STUB = r'''#!/usr/bin/env python3
import json, os, sys
import jmespath
from jmespath.exceptions import JMESPathError

if os.environ.get("AZ_FAIL"):
    sys.stderr.write("ERROR: Please run 'az login' to setup account.\n")
    sys.exit(1)

argv = sys.argv[1:]

# `acr repository show-tags` — the `attempted` step's staging-marker probe (MeshWeaver#4687).
# Modelled PER REPOSITORY, because the whole point of that probe is that the three publishing
# legs stage independently: AZ_TAGS is "<repo>=<tag>,<tag>;<repo>=…", and AZ_TAGS_FAIL names the
# repositories whose read must FAIL, so a case can drive the unreadable arm for one leg alone.
# The step's own --query does the prefix filter, exactly as jmespath would in az.
if argv[:3] == ["acr", "repository", "show-tags"]:
    repo = None
    query = None
    top = None      # honoured as az does: the fixtures are newest first
    for i, a in enumerate(argv):
        if a == "--top":
            top = int(argv[i + 1])
        if a == "--repository":
            repo = argv[i + 1]
        if a == "--query":
            query = argv[i + 1]
    # A listing WITHOUT --query is Phase D's never-backwards read (`-o tsv`): every tag, one per line. Without --repository nothing is modelled.
    if repo is None:
        sys.stderr.write("stub az: show-tags without --repository\n")
        sys.exit(97)
    if repo in os.environ.get("AZ_TAGS_FAIL", "").split(","):
        sys.stderr.write("ERROR: (ResponseError) the request could not be completed\n")
        sys.exit(1)
    if "--detail" in argv and query is None:       # one row per TAG, with the digest it is on
        rows = json.load(open(os.environ["AZ_FIXTURE"]))
        print(json.dumps([{"name": t, "digest": r["digest"]} for r in rows for t in r["tags"] or []][:top]))
        sys.exit(0)
    tags = []
    for entry in os.environ.get("AZ_TAGS", "").split(";"):
        if not entry:
            continue
        name, _, values = entry.partition("=")
        if name == repo:
            tags = [v for v in values.split(",") if v][:top]
    try:
        result = tags if query is None else jmespath.compile(query).search(tags)
    except JMESPathError as e:
        sys.stderr.write(f"{e}\n")
        sys.exit(1)
    for row in result or []:
        print(row)
    sys.exit(0)

if argv[:3] != ["acr", "manifest", "list-metadata"]:
    sys.stderr.write(f"stub az: unmodelled invocation {argv!r}\n")
    sys.exit(97)

query = None
top = None
for i, a in enumerate(argv):
    if a == "--query":
        query = argv[i + 1]
    if a == "--top":
        top = int(argv[i + 1])

data = json.load(open(os.environ["AZ_FIXTURE"]))[:top]
if query is None:
    print(json.dumps(data))
    sys.exit(0)
try:
    result = jmespath.compile(query).search(data)
except JMESPathError as e:
    # az surfaces a jmespath failure verbatim on stderr and exits non-zero.
    sys.stderr.write(f"{e}\n")
    sys.exit(1)

for row in result or []:
    print(row)
'''


def fixture(tagged: bool) -> list[dict]:
    """memex-portal-ai as it stood on 2026-08-29: 2101 manifests, 16 with `tags: null`."""
    rows: list[dict] = [{"digest": f"sha256:{i:064x}", "tags": None} for i in range(16)]
    rows += [{"digest": f"sha256:{i:064x}", "tags": [f"ci.{i}"]} for i in range(16, 2100)]
    rows.append(
        {
            "digest": "sha256:6c3abd508033db59865e8bedf68076bdb75b4c044e3fa1159c01eff98b2a1089",
            # Phase A tags the short sha; Phase C arms the release on the SAME digest.
            "tags": [SHORT_SHA, "main", VERSION] if tagged else [SHORT_SHA, "main"],
        }
    )
    return rows


# ── extraction ──────────────────────────────────────────────────────────────────────────────
# ── the stub `gh` ───────────────────────────────────────────────────────────────────────────
# 🚨 THIS IS A SAFETY DEVICE, not a convenience. The `decide` step posts a heal COMMENT to the
# CD-failure issue on a reconcile attempt, and `run_step` inherits the caller's environment —
# so on a developer machine with a live `gh` login, running this harness POSTS REAL COMMENTS TO
# REAL ISSUES. That is not hypothetical: it happened while these cases were being written, three
# times, to Systemorph/MeshWeaver#2810, and the comments had to be deleted by hand.
#
# A test harness must not be able to mutate anything outside its temp directory. The stub records
# what was asked and answers nothing, so the step's control flow is unchanged and its side effect
# is not. The credentials are cleared as well (below) — either alone would do, and one of them
# will still be there after someone edits the other.
GH_STUB = """#!/usr/bin/env bash
echo "gh $*" >> "$GH_CALLS"
# Two reads are modelled, because two steps make them:
#  * `actions/workflows/main-cd.yml/runs` and `actions/runs/<id>/jobs` — what `cd-live-publisher.py`
#    and `cd-overtaken.py` read. The real scripts run over these payloads: a case supplies the runs in
#    GH_RUNS_FIXTURE, each with its `jobs`, and every other workflow's run is left out as GitHub does.
#  * `commits/main` — main's tip, which `verdict` uses to tell "superseded" from "stuck".
# GH_RUNS_FAIL makes ONLY the first one fail, so a case can drive the fail-closed arm without
# also breaking the tip resolution. Every other invocation stays silent and succeeds, exactly as
# before — the safety property (this stub can mutate nothing) is unchanged.
#
#  * `issue list` — "is there an open ci-failure issue?", asked by the `heal` step. A case supplies
#    the number the real `--jq` would have produced in GH_ISSUE_RESULT (empty = none open).
#  * `issue close` — the ledger close (#3176). GH_CLOSE_FAIL makes ONLY that call fail, so a case
#    can drive the "a failed close must not red a run that delivered" arm without also breaking
#    the comment that has to survive it.
case "$*" in
  # GH_LIST_FAIL makes the listing FAIL (Copilot on #4565): without `-e` an empty `$(gh issue list)`
  # read as "no ledger yet", so the seal step CREATED a second ledger at count zero every hour.
  *"issue list"*)
    if [ -n "${GH_LIST_FAIL:-}" ]; then
      echo "gh: HTTP 502 (https://api.github.com/repos/x/y/issues)" >&2
      exit 1
    fi
    printf '%s' "${GH_ISSUE_RESULT:-}" ;;
  # The seal step's attempt ledger (MeshWeaver#4539): `issue view --json comments --jq "[…] | length"`
  # counts its marker comments. A case supplies the number the real `--jq` would have produced.
  # Two markers are counted with two different needles, so the answers are separate: GH_SEAL_COUNT
  # for the attempt marker, GH_STOPPED_COUNT for the one-shot "stopped" marker. Matching on the
  # NEEDLE rather than on call order means a case cannot pass by accident if the step reorders them.
  # 🚨 `${VAR-0}`, NOT `${VAR:-0}`. With the colon an explicitly EMPTY value would be replaced by
  # the default, so the case that drives "the ledger could not be read" would silently hand the step
  # a perfectly good `0` and pass having tested the opposite branch. (It did, once — which is why
  # that case exists and why this comment does.) Without the colon, set-but-empty stays empty, which
  # is exactly what `$(gh …)` yields when the call fails.
  *"issue view"*)
    if [ -n "${GH_VIEW_FAIL:-}" ]; then
      echo "gh: HTTP 502 (https://api.github.com/repos/x/y/issues/1)" >&2
      exit 1
    fi
    case "$*" in
      # The seal step's RANK read (claim-then-rank, Copilot on #4565): where this run's claim sits among
      # the pair's claims. Matched BEFORE `*cd-seal*`, whose needle the rank query also contains.
      # Defaults to the count — "my claim is the newest" — and `${VAR-…}` keeps set-but-empty EMPTY, so
      # a case can drive the unrankable arm.
      *"index(true)"*)   printf '%s' "${GH_SEAL_RANK-${GH_SEAL_COUNT-0}}" ;;
      *cd-seal-stopped*) printf '%s' "${GH_STOPPED_COUNT-0}" ;;
      *cd-seal*)         printf '%s' "${GH_SEAL_COUNT-0}" ;;
      *)                 printf '%s' "${GH_VIEW_RESULT-}" ;;
    esac
    ;;
  # `gh issue create` prints the new issue's URL; the step takes the number off its tail.
  *"issue create"*) printf '%s\n' "${GH_CREATE_RESULT:-https://github.com/o/r/issues/4242}" ;;
  *"label create"*) ;;
  # `gh workflow run` — the ONLY mutating call the `handoff` step makes (MeshWeaver#4652). Matched
  # before the reads so a dispatch can never be answered by a run-list fixture, and recorded in
  # GH_CALLS like everything else: "did this step actually ask GitHub to create a publisher" is the
  # whole subject of its cases, and it is invisible in stdout. GH_DISPATCH_FAIL drives the arm where
  # the dispatch is refused — the one state where the step must go RED rather than warn.
  *"workflow run"*)
    if [ -n "${GH_DISPATCH_FAIL:-}" ]; then
      echo "gh: HTTP 403 (https://api.github.com/repos/x/y/actions/workflows/main-cd.yml/dispatches)" >&2
      exit 1
    fi ;;
  # The required check of a commit, as `cd-target.py --check` reads it: the Build-and-Test run of the
  # commit, then the check runs of that run's suite. The REAL script runs over these payloads, so a case
  # supplies the check runs (GH_CHECKS_FIXTURE) and never a verdict; without them the stub refuses.
  *actions/workflows/dotnet-test.yml/runs*)
    printf '{"total_count": 1, "workflow_runs": [{"check_suite_id": 77}]}' ;;
  *check-suites/77/check-runs*)
    if [ -n "${GH_CHECK_FAIL:-}" ]; then
      echo "gh: HTTP 502 (https://api.github.com/repos/x/y/check-suites/77/check-runs)" >&2
      exit 1
    fi
    if [ -z "${GH_CHECKS_FIXTURE:-}" ]; then
      echo "stub gh: a check-runs call with no GH_CHECKS_FIXTURE — a case supplies check runs, not a verdict" >&2
      exit 97
    fi
    cat "$GH_CHECKS_FIXTURE" ;;
  # The commit's OWN listing, as GitHub answers it once a commit has been the tip for a day and a half
  # (MeshWeaver#10511): more than 1,000 check suites, and the green check is no longer among them. A step
  # that goes back to this listing finds nothing in every case below.
  *commits/*/check-runs*)
    printf '{"total_count": 0, "check_runs": []}' ;;
  # Matched explicitly and BEFORE the reads below: a heal comment quotes a run URL, and a body
  # containing `actions/runs` would otherwise fall into the run-list arm and answer a fixture.
  # GH_COMMENT_FAIL makes the comment write FAIL (Copilot on #4565): the seal step's attempt marker is
  # its budget, and an unwritten marker must stop the repair — never launch it uncounted.
  *"issue comment"*)
    if [ -n "${GH_COMMENT_FAIL:-}" ]; then
      echo "gh: HTTP 403 (https://api.github.com/repos/x/y/issues/1/comments)" >&2
      exit 1
    fi
    ;;
  *"issue close"*)
    if [ -n "${GH_CLOSE_FAIL:-}" ]; then
      echo "gh: HTTP 403 (https://api.github.com/repos/x/y/issues/1)" >&2
      exit 1
    fi
    ;;
  *actions/workflows/main-cd.yml/runs*|*actions/runs/*/jobs*)
    if [ -n "${GH_RUNS_FAIL:-}" ]; then
      echo "gh: HTTP 502 (https://api.github.com/repos/x/y/actions/runs)" >&2
      exit 1
    fi
    asked="$*"
    case "$asked" in
      */jobs*) id="${asked##*actions/runs/}"
               jq --arg id "${id%%/*}" '{jobs: ([.workflow_runs[] | select("\\(.id)" == $id) | .jobs // []] | add // [])}' < "$GH_RUNS_FIXTURE" ;;
      *) jq '{workflow_runs: [.workflow_runs[] | select(.name == "Continuous Delivery (main)")]}' < "$GH_RUNS_FIXTURE" ;;
    esac
    ;;
  *compare/*) printf '{"status": "%s"}' "${GH_COMPARE_STATUS:-diverged}" ;;
  *commits/main*) printf '%s' "${GH_TIP_RESULT:-}" ;;
esac
exit 0
"""


def extract_step(root: Path, step_id: str) -> str:
    # 🚨 ONE step per id, across EVERY job — `workflow_yaml.step` refuses a duplicate, an absent
    # step, an empty `run:` and any `${{ }}` the harness would have to supply.
    try:
        return workflow_yaml.step_run(root / WORKFLOW, step_id)
    except workflow_yaml.WorkflowYamlError as e:
        die(str(e))


def die(msg: str):
    print(f"::error::{msg}")
    sys.exit(1)


def minutes_ago(minutes: float) -> str:
    at = datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(minutes=minutes)
    return at.strftime("%Y-%m-%dT%H:%M:%SZ")


REPO_ROOT = Path(__file__).resolve().parents[2]
# The end of every listing: a finished run from before the window `cd-live-publisher.py` reads.
OVER = {"id": 1, "run_number": 1, "name": "Continuous Delivery (main)", "status": "completed", "head_sha": "0" * 40,
        "created_at": "2026-01-01T00:00:00Z", "html_url": "https://example.invalid/actions/runs/1"}


def publishing(commit: str, minutes: float = 10, promote: str | None = None) -> list[dict]:
    """The jobs of a delivery run whose gate decided, `minutes` ago, to publish `commit`."""
    jobs = [{"name": "Resolve the target commit and decide whether to publish", "status": "completed",
             "conclusion": "success", "started_at": minutes_ago(minutes)},
            {"name": f"Ensure the portal-ai base this tree describes (for {commit[:7]})",
             "status": "completed", "conclusion": "success", "started_at": minutes_ago(minutes)}]
    if promote:
        jobs.append({"name": "Promote: tag the full set (all-or-nothing)", "status": "completed",
                     "conclusion": promote, "started_at": minutes_ago(1)})
    return jobs


# ── running one case ────────────────────────────────────────────────────────────────────────
def run_step(body: str, env: dict[str, str], rows: list[dict] | None, az_fail: bool = False,
             runs: list[dict] | None = None, calls_out: list[str] | None = None,
             cwd: str | None = None, checks: list[dict] | None = None):
    """Execute one extracted step. `cwd` runs it in a prepared tree — the seal step invokes
    `.github/scripts/check-release-availability.sh` BY PATH, so a case that wants to drive the
    probe's three outcomes puts its own script there. Nothing else about the step is rewritten;
    the real body decides, from the real exit code and the real log."""
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        binp = tmp / "bin"
        binp.mkdir()
        (binp / "az").write_text(AZ_STUB)
        (binp / "az").chmod(0o755)
        (binp / "gh").write_text(GH_STUB)
        (binp / "gh").chmod(0o755)
        calls = tmp / "gh_calls"
        calls.touch()
        fx = tmp / "fixture.json"
        fx.write_text(json.dumps(rows if rows is not None else []))
        out = tmp / "github_output"
        out.touch()
        # The runner provides these to every step; a step that writes its decision to the job
        # summary (the `decide` step does) dies on `set -u` without them. Supplying them here is
        # not indulgence — omitting them would make the harness fail for a reason that has nothing
        # to do with the logic under test, which is how a harness gets disabled.
        summary = tmp / "github_step_summary"
        summary.touch()

        e = dict(os.environ)
        e["PATH"] = f"{binp}:{e['PATH']}"
        e["AZ_FIXTURE"] = str(fx)
        e["GITHUB_OUTPUT"] = str(out)
        e["GITHUB_STEP_SUMMARY"] = str(summary)
        e.setdefault("GITHUB_REPOSITORY", "Systemorph/MeshWeaver")
        # The decide step reads these from `env:` on the runner (MeshWeaver#3376); a case may
        # override them.
        e.setdefault("SHA", "abc1234000000000000000000000000000000000")
        e.setdefault("RUN_ID", "1000")
        e.setdefault("REPO", "Systemorph/MeshWeaver")
        # The delivery line `gate` derives (policy `major-lines-run-separately`) and the branch whose
        # copy of main-cd.yml runs. Every case models the DEFAULT line unless it says otherwise —
        # which is exactly "main's behaviour is unchanged"; the main3 cases override both.
        e.setdefault("LINE", "main")
        e.setdefault("RUN_REF", "main")
        e.pop("GH_RUNS_FAIL", None)
        e.pop("GH_RUNS_FIXTURE", None)
        e.pop("GH_TIP_RESULT", None)
        # Same discipline as the four above: a knob left over from the caller's environment would
        # silently change what a case measures.
        e.pop("GH_ISSUE_RESULT", None)
        e.pop("GH_CLOSE_FAIL", None)
        for knob in ("AZ_TAGS", "AZ_TAGS_FAIL",
                     "GH_SEAL_COUNT", "GH_STOPPED_COUNT", "GH_VIEW_RESULT", "GH_CREATE_RESULT",
                     "GH_VIEW_FAIL", "GH_LIST_FAIL", "GH_COMMENT_FAIL", "GH_SEAL_RANK",
                     "GH_DISPATCH_FAIL", "GH_CHECK_FAIL", "GH_CHECKS_FIXTURE"):
            e.pop(knob, None)
        # `RUNNER_TEMP` is where the seal step writes the probe's log. The runner always provides
        # it; inherited from a developer's shell it would be absent and the step would fall back to
        # /tmp, which is shared — two concurrent cases would read each other's log.
        e["RUNNER_TEMP"] = str(tmp)
        e["GH_CALLS"] = str(calls)
        # Belt AND braces: the stub above shadows `gh` on PATH, and these leave a real `gh` — if one
        # is ever reached another way — with no credential to write with.
        for cred in ("GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN"):
            e[cred] = ""
        e["GH_CONFIG_DIR"] = str(tmp / "gh-config")
        if az_fail:
            e["AZ_FAIL"] = "1"
        else:
            e.pop("AZ_FAIL", None)
        # A run that names no head is on the commit the step asks about: HEAD for `handoff`, SHA elsewhere.
        head = env.get("GH_TIP_RESULT") or env.get("SHA") or e["SHA"]
        listed = [{"head_sha": head, "created_at": minutes_ago(5), **r} for r in runs or []]
        rf = tmp / "runs.json"
        rf.write_text(json.dumps({"workflow_runs": [*listed, OVER]}))
        e["GH_RUNS_FIXTURE"] = str(rf)
        # Same discipline as `runs`: a real `check_runs` payload the real script reduces.
        if checks is not None:
            cf = tmp / "checks.json"
            cf.write_text(json.dumps({"total_count": len(checks), "check_runs": checks}))
            e["GH_CHECKS_FIXTURE"] = str(cf)
        e.update(env)

        p = subprocess.run(["bash", "-c", body], env=e, cwd=cwd or str(REPO_ROOT), capture_output=True, text=True)
        # What the step ASKED GitHub to do is the subject of the ledger cases: a step that prints
        # "closing" and calls no `gh issue close` is exactly the defect #3176 records, and it is
        # invisible in stdout.
        if calls_out is not None:
            calls_out.extend(calls.read_text().splitlines())
        # The job summary is part of what a decision step SAYS, so a case asserting on the
        # decision's wording must be able to see it.
        return p.returncode, p.stdout + p.stderr + summary.read_text(), out.read_text()



# ── the DECIDE step: the path that only runs when main goes quiet ────────────────────────────
def run_decide_cases(root, case) -> None:
    """
    🚨 <b>#2643 — a code path gated on INACTIVITY gets no coverage from ordinary traffic.</b>

    `decide` chooses between building an image set and re-asserting the content bake
    (`bake_only`). The bake-only branch is reached only on a reconcile that finds a COMPLETE image
    set and nothing to build — i.e. only when nobody is pushing. On a busy trunk it never runs; its
    first execution was in production at 22:12 on a Friday, and it then failed nine times out of
    nine over 33 h before anyone noticed, because every fix-verifying push took the other branch.

    #2642 fixed the specific defect and this harness executes THAT step. What it did not do is
    remove the shape: the branch is still only exercised by silence. These cases exercise it on
    every run instead — the deliberate exercise the issue asks for, without waiting for the trunk
    to fall quiet or adding a dispatch input nobody remembers to use.

    The inputs are the ones the step reads from `env:`, so this drives the real decision logic
    rather than a restatement of it.
    """
    body = extract_step(root, DECIDE_STEP_ID)

    # A stub is only evidence about what it stubs; the same rule as the release step. If the
    # branch under test stops writing this output, every case below would pass vacuously.
    if "bake_only=true" not in body:
        die(
            f"step `{DECIDE_STEP_ID}` no longer writes `bake_only=true` — the branch these cases "
            "exercise is gone or renamed, so they would pass having tested nothing. Update the "
            "harness with the step."
        )

    # A RECONCILE (not a push): no workflow_run payload, so the step takes the reconcile path.
    reconcile = {
        "GREEN": "true", "PENDING": "false", "CONCL": "success",
        "SHORT": "abc1234", "REASON": "reconcile", "RELEVANT": "true",
        "AGE_MIN": "120", "FRESH_AGE_MIN": "120", "BATCH_WINDOW": "",
        "MAX_ATTEMPTS": "3", "RUN_URL": "https://example.invalid/run",
        "GH_TOKEN": "", "COMPLETE": "true",
    }

    rc, log, outputs = run_step(body, reconcile, None)
    case("a reconcile with a COMPLETE image set takes the bake-only branch",
         rc == 0 and "bake_only=true" in outputs, f"rc={rc} out={outputs!r} log={log}")
    case("...and it does NOT also publish an image set",
         "publish=true" not in outputs.replace("publish=true\n", "publish=true\n") or "publish=false" in outputs,
         f"out={outputs!r}")
    case("...and it says WHY, in the decision log",
         "complete image set" in log, f"log={log}")

    # The neighbour that must NOT be confused with it: an INCOMPLETE set on the same event is a
    # real build. If these two ever collapse into one, delivery either stops or doubles.
    rc, log, outputs = run_step(body, {**reconcile, "COMPLETE": "false"}, None)
    case("an INCOMPLETE image set on the same event still builds",
         rc == 0 and "bake_only=true" not in outputs, f"rc={rc} out={outputs!r} log={log}")

    # 🚨 The operator override (#2622). A complete image set for CORE's sha says nothing about
    # whether the portal HOSTS — which live in MeshWeaver.Plugins — changed. Without this, a
    # dispatch is a structural no-op for that case: reason=reconcile, COMPLETE=true, bake_only.
    rc, log, outputs = run_step(body, {**reconcile, "FORCE_REBUILD": "true"}, None)
    case("rebuild=true overrides a COMPLETE image set and publishes",
         rc == 0 and "publish=true" in outputs and "bake_only=true" not in outputs,
         f"rc={rc} out={outputs!r} log={log}")
    case("...and it says it was an explicit rebuild, not an ordinary publish",
         "rebuild" in log, f"log={log}")

    # The default must be unchanged: absent or false, the bake-only branch still wins. Without
    # this, "the override works" would also pass if the override were always on.
    rc, log, outputs = run_step(body, {**reconcile, "FORCE_REBUILD": "false"}, None)
    case("rebuild=false leaves the bake-only branch exactly as it was",
         rc == 0 and "bake_only=true" in outputs, f"rc={rc} out={outputs!r} log={log}")
    # 🚨 ONE COMMIT, ONE IMAGE SET (MeshWeaver#3376). The reconcile tick that fires while the
    # push-triggered run is still building must defer to it, on BOTH event paths, before any
    # other verdict — and it must say which run it deferred to.
    older = "https://example.invalid/actions/runs/999"
    older_run = [{"id": 999, "name": CD, "status": "in_progress", "html_url": older}]
    for reason, extra in (("reconcile", {"COMPLETE": "false"}),
                          ("push", {"COMPLETE": "false", "FRESH_AGE_MIN": "999999"})):
        rc, log, outputs = run_step(body, {**reconcile, "REASON": reason, **extra}, None, runs=older_run)
        case(f"an OLDER run still publishing this sha defers the {reason} path (#3376)",
             rc == 0 and "publish=false" in outputs and older in log and "bake_only=true" not in outputs,
             f"rc={rc} out={outputs!r} log={log}")
    # GitHub reports a run held behind a concurrency group as `pending`; that exact status escaped the
    # old queued/in_progress enumeration and let the scheduled reconcile duplicate the delivery.
    pending = {
        "id": 999,
        "name": "Continuous Delivery (main)",
        "status": "pending",
        "html_url": "https://example.invalid/actions/runs/999",
    }
    rc, log, outputs = run_step(
        body,
        {**reconcile, "REASON": "reconcile", "COMPLETE": "false"},
        None,
        runs=[pending],
    )
    case("a PENDING older delivery defers the reconcile instead of duplicating it",
         rc == 0 and "publish=false" in outputs and pending["html_url"] in log,
         f"rc={rc} out={outputs!r} log={log}")

    # And the probe must be inert when nothing is in flight: the same inputs with an empty answer
    # publish exactly as they did before the probe existed. Without this, "defers" would also
    # pass if the step deferred unconditionally.
    rc, log, outputs = run_step(body, {**reconcile, "REASON": "reconcile", "COMPLETE": "false"}, None)
    case("...and with nothing in flight the same reconcile still builds",
         rc == 0 and "publish=true" in outputs, f"rc={rc} out={outputs!r} log={log}")

    # 🚨 A REQUESTED REBUILD IS NOT A DUPLICATE (Plugins#5746). The older run on this sha resolved
    # Plugins' HEAD before the merge that asked for the rebuild and built nothing; deferring to it
    # dropped the request while both lanes read green. Negative control: the SAME inputs without
    # rebuild still defer (above); positive: with rebuild=true the step publishes and says why.
    for reason, extra in (("reconcile", {"COMPLETE": "true"}), ("reconcile", {"COMPLETE": "false"})):
        rc, log, outputs = run_step(
            body, {**reconcile, "REASON": reason, **extra, "FORCE_REBUILD": "true"}, None, runs=older_run)
        case(f"rebuild=true does NOT defer to an older run on the sha (complete={extra['COMPLETE']})",
             rc == 0 and "publish=true" in outputs and "NOT deferring" in log,
             f"rc={rc} out={outputs!r} log={log}")
    rc, log, outputs = run_step(
        body, {**reconcile, "REASON": "reconcile", "COMPLETE": "true", "FORCE_REBUILD": "false"},
        None, runs=older_run)
    case("...and an older run still defers the SAME reconcile when rebuild is not requested",
         rc == 0 and "publish=false" in outputs and older in log,
         f"rc={rc} out={outputs!r} log={log}")

    # ── THE LEDGER RECORDS A FAILURE, NOT A CADENCE (MeshWeaver#4687) ────────────────────────
    #
    # 🚨 <b>109 issues of a 109-issue population recorded a delivery that had not failed.</b>
    # `CD: main <sha> has an incomplete image set` says, in its body, *every self-updating install
    # stays on the previous image*. Measured over every one ever filed: 28 were opened while the
    # deployable set was COMPLETE and only the plugins pair tag was behind; of the 25 most recent
    # of the rest, 19 were opened before any CD run for that commit had been created at all.
    # Neither is a failure. The two cases below are the ones that would have failed before the
    # fix, and each is paired with the control that fires the alarm — so "quieter" can never be
    # mistaken for "muted".
    #
    # The subject is what the step ASKED GITHUB TO DO. A decision that prints nothing alarming and
    # still calls `gh issue create` is exactly the defect, and it is invisible in stdout — so these
    # read GH_CALLS.
    ledger = {**reconcile, "REASON": "reconcile", "GH_VIEW_RESULT": "0", "GH_ISSUE_RESULT": ""}

    # 🚨 THE PAIR TAG IS RETIRED (policy `platform-module-deploy-separate`), and with it the
    # `HOSTS_STALE` branch that rebuilt the portal whenever MeshWeaver.Plugins `main` had moved
    # (#2622, #4688). A complete set is bake-only whatever a stale caller still passes; a host
    # change reaches the image only through an explicit `rebuild` (Plugins' relevance-classified
    # dispatch). Fed the retired input on purpose: a decide step that still read it would build.
    calls: list[str] = []
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "true", "HOSTS_STALE": "true"}, None,
                                calls_out=calls)
    filed = [c for c in calls if "issue create" in c or "issue comment" in c]
    case("a COMPLETE set is bake-only even if the retired HOSTS_STALE input is set — no plugins-move rebuild",
         rc == 0 and "bake_only=true" in outputs and "publish=true" not in outputs,
         f"rc={rc} out={outputs!r} log={log}")
    case("...and files NOTHING on the ci-failure ledger",
         not filed, f"calls={filed!r} log={log}")
    # MUTATION CONTROL: put the retired branch back and the same inputs must build — otherwise the
    # case above would pass on a step that never looked at the variable at all.
    retired_branch = (
        'if [ "$COMPLETE" = "true" ] && [ "${HOSTS_STALE:-false}" = "true" ] \\\n'
        '   && [ "$GREEN" = "true" ] && [ "${FORCE_REBUILD:-false}" != "true" ]; then\n'
        '  decision true "host pairing behind"\n'
        '  exit 0\n'
        'fi\n')
    # `body` is the YAML-dedented `run:` block, so the anchor carries no workflow indentation.
    anchor = 'if [ "$COMPLETE" = "true" ] && [ "${FORCE_REBUILD:-false}" != "true" ]; then\n'
    mutated = body.replace(anchor, retired_branch + anchor, 1)
    rc, log, outputs = run_step(mutated, {**ledger, "COMPLETE": "true", "HOSTS_STALE": "true"}, None)
    case("MUTATION CONTROL: the retired HOSTS_STALE branch, put back, DOES build on the same inputs",
         mutated != body and rc == 0 and "publish=true" in outputs, f"rc={rc} out={outputs!r} log={log}")
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "true", "FORCE_REBUILD": "true"}, None)
    case("...and an explicit `rebuild` (Plugins' host-change dispatch) still builds a complete set",
         rc == 0 and "publish=true" in outputs, f"rc={rc} out={outputs!r} log={log}")

    calls = []
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "false", "ATTEMPTED": "false"}, None,
                                calls_out=calls)
    filed = [c for c in calls if "issue create" in c or "issue comment" in c]
    case("a green commit NO publisher has staged layers for is published, not alarmed about",
         rc == 0 and "publish=true" in outputs, f"rc={rc} out={outputs!r} log={log}")
    case("...and nothing is written to the ci-failure ledger",
         not filed, f"calls={filed!r} log={log}")

    # 🚨 THE NEGATIVE CONTROL, and the reason this is not a mute. The SAME inputs, with the one
    # fact that distinguishes a failure — a publisher already staged layers for this commit and
    # never reached `promote` — must still open the issue and record the attempt.
    calls = []
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "false", "ATTEMPTED": "true"}, None,
                                calls_out=calls)
    case("an ATTEMPTED delivery that left staging layers behind still files the ci-failure issue",
         rc == 0 and any("issue create" in c for c in calls), f"calls={calls!r} log={log}")
    case("...and still records the attempt against the budget",
         any("issue comment" in c for c in calls) and "attempt 1/3" in log,
         f"calls={calls!r} log={log}")
    case("...and still publishes",
         "publish=true" in outputs, f"out={outputs!r}")

    # An UNANSWERED probe must fail towards the ledger: a registry read that did not complete is
    # not evidence that nothing was attempted, and the cost of a missed delivery hole is higher
    # than the cost of one extra comment.
    calls = []
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "false", "ATTEMPTED": ""}, None,
                                calls_out=calls)
    case("an EMPTY attempt probe fails towards the ledger, never towards silence",
         rc == 0 and any("issue create" in c for c in calls), f"calls={calls!r} log={log}")

    # And the branch must not swallow the case it was never about: a commit whose required check
    # settled RED still gets the blocked report, whatever the attempt probe says.
    calls = []
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "false", "ATTEMPTED": "false",
                                       "GREEN": "false", "CONCL": "failure", "AGE_MIN": "300",
                                       "GH_ISSUE_RESULT": "77"}, None, calls_out=calls)
    case("a settled-RED required check is still reported, attempt probe or not",
         rc == 0 and "publish=false" in outputs and any("issue comment" in c for c in calls),
         f"rc={rc} out={outputs!r} calls={calls!r} log={log}")

    # 🚨 <b>A STAGING TAG IS NOT EVIDENCE OF FAILURE WHILE ITS RUN IS ALIVE.</b>
    # (Copilot on MeshWeaver#4687.) The in-flight tie-break filters to LOWER run ids so that two
    # runs deciding at once cannot both defer — which means a NEWER run can be mid-publish here.
    # Measured on `0dadacc`: the scheduled run was created 34 s BEFORE the genuine delivery run.
    newer_live = {
        "id": 2000,  # > RUN_ID (1000): invisible to the older-only tie-break, visible to the ledger's
        "name": "Continuous Delivery (main)",
        "status": "in_progress",
        "html_url": "https://example.invalid/actions/runs/2000",
    }
    calls = []
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "false", "ATTEMPTED": "true"}, None,
                                runs=[newer_live], calls_out=calls)
    case("a NEWER live run on this sha does NOT defer the publish (the tie-break is unchanged)",
         rc == 0 and "publish=true" in outputs, f"rc={rc} out={outputs!r} log={log}")
    case("...and its staged layers are read as a publication in progress, so nothing is filed",
         not [c for c in calls if "issue create" in c or "issue comment" in c],
         f"calls={calls!r} log={log}")
    case("...and the decision names the run it deferred the LEDGER to",
         newer_live["html_url"] in log, f"log={log}")

    # The control on that pair: the identical inputs with NO live run must still file. Without it,
    # "does not file" would also pass if the ledger had simply been removed.
    calls = []
    rc, log, outputs = run_step(body, {**ledger, "COMPLETE": "false", "ATTEMPTED": "true"}, None,
                                runs=[], calls_out=calls)
    case("MUTATION CONTROL: with no live run the same staged layers DO open the issue",
         rc == 0 and any("issue create" in c for c in calls), f"calls={calls!r} log={log}")

    # ── THE ALARMS OF 2026-12-20..27: another run was building the commit, under another head ─────
    # Ten of ten. #10377: 17194 was building 9a723ed, its head_sha was the tip 05b78c6, its layers were
    # staged. #10372: the run at work was the NEWER one, and the asker carried a `rebuild` request.
    commit, tip = "9a723ed1a843f7016686e4ea1d666e1e8a56be14", "05b78c6b34760e905330a656c2fa07c7df1bc38c"
    at_work = {"name": CD, "status": "in_progress", "head_sha": tip, "html_url": "https://example.invalid/at-work"}
    alarm = {**ledger, "COMPLETE": "false", "ATTEMPTED": "true", "SHA": commit, "SHORT": commit[:7]}

    def asked(env: dict, others: list[dict]) -> tuple[bool, bool, str]:
        """(publishes, writes the ledger, the evidence)"""
        calls: list[str] = []
        rc, log, outputs = run_step(body, env, None, runs=others, calls_out=calls)
        return ("publish=true" in outputs, any("issue create" in c or "issue comment" in c for c in calls),
                f"rc={rc} out={outputs!r} calls={calls!r} log={log}")

    for rid, which in ((900, "an older"), (2000, "a newer")):
        for reason in ("reconcile", "push"):
            builds, files, seen = asked({**alarm, "REASON": reason, "FRESH_AGE_MIN": "999999"},
                                        [{**at_work, "id": rid, "jobs": publishing(commit)}])
            case(f"#10377: {which} run is building this commit under another head: the {reason} path builds nothing and files nothing",
                 not builds and not files and at_work["html_url"] in seen, seen)
    builds, files, seen = asked({**alarm, "FORCE_REBUILD": "true"}, [{**at_work, "id": 2000, "jobs": publishing(commit)}])
    case("#10372: a requested rebuild still builds, and files nothing while another run is on the commit",
         builds and not files, seen)
    # The real failures, each one fact away from the case above. All build AND file.
    for why, run_ in (("its promotion failed", {**at_work, "id": 900, "jobs": publishing(commit, promote="failure")}),
                      ("the run is over without a set", {**at_work, "id": 900, "status": "completed", "jobs": publishing(commit)}),
                      ("its gate started more than two hours ago", {**at_work, "id": 900, "jobs": publishing(commit, 121)}),
                      ("it builds a commit that does not contain this one", {**at_work, "id": 900, "jobs": publishing("3153e9e")})):
        builds, files, seen = asked(alarm, [run_])
        case(f"a REAL gap ({why}): the run builds the set and files the issue", builds and files, seen)
    builds, files, seen = asked({**alarm, "GH_COMPARE_STATUS": "ahead"}, [{**at_work, "id": 900, "jobs": publishing(tip)}])
    case("a run that builds a LATER state containing this commit delivers it: nothing is built or filed",
         not builds and not files, seen)
    builds, files, seen = asked({**alarm, "GH_RUNS_FAIL": "1"}, [{**at_work, "id": 900, "jobs": publishing(commit)}])
    case("an UNREADABLE run list builds and files, with a warning: never silence",
         builds and files and "::warning::the live-publisher probe failed" in seen, seen)

    # ── MeshWeaver#8066: ONE delivery answer, read by `decide` too ───────────────────────────
    # A test-only commit (`ed888fd`): no set of its own (COMPLETE empty — the probe is not asked for
    # a commit that changed no image input), delivered by the complete newest set `ecf71b4`. Both
    # paths must decline to build, touch no ledger, and name the set that delivers it.
    for reason, extra in (("reconcile", {}), ("push", {"FRESH_AGE_MIN": "999999"})):
        calls = []
        rc, log, outputs = run_step(
            body, {**ledger, "REASON": reason, "COMPLETE": "", "DELIVERED": "true",
                   "DELIVERED_BY": "ecf71b4", "ATTEMPTED": "", **extra},
            None, runs=[], calls_out=calls)
        case(f"a test-only commit DELIVERED by the newest set builds nothing on the {reason} path (#8066)",
             rc == 0 and "publish=false" in outputs and "bake_only=true" not in outputs and "ecf71b4" in log
             and not any("issue" in c for c in calls), f"rc={rc} out={outputs!r} calls={calls!r} log={log}")
    # 🚨 The SAME commit when the newest set is torn — `relevant=false`, but `delivered=false`: it
    # is NOT skipped onto a set nobody can pull. It publishes (a heal), on both paths. Before #8066
    # the raw `relevant=false` skipped it.
    for reason, extra in (("reconcile", {"ATTEMPTED": "false"}), ("push", {"FRESH_AGE_MIN": "999999"})):
        rc, log, outputs = run_step(
            body, {**ledger, "REASON": reason, "COMPLETE": "", "DELIVERED": "false", "DELIVERED_BY": "",
                   "RELEVANT": "false", **extra},
            None, runs=[])
        case(f"...but with the newest set TORN the same commit publishes on the {reason} path",
             rc == 0 and "publish=true" in outputs, f"rc={rc} out={outputs!r} log={log}")
    # A requested `rebuild` (MeshWeaver.Plugins' host-change dispatch) must not be swallowed by a
    # test-only core tip: it falls through to the publish branches.
    rc, log, outputs = run_step(
        body, {**ledger, "COMPLETE": "", "DELIVERED": "true", "DELIVERED_BY": "ecf71b4",
               "FORCE_REBUILD": "true", "ATTEMPTED": "false"},
        None, runs=[])
    case("...and rebuild=true on a delivered test-only tip still publishes",
         rc == 0 and "publish=true" in outputs, f"rc={rc} out={outputs!r} log={log}")


# ── the DELIVERED_BY step: the one answer to "which set delivers this commit?" ──────────────
def run_delivered_by_cases(root, case) -> None:
    """
    🚨 <b>MeshWeaver#8066 — three readers, three answers.</b>

    `decide` skipped a test-only commit under policy `image-rebuild-own-inputs`; `verdict` and
    `handoff` judged the same commit by its OWN image set and went red on it. `delivered_by` is now
    the one answer. These cases execute it with the REAL step body and a stand-in for
    `check-image-set.sh` (the step calls it by path, so a prepared tree supplies one whose exit code
    the case chooses), and assert both what it answers and which set it ASKED about.
    """
    body = extract_step(root, DELIVERED_BY_STEP_ID)
    if ".github/scripts/check-image-set.sh" not in body:
        die(f"step `{DELIVERED_BY_STEP_ID}` no longer probes the newest set with check-image-set.sh — "
            "the torn-set arm below would test nothing. Update the harness with the step.")

    def drive(env, probe_rc=0):
        with tempfile.TemporaryDirectory() as td:
            tree = Path(td) / "tree"
            scripts = tree / ".github" / "scripts"
            scripts.mkdir(parents=True)
            asked = Path(td) / "asked"
            probe = scripts / "check-image-set.sh"
            probe.write_text(f'#!/usr/bin/env bash\necho "$*" >> "{asked}"\nexit {probe_rc}\n')
            probe.chmod(0o755)
            rc, log, outputs = run_step(body, env, None, cwd=str(tree))
            return rc, log, outputs, (asked.read_text().split() if asked.exists() else [])

    base = {"SHORT": "ed888fd", "COMPLETE": "", "RELEVANT": "false", "NEWEST_SHORT": "ecf71b4"}

    rc, log, out, asked = drive(base)
    case("a test-only commit whose newest published set is complete is delivered BY that set",
         rc == 0 and "delivered=true" in out and "delivered_by=ecf71b4" in out and asked == ["ecf71b4"],
         f"rc={rc} out={out!r} asked={asked} log={log}")

    rc, log, out, asked = drive(base, probe_rc=1)
    case("...but a TORN newest set delivers nothing (delivered=false)",
         rc == 0 and "delivered=false" in out and "delivered_by=\n" in out, f"rc={rc} out={out!r} log={log}")

    rc, log, out, asked = drive({**base, "RELEVANT": "true"})
    case("a commit WITH an image change and no set of its own is NOT delivered, and no other set is asked",
         rc == 0 and "delivered=false" in out and asked == [], f"rc={rc} out={out!r} asked={asked} log={log}")

    rc, log, out, asked = drive({**base, "RELEVANT": ""})
    case("...and an unanswered relevance (empty) is treated as relevant, never as a skip",
         rc == 0 and "delivered=false" in out and asked == [], f"rc={rc} out={out!r} asked={asked} log={log}")

    rc, log, out, asked = drive({**base, "COMPLETE": "true", "RELEVANT": "true"})
    case("a commit with its OWN complete set is delivered by itself",
         rc == 0 and "delivered=true" in out and "delivered_by=ed888fd" in out and asked == [],
         f"rc={rc} out={out!r} asked={asked} log={log}")

    rc, log, out, asked = drive({**base, "NEWEST_SHORT": ""})
    case("no newest published set at all delivers nothing",
         rc == 0 and "delivered=false" in out and asked == [], f"rc={rc} out={out!r} asked={asked} log={log}")


# ── the ATTEMPTED step: the registry probe the ledger's evidence comes from ───────────────────
def run_attempted_cases(root, case) -> None:
    """
    🚨 <b>A probe whose output is injected into the next step is covered by nothing.</b>

    Every `decide` case above hands `ATTEMPTED` in as an environment value, so a malformed
    `--query`, the wrong repository, or a broken empty/error branch would pass all of them while
    the production probe answered the wrong thing every hour. (Copilot on MeshWeaver#4687.)
    These execute the real step against a stub `az` that models `acr repository show-tags` per
    repository, so the prefix filter and the repository list are the things under test.
    """
    body = extract_step(root, ATTEMPTED_STEP_ID)

    # A stub is only evidence about what it stubs.
    if "show-tags" not in body:
        die(f"step `{ATTEMPTED_STEP_ID}` no longer reads the registry's tags — these cases would "
            "pass having tested nothing. Update the harness with the step.")

    env = {"SHORT": "abc1234"}

    rc, log, outputs = run_step(body, env, None)
    case("no staging tag anywhere answers `attempted=false` — nothing was tried",
         rc == 0 and "attempted=false" in outputs, f"rc={rc} out={outputs!r} log={log}")

    # 🚨 EACH publishing repository on its own. The three .NET legs stage in PARALLEL, so a run
    # whose migration leg staged and whose portal leg died before its push leaves NO portal marker
    # — and a probe that looked only at `memex-portal-ai` would answer "nothing was attempted"
    # over exactly the torn set the ledger exists to record.
    for repo in ("memex-portal-ai", "memex-migration", "mw-plugin-test"):
        rc, log, outputs = run_step(
            body, {**env, "AZ_TAGS": f"{repo}=staging-abc1234-777"}, None)
        case(f"a staging tag in {repo} ALONE answers `attempted=true`",
             rc == 0 and "attempted=true" in outputs, f"rc={rc} out={outputs!r} log={log}")

    # The prefix filter is the step's own `--query`, executed by real jmespath: a staging tag for a
    # DIFFERENT commit must not be read as this one's attempt.
    rc, log, outputs = run_step(
        body, {**env, "AZ_TAGS": "memex-portal-ai=staging-def5678-777,abc1234,3.0.0-ci.42"}, None)
    case("a staging tag for ANOTHER commit is not this commit's attempt",
         rc == 0 and "attempted=false" in outputs, f"rc={rc} out={outputs!r} log={log}")

    # 🚨 FAILS TOWARDS THE ALARM, and only towards it: one unreadable repository is enough, because
    # the cost of a spurious issue is a comment and the cost of a missed one is a silent hole.
    rc, log, outputs = run_step(body, {**env, "AZ_TAGS_FAIL": "memex-migration"}, None)
    case("an UNREADABLE repository answers `attempted=true`, never `false`",
         rc == 0 and "attempted=true" in outputs, f"rc={rc} out={outputs!r} log={log}")
    case("...and says so as a warning naming the repository it could not read",
         "::warning::" in log and "memex-migration" in log, f"log={log}")
    # ...and the loop ends there (#10288): the answer is `true` whatever the others say, and every read
    # that gets no answer costs minutes. Two cannot be read; only the first is asked, so only it is named.
    rc, log, outputs = run_step(body, {**env, "AZ_TAGS_FAIL": "memex-portal-ai,mw-plugin-test"}, None)
    warned = [line for line in log.splitlines() if line.startswith("::warning::")]
    case("the repositories after the first unreadable one are not asked, and the answer is the same",
         rc == 0 and "attempted=true" in outputs and len(warned) == 1 and "memex-portal-ai" in warned[0]
         and "mw-plugin-test" not in log, f"rc={rc} out={outputs!r} log={log}")


# ── the VERDICT step: the one that told main it was broken when it was not ───────────────────
# The runs the cases below replay, verbatim from the API on 2026-09-07. 7962/7964 are the
# `workflow_run` twins that were mid-publish; 7963/7965 are the scheduled reconciles that accused
# them of a stuck delivery.
CD = "Continuous Delivery (main)"
SHA_7962 = "6577052de389ff15ad3c94c78cb132e17d542590"
SHA_7964 = "93dd88941" + "0" * 31


def wf_run(rid: int, status: str, started: str, name: str = CD) -> dict:
    return {
        "id": rid,
        "name": name,
        "status": status,
        "run_started_at": started,
        "created_at": minutes_ago(30),
        "html_url": f"https://github.com/Systemorph/MeshWeaver/actions/runs/{rid}",
    }


def run_verdict_cases(root, case) -> None:
    """
    🚨 <b>MeshWeaver#3513 — the hourly reconcile red on its own twin's in-flight publish.</b>

    `delivery-verdict` used to conclude "delivery is stuck" from four gate outputs that describe
    main at ONE INSTANT (`reason=reconcile publish=false complete=false green=true`). That triple
    is also what a reconcile looks like while its `workflow_run` twin is halfway through creating
    the image set — so on 2026-09-07 runs 7963 and 7965 each failed main's CD with an accusation
    that was false forty minutes before the same commits sealed.

    The step now asks its own question before making the claim, and these cases are the two arms
    that make the answer worth anything: it must STILL go red when nothing is publishing (the
    coverage that must not be lost), and it must NOT go red on the 7963/7965 shape. Every case
    drives the REAL `cd-live-publisher.py` over a `workflow_runs` payload, because that script IS the
    discriminator — an answer handed to the step would prove nothing about it.
    """
    body = extract_step(root, VERDICT_STEP_ID)

    # A stub is only evidence about what it stubs. If the step stops probing the run list, or stops
    # being able to say "stuck" at all, every case below would pass having tested nothing.
    for needle, why in (
        ("cd-live-publisher.py", "no longer probes the run list, so the in-flight arm tests nothing"),
        ("Delivery is stuck", "no longer carries the stuck accusation, so the red arm tests nothing"),
    ):
        if needle not in body:
            die(f"step `{VERDICT_STEP_ID}` {why} (missing `{needle}`). Update the harness with the step.")

    # The 7963 shape, exactly: a scheduled reconcile, main green, image set incomplete, published
    # nothing. Everything below varies ONLY what the run list answers.
    shape = {
        "REASON": "reconcile", "PUBLISH": "false", "COMPLETE": "false", "GREEN": "true",
        "CONCLUSION": "completed/success", "SHA": SHA_7962, "SHORT": "6577052",
        "GATE_RESULT": "success", "UPSTREAM_EVENT": "", "UPSTREAM_BRANCH": "",
        "GITHUB_EVENT_NAME": "schedule", "RUN_ID": "34071948741", "GH_TOKEN": "",
    }
    me = wf_run(34071948741, "in_progress", "2026-09-07T01:06:58Z")          # run 7963 itself
    twin = wf_run(34069402974, "in_progress", "2026-09-07T00:18:33Z")        # run 7962, mid-publish
    twin["jobs"] = publishing(SHA_7962)
    done = wf_run(34067890019, "completed", "2026-09-06T23:48:02Z")
    other = wf_run(34069999999, "in_progress", "2026-09-07T01:00:00Z", name="MeshWeaver Build and Test")

    # ── ARM 1: THE COVERAGE THAT MUST NOT BE LOST ────────────────────────────────────────────
    # A genuinely incomplete set with NO publish in flight. This is the state the job exists for,
    # and it is the arm that would silently disappear if the fix had been "skip while busy".
    rc, log, outputs = run_step(body, shape, None, runs=[me, done])
    case("a green, incomplete main with NOTHING in flight is still RED",
         rc != 0 and "Delivery is stuck" in log, f"rc={rc} log={log}")
    case("...and the red now carries the negative finding that makes it a measurement",
         "NO non-completed run of this workflow is publishing" in log, f"log={log}")
    case("...and it claims no deferral",
         "deferred_to=" not in outputs, f"out={outputs!r}")

    # 🚨 THE SELF-EXCLUSION CASE. The reconcile is ITSELF `in_progress` in the very list it reads.
    # Drop the script's own-run exclusion and this alarm is disabled forever, in every state,
    # with a green tick — strictly worse than the false red it was fixed for. ARM 1 above already
    # contains `me`; this asserts the point on a list where the self run is the ONLY candidate.
    rc, log, outputs = run_step(body, shape, None, runs=[me])
    case("a reconcile does NOT count ITSELF as the publication in flight",
         rc != 0 and "Delivery is stuck" in log, f"rc={rc} log={log}")

    # A live run of a DIFFERENT workflow on the same commit is not a publication either — a
    # re-run of Build-and-Test must never silence CD's delivery alarm.
    rc, log, outputs = run_step(body, shape, None, runs=[me, other])
    case("a live run of ANOTHER workflow on the same sha does not count",
         rc != 0 and "Delivery is stuck" in log, f"rc={rc} log={log}")

    # A run that has FINISHED is not in flight. Without the status filter, every commit that ever
    # had a CD run would read as "publishing".
    rc, log, outputs = run_step(body, shape, None, runs=[me, done, wf_run(34068000000, "completed", "x")])
    case("a COMPLETED run on the same sha does not count as in flight",
         rc != 0 and "Delivery is stuck" in log, f"rc={rc} log={log}")

    # ── A GATE THAT WAS ENDED HALF-WAY (#10285) ──────────────────────────────────────────────
    # Run 51915014516: a registry read held the gate until its 15 minutes were over. The commit was
    # named and `green`, the image probe never ran, and the step said "INCOMPLETE … stuck" of a set
    # another run had published 15 minutes earlier.
    ended = {**shape, "GATE_RESULT": "cancelled", "PUBLISH": "", "COMPLETE": "", "DELIVERED": ""}
    for reason in ("reconcile", "push"):
        for result in ("cancelled", "failure"):
            rc, log, outputs = run_step(body, {**ended, "REASON": reason, "GATE_RESULT": result}, None, runs=[me, twin])
            case(f"a gate that ended '{result}' on a {reason} is RED and claims nothing about the images",
                 rc != 0 and f"ended '{result}'" in log and "Delivery is stuck" not in log
                 and "INCOMPLETE" not in log and "deferred_to=" not in outputs, f"rc={rc} log={log}")

    # ── ARM 2: THE 7963 / 7965 SHAPE ─────────────────────────────────────────────────────────
    rc, log, outputs = run_step(body, shape, None, runs=[me, twin, done])
    case("run 7963's exact conditions no longer red — its twin 7962 was mid-publish",
         rc == 0, f"rc={rc} log={log}")
    case("...and the step does not accuse delivery of being stuck",
         "Delivery is stuck" not in log, f"log={log}")
    case("...and it names the run, its status, and since when — not a bare 'skipping'",
         all(s in log for s in ("34069402974", "in_progress", twin["jobs"][0]["started_at"])), f"log={log}")
    case("...and it states its own falsification condition, so nobody reads it as a disabled alarm",
         "suppressed ONLY while" in log and "goes RED" in log, f"log={log}")
    case("...and it hands the run id to the summary step as a POSITIVE finding",
         "deferred_to=34069402974" in outputs and "deferred_status=in_progress" in outputs,
         f"out={outputs!r}")

    # The same publisher under another head_sha, as on every dispatched delivery whose tip has moved.
    rc, log, outputs = run_step(body, shape, None, runs=[me, {**twin, "head_sha": "f" * 40}])
    case("a run that builds this commit under ANOTHER head counts as its publisher",
         rc == 0 and "deferred_to=34069402974" in outputs, f"rc={rc} log={log}")
    rc, log, outputs = run_step(body, shape, None, runs=[me, {**twin, "jobs": publishing("3153e9e")}])
    case("...and one on this very head that builds another commit does NOT",
         rc != 0 and "Delivery is stuck" in log, f"rc={rc} log={log}")

    # Run 7965, the second false red of the night, on the other commit.
    twin_7964 = wf_run(34072269844, "in_progress", "2026-09-07T01:12:30Z")
    me_7965 = wf_run(34073867519, "in_progress", "2026-09-07T01:42:12Z")
    rc, log, outputs = run_step(body,
                                {**shape, "SHA": SHA_7964, "SHORT": "93dd889", "RUN_ID": "34073867519"},
                                None, runs=[me_7965, twin_7964])
    case("run 7965's exact conditions no longer red either — twin 7964 was mid-publish",
         rc == 0 and "34072269844" in log and "Delivery is stuck" not in log, f"rc={rc} log={log}")

    # A run WAITING for a runner is not stuck delivery either, and the message must say which of
    # the two it saw rather than flattening them into one word.
    rc, log, outputs = run_step(body, shape, None,
                                runs=[me, wf_run(34069402974, "queued", "2026-09-07T01:05:00Z")])
    case("a QUEUED run counts as a live publication, and is reported as queued",
         rc == 0 and "queued" in log, f"rc={rc} log={log}")

    # A run held behind a concurrency group is `pending`, not `queued`. This is the exact state
    # that escaped both the decision and verdict probes on 2026-09-10.
    rc, log, outputs = run_step(body, shape, None,
                                runs=[me, wf_run(34069402974, "pending", "2026-09-10T17:07:55Z")])
    case("a PENDING run counts as a live publication, and is reported as pending",
         rc == 0 and "pending" in log and "deferred_status=pending" in outputs,
         f"rc={rc} out={outputs!r} log={log}")

    # A NEWER live run counts too. The gate's #3376 probe looks only at OLDER runs because it has
    # to break a deferral tie; this step decides nothing, so any live run falsifies "nobody is
    # publishing it". Encoded as a case so a future edit cannot quietly narrow it back.
    rc, log, outputs = run_step(body, shape, None,
                                runs=[me, wf_run(34079999999, "in_progress", "2026-09-07T01:07:30Z")])
    case("a NEWER live run on this sha falsifies 'stuck' just as an older one does",
         rc == 0 and "34079999999" in log, f"rc={rc} log={log}")

    # ── ARM 3: THE PROBE MUST NOT BECOME A SKIP-TRAPDOOR ─────────────────────────────────────
    # An unanswerable probe is not reassurance. If this ever passes, the fix has reintroduced the
    # exact defect AGENTS.md names: a gate that cannot run looking like a gate that passed.
    rc, log, outputs = run_step(body, {**shape, "GH_RUNS_FAIL": "1"}, None, runs=[me, twin])
    case("a FAILING probe fails the step — it never silences the alarm",
         rc != 0, f"rc={rc} log={log}")
    case("...and it names the probe as what went unanswered, not the delivery",
         "probe" in log and "FAILED" in log, f"log={log}")
    case("...and it claims no deferral it could not observe",
         "deferred_to=" not in outputs, f"out={outputs!r}")

    # ── THE PROBE IS NOT A BLANKET SILENCER ──────────────────────────────────────────────────
    # It sits inside ONE branch. Every other verdict must be exactly as loud as before, even with
    # a publication live on the commit — otherwise "a run is in flight" becomes a universal excuse.
    rc, log, outputs = run_step(body, {**shape, "REASON": "push", "GREEN": "false",
                                       "CONCLUSION": "completed/failure"}, None, runs=[me, twin])
    case("a push path on a RED main is still red, live run or not",
         rc != 0 and "settled RED" in log, f"rc={rc} log={log}")
    rc, log, outputs = run_step(body, {**shape, "REASON": "", "GATE_RESULT": "failure"},
                                None, runs=[me, twin])
    case("an EMPTY gate verdict is still red, live run or not",
         rc != 0 and "NO verdict" in log, f"rc={rc} log={log}")
    rc, log, outputs = run_step(body, {**shape, "REASON": "", "GATE_RESULT": "skipped",
                                       "GITHUB_EVENT_NAME": "workflow_run",
                                       "UPSTREAM_EVENT": "pull_request", "UPSTREAM_BRANCH": "feat/x"},
                                None, runs=[me, twin])
    case("a PR-triggered workflow_run is still the legitimate no-op it always was",
         rc == 0 and "not applicable" in log, f"rc={rc} log={log}")
    rc, log, outputs = run_step(body, {**shape, "REASON": "", "GATE_RESULT": "skipped",
                                       "GITHUB_EVENT_NAME": "workflow_run", "RUN_REF": "main",
                                       "UPSTREAM_EVENT": "push", "UPSTREAM_BRANCH": "main3"},
                                None, runs=[me, twin])
    case("a workflow_run for a push to ANOTHER line is a no-op on the default branch's file (main3 delivers itself)",
         rc == 0 and "not applicable" in log and "not a push to main" in log, f"rc={rc} log={log}")
    rc, log, outputs = run_step(body, {**shape, "REASON": "", "GATE_RESULT": "skipped",
                                       "GITHUB_EVENT_NAME": "workflow_run", "RUN_REF": "main",
                                       "UPSTREAM_EVENT": "push", "UPSTREAM_BRANCH": "main"},
                                None, runs=[me, twin])
    case("a skipped gate on a push to the default line is still RED (no verdict)",
         rc != 0 and "NO verdict" in log, f"rc={rc} log={log}")

    # The superseded-burst branch still resolves the tip through the API this step also uses for
    # the probe — proof the two reads did not get crossed when REPO moved into `env:`.
    rc, log, outputs = run_step(body, {**shape, "REASON": "push", "GREEN": "false",
                                       "CONCLUSION": "completed/cancelled",
                                       "GH_TIP_RESULT": "f" * 40}, None, runs=[me])
    case("a cancelled, superseded push is still a green no-op",
         rc == 0 and "superseded" in log, f"rc={rc} log={log}")
    rc, log, outputs = run_step(body, {**shape, "REASON": "push", "GREEN": "false",
                                       "CONCLUSION": "completed/cancelled",
                                       "GH_TIP_RESULT": SHA_7962}, None, runs=[me])
    case("a cancelled TIP is still red",
         rc != 0 and "is the TIP" in log, f"rc={rc} log={log}")

    # ── MeshWeaver#8066: A COMMIT DELIVERED BY THE NEWEST PUBLISHED SET IS NOT STUCK ─────────
    # Run 42769962027's exact shape: a reconcile on the test-only `ed888fd`, green, no image set of
    # its own (`complete=false`, as that run's probe answered), published nothing, nothing in
    # flight. The gate's one answer: delivered by `ecf71b4`, whose set is complete. Keyed on
    # `COMPLETE` this was RED four times — so this case fails on the old step.
    delivered = {**shape, "SHA": "ed888fdc46a94ca265ef9dc2a56bb839f2d6e6dc", "SHORT": "ed888fd",
                 "COMPLETE": "false", "DELIVERED": "true", "DELIVERED_BY": "ecf71b4"}
    rc, log, outputs = run_step(body, delivered, None, runs=[me])
    case("a reconcile on a test-only commit DELIVERED by the newest published set is green (#8066)",
         rc == 0 and "Delivery is stuck" not in log and "ecf71b4" in log, f"rc={rc} log={log}")
    # 🚨 THE COVERAGE THAT MUST NOT BE LOST: the same green, unpublished, nothing-in-flight commit
    # with NOTHING delivering it — it changed an image input, or the newest set is torn — is still
    # RED, whether the gate wrote `false` or (a step that did not run) nothing at all, and whether
    # or not the commit's own set was asked about (`complete` is not asked for a no-image-input
    # commit, so `complete=''` with an undelivered answer is the torn-newest-set shape — the old
    # step, which required a literal `complete=false`, was silent on it).
    for value in ("false", ""):
        for complete in ("false", ""):
            rc, log, outputs = run_step(body, {**delivered, "COMPLETE": complete, "DELIVERED": value,
                                               "DELIVERED_BY": ""}, None, runs=[me])
            case(f"...but the same commit with delivered='{value}' complete='{complete}' is still RED",
                 rc != 0 and "Delivery is stuck" in log, f"rc={rc} log={log}")
    # And `delivered=true` naming the commit's OWN set is the bake-only case — green as before, and
    # it must not claim another set delivers it.
    rc, log, outputs = run_step(body, {**delivered, "COMPLETE": "true", "DELIVERED_BY": "ed888fd"}, None, runs=[me])
    case("...and a commit delivered by its OWN set stays green without naming another set",
         rc == 0 and "needs none" not in log, f"rc={rc} log={log}")


# ── the HEAL step: the one that told a human to close an issue and then never closed one ─────
# The jobs that can still run when the gate's `publish` is not 'true', and why none of them publishes
# THIS run's build. A new job that is not held back by the gate must be added here with its reason.
RUNS_WITHOUT_PUBLISHING = {
    "preflight": "asserts inputs", "line": "derives the line", "gate": "decides",
    "reconcile-lines": "dispatches the other lines", "ladder-input-lines": "lists lines",
    "ladder-input": "reads the ladder's input",
    "arm": "arms a set from a promotion record, which only `promote` writes",
    "notify-platform-update": "announces what `arm` armed",
    "publish-bake": "needs `publish`, or `bake_only`, which the gate sets only when it does not publish",
    "delivery-verdict": "judges, and dispatches the fresh run", "alert-on-failure": "files the alert",
}
BAKE_CONDITION = ("always() && needs.gate.result == 'success' && ((needs.gate.outputs.publish == 'true' && "
                  "needs.promote.result == 'success') || needs.gate.outputs.bake_only == 'true')")


def overtaken_job_problems(workflow_text: str) -> list[str]:
    """What an overtaken run could still publish. A job is held back when its `if:` requires
    `publish == 'true'`, requires the success of a job that is held back, or carries no status
    function and needs one (GitHub then skips it)."""
    import yaml
    jobs = yaml.safe_load(workflow_text)["jobs"]
    condition = {n: " ".join(str(j.get("if", "")).split()) for n, j in jobs.items()}
    needs = {n: [j["needs"]] if isinstance(j.get("needs"), str) else j.get("needs", []) for n, j in jobs.items()}
    held: set[str] = set()
    while True:
        more = set()
        for name in set(jobs) - held:
            text = condition[name]
            required = [] if "||" in text else [part.strip() for part in text.split("&&")]
            own_status = re.search(r"\b(always|cancelled|failure)\(\)", text)
            if ("needs.gate.outputs.publish == 'true'" in required
                    or any(f"needs.{h}.result == 'success'" in required for h in held)
                    or (not own_status and held & set(needs[name]))):
                more.add(name)
        if not more:
            break
        held |= more
    problems = [f"{name} runs although the gate did not publish (if: {condition[name]!r})"
                for name in jobs if name not in held and name not in RUNS_WITHOUT_PUBLISHING]
    if condition["publish-bake"] != BAKE_CONDITION:
        problems.append(f"publish-bake's condition changed: {condition['publish-bake']!r}")
    if "steps.number.outputs.overtaken_by != '' && 'false'" not in jobs["gate"]["outputs"]["publish"]:
        problems.append("the gate's `publish` no longer turns false when the run is overtaken")
    if "delivery-verdict" not in needs["alert-on-failure"]:
        problems.append("a refused dispatch (red delivery-verdict) no longer files an alert")
    return problems


def run_overtaken_cases(root, case) -> None:
    """MeshWeaver#9936: newer code never goes out under a lower number. `cd-overtaken.py --self-test`
    proves the rule; these cases prove that the steps around it act on the answer."""
    number = extract_step(root, NUMBER_STEP_ID)
    renumber = extract_step(root, RENUMBER_STEP_ID)
    ask = {"RUN_NUMBER": "16524", "RUN_ID": "1", "RENUMBERED": "0", "GH_TOKEN": ""}
    for answer in ("16527", ""):
        with tempfile.TemporaryDirectory() as td:
            script = Path(td) / ".github/scripts/cd-overtaken.py"
            script.parent.mkdir(parents=True)
            script.write_text(f"print('a reason')\nprint('overtaken_by={answer}')\n")
            rc, log, outputs = run_step(number, ask, None, cwd=td)
        case(f"the gate relays the answer {answer!r} as its output, and reports it only when overtaken",
             rc == 0 and outputs == f"overtaken_by={answer}\n" and ("Not publishing" in log) == bool(answer),
             f"rc={rc} out={outputs!r} log={log}")
    rc, log, outputs = run_step(number, {**ask, "GH_RUNS_FAIL": "1"}, None, cwd=str(root))
    case("the REAL script with an unreadable run list publishes, with a warning",
         rc == 0 and outputs == "overtaken_by=\n" and "::warning::" in log, f"rc={rc} out={outputs!r} log={log}")

    commit = "81e9d6292eb5cd3f472b9b961ca68ed393579b8b"
    base = {"SHA": commit, "OVERTAKEN_BY": "16527", "REBUILD": "true", "RENUMBERED": "1", "GH_TOKEN": ""}
    calls: list[str] = []
    rc, log, _ = run_step(renumber, {**base, "LINE": "main3"}, None, calls_out=calls)
    case("an overtaken delivery is dispatched on its own line, keeping `rebuild` and counting the hop",
         rc == 0 and len(calls) == 1 and "workflow run main-cd.yml" in calls[0] and "--ref main3 " in calls[0]
         and "rebuild=true" in calls[0] and "renumbered=2" in calls[0], f"rc={rc} calls={calls} log={log}")
    rc, log, _ = run_step(renumber, {**base, "GH_DISPATCH_FAIL": "1"}, None)
    case("...and a refused dispatch is RED and names the commit, the line and the remedy",
         rc != 0 and "::error::" in log and commit in log and "NOT delivered" in log
         and "Dispatch main-cd.yml on main by hand (rebuild=true)" in log, f"rc={rc} log={log}")
    problems = overtaken_job_problems((root / WORKFLOW).read_text(encoding="utf-8"))
    case("an overtaken run can start no job that publishes, control's images included", not problems, f"{problems}")
    text = (root / WORKFLOW).read_text(encoding="utf-8")
    gated = "    needs: [gate, control-image, control-acceptance]\n    if: needs.gate.outputs.publish == 'true'\n"
    if gated not in text:
        die("the control-promote mutation control cannot apply: its `needs`/`if` changed. Re-point it.")
    leaky = overtaken_job_problems(text.replace(gated, gated.replace("needs.gate.outputs.publish == 'true'", "always()")))
    case("MUTATION CONTROL: a control-promote that ignores the gate is caught",
         any("control-promote" in p for p in leaky), f"{leaky}")

    # Without OVERTAKEN_BY both of these act: the verdict goes red, the handoff dispatches.
    stuck = {"REASON": "reconcile", "PUBLISH": "false", "COMPLETE": "false", "GREEN": "true",
             "CONCLUSION": "completed/success", "SHA": SHA_7962, "SHORT": "6577052", "GATE_RESULT": "success",
             "UPSTREAM_EVENT": "", "UPSTREAM_BRANCH": "", "GITHUB_EVENT_NAME": "schedule", "GH_TOKEN": ""}
    me = wf_run(1000, "in_progress", "2026-12-22T13:34:43Z")
    owed = {"SHA": "b" * 40, "PUBLISH": "false", "COMPLETE": "false", "PROMOTE_RESULT": "skipped",
            "DELIVERY_LEGS": "skipped", "HANDOFF_ELIGIBLE": "true", "WORKFLOW_FILE": "main-cd.yml",
            "GH_TOKEN": "", "GH_TIP_RESULT": "a" * 40}
    green = [{"name": "Consolidate test results", "status": "completed", "conclusion": "success",
              "started_at": "2026-12-22T13:00:00Z"}]
    for by in ("", "16527"):
        rc, log, _ = run_step(extract_step(root, VERDICT_STEP_ID), {**stuck, "OVERTAKEN_BY": by}, None, runs=[me])
        case(f"verdict, overtaken_by={by!r}: a handed-on delivery is green, an unpublished one stays red",
             (rc == 0) == bool(by), f"rc={rc} log={log}")
        calls = []
        rc, log, _ = run_step(extract_step(root, HANDOFF_STEP_ID), {**owed, "OVERTAKEN_BY": by}, None,
                              runs=[me], checks=green, calls_out=calls)
        case(f"handoff, overtaken_by={by!r}: an overtaken run is dispatched once, by `renumber` only",
             rc == 0 and any("workflow run" in c for c in calls) == (not by), f"rc={rc} calls={calls} log={log}")


def own_line_problems(workflow_text: str) -> list[str]:
    """MeshWeaver#10114, the wiring: nothing is tagged before `--admit` has run in the same job, and the
    gate lists no commits by reachability."""
    import yaml
    jobs = yaml.safe_load(workflow_text)["jobs"]
    problems = []
    for name, repository in (("promote", "mw-plugin-test"), ("control-promote", "memex-control")):
        steps = jobs[name]["steps"]
        admits = [i for i, s in enumerate(steps) if f"cd-superseded.py --admit --repository {repository}" in str(s.get("run", ""))]
        writes = [i for i, s in enumerate(steps) if "imagetools create" in str(s.get("run", ""))]
        if len(admits) != 1 or not writes or admits[0] > writes[0]:
            problems.append(f"{name} tags images before it asked whether the commit contains the published sets")
        elif {"if", "continue-on-error"} & set(steps[admits[0]]):
            problems.append(f"{name}'s containment check can be skipped or ignored")
    code = "\n".join(line for s in jobs["gate"]["steps"] for line in str(s.get("run", "")).splitlines()
                     if not line.lstrip().startswith("#"))
    if "commits?sha=" in code:
        problems.append("the gate lists commits by reachability; only first parents are states of the line")
    return problems


def run_own_line_cases(root, case) -> None:
    """MeshWeaver#10114: a set is a state its line really had, and contains the sets before it. The two
    scripts' self-tests prove the rules; these cases prove that the steps act on the answers."""
    def scripted(td: str, name: str, body: str) -> None:
        path = Path(td) / ".github/scripts" / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(body)

    try:
        target = workflow_yaml.step_run(root / WORKFLOW, "target", job_name="gate", expressions={
            "github.event_name": "schedule", "github.event.workflow_run.head_sha": ""})
    except workflow_yaml.WorkflowYamlError as e:
        die(str(e))
    sha, tip = "e" * 40, "c" * 40
    for held in ("0", "1", "290"):
        with tempfile.TemporaryDirectory() as td:
            scripted(td, "cd-target.py", f"print('a reason\\nsha={sha}\\ntip={tip}\\nheld_minutes={held}')")
            rc, log, out = run_step(target, {"GITHUB_RUN_ID": "7"}, None, cwd=td)
        case(f"target: the gate takes the script's commit and relays the wait ({held} min)",
             rc == 0 and f"sha={sha}\n" in out and f"tip={tip}\n" in out and f"held_minutes={held}\n" in out
             and "staging_tag=staging-eeeeeee-7\n" in out and ("### ⏳" in log) == (held != "0"), f"rc={rc} out={out} log={log}")
    for answer in ("import sys; print('::error::unreadable'); sys.exit(1)", "print('no commit')"):
        with tempfile.TemporaryDirectory() as td:
            scripted(td, "cd-target.py", answer)
            rc, log, out = run_step(target, {"GITHUB_RUN_ID": "7"}, None, cwd=td)
        case("target: no answer is RED and names no commit", rc != 0 and "::error::" in log and "sha=" not in out, f"rc={rc} out={out}")

    # #10511: `gate`'s own read of the required check, over the REAL script. The stub answers the commit's own
    # listing of check runs with nothing, as GitHub did for a tip that had been quiet for 43 hours.
    required = workflow_yaml.step_run(root / WORKFLOW, "required", job_name="gate", expressions={
        "github.repository": "Systemorph/MeshWeaver", "github.event.workflow_run.conclusion": ""})
    def checked(status: str, conclusion: str | None) -> list[dict]:
        return [{"name": "Consolidate test results", "status": status, "conclusion": conclusion, "started_at": "2026-12-30T23:06:12Z"}]
    for checks, want in ((checked("completed", "success"), ("true", "false", "completed/success")),
                         (checked("completed", "failure"), ("false", "false", "completed/failure")),
                         (checked("in_progress", None), ("false", "true", "in_progress/none")),
                         ([], ("false", "false", "absent/none"))):
        rc, log, out = run_step(required, {"REASON": "push"}, None, checks=checks)
        case(f"required: a check that is {want[2]} is read as green={want[0]} pending={want[1]}",
             rc == 0 and out.startswith("green=%s\npending=%s\nconclusion=%s\n" % want), f"rc={rc} out={out} log={log}")
    rc, log, out = run_step(required, {"REASON": "push", "GH_CHECK_FAIL": "1"}, None, checks=checked("completed", "success"))
    case("required: an unreadable check is RED and answers nothing", rc != 0 and "::error::" in log and not out, f"rc={rc} out={out} log={log}")

    relevance = extract_step(root, "relevance")
    published, target_sha, tip_sha = "bef7788", "e4e19a3" + "0" * 33, "cd6303a" + "0" * 33
    fake = ("import sys\nif '--newest-set' in sys.argv: print('newest_short=%s'); sys.exit(0)\n"
            "print('relation=%s'); print('superseded=%s')")
    for relation, at_tip, stands_down in (("behind", False, True), ("diverged", False, True), ("diverged", True, False), ("ahead", False, False)):
        superseded = "false" if relation == "ahead" else "true"
        with tempfile.TemporaryDirectory() as td:
            scripted(td, "cd-superseded.py", fake % (published, relation, superseded))
            scripted(td, "core-image-relevance.py", "print('relevant=true')")
            gh = Path(td) / "gh"
            gh.write_text("#!/usr/bin/env bash\ncase \"$*\" in *compare/*) echo '{\"files\": []}';; *) echo " + published + ";; esac\n")
            gh.chmod(0o755)
            rc, log, out = run_step(f'PATH="{td}:$PATH"\n' + relevance, {
                "SHA": target_sha, "TIP": target_sha if at_tip else tip_sha, "MAJOR": "4"}, None, cwd=td)
        case(f"relevance: {relation}{' at the tip' if at_tip else ''} → superseded={superseded}, "
             f"{'stands down with a reason' if stands_down else 'no reason to stand down'}",
             rc == 0 and f"superseded={superseded}\n" in out and f"newest_short={published}\n" in out
             and ("stand_down=\n" not in out) == stands_down, f"rc={rc} out={out} log={log}")
    with tempfile.TemporaryDirectory() as td:
        scripted(td, "cd-superseded.py", "import sys; sys.exit(1)")
        rc, log, out = run_step(relevance, {"SHA": target_sha, "TIP": tip_sha, "MAJOR": "4"}, None, cwd=td)
    case("relevance: an unreadable registry leaves the decision to `promote` (which fails closed)",
         rc == 0 and "relevant=true\n" in out and "superseded=false\n" in out, f"rc={rc} out={out} log={log}")

    stuck = {"REASON": "reconcile", "PUBLISH": "false", "COMPLETE": "false", "GREEN": "true",
             "CONCLUSION": "completed/success", "SHA": target_sha, "SHORT": "e4e19a3", "GATE_RESULT": "success",
             "UPSTREAM_EVENT": "", "UPSTREAM_BRANCH": "", "GITHUB_EVENT_NAME": "schedule", "GH_TOKEN": ""}
    me = [wf_run(1000, "in_progress", "2026-12-23T07:40:00Z")]
    for why in ("the newest published set bef7788 already carries every change in it", ""):
        rc, log, _ = run_step(extract_step(root, VERDICT_STEP_ID), {**stuck, "STAND_DOWN": why}, None, runs=me)
        case(f"verdict: a declined reconcile {'with' if why else 'without'} a reason to stand down is {'green' if why else 'RED'}",
             (rc == 0) == bool(why) and (not why or why in log), f"rc={rc} log={log}")
    for minutes, red in (("", False), ("0", False), ("119", False), ("120", True)):
        rc, log, _ = run_step(extract_step(root, "held"), {"HELD_MINUTES": minutes}, None)
        case(f"held: {minutes or 'no'} minutes without a vouched state is {'RED' if red else 'green'}",
             (rc != 0) == red and ("::error::" in log) == red, f"rc={rc} log={log}")

    text = (root / WORKFLOW).read_text(encoding="utf-8")
    case("nothing is tagged before the containment check, on either lane", not own_line_problems(text), f"{own_line_problems(text)}")
    for what, broken in (
            ("a promote that does not ask", text.replace("--admit --repository mw-plugin-test", "--help --repository mw-plugin-test", 1)),
            ("a control lane that does not ask", text.replace("--admit --repository memex-control", "--help --repository memex-control", 1)),
            ("a check that may be ignored", text.replace("        id: admit\n", "        id: admit\n        continue-on-error: true\n", 1)),
            ("a gate that lists reachable commits", text.replace("cd-target.py --line", "x 'commits?sha=y' --line", 1))):
        case(f"MUTATION CONTROL: {what} is caught", broken != text and bool(own_line_problems(broken)))

    # #10112: the control image of a quiet line, whose newest tag is older than any window.
    previous = workflow_yaml.step_run(root / WORKFLOW, "previous", job_name="control-acceptance", expressions={"env.ACR": LP_ACR})
    many = [f"4.0.{n}" for n in range(16833, 15000, -1)]
    asked = {"V_CONTROL": "3.1.16834", "AZ_TAGS": "memex-control=" + ",".join(many + ["3.1.15100", "3.1.15090"])}
    with tempfile.TemporaryDirectory() as td:
        for name in ("platform-version.py", "az_read.py"):
            scripted(td, name, (root / ".github/scripts" / name).read_text())
        rc, log, out = run_step(previous, asked, None, cwd=td)
        case("previous: a line quiet for more than 1000 tags still finds its own previous control image",
             rc == 0 and out == f"args=--previous {LP_ACR}/memex-control:3.1.15100\n", f"rc={rc} out={out} log={log}")
        rc, log, out = run_step(previous, {**asked, "AZ_TAGS": "memex-control=" + ",".join(many)}, None, cwd=td)
        case("previous: a line with no tag in the whole listing is a first run", rc == 0 and out == "args=--first-run\n", f"rc={rc} out={out}")
        rc, log, out = run_step(previous, {**asked, "AZ_TAGS_FAIL": "memex-control"}, None, cwd=td)
        case("previous: an unreadable listing is RED, never a first run", rc != 0 and not out, f"rc={rc} out={out}")
    case("previous: the listing has no window", "--top" not in re.sub(r"(?m)^\s*#.*$", "", previous), previous)

    # One control-lane alert per line.
    report = next(st["run"] for st in __import__("yaml").safe_load(text)["jobs"]["control-lane-report"]["steps"] if "R_PROMOTE" in st["run"])
    issues = [{"number": 7, "title": "Control image lane failed on main3: run 1"}]
    for line, closes in (("main", False), ("main3", True)):
        with tempfile.TemporaryDirectory() as td:
            gh = Path(td) / "gh"
            gh.write_text('#!/usr/bin/env bash\necho "$*" >> calls\ncase "$*" in *"issue list"*) while [ "$1" != --jq ]; do shift; done; '
                          "jq -r \"$2\" <<<'" + json.dumps(issues) + "';; esac\n")
            gh.chmod(0o755)
            rc, log, _ = run_step(f'PATH="{td}:$PATH"\n' + report, {
                "LINE": line, "R_IMAGE": "success", "R_ACCEPT": "success", "R_PROMOTE": "success", "VERSION": "1", "HEAD_SHA": "a",
                "RUN_URL": "u", "GITHUB_RUN_ID": "1"}, None, cwd=td)
            closed = "issue close 7" in (Path(td) / "calls").read_text()
        case(f"control lane: a promotion of {line} {'closes' if closes else 'leaves'} main3's alert", rc == 0 and closed == closes, f"rc={rc} log={log}")


def run_handoff_cases(root, case) -> None:
    """
    🚨 <b>MeshWeaver#4652 — the deferral nobody ever discharged.</b>

    The push lane keeps ONE run in flight and ONE pending, and every arrival REPLACES the pending
    one. That supersede rule is correct — measured over the 21.7 h to 2026-09-17T19:29Z, 77 push
    arrivals against 14 runs that executed (35–107 min each, median ~67): not discarding would
    serialize ~86 h of lane time into a 21.7 h window and delivery would fall behind without bound.

    What the discard broke is the two liveness probes. A `pending` run has executed nothing
    (`jobs.total_count == 0`) and GitHub may delete it, yet `gate` DEFERS to it and `verdict`
    SUPPRESSES the stuck-delivery alarm on it — and neither ever learns it was discarded. Measured
    on three consecutive hourly reconciles on 2026-09-17 (16:31Z, 17:26Z, 18:35Z): every one
    deferred to a run cancelled minutes later with zero jobs, so the only backstop stood down on
    every tick.

    Narrowing the probe is not the fix — `pending` genuinely means "will build" when the run
    survives (2026-09-10), and nothing observable AT PROBE TIME separates the two. The `handoff`
    step moves the question to the one moment it IS answerable: when a run lets go of the lane, it
    asks whether main's HEAD still has a publisher and creates one if not.

    These cases pin the two things that make it worth anything — it must FIRE in the hole (a green
    HEAD nobody is publishing) and it must NOT fire anywhere else, above all not on itself — plus
    the two mutation controls that prove the cases could have failed.
    """
    body = extract_step(root, HANDOFF_STEP_ID)

    # A stub is only evidence about what it stubs. If the step stops dispatching, stops probing for
    # a successor, or stops reading HEAD's check, every case below would pass having tested nothing.
    for needle, why in (
        ("workflow run", "no longer dispatches, so the hole-closing arm tests nothing"),
        ("cd-live-publisher.py", "no longer probes for a successor, so the cost control tests nothing"),
        ("cd-target.py --check", "no longer reads HEAD's required check, so the not-green arm tests nothing"),
        ("DELIVERY_LEGS", "no longer reads the shipping legs, so a run that promoted and then failed tests nothing"),
        ("HANDOFF_ELIGIBLE", "lost the one-hop bound, so a deterministic failure loops forever"),
    ):
        if needle not in body:
            die(f"step `{HANDOFF_STEP_ID}` {why} (missing `{needle}`). Update the harness with the step.")

    HEAD = "aaaa111" + "0" * 33          # main's tip in every case below
    BUILT = "bbbb222" + "0" * 33         # what the terminating run targeted
    ME = 9000
    REQUIRED = "Consolidate test results"
    CLEAN_LEGS = "success skipped skipped skipped success success success"

    def chk(status: str, concl, started: str, name: str = REQUIRED) -> dict:
        return {"name": name, "status": status, "conclusion": concl, "started_at": started}

    GREEN = [chk("completed", "success", "2026-09-17T18:00:00Z")]

    def handoff(**over):
        """The shape of a run that has just let go of the lane without publishing HEAD."""
        env = {
            "SHA": BUILT, "PUBLISH": "false", "COMPLETE": "false", "PROMOTE_RESULT": "failure",
            "DELIVERY_LEGS": CLEAN_LEGS,
            "HANDOFF_ELIGIBLE": "true", "RUN_ID": str(ME), "REPO": "Systemorph/MeshWeaver",
            "WORKFLOW_FILE": "main-cd.yml", "GH_TOKEN": "",
            "GH_TIP_RESULT": HEAD,
        }
        env.update(over)
        return env

    def drive(env, runs, mutate=None, checks=None, cwd=None):
        calls: list[str] = []
        b = body
        if mutate is not None:
            needle, repl = mutate
            if needle not in b:
                die(f"the mutation control for `{HANDOFF_STEP_ID}` cannot apply: `{needle}` is no "
                    "longer in the step. A control that cannot mutate proves nothing — re-point it.")
            b = b.replace(needle, repl)
        rc, log, outputs = run_step(b, env, None, runs=runs, calls_out=calls, cwd=cwd,
                                    checks=GREEN if checks is None else checks)
        dispatched = any("workflow run" in c for c in calls)
        return rc, log, dispatched, calls

    me = wf_run(ME, "in_progress", "2026-09-17T19:00:00Z")

    # ── ARM 1: THE HOLE IT EXISTS TO CLOSE ───────────────────────────────────────────────────
    # 2026-09-17T19:25:49Z, run 35261268480: it FAILED, main's HEAD was green, and the hourly tick
    # would not have healed it — it defers whenever anything is queued. Nothing is queued here.
    rc, log, dispatched, calls = drive(handoff(), [me])
    case("a green HEAD with NO run queued or running gets a publisher dispatched",
         rc == 0 and dispatched and "HANDED ON" in log, f"rc={rc} dispatched={dispatched} log={log}")
    case("...and the dispatch names this workflow and main, not a guess",
         any("workflow run main-cd.yml" in c and "--ref main" in c for c in calls), f"calls={calls}")

    # 🚨 PER LINE: a run of `main3` hands main3's HEAD on, by dispatching main3's OWN copy of the
    # file — never `--ref main`, which would run main's file for main3's line.
    rc, log, dispatched, calls = drive(handoff(LINE="main3"), [me])
    case("a main3 run reads main3's tip and dispatches main-cd.yml AT main3",
         rc == 0 and dispatched
         and any("commits/main3" in c for c in calls)
         and any("workflow run main-cd.yml" in c and "--ref main3" in c for c in calls)
         and not any(re.search(r"--ref main(\s|$)", c) for c in calls), f"calls={calls}")

    # 🚨 THE SELF-EXCLUSION CASE, and it is the one that would disable the drain forever. The
    # terminating run is itself non-completed in the very list it reads (it is still running THIS
    # step). Ask under another run's id and every run finds itself a successor, hands nothing on, and
    # the step becomes a green no-op in every state — strictly worse than not existing.
    rc, log, dispatched, _ = drive(handoff(), [me], mutate=('--run-id "$RUN_ID"', "--run-id 1"))
    case("MUTATION CONTROL: without its own run id the step finds ITSELF and dispatches nothing",
         not dispatched, f"dispatched={dispatched} log={log}")

    # ── ARM 2: THE COST CONTROL — an inherited obligation is not a missing one ────────────────
    # A queued run counts, and deliberately so: whichever run finally executes runs THIS step when
    # it terminates. This is what keeps the common, saturated case at zero extra runs.
    for status in ("pending", "queued", "in_progress"):
        rc, log, dispatched, _ = drive(handoff(), [me, wf_run(9100, status, "2026-09-17T19:20:00Z")])
        case(f"a {status} run on HEAD inherits the obligation — nothing is dispatched",
             rc == 0 and not dispatched and "9100" in log, f"rc={rc} dispatched={dispatched} log={log}")

    # The overtaken delivery of 2026-12-27 19:55Z in this step's terms: HEAD is being built by a run
    # created for another head. The old question missed it and a duplicate publisher was dispatched.
    rc, log, dispatched, _ = drive(handoff(), [me, {**wf_run(9100, "in_progress", "x"), "head_sha": "c" * 40, "jobs": publishing(HEAD)}])
    case("a run that builds HEAD under another head_sha is its publisher — nothing is dispatched",
         rc == 0 and not dispatched and "9100" in log, f"rc={rc} dispatched={dispatched} log={log}")

    # A COMPLETED run on HEAD is not a successor — without the status filter every commit that ever
    # had a CD run would read as covered.
    rc, log, dispatched, _ = drive(handoff(), [me, wf_run(9100, "completed", "2026-09-17T18:00:00Z")])
    case("a COMPLETED run on HEAD is not a successor", dispatched, f"dispatched={dispatched} log={log}")

    # A live run of a DIFFERENT workflow on HEAD is not a publisher either — a Build-and-Test
    # re-run must never be mistaken for one.
    rc, log, dispatched, _ = drive(
        handoff(), [me, wf_run(9100, "in_progress", "x", name="MeshWeaver Build and Test")])
    case("a live run of ANOTHER workflow on HEAD is not a publisher",
         dispatched, f"dispatched={dispatched} log={log}")

    # ── ARM 3: NOTHING IS OWED WHEN THIS RUN IS HEAD'S PUBLICATION ───────────────────────────
    rc, log, dispatched, _ = drive(
        handoff(SHA=HEAD, PUBLISH="true", PROMOTE_RESULT="success"), [me])
    case("a run that PUBLISHED main's HEAD hands nothing on",
         rc == 0 and not dispatched, f"rc={rc} dispatched={dispatched} log={log}")

    # 🚨 PROMOTE IS ONLY PHASE A. A run can tag the set and then fail its platform bake or its
    # verification; keyed on promote alone this step would have called that HEAD's publication and
    # handed nothing on, in the exact case it exists for. (The legs are the step's DELIVERY_LEGS in
    # order: portal-image, mirror, migration, plugin-test, promote, verify-images, publish-bake.
    # No `plugins-*` leg is among them — policy `platform-backwards-compatibility`; the structural
    # half of that is `PlatformDeliveryNeverWaitsOnPluginsGuard`.)
    for leg, why in ((6, "publish-bake"), (5, "verify-images")):
        legs = CLEAN_LEGS.split()
        legs[leg] = "failure"
        rc, log, dispatched, _ = drive(
            handoff(SHA=HEAD, PUBLISH="true", PROMOTE_RESULT="success",
                    DELIVERY_LEGS=" ".join(legs)), [me])
        case(f"a run that promoted and then FAILED a later shipping leg still hands HEAD on ({why})",
             rc == 0 and dispatched, f"rc={rc} dispatched={dispatched} log={log}")

    # A CANCELLED shipping leg is the same fact as a failed one — the set was not finished.
    legs = CLEAN_LEGS.split(); legs[0] = "cancelled"
    rc, log, dispatched, _ = drive(
        handoff(SHA=HEAD, PUBLISH="true", PROMOTE_RESULT="success", DELIVERY_LEGS=" ".join(legs)), [me])
    case("a CANCELLED shipping leg counts as incomplete too", dispatched, f"log={log}")

    # 🚨 …and `skipped` must NOT. Most legs skip on a bake-only or no-publish run; reading that as a
    # failure would dispatch a publisher after every ordinary quiet tick.
    rc, log, dispatched, _ = drive(
        handoff(SHA=HEAD, PUBLISH="true", PROMOTE_RESULT="success",
                DELIVERY_LEGS="success skipped skipped skipped success success skipped"), [me])
    case("a SKIPPED leg is not a failure — an ordinary publication still hands nothing on",
         not dispatched, f"dispatched={dispatched} log={log}")

    # 🚨 THE ANTI-LOOP ARM. A reconcile that found the set already complete takes the bake-only
    # branch: publish=false, promote=skipped, complete=true, target == HEAD — and the gate's one
    # delivery answer says `delivered=true` by HEAD's own set. Without the `DELIVERED` arm it would
    # hand ITSELF on, and the dispatched run would do the same, forever.
    rc, log, dispatched, _ = drive(
        handoff(SHA=HEAD, PUBLISH="false", COMPLETE="true", DELIVERED="true", DELIVERED_BY=HEAD[:7],
                PROMOTE_RESULT="skipped",
                DELIVERY_LEGS="skipped skipped skipped skipped skipped skipped skipped"),
        [me])
    case("a BAKE-ONLY run on HEAD hands nothing on (it would otherwise dispatch itself forever)",
         rc == 0 and not dispatched, f"rc={rc} dispatched={dispatched} log={log}")

    # 🚨 MeshWeaver#8066 — the PUSH run on a test-only HEAD. Policy `image-rebuild-own-inputs`
    # skipped the build (publish=false, promote=skipped, complete EMPTY — the push path never asks
    # the registry for the commit's own set) and the gate found the newest published set complete,
    # so `delivered=true` by THAT set. Measured on `ed888fd`: keyed on `COMPLETE`, this step called
    # HEAD "green, no publisher" and dispatched a reconcile that could only decline and then red.
    test_only = dict(SHA=HEAD, PUBLISH="false", COMPLETE="", PROMOTE_RESULT="skipped",
                     DELIVERY_LEGS="skipped skipped skipped skipped skipped skipped skipped")
    rc, log, dispatched, _ = drive(handoff(**test_only, DELIVERED="true", DELIVERED_BY="ecf71b4"), [me])
    case("a test-only HEAD delivered by the newest published set is handed to nobody (#8066)",
         rc == 0 and not dispatched and "ecf71b4" in log, f"rc={rc} dispatched={dispatched} log={log}")
    # The neighbour that must keep dispatching: the same skipped run, but NOTHING delivers HEAD
    # (it changed an image input, or the newest set is torn). Without this, the case above would
    # also pass if the arm accepted any skipped run.
    rc, log, dispatched, _ = drive(handoff(**test_only, DELIVERED="false", DELIVERED_BY=""), [me])
    case("...while the same skipped run on an UNDELIVERED HEAD still dispatches a publisher",
         rc == 0 and dispatched, f"rc={rc} dispatched={dispatched} log={log}")
    rc, log, dispatched, _ = drive(handoff(**test_only, DELIVERED="", DELIVERED_BY=""), [me])
    case("...and an EMPTY delivery answer reads as undelivered, never as delivered",
         rc == 0 and dispatched, f"rc={rc} dispatched={dispatched} log={log}")

    # ── ARM 4: THE ONE-HOP BOUND ────────────────────────────────────────────────────────────
    # Exactly ARM 1's state, but this run arrived BY a handoff. A deterministic promote failure
    # would otherwise dispatch a successor that fails the same way, without end.
    rc, log, dispatched, _ = drive(handoff(HANDOFF_ELIGIBLE="false"), [me])
    case("a run that was ITSELF dispatched never dispatches again (the chain is bounded at one hop)",
         rc == 0 and not dispatched and "one hop" in log, f"rc={rc} dispatched={dispatched} log={log}")

    rc, log, dispatched, _ = drive(handoff(HANDOFF_ELIGIBLE="false"), [me],
                                   mutate=('if [ "$HANDOFF_ELIGIBLE" != "true" ]; then', "if false; then"))
    case("MUTATION CONTROL: without the one-hop bound that same run DOES dispatch again",
         dispatched, f"dispatched={dispatched} log={log}")

    # ── ARM 5: ONLY A GREEN HEAD IS OWED ANYTHING — and the step's OWN --jq decides ──────────
    # Every case here drives the real filter over a real `check_runs` payload: select by NAME,
    # sort by `started_at`, take the LAST. A pre-computed verdict would test none of those.
    for payload, why, want in (
        ([chk("in_progress", None, "2026-09-17T18:00:00Z")], "still testing", False),
        ([chk("completed", "failure", "2026-09-17T18:00:00Z")], "settled red", False),
        ([], "no check run at all", False),
        ([chk("completed", "success", "2026-09-17T18:00:00Z", name="Some other gate")],
         "only ANOTHER check exists — the required one is absent", False),
        ([chk("completed", "success", "2026-09-17T18:00:00Z"),
          chk("completed", "failure", "2026-09-17T17:00:00Z", name="Some other gate")],
         "an unrelated check is red but the required one is green", True),
    ):
        rc, log, dispatched, _ = drive(handoff(), [me], checks=payload)
        case(f"HEAD with {why}: {'dispatches' if want else 'is not owed a publisher'}",
             rc == 0 and dispatched == want, f"rc={rc} dispatched={dispatched} log={log}")

    # 🚨 A RE-RUN APPENDS A CHECK RUN, so "take the LAST by started_at" is the whole of the
    # re-run story. Both directions, because both are wrong in a way that matters: reading the
    # older GREEN would publish a tree whose re-run went red.
    rerun_green = [chk("completed", "failure", "2026-09-17T17:00:00Z"),
                   chk("completed", "success", "2026-09-17T18:00:00Z")]
    rerun_red = [chk("completed", "success", "2026-09-17T17:00:00Z"),
                 chk("completed", "failure", "2026-09-17T18:00:00Z")]
    rc, log, dispatched, _ = drive(handoff(), [me], checks=rerun_green)
    case("a red check RE-RUN green is green — the LATEST run decides", dispatched, f"log={log}")
    rc, log, dispatched, _ = drive(handoff(), [me], checks=rerun_red)
    case("a green check RE-RUN red is RED — the latest decides in that direction too",
         not dispatched, f"dispatched={dispatched} log={log}")
    with tempfile.TemporaryDirectory() as td:
        shutil.copytree(root / ".github/scripts", Path(td) / ".github/scripts", ignore=shutil.ignore_patterns("__pycache__"))
        reader = Path(td) / ".github/scripts/cd-target.py"
        text = reader.read_text(encoding="utf-8")
        if text.count("last = runs[-1] if runs") != 1:
            die("the mutation control for `cd-target.py` cannot apply: it no longer takes `runs[-1]`. Re-point it.")
        reader.write_text(text.replace("last = runs[-1] if runs", "last = runs[0] if runs"), encoding="utf-8")
        rc, log, dispatched, _ = drive(handoff(), [me], checks=rerun_red, cwd=td)
    case("MUTATION CONTROL: taking the FIRST check run instead publishes a tree whose re-run went red",
         dispatched, f"dispatched={dispatched} log={log}")

    # ── ARM 6: AN UNANSWERED PROBE NEVER DISPATCHES, AND IS NEVER SILENT ────────────────────
    # The opposite posture to `verdict`'s fail-closed, and for a reason worth stating: this step
    # CREATES work. Guessing on an unanswered probe would cost a duplicate image set (#3376), and
    # not dispatching degrades to the hourly reconcile — where delivery stood before it existed —
    # rather than to silence. So: warn loudly, name the unanswered question, create nothing.
    for knob, needle in (("GH_TIP_RESULT", "main's tip"),
                         ("GH_CHECK_FAIL", "required check"),
                         ("GH_RUNS_FAIL", "successor probe")):
        env = handoff()
        env[knob] = "" if knob == "GH_TIP_RESULT" else "1"
        rc, log, dispatched, _ = drive(env, [me])
        case(f"an unanswered {needle} dispatches nothing",
             not dispatched, f"dispatched={dispatched} log={log}")
        case(f"...and says so as a warning naming what went unanswered ({needle})",
             "::warning::" in log and needle.split()[-1] in log, f"log={log}")

    # ── ARM 7: A FAILED DISPATCH IS RED, NEVER A SHRUG ──────────────────────────────────────
    # It only fires in the state where HEAD is green and nobody is publishing it, so a dispatch
    # that could not be made leaves delivery with no producer. That is the stuck state, and it must
    # page rather than decorate a green run.
    rc, log, dispatched, _ = drive(handoff(GH_DISPATCH_FAIL="1"), [me])
    case("a dispatch that FAILS reds the run rather than passing quietly",
         rc != 0 and "::error::" in log, f"rc={rc} log={log}")
    case("...and it names the permission to check and the manual remedy",
         "actions: write" in log and "by hand" in log, f"log={log}")

    # ── ARM 8: A RUN THAT NEVER HELD THE LANE OWES NOTHING ──────────────────────────────────
    # A PR-triggered workflow_run, or a gate that died before resolving a target.
    rc, log, dispatched, _ = drive(handoff(SHA=""), [me])
    case("a run whose gate resolved no target hands nothing on",
         rc == 0 and not dispatched, f"rc={rc} dispatched={dispatched} log={log}")


CLOSURE_POST_STEP_ID = "closure_post"
BUILD_FACT_POST_STEP_ID = "build_fact_post"


def run_inbox_post_cases(root, case) -> None:
    """main-cd's two signed deliveries, EXECUTED against a stub curl through the real post-signed-inbox.sh
    (MeshWeaver#10174): the inbox's "not now" is asked again, a refusal is red at once, and an outage that lasts
    stays red."""
    accepted = '{"status":"accepted","signature":"verified","sender":null}'
    busy = '{"error":"The inbox could not store the delivery just now — the store was busy; retry shortly."}'
    record = '{"event":"image-closure","digest":"sha256:00"}'
    digest = "sha256:" + "0" * 64

    def post(step: str, *answers: tuple[int, str, str], waits: str = "0 0 0") -> tuple[int, str, int]:
        """Each answer is (curl exit code, HTTP code, body); the last repeats. -> (rc, output, POSTs sent)"""
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            for no, (rc, http, text) in enumerate(answers, 1):
                (tmp / f"a{no}").write_text(text)
                (tmp / f"c{no}").write_text(f"{rc} {http}\n")
            scripts = tmp / ".github" / "scripts"
            scripts.mkdir(parents=True)
            for name in ("post-signed-inbox.sh", "gate-oidc.py"):
                shutil.copy(root / ".github/scripts" / name, scripts / name)
            (scripts / "acr-login.sh").write_text("exit 0\n")
            (tmp / "bin").mkdir()
            stubs = {"curl": f"""#!/usr/bin/env bash
n=$(( $(cat {tmp}/n 2>/dev/null || echo 0) + 1 )); echo $n > {tmp}/n
[ $n -le {len(answers)} ] || n={len(answers)}
while [ $# -gt 0 ]; do
  case "$1" in
    -o) cp {tmp}/a$n "$2" ;;
    --data-binary) cat "${{2#@}}" >> {tmp}/sent; echo >> {tmp}/sent ;;
    X-Hub-Signature-256:*) echo "${{1#*: }}" >> {tmp}/signatures ;;
  esac; shift
done
read -r rc http < {tmp}/c$n
printf %s "$http"; exit "$rc"
""", "docker": f"#!/usr/bin/env bash\necho '\"{digest}\"'\n"}
            for name, text in stubs.items():
                (tmp / "bin" / name).write_text(text)
                (tmp / "bin" / name).chmod(0o755)
            (tmp / "image-closure").mkdir()
            (tmp / "image-closure" / "image-closure.json").write_text(record)
            # The build-fact step hands its answer to the next step in /tmp/resp; a case must not touch the shared /tmp.
            body = extract_step(root, step).replace("/tmp/resp", f"{tmp}/resp")
            url = "https://control.example/api/hooks/Hosting/PlatformBuilds"
            env = {**os.environ, "PATH": f"{tmp / 'bin'}:{os.environ['PATH']}", "RUNNER_TEMP": str(tmp), "SECRET": "x",
                   "GITHUB_STEP_SUMMARY": str(tmp / "summary"), "GITHUB_REPOSITORY": "Systemorph/MeshWeaver",
                   "CLOSURE_RETRY_SECONDS": waits, "NOTIFY_RETRY_SECONDS": waits, "CONTROL_URL": url, "URL": url,
                   "SHA": "abc1234", "V_PLUGIN": "4.0.1", "CORE_SHA": "c" * 40, "PLUGINS_SHA": "d" * 40}
            done = subprocess.run(["bash", "-c", body], capture_output=True, text=True, cwd=tmp, env=env)
            sent = (tmp / "sent").read_text().splitlines() if (tmp / "sent").exists() else []
            signed = (tmp / "signatures").read_text().splitlines() if sent else []
            if sent and (len(set(sent)) != 1 or signed != ["sha256=" + hmac.new(b"x", b.encode(), hashlib.sha256).hexdigest() for b in sent]):
                die(f"{step}: the attempts did not send one body, each correctly signed: {sent} {signed}")
            if sent and (sent[0] != record if step == CLOSURE_POST_STEP_ID else json.loads(sent[0])["portalDigest"] != digest):
                die(f"{step}: sent something else than its fact: {sent[0]}")
            return done.returncode, done.stdout + done.stderr, len(sent)

    for step, what in ((CLOSURE_POST_STEP_ID, "closure record"), (BUILD_FACT_POST_STEP_ID, "build fact")):
        got = post(step, (0, "200", accepted))
        case(f"{what}: a plain verified answer passes with ONE POST", got[0] == 0 and got[2] == 1, str(got))
        for label, first in (("a busy store (503, the #10174 answer)", (0, "503", busy)), ("a gateway 502", (0, "502", "")),
                             ("a gateway 504", (0, "504", "")), ("no connection", (7, "000", "")),
                             ("a cut answer", (28, "200", accepted[:30]))):
            got = post(step, first, (0, "200", accepted))
            case(f"{what}: {label} is asked again, and the next answer decides", got[0] == 0 and got[2] == 2, str(got))
        got = post(step, (28, "200", accepted))
        case(f"{what}: a complete verified answer whose connection hangs passes with ONE POST", got[0] == 0 and got[2] == 1, str(got))
        got = post(step, (0, "503", busy))
        case(f"{what}: a store that stays busy is RED after the bounded attempts",
             got[0] == 1 and got[2] == 4 and "::error::" in got[1] and "HTTP 503" in got[1], str(got))
        got = post(step, (7, "000", ""))
        case(f"{what}: an unreachable instance is RED after the bounded attempts",
             got[0] == 1 and got[2] == 4 and "::error::" in got[1], str(got))
        for http, text in (("401", ""), ("404", ""), ("413", ""), ("500", ""), ("500", "<html>fault</html>"), ("422", "{}")):
            got = post(step, (0, http, text), (0, "200", accepted))
            case(f"{what}: a refusal is RED at once, never repeated: HTTP {http} {'with' if text else 'without'} a body",
                 got[0] == 1 and got[2] == 1, str(got))
        got = post(step, (0, "503", busy), (0, "401", ""))
        case(f"{what}: a refusal after a busy answer is still RED", got[0] == 1 and got[2] == 2, str(got))
        got = post(step, (0, "200", accepted), waits="15 soon")
        case(f"{what}: a malformed list of waits is RED before anything is sent, and named",
             got[0] == 1 and got[2] == 0 and "RETRY_SECONDS" in got[1], str(got))
    got = post(CLOSURE_POST_STEP_ID, (0, "503", busy))
    case("closure record: the red of a busy store says the job has to be re-run", "re-run this job" in got[1], str(got))
    got = post(CLOSURE_POST_STEP_ID, (0, "503", busy), (0, "200", accepted.replace("verified", "not-required")))
    case("closure record: a stored but unverified answer is RED", got[0] == 1 and got[2] == 2, str(got))


def run_heal_cases(root, case) -> None:
    """
    🚨 <b>MeshWeaver#3176 — an alert that cannot be resolved stops being an alert.</b>

    `verify-images` reports a successful heal onto whichever `ci-failure` issue is open, and the
    comment used to end *"Close this issue if nothing else is outstanding"* — advice, to nobody in
    particular, from a bot. Nobody ever did. Meanwhile `gate` and `alert-on-failure` both append to
    whichever `ci-failure` issue is OPEN, so the first one filed absorbed every attempt and every
    heal from then on: #3176 reached 324 comments over four days and a dozen unrelated causes, and
    its title had been false since the first day.

    The two properties an alert has — its EXISTENCE means delivery is broken, its AGE is the
    outage's age — are both destroyed by that. These cases hold the fix to the only standard that
    matters here: the step must actually CALL `gh issue close`. A step that merely prints the word
    "closing" is the defect, not the fix, and stdout cannot tell them apart — so every case asserts
    on the recorded `gh` invocations.
    """
    body = extract_step(root, HEAL_STEP_ID)

    # A stub is only evidence about what it stubs, and this needle is the whole subject: if the
    # step stops closing, these cases must not keep passing while the ledger goes immortal again.
    for needle, why in (
        ("gh issue close", "no longer closes the ledger, which IS #3176 — every case below would pass vacuously"),
        ("gh issue comment", "no longer records the heal, so the delivery record these cases assert is gone"),
    ):
        if needle not in body:
            die(f"step `{HEAL_STEP_ID}` {why} (missing `{needle}`). Update the harness with the step.")

    env = {
        "SHORT_SHA": "1a2b3c4",
        "PORTAL_VERSION": "3.0.0-ci.7989",
        # Deliberately free of `actions/runs`: the stub answers that shape from a fixture, and a
        # comment body is not a read.
        "RUN_URL": "https://example.invalid/run/1",
        "GH_TOKEN": "",
    }

    # ── ARM 1: THE FIX. An open ledger is commented on AND CLOSED. ────────────────────────
    calls: list[str] = []
    rc, log, _ = run_step(body, {**env, "GH_ISSUE_RESULT": "3176"}, None, calls_out=calls)
    joined = "\n".join(calls)
    case("a successful heal records itself on the open ci-failure issue",
         rc == 0 and "gh issue comment 3176" in joined, f"rc={rc} calls={calls} log={log}")
    case("...and CLOSES it, rather than asking a human to (#3176)",
         "gh issue close 3176" in joined, f"the ledger was left open: calls={calls} log={log}")
    case("...and says the next failure gets a FRESH issue, so the advice is not merely dropped",
         "FRESH" in joined, f"calls={calls}")

    # ── ARM 2: THE COVERAGE THAT MUST NOT BE LOST. No open issue ⇒ touch nothing. ─────────
    # Without this, "it closes the ledger" would also pass if the step closed something on every
    # green run — and the number it would close is whatever `--jq` answered, i.e. nothing sane.
    calls = []
    rc, log, _ = run_step(body, {**env, "GH_ISSUE_RESULT": ""}, None, calls_out=calls)
    joined = "\n".join(calls)
    case("no open ci-failure issue is a silent no-op, not a close of nothing",
         rc == 0 and "issue close" not in joined and "issue comment" not in joined,
         f"rc={rc} calls={calls} log={log}")

    # ── ARM 2b: one issue PER CAUSE (cd-failure-filer.py) ⇒ a heal closes EVERY open one. ──
    # `alert-on-failure` no longer funnels every cause into the one open issue, so two can be open
    # at once; a `--limit 1` heal would leave the other open over a filled delivery hole.
    calls = []
    rc, log, _ = run_step(body, {**env, "GH_ISSUE_RESULT": "3176\n3177"}, None, calls_out=calls)
    joined = "\n".join(calls)
    case("a heal closes EVERY open ci-failure issue, not only the newest",
         rc == 0 and "gh issue close 3176" in joined and "gh issue close 3177" in joined,
         f"rc={rc} calls={calls} log={log}")

    # ── ARM 3: a failed CLOSE must not red a run that DELIVERED. ────────────────────
    # `verify-images` is a delivery leg: `delivery-verdict` refuses a publish whose legs did not all
    # succeed, and `alert-on-failure` files an issue on any failure. So a 403 on the close would
    # file an alert about the alerting, on a run that shipped. The heal COMMENT must still be
    # written — that is the record — and the run must stay green with a warning.
    calls = []
    rc, log, _ = run_step(body, {**env, "GH_ISSUE_RESULT": "3176", "GH_CLOSE_FAIL": "1"},
                          None, calls_out=calls)
    joined = "\n".join(calls)
    case("a REFUSED close leaves the run green (it would otherwise alert about the alerting)",
         rc == 0, f"rc={rc} log={log}")
    case("...and says so as a warning rather than silently",
         "::warning::" in log and "close" in log, f"log={log}")
    case("...and the heal comment is still written, so the delivery record survives",
         "gh issue comment 3176" in joined, f"calls={calls}")

def run_bake_version_cases(root, case) -> None:
    body = extract_step(root, BAKE_VERSION_STEP_ID)
    if "az_read.py acr repository show-tags" not in body:
        die(f"step `{BAKE_VERSION_STEP_ID}` no longer calls `az_read.py acr repository show-tags` — the "
            "stub these cases rely on is no longer the seam under test, so every case below would "
            "pass vacuously. Update the harness with the step.")

    base = {"SHORT_SHA": SHORT_SHA}

    # 🚨 THE CASE THAT HAD NEVER SUCCEEDED, carried over verbatim from the step's old home. The
    # repository holds 16 untagged manifests whose `tags` is null; before #2642 the query threw on
    # the first of them and the step blamed promote.
    rc, log, outputs = run_step(body, base, fixture(True))
    case("the moved read recovers the version DESPITE 16 untagged manifests",
         rc == 0 and f"version={VERSION}" in outputs, f"rc={rc} out={outputs!r} log={log}")

    rc, log, outputs = run_step(body, base, fixture(False))
    case("a digest with no version tag is still a loud, accurate stop",
         rc != 0 and "carries no version tag" in log, f"rc={rc} log={log}")

    # 🚨 THE REGRESSION GUARD. A failing az must fail the step with AZ's message — never be
    # converted into "there is no version tag" and blamed on promote.
    rc, log, outputs = run_step(body, base, fixture(True), az_fail=True)
    case("a FAILING az fails the moved read", rc != 0, f"rc={rc} log={log}")
    case("a FAILING az is never reported as promote's fault",
         "Fix promote" not in log and "carries no version tag" not in log,
         f"the step blamed a healthy component for its own failed call:\n{log}")
    case("a FAILING az surfaces az's own message", "az login" in log, f"log={log}")
    case("a FAILING az leaves the version UNKNOWN: an ::error that says so, and no version",
         "::error::" in log and "UNKNOWN" in log and "version=" not in outputs, f"out={outputs!r} log={log}")

    # A sha the registry does not carry at all has no digest, and must not match every tag.
    rc, log, outputs = run_step(body, {"SHORT_SHA": "0000000"}, fixture(True))
    case("a sha that is not tagged recovers nothing", rc != 0 and "version=" not in outputs, f"rc={rc} out={outputs!r}")


# ── the image-version steps: the predicate that gates every image tag ─────────────────────────
# Policy `platform-semver-versioning`. Four jobs (portal, migration, control, tester) each carry a
# step `id: vars` named "Compute image version" that asks MSBuild for $(Version) and REFUSES to
# publish anything but this run's build version. Its first shape refused an older TARGET's
# `<line>-ci.<this run>` and stopped every image leg of main-cd #10351, so the whole matrix is
# executed here against EVERY copy, through a stub `dotnet` that answers what MSBuild would.
IMAGE_VERSION_STEP_NAME = "Compute image version"
IMAGE_VERSION_RUN = "10351"

DOTNET_STUB = """#!/bin/bash
# Answers `dotnet msbuild … -getProperty:Version …` with the case's version; refuses anything else.
case " $* " in
  *" msbuild "*"-getProperty:Version"*) printf '%s\\n' "$STUB_VERSION" ;;
  *) echo "unexpected dotnet call: $*" >&2; exit 97 ;;
esac
"""


def image_version_steps(root: Path) -> list[tuple[str, str]]:
    import yaml

    doc = yaml.safe_load((root / WORKFLOW).read_text())
    found = []
    for job_name, job in (doc.get("jobs") or {}).items():
        for step in job.get("steps") or []:
            if isinstance(step, dict) and step.get("name") == IMAGE_VERSION_STEP_NAME and step.get("id") == "vars":
                body = step.get("run") or ""
                if "${{" in body:
                    die(f"`{job_name}`'s `{IMAGE_VERSION_STEP_NAME}` grew a ${{{{ }}}} expression this harness cannot supply")
                found.append((job_name, body))
    return found


def run_image_version_step(body: str, version: str) -> tuple[int, str, str]:
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        binp = tmp / "bin"
        binp.mkdir()
        (binp / "dotnet").write_text(DOTNET_STUB)
        (binp / "dotnet").chmod(0o755)
        out = tmp / "github_output"
        out.touch()
        e = dict(os.environ)
        e["PATH"] = f"{binp}:{e['PATH']}"
        e["GITHUB_OUTPUT"] = str(out)
        e["GITHUB_RUN_NUMBER"] = IMAGE_VERSION_RUN
        e["STUB_VERSION"] = version
        p = subprocess.run(["bash", "-c", body], env=e, capture_output=True, text=True)
        return p.returncode, out.read_text(), p.stdout + p.stderr


def run_image_version_cases(root, case) -> None:
    steps = image_version_steps(root)
    jobs = sorted(name for name, _ in steps)
    case("every image leg carries the version step (portal, migration, control, tester, core tests)",
         len(steps) == 5, f"found {jobs}")
    accepted = [f"3.1.{IMAGE_VERSION_RUN}", f"3.0.0-ci.{IMAGE_VERSION_RUN}"]
    refused = ["3.1.0-dev", "", f"3.0.0-ci.{int(IMAGE_VERSION_RUN) - 1}", f"3.1.{int(IMAGE_VERSION_RUN) - 1}",
               f"3.1.{IMAGE_VERSION_RUN}-dev", "3.1.0"]
    for job_name, body in steps:
        if "-getProperty:Version" not in body or "PlatformBuildNumber" not in body:
            case(f"{job_name}: the step still asks MSBuild for $(Version) with the run number", False, body)
            continue
        for v in accepted:
            rc, outputs, log = run_image_version_step(body, v)
            case(f"{job_name}: accepts {v!r} (this run's build)", rc == 0 and f"version={v}\n" in outputs, f"rc={rc} out={outputs!r} {log}")
        for v in refused:
            rc, outputs, log = run_image_version_step(body, v)
            case(f"{job_name}: refuses {v!r}", rc != 0 and "version=" not in outputs, f"rc={rc} out={outputs!r} {log}")
    # 🚨 CONTROL ARM — proof these cases can fail: the predicate as it first shipped (the SemVer
    # shape alone) must REFUSE the older target's `<line>-ci.<this run>`. If it does not, the
    # accepted-case above is not measuring the clause that fixed #10351.
    if steps:
        _, body = steps[0]
        legacy = r' || "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+-ci\.${GITHUB_RUN_NUMBER}$'
        mutated = body.replace(legacy, "")
        case("control arm: the mutation actually removes the legacy clause", mutated != body, "clause text not found")
        rc, outputs, log = run_image_version_step(mutated, f"3.0.0-ci.{IMAGE_VERSION_RUN}")
        case("control arm: without the legacy clause the older target's build is refused (the #10351 failure)",
             rc != 0 and "version=" not in outputs, f"rc={rc} out={outputs!r} {log}")


# ── The first instance's ACR tag: a copy on the SERVER (MeshWeaver#9215) ─────────────────────────
# A registry with two repositories' tags in a file. `import` records its arguments and writes the tag
# (or, with STUB_CORRUPT, the wrong digest); `repository show` answers the digest or fails.
ACR_COPY_AZ = r'''#!/usr/bin/env python3
import json, os, sys
state, args = os.environ["STUB_STATE"], sys.argv[1:]
tags = json.load(open(state))
opt = lambda name: args[args.index(name) + 1]
if args[:3] == ["acr", "repository", "show"]:
    if opt("--image") not in tags:
        sys.exit("ERROR: manifest unknown")
    print(tags[opt("--image")])
elif args[:2] == ["acr", "import"]:
    open(os.environ["STUB_CALLS"], "a").write(" ".join(args) + "\\n")
    digest = opt("--source").split("@")[1]
    tags[opt("--image")] = os.environ.get("STUB_CORRUPT") or digest
    json.dump(tags, open(state, "w"))
else:
    sys.exit(f"unexpected az {args}")
'''


def run_acr_copy(root: Path, tags: dict[str, str], *refs: str, corrupt: str = "") -> tuple[int, str, dict, str]:
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        (tmp / "bin").mkdir()
        (tmp / "bin/az").write_text(ACR_COPY_AZ)
        (tmp / "bin/az").chmod(0o755)
        # A docker on this path would be the client copy the script replaces: it must never be asked.
        (tmp / "bin/docker").write_text("#!/usr/bin/env bash\necho CLIENT-COPY >> \"$STUB_CALLS\"\nexit 1\n")
        (tmp / "bin/docker").chmod(0o755)
        (tmp / "state").write_text(json.dumps(tags))
        (tmp / "calls").touch()
        e = {**os.environ, "PATH": f"{tmp / 'bin'}:{os.environ['PATH']}", "STUB_STATE": str(tmp / "state"),
             "STUB_CALLS": str(tmp / "calls"), "STUB_CORRUPT": corrupt}
        p = subprocess.run(["bash", str(root / ".github/scripts/copy-image-in-acr.sh"), *refs],
                           env=e, capture_output=True, text=True)
        return p.returncode, (tmp / "calls").read_text(), json.loads((tmp / "state").read_text()), p.stdout + p.stderr


def run_acr_copy_cases(root, case) -> None:
    import yaml

    good, other = "sha256:" + "a" * 64, "sha256:" + "b" * 64
    src, dst = "acme.azurecr.io/portal:staging-1", "acme.azurecr.io/portal-first:4.0.1"
    rc, calls, tags, log = run_acr_copy(root, {"portal:staging-1": good}, src, dst)
    case("copy-image-in-acr: imports by the source's digest into a repository with no tag yet, client never used",
         rc == 0 and f"--source acme.azurecr.io/portal@{good}" in calls and "--image portal-first:4.0.1" in calls
         and "CLIENT-COPY" not in calls and tags.get("portal-first:4.0.1") == good, f"rc={rc} {calls!r} {log}")
    rc, _, _, log = run_acr_copy(root, {"portal:staging-1": good}, src, dst, corrupt=other)
    case("copy-image-in-acr: reds a target that resolves to another digest", rc != 0 and "did NOT land" in log, f"rc={rc} {log}")
    rc, calls, _, log = run_acr_copy(root, {}, src, dst)
    case("copy-image-in-acr: an unreadable source copies nothing", rc != 0 and calls == "", f"rc={rc} {calls!r} {log}")
    rc, calls, _, log = run_acr_copy(root, {"portal:staging-1": good}, src, "cr.example.org/portal-first:4.0.1")
    case("copy-image-in-acr: refuses two registries", rc == 2 and calls == "", f"rc={rc} {calls!r} {log}")
    job = yaml.safe_load((root / WORKFLOW).read_text())["jobs"]["first-instance-first"]
    bodies = "\n".join(line for st in job["steps"] for line in str(st.get("run", "")).splitlines()
                       if not line.strip().startswith("#"))
    case("`first-instance-first` writes its ACR tag with copy-image-in-acr.sh and never with a client copy",
         "copy-image-in-acr.sh" in bodies and "imagetools create" not in bodies, bodies[-600:])


# ── The arm script's self-test runs in jobs with a PARTIAL checkout (#9962) ─────────────────────
# #9947 added a self-test case that read main-cd.yml. The pull request's CI has the whole tree, so it
# passed; `arm`, `control-first` and control-always-latest check out only some paths, so it crashed there
# and every CD run stopped offering builds. Each such job's self-test is run here on exactly the files
# that job checks out.
ARM_SCRIPT = ".github/scripts/arm-promoted-set.py"


def run_arm_self_test(root: Path, paths: list[str]) -> tuple[int, str]:
    with tempfile.TemporaryDirectory() as td:
        for rel in paths:
            src, dst = root / rel, Path(td) / rel
            if src.is_dir():
                shutil.copytree(src, dst, ignore=shutil.ignore_patterns("__pycache__"))
            elif src.exists():
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy(src, dst)
        p = subprocess.run([sys.executable, ARM_SCRIPT, "--self-test"], cwd=td, capture_output=True, text=True)
        return p.returncode, (p.stdout + p.stderr)[-600:]


def run_partial_checkout_cases(root, case) -> None:
    import yaml

    seen = []
    for wf in sorted((root / ".github/workflows").glob("*.yml")):
        if f"{ARM_SCRIPT} --self-test" not in wf.read_text():
            continue
        for name, job in yaml.safe_load(wf.read_text())["jobs"].items():
            steps = job.get("steps") or []
            if not any(f"{ARM_SCRIPT} --self-test" in str(s.get("run", "")) for s in steps):
                continue
            sparse = [str((s.get("with") or {}).get("sparse-checkout", "")).split() for s in steps
                      if str(s.get("uses", "")).startswith("actions/checkout")
                      and "repository" not in (s.get("with") or {})]
            if not sparse or not sparse[0]:
                continue  # the whole tree
            seen.append(name)
            rc, log = run_arm_self_test(root, sparse[0])
            case(f"arm self-test passes on the partial checkout of `{wf.name}` / `{name}`", rc == 0, log)
    # `delivery-verdict` asks for a live publisher from a partial checkout too: every file the script
    # imports must be on it, or the verdict could only ever answer "could not be read".
    steps = yaml.safe_load((root / WORKFLOW).read_text(encoding="utf-8"))["jobs"]["delivery-verdict"]["steps"]
    files = [line for s in steps for line in str((s.get("with") or {}).get("sparse-checkout", "")).split()]
    with tempfile.TemporaryDirectory() as td:
        for name in files:
            (Path(td) / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(root / name, Path(td) / name)
        loads = {name: subprocess.run([sys.executable, f".github/scripts/{name}", "--help"], cwd=td, capture_output=True, text=True)
                 for name in ("cd-live-publisher.py", "cd-target.py")}
    for name, p in loads.items():
        case(f"`{name}` loads on the partial checkout of `delivery-verdict`", p.returncode == 0, p.stderr[-600:])
    case("the partial-checkout cases found the arm and control-first jobs", {"arm", "control-first"} <= set(seen), str(seen))


# ── The ladder: a registry blip is retried, and is never a link verdict (#9944) ─────────────────
# main-cd run 51154156717: `docker run` pulled the tester implicitly, the registry answered EOF once,
# and the promoted set was refused for the fleet as if a module did not link. Both steps are EXECUTED
# here against a stub registry whose tester pull fails the first N times.
LADDER_DOCKER = r'''#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOCKER_CALLS"
case "$1" in
  pull) case "$*" in *mw-plugin-test*)
          n=$(grep -c '^pull .*mw-plugin-test' "$DOCKER_CALLS")
          [ "$n" -gt "$PULL_FAILS" ] || { echo "failed to fetch oauth token: EOF" >&2; exit 1; } ;; esac ;;
  create) echo cid ;;
esac
'''


def run_ladder(root: Path, pull_fails: int) -> tuple[int, int | None, list[str], str]:
    """(stage exit code, link exit code or None when it never ran, docker calls, log)."""
    import yaml

    steps = yaml.safe_load((root / WORKFLOW).read_text())["jobs"]["platform-ladder-compat"]["steps"]
    bodies = [next(s["run"] for s in steps if str(s.get("name", "")).startswith(prefix))
              for prefix in ("Stage the promoted images", "Link the deployed plugins")]
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        (tmp / "bin").mkdir()
        for name, text in (("docker", LADDER_DOCKER), ("az", "#!/usr/bin/env bash\n"), ("sleep", "#!/usr/bin/env bash\n")):
            (tmp / "bin" / name).write_text(text)
            (tmp / "bin" / name).chmod(0o755)
        (tmp / "deployed-plugins").mkdir()
        (tmp / "deployed-plugins/x.module.nupkg").touch()
        calls = tmp / "docker"
        calls.touch()
        digest = "@sha256:" + "a" * 64
        e = {**os.environ, "PATH": f"{tmp / 'bin'}:{os.environ['PATH']}", "DOCKER_CALLS": str(calls),
             "PULL_FAILS": str(pull_fails), "RUNNER_TEMP": str(tmp), "GITHUB_WORKSPACE": str(root),
             "PORTAL": "acme.azurecr.io/memex-portal-ai" + digest, "TESTER": "acme.azurecr.io/mw-plugin-test" + digest,
             "BASE_EPOCH": "1"}
        codes, log = [], ""
        for body in bodies:
            p = subprocess.run(["bash", "-c", body], env=e, cwd=root, capture_output=True, text=True)
            codes.append(p.returncode)
            log += p.stdout + p.stderr
            if p.returncode:
                break
        return codes[0], codes[1] if len(codes) > 1 else None, calls.read_text().splitlines(), log


def run_ladder_cases(root, case) -> None:
    import yaml

    stage, link, docker, log = run_ladder(root, 1)
    case("ladder: ONE failed tester pull is retried and the modules are linked",
         stage == 0 and link == 0 and any(c.startswith("run ") and "platform-link" in c for c in docker), f"{docker} {log}")
    stage, link, docker, log = run_ladder(root, 99)
    case("ladder: a registry that stays down reds the STAGE step — the link step gives no verdict",
         stage != 0 and link is None and not any(c.startswith("run ") for c in docker) and "not a verdict" in log,
         f"stage={stage} link={link} {docker} {log}")
    jobs = yaml.safe_load((root / WORKFLOW).read_text())["jobs"]
    prefix = re.search(r'^LADDER_LINK_STEP_PREFIX = "(.+)"$', (root / ARM_SCRIPT).read_text(), re.M)
    case("ladder: main-cd.yml names the link step arm-promoted-set.py looks for",
         prefix is not None and any(str(s.get("name", "")).startswith(prefix.group(1))
                                    for s in jobs["platform-ladder-compat"]["steps"]), str(prefix))
    for job in ("platform-ladder-compat", "published-modules"):
        implicit = [line.strip() for st in jobs[job]["steps"] for line in str(st.get("run", "")).splitlines()
                    if re.search(r"\bdocker (run|create)\b", line) and "--pull never" not in line]
        case(f"`{job}` never pulls an image implicitly (docker run/create carry --pull never)", not implicit, str(implicit))


# ── Phase D: the line pointers AND `latest` on the portal and the migration ─────────────────────
# `latest` on memex-portal-ai / memex-migration is the default the Aspire integration and the CLI
# pull from the fleet registry. Its only producer had been a retired release lane, so it vanished
# (Doc/Architecture/ImageTagContract). It now moves in `arm`'s Phase D beside `<major>-latest`:
# on an ARMED set, forward only, on ACR + GHCR + cr. The step is EXECUTED here against stub
# registries — what it writes, where, from which source — and against two controls that must
# leave `latest` untouched (a newer armed set; an unplaceable version).
LINE_POINTERS_STEP_ID = "line_pointers"
LP_ACR = "meshweaver.azurecr.io"
LP_REGISTRY = "cr.meshweaver.cloud"
LP_VERSION = "3.1.10400"
LP_STAGING = "staging-abc1234-777"

RECORDING_DOCKER = r'''#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOCKER_CALLS"
'''
RECORDING_MIRROR = r'''#!/usr/bin/env bash
printf '%s\n' "$*" >> "$MIRROR_CALLS"
'''


def line_pointer_step(root: Path) -> str:
    try:
        return workflow_yaml.step_run(root / WORKFLOW, LINE_POINTERS_STEP_ID, job_name="arm", expressions={
            "env.ACR": LP_ACR, "env.REGISTRY": LP_REGISTRY, "github.repository_owner": "Systemorph"})
    except workflow_yaml.WorkflowYamlError as e:
        die(str(e))


def run_line_pointer_step(root: Path, body: str, portal_tags: list[str],
                          platform_version: str | None = None,
                          v_plugin: str = LP_VERSION,
                          extra_env: dict[str, str] | None = None) -> tuple[int, str, list[str], list[str]]:
    """Run Phase D in a scratch tree: the real platform-version.py (or a replacement), a recording
    `docker` and mirror script, and the stub `az` answering memex-portal-ai's tag listing."""
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        scripts = tmp / "tree" / ".github" / "scripts"
        scripts.mkdir(parents=True)
        (scripts / "az_read.py").write_text((root / ".github/scripts/az_read.py").read_text())
        (scripts / "platform-version.py").write_text(
            platform_version if platform_version is not None
            else (root / ".github/scripts/platform-version.py").read_text())
        (scripts / "mirror-image-to-registry.sh").write_text(RECORDING_MIRROR)
        (scripts / "mirror-image-to-registry.sh").chmod(0o755)
        binp = tmp / "bin"
        binp.mkdir()
        (binp / "docker").write_text(RECORDING_DOCKER)
        (binp / "docker").chmod(0o755)
        (binp / "az").write_text(AZ_STUB)
        (binp / "az").chmod(0o755)
        docker_calls, mirror_calls, summary = tmp / "docker", tmp / "mirror", tmp / "summary"
        for f in (docker_calls, mirror_calls, summary):
            f.touch()
        e = dict(os.environ)
        for knob in ("AZ_FAIL", "AZ_TAGS_FAIL"):
            e.pop(knob, None)
        e.update({
            "PATH": f"{binp}:{e['PATH']}", "DOCKER_CALLS": str(docker_calls), "MIRROR_CALLS": str(mirror_calls),
            "GITHUB_STEP_SUMMARY": str(summary), "AZ_TAGS": "memex-portal-ai=" + ",".join(portal_tags),
            "V_PORTAL": LP_VERSION, "V_MIGRATION": LP_VERSION, "V_PLUGIN": v_plugin, "SRC_PORTAL_TAG": LP_STAGING,
            # The line (policy `major-lines-run-separately`): the default line, major 3, which moves
            # `latest` — main's behaviour. The per-line cases override these.
            "MAJOR": "3", "MOVES_LATEST": "true",
        })
        e.update(extra_env or {})
        p = subprocess.run(["bash", "-c", body], env=e, cwd=tmp / "tree", capture_output=True, text=True)
        return (p.returncode, p.stdout + p.stderr + summary.read_text(),
                docker_calls.read_text().splitlines(), mirror_calls.read_text().splitlines())


def latest_writes(docker: list[str], mirror: list[str]) -> dict[str, list[str]]:
    """Every call that writes `<repo>:latest`, keyed by the reference it writes."""
    out: dict[str, list[str]] = {}
    for call in docker + mirror:
        for ref in re.findall(r"(\S+/(?:memex-portal-ai|memex-migration):latest)\b", call):
            out.setdefault(ref, []).append(call)
    return out


def promote_latest_problems(workflow_text: str) -> list[str]:
    """`promote` (phase A/B — a PROMOTED, not yet armed, set) may write `latest` on the tester alone.
    A portal or migration `latest` there would hand a fresh install a set nobody armed."""
    import yaml

    job = ((yaml.safe_load(workflow_text).get("jobs") or {}).get("promote")) or {}
    if not job:
        return ["`promote` is missing — the guard's subject moved; re-point it rather than pass on nothing"]
    problems = []
    for st in job.get("steps") or []:
        for line in str(st.get("run", "")).splitlines():
            code = line.split(" #", 1)[0]
            if code.lstrip().startswith("#") or ":latest" not in code:
                continue
            if "mw-plugin-test" not in code:
                problems.append(f"`promote` step {st.get('name')!r} writes a `latest` that is not the tester's: {code.strip()[:140]}")
    return problems


# ── promote, Phase B: the line's OWN label, and `latest` only from the line that moves it ─────────
# Policy `major-lines-run-separately`. Executed against stub registries and a stub `gh` (the other
# lines' CD runs), so "main3's promote never tags `latest`" is a reading of the real step, not a
# claim about it.
POINTERS_B_STEP_ID = "pointers_b"
PB_STAGING = "staging-abc1234-888"

# The commit order of the stub: `compare/BASE...HEAD` answers from $PB_ORDER, oldest first.
PB_GH_STUB = r"""#!/usr/bin/env python3
import json, os, re, sys
m = re.search(r"/compare/([0-9a-f]+)\.\.\.([0-9a-f]+)", " ".join(sys.argv))
order = os.environ.get("PB_ORDER", "").split()
if not m or os.environ.get("PB_GH_FAIL"):
    sys.exit("gh: HTTP 502" if m else f"stub gh: unexpected call {sys.argv[1:]}")
base, head = (order.index(x[:7]) for x in m.groups())
print(json.dumps({"status": "ahead" if head > base else "behind" if head < base else "identical"}))
"""


def pointers_b_step(root: Path) -> str:
    try:
        return workflow_yaml.step_run(root / WORKFLOW, POINTERS_B_STEP_ID, job_name="promote", expressions={
            "env.ACR": LP_ACR, "env.REGISTRY": LP_REGISTRY, "github.repository_owner": "Systemorph"})
    except workflow_yaml.WorkflowYamlError as e:
        die(str(e))


# Two overlapping runs of one line: NEW's commit contains OLD's.
PB_OLD = {"version": "3.1.10399", "staging": "staging-01d1111-887", "sha": "01d1111"}
PB_OWN = {"version": "3.1.10400", "staging": PB_STAGING, "sha": "abc1234"}
PB_NEW = {"version": "3.1.10401", "staging": "staging-0e33333-889", "sha": "0e33333"}
PB_FLOATING = tuple(f"{reg}/{repo}:main" for reg in (LP_ACR, LP_REGISTRY)
                    for repo in ("memex-migration", "memex-portal-ai", "mw-core-tests", "mw-plugin-test")) + tuple(
    f"{reg}/mw-plugin-test:{t}" for reg, t in ((LP_ACR, "latest"), (LP_REGISTRY, "latest"),
                                              ("ghcr.io/systemorph", "latest"), ("ghcr.io/systemorph", "main")))


def pb_promoted(run: dict[str, str]) -> dict[str, str]:
    """What phase A of `run` left: its version tag on the tester."""
    return {f"{LP_ACR}/mw-plugin-test:{run['version']}": run["staging"]}


def pb_moved(run: dict[str, str]) -> dict[str, str]:
    """What phase B of `run` writes: every floating tag of the line."""
    return dict.fromkeys(PB_FLOATING, run["staging"])


def run_pointers_b_step(root: Path, body: str, run: dict[str, str] = PB_OWN, line: str = "main", moves_latest: str = "true",
                        before: dict[str, str] | None = None, meanwhile: dict[str, str] | None = None, at: str = "",
                        order: str = "01d1111 abc1234 0e33333", **knobs: str) -> tuple[int, str, dict[str, str], set[str]]:
    """(exit, log, the registry afterwards, every ref the STEP wrote). `meanwhile` is what another run
    writes `at` ("before"/"after" + a pattern) the first write of this step that matches the pattern."""
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        scripts = tmp / "tree" / ".github" / "scripts"
        scripts.mkdir(parents=True)
        for name in ("platform-version.py", "cd-superseded.py", "az_read.py", "ghrest.py", "mirror-image-to-registry.sh"):
            (scripts / name).write_text((root / ".github/scripts" / name).read_text())
        # The REAL mirror runs; only its admission by the control instance is stubbed.
        (scripts / "registry-publish-admission.sh").write_text("exit 0\n")
        (scripts / "mirror-image-to-registry.sh").chmod(0o755)
        (tmp / "bin").mkdir()
        for name, text in (("docker", PROMOTE_DOCKER), ("az", PROMOTE_AZ), ("gh", PB_GH_STUB), ("sleep", "#!/bin/sh\n")):
            (tmp / "bin" / name).write_text(text)
            (tmp / "bin" / name).chmod(0o755)
        registry, written = tmp / "tags", tmp / "written"
        registry.write_text("".join(f"{r} {b}\n" for r, b in {**(before or {}), **pb_promoted(run)}.items()))
        (tmp / "meanwhile").write_text("".join(f"{r} {b}\n" for r, b in (meanwhile or {}).items()))
        written.touch()
        when, _, pattern = at.partition(" ")
        env = {**os.environ, "PATH": f"{tmp / 'bin'}:{os.environ['PATH']}", "REGISTRY_TAGS": str(registry),
               "WRITTEN": str(written), "MEANWHILE": str(tmp / "meanwhile") if at else "", "MEANWHILE_WHEN": when,
               "MEANWHILE_AT": pattern, "GITHUB_STEP_SUMMARY": str(tmp / "summary"), "RUNNER_TEMP": str(tmp),
               "GITHUB_REPOSITORY": "Systemorph/MeshWeaver", "GH_TOKEN": "", "PB_ORDER": order,
               "V_PLUGIN": run["version"], "STAGING": run["staging"], "SHA": run["sha"], "TARGET": run["sha"] + "0" * 33,
               "MAJOR": "3", "LINE": line, "LABEL": line, "MOVES_LATEST": moves_latest, **knobs}
        p = subprocess.run(["bash", "-c", body], env=env, cwd=tmp / "tree", capture_output=True, text=True)
        return (p.returncode, p.stdout + p.stderr, dict(r.split() for r in registry.read_text().splitlines()),
                set(written.read_text().split()))


def run_pointers_b_cases(root, case) -> None:
    body = pointers_b_step(root)
    if "cd-superseded.py --holder" not in body or "MOVES_LATEST" not in body:
        die(f"step `{POINTERS_B_STEP_ID}` no longer asks which set holds the floating tags or its `movesLatest` — "
            "these cases would pass vacuously")

    rc, log, tags, r3 = run_pointers_b_step(root, body, line="main3", moves_latest="false")
    case("promote (line main3): moves `main3` on every repository of the set, in ACR, cr and GHCR",
         rc == 0 and all(f"{reg}/{repo}:main3" in r3 for reg in (LP_ACR, LP_REGISTRY) for repo in PROMOTE_SET)
         and "ghcr.io/systemorph/mw-plugin-test:main3" in r3, f"rc={rc} refs={sorted(r3)} log={log}")
    case("promote (line main3) writes `latest` NOWHERE — not ACR, not cr, not GHCR (it does not move it)",
         rc == 0 and not any(r.endswith(":latest") for r in r3), f"refs={sorted(r3)}")
    case("promote (line main3) never writes the `main` label",
         rc == 0 and not any(r.endswith(":main") for r in r3), f"refs={sorted(r3)}")
    own = {f"ghcr.io/systemorph/mw-plugin-test:{t}" for t in (PB_OWN["version"], PB_OWN["sha"])}
    rc, log, tags, rm = run_pointers_b_step(root, body)
    case("promote (line main, moves `latest`): exactly the label, the tester's `latest` and its own GHCR tags",
         rc == 0 and rm == set(PB_FLOATING) | own and pb_moved(PB_OWN).items() <= tags.items(), f"rc={rc} refs={sorted(rm)} log={log}")
    leaky = body.replace('if [ "$MOVES_LATEST" = "true" ]; then', 'if true; then', 1)
    rc, log, tags, refs = run_pointers_b_step(root, leaky, line="main3", moves_latest="false")
    case("MUTATION CONTROL — with the `movesLatest` gate removed, main3's promote DOES tag `latest` (the case above can fail)",
         leaky != body and any(r.endswith("mw-plugin-test:latest") for r in refs), f"mutation applied={leaky != body}")
    # never backwards, per line: another line's newer set does not hold this line's label back …
    other_line = {f"{LP_ACR}/mw-plugin-test:4.0.10450": "staging-0e33333-889"}
    rc, log, tags, refs = run_pointers_b_step(root, body, line="main3", moves_latest="false", before=other_line)
    case("a NEWER set of the OTHER line does not hold main3's label back",
         rc == 0 and tags.get(f"{LP_ACR}/memex-portal-ai:main3") == PB_STAGING, f"rc={rc} log={log}")
    rc, log, tags, refs = run_pointers_b_step(root, body, before={**pb_promoted(PB_NEW), **pb_moved(PB_NEW)})
    case("… while a newer set of the same line holds every floating tag; only this set's own GHCR version is written",
         rc == 0 and pb_moved(PB_NEW).items() <= tags.items()
         and refs == {f"ghcr.io/systemorph/mw-plugin-test:{PB_OWN['version']}"}, f"rc={rc} refs={refs} log={log}")
    rc, log, tags, refs = run_pointers_b_step(root, body, before={**pb_promoted(PB_OLD), **pb_moved(PB_OLD)})
    case("a floating tag of an OLDER set moves forward", rc == 0 and pb_moved(PB_OWN).items() <= tags.items(), f"rc={rc} log={log}")
    late = {**PB_OLD, "version": "3.1.10402"}
    rc, log, tags, refs = run_pointers_b_step(root, body, before={**pb_promoted(late), **pb_moved(late)})
    case("… also when the older commit was published under a HIGHER number: the commits decide",
         rc == 0 and pb_moved(PB_OWN).items() <= tags.items(), f"rc={rc} log={log}")
    for what, knobs in (("commit order", {"PB_GH_FAIL": "1"}), ("tag listing", {"AZ_FAIL": "1"})):
        rc, log, tags, refs = run_pointers_b_step(root, body, before=pb_promoted(PB_NEW), **knobs)
        case(f"an unreadable {what} moves NOTHING (fail-closed)", rc != 0 and not refs, f"rc={rc} refs={refs} log={log}")
    rc, log, tags, refs = run_pointers_b_step(root, body, moves_latest="")
    case("an empty MOVES_LATEST moves NOTHING (never a guess whether the line moves `latest`)", rc != 0 and not refs, f"rc={rc}")

    # ── #10494: two runs overlap. The other run's writes land in the middle of this step. ──
    first, last = rf"{LP_ACR}/memex-migration:main ", r"ghcr\.io/systemorph/mw-plugin-test:main "
    middle = rf"{LP_REGISTRY}/memex-portal-ai:main "
    whole_new = {**pb_promoted(PB_NEW), **pb_moved(PB_NEW)}
    for where, at in (("before this run's first write", f"before {first}"), ("in the middle of its writes", f"after {middle}"),
                      ("after its last write", f"after {last}")):
        rc, log, tags, refs = run_pointers_b_step(root, body, meanwhile=whole_new, at=at)
        case(f"overlap, the NEWER run promotes {where}: every floating tag ends on the newer build, and the log says so",
             rc == 0 and pb_moved(PB_NEW).items() <= tags.items() and "putting the newer one back" in log
             and tags.get(f"ghcr.io/systemorph/mw-plugin-test:{PB_OWN['sha']}") == PB_STAGING,
             f"rc={rc} tags={ {k: v for k, v in tags.items() if k in PB_FLOATING} } log={log}")
        rc, log, tags, refs = run_pointers_b_step(root, body, before=pb_promoted(PB_OLD), meanwhile=pb_moved(PB_OLD), at=at)
        case(f"overlap, the OLDER run writes {where}: every floating tag ends on this newer build, and the run is green",
             rc == 0 and pb_moved(PB_OWN).items() <= tags.items(), f"rc={rc} log={log}")
    # The newer set exists, but not every image of it is in every registry: hands off, in both directions.
    halfway = {**pb_promoted(PB_NEW), f"{LP_ACR}/memex-migration:main": PB_NEW["staging"]}
    before_run = {**pb_promoted(PB_OLD), **pb_moved(PB_OLD)}
    rc, log, tags, refs = run_pointers_b_step(root, body, before=before_run, meanwhile=halfway, at=f"after {first}")
    untouched = {r: b for r, b in tags.items() if r in PB_FLOATING and r.rsplit("/", 1)[1] != "memex-migration:main"}
    case("overlap, the newer set's images are not all verified yet: this run writes no further floating tag, neither its own nor the newer one",
         rc == 0 and "left to the newer run" in log and tags[f"{LP_ACR}/memex-migration:main"] == PB_NEW["staging"]
         and set(untouched.values()) == {PB_OLD["staging"]}, f"rc={rc} tags={tags} log={log}")
    left = {r: b for r, b in tags.items() if r in PB_FLOATING}
    rc, log, tags, refs = run_pointers_b_step(root, body, run=PB_NEW, before={**pb_promoted(PB_OWN), **left})
    case("… and the newer run then moves every one of them itself", rc == 0 and pb_moved(PB_NEW).items() <= tags.items(), f"rc={rc} log={log}")
    rc, log, tags, refs = run_pointers_b_step(root, body, meanwhile=whole_new, at=f"after {last}", MISSING=PB_NEW["staging"])
    case("overlap, an image of the newer set cannot be read back: the tags are left alone and the log says so",
         rc == 0 and "left to the newer run" in log and "putting the newer one back" not in log, f"rc={rc} log={log}")
    rc, log, tags, refs = run_pointers_b_step(root, body, meanwhile={f"{LP_ACR}/mw-core-tests:main": "staging-bad0000-1"},
                                              at=rf"after {LP_ACR}/mw-core-tests:main ", MEANWHILE_ALWAYS="1")
    case("a floating tag that never keeps the newest set is RED, never reported as moved",
         rc != 0 and "do not settle" in log, f"rc={rc} log={log}")
    # The mirror's own check is relaxed for this caller alone.
    copy = f'.github/scripts/mirror-image-to-registry.sh "{LP_ACR}/memex-portal-ai:{PB_STAGING}" "{LP_REGISTRY}/memex-portal-ai:abc1234"'
    for floating, expected in (("", 1), ("true", 3)):
        rc, log, tags, refs = run_pointers_b_step(root, copy, meanwhile={f"{LP_REGISTRY}/memex-portal-ai:abc1234": "staging-bad0000-1"},
                                                  at="after abc1234", MW_MIRROR_FLOATING=floating)
        case(f"mirror, MW_MIRROR_FLOATING={floating!r}: a target that names another image exits {expected}",
             rc == expected and ("did NOT land the same manifest" in log) == (expected == 1), f"rc={rc} log={log}")
    blind = body.replace('if [ "$written" = "$holder_staging" ] && settled "$written"; then', 'if [ -n "$written" ]; then', 1)
    rc, log, tags, refs = run_pointers_b_step(root, blind, meanwhile=whole_new, at=f"before {first}")
    stale = tags.get(f"{LP_ACR}/memex-migration:main")   # the one repository written between a look and the next
    case("MUTATION CONTROL — without the look after the write, the older build stays on a floating tag",
         blind != body and rc == 0 and stale == PB_OWN["staging"], f"mutation applied={blind != body} rc={rc} stale={stale}")
    # `latest` on the tester ALONE: this set is not armed. Read from what the step WROTE, because its tag
    # names are built from variables and `promote_latest_problems` reads literals.
    def latest_on(step):
        rc, log, tags, refs = run_pointers_b_step(root, step)
        return rc, {r.rsplit("/", 1)[1] for r in tags if r.endswith(":latest")}
    rc, on = latest_on(body)
    case("phase B, executed: `latest` lands on the tester and on no other repository", rc == 0 and on == {"mw-plugin-test:latest"}, f"rc={rc} on={on}")
    leaky = body.replace('if [ "$1" != mw-plugin-test ]; then', 'if false; then', 1)
    rc, on = latest_on(leaky)
    case("MUTATION CONTROL — a phase B that treats every repository like the tester puts `latest` on the portal, and is caught",
         leaky != body and "memex-portal-ai:latest" in on, f"mutation applied={leaky != body} rc={rc} on={on}")


# ── the control lane: one writer for the line's label (#10485) ─────────────────────────────────────
# Measured 2026-12-30: CD 52806480378 (core 08c7974) and CD 52805212360 (the older d325aa6)
# promoted their control images at the same time. Both jobs wrote `memex-control:main`; the older run's
# write landed between the newer run's copy and its readback, so the newer build went RED and `main`
# named the older one. The steps are EXECUTED here, in that order, against a stub registry.
def run_control_label_cases(root, case) -> None:
    import yaml
    text = (root / WORKFLOW).read_text(encoding="utf-8")
    fill = {"env.ACR": LP_ACR, "env.REGISTRY": LP_REGISTRY}
    try:
        identity = workflow_yaml.step_run(root / WORKFLOW, "control_identity", job_name="control-promote", expressions=fill)
        tag = workflow_yaml.step_run(root / WORKFLOW, "tag_control", job_name="control-first", expressions=fill)
    except workflow_yaml.WorkflowYamlError as e:
        die(str(e))

    def written(body: str, env: dict[str, str]) -> tuple[int, str, set[str]]:
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            scripts = tmp / "tree/.github/scripts"
            scripts.mkdir(parents=True)
            (scripts / "platform-version.py").write_text((root / ".github/scripts/platform-version.py").read_text())
            (tmp / "bin").mkdir()
            for path, stub in ((scripts / "mirror-image-to-registry.sh", RECORDING_MIRROR), (tmp / "bin/docker", RECORDING_DOCKER)):
                path.write_text(stub)
                path.chmod(0o755)
            for name in ("docker", "mirror", "summary"):
                (tmp / name).touch()
            p = subprocess.run(["bash", "-c", body], cwd=tmp / "tree", capture_output=True, text=True, env={
                **os.environ, "PATH": f"{tmp / 'bin'}:{os.environ['PATH']}", "DOCKER_CALLS": str(tmp / "docker"),
                "MIRROR_CALLS": str(tmp / "mirror"), "GITHUB_STEP_SUMMARY": str(tmp / "summary"), **env})
            refs: set[str] = set()
            for line in (tmp / "docker").read_text().splitlines():
                words = line.split()
                refs.update(words[i + 1] for i, w in enumerate(words) if w == "--tag")
            for line in (tmp / "mirror").read_text().splitlines():
                refs.update(line.split()[1:])
            return p.returncode, p.stdout + p.stderr, refs

    def both(*tags: str) -> set[str]:
        return {f"{host}/memex-control:{t}" for host in (LP_ACR, LP_REGISTRY) for t in tags}

    newer = {"SHA": "08c7974", "STAGING": "staging-08c7974-2", "V_CONTROL": "4.0.17459", "LABEL": "main"}
    older = {"SHA": "d325aa6", "STAGING": "staging-d325aa6-1", "V_CONTROL": "4.0.17458", "LABEL": "main"}
    for run in (newer, older):
        rc, log, refs = written(identity, run)
        case(f"control-promote of {run['SHA']} writes its commit's own tag on both registries, and nothing that moves",
             rc == 0 and refs == both(run["SHA"]), f"rc={rc} refs={sorted(refs)} log={log}")

    spec = importlib.util.spec_from_file_location("arm_promoted_set", root / ".github/scripts/arm-promoted-set.py")
    arm = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(arm)
    for order in ((newer, older), (older, newer)):
        registry: dict[str, str] = {}
        ok, logs = True, []
        for run in order:
            rows = [{"tags": [t]} for t in registry]
            move = arm.control_first(rows, run["V_CONTROL"])["move_pointers"]
            rc, log, refs = written(tag, {**run, "MOVE": str(move).lower()})
            ok = ok and rc == 0 and both(run["V_CONTROL"]) <= refs and (both("main", "4-latest") <= refs) == move
            logs.append(log)
            registry.update({r.rsplit(":", 1)[1]: run["SHA"] for r in refs})
        case(f"control-first, {order[0]['SHA']} then {order[1]['SHA']}: `main` ends on the newer build, each version on its own",
             ok and registry["main"] == registry["4-latest"] == newer["SHA"] and registry[older["V_CONTROL"]] == older["SHA"],
             f"{registry} {logs}")
    rc, log, refs = written(tag, {**newer, "LABEL": "", "MOVE": "true"})
    case("control-first without a line label writes NOTHING", rc != 0 and not refs, f"rc={rc} refs={sorted(refs)}")

    def writers(workflow_text: str) -> dict[str, object]:
        """The control-lane jobs whose steps name both the control repository and the label, with their concurrency group."""
        return {name: (job.get("concurrency") or {}).get("group") for name, job in yaml.safe_load(workflow_text)["jobs"].items()
                if any("/memex-control:" in str(s.get("run", "")) and "$LABEL" in str(s.get("run", "")) for s in job.get("steps", []))}
    case("the label of memex-control has ONE writing job, and its runs are serialized for all lines",
         writers(text) == {"control-first": "main-cd-control-first"}, f"{writers(text)}")
    own = '"${{ env.REGISTRY }}/memex-control:$SHA"'
    leaky = text.replace(own, own + ' "${{ env.REGISTRY }}/memex-control:$LABEL"', 1)
    case("MUTATION CONTROL: a control-promote that writes the label again is caught",
         leaky != text and "control-promote" in writers(leaky), f"{writers(leaky)}")


# ── promote as a WHOLE: a death between two phases must read as an INCOMPLETE set (#10186) ─────────
# The reconcile probe (`check-image-set.sh <short-sha>`) reads commit tags and nothing else. While phase
# A wrote them first, a death in phase B — or before the promotion record — left a set the probe called
# complete: nothing re-promoted it, and `arm`, which reads records, never offered it to an instance.
# So every tag-writing step of the real job is run IN ORDER against a stub registry that remembers its
# tags, one write is made to fail, and the real probe reads what is left.
PROMOTE_DOCKER = r"""#!/usr/bin/env python3
# A registry in one file, `<ref> <build>` per line, the last line of a ref wins. A build is named by its
# staging tag, which resolves in every repository. `imagetools create --tag T… SRC` writes every tag onto
# SRC's build, or nothing when $DIES_AT matches; `inspect` answers a build's digest. $MEANWHILE is what
# ANOTHER run writes before/after the first write here that matches $MEANWHILE_AT.
import json, os, re, sys
argv, env = sys.argv[1:], os.environ
tags = dict(line.split() for line in open(env["REGISTRY_TAGS"], encoding="utf-8"))
def build(ref):
    if "@" in ref:       # by digest: only where a tag of that repository names the build; a staging tag is in ACR and cr
        repo, digest = ref.split("@sha256:")
        return digest if not repo.startswith("ghcr.io/") or any(r.rsplit(":", 1)[0] == repo and b == digest for r, b in tags.items()) else None
    tag = ref.rsplit(":", 1)[1]
    return tag if tag.startswith("staging-") and tag != env.get("MISSING") else tags.get(ref)
def put(lines):
    with open(env["REGISTRY_TAGS"], "a", encoding="utf-8") as out:
        out.writelines(lines)
if argv[:3] == ["buildx", "imagetools", "inspect"] and "--format" in argv:
    if not build(argv[3]):
        sys.exit(f"ERROR: {argv[3]}: not found")
    print(json.dumps("sha256:" + build(argv[3])))
elif argv[:3] == ["buildx", "imagetools", "create"]:
    refs = [argv[i + 1] for i, a in enumerate(argv) if a == "--tag"]
    call = " ".join([*refs, argv[-1]])
    if env.get("DIES_AT") and re.search(env["DIES_AT"], " ".join(argv)):
        sys.exit("ERROR: connect: connection refused")
    other = env.get("MEANWHILE") and re.search(env["MEANWHILE_AT"], call)
    if other:
        other = open(env["MEANWHILE"], encoding="utf-8").readlines()
        if not env.get("MEANWHILE_ALWAYS"):
            open(env["MEANWHILE"], "w").close()
    if other and env["MEANWHILE_WHEN"] == "before":
        put(other)
    put([f"{r} {build(argv[-1])}\n" for r in refs])
    if other and env["MEANWHILE_WHEN"] == "after":
        put(other)
    if env.get("WRITTEN"):
        with open(env["WRITTEN"], "a", encoding="utf-8") as out:
            out.writelines(f"{r}\n" for r in refs)
else:
    sys.exit(f"stub docker: unexpected call {argv}")
"""
PROMOTE_MIRROR = r"""#!/usr/bin/env bash
if [ -n "${MIRROR_DIES_AT:-}" ] && [[ "$*" =~ $MIRROR_DIES_AT ]]; then echo "ERROR: 502" >&2; exit 1; fi
src="$1"; shift
for t in "$@"; do printf '%s %s\n' "$t" "${src##*:}" >> "$REGISTRY_TAGS"; done
"""
PROMOTE_AZ = r"""#!/usr/bin/env python3
import json, os, sys
argv = sys.argv[1:]
if os.environ.get("AZ_FAIL"):
    sys.exit("ERROR: Please run 'az login' to setup account.")
tags = {}
for line in open(os.environ["REGISTRY_TAGS"], encoding="utf-8"):
    ref, build = line.split()
    tags[ref] = build
host = "meshweaver.azurecr.io/"
if argv[:3] == ["acr", "repository", "show-tags"]:
    repo = argv[argv.index("--repository") + 1]
    found = {r.split(":", 1)[1]: b for r, b in tags.items() if r.startswith(f"{host}{repo}:")}
    if "--detail" in argv:       # one row per TAG, with the digest it is on; a build carries its staging tag
        found = {**{b: b for b in found.values()}, **found}
        print(json.dumps([{"name": t, "digest": f"sha256:{b}"} for t, b in found.items()]))
    else:
        print("\n".join(found))
elif argv[:3] == ["acr", "manifest", "show"]:
    if host + argv[argv.index("--name") + 1] not in tags:
        sys.exit("ERROR: MANIFEST_UNKNOWN")
    print(json.dumps({"manifests": [{"platform": {"os": "linux", "architecture": a}} for a in ("amd64", "arm64")]}))
else:
    sys.exit(f"stub az: unmodelled invocation {argv!r}")
"""
PROMOTE_SET = ("memex-portal-ai", "memex-migration", "mw-plugin-test", "mw-core-tests")
PROMOTE_RECORD = "promotion-record"


def promote_steps(root: Path) -> list[tuple[str, str]]:
    """(name, run) of every step of `promote` that writes a tag, in job order; the upload of the
    promotion record is in the list under PROMOTE_RECORD, because `arm` reads nothing without it."""
    found = []
    for st in workflow_yaml.job(workflow_yaml.load(root / WORKFLOW), "promote").get("steps") or []:
        if "upload-artifact" in str(st.get("uses", "")) and (st.get("with") or {}).get("name") == PROMOTE_RECORD:
            found.append((PROMOTE_RECORD, ""))
        elif "imagetools create" in str(st.get("run", "")):
            try:
                found.append((str(st.get("name")), workflow_yaml.fill_expressions(st["run"], {
                    "env.ACR": LP_ACR, "env.REGISTRY": LP_REGISTRY, "github.repository_owner": "Systemorph"},
                    str(st.get("name")))))
            except workflow_yaml.WorkflowYamlError as e:
                die(str(e))
    if PROMOTE_RECORD not in [n for n, _ in found] or len(found) < 3:
        die(f"`promote` no longer has its tag-writing steps and its record upload: {[n for n, _ in found]}")
    return found


def run_dead_newer_run_cases(root, case) -> None:
    """#10494: the newer run dies after its promotion record, before the commit's tags. The older run then puts
    the floating tags on that set. What must hold: the probe calls it incomplete, so the gate builds again,
    and the next set takes the tags. (The dead run's own red `promote` files the CD alert.)"""
    import yaml
    body, steps = pointers_b_step(root), promote_steps(root)
    dead = {**pb_promoted(PB_NEW), **pb_moved(PB_NEW)}
    for repo in PROMOTE_SET:       # its phase A in the fleet registry; NO commit tag in ACR
        dead[f"{LP_REGISTRY}/{repo}:{PB_NEW['sha']}"] = PB_NEW["staging"]
    rc, log, tags, refs = run_pointers_b_step(root, body, meanwhile=dead, at=rf"after {LP_ACR}/memex-migration:main ")
    case("the newer run died after its promotion record: the older run still never leaves its own build on a floating tag",
         rc == 0 and pb_moved(PB_NEW).items() <= tags.items(), f"rc={rc} log={log}")
    delivered_by = extract_step(root, DELIVERED_BY_STEP_ID)
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        (tmp / ".github/scripts").mkdir(parents=True)
        for name in ("check-image-set.sh", "az_read.py"):
            (tmp / ".github/scripts" / name).write_text((root / ".github/scripts" / name).read_text())
            (tmp / ".github/scripts" / name).chmod(0o755)
        (tmp / "az").write_text(PROMOTE_AZ)
        (tmp / "az").chmod(0o755)
        for complete in (False, True):
            finished = {f"{LP_ACR}/{repo}:{PB_NEW['sha']}": PB_NEW["staging"] for repo in PROMOTE_SET} if complete else {}
            (tmp / "tags").write_text("".join(f"{r} {b}\n" for r, b in {**tags, **finished}.items()))
            (tmp / "out").write_text("")
            # The hardest gate state: HEAD changed no image input since the dead set.
            p = subprocess.run(["bash", "-c", delivered_by], cwd=tmp, capture_output=True, text=True, env={
                **os.environ, "PATH": f"{tmp}:{os.environ['PATH']}", "REGISTRY_TAGS": str(tmp / "tags"), "GITHUB_OUTPUT": str(tmp / "out"),
                "GITHUB_STEP_SUMMARY": str(tmp / "summary"), "SHORT": "0f44444", "COMPLETE": "false", "RELEVANT": "false",
                "NEWEST_SHORT": PB_NEW["sha"]})
            out = (tmp / "out").read_text()
            case(f"… the gate reads that set as {'delivered once its commit tags exist (control)' if complete else 'NOT delivered, so the next push or hourly run builds again'}",
                 p.returncode == 0 and f"delivered={str(complete).lower()}\n" in out, f"out={out} log={p.stdout + p.stderr}")
    for what, heal in (("a rebuild of the same commit", {**PB_NEW, "version": "3.1.10402", "staging": "staging-0e33333-890"}),
                       ("the next commit", {"version": "3.1.10402", "staging": "staging-0f44444-890", "sha": "0f44444"})):
        rc, log, after, refs = run_pointers_b_step(root, body, run=heal, before=tags, order="01d1111 abc1234 0e33333 0f44444")
        case(f"… and {what} takes every floating tag", rc == 0 and pb_moved(heal).items() <= after.items(), f"rc={rc} log={log}")
    names = [n for n, _ in steps]
    alert = yaml.safe_load((root / WORKFLOW).read_text(encoding="utf-8"))["jobs"]["alert-on-failure"]
    case("… the record is uploaded before the commit's tags, and a red `promote` files the CD alert",
         names.index(PROMOTE_RECORD) < len(names) - 1 and "promote" in alert["needs"] and "'failure'" in alert["if"], f"{names} {alert['needs']}")


def run_promote(root: Path, steps: list[tuple[str, str]], dies_at: str = "", mirror_dies_at: str = "",
                dies_at_record: bool = False, before: dict[str, str] | None = None) -> tuple[bool, bool, dict[str, str], str]:
    """(job finished, the reconcile probe calls the set complete, tags left behind, log)."""
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        scripts = tmp / "tree" / ".github" / "scripts"
        scripts.mkdir(parents=True)
        for name in ("platform-version.py", "cd-superseded.py", "ghrest.py", "check-image-set.sh", "az_read.py"):
            (scripts / name).write_text((root / ".github/scripts" / name).read_text())
        (tmp / "bin").mkdir()
        for path, text in ((scripts / "mirror-image-to-registry.sh", PROMOTE_MIRROR), (tmp / "bin/docker", PROMOTE_DOCKER),
                           (tmp / "bin/az", PROMOTE_AZ), (tmp / "bin/gh", PB_GH_STUB)):
            path.write_text(text)
            path.chmod(0o755)
        registry = tmp / "tags"
        registry.write_text("".join(f"{ref} {build}\n" for ref, build in (before or {}).items()))
        env = {**os.environ, "PATH": f"{tmp / 'bin'}:{os.environ['PATH']}", "REGISTRY_TAGS": str(registry),
               "GH_CALLS": str(tmp / "gh"), "GITHUB_STEP_SUMMARY": str(tmp / "summary"), "RUNNER_TEMP": str(tmp),
               "GITHUB_REPOSITORY": "Systemorph/MeshWeaver", "GH_TOKEN": "", "DIES_AT": dies_at,
               "MIRROR_DIES_AT": mirror_dies_at, "V_MIGRATION": LP_VERSION, "V_PLUGIN": LP_VERSION,
               "V_CORE_TESTS": LP_VERSION, "V_PORTAL": LP_VERSION, "STAGING": PB_STAGING, "SHA": "abc1234",
               "PLUGINS_SHORT": "def5678", "LINE": "main", "LABEL": "main", "MOVES_LATEST": "true",
               "TARGET": "abc1234" + "0" * 33, "MAJOR": "3"}
        finished, log = True, ""
        for name, body in steps:
            if name == PROMOTE_RECORD:
                finished = not dies_at_record
            else:
                p = subprocess.run(["bash", "-c", body], env=env, cwd=tmp / "tree", capture_output=True, text=True)
                log += p.stdout + p.stderr
                finished = p.returncode == 0
            if not finished:
                break
        probe = subprocess.run(["bash", ".github/scripts/check-image-set.sh", "abc1234"], env=env,
                               cwd=tmp / "tree", capture_output=True, text=True)
        tags = dict(line.split() for line in registry.read_text().splitlines())
        return finished, probe.returncode == 0, tags, log + probe.stdout


def run_torn_promote_cases(root, case) -> None:
    steps = promote_steps(root)
    finished, complete, tags, log = run_promote(root, steps)
    case("promote: a job that finishes leaves a set the reconcile probe calls complete, in ACR and in the fleet registry",
         finished and complete and all(tags.get(f"{host}/{repo}:abc1234") == PB_STAGING
                                       for host in (LP_ACR, LP_REGISTRY) for repo in PROMOTE_SET), log)
    for what, knobs in (
            ("phase A", {"dies_at": rf"mw-core-tests:{re.escape(LP_VERSION)}"}),
            ("the first pointer of phase B (run 35600739589, #10186)", {"dies_at": r"memex-migration:main "}),
            ("the last write of phase B (the GHCR mirror)", {"dies_at": r"ghcr\.io/"}),
            ("the fleet registry's half of phase B", {"mirror_dies_at": r":main( |$)"}),
            ("the promotion record, without which `arm` never offers the set", {"dies_at_record": True}),
            ("the last commit tag in the fleet registry", {"mirror_dies_at": r"memex-portal-ai:abc1234"})):
        finished, complete, tags, log = run_promote(root, steps, **knobs)
        case(f"promote dies at {what}: the reconcile probe reads the set as INCOMPLETE",
             not finished and not complete, f"finished={finished} complete={complete} tags={sorted(tags)} {log[-600:]}")
    # A REBUILD of a commit that already has a complete set, dying in phase B: the commit tags still name
    # the EARLIER build everywhere, so the version read off `memex-migration:<sha>` is one that shipped.
    earlier = {f"{LP_ACR}/{repo}:{tag}": "staging-abc1234-111" for repo in PROMOTE_SET for tag in ("abc1234", "3.1.10300")}
    finished, complete, tags, log = run_promote(root, steps, dies_at=r"memex-migration:main ", before=earlier)
    case("a rebuild that dies in phase B leaves the commit's earlier complete set whole, never half of each",
         not finished and complete and {tags[f"{LP_ACR}/{repo}:abc1234"] for repo in PROMOTE_SET} == {"staging-abc1234-111"},
         f"finished={finished} complete={complete} tags={tags}")


def run_line_pointer_cases(root, case) -> None:
    body = line_pointer_step(root)
    if "line-pointers" not in body or "mirror-image-to-registry.sh" not in body:
        die(f"step `{LINE_POINTERS_STEP_ID}` no longer derives the pointers or mirrors to the fleet registry — "
            "these cases would pass vacuously")
    want = {f"{reg}/{repo}:latest" for repo in ("memex-portal-ai", "memex-migration")
            for reg in (LP_ACR, "ghcr.io/systemorph", LP_REGISTRY)}

    # 1 ── The newest armed set: `latest` moves with `3-latest`, on all three registries.
    newest = [LP_VERSION, "3.1.10399", LP_STAGING, "main", "3-latest"]
    rc, log, docker, mirror = run_line_pointer_step(root, body, newest)
    writes = latest_writes(docker, mirror)
    case("Phase D moves `latest` on memex-portal-ai and memex-migration in ACR, GHCR and the fleet registry",
         rc == 0 and set(writes) == want, f"rc={rc} wrote={sorted(writes)} log={log}")
    portal_acr = writes.get(f"{LP_ACR}/memex-portal-ai:latest", [""])[0]
    case("...in the SAME write as `3-latest`, from the armed set's staging tag (never `main`)",
         f"{LP_ACR}/memex-portal-ai:3-latest" in portal_acr and portal_acr.endswith(f"memex-portal-ai:{LP_STAGING}"),
         f"call={portal_acr!r}")
    case("...and the fleet-registry copy goes through the digest-verified mirror",
         any(f"{LP_REGISTRY}/memex-portal-ai:latest" in m and f"{LP_REGISTRY}/memex-portal-ai:3-latest" in m for m in mirror)
         and any(f"{LP_REGISTRY}/memex-migration:latest" in m for m in mirror), f"mirror={mirror}")

    # 1b ── THE MATCHED CHANNEL (#7303 review). `mw build plugin` refuses a tester/portal pair whose
    #       framework identities differ, and the tester's `latest` follows PROMOTED sets (phase B)
    #       while the portal's pointers follow ARMED ones. So when a newer set is promoted ahead of
    #       arming, the tester's `<major>-latest` must name the ARMED set: written here, from the
    #       armed version tag (never `latest`/`main`), BEFORE the portal's pointers, and never
    #       touching the tester's own `latest`.
    tester_calls = [c for c in docker if "/mw-plugin-test:" in c]
    tester_mirror = [m for m in mirror if "/mw-plugin-test:" in m]
    tester_refs = {r for c in tester_calls + tester_mirror for r in re.findall(r"(\S+/mw-plugin-test:\S+)", c)}
    want_tester = {f"{reg}/mw-plugin-test:{t}" for reg in (LP_ACR, "ghcr.io/systemorph", LP_REGISTRY)
                   for t in ("3-latest", "3.1-latest")}
    case("promotion ahead of arming: the tester's `3-latest`/`3.1-latest` move to the ARMED set on ACR, GHCR and cr",
         want_tester <= tester_refs, f"tester refs={sorted(tester_refs)}")
    case("...from the armed set's own version tag — the same set the portal's `latest` names",
         bool(tester_calls) and all(c.endswith(f"mw-plugin-test:{LP_VERSION}") for c in tester_calls)
         and bool(tester_mirror) and all(f"{LP_ACR}/mw-plugin-test:{LP_VERSION}" in m.split()[0] for m in tester_mirror),
         f"calls={tester_calls} mirror={tester_mirror}")
    case("...and Phase D NEVER moves the tester's `latest` (that is phase B's, following promoted sets)",
         not any(r.endswith("/mw-plugin-test:latest") for r in tester_refs), f"tester refs={sorted(tester_refs)}")
    first_portal = next((i for i, c in enumerate(docker) if "/memex-portal-ai:" in c), len(docker))
    case("...and the tester's pointers land BEFORE the portal's `latest` (a puller never sees the portal ahead)",
         bool(tester_calls) and docker.index(tester_calls[-1]) < first_portal, f"docker={docker}")

    # 1c ── NEGATIVE CONTROL: a set whose tester and portal disagree on the version moves NOTHING.
    rc, log, docker_m, mirror_m = run_line_pointer_step(root, body, newest, v_plugin="3.1.10401")
    case("an armed set whose tester and portal disagree on the version moves no pointer at all",
         rc != 0 and not docker_m and not mirror_m, f"rc={rc} docker={docker_m}")

    # 1d ── MUTATION CONTROL: Phase D without the tester leg must fail the matched-channel detector.
    no_tester = body.replace('for pair in "mw-plugin-test:$V_PLUGIN:$V_PLUGIN" ', 'for pair in ', 1)
    rc, log, docker_m, mirror_m = run_line_pointer_step(root, no_tester, newest)
    case("control: a Phase D that leaves the tester's line pointers behind is caught",
         no_tester != body and rc == 0 and not any("/mw-plugin-test:3-latest" in c for c in docker_m + mirror_m),
         "the mutation could not apply, or the tester still received its pointers")

    # 2 ── NEGATIVE CONTROL: a newer set was armed meanwhile — no pointer moves, `latest` included.
    rc, log, docker, mirror = run_line_pointer_step(root, body, ["3.1.10401"] + newest)
    case("a NEWER armed set leaves `latest` (and every line pointer) where that set put it",
         rc == 0 and not docker and not mirror and "newer set" in log, f"rc={rc} docker={docker} mirror={mirror}")

    # 2b ── PER MAJOR (policy `major-lines-run-separately`): a NEWER set of ANOTHER major does not
    #       hold this major's pointers back — and the negative control (the major filter removed)
    #       proves that is the filter's doing, not the fixture's.
    other_major = ["4.0.10500"] + newest
    rc, log, docker, mirror = run_line_pointer_step(root, body, other_major)
    case("a newer 4.x set does NOT hold the 3.x line's pointers back (within-major never-backwards)",
         rc == 0 and any("/memex-portal-ai:3-latest" in c for c in docker), f"rc={rc} docker={docker} log={log}")
    unfiltered = body.replace('| grep -E "^${MAJOR}\\." ', '', 1)
    rc, log, docker_u, _ = run_line_pointer_step(root, unfiltered, other_major)
    case("NEGATIVE CONTROL — without the major filter the 4.x set freezes the 3.x pointers",
         unfiltered != body and rc == 0 and not docker_u, f"mutation applied={unfiltered != body} rc={rc} docker={docker_u}")
    rc, log, docker, mirror = run_line_pointer_step(root, body, newest, extra_env={"MOVES_LATEST": "false"})
    case("a line that does not move `latest` moves its major's pointers and NO `latest` anywhere",
         rc == 0 and any("/memex-portal-ai:3-latest" in c for c in docker) and not latest_writes(docker, mirror),
         f"rc={rc} docker={docker}")
    rc, log, docker, mirror = run_line_pointer_step(root, body, newest, extra_env={"MAJOR": ""})
    case("no major moves NOTHING (never a comparison across majors)", rc != 0 and not docker and not mirror,
         f"rc={rc} docker={docker}")

    # 3 ── FAIL CLOSED: the pointer reader fails — nothing moves, never `latest` alone.
    real = (root / ".github/scripts/platform-version.py").read_text()
    broken = real.replace('if len(argv) == 3 and argv[1] == "line-pointers":',
                          'if len(argv) == 3 and argv[1] == "line-pointers":\n        return 1\n    if False:', 1)
    rc, log, docker, mirror = run_line_pointer_step(root, body, newest, platform_version=broken)
    case("a line-pointer reader that fails moves NOTHING (no `latest` without its line pointers)",
         broken != real and rc != 0 and not latest_writes(docker, mirror), f"rc={rc} docker={docker} log={log}")

    # 4 ── MUTATION CONTROL: Phase D without `latest` must fail case 1's detector.
    mutated = body.replace("printf '%s latest' \"$p\"", "printf '%s' \"$p\"", 1)
    rc, log, docker, mirror = run_line_pointer_step(root, mutated, newest)
    case("control: a Phase D that drops `latest` is caught by the detector above",
         mutated != body and rc == 0 and set(latest_writes(docker, mirror)) != want,
         "the mutation could not apply, or the detector still saw every `latest` write")

    # 4b ── `release.yml` never writes the portal's or the migration's `latest` (#7303 review): a
    #       release can promote an OLDER set than the armed one, and only `arm` checks freshness.
    rel = (root / ".github/workflows/release.yml").read_text()
    def release_latest_problems(text: str) -> list[str]:
        out = []
        for n, line in enumerate(text.splitlines(), 1):
            code = re.split(r"\s#", line, maxsplit=1)[0]
            if code.lstrip().startswith("#") or ":latest" not in code:
                continue
            if "mw-plugin-test:latest" not in code:
                out.append(f"release.yml:{n} writes a `latest` that is not the tester's: {code.strip()[:140]}")
        return out
    problems = release_latest_problems(rel)
    case("release.yml writes `latest` on the tester only — never the portal's or the migration's (arm owns them)",
         not problems and "mw-plugin-test:latest" in rel, "; ".join(problems) or "the tester's GHCR `latest` vanished")
    back = rel.replace('"${args[@]}" "$ACR/$repo:$SHORT"', '"${args[@]}" --tag "$ACR/$repo:latest" "$ACR/$repo:$SHORT"', 1)
    case("control: the guard catches a release moving the portal's ACR `latest` (backwards on an older set)",
         back != rel and bool(release_latest_problems(back)), "the mutation could not apply, or passed")

    # 5 ── `promote` (an unarmed set) never writes the portal's or the migration's `latest`.
    text = (root / WORKFLOW).read_text()
    problems = promote_latest_problems(text)
    case("`promote` writes `latest` on the tester only — never on a set that is not armed", not problems, "; ".join(problems))
    leaked = text.replace(
        """printf '%s\\n' "${{ env.ACR }}/$1:$LABEL" "${{ env.REGISTRY }}/$1:$LABEL"\n""",
        """printf '%s\\n' "${{ env.ACR }}/$1:$LABEL" "${{ env.ACR }}/$1:latest" "${{ env.REGISTRY }}/$1:$LABEL"\n""", 1)
    case("control: the guard catches phase B moving the portal's `latest` on a promoted, unarmed set",
         leaked != text and bool(promote_latest_problems(leaked)), "the mutation could not apply, or passed")


def separation_problems(workflow_text: str) -> list[str]:
    """🚨 Policy `platform-module-deploy-separate` + `platform-deploy-control-first`, held structurally.

    "we separate platform deploy 100% from module deploy" — so `main-cd.yml` (the PLATFORM deploy):
      1. calls NO module lane: no `node-repo-module-pack.yml`, `node-repo-publish-bake.yml` or
         `node-repo-module-publish.yml` (packing, baking or sealing a module is the module's own lane);
      2. reads NO MeshWeaver.Plugins verdict and holds no Plugins credential (`refs/core-candidate`,
         `PLUGINS_TOKEN`, the content App) — what guards a platform roll is the platform verdict;
      3. checks MeshWeaver.Plugins out ONLY in the jobs that build the portal HOST (it lives there);
      4. `arm` needs the ladder (`platform-ladder-compat`) and nothing module-shaped;
      5. `control-first` gives control the build from `control-promote`, and never needs `arm`;
      6. a module-input job that carries `always()` PAYS for it: every need whose output it consumes,
         and `preflight`, is asserted `== 'success'` (else it runs on an EMPTY digest/identity)."""
    import yaml

    problems: list[str] = []
    doc = yaml.safe_load(workflow_text)
    jobs = doc.get("jobs") or {}
    # The portal HOST lives in MeshWeaver.Plugins: `gate` resolves the host commit (ls-remote), the
    # three image jobs check it out to build the host. That is platform provenance, not a module.
    host_builders = {"gate", "portal-image", "migration-image", "control-image"}
    for name, job in jobs.items():
        body = json.dumps(job)
        for lane in ("node-repo-module-pack.yml", "node-repo-publish-bake.yml", "node-repo-module-publish.yml"):
            if lane in str(job.get("uses", "")):
                problems.append(f"{name} calls the module lane `{lane}` — the platform deploy packs, bakes and seals no module")
        for needle in ("refs/core-candidate", "core-candidate/", "PLUGINS_TOKEN", "DEPENDENT_DISPATCH_APP"):
            if needle in body:
                problems.append(f"{name} reads `{needle}` — the platform deploy reads no MeshWeaver.Plugins verdict or credential")
        if "Systemorph/MeshWeaver.Plugins" in body and name not in host_builders:
            problems.append(f"{name} checks MeshWeaver.Plugins out — only the portal HOST resolver/builders may ({sorted(host_builders)})")
    arm = jobs.get("arm")
    if arm is None:
        problems.append("`arm` is missing — the guard's subject moved; re-point it rather than let it pass on nothing")
    else:
        needs = arm.get("needs") or []
        needs = [needs] if isinstance(needs, str) else needs
        if "platform-ladder-compat" not in needs:
            problems.append("`arm` does not need `platform-ladder-compat` — the ladder is half of the platform verdict")
        for n in needs:
            if n.startswith("plugins-") or n in ("published-modules", "satellite-compat"):
                problems.append(f"`arm` needs `{n}` — a module job must never gate the platform arm")
        # `select` reads `.github/control-instance.json`; a sparse checkout without it refuses every
        # arming (review on #6143) — the file sits BESIDE the scripts, so it must be named.
        checkout = next((s for s in arm.get("steps") or [] if str(s.get("uses", "")).startswith("actions/checkout")), {})
        sparse = str((checkout.get("with") or {}).get("sparse-checkout", ""))
        if sparse and ".github/control-instance.json" not in sparse:
            problems.append("`arm`'s sparse checkout omits `.github/control-instance.json` — `select` cannot name control and refuses every arming")
        # MeshWeaver#8279: `select` tells a line HELD by control's declared updatePattern from a frozen
        # control only with control's record; without it every run refuses (and, before, a held v4
        # line read as FROZEN and turned CD red every hour).
        arm_runs = [str(s.get("run", "")) for s in arm.get("steps") or []]
        select_run = next((r for r in arm_runs if "arm-promoted-set.py select" in r), "")
        if "--control-record" not in select_run:
            problems.append("`arm` runs `select` without --control-record — a line held by control's declared updatePattern would read as a frozen control")
        if not any("control-record.json" in r and "gh api" in r for r in arm_runs):
            problems.append("`arm` never reads control's record into control-record.json — `select --control-record` has nothing to read")
        # 10. 🚫 Policy `line-no-first-instance`: a line that DECLARES none reads no record, and `select`
        #     is called without one ONLY on that declaration (cd-line.py's `first_instance` output).
        for sid in ("record", "record-token"):
            st = next((x for x in arm.get("steps") or [] if x.get("id") == sid), None)
            if st is None or "needs.line.outputs.first_instance != 'none'" not in str(st.get("if", "")):
                problems.append(f"`arm`'s `{sid}` step is not conditioned on `needs.line.outputs.first_instance != 'none'` "
                                "— a line that declares no first instance would read a record that does not exist")
        sel = next((x for x in arm.get("steps") or [] if x.get("id") == "select"), {})
        if ('[ "$FIRST_INSTANCE" = none ]' not in str(sel.get("run", ""))
                or "needs.line.outputs.first_instance" not in str((sel.get("env") or {}).get("FIRST_INSTANCE", ""))):
            problems.append("`arm`'s `select` drops --control-record on something other than the line's DECLARED "
                            "`firstInstance: none` (FIRST_INSTANCE from needs.line.outputs.first_instance)")
    # `arm-promoted-set.py` (its self-test AND its line lookup) reads `.github/delivery-lines.json`;
    # a sparse checkout without it refused every CD run on main3 (13233..13266) before arming.
    for job_name in ("arm", "control-first", "first-instance-first"):
        job = jobs.get(job_name) or {}
        checkout = next((s for s in job.get("steps") or [] if str(s.get("uses", "")).startswith("actions/checkout")), {})
        sparse = str((checkout.get("with") or {}).get("sparse-checkout", ""))
        if sparse and ".github/delivery-lines.json" not in sparse:
            problems.append(f"`{job_name}`'s sparse checkout omits `.github/delivery-lines.json` — arm-promoted-set.py cannot read the delivery lines and refuses")
    cf = jobs.get("control-first")
    if cf is None:
        problems.append("`control-first` is missing — control is no longer deployed first")
    else:
        needs = cf.get("needs") or []
        needs = [needs] if isinstance(needs, str) else needs
        if "arm" in needs or "notify-platform-update" in needs:
            problems.append("`control-first` waits for the fleet's arming — control must be deployed FIRST")
        if "control-promote" not in needs:
            problems.append("`control-first` does not follow `control-promote` — it would tag an image that was never accepted")
        if "control-promote.result == 'success'" not in " ".join(str(cf.get("if", "")).split()):
            problems.append("`control-first`'s `if:` does not assert `needs.control-promote.result == 'success'`")
        # 7. ...and DELIVERS it: tagging memex-control rolls nothing. A step must sign the
        #    `control-announcement` body to the control plane's inbox, or control is handed a build
        #    nothing ever rolls it to (control sat on ci.9939 for 22 h, 2026-10-06).
        steps = cf.get("steps") or []
        hand = [st for st in steps if "arm-promoted-set.py control-announcement" in str(st.get("run", ""))]
        if not hand:
            problems.append("`control-first` tags memex-control but never hands the build to control's roll lane "
                            "(no step POSTs the `control-announcement` body) — control would never roll to it")
        elif not any("vars.CONTROL_WEBHOOK_URL" in json.dumps(st.get("env") or {})
                     and "secrets.CONTROL_WEBHOOK_SECRET" in json.dumps(st.get("env") or {}) for st in hand):
            problems.append("`control-first`'s handover is not signed to the control plane's inbox "
                            "(vars.CONTROL_WEBHOOK_URL + secrets.CONTROL_WEBHOOK_SECRET)")
        # 8. ...but ONLY a build of control's own major (policy `major-lines-run-separately`): the v4
        #    line announced 4.0.13212 to a control on 3.* and the approved roll stuck it (2026-11-14).
        #    A `control-line` step decides, and the handover is conditioned on its verdict.
        if not any("arm-promoted-set.py control-line" in str(st.get("run", "")) and st.get("id") == "control_line"
                   for st in steps):
            problems.append("`control-first` has no `control_line` step running `arm-promoted-set.py control-line` — "
                            "every line would announce its build to control whatever major control runs")
        if hand and not all("steps.control_line.outputs.line_announce == 'true'" in str(st.get("if", "")) for st in hand):
            problems.append("`control-first`'s handover is not conditioned on `steps.control_line.outputs.line_announce == 'true'` "
                            "— a build of another major would be announced to control")
        # 8b. ...and the MIGRATION its roll runs exists first. A control Roll runs
        #     `memex-migration:<imageTag>` before it moves the portal; `promote` (phase A) writes that tag
        #     only for a WHOLE set, which control-first does not wait for — so a run whose core-tests leg
        #     failed handed control 4.0.15726 / 4.0.15730 with no migration tag, and seven aks-ops runs
        #     sat out an ImagePullBackOff to `DeadlineExceeded` (2026-12-16, MeshWeaver.Plugins#6769).
        mig = [i for i, st in enumerate(steps)
               if '--tag "${{ env.ACR }}/memex-migration:$V_CONTROL"' in str(st.get("run", ""))
               and '"${{ env.REGISTRY }}/memex-migration:$V_CONTROL"' in str(st.get("run", ""))
               and 'memex-migration:$STAGING' in str(st.get("run", ""))]
        hand_at = [i for i, st in enumerate(steps) if st in hand]
        if not mig:
            problems.append("`control-first` hands control the build without tagging `memex-migration:$V_CONTROL` from this "
                            "run's accepted migration image — control's roll would run a migration tag that only a "
                            "WHOLE set's `promote` writes")
        else:
            if hand_at and min(mig) > min(hand_at):
                problems.append("`control-first` tags memex-migration AFTER the handover — control could roll before its migration exists")
            mst = steps[min(mig)]
            if ("steps.control_line.outputs.line_announce == 'true'" not in str(mst.get("if", ""))
                    or "steps.control_tags.outputs.announce == 'true'" not in str(mst.get("if", ""))):
                problems.append("`control-first`'s memex-migration tag is not written on every handover "
                                "(`announce == 'true' && line_announce == 'true'`) — a re-run would announce without it")
            if "migration-image" not in needs:
                problems.append("`control-first` does not need `migration-image` — it cannot name the migration version it tags")
            elif "needs.migration-image.result == 'success'" not in " ".join(str(cf.get("if", "")).split()):
                problems.append("`control-first`'s `if:` does not assert `needs.migration-image.result == 'success'` — under "
                                "`always()` it would consume the version of a migration leg that failed")
    # 9. 🚨 THE LINE'S FIRST INSTANCE (policy `line-first-instance`, MeshWeaver#8365): a line that
    #    declares its own first instance is handed each PROMOTED set by `first-instance-first` — on that
    #    instance's OWN repository, before arming — or `arm` waits on an instance nothing ever hands a
    #    build (an instance on the fleet's repository can only roll to what `arm` already armed).
    fi = jobs.get("first-instance-first")
    if fi is None:
        problems.append("`first-instance-first` is missing — a line's declared first instance is never handed its build, "
                        "so `arm` waits on it for ever")
    else:
        needs = fi.get("needs") or []
        needs = [needs] if isinstance(needs, str) else needs
        cond = " ".join(str(fi.get("if", "")).split())
        if "arm" in needs or "notify-platform-update" in needs:
            problems.append("`first-instance-first` waits for the fleet's arming — the first instance must run the set FIRST")
        if "promote" not in needs or "needs.promote.result == 'success'" not in cond:
            problems.append("`first-instance-first` does not follow a SUCCESSFUL `promote` — it would tag a set never promoted")
        if "needs.line.outputs.first_instance != ''" not in cond:
            problems.append("`first-instance-first` is not conditioned on the line DECLARING a first instance — it would "
                            "also hand control's line a second, competing handover")
        steps = fi.get("steps") or []
        hand = [st for st in steps if "arm-promoted-set.py control-announcement --deployment" in str(st.get("run", ""))]
        if not hand:
            problems.append("`first-instance-first` never hands the build to the first instance's record "
                            "(no `control-announcement --deployment` step)")
        else:
            if not all("vars.CONTROL_WEBHOOK_URL" in json.dumps(st.get("env") or {})
                       and "secrets.CONTROL_WEBHOOK_SECRET" in json.dumps(st.get("env") or {})
                       and "post-self-update-announcement.sh" in str(st.get("run", "")) for st in hand):
                problems.append("`first-instance-first`'s handover is not the ONE signed delivery "
                                "(post-self-update-announcement.sh with vars.CONTROL_WEBHOOK_URL + secrets.CONTROL_WEBHOOK_SECRET)")
            if not all("steps.first_line.outputs.line_announce == 'true'" in str(st.get("if", ""))
                       and "steps.first.outputs.follows == 'true'" in str(st.get("if", "")) for st in hand):
                problems.append("`first-instance-first`'s handover is not conditioned on the instance's line "
                                "(`first_line`) AND its record following the repository (`follows`)")
        if "memex-portal-ai:$STAGING" not in json.dumps(steps):
            problems.append("`first-instance-first` does not tag from the PROMOTED portal's staging image")
        # 10. 🚫 A line that DECLARES no first instance (policy `line-no-first-instance`): this job hands
        #     no instance anything and SAYS so by name, and nothing that reads a record or a registry runs.
        said = [st for st in steps if "env.FIRST == 'none'" in str(st.get("if", ""))
                and "arm-promoted-set.py first-instance" in str(st.get("run", ""))
                and "::notice" in str(st.get("run", "")) and "GITHUB_STEP_SUMMARY" in str(st.get("run", ""))]
        if not said:
            problems.append("`first-instance-first` has no step that SAYS, by name, that a line declaring no first "
                            "instance hands no instance anything (`if: env.FIRST == 'none'`, a notice + the summary)")
        for st in steps:
            if (str(st.get("uses", "")).startswith("actions/checkout") or "--self-test" in str(st.get("run", ""))
                    or st in said):
                continue
            if "env.FIRST != 'none'" not in str(st.get("if", "")):
                sid = st.get("id") or st.get("name") or "?"
                problems.append(f"`first-instance-first`'s `{sid}` step is not conditioned on `env.FIRST != 'none'` — "
                                "a line that declares no first instance would read a record, tag a repository or "
                                "announce a build (by declaration, never because an output happened to be empty)")
    if cf is not None and not any("post-self-update-announcement.sh" in str(st.get("run", ""))
                                  for st in cf.get("steps") or []):
        problems.append("`control-first` no longer delivers through post-self-update-announcement.sh — the two "
                        "handovers would disagree about what a 200 proves")
    for name in ("published-modules", "platform-ladder-compat"):
        job = jobs.get(name)
        if job is None:
            problems.append(f"`{name}` is missing — the ladder has no input / no verdict")
            continue
        cond = " ".join(str(job.get("if", "")).split())
        if not cond.startswith("always()"):
            continue
        consumed = {m for m in re.findall(r"needs\.([A-Za-z0-9_-]+)\.(?:outputs|result)", json.dumps(job.get("steps") or []))}
        consumed |= {m for m in re.findall(r"needs\.([A-Za-z0-9_-]+)\.outputs\.", json.dumps(job))}
        for dep in sorted(consumed):
            asserted_in_if = f"needs.{dep}.result == 'success'" in cond
            asserted_in_step = f"needs.{dep}.result" in json.dumps(job.get("steps") or [])
            if not (asserted_in_if or asserted_in_step):
                problems.append(f"{name} carries `always()` and consumes `needs.{dep}.*` without asserting it succeeded")
        needs = job.get("needs") or []
        needs = [needs] if isinstance(needs, str) else needs
        if "preflight" in needs and "needs.preflight.result == 'success'" not in cond:
            problems.append(f"{name} carries `always()` and needs `preflight`, but never asserts `needs.preflight.result == 'success'`")
    return problems


PAIR_TAG_WRITE = re.compile(r"-p\$\{?(?:PLUGINS|PLUGINS_SHORT|PLUGINS_SEL|PS)\b")


def pair_tag_problems(workflow_text: str) -> list[str]:
    """🚨 Policy `platform-module-deploy-separate`: the `<core7>-p<plugins7>` pair tag is RETIRED.

    `main-cd.yml` must not mint it (no `<sha>-p$PLUGINS…` in any executable line), must not ask the
    completeness probe about it (`check-image-set.sh` gets the core sha only), and `arm` must write
    the version tag FROM the build's staging tag — the immutable per-run identity that replaced the
    pair tag as the arming source. Readers stay tolerant of legacy pair tags; only WRITING is barred."""
    problems: list[str] = []
    for n, line in enumerate(workflow_text.splitlines(), 1):
        if line.lstrip().startswith("#"):
            continue
        # A trailing comment (whitespace, then `#`) is not code: a line that only NAMES the retired
        # tag in its comment must not trip the guard. A bare `#` stays code — `${VAR#prefix}` is a
        # shell expansion, and cutting there would hide a real write behind it (#6177 review).
        code = re.split(r"\s#", line, maxsplit=1)[0]
        if PAIR_TAG_WRITE.search(code):
            problems.append(f"main-cd.yml:{n} composes a `<core7>-p<plugins7>` pair tag — it is retired: {line.strip()[:120]}")
        if "check-image-set.sh" in code and re.search(r'check-image-set\.sh\s+"\$SHORT"\s+"\$', code):
            problems.append(f"main-cd.yml:{n} passes a second (plugins) argument to check-image-set.sh — the pair probe is retired")
    if "SRC_PORTAL_TAG=$STAGING_SEL" not in workflow_text:
        problems.append("`arm` does not arm FROM the selected record's staging tag (`SRC_PORTAL_TAG=$STAGING_SEL`)")
    return problems


def module_pack_permission_problems(workflow_text: str) -> list[str]:
    """OIDC is selected by the caller, so the called jobs must inherit its permission map."""
    import yaml

    doc = yaml.safe_load(workflow_text)
    problems = []
    if "permissions" in doc:
        problems.append("the called workflow declares permissions instead of inheriting its caller")
    for name in ("prepare", "build-workspace", "pack"):
        job = (doc.get("jobs") or {}).get(name) or {}
        if "permissions" in job:
            problems.append(
                f"{name} declares permissions instead of inheriting the caller's login mode"
            )
    return problems


def run_no_first_instance_cases(root, case) -> None:
    """🚫 Policy `line-no-first-instance`, EXECUTED: the declared absence ARMS on the platform evidence,
    an OMITTED `firstInstance` still HOLDS (control on another major), and a malformed declaration is
    REFUSED by cd-line.py — through the real scripts, the shipped declaration and fabricated ones."""
    import importlib.util

    def load(name: str):
        spec = importlib.util.spec_from_file_location(name.replace("-", "_"), root / ".github/scripts" / name)
        mod = importlib.util.module_from_spec(spec)  # type: ignore[arg-type]
        spec.loader.exec_module(mod)  # type: ignore[union-attr]
        return mod

    arm, cdl = load("arm-promoted-set.py"), load("cd-line.py")
    lines_file = root / ".github/delivery-lines.json"
    ci_file = root / ".github/control-instance.json"
    shipped = json.loads(lines_file.read_text())
    ci = arm.load_control_instance(ci_file)
    rec = {"run_number": 13500, "v_portal": "3.1.13500", "core_sha": "a" * 40, "key": "k"}

    # 1. the shipped 3.x line DECLARES none, and a green-ladder set ARMS, the sentence naming it
    first = arm.line_first_instance(cdl.by_branch(cdl.load(lines_file)).get("main3"), ci, "main3")
    ctl = {"commit": "", "healthy": False, "contains": {}, "name": "none", "line": "main3",
           "no_first_instance": arm.no_first_instance_sentence(first)}
    chosen, said = arm.select([rec], {13500: "success"}, ctl, armed_max=13400)
    case("no first instance: the shipped main3 declares `none` and its green-ladder set ARMS on platform evidence",
         first["none"] and chosen is rec and any("NO FIRST INSTANCE, DECLARED" in ln and "`main3`" in ln for ln in said),
         str(said))
    chosen, said = arm.select([rec], {13500: "failure"}, ctl, armed_max=13400)
    case("...and every other gate stays: a red ladder arms nothing", chosen is None, str(said))

    # 2. an OMITTED firstInstance is control — on a 4.* control the 3.x line is HELD, nothing armed
    omitted = arm.line_first_instance({"branch": "main3"}, ci, "main3")
    hold = arm.first_instance_hold(omitted, {"id": ci["deployment"], "content": {"updatePattern": "4.*"}}, 3)
    chosen, said = arm.select([rec], {13500: "success"}, {"commit": "b" * 40, "healthy": True,
                                                          "contains": {rec["core_sha"]: False}, "line_hold": hold}, 13400)
    case("omitted firstInstance: control on 4.* HOLDS line 3 by name and arms nothing (never the declared absence)",
         not omitted["none"] and chosen is None and (hold or "").startswith("LINE HAS NO FIRST INSTANCE"), str(said))

    with tempfile.TemporaryDirectory() as tmp:
        def write(mutate) -> Path:
            doc = json.loads(json.dumps(shipped))
            mutate(next(l for l in doc["lines"] if l["branch"] == "main3"))
            f = Path(tmp) / f"lines-{len(list(Path(tmp).iterdir()))}.json"
            f.write_text(json.dumps(doc))
            return f

        def run(*args: str) -> tuple[int, str]:
            res = subprocess.run([sys.executable, str(root / ".github/scripts/arm-promoted-set.py"), *args,
                                  "--control-instance", str(ci_file)],
                                 capture_output=True, text=True, cwd=tmp,
                                 env={**os.environ, "GH_TOKEN": "offline", "GITHUB_OUTPUT": "", "GITHUB_STEP_SUMMARY": ""})
            return res.returncode, res.stdout + res.stderr

        # the CLI the workflow calls, on the shipped declaration
        rc, out = run("first-instance", "--branch", "main3", "--delivery-lines", str(lines_file))
        row = json.loads(out.strip().splitlines()[-1]) if rc == 0 else {}
        case("cli first-instance: main3 → none=true, no record, and the sentence `first-instance-first` prints",
             rc == 0 and row.get("none") == "true" and row.get("record_path") == ""
             and "NO FIRST INSTANCE, DECLARED" in row.get("sentence", ""), out)
        # select refuses a record passed for a declared-none line BEFORE reading anything remote
        rec_file = Path(tmp) / "record.json"
        rec_file.write_text(json.dumps({"id": ci["deployment"], "content": {"updatePattern": "4.*"}}))
        rc, out = run("select", "--branch", "main3", "--major", "3", "--delivery-lines", str(lines_file),
                      "--control-record", str(rec_file))
        case("cli select: a record passed for a line that DECLARES none is REFUSED (two declarations of one fact)",
             rc == 1 and 'declares firstInstance "none"' in out, out)
        # ...and an OMITTED declaration with no record is refused, never read as "none"
        omitted_file = write(lambda l: [l.pop(k, None) for k in ("firstInstance", "noFirstInstanceReason",
                                                                  "firstInstanceImageRepository")])
        rc, out = run("select", "--branch", "main3", "--major", "3", "--delivery-lines", str(omitted_file))
        case("cli select: an OMITTED firstInstance without a record is REFUSED — omission never means `none`",
             rc == 1 and "select needs --control-record" in out, out)

        # 3. malformed declarations are REFUSED by cd-line.py (exit 2, by name) and so by the arm step
        for why, mutate in (
                ("`none` without a reason", lambda l: l.pop("noFirstInstanceReason")),
                ("`none` with a placeholder reason", lambda l: l.update(noFirstInstanceReason="n/a")),
                ("`none` beside an image repository", lambda l: l.update(firstInstanceImageRepository="memex-portal-ai-first3")),
                ("a reason without `none`", lambda l: l.update(firstInstance="memex",
                                                               firstInstanceImageRepository="memex-portal-ai-first3")),
                ("a mis-spelt `None`", lambda l: l.update(firstInstance="None"))):
            bad = write(mutate)
            code = cdl.main(["cd-line.py", "derive"], env={"CD_EVENT": "workflow_dispatch", "CD_REF_NAME": "main3",
                                                           "CD_DEFAULT_BRANCH": "main"}, declaration=bad)
            rc, out = run("first-instance", "--branch", "main3", "--delivery-lines", str(bad))
            case(f"malformed declaration ({why}): cd-line.py derive REFUSES it (exit 2) and the arm step cannot name a first instance",
                 code == 2 and rc == 1 and "cannot be named" in out, f"derive={code} first-instance={rc}: {out}")


def run_control_webhook_cases(root, case) -> None:
    """EXECUTE the preflight's control-webhook guard and prove the workflow still wires it."""
    import yaml

    script = root / ".github/scripts/check-control-webhook-url.py"
    declared = json.loads((root / ".github/control-instance.json").read_text())["url"].rstrip("/")
    good = declared + "/api/hooks/Hosting/PlatformBuilds"

    def check(declaration, url):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "control-instance.json"
            if declaration is not None:
                path.write_text(declaration)
            res = subprocess.run([sys.executable, str(script), str(path), url],
                                 capture_output=True, text=True)
            return res.returncode, res.stdout + res.stderr

    decl = json.dumps({"url": declared})
    rc, log = check(decl, good)
    case("the declared control inbox URL is accepted", rc == 0, f"rc={rc} log={log}")
    rc, log = check(decl, "https://memex.systemorph.com/api/hooks/Hosting/PlatformBuilds")
    case("the old/wrong portal is refused", rc == 1 and "different inbox" in log, f"rc={rc} log={log}")
    rc, log = check(decl, good + "/")
    case("a near-miss URL (trailing slash) is refused", rc == 1, f"rc={rc} log={log}")
    rc, log = check(json.dumps({"url": "http://control.example"}), good)
    case("a non-HTTPS declaration is refused", rc == 1 and "cannot read" in log, f"rc={rc} log={log}")
    rc, log = check(json.dumps({"deployment": "control"}), good)
    case("a declaration without a url is refused", rc == 1 and "cannot read" in log, f"rc={rc} log={log}")
    rc, log = check("{not json", good)
    case("a malformed declaration is refused", rc == 1 and "cannot read" in log, f"rc={rc} log={log}")
    rc, log = check(None, good)
    case("a missing declaration is refused", rc == 1 and "cannot read" in log, f"rc={rc} log={log}")
    # The declared base carries a PATH (the incoming gate's proxy target) — the join keeps it, and the
    # equality pins host AND path prefix: the bare host, another prefix, or the old host are refused.
    gate = json.dumps({"url": "https://gate.example/control"})
    rc, log = check(gate, "https://gate.example/control/api/hooks/Hosting/PlatformBuilds")
    case("a declared base WITH a path joins under it", rc == 0, f"rc={rc} log={log}")
    for wrong in ("https://gate.example/api/hooks/Hosting/PlatformBuilds",
                  "https://gate.example/other/api/hooks/Hosting/PlatformBuilds",
                  "https://control.example/api/hooks/Hosting/PlatformBuilds"):
        rc, log = check(gate, wrong)
        case(f"a webhook outside the declared base path is refused ({wrong})", rc == 1 and "different inbox" in log,
             f"rc={rc} log={log}")
    for bad in ("https://gate.example/control/../x", "https://gate.example//control", "https://u:p@gate.example/control",
                "https://gate.example:8443/control", "https://gate.example/control?x=1", "https://Gate.example/control",
                "https://gate.example/con%2Ftrol"):
        rc, log = check(json.dumps({"url": bad}), good)
        case(f"an unsafe declared base is refused ({bad})", rc == 1 and "cannot read" in log, f"rc={rc} log={log}")

    # Wiring: the preflight must still sparse-checkout both files and invoke the checker.
    wf = yaml.safe_load((root / WORKFLOW).read_text())
    pre = wf["jobs"].get("preflight", {})
    steps = pre.get("steps", [])
    checkout = next((st for st in steps if str(st.get("uses", "")).startswith("actions/checkout")), {})
    sparse = checkout.get("with", {}).get("sparse-checkout", "")
    run_text = "\n".join(str(st.get("run", "")) for st in steps)
    case("preflight sparse-checks-out the declaration and the checker",
         ".github/control-instance.json" in sparse and ".github/scripts/check-control-webhook-url.py" in sparse,
         f"sparse-checkout={sparse!r}")
    case("preflight invokes the checker against the declaration and CONTROL_WEBHOOK_URL",
         re.search(r'check-control-webhook-url\.py\s*\\?\s*\.github/control-instance\.json\s+"\$CONTROL_WEBHOOK_URL"', run_text) is not None,
         "the preflight run script no longer calls the checker")


# ── release.yml: the legacy line pointers move FORWARD only (#7407) ────────────────────────────────
# A release of a retired-notation set (`3.0.0-ci.<run>`) still moves `3-latest`/`3.0-latest`/
# `3.0.0-latest`. Such a set is older than every SemVer set CD has armed, so before #7407 a release
# moved `3-latest` BACKWARDS. Step `pointers` now clears only the pointers whose line holds no newer
# set; the retag steps read its output alone. EXECUTED here against a stub `az` listing.
RELEASE_WORKFLOW = ".github/workflows/release.yml"
RELEASE_POINTERS_STEP_ID = "pointers"
RP_SET = "3.0.0-ci.9000"


def run_release_pointer_step(root: Path, body: str, ci_version: str, portal_tags: list[str] | None,
                             platform_version: str | None = None) -> tuple[int, str, str]:
    """Run release.yml's `pointers` step in a scratch tree; returns (rc, pointers output, log).
    `portal_tags=None` makes the stub listing FAIL."""
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        scripts = tmp / "tree" / ".github" / "scripts"
        scripts.mkdir(parents=True)
        (scripts / "az_read.py").write_text((root / ".github/scripts/az_read.py").read_text())
        (scripts / "platform-version.py").write_text(
            platform_version if platform_version is not None
            else (root / ".github/scripts/platform-version.py").read_text())
        binp = tmp / "bin"
        binp.mkdir()
        (binp / "az").write_text(AZ_STUB)
        (binp / "az").chmod(0o755)
        out, summary = tmp / "out", tmp / "summary"
        out.touch(); summary.touch()
        e = dict(os.environ)
        for knob in ("AZ_FAIL", "AZ_TAGS_FAIL", "AZ_TAGS"):
            e.pop(knob, None)
        e.update({"PATH": f"{binp}:{e['PATH']}", "GITHUB_OUTPUT": str(out), "GITHUB_STEP_SUMMARY": str(summary),
                  "CI_VERSION": ci_version, "AZ_TAGS": "memex-portal-ai=" + ",".join(portal_tags or [])})
        if portal_tags is None:
            e["AZ_TAGS_FAIL"] = "memex-portal-ai"
        p = subprocess.run(["bash", "-c", body], env=e, cwd=tmp / "tree", capture_output=True, text=True)
        outputs = dict(l.split("=", 1) for l in out.read_text().splitlines() if "=" in l)
        return p.returncode, outputs.get("pointers", "<unset>"), p.stdout + p.stderr + summary.read_text()


def run_release_pointer_cases(root, case) -> None:
    try:
        body = workflow_yaml.step_run(root / RELEASE_WORKFLOW, RELEASE_POINTERS_STEP_ID, job_name="release")
    except workflow_yaml.WorkflowYamlError as e:
        die(str(e))
    if "forward-pointers" not in body or "show-tags" not in body:
        die(f"release.yml step `{RELEASE_POINTERS_STEP_ID}` no longer filters by the registry listing — "
            "these cases would pass vacuously")

    # 1 ── the newest set of every line moves all three pointers (the old behaviour, still right).
    rc, ptrs, log = run_release_pointer_step(root, body, RP_SET, ["3.0.0-ci.8999", RP_SET, "3-latest", "main"])
    case("release: the newest retired-notation set moves `3-latest 3.0-latest 3.0.0-latest`",
         rc == 0 and ptrs.split() == ["3-latest", "3.0-latest", "3.0.0-latest"], f"rc={rc} pointers={ptrs!r} {log}")

    # 2 ── THE #7407 CASE: a SemVer 3.1 set is armed — `3-latest` must stay on it.
    rc, ptrs, log = run_release_pointer_step(root, body, RP_SET, ["3.1.10400", RP_SET, "3-latest"])
    case("release: a newer 3.1 set holds `3-latest` back; `3.0-latest`/`3.0.0-latest` still move",
         rc == 0 and ptrs.split() == ["3.0-latest", "3.0.0-latest"] and "3-latest" in log and "newer set" in log,
         f"rc={rc} pointers={ptrs!r} {log}")

    # 3 ── a newer set on the same patch line holds every pointer back.
    rc, ptrs, log = run_release_pointer_step(root, body, RP_SET, ["3.0.0-ci.9001", RP_SET])
    case("release: a newer set on the same line holds every pointer back", rc == 0 and ptrs == "",
         f"rc={rc} pointers={ptrs!r} {log}")

    # 4 ── a SemVer set moves nothing here (CD's arm owns its pointers) and reads no registry.
    rc, ptrs, log = run_release_pointer_step(root, body, "3.1.10400", None)
    case("release: a SemVer set moves no pointer and does not even read the listing", rc == 0 and ptrs == "",
         f"rc={rc} pointers={ptrs!r} {log}")

    # 5 ── FAIL CLOSED: an unreadable listing, or one missing the set's own tag, stops the release.
    rc, ptrs, log = run_release_pointer_step(root, body, RP_SET, None)
    case("release: an unreadable tag listing fails the step (no pointer moves on no evidence)",
         rc != 0 and ptrs == "<unset>", f"rc={rc} pointers={ptrs!r} {log}")
    rc, ptrs, log = run_release_pointer_step(root, body, RP_SET, ["3.0.0-ci.8999"])
    case("release: a listing that does not carry the set's own tag fails the step",
         rc != 0 and ptrs == "<unset>", f"rc={rc} pointers={ptrs!r} {log}")

    # 6 ── the retag steps read ONLY the cleared pointers — no private derivation of their own.
    rel = (root / RELEASE_WORKFLOW).read_text()
    case("release: no retag step derives line pointers itself (line_tags is gone; both read $POINTERS)",
         "line_tags" not in rel and rel.count("for t in $POINTERS") == 2, "a retag step still spells its own pointers")

    # 7 ── MUTATION CONTROL: the step without the forward filter moves `3-latest` backwards — and case 2 sees it.
    mutated = body.replace("platform-version.py forward-pointers", "platform-version.py line-pointers", 1)
    rc, ptrs, log = run_release_pointer_step(root, mutated, RP_SET, ["3.1.10400", RP_SET])
    case("control: a step without the never-backwards filter moves `3-latest` past a newer set (the #7407 defect)",
         mutated != body and rc == 0 and "3-latest" in ptrs.split(), f"rc={rc} pointers={ptrs!r}")


# ── The armed set of a QUIET line, behind another line's output (#10419) ─────────────────────────
# main-cd run 52449923127: line 3's set was armed on 12-26; three days of line 4 later it was no longer
# among the newest 300 manifests, so `arm` read "no set of major 3 has been armed yet", armed the same
# set again and died in Phase D, whose newest 200 tags did not hold it either. notify then fed jq the
# notice printed in front of the JSON. The real steps are EXECUTED here on such a registry.
QUIET_SET = "3.1.17038"
QUIET_ARMED = [QUIET_SET, "staging-c18214d-51933202073", "3-latest", "3.1-latest", f"arm-complete-{QUIET_SET}"]


def quiet_line_registry(builds: int = 200, quiet: bool = True) -> list[dict]:
    """memex-portal-ai newest first: `builds` sets of line 4 (each with its untagged children), then line 3's."""
    rows: list[dict] = []
    for n in range(builds, 0, -1):
        rows += [{"digest": f"sha256:4{n:05d}{c}", "tags": None} for c in range(3)]
        rows.append({"digest": f"sha256:4{n:05d}", "tags": [f"4.0.{17038 + n}", f"staging-{n:07x}-{n}"]})
    return rows + ([{"digest": "sha256:3", "tags": QUIET_ARMED}] if quiet else [])


def run_armed_set_reader(root: Path, step_id: str, job: str, rows: list[dict]) -> tuple[int, dict[str, str], str]:
    body = workflow_yaml.step_run(root / WORKFLOW, step_id, job_name=job, expressions={})
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        shutil.copytree(root / ".github", tmp / "tree/.github", ignore=shutil.ignore_patterns("__pycache__"))
        (tmp / "bin").mkdir()
        (tmp / "bin/az").write_text(AZ_STUB)
        (tmp / "bin/az").chmod(0o755)
        (tmp / "rows.json").write_text(json.dumps(rows))
        (tmp / "out").touch()
        e = dict(os.environ)
        for knob in ("AZ_FAIL", "AZ_TAGS_FAIL"):
            e.pop(knob, None)
        e.update({"PATH": f"{tmp / 'bin'}:{e['PATH']}", "AZ_FIXTURE": str(tmp / "rows.json"), "RUNNER_TEMP": str(tmp),
                  "GITHUB_OUTPUT": str(tmp / "out"), "MAJOR": "3", "DELIVERY_LINE": "main3", "V_SELF": QUIET_SET})
        p = subprocess.run(["bash", "-c", body], env=e, cwd=tmp / "tree", capture_output=True, text=True)
        outputs = dict(line.split("=", 1) for line in (tmp / "out").read_text().splitlines() if "=" in line)
        return p.returncode, outputs, p.stdout + p.stderr


def run_quiet_line_cases(root, case) -> None:
    rows = quiet_line_registry()
    rc, out, log = run_armed_set_reader(root, "armed", "arm", rows)
    case("arm finds a quiet line's armed set behind 200 newer sets of another line (never a cold start)",
         rc == 0 and out.get("version") == QUIET_SET and out.get("complete") == "true" and out.get("cold_start") == "false",
         f"rc={rc} out={out} log={log[-600:]}")
    rc, out, log = run_armed_set_reader(root, "current", "notify-platform-update", rows)
    case("notify reads that set as still the newest of its line", rc == 0 and out.get("superseded") == "false",
         f"rc={rc} out={out} log={log[-600:]}")

    never = quiet_line_registry(quiet=False)
    rc, out, log = run_armed_set_reader(root, "armed", "arm", never)
    case("control: a major that really was never armed is still a cold start",
         rc == 0 and out.get("cold_start") == "true" and out.get("max") == "0", f"rc={rc} out={out} log={log[-600:]}")
    rc, out, log = run_armed_set_reader(root, "current", "notify-platform-update", never)
    case("notify without an armed set of its line refuses and SAYS so (no jq parse error, nothing announced)",
         rc != 0 and "superseded" not in out and "refusing to announce" in log and "parse error" not in log,
         f"rc={rc} out={out} log={log[-600:]}")
    rc, out, log = run_armed_set_reader(root, "armed", "arm", [{"digest": "sha256:0", "tags": ["main"]}])
    case("control: a registry without any armed set is still refused", rc != 0 and not out, f"rc={rc} out={out} log={log[-600:]}")

    body = line_pointer_step(root)
    newer_other = [f"4.0.{20000 + n}" for n in range(300)]
    rc, log, docker, _ = run_line_pointer_step(root, body, newer_other + [LP_VERSION])
    case("Phase D sees its own set behind 300 newer tags of another line and moves its pointers",
         rc == 0 and any("/memex-portal-ai:3-latest" in c for c in docker), f"rc={rc} docker={docker} log={log[-600:]}")
    rc, log, docker, _ = run_line_pointer_step(root, body, newer_other + ["3.1.10401", LP_VERSION])
    case("...and a newer set of its OWN line there still holds them back", rc == 0 and not docker and "newer set" in log,
         f"rc={rc} docker={docker} log={log[-600:]}")
    rc, log, docker, mirror = run_line_pointer_step(root, body, newer_other)
    case("...and a listing without its own set still moves nothing", rc != 0 and not docker and not mirror,
         f"rc={rc} docker={docker} log={log[-600:]}")

    joined = (root / WORKFLOW).read_text().replace("\\\n", " ")
    listings = [line.strip()[:200] for line in joined.splitlines()
                if re.search(r"(?:-n|--name|--repository) memex-portal-ai ", line) and "portal-manifests.json" in line]
    case("every listing the armed set is read from is of all tags (promote, arm, notify)",
         len(listings) == 3 and all("show-tags" in line and "--detail" in line and "--top" not in line for line in listings),
         str(listings))


# ── The compatibility baseline of a quiet line ───────────────────────────────────────────────────
# The baseline was looked up among the newest 100 manifests of mw-plugin-test. A day of another line's
# builds hides line 3's label there, and the next 3.x set was published unjudged (main-cd run
# 51880660789). Both gate steps are EXECUTED here, in their order, on such a registry.
def run_baseline(root: Path, rows: list[dict], az_fail: bool = False) -> tuple[int, dict[str, str], str]:
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        shutil.copytree(root / ".github", tmp / "tree/.github", ignore=shutil.ignore_patterns("__pycache__"))
        (tmp / "bin").mkdir()
        for name, text in (("az", AZ_STUB), ("gh", GH_STUB)):
            (tmp / "bin" / name).write_text(text)
            (tmp / "bin" / name).chmod(0o755)
        (tmp / "rows.json").write_text(json.dumps(rows))
        e = {k: v for k, v in os.environ.items() if k not in ("AZ_FAIL", "AZ_TAGS_FAIL", "GH_TOKEN", "GITHUB_TOKEN")}
        e.update({"PATH": f"{tmp / 'bin'}:{e['PATH']}", "AZ_FIXTURE": str(tmp / "rows.json"), "RUNNER_TEMP": str(tmp),
                  "GH_CALLS": str(tmp / "gh"), "GITHUB_REPOSITORY": "o/r", "GITHUB_STEP_SUMMARY": str(tmp / "summary"),
                  "SHA": "c18214d" + "0" * 33, "TIP": "c18214d" + "0" * 33, "MAJOR": "3", "LABEL": "main3"})
        if az_fail:
            e["AZ_FAIL"] = "1"
        log = ""
        for step in ("relevance", "baseline"):
            out = tmp / f"out-{step}"
            out.touch()
            p = subprocess.run(["bash", "-c", workflow_yaml.step_run(root / WORKFLOW, step, job_name="gate", expressions={})],
                               env={**e, "GITHUB_OUTPUT": str(out)}, cwd=tmp / "tree", capture_output=True, text=True)
            log += p.stdout + p.stderr
        return p.returncode, dict(x.split("=", 1) for x in out.read_text().splitlines() if "=" in x), log


def run_baseline_cases(root, case) -> None:
    import yaml

    steps = yaml.safe_load((root / WORKFLOW).read_text())["jobs"]["gate"]["steps"]
    pair = [(s["id"], s.get("if")) for s in steps if s.get("id") in ("relevance", "baseline")]
    case("the listing is written before the baseline is read, by steps of one job that always run",
         pair == [("relevance", None), ("baseline", None)], str(pair))
    others = quiet_line_registry(quiet=False)
    line3 = {"digest": "sha256:3", "tags": [QUIET_SET, "c18214d", "staging-c18214d-51933202073", "3-latest"]}
    rc, out, log = run_baseline(root, others + [{**line3, "tags": line3["tags"] + ["main3"]}])
    case("a quiet line's baseline is found behind 200 newer sets of another line",
         rc == 0 and out == {"digest": "sha256:3", "version": QUIET_SET, "run_number": "17038"}, f"rc={rc} out={out} log={log[-600:]}")
    rc, out, log = run_baseline(root, others + [line3])
    case("control: a line whose label is on no set has NO baseline, and says so (never judged against another)",
         rc == 0 and "digest" not in out and "carries the main3 tag" in out.get("reason", "") and "::warning::" in log,
         f"rc={rc} out={out} log={log[-600:]}")
    rc, out, log = run_baseline(root, others + [line3], az_fail=True)
    case("control: tags that could not be listed are NO baseline either, for that reason",
         rc == 0 and "digest" not in out and "relevance step" in out.get("reason", "") and "::warning::" in log,
         f"rc={rc} out={out} log={log[-600:]}")


def main() -> int:
    root = Path(os.environ.get("GITHUB_WORKSPACE", ".")).resolve()
    try:
        import jmespath  # noqa: F401
        import yaml  # noqa: F401
    except ImportError as exc:
        die(f"this harness cannot run — {exc}. pip install jmespath pyyaml.")
    # The verdict cases run the step's OWN `--jq` filter through real jq. Without it every one of
    # them would fail on the stub's exit 127 rather than on the logic — say so plainly instead.
    if subprocess.run(["bash", "-c", "command -v jq"], capture_output=True).returncode != 0:
        die("this harness cannot run — `jq` is not on PATH, and the verdict cases execute the "
            "step's real --jq filter over a workflow_runs fixture. Install jq.")

    body = extract_step(root, STEP_ID)
    # A stub is only evidence about the seam it stubs. Since MeshWeaver#4539 this step no longer
    # READS the registry — `gate.bake_version` does, and this step CHOOSES between the minted
    # version and that recovered one, refusing rather than inventing. If it stopped reading the
    # recovered value, every case below would pass while testing nothing.
    if "RECOVERED" not in body:
        die(
            f"step `{STEP_ID}` no longer reads `RECOVERED` (gate's resolved release version) — the "
            "seam these cases drive is gone, so they would pass vacuously. Either the read moved "
            "back into this step (re-point BAKE_VERSION_STEP_ID) or the wiring broke."
        )

    os.environ["AZ_READ_WAIT"] = "0"        # a refused read is asked again at once here
    # A bare `az acr` listing has no bound: one connection the registry does not answer held two
    # deliveries for minutes (#10283, #10285). Every listing goes through the one bounded reader.
    unbounded = [line.strip() for line in (root / WORKFLOW).read_text().splitlines()
                 if re.search(r"(?<![\w`])az acr (repository|manifest) (show|list)", line)
                 and not line.lstrip().startswith("#")]

    # A listing of EVERY manifest takes about as long as the bound allows (#10307): it needs `--top`.
    joined = (root / WORKFLOW).read_text().replace("\\\n", " ")
    endless = [line.strip()[:160] for line in joined.splitlines()
               if "az_read.py acr manifest list-metadata" in line and "--top" not in line]

    failures: list[str] = []

    def case(name: str, ok: bool, detail: str = ""):
        print(f"  {'PASS' if ok else 'FAIL'}  {name}")
        if not ok:
            print(f"        {detail}")
            failures.append(name)

    case("every registry listing of the workflow is bounded (az_read.py)", not unbounded, str(unbounded))
    case("no step lists every manifest of a repository", not endless, str(endless))
    workflow_text = (root / WORKFLOW).read_text()
    # The URL behavior is executed by run_control_webhook_cases below. These mutation cases
    # prove that dropping its production wiring or changing the reporter's host goes red.
    def webhook_wiring_problems(source: str) -> list[str]:
        doc = yaml.safe_load(source)
        steps = (doc.get("jobs") or {}).get("preflight", {}).get("steps") or []
        checkout = next((s for s in steps if str(s.get("uses", "")).startswith("actions/checkout")), {})
        sparse = str((checkout.get("with") or {}).get("sparse-checkout", ""))
        actions = [s for s in steps if "check-control-webhook-url.py" in str(s.get("run", ""))]
        problems = []
        for path in (".github/control-instance.json", ".github/scripts/check-control-webhook-url.py"):
            if path not in sparse:
                problems.append(f"preflight sparse checkout omits {path}")
        if len(actions) != 1 or "CONTROL_WEBHOOK_URL" not in str(actions[0].get("run", "")) \
                or "vars.CONTROL_WEBHOOK_URL" not in str((actions[0].get("env") or {}).get("CONTROL_WEBHOOK_URL", "")):
            problems.append("preflight does not invoke the checker with vars.CONTROL_WEBHOOK_URL")
        return problems

    case("preflight wires the control webhook checker", not webhook_wiring_problems(workflow_text),
         "; ".join(webhook_wiring_problems(workflow_text)))
    no_check = workflow_text.replace("python3 .github/scripts/check-control-webhook-url.py", "true", 1)
    case("the wiring guard detects a removed checker",
         no_check != workflow_text and bool(webhook_wiring_problems(no_check)))
    no_checker_file = workflow_text.replace("            .github/scripts/check-control-webhook-url.py\n", "", 1)
    case("the wiring guard detects a missing checker file",
         no_checker_file != workflow_text and bool(webhook_wiring_problems(no_checker_file)))
    reporter = root / ".github/workflows/node-repo-ci-failure.yml"
    reporter_text = reporter.read_text()

    def reporter_host_matches(source: str) -> bool:
        doc = yaml.safe_load(source)
        inputs = (doc.get("on") or doc.get(True))["workflow_call"]["inputs"]
        declared = urlsplit(json.loads((root / ".github/control-instance.json").read_text())["url"].rstrip("/"))
        # host + the base's path prefix (the gate's proxy target): ci-failure-ledger.py --expected-host
        return inputs["control-webhook-host"]["default"] == f"{declared.hostname}{declared.path}"

    case("the CI failure reporter accepts the declared control host", reporter_host_matches(reporter_text))
    old_host = reporter_text.replace("default: hooks.meshweaver.cloud/control", "default: control.systemorph.com", 1)
    case("the reporter guard detects its former host default",
         old_host != reporter_text and not reporter_host_matches(old_host))
    # 🚨 Policy `platform-module-deploy-separate`: the platform deploy packs, bakes and seals no
    # module, reads no Plugins verdict, and deploys control first. Each detector has a mutation
    # control that re-introduces one coupling and must be caught — a guard that cannot fail is not one.
    sep = separation_problems(workflow_text)
    case("the platform deploy is separate from module deploy, and deploys control first",
         not sep, "; ".join(sep))
    back_pack = workflow_text.replace(
        "  published-modules:\n",
        "  plugins-modules:\n    uses: ./.github/workflows/node-repo-module-pack.yml\n"
        "    needs: [gate]\n    if: needs.gate.outputs.publish == 'true'\n\n  published-modules:\n", 1)
    case("...and the guard catches a module lane back inside the platform deploy",
         any("node-repo-module-pack.yml" in p for p in separation_problems(back_pack)),
         "the mutation passed with core CD packing a Plugins module again")
    back_verdict = workflow_text.replace(
        "          GH_TOKEN: ${{ github.token }}\n          ARMED_MAX:",
        "          GH_TOKEN: ${{ github.token }}\n          PLUGINS_TOKEN: ${{ steps.token.outputs.token }}\n          ARMED_MAX:", 1)
    case("...and the guard catches the arm reading a MeshWeaver.Plugins verdict again",
         back_verdict != workflow_text and any("PLUGINS_TOKEN" in p for p in separation_problems(back_verdict)),
         "the mutation passed (or could not apply) with a Plugins credential on the arm")
    no_ladder = workflow_text.replace(
        "    needs: [preflight, line, gate, promote, platform-ladder-compat]",
        "    needs: [preflight, line, gate, promote]", 1)
    case("...and the guard catches the arm losing the ladder half of its verdict",
         no_ladder != workflow_text and any("platform-ladder-compat" in p for p in separation_problems(no_ladder)),
         "the mutation passed (or could not apply) with an arm that no longer waits for the ladder")
    no_decl = workflow_text.replace(
        "          sparse-checkout: |\n            .github/scripts\n            .github/control-instance.json\n"
        "            .github/delivery-lines.json\n"
        "            .github/acr-retention/instances.json\n"
        "          sparse-checkout-cone-mode: false\n      - name: \"The selection can say no (self-test)\"",
        "          sparse-checkout: |\n            .github/scripts\n            .github/delivery-lines.json\n"
        "            .github/acr-retention/instances.json\n"
        "          sparse-checkout-cone-mode: false\n      - name: \"The selection can say no (self-test)\"", 1)
    case("...and the guard catches the arm checking out no control declaration",
         no_decl != workflow_text and any("control-instance.json" in p for p in separation_problems(no_decl)),
         "the mutation passed (or could not apply) with an arm that cannot read which instance is control")
    for step_name, job_name in (("The selection can say no (self-test)", "arm"), ("The decision can say no (self-test)", "control-first")):
        no_lines = workflow_text.replace(
            "            .github/control-instance.json\n            .github/delivery-lines.json\n"
            "            .github/acr-retention/instances.json\n"
            f"          sparse-checkout-cone-mode: false\n      - name: \"{step_name}\"",
            "            .github/control-instance.json\n"
            "            .github/acr-retention/instances.json\n"
            f"          sparse-checkout-cone-mode: false\n      - name: \"{step_name}\"", 1)
        case(f"...and the guard catches `{job_name}` checking out no delivery lines",
             no_lines != workflow_text and any(f"`{job_name}`'s sparse checkout omits `.github/delivery-lines.json`" in p for p in separation_problems(no_lines)),
             f"the mutation passed (or could not apply) with a `{job_name}` whose self-test cannot read delivery-lines.json")
    no_record = workflow_text.replace('          record=(--control-record "$RUNNER_TEMP/control-record.json")\n', "", 1)
    case("...and the guard catches an arm whose `select` reads no control record (MeshWeaver#8279)",
         no_record != workflow_text and any("without --control-record" in p for p in separation_problems(no_record)),
         "the mutation passed (or could not apply) with a `select` that cannot tell a declared hold from a frozen control")
    alarm = (root / ".github/workflows/control-always-latest.yml").read_text()
    alarm_checkout = alarm.split("\n  platform:", 1)[-1].split("steps:", 1)[-1].split("- name:", 1)[0]
    case("the control-always-latest alarm checks out the control declaration it reads",
         ".github/control-instance.json" in alarm_checkout,
         "control-always-latest.yml's checkout omits .github/control-instance.json — every tick would refuse")
    # MeshWeaver#8197: control-lag derives control's LINE from its record and the declared lines.
    case("the control-always-latest alarm checks out the declared delivery lines it derives control's line from",
         ".github/delivery-lines.json" in alarm_checkout,
         "control-always-latest.yml's checkout omits .github/delivery-lines.json — control-lag would refuse")
    case("the control-always-latest alarm reads control per LINE (--control-record), never `main` by default",
         re.search(r"arm-promoted-set\.py control-lag[^\n]*--control-record", alarm) is not None,
         "control-always-latest.yml runs control-lag without --control-record")
    # MeshWeaver#8784: a failed `Deploy control first` is re-run by the alarm, past a lag red (always()),
    # with the token scope that a job re-run needs.
    case("the control-always-latest alarm re-runs a failed control hand-over (always(), actions: write)",
         re.search(r"if: always\(\)[^\n]*\n(?:[^\n]*\n){0,3}[^\n]*arm-promoted-set\.py control-first-catchup --control-record",
                   alarm) is not None and re.search(r"^\s*actions: write", alarm, re.M) is not None,
         "control-always-latest.yml no longer re-runs a failed control-first, or lost `actions: write`")
    # 🚨 The one-producer gate in `portal-image` READS the published module set out of this workflow
    # (check-platform-reference-set.sh). #6143 removed the job it read and CD published nothing for
    # ~30 runs — so the reader is executed here against the real workflow, and against a mutation.
    def reference_set_reader(text: str) -> tuple[int, str]:
        with tempfile.TemporaryDirectory() as tmp:
            wf = Path(tmp) / "main-cd.yml"
            wf.write_text(text)
            script = (root / ".github/scripts/check-platform-reference-set.sh").read_text()
            reader = script[script.index("composed=\"$(python3 - \"$workflow\" <<'PY'"):script.index("\nPY\n)\"") + 4]
            reader = reader.replace("composed=\"$(python3 - \"$workflow\" <<'PY'", "python3 - \"$1\" <<'PY'")
            proc = subprocess.run(["bash", "-c", reader, "reader", str(wf)], capture_output=True, text=True)
            return proc.returncode, proc.stdout + proc.stderr
    rc, out = reference_set_reader(workflow_text)
    case("the portal-image one-producer gate can read the published module set out of main-cd.yml",
         rc == 0 and "MeshWeaver.AI" in out and len(out.split()) >= 4, f"rc={rc} out={out}")
    no_set = workflow_text.replace("      PUBLISHED_MODULES: >-\n", "      PUBLISHED_MODULES_GONE: >-\n", 1)
    rc, out = reference_set_reader(no_set)
    case("...and a workflow without that declaration makes the reader RED (never an empty pass)",
         no_set != workflow_text and rc != 0 and "PUBLISHED_MODULES" in out, f"rc={rc} out={out}")
    module_gates_arm = workflow_text.replace(
        "    needs: [preflight, line, gate, promote, platform-ladder-compat]",
        "    needs: [preflight, line, gate, promote, platform-ladder-compat, published-modules]", 1)
    case("...and the guard catches a module job gating the platform arm",
         any("published-modules" in p and "arm" in p for p in separation_problems(module_gates_arm)),
         "the mutation passed with a module job in the arm's needs")
    control_last = workflow_text.replace(
        "    needs: [preflight, gate, control-image, migration-image, control-promote]",
        "    needs: [preflight, gate, control-image, migration-image, control-promote, arm]", 1)
    case("...and the guard catches control waiting for the fleet's arming (control LAST again)",
         control_last != workflow_text and any("FIRST" in p for p in separation_problems(control_last)),
         "the mutation passed (or could not apply) with control-first needing arm")
    undelivered = workflow_text.replace("arm-promoted-set.py control-announcement", "arm-promoted-set.py control-REMOVED", 1)
    case("...and the guard catches control-first TAGGING control without handing it the build (the 2026-10-06 outage)",
         undelivered != workflow_text and any("never hands the build" in p for p in separation_problems(undelivered)),
         "the mutation passed (or could not apply) with no handover step in control-first")
    # The HANDOVER's own `if:` (the memex-migration tag above it carries the same condition).
    handover_if = ("- name: \"Hand the build to control's roll lane (signed self-update-available)\"\n"
                   "        if: steps.control_tags.outputs.announce == 'true' && steps.control_line.outputs.line_announce == 'true'")
    cross_line = workflow_text.replace(
        handover_if,
        "- name: \"Hand the build to control's roll lane (signed self-update-available)\"\n"
        "        if: steps.control_tags.outputs.announce == 'true'", 1)
    case("...and the guard catches a handover NOT conditioned on control's line (the 2026-11-14 v4-to-v3 announcement)",
         cross_line != workflow_text and any("line_announce" in p for p in separation_problems(cross_line)),
         "the mutation passed (or could not apply) with an unconditioned handover")
    # MeshWeaver.Plugins#6769: control was handed 4.0.15726 / 4.0.15730 whose memex-migration tag never existed.
    no_migration = workflow_text.replace('"${{ env.ACR }}/memex-migration:$V_CONTROL"', '"${{ env.ACR }}/memex-migration:REMOVED"', 1) \
        .replace('"${{ env.REGISTRY }}/memex-migration:$V_CONTROL"', '"${{ env.REGISTRY }}/memex-migration:REMOVED"', 1)
    case("...and the guard catches control handed a build whose memex-migration tag nobody wrote (2026-12-16, Plugins#6769)",
         no_migration != workflow_text and any("without tagging `memex-migration:$V_CONTROL`" in p for p in separation_problems(no_migration)),
         "the mutation passed (or could not apply) with no migration tag in control-first")
    migration_need = workflow_text.replace(
        "    needs: [preflight, gate, control-image, migration-image, control-promote]",
        "    needs: [preflight, gate, control-image, control-promote]", 1)
    case("...and the guard catches control-first that cannot name the migration version (no `migration-image` need)",
         migration_need != workflow_text and any("does not need `migration-image`" in p for p in separation_problems(migration_need)),
         "the mutation passed (or could not apply) with migration-image dropped from control-first's needs")
    mig_result = workflow_text.replace(" && needs.migration-image.result == 'success'", "", 1)
    case("...and the guard catches control-first consuming migration-image's version without asserting its result",
         mig_result != workflow_text and any("needs.migration-image.result == 'success'" in p for p in separation_problems(mig_result)),
         "the mutation passed (or could not apply) with no migration-image result term")
    mig_name = '- name: "Tag memex-migration:<version> — the migration control\'s roll runs (accepted with the control image)"'
    mig_unconditioned = workflow_text.replace(
        mig_name + "\n        if: steps.control_tags.outputs.announce == 'true' && steps.control_line.outputs.line_announce == 'true'",
        mig_name + "\n        if: steps.control_tags.outputs.action == 'tag'", 1)
    case("...and the guard catches a migration tag written only on a FIRST tag (a re-run would announce without it)",
         mig_unconditioned != workflow_text and any("not written on every handover" in p for p in separation_problems(mig_unconditioned)),
         "the mutation passed (or could not apply) with the migration tag conditioned on action == 'tag'")
    no_line_step = workflow_text.replace("arm-promoted-set.py control-line", "arm-promoted-set.py control-REMOVED", 1)
    case("...and the guard catches control-first with no control_line decision at all",
         no_line_step != workflow_text and any("no `control_line` step" in p for p in separation_problems(no_line_step)),
         "the mutation passed (or could not apply) with no control-line step")
    # MeshWeaver#8365 (policy `line-first-instance`): every detector on `first-instance-first` must fail.
    fi_gone = workflow_text.replace("  first-instance-first:\n", "  first-instance-REMOVED:\n", 1)
    case("...and the guard catches a workflow with no `first-instance-first` (a declared first instance never handed a build)",
         fi_gone != workflow_text and any("`first-instance-first` is missing" in p for p in separation_problems(fi_gone)),
         "the mutation passed (or could not apply)")
    fi_after_arm = workflow_text.replace("    needs: [preflight, line, gate, portal-image, promote]\n",
                                         "    needs: [preflight, line, gate, portal-image, promote, arm]\n", 1)
    case("...and the guard catches the first instance waiting for the fleet's arming (the #8365 circular wait)",
         fi_after_arm != workflow_text and any("first instance must run the set FIRST" in p for p in separation_problems(fi_after_arm)),
         "the mutation passed (or could not apply)")
    fi_every_line = workflow_text.replace(" && needs.line.outputs.first_instance != ''", "", 1)
    case("...and the guard catches `first-instance-first` running on a line that declares none (control's)",
         fi_every_line != workflow_text and any("DECLARING a first instance" in p for p in separation_problems(fi_every_line)),
         "the mutation passed (or could not apply)")
    fi_unconditioned = workflow_text.replace(
        "steps.tags.outputs.announce == 'true' && steps.first.outputs.follows == 'true' && steps.first_line.outputs.line_announce == 'true'",
        "steps.tags.outputs.announce == 'true'", 1)
    case("...and the guard catches a first-instance handover NOT conditioned on its line and its record's repository",
         fi_unconditioned != workflow_text and any("`first_line`" in p for p in separation_problems(fi_unconditioned)),
         "the mutation passed (or could not apply)")
    # Policy `line-no-first-instance`: each detector on the declared absence must fail.
    case("the shipped workflow handles a line that DECLARES no first instance (no `none` problem)",
         not any("'none'" in p or "no first instance" in p for p in separation_problems(workflow_text)),
         str([p for p in separation_problems(workflow_text) if "none" in p]))
    nf_silent = workflow_text.replace("        if: env.FIRST == 'none'\n", "        if: env.FIRST == 'NEVER'\n", 1)
    case("...and the guard catches `first-instance-first` that no longer SAYS it hands no instance anything",
         nf_silent != workflow_text and any("SAYS, by name" in p for p in separation_problems(nf_silent)),
         "the mutation passed (or could not apply)")
    nf_tags = workflow_text.replace("        id: tags\n        if: env.FIRST != 'none'\n", "        id: tags\n", 1)
    case("...and the guard catches a first-instance `tags` step that would tag a repository for a line with none",
         nf_tags != workflow_text and any("`tags` step is not conditioned" in p for p in separation_problems(nf_tags)),
         "the mutation passed (or could not apply)")
    nf_hand = workflow_text.replace(
        "        if: env.FIRST != 'none' && steps.tags.outputs.announce == 'true' && steps.first.outputs.follows == 'true' && steps.first_line.outputs.line_announce == 'true'",
        "        if: steps.tags.outputs.announce == 'true' && steps.first.outputs.follows == 'true' && steps.first_line.outputs.line_announce == 'true'", 1)
    case("...and the guard catches a first-instance HANDOVER not conditioned on the declaration (only on an empty output)",
         nf_hand != workflow_text and any("not conditioned on `env.FIRST != 'none'`" in p for p in separation_problems(nf_hand)),
         "the mutation passed (or could not apply)")
    nf_arm_record = workflow_text.replace(
        "        id: record\n        if: needs.line.outputs.first_instance != 'none'\n", "        id: record\n", 1)
    case("...and the guard catches `arm` reading a record for a line that declares no first instance",
         nf_arm_record != workflow_text and any("`arm`'s `record` step" in p for p in separation_problems(nf_arm_record)),
         "the mutation passed (or could not apply)")
    nf_any_omission = workflow_text.replace('if [ "$FIRST_INSTANCE" = none ]; then record=(); fi',
                                            'if [ -z "${FIRST_INSTANCE:-}" ]; then record=(); fi', 1)
    case("...and the guard catches `select` dropping the record on an OMISSION instead of the declaration",
         nf_any_omission != workflow_text and any("DECLARED" in p for p in separation_problems(nf_any_omission)),
         "the mutation passed (or could not apply)")
    fi_undelivered = workflow_text.replace("arm-promoted-set.py control-announcement --deployment", "arm-promoted-set.py control-REMOVED --deployment", 1)
    case("...and the guard catches `first-instance-first` tagging without handing the build over",
         fi_undelivered != workflow_text and any("never hands the build to the first instance" in p for p in separation_problems(fi_undelivered)),
         "the mutation passed (or could not apply)")
    # The one signed delivery keys its HMAC from the ENVIRONMENT: a secret on an argv is readable by
    # every process on the runner (review on MeshWeaver#8372). Executed, not grepped: the script's
    # own signing line must sign exactly as `openssl -hmac` would, with the secret in no argv.
    announce = (root / ".github/scripts/post-self-update-announcement.sh").read_text()
    transport = (root / ".github/scripts/post-signed-inbox.sh").read_text()
    sig_line = next((ln.strip() for ln in transport.splitlines() if ln.strip().startswith("SIG=")), "")
    case("post-signed-inbox.sh puts the HMAC secret on no command line",
         sig_line != "" and "-hmac" not in "\n".join(ln for ln in transport.splitlines() if not ln.lstrip().startswith("#")),
         sig_line or "no SIG= line")
    case("post-self-update-announcement.sh signs and sends through post-signed-inbox.sh, with no copy of its own",
         "/post-signed-inbox.sh" in announce and "curl -" not in announce and "SIG=" not in announce, "a second transport")
    with tempfile.TemporaryDirectory() as sig_tmp:
        sig_body, sig_secret = '{"event":"self-update-available","deployment":"memex"}', "s3cr3t"
        (Path(sig_tmp) / "body").write_text(sig_body)
        proc = subprocess.run(["bash", "-c", f"set -euo pipefail\n{sig_line}\nprintf '%s' \"$SIG\""],
                              capture_output=True, text=True, cwd=sig_tmp,
                              env={**os.environ, "BODY_FILE": "body", "SECRET": sig_secret})
        want = "sha256=" + hmac.new(sig_secret.encode(), sig_body.encode(), hashlib.sha256).hexdigest()
        case("...and that line signs exactly the X-Hub-Signature-256 the inbox verifies",
             proc.returncode == 0 and proc.stdout == want, f"rc={proc.returncode} got={proc.stdout!r} want={want!r} {proc.stderr}")
    # EXECUTED against a stub curl: what the script reads out of an answer (MeshWeaver#10052).
    accepted = '{"status":"accepted","signature":"verified","sender":null}'

    def announce_run(*answers: tuple[int, str, str]) -> tuple[int, str, int]:
        """Each answer is (curl exit code, HTTP code, body); the last repeats. -> (rc, output, POSTs sent)"""
        with tempfile.TemporaryDirectory() as tmp:
            for no, (rc, http, text) in enumerate(answers, 1):
                (Path(tmp) / f"a{no}").write_text(text)
                (Path(tmp) / f"c{no}").write_text(f"{rc} {http}")
            stub = Path(tmp) / "curl"
            stub.write_text(f"""#!/usr/bin/env bash
n=$(( $(cat {tmp}/n 2>/dev/null || echo 0) + 1 )); echo $n > {tmp}/n
[ $n -le {len(answers)} ] || n={len(answers)}
while [ $# -gt 0 ]; do [ "$1" != -o ] || cp {tmp}/a$n "$2"; shift; done
read -r rc http < <(cat {tmp}/c$n; echo)
printf %s "$http"; exit "$rc"
""")
            stub.chmod(0o755)
            done = subprocess.run(["bash", str(root / ".github/scripts/post-self-update-announcement.sh")],
                                  capture_output=True, text=True, cwd=tmp,
                                  env={**os.environ, "PATH": f"{tmp}:{os.environ['PATH']}", "RUNNER_TEMP": tmp,
                                       "GITHUB_STEP_SUMMARY": str(Path(tmp) / "summary"), "ANNOUNCE_RETRY_SECONDS": "0",
                                       "URL": "https://control.example/api/hooks/Hosting/PlatformBuilds",
                                       "BODY": "{}", "SECRET": "x", "WHO": "control", "VERSION": "1.2.3"})
            return done.returncode, done.stdout + done.stderr, int((Path(tmp) / "n").read_text())

    got = announce_run((0, "200", accepted))
    case("announcement: a plain verified answer passes with ONE POST", got[0] == 0 and got[2] == 1, str(got))
    got = announce_run((28, "200", accepted))
    case("announcement: a complete verified answer whose connection hangs IS a hand-over, not 'could not reach'",
         got[0] == 0 and got[2] == 1 and "::warning::" in got[1], str(got))
    got = announce_run((28, "200", accepted.replace("verified", "unverified")))
    case("...while a hung answer that did NOT verify the signature stays red", got[0] == 1, str(got))
    for label, first in (("cut", (28, "200", accepted[:30])), ("missing", (7, "000", "")), ("503", (0, "503", ""))):
        got = announce_run(first, (0, "200", accepted))
        case(f"announcement: a {label} answer is asked again, and the next one decides", got[0] == 0 and got[2] == 2, str(got))
    got = announce_run((28, "200", accepted[:30]))
    case("...but never read as a hand-over: red after four attempts", got[0] == 1 and got[2] == 4, str(got))
    got = announce_run((0, "401", ""))
    case("announcement: a refused signature is red at once, never retried", got[0] == 1 and got[2] == 1, str(got))
    hung_answers = {
        "whole": accepted, "cut": accepted[:-1], "empty": "", "missing": None, "null": accepted.replace('"verified"', "null"),
        "blank": accepted.replace("verified", ""), "not-required": accepted.replace("verified", "not-required"),
        "cut after the signature": '{"status":"accepted","signature":"verified","sender":{}', "a list": "[1]",
        "unrelated, nested": '{"error":{"signature":"verified"}}', "a page quoting it": f"<html>{accepted}</html>"}
    for label, text in hung_answers.items():
        if label in ("whole", "missing"):
            continue
        got = announce_run((28, "200", text))
        case(f"announcement: a hung connection with this answer is red: {label}", got[0] == 1, str(got))
    # The lanes that POST to an inbox INLINE keep a complete answer too: it turned a green main run red (MeshWeaver#10052).
    case("main-cd.yml: no inline signed POST is left — every delivery goes through post-signed-inbox.sh",
         "X-Hub-Signature-256: $SIG" not in workflow_text and workflow_text.count("bash .github/scripts/post-signed-inbox.sh") == 2,
         str(workflow_text.count("bash .github/scripts/post-signed-inbox.sh")))
    for lane, expected in (("node-repo-ci-failure.yml", 1), ("node-repo-publish-bake.yml", 1)):
        lane_text = (root / ".github/workflows" / lane).read_text()
        posts = re.findall(r'curl -sS -o (\S+) -w [^\n]*\\\n(?:[^\n]*\\\n)*[^\n]*X-Hub-Signature-256(?:[^\n]*\\\n)*[^\n]*\) (\|\| [^#\n]*)', lane_text)
        case(f"{lane}: every inline signed POST is found", len(posts) == expected, str(posts))
        # …and what the lane DECIDES on a hung connection: the fallback, then the lane's own verdict reading. Without
        # a verified top-level signature in a whole JSON answer it is red — three lanes only warn on a MISSING verdict,
        # so the fallback is what refuses (MeshWeaver#10055).
        for target, fallback in posts:
            kept = {}
            for label, text in hung_answers.items():
                with tempfile.TemporaryDirectory() as tmp:
                    if text is not None:
                        (Path(tmp) / "answer").write_text(text)
                    ran = subprocess.run(["bash", "-euo", "pipefail", "-c", f"code=200; false {fallback.replace(target, 'answer')}; echo $code"],
                                         capture_output=True, text=True, cwd=tmp)
                    kept[label] = ran.stdout.strip()
            case(f"{lane}: on a hung connection ONLY a whole answer whose signature is `verified` counts",
                 kept == {label: "200" if label == "whole" else "000" for label in hung_answers}, str(kept))
            case(f"{lane}: …by the same check as post-signed-inbox.sh, not a second pattern",
                 fallback.split("||")[1].replace(target, '"$RESP"').strip(" {") in transport, fallback)
    case("...and the shipped control-first hands the build over (no handover problem on main-cd.yml)",
         not any("hands the build" in p or "handover" in p for p in separation_problems(workflow_text)),
         str(separation_problems(workflow_text)))
    unpaid = workflow_text.replace(
        "      always() && needs.gate.result == 'success' && needs.preflight.result == 'success' &&\n"
        "      needs.gate.outputs.publish == 'true' && needs.promote.result == 'success'\n"
        "    runs-on: ubuntu-latest\n    timeout-minutes: 15\n    permissions:\n      contents: read\n      id-token: write\n    env:\n"
        "      # 🚨 THE ONE DECLARATION",
        "      always() && needs.gate.result == 'success' &&\n"
        "      needs.gate.outputs.publish == 'true' && needs.promote.result == 'success'\n"
        "    runs-on: ubuntu-latest\n    timeout-minutes: 15\n    permissions:\n      contents: read\n      id-token: write\n    env:\n"
        "      # 🚨 THE ONE DECLARATION", 1)
    case("...and the guard catches `always()` that no longer stops on a FAILED preflight",
         unpaid != workflow_text and any("needs.preflight.result" in p for p in separation_problems(unpaid)),
         "the mutation passed (or could not apply) with a module-input leg that runs after preflight failed")
    plugins_checkout = workflow_text.replace(
        "          sparse-checkout: .github/scripts\n      - name: \"The input must exist",
        "          sparse-checkout: .github/scripts\n      - uses: actions/checkout@v7\n        with:\n"
        "          repository: Systemorph/MeshWeaver.Plugins\n      - name: \"The input must exist", 1)
    case("...and the guard catches a Plugins checkout outside the portal-host builders",
         plugins_checkout != workflow_text
         and any("checks MeshWeaver.Plugins out" in p for p in separation_problems(plugins_checkout)),
         "the mutation passed (or could not apply) with a module job checking out Plugins")

    # 🚨 The retired pair tag stays retired — with a mutation control per detector.
    pt = pair_tag_problems(workflow_text)
    case("main-cd mints no `<core7>-p<plugins7>` pair tag and arms from the staging tag", not pt, "; ".join(pt))
    minted = workflow_text.replace('          promote memex-portal-ai   "$SHA"\n',
                                   '          promote memex-portal-ai   "$SHA" "$SHA-p$PLUGINS_SHORT"\n', 1)
    case("...and the guard catches promote minting the pair tag again",
         minted != workflow_text and any("pair tag" in p for p in pair_tag_problems(minted)),
         "the mutation passed (or could not apply) with phase A writing <sha>-p<plugins>")
    pair_armed = workflow_text.replace('SRC_PORTAL_TAG=$STAGING_SEL', 'SRC_PORTAL_TAG=$SHA_SEL-p$PLUGINS_SEL', 1)
    case("...and the guard catches `arm` arming from a pair tag again",
         pair_armed != workflow_text and len(pair_tag_problems(pair_armed)) >= 2,
         "the mutation passed (or could not apply) with arm reading <sha>-p<plugins>")
    probe = workflow_text.replace('check-image-set.sh "$SHORT" || rc=$?', 'check-image-set.sh "$SHORT" "$PLUGINS_SHORT" || rc=$?', 1)
    case("...and the guard catches the completeness probe asking about the pair again",
         probe != workflow_text and any("second (plugins) argument" in p for p in pair_tag_problems(probe)),
         "the mutation passed (or could not apply) with gate passing the plugins sha to check-image-set.sh")

    commented = workflow_text.replace('          promote memex-portal-ai   "$SHA"\n',
                                      '          promote memex-portal-ai   "$SHA"  # no "$SHA-p$PLUGINS_SHORT" any more\n', 1)
    case("...and a pair tag named only in a trailing comment is not a write",
         commented != workflow_text and not any("pair tag" in p for p in pair_tag_problems(commented)),
         "the mutation could not apply, or an inline comment naming the retired tag tripped the guard")
    expansion = workflow_text.replace('          promote memex-portal-ai   "$SHA"\n',
                                      '          promote memex-portal-ai   "$SHA" "${SHA#x}-p$PLUGINS_SHORT"\n', 1)
    case("...and a write behind a `${VAR#…}` expansion is still caught",
         expansion != workflow_text and any("pair tag" in p for p in pair_tag_problems(expansion)),
         "the mutation passed (or could not apply) with a pair-tag write after a ${VAR#…} expansion")

    module_pack_text = (root / MODULE_PACK_WORKFLOW).read_text()
    permission_problems = module_pack_permission_problems(module_pack_text)
    case("the reusable module jobs inherit the caller's basic-or-OIDC permission map",
         not permission_problems, "; ".join(permission_problems))
    narrowed_module_pack = module_pack_text.replace(
        "    timeout-minutes: 45\n    # Deliberately inherit the caller's token permissions.",
        "    timeout-minutes: 45\n    permissions:\n      contents: read\n      id-token: write\n"
        "    # Deliberately inherit the caller's token permissions.",
        1,
    )
    narrowed_problems = module_pack_permission_problems(narrowed_module_pack)
    case("the permission guard catches a called job that tries to elevate basic callers",
         any(problem.startswith("prepare declares permissions") for problem in narrowed_problems),
         "the mutation passed with id-token: write inside the called workflow")
    workflow_narrowed_module_pack = module_pack_text.replace(
        "jobs:\n",
        "permissions:\n  contents: read\n  id-token: write\njobs:\n",
        1,
    )
    workflow_narrowed_problems = module_pack_permission_problems(workflow_narrowed_module_pack)
    case("the permission guard catches a workflow-level attempt to elevate basic callers",
         any(problem.startswith("the called workflow declares permissions")
             for problem in workflow_narrowed_problems),
         "the mutation passed with workflow-level id-token: write")

    base = {"RELEASE_VERSION": "", "BAKE_ONLY": "true", "SHORT_SHA": SHORT_SHA,
            "RECOVERED": VERSION}

    # 1 ── A full run: portal-image minted the version, so nothing is read back.
    rc, log, outputs = run_step(body, {**base, "RELEASE_VERSION": "3.0.0-rc9.ci.1"}, fixture(True))
    case("a minted version passes straight through",
         rc == 0 and "version=3.0.0-rc9.ci.1" in outputs, f"rc={rc} out={outputs!r} log={log}")

    # 2 ── A bake-only reconcile takes the version `gate` resolved, and takes it VERBATIM.
    rc, log, outputs = run_step(body, base, fixture(True))
    case("a bake-only reconcile publishes under the version gate resolved",
         rc == 0 and f"version={VERSION}" in outputs, f"rc={rc} out={outputs!r} log={log}")

    # 3 ── 🚨 An empty recovered version is a REFUSAL, not a fallback. Without this case, a wiring
    #      break between `gate` and this step would publish a release marker under no version at
    #      all — which is the shape the read it replaced was written to prevent.
    rc, log, outputs = run_step(body, {**base, "RECOVERED": ""}, fixture(True))
    case("an empty recovered version refuses rather than publishing under an unknown release",
         rc != 0 and "no release to make available" in log, f"rc={rc} log={log}")
    case("...and it points at the step that owns the resolution, not at promote",
         "gate" in log, f"log={log}")

    # 4 ── A non-bake-only run with no version is a refusal, not a read.
    rc, log, outputs = run_step(body, {**base, "BAKE_ONLY": "false", "RECOVERED": ""}, fixture(True))
    case("no version on a non-bake-only run refuses rather than guessing",
         rc != 0 and "unknown release" in log, f"rc={rc} log={log}")

    print()
    print(f"── step `{BAKE_VERSION_STEP_ID}` ──")
    run_bake_version_cases(root, case)


    print()
    print(f"── step `{DECIDE_STEP_ID}` ──")
    run_decide_cases(root, case)

    print()
    print(f"── step `{DELIVERED_BY_STEP_ID}` ──")
    run_delivered_by_cases(root, case)

    print()
    print(f"── step `{ATTEMPTED_STEP_ID}` ──")
    run_attempted_cases(root, case)

    print()
    print(f"── step `{VERDICT_STEP_ID}` ──")
    run_verdict_cases(root, case)

    print()
    print(f"── step `{HANDOFF_STEP_ID}` ──")
    run_handoff_cases(root, case)

    print()
    print(f"── steps `{NUMBER_STEP_ID}` and `{RENUMBER_STEP_ID}` ──")
    run_overtaken_cases(root, case)
    print("\n── a set is a state of its line, and contains the sets before it (#10114, #10112) ──")
    run_own_line_cases(root, case)

    print()
    print(f"── step `{HEAL_STEP_ID}` ──")
    run_heal_cases(root, case)
    run_inbox_post_cases(root, case)

    print()
    print("── control webhook preflight guard ──")
    run_control_webhook_cases(root, case)

    print()
    print("── a line that DECLARES no first instance (policy `line-no-first-instance`) ──")
    run_no_first_instance_cases(root, case)

    print()
    print(f"── steps `{IMAGE_VERSION_STEP_NAME}` (every image leg) ──")
    run_image_version_cases(root, case)
    run_partial_checkout_cases(root, case)
    run_ladder_cases(root, case)
    run_acr_copy_cases(root, case)

    print()
    print(f"── step `{POINTERS_B_STEP_ID}` (promote, Phase B: the line's label, `latest` per line) ──")
    run_pointers_b_cases(root, case)

    print()
    print("── the control lane: one writer for the line's label (#10485) ──")
    run_control_label_cases(root, case)

    print()
    print("── job `promote`, every tag-writing step in order: a torn promotion is never complete (#10186) ──")
    run_torn_promote_cases(root, case)
    run_dead_newer_run_cases(root, case)

    print()
    print(f"── step `{LINE_POINTERS_STEP_ID}` (arm, Phase D: line pointers + `latest`) ──")
    run_line_pointer_cases(root, case)
    run_quiet_line_cases(root, case)
    run_baseline_cases(root, case)

    print()
    print(f"── release.yml step `{RELEASE_POINTERS_STEP_ID}` (legacy line pointers, never backwards) ──")
    run_release_pointer_cases(root, case)

    print()
    if failures:
        print(f"::error::{len(failures)} case(s) failed: {', '.join(failures)}")
        return 1
    print(f"all cases passed against {WORKFLOW} steps `{STEP_ID}` + `{BAKE_VERSION_STEP_ID}` "
          f"+ `{DECIDE_STEP_ID}` + `{DELIVERED_BY_STEP_ID}` + `{ATTEMPTED_STEP_ID}` "
          f"+ `{VERDICT_STEP_ID}` + `{HANDOFF_STEP_ID}` + `{HEAL_STEP_ID}` "
          f"(extracted, not copied)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
