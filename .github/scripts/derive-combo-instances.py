#!/usr/bin/env python3
"""The instances combo verification must cover — DERIVED from the deployment overlays, never listed.

WHY THIS EXISTS (MeshWeaver#3848, problem 2)
--------------------------------------------
`combo-verify.yml` used to read its roster out of `vars.COMBO_VERIFY_INSTANCES`: a hand-maintained
JSON array of `{name, baseUrl}` in a repository variable. That is a PIN by another name — the shape
#3842 ruled out in as many words ("we must not pin anything") — and it fails in the direction that
cannot be seen: an installation added to the fleet is simply absent from the list, so the lane goes
green having verified everyone it was told about and nobody it was not.

It was already wrong when it was written. Measured 2026-09-15 against the live fleet, the value the
issue thread proposes provisioning names TWO installations (`memex`, `memex-cloud`); the overlays
declare THREE live ones — `build` (build.meshweaver.cloud, MeshWeaver.Plugins#1784) is an
installation like any other and self-updates like any other.

WHAT IT DERIVES FROM, AND WHY THAT IS THE SAME SOURCE AXIS 3 ALREADY TRUSTS
--------------------------------------------------------------------------
`lock-pinned-digests.py`'s AXIS 3 answers a neighbouring question — *which installations must be
asked what they are running, so their image set can be protected?* — off exactly two keys that every
overlay in the fleet carries:

    config:
      memex_portal:
        Hosting__Deployment: "memex-cloud"   ← the installation id
    ingress:
      host: "memex.meshweaver.cloud"         ← where to reach it

🚨 NO SECOND EXTRACTOR. This script IMPORTS that one (`extract_overlay_instances`, reached through
`scan_overlays_remote` / `scan_overlays_local`) and its roster reader, so the set combo verification
covers and the set the nightly lock protects can never disagree about what an installation IS. A
copy here would be a second rule that drifts silently in whichever direction nobody is reading.

`.github/acr-retention/instances.json` is the one file that may REMOVE an installation from the
roster, and only by declaring it `retired` or `not-installed` with a reason. 🚨 THE OVERLAYS ARE THE
DENOMINATOR AND THAT FILE ONLY EXPLAINS AN ABSENCE: an installation it does not mention is LIVE, so
forgetting an entry makes this stricter (one more instance demanding a credential), never looser.
That is the only direction a hand-maintained file is allowed to fail in.

WHAT IT REFUSES, AND WHY EVERY ONE OF THEM IS A RED RATHER THAN A SHORTER ANSWER
-------------------------------------------------------------------------------
An empty roster is the defect this whole lane exists to refuse: an empty matrix SKIPS the verify
job, and GitHub paints a skipped job the same colour as a passed one. So a derivation that comes
back with nothing — for ANY reason — exits 1 rather than emitting `[]`:

  * a repository whose overlays could not be read (NOBODY LOOKED is not a measured zero);
  * an installation declared by two overlays (which host answers for it is then ambiguous);
  * a roster entry naming an installation no overlay declares (a stale exemption hides the next one);
  * a live installation with no ingress host (it cannot be reached, so it cannot be verified);
  * two installations resolving to the SAME host (one of them would be verified under a name whose
    credentials belong to the other);
  * zero live installations at all.

Usage:
    python3 .github/scripts/derive-combo-instances.py --discover    # GH_TOKEN = installation token
    python3 .github/scripts/derive-combo-instances.py --repos Systemorph/Memex
    python3 .github/scripts/derive-combo-instances.py --discover --slot 2 \
        --expect-count 6 --expect-digest <digest>     # ONE verify job's row → $GITHUB_ENV
    python3 .github/scripts/derive-combo-instances.py --root .      # one local checkout
    python3 .github/scripts/derive-combo-instances.py --self-test   # no network
"""

from __future__ import annotations

import argparse
import hashlib
import hmac
import importlib.util
import json
import os
import re
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent


def _load(name: str, filename: str):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    if spec is None or spec.loader is None:      # pragma: no cover - packaging accident
        raise ImportError(f"cannot load {filename} from {HERE}")
    module = importlib.util.module_from_spec(spec)
    # 🚨 REGISTER BEFORE EXECUTING — `@dataclass` resolves its annotations through
    # `sys.modules[cls.__module__]`. Same reason, same comment, as lock-pinned-digests.py's copy.
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


lock = _load("mw_lock_pinned_digests", "lock-pinned-digests.py")
ghrest = _load("mw_ghrest", "ghrest.py")

# The registry argument only narrows which image PINS the overlay scan extracts; this script reads
# the `Hosting__Deployment`/`ingress.host` pair, which no registry scopes. Named rather than passed
# as a bare literal so it is obvious it is not a policy choice here.
REGISTRY_FOR_SCAN = lock.REGISTRY_DEFAULT


def _no_probe(host: str):
    """AXIS 3 asks each installation what it is RUNNING; this question does not need to know.

    The seam exists in `build_instances` for its own self-test, and using it here keeps the
    preflight free of an HTTPS call to every portal in the fleet — the verify job contacts them
    immediately afterwards, with a credential, and says so by name when one does not answer."""
    return None, None, ""


# The line the retry steward (`retry-known-transients.py`) matches. Emitted when EVERY reason the
# derivation could not finish is the installation's own spent budget: that is a fact about the budget,
# not about the fleet, so it is NO VERDICT (infra, re-run after the reset) and never a content red.
RATE_LIMITED_SENTENCE = "combo-verify: NO VERDICT — GitHub API rate-limited until"


# A finding of the form "the roster names X and no overlay in the fleet names it" is a claim about
# EVERY repository. While any repository's overlays were never read it cannot be established: the
# overlay may be exactly in the unread one. Such findings are tagged and, when the unread cause is a
# rate limit, carry its stamp so they fold into NO VERDICT instead of a content red.
MISSING_OVERLAY_PHRASE = "and no overlay in the fleet names it"
UNVERIFIABLE_TAG = " [UNVERIFIABLE: "


def rate_stamp(text: str) -> str | None:
    """The reset stamp of a rate-limit refusal, or None when `text` is not one. Pure.

    🚨 The marker `ghrest.gh_cli` appends sits at the END of the failure, and the overlay scanner
    CLIPS what it keeps (`[:300]`, `[:200]`) — run 45083834717 lost it that way and every NEVER READ
    blocker read as content. So the refusal's own sentence also counts, with the reset `unknown`."""
    stamp = ghrest.rate_limited_until(text)
    if stamp:
        return stamp
    return "unknown" if ghrest.is_rate_limited_text(text) else None


def defer_unverifiable(blockers: list[str], scans) -> list[str]:
    """Pure. Tag every missing-overlay blocker as unverifiable when any scan was never read.

    Rate-limited unread -> the tag carries the reset stamp (rate_limit_verdict then yields NO VERDICT);
    another unread cause -> tagged only, and the NEVER READ blocker keeps the run red as content."""
    unread = [s.unreadable for s in scans if getattr(s, "unreadable", None)]
    if not unread:
        return blockers
    stamps = sorted(x for x in (rate_stamp(u) for u in unread) if x)
    known = [x for x in stamps if x != "unknown"]   # prefer a real reset over "unknown"
    out = []
    for b in blockers:
        if MISSING_OVERLAY_PHRASE in b and UNVERIFIABLE_TAG not in b:
            # The space before "]" matters: `rate_limited_until` takes the first WORD after the marker.
            marker = (f"{ghrest.RATE_LIMITED_MARKER}{known[-1] if known else 'unknown'}"
                      if stamps else "a repository was never read")
            b = f"{b}{UNVERIFIABLE_TAG}{marker} ]"
        out.append(b)
    return out


def rate_limit_verdict(blockers: list[str]) -> str | None:
    """The `::error::` text when the derivation was stopped by the installation's rate limit, else None.

    Pure. Fires only when at least one blocker carries the rate-limit annotation `ghrest.gh_cli` adds
    AND no blocker is about anything else that is not itself an unread-repository consequence — a
    genuine content blocker (an ambiguous declaration, a retired fleet) must still be reported as one."""
    stamps = [rate_stamp(b) for b in blockers]
    stamps = [x for x in stamps if x]
    if not stamps:
        return None
    other = [b for b in blockers if not rate_stamp(b)]
    if other:
        return None
    real = [x for x in stamps if x != "unknown"]
    reset = sorted(real)[-1] if real else "unknown (re-run after the hourly budget resets)"
    unchecked = [b.split(UNVERIFIABLE_TAG, 1)[0].strip() for b in blockers if UNVERIFIABLE_TAG in b]
    tail = (" Could not be checked (they depend on repositories that were never read): "
            + " | ".join(unchecked) + ".") if unchecked else ""
    return (f"{RATE_LIMITED_SENTENCE} {reset} (the fleet-reader installation's hourly budget is spent; "
            f"nothing was concluded about the fleet); re-run after it (infra).{tail}")


