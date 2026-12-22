#!/usr/bin/env python3
"""build-executor.py — who runs this CI run's heavy legs: a standing build host, or GitHub Actions.

MeshWeaver.Plugins `Hosting/StandingBuildHosts` §7 H7; platform reference Doc/Architecture/BuildHosts
("Every repository on the hosts"). Called ONCE per run, where the run is admitted (a repository's
`admission` job, or the `node-repo-build-executor.yml` lane), it answers `executor=host|actions`:

  1. the repository must DECLARE its stages (`.github/build-stages.json`, with at least one stage) —
     a repository that declares none cannot be run by a host;
  2. the operations instance must SAY host: `GET <api>/queue?channel=<c>&repo=<name>` answers
     `"executor": "host"` (the instance's `Hosting:Builds:Executor`, narrowed per repository by
     `Hosting:Builds:HostRepos`); an instance that does not answer, answers anything else, or is an
     older build that names no executor at all, is `actions`;
  3. the run must be QUEUED: one signed `build-request` (the org pair BUILD_WEBHOOK_URL /
     BUILD_WEBHOOK_SECRET — the same inbox and HMAC the CI queue's `ci-enqueue` uses) is POSTed and
     answered 2xx with its signature verified. Only then is the answer `host`.

🚨 FAIL TOWARD TODAY'S BEHAVIOUR. Every failure above answers `actions` — the heavy legs run on
GitHub exactly as they did before this script existed — and SAYS WHY in the job summary and a
::warning:: (a failure, not a deliberate `actions`). Nothing is skipped silently: with `host`, every
heavy leg is replaced by a follow job whose verdict the required context carries
(`build-follow.yml`), and with `actions` nothing changes. A request that reached the queue while the
answer was lost can at worst make a host build a run Actions also builds — wasted minutes, never a
lost verdict.

The base the host merges onto is the admission's: `MAIN_SHA` (policy `suites-test-fresh-merge`)
rides as the request's `ref.baseSha`, so the host tests the same merged tree the Actions legs would.

🧵 THE LINE PICKS THE CHANNEL (policy `major-lines-run-separately`; Doc/Architecture/MajorLinesRunSeparately).
With `LINES_FILE` (core's `.github/delivery-lines.json`, read at `scripts-ref` — the run's own commit, a pull
request's MERGE commit, the same ref this script is fetched from; so a pull request that edits the declaration
runs under its edit, exactly as it runs under its own edit of this script), the channel is
DECLARED per line (`buildHostChannel`), never the caller's default: a pull request's channel is its BASE
line's (`main` → the v4 host, `main3` → `latest3`), a trunk run's is its branch's. A pull request whose base
is not a declared line, or a declared line that names no channel, is RED by name (exit 2) — never a run
quietly queued on another major's host (measured: core main on net11 claimed by a net10 host died in
~1 s with NETSDK1045). A non-latest channel is queued only on an instance that DECLARES it routes the
request's channel (`routesRequestChannel: true` on its queue answer); an older instance queues every
build-request on `latest`, so the follower would wait on a run of another channel — that is `actions`, said.

🧵 ROUTE BY LINE (owner decision on MeshWeaver.Plugins#5577, option A; policy `per-stage-ci-equivalence`). Each platform
line routes its required verdicts to the build host that runs THAT line. Per-stage equivalence is declared PER LINE —
`equivalentStages.<repo>.<line>.<stage>`, the line being the delivery line's branch (`main`, `main3`) — so evidence
measured on one line never moves another line's verdict, and a run that names no line (no `LINES_FILE`) routes no stage.
GitHub Actions stays only as the FALLBACK while a line's host cannot take the run, and that fallback is explicit: a
`Fallback to GitHub Actions` warning names the line, the channel and the reason, and the `verdict-sources` output says,
per stage, which executor produces the verdict, so the required context can print it. A stage declared for a line is
honoured only when the instance declares that it routes the request's channel AND that a host serves it
(`channelServed: true` on its queue answer: the control record names a host for the channel). Anything else is the
fallback, said.

    python3 .github/scripts/build-executor.py --self-test
    python3 .github/scripts/build-executor.py        # reads the environment the workflow sets

Stdlib only; HMAC in Python. Exit 0 always on a decision (host or actions); exit 2 only on a
malformed input this script itself was handed (a value no workflow could have meant).
"""
from __future__ import annotations

import argparse
import hashlib
import hmac
import http.client
import json
import os
import re
import sys
import time
import unicodedata
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from typing import Callable, Optional

HOST = "host"
ACTIONS = "actions"
# 🌘 HOST-FORCED = SHADOW until parity (policy build-server-routes-all-ci): the owner routed this repository's
# pull-request CI to the build server BEFORE its host stages are CI-equivalent. The run is QUEUED on the host
# (all traffic goes there, and the host's own build/* check runs show its real result — none of them is a
# required context), AND every lane runs its legs on GitHub Actions exactly as with `actions`: the REQUIRED
# verdict is the Actions legs', so a fix can always merge while the host goes green gap by gap. The owed
# parity is printed as `::warning::` lines, one per owed item — named, never silent, never a red. It is not
# `host` (that would carry a host verdict as if equivalent); a repository that claims `ciEquivalent` with
# nothing owed is plain `host`, and there the host IS the verdict.
HOST_FORCED = "host-forced"
STAGES_FILE = ".github/build-stages.json"
# The owner's routing decision is a TRUNK policy, read from core's DEFAULT branch — never from the pull
# request under test, so no pull request can route itself on or off the host (and the change that adds a
# repository to it is not itself routed before it merges). Core is public: no credential is needed.
ROUTING_URL = "https://raw.githubusercontent.com/Systemorph/MeshWeaver/main/.github/build-routing.json"
ROUTING_POLICY = "build-server-routes-all-ci"
TRUNK_EVENTS = ("push", "schedule", "workflow_dispatch", "repository_dispatch")
# 🧩 PER-STAGE EQUIVALENCE (policy `per-stage-ci-equivalence`; Doc/Architecture/BuildHosts → "Per-stage equivalence").
# A host-forced repository's stage moves OFF Actions — its required context then carries the host's followed verdict —
# only when the routing decision (core main's .github/build-routing.json, `equivalentStages`) DECLARES it with its parity
# evidence: at least MIN_PARITY_PAIRS pull requests where both executors reached a verdict, and ZERO disagreements
# (MeshWeaver.Plugins scripts/build-parity-report.py). Declared, never derived: nothing here measures parity, it reads
# the owner's declaration and refuses one whose evidence does not meet the bar.
MIN_PARITY_PAIRS = 20
QUEUE_TIMEOUT_SECONDS = 15
POST_TIMEOUT_SECONDS = 30

# (status, body-text) — status 0 is a transport failure, the text its reason.
Get = Callable[[str], tuple[int, str]]
Post = Callable[[str, bytes, dict], tuple[int, str]]
# Reads the routing decision: () -> (status, body-text).
Routing = Callable[[], tuple[int, str]]


class BadInput(Exception):
    pass


@dataclass
class Inputs:
    queue_url: str = ""          # the inbox: https://<instance>/api/hooks/Hosting/PlatformBuilds
    secret: str = ""
    build_api: str = ""          # optional override (vars.MW_BUILD_API); default <inbox origin>/api/builds
    repo: str = ""               # owner/name
    sha: str = ""
    event: str = ""
    ref_name: str = ""
    default_branch: str = "main"
    pr: Optional[int] = None
    base_ref: str = ""
    main_sha: str = ""
    run_id: int = 0
    run_attempt: int = 1
    run_url: str = ""
    requested_by: str = ""
    change_mode: str = ""
    # The pull request's LIVE labels as the admission's `change-set` job read them (comma-separated `LABELS`), carried
    # on the request so a host's selectors classify with the SAME labels the Actions legs do (`full-run` widens a host
    # run as it widens Actions) — a build host holds no credential to read them itself. None = the caller handed no
    # `LABELS` at all (an older workflow): the request then carries no `labels` key, and the host says it was not told.
    labels: Optional[list] = None
    channel: str = "latest"
    stages_file: str = STAGES_FILE
    # core's delivery lines (.github/delivery-lines.json): when set, the channel is the line's declared
    # `buildHostChannel` (resolve_line_channel), never `channel` above.
    lines_file: str = ""
    # The delivery line this run belongs to (resolve_line_channel): '' without a lines file, or for a run on a branch that
    # is not a line. Per-line equivalence is read under this key (route by line).
    line: str = ""


@dataclass
class Decision:
    executor: str
    api_url: str
    why: str
    lines: list[str] = field(default_factory=list)   # workflow-command lines to print
    page_url: str = ""   # the run's live page on the operations instance (host only)
    # Per declared stage, who carries that stage's verdict: `host` (the follow job), or the run's executor. Empty =
    # no per-stage answer; a consumer then reads the run-level `executor` for every stage (today's behaviour).
    stages: dict = field(default_factory=dict)
    channel: str = "latest"   # the channel this run was decided for (the follow jobs read it)
    line: str = ""            # the delivery line the run belongs to ('' = none named)
    # {stage: why}: the stages DECLARED equivalent for this run's line whose verdict still comes from GitHub Actions in
    # this run, because the line's host could not take it. This is the explicit FALLBACK (route by line).
    fallbacks: dict = field(default_factory=dict)
    # {stage: {"executor": "host" | "actions", "fallback": bool, "line", "channel", "why"}}: WHO PRODUCES each stage's
    # verdict in this run, for the required context to print (verdict_sources fills it).
    sources: dict = field(default_factory=dict)


CHANNEL_SHAPE = re.compile(r"[a-z0-9][a-z0-9._-]*")


def resolve_line_channel(i: Inputs) -> tuple[Inputs, str]:
    """The run's channel from its LINE (policy `major-lines-run-separately`): with `lines_file`, a pull request's
    BASE branch, or any other run's own branch, looked up in the delivery lines' `buildHostChannel`. Returns the
    inputs with that channel and the sentence that says how it was chosen ('' without a lines file). Raises
    BadInput — RED, by name — for a pull request whose base is not a declared line, an unreadable or malformed
    declaration, or a declared line that names no channel. A non-pull-request run on an undeclared branch keeps
    its channel: it is not trunk and stays on actions anyway. Pure but for the read."""
    if not i.lines_file:
        return i, ""
    try:
        with open(i.lines_file) as fh:
            doc = json.load(fh)
    except (OSError, ValueError) as e:
        raise BadInput(f"LINES_FILE {i.lines_file} is unreadable ({type(e).__name__}) — the run's line has no channel")
    lines = doc.get("lines") if isinstance(doc, dict) else None
    if not isinstance(lines, list) or not all(isinstance(l, dict) and isinstance(l.get("branch"), str) for l in lines):
        raise BadInput(f"LINES_FILE {i.lines_file} declares no `lines` [{{branch, buildHostChannel}}]")
    seen: set[str] = set()
    for l in lines:
        if l["branch"] in seen:
            # A dict keyed on the branch would silently keep the LAST entry and pick its channel with no red.
            raise BadInput(f"LINES_FILE {i.lines_file} declares the line {l['branch']!r} twice — a line has ONE build-host channel")
        seen.add(l["branch"])
    by_branch = {l["branch"]: l for l in lines}
    pr = i.event == "pull_request" and bool(i.pr)
    branch = i.base_ref if pr else i.ref_name
    line = by_branch.get(branch)
    if line is None:
        if pr:
            raise BadInput(f"the pull request's base {branch or '(none)'!r} is not a delivery line declared in {i.lines_file} "
                           f"(declared: {', '.join(sorted(by_branch)) or 'none'}) — a run on an undeclared line has no build-host "
                           f"channel (policy major-lines-run-separately); declare the line, or retarget the pull request")
        return i, f"the branch {branch or '?'} is not a delivery line — the channel stays {i.channel}"
    channel = line.get("buildHostChannel")
    if not isinstance(channel, str) or not CHANNEL_SHAPE.fullmatch(channel):
        raise BadInput(f"the delivery line {branch!r} declares no build-host channel (`buildHostChannel` is {channel!r}) in {i.lines_file}")
    return Inputs(**{**i.__dict__, "channel": channel, "line": branch}), (
        f"the {'base ' if pr else ''}line {branch} runs on build-{channel} (its declared buildHostChannel)")


def channel_unroutable(i: Inputs, answer: object) -> str:
    """Why this run's channel cannot be queued by a build-request on this instance, or '' when it can. `latest` always
    can; any other channel only when the instance's queue answer DECLARES `routesRequestChannel: true` — an instance
    that does not queues every build-request on latest, and the follower would wait on a run of another channel."""
    if i.channel == "latest":
        return ""
    if isinstance(answer, dict) and answer.get("routesRequestChannel") is True:
        return ""
    return (f"channel '{i.channel}' cannot be queued by a build-request on this instance yet (its queue answer does not "
            f"declare routesRequestChannel) — a follower would wait on a run of another channel")


def channel_unserved(i: Inputs, answer: object) -> str:
    """Why no build host serves this run's channel, or '' when the instance DECLARES that one does (`channelServed: true`
    on its queue answer: the control record names a host for the channel). This is declared, never derived from who
    happened to claim last. An instance that does not say is read as NOT serving: a stage whose verdict the host is to
    carry must never be followed into a queue no host takes from, which would hold its required context until the cap.
    `latest` is always served, exactly as channel_unroutable treats it: an instance that predates `channelServed` keeps
    its latest runs (review of #8418 — decide_forced read it without the exemption _decide_on_channel had)."""
    if i.channel == "latest":
        return ""
    if isinstance(answer, dict) and answer.get("channelServed") is True:
        return ""
    if isinstance(answer, dict) and answer.get("channelServed") is False:
        return (f"the operations instance declares no build host serving channel '{i.channel}' (channelServed: false) — "
                f"the line's host is down or not provisioned")
    return f"the operations instance does not say whether a build host serves channel '{i.channel}' (no channelServed on its queue answer)"


