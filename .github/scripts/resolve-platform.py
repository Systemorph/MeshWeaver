#!/usr/bin/env python3
"""resolve-platform.py — the RELEASED platform, resolved at RUN TIME by the reusable lanes. No pins.

WHY THIS LIVES IN CORE (maintainer rule, 2026-09-12: "for compile always find latest package of
platform and plugins")
-----------------------------------------------------------------------------------------------
Every satellite (MeshWeaver.Plugins / .Education / .Reinsurance / .Manufacturing /
.SocialMedia) carries a copy of this resolver and runs it in its own `platform-ref` job and again,
as a FRESHNESS check, in the first step of every normal consumer job — so a "re-run failed jobs"
tests the newest sealed packages, not the hours-old outputs of a job GitHub did not re-run
(Education#320, run 34685497637: the 09:22Z resolution 3.0.0-ci.8405 was re-used at 12:5xZ although
8414/8416 had sealed with the fix; the shards stayed red on a fixed defect).

What a satellite CANNOT refresh is a `uses:` job: `node-repo-gate.yml` and
`node-repo-publish-bake.yml` take `image-digest` / `platform-image-digest` as `with:` inputs
evaluated when the job is CALLED, from the caller's stored `platform-ref` outputs, and GitHub offers
no hook inside a reusable workflow for the caller to re-resolve. So the two lanes resolve the
platform THEMSELVES when those inputs are EMPTY — in `plan` (the gate) and in the first step of
`publish-bake` — with THIS script, fetched from core at the lane's `scripts-ref` exactly like
compose-gate-host.sh. A caller that pins still pins: non-empty digests are taken verbatim and this
script is not run. The gate's shards run it once more against `plan`'s outputs as their baseline,
so a re-run of ONE red shard tests the newest set too (FRESHNESS below).

THE RULE
--------
  1. core's `main-cd.yml` runs on the core delivery LINE this run serves (`main` = v4, `main3` =
     v3; `served_line`: `--line`, `MW_CORE_LINE`, the `--scripts-ref` the copy was fetched at, else
     the declared default line WITH a warning), newest first (the public GitHub API, the caller's
     `GITHUB_TOKEN` — every satellite's token can read core, it is public). Only a freeze may take
     a set sealed on another line, and it says so;
  2. the newest run whose PLATFORM is SEALED — `Promote: tag the full set`, `Verify every image
     shipped` and `Bake platform content in the shipped image + publish` all succeeded. That trio
     is the whole seal: the run's overall conclusion (a satellite-compat leg, an alert job) does
     not decide the choice. A run that is green but
     published nothing (the trio SKIPPED, e.g. core CD run 8197 / 8420) is not a release and is
     passed over, saying so. A run still sealing is waited for on a release trigger
     (`--wait-for-seal`), and otherwise passed over, saying so;
  3. its images, resolved by TAG in ACR — `<version>-ci.<n>` first (when the fleet has armed it),
     then the promotion record's exact `<core7>-p<plugins7>` portal tag and core SHA tag for the
     tester/migration. Older runs without a record retain their historical bare-SHA fallback.
     The lane then takes the digests exactly as if the caller had pinned them. A set whose images
     are gone (retention purge,
     MeshWeaver#3438) is passed over, saying so, and the next-newest sealed set is taken;
  4. the PLUGINS publication is NOT this script's question (MeshWeaver#6615). Core CD stopped
     baking and sealing it in #6143: MeshWeaver.Plugins' own `node-repo-publish-bake.yml` lane is
     its only writer, it is sealed per FRAMEWORK IDENTITY (per epoch, not per core set) in the
     fleet registry, and Systemorph/MeshWeaver.Plugins is PRIVATE, so a consumer's GITHUB_TOKEN
     cannot read the runs that seal it. This script used to read core CD's `Plugins: bake + seal
     the publication for this identity` job for it; after #6143 that job was `absent` on every run,
     which silently passed over every trio-sealed set whose run was still in flight ("its Plugins
     publication is still sealing"), made `--wait-for-seal` wait on a job that never appears, spent
     up to 40 job-listing calls per resolution, and left `plugins-run` / `plugins-set` /
     `plugins-sealed-at` able to name only a pre-#6143 run. The ground truth is the publication
     itself, read BY IDENTITY: the lane's upstream fetch (compose-sealed-modules.sh) reads it and is
     RED, by name, when the registry holds none for the identity this set resolves. No `plugins-*`
     key is written any more, and `self_test` keeps a run that still carries the retired job
     from deciding anything.

Every skip is PRINTED with its reason, the chosen set is written to the job log and the step
summary, and running out of candidates is a RED job naming what was looked for — never a silent
green and never a fallback to a moving tag nobody named.

A STALE LISTING IS REFUSED, NEVER RESOLVED FROM (MeshWeaver#4433)
-----------------------------------------------------------------
GitHub can serve page 1 of the run listing from a stale snapshot. Measured twice on 2026-09-15:
page 1 began ~260 runs behind the newest (#8423 and #8420 while #8676 was sealed), a re-read
minutes later was correct, and the walk above took the first sealed set it met — a set three days
old, reported as the newest. With a floor that is a red naming the floor; without one (every
satellite but Plugins) it is a SILENT compile, test and publish against an old platform. So page 1
is checked against independent facts, and a listing that fails a check is refused — except that
PROVABLE staleness (a ceiling shortfall or a recent-run witness) is re-read first, and a re-read
that now contains the witnessed run is resolved from even if that run has since aged past the AGE
guard (see the next section):

  * AGE — core CD runs on `main` at least hourly (an hourly `schedule` plus every main build;
    measured over 300 runs, 09-11 → 09-15: the widest gap was 1.7 h). A page whose newest main run
    is older than LISTING_MAX_AGE_HOURS cannot be the newest page;
  * the CEILING, when one was asked for — the run this repository's `main` has already PASSED on
    exists, so a page whose newest run is older than it is provably stale;
  * a RECENT-RUN WITNESS — a second query for this workflow and branch, filtered to runs created
    within LISTING_MAX_AGE_HOURS. A run number newer than page 1 proves that the page omitted a run,
    even when its newest row is too young to trip the AGE guard (#73).

A freeze is exempt (it names one set, and an incident is when it must keep working), and a
freshness check keeps its baseline on this refusal like on any other.

🚨 PROVABLE STALENESS IS RE-READ BEFORE IT IS REFUSED (MeshWeaver#4750, #73). A ceiling shortfall
has a run number the calling repository's `main` already passed on. A recent-run witness has a run
number returned by the independent created-filter query. Either gives a crisp condition to re-read
FOR: the page must contain that run. The AGE branch alone is still an inference from core CD's
cadence: a genuinely quiet core serves the same page every time, so it is refused without
re-reading. When there is no ceiling shortfall, the recent-run query is read once; if it cannot be
read, freshness is unverified and the resolver fails closed. If it answers but finds no newer run,
it proves nothing and the page is used as served (or refused by the AGE guard). With a positive
witness, page 1 is re-read up to STALE_REREADS times on a short backoff and refused only if it is
STILL stale — the refusal and strictness are unchanged, only the number of times the page is asked
for before it moved. Measured 2026-09-18: three occurrences in one day (two PRs and, once, `main`
itself — 17, 17 and 18 downstream jobs red), every hand re-run green minutes later with no code
change. That is the same argument already accepted for a 502, and it is NOT a gate testing its own
input: the answer a re-read is allowed to change is GitHub's, never this script's verdict about it.

🚨 THE CEILING READS A SECOND LISTING — the CALLING repository's own main runs
(`ci.yml/runs?branch=main&status=success`) — and GitHub serves that one stale too. Its AGE proves
nothing (a repository's main may genuinely be quiet, or red, for days, and a red main MUST keep an
old ceiling), and the ceiling cannot check itself. But there IS a fact it can be checked against:
the same workflow's UNFILTERED `branch=main` listing, a different query. A run there that is
COMPLETED, `success`, on main, of a vouching event and NEWER (higher run id) than every row the
filtered page returned satisfies every filter of the filtered query, so a fresh page 1 must contain
it — one that does not is PROVABLY stale. That witness licenses the same bounded re-read as #4750
(STALE_REREADS, same backoff), and a page still stale after it is REFUSED with the #4433 sentence
prefix, never resolved from. Without a witness nothing changes: the page is used as served and a
note says what the probe saw (an unreadable probe is noted, never refused on — it proves nothing).
Measured 2026-09-23 (MeshWeaver.Plugins PR #2307, run 35830062164): the filtered page's newest
vouching run named set 9081 while main had passed on 9218; the unguarded reader resolved 9081
SILENTLY and the build failed CS0246 on a core type newer than 9081.

When no ceiling can be established at all, `ceiling_refusal` REPORTS what was read — how many rows,
the newest one's id, date, age and URL, and why each was skipped — and orders its remedies by that
evidence, leading with the one-click test that decides whether the listing or `main` is at fault.
Three times a stale page produced that refusal (2026-09-14, 2026-09-17 twice over) and twice the
reader went and looked at a `main` that was fine, because the old text closed on "Fix main"
(MeshWeaver#4664).

FRESHNESS — A RE-RUN MUST NOT TEST A STALE SET
----------------------------------------------
With `PLATFORM_BASELINE` set (JSON: the outputs of the job that resolved first — `plan` in the gate,
`platform-ref` in a satellite) a call is a freshness check instead of a resolution:

  * a NEWER sealed set than the baseline ⇒ this job takes it (`override=true`) and says so;
  * the same set, or an older one (the baseline's images purged, an API hiccup) ⇒ the baseline
    is written back verbatim (`override=false`) — one platform per run stays the normal state;
  * the re-resolution itself fails ⇒ the baseline is written back with a `::warning` — the API
    being down is not the platform moving, and a re-run must not go red on it.

THE FREEZE (incident use only — not a pin)
------------------------------------------
`--freeze <core sha | X.Y.Z[-prerelease]-ci.N>` selects ONE run instead of the newest sealed one —
for a bisect or an upstream outage. The lanes pass the CALLER's repository variable
`MW_PLATFORM_REF` (in a reusable workflow `vars` resolves from the caller's repository — GitHub
docs, "Variables reference": "For reusable workflows, the variables from the caller workflow's
repository are used"), the same variable the satellite's own jobs honour, so one freeze binds a
whole run. A frozen run that is not sealed or whose images are gone is an ERROR, never a silent
substitution: a freeze is an instruction, not a preference.

API-CALL BUDGET (the caller's GITHUB_TOKEN: 1,000 requests/hour per repository)
------------------------------------------------------------------------------
One resolution: 1 (runs page) + at most 1 recent-run witness query (omitted when a ceiling already
proves staleness) + 1 per run examined until the chosen set + 2 per SEALED run examined for its
promotion-record listing/archive (read on every path, `--no-registry` included, #9186) + 1 props
read only for a set that predates the record — typically 5-10 calls. The
lanes add one resolution in `plan` / `publish-bake` plus one freshness check per gate shard, and
one `contents` read per job to fetch this script. The registry HEADs are not GitHub calls.

USAGE
-----
    python3 resolve-platform.py                     # newest sealed set, images resolved
    python3 resolve-platform.py --wait-for-seal 900 # release trigger: wait for the set sealing now
    python3 resolve-platform.py --no-registry       # core sha + set name only
    python3 resolve-platform.py --freeze 3.0.0-ci.8195
    python3 resolve-platform.py --self-test         # prove every branch, offline
    # OFF by default (Doc/Architecture/DeployTestSwitchLatest phase P5; consumers adopt it at P10):
    python3 resolve-platform.py --from-build-hosts https://<control>/api/builds [--packages-root .]
    python3 resolve-platform.py --check-caps --root . --build-api https://<control>/api/builds

`--from-build-hosts` resolves the set the control instance's `latest` build-server DEPLOYMENT names,
through the freeze path (that set, sealed, images present — or RED), and additionally writes
`latest-deployment` and, with `--packages-root`, `partitions` (JSON `{set: [package, …]}`: each package's
set under its `minMeshVersion` floor and `maxMeshVersion` cap). A missing or unreadable answer is RED
naming what to provision; it NEVER falls back to the newest sealed set. Env: MW_BUILD_API_TOKEN.
`--check-caps` is the cap validator node-repo-validate.yml runs (see "build hosts" below).

Env: GH_TOKEN (or GITHUB_TOKEN); ACR_USERNAME / ACR_PASSWORD unless --no-registry;
PLATFORM_BASELINE (optional JSON, see FRESHNESS). The registry credential supports ACR and the
documented ghcr.io image overrides.
Writes `sha`, `set`, `run-number`, `run-url`, `image-digest`, `portal-image-digest`,
`tester-name`, `tester-image`, `portal-name`, `portal-image` (`name` is the repository alone,
`image` is name@digest), `override`, `source` and `lag` to $GITHUB_OUTPUT, and a table to
$GITHUB_STEP_SUMMARY when set. `lag` is always present and empty unless the optional main ceiling
held this run back. With --migration-image, also writes `migration-name`, `migration-image-digest`
and `migration-image` for that same sealed set.
🚨 The `*-name` keys and `lag` were WRITTEN but not listed here (Copilot review on
MeshWeaver.SocialMedia#181). An output a consumer cannot find in the contract is one nobody may
depend on, and an undocumented key is removed by the next edit that does not know it exists.

The satellites' copies are ports of the same rule (the reference implementation is
MeshWeaver.Plugins, `Hosting/PlatformResolution.md`; the design of record for the consumer side is
MeshWeaver.Education `.github/platform-resolution.md`). Keep the output keys identical across them.
"""
from __future__ import annotations

import argparse
import base64
import contextlib
import io
import json
import os
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from datetime import datetime, timezone
from typing import Callable, NamedTuple

CORE_REPO = "Systemorph/MeshWeaver"
CORE_CD_WORKFLOW = "main-cd.yml"

# 🚨 THE DELIVERY LINES (policy `major-lines-run-separately`; core Doc/Architecture/CdDeliveryLines →
# "The resolver serves ONE line"). Core CD delivers several branches, each sealing its OWN sets
# (`main` → 4.0.N, `main3` → 3.1.N) from its own copy of main-cd.yml, and every line's runs share
# ONE run counter. This script used to spell `branch=main` in every listing, so the `main3` copy —
# the one every v3 dependent fetches — resolved the v4 set 4.0.13205 for v3 code, and a freeze of a
# `main3` set (`3.1.13192`) matched nothing at all.
#
# This is a MIRROR of `.github/delivery-lines.json` (`branch` → `satelliteRef`, and `defaultBranch`),
# because the script is fetched ALONE (no sibling files) by every lane and satellite. `--self-test`
# compares the mirror with the JSON whenever the JSON sits beside this script in a core tree, so the
# two cannot drift silently. The same bytes ship on every line's branch: the LINE is declared by the
# caller (`served_line`), never written into this file.
DEFAULT_LINE = "main"
DELIVERY_LINES: dict[str, str] = {"main": "main", "main3": "main3"}   # line branch → satelliteRef
LINE_ENV = "MW_CORE_LINE"
DELIVERY_LINES_FILE = os.path.join("..", "delivery-lines.json")      # relative to this script
GITHUB_API = "https://api.github.com"

DEFAULT_TESTER_IMAGE = "meshweaver.azurecr.io/mw-plugin-test"
DEFAULT_PORTAL_IMAGE = "meshweaver.azurecr.io/memex-portal-ai"

# 🚨 THE SEAL, as core's CD names it. Matched by PREFIX so a matrix suffix (`… (linux-x64)`) or a
# reusable-workflow suffix (`… / Register …`) still matches. If core renames one of these, EVERY
# run reads "absent" and this script fails RED listing the names it looked for — loud, not silent.
REQUIRED_JOBS: tuple[tuple[str, str], ...] = (
    ("promote", "Promote: tag the full set"),
    ("verify", "Verify every image shipped"),
    ("platform bake", "Bake platform content in the shipped image + publish"),
)
# 🚨 NOT a seal job, and read by `self_test` ALONE: the core CD job that sealed the `plugins`
# publication until #6143 removed it. Kept only as a FIXTURE, so the self-test can prove a run that
# still carries it decides nothing (MeshWeaver#6615). `choose`/`verdict` never consult it.
RETIRED_PLUGINS_SEAL_JOB = "Plugins: bake + seal the publication for this identity"

SHA = re.compile(r"^[0-9a-f]{40}$")
SET_NAME = re.compile(r"^(\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)[.-]ci\.(\d+)$")
# 🚨 THE SEMVER NOTATION (policy `platform-semver-versioning`, core Doc/Architecture/PlatformVersioning).
# From line 3.1 on, core mints a set as the plain `<major>.<minor>.<run>` — the PATCH is the same
# monotonic CD run number `-ci.<run>` carried — so both notations share ONE lineage. Read ONLY at
# or above the boundary: no name the old notation published (`3.0.0`, the withdrawn
# `3.1.0-ci.7841`) changes meaning. The C# twin is `PlatformReleaseOrder.SemVerEraStart`.
SEMVER_ERA_START = (3, 1)
SEMVER_SET_NAME = re.compile(r"^(\d+)\.(\d+)\.(\d+)$")
# A SemVer-notation set in a notice message: it opens the message and is followed by "— core".
NOTICE_SEMVER_SET = re.compile(r"(?<![0-9A-Za-z.\-])(\d+)\.(\d+)\.(\d+)(?=\s+—\s+core\b)")


def semver_line(line: str | None) -> bool:
    """True when the props LINE (`3.1.0`) mints the SemVer notation, i.e. is at or above the boundary."""
    m = SEMVER_SET_NAME.match(line or "")
    return bool(m) and (int(m.group(1)), int(m.group(2))) >= SEMVER_ERA_START


class _SetName:
    """A parsed set name in the SET_NAME match's shape: group(1) is the LINE (the props
    `PlatformVersion`, `3.0.0` / `3.1.0`), group(2) the run number — whichever notation it wore."""

    def __init__(self, line: str, run: str):
        self._groups = ("", line, run)

    def group(self, index: int) -> str:
        return self._groups[index]


def match_set_name(text: str | None):
    """Parse a set name in EITHER notation, or None: `3.0.0-ci.9999` (and the retired `.ci.`)
    → (`3.0.0`, `9999`); `3.1.10000` → (`3.1.0`, `10000`). Everything else — a sha, `main`, a
    pointer, a clean `3.0.x` promotion below the boundary — is no set."""
    legacy = SET_NAME.fullmatch(text or "")
    if legacy:
        return legacy
    m = SEMVER_SET_NAME.fullmatch(text or "")
    # A zero patch is a floor or a release (`3.1.0`), never a CD run.
    if m and (int(m.group(1)), int(m.group(2))) >= SEMVER_ERA_START and int(m.group(3)) > 0:
        return _SetName(f"{m.group(1)}.{m.group(2)}.0", m.group(3))
    return None


# 🚨 THE LINE ALONE DOES NOT DECIDE THE NOTATION. The withdrawn slip published `3.1.0-ci.7832…7841`
# under the props line `3.1.0` with the OLD minter, so (line `3.1.0`, run 7841) composed by line
# alone spells a set that never existed (`3.1.7841`). Every other run on a line at or above the era
# start comes from the SemVer minter, which moves `PlatformVersion` to 3.1.0 in the same change
# (cut-over step 4, Doc/Architecture/PlatformVersioning §4) — so the slip's last run is the one
# boundary that separates the two, and it is EVIDENCE (a published range), not a guess.
WITHDRAWN_SLIP_LAST_RUN = 7841


def compose_set_name(line: str, run_number: int) -> str:
    """The set name a CD run of `run_number` published under the props LINE `line` — the ONE
    composer, so the two notations can never be spelled two ways: `3.0.0` → `3.0.0-ci.<run>`,
    `3.1.0` → `3.1.<run>`, and the withdrawn slip (`3.1.0`, ≤ 7841) → `3.1.0-ci.<run>`."""
    if semver_line(line) and run_number > WITHDRAWN_SLIP_LAST_RUN:
        major, minor, _ = line.split(".")
        return f"{major}.{minor}.{run_number}"
    return f"{line}-ci.{run_number}"


def canonical_set_name(text: str | None) -> str | None:
    """A WRITTEN set name in its canonical spelling, keeping the notation it was WRITTEN in — never
    re-composed from its line: `3.1.0-ci.7841` stays `3.1.0-ci.7841`, the retired `.ci.` separator
    becomes `-ci.`, `3.1.10000` stays `3.1.10000`. None when the text is no set."""
    legacy = SET_NAME.fullmatch(text or "")
    if legacy:
        return f"{legacy.group(1)}-ci.{legacy.group(2)}"
    return text if match_set_name(text) else None


def notice_set_number(message: str) -> int | None:
    """The run number a `Platform for this run` notice names, in either notation, or None."""
    legacy = NOTICE_SET.search(message)
    if legacy:
        return int(legacy.group(2))
    m = NOTICE_SEMVER_SET.search(message)
    if m and (int(m.group(1)), int(m.group(2))) >= SEMVER_ERA_START and int(m.group(3)) > 0:
        return int(m.group(3))
    return None
PLATFORM_VERSION = re.compile(
    r"<PlatformVersion\b[^>]*>\s*(\d+\.\d+\.\d+[^<\s]*)\s*</PlatformVersion>")
MAX_RUN_PAGES = 3          # 300 runs ≈ several days of core CD at the observed cadence
POLL_SECONDS = 30

# GitHub REST: path → JSON, text log, or bounded promotion-record ZIP. The ZIP comes from the
# run's exact gate-selected source pair; the run head can be different from the image source.
Fetch = Callable[[str], dict | list | str | bytes]
Resolve = Callable[[str, str], str | None]         # registry: (repo, tag) → digest or None (absent)


class ResolutionError(RuntimeError):
    """A RED verdict: what was looked for and what stood in the way. Never a silent pass."""


class ProvenanceUnavailable(ResolutionError):
    """The set cannot be attributed to a source; normal selection may try an older verified set."""


# Bounds the ONE text read this script can make (`--verify-source`, off by default). A job log is a
# stream with no declared length, so a cap is the difference between a bounded read and an OOM on a
# runner; over the cap is a refusal, never a truncated parse that could match the wrong receipt.
MAX_LOG_BYTES = 16 * 1024 * 1024
MAX_PROMOTION_RECORD_BYTES = 64 * 1024
# main-cd #9556 was the first sealed set after the promotion-record lane landed: its trio
# succeeded and its run has the artifact. #9555/#9557 published nothing. From here onward a
# sealed run without its record cannot prove which Plugins commit its moving bare core tag holds.
PROMOTION_RECORD_FROM_RUN = 9556
FINAL_BAKE_RECEIPT = re.compile(
    r"^(?:\d{4}-\d{2}-\d{2}T[\d:.]+Z )?bake published: ([^\r\n]+)$", re.MULTILINE)


# ───────────────────────────── GitHub REST (public core repo) ─────────────────────────────

# 🚨 A SPENT REST BUCKET IS INFRA, NEVER A VERDICT (2026-11-08). The caller's Actions token shares ONE
# hourly bucket with every workflow of its repository; on MeshWeaver.Plugins it was spent at 08:33Z and
# this resolver answered "HTTP 403 … a revoked token, an exhausted rate limit, or a renamed workflow"
# after waiting at most 3 × 120 s for a reset that was ~40 min away. A capacity refusal now waits for
# the reset GitHub names (`retry-after`, else `x-ratelimit-reset` when `x-ratelimit-remaining` is 0,
# else a minute for a secondary limit), bounded by MW_RATE_LIMIT_WAIT_SECONDS (default 600) per
# resolution, and past that bound says INFRA_RATE_LIMITED first — the sentence a dependent's transient
# steward re-runs on. A 403 that names no rate limit is still the verdict it always was.
INFRA_RATE_LIMITED = "INFRA (rate limited, MeshWeaver#7187), not a finding about this change"


def rate_limit_wait(code: int, headers, body: str, now: float) -> float | None:
    """Seconds until a refused call can succeed, or None when the refusal was not for capacity. Pure."""
    if code not in (403, 429):
        return None
    get = (lambda k: headers.get(k)) if headers is not None else (lambda k: None)
    retry_after, remaining, reset = get("retry-after"), get("x-ratelimit-remaining"), get("x-ratelimit-reset")
    # The SENTENCE decides, not the headers: `x-ratelimit-*` rides on every answer, so a permission 403
    # landing while the bucket reads 0 stays a verdict. Only an empty body is judged by `remaining`.
    text = (body or "").lower()
    # A 429 IS a capacity refusal by its status alone (review on #8003); only a 403 needs the evidence.
    if code == 403 and retry_after is None and "rate limit" not in text and not (remaining == "0" and not text.strip()):
        return None
    try:
        if retry_after is not None:
            return max(0.0, float(retry_after)) + 1.0
        if remaining == "0" and reset is not None:
            return max(5.0, float(reset) - now + 2.0)
    except (TypeError, ValueError):
        pass
    return 60.0


def rate_limit_budget() -> float:
    raw = os.environ.get("MW_RATE_LIMIT_WAIT_SECONDS", "")
    try:
        return max(0.0, min(float(raw), 1800.0)) if raw.strip() else 600.0
    except ValueError:
        return 600.0


def github_fetch_with(token: str, sleep=None) -> Fetch:
    budget, waited = rate_limit_budget(), [0.0]
    sleep = sleep or time.sleep

    def fetch(path: str) -> dict | list | str:
        last: Exception | None = None
        attempt = -1
        while attempt < 3:
            attempt += 1
            request = urllib.request.Request(
                f"{GITHUB_API}{path}",
                headers={
                    "Accept": "application/vnd.github+json",
                    "X-GitHub-Api-Version": "2022-11-28",
                    "User-Agent": "meshweaver-lane-resolve-platform",
                })
            # 🚨 UNREDIRECTED. A job-logs path answers a 302 to SIGNED storage, and urllib forwards
            # ordinary headers across a redirect — which would hand this token to a host that is not
            # GitHub and does not need it. The signed URL carries its own authorisation. No JSON
            # endpoint this script reads redirects, so nothing else changes.
            request.add_unredirected_header("Authorization", f"Bearer {token}")
            try:
                with urllib.request.urlopen(request, timeout=30) as response:
                    # Actions artifact archives redirect to signed storage. The token is added
                    # unredirected above, so the archive host receives only its signed URL.
                    if path.endswith("/zip"):
                        raw = response.read(MAX_PROMOTION_RECORD_BYTES + 1)
                        if len(raw) > MAX_PROMOTION_RECORD_BYTES:
                            raise ResolutionError(f"promotion record archive {path} is too large")
                        return raw
                    # The ONE text read, and only for the path that has one (`--verify-source`).
                    if path.endswith("/logs"):
                        raw = response.read(MAX_LOG_BYTES + 1)
                        if len(raw) > MAX_LOG_BYTES:
                            raise ProvenanceUnavailable(f"job log {path} exceeds {MAX_LOG_BYTES} bytes")
                        try:
                            return raw.decode("utf-8", "strict")
                        except UnicodeDecodeError as error:
                            raise ProvenanceUnavailable(f"job log {path} is not UTF-8 text") from error
                    return json.load(response)
            except ProvenanceUnavailable:
                raise
            except ResolutionError:
                raise
            except urllib.error.HTTPError as error:
                # A log that is GONE is a provenance answer, not a transport verdict: logs expire
                # on their own retention while the run stays listed, so an older set must be tried
                # rather than the whole resolution going red.
                if path.endswith("/logs") and error.code in (404, 410):
                    raise ProvenanceUnavailable(
                        f"job log {path} is unavailable (HTTP {error.code})") from error
                # A rate limit is transient by definition; wait for it, bounded. Anything else is
                # a verdict about the path or the token.
                try:
                    body = (error.read() or b"").decode("utf-8", "replace")[:500]
                except (OSError, AttributeError):
                    body = ""
                wait = rate_limit_wait(error.code, error.headers, body, time.time())
                if wait is not None:
                    if waited[0] + wait > budget:
                        raise ResolutionError(
                            f"{INFRA_RATE_LIMITED}: GET {path} → HTTP {error.code} ({body.strip()[:200]}) — "
                            f"{int(waited[0])}s of this resolution's {int(budget)}s rate-limit wait spent, the "
                            f"next {int(wait)}s are beyond it. Re-run once the limit has reset.") from error
                    print(f"GET {path} → HTTP {error.code} (rate limited) — waiting {wait:.0f}s for the reset "
                          f"({int(waited[0])}s of {int(budget)}s spent)")
                    sleep(wait)
                    waited[0] += wait
                    attempt -= 1          # a capacity wait is not a failed attempt
                    last = error
                    continue
                # 🚨 A 5xx is GitHub failing to answer, not an answer — the same class as the
                # transport faults below, and retried the same bounded way. It used to fall through
                # to the verdict text, which blamed a revoked token, a rate limit or a renamed
                # workflow for a single 502 and took eight downstream gates red with it
                # (MeshWeaver.Plugins run 35000489240, `…/actions/runs/34937373355/jobs → HTTP 502`).
                if error.code >= 500:
                    last = error
                    if attempt < 3:
                        print(f"GET {path} → HTTP {error.code} (GitHub server error) — retrying in "
                              f"{5 * (attempt + 1)}s")
                        time.sleep(5 * (attempt + 1))
                        continue
                    raise ResolutionError(
                        f"GET {path} → HTTP {error.code} (GitHub server error) on all {attempt + 1} "
                        "attempts — the API is failing, not the platform. Re-run this job.") from error
                raise ResolutionError(
                    f"GET {path} → HTTP {error.code}. {CORE_REPO} is public, so this is a revoked "
                    "token, an exhausted rate limit, or a renamed workflow — not a missing "
                    "release.") from error
            except Exception as error:                    # noqa: BLE001 — transport
                last = error
                if attempt < 3:
                    time.sleep(5 * (attempt + 1))
        raise ResolutionError(f"GET {path}: {last}")
    return fetch


def unknown_line_error(value: str, where: str) -> str:
    """The red text for a line that is not one of the declared delivery lines."""
    return (f"`{value}` ({where}) is not a declared core delivery line. The declared lines are "
            f"{', '.join(f'`{b}`' for b in DELIVERY_LINES)} (.github/delivery-lines.json, mirrored "
            "as DELIVERY_LINES in this script). A v3 dependent serves `main3`, a v4 dependent "
            "`main` (policy `major-lines-run-separately`). Refusing to guess which line's sets to "
            "take.")


def served_line(flag: str, env: dict[str, str], scripts_ref: str = "") -> tuple[str, str]:
    """The core delivery line this run serves, and HOW it was decided — one of, in order:

      1. `--line <branch>`                — the caller declares it;
      2. `MW_CORE_LINE`                    — the same declaration through the environment;
      3. `--scripts-ref <ref>`             — the ref this copy was FETCHED at (the lanes' own
                                             `scripts-ref`), when that ref IS a declared line: a v3
                                             dependent fetches the `main3` copy, a v4 one `main`;
      4. none of them                      — the DECLARED default line (`defaultBranch`), said so
                                             loudly by `main()` (a `::warning`), never silently.

    An explicit value (1 or 2) that is not a declared line is RED by name: it is a declaration this
    script cannot honour, and falling back would build against a line nobody named. A `scripts-ref`
    that is not a line (a commit sha, a tag) is not a declaration about the line at all, so it falls
    through to 4 and the reason says so."""
    def norm(value: str) -> str:
        value = (value or "").strip()
        return value[len("refs/heads/"):] if value.startswith("refs/heads/") else value
    for value, how in ((norm(flag), "declared by --line"),
                       (norm(env.get(LINE_ENV, "")), f"declared by {LINE_ENV}")):
        if value:
            if value not in DELIVERY_LINES:
                raise ResolutionError(unknown_line_error(value, how))
            return value, how
    ref = norm(scripts_ref)
    if ref in DELIVERY_LINES:
        return ref, f"the ref this resolver was fetched at (--scripts-ref {ref})"
    because = (f"--scripts-ref `{ref}` is not a line branch" if ref
               else f"neither --line, {LINE_ENV} nor --scripts-ref was given")
    return DEFAULT_LINE, f"NOT declared ({because}) — the declared default line"


def delivery_lines_drift(text: str) -> list[str]:
    """Where DELIVERY_LINES / DEFAULT_LINE disagree with `.github/delivery-lines.json` (empty = none)."""
    try:
        data = json.loads(text)
        declared = {str(entry["branch"]): str(entry["satelliteRef"]) for entry in data["lines"]}
        default = str(data["defaultBranch"])
    except (ValueError, KeyError, TypeError) as error:
        return [f"delivery-lines.json is not readable as the declaration ({error})"]
    drift = []
    if declared != DELIVERY_LINES:
        drift.append(f"DELIVERY_LINES {DELIVERY_LINES} != delivery-lines.json {declared}")
    if default != DEFAULT_LINE:
        drift.append(f"DEFAULT_LINE `{DEFAULT_LINE}` != delivery-lines.json defaultBranch `{default}`")
    return drift


def cd_runs(fetch: Fetch, page: int, line: str) -> list[dict]:
    """One page of core CD runs on the delivery LINE `line` (a branch declared in DELIVERY_LINES)."""
    data = fetch(f"/repos/{CORE_REPO}/actions/workflows/{CORE_CD_WORKFLOW}/runs"
                 f"?branch={line}&per_page=100&page={page}")
    return list(data.get("workflow_runs") or [])


def recent_cd_runs(fetch: Fetch, now: float, line: str) -> list[dict]:
    """A differently-filtered view of the line's recent CD runs, independent of the page-1 snapshot."""
    since = datetime.fromtimestamp(now - LISTING_MAX_AGE_HOURS * 3600, timezone.utc)
    created = ">=" + since.strftime("%Y-%m-%dT%H:%M:%SZ")
    query = urllib.parse.urlencode({"branch": line, "created": created, "per_page": 100})
    data = fetch(f"/repos/{CORE_REPO}/actions/workflows/{CORE_CD_WORKFLOW}/runs?{query}")
    if not isinstance(data, dict):
        raise ResolutionError("the recent core-CD run listing returned no JSON object")
    return list(data.get("workflow_runs") or [])


# Core CD runs on `main` at least hourly (see the module docstring: the widest gap in 300 measured
# runs was 1.7 h), so a page 1 whose newest main run is older than this is a stale snapshot. Wide on
# purpose: a false refusal reds every satellite at once, and the stale pages measured were ~3 days
# behind.
LISTING_MAX_AGE_HOURS = 12


def _created(run: dict) -> float | None:
    stamp = str(run.get("created_at") or "")
    if not stamp:
        return None
    try:
        return datetime.fromisoformat(stamp.replace("Z", "+00:00")).timestamp()
    except ValueError:
        return None


def _newest_line_run(runs: list[dict], line: str) -> int | None:
    """The highest `run_number` among the LINE's rows of one listing page, or None when it has
    none. A row with no `head_branch` counts as the line's — the listing is already filtered to
    `branch=<line>`, and the self-test fixtures leave the field off."""
    numbers = [int(r["run_number"]) for r in runs if r.get("head_branch") in (None, line)]
    return max(numbers) if numbers else None


def stale_listing(runs: list[dict], passed_ceiling: int | None, now: float,
                  line: str) -> str | None:
    """Why page 1 of the main-cd listing cannot be the newest page, or None when nothing proves it.

    Both facts are independent of the page itself: the clock, and a run number this repository's
    own `main` has already passed on. Rows without `created_at` cannot be aged; a page with none
    is judged by the ceiling alone (the live API always sends it — the self-test fixtures don't)."""
    # The ceiling is the CALLING repository's branch for this line (its declared satelliteRef:
    # `main3` for the v3 line), so the refusal names that branch, never a bare `main`.
    ceiling = DELIVERY_LINES.get(line, line)
    line_runs = [r for r in runs if r.get("head_branch") in (None, line)]
    if not line_runs:
        # An EMPTY page is proven stale by a ceiling exactly as a short one is: the caller's own
        # `main` passed on core CD #ceiling, so that run exists and page 1 omits it.
        if passed_ceiling is not None:
            return (f"it holds no main-cd run at all, but this repository's `{ceiling}` has already "
                    f"passed on core CD #{passed_ceiling}, which the page does not contain")
        return None
    newest = _newest_line_run(runs, line)
    if passed_ceiling is not None and newest < passed_ceiling:
        return (f"its newest run is main-cd #{newest}, but this repository's `{ceiling}` has already "
                f"passed on core CD #{passed_ceiling}, which the page does not contain")
    stamps = [(stamp, r) for r in line_runs for stamp in [_created(r)] if stamp is not None]
    if not stamps:
        return None
    stamp, run = max(stamps, key=lambda pair: pair[0])
    hours = (now - stamp) / 3600
    if hours > LISTING_MAX_AGE_HOURS:
        return (f"its newest run, main-cd #{int(run['run_number'])}, was created "
                f"{run.get('created_at')} — {hours:.0f} h ago, while core CD runs on {line} at "
                f"least hourly (refused beyond {LISTING_MAX_AGE_HOURS} h)")
    return None


def ceiling_shortfall(runs: list[dict], passed_ceiling: int | None, line: str) -> int | None:
    """The page's newest main run when it is BELOW a declared ceiling — the ONE staleness this
    helper can prove rather than infer — or None.

    PROVEN, because the ceiling is a run number the CALLING repository's own `main` has already
    passed on: a run numbered at least that high EXISTS, so a page 1 that does not contain one is
    a GitHub read inconsistency and can be nothing else. The AGE branch of `stale_listing` is an
    INFERENCE from core CD's measured cadence instead — a genuinely quiet core serves the same
    page for hours. The independent recent-run query in `recent_listing_witness` is the second
    positive witness used by `settle_page_one` for a stale-but-young page (#73)."""
    if passed_ceiling is None:
        return None
    newest = _newest_line_run(runs, line)
    if newest is None:
        # An EMPTY page (no main run) under a ceiling is the same proven shortfall, reported as 0:
        # the witnessed run exists and the page holds nothing up to it.
        return 0
    return newest if newest < passed_ceiling else None


def recent_listing_witness(fetch: Fetch, runs: list[dict], now: float,
                           line: str) -> tuple[dict | None, str]:
    """A recent main-CD run omitted by page 1 proves that listing snapshot is stale.

    The created filter is an independent API query. Every run newer than the page's newest row
    falls inside the same 12-hour window; run numbers are monotonic within this workflow.
    """
    recent = recent_cd_runs(fetch, now, line)
    newest_listed = _newest_line_run(runs, line)
    witnesses = [r for r in recent
                 if r.get("head_branch") in (None, line)
                 and r.get("run_number") is not None
                 and (newest_listed is None or int(r["run_number"]) > newest_listed)]
    if not witnesses:
        return None, (f"recent-run probe: the independently filtered listing ({len(recent)} row(s) "
                      f"within {LISTING_MAX_AGE_HOURS} h) holds no main-CD run newer than page 1's "
                      f"newest ({newest_listed if newest_listed is not None else 'none'})")
    witness = max(witnesses, key=lambda r: int(r["run_number"]))
    return witness, (f"recent-run probe: main-CD #{int(witness['run_number'])} "
                     f"(created {witness.get('created_at') or '?'}) is newer than page 1's "
                     f"newest ({newest_listed if newest_listed is not None else 'none'})")


# ─────────────── RE-READING A PROVABLY STALE PAGE 1 (MeshWeaver#4750) ───────────────
# `fetch` already retries every GitHub-side failure that ANNOUNCES itself — a 5xx, a 403/429 rate
# limit, a transport fault. A stale-but-200 listing was the one that did not, and it is the one
# whose own refusal text prescribes a retry. Measured 2026-09-18, three times in one day on
# MeshWeaver.Plugins, every hand re-run minutes later green with NO code change:
#
#   PR #2071   run 35328406174 attempt 1   17 downstream jobs red   (page 1 ~2,600 runs behind)
#   PR #2043   run 35334000904             17 downstream jobs red
#   main       run 35345612101 attempt 1   18 downstream jobs red   (left MAIN without a verdict,
#                                                                    the branch the PR ceiling
#                                                                    for the whole fleet is
#                                                                    derived from)
#
# 🚨 THE SAFETY PROPERTY IS UNCHANGED. A page that is still stale after the re-reads is still
# REFUSED, never resolved from — the same bounded retry already accepted for a 502, and for the
# same reason: GitHub failing to answer is not an answer. What a re-read must never become is a
# gate asking again until it likes the reply, which is why it runs ONLY where the staleness has a
# positive witness (`ceiling_shortfall` or `recent_listing_witness`) and why the refusal is
# unconditional once the budget is spent. An age-only inference without a witness is still refused
# without re-reading.
STALE_REREADS = 3
STALE_REREAD_BACKOFF_SECONDS = 20.0   # 20 s, 40 s, 60 s — 2 minutes inside the lane's 25.


def settle_page_one(fetch: Fetch, runs: list[dict], passed_ceiling: int | None, *,
                    now: Callable[[], float], sleep: Callable[[float], None],
                    log: Callable[[str], None],
                    line: str) -> tuple[list[dict], str | None, int, int]:
    """Page 1, why it still cannot be the newest page (or None), how many times it was RE-READ, and
    how many of those re-reads came back EMPTY.

    🚨 THE EMPTY COUNT IS RETURNED SEPARATELY because an attempt has THREE outcomes, not two:
    settled, still stale, and empty — and an empty re-read is not a NEW staleness finding, it is a
    page that was not adopted. An independent recent-run witness can still prove the initial empty
    page incomplete. Collapsing the last two let the refusal claim page 1 "was still
    stale every time" over evidence that said `came back EMPTY`, which is the same class of defect
    as the refusal this function exists to soften: a summary stronger than what was measured.

    🚨 IT PROVES IT RE-READ. One line per re-read, naming how many runs page 1 held and its newest
    main run — because a function that logs only its verdict leaves "re-read twice and it cleared"
    indistinguishable from "the condition never fired", which is the same ambiguity as the refusal
    this exists to remove."""
    observed_at = now()
    why_stale = stale_listing(runs, passed_ceiling, observed_at, line)
    shortfall = ceiling_shortfall(runs, passed_ceiling, line)
    witness: dict | None = None
    witness_note = ""
    if shortfall is None:
        # A ceiling is already a positive witness. Otherwise ask the same workflow for runs
        # created within the age guard, a distinct query that catches stale-but-young page-1
        # snapshots such as MeshWeaver#73. A failed read is not evidence of freshness.
        try:
            witness, witness_note = recent_listing_witness(fetch, runs, observed_at, line)
        except ResolutionError as error:
            raise ResolutionError("the independent recent core-CD listing could not be read — "
                                  f"page 1 freshness is unverified: {error}") from error
        log(f"  {witness_note}")
        if witness is not None:
            why_stale = (f"page 1 omits main-CD #{int(witness['run_number'])}, created "
                         f"{witness.get('created_at') or '?'}, found by an independent recent-run "
                         "query")
    if why_stale is None or (shortfall is None and witness is None):
        return runs, why_stale, 0, 0
    rereads = empties = 0
    for attempt in range(1, STALE_REREADS + 1):
        wait = STALE_REREAD_BACKOFF_SECONDS * attempt
        log(f"  page 1 is PROVABLY stale — {why_stale}. Re-reading it in {wait:.0f}s "
            f"({attempt} of {STALE_REREADS}; MeshWeaver#4750 — three measured pages cleared "
            "within minutes, with no code change)")
        sleep(wait)
        fresh = cd_runs(fetch, 1, line)
        rereads = attempt
        if not fresh:
            # 🚨 An EMPTY re-read says NOTHING new about staleness. Keep the previous page and
            # the finding supported by its independent witness or ceiling.
            empties += 1
            log(f"  re-read {attempt} of {STALE_REREADS}: page 1 came back EMPTY — not adopted; "
                "the previous page and its refusal stand")
            continue
        runs = fresh
        newest = _newest_line_run(runs, line)
        shortfall = ceiling_shortfall(runs, passed_ceiling, line)
        why_stale = stale_listing(runs, passed_ceiling, now(), line)
        if shortfall is None and witness is not None:
            if newest is not None and newest >= int(witness["run_number"]):
                # This positive witness now appears on the re-read. It clears both the
                # witness-based finding and an age-only inference about the prior snapshot.
                why_stale = None
            else:
                why_stale = (f"page 1 still omits main-CD #{int(witness['run_number'])}, created "
                             f"{witness.get('created_at') or '?'}, found by an independent recent-run "
                             "query")
        log(f"  re-read {attempt} of {STALE_REREADS}: page 1 holds {len(runs)} run(s), newest "
            f"main-cd #{newest if newest is not None else '?'} — "
            + ("SETTLED, resolving from it" if why_stale is None else f"still stale ({why_stale})"))
        if why_stale is None:
            return runs, None, rereads, empties
        if ceiling_shortfall(runs, passed_ceiling, line) is None:
            # The ceiling cleared and the AGE branch tripped instead. That one has no crisp
            # condition to re-read FOR, so it is refused here rather than burning the budget.
            break
    return runs, why_stale, rereads, empties


def reread_note(rereads: int, empties: int = 0) -> str:
    """What is APPENDED to the #4433 refusal when page 1 was re-read before it.

    🚨 It says what the re-reads ACTUALLY SAW, and an EMPTY re-read is not a stale one. Claiming
    page 1 "was still stale every time" over a log that says `came back EMPTY` is a summary
    stronger than the evidence under it — the same defect the refusal itself had — and the two
    have different next steps, so they are counted and worded apart.

    🚨 The sentence this follows is kept BYTE-FOR-BYTE, including the clause that is no longer
    true of the ceiling branch ("the resolver refuses rather than re-reading"). A transient-retry
    steward keys its signature on that exact text (MeshWeaver.Plugins#2077/#2123), and a re-worded
    refusal would silently stop being recognised as the known transient it is — on a red nobody is
    reading, which is when a signature has to work. So the correction is appended, where it costs
    no signature, rather than edited in."""
    if rereads <= 0:
        return ""
    seconds = sum(STALE_REREAD_BACKOFF_SECONDS * n for n in range(1, rereads + 1))
    stale = rereads - empties
    if empties <= 0:
        saw = "and was still stale every time"
    elif stale <= 0:
        saw = (f"and every one of the {empties} came back EMPTY — an empty page is never adopted, "
               "so the previous page and its refusal stand")
    else:
        saw = (f"— {stale} came back still stale and {empties} came back EMPTY (an empty page is "
               "never adopted, so the previous page and its refusal stand)")
    return (f" [MeshWeaver#4750: page 1 WAS re-read {rereads} time(s) over ~{seconds:.0f}s before "
            f"this refusal {saw}; what each re-read held is logged line by line above. The "
            "sentence before this one predates the re-reads and is kept verbatim because a "
            "transient-retry signature keys on it.]")


def run_jobs_of(fetch: Fetch, repo: str, run_id: int) -> list[dict]:
    """Every job of one run in `repo`. The repo is a PARAMETER because the optional main-ceiling
    below reads the CALLING repository's own runs, not core's; `run_jobs` keeps the core-pinned
    spelling every existing caller uses."""
    jobs: list[dict] = []
    page = 1
    while True:
        data = fetch(f"/repos/{repo}/actions/runs/{run_id}/jobs"
                     f"?filter=latest&per_page=100&page={page}")
        rows = list(data.get("jobs") or [])
        jobs += rows
        if len(rows) < 100 or len(jobs) >= int(data.get("total_count") or 0):
            return jobs
        page += 1


def run_jobs_of_attempt(fetch: Fetch, repo: str, run_id: int, attempt: int) -> list[dict]:
    """Every job record of ONE attempt of a run.

    🚨 `/actions/runs/{id}/jobs` answers with the LATEST attempt's records, and a partial re-run
    (`rerun-failed-jobs`) re-creates a record for every job of the new attempt — including the ones
    it did not re-run — carrying NONE of the earlier attempt's annotations (#4491). An annotation
    therefore belongs to an ATTEMPT, not to a run, and a reader that wants one has to say which.
    """
    jobs: list[dict] = []
    page = 1
    while True:
        data = fetch(f"/repos/{repo}/actions/runs/{run_id}/attempts/{attempt}/jobs"
                     f"?per_page=100&page={page}")
        rows = list(data.get("jobs") or [])
        jobs += rows
        if len(rows) < 100 or len(jobs) >= int(data.get("total_count") or 0):
            return jobs
        page += 1


def run_jobs(fetch: Fetch, run_id: int) -> list[dict]:
    return run_jobs_of(fetch, CORE_REPO, run_id)


def seal_jobs(fetch: Fetch, run: dict, log: Callable[[str], None] = print) -> list[dict]:
    """The job records a run's SEAL is read from: the latest attempt's, unless that attempt never
    materialised a single job — then the newest EARLIER attempt that did.

    🚨 A RE-RUN THAT NEVER STARTED ERASED A SEAL (2026-10-29, main-cd #11961 and #11966). Attempt 1
    sealed the set — promote, verify and the platform bake all `success`, the set armed and handed to
    the `latest` build host — and ended `failure` on a leg OUTSIDE the trio (a satellite compatibility
    compile). The transient-retry lane re-ran its failed jobs; attempt 2 queued behind main-cd's ONE
    pending slot and was cancelled before it created a job. `/jobs?filter=latest` then answers ZERO
    records, the run reads `completed`/`cancelled`, and `verdict` called the set "cancelled before any
    seal job ran". Every Plugins run on the `latest` channel's set went RED at its freeze path for
    hours, although the set was sealed and its images were present.

    Nothing is relaxed: an attempt that DID materialise is read exactly as before (a partial re-run
    re-creates a record for every job, the un-re-run ones included, #4491), so a trio job it re-ran and
    lost still unseals the set. Only an attempt with no record at all — which can have undone nothing,
    because it ran nothing — is passed over, and that is said."""
    run_id = int(run["id"])
    jobs = run_jobs(fetch, run_id)
    if jobs:
        return jobs
    # 🚨 The listing that named this run and the `filter=latest` read are TWO requests, and a re-run
    # can be created between them: the listing may say attempt 2 while the empty read was attempt 3.
    # Starting below the LISTED attempt would then skip attempt 2 — which may have re-run and LOST a
    # trio job — and read attempt 1's green seal. So the attempt number is re-read AFTER the empty
    # answer (attempts only grow, so it is at least the one that answered empty), and the walk starts
    # AT it, inclusive: every numbered attempt from the newest down is read, and the first one that
    # materialised a job is the seal's evidence.
    attempt = int(run.get("run_attempt") or 1)
    fresh = fetch(f"/repos/{CORE_REPO}/actions/runs/{run_id}")
    attempt = max(attempt, int(fresh.get("run_attempt") or 1))
    if attempt <= 1:
        return jobs
    for numbered in range(attempt, 0, -1):
        rows = run_jobs_of_attempt(fetch, CORE_REPO, run_id, numbered)
        if rows:
            if numbered < attempt:
                log(f"  (#{run.get('run_number')}: attempt {attempt} created no job — "
                    f"its seal is read from attempt {numbered}, the newest attempt that ran)")
            return rows
    return jobs


def platform_version(fetch: Fetch, sha: str, log: Callable[[str], None] = print) -> str | None:
    """The line (`3.0.0`) core's Directory.Build.props declares AT this commit, or None. The set's
    name is `<line>-ci.<run number>` (core: "derives the ci.<n> suffix from $GITHUB_RUN_NUMBER").
    A None only costs the version tag — the seven-character sha tag names the same manifest."""
    try:
        data = fetch(f"/repos/{CORE_REPO}/contents/Directory.Build.props?ref={sha}")
        text = base64.b64decode(data.get("content") or "").decode("utf-8", "replace")
    except ResolutionError as error:
        log(f"  (Directory.Build.props at {sha[:9]} unreadable — {error}; using the sha tag)")
        return None
    match = PLATFORM_VERSION.search(text)
    return match.group(1) if match else None


# ───── OPTIONAL: the publication's OWN SOURCE, read from the bake receipt (#4171) ─────
#
# 🚨 OFF UNLESS ASKED (`--verify-source`). Nothing below runs, and no job LOG is ever fetched,
# without the flag; `choose(..., verify_source=False)` — every caller that does not ask — takes
# the core commit and set the run's PROMOTION RECORD names (the commit gate built, #9186), and
# the run's `head_sha` plus its `Directory.Build.props` only for a set with no readable record.
#
# 🚨 WHY IT IS MORE CORRECT WHEN YOU DO ASK. The publishing lane reuses CONTENT-ADDRESSED builds
# from earlier runs, so the run that published a set is not necessarily the run that BUILT its
# bytes — the same defect MeshWeaver#4158 exists for one level up, where a `[ModuleLoad]` line
# stamped with `github.sha` would put a newer commit on older bytes. `publish-bake-bundles.sh`
# writes its final receipt AFTER publication, convergence and the release-marker writes, and that
# line names the gate-selected SOURCE and RELEASE. Workflow metadata does not.
#
# 🚨 AND IT IS A REFUSAL, never a silent downgrade: a set whose receipt is missing, duplicated,
# malformed or inconsistent raises ProvenanceUnavailable and the set is PASSED OVER with the reason
# recorded, so the resolution continues at an older VERIFIED set instead of taking an unattributable
# one. Under a freeze the same condition is fatal — a freeze names one set and may not substitute.

class PublicationSource(NamedTuple):
    sha: str
    version: str
    set_name: str


class SupersededPublication(ProvenanceUnavailable):
    """The bake's receipt VERIFIES, and says a newer publication of the same framework identity was
    sealed first. `source` is what the receipt states: the commit and release this run baked.

    A scan for the newest set passes such a run over: the run that overtook it is newer. A freeze,
    or the build hosts' channel, NAMES the set, and nothing about it is unverified: its images are
    promoted, its source is stated, and the shelf holds ONE publication per identity, so every
    set is in this state as soon as the next one bakes. Refusing it turned every
    MeshWeaver.Plugins run red while the fleet itself ran the set (4.0.16609, 2026-12-23: #16610
    baked beside it and sealed 25 s earlier)."""

    def __init__(self, message: str, source: PublicationSource):
        super().__init__(message)
        self.source = source


def receipt_fields(record: str) -> dict[str, str] | None:
    """`key=value` tokens of one final receipt, or None when one is malformed or repeated."""
    fields: dict[str, str] = {}
    for token in record.split():
        key, separator, value = token.partition("=")
        if not separator or not value or key in fields:
            return None
        fields[key] = value
    return fields


def receipt_superseded(fields: dict[str, str]) -> bool:
    """A SUPERSEDED no-op: every target already held a NEWER sealed publication, so this bake
    deliberately sealed nothing (publish-bake-bundles.sh, "Not sealing backwards; skipping") and
    succeeded. Valid — never a red — and never a candidate for "the newest set": the run whose
    publication overtook it is the newer one. A caller that NAMES this very set still gets it
    (`SupersededPublication`)."""
    def count(key: str) -> int | None:
        value = fields.get(key, "0")
        return int(value) if re.fullmatch(r"[0-9]+", value) else None
    reached = [count(k) for k in ("targets-published", "targets-converged", "targets-already")]
    superseded = count("targets-superseded")
    return (None not in reached and superseded is not None
            and sum(reached) == 0 and superseded > 0)


def receipt_refusal(fields: dict[str, str], run_number: int) -> str | None:
    """Why a final publication receipt written by core CD run `run_number` does not verify, or None.

    The ONE rule — the resolver reads a set's receipt through it, and the platform bake runs it on
    its OWN receipt the moment it is written (`--verify-receipt`, main-cd.yml), so a build whose
    receipt no consumer can verify goes red in core, ONCE, on that build, and never surfaces first
    as a red in a dependent repository.

    🚨 THE RELEASE MAY NAME AN EARLIER RUN. A scheduled `bake-only reconcile` mints no image: it
    recovers the release of the run that promoted that commit and publishes UNDER IT. Measured:
    core CD #12463 baked 6c982c1 and wrote `release=3.1.12461`, because #12461 minted 3.1.12461
    (and then failed at `Arm the fleet`); 3.1.12463 was never minted. That receipt is complete and
    true. Requiring `release == run_number` refused 13 of the 20 successful runs from #12438 to
    #12464, every one a reconcile. A release naming a LATER run than the one that wrote it is
    impossible, and stays refused.
    """
    sha = fields.get("source-sha", "")
    release = match_set_name(fields.get("release", ""))
    counts = [fields.get(key, "") for key in
              ("bundles", "targets-published", "targets-converged", "release-markers")]
    # 🚨 A TARGET THAT ALREADY HELD THIS PUBLICATION REACHED IT (#4247). `targets-already` counts
    # the targets that were already sealed ON THIS CONTENT when the bake asked — the ordinary
    # shape when two runs bake one commit, and of any re-bake. It used to be recorded NOWHERE,
    # so such a receipt read `targets-published=0 targets-converged=0` — byte-identical to a
    # publication that reached nothing — and this check PASSED THE SET OVER as unattributable.
    # Measured on main-cd #8457 and #8459 (both cdb2878bb): the bake log says twice "holds a
    # COMPLETE publication of THIS content … already published; skipping", and two otherwise
    # sealed sets were skipped for it. OPTIONAL, defaulting to 0: a receipt written before
    # #4247 does not carry the field, and must keep parsing exactly as it did.
    already = fields.get("targets-already", "0")
    if fields.get("source") != "meshweaver-content":
        return f"source={fields.get('source', '<absent>')} is not meshweaver-content"
    if not SHA.fullmatch(sha):
        return f"source-sha={sha or '<absent>'} is not a full commit sha"
    if not release:
        return f"release={fields.get('release', '<absent>')} is not a set name"
    if int(release.group(2)) <= 0:
        return f"release={fields['release']} names no CD run"
    if int(release.group(2)) > run_number:
        return f"release={fields['release']} names a LATER run than #{run_number}, which wrote it"
    if fields.get("arch") not in ("linux-x64", "linux-arm64"):
        return f"arch={fields.get('arch', '<absent>')} is not a platform architecture"
    if not fields.get("identity") or fields["identity"] == "unknown":
        return f"identity={fields.get('identity', '<absent>')} is no framework identity"
    if not all(re.fullmatch(r"[0-9]+", value) for value in counts) or not re.fullmatch(r"[0-9]+", already):
        return "a count (bundles, targets-*, release-markers) is absent or not a number"
    if int(counts[0]) == 0:
        return "bundles=0: nothing was published"
    if receipt_superseded(fields):
        # A deliberate successful no-op: verified as such. The resolver passes it over as a
        # publication that is live nowhere; it never reds the run that wrote it.
        return None
    if int(counts[1]) + int(counts[2]) + int(already) == 0:
        return "no target was published, converged or already held this publication"
    if int(counts[3]) == 0:
        return "release-markers=0: no release marker was written"
    return None


def verify_receipt_main(path: str, run_number: int) -> int:
    """`--verify-receipt`: the platform bake's self-check of the receipt it just wrote."""
    try:
        with open(path, encoding="utf-8") as handle:
            text = handle.read()
    except (OSError, UnicodeDecodeError) as error:
        print(f"::error title=The bake receipt could not be read::{path}: {error}")
        return 1
    records = FINAL_BAKE_RECEIPT.findall(text)
    if len(records) != 1:
        print(f"::error title=The bake receipt does not verify::core CD #{run_number} wrote "
              f"{len(records)} final publication receipts; every consumer requires exactly one")
        return 1
    fields = receipt_fields(records[0])
    why = "a token is malformed or repeated" if fields is None else receipt_refusal(fields, run_number)
    if why is not None:
        print(f"::error title=The bake receipt does not verify::core CD #{run_number}: {why}. Every "
              "dependent repository passes this build over until its receipt verifies.")
        return 1
    if receipt_superseded(fields):
        print(f"bake receipt verifies as a SUPERSEDED no-op: core CD #{run_number} sealed nothing — every "
              f"target already held a newer publication than {fields['source-sha'][:10]}. Not a candidate set.")
        return 0
    print(f"bake receipt verifies: core CD #{run_number} published {fields['source-sha'][:10]} "
          f"under {fields['release']}")
    return 0


def publication_source(fetch: Fetch, jobs: list[dict], run_number: int,
                       receipts: dict[tuple[int, int], PublicationSource]) -> PublicationSource:
    """Read the producer's final publication receipt, once per successful platform-bake job.

    publish-bake-bundles.sh writes this AFTER publication/convergence and release-marker writes.
    The receipt names the actual gate-selected source and release; workflow metadata does not.
    Architecture identities may differ, but source and release must agree across every leg.
    """
    sources: set[PublicationSource] = set()
    superseded: list[int] = []
    for job in jobs:
        if not str(job.get("name", "")).startswith(REQUIRED_JOBS[2][1]):
            continue
        if job.get("status") != "completed" or job.get("conclusion") != "success":
            continue
        job_id = job.get("id")
        if not isinstance(job_id, int) or job_id <= 0:
            raise ProvenanceUnavailable("the successful platform bake has no usable job id")
        key = job_id, run_number
        if key in receipts:
            sources.add(receipts[key])
            continue
        body = fetch(f"/repos/{CORE_REPO}/actions/jobs/{job_id}/logs")
        if not isinstance(body, str):
            raise ProvenanceUnavailable(f"platform-bake job {job_id} returned no text log")
        records = FINAL_BAKE_RECEIPT.findall(body)
        if len(records) != 1:
            raise ProvenanceUnavailable(
                f"platform-bake job {job_id} has {len(records)} final publication receipts; expected one")
        fields = receipt_fields(records[0])
        if fields is None:
            raise ProvenanceUnavailable(f"platform-bake job {job_id} has a malformed final receipt")
        refusal = receipt_refusal(fields, run_number)
        if refusal is not None:
            raise ProvenanceUnavailable(
                f"platform-bake job {job_id} has an incomplete or inconsistent final publication "
                f"receipt: {refusal}")
        sha = fields["source-sha"]
        release = match_set_name(fields["release"])
        version = release.group(1)
        # The receipt NAMES its release — keep that spelling rather than re-composing it from the
        # line, which cannot tell the withdrawn slip's `3.1.0-ci.<n>` from `3.1.<n>`.
        receipt = PublicationSource(sha, version, canonical_set_name(fields["release"]))
        if receipt_superseded(fields):
            # Not cached: a cached receipt reads as a publication that is a candidate.
            superseded.append(job_id)
        else:
            receipts[job_id, run_number] = receipt
        sources.add(receipt)
    # 🚨 ZERO AND TWO ARE DIFFERENT SENTENCES (#4242). This said "successful platform bakes
    # disagree on source/release (found 0 distinct receipts)" for a run that has NO successful
    # platform bake at all — an ABSENCE reported in the vocabulary of a DISAGREEMENT. `choose`
    # never asks about such a run (it skips an unsealed one first), but anything that probes runs
    # directly does, and on 2026-09-13 that sentence was read off eleven ordinary non-publishing
    # runs and reported as a fleet-wide bake defect. Measured the same day over main-cd 8505–8531:
    # 20 of 27 runs are unsealed and answer this, while ALL SEVEN sealed runs are attributable and
    # NONE disagrees. Saying which of the two states it is costs one branch.
    if not sources:
        raise ProvenanceUnavailable(
            "this run published nothing: it has no SUCCESSFUL platform bake, so there is no "
            "publication receipt to read. That is the ordinary shape of a main-cd run that did not "
            "publish — it is not a disagreement, and not a bake defect")
    if len(sources) > 1:
        raise ProvenanceUnavailable(
            f"successful platform bakes DISAGREE on source/release — {len(sources)} distinct "
            "receipts in one run, where every leg must name the same source and release: "
            + "; ".join(sorted(f"{s.sha[:9]}/{s.set_name}" for s in sources)))
    if superseded:
        raise SupersededPublication(
            f"platform-bake job {', '.join(map(str, superseded))} sealed nothing: every target already "
            "held a NEWER publication (superseded) — a valid no-op, and not a candidate set",
            next(iter(sources)))
    return next(iter(sources))


def attribution_of(fetch: Fetch, jobs: list[dict], run_number: int,
                   receipts: dict[tuple[int, int], PublicationSource]
                   ) -> tuple[PublicationSource | None, ProvenanceUnavailable | None]:
    """`publication_source` as a VALUE rather than a raise — exactly one of the two is set.

    🚨 Why this exists at all (#4780): under `--verify-source` a sha freeze has to be tested against
    the RECEIPT's source-sha, which means the attribution must be read BEFORE the decisions the
    freeze governs — while a run that cannot produce a receipt must not abort the scan there, since
    measured on live core CD (2026-09-13) eleven of the newest fourteen main-cd runs cannot produce
    one and almost none of them is the frozen run. A caller therefore needs to *hold* the failure
    and decide later, which an exception crossing two decision points cannot express. The caller
    memoizes the pair, so the receipt is fetched once per run however many times it is consulted.
    """
    try:
        return publication_source(fetch, jobs, run_number, receipts), None
    except ProvenanceUnavailable as error:
        return None, error


# ──────────────── WHAT THIS REPO'S OWN `main` HAS ALREADY PASSED ON (#3842 → Roland, 2026-09-12)
#
# 🚨 A PULL REQUEST RESOLVES THE NEWEST SEALED SET **THAT `main` HAS ALREADY PASSED**, not simply
# the newest sealed set. The failure mode is the whole point of the rule: when core seals a set
# that regresses this repo, `main` goes red on it and **every open pull request keeps building on
# the last set main passed**. Before this, one such set reddened every open PR at once, for a
# reason no author's diff could reach — measured four times in 24 h, 91 PR-hours exposed
# (Hosting/PullRequestDrain.md).
#
# The evidence is each run's OWN answer, not a second bookkeeping mechanism: every run publishes
# `::notice title=Platform for this run::<set> — core <sha9>` from `write_outputs` below, and an
# annotation survives with its check run. So the ceiling is read back from the newest SUCCESSFUL
# push runs of this repo's ci.yml on main. A run whose annotation cannot be read is SKIPPED and
# said so — never treated as "main passed nothing".
# 🚨 The constants live with the ceiling reader below, and ONLY there. This block used to repeat
# them here, where the later definitions silently overrode it — including a NARROWER `NOTICE_SET`
# that would not have matched a prerelease set name had the order ever flipped. An edit made to a
# definition that never runs is the trap; there is one definition now.


# ───── OPTIONAL: what the CALLING repo's own `main` has already passed on (#3842, #4171) ─────
#
# 🚨 OFF UNLESS ASKED. Nothing below runs without `--passed-on-main` or `--passed-ceiling`, and
# `choose(..., passed_ceiling=None)` — every caller that does not pass one — takes exactly the
# path it took before this existed. That is the whole shape of the option: this lives in the
# canonical so a repository that wants the rule does not have to FORK the resolver to get it
# (MeshWeaver#4171 — a vendored copy that drifts is named by `check-resolver-copy.py`, and "a
# deliberate difference belongs in the canonical as an option, never in a fork").
#
# 🚨 What the rule IS. A pull request resolves the newest sealed set **that this repository's
# `main` has already passed on**, not simply the newest sealed set. The failure mode is the point:
# when core seals a set that regresses the repository, `main` goes red on it and every open pull
# request keeps building on the last set main passed. Before it, one such set reddened every open
# PR at once, for a reason no author's diff could reach — measured four times in 24 h, 91 PR-hours
# exposed (MeshWeaver.Plugins, Hosting/PullRequestDrain.md).
#
# The evidence is each run's OWN answer, not a second bookkeeping mechanism: `emit` below publishes
# `::notice title=Platform for this run::<set> — core <sha9>` on every run, and an annotation
# survives with its check run. So the ceiling is read back from the newest SUCCESSFUL push runs of
# the repository's own CD workflow on main. A run whose annotation cannot be read is SKIPPED and
# said so — never read as "main passed nothing", which would silently take the newest set again.
SATELLITE_CD_WORKFLOW = "ci.yml"
MAIN_RUNS_EXAMINED = 12          # ~a day of merges; deep enough to survive a red patch on main
# How the page is READ so that `MAIN_RUNS_EXAMINED` runs actually survive the event filter below.
# The page is deliberately wider than the limit (most main runs vouch, so one page is normally
# enough and the extra costs nothing), and the page count is a bound, not a target.
MAIN_PAGE_SIZE = 50
MAIN_PAGES_EXAMINED = 3
# 🚨 EVERY main run that goes through the FULL gate set vouches, not `push` alone. The daily poll,
# the release dispatch and a manual dispatch never NARROW what they build (node-repo invariant #9:
# a publishing or release-follow trigger builds EVERYTHING), and each publishes the same verdict
# annotation this reader parses — so a green one of them IS "main has passed on this set". Filtering
# to `push` made the ceiling only as fresh as the last MERGE: a repository whose main is quiet for a
# day kept every pull request on a day-old set, even though its own daily poll had passed on a newer
# one. It does NOT rescue a RED main, and must not: a red main is exactly when the ceiling has to
# hold (MeshWeaver.Plugins#1947).
MAIN_EVENTS_THAT_VOUCH = ("push", "repository_dispatch", "schedule", "workflow_dispatch")
PLATFORM_REF_JOB = "Resolve the released platform"
# 🚨 THE WALK BACK OVER ATTEMPTS IS BOUNDED, like every other walk this module makes. Each attempt
# consulted costs a jobs read AND an annotations read, and `run_attempt` has no ceiling of its own,
# so an unbounded walk spends its budget exactly during the incident that made someone re-run those
# runs. Four is deep enough for the case that licensed the fallback at all — one partial re-run
# after a flake, occasionally two — and a truncation is SAID rather than passed off as an answer.
CEILING_ATTEMPTS_WALKED = 4
NOTICE_TITLE = "Platform for this run"
NOTICE_SET = re.compile(r"(\d+\.\d+\.\d+[0-9A-Za-z.\-]*)[.-]ci\.(\d+)")


# ───── THE FLOOR: the oldest set this TREE can compile against (MeshWeaver.Plugins#1826) ─────
#
# 🚨 A CEILING AND A FREEZE ARE NOT ENOUGH. The ceiling says which set is VOUCHED; the freeze says
# which set to TAKE. Neither says which sets this repository's own source can still COMPILE against,
# and that is a third, independent fact — one the repository learns the moment it adopts a symbol
# from a newer platform set.
#
# Measured (Plugins#1821): `src/Memex.LocalMesh` adopted core's `OperationSentinel`. Its pull request
# compiled clean and merged, because `MW_PLATFORM_REF` was frozen to `3.0.0-ci.8506`, a set carrying
# the type. The freeze was then lifted — a repo VARIABLE edit, no gate, no diff — and the resolver
# fell back to its ceiling `3.0.0-ci.8492`, fifty newer sealed sets passed over. Every open pull
# request went red on `CS0103: The name 'OperationSentinel' does not exist in the current context`,
# a fault none of their diffs could reach.
#
# The floor makes that fact DECLARED, in a file that moves in the diff that needs it, so the
# adoption and the requirement land together. It binds EVERY path, a freeze included: a freeze is an
# instruction about WHICH of the sets that can build this tree to take, and it cannot make an older
# set carry a symbol that set does not have. Resolving below the floor has exactly one outcome, a
# compile error in a file nobody touched — so this refuses early, naming the set, the floor, the
# reason and the one way down (remove the adoption and lower the floor in the same commit).
#
# An ABSENT declaration is no floor at all — the other five vendored copies carry no such file and
# are unaffected. A MALFORMED one is refused, never read as "no floor": a declaration the reader
# silently ignores is a guard that passes having checked nothing.
#
# 🚨 THE BOUNDARY IS DELIBERATE: the floor binds `main()`, which is every CI resolution (all four
# `ci.yml` call sites, the freeze path and the kept-baseline path alike). It does NOT bind
# `fetch-refs.py`, which calls `choose` directly for local tooling — and that is not a hole, it is
# the shape of the defect: `fetch-refs` takes the NEWEST sealed set with no ceiling and no freeze,
# so it has no mechanism to resolve backwards past an adoption. Extending it there needs its own
# fixtures (its cases resolve `3.0.0-ci.8207`, below the real floor) and buys nothing this issue is
# about. Written down so the next reader does not have to guess whether it was considered.
PLATFORM_FLOOR_BASENAME = "platform-floor.json"
# How the file is NAMED in diagnostics — the path a reader of a satellite repository will type.
PLATFORM_FLOOR_FILE = "scripts/" + PLATFORM_FLOOR_BASENAME


def read_floor_text(text: str | None) -> tuple[int | None, str]:
    """`(minimum core-CD run number, why)` from the declaration's text; `(None, "")` if absent."""
    if text is None:
        return None, ""
    try:
        doc = json.loads(text)
    except ValueError as error:
        raise ResolutionError(f"{PLATFORM_FLOOR_FILE} is not readable JSON ({error}). A floor this "
                              "script cannot parse is NOT 'no floor'; fix or delete the file.")
    minimum = doc.get("minimum") if isinstance(doc, dict) else None
    because = doc.get("because") if isinstance(doc, dict) else None
    if not isinstance(minimum, int) or isinstance(minimum, bool):
        raise ResolutionError(f"{PLATFORM_FLOOR_FILE} must carry an integer `minimum` (the oldest "
                              f"core-CD run number this tree compiles against); got {minimum!r}.")
    if not isinstance(because, str) or not because.strip():
        raise ResolutionError(f"{PLATFORM_FLOOR_FILE} must carry a non-empty `because` naming what "
                              "the tree adopted. A floor with no reason cannot be lowered safely "
                              "by anyone who did not raise it.")
    return minimum, because.strip()


def read_floor(path: str) -> tuple[int | None, str]:
    try:
        with open(path, encoding="utf-8") as handle:
            return read_floor_text(handle.read())
    except FileNotFoundError:
        return None, ""


def current_floor() -> tuple[int | None, str]:
    """This repository's declared floor. The ONE seam — there is deliberately no flag and no
    environment variable to point it elsewhere, because either would be a way to resolve below the
    floor without changing the file that states it."""
    # BESIDE THE RESOLVER, explicitly — not derived from the repository root. The canonical lives
    # at `.github/scripts/` in the platform and at `scripts/` in every repository that vendors it,
    # and a root-relative path would have to be right for both. A sibling is right for both by
    # construction, and stays right if either layout moves.
    return read_floor(os.path.join(os.path.dirname(os.path.abspath(__file__)), PLATFORM_FLOOR_BASENAME))


def floor_refusal(floor: tuple[int | None, str], set_name: str, run_number: int) -> str | None:
    """The refusal text when `set_name` is below the declared floor, else None."""
    minimum, because = floor
    if minimum is None or run_number >= minimum:
        return None
    return (f"{set_name} is core CD #{run_number}, BELOW the floor #{minimum} this repository "
            f"declares in {PLATFORM_FLOOR_FILE}.\n"
            f"Why the floor exists: {because}\n"
            "Resolving below it compiles this tree against a set that does not carry a symbol the "
            "tree has already adopted, which reds every open pull request on a fault no author's "
            "diff can reach (MeshWeaver.Plugins#1821 — 50 newer sets were passed over and every "
            "open PR failed on one CS0103).\n"
            "A freeze does NOT exempt it: a freeze chooses among the sets that can build this tree; "
            "it cannot make an older set carry a symbol that set does not have.\n"
            f"To go below deliberately, remove the adoption and lower `minimum` in "
            f"{PLATFORM_FLOOR_FILE} in the SAME commit.")


class Ceiling(NamedTuple):
    """What the ceiling reader established, and what to print when it established nothing.

    `refusal` is EMPTY whenever the caller may proceed — a ceiling was read, or a freeze skipped the
    ceiling entirely. A non-empty `refusal` is the WHOLE red text, remedy-ordered (`ceiling_refusal`
    below); it is the only thing the annotation carries, because the per-run `notes` belong in the
    log above it and not in the sentence a reader acts on."""
    number: int | None
    notes: list[str]
    refusal: str = ""


class CeilingEvidence(NamedTuple):
    """Everything the reader SAW while failing to establish a ceiling.

    Every field comes from the ONE listing call and the job reads that followed it. Nothing here is
    re-read to write a message: the refusal explains the read it already made, and the test that
    would falsify it is handed to the READER, never performed by the resolver (a gate that decides
    its own input must be wrong and asks again is a gate testing its own inputs)."""
    repo: str
    listed: int                  # rows the listing returned, before the vouching-event filter
    total: int | None            # the listing's own `total_count`, when it sent one
    examined: int                # rows left after that filter — the runs actually read
    newest_created: str          # `created_at` of the NEWEST row examined ("" when there is none)
    newest_id: int | None
    newest_url: str
    age_hours: float | None      # of `newest_created`, at the moment of the refusal
    predating: int               # examined rows carrying no `Resolve the released platform` job
    unreadable: int              # examined rows whose annotations GitHub would not serve
    silent: int                  # rows that carried the job and published NO notice at all
    ambiguous: int               # rows that published two different sets under the notice title
    # 🚨 SEPARATE FROM `silent`, and the separation is the point (Copilot review on a
    # vendored copy). A run that PUBLISHED a notice whose message names no set has answered —
    # the fault is a malformed notice or a schema change that moved the set out of the message, and
    # the remedy is to look at that notice. Counted as `silent` it was reported as a run that
    # "published no notice", which is the opposite of true and sends the reader to fix `main` when
    # main is doing its job. #4493 split the two per-run NOTES; the aggregate kept conflating them,
    # so the refusal contradicted the note three lines above it.
    unparseable: int             # rows whose notice was PRESENT and named no parseable set


def _ago(hours: float | None) -> str:
    if hours is None:
        return "age unknown"
    if hours < 48:
        return f"{hours:.0f} h ago"
    return f"{hours / 24:.0f} days ago"


REMEDY_MARK = re.compile(r"^ *(\d+) · ", re.MULTILINE)


def remedy_blocks(text: str) -> list[str]:
    """The refusal's numbered remedies, in the order a reader meets them."""
    marks = list(REMEDY_MARK.finditer(text))
    return [text[mark.start():(marks[index + 1].start() if index + 1 < len(marks) else len(text))]
            for index, mark in enumerate(marks)]


def misdirects_to_main(text: str) -> bool:
    """True when a refusal tells the reader to FIX MAIN without the evidence that implicates main.

    🚨 This is the defect MeshWeaver#4664 measured, not a style rule. The refusal below has TWO
    causes with different remedies — GitHub served this call a stale run listing, or main really
    published no passing run — and the old text put `Fix main` LAST, as the closing instruction,
    with the stale-listing sentence buried mid-paragraph behind twelve skip notes. Three readers
    met it; two spent their time on main; the third reported that no pull request in the repository
    could resolve a set while four were resolving one in the same minutes.

    So a "fix main" instruction is only ever legitimate INSIDE a remedy that carries what makes
    main the suspect: `ONLY IF` (the listing test came first and could still fall the other way) or
    `DID carry` (runs that really do carry the reporting job and still named no set). A refusal with
    no numbered remedies at all is the old paragraph shape and is rejected outright. The control
    that proves this predicate bites is `MEASURED_MISDIRECTION` in the self-test: the literal text
    this file produced on 2026-09-17, which it must reject."""
    blocks = remedy_blocks(text)
    if not blocks:
        # No ordered remedies at all — the paragraph shape. Any "fix main" in it is unguarded.
        return "fix main" in text.lower()
    first = REMEDY_MARK.search(text)
    if "fix main" in text[:first.start() if first else 0].lower():
        return True          # said before ANY remedy, so before any test that could falsify it
    blaming = [block for block in blocks if "fix main" in block.lower()]
    return not all(_cites_why_main(block) for block in blaming)


def _cites_why_main(block: str) -> bool:
    """Does this remedy carry what makes `main` the suspect?

    🚨 A `DID carry` claim over ZERO runs is not evidence, it is the same misdirection wearing the
    marker (Copilot review on #4681): a mixed page can leave every row unread and still produce the
    sentence. So the count is read, not just the phrase."""
    low = block.lower()
    if "only if" in low:
        return True
    return "did carry" in low and not re.search(r"\b0 of the\b", low)


def ceiling_refusal(evidence: CeilingEvidence) -> str:
    """The RED text for a ceiling that could not be established — evidence first, remedies ordered.

    🚨 THE ORDER IS THE FIX (MeshWeaver#4664). Two conditions produce this refusal and they have
    different remedies, so the message leads with the one the evidence points at and marks the other
    conditional. The discriminator is STRUCTURAL and carries no clock: a page whose every row
    predates the job that publishes the verdict cannot have been read for its content at all, while
    a page whose rows DO carry that job is main answering for itself. No threshold was added for
    this — a bound picked to sort two messages would be a bound nobody could ever tune, and it
    would eventually flip the wording on a quiet-but-healthy repository."""
    ev = evidence
    runs_url = (f"https://github.com/{ev.repo}/actions/workflows/{SATELLITE_CD_WORKFLOW}"
                "?query=branch%3Amain+is%3Asuccess")
    counted = [f"{ev.examined} successful `{SATELLITE_CD_WORKFLOW}` run(s) on {ev.repo} main "
               f"({'/'.join(MAIN_EVENTS_THAT_VOUCH)}) examined, from {ev.listed} row(s) listed"
               + (f" of {ev.total} the listing declares" if ev.total is not None else "")]
    if ev.newest_created:
        counted.append(f"newest examined: run {ev.newest_id}, created {ev.newest_created} "
                       f"({_ago(ev.age_hours)}) — {ev.newest_url}")
    if ev.predating:
        counted.append(f"{ev.predating} carried no `{PLATFORM_REF_JOB}` job at all — they predate "
                       "it, so not one of them COULD name a set")
    if ev.silent:
        counted.append(f"{ev.silent} DID carry that job and published no `{NOTICE_TITLE}` notice")
    if ev.unparseable:
        counted.append(f"{ev.unparseable} DID publish a `{NOTICE_TITLE}` notice that names no set "
                       f"this reader can parse — present, not absent: read the notice itself")
    if ev.ambiguous:
        counted.append(f"{ev.ambiguous} DID carry it and published two different sets under "
                       f"`{NOTICE_TITLE}` — unreadable, skipped")
    if ev.unreadable:
        counted.append(f"{ev.unreadable} had annotations GitHub would not serve")
    if ev.listed == 0 and (ev.total or 0) > 0:
        counted.append(f"🚨 the page returned NO rows while declaring total_count={ev.total} — it "
                       "contradicts itself, which is a bad read and not an empty history")

    probe = (f"If ANY successful run there is NEWER than {ev.newest_created}"
             if ev.newest_created else "If ANY successful run is listed there at all")
    listing_test = (
        f"TEST THE LISTING — one click, and it is the cause measured three times.\n"
        f"    Open {runs_url}\n"
        f"    {probe}, GitHub served THIS CALL a stale page:\n"
        f"    main is fine, and nothing about main needs fixing. Measured 2026-09-14 "
        f"(MeshWeaver.Plugins\n"
        f"    run 34822109263, a page 26 days old) and 2026-09-17 (MeshWeaver.Plugins PR #2038, a "
        f"page\n"
        f"    five weeks old, while four other pull requests resolved a set in the same minutes).\n"
        f"    REMEDY: make it read again — `Re-run all jobs` on this run, or push an empty commit.\n"
        f"    Re-run the WHOLE run, not just the failed jobs: a failed-jobs re-run can hand a later "
        f"job\n"
        f"    the earlier attempt's artefacts (MeshWeaver#4303). The resolver does NOT re-read by "
        f"itself —\n"
        f"    a run listing is its INPUT, and a gate never tests its own inputs.")
    # 🚨 THE TEST IS "WAS ANY EVIDENCE ABOUT MAIN READ AT ALL", not "which single skip reason
    # covered the whole page" (Copilot review on #4681). Counting `predating == examined` and
    # `unreadable == examined` separately left a MIXED page — 6 rows predating the job, 6 whose
    # annotations GitHub refused — leading with `main` while naming ZERO runs that could implicate
    # it. Only a row that CARRIED the reporting job and still named no set says anything about
    # main; where there is none, the listing leads.
    answered_about_main = ev.silent + ev.unparseable + ev.ambiguous
    listing_first = answered_about_main == 0
    if listing_first:
        remedies = [
            listing_test,
            (f"ONLY IF that is really main's newest success — nothing newer is listed — has main "
             f"published\n"
             f"    nothing that names a set. Then it IS main: main is red, or this repository has "
             f"not yet\n"
             f"    merged the `{PLATFORM_REF_JOB}` job that publishes the verdict. Fix main."),
        ]
    else:
        remedies = [
            (f"MAIN'S OWN ANSWER — {answered_about_main} of the {ev.examined} run(s) examined "
             f"DID carry the\n"
             f"    `{PLATFORM_REF_JOB}` job and still named no set this reader can use. That is "
             f"main's own\n"
             f"    answer and not a reading fault: open the newest ({ev.newest_url}) and read what "
             f"its\n"
             f"    `{NOTICE_TITLE}` notice says. Fix main."),
            (f"IF THAT LOOKS WRONG, test the listing too: open {runs_url}\n"
             f"    If a successful run there is NEWER than {ev.newest_created}, this call was "
             f"served a stale page\n"
             f"    instead — `Re-run all jobs`, or push an empty commit (measured three times, "
             f"MeshWeaver#4664).\n"
             f"    The resolver does not re-read by itself: a gate never tests its own inputs."),
        ]
    remedies.append(
        "TO PROCEED WITHOUT EITHER: set the repository VARIABLE MW_PLATFORM_REF to one set "
        "(`X.Y.Z-ci.N`\n"
        "    or a core sha). A freeze overrides the ceiling — it is an instruction for an incident, "
        "not a\n"
        "    way around a red main.")
    ordered = "\n".join(f"  {index} · {block}" for index, block in enumerate(remedies, start=1))
    return (
        f"this run follows `main` (--passed-on-main): it resolves the newest sealed platform set "
        f"that\n{ev.repo} `main` has ALREADY PASSED on, and no run naming one could be READ.\n"
        f"\n"
        f"🚨 TWO DIFFERENT THINGS PRODUCE THIS RED and they have different remedies — GitHub served "
        f"this\ncall a stale run listing (per call, measured three times), or main really has passed "
        f"nothing\nthat names a set. The evidence decides which; the remedies are ordered by what it "
        f"says.\n"
        f"\n"
        f"WHAT WAS READ (one call, no re-read):\n"
        + "".join(f"  · {line}\n" for line in counted)
        + f"\n{ordered}\n"
        f"\nNOT AN OPTION: falling back to the newest sealed set. That is what reddened every open "
        f"pull\nrequest at once, and it is the reason this rule exists.")


def ceiling_for(fetch: Fetch, repo: str, freeze: str | None,
                log: Callable[[str], None] = print,
                branch: str = DELIVERY_LINES[DEFAULT_LINE]) -> Ceiling:
    """The ceiling for a run that asked to follow its own main, or the red text that says why not.

    🚨 A FREEZE OVERRIDES THE CEILING, INCLUDING AN UNREADABLE ONE. `MW_PLATFORM_REF` is an
    instruction for an incident — a bisect, an upstream outage — and the likeliest moment to need
    it is precisely when `main` is red and has passed nothing recently. Computing the ceiling first
    and refusing on it would take the freeze away exactly then, so a freeze skips the ceiling
    entirely rather than being checked against it.
    """
    if freeze:
        return Ceiling(None, [f"freeze {freeze} overrides the main ceiling — not consulted"], "")
    return main_passed_ceiling(fetch, repo, log=log, branch=branch)


# ─────────── A STALE MAIN-RUNS LISTING IS PROVEN, RE-READ, THEN REFUSED (#4433's second listing) ───────────
# The ceiling reads `ci.yml/runs?branch=main&status=success`, and GitHub serves THAT filtered listing
# from a stale snapshot too. Measured 2026-09-23 on MeshWeaver.Plugins PR #2307, run 35830062164:
# page 1's newest vouching run was 35587322366 (created 2026-09-21T10:10Z, set 9081) while `main` had
# green, annotated runs 35822711093 (05:30Z) and 35821116466 (05:07Z) on set 9218 and ~15 more since
# 09-21. The ceiling resolved 9081 SILENTLY — no refusal, because a stale page that still carries
# SOME annotated run is indistinguishable from a quiet main by anything on the page itself — and the
# build then failed CS0246 on a core type newer than 9081 that main had used for two days. The same
# script, run by hand minutes later, printed 9218.
#
# 🚨 THE DISCRIMINATOR IS A FACT, NOT AN AGE. A red or quiet `main` legitimately keeps an OLD
# ceiling, so "the newest row is old" proves nothing and is never used. What IS proof: the SAME
# workflow's UNFILTERED `branch=main` listing — a different query — shows a run that is COMPLETED,
# concluded `success`, on `main`, of a vouching event, and NEWER (a higher run id; ids are
# allocated monotonically) than every row the `status=success` page returned. Such a run satisfies
# every filter of the filtered query, so a fresh page 1 of it MUST contain it; one that does not is a
# read inconsistency and nothing else. It is the ceiling-side analogue of `ceiling_shortfall`.
#
# What the witness canNOT do is prove FRESHNESS: if the unfiltered listing is stale too (or its
# page 1 is all queued runs) it simply finds no witness and the filtered page is used as served —
# the pre-guard behaviour, stated in a note. A probe that fails to READ is likewise not evidence of
# staleness, so it is NOTED and never refused on; refusing there would be refusing without proof.
def main_listing_witness(fetch: Fetch, repo: str, listed: list[dict],
                         branch: str) -> tuple[dict | None, str]:
    """A run PROVING the filtered main listing stale (or None), and one note saying what the probe saw."""
    try:
        data = fetch(f"/repos/{repo}/actions/workflows/{SATELLITE_CD_WORKFLOW}/runs"
                     f"?branch={branch}&per_page={MAIN_PAGE_SIZE}&page=1")
    except ResolutionError as error:
        return None, (f"staleness probe: the UNFILTERED {SATELLITE_CD_WORKFLOW} listing on {repo} "
                      f"{branch} could not be read ({error}) — the `status=success` page is used as "
                      "served, NOT checked against it")
    probe = list(data.get("workflow_runs") or [])
    newest_listed = max((int(r["id"]) for r in listed if r.get("id") is not None), default=None)
    witnesses = [r for r in probe
                 if r.get("id") is not None
                 and r.get("head_branch") == branch
                 and r.get("status") == "completed"
                 and r.get("conclusion") == "success"
                 and str(r.get("event") or "") in MAIN_EVENTS_THAT_VOUCH
                 and (newest_listed is None or int(r["id"]) > newest_listed)]
    if not witnesses:
        return None, (f"staleness probe: the unfiltered listing's page 1 ({len(probe)} row(s)) holds "
                      f"no completed-success vouching main run newer than the filtered page's "
                      f"newest ({newest_listed if newest_listed is not None else 'none'}) — nothing "
                      "proves the page stale")
    witness = max(witnesses, key=lambda r: int(r["id"]))
    return witness, ""


def main_listing_staleness(witness: dict, listed: list[dict]) -> str:
    """Why the filtered page cannot be the newest — the witness and the page's newest row, by id and date."""
    newest = max((r for r in listed if r.get("id") is not None),
                 key=lambda r: int(r["id"]), default=None)
    page = (f"the filtered page's newest row, run {int(newest['id'])} (created "
            f"{newest.get('created_at') or '?'})" if newest is not None
            else "the filtered page, which came back EMPTY")
    return (f"the UNFILTERED listing shows main run {int(witness['id'])} "
            f"({witness.get('event')}, created {witness.get('created_at') or '?'}, "
            f"{witness.get('html_url') or 'no url'}) COMPLETED `success`, newer than {page}; a run "
            "that satisfies every filter of the query cannot be missing from a fresh page 1 of it")


def main_listing_refusal(repo: str, why: str, rereads: int,
                         branch: str = DELIVERY_LINES[DEFAULT_LINE]) -> str:
    """The red text for a filtered main listing still provably stale after the bounded re-reads.

    🚨 IT BEGINS WITH THE #4433 SENTENCE PREFIX, BYTE FOR BYTE (`GitHub served a STALE run listing
    (MeshWeaver#4433): page 1 of `). MeshWeaver.Plugins' transient-retry steward keys its run-void
    signature on exactly that prefix, so this refusal is recognised as the known transient it is and
    the run is re-run in full, instead of 17 cascade reds being classified as unproven."""
    seconds = sum(STALE_REREAD_BACKOFF_SECONDS * n for n in range(1, rereads + 1))
    return (f"GitHub served a STALE run listing (MeshWeaver#4433): page 1 of {SATELLITE_CD_WORKFLOW} "
            f"runs on {repo} {branch} (`status=success`) cannot be the newest — {why}. Resolving the "
            "ceiling from it would hold this run on a set `main` has long since passed beyond, "
            "SILENTLY (measured 2026-09-23: MeshWeaver.Plugins PR #2307 took set 9081 while main had "
            "passed on 9218, and its build failed CS0246 on a core type newer than 9081). "
            f"The page was re-read {rereads} time(s) over ~{seconds:.0f}s and the witness run was "
            "missing from it every time; each re-read is logged above. Re-run the WHOLE run "
            "(MeshWeaver#4303); this red is the harmless answer and a silently old ceiling is not.")


def main_passed_ceiling(fetch: Fetch, repo: str, limit: int = MAIN_RUNS_EXAMINED,
                        log: Callable[[str], None] = print,
                        now: Callable[[], float] = time.time,
                        sleep: Callable[[float], None] = time.sleep,
                        branch: str = DELIVERY_LINES[DEFAULT_LINE]) -> Ceiling:
    """The highest core-CD run number this repo's main has PASSED on, one note per run examined.

    `branch` — the CALLING repository's branch that vouches (its `main` by default). `main()` passes
    the served line's declared `satelliteRef` (`main3` for the v3 line), or `--passed-on-branch`, so
    the ceiling is read from the dependent branch that builds against the SAME line it resolves.

    `Ceiling.number is None` means it could not be established from the newest `limit` successful
    main runs — which is a RED verdict for the caller, never a licence to take the newest sealed
    set: that silent fallback would put every pull request back on an unvouched set, which is
    exactly what this rule exists to prevent. The red text itself is `Ceiling.refusal`.
    """
    notes: list[str] = []
    best: int | None = None
    predating = unreadable_runs = silent = ambiguous = unparseable = 0
    # The event filter is applied HERE, not in the query: the API takes ONE event, and every event
    # in MAIN_EVENTS_THAT_VOUCH counts. `branch=main` already excludes pull-request and merge-queue
    # runs; the filter says so anyway, because a run that did not go through the full gate set must
    # never vouch for a platform set.
    #
    # 🚨 SO THE PAGE MUST BE READ UNTIL `limit` runs SURVIVE THE FILTER, not once. Asking for
    # `per_page={limit}` and then filtering was a silent under-read: every non-vouching run on the
    # page consumed one of the twelve slots, so a page carrying enough of them yields fewer examined
    # runs than intended — and, in the limit, NONE, which this function reports as "main has
    # published no passing run to follow". That refusal is a RED on every satellite pull request,
    # and it would be describing the page's composition rather than main's state. Filtering in the
    # query cannot fix it either, because the API takes one event and four of them vouch.
    listed: list[dict] = []
    runs: list[dict] = []
    total = None
    exhausted = False
    # 🚨 A PROVABLY STALE PAGE IS RE-READ, THEN REFUSED — never resolved from (see
    # `main_listing_witness`). Only a WITNESS run licenses a re-read: without one this is the single
    # read it always was, so a red or quiet `main` keeps its old ceiling exactly as before.
    rereads = 0
    proven: dict | None = None
    while True:
        listed, runs, total, exhausted = [], [], None, False
        for page in range(1, MAIN_PAGES_EXAMINED + 1):
            # 🚨 THE LISTING IS READ INSIDE THE REFUSAL (Copilot review on MeshWeaver.SocialMedia#186).
            # Every per-run read below already turns a `ResolutionError` into a SKIP with a named
            # reason. This one did not — and it is the FIRST call the option makes, so a GitHub failure
            # here left `main()` as an uncaught traceback: no `::error`, no step summary, and no sentence
            # saying whether `main` had passed nothing or GitHub had simply not answered. Those are
            # opposite remedies, and the option whose entire purpose is to fail with a NAMED red verdict
            # failed with a stack trace instead.
            #
            # The page loop gives the two cases their own answers, and the distinction is the one this
            # function was just taught to make: page 1 failing means NOTHING was read, which is a
            # refusal naming the listing. A LATER page failing means the read stopped early with rows
            # already in hand — which `exhausted` stays False for, so it falls through to the
            # "not an exhaustion condition" note rather than being reported as main's state.
            try:
                data = fetch(f"/repos/{repo}/actions/workflows/{SATELLITE_CD_WORKFLOW}/runs"
                             f"?branch={branch}&status=success&per_page={MAIN_PAGE_SIZE}&page={page}")
            except ResolutionError as error:
                if page == 1:
                    notes.append(f"the run listing for {repo} {branch} could not be read: {error}")
                    return Ceiling(None, notes, (
                        f"❌ WHICH SET {repo}'s `main` HAS PASSED COULD NOT BE READ — the run LISTING "
                        f"itself did not answer.\n"
                        f"    GitHub said: {error}\n"
                        f"    This is NOT evidence about main. Nothing was read, so nothing is known "
                        f"about what main\n"
                        f"    has passed — and taking the newest sealed set on a failed read is "
                        f"precisely what this rule\n"
                        f"    exists to prevent. The run is RED instead.\n"
                        f"    REMEDY: re-run this run. A listing read that failed is transient far more "
                        f"often than not;\n"
                        f"    re-run the WHOLE run, not just the failed jobs (MeshWeaver#4303). If it "
                        f"fails again with\n"
                        f"    the same status, check https://www.githubstatus.com/ before looking at "
                        f"this repository.\n"
                        f"    TO PROCEED WITHOUT EITHER: set the repository VARIABLE MW_PLATFORM_REF "
                        f"to one set (`X.Y.Z-ci.N`)."))
                notes.append(f"page {page} of the {repo} {branch} listing could not be read ({error}) — "
                             f"the read stopped there with {len(runs)} vouching run(s) already in hand")
                break
            if total is None:
                total = data.get("total_count")
            got = list(data.get("workflow_runs") or [])
            listed.extend(got)
            runs.extend(run for run in got
                        if str(run.get("event") or "push") in MAIN_EVENTS_THAT_VOUCH)
            # Enough have SURVIVED the filter, or the listing is genuinely exhausted — a short page, or
            # every row `total_count` promised already read.
            if len(runs) >= limit or len(got) < MAIN_PAGE_SIZE or (
                    isinstance(total, int) and len(listed) >= total):
                exhausted = True
                break
        # 🚨 ONCE PROVEN, THE PROOF STANDS UNTIL A POSITIVE FRESH READ RETIRES IT (Copilot review on
        # MeshWeaver#5495). Re-probing on every re-read would let an UNREADABLE probe — which proves
        # nothing, and so answers "no witness" — end the re-reads and resolve from a page that is
        # still the stale one. So the probe runs once; after that the page is settled only when it
        # CONTAINS a run at least as new as the witness, which is the fresh read itself.
        if proven is None:
            witness, probe_note = main_listing_witness(fetch, repo, listed, branch)
            if witness is None:
                notes.append(probe_note)
                break
            proven = witness
        else:
            newest_listed = max((int(r["id"]) for r in listed if r.get("id") is not None),
                                default=None)
            if newest_listed is not None and newest_listed >= int(proven["id"]):
                notes.append(f"the `status=success` page SETTLED after {rereads} re-read(s) — it "
                             f"now holds run {newest_listed}, at least as new as the witness "
                             f"{int(proven['id'])}; resolving from it")
                break
            witness = proven
        why_stale = main_listing_staleness(witness, listed)
        if rereads >= STALE_REREADS:
            notes.append(f"the {repo} {branch} listing is still provably stale after {rereads} "
                         f"re-read(s) — {why_stale}; refusing")
            return Ceiling(None, notes, main_listing_refusal(repo, why_stale, rereads, branch))
        rereads += 1
        wait = STALE_REREAD_BACKOFF_SECONDS * rereads
        log(f"  the {repo} {branch} listing is PROVABLY stale — {why_stale}. Re-reading it in "
            f"{wait:.0f}s ({rereads} of {STALE_REREADS})")
        notes.append(f"re-read {rereads} of {STALE_REREADS}: the `status=success` page was provably "
                     f"stale — {why_stale}")
        sleep(wait)
    runs = runs[:limit]
    # 🚨 THE BOUND IS NOT AN EXHAUSTION CONDITION, and saying otherwise would re-make the very bug
    # this function was just fixed for. If the page budget ran out while the listing still had rows,
    # "not enough vouching runs were FOUND" and "there are none" are different facts: the first is a
    # read that stopped early, the second is a statement about main. Reporting the first as the
    # second is how a bounded read becomes a false RED.
    if not exhausted and len(runs) < limit:
        notes.append(
            f"read {len(listed)} run(s) over {MAIN_PAGES_EXAMINED} page(s) of "
            f"{SATELLITE_CD_WORKFLOW} on {repo} {branch} and found {len(runs)} that vouch "
            f"({'/'.join(MAIN_EVENTS_THAT_VOUCH)}) — the listing was NOT exhausted, so this is a "
            "read that stopped early, not evidence that main has passed on nothing. Raise "
            "MAIN_PAGES_EXAMINED or MAIN_PAGE_SIZE if this recurs.")

    def evidence() -> CeilingEvidence:
        """The refusal's inputs — computed from what was ALREADY read, never from a second call."""
        stamped = [(stamp, run) for run in runs for stamp in [_created(run)] if stamp is not None]
        newest = max(stamped, key=lambda pair: pair[0])[1] if stamped else None
        created = str(newest.get("created_at") or "") if newest else ""
        run_id = int(newest["id"]) if newest and newest.get("id") is not None else None
        return CeilingEvidence(
            repo=repo, listed=len(listed),
            total=int(total) if isinstance(total, int) else None,
            examined=len(runs), newest_created=created, newest_id=run_id,
            newest_url=(str(newest.get("html_url") or "") if newest else "")
            or (f"https://github.com/{repo}/actions/runs/{run_id}" if run_id else ""),
            age_hours=((now() - _created(newest)) / 3600
                       if newest and _created(newest) is not None else None),
            predating=predating, unreadable=unreadable_runs, silent=silent,
            ambiguous=ambiguous, unparseable=unparseable)

    if not runs:
        notes.append(f"no successful run of {SATELLITE_CD_WORKFLOW} on {repo} {branch} "
                     f"({'/'.join(MAIN_EVENTS_THAT_VOUCH)}) in the newest {limit} — nothing to "
                     "read a passed set from")
        return Ceiling(None, notes, ceiling_refusal(evidence()))
    # 🚨 THE BOUND COUNTS RUNS, NOT NOTES (Copilot review, #4493). It used to read
    # `len(notes) >= limit`, which was a proxy for "runs examined" only while every run emitted
    # exactly one note. The attempt fallback below emits a SECOND note for the run it rescues, so
    # the proxy would stop the walk after as few as six runs of twelve — dropping up to half the
    # evidence and, because `best` is a max over the runs examined, answering with a LOWER ceiling
    # or a false RED. That is the very failure this function exists to prevent, so the counter is
    # now the thing it claims to be.
    examined = 0
    for run in runs:
        run_id = int(run["id"])
        examined += 1
        # 🚨 NEWEST ATTEMPT FIRST, then older ones (#4491). `/runs/{id}/jobs` serves the latest
        # attempt, and after a partial re-run every job of that attempt has a FRESH record — the
        # carried-over `Resolve the released platform` among them — with none of the annotations
        # the attempt that actually ran it published. Reading only the latest attempt therefore
        # loses the run's contribution to the ceiling while the run still reads `success`, and the
        # satellite then holds every pull request on an older set and says `main` has not passed on
        # the newer one, which is FALSE. Measured 2026-09-16 on MeshWeaver.Plugins: run 35073843357
        # resolved 3.0.0-ci.8721, died on an artifact-service 403, was re-run to success — attempt
        # 1's job carried the annotation, attempt 2's record for the same job carried zero.
        #
        # The NEWEST attempt that carries one wins, so a genuine re-resolution (a full re-run, or a
        # re-run OF this job) still decides; an older attempt is consulted only where the newer
        # record is silent, which is exactly the carried-over case.
        #
        # 🚨 AN UNREADABLE ATTEMPT IS NOT A SILENT ONE (Copilot review, #4493). Only a response
        # that came back and carried no matching annotation licenses the walk to an older attempt.
        # A read that FAILED proves nothing about what that attempt published — and the newer
        # attempt is exactly the one that may hold a genuine RE-RESOLUTION — so falling back on it
        # would publish an older attempt's stale verdict under a note asserting the newer one
        # carried none. That note would be false in the same way #4491's "main has not passed on
        # it yet" was false. So any unreadable attempt STOPS the walk and SKIPS the run, which is
        # this module's standing discipline: a run whose annotation cannot be read is skipped and
        # said so, never guessed at. `best` is a max over the other runs, so one unreadable run
        # costs a data point, never a wrong ceiling.
        attempt_rows: list[dict] | None = None
        searched = 0
        unreadable: str | None = None
        latest_attempt = max(1, int(run.get("run_attempt") or 1))
        floor_attempt = max(1, latest_attempt - CEILING_ATTEMPTS_WALKED + 1)
        for attempt in range(latest_attempt, floor_attempt - 1, -1):
            try:
                jobs_of = (run_jobs_of(fetch, repo, run_id) if attempt == latest_attempt
                           else run_jobs_of_attempt(fetch, repo, run_id, attempt))
            except ResolutionError as error:
                unreadable = f"attempt {attempt} jobs unreadable ({error})"
                break
            jobs = [j for j in jobs_of if j.get("name") == PLATFORM_REF_JOB]
            if not jobs:
                # 🚨 THE FALLBACK IS LICENSED BY A LOST ANNOTATION, NOT BY A MISSING JOB (Copilot
                # review, #4493). #4491's case is narrow and specific: the job IS present in the
                # latest attempt's records and its annotation list is EMPTY, because a partial
                # re-run re-created the record without it. A latest attempt that does not carry
                # the job at all is a different thing entirely — nothing establishes that this run
                # resolved a platform set, and an older attempt's annotation would be asserted on
                # its behalf. Skipping the run is what this reader did before #4491 and is still
                # right; only the empty-annotation case may walk backwards.
                if attempt == latest_attempt:
                    break
                continue
            searched += 1
            try:
                annotations = fetch(f"/repos/{repo}/check-runs/{int(jobs[0]['id'])}/annotations")
            except ResolutionError as error:
                unreadable = f"attempt {attempt} annotations unreadable ({error})"
                break
            candidate = (annotations if isinstance(annotations, list)
                         else annotations.get("annotations") or [])
            # 🚨 ANY NON-EMPTY LIST IS *THIS* ATTEMPT'S ANSWER (Copilot review on
            # MeshWeaver.Education#352, MeshWeaver.Reinsurance#221 and a third — one
            # finding against three vendored copies of this file). #4491's licence is a LOST
            # annotation: the record came back EMPTY because a partial re-run re-created it
            # carrying none. This guard asked instead whether any row matched our TITLE, which is
            # strictly broader — a latest attempt that published something ELSE (a `::warning`
            # from a step in the same job lands on the same check run) walked back too, and an
            # older attempt's set was published under a note asserting the newer attempt carried
            # none. That note is false in exactly the way #4491's own sentence was false, and the
            # ceiling it yields is STALE — the one outcome `--passed-on-main` exists to prevent.
            #
            # So the walk stops on ANY answer. Whether that answer NAMES a set is the next
            # branch's question, and it already has both sentences for it: present-but-unparseable
            # and absent (#4493). Only an EMPTY list is a lost record, and only it may look back.
            if candidate:
                attempt_rows = candidate
                if attempt != latest_attempt and any(
                        NOTICE_TITLE in str(row.get("title") or "") for row in candidate):
                    notes.append(
                        f"main run {run_id}: attempt {latest_attempt} carries no "
                        f"`{NOTICE_TITLE}` annotation (a partial re-run re-creates the record "
                        f"without it) — read from attempt {attempt}, which published one (#4491)")
                break
            if attempt == floor_attempt and floor_attempt > 1:
                # The truncation is SAID. A bounded search reported as an exhausted one is a
                # gate that passes having checked less than it claims, and `best` is a max over
                # the runs examined — so this run costs a data point, never a wrong ceiling.
                # 🚨 IT COUNTS WHAT IT READ, NOT THE RANGE IT WALKED (Copilot review on this PR).
                # An intermediate attempt carrying no matching job `continue`s WITHOUT touching
                # `searched`, so "attempts N..M all carry an EMPTY annotation list" could assert
                # emptiness for attempts that were never looked into. Saying more than was read is
                # the whole defect class this change exists to fix.
                notes.append(
                    f"main run {run_id}: the {searched} attempt(s) between {latest_attempt} and "
                    f"{floor_attempt} that carried a `{PLATFORM_REF_JOB}` job each returned an "
                    f"EMPTY annotation list — the walk back stopped after "
                    f"{CEILING_ATTEMPTS_WALKED} attempt(s) and this run is SKIPPED rather than "
                    f"read from an attempt {CEILING_ATTEMPTS_WALKED} re-runs old")
        # The unreadable branch is FIRST: with the walk stopping on the error, an unreadable latest
        # attempt also leaves `searched == 0`, and "no `Resolve the released platform` job" would
        # then be the wrong sentence for it — the job may well be there, we could not look.
        if unreadable is not None:
            unreadable_runs += 1
            notes.append(f"main run {run_id}: {unreadable} — skipped. An unreadable attempt is not "
                         "a silent one, so no older attempt is consulted for this run")
            continue
        if attempt_rows is None and searched == 0:
            predating += 1
            notes.append(f"main run {run_id}: no `{PLATFORM_REF_JOB}` job — skipped")
            continue
        rows = attempt_rows or []
        # 🚨 EVERY matching annotation is read, and DISAGREEMENT is a refusal (#1826). This used to
        # take the FIRST match and break — and the list it reads is one the job's own self-test
        # steps write into: `test-platform-resolution.py` went through `emit`, so its FIXTURE set
        # ids (`3.0.0-ci.8207 — core aaaaaaaaa`) were published under this very title. It answered
        # correctly only because the verdict happened to sort first, which the API does not promise
        # and which is not even emission order. Picking a different one of them is not the fix:
        # if a run publishes two different sets under the production title, its own verdict cannot
        # be told from a fixture, so the RUN is skipped and said. `best` is a max over the other
        # runs examined, so one poisoned run costs a data point, never a wrong ceiling.
        named = [number
                 for row in rows if NOTICE_TITLE in str(row.get("title") or "")
                 for number in [notice_set_number(str(row.get("message") or ""))] if number is not None]
        distinct = sorted(set(named))
        if len(distinct) > 1:
            ambiguous += 1
            notes.append(
                f"main run {run_id}: {len(distinct)} DIFFERENT sets published under "
                f"`{NOTICE_TITLE}` ({', '.join(f'#{n}' for n in distinct)}) — a run's own verdict "
                "cannot be told from another annotation on the same job, so this run is SKIPPED "
                "rather than guessed at (#1826). A self-test or probe that emits under the "
                "production title is the usual cause; it must use a title of its own.")
            continue
        found = distinct[0] if distinct else None
        if found is None:
            # 🚨 "PRESENT BUT UNPARSEABLE" IS NOT "ABSENT" (Copilot review, #4493). `named` filters
            # on the title AND the set pattern, so an annotation carrying the production title
            # whose message names no set lands here too — and reported as "no annotation" it hides
            # exactly the case worth seeing: a malformed notice, or a schema change that moved the
            # set out of the message. `rows` is non-empty only when some attempt DID carry a
            # title-matching annotation, so the two branches separate cleanly.
            titled = [row for row in rows if NOTICE_TITLE in str(row.get("title") or "")]
            if titled:
                unparseable += 1
                first = str(titled[0].get("message") or "")
                notes.append(
                    f"main run {run_id}: {len(titled)} `{NOTICE_TITLE}` annotation(s) are PRESENT "
                    f"but none names a set matching `{NOTICE_SET.pattern}` (first message: "
                    f"{first[:120]!r}) — skipped. An annotation that does not PARSE is not an "
                    "absent one, and only this sentence tells them apart")
            else:
                silent += 1
                notes.append(
                    f"main run {run_id}: no `{NOTICE_TITLE}` annotation on any of its "
                    f"{searched} attempt(s) carrying a `{PLATFORM_REF_JOB}` job — skipped")
            continue
        notes.append(f"main run {run_id} passed on core CD #{found}")
        best = found if best is None else max(best, found)
        if examined >= limit:
            break
    if best is None:
        # 🚨 THE REFUSAL NAMES WHAT IT READ, AND ORDERS ITS REMEDIES BY IT (#4664). Three times now
        # GitHub's `status=success` listing has served a page weeks old for ONE call — measured
        # 2026-09-14 (MeshWeaver.Plugins run 34822109263, a page from 08-19) and 2026-09-17
        # (Plugins PR #2038, a page from 08-13 while four sibling pull requests resolved a set in
        # the same minutes). Every row was correctly skipped ("no `Resolve the released platform`
        # job" — they predate the job), the refusal was right, and its wording sent two of the
        # three readers at `main`, which was fine: the old text closed on "Fix main, or set …" and
        # buried the stale-listing sentence mid-paragraph behind twelve skip notes.
        #
        # This is still NOT a retry, and deliberately so: a resolver that decides its own input
        # must be wrong and asks again is a gate testing its own inputs. What changed is that the
        # reader is handed the FALSIFIABLE TEST first, with the evidence it rests on.
        notes.append(f"none of the {len(runs)} successful main run(s) named the set it resolved — "
                     "refusing; the ordered remedies are in the error below")
        return Ceiling(None, notes, ceiling_refusal(evidence()))
    return Ceiling(best, notes, "")


# ───────────────────────────────── the seal verdict ──────────────────────────────────────

class Verdict(NamedTuple):
    sealed: bool             # the platform trio (promote, verify, platform bake) all succeeded
    pending: bool            # a trio job has not finished yet (and none has failed)
    reasons: list[str]       # why the platform is not sealed, one line per trio job not `success`


def _group(jobs: list[dict], prefix: str) -> str:
    rows = [j for j in jobs if str(j.get("name", "")).startswith(prefix)]
    if not rows:
        return "absent"
    failed = {str(j.get("conclusion") or "unknown") for j in rows
              if j.get("status") == "completed" and j.get("conclusion") != "success"}
    if failed:
        return ", ".join(sorted(failed))
    if any(j.get("status") != "completed" for j in rows):
        return "in progress"
    return "success"


def verdict(jobs: list[dict], run: dict) -> Verdict:
    """The platform seal is the TRIO and nothing else (maintainer rule, 2026-09-12). No other job of
    the run is read — in particular not the retired core Plugins seal (MeshWeaver#6615): core CD
    has not carried it since #6143, so reading it held every in-flight sealed set back forever."""
    in_flight = run.get("status") != "completed"
    reasons: list[str] = []
    pending = False
    terminal_failure = False
    for label, prefix in REQUIRED_JOBS:
        state = _group(jobs, prefix)
        if state == "success":
            continue
        # A run still in flight may not have created the job yet: absent is pending, not terminal.
        pending |= state == "in progress" or (state == "absent" and in_flight)
        terminal_failure |= state not in ("in progress", "absent")
        reasons.append(f"{label} (`{prefix}`) {state}")
    return Verdict(not reasons, pending and not terminal_failure, reasons)


# ───────────────────────────────── the registry ───────────────────────────────────────────

ACCEPT = ",".join((
    "application/vnd.docker.distribution.manifest.list.v2+json",
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.v2+json",
    "application/vnd.oci.image.manifest.v1+json",
))


# A registry answers these while it is perfectly healthy and the credential is perfectly good:
# 429 under load, 5xx from a node rolling, 408 on a slow upstream. They are answers about THIS
# MOMENT, not about the token — so they are retried, bounded, exactly as a dropped connection is.
# Everything else is a verdict on the first answer and is not retried.
REGISTRY_TRANSIENT = (408, 429, 500, 502, 503, 504)


def registry_blame(code: int, phase: str) -> str:
    """What an HTTP status from the registry actually implicates.

    🚨 One sentence for every status was a CONFIDENTLY WRONG diagnosis (Copilot review on
    MeshWeaver.SocialMedia#181): this read `A 401/403 is the registry credential (ACR_USERNAME /
    ACR_PASSWORD) — not a missing release.` whatever came back, so a reader handed a 503 went and
    rotated a credential that was never implicated. During an incident that is the most expensive
    kind of wrong an error message can be, because it is acted on. A message that names the cause
    must be told by the status; where the status does not tell, it says that instead of guessing.
    """
    if code in (401, 403):
        return ("A 401/403 is the registry CREDENTIAL (ACR_USERNAME / ACR_PASSWORD) — not a "
                "missing release.")
    if code == 404 and phase == "token endpoint":
        return ("A 404 from the TOKEN endpoint is the endpoint, not the tag: this registry does "
                "not serve the OAuth2 token path this resolver asked for.")
    # 🚨 THE COUNT AND THE CAUSE ARE BOTH TOLD BY THE STATUS (Copilot review on this PR). The loop
    # is `range(3)` retrying while `attempt < 2`, so a final refusal was retried TWICE across three
    # attempts — "3 times" overstated it, and in a message whose purpose is to stop a reader chasing
    # the wrong cause an inflated count invites the opposite error. And a 408 is the request not
    # completing, not the registry declining to serve it: one sentence over statuses that do not
    # share a cause is a smaller version of the fault this function was written to fix.
    if code == 408:
        return ("HTTP 408 is a TIMEOUT — the request did not complete in time. It was retried twice "
                "(3 attempts) before this; the credential is not implicated. Re-run.")
    if code == 429:
        return ("HTTP 429 is RATE LIMITING — the registry is throttling this caller, not refusing "
                "it. Retried twice (3 attempts) before this; the credential is not implicated. "
                "Re-run.")
    if code in REGISTRY_TRANSIENT:
        return (f"HTTP {code} is a SERVER ERROR from the registry, retried twice (3 attempts) "
                "before this. The registry answered badly just now; the credential is not "
                "implicated. Re-run.")
    return (f"HTTP {code} at the {phase} is not a status this resolver can attribute — read it "
            "against the registry's own docs before assuming either the credential or the tag.")


def registry_resolver(user: str, password: str) -> Resolve:
    """`<registry>/<repo>:<tag>` → its manifest digest, or None when the tag does not exist.
    PULL scope only — the credential CI holds answered 401 to `metadata_read` (run 33495452756),
    and pull is the stronger question anyway: it proves the bytes are fetchable."""
    basic = base64.b64encode(f"{user}:{password}".encode()).decode()

    def resolve(image: str, tag: str) -> str | None:
        registry, _, repo = image.partition("/")
        # The documented GHCR override uses /token and may return `token`. Keep credentials
        # on the caller's registry host; never forward Basic auth to an arbitrary challenge realm.
        token_path = "/token" if registry == "ghcr.io" else "/oauth2/token"
        last: Exception | None = None
        for attempt in range(3):
            phase = "token endpoint"
            try:
                url = (f"https://{registry}{token_path}?" + urllib.parse.urlencode(
                    {"service": registry, "scope": f"repository:{repo}:pull"}))
                request = urllib.request.Request(url, headers={"Authorization": f"Basic {basic}"})
                with urllib.request.urlopen(request, timeout=30) as response:
                    data = json.load(response)
                token = data.get("access_token") or data.get("token")
                if not isinstance(token, str) or not token.strip():
                    raise ResolutionError(f"{image}:{tag}: token endpoint answered no usable pull token")
                request = urllib.request.Request(
                    f"https://{registry}/v2/{repo}/manifests/{urllib.parse.quote(tag)}",
                    headers={"Authorization": f"Bearer {token}", "Accept": ACCEPT}, method="HEAD")
                phase = "manifest"
                with urllib.request.urlopen(request, timeout=30) as response:
                    digest = response.headers.get("Docker-Content-Digest", "")
                if not digest.startswith("sha256:"):
                    raise ResolutionError(f"{image}:{tag} answered no Docker-Content-Digest header")
                return digest
            except urllib.error.HTTPError as error:
                if error.code == 404 and phase == "manifest":
                    return None                       # the tag is not there: absent, not an error
                # 🚨 A TRANSIENT STATUS IS RETRIED; A VERDICT IS NOT (Copilot review on
                # MeshWeaver.Manufacturing#82). This block wrapped EVERY status and raised on the
                # first answer, so a dropped connection was retried three times while a 429 or 503
                # from the same registry — the transient answer a registry actually gives under
                # load — took the CI critical path RED immediately. The retry structure was
                # already here; only the HTTP path did not use it.
                if error.code in REGISTRY_TRANSIENT and attempt < 2:
                    last = error
                    time.sleep(2 * (attempt + 1))
                    continue
                raise ResolutionError(
                    f"{image}:{tag} {phase} → HTTP {error.code}. "
                    + registry_blame(error.code, phase)) from error
            except ResolutionError:
                raise
            except Exception as error:                # noqa: BLE001 — transport
                last = error
                if attempt < 2:
                    time.sleep(2 * (attempt + 1))
        raise ResolutionError(f"{image}:{tag}: {last}")
    return resolve


class PromotionIdentity(NamedTuple):
    core_sha: str
    plugins_sha: str
    version: str
    staging: str = ""

    @property
    def pair_tag(self) -> str:
        """LEGACY — the retired `<core7>-p<plugins7>` tag (policy `platform-module-deploy-separate`).
        main-cd no longer mints it; sets promoted before the retirement carry it, so it is still READ."""
        return f"{self.core_sha[:7]}-p{self.plugins_sha[:7]}"

    @property
    def portal_identity_tags(self) -> list[str]:
        """The tags that name THIS build of the portal, never the moving bare core tag: the build's
        own staging tag `staging-<core7>-<run id>` (unique per run, the arming source since the pair
        tag's retirement), then the legacy pair tag for a set promoted before it."""
        return ([self.staging] if self.staging else []) + [self.pair_tag]


def promotion_identity(fetch: Fetch, run_id: int, run_number: int) -> PromotionIdentity | None:
    """Read the producer's exact source pair, including for an unarmed set.

    The run head is not necessarily the source selected by gate. The small promotion-record
    artifact is written from gate's core and Plugins commits before promotion; neither a moving
    bare-SHA tag nor a registry tag listing can prove that pair.
    """
    path = f"/repos/{CORE_REPO}/actions/runs/{run_id}/artifacts?name=promotion-record&per_page=100"
    listing = fetch(path)
    if not isinstance(listing, dict):
        raise ResolutionError(f"{path} returned no artifact listing")
    artifacts = listing.get("artifacts", [])
    if not isinstance(artifacts, list) or listing.get("total_count") != len(artifacts):
        raise ResolutionError(f"{path} returned an incomplete artifact listing")
    if not artifacts:
        if run_number >= PROMOTION_RECORD_FROM_RUN:
            raise ResolutionError(f"run #{run_number} has no promotion-record artifact; "
                                  "its exact core/Plugins pair cannot be verified")
        return None  # earlier releases predate the receipt
    if len(artifacts) != 1 or artifacts[0].get("name") != "promotion-record" \
            or artifacts[0].get("expired") or not isinstance(artifacts[0].get("id"), int):
        raise ResolutionError(f"{path} has no unique retained promotion-record artifact")
    archive = fetch(f"/repos/{CORE_REPO}/actions/artifacts/{artifacts[0]['id']}/zip")
    if not isinstance(archive, bytes) or len(archive) > MAX_PROMOTION_RECORD_BYTES:
        raise ResolutionError(f"run #{run_number} promotion-record archive is absent or too large")
    try:
        with zipfile.ZipFile(io.BytesIO(archive)) as zipped:
            if zipped.namelist() != ["promotion-record.json"]:
                raise ValueError("expected only promotion-record.json")
            if zipped.getinfo("promotion-record.json").file_size > MAX_PROMOTION_RECORD_BYTES:
                raise ValueError("promotion-record.json is too large")
            raw = zipped.read("promotion-record.json")
        record = json.loads(raw)
        core, plugins = record["core_sha"], record["plugins_sha"]
        version = record["v_portal"]
        staging = str(record.get("staging") or "")
        if (record["run_number"] != run_number or not SHA.fullmatch(core)
                or not SHA.fullmatch(plugins) or not match_set_name(version)
                or int(match_set_name(version).group(2)) != run_number
                or record["v_plugin"] != version or record["v_migration"] != version
                or record["short"] != core[:7] or record["plugins_short"] != plugins[:7]
                or record["key"] != f"pair-{core[:7]}-p{plugins[:7]}"):
            raise ValueError("source pair or release version is inconsistent")
        # Only after `core` is proven 40-hex, and escaped anyway: a corrupt record must stay a
        # clean ResolutionError (skip this run), never an `re.error` that fails the whole resolve.
        if staging and not re.fullmatch(rf"staging-{re.escape(core[:7])}-[0-9]+", staging):
            raise ValueError(f"staging tag {staging!r} does not name core {core[:7]}")
        return PromotionIdentity(core, plugins, version, staging)
    except (ValueError, KeyError, TypeError, zipfile.BadZipFile) as error:
        raise ResolutionError(f"run #{run_number} promotion-record is invalid: {error}") from error


def resolve_images(resolve: Resolve, tester: str, portal: str, version: str | None,
                   short_sha: str, run_number: int, migration: str | None = None,
                   portal_tags: list[str] | None = None, armed: bool = False) -> tuple[dict[str, str], str] | str:
    """Required digests of one promoted set, or the reason they could not be had. The version tag is
    tried in both historical shapes, then the exact identity tags promote writes in phase A.

    `armed` — the TARGET-SET question (core Doc/Architecture/OnePromotionGate → "The target set"):
    only a set whose PORTAL carries its version tag counts, because main-cd's `arm` job is the only
    writer of that tag and the fleet rolls only to it. Measured 2026-10-04: set 3.0.0-ci.9898 was
    sealed but not armed, and a roll to it failed at the mirror — the tag did not exist."""
    tags = ([compose_set_name(version, run_number)] if semver_line(version)
            else [f"{version}-ci.{run_number}", f"{version}.ci.{run_number}"]) if version else []
    out: dict[str, str] = {}
    via = ""
    images = [(tester, "image-digest"), (portal, "portal-image-digest")]
    if migration:
        images.append((migration, "migration-image-digest"))
    for image, key in images:
        found = None
        # A promotion receipt makes the build exact: its staging tag (or, for a set promoted before
        # the pair tag's retirement, its pair tag). The portal's bare core tag moves across rebuilds
        # of the same core commit, so it cannot substitute if the recorded identity is absent.
        identity_tags = list(portal_tags) if image == portal and portal_tags else [short_sha]
        if armed and image == portal:
            identity_tags = []
        for tag in tags + identity_tags:
            digest = resolve(image, tag)
            if digest:
                found, via = digest, tag
                break
        if not found:
            if armed and image == portal:
                return (f"{image} carries no version tag for this set — NOT ARMED (main-cd `arm` writes "
                        "it once MeshWeaver.Plugins' dependent suites passed); the fleet cannot roll to it")
            identity = " / ".join(portal_tags) if image == portal and portal_tags else short_sha
            return (f"{image} carries neither a version tag nor the identity tag `{identity}` "
                    "for this set — purged by retention (MeshWeaver#3438) or never promoted")
        out[key] = found
    return out, via


# ───────────────────────────────── the choice ─────────────────────────────────────────────

class Chosen(NamedTuple):
    sha: str
    run_number: int
    run_url: str
    set_name: str
    digests: dict[str, str]
    source: str
    # Why a NEWER sealed set was not taken, naming both set ids. Empty unless the optional main
    # ceiling (`--passed-on-main`) held this run back — so it answers "why did my core fix not
    # show up in my PR?" from the log alone, and is inert for every caller that does not use it.
    lag: str = ""


def parse_freeze(value: str) -> tuple[str, str]:
    value = value.strip()
    if SHA.match(value):
        return "sha", value
    match = match_set_name(value)
    if match:
        return "set", canonical_set_name(value)
    raise ResolutionError(
        f"the freeze `{value}` is neither a 40-character core commit nor a set name of the shape "
        "`X.Y.Z[-prerelease]-ci.<n>` (also accepting `.ci.<n>`) or, from line 3.1 on, "
        "`<major>.<minor>.<n>`. A freeze names ONE sealed "
        "platform set exactly; it is not a branch and not a prefix.")


def choose(fetch: Fetch, resolve: Resolve | None, tester: str, portal: str,
           wait_for_seal: float = 0.0, freeze: str | None = None,
           sleep: Callable[[float], None] = time.sleep, log: Callable[[str], None] = print,
           now: Callable[[], float] = time.time, migration: str | None = None,
           passed_ceiling: int | None = None, verify_source: bool = False,
           armed: bool = False, freeze_source: str | None = None,
           line: str = DEFAULT_LINE) -> Chosen:
    """`line` — the core delivery LINE (a branch in DELIVERY_LINES) whose sets this run may take.
    The newest sealed set is chosen from that line's CD runs ONLY (policy
    `major-lines-run-separately`: v4 must never change what a v3 dependent builds). A FREEZE names
    one set and is searched on `line` first, then on every other declared line — a `3.1.N` set lives
    on `main3`, and run numbers are unique across lines, so the match is unambiguous — and a match
    on another line is TAKEN and said so as a warning. `main()` always passes the line it resolved
    (`served_line`); the default exists for the self-test fixtures, which model the default line.

    `passed_ceiling` — OPTIONAL, and `None` (every caller that does not ask for it) leaves this
    function on exactly the path it took before the option existed. When given, it is the highest
    core-CD run number the CALLING repository's own `main` has passed on: a sealed set NEWER than
    it is passed over and said so, so a set that regresses that repository reds `main` alone
    instead of every open pull request (see `main_passed_ceiling`). A freeze overrides it, because
    a freeze is an instruction rather than a preference.

    `verify_source` — OPTIONAL, and `False` (every caller that does not ask) reads no job log and
    takes the commit and set the run's promotion record names (the commit gate BUILT, which can be
    older than the run's `head_sha` — #9186), falling back to `head_sha` plus the version
    `Directory.Build.props` declares at it only for a set with no readable record. When
    set, the set's sha and release come from the platform bake's own final publication receipt
    instead, and a set whose receipt is missing, duplicated, malformed or inconsistent is PASSED
    OVER with the reason recorded rather than taken unattributed (see `publication_source`).

    `freeze_source` — OPTIONAL: who named the freeze, when it is not the repo variable. The build
    hosts' `latest` (`--from-build-hosts`) resolves through the freeze path, because a deployment
    names ONE set and a freeze is exactly "that set or RED, never a substitute"."""
    freeze_kind = freeze_value = None
    if freeze:
        freeze_kind, freeze_value = parse_freeze(freeze)
        log(f"freeze requested: {freeze_kind} {freeze_value} "
            f"({freeze_source or 'repo VARIABLE MW_PLATFORM_REF'})")

    deadline = now() + wait_for_seal
    examined = 0
    skipped: list[str] = []
    newer_than_main: str | None = None     # the newest sealed set main has NOT passed, if any
    receipts: dict[tuple[int, int], PublicationSource] = {}   # one log read per bake job, at most
    chosen: Chosen | None = None
    if line not in DELIVERY_LINES:
        raise ResolutionError(unknown_line_error(line, "choose(line=…)"))
    # Only a freeze may leave the served line: it names ONE set, wherever it was sealed.
    scan_lines = [line] + ([other for other in DELIVERY_LINES if other != line] if freeze_kind else [])
    finished_lines: set[str] = set()
    searched: list[str] = []
    freeze_run = int(match_set_name(freeze_value).group(2)) if freeze_kind == "set" else None
    for scan_line, page in ((ln, pg) for ln in scan_lines for pg in range(1, MAX_RUN_PAGES + 1)):
        if chosen is not None:
            break
        if scan_line in finished_lines:
            continue
        if scan_line not in searched:
            searched.append(scan_line)
            log(f"core line {scan_line}: listing {CORE_CD_WORKFLOW} runs on {CORE_REPO} "
                f"branch {scan_line}" + ("" if scan_line == line else
                                         f" (the freeze was not found on the served line {line})"))
        runs = cd_runs(fetch, page, scan_line)
        # 🚨 PAGE 1 IS WHERE "NEWEST" IS DECIDED, so it is the page checked (#4433). A freeze names
        # one set and must keep working in an incident, so it is neither re-read nor refused here.
        why_stale, rereads, empties = None, 0, 0
        if page == 1 and not freeze_kind:
            runs, why_stale, rereads, empties = settle_page_one(
                fetch, runs, passed_ceiling, now=now, sleep=sleep, log=log, line=scan_line)
        if why_stale:
            raise ResolutionError(
                f"GitHub served a STALE run listing (MeshWeaver#4433): page 1 of {CORE_CD_WORKFLOW} "
                f"runs on {CORE_REPO} {scan_line} cannot be the newest — {why_stale}. Resolving "
                "from it would take an old set and report it as the newest (measured 2026-09-15: "
                "page 1 began ~260 runs behind, twice, and a re-read minutes later was correct). "
                "Re-run this job; the resolver refuses rather than re-reading, because this red is "
                "the harmless answer and a silently old platform is not."
                + reread_note(rereads, empties))
        if not runs:
            if page == 1 and not freeze_kind:
                raise ResolutionError(
                    f"page 1 of {CORE_CD_WORKFLOW} runs on {CORE_REPO} {scan_line} returned "
                    "EMPTY and the independent recent-run query found no main-CD witness. "
                    "No platform set was examined; check the GitHub run listing before treating "
                    "this as an absent release.")
            finished_lines.add(scan_line)
            continue
        # A set freeze names a run NUMBER; the listing is newest first and every line shares one
        # counter, so a page reaching below it ends this line's search (the next line is tried).
        if (freeze_run is not None
                and min(int(r["run_number"]) for r in runs) < freeze_run
                and all(int(r["run_number"]) != freeze_run for r in runs)):
            finished_lines.add(scan_line)
        for run in runs:
            if run.get("head_branch") not in (None, scan_line):
                continue
            number = int(run["run_number"])
            sha = str(run["head_sha"])
            label = f"main-cd #{number} (core {sha[:9]})"

            # 🚨 Only when the head sha IS the answer. Under `--verify-source` the set's real sha
            # is the bake receipt's, which is not known until the run's jobs have been read — so
            # filtering on `head_sha` here would drop exactly the runs the option exists to
            # attribute correctly. The same check is re-applied below, against the receipt.
            if freeze_kind == "sha" and not verify_source and sha != freeze_value:
                continue
            if freeze_kind == "set" and number != int(match_set_name(freeze_value).group(2)):
                continue
            examined += 1

            # 🚨 DOES THE FREEZE NAME *THIS* RUN? (#4242) Every "a freeze is an instruction, not a
            # preference" escalation below must be asked about the run the freeze NAMES, never
            # about whatever run the scan happens to be on.
            #
            # It used to be spelled `if freeze_kind:` — correct only because the two filters above
            # had already narrowed the scan to one run. `--verify-source` deliberately does NOT
            # apply the head-sha filter (the set's real sha is the bake receipt's, unknown until
            # the jobs are read), so the scan reaches runs the freeze does not name — and the FIRST
            # unsealed one aborted the whole resolution with a sentence that was simply false:
            #
            #   --freeze 7ee11bc7… --verify-source
            #   ::error:: the freeze names main-cd #8530 (core e0e4aeff3), which is not a sealed set
            #
            # 7ee11bc7 is the head of #8506. #8530 was merely the newest run in the scan. Measured
            # against live core CD, 2026-09-13 — and it makes --verify-source unusable during an
            # incident freeze, which is exactly when resolution has to keep working.
            #
            # 🚨 It NARROWS and never widens. A set freeze is already down to one run number, and a
            # sha freeze without verification is already down to one head sha; both keep answering
            # exactly as before. The only case that changes is a sha freeze WITH verification, where
            # the honest answer for a run that cannot produce a receipt is "no evidence that this is
            # the frozen run" — so the scan continues, and if no run's receipt matches, the terminal
            # "the freeze matched no verified sealed set" says that, which is true.
            # 🚨 …and under `--verify-source` the sha the freeze is tested against is the RECEIPT's,
            # not `head_sha` (#4780). `head_sha` was the only thing known here, so a run whose
            # receipt names the frozen sha while its head does not was judged NOT to be the frozen
            # run — by the definition of the very option that was passed. The consequence was
            # silent: at `plugins_pending` below, a frozen run whose platform trio is sealed while
            # its Plugins seal is still running was passed over as an ordinary candidate, its
            # receipt never read, and resolution fell through to an OLDER set. A freeze is an
            # instruction for an incident, and that is the path most likely to be used during one
            # and least likely to be noticed. So the attribution moves ahead of the decision for
            # exactly that case; `head_sha` matching still counts, so the ordinary run where the
            # two agree behaves as before, and a receipt that cannot be read leaves the honest "no
            # evidence that this is the frozen run" rather than inventing one.
            jobs = seal_jobs(fetch, run, log)
            v = verdict(jobs, run)
            # A run that is still sealing is worth waiting for on a release trigger: the dispatch
            # arrives the moment `promote` finishes, minutes before the platform bake seals. Only
            # the TRIO is waited for — never a job core CD no longer has (MeshWeaver#6615).
            while v.pending and run.get("status") != "completed" and now() < deadline:
                remaining = int(deadline - now())
                what = "; ".join(v.reasons)
                log(f"  {label} is still sealing ({what}) — waiting up to {remaining}s for it")
                sleep(min(POLL_SECONDS, max(remaining, 1)))
                fresh = fetch(f"/repos/{CORE_REPO}/actions/runs/{run['id']}")
                run = {**run, **{k: fresh[k] for k in ("status", "conclusion", "run_attempt") if k in fresh}}
                jobs = seal_jobs(fetch, run, log)
                v = verdict(jobs, run)
            # The receipt, read at most once per run and only where the answer can CHANGE a decision
            # — a sha freeze under `--verify-source`. Every other path asks for no extra read and
            # behaves byte-identically. `attributed`/`attribution_error` are the memo the
            # `verify_source` block below reuses, so the receipt is never fetched twice.
            attributed: PublicationSource | None = None
            attribution_error: ProvenanceUnavailable | None = None
            if verify_source and freeze_kind == "sha":
                attributed, attribution_error = attribution_of(fetch, jobs, number, receipts)
            if not freeze_kind:
                freeze_names_this_run = False
            elif freeze_kind == "set" or not verify_source:
                # A set freeze is already down to one run number and an unverified sha freeze is
                # already down to one head sha — both filters ran above, so the scan is on that run.
                freeze_names_this_run = True
            elif attributed is not None:
                # 🚨 A RECEIPT THAT EXISTS IS THE ANSWER, and `head_sha` is NOT a second chance
                # (Copilot's review of #4920). Accepting either would resurrect #4242 from the other
                # side: a run whose HEAD matches the freeze while its receipt names a different
                # source — an ordinary re-bake — would be judged the frozen run, and if it is
                # unsealed the escalation below aborts the whole scan before the run whose receipt
                # actually matches is ever reached. Under `--verify-source` the set's sha IS the
                # receipt's, and that is the option's entire definition.
                freeze_names_this_run = attributed[0] == freeze_value
            elif isinstance(attribution_error, SupersededPublication):
                # A superseded bake still states its source, and that statement is the answer.
                freeze_names_this_run = attribution_error.source.sha == freeze_value
            else:
                # No receipt could be read, so `head_sha` is the only evidence there is. An
                # escalation here is still right: the ProvenanceUnavailable arm below says
                # "unverified" rather than claiming the set is something it could not read.
                freeze_names_this_run = sha == freeze_value
            version: str | None | Ellipsis = ...  # type: ignore[valid-type]
            # The promotion record (#9186): read at most once per run. `identity_read` says the
            # unverified path below already asked, so the registry block reuses its answer.
            identity: PromotionIdentity | None = None
            identity_error: ResolutionError | None = None
            identity_read = False
            if not v.sealed:
                why = "; ".join(v.reasons)
                if run.get("status") == "completed" and run.get("conclusion") != "success" \
                        and all(_group(jobs, prefix) == "absent" for _, prefix in REQUIRED_JOBS):
                    why = (f"the run itself was {run.get('conclusion')} before any seal job ran "
                           "(superseded by a newer commit, or a build leg failed)")
                if v.pending:
                    why += " — still sealing; the next run (or the daily poll) follows it"
                skipped.append(f"{label}: NOT sealed — {why}")
                log(f"  skip {skipped[-1]}")
                if freeze_names_this_run:
                    raise ResolutionError(
                        f"the freeze names {label}, which is not a sealed set ({why}). A freeze is "
                        "an instruction, not a preference: refusing to substitute another set.")
                continue

            if verify_source:
                # The publication's OWN statement of what it published. A set that cannot make it
                # is passed over, not taken unattributed; under a freeze it is fatal, because a
                # freeze names one set and may never substitute another.
                if attributed is None and attribution_error is None:
                    attributed, attribution_error = attribution_of(fetch, jobs, number, receipts)
                if freeze_names_this_run and isinstance(attribution_error, SupersededPublication):
                    # The caller NAMED this set, so this is that set and not a substitute.
                    attributed, attribution_error = attribution_error.source, None
                    log(f"::notice title=The named set's bake was superseded::{label}: "
                        f"{attributed.set_name} (core {attributed.sha[:9]}) is taken because it was "
                        "named. A newer publication of the same framework identity was sealed first, so "
                        "the shelf holds that newer platform content; this set's images and source are "
                        "its own. A run that names no set passes this one over.")
                try:
                    if attribution_error is not None:
                        raise attribution_error
                    sha, version, set_name = attributed
                except ProvenanceUnavailable as error:
                    skipped.append(f"{label}: source/release unverified — {error}")
                    log(f"  skip {skipped[-1]}")
                    # 🚨 The same narrowing, and here it is load-bearing twice over: measured on
                    # live core CD 2026-09-13, ELEVEN of the newest FOURTEEN main-cd runs raise
                    # ProvenanceUnavailable. Escalating on `freeze_kind` alone would abort a sha
                    # freeze on the first of them, which is almost always a run the freeze does not
                    # name. (That the rate is 11/14 at all is a separate bake-side defect, filed on
                    # its own — it is not this bug.)
                    if freeze_names_this_run:
                        raise ResolutionError(
                            f"the freeze names {label}, but its source/release is unverified: "
                            f"{error}. Refusing to substitute another set.") from error
                    continue
                label = f"main-cd #{number} (core {sha[:9]} from the final platform bake)"
                if freeze_kind == "sha" and sha != freeze_value:
                    continue
            else:
                # 🚨 THE BUILT COMMIT, NOT THE RUN HEAD (#9186). Core CD builds its gate TARGET —
                # the newest commit CI vouched for — which can be OLDER than the run's `head_sha`
                # (main-cd.yml, "Compute image version"). Naming the set from the head's
                # Directory.Build.props put the head's sha on the target's bytes, and where the two
                # trees declare different lines it named the wrong SET: measured on main-cd #13074,
                # head 1dbbf0354 declares 4.0 while its target 53542a44c9 declared 3.1, so a
                # `--no-registry --freeze 3.1.13074` refused the very set CD had published as
                # "resolves to 4.0.13074". The promotion record is gate's own statement of the pair
                # it built, read BEFORE any decision the set's name governs (the set freeze below,
                # the ceiling, the image tags) and on EVERY path — it is a GitHub artifact, not a
                # registry read, so `--no-registry` reads it too. With the registry consulted an
                # unreadable record still passes the set over (below); without it the run's head
                # remains the fallback for a set that predates the record or cannot produce one,
                # and the log says which attribution was taken.
                try:
                    identity = promotion_identity(fetch, int(run["id"]), number)
                except ResolutionError as error:
                    identity, identity_error = None, error
                    if resolve is None:
                        log(f"  {label}: promotion record unreadable ({error}) — attributing the set "
                            "to the run head")
                identity_read = True
                if identity is not None:
                    if identity.core_sha != sha:
                        log(f"  {label}: CD built its gate target {identity.core_sha[:9]}, not the run "
                            "head — the set is attributed to the commit it was built from")
                    sha = identity.core_sha
                    version = match_set_name(identity.version).group(1)
                    set_name = identity.version
                    label = (f"main-cd #{number} (promoted core {sha[:9]}, "
                             f"Plugins {identity.plugins_sha[:9]})")
                    if freeze_kind == "sha" and sha != freeze_value:
                        # The run head matched the freeze, but gate built an older core commit.
                        # A freeze can never silently resolve to a different source.
                        continue
                else:
                    if version is ...:
                        version = platform_version(fetch, sha, log=log)
                    set_name = compose_set_name(version, number) if version else f"ci.{number} (line unknown)"
            if freeze_kind == "set" and set_name != freeze_value:
                raise ResolutionError(
                    f"the freeze names {freeze_value}, but {label} resolves to {set_name}. "
                    "Refusing a different or unverifiable release version.")
            # 🚨 SEALED IS NOT ENOUGH WHEN THE CALLER FOLLOWS ITS OWN MAIN. Take the set only if
            # `main` has already passed on it. Inert when no ceiling was asked for.
            if passed_ceiling is not None and not freeze_kind and number > passed_ceiling:
                if newer_than_main is None:
                    newer_than_main = set_name
                skipped.append(f"{label} = {set_name}: sealed, but this repo's `main` has not "
                               f"passed on it yet (main's newest passed set is core CD "
                               f"#{passed_ceiling})")
                log(f"  skip {skipped[-1]}")
                continue
            digests: dict[str, str] = {}
            if resolve is not None:
                try:
                    if identity_error is not None:
                        raise identity_error
                    if not identity_read:
                        identity = promotion_identity(fetch, int(run["id"]), number)
                except ResolutionError as error:
                    skipped.append(f"{label} = {set_name}: promotion identity unverified — {error}")
                    log(f"  skip {skipped[-1]}")
                    if freeze_kind:
                        raise ResolutionError(f"the freeze names {label}: {error}") from error
                    continue
                portal_tags = None
                if identity is not None:
                    if (version is not None and identity.version != compose_set_name(version, number)) \
                            or (verify_source and identity.core_sha != sha):
                        skipped.append(f"{label} = {set_name}: promotion record disagrees with "
                                       "the release or final bake receipt")
                        log(f"  skip {skipped[-1]}")
                        if freeze_kind:
                            raise ResolutionError(f"the freeze names {label}: {skipped[-1]}")
                        continue
                    sha = identity.core_sha
                    version = match_set_name(identity.version).group(1)
                    set_name = identity.version
                    portal_tags = identity.portal_identity_tags
                    label = f"main-cd #{number} (promoted core {sha[:9]}, Plugins {identity.plugins_sha[:9]})"
                    if freeze_kind == "sha" and sha != freeze_value:
                        # The run head matched the freeze, but gate built an older core commit.
                        # A freeze can never silently resolve to a different source.
                        continue
                images = resolve_images(resolve, tester, portal, version, sha[:7], number,
                                        migration, portal_tags, armed=armed)
                if isinstance(images, str):
                    skipped.append(f"{label} = {set_name}: sealed, but {images}")
                    log(f"  skip {skipped[-1]}")
                    if freeze_kind:
                        raise ResolutionError(
                            f"the freeze names {label} = {set_name}: {images}. Refusing to "
                            "substitute another set.")
                    continue
                digests, via = images
                log(f"  {label} = {set_name}: sealed, images resolved by tag `{via}`")
            else:
                log(f"  {label} = {set_name}: sealed (registry not consulted)")

            source = (freeze_source if freeze and freeze_source
                      else f"frozen by the repo VARIABLE MW_PLATFORM_REF={freeze}" if freeze
                      else "the newest sealed platform set this repo's `main` has passed"
                      if passed_ceiling is not None
                      else "the newest sealed platform set")
            if verify_source and not freeze:
                source += "; source verified by the final platform bake"

            if skipped and not freeze:
                source += f" — {len(skipped)} newer run(s) passed over, see the log"
            lag = ""
            if newer_than_main and newer_than_main != set_name:
                # 🚨 THE SECOND SENTENCE IS THE POINT (#4348). The ceiling is correct and stays —
                # a pull request resolving a set `main` has never validated is the hole #1826/#4265
                # record. But when `main` is behind BECAUSE the set moved, the lane holds the pull
                # request on the set from BEFORE the break, so it can go green having proven nothing
                # about the regression the pull request exists to fix — and worse, a fix that names
                # any symbol the newer set introduced cannot compile here at all. Measured on
                # Plugins#1873: CS0103 / CS0117 / CS1061 against the older set, for the very API the
                # change was about. Nothing in the run said so, so the author had to infer it from a
                # skip line. The lane stays honest and the author is TOLD what this run cannot
                # measure; making the ceiling escapable instead is a skip-trapdoor wearing a
                # justification, and is deliberately NOT what this does.
                lag = (f"this run resolved {set_name}, not the newer sealed {newer_than_main}: "
                       "pull requests follow `main`, and main has not passed on it yet. A core "
                       "change lands here once main's own run goes green on the set carrying it. "
                       f"🚨 SO THIS RUN CANNOT PROVE ANYTHING ABOUT {newer_than_main}: if this "
                       f"change is a fix for something that broke on arrival in {newer_than_main}, "
                       f"a green here does NOT exercise it — the suites ran against {set_name}, "
                       "from before the break — and a fix that names any symbol that set introduced "
                       f"cannot compile here at all. Verify it against {newer_than_main} outside "
                       "this lane and say so in the pull request body.")
                log(f"  {lag}")
            if scan_line != line:
                log(f"::warning title=Freeze on another core line::the freeze `{freeze}` names "
                    f"{label} = {set_name}, sealed on core line `{scan_line}`, not on the line this "
                    f"run serves (`{line}`). It is taken because a freeze is an instruction; check "
                    "that this run really means to build against another line's set "
                    "(policy `major-lines-run-separately`).")
                source += f" — sealed on core line {scan_line}"
            chosen = Chosen(sha, number, str(run.get("html_url", "")), set_name, digests,
                            source, lag=lag)
            break

    if chosen is not None:
        # The `plugins` publication is not decided here (MeshWeaver#6615): it is sealed per
        # framework identity by MeshWeaver.Plugins' own lane, and the lane's upstream fetch reads it.
        log(f"  plugins publication: not resolved here — the lane's upstream fetch reads it from the "
            f"registry by the framework identity {chosen.set_name} resolves, and is RED by name "
            "when there is none")
        return chosen

    looked_for = ", ".join(f"`{prefix}`" for _, prefix in REQUIRED_JOBS)
    if freeze_kind:
        raise ResolutionError(
            f"the freeze `{freeze}` matched no {CORE_CD_WORKFLOW} run on {CORE_REPO} on any "
            f"declared delivery line — searched {', '.join(searched)} (the served line `{line}` "
            f"first), up to the newest {MAX_RUN_PAGES * 100} runs of each. Check the value, or "
            "clear the variable.")
    detail = "\n".join(f"  - {s}" for s in skipped) or f"  (no run on {line} examined at all)"
    raise ResolutionError(
        f"no sealed platform set in the newest {examined} {CORE_CD_WORKFLOW} run(s) on "
        f"{CORE_REPO} {line} whose images are still in the registry. A sealed set is a "
        f"run whose jobs {looked_for} all succeeded; if core renamed one of those jobs every run "
        "reads `absent` above and the matching REQUIRED_JOBS prefix must follow it. Skipped:\n" + detail)


# ───────────────────────────────── freshness (the baseline) ──────────────────────────────

BASELINE_ENV = "PLATFORM_BASELINE"


def load_baseline(text: str | None) -> dict[str, str] | None:
    """`PLATFORM_BASELINE`: the run's `platform-ref` outputs (`toJSON(needs.platform-ref.outputs)`),
    or nothing. A baseline that names no `run-number` is not a baseline and is said so."""
    if not text or not text.strip() or text.strip() == "null":
        return None
    try:
        data = json.loads(text)
    except ValueError as error:
        raise ResolutionError(f"{BASELINE_ENV} is not JSON: {error}") from error
    if not isinstance(data, dict) or not str(data.get("run-number") or "").isdigit():
        raise ResolutionError(
            f"{BASELINE_ENV} carries no `run-number` — pass toJSON(needs.platform-ref.outputs) of a "
            "platform-ref job that exports it, or unset the variable to resolve without a baseline")
    return {str(k): str(v) for k, v in data.items()}


def refresh(baseline: dict[str, str], choose_fn: Callable[[], Chosen],
            log: Callable[[str], None] = print,
            rows_of: Callable[[Chosen], dict[str, str]] = lambda c: output_rows(c)) -> tuple[dict[str, str], bool]:
    """`(rows, override)` for a consumer job: the FRESH set's rows when it is newer than the
    baseline, else the baseline's rows verbatim. A failed re-resolution keeps the baseline with a
    warning — the API being down is not the platform moving."""
    base_number = int(baseline["run-number"])
    base_set = baseline.get("set", f"ci.{base_number}")
    try:
        chosen = choose_fn()
    except ResolutionError as error:
        text = str(error).replace("\n", " ")[:600]
        log(f"::warning title=Platform re-resolution failed — baseline kept::{text}")
        rows = dict(baseline)
        rows["override"] = "false"
        rows["source"] = f"the run's baseline {base_set} (re-resolution failed, see the warning)"
        return rows, False
    if chosen.run_number > base_number:
        rows = rows_of(chosen)
        rows["override"] = "true"
        rows["baseline-set"] = base_set
        rows["source"] = (f"NEWER than this run's baseline {base_set}: {chosen.set_name} sealed "
                          "since, and a re-run must not test a stale set")
        log(f"::notice title=Platform refreshed::{base_set} → {chosen.set_name} — this job takes "
            "the newer sealed set (Education#320)")
        return rows, True
    rows = dict(baseline)
    rows["override"] = "false"
    why = ("the same set" if chosen.run_number == base_number
           else f"an OLDER set ({chosen.set_name}) — the baseline's images or run went away; the "
                "baseline is kept, one platform per run")
    rows["source"] = f"the run's baseline {base_set} (re-resolved: {why})"
    log(f"  re-resolved {chosen.set_name}: {why}")
    return rows, False


# ───────────────────────────────── outputs ────────────────────────────────────────────────

def output_rows(chosen: Chosen, tester: str = "", portal: str = "",
                migration: str | None = None) -> dict[str, str]:
    # 🚨 No `plugins-*` key (MeshWeaver#6615): this script has no source for the `plugins`
    # publication since core CD stopped sealing it (#6143), and a key that can only name a run from
    # before then is a silently wrong answer, not a partial one.
    rows = {
        "sha": chosen.sha,
        "set": chosen.set_name,
        "run-number": str(chosen.run_number),
        "run-url": chosen.run_url,
        "image-digest": chosen.digests.get("image-digest", ""),
        "portal-image-digest": chosen.digests.get("portal-image-digest", ""),
        "override": "false",
        "source": chosen.source,
        # Always present, empty unless the optional main ceiling held this run back — a key that
        # appears only sometimes is one no consumer can read.
        "lag": chosen.lag,
    }
    if migration:
        rows["migration-image-digest"] = chosen.digests.get("migration-image-digest", "")
    if tester and chosen.digests:
        rows["tester-name"] = tester
        rows["tester-image"] = f"{tester}@{rows['image-digest']}"
    if portal and chosen.digests:
        rows["portal-name"] = portal
        rows["portal-image"] = f"{portal}@{rows['portal-image-digest']}"
    if migration and chosen.digests:
        rows["migration-name"] = migration
        rows["migration-image"] = f"{migration}@{rows['migration-image-digest']}"
    return rows


def emit(rows: dict[str, str], title: str = "Platform for this run") -> None:
    for key, value in rows.items():
        print(f"{key}={value}")
    output = os.environ.get("GITHUB_OUTPUT")
    if output:
        with open(output, "a", encoding="utf-8") as handle:
            for key, value in rows.items():
                handle.write(f"{key}={value}\n")
    print(f"::notice title={title}::{rows.get('set', '?')} — core {rows.get('sha', '?')[:9]} "
          f"({rows.get('source', '')})")
    if rows.get("lag"):
        print(f"::notice title=Platform lag (pull requests follow main)::{rows['lag']}")
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a", encoding="utf-8") as handle:
            handle.write("### Platform — resolved at run time, not pinned\n\n")
            handle.write("| | core set | plugins publication |\n|---|---|---|\n")
            handle.write(f"| set | `{rows.get('set', '')}` ([main-cd #{rows.get('run-number', '')}]"
                         f"({rows.get('run-url', '')})) | not resolved here — the lane's upstream "
                         "fetch reads it from the registry by framework identity, RED by name if absent |\n")
            handle.write(f"| core commit | [`{rows.get('sha', '')[:9]}`](https://github.com/{CORE_REPO}/"
                         f"commit/{rows.get('sha', '')}) — every `{CORE_REPO}` checkout in this run | |\n")
            for key, label in (("tester-image", "tester image"), ("portal-image", "portal image"),
                               ("migration-image", "migration image")):
                if rows.get(key):
                    handle.write(f"| {label} | `{rows[key]}` | |\n")
            handle.write(f"| chosen because | {rows.get('source', '')} | |\n")
            if rows.get("lag"):
                handle.write(f"| lag | {rows['lag']} | |\n")
            if rows.get("override") == "true":
                handle.write(f"| **refreshed** | this job overrode the run's baseline "
                             f"`{rows.get('baseline-set', '')}` — a re-run must not test a stale set | |\n")
            # 🚨 The closing sentence follows the RULE THIS RUN USED. Saying "the newest sealed
            # set is taken on every run" under a lag row would contradict the row above it on the
            # one run where the reader most needs the rule.
            if "`main` has passed" in rows.get("source", ""):
                handle.write("\nThe caller pinned no digest. This run followed `main`: it took the "
                             "newest SEALED set this repository's `main` has already PASSED, so a "
                             "set that regresses this repo reds `main` alone; `main`, the release "
                             "dispatch and the daily poll take the newest sealed set "
                             "(MeshWeaver#3842, MeshWeaver#4171).\n")
            else:
                handle.write("\nThe caller pinned no digest, so the lane took the newest platform-sealed "
                             "set itself — and a re-run re-resolves (maintainer rule 2026-09-12: for "
                             "compile always find latest package of platform and plugins; "
                             "MeshWeaver#3842, MeshWeaver.Education#320).\n")


def write_outputs(chosen: Chosen, tester: str, portal: str, migration: str | None = None) -> None:
    emit(output_rows(chosen, tester, portal, migration))


# ───────────────────── build hosts: the `latest` DEPLOYMENT, and package caps ─────────────────────
#
# Doc/Architecture/DeployTestSwitchLatest §4-§5 (policies `deploy-test-switch-latest`,
# `package-mesh-version-cap`), phase P5: IMPLEMENTED and self-tested, and INERT. Nothing below runs
# unless a caller passes `--from-build-hosts` (resolution) or `--check-caps` (the cap validator).
# Phase P10 is the consumers adopting the flag, and only after phase P9 is verified — this mode has
# NO fallback to the newest-sealed path, so adopting it before the control instance serves a
# `latest` deployment reds that consumer by name, on purpose.
#
#   ONE read, `GET <api>/hosts` on the control instance (MeshWeaver.Plugins `Hosting/StandingBuildHosts` §7b):
#     {aliases:{latest:"<v>", previous:"<v>"}, versions:[{version, deploymentName, complete, maxReplicas, aliases, pinned, caps, cappedBy?}]}
#   * `pinned` counts the queued or running attempts pinned to a version; `caps` the package caps
#     that need it (anonymous). `cappedBy` (the capped packages' NAMES) is served only to the worker
#     token, so it is read only when `MW_BUILD_WORKER_TOKEN` is the bearer — and then it is REQUIRED,
#     because a worker answer without it means the token was not honoured. Anonymous, only `caps`.
#   * A 503 is the endpoint failing CLOSED on a listing it could not read completely: an OUTAGE,
#     retried inside a bounded window (`BUILD_API_OUTAGE_WINDOW_S`) and NEVER read as an empty
#     list — "nothing deployed" would send a deploy request for a version that is deployed, or drop
#     a package's retention.
#   * `latest` is `aliases.latest`, and it must name a retained version whose `complete` is true. The
#     set it names is then resolved EXACTLY like a freeze: that one CD run, sealed, its images
#     present — never a substitute.
#   * for a package whose cap forbids `latest`, the version is the highest `version` with
#     `complete == true` at or above the package's floor and at or below its cap.
#   * `complete` means the record holds that version's FULL set, so the chart renders its
#     Deployment. It is NOT "a pod is running": the control instance cannot observe pods truthfully
#     and KEDA scales an idle version to ZERO, so `/hosts` carries no `ready` and none is read here.
#     A complete version scaled to zero IS a valid target — a run pinned to it scales it up and a
#     host claims only after staging that set (Plugins `Hosting/StandingBuildHosts` §7b).
#   Alias and versions come from the same answer, so they cannot disagree about a switch that
#   happened between two reads. `MW_BUILD_API_TOKEN` is sent as a bearer when set.
#
# 🚨 A missing, unreadable or malformed answer is RED naming what to provision. It is NEVER "use
# the newest sealed set instead": that set may be one no deployment tested, which is the one thing
# the switch exists to prevent.

BUILD_API_TOKEN_ENV = "MW_BUILD_API_TOKEN"
BUILD_WORKER_TOKEN_ENV = "MW_BUILD_WORKER_TOKEN"
# A 503 from `GET /hosts` is a partial listing refused fail-closed (an outage): retried every
# BUILD_API_OUTAGE_POLL_S for at most BUILD_API_OUTAGE_WINDOW_S, then RED naming the outage.
BUILD_API_OUTAGE_WINDOW_S = 120.0
BUILD_API_OUTAGE_POLL_S = 10.0
LATEST_ALIAS = "latest"
BUILD_API_TIMEOUT_S = 30
CAP_FIELD = "maxMeshVersion"
FLOOR_FIELD = "minMeshVersion"
CAP_REASON_FIELD = "capReason"
CAP_TRACKING_FIELD = "capTracking"
NO_FALLBACK = ("It is never answered from the newest sealed set instead: that set may be one no "
               "build-server deployment tested (Doc/Architecture/DeployTestSwitchLatest §4).")


class Deployed(NamedTuple):
    """One retained build-server deployment as `GET <api>/hosts` reports it. `caps` is the anonymous
    count of package caps that need it; `capped_by` the packages' names, read ONLY with the worker
    token (None otherwise — never inferred from `caps`)."""
    version: str
    run: int
    complete: bool
    caps: int = 0
    capped_by: tuple[str, ...] | None = None


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """A 3xx is an answer, never followed: urllib would re-send the bearer token to `Location`."""
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: D401, ANN001
        return None


def build_api_base(api: str) -> str:
    """The build API base, validated: https (plain http only on loopback, where the self-test's fake
    server lives), no credentials in the URL, no query. Raises ResolutionError naming the fault."""
    value = (api or "").strip().rstrip("/")
    parsed = urllib.parse.urlsplit(value)
    loopback = parsed.hostname in ("127.0.0.1", "localhost", "::1")
    if not value or not parsed.netloc or parsed.scheme not in ("https", "http") \
            or (parsed.scheme == "http" and not loopback):
        raise ResolutionError(
            f"the build API `{api}` is not an https URL (e.g. https://<control instance>/api/builds). "
            "Provision the repository/organisation variable MW_BUILD_API and pass it as "
            "--from-build-hosts / --build-api.")
    if parsed.username or parsed.password or parsed.query or parsed.fragment:
        raise ResolutionError(f"the build API `{api}` carries credentials, a query or a fragment — "
                              f"pass the bare base URL and the token in {BUILD_API_TOKEN_ENV}.")
    return value


class HttpBuildHosts:
    """The control instance's build API, read over HTTP. The INTERFACE the resolver codes against is
    the two methods; the self-test drives this same class against a fake server."""

    def __init__(self, api: str, token: str = "", timeout: float = BUILD_API_TIMEOUT_S, worker_token: str = "",
                 outage_window: float = BUILD_API_OUTAGE_WINDOW_S, outage_poll: float = BUILD_API_OUTAGE_POLL_S,
                 sleep: Callable[[float], None] = time.sleep, clock: Callable[[], float] = time.monotonic):
        self.base = build_api_base(api)
        # The worker token, when given, IS the bearer: it is what makes `cappedBy` part of the answer.
        self.worker = bool(worker_token)
        self.token = worker_token or token
        self.timeout = timeout
        self.outage_window, self.outage_poll = outage_window, outage_poll
        self._sleep, self._clock = sleep, clock
        self._opener = urllib.request.build_opener(_NoRedirect)
        self.requests: list[str] = []
        self.outages = 0
        self._doc: dict | None = None

    def _get(self, route: str, what: str, provision: str) -> dict:
        """One read. A 503 is an OUTAGE (the endpoint refused a partial listing, fail closed):
        retried inside the outage window, never an empty answer; every other failure is RED at once."""
        deadline = self._clock() + self.outage_window
        while True:
            try:
                return self._get_once(route, what, provision)
            except _Outage as outage:
                if self._clock() >= deadline:
                    raise ResolutionError(
                        f"{what}: {outage.url} answered HTTP 503 for {int(self.outage_window)}s ({self.outages} "
                        "time(s)) — an OUTAGE: the control instance could not read the sets completely and "
                        "refused a partial listing (fail closed). It is never read as an empty list. "
                        f"Re-run once the control instance reads its records again. {NO_FALLBACK}") from None
                self._sleep(self.outage_poll)

    def _get_once(self, route: str, what: str, provision: str) -> dict:
        url = f"{self.base}/{route}"
        self.requests.append(route)
        headers = {"Accept": "application/json", "User-Agent": "resolve-platform"}
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        try:
            with self._opener.open(urllib.request.Request(url, headers=headers), timeout=self.timeout) as resp:
                raw = resp.read()
        except urllib.error.HTTPError as error:
            if error.code == 503:
                self.outages += 1
                raise _Outage(url) from None
            if error.code in (401, 403):
                raise ResolutionError(
                    f"{what}: {url} answered HTTP {error.code}. Provision {BUILD_API_TOKEN_ENV} (a "
                    f"credential the build API accepts for this read). {NO_FALLBACK}") from error
            if error.code == 404:
                raise ResolutionError(f"{what}: {url} answered HTTP 404 — {provision} {NO_FALLBACK}") from error
            raise ResolutionError(f"{what}: {url} answered HTTP {error.code}. {NO_FALLBACK}") from error
        except (urllib.error.URLError, TimeoutError, OSError) as error:
            raise ResolutionError(f"{what}: {url} is unreachable ({type(error).__name__}). {NO_FALLBACK}") from error
        try:
            doc = json.loads(raw.decode("utf-8"))
        except (UnicodeDecodeError, ValueError) as error:
            raise ResolutionError(f"{what}: {url} answered something that is not JSON. {NO_FALLBACK}") from error
        if not isinstance(doc, dict):
            raise ResolutionError(f"{what}: {url} answered JSON that is not an object. {NO_FALLBACK}")
        return doc

    def _hosts(self) -> dict:
        """`GET <api>/hosts`, read ONCE per instance: `{aliases:{latest, previous}, versions:[{version,
        complete, maxReplicas, …}]}` — the alias and the versions come from one answer, so they
        can never disagree about a switch that happened between two reads."""
        if self._doc is None:
            self._doc = self._get("hosts", "the build hosts",
                                  "this control instance does not serve `GET /api/builds/hosts` yet "
                                  "(Doc/Architecture/DeployTestSwitchLatest §4, phase P3).")
        return self._doc

    def latest(self) -> str:
        """The set `aliases.latest` names, canonical spelling. RED when the alias is absent, is not a
        platform set, or names a version that is not retained and COMPLETE (§4: "a missing, unreadable or
        not-complete alias is a RED job"). `ready` is never read — see the section comment."""
        doc = self._hosts()
        aliases = doc.get("aliases")
        value = aliases.get(LATEST_ALIAS) if isinstance(aliases, dict) else None
        name = canonical_set_name(value if isinstance(value, str) else None)
        if not name:
            raise ResolutionError(
                f"the build hosts' `latest`: {self.base}/hosts names no platform set as "
                f"aliases.{LATEST_ALIAS} (got {value!r}) — no deployment is switched to `latest` yet "
                f"(Doc/Architecture/DeployTestSwitchLatest phases P7-P9). {NO_FALLBACK}")
        row = next((d for d in self.deployed() if d.version == name), None)
        if row is None or not row.complete:
            raise ResolutionError(
                f"the build hosts' `latest`: aliases.{LATEST_ALIAS} names {name}, but "
                f"{'no retained deployment carries it' if row is None else 'its set is not complete in the record'} "
                f"(retained: {retained_text(self.deployed())}). {NO_FALLBACK}")
        return name

    def deployed(self) -> list[Deployed]:
        """Every retained deployment `GET /hosts` lists."""
        rows = self._hosts().get("versions")
        if not isinstance(rows, list):
            raise ResolutionError(f"the build hosts: {self.base}/hosts carries no `versions` list. {NO_FALLBACK}")
        out: list[Deployed] = []
        for row in rows:
            version = row.get("version") if isinstance(row, dict) else None
            name = canonical_set_name(version if isinstance(version, str) else None)
            if not name:
                raise ResolutionError(f"the build hosts: {self.base}/hosts lists {version!r}, which is "
                                      f"not a platform set. {NO_FALLBACK}")
            caps = row.get("caps", 0)
            if caps is None:
                caps = 0
            if type(caps) is not int or caps < 0:
                raise ResolutionError(f"the build hosts: {self.base}/hosts gives {name} `caps` {caps!r}, which is "
                                      f"not a count. {NO_FALLBACK}")
            capped_by = None
            if self.worker:  # `cappedBy` is the worker's view only; anonymous, it is never read
                names = row.get("cappedBy")
                if not isinstance(names, list) or not all(isinstance(n, str) for n in names):
                    raise ResolutionError(
                        f"the build hosts: {self.base}/hosts answered the worker token with no `cappedBy` list for "
                        f"{name} (got {names!r}) — the token was not honoured as the worker's, or the answer's "
                        f"shape changed; check {BUILD_WORKER_TOKEN_ENV}. {NO_FALLBACK}")
                capped_by = tuple(sorted(names))
            out.append(Deployed(name, int(match_set_name(name).group(2)), row.get("complete") is True, caps, capped_by))
        return out


class _Outage(Exception):
    """A 503 from the build API: retried by `HttpBuildHosts._get`, never seen by a caller."""

    def __init__(self, url: str):
        super().__init__(url)
        self.url = url


# ── a cap with no complete deployment: what `build-host-deploy-requested` needs ──
# The receiver (MeshWeaver.Plugins `BuildHostDeploy`, `Hosting/StandingBuildHosts` §7b) deploys
# `v/<version>` from the set's tester, portal and runner digests, plus `coreTestsDigest` exactly when
# the set names one. They are read from the registry the set was promoted into, by the version tag.
DEFAULT_RUNNER_IMAGE = "meshweaver.azurecr.io/mw-build-host"
DEFAULT_CORE_TESTS_IMAGE = "meshweaver.azurecr.io/mw-core-tests"
DEPLOY_VERSION = re.compile(r"^\d+\.\d+\.\d+$")


def deployable_version(cap: str) -> str:
    """The version a cap's deployment is requested as: the cap's own set, `x.y.z` (a 3.1 set). A
    retired `3.0.0-ci.<run>` set has no build-server deployment shape — RED, naming it. Pure."""
    name = canonical_set_name(cap) or ""
    if not DEPLOY_VERSION.fullmatch(name):
        raise ResolutionError(f"the cap {cap!r} names no deployable set (a build-server deployment is "
                              "`v/<x.y.z>`; a retired 3.0.0-ci set has none) — raise the cap to a 3.1 set")
    return name


def set_digests(resolve: Resolve, version: str, tester: str = DEFAULT_TESTER_IMAGE,
                portal: str = DEFAULT_PORTAL_IMAGE, runner: str = DEFAULT_RUNNER_IMAGE,
                core_tests: str = DEFAULT_CORE_TESTS_IMAGE) -> dict[str, str]:
    """`{testerDigest, portalDigest, runnerDigest[, coreTestsDigest]}` of the set `version` names,
    each by its version tag. A missing required image is RED naming it (a runner not built yet is
    the Deploy repository's build-host.yml's to build); the core-tests image is named only when the
    set has one."""
    out: dict[str, str] = {}
    for key, image, required in (("testerDigest", tester, True), ("portalDigest", portal, True),
                                 ("runnerDigest", runner, True), ("coreTestsDigest", core_tests, False)):
        digest = resolve(image, version)
        if digest is None:
            if required:
                raise ResolutionError(f"{image}:{version} does not exist — the set cannot be deployed without its "
                                      f"{key[:-6]} image" + (" (the runner is built by the Deploy repository's "
                                                             "build-host.yml for every armed or promoted set)"
                                                             if image == runner else ""))
            continue
        if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
            raise ResolutionError(f"{image}:{version} answered the digest {digest!r}, which is not sha256:<64 hex>")
        out[key] = digest
    return out


def set_run(text: str | None) -> int | None:
    """The CD run number a platform set names (both notations), or None — the run number is what
    `PlatformFloor` orders two published builds by (`PlatformReleaseOrder.BuildOrdinal`)."""
    m = match_set_name((text or "").strip())
    return int(m.group(2)) if m else None


def _split_version(text: str | None) -> tuple[list[int], list[str]] | None:
    """`(numeric core, pre-release identifiers)`, or None for a string that is no version — the
    Python twin of `PlatformReleaseOrder.TrySplit` (build metadata dropped, 1-4 numeric parts)."""
    value = (text or "").strip().split("+", 1)[0]
    if not value:
        return None
    core, dash, pre = value.partition("-")
    parts = core.split(".")
    if not 1 <= len(parts) <= 4 or not all(p.isdigit() and p.isascii() for p in parts):
        return None
    return [int(p) for p in parts], (pre.split(".") if dash else [])


def _build_ordinal(text: str | None) -> int | None:
    """The CD run a version was published by, or None — `PlatformReleaseOrder.BuildOrdinal`: `-dev`
    is 0, a `ci`/`edge` label followed by a number decides, else a SemVer-era patch above 0.

    🚨 A SET NAME is read by `set_run` FIRST (MeshWeaver#7390). The build hosts' rows are
    CANONICALISED (`canonical_set_name`), which rewrites the retired `3.0.0-rc9.ci.7824` as
    `3.0.0-rc9-ci.7824` — and that spelling splits into the identifiers `rc9-ci` and `7824`, so no
    `ci` label is followed by a number and this returned None while `set_run` read 7824.
    `floor_admits` then fell back to EQUAL cores and admitted a build below a package's run floor
    (`floor_admits('3.0.0-ci.7900', '3.0.0-rc9-ci.7824')` was True). Every set spelling the resolver
    writes or reads goes through `set_run`, so the two can no longer disagree on one."""
    run = set_run(text)
    if run is not None:
        return run
    split = _split_version(text)
    if split is None:
        return None
    core, pre = split
    if len(pre) == 1 and pre[0].lower() == "dev":
        return 0
    for label, number in zip(pre, pre[1:]):
        if label.lower() in ("ci", "edge") and number.isdigit() and number.isascii():
            return int(number)
    if len(pre) > 1 or (len(pre) == 1 and pre[0].lower() != "edge") or len(core) != 3:
        return None
    if (core[0], core[1]) < SEMVER_ERA_START or core[2] <= 0:
        return None
    return core[2]


def floor_admits(floor: str | None, version: str) -> bool:
    """Whether a release FLOOR (`minMeshVersion`) admits `version` — `PlatformFloor.Evaluate` in
    src/MeshWeaver.Plugin.Packaging/PlatformFloor.cs, of which only `Held` refuses. Two published
    builds compare by run number; otherwise the NUMERIC cores decide, so a release floor such as
    `3.1.0` admits `3.1.10412` and `4.0.0` does not. A comparison that cannot be made (an unreadable
    side, a source build, a labelled floor on an equal core) is advisory and admits, exactly as the
    installer does. Pure."""
    if floor is None or not floor.strip():
        return True
    f, v = _split_version(floor), _split_version(version)
    if f is None or v is None:
        return True
    fo, vo = _build_ordinal(floor), _build_ordinal(version)
    if fo == 0 or vo == 0:
        return True
    if fo is not None and vo is not None:
        return fo <= vo
    width = max(len(f[0]), len(v[0]))
    fc, vc = f[0] + [0] * (width - len(f[0])), v[0] + [0] * (width - len(v[0]))
    if fc == vc:
        return True  # equal cores: satisfied, or (a labelled floor) advisory — never held
    return fc < vc


class PackageBounds(NamedTuple):
    """A package's authored platform bounds, from `<Package>/index.json` `content`."""
    package: str
    floor: str | None
    cap: str | None
    reason: str | None
    tracking: str | None


def read_package_bounds(root: str) -> list[PackageBounds]:
    """Every top-level package of the tree at `root` (`<Package>/index.json`). An index.json that is
    not JSON is RED — a bound nobody can read is not "no bound"."""
    out: list[PackageBounds] = []
    for name in sorted(os.listdir(root)):
        path = os.path.join(root, name, "index.json")
        if name.startswith(".") or not os.path.isfile(path):
            continue
        try:
            with open(path, encoding="utf-8-sig") as handle:
                doc = json.load(handle)
        except ValueError as error:
            raise ResolutionError(f"{name}/index.json is not readable JSON ({error}) — its platform "
                                  "bounds cannot be read, and an unreadable cap is not 'no cap'.")
        content = doc.get("content") if isinstance(doc, dict) else None
        content = content if isinstance(content, dict) else {}

        def text(key: str) -> str | None:
            value = content.get(key)
            if value is None:
                return None
            if not isinstance(value, str):
                # 🚨 A bound of the wrong JSON type is NOT "no bound": `"maxMeshVersion": 10400`
                # read as absent would admit the package uncapped and drop it from the published
                # cap set (and with it its deployment's retention record).
                raise ResolutionError(
                    f"{name}/index.json: `{key}` is a JSON {type(value).__name__}, not a string — "
                    f"write it as a quoted platform version (e.g. \"{key}\": \"3.1.10400\"); a bound "
                    "of the wrong type is never read as no bound.")
            return value.strip() or None
        out.append(PackageBounds(name, text(FLOOR_FIELD), text(CAP_FIELD),
                                 text(CAP_REASON_FIELD), text(CAP_TRACKING_FIELD)))
    return out


def highest_in_range(floor: str | None, cap_run: int, deployed: list[Deployed]) -> Deployed | None:
    """The highest COMPLETE deployment (scaled to zero or not) the floor admits (`floor_admits`, release floors included) and
    at or below the cap, or None."""
    fits = [d for d in deployed if d.complete and d.run <= cap_run and floor_admits(floor, d.version)]
    return max(fits, key=lambda d: d.run) if fits else None


def retained_text(deployed: list[Deployed]) -> str:
    """The retained deployments as one readable list. Pure."""
    return ", ".join(d.version + ("" if d.complete else " (not complete)") for d in deployed) or "none"


def cap_shape_errors(bounds: list[PackageBounds]) -> list[str]:
    """The cap rules that need no build API: companions, shape, cap ≥ floor. Pure."""
    errors: list[str] = []
    for b in bounds:
        where = f"{b.package}/index.json"
        if b.cap is None:
            if b.reason or b.tracking:
                errors.append(f"{where}: `{CAP_REASON_FIELD}`/`{CAP_TRACKING_FIELD}` without a "
                              f"`{CAP_FIELD}` — remove them (a cap's companions describe a cap).")
            continue
        cap_run = set_run(b.cap)
        if cap_run is None:
            errors.append(f"{where}: `{CAP_FIELD}: {b.cap}` is not a platform set (`3.1.<run>`, or a "
                          "retired `3.0.0-ci.<run>`) — a cap must name a CD run the lineage can order.")
        if not b.reason:
            errors.append(f"{where}: `{CAP_FIELD}` needs `{CAP_REASON_FIELD}` — one line saying why "
                          "this package cannot build against `latest`.")
        if not b.tracking:
            errors.append(f"{where}: `{CAP_FIELD}` needs `{CAP_TRACKING_FIELD}` — the node path of the "
                          "item tracking the migration to `latest`.")
        if cap_run is not None and b.floor is not None:
            if _split_version(b.floor) is None:
                errors.append(f"{where}: `{FLOOR_FIELD}: {b.floor}` is not a platform version, so the "
                              f"cap `{b.cap}` cannot be ordered against it.")
            elif not floor_admits(b.floor, b.cap):
                errors.append(f"{where}: `{CAP_FIELD}: {b.cap}` is BELOW `{FLOOR_FIELD}: {b.floor}` — "
                              "no platform satisfies both.")
    return errors


def check_caps(bounds: list[PackageBounds], hosts: "HttpBuildHosts | None") -> list[str]:
    """Every cap rule (Doc/Architecture/DeployTestSwitchLatest §5). A tree with no cap needs no build
    API and is never read against one; a tree WITH a cap and no API is RED, naming it."""
    errors = cap_shape_errors(bounds)
    capped = [b for b in bounds if b.cap is not None and set_run(b.cap) is not None]
    if not capped:
        return errors
    if hosts is None:
        errors.append(f"{len(capped)} package(s) declare `{CAP_FIELD}` ({', '.join(b.package for b in capped)}), "
                      "and admitting a cap is read against the build API (is it stale? is its "
                      "deployment retained?). Provision MW_BUILD_API and pass it as --build-api.")
        return errors
    try:
        latest = hosts.latest()
    except ResolutionError as error:
        return errors + [str(error)]
    latest_run = set_run(latest)
    stale = [b for b in capped if set_run(b.cap) >= latest_run]
    for b in stale:
        errors.append(f"{b.package}/index.json: `{CAP_FIELD}: {b.cap}` admits `latest` ({latest}) — the "
                      "cap is stale, remove it (a cap that restricts nothing becomes a pin the day "
                      "`latest` overtakes it).")
    binding = [b for b in capped if b not in stale]
    if not binding:
        return errors
    try:
        deployed = hosts.deployed()
    except ResolutionError as error:
        return errors + [str(error)]
    for b in binding:
        if highest_in_range(b.floor, set_run(b.cap), deployed) is None:
            errors.append(
                f"{b.package}/index.json: no COMPLETE build-server deployment lies in "
                f"[{b.floor or 'no floor'}, {b.cap}] (retained: "
                f"{retained_text(deployed)}). "
                "The cap is not admitted: its deployment must be requested and tested first "
                "(the daily cap-debt lane publishes the cap as Hosting/BuildCaps/<package> and SENDS "
                "`build-host-deploy-requested` with reason `cap:<package>` for that sealed set, §5; the "
                "deployment then appears here).")
    return errors


def partition_packages(bounds: list[PackageBounds], hosts: "HttpBuildHosts", latest: str) -> dict[str, list[str]]:
    """`{set: [package, …]}` — the version each package builds against: `latest`, unless its cap
    forbids it, then the highest retained COMPLETE deployment inside its floor and cap. Any package with
    no fit is RED (ResolutionError naming floor, cap and what is retained). The per-version lookup is
    read only when some cap forbids `latest`."""
    latest_run = set_run(latest)
    shape = cap_shape_errors(bounds)
    if shape:
        raise ResolutionError("the package caps are malformed:\n  " + "\n  ".join(shape))
    out: dict[str, list[str]] = {}
    deployed: list[Deployed] | None = None
    problems: list[str] = []
    for b in bounds:
        cap_run = set_run(b.cap)
        if cap_run is None or cap_run >= latest_run:
            if not floor_admits(b.floor, latest):
                problems.append(f"{b.package}: its floor {b.floor} is above `latest` ({latest}) — it "
                                "waits for a newer switch.")
                continue
            out.setdefault(latest, []).append(b.package)
            continue
        if deployed is None:
            deployed = hosts.deployed()
        fit = highest_in_range(b.floor, cap_run, deployed)
        if fit is None:
            problems.append(f"{b.package}: no COMPLETE deployment in [{b.floor or 'no floor'}, {b.cap}] "
                            f"(retained: {retained_text(deployed)}).")
            continue
        out.setdefault(fit.version, []).append(b.package)
    if problems:
        raise ResolutionError("a package has no build-server deployment to build against — never a "
                              "silent pick of `latest` or of a version below its floor:\n  "
                              + "\n  ".join(problems))
    return out


def check_caps_main(root: str, api: str, token: str) -> int:
    """`--check-caps`: the cap validator `node-repo-validate.yml` runs on every satellite. Exit 1 on
    any finding, each printed as an error annotation; a tree with no cap is green and reads no API."""
    try:
        bounds = read_package_bounds(root)
        hosts = HttpBuildHosts(api, token) if api.strip() else None
    except ResolutionError as error:
        print(f"::error title=Package caps could not be checked::{error}")
        return 1
    capped = [b for b in bounds if b.cap is not None]
    errors = check_caps(bounds, hosts)
    for error in errors:
        print("::error title=Package platform cap::" + error.replace("\n", "%0A"))
    if errors:
        print(f"✗ {len(errors)} cap finding(s) over {len(bounds)} package(s) — "
              "Doc/Architecture/DeployTestSwitchLatest §5")
        return 1
    if not capped:
        print(f"✓ no package declares `{CAP_FIELD}` ({len(bounds)} package(s) read) — every package "
              "builds against `latest`; the build API was not needed")
    else:
        print(f"✓ {len(capped)} cap(s) admitted over {len(bounds)} package(s): "
              + ", ".join(f"{b.package} ≤ {b.cap}" for b in capped))
    return 0


def resolve_build_hosts(api: str, token: str, packages_root: str | None
                        ) -> tuple[str, "HttpBuildHosts", list[PackageBounds] | None]:
    """`(latest set, the build hosts, package bounds or None)` for `--from-build-hosts`, read BEFORE
    any GitHub read so an unreadable answer or a malformed cap is RED first. The partitions are NOT
    computed here: they are derived from the set the run actually TAKES (`build_hosts_rows`), which a
    freeze can make different from `latest`. Raises ResolutionError (RED)."""
    hosts = HttpBuildHosts(api, token)
    latest = hosts.latest()
    bounds = read_package_bounds(packages_root) if packages_root else None
    if bounds is not None:
        shape = cap_shape_errors(bounds)
        if shape:
            raise ResolutionError("the package caps are malformed:\n  " + "\n  ".join(shape))
    return latest, hosts, bounds


def build_hosts_rows(rows: dict[str, str], latest: str, hosts: "HttpBuildHosts",
                     bounds: list[PackageBounds] | None) -> dict[str, str]:
    """The build-hosts output keys over the rows of the set the run TOOK: `latest-deployment` is what
    the alias names, and `partitions` is derived from `rows["set"]` — so under an incident freeze the
    uncapped packages build on the FROZEN set the main `set` names, never on `latest` beside it.
    Raises ResolutionError (RED) when a package has no fit against that set."""
    out = dict(rows)
    out["latest-deployment"] = latest
    if bounds is not None:
        partitions = partition_packages(bounds, hosts, rows["set"])
        require_complete_deployment(partitions, rows["set"], latest, hosts)
        out["partitions"] = json.dumps(partitions, sort_keys=True, separators=(",", ":"))
    return out


def require_complete_deployment(partitions: dict[str, list[str]], taken: str, latest: str,
                                hosts: "HttpBuildHosts") -> None:
    """RED unless every package put on the set the run TOOK has a retained COMPLETE build-server
    deployment to build against. `latest` is already verified complete by `HttpBuildHosts.latest()`
    and a capped package's fit is chosen among complete deployments, so only a set that differs
    from `latest` — an incident freeze — needs this read: `choose()` proves the freeze's seal and
    images, never that the build hosts carry it (#7199 review)."""
    packages = partitions.get(taken)
    if not packages or set_run(taken) == set_run(latest):
        return
    row = next((d for d in hosts.deployed() if d.run == set_run(taken)), None)
    if row is not None and row.complete:
        return
    why = ("no retained deployment carries it" if row is None
           else "its deployment is not complete in the record")
    raise ResolutionError(
        f"the set this run took ({taken}) has no build-server deployment to build "
        f"{', '.join(packages)} against — {why} (retained: {retained_text(hosts.deployed())}). "
        "A freeze names ONE set and may not substitute `latest` for it: request and test the "
        "BuildHostDeploy of that sealed set first, then re-run.")


def baseline_for_mode(baseline: dict[str, str] | None, build_hosts: bool,
                      log: Callable[[str], None] = print) -> dict[str, str] | None:
    """The baseline `refresh` may keep — NONE in build-host mode. `refresh` keeps a baseline when the
    re-resolution fails or names an older set; with `--from-build-hosts` either would emit a `set`
    that disagrees with `latest-deployment` and `partitions`, so this mode verifies and emits the
    deployment it selected, or is RED. Pure apart from the log line."""
    if baseline is None or not build_hosts:
        return baseline
    log(f"::notice title=Baseline not consulted in build-host mode::{BASELINE_ENV} names "
        f"{baseline.get('set', baseline.get('run-number'))}; with --from-build-hosts the set is the "
        "one the build hosts' `latest` names, verified this run, or the run is RED — never a kept baseline")
    return None


class _FakeBuildApi:
    """A real HTTP server on loopback answering canned build-API routes, recording every request
    and the Authorization header it carried (the self-test's fake control instance)."""

    def __init__(self, routes: dict[str, tuple[int, str, dict[str, str]]]):
        import http.server
        import threading
        self.routes = routes
        self.seen: list[tuple[str, str]] = []
        fake = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):  # noqa: N802 — the stdlib's name
                route = self.path.split("/api/builds/", 1)[-1]
                fake.seen.append((route, self.headers.get("Authorization") or ""))
                status, body, headers = fake.routes.get(route, (404, '{"error":"no route"}', {}))
                self.send_response(status)
                for key, value in headers.items():
                    self.send_header(key, value)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(body.encode("utf-8"))

            def log_message(self, *args):  # silence the stdlib's access log
                return

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}/api/builds"
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    def __enter__(self) -> "_FakeBuildApi":
        self.thread.start()
        return self

    def __exit__(self, *exc) -> None:
        self.server.shutdown()
        self.server.server_close()


def self_test_lines() -> tuple[int, list[str]]:
    """THE DELIVERY LINES (policy `major-lines-run-separately`): two lines, `main` sealing 4.0.N and
    `main3` sealing 3.1.N, interleaved on ONE run counter. Each rule has its NEGATIVE control, and
    the last case puts the old hard-coded `branch=main` listing back and shows the line cases FAIL."""
    import subprocess
    failures: list[str] = []
    total = 0

    def check(name: str, ok: bool, detail: object = "") -> None:
        nonlocal total
        total += 1
        if not ok:
            failures.append(f"lines: {name} — {detail}")

    def red(fn: Callable[[], object]) -> str:
        try:
            fn()
        except ResolutionError as error:
            return str(error)
        return ""

    v4a, v4b, v3a, v3b = "4" * 40, "5" * 40, "3" * 40, "6" * 40
    props = {sha: PROPS.replace("3.0.0", version)
             for sha, version in ((v4a, "4.0.0"), (v4b, "4.0.0"), (v3a, "3.1.0"), (v3b, "3.1.0"))}
    listings = {"main": [_run(13205, v4a, branch="main"), _run(13190, v4b, branch="main")],
                "main3": [_run(13192, v3a, branch="main3"), _run(13180, v3b, branch="main3")]}
    every_run = [r for rows in listings.values() for r in rows]
    jobs = {int(r["id"]): _jobs() for r in every_run}

    def lined_fetch(seen: list[str]) -> Fetch:
        def fetch(path: str) -> dict:
            seen.append(path)
            if "/artifacts?name=promotion-record" in path:
                return {"total_count": 0, "artifacts": []}
            if f"/workflows/{CORE_CD_WORKFLOW}/runs?" in path:
                branch = urllib.parse.parse_qs(path.split("?", 1)[1]).get("branch", [""])[0]
                if "created=" in path:
                    return {"workflow_runs": []}
                page = int(re.search(r"[?&]page=(\d+)", path).group(1))
                return {"workflow_runs": listings.get(branch, []) if page == 1 else []}
            if "/jobs" in path:
                rows = jobs.get(int(re.search(r"/runs/(\d+)/jobs", path).group(1)), [])
                return {"total_count": len(rows), "jobs": rows}
            if "/actions/runs/" in path:
                run_id = int(path.rsplit("/", 1)[1])
                return next(r for r in every_run if r["id"] == run_id)
            if "Directory.Build.props" in path:
                sha = path.rsplit("ref=", 1)[1]
                return {"content": base64.b64encode(props[sha].encode()).decode()}
            raise AssertionError(path)
        return fetch

    def branches(seen: list[str]) -> list[str]:
        return [urllib.parse.parse_qs(p.split("?", 1)[1]).get("branch", [""])[0]
                for p in seen if f"/workflows/{CORE_CD_WORKFLOW}/runs?" in p and "created=" not in p]

    def pick(line: str, freeze: str | None = None, seen: list[str] | None = None,
             logs: list[str] | None = None) -> Chosen:
        return choose(lined_fetch(seen if seen is not None else []), None, DEFAULT_TESTER_IMAGE,
                      DEFAULT_PORTAL_IMAGE, freeze=freeze, line=line,
                      log=(logs if logs is not None else []).append, sleep=lambda _s: None)

    def take(line: str, **kw) -> Chosen:
        """`pick`, with a RED turned into a Chosen whose set name says RED — so a positive case that
        goes red is a reported FAILURE of that case, never a crash of the whole self-test."""
        try:
            return pick(line, **kw)
        except ResolutionError as error:
            return Chosen("", 0, "", f"RED: {str(error)[:160]}", {}, "")

    # ── which line: declared, fetched-at, or the declared default (said so) ──
    check("--line main3 serves main3", served_line("main3", {})[0] == "main3")
    check(f"{LINE_ENV}=main3 serves main3", served_line("", {LINE_ENV: "main3"})[0] == "main3")
    check("--line beats the environment", served_line("main", {LINE_ENV: "main3"})[0] == "main")
    check("the fetched-at ref names the line (scripts-ref main3)", served_line("", {}, "main3")[0] == "main3")
    check("refs/heads/main3 is the branch main3", served_line("refs/heads/main3", {})[0] == "main3")
    undeclared = served_line("", {}, "a" * 40)
    check("a sha scripts-ref is NOT a line: the default line, and the reason says NOT declared",
          undeclared[0] == DEFAULT_LINE and undeclared[1].startswith("NOT declared"), undeclared)
    check("nothing given: the default line, said NOT declared",
          served_line("", {})[1].startswith("NOT declared"))
    unknown = red(lambda: served_line("main4", {}))
    check("an undeclared --line is RED naming every declared line",
          "main4" in unknown and all(f"`{b}`" in unknown for b in DELIVERY_LINES), unknown)
    check(f"an undeclared {LINE_ENV} is RED too", "main4" in red(lambda: served_line("", {LINE_ENV: "main4"})))
    check("choose refuses an undeclared line by name", "main4" in red(lambda: pick("main4")))

    # ── the newest sealed set comes from the served line's runs ONLY ──
    seen: list[str] = []
    got = take("main3", seen=seen)
    check("line main3 takes the newest 3.1 set, not the newer-numbered 4.0 one",
          got.set_name == "3.1.13192" and got.sha == v3a, got.set_name)
    check("line main3 lists ONLY branch=main3", set(branches(seen)) == {"main3"}, branches(seen))
    seen = []
    got = take("main", seen=seen)
    check("line main takes the newest 4.0 set", got.set_name == "4.0.13205", got.set_name)
    check("line main lists ONLY branch=main", set(branches(seen)) == {"main"}, branches(seen))

    # ── a freeze is searched on the served line first, then on every other declared line ──
    seen, logs = [], []
    got = take("main", freeze="3.1.13192", seen=seen, logs=logs)
    check("a v4-line freeze of a main3 set finds it on main3", got.set_name == "3.1.13192", got.set_name)
    check("…searching the served line first, then main3, and stopping main below the run number",
          branches(seen) == ["main", "main3"], branches(seen))
    check("…and WARNS that the set was sealed on another line",
          any("Freeze on another core line" in entry for entry in logs) and "main3" in got.source, logs)
    seen, logs = [], []
    got = take("main3", freeze="3.1.13192", seen=seen, logs=logs)
    check("a v3-line freeze of a main3 set never lists main", branches(seen) == ["main3"]
          and not any("another core line" in entry for entry in logs), branches(seen))
    check("a sha freeze is found on the line that sealed it",
          take("main", freeze=v3b).set_name == "3.1.13180")
    missing = red(lambda: pick("main3", freeze="3.1.99999"))
    check("a freeze matching NO line is RED naming every line searched",
          "searched main3, main" in missing and "3.1.99999" in missing, missing)

    # ── the ceiling reads the dependent branch of the same line ──
    ceiling_seen: list[str] = []

    def ceiling_fetch(path: str) -> dict:
        ceiling_seen.append(path)
        return {"total_count": 0, "workflow_runs": []}
    main_passed_ceiling(ceiling_fetch, "Systemorph/Satellite", log=lambda _m: None,
                        sleep=lambda _s: None, branch="main3")
    listed = [p for p in ceiling_seen if f"/workflows/{SATELLITE_CD_WORKFLOW}/runs?" in p]
    check("the ceiling and its staleness probe list the satellite's main3",
          listed and all("branch=main3&" in p for p in listed), listed)
    check("the default line's satelliteRef keeps today's ceiling branch",
          DELIVERY_LINES[DEFAULT_LINE] == "main")

    # ── the mirror cannot drift from .github/delivery-lines.json ──
    beside = os.path.join(os.path.dirname(os.path.abspath(__file__)), DELIVERY_LINES_FILE)
    if os.path.isfile(beside):
        with open(beside, encoding="utf-8") as handle:
            declared_text = handle.read()
        drift = delivery_lines_drift(declared_text)
        check("DELIVERY_LINES / DEFAULT_LINE mirror .github/delivery-lines.json", not drift, drift)
        mutated = json.loads(declared_text)
        mutated["lines"].append({"branch": "main2", "satelliteRef": "main2"})
        check("…and a line added to the JSON alone is reported as drift (negative control)",
              bool(delivery_lines_drift(json.dumps(mutated))))
    check("unreadable delivery-lines.json is drift, never 'no drift'", bool(delivery_lines_drift("{")))

    # ── the CLI refuses an undeclared line before it reads anything ──
    env = {k: v for k, v in os.environ.items() if k not in ("GH_TOKEN", "GITHUB_TOKEN", LINE_ENV)}
    proc = subprocess.run([sys.executable, os.path.abspath(__file__), "--no-registry", "--line", "main4"],
                          capture_output=True, text=True, env=env, timeout=60)
    check("the CLI: --line main4 is RED as an unknown line (no token needed to say so)",
          proc.returncode == 1 and "Unknown core delivery line" in proc.stdout, proc.stdout[-300:])

    # ── NEGATIVE CONTROL: put the hard-coded `branch=main` back; the line cases must FAIL ──
    real_cd_runs = globals()["cd_runs"]

    def hard_coded_cd_runs(fetch: Fetch, page: int, line: str) -> list[dict]:
        data = fetch(f"/repos/{CORE_REPO}/actions/workflows/{CORE_CD_WORKFLOW}/runs"
                     f"?branch=main&per_page=100&page={page}")
        return list(data.get("workflow_runs") or [])
    globals()["cd_runs"] = hard_coded_cd_runs
    try:
        mutated_seen: list[str] = []
        try:
            outcome = pick("main3", seen=mutated_seen).set_name
        except ResolutionError as error:
            outcome = f"RED: {str(error)[:80]}"
        check("NEGATIVE CONTROL: with `branch=main` hard-coded, line main3 does NOT resolve 3.1.13192 "
              "(the line case above would fail)", outcome != "3.1.13192", outcome)
        check("NEGATIVE CONTROL: …and it listed branch=main for a main3 run",
              "main" in branches(mutated_seen), branches(mutated_seen))
    finally:
        globals()["cd_runs"] = real_cd_runs
    check("the real cd_runs is restored after the negative control",
          globals()["cd_runs"] is real_cd_runs)
    return total, failures


def self_test_build_hosts() -> tuple[int, list[str]]:
    """`--from-build-hosts` and the cap rules, against a fake build API serving `GET /hosts` in the
    shape the control instance answers (`{aliases:{latest, candidate, previous}, versions:[{version,
    deploymentName, complete, maxReplicas, aliases, pinned, pinnedBy}]}` — no `ready`; every fake row
    carries a LEGACY `ready` that CONTRADICTS `complete`, so a resolver that read it would fail), and, for the end-to-end case, the fake GitHub and registry the rest
    of the self-test uses. Every rule has a NEGATIVE control: the input that must make it fire, and
    the one that must not."""
    import subprocess
    import tempfile
    failures: list[str] = []
    total = 0

    def check(name: str, ok: bool, detail: object = "") -> None:
        nonlocal total
        total += 1
        if not ok:
            failures.append(f"build hosts: {name} — {detail}")

    def red(fn: Callable[[], object]) -> str:
        try:
            fn()
        except ResolutionError as error:
            return str(error)
        return ""

    def hosts(latest: object, *rows: tuple[str, bool]) -> tuple[int, str, dict[str, str]]:
        # `(version, complete)`. The decoy `ready: not complete` proves `ready` is never read: a
        # complete version reads as scaled to zero, an incomplete one as "ready".
        return 200, json.dumps({"aliases": {"latest": latest, "candidate": None, "previous": None},
                                "versions": [{"version": v, "deploymentName": "build-" + v.replace(".", "-"),
                                              "complete": c, "ready": not c, "maxReplicas": 2,
                                              "aliases": [], "pinned": False, "pinnedBy": []}
                                             for v, c in rows]}), {}

    def legacy(latest: str, *rows: tuple[str, bool]) -> tuple[int, str, dict[str, str]]:
        # The shape `/hosts` never serves: `ready` and no `complete`.
        return 200, json.dumps({"aliases": {"latest": latest, "previous": None},
                                "versions": [{"version": v, "ready": r, "maxReplicas": 2, "pinnedBy": []}
                                             for v, r in rows]}), {}

    route = "hosts"
    ready_latest = hosts("3.1.10412", ("3.1.10412", True))

    # ── `latest` ──
    with _FakeBuildApi({route: ready_latest}) as api:
        built = HttpBuildHosts(api.url, "tok")
        got = built.latest()
        built.deployed()
        check("latest is the set aliases.latest names — complete and scaled to zero (decoy "
              "`ready: false`) IS a target", got == "3.1.10412", got)
        check("the token is presented as a bearer, and /hosts is read ONCE for alias and versions",
              api.seen == [(route, "Bearer tok")], api.seen)
    with _FakeBuildApi({route: ready_latest}) as api:
        HttpBuildHosts(api.url, "").latest()
        check("NEGATIVE: no token, no Authorization header", api.seen == [(route, "")], api.seen)
    with _FakeBuildApi({}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("an absent endpoint (404) is RED and says it never falls back",
              "HTTP 404" in text and "never answered from the newest sealed set" in text, text)
    with _FakeBuildApi({route: (401, "{}", {})}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("a refused read names the credential to provision", BUILD_API_TOKEN_ENV in text, text)
    with _FakeBuildApi({route: hosts(None)}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("no switched deployment yet is RED, naming the phases", "P7-P9" in text, text)
    with _FakeBuildApi({route: hosts("main", ("3.1.10412", True))}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("an alias that is no set is RED", "names no platform set" in text, text)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", False))}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("a `latest` whose set is not complete in the record is RED (even with a decoy `ready: true`)",
              "not complete" in text, text)
    with _FakeBuildApi({route: legacy("3.1.10412", ("3.1.10412", True))}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("NEGATIVE: a row with `ready: true` and no `complete` is not a target — `ready` is never read",
              "not complete" in text, text)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10398", True))}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("a `latest` no retained deployment carries is RED", "no retained deployment" in text, text)
    with _FakeBuildApi({route: (200, "<html>", {})}) as api:
        text = red(lambda: HttpBuildHosts(api.url).latest())
        check("a non-JSON answer is RED", "not JSON" in text, text)
    with _FakeBuildApi({route: (302, "", {"Location": "/api/builds/elsewhere"}),
                        "elsewhere": ready_latest}) as api:
        text = red(lambda: HttpBuildHosts(api.url, "tok").latest())
        check("a redirect is never followed (the token would travel with it)",
              "HTTP 302" in text and [r for r, _ in api.seen] == [route], (text, api.seen))
    with _FakeBuildApi({}) as api:
        dead = api.url
    text = red(lambda: HttpBuildHosts(dead).latest())
    check("an unreachable endpoint is RED", "unreachable" in text, text)

    # ── a 503 is an OUTAGE (a partial listing refused fail closed): retried, never an empty list ──
    class _Clock:
        def __init__(self):
            self.now = 0.0

        def __call__(self) -> float:
            return self.now

        def sleep(self, seconds: float) -> None:
            self.now += seconds

    class _Flaky(_FakeBuildApi):
        """Answers 503 for the first `outages` reads of /hosts, then the listing."""
        def __init__(self, outages: int, then):
            super().__init__({route: then})
            self.left = outages
            fake, original = self, self.routes

            class Routes(dict):
                def get(self, key, default=None):
                    if key == route and fake.left > 0:
                        fake.left -= 1
                        return 503, '{"error":"a set could not be read"}', {}
                    return original.get(key, default)
            self.routes = Routes(original)

    clock = _Clock()
    with _Flaky(2, hosts("3.1.10412", ("3.1.10412", True))) as api:
        built = HttpBuildHosts(api.url, sleep=clock.sleep, clock=clock)
        got = red(lambda: built.latest()) or built.latest()
        check("a 503 from /hosts is an OUTAGE: retried inside the window, then the listing is read",
              got == "3.1.10412" and built.outages == 2 and len(api.seen) == 3, (got, built.outages, api.seen))
    clock = _Clock()
    with _Flaky(10_000, hosts("3.1.10412", ("3.1.10412", True))) as api:
        built = HttpBuildHosts(api.url, sleep=clock.sleep, clock=clock)
        text = red(lambda: built.deployed())
        check("NEGATIVE CONTROL: a 503 that outlasts the window is RED naming the OUTAGE — never an empty `versions`",
              "OUTAGE" in text and "never read as an empty list" in text
              and built.outages == int(BUILD_API_OUTAGE_WINDOW_S / BUILD_API_OUTAGE_POLL_S) + 1, (text, built.outages))
    clock = _Clock()
    with _FakeBuildApi({route: (500, "{}", {})}) as api:
        built = HttpBuildHosts(api.url, sleep=clock.sleep, clock=clock)
        text = red(lambda: built.latest())
        check("NEGATIVE: any OTHER 5xx is RED at once, never retried as an outage",
              "HTTP 500" in text and len(api.seen) == 1, (text, api.seen))

    # ── `caps` (anonymous) and `cappedBy` (the worker token only) ──
    def with_caps(*rows):
        return 200, json.dumps({"aliases": {"latest": "3.1.10412"}, "versions": [
            {"version": v, "deploymentName": "b", "complete": True, **extra} for v, extra in rows]}), {}
    with _FakeBuildApi({route: with_caps(("3.1.10412", {"caps": 0, "cappedBy": ["Leak"]}),
                                         ("3.1.10398", {"caps": 2}))}) as api:
        got = HttpBuildHosts(api.url).deployed()
        check("anonymously the CAPS COUNT is read and `cappedBy` never (even when served)",
              [(d.caps, d.capped_by) for d in got] == [(0, None), (2, None)], got)
    with _FakeBuildApi({route: with_caps(("3.1.10412", {"caps": 0, "cappedBy": []}),
                                         ("3.1.10398", {"caps": 2, "cappedBy": ["Zed", "Acme.Pkg"]}))}) as api:
        got = HttpBuildHosts(api.url, "api-tok", worker_token="worker-tok").deployed()
        check("with the worker token, `cappedBy` is read (the names), and the WORKER token is the bearer",
              [d.capped_by for d in got] == [(), ("Acme.Pkg", "Zed")] and api.seen == [(route, "Bearer worker-tok")],
              (got, api.seen))
    with _FakeBuildApi({route: with_caps(("3.1.10412", {"caps": 1}))}) as api:
        text = red(lambda: HttpBuildHosts(api.url, worker_token="worker-tok").deployed())
        check("NEGATIVE: a worker answer with no `cappedBy` is RED (the token was not honoured) — never 'no packages'",
              "no `cappedBy`" in text and BUILD_WORKER_TOKEN_ENV in text, text)
    with _FakeBuildApi({route: with_caps(("3.1.10412", {"caps": "2"}))}) as api:
        text = red(lambda: HttpBuildHosts(api.url).deployed())
        check("a `caps` that is not a count is RED", "not a count" in text, text)

    # ── what a cap's deploy request needs: the deployable version and the set's digests ──
    check("a 3.1 cap is deployed as its own version", deployable_version("3.1.10400") == "3.1.10400")
    check("NEGATIVE: a retired 3.0.0-ci cap has no deployment shape — RED",
          "no deployable set" in red(lambda: deployable_version("3.0.0-ci.9000")))
    dg = {k: "sha256:" + c * 64 for k, c in (("mw-plugin-test", "1"), ("memex-portal-ai", "2"),
                                              ("mw-build-host", "3"), ("mw-core-tests", "4"))}
    reg = _registry({(image, "3.1.10400"): d for image, d in dg.items()})
    check("the set's digests by its version tag, core tests included when the set has them",
          set_digests(reg, "3.1.10400") == {"testerDigest": dg["mw-plugin-test"], "portalDigest": dg["memex-portal-ai"],
                                            "runnerDigest": dg["mw-build-host"], "coreTestsDigest": dg["mw-core-tests"]})
    reg = _registry({(image, "3.1.10400"): d for image, d in dg.items() if image != "mw-core-tests"})
    check("a set with no core-tests image is deployed without coreTestsDigest (it names none)",
          "coreTestsDigest" not in set_digests(reg, "3.1.10400"))
    reg = _registry({(image, "3.1.10400"): d for image, d in dg.items() if image != "mw-build-host"})
    text = red(lambda: set_digests(reg, "3.1.10400"))
    check("NEGATIVE: a set with no RUNNER image cannot be deployed — RED naming it, nothing guessed",
          "mw-build-host:3.1.10400 does not exist" in text and "build-host.yml" in text, text)
    check("plain http off loopback is refused",
          "not an https URL" in red(lambda: build_api_base("http://control.example.com/api/builds")))
    check("credentials in the URL are refused",
          "credentials" in red(lambda: build_api_base("https://u:p@control.example.com/api/builds")))
    check("NEGATIVE: an https base is accepted",
          build_api_base("https://control.example.com/api/builds/") == "https://control.example.com/api/builds")

    # ── the cap's shape (no build API) ──
    B = PackageBounds
    ok = B("Pkg", "3.1.10300", "3.1.10400", "needs the old Foo API", "acme/Feedback/migrate-pkg")
    check("NEGATIVE: a well-formed cap has no shape error", cap_shape_errors([ok]) == [], cap_shape_errors([ok]))
    check("a cap below its floor is RED",
          any("BELOW" in e for e in cap_shape_errors([ok._replace(floor="3.1.10500")])))
    check("a cap equal to its floor is accepted", cap_shape_errors([ok._replace(floor="3.1.10400")]) == [])
    check("a cap that is no platform set is RED",
          any("not a platform set" in e for e in cap_shape_errors([ok._replace(cap="1.0.0")])))
    check("a cap without capReason is RED",
          any(CAP_REASON_FIELD in e for e in cap_shape_errors([ok._replace(reason=None)])))
    check("a cap without capTracking is RED",
          any(CAP_TRACKING_FIELD in e for e in cap_shape_errors([ok._replace(tracking=None)])))
    check("companions without a cap are RED",
          any("without a" in e for e in cap_shape_errors([B("Pkg", None, None, "why", None)])))
    check("NEGATIVE: an uncapped package with a floor has no error",
          cap_shape_errors([B("Pkg", "3.1.1", None, None, None)]) == [])
    check("the two notations order by run number (3.0.0-ci.N below 3.1.M)",
          cap_shape_errors([ok._replace(floor="3.0.0-ci.9000", cap="3.1.10400")]) == [])

    # ── admission (check_caps) ──
    uncapped = [B("A", "3.1.10300", None, None, None)]
    with _FakeBuildApi({}) as api:
        check("NEGATIVE: a tree with no cap passes and reads NOTHING",
              check_caps(uncapped, HttpBuildHosts(api.url)) == [] and api.seen == [], api.seen)
    check("a cap with no build API is RED naming MW_BUILD_API",
          any("MW_BUILD_API" in e for e in check_caps([ok], None)))
    with _FakeBuildApi({route: hosts("3.1.10400", ("3.1.10400", True))}) as api:
        errors = check_caps([ok], HttpBuildHosts(api.url))
        check("a cap that admits `latest` is stale — RED", any("stale" in e for e in errors), errors)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10390", True))}) as api:
        errors = check_caps([ok], HttpBuildHosts(api.url))
        check("NEGATIVE: a binding cap with a COMPLETE deployment in range (scaled to zero) is admitted",
              errors == [], errors)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10390", False),
                                     ("3.1.10200", True))}) as api:
        errors = check_caps([ok], HttpBuildHosts(api.url))
        check("a binding cap with no COMPLETE deployment in range is not admitted",
              any("not admitted" in e and "(not complete)" in e for e in errors), errors)

    # ── partitions ──
    capped = ok._replace(package="Capped")
    pkgs = [B("Free", "3.1.10300", None, None, None), capped]
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10405", False),
                                     ("3.1.10398", True), ("3.1.10390", True), ("3.1.10420", True))}) as api:
        built = HttpBuildHosts(api.url)
        parts = partition_packages(pkgs, built, built.latest())
        check("an uncapped package builds on `latest`; a capped one on the HIGHEST COMPLETE version in "
              "its range (out-of-range 10420 skipped)",
              parts == {"3.1.10412": ["Free"], "3.1.10398": ["Capped"]}, parts)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10399", False),
                                     ("3.1.10398", True))}) as api:
        built = HttpBuildHosts(api.url)
        parts = partition_packages([capped], built, built.latest())
        check("a version NOT complete inside the range is never taken (10399 skipped for 10398)",
              parts == {"3.1.10398": ["Capped"]}, parts)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True))}) as api:
        built = HttpBuildHosts(api.url)
        text = red(lambda: partition_packages(pkgs, built, built.latest()))
        check("a capped package with no deployment in range is RED, never `latest`",
              "never a silent pick of `latest`" in text and "Capped" in text, text)
    with _FakeBuildApi({route: ready_latest}) as api:
        built = HttpBuildHosts(api.url)
        text = red(lambda: partition_packages([B("Ahead", "3.1.10500", None, None, None)], built, built.latest()))
        check("a floor above `latest` is RED, never a pick below the floor", "above `latest`" in text, text)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10290", True))}) as api:
        built = HttpBuildHosts(api.url)
        text = red(lambda: partition_packages([capped], built, built.latest()))
        check("a deployment below the floor is never taken for a capped package", "Capped" in text, text)

    # ── release floors follow PlatformFloor.Evaluate (#7192 review): run numbers between two
    #    published builds, numeric cores otherwise — consistently in validation, range and partition ──
    check("a release floor 3.1.0 admits 3.1.10412; 4.0.0 does not; a run floor orders by run",
          floor_admits("3.1.0", "3.1.10412") and not floor_admits("4.0.0", "3.1.10412")
          and not floor_admits("3.1.10500", "3.1.10412") and floor_admits("3.0.0-ci.9000", "3.1.10400")
          and floor_admits("3.0.0", "3.0.0-ci.7977") and not floor_admits("3.1.0", "3.0.0-ci.9999")
          and floor_admits(None, "3.1.10412"))
    check("a cap with a RELEASE floor (3.1.0) is well-formed — the floor is a version, not a set",
          cap_shape_errors([ok._replace(floor="3.1.0")]) == [], cap_shape_errors([ok._replace(floor="3.1.0")]))
    check("a release floor ABOVE the cap (4.0.0 over 3.1.10400) is RED",
          any("BELOW" in e for e in cap_shape_errors([ok._replace(floor="4.0.0")])))
    check("a floor that is no version at all is RED next to a cap",
          any("not a platform version" in e for e in cap_shape_errors([ok._replace(floor="main")])))
    with _FakeBuildApi({route: ready_latest}) as api:
        built = HttpBuildHosts(api.url)
        text = red(lambda: partition_packages([B("Next", "4.0.0", None, None, None)], built, built.latest()))
        check("an uncapped package with release floor 4.0.0 is RED on latest 3.1.10412, never put on it",
              "above `latest`" in text and "Next" in text, text)
        parts = partition_packages([B("Line", "3.1.0", None, None, None)], built, built.latest())
        check("NEGATIVE: an uncapped package with release floor 3.1.0 builds on latest 3.1.10412",
              parts == {"3.1.10412": ["Line"]}, parts)
    # ── #7390: a CANONICALISED retired-notation set orders by its run, like the raw spelling ──
    check("a canonicalised retired set (3.0.0-rc9-ci.7824) is below a run floor 3.0.0-ci.7900",
          not floor_admits("3.0.0-ci.7900", "3.0.0-rc9-ci.7824")
          and not floor_admits("3.0.0-ci.7900", "3.0.0-rc9.ci.7824")
          and floor_admits("3.0.0-ci.7800", "3.0.0-rc9-ci.7824")
          and _build_ordinal("3.0.0-rc9-ci.7824") == set_run("3.0.0-rc9-ci.7824") == 7824,
          (_build_ordinal("3.0.0-rc9-ci.7824"), set_run("3.0.0-rc9-ci.7824")))
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.0.0-rc9.ci.7824", True), ("3.0.0-ci.7950", True))}) as api:
        rows = HttpBuildHosts(api.url).deployed()
        fit = highest_in_range("3.0.0-ci.7900", 9999, rows)
        check("the range over canonicalised /hosts rows never picks a retired build below the floor",
              [r.version for r in rows] == ["3.0.0-rc9-ci.7824", "3.0.0-ci.7950"]
              and fit is not None and fit.version == "3.0.0-ci.7950"
              and highest_in_range("3.0.0-ci.7960", 9999, rows) is None, (rows, fit))
    deployed_rows = [Deployed("3.1.10398", 10398, True), Deployed("3.0.0-ci.9000", 9000, True)]
    fit = highest_in_range("3.1.0", 10400, deployed_rows)
    check("the range honours a release floor: 3.1.0 admits 3.1.10398, never 3.0.0-ci.9000",
          fit is not None and fit.version == "3.1.10398"
          and highest_in_range("3.1.0", 9500, deployed_rows) is None, fit)

    # ── a bound of the wrong JSON type is RED, never "no bound" (#7192 review) ──
    with tempfile.TemporaryDirectory() as typed:
        os.makedirs(os.path.join(typed, "Numeric"))
        with open(os.path.join(typed, "Numeric", "index.json"), "w", encoding="utf-8") as handle:
            json.dump({"id": "Numeric", "content": {CAP_FIELD: 10400}}, handle)
        text = red(lambda: read_package_bounds(typed))
        check("`maxMeshVersion: 10400` (a number) is RED naming the field and the type",
              CAP_FIELD in text and "int" in text and "Numeric" in text, text)
        with open(os.path.join(typed, "Numeric", "index.json"), "w", encoding="utf-8") as handle:
            json.dump({"id": "Numeric", "content": {CAP_FIELD: None, FLOOR_FIELD: "  ", CAP_REASON_FIELD: ""}}, handle)
        got = read_package_bounds(typed)
        check("NEGATIVE: null, blank and empty bounds still read as absent",
              got == [PackageBounds("Numeric", None, None, None, None)], got)

    # ── a freeze in build-host mode: the partitions follow the set TAKEN (#7192 review, P1) ──
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10398", True))}) as api:
        built = HttpBuildHosts(api.url)
        free = [B("Free", None, None, None, None)]
        frozen = build_hosts_rows({"set": "3.1.10398", "run-number": "10398"}, built.latest(), built, free)
        check("under a freeze to 3.1.10398 an uncapped package builds on the FROZEN set, not on latest",
              json.loads(frozen["partitions"]) == {"3.1.10398": ["Free"]}
              and frozen["latest-deployment"] == "3.1.10412" and frozen["set"] == "3.1.10398", frozen)
        unfrozen = build_hosts_rows({"set": "3.1.10412", "run-number": "10412"}, built.latest(), built, free)
        check("NEGATIVE CONTROL: without a freeze the set taken IS latest, and so are the partitions",
              json.loads(unfrozen["partitions"]) == {"3.1.10412": ["Free"]}, unfrozen)
        check("no --packages-root: no `partitions` key, `latest-deployment` still written",
              "partitions" not in build_hosts_rows({"set": "3.1.10412"}, "3.1.10412", built, None))

    # ── a freeze must name a retained COMPLETE deployment before packages build on it (#7199 review) ──
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10398", False))}) as api:
        built = HttpBuildHosts(api.url)
        free = [B("Free", None, None, None, None)]
        text = red(lambda: build_hosts_rows({"set": "3.1.10398", "run-number": "10398"},
                                            built.latest(), built, free))
        check("under a freeze to a set whose deployment is NOT complete, the partition is RED naming it",
              "3.1.10398" in text and "not complete" in text and "Free" in text, text)
        text = red(lambda: build_hosts_rows({"set": "3.1.10390", "run-number": "10390"},
                                            built.latest(), built, free))
        check("under a freeze to a set no retained deployment carries, the partition is RED naming it",
              "3.1.10390" in text and "no retained deployment" in text and "Free" in text, text)
    with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10398", True))}) as api:
        built = HttpBuildHosts(api.url)
        frozen = build_hosts_rows({"set": "3.1.10398", "run-number": "10398"}, built.latest(), built,
                                  [B("Free", None, None, None, None)])
        check("NEGATIVE CONTROL: a freeze to a retained COMPLETE deployment still partitions onto it",
              json.loads(frozen["partitions"]) == {"3.1.10398": ["Free"]}, frozen)

    # ── build-host mode keeps NO baseline (#7192 review, P1) ──
    base = {"set": "3.1.10412", "run-number": "10412"}
    quiet_log: list[str] = []

    def failing() -> Chosen:
        raise ResolutionError("the selected deployment's images are gone")
    kept, _ = refresh(base, failing, log=quiet_log.append)
    check("NEGATIVE CONTROL: refresh() keeps a baseline when the re-resolution fails — the hazard",
          kept["set"] == "3.1.10412" and kept["override"] == "false", kept)
    notes: list[str] = []
    check("in build-host mode the baseline is not consulted (so a failed verification is RED) and says so",
          baseline_for_mode(base, True, notes.append) is None and any("not consulted" in n for n in notes), notes)
    check("NEGATIVE: outside build-host mode the baseline is kept for refresh()",
          baseline_for_mode(base, False, notes.append) is base)

    # ── end to end: `latest` resolves through the freeze path — that set or RED ──
    sha_a, sha_b = "a" * 40, "b" * 40
    d1, d2 = "sha256:" + "1" * 64, "sha256:" + "2" * 64
    runs = [_run(8207, sha_a), _run(8203, sha_b)]
    registry = _registry({("mw-plugin-test", "3.0.0-ci.8207"): d1, ("memex-portal-ai", "3.0.0-ci.8207"): d2,
                          ("mw-plugin-test", "3.0.0-ci.8203"): d1, ("memex-portal-ai", "3.0.0-ci.8203"): d2,
                          ("mw-plugin-test", sha_a[:7]): d1, ("memex-portal-ai", sha_a[:7]): d2,
                          ("mw-plugin-test", sha_b[:7]): d1, ("memex-portal-ai", sha_b[:7]): d2})
    jobs = {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}
    quiet: list[str] = []
    newest = choose(_fetch_for(runs, jobs), registry, DEFAULT_TESTER_IMAGE, DEFAULT_PORTAL_IMAGE, log=quiet.append)
    with _FakeBuildApi({route: hosts("3.0.0-ci.8203", ("3.0.0-ci.8203", True))}) as api:
        latest, _, _ = resolve_build_hosts(api.url, "", None)
        took = choose(_fetch_for(runs, jobs), registry, DEFAULT_TESTER_IMAGE, DEFAULT_PORTAL_IMAGE,
                      freeze=latest, log=quiet.append, freeze_source="the build hosts' `latest` deployment")
    check("NEGATIVE CONTROL: without the mode the newest sealed set (8207) is taken", newest.run_number == 8207, newest)
    check("with the mode the set `latest` names (8203) is taken, not the newer sealed 8207, and says so",
          took.run_number == 8203 and took.source == "the build hosts' `latest` deployment", took)
    unsealed = {1000 + 8207: _jobs(), 1000 + 8203: _jobs(bake="failure")}
    text = red(lambda: choose(_fetch_for(runs, unsealed), registry, DEFAULT_TESTER_IMAGE, DEFAULT_PORTAL_IMAGE,
                              freeze="3.0.0-ci.8203", log=quiet.append, freeze_source="x"))
    check("a `latest` whose set is not sealed is RED — never a substitute", bool(text), text)

    # ── the CLI: OFF by default, RED with no fallback when on ──
    script = os.path.abspath(__file__)

    def cli(*args: str, env: dict[str, str] | None = None) -> subprocess.CompletedProcess:
        base = {k: v for k, v in os.environ.items()
                if k not in ("GH_TOKEN", "GITHUB_TOKEN", "GITHUB_OUTPUT", "GITHUB_STEP_SUMMARY", BASELINE_ENV,
                             BUILD_API_TOKEN_ENV, "MW_BUILD_API")}
        return subprocess.run([sys.executable, "-I", script, *args], capture_output=True, text=True,
                              env={**base, **(env or {})}, timeout=120)

    with _FakeBuildApi({route: ready_latest}) as api:
        proc = cli("--no-registry", env={"MW_BUILD_API": api.url})
        check("OFF by default: without --from-build-hosts the build API is never read (even with "
              "MW_BUILD_API set)", api.seen == [] and proc.returncode == 1 and "No GitHub token" in proc.stdout,
              (api.seen, proc.stdout[-300:]))
    with _FakeBuildApi({}) as api:
        proc = cli("--no-registry", "--from-build-hosts", api.url, env={"GH_TOKEN": "x"})
        check("ON with an absent endpoint: exit 1 before any GitHub read, naming the no-fallback rule",
              proc.returncode == 1 and "never answered from the newest sealed set" in proc.stdout
              and "Platform for this run" not in proc.stdout, proc.stdout[-500:])
    proc = cli("--no-registry", "--from-build-hosts", "https://control.example.com/api/builds",
               "--passed-on-main", "Systemorph/MeshWeaver.Plugins", env={"GH_TOKEN": "x"})
    check("--from-build-hosts with the main ceiling is refused (one names a deployment, the other a "
          "listing)", proc.returncode == 1 and "cannot be combined" in proc.stdout, proc.stdout[-300:])
    proc = cli("--no-registry", "--packages-root", ".", env={"GH_TOKEN": "x"})
    check("--packages-root without --from-build-hosts is refused",
          proc.returncode == 1 and "--packages-root" in proc.stdout, proc.stdout[-300:])
    with tempfile.TemporaryDirectory() as root:
        def write(package: str, text: str) -> None:
            os.makedirs(os.path.join(root, package), exist_ok=True)
            with open(os.path.join(root, package, "index.json"), "w", encoding="utf-8") as handle:
                handle.write(text)
        write("Free", json.dumps({"id": "Free", "content": {FLOOR_FIELD: "3.1.10300"}}))
        proc = cli("--check-caps", "--root", root)
        check("NEGATIVE: --check-caps on a tree with no cap is green with no build API",
              proc.returncode == 0 and "no package declares" in proc.stdout, proc.stdout[-300:])
        write("Capped", json.dumps({"id": "Capped", "content": {FLOOR_FIELD: "3.1.10300", CAP_FIELD: "3.1.10400",
                                                                CAP_REASON_FIELD: "r", CAP_TRACKING_FIELD: "t"}}))
        proc = cli("--check-caps", "--root", root)
        check("--check-caps on a capped tree with no build API is RED",
              proc.returncode == 1 and "MW_BUILD_API" in proc.stdout, proc.stdout[-300:])
        with _FakeBuildApi({route: hosts("3.1.10412", ("3.1.10412", True), ("3.1.10399", True))}) as api:
            proc = cli("--check-caps", "--root", root, "--build-api", api.url)
            check("--check-caps admits a cap whose deployment is retained and complete",
                  proc.returncode == 0 and "1 cap(s) admitted" in proc.stdout, proc.stdout[-300:])
        write("Broken", "{not json")
        proc = cli("--check-caps", "--root", root)
        check("an unreadable index.json is RED, never 'no cap'",
              proc.returncode == 1 and "not readable JSON" in proc.stdout, proc.stdout[-300:])
    return total, failures


# ───────────────────────────────── self-test ──────────────────────────────────────────────

def _run(number: int, sha: str, status: str = "completed", conclusion: str = "success",
         branch: str = "main", created_at: str | None = None) -> dict:
    # `created_at` is ABSENT unless a case sets it: a dated default would age past
    # LISTING_MAX_AGE_HOURS on the wall clock and red every case the day after it was written.
    row = {"id": 1000 + number, "run_number": number, "head_sha": sha, "status": status,
           "conclusion": conclusion, "head_branch": branch,
           "html_url": f"https://github.com/{CORE_REPO}/actions/runs/{1000 + number}"}
    if created_at is not None:
        row["created_at"] = created_at
    return row


def _jobs(promote="success", verify="success", bake="success", plugins="absent") -> list[dict]:
    """A core CD run's jobs. `plugins` adds the RETIRED core Plugins seal job (MeshWeaver#6615) in
    that state — `absent` by default, as on every core run since #6143. It is kept so a case (and
    a satellite's test of this canonical) can prove that job decides NOTHING."""
    def job(name: str, state: str) -> dict:
        if state == "in progress":
            return {"name": name, "status": "in_progress", "conclusion": None}
        if state == "absent":
            return {}
        return {"name": name, "status": "completed", "conclusion": state,
                "completed_at": "2026-09-12T12:00:00Z"}
    rows = [job("Promote: tag the full set (all-or-nothing)", promote),
            job("Verify every image shipped", verify),
            job("Bake platform content in the shipped image + publish (linux-x64)", bake),
            job(f"{RETIRED_PLUGINS_SEAL_JOB} / Bake + publish", plugins),
            job(f"{RETIRED_PLUGINS_SEAL_JOB} / Register", plugins),
            {"name": "Assert the inputs exist", "status": "completed", "conclusion": "success"}]
    return [r for r in rows if r]


PROPS = '<Project>\n  <PropertyGroup>\n    <PlatformVersion Condition="\'$(PlatformVersion)\' == \'\'">3.0.0</PlatformVersion>\n  </PropertyGroup>\n</Project>'


def _fetch_for(runs: list[dict], jobs_by_run: dict[int, list[dict]],
               props: str | None = PROPS) -> Fetch:
    def fetch(path: str) -> dict:
        if "/artifacts?name=promotion-record" in path:
            return {"total_count": 0, "artifacts": []}
        if "/runs?" in path:
            if "created=" in path:
                return {"workflow_runs": []}
            page = int(re.search(r"[?&]page=(\d+)", path).group(1))
            return {"workflow_runs": runs if page == 1 else []}
        if "/jobs" in path:
            run_id = int(re.search(r"/runs/(\d+)/jobs", path).group(1))
            rows = jobs_by_run.get(run_id, [])
            return {"total_count": len(rows), "jobs": rows}
        if "/actions/runs/" in path:
            run_id = int(path.rsplit("/", 1)[1])
            return next(r for r in runs if r["id"] == run_id)
        if "Directory.Build.props" in path:
            if props is None:
                raise ResolutionError("no props")
            return {"content": base64.b64encode(props.encode()).decode()}
        raise AssertionError(path)
    return fetch


def _registry(present: dict[tuple[str, str], str]) -> Resolve:
    def resolve(image: str, tag: str) -> str | None:
        return present.get((image.rsplit("/", 1)[1], tag))
    return resolve


def code_blames_token(text: str) -> bool:
    """The 4xx verdict's wording — which a 5xx must never carry."""
    return "revoked token" in text


def self_test() -> int:
    tester, portal = DEFAULT_TESTER_IMAGE, DEFAULT_PORTAL_IMAGE
    A = "a" * 40
    B = "b" * 40
    C = "c" * 40
    D1, D2, D3, D4 = "sha256:" + "1" * 64, "sha256:" + "2" * 64, "sha256:" + "3" * 64, "sha256:" + "4" * 64
    full = {("mw-plugin-test", "3.0.0-ci.8207"): D1, ("memex-portal-ai", "3.0.0-ci.8207"): D2,
            ("mw-plugin-test", "3.0.0-ci.8203"): D3, ("memex-portal-ai", "3.0.0-ci.8203"): D4,
            ("mw-plugin-test", A[:7]): D1, ("memex-portal-ai", A[:7]): D2,
            ("mw-plugin-test", B[:7]): D3, ("memex-portal-ai", B[:7]): D4}
    two = [_run(8207, A), _run(8203, B)]
    failures: list[str] = []
    logs: list[str] = []
    # `--from-build-hosts` and the package caps (Doc/Architecture/DeployTestSwitchLatest §4-§5).
    total, failures = self_test_build_hosts()
    # The delivery lines (policy `major-lines-run-separately`), with the hard-coded-main control.
    lines_total, lines_failures = self_test_lines()
    total += lines_total
    failures += lines_failures

    # ── the SemVer notation (policy `platform-semver-versioning`): both notations, ONE lineage ──
    def _parsed(text: str):
        m = match_set_name(text)
        return (m.group(1), m.group(2)) if m else None

    def _freeze(text: str):
        try:
            return parse_freeze(text)
        except ResolutionError as error:
            return f"refused: {error}"

    for name, got, want in (
        ("old notation parses", _parsed("3.0.0-ci.9999"), ("3.0.0", "9999")),
        ("retired .ci. parses", _parsed("3.0.0-rc9.ci.7824"), ("3.0.0-rc9", "7824")),
        ("SemVer notation parses: line 3.1.0, run = patch", _parsed("3.1.10000"), ("3.1.0", "10000")),
        ("a clean 3.0.x below the boundary is NO set", _parsed("3.0.0"), None),
        ("a zero patch is a floor or a release, NO set", _parsed("3.1.0"), None),
        ("a pointer is no set", _parsed("3.1-latest"), None),
        ("the withdrawn slip keeps its ci number", _parsed("3.1.0-ci.7841"), ("3.1.0", "7841")),
        ("compose: an old line mints -ci.<run>", compose_set_name("3.0.0", 9999), "3.0.0-ci.9999"),
        ("compose: a SemVer line mints <major>.<minor>.<run>", compose_set_name("3.1.0", 10000), "3.1.10000"),
        ("compose: a minor bump keeps the notation", compose_set_name("3.2.0", 10400), "3.2.10400"),
        ("a freeze in the SemVer notation is a set", _freeze("3.1.10000"), ("set", "3.1.10000")),
        ("a freeze in the old notation is unchanged", _freeze("3.0.0.ci.8203"), ("set", "3.0.0-ci.8203")),
        # The line alone cannot decide the notation: the withdrawn slip is `3.1.0-ci.<n>` on a
        # SemVer-era line, and re-composing it from (3.1.0, 7841) spells the nonexistent `3.1.7841`.
        ("a freeze of the withdrawn slip keeps its notation", _freeze("3.1.0-ci.7841"), ("set", "3.1.0-ci.7841")),
        ("compose: the withdrawn slip's runs keep -ci.<run>", compose_set_name("3.1.0", 7841), "3.1.0-ci.7841"),
        ("compose: the first run past the slip is SemVer", compose_set_name("3.1.0", 7842), "3.1.7842"),
        ("canonical: a written SemVer name is kept", canonical_set_name("3.1.10000"), "3.1.10000"),
        ("canonical: the retired .ci. separator becomes -ci.", canonical_set_name("3.0.0-rc9.ci.7824"), "3.0.0-rc9-ci.7824"),
        ("canonical: a non-set is None", canonical_set_name("3.1.0"), None),
        ("notice: old notation", notice_set_number("3.0.0-ci.8207 — core aaaaaaaaa (x)"), 8207),
        ("notice: SemVer notation", notice_set_number("3.1.10000 — core aaaaaaaaa (x)"), 10000),
        ("notice: a clean 3.0.0 names no set", notice_set_number("3.0.0 — core aaaaaaaaa"), None),
    ):
        total += 1
        if got != want:
            failures.append(f"semver notation: {name}: got {got!r}, want {want!r}")

    # ── the final publication receipt: ONE rule for the resolver and the bake's self-check ──
    # The REAL receipt of core CD #12463's bake job 125766424253, byte for byte: a scheduled
    # bake-only reconcile of 6c982c1 publishing under the release #12461 minted. Refused on main
    # as "incomplete or inconsistent" (release != run), which red MeshWeaver.Plugins#4924.
    reconcile = ("identity=c003e001 arch=linux-x64 source=meshweaver-content "
                 "source-sha=6c982c1cd4ccae53c5210979f9d7a2149d279368 bundles=1 surface=true "
                 "targets-published=0 targets-converged=0 targets-already=2 targets-superseded=0 "
                 "release=3.1.12461 release-markers=2 release-surfaces=2")
    import tempfile
    for name, record, run, want_ok in (
        ("a bake-only reconcile under the release an earlier run minted verifies", reconcile, 12463, True),
        ("the minting run's own receipt verifies", reconcile, 12461, True),
        ("a release naming a LATER run than the writer is refused", reconcile, 12460, False),
        ("no release marker is refused", reconcile.replace("release-markers=2", "release-markers=0"), 12463, False),
        ("an absent count is refused", reconcile.replace(" bundles=1", ""), 12463, False),
        ("no bundles is refused", reconcile.replace("bundles=1", "bundles=0"), 12463, False),
        ("a target that reached nothing is refused",
         reconcile.replace("targets-already=2", "targets-already=0"), 12463, False),
        ("an unknown identity is refused", reconcile.replace("identity=c003e001", "identity=unknown"), 12463, False),
        ("a short source sha is refused", reconcile.replace("6c982c1cd4ccae53c5210979f9d7a2149d279368", "6c982c1"), 12463, False),
        ("a non-set release is refused", reconcile.replace("release=3.1.12461", "release=none"), 12463, False),
        ("a repeated key is refused", reconcile + " bundles=1", 12463, False),
        ("a run-0 release is refused", reconcile.replace("release=3.1.12461", "release=3.0.0-ci.0"), 12463, False),
        # publish-bake-bundles.sh's deliberate no-op (test-publish-bake-overlap.py, "Not sealing
        # backwards"): every target held NEWER content. Verified, so the run is never red for it.
        ("a SUPERSEDED no-op verifies", reconcile.replace("targets-already=2", "targets-already=0")
         .replace("targets-superseded=0", "targets-superseded=2").replace("release-markers=2", "release-markers=0"),
         12463, True),
    ):
        total += 1
        fields = receipt_fields(record)
        ok = fields is not None and receipt_refusal(fields, run) is None
        if ok != want_ok:
            failures.append(f"receipt rule: {name}: verified={ok}, want {want_ok}")
        with tempfile.TemporaryDirectory() as tmp:
            path = os.path.join(tmp, "bake.log")
            with open(path, "w", encoding="utf-8") as handle:
                handle.write(f"2026-11-03T06:36:36.4059199Z bake published: {record}\n")
            with contextlib.redirect_stdout(io.StringIO()):
                rc = verify_receipt_main(path, run)
        total += 1
        if (rc == 0) != want_ok:
            failures.append(f"--verify-receipt: {name}: exit {rc}, want {'0' if want_ok else '1'}")
    superseded_noop = (reconcile.replace("targets-already=2", "targets-already=0")
                       .replace("targets-superseded=0", "targets-superseded=2"))
    total += 1
    if not receipt_superseded(receipt_fields(superseded_noop)) or receipt_superseded(receipt_fields(reconcile)):
        failures.append("receipt rule: only a receipt that reached nothing AND was superseded is a superseded no-op")
    total += 1
    noop_jobs = [{"id": 77, "name": REQUIRED_JOBS[2][1] + " (linux-x64)", "status": "completed", "conclusion": "success"}]
    try:
        publication_source(lambda path: f"2026-11-03T06:36:36Z bake published: {superseded_noop}\n",
                           noop_jobs, 12463, {})
        failures.append("resolver: a superseded no-op must never be a candidate set")
    except ProvenanceUnavailable as error:
        if "superseded" not in str(error):
            failures.append(f"resolver: a superseded no-op must be passed over AS superseded, got: {error}")
    with tempfile.TemporaryDirectory() as tmp:
        path = os.path.join(tmp, "bake.log")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write('echo "bake published: identity=$IDENTITY …"\n')   # the echoed script, no receipt
        with contextlib.redirect_stdout(io.StringIO()):
            rc = verify_receipt_main(path, 12463)
    total += 1
    if rc == 0:
        failures.append("--verify-receipt: a log with NO final receipt must be refused")

    def case(name: str, expect_ok: bool, fn: Callable[[], Chosen], check=None) -> None:
        nonlocal total
        total += 1
        logs.clear()
        try:
            chosen = fn()
        except ResolutionError as error:
            if expect_ok:
                failures.append(f"{name}: expected a choice, got RED: {error}")
            elif check and not check(str(error)):
                failures.append(f"{name}: RED as expected but the message does not say why: {error}")
            return
        if not expect_ok:
            failures.append(f"{name}: expected RED, chose {chosen.set_name}")
        elif check and not check(chosen):
            failures.append(f"{name}: chose {chosen.set_name} ({chosen.sha[:9]}) — wrong")

    # 1 — the newest run is sealed: it is the answer, by its version tag.
    case("newest sealed", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == A and c.set_name == "3.0.0-ci.8207"
         and c.digests == {"image-digest": D1, "portal-image-digest": D2})
    # 2 — the newest run is green but published nothing (promote/bake SKIPPED): fall back, say so.
    case("newest green but unsealed → previous, said so", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs("skipped", "skipped", "skipped", "skipped"),
                                         1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == B and "passed over" in c.source
         and any("#8207" in l and "NOT sealed" in l and "skipped" in l for l in logs))
    # 3 — the newest run is still sealing and nobody waits: fall back, say so.
    case("newest still sealing, no wait → previous", True,
         lambda: choose(_fetch_for([_run(8207, A, status="in_progress", conclusion=None), _run(8203, B)],
                                   {1000 + 8207: _jobs(bake="in progress"), 1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == B and any("still sealing" in l for l in logs))
    # 4 — …and on a release trigger it is waited for, and taken once the seal lands.
    state = {"polls": 0}

    def flipping_fetch() -> Fetch:
        runs = [_run(8207, A, status="in_progress", conclusion=None), _run(8203, B)]
        base = _fetch_for(runs, {1000 + 8207: _jobs(bake="in progress"), 1000 + 8203: _jobs()})

        def fetch(path: str) -> dict:
            if f"/runs/{1000 + 8207}/jobs" in path and state["polls"] >= 2:
                return {"total_count": 6, "jobs": _jobs()}
            if path.endswith(f"/actions/runs/{1000 + 8207}"):
                state["polls"] += 1
                return {**runs[0], "status": "completed" if state["polls"] >= 2 else "in_progress",
                        "conclusion": "success" if state["polls"] >= 2 else None}
            return base(path)
        return fetch
    clock = {"t": 0.0}
    case("newest still sealing, waited for → taken", True,
         lambda: choose(flipping_fetch(), _registry(full), tester, portal, wait_for_seal=600,
                        sleep=lambda s: clock.__setitem__("t", clock["t"] + s),
                        now=lambda: clock["t"], log=logs.append),
         lambda c: c.sha == A and state["polls"] >= 2)
    # 5 — the newest set's images were purged: the next sealed set whose images exist is taken.
    purged = {k: v for k, v in full.items() if k[1] not in ("3.0.0-ci.8207", A[:7])}
    case("newest images purged → previous, said so", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(purged), tester, portal, log=logs.append),
         lambda c: c.sha == B and any("purged" in l and "#8207" in l for l in logs))
    # 5b — policy `build-latest-green`: the newest GREEN core main build is taken — a set that is
    # promoted for CI but not yet ARMED for the fleet (policy `one-promotion-gate`: the portal's
    # `<version>` is written by main-cd `arm` only after MeshWeaver.Plugins' dependent suites pass)
    # resolves by the portal's IDENTITY tag. CI never waits for the fleet's gate.
    unarmed = {k: v for k, v in full.items() if k != ("memex-portal-ai", "3.0.0-ci.8207")}
    case("newest green set, promoted but NOT armed → taken by its identity tag", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(unarmed), tester, portal, log=logs.append),
         lambda c: c.sha == A and c.digests == {"image-digest": D1, "portal-image-digest": D2})
    # 5c — the TARGET-SET question (`--armed`, OnePromotionGate → The target set): the same unarmed
    # newest set is passed over, said so, and the newest ARMED set is the answer.
    case("newest set sealed but NOT armed → `--armed` passes it over, takes the armed one", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(unarmed), tester, portal, log=logs.append, armed=True),
         lambda c: c.sha == B and any("NOT ARMED" in l and "#8207" in l for l in logs))
    # A run may promote an earlier validated core commit. Its head SHA names neither the tester
    # nor the portal; the portal's bare core tag can also point at another Plugins build.
    actual_core, actual_plugins = "e" * 40, "f" * 40
    record = {"run_number": 8207, "core_sha": actual_core, "plugins_sha": actual_plugins,
              "short": actual_core[:7], "plugins_short": actual_plugins[:7],
              "v_portal": "3.0.0-ci.8207", "v_plugin": "3.0.0-ci.8207",
              "v_migration": "3.0.0-ci.8207", "staging": f"staging-{actual_core[:7]}-777",
              "key": f"pair-{actual_core[:7]}-p{actual_plugins[:7]}"}
    archive_buffer = io.BytesIO()
    with zipfile.ZipFile(archive_buffer, "w") as zipped:
        zipped.writestr("promotion-record.json", json.dumps(record))
    base_fetch = _fetch_for(two, {9207: _jobs(), 9203: _jobs()})
    def pair_fetch(path: str) -> dict | bytes:
        if f"/runs/9207/artifacts?name=promotion-record" in path:
            return {"total_count": 1, "artifacts": [
                {"id": 42, "name": "promotion-record", "expired": False}]}
        if path.endswith("/artifacts/42/zip"):
            return archive_buffer.getvalue()
        return base_fetch(path)
    paired = dict(full)
    paired.pop(("memex-portal-ai", "3.0.0-ci.8207"))
    paired[("mw-plugin-test", actual_core[:7])] = D1
    paired[("memex-portal-ai", actual_core[:7])] = D4  # moving bare tag: wrong Plugins build
    paired[("memex-portal-ai", f"{actual_core[:7]}-p{actual_plugins[:7]}")] = D2
    case("unarmed set with run-head mismatch resolves the recorded pair", True,
         lambda: choose(pair_fetch, _registry(paired), tester, portal, log=logs.append),
         lambda c: c.sha == actual_core and c.digests["portal-image-digest"] == D2
         and c.set_name == "3.0.0-ci.8207")
    # After the pair tag's retirement (policy `platform-module-deploy-separate`) a set carries NO pair
    # tag — the recorded STAGING tag names the build, and the moving bare tag is still never used.
    staged = dict(paired)
    staged.pop(("memex-portal-ai", f"{actual_core[:7]}-p{actual_plugins[:7]}"))
    staged[("memex-portal-ai", f"staging-{actual_core[:7]}-777")] = D2
    case("unarmed set with NO pair tag resolves the recorded staging tag, not the moving bare tag", True,
         lambda: choose(pair_fetch, _registry(staged), tester, portal, log=logs.append),
         lambda c: c.sha == actual_core and c.digests["portal-image-digest"] == D2
         and c.set_name == "3.0.0-ci.8207")
    missing_pair = dict(paired)
    missing_pair.pop(("memex-portal-ai", f"{actual_core[:7]}-p{actual_plugins[:7]}"))
    case("recorded staging AND pair absent refuses the moving bare core tag (negative control)", True,
         lambda: choose(pair_fetch, _registry(missing_pair), tester, portal, log=logs.append),
         lambda c: c.sha == B and any("#8207" in line and "purged" in line for line in logs))
    # A CORRUPT record (a core that is not 40-hex, with regex metacharacters in it, and a staging
    # tag set) is a clean ResolutionError for that run — never an `re.error` that kills the resolve.
    corrupt_buffer = io.BytesIO()
    with zipfile.ZipFile(corrupt_buffer, "w") as zipped:
        zipped.writestr("promotion-record.json", json.dumps({**record, "core_sha": "((([" + "e" * 36}))
    def corrupt_fetch(path: str) -> dict | bytes:
        if path.endswith("/artifacts/42/zip"):
            return corrupt_buffer.getvalue()
        return pair_fetch(path)
    case("a corrupt record with regex metacharacters in its core is a clean ResolutionError", False,
         lambda: promotion_identity(corrupt_fetch, 9207, 8207),
         lambda message: "promotion-record is invalid" in message)
    case("SHA freeze never substitutes the run head for its promoted source", False,
         lambda: choose(pair_fetch, _registry(paired), tester, portal, freeze=A, log=logs.append),
         lambda message: "freeze" in message and "matched no" in message)
    case("modern sealed run without a promotion record is refused", False,
         lambda: promotion_identity(_fetch_for([], {}), 42, PROMOTION_RECORD_FROM_RUN),
         lambda message: "no promotion-record" in message and "cannot be verified" in message)
    # #9186 — the UNVERIFIED path names the set from the commit CD BUILT, not the run head, and
    # `--no-registry` reads the record too. Measured shape (main-cd #13074): the head declares the
    # NEXT line while gate built an older target on the previous one, so the head's
    # Directory.Build.props named a set CD never published and a set freeze of the real one refused.
    next_line_props = PROPS.replace(">3.0.0<", ">4.0.0<")
    head_next_fetch = _fetch_for(two, {9207: _jobs(), 9203: _jobs()}, props=next_line_props)
    def head_next_pair_fetch(path: str) -> dict | bytes:
        if f"/runs/9207/artifacts?name=promotion-record" in path:
            return {"total_count": 1, "artifacts": [
                {"id": 42, "name": "promotion-record", "expired": False}]}
        if path.endswith("/artifacts/42/zip"):
            return archive_buffer.getvalue()
        return head_next_fetch(path)
    case("#9186: --no-registry set freeze of the BUILT set resolves although the head declares the next line",
         True,
         lambda: choose(head_next_pair_fetch, None, tester, portal, freeze="3.0.0-ci.8207", log=logs.append),
         lambda c: c.sha == actual_core and c.set_name == "3.0.0-ci.8207")
    case("#9186: --no-registry, unfrozen → the set and its core sha are the BUILT commit's, and the log says so",
         True,
         lambda: choose(head_next_pair_fetch, None, tester, portal, log=logs.append),
         lambda c: c.sha == actual_core and c.set_name == "3.0.0-ci.8207"
         and any("gate target" in line and actual_core[:9] in line for line in logs))
    case("#9186: --no-registry sha freeze of the run HEAD never resolves to the older built commit", False,
         lambda: choose(head_next_pair_fetch, None, tester, portal, freeze=A, log=logs.append),
         lambda message: "freeze" in message and "matched no" in message)
    case("#9186: --no-registry, a set that PREDATES the record keeps the head attribution", True,
         lambda: choose(_fetch_for(two, {9207: _jobs(), 9203: _jobs()}), None, tester, portal,
                        log=logs.append),
         lambda c: c.sha == A and c.set_name == "3.0.0-ci.8207")
    def unreadable_record_fetch(path: str) -> dict | bytes:
        if "/artifacts?name=promotion-record" in path:
            raise ResolutionError("artifact listing unreadable")
        return head_next_fetch(path)
    case("#9186: --no-registry with an UNREADABLE record falls back to the head, and SAYS which it took", True,
         lambda: choose(unreadable_record_fetch, None, tester, portal, log=logs.append),
         lambda c: c.sha == A and any("attributing the set to the run head" in line for line in logs))
    case("#9186: …while WITH the registry an unreadable record still passes the set over (RED, naming it)",
         False,
         lambda: choose(unreadable_record_fetch, _registry(full), tester, portal, log=logs.append),
         lambda message: "#8207" in message and "promotion identity unverified" in message)
    # 5c — policy `build-latest-green`: a RED core main never resolves forward into red. A newest
    # run that FAILED before promote published nothing, and the last green set is taken.
    case("newest core main RED (failed before promote) → the last green set, said so", True,
         lambda: choose(_fetch_for([_run(8207, A, conclusion="failure"), _run(8203, B)],
                                   {1000 + 8207: _jobs("absent", "absent", "absent", "absent"),
                                    1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == B and any("#8207" in l and "NOT sealed" in l for l in logs))
    # 6 — no version tag (line unreadable) but the identity tag exists: taken by sha tag.
    sha_only = {k: v for k, v in full.items() if "ci." not in k[1]}
    case("version unknown → identity tag", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}, props=None),
                        _registry(sha_only), tester, portal, log=logs.append),
         lambda c: c.sha == A and "line unknown" in c.set_name and c.digests["image-digest"] == D1)
    # 7 — nothing sealed at all: RED, naming the jobs looked for and every skip.
    case("nothing sealed → RED naming the seal", False,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(promote="failure"),
                                         1000 + 8203: _jobs(verify="cancelled")}),
                        _registry(full), tester, portal, log=logs.append),
         lambda msg: "Promote: tag the full set" in msg and "#8207" in msg and "#8203" in msg)
    # 8 — core renamed its CD jobs: every run reads absent, RED says so.
    case("seal jobs renamed → RED says absent", False,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(promote="absent"),
                                         1000 + 8203: _jobs(promote="absent")}),
                        _registry(full), tester, portal, log=logs.append),
         lambda msg: "absent" in msg and "REQUIRED_JOBS" in msg)
    # 9 — the API is unreachable: RED, not a silent green.
    def refusing(path: str) -> dict:
        raise ResolutionError(f"GET {path} → HTTP 503")
    case("API down → RED", False,
         lambda: choose(refusing, _registry(full), tester, portal, log=logs.append),
         lambda msg: "503" in msg)
    # 10 — a credential problem at the registry is an error, never "absent".
    def unauthorised(image: str, tag: str) -> str | None:
        raise ResolutionError(f"{image}:{tag} → HTTP 401")
    case("registry 401 → RED", False,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        unauthorised, tester, portal, log=logs.append),
         lambda msg: "401" in msg)
    # 11 — freezes: by sha, by set name, on an unsealed run, malformed, unknown.
    case("freeze by sha", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, freeze=B, log=logs.append),
         lambda c: c.sha == B and "frozen" in c.source)
    case("freeze by set name", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, freeze="3.0.0-ci.8203", log=logs.append),
         lambda c: c.sha == B)
    case("freeze on an unsealed run → RED, no substitution", False,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(bake="skipped"), 1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, freeze=A, log=logs.append),
         lambda msg: "freeze" in msg and "not a sealed set" in msg)
    case("freeze with purged images → RED, no substitution", False,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(purged), tester, portal, freeze=A, log=logs.append),
         lambda msg: "freeze" in msg and "purged" in msg)
    case("freeze malformed → RED", False,
         lambda: choose(_fetch_for(two, {}), _registry(full), tester, portal, freeze="main",
                        log=logs.append),
         lambda msg: "neither a 40-character" in msg)
    case("freeze names an unknown run → RED", False,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, freeze=C, log=logs.append),
         lambda msg: "matched no" in msg)
    # 11b — 🚨 A RE-RUN THAT NEVER STARTED DOES NOT UNSEAL (2026-10-29, main-cd #11961/#11966). The set
    # sealed in attempt 1 (trio green, armed, handed to the `latest` build host); attempt 1 ended
    # `failure` on a leg outside the trio; the transient-retry lane re-ran it and attempt 2 was cancelled
    # in the pending slot before it created a job. `filter=latest` answers ZERO records — the reading
    # that turned every Plugins run on the channel's set RED at this freeze path.
    def rerun_fetch(attempts: dict[int, list[dict]], latest: int, conclusion: str = "cancelled",
                    listed: int | None = None) -> Fetch:
        """`latest` is the attempt that EXISTS (what `filter=latest` and a fresh run read answer);
        `listed` is the attempt the run LISTING reported, older when a re-run lands between them."""
        runs = [_run(8207, A, conclusion=conclusion) | {"run_attempt": listed or latest}, _run(8203, B)]
        base = _fetch_for(runs, {1000 + 8203: _jobs()})

        def fetch(path: str) -> dict:
            m = re.search(rf"/runs/{1000 + 8207}/attempts/(\d+)/jobs", path)
            if m:
                rows = attempts.get(int(m.group(1)), [])
                return {"total_count": len(rows), "jobs": rows}
            if f"/runs/{1000 + 8207}/jobs" in path:
                rows = attempts.get(latest, [])
                return {"total_count": len(rows), "jobs": rows}
            if path.endswith(f"/actions/runs/{1000 + 8207}"):
                return {**runs[0], "run_attempt": latest}
            return base(path)
        return fetch
    case("freeze on a set sealed in attempt 1 whose re-run was cancelled before any job → taken", True,
         lambda: choose(rerun_fetch({1: _jobs(), 2: []}, latest=2), _registry(full), tester, portal,
                        freeze="3.0.0-ci.8207", log=logs.append),
         lambda c: c.sha == A and any("attempt 2 created no job" in l and "attempt 1" in l for l in logs))
    case("…and the newest-sealed scan takes it too (not passed over as cancelled)", True,
         lambda: choose(rerun_fetch({1: _jobs(), 2: []}, latest=2), _registry(full), tester, portal,
                        log=logs.append),
         lambda c: c.sha == A)
    # Negative controls: the fold reads ONLY an empty attempt past — never a materialised one, never
    # an attempt-1 run that ran nothing, never a trio the earlier attempt itself did not seal.
    case("negative control: a re-run that MATERIALISED and lost promote → RED under the freeze", False,
         lambda: choose(rerun_fetch({1: _jobs(), 2: _jobs(promote="cancelled")}, latest=2), _registry(full),
                        tester, portal, freeze="3.0.0-ci.8207", log=logs.append),
         lambda msg: "not a sealed set" in msg)
    # 🚨 The listing said attempt 2; a re-run (attempt 3) landed before the jobs read and was cancelled
    # before any job. Attempt 2 re-ran and LOST promote. Starting below the LISTED attempt skipped
    # attempt 2 and read attempt 1's green seal — the walk must start at the re-read attempt, inclusive.
    case("negative control: attempt advanced between listing and jobs read, attempt 2 lost promote → RED",
         False,
         lambda: choose(rerun_fetch({1: _jobs(), 2: _jobs(promote="failure"), 3: []}, latest=3, listed=2),
                        _registry(full), tester, portal, freeze="3.0.0-ci.8207", log=logs.append),
         lambda msg: "not a sealed set" in msg)
    case("…and the same advance over a SEALED attempt 2 is still taken", True,
         lambda: choose(rerun_fetch({1: _jobs(), 2: _jobs(), 3: []}, latest=3, listed=2),
                        _registry(full), tester, portal, freeze="3.0.0-ci.8207", log=logs.append),
         lambda c: c.sha == A and any("attempt 3 created no job" in l and "attempt 2" in l for l in logs))
    case("negative control: attempt 1 itself unsealed, attempt 2 empty → RED under the freeze", False,
         lambda: choose(rerun_fetch({1: _jobs(bake="failure"), 2: []}, latest=2), _registry(full),
                        tester, portal, freeze="3.0.0-ci.8207", log=logs.append),
         lambda msg: "not a sealed set" in msg)
    case("negative control: a first attempt cancelled before any job → RED under the freeze", False,
         lambda: choose(rerun_fetch({1: []}, latest=1), _registry(full), tester, portal,
                        freeze="3.0.0-ci.8207", log=logs.append),
         lambda msg: "cancelled before any seal job ran" in msg)
    # 12 — a run on another branch is never a candidate; --no-registry answers without digests.
    case("other-branch runs ignored", True,
         lambda: choose(_fetch_for([_run(8210, C, branch="release/x"), *two],
                                   {1000 + 8210: _jobs(), 1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == A)
    case("--no-registry → sha and set only", True,
         lambda: choose(_fetch_for(two, {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}),
                        None, tester, portal, log=logs.append),
         lambda c: c.sha == A and c.digests == {})
    # 13 — THE RULE (maintainer, 2026-09-12): the platform trio is the seal, and NOTHING else of the
    # run decides. Since #6143 core CD has no Plugins seal job at all; a run that still carries the
    # retired one, in ANY state, is chosen exactly like one that does not (MeshWeaver#6615).
    for seal in ("absent", "success", "failure", "skipped", "cancelled", "in progress"):
        case(f"newest sealed, retired core plugins seal job {seal} → chosen, it decides nothing", True,
             lambda seal=seal: choose(
                 _fetch_for(two, {9207: _jobs(plugins=seal), 9203: _jobs()}),
                 _registry(full), tester, portal, log=logs.append),
             lambda c: c.sha == A and c.set_name == "3.0.0-ci.8207"
             and not any("still sealing" in line for line in logs))
    # 14 — 🚨 THE #6615 REGRESSION. The trio has sealed, the rest of the CD run is still in flight,
    # and there is no Plugins seal job (as on every core run since #6143). The retired rule read
    # that `absent` + in flight as "its Plugins publication is still sealing" and passed the
    # NEWEST sealed set over until the whole run finished. It is taken.
    in_flight = [_run(8207, A, status="in_progress", conclusion=None), two[1]]
    in_flight_jobs = {9207: _jobs(), 9203: _jobs()}
    # Fixture control: this IS the shape the retired rule held back — so the case below can fail.
    total += 1
    retired_group = _group(in_flight_jobs[9207], RETIRED_PLUGINS_SEAL_JOB)
    if not (retired_group == "absent" and in_flight[0]["status"] != "completed"
            and verdict(in_flight_jobs[9207], in_flight[0]).sealed):
        failures.append("#6615 fixture: the in-flight case must be a trio-SEALED run in flight "
                        f"WITHOUT the retired job (got {retired_group!r}) — otherwise it proves nothing")
    case("#6615: trio sealed, run still in flight, no plugins seal job → the newest set is TAKEN", True,
         lambda: choose(_fetch_for(in_flight, in_flight_jobs), _registry(full), tester, portal,
                        log=logs.append),
         lambda c: c.sha == A and not any("#8207" in line and "skip" in line for line in logs))
    case("#6615: …and a retired seal job still RUNNING holds nothing back either", True,
         lambda: choose(_fetch_for(in_flight, {9207: _jobs(plugins="in progress"), 9203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == A)

    # 15 — the run's CONCLUSION no longer decides: a red satellite-compat leg or alert job with a
    # green trio is a released platform.
    for status, conclusion in (("completed", "failure"), ("completed", "cancelled"),
                               ("completed", None), ("in_progress", None)):
        case(f"trio green, whole CD {status}/{conclusion} → chosen", True,
             lambda status=status, conclusion=conclusion: choose(
                 _fetch_for([_run(8207, A, status=status, conclusion=conclusion), two[1]],
                            {9207: _jobs(), 9203: _jobs()}),
                 _registry(full), tester, portal, log=logs.append),
             lambda c: c.sha == A)

    # 16 — a release trigger (`--wait-for-seal`) waits for the TRIO only: a sealed trio in a run
    # still in flight is taken at once. The retired rule waited here for a job that never appears.
    def unexpected_wait(seconds: float) -> None:
        raise ResolutionError("waited although the platform trio had already sealed")
    case("#6615: release trigger, trio sealed, run in flight → taken WITHOUT waiting", True,
         lambda: choose(_fetch_for(in_flight, in_flight_jobs), _registry(full), tester, portal,
                        wait_for_seal=90, sleep=unexpected_wait, log=logs.append),
         lambda c: c.sha == A)

    # 17 — a freeze on a run carrying the retired job takes it with no plugins warning: there is
    # nothing about a Plugins seal left for this script to warn about.
    case("freeze on a run whose retired plugins seal job is running → taken, nothing warned", True,
         lambda: choose(_fetch_for(in_flight, {9207: _jobs(plugins="in progress"), 9203: _jobs()}),
                        _registry(full), tester, portal, freeze=A, log=logs.append),
         lambda c: c.sha == A and "frozen" in c.source
         and not any("::warning" in line and "plugins" in line.lower() for line in logs))

    # 18 — the outputs carry NO `plugins-*` key (this script has no source for one), and the log
    # names who does decide.
    total += 1
    logs.clear()
    chosen_rows = output_rows(choose(_fetch_for(two, {9207: _jobs(plugins="success"), 9203: _jobs()}),
                                     _registry(full), tester, portal, log=logs.append),
                              tester, portal)
    stale_keys = sorted(k for k in chosen_rows if k.startswith("plugins"))
    if stale_keys or not any("upstream fetch" in line and "identity" in line for line in logs):
        failures.append(f"#6615: outputs must carry no plugins-* key and the log must name the "
                        f"upstream fetch as the decider — keys {stale_keys}, log {logs}")

    # 19 — RED ON THE OLD KEY. The selection itself must never read the retired job again; this
    # is the guard a re-introduction meets first (the C# NodeRepoLaneSelfResolveGuard holds the
    # same line from outside).
    total += 1
    import inspect
    for fn in (choose, verdict, output_rows, emit):
        body = inspect.getsource(fn)
        if "RETIRED_PLUGINS_SEAL_JOB" in body or RETIRED_PLUGINS_SEAL_JOB in body:
            failures.append(f"#6615: `{fn.__name__}` reads the retired core Plugins seal job again")
    # Negative control for that guard: it must SEE a reference when one is there.
    total += 1
    if "RETIRED_PLUGINS_SEAL_JOB" not in inspect.getsource(_jobs):
        failures.append("#6615 control: the source guard cannot see the retired name even in the "
                        "fixture that uses it — it would pass on anything")
    case("failed run before all seal jobs says why", True,
         lambda: choose(_fetch_for([_run(8207, A, conclusion="failure"), two[1]],
                                   {9207: [], 9203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == B and any("before any seal job ran" in line for line in logs))
    # A run in flight whose trio jobs do not exist yet is PENDING (waited for / passed over), not
    # terminal — the release dispatch can arrive before core has created them.
    case("trio absent while the run is in flight → pending, passed over without a wait", True,
         lambda: choose(_fetch_for([_run(8207, A, status="in_progress", conclusion=None), two[1]],
                                   {9207: [], 9203: _jobs()}),
                        _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == B and any("still sealing" in line and "#8207" in line for line in logs))

    # 21 — FRESHNESS (Education#320): a consumer job re-resolves against the run's baseline.
    fresh_two = _fetch_for(two, {9207: _jobs(), 9203: _jobs()})
    baseline_old = {"run-number": "8203", "set": "3.0.0-ci.8203", "sha": B,
                    "image-digest": D3, "tester-image": f"{tester}@{D3}"}
    baseline_same = {"run-number": "8207", "set": "3.0.0-ci.8207", "sha": A,
                     "image-digest": D1, "tester-image": f"{tester}@{D1}"}
    baseline_newer = {"run-number": "8210", "set": "3.0.0-ci.8210", "sha": C, "image-digest": D4}
    total += 1
    logs.clear()
    rows, overridden = refresh(baseline_old,
                               lambda: choose(fresh_two, _registry(full), tester, portal, log=logs.append),
                               log=logs.append)
    if not (overridden and rows["override"] == "true" and rows["set"] == "3.0.0-ci.8207"
            and rows["sha"] == A and rows["baseline-set"] == "3.0.0-ci.8203"
            and "plugins-run" not in rows and any("::notice" in line for line in logs)):
        failures.append(f"freshness: a newer sealed set must override the baseline — got {rows}")
    total += 1
    rows, overridden = refresh(baseline_same,
                               lambda: choose(fresh_two, _registry(full), tester, portal, log=logs.append),
                               log=logs.append)
    if overridden or rows["override"] != "false" or rows["set"] != "3.0.0-ci.8207" \
            or rows["tester-image"] != f"{tester}@{D1}" or "same set" not in rows["source"]:
        failures.append(f"freshness: the same set must keep the baseline verbatim — got {rows}")
    total += 1
    rows, overridden = refresh(baseline_newer,
                               lambda: choose(fresh_two, _registry(full), tester, portal, log=logs.append),
                               log=logs.append)
    if overridden or rows["set"] != "3.0.0-ci.8210" or rows["sha"] != C or "OLDER" not in rows["source"]:
        failures.append(f"freshness: an older re-resolution must keep the baseline — got {rows}")
    total += 1
    logs.clear()
    rows, overridden = refresh(baseline_old, lambda: choose(refusing, _registry(full), tester, portal,
                                                            log=logs.append), log=logs.append)
    if overridden or rows["set"] != "3.0.0-ci.8203" or rows["override"] != "false" \
            or not any("::warning" in line and "503" in line for line in logs):
        failures.append(f"freshness: a failed re-resolution must keep the baseline and WARN — got {rows}")
    total += 1
    try:
        load_baseline('{"set": "3.0.0-ci.8203"}')
        failures.append("load_baseline: a baseline without run-number must be refused")
    except ResolutionError as error:
        if "run-number" not in str(error):
            failures.append(f"load_baseline: refusal must name run-number: {error}")
    if load_baseline("") is not None or load_baseline("null") is not None \
            or load_baseline('{"run-number": "8203", "set": "x"}') != {"run-number": "8203", "set": "x"}:
        failures.append("load_baseline: empty/null → None, a dict → str rows")

    # ── THE OPTIONAL MAIN CEILING (#4171) ───────────────────────────────────────────────────
    # It only pays for itself if a sealed-but-unvouched set is actually passed over, if the lag is
    # SAID (both set ids), and if "main has passed nothing" is a REFUSAL rather than a quiet
    # fallback to the newest sealed set — which is the behaviour it replaces.
    #
    # 🚨 And the first two cases below are a PAIR on one fixture: the SAME runs, the SAME registry,
    # one argument different, opposite answers. `passed_ceiling=None` is every caller that does not
    # ask for the rule, and if the port had leaked into the default path the negative half would
    # choose 8203 and FAIL. That is the case that can fail if this option is not opt-in.
    SATELLITE = "Systemorph/MeshWeaver.Example"
    sealed_two = {1000 + 8207: _jobs(), 1000 + 8203: _jobs()}

    case("DEFAULT (no ceiling asked): the newest sealed set, even one main has not passed", True,
         lambda: choose(_fetch_for(two, sealed_two), _registry(full), tester, portal,
                        log=logs.append),
         lambda c: c.set_name == "3.0.0-ci.8207" and c.lag == ""
         and "`main` has passed" not in c.source)
    # 🚨 `CANNOT PROVE` is asserted, not incidental (#4348). Naming both sets says the lane is
    # BEHIND; it does not say the run may be unable to exercise the very regression the pull request
    # is for, which is the half an author acts on. A lag notice that loses that sentence is back to
    # making the deadlock inferable from a skip line, so the case fails without it.
    case("…the SAME fixture WITH a ceiling: the unvouched set is passed over, lag names both "
         "AND says this run cannot prove anything about the newer one", True,
         lambda: choose(_fetch_for(two, sealed_two), _registry(full), tester, portal,
                        log=logs.append, passed_ceiling=8203),
         lambda c: c.set_name == "3.0.0-ci.8203" and "8207" in c.lag and "8203" in c.lag
         and "follow" in c.lag and "CANNOT PROVE" in c.lag and "`main` has passed" in c.source)
    case("a ceiling AT the newest sealed set takes it, with no lag", True,
         lambda: choose(_fetch_for(two, sealed_two), _registry(full), tester, portal,
                        log=logs.append, passed_ceiling=8207),
         lambda c: c.set_name == "3.0.0-ci.8207" and c.lag == "")
    case("a freeze OVERRIDES the ceiling — a freeze is an instruction", True,
         lambda: choose(_fetch_for(two, sealed_two), _registry(full), tester, portal,
                        freeze="3.0.0-ci.8207", log=logs.append, passed_ceiling=8203),
         lambda c: c.set_name == "3.0.0-ci.8207" and c.lag == "")

    # ── a transient GitHub 5xx is retried and named; a 4xx is a verdict on the first answer ──
    real_urlopen, real_sleep = urllib.request.urlopen, time.sleep

    def http_error(code: int) -> urllib.error.HTTPError:
        return urllib.error.HTTPError("https://api.github.com/x", code, "err", {}, io.BytesIO(b""))

    def scripted(codes: list[int]):
        calls = {"n": 0}

        def urlopen(request, timeout=0):
            calls["n"] += 1
            code = codes[calls["n"] - 1] if calls["n"] <= len(codes) else 200
            if code != 200:
                raise http_error(code)
            return io.BytesIO(b'{"ok": true}')
        return urlopen, calls

    try:
        time.sleep = lambda _seconds: None                      # type: ignore[assignment]
        for label, codes, want_ok, want_calls, says in (
            ("a 502 then a 200 is retried and answers", [502], True, 2, None),
            ("three 5xx then a 200 is still answered (bounded, 4 attempts)", [502, 503, 500], True, 4, None),
            ("four 5xx is RED naming the SERVER, never the token", [502, 502, 502, 502], False, 4,
             "GitHub server error"),
            ("a 404 is a verdict on the FIRST answer — not retried", [404], False, 1, "revoked token"),
        ):
            total += 1
            opener, calls = scripted(codes)
            urllib.request.urlopen = opener                     # type: ignore[assignment]
            try:
                answer = github_fetch_with("t")("/repos/x/y")
                ok, text = answer == {"ok": True}, ""
            except ResolutionError as error:
                ok, text = False, str(error)
            if ok != want_ok or calls["n"] != want_calls or (says and says not in text) \
                    or (not want_ok and code_blames_token(text) and says != "revoked token"):
                failures.append(f"{label}: ok={ok} calls={calls['n']} message={text[:160]!r}")
    finally:
        urllib.request.urlopen, time.sleep = real_urlopen, real_sleep

    # ── A spent REST bucket waits for ITS reset and then answers; past the bound it is INFRA (2026-11-08)
    import email.message

    def limited(remaining: str, body: bytes):
        h = email.message.Message()
        h["x-ratelimit-remaining"] = remaining
        h["x-ratelimit-reset"] = str(int(time.time()) + 300)
        return urllib.error.HTTPError("https://api.github.com/x", 403, "Forbidden", h, io.BytesIO(body))

    def opener_of(errors: list):
        calls = {"n": 0}

        def urlopen(request, timeout=0):
            calls["n"] += 1
            if errors:
                raise errors.pop(0)
            return io.BytesIO(b'{"ok": true}')
        return urlopen, calls
    saved_budget = os.environ.get("MW_RATE_LIMIT_WAIT_SECONDS")
    try:
        os.environ["MW_RATE_LIMIT_WAIT_SECONDS"] = "600"
        for label, errors, want in (
            ("a spent bucket waits for its reset (~300 s), then answers",
             [limited("0", b'{"message":"API rate limit exceeded for installation."}')], "ok"),
            ("NEG: a permission 403 is a verdict on the first answer, never a wait",
             [limited("4000", b'{"message":"Resource not accessible by integration"}')], "verdict"),
            ("a bare 429 is capacity by its status alone (waits, then answers)",
             [urllib.error.HTTPError("https://api.github.com/x", 429, "Too Many Requests", email.message.Message(),
                                     io.BytesIO(b""))], "ok429"),
            ("NEG: a permission 403 while the bucket reads 0 is still a verdict",
             [limited("0", b'{"message":"Resource not accessible by integration"}')], "verdict"),
            ("a reset beyond the bound is INFRA, said first",
             [limited("0", b'{"message":"API rate limit exceeded"}')] * 3, "infra"),
        ):
            total += 1
            slept: list[float] = []
            opener, calls = opener_of(list(errors))
            urllib.request.urlopen = opener                     # type: ignore[assignment]
            try:
                github_fetch_with("t", sleep=slept.append)("/repos/x/y")
                got = "ok429" if slept == [60.0] else "ok"
            except ResolutionError as error:
                got = "infra" if str(error).startswith(INFRA_RATE_LIMITED) else "verdict"
            if got != want or (want == "ok" and not (290 <= sum(slept) <= 310)) or (want == "verdict" and slept):
                failures.append(f"{label}: got={got} slept={slept}")
    finally:
        urllib.request.urlopen = real_urlopen
        if saved_budget is None:
            os.environ.pop("MW_RATE_LIMIT_WAIT_SECONDS", None)
        else:
            os.environ["MW_RATE_LIMIT_WAIT_SECONDS"] = saved_budget

    # ── 🚨 THE REGISTRY GETS THE SAME TREATMENT GITHUB DOES (Copilot review on
    #    MeshWeaver.Manufacturing#82 and MeshWeaver.SocialMedia#181) ─────────────────────────────
    # Two findings against one block, and they are the same block for the same reason: this
    # resolver retried a TRANSPORT error (a dropped connection) three times while a 429 or a 503
    # from the very same registry — the transient answer a registry actually gives under load —
    # was wrapped and raised on the first try. So the CI critical path went RED on a condition the
    # retry structure sitting around it was built for. And whatever the status, the message said
    # "A 401/403 is the registry credential (ACR_USERNAME / ACR_PASSWORD)", sending every reader of
    # a 503 to check a credential that was never the problem. An error message that names the wrong
    # cause with confidence is worse than one that names none.
    class _Resp(io.BytesIO):
        """Enough of an HTTPResponse for both calls: a JSON body and a headers mapping."""
        def __init__(self, body: bytes = b"{}", headers: dict | None = None):
            super().__init__(body)
            self.headers = headers or {}

        def __enter__(self):
            return self

        def __exit__(self, *_exc):
            return False

    DIGEST = "sha256:" + "d" * 64

    def registry_scripted(codes: list[int | None]):
        """`codes[i]` is the status of call i+1; None means answer normally. Calls alternate
        token endpoint → manifest HEAD, so a pair per attempt."""
        calls = {"n": 0}

        def urlopen(request, timeout=0):
            calls["n"] += 1
            code = codes[calls["n"] - 1] if calls["n"] <= len(codes) else None
            if code is not None:
                raise urllib.error.HTTPError(
                    request.full_url, code, "err", {}, io.BytesIO(b""))
            if "/v2/" in request.full_url:            # the manifest HEAD
                return _Resp(headers={"Docker-Content-Digest": DIGEST})
            return _Resp(b'{"access_token": "tok"}')  # the token endpoint
        return urlopen, calls

    try:
        time.sleep = lambda _seconds: None                      # type: ignore[assignment]
        for label, codes, want, want_calls, says, forbid in (
            ("a 503 from the TOKEN endpoint is transient — retried, then answered",
             [503], DIGEST, 3, None, None),
            ("a 429 from the token endpoint is retried too (a registry under load, not a verdict)",
             [429], DIGEST, 3, None, None),
            ("a 503 from the MANIFEST head is retried — the second call of the pair, same rule",
             [None, 503], DIGEST, 4, None, None),
            ("transient codes are BOUNDED — 3 attempts, then RED naming the registry, not the "
             "token (the script offers 6 refusals; the BOUND is what stops it)",
             [503, 503, 503, 503, 503, 503], None, 3, "HTTP 503", "ACR_USERNAME"),
            ("a 401 is a VERDICT — not retried, and it DOES name the credential",
             [401], None, 1, "ACR_USERNAME", None),
            ("a 403 is a verdict too", [403], None, 1, "ACR_USERNAME", None),
            ("a manifest 404 is ABSENT, not an error — the tag is simply not there",
             [None, 404], "absent", 2, None, None),
            ("a 500 is RED naming HTTP 500, and does NOT blame a credential it cannot implicate",
             [500, 500, 500, 500, 500, 500], None, 3, "HTTP 500", "ACR_USERNAME"),
            # 🚨 The retry COUNT is what the loop does — two retries over three attempts, not three
            # (Copilot review on this PR). An inflated count invites the opposite wrong conclusion.
            ("…and states the retries the loop actually made",
             [500, 500, 500, 500, 500, 500], None, 3, "retried twice (3 attempts)", "retried 3 times"),
            # 🚨 A 408 is the request not completing, not the registry declining to serve it.
            ("a 408 is retried like the rest but described as a TIMEOUT, not as a refusal",
             [408, 408, 408, 408, 408, 408], None, 3, "TIMEOUT", "refusing or rate-limiting"),
            ("…and a 429 says rate limiting, which is a third distinct cause",
             [429, 429, 429, 429, 429, 429], None, 3, "RATE LIMITING", "SERVER ERROR"),
        ):
            total += 1
            opener, calls = registry_scripted(codes)
            urllib.request.urlopen = opener                     # type: ignore[assignment]
            try:
                answer = registry_resolver("u", "p")("reg.example.com/repo", "3.0.0-ci.1")
                got, text = ("absent" if answer is None else answer), ""
            except ResolutionError as error:
                got, text = None, str(error)
            if got != want or calls["n"] != want_calls \
                    or (says and says not in text) or (forbid and forbid in text):
                failures.append(f"{label}: got={got!r} calls={calls['n']} "
                                f"(expected {want!r} in {want_calls}) message={text[:200]!r}")
    finally:
        urllib.request.urlopen, time.sleep = real_urlopen, real_sleep

    # ── a STALE listing (#4433): page 1 served from an old snapshot is refused, never resolved ──
    made = "2026-09-12T12:00:00Z"
    made_at = datetime.fromisoformat(made.replace("Z", "+00:00")).timestamp()
    aged = [_run(8207, A, created_at=made), _run(8203, B, created_at="2026-09-12T11:00:00Z")]
    three_days = lambda: made_at + 72 * 3600        # noqa: E731
    case("a page 1 whose newest main run is 3 days old is RED, naming the staleness", False,
         lambda: choose(_fetch_for(aged, sealed_two), _registry(full), tester, portal,
                        log=logs.append, now=three_days),
         lambda message: "STALE" in message and "#4433" in message and "#8207" in message
                         and made in message)
    case("…the SAME page 11 h old is the newest page and resolves unchanged", True,
         lambda: choose(_fetch_for(aged, sealed_two), _registry(full), tester, portal,
                        log=logs.append, now=lambda: made_at + 11 * 3600),
         lambda c: c.set_name == "3.0.0-ci.8207")
    case("…a FREEZE is not refused on it — an incident is when a freeze must keep working", True,
         lambda: choose(_fetch_for(aged, sealed_two), _registry(full), tester, portal,
                        freeze="3.0.0-ci.8203", log=logs.append, now=three_days),
         lambda c: c.set_name == "3.0.0-ci.8203")
    # `sleep` is a no-op here and in every ceiling case below: a ceiling shortfall now re-reads
    # page 1 first (#4750), and the real `time.sleep` would spend the budget on the wall clock.
    case("a page FRESH by age whose newest run is below main's passed ceiling is RED", False,
         lambda: choose(_fetch_for(aged, sealed_two), _registry(full), tester, portal,
                        log=logs.append, now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=lambda _: None),
         lambda message: "STALE" in message and "#8676" in message and "#8207" in message)
    case("…a ceiling AT the page's newest run is not staleness", True,
         lambda: choose(_fetch_for(aged, sealed_two), _registry(full), tester, portal,
                        log=logs.append, now=lambda: made_at + 3600, passed_ceiling=8207),
         lambda c: c.set_name == "3.0.0-ci.8207")
    case("the AGE is read from the newest-created row, whatever the page order", False,
         lambda: choose(_fetch_for(list(reversed(aged)), sealed_two), _registry(full), tester,
                        portal, log=logs.append, now=three_days),
         lambda message: "STALE" in message and made in message)

    # ── #4750: a PROVABLY stale page 1 is RE-READ before it is refused ──────────────────────────
    # 🚨 The CONTROL for the keyed refusal text. An INDEPENDENT literal copy on purpose: asserting
    # a module constant against itself would pass however the refusal were re-worded, and a
    # transient-retry steward keys its signature on this exact sentence
    # (MeshWeaver.Plugins#2077/#2123). If this literal stops matching, the steward stopped
    # recognising the refusal — that is the failure this case exists to make loud.
    KEYED_4433 = ("Re-run this job; the resolver refuses rather than re-reading, because this red "
                  "is the harmless answer and a silently old platform is not.")
    settled = [_run(8676, C, created_at=made)] + aged
    sealed_three = {**sealed_two, 1000 + 8676: _jobs()}
    full3 = {**full, ("mw-plugin-test", "3.0.0-ci.8676"): D1,
             ("memex-portal-ai", "3.0.0-ci.8676"): D2,
             ("mw-plugin-test", C[:7]): D1, ("memex-portal-ai", C[:7]): D2}

    def _flipping_page_one(pages: list[list[dict]]) -> tuple[Fetch, dict]:
        """A fetch whose page 1 answers `pages[0]`, then `pages[1]`, …, repeating the last. Every
        other path is served from the union, so a run chosen off ANY of the pages is readable.
        `state["page1"]` counts the reads — the number this issue is about."""
        state: dict = {"page1": 0, "slept": []}
        base = _fetch_for([row for page in pages for row in page], sealed_three)

        def fetch(path: str):
            if "/runs?" in path and re.search(r"[?&]page=1(?:&|$)", path):
                index = min(state["page1"], len(pages) - 1)
                state["page1"] += 1
                return {"workflow_runs": pages[index]}
            return base(path)
        return fetch, state

    def _with_recent_witness(fetch: Fetch, state: dict, witness: dict) -> Fetch:
        def witnessed(path: str) -> dict:
            if "/runs?" in path and "created=" in path:
                state["witness_reads"] = state.get("witness_reads", 0) + 1
                return {"workflow_runs": [witness]}
            return fetch(path)
        return witnessed

    # ── #73: a stale page can be younger than the 12-hour age guard ───────────────────────────
    # A higher run from the independent created-filtered query proves the cached page omitted it.
    recent_at = made_at + 8.5 * 3600
    recent_witness = _run(8676, C, created_at="2026-09-12T20:00:00Z")
    recent_settled = [recent_witness] + aged
    fetch_young_stale, young_stale = _flipping_page_one([aged, recent_settled])
    fetch_young_stale = _with_recent_witness(fetch_young_stale, young_stale, recent_witness)
    case("#73: an 8.5-hour page 1 is re-read when the independent recent query finds a newer run",
         True,
         lambda: choose(fetch_young_stale, _registry(full3), tester, portal, log=logs.append,
                        now=lambda: recent_at, sleep=young_stale["slept"].append),
         lambda c: c.sha == C and young_stale["page1"] == 2
         and young_stale["witness_reads"] == 1 and young_stale["slept"] == [20.0]
         and any("recent-run probe: main-CD #8676" in l for l in logs)
         and any(l.strip().startswith("re-read 1 of 3:") and "#8676" in l and "SETTLED" in l
                 for l in logs))

    def unreadable_recent_witness(path: str) -> dict:
        if "created=" in path:
            raise ResolutionError("synthetic recent-query read failure")
        return _fetch_for(aged, sealed_two)(path)

    case("#73: an unreadable independent recent query cannot certify the page as fresh", False,
         lambda: choose(unreadable_recent_witness, _registry(full), tester, portal,
                        log=logs.append, now=lambda: recent_at),
         lambda message: "page 1 freshness is unverified" in message
                         and "synthetic recent-query read failure" in message)

    # The first read can be EMPTY too. Previously choose() broke out before asking for the
    # independent witness, reported "newest 0 runs", and the named transient steward could not
    # recognise the GitHub listing fault (Plugins main run 37695330204, 2026-10-07).
    fetch_initial_empty, initial_empty = _flipping_page_one([[], recent_settled])
    fetch_initial_empty = _with_recent_witness(fetch_initial_empty, initial_empty, recent_witness)
    case("an initially EMPTY page 1 with a recent witness is re-read and resolves", True,
         lambda: choose(fetch_initial_empty, _registry(full3), tester, portal, log=logs.append,
                        now=lambda: recent_at, sleep=initial_empty["slept"].append),
         lambda c: c.sha == C and initial_empty["page1"] == 2
         and initial_empty["witness_reads"] == 1 and initial_empty["slept"] == [20.0]
         and any("page 1's newest (none)" in line for line in logs))
    fetch_still_empty, still_empty = _flipping_page_one([[]])
    fetch_still_empty = _with_recent_witness(fetch_still_empty, still_empty, recent_witness)
    case("an initially EMPTY page still EMPTY after bounded re-reads is a keyed refusal", False,
         lambda: choose(fetch_still_empty, _registry(full3), tester, portal, log=logs.append,
                        now=lambda: recent_at, sleep=still_empty["slept"].append),
         lambda message: "STALE run listing" in message and KEYED_4433 in message
         and "came back EMPTY" in message and "newest 0" not in message
         and still_empty["page1"] == 1 + STALE_REREADS
         and still_empty["slept"] == [20.0, 40.0, 60.0])
    # An EMPTY page under a ceiling is CEILING-proven stale on its own: the caller's main passed
    # on that run, so it exists. It must take the keyed bounded re-read, not the unverified-
    # listing error, even when the recent-run query is empty too (automatic review, #6278).
    fetch_ceiling_empty, ceiling_empty = _flipping_page_one([[], settled])
    case("an initially EMPTY page 1 under a passed ceiling is re-read and resolves", True,
         lambda: choose(fetch_ceiling_empty, _registry(full3), tester, portal, log=logs.append,
                        now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=ceiling_empty["slept"].append),
         lambda c: c.set_name == "3.0.0-ci.8676" and ceiling_empty["page1"] == 2
         and ceiling_empty["slept"] == [20.0])
    fetch_ceiling_stuck, ceiling_stuck = _flipping_page_one([[]])
    case("an EMPTY page 1 under a passed ceiling still EMPTY after re-reads is a keyed refusal",
         False,
         lambda: choose(fetch_ceiling_stuck, _registry(full3), tester, portal, log=logs.append,
                        now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=ceiling_stuck["slept"].append),
         lambda message: "STALE run listing" in message and KEYED_4433 in message
         and "#8676" in message and "came back EMPTY" in message
         and "no main-CD witness" not in message
         and ceiling_stuck["page1"] == 1 + STALE_REREADS
         and ceiling_stuck["slept"] == [20.0, 40.0, 60.0])
    fetch_unwitnessed_empty, unwitnessed_empty = _flipping_page_one([[]])
    case("an EMPTY page without a witness names missing evidence, not an absent release", False,
         lambda: choose(fetch_unwitnessed_empty, _registry(full3), tester, portal,
                        log=logs.append, now=lambda: recent_at,
                        sleep=unwitnessed_empty["slept"].append),
         lambda message: "returned EMPTY" in message and "no main-CD witness" in message
         and "No platform set was examined" in message and unwitnessed_empty["page1"] == 1
         and unwitnessed_empty["slept"] == [])

    fetch_settles, settles = _flipping_page_one([aged, settled])
    case("#4750: a page 1 stale by the CEILING is RE-READ, and a settled re-read resolves", True,
         lambda: choose(fetch_settles, _registry(full3), tester, portal, log=logs.append,
                        now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=settles["slept"].append),
         lambda c: c.set_name == "3.0.0-ci.8676" and settles["page1"] == 2
         and settles["slept"] == [20.0]
         and any(l.strip().startswith("re-read 1 of 3:") and "#8676" in l and "SETTLED" in l
                 for l in logs))

    fetch_stuck, stuck = _flipping_page_one([aged])
    case("#4750: …a page still stale after every re-read is REFUSED, keyed text VERBATIM", False,
         lambda: choose(fetch_stuck, _registry(full), tester, portal, log=logs.append,
                        now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=stuck["slept"].append),
         lambda message: KEYED_4433 in message and "#4750" in message
         and f"re-read {STALE_REREADS} time(s)" in message
         and stuck["page1"] == 1 + STALE_REREADS and stuck["slept"] == [20.0, 40.0, 60.0]
         # 🚨 It PROVES it re-read: one line per re-read, naming what page 1 held each time.
         and sum(1 for l in logs if l.strip().startswith("re-read ")) == STALE_REREADS
         and all(f"re-read {n} of {STALE_REREADS}:" in "".join(logs)
                 for n in range(1, STALE_REREADS + 1)))

    fetch_aged, aged_state = _flipping_page_one([aged])
    case("#4750: a page stale by AGE alone is NOT re-read — an inference has nothing to settle",
         False,
         lambda: choose(fetch_aged, _registry(full), tester, portal, log=logs.append,
                        now=three_days, sleep=aged_state["slept"].append),
         lambda message: "STALE" in message and "#4750" not in message
         and aged_state["page1"] == 1 and aged_state["slept"] == [])

    fetch_frozen, frozen = _flipping_page_one([aged])
    case("#4750: a FREEZE reads page 1 ONCE — an incident must not wait on re-reads", True,
         lambda: choose(fetch_frozen, _registry(full), tester, portal, freeze="3.0.0-ci.8203",
                        log=logs.append, now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=frozen["slept"].append),
         lambda c: c.set_name == "3.0.0-ci.8203" and frozen["page1"] == 1
         and frozen["slept"] == [])

    fetch_empty, empty = _flipping_page_one([aged, []])
    # 🚨 …and the refusal must SAY empty, never "still stale every time". An empty re-read is not
    # a staleness finding, and a summary stronger than the evidence under it is the very defect
    # this change exists to remove (found by the automatic review on this PR).
    case("#4750: an EMPTY re-read is not ADOPTED — a page with no rows proves no freshness", False,
         lambda: choose(fetch_empty, _registry(full), tester, portal, log=logs.append,
                        now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=empty["slept"].append),
         lambda message: "STALE" in message and "#8676" in message and "#8207" in message
         and empty["page1"] == 1 + STALE_REREADS
         and any("came back EMPTY" in l for l in logs)
         and "came back EMPTY" in message and "still stale every time" not in message)
    # …and the MIXED case words BOTH counts, rather than rounding to whichever came last.
    fetch_mixed, mixed = _flipping_page_one([aged, [], aged])
    case("#4750: a MIXED run of re-reads reports the stale and the empty counts separately", False,
         lambda: choose(fetch_mixed, _registry(full), tester, portal, log=logs.append,
                        now=lambda: made_at + 3600, passed_ceiling=8676,
                        sleep=mixed["slept"].append),
         lambda message: "2 came back still stale and 1 came back EMPTY" in message
         and "still stale every time" not in message and mixed["page1"] == 1 + STALE_REREADS)

    total += 1
    stale_rows, stale_override = refresh(
        {"run-number": "8203", "set": "3.0.0-ci.8203"},
        lambda: choose(_fetch_for(aged, sealed_two), _registry(full), tester, portal,
                       log=logs.append, now=three_days),
        log=logs.append, rows_of=lambda c: output_rows(c, tester, portal))
    if stale_override or stale_rows.get("set") != "3.0.0-ci.8203" \
            or not any("STALE" in line for line in logs):
        failures.append("a freshness check on a STALE listing must keep its baseline and say why — "
                        f"override={stale_override}, set={stale_rows.get('set')!r}")

    # The OUTPUT of a default run must be what it was: one inert `lag=` key and the unchanged
    # closing sentence. A run that DID follow main says so instead — the summary may never carry a
    # lag row under a sentence claiming the newest set is always taken.
    total += 1
    # 🚨 Guarded: a bare call here would CRASH the suite instead of failing a named case, and a
    # traceback tells a reader which line threw but not which property broke.
    try:
        plain = output_rows(choose(_fetch_for(two, sealed_two), _registry(full), tester, portal,
                                   log=logs.append), tester, portal)
        followed = output_rows(choose(_fetch_for(two, sealed_two), _registry(full), tester, portal,
                                      log=logs.append, passed_ceiling=8203), tester, portal)
    except Exception as error:                       # noqa: BLE001 — a throw here IS the failure
        plain = followed = {"lag": f"<{type(error).__name__}: {error}>"}
        failures.append(f"output rows: resolving for the row probe threw — {error}")
    if plain.get("lag") != "" or "lag" not in plain or followed.get("lag", "") == "":
        failures.append(f"output rows: `lag` must always be present and empty by default — "
                        f"default={plain.get('lag')!r}, followed={followed.get('lag')!r}")
    total += 1
    if set(plain) != set(followed):
        failures.append("output rows: a run that followed main must produce the SAME key set as "
                        f"one that did not — {set(plain) ^ set(followed)}")

    def _fetch_main(passed_set: str | None, has_run: bool = True, job: bool = True,
                    before: list[dict] | None = None, after: list[dict] | None = None) -> Fetch:
        """`before`/`after` place EXTRA annotations around the real one, in list order.

        The annotations endpoint does not promise emission order, so a case that pins the reader's
        answer must be able to put a decoy on either side of the verdict.
        """
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                # `created_at` travels because the "none named" refusal prints the NEWEST run's
                # date — the one fact that tells a stale listing from a broken main. Two runs,
                # and the OLDER one is listed FIRST on purpose: the message must take `max`, and
                # with a single run (or the newest first) a regression to `runs[0]` would pass.
                return {"workflow_runs": [
                    {"id": 555, "created_at": "2026-08-19T06:00:00Z"},
                    {"id": 556, "created_at": "2026-09-14T08:00:00Z"},
                ] if has_run else []}
            if "/jobs" in path:
                rows = [{"id": 777, "name": PLATFORM_REF_JOB}] if job else []
                return {"total_count": len(rows), "jobs": rows}
            if "/check-runs/777/annotations" in path:
                real = ([] if passed_set is None
                        else [{"title": NOTICE_TITLE,
                               "message": f"{passed_set} — core {B[:9]} (the newest)"}])
                return {"annotations": (before or []) + real + (after or [])}
            raise AssertionError(path)
        return fetch

    def _ceiling_case(name: str, fetch: Fetch, expect: int | None, says: str = "",
                      absent: str = "") -> None:
        """`says` is looked for in the per-run notes AND in the refusal — one is the log a reader
        scrolls, the other the sentence they act on, and a case may pin either. `absent` pins the
        opposite: a sentence that must NOT be spoken, for the cases where the wrong behaviour is
        not a wrong NUMBER but a true-sounding note about how a right one was reached."""
        nonlocal total
        total += 1
        result = main_passed_ceiling(fetch, SATELLITE, log=logs.append)
        spoken = result.notes + ([result.refusal] if result.refusal else [])
        if result.number != expect:
            failures.append(f"{name}: ceiling {result.number}, expected {expect}")
        elif says and not any(says in line for line in spoken):
            failures.append(f"{name}: nothing said {says!r} — notes={result.notes}, "
                            f"refusal={result.refusal!r}")
        elif absent and any(absent in line for line in spoken):
            failures.append(f"{name}: said {absent!r}, which must not be said here — "
                            f"notes={result.notes}")

    def _refusal_of(fetch: Fetch) -> str:
        return main_passed_ceiling(fetch, SATELLITE, log=logs.append).refusal

    def _freeze_case(name: str, freeze: str | None, fetch: Fetch, expect_fatal: bool,
                     says: str = "") -> None:
        nonlocal total
        total += 1
        result = ceiling_for(fetch, SATELLITE, freeze, log=logs.append)
        fatal = bool(result.refusal)
        spoken = result.notes + ([result.refusal] if result.refusal else [])
        if fatal != expect_fatal:
            failures.append(f"{name}: fatal={fatal}, expected {expect_fatal}")
        elif says and not any(says in line for line in spoken):
            failures.append(f"{name}: nothing said {says!r} — {spoken}")

    # ── a STALE `status=success` main listing (#4433's second listing) is proven, re-read, refused ──
    # Modelled on the measured incident (MeshWeaver.Plugins PR #2307, run 35830062164): the filtered
    # page's newest vouching run named set 9081 while main had passed on 9218. Every case in the
    # first group FAILED on the unguarded reader (it resolved 9081 silently); the second group are
    # the controls that must NOT be read as staleness — above all a RED main, which legitimately keeps
    # an old ceiling.
    _OLD_MAIN = {"id": 35587322366, "event": "push", "head_branch": "main", "status": "completed",
                 "conclusion": "success", "created_at": "2026-09-21T10:10:00Z"}
    _NEW_MAIN = {"id": 35822711093, "event": "push", "head_branch": "main", "status": "completed",
                 "conclusion": "success", "created_at": "2026-09-23T05:30:47Z",
                 "html_url": f"https://github.com/{SATELLITE}/actions/runs/35822711093"}
    _SETS = {35587322366: "3.0.0-ci.9081", 35822711093: "3.0.0-ci.9218"}
    # The steward's run-void signature (MeshWeaver.Plugins scripts/retry-known-transients.py) keys
    # on this prefix. An INDEPENDENT literal on purpose, like KEYED_4433 below.
    STEWARD_4433_PREFIX = "GitHub served a STALE run listing (MeshWeaver#4433): page 1 of "

    def _stale_main(stale_reads: int, witness: dict | None, probe_fails: bool = False,
                    probe_fails_after: int | None = None) -> Fetch:
        """The `status=success` page is served STALE for the first `stale_reads` reads, fresh
        after; the unfiltered page shows `witness` (or nothing extra) above the old run. The probe
        fails always (`probe_fails`) or on every read after the first `probe_fails_after`."""
        core = _fetch_for(two, sealed_two)
        filtered_reads = [0]
        probe_reads = [0]

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                if "status=success" in path:
                    filtered_reads[0] += 1
                    fresh = filtered_reads[0] > stale_reads
                    return {"workflow_runs": [_NEW_MAIN, _OLD_MAIN] if fresh else [_OLD_MAIN]}
                probe_reads[0] += 1
                if probe_fails or (probe_fails_after is not None
                                   and probe_reads[0] > probe_fails_after):
                    raise ResolutionError("GET unfiltered listing: HTTP 502")
                return {"workflow_runs": ([witness] if witness else []) + [_OLD_MAIN]}
            jobs = re.search(r"/actions/runs/(\d+)/jobs", path)
            if jobs:
                return {"total_count": 1,
                        "jobs": [{"id": int(jobs.group(1)), "name": PLATFORM_REF_JOB}]}
            notice = re.search(r"/check-runs/(\d+)/annotations", path)
            if notice:
                return {"annotations": [{"title": NOTICE_TITLE,
                                         "message": f"{_SETS[int(notice.group(1))]} — core {B[:9]}"}]}
            raise AssertionError(path)
        return fetch

    def _stale_case(name: str, fetch: Fetch, expect: int | None, waits: list[float],
                    says: str = "", starts: str = "") -> None:
        nonlocal total
        total += 1
        slept: list[float] = []
        result = main_passed_ceiling(fetch, SATELLITE, log=logs.append, sleep=slept.append)
        spoken = result.notes + ([result.refusal] if result.refusal else [])
        if result.number != expect:
            failures.append(f"{name}: ceiling {result.number}, expected {expect} — "
                            f"notes={result.notes}")
        elif slept != waits:
            failures.append(f"{name}: slept {slept}, expected {waits} — a re-read must happen "
                            "exactly when staleness is PROVEN, and never otherwise")
        elif says and not any(says in line for line in spoken):
            failures.append(f"{name}: nothing said {says!r} — {spoken}")
        elif starts and not result.refusal.startswith(starts):
            failures.append(f"{name}: the refusal must begin {starts!r} — got "
                            f"{result.refusal[:120]!r}")

    _backoff = [STALE_REREAD_BACKOFF_SECONDS * n for n in range(1, STALE_REREADS + 1)]
    _stale_case("a provably stale main listing is RE-READ and the fresh page decides (9218, not 9081)",
                _stale_main(1, _NEW_MAIN), 9218, _backoff[:1], "SETTLED after 1 re-read")
    _stale_case("…and one still stale after every re-read is REFUSED, never resolved from",
                _stale_main(99, _NEW_MAIN), None, _backoff, "35822711093")
    _stale_case("…and that refusal carries the steward's #4433 prefix byte for byte",
                _stale_main(99, _NEW_MAIN), None, _backoff, starts=STEWARD_4433_PREFIX)
    _stale_case("…and it names the stale page's newest row, so a reader sees the two ids side by side",
                _stale_main(99, _NEW_MAIN), None, _backoff, "35587322366")
    # Controls: nothing here PROVES the filtered page stale, so it is used as served, with no re-read.
    _stale_case("control: a newer main run that FAILED (a red main) keeps the old ceiling — no re-read",
                _stale_main(99, {**_NEW_MAIN, "conclusion": "failure"}), 9081, [],
                "nothing proves the page stale")
    _stale_case("control: a newer main run still IN PROGRESS proves nothing",
                _stale_main(99, {**_NEW_MAIN, "status": "in_progress", "conclusion": None}), 9081, [])
    _stale_case("control: a newer green PULL-REQUEST run is not in the vouching set",
                _stale_main(99, {**_NEW_MAIN, "event": "pull_request"}), 9081, [])
    _stale_case("control: a newer green run on ANOTHER branch proves nothing about main",
                _stale_main(99, {**_NEW_MAIN, "head_branch": "feat/x"}), 9081, [])
    _stale_case("control: a green run with an OLDER id (a re-run of an old run) proves nothing",
                _stale_main(99, {**_NEW_MAIN, "id": 35500000000}), 9081, [])
    _stale_case("control: an unreadable probe is NOTED, never refused on — it proves nothing",
                _stale_main(99, _NEW_MAIN, probe_fails=True), 9081, [], "NOT checked")
    # Copilot review on #5495: once PROVEN stale, a probe that later fails to read must not end the
    # re-reads — "no witness" from an unread probe proves nothing, and the page is still the old one.
    _stale_case("once proven stale, a LATER unreadable probe does not resolve from the stale page",
                _stale_main(99, _NEW_MAIN, probe_fails_after=1), None, _backoff,
                starts=STEWARD_4433_PREFIX)
    _stale_case("…and the page still settles on the positive fresh read that contains the witness",
                _stale_main(2, _NEW_MAIN, probe_fails_after=1), 9218, _backoff[:2],
                "at least as new as the witness")

    def _refuses(_path: str) -> dict:
        raise AssertionError("a freeze must not consult main at all")

    _freeze_case("a freeze skips the ceiling ENTIRELY — main is never consulted",
                 "3.0.0-ci.8207", _refuses, False, "overrides the main ceiling")
    _freeze_case("…so an unreadable ceiling under a freeze is NOT fatal",
                 "3.0.0-ci.8207", _fetch_main(None, has_run=False), False)
    _freeze_case("…while without a freeze it IS fatal",
                 None, _fetch_main(None, has_run=False), True, "no successful run")

    _ceiling_case("main's newest passed set is read back from its own run notice",
                  _fetch_main("3.0.0-ci.8203"), 8203, "8203")
    _ceiling_case("a prerelease set name in the notice is read too",
                  _fetch_main("3.0.0-rc.1-ci.8203"), 8203, "8203")
    _ceiling_case("no successful main run ⇒ no ceiling (the caller must go RED)",
                  _fetch_main(None, has_run=False), None, "no successful run")
    _ceiling_case("a main run that named no set ⇒ no ceiling, and the reason is recorded",
                  _fetch_main(None), None, "annotation")
    _ceiling_case("a main run without the platform-ref job ⇒ skipped, named",
                  _fetch_main("3.0.0-ci.8203", job=False), None, PLATFORM_REF_JOB)
    # 🚨 The refusal names WHEN the newest run examined was created, and says that a newer run
    # existing means the LISTING was stale (re-run), not main. Measured 2026-09-14: GitHub served
    # a page from 08-19 for one `status=success` call and the red read as "main is broken" until
    # someone re-issued the query by hand. A message nobody pins drifts; this pins both halves.
    _ceiling_case("…and the refusal names the NEWEST run's date (max, not runs[0]) so a stale "
                  "listing is legible",
                  _fetch_main("3.0.0-ci.8203", job=False), None, "created 2026-09-14T08:00:00Z")
    _ceiling_case("…and tells the reader a newer run means the listing was stale, not main",
                  _fetch_main("3.0.0-ci.8203", job=False), None, "stale page")

    # ── 🚨 THE REFUSAL MUST NOT SEND A READER AT `main` WHEN THE LISTING IS WHAT FAILED (#4664) ──
    # Measured 2026-09-17 on MeshWeaver.Plugins PR #2038 (job 105367690432): GitHub served a page
    # from 2026-08-13 — every row predating this very job — and the message closed on "Fix main, or
    # set the repo VARIABLE MW_PLATFORM_REF". The reader concluded main was broken and that NO pull
    # request in the repository could resolve a platform set, while four were resolving one in the
    # same minutes; a second agent then spent an investigation overturning it. The stale-listing
    # sentence was present and buried: mid-paragraph, behind twelve identical skip notes, ahead of
    # the remedy that closed the message. Third occurrence, second reader misdirected.
    #
    # `MEASURED_MISDIRECTION` is that message, from the job log, and it is the CONTROL: the guard
    # must reject it, or every ordering case under it checks nothing.
    MEASURED_MISDIRECTION = (
        "this run asked to follow `main` (--passed-on-main), so it resolves the newest sealed set "
        "main has already passed, and none could be established. main run 31741597338: no "
        "`Resolve the released platform` job — skipped main run 31738246252: no `Resolve the "
        "released platform` job — skipped none of the 12 successful main run(s) named the set it "
        "resolved (newest run examined was created 2026-08-13T20:35:15Z). If a successful `ci.yml` "
        "push run on main exists that is NEWER than that, GitHub's run listing served a stale page "
        "for this call — re-run this job; the resolver does not retry on its own, because a run "
        "listing is its input and a gate never tests its own inputs. Fix main, or set the repo "
        "VARIABLE MW_PLATFORM_REF to select one set explicitly. Refusing to fall back to the "
        "newest sealed set: that is what reddened every open pull request at once.")
    total += 1
    if not misdirects_to_main(MEASURED_MISDIRECTION):
        failures.append("the ordering guard PASSES the message measured on 2026-09-17 (Plugins job "
                        "105367690432) — it checks nothing, and every case below it is decorative")
    total += 1
    if misdirects_to_main("  1 · TEST THE LISTING — re-run.\n  2 · ONLY IF … then fix main."):
        failures.append("the ordering guard rejects a CONDITIONAL fix-main remedy — it would "
                        "forbid the very wording it exists to require")
    total += 1
    if misdirects_to_main("  1 · nothing implicates anything here."):
        failures.append("a refusal that never mentions main must not be read as misdirection")
    total += 1
    if not misdirects_to_main("Fix main.\n  1 · TEST THE LISTING — re-run.\n  2 · ONLY IF … fix main."):
        failures.append("a `fix main` in the HEADER escapes the guard — the reader meets it before "
                        "any remedy, which is before any test that could falsify it")

    _STALE = _fetch_main("3.0.0-ci.8203", job=False)   # every row examined predates the job
    total += 1
    if misdirects_to_main(_refusal_of(_STALE)):
        failures.append("a listing whose every row predates the job still sends the reader at "
                        f"main:\n{_refusal_of(_STALE)}")
    total += 1
    _first = (remedy_blocks(_refusal_of(_STALE)) or [""])[0]
    if "TEST THE LISTING" not in _first or "Re-run all jobs" not in _first:
        failures.append("remedy 1 must be the falsifiable listing test and the re-run that fixes "
                        f"it — got {_first!r}")
    total += 1
    if "#4303" not in _refusal_of(_STALE):
        failures.append("the remedy must say why the WHOLE run and not the failed jobs alone "
                        "(a failed-jobs re-run can read the earlier attempt's artefacts, #4303)")
    total += 1
    if "MW_PLATFORM_REF" not in (remedy_blocks(_refusal_of(_STALE)) or [""])[-1]:
        failures.append("MW_PLATFORM_REF is the escape hatch and stays LAST — it is an incident "
                        "instruction, never the lead")
    # 🚨 Asserted on the REFUSAL, not on the notes: the old paragraph carried these ids too, in
    # twelve skip lines nobody read. The id has to stand in the sentence the reader acts on.
    total += 1
    if "run 556" not in _refusal_of(_STALE):
        failures.append("the refusal must name the newest run it examined, by id — the month-old "
                        "ids were the tell someone had to go digging for (#4664)")
    total += 1
    if "actions/runs/556" not in _refusal_of(_STALE):
        failures.append("the refusal must carry a link that falsifies the listing in one click")
    total += 1
    _pinned = main_passed_ceiling(_STALE, SATELLITE, log=logs.append,
                                  now=lambda: _created({"created_at": "2026-09-18T08:00:00Z"}))
    if "(4 days ago)" not in _pinned.refusal:
        failures.append("the refusal must say how OLD the newest run it examined is — the tell "
                        f"that unlocked #4664 was a month-old run id; got {_pinned.refusal!r}")

    # 🚨 THE OTHER BRANCH IS NOT THE SAME MESSAGE. Runs that DID carry the job and still named no
    # set are main answering for itself, so that refusal leads with main and puts the listing test
    # second — the ordering follows the evidence rather than a preference, and both orderings must
    # cite what implicates main before asking anyone to fix it.
    _SILENT = _fetch_main(None)                        # the job ran; it published no notice
    total += 1
    _lead = (remedy_blocks(_refusal_of(_SILENT)) or [""])[0]
    if "MAIN'S OWN ANSWER" not in _lead or "DID carry" not in _lead:
        failures.append("runs that carried the job and named no set must lead with MAIN, citing "
                        f"the runs that implicate it — got {_lead!r}")
    total += 1
    if misdirects_to_main(_refusal_of(_SILENT)):
        failures.append("the main-first refusal blames main without citing what implicates it")
    total += 1
    if "stale page" not in _refusal_of(_SILENT):
        failures.append("even the main-first refusal must keep the listing test — a stale page "
                        "can produce this shape too, and the reader must be able to falsify it")

    # 🚨 A MIXED page reads as no evidence at all, and must lead with the listing (Copilot, #4681).
    # One row predates the job, one row's annotations GitHub refuses: neither skip reason covers the
    # whole page, yet not one row was read for content. Counting the reasons separately put this on
    # the MAIN'S OWN ANSWER branch, naming ZERO runs that carried the job while saying "Fix main".
    def _fetch_main_mixed(path: str):
        core = _fetch_for(two, sealed_two)
        if f"/repos/{SATELLITE}/" not in path:
            return core(path)
        if "/actions/workflows/" in path:
            return {"total_count": 2, "workflow_runs": [
                {"id": 555, "created_at": "2026-08-19T06:00:00Z"},
                {"id": 556, "created_at": "2026-09-14T08:00:00Z"}]}
        if "/actions/runs/555/jobs" in path:
            return {"total_count": 0, "jobs": []}
        if "/actions/runs/556/jobs" in path:
            return {"total_count": 1, "jobs": [{"id": 778, "name": PLATFORM_REF_JOB}]}
        if "/check-runs/778/annotations" in path:
            raise ResolutionError("HTTP 500 (GitHub server error)")
        raise AssertionError(path)

    total += 1
    _mixed = _refusal_of(_fetch_main_mixed)
    if misdirects_to_main(_mixed) or "TEST THE LISTING" not in (remedy_blocks(_mixed) or [""])[0]:
        failures.append("a MIXED page — one row predating the job, one with unreadable "
                        "annotations, neither reason covering it alone — must still lead with the "
                        f"LISTING: no row that could implicate main was read\n{_mixed}")
    total += 1
    if not misdirects_to_main("  1 · MAIN'S OWN ANSWER — 0 of the 12 run(s) examined DID carry the "
                              "job and named no set. Fix main."):
        failures.append("a `DID carry` claim over ZERO runs is not evidence about main — the guard "
                        "must reject it, or the marker becomes a way to say `Fix main` for free")

    def _contradicting(path: str):
        if f"/repos/{SATELLITE}/" in path and "/actions/workflows/" in path:
            return {"total_count": 9, "workflow_runs": []}
        return _fetch_main(None, has_run=False)(path)

    _ceiling_case("a page returning NO rows while declaring total_count>0 is named a bad READ, "
                  "not an empty history",
                  _contradicting, None, "contradicts itself")

    # ── 🚨 AN ANNOTATION BELONGS TO AN ATTEMPT, NOT TO A RUN (#4491) ────────────────────────────
    # `/runs/{id}/jobs` serves the LATEST attempt. After `rerun-failed-jobs`, GitHub re-creates a
    # record for every job of the new attempt — including the ones it did not re-run — carrying
    # none of the earlier attempt's annotations. The run still reads `success`, so its contribution
    # to the ceiling vanishes silently and the satellite pins every pull request to an older set
    # while stating, falsely, that `main` has not passed on the newer one.
    #
    # Measured 2026-09-16 on MeshWeaver.Plugins: run 35073843357 resolved 3.0.0-ci.8721, died on an
    # artifact-service 403 (`FinalizeArtifact`, tests failed: 0), was re-run and concluded success.
    # Attempt 1's `Resolve the released platform` job carried the annotation; attempt 2's record
    # for the same, NOT-re-run job carried zero. Every open PR then resolved 8716 — including the
    # one adopting a core capability that only exists from 8721 on.
    def _fetch_attempts(latest: str | None, earlier: str | None, attempts: int = 2) -> Fetch:
        """A run re-run `attempts` times: the latest attempt's record and attempt 1's disagree."""
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                return {"workflow_runs": [
                    {"id": 556, "created_at": "2026-09-14T08:00:00Z", "run_attempt": attempts},
                ]}
            # The ATTEMPT-scoped endpoint must be asked for by path — a reader that keeps using
            # `/runs/{id}/jobs` never reaches this branch and sees only the latest attempt.
            if "/attempts/1/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 701, "name": PLATFORM_REF_JOB}]}
            if "/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 702, "name": PLATFORM_REF_JOB}]}
            for job_id, named in ((701, earlier), (702, latest)):
                if f"/check-runs/{job_id}/annotations" in path:
                    return {"annotations": [] if named is None else [
                        {"title": NOTICE_TITLE, "message": f"{named} — core {B[:9]}"}]}
            raise AssertionError(path)
        return fetch

    _ceiling_case("a partial re-run erases the annotation from the latest attempt — the earlier "
                  "attempt that published it is read instead (#4491)",
                  _fetch_attempts(latest=None, earlier="3.0.0-ci.8721"), 8721, "8721")
    _ceiling_case("…and the note SAYS it fell back, naming the attempt, so the log is not silent "
                  "about where the number came from",
                  _fetch_attempts(latest=None, earlier="3.0.0-ci.8721"), 8721,
                  "read from attempt 1")
    _ceiling_case("a genuine RE-RESOLUTION still decides — the NEWEST attempt carrying an "
                  "annotation wins, never the oldest",
                  _fetch_attempts(latest="3.0.0-ci.8730", earlier="3.0.0-ci.8721"), 8730, "8730")
    _ceiling_case("…and that case does NOT claim a fallback happened",
                  _fetch_attempts(latest="3.0.0-ci.8730", earlier="3.0.0-ci.8721"), 8730,
                  "main run 556 passed on core CD #8730")
    _ceiling_case("no attempt carrying the job published one ⇒ still skipped, and the note counts "
                  "the attempts searched rather than implying one was never looked at",
                  _fetch_attempts(latest=None, earlier=None), None, "2 attempt(s)")

    # ── 🚨 AN UNREADABLE ATTEMPT IS NOT A SILENT ONE (Copilot review, #4493) ────────────────────
    # The fallback above is licensed by a response that came back and carried no matching
    # annotation. A read that FAILED licenses nothing: the newer attempt is the one that may hold a
    # genuine re-resolution, so consulting an older one would publish a stale verdict under a note
    # asserting the newer attempt carried none — false in exactly the way #4491's own sentence was
    # false. The three cases below are the guard; the two #4491 cases above are the control that
    # shows the fallback itself is still live and was not simply disabled.
    def _fetch_attempt_unreadable(where: str, earlier: str = "3.0.0-ci.8203") -> Fetch:
        """The LATEST attempt cannot be read; attempt 1 carries an OLDER annotation."""
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                return {"workflow_runs": [
                    {"id": 557, "created_at": "2026-09-14T08:00:00Z", "run_attempt": 2}]}
            if "/attempts/1/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 711, "name": PLATFORM_REF_JOB}]}
            if "/jobs" in path:
                if where == "jobs":
                    raise ResolutionError("GET /jobs: HTTP 500 (GitHub server error) (a fixture)")
                return {"total_count": 1, "jobs": [{"id": 712, "name": PLATFORM_REF_JOB}]}
            if "/check-runs/712/annotations" in path:
                raise ResolutionError("GET /annotations: HTTP 500 (GitHub server error) (a fixture)")
            if "/check-runs/711/annotations" in path:
                return {"annotations": [{"title": NOTICE_TITLE,
                                         "message": f"{earlier} — core {B[:9]}"}]}
            raise AssertionError(path)
        return fetch

    _ceiling_case("the latest attempt's JOB LISTING is unreadable ⇒ the run is SKIPPED, never "
                  "answered from an older attempt's stale verdict",
                  _fetch_attempt_unreadable("jobs"), None, "jobs unreadable")
    _ceiling_case("the latest attempt's ANNOTATIONS are unreadable ⇒ the run is SKIPPED too",
                  _fetch_attempt_unreadable("annotations"), None, "annotations unreadable")
    _ceiling_case("…and the note says an unreadable attempt is not a silent one, so nobody reads "
                  "the skip as `this attempt published nothing`",
                  _fetch_attempt_unreadable("annotations"), None,
                  "An unreadable attempt is not a silent one")

    # ── 🚨 THE BOUND COUNTS RUNS, NOT NOTES (Copilot review, #4493) ─────────────────────────────
    # `len(notes) >= limit` was a proxy for "runs examined" only while every run emitted exactly
    # one note. The attempt fallback emits a SECOND note for each run it rescues, so twelve such
    # runs reach the bound after SIX — and `best` being a max over the runs examined, the answer is
    # the highest set among the first half. Here the newest set is on the LAST of twelve runs, so a
    # note-counting bound answers 8203 where the true ceiling is 8250.
    def _fetch_many_fallback_runs(count: int, base: int, last: int) -> Fetch:
        """`count` runs, each re-run once so its latest attempt lost the annotation."""
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                return {"workflow_runs": [
                    {"id": 600 + i, "created_at": "2026-09-14T08:00:00Z", "run_attempt": 2}
                    for i in range(count)]}
            for i in range(count):
                if f"/runs/{600 + i}/attempts/1/jobs" in path:
                    return {"total_count": 1,
                            "jobs": [{"id": 6000 + i * 10 + 1, "name": PLATFORM_REF_JOB}]}
                if f"/runs/{600 + i}/jobs" in path:
                    return {"total_count": 1,
                            "jobs": [{"id": 6000 + i * 10 + 2, "name": PLATFORM_REF_JOB}]}
                if f"/check-runs/{6000 + i * 10 + 1}/annotations" in path:
                    named = last if i == count - 1 else base
                    return {"annotations": [{"title": NOTICE_TITLE,
                                             "message": f"3.0.0-ci.{named} — core {B[:9]}"}]}
                if f"/check-runs/{6000 + i * 10 + 2}/annotations" in path:
                    return {"annotations": []}
            raise AssertionError(path)
        return fetch

    _ceiling_case("twelve runs that each fell back emit two notes apiece — every one is still "
                  "examined, so the newest set on the LAST of them is the ceiling",
                  _fetch_many_fallback_runs(MAIN_RUNS_EXAMINED, 8203, 8250), 8250, "8250")

    # ── 🚨 THE FALLBACK IS LICENSED BY A LOST ANNOTATION, NOT A MISSING JOB (review, #4493) ─────
    # #4491's case is the job being PRESENT with an EMPTY annotation list. A latest attempt that
    # does not carry the job at all establishes nothing about what this run resolved, and reviving
    # an older attempt's annotation would assert a set on its behalf. That run is skipped, as it
    # was before #4491 — the two cases must not share a branch.
    def _fetch_attempt_without_job(earlier: str = "3.0.0-ci.8203") -> Fetch:
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                return {"workflow_runs": [
                    {"id": 558, "created_at": "2026-09-14T08:00:00Z", "run_attempt": 2}]}
            if "/attempts/1/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 721, "name": PLATFORM_REF_JOB}]}
            if "/jobs" in path:                       # the LATEST attempt carries some other job
                return {"total_count": 1, "jobs": [{"id": 722, "name": "Something else"}]}
            if "/check-runs/721/annotations" in path:
                return {"annotations": [{"title": NOTICE_TITLE,
                                         "message": f"{earlier} — core {B[:9]}"}]}
            raise AssertionError(path)
        return fetch

    _ceiling_case("a latest attempt that does not carry the platform-ref job at all ⇒ the run is "
                  "SKIPPED, not answered from an older attempt that did",
                  _fetch_attempt_without_job(), None, f"no `{PLATFORM_REF_JOB}` job")

    # ── 🚨 AN ANSWER THAT IS NOT THE ONE WE WANTED IS STILL AN ANSWER (review on #352/#128/#221) ─
    # #4491's licence is a LOST annotation — an EMPTY list, because a partial re-run re-creates the
    # record carrying none. The guard implemented "no annotation matching our TITLE", which is
    # strictly broader: a latest attempt that published SOMETHING ELSE (a `::warning` from a step
    # in the same job lands on the same check run) took the fallback too, and an older attempt's
    # set was then asserted under a note saying the newer attempt carried none. That note is false
    # in exactly the way #4491's own sentence was false, and the ceiling it publishes is STALE —
    # which is the one outcome `--passed-on-main` exists to prevent.
    #
    # The distinction is the whole of it: EMPTY means the record lost what the attempt published;
    # NON-EMPTY means the attempt published this, and whether it names a set is the next branch's
    # question, never a reason to speak for an older attempt.
    def _fetch_attempt_untitled(earlier: str = "3.0.0-ci.8203") -> Fetch:
        """The LATEST attempt's list came back NON-EMPTY, carrying an unrelated annotation."""
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                return {"workflow_runs": [
                    {"id": 560, "created_at": "2026-09-14T08:00:00Z", "run_attempt": 2}]}
            if "/attempts/1/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 741, "name": PLATFORM_REF_JOB}]}
            if "/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 742, "name": PLATFORM_REF_JOB}]}
            if "/check-runs/741/annotations" in path:
                return {"annotations": [{"title": NOTICE_TITLE,
                                         "message": f"{earlier} — core {B[:9]}"}]}
            if "/check-runs/742/annotations" in path:
                return {"annotations": [{"title": "Some other check",
                                         "message": "an unrelated annotation on the same job"}]}
            raise AssertionError(path)
        return fetch

    _ceiling_case("a latest attempt whose annotation list is NON-EMPTY but carries no platform "
                  "notice ⇒ the run is SKIPPED — an older attempt's set is NOT resurrected",
                  _fetch_attempt_untitled(), None, "no `Platform for this run` annotation")
    _ceiling_case("…and no note claims a fallback happened, because none did",
                  _fetch_attempt_untitled(), None, absent="read from attempt 1")

    # ── 🚨 THE WALK BACK IS BOUNDED (review on #206) ─────────────────────────────────────────────
    # Each attempt consulted costs a jobs read AND an annotations read, and `run_attempt` has no
    # ceiling of its own. Twelve runs each re-run a dozen times is 288 extra calls on the CI
    # critical path — spent, by construction, during the incident that made someone re-run them.
    # The module bounds every other walk it makes (MAIN_RUNS_EXAMINED, MAX_RUN_PAGES); this one
    # is bounded too, and SAYS so when it stops, so a truncated search is never read as an answer.
    def _fetch_attempt_deep(attempts: int, earliest_named: str = "3.0.0-ci.8203") -> Fetch:
        """Every attempt but the FIRST lost its annotations; attempt 1 published a set."""
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                return {"workflow_runs": [
                    {"id": 561, "created_at": "2026-09-14T08:00:00Z", "run_attempt": attempts}]}
            if "/attempts/1/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 751, "name": PLATFORM_REF_JOB}]}
            if "/jobs" in path or "/attempts/" in path:
                return {"total_count": 1, "jobs": [{"id": 752, "name": PLATFORM_REF_JOB}]}
            if "/check-runs/751/annotations" in path:
                return {"annotations": [{"title": NOTICE_TITLE,
                                         "message": f"{earliest_named} — core {B[:9]}"}]}
            if "/check-runs/752/annotations" in path:
                return {"annotations": []}
            raise AssertionError(path)
        return fetch

    _ceiling_case("a run re-run more times than the walk is allowed to look back ⇒ the walk STOPS "
                  "and says it was bounded, rather than spending a call per attempt",
                  _fetch_attempt_deep(CEILING_ATTEMPTS_WALKED + 6), None,
                  f"stopped after {CEILING_ATTEMPTS_WALKED} attempt(s)")
    # 🚨 …counting the attempts it READ, not the range it walked (Copilot review on this PR): an
    # intermediate attempt with no matching job is skipped without being looked into, so a note
    # asserting every attempt in the range was EMPTY would say more than was read.
    _ceiling_case("…and the truncation note counts the attempts that RETURNED empty annotations",
                  _fetch_attempt_deep(CEILING_ATTEMPTS_WALKED + 6), None,
                  f"that carried a `{PLATFORM_REF_JOB}` job each returned an EMPTY annotation list")
    _ceiling_case("…never asserting emptiness over attempts it never looked into",
                  _fetch_attempt_deep(CEILING_ATTEMPTS_WALKED + 6), None,
                  absent="all carry an EMPTY annotation list")
    _ceiling_case("…and a run within the bound still reaches the attempt that published a set",
                  _fetch_attempt_deep(CEILING_ATTEMPTS_WALKED), 8203, "8203")

    # ── 🚨 THE RUN LISTING IS READ INSIDE THE REFUSAL, NOT OUTSIDE IT (review on #186) ───────────
    # Every per-run read in this function already turns a `ResolutionError` into a SKIP with a
    # named reason. The LISTING call did not: a GitHub failure there escaped `main()` as an
    # uncaught traceback, so the one option whose whole purpose is to fail with a named RED
    # verdict failed with a stack trace instead — no `::error`, no step summary, and nothing
    # telling the reader whether main had passed anything or GitHub had simply not answered.
    def _listing_unreadable(path: str):
        if "/actions/workflows/" in path:
            raise ResolutionError("HTTP 503 (GitHub server error) after 4 attempts")
        raise AssertionError(path)

    total += 1
    try:
        _unread = main_passed_ceiling(_listing_unreadable, SATELLITE, log=logs.append)
    except Exception as error:                       # noqa: BLE001 — an escape here IS the failure
        failures.append("an unreadable run LISTING must be a named refusal, not an escaping "
                        f"{type(error).__name__}: {error}")
    else:
        if _unread.number is not None:
            failures.append("an unreadable run listing must never yield a ceiling — got "
                            f"{_unread.number}")
        elif not _unread.refusal or "listing" not in _unread.refusal.lower():
            failures.append("the refusal for an unreadable run listing must name the LISTING as "
                            f"what could not be read — got {(_unread.refusal or '')[:160]!r}")

    # ── 🚨 PRESENT-BUT-UNPARSEABLE IS NOT ABSENT (review, #4493) ────────────────────────────────
    # An annotation carrying the production title whose message names no set reaches the same dead
    # end as no annotation at all. Reported as "no annotation" it hides a malformed notice or a
    # schema change — the one case where the reader most needs to know something WAS published.
    def _fetch_unparseable(message: str) -> Fetch:
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                return {"workflow_runs": [{"id": 559, "created_at": "2026-09-14T08:00:00Z"}]}
            if "/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 731, "name": PLATFORM_REF_JOB}]}
            if "/check-runs/731/annotations" in path:
                return {"annotations": [{"title": NOTICE_TITLE, "message": message}]}
            raise AssertionError(path)
        return fetch

    _ceiling_case("a `Platform for this run` annotation whose message names no set ⇒ still no "
                  "ceiling, but the note says PRESENT and unparseable, never absent",
                  _fetch_unparseable("the platform set is now reported elsewhere"), None,
                  "are PRESENT but none names a set")
    _ceiling_case("…and it quotes the message, so a schema change is diagnosable from the log "
                  "alone",
                  _fetch_unparseable("the platform set is now reported elsewhere"), None,
                  "the platform set is now reported elsewhere")
    # 🚨 …AND THE SUMMARY SEPARATES THEM TOO (Copilot review on a vendored copy). #4493 split
    # the two per-run NOTES and left the aggregate counting both as `silent`, under a sentence
    # saying those runs "published no notice" — which is the opposite of true for the unparseable
    # half, and points the reader at "main published nothing" when the actual fault is a malformed
    # notice or a schema change. The refusal is the sentence an operator acts on; it must not
    # contradict the note three lines above it.
    _ceiling_case("the REFUSAL counts a present-but-unparseable notice apart from a silent run, "
                  "rather than reporting it as a run that published nothing",
                  _fetch_unparseable("the platform set is now reported elsewhere"), None,
                  "names no set this reader can parse")
    _ceiling_case("…and does not claim that run published no notice, because it published one",
                  _fetch_unparseable("the platform set is now reported elsewhere"), None,
                  absent=f"1 DID carry that job and published no `{NOTICE_TITLE}` notice")

    # ── 🚨 THE CEILING IS READ OUT OF A LIST THE SELF-TEST ALSO WRITES INTO (#1826) ─────────────
    # `Resolve the released platform` runs `resolve-platform.py --self-test` and
    # `test-platform-resolution.py` in the SAME step as the real resolution, and both go through
    # `emit`, which prints `::notice title=Platform for this run::` — so their FIXTURE set ids
    # become check-run annotations on the very job this reader parses. Measured on three
    # consecutive green main runs (34800174441, 34798629153, 34798196752), each publishes:
    #
    #   3.0.0-ci.8539 — core 77451a10b (frozen by the repo VARIABLE …)   ← the verdict
    #   3.0.0-ci.8207 — core aaaaaaaaa (the newest sealed platform set)  ← a fixture
    #   3.0.0-ci.8207 — core aaaaaaaaa (the newest sealed platform set)  ← a fixture
    #
    # It happened to answer correctly only because the verdict sorted first, which the API does not
    # promise and which is NOT emission order (the fixtures are logged ~7 s earlier). A flip would
    # have put every pull request on `8207` — a set id this repository never resolved.
    #
    # The rule is therefore NOT "pick the right one": two different sets under the production title
    # means the run cannot be read, so it is SKIPPED and said. Guessing is what this was.
    _DECOY = {"title": NOTICE_TITLE, "message": "3.0.0-ci.8207 — core aaaaaaaaa (a self-test fixture)"}

    _ceiling_case("a FIXTURE set id before the verdict must NOT be taken (#1826)",
                  _fetch_main("3.0.0-ci.8539", before=[_DECOY]), None, "2 DIFFERENT sets")
    _ceiling_case("…nor after it — the reader must not depend on annotation order either",
                  _fetch_main("3.0.0-ci.8539", after=[_DECOY]), None, "2 DIFFERENT sets")
    _ceiling_case("…and the note names BOTH sets, so the poisoning is readable from the log",
                  _fetch_main("3.0.0-ci.8539", before=[_DECOY]), None, "8207")
    _ceiling_case("two annotations naming the SAME set are not ambiguous — still read",
                  _fetch_main("3.0.0-ci.8203",
                              before=[{"title": NOTICE_TITLE,
                                       "message": f"3.0.0-ci.8203 — core {B[:9]} (a retry)"}]),
                  8203, "8203")
    _ceiling_case("an annotation under a DIFFERENT title is ignored, not counted as disagreement",
                  _fetch_main("3.0.0-ci.8203",
                              before=[{"title": "Platform for this SELF-TEST",
                                       "message": "3.0.0-ci.8207 — core aaaaaaaaa (a fixture)"}]),
                  8203, "8203")

    # ── 🚨 EVERY FULL MAIN RUN VOUCHES, NOT `push` ALONE ───────────────────────────────────────
    # The reader used to ask the API for `event=push`, so the ceiling was only as fresh as the last
    # MERGE. A repository whose main is quiet still runs the daily poll, which resolves the newest
    # sealed set and rebuilds everything against it — passing evidence that was thrown away. The
    # last case is the load-bearing one: it fails if the QUERY ever pins an event again, which the
    # reader's own filter would otherwise hide.
    def _fetch_main_events(*events: str, seen: list[str] | None = None) -> Fetch:
        core = _fetch_for(two, sealed_two)

        def fetch(path: str) -> dict:
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                if seen is not None:
                    seen.append(path)
                # Paging-aware, so a case can put the vouching run beyond the first slice and the
                # reader has to keep reading rather than give up on what one page happened to hold.
                size = int(re.search(r"per_page=(\d+)", path).group(1)) if "per_page=" in path else 100
                number = int(re.search(r"[?&]page=(\d+)", path).group(1)) if "page=" in path else 1
                window = list(enumerate(events))[(number - 1) * size: number * size]
                return {"workflow_runs": [
                    {"id": 900 + index, "created_at": "2026-09-16T08:00:00Z", "event": event}
                    for index, event in window]}
            if "/jobs" in path:
                return {"total_count": 1, "jobs": [{"id": 777, "name": PLATFORM_REF_JOB}]}
            if "/check-runs/777/annotations" in path:
                return {"annotations": [{"title": NOTICE_TITLE,
                                         "message": f"3.0.0-ci.8203 — core {B[:9]}"}]}
            raise AssertionError(path)
        return fetch

    _ceiling_case("the daily poll vouches — a schedule run on main is a FULL run",
                  _fetch_main_events("schedule"), 8203, "8203")
    _ceiling_case("…so does the release dispatch, which fires minutes after a seal",
                  _fetch_main_events("repository_dispatch"), 8203, "8203")
    _ceiling_case("…and a manual dispatch, which narrows nothing either",
                  _fetch_main_events("workflow_dispatch"), 8203, "8203")
    _ceiling_case("a pull-request run never vouches, however it came to be listed on main",
                  _fetch_main_events("pull_request"), None, "no successful run")
    # 🚨 THE UNDER-READ. Non-vouching runs on the page must not consume the examined budget. With a
    # page pinned to the limit and the filter applied after, twenty `workflow_run` rows ahead of the
    # real evidence meant the reader saw NONE of it and reported "main has published no passing run
    # to follow" — a RED on every satellite pull request, describing the page's composition rather
    # than main's state. Both arms matter: the ceiling resolves, and it resolves to the RIGHT set.
    _ceiling_case("non-vouching runs ahead of the evidence do not starve the read",
                  _fetch_main_events(*(["workflow_run"] * 20), "push"), 8203, "8203")
    _ceiling_case("…and a listing that is ALL non-vouching still refuses, naming the events",
                  _fetch_main_events(*(["workflow_run"] * 5)), None, "no successful run")

    # 🚨 …AND THE READ MUST ACTUALLY KEEP READING (#4783). The case above holds 21 rows, which fit
    # inside one `MAIN_PAGE_SIZE` slice — so it pins *filter-after-read* and says nothing about the
    # page loop. The only case that DID page exercised the refusal path (budget exhausted). A
    # regression that broke "keep reading until enough vouch" while leaving the single-page path
    # intact would therefore have been caught by nothing.
    #
    # Both cases ASSERT THE PAGE PARAMETER as well as the number, so neither can pass on a widened
    # `MAIN_PAGE_SIZE` — which would put the evidence back on page 1 and make the assertion about
    # the ceiling vacuous while reading exactly as little as before.
    _page_2: list[str] = []
    _ceiling_case("the evidence on page 2 is found — the read does not stop at page 1",
                  _fetch_main_events(*(["workflow_run"] * (MAIN_PAGE_SIZE + 10)), "push",
                                     seen=_page_2), 8203, "8203")
    total += 1
    if not any("&page=2" in path for path in _page_2):
        failures.append("the ceiling read resolved without ever REQUESTING page 2 — the evidence "
                        f"was placed beyond MAIN_PAGE_SIZE ({MAIN_PAGE_SIZE}) on purpose, so this "
                        "case would otherwise prove nothing about the page loop")

    _last_page: list[str] = []
    _ceiling_case("…and evidence on the LAST page inside the budget still resolves",
                  _fetch_main_events(
                      *(["workflow_run"] * (MAIN_PAGE_SIZE * (MAIN_PAGES_EXAMINED - 1) + 10)),
                      "push", seen=_last_page), 8203, "8203")
    total += 1
    if not any(f"&page={MAIN_PAGES_EXAMINED}" in path for path in _last_page):
        failures.append(f"the ceiling read resolved without requesting page {MAIN_PAGES_EXAMINED}, "
                        "the last one inside the budget — an off-by-one there would silently stop "
                        "one page early and report that main had passed nothing")

    # 🚨 A BOUNDED read that stopped early must not read as "main passed nothing" (Copilot on
    # #4773). Page budget exhausted with the listing still going is a DIFFERENT fact from an
    # exhausted listing, and only the second is evidence about main.
    _ceiling_case("a read that ran out of pages says so, rather than claiming main passed nothing",
                  _fetch_main_events(*(["workflow_run"] * 400)), None, "was NOT exhausted")
    _ceiling_case("…while a listing that genuinely ends still refuses on main's own terms",
                  _fetch_main_events(*(["workflow_run"] * 5)), None, "no successful run")

    # 🚨 …AND A PAGE THAT DID NOT ANSWER IS THE SAME KIND OF FACT (this change, over the review on
    # MeshWeaver.SocialMedia#186). The two failures are not one: page 1 failing means NOTHING was
    # read, so the refusal names the LISTING. A LATER page failing means the read stopped early with
    # rows in hand — indistinguishable, from the outside, from the page budget running out, and it
    # must reach the same "not exhausted" sentence rather than a claim about main.
    def _fetch_pages_then_error(fails_at: int, events: tuple[str, ...]) -> Fetch:
        core = _fetch_for(two, sealed_two)

        def fetch(path: str):
            if f"/repos/{SATELLITE}/" not in path:
                return core(path)
            if "/actions/workflows/" in path:
                page = int(path.rsplit("page=", 1)[1]) if "page=" in path else 1
                if page >= fails_at:
                    raise ResolutionError("HTTP 503 (GitHub server error) after 4 attempts")
                return {"total_count": 10_000, "workflow_runs": [
                    {"id": 900 + i, "created_at": "2026-09-14T08:00:00Z",
                     "event": events[i % len(events)]}
                    for i in range(MAIN_PAGE_SIZE)]}
            raise AssertionError(path)
        return fetch

    _ceiling_case("page 1 failing is a refusal naming the LISTING — nothing about main was read",
                  _fetch_pages_then_error(1, ("workflow_run",)), None, "run LISTING")
    _ceiling_case("a LATER page failing is a read that stopped early, not a verdict on main",
                  _fetch_pages_then_error(2, ("workflow_run",)), None, "the read stopped there")
    _ceiling_case("…and it does NOT claim the listing itself could not be read, because page 1 did",
                  _fetch_pages_then_error(2, ("workflow_run",)), None,
                  absent="the run LISTING itself did not answer")

    _seen_paths: list[str] = []
    _ceiling_case("…and a push still vouches, listed beside a poll",
                  _fetch_main_events("schedule", "push", seen=_seen_paths), 8203, "8203")
    total += 1
    if any("event=" in path for path in _seen_paths):
        failures.append("the ceiling query pins an `event=` again — the reader's filter would hide "
                        "that, and every poll and dispatch run would vanish from the listing")

    # ── 🚨 THE FLOOR: A SET OLDER THAN ONE THIS TREE HAS ALREADY ADOPTED (#1826) ────────────────
    # The resolver had a CEILING (the newest set main passed) and a FREEZE, and nothing that stops
    # it resolving BACKWARDS past an adoption. Measured: `src/Memex.LocalMesh` adopted core's
    # `OperationSentinel` and merged green against a frozen `3.0.0-ci.8506`; the freeze was lifted,
    # the resolver fell to its ceiling `3.0.0-ci.8492` — 50 newer sets passed over — and every open
    # pull request went red on `CS0103: The name 'OperationSentinel' does not exist`, a fault no
    # author's diff could reach (Plugins#1821).
    #
    # The floor is a property of the SOURCE, not a preference about which set to take, so it binds
    # EVERY path — including a freeze. A freeze may choose among sets that can compile this tree;
    # it cannot make an older set carry a symbol that set does not have. That is why `floor_refusal`
    # takes only the resolved set, and `main` calls it after the choice however the choice was made.
    def _floor_case(name: str, floor: tuple[int | None, str], set_name: str, number: int,
                    expect_refusal: bool, says: str = "") -> None:
        nonlocal total
        total += 1
        got = floor_refusal(floor, set_name, number)
        if (got is not None) != expect_refusal:
            failures.append(f"{name}: refusal={got!r}, expected refusal={expect_refusal}")
        elif says and (got is None or says not in got):
            failures.append(f"{name}: refusal does not say {says!r} — {got!r}")

    _WHY = "src/Memex.LocalMesh calls OperationSentinel.Classify (#1767)"
    _floor_case("a set BELOW the declared floor is refused", (8506, _WHY),
                "3.0.0-ci.8492", 8492, True, "8506")
    _floor_case("…and the refusal names the set it refused", (8506, _WHY),
                "3.0.0-ci.8492", 8492, True, "3.0.0-ci.8492")
    _floor_case("…and WHY the tree needs it, so the reader is not left guessing", (8506, _WHY),
                "3.0.0-ci.8492", 8492, True, "OperationSentinel")
    _floor_case("…and says a freeze does not exempt it", (8506, _WHY),
                "3.0.0-ci.8492", 8492, True, "freeze")
    _floor_case("a set AT the floor is fine", (8506, _WHY), "3.0.0-ci.8506", 8506, False)
    _floor_case("a set ABOVE the floor is fine", (8506, _WHY), "3.0.0-ci.8539", 8539, False)
    _floor_case("no declared floor constrains nothing — every other repo's copy has no such file",
                (None, ""), "3.0.0-ci.1", 1, False)

    total += 1
    if read_floor_text(None) != (None, ""):
        failures.append("an ABSENT floor declaration must read as no floor, not as an error")
    total += 1
    if read_floor_text('{"minimum": 8506, "because": "x"}') != (8506, "x"):
        failures.append("a declared floor must be read back — got "
                        + repr(read_floor_text('{"minimum": 8506, "because": "x"}')))
    # 🚨 A malformed floor must RAISE, never read as "no floor": a declaration the reader silently
    # ignores is a guard that passes having checked nothing — the shape this repo keeps legislating
    # against, and the one that would make the floor decorative the first time someone fat-fingers it.
    for bad, label in (('{"because": "x"}', "no minimum"),
                       ('{"minimum": "soon", "because": "x"}', "a non-integer minimum"),
                       ('{"minimum": 8506}', "no reason"),
                       ("not json at all", "unparseable")):
        total += 1
        try:
            read_floor_text(bad)
        except ResolutionError:
            pass
        else:
            failures.append(f"a floor declaration with {label} must be REFUSED, not ignored")
    # The annotations endpoint answers a BARE ARRAY in the real API; a reader that only handled
    # the object form would read every main run as "named no set" and refuse every pull request.
    total += 1
    bare = _fetch_main("3.0.0-ci.8203")

    def _bare_array(path: str):
        rows = bare(path)
        return rows["annotations"] if "/annotations" in path else rows

    try:
        got = main_passed_ceiling(_bare_array, SATELLITE, log=logs.append).number
    except Exception as error:                       # noqa: BLE001 — a crash here IS the failure
        got, error_text = None, f" ({type(error).__name__}: {error})"
    else:
        error_text = ""
    if got != 8203:
        failures.append("annotations as a bare array must read the same — got "
                        f"{got}{error_text}")

    # ── THE OPTIONAL PUBLICATION-SOURCE VERIFICATION (#4171) ────────────────────────────────
    # The set's sha and release read from the platform bake's OWN final receipt rather than from
    # the run's head sha. Three properties carry it, and the FIRST is the one that decides whether
    # this may live in the canonical at all: **no caller that does not ask reads a job log.**
    RECEIPT_SHA = "e" * 40

    def _receipt(sha: str = RECEIPT_SHA, release: str = "3.0.0-ci.8207", **over) -> str:
        fields = {"source": "meshweaver-content", "source-sha": sha, "release": release,
                  "arch": "linux-x64", "identity": "net11.0-abc", "bundles": "3",
                  "targets-published": "3", "targets-converged": "0", "release-markers": "1"}
        fields.update(over)
        body = " ".join(f"{k}={v}" for k, v in fields.items())
        return f"2026-09-13T00:00:00.0Z bake published: {body}\n"

    def _fetch_with_logs(logs: dict[int, str], runs=None, jobs=None) -> Fetch:
        base = _fetch_for(runs or two, jobs or sealed_two)

        def fetch(path: str):
            if path.endswith("/logs"):
                job_id = int(path.rsplit("/", 2)[1])
                if job_id not in logs:
                    raise ProvenanceUnavailable(f"job log {path} is unavailable (HTTP 410)")
                return logs[job_id]
            return base(path)
        return fetch

    # `_jobs()` gives the bake job no id, so give one per run: the id the receipt is keyed on.
    def _jobs_with_bake_id(bake_id: int, **kw) -> list[dict]:
        rows = _jobs(**kw)
        for row in rows:
            if str(row["name"]).startswith(REQUIRED_JOBS[2][1]):
                row["id"] = bake_id
        return rows

    id_8207, id_8203 = 70001, 70002
    with_ids = {1000 + 8207: _jobs_with_bake_id(id_8207), 1000 + 8203: _jobs_with_bake_id(id_8203)}

    # 🚨 THE CONTROL THAT LICENSES THE OPTION. A fetch that EXPLODES on any log path: the default
    # path must never touch one, so this case fails loudly (not silently) the moment the read stops
    # being gated on the flag. It is the credential argument made executable — nothing is read on
    # behalf of a caller who did not ask.
    def _no_logs_allowed(path: str):
        if path.endswith("/logs"):
            # A plain ResolutionError, deliberately NOT a ProvenanceUnavailable: the latter is
            # CAUGHT by `choose` and turned into "passed over", so the breach would be reported as
            # an ordinary skip instead of failing this case by name.
            raise ResolutionError("a caller that did not pass --verify-source read a job LOG")
        return _fetch_for(two, with_ids)(path)

    case("DEFAULT (no --verify-source): head sha, and NO job log is fetched at all", True,
         lambda: choose(_no_logs_allowed, _registry(full), tester, portal, log=logs.append),
         lambda c: c.sha == A and c.set_name == "3.0.0-ci.8207"
         and "source verified" not in c.source)

    verified = _fetch_with_logs({id_8207: _receipt(), id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                jobs=with_ids)
    case("…WITH it: the sha and release come from the bake's own receipt, not from head_sha", True,
         lambda: choose(verified, _registry(full), tester, portal, log=logs.append,
                        verify_source=True),
         lambda c: c.sha == RECEIPT_SHA and c.sha != A and c.set_name == "3.0.0-ci.8207"
         and "source verified" in c.source)

    # A set that cannot attribute itself is PASSED OVER — never taken unattributed, and never fatal
    # on its own: the resolution continues at an older VERIFIED set, with the reason recorded.
    case("a set whose receipt is missing is passed over for an older VERIFIED one, and said", True,
         lambda: choose(_fetch_with_logs({id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                         jobs=with_ids),
                        _registry(full), tester, portal, log=logs.append, verify_source=True),
         lambda c: c.set_name == "3.0.0-ci.8203"
         and any("#8207" in s and "source/release unverified" in s for s in logs))
    case("…and an INCONSISTENT receipt is passed over the same way", True,
         lambda: choose(_fetch_with_logs({id_8207: _receipt(sha="not-a-sha"),
                                          id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                         jobs=with_ids),
                        _registry(full), tester, portal, log=logs.append, verify_source=True),
         lambda c: c.set_name == "3.0.0-ci.8203")
    case("…and a DUPLICATED receipt is refused rather than one of them picked", False,
         lambda: choose(_fetch_with_logs({id_8207: _receipt() + _receipt(),
                                          id_8203: _receipt() + _receipt()}, jobs=with_ids),
                        _registry(full), tester, portal, log=logs.append, verify_source=True),
         lambda message: "no sealed platform set" in message)

    # 🚨 #4247 — "EVERY TARGET ALREADY HELD IT" IS A REACHED PUBLICATION, NOT A FAILED ONE. A bake
    # whose targets were already sealed on this content publishes nothing and is nonetheless the
    # publication: main-cd #8457 and #8459 (both cdb2878bb) each logged "holds a COMPLETE
    # publication of THIS content … already published; skipping" twice, wrote their two release
    # markers, and were passed over here as unattributable. The three rows below are the whole
    # distinction — reached-because-already, reached-nothing, and the pre-#4247 receipt that does
    # not carry the field at all.
    already = _receipt(**{"targets-published": "0", "targets-converged": "0", "targets-already": "2"})
    case("a receipt whose targets ALREADY held this publication is VERIFIED, not passed over", True,
         lambda: choose(_fetch_with_logs({id_8207: already,
                                          id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                         jobs=with_ids),
                        _registry(full), tester, portal, log=logs.append, verify_source=True),
         lambda c: c.set_name == "3.0.0-ci.8207" and c.sha == RECEIPT_SHA and "source verified" in c.source)
    nothing = _receipt(**{"targets-published": "0", "targets-converged": "0", "targets-already": "0"})
    case("…while a receipt that reached NOTHING is still passed over", True,
         lambda: choose(_fetch_with_logs({id_8207: nothing,
                                          id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                         jobs=with_ids),
                        _registry(full), tester, portal, log=logs.append, verify_source=True),
         lambda c: c.set_name == "3.0.0-ci.8203")
    case("…and a receipt written before the field existed reads exactly as it did", True,
         lambda: choose(_fetch_with_logs({id_8207: _receipt(), id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                         jobs=with_ids),
                        _registry(full), tester, portal, log=logs.append, verify_source=True),
         lambda c: c.set_name == "3.0.0-ci.8207" and "source verified" in c.source)
    # The DEFAULT is load-bearing, so it is asserted rather than assumed: a pre-#4247 receipt that
    # reached nothing carries no `targets-already` at all, and must still be passed over. Absent has
    # to read as ZERO — any other default would turn every old receipt into a verified one.
    old_and_empty = _receipt(**{"targets-published": "0", "targets-converged": "0"})
    assert "targets-already" not in old_and_empty
    case("…and a PRE-#4247 receipt that reached nothing is still passed over (absent reads as zero)", True,
         lambda: choose(_fetch_with_logs({id_8207: old_and_empty,
                                          id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                         jobs=with_ids),
                        _registry(full), tester, portal, log=logs.append, verify_source=True),
         lambda c: c.set_name == "3.0.0-ci.8203")

    # 🚨 #4242 — AN ABSENT RECEIPT IS NOT A DISAGREEMENT, and telling them apart is the whole
    # value of the sentence. A run with no successful platform bake used to answer "successful
    # platform bakes disagree on source/release (found 0 distinct receipts)" — an ABSENCE in the
    # vocabulary of a DISAGREEMENT — and on 2026-09-13 that was read off eleven ordinary
    # non-publishing main-cd runs and reported as a fleet-wide bake defect that measurement then
    # found no trace of (8505–8531: 20 of 27 unsealed, all 7 sealed runs attributable, 0 disagreeing).
    total += 1
    try:
        publication_source(lambda _p: "", _jobs(bake="skipped"), 8207, {})
        failures.append("a run with no successful platform bake must raise")
    except ProvenanceUnavailable as error:
        # It may SAY "not a disagreement" — what it must not do is ASSERT one.
        if "published nothing" not in str(error) or "DISAGREE" in str(error):
            failures.append(f"an ABSENT receipt must not be reported as a disagreement: {error}")
    total += 1
    # 🚨 `two` at module scope in this function is the RUN LIST. Naming a local after it shadowed
    # it for every later case and made `choose` iterate an int — caught by the suite immediately,
    # which is the point of running it after every edit.
    disagreeing = {70011: _receipt("a" * 40, "3.0.0-ci.8207"),
                   70012: _receipt("b" * 40, "3.0.0-ci.8207")}
    two_jobs = _jobs()
    bake_rows = [j for j in two_jobs if str(j["name"]).startswith(REQUIRED_JOBS[2][1])]
    bake_rows[0]["id"] = 70011
    # Two legs of ONE run naming different sources IS the disagreement, and it must say both.
    two_jobs.append({**bake_rows[0], "id": 70012,
                     "name": REQUIRED_JOBS[2][1] + " (linux-arm64)"})
    try:
        publication_source(lambda path: disagreeing[int(path.rsplit("/", 2)[1])], two_jobs, 8207, {})
        failures.append("two legs naming different sources must raise")
    except ProvenanceUnavailable as error:
        if "DISAGREE" not in str(error) or "aaaaaaaaa" not in str(error):
            failures.append(f"a real disagreement must name the receipts it found: {error}")

    # 🚨 #4242 — THE SCAN REACHES RUNS THE FREEZE DOES NOT NAME, and every "a freeze is an
    # instruction" escalation has to be asked about the run the freeze NAMES. Measured against live
    # core CD 2026-09-13: `--freeze 7ee11bc7… --verify-source` aborted with *"the freeze names
    # main-cd #8530 (core e0e4aeff3), which is not a sealed set"* — false; 7ee11bc7 is the head of
    # #8506, and #8530 was merely the newest run in the scan. It made --verify-source unusable
    # during an incident freeze, which is exactly when resolution has to keep working.
    #
    # The fixture is that shape: the frozen run is OLDER than the newest, and the runs ahead of it
    # in the scan are unsealed and unattributable. On the pre-#4242 code the first of them aborts.
    frozen_sha = "f" * 40
    scan = [_run(8530, C), _run(8520, A), _run(8506, frozen_sha)]
    id_8506 = 70006
    scan_jobs = {
        1000 + 8530: _jobs(bake="in progress"),                      # unsealed, and NEWEST
        1000 + 8520: _jobs_with_bake_id(70005),                      # sealed, receipt below
        1000 + 8506: _jobs_with_bake_id(id_8506),                    # sealed, the frozen one
    }
    scan_full = dict(full)
    scan_full[("mw-plugin-test", "3.0.0-ci.8506")] = D1
    scan_full[("memex-portal-ai", "3.0.0-ci.8506")] = D2
    scan_logs = {
        70005: _receipt("d" * 40, "3.0.0-ci.8520"),
        id_8506: _receipt(frozen_sha, "3.0.0-ci.8506"),
    }

    case("a sha freeze naming an OLDER sealed run resolves past the unsealed runs ahead of it", True,
         lambda: choose(_fetch_with_logs(scan_logs, runs=scan, jobs=scan_jobs),
                        _registry(scan_full), tester, portal, freeze=frozen_sha,
                        log=logs.append, verify_source=True),
         lambda c: c.sha == frozen_sha and c.set_name == "3.0.0-ci.8506")
    # …and the escalation it replaced is still there for the run the freeze DOES name: an
    # unsealed frozen run is RED, and the message names THAT run.
    case("…while a sha freeze naming an UNSEALED run is still RED, naming that run", False,
         lambda: choose(_fetch_with_logs(scan_logs, runs=scan, jobs={
                            **scan_jobs, 1000 + 8506: _jobs(bake="failure")}),
                        _registry(scan_full), tester, portal, freeze=frozen_sha,
                        log=logs.append, verify_source=True),
         lambda message: "not a sealed set" in message and "#8506" in message
                         and "#8530" not in message)

    # Under a FREEZE the same condition is fatal: a freeze names one set and may not substitute.
    case("an unverifiable set under a freeze is RED, never substituted", False,
         lambda: choose(_fetch_with_logs({id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
                                         jobs=with_ids),
                        _registry(full), tester, portal, freeze="3.0.0-ci.8207",
                        log=logs.append, verify_source=True),
         lambda message: "unverified" in message and "Refusing to substitute" in message)
    # 🚨 A NAMED SET WHOSE BAKE WAS SUPERSEDED IS THAT SET. The real receipt of core CD #16609's bake
    # (job 158205256058): the build hosts' channel named 4.0.16609, #16610 had sealed first, and
    # every MeshWeaver.Plugins run was refused at "Resolve the released platform".
    overtaken_sha, newer_sha = "151aa54ba08016324ce28db02bdca308a475b6ef", "a044331d822ff7be21e809aa25e0d43e66c24815"
    overtaken_log = ("2026-12-23T01:37:17Z bake published: identity=c004e001 arch=linux-x64 "
                     f"source=meshweaver-content source-sha={overtaken_sha} bundles=1 surface=true "
                     "targets-published=0 targets-converged=0 targets-already=0 targets-superseded=2 "
                     "release=4.0.16609 release-markers=2 release-surfaces=2\n")
    overtaken_runs = [_run(16610, newer_sha), _run(16609, B), _run(16606, A)]
    overtaken_jobs = {1000 + 16610: _jobs_with_bake_id(80010), 1000 + 16609: _jobs_with_bake_id(80009),
                      1000 + 16606: _jobs_with_bake_id(80006)}
    overtaken_logs = {80010: _receipt(newer_sha, "4.0.16610"), 80009: overtaken_log,
                      80006: _receipt(A, "4.0.16606")}
    overtaken_images = {(image, f"4.0.{n}"): digest for n in (16610, 16609, 16606)
                        for image, digest in (("mw-plugin-test", D1), ("memex-portal-ai", D2))}

    def overtaken(freeze=None, runs=None, text=None, images=None):
        logs.clear()
        base = _fetch_with_logs({**overtaken_logs, **({80009: text} if text else {})},
                                runs=runs or overtaken_runs, jobs=overtaken_jobs)
        built = {16610: newer_sha, 16609: overtaken_sha, 16606: A}

        def fetch(path: str):   # each run also carries its promotion record
            if "/artifacts?name=promotion-record" in path:
                number = int(path.split("/runs/")[1].split("/")[0]) - 1000
                return {"total_count": 1, "artifacts": [
                    {"id": number, "name": "promotion-record", "expired": False}]}
            if path.endswith("/zip"):
                number = int(path.rsplit("/", 2)[1])
                core, release, buffer = built[number], f"4.0.{number}", io.BytesIO()
                with zipfile.ZipFile(buffer, "w") as zipped:
                    zipped.writestr("promotion-record.json", json.dumps({
                        "run_number": number, "core_sha": core, "plugins_sha": C, "short": core[:7],
                        "plugins_short": C[:7], "key": f"pair-{core[:7]}-p{C[:7]}",
                        "v_portal": release, "v_plugin": release, "v_migration": release}))
                return buffer.getvalue()
            return base(path)
        return choose(fetch, _registry(overtaken_images if images is None else images), tester, portal,
                      freeze=freeze, log=logs.append, verify_source=True)

    case("a channel naming a set whose bake was superseded gets THAT set, and the log says so", True,
         lambda: overtaken("4.0.16609"),
         lambda c: c.set_name == "4.0.16609" and c.sha == overtaken_sha
                   and any("::notice title=The named set's bake was superseded" in line for line in logs))
    case("…by the commit it was built from too, past the newer run", True,
         lambda: overtaken(overtaken_sha), lambda c: c.set_name == "4.0.16609")
    case("…never by the run's HEAD, which is not what it built", False,
         lambda: overtaken(B), lambda message: "matched no" in message)
    case("the newest-set scan still passes a superseded run over, and says so", True,
         lambda: overtaken(runs=overtaken_runs[1:]),
         lambda c: c.set_name == "4.0.16606" and any("skip" in line and "superseded" in line for line in logs))
    case("a named set whose receipt reached nothing and was NOT superseded stays RED", False,
         lambda: overtaken("4.0.16609", text=overtaken_log.replace("targets-superseded=2", "targets-superseded=0")),
         lambda message: "unverified" in message and "Refusing to substitute" in message)
    case("a superseded receipt naming ANOTHER release stays RED", False,
         lambda: overtaken("4.0.16609", text=overtaken_log.replace("release=4.0.16609", "release=4.0.16606")),
         lambda message: "Refusing a different or unverifiable release version" in message)
    case("a superseded named set whose images are gone stays RED", False,
         lambda: overtaken("4.0.16609", images={}), lambda message: "Refusing to substitute" in message)
    # …and a freeze BY SHA is matched against the receipt's sha, which is the whole point: the
    # run's head sha is a different value and would match nothing.
    case("a freeze by sha matches the RECEIPT's sha, not the run's head sha", True,
         lambda: choose(verified, _registry(full), tester, portal, freeze=RECEIPT_SHA,
                        log=logs.append, verify_source=True),
         lambda c: c.sha == RECEIPT_SHA)

    # 🚨 #4780 — …AND IT MUST BE THE RECEIPT'S SHA *BEFORE* THE DECISIONS THE FREEZE GOVERNS, not
    # only after them. `freeze_names_this_run` was computed from `head_sha` alone, so a frozen run
    # whose receipt names the frozen sha while its head does not was judged NOT frozen — by the
    # definition of the very option that was passed. The case above does not reach it: that run is
    # fully sealed, so nothing consults `freeze_names_this_run` before the attribution happens.
    #
    # The one that did was the bounded `plugins_pending` exception, retired with the core Plugins
    # seal it read (MeshWeaver#6615). The fixture stays as the regression for both: #8207's trio is
    # sealed, the retired seal job is still running, its receipt names the frozen sha and its head
    # (A) does not — and #8203 is a fully sealed re-bake of the SAME source at an older release. The
    # freeze must resolve to #8207, and nothing about a Plugins seal may be spoken any more.
    pending_plugins_jobs = {1000 + 8207: _jobs_with_bake_id(id_8207, plugins="in progress"),
                            1000 + 8203: _jobs_with_bake_id(id_8203)}
    frozen_pending = _fetch_with_logs(
        {id_8207: _receipt(), id_8203: _receipt(RECEIPT_SHA, "3.0.0-ci.8203")},
        jobs=pending_plugins_jobs)
    case("a sha freeze the RECEIPT names is honoured whatever the retired plugins seal job says", True,
         lambda: choose(frozen_pending, _registry(full), tester, portal, freeze=RECEIPT_SHA,
                        log=logs.append, verify_source=True),
         lambda c: c.sha == RECEIPT_SHA and c.set_name == "3.0.0-ci.8207")
    total += 1
    if any("still sealing its plugins" in line for line in logs):
        failures.append("#6615: a warning about the frozen set's Plugins seal was spoken — this "
                        "script no longer reads any Plugins seal, so it has nothing to say about one")

    # 🚨 …AND A RECEIPT THAT EXISTS IS THE ANSWER, so `head_sha` is not a second chance (Copilot's
    # review of #4920). Accepting either resurrects #4242 from the other side: a run whose HEAD
    # matches the freeze while its receipt names a different source — an ordinary re-bake — is judged
    # the frozen run, and if it is UNSEALED the escalation aborts the whole scan before the run whose
    # receipt actually matches is reached.
    #
    # Fixture: #8530 is the newest, its head IS the frozen sha, it has a successful platform bake (so
    # a receipt exists) naming a DIFFERENT source, and its promote leg failed — unsealed. #8506 is
    # fully sealed and its receipt names the frozen sha. The freeze must resolve to #8506.
    head_only = "f" * 40
    decoy = [_run(8530, head_only), _run(8506, C)]
    id_decoy, id_real = 70011, 70012
    decoy_jobs = {
        1000 + 8530: _jobs_with_bake_id(id_decoy, promote="failure"),   # unsealed, receipt exists
        1000 + 8506: _jobs_with_bake_id(id_real),                       # sealed, the frozen one
    }
    decoy_logs = {
        id_decoy: _receipt("d" * 40, "3.0.0-ci.8530"),   # a re-bake: head != what it published
        id_real: _receipt(head_only, "3.0.0-ci.8506"),   # the run the freeze actually names
    }
    decoy_full = dict(full)
    decoy_full[("mw-plugin-test", "3.0.0-ci.8506")] = D1
    decoy_full[("memex-portal-ai", "3.0.0-ci.8506")] = D2
    case("a run whose HEAD matches the freeze but whose RECEIPT does not must not abort the scan", True,
         lambda: choose(_fetch_with_logs(decoy_logs, runs=decoy, jobs=decoy_jobs),
                        _registry(decoy_full), tester, portal, freeze=head_only,
                        log=logs.append, verify_source=True),
         lambda c: c.sha == head_only and c.set_name == "3.0.0-ci.8506")
    total += 1
    if MAX_LOG_BYTES <= 0 or FINAL_BAKE_RECEIPT.search(_receipt()) is None:
        failures.append("the receipt pattern must match the line publish-bake-bundles.sh writes")

    if failures:
        print(f"✗ resolve-platform self-test: {len(failures)} failure(s)")
        for failure in failures:
            print(f"  - {failure}")
        return 1
    print(f"✓ resolve-platform self-test: {total} cases — the newest platform-sealed set is chosen "
          "regardless of its run conclusion, the retired core Plugins seal job decides nothing and "
          "no plugins-* output is written (#6615), "
          "an unsealed or purged newer set is passed over and SAID, a sealing set is waited for on "
          "request, a freeze never substitutes, a re-run takes a newer set and keeps its baseline "
          "otherwise, the OPTIONAL main ceiling counts EVERY full main run and not `push` "
          "alone, keeps READING until enough runs vouch (proved on page 2 and on the last "
          "page inside the budget, by the page it requested), changes nothing unless asked for and refuses "
          "rather than falling back when main has passed nothing — naming what it read and leading "
          "with the remedy the evidence points at, never at `main` when the LISTING is what failed, "
          "the OPTIONAL source verification "
          "reads no job log unless asked for and passes over a set it cannot attribute, and a sha "
          "freeze is tested against the RECEIPT before the decisions the freeze governs, a main run "
          "whose annotations name two DIFFERENT sets is SKIPPED rather than guessed at, a set below "
          "this repository's declared FLOOR is refused on every path including under a freeze, a transient "
          "GitHub 5xx is retried (bounded) and named as a server error, a run "
          "listing whose page 1 is provably STALE (its newest run over 12 h old, or older than the "
          "set main has passed) is refused rather than resolved from — after a bounded RE-READ, "
          "which it proves line by line, where the staleness is the PROVABLE kind (the ceiling or "
          "recent-run witness), while age-only staleness stays non-retried and an unreadable recent "
          "probe fails closed, and freezes remain exempt, and whose refusal keeps the "
          "#4433 sentence verbatim, a `status=success` main listing that an UNFILTERED read PROVES stale (a newer completed-success vouching main run it lacks) is re-read and then refused under the same #4433 prefix — while a red main, an in-progress or pull-request run, or an unreadable probe proves nothing and keeps the page as served, and every dead end is RED "
          "naming why.")
    return 0


# ───────────────────────────────── main ───────────────────────────────────────────────────

def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0],
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--verify-receipt", default="", metavar="LOG",
                        help="check the ONE final publication receipt in LOG under the rule every "
                             "consumer applies (the platform bake's self-check), then exit")
    parser.add_argument("--run-number", type=int, default=None, metavar="N",
                        help="with --verify-receipt: the core CD run that wrote the receipt")
    parser.add_argument("--no-registry", action="store_true",
                        help="resolve the core commit and set name only (no ACR credential)")
    parser.add_argument("--wait-for-seal", type=float, default=0.0, metavar="SECONDS",
                        help="on a release trigger: wait this long for a set that is still sealing")
    parser.add_argument("--freeze", default="",
                        help="a core sha or X.Y.Z[-prerelease]-ci.N to select instead of the newest sealed set "
                             "(incident use; the workflow passes vars.MW_PLATFORM_REF)")
    parser.add_argument("--tester-image", default=DEFAULT_TESTER_IMAGE,
                        help="registry/repository of the tester image (tag ignored)")
    parser.add_argument("--portal-image", default=DEFAULT_PORTAL_IMAGE)
    parser.add_argument("--migration-image", default="",
                        help="optional migration image; require its digest in the same sealed set")
    parser.add_argument("--passed-on-main", default="", metavar="OWNER/REPO",
                        help="OPTIONAL: restrict the choice to a sealed set this repo's own `main` "
                             "has already passed on (pull-request and merge-group runs). A set that "
                             "regresses this repo then reds main alone, not every open PR. Omit it "
                             "and the resolution is unchanged.")
    parser.add_argument("--passed-ceiling", default="", metavar="N",
                        help="OPTIONAL: the ceiling a `platform-ref` job already established (its "
                             "`ceiling` output) — a re-resolving job on a pull request passes it "
                             "instead of re-reading main's runs (no extra API cost).")
    parser.add_argument("--armed", action="store_true",
                        help="OPTIONAL: resolve the fleet's TARGET SET — the newest sealed set that is "
                             "also ARMED (its portal carries the version tag main-cd `arm` writes). "
                             "Needs the registry. The default, without it, is the newest sealed set: "
                             "the CANDIDATE CI tests so that it can be armed "
                             "(Doc/Architecture/OnePromotionGate → The target set).")
    parser.add_argument("--verify-source", action="store_true",
                        help="OPTIONAL: take the chosen set's core commit and release from the "
                             "platform bake's OWN final publication receipt instead of the run's "
                             "head sha. Reads that one job's log (the only text this script ever "
                             "fetches, and only with this flag). A set whose receipt is missing, "
                             "duplicated, malformed or inconsistent is passed over, never taken "
                             "unattributed.")
    parser.add_argument("--from-build-hosts", default="", metavar="BUILD_API",
                        help="OPTIONAL, OFF by default (Doc/Architecture/DeployTestSwitchLatest, phase "
                             "P5; adopted by consumers only at P10): resolve the set the control "
                             "instance's `latest` build-server DEPLOYMENT names "
                             "(aliases.latest of <BUILD_API>/hosts; optional bearer in MW_BUILD_API_TOKEN) "
                             "instead of the newest sealed set. A missing or unreadable answer is RED "
                             "— never a fallback to the newest sealed set.")
    parser.add_argument("--packages-root", default="",
                        help="with --from-build-hosts: also resolve each package under this root "
                             "against its authored floor/cap (`minMeshVersion`/`maxMeshVersion`) and "
                             "write `partitions` ({set: [package, …]}).")
    parser.add_argument("--check-caps", action="store_true",
                        help="validate every package cap under --root (shape, cap ≥ floor, "
                             "companions, not stale, deployment retained) and exit; reads the build "
                             "API only when a cap is declared.")
    parser.add_argument("--line", default="", metavar="BRANCH",
                        help="the core delivery LINE whose sets this run may take (`main3` = v3, "
                             f"`main` = v4; .github/delivery-lines.json). Also read from {LINE_ENV}. "
                             "Not a declared line = RED. Omitted: --scripts-ref when it names a line, "
                             "else the declared default line, with a warning.")
    parser.add_argument("--scripts-ref", default="", metavar="REF",
                        help="the core ref this copy was fetched at (the lanes' `scripts-ref`). When "
                             "it IS a declared line branch it names the line; a sha or tag does not.")
    parser.add_argument("--passed-on-branch", default="", metavar="BRANCH",
                        help="with --passed-on-main: the caller's branch whose runs vouch. Default: "
                             "the served line's declared satelliteRef (`main3` for the v3 line).")
    parser.add_argument("--root", default=".", help="with --check-caps: the repository root")
    parser.add_argument("--build-api", default="",
                        help="with --check-caps: the build API base (vars.MW_BUILD_API)")
    arguments = parser.parse_args()

    if arguments.self_test:
        return self_test()

    if arguments.verify_receipt:
        if arguments.run_number is None:
            print("::error title=--verify-receipt needs --run-number::the receipt is checked against "
                  "the core CD run that wrote it")
            return 1
        return verify_receipt_main(arguments.verify_receipt, arguments.run_number)

    if arguments.check_caps:
        return check_caps_main(arguments.root, arguments.build_api,
                               os.environ.get(BUILD_API_TOKEN_ENV, ""))

    # 🚨 THE BUILD HOSTS' `latest`, read FIRST and outside the freshness path: in this mode an
    # unreadable answer is RED even where a baseline exists, so nothing downstream can turn it into
    # "keep what we had" or "take the newest sealed set" (DeployTestSwitchLatest §4).
    hosts_latest: str | None = None
    hosts_api: HttpBuildHosts | None = None
    hosts_bounds: list[PackageBounds] | None = None
    if arguments.packages_root and not arguments.from_build_hosts:
        print("::error title=--packages-root needs --from-build-hosts::the per-package resolution "
              "reads the build-server deployments; pass --from-build-hosts <build API> as well")
        return 1
    if arguments.from_build_hosts:
        if arguments.passed_on_main or arguments.passed_ceiling.strip():
            print("::error title=--from-build-hosts cannot be combined with the main ceiling::the "
                  "build hosts' `latest` names ONE tested deployment; --passed-on-main / "
                  "--passed-ceiling choose from the sealed-run listing. Pass one or the other.")
            return 1
        try:
            hosts_latest, hosts_api, hosts_bounds = resolve_build_hosts(
                arguments.from_build_hosts, os.environ.get(BUILD_API_TOKEN_ENV, ""),
                arguments.packages_root or None)
        except ResolutionError as error:
            print("::error title=The build hosts' latest deployment did not resolve::"
                  + str(error).replace("\n", "%0A"))
            return 1
        print(f"build hosts: `latest` names {hosts_latest}")
        if arguments.freeze:
            print(f"::notice title=Freeze wins over the build hosts::MW_PLATFORM_REF={arguments.freeze} "
                  f"is an incident instruction; `latest` ({hosts_latest}) is not taken this run"
                  + ("; the package partitions are derived from the FROZEN set" if hosts_bounds is not None else ""))

    # 🚨 THE LINE IS DECLARED, NEVER GUESSED SILENTLY (policy `major-lines-run-separately`). Every
    # listing below reads THIS line's CD runs; only a freeze may find its set on another line.
    try:
        line, line_how = served_line(arguments.line, dict(os.environ), arguments.scripts_ref)
    except ResolutionError as error:
        print(f"::error title=Unknown core delivery line::{error}")
        return 1
    print(f"core line: {line} — {line_how}")
    if line_how.startswith("NOT declared"):
        print(f"::warning title=Core line not declared::this run resolves sets of the default core "
              f"line `{line}` because no line was declared ({line_how}). A v3 dependent must pass "
              f"--line main3 (or set {LINE_ENV}=main3, or pass --scripts-ref main3), "
              "or it builds against the v4 line (policy `major-lines-run-separately`).")
    summary_path = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary_path:
        with open(summary_path, "a", encoding="utf-8") as handle:
            handle.write(f"core delivery line: `{line}` — {line_how}\n\n")

    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN") or ""
    if not token:
        print("::error title=No GitHub token::GH_TOKEN / GITHUB_TOKEN is unset — the released "
              "platform is read from core's public CD runs, and an unauthenticated read is rate "
              "limited into failure. Refusing to guess a platform.")
        return 1
    tester = arguments.tester_image.split("@", 1)[0]
    tester = tester.rsplit(":", 1)[0] if "/" in tester and ":" in tester.rsplit("/", 1)[1] else tester
    portal = arguments.portal_image.split("@", 1)[0]
    portal = portal.rsplit(":", 1)[0] if "/" in portal and ":" in portal.rsplit("/", 1)[1] else portal

    migration = arguments.migration_image.split("@", 1)[0]
    migration = (migration.rsplit(":", 1)[0]
                 if "/" in migration and ":" in migration.rsplit("/", 1)[1] else migration)

    resolve: Resolve | None = None
    if not arguments.no_registry:
        user = os.environ.get("ACR_USERNAME", "")
        password = os.environ.get("ACR_PASSWORD", "")
        if not user or not password:
            print("::error title=No registry credential::ACR_USERNAME / ACR_PASSWORD are unset, so "
                  "the released set's image digests cannot be resolved. Set them (repo secrets) "
                  "or pass --no-registry where only the core commit is needed.")
            return 1
        resolve = registry_resolver(user, password)

    fetch = github_fetch_with(token)
    # OPT-IN. Without either flag `ceiling` stays None and `choose` takes the path it always has.
    ceiling: int | None = None
    if arguments.passed_ceiling.strip():
        if not arguments.passed_ceiling.strip().isdigit():
            print(f"::error title=Bad --passed-ceiling::{arguments.passed_ceiling!r} is not a core CD run number")
            return 1
        ceiling = int(arguments.passed_ceiling)
        print(f"following main: ceiling core CD #{ceiling} (from the run's baseline)")
    elif arguments.passed_on_main:
        vouching = arguments.passed_on_branch.strip() or DELIVERY_LINES[line]
        print(f"following {arguments.passed_on_main} {vouching}: the dependent branch of core line {line}")
        followed = ceiling_for(fetch, arguments.passed_on_main, arguments.freeze or None,
                               branch=vouching)
        ceiling = followed.number
        for note in followed.notes:
            print(f"  {note}")
        if followed.refusal:
            # 🚨 The per-run notes stay in the LOG (printed just above) and OUT of the annotation.
            # Jamming them in put twelve identical skip lines between the reader and the remedy,
            # and the remedy that mattered came last (#4664). The plain copy is printed first so
            # the raw log carries a readable form whatever the annotation renderer does with %0A.
            print(followed.refusal)
            print("::error title=Which set this repo's main has passed could not be read::"
                  + followed.refusal.replace("\n", "%0A"))
            summary = os.environ.get("GITHUB_STEP_SUMMARY")
            if summary:
                with open(summary, "a", encoding="utf-8") as handle:
                    handle.write("### ❌ Which set this repo's `main` has passed could not be "
                                 f"read\n\n```\n{followed.refusal}\n```\n")
            return 1
        if ceiling is not None:
            print(f"following main: the newest set main has passed is core CD #{ceiling}")
    choose_fn = lambda: choose(fetch, resolve, tester, portal,  # noqa: E731 — one call, two callers
                               wait_for_seal=arguments.wait_for_seal,
                               freeze=arguments.freeze or hosts_latest or None,
                               migration=migration or None, passed_ceiling=ceiling,
                               verify_source=arguments.verify_source, armed=arguments.armed,
                               line=line,
                               freeze_source=(None if arguments.freeze or not hosts_latest else
                                              f"the build hosts' `latest` deployment ({hosts_latest}, "
                                              f"{arguments.from_build_hosts})"))

    def hosts_rows(rows: dict[str, str]) -> dict[str, str]:
        """The build-hosts keys, written only in that mode (a consumer that adopts it reads them),
        derived from the set the run TOOK (a freeze included). Raises ResolutionError (RED)."""
        if hosts_latest is None or hosts_api is None:
            return rows
        return build_hosts_rows(rows, hosts_latest, hosts_api, hosts_bounds)
    # 🚨 THE FLOOR BINDS EVERY PATH — read BEFORE the choice so a malformed declaration is a red
    # here and not a surprise after a successful resolution, and applied to whatever set was
    # chosen, by whatever route (newest sealed, ceiling, freeze, or a kept baseline).
    try:
        floor = current_floor()
    except ResolutionError as error:
        print(f"::error title=The platform floor declaration is unreadable::{error}")
        return 1

    def below_floor(set_name: str, run_number: int) -> int | None:
        """Prints and returns 1 when the resolved set is below the floor, else None."""
        refusal = floor_refusal(floor, set_name, run_number)
        if refusal is None:
            return None
        print("::error title=The resolved platform is below this repository's floor::"
              + refusal.replace("\n", "%0A"))
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### ❌ The resolved platform is below this repository's floor\n\n"
                             f"```\n{refusal}\n```\n")
        return 1

    try:
        # 🚨 Build-host mode has NO baseline fallback: a kept baseline would emit a `set` that
        # disagrees with `latest-deployment` and `partitions` (baseline_for_mode).
        baseline = baseline_for_mode(load_baseline(os.environ.get(BASELINE_ENV)), hosts_latest is not None)
        if baseline is not None:
            # A consumer job checking the run's baseline for freshness (Education#320): never RED
            # on the re-resolution itself — the baseline is a valid answer.
            rows, _ = refresh(baseline, choose_fn,
                              rows_of=lambda c: output_rows(c, tester, portal, migration or None))
            refused = below_floor(rows.get("set", "?"), int(rows.get("run-number") or 0))
            if refused is not None:
                return refused
            emit(hosts_rows(rows), title="Platform for this job")
            return 0
        chosen = choose_fn()
        refused = below_floor(chosen.set_name, chosen.run_number)
        if refused is not None:
            return refused
        chosen_rows = hosts_rows(output_rows(chosen, tester, portal, migration or None))
    except ResolutionError as error:
        text = str(error).replace("\n", "%0A")
        print(f"::error title=The released platform did not resolve::{text}")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### ❌ The released platform did not resolve\n\n"
                             f"```\n{error}\n```\n")
        return 1
    emit(chosen_rows)
    output = os.environ.get("GITHUB_OUTPUT")
    if output:
        # Always written (empty without the option) so a downstream job can pass it back as
        # `--passed-ceiling` without asking whether the upstream job used the rule.
        with open(output, "a", encoding="utf-8") as handle:
            handle.write(f"ceiling={ceiling if ceiling is not None else ''}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