def derive(scans, roster) -> tuple[list[dict[str, str]], list[tuple[str, str, str]], list[str]]:
    """(rows, excluded, blockers) — the roster, what was deliberately left out, and why not."""
    instances, blockers = lock.build_instances(scans, roster, probe=_no_probe)
    blockers = defer_unverifiable(blockers, scans)

    for scan in scans:
        if scan.unreadable:
            blockers.append(
                f"{scan.gh_repo}: its deployment overlays were NEVER READ ({scan.unreadable}). An "
                "installation declared there would be missing from this roster and nothing would "
                "say so — a repository that could not be read is not a repository with no "
                "installations in it.")

    rows: list[dict[str, str]] = []
    excluded: list[tuple[str, str, str]] = []
    images = record_images(scans)
    hosts: dict[str, tuple[str, str]] = {}
    names: dict[str, str] = {}
    for instance in sorted(instances, key=lambda i: (i.id, i.gh_repo)):
        if instance.state != "live":
            excluded.append((instance.label, instance.state, instance.reason))
            continue
        if not instance.host:
            blockers.append(
                f"installation `{instance.label}` ({instance.source}) declares no `ingress.host`, "
                "so there is no base URL to verify it at. Combo verification asks the instance "
                "itself what it would roll to and what it runs; an installation that cannot be "
                "reached is left UNVERIFIED, which is the state this lane exists to end.")
            continue
        # 🚨 THE ROSTER NAME IS THE LANE'S KEY, AND UPSTREAM IDENTITY IS NOT (#3438, 2026-09-15).
        # `build_instances` qualifies an installation by `gh_repo:id` and DELIBERATELY permits two
        # deployments repositories to each declare a `memex` — both are correct there, because it
        # only ever asks each one what it is running. Here they are not: each verify job, its
        # work-root artifact and its step summary are keyed by NAME (and, until #3848 moved the lane
        # onto the run's own OIDC identity, so were the credential maps), so two installations
        # sharing one produce verdicts nobody can tell apart. That became reachable the moment the
        # fleet gained a second deployments repository — so it is refused HERE rather than assumed
        # away upstream.
        if instance.id in names:
            blockers.append(
                f"two live installations are both named `{instance.id}` ({names[instance.id]} and "
                f"{instance.source}). Identity is qualified by the declaring repository upstream, "
                "but this lane keys each verify job, its work-root artifact and its step summary by "
                "NAME, so the two verdicts would be indistinguishable in the run that produced "
                "them. TWO ways out exist "
                "TODAY, and they do not carry the same cost. (1) Rename one installation — its "
                "`Hosting__Deployment` is its inventory identity, so this moves whichever estate "
                "owns the one that changes; this is the answer taken the first time it happened "
                "(#3848: a client's `memex` became `globex-test`, see "
                "Doc/Architecture/ComboGateWiring). (2) Key the roster by the qualified `repo:id` and "
                "say so here — this removes the collision and then demands a build-principal grant "
                "on every installation named, including any in an estate this fleet does not run. "
                "🚨 A THIRD ANSWER IS THE RIGHT ONE IN PRINCIPLE AND IS NOT IMPLEMENTED: scoping "
                "the DENOMINATOR, so that an installation which can never receive this candidate "
                "is not in it — one whose overlay pins a registry declared `out-of-estate`, since "
                "the image this lane verifies is then not the image that installation runs. "
                "Nothing here expresses that, and NEITHER existing flag can stand in for it: "
                "`.github/acr-retention/instances.json`'s instance states are LIVENESS only "
                "(`live` / `not-installed` / `retired`), so declaring a LIVE installation "
                "`not-installed` would record a falsehood in order to obtain an exclusion; and the "
                "`out_of_scope` flag the retention table derives belongs to the LOCK lane's "
                "registry scoping, which this derivation never reads — a live out-of-scope "
                "installation is still returned here. Building it means an explicit combo-scope "
                "declaration this script CONSUMES, with its own self-test arm. 🚨 And when it is "
                "built it is still the LOOSER DIRECTION, the only one of the three that can be "
                "silently wrong: it SHRINKS the denominator, so an installation excluded by "
                "mistake is one this lane then reports nothing about while reading green — the "
                "exact failure the derived roster replaced a hand-maintained list to prevent.")
            continue
        names[instance.id] = instance.source
        # 🚨 CANONICALISE BEFORE COMPARING. A HOSTNAME IS CASE-INSENSITIVE and the overlay extractor
        # accepts upper case, so `portal.example.com` and `PORTAL.EXAMPLE.COM` are ONE portal that a
        # case-sensitive test reads as two — which is not a cosmetic miss: it walks straight through
        # the refusal below, and the second entry would be verified with the first's credentials and
        # land its verdict on the wrong `Admin/UpdatePolicy`. A dedup key that fails to dedup is the
        # shape this whole file is about. The ORIGINAL spelling is what goes in the URL and the
        # report, because the overlay is the record.
        host_key = instance.host.rstrip(".").lower()
        if host_key in hosts:
            # 🚨 AND THE MESSAGE CARRIES BOTH SPELLINGS AS WRITTEN. This is the ONLY output on this
            # path — the run stops here — and whoever has to fix it is looking for a line in a
            # `values*.yaml`, which the canonical form may not match. So name each installation with
            # the host ITS OWN overlay wrote, and the key they collide on separately.
            first_id, first_host = hosts[host_key]
            blockers.append(
                f"installations `{first_id}` (https://{first_host}) and `{instance.label}` "
                f"(https://{instance.host}) both resolve to the same host `{host_key}` — a "
                "hostname is case-insensitive. One of them would be verified under a name whose "
                "instance key and admin token belong to the other, and its verdict would land on "
                "the wrong `Admin/UpdatePolicy`.")
            continue
        hosts[host_key] = (instance.label, instance.host)
        row = {"name": instance.id, "baseUrl": f"https://{instance.host}"}
        # 🚨 `baseUrl` stays the installation's IDENTITY (its roster key and its OIDC audience). Where a
        # hosted runner must CALL it is a separate, declared fact: a host without a public route is
        # reached through the incoming gate's proxy target (`lock.GATE_PROXY_BASES`, shared with AXIS 3).
        call_url = lock.reach_base(instance.host)
        if call_url != row["baseUrl"]:
            row["callUrl"] = call_url
        # The audience the receiver declares, when the gate base fronts one other than https://<host>: the
        # records name their private hosts since 2026-12-01 while the audiences stayed the public names.
        audience = lock.reach_audience(instance.host)
        if audience != row["baseUrl"]:
            row["audience"] = audience
        image = images.get((instance.gh_repo, instance.id))
        if image:
            row["imageRepository"] = image
        rows.append(row)

    if not rows and not blockers:
        blockers.append(
            "the fleet's deployment overlays declare ZERO LIVE installations. That is never a "
            "reason to verify nothing: an empty roster yields an empty matrix, an empty matrix "
            "SKIPS the verify job, and GitHub paints a skipped job the same colour as a passed "
            "one. Either the overlay reader stopped finding `Hosting__Deployment` (run "
            "--self-test) or every installation is declared not-live in "
            f".github/acr-retention/{lock.ROSTER_PATH} — and the second would mean the fleet has "
            "no portals.")
    return rows, excluded, blockers


def record_images(scans) -> dict[tuple[str, str], str]:
    """(deployments repository, installation id) → the portal image NAME its record declares.

    🚨 WHICH IMAGE AN INSTALLATION RUNS IS ON ITS RECORD, NOT A DEFAULT (MeshWeaver#4413). The verify
    job asks the instance for its roll target, and since #4413 the answer names the repository. An
    instance on an image from before that answers WITHOUT one, and the job then assumed
    `memex-portal-ai` — which is wrong for every control instance: those run `memex-control`, the
    image that carries the fleet-control NodeTypes (`Hosting/Deployment` among them). Measured
    2026-11-15 on a client estate's control instance (still on a pre-#4413 image, rolling only
    through an approval gate): every verification since 2026-11-14 read RED with
    "NodeType(s) not registered: Hosting/Deployment" for its `Deployments` space — a verdict about
    the portal image, which that instance does not run, so the lane stayed red on a false reading.
    The record's `imageRepository` names the image; the registry host is dropped because the verify
    job pulls from the fleet's registry, where an estate's mirror has the same name. Pure."""
    images: dict[tuple[str, str], str] = {}
    for scan in scans:
        for image, where in getattr(scan, "record_images", []):
            ident = where.rsplit("/", 1)[-1]
            if ident.endswith(".json"):
                images[(scan.gh_repo, ident[: -len(".json")])] = image
    return images


def derive_sources(scans) -> tuple[str, list[str]]:
    """(space-separated --source pairs, blockers) from deployment-record registry mounts."""
    # Match ComboAssemblyOptions.SourceRepositories, whose comparer is OrdinalIgnoreCase. The
    # verifier would otherwise collapse differently-cased names after this check and could silently
    # keep whichever URL happened to be passed last.
    sources: dict[str, tuple[str, str, str]] = {}
    blockers: list[str] = []
    for scan in scans:
        for path, error in scan.source_errors:
            blockers.append(
                f"{scan.gh_repo}/{path}: registry sources could not be read ({error}); refusing "
                "to run combo verification with a partial source map.")
        for name, url, path in scan.sources:
            key = name.casefold()
            previous = sources.get(key)
            if previous is not None and previous[1] != url:
                blockers.append(
                    f"case-insensitive registry source `{name}` conflicts with "
                    f"`{previous[0]}`: {previous[1]} ({previous[2]}) and {url} "
                    f"({scan.gh_repo}/{path}).")
            else:
                provenance = f"{scan.gh_repo}/{path}"
                if previous is None or name < previous[0]:
                    # Keep one deterministic spelling while preserving the actual name expected by
                    # installations; the assembler resolves it with OrdinalIgnoreCase too.
                    sources[key] = (name, url, provenance)
    if not sources and not blockers:
        blockers.append(
            "the deployment records declare ZERO registry-source plugin repositories. The source "
            "map is derived from DeploymentContent.PluginRepos; an empty map cannot verify the "
            "installed modules and is not treated as a successful empty set.")
    ordered = sorted(sources.values(), key=lambda source: source[0].casefold())
    return " ".join(f"{name}={url}" for name, url, _ in ordered), blockers


def extractor_control() -> list[str]:
    """🚨 THE INSTRUMENT BEFORE THE MEASUREMENT.

    Every "the overlays declare N installations" answer below is worth exactly the extractor that
    produced it, and a broken one answers ZERO in the same words as a fleet with no portals. Drive
    it over two known fixtures — the plain shape and the real `build` shape — on every run, so a
    matcher that stopped matching reds HERE, naming itself, instead of one arm later wearing "the
    fleet declares no installations"."""
    problems: list[str] = []
    for label, text, want in (
        ("the plain overlay shape", lock.FIXTURE_OVERLAY, ("memex-cloud", "memex.example.cloud")),
        ("the real `build` shape", lock.FIXTURE_OVERLAY_FOREIGN, ("build", "build.example.cloud")),
    ):
        found = lock.extract_overlay_instances(text)
        if found != [want]:
            problems.append(
                f"the overlay installation extractor no longer reads {label}: expected {[want]}, "
                f"got {found}. Every roster this script derives would be wrong or empty.")
    return problems


def read_scans(repos: list[str], root: str | None):
    if root:
        return [lock.scan_overlays_local(root, repos[0], REGISTRY_FOR_SCAN)]
    return [lock.scan_overlays_remote(repo, REGISTRY_FOR_SCAN) for repo in repos]


# 🚨 THE SCANS CROSS THE JOB BOUNDARY, ENCRYPTED — THE ROSTER STILL NEVER DOES.
# Every verify slot used to re-read the whole fleet (1 + ~34 tree reads + ~15 overlay reads) to learn a
# roster the preflight had already derived: eight derivations per run on the fleet-reader installation's
# ONE org-wide budget (measured 2026-11-23: ~950 calls inside 45 s right after each combo-verify start,
# the installation at 3,700-4,300 of 6,100 by the end of its window). The roster itself still cannot be
# a job output (a masked name drops the output, #3848). An ARTIFACT can carry the scans, but a public
# repository's artifacts are downloadable, so the workflow encrypts the file with the digest key before
# upload and the slot decrypts it. Integrity needs no new mechanism: the slot still derives the roster
# from these scans LOCALLY and must reproduce the preflight's count and HMAC digest.
def _jsonable(value):
    if isinstance(value, (frozenset, set)):
        return {"__frozenset__": sorted(value)}
    if isinstance(value, (list, tuple)):
        return [_jsonable(item) for item in value]
    return value