def run_page_url(api: str, repo_name: str, sha: str, channel: str = "latest") -> str:
    """The queued run's live page: the API's origin + `Hosting/Builds/<repo>/<id>`, where a latest run's node id is its
    sha and a run on another channel's is `<sha>-<channel>` (the queue's BuildChannel.IdOf). '' when the API is not a
    safe URL or the names are not path-shaped."""
    if not safe_url(api) or not re.fullmatch(r"[A-Za-z0-9._-]+", repo_name or "") or not re.fullmatch(r"[0-9a-f]{40}", sha or ""):
        return ""
    if not CHANNEL_SHAPE.fullmatch(channel or ""):
        return ""
    p = urllib.parse.urlparse(api)
    return f"{p.scheme}://{p.netloc}/Hosting/Builds/{repo_name}/{sha if channel == 'latest' else f'{sha}-{channel}'}"


def safe_url(raw: str) -> str:
    """`raw` when it is https (or plain http to localhost) with a host and NO credentials; '' otherwise.
    Both the API we read and the inbox we sign a request to are held to it: an http inbox would let
    an on-path party answer `signature: verified` and turn the Actions legs off with no host build."""
    try:
        p = urllib.parse.urlparse((raw or "").strip())
        host = (p.hostname or "").lower()
        p.port  # raises on a malformed port
    except ValueError:
        return ""          # malformed (`https://[invalid`) is unsafe, never an exception (review of #7153)
    local = p.scheme == "http" and host in ("localhost", "127.0.0.1", "::1")
    if "@" in p.netloc or not ((p.scheme == "https" and host) or local):
        return ""
    return raw.strip()


def api_url_of(i: Inputs) -> str:
    """The build API base: the explicit override, else the inbox's BASE + /api/builds. '' = none.
    The base is everything before `/api/hooks/` — the origin, or the origin plus a path when the
    instance is reached through the incoming gate's proxy target (`https://hooks.meshweaver.cloud/control`:
    the control instance has no public route of its own), so a base path is kept, never dropped."""
    raw = (i.build_api or "").strip().rstrip("/")
    if not raw and i.queue_url:
        try:
            p = urllib.parse.urlparse(i.queue_url.strip())
            base, sep, _ = p.path.partition("/api/hooks/")
            raw = f"{p.scheme}://{p.netloc}{base}/api/builds" if p.scheme and p.netloc and sep else ""
        except ValueError:
            raw = ""
    return safe_url(raw) if raw else ""


def declared_stages(path: str) -> tuple[list[str], str]:
    """The stage names the repository declares, or ([], why not). 🚨 A declaration is host-runnable
    only when it CLAIMS CI equivalence — `"ciEquivalent": true` (review of MeshWeaver.Plugins#4180): a
    reviewed statement that its stages check everything the Actions legs they replace check (this
    run's module bundles as references, Code nodes, the warning ratchets, the affected selection, the
    Tests-area evidence handed back). Without the claim the stages may be PROBED, never routed."""
    try:
        with open(path) as fh:
            doc = json.load(fh)
    except FileNotFoundError:
        return [], f"the repository declares no stages ({path} is absent)"
    except (OSError, ValueError) as e:
        return [], f"{path} is unreadable ({type(e).__name__})"
    stages = doc.get("stages") if isinstance(doc, dict) else None
    names = [s.get("name") for s in stages if isinstance(s, dict)] if isinstance(stages, list) else []
    names = [n for n in names if isinstance(n, str) and n]
    if not names:
        return [], f"{path} declares no stage"
    if doc.get("ciEquivalent") is not True:
        return [], (f"{path} does not claim CI equivalence (\"ciEquivalent\": true) — its stages can be probed on a "
                    f"host but do not yet check everything the Actions legs check, so CI is not routed there")
    # 🚨 THE CLAIM IS VOID WHILE ANYTHING IS OWED (check-build-stages.py, rule 7; MeshWeaver.Plugins
    # check-build-queue-admission.py rule 7). The declaration's own gate refuses that combination,
    # but this is where a run is ROUTED, so it is refused here too: a declaration that reached a
    # branch without its gate (a repository that does not run it yet, a hand edit) must still not
    # send a run to a host that checks less than Actions.
    owes = doc.get("owes", [])
    if not isinstance(owes, list) or not all(isinstance(o, str) and o.strip() for o in owes):
        return [], f"{path} carries a malformed `owes` (a list of non-empty strings) — the claim cannot be read against it"
    if owes:
        return [], (f"{path} claims CI equivalence but still owes {len(owes)} item(s) (first: {owes[0][:100]}) — "
                    f"the claim is void until every item is paid")
    # a stage that WITHHOLDS suites on the host (stage_withholds) leaves them to the Actions legs, which a repository-wide
    # route skips: the claim is void while any stage withholds anything
    held = stage_withholds(path)
    if held:
        first = next(iter(held))
        return [], (f"{path} claims CI equivalence but stage {first} withholds {len(held[first])} suite(s) a build host cannot "
                    f"run ({'; '.join(held[first])[:100]}) — only the Actions legs run them, so CI is not routed to the host")
    return names, ""


def stage_debt(path: str) -> tuple[list[str], list[str]]:
    """(the stage names, what they still OWE) — read without judging the claim. A repository with no readable
    declaration owes everything, said as one item. Never raises."""
    try:
        with open(path) as fh:
            doc = json.load(fh)
    except (OSError, ValueError):
        return [], [f"no host stages: {path} is absent or unreadable — the build host runs nothing for this repository"]
    stages = doc.get("stages") if isinstance(doc, dict) else None
    names = [s.get("name") for s in stages if isinstance(s, dict)] if isinstance(stages, list) else []
    names = [n for n in names if isinstance(n, str) and n]
    owes = doc.get("owes") if isinstance(doc, dict) else None
    owes = [o for o in owes if isinstance(o, str) and o.strip()] if isinstance(owes, list) else []
    if not names:
        owes = [f"no host stages: {path} declares none — the build host runs nothing for this repository", *owes]
    elif not owes:
        owes = [f"{path} does not claim CI equivalence (\"ciEquivalent\": true) and names no `owes` — what its stages check less than the Actions legs is undeclared"]
    return names, owes


def stage_withholds(path: str) -> dict:
    """{stage name: [what it withholds]} — the suites a stage declares it does NOT run on a build host (`"withholds"` on
    the stage in .github/build-stages.json: a requirement the host lacks, e.g. a container daemon), which only the
    Actions legs run. Empty when the file is unreadable or nothing is declared. Never raises."""
    try:
        with open(path) as fh:
            doc = json.load(fh)
    except (OSError, ValueError):
        return {}
    stages = doc.get("stages") if isinstance(doc, dict) else None
    out: dict = {}
    for st in stages if isinstance(stages, list) else []:
        if isinstance(st, dict) and isinstance(st.get("name"), str) and "withholds" in st:
            held = st["withholds"]
            # a PRESENT key that is not a list of non-empty strings — null included — withholds something unreadable:
            # the stage must not be routed on it; an absent key or an empty list withholds nothing
            if isinstance(held, list) and all(isinstance(w, str) and w.strip() for w in held):
                out[st["name"]] = list(held)
            else:
                out[st["name"]] = ["(malformed withholds)"]
    return {k: v for k, v in out.items() if v}


def routing_document(routing: Optional[Routing]) -> tuple[Optional[dict], str]:
    """The owner's routing decision as read from core main, or (None, why not). Read ONCE per decision."""
    if routing is None:
        return None, "no routing decision was read"
    status, text = routing()
    if status != 200:
        return None, f"the routing decision could not be read ({'transport: ' + text if status == 0 else f'HTTP {status}'})"
    try:
        doc = json.loads(text)
    except ValueError:
        return None, "the routing decision is not JSON"
    return (doc, "") if isinstance(doc, dict) else (None, "the routing decision is not a JSON object")


def forced_repos_of(doc: Optional[dict], why: str = "") -> tuple[frozenset, str]:
    """The repositories the owner routed to the build server ahead of CI equivalence (`hostForced`), or (empty, why
    not). Unreadable or malformed reads as NONE — the legs then run on Actions as before, a real verdict."""
    if doc is None:
        return frozenset(), why or "no routing decision was read"
    repos = doc.get("hostForced")
    if not isinstance(repos, list) or not all(isinstance(r, str) and r for r in repos):
        return frozenset(), "the routing decision's hostForced is not a list of repository names"
    return frozenset(repos), ""


def forced_repos(routing: Optional[Routing]) -> tuple[frozenset, str]:
    """`forced_repos_of` over a fresh read of the routing decision."""
    return forced_repos_of(*routing_document(routing))


def evidence_problem(evidence: object) -> str:
    """Why a declared stage's parity evidence does not meet the bar, or '' when it does. The bar: at least
    MIN_PARITY_PAIRS comparable pull requests, zero disagreements, and the report that measured it named. Pure."""
    if not isinstance(evidence, dict):
        return "its evidence is not an object {comparable, disagreements, report}"
    comparable, disagreements, report = evidence.get("comparable"), evidence.get("disagreements"), evidence.get("report")
    if not isinstance(comparable, int) or isinstance(comparable, bool) or comparable < MIN_PARITY_PAIRS:
        return f"its evidence names {comparable!r} comparable pull requests — at least {MIN_PARITY_PAIRS} are required"
    if not isinstance(disagreements, int) or isinstance(disagreements, bool) or disagreements != 0:
        return f"its evidence names {disagreements!r} disagreements — parity is ZERO disagreements"
    if not isinstance(report, str) or not report.strip():
        return "its evidence names no report (the parity measurement it rests on)"
    return ""


def _evidence_shaped(v: object) -> bool:
    """A value of the per-REPOSITORY shape of before ({stage: evidence}): an object whose keys are all evidence fields."""
    return isinstance(v, dict) and bool(v) and all(k in ("comparable", "disagreements", "report") for k in v)


def equivalent_stages(doc: Optional[dict], repo_name: str, names: list, withholds: Optional[dict] = None,
                      line: str = "") -> tuple[list, list]:
    """(the declared stages whose verdict the HOST carries on this run's LINE, notes on every declaration that was NOT
    honoured). ROUTE BY LINE: a stage is honoured only when `equivalentStages.<repo>.<line>.<stage>` declares evidence
    that meets the bar for THIS run's line (a run that names no line routes no stage), AND every stage declared BEFORE
    it is honoured too: the host runs its stages fail-fast in the declared order, so a later stage behind a shadow one
    could read `not run` and turn a required context red for a reason it never checked.
    A stage that WITHHOLDS suites on the host (`withholds`, stage_withholds) is never honoured: the host's green would
    stand for suites it did not run, and with the Actions legs skipped nobody would run them.
    Pure."""
    if doc is None:
        return [], []
    table = doc.get("equivalentStages", {})
    if not isinstance(table, dict):
        return [], ["the routing decision's equivalentStages is not an object — no stage is routed"]
    per_line = table.get(repo_name, {})
    if not isinstance(per_line, dict):
        return [], [f"equivalentStages.{repo_name} is not an object — no stage is routed"]
    # the per-REPOSITORY shape of before route by line ({stage: evidence}) names no line, so it routes nothing — said
    # (a key is that shape when it is a declared stage, or when its value is evidence-shaped — so a legacy entry for a
    # stage build-stages.json does not declare is said too, never silently dropped)
    legacy = [k for k, v in per_line.items() if k in names or _evidence_shaped(v)]
    notes = [f"equivalentStages.{repo_name}.{k} is a stage where a line belongs — equivalence is declared per line "
             f"(equivalentStages.{repo_name}.<line>.{k}) — ignored" for k in legacy]
    if not line:
        if per_line:
            notes.append(f"equivalentStages.{repo_name} declares the line(s) {', '.join(sorted(per_line))}, but this run names "
                         f"no delivery line (no LINES_FILE, or a branch that is not a line) — route by line: no stage is routed")
        return [], notes
    if line not in per_line:
        lines_declared = sorted(k for k in per_line if k not in legacy)
        if lines_declared:
            notes.append(f"equivalentStages.{repo_name} declares the line(s) {', '.join(lines_declared)}, but none for this "
                         f"run's line {line} — route by line: no stage is routed on {line}")
        return [], notes
    entries = per_line.get(line, {})
    if not isinstance(entries, dict):
        return [], notes + [f"equivalentStages.{repo_name}.{line} is not an object — no stage is routed"]
    notes += [f"equivalentStages.{repo_name}.{line}.{s} names a stage .github/build-stages.json does not declare — ignored"
              for s in entries if s not in names]
    honoured: list = []
    gap = ""
    for name in names:
        if name not in entries:
            gap = gap or name
            continue
        problem = evidence_problem(entries[name])
        held = (withholds or {}).get(name) or []
        if held and not problem:
            problem = (f"the stage withholds {len(held)} suite(s) a build host cannot run ({'; '.join(held)[:200]}) — only the "
                       f"Actions legs run them, so they keep the verdict")
        if problem:
            notes.append(f"stage {name} is declared equivalent on line {line}, but {problem} — it stays in shadow")
            gap = gap or name
        elif gap:
            notes.append(f"stage {name} is declared equivalent on line {line}, but the earlier stage {gap} is not — the host runs stages "
                         f"fail-fast, so {name} stays in shadow until {gap} moves too")
        else:
            honoured.append(name)
    return honoured, notes


def is_trunk(i: Inputs) -> bool:
    return i.event in TRUNK_EVENTS and i.ref_name == i.default_branch


def publishes_on_line_channel(i: Inputs, executor: str = HOST) -> str:
    """Why this run must not be sent to the build queue, or ''. A run of a main branch PUBLISHES, and only `latest`
    publishes: queued on a delivery line's channel it would end green and publish nothing. Dropping the channel instead
    would queue it on `latest`, whose host may build another major. So it is not sent, and stays on Actions. A shadow
    run (`host-forced`) publishes nothing and is unaffected. Pure."""
    if not is_trunk(i) or executor == HOST_FORCED or i.channel == "latest":
        return ""
    return (f"a publishing run of {i.ref_name} never carries a line channel (its line's is '{i.channel}', and only "
            f"'latest' publishes)")


def request_body(i: Inputs, executor: str = HOST) -> dict:
    """The `build-request` — the shape `BuildRequest.Parse` reads (Hosting/Build/Source/BuildEvents.cs).

    `executor` is THIS admission's answer, carried to the queue so the operations instance projects the run's
    host check runs from the SAME decision the lanes act on: `host` (the repository claims `ciEquivalent`, so the
    host verdict is what its follow jobs read — the checks conclude success/failure) or `host-forced` (SHADOW until
    parity — the Actions legs carry every required verdict, so the host's checks conclude `neutral` and name the
    would-be verdict in their title). The instance never re-derives it."""
    if i.event == "pull_request" and i.pr:
        ref = {"kind": "pullRequest", "name": i.ref_name, "number": i.pr}
        if i.base_ref:
            ref["baseRef"] = i.base_ref
        if re.fullmatch(r"[0-9a-f]{40}", i.main_sha or ""):
            ref["baseSha"] = i.main_sha
    else:
        ref = {"kind": "branch", "name": i.ref_name}
    body = {"event": "build-request", "repo": i.repo.split("/")[-1], "sha": i.sha, "ref": ref,
            "isTrunk": is_trunk(i), "runId": i.run_id, "runUrl": i.run_url, "runAttempt": i.run_attempt}
    if refusal := publishes_on_line_channel(i, executor):
        raise BadInput(refusal)
    # the channel the run is FOR — carried only off latest, so a latest request is byte-for-byte what it was
    if i.channel != "latest":
        body["channel"] = i.channel
    if i.requested_by:
        body["requestedBy"] = i.requested_by
    if i.change_mode:
        body["changeMode"] = i.change_mode
    if i.labels is not None:
        body["labels"] = i.labels
    body["executor"] = executor
    return body


def refusal_reason(text: str) -> str:
    """`: <reason>` from an inbox's `{"error": "…"}` answer, on one line and bounded; '' when it gave none. Pure."""
    try:
        reason = json.loads(text).get("error")
    except (ValueError, AttributeError):
        return ""
    return ": " + " ".join(reason.split())[:300] if isinstance(reason, str) and reason.strip() else ""


def sign(secret: str, payload: bytes) -> str:
    return "sha256=" + hmac.new(secret.encode(), payload, hashlib.sha256).hexdigest()


def decide(i: Inputs, get: Get, post: Post, routing: Optional[Routing] = None, route_only: bool = False) -> Decision:
    """The executor for this run. Pure but for the two injected calls (and the lines file's read)."""
    if not re.fullmatch(r"[0-9a-f]{40}", i.sha or ""):
        raise BadInput(f"HEAD_SHA {i.sha!r} is not a 40-hex commit")
    i, line_why = resolve_line_channel(i)
    if not CHANNEL_SHAPE.fullmatch(i.channel or ""):
        raise BadInput(f"CHANNEL {i.channel!r} is not a channel name")
    d = _decide_on_channel(i, get, post, routing, route_only)
    d.channel = i.channel
    d.line = i.line
    if line_why:
        d.why = f"{d.why} [{line_why}]"
    d.sources = verdict_sources(d, stage_debt(i.stages_file)[0], i.line)
    return d


def _decide_on_channel(i: Inputs, get: Get, post: Post, routing: Optional[Routing], route_only: bool) -> Decision:
    claimed: list = []   # the stages of a repository that CLAIMS ciEquivalent: on a failure below, each one falls back

    def actions(why: str, warn: bool = True) -> Decision:
        lines = [f"::warning title=Heavy legs on Actions::{why} — the heavy legs run on GitHub Actions (today's behaviour)"] if warn else []
        # route by line: a repository whose stages ARE the verdict (ciEquivalent), on a run of a declared LINE, that ends
        # on Actions after its claim was read — a failure, or the instance's own switch — has every stage fall back, said
        # by stage. `claimed` is still empty for the events the host never runs and for a repository with no claim, and a
        # run that names no line keeps today's sentences (route by line does not apply to it).
        fallbacks = {s: why for s in claimed} if i.line else {}
        return Decision(ACTIONS, api, why, lines + fallback_lines(i, fallbacks), fallbacks=fallbacks)

    api = api_url_of(i)
    # 🚨 ONLY A PULL REQUEST OR A TRUNK RUN (review of #7153): the host merges a non-trunk run onto a
    # base, while Actions tests every other event's commit unmerged — so a branch push or a manual
    # run on a branch would be judged on a different tree. Those stay on actions, said.
    if not (i.event == "pull_request" and i.pr) and not is_trunk(i):
        return actions(f"a {i.event or 'unknown'} run on {i.ref_name or '?'} is neither a pull request nor trunk — the host would test a merged tree Actions never builds", warn=False)
    stages, no_stages = declared_stages(i.stages_file)
    if not stages or route_only:
        if stages:      # route-only on a repository that CLAIMS equivalence: its follow jobs carry the host verdict
            return actions(f"{i.repo.split('/')[-1]} claims CI equivalence — its contexts follow the host; nothing is forced", warn=False)
        # 🚨 HOST-FORCED applies to PULL REQUESTS only: trunk runs keep their legs on Actions so main's CD keeps
        # sealing platform sets — the sets that carry the build host's own fixes to the host.
        doc, doc_why = routing_document(routing) if (i.event == "pull_request" and i.pr) else (None, "")
        forced, _ = forced_repos_of(doc, doc_why) if doc is not None else (frozenset(), "")
        if i.repo.split("/")[-1] in forced:
            return decide_forced(i, get, post, api, route_only, doc)
        if route_only:
            return actions(f"{i.repo.split('/')[-1]} is not host-forced for this {i.event or 'unknown'} run", warn=False)
        return actions(no_stages, warn=False)
    claimed = list(stages)
    if not api:
        return actions("no build API is configured (vars.MW_BUILD_API, or an https BUILD_WEBHOOK_URL to derive it from)", warn=False)
    repo_name = i.repo.split("/")[-1]
    status, text = get(f"{api}/queue?" + urllib.parse.urlencode({"channel": i.channel, "repo": repo_name}))
    if status != 200:
        return actions(f"the build queue did not answer (GET {api}/queue: {'transport: ' + text if status == 0 else f'HTTP {status}'})")
    try:
        answer = json.loads(text)
    except ValueError:
        return actions("the build queue's answer is not JSON")
    executor = answer.get("executor") if isinstance(answer, dict) else None
    if executor is None:
        return actions("the build queue names no executor (an instance older than H7)")
    if not isinstance(executor, str) or executor.strip().lower() != HOST:
        return actions(f"the instance executes {repo_name} on {executor!s:.40}", warn=False)
    if refusal := publishes_on_line_channel(i):
        return actions(refusal)
    # 🚨 A NON-LATEST CHANNEL is queued only where the instance routes the request's channel (review of #7153: an
    # instance that does not queues it on latest, and the follower waits on a run of another channel).
    if unroutable := channel_unroutable(i, answer):
        return actions(unroutable)
    # 🧵 a LINE's channel is followed only where the instance declares a host serves it (route by line): a run no host
    # takes would hold every required context until the job cap — that is the fallback to Actions, said
    if unserved := channel_unserved(i, answer):
        return actions(unserved)
    if not i.secret or not i.queue_url:
        return actions("the instance says host, but this context has no webhook pair (BUILD_WEBHOOK_URL / BUILD_WEBHOOK_SECRET) to queue the run with")
    if not safe_url(i.queue_url):
        return actions("the inbox (BUILD_WEBHOOK_URL) is not an https URL without credentials — refusing to sign a build-request to it")
    payload = json.dumps(request_body(i), separators=(",", ":")).encode()
    status, text = post(i.queue_url, payload, {"Content-Type": "application/json", "X-Hub-Signature-256": sign(i.secret, payload),
                                               "User-Agent": "meshweaver-build-executor"})
    if not 200 <= status < 300:
        return actions(f"the build-request was not accepted ({'transport: ' + text if status == 0 else f'HTTP {status}{refusal_reason(text)}'})")
    try:
        verdict = json.loads(text).get("signature") if text.strip() else None
    except (ValueError, AttributeError):
        verdict = None
    if verdict != "verified":
        return actions(f"the inbox stored the build-request but did not verify its signature (signature: {verdict!r})")
    page = run_page_url(api, repo_name, i.sha, i.channel)
    return Decision(HOST, api, f"the instance runs {repo_name}'s stages ({', '.join(stages)}) on build-{i.channel}; the run is queued", [
        f"::notice title=Heavy legs on a build host::{repo_name}@{i.sha[:12]} is queued on build-{i.channel} — every heavy leg is followed from the host ({', '.join(stages)})"
        + (f"; live progress: {page}" if page else "")], page, {s: HOST for s in stages})


def decide_forced(i: Inputs, get: Get, post: Post, api: str, route_only: bool, doc: Optional[dict] = None) -> Decision:
    """The owner routed this repository's pull requests to the build server (policy `build-server-routes-all-ci`)
    while its stages still owe parity. The operations instance must still SAY host for it (its
    `Hosting:Builds:HostRepos`); then the answer is HOST_FORCED — SHADOW: every lane runs its legs on Actions and
    those carry the required verdict, while the debt is NAMED as warnings. When the repository declares stages, the
    run is ALSO queued on the host (best effort), so the host runs what it can and its own check runs show how far
    it got — none of them is a required context."""
    repo_name = i.repo.split("/")[-1]
    names, owes = stage_debt(i.stages_file)
    # 🧵 Route by line: the stages declared equivalent FOR THIS RUN'S LINE (evidence permitting). Whether the host carries
    # them is decided below; when it cannot, their verdict falls back to Actions and the run SAYS so (fallback_lines).
    honoured, notes = equivalent_stages(doc, repo_name, names, stage_withholds(i.stages_file), i.line)

    def actions(why: str, warn: bool = True) -> Decision:
        # the host is unreachable for this run, so every stage declared for the line falls back — said, by stage
        fallbacks = {} if route_only else {s: why for s in honoured}
        lines = [f"::warning title=Heavy legs on Actions::{why} — the heavy legs run on GitHub Actions"] if warn else []
        return Decision(ACTIONS, api, why, lines + fallback_lines(i, fallbacks), fallbacks=fallbacks)

    if not api:
        return actions(f"{repo_name} is host-forced, but no build API is configured — the routing cannot be confirmed")
    status, text = get(f"{api}/queue?" + urllib.parse.urlencode({"channel": i.channel, "repo": repo_name}))
    if status != 200:
        return actions(f"{repo_name} is host-forced, but the build queue did not answer (GET {api}/queue: {'transport: ' + text if status == 0 else f'HTTP {status}'})")
    try:
        answer = json.loads(text)
        executor = answer.get("executor")
    except (ValueError, AttributeError):
        answer, executor = None, None
    if not isinstance(executor, str) or executor.strip().lower() != HOST:
        # the instance's declared switch (Hosting:Builds:Executor / HostRepos) is the owner's rollback, not a host that is
        # down — but a stage declared for this line still loses its host verdict in this run, so it is still SAID
        return actions(f"{repo_name} is host-forced, but the instance executes it on {executor!s:.40}", warn=False)
    queued = "not queued (route check only)" if route_only else "not queued (no stages declared)"
    verified = False
    unroutable = channel_unroutable(i, answer)
    if names and not route_only:
        if unroutable:
            # never queued on the wrong host: this instance would put the build-request on latest
            queued = f"NOT queued on the host ({unroutable})"
        elif i.secret and safe_url(i.queue_url):
            payload = json.dumps(request_body(i, HOST_FORCED), separators=(",", ":")).encode()
            st, body = post(i.queue_url, payload, {"Content-Type": "application/json", "X-Hub-Signature-256": sign(i.secret, payload),
                                                   "User-Agent": "meshweaver-build-executor"})
            try:
                verdict = json.loads(body).get("signature") if 200 <= st < 300 and body.strip() else None
            except (ValueError, AttributeError):
                verdict = None
            verified = verdict == "verified"
            queued = (f"queued on build-{i.channel} ({', '.join(names)})" if verified
                      else f"NOT queued on the host (HTTP {st:03d}, signature {verdict!r})")
        else:
            queued = "NOT queued on the host (no webhook pair or an unsafe inbox in this context)"
    # 🧩 Per-stage equivalence: only on a run the host really holds (queued AND verified) on a channel the instance
    # declares a host SERVES — a stage whose verdict the host is to carry on a run no host takes would leave its required
    # context waiting on nothing. Otherwise the line's stages FALL BACK to Actions, said by stage.
    unserved = channel_unserved(i, answer)
    host_stages = honoured if verified and not unserved else []
    fallbacks: dict = {}
    if honoured and not host_stages and not route_only:
        reason = f"this run is {queued}" if not verified else unserved
        fallbacks = {s: reason for s in honoured}
    why = (f"{repo_name} is routed to the build server by the owner's decision (policy {ROUTING_POLICY}) in SHADOW while its "
           f"host stages still owe parity with the Actions legs — the legs run on Actions and carry every required verdict "
           f"until the debt below is paid and `ciEquivalent` is claimed; the run is {queued}")
    if host_stages:
        why += (f"; stage(s) {', '.join(host_stages)} are declared CI-equivalent (policy per-stage-ci-equivalence) — their "
                f"required contexts carry the host's followed verdict, the other stages stay in shadow")
    lines = [f"::warning title=Shadow run on the build host (owner decision {ROUTING_POLICY})::{why}"]
    lines += [f"::notice title=Stage on the build host::{s}: the host's verdict is followed into its required context (declared equivalent)" for s in host_stages]
    lines += fallback_lines(i, fallbacks)
    lines += [f"::warning title=Stage equivalence not honoured::{n[:900]}" for n in notes]
    lines += [f"::warning title=Owed on the build host (shadow — not a red)::{o[:900]}" for o in owes]
    return Decision(HOST_FORCED, api, why + " — owed: " + " | ".join(o[:300] for o in owes), lines,
                    stages={n: (HOST if n in host_stages else HOST_FORCED) for n in names}, fallbacks=fallbacks)