def _tupled(value):
    if isinstance(value, dict) and set(value) == {"__frozenset__"}:
        return frozenset(value["__frozenset__"])
    if isinstance(value, list):
        return tuple(_tupled(item) for item in value)
    return value


def dump_scans(scans, repos: list[str]) -> str:
    """The scans as JSON text. Pure; the caller writes (and encrypts) it."""
    import dataclasses
    for scan in scans:
        for f in dataclasses.fields(scan):
            value = getattr(scan, f.name)
            if f.name != "gh_repo" and not isinstance(value, (list, str, int, bool)) and value is not None:
                # The codec restores list-of-tuple fields (and str/None); anything else would come back
                # as a different type and silently change what a slot derives.
                raise ValueError(f"OverlayScan.{f.name} is a {type(value).__name__}; the scans codec "
                                 "only round-trips lists and scalars")
    return json.dumps({"version": 1, "repos": repos,
                       "scans": [{f.name: _jsonable(getattr(scan, f.name)) for f in dataclasses.fields(scan)}
                                 for scan in scans]}, sort_keys=True)


def load_scans(text: str):
    """(repos, scans) from `dump_scans` text. Anything else is a ValueError, never a partial roster."""
    import dataclasses
    data = json.loads(text)
    if not isinstance(data, dict) or data.get("version") != 1 or not isinstance(data.get("scans"), list):
        raise ValueError("not a combo scans file (version 1)")
    names = {f.name for f in dataclasses.fields(lock.OverlayScan)}
    scans = []
    for raw in data["scans"]:
        if not isinstance(raw, dict) or set(raw) != names:
            raise ValueError("a scan entry does not match the OverlayScan fields")
        scan = lock.OverlayScan(gh_repo=raw["gh_repo"])
        for name, value in raw.items():
            if name != "gh_repo":
                setattr(scan, name, list(_tupled(value)) if isinstance(value, list) else value)
        scans.append(scan)
    return list(data.get("repos") or []), scans


# 2**256 has 78 decimal digits; the digest is zero-padded to that, so its length is a constant.
DIGEST_DIGITS = 78
# The HMAC key of the roster digest. Any high-entropy secret both jobs receive identically.
DIGEST_KEY_ENV = "MW_COMBO_DIGEST_KEY"


def roster_digest(rows: list[dict[str, str]], sources: str) -> str:
    """One opaque value that says "the same roster and the same source map" across a job boundary.

    🚨 WHY A DIGEST AND NOT THE ROSTER (#3848). The roster names installations a client estate keeps
    private, the private roster registers those names as log masks, and the runner refuses to pass
    ANY job output that contains a masked value. So the preflight hands the verify matrix opaque
    slot numbers, each verify job derives the roster again and takes its own row — and this value is
    how that second derivation is held to the first: an overlay that changed between the two jobs
    is a RED naming the drift, never a verdict landed on a different installation than the one the
    preflight counted.

    🚨 SALTED WITH THE PRIVATE ROSTER, so the public value confirms nothing to a reader who can only
    guess at a private name: without the secret document the digest cannot be recomputed. Absent
    (a fork, a local run) there is nothing private in the roster to protect.

    🚨 ONE DIGIT, ONE SEPARATOR, ALTERNATING — for the very reason this function exists. A job
    output is dropped when it CONTAINS a masked value, and no plain alphabet is safe from that: hex
    spells words (`cafe`, `beef`), and decimal digits collide with an all-digit installation id or
    a numeric secret such as a GitHub App id (a 4-digit value sits inside a 78-digit number about
    once in 130 runs). So the digest is written `d_d_d_…`: every two adjacent characters are one
    digit and one underscore, which means a value can only occur inside it if that value ITSELF
    alternates single digits with underscores. No identifier and no credential has that shape, and
    `digest_can_contain` states the rule so the self-test can hold it."""
    salt = os.environ.get(lock.PRIVATE_ROSTER_ENV, "").strip()
    body = json.dumps({"instances": rows, "sources": sources}, separators=(",", ":"), sort_keys=True)
    # 🚨 KEYED (HMAC), NOT MERELY SALTED. The private roster is OPTIONAL, and rows stay private
    # without it — so a digest salted with it alone would, in that state, be a plain hash of
    # low-entropy names: an offline oracle for a guessed private name. `DIGEST_KEY_ENV` carries a
    # high-entropy secret the workflow hands to BOTH jobs; `main` refuses to run in CI without it.
    key = os.environ.get(DIGEST_KEY_ENV, "").encode("utf-8")
    digest = hmac.new(key, f"{salt}\n{body}".encode("utf-8"), hashlib.sha256).hexdigest()
    return "_".join(f"{int(digest, 16):0{DIGEST_DIGITS}d}")


def is_digest(value: str) -> bool:
    """Whether `value` has the digest's exact shape: 78 single digits joined by underscores."""
    return re.fullmatch(r"[0-9](?:_[0-9]){%d}" % (DIGEST_DIGITS - 1), value or "") is not None


def digest_can_contain(value: str) -> bool:
    """Whether `value` COULD be a substring of some digest — i.e. could get the output dropped.

    True only for a value of two or more characters that alternates single digits with
    underscores (`4_2`, `_7_`), or a single digit or underscore. Everything else — every word,
    every number of two or more digits, every host, every token — can never occur."""
    if len(value) < 2:
        return value.isdigit() or value == "_"
    return all((a.isdigit() and b == "_") or (a == "_" and b.isdigit())
               for a, b in zip(value, value[1:]))


def committed_repositories(root: str) -> frozenset[str]:
    """The repositories the COMMITTED roster declares — the only ones whose rows may be public.

    Read from the file in this (public) repository alone, never merged with the private roster:
    what is written there is public by construction. Lower-cased. Unreadable means none, which
    makes every row private — the roster reader reports the unreadable file by name."""
    path = Path(root) / ".github" / "acr-retention" / lock.ROSTER_PATH
    try:
        table = json.loads(path.read_text(encoding="utf-8")).get("repositories")
    except (OSError, ValueError, AttributeError):
        return frozenset()
    return frozenset(str(key).strip().lower() for key in table) if isinstance(table, dict) else frozenset()


def _is_private(name: str, host: str, declared_in: str,
                public_repos: frozenset[str] | None = None) -> bool:
    """Whether this installation must be treated as a client estate's.

    🚨 PUBLIC IS WHAT MUST BE SHOWN, NOT PRIVATE. An installation is public only when the
    repository that declares it is in the COMMITTED roster (`committed_repositories`) — a
    reviewed, public line. Everything else is private: a repository only the private roster
    declares, a repository nobody declares, an unknown declaring repository, and every row when
    the committed table is not supplied. So a MISSING `ACR_RETENTION_PRIVATE_ROSTER` secret
    cannot turn a client's rows public; it leaves them exactly as private as they were.

    Then, for a repository that IS committed, the private roster can still name one installation:

    🚨 EXACT MATCH ON THE COMPLETE SET FIRST (`lock.private_roster_entries`, no length floor), so a
    one-character private id is as private as a long one. Then the mask rule: anything the runner
    would mask a part of (a private value of four or more characters occurring inside the name,
    host or repository) is private too. Both directions fail CLOSED — more rows private, never
    fewer. Case-insensitive, because a host is."""
    name, host, declared_in = name.lower(), host.rstrip(".").lower(), (declared_in or "").lower()
    if public_repos is None or declared_in not in public_repos:
        return True
    entries = lock.private_roster_entries()
    if name in {v.lower() for v in entries["ids"]}:
        return True
    if host and host in {v.rstrip(".").lower() for v in entries["hosts"]}:
        return True
    if declared_in and declared_in in {v.lower() for v in entries["repos"]}:
        return True
    haystack = [name, host, declared_in]
    for value in lock.private_roster_values():
        needles = {value.lower()}
        if "/" in value:
            needles.add(value.split("/", 1)[1].lower())
        if any(needle in text for needle in needles for text in haystack):
            return True
    return False


def is_private_row(row: dict[str, str], declared_in: str,
                   public_repos: frozenset[str] | None = None) -> bool:
    """Whether a roster row belongs to a client estate — i.e. the private roster names it.

    🚨 THIS REPOSITORY IS PUBLIC, and a verify job's log, step summary and artifacts are too. For a
    private row the preflight prints no name or host, and the lander prints the verdict and counts
    only and uploads nothing: an installation's module list is the client's inventory."""
    return _is_private(row["name"], row["baseUrl"].split("//", 1)[-1], declared_in, public_repos)


def private_sources(scans, public_repos: frozenset[str] | None) -> list[tuple[str, str]]:
    """(name, url) of every registry source that ONLY an uncommitted repository's records declare.

    A deployment record's `pluginRepos` names the module repositories an installation draws from —
    for a client estate, the client's own. They are in no roster, so nothing else classifies them:
    a source is public only when a COMMITTED repository's records declare that same name and URL."""
    def is_public(scan) -> bool:
        return public_repos is not None and scan.gh_repo.lower() in public_repos
    public = {(name.casefold(), url) for scan in scans if is_public(scan)
              for name, url, _ in scan.sources}
    found = {(name, url) for scan in scans if not is_public(scan)
             for name, url, _ in scan.sources if (name.casefold(), url) not in public}
    return sorted(found)


def mask_private_sources(scans, public_repos: frozenset[str] | None) -> int:
    """Register every private source URL (and name, when long enough) as a log mask."""
    if os.environ.get("GITHUB_ACTIONS") != "true":
        return 0
    masked = 0
    for name, url in private_sources(scans, public_repos):
        for value in (url, f"{name}={url}", name if len(name) >= 4 else ""):
            if value:
                print(f"::add-mask::{value}")
                masked += 1
    return masked


def redactor(instances, repos: list[str], public_repos: frozenset[str] | None, scans=()):
    """A function that removes every private identifier from a diagnostic line.

    🚨 FOR THE PATHS A MASK CANNOT COVER. A log mask needs four characters, and a blocker or an
    `excluded` line is built from an installation's id, host and repository verbatim — so a
    private installation named `x9` would be printed by the very message that refuses it. This
    works from the COMPLETE private set (no length floor): each private installation's host,
    repository and id, and every scanned repository that is not a committed one, is replaced by
    `<private>` wherever it stands as a whole word (so also inside an overlay path such as
    `values.x9.yaml`). A private id equal to a public one redacts
    both, which is the direction to be wrong in."""
    values: set[str] = set()
    for instance in instances:
        if _is_private(instance.id, instance.host or "", instance.gh_repo, public_repos):
            values.update({instance.id, instance.host or "", instance.gh_repo,
                           instance.gh_repo.split("/", 1)[-1]})
    for repo in repos:
        if public_repos is None or repo.lower() not in public_repos:
            values.update({repo, repo.split("/", 1)[-1]})
    for name, url in private_sources(scans, public_repos):
        values.update({name, url, url.rsplit("/", 1)[-1]})
    values.discard("")
    ordered = sorted(values, key=len, reverse=True)

    def redact(text: str) -> str:
        for value in ordered:
            text = re.sub(r"(?<![A-Za-z0-9_])" + re.escape(value) + r"(?![A-Za-z0-9_])",
                          "<private>", text, flags=re.IGNORECASE)
        return text
    return redact