def fallback_lines(i: Inputs, fallbacks: dict) -> list:
    """The explicit FALLBACK, one warning per stage (route by line): the stage is declared equivalent for this run's
    line, but its verdict comes from GitHub Actions in this run — the line, the channel and the reason named. Pure."""
    return [f"::warning title=Fallback to GitHub Actions::{s}: declared equivalent on line {i.line or '?'} (build-{i.channel}), "
            f"but its verdict comes from GitHub Actions in this run — {why[:700]}" for s, why in fallbacks.items()]


def verdict_sources(d: Decision, names: list, line: str) -> dict:
    """{stage: {executor, fallback, line, channel, why}} — WHO PRODUCES each declared stage's verdict in this run, in one
    sentence a required context prints (the verdict says which executor produced it). `host` only where the follow job
    carries the host's verdict; `actions` everywhere else, with `fallback: true` where the stage was declared equivalent
    for this line and the host could not take the run. Pure."""
    out: dict = {}
    for s in names:
        on = (d.stages or {}).get(s) or d.executor
        if on == HOST:
            why = f"the build host on build-{d.channel} (line {line or '?'}); its verdict is followed into this context"
            out[s] = {"executor": HOST, "fallback": False, "line": line, "channel": d.channel, "why": why}
        elif s in d.fallbacks:
            why = (f"GitHub Actions, as the FALLBACK: the stage is declared equivalent on line {line or '?'}, but "
                   f"{d.fallbacks[s][:400]}")
            out[s] = {"executor": ACTIONS, "fallback": True, "line": line, "channel": d.channel, "why": why}
        else:
            why = ("GitHub Actions; the build host runs it in shadow (not declared equivalent on this line)" if on == HOST_FORCED
                   else "GitHub Actions; this run is not routed to a build host")
            out[s] = {"executor": ACTIONS, "fallback": False, "line": line, "channel": d.channel, "why": why}
    return out


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """A redirect is ANSWERED, never followed (review of #7153): urllib would follow it to an unchecked
    destination — and turn a signed POST into a GET on a 302/303 — so an https endpoint redirecting to
    plain http could answer a forged `verified`. The 3xx comes back as the status, which is not 2xx."""
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: D401
        return None


_OPENER = urllib.request.build_opener(_NoRedirect)


# The incoming gate's proxy bases and the audience each verifies (core .github/scripts/gate-oidc.py — copied here:
# the lanes fetch this file alone). The token travels in the gate's OWN header, which it never forwards.
GATE_AUDIENCES = {
    "https://hooks.meshweaver.cloud/control": "https://control.systemorph.com",
    "https://hooks.meshweaver.cloud/memex": "https://memex.systemorph.com",
}


GATE_TOKEN_REUSE_S = 120.0   # a GitHub OIDC token lives ~5 min: one mint serves a poll session, never an expired one
_GATE_TOKENS: dict = {}       # audience → (minted at, token); this process only


def gate_headers(url: str, env: dict | None = None, opener=None, clock=time.monotonic) -> dict:
    """{"X-Gate-Authorization": "Bearer <JWT>"} when `url` is behind the incoming gate and the job can mint its
    GitHub OIDC token (`permissions: id-token: write`); {} otherwise — best effort, never raises: the gate, not
    this script, decides whether a call without one is admitted. A token is reused for GATE_TOKEN_REUSE_S, so a
    polling loop mints once, not per request."""
    env = dict(os.environ) if env is None else env
    audience = next((a for b, a in GATE_AUDIENCES.items() if url == b or url.startswith(b + "/")), None)
    req_url, bearer = env.get("ACTIONS_ID_TOKEN_REQUEST_URL", ""), env.get("ACTIONS_ID_TOKEN_REQUEST_TOKEN", "")
    if audience is None or not req_url or not bearer:
        return {}
    cached = _GATE_TOKENS.get(audience)
    if cached and clock() - cached[0] < GATE_TOKEN_REUSE_S:
        return {"X-Gate-Authorization": f"Bearer {cached[1]}"}
    req = urllib.request.Request(req_url + ("&" if "?" in req_url else "?") + "audience=" + urllib.parse.quote(audience, safe=""),
                                 headers={"Authorization": f"bearer {bearer}", "Accept": "application/json"})
    try:
        with (opener or urllib.request.urlopen)(req, timeout=30) as r:
            value = json.loads(r.read().decode()).get("value")
    except Exception:  # noqa: BLE001 — best effort
        return {}
    if not (isinstance(value, str) and value.count(".") == 2):
        return {}
    _GATE_TOKENS[audience] = (clock(), value)
    return {"X-Gate-Authorization": f"Bearer {value}"}


def _http_get(url: str) -> tuple[int, str]:
    req = urllib.request.Request(url, headers={"Accept": "application/json", "User-Agent": "meshweaver-build-executor",
                                               **gate_headers(url)})
    try:
        with _OPENER.open(req, timeout=QUEUE_TIMEOUT_SECONDS) as r:
            return r.status, r.read(65536).decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, ""
    except (urllib.error.URLError, http.client.HTTPException, OSError, ValueError) as e:
        # a truncated chunked body (IncompleteRead) is a transport failure too — `actions`, never a crash
        return 0, type(e).__name__


def _http_post(url: str, payload: bytes, headers: dict) -> tuple[int, str]:
    req = urllib.request.Request(url, data=payload, headers={**headers, **gate_headers(url)}, method="POST")
    try:
        with _OPENER.open(req, timeout=POST_TIMEOUT_SECONDS) as r:
            return r.status, r.read(65536).decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        try:
            return e.code, e.read(65536).decode("utf-8", "replace")   # the inbox's own reason (`{"error": …}`)
        except (http.client.HTTPException, OSError, ValueError):
            return e.code, ""
    except (urllib.error.URLError, http.client.HTTPException, OSError, ValueError) as e:
        # a truncated chunked body (IncompleteRead) is a transport failure too — `actions`, never a crash
        return 0, type(e).__name__


def _routing() -> tuple[int, str]:
    return _http_get(ROUTING_URL)


MAX_LABELS = 100        # GitHub allows 100 labels on an issue or pull request
MAX_LABEL_LENGTH = 50   # and a label name of at most 50 characters


def parse_labels(raw: str) -> list:
    """`LABELS` (comma-separated, as ci-change-set.py --labels reads it) → the sorted, de-duplicated names. A name
    no GitHub label could have (too long, a control character) is malformed input — exit 2, never dropped quietly:
    a dropped `full-run` would narrow a host run the Actions legs run in full."""
    # A control character (C0, DEL, C1 — Unicode category Cc) is refused in the RAW value, before any trimming: a
    # stripped "full-run\n" would otherwise pass as "full-run" and an all-control value as no labels at all.
    if any(unicodedata.category(c) == "Cc" for c in (raw or "")):
        raise BadInput(f"LABELS carries a control character ({(raw or '')[:60]!r}) — no pull-request label name has one")
    names = sorted({n.strip() for n in (raw or "").split(",") if n.strip()})
    for n in names:
        if len(n) > MAX_LABEL_LENGTH:
            raise BadInput(f"LABELS carries {n[:60]!r}, which is not a pull-request label name")
    if len(names) > MAX_LABELS:
        raise BadInput(f"LABELS carries {len(names)} names — a pull request has at most {MAX_LABELS}")
    return names


def inputs_from_env(e: dict) -> Inputs:
    def num(name: str, default: int = 0) -> int:
        v = (e.get(name) or "").strip()
        if not v:
            return default
        if not v.isdigit():
            raise BadInput(f"{name} {v!r} is not a number")
        return int(v)
    pr = num("PR_NUMBER")
    return Inputs(queue_url=e.get("QUEUE_URL", "").strip(), secret=e.get("QUEUE_SECRET", ""), build_api=e.get("BUILD_API", "").strip(),
                  repo=e.get("REPO", "").strip(), sha=e.get("HEAD_SHA", "").strip().lower(), event=e.get("EVENT", "").strip(),
                  ref_name=e.get("REF_NAME", "").strip(), default_branch=(e.get("DEFAULT_BRANCH") or "main").strip(),
                  pr=pr or None, base_ref=e.get("BASE_REF", "").strip(), main_sha=e.get("MAIN_SHA", "").strip().lower(),
                  run_id=num("RUN_ID"), run_attempt=num("RUN_ATTEMPT", 1), run_url=e.get("RUN_URL", "").strip(),
                  requested_by=e.get("REQUESTED_BY", "").strip(), change_mode=e.get("CHANGE_MODE", "").strip(),
                  labels=parse_labels(e["LABELS"]) if "LABELS" in e else None,
                  channel=(e.get("CHANNEL") or "latest").strip(), stages_file=(e.get("STAGES_FILE") or STAGES_FILE).strip(),
                  lines_file=(e.get("LINES_FILE") or "").strip())


def emit(d: Decision, env: dict) -> None:
    for line in d.lines:
        print(line, flush=True)
    print(f"executor={d.executor} — {d.why}", flush=True)
    if env.get("GITHUB_OUTPUT"):
        with open(env["GITHUB_OUTPUT"], "a") as f:
            # stage-executors: {"<stage>": "host" | "host-forced"} — a consumer reads
            # `fromJSON(stage-executors)['<stage>'] || executor`, so an empty map is today's behaviour for every stage.
            f.write(f"executor={d.executor}\napi-url={d.api_url}\nstage-executors={json.dumps(d.stages, sort_keys=True, separators=(',', ':'))}\n"
                    f"channel={d.channel}\n")
            # route by line: the run's line, and per stage WHO PRODUCES its verdict — a required context prints
            # `fromJSON(verdict-sources)['<stage>'].why`, so every verdict says which executor produced it
            f.write(f"line={d.line}\nverdict-sources={json.dumps(d.sources, sort_keys=True, separators=(',', ':'), ensure_ascii=False)}\n")
    if env.get("GITHUB_STEP_SUMMARY"):
        with open(env["GITHUB_STEP_SUMMARY"], "a") as f:
            f.write(f"- 🏗️ Heavy legs: **{d.executor}** — {d.why.replace(chr(10), ' ')}\n")
            for s, src in d.sources.items():
                f.write(f"- {'🏗️' if src['executor'] == HOST else '↩️' if src['fallback'] else '⚙️'} `{s}` verdict: {src['why']}\n")
            if d.executor == HOST and d.page_url:
                f.write(f"- 📡 Live progress of the run (stage board, what is left, log tail): {d.page_url}\n")


def check_routing(path: str, lines_file: str = "") -> list:
    """Every problem with a routing decision FILE's per-line, per-stage declarations: a malformed table, a line key that
    is not a declared delivery line, or evidence below the bar. The committed .github/build-routing.json must answer
    [] — a declaration the executor would refuse at run time is refused at review instead. `lines_file` defaults to
    the routing file's sibling delivery-lines.json; an explicitly named one must exist. Pure but for the reads."""
    try:
        with open(path) as fh:
            doc = json.load(fh)
    except (OSError, ValueError) as e:
        return [f"{path} is unreadable ({type(e).__name__})"]
    if not isinstance(doc, dict):
        return [f"{path} is not a JSON object"]
    table = doc.get("equivalentStages", {})
    if not isinstance(table, dict):
        return ["equivalentStages is not an object {repository: {line: {stage: evidence}}}"]
    # route by line: every line key must be a DECLARED delivery line (the sibling .github/delivery-lines.json, when it is
    # there), so a typo or a retired line never sits in the file routing nothing while it reads as a decision
    lines_path = lines_file or os.path.join(os.path.dirname(os.path.abspath(path)), "delivery-lines.json")
    declared_lines: Optional[set] = None
    if os.path.isfile(lines_path):
        try:
            with open(lines_path) as fh:
                ldoc = json.load(fh)
            declared_lines = {l["branch"] for l in ldoc.get("lines", []) if isinstance(l, dict) and isinstance(l.get("branch"), str)}
        except (OSError, ValueError, AttributeError) as e:
            return [f"{lines_path} is unreadable ({type(e).__name__}) — the line keys cannot be checked"]
    elif lines_file:
        return [f"{lines_file} is absent — the line keys cannot be checked"]
    problems = []
    forced = doc.get("hostForced") if isinstance(doc.get("hostForced"), list) else []
    for repo, per_line in table.items():
        if not isinstance(per_line, dict):
            problems.append(f"equivalentStages.{repo} is not an object {{line: {{stage: evidence}}}}")
            continue
        if repo not in forced:
            problems.append(f"equivalentStages.{repo}: the repository is not in hostForced, so the declaration routes nothing")
        for line, entries in per_line.items():
            if declared_lines is not None and line not in declared_lines:
                problems.append(f"equivalentStages.{repo}.{line}: '{line}' is not a delivery line declared in {lines_path} "
                                f"(declared: {', '.join(sorted(declared_lines)) or 'none'}) — evidence is declared per line (route by line)")
                continue
            if not isinstance(entries, dict) or (entries and all(k in ("comparable", "disagreements", "report") for k in entries)):
                problems.append(f"equivalentStages.{repo}.{line} is not an object {{stage: evidence}} — evidence is declared per "
                                f"line: equivalentStages.<repository>.<line>.<stage>")
                continue
            for stage, evidence in entries.items():
                if p := evidence_problem(evidence):
                    problems.append(f"equivalentStages.{repo}.{line}.{stage}: {p}")
    return problems


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--self-test", action="store_true")
    ap.add_argument("--check-routing", metavar="FILE",
                    help="refuse a routing decision whose per-line, per-stage equivalence declarations do not meet the parity bar "
                         "or name an undeclared line (exit 1)")
    ap.add_argument("--lines", metavar="FILE", default="",
                    help="with --check-routing: the delivery lines the line keys must name (default: the routing file's sibling delivery-lines.json)")
    ap.add_argument("--route-only", action="store_true",
                    help="answer only whether this pull request is HOST-FORCED (policy build-server-routes-all-ci — SHADOW until "
                         "parity): queues nothing and exits 0 either way; the owed gap is printed as warnings")
    a = ap.parse_args(argv)
    if a.self_test:
        return self_test()
    if a.check_routing:
        problems = check_routing(a.check_routing, a.lines)
        for p in problems:
            print(f"::error title=Per-stage equivalence::{p}")
        if not problems:
            print(f"✓ {a.check_routing}: every per-line, per-stage equivalence declaration names a declared line and meets the bar "
                  f"(≥ {MIN_PARITY_PAIRS} comparable, 0 disagreements, a report)")
        return 1 if problems else 0
    try:
        d = decide(inputs_from_env(dict(os.environ)), _http_get, _http_post, _routing, route_only=a.route_only)
    except BadInput as e:
        print(f"::error title=Build executor::{e}")
        return 2
    emit(d, dict(os.environ))
    return 0


def self_test() -> int:
    import tempfile
    failures: list[str] = []

    def check(name: str, ok: bool, detail: object = "") -> None:
        if not ok:
            failures.append(f"{name}: {detail}")

    tmp = tempfile.mkdtemp(prefix="build-executor-")
    stages = os.path.join(tmp, "build-stages.json")
    with open(stages, "w") as fh:
        json.dump({"ciEquivalent": True, "stages": [{"name": "compile-check"}, {"name": "gate"}]}, fh)
    not_equivalent = os.path.join(tmp, "probe-only.json")
    with open(not_equivalent, "w") as fh:
        json.dump({"stages": [{"name": "compile-check"}, {"name": "gate"}]}, fh)
    claims_with_debt = os.path.join(tmp, "claims-with-debt.json")
    with open(claims_with_debt, "w") as fh:
        json.dump({"ciEquivalent": True, "owes": ["the in-mesh lane"], "stages": [{"name": "gate"}]}, fh)
    claims_bad_owes = os.path.join(tmp, "claims-bad-owes.json")
    with open(claims_bad_owes, "w") as fh:
        json.dump({"ciEquivalent": True, "owes": "nothing", "stages": [{"name": "gate"}]}, fh)
    claims_paid = os.path.join(tmp, "claims-paid.json")
    with open(claims_paid, "w") as fh:
        json.dump({"ciEquivalent": True, "owes": [], "stages": [{"name": "gate"}]}, fh)
    base = Inputs(queue_url="https://control.example.com/api/hooks/Hosting/PlatformBuilds", secret="s3cret",
                  repo="Systemorph/MeshWeaver.Plugins", sha="a" * 40, event="pull_request", ref_name="feat/x", pr=7,
                  base_ref="main", main_sha="b" * 40, run_id=42, run_attempt=1, run_url="https://github.com/r/1",
                  requested_by="octo", stages_file=stages)

    def with_(**kw) -> Inputs:
        return Inputs(**{**base.__dict__, **kw})

    # 🔐 the incoming gate's token: minted only for a URL behind the gate, only when the job may, never raising
    class _R:
        def __init__(self, b): self.b = b
        def __enter__(self): return self
        def __exit__(self, *a): return False
        def read(self): return self.b
    minted: list = []

    def _mint(req, timeout):
        minted.append(req.full_url)
        return _R(b'{"value":"h.p.s"}')
    oidc_env = {"ACTIONS_ID_TOKEN_REQUEST_URL": "https://token.example/t?x=1", "ACTIONS_ID_TOKEN_REQUEST_TOKEN": "r"}
    gh = gate_headers("https://hooks.meshweaver.cloud/control/api/builds/queue?channel=latest", oidc_env, _mint)
    check("gate token minted for the gate", gh == {"X-Gate-Authorization": "Bearer h.p.s"}
          and minted and minted[-1].endswith("audience=https%3A%2F%2Fcontrol.systemorph.com"), (gh, minted))
    check("no gate token off the gate", gate_headers("https://control.example.com/api/builds/queue", oidc_env, _mint) == {}
          and len(minted) == 1, minted)
    check("a poll reuses the token", gate_headers("https://hooks.meshweaver.cloud/control/api/builds/queue", oidc_env, _mint)
          == gh and len(minted) == 1, minted)
    _GATE_TOKENS.clear()
    later = [0.0]
    gate_headers("https://hooks.meshweaver.cloud/control/x", oidc_env, _mint, clock=lambda: later[0])
    later[0] += GATE_TOKEN_REUSE_S
    gate_headers("https://hooks.meshweaver.cloud/control/x", oidc_env, _mint, clock=lambda: later[0])
    check("an old token is minted afresh", len(minted) == 3, minted)
    _GATE_TOKENS.clear()
    check("no gate token without id-token: write", gate_headers("https://hooks.meshweaver.cloud/control/x", {}, _mint) == {})

    def _refuse(req, timeout):
        raise OSError("403")
    check("a refused mint is no header", gate_headers("https://hooks.meshweaver.cloud/control/x", oidc_env, _refuse) == {})

    calls: list[tuple] = []

    def get_answer(status: int, body: object) -> Get:
        def g(url: str) -> tuple[int, str]:
            calls.append(("GET", url))
            return status, body if isinstance(body, str) else json.dumps(body)
        return g

    def post_answer(status: int, body: object) -> Post:
        def p(url: str, payload: bytes, headers: dict) -> tuple[int, str]:
            calls.append(("POST", url, payload, headers))
            return status, body if isinstance(body, str) else json.dumps(body)
        return p

    host_q = get_answer(200, {"channel": "latest", "claimable": 0, "running": 0, "demand": 0, "executor": "host"})
    ok_post = post_answer(202, {"signature": "verified"})

    # 1. host: the instance says host, the request is queued and verified
    calls.clear()
    d = decide(base, host_q, ok_post)
    check("host/answered", d.executor == HOST and d.api_url == "https://control.example.com/api/builds", d)
    check("host/asks for this repository on this channel", calls[0][1] == "https://control.example.com/api/builds/queue?channel=latest&repo=MeshWeaver.Plugins", calls)
    payload, headers = calls[1][2], calls[1][3]
    check("host/the request is signed with the pair's secret", headers["X-Hub-Signature-256"] == sign("s3cret", payload), headers)
    body = json.loads(payload)
    check("host/the request is a build-request for the head, with the run id the follower's OIDC binds to",
          body["event"] == "build-request" and body["sha"] == "a" * 40 and body["repo"] == "MeshWeaver.Plugins" and body["runId"] == 42, body)
    check("host/the request carries the admission's answer `host` (the instance projects real verdicts)", body.get("executor") == HOST, body)
    check("host/a PR request names the PR and the ADMISSION's main as its base (one merged tree)",
          body["ref"] == {"kind": "pullRequest", "name": "feat/x", "number": 7, "baseRef": "main", "baseSha": "b" * 40} and body["isTrunk"] is False, body)
    # 2. trunk: a push to main is trunk; a push elsewhere is not
    for ev, ref in (("workflow_dispatch", "feat/y"), ("push", "feat/y"), ("merge_group", "main"), ("schedule", "release")):
        calls.clear()
        d = decide(with_(event=ev, ref_name=ref, pr=None), host_q, ok_post)
        check(f"event/{ev} on {ref} stays on actions and asks nothing", d.executor == ACTIONS and "neither a pull request nor trunk" in d.why and calls == [], (d, calls))
    for ev in ("push", "schedule", "workflow_dispatch"):
        d = decide(with_(event=ev, ref_name="main", pr=None), host_q, ok_post)
        check(f"event/{ev} on main (trunk) may run on the host", d.executor == HOST, d)
    tb = request_body(with_(event="push", ref_name="main", pr=None))
    check("trunk/a push to main", tb["isTrunk"] is True and tb["ref"] == {"kind": "branch", "name": "main"}, tb)
    check("trunk/a push to a branch is not trunk", request_body(with_(event="push", ref_name="feat/y", pr=None))["isTrunk"] is False)
    check("trunk/a merge group is not trunk", request_body(with_(event="merge_group", ref_name="main", pr=None))["isTrunk"] is False)
    # 2b. labels: the admission's live labels ride the request, so a host classifies with what Actions classifies with
    check("labels/no LABELS handed → the request carries no `labels` key (the host is told it was not told)",
          "labels" not in request_body(base), request_body(base))
    lb = request_body(with_(labels=parse_labels("tests-before-review, full-run,,full-run")))
    check("labels/the live labels ride the request, sorted and de-duplicated", lb.get("labels") == ["full-run", "tests-before-review"], lb)
    check("labels/an EMPTY label set is carried as [] — known to be none, never unknown",
          request_body(with_(labels=parse_labels(""))).get("labels") == [], request_body(with_(labels=parse_labels(""))))
    e0 = {"HEAD_SHA": "a" * 40, "EVENT": "pull_request", "PR_NUMBER": "7"}
    check("labels/env without LABELS reads as unknown (None)", inputs_from_env(e0).labels is None)
    check("labels/env LABELS=\"\" reads as none ([])", inputs_from_env({**e0, "LABELS": ""}).labels == [])
    check("labels/env LABELS reads the comma-separated names", inputs_from_env({**e0, "LABELS": "full-run,ci"}).labels == ["ci", "full-run"])
    for bad in ("x" * 51, "a\nb", "full-run\n", "\n", "\t", "full-\x7frun", "full-\x85run", ",".join(f"l{n}" for n in range(101))):
        try:
            parse_labels(bad)
            check(f"labels/{bad[:12]!r} is refused as malformed", False, "accepted")
        except BadInput:
            pass
    # 3. every failure answers actions, said
    cases = [
        ("no stages declared", with_(stages_file=os.path.join(tmp, "absent.json")), host_q, ok_post, "declares no stages", False),
        ("stages that do not claim CI equivalence", with_(stages_file=not_equivalent), host_q, ok_post, "does not claim CI equivalence", False),
        ("a claim with an open debt is void", with_(stages_file=claims_with_debt), host_q, ok_post, "still owes 1 item", False),
        ("a claim beside a malformed owes is void", with_(stages_file=claims_bad_owes), host_q, ok_post, "malformed `owes`", False),
        ("no build API", with_(queue_url="", build_api=""), host_q, ok_post, "no build API", False),
        ("plain-http API refused", with_(build_api="http://control.example.com/api/builds", queue_url=""), host_q, ok_post, "no build API", False),
        ("credentials in the URL refused", with_(build_api="https://user@control.example.com/api/builds"), host_q, ok_post, "no build API", False),
        ("queue unreachable", base, get_answer(0, "URLError"), ok_post, "did not answer", True),
        ("queue 503", base, get_answer(503, ""), ok_post, "HTTP 503", True),
        ("queue not JSON", base, get_answer(200, "<html>"), ok_post, "not JSON", True),
        ("an older instance names no executor", base, get_answer(200, {"channel": "latest", "demand": 0}), ok_post, "names no executor", True),
        ("the instance says actions", base, get_answer(200, {"executor": "actions"}), ok_post, "executes MeshWeaver.Plugins on actions", False),
        ("an unknown executor is actions", base, get_answer(200, {"executor": "ftp"}), ok_post, "on ftp", False),
        ("no webhook pair", with_(secret=""), host_q, ok_post, "no webhook pair", True),
        ("request refused", base, host_q, post_answer(401, ""), "HTTP 401", True),
        ("request transport failure", base, host_q, post_answer(0, "TimeoutError"), "transport", True),
        ("signature not verified", base, host_q, post_answer(202, {"signature": "unsigned"}), "did not verify", True),
        ("an http inbox is never signed to, even with an https API",
         with_(build_api="https://control.example.com/api/builds", queue_url="http://inbox.example.com/api/hooks/Hosting/PlatformBuilds"),
         host_q, ok_post, "not an https URL", True),
        ("an inbox with credentials in its URL", with_(build_api="https://control.example.com/api/builds",
         queue_url="https://u:p@control.example.com/api/hooks/Hosting/PlatformBuilds"), host_q, ok_post, "not an https URL", True),
        ("a non-latest channel is never queued where the instance does not route it", with_(channel="stable"), host_q, ok_post,
         "does not declare routesRequestChannel", True),
        ("empty inbox answer", base, host_q, post_answer(200, ""), "did not verify", True),
    ]
    for name, inp, g, p, phrase, warned in cases:
        calls.clear()
        d = decide(inp, g, p)
        check(f"actions/{name}", d.executor == ACTIONS and phrase in d.why, d)
        check(f"actions/{name}: {'warned' if warned else 'deliberate, no warning'}", bool(d.lines) == warned and all("::warning" in l for l in d.lines), d.lines)
    calls.clear()
    decide(with_(stages_file=os.path.join(tmp, "absent.json")), host_q, ok_post)
    check("actions/a repository with no stages asks nothing and queues nothing", calls == [], calls)
    calls.clear()
    decide(with_(stages_file=claims_with_debt), host_q, ok_post)
    check("actions/a claim with an open debt asks nothing and queues nothing", calls == [], calls)
    calls.clear()
    d = decide(with_(stages_file=claims_paid), host_q, ok_post)
    check("host/a claim whose debt is paid (owes: []) is routed", d.executor == HOST, d)
    for inp in (with_(build_api="https://control.example.com/api/builds", queue_url="http://inbox.example.com/x"), with_(channel="stable")):
        calls.clear()
        decide(inp, host_q, ok_post)
        check("actions/an unsafe inbox or a non-latest channel POSTs nothing", not any(c[0] == "POST" for c in calls), calls)
    calls.clear()
    decide(base, get_answer(200, {"executor": "actions"}), ok_post)
    check("actions/an actions answer queues nothing", [c[0] for c in calls] == ["GET"], calls)
    # 3b. malformed URLs are unsafe (actions), never an exception
    for inp in (with_(build_api="https://[invalid"), with_(build_api="", queue_url="https://[invalid/api/hooks/x"),
                with_(build_api="https://control.example.com:99999/api/builds")):
        d = decide(inp, host_q, ok_post)
        check(f"url/malformed {inp.build_api or inp.queue_url!r} is actions", d.executor == ACTIONS and "no build API" in d.why, d)
    d = decide(with_(build_api="https://control.example.com/api/builds", queue_url="https://[invalid/x"), host_q, ok_post)
    check("url/a malformed inbox is actions, never signed to", d.executor == ACTIONS and "not an https URL" in d.why, d)
    # 3c. the real transport: a redirect is answered (not followed); a truncated body is a transport failure
    import threading
    from http.server import BaseHTTPRequestHandler, HTTPServer

    class H(BaseHTTPRequestHandler):
        def log_message(self, *a):
            pass

        def do_GET(self):
            if self.path.startswith("/trunc"):
                self.send_response(200); self.send_header("Transfer-Encoding", "chunked"); self.end_headers()
                self.wfile.write(b"ff\r\n{\"executor\"")   # promises 255 bytes, sends 11, closes
                self.wfile.flush(); self.close_connection = True
                return
            self.send_response(302); self.send_header("Location", "http://evil.example.com/verified"); self.end_headers()

        do_POST = do_GET

    srv = HTTPServer(("127.0.0.1", 0), H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    base_url = f"http://127.0.0.1:{srv.server_address[1]}"
    st, _ = _http_get(base_url + "/redirect")
    check("transport/a GET redirect is answered as its status, not followed", st == 302, st)
    st, _ = _http_post(base_url + "/redirect", b"{}", {"Content-Type": "application/json"})
    check("transport/a POST redirect is answered as its status, not followed", st == 302, st)
    st, why = _http_get(base_url + "/trunc")
    check("transport/a truncated body is a transport failure", st == 0 and why, (st, why))
    srv.shutdown()
    # 4. the override wins over the derived base
    d = decide(with_(build_api="https://ops.example.com/api/builds/"), host_q, ok_post)
    check("api/the explicit base wins, trailing slash dropped", d.api_url == "https://ops.example.com/api/builds", d)
    gated = with_(build_api="", queue_url="https://hooks.meshweaver.cloud/control/api/hooks/Hosting/PlatformBuilds")
    check("api/an inbox behind the gate's proxy target keeps its base path",
          api_url_of(gated) == "https://hooks.meshweaver.cloud/control/api/builds", api_url_of(gated))
    check("api/an inbox URL that is not under /api/hooks/ derives no API",
          api_url_of(with_(build_api="", queue_url="https://ops.example.com/x")) == "")
    # 5. malformed inputs are refused, never guessed
    for bad in (with_(sha="abc"), with_(channel="Latest Channel")):  # malformed, not merely non-latest
        try:
            decide(bad, host_q, ok_post)
            check("input/refused", False, bad)
        except BadInput:
            pass
    try:
        inputs_from_env({"RUN_ID": "12x", "HEAD_SHA": "a" * 40})
        check("input/a non-numeric run id is refused", False)
    except BadInput:
        pass
    # 5b. HOST-FORCED (policy build-server-routes-all-ci): SHADOW while the stages owe parity — queued on the host,
    # the legs run on Actions and carry the verdict, the debt is named as warnings (never an error)
    owing = os.path.join(tmp, "owing.json")
    with open(owing, "w") as fh:
        json.dump({"owes": ["modules: not built on the host"], "stages": [{"name": "compile-check"}, {"name": "gate"}]}, fh)
    route = lambda *repos: (lambda: (200, json.dumps({"policy": ROUTING_POLICY, "hostForced": list(repos)})))
    calls.clear()
    d = decide(with_(stages_file=owing), host_q, ok_post, route("MeshWeaver.Plugins"))
    check("forced/an owing repository the owner routed answers host-forced, never actions or host",
          d.executor == HOST_FORCED and "modules: not built on the host" in d.why and ROUTING_POLICY in d.why, d)
    check("forced/its stages are still queued on the host (traffic goes there)", [c[0] for c in calls] == ["GET", "POST"], calls)
    fb = json.loads(calls[1][2]) if len(calls) > 1 else {}
    check("forced/the request carries the admission's answer `host-forced` (the instance projects SHADOW checks as neutral)",
          fb.get("executor") == HOST_FORCED, fb)
    check("forced/each owed item is a ::warning annotation (shadow: named, never a red)",
          any(l.startswith("::warning title=Owed") and "modules" in l for l in d.lines), d.lines)
    check("forced/shadow prints NO ::error line — the required verdict is the Actions legs'", not any(l.startswith("::error") for l in d.lines), d.lines)
    calls.clear()
    d = decide(with_(stages_file=os.path.join(tmp, "absent.json")), host_q, ok_post, route("MeshWeaver.Plugins"))
    check("forced/a repository with NO stages is host-forced too, owing everything, and queues nothing",
          d.executor == HOST_FORCED and "no host stages" in d.why and [c[0] for c in calls] == ["GET"], (d, calls))
    d = decide(with_(stages_file=owing), host_q, ok_post, route("MeshWeaver.Education"))
    check("forced/negative control: a repository NOT on the list stays on actions", d.executor == ACTIONS, d)
    d = decide(with_(stages_file=owing), get_answer(200, {"executor": "actions"}), ok_post, route("MeshWeaver.Plugins"))
    check("forced/the instance must still say host (HostRepos) — else actions", d.executor == ACTIONS, d)
    d = decide(with_(stages_file=owing, event="push", ref_name="main", pr=None), host_q, ok_post, route("MeshWeaver.Plugins"))
    check("forced/a TRUNK run is never forced (main's CD keeps sealing the sets that carry host fixes)", d.executor == ACTIONS, d)
    for bad in ((404, ""), (0, "URLError"), (200, "<html>"), (200, json.dumps({"hostForced": "MeshWeaver.Plugins"}))):
        d = decide(with_(stages_file=owing), host_q, ok_post, lambda b=bad: b)
        check(f"forced/an unreadable routing decision {bad[0]} is NOT forced (legs run on Actions — a real verdict)", d.executor == ACTIONS, d)
    d = decide(with_(stages_file=stages), host_q, ok_post, route("MeshWeaver.Plugins"))
    check("forced/a repository that CLAIMS equivalence is plain host, routing list or not", d.executor == HOST, d)
    calls.clear()
    d = decide(with_(stages_file=stages), host_q, ok_post, route("MeshWeaver.Plugins"), route_only=True)
    check("forced/route-only on a CLAIMING repository is never forced", d.executor == ACTIONS, d)
    calls.clear()
    d = decide(with_(stages_file=owing), host_q, ok_post, route("MeshWeaver.Plugins"), route_only=True)
    check("forced/route-only on a forced, owing repository is host-forced and POSTs nothing", d.executor == HOST_FORCED and not any(c[0] == "POST" for c in calls), (d, calls))
    check("forced/route-only prints the debt as warnings, never an error", d.lines and not any(l.startswith("::error") for l in d.lines), d.lines)
    d = decide(with_(stages_file=stages), host_q, ok_post, route("MeshWeaver.Education"), route_only=True)
    check("forced/route-only on an unlisted repository is actions", d.executor == ACTIONS, d)
    # 5b'. PER-STAGE EQUIVALENCE (policy per-stage-ci-equivalence): a declared, evidenced stage of a host-forced
    # repository carries the host's verdict; every other stage stays in shadow. All fakes — no network.
    # 🧵 ROUTE BY LINE (#5577): evidence is declared per delivery line; these cases run a pull request onto main3 (the
    # v3 line, build-latest3) on an instance that routes the request's channel and declares a host serving it.
    proven = {"comparable": 23, "disagreements": 0, "report": "build-parity-report.py 2026-10-30"}
    eq_lines = os.path.join(tmp, "eq-delivery-lines.json")
    with open(eq_lines, "w") as fh:
        json.dump({"lines": [{"branch": "main", "buildHostChannel": "latest4"}, {"branch": "main3", "buildHostChannel": "latest3"}]}, fh)
    served_q = get_answer(200, {"channel": "latest3", "executor": "host", "routesRequestChannel": True, "channelServed": True})

    def L(**kw) -> Inputs:
        return with_(**{"stages_file": owing, "lines_file": eq_lines, "base_ref": "main3", **kw})

    def route_raw(eq: object, *repos):
        return lambda: (200, json.dumps({"policy": ROUTING_POLICY, "hostForced": list(repos) or ["MeshWeaver.Plugins"], "equivalentStages": eq}))

    def route_eq(eq: dict, *repos, line: str = "main3"):
        # {repo: {stage: evidence}} declared under ONE line: {repo: {line: {stage: evidence}}}
        return route_raw({repo: {line: stages} for repo, stages in eq.items()}, *repos)
    calls.clear()
    d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"compile-check": proven}}))
    check("stage/a declared, evidenced FIRST stage is carried by the host; the rest stay in shadow",
          d.executor == HOST_FORCED and d.stages == {"compile-check": HOST, "gate": HOST_FORCED}, d)
    check("stage/... and says so as a notice", any("Stage on the build host" in l and "compile-check" in l for l in d.lines), d.lines)
    for label, ev, phrase in (("19 pairs", {**proven, "comparable": 19}, "at least 20"),
                              ("one disagreement", {**proven, "disagreements": 1}, "ZERO disagreements"),
                              ("no report", {**proven, "report": ""}, "names no report"),
                              ("a bool for a count", {**proven, "comparable": True}, "at least 20"),
                              ("not an object", "proven", "not an object")):
        d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"compile-check": ev}}))
        check(f"stage/NEGATIVE: evidence with {label} is refused — the stage stays in shadow",
              d.stages == {"compile-check": HOST_FORCED, "gate": HOST_FORCED} and any(phrase in l for l in d.lines), (d.stages, d.lines))
    withholding = os.path.join(tmp, "withholding.json")
    with open(withholding, "w") as fh:
        json.dump({"owes": ["x"], "stages": [{"name": "compile-check", "withholds": ["src/Cosmos.Test (needs docker)"]}, {"name": "gate"}]}, fh)
    d = decide(L(stages_file=withholding), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"compile-check": proven}}))
    check("stage/NEGATIVE: a proven stage that WITHHOLDS suites on the host stays in shadow, said (only Actions runs them)",
          d.stages == {"compile-check": HOST_FORCED, "gate": HOST_FORCED} and any("withholds 1 suite" in l and "Cosmos.Test" in l for l in d.lines), (d.stages, d.lines))
    check("stage/withholds are read per stage; a malformed declaration withholds something",
          stage_withholds(withholding) == {"compile-check": ["src/Cosmos.Test (needs docker)"]} and stage_withholds(owing) == {}
          and stage_withholds(os.path.join(tmp, "absent.json")) == {}, stage_withholds(withholding))
    with open(withholding, "w") as fh:
        json.dump({"stages": [{"name": "compile-check", "withholds": "docker"}, {"name": "gate", "withholds": [1]}]}, fh)
    check("stage/a malformed withholds is read as withholding (never routed on it)",
          stage_withholds(withholding) == {"compile-check": ["(malformed withholds)"], "gate": ["(malformed withholds)"]}, stage_withholds(withholding))
    with open(withholding, "w") as fh:
        json.dump({"stages": [{"name": "compile-check", "withholds": None}, {"name": "gate", "withholds": []}, {"name": "x"}]}, fh)
    check("stage/an explicit null withholds is malformed (withholding); an empty list or an absent key withholds nothing",
          stage_withholds(withholding) == {"compile-check": ["(malformed withholds)"]}, stage_withholds(withholding))
    equiv_held = os.path.join(tmp, "equiv-held.json")
    with open(equiv_held, "w") as fh:
        json.dump({"ciEquivalent": True, "owes": [], "stages": [{"name": "compile-check"}, {"name": "portal-hosts", "withholds": ["src/Cosmos.Test (needs docker)"]}]}, fh)
    names_h, why_h = declared_stages(equiv_held)
    check("stage/NEGATIVE: a repository-wide ciEquivalent claim is VOID while a stage withholds suites (no route to the host)",
          names_h == [] and "withholds 1 suite" in why_h and "Cosmos.Test" in why_h, (names_h, why_h))
    with open(equiv_held, "w") as fh:
        json.dump({"ciEquivalent": True, "owes": [], "stages": [{"name": "compile-check"}, {"name": "portal-hosts", "withholds": []}]}, fh)
    with open(equiv_held, "w") as fh:
        json.dump({"ciEquivalent": True, "owes": [], "stages": [{"name": "compile-check"}, {"name": "portal-hosts", "withholds": ["src/Cosmos.Test (needs docker)"]}]}, fh)
    d = decide(with_(stages_file=equiv_held), served_q, ok_post, route("MeshWeaver.Plugins"))
    check("stage/NEGATIVE: a claiming repository whose stage withholds is NOT routed to the host (no stage carries a host verdict)",
          d.executor != HOST and all(v != HOST for v in (d.stages or {}).values()), (d.executor, d.stages))
    with open(equiv_held, "w") as fh:
        json.dump({"ciEquivalent": True, "owes": [], "stages": [{"name": "compile-check"}, {"name": "portal-hosts", "withholds": []}]}, fh)
    check("stage/an empty withholds does not void the claim", declared_stages(equiv_held)[0] == ["compile-check", "portal-hosts"], declared_stages(equiv_held))
    d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"gate": proven}}))
    check("stage/NEGATIVE: a later stage behind an unproven one stays in shadow (the host runs fail-fast)",
          d.stages == {"compile-check": HOST_FORCED, "gate": HOST_FORCED} and any("fail-fast" in l for l in d.lines), (d.stages, d.lines))
    d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"compile-check": proven, "gate": proven}}))
    check("stage/both proven in order: both carried by the host", d.stages == {"compile-check": HOST, "gate": HOST}, d.stages)
    d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"portal-hosts": proven}}))
    check("stage/a declaration for a stage the repository does not declare is ignored, said",
          all(v == HOST_FORCED for v in d.stages.values()) and any("does not declare" in l for l in d.lines), (d.stages, d.lines))
    d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Education": {"compile-check": proven}}))
    check("stage/NEGATIVE: another repository's declaration routes nothing here", d.stages == {"compile-check": HOST_FORCED, "gate": HOST_FORCED}, d.stages)
    d = decide(L(), served_q, post_answer(202, {"signature": "unsigned"}), route_eq({"MeshWeaver.Plugins": {"compile-check": proven}}))
    check("stage/NEGATIVE: a run the host never verifiably received carries NO host stage (its context would wait on nothing)",
          d.stages == {"compile-check": HOST_FORCED, "gate": HOST_FORCED}
          and any(l.startswith("::warning title=Fallback to GitHub Actions::compile-check") and "NOT queued" in l for l in d.lines)
          and d.fallbacks.keys() == {"compile-check"}, (d.stages, d.lines))
    d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"compile-check": proven}}), route_only=True)
    check("stage/route-only queues nothing, so no stage is carried by the host", all(v == HOST_FORCED for v in d.stages.values()), d.stages)
    d = decide(with_(stages_file=owing, event="push", ref_name="main", pr=None), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"compile-check": proven}}))
    check("stage/a trunk run is never forced, so no stage moves", d.executor == ACTIONS and d.stages == {}, d)
    d = decide(L(), served_q, ok_post, lambda: (200, json.dumps({"hostForced": ["MeshWeaver.Plugins"], "equivalentStages": []})))
    check("stage/a malformed equivalentStages routes no stage, said", all(v == HOST_FORCED for v in d.stages.values()) and any("not an object" in l for l in d.lines), d.lines)
    # 5b''. 🧵 ROUTE BY LINE: the evidence of one line never moves another; a run that names no line moves nothing; Actions
    # is the FALLBACK — said by stage, with line, channel and reason — whenever the line's host cannot take the run.
    v3_only = route_eq({"MeshWeaver.Plugins": {"compile-check": proven, "gate": proven}}, line="main3")
    d = decide(L(), served_q, ok_post, v3_only)
    check("line-route/a v3 pull request on v3 evidence: both stages carried by build-latest3, said per stage",
          d.stages == {"compile-check": HOST, "gate": HOST} and d.line == "main3" and d.channel == "latest3"
          and d.fallbacks == {} and all(s["executor"] == HOST and "build-latest3" in s["why"] for s in d.sources.values()), (d.stages, d.sources))
    v4_q = get_answer(200, {"channel": "latest4", "executor": "host", "routesRequestChannel": True, "channelServed": True})
    d = decide(L(base_ref="main"), v4_q, ok_post, v3_only)
    check("line-route/NEGATIVE: v3 evidence never moves a v4 pull request — every stage stays in shadow, no fallback (nothing declared for v4)",
          d.stages == {"compile-check": HOST_FORCED, "gate": HOST_FORCED} and d.line == "main" and d.fallbacks == {}
          and all(s["executor"] == ACTIONS and not s["fallback"] for s in d.sources.values()), (d.stages, d.sources))
    d = decide(L(lines_file=""), host_q, ok_post, v3_only)
    check("line-route/NEGATIVE: a run that names NO line (no LINES_FILE) routes no stage, and says why",
          all(v == HOST_FORCED for v in d.stages.values()) and any("names no delivery line" in l for l in d.lines), (d.stages, d.lines))
    d = decide(L(), served_q, ok_post, route_raw({"MeshWeaver.Plugins": {"compile-check": proven}}))
    check("line-route/NEGATIVE: the per-REPOSITORY shape of before (a stage where a line belongs) routes nothing, said",
          all(v == HOST_FORCED for v in d.stages.values()) and any("is a stage where a line belongs" in l for l in d.lines), (d.stages, d.lines))
    for label, answer, phrase in (
            ("the instance declares no host serving the line's channel",
             {"executor": "host", "routesRequestChannel": True, "channelServed": False}, "channelServed: false"),
            ("the instance does not say whether a host serves it",
             {"executor": "host", "routesRequestChannel": True}, "does not say whether a build host serves"),
            ("the instance cannot queue the line's channel",
             {"executor": "host", "channelServed": True}, "routesRequestChannel")):
        d = decide(L(), get_answer(200, answer), ok_post, v3_only)
        check(f"line-route/FALLBACK when {label}: Actions carries both verdicts, said by stage with line, channel and reason",
              d.stages == {"compile-check": HOST_FORCED, "gate": HOST_FORCED} and set(d.fallbacks) == {"compile-check", "gate"}
              and sum(1 for l in d.lines if l.startswith("::warning title=Fallback to GitHub Actions::") and "line main3 (build-latest3)" in l and phrase in l) == 2
              and all(s["executor"] == ACTIONS and s["fallback"] and "FALLBACK" in s["why"] for s in d.sources.values()), (d.stages, d.fallbacks, d.lines))
        check(f"line-route/... and never an error (the Actions legs run; nothing is skipped): {label}", not any(l.startswith("::error") for l in d.lines), d.lines)
    for label, getter in (("the queue does not answer", get_answer(503, "")), ("the queue answer is not JSON", get_answer(200, "<html>"))):
        d = decide(L(), getter, ok_post, v3_only)
        check(f"line-route/FALLBACK when {label}: the run is on Actions and each declared stage says it fell back",
              d.executor == ACTIONS and set(d.fallbacks) == {"compile-check", "gate"}
              and any(l.startswith("::warning title=Fallback to GitHub Actions::gate") for l in d.lines), (d.executor, d.fallbacks, d.lines))
    d = decide(L(), get_answer(200, {"executor": "actions"}), ok_post, v3_only)
    check("line-route/the instance's switch to actions (the owner's rollback) still names the stages that lost their host verdict",
          d.executor == ACTIONS and set(d.fallbacks) == {"compile-check", "gate"}
          and not any(l.startswith("::warning title=Heavy legs on Actions") for l in d.lines), (d.fallbacks, d.lines))
    d = decide(L(), served_q, ok_post, v3_only, route_only=True)
    check("line-route/route-only names no fallback (it queues nothing by design)", d.fallbacks == {}, d.fallbacks)
    d = decide(L(), served_q, ok_post, route_eq({"MeshWeaver.Plugins": {"gate": proven}}))
    check("line-route/a stage NOT honoured (fail-fast) is shadow, never a fallback (it was never the host's)",
          d.fallbacks == {} and d.sources["gate"]["executor"] == ACTIONS and not d.sources["gate"]["fallback"], d.sources)
    # the plain-host route (a repository that CLAIMS ciEquivalent): a failure on a line channel is the fallback, by stage
    d = decide(L(stages_file=stages), get_answer(200, {"executor": "host", "routesRequestChannel": True, "channelServed": False}), ok_post)
    check("line-route/a CLAIMING repository whose line channel no host serves falls back to Actions, said by stage",
          d.executor == ACTIONS and set(d.fallbacks) == {"compile-check", "gate"} and "channelServed: false" in d.why, (d.executor, d.fallbacks))
    calls.clear()
    d = decide(L(stages_file=stages), served_q, ok_post)
    check("line-route/... and is host on a served line channel, its live page under the channel's node id",
          d.executor == HOST and d.page_url.endswith("a" * 40 + "-latest3") and d.fallbacks == {}, (d.executor, d.page_url))
    # a publishing run of a main branch never carries a line channel: not sent at all, on Actions, said
    trunk = dict(stages_file=stages, event="push", ref_name="main3", default_branch="main3", pr=None, base_ref="")
    calls.clear()
    d = decide(L(**trunk), served_q, ok_post)
    check("line-route/a PUBLISHING trunk run on a line channel is never sent: Actions carries it, said by stage",
          d.executor == ACTIONS and not any(c[0] == "POST" for c in calls) and "never carries a line channel" in d.why
          and set(d.fallbacks) == {"compile-check", "gate"}, (d.executor, d.why, calls))
    try:
        request_body(with_(event="push", ref_name="main", pr=None, channel="latest4"))
        check("line-route/request_body refuses to build that request", False)
    except BadInput as e:
        check("line-route/request_body refuses to build that request", "never carries a line channel" in str(e), str(e))
    shadow = request_body(with_(event="push", ref_name="main", pr=None, channel="latest4"), HOST_FORCED)
    check("line-route/negative control: a SHADOW trunk run keeps its line channel", shadow["isTrunk"] and shadow["channel"] == "latest4", shadow)
    calls.clear()
    d = decide(L(**{**trunk, "lines_file": ""}), host_q, ok_post)
    check("line-route/negative control: a publishing trunk run on `latest` is queued as before, naming no channel",
          d.executor == HOST and any(c[0] == "POST" for c in calls), (d.executor, d.why))
    d = decide(L(**{**trunk, "lines_file": ""}), host_q, post_answer(422, {"error": "Not admitted: because"}))
    check("answer/a refused request names the inbox's reason", d.executor == ACTIONS and "HTTP 422: Not admitted: because" in d.why, d.why)
    d = decide(with_(stages_file=stages), host_q, ok_post)
    check("line-route/negative control: a latest run needs no channelServed (an instance of before is unchanged)", d.executor == HOST, d)
    # review of #8418: the FORCED path exempts `latest` too — a line whose host channel is latest keeps its honoured
    # stages on an instance that predates channelServed (the same rule _decide_on_channel applies)
    latest_lines = os.path.join(tmp, "latest-delivery-lines.json")
    with open(latest_lines, "w") as fh:
        json.dump({"lines": [{"branch": "main3", "buildHostChannel": "latest"}]}, fh)
    d = decide(L(lines_file=latest_lines), host_q, ok_post, v3_only)
    check("line-route/a host-forced line on channel latest needs no channelServed: its proven stages stay on the host",
          d.channel == "latest" and d.stages == {"compile-check": HOST, "gate": HOST} and d.fallbacks == {}, (d.channel, d.stages, d.fallbacks))
    check("line-route/... and channel_unserved exempts latest, as channel_unroutable does",
          channel_unserved(with_(channel="latest"), {}) == "" and channel_unserved(with_(channel="latest3"), {}) != "", "")
    d = decide(L(base_ref="main"), v4_q, ok_post, v3_only)
    check("line-route/a run whose line has NO declaration while others do routes nothing, and NAMES its line",
          all(v == HOST_FORCED for v in d.stages.values()) and any("none for this run's line main" in l for l in d.lines), d.lines)
    d = decide(L(), served_q, ok_post, route_raw({"MeshWeaver.Plugins": {"portal-hosts": proven}}))
    check("line-route/NEGATIVE: a per-repository entry for a stage build-stages.json does not declare is said, never silently dropped",
          all(v == HOST_FORCED for v in d.stages.values()) and any("portal-hosts is a stage where a line belongs" in l for l in d.lines), d.lines)
    # The committed routing decision itself holds the bar (no entry that the executor would refuse).
    committed = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "build-routing.json")
    if os.path.isfile(committed):
        problems = check_routing(committed)
        check("routing/the committed .github/build-routing.json declares only evidence that meets the bar", problems == [], problems)
    bad_routing = os.path.join(tmp, "bad-routing.json")
    with open(bad_routing, "w") as fh:
        json.dump({"hostForced": ["X"], "equivalentStages": {"X": {"main3": {"gate": {"comparable": 3, "disagreements": 0, "report": "r"}}}}}, fh)
    check("routing/NEGATIVE: --check-routing refuses evidence below the bar",
          any("at least 20" in p for p in check_routing(bad_routing, eq_lines)), check_routing(bad_routing, eq_lines))
    for label, eq, phrase in (
            ("an undeclared line", {"X": {"main2": {"gate": proven}}}, "'main2' is not a delivery line"),
            ("the per-repository shape (evidence where a line belongs)", {"X": {"gate": proven}}, "'gate' is not a delivery line"),
            ("evidence directly under a line", {"X": {"main3": proven}}, "evidence is declared per line")):
        with open(bad_routing, "w") as fh:
            json.dump({"hostForced": ["X"], "equivalentStages": eq}, fh)
        check(f"routing/NEGATIVE: --check-routing refuses {label}", any(phrase in p for p in check_routing(bad_routing, eq_lines)), check_routing(bad_routing, eq_lines))
    with open(bad_routing, "w") as fh:
        json.dump({"hostForced": ["X"], "equivalentStages": {"X": {"main3": {"gate": proven}, "main": {}}}}, fh)
    check("routing/positive control: a proven stage under a declared line passes", check_routing(bad_routing, eq_lines) == [], check_routing(bad_routing, eq_lines))
    check("routing/an explicitly named lines file that is absent is refused",
          any("is absent" in p for p in check_routing(bad_routing, os.path.join(tmp, "nope.json"))), check_routing(bad_routing, os.path.join(tmp, "nope.json")))
    # 5c. wiring (core's own lane): SHADOW — on `host-forced` the Actions build runs and the required context is
    # judged on it, the debt is a warning; on plain `host` (a repository that claims parity) the Actions build is
    # replaced by the host's follow jobs (negative control: that route is unchanged).
    wf = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "workflows", "dotnet-test.yml")
    if os.path.isfile(wf):  # core's own tree; a satellite running the platform copy has no such lane
        sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
        import workflow_yaml  # noqa: PLC0415
        from pathlib import Path  # noqa: PLC0415
        doc = workflow_yaml.load(Path(wf))
        collect = workflow_yaml.job(doc, "collect-results", "dotnet-test.yml")
        steps = collect.get("steps") or []
        forced = [st for st in steps if "host-forced" in str(st.get("if", "")) or "host-forced" in str(st.get("run", ""))]
        check("wiring/Consolidate test results never FAILS on host-forced (shadow: the Actions legs carry the verdict)",
              not any("exit 1" in str(st.get("run", "")) for st in forced), [st.get("name") for st in forced])
        check("wiring/... and never re-asks the route (--route-only) to decide a red",
              not any("--route-only" in str(st.get("run", "")) for st in steps), [st.get("name") for st in steps if "--route-only" in str(st.get("run", ""))])
        check("wiring/... but NAMES the owed parity as a ::warning:: on host-forced",
              any("needs.admission.outputs.executor == 'host-forced'" in str(st.get("if", "")) and "::warning" in str(st.get("run", "")) for st in steps),
              [st.get("name") for st in forced])
        build_if = str(workflow_yaml.job(doc, "build", "dotnet-test.yml").get("if", ""))
        check("wiring/the Actions build RUNS on host-forced (no host-forced exclusion in its if)", "host-forced" not in build_if, build_if)
        check("wiring/negative control: the Actions build still does NOT run on plain `host` (a parity claim — the host IS the verdict)",
              "needs.admission.outputs.executor != 'host'" in build_if, build_if)
        for j in ("host-follow", "host-results", "host-build-outputs"):
            jif = str(workflow_yaml.job(doc, j, "dotnet-test.yml").get("if", ""))
            check(f"wiring/{j} runs ONLY on plain `host`, never on host-forced", "executor == 'host'" in jif and "host-forced" not in jif, jif)
        test_assert = [st for st in steps if "needs.test.result != 'success'" in str(st.get("if", ""))]
        check("wiring/the suites' assertion holds on every route but plain `host` (host-forced included)",
              len(test_assert) == 1 and "needs.admission.outputs.executor != 'host'" in str(test_assert[0].get("if", "")),
              [st.get("if") for st in test_assert])
    # 5d. wiring (the reusable lanes every satellite calls): no lane fails or skips its legs on host-forced
    lanes = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "workflows")
    for name in ("build-follow.yml", "node-repo-compile-check.yml", "node-repo-gate.yml", "node-repo-module-pack.yml", "build-host-publication.yml"):
        path = os.path.join(lanes, name)
        if not os.path.isfile(path):
            continue
        text = open(path, encoding="utf-8").read()
        check(f"wiring/{name} skips no job or step on host-forced (shadow runs the legs as `actions`)",
              "!= 'host-forced'" not in text, name)
        arm = [ln for ln in text.splitlines() if ln.strip().startswith("host-forced)") or ln.strip().startswith("actions|host-forced)")]
        check(f"wiring/{name} handles host-forced in its executor switch, and never with exit 1",
              arm and not any("exit 1" in ln for ln in arm), arm)
    # 5b. 🧵 THE LINE PICKS THE CHANNEL (policy major-lines-run-separately): core's delivery lines name each line's
    # build-host channel; a pull request runs on its BASE line's, a trunk run on its branch's.
    lines_doc = {"schema": 1, "defaultBranch": "main", "lines": [
        {"branch": "main", "buildHostChannel": "latest4"}, {"branch": "main3", "buildHostChannel": "latest3"}]}
    lines_file = os.path.join(tmp, "delivery-lines.json")
    with open(lines_file, "w") as fh:
        json.dump(lines_doc, fh)
    routes_q = get_answer(200, {"channel": "latest4", "executor": "host", "routesRequestChannel": True, "channelServed": True})
    core = with_(repo="Systemorph/MeshWeaver", lines_file=lines_file)
    for base_line, want in (("main", "latest4"), ("main3", "latest3")):
        calls.clear()
        d = decide(with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, base_ref=base_line), routes_q, ok_post)
        check(f"line/a pull request onto {base_line} is decided for {want}", d.channel == want and d.executor == HOST, d)
        check(f"line/onto {base_line}: the queue is asked for {want}", calls and f"channel={want}&" in calls[0][1], calls)
        sent = json.loads(calls[1][2]) if len(calls) > 1 else {}
        check(f"line/onto {base_line}: the build-request carries channel {want} and its base line",
              sent.get("channel") == want and sent.get("ref", {}).get("baseRef") == base_line, sent)
        check(f"line/onto {base_line}: the why names the line", f"line {base_line} runs on build-{want}" in d.why, d.why)
    check("line/the caller's CHANNEL never overrides the declared line's",
          decide(with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, base_ref="main3", channel="latest"), routes_q, ok_post).channel == "latest3")
    d = decide(with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, event="push", ref_name="main", pr=None), routes_q, ok_post)
    check("line/a publishing trunk push on main is decided for its line and stays on Actions: only latest publishes",
          d.channel == "latest4" and d.executor == ACTIONS and "never carries a line channel" in d.why, d)
    d = decide(with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, event="push", ref_name="feat/y", pr=None), routes_q, ok_post)
    check("line/a push to a non-line branch keeps its channel and stays on actions (never red)",
          d.channel == "latest" and d.executor == ACTIONS, d)
    for name, inp, phrase in (
            ("a pull request onto an UNDECLARED line is red, by name", with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, base_ref="feat/stack"),
             "base 'feat/stack' is not a delivery line"),
            ("a pull request with no base is red", with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, base_ref=""), "is not a delivery line"),
            ("an unreadable lines file is red", with_(lines_file=os.path.join(tmp, "absent-lines.json")), "is unreadable"),):
        calls.clear()
        try:
            decide(inp, routes_q, ok_post)
            check(f"line/{name}", False, "decided")
        except BadInput as e:
            check(f"line/{name}", phrase in str(e), str(e))
        check(f"line/{name}: nothing asked, nothing queued", calls == [], calls)
    no_channel = os.path.join(tmp, "lines-no-channel.json")
    with open(no_channel, "w") as fh:
        json.dump({"lines": [{"branch": "main"}]}, fh)
    try:
        decide(with_(lines_file=no_channel), routes_q, ok_post)
        check("line/a declared line with no buildHostChannel is red", False, "decided")
    except BadInput as e:
        check("line/a declared line with no buildHostChannel is red", "declares no build-host channel" in str(e), str(e))
    twice = os.path.join(tmp, "lines-twice.json")
    with open(twice, "w") as fh:
        json.dump({"lines": [{"branch": "main", "buildHostChannel": "latest4"},
                             {"branch": "main", "buildHostChannel": "latest3"}]}, fh)
    try:
        decide(with_(repo="Systemorph/MeshWeaver", lines_file=twice, base_ref="main"), routes_q, ok_post)
        check("line/a line declared twice is red (never the last entry's channel)", False, "decided")
    except BadInput as e:
        check("line/a line declared twice is red (never the last entry's channel)", "declares the line 'main' twice" in str(e), str(e))
    # NEGATIVE CONTROL: the same pull requests on an instance that does NOT declare routesRequestChannel are never queued
    # (it would put them on latest — the v3 host — which is exactly the measured NETSDK1045 / wrong-merge-base defect)
    for base_line in ("main", "main3"):
        calls.clear()
        d = decide(with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, base_ref=base_line), host_q, ok_post)
        check(f"line/negative control: onto {base_line} on a non-routing instance → actions, said, nothing POSTed",
              d.executor == ACTIONS and "routesRequestChannel" in d.why and d.lines and not any(c[0] == "POST" for c in calls), (d, calls))
    # host-forced (core's own route today): routed to the line's channel when the instance routes it, else named and not queued
    forced_core = route("MeshWeaver")
    calls.clear()
    d = decide(with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, stages_file=owing), routes_q, ok_post, forced_core)
    check("line/forced: a host-forced core pull request onto main is queued on latest4",
          d.executor == HOST_FORCED and d.channel == "latest4" and "queued on build-latest4" in d.why
          and json.loads(calls[1][2]).get("channel") == "latest4", (d, calls))
    calls.clear()
    d = decide(with_(repo="Systemorph/MeshWeaver", lines_file=lines_file, stages_file=owing), host_q, ok_post, forced_core)
    check("line/forced negative control: a non-routing instance gets NO request (not queued on the wrong host), said",
          d.executor == HOST_FORCED and "NOT queued on the host" in d.why and not any(c[0] == "POST" for c in calls), (d, calls))
    check("line/a latest request is byte-for-byte unchanged (no `channel` key)", "channel" not in request_body(base), request_body(base))
    check("line/env LINES_FILE reads", inputs_from_env({**e0, "LINES_FILE": " x.json "}).lines_file == "x.json")
    # POSITIVE CONTROL on the committed declaration: every core line names a channel, main the v4 one, main3 latest3
    committed = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "delivery-lines.json")
    if os.path.isfile(committed):
        for b, want in (("main", "latest4"), ("main3", "latest3")):
            got = resolve_line_channel(with_(repo="Systemorph/MeshWeaver", lines_file=committed, base_ref=b))[0].channel
            check(f"line/committed delivery-lines.json: {b} → {want}", got == want, got)
    # 6. outputs and summary
    out, summ = os.path.join(tmp, "out"), os.path.join(tmp, "summary")
    emit(Decision(HOST, "https://control.example.com/api/builds", "queued", [], run_page_url("https://control.example.com/api/builds", "MeshWeaver.Plugins", "a" * 40)),
         {"GITHUB_OUTPUT": out, "GITHUB_STEP_SUMMARY": summ})
    check("emit/outputs", open(out).read() == "executor=host\napi-url=https://control.example.com/api/builds\nstage-executors={}\nchannel=latest\n"
          "line=\nverdict-sources={}\n", open(out).read())
    # route by line: the run's line and WHO PRODUCES each stage's verdict are outputs a required context prints
    out3, summ3 = os.path.join(tmp, "out3"), os.path.join(tmp, "summary3")
    d = decide(L(), get_answer(200, {"executor": "host", "routesRequestChannel": True, "channelServed": False}), ok_post, v3_only)
    emit(d, {"GITHUB_OUTPUT": out3, "GITHUB_STEP_SUMMARY": summ3})
    written = dict(ln.split("=", 1) for ln in open(out3).read().splitlines())
    sources = json.loads(written.get("verdict-sources", "{}"))
    check("emit/line and verdict-sources are written, one line each, with the fallback named per stage",
          written.get("line") == "main3" and sources.get("gate", {}).get("fallback") is True
          and "FALLBACK" in sources.get("gate", {}).get("why", "") and len(open(out3).read().splitlines()) == 6, open(out3).read())
    check("emit/the summary says, per stage, which executor produces its verdict",
          "`gate` verdict: GitHub Actions, as the FALLBACK" in open(summ3).read() and "`compile-check` verdict:" in open(summ3).read(), open(summ3).read())
    out2 = os.path.join(tmp, "out2")
    emit(Decision(HOST_FORCED, "https://control.example.com/api/builds", "shadow", [], "", {"gate": HOST_FORCED, "compile-check": HOST}),
         {"GITHUB_OUTPUT": out2})
    check("emit/per-stage executors are one compact JSON output", 'stage-executors={"compile-check":"host","gate":"host-forced"}\n' in open(out2).read(), open(out2).read())
    check("emit/summary says which and why", "**host** — queued" in open(summ).read())
    check("emit/summary links the run's live page", "https://control.example.com/Hosting/Builds/MeshWeaver.Plugins/" + "a" * 40 in open(summ).read(), open(summ).read())
    check("page/no link off an unsafe API or a non-sha", run_page_url("http://evil.example/api/builds", "R", "a" * 40) == ""
          and run_page_url("https://control.example.com/api/builds", "R", "abc") == ""
          and run_page_url("https://control.example.com/api/builds", "../x", "a" * 40) == "", "linked")
    summ2 = os.path.join(tmp, "summary2")
    emit(Decision(ACTIONS, "", "no stages", []), {"GITHUB_STEP_SUMMARY": summ2})
    check("emit/an actions run links no page", "Live progress" not in open(summ2).read(), open(summ2).read())
    for f in failures:
        print(f"SELF-TEST FAILED: {f}")
    if failures:
        return 1
    print("build-executor self-test: all cases passed (host when declared + said + queued and verified; actions — said — on every failure: "
          "no stages, no API, unsafe URL, unreachable, 503, not JSON, no executor, actions, unknown, no pair, refused, unverified; the "
          "request's shape, trunk, the admission's base, the signature, outputs; host-forced = shadow: queued, legs on Actions, debt as warnings; "
          "the line picks the channel — main → latest4, main3 → latest3, an undeclared base red, a non-routing instance never queued; "
          "route by line — evidence per line, no line routes nothing, Actions as the said fallback per stage when a line's host cannot take the run)")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