def row_owners(instances) -> dict[tuple[str, str], str]:
    """(name, baseUrl) → the repository whose overlay declares that LIVE installation.

    🚨 KEYED BY NAME **AND** URL, NEVER BY NAME ALONE. Identity upstream is `gh_repo:id`, so two
    repositories may declare one id; `derive` refuses that only while BOTH are live. With one of
    them retired, a name-keyed lookup would be answered by whichever was iterated last — and a
    live private row could be handed the PUBLIC repository's name and be classified public."""
    return {(instance.id, f"https://{instance.host}"): instance.gh_repo
            for instance in instances if instance.state == "live" and instance.host}


def mask_private_instances(instances, public_repos: frozenset[str] | None = None) -> int:
    """Register every DERIVED identifier of a private installation as a log mask.

    The private roster's own strings are masked by `lock.mask_private_roster`. That is not enough:
    a row can be private through its declaring repository alone, and then its installation id and
    host appear nowhere in the secret — they are derived from that repository's overlays. Called
    before anything is printed about any installation, live or not. Returns how many it masked."""
    if os.environ.get("GITHUB_ACTIONS") != "true":
        return 0
    masked = 0
    for instance in instances:
        if not _is_private(instance.id, instance.host or "", instance.gh_repo, public_repos):
            continue
        values = [instance.host or "", f"https://{instance.host}" if instance.host else ""]
        if len(instance.id) >= 4:       # a shorter mask would shred the log; a short id is kept
            values.append(instance.id)  # out of the log by `redactor` and by printing no name
        for value in values:
            if value:
                print(f"::add-mask::{value}")
                masked += 1
    return masked


def resolve_slot(rows: list[dict[str, str]], sources: str, slot: str,
                 expect_count: str, expect_digest: str,
                 owners: dict[tuple[str, str], str] | None = None,
                 public_repos: frozenset[str] | None = None) -> int:
    """ONE verify job's row of the roster, re-derived inside that job and held to the preflight's.

    Writes INSTANCE_NAME / BASE_URL / SOURCES to `$GITHUB_ENV` — within one job, where a masked
    value is masked rather than dropped. Every refusal exits 1: a verify job that cannot say WHICH
    installation it is verifying must not verify one."""
    def refuse(message: str) -> int:
        print(f"::error::slot {slot!r}: {message}")
        return 1

    if not (expect_count or "").isdigit() or int(expect_count) < 1:
        return refuse(
            f"the preflight's instance count arrived as {expect_count!r}, not a positive integer. "
            "The job output that carries the denominator was lost between the jobs; refusing to "
            "verify against a roster nobody counted.")
    if not is_digest(expect_digest):
        return refuse(
            "the preflight's roster digest did not arrive (the runner drops a job output that "
            "contains a masked value, #3848). Without it this job cannot show that the roster it "
            "derived is the one the preflight counted.")
    if not (slot or "").isdigit():
        return refuse("the matrix slot is not a non-negative integer.")
    if len(rows) != int(expect_count):
        return refuse(
            f"this job derived {len(rows)} live installation(s) and the preflight counted "
            f"{expect_count}. The fleet's deployment overlays changed between the two jobs; re-run "
            "the workflow so both read the same fleet.")
    if roster_digest(rows, sources) != expect_digest:
        return refuse(
            "this job derived the same NUMBER of installations as the preflight but not the same "
            "roster or source map (digest mismatch). The fleet's deployment overlays or records "
            "changed between the two jobs; re-run the workflow so both read the same fleet.")
    index = int(slot)
    if index >= len(rows):
        return refuse(f"the roster has {len(rows)} row(s); there is no slot {index}.")
    row = rows[index]
    private = is_private_row(row, (owners or {}).get((row["name"], row["baseUrl"]), ""),
                             public_repos)
    if private:
        # No name, no host: the masks would cover them, but a private row's line says nothing a
        # reader of a public log needs beyond its slot.
        print(f"slot {index} of {len(rows)}: a PRIVATE roster row ({len(sources.split())} registry "
              "source(s)); roster digest matches the preflight's. Its job prints the verdict and "
              "counts only and uploads no artifact.")
    else:
        via = f" via {row['callUrl']}" if row.get("callUrl") else ""
        print(f"slot {index} of {len(rows)}: {row['name']}: {row['baseUrl']}{via} "
              f"({len(sources.split())} registry source(s)); roster digest matches the preflight's.")
    env_file = os.environ.get("GITHUB_ENV")
    if env_file:
        with open(env_file, "a", encoding="utf-8") as handle:
            handle.write(f"INSTANCE_NAME={row['name']}\n")
            # BASE_URL is where the lander CALLS; AUDIENCE is the instance's identity, which the
            # token is minted for — the gate forwards the Bearer token and the receiver checks the
            # audience it declares, not the address the request came through.
            handle.write(f"BASE_URL={row.get('callUrl') or row['baseUrl']}\n")
            handle.write(f"AUDIENCE={row.get('audience') or row['baseUrl']}\n")
            handle.write(f"SOURCES={sources}\n")
            handle.write(f"INSTANCE_PRIVATE={'true' if private else 'false'}\n")
            # The image the installation's record declares (#4413) — empty when it declares none;
            # the verify script uses it only when the instance's roll target names no repository.
            handle.write(f"INSTANCE_IMAGE_REPOSITORY={row.get('imageRepository', '')}\n")
    return 0


def shown_source(source: str, redact) -> str:
    """A `name=url` pair as it may be printed: whole, or `<private>` if any part of it is private."""
    return source if redact(source) == source else "<private>"


def report(rows, excluded, blockers, repos: list[str], sources: str,
           private_names: frozenset[str] = frozenset(), redact=lambda text: text) -> int:
    """Print the derivation. `private_names` are roster rows the private roster names: they are
    COUNTED here and never named — not in the log and not in the step summary, neither of which a
    public repository keeps private."""
    # `redact` removes private identifiers from the lines built out of them (see `redactor`).
    for identifier, state, reason in excluded:
        print(redact(f"excluded  {identifier}: declared {state} — {reason[:160]}"))
    if blockers:
        print("::error::the combo-verification roster and sources could not be derived:")
        for blocker in blockers:
            print(redact(f"  • {blocker}"))
        print(redact(f"  Scanned {len(repos)} repository(ies): {', '.join(repos)}"))
        return 1
    for index, row in enumerate(rows):
        if row["name"] in private_names:
            print(f"derived   slot {index}: a private roster row (name and host withheld)")
        else:
            via = f" via {row['callUrl']}" if row.get("callUrl") else ""
            print(f"derived   {row['name']}: {row['baseUrl']}{via}")
    for source in sources.split():
        print(f"source    {shown_source(source, redact)}")
    payload = json.dumps(rows, separators=(",", ":"))
    print(f"{len(rows)} live installation(s) and {len(sources.split())} registry source(s) derived "
          f"from {len(repos)} repository(ies); "
          f"{len(excluded)} declared not-live.")
    output = os.environ.get("GITHUB_OUTPUT")
    if output:
        # 🚨 STEP outputs, and they must never become JOB outputs (#3848). `instances` and `sources`
        # carry names the private roster masks, and the runner DROPS any job output containing a
        # masked value ("Skip output 'instances' since it may contain secret") — silently, as a
        # warning in a green job. Only `count` and `digest` are safe to hand to another job; each
        # verify job re-derives its own row through --slot below.
        with open(output, "a", encoding="utf-8") as handle:
            handle.write(f"instances={payload}\n")
            handle.write(f"count={len(rows)}\n")
            handle.write(f"sources={sources}\n")
            handle.write(f"digest={roster_digest(rows, sources)}\n")
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a", encoding="utf-8") as handle:
            handle.write("## Combo-verification roster (derived)\n\n")
            for index, row in enumerate(rows):
                if row["name"] in private_names:
                    handle.write(f"- slot {index}: a private roster row (name and host withheld)\n")
                else:
                    handle.write(f"- `{row['name']}` → {row['baseUrl']}\n")
            handle.write("\n## Registry sources (derived from DeploymentContent.PluginRepos)\n\n")
            for source in sources.split():
                handle.write(f"- `{shown_source(source, redact)}`\n")
            for identifier, state, _ in excluded:
                handle.write(redact(f"- ~~`{identifier}`~~ — declared `{state}`") + "\n")
    return 0


# ── Falsification ──────────────────────────────────────────────────────────────────────────────


def _scan(gh_repo: str, instances, unreadable: str | None = None,
          sources=None, source_errors=None):
    scan = lock.OverlayScan(gh_repo=gh_repo, files=len(instances))
    scan.instances = list(instances)
    scan.unreadable = unreadable
    scan.sources = list(sources or [])
    scan.source_errors = list(source_errors or [])
    return scan


TWO_LIVE = [_scan("Systemorph/Memex", [
    ("memex", "memex.systemorph.com", "deployments/aks/memex/values.memex.public.yaml"),
    ("memex-cloud", "memex.meshweaver.cloud",
     "deployments/aks/memex-cloud/values.memexcloud.public.yaml"),
])]
SOURCE_SCANS = [
    _scan("Systemorph/Memex", [], sources=[
        ("Plugins", "https://github.com/Systemorph/MeshWeaver.Plugins",
         "mesh/Deployments/memex-cloud.json"),
        ("FundReporting", "https://github.com/Systemorph/MeshWeaver.FundReporting",
         "mesh/Deployments/memex.json"),
    ]),
    _scan("Systemorph/Umbrella.Memex", [], sources=[
        ("Plugins", "https://github.com/Systemorph/MeshWeaver.Plugins",
         "mesh/Deployments/globex-test.json"),
        ("Umbrella", "https://github.com/Systemorph/Umbrella.Memex",
         "mesh/Deployments/globex-test.json"),
    ]),
]


def self_test() -> int:
    failures = 0

    def check(condition: bool, message: str) -> None:
        nonlocal failures
        print(f"[{'PASS' if condition else 'FAIL'}] {message}")
        if not condition:
            failures += 1
            print(f"::error::--self-test: {message}")

    # The instrument, first — and PROVEN TO BE ABLE TO FAIL, not merely run.
    check(extractor_control() == [], "the overlay installation extractor reads both fixtures")
    saved = lock.extract_overlay_instances
    try:
        lock.extract_overlay_instances = lambda text: []
        check(len(extractor_control()) == 2,
              "a blinded extractor is caught by its own control, rather than answering ZERO")
    finally:
        lock.extract_overlay_instances = saved

    rows, excluded, blockers = derive(TWO_LIVE, {})
    # The company instance has no public route: its row keeps its identity (`baseUrl`, the audience)
    # and is CALLED through the incoming gate (`callUrl`, lock.GATE_PROXY_BASES); memex-cloud is not.
    check(blockers == [] and rows == [
        {"name": "memex", "baseUrl": "https://memex.systemorph.com",
         "callUrl": "https://hooks.meshweaver.cloud/memex"},
        {"name": "memex-cloud", "baseUrl": "https://memex.meshweaver.cloud"},
    ] and excluded == [], "two live overlays derive two instances, sorted, with no blocker")

    # Since 2026-12-01 the overlays name the PRIVATE hosts: the row's identity follows the host, the call
    # still goes through the gate, and the token is minted for the audience the receiver declares — the
    # public name — never for https://<private host>, which would be refused 401.
    private_rows, _, private_blockers = derive([_scan("Systemorph/Memex", [
        ("control", "control.net.meshweaver.cloud", "deployments/aks/control/values.control.public.yaml"),
        ("memex", "systemorph.net.meshweaver.cloud", "deployments/aks/memex/values.memex.public.yaml"),
    ])], {})
    check(private_blockers == [] and private_rows == [
        {"name": "control", "baseUrl": "https://control.net.meshweaver.cloud",
         "callUrl": "https://hooks.meshweaver.cloud/control", "audience": "https://control.systemorph.com"},
        {"name": "memex", "baseUrl": "https://systemorph.net.meshweaver.cloud",
         "callUrl": "https://hooks.meshweaver.cloud/memex", "audience": "https://memex.systemorph.com"},
    ], f"a private-host overlay is called through the gate and keeps its declared audience: {private_rows}")

    sources, source_blockers = derive_sources(SOURCE_SCANS)
    check(source_blockers == [] and sources == (
        "FundReporting=https://github.com/Systemorph/MeshWeaver.FundReporting "
        "Plugins=https://github.com/Systemorph/MeshWeaver.Plugins "
        "Umbrella=https://github.com/Systemorph/Umbrella.Memex"),
        "registry sources union across deployment repositories, deduplicate identical mappings, "
        "and sort deterministically")
    _, source_blockers = derive_sources([_scan("Systemorph/Memex", [])])
    check(any("ZERO registry-source" in blocker for blocker in source_blockers),
          "an empty registry-source map is a RED, not a successful empty set")
    same_source, source_blockers = derive_sources([
        _scan("Systemorph/Memex", [], sources=[
            ("Plugins", "https://github.com/Systemorph/MeshWeaver.Plugins", "Deployments/memex.json")]),
        _scan("Systemorph/Umbrella.Memex", [], sources=[
            ("plugins", "https://github.com/Systemorph/MeshWeaver.Plugins", "Deployments/globex-test.json")]),
    ])
    check(not source_blockers and same_source ==
          "Plugins=https://github.com/Systemorph/MeshWeaver.Plugins",
          "source names differing only by case, with one URL, deduplicate like the verifier")
    _, source_blockers = derive_sources([
        _scan("Systemorph/Memex", [], sources=[
            ("Plugins", "https://github.com/Systemorph/MeshWeaver.Plugins", "Deployments/memex.json")]),
        _scan("Systemorph/Umbrella.Memex", [], sources=[
            ("plugins", "https://github.com/Systemorph/Other.Plugins", "Deployments/memex.json")]),
    ])
    check(any("case-insensitive registry source" in blocker and "Plugins" in blocker
              for blocker in source_blockers),
          "source names differing only by case and pointing at different repositories are a RED")
    _, source_blockers = derive_sources([_scan(
        "Systemorph/Memex", [], source_errors=[("mesh/Deployments/memex.json", "bad pluginRepos")])])
    check(any("partial source map" in blocker and "bad pluginRepos" in blocker
              for blocker in source_blockers),
          "an unreadable registry source record blocks a partial source map")

    # A not-installed declaration REMOVES an instance — and is printed, never silently dropped.
    rows, excluded, blockers = derive(
        TWO_LIVE, {"memex-cloud": ("not-installed", "no DNS record", "")})
    check(blockers == [] and [r["name"] for r in rows] == ["memex"]
          and [e[0] for e in excluded] == ["memex-cloud"],
          "a not-installed declaration excludes that instance and names it")

    # …and a declaration cannot empty the roster silently.
    rows, _, blockers = derive(TWO_LIVE, {"memex": ("retired", "gone", ""),
                                          "memex-cloud": ("retired", "gone", "")})
    check(rows == [] and any("ZERO LIVE" in b for b in blockers),
          "an all-retired fleet is a RED, never an empty matrix")

    # A repository that could not be read is NOT a repository with no installations.
    rows, _, blockers = derive(
        TWO_LIVE + [_scan("Systemorph/Private", [], unreadable="HTTP 404")], {})
    check(any("NEVER READ" in b for b in blockers),
          "an unreadable repository blocks, rather than shortening the roster")

    # An installation whose rate limit stopped the read is NO VERDICT, never "never read".
    limited = _scan("Systemorph/Private", [], unreadable="gh: API rate limit exceeded for installation "
                    f"ID 1\n{ghrest.RATE_LIMITED_MARKER}2026-11-22T17:28:50Z")
    _, _, limited_blockers = derive(TWO_LIVE + [limited], {})
    verdict = rate_limit_verdict(limited_blockers)
    check(verdict is not None and "2026-11-22T17:28:50Z" in verdict
          and verdict.startswith(RATE_LIMITED_SENTENCE),
          "a rate-limited read is NO VERDICT naming the reset (the retry steward's signature)")
    check(rate_limit_verdict(blockers + ["some other blocker"]) is None
          and rate_limit_verdict(limited_blockers + ["ZERO LIVE installations"]) is None,
          "a genuine blocker next to a rate limit is still reported as content, never hidden by it")
    check(rate_limit_verdict([]) is None, "no blockers, no verdict")

    # A "no overlay in the fleet names it" finding needs EVERY repository read.
    _, _, partial = derive(TWO_LIVE + [limited], {"ghost": ("not-installed", "gone", "")})
    pv = rate_limit_verdict(partial)
    check(pv is not None and pv.startswith(RATE_LIMITED_SENTENCE) and "ghost" in pv,
          "partial read + missing-overlay finding is NO VERDICT, listing what could not be checked")
    _, _, full = derive(TWO_LIVE, {"ghost": ("not-installed", "gone", "")})
    check(any(MISSING_OVERLAY_PHRASE in b for b in full) and rate_limit_verdict(full) is None
          and not any(UNVERIFIABLE_TAG in b for b in full),
          "full read + missing-overlay finding stays a content red")
    # The exact shape of run 45083834717: the scanner CLIPS the failure, so the marker is gone and only
    # the refusal's own sentence is left — direct, and inside "the repository itself could not be read".
    refusal = ("gh: API rate limit exceeded for installation ID 161095771. If you reach out to GitHub "
               "Support for help, please include the request ID 0402:E8 and timestamp 2026-11-22 "
               "23:45:49 UTC. For more on scraping GitHub and how it may affect your rights, please")
    clipped = [_scan("Systemorph/Private", [], unreadable=refusal[:300]),
               _scan("Systemorph/Other", [], unreadable="the repository itself could not be read, so its "
                     "overlays were never looked for. gh said: " + refusal[:200])]
    _, _, shaped = derive(TWO_LIVE + clipped, {"ghost": ("not-installed", "gone", ""),
                                               "build": ("live", "", "")})
    sv = rate_limit_verdict(shaped)
    check(ghrest.rate_limited_until(clipped[0].unreadable) is None
          and sv is not None and sv.startswith(RATE_LIMITED_SENTENCE)
          and "ghost" in sv and "until unknown (re-run after the hourly budget resets) (" in sv
          and "unknown]" not in sv,
          "marker-less clipped refusals (incl. the repository-itself variant) are NO VERDICT, reset unknown")
    check(rate_limit_verdict(shaped + ["instances.json is malformed"]) is None,
          "…and a roster defect beside them stays content-red")

    # A malformed roster is not about unread repositories: it stays red beside a limit.
    check(rate_limit_verdict(["instances.json is malformed"] + partial) is None,
          "partial read + malformed roster stays content-red")
    check(rate_limit_verdict(["two live installations are both named `x`"] + partial) is None,
          "partial read + a duplicate-name defect stays content-red")

    # A live installation with no ingress host cannot be reached, so it cannot be verified.
    rows, _, blockers = derive([_scan("Systemorph/Memex", [
        ("memex", None, "deployments/aks/memex/values.memex.public.yaml")])], {})
    check(rows == [] and any("no `ingress.host`" in b for b in blockers),
          "a live installation with no ingress host is a RED")

    # Two overlays, one id: which host answers for it is ambiguous (this arm lives in
    # build_instances, and is driven here so a change there cannot silently stop covering us).
    rows, _, blockers = derive([_scan("Systemorph/Memex", [
        ("memex", "a.example.com", "deployments/aks/memex/values.a.yaml"),
        ("memex", "b.example.com", "deployments/aks/memex/values.b.yaml")])], {})
    check(any("declared by two overlays" in b for b in blockers),
          "one installation declared by two overlays is a RED")

    # 🚨 ONE NAME, TWO REPOSITORIES. Upstream this is LEGAL — identity there is `gh_repo:id`, and
    # two deployments repositories may each declare a `memex`. Here it is fatal, because the
    # credential maps are keyed by NAME. It must red rather than emit two rows.
    rows, _, blockers = derive([
        _scan("Systemorph/Memex", [
            ("memex", "memex.systemorph.com", "deployments/aks/memex/values.memex.public.yaml")]),
        _scan("Systemorph/Umbrella.Memex", [
            ("memex", "globex.example.com", "deployments/aks/memex/values.memex.yaml")]),
    ], {})
    check(rows == [{"name": "memex", "baseUrl": "https://memex.systemorph.com",
                    "callUrl": "https://hooks.meshweaver.cloud/memex"}]
          and any("both named `memex`" in b and "Systemorph/Umbrella.Memex" in b
                  and "Systemorph/Memex" in b for b in blockers),
          "one NAME declared by two repositories is a RED naming both, though upstream allows it")

    # 🚨 The refusal names the two ways out that EXIST and the third that does NOT, and every one of
    # those claims is load-bearing. A refusal naming only the two sends the reader to move another
    # estate's inventory identity or to ask for credentials nobody holds, with no hint that the right
    # answer is a missing mechanism. A refusal offering the third as if it were available is WORSE
    # than either: the only exclusion lever `instances.json` has is a LIVENESS state, so an operator
    # following that advice about a LIVE installation records a falsehood to obtain an exclusion —
    # and the `out_of_scope` flag that would be the honest input is the lock lane's and is never read
    # here. That is exactly what a review caught in the first version of this message, so the arm
    # asserts each claim rather than the shape of the paragraph: a message is the only part of this
    # refusal anybody acts on, and nothing else in the suite reads it.
    check(any("NOT IMPLEMENTED" in b and "LIVENESS" in b and "LOOSER DIRECTION" in b
              and "out_of_scope" in b for b in blockers),
          "the duplicate-name refusal names denominator-scoping as NOT IMPLEMENTED, says why neither "
          "existing flag expresses it, and still flags it as the looser direction")

    # …and two repositories declaring DIFFERENT names is the ordinary multi-repo fleet: no blocker.
    # Spelled as the fleet resolved #3848: the client's installation keeps its `memex` NAMESPACE and
    # overlay directory and changes only its `Hosting__Deployment`, which is all this lane keys on.
    rows, _, blockers = derive([
        _scan("Systemorph/Memex", [
            ("memex", "memex.systemorph.com", "deployments/aks/memex/values.memex.public.yaml")]),
        _scan("Systemorph/Umbrella.Memex", [
            ("globex-test", "globex.example.com",
             "deployments/aks/memex/values.memex.yaml")]),
    ], {})
    check(blockers == [] and sorted(r["name"] for r in rows) == ["globex-test", "memex"],
          "two repositories declaring different names derive both, with no blocker — even from "
          "overlays in same-named directories")

    # 🚨 THE IMAGE COMES FROM THE INSTALLATION'S OWN RECORD (#4413): a control instance whose record
    # names `<estate acr>/memex-control` carries `memex-control`; a record in ANOTHER repository with
    # the same id does not leak onto it; an installation whose record names nothing carries no key.
    image_scan = _scan("Systemorph/Umbrella.Memex", [
        ("globex-control", "control.globex.example.com",
         "deployments/aks/control/values.control.yaml"),
        ("globex-test", "globex.example.com", "deployments/aks/memex/values.memex.yaml")])
    image_scan.record_images = [("memex-control", "mesh/Deployments/globex-control.json")]
    other_scan = _scan("Systemorph/Memex", [
        ("memex", "memex.systemorph.com", "deployments/aks/memex/values.memex.public.yaml")])
    other_scan.record_images = [("memex-portal-ai", "mesh/Deployments/globex-test.json")]
    rows, _, blockers = derive([image_scan, other_scan], {})
    by_name = {r["name"]: r for r in rows}
    check(blockers == []
          and by_name["globex-control"].get("imageRepository") == "memex-control"
          and "imageRepository" not in by_name["globex-test"]
          and "imageRepository" not in by_name["memex"],
          "each row carries the image its OWN record declares, joined on repository AND id, and no "
          "key where the record declares none")
    check([lock.extract_record_image_name(json.dumps({"content": {"imageRepository": value}}))
           for value in ("meshweaver.azurecr.io/memex-portal-ai", "acr.example.io/memex-control",
                         "memex-control", "", "Not A Repo", "localhost:5000/team/portal")]
          == ["memex-portal-ai", "memex-control", "memex-control", None, None, "team/portal"],
          "the record's image NAME drops any registry host, keeps a bare name, and refuses a blank "
          "or malformed value")

    # Two ids, one host: the second would be verified with the first's credentials.
    rows, _, blockers = derive([_scan("Systemorph/Memex", [
        ("memex", "same.example.com", "deployments/aks/memex/values.memex.yaml"),
        ("twin", "same.example.com", "deployments/aks/twin/values.twin.yaml")])], {})
    check(any("resolve to" in b for b in blockers),
          "two installations on one host is a RED")

    # …and the same host SPELLED DIFFERENTLY is the same host. A case-sensitive dedup key walks
    # straight through the arm above and hands one portal two names (caught in review on #4390).
    rows, _, blockers = derive([_scan("Systemorph/Memex", [
        ("memex", "Same.Example.COM.", "deployments/aks/memex/values.memex.yaml"),
        ("twin", "same.example.com", "deployments/aks/twin/values.twin.yaml")])], {})
    check(rows == [{"name": "memex", "baseUrl": "https://Same.Example.COM."}]
          and any("resolve to the same host" in b
                  and "https://Same.Example.COM." in b and "https://same.example.com" in b
                  for b in blockers),
          "one host in two spellings is a RED naming BOTH spellings as written, and the "
          "overlay's own spelling survives")

    # A roster entry naming nothing exempts nothing and hides the next one.
    rows, _, blockers = derive(TWO_LIVE, {"ghost": ("retired", "long gone", "")})
    check(any("`ghost`" in b for b in blockers),
          "a stale instances.json entry is a RED")

    # The emission itself: a passing derivation must write BOTH keys, because a matrix that is
    # never emitted skips the verify job just as an empty one does.
    with tempfile.TemporaryDirectory() as tmp:
        out = Path(tmp) / "out"
        out.touch()
        os.environ["GITHUB_OUTPUT"] = str(out)
        try:
            derived_sources, source_blockers = derive_sources(SOURCE_SCANS)
            rows, excluded, blockers = derive(TWO_LIVE, {})
            code = report(rows, excluded, blockers + source_blockers,
                          ["Systemorph/Memex"], derived_sources)
        finally:
            del os.environ["GITHUB_OUTPUT"]
        text = out.read_text(encoding="utf-8")
    check(code == 0 and "instances=[{" in text and "count=2" in text
          and "sources=FundReporting=https://github.com/Systemorph/MeshWeaver.FundReporting" in text
          and f"digest={roster_digest(rows, derived_sources)}" in text,
          "a passing derivation emits the roster, denominator, registry sources and roster digest")

    # ── --slot: one verify job's row, re-derived and held to the preflight's (#3848) ─────────────
    # The roster cannot cross a job boundary (a job output containing a masked name is DROPPED), so
    # each verify job derives it again. These arms are what keeps "derived again" from meaning
    # "derived something else".
    digest = roster_digest(rows, derived_sources)

    # The committed roster's repositories, as the fixtures spell them. Only these can be public.
    public = frozenset({"systemorph/memex"})

    def slot_run(slot, count, expected, slot_rows=rows, slot_sources=derived_sources,
                 owners=None):
        if owners is None:      # the ordinary fleet: every row declared by the committed repository
            owners = {(row["name"], row["baseUrl"]): "Systemorph/Memex" for row in slot_rows}
        with tempfile.TemporaryDirectory() as tmp:
            env_file = Path(tmp) / "env"
            env_file.touch()
            os.environ["GITHUB_ENV"] = str(env_file)
            try:
                code = resolve_slot(slot_rows, slot_sources, slot, count, expected, owners, public)
            finally:
                del os.environ["GITHUB_ENV"]
            return code, env_file.read_text(encoding="utf-8")

    code, env_text = slot_run("1", "2", digest)
    check(code == 0 and f"INSTANCE_NAME={rows[1]['name']}\n" in env_text
          and f"BASE_URL={rows[1]['baseUrl']}\n" in env_text
          and f"AUDIENCE={rows[1]['baseUrl']}\n" in env_text
          and f"SOURCES={derived_sources}\n" in env_text,
          "a slot resolves to ITS row of the re-derived roster, with the source map")
    # A row CALLED through the gate: BASE_URL is the gate's proxy base, the AUDIENCE stays its identity.
    gated = [r for r in rows if r.get("callUrl")]
    if gated:
        gi = rows.index(gated[0])
        code, env_text = slot_run(str(gi), "2", digest)
        check(code == 0 and f"BASE_URL={gated[0]['callUrl']}\n" in env_text
              and f"AUDIENCE={gated[0]['baseUrl']}\n" in env_text,
              "a gated row calls its gate proxy base and mints its token for its own identity")
    else:
        check(False, "the slot fixture carries a row called through the gate")
    code, env_text = slot_run("0", "2", digest)
    check(code == 0 and f"INSTANCE_NAME={rows[0]['name']}\n" in env_text
          and "INSTANCE_PRIVATE=false\n" in env_text,
          "slot 0 resolves to the first row — slots are positions in the sorted roster — and a "
          "row the private roster does not name is NOT private")

    # ── A PRIVATE row: its module list must not leave the run (this repository is public) ───────
    private_rows = [{"name": "globex-test", "baseUrl": "https://portal.globex.example"},
                    {"name": "memex", "baseUrl": "https://memex.systemorph.com"}]
    owners = {("globex-test", "https://portal.globex.example"): "Systemorph/Umbrella.Memex",
              ("memex", "https://memex.systemorph.com"): "Systemorph/Memex"}
    for label, document in (
        ("its instance id", '{"instances":[{"id":"globex-test"}]}'),
        ("its host", '{"instances":[{"host":"PORTAL.globex.example"}]}'),
        ("its declaring repository", '{"repositories":{"Systemorph/Umbrella.Memex":{}}}'),
    ):
        os.environ[lock.PRIVATE_ROSTER_ENV] = document
        try:
            private_digest = roster_digest(private_rows, derived_sources)
            code0, env0 = slot_run("0", "2", private_digest, slot_rows=private_rows, owners=owners)
            code1, env1 = slot_run("1", "2", private_digest, slot_rows=private_rows, owners=owners)
        finally:
            del os.environ[lock.PRIVATE_ROSTER_ENV]
        check(code0 == 0 and "INSTANCE_PRIVATE=true\n" in env0
              and code1 == 0 and "INSTANCE_PRIVATE=false\n" in env1,
              f"a row the private roster names by {label} is PRIVATE, and its public neighbour is not")

    # 🚨 A SHORT private id is still private. The log-mask set drops values under four characters
    # (a one-character mask shreds the log); the classification set must not.
    short_rows = [{"name": "memex", "baseUrl": "https://memex.systemorph.com"},
                  {"name": "x9", "baseUrl": "https://portal.short.example"}]
    os.environ[lock.PRIVATE_ROSTER_ENV] = '{"instances":[{"id":"x9"}]}'
    try:
        short_private = [is_private_row(row, "Systemorph/Memex", public) for row in short_rows]
        mask_set = lock.private_roster_values()
    finally:
        del os.environ[lock.PRIVATE_ROSTER_ENV]
    check(short_private == [False, True] and mask_set == [],
          "a two-character private id is PRIVATE although it is too short to be a log mask, and "
          "it does not make its neighbour private")

    # 🚨 ONE id, TWO repositories, one of them retired. A lookup keyed by the bare id would hand
    # the LIVE private row whichever repository was iterated last — here the public one.
    collision = [
        _scan("Systemorph/Umbrella.Memex", [
            ("memex", "portal.globex.example", "deployments/aks/memex/values.memex.yaml")]),
        _scan("Systemorph/Memex", [
            ("memex", "memex.systemorph.com", "deployments/aks/memex/values.memex.public.yaml")]),
    ]
    collision_roster = {"Systemorph/Memex:memex": ("retired", "moved", "Systemorph/Memex")}
    collided, collision_blockers = lock.build_instances(collision, collision_roster, probe=_no_probe)
    collision_rows, _, derive_blockers = derive(collision, collision_roster)
    collision_owners = row_owners(collided)
    os.environ[lock.PRIVATE_ROSTER_ENV] = '{"repositories":{"Systemorph/Umbrella.Memex":{}}}'
    try:
        verdicts = [is_private_row(row, collision_owners.get((row["name"], row["baseUrl"]), ""),
                                   public)
                    for row in collision_rows]
        naive = {instance.id: instance.gh_repo for instance in collided}
        naive_verdicts = [is_private_row(row, naive.get(row["name"], ""), public)
                          for row in collision_rows]
    finally:
        del os.environ[lock.PRIVATE_ROSTER_ENV]
    check(not collision_blockers and not derive_blockers
          and collision_rows == [{"name": "memex", "baseUrl": "https://portal.globex.example"}]
          and verdicts == [True],
          "a live private row sharing its id with a retired public installation is PRIVATE")
    check(naive_verdicts == [False],
          "…and the control: the name-keyed lookup this replaced classifies that same row PUBLIC")

    # 🚨 THE DIGEST IS KEYED. Without the private roster the salt is empty while rows can still be
    # private, so the key is what keeps the public value from confirming a guessed name.
    os.environ.pop(lock.PRIVATE_ROSTER_ENV, None)
    unkeyed = roster_digest(rows, derived_sources)
    os.environ[DIGEST_KEY_ENV] = "key-one"
    try:
        keyed_one = roster_digest(rows, derived_sources)
        keyed_again = roster_digest(rows, derived_sources)
        os.environ[DIGEST_KEY_ENV] = "key-two"
        keyed_two = roster_digest(rows, derived_sources)
    finally:
        del os.environ[DIGEST_KEY_ENV]
    check(keyed_one == keyed_again and len({unkeyed, keyed_one, keyed_two}) == 3
          and all(is_digest(value) for value in (unkeyed, keyed_one, keyed_two)),
          "the digest depends on the key (two keys, two digests; no key, a third) and is stable "
          "under one key — so the same roster cannot be confirmed without the secret")

    # 🚨 A CLIENT'S REGISTRY SOURCES. They are in no roster, so only provenance can classify them.
    source_scans = [
        _scan("Systemorph/Memex", [], sources=[
            ("Plugins", "https://github.com/Systemorph/MeshWeaver.Plugins", "Deployments/memex.json")]),
        _scan("Systemorph/Umbrella.Memex", [], sources=[
            ("Plugins", "https://github.com/Systemorph/MeshWeaver.Plugins", "Deployments/a.json"),
            ("GlobexRisk", "https://github.com/Globex/Risk.Modules", "Deployments/a.json")]),
    ]
    two_sources, _ = derive_sources(source_scans)
    import contextlib
    import io
    with tempfile.TemporaryDirectory() as tmp:
        summary_file = Path(tmp) / "summary"
        os.environ["GITHUB_STEP_SUMMARY"] = str(summary_file)
        os.environ.pop("GITHUB_OUTPUT", None)
        printed = io.StringIO()
        try:
            with contextlib.redirect_stdout(printed):
                report(rows, [("Systemorph/Umbrella.Memex:q7", "retired", "gone")], [],
                       ["Systemorph/Memex", "Systemorph/Umbrella.Memex"], two_sources,
                       redact=redactor([], ["Systemorph/Memex", "Systemorph/Umbrella.Memex"],
                                       public, source_scans))
        finally:
            del os.environ["GITHUB_STEP_SUMMARY"]
        log_text, summary_text = printed.getvalue(), summary_file.read_text(encoding="utf-8")
    check(private_sources(source_scans, public) == [("GlobexRisk", "https://github.com/Globex/Risk.Modules")]
          and private_sources(source_scans, None) != []
          and all("Globex" not in text and "Risk.Modules" not in text and "Umbrella" not in text
                  and "MeshWeaver.Plugins" in text and "<private>" in text
                  for text in (log_text, summary_text)),
          "a source only an uncommitted repository declares is `<private>` in log AND summary; a "
          "source a committed repository also declares is named; the summary's excluded line "
          "does not name a private repository")
    os.environ["GITHUB_ACTIONS"] = "true"
    printed = io.StringIO()
    try:
        with contextlib.redirect_stdout(printed):
            masked_sources = mask_private_sources(source_scans, public)
    finally:
        del os.environ["GITHUB_ACTIONS"]
    check(masked_sources == 3 and "::add-mask::https://github.com/Globex/Risk.Modules\n" in printed.getvalue()
          and "MeshWeaver.Plugins" not in printed.getvalue(),
          "a private source's URL, pair and name are masked; a public source is not")

    # 🚨 THE SECRET IS MISSING. With no private roster at all, a client repository's row must
    # still be private: public is what has to be shown (a COMMITTED repository), never private.
    os.environ.pop(lock.PRIVATE_ROSTER_ENV, None)
    client_row = {"name": "globex-test", "baseUrl": "https://portal.globex.example"}
    check(is_private_row(client_row, "Systemorph/Umbrella.Memex", public)
          and is_private_row(client_row, "", public)
          and is_private_row(rows[0], "Systemorph/Memex", None)
          and not is_private_row(rows[0], "Systemorph/Memex", public),
          "with NO private roster: a row from an uncommitted repository, from an unknown one, or "
          "with no committed table at all is PRIVATE; only a committed repository's row is public")
    code, env_text = slot_run("0", "2", digest, owners={})
    check(code == 0 and "INSTANCE_PRIVATE=true\n" in env_text,
          "a slot whose declaring repository is unknown resolves PRIVATE")
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp) / ".github" / "acr-retention"
        folder.mkdir(parents=True)
        (folder / lock.ROSTER_PATH).write_text(
            '{"repositories": {"Systemorph/Memex": {}}, "instances": []}', encoding="utf-8")
        os.environ[lock.PRIVATE_ROSTER_ENV] = '{"repositories":{"Systemorph/Umbrella.Memex":{}}}'
        try:
            committed = committed_repositories(tmp)
        finally:
            del os.environ[lock.PRIVATE_ROSTER_ENV]
        check(committed == public and committed_repositories(str(Path(tmp) / "absent")) == frozenset(),
              "the public set is the COMMITTED file's repositories only — never the private "
              "roster's — and an unreadable file yields none")

    # 🚨 A SHORT private id in a BLOCKER and in an EXCLUDED line. No mask can cover two characters,
    # and both lines are built from the id, host and repository verbatim.
    short_scans = [
        _scan("Systemorph/Memex", [
            ("memex", "memex.systemorph.com", "deployments/aks/memex/values.memex.public.yaml")]),
        _scan("Systemorph/Umbrella.Memex", [
            ("x9", None, "deployments/aks/x9/values.x9.yaml"),
            ("q7", "q7.globex.example", "deployments/aks/q7/values.q7.yaml")]),
    ]
    short_roster = {"Systemorph/Umbrella.Memex:q7": ("retired", "q7 was moved", "Systemorph/Umbrella.Memex")}
    short_instances = lock.build_instances(short_scans, short_roster, probe=_no_probe)[0]
    short_derived, short_excluded, short_blockers = derive(short_scans, short_roster)
    scanned = ["Systemorph/Memex", "Systemorph/Umbrella.Memex"]
    shown = {}
    for label, redact in (("redacted", redactor(short_instances, scanned, public)),
                          ("raw", lambda text: text)):
        printed = io.StringIO()
        with contextlib.redirect_stdout(printed):
            code = report(short_derived, short_excluded, short_blockers, scanned, "", redact=redact)
        shown[label] = printed.getvalue()
    leaks = [needle for needle in ("x9", "q7", "globex", "Umbrella")
             if re.search(r"(?<![A-Za-z0-9])" + needle, shown["redacted"])]
    check(code == 1 and short_excluded and short_blockers and not leaks
          and "<private>" in shown["redacted"] and "Systemorph/Memex" in shown["redacted"],
          "a blocker and an excluded line about a private installation with a TWO-character id "
          "print neither its id, its host nor its repository; the public repository is still named")
    check(all(needle in shown["raw"] for needle in ("x9", "q7", "Umbrella")),
          "…and the control: the same report without the redactor prints all of them")

    # 🚨 A row private ONLY through its repository: its name and host are in no secret, so nothing
    # masks them — the preflight's report must not print them, in the log or the summary.
    with tempfile.TemporaryDirectory() as tmp:
        summary_file = Path(tmp) / "summary"
        os.environ["GITHUB_STEP_SUMMARY"] = str(summary_file)
        os.environ.pop("GITHUB_OUTPUT", None)
        printed = io.StringIO()
        try:
            with contextlib.redirect_stdout(printed):
                code = report(private_rows, [], [], ["a"], derived_sources,
                              frozenset({"globex-test"}))
        finally:
            del os.environ["GITHUB_STEP_SUMMARY"]
        shown = printed.getvalue() + summary_file.read_text(encoding="utf-8")
    check(code == 0 and "globex" not in shown and "slot 0: a private roster row" in shown
          and "memex.systemorph.com" in shown,
          "the report names a public row and only COUNTS a private one, in log and summary")
    os.environ["GITHUB_ACTIONS"] = "true"
    os.environ[lock.PRIVATE_ROSTER_ENV] = '{"repositories":{"Systemorph/Umbrella.Memex":{}}}'
    printed = io.StringIO()
    try:
        with contextlib.redirect_stdout(printed):
            masked_count = mask_private_instances(collided, public)
    finally:
        del os.environ["GITHUB_ACTIONS"]
        del os.environ[lock.PRIVATE_ROSTER_ENV]
    check(masked_count == 3 and "::add-mask::portal.globex.example" in printed.getvalue()
          and "::add-mask::memex\n" in printed.getvalue()
          and "memex.systemorph.com" not in printed.getvalue(),
          "the derived host and id of a repository-private installation are masked; a public "
          "installation's are not")

    for label, args in (
        ("a slot beyond the roster", ("2", "2", digest)),
        ("a non-numeric slot", ("memex", "2", digest)),
        ("a count the preflight never delivered", ("0", "", digest)),
        ("a zero count", ("0", "0", digest)),
        ("a digest the preflight never delivered (the dropped-output shape)", ("0", "2", "")),
        ("a roster that changed size between the jobs", ("0", "3", digest)),
        ("a roster of the same size and different content", ("0", "2", "_".join("0" * DIGEST_DIGITS))),
    ):
        code, env_text = slot_run(*args)
        check(code == 1 and env_text == "",
              f"{label} is a RED that names no installation to verify")
    moved = [dict(rows[0]), {"name": rows[1]["name"], "baseUrl": "https://moved.example.com"}]
    code, env_text = slot_run("1", "2", digest, slot_rows=moved)
    check(code == 1 and env_text == "",
          "an installation whose host moved between the jobs is a RED, not a verdict landed elsewhere")
    code, env_text = slot_run("0", "2", digest,
                              slot_sources=derived_sources + " Extra=https://x.example")
    check(code == 1 and env_text == "",
          "a source map that changed between the jobs is a RED")
    os.environ[lock.PRIVATE_ROSTER_ENV] = '{"instances":[{"id":"globex-test"}]}'
    try:
        salted = roster_digest(rows, derived_sources)
    finally:
        del os.environ[lock.PRIVATE_ROSTER_ENV]
    check(salted != digest and is_digest(salted) and is_digest(digest),
          "the digest is salted with the private roster — the public value cannot confirm a "
          "guessed name — and has the digest's exact shape")

    # 🚨 THE DIGEST CANNOT CONTAIN A MASKED VALUE, whatever the value is. A plain decimal digest
    # could: an all-digit installation id or a numeric secret (a GitHub App id) is a substring of
    # a 78-digit number often enough to matter, and a job output containing a masked value is
    # dropped. Hold the property two ways: the rule, and a brute-force search for a counterexample.
    hostile = ["1234", "0000", "4242", "12", "987654", "cafe", "beef", "memex", "globex-test",
               "portal.globex.example", "Systemorph/Umbrella.Memex", "1.2.3.4", "a_b", "12_34"]
    check(not any(digest_can_contain(value) for value in hostile),
          "no identifier, host, repository, word or multi-digit number can occur inside a digest")
    check(digest_can_contain("4_2") and digest_can_contain("_7_") and not digest_can_contain("42"),
          "the containment rule is not vacuous: only a digit/underscore alternation can occur")
    found = 0
    for variant in range(3000):
        candidate = roster_digest(rows, f"{derived_sources} Probe{variant}=https://x.example")
        if not is_digest(candidate):
            found += 1
        found += sum(1 for width in (2, 3, 4)
                     for number in ("12", "123", "1234", "00", "000", "0000", "99", "4242")
                     if len(number) == width and number in candidate)
    check(found == 0,
          "3000 different digests: none contains any 2-, 3- or 4-digit number (a plain decimal "
          "digest contains `1234` within a few hundred)")
    plain = sum(1 for variant in range(3000)
                if "1234" in roster_digest(rows, f"{derived_sources} P{variant}=https://x.example")
                .replace("_", ""))
    check(plain > 0,
          "…and the control: the SAME 3000 digests with the separators removed do contain `1234`, "
          "so the search above can find what it is looking for")

    # 🚨 THE SCANS HANDED TO A SLOT MUST DERIVE THE SAME ROSTER AS THE ONES THE PREFLIGHT READ — the
    # slot's digest check is only as good as this round trip, so drive it with every field populated
    # (tuples, a frozenset inside a tuple, a None host) and compare the derivation, not the bytes.
    full = _scan("Systemorph/Memex", TWO_LIVE[0].instances + [("memex-x", None, "deployments/x.yaml")],
                 sources=SOURCE_SCANS[0].sources, source_errors=[("a", "b")])
    full.pins = [("r", "t", "w")]
    full.records = [("rec.json", True, frozenset({"a", "b"}))]
    full.withheld_paths = ["p"]
    text = dump_scans([full, SOURCE_SCANS[1]], ["Systemorph/Memex", "Systemorph/Umbrella.Memex"])
    back_repos, back = load_scans(text)
    for label, bad_scan in (("a frozenset field", {"pins": frozenset({"x"})}),):
        broken = _scan("Systemorph/Memex", [])
        for name, value in bad_scan.items():
            setattr(broken, name, value)
        try:
            dump_scans([broken], [])
            raised = False
        except ValueError:
            raised = True
        check(raised, f"the codec refuses {label} it could not restore, instead of round-tripping a dict")
    try:
        load_scans('{"version": 1, "scans": [{"gh_repo": "a/b"}]}')
        raised = False
    except ValueError:
        raised = True
    check(raised, "a scan entry with fields missing is refused, never filled with defaults")
    check(back_repos == ["Systemorph/Memex", "Systemorph/Umbrella.Memex"] and len(back) == 2
          and back[0].records == full.records and back[0].instances == full.instances
          and isinstance(back[0].instances[0], tuple) and back[0].source_errors == [("a", "b")],
          "scans round-trip through the encrypted hand-over with tuples and frozensets intact")
    check(derive_sources(back) == derive_sources([full, SOURCE_SCANS[1]])
          and derive(back, [])[0] == derive([full, SOURCE_SCANS[1]], [])[0],
          "a slot deriving from the handed-over scans gets the preflight's roster and source map")
    for label, bad in (("not JSON", "{"), ("another version", '{"version": 2, "scans": []}'),
                       ("an unknown field", '{"version": 1, "scans": [{"gh_repo": "a/b", "evil": 1}]}'),
                       ("no scans list", '{"version": 1}')):
        try:
            load_scans(bad)
            raised = False
        except ValueError:
            raised = True
        check(raised, f"a scans file that is {label} is refused, never a partial roster")

    if failures:
        print(f"::error::--self-test: {failures} arm(s) did not behave as documented.")
        return 1
    print("derive-combo-instances --self-test: every arm fires and stays silent.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Derive the combo-verification instance roster.")
    parser.add_argument("--repos", help="comma-separated owner/name list to scan")
    parser.add_argument("--discover", action="store_true",
                        help="enumerate the fleet from the App installation this token belongs to")
    parser.add_argument("--root", help="read one repository from a local checkout instead")
    parser.add_argument("--self-test", action="store_true",
                        help="prove every refusal fires; no network")
    parser.add_argument("--slot", help="resolve ONE row of the roster (a verify job's matrix slot) "
                                       "into $GITHUB_ENV instead of reporting the whole roster")
    parser.add_argument("--save-scans", help="write the fleet scans (JSON, PLAINTEXT — the workflow "
                                             "encrypts it before it leaves the job) to this path")
    parser.add_argument("--load-scans", help="read the fleet scans from this path instead of the "
                                             "GitHub API (a verify slot's copy of the preflight's)")
    parser.add_argument("--expect-count", default="",
                        help="with --slot: the instance count the preflight derived")
    parser.add_argument("--expect-digest", default="",
                        help="with --slot: the roster digest the preflight derived")
    args = parser.parse_args()

    if args.self_test:
        return self_test()

    # 🚨 MASK FIRST, before ANY output. GitHub applies `::add-mask::` only to lines emitted AFTER
    # it, and the very next print lists every discovered repository — a client estate's among them
    # once the private roster is merged. Registered after that print, the mask covered nothing the
    # print had already put in the public log. Not under --self-test (its fixtures are not secrets).
    lock.mask_private_roster()      # public log: the private roster's identifiers stay private

    loaded_scans = None
    if args.load_scans and (args.discover or args.repos or args.root):
        parser.error("--load-scans replaces --discover/--repos/--root; give only one source of scans")
    if args.load_scans:
        # The file names the repositories the preflight read; a failure is a red naming it, never a
        # fall back to the API, which would hide the artifact going missing.
        try:
            repos, loaded_scans = load_scans(Path(args.load_scans).read_text(encoding="utf-8"))
        except (OSError, ValueError) as e:
            print(f"::error::--load-scans {args.load_scans}: {e}")
            return 1
    elif args.root:
        repos = [args.repos or "local"]
    elif bool(args.repos) == bool(args.discover):
        parser.error("give exactly one of --repos, --discover or --root")
    else:
        repos = (lock.consistency.discover_repos() if args.discover
                 else [r.strip() for r in args.repos.split(",") if r.strip()])

    # 🚨 The instrument before the measurement, on EVERY run and not only under --self-test.
    problems = extractor_control()
    if problems:
        print("::error::the overlay installation extractor failed its own control:")
        for problem in problems:
            print(f"  • {problem}")
        return 1

    if os.environ.get("GITHUB_ACTIONS") == "true" and not args.root:
        print(ghrest.rate_budget_line("fleet-reader installation, before the derivation"), flush=True)
    public_repos = committed_repositories(args.root or ".")
    print(f"deriving the combo-verification roster from {len(repos)} repository(ies): "
          + ", ".join(repo if repo.lower() in public_repos else "<private>" for repo in repos))
    roster, roster_problems = lock.read_instance_roster(args.root or ".")
    scans = loaded_scans if loaded_scans is not None else read_scans(repos, args.root)
    if args.save_scans:
        if any(scan.unreadable for scan in scans):
            print("::notice::a repository was unreadable; the scans are not saved (the run is NO VERDICT or red).")
        else:
            Path(args.save_scans).write_text(dump_scans(scans, repos), encoding="utf-8")
    # 🚨 PRIVACY BEFORE ANY LINE ABOUT AN INSTALLATION. Which rows are private is decided here, and
    # every derived identifier of a private installation is masked here — before `derive` builds a
    # blocker naming one, and before `report` or `resolve_slot` prints anything.
    instances = lock.build_instances(scans, roster, probe=_no_probe)[0]
    mask_private_instances(instances, public_repos)
    mask_private_sources(scans, public_repos)
    owners = row_owners(instances)
    redact = redactor(instances, repos, public_repos, scans)
    rows, excluded, blockers = derive(scans, roster)
    sources, source_blockers = derive_sources(scans)
    all_blockers = roster_problems + blockers + source_blockers
    spent = rate_limit_verdict(all_blockers)
    if spent:
        if os.environ.get("GITHUB_ACTIONS") == "true":
            print(ghrest.rate_budget_line("fleet-reader installation, after the refusal"), flush=True)
        print(f"::error::{spent}")
        return 1
    if os.environ.get("GITHUB_ACTIONS") == "true" and not os.environ.get(DIGEST_KEY_ENV, "").strip():
        all_blockers.append(
            f"{DIGEST_KEY_ENV} is empty. The roster digest that crosses the job boundary is an "
            "HMAC, and without a key it is a plain hash of installation names — a public value "
            "that would confirm a guessed private name. The workflow maps a secret into this "
            "variable for BOTH the preflight's derivation and each verify job's slot step.")
    if args.slot is not None and not all_blockers:
        return resolve_slot(rows, sources, args.slot, args.expect_count, args.expect_digest,
                            owners, public_repos)
    private_names = frozenset(
        row["name"] for row in rows
        if is_private_row(row, owners.get((row["name"], row["baseUrl"]), ""), public_repos))
    # With --slot AND blockers this falls through on purpose: report() prints them and exits 1.
    return report(rows, excluded, all_blockers, repos, sources, private_names, redact)


if __name__ == "__main__":
    sys.exit(main())
