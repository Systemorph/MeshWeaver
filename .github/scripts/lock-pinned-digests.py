#!/usr/bin/env python3
"""lock-pinned-digests.py — protect every manifest the fleet PINS, by locking it in the registry.

(The name on this first line is load-bearing in the same way compile-check.py's,
check-pinned-digests.py's and check-pin-set-consistency.py's are: a lane that fetches this file at
the platform ref can refuse a body whose first 400 bytes do not name it.)

WHY THIS EXISTS (MeshWeaver#3438 requirement 1, 2026-09-07)
-----------------------------------------------------------
ACR's nightly `purge-old-images` task deleted the manifests MeshWeaver.Education's `main` pinned.
Every run of that repo's `Disposable-mesh gate` then died at `manifest unknown` before a single
content gate executed — INCLUDING `main`'s own nightly, so the repository lost its gate and its
green baseline in the same instant. Education, Manufacturing and SocialMedia went down together at
2026-09-05T15:29Z.

`check-pinned-digests.py` (#3462) is the GUARD half: it asks, after the fact, whether each pinned
digest still exists, and turns a mute fleet-wide wedge into one named red. It does not stop the
deletion. THIS is the other half: it stops the deletion, by deriving protection from the live pin
set instead of from a human remembering.

    `acr purge` SKIPS LOCKED MANIFESTS BY DEFAULT. Deleting one needs the explicit
    `--include-locked`, and neither step of `purge-old-images` passes it (verified against the live
    task definition, 2026-09-07 — the definition is recorded in .github/acr-retention/). So
    `deleteEnabled: false` on a manifest is a HARD protection against this exact configuration,
    not a hint.

Five manifests were locked BY HAND on 2026-09-06 to stop the bleeding. A hand list is the defect,
not the fix: it is only ever correct on the day it is written. This job re-derives the set nightly,
at 01:00 UTC — two hours before the 03:00 purge.

🚨 IT LOCKS. IT DOES NOT UNLOCK.
--------------------------------
Releasing a lock is the only direction that can DESTROY data, and it is unsafe in exactly the
situation where the extractor is wrong: a pin this scan cannot see is spelled identically to a pin
that is not there, so "nothing pins this any more" and "I failed to read the thing that pins it"
produce the same answer. The release arm is therefore:

  * always COMPUTED and PRINTED, so the stale-lock debt is visible and cannot grow silently;
  * never acted on unless `MW_ACR_RELEASE_UNPINNED=true` (or `--release-unpinned`) is set by a
    person, AND the run is free of every blocker below.

The asymmetry is deliberate and it is the whole safety argument: a stale lock costs one manifest's
unshared layers; a wrong release costs an outage. Memex#122 — a purged pinned tag — served the
public brand site 503 for ~11 hours and nothing alerted.

LOCKS ARE APPLIED ON A DEGRADED RUN; RELEASES ARE NOT. A lock cannot destroy anything, so when the
sweep is partial the safe move is to protect what WAS found and still fail red. A release on a
partial sweep is precisely the outage. Both facts are printed.

WHY `--delete-enabled false` AND NOT ALSO `--write-enabled false`
-----------------------------------------------------------------
`deleteEnabled: false` is exactly and only what `acr purge` skips on. `writeEnabled: false`
additionally refuses a manifest PUT for that digest — and the release pipeline PROMOTES by
retagging in ACR (`release.yml`: `docker buildx imagetools create --tag $ACR/$repo:$VERSION
$ACR/$repo:$SHORT`), which is a manifest PUT of an already-present digest under a new tag. So a
write-lock buys NO extra purge protection and may cost a promotion. (Reasoned from the mechanism,
not measured: confirming it needs an actual retag against a write-locked manifest.) This job
therefore locks DELETE only — the strictly smaller grant for the strictly sufficient effect — and it
never relaxes an attribute somebody else set: a manifest already carrying `writeEnabled: false` is
reported and left exactly as it is.

THE PIN SET IS THE UNION OF TWO AXES, AND ONE OF THEM IS INVISIBLE TO THE OTHER
-------------------------------------------------------------------------------
  AXIS 1  digests pinned in the satellites' `.github/workflows` — what #3462 sweeps.
  AXIS 2  image TAGS pinned in the deployment overlays (Memex#141). `check-pinned-digests.py`
          reads `.github/workflows` and enumerates NONE of these, so a lock set built from axis 1
          alone leaves every overlay-pinned manifest unprotected. Memex#122's victim was pinned
          exactly that way.

Measured 2026-09-07: axis 2 is `meshweaver.azurecr.io/memex-portal-ai:3.0.0-ci.7926` and its
migration twin (memex + memex-cloud), `memex-portal-next:3.0.0-next.43`, `hosting-operator:1.0.0`,
the fabrikam overlay's `3.0.0-rc9.ci.7601` pair, and core's `whisper-swiss-german:1.7.4`.

🚨 NO SECOND EXTRACTOR FOR AXIS 1. This script IMPORTS `check-pin-set-consistency.py` and uses its
`extract()`, so there is exactly one definition in this repository of what a digest pin IS.
`check-pin-set-consistency.py` and `check-pinned-digests.py` already share their shapes on purpose;
the self-test here asserts that the two AGREE on one fixture, so a future edit that diverges them
reddens rather than silently splitting the fleet's idea of a pin in two.

Axis 2 is a different subject with a different shape (a TAG, in a helm overlay, not a digest in a
workflow) and it necessarily has its own reader. Its scope is deliberately narrow, and the boundary
is measured rather than guessed: `values*.yml` / `values*.yaml` under a `deploy/` or `deployments/`
path segment. Widening it to every YAML/JSON under `deploy/` was tried and rejected — the hosting
operator's `deploy/hosting-operator/test/fixtures/**` (MeshWeaver.Plugins; core's `deploy/aks/operator` until it moved) carry image references to tags that never existed
(`memex-portal-ai:3.0.0-rc8.ci.5000`), which would red this job nightly over test fixtures, and
`deploy/aks/manifests/observability/log-watcher.yaml` names the FLOATING tag `:latest`, which has
no fixed manifest to protect.

WHAT MAKES IT RED (fail closed — an unswept repository must never read as a swept one)
---------------------------------------------------------------------------------------
  * a repository whose workflows or whose git tree could not be read;
  * a truncated git tree (GitHub's `truncated: true`) — an unknown number of unread files;
  * a pin-shaped declaration whose value is not a digest (I4 — placeholder vacuity);
  * a digest whose ACR repository cannot be determined (I5 — an unclassified pin has NOT been
    checked, and for LOCKING it is worse than unchecked: there is no manifest to lock);
  * an overlay tag that does not resolve, or a pinned digest that is already gone;
  * an INDETERMINATE registry answer — az failing for any reason other than the registry's own
    `manifest unknown`;
  * ZERO pins on either axis. Both were non-zero when this was written, so a zero means the
    extractor stopped matching, not that pinning stopped;
  * a lock that was requested and did not take.

USAGE
-----
  lock-pinned-digests.py --discover                  report what it WOULD lock (no mutation)
  lock-pinned-digests.py --discover --apply          …and actually lock it
  lock-pinned-digests.py --repos Systemorph/A,…      scan exactly these repositories
  lock-pinned-digests.py --check-retention-record .  assert the committed retention record still
                                                     describes a purge a lock can protect against
  lock-pinned-digests.py --self-test                 prove both arms fire, offline

Exit 0 only when every pin found is protected and nothing was blocked.
"""

from __future__ import annotations

import argparse
import base64
import contextlib
import functools
import hashlib
import importlib.util
import io
import json
import os
import shlex
import re
import socket
import sys
import tempfile
import textwrap
import threading
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor, as_completed
from urllib.parse import quote, unquote, urlencode, urlsplit
from dataclasses import dataclass, field
from pathlib import Path

REGISTRY_DEFAULT = "meshweaver"
HERE = Path(__file__).resolve().parent


# ── The ONE definition of a digest pin, imported rather than rewritten ──────────────────────────
#
# 🚨 A third extractor would break the property `check-pin-set-consistency.py` was built with —
# "the two scripts deliberately share their extraction SHAPES … so they can never disagree about
# what a pin IS". Importing is how that stays true by construction rather than by review.


def _load(name: str, filename: str):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    if spec is None or spec.loader is None:      # pragma: no cover - packaging accident
        raise ImportError(f"cannot load {filename} from {HERE}")
    module = importlib.util.module_from_spec(spec)
    # 🚨 REGISTER BEFORE EXECUTING. `@dataclass` resolves its own annotations through
    # `sys.modules[cls.__module__]`, so a module executed while absent from `sys.modules` dies on
    # the first dataclass with `AttributeError: 'NoneType' object has no attribute '__dict__'`.
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


consistency = _load("mw_pin_set_consistency", "check-pin-set-consistency.py")
existence = _load("mw_pinned_digests", "check-pinned-digests.py")


# ── Axis 2: an image TAG pinned in a deployment overlay ────────────────────────────────────────

# Shape A — the whole reference on one line: `image: "meshweaver.azurecr.io/memex-portal-ai:3.0.0"`.
OVERLAY_INLINE_RE = re.compile(
    consistency.REGISTRY_HOST_RE
    + r"/(?P<repo>[A-Za-z0-9][A-Za-z0-9._/-]*):(?P<tag>[A-Za-z0-9_][A-Za-z0-9._-]*)"
)

# Shape B — helm's split convention, `repository:` on one line and `tag:` in the same mapping:
#
#     image:
#       repository: meshweaver.azurecr.io/whisper-swiss-german
#       tag: "1.7.4"
#
# It is not hypothetical and it is not rare: it is how BOTH MeshWeaver.Deploy's `deploy/whisper/helm`
# (this repository's until the service charts moved there) and Memex's vendored copy of it write
# their pin. A reader that saw only
# shape A would report those overlays as pinning NOTHING — the exact "not looked at, spelled the
# same as clean" confusion this whole family of gates exists to remove.
OVERLAY_REPOSITORY_RE = re.compile(
    r"^(?P<indent>[ \t]*)repository[ \t]*:[ \t]*(?P<quote>['\"]?)"
    + consistency.REGISTRY_HOST_RE
    + r"/(?P<repo>[A-Za-z0-9][A-Za-z0-9._/-]*?)(?P=quote)[ \t]*(?:#[^\r\n]*)?$"
)
OVERLAY_TAG_RE = re.compile(
    r"^(?P<indent>[ \t]*)tag[ \t]*:[ \t]*(?P<quote>['\"]?)"
    r"(?P<tag>[A-Za-z0-9_][A-Za-z0-9._-]*)(?P=quote)[ \t]*(?:#[^\r\n]*)?$"
)

# 🚨 SHAPE C — AN IMAGE IN A REGISTRY THIS LANE DOES NOT PROTECT.
#
# `REGISTRY_HOST_RE` matches `*.azurecr.io` and nothing else, which is correct — this lane locks
# manifests in ONE ACR. But an overlay that pins its images somewhere else then extracts as pinning
# NOTHING, and AXIS 3 said so in as many words: *"installation `build` runs core c84c6c0 and its
# overlay pins no image at all"*. That sentence was FALSE on 2026-09-13 — the overlay pins
# `cr.meshweaver.cloud/memex-portal-ai:3.0.0-ci.8411` and its migration twin — and the fleet's own
# registry is where new installations are provisioned (`fabrikam` pins there too). An instrument that
# answers "pins nothing" about an overlay with two pins in it is the confidently-wrong shape this
# whole family of gates exists to remove, and it reads as a broken extractor rather than as an
# installation outside this registry.
#
# So foreign references are EXTRACTED and NAMED. They are never locked — nothing here can write to
# another registry — but "this installation's images are in <host>, which this run does not
# protect" and "this overlay pins nothing" are different facts with different fixes.
FOREIGN_INLINE_RE = re.compile(
    r"(?<![A-Za-z0-9._/-])(?P<host>[a-z0-9][a-z0-9-]*(?:\.[a-z0-9][a-z0-9-]*)+)"
    r"/(?P<repo>[A-Za-z0-9][A-Za-z0-9._/-]*):(?P<tag>[A-Za-z0-9_][A-Za-z0-9._-]*)"
)

# Shape B for a foreign registry — helm's split `repository:` + sibling `tag:`, the same convention
# the ACR path already handles. A foreign-only overlay written that way would otherwise extract as
# NOTHING and fall straight back into `pins no image at all`: this bug, in its second shape.
FOREIGN_REPOSITORY_RE = re.compile(
    r"^(?P<indent>[ \t]*)repository[ \t]*:[ \t]*(?P<quote>['\"]?)"
    r"(?P<host>[a-z0-9][a-z0-9-]*(?:\.[a-z0-9][a-z0-9-]*)+)"
    r"/(?P<repo>[A-Za-z0-9][A-Za-z0-9._/-]*?)(?P=quote)[ \t]*(?:#[^\r\n]*)?$"
)

# 🚨 A COMMENT IS PROSE, NOT A PIN — and this issue already paid for the lesson once: eleven of the
# thirty-one `sha256:` tokens in the 2026-09-08 hand count were comments, several of them narrating
# THIS incident inside the very files it broke, so a counter that does not exclude them over-reports
# by more than a third. Measured 2026-09-13 on the fleet's twelve overlays: of two `ghcr.io`
# references, ONE is a line of prose in `ci-runners` explaining what the runner image is built from.
# With an undeclared registry now a BLOCKER, a match inside a comment would red the lane over a
# sentence.
COMMENT_LINE_RE = re.compile(r"^[ \t]*#")


def without_comments(text: str) -> str:
    """The overlay with whole-line comments removed. Trailing `# …` is left alone — the shapes above
    already tolerate it, and cutting at a `#` would truncate a value that legitimately contains one."""
    return "\n".join("" if COMMENT_LINE_RE.match(line) else line for line in text.splitlines())


# 🚨 AN OVERLAY THAT DECLARES ITSELF NOT INSTALLED (MeshWeaver#7991). Several overlays are prepared and
# committed ahead of their install, which is a cluster mutation of its own (an ApplyChart
# InstanceAction the owner approves) — never a merge. Their header says so in the first words of a
# comment line: `# NOT INSTALLED by a merge. …` / `# NOT INSTALLED. …`. Nothing consumes the image they
# pin until that install, so an image that was never mirrored (the registry has no pull-through cache)
# is not a lost image: it is one that has not been needed yet. The lane used to red every night on it
# (`dockerhub/tailscale/tailscale:v1.104.4`), which is a red nobody can act on before the install.
#
# The marker is READ, never assumed: it must open a comment line inside the file's LEADING comment
# block (a phrase deep in the file, or mid-sentence, declares nothing), and it covers ONLY the
# "does not resolve" blocker of that overlay's own pins. What resolves is still locked, a pin shared
# with an installed overlay still blocks, and the skip is PRINTED with the overlay path. Installing
# the overlay means deleting that header line — the next run then checks its pins again like any other.
NOT_INSTALLED_RE = re.compile(r"^[ \t]*#[ \t]*NOT INSTALLED\b")


def declared_not_installed(text: str) -> str | None:
    """The marker line when the overlay's leading comment block opens a line with `NOT INSTALLED`,
    else None. Only the leading block is read: it ends at the first line that is neither blank nor a
    comment."""
    for line in text.splitlines():
        if not line.strip():
            continue
        if not COMMENT_LINE_RE.match(line):
            return None
        if NOT_INSTALLED_RE.match(line):
            return line.strip().lstrip("#").strip()
    return None

# A `${{ … }}` / `{{ … }}` value is a template, not a pin.
TEMPLATED_RE = re.compile(r"\{\{")

# A tag that MOVES has no fixed manifest to protect, and locking whatever it happens to point at
# today would pin the wrong bytes forever. These are reported as "floating", never locked.
FLOATING_TAGS = {"latest", "main", "master", "edge", "stable", "nightly"}

# 🚨 A LINE POINTER IS FLOATING TOO, and membership alone never saw it. CD publishes `3-latest`,
# `3.0-latest` and `3.0.0-latest` on every promote (main-cd.yml Phase D / Hosting/Deployment's
# `ImageLine`, whose `PointerSuffix` is literally "-latest" over a one-to-three-part numeric line).
# None of those is IN the set, so `tag.lower() in FLOATING_TAGS` classified every one of them as an
# ordinary PIN and locked it to whichever digest it happened to name at that moment — protecting a
# manifest the pointer has already left, and reading in the report as a protected pin. Measured on
# this file before the fix: `latest` floating, `3.0.0-latest` LOCKED.
#
# The shape is deliberately narrow — a numeric line of one to three parts, then one of the floating
# words — so it cannot swallow an immutable tag. `3.0.0-ci.8702` does not match (its last segment is
# `ci.8702`), nor does a sha, nor `staging-<sha>-<run>`.
LINE_POINTER_RE = re.compile(
    r"^\d+(?:\.\d+){0,2}-(?:" + "|".join(sorted(FLOATING_TAGS)) + r")$")


@functools.lru_cache(maxsize=1)
def _declared_channels():
    """The declared release channels (`.github/release-channels.json`), read through their ONE reader.

    🚨 FAIL CLOSED. An edition label (`3-mac`, `3-enterprise`) matches neither FLOATING_TAGS nor
    LINE_POINTER_RE; read as an ordinary pin it would be LOCKED to whatever digest it named that
    night — the exact defect LINE_POINTER_RE was added for, one label family over. So the declaration
    is not optional: a missing or malformed file raises rather than quietly classifying fewer tags
    as floating (policy `declared-release-channels`)."""
    here = Path(__file__).resolve().parent
    spec = importlib.util.spec_from_file_location("mw_release_channels", here / "release-channels.py")
    if spec is None or spec.loader is None:
        raise RuntimeError("cannot load release-channels.py beside lock-pinned-digests.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules["mw_release_channels"] = module
    spec.loader.exec_module(module)
    return module, module.load()


def is_floating_tag(tag: str) -> bool:
    """Whether `tag` names a MOVING manifest — a bare floating word, a version-line pointer, or a
    declared release-channel label (`.github/release-channels.json`).

    A floating tag has no fixed manifest to protect, so it is never locked and never counted as a
    pin. Compared case-insensitively, the way the bare words always were."""
    lowered = tag.strip().lower()
    if lowered in FLOATING_TAGS or LINE_POINTER_RE.match(lowered):
        return True
    module, doc = _declared_channels()
    return module.is_protected(doc, lowered)

# Where a deployment overlay lives. Narrow ON PURPOSE — see the module docstring: widening this to
# every YAML/JSON under `deploy/` drags in test fixtures whose tags never existed.
OVERLAY_DIR_SEGMENTS = ("deploy", "deployments")
OVERLAY_FILE_RE = re.compile(r"^values[A-Za-z0-9._-]*\.ya?ml$")


def is_overlay_path(path: str) -> bool:
    parts = path.split("/")
    if not any(segment in OVERLAY_DIR_SEGMENTS for segment in parts[:-1]):
        return False
    return bool(OVERLAY_FILE_RE.match(parts[-1]))


# ── AXIS 2b: the image a Hosting/Deployment RECORD pins ────────────────────────────────────────
#
# 🚨 THE RECORD IS THE PIN THAT IS ACTUALLY APPLIED, AND IT WAS INVISIBLE HERE TWICE OVER
# (Memex#219, measured 2026-09-17). `helm-release.yml` applies the COMMITTED pin when its `image`
# input is empty, so a purged record tag is a broken deploy — and `Systemorph/Memex`'s records are
# `mesh/Deployments/<name>.json`, which:
#
#   1. is not an overlay PATH — no `deploy`/`deployments` segment, and not a `values*.y*ml` name, so
#      `is_overlay_path` answered False and the file was never read at all. Everything in it went
#      unprotected, including the `repo:tag`-shaped `operator.image`, `gates[].image` and
#      `portalNext.image` the ordinary extractor would have caught on sight; and
#   2. spells the portal's own pin as TWO keys — `imageRepository` + `pinnedImageTag` — which no
#      `repo:tag` rule can see even once the file IS read.
#
# Measured over the five committed records: FOUR carry a portal pin the overlay extractor does not
# see — `memex` 3.0.0-ci.8692, `fabrikam` 3.0.0-ci.8080, `build` 3.0.0-ci.8411, and `memex-cloud` with
# an EMPTY tag (floating, and reported as such rather than as a pin). That is the exact shape this
# module's own docstring warns about: *"an overlay that pins its images somewhere else then extracts
# as pinning NOTHING"* — a confidently wrong zero.
#
# Narrow for the same reason `is_overlay_path` is: a record is a `*.json` directly under a
# `Deployments` directory. Widening this to every JSON under it would drag in `index.json` and any
# fixture that happens to live there — both of which extract as pinning nothing anyway, but the
# denominator this job prints would stop meaning "records".
RECORD_DIR_SEGMENT = "Deployments"
RECORD_FILE_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*\.json$")
# `index.json` is a listing of the records, not a record. It pins nothing and never will.
RECORD_FILE_EXCLUDE = frozenset({"index.json"})


def is_deployment_record_path(path: str) -> bool:
    """True for a committed Hosting/Deployment record — `…/Deployments/<name>.json`."""
    parts = path.split("/")
    if len(parts) < 2 or parts[-2] != RECORD_DIR_SEGMENT:
        return False
    return parts[-1] not in RECORD_FILE_EXCLUDE and bool(RECORD_FILE_RE.match(parts[-1]))


def extract_record_sources(text: str) -> tuple[list[tuple[str, str]], str | None]:
    """(source name, repository URL) pairs from one record's registry-source plugin mounts.

    Consumer mounts are deliberately excluded: their URL is a registry endpoint, not a source
    repository. Match DeploymentContent.PluginRepos' normalized name and URL, and refuse malformed
    registry mounts rather than allowing the verifier to run with a partial source map.
    """
    try:
        doc = json.loads(text)
    except (json.JSONDecodeError, ValueError) as exc:
        return [], f"deployment record is not valid JSON: {exc}"
    if not isinstance(doc, dict):
        return [], "deployment record root is not an object"
    content = doc.get("content", doc)
    if not isinstance(content, dict):
        return [], "deployment record content is not an object"
    mounts = content.get("pluginRepos", [])
    if not isinstance(mounts, list):
        return [], "deployment record pluginRepos is not an array"

    sources: list[tuple[str, str]] = []
    for index, mount in enumerate(mounts):
        if not isinstance(mount, dict):
            return [], f"pluginRepos[{index}] is not an object"
        is_registry_source = mount.get("isRegistrySource", False)
        if type(is_registry_source) is not bool:
            return [], f"pluginRepos[{index}].isRegistrySource is not a boolean"
        if not is_registry_source:
            continue
        name = mount.get("name")
        url = mount.get("url")
        if not isinstance(name, str) or not name.strip():
            return [], f"pluginRepos[{index}] registry source has no name"
        name = name.strip()
        if any(character.isspace() for character in name) or "=" in name:
            return [], f"pluginRepos[{index}] registry source name is not a valid --source name"
        if not isinstance(url, str) or not url.strip():
            return [], f"pluginRepos[{index}] registry source '{name}' has no URL"
        url = url.strip().rstrip("/")
        try:
            parsed_url = urlsplit(url)
            valid_url = (parsed_url.scheme.lower() == "https" and parsed_url.netloc
                         and parsed_url.path.strip("/"))
        except ValueError:
            valid_url = False
        if any(character.isspace() for character in url) or not valid_url:
            return [], f"pluginRepos[{index}] registry source '{name}' has an invalid HTTPS URL"
        sources.append((name, url))
    return sources, None


def extract_record_pins(text: str, registry: str) -> tuple[list[tuple[str, str]],
                                                           list[tuple[str, str]]]:
    """(pins, floating) for the split `imageRepository` + `pinnedImageTag` pair of ONE record.

    🚨 Returns the SPLIT pin only. Every `repo:tag`-shaped field in the same record
    (`operator.image`, `gates[].image`, `portalNext.image`) is left to `extract_overlay_pins`, which
    already reads them correctly out of the record's text — so the two extractors compose instead of
    each half-knowing the other's shapes.

    A record whose `pinnedImageTag` is EMPTY is FLOATING, not pinning: `memex-cloud` is exactly that
    today, and reporting it as a pin would ask the registry to lock a tag that does not exist.
    """
    try:
        doc = json.loads(text)
    except (json.JSONDecodeError, ValueError):
        # Not a record this axis can read. It is not an error: the caller still runs the ordinary
        # extractors over the same text, and a malformed record shows up as pinning nothing HERE
        # rather than as a crash that stops the whole sweep.
        return [], []
    content = doc.get("content", doc)
    if not isinstance(content, dict):
        return [], []
    repository = content.get("imageRepository")
    tag = content.get("pinnedImageTag")
    if not isinstance(repository, str) or not repository.strip():
        return [], []
    host, _, path = repository.partition("/")
    if not path or host.lower() != f"{registry}.azurecr.io".lower():
        # A record pinning a DIFFERENT registry is foreign, and `extract_foreign_pins` says so over
        # the same text. Silently locking nothing is right; silently calling it "no pin" is not.
        return [], []
    if not isinstance(tag, str) or not tag.strip():
        return [], [(path, "")]
    return [(path, tag.strip())], []


# The image NAME a record's portal runs, whatever registry holds it (MeshWeaver#4413).
_IMAGE_NAME = re.compile(r"^[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*$")


def extract_record_image_name(text: str) -> str | None:
    """The repository NAME of a record's `imageRepository`, with its registry host dropped.

    `meshweaver.azurecr.io/memex-control` and `<estate acr>/memex-control` both answer
    `memex-control`: the name says WHICH image (the control image carries the fleet-control types,
    the portal image does not); the registry only says where a copy of it lives. None when the record
    names no repository, or names one that is not a plain registry path. Pure."""
    try:
        doc = json.loads(text)
    except (json.JSONDecodeError, ValueError):
        return None
    content = doc.get("content", doc) if isinstance(doc, dict) else None
    if not isinstance(content, dict):
        return None
    repository = content.get("imageRepository")
    if not isinstance(repository, str):
        return None
    host, _, path = repository.strip().partition("/")
    # A first segment with a dot or a port is a registry host; without one the value is a bare name.
    name = path if ("." in host or ":" in host) and path else repository.strip()
    return name if _IMAGE_NAME.match(name) else None


# ── A CLIENT'S DEPLOYMENT RECORD NEVER REACHES THE PUBLIC LOG (Plugins#4364) ─────────────────────
#
# 🚨 THIS REPOSITORY'S ACTIONS LOGS ARE PUBLIC, AND THIS LANE READS THE FLEET'S DEPLOYMENT RECORDS.
# #7599 withheld a private repository's NAME and the private roster's identifiers and prose. It did
# not reach a CUSTOMER portal that is a record in the fleet's OWN deployments repository rather than
# in a client estate: its record path (`…/Deployments/<id>.json`), its overlay path
# (`…/<id>/values.<id>.public.yaml`), its installation id and its host were printed in clear on every
# nightly run — and a customer portal's deployment id is the customer's name. The first apply run
# on #7599's code still carried one customer's id on five lines and a second customer's on one.
#
# So the record is classified AT THE DOOR it is read through, by what it says about itself: its
# `owner`. A record is the fleet's own only when its owner is one of `FLEET_RECORD_OWNERS`. Anything
# else — another owner, NO owner, an owner that is not a string, a record that does not parse — is
# NOT the fleet's, and every identifier it carries is WITHHELD: replaced in the script's own output
# before a byte reaches the runner (`PublicLog`). It is an allowlist, so it fails CLOSED: a record
# nobody classified is withheld, never printed. Withholding is not masking — `::add-mask::` is an
# exact, case-sensitive match the runner applies only to LATER lines, and this issue's own history
# is two rounds of a value slipping past one.
#
# Add an owner here only when it IS the fleet's operator. A client's name never belongs here.
FLEET_RECORD_OWNERS = frozenset({"Systemorph"})
# The content fields that are, by construction, an installation's identity. On every record in the
# fleet each is the id or is derived from it (`host` = `<id>.<zone>`, `keyVaultSecretPrefix` =
# `<id>-`, `configPath` = `deployments/aks/<id>`), so the list fails safe: a field that repeats the
# id is withheld twice, never printed once.
RECORD_IDENTITY_FIELDS = ("host", "namespace", "helmRelease", "database", "keyVaultSecretPrefix",
                          "announcementKeySecret", "configPath", "owner", "name", "displayName")
# A withheld value is replaced case-insensitively wherever it appears, so a one- or two-character
# one would shred digests and words alike. A shorter identifier is a RED (`withheld_identifiers`),
# never a value quietly left in clear.
WITHHELD_MIN_LENGTH = 3


def _identity_values(value) -> set[str]:
    """The printable spellings of one identity value: as written, its path leaf, its first DNS
    label, and each without hyphens — `memex-cloud` is spelled `memexcloud` in its overlay's name."""
    if not isinstance(value, str):
        return set()
    value = value.strip().strip("/").rstrip("-")
    if not value:
        return set()
    spellings = {value, value.rsplit("/", 1)[-1], value.split(".", 1)[0]}
    spellings |= {spelling.replace("-", "") for spelling in spellings}
    return {spelling for spelling in spellings if spelling}


def record_identity(text: str, path: str) -> tuple[bool, frozenset[str]]:
    """(is the fleet's own, identifiers) for ONE deployment record. Pure.

    Fails CLOSED: a record that does not parse, whose root or content is not an object, or whose
    `owner` is absent or not in `FLEET_RECORD_OWNERS` is NOT the fleet's — and its file stem is
    always an identifier, because the path is what the report prints."""
    # The WHOLE path too (#7724 review): `is_deployment_record_path` accepts any parent directory,
    # and `customers/<client>/Deployments/prod.json` names the client in a directory, not the stem.
    identifiers = _identity_values(path.rsplit("/", 1)[-1].removesuffix(".json")) | {path}
    try:
        doc = json.loads(text)
    except (json.JSONDecodeError, ValueError):
        return False, frozenset(identifiers)
    if not isinstance(doc, dict):
        return False, frozenset(identifiers)
    identifiers |= _identity_values(doc.get("id")) | _identity_values(doc.get("name"))
    content = doc.get("content", doc)
    if not isinstance(content, dict):
        return False, frozenset(identifiers)
    for key in RECORD_IDENTITY_FIELDS:
        identifiers |= _identity_values(content.get(key))
    owner = content.get("owner")
    is_fleet = isinstance(owner, str) and owner.strip() in FLEET_RECORD_OWNERS
    return is_fleet, frozenset(identifiers)


def classify_record(scan: OverlayScan, text: str, path: str) -> None:
    """The door every record read goes through: its classification, and — for a FLEET record —
    the `configPath` its overlays live under."""
    is_fleet, identifiers = record_identity(text, path)
    scan.records.append((path, is_fleet, identifiers))
    if not is_fleet:
        return
    try:
        doc = json.loads(text)
    except (json.JSONDecodeError, ValueError):
        return
    content = doc.get("content", doc) if isinstance(doc, dict) else None
    config_path = content.get("configPath") if isinstance(content, dict) else None
    if isinstance(config_path, str) and config_path.strip().strip("/"):
        scan.fleet_config_paths.append(config_path.strip().strip("/"))


def overlay_is_fleet(path: str, ids: set[str], config_paths: list[str],
                     fleet_ids: set[str]) -> bool:
    """An overlay may be printed only on a POSITIVE association with a fleet record of its OWN
    repository: it sits under that record's `configPath`, and every installation it declares is
    a fleet record's exact id. Anything else — no record directory, an id no fleet record carries,
    a fleet id in a directory no fleet record owns — is withheld. Pure."""
    under = any(path == root or path.startswith(root + "/") for root in config_paths)
    return under and ids <= fleet_ids


def withhold_unread_file(scan: OverlayScan, path: str) -> None:
    """A record or overlay this scan could NOT read is printed by the report (the unreadable line,
    and the `gh` error that quotes the path), and nothing in it could say whose it is — so it is
    NOT the fleet's (#7724 review). A record is withheld as a non-fleet record: its stem and every
    spelling of it, and the path. An overlay is withheld as its whole path, which is what the
    message and the error quote: its directory leaf alone may be a shared word (`helm`), and
    withholding that would shred every line rather than name nobody."""
    if is_deployment_record_path(path):
        stem = _identity_values(path.rsplit("/", 1)[-1].removesuffix(".json"))
        scan.records.append((path, False, frozenset(stem | {path})))
    else:
        scan.withheld_paths.append(path)


def withheld_identifiers(axis2: list[OverlayScan]) -> tuple[set[str], list[str]]:
    """(every identifier the public log must not carry, problems). Pure.

    Two sources, and the second is the fail-closed half: (1) every identifier of a record that is
    not the fleet's own; (2) every installation an OVERLAY declares whose id no fleet-owned record
    names, with its ingress host — an overlay carries no owner, so an installation nobody recorded
    as the fleet's is not printed on the strength of having no record at all.

    A value a fleet record ALSO carries is still withheld: a client record sharing a word with a
    fleet record costs the fleet's line its clarity, never the client its name."""
    # 🚨 KEYED BY REPOSITORY, like `build_instances` (#7724 review): installation identity is
    # `owner/name:id`, so a fleet record `memex` in one repository says nothing about an overlay
    # declaring `memex` in another — whose host would otherwise be printed on that record's word.
    # 🚨 EXACT ids, not redaction spellings (#7724 review): `_identity_values` widens a value into
    # every way it may be PRINTED; used for MATCHING it would let `memex-cloud` vouch for a
    # `memexcloud` installation. `build_instances` matches the record stem exactly, so this does.
    fleet_ids: set[tuple[str, str]] = set()
    withheld: set[str] = set()
    # (repository, file) for every file whose contents are NOT the fleet's: a non-fleet record, and
    # (below) an overlay with no positive fleet association.
    not_fleet_files: set[tuple[str, str]] = set()
    for scan in axis2:
        withheld |= set(scan.withheld_paths)
        for path, is_fleet, identifiers in scan.records:
            if is_fleet:
                fleet_ids.add((scan.gh_repo, path.rsplit("/", 1)[-1].removesuffix(".json")))
            else:
                withheld |= identifiers
                not_fleet_files.add((scan.gh_repo, path))
    for scan in axis2:
        repo_ids = {ident for repo, ident in fleet_ids if repo == scan.gh_repo}

        def declared_in(where: str, scan: OverlayScan = scan) -> set[str]:
            return {ident for ident, _host, at in scan.instances if at == where}

        for ident, host, where in scan.instances:
            # 🚨 THE SAME POSITIVE ASSOCIATION THE PATH NEEDS (#7724 review): a fleet id declared
            # in a directory no fleet record owns does not make that overlay's host the fleet's.
            if not overlay_is_fleet(where, declared_in(where), scan.fleet_config_paths, repo_ids):
                withheld |= _identity_values(ident) | _identity_values(host)
        # 🚨 EVERY OVERLAY PATH, not only one declaring an installation (#7724 review): an overlay
        # with no `Hosting__Deployment`, or one declaring an unrelated id, still prints its path —
        # and its directory is the customer's. Withheld whole, unless positively the fleet's.
        for overlay in scan.overlay_paths:
            if not overlay_is_fleet(overlay, declared_in(overlay), scan.fleet_config_paths,
                                    repo_ids):
                withheld.add(overlay)
                not_fleet_files.add((scan.gh_repo, overlay))
    # 🚨 THE REGISTRIES THOSE FILES PIN IN (#7724 review): a customer's own registry is named after
    # the customer, and the report prints every foreign host — loudest when it is UNDECLARED, which
    # is exactly a customer's registry nobody has filed. A host withheld here is one ONLY files that
    # are not the fleet's reference; a host a fleet file also pins is the fleet's, and stays.
    fleet_hosts = {host for scan in axis2 for host, _repo, _tag, where in scan.foreign
                   if (scan.gh_repo, where) not in not_fleet_files}
    for scan in axis2:
        for host, _repo, _tag, where in scan.foreign:
            if (scan.gh_repo, where) in not_fleet_files and host not in fleet_hosts:
                withheld |= _identity_values(host)
    # 🚨 AND THE IMAGE REPOSITORIES (#7724 review): `fabrikam-portal` in OUR registry, or
    # `fabrikam/portal` in another, names the customer as plainly as the host does. Same rule: a
    # repository ONLY files that are not the fleet's reference is withheld — as the exact string,
    # never its leaf, which is a shared word (`portal`) — and one a fleet file also pins stays.
    def repositories(scan: OverlayScan) -> list[tuple[str, str]]:
        return ([(repo, where) for repo, _tag, where in scan.pins + scan.floating]
                + [(repo, where) for _host, repo, _tag, where in scan.foreign])

    fleet_repositories = {repo for scan in axis2 for repo, where in repositories(scan)
                          if (scan.gh_repo, where) not in not_fleet_files}
    for scan in axis2:
        for repo, where in repositories(scan):
            if (scan.gh_repo, where) in not_fleet_files and repo not in fleet_repositories:
                withheld.add(repo)
    problems: list[str] = []
    short = [value for value in withheld if len(value) < WITHHELD_MIN_LENGTH]
    if short:
        problems.append(f"{len(short)} identifier(s) of a deployment that is not the fleet's own "
                        f"are shorter than {WITHHELD_MIN_LENGTH} characters, so this lane cannot "
                        "withhold them from its public log without shredding every line. The "
                        "values are not printed; find them with `--root` on a private checkout.")
    # 🚨 A LINE BREAK INSIDE AN IDENTIFIER (#7724 review): `PublicLog` replaces within one line, so
    # a value printed across two lines matches on neither. A git path may carry one; refused.
    broken = [value for value in withheld if len(value.splitlines()) > 1 or value != value.strip("\r\n")]
    if broken:
        problems.append(f"{len(broken)} identifier(s) of a deployment that is not the fleet's own "
                        "contain a line break, so the public-log filter, which replaces within one "
                        "line, cannot withhold them. The values are not printed; find them with "
                        "`--root` on a private checkout.")
    return {value for value in withheld if len(value) >= WITHHELD_MIN_LENGTH}, problems


class Withheld:
    """The values no public line may carry, shared by every `PublicLog` of one run."""

    def __init__(self) -> None:
        self._values: frozenset[str] = frozenset()
        self._pattern: re.Pattern[str] | None = None

    def add(self, values) -> None:
        self._values = self._values | frozenset(value for value in values if value)
        ordered = sorted(self._values, key=lambda value: (-len(value), value))
        self._pattern = (re.compile("|".join(re.escape(value) for value in ordered), re.IGNORECASE)
                         if ordered else None)

    def __len__(self) -> int:
        return len(self._values)

    def redact(self, text: str) -> str:
        return self._pattern.sub("***", text) if self._pattern else text


class PublicLog(io.TextIOBase):
    """A text stream that REPLACES every withheld value before a byte reaches the stream under it.

    Installed over stdout and stderr by `main()` for a real run. Whole lines are written: a partial
    write is held until its newline (or a flush), because `print(a, b)` writes its pieces
    separately and a value split across two writes would pass a per-write replacement.
    Case-insensitive, longest value first. Locked: the pool's workers print progress."""

    def __init__(self, stream, withheld: Withheld) -> None:
        super().__init__()
        self._stream = stream
        self.withheld = withheld
        self._pending = ""
        self._lock = threading.Lock()

    def writable(self) -> bool:
        return True

    @property
    def encoding(self):
        return getattr(self._stream, "encoding", "utf-8")

    def write(self, text: str) -> int:
        with self._lock:
            self._pending += text
            *lines, self._pending = self._pending.split("\n")
            for line in lines:
                self._stream.write(self.withheld.redact(line) + "\n")
            if lines:
                self._stream.flush()
        return len(text)

    def flush(self) -> None:
        with self._lock:
            if self._pending:
                self._stream.write(self.withheld.redact(self._pending))
                self._pending = ""
            self._stream.flush()


def install_public_log() -> Withheld:
    """Wrap stdout and stderr in `PublicLog`s sharing one withheld set, and return that set."""
    withheld = Withheld()
    sys.stdout = PublicLog(sys.stdout, withheld)
    sys.stderr = PublicLog(sys.stderr, withheld)
    return withheld


def withhold_from_public_log(values: set[str]) -> None:
    """Add `values` to the run's withheld set. Values to withhold with NO `PublicLog` installed
    would be printed, so that is a RED naming no value — never a silent pass-through."""
    if not values:
        return
    if not isinstance(sys.stdout, PublicLog):
        raise SystemExit("::error::identifiers of a deployment that is not the fleet's own must be "
                         "withheld from this public log, and no PublicLog is installed. Run the "
                         "lane through main().")
    sys.stdout.withheld.add(values)


def _without_path(text: str, path: str) -> str:
    """`text` with every spelling of `path` a URL or an error can carry replaced — raw, encoded
    (`/` kept or not) and decoded — longest first, so no spelling survives inside another."""
    spellings = {path, quote(path, safe="/"), quote(path, safe=""), unquote(path)}
    for spelling in sorted(spellings, key=len, reverse=True):
        text = text.replace(spelling, "<this file>")
    return text


def public_diagnostic(text: str, limit: int, path: str | None = None) -> str:
    """A raw diagnostic (`gh`/`az` stderr or stdout) CUT to `limit` — but only after everything the
    public log withholds is gone (#7724 review). A cut first can stop INSIDE a withheld value, and
    the prefix it leaves matches nothing the filter knows. Both the raw and the URL-DECODED
    spelling are filtered, and `path` (a file the scan could not read, before the withheld set
    exists) is removed in every spelling. Whitespace is normalized LAST, after every match (#7724
    review): collapsing it first rewrites a value with repeated spaces or tabs into a spelling
    nothing withheld matches. Pure, apart from reading that set."""
    if path:
        text = _without_path(text, path)
    text = unquote(public_text(text))
    if path:
        text = _without_path(text, path)
    return " ".join(public_text(text).split())[:limit]


def public_text(text: str) -> str:
    """`text` as the public log would carry it — for a writer that bypasses stdout (the step
    summary is as public as the log)."""
    return sys.stdout.withheld.redact(text) if isinstance(sys.stdout, PublicLog) else text


def extract_foreign_pins(text: str, registry: str) -> list[tuple[str, str, str]]:
    """(registry host, repo, tag) for every image reference in a registry this lane does NOT lock.

    Deliberately a SUPERSET minus THIS registry's own matches, rather than a list of known hosts: a
    host nobody thought of must show up as foreign, never as nothing.

    🚨 `registry` IS THE ONE THIS RUN LOCKS, NOT "ANY ACR". `--registry meshweaver` locks
    `meshweaver.azurecr.io` and nothing else, so a pin in a DIFFERENT `*.azurecr.io` is foreign too
    — treating every ACR as in-scope would extract its repository and then look it up in the wrong
    registry, which is this bug reintroduced one registry along."""
    mine = f"{registry}.azurecr.io"
    body = without_comments(text)
    foreign: list[tuple[str, str, str]] = []

    def add(host: str, repo: str, tag: str, matched: str) -> None:
        if host == mine or TEMPLATED_RE.search(matched):
            return
        triple = (host, repo, tag)
        if triple not in foreign:
            foreign.append(triple)

    for match in FOREIGN_INLINE_RE.finditer(body):
        add(match.group("host"), match.group("repo"), match.group("tag"), match.group(0))

    lines = body.splitlines()
    for index, line in enumerate(lines):
        repo_match = FOREIGN_REPOSITORY_RE.match(line)
        if not repo_match or TEMPLATED_RE.search(line):
            continue
        indent = len(repo_match.group("indent").replace("\t", "    "))
        for follower in lines[index + 1:]:
            if not follower.strip():
                continue
            follower_indent = len(follower[: len(follower) - len(follower.lstrip())]
                                  .replace("\t", "    "))
            if follower_indent < indent:
                break
            if follower_indent > indent:
                continue
            tag_match = OVERLAY_TAG_RE.match(follower)
            if tag_match and not TEMPLATED_RE.search(follower):
                add(repo_match.group("host"), repo_match.group("repo"), tag_match.group("tag"),
                    line + follower)
            break
    return foreign


def extract_overlay_pins(text: str, registry: str = "") -> tuple[list[tuple[str, str]],
                                                                 list[tuple[str, str]]]:
    """(pins, floating) as (acr_repo, tag) pairs, from one overlay file's text.

    🚨 `registry`, when given, is the ONE this run locks: a `*.azurecr.io` host that is not it is
    NOT this lane's repository and is left to `extract_foreign_pins`. Empty keeps the historical
    any-ACR behaviour for callers that have no registry to compare against."""
    pins: list[tuple[str, str]] = []
    floating: list[tuple[str, str]] = []
    mine = f"{registry}.azurecr.io" if registry else ""
    text = without_comments(text)

    def add(repo: str, tag: str) -> None:
        pair = (repo, tag)
        if is_floating_tag(tag):
            if pair not in floating:
                floating.append(pair)
        elif pair not in pins:
            pins.append(pair)

    for match in OVERLAY_INLINE_RE.finditer(text):
        if mine and match.group("host") + ".azurecr.io" != mine:
            continue
        add(match.group("repo"), match.group("tag"))

    lines = text.splitlines()
    for index, line in enumerate(lines):
        repo_match = OVERLAY_REPOSITORY_RE.match(line)
        if not repo_match or TEMPLATED_RE.search(line):
            continue
        if mine and repo_match.group("host") + ".azurecr.io" != mine:
            continue
        indent = len(repo_match.group("indent").replace("\t", "    "))
        # The sibling `tag:` is in the SAME mapping block: same indent, before the block ends.
        for follower in lines[index + 1:]:
            if not follower.strip() or follower.lstrip().startswith("#"):
                continue
            follower_indent = len(follower[: len(follower) - len(follower.lstrip())]
                                  .replace("\t", "    "))
            if follower_indent < indent:
                break
            if follower_indent > indent:
                continue
            tag_match = OVERLAY_TAG_RE.match(follower)
            if tag_match and not TEMPLATED_RE.search(follower):
                add(repo_match.group("repo"), tag_match.group("tag"))
            break
    return pins, floating


# The ONE values key under which an overlay configures the hosting operator (the chart's
# `hostingOperator:` block, `deploy/helm/values.yaml`). Its `image` is the OPERATOR's — a separate
# workload, pinned on its own cadence, that `/api/version` says nothing about.
OPERATOR_OVERLAY_KEY = "hostingOperator"
TOP_LEVEL_KEY_RE = re.compile(r"^(?P<key>[A-Za-z_][A-Za-z0-9_.-]*)[ \t]*:")


def without_operator_block(text: str) -> str:
    """The overlay with its top-level `hostingOperator:` mapping blanked, line for line.

    A top-level key owns every following line until the next line that starts in column 0 and is
    not a comment. Lines are blanked rather than dropped so nothing downstream shifts."""
    kept: list[str] = []
    inside = False
    for line in text.splitlines():
        if line[:1] not in ("", " ", "\t", "#"):
            match = TOP_LEVEL_KEY_RE.match(line)
            inside = bool(match) and match.group("key") == OPERATOR_OVERLAY_KEY
        kept.append("" if inside else line)
    return "\n".join(kept)


def extract_overlay_operator_repositories(text: str, registry: str = "") -> list[str]:
    """The repositories one overlay pins ONLY as its operator image — and nowhere else in the file.

    "Only" is the point: a repository the overlay also pins outside the `hostingOperator:` block is
    part of what the installation runs as itself and must stay in its running set."""
    everywhere = {repo for pairs in extract_overlay_pins(text, registry) for repo, _ in pairs}
    outside = {repo for pairs in extract_overlay_pins(without_operator_block(text), registry)
               for repo, _ in pairs}
    return sorted(everywhere - outside)


# ── AXIS 3: the installations the overlays declare ─────────────────────────────────────────────
#
# An overlay does not only pin images; it NAMES the installation it configures. Both keys are
# ordinary scalars in every overlay in the fleet (measured 2026-09-12 across Memex's three):
#
#     config:
#       memex_portal:
#         Hosting__Deployment: "memex-cloud"     ← the id, equal to its Hosting/Deployment record's
#     ingress:
#       host: "memex.meshweaver.cloud"           ← where to ask it what it is running
#
# That pair is what turns a committed INTENT into a live MEASUREMENT, and the difference between
# the two is the whole of this axis: the overlay says what the instance should run, `/api/version`
# says what it does. Memex#219's third shape is exactly the gap — memex-cloud was rolled to
# `3.0.0-ci.8399` at 06:15Z on 2026-09-12 while its committed pin still read `8372`, so the nightly
# lock protected the manifest it was NOT running.
INSTANCE_ID_RE = re.compile(
    r"^[ \t]*Hosting__Deployment[ \t]*:[ \t]*(?P<quote>['\"]?)"
    r"(?P<id>[A-Za-z0-9][A-Za-z0-9._-]*)(?P=quote)[ \t]*(?:#[^\r\n]*)?$",
    re.MULTILINE,
)
INGRESS_HOST_RE = re.compile(
    r"^(?P<indent>[ \t]+)host[ \t]*:[ \t]*(?P<quote>['\"]?)"
    r"(?P<host>[A-Za-z0-9][A-Za-z0-9.-]*\.[A-Za-z]{2,})(?P=quote)[ \t]*(?:#[^\r\n]*)?$"
)


def extract_overlay_instances(text: str) -> list[tuple[str, str | None]]:
    """(deployment id, ingress host) for every installation one overlay file declares."""
    ids = [match.group("id") for match in INSTANCE_ID_RE.finditer(text)
           if not TEMPLATED_RE.search(match.group(0))]
    if not ids:
        return []
    host: str | None = None
    in_ingress = False
    for line in text.splitlines():
        stripped = line.strip()
        if not stripped or stripped.startswith("#"):
            continue
        if not line[:1].isspace():
            # A top-level key: we are inside `ingress:` only while it is the one we just saw.
            in_ingress = stripped.startswith("ingress:")
            continue
        if in_ingress and host is None:
            match = INGRESS_HOST_RE.match(line)
            if match and not TEMPLATED_RE.search(line):
                host = match.group("host")
    # One overlay configures ONE installation; a second id in the same file would make the host
    # ambiguous, so it is reported without one and the run refuses to guess.
    return [(ids[0], host)] if len(ids) == 1 else [(i, None) for i in ids]


@dataclass
class OverlayScan:
    gh_repo: str
    files: int = 0
    pins: list[tuple[str, str, str]] = field(default_factory=list)      # (repo, tag, where)
    floating: list[tuple[str, str, str]] = field(default_factory=list)
    # (deployment id, ingress host, where) — one per overlay that names an installation.
    instances: list[tuple[str, str | None, str]] = field(default_factory=list)
    # (registry host, repo, tag, where) — images pinned in a registry this lane does NOT lock.
    # Never locked; carried so "pins nothing" and "pins elsewhere" stay different answers.
    foreign: list[tuple[str, str, str, str]] = field(default_factory=list)
    # (registry source name, module repository URL, record path) for combo verification.
    sources: list[tuple[str, str, str]] = field(default_factory=list)
    source_errors: list[tuple[str, str]] = field(default_factory=list)
    # (repo, record path) — the PORTAL repository a `Hosting/Deployment` record names through its
    # split `imageRepository` (+ `pinnedImageTag`) pair, in this registry, pinned or floating. Kept
    # apart from `pins`/`floating` because those ALSO carry the record's side images (the
    # operator, gates, portal-next), which AXIS 3 must not read as the running PORTAL set — see
    # `running_repositories_of`.
    record_portals: list[tuple[str, str]] = field(default_factory=list)
    # (repo, overlay path) — a repository an OVERLAY pins only under its `hostingOperator:` block.
    # Still in `pins`/`floating` (AXIS 2 locks the operator by its pinned tag); named here so
    # AXIS 3 can leave it out of the installation's running PORTAL set — the overlay half of the
    # same rule `record_portals` states for the record.
    overlay_operators: list[tuple[str, str]] = field(default_factory=list)
    # (image NAME, record path) — the portal image a `Hosting/Deployment` record names through
    # `imageRepository`, in ANY registry, with the registry host dropped (`memex-control`, never
    # `<acr>/memex-control`). Combo verification reads it to pick the image an installation actually
    # runs when the installation itself does not say (MeshWeaver#4413); unlike `record_portals` it is
    # not scoped to the registry this lane locks, because a client estate mirrors the fleet's images
    # into its own registry under the same names.
    record_images: list[tuple[str, str]] = field(default_factory=list)
    # (record path, is the fleet's own, identifiers) — one per `Hosting/Deployment`-shaped record,
    # classified at the door it is read through (`record_identity`). A record that is NOT the
    # fleet's has every identifier withheld from the public log (Plugins#4364).
    records: list[tuple[str, bool, frozenset[str]]] = field(default_factory=list)
    # Overlay paths that could not be read, so could not be classified: withheld whole (#7724 review).
    withheld_paths: list[str] = field(default_factory=list)
    # Every overlay path read, and the `configPath` of every FLEET-owned record read: an overlay is
    # printed only when it sits under one of those in its own repository (#7724 review).
    overlay_paths: list[str] = field(default_factory=list)
    fleet_config_paths: list[str] = field(default_factory=list)
    # (overlay path, its marker line) — an overlay whose header declares it NOT INSTALLED.
    not_installed: list[tuple[str, str]] = field(default_factory=list)
    unreadable: str | None = None


def scan_overlays_remote(gh_repo: str, registry: str) -> OverlayScan:
    scan = OverlayScan(gh_repo=gh_repo)
    rc, out, err = consistency.gh_api(f"repos/{gh_repo}/git/trees/HEAD?recursive=1")
    if rc != 0:
        blob = (err + out).lower()
        if "404" in blob or "not found" in blob or "empty" in blob:
            # 🚨 SAME TWO-CAUSES-ONE-STATUS TRAP as `.github/workflows` (#3462): a 404 here means
            # either an empty repository — a MEASURED ZERO — or a repository this token cannot
            # read, which means NOBODY LOOKED. Ask about the repository before believing it.
            rc_repo, _, err_repo = consistency.gh_api(f"repos/{gh_repo}")
            if rc_repo != 0:
                scan.unreadable = (
                    "the repository itself could not be read, so its overlays were never looked "
                    f"for. gh said: {err_repo.strip()[:200]}"
                )
            return scan
        scan.unreadable = err.strip()[:300] or "unknown error reading the git tree"
        return scan
    try:
        tree = json.loads(out)
    except json.JSONDecodeError as exc:
        scan.unreadable = f"the git tree is not JSON: {exc}"
        return scan
    if tree.get("truncated"):
        # An unknown number of paths were not returned, so an absence here proves nothing.
        scan.unreadable = ("GitHub truncated the recursive tree listing, so an unknown number of "
                           "paths were never seen. An absence read off a truncated listing is not "
                           "a measured zero.")
        return scan
    paths = [entry["path"] for entry in tree.get("tree", [])
             if entry.get("type") == "blob"
             and (is_overlay_path(entry.get("path", ""))
                  or is_deployment_record_path(entry.get("path", "")))]
    for path in sorted(paths):
        rc, body, err = consistency.gh_api(f"repos/{gh_repo}/contents/{path}")
        if rc != 0:
            withhold_unread_file(scan, path)
            # 🚨 The path leaves the error BEFORE it is cut (#7724 review): `gh` quotes the URL, and
            # a cut through the path leaves a fragment the whole-path value no longer matches.
            # EVERY spelling of the path, raw, encoded and decoded, leaves the error BEFORE it is
            # cut (#7724 review): `gh` may quote the URL percent-encoded, and a path may carry a
            # literal `%` that decoding turns into something else.
            detail = public_diagnostic(err, 200, path=path)
            scan.unreadable = f"could not read {path}: {detail}"
            return scan
        try:
            doc = json.loads(body)
            text = base64.b64decode(doc["content"]).decode("utf-8", "replace")
        except (json.JSONDecodeError, KeyError, ValueError) as exc:
            withhold_unread_file(scan, path)
            scan.unreadable = f"could not decode {path}: {exc}"
            return scan
        scan.files += 1
        pins, floating = extract_overlay_pins(text, registry)
        # The record's SPLIT pin, on top of whatever the `repo:tag` rules found in the same text.
        if is_deployment_record_path(path):
            classify_record(scan, text, path)
            record_pins, record_floating = extract_record_pins(text, registry)
            pins = pins + record_pins
            floating = floating + record_floating
            scan.record_portals.extend((repo, path) for repo, _ in record_pins + record_floating)
            image = extract_record_image_name(text)
            if image:
                scan.record_images.append((image, path))
            sources, source_error = extract_record_sources(text)
            if source_error:
                scan.source_errors.append((path, source_error))
            else:
                scan.sources.extend((name, url, path) for name, url in sources)
        else:
            scan.overlay_paths.append(path)
            if (marker := declared_not_installed(text)) is not None:
                scan.not_installed.append((path, marker))
            scan.overlay_operators.extend(
                (repo, path) for repo in extract_overlay_operator_repositories(text, registry))
        scan.pins.extend((repo, tag, path) for repo, tag in pins)
        scan.floating.extend((repo, tag, path) for repo, tag in floating)
        scan.instances.extend((ident, host, path)
                              for ident, host in extract_overlay_instances(text))
        scan.foreign.extend((host, repo, tag, path)
                            for host, repo, tag in extract_foreign_pins(text, registry))
    return scan


def scan_overlays_local(root: str, gh_repo: str, registry: str) -> OverlayScan:
    scan = OverlayScan(gh_repo=gh_repo)
    base = Path(root)
    if not base.is_dir():
        scan.unreadable = f"{root} is not a directory, so its overlays were never looked for."
        return scan
    # 🚨 BOTH globs, or the local arm answers a different question from the remote one — and the
    # local arm is what a person runs by hand to check the remote arm's verdict.
    # 🚨 The record glob is ANCHORED to the directory the predicate requires, not `**/*.json`: the
    # remote arm filters GitHub's tree listing, which costs nothing, but a bare `rglob("*.json")`
    # here walks `node_modules`, `bin/`, `obj/` and every fixture in a real working tree to discard
    # almost all of it. `is_deployment_record_path` still decides — this only stops the walk from
    # visiting files it is certain to reject.
    candidates = sorted(set(base.rglob("values*.y*ml")) | set(base.glob("**/Deployments/*.json")))
    for path in candidates:
        rel = path.relative_to(base).as_posix()
        if not (is_overlay_path(rel) or is_deployment_record_path(rel)):
            continue
        scan.files += 1
        text = path.read_text(encoding="utf-8", errors="replace")
        pins, floating = extract_overlay_pins(text, registry)
        if is_deployment_record_path(rel):
            classify_record(scan, text, rel)
            record_pins, record_floating = extract_record_pins(text, registry)
            pins = pins + record_pins
            floating = floating + record_floating
            scan.record_portals.extend((repo, rel) for repo, _ in record_pins + record_floating)
            image = extract_record_image_name(text)
            if image:
                scan.record_images.append((image, rel))
            sources, source_error = extract_record_sources(text)
            if source_error:
                scan.source_errors.append((rel, source_error))
            else:
                scan.sources.extend((name, url, rel) for name, url in sources)
        else:
            scan.overlay_paths.append(rel)
            if (marker := declared_not_installed(text)) is not None:
                scan.not_installed.append((rel, marker))
            scan.overlay_operators.extend(
                (repo, rel) for repo in extract_overlay_operator_repositories(text, registry))
        scan.pins.extend((repo, tag, rel) for repo, tag in pins)
        scan.floating.extend((repo, tag, rel) for repo, tag in floating)
        scan.instances.extend((ident, host, rel) for ident, host in extract_overlay_instances(text))
        scan.foreign.extend((host, repo, tag, rel)
                            for host, repo, tag in extract_foreign_pins(text, registry))
    return scan


# ── Concurrency and progress: why the nightly apply run did not fit its cap (Memex#219) ────────
#
# 🚨 EVERY REGISTRY AND GITHUB READ USED TO BE SERIAL, AND EACH ONE IS A WHOLE PROCESS. One `az`
# invocation on a hosted runner costs ~6 s (interpreter start plus an AAD → ACR token exchange) and
# moves one item. Measured on the 2026-10-10/11 runs: the report-only scan alone took 15 minutes with
# ZERO writes — 38 GitHub repositories read file by file, 21 ACR repositories listed (11,522
# manifests), ~108 image indexes expanded one `az acr manifest show` at a time, the tag listings —
# and the apply run then spent ~12.5 s per manifest (the write AND its own read-back) and was CUT at
# the 30-minute job cap after 72 of a 297-manifest + 113-tag backlog. Three scheduled runs in a row
# ended `cancelled`, and the purge re-enable is gated on this lane's green.
#
# None of those reads depends on another, so they run on a BOUNDED pool (`MW_ACR_LOCK_WORKERS`,
# default 8). Raising the job's `timeout-minutes` was not the fix and is not allowed: 30 is this
# lane's honest cap and 45 the fleet's, and a job that does not fit is doing serial work that should
# not be serial. What did NOT change: every answer is still classified exactly as before (an
# INDETERMINATE is never a success, a write is proven by reading it back, nothing is skipped) — the
# pool changes WHEN a call runs, never what its answer means. Results are consumed in input order on
# the calling thread, so the plan is built deterministically and nothing mutates it concurrently.

WORKERS_DEFAULT = 8
STARTED = time.monotonic()


def worker_count() -> int:
    """The pool bound. A value that is not a positive integer is a RED, never a silent default."""
    raw = os.environ.get("MW_ACR_LOCK_WORKERS", "").strip()
    if not raw:
        return WORKERS_DEFAULT
    if not raw.isdigit() or int(raw) < 1:
        raise SystemExit(f"::error::MW_ACR_LOCK_WORKERS is {raw!r}; expected a positive integer.")
    return int(raw)


def progress(text: str) -> None:
    """A progress line, FLUSHED, stamped with the seconds since start.

    🚨 The three cancelled runs left logs with no timing and no count in them, because stdout was a
    pipe and Python buffered all of it until exit — which a cancellation never reaches. A cut run
    must still say what it did and where the time went."""
    print(f"[{time.monotonic() - STARTED:7.1f}s] {text}", flush=True)


def pmap(function, items, label: str = "", workers: int | None = None) -> list:
    """`[function(item) for item in items]`, on a bounded pool, results IN INPUT ORDER.

    An exception raised by `function` propagates to the caller — it is never swallowed into an
    absent result. With `label`, progress is printed about every tenth of the work."""
    items = list(items)
    bound = workers if workers is not None else worker_count()
    if not items:
        return []
    step = max(1, len(items) // 10)
    if bound <= 1 or len(items) == 1:
        results = []
        for done, item in enumerate(items, 1):
            results.append(function(item))
            if label and (done % step == 0 or done == len(items)):
                progress(f"{label}: {done}/{len(items)}")
        return results
    results: list = [None] * len(items)
    with ThreadPoolExecutor(max_workers=min(bound, len(items))) as pool:
        futures = {pool.submit(function, item): index for index, item in enumerate(items)}
        for done, future in enumerate(as_completed(futures), 1):
            results[futures[future]] = future.result()
            if label and (done % step == 0 or done == len(items)):
                progress(f"{label}: {done}/{len(items)}")
    return results


# ── The registry, behind one seam so the self-test can drive it offline ─────────────────────────

# The registry's OWN answers that a TAG is absent. A digest lookup that misses says `manifest
# unknown` (the shared `ABSENT_MARKERS`), but `az acr repository show --image <repo>:<tag>` says
# `the specified tag does not exist` — for a missing tag AND for a repository that was never
# created (measured 2026-11-08 against `dockerhub/tailscale/tailscale:v1.104.4`, MeshWeaver#7991).
# Without it the registry's authoritative absence read as INDETERMINATE, so the lane said "could
# not determine whether … exists" about an image that provably was never put in the registry —
# still red, but sending the reader after a credential or network fault that did not happen.
TAG_ABSENT_MARKERS = consistency.ABSENT_MARKERS + ("the specified tag does not exist",)


MANIFEST_ACCEPT = frozenset({
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
    "application/vnd.oci.image.manifest.v1+json",
    "application/vnd.docker.distribution.manifest.v2+json",
})
REGISTRY_TRANSIENT_STATUSES = frozenset({429, 500, 502, 503, 504})
REGISTRY_HTTP_TIMEOUT = 30


def _urllib_http(method: str, url: str, headers: dict[str, str],
                 body: bytes | None) -> tuple[int, bytes | None]:
    """The real transport: (status, body). An HTTP error status is an ANSWER, returned; only a
    transport fault (DNS, reset, timeout) raises, as `OSError`."""
    request = urllib.request.Request(url, data=body, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=REGISTRY_HTTP_TIMEOUT) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, None


def parse_index_children(body: bytes, digest: str) -> tuple[list[str] | None, str]:
    """An image index's child digests, from its RAW bytes — believed only when those bytes hash to
    the digest that was asked for. `None` is INDETERMINATE."""
    algorithm, _, expected = digest.partition(":")
    if algorithm != "sha256" or not re.fullmatch(r"[0-9a-f]{64}", expected):
        return None, f"{digest!r} is not a sha256 digest"
    if hashlib.sha256(body).hexdigest() != expected:
        return None, (f"the registry's bytes for {digest[:19]}… do not hash to that digest, so "
                      "nothing in them is evidence about this index")
    try:
        document = json.loads(body)
    except (json.JSONDecodeError, UnicodeDecodeError) as exc:
        return None, f"the manifest is not JSON: {exc}"
    if not isinstance(document, dict):
        return None, "the manifest is not a JSON object"
    children = [child.get("digest", "") if isinstance(child, dict) else ""
                for child in document.get("manifests") or []]
    if any(not re.fullmatch(r"sha256:[0-9a-f]{64}", child) for child in children):
        return None, "the index lists a child with no usable digest"
    return children, ""


class Registry:
    """Every registry interaction this job makes. Read methods first, then the one write."""

    def __init__(self, name: str, http=None) -> None:
        self.name = name
        self._tag_cache: dict[tuple[str, str], tuple[str | None, str]] = {}
        self._tag_detail_cache: dict[str, tuple[list["Tag"] | None, str]] = {}
        # The registry's OWN HTTP API, for the one read that runs thousands of times (#7991).
        # `http` is the seam the self-test drives: `(method, url, headers, body) -> (status,
        # bytes)`, raising `OSError` for a transport fault. A SUCCESSFUL ACR refresh token is taken
        # ONCE per run and each repository's pull token once; both live on this instance only. A
        # FAILED exchange is not cached at first (#9191): it makes only the read that met it
        # INDETERMINATE, and the next read asks again, so one transient AAD/network hiccup cannot
        # turn every later index read of the run indeterminate. After REFRESH_FAILURE_BUDGET
        # consecutive failures the outage is taken as sustained and the failure is reused.
        self._http = http or _urllib_http
        self._token_lock = threading.Lock()
        self._refresh_token: str | None = None
        # Consecutive failed exchanges; past REFRESH_FAILURE_BUDGET the last failure IS cached, so a
        # sustained AAD outage costs a few `az` calls, not one per read (thousands per run).
        self._refresh_failures = 0
        self._refresh_failure: str | None = None
        self._pull_tokens: dict[str, str] = {}

    # -- reads ----------------------------------------------------------------------------------

    def control_probe(self) -> None:
        consistency.registry_control_probe(self.name)

    def manifests(self, acr_repo: str) -> tuple[list["Manifest"] | None, str]:
        rc, out, err = consistency.az(
            ["acr", "manifest", "list-metadata", "--registry", self.name,
             "--name", acr_repo, "-o", "json"]
        )
        if rc != 0:
            return None, public_diagnostic(err, 300)
        try:
            raw_list = json.loads(out)
        except json.JSONDecodeError as exc:
            return None, f"list-metadata did not return JSON: {exc}"
        parsed: list[Manifest] = []
        for raw in raw_list:
            # ACR nests the lock flags under `changeableAttributes`; some API versions also carry
            # them flat. Read both, and default to UNLOCKED — the safe direction, because it makes
            # the job try to lock rather than assume protection it has not seen.
            attributes = raw.get("changeableAttributes") or {}
            parsed.append(Manifest(
                acr_repo=acr_repo,
                digest=raw.get("digest", ""),
                media_type=raw.get("mediaType", "") or "",
                delete_enabled=attributes.get("deleteEnabled", raw.get("deleteEnabled", True)),
                write_enabled=attributes.get("writeEnabled", raw.get("writeEnabled", True)),
                tags=raw.get("tags") or [],
            ))
        return parsed, ""

    def repositories(self) -> tuple[list[str] | None, str]:
        rc, out, err = consistency.az(["acr", "repository", "list", "--name", self.name, "-o", "json"])
        if rc != 0:
            return None, public_diagnostic(err, 300)
        try:
            return json.loads(out), ""
        except json.JSONDecodeError as exc:
            return None, f"repository list did not return JSON: {exc}"

    def resolve_tag(self, acr_repo: str, tag: str) -> tuple[str | None, str]:
        """A tag's digest. (None, 'absent') when the registry says so; (None, 'INDETERMINATE: …')
        for every other failure — a credential or a network fault is NEVER evidence of absence."""
        key = (acr_repo, tag)
        if key in self._tag_cache:
            return self._tag_cache[key]
        rc, out, err = consistency.az(
            ["acr", "repository", "show", "--name", self.name,
             "--image", f"{acr_repo}:{tag}", "--query", "digest", "-o", "tsv"]
        )
        if rc == 0 and out.strip().startswith("sha256:"):
            result: tuple[str | None, str] = (out.strip(), "")
        elif rc == 0:
            result = (None, f"INDETERMINATE: az answered 0 but no digest: {public_diagnostic(out, 120)!r}")
        else:
            blob = err.lower()
            if any(marker in blob for marker in TAG_ABSENT_MARKERS):
                result = (None, "absent")
            else:
                result = (None, "INDETERMINATE: " + public_diagnostic(err, 300))
        self._tag_cache[key] = result
        return result

    def index_children(self, acr_repo: str, digest: str) -> tuple[list[str] | None, str]:
        """The platform manifests one image index references. `None` is INDETERMINATE.

        🚨 READ OVER THE REGISTRY'S OWN HTTP API, NOT ONE `az` PROCESS PER INDEX (#7991). This
        read runs once per wanted image index — 2,371 of them on 2026-11-08, 2,824 on 2026-11-13,
        and the set grows by roughly 90 a day while the purge is paused. As one `az acr manifest
        show` each (~3.8 s: an interpreter start plus an AAD → ACR token exchange, on an 8-wide
        pool) it was ~1,350 s of a 1,800 s job, and on 2026-11-13 it pushed the job past its
        30-minute cap mid read-back: run 43341717311 was CUT with no verdict at all. An index is
        content-addressed, so the bytes the registry returns for `<repo>@<digest>` are checked
        against that digest before a single child is believed — a STRONGER read than `az`'s, which
        trusted whatever JSON came back. Every failure is still INDETERMINATE, never an empty
        closure."""
        token, error = self._pull_token(acr_repo)
        if token is None:
            return None, error
        url = f"https://{self.login_server}/v2/{acr_repo}/manifests/{digest}"
        status, body, detail = self._get_manifest(url, token)
        if status == 401:
            # A pull token outlived its life mid-run: exchange once more, then believe the answer.
            token, error = self._pull_token(acr_repo, renew=True)
            if token is None:
                return None, error
            status, body, detail = self._get_manifest(url, token)
        if status != 200 or body is None:
            return None, detail or f"GET {acr_repo}@{digest[:19]}… answered HTTP {status}"
        return parse_index_children(body, digest)

    @property
    def login_server(self) -> str:
        return f"{self.name}.azurecr.io"

    REFRESH_FAILURE_BUDGET = 3

    def _refresh(self) -> tuple[str | None, str]:
        """The run's ACR refresh token (`az acr login --expose-token`). Never printed. A success is
        taken once and reused. A failure is answered for THIS read only and the next read retries
        the exchange (#9191) — up to REFRESH_FAILURE_BUDGET consecutive failures, after which the
        last failure is reused for the rest of the run, so a sustained outage stays fast."""
        with self._token_lock:
            if self._refresh_token is not None:
                return self._refresh_token, ""
            if self._refresh_failure is not None:
                return None, self._refresh_failure
            rc, out, err = consistency.az(
                ["acr", "login", "--name", self.name, "--expose-token", "-o", "json"])
            token = ""
            if rc == 0:
                try:
                    token = (json.loads(out) or {}).get("accessToken") or ""
                except (json.JSONDecodeError, AttributeError):
                    token = ""
            if token:
                self._refresh_token = token
                self._refresh_failures = 0
                return token, ""
            if rc != 0:
                why = ("could not take an ACR token (`az acr login --expose-token`): "
                       + public_diagnostic(err, 300))
            else:
                why = "`az acr login --expose-token` answered 0 with no accessToken"
            self._refresh_failures += 1
            if self._refresh_failures >= self.REFRESH_FAILURE_BUDGET:
                self._refresh_failure = (why + f" ({self._refresh_failures} consecutive failed "
                                         "exchanges — not retried again this run)")
                return None, self._refresh_failure
            return None, why

    def _pull_token(self, acr_repo: str, renew: bool = False) -> tuple[str | None, str]:
        """A PULL-scoped access token for one repository, exchanged from the refresh token."""
        with self._token_lock:
            if not renew and acr_repo in self._pull_tokens:
                return self._pull_tokens[acr_repo], ""
        refresh, error = self._refresh()
        if refresh is None:
            return None, error
        form = urlencode({"grant_type": "refresh_token", "service": self.login_server,
                          "scope": f"repository:{acr_repo}:pull",
                          "refresh_token": refresh}).encode()
        status, body, detail = self._call(
            "POST", f"https://{self.login_server}/oauth2/token",
            {"Content-Type": "application/x-www-form-urlencoded"}, form)
        if status != 200 or body is None:
            return None, ((detail or f"the token endpoint answered HTTP {status}")
                          + f" for a pull token on {acr_repo}")
        try:
            token = (json.loads(body) or {}).get("access_token") or ""
        except (json.JSONDecodeError, UnicodeDecodeError, AttributeError):
            token = ""
        if not token:
            return None, f"the token endpoint answered no access_token for {acr_repo}"
        with self._token_lock:
            self._pull_tokens[acr_repo] = token
        return token, ""

    def _get_manifest(self, url: str, token: str) -> tuple[int, bytes | None, str]:
        return self._call("GET", url, {"Authorization": f"Bearer {token}",
                                       "Accept": ", ".join(sorted(MANIFEST_ACCEPT))}, None)

    def _call(self, method: str, url: str, headers: dict[str, str],
              body: bytes | None) -> tuple[int, bytes | None, str]:
        """One registry HTTP call; a TRANSIENT answer (429, 5xx, a transport fault) is retried
        twice, a verdict never. Returns (status, body or None, diagnostic). The diagnostic names
        the method, the path and the status only — never a header or a form, so never a token."""
        path = urlsplit(url).path
        status, detail = 0, ""
        for attempt in range(3):
            try:
                status, payload = self._http(method, url, headers, body)
            except OSError as exc:
                status = 0
                detail = f"{method} {path}: transport fault: {public_diagnostic(str(exc), 200)}"
            else:
                if status == 200:
                    return status, payload, ""
                detail = f"{method} {path} answered HTTP {status}"
                if status not in REGISTRY_TRANSIENT_STATUSES:
                    return status, None, detail
            if attempt < 2:
                time.sleep(self.retry_pause * (attempt + 1))
        return status, None, detail + " (3 attempts)"

    retry_pause = 2.0

    def read_delete_enabled(self, acr_repo: str, digest: str) -> tuple[bool | None, str]:
        """The manifest's CURRENT `deleteEnabled`, read back. `None` is INDETERMINATE — the
        registry did not answer, which is never evidence that a lock took.

        🚨 This exists because the only thing this whole job does is set that one attribute, and
        until #3438's follow-up the job believed `az`'s EXIT CODE that it had. An exit code is a
        statement about the request, not about the manifest: a `-o none` write that returns 0
        without the attribute changing (a subscription-level policy, an API version whose
        `--delete-enabled` is inert, a proxy that accepted and dropped it) would leave the job
        reporting `Protected N manifest(s)` over manifests the 03:00 purge can still delete. That is
        AGENTS.md's "a verification step that cannot fail is not a verification step", applied to
        the job's own postcondition."""
        rc, out, err = consistency.az(
            ["acr", "repository", "show", "--name", self.name,
             "--image", f"{acr_repo}@{digest}",
             "--query", "changeableAttributes.deleteEnabled", "-o", "tsv"]
        )
        if rc != 0:
            return None, "INDETERMINATE: " + public_diagnostic(err, 300)
        answer = out.strip().lower()
        if answer in ("true", "false"):
            return answer == "true", ""
        return None, f"INDETERMINATE: az answered 0 but not a boolean: {public_diagnostic(out, 120)!r}"

    def tags(self, acr_repo: str) -> tuple[list["Tag"] | None, str]:
        """Every TAG of one repository, with its OWN lock attributes.

        🚨 A TAG HAS ITS OWN `deleteEnabled`, AND IT IS THE ONE THE PURGE READS WHEN IT DELETES A
        TAG. Measured 2026-09-12 on meshweaver.azurecr.io: `memex-portal-ai:3.0.0-ci.8372` — the tag
        both production overlays pin — read `deleteEnabled: true` while the manifest it resolves to
        read `false`. Azure/acr-cli decides tag deletion on the TAG:

            if includeLocked || (*(*tag.ChangeableAttributes).DeleteEnabled &&
                                 *(*tag.ChangeableAttributes).WriteEnabled) { … eligible … }

        So a manifest lock saves the BYTES and not the REFERENCE: the purge deletes the tag, the
        manifest survives locked and untagged, and `…/memex-portal-ai:3.0.0-ci.8372` answers
        `manifest unknown` to the next pull — the same wedge, from a fully protected manifest. The
        same registry read says 1,396 tags in that repository and ZERO of them locked."""
        if acr_repo in self._tag_detail_cache:
            return self._tag_detail_cache[acr_repo]
        result = self._list_tags(acr_repo)
        self._tag_detail_cache[acr_repo] = result
        return result

    def _list_tags(self, acr_repo: str) -> tuple[list["Tag"] | None, str]:
        """One UNCACHED `show-tags --detail` — the plan's read and the batched read-back share it."""
        rc, out, err = consistency.az(
            ["acr", "repository", "show-tags", "--name", self.name,
             "--repository", acr_repo, "--detail", "-o", "json"]
        )
        if rc != 0:
            result: tuple[list[Tag] | None, str] = (None, public_diagnostic(err, 300))
        else:
            try:
                raw_list = json.loads(out)
            except json.JSONDecodeError as exc:
                result = (None, f"show-tags did not return JSON: {exc}")
            else:
                result = ([Tag(acr_repo=acr_repo,
                               name=raw.get("name", ""),
                               digest=raw.get("digest", ""),
                               # UNLOCKED is the safe default: it makes the job try to lock rather
                               # than assume a protection it has not read.
                               delete_enabled=(raw.get("changeableAttributes") or {}).get(
                                   "deleteEnabled", True))
                           for raw in raw_list], "")
        return result

    # -- the batched read-backs -----------------------------------------------------------------
    #
    # 🚨 ONE FRESH LISTING PER REPOSITORY, READ AFTER EVERY WRITE TO IT HAS RETURNED, IN PLACE OF ONE
    # `az` PROCESS PER ITEM. It reads the SAME attribute (`changeableAttributes.deleteEnabled`) off
    # the registry, after the write, so it proves the same postcondition. It only ever CONFIRMS: an
    # item the listing reports `false` is locked; an item it reports anything else for, omits, or
    # could not be listed at all is asked again on its own through `read_delete_enabled` /
    # `read_tag_delete_enabled`, whose answer decides — exactly the verdicts of the per-item path.
    # Never the plan's cached copy: that was read BEFORE the writes and would confirm nothing.

    def read_back_manifests(self, acr_repo: str) -> tuple[list["Manifest"] | None, str]:
        return self.manifests(acr_repo)

    def read_back_tags(self, acr_repo: str) -> tuple[list["Tag"] | None, str]:
        return self._list_tags(acr_repo)

    def read_tag_delete_enabled(self, acr_repo: str, tag: str) -> tuple[bool | None, str]:
        """The TAG's current `deleteEnabled`, read back after a write. `None` is INDETERMINATE."""
        rc, out, err = consistency.az(
            ["acr", "repository", "show", "--name", self.name,
             "--image", f"{acr_repo}:{tag}",
             "--query", "changeableAttributes.deleteEnabled", "-o", "tsv"]
        )
        if rc != 0:
            return None, "INDETERMINATE: " + public_diagnostic(err, 300)
        answer = out.strip().lower()
        if answer in ("true", "false"):
            return answer == "true", ""
        return None, f"INDETERMINATE: az answered 0 but not a boolean: {public_diagnostic(out, 120)!r}"

    # -- the two writes -------------------------------------------------------------------------

    def set_tag_delete_enabled(self, acr_repo: str, tag: str, enabled: bool) -> tuple[bool, str]:
        """Lock (or release) the TAG itself. Delete only — never `--write-enabled`, which would
        refuse the retag `release.yml` promotes with and buys no purge protection (acr-cli requires
        BOTH attributes true to delete a tag, so `deleteEnabled: false` alone already refuses it)."""
        rc, _, err = consistency.az(
            ["acr", "repository", "update", "--name", self.name,
             "--image", f"{acr_repo}:{tag}",
             "--delete-enabled", "true" if enabled else "false",
             "-o", "none"]
        )
        return (rc == 0, public_diagnostic(err, 300))

    def set_delete_enabled(self, acr_repo: str, digest: str, enabled: bool) -> tuple[bool, str]:
        rc, _, err = consistency.az(
            ["acr", "repository", "update", "--name", self.name,
             "--image", f"{acr_repo}@{digest}",
             "--delete-enabled", "true" if enabled else "false",
             "-o", "none"]
        )
        return (rc == 0, public_diagnostic(err, 300))


@dataclass
class Manifest:
    acr_repo: str
    digest: str
    delete_enabled: bool
    write_enabled: bool
    tags: list[str]
    media_type: str = ""


@dataclass
class Tag:
    """One TAG of one repository, carrying its OWN lock attribute — see `Registry.tags`."""

    acr_repo: str
    name: str
    digest: str
    delete_enabled: bool


@dataclass
class WantedTag:
    """One tag REFERENCE the fleet depends on resolving, and every place that depends on it.

    A digest pin needs only the manifest. A TAG pin — every deployment overlay, and every image an
    instance is running — needs the tag to keep resolving, which is a separate attribute on a
    separate object."""

    acr_repo: str
    tag: str
    sources: list[str] = field(default_factory=list)
    problem: str = ""


@dataclass
class Instance:
    """One installation the fleet is expected to have, and what it turned out to be running.

    🚨 THE IDENTITY IS `gh_repo:id`, NOT `id` (#3438, 2026-09-15). `Hosting__Deployment` is unique
    inside ONE deployments repository and inside nothing larger: `Systemorph/Umbrella.Memex` was
    created at 2026-09-14T21:30Z and its control instance is `memex` too, which is correct — it is
    the client's memex — and it took this lane down the same night, because a bare id keyed both to
    one slot and the second one read as "declared by two overlays, so which host answers for it is
    ambiguous". Neither installation was then asked anything, `memex` — the installation actually
    exposed to the ACR purge — got no locks either, and the red sat on `pause.reEnableWhen`.
    `label` is what a human reads: the bare id while it is unique across the fleet, the qualified
    key the moment it is not, so a report can never name two installations the same way."""

    id: str
    gh_repo: str = ""            # the deployments repository whose overlay declares it
    host: str | None = None
    source: str = ""
    state: str = "live"          # live | not-installed | retired
    reason: str = ""             # why it is not live, from the roster
    commit: str | None = None    # what /api/version answered
    version: str | None = None
    error: str = ""              # why it could not be asked, or could not be believed
    manifests: list[str] = field(default_factory=list)   # the closure this instance pins alive
    # Declared out of this lane's scope: live, answering, and served by a fleet-unlockable registry.
    out_of_scope: bool = False
    # Registry hosts THIS installation's overlay pins images in, other than the ACR this lane locks.
    foreign_registries: list[str] = field(default_factory=list)
    # The same pins as (host, repository) — because a HOST is the wrong unit for `ghcr.io`, which
    # serves `systemorph/*` (ours, published by our own CD) beside `distribution/*` (the registry
    # service's own image, which cannot come from the registry it boots). #4323.
    foreign_references: list[tuple[str, str]] = field(default_factory=list)
    # Those of them declared `fleet-unlockable` — the ones that make it out of scope.
    unlockable_registries: list[str] = field(default_factory=list)
    # 🚨 AND THOSE THE TABLE DOES NOT CLASSIFY AT ALL, carried rather than inferred from an EMPTY
    # `unlockable_registries`. An undeclared host leaves that list empty exactly as a `third-party`
    # one does, so the two were indistinguishable downstream and `resolve_running_sets` said "every
    # one of them declared `third-party`" about a host the record had never heard of — a sentence
    # that is FALSE, printed by the run that refused because it was undeclared, in the lane whose
    # log is the only place anyone reads either fact.
    undeclared_registries: list[str] = field(default_factory=list)
    # What every message about this installation says. Assigned once the whole fleet is known.
    label: str = ""

    @property
    def key(self) -> str:
        """The identity: an id is unique inside ONE deployments repository and nothing larger."""
        return f"{self.gh_repo}:{self.id}"


@dataclass
class Wanted:
    """One manifest the fleet pins, and every place that pins it."""

    acr_repo: str
    digest: str | None                 # None while an axis-2 tag is unresolved
    sources: list[str] = field(default_factory=list)
    tag: str | None = None             # axis 2 only
    problem: str = ""                  # non-empty ⇒ a blocker, and nothing to lock


@dataclass
class Plan:
    wanted: list[Wanted] = field(default_factory=list)
    already_protected: list[Wanted] = field(default_factory=list)
    to_lock: list[Wanted] = field(default_factory=list)
    release_candidates: list[Manifest] = field(default_factory=list)
    blockers: list[str] = field(default_factory=list)
    locked_now: int = 0
    released_now: int = 0
    # The denominator, carried rather than recomputed, so the report and the verdict read the
    # same numbers by construction.
    axis1_sites: int = 0
    axis1_unclassified: int = 0
    axis1_image_repos: int = 0        # repositories that NAME a platform image without pinning one
    axis2_sites: int = 0
    axis2_pairs: dict[tuple[str, str], list[str]] = field(default_factory=dict)
    # "<repo> <overlay path>" -> marker line, for every overlay that declares itself NOT INSTALLED.
    not_installed_sources: dict[str, str] = field(default_factory=dict)
    # One line per pin that does not resolve and was NOT made a blocker because every overlay naming
    # it declares itself not installed. Printed, never silent.
    skipped_not_installed: list[str] = field(default_factory=list)
    # The TAG half: a reference that must keep RESOLVING, which is a different object from the
    # manifest it resolves to and carries its own lock attribute.
    wanted_tags: list[WantedTag] = field(default_factory=list)
    tags_already_protected: list[WantedTag] = field(default_factory=list)
    tags_to_lock: list[WantedTag] = field(default_factory=list)
    tags_locked_now: int = 0
    platform_manifests: int = 0       # children pulled in by an index in the wanted set
    # AXIS 3: the installations, and whether the inventory of them is COMPLETE.
    instances: list[Instance] = field(default_factory=list)
    inventory_complete: bool = False
    # 🚨 THE SECOND REGISTRY'S PROTECTED SET (#4230). Every reference the fleet's COMMITTED overlays
    # make to a host this lane cannot lock — (registry host, repository, tag, where). Nothing here
    # is ever locked; it is collected so the nightly run can PRINT what a cleanup on that registry
    # would have to keep. That printout IS the dry run: a registry with no lock has no object to
    # write a protected set into, so the only artifact available is the derivation itself.
    # Doc/Architecture/FleetRegistryRetention.
    foreign_references: list[tuple[str, str, str, str]] = field(default_factory=list)


# ── Planning: pure over its inputs, so the self-test can falsify it with no network ─────────────


def build_plan(axis1: list, axis2: list[OverlayScan]) -> Plan:
    """Everything decidable WITHOUT the registry: what is pinned, and what was not looked at."""
    plan = Plan()

    # ---- blockers that mean "a pin was not looked at" -----------------------------------------
    for scan in axis1:
        if scan.unreadable:
            plan.blockers.append(
                f"{scan.gh_repo}: its workflows could not be read, so its digest pins were NOT "
                f"looked for — {scan.unreadable}"
            )
        for bad in scan.malformed:
            plan.blockers.append(
                f"{scan.gh_repo} — {bad.filename}:{bad.line} `{bad.name}` is pin-shaped and its "
                f"value {bad.value!r} is not a digest (I4). A placeholder reads as an absence to a "
                f"looser matcher, so it is a failure here, never a silence."
            )
    for scan in axis2:
        if scan.unreadable:
            plan.blockers.append(
                f"{scan.gh_repo}: its deployment overlays could not be read, so its TAG pins were "
                f"NOT looked for — {scan.unreadable}"
            )
        # The committed half of the OTHER registry's protected set, collected here rather than
        # re-derived at report time so the number the report prints and the set it lists are the
        # same object (#4230).
        plan.foreign_references.extend(
            (host, repo, tag, f"{scan.gh_repo} {where}") for host, repo, tag, where in scan.foreign)

    # ---- axis 1: a classified digest pin ------------------------------------------------------
    by_key: dict[tuple[str, str], Wanted] = {}
    axis1_sites = 0
    axis1_unclassified = 0
    for scan in axis1:
        for site in scan.sites:
            if site.kind != "digest":
                continue
            axis1_sites += 1
            where = f"{scan.gh_repo} {site.filename}:{site.line} `{site.name}`"
            if not site.role:
                axis1_unclassified += 1
                plan.blockers.append(
                    f"{where} pins {site.value} and NO ACR repository could be determined for it "
                    "(I5). An unclassified pin has not been checked — and for locking it is worse: "
                    "there is no manifest to protect. Bind it to its image in the file, or add it "
                    "to ROLE_ALIASES in check-pin-set-consistency.py."
                )
                continue
            key = (site.role, site.value)
            entry = by_key.setdefault(key, Wanted(acr_repo=site.role, digest=site.value))
            entry.sources.append(where)

    # ---- axis 2: a tag pin. Its digest needs the registry, so it is only COLLECTED here. -------
    axis2_sites = 0
    for scan in axis2:
        for path, marker in scan.not_installed:
            plan.not_installed_sources[f"{scan.gh_repo} {path}"] = marker
        for acr_repo, tag, where in scan.pins:
            axis2_sites += 1
            plan.axis2_pairs.setdefault((acr_repo, tag), []).append(f"{scan.gh_repo} {where}")

    plan.wanted = list(by_key.values())
    plan.axis1_sites = axis1_sites
    plan.axis1_unclassified = axis1_unclassified
    plan.axis1_image_repos = sum(
        1 for scan in axis1
        if any(site.kind in ("digest", "image-name") for site in scan.sites))
    plan.axis2_sites = axis2_sites

    # ---- the denominator rule, per axis -------------------------------------------------------
    unreadable_axis1 = any(scan.unreadable for scan in axis1)
    unreadable_axis2 = any(scan.unreadable for scan in axis2)

    # 🚨 THE ZERO-PIN ABSOLUTE EXPIRED, AND ON 2026-09-12 IT FAILED THE PROTECTION LANE FOR IT.
    #
    # It used to read: "six repositories pinned a digest on 2026-09-06, so zero means the extractor
    # stopped matching". Run 34664099031 (01:12Z, 2026-09-12) died on exactly that line — two hours
    # before the purge — and the premise was simply no longer true. #3842 moved every satellite to
    # RESOLVING the platform set at run time (`platform-ref` / `resolve-platform.py`); measured the
    # same day with this repository's own extractor, the fleet declares ZERO digest pins and SIX
    # repositories that name a platform image without pinning one. Pinning did stop.
    #
    # An assertion about the FLEET can expire like that. An assertion about the INSTRUMENT cannot,
    # so that is what replaced it, and it is strictly stronger than what it replaces — it fails when
    # the digest matcher breaks even if the fleet happens to declare pins anyway:
    #
    #   * `extractor_control()` runs `extract()` over a fixture with two known digest pins on every
    #     run and reds if they stop being found. That is the "positive completeness evidence"
    #     Doc/Architecture/ReleasedArtifactRetention asks for in place of the zero assertion.
    #   * the denominator below stays, because a fleet that names NO platform image anywhere is
    #     still impossible — the satellites pull the tester and the portal on every run.
    if plan.axis1_image_repos == 0 and axis1_sites == 0 and not unreadable_axis1:
        plan.blockers.append(
            "AXIS 1 found ZERO digest pins AND ZERO repositories naming a platform image across "
            "the whole fleet. Zero pins is expected under #3842 (the satellites resolve the "
            "platform set at run time); zero repositories reaching for the images at all is not — "
            "six named one on 2026-09-12. Run --self-test."
        )
    if axis2_sites == 0 and not unreadable_axis2:
        plan.blockers.append(
            "AXIS 2 found ZERO deployment-overlay tag pins across the whole fleet. Seven were "
            "measured on 2026-09-07 (Memex's three overlays and this repository's whisper chart), "
            "so zero means the overlay reader stopped matching, not that the overlays stopped "
            "pinning. Run --self-test."
        )
    return plan


# These are the ACR/GHCR image repositories promoted by release.yml. Numeric tags
# in cached third-party images or independently versioned helpers are not MW releases.
# --check-retention-record checks this set against the publisher's explicit repo loops.
ROSTER_PATH = "instances.json"
# 🚨 A CLIENT ESTATE IS NOT DECLARED IN THIS (PUBLIC) REPOSITORY. Its deployments repository, its
# registry and its installations are the client's identity, so their roster lines live in a
# private source and reach this lane through the environment — the workflow maps the
# `ACR_RETENTION_PRIVATE_ROSTER` secret into this variable. The value is a JSON document of the
# SAME shape as `instances.json` (`repositories`, `registries`, `instances`), merged over the
# committed one. Absent (a fork, a local run) means "the committed fleet only": a client
# repository the scan then reaches is an UNDECLARED repository and reds, as it should.
PRIVATE_ROSTER_ENV = "MW_ACR_PRIVATE_ROSTER"


def merge_roster(committed: dict, private: dict) -> dict:
    """The committed roster with the private one laid over it — never silently overriding it.

    `repositories` and `registries` are keyed tables, and a key present in BOTH is a ValueError:
    two declarations of one host or repository would let the private line quietly replace the
    reviewed public one. `instances` lists are concatenated; the instance reader already reds on
    a key declared twice."""
    if not isinstance(private, dict):
        raise ValueError(f"{PRIVATE_ROSTER_ENV} is not a JSON object")
    merged = dict(committed)
    for table in ("repositories", "registries"):
        extra = private.get(table)
        if extra is None:
            continue
        if not isinstance(extra, dict):
            raise ValueError(f"{PRIVATE_ROSTER_ENV}: `{table}` is not an object")
        base = merged.get(table)
        if base is not None and not isinstance(base, dict):
            # Fail closed: filling a malformed COMMITTED table from the private one would hand the
            # readers' shape checks a valid object and hide the committed file's corruption.
            raise ValueError(f"instances.json: `{table}` is not an object")
        base = dict(base) if base is not None else {}
        clash = sorted(set(base) & set(extra))
        if clash:
            raise ValueError(f"{PRIVATE_ROSTER_ENV}: `{table}` re-declares {len(clash)} key(s) the "
                             "committed roster already declares")
        base.update(extra)
        merged[table] = base
    extra_instances = private.get("instances")
    if extra_instances is not None:
        if not isinstance(extra_instances, list):
            raise ValueError(f"{PRIVATE_ROSTER_ENV}: `instances` is not a list")
        merged["instances"] = list(merged.get("instances") or []) + extra_instances
    return merged


def private_roster_entries() -> dict[str, set[str]]:
    """What the PRIVATE roster declares, by KIND — `ids`, `hosts`, `repos`, `registries`.

    🚨 COMPLETE, with no length floor. This is the classification set: a row is private when the
    private roster names it, however short the name. The LOG-MASK set (`private_roster_values`)
    is a subset — a one-character mask would shred every log line — and must never be used to
    decide whether something is private, or a short identifier would be neither masked nor
    recognised. Empty without the secret or when it does not parse — the roster readers refuse a
    malformed one by name."""
    entries: dict[str, set[str]] = {"ids": set(), "hosts": set(), "repos": set(), "registries": set()}
    extra = os.environ.get(PRIVATE_ROSTER_ENV, "").strip()
    if not extra:
        return entries
    try:
        private = json.loads(extra)
    except ValueError:
        return entries         # the readers refuse it by name; nothing identifiable to mask
    if isinstance(private, dict):
        for table, kind in (("repositories", "repos"), ("registries", "registries")):
            if isinstance(private.get(table), dict):
                entries[kind].update(str(k).strip() for k in private[table])
        for entry in private.get("instances") or []:
            if isinstance(entry, dict):
                for key, kind in (("id", "ids"), ("repo", "repos"), ("host", "hosts")):
                    entries[kind].add(str(entry.get(key, "")).strip())
    for kind in entries:
        entries[kind].discard("")
    return entries


def private_roster_values() -> list[str]:
    """Every private identifier long enough to be a LOG MASK (four characters or more).

    For masking only. To decide whether a row is private use `private_roster_entries`, which has
    no length floor."""
    values = set().union(*private_roster_entries().values())
    return sorted(v for v in values if len(v) >= 4)


def mask_private_roster() -> list[str]:
    """Register every identifier the PRIVATE roster carries as a GitHub Actions log mask.

    This repository's run logs are public, and the lane's diagnostics name repositories,
    registries and installations verbatim — so an identifier that is private in the secret must
    not reappear in plain text on a red run. Called once from `main()` (never from the
    self-test, whose fixtures would mask ordinary words); a no-op outside GitHub Actions or
    without the secret. Returns the masked values so the caller can say how many."""
    if os.environ.get("GITHUB_ACTIONS") != "true":
        return []
    masked = private_roster_values()
    for value in masked:
        print(f"::add-mask::{value}")
        if "/" in value:       # an owner/name repository also appears as its bare name
            print(f"::add-mask::{value.split('/', 1)[1]}")
    return masked


def read_roster_document(path: Path) -> dict:
    """`instances.json` as every reader sees it: the committed file plus the private additions.

    Raises OSError / ValueError (json.JSONDecodeError is one) like `json.loads` did, so each reader
    keeps its own refusal for an unreadable roster — a malformed private roster is unreadable too,
    never an empty one."""
    document = json.loads(path.read_text(encoding="utf-8"))
    extra = os.environ.get(PRIVATE_ROSTER_ENV, "").strip()
    if not extra:
        return document
    return merge_roster(document, redact_private_prose(json.loads(extra)))


# 🚨 THE PRIVATE ROSTER'S PROSE NEVER REACHES THE PUBLIC LOG (Plugins#4364). The identifiers are
# masked (`mask_private_roster`), but a mask is an exact, CASE-SENSITIVE string: a `reason` or an
# `estate` that names the client in its own words — capitalised, possessive, in a subscription's
# display name — passed every mask and printed in plain text on every nightly run. So the prose is
# replaced before any reader sees it: every string that is a sentence (it holds whitespace), and
# every string under a key that is prose by definition, becomes this placeholder. Nothing reads
# prose except to require it non-empty and to print it, so the placeholder keeps every validator's
# verdict and prints nothing. Identifiers (`id`, `repo`, `host`, hosts and repositories as keys,
# `rule`, `disposition`, …) never hold whitespace and stay as they are, masked.
PRIVATE_PROSE_PLACEHOLDER = "(stated in the private roster; not printed in this public log)"
PRIVATE_PROSE_KEYS = frozenset({"reason", "estate", "verdict", "mechanism", "operator", "runFrom",
                                "measuredBy", "note", "notes", "comment", "_comment", "description"})


def redact_private_prose(value, key: str | None = None):
    """`value` with every prose string replaced by `PRIVATE_PROSE_PLACEHOLDER`. Pure.

    Emptiness is kept: an empty string or object stays empty and a scalar non-string stays as it
    is, so a validator that refuses a missing `reason` or a `null` estate still refuses it."""
    if isinstance(value, dict):
        # Under a prose key nothing is an identifier — not a value and not a KEY — and the readers
        # stringify the whole object, so a non-empty object there is replaced outright — but by an
        # OBJECT (#7599 review): this runs before the validators, and a malformed `estate: {…}`
        # turned into the placeholder string would pass the "a non-empty string" check.
        if key in PRIVATE_PROSE_KEYS:
            return {PRIVATE_PROSE_PLACEHOLDER: PRIVATE_PROSE_PLACEHOLDER} if value else value
        return {k: redact_private_prose(v, k) for k, v in value.items()}
    if isinstance(value, list):
        return [redact_private_prose(v, key) for v in value]
    # Whitespace INSIDE the value marks a sentence; padding does not — the readers `.strip()`.
    if isinstance(value, str) and value.strip() and (key in PRIVATE_PROSE_KEYS
                                                     or any(c.isspace() for c in value.strip())):
        return PRIVATE_PROSE_PLACEHOLDER
    return value
ROSTER_STATES = {"live", "not-installed", "retired"}
INSTANCE_PROBE_TIMEOUT = 25
# An installation that is being rolled can miss ONE read of `/api/version`, and one missed read used to
# red the whole nightly run (MeshWeaver#9976). So a read that got no verdict is asked again, spaced to
# outlast a pod switch. Bounded: an installation that stays silent is still a refusal.
INSTANCE_PROBE_ATTEMPTS = 3
INSTANCE_PROBE_PAUSE = 10.0
VERSION_ROUTE = "/api/version"

# 🚨 WHERE A HOSTED RUNNER REACHES AN INSTALLATION WHOSE HOST HAS NO PUBLIC ROUTE (owner, 2026-11-30:
# "no more public access at all"). An overlay's `ingress.host` is the installation's IDENTITY — what its
# OIDC audience (`Plugins:Registry:BuildPrincipalAudience`) and every roster key are built from — and it
# stays that. For the hosts listed here the runner cannot reach it any more: the instance answers only on
# its private network, and the incoming gate's proxy target (MeshWeaver.Deploy deploy/incoming-gate
# README → Proxy targets) is the one public door, admitting only the routes it lists. DECLARED, exact
# host → base, never a pattern on a private-name suffix: an installation not listed is reached at
# https://<host> exactly as before. A base WITH a path: every join keeps it. The control entry is
# pinned against `.github/control-instance.json` by the self-tests. Shared by AXIS 3's `/api/version`
# probe here and by `derive-combo-instances.py` (combo verification), so the two cannot disagree.
#
# Since 2026-12-01 the two records name their PRIVATE hosts (Systemorph/Memex `mesh/Deployments/{control,memex}.json`
# → `host`, owner: "completely disable the public endpoint"), so the overlays' `ingress.host` reads
# control.net.meshweaver.cloud and systemorph.net.meshweaver.cloud. Both names are listed, beside the
# retired public ones, so either vintage of the overlay reaches the same gate target.
GATE_PROXY_BASES = {
    "control.systemorph.com": "https://hooks.meshweaver.cloud/control",
    "control.net.meshweaver.cloud": "https://hooks.meshweaver.cloud/control",
    "memex.systemorph.com": "https://hooks.meshweaver.cloud/memex",
    "systemorph.net.meshweaver.cloud": "https://hooks.meshweaver.cloud/memex",
}

# 🚨 THE OIDC AUDIENCE IS AN IDENTIFIER, NOT A NETWORK ADDRESS — the same rule as build-follow.py's
# PROXY_AUDIENCES. The receiver checks a token's `aud` against the audience IT declares
# (`Plugins:Registry:BuildPrincipalAudience` on its record), and those stayed the public names when the
# records moved to their private hosts. So an installation called through a gate proxy base presents the
# audience that base fronts, whichever host its overlay names; every other installation presents
# https://<host>, as before.
GATE_AUDIENCES = {
    "https://hooks.meshweaver.cloud/control": "https://control.systemorph.com",
    "https://hooks.meshweaver.cloud/memex": "https://memex.systemorph.com",
}


def reach_base(host: str) -> str:
    """The base URL a hosted runner calls the installation at `host` on — its gate proxy base when
    GATE_PROXY_BASES declares one (canonical host: case-folded, trailing dot dropped), else
    `https://<host>` as written. Pure."""
    return GATE_PROXY_BASES.get((host or "").rstrip(".").lower(), f"https://{host}")


def reach_audience(host: str) -> str:
    """The OIDC audience a token for the installation at `host` is minted for — the identity its gate
    proxy base fronts (GATE_AUDIENCES) when it is called through one, else `https://<host>`. Pure."""
    return GATE_AUDIENCES.get(reach_base(host), f"https://{host}")


REGISTRY_DISPOSITIONS = {"fleet-unlockable", "third-party"}


def read_registry_dispositions(root: str) -> tuple[dict[str, tuple[str, str]], list[str]]:
    """What every registry the fleet's overlays name is, and what protects it — or that nothing does.

    🚨 THE UNIT IS THE REGISTRY, NOT THE INSTANCE, and that is what makes the declaration COMPLETE.
    A per-installation field answers "is this one out of scope"; it cannot answer "is every registry
    the fleet pins in accounted for". An installation pinning its declared registry AND a second
    undeclared one would pass a per-instance check while half its running set went unnamed.

    Two dispositions, and the difference is load-bearing:

      fleet-unlockable  a registry that serves MESHWEAVER'S OWN images and that this lane cannot
                        lock (`cr.meshweaver.cloud`). An installation running from one is out of
                        THIS lane's scope; whether anything retains it is a separate question, and
                        the `reason` is where that is stated rather than assumed.
      third-party       a registry whose images are somebody else's and were never this lane's to
                        protect (`ghcr.io/distribution/distribution` — the registry service's own
                        image). Reported, never a blocker.

    An UNDECLARED host is a blocker wherever it appears. Measured 2026-09-13 across the fleet's
    twelve overlays: exactly two hosts, `cr.meshweaver.cloud` (4 references) and `ghcr.io` (2, one
    of which was a line of prose) — so the table is small, and an addition to it is a reviewed
    sentence about a registry rather than a silent widening."""
    path = Path(root) / ".github" / "acr-retention" / ROSTER_PATH
    if not path.is_file():
        return {}, []          # the roster reader already reds on a missing file
    try:
        document = read_roster_document(path)
    except (OSError, ValueError):
        return {}, []          # …and on an unreadable one
    table: dict[str, tuple[str, str]] = {}
    problems: list[str] = []
    registries = document.get("registries")
    if registries is None:
        return {}, [f"{ROSTER_PATH}: no `registries` table. Every registry the fleet's overlays "
                    "name has to be accounted for, and an absent table accounts for none of them."]
    if not isinstance(registries, dict):
        return {}, [f"{ROSTER_PATH}: `registries` is not an object."]
    for host, entry in registries.items():
        if not isinstance(entry, dict):
            problems.append(f"{ROSTER_PATH}: `registries.{host}` is not an object.")
            continue
        disposition = str(entry.get("disposition", "")).strip()
        reason = str(entry.get("reason", "")).strip()
        if disposition not in REGISTRY_DISPOSITIONS:
            problems.append(f"{ROSTER_PATH}: `registries.{host}.disposition` is "
                            f"{disposition!r}; expected one of "
                            + ", ".join(sorted(REGISTRY_DISPOSITIONS)) + ".")
            continue
        if not reason:
            problems.append(
                f"{ROSTER_PATH}: `registries.{host}` has no `reason`. Declaring a registry out of "
                "this lane's reach without saying what — if anything — protects it instead is "
                "exactly where the next gap goes unnoticed.")
            continue
        table[host] = (disposition, reason)
    return table, problems


def check_registry_roster(referenced: set[str], declared: dict[str, tuple[str, str]],
                          publishes: set[str], pushed_to: set[str],
                          complete: bool = True,
                          unreadable: tuple[str, ...] = ()) -> list[str]:
    """The OTHER direction on the `registries` table: a declaration nothing in the fleet answers to.

    🚨 THIS IS THE ARM THAT WOULD HAVE NAMED THE SIX-DAY RED, and the incident is the argument for
    it. `registries` was the only one of this file's three tables checked in ONE direction. The
    strict half — an undeclared host is a blocker — is `classify_foreign_registries`, and it worked:
    it refused, correctly, on 2026-09-17. What nothing checked was the half that had gone wrong
    FIRST. A client's estate was deleted on 2026-09-16 and rebuilt on 2026-09-17 in the client's own
    subscription and tenant, minting a new ACR (`clientacr2`); the overlay moved to it
    the same morning and the declaration stayed on `clientacr1`, a registry that no
    longer exists in any subscription. The record went on validating green — a `disposition`, a
    `reason`, an `out-of-estate` retention block, all well-formed prose about nothing — while the
    lane reported the NEW host as unknown. Umbrella.Memex's own commit for the twin defect in its
    records says it in four words: *"and nothing could tell us"*.

    It is the same doctrine `check_repository_roster` and `check_publication_accounting` already
    carry, one level up: a stale exemption accounts for nothing and hides the next one. And the
    hiding is not hypothetical here — a table accumulating one dead entry per estate churn is a
    table where the next reader cannot tell which line describes the registry in front of them.

    🚨 THE POPULATION IS A UNION OF THREE, so this can never contradict the gate next door. A host
    is answered for by:

      * an OVERLAY REFERENCE — the fleet pins an image there (the `foreign_references` set, the
        same object the PROTECTED SET report prints, so the report and this verdict cannot drift);
      * a `publishes` BLOCK — `check_publication_accounting` owns those and already reds on a block
        nothing pushes to any more, so deleting the host here would deadlock the two gates against
        each other: one demanding the line go, the other demanding it exist;
      * the fleet PUSHING there, derived from the publishing lanes rather than read from this
        record — `cr.meshweaver.cloud` is exactly that case and carries no `publishes` block,
        because its `fleet-unlockable` disposition already says our images live there.

    🚨 `complete` IS THE DENOMINATOR AND ONLY `--discover` SUPPLIES ONE, exactly as for the
    repository table: "this host is unknown" is sound over any scan, "nothing answers to this
    declaration" is sound only over the whole fleet, and `--repos`/`--root` deliberately scan part
    of it. A partial run SAYS it did not assert this rather than asserting it wrongly.

    🚨 AN UNREADABLE OVERLAY TREE STANDS THE STALE DIRECTION DOWN ENTIRELY (#5156 review), and
    `complete` alone is NOT that condition: a full `--discover` stays complete while one repository's
    tree could not be read. If the only overlay referencing a declared registry lives in that
    repository, its references read as zero and this arm would emit a FALSE cause beside the real
    unreadable-repository blocker — "two contradictory blockers about one thing send the reader to
    delete the line that is right", which is #4396's lesson one table over.

    🚨 And the sibling's remedy does NOT transfer, which is why this takes its own argument.
    `check_repository_roster` can count an unreadable tree as REACHED because a repository's identity
    IS its name. A registry's reference lives INSIDE the unread file, so there is no host to credit
    and nothing to compare — the only sound answer is not to assert at all, and to SAY so, because
    "not checked" and "checked and clean" are the confusion this whole file is made of. The STRICT
    direction is untouched: an undeclared host in front of the run still reds, because an unreadable
    tree may buy a missing assertion and never a widening."""
    problems: list[str] = []
    for host in sorted(declared):
        if host == LANE_REGISTRY:
            # Not a staleness question: pins to the lane's own registry are extracted as IN-SCOPE
            # repositories and never appear among the foreign references, so "nothing references
            # it" would be a true sentence about the wrong thing. The defect is the declaration.
            problems.append(
                f"{ROSTER_PATH}: `registries.{host}` declares the registry THIS LANE LOCKS. Both "
                "dispositions are statements about a host this lane cannot lock — `fleet-unlockable` "
                "that our images live somewhere out of reach, `third-party` that the images are not "
                "ours — and both are false about the subject of the script. Delete the entry.")
            continue
        if host in referenced or host in publishes or host in pushed_to:
            continue
        if not complete or unreadable:
            continue
        # 🚨 THE DIAGNOSTIC NAMES ONLY THIS HOST (#5156 review). It used to carry the client-estate
        # incident inline — including *"while the lane refused over the ACR that replaced it"*,
        # which on any OTHER stale host is not a stale example but a false assertion that a
        # replacement exists, sending an operator to a registry that has nothing to do with it.
        # The incident belongs in the docstring above, where it is a historical statement; a
        # printed blocker says what is true of the host in front of it and nothing else.
        problems.append(
            f"{ROSTER_PATH}: `registries.{host}` is declared and NOTHING in the fleet answers to "
            "it — no deployment overlay pins an image there, it carries no `publishes` block, and "
            "no publishing lane pushes to it. A declaration whose registry is gone accounts for "
            "nothing and reads exactly like one that is in force, so this is a blocker rather "
            f"than a note. Either delete the line, or point it at the host `{host}` was replaced "
            "by if an estate moved.")
    return problems


def read_instance_roster(root: str) -> tuple[dict[str, tuple[str, str, str]], list[str]]:
    """The DECLARED state of any installation that is not live, from `.github/acr-retention/`.

    🚨 THE OVERLAYS ARE THE DENOMINATOR; THIS FILE ONLY EXPLAINS AN ABSENCE. An installation the
    overlays declare and this file does not is LIVE — so forgetting to write an entry makes the run
    stricter, never looser, which is the only direction a hand-maintained file may fail in. #3858
    asks for the other half in as many words: *retirement is explicit and auditable; a temporarily
    unavailable portal is not treated as retired*. Silence is unavailability. Only a line here,
    committed and reviewable, is retirement.

    🚨 AN ENTRY MAY NAME ITS `repo`, AND IT MUST WHERE TWO REPOSITORIES DECLARE THE SAME id
    (#3438, 2026-09-15). Identity is `gh_repo:id`, so an unqualified entry can only be resolved
    while exactly one repository in the fleet declares that id; the moment a second does, the same
    line would exempt an installation nobody wrote it about — a silent exemption, which is the one
    direction this file may not fail in. `build_instances` reds on that rather than picking one.
    The key here is `owner/name:id` for a qualified entry and the bare `id` otherwise, which is why
    an `id` may not itself contain a `:` or a `/`."""
    path = Path(root) / ".github" / "acr-retention" / ROSTER_PATH
    if not path.is_file():
        return {}, [f"the instance roster {path} is missing, so no installation can be declared "
                    "retired or not-yet-installed and every one of them is expected to answer."]
    try:
        document = read_roster_document(path)
    except (OSError, ValueError) as exc:
        return {}, [f"the instance roster {path} could not be read: {exc}. An unreadable roster is "
                    "not an empty one."]
    roster: dict[str, tuple[str, str, str]] = {}
    problems: list[str] = []
    for entry in document.get("instances", []):
        ident = str(entry.get("id", "")).strip()
        state = str(entry.get("state", "")).strip()
        reason = str(entry.get("reason", "")).strip()
        registry = str(entry.get("registry", "")).strip()
        repo = str(entry.get("repo", "")).strip()
        if not ident:
            problems.append(f"{ROSTER_PATH}: an entry has no `id`.")
            continue
        if ":" in ident or "/" in ident:
            problems.append(
                f"{ROSTER_PATH}: `{ident}` is not an installation id — a `:` or a `/` in it would "
                "collide with the `owner/name:id` key this file is resolved by, so an entry could "
                "silently take the place of a qualified one. Put the repository in `repo`.")
            continue
        if repo and repo.count("/") != 1:
            problems.append(
                f"{ROSTER_PATH}: `{ident}` declares `repo: {repo!r}`, which is not an "
                "`owner/name`. It is compared against the repository whose overlay declares the "
                "installation, so a shorthand matches nothing and the entry exempts nobody.")
            continue
        if state not in ROSTER_STATES:
            problems.append(f"{ROSTER_PATH}: `{ident}` has state {state!r}; expected one of "
                            + ", ".join(sorted(ROSTER_STATES)) + ".")
            continue
        # 🚨 A PER-INSTANCE `registry` CANNOT BE COMPLETE, so it is refused rather than supported.
        # It answers "is THIS one out of scope" and never "is every registry the fleet pins in
        # accounted for" — an installation pinning its declared registry AND a second undeclared
        # one would pass it with half its running set unnamed. The `registries` table one level up
        # is the unit that can be complete; see `read_registry_dispositions`.
        if registry:
            problems.append(
                f"{ROSTER_PATH}: `{ident}` carries a per-instance `registry`. Declare the registry "
                "in the top-level `registries` table instead — per instance it can never be shown "
                "to cover every registry the fleet pins in.")
            continue
        if state != "live" and not reason:
            problems.append(f"{ROSTER_PATH}: `{ident}` is {state} with no `reason`. A declaration "
                            "that explains nothing is the hand list this job exists to replace.")
            continue
        key = f"{repo}:{ident}" if repo else ident
        if key in roster:
            # 🚨 LAST-WINS ON A FILE THAT GRANTS EXEMPTIONS IS A SILENT EXEMPTION. Two entries for
            # one installation let the order of a JSON array decide whether it must answer, so a
            # `live` line added above an old `retired` one changes nothing and reads as if it did.
            problems.append(
                f"{ROSTER_PATH}: `{key}` is declared TWICE ({roster[key][0]} and {state}). "
                "Which one is in force would be decided by the order of the array, so neither is. "
                "Delete the line that no longer applies.")
            continue
        roster[key] = (state, reason, repo)
    return roster, problems


def read_repository_roster(root: str) -> tuple[dict[str, str], list[str]]:
    """Which repositories the fleet's deployment overlays come from — `(owner/name → reason)`.

    🚨 THIS IS THE HALF THAT STOPS THE QUALIFICATION BECOMING AN EXEMPTION (#3438, 2026-09-15).
    Keying an installation by `gh_repo:id` is what lets `Systemorph/Memex` and
    `Systemorph/Umbrella.Memex` each declare a `memex` — but on its own it also means a new
    deployments repository joins the fleet SILENTLY, its installations becoming their own slots
    with nobody having read a line about them. "A fork reds the lane" would then have been traded
    for "a fork is invisible to it", which is the same defect wearing the other costume.

    So the unit is the REPOSITORY and it is checked BOTH ways: a repository whose tree carries
    deployment overlays and that this table does not name is a blocker, and a name here that no
    repository in the fleet answers to is a stale line that hides the next one. The population is
    overlay FILES, not extracted installations — a repository whose overlays this reader stopped
    understanding would otherwise vanish from the table's reach exactly when that mattered."""
    path = Path(root) / ".github" / "acr-retention" / ROSTER_PATH
    if not path.is_file():
        return {}, []          # the instance roster reader already reds on a missing file
    try:
        document = read_roster_document(path)
    except (OSError, ValueError):
        return {}, []          # …and on an unreadable one
    repositories = document.get("repositories")
    if repositories is None:
        return {}, [f"{ROSTER_PATH}: no `repositories` table. Every repository whose overlays "
                    "declare an installation has to be named there, because installation identity "
                    "is qualified by the repository that declares it — with no table, a new "
                    "deployments repository enters the fleet with nobody having read a line "
                    "about it."]
    if not isinstance(repositories, dict):
        return {}, [f"{ROSTER_PATH}: `repositories` is not an object."]
    table: dict[str, str] = {}
    problems: list[str] = []
    for repo, entry in repositories.items():
        if not isinstance(entry, dict):
            problems.append(f"{ROSTER_PATH}: `repositories.{repo}` is not an object.")
            continue
        if repo.count("/") != 1:
            problems.append(f"{ROSTER_PATH}: `repositories.{repo}` is not an `owner/name`, so it "
                            "is compared against nothing the fleet scan produces.")
            continue
        reason = str(entry.get("reason", "")).strip()
        if not reason:
            problems.append(
                f"{ROSTER_PATH}: `repositories.{repo}` has no `reason`. Naming a repository whose "
                "overlays configure live installations, without saying what it is, is the hand "
                "list this file exists to replace.")
            continue
        table[repo] = reason
    return table, problems


def scan_is_complete(discover: bool, root: str | None) -> bool:
    """Does THIS invocation enumerate the whole fleet? Only `--discover`, and only without `--root`.

    🚨 A PURE FUNCTION BECAUSE `main()` IS NOT FALSIFIABLE (#4400 review). `--root` wins over
    `--discover` in the branch that builds the repository list, so the two together are a
    ONE-repository local scan wearing a discovery flag — and reading completeness off the flag alone
    would let such a run assert that every declared repository it never looked at is gone. The
    decision is the invocation MODE, never whether an input happens to be present, and it lives here
    so `--self-test` can drive all four combinations."""
    return bool(discover) and not root


def check_repository_roster(axis2: list[OverlayScan], declared: dict[str, str],
                            complete: bool = True) -> list[str]:
    """Hold the `repositories` table to the repositories the fleet scan actually found, both ways.

    A repository whose tree could not be READ is not compared here, and ONLY here: `build_plan` has
    already made it a blocker, so it is never a silent pass — believing an absence measured through
    an unreadable tree is the trap this whole script is made of. 🚨 It is still counted as REACHED,
    though: leaving it out would make a correctly declared repository produce the stale-line blocker
    below as well, and *"no repository the fleet scan reached carries an overlay under that name"* is
    a false sentence about a repository the scan reached and could not read (#4396 review).

    🚨 `complete` IS THE DENOMINATOR, AND THE TWO DIRECTIONS DO NOT SHARE IT. "This repository is
    not declared" is sound over any scan — a repository that IS in front of you and unnamed is
    unnamed. "This declaration names nobody" is only sound over the WHOLE fleet, and `--repos` and
    `--root` deliberately scan part of it, so asserting it there would red every partial run on a
    record that is right. It is the invocation MODE that decides — `--discover` — never whether
    some input happens to be present, and a partial run PRINTS that it did not make the second
    assertion, because "not checked" and "checked and clean" are the confusion this file is made
    of."""
    problems: list[str] = []
    seen: set[str] = set()
    for scan in axis2:
        if scan.unreadable:
            seen.add(scan.gh_repo)
            continue           # already a blocker; an unread tree proves no absence
        if not scan.files:
            continue           # a repository with no deployment overlay at all
        seen.add(scan.gh_repo)
        if scan.gh_repo in declared:
            continue
        ids = sorted({ident for ident, _host, _where in scan.instances})
        problems.append(
            f"`{scan.gh_repo}` carries {scan.files} deployment overlay file(s)"
            + (f" declaring installation(s) {', '.join(f'`{i}`' for i in ids)}" if ids
               else " and declares no installation")
            + f", and `.github/acr-retention/{ROSTER_PATH}`'s `repositories` table does not name "
            "it. Installation identity is qualified by the repository that declares it, so a "
            "repository nobody has declared brings its installations into this run unread — which "
            "is how `Systemorph/Umbrella.Memex` reached the fleet on 2026-09-14 and took this "
            "lane down the same night. Add it, with what it is.")
    if complete:
        for repo in sorted(set(declared) - seen):
            problems.append(
                f"`.github/acr-retention/{ROSTER_PATH}` declares repository `{repo}` and no "
                "repository the fleet scan reached carries a deployment overlay under that name. A "
                "declaration for a repository that is gone accounts for nothing and hides the next "
                "one — delete the line.")
    return problems


_GATE: dict = {}   # gate-oidc.py loaded once, and the header per audience it minted (this process only)


def _gate_headers(url: str) -> dict:
    """The job's GitHub OIDC token for the incoming gate, or {}. `gate-oidc.py` (beside this script) mints only for a
    URL under one of the gate's proxy bases (`hooks.meshweaver.cloud/<target>`), and its `gate_headers` returns
    `(headers, why)`. The header is the gate's OWN, `X-Gate-Authorization`, which the gate reads and never
    forwards (MeshWeaver.Deploy deploy/incoming-gate/app/gate.py STRIP_REQUEST, Deploy#491). Loaded and minted
    ONCE per audience for the run; a failure is said once, never silent."""
    try:
        mod = _GATE.get("mod")
        if mod is None:
            spec = importlib.util.spec_from_file_location("gate_oidc", Path(__file__).with_name("gate-oidc.py"))
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            _GATE["mod"] = mod
        audience = mod.audience_for(url)
        if audience is None:
            return {}
        cached = _GATE.get(audience)
        if cached is None or time.monotonic() - cached[0] > 120:   # a GitHub OIDC token lives ~5 min
            headers, why = mod.gate_headers(url)
            if why and cached is None:
                print(f"::warning::no gate token for {audience}: {why} — the /api/version probe goes bare")
            cached = _GATE[audience] = (time.monotonic(), headers)
        return dict(cached[1])
    except Exception as exc:  # noqa: BLE001 — best effort, but said
        if "failed" not in _GATE:
            _GATE["failed"] = True
            print(f"::warning::the incoming gate's token could not be prepared ({type(exc).__name__}: {exc}) — the /api/version probe goes bare")
        return {}


def is_transient_probe_failure(exc: Exception) -> bool:
    """Did this read of `/api/version` end WITHOUT a verdict, so that asking again can change it?

    A timeout, a reset connection, a status in `REGISTRY_TRANSIENT_STATUSES` (429, 500, 502,
    503, 504) and a resolver that failed to answer are not verdicts. A
    name that does not exist is one (the zone answered), and so are any other HTTP status and a body
    that is not JSON."""
    if isinstance(exc, urllib.error.HTTPError):
        return exc.code in REGISTRY_TRANSIENT_STATUSES
    cause = exc.reason if isinstance(exc, urllib.error.URLError) else exc
    if isinstance(cause, socket.gaierror):
        return cause.errno == socket.EAI_AGAIN
    return isinstance(cause, OSError)


def probe_running_commit(host: str) -> tuple[str | None, str | None, str]:
    """(commit, version, error) from the installation's own `/api/version`.

    Unauthenticated by design (`MapVersionEndpoint` … `.AllowAnonymous()`), and deliberately the
    instance's own answer rather than the cluster's or the record's: the overlay is what an
    instance SHOULD run and this is what it DOES. A non-answer is an error, never a zero."""
    url = f"{reach_base(host)}{VERSION_ROUTE}"
    for attempt in range(1, INSTANCE_PROBE_ATTEMPTS + 1):
        # The headers are asked for per attempt: the gate's token is short-lived.
        request = urllib.request.Request(url, headers={"User-Agent": "lock-pinned-digests",
                                                       **_gate_headers(url)})
        try:
            with urllib.request.urlopen(request, timeout=INSTANCE_PROBE_TIMEOUT) as response:
                if response.status != 200:
                    return None, None, f"{url} answered HTTP {response.status}"
                payload = json.loads(response.read().decode("utf-8", "replace"))
            break
        except Exception as exc:                              # noqa: BLE001 — every failure is one
            error = f"{url} could not be read: {type(exc).__name__}: {exc}"
            if not is_transient_probe_failure(exc):
                return None, None, error
        if attempt == INSTANCE_PROBE_ATTEMPTS:
            return None, None, f"{error} ({attempt} attempts)"
        time.sleep(INSTANCE_PROBE_PAUSE * attempt)
    if not isinstance(payload, dict):
        return None, None, (f"{url} answered JSON that is not an object ({type(payload).__name__}). "
                            "The route is the contract this axis reads; a changed shape is a refusal.")
    commit = str(payload.get("commit", "")).strip()
    version = str(payload.get("version", "")).strip() or None
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        return None, version, (f"{url} answered without a usable `commit` ({commit!r}). The route "
                               "is the contract this axis reads; a changed shape is a refusal.")
    return commit, version, ""


def running_tag_patterns(commit: str) -> list[re.Pattern[str]]:
    """Every tag shape `main-cd.yml` puts on an image set built from one core commit.

    🚨 THE BARE SHORT SHA IS A MOVING TAG AND CANNOT IDENTIFY A BUILD. Measured 2026-09-12: core
    `4c99ec26` produced TWO image sets ninety minutes apart — `3.0.0-ci.8399` / `4c99ec2-p38ebf08`
    and `3.0.0-ci.8401` / `4c99ec2` — because the plugins half moved underneath it, and the bare
    `4c99ec2` tag followed the newer one. `/api/version` answers the CORE commit and nothing finer,
    so which of the two an instance runs cannot be decided from outside it. This axis therefore
    protects the CLOSURE of that commit rather than guessing a member of it: locking a superset is
    safe (a lock destroys nothing), guessing is not."""
    short = re.escape(commit[:7])
    return [re.compile(rf"^{short}$"),
            re.compile(rf"^{short}-p[0-9a-f]{{7,}}$"),
            re.compile(rf"^staging-{short}-[0-9]+$")]


def build_instances(axis2: list[OverlayScan], roster: dict[str, tuple[str, str, str]],
                    probe=probe_running_commit) -> tuple[list[Instance], list[str]]:
    """The expected installations, each asked what it is running. Discovery first, roster second.

    🚨 IDENTITY IS `gh_repo:id` (#3438, 2026-09-15). A `Hosting__Deployment` is unique inside ONE
    deployments repository and inside nothing larger, so two repositories may each declare a
    `memex` — `Systemorph/Memex`'s is memex.systemorph.com and `Systemorph/Umbrella.Memex`'s is
    globex.example.com, and both are correct. The duplicate blocker still fires, and fires
    for what it was always about: the SAME repository declaring one id in two overlays, where the
    ingress host really is ambiguous."""
    instances: dict[str, Instance] = {}
    blockers: list[str] = []
    for scan in axis2:
        for ident, host, where in scan.instances:
            source = f"{scan.gh_repo} {where}"
            key = f"{scan.gh_repo}:{ident}"
            existing = instances.get(key)
            if existing is not None:
                blockers.append(
                    f"installation `{ident}` is declared by two overlays of the SAME repository "
                    f"({existing.source} and {source}), so which host answers for it is "
                    "ambiguous. Identity is qualified by the declaring repository, so two "
                    "deployments repositories may each declare an installation of this name — "
                    "within one repository they are the same installation.")
                continue
            instances[key] = Instance(id=ident, gh_repo=scan.gh_repo, host=host, source=source,
                                      foreign_registries=sorted({
                                          foreign_host for foreign_host, _, _, foreign_where
                                          in scan.foreign if foreign_where == where}),
                                      foreign_references=sorted({
                                          (foreign_host, foreign_repo)
                                          for foreign_host, foreign_repo, _, foreign_where
                                          in scan.foreign if foreign_where == where}))

    # 🚨 WHAT A HUMAN READS CAN NEVER NAME TWO INSTALLATIONS THE SAME WAY. The bare id while it is
    # unique across the fleet — so every existing report line and error is unchanged — and the
    # qualified key the moment it is not.
    by_id: dict[str, list[Instance]] = {}
    for instance in instances.values():
        by_id.setdefault(instance.id, []).append(instance)
    for instance in instances.values():
        instance.label = instance.id if len(by_id[instance.id]) == 1 else instance.key

    # The roster, resolved against that identity. An entry naming a `repo` matches that
    # repository's installation and no other; an unqualified one is resolvable only while exactly
    # one repository declares the id, because otherwise a single line would exempt an installation
    # nobody wrote it about.
    applied_by: dict[str, str] = {}
    for entry_key in sorted(roster):
        state, reason, repo = roster[entry_key]
        if repo:
            targets = [instances[entry_key]] if entry_key in instances else []
        else:
            targets = by_id.get(entry_key, [])
            if len(targets) > 1:
                blockers.append(
                    f"{ROSTER_PATH} declares `{entry_key}` ({state}) with no `repo`, and "
                    f"{len(targets)} repositories declare an installation of that name "
                    f"({', '.join(sorted(t.gh_repo for t in targets))}). One line cannot state "
                    "which of them is not live, and applying it to both would exempt an "
                    "installation nobody wrote it about. Name the `repo`.")
                continue
        if not targets:
            blockers.append(
                f"{ROSTER_PATH} declares `{entry_key}` ({state}) and no overlay in the fleet "
                "names it. A roster entry for an installation that no longer exists exempts "
                "nothing and hides the next one — delete the line.")
            continue
        for target in targets:
            # 🚨 THE ALIAS PAIR, WHICH THE READER CANNOT SEE (#4396 review). `{"id": "memex"}` and
            # `{"id": "memex", "repo": "Systemorph/Memex"}` are two DIFFERENT keys, so the roster's
            # own declared-twice check passes them both — and where that id is unique they resolve
            # to the SAME installation, which is then assigned twice in key order. A contradictory
            # `not-installed` line would win or lose by repository-name casing, and winning would
            # skip a live installation's probe AND its running-set protection. Whether two entries
            # alias each other is knowable only here, where the fleet's ids are known.
            if applied_by.get(target.key):
                blockers.append(
                    f"{ROSTER_PATH} declares `{applied_by[target.key]}` AND `{entry_key}`, and "
                    f"both resolve to the same installation (`{target.label}`). Which state is in "
                    "force would be decided by the order of the keys, so neither is — and the "
                    "loser is invisible. Keep one line.")
                continue
            applied_by[target.key] = entry_key
            target.state, target.reason = state, reason

    for instance in instances.values():
        if instance.state != "live":
            # 🚨 A NON-LIVE DECLARATION IS RE-MEASURED, NEVER TRUSTED (#3848). The file's own
            # header says forgetting an entry is "always the stricter mistake, never the looser
            # one" — true of an ABSENT line, and it says nothing about a line that has gone WRONG.
            # A stale exemption is the looser mistake, and it is silent by construction: the
            # installation is skipped, so nothing ever contradicts it. Measured 2026-09-21 — the
            # `fabrikam` entry read "never installed — fabrikam.example.com has no DNS record
            # (measured 2026-09-12)" and ended "Delete this entry the day it is provisioned";
            # fabrikam was provisioned 2026-09-16 and had been answering for five days, outside this
            # lane's protected set AND outside the combo-verification roster derived from the same
            # file, with nothing anywhere saying so.
            #
            # So the exemption is held to the ONE question that can falsify it — does a portal
            # answer there? — using the probe seam this function already takes. It costs one HTTPS
            # call per exempted installation THAT NAMES A HOST, which in the committed fleet is
            # ZERO: after `fabrikam`'s line goes the only exemption left is `globex`, whose overlay
            # still reads `host: "TODO"` and yields no host at all, so it is skipped here and left
            # to the roster's own stale-entry check. The reading is the COMMIT, not
            # the absence of an error: `derive-combo-instances.py` passes a probe that answers
            # nothing (`_no_probe`), so the combo lane stays free of a call to every portal in the
            # fleet and this arm is inert there by construction — one lane does the network.
            if instance.host:
                answered, _version, _error = probe(instance.host)
                if answered:
                    blockers.append(
                        f"{ROSTER_PATH} declares `{instance.label}` {instance.state}, but "
                        f"https://{instance.host}{VERSION_ROUTE} ANSWERS — it is running core "
                        f"{answered[:7]}. A non-live line states that nothing is expected to "
                        "answer there, and while it stands this installation is missing from "
                        "every denominator derived from this file: its running images are "
                        "protected by nothing here, and a roster derived from it covers it "
                        "nowhere. That is an omission in the one direction a hand-maintained "
                        "file may not fail in. Delete the line — the installation is live.")
            continue
        if not instance.host:
            instance.error = ("its overlay declares the installation but no ingress host, so it "
                              "cannot be asked what it is running.")
            continue
        instance.commit, instance.version, instance.error = probe(instance.host)
    return list(instances.values()), blockers


def classify_foreign_registries(plan: Plan, dispositions: dict[str, tuple[str, str]],
                                publications: dict[str, set[str]] | None = None) -> None:
    """Hold EVERY registry the fleet's overlays name to the declaration table, before anything
    decides an installation is covered.

    🚨 THIS RUNS OVER EVERY LIVE INSTALLATION, NOT ONLY THE ONES WITH NOTHING IN THIS ACR. An
    installation that pins here AND somewhere else is the case a per-instance scope field cannot
    see: its ACR half gets locked, the run reports success, and the other half — which is also what
    it is RUNNING — is protected by nothing and named by nobody. Half covered reported as covered
    is precisely the shape this whole mechanism exists to refuse."""
    for instance in sorted(plan.instances, key=lambda i: (i.id, i.gh_repo)):
        if instance.state != "live" or not instance.foreign_registries:
            continue
        undeclared = [host for host in instance.foreign_registries if host not in dispositions]
        if undeclared:
            # Recorded on the instance so every message downstream can tell "the record classifies
            # this host as somebody else's" from "the record has never heard of it". They are the
            # same empty `unlockable_registries` and they are not the same fact.
            instance.undeclared_registries = undeclared
            plan.blockers.append(
                f"AXIS 3 — installation `{instance.label}` pins images in "
                f"{', '.join(undeclared)}, which `.github/acr-retention/{ROSTER_PATH}` does not "
                "account for. An unknown registry is not a registry with nothing in it: declare it "
                "in the `registries` table as `fleet-unlockable` (it serves our images and this "
                "lane cannot lock them — say what retains it, or that nothing does) or "
                "`third-party` (the images are somebody else's and were never ours to protect).")
            continue
        instance.unlockable_registries = [
            host for host in instance.foreign_registries
            if dispositions[host][0] == "fleet-unlockable"]
        # 🚨 THE ARM THAT MAKES `publishes` LOAD-BEARING RATHER THAN PROSE (#4323). A host may be
        # declared `third-party` about what the fleet PULLS and still hold repositories the fleet
        # PUBLISHES — `ghcr.io` is exactly that. An overlay pinning one of THOSE is not a
        # third-party pin: it is an installation running OUR images from a store nothing of ours
        # retains and this lane cannot lock, and the `third-party` disposition would wave it
        # through in the one branch (pins here AND there) that prints success.
        #
        # It fires on nobody today — measured 2026-09-15, no overlay in the fleet names a
        # `ghcr.io/systemorph/*` image — which is precisely the claim `publishes.runFrom` makes and
        # therefore precisely the claim that has to red when it stops being true.
        published = publications or {}
        pinned = sorted({f"{host}/{repo}" for host, repo in instance.foreign_references
                         if repo in published.get(host, set())})
        if pinned:
            plan.blockers.append(
                f"AXIS 3 — installation `{instance.label}` pins {', '.join(pinned)}, which "
                f"`.github/acr-retention/{ROSTER_PATH}` declares this fleet PUBLISHES rather than "
                "retains. Those are OUR images in a store this lane cannot lock and nothing of "
                "ours keeps — its operator's retention is the whole of their protection — so an "
                "installation RUNNING from them is running an unprotected set that this run would "
                "otherwise report as covered. Point the overlay at a registry the fleet retains "
                "(`cr.meshweaver.cloud`, or this ACR), or move the repository out of `publishes` "
                "and declare what protects it. Doc/Architecture/FleetRegistryRetention.")


def running_repositories_of(axis2: list[OverlayScan],
                            instances: list[Instance]) -> dict[str, list[str]]:
    """The repositories, in the registry this run locks, where each installation's RUNNING set may live.

    🚨 TWO FILES DESCRIBE ONE INSTALLATION, AND THE PORTAL'S OWN REPOSITORY IS IN THE SECOND ONE
    (MeshWeaver#3438, measured 2026-10-09). The overlay that names the installation
    (`Hosting__Deployment`) pins the side images — `memex-portal-next`, the gates — while the portal
    itself comes from the installation's `Hosting/Deployment` RECORD (`…/Deployments/<id>.json`,
    `imageRepository`). Keyed on the overlay's path alone, the record's repository never joined
    the set, and once the fleet stopped pinning records (policy: never pin an image tag in a
    deployment record — `pinnedImageTag` is empty, so the record reports its repository as
    FLOATING) AXIS 3 looked for `memex`'s and `memex-cloud`'s running core commit in
    `memex-portal-next` only. Every nightly run from 2026-10-03 on was red with *"NO manifest in
    memex-portal-next … carries a tag for it"* — about two portals running `memex-portal-ai`, and
    the red is `pause.reEnableWhen`, so the purge could not be re-enabled on a false reading.

    So the set is the union of what the overlay pins and what the installation's own record names,
    pinned OR floating: a floating repository is still where the running manifest lives, and this
    axis matches by the running COMMIT's tags, never by the pinned tag. Widening the set only adds
    candidates — a lock destroys nothing — and a repository that holds no tag for the commit adds
    nothing. Pure."""
    def record_of(instance: Instance, where: str) -> bool:
        return (is_deployment_record_path(where)
                and where.split("/")[-1] == f"{instance.id}.json")

    # 🚨 FROM THE RECORD, ONLY ITS PORTAL REPOSITORY (MeshWeaver#3438 / Memex#219, measured
    # 2026-10-10). The first cut of the record join took EVERY in-registry repository the record's
    # text mentions — and a record also pins its side images, `operator.image` above all
    # (`hosting-operator:<sha>`, built from its OWN commit, never the portal's). For an installation
    # whose portal lives in a fleet-unlockable registry (`client-b` → cr.meshweaver.cloud, and the
    # client estate's control/test pair) that put `hosting-operator` into its running set, and the
    # HALF COVERED blocker below then fired on all three — the first push run carrying the join
    # (38013647613) was red on exactly those three and nothing else, so the purge's reEnableWhen
    # stayed red on a false reading. The side images are still protected: AXIS 2 locks them by the
    # tag the record pins. What AXIS 3 needs from the record is where the PORTAL's running set
    # lives, which is `imageRepository` and nothing else.
    #
    # 🚨 AND THE OVERLAY HAS AN OPERATOR PIN OF ITS OWN (Memex#219, measured 2026-10-10 on push run
    # 38054665690 — the first one carrying the record fix above, and still red). The record was
    # only one of the two files: an overlay configures the operator under `hostingOperator.image`,
    # and the overlay half of this join took every in-registry image the overlay's text mentions.
    # Two installations whose portal lives in a fleet-unlockable registry pin their operator here
    # in the OVERLAY (one floating on `main`, one on a fixed tag), so `hosting-operator` was still
    # their whole "running set" and HALF COVERED still fired on both. Same rule, other file: a
    # repository the overlay pins ONLY under `hostingOperator:` is left out. AXIS 2 keeps locking
    # it by its pinned tag.
    result: dict[str, list[str]] = {}
    for instance in instances:
        repos: set[str] = set()
        for scan in axis2:
            operators = set(scan.overlay_operators)
            for repo, _tag, where in list(scan.pins) + list(scan.floating):
                if f"{scan.gh_repo} {where}" == instance.source and (repo, where) not in operators:
                    repos.add(repo)
            if scan.gh_repo == instance.gh_repo:
                for repo, where in scan.record_portals:
                    if record_of(instance, where):
                        repos.add(repo)
        result[instance.key] = sorted(repos)
    return result


def resolve_running_sets(plan: Plan, inventory: dict[str, list[Manifest]],
                         repositories_of: dict[str, list[str]]) -> None:
    """Protect the closure of every image set each live installation is running.

    The manifests come from the inventory already read — this axis costs no extra registry call."""
    for instance in sorted(plan.instances, key=lambda i: (i.id, i.gh_repo)):
        if instance.state != "live":
            continue
        if instance.error or not instance.commit:
            plan.blockers.append(
                f"AXIS 3 — installation `{instance.label}` could not be accounted for: "
                f"{instance.error or 'it answered no commit'}. An installation that did not answer "
                "is NOT an installation running nothing: whatever it is serving is unprotected and "
                "unnameable. Either it answers, or it is declared in "
                f"`.github/acr-retention/{ROSTER_PATH}` with a reason.")
            continue
        patterns = running_tag_patterns(instance.commit)
        repositories = repositories_of.get(instance.key, [])
        # 🚨 HALF COVERED IS NOT COVERED. An installation whose overlay pins BOTH here and in a
        # fleet-unlockable registry has part of its running set protected and part of it not, and
        # locking the half that is here while reporting success is how a partially-protected
        # installation reads as a protected one. The declaration accounts for the registry; it does
        # not make the unprotected half disappear. Nothing in the fleet is in this state today
        # (measured 2026-09-13), so it costs nothing now and fires exactly when the migration
        # reaches an installation that still pins here.
        if repositories and instance.unlockable_registries:
            plan.blockers.append(
                f"AXIS 3 — installation `{instance.label}` pins {len(repositories)} "
                f"repository(ies) in the registry this run locks ({', '.join(repositories)}) "
                f"AND images in "
                f"{', '.join(instance.unlockable_registries)}, which it cannot. Half its running "
                "set would be protected and half would not, and the run would report success. "
                "Finish the move, or move it back.")
            continue
        if not repositories:
            # 🚨 "PINS NO IMAGE AT ALL" WAS FALSE ON 2026-09-13 AND THAT IS WHY THIS BRANCH SPLIT.
            # `build` — the fleet's build server, live since that week — pins
            # `cr.meshweaver.cloud/memex-portal-ai:3.0.0-ci.8411` and its migration twin, in the
            # fleet's OWN registry. The ACR-scoped extractor saw zero and the run said the overlay
            # pinned nothing, which reads as a broken matcher and sent the reader to the wrong
            # place. The images are real; they are simply not in the registry this lane locks.
            if instance.foreign_registries:
                # A fleet-unlockable host is why there is nothing here to protect ⇒ out of scope.
                if instance.unlockable_registries:
                    instance.out_of_scope = True
                    continue
                # 🚨 UNDECLARED IS NOT `third-party`, AND SAYING SO WAS A FALSE SENTENCE FOR SIX
                # DAYS. `classify_foreign_registries` has already BLOCKED this run over the
                # undeclared host — so the run's verdict was right — but it `continue`s before
                # assigning `unlockable_registries`, and this branch then read that empty list as
                # "every foreign host is declared, and none of them fleet-unlockable". The comment
                # here used to assert exactly that. Measured on the 2026-09-17→21 schedules: the
                # lane printed *"pins images ONLY in clientacr2.azurecr.io, every one
                # of them declared `third-party`"* about a host `instances.json` did not mention at
                # all — an instrument stating a classification that does not exist, one line below
                # the blocker saying the record does not account for it. A reader who believes the
                # second line looks for the entry to change; a reader who believes THIS one
                # concludes somebody already decided the images are not ours. Same red, opposite
                # conclusions. So the sentence is derived from what the record actually says, and
                # the undeclared case gets its own — still a blocker, because a running set no
                # declaration classifies is a running set nothing accounts for.
                if instance.undeclared_registries:
                    plan.blockers.append(
                        f"AXIS 3 — installation `{instance.label}` runs core "
                        f"{instance.commit[:7]} and its overlay ({instance.source}) pins images "
                        f"ONLY in {', '.join(instance.foreign_registries)}, of which "
                        f"{', '.join(instance.undeclared_registries)} is/are not declared in "
                        f"`.github/acr-retention/{ROSTER_PATH}` at all — so this run cannot say "
                        "whether ANY registry accounts for what it is running. That is the "
                        "blocker above, restated where the consequence lands: declare the host, "
                        "and this line will say which of the two cases it is.")
                    continue
                plan.blockers.append(
                    f"AXIS 3 — installation `{instance.label}` runs core {instance.commit[:7]} and "
                    f"its overlay ({instance.source}) pins images ONLY in "
                    f"{', '.join(instance.foreign_registries)}, every one of them declared "
                    "`third-party` — so nothing it runs is accounted for by any registry that "
                    "holds our images. Either its portal images are missing from the overlay, or "
                    "one of those hosts is really `fleet-unlockable`.")
                continue
            plan.blockers.append(
                f"AXIS 3 — installation `{instance.label}` runs core {instance.commit[:7]} and its "
                f"overlay ({instance.source}) pins no image at all, in ANY registry, so there is "
                "no repository in which to protect what it runs.")
            continue
        for acr_repo in repositories:
            manifests = inventory.get(acr_repo)
            if manifests is None:
                continue          # already a blocker from the inventory read
            for manifest in manifests:
                matched = [tag for tag in manifest.tags
                           if any(pattern.match(tag) for pattern in patterns)]
                if not matched:
                    continue
                instance.manifests.append(f"{acr_repo}@{manifest.digest[:19]}…")
                entry = next((w for w in plan.wanted
                              if w.acr_repo == acr_repo and w.digest == manifest.digest), None)
                if entry is None:
                    entry = Wanted(acr_repo=acr_repo, digest=manifest.digest)
                    plan.wanted.append(entry)
                entry.sources.append(
                    f"installation `{instance.label}` is RUNNING core {instance.commit[:7]} "
                    f"(tag {', '.join(sorted(matched))})")
                # 🚨 EVERY TAG ON A RUNNING MANIFEST IS A REFERENCE THAT MAY BE THE ONE ITS POD
                # SPEC NAMES, and from outside the cluster there is no way to tell which. The
                # helm value pins `memex-portal-ai:3.0.0-ci.N`; `/api/version` answers the core
                # commit; the short-sha tags are what this axis matched on. When the instance is
                # AHEAD of its committed pin, that `3.0.0-ci.N` tag is in NO committed file, so
                # axis 2 never sees it — and a purge that deletes it breaks the next restart while
                # the manifest sits locked. Protect the manifest's whole set of names.
                for tag in sorted(manifest.tags):
                    want_tag(plan, acr_repo, tag,
                             f"installation `{instance.label}` runs core {instance.commit[:7]}"
                             + ("" if tag in matched else " (a name of that same manifest)"))
        if not instance.manifests:
            plan.blockers.append(
                f"AXIS 3 — installation `{instance.label}` reports core {instance.commit[:7]} "
                f"and NO manifest in {', '.join(repositories)} carries a tag for it. Either the "
                f"image set "
                "it is running has already been purged — which is this issue happening again — or "
                "the tag scheme moved and this axis stopped matching. Neither is a pass.")


def want_tag(plan: Plan, acr_repo: str, tag: str, source: str) -> None:
    """Record that a TAG must keep resolving, merging sources for a tag wanted twice."""
    entry = next((t for t in plan.wanted_tags if t.acr_repo == acr_repo and t.tag == tag), None)
    if entry is None:
        entry = WantedTag(acr_repo=acr_repo, tag=tag)
        plan.wanted_tags.append(entry)
    if source not in entry.sources:
        entry.sources.append(source)


def classify_tags(plan: Plan, registry: Registry) -> None:
    """Split the wanted tags into already-protected and to-lock, reading each tag's OWN attribute."""
    names = sorted({t.acr_repo for t in plan.wanted_tags})
    for acr_repo, (detail, error) in zip(names, pmap(registry.tags, names,
                                                      label="tag listings")):
        if detail is None:
            plan.blockers.append(
                f"could not read the TAGS of `{acr_repo}` — {error}. Their lock state is the "
                "attribute the purge reads when it deletes a tag, so this run cannot say whether "
                "any reference in that repository is protected.")
            continue
        state = {tag.name: tag.delete_enabled for tag in detail}
        for entry in (t for t in plan.wanted_tags if t.acr_repo == acr_repo):
            if entry.tag not in state:
                entry.problem = (
                    f"{acr_repo}:{entry.tag} is not in the registry's tag list, so the reference "
                    "that is pinned does not resolve.")
                plan.blockers.append(f"{', '.join(entry.sources[:3])}: {entry.problem}")
                continue
            if state[entry.tag] is False:
                plan.tags_already_protected.append(entry)
            else:
                plan.tags_to_lock.append(entry)


OFFICIAL_RELEASE_REPOSITORIES = frozenset({"memex-migration", "mw-plugin-test", "memex-portal-ai",
                                          "mw-core-tests"})


INDEX_MEDIA_TYPES = frozenset({
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
})


def expand_platform_closure(plan: Plan, registry: Registry,
                            inventory: dict[str, list[Manifest]],
                            inventory_errors: dict[str, str]) -> None:
    """🚨 LOCKING AN INDEX DOES NOT PROTECT ITS PLATFORM MANIFESTS — IT REMOVES THE PROTECTION THEY
    HAD. Read from `Azure/acr-cli`'s `GetUntaggedManifests`, in statement order:

        if _, ok := ignoreList.Load(*manifest.Digest); ok { continue }
        if !includeLocked && manifest.ChangeableAttributes != nil {
            if …DeleteEnabled != nil && !(*…DeleteEnabled) { continue }      // ← a LOCKED index exits HERE
            …
        }
        …
        if isProtectedByTags || isProtectedByAge {
            if *manifest.MediaType != v1.MediaTypeImageIndex && … { continue }
            group.SubmitErr(func() error { … addDependentManifestsToIgnoreList(…) })   // ← the walk
            continue
        }

    The lock `continue` comes BEFORE the walk that adds an index's children to the ignore list. So a
    locked index is never walked, its children are never ignore-listed, and each untagged child is
    then judged on its own: no tags, older than `--ago` ⇒ deleted. The locked index is left pointing
    at manifests that no longer exist, and the pull fails exactly as if the image had been deleted.

    And the perverse corollary, which is why this is not a nice-to-have: an index that is TAGGED and
    UNLOCKED reaches `isProtectedByTags`, IS walked, and its children ARE ignore-listed. Locking it
    short-circuits that. Protection applied to the index alone makes its children strictly LESS safe
    than leaving it unprotected.

    Measured 2026-09-12 on meshweaver.azurecr.io: `memex-portal-ai@sha256:0217fd11…` — the set
    `memex` is RUNNING — is locked, and its two children (`sha256:3296b0ba…` linux/amd64,
    `sha256:322de2ff…` linux/arm64) both read `deleteEnabled: true`. They survive today only
    because they still carry `staging-74d4c85-…-linux-x64` / `-linux-arm64` tags, which the SAME
    purge step deletes once they pass `--ago 7d`.

    A closure that could not be enumerated is a blocker, never an empty closure."""
    by_digest = {(m.acr_repo, m.digest): m for group in inventory.values() for m in group}
    pending = [entry for entry in plan.wanted if entry.digest and not entry.problem]
    seen: set[tuple[str, str]] = set()
    # 🚨 LEVEL BY LEVEL, so the indexes of one level are expanded on the pool together: ~108 of
    # them on 2026-10-10, one `az acr manifest show` each, which serially was most of the scan.
    # 2,824 on 2026-11-13, which cut the job at its cap even pooled — so each is now one registry
    # GET (`Registry.index_children`, #7991), not one `az` process.
    while pending:
        level: list[Wanted] = []
        for entry in pending:
            key = (entry.acr_repo, entry.digest or "")
            if key in seen:
                continue
            seen.add(key)
            manifest = by_digest.get(key)
            if manifest is None:
                continue      # absent, or an unreadable repository — already handled downstream
            if manifest.media_type not in INDEX_MEDIA_TYPES:
                continue
            level.append(entry)
        pending = []
        answers = pmap(lambda e: registry.index_children(e.acr_repo, e.digest or ""), level,
                       label="index expansions")
        for entry, (children, error) in zip(level, answers):
            _expand_one(plan, entry, children, error, pending)


def _expand_one(plan: Plan, entry: "Wanted", children: list[str] | None, error: str,
                pending: list["Wanted"]) -> None:
    """Record one index's answer: a blocker for an unreadable or empty one, else its children."""
    if children is None:
        plan.blockers.append(
            f"could not enumerate the platform manifests of {entry.acr_repo}@{entry.digest} — "
            f"{error}. A locked index does NOT protect its children (acr-cli skips a locked "
            "manifest BEFORE it walks the index), so a closure that could not be read is not an "
            "empty closure.")
        return
    if not children:
        plan.blockers.append(
            f"{entry.acr_repo}@{entry.digest} is an image index and lists NO platform "
            "manifests. An index with nothing under it is a malformed reference set, not a "
            "single-architecture image.")
        return
    for child in children:
        existing = next((w for w in plan.wanted
                         if w.acr_repo == entry.acr_repo and w.digest == child), None)
        if existing is None:
            existing = Wanted(acr_repo=entry.acr_repo, digest=child)
            plan.wanted.append(existing)
            plan.platform_manifests += 1
            pending.append(existing)
        existing.sources.append(
            f"platform manifest of {entry.acr_repo}@{(entry.digest or '')[:19]}…, which a "
            "LOCKED index does not protect")


def resolve_and_classify(plan: Plan, registry: Registry,
                         inventory: dict[str, list[Manifest]],
                         inventory_errors: dict[str, str]) -> None:
    """Turn axis-2 tags into digests, then split the union into already-protected / to-lock."""
    pairs = sorted(plan.axis2_pairs.items())
    resolved = pmap(lambda pair: registry.resolve_tag(*pair[0]), pairs, label="tag resolutions")
    for ((acr_repo, tag), wheres), (digest, detail) in zip(pairs, resolved):
        if digest is None:
            entry = Wanted(acr_repo=acr_repo, digest=None, sources=wheres, tag=tag)
            if detail.startswith("INDETERMINATE"):
                entry.problem = (f"could not determine whether {acr_repo}:{tag} exists — {detail}. "
                                 "Indeterminate is not a pass and it is not 'gone' either.")
            elif wheres and all(where in plan.not_installed_sources for where in wheres):
                # Every overlay naming this pin declares itself NOT INSTALLED: nothing consumes the
                # image before that install, so its absence is not a lost image (#7991). Said, not
                # silent — and never for a pin an installed overlay also names.
                plan.skipped_not_installed.append(
                    f"{acr_repo}:{tag} does not resolve in the registry — SKIPPED, not a blocker: "
                    + "; ".join(f"{where} declares itself NOT INSTALLED "
                                f"(\u201c{plan.not_installed_sources[where][:80]}\u201d)"
                                for where in wheres)
                    + ". Remove that header line when the overlay is installed and this pin is "
                    "checked again.")
                continue
            else:
                entry.problem = (
                    f"{acr_repo}:{tag} does not resolve in the registry, so there is nothing to "
                    "protect. This is Memex#141's shape: a committed overlay pin whose image is "
                    "gone is inert until the one deploy that reads it — a first install."
                )
            plan.wanted.append(entry)
            plan.blockers.append(f"{', '.join(wheres)}: {entry.problem}")
            continue
        merged = next((w for w in plan.wanted if w.acr_repo == acr_repo and w.digest == digest),
                      None)
        if merged is None:
            merged = Wanted(acr_repo=acr_repo, digest=digest, tag=tag)
            plan.wanted.append(merged)
        merged.sources.extend(f"{where} (tag {tag})" for where in wheres)
        # The manifest is the bytes; the TAG is the reference that is actually pinned, and the
        # purge deletes it on the tag's own attribute. Both or neither.
        for where in wheres:
            want_tag(plan, acr_repo, tag, where)

    # release.yml publishes clean major.minor.patch image tags. Support follows the
    # underlying .NET lifecycle, not whether a deployment currently pins the release.
    # Until an authoritative end-of-support mapping is available, absence of a pin
    # cannot authorize removing it. Preserve every clean release (including legacy v
    # prefixes) and keep it out of the optional unlock arm as well.
    for acr_repo, manifests in sorted(inventory.items()):
        if acr_repo not in OFFICIAL_RELEASE_REPOSITORIES:
            continue
        for manifest in manifests:
            release_tags = sorted(tag for tag in manifest.tags
                                  if re.fullmatch(r"v?[0-9]+\.[0-9]+\.[0-9]+", tag))
            if not release_tags:
                continue
            if not re.fullmatch(r"sha256:[0-9a-f]{64}", manifest.digest):
                plan.blockers.append(
                    f"official release {acr_repo}:{', '.join(release_tags)} has no valid "
                    "manifest digest, so its protection could not be established")
                continue
            entry = next((w for w in plan.wanted
                          if w.acr_repo == acr_repo and w.digest == manifest.digest), None)
            if entry is None:
                entry = Wanted(acr_repo=acr_repo, digest=manifest.digest)
                plan.wanted.append(entry)
            entry.sources.append(
                "official release tag(s) " + ", ".join(release_tags)
                + " — support has not been established as ended")
            for release_tag in release_tags:
                want_tag(plan, acr_repo, release_tag,
                         f"official release {acr_repo}:{release_tag}")

    # 🚨 THE CLOSURE, BEFORE ANYTHING IS CLASSIFIED. A protected index whose platform manifests are
    # not also protected is a reference set with a hole in it that opens a week later.
    expand_platform_closure(plan, registry, inventory, inventory_errors)

    # Which of them are already protected?
    known: dict[tuple[str, str], Manifest] = {}
    for acr_repo, manifests in inventory.items():
        for manifest in manifests:
            known[(acr_repo, manifest.digest)] = manifest

    for acr_repo, error in sorted(inventory_errors.items()):
        if acr_repo == "*":
            plan.blockers.append(
                f"could not enumerate the registry's repositories — {error}. NOTHING was checked "
                "and nothing can be protected. This is not 'no manifest is locked': a gate that "
                "cannot reach its subject has not checked it."
            )
        else:
            plan.blockers.append(
                f"could not enumerate the manifests of `{acr_repo}` — {error}. Nothing in that "
                "repository could be checked or protected, so this run is partial."
            )

    for entry in plan.wanted:
        if entry.problem or entry.digest is None:
            continue
        manifest = known.get((entry.acr_repo, entry.digest))
        if manifest is None:
            # 🚨 ABSENCE FROM AN INVENTORY NOBODY COULD READ IS NOT ABSENCE. Without this, one
            # refused `az acr repository list` turns every pin in the fleet into "the manifest is
            # gone" — the catastrophe-that-is-not-happening this whole family of gates refuses to
            # report (check-pinned-digests.py's control probe, for the same reason).
            if "*" in inventory_errors or entry.acr_repo in inventory_errors:
                continue        # already a blocker, and its absence proves nothing
            entry.problem = (
                f"{entry.acr_repo}@{entry.digest} does not exist in the registry, so it CANNOT be "
                "protected. Every job that pulls it dies at `manifest unknown` before it runs "
                "anything (MeshWeaver#3438). Move the pin to a manifest that exists — as one set."
            )
            plan.blockers.append(f"{', '.join(entry.sources[:3])}: {entry.problem}")
            continue
        if manifest.delete_enabled is False:
            plan.already_protected.append(entry)
        else:
            plan.to_lock.append(entry)

    # Release candidates: locked, and pinned by nothing this run could see. REPORTED, not acted on
    # unless a person has turned the arm on AND the run is clean.
    pinned_keys = {(w.acr_repo, w.digest) for w in plan.wanted if w.digest and not w.problem}
    for acr_repo, manifests in sorted(inventory.items()):
        for manifest in manifests:
            if manifest.delete_enabled is False and (acr_repo, manifest.digest) not in pinned_keys:
                plan.release_candidates.append(manifest)


# ── Reporting ──────────────────────────────────────────────────────────────────────────────────


# GitHub refuses a step summary over 1 MiB and then uploads NONE of it (`$GITHUB_STEP_SUMMARY
# upload aborted, supports content up to a size of 1024k`, an `##[error]` on every run). The budget
# leaves headroom under that limit; the cut marker says where the rest went.
SUMMARY_LIMIT_BYTES = 1024 * 1024
SUMMARY_BUDGET_BYTES = 768 * 1024
SUMMARY_CUT_MARKER = ("\n**Step summary cut at the budget — GitHub uploads no summary over 1 MiB. "
                      "The job log carries every line.**\n")


def emit(text: str, summary: bool = True) -> None:
    """Print `text` to the job log, and append it to the step summary unless `summary` is False.

    The log is the complete record. The summary is held under SUMMARY_BUDGET_BYTES: a line that
    would cross it is not written, and the cut is marked once, so GitHub never refuses the whole
    summary for being over its limit."""
    print(text)
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if not path or not summary:
        return
    line = (public_text(text) + "\n").encode("utf-8")
    marker = SUMMARY_CUT_MARKER.encode("utf-8")
    with open(path, "a+b") as handle:
        handle.seek(0, os.SEEK_END)
        size = handle.tell()
        if size + len(line) <= SUMMARY_BUDGET_BYTES:
            handle.write(line)
            return
        handle.seek(max(0, size - len(marker)))
        if handle.read() == marker:
            return
        handle.seek(0, os.SEEK_END)
        handle.write(marker)


def report(plan: Plan, axis1, axis2: list[OverlayScan], registry_name: str,
           inventory: dict[str, list[Manifest]], apply: bool, release_enabled: bool,
           root: str = ".") -> None:
    def pins_a_digest(scan) -> bool:
        return any(site.kind == "digest" for site in scan.sites)

    # 🚨 `x not in list` on a DATACLASS compares by VALUE, and two repositories that both scanned
    # clean with zero pins are equal by value — so a membership test would classify one of them by
    # the other's identity. Ask the predicate, not the list.
    pinning1 = [s for s in axis1 if pins_a_digest(s)]
    silent1 = [s for s in axis1 if not s.unreadable and not pins_a_digest(s)]
    unreadable1 = [s for s in axis1 if s.unreadable]
    pinning2 = [s for s in axis2 if s.pins]
    silent2 = [s for s in axis2 if not s.unreadable and not s.pins]
    unreadable2 = [s for s in axis2 if s.unreadable]
    floating = [(s.gh_repo, repo, tag, where) for s in axis2 for repo, tag, where in s.floating]
    total_manifests = sum(len(v) for v in inventory.values())
    locked_now = sum(1 for v in inventory.values() for m in v if m.delete_enabled is False)

    emit("")
    emit(f"### Pinned-manifest protection — {registry_name}.azurecr.io")
    emit("")
    emit(f"    mode                                       "
         f"{'APPLY (locks will be written)' if apply else 'REPORT ONLY (no registry mutation)'}")
    emit("")
    emit("    AXIS 1 — digest pins in .github/workflows")
    emit(f"      repositories scanned                     {len(axis1)}")
    emit(f"      …declaring at least one digest pin       {len(pinning1)}"
         + (f"  ({', '.join(s.gh_repo for s in pinning1)})" if pinning1 else ""))
    emit(f"      …declaring NO digest pin                 {len(silent1)}")
    emit(f"      …whose workflows could not be read       {len(unreadable1)}")
    emit(f"      digest pin SITES found                   {getattr(plan, 'axis1_sites', 0)}")
    emit(f"      …UNCLASSIFIED (I5 — not checked)         {getattr(plan, 'axis1_unclassified', 0)}")
    emit("")
    emit("    AXIS 2 — image TAG pins in deployment overlays")
    emit(f"      repositories scanned                     {len(axis2)}")
    emit(f"      …carrying an overlay that pins           {len(pinning2)}"
         + (f"  ({', '.join(s.gh_repo for s in pinning2)})" if pinning2 else ""))
    emit(f"      …carrying none                           {len(silent2)}")
    emit(f"      …whose tree could not be read            {len(unreadable2)}")
    emit(f"      overlay files considered                 {sum(s.files for s in axis2)}")
    emit(f"      tag pin SITES found                      {getattr(plan, 'axis2_sites', 0)}")
    emit(f"      …FLOATING tags (no fixed manifest)       {len(floating)}")
    live = [i for i in plan.instances if i.state == "live"]
    answered = [i for i in live if i.commit and not i.error]
    declared = [i for i in plan.instances if i.state != "live"]
    emit("")
    emit("    AXIS 3 — what the installations are RUNNING (/api/version, live)")
    emit(f"      installations the overlays declare       {len(plan.instances)}")
    emit(f"      …expected to answer                      {len(live)}")
    emit(f"      …that ANSWERED                           {len(answered)}")
    emit(f"      …that did NOT                            {len(live) - len(answered)}"
         + ("   🚨 INVENTORY INCOMPLETE" if len(live) != len(answered) else ""))
    emit(f"      …declared not-live in instances.json     {len(declared)}"
         + (f"  ({', '.join(f'{i.label}: {i.state}' for i in declared)})" if declared else ""))
    # 🚨 ITS OWN LINE, ALWAYS PRINTED. An installation whose images this lane cannot reach is
    # neither protected nor a failure, and those two already have lines — so without a third it
    # would be counted among the answered and read as covered. It is live, it answered, and
    # NOTHING here protects what it runs; that has to be legible without opening the roster.
    out_of_scope = [i for i in plan.instances if i.out_of_scope]
    # 🚨 IT SAYS UNVERIFIED, NOT PROTECTED. The declaration states only that this lane cannot lock
    # those images; `instances.json` and Doc/Architecture/ArtifactRetentionInterlock both record
    # that what retains that registry is NOT established. A summary line claiming the other
    # registry protects them would make a green run read as covered and support re-enabling
    # cleanup on a premise nobody has checked — the false green this mechanism exists to refuse,
    # committed by its own report.
    emit(f"      …OUT OF THIS REGISTRY'S SCOPE (declared)  {len(out_of_scope)}"
         + (f"  ({', '.join(f'{i.label} → {i.unlockable_registries[0]}' for i in out_of_scope)}"
            + " — NOT locked here, and whether anything retains that registry is UNVERIFIED)"
            if out_of_scope else ""))
    for instance in sorted(plan.instances, key=lambda i: (i.id, i.gh_repo)):
        if instance.state != "live":
            emit(f"        {instance.label:<18} {instance.state} — {instance.reason}")
        elif instance.out_of_scope:
            emit(f"        {instance.label:<18} core "
                 f"{(instance.commit or '???????')[:7]} — images in "
                 f"{', '.join(instance.unlockable_registries)}; NOT locked by this run, and "
                 "protection there is UNVERIFIED")
        elif instance.commit and not instance.error:
            emit(f"        {instance.label:<18} core {instance.commit[:7]} "
                 f"({instance.version or 'no version'}) → {len(instance.manifests)} manifest(s) "
                 "in its closure")
        else:
            emit(f"        {instance.label:<18} 🚨 NOT ACCOUNTED FOR — {instance.error}")
    # 🚨 THE OTHER REGISTRY'S PROTECTED SET, PRINTED — the dry run, and the only artifact a
    # lock-less registry can have (#4230). `distribution` has no `deleteEnabled`, so nothing can be
    # written INTO that registry ahead of a deleter; the derivation itself is the whole of the
    # protection, and a derivation nobody can read is not one. This deletes nothing, locks nothing
    # and needs no credential it does not already hold — it says what a cleanup there would have to
    # KEEP. Doc/Architecture/FleetRegistryRetention.
    if plan.foreign_references:
        emit("")
        emit("    PROTECTED SET — registries this lane cannot lock (dry run; nothing is written)")
        by_host: dict[str, list[tuple[str, str, str]]] = {}
        for host, repo, tag, where in plan.foreign_references:
            by_host.setdefault(host, []).append((repo, tag, where))
        # Read off the same record the planner classified from, so the label the reader sees and the
        # verdict the run reached cannot disagree.
        dispositions, _ = read_registry_dispositions(root)
        # 🚨 THE DISPOSITION IS PRINTED BESIDE EACH HOST, AND THE SENTENCE DIFFERS (#4323). The
        # first live run of this section said "a cleanup must KEEP" over `ghcr.io` — a host declared
        # `third-party`, where this fleet runs no cleanup at all. A report that asserts the same
        # thing about a store we retain and a store somebody else retains is wrong about one of them
        # whichever way the declaration reads.
        #
        # 🚨 And LISTING is what caught the deeper one, so it is stated as the reason: the same run
        # showed two of ghcr.io's five references are `systemorph/*` — OUR images, on a host whose
        # declaration says "never published by this fleet", while release.yml mirrors three
        # repositories there on every official release (#4323). A count alone would have hidden it.
        publications = read_registry_publications(root)
        rules = read_registry_rules(root)
        for host in sorted(by_host):
            references = sorted(set(by_host[host]))
            disposition = dispositions.get(host, ("undeclared", ""))[0]
            # 🚨 A MIXED HOST GETS ITS REFERENCES SPLIT, NOT ONE SENTENCE OVER BOTH HALVES (#4323).
            # `ghcr.io` serves `systemorph/*` — ours, mirrored there by our own CD — beside
            # `distribution/*` and `oras-project/*`, which are not. Printing "declared NOT ours to
            # retain" over our own two chart-default references is the report asserting the very
            # thing that was false in the record, in the one artifact a reader checks it against.
            ours = sorted({(repo, tag, where) for repo, tag, where in references
                           if repo in publications.get(host, set())})
            if ours:
                emit(f"      {host} (declared {disposition}, and this fleet PUBLISHES here): "
                     f"{len(ours)} of {len(references)} committed reference(s) are OUR OWN "
                     "repositories — a MIRROR this fleet pushes and does not retain; the store's "
                     "operator keeps them, no cleanup of ours protects them, and no installation "
                     "may run from them (`publishes.runFrom`)")
                for repo, tag, where in ours:
                    emit(f"        {repo}:{tag}".ljust(52) + f" published by us — {where}")
                references = [reference for reference in references if reference not in ours]
                if not references:
                    continue
            rule, estate = rules.get(host, ("", ""))
            if disposition == "fleet-unlockable" and rule == "out-of-estate":
                # 🚨 NOT A KEEP SENTENCE FOR AN ESTATE THIS RECORD MEASURES NOTHING ABOUT (#4396
                # review). "A cleanup must KEEP" reads as a protected set this lane derived and
                # stands behind; for `out-of-estate` the record says the opposite in as many words,
                # and a report contradicting the declaration it is printed beside is how a reader
                # ends up acting on the wrong one.
                emit(f"      {host} (declared fleet-unlockable, retention `out-of-estate`): "
                     f"{len(references)} committed reference(s), listed and NOT a protected set. "
                     "This registry is in an estate outside this fleet's reach; this record "
                     "measures nothing about it and nothing here protects these. What is kept or "
                     f"deleted there is decided by: {estate or '🚨 <the record names no estate>'}")
            elif disposition == "fleet-unlockable":
                emit(f"      {host} (declared fleet-unlockable): {len(references)} committed "
                     "reference(s) a cleanup must KEEP")
            elif disposition == "third-party":
                emit(f"      {host} (declared third-party): {len(references)} committed "
                     "reference(s) — declared NOT ours to retain, so no cleanup of ours protects "
                     "them. Listed so the declaration can be checked against what is really pinned")
            else:
                # 🚨 THE FALLBACK IS NOT A KEEP SENTENCE (#4324 review), AND NOT A BLOCK SENTENCE EITHER
                # (#9193). It said "the run is BLOCKED" for every undeclared host, but only a LIVE
                # INSTALLATION on such a host blocks (`classify_foreign_registries`): a pin in a
                # repository that installs nothing puts no running set at risk. So the report says
                # what is true of every one of them — no verdict, nothing locked, nothing deleted —
                # and names a blocker only where this run raised one.
                blocked = sorted({instance.label for instance in plan.instances
                                  if host in instance.undeclared_registries})
                emit(f"      {host} (UNCLASSIFIED — {disposition}): {len(references)} committed "
                     "reference(s), and NO verdict about them. This host is not declared in "
                     f"`{ROSTER_PATH}`'s `registries` table, so nothing was locked and nothing was "
                     "deleted for these, and nothing here says whether anything retains them — "
                     "declare it before reading this list as anything"
                     + (f". Live installation(s) on it, reported as a blocker: {', '.join(blocked)}"
                        if blocked else ""))
            for repo, tag, where in references:
                # 🚨 The floating set, not the string `latest` (#4324 review). `extract_foreign_pins`
                # PRESERVES a moving tag, and `main`/`master`/`edge`/`stable`/`nightly` move exactly
                # as `latest` does — checking one spelling reports the other five as ordinary pins.
                # One set, shared with the ACR path, so the two cannot drift apart.
                moving = is_floating_tag(tag)
                emit(f"        {repo}:{tag}"
                     + ("   🚨 a MOVING tag — outside this model (#3438)" if moving else ""))
                emit(f"          pinned by {where}")
        # 🚨 ITS OWN INCOMPLETENESS, ON ITS OWN LINE. This is the COMMITTED axis only. The set an
        # installation is RUNNING is derivable the same way it is here (the mirror pushes the
        # identical manifest under the identical tag and proves it by read-back), and the PLUGIN
        # BUNDLE family — plugins/<source>/<package> — is not derivable at all today: nothing
        # enumerates what that registry holds as data, and nothing records a last-pulled signal.
        # A protected set complete for one artifact family and empty for the other, reported as one
        # number, is this whole mechanism's failure mode committed by its own report (#4066).
        emit("      🚨 COMMITTED PINS ONLY. The running set is derivable and not derived here; the")
        emit("         PLUGIN BUNDLE family (plugins/<source>/<package>) is NOT derivable today —")
        emit("         nothing enumerates what that registry HOLDS as data (#4066). So this is a")
        emit("         floor, never a complete protected set, and no cleanup may run against it.")

    emit("")
    emit("    UNION — fleet pins and official release manifests")
    emit(f"      distinct manifests wanted                {len(plan.wanted)}")
    emit(f"      …already protected (deleteEnabled false) {len(plan.already_protected)}")
    emit(f"      …TO LOCK                                 {len(plan.to_lock)}")
    emit(f"      …platform manifests of an index in it     {plan.platform_manifests}")
    emit(f"      …that could NOT be protected             "
         f"{len([w for w in plan.wanted if w.problem])}")
    emit("")
    emit("")
    emit("    TAG REFERENCES — the OTHER lock, and the one the purge reads to delete a tag")
    emit(f"      tag references depended on               {len(plan.wanted_tags)}")
    emit(f"      …already protected (deleteEnabled false) {len(plan.tags_already_protected)}")
    emit(f"      …TO LOCK                                 {len(plan.tags_to_lock)}")
    emit(f"      …that do NOT resolve                     "
         f"{len([t for t in plan.wanted_tags if t.problem])}")
    emit("")
    emit("    THE WINDOW THIS IS RACING — the enabled purge steps, as recorded")
    windows, window_problem = retention_windows(root)
    for line in windows:
        emit(f"      {line}")
    if window_problem:
        emit(f"      🚨 {window_problem} (the verdict on the record is the "
             "--check-retention-record step)")
    emit("")
    emit("    REGISTRY")
    emit(f"      manifests in the registry                {total_manifests}")
    emit(f"      …currently locked (deleteEnabled false)  {locked_now}")
    emit(f"      …locked and pinned by NOTHING            {len(plan.release_candidates)}")
    emit("")

    for scan in axis1:
        if scan.unreadable:
            emit(f"  A1 {scan.gh_repo}: UNREADABLE — {scan.unreadable}")
    for scan in axis2:
        if scan.unreadable:
            emit(f"  A2 {scan.gh_repo}: UNREADABLE — {scan.unreadable}")

    # The per-manifest listing goes to the job LOG only. At fleet scale it is most of the report —
    # 21,688 PROTECTED lines and 1.8 MiB on 2026-11-17 — and a summary over 1 MiB is not uploaded
    # at all (#7991). The summary keeps the counts above and every problem line below.
    emit(f"  per-manifest listing ({len(plan.already_protected)} protected, "
         f"{len(plan.to_lock)} to lock, {len(plan.release_candidates)} release candidate(s)): "
         "in the job log only.")
    for entry in sorted(plan.already_protected, key=lambda w: (w.acr_repo, w.digest or "")):
        emit(f"  PROTECTED  {entry.acr_repo}@{(entry.digest or '')[:26]}…", summary=False)
        for source in entry.sources:
            emit(f"               ← {source}", summary=False)
    for entry in sorted(plan.to_lock, key=lambda w: (w.acr_repo, w.digest or "")):
        emit(f"  {'LOCK      ' if apply else 'WOULD LOCK'} "
             f"{entry.acr_repo}@{(entry.digest or '')[:26]}…", summary=False)
        for source in entry.sources:
            emit(f"               ← {source}", summary=False)
    for entry in sorted([w for w in plan.wanted if w.problem], key=lambda w: w.acr_repo):
        emit(f"  UNPROTECTABLE {entry.acr_repo}"
             + (f":{entry.tag}" if entry.tag else f"@{(entry.digest or '')[:26]}…"))
        emit(f"               {entry.problem}")
        for source in entry.sources:
            emit(f"               ← {source}")
    for line in plan.skipped_not_installed:
        emit(f"  NOT INSTALLED  {line}")
    for gh_repo, repo, tag, where in floating:
        emit(f"  FLOATING   {repo}:{tag}  ← {gh_repo} {where}")
        emit("               a moving tag has no fixed manifest to protect; not locked.")

    emit("")
    if release_enabled:
        emit(f"  release arm: ENABLED by MW_ACR_RELEASE_UNPINNED / --release-unpinned; "
             f"{plan.released_now} released this run.")
    else:
        value = os.environ.get("MW_ACR_RELEASE_UNPINNED")
        emit("  release arm: DISABLED — MW_ACR_RELEASE_UNPINNED is "
             + (f"{value!r}, not 'true'." if value is not None else "unset."))
    emit("  Unlocking is the only direction that can DESTROY data, and it is unsafe in exactly the")
    emit("  case where this extractor is wrong: a pin it cannot see is spelled identically to a pin")
    emit("  that is not there. The candidates below are REPORTED so the stale-lock debt is visible.")
    for manifest in plan.release_candidates:
        emit(f"  RELEASE CANDIDATE  {manifest.acr_repo}@{manifest.digest[:26]}…  "
             f"tags={manifest.tags or '(none)'}", summary=False)
        emit("               🚨 a lock a PERSON placed for a reason no pin scan can see — a pin "
             "that is about to exist — looks exactly like this. Review before releasing.",
             summary=False)
    if not plan.release_candidates:
        emit("  (none — every locked manifest is pinned by something this run could see.)")
    emit("")


# ── Applying ───────────────────────────────────────────────────────────────────────────────────


# The registry's words for "this credential may not write manifest attributes". Distinguished from
# every other failure because the REMEDY is completely different — a role assignment, not a retry —
# and because it fails identically for every manifest, so repeating it N times buries the one line
# that says what to do.
DENIED_MARKERS = ("authorizationfailed", "authorization failed", "denied", "forbidden",
                  "403", "not authorized", "insufficient", "unauthorized")

GRANT_HELP = [
    "LOCKING IS A WRITE. `az acr repository update` needs the data action",
    "`Microsoft.ContainerRegistry/registries/repositories/metadata/write`, which is in the",
    "`Container Registry Repository Writer` role (and in Contributor/Owner). Measured 2026-09-07:",
    "neither AcrPull nor AcrPush contains it — AcrPush is pull/read + push/write and nothing else —",
    "so the OIDC identity the read-only pinned-digest sweep uses CANNOT lock. This is a",
    "PROVISIONING task, not a workflow defect:",
    "",
    "    az role assignment create --assignee <the AZURE_CLIENT_ID app's object id> \\",
    "      --role 'Container Registry Repository Writer' \\",
    "      --scope /subscriptions/<sub>/resourceGroups/meshweaver-shared/providers/\\",
    "Microsoft.ContainerRegistry/registries/meshweaver",
    "",
    "Until it is granted, retention can still delete every manifest listed above.",
]


def _write_then_read_back(entries: list, write, listing, read_one, key_of, noun: str
                          ) -> tuple[list[tuple[bool, str]], dict[int, tuple[bool | None, str]]]:
    """Write every lock, then PROVE each one — the engine `apply_locks` and `apply_tag_locks` share.

    Returns the write answers (aligned with `entries`) and, for every entry whose write returned
    success, the read-back answer: `False` locked, `True` still deletable, `None` INDETERMINATE.

    🚨 THE FIRST WRITE GOES ALONE. A credential that may not lock refuses every write the same way,
    and the caller stops at the first refusal so the ONE line naming the role to grant is not buried
    under N identical errors. Probing with one write keeps that a single refusal rather than a pool's
    worth of them; the rest then go on the bounded pool.

    🚨 THE READ-BACK IS BATCHED, NOT DROPPED. After every write has returned, ONE fresh listing per
    affected repository confirms each item it reports `deleteEnabled: false`. Anything else — the
    listing said `true`, did not mention the item, or could not be read — is asked again on its own,
    and that per-item answer is the verdict. So the listing can only ever save calls; it can never
    turn an unconfirmed lock into a confirmed one."""
    if not entries:
        return [], {}
    progress(f"writing {len(entries)} {noun} lock(s)")
    first = write(entries[0])
    written = [first]
    if first[0] or not any(marker in first[1].lower() for marker in DENIED_MARKERS):
        written += pmap(write, entries[1:], label=f"{noun} lock writes")
    else:
        written += [(False, first[1])] * (len(entries) - 1)

    to_confirm = [index for index, (ok, _detail) in enumerate(written) if ok]
    repositories = sorted({entries[index].acr_repo for index in to_confirm})
    progress(f"reading back {len(to_confirm)} {noun} lock(s) from {len(repositories)} fresh "
             "repository listing(s)")
    listings = dict(zip(repositories, pmap(listing, repositories, label=f"{noun} read-back listings")))
    answers: dict[int, tuple[bool | None, str]] = {}
    unconfirmed: list[int] = []
    for index in to_confirm:
        listed, _error = listings[entries[index].acr_repo]
        state = {key: delete_enabled for key, delete_enabled in (listed or [])}
        if state.get(key_of(entries[index])) is False:
            answers[index] = (False, "")
        else:
            unconfirmed.append(index)
    if unconfirmed:
        progress(f"{len(unconfirmed)} {noun} lock(s) not confirmed by a listing — reading each back "
                 "on its own")
        for index, answer in zip(unconfirmed, pmap(lambda i: read_one(entries[i]), unconfirmed,
                                                    label=f"{noun} per-item read-backs")):
            answers[index] = answer
    return written, answers


def apply_locks(plan: Plan, registry: Registry) -> list[str]:
    """Lock every manifest that needs it. Locks are applied even on a degraded run — a lock cannot
    destroy anything, and protecting what WAS found is strictly better than protecting nothing."""
    failures: list[str] = []
    entries = list(plan.to_lock)
    for entry in entries:
        assert entry.digest is not None

    def listing(acr_repo: str):
        manifests, error = registry.read_back_manifests(acr_repo)
        return (None if manifests is None
                else [(m.digest, m.delete_enabled) for m in manifests]), error

    written, answers = _write_then_read_back(
        entries,
        write=lambda e: registry.set_delete_enabled(e.acr_repo, e.digest or "", False),
        listing=listing,
        read_one=lambda e: registry.read_delete_enabled(e.acr_repo, e.digest or ""),
        key_of=lambda e: e.digest,
        noun="manifest")
    denied = [index for index, (ok, detail) in enumerate(written)
              if not ok and any(marker in detail.lower() for marker in DENIED_MARKERS)]
    for index, entry in enumerate(entries):
        ok, detail = written[index]
        if ok:
            # 🚨 THE WRITE'S EXIT CODE IS NOT THE POSTCONDITION. Read the attribute back and require
            # it to actually be `false`; an INDETERMINATE read (`None`) is not a confirmation
            # either. Without this the job's central claim — "N manifests are protected" — rested
            # on `az` having accepted a request, which is the one failure mode that would leave
            # every lock decoration while the report stayed green.
            # `delete_enabled`, named for what it HOLDS rather than for what it implies: PROTECTED
            # is `delete_enabled is False`, and a local called `protected` holding the opposite
            # polarity is how a future reader talks themselves into `== True` being success.
            # `None` is INDETERMINATE and is neither.
            delete_enabled, why = answers[index]
            if delete_enabled is False:
                plan.locked_now += 1
                print(f"locked {entry.acr_repo}@{entry.digest}")
                continue
            failures.append(
                f"{entry.acr_repo}@{entry.digest}: the lock WRITE succeeded and the manifest still "
                + ("reads deleteEnabled=true" if delete_enabled is True
                   else f"cannot be confirmed locked ({why})")
                + ". It is pinned by "
                + f"{', '.join(entry.sources[:3])} and the 03:00 purge can still delete it. A write "
                "that returns 0 without taking is exactly what this read-back exists to catch."
            )
            continue
        if index in denied:
            continue          # reported ONCE below, with the role to grant
        failures.append(
            f"could not lock {entry.acr_repo}@{entry.digest}: {detail}. It is pinned by "
            f"{', '.join(entry.sources[:3])} and the 03:00 purge can still delete it."
        )
    if denied:
        # 🚨 ONE REFUSAL LINE, NOT N. Every refused lock fails the same way for the same reason, and
        # N identical errors bury the ONE line that says which role to grant.
        failures.append(
            "the credential is not allowed to lock a manifest. "
            f"{plan.locked_now} of {len(entries)} were locked. "
            f"az said: {written[denied[0]][1]}"
        )
        failures.extend(GRANT_HELP)
        failures.append(
            f"{len(denied)} manifest(s) left unprotected: "
            + ", ".join(f"{entries[i].acr_repo}@{(entries[i].digest or '')[:19]}…" for i in denied)
        )
    progress(f"manifest locks: {plan.locked_now} of {len(entries)} written and confirmed")
    return failures


def apply_tag_locks(plan: Plan, registry: Registry) -> list[str]:
    """Lock every tag reference the fleet depends on, with the same read-back as the manifests.

    Same asymmetry as `apply_locks`: applied on a degraded run, because a lock destroys nothing and
    protecting what WAS found beats protecting nothing."""
    failures: list[str] = []
    entries = list(plan.tags_to_lock)

    def listing(acr_repo: str):
        tags, error = registry.read_back_tags(acr_repo)
        return (None if tags is None else [(t.name, t.delete_enabled) for t in tags]), error

    written, answers = _write_then_read_back(
        entries,
        write=lambda e: registry.set_tag_delete_enabled(e.acr_repo, e.tag, False),
        listing=listing,
        read_one=lambda e: registry.read_tag_delete_enabled(e.acr_repo, e.tag),
        key_of=lambda e: e.tag,
        noun="tag")
    denied = [index for index, (ok, detail) in enumerate(written)
              if not ok and any(marker in detail.lower() for marker in DENIED_MARKERS)]
    for index, entry in enumerate(entries):
        ok, detail = written[index]
        if ok:
            delete_enabled, why = answers[index]
            if delete_enabled is False:
                plan.tags_locked_now += 1
                print(f"locked tag {entry.acr_repo}:{entry.tag}")
                continue
            failures.append(
                f"{entry.acr_repo}:{entry.tag}: the tag lock WRITE succeeded and the tag still "
                + ("reads deleteEnabled=true" if delete_enabled is True
                   else f"cannot be confirmed locked ({why})")
                + ". It is depended on by " + f"{', '.join(entry.sources[:3])}, and the 03:00 purge "
                "can still delete the REFERENCE even where the manifest is locked.")
            continue
        if index in denied:
            continue
        failures.append(f"could not lock tag {entry.acr_repo}:{entry.tag}: {detail}. It is "
                        f"depended on by {', '.join(entry.sources[:3])}.")
    if denied:
        failures.append(
            "the credential is not allowed to lock a TAG. "
            f"{plan.tags_locked_now} of {len(entries)} were locked. "
            f"az said: {written[denied[0]][1]}")
        failures.extend(GRANT_HELP)
        failures.append(f"{len(denied)} tag reference(s) left unprotected: "
                        + ", ".join(f"{entries[i].acr_repo}:{entries[i].tag}" for i in denied))
    progress(f"tag locks: {plan.tags_locked_now} of {len(entries)} written and confirmed")
    return failures


def extractor_control() -> list[str]:
    """🚨 THE INSTRUMENT, MEASURED ON EVERY RUN — not inferred from what the fleet happens to say.

    Two known digest pins in a fixture, through the SAME `extract()` the sweep uses. A fleet-shaped
    assertion ("six repositories pin, so zero is impossible") expires the day the fleet changes, and
    this one did, reddening the protection lane on 2026-09-12 two hours before the purge. This one
    cannot: it fails exactly when the digest matcher stops matching, whatever the fleet is doing."""
    sites, _lanes, malformed, _set, _refs = consistency.extract("ci.yml", FIXTURE_WORKFLOW)
    found = {(site.role, site.value) for site in sites if site.kind == "digest"}
    expected = {("mw-plugin-test", TESTER), ("memex-portal-ai", PORTAL)}
    problems: list[str] = []
    if not expected <= found:
        problems.append(
            "THE DIGEST EXTRACTOR STOPPED MATCHING. Its control fixture declares "
            f"{len(expected)} digest pins and `extract()` returned {sorted(found)}. Every "
            "'no pins found' answer this run makes is therefore worthless — including the ones "
            "that would otherwise read as a fleet that stopped pinning. Run --self-test.")
    if malformed:
        problems.append(f"the extractor control fixture reported {len(malformed)} malformed "
                        "declaration(s); it declares none.")
    return problems


def apply_releases(plan: Plan, registry: Registry) -> list[str]:
    failures: list[str] = []
    for manifest in plan.release_candidates:
        ok, detail = registry.set_delete_enabled(manifest.acr_repo, manifest.digest, True)
        if ok:
            plan.released_now += 1
            print(f"released {manifest.acr_repo}@{manifest.digest}")
        else:
            failures.append(f"could not release {manifest.acr_repo}@{manifest.digest}: {detail}")
    return failures


# ── Inventory ──────────────────────────────────────────────────────────────────────────────────


def read_inventory(registry: Registry) -> tuple[dict[str, list[Manifest]], dict[str, str]]:
    inventory: dict[str, list[Manifest]] = {}
    errors: dict[str, str] = {}
    repos, error = registry.repositories()
    if repos is None:
        errors["*"] = error
        return inventory, errors
    names = sorted(repos)
    for acr_repo, (manifests, error) in zip(names, pmap(registry.manifests, names,
                                                         label="manifest listings")):
        if manifests is None:
            errors[acr_repo] = error
            continue
        inventory[acr_repo] = manifests
    return inventory, errors


# ── Entry point ────────────────────────────────────────────────────────────────────────────────


def scan_fleet(repos: list[str], registry_name: str, local_root: str | None
               ) -> tuple[list, list[OverlayScan]]:
    """Both committed axes for every repository, on the pool, IN THE ORDER GIVEN.

    Each repository's scan is independent of every other's (38 of them on 2026-10-10, each a
    workflow listing, a recursive tree and one read per file), so they need not wait in line."""
    def one(gh_repo: str):
        if local_root:
            return (consistency.scan_local(local_root, gh_repo),
                    scan_overlays_local(local_root, gh_repo, registry_name))
        return consistency.scan_remote(gh_repo), scan_overlays_remote(gh_repo, registry_name)

    scans = pmap(one, repos, label="repositories scanned")
    axis2 = [axis2 for _, axis2 in scans]
    # 🚨 BEFORE ANYTHING THE SCAN READ IS PRINTED (Plugins#4364). Up to here the run has printed
    # counts only; from here on every line may name a record, an overlay or an installation.
    withheld, problems = withheld_identifiers(axis2)
    withhold_from_public_log(withheld)
    records = [record for scan in axis2 for record in scan.records]
    not_fleet = sum(1 for _path, is_fleet, _ids in records if not is_fleet)
    print(f"deployment records: {len(records)} read, {not_fleet} not the fleet's own "
          f"(owner not in {sorted(FLEET_RECORD_OWNERS)}); {len(withheld)} identifier(s) of "
          "installations that are not the fleet's are withheld from this public log as `***`")
    if problems:
        for problem in problems:
            print(f"::error::{problem}")
        raise SystemExit(1)
    return [axis1 for axis1, _ in scans], axis2



def run(repos: list[str], registry_name: str, apply: bool, release_enabled: bool,
        local_root: str | None, fleet_is_complete: bool = True) -> int:
    registry = Registry(registry_name)
    registry.control_probe()          # dies red if the registry does not answer

    progress(f"concurrency: {worker_count()} worker(s) (MW_ACR_LOCK_WORKERS)")
    axis1, axis2 = scan_fleet(repos, registry_name, local_root)
    progress(f"fleet scanned: {len(repos)} repository(ies) on both pin axes")

    inventory, inventory_errors = read_inventory(registry)
    progress(f"inventory read: {len(inventory)} repository(ies), "
             f"{sum(len(group) for group in inventory.values())} manifest(s), "
             f"{len(inventory_errors)} unreadable")
    plan = build_plan(axis1, axis2)

    # 🚨 THE INSTRUMENT BEFORE THE MEASUREMENT. Every "no pins here" answer below is only worth the
    # extractor that produced it, so the extractor is exercised against known input first.
    plan.blockers.extend(extractor_control())

    # AXIS 3 — the installations, asked what they are RUNNING rather than what they should run.
    roster, roster_problems = read_instance_roster(local_root or ".")
    plan.blockers.extend(roster_problems)
    # 🚨 AND THE REPOSITORIES THEY COME FROM, BEFORE ANY OF THEM IS BUILT. Installation identity is
    # qualified by the declaring repository (#3438), so a repository nobody has declared brings its
    # installations into this run unread — the exemption the qualification would otherwise buy.
    repository_roster, repository_problems = read_repository_roster(local_root or ".")
    plan.blockers.extend(repository_problems)
    # 🚨 `fleet_is_complete` IS THE DENOMINATOR, and only `--discover` supplies one. The strict
    # direction — a repository in front of us that the table does not name — is sound over any
    # scan and always runs. The stale direction asserts that NOTHING ELSE in the fleet answers to
    # a declared name, which a `--repos`/`--root` scan cannot know, so a partial run SAYS it did
    # not make that assertion rather than making it wrongly or skipping it silently (#4396 review).
    if not fleet_is_complete:
        print("repository roster: PARTIAL scan — every repository in front of this run is still "
              "held to the `repositories` table, but the STALE direction (a declared repository "
              "nothing answers to) is NOT asserted. Only --discover enumerates the whole fleet.")
    plan.blockers.extend(check_repository_roster(axis2, repository_roster,
                                                 complete=fleet_is_complete))
    dispositions, disposition_problems = read_registry_dispositions(local_root or ".")
    plan.blockers.extend(disposition_problems)
    # 🚨 AND BOTH DIRECTIONS ON THAT TABLE TOO. `classify_foreign_registries` below asks whether
    # every host in front of the run is declared; this asks whether every declaration still answers
    # to something. The second half is the one that had never been checked, and it is where the
    # six-day red started: the declaration stayed on an ACR that no longer exists while the overlay
    # moved to its replacement, and a well-formed line about a dead registry validated green. Same
    # `complete` gate as the repository table — a partial scan cannot know that nothing answers.
    if not fleet_is_complete:
        print("registry roster: PARTIAL scan — every registry in front of this run is still held "
              "to the `registries` table, but the STALE direction (a declaration nothing answers "
              "to) is NOT asserted. Only --discover enumerates the whole fleet.")
    # 🚨 AND AN UNREADABLE TREE IS A SECOND, INDEPENDENT REASON THE STALE DIRECTION CANNOT BE
    # ASSERTED (#5156 review). `fleet_is_complete` stays true on a `--discover` whose scan hit an
    # unreadable repository, and the host that repository's overlay pins is unknowable from here —
    # so a declaration answered for ONLY there would read as stale, a false cause printed beside the
    # real unreadable-repository blocker. It is NOT asserted, and that is PRINTED: "not checked" and
    # "checked and clean" must never be the same output.
    unreadable_trees = tuple(scan.gh_repo for scan in axis2 if scan.unreadable)
    if unreadable_trees and fleet_is_complete:
        print("registry roster: the STALE direction is NOT asserted — "
              + ", ".join(unreadable_trees) + " could not be read, so a declaration answered for "
              "only by an overlay in there would read as answered for by nothing. The strict "
              "direction (an undeclared host) still ran, and the unreadable tree is already a "
              "blocker of its own.")
    plan.blockers.extend(check_registry_roster(
        referenced={host for host, _repo, _tag, _where in plan.foreign_references},
        declared=dispositions,
        publishes=set(read_registry_publications(local_root or ".")),
        # 🚨 THE DERIVATION'S OWN PROBLEMS ARE NOT SWALLOWED HERE, THEY ARE UNNEEDED. A derivation
        # that failed yields a SMALLER `pushed_to`, so a host answered for only by being a push
        # target reads as stale and REDS — the strict direction, not a silent pass. The problems
        # themselves are reported by `--check-registry-retention`, which runs on every pull request
        # and is named by `Consolidate test results`; reporting them twice would put a second way to
        # red this lane on a fact it does not decide (the same reasoning as the retention step
        # deliberately not repeating `--check-registry-retention` here).
        pushed_to=set(publish_targets(local_root or ".")[0]),
        complete=fleet_is_complete,
        unreadable=unreadable_trees))
    plan.instances, instance_blockers = build_instances(axis2, roster)
    plan.blockers.extend(instance_blockers)
    if not plan.instances and not any(scan.unreadable for scan in axis2):
        plan.blockers.append(
            "AXIS 3 found ZERO installations across the whole fleet. Three overlays declared one "
            "on 2026-09-12 (memex, memex-cloud, fabrikam), so zero means the overlay reader stopped "
            "finding `Hosting__Deployment` — never that the fleet has no installations. "
            "Run --self-test.")
    repositories_of = running_repositories_of(axis2, plan.instances)

    # 🚨 AXIS 3 FIRST. `resolve_and_classify` is what splits `plan.wanted` into already-protected
    # and to-lock, so anything added to `wanted` after it runs is wanted by nobody who locks.
    classify_foreign_registries(plan, dispositions,
                                read_registry_publications(local_root or "."))
    resolve_running_sets(plan, inventory, repositories_of)
    resolve_and_classify(plan, registry, inventory, inventory_errors)
    classify_tags(plan, registry)
    plan.inventory_complete = not plan.blockers
    progress(f"plan: {len(plan.to_lock)} manifest(s) and {len(plan.tags_to_lock)} tag(s) to lock, "
             f"{len(plan.blockers)} blocker(s)")

    failures: list[str] = []
    if apply:
        failures.extend(apply_locks(plan, registry))
        failures.extend(apply_tag_locks(plan, registry))

    # 🚨 RELEASING NEEDS A COMPLETE INVENTORY, NOT MERELY A TIDY RUN. `plan.blockers` already
    # carries every installation that did not answer, so an incomplete consumer inventory blocks
    # the unlock arm by construction — and that is the interlock #3859 asks for, stated where it is
    # decided rather than left to be inferred from an error list.
    release_blocked = bool(plan.blockers) or bool(failures) or not plan.inventory_complete
    if release_enabled and apply and not release_blocked:
        failures.extend(apply_releases(plan, registry))

    report(plan, axis1, axis2, registry_name, inventory, apply, release_enabled,
           local_root or ".")

    if release_enabled and release_blocked:
        print("::error::the release arm is enabled but this run is DEGRADED, so nothing was "
              "released.")
        print("  A release on a partial sweep is the outage this job exists to prevent: a pin that "
              "was not read is indistinguishable from a pin that is not there.")

    for blocker in plan.blockers:
        print(f"::error::{blocker}")
    for failure in failures:
        print(f"::error::{failure}")

    if plan.blockers or failures:
        return 1
    if apply:
        emit(f"Protected {len(plan.already_protected) + plan.locked_now} manifest(s) "
             f"({plan.locked_now} newly locked this run) and "
             f"{len(plan.tags_already_protected) + plan.tags_locked_now} tag reference(s) "
             f"({plan.tags_locked_now} newly locked); {plan.released_now} released.")
    else:
        emit(f"{len(plan.already_protected)} manifest(s) and "
             f"{len(plan.tags_already_protected)} tag reference(s) already protected; "
             f"{len(plan.to_lock)} manifest(s) and {len(plan.tags_to_lock)} tag(s) would be "
             "locked. No registry mutation was made.")
    return 0


# ── The retention record: a credential-free assertion that runs on every pull request ──────────

# 🚨 THE DECIDED WINDOW FOR CONTINUOUS ARTIFACTS, and it is not a preference of this script.
# The platform owner's rule (#3842, quoted verbatim in #3438's body and in #3859's acceptance
# list): *"Retain unreferenced continuous artifacts for at least 30 days by age, without a
# build-count quota."* Two code paths already CLAMP to it rather than default to it —
# `PrebuiltBundleRetention` (src/MeshWeaver.Hosting/PrebuiltBundleRetention.cs, `MinimumAge` and
# the `< 30 days ⇒ 30 days` clamp in its planner) and `AssemblyCacheRetention`
# (src/MeshWeaver.Compiler.Pipeline/AssemblyCacheRetention.cs, the same clamp) — and both carry
# `KeepNewestPerSource` as a property that explicitly NO LONGER DRIVES DELETION.
#
# The registry lane was the third store and the one nobody asserted. #3843's own body says so:
# *"The ACR task record and live cloud cleanup are unchanged."* So the recorded purge kept
# `--ago 7d --keep 10` over five continuously-republished repositories — `memex-portal-ai`
# included, which is the image BOTH production portals run — while the rule that governs the
# other two stores said 30 days and no quota. Nothing compared them.
#
# 🚨 `--keep` IS THE BUILD-COUNT QUOTA, AND IT IS THE HALF THE AGE WINDOW CANNOT REPLACE. `--keep N`
# counts NEWER BUILDS, so the more often a repository is republished the faster its older manifests
# become eligible — which is why frequent republishing DESTROYS a pin rather than protecting it
# (#3438's own root cause). A 30-day `--ago` beside a `--keep 10` still collects a manifest ten
# builds old on the day it is written. Both halves, or neither is the rule.
MINIMUM_PURGE_AGE_DAYS = 30
AGO_UNIT_DAYS = {"d": 1.0, "h": 1.0 / 24, "m": 1.0 / 1440, "s": 1.0 / 86400}
AGO_TOKEN_RE = re.compile(r"(\d+)([dhms])")


def parse_ago_days(value: str) -> float | None:
    """`--ago` as DAYS, or None when it cannot be read.

    🚨 UNPARSEABLE IS None, NEVER ZERO AND NEVER A DEFAULT. The caller reds on None. A duration
    this function cannot read is one nobody has checked, and folding it into a number would spell
    "not measured" exactly like "measured and fine" — the confusion #3438 is made of."""
    text = (value or "").strip()
    if not text:
        return None
    consumed = 0
    days = 0.0
    for amount, unit in AGO_TOKEN_RE.findall(text):
        consumed += len(amount) + len(unit)
        days += int(amount) * AGO_UNIT_DAYS[unit]
    # Every character must have been part of a token, or something was silently ignored.
    return days if consumed == len(text) and days > 0 else None


# 🚨 TOKENS, NOT TEXT — and the reason is that both halves of this check are defeated by quoting.
#
#   * `acr purge --include-"locked" …` EXECUTES with the option `--include-locked` (the shell joins
#     the quoted fragment) and matches no grep for that string. That flag deletes every manifest the
#     lock protects, so a text search is the wrong instrument for the one invariant this whole lane
#     rests on.
#   * `echo "acr purge --filter 'a:.*' --ago 30d"` contains the text `acr purge` and deletes
#     nothing, so a text search reports a compliant purge where no purge exists.
#
# A `cmd:` is a SHELL line: it may hold several commands, and a quoted fragment is DATA. So it is
# tokenized the way a shell would, split on the operators, and only a command whose first two
# tokens are literally `acr` and `purge` is a purge. Every one of them is then checked — a second
# invocation carrying `--ago 7d` must not ride in behind a compliant first.
SHELL_OPERATORS = {";", "&&", "||", "|", "&", "(", ")", "\n"}


def purge_invocations(step: str) -> tuple[list[list[str]], str]:
    """Every real `acr purge` command in one `cmd:` line, as token lists; plus a parse error."""
    command = step.split("cmd:", 1)[1] if "cmd:" in step else step
    lexer = shlex.shlex(command, posix=True, punctuation_chars=True)
    lexer.whitespace_split = True
    try:
        tokens = list(lexer)
    except ValueError as exc:
        # Unbalanced quotes. NOT "no purge here": the step could not be read at all.
        return [], f"the step could not be tokenized ({exc}), so nothing in it was checked"
    commands: list[list[str]] = []
    current: list[str] = []
    for token in tokens:
        if token in SHELL_OPERATORS:
            commands.append(current)
            current = []
        else:
            current.append(token)
    commands.append(current)
    return [c for c in commands if len(c) >= 2 and c[0] == "acr" and c[1] == "purge"], ""


def option_value(tokens: list[str], name: str) -> tuple[bool, str | None]:
    """(present, value) for `--name value` and `--name=value`; value is None for a bare flag."""
    for index, token in enumerate(tokens):
        if token == name:
            following = tokens[index + 1] if index + 1 < len(tokens) else None
            return True, (None if following is None or following.startswith("-") else following)
        if token.startswith(name + "="):
            return True, token.split("=", 1)[1] or None
    return False, None


def check_window_policy(where: str, step: str) -> list[str]:
    """Does ONE recorded `acr purge` step obey the decided continuous-artifact window?"""
    invocations, parse_error = purge_invocations(step)
    if parse_error:
        return [f"{where}: {parse_error}:\n      {step.strip()[:160]}"]
    if not invocations:
        # The caller already reds on a `cmd:` that is not an `acr purge`; this is the belt, so a
        # reshaped line cannot silently skip the window check while passing that one.
        return [f"{where}: no `acr purge` command could be read from this step, so its window was "
                f"NOT checked:\n      {step.strip()[:160]}"]
    problems: list[str] = []
    for tokens in invocations:
        problems.extend(check_one_invocation(where, step, tokens))
    return problems


def check_one_invocation(where: str, step: str, tokens: list[str]) -> list[str]:
    problems: list[str] = []
    has_ago, ago_value = option_value(tokens, "--ago")
    if has_ago and not ago_value:
        return [f"{where}: a purge step carries a bare `--ago` with no duration, so the window was "
                f"NOT checked:\n      {step.strip()[:160]}"]
    if not has_ago:
        problems.append(
            f"{where}: a purge step declares NO `--ago` window:\n      {step.strip()[:160]}\n"
            "    acr purge then has no age floor at all, so a manifest is eligible the moment it "
            "is superseded. The decided rule is at least "
            f"{MINIMUM_PURGE_AGE_DAYS} days by age (#3842).")
    else:
        days = parse_ago_days(ago_value)
        if days is None:
            problems.append(
                f"{where}: `--ago {ago_value}` could not be read as a duration, so the window was "
                "NOT checked. An unreadable window is not a satisfied one.")
        elif days < MINIMUM_PURGE_AGE_DAYS:
            problems.append(
                f"{where}: a purge step retains for `--ago {ago_value}` "
                f"({days:g} day(s)), under the decided floor of {MINIMUM_PURGE_AGE_DAYS} days:\n"
                f"      {step.strip()[:160]}\n"
                "    #3842: *retain unreferenced continuous artifacts for at least 30 days by "
                "age*. PrebuiltBundleRetention and AssemblyCacheRetention already CLAMP to that "
                "floor; this record is the third store and the only one nobody asserted.")
    has_keep, keep_value = option_value(tokens, "--keep")
    if has_keep:
        problems.append(
            f"{where}: a purge step carries a BUILD-COUNT QUOTA "
            f"`--keep{('=' + keep_value) if keep_value else ' (bare)'}`:\n"
            f"      {step.strip()[:160]}\n"
            "    #3842 rules one out in as many words — *without a build-count quota* — and it is "
            "the half an age window cannot replace: `--keep` counts NEWER BUILDS, so the more "
            "often a repository is republished the FASTER its older manifests become eligible. "
            "That is #3438's own root cause, not a second-order concern.")
    return problems


# ── Tags protected by NAME: what no recorded purge filter may REACH ────────────────────────────
#
# 🚨 A MOVING LABEL AND A MARKER ARE PROTECTED BY NAME, AND UNTIL MeshWeaver#3438's NAME ARM THE
# PURGE NAMED THEM ALL. `.github/release-channels.json` states the rule for every pruner: a declared
# channel label (`3-latest`, `3.1-latest`, `main`, `latest`, `edge`, the reserved `3-mac` …) is
# never deleted, and it is excluded BY NAME because it moves — the lock lane deliberately never
# locks it (`is_floating_tag`). `arm-complete-<version>` is the marker `arm` reads to decide whether
# the newest armed set's arming COMPLETED (`arm-promoted-set.py armed-state`); purge it and `arm`
# re-arms a set the fleet already took. And a clean `x.y.z` is an official release, or since
# policy `platform-semver-versioning` the version a CD set carries, which `OFFICIAL_RELEASE_*`
# keeps for its support lifetime.
#
# The record's filters were `<repo>:.*`, so every one of those names was eligible the night its
# tag aged past `--ago`: a label nobody moves for 30 days (a `declared` or `retired` channel, a
# quiet repository's `latest` — `mw-plugin-test:latest` was seven weeks old on 2026-09-07), and
# every `arm-complete-*` marker. Age alone protected them, and only while CD kept rewriting them.
# The lock cannot help: a moving tag is never locked, and the lane may simply not have run.
#
# So the record's TAG half reaches only per-build IDENTITY tags — staging, commit, legacy pair and
# pre-release build versions — and this check holds every name-protected sample against every
# recorded filter. It is derived, never listed here: the channels come from their ONE reader, the
# marker prefix from the script that reads it, so a new channel or a renamed marker is checked the
# day it is declared. An identity tag of a shape the allowlist does not know is RETAINED, which
# costs storage and is visible in the dry-run log; a name-protected tag the purge reaches costs a
# fresh install its seed. The direction is chosen.
# 🚨 THE ALLOWLIST IS THE PROOF; THE SAMPLES ONLY CHECK THE ALLOWLIST. A finite sample set cannot
# prove that an arbitrary regex reaches no protected name — `^3[.]0[.][0-9]+$` misses every sample
# below and still reaches every clean 3.0 release (review of #7238). So every recorded filter's TAG
# half must be EXACTLY this reviewed expression, and the samples are held against THIS expression
# once. Widening what the purge reaches is then a diff to this constant, reviewed as such.
IDENTITY_TAG_REGEX = (r"^(staging-[0-9a-f]{7,40}-[0-9]+(-[a-z0-9]+)*|[0-9a-f]{7,40}(-p[0-9a-f]{7,40})?"
                      r"|[0-9]+[.][0-9]+[.][0-9]+-(ci|rc|next)[.0-9a-z]*)$")
OFFICIAL_RELEASE_SAMPLES = ("3.1.0", "v3.1.0", "3.1.9984", "10.0.0")


def filter_values(tokens: list[str]) -> tuple[list[str], str]:
    """Every `--filter` value of ONE `acr purge` invocation, in every spelling acr-cli (cobra)
    accepts — `--filter V`, `--filter=V`, `-f V`, `-f=V`, `-fV` — plus why they could not be read.

    🚨 ONE READER FOR EVERY CONSUMER: the record check, the purge model and `--describe-purge-file`.
    Each used to scan for the literal token `--filter` alone, so a `-f 'repo:.*'` or
    `--filter='repo:.*'` step reached every tag while every check read it as filtering nothing
    (review of #7238). A flag with no value, or a value not shaped `repository:regex`, is an
    ERROR — never a filter that is silently skipped."""
    values: list[str] = []
    index = 0
    while index < len(tokens):
        token = tokens[index]
        value: str | None = None
        if token in ("--filter", "-f"):
            if index + 1 >= len(tokens):
                return values, f"`{token}` carries no value"
            value = tokens[index + 1]
            index += 1
        elif token.startswith("--filter="):
            value = token[len("--filter="):]
        elif token.startswith("-f") and not token.startswith("--"):
            value = token[3:] if token.startswith("-f=") else token[2:]
        index += 1
        if value is None:
            continue
        repo_part, colon, tag_part = value.partition(":")
        if not colon or not repo_part or not tag_part:
            return values, f"`{value}` is not a `repository:regex` filter"
        values.append(value)
    return values, ""
CHANNEL_SAMPLE_LINES = ((3, 0, 0), (3, 1, 9984), (4, 12, 7), (10, 0, 123))
ARM_COMPLETE_PREFIX_RE = re.compile(r'^ARM_COMPLETE_PREFIX\s*=\s*"([^"]+)"\s*$', re.MULTILINE)


def name_protected_samples(scripts_dir: Path | None = None) -> tuple[list[tuple[str, str]], list[str]]:
    """(tag, why it is protected by name) samples no recorded purge filter may reach; plus why the
    set could not be built. `scripts_dir` locates `arm-promoted-set.py` (the self-test points it at
    a directory without one). 🚨 FAIL CLOSED: an unreadable source is a problem, never fewer
    samples — a check over a shrunken sample set passes having checked less."""
    here = scripts_dir or Path(__file__).resolve().parent
    samples: list[tuple[str, str]] = []
    problems: list[str] = []
    try:
        module, doc = _declared_channels()
        entries = module.channels(doc)
    except Exception as exc:  # noqa: BLE001 — any failure to read the declaration is a red, by name
        return [], [f"the declared release channels could not be read ({exc}), so the purge "
                    "filters were NOT checked against them"]
    if not entries:
        problems.append("release-channels.json declares ZERO channels — `main` and `latest` are "
                        "written on every promote, so zero means the declaration was emptied")
    for entry in entries:
        template = str(entry.get("tag", ""))
        rendered = {module.render(template, *line) for line in CHANNEL_SAMPLE_LINES}
        rendered.discard(None)
        if not rendered:
            problems.append(f"channel `{entry.get('id')}` ({template!r}) renders no tag, so it "
                            "was NOT checked against the purge filters")
        for tag in sorted(rendered):
            why = f"release channel `{entry.get('id')}` ({entry.get('status')})"
            samples.extend([(tag, why), (tag.upper(), why + ", upper-cased")])
    for word in sorted(FLOATING_TAGS):
        samples.append((word, "a floating word (`FLOATING_TAGS`)"))
    arm_script = here / "arm-promoted-set.py"
    match = ARM_COMPLETE_PREFIX_RE.search(arm_script.read_text(encoding="utf-8")) \
        if arm_script.is_file() else None
    if match is None:
        problems.append(f"{arm_script.name} declares no `ARM_COMPLETE_PREFIX`, so the arming "
                        "marker was NOT checked against the purge filters")
    else:
        for version in ("3.1.9984", "3.0.0-ci.9564"):
            samples.append((match.group(1) + version,
                            "the arming-complete marker `arm` reads (`armed-state`)"))
    for tag in OFFICIAL_RELEASE_SAMPLES:
        samples.append((tag, "an official / CD version tag (`OFFICIAL_RELEASE_REPOSITORIES`)"))
    return samples, problems


def check_name_protected_reach(where: str, tokens: list[str],
                               samples: list[tuple[str, str]]) -> list[str]:
    """Can ONE `acr purge` invocation reach a tag protected by name?

    🚨 STRUCTURAL, NOT SAMPLED. Every filter's TAG half must be exactly `IDENTITY_TAG_REGEX`; the
    samples are then held against that one reviewed expression (acr-cli SEARCHES the tag half, see
    `purge_selection`). Sampling an arbitrary regex proves nothing about the names the samples do
    not spell. Every filter spelling is read (`filter_values`), and an invocation whose filters
    cannot be read, or that has none, is a problem — never a step that reaches nothing."""
    problems: list[str] = []
    filters, error = filter_values(tokens)
    if error:
        return [f"{where}: a purge filter could not be read ({error}), so what the step reaches "
                f"was NOT checked:\n      {' '.join(tokens)[:160]}"]
    if not filters:
        return [f"{where}: a purge step carries no filter, so what it reaches was NOT checked"]
    for value in filters:
        repo_part, _, tag_part = value.partition(":")
        if tag_part != IDENTITY_TAG_REGEX:
            problems.append(
                f"{where}: the filter `{value}` does not use the reviewed identity allowlist as its "
                f"tag half (`IDENTITY_TAG_REGEX`).\n"
                "    A sampled check cannot prove an arbitrary regex reaches no protected name "
                "(`^3[.]0[.][0-9]+$` misses every sample and reaches every clean 3.0 release). "
                "Use the allowlist verbatim; widening it is a reviewed change to that constant.")
    try:
        regex = re.compile(IDENTITY_TAG_REGEX)
    except re.error as exc:
        return problems + [f"IDENTITY_TAG_REGEX does not compile ({exc})"]
    reached = [(tag, why) for tag, why in samples if regex.search(tag)]
    if reached:
        shown = "; ".join(f"`{tag}` — {why}" for tag, why in reached[:6])
        problems.append(
            f"{where}: the identity allowlist itself reaches {len(reached)} tag(s) protected by "
            f"NAME: {shown}{' …' if len(reached) > 6 else ''}\n"
            "    A moving label is never locked (it would pin bytes it has left), so the purge "
            "filter is the ONLY thing between it and `--ago`.")
    return problems


def check_in_force_is_boolean(manifest: dict, block: str) -> list[str]:
    """🚨 A DECLARATION WHOSE SWITCH IS NOT A BOOLEAN IS FAIL-OPEN, AND SILENTLY.

    Every reader of these blocks asks `inForce is True`, which is correct for a JSON boolean and
    catastrophic for `"true"`: a string is not `True`, so a record that LOOKS like an in-force pause
    reads as no pause at all — `apply` proceeds past the interlock, `record` skips the overwrite
    guard, and this very coherence check passes an `Enabled` task sitting under an apparent pause.
    A typed quote mark would disarm three guards at once and every one of them would report success.

    So the SHAPE is asserted here, on every pull request, before any of them reads the value. The
    shell halves fail closed on the same condition rather than trusting this to have run."""
    # 🚨 ABSENT AND NULL ARE DIFFERENT FACTS. `manifest.get(block)` answers None for both, so a
    # written `"pause": null` — a present block declaring nothing — would read exactly like a record
    # that never had one, and every reader below it would walk past. Only a MISSING key means "no
    # declaration"; a present null is a malformed one.
    if block not in manifest:
        return []
    block_value = manifest[block]
    if block_value is None:
        return [f"tasks.json: `{block}` is present and null. A block written as null declares "
                "nothing while looking like a declaration; delete the key or fill it in."]
    if not isinstance(block_value, dict):
        return [f"tasks.json: `{block}` is {type(block_value).__name__}, not an object. Every "
                "reader of it asks for fields it cannot have."]
    if "inForce" not in block_value:
        return [f"tasks.json: `{block}` has no `inForce`. Every reader treats its absence as NOT "
                "in force, so a declaration written without it silently declares nothing."]
    if not isinstance(block_value["inForce"], bool):
        return [f"tasks.json: `{block}.inForce` is {block_value['inForce']!r}, not a JSON boolean. "
                "`\"true\"` is not `true`: every reader asks `is True`, so a quoted value disarms "
                "the guard while reading, to a human, as if it were armed."]
    return []


def check_pause_coherence(manifest: dict) -> list[str]:
    """Is the record's pause DECLARATION consistent with the statuses it is recorded beside?

    🚨 A PAUSE IS A CLAIM ABOUT THE REGISTRY, AND THE RECORD CAN CONTRADICT IT SILENTLY.
    `retention_windows` prints "PAUSED" only when it finds no ENABLED step, so a task flipped to
    `Enabled` while `pause.inForce` is still true makes the report print windows and never mention
    the pause — a record asserting both that cleanup is stopped and that it runs at 03:00, with
    nothing red. The reverse is the shape that goes stale: every task Disabled and no declaration,
    which reads identically to a retention that silently stopped.
    """
    problems: list[str] = []
    problems.extend(check_in_force_is_boolean(manifest, "pause"))
    problems.extend(check_in_force_is_boolean(manifest, "recordAheadOfRegistry"))
    pause = manifest.get("pause") or {}
    in_force = pause.get("inForce") is True
    tasks = manifest.get("tasks") or []
    enabled = [str(task.get("name")) for task in tasks
               if str(task.get("status", "")).lower() == "enabled"]
    if in_force:
        for field_name in ("since", "reason", "reEnableWhen"):
            if not str(pause.get(field_name, "")).strip():
                problems.append(
                    f"tasks.json: `pause.inForce` is true with no `{field_name}`. A pause with no "
                    f"{field_name} is indistinguishable from a retention that silently stopped — "
                    "which is the state #3438 spent a week telling apart from a policy.")
        if enabled:
            problems.append(
                f"tasks.json: `pause.inForce` is true and {enabled} is recorded `Enabled`. The "
                "record then asserts both that cleanup is stopped and that it runs on its "
                "schedule, and the report prints the window without ever mentioning the pause. "
                "Lift the pause deliberately (delete the block, citing what satisfied "
                "`reEnableWhen`) or record the task as Disabled — never both.")
    elif not enabled:
        problems.append(
            "tasks.json: every recorded task is Disabled and no in-force `pause` explains it. A "
            "stopped retention and a stale record read identically, and only one of them is a "
            "decision. Declare the pause (`inForce`/`since`/`reason`/`reEnableWhen`) or record "
            "the enabled task.")
    return problems


def retention_windows(root: str) -> tuple[list[str], str]:
    """The ENABLED purge steps this protection is racing, as recorded — the "over what window" half
    of the denominator.

    A protection report that does not name what it protects against leaves the reader to go and
    look, and the two numbers that decide whether a lock was needed at all (`--ago`, `--keep`) live
    in a cloud-only task whose only committed copy is this record. The VERDICT on the record is the
    separate `--check-retention-record` step, which reds; this only reads it for the report, so an
    unreadable record prints as unreadable here rather than being quietly omitted."""
    record = Path(root) / ".github" / "acr-retention"
    manifest_path = record / "tasks.json"
    if not manifest_path.is_file():
        return [], f"{manifest_path} is not there — the window cannot be stated"
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        return [], f"{manifest_path} could not be read ({exc}) — the window cannot be stated"
    lines: list[str] = []
    for task in manifest.get("tasks") or []:
        if str(task.get("status", "")).lower() != "enabled":
            continue
        yaml_path = record / str(task.get("file", ""))
        if not yaml_path.is_file():
            lines.append(f"{task.get('name')}: its recorded definition is missing")
            continue
        for step in re.findall(r"^\s*-\s+cmd:\s*(.+)$", yaml_path.read_text(encoding="utf-8"),
                               re.MULTILINE):
            filters = " ".join(f for tokens in purge_invocations(step)[0]
                               for f in filter_values(tokens)[0]) or "?"
            ago = (re.search(r"--ago (\S+)", step) or [None, "?"])[1]
            keep = (re.search(r"--keep (\S+)", step) or [None, "none"])[1]
            invocations, _ = purge_invocations(step)
            readings = [dry_run_value(tokens) for tokens in invocations]
            dry = ("  (DRY RUN — reports, deletes nothing)"
                   if readings and all(value and not why for value, why in readings)
                   else "  (dry-run flag UNREADABLE — treat as deleting)"
                   if any(why for _, why in readings) else "")
            lines.append(f"{task.get('schedule', '?')}  {filters}  --ago {ago} --keep {keep}{dry}")
    if not lines:
        # 🚨 "NO ENABLED PURGE" IS A FACT WHEN IT IS DECLARED AND A DEFECT WHEN IT IS NOT — the same
        # rule the instance roster follows. On 2026-09-12 the true cause became the third one: the
        # purge was deliberately PAUSED while protection was incomplete (Memex#219), so the window
        # this run is racing is currently none. That is the good news, and printing it as a problem
        # would teach the reader to ignore the line.
        pause = manifest.get("pause") or {}
        if pause.get("inForce") is True and pause.get("since") and pause.get("reEnableWhen"):
            return ([f"PAUSED since {pause['since']} — no purge step runs; this protection is not "
                     "racing a clock.",
                     f"re-enable when: {pause['reEnableWhen']}"], "")
        return [], ("no ENABLED purge step is recorded and the record declares no in-force `pause` "
                    "with a `since` and a `reEnableWhen` — so this is a stale record or a silently "
                    "stopped retention, not a stated one")
    return lines, ""


def check_retention_record(root: str) -> int:
    """Does the committed record still describe a retention policy the LOCK can protect against?

    🚨 THE LOCK'S ENTIRE VALUE RESTS ON ONE PROPERTY OF THE PURGE: `acr purge` skips locked
    manifests unless `--include-locked` is passed. Add that flag to a step and every lock this job
    places becomes decoration — silently, with this job still reporting that it protected N
    manifests. That is the failure mode worth a gate, and this one needs NO credential: it reads
    `.github/acr-retention/`, the committed record of the live task definitions.

    It does NOT compare against the live registry. That needs `registries/tasks/read`, a strictly
    larger grant than the lock itself uses, and the live comparison is a maintainer's manual
    instrument (`.github/scripts/acr-retention-tasks.sh verify`). What this covers is the half a
    pull request can actually break: the record.
    """
    record = Path(root) / ".github" / "acr-retention"
    problems: list[str] = []
    if not record.is_dir():
        print(f"::error::{record} does not exist — the retention record is the only copy of the "
              "purge tasks' reasoning; the tasks themselves are cloud-only (`contextPath: null`).")
        return 1
    release_workflow = Path(root) / ".github" / "workflows" / "release.yml"
    if not release_workflow.is_file():
        problems.append("release.yml is missing; official image protection scope could not be checked")
    else:
        published_repos = {
            repo for group in re.findall(r"for repo in ([^;\n]+); do",
                                         release_workflow.read_text(encoding="utf-8"))
            for repo in group.split()
        }
        if published_repos != OFFICIAL_RELEASE_REPOSITORIES:
            problems.append(
                "release.yml image repositories differ from official retention protection: "
                f"publisher={sorted(published_repos)}, protection={sorted(OFFICIAL_RELEASE_REPOSITORIES)}")
    manifest_path = record / "tasks.json"
    if not manifest_path.is_file():
        print(f"::error::{manifest_path} is missing.")
        return 1
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        print(f"::error::{manifest_path} is not JSON: {exc}")
        return 1

    tasks = manifest.get("tasks") or []
    steps_seen = 0
    samples, sample_problems = name_protected_samples()
    problems.extend(sample_problems)
    name_checked = 0
    for task in tasks:
        yaml_path = record / task.get("file", "")
        if not yaml_path.is_file():
            problems.append(f"tasks.json names {task.get('file')!r} for task "
                            f"{task.get('name')!r}, and that file is not in the record.")
            continue
        text = yaml_path.read_text(encoding="utf-8")
        steps = [line for line in text.splitlines() if re.match(r"^\s*-\s+cmd:", line)]
        steps_seen += len(steps)
        if not steps:
            problems.append(f"{yaml_path.name} declares no `cmd:` step — a recorded task with no "
                            "step is a record of nothing.")
        for step in steps:
            # 🚨 THE `cmd:` LINES, NOT THE FILE — and TOKENS, not the text of the line. Both
            # recorded definitions EXPLAIN in a comment that they do not pass `--include-locked`,
            # and a whole-file grep fires on that prose and reds over the sentence saying the guard
            # is satisfied (measured 2026-09-07). A substring search on the line has the opposite
            # defect: `--include-"locked"` EXECUTES as that option and matches no such search. Both
            # are answered by reading the step the way a shell would.
            purges, parse_error = purge_invocations(step)
            if parse_error:
                problems.append(f"{yaml_path.name}: {parse_error}: {step.strip()[:120]}")
            locked_readings = [include_locked_value(tokens) for tokens in purges]
            for _, why in locked_readings:
                if why:
                    problems.append(f"{yaml_path.name}: {why} — `--include-locked` is read as ON "
                                    f"until it can be read:\n      {step.strip()[:160]}")
            if any(value for value, _ in locked_readings):
                problems.append(
                    f"{yaml_path.name} has a purge step passing --include-locked:\n"
                    f"      {step.strip()[:160]}\n"
                    "    That flag DELETES LOCKED MANIFESTS, which is the entire protection "
                    "lock-pinned-digests.py provides. Every pin the fleet holds becomes purgeable "
                    "again, silently, while the lock job keeps reporting that it protected them.")
            if "acr purge" not in step:
                problems.append(f"{yaml_path.name} has a `cmd:` step that is not an `acr purge`: "
                                f"{step.strip()[:120]} — this record is for retention tasks.")
            # 🚨 EVERY RECORDED STEP, not only the enabled ones. The record is what
            # `acr-retention-tasks.sh apply` PUSHES, so a disabled task carrying a 7-day window is
            # a 7-day window one command away from running — which is exactly the state this
            # record was in while the pause held it off.
            problems.extend(check_window_policy(yaml_path.name, step))
            # …and no step may REACH a tag protected by name (MeshWeaver#3438): every moving
            # label, the arming marker and every official version, derived from their readers.
            for tokens in purges:
                problems.extend(check_name_protected_reach(yaml_path.name, tokens, samples))
                name_checked += 1

    # 🚨 THE DENOMINATOR. Zero recorded tasks, or zero steps across them, reads exactly like a
    # clean record while having inspected nothing — the confusion #3438 is made of.
    print(f"retention record: {len(tasks)} task(s), {steps_seen} purge step(s) inspected.")
    print(f"  name protection: {name_checked} purge invocation(s) held against {len(samples)} "
          "name-protected tag sample(s) (release channels, floating words, the arming marker, "
          "official versions).")
    if steps_seen and not name_checked:
        problems.append("ZERO purge invocations were held against the name-protected tags, so "
                        "what the filters reach was NOT checked.")
    if not samples:
        problems.append("ZERO name-protected tag samples were derived, so every filter 'reaches "
                        "none of them' by construction — the name check inspected nothing.")
    if not tasks:
        problems.append("tasks.json records ZERO tasks. The registry had two on 2026-09-07, so "
                        "zero means the record was emptied, not that retention stopped.")
    if tasks and steps_seen == 0:
        problems.append("ZERO purge steps were found across every recorded task, so the "
                        "--include-locked assertion inspected nothing.")

    problems.extend(check_pause_coherence(manifest))
    problems.extend(check_dry_run_declaration(root, manifest))

    for problem in problems:
        print(f"::error::{problem}")
    if problems:
        return 1
    print("  no recorded purge step passes --include-locked, so `acr purge` skips locked "
          "manifests — which is what makes a lock a protection.")
    print(f"  every recorded step retains for at least {MINIMUM_PURGE_AGE_DAYS} days by age with "
          "no --keep build-count quota (#3842), and the record's pause declaration agrees with "
          "the statuses it is recorded beside.")
    print("  no recorded filter reaches a tag protected by NAME — a release channel, the arming "
          "marker or an official version (MeshWeaver#3438).")
    return 0


# ── What a recorded purge step would SELECT — the window as a set, not as a flag ───────────────
#
# 🚨 THE FLAG CHECKS ABOVE PROVE WHAT THE STEP SAYS; THIS PROVES WHAT IT WOULD DELETE. `--ago 30d`
# with no `--keep` and no `--include-locked` is the decided policy (#3842), but "the flags are right"
# and "only unreferenced artifacts older than 30 days are selected" are different claims, and only
# the second is what MeshWeaver#3438 asks of the purge. So the selection is MODELLED here, from
# Azure/acr-cli's own decision order as quoted in this file (`getTagsToDelete`, `Registry.tags`;
# `GetUntaggedManifests`, `expand_platform_closure`), and the self-test drives the COMMITTED record
# through it over a fixture the lock planner has just protected:
#
#   * a TAG is eligible when its `lastUpdateTime` is older than `--ago` AND the TAG is unlocked
#     (`deleteEnabled && writeEnabled`) unless `--include-locked`; `--keep N` then spares the N
#     newest ELIGIBLE tags (it runs AFTER the age filter — measured from acr-cli, Memex#219).
#   * with `--untagged`, a MANIFEST left with no tag is deleted when it is older than `--ago`,
#     unlocked (unless `--include-locked`), and not under a TAGGED, UNLOCKED index — the one walk
#     that ignore-lists children. A LOCKED index is skipped before that walk, so its children are
#     judged on their own (the inversion `expand_platform_closure` exists for).
#   * `--dry-run` selects the same set and deletes NOTHING — the record's way of being enabled
#     first as a report (`dryRun` in tasks.json).
#
# 🚨 THIS IS A MODEL OF A TOOL WE DO NOT OWN. It falsifies the RECORD against acr-cli's semantics as
# read; it does not prove acr-cli still behaves that way. The live answer to that is the task's own
# dry-run log on the registry, which is why the record ships with `--dry-run` first.


DRY_RUN_FLAG = "--dry-run"
DRY_RUN_VALUES = {"true": True, "false": False}


def bool_flag_value(tokens: list[str], flag: str) -> tuple[bool, str]:
    """The EFFECTIVE value of the boolean flag `flag` in one invocation, read the way acr-cli's flag
    parser reads it, plus why it could not be read.

    🚨 PRESENCE IS NOT THE VALUE, and an EXACT-TOKEN test is not either. Each of acr purge's boolean
    flags (`--dry-run`, `--include-locked`, `--untagged`) takes `--flag`, `--flag=true` and
    `--flag=false`, and the LAST occurrence wins. So `--dry-run --dry-run=false` DELETES while a
    presence test calls it report-only, and `--include-locked=true` deletes every locked manifest
    while an exact-token test for `--include-locked` reports the lock as honoured. The value is read
    once, here, for every reader. A spelling acr-cli would not settle the same way —
    `--flag=<anything else>`, or a bare `true`/`false` token right after `--flag` (a boolean flag
    takes no separate value, so that token is a stray argument) — is an ERROR, never a guess. Pure."""
    value = False
    for index, token in enumerate(tokens):
        if token == flag:
            following = tokens[index + 1] if index + 1 < len(tokens) else None
            if following is not None and following.lower() in DRY_RUN_VALUES:
                return False, (f"`{flag} {following}` is not a value: a boolean flag takes none, so "
                               f"`{following}` is a stray argument. Write `{flag}={following.lower()}` "
                               f"or `{flag}`")
            value = True
        elif token.startswith(flag + "="):
            text = token.split("=", 1)[1].lower()
            if text not in DRY_RUN_VALUES:
                return False, f"`{token}` is not `true` or `false`, so what the step does was NOT read"
            value = DRY_RUN_VALUES[text]
    return value, ""


def dry_run_value(tokens: list[str]) -> tuple[bool, str]:
    """The effective `--dry-run` (`bool_flag_value`): last-wins, an unsettled spelling is an error. Pure."""
    return bool_flag_value(tokens, DRY_RUN_FLAG)


def include_locked_value(tokens: list[str]) -> tuple[bool, str]:
    """The effective `--include-locked`. 🚨 Fail-closed for its readers: an unreadable value counts as
    TRUE — the flag that deletes locked manifests is never assumed off. Pure."""
    value, why = bool_flag_value(tokens, "--include-locked")
    return (True, why) if why else (value, "")


@dataclass(frozen=True)
class PurgeSubject:
    """One object a purge step can delete: a TAG (`tag` set) or a MANIFEST (`tag` None)."""

    acr_repo: str
    digest: str
    tag: str | None
    age_days: float
    locked: bool          # the object's OWN deleteEnabled false (a tag's, or a manifest's)


@dataclass
class PurgeSelection:
    tags: set[tuple[str, str]] = field(default_factory=set)
    manifests: set[tuple[str, str]] = field(default_factory=set)
    dry_run: bool = False
    problem: str = ""

    @property
    def deleted_tags(self) -> set[tuple[str, str]]:
        return set() if self.dry_run else self.tags

    @property
    def deleted_manifests(self) -> set[tuple[str, str]]:
        return set() if self.dry_run else self.manifests


def purge_selection(tokens: list[str], subjects: list[PurgeSubject],
                    media_types: dict[tuple[str, str], str],
                    children: dict[tuple[str, str], list[str]]) -> PurgeSelection:
    """What ONE `acr purge` invocation would select from `subjects`. Pure over its inputs."""
    dry_run, dry_error = dry_run_value(tokens)
    selection = PurgeSelection(dry_run=dry_run)
    if dry_error:
        selection.problem = dry_error
        return selection
    filters, filter_error = filter_values(tokens)
    if filter_error:
        selection.problem = f"a filter is unreadable ({filter_error}), so nothing was selected"
        return selection
    has_ago, ago_value = option_value(tokens, "--ago")
    ago_days = parse_ago_days(ago_value or "") if has_ago else 0.0
    if ago_days is None:
        selection.problem = f"`--ago {ago_value}` is unreadable, so nothing was selected"
        return selection
    has_keep, keep_value = option_value(tokens, "--keep")
    try:
        keep = int(keep_value) if has_keep and keep_value else 0
    except ValueError:
        selection.problem = f"`--keep {keep_value}` is unreadable, so nothing was selected"
        return selection
    include_locked, locked_error = bool_flag_value(tokens, "--include-locked")
    untagged, untagged_error = bool_flag_value(tokens, "--untagged")
    if locked_error or untagged_error:
        selection.problem = locked_error or untagged_error
        return selection
    patterns: list[tuple[re.Pattern[str], re.Pattern[str]]] = []
    for value in filters:
        repo_part, _, tag_part = value.partition(":")
        if not repo_part or not tag_part:
            selection.problem = f"`--filter {value}` is not `repository:regex`"
            return selection
        patterns.append((re.compile(repo_part), re.compile(tag_part)))
    if not patterns:
        selection.problem = "the invocation carries no `--filter`, so nothing was selected"
        return selection

    def eligible(subject: PurgeSubject) -> bool:
        return subject.age_days > ago_days and (include_locked or not subject.locked)

    # 🚨 THE TWO HALVES OF A FILTER ARE MATCHED DIFFERENTLY BY acr-cli, AND THE MODEL MUST NOT BE
    # KINDER THAN THE TOOL. `CollectTagFilters` anchors the REPOSITORY half itself
    # (`GetMatchingRepos(allRepoNames, "^"+repoRegex+"$", …)`), but the TAG half is handed to
    # `getTagsToDelete` as written and tested with `filter.MatchString(*tag.Name)` — a SEARCH, not a
    # full match (Azure/acr-cli cmd/repository/image_functions.go, cmd/acr/purge.go). This model used
    # `fullmatch` for both until MeshWeaver#3438's name-protection arm, which under-selects: an
    # unanchored tag regex reaches every tag that merely CONTAINS a match, and a record proven safe
    # against a full-match model would delete more than it was proven to. So: repository fullmatch,
    # tag search — and the committed filters anchor their tag half with `^…$` themselves.
    repos = {s.acr_repo for s in subjects
             if any(repo.fullmatch(s.acr_repo) for repo, _ in patterns)}
    for acr_repo in sorted(repos):
        tag_regexes = [tag for repo, tag in patterns if repo.fullmatch(acr_repo)]
        tags = [s for s in subjects if s.acr_repo == acr_repo and s.tag is not None
                and any(regex.search(s.tag) for regex in tag_regexes)]
        candidates = sorted((s for s in tags if eligible(s)), key=lambda s: s.age_days)
        for subject in candidates[keep:]:
            selection.tags.add((acr_repo, subject.tag or ""))
        if not untagged:
            continue
        surviving_tags: dict[str, int] = {}
        for subject in subjects:
            if (subject.acr_repo == acr_repo and subject.tag is not None
                    and (acr_repo, subject.tag) not in selection.tags):
                surviving_tags[subject.digest] = surviving_tags.get(subject.digest, 0) + 1
        manifests = [s for s in subjects if s.acr_repo == acr_repo and s.tag is None]
        ignored: set[str] = set()
        for manifest in manifests:
            # acr-cli's order: a LOCKED manifest `continue`s BEFORE the walk, so only an unlocked
            # index that is protected by a tag or by its age ignore-lists its children.
            if manifest.locked and not include_locked:
                continue
            protected = (surviving_tags.get(manifest.digest, 0) > 0
                         or manifest.age_days <= ago_days)
            if protected and media_types.get((acr_repo, manifest.digest)) in INDEX_MEDIA_TYPES:
                ignored.update(children.get((acr_repo, manifest.digest), []))
        for manifest in manifests:
            if surviving_tags.get(manifest.digest, 0) > 0 or manifest.digest in ignored:
                continue
            if eligible(manifest):
                selection.manifests.add((acr_repo, manifest.digest))
    return selection


def recorded_purge_invocations(root: str, file_name: str) -> tuple[list[list[str]], str]:
    """Every `acr purge` invocation of the RECORDED definition `file_name` (a task's `file` in
    tasks.json — never a name derived from the task's `name`, which would read a different file than
    the one `check_retention_record` and `apply` use), in step order; plus why it could not be read.
    An unreadable record is an error, never zero invocations."""
    if not file_name or Path(file_name).name != file_name:
        return [], f"{file_name!r} is not a file name inside the record"
    path = Path(root) / ".github" / "acr-retention" / file_name
    if not path.is_file():
        return [], f"{path} is not there"
    invocations: list[list[str]] = []
    for line in path.read_text(encoding="utf-8").splitlines():
        if not re.match(r"^\s*-\s+cmd:", line):
            continue
        found, error = purge_invocations(line)
        if error:
            return [], f"{path.name}: {error}"
        invocations.extend(found)
    if not invocations:
        return [], f"{path.name} records no `acr purge` invocation"
    return invocations, ""


def check_dry_run_declaration(root: str, manifest: dict) -> list[str]:
    """Is every `--dry-run` in the record DECLARED, and every declaration still TRUE?

    🚨 A DRY-RUN PURGE IS A RETENTION THAT DELETES NOTHING, AND IT READS LIKE ONE THAT DOES. The
    record ships the decided window with `--dry-run` first, so that re-enabling the task produces a
    nightly log of what WOULD go before anything goes (MeshWeaver#3438). Undeclared, that flag is a
    silently stopped retention; declared and absent, the declaration claims a safety the task no
    longer has. Both directions red, the same way `pause` and `recordAheadOfRegistry` do."""
    problems = check_in_force_is_boolean(manifest, "dryRun")
    if problems:
        return problems
    block = manifest.get("dryRun") or {}
    in_force = block.get("inForce") is True
    declared = set(block.get("tasks") or []) if in_force else set()
    if in_force:
        for field_name in ("liftWhen", "issue"):
            if not str(block.get(field_name, "")).strip():
                problems.append(f"tasks.json: `dryRun.inForce` is true with no `{field_name}`. "
                                "A dry run nobody can say how to end is a purge that never runs.")
        if not declared:
            problems.append("tasks.json: `dryRun.inForce` is true and names no `tasks`, so it "
                            "declares nothing.")
    for task in manifest.get("tasks") or []:
        name = str(task.get("name"))
        # 🚨 THE DECLARED FILE, and a read that fails is RED here — never skipped on the strength of
        # another check: a skip is how a destructive step escapes the dry-run check.
        invocations, error = recorded_purge_invocations(root, str(task.get("file", "")))
        if error:
            problems.append(f"tasks.json: task {name!r}'s recorded definition could not be read, so "
                            f"whether it deletes was NOT checked: {error}")
            continue
        readings = [dry_run_value(tokens) for tokens in invocations]
        unreadable = [why for _, why in readings if why]
        if unreadable:
            problems.extend(f"{name}: {why}" for why in unreadable)
            continue
        dry = [value for value, _ in readings]
        if name in declared and not all(dry):
            problems.append(
                f"tasks.json declares `dryRun` for {name!r} and {dry.count(False)} of its "
                f"{len(dry)} purge invocation(s) carry no `--dry-run`. The declaration then claims "
                "a report-only task that would DELETE — lift it in the same diff that drops the "
                "flag, or put the flag back.")
        if name not in declared and any(dry):
            problems.append(
                f"{name}: a recorded purge invocation carries `--dry-run` and tasks.json declares "
                "no in-force `dryRun` for it. A purge that deletes nothing reads exactly like a "
                "retention that runs; declare it (`inForce`/`tasks`/`liftWhen`/`issue`).")
    for name in declared - {str(t.get("name")) for t in manifest.get("tasks") or []}:
        problems.append(f"tasks.json: `dryRun.tasks` names {name!r}, which is not a recorded task.")
    return problems


# ── The SECOND question about a registry: what DELETES from it (#4230) ─────────────────────────
#
# `disposition` answers "can THIS lane lock that registry". It says nothing whatever about whether
# anything deletes from it, and for `cr.meshweaver.cloud` — the fleet's OWN registry, the default
# for newly provisioned instances — the answer to the second question was *established by nothing*
# until 2026-09-14. The `registries` table is the unit that can be shown COMPLETE, so it is where
# the second question is asked too: every entry carries a `retention` block, and a registry joining
# the fleet cannot enter without answering it.
#
# 🚨 AND THE ANSWER IS STRUCTURALLY DIFFERENT FROM THE ACR'S, which is why this is a separate gate
# rather than the same one pointed at another host. `distribution` HAS NO LOCK: ACR's
# `changeableAttributes.deleteEnabled` is an ACR feature, so there is no object a protected set can
# be written INTO ahead of a deleter. On the ACR an incomplete nightly run merely writes fewer locks
# and last night's still hold; on a registry with no lock, a cleanup's derivation IS the entire
# safety margin and an incomplete one deletes what it could not see, in the same act.
# Design: Doc/Architecture/FleetRegistryRetention.

# 🚨 `out-of-estate` IS THE FOURTH RULE, AND IT IS THE ONE THAT HAD TO BE EARNED (#3438,
# 2026-09-15). `Systemorph/Umbrella.Memex` joined the fleet on 2026-09-14 with a LIVE control
# instance (globex.example.com, answering /api/version) whose overlay pinned our portal and
# migration images in `clientacr1.azurecr.io` — an ACR in the client's
# subscription, which this lane's OIDC credential does not reach at all. (That estate was torn down
# on 2026-09-16 and rebuilt in the client's OWN subscription and tenant the next day; the live host
# is `clientacr2.azurecr.io` and the reasoning below is unchanged by the move — what
# the move cost is `check_registry_roster`, above.) Every existing rule was a
# FALSE sentence about it: `not-ours` (the images ARE ours, mirrored), `nothing-deletes` (its
# enumeration is held to a committed CHART this repository renders, and there is none), and
# `derived-protected-set` (it asserts a cleanup exists that deletes only a derived complement, and
# nobody here can say that). Leaving it undeclared reds the lane, and a false declaration is worse
# than a red — so the vocabulary grew a word for the fact: *this registry is in an estate outside
# this fleet's reach, what deletes from it is decided there, and this record may claim nothing
# about it and authorize nothing in it.*
#
# 🚨 IT IS A TRAPDOOR IF IT CAN BE SAID ABOUT A STORE WE DO OPERATE, and that is refused from a
# DERIVED fact rather than a declared one: a host this fleet's own publishing lanes push to may
# never be `out-of-estate` (`cr.meshweaver.cloud` and `meshweaver.azurecr.io` are both derived push
# targets — ARM 34 asserts the derivation sees them), and a run whose derivation cannot be trusted
# refuses the rule rather than accepting it. That is the same reasoning that keeps
# `operator-retained` out of this set: see PUBLICATION_RETENTION_RULES.
RETENTION_RULES = {"nothing-deletes", "derived-protected-set", "not-ours", "out-of-estate"}

# The third state of `deleters[].present`. "measured, and it is not there" and "nobody could look"
# are different facts, and only one of them is evidence (#4315 review).
UNVERIFIED = "unverified"

# Which rules a disposition may carry, and the pairing is checked BOTH ways. `third-party` means the
# images were never ours, so the only honest statement is that there is nothing of ours to keep;
# `fleet-unlockable` means our images live there and something has to say what keeps them — a
# `not-ours` on one of those would be a blanket exemption wearing a retention statement's clothes,
# while `out-of-estate` says our images live there and the answer is somebody else's to give.
RULES_FOR_DISPOSITION = {
    "fleet-unlockable": {"nothing-deletes", "derived-protected-set", "out-of-estate"},
    "third-party": {"not-ours"},
}

# ── The THIRD question about a registry: what this fleet PUSHES to it (#4323) ─────────────────
#
# `disposition` answers "can THIS lane lock that host", `retention` answers "what deletes from it".
# Neither asks the question that turned out to be wrong about `ghcr.io` for a day: **does this
# fleet PUBLISH there at all**. The record said of that host *"never published by this fleet"* and
# *"Nothing this fleet produces is stored on ghcr.io"* while `main-cd.yml` pushed twelve tags across
# three of our own repositories to it on every promoting run — measured in the job log of run
# 34918214035 (2026-09-15T02:27Z): `mw-plugin-test`, `memex-migration` and `memex-portal-ai`, all
# under `ghcr.io/systemorph/`.
#
# 🚨 THE UNIT OF `disposition` IS WHAT THE FLEET PULLS, AND THAT IS NOT AN EVASION — it is what
# every axis of this script reads it FOR. `foreign_registries` comes off deployment overlays;
# `classify_foreign_registries` and `resolve_running_sets` ask whether an installation's RUNNING SET
# is accounted for. Nothing in a running set comes from a registry no overlay pins. `ghcr.io` is the
# one host in the fleet that is genuinely MIXED — `systemorph/*` is ours, `distribution/*`,
# `oras-project/*` and `actions/*` are not — and a single per-host disposition is false about one
# half whichever value it takes. Measured, both halves:
#
#   * `third-party` is false about `systemorph/*`. That was #4323.
#   * `fleet-unlockable` is false about `distribution/*` — AND IT REDS THE LANE. `memex-cloud` pins
#     `meshweaver.azurecr.io/memex-portal-ai:3.0.0-ci.8411` AND
#     `ghcr.io/distribution/distribution:3.1.1@sha256:…` (the registry service's own image, which
#     cannot come from the registry it boots). Flip the host and `resolve_running_sets` fires "half
#     its running set would be protected and half would not" over an installation whose every image
#     OF OURS is in this ACR and protected. `pause.reEnableWhen` is "lock-pinned-digests is green",
#     so that false red would stand between the fleet and re-enabling cleanup — the exact shape
#     ARM 32 exists for, manufactured by the fix.
#
# So the publication is declared as its OWN fact, on the same unit, and this is the derivation that
# holds the declaration to the workflows rather than re-reading it. A record that checks itself
# passes on the day it stops being true.

# The workflows in THIS repository that push an image anywhere. Both are asserted to exist: a
# publishing lane that was renamed and left underived would take the whole check with it silently.
PUBLISHING_WORKFLOWS = ("main-cd.yml", "release.yml")

# 🚨 ONE PUSH TARGET IS DELIBERATELY NOT IN THE `registries` TABLE, and the skip is named and
# printed rather than silent: `meshweaver.azurecr.io` is the registry this lane LOCKS — the subject
# of the entire script — not a foreign host it declares. Every OTHER derived target must be
# accounted for by the table.
LANE_REGISTRY = "meshweaver.azurecr.io"

# `NS` in both workflows is the repository owner, lowercased. Resolving it needs a literal, and the
# literal is worth nothing on its own — so the ASSIGNMENT is what is asserted: the derivation reds
# if a workflow ever computes `NS` from something that is not the owner, which is the only way this
# substitution could go quietly wrong.
_NS_FROM_OWNER = re.compile(r"NS=\$\(\s*(?:printf\s+'%s'|echo)\s+'?\"?"
                            r"(?:\$GITHUB_REPOSITORY_OWNER|\$\{\{\s*github\.repository_owner\s*\}\})")
REPOSITORY_OWNER = "systemorph"

# `--tag <ref>` in any of the three quotings a shell accepts.
_TAG_ARGUMENT = re.compile(r"--tag\s+(?:\"([^\"]+)\"|'([^']+)'|(\S+))")
# 🚨 `--tag` IS NOT THE ONLY PUSH, and a derivation that thinks it is misses an entire registry.
# Every consumer-visible tag main-cd writes on the ACR is written on `cr.meshweaver.cloud` too, and
# that half goes through `mirror-image-to-registry.sh <source> <destination>…` — no `--tag` on the
# line. A publication mechanism the derivation cannot see is a host the table never has to account
# for, which is this issue one register down.
# …and `copy-image-in-acr.sh <source> <destination>` is the same shape inside one registry (#9215).
_MIRROR_CALL = re.compile(r"(?:mirror-image-to-registry|copy-image-in-acr)\.sh\s+(.+?)\s*(?:\\|$)")
# …and its destinations are often an ARRAY built a line earlier (`mirror+=("…")`), so the appends
# are collected first and `"${mirror[@]}"` is expanded from them.
_ARRAY_APPEND = re.compile(r"(\w+)\+=\(\s*\"([^\"]+)\"\s*\)")
_ARRAY_EXPANSION = re.compile(r"^\"?\$\{(\w+)\[@\]\}\"?$")
# `for repo in a b c; do` — the loop that makes `$repo` on a tag line resolvable.
_REPO_LOOP = re.compile(r"for\s+repo\s+in\s+([^;\n]+);\s*do")
# `for pair in "memex-migration:$V_MIGRATION" "memex-portal-ai:$V_PORTAL"; do` — the same thing
# spelled as pairs, which is how main-cd's phase D writes it.
_PAIR_LOOP = re.compile(r"for\s+pair\s+in\s+([^;\n]+);\s*do")


def _workflow_env(text: str) -> dict[str, str]:
    """The top-level `env:` map of a workflow — enough to resolve `${{ env.ACR }}` in a tag."""
    values: dict[str, str] = {}
    inside = False
    for line in text.splitlines():
        if re.match(r"^env:\s*$", line):
            inside = True
            continue
        if inside:
            if line and not line[0].isspace():
                break
            entry = re.match(r"^\s{2}([A-Za-z_][A-Za-z0-9_]*):\s*(\S+)\s*$", line)
            if entry:
                values[entry.group(1)] = entry.group(2).strip("'\"")
    return values


# A YAML FOLDED scalar — `run: >` / `>-` / `>+` — whose body is joined into ONE shell line at
# runtime with no backslash anywhere.
_FOLDED_RUN = re.compile(r"^(\s*)-?\s*run:\s*>[-+]?\s*$")


def _continued_lines(text: str) -> list[tuple[int, str]]:
    """The file's lines as the SHELL will see them, each carrying the number it STARTS on.

    Two joins, because a workflow spells one command across several physical lines in two different
    ways and BOTH appear in these lanes:

      * a shell continuation — a trailing `\\`. `mirror-image-to-registry.sh`'s destinations
        routinely sit on the line after the source that way.
      * 🚨 a YAML FOLDED scalar — `run: >` — which has no backslash at all and is folded into one
        line by the YAML parser before any shell sees it. `main-cd.yml:1260` and `:1416` mirror the
        portal and migration staging tags to the fleet registry exactly so, and read line-by-line
        those calls publish to NOTHING (#4362 review).

    A host whose only publication is spelled across lines is a host the accounting never asks
    about — which is the very defect this derivation exists to make impossible."""
    joined: list[tuple[int, str]] = []
    buffer = ""
    start = 1
    lines = text.splitlines()
    index = 0
    while index < len(lines):
        line = lines[index]
        folded = _FOLDED_RUN.match(line)
        if folded and not buffer:
            # Everything more-indented than the `run:` key is one folded command.
            indent = len(folded.group(1))
            body: list[str] = []
            cursor = index + 1
            while cursor < len(lines):
                nxt = lines[cursor]
                if nxt.strip() and (len(nxt) - len(nxt.lstrip())) <= indent:
                    break
                body.append(nxt.strip())
                cursor += 1
            joined.append((index + 1, " ".join(part for part in body if part)))
            index = cursor
            continue
        if not buffer:
            start = index + 1
        stripped = line.rstrip()
        if stripped.endswith("\\"):
            buffer += stripped[:-1] + " "
            index += 1
            continue
        joined.append((start, buffer + stripped))
        buffer = ""
        index += 1
    if buffer:
        joined.append((start, buffer))
    return joined


def _first_instance_repositories(root: str) -> tuple[list[str], str]:
    """Every `firstInstanceImageRepository` `.github/delivery-lines.json` declares (policy
    `line-first-instance`), sorted — the literal names main-cd's `$FIRST_IMAGE` ranges over — and
    "" — or ([], the reason) when the declaration cannot be read, which the caller reports as a
    problem: a push whose repositories cannot be named is never read as no push at all."""
    path = Path(root) / ".github" / "delivery-lines.json"
    try:
        document = json.loads(path.read_text(encoding="utf-8"))
        lines = document["lines"]
        names = sorted({str(line["firstInstanceImageRepository"]).strip() for line in lines
                        if isinstance(line, dict) and line.get("firstInstanceImageRepository")})
    except (OSError, ValueError, KeyError, TypeError) as error:
        return [], (f"{path.relative_to(root) if path.is_absolute() else path} — the declaration it ranges over — "
                    f"cannot be read ({error}), so the repositories being published cannot be named.")
    bad = [n for n in names if not re.fullmatch(r"[a-z0-9][a-z0-9._-]*", n)]
    if bad:
        return [], f".github/delivery-lines.json declares first-instance repositories that are not plain names: {bad}."
    return names, ""


def publish_targets(root: str) -> tuple[dict[str, set[str]], dict[str, set[str]], list[str], int]:
    """Every `(host, repository)` this repository's own workflows PUSH an image to.

    Returns the targets by host, the PRODUCERS by host (which lane actually emits each — so a
    record's `producedBy` is held to the derivation rather than to the presence of the host's name
    somewhere in a file, which a comment satisfies), any problems, and the number of image
    references read — the denominator, because "no publication found" and "nothing was parsed" are
    the same output without it, and that is the confusion this whole family is made of.

    🚨 DERIVED FROM THE WORKFLOWS, NEVER FROM THE RECORD. The record is what this checks."""
    base = Path(root) / ".github" / "workflows"
    targets: dict[str, set[str]] = {}
    producers: dict[str, set[str]] = {}
    problems: list[str] = []
    arguments = 0
    for name in PUBLISHING_WORKFLOWS:
        path = base / name
        if not path.is_file():
            problems.append(
                f".github/workflows/{name} is missing, and it is one of the two lanes this fleet "
                "publishes images from. A renamed publishing workflow takes the derivation with "
                "it — and a derivation that reads nothing reports exactly like a clean one.")
            continue
        text = path.read_text(encoding="utf-8")
        environment = _workflow_env(text)
        namespace = REPOSITORY_OWNER if _NS_FROM_OWNER.search(text) else None
        if "$NS" in text and namespace is None:
            problems.append(
                f".github/workflows/{name} uses `$NS` in an image reference and does not assign it "
                "from the repository owner. The substitution this check makes would be a guess, so "
                "it refuses rather than deriving a namespace that is not the one being pushed to.")
        loops = [repo for group in _REPO_LOOP.findall(text) for repo in group.split()]
        loops += [pair.strip("\"'").split(":")[0]
                  for group in _PAIR_LOOP.findall(text) for pair in group.split()]
        arrays: dict[str, list[str]] = {}
        for _, line in _continued_lines(text):
            if line.strip().startswith("#"):
                continue
            for variable, value in _ARRAY_APPEND.findall(line):
                arrays.setdefault(variable, []).append(value)
        for number, line in _continued_lines(text):
            if line.strip().startswith("#"):
                continue
            references = [next(group for group in match.groups() if group is not None)
                          for match in _TAG_ARGUMENT.finditer(line)]
            for call in _MIRROR_CALL.findall(line):
                try:
                    destinations = shlex.split(call)[1:]     # [0] is the SOURCE, not a publication
                except ValueError:
                    problems.append(
                        f".github/workflows/{name}:{number} calls mirror-image-to-registry.sh with "
                        "a command line this check could not tokenize, so its destinations — every "
                        "one of them a publication — were never read.")
                    continue
                for destination in destinations:
                    array = _ARRAY_EXPANSION.match(destination)
                    references.extend(arrays.get(array.group(1), []) if array else [destination])
            for reference in references:
                arguments += 1
                # Strip the tag: the LAST colon that is not inside a `${{ … }}` expansion.
                image = re.sub(r":[^:/]*$", "", reference)
                # 🚨 A WORKFLOW SPELLS ITS REGISTRY THREE WAYS AND ALL THREE APPEAR IN THESE LANES:
                # `${{ env.ACR }}` (main-cd's tag lines), a plain shell `$ACR` / `${ACR}` exported
                # from the SAME top-level `env:` map (release.yml:272, :275, :279), and a literal.
                # Expanding only the first left every release-lane target reading as the host
                # `$ACR` (#4362 review).
                for key, value in environment.items():
                    image = (image.replace("${{ env.%s }}" % key, value)
                                  .replace("${%s}" % key, value)
                                  .replace("$%s" % key, value))
                if "/" not in image:
                    continue
                host, _, repository = image.partition("/")
                # 🚨 THE UNRESOLVED CHECK COMES FIRST, AND THAT ORDER IS THE WHOLE POINT. A host
                # still carrying `$` has no dot, so the Docker-Hub short-name test below would
                # DISCARD it silently — a push target dropped with no error, by a derivation whose
                # entire job is to make a dropped push target impossible. Unresolved is a PROBLEM.
                if "${{" in host or "$" in host:
                    problems.append(
                        f".github/workflows/{name}:{number} pushes to a registry host this check "
                        f"could not resolve (`{host}`). An unresolved push target is not an absent "
                        "one — it is a publication nothing in the table has to account for.")
                    continue
                if "." not in host and host != "localhost":
                    continue          # a Docker Hub short name, not a registry this fleet runs
                if namespace:
                    repository = repository.replace("${NS}", namespace).replace("$NS", namespace)
                expansions = [repository]
                # 🚨 A LINE'S FIRST-INSTANCE REPOSITORY (policy `line-first-instance`, MeshWeaver#8365):
                # main-cd `first-instance-first` pushes `$FIRST_IMAGE`, which is a DECLARATION —
                # `.github/delivery-lines.json` `firstInstanceImageRepository`, one per line that has
                # a first instance of its own. It ranges over exactly those, read from the file the
                # job reads; an unreadable declaration is a problem, never an empty range.
                if "$FIRST_IMAGE" in repository or "${FIRST_IMAGE}" in repository:
                    declared_first, why = _first_instance_repositories(root)
                    if why:
                        problems.append(f".github/workflows/{name}:{number} pushes `{repository}`, and {why}")
                        expansions = []
                    else:
                        expansions = [repository.replace("${FIRST_IMAGE}", r).replace("$FIRST_IMAGE", r)
                                      for r in declared_first]
                if "$repo" in repository or "${repo}" in repository:
                    expansions = [repository.replace("${repo}", name_).replace("$repo", name_)
                                  for name_ in sorted(set(loops))] or []
                    if not expansions:
                        problems.append(
                            f".github/workflows/{name}:{number} pushes `{repository}` and no "
                            "`for repo in …` loop in the file says what `$repo` ranges over, so "
                            "the repositories being published cannot be named.")
                for expanded in expansions:
                    if "$" in expanded or "${{" in expanded:
                        problems.append(
                            f".github/workflows/{name}:{number} pushes to `{host}/{expanded}`, a "
                            "repository this check could not resolve to a literal name.")
                        continue
                    targets.setdefault(host, set()).add(expanded)
                    producers.setdefault(host, set()).add(f".github/workflows/{name}")
    if not targets and not problems:
        problems.append(
            "ZERO publication targets were derived from "
            + ", ".join(PUBLISHING_WORKFLOWS)
            + ". Both lanes push images today, so zero means the derivation stopped matching, not "
              "that this fleet stopped publishing — and an empty derivation accounts for every "
              "registry equally well.")
    return targets, producers, problems, arguments


# A `publishes` block's retention may ONLY be this, and it is deliberately NOT in `RETENTION_RULES`.
# Allowing `operator-retained` as a HOST-level rule would be a trapdoor out of `nothing-deletes`:
# any registry could then answer the second question with "somebody else's problem". It is legible
# only about a publication into a store this fleet does not operate.
#
# 🚨 `out-of-estate` IS NOT THAT DOOR REOPENED, and the difference is what makes it safe: it says
# the same thing about a store this fleet does not operate, and it is REFUSED for any host this
# fleet's own publishing lanes push to — derived from the lanes, exactly the way `publishes` is,
# rather than taken from the record. `cr.meshweaver.cloud` is such a host, so the one registry the
# trapdoor would have mattered for cannot take the rule.
PUBLICATION_RETENTION_RULES = {"operator-retained"}


def read_registry_publications(root: str) -> dict[str, set[str]]:
    """What each registry entry DECLARES this fleet publishes there — `(host → repositories)`.

    Read leniently and used only to LABEL: `--check-registry-retention` is what holds the
    declaration to the workflows, and a malformed entry has already reddened there."""
    path = Path(root) / ".github" / "acr-retention" / ROSTER_PATH
    declared: dict[str, set[str]] = {}
    if not path.is_file():
        return declared
    try:
        document = read_roster_document(path)
    except (OSError, ValueError):
        return declared
    registries = document.get("registries")
    # 🚨 A NON-MAPPING `registries` MUST NOT RAISE HERE. `read_registry_dispositions` already reds
    # on that shape, and this reader runs inside the LIVE locking run — an AttributeError would
    # replace a named blocker with a stack trace and take the whole sweep down (#4362 review).
    if not isinstance(registries, dict):
        return declared
    for host, entry in registries.items():
        if not isinstance(entry, dict):
            continue
        publishes = entry.get("publishes")
        if isinstance(publishes, dict) and isinstance(publishes.get("repositories"), list):
            # 🚨 STRIPPED, exactly as `check_publication_accounting` strips. A value written as
            # `" systemorph/memex-portal-ai "` would otherwise satisfy the accounting arm and match
            # NOTHING here — so an overlay could run a published repository with the ARM 34b
            # blocker silently inert, which is a declaration that passes while protecting nobody
            # (#4362 review).
            declared[host] = {str(repo).strip() for repo in publishes["repositories"]
                              if str(repo).strip()}
    return declared


def read_registry_rules(root: str) -> dict[str, tuple[str, str]]:
    """What each registry entry declares about retention — `(host → (rule, estate))`.

    🚨 THE `estate` IS CARRIED, NOT ONLY THE RULE (#4400 review). An `out-of-estate` line that says
    only "outside this fleet's reach" tells a reader that nobody here answers and not WHO does, so
    the list is unauditable exactly where it matters — the record names the estate, and the report
    printed beside it must say the same thing.

    Read leniently and used only to LABEL, exactly like `read_registry_publications`:
    `--check-registry-retention` is what holds a rule to anything, and a malformed entry has
    already reddened there. It exists because the report must not print *"a cleanup must KEEP"*
    over a host whose own record says this fleet measures nothing about it (#4396 review)."""
    path = Path(root) / ".github" / "acr-retention" / ROSTER_PATH
    rules: dict[str, tuple[str, str]] = {}
    if not path.is_file():
        return rules
    try:
        document = read_roster_document(path)
    except (OSError, ValueError):
        return rules
    registries = document.get("registries")
    if not isinstance(registries, dict):
        return rules           # `read_registry_dispositions` already reds on that shape
    for host, entry in registries.items():
        if not isinstance(entry, dict):
            continue
        retention = entry.get("retention")
        if isinstance(retention, dict):
            # 🚨 ONLY A NON-EMPTY STRING IS AN ESTATE (#4406 review). `str(None)` is `"None"`, so a
            # record carrying `"estate": null` would render as `decided by: None` — a missing
            # estate wearing the costume of a named one, in the line whose whole job is to say WHO
            # answers. Anything that is not a string reads here as absent, and the validator below
            # reds on it.
            estate = retention.get("estate")
            rules[host] = (str(retention.get("rule", "")).strip(),
                           estate.strip() if isinstance(estate, str) else "")
    return rules


def check_publication_accounting(root: str, registries: dict) -> tuple[list[str], str]:
    """Every registry THIS FLEET PUSHES TO is accounted for by the table, derived from the lanes.

    🚨 THIS IS THE ARM THAT WOULD HAVE CAUGHT #4323, and it is derived rather than re-read. The
    record said of `ghcr.io` *"never published by this fleet"* and *"Nothing this fleet produces is
    stored on ghcr.io"* on the very day `main-cd.yml` pushed twelve tags across three of our own
    repositories there. Both fields validated green, because every existing arm asks the record what
    it says and this one asks the WORKFLOWS what they do.

    A host we push to satisfies the table in one of two ways:

      * `disposition: fleet-unlockable` — the host-level declaration already says our images live
        there (`cr.meshweaver.cloud`), and the `retention` block already has to say what keeps them.
      * a `publishes` block — for a host whose disposition is about what the fleet PULLS, because
        the host is MIXED. `ghcr.io` is the fleet's only one: `systemorph/*` is ours and every other
        namespace on it is somebody else's, and a single per-host disposition is false about one
        half whichever value it takes.

    Returns the problems and the denominator line, which is PRINTED whatever the verdict."""
    targets, producers, problems, references = publish_targets(root)
    # 🚨 THE POPULATION IS THE UNION, NOT THE DERIVED SET (#4362 review). Looping over derived hosts
    # alone means that if BOTH lanes stop pushing to a host while its `publishes` block stays in the
    # record, the host is never visited — so the promised stale check, and every validation under
    # it, passes having inspected nothing. A whole-host stale entry is the same defect as a stale
    # repository, one level up, and it reads exactly like a clean record.
    declared_publishers = {host for host, entry in registries.items()
                           if isinstance(entry, dict) and entry.get("publishes") is not None}
    hosts = sorted((set(targets) | declared_publishers) - {LANE_REGISTRY})
    denominator = (
        f"publication accounting: {references} image reference(s) read across "
        + ", ".join(PUBLISHING_WORKFLOWS)
        + f"; {len(targets)} registry(ies) pushed to ({', '.join(sorted(targets))}); "
        + (f"`{LANE_REGISTRY}` skipped — it is the registry this lane LOCKS, the subject of this "
           "script rather than a foreign host it declares" if LANE_REGISTRY in targets
           else f"`{LANE_REGISTRY}` was NOT among them, which is itself a change worth reading")
        + f"; {len(hosts)} left for the table to account for.")

    for host in hosts:
        pushed = sorted(targets.get(host, set()))
        entry = registries.get(host)
        if not pushed and isinstance(entry, dict) and entry.get("publishes") is not None:
            problems.append(
                f"{ROSTER_PATH}: `registries.{host}` carries a `publishes` block and NOTHING in "
                + " / ".join(PUBLISHING_WORKFLOWS) + f" pushes to `{host}` any more. A publication "
                "record outliving its publication exempts nothing and hides the next one — delete "
                "the block, or restore the lane.")
            continue
        if not isinstance(entry, dict):
            problems.append(
                f"{ROSTER_PATH}: this fleet PUBLISHES {len(pushed)} repository(ies) to `{host}` "
                f"({', '.join(pushed)}) and the `registries` table does not declare that host at "
                "all. A registry we push our own images to is not a registry with nothing of ours "
                "in it.")
            continue
        disposition = str(entry.get("disposition", "")).strip()
        publishes = entry.get("publishes")
        if disposition == "fleet-unlockable" and publishes is None:
            continue          # the host-level declaration already says our images live there
        where = f"{ROSTER_PATH}: `registries.{host}`"
        if publishes is None:
            problems.append(
                f"{where} is `{disposition}` and declares no `publishes` block, while this fleet "
                f"PUSHES {len(pushed)} repository(ies) to it: {', '.join(pushed)} — derived from "
                + " and ".join(PUBLISHING_WORKFLOWS) + ", not from this record. `third-party` and "
                "its `not-ours` retention BOTH say nothing of ours is stored there, and that is "
                "the false sentence #4323 is. Either the host is really `fleet-unlockable`, or — "
                "if the host is MIXED, as `ghcr.io` is — declare `publishes` with the repositories, "
                "the lanes that produce them, what retains them, and whether any installation runs "
                "from them. Doc/Architecture/FleetRegistryRetention.")
            continue
        if not isinstance(publishes, dict):
            problems.append(f"{where}.publishes is not an object.")
            continue

        # 🚨 EQUALITY, NOT CONTAINMENT, IN BOTH DIRECTIONS. A repository we push that the record
        # does not name is the gap; a repository the record names and nothing pushes is a stale
        # exemption, and a stale one hides the next one — the same doctrine the roster is held to.
        declared = publishes.get("repositories")
        if not isinstance(declared, list) or not declared or not all(
                isinstance(repo, str) and repo.strip() for repo in declared):
            problems.append(
                f"{where}.publishes names no `repositories`. The claim IS the enumeration: a "
                "publication block that lists nothing accounts for nothing while reading exactly "
                "like a complete one.")
        else:
            named = {repo.strip() for repo in declared}
            missing = sorted(set(pushed) - named)
            stale = sorted(named - set(pushed))
            if missing:
                problems.append(
                    f"{where}.publishes does not name {', '.join(missing)}, which "
                    + " / ".join(PUBLISHING_WORKFLOWS) + f" push(es) to `{host}`. An unnamed "
                    "publication is one nothing in this record has to say anything about.")
            if stale:
                problems.append(
                    f"{where}.publishes names {', '.join(stale)}, which nothing in "
                    + " / ".join(PUBLISHING_WORKFLOWS) + f" pushes to `{host}` any more. A stale "
                    "entry exempts nothing and hides the next one — delete the line, or restore "
                    "the publication.")

        produced_by = publishes.get("producedBy")
        if not isinstance(produced_by, list) or not produced_by:
            problems.append(
                f"{where}.publishes names no `producedBy`. Without the committed lane the claim "
                "was derived from, the next reader cannot tell a publication that still happens "
                "from one that was removed.")
        else:
            named_lanes = {str(candidate).strip() for candidate in produced_by
                           if str(candidate).strip()}
            for relative in sorted(named_lanes):
                if not (Path(root) / relative).is_file():
                    problems.append(
                        f"{where}.publishes names `producedBy: {relative}`, which is not a file in "
                        "this repository. A record pointing at a moved lane checks nothing.")
            # 🚨 HELD TO THE DERIVATION, NOT TO THE HOST'S NAME APPEARING SOMEWHERE IN THE FILE
            # (#4362 review). A comment mentioning `ghcr.io`, or a lane that stopped emitting it,
            # satisfies a substring test — so a misattributed producer would read as evidence. The
            # derived set is which lanes actually EMIT a reference to this host.
            emitting = producers.get(host, set())
            misattributed = sorted(named_lanes - emitting
                                   - {lane for lane in named_lanes
                                      if not (Path(root) / lane).is_file()})
            unnamed = sorted(emitting - named_lanes)
            if misattributed:
                problems.append(
                    f"{where}.publishes names {', '.join(misattributed)} as producing `{host}`, and "
                    f"no image reference to that host is derived from "
                    f"{'it' if len(misattributed) == 1 else 'them'}. A lane that no longer emits "
                    "this host — or never did — reads as evidence while naming nothing.")
            if unnamed:
                problems.append(
                    f"{where}.publishes does not name {', '.join(unnamed)}, which DOES push to "
                    f"`{host}`. A producer the record has not seen is a publication nobody reviewed.")

        if not str(publishes.get("runFrom", "")).strip():
            problems.append(
                f"{where}.publishes states no `runFrom`. Whether any INSTALLATION pulls its running "
                "set from these repositories is the whole difference between a publication and a "
                "source this lane has to protect, and leaving it unsaid lets the next reader assume "
                "either one.")

        retention = publishes.get("retention")
        if not isinstance(retention, dict):
            problems.append(
                f"{where}.publishes has no `retention` block. Our artifacts are stored there, so "
                "something has to say what keeps them — the whole point of asking the second "
                "question of every registry (#4230) is that it may not go unasked about ours.")
            continue
        rule = str(retention.get("rule", "")).strip()
        if rule not in PUBLICATION_RETENTION_RULES:
            problems.append(
                f"{where}.publishes.retention.rule is {rule!r}; expected one of "
                + ", ".join(sorted(PUBLICATION_RETENTION_RULES))
                + ". A publication into a store this fleet does not operate can make exactly one "
                  "honest statement: that its operator retains it and we do not.")
            continue
        if not str(retention.get("operator", "")).strip():
            problems.append(
                f"{where}.publishes.retention is `{rule}` and names no `operator`. 'Somebody else "
                "keeps it' with nobody named is the sentence that reads as an answer and is not one.")
        if not str(retention.get("reason", "")).strip():
            problems.append(f"{where}.publishes.retention has no `reason`.")
        if retention.get("deleters") is not None:
            problems.append(
                f"{where}.publishes.retention enumerates `deleters` for a store this fleet does not "
                "operate. We cannot measure GitHub's deletion mechanisms from a committed file, so "
                "such a list would be a verdict about OUR artifacts resting on nothing — the same "
                "false reassurance `not-ours` refuses.")
        # 🚨 STRICTLY `false`, NOT MERELY "not the singleton True" (#4362 review). This file has
        # already paid for the other spelling twice — `inForce` and `present` both written as the
        # STRING "true", which every `is True` reader silently treats as absent. A truthy non-bool
        # here would pass as though a cleanup were forbidden while a later consumer reads it as
        # authorization.
        authorized = retention.get("cleanupAuthorized")
        if authorized is not False:
            problems.append(
                f"{where}.publishes.retention declares `cleanupAuthorized: {authorized!r}`, and the "
                "only value a publication into somebody else's store may carry is the boolean "
                "`false`. There is no cleanup of ours to authorize there — and a truthy non-boolean "
                "(the STRING \"true\", say) is read as absent by every `is True` reader in this "
                "file while a later consumer may read it as authorization.")
    return problems, denominator


# Every spelling of "delete something from a registry" this fleet could plausibly acquire.
# 🚨 `acr purge` is DELIBERATELY ABSENT: it is legitimately present in `.github/acr-retention/`, it
# addresses `meshweaver.azurecr.io`, and it cannot reach the fleet registry at all — the record
# declares it `present: false` with that reason, and `--check-retention-record` is the gate that
# reads it. Including it here would red on the other registry's own record.
#
# 🚨 THE SPELLINGS ARE THE COMMAND LINE'S, NOT THE README'S (#4315 review). `curl` takes `-XDELETE`
# with no space and `--request=DELETE` with an equals sign, and both execute identically to the
# spaced forms — a sweep that matches only `-X DELETE` is defeated by a keystroke, silently, while
# still printing a denominator and a clean verdict. Same lesson as `--include-"locked"` one gate
# along: read what the shell will RUN, never what it usually looks like.
DELETER_PATTERNS = (
    (r"-X\s*['\"]?DELETE\b", "an HTTP DELETE"),
    (r"--request[\s=]\s*['\"]?DELETE\b", "an HTTP DELETE"),
    (r"\bcrane\s+delete\b", "a crane deletion"),
    (r"\bskopeo\s+delete\b", "a skopeo deletion"),
    (r"\bregctl\s+manifest\s+delete\b", "a regctl manifest deletion"),
    (r"\boras\s+manifest\s+delete\b", "an oras manifest deletion"),
    (r"\bacr\s+repository\s+delete\b", "an az acr repository deletion"),
    (r"\bgarbage-collect\b", "a blob garbage collection"),
)

# What can actually RUN a command against a registry: workflow and chart YAML, shell, Python,
# Helm templates, bicep. `.md` is prose and `.json` is data — a record naming a deleter is not one.
DELETER_SWEEP_EXTENSIONS = {".yml", ".yaml", ".sh", ".py", ".tpl", ".bicep"}
DELETER_SWEEP_ROOTS = ("deploy", ".github")


def sweep_for_deleters(root: str) -> tuple[list[tuple[str, int, str, str]], int, int]:
    """Every deleter spelling that appears on an EXECUTABLE, non-comment line. Returns the hits and
    the denominator — files scanned and files deliberately skipped.

    🚨 TWO SKIPS, BOTH PRINCIPLED, BOTH NAMED. This script itself carries every pattern above as a
    literal, and `.github/acr-retention/` is the RECORD — a file whose job is to name deleters is
    not one, and its two purge YAMLs are the other gate's subject (`--check-retention-record`).
    Skipping either silently would be the trapdoor this repository keeps paying for, so both are
    counted and printed.

    🚨 WHOLE-LINE COMMENTS ARE STRIPPED, and that is load-bearing rather than tidy: the registry's
    own ConfigMap explains in a comment that blobs are removed only by `registry garbage-collect`.
    A sweep that fired on the sentence saying a thing does not happen is the shape this file already
    learned once, on 2026-09-07, over a trailing newline."""
    base = Path(root)
    compiled = [(re.compile(pattern), description) for pattern, description in DELETER_PATTERNS]
    myself = (base / ".github" / "scripts" / "lock-pinned-digests.py").resolve()
    record = (base / ".github" / "acr-retention").resolve()
    hits: list[tuple[str, int, str, str]] = []
    scanned = skipped = 0
    for sweep_root in DELETER_SWEEP_ROOTS:
        if not base.joinpath(sweep_root).is_dir():
            continue
        for path in sorted(base.joinpath(sweep_root).rglob("*")):
            if not path.is_file() or path.suffix not in DELETER_SWEEP_EXTENSIONS:
                continue
            resolved = path.resolve()
            if resolved == myself or record in resolved.parents:
                skipped += 1
                continue
            scanned += 1
            try:
                text = path.read_text(encoding="utf-8")
            except (OSError, UnicodeDecodeError):
                # 🚨 UNREADABLE IS NOT CLEAN. R3 in the design page: what the derivation could not
                # SEE is protected, not skipped — and here that means named as a hit.
                hits.append((str(path.relative_to(base)), 0, "unreadable",
                             "this file could not be read, so it was never swept"))
                continue
            for number, line in enumerate(text.splitlines(), 1):
                if line.strip().startswith("#"):
                    continue
                for pattern, description in compiled:
                    if pattern.search(line):
                        hits.append((str(path.relative_to(base)), number, description,
                                     line.strip()[:120]))
    return hits, scanned, skipped


def maintenance_stanza(chart_dir: Path) -> tuple[dict[str, str], list[str]]:
    """The `maintenance:` keys the registry's rendered config carries, and the `age:` under each.

    Read off the committed template rather than a live pod, because this gate runs on a pull request
    with no credential and no cluster — and the pull request is the half that can BREAK it. The
    stanza is plain YAML inside the `config.yml: |` block, so it is read by indentation rather than
    by a YAML parser that would choke on the Helm expressions elsewhere in the same file."""
    found: dict[str, str] = {}
    problems: list[str] = []
    configmaps = sorted(chart_dir.glob("configmap*.yaml")) + sorted(chart_dir.glob("configmap*.yml"))
    if not configmaps:
        return found, [f"{chart_dir}: no configmap template — the registry's own configuration is "
                       "what says whether anything in it deletes, and it could not be found."]
    for configmap in configmaps:
        lines = configmap.read_text(encoding="utf-8").splitlines()
        for index, line in enumerate(lines):
            opener = re.match(r"^(\s*)maintenance:\s*$", line)
            if not opener:
                continue
            depth = len(opener.group(1))
            child: str | None = None
            for following in lines[index + 1:]:
                if not following.strip() or following.strip().startswith("#"):
                    continue
                indent = len(following) - len(following.lstrip())
                if indent <= depth:
                    break
                key = re.match(r"^\s*([A-Za-z0-9_.-]+):", following)
                if indent == depth + 2 and key:
                    child = key.group(1)
                    found.setdefault(child, "")
                elif child is not None:
                    age = re.match(r"^\s*age:\s*(\S+)\s*$", following)
                    if age:
                        found[child] = age.group(1)
    return found, problems


def acl_delete_grants(chart_dir: Path) -> tuple[list[tuple[str, int, str]], int]:
    """Every ACL rule in the registry's chart that grants the `delete` ACTION, with the `match:` it
    is attached to — and how many rules were inspected.

    🚨 THE ACL IS THE ONLY EVIDENCE BEHIND ONE OF THE RECORD'S VERDICTS (#4315 review). *"an
    installation holding an instance key cannot delete"* is not a grep result — it is a property of
    `docker_auth`'s ACL, where exactly one rule carries `delete` and its `match:` names the publisher.
    Change that rule's match to `/.+/` and every authenticated account may delete, while the record
    still reads "nothing deletes" and every other arm of this gate stays green. So the gate re-derives
    it, the same way it re-derives the `maintenance:` stanza.

    Read by structure rather than by YAML parser: the file is a Helm template whose ACL matches carry
    `{{ … }}` expressions, which is exactly the shape a parser refuses. The rules are a list of
    `- match: {…}` / `actions: [...]` pairs, so each `actions:` line granting `delete` is attributed
    to the nearest `- match:` above it.

    🚨 The returned COUNT is the denominator: zero rules inspected and zero bad rules are the same
    answer without it, and the caller reds on the first."""
    grants: list[tuple[str, int, str]] = []
    rules = 0
    for template in sorted(chart_dir.rglob("*.yaml")) + sorted(chart_dir.rglob("*.yml")):
        match_line = ""
        for number, line in enumerate(template.read_text(encoding="utf-8").splitlines(), 1):
            if line.strip().startswith("#"):
                continue
            if re.match(r"^\s*-\s*match:", line):
                match_line = line.strip()
                continue
            action = re.match(r"^\s*actions:\s*\[(?P<actions>[^\]]*)\]", line)
            if not action or not match_line:
                continue
            rules += 1
            if re.search(r"['\"]delete['\"]", action.group("actions")):
                grants.append((str(template), number, match_line))
    return grants, rules


# ── `derived-protected-set`: the cleanup is NAMED, and it is the one deleter accepted ──────────
#
# MeshWeaver#7530 asks that the fleet registry's record move off `nothing-deletes` to "a policy that
# names this job", and that `--check-registry-retention` then accept THAT job as the one deleter.
# Before it, a `derived-protected-set` rule was three fields and a `continue`: it named axes and
# skipped the chart, the ACL and the deleter sweep — so the step that adds a deleter would have
# been the step that stopped looking for a second one. Now the rule names its cleanup and falls
# through to the same enumeration: every `present: true` row is either that cleanup
# (`governedBy: <cleanup.kind>`) or a `maintenance.<key>` timer the chart re-derives, and at least
# one row is the cleanup — a record that names a job and enumerates nothing it runs has not said
# what deletes.
CLEANUP_REQUIRED_FIELDS = ("kind", "repository", "manual", "runsAs")


def check_named_cleanup(where: str, retention: dict, problems: list[str]) -> str | None:
    """Validate a `derived-protected-set` rule's `cleanup` block; return its kind, or None when
    the block is unusable (the enumeration below cannot be held to a job nobody named)."""
    cleanup = retention.get("cleanup")
    if not isinstance(cleanup, dict):
        problems.append(
            f"{where}.retention is `derived-protected-set` and names no `cleanup`. The rule says a "
            "cleanup deletes the complement of a derived set; which cleanup, run from where, as "
            "whom, is the whole of what makes that sentence checkable (MeshWeaver#7530).")
        return None
    usable = True
    for field in CLEANUP_REQUIRED_FIELDS:
        value = cleanup.get(field)
        if not isinstance(value, str) or not value.strip():
            problems.append(f"{where}.retention.cleanup has no `{field}` (a non-empty string).")
            usable = False
    repository = str(cleanup.get("repository", "")).strip()
    if repository and not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository):
        problems.append(f"{where}.retention.cleanup.repository is {repository!r}, which is not an "
                        "`owner/name`. The job's source has to be a repository someone can read.")
    principal = str(retention.get("deleteGrantedTo", "")).strip()
    runs_as = str(cleanup.get("runsAs", "")).strip()
    if runs_as and principal and runs_as != principal:
        problems.append(
            f"{where}.retention.cleanup runs as {runs_as!r} while the registry's ACL grants "
            f"`delete` to {principal!r} only (`deleteGrantedTo`). Either the job cannot delete, "
            "or the ACL has been widened to an account this record does not name.")
    authorized = retention.get("cleanupAuthorized")
    blocked_by = retention.get("authorizationBlockedBy")
    if authorized is False:
        if not isinstance(blocked_by, list) or not blocked_by \
                or not all(isinstance(item, str) and item.strip() for item in blocked_by):
            problems.append(
                f"{where}.retention names a cleanup and declares `cleanupAuthorized: false` with no "
                "`authorizationBlockedBy` (a non-empty list of strings). A job that exists and is "
                "not authorized has to say what it waits for, or 'not yet' and 'never' read alike.")
    elif authorized is True and blocked_by:
        problems.append(
            f"{where}.retention declares `cleanupAuthorized: true` and still lists "
            f"`authorizationBlockedBy` ({len(blocked_by)} item(s)). One of the two is false.")
    return str(cleanup.get("kind")).strip() if usable else None


def check_deleters_name_the_cleanup(where: str, retention: dict, deleters: list,
                                    cleanup_kind: str, problems: list[str]) -> None:
    """Under `derived-protected-set`, the enumeration accepts exactly ONE deleting job: the named
    cleanup. Any other present mechanism must be a chart `maintenance.<key>` timer, which the
    stanza arm re-derives; a row governed by any other job is a second deleter nobody named."""
    maintenance = retention.get("maintenance") if isinstance(retention.get("maintenance"), dict) else {}
    governed = 0
    for position, deleter in enumerate(deleters):
        if not isinstance(deleter, dict):
            continue
        mechanism = str(deleter.get("mechanism", "")).strip()
        governed_by = deleter.get("governedBy")
        if governed_by is not None:
            if governed_by != cleanup_kind:
                problems.append(
                    f"{where}.retention.deleters[{position}] (`{mechanism}`) is governed by "
                    f"{governed_by!r}, and the named cleanup is {cleanup_kind!r}. This rule accepts "
                    "ONE deleting job; a second one is exactly what the derivation cannot see.")
            elif deleter.get("present") is not True:
                problems.append(
                    f"{where}.retention.deleters[{position}] names the cleanup {cleanup_kind!r} and "
                    f"is `present: {deleter.get('present')!r}`. A row attributing a mechanism to the "
                    "job is a claim that the job runs it; say `true`, or drop `governedBy`.")
            else:
                governed += 1
                if deleter.get("job") is not None:
                    check_governed_job_row(f"{where}.retention.deleters[{position}]", deleter,
                                           cleanup_kind, problems)
            continue
        if deleter.get("present") is True:
            key = mechanism.split(" ", 1)[0].removeprefix("maintenance.")
            if not mechanism.startswith("maintenance.") or key not in maintenance:
                problems.append(
                    f"{where}.retention.deleters[{position}] (`{mechanism}`) is `present: true` and "
                    f"names neither the cleanup (`governedBy: {cleanup_kind!r}`) nor a declared "
                    "`maintenance.<key>` timer. Under `derived-protected-set` the named cleanup is "
                    "the one deleter accepted; anything else present is a deleter nobody derived a "
                    "protected set for.")
    if governed == 0:
        problems.append(
            f"{where}.retention names the cleanup {cleanup_kind!r} and no `deleters` row is "
            f"`governedBy: {cleanup_kind!r}`. A record that names a job and enumerates nothing it "
            "runs has not said what deletes — the enumeration must carry the job's own row.")


# ── A chart Job the named cleanup runs: the blob garbage-collect (Plugins#4370 slice 3) ────────
#
# A blob GC is the deletion that never returns (R4), and the chart arm refuses any Job or CronJob
# beside the registry for exactly that reason. Design 1A puts the collect in the chart as ONE Job,
# rendered only inside a read-only window by the run holding the registry-maintenance lease. So a
# `governedBy` row may name that ONE template (`job`) and the files allowed to spell
# `garbage-collect` (`sites`), and must state what protects what it can reach (`protectedBy`). The
# gate then accepts exactly that file, and only as a `Job` with no `schedule:` and no
# `--delete-untagged`, beside a chart that refuses a collect outside a read-only window. Any other
# Job, any CronJob, and any other file spelling `garbage-collect` is still RED.
GC_SWEEP_DESCRIPTION = "a blob garbage collection"
GC_PROTECTED_BY = ("readOnlyWindow", "lease", "deleteUntagged")
# A Helm `fail` ACTION: `{{ fail "…" }}` / `{{- fail "…" -}}` — not `{{/* fail … */}}`, not `failure`.
GC_GUARD_ACTION = re.compile(r'\{\{-?\s*fail\s+"')


def check_governed_job_row(where: str, deleter: dict, cleanup_kind: str,
                           problems: list[str]) -> None:
    job = deleter.get("job")
    if not isinstance(job, str) or not job.strip():
        problems.append(f"{where}.job is {job!r}; expected the chart template's path in its "
                        "repository (a non-empty string).")
    sites = deleter.get("sites")
    if not isinstance(sites, list) or not sites \
            or not all(isinstance(site, str) and site.strip() for site in sites):
        problems.append(f"{where} names a chart Job and no `sites` (a non-empty list of paths). "
                        "Every file allowed to spell `garbage-collect` has to be named, or the "
                        "acceptance is a blanket one over the whole chart repository.")
    elif isinstance(job, str) and job not in sites:
        problems.append(f"{where}.sites does not list its own `job` ({job!r}).")
    protected = deleter.get("protectedBy")
    expected = {"readOnlyWindow": True, "lease": cleanup_kind, "deleteUntagged": False}
    if not isinstance(protected, dict) or {key: protected.get(key) for key in GC_PROTECTED_BY} != expected:
        problems.append(
            f"{where}.protectedBy is {protected!r}; expected {expected!r}. A collect beside a push "
            "removes a blob the push is about to reference, `--delete-untagged` removes the untagged "
            "platform manifests beneath every kept index, and outside the lease a roll can be "
            "admitted mid-collect — the record has to say all three hold, and the gate re-reads "
            "the first two off the chart.")


def governed_job_shape(where: str, relative: str, body: str, chart_dir: Path) -> list[str]:
    """The named cleanup's Job, re-read off the chart: one Job, on no schedule, never
    `--delete-untagged`, beside a chart that refuses to render a collect outside read-only."""
    problems: list[str] = []
    executable = [line for line in body.splitlines() if not line.strip().startswith("#")]
    if any("--delete-untagged" in line for line in executable):
        problems.append(f"{relative} passes `--delete-untagged`. It removes the untagged "
                        "per-platform manifests beneath every kept index; the cleanup deletes "
                        "manifests by digest and the collect may free only unreferenced blobs.")
    if any(re.match(r"^\s*schedule:", line) for line in executable):
        problems.append(f"{relative} carries a `schedule:`. The collect runs inside ONE window held "
                        "by the lease, never on a timer nobody holds it for.")
    # The refusal has to be an executed `fail` action — never a YAML comment, a Helm `{{/* */}}`
    # comment, or a word that merely contains "fail" (#8080 review): a guard that exists only as
    # prose lets the Job render beside a registry still taking pushes, the R4 race.
    guarded = False
    for template in sorted(chart_dir.rglob("*.tpl")) + sorted(chart_dir.rglob("*.yaml")):
        for line in template.read_text(encoding="utf-8").splitlines():
            if line.strip().startswith("#"):
                continue
            action = GC_GUARD_ACTION.search(line)
            if action and "garbageCollect" in line[action.start():] \
                    and "readOnly" in line[action.start():]:
                guarded = True
    if not guarded:
        problems.append(
            f"{where}: {relative} is accepted as the collect of a read-only window, and no template "
            "under the chart `fail`s a `garbageCollect` without `readOnly`. Without that refusal the "
            "Job renders beside a registry still taking pushes.")
    return problems


def governed_jobs(retention: dict, cleanup_kind: str | None) -> dict[str, dict]:
    """The chart Jobs a `derived-protected-set` record attributes to its named cleanup."""
    if retention.get("rule") != "derived-protected-set" or not cleanup_kind:
        return {}
    rows = retention.get("deleters") if isinstance(retention.get("deleters"), list) else []
    return {row["job"]: row for row in rows
            if isinstance(row, dict) and row.get("governedBy") == cleanup_kind
            and row.get("present") is True and isinstance(row.get("job"), str)
            and isinstance(row.get("sites"), list)}


def check_registry_retention(root: str, chart_root: str | None = None) -> int:
    """Does every registry the fleet's overlays name still say what — if anything — DELETES from it,
    and does the committed chart still agree with what the record says?

    🏠 THE CHART MAY LIVE IN ANOTHER REPOSITORY. A `retention` block that names a `chartRepository`
    says its `chart` path is in THAT repository (the reference chart left core for
    Systemorph/MeshWeaver.Deploy — core slimming). Without `chart_root` (core's own pull-request
    lane, which cannot read that repository) the chart-derived arms are NOT run and the run says so
    by name — never a silent pass. With `chart_root` (that repository's Chart Gate, which checks core
    out) the chart is re-derived there, against the record at the core commit it checked out.

    No credential, no network, no registry call. What it covers is the half a pull request can
    break: the declaration, and the chart the declaration is a statement ABOUT.

    🚨 THE POINT IS THAT THE DECLARATION IS FALSIFIABLE. A `reason` field alone is a comment: it
    reads exactly the same on the day a `CronJob` running `registry garbage-collect` lands beside it.
    So a `nothing-deletes` rule names the chart it was derived from, and this re-derives the chart's
    own deleters and reds when the two disagree — naming what changed, and saying that the record
    has to be re-derived before the change lands rather than after."""
    path = Path(root) / ".github" / "acr-retention" / ROSTER_PATH
    if not path.is_file():
        print(f"::error::{path} does not exist — the `registries` table is where every registry the "
              "fleet pins in is accounted for, both for what locks it and for what deletes from it.")
        return 1
    try:
        document = read_roster_document(path)
    except (OSError, ValueError) as exc:
        print(f"::error::{path} is not readable JSON: {exc}")
        return 1
    registries = document.get("registries")
    if not isinstance(registries, dict) or not registries:
        print(f"::error::{ROSTER_PATH}: `registries` is missing or empty, so ZERO registries were "
              "asked what deletes from them. An empty table and a clean one read identically.")
        return 1

    problems: list[str] = []
    # 🚨 THE THIRD QUESTION, ASKED FIRST because it is the one that was never asked (#4323): what
    # does this fleet PUSH to each of these hosts? Derived from the publishing workflows, so it
    # cannot be satisfied by the record agreeing with itself.
    publication_problems, publication_denominator = check_publication_accounting(root, registries)
    problems.extend(publication_problems)
    # 🚨 THE DERIVED SET THAT GUARDS `out-of-estate`, READ ONCE AND ASSERTED BEFORE IT IS TRUSTED.
    # The rule says "somebody else's estate keeps this", which may never be said about a store this
    # fleet pushes its own images to — and the refusal has to rest on what the LANES do, not on
    # what the record says. `LANE_REGISTRY` among the derived targets is the positive control: if
    # the derivation cannot even see the registry this script exists to lock, it cannot be used to
    # refuse anything, and the rule is refused instead of quietly allowed.
    push_targets, _producers, _target_problems, _refs = publish_targets(root)
    push_derivation_trusted = bool(push_targets) and LANE_REGISTRY in push_targets
    charts_checked = 0
    acl_rules_checked = 0
    # Registries whose chart lives in another repository and was NOT re-derived on this run.
    charts_elsewhere: list[str] = []
    declaring_nothing_deletes: list[str] = []
    # The `chartRepository` whose chart this run re-derived from `chart_root` — its executable
    # files are swept for a deleter too (below).
    external_chart_swept = ""
    out_of_estate: list[tuple[str, str]] = []
    unverified_by_host: dict[str, list[str]] = {}
    # `garbage-collect` sites a named cleanup's chart Job may spell, keyed as the sweep prints them.
    accepted_gc_sites: dict[str, str] = {}
    pending_jobs: list[str] = []
    gc_sites_hit: set[str] = set()
    cleanup_kind: str | None = None
    for host, entry in sorted(registries.items()):
        where = f"{ROSTER_PATH}: `registries.{host}`"
        if not isinstance(entry, dict):
            problems.append(f"{where} is not an object.")
            continue
        disposition = str(entry.get("disposition", "")).strip()
        retention = entry.get("retention")
        if retention is None or not isinstance(retention, dict):
            problems.append(
                f"{where} has no `retention` block. `disposition` says whether THIS lane can lock "
                f"{host}; it says nothing about whether anything DELETES from it, and that second "
                "question went unasked about the fleet's own registry until #4230. Write "
                "`retention` with a `rule` (" + ", ".join(sorted(RETENTION_RULES)) + ") and a "
                "`reason`. Doc/Architecture/FleetRegistryRetention.")
            continue
        rule = str(retention.get("rule", "")).strip()
        if rule not in RETENTION_RULES:
            problems.append(f"{where}.retention.rule is {rule!r}; expected one of "
                            + ", ".join(sorted(RETENTION_RULES)) + ".")
            continue
        if not str(retention.get("reason", "")).strip():
            problems.append(f"{where}.retention has no `reason`. A rule with no reasoning is a "
                            "word, and the next reader cannot tell a decision from a default.")
        allowed = RULES_FOR_DISPOSITION.get(disposition)
        if allowed is not None and rule not in allowed:
            problems.append(
                f"{where} is `{disposition}` and declares retention `{rule}`, which that "
                f"disposition may not carry (allowed: {', '.join(sorted(allowed))}). A "
                "`third-party` registry holds nothing of ours to keep; a `fleet-unlockable` one "
                "holds our images, so `not-ours` there would be a blanket exemption wearing a "
                "retention statement's clothes.")

        if rule == "not-ours":
            if retention.get("deleters") is not None:
                problems.append(
                    f"{where}.retention is `not-ours` and still enumerates `deleters`. Nothing of "
                    "ours is stored there, so listing somebody else's deleters would read as a "
                    "verdict about OUR artifacts — which is the false reassurance this table "
                    "exists to refuse.")
            continue

        if rule == "out-of-estate":
            # It claims NOTHING about deletion, so it may enumerate nothing and authorize nothing —
            # the same two refusals `operator-retained` carries, for the same reason: we cannot
            # measure somebody else's mechanisms from a committed file, and a list that reads as a
            # verdict about our artifacts is the false reassurance this table exists to refuse.
            if retention.get("deleters") is not None:
                problems.append(
                    f"{where}.retention is `out-of-estate` and still enumerates `deleters`. The "
                    "whole content of this rule is that what deletes there is decided outside this "
                    "fleet's reach; a list here would be a verdict about OUR artifacts resting on "
                    "nothing, and nothing in this repository could re-derive it.")
            # 🚨 A NON-STRING IS NOT AN ESTATE, AND `str()` WOULD HIDE THAT (#4406 review):
            # `str(None)` is `"None"`, so `"estate": null` satisfied a truthiness test here AND
            # rendered as `decided by: None` in the report — the same typed-quote-mark family as
            # `present: "true"` one field along.
            estate_value = retention.get("estate")
            if not isinstance(estate_value, str) or not estate_value.strip():
                problems.append(
                    f"{where}.retention is `out-of-estate` and declares "
                    f"`estate: {estate_value!r}`, which is not a non-empty string. Saying the "
                    "answer is somebody else's without saying WHOSE — the subscription, the "
                    "tenant, the repository that owns the decision — is the hand list again: the "
                    "next reader cannot tell a delegation from a shrug.")
            authorized = retention.get("cleanupAuthorized")
            if authorized is not False:
                problems.append(
                    f"{where}.retention is `out-of-estate` and declares "
                    f"`cleanupAuthorized: {authorized!r}`; it must be exactly `false`. This fleet "
                    "cannot read that registry, so it can never be in a position to authorize "
                    "deleting anything in it.")
            # 🚨 AND THE ARM THAT KEEPS THIS FROM BEING A TRAPDOOR, DERIVED FROM THE LANES.
            if not push_derivation_trusted:
                problems.append(
                    f"{where}.retention is `out-of-estate` and the push-target derivation over "
                    + " / ".join(PUBLISHING_WORKFLOWS) + " could not be trusted (it did not even "
                    f"derive `{LANE_REGISTRY}`, the registry this lane locks). This rule is "
                    "allowed only because a host this fleet PUSHES to can be refused it; with the "
                    "derivation broken, that refusal cannot be made, so the rule is refused "
                    "instead. Fix the derivation.")
            elif host == LANE_REGISTRY or host in push_targets:
                problems.append(
                    f"{where}.retention is `out-of-estate`, and this fleet PUSHES its own images "
                    f"to `{host}` — derived from " + " and ".join(PUBLISHING_WORKFLOWS)
                    + ", not from this record. A store our own lanes publish into is not an estate "
                    "whose retention is somebody else's to state; that is exactly the trapdoor out "
                    "of `nothing-deletes` this rule may not open. Say what keeps them.")
            out_of_estate.append(
                (host, estate_value.strip() if isinstance(estate_value, str) else ""))
            continue

        if rule == "derived-protected-set":
            axes = ((retention.get("protectedSet") or {}).get("axes")
                    if isinstance(retention.get("protectedSet"), dict) else None)
            if not isinstance(axes, list) or not axes:
                problems.append(
                    f"{where}.retention is `derived-protected-set` and names no "
                    "`protectedSet.axes`. A cleanup that deletes the complement of a set nobody "
                    "wrote down deletes the complement of nothing.")
                continue
            for position, axis in enumerate(axes):
                if not isinstance(axis, dict):
                    problems.append(f"{where}.retention.protectedSet.axes[{position}] is not an object.")
                    continue
                for required in ("axis", "derivedFrom"):
                    if not str(axis.get(required, "")).strip():
                        problems.append(f"{where}.retention.protectedSet.axes[{position}] has no "
                                        f"`{required}`.")
                if axis.get("onIncomplete") != "refuse":
                    problems.append(
                        f"{where}.retention.protectedSet.axes[{position}] declares "
                        f"`onIncomplete: {axis.get('onIncomplete')!r}`. On a registry with no lock "
                        "the ONLY safe answer is `refuse`: an incomplete derivation there does not "
                        "protect less, it DELETES what it could not see, in the same act.")
            # 🚨 AND THE CLEANUP IS NAMED, then held to the SAME enumeration `nothing-deletes` is
            # (MeshWeaver#7530). Moving off `nothing-deletes` must not move off the chart, ACL and
            # sweep arms: the day a cleanup exists is the day a SECOND, unnamed deleter matters
            # most, so this rule falls through to them rather than `continue`-ing past them. What
            # it adds is the one deleter it accepts — `cleanup.kind` — and every `present: true`
            # row must be either that job or a `maintenance.<key>` timer the chart re-derives.
            cleanup_kind = check_named_cleanup(where, retention, problems)
            if cleanup_kind is None:
                continue

        # The enumeration, and then the chart it was derived from — for `nothing-deletes`, and for
        # a `derived-protected-set` whose cleanup is named (above).
        deleters = retention.get("deleters")
        if not isinstance(deleters, list) or not deleters:
            problems.append(
                f"{where}.retention is `{rule}` and enumerates no `deleters`. The claim "
                "IS the enumeration: without one, 'nothing deletes' (or 'only the named cleanup "
                "deletes') and 'nobody looked' are the same sentence.")
            continue
        if rule == "derived-protected-set":
            check_deleters_name_the_cleanup(where, retention, deleters, cleanup_kind, problems)
        present = 0
        unverified: list[str] = []
        for position, deleter in enumerate(deleters):
            if not isinstance(deleter, dict):
                problems.append(f"{where}.retention.deleters[{position}] is not an object.")
                continue
            for required in ("mechanism", "verdict"):
                if not str(deleter.get(required, "")).strip():
                    problems.append(f"{where}.retention.deleters[{position}] has no `{required}`.")
            state = deleter.get("present")
            # 🚨 THREE STATES, NOT TWO (#4315 review). `present: false` used to carry BOTH "measured,
            # and it is not there" and "nobody could look" — and the second is the one that matters:
            # `cr.meshweaver.cloud`'s storage account is provisioned outside this chart, so whether a
            # blob LIFECYCLE POLICY deletes referenced layers cannot be read from any committed file.
            # Filing that as `false` let the declaration read as fully measured over an open unknown,
            # which is precisely the "not-checked spelled as clean" confusion this family is made of.
            if state == UNVERIFIED:
                if not str(deleter.get("verifiedBy", "")).strip():
                    problems.append(
                        f"{where}.retention.deleters[{position}] is `{UNVERIFIED}` and names no "
                        "`verifiedBy`. An unknown with no stated way to answer it is indistinguishable "
                        "from one nobody intends to answer.")
                unverified.append(str(deleter.get("mechanism", f"[{position}]")))
            elif not isinstance(state, bool):
                problems.append(
                    f"{where}.retention.deleters[{position}].present is {state!r}; expected true, "
                    f"false or {UNVERIFIED!r}. Every `is True` reader in this file treats another "
                    "string or a null as absent, so a typed quote mark would silently move a "
                    "mechanism out of the enumeration.")
            elif state:
                present += 1
        if deleters and present == 0:
            problems.append(
                f"{where}.retention.deleters lists {len(deleters)} mechanism(s) and NOT ONE is "
                "`present: true`. An enumeration in which nothing is present is an enumeration "
                "that inspected nothing, and it reads exactly like a clean one — the confusion "
                "#3438 is made of. `cr.meshweaver.cloud` has one: `maintenance.uploadpurging`.")

        # 🚨 AND THE UNKNOWN HAS TO BLOCK SOMETHING, or naming it is decoration. It cannot usefully
        # block the GATE — a check that is red until somebody reads an Azure storage account is a
        # check nobody reads, which this file learned on 2026-09-07 over a trailing newline, and it
        # would sit on `pause.reEnableWhen` besides. What it blocks is the ACT: `cleanupAuthorized`
        # is the record's own statement that a cleanup here would be safe, and it may not be `true`
        # while any mechanism is unverified. The day somebody writes the cleanup, this is what
        # refuses — naming the row that is still open.
        authorized = retention.get("cleanupAuthorized")
        if not isinstance(authorized, bool):
            problems.append(
                f"{where}.retention is `{rule}` and declares "
                f"`cleanupAuthorized: {authorized!r}`, which is not a boolean. It must state, "
                "explicitly, whether this enumeration is complete enough to authorize deleting "
                "anything — an absent field would default to whatever the next reader assumes.")
        elif authorized and unverified:
            problems.append(
                f"{where}.retention declares `cleanupAuthorized: true` while "
                f"{len(unverified)} mechanism(s) are `{UNVERIFIED}`: {', '.join(unverified)}. "
                "On a registry with NO LOCK the derivation is the whole of the protection, so a "
                "deleter nobody has ruled out is a deleter that may be running beside the cleanup. "
                "Answer it — each row names its `verifiedBy` — or leave the authorization false.")

        unverified_by_host[host] = unverified

        chart = str(retention.get("chart", "")).strip()
        if not chart:
            problems.append(
                f"{where}.retention is `{rule}` and names no `chart`. Without the "
                "committed source the claim was derived from, this gate can only re-read the "
                "claim — and a claim that checks itself passes on the day it stops being true.")
            continue
        chart_repo = str(retention.get("chartRepository", "")).strip()
        if chart_repo and not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", chart_repo):
            problems.append(f"{where}.retention.chartRepository is {chart_repo!r}, which is not an "
                            "`owner/name`. The chart's home has to be a repository someone can check out.")
            continue
        if chart_repo and chart_root is None:
            # The sweep for executed deletions below still covers THIS repository.
            charts_elsewhere.append(f"{host}: `{chart}` in {chart_repo}")
            declaring_nothing_deletes.append(host)
            continue
        chart_base = Path(chart_root) if chart_repo else Path(root)
        chart_dir = chart_base / chart
        if not chart_dir.is_dir():
            problems.append(f"{where}.retention.chart names {chart!r}, which is not a directory in "
                            + (f"the {chart_repo} checkout at {chart_root}" if chart_repo else "this repository")
                            + ". A record pointing at a moved chart checks nothing.")
            continue
        charts_checked += 1
        if chart_repo:
            external_chart_swept = chart_repo

        # (a) no Job or CronJob — a blob GC would be one, and it is the deletion that never returns —
        # except the ONE Job a `derived-protected-set` record attributes to its named cleanup.
        jobs = governed_jobs(retention, cleanup_kind if rule == "derived-protected-set" else None)
        jobs_seen: set[str] = set()
        for rendered in sorted(chart_dir.rglob("*.yaml")) + sorted(chart_dir.rglob("*.yml")):
            relative = str(rendered.relative_to(chart_base))
            body = rendered.read_text(encoding="utf-8")
            for number, line in enumerate(body.splitlines(), 1):
                if line.strip().startswith("#"):
                    continue
                kind_match = re.match(r'^\s*kind:\s*"?(Job|CronJob)"?\s*$', line)
                if kind_match and relative in jobs and kind_match.group(1) == "Job":
                    jobs_seen.add(relative)
                    problems.extend(governed_job_shape(where, relative, body, chart_dir))
                    continue
                if kind_match:
                    problems.append(
                        f"{rendered.relative_to(chart_base)}:{number} renders a "
                        f"{line.split(':', 1)[1].strip()} under {host}'s chart, and the record "
                        "says nothing deletes there. A scheduled job beside a registry is how a "
                        "`registry garbage-collect` arrives. Re-derive "
                        f"`{ROSTER_PATH}` → `registries.{host}.retention.deleters` in THIS diff.")
        # 🚨 ORDER: the record lands FIRST (core), the chart Job second (its own repository), so a
        # declared Job this chart does not render yet is PRINTED, never red — red would hold every
        # pull request of the chart's repository until the one that adds it merged. It accepts
        # nothing meanwhile: its sites are registered only once the Job is rendered, and from then
        # on a site the sweep no longer finds IS red (below).
        for missing in sorted(set(jobs) - jobs_seen):
            pending_jobs.append(f"{host}: chart Job `{missing}` is declared and NOT rendered by "
                                "this chart — accepted nowhere until it is.")
        for job in sorted(jobs_seen):
            for site in jobs[job]["sites"]:
                accepted_gc_sites[(chart_repo + ":" if chart_repo else "") + site] = host

        # (b) the maintenance stanza still says what the record says it says.
        found, stanza_problems = maintenance_stanza(chart_dir)
        problems.extend(stanza_problems)
        declared = retention.get("maintenance")
        if not isinstance(declared, dict):
            problems.append(
                f"{where}.retention declares no `maintenance` map. `maintenance:` is the ONE place "
                "in a distribution configuration where something deletes on a timer, so an "
                "undeclared stanza is the arm of this gate that would matter most.")
        elif set(declared) != set(found):
            problems.append(
                f"{where}: the chart's `maintenance:` stanza carries {sorted(found) or 'nothing'} "
                f"and the record declares {sorted(declared)}. Every key there is a timer that can "
                "delete; one the record has not seen is exactly the deletion nobody can name.")
        else:
            for key, age in sorted(declared.items()):
                if str(age) != found.get(key, ""):
                    problems.append(
                        f"{where}: `maintenance.{key}` retains for {found.get(key) or '<no age>'} "
                        f"in the chart and {age!r} in the record. A window that moved without the "
                        "record moving is a deletion nobody decided.")

        # (c) the ACL — the ONLY evidence behind the "a non-publisher account cannot delete" verdict.
        # The record names the token its match must carry, so the check cannot silently inspect
        # nothing when the ACL moves or is templated differently.
        principal = str(retention.get("deleteGrantedTo", "")).strip()
        if not principal:
            problems.append(
                f"{where}.retention names no `deleteGrantedTo`. One row of this enumeration rests "
                "entirely on the registry's ACL — change the rule that carries the `delete` action "
                "to match every account and the verdict becomes false with every other arm still "
                "green — so the record has to say which principal that rule may name.")
        else:
            grants, rules_seen = acl_delete_grants(chart_dir)
            acl_rules_checked += rules_seen
            if rules_seen == 0:
                problems.append(
                    f"{where}.retention names `deleteGrantedTo: {principal!r}` and ZERO ACL rules "
                    f"were found under {chart}. An ACL that cannot be located is not an ACL that "
                    "grants nothing — the check inspected nothing while reporting success.")
            for template, number, match_line in grants:
                if principal not in match_line:
                    problems.append(
                        f"{Path(template).relative_to(chart_base)}:{number} grants the `delete` "
                        f"action to `{match_line}`, which does not name {principal!r}. "
                        f"`registries.{host}` records that only the publisher may delete, and that "
                        "verdict is this ACL and nothing else — an installation holding an instance "
                        "key would now be able to delete a manifest a live portal pins.")

        declaring_nothing_deletes.append(host)

    # (c) Nothing anywhere executes a deletion against a registry. ONE sweep, after the loop: it
    # reads the whole repository, so running it per host would re-read every file and — worse —
    # leave the printed denominator describing whichever host happened to be last.
    #
    # 🚨 AND THE CHART'S HOME TOO. When a record names a `chartRepository` and this run re-derived
    # that chart from `chart_root`, a `registry garbage-collect` in THAT repository's scripts or
    # workflows invalidates `nothing-deletes` exactly as one here would. Sweeping core alone would
    # re-derive the templates there and stay blind to everything executable beside them (#7127
    # review). Each root's denominator is printed on its own line.
    swept_files = swept_skipped = 0
    sweep_coverage: list[str] = []
    if declaring_nothing_deletes:
        sweep_roots: list[tuple[str, str]] = [(root, "")]
        if external_chart_swept and chart_root is not None \
                and Path(chart_root).resolve() != Path(root).resolve():
            sweep_roots.append((chart_root, f"{external_chart_swept}:"))
        hits = []
        for sweep_root, prefix in sweep_roots:
            root_hits, root_files, root_skipped = sweep_for_deleters(sweep_root)
            hits.extend((prefix + hit_path, number, description, line)
                        for hit_path, number, description, line in root_hits)
            swept_files += root_files
            swept_skipped += root_skipped
            sweep_coverage.append(f"{prefix.rstrip(':') or 'this repository'} "
                                  f"({root_files} swept, {root_skipped} skipped)")
        # `hits` is already aggregated over every swept checkout, so this loop runs ONCE;
        # `gc_sites_hit` is initialized with the other per-run state above (#8080 review).
        for hit_path, number, description, line in hits:
            if description == GC_SWEEP_DESCRIPTION and hit_path in accepted_gc_sites:
                gc_sites_hit.add(hit_path)
                continue
            problems.append(
                f"{hit_path}:{number} executes {description} — `{line}` — while "
                f"{', '.join(declaring_nothing_deletes)} record(s) every deleter (nothing, or only "
                "a named cleanup outside this repository). Whichever "
                "registry that command addresses, the enumeration has to name it and say what "
                "protects what it can reach, in THIS diff. "
                "Doc/Architecture/FleetRegistryRetention.")

    for site in sorted(set(accepted_gc_sites) - gc_sites_hit):
        problems.append(
            f"{site} is listed as a `garbage-collect` site of {accepted_gc_sites[site]}'s named "
            "cleanup and the sweep found no such line there. A stale site is an acceptance waiting "
            "for the next, unnamed collect — drop it from `sites`.")
    for line in pending_jobs:
        print(f"  {line}")
    if accepted_gc_sites:
        print(f"  blob garbage-collect accepted at {len(gc_sites_hit)} named site(s), as the named "
              "cleanup's own Job inside a read-only window under its lease.")

    # 🚨 THE DENOMINATOR, printed whatever the verdict. "No deleter found" and "nothing was swept"
    # are the same output without it, and that is the confusion this whole family is made of.
    print(publication_denominator)
    print(f"registry retention: {len(registries)} registry(ies) declared "
          f"({', '.join(sorted(registries))}); {charts_checked} chart(s) re-derived; "
          f"{acl_rules_checked} ACL rule(s) read; "
          f"{swept_files} executable file(s) swept for a deleter, {swept_skipped} skipped "
          "(this script, which carries every pattern as a literal, and the ACR record, whose job "
          "is to name deleters).")
    if sweep_coverage:
        print(f"  deleter sweep per checkout: {'; '.join(sweep_coverage)}")
    # 🚨 PRINTED WHATEVER THE VERDICT, and NOT only when the list is empty. A green run over an
    # enumeration with an open row must not read as a fully measured one — that is the same
    # not-checked-spelled-as-clean confusion one level down (#4315 review).
    # 🚨 ALSO PRINTED WHATEVER THE VERDICT. An `out-of-estate` host is one this record deliberately
    # says NOTHING about, and a green run must not read as a measurement of it. The same reasoning
    # as the UNVERIFIED lines below: "not ours to answer" and "clean" are different sentences.
    # 🚨 PRINTED WHATEVER THE VERDICT: a chart this run did not re-derive is not a chart that agrees.
    for line in charts_elsewhere:
        print(f"  {line}: chart NOT re-derived on this run — it lives in another repository, whose "
              "Chart Gate re-derives it against this record (--check-registry-retention <core> "
              "--chart-root <its checkout>).")
    for host, estate in sorted(out_of_estate):
        print(f"  {host}: OUT OF ESTATE — what deletes there is decided by "
              f"{estate or '<unnamed>'}; "
              "this record measures nothing about it, this lane locks nothing in it, and no "
              "cleanup is authorized here.")
    for host in sorted(unverified_by_host):
        open_rows = unverified_by_host[host]
        print(f"  {host}: {len(open_rows)} mechanism(s) UNVERIFIED"
              + (f" — {', '.join(open_rows)}" if open_rows else "")
              + ("; no cleanup may be authorized here while that stands" if open_rows else ""))
    for problem in problems:
        print(f"::error::{problem}")
    if problems:
        return 1
    print("  every declared registry says what deletes from it, the pairing with its disposition "
          "holds, and an enumeration (`nothing-deletes`, or a `derived-protected-set` naming its "
          "cleanup) names at least one mechanism that IS present — so it inspected something — "
          "while an UNVERIFIED one is counted apart from a measured absence and keeps "
          "`cleanupAuthorized` false; under `derived-protected-set` every present deleter is the "
          "named cleanup or a declared `maintenance.<key>` timer.")
    print(f"  {charts_checked} committed chart(s) still agree: no Job or CronJob beside the registry, the "
          "`maintenance:` stanza carries exactly the declared keys and windows, every ACL rule "
          "granting `delete` still names the declared principal, and no executable line anywhere "
          "runs a deletion against a registry.")
    print("  and every registry this fleet PUSHES to is accounted for by the table — derived from "
          "the publishing lanes rather than re-read from the record, which is the half that was "
          "missing while `ghcr.io` read 'never published by this fleet' (#4323).")
    return 0


def describe_purge_file(path: str) -> int:
    """Print, as JSON, what the `cmd:` steps of ONE recorded-or-live task definition actually are.

    🚨 ONE PARSER FOR BOTH SIDES. `acr-retention-tasks.sh` used to grep the live YAML for
    `--include-locked` and for `--filter '…'`, and a grep is defeated by the shell's own quoting:
    `--include-"locked"` executes as `--include-locked` and matches no search for that string. The
    tokenizer above is the only thing in this repository that reads a purge step correctly, so the
    shell asks it rather than keeping a second, weaker copy."""
    print(json.dumps(purge_file_description(path)))
    return 0


def purge_file_description(path: str) -> dict:
    """What `--describe-purge-file` prints, as a value."""
    text = Path(path).read_text(encoding="utf-8")
    steps = [line for line in text.splitlines() if re.match(r"^\s*-\s+cmd:", line)]
    described = []
    for step in steps:
        invocations, parse_error = purge_invocations(step)
        for tokens in invocations:
            filters, filter_error = filter_values(tokens)
            described.append({
                # Every spelling (`--filter V`, `--filter=V`, `-f V`, `-fV`) — one reader.
                "filters": sorted(filters),
                "filterError": filter_error or None,
                # Fail-closed: an unreadable `--include-locked` is reported as ON.
                "includeLocked": include_locked_value(tokens)[0],
                "untagged": bool_flag_value(tokens, "--untagged")[0],
                "ago": option_value(tokens, "--ago")[1],
                "keep": option_value(tokens, "--keep")[1],
                "dryRun": dry_run_value(tokens)[0],
                "dryRunError": dry_run_value(tokens)[1] or None,
            })
        if not invocations:
            described.append({"notAPurge": step.strip()[:160],
                              "parseError": parse_error or None})
    return {"steps": len(steps), "purges": described}


def declared_drift_problems(live: dict, recorded: dict, task: str) -> tuple[list[str], list[str]]:
    """(problems, notes) for a task whose drift `tasks.json` DECLARES (`recordAheadOfRegistry`).
    `live` and `recorded` are `purge_file_description` outputs. Pure.

    🚨 A DECLARATION EXCUSES THE WINDOW AND THE TAG FILTERS MOVING, NEVER THE TASK BECOMING
    SOMETHING ELSE. Keyed on the task NAME alone, the exemption would pass a live definition that
    gained `--include-locked` (which deletes every manifest the lock protects), reached a repository
    nobody decided to purge, or stopped being an `acr purge` at all. So the LIVE steps are held to
    the invariants the declaration is not about.

    🚨 THE REPOSITORY HALF IS NEVER EXCUSED; THE TAG HALF MAY BE. The tag half is how the record
    keeps tags protected by NAME — release channels, the arming marker, official versions — out of
    reach (MeshWeaver#3438), so a declared record may narrow it ahead of the registry; the record's
    own check (`--check-retention-record`) holds that narrowing to every name-protected tag on every
    pull request. Until #3438 this compared WHOLE filters, so narrowing a tag half was reported as
    "purges a different set of repositories", which it is not. The difference is still printed."""
    problems: list[str] = []
    notes: list[str] = []
    if live.get("steps", 0) == 0 or not live.get("purges"):
        problems.append(f"the LIVE definition of {task!r} has no `cmd:` step, so the declared drift "
                        "excused a task that no longer purges anything.")
    for purge in live.get("purges", []):
        if purge.get("notAPurge") is not None:
            problems.append(f"the LIVE definition of {task!r} has a `cmd:` step that is not an "
                            f"acr purge: {purge['notAPurge']}")
        if purge.get("parseError"):
            problems.append(f"a LIVE step of {task!r} could not be tokenized: {purge['parseError']}")
        if purge.get("filterError"):
            problems.append(f"a LIVE filter of {task!r} could not be read: {purge['filterError']}")
        if purge.get("includeLocked"):
            problems.append(
                f"the LIVE definition of {task!r} passes --include-locked. That flag DELETES LOCKED "
                "MANIFESTS — the entire protection the lock job provides. A recordAheadOfRegistry "
                "declaration is about the retention WINDOW and does not excuse it.")
    for purge in recorded.get("purges", []):
        if purge.get("filterError"):
            problems.append(f"a RECORDED filter of {task!r} could not be read: {purge['filterError']}")

    def filters(description: dict) -> list[str]:
        return sorted(f for p in description.get("purges", []) for f in p.get("filters", []))

    def repositories(description: dict) -> list[str]:
        return sorted({f.partition(":")[0] for f in filters(description)})

    if repositories(live) != repositories(recorded):
        problems.append(
            f"the LIVE definition of {task!r} purges a different set of repositories than the "
            "record does. A recordAheadOfRegistry declaration covers the WINDOW and the TAG "
            f"filters, not WHICH repositories are purged. live: {repositories(live)} "
            f"recorded: {repositories(recorded)}")
    elif filters(live) != filters(recorded):
        notes.append(f"{task}: tag filters differ (declared, `apply` closes it): live "
                     f"{filters(live)} recorded {filters(recorded)}")
    return problems, notes


def declared_drift(live_path: str, recorded_path: str, task: str) -> int:
    problems, notes = declared_drift_problems(purge_file_description(live_path),
                                              purge_file_description(recorded_path), task)
    for note in notes:
        print(f"  {note}")
    for problem in problems:
        print(f"::error::{problem}")
    return 1 if problems else 0


# ── Self-test: both arms, offline ──────────────────────────────────────────────────────────────

FIXTURE_WORKFLOW = """
name: fixture
env:
  MW_PLATFORM_REF: bbcb22f256240c7132fea1e56c7df3f97564e648
  MW_TEST_DIGEST: sha256:df19f10afc1f807441b403eb0dfa4b8645d5187b830f77ad080def7fc65b391f
  MW_PORTAL_DIGEST: sha256:dab2a7b3a7e1523d7d728d6a9a397abef5f98b0e1e0ff8f02395a433bdedf97d
jobs:
  a:
    steps:
      - env:
          BAKE_IMAGE: meshweaver.azurecr.io/mw-plugin-test@${{ env.MW_TEST_DIGEST }}
          MW_PORTAL_IMAGE: ${{ format('meshweaver.azurecr.io/memex-portal-ai@{0}', env.MW_PORTAL_DIGEST) }}
        run: echo hi
"""

FIXTURE_MALFORMED = """
env:
  MW_TEST_DIGEST: sha256:PLACEHOLDER
  TESTER_IMAGE: meshweaver.azurecr.io/mw-plugin-test
"""

FIXTURE_UNCLASSIFIED = """
env:
  SOMETHING_DIGEST: sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
"""

FIXTURE_OVERLAY = """
config:
  memex_portal:
    Hosting__Deployment: "memex-cloud"
ingress:
  enabled: true
  host: "memex.example.cloud"
portal:
  image: "meshweaver.azurecr.io/memex-portal-ai:3.0.0-ci.7926"
migration:
  image: meshweaver.azurecr.io/memex-migration:3.0.0-ci.7926
watcher:
  image: meshweaver.azurecr.io/memex-log-watcher:latest
templated:
  image: "meshweaver.azurecr.io/memex-portal-ai:{{ .Values.tag }}"
whisper:
  image:
    repository: meshweaver.azurecr.io/whisper-swiss-german
    tag: "1.7.4"
    pullPolicy: IfNotPresent
other:
  image:
    repository: meshweaver.azurecr.io/hosting-operator
  notATag: 9
"""


class FakeRegistry(Registry):
    """The registry, as a dict — so every arm can be falsified with no network and no credential."""

    def __init__(self, manifests: dict[str, list[Manifest]],
                 tags: dict[tuple[str, str], tuple[str | None, str]],
                 repo_error: str | None = None,
                 locked_tags: set[tuple[str, str]] | None = None,
                 tag_list_error: str | None = None,
                 children: dict[tuple[str, str], list[str]] | None = None,
                 children_error: str | None = None) -> None:
        super().__init__("fake")
        self._manifests = manifests
        self._tags = tags
        self._repo_error = repo_error
        self.locked_tags = set(locked_tags or set())
        self.tag_list_error = tag_list_error
        self.tag_writes: list[tuple[str, str, bool]] = []
        self._children = children if children is not None else dict(FAKE_CHILDREN)
        self.children_error = children_error
        self.writes: list[tuple[str, str, bool]] = []
        # Whether a write actually MOVES the attribute. Default true (a healthy registry); an arm
        # sets it false to drive the "exit 0, nothing changed" case the read-back must catch.
        self.writes_take = True
        # Set to a message to make the read-back INDETERMINATE — which must not confirm a lock.
        # It silences BOTH read-back paths, the batched listing and the per-item read.
        self.read_back_error: str | None = None
        # Make ONLY the batched read-back listing fail, leaving the per-item read healthy — the
        # fallback the listing must fall through to rather than read as a verdict (ARM 37).
        self.listing_read_back_error: str | None = None
        # Make the batched listing OMIT these keys (digest or tag name) — the shape of a listing
        # that answered and did not mention the item, which is not a confirmation either.
        self.listing_omits: set[str] = set()
        # Call counters, so ARM 37 can assert which read-back path decided.
        self.listing_reads: list[str] = []
        self.item_reads: list[str] = []
        # Set to make every lock WRITE refused with this message (the missing-role case).
        self.write_refusal: str | None = None

    def control_probe(self) -> None:
        return None

    def repositories(self):
        if self._repo_error:
            return None, self._repo_error
        return sorted(self._manifests), ""

    def manifests(self, acr_repo: str):
        return list(self._manifests.get(acr_repo, [])), ""

    def resolve_tag(self, acr_repo: str, tag: str):
        return self._tags.get((acr_repo, tag), (None, "absent"))

    def set_delete_enabled(self, acr_repo: str, digest: str, enabled: bool):
        self.writes.append((acr_repo, digest, enabled))
        if self.write_refusal:
            return False, self.write_refusal
        if not self.writes_take:
            # The sabotage this fixture exists to express: `az` exits 0 and the attribute does not
            # move. Nothing about the WRITE distinguishes it from a real one.
            return True, ""
        for manifests in self._manifests.values():
            for manifest in manifests:
                if manifest.acr_repo == acr_repo and manifest.digest == digest:
                    manifest.delete_enabled = enabled
        return True, ""

    def read_back_manifests(self, acr_repo: str):
        self.listing_reads.append(acr_repo)
        if self.read_back_error or self.listing_read_back_error:
            return None, self.read_back_error or self.listing_read_back_error
        return [m for m in self._manifests.get(acr_repo, [])
                if m.digest not in self.listing_omits], ""

    def read_back_tags(self, acr_repo: str):
        self.listing_reads.append(acr_repo)
        if self.read_back_error or self.listing_read_back_error:
            return None, self.read_back_error or self.listing_read_back_error
        listed, error = self.tags(acr_repo)
        if listed is None:
            return None, error
        return [t for t in listed if t.name not in self.listing_omits], ""

    def read_delete_enabled(self, acr_repo: str, digest: str):
        self.item_reads.append(digest)
        if self.read_back_error:
            return None, self.read_back_error
        for manifests in self._manifests.values():
            for manifest in manifests:
                if manifest.acr_repo == acr_repo and manifest.digest == digest:
                    return manifest.delete_enabled, ""
        return None, "INDETERMINATE: not in the fixture inventory"

    # -- the TAG half, which carries its own lock attribute -------------------------------------

    def tags(self, acr_repo: str):
        if self.tag_list_error:
            return None, self.tag_list_error
        return [Tag(acr_repo, name, manifest.digest, (acr_repo, name) not in self.locked_tags)
                for manifest in self._manifests.get(acr_repo, [])
                for name in manifest.tags], ""

    def index_children(self, acr_repo: str, digest: str):
        if self.children_error:
            return None, self.children_error
        return list(self._children.get((acr_repo, digest), [])), ""

    def set_tag_delete_enabled(self, acr_repo: str, tag: str, enabled: bool):
        self.tag_writes.append((acr_repo, tag, enabled))
        if self.write_refusal:
            return False, self.write_refusal
        if not self.writes_take:
            return True, ""
        if enabled:
            self.locked_tags.discard((acr_repo, tag))
        else:
            self.locked_tags.add((acr_repo, tag))
        return True, ""

    def read_tag_delete_enabled(self, acr_repo: str, tag: str):
        self.item_reads.append(tag)
        if self.read_back_error:
            return None, self.read_back_error
        if not any(name == tag for manifest in self._manifests.get(acr_repo, [])
                   for name in manifest.tags):
            return None, "INDETERMINATE: not in the fixture inventory"
        return (acr_repo, tag) not in self.locked_tags, ""


TESTER = "sha256:df19f10afc1f807441b403eb0dfa4b8645d5187b830f77ad080def7fc65b391f"
PORTAL = "sha256:dab2a7b3a7e1523d7d728d6a9a397abef5f98b0e1e0ff8f02395a433bdedf97d"
OVERLAY_PORTAL = "sha256:" + "c" * 64
OVERLAY_MIGRATION = "sha256:" + "d" * 64
WHISPER = "sha256:" + "e" * 64
STALE = "sha256:" + "f" * 64


def _scan1(gh_repo: str, text: str):
    scan = consistency.RepoScan(gh_repo=gh_repo)
    sites, lanes, malformed, platform_set, platform_refs = consistency.extract("ci.yml", text)
    scan.workflows = 1
    scan.sites.extend(sites)
    scan.malformed.extend(malformed)
    return scan


def _scan2(gh_repo: str, text: str, where: str = "deployments/aks/x/values.x.yaml",
           registry: str = "meshweaver") -> OverlayScan:
    scan = OverlayScan(gh_repo=gh_repo, files=1)
    pins, floating = extract_overlay_pins(text, registry)
    scan.pins = [(repo, tag, where) for repo, tag in pins]
    scan.floating = [(repo, tag, where) for repo, tag in floating]
    scan.instances = [(ident, host, where) for ident, host in extract_overlay_instances(text)]
    scan.overlay_paths = [where] if is_overlay_path(where) else []
    if is_overlay_path(where) and (marker := declared_not_installed(text)) is not None:
        scan.not_installed = [(where, marker)]
    # Mirrors both production scanners — ARM 29 compares the call lists, and an out-of-scope arm
    # driven over a harness that never extracts a foreign pin would be about nothing.
    scan.foreign = [(host, repo, tag, where)
                    for host, repo, tag in extract_foreign_pins(text, registry)]
    return scan


# One overlay, in the shape every real one has: it pins its images AND names the installation it
# configures, with the ingress host that answers /api/version.
FIXTURE_OVERLAY_INSTANCE = """
config:
  memex_portal:
    Hosting__Deployment: "memex"
portal:
  image: "meshweaver.azurecr.io/memex-portal-ai:3.0.0-ci.7926"
memex_migration:
  image: "meshweaver.azurecr.io/memex-migration:3.0.0-ci.7926"
ingress:
  enabled: true
  host: "memex.example.cloud"
"""

# 🚨 THE REAL SHAPE, taken from Systemorph/Memex deployments/aks/build/values.build.public.yaml on
# 2026-09-13: a LIVE installation whose images are pinned in the fleet's own registry rather than
# in the ACR this lane locks. The overlay pins two images; the ACR-scoped extractor sees ZERO.
FIXTURE_OVERLAY_FOREIGN = """
config:
  memex_portal:
    Hosting__Deployment: "build"
portal:
  image: "cr.meshweaver.cloud/memex-portal-ai:3.0.0-ci.8411"
migration:
  image: "cr.meshweaver.cloud/memex-migration:3.0.0-ci.8411"
ingress:
  enabled: true
  host: "build.example.cloud"
"""

INDEX = "application/vnd.oci.image.index.v1+json"
RUNNING = "sha256:" + "a" * 64          # the set the installation is actually running
RUNNING_TWIN = "sha256:" + "b" * 64     # its migration twin, same core commit
RUNNING_COMMIT = "1234567" + "0" * 33
# The platform manifests under the running index — untagged, as buildx leaves them once the
# `staging-…-linux-x64` tags age out of the same purge step.
RUNNING_AMD64 = "sha256:" + "1a" * 32
RUNNING_ARM64 = "sha256:" + "2b" * 32
FAKE_CHILDREN = {("memex-portal-ai", RUNNING): [RUNNING_AMD64, RUNNING_ARM64]}


def _inventory(locked: set[tuple[str, str]] | None = None,
               extra: list[Manifest] | None = None) -> dict[str, list[Manifest]]:
    locked = locked or set()

    def make(acr_repo: str, digest: str, tags: list[str], media_type: str = "") -> Manifest:
        return Manifest(acr_repo, digest, (acr_repo, digest) not in locked, True, tags, media_type)

    short = RUNNING_COMMIT[:7]
    inventory = {
        "mw-plugin-test": [make("mw-plugin-test", TESTER, ["3.0.0-ci.7917"])],
        "memex-portal-ai": [make("memex-portal-ai", PORTAL, ["3.0.0-ci.7917"]),
                            make("memex-portal-ai", OVERLAY_PORTAL, ["3.0.0-ci.7926"]),
                            # What the installation is RUNNING: a set the overlay does NOT pin,
                            # reachable only from the instance's own answer. This is Memex#219's
                            # third shape as a fixture — memex-cloud on 3.0.0-ci.8399 while its
                            # committed pin still read 8372.
                            make("memex-portal-ai", RUNNING,
                                 ["3.0.0-ci.9999", short, f"staging-{short}-4242"], INDEX),
                            make("memex-portal-ai", RUNNING_AMD64, []),
                            make("memex-portal-ai", RUNNING_ARM64, [])],
        "memex-migration": [make("memex-migration", OVERLAY_MIGRATION, ["3.0.0-ci.7926"]),
                            make("memex-migration", RUNNING_TWIN,
                                 ["3.0.0-ci.9999", f"{short}-pabcdef1"])],
        "whisper-swiss-german": [make("whisper-swiss-german", WHISPER, ["1.7.4"])],
    }
    for manifest in extra or []:
        inventory.setdefault(manifest.acr_repo, []).append(manifest)
    return inventory


FAKE_TAGS = {
    ("memex-portal-ai", "3.0.0-ci.7926"): (OVERLAY_PORTAL, ""),
    ("memex-migration", "3.0.0-ci.7926"): (OVERLAY_MIGRATION, ""),
    ("whisper-swiss-german", "1.7.4"): (WHISPER, ""),
}


def _answers(commit: str | None = RUNNING_COMMIT, error: str = ""):
    """A stand-in for `/api/version`. `error` drives the installation that will not answer."""
    def probe(_host: str):
        return (commit, "3.0.0+" + (commit or ""), error)
    return probe


def _drive(axis1, axis2, registry: FakeRegistry, apply: bool = True,
           release_enabled: bool = False,
           roster: dict[str, tuple[str, str, str]] | None = None,
           probe=None,
           dispositions: dict[str, tuple[str, str]] | None = None,
           publications_root: str | None = None,
           repositories: dict[str, str] | None = None,
           # The derived push targets, taken as a PARAMETER for the same reason the scanners and
           # the roster are: the harness drives no repository tree. ARM 36 supplies it explicitly.
           pushed_to: set[str] | None = None,
           ) -> tuple[Plan, list[str], FakeRegistry]:
    """The SAME sequence `run()` performs, minus the report — so the self-test falsifies the real
    decision path rather than a paraphrase of it. Its per-lock chatter is swallowed; the assertions
    read `registry.writes` / `registry.tag_writes`, which is what would actually reach the registry.

    🚨 THIS MUST STAY IN STEP WITH `run()`. A harness that drives a subset of the decision path is a
    guard whose subject moved and whose roots did not — the arms keep passing while the thing they
    describe is no longer what runs. `--self-test` asserts the two agree (ARM: harness parity)."""
    with contextlib.redirect_stdout(io.StringIO()):
        inventory, inventory_errors = read_inventory(registry)
        plan = build_plan(axis1, axis2)
        plan.blockers.extend(extractor_control())
        # 🚨 NO SKIP DEFAULT. An arm that is inert unless a test opts in is an arm that is inert in
        # every OTHER arm, and this one exists precisely so a repository cannot slip through
        # unread. So the default DECLARES the fixture's own repositories — the arm runs in every
        # arm above and passes — and ARM 35 drives the missing and the stale case explicitly.
        plan.blockers.extend(check_repository_roster(
            axis2,
            repositories if repositories is not None
            else {scan.gh_repo: "fixture" for scan in axis2 if scan.files and not scan.unreadable}))
        # 🚨 THE STALE DIRECTION ON THE REGISTRY TABLE, DRIVEN IN EVERY ARM. Same reasoning as the
        # repository roster above: an arm that is inert unless a test opts in is inert everywhere
        # else, which is how a declaration about a deleted registry validated green for six days.
        plan.blockers.extend(check_registry_roster(
            referenced={host for host, _repo, _tag, _where in plan.foreign_references},
            declared=dispositions or {},
            publishes=set(read_registry_publications(publications_root))
            if publications_root else set(),
            pushed_to=pushed_to or set(),
            # 🚨 DERIVED HERE THE WAY `run()` DERIVES IT, not taken as a parameter (#5156 review).
            # A harness that took the denominator as an argument would let every arm opt out of the
            # one condition the finding was about, which is the shape of a guard whose subject moved.
            unreadable=tuple(scan.gh_repo for scan in axis2 if scan.unreadable)))
        plan.instances, instance_blockers = build_instances(
            axis2, roster or {}, probe or _answers())
        plan.blockers.extend(instance_blockers)
        if not plan.instances and not any(scan.unreadable for scan in axis2):
            plan.blockers.append("AXIS 3 found ZERO installations across the whole fleet.")
        repositories_of = running_repositories_of(axis2, plan.instances)
        # Read the same way `run()` reads it — from a root — so ARM 29's parity check is answered
        # by the harness doing the step, not by the harness declaring it did.
        classify_foreign_registries(
            plan, dispositions or {},
            read_registry_publications(publications_root) if publications_root else {})
        resolve_running_sets(plan, inventory, repositories_of)
        resolve_and_classify(plan, registry, inventory, inventory_errors)
        classify_tags(plan, registry)
        plan.inventory_complete = not plan.blockers
        failures: list[str] = []
        if apply:
            failures.extend(apply_locks(plan, registry))
            failures.extend(apply_tag_locks(plan, registry))
        if (release_enabled and apply
                and not (plan.blockers or failures) and plan.inventory_complete):
            failures.extend(apply_releases(plan, registry))
    return plan, failures, registry


def self_test() -> int:
    failures: list[str] = []

    def check(condition: bool, message: str) -> None:
        if not condition:
            failures.append(message)

    # ── ARM 0: a private-host installation is reached through the gate, every other one as written ──
    check(reach_base("memex.systemorph.com") == "https://hooks.meshweaver.cloud/memex"
          and reach_base("Control.Systemorph.COM.") == "https://hooks.meshweaver.cloud/control",
          "a host GATE_PROXY_BASES declares (canonical: case-folded, trailing dot dropped) is reached at its gate base")
    check(reach_base("memex.meshweaver.cloud") == "https://memex.meshweaver.cloud"
          and reach_base("memex.net.meshweaver.cloud") == "https://memex.net.meshweaver.cloud",
          "a host GATE_PROXY_BASES does not declare is reached at https://<host> — no suffix pattern")
    check(reach_base("systemorph.net.meshweaver.cloud") == "https://hooks.meshweaver.cloud/memex"
          and reach_base("control.net.meshweaver.cloud") == "https://hooks.meshweaver.cloud/control",
          "the private hosts the records name since 2026-12-01 reach the same gate targets as the public ones did")
    check(reach_audience("systemorph.net.meshweaver.cloud") == "https://memex.systemorph.com"
          and reach_audience("memex.systemorph.com") == "https://memex.systemorph.com"
          and reach_audience("control.net.meshweaver.cloud") == "https://control.systemorph.com"
          and reach_audience("memex.meshweaver.cloud") == "https://memex.meshweaver.cloud",
          "the audience is the identity a gate base fronts, whichever host the overlay names; https://<host> otherwise")
    check(set(GATE_AUDIENCES) == set(GATE_PROXY_BASES.values()),
          "every gate proxy base declares the audience it fronts, and no audience names a base nothing reaches")
    shipped = Path(__file__).resolve().parent.parent / "control-instance.json"
    if shipped.is_file():
        declared = str(json.loads(shipped.read_text()).get("url", "")).rstrip("/")
        check(declared in GATE_PROXY_BASES.values()
              and all(b.startswith("https://") and not b.endswith("/") for b in GATE_PROXY_BASES.values()),
              f"the declared control base ({declared}) is a GATE_PROXY_BASES base, and every base is https without a trailing slash")

    # ── ARM 1: a pin present ⇒ a lock is REQUESTED, on both axes ────────────────────────────────
    axis1 = [_scan1("Systemorph/Fixture", FIXTURE_WORKFLOW)]
    axis2 = [_scan2("Systemorph/Memex", FIXTURE_OVERLAY)]
    plan, fails, registry = _drive(axis1, axis2, FakeRegistry(_inventory(), FAKE_TAGS))
    check(not plan.blockers, f"ARM 1: a clean fleet produced blockers: {plan.blockers}")
    check(not fails, f"ARM 1: a clean fleet produced failures: {fails}")
    locked = {(repo, digest) for repo, digest, enabled in registry.writes if enabled is False}
    check(("mw-plugin-test", TESTER) in locked,
          "ARM 1: an axis-1 `env:` digest pin did not produce a lock")
    check(("memex-portal-ai", PORTAL) in locked,
          "ARM 1: an axis-1 `format(...)`-bound digest pin did not produce a lock")
    check(("memex-portal-ai", OVERLAY_PORTAL) in locked,
          "ARM 1: an axis-2 inline overlay TAG pin did not produce a lock")
    check(("memex-migration", OVERLAY_MIGRATION) in locked,
          "ARM 1: an axis-2 unquoted overlay TAG pin did not produce a lock")
    check(("whisper-swiss-german", WHISPER) in locked,
          "ARM 1: helm's SPLIT repository:/tag: shape did not produce a lock — the shape both "
          "whisper charts in the fleet actually use")
    check(not any(enabled for _, _, enabled in registry.writes),
          "ARM 1: a lock run wrote an UNLOCK")
    # 5 from the two committed axes + 2 the INSTALLATION is running that no file pins (AXIS 3)
    # + the 2 platform manifests under the running index, which a lock on the index does not cover.
    check(len(plan.wanted) == 9, f"ARM 1: expected 9 wanted manifests, got {len(plan.wanted)}")

    # A floating tag is reported and NOT locked — locking `:latest` pins bytes that move.
    check(not any(repo == "memex-log-watcher" for repo, _, _ in registry.writes),
          "ARM 1: a FLOATING tag (`:latest`) was locked; it has no fixed manifest to protect")
    # A templated value is not a pin at all.
    check(all(digest != "{{" for _, digest, _ in registry.writes),
          "ARM 1: a `{{ … }}` template was read as a tag")

    # Official releases remain protected even when no current deployment pins them.
    official_digest = "sha256:" + "1" * 64
    official = Manifest("memex-portal-ai", official_digest, True, True, ["3.0.0"])
    plan, fails, registry = _drive(axis1, axis2,
                                  FakeRegistry(_inventory(extra=[official]), FAKE_TAGS))
    check(not fails, "OFFICIAL: protection failed")
    check(("memex-portal-ai", official_digest, False) in registry.writes,
          "OFFICIAL: an unpinned official release was left purgeable")
    plan, _, registry = _drive(axis1, axis2,
                              FakeRegistry(_inventory(extra=[Manifest("memex-portal-ai", official_digest,
                                  False, True, ["3.0.0"])]), FAKE_TAGS),
                              release_enabled=True)
    check(not any(m.digest == official_digest for m in plan.release_candidates),
          "OFFICIAL: a protected release became an unpinned unlock candidate")
    check(("memex-portal-ai", official_digest, True) not in registry.writes,
          "OFFICIAL: an enabled release arm unlocked an official release")

    unknown = Manifest("memex-portal-ai", "sha256:" + "2" * 64, True, True,
                       ["v999.0.0", "999.0.0"])
    ci_only = Manifest("memex-portal-ai", "sha256:" + "3" * 64, True, True,
                       ["3.0.0-ci.9000"])
    plan, _, registry = _drive(axis1, axis2,
                              FakeRegistry(_inventory(extra=[unknown, ci_only]), FAKE_TAGS))
    check((unknown.acr_repo, unknown.digest, False) in registry.writes,
          "OFFICIAL: an unknown support mapping was treated as end of support")
    check(sum(w.digest == unknown.digest for w in plan.wanted) == 1,
          "OFFICIAL: two release tags produced duplicate locks for one digest")
    check(not any(w.digest == ci_only.digest for w in plan.wanted),
          "OFFICIAL: an unpinned CI build was retained as an official release")

    malformed_release = Manifest("memex-portal-ai", "", True, True, ["3.0.0"])
    plan, _, _ = _drive(axis1, axis2,
                       FakeRegistry(_inventory(extra=[malformed_release]), FAKE_TAGS))
    check(any("official release" in b and "valid" in b for b in plan.blockers),
          "OFFICIAL: a release without a usable digest was reported as protectable")

    third_party = Manifest("grafana/loki", "sha256:" + "4" * 64, True, True, ["3.3.2"])
    helper = Manifest("memex-log-watcher", "sha256:" + "5" * 64, True, True, ["1.3.0"])
    plan, _, _ = _drive(axis1, axis2,
                       FakeRegistry(_inventory(extra=[third_party, helper]), FAKE_TAGS))
    check(not any(w.digest in {third_party.digest, helper.digest} for w in plan.wanted),
          "OFFICIAL: third-party or independently versioned helper images were classified as MW releases")

    # ── ARM 2: idempotence — an already-protected manifest is not re-locked ─────────────────────
    plan, _, registry = _drive(
        axis1, axis2,
        FakeRegistry(_inventory(locked={("mw-plugin-test", TESTER)}), FAKE_TAGS))
    check(any(w.acr_repo == "mw-plugin-test" for w in plan.already_protected),
          "ARM 2: an already-locked manifest was not recognised as protected")
    check(("mw-plugin-test", TESTER) not in
          {(r, d) for r, d, _ in registry.writes},
          "ARM 2: an already-locked manifest was locked again")

    # ── ARM 3: a repository that could not be READ ⇒ RED, and nothing released ──────────────────
    #
    # 🚨 EVERY "nothing was released" ASSERTION BELOW RUNS AGAINST `inventory_with_stale`, an
    # inventory that HOLDS a release candidate. The first draft used the clean inventory, where
    # there was nothing to release in the first place — so the assertion held no matter what the
    # guard did, and sabotaging the guard (`release_enabled and apply` with the blocker test
    # deleted) left the whole self-test GREEN. A check that cannot fail is not a check; it was
    # found by falsifying this file rather than by reading it, 2026-09-07.
    stale = Manifest("memex-portal-ai", STALE, False, True, ["3.0.0-ci.7574"])
    inventory_with_stale = _inventory(extra=[stale])

    broken = consistency.RepoScan(gh_repo="Systemorph/Unreadable")
    broken.unreadable = "the repository itself could not be read"
    plan, fails, registry = _drive([_scan1("Systemorph/Fixture", FIXTURE_WORKFLOW), broken],
                                   axis2, FakeRegistry(inventory_with_stale, FAKE_TAGS),
                                   release_enabled=True)
    check(any(m.digest == STALE for m in plan.release_candidates),
          "ARM 3: the fixture holds no release candidate, so 'nothing was released' would hold "
          "however broken the guard is — the assertion must be able to fail")
    check(bool(plan.blockers), "ARM 3: an unreadable repository did not produce a blocker")
    check(any("Unreadable" in b for b in plan.blockers),
          "ARM 3: the blocker does not name the repository nobody could read")
    check(not any(enabled for _, _, enabled in registry.writes),
          "ARM 3: something was RELEASED on a run with an unreadable repository — the exact "
          "outage shape this job refuses")
    # …and locking still happened, because a lock cannot destroy anything.
    check(any(enabled is False for _, _, enabled in registry.writes),
          "ARM 3: a degraded run locked NOTHING; locks are additive and must still be applied")

    broken2 = OverlayScan(gh_repo="Systemorph/Memex")
    broken2.unreadable = "GitHub truncated the recursive tree listing"
    plan, _, registry = _drive(axis1, [broken2], FakeRegistry(inventory_with_stale, FAKE_TAGS),
                               release_enabled=True)
    check(any("truncated" in b for b in plan.blockers),
          "ARM 3b: a TRUNCATED git tree was read as a measured zero")
    check(not any(enabled for _, _, enabled in registry.writes),
          "ARM 3b: something was released while an overlay tree was unread")

    # ── ARM 4: ZERO pins ⇒ RED, per axis ───────────────────────────────────────────────────────
    empty1 = consistency.RepoScan(gh_repo="Systemorph/NoPins")
    empty1.workflows = 3
    plan, _, _ = _drive([empty1], axis2, FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("AXIS 1 found ZERO" in b for b in plan.blockers),
          "ARM 4: a fleet with zero digest pins passed — a zero denominator is not a pass")
    plan, _, _ = _drive(axis1, [OverlayScan(gh_repo="Systemorph/Memex", files=2)],
                        FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("AXIS 2 found ZERO" in b for b in plan.blockers),
          "ARM 4b: a fleet with zero overlay tag pins passed")

    # ── ARM 5: an UNCLASSIFIED pin (I5) ⇒ RED, and nothing released ─────────────────────────────
    plan, _, registry = _drive([_scan1("Systemorph/Fixture", FIXTURE_WORKFLOW),
                                _scan1("Systemorph/Odd", FIXTURE_UNCLASSIFIED)],
                               axis2, FakeRegistry(inventory_with_stale, FAKE_TAGS),
                               release_enabled=True)
    check(any("I5" in b for b in plan.blockers),
          "ARM 5: a digest whose ACR repository cannot be determined passed — an unclassified pin "
          "has NOT been checked, and there is no manifest to lock")
    check(not any(enabled for _, _, enabled in registry.writes),
          "ARM 5: something was released while a pin was unclassified")

    # ── ARM 6: a MALFORMED pin (I4) ⇒ RED ──────────────────────────────────────────────────────
    plan, _, _ = _drive([_scan1("Systemorph/Fixture", FIXTURE_WORKFLOW),
                         _scan1("Systemorph/Bad", FIXTURE_MALFORMED)],
                        axis2, FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("I4" in b for b in plan.blockers),
          "ARM 6: `sha256:PLACEHOLDER` read as an absence rather than a defect")

    # ── ARM 7: a pinned manifest that is GONE ⇒ RED, and no lock claimed for it ─────────────────
    thin = _inventory()
    thin["mw-plugin-test"] = []
    plan, fails, registry = _drive(axis1, axis2, FakeRegistry(thin, FAKE_TAGS))
    check(any("does not exist in the registry" in b for b in plan.blockers),
          "ARM 7: a pin naming a manifest that no longer exists passed")
    check(("mw-plugin-test", TESTER) not in {(r, d) for r, d, _ in registry.writes},
          "ARM 7: a lock was attempted for a manifest that is gone")

    # ── ARM 8: an overlay TAG that does not resolve ⇒ RED ───────────────────────────────────────
    plan, _, _ = _drive(axis1, axis2, FakeRegistry(_inventory(), {}))
    check(any("does not resolve" in b for b in plan.blockers),
          "ARM 8: an overlay tag that resolves to nothing passed")
    plan, _, _ = _drive(axis1, axis2, FakeRegistry(
        _inventory(), {("memex-portal-ai", "3.0.0-ci.7926"): (None, "INDETERMINATE: az died"),
                       ("memex-migration", "3.0.0-ci.7926"): (OVERLAY_MIGRATION, ""),
                       ("whisper-swiss-german", "1.7.4"): (WHISPER, "")}))
    check(any("Indeterminate is not a pass" in b for b in plan.blockers),
          "ARM 8b: an INDETERMINATE registry answer was smoothed into a verdict")

    # ── ARM 8d: an overlay that declares itself NOT INSTALLED does not red the lane (#7991) ──────
    # The image is pinned in an overlay prepared ahead of its install and never mirrored, so the tag
    # does not resolve. INSTALLED overlay ⇒ red (above); NOT INSTALLED overlay ⇒ said and skipped;
    # and the moment the header line goes, the very same pin is red again.
    TAILSCALE = """
image:
  repository: meshweaver.azurecr.io/dockerhub/tailscale/tailscale
  tag: "v1.104.4"
"""
    HEADER = "# Grafana on the private network.\n#\n# NOT INSTALLED by a merge. Installing it is a cluster mutation.\n\n"
    where_ni = "deployments/aks/control/tailnet/values.control.yaml"
    where_in = "deployments/aks/control/other/values.control.yaml"
    base = _scan2("Systemorph/Memex", FIXTURE_OVERLAY)   # the installation AXIS 3 needs
    TS_DIGEST = "sha256:" + "9" * 64

    plan, _, _ = _drive(axis1, [base, _scan2("Systemorph/Memex", HEADER + TAILSCALE, where_ni)],
                        FakeRegistry(_inventory(), FAKE_TAGS))
    check(not any("tailscale" in b for b in plan.blockers),
          f"ARM 8d: a NOT INSTALLED overlay's unresolvable pin still reds the lane: {plan.blockers}")
    check(any("tailscale" in line and "NOT INSTALLED" in line for line in plan.skipped_not_installed),
          "ARM 8d: the skip was silent — it must be printed, naming the overlay and the marker")
    check(not any(w.problem for w in plan.wanted if "tailscale" in w.acr_repo),
          "ARM 8d: the skipped pin is still carried as an UNPROTECTABLE entry")

    plan, _, _ = _drive(axis1, [base, _scan2("Systemorph/Memex", TAILSCALE, where_in)],
                        FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("tailscale" in b and "does not resolve" in b for b in plan.blockers),
          "ARM 8d: an INSTALLED overlay (no marker) no longer reds on an unresolvable pin — the "
          "guard went blind for every overlay")
    check(not plan.skipped_not_installed, "ARM 8d: an installed overlay was reported as skipped")

    # The marker is read from the LEADING comment block only: a phrase mid-file declares nothing.
    plan, _, _ = _drive(axis1, [base, _scan2("Systemorph/Memex",
                                       TAILSCALE + "\n# NOT INSTALLED in prose, deep in the file\n",
                                       where_in)],
                        FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("tailscale" in b for b in plan.blockers),
          "ARM 8d: a NOT INSTALLED phrase after the first key exempted the overlay")
    plan, _, _ = _drive(axis1, [base, _scan2("Systemorph/Memex",
                                       "# the NOT INSTALLED chart of last year was removed\n" + TAILSCALE,
                                       where_in)],
                        FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("tailscale" in b for b in plan.blockers),
          "ARM 8d: a comment that merely mentions NOT INSTALLED exempted the overlay")

    # A pin an INSTALLED overlay also names still reds, whatever the other overlay says.
    plan, _, _ = _drive(axis1, [base, _scan2("Systemorph/Memex", HEADER + TAILSCALE, where_ni),
                                _scan2("Systemorph/Memex", TAILSCALE, where_in)],
                        FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("tailscale" in b for b in plan.blockers),
          "ARM 8d: a pin shared with an installed overlay was skipped")

    # What DOES resolve in a not-installed overlay is still protected, never skipped.
    plan, _, registry = _drive(axis1, [base, _scan2("Systemorph/Memex", HEADER + TAILSCALE, where_ni)],
                               FakeRegistry(_inventory(extra=[Manifest("dockerhub/tailscale/tailscale", TS_DIGEST, True, True, ["v1.104.4"])]),
                                            {**FAKE_TAGS, ("dockerhub/tailscale/tailscale", "v1.104.4"): (TS_DIGEST, "")}))
    check(not plan.skipped_not_installed and not any("tailscale" in b for b in plan.blockers),
          f"ARM 8d: a not-installed overlay's RESOLVING pin was skipped or reded: {plan.blockers}")
    check(("dockerhub/tailscale/tailscale", TS_DIGEST) in {(r, d) for r, d, _ in registry.writes},
          "ARM 8d: a not-installed overlay's RESOLVING pin was not locked")

    # ── ARM 8c: the registry's OWN tag-absence answer is ABSENT, not INDETERMINATE (#7991) ──────
    # Drives the REAL `Registry.resolve_tag` (the fake above never reaches the az parsing), with
    # az's literal stderr for a tag — or a whole repository — that was never put in the registry.
    _saved_az_8c = consistency.az
    try:
        consistency.az = lambda _args: (
            1, "", "ERROR: 2026-11-08 01:30:52.748941 Error: the specified tag does not exist. "
                   "Correlation ID: 70eb2d8a-8560-44d5-9ca6-c1cbbd2ed187.")
        check(Registry(REGISTRY_DEFAULT).resolve_tag("dockerhub/tailscale/tailscale", "v1.104.4")
              == (None, "absent"),
              "ARM 8c: ACR's 'the specified tag does not exist' was read as INDETERMINATE — the "
              "lane then blames a credential or network fault for an image that was never imported")
        # Negative control: a credential fault is NEVER evidence of absence.
        consistency.az = lambda _args: (
            1, "", "ERROR: unauthorized: authentication required, visit https://aka.ms/acr/authorization")
        _digest_8c, _detail_8c = Registry(REGISTRY_DEFAULT).resolve_tag("memex-portal-ai", "3.0.0")
        check(_digest_8c is None and _detail_8c.startswith("INDETERMINATE"),
              "ARM 8c (negative control): an authentication failure was read as 'absent'")
    finally:
        consistency.az = _saved_az_8c

    # ── ARM 8d: an image index is read over HTTP, and believed only by its own digest (#7991) ───
    # Drives the REAL `Registry.index_children` with az and the transport both faked. The lane was
    # CUT at its 30-minute cap on 2026-11-13 because this read was one `az` process per index.
    _saved_az_8d = consistency.az
    try:
        _child_a, _child_b = "sha256:" + "a" * 64, "sha256:" + "b" * 64
        _index_8d = json.dumps({"schemaVersion": 2,
                                "mediaType": "application/vnd.oci.image.index.v1+json",
                                "manifests": [{"digest": _child_a}, {"digest": _child_b}]}).encode()
        _digest_8d = "sha256:" + hashlib.sha256(_index_8d).hexdigest()
        _refresh_secret = "REFRESH-SECRET-8d"
        _logins: list[int] = []

        def _az_8d(args):
            _logins.append(1)
            return 0, json.dumps({"accessToken": _refresh_secret,
                                  "loginServer": "meshweaver.azurecr.io"}), ""

        def _http_8d(script):
            calls: list[tuple[str, str, dict, bytes | None]] = []

            def http(method, url, headers, body):
                calls.append((method, url, headers, body))
                answer = script(method, url, headers, body, calls)
                if isinstance(answer, Exception):
                    raise answer
                return answer
            return http, calls

        def _healthy(method, url, headers, body, calls):
            if method == "POST":
                return 200, json.dumps({"access_token": "pull-token"}).encode()
            return 200, _index_8d

        consistency.az = _az_8d
        http, calls = _http_8d(_healthy)
        registry_8d = Registry(REGISTRY_DEFAULT, http=http)
        registry_8d.retry_pause = 0
        check(registry_8d.index_children("memex-portal-ai", _digest_8d) == ([_child_a, _child_b], ""),
              "ARM 8d: a healthy index read over HTTP did not yield its two children")
        check(registry_8d.index_children("memex-portal-ai", _digest_8d)[0] == [_child_a, _child_b]
              and sum(1 for c in calls if c[0] == "POST") == 1 and len(_logins) == 1,
              "ARM 8d: the refresh token or the repository's pull token was taken more than once "
              "— the per-call token exchange is the cost this read exists to remove")
        get = next(c for c in calls if c[0] == "GET")
        check(get[1] == f"https://meshweaver.azurecr.io/v2/memex-portal-ai/manifests/{_digest_8d}"
              and get[2].get("Authorization") == "Bearer pull-token"
              and "application/vnd.oci.image.index.v1+json" in get[2].get("Accept", ""),
              "ARM 8d: the manifest GET did not name the digest, the bearer or the index media type")
        post = next(c for c in calls if c[0] == "POST")
        check(b"scope=repository%3Amemex-portal-ai%3Apull" in (post[3] or b""),
              "ARM 8d: the pull token was not scoped to the one repository, pull only")

        # Bytes that do not hash to the digest asked for are NOT evidence about that index.
        consistency.az = _az_8d
        http, _ = _http_8d(lambda m, u, h, b, c: (200, json.dumps({"access_token": "t"}).encode())
                           if m == "POST" else (200, _index_8d + b" "))
        children, detail = Registry(REGISTRY_DEFAULT, http=http).index_children("x", _digest_8d)
        check(children is None and "do not hash" in detail,
              "ARM 8d: bytes that do not hash to the requested digest were believed")

        # A 404 is INDETERMINATE (a blocker downstream), never an empty closure.
        http, _ = _http_8d(lambda m, u, h, b, c: (200, json.dumps({"access_token": "t"}).encode())
                           if m == "POST" else (404, None))
        children, detail = Registry(REGISTRY_DEFAULT, http=http).index_children("x", _digest_8d)
        check(children is None and "HTTP 404" in detail,
              "ARM 8d: a missing index was read as an index with no children")

        # A pull token that expired mid-run (401) is exchanged ONCE more, then the read succeeds.
        def _expired_once(method, url, headers, body, calls):
            if method == "POST":
                return 200, json.dumps({"access_token": f"t{len(calls)}"}).encode()
            gets = sum(1 for c in calls if c[0] == "GET")
            return (401, None) if gets == 1 else (200, _index_8d)
        http, calls = _http_8d(_expired_once)
        children, _ = Registry(REGISTRY_DEFAULT, http=http).index_children("x", _digest_8d)
        check(children == [_child_a, _child_b] and sum(1 for c in calls if c[0] == "POST") == 2,
              "ARM 8d: an expired pull token was not renewed exactly once")

        # A transient answer (503, a reset) is retried; a third failure is INDETERMINATE.
        def _flaky(method, url, headers, body, calls):
            if method == "POST":
                return 200, json.dumps({"access_token": "t"}).encode()
            gets = sum(1 for c in calls if c[0] == "GET")
            return {1: (503, None), 2: ConnectionResetError("reset")}.get(gets, (200, _index_8d))
        http, _ = _http_8d(_flaky)
        registry_8d = Registry(REGISTRY_DEFAULT, http=http)
        registry_8d.retry_pause = 0
        check(registry_8d.index_children("x", _digest_8d)[0] == [_child_a, _child_b],
              "ARM 8d: a 503 then a reset were not retried to the answer")
        http, _ = _http_8d(lambda m, u, h, b, c: (200, json.dumps({"access_token": "t"}).encode())
                           if m == "POST" else (503, None))
        registry_8d = Registry(REGISTRY_DEFAULT, http=http)
        registry_8d.retry_pause = 0
        children, detail = registry_8d.index_children("x", _digest_8d)
        check(children is None and "3 attempts" in detail,
              "ARM 8d: a registry that kept answering 503 was smoothed into a verdict")

        # A FAILED exchange is answered for that read only, never cached (#9191): the next read on
        # the SAME registry asks again and succeeds, so one hiccup cannot poison the whole run.
        _az_calls_9191: list[int] = []

        def _az_fails_once(args):
            _az_calls_9191.append(1)
            if len(_az_calls_9191) == 1:
                return 1, "", "ERROR: transient AAD failure"
            return _az_8d(args)
        consistency.az = _az_fails_once
        http, _ = _http_8d(_healthy)
        registry_9191 = Registry(REGISTRY_DEFAULT, http=http)
        registry_9191.retry_pause = 0
        first, first_detail = registry_9191.index_children("x", _digest_8d)
        second, _ = registry_9191.index_children("x", _digest_8d)
        check(first is None and "could not take an ACR token" in first_detail,
              "ARM 8d (#9191): a failed ACR login did not make THAT read INDETERMINATE")
        check(second == [_child_a, _child_b] and len(_az_calls_9191) == 2,
              "ARM 8d (#9191): a failed refresh-token exchange was cached — the next read did not "
              "retry the login, so one transient failure poisons every later index read")
        # ...but a SUSTAINED outage is not retried once per read: after the budget of consecutive
        # failures the failure is reused, so thousands of reads cost a few `az` calls, not thousands.
        _az_calls_outage: list[int] = []

        def _az_down(args):
            _az_calls_outage.append(1)
            return 1, "", "ERROR: AAD unreachable"
        consistency.az = _az_down
        registry_outage = Registry(REGISTRY_DEFAULT, http=http)
        registry_outage.retry_pause = 0
        outage_reads = [registry_outage.index_children("x", _digest_8d) for _ in range(10)]
        check(all(c is None and "could not take an ACR token" in d for c, d in outage_reads)
              and len(_az_calls_outage) == Registry.REFRESH_FAILURE_BUDGET,
              "ARM 8d (#9191): a sustained ACR login outage was retried once per read "
              f"({len(_az_calls_outage)} az calls for 10 reads) instead of within the failure budget")
        consistency.az = _az_8d

        # No token ⇒ INDETERMINATE naming why; and NO diagnostic ever carries a token.
        consistency.az = lambda _args: (1, "", "ERROR: AADSTS700016 the identity cannot log in")
        children, detail = Registry(REGISTRY_DEFAULT, http=http).index_children("x", _digest_8d)
        check(children is None and "could not take an ACR token" in detail,
              "ARM 8d: a refused ACR login did not make the index read INDETERMINATE")
        consistency.az = _az_8d
        http, _ = _http_8d(lambda m, u, h, b, c: (403, None))
        children, detail = Registry(REGISTRY_DEFAULT, http=http).index_children("x", _digest_8d)
        check(children is None and _refresh_secret not in detail and "HTTP 403" in detail,
              "ARM 8d: a refused token exchange leaked the refresh token or hid the status")
    finally:
        consistency.az = _saved_az_8d

    # ── ARM 9: a registry that cannot be enumerated ⇒ RED, not 'everything is unpinned' ─────────
    plan, _, registry = _drive(axis1, axis2,
                               FakeRegistry(inventory_with_stale, FAKE_TAGS,
                                            repo_error="AcrPull denied"),
                               release_enabled=True)
    check(any("could not enumerate the registry's repositories" in b for b in plan.blockers),
          "ARM 9: a registry that refused enumeration produced no blocker")
    check(not any("does not exist in the registry" in b for b in plan.blockers),
          "ARM 9: an unreadable registry was reported as 'every pinned manifest is gone' — the "
          "catastrophe-that-is-not-happening, which is the mirror of what this job catches")
    check(not any(enabled for _, _, enabled in registry.writes),
          "ARM 9: a release was attempted against a registry that could not be enumerated")

    # ── ARM 10: the release arm — reported always, acted on only when clean AND enabled ─────────
    plan, _, registry = _drive(axis1, axis2, FakeRegistry(inventory_with_stale, FAKE_TAGS),
                               release_enabled=False)
    check([m.digest for m in plan.release_candidates] == [STALE],
          f"ARM 10: the stale lock was not REPORTED as a release candidate: "
          f"{[m.digest for m in plan.release_candidates]}")
    check(not any(enabled for _, _, enabled in registry.writes),
          "ARM 10: the release arm acted while DISABLED — it ships off by design")
    plan, _, registry = _drive(axis1, axis2, FakeRegistry(inventory_with_stale, FAKE_TAGS),
                               release_enabled=True)
    check(("memex-portal-ai", STALE, True) in registry.writes,
          "ARM 10b: the release arm was enabled on a clean run and released nothing — the arm is "
          "inert, which would make its safety argument untestable")

    # ── ARM 11: report-only makes NO registry write at all ──────────────────────────────────────
    plan, _, registry = _drive(axis1, axis2, FakeRegistry(inventory_with_stale, FAKE_TAGS),
                               apply=False, release_enabled=True)
    check(registry.writes == [],
          f"ARM 11: report-only wrote to the registry: {registry.writes}")

    # ── ARM 11b: a WRITE THAT RETURNS 0 AND DOES NOT TAKE ⇒ RED, and nothing counted ────────────
    #
    # 🚨 The arm the whole job rests on. `az acr repository update` exiting 0 is a statement about
    # the REQUEST; the postcondition is the manifest's attribute. Before the read-back this case
    # was indistinguishable from a successful lock — the job printed `locked …`, counted it, and
    # reported `Protected N manifest(s)` over manifests the 03:00 purge could still delete. Deleting
    # the read-back must make this arm go red, which is what makes it a real assertion.
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    registry.writes_take = False
    plan, fails, registry = _drive(axis1, axis2, registry)
    check(bool(fails),
          "ARM 11b: a lock write that exits 0 WITHOUT moving deleteEnabled produced no failure — "
          "the job would report protection it does not have")
    check(any("still reads deleteEnabled=true" in f for f in fails),
          f"ARM 11b: the failure does not say the manifest is still unlocked: {fails}")
    check(plan.locked_now == 0,
          f"ARM 11b: {plan.locked_now} lock(s) were COUNTED although none took")

    # ── ARM 11c: a read-back that cannot answer is NOT a confirmation ───────────────────────────
    #
    # Same rule one step further in: INDETERMINATE is not `false`. A registry that accepts the write
    # and then refuses to say what the attribute is has not shown the lock took, and reporting it as
    # protected would be the "not checked reads as clean" failure this job exists to remove.
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    registry.read_back_error = "INDETERMINATE: the registry did not answer"
    plan, fails, registry = _drive(axis1, axis2, registry)
    check(bool(fails),
          "ARM 11c: a lock whose read-back is INDETERMINATE was accepted as protected")
    check(any("cannot be confirmed locked" in f for f in fails),
          f"ARM 11c: the failure does not name the unconfirmed read-back: {fails}")
    check(plan.locked_now == 0,
          f"ARM 11c: {plan.locked_now} unconfirmed lock(s) were counted as protected")

    # ── ARM 12: the two EXISTING extractors still agree about what a pin IS ─────────────────────
    #
    # The property `check-pin-set-consistency.py` was built with — "the two scripts deliberately
    # share their extraction SHAPES … so they can never disagree about what a pin IS" — is asserted
    # here rather than left to review, because this file's correctness rests on it: it imports one
    # of the two and the fleet's nightly existence sweep uses the other.
    mine = {(site.name, site.value, site.role)
            for site in consistency.extract("ci.yml", FIXTURE_WORKFLOW)[0]
            if site.kind == "digest"}
    theirs = {(pin.where.split(":", 1)[1], pin.digest, pin.acr_repos[0] if pin.acr_repos else None)
              for pin in existence.extract("Systemorph/Fixture", "ci.yml", FIXTURE_WORKFLOW)[0]}
    check(mine == theirs,
          f"ARM 12: the two pin extractors DISAGREE about this fixture.\n"
          f"    check-pin-set-consistency.py: {sorted(mine)}\n"
          f"    check-pinned-digests.py:      {sorted(theirs)}\n"
          "  They share their shapes on purpose so the fleet has ONE definition of a pin. Fix the "
          "divergence rather than this assertion.")

    # ── ARM 13: the overlay path filter is narrow, and measured ────────────────────────────────
    check(is_overlay_path("deployments/aks/memex/values.memex.public.yaml"),
          "ARM 13: Memex's real overlay path was rejected")
    check(is_overlay_path("deploy/whisper/helm/values.yaml"),
          "ARM 13: the whisper chart's values file (MeshWeaver.Deploy) was rejected")
    check(not is_overlay_path("deploy/hosting-operator/test/fixtures/audit/clean/manifest.json"),
          "ARM 13: a TEST FIXTURE was accepted as a deployment overlay — those name tags that "
          "never existed and would red this job nightly")
    check(not is_overlay_path("deploy/aks/manifests/observability/log-watcher.yaml"),
          "ARM 13: a raw manifest was accepted as an overlay")
    check(not is_overlay_path("src/values.yaml"),
          "ARM 13: a values file outside any deploy path was accepted")

    # ── ARM 13b: the Hosting/Deployment RECORD axis (Memex#219) ────────────────────────────────
    # The record is the pin `helm-release.yml` APPLIES when its `image` input is empty, and it was
    # invisible twice over: not an overlay path, and a pin split across two keys.
    check(is_deployment_record_path("mesh/Deployments/fabrikam.json"),
          "ARM 13b: Memex's real record path was rejected")
    check(not is_deployment_record_path("mesh/Deployments/index.json"),
          "ARM 13b: the record INDEX was accepted as a record — it lists records, it pins nothing")
    check(not is_deployment_record_path("mesh/Deployments/sub/thing.json"),
          "ARM 13b: a json NOT directly under Deployments/ was accepted")
    check(not is_deployment_record_path("deployments/aks/memex/values.memex.public.yaml"),
          "ARM 13b: an overlay was accepted as a record; the two axes must stay separable")

    # The REAL fabrikam shape, verbatim in the fields that matter (measured 2026-09-17): its record
    # pins an ACR tag its overlay does not, because the overlay pins the FLEET REGISTRY instead.
    # That is the one live instance of this gap — `fabrikam` has never been installed, so AXIS 3's
    # running-set protection cannot cover it either, and #219's own table names it.
    fabrikam_record = json.dumps({
        "$type": "Hosting/Deployment",
        "imageRepository": "meshweaver.azurecr.io/memex-portal-ai",
        "pinnedImageTag": "3.0.0-ci.8080",
        "operator": {"image": "meshweaver.azurecr.io/hosting-operator:1979979"},
        "pluginRepos": [
            {"name": "Plugins", "url": "https://portal.example", "isRegistrySource": False},
            {"name": "FundReporting", "url": "https://github.com/Systemorph/MeshWeaver.FundReporting/",
             "isRegistrySource": True},
        ],
    })
    pins, floating = extract_record_pins(fabrikam_record, "meshweaver")
    check(pins == [("memex-portal-ai", "3.0.0-ci.8080")] and not floating,
          f"ARM 13b: the record's SPLIT pin was not extracted: {pins!r} {floating!r}")
    # The `repo:tag`-shaped fields in the same record stay the ordinary extractor's job, so the two
    # compose rather than each half-knowing the other's shapes.
    inline, _ = extract_overlay_pins(fabrikam_record, "meshweaver")
    check(("hosting-operator", "1979979") in inline,
          f"ARM 13b: the record's inline operator image was not extracted by the overlay rules: {inline!r}")

    sources, source_error = extract_record_sources(fabrikam_record)
    check(source_error is None and sources == [
        ("FundReporting", "https://github.com/Systemorph/MeshWeaver.FundReporting")],
        f"ARM 13c: only registry-source mounts should produce a normalized source mapping: "
        f"{sources!r} {source_error!r}")
    for malformed, reason in (
        ("{ not json", "valid JSON"),
        ("[]", "root is not an object"),
        (json.dumps({"pluginRepos": "not-an-array"}), "not an array"),
        (json.dumps({"pluginRepos": [{"name": "Plugins", "url": "https://x",
                                      "isRegistrySource": "true"}]}), "not a boolean"),
        (json.dumps({"pluginRepos": [{"name": "Plugins", "url": "http://x",
                                      "isRegistrySource": True}]}), "invalid HTTPS URL"),
    ):
        sources, source_error = extract_record_sources(malformed)
        check(not sources and source_error is not None and reason in source_error,
              f"ARM 13c: malformed source data did not fail closed: {sources!r} {source_error!r}")

    # An EMPTY pinnedImageTag is FLOATING, not a pin — `memex-cloud` is exactly this today, and
    # reporting it as a pin would ask the registry to lock a tag that does not exist.
    pins, floating = extract_record_pins(
        json.dumps({"imageRepository": "meshweaver.azurecr.io/memex-portal-ai",
                    "pinnedImageTag": ""}), "meshweaver")
    check(not pins and floating == [("memex-portal-ai", "")],
          f"ARM 13b: an empty pinnedImageTag was not reported as floating: {pins!r} {floating!r}")

    # A record pinning ANOTHER registry is not this lane's to lock, and must not read as "no pin":
    # `extract_foreign_pins` says so over the same text.
    pins, floating = extract_record_pins(
        json.dumps({"imageRepository": "cr.meshweaver.cloud/memex-portal-ai",
                    "pinnedImageTag": "3.0.0-ci.8080"}), "meshweaver")
    check(not pins and not floating,
          f"ARM 13b: a foreign-registry record produced an ACR pin: {pins!r}")

    # A malformed record must not stop the sweep — it pins nothing HERE and the ordinary extractors
    # still run over the same text.
    check(extract_record_pins("{ not json", "meshweaver") == ([], []),
          "ARM 13b: a malformed record raised instead of extracting nothing")

    # 🚨 AND THE WIRING, not only the predicates. Asserting `is_deployment_record_path` and
    # `extract_record_pins` in isolation leaves the SCAN free to never call either — measured: an
    # early version of this arm passed while the record path was unwired from the listing, which is
    # a guard that cannot fail for the defect it was written for. This drives `scan_overlays_local`
    # over a real directory so the listing, the predicate and both extractors are on one path.
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "mesh" / "Deployments").mkdir(parents=True)
        (root / "mesh" / "Deployments" / "fabrikam.json").write_text(fabrikam_record, encoding="utf-8")
        # The index sits beside it and must be read as pinning nothing rather than skipped silently.
        (root / "mesh" / "Deployments" / "index.json").write_text(
            json.dumps({"deployments": ["fabrikam"]}), encoding="utf-8")
        scan = scan_overlays_local(str(root), "Systemorph/Fixture", "meshweaver")
        found = {(repo, tag) for repo, tag, _ in scan.pins}
    check(scan.unreadable is None, f"ARM 13b: the local scan refused the fixture tree: {scan.unreadable}")
    check(scan.files == 1,
          f"ARM 13b: expected ONE record file to be read (index.json is not a record), got {scan.files}")
    check(("memex-portal-ai", "3.0.0-ci.8080") in found,
          f"ARM 13b: the scan did not surface the record's split pin — the axis is not WIRED: {sorted(found)}")
    check(("hosting-operator", "1979979") in found,
          f"ARM 13b: the scan did not surface the record's inline operator image: {sorted(found)}")
    check(scan.sources == [(
        "FundReporting", "https://github.com/Systemorph/MeshWeaver.FundReporting",
        "mesh/Deployments/fabrikam.json")] and not scan.source_errors,
        f"ARM 13c: registry sources were not wired through the record scanner: "
        f"{scan.sources!r} errors={scan.source_errors!r}")
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        record_dir = root / "mesh" / "Deployments"
        record_dir.mkdir(parents=True)
        (record_dir / "broken.json").write_text(json.dumps({"pluginRepos": [
            {"name": "Plugins", "url": "http://invalid", "isRegistrySource": True}]}),
            encoding="utf-8")
        broken_scan = scan_overlays_local(str(root), "Systemorph/Fixture", "meshweaver")
    check(broken_scan.source_errors == [(
        "mesh/Deployments/broken.json",
        "pluginRepos[0] registry source 'Plugins' has an invalid HTTPS URL")]
        and not broken_scan.sources,
        f"ARM 13c: malformed registry source data did not reach the scan blocker: "
        f"{broken_scan.source_errors!r}")


    # ══ AXIS 3 and the TAG half — MeshWeaver#3438 / #3858 / #3859 / #3860 ═══════════════════════

    clean1 = [_scan1("Systemorph/Fixture", FIXTURE_WORKFLOW)]
    clean2 = [_scan2("Systemorph/Memex", FIXTURE_OVERLAY)]

    # ── ARM 20: the set an installation is RUNNING is protected even though no file pins it ─────
    # Memex#219's third shape, and the one produced by NORMAL operation rather than by a broken
    # run: memex-cloud was rolled to 3.0.0-ci.8399 at 06:15Z on 2026-09-12 while its committed pin
    # still read 8372, so the nightly lock protected the manifest it was not running. Measured the
    # same morning: 3.0.0-ci.8399 read `deleteEnabled: true` on a repository the purge filters at
    # `--ago 7d --keep 10`.
    plan, fails, registry = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS))
    locked = {(repo, digest) for repo, digest, enabled in registry.writes if enabled is False}
    check(not plan.blockers and not fails,
          f"ARM 20: a fleet whose installation answers produced blockers {plan.blockers} {fails}")
    check(("memex-portal-ai", RUNNING) in locked,
          "ARM 20: the manifest the installation is RUNNING was not locked — the overlay pins a "
          "different one, and deriving protection from the committed pin alone is the whole defect")
    check(("memex-migration", RUNNING_TWIN) in locked,
          "ARM 20: the migration twin of the running set was not locked; helm derives it FROM the "
          "portal tag (Memex#2555), so half a set is a broken deploy")
    running = next(i for i in plan.instances if i.id == "memex-cloud")
    check(len(running.manifests) == 2,
          f"ARM 20: expected the running closure to be 2 manifests, got {running.manifests}")

    # ── ARM 21: a TAG is locked, not only the manifest it resolves to ───────────────────────────
    # Measured on meshweaver.azurecr.io, 2026-09-12: `memex-portal-ai:3.0.0-ci.8372` — the tag both
    # production overlays pin — read deleteEnabled TRUE while its manifest read FALSE, and all
    # 1,396 tags of that repository were unlocked. acr-cli deletes a tag on the TAG's attribute:
    #   if includeLocked || (*(*tag.ChangeableAttributes).DeleteEnabled && …WriteEnabled)
    # so a manifest lock saves the bytes and loses the reference — `manifest unknown` all the same.
    tag_locked = {(repo, tag) for repo, tag, enabled in registry.tag_writes if enabled is False}
    check(("memex-portal-ai", "3.0.0-ci.7926") in tag_locked,
          "ARM 21: an overlay TAG pin did not produce a TAG lock")
    check(("whisper-swiss-german", "1.7.4") in tag_locked,
          "ARM 21: helm's split repository:/tag: pin did not produce a TAG lock")
    short = RUNNING_COMMIT[:7]
    check(("memex-portal-ai", short) in tag_locked,
          "ARM 21: the tag naming the set the installation runs was not locked")
    # 🚨 …and the VERSION tag on that same manifest, which is what the pod spec names and which no
    # committed file carries while the installation is ahead of its pin.
    check(("memex-portal-ai", "3.0.0-ci.9999") in tag_locked,
          "ARM 21: the version tag of the manifest the installation is RUNNING was left deletable. "
          "The overlay is behind, so axis 2 never names it; the pod spec does, and a purged tag "
          "breaks the next restart over a perfectly locked manifest")
    check(not any(enabled for _, _, enabled in registry.tag_writes),
          "ARM 21: a lock run wrote a tag UNLOCK")

    # …and the exact production shape: manifest already locked, tag not. It must still lock the tag.
    already = _inventory(locked={("memex-portal-ai", OVERLAY_PORTAL)})
    plan, fails, registry = _drive(clean1, clean2, FakeRegistry(already, FAKE_TAGS))
    check(("memex-portal-ai", "3.0.0-ci.7926", False) in registry.tag_writes,
          "ARM 21: a manifest that is already locked left its TAG unlocked — that is the live "
          "state measured on 2026-09-12 and it is what breaks the pin")

    # ── ARM 20b: the installation's RECORD names the portal repository, pinned or FLOATING ──────
    # MeshWeaver#3438, measured 2026-10-03 → 2026-10-09: every nightly run red with *"installation
    # `memex-cloud` reports core 57a6e5f and NO manifest in memex-portal-next carries a tag for
    # it"*. The overlay naming the installation pins only side images; the portal comes from
    # `mesh/Deployments/<id>.json` → `imageRepository`, whose `pinnedImageTag` is EMPTY (records are
    # never pinned), so the record reports it FLOATING — and the running-set axis read neither the
    # record's file nor floating repositories. Here the overlay pins whisper only, and the record
    # floats `memex-portal-ai`, where the running manifest is.
    side_overlay = """
config:
  memex_portal:
    Hosting__Deployment: "memex-cloud"
ingress:
  enabled: true
  host: "memex.example.cloud"
whisper:
  image:
    repository: meshweaver.azurecr.io/whisper-swiss-german
    tag: "1.7.4"
"""
    floating_record = json.dumps({"content": {
        "imageRepository": "meshweaver.azurecr.io/memex-portal-ai", "pinnedImageTag": ""}})

    def _with_record(record_where: str) -> list[OverlayScan]:
        scan = _scan2("Systemorph/Memex", side_overlay)
        record_pins, record_floating = extract_record_pins(floating_record, "meshweaver")
        scan.files += 1
        scan.pins += [(repo, tag, record_where) for repo, tag in record_pins]
        scan.floating += [(repo, tag, record_where) for repo, tag in record_floating]
        scan.record_portals += [(repo, record_where) for repo, _ in record_pins + record_floating]
        return [scan]

    plan, fails, registry = _drive(clean1, _with_record("mesh/Deployments/memex-cloud.json"),
                                   FakeRegistry(_inventory(), FAKE_TAGS))
    locked = {(repo, digest) for repo, digest, enabled in registry.writes if enabled is False}
    check(not any("NO manifest" in b for b in plan.blockers),
          f"ARM 20b: the installation's own record floats memex-portal-ai, where its running set "
          f"is, and AXIS 3 still found nothing: {plan.blockers}")
    check(("memex-portal-ai", RUNNING) in locked,
          "ARM 20b: the manifest the installation RUNS, in the repository its RECORD names, was "
          "not locked")
    # 🚨 NEGATIVE CONTROL: the same record under ANOTHER installation's name is not this
    # installation's record, so the axis must still say it found nothing — which proves the arm
    # above passed because the record was JOINED, not because the inventory is matched anywhere.
    plan, fails, registry = _drive(clean1, _with_record("mesh/Deployments/someone-else.json"),
                                   FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("NO manifest" in b and "memex-cloud" in b for b in plan.blockers),
          f"ARM 20b (control): a record belonging to another installation was joined to "
          f"`memex-cloud`: {plan.blockers}")

    # ── ARM 22: an installation that will not answer is INCOMPLETE, never zero consumers ────────
    plan, fails, registry = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                                   probe=_answers(None, "connection timed out"))
    check(any("could not be accounted for" in b and "memex-cloud" in b for b in plan.blockers),
          f"ARM 22: an installation that did not answer did not red, naming it: {plan.blockers}")
    check(not plan.inventory_complete,
          "ARM 22: an installation that did not answer still reported a COMPLETE inventory")

    # ── ARM 22b (MeshWeaver#9976): one missed read is asked again; a silent installation still reds ──
    def _probe_9976(*answers):
        """Drive the REAL probe over scripted answers (an exception, or a JSON payload); the last one
        repeats. Returns (result, number of reads)."""
        reads: list[int] = []

        class _Response(io.BytesIO):
            status = 200

        def _urlopen(_request, timeout=None):
            answer = answers[min(len(reads), len(answers) - 1)]
            reads.append(1)
            if isinstance(answer, Exception):
                raise answer
            return _Response(json.dumps(answer).encode())

        saved_urlopen, saved_sleep = urllib.request.urlopen, time.sleep
        urllib.request.urlopen, time.sleep = _urlopen, lambda _seconds: None
        try:
            return probe_running_commit("portal.example.com"), len(reads)
        finally:
            urllib.request.urlopen, time.sleep = saved_urlopen, saved_sleep

    _running_9976 = {"commit": RUNNING_COMMIT, "version": "4.0.0"}

    def _http_9976(code: int) -> urllib.error.HTTPError:
        return urllib.error.HTTPError("https://portal.example.com", code, "x", None, None)

    for _missed in (TimeoutError("The read operation timed out"), ConnectionResetError("reset"),
                    *(_http_9976(code) for code in (429, 500, 502, 503, 504)),
                    urllib.error.URLError(socket.gaierror(socket.EAI_AGAIN, "try again"))):
        (_commit, _, _error), _reads = _probe_9976(_missed, _running_9976)
        check(_commit == RUNNING_COMMIT and not _error and _reads == 2,
              f"ARM 22b: one missed read ({_missed!r}) was final: {_error}, {_reads} read(s)")
    (_commit, _, _error), _reads = _probe_9976(TimeoutError("timed out"))
    check(_commit is None and "could not be read" in _error and _reads == INSTANCE_PROBE_ATTEMPTS,
          f"ARM 22b: an installation that stayed silent did not end in an error after "
          f"{INSTANCE_PROBE_ATTEMPTS} reads: {_commit}, {_error!r}, {_reads} read(s)")
    for _verdict in (urllib.error.URLError(socket.gaierror(socket.EAI_NONAME, "not known")),
                     _http_9976(404), _http_9976(501), [], None, "maintenance"):
        (_commit, _, _error), _reads = _probe_9976(_verdict, _running_9976)
        check(_commit is None and bool(_error) and _reads == 1,
              f"ARM 22b: a verdict ({_verdict!r}) was asked again: {_error!r}, {_reads} read(s)")

    # ── ARM 23: an incomplete inventory REFUSES the unlock arm (the #3859 interlock) ────────────
    stale = _inventory(locked={("memex-portal-ai", PORTAL)})
    plan, fails, registry = _drive([_scan1("Systemorph/Fixture", "name: nothing\n")], clean2,
                                   FakeRegistry(stale, FAKE_TAGS), release_enabled=True,
                                   probe=_answers(None, "connection timed out"))
    check(plan.release_candidates,
          "ARM 23: the fixture produced no release candidate, so the arm cannot be shown to be held")
    check(not any(enabled for _, _, enabled in registry.writes),
          "ARM 23: a run whose consumer inventory was INCOMPLETE released a lock. That is the "
          "failure this whole family exists to prevent: an installation that did not answer is "
          "indistinguishable, in the references it contributes, from one that consumes nothing")

    # ── ARM 24: silence is unavailability; only a declaration is retirement ─────────────────────
    check(any("instances.json" in b for b in plan.blockers) or
          any("could not be accounted for" in b for b in plan.blockers),
          "ARM 24: a silent installation neither red nor pointed at the roster")
    plan, fails, registry = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                                   roster={"memex-cloud": ("not-installed", "never stood up", "")},
                                   probe=_answers(None, "no such host"))
    check(not plan.blockers,
          f"ARM 24: a DECLARED not-installed instance still red: {plan.blockers}")
    declared = next(i for i in plan.instances if i.id == "memex-cloud")
    check(declared.state == "not-installed" and declared.reason,
          "ARM 24: the declaration did not reach the report, so the exemption is invisible")

    # ── ARM 24b: the roster REFUSES what it cannot act on, and the committed one is valid ───────
    with tempfile.TemporaryDirectory() as scratch:
        folder = Path(scratch) / ".github" / "acr-retention"
        folder.mkdir(parents=True)
        target = folder / ROSTER_PATH

        def roster_of(document: str) -> tuple[dict, list[str]]:
            target.write_text(document, encoding="utf-8")
            return read_instance_roster(scratch)

        _, problems = roster_of('{"instances": [{"id": "x", "state": "asleep", "reason": "r"}]}')
        check(any("expected one of" in problem for problem in problems),
              "ARM 24b: an unknown roster state was accepted — a typo would silently exempt an "
              "installation from ever having to answer")
        _, problems = roster_of('{"instances": [{"id": "x", "state": "retired"}]}')
        check(any("no `reason`" in problem for problem in problems),
              "ARM 24b: a retirement with no reason was accepted; that is the hand list again")
        _, problems = roster_of('{"instances": [{"state": "retired", "reason": "r"}]}')
        check(any("no `id`" in problem for problem in problems),
              "ARM 24b: a roster entry with no id was accepted")
        target.write_text("{ not json", encoding="utf-8")
        _, problems = read_instance_roster(scratch)
        check(problems, "ARM 24b: an UNREADABLE roster read as an empty one — the same "
                        "not-checked-spelled-as-clean confusion this job exists to remove")
        target.unlink()
        _, problems = read_instance_roster(scratch)
        check(problems, "ARM 24b: a MISSING roster read as an empty one")

    roster, problems = read_instance_roster(str(HERE.parent.parent))
    check(not problems,
          f"ARM 24b: this repository's own {ROSTER_PATH} does not validate: {problems}")

    # ── ARM 24c: the report states the WINDOW it is racing, and cannot state it from nothing ────
    windows, problem = retention_windows(str(HERE.parent.parent))
    check(windows and not problem,
          f"ARM 24c: this repository's own retention record yielded no statement of the window: "
          f"{problem}")
    # Whichever state the record is in, it must SAY which — a window with the `--ago` that defines
    # it, or a declared pause naming what re-enables the task. Never an empty list.
    check(any("--ago" in line for line in windows)
          or (any("PAUSED since" in line for line in windows)
              and any("re-enable when:" in line for line in windows)),
          f"ARM 24c: the record stated neither an `--ago` window nor a declared pause with its "
          f"re-enable condition: {windows}")
    with tempfile.TemporaryDirectory() as scratch:
        empty, problem = retention_windows(scratch)
        check(not empty and problem,
              "ARM 24c: a MISSING retention record reported windows, or reported no problem — "
              "an unstatable window must say so, never print as an empty list")

    # ── ARM 32: another registry is NAMED, and the declaration must be COMPLETE ─────────────────
    # 🚨 THE LIVE CASE. On 2026-09-13 the scheduled run died saying installation `build` "pins no
    # image at all" — while its overlay pinned two images in `cr.meshweaver.cloud`. The lane was
    # red, nothing was locked, and `pause.reEnableWhen` reads "lock-pinned-digests is green", so
    # the false sentence was standing between the fleet and re-enabling cleanup.
    FLEET_UNLOCKABLE = {"cr.meshweaver.cloud": ("fleet-unlockable", "ours, not lockable here")}
    THIRD_PARTY = {"ghcr.io": ("third-party", "somebody else's")}
    foreign_scan = _scan2("Systemorph/Memex", FIXTURE_OVERLAY_FOREIGN,
                          "deployments/aks/build/values.build.public.yaml")
    check([h for h, _, _, _ in foreign_scan.foreign] == ["cr.meshweaver.cloud"] * 2,
          f"ARM 32: the foreign extractor did not see the two `cr.meshweaver.cloud` pins in the "
          f"real overlay shape: {foreign_scan.foreign}")
    check(not foreign_scan.pins,
          f"ARM 32: the ACR extractor claimed a pin from a non-ACR registry: {foreign_scan.pins}")

    plan, _, _ = _drive(clean1, clean2 + [foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers())
    check(any("does not account for" in b and "cr.meshweaver.cloud" in b for b in plan.blockers),
          f"ARM 32: an UNDECLARED registry did not red naming it: {plan.blockers}")
    check(not any("pins no image at all" in b for b in plan.blockers),
          "ARM 32: the run still says an overlay with two pins in it 'pins no image at all'. That "
          "sentence is FALSE and it sends the reader to fix an extractor that is working")

    plan, _, _ = _drive(clean1, clean2 + [foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(not plan.blockers,
          f"ARM 32: a DECLARED fleet-unlockable installation still blocked the run: {plan.blockers}")
    check([i.id for i in plan.instances if i.out_of_scope] == ["build"],
          "ARM 32: a declared out-of-scope installation was not marked as such, so it would be "
          "counted among the answered and read as PROTECTED")

    # ── ARM 20c: from the RECORD only its PORTAL repository joins the running set ───────────────
    # MeshWeaver#3438 / Memex#219, measured 2026-10-10 on push run 38013647613 — the first one
    # carrying the record join: red on `client-b` and the client estate's control/test pair, each
    # "pins 1 repository(ies) in the registry this run locks (hosting-operator) AND images in
    # <their registry> … Half its running set would be protected". The join had taken every
    # in-registry image the record's TEXT mentions, and a record pins its operator here even when
    # its portal lives in a fleet-unlockable registry. The operator is built from its OWN commit,
    # is no part of the portal set `/api/version` names, and AXIS 2 already locks it by its pinned
    # tag. Driven through the PRODUCTION scanner over a real tree, so `record_portals` is filled
    # the way a nightly run fills it.
    def _record_tree(portal_repository: str) -> list[OverlayScan]:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            overlay = root / "deployments" / "aks" / "build" / "values.build.public.yaml"
            overlay.parent.mkdir(parents=True)
            overlay.write_text(FIXTURE_OVERLAY_FOREIGN, encoding="utf-8")
            record = root / "mesh" / "Deployments" / "build.json"
            record.parent.mkdir(parents=True)
            record.write_text(json.dumps({"content": {
                "imageRepository": portal_repository, "pinnedImageTag": "",
                "operator": {"image": "meshweaver.azurecr.io/hosting-operator:1979979"}}}),
                encoding="utf-8")
            return [scan_overlays_local(str(root), "Systemorph/Memex", "meshweaver")]

    operator_only = _record_tree("cr.meshweaver.cloud/memex-portal-ai")
    check(any(repo == "hosting-operator" for repo, _, _ in operator_only[0].pins),
          f"ARM 20c (control): the scanner no longer extracts the record's operator pin, so this "
          f"arm would pass about nothing: {operator_only[0].pins}")
    plan, _, _ = _drive(clean1, clean2 + operator_only, FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(not any("Half its running" in b for b in plan.blockers),
          f"ARM 20c: the record's OPERATOR image was joined to `build`'s running PORTAL set, and "
          f"HALF COVERED fired on an installation whose portal is wholly in a fleet-unlockable "
          f"registry: {plan.blockers}")
    check([i.id for i in plan.instances if i.out_of_scope] == ["build"],
          f"ARM 20c: `build` stopped being out of scope once its record was scanned: "
          f"{[(i.id, i.out_of_scope) for i in plan.instances]}")
    # 🚨 NEGATIVE CONTROL: the same tree with the record's PORTAL in this registry. The portal
    # repository must still join — and with the overlay's images in cr.meshweaver.cloud, that IS
    # half covered — which proves the arm above passed because the operator was excluded, not
    # because the record stopped being read.
    portal_here = _record_tree("meshweaver.azurecr.io/memex-portal-ai")
    plan, _, _ = _drive(clean1, clean2 + portal_here, FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(any("Half its running" in b and "build" in b for b in plan.blockers),
          f"ARM 20c (control): a record naming its PORTAL in this registry was not joined: "
          f"{plan.blockers}")

    # ── ARM 20d: the OVERLAY's operator image does not join the running set either ──────────────
    # Memex#219, measured 2026-10-10 on push run 38054665690 — the first carrying ARM 20c's fix,
    # and still red on two installations of a client estate: each "pins 1 repository(ies) in the
    # registry this run locks (hosting-operator) AND images in <their registry> … Half its running
    # set would be protected". ARM 20c closed the RECORD; these two pin the operator in the
    # OVERLAY, under the chart's `hostingOperator.image`, one on a fixed tag and one floating on
    # `main` — both shapes are driven here, through the PRODUCTION scanner over a real tree.
    def _overlay_tree(operator_tag: str, operator_key: str = "hostingOperator",
                      extra: str = "") -> list[OverlayScan]:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            overlay = root / "deployments" / "aks" / "build" / "values.build.public.yaml"
            overlay.parent.mkdir(parents=True)
            overlay.write_text(
                FIXTURE_OVERLAY_FOREIGN
                + f"{operator_key}:\n"
                  "  enabled: true\n"
                  "  # the operator is published to the shared registry, not the estate's own\n"
                  "  serviceAccount: \"hosting-operator\"\n"
                  f"  image: \"meshweaver.azurecr.io/hosting-operator:{operator_tag}\"\n"
                  "secrets:\n"
                  "  create: false\n" + extra,
                encoding="utf-8")
            return [scan_overlays_local(str(root), "Systemorph/Memex", "meshweaver")]

    for operator_tag in ("1979979", "main"):
        in_overlay = _overlay_tree(operator_tag)
        seen = in_overlay[0].pins + in_overlay[0].floating
        check(any(repo == "hosting-operator" for repo, _, _ in seen),
              f"ARM 20d (control, {operator_tag}): the scanner no longer extracts the overlay's "
              f"operator pin, so AXIS 2 stopped protecting it and this arm passes about nothing: "
              f"{seen}")
        plan, _, _ = _drive(clean1, clean2 + in_overlay, FakeRegistry(_inventory(), FAKE_TAGS),
                            probe=_answers(), dispositions=FLEET_UNLOCKABLE)
        check(not any("Half its running" in b for b in plan.blockers),
              f"ARM 20d ({operator_tag}): the overlay's OPERATOR image was joined to `build`'s "
              f"running PORTAL set, and HALF COVERED fired on an installation whose portal is "
              f"wholly in a fleet-unlockable registry: {plan.blockers}")
        check([i.id for i in plan.instances if i.out_of_scope] == ["build"],
              f"ARM 20d ({operator_tag}): `build` is not out of scope although nothing of its "
              f"portal set is in this registry: "
              f"{[(i.id, i.out_of_scope) for i in plan.instances]}")
    # 🚨 NEGATIVE CONTROL 1: the same image under a key that is NOT the operator's. It must still
    # join — and that IS half covered — so the arm above passed because of WHERE the image is
    # declared, not because `hosting-operator` became a name the join ignores.
    elsewhere = _overlay_tree("1979979", operator_key="sidecar")
    plan, _, _ = _drive(clean1, clean2 + elsewhere, FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(any("Half its running" in b and "build" in b for b in plan.blockers),
          f"ARM 20d (control 1): an in-registry image outside `hostingOperator:` was not joined: "
          f"{plan.blockers}")
    # 🚨 NEGATIVE CONTROL 2: a repository pinned under `hostingOperator:` AND elsewhere in the
    # same overlay stays in the running set — the exclusion is for operator-ONLY repositories, and
    # the block ends at the next top-level key (`secrets:`), not at the end of the file.
    both = _overlay_tree("1979979", extra="other:\n  image: \"meshweaver.azurecr.io/"
                                            "hosting-operator:1979979\"\n")
    plan, _, _ = _drive(clean1, clean2 + both, FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(any("Half its running" in b and "build" in b for b in plan.blockers),
          f"ARM 20d (control 2): a repository also pinned OUTSIDE `hostingOperator:` was dropped "
          f"from the running set: {plan.blockers}")

    # 🚨 A `third-party` disposition must NOT make an installation out of scope: its portal images
    # are then accounted for by nothing that holds our images, which is a different incident.
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(),
                        dispositions={"cr.meshweaver.cloud": ("third-party", "wrong on purpose")})
    check(any("every one of them declared `third-party`" in b for b in plan.blockers),
          f"ARM 32: an installation whose ONLY images are declared third-party passed as out of "
          f"scope — nothing it runs is then accounted for by any registry of ours: {plan.blockers}")
    check(not any(i.out_of_scope for i in plan.instances),
          "ARM 32: a third-party disposition marked an installation OUT OF SCOPE")

    # 🚨 HALF COVERED IS NOT COVERED — the case a per-instance field cannot see.
    both = _scan2("Systemorph/Memex",
                  FIXTURE_OVERLAY_INSTANCE + '\nextra:\n'
                  '  image: "cr.meshweaver.cloud/memex-migration:3.0.0-ci.8411"\n',
                  "deployments/aks/half/values.half.public.yaml")
    plan, _, _ = _drive(clean1, clean2 + [both], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(any("Half its running" in b for b in plan.blockers),
          f"ARM 32: an installation pinning in BOTH registries passed. Its ACR half would be "
          f"locked, the run would report success, and the other half — also what it is RUNNING — "
          f"would be protected by nothing: {plan.blockers}")
    # …and undeclared on a mixed overlay reds too, rather than being skipped because the ACR half
    # is non-empty (the branch a `if not repositories` guard never reaches).
    plan, _, _ = _drive(clean1, clean2 + [both], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers())
    check(any("does not account for" in b for b in plan.blockers),
          f"ARM 32: a mixed-registry overlay with NO declaration was silently accepted because it "
          f"had in-scope repositories: {plan.blockers}")

    # 🚨 THE DECLARATION MUST COVER THE COMPLETE FOREIGN SET. One declared host plus one undeclared
    # one must not read as covered.
    two_hosts = _scan2("Systemorph/Memex",
                       FIXTURE_OVERLAY_FOREIGN + '\nsidecar:\n'
                       '  image: "quay.io/thing/sidecar:9.9"\n',
                       "deployments/aks/two/values.two.public.yaml")
    plan, _, _ = _drive(clean1, clean2 + [two_hosts], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(any("quay.io" in b and "does not account for" in b for b in plan.blockers),
          f"ARM 32: a SECOND, undeclared registry was ignored because the first one was declared — "
          f"the declaration has to cover the whole foreign set: {plan.blockers}")

    # 🚨 A `*.azurecr.io` THAT IS NOT THIS REGISTRY IS FOREIGN. Extracting it as an in-scope
    # repository would look it up in — and lock it against — the wrong registry.
    other_acr = FIXTURE_OVERLAY_INSTANCE.replace("meshweaver.azurecr.io", "somebodyelse.azurecr.io")
    check(not extract_overlay_pins(other_acr, "meshweaver")[0],
          "ARM 32: a pin in a DIFFERENT *.azurecr.io was extracted as this lane's repository")
    check([h for h, _, _ in extract_foreign_pins(other_acr, "meshweaver")]
          == ["somebodyelse.azurecr.io"] * 2,
          f"ARM 32: a pin in a DIFFERENT *.azurecr.io was not reported as foreign: "
          f"{extract_foreign_pins(other_acr, 'meshweaver')}")
    check(len(extract_overlay_pins(FIXTURE_OVERLAY_INSTANCE, "meshweaver")[0]) == 2,
          "ARM 32: this registry's OWN pins stopped being extracted once the host is compared")

    # 🚨 A COMMENT IS PROSE, NOT A PIN — and one of the fleet's two `ghcr.io` references is exactly
    # that. With an undeclared registry now a blocker, matching inside a comment reds over a
    # sentence; this issue's own 2026-09-08 hand count found 11 of 31 tokens in comments.
    commented = ('# ghcr.io/actions/actions-runner:2.337.0 is what the runner is built from\n'
                 + FIXTURE_OVERLAY_FOREIGN)
    check([h for h, _, _ in extract_foreign_pins(commented, "meshweaver")]
          == ["cr.meshweaver.cloud"] * 2,
          f"ARM 32: a reference inside a COMMENT was extracted as a pin: "
          f"{extract_foreign_pins(commented, 'meshweaver')}")
    check(not extract_overlay_pins("# meshweaver.azurecr.io/memex-portal-ai:3.0.0\n",
                                   "meshweaver")[0],
          "ARM 32: an ACR reference inside a COMMENT was extracted as a pin")

    # 🚨 HELM'S SPLIT SHAPE, FOR A FOREIGN REGISTRY. The ACR path has always handled it; without
    # the same for foreign, an overlay written that way extracts as NOTHING and falls back into
    # `pins no image at all` — this bug in its second shape.
    split = """
config:
  memex_portal:
    Hosting__Deployment: "split"
portal:
  image:
    repository: cr.meshweaver.cloud/memex-portal-ai
    tag: "3.0.0-ci.8411"
ingress:
  host: "split.example.cloud"
"""
    check([h for h, _, _ in extract_foreign_pins(split, "meshweaver")] == ["cr.meshweaver.cloud"],
          f"ARM 32: helm's split `repository:`/`tag:` shape produced NO foreign pin, so an overlay "
          f"written that way still falls into 'pins no image at all': "
          f"{extract_foreign_pins(split, 'meshweaver')}")

    # The disposition table itself refuses the shapes that turn it into a blanket exemption.
    with tempfile.TemporaryDirectory() as scratch:
        folder = Path(scratch) / ".github" / "acr-retention"
        folder.mkdir(parents=True)
        target = folder / ROSTER_PATH

        def dispositions_of(document: str):
            target.write_text(document, encoding="utf-8")
            return read_registry_dispositions(scratch)

        _, problems = dispositions_of('{"instances": []}')
        check(any("no `registries` table" in problem for problem in problems),
              f"ARM 32: a roster with NO registries table accounted for every registry: {problems}")
        _, problems = dispositions_of(
            '{"registries": {"x.io": {"disposition": "ignore", "reason": "r"}}}')
        check(any("expected one of" in problem for problem in problems),
              f"ARM 32: an unknown disposition was accepted: {problems}")
        _, problems = dispositions_of(
            '{"registries": {"x.io": {"disposition": "third-party"}}}')
        check(any("no `reason`" in problem for problem in problems),
              f"ARM 32: a registry declared with no reason was accepted: {problems}")
        target.write_text(
            '{"registries": {}, "instances": [{"id": "x", "state": "live",'
            ' "registry": "cr.meshweaver.cloud"}]}', encoding="utf-8")
        _, problems = read_instance_roster(scratch)
        check(any("per-instance `registry`" in problem for problem in problems),
              f"ARM 32: a per-instance `registry` key was accepted — it can never be shown to "
              f"cover every registry the fleet pins in: {problems}")

    dispositions, problems = read_registry_dispositions(str(HERE.parent.parent))
    check(not problems,
          f"ARM 32: this repository's own `registries` table does not validate: {problems}")
    check(set(dispositions) >= {"cr.meshweaver.cloud", "ghcr.io"},
          f"ARM 32: the two hosts measured across the fleet's overlays on 2026-09-13 are not both "
          f"declared: {sorted(dispositions)}")

    # ── ARM 33a: the DRY RUN — the other registry's protected set is DERIVED and PRINTED ────────
    # 🚨 A lock-less registry has no object to write a protected set INTO, so the derivation itself
    # is the entire artifact — and a derivation nobody can read is not one. The nightly run already
    # extracts these references; without this it discards them. The arm drives the REAL `report()`
    # over the real `build` overlay shape and reads what an operator would read.
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), dispositions=FLEET_UNLOCKABLE)
    check(len(plan.foreign_references) == 2,
          f"ARM 33a: the committed references to a registry this lane cannot lock were extracted "
          f"and then DISCARDED, so the one artifact a lock-less registry can have is never "
          f"produced: {plan.foreign_references}")
    _printed = io.StringIO()
    with contextlib.redirect_stdout(_printed):
        report(plan, clean1, clean2 + [foreign_scan], REGISTRY_DEFAULT, _inventory(),
               apply=False, release_enabled=False, root=str(HERE.parent.parent))
    _dry_run = _printed.getvalue()
    check("PROTECTED SET — registries this lane cannot lock" in _dry_run,
          f"ARM 33a: the run printed NO protected set for a registry it cannot lock, so what a "
          f"cleanup there must keep is derivable and unread: {_dry_run[-1500:]}")
    # 🚨 THE DISPOSITION IS PART OF THE LABEL (#4323). The first live run said "a cleanup must
    # KEEP" over `ghcr.io`, a host declared `third-party` where this fleet runs no cleanup at all —
    # the same sentence about a store we retain and a store somebody else retains.
    check("cr.meshweaver.cloud (declared fleet-unlockable): 2 committed reference(s) a cleanup "
          "must KEEP" in _dry_run,
          f"ARM 33a: the protected set did not name the host, its DISPOSITION and its count: "
          f"{_dry_run[-1500:]}")
    check("memex-portal-ai:3.0.0-ci.8411" in _dry_run,
          f"ARM 33a: the protected set printed a COUNT and not the references themselves. A "
          f"number nobody can check against the registry is not a dry run: {_dry_run[-1500:]}")
    # 🚨 AND IT MUST SAY WHAT IT IS NOT. A set complete for images and empty for plugin bundles,
    # reported as one number, is this whole mechanism's failure mode committed by its own report.
    check("PLUGIN BUNDLE family" in _dry_run and "floor, never a complete protected set" in _dry_run,
          f"ARM 33a: the protected set did not print its own INCOMPLETENESS, so a reader would "
          f"take a committed-pins floor for a complete answer: {_dry_run[-1500:]}")
    # 🚨 A `third-party` host gets a DIFFERENT SENTENCE, and the reason is printed with it (#4323).
    # This is the arm that would have caught the first live run: `ghcr.io` was labelled "a cleanup
    # must KEEP" over images this fleet runs no cleanup on — and two of the five turned out to be
    # OURS, on a host declared "never published by this fleet".
    _third_party_scan = _scan2("Systemorph/Memex", FIXTURE_OVERLAY_FOREIGN.replace(
        "cr.meshweaver.cloud", "ghcr.io"),
        "deployments/aks/memex-cloud/values.memexcloud.public.yaml")
    plan, _, _ = _drive(clean1, clean2 + [_third_party_scan],
                        FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                        dispositions={"ghcr.io": ("third-party", "somebody else's")})
    _printed = io.StringIO()
    with contextlib.redirect_stdout(_printed):
        report(plan, clean1, clean2 + [_third_party_scan], REGISTRY_DEFAULT, _inventory(),
               apply=False, release_enabled=False, root=str(HERE.parent.parent))
    _tp = _printed.getvalue()
    check("(declared third-party)" in _tp and "NOT ours to retain" in _tp,
          f"ARM 33a: a THIRD-PARTY host was reported with the same 'a cleanup must KEEP' sentence "
          f"as a store this fleet actually retains: {_tp[-1200:]}")
    check("a cleanup must KEEP" not in _tp.split("(declared third-party)")[-1].split("🚨")[0],
          f"ARM 33a: the third-party block still claims a cleanup must keep its references: "
          f"{_tp[-1200:]}")
    check("so the declaration can be checked against what is really pinned" in _tp,
          "ARM 33a: the third-party block does not say WHY it is listed. Listing is what caught "
          "#4323 — two `systemorph/*` images on a host declared 'never published by this fleet' — "
          "and a count alone would have hidden it")

    # 🚨 AN UNDECLARED HOST GETS NO VERDICT AT ALL (#4324 review). It has already BLOCKED the run;
    # printing its references under "a cleanup must KEEP" hands the reader an actionable-looking
    # list produced by a run that refused — the unknown-reads-as-clean shape, one layer up.
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers())          # no dispositions ⇒ undeclared ⇒ blocked
    check(plan.blockers, "ARM 33a: an UNDECLARED registry did not block the run, so the fallback "
                         "arm below would be testing a state that cannot happen")
    _printed = io.StringIO()
    with contextlib.redirect_stdout(_printed):
        report(plan, clean1, clean2 + [foreign_scan], REGISTRY_DEFAULT, _inventory(),
               apply=False, release_enabled=False, root=str(tempfile.gettempdir()))
    _undeclared = _printed.getvalue()
    check("UNCLASSIFIED" in _undeclared and "NO verdict about them" in _undeclared,
          f"ARM 33a: an UNDECLARED host was reported without saying so: {_undeclared[-1200:]}")
    check("a cleanup must KEEP" not in _undeclared,
          f"ARM 33a: an UNDECLARED host's references were printed under 'a cleanup must KEEP'. The "
          f"run REFUSED; a list that reads as actionable is the worst thing it can emit: "
          f"{_undeclared[-1200:]}")

    check("reported as a blocker: " in _undeclared and "BLOCKED" not in _undeclared.split("UNCLASSIFIED")[1].split("\n")[0],
          f"ARM 33a: a LIVE installation on an undeclared host blocked the run and the report does "
          f"not say which one: {_undeclared[-1200:]}")
    # 🚨 …AND THE SAME HOST IN A REPOSITORY THAT INSTALLS NOTHING BLOCKS NOTHING, SO THE REPORT MAY
    # NOT SAY IT DID (#9193). Run 43537995883 printed "the run is BLOCKED" over two such pins while
    # its one blocker was an unrelated image — an operator reads that as a second thing to fix
    # before anything gets locked. The images here are pinned by a manifest with no installation.
    _uninstalled = _scan2("Systemorph/MeshWeaver.Deploy", FIXTURE_OVERLAY_FOREIGN.replace(
        '    Hosting__Deployment: "build"\n', '    Some__Setting: "x"\n'), "build-host/job.yaml")
    check(not _uninstalled.instances and len(_uninstalled.foreign) == 2,
          f"ARM 33a: the fixture is not a pin outside an installation: {_uninstalled}")
    plan, _, _ = _drive(clean1, clean2 + [_uninstalled], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers())          # no dispositions ⇒ undeclared
    check(not plan.blockers,
          f"ARM 33a: an undeclared host in a repository that installs nothing raised a blocker, so "
          f"no image would be locked over a pin that names no running set: {plan.blockers}")
    _printed = io.StringIO()
    with contextlib.redirect_stdout(_printed):
        report(plan, clean1, clean2 + [_uninstalled], REGISTRY_DEFAULT, _inventory(),
               apply=False, release_enabled=False, root=str(tempfile.gettempdir()))
    _line = next((line for line in _printed.getvalue().splitlines() if "UNCLASSIFIED — " in line), "")
    check("nothing was locked and nothing was deleted" in _line and "NO verdict" in _line,
          f"ARM 33a: the undeclared host is not reported with what happened to it: {_line!r}")
    check("block" not in _line.lower(),
          f"ARM 33a: the report claims a block this run never raised (#9193): {_line!r}")

    # 🚨 EVERY floating tag, not the string `latest` (#4324 review). `main`, `master`, `edge`,
    # `stable` and `nightly` move exactly as `latest` does and are PRESERVED by the extractor.
    # …and every LINE POINTER, which membership alone missed: `3.0.0-latest` is what CD actually
    # publishes and what a record seeded by `ImageLine.PointerFor` names, and it was being locked.
    # …and every DECLARED EDITION LABEL (`.github/release-channels.json`, policy
    # `declared-release-channels`): `3-mac` and `3-enterprise` match neither of the above and were
    # read as pins until the classification consulted the declaration.
    for _moving in sorted(FLOATING_TAGS) + ["3-latest", "3.0-latest", "3.0.0-latest",
                                            "3.0.0-stable", "3-mac", "3-enterprise"]:
        _scan = _scan2("Systemorph/Memex",
                       FIXTURE_OVERLAY_FOREIGN.replace("3.0.0-ci.8411", _moving),
                       "deployments/aks/build/values.build.public.yaml")
        plan, _, _ = _drive(clean1, clean2 + [_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                            probe=_answers(), dispositions=FLEET_UNLOCKABLE)
        _printed = io.StringIO()
        with contextlib.redirect_stdout(_printed):
            report(plan, clean1, clean2 + [_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=str(HERE.parent.parent))
        _out = _printed.getvalue()
        # 🚨 THE CONTROL FIRST, then the check. `check(tag not in out or flagged)` passes VACUOUSLY
        # the day the fixture stops producing that reference — an arm that cannot fail.
        check(f":{_moving}" in _out,
              f"ARM 33a: the fixture produced NO reference tagged `{_moving}`, so the assertion "
              f"below would pass having checked nothing")
        check("a MOVING tag" in _out,
              f"ARM 33a: the floating tag `{_moving}` was printed as an ordinary protected pin. It "
              f"moves exactly as `latest` does, and checking one spelling misses the other five")

    # …and a fleet with no foreign reference prints no such section, rather than an empty one that
    # reads as "nothing needs protecting there".
    plan, _, _ = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers())
    _printed = io.StringIO()
    with contextlib.redirect_stdout(_printed):
        report(plan, clean1, clean2, REGISTRY_DEFAULT, _inventory(),
               apply=False, release_enabled=False, root=str(HERE.parent.parent))
    check("PROTECTED SET — registries this lane cannot lock" not in _printed.getvalue(),
          "ARM 33a: a fleet pinning in NO other registry still printed a protected-set section, "
          "which would read as an empty set rather than an absent question")

    # ── ARM 33: the SECOND question — what DELETES from a registry (#4230) ──────────────────────
    # 🚨 The arm that matters most is the LAST one, and it is the only one that is not about JSON:
    # a `reason` field reads exactly the same on the day a `CronJob` running a blob collection
    # lands beside the registry it describes. So the gate re-derives the CHART, and this drives a
    # sabotaged chart through it. Every arm is falsified in both directions — a good record passes
    # over a non-zero denominator, and each break fires on its own.
    _CHART = "deploy/helm/templates/registry"
    _GOOD_MAINTENANCE = "    maintenance:\n      uploadpurging:\n        enabled: true\n        age: 168h\n"
    # The registry's real ACL shape: the ONE rule carrying `delete` matches the publisher account,
    # and every other rule is pull-only.
    _GOOD_ACL = ('    acl:\n'
                 '      - match: {account: {{ $r.publisherUsername | quote }}}\n'
                 '        actions: ["push", "pull", "delete"]\n'
                 '      - match: {account: "/.+/"}\n'
                 '        actions: ["pull"]\n')

    def _registry_root(scratch: str, registries: dict, *,
                       chart_body: str | None = _GOOD_MAINTENANCE,
                       acl: str = _GOOD_ACL,
                       extra_chart: tuple[str, str] | None = None,
                       extra_workflow: str | None = None,
                       publishing: dict[str, str] | None = None) -> str:
        root = Path(scratch)
        record = root / ".github" / "acr-retention"
        record.mkdir(parents=True, exist_ok=True)
        (record / ROSTER_PATH).write_text(
            json.dumps({"registries": registries, "instances": []}), encoding="utf-8")
        # 🚨 THE PUBLISHING LANES ARE ALWAYS WRITTEN, and by DEFAULT they push only to the registry
        # this lane LOCKS. The publication accounting runs on every invocation of the gate — it has
        # no `if` asking whether its input exists, because that is the trapdoor this repository
        # keeps paying for — so a fixture with no workflows at all would red every arm below over
        # a derivation that read nothing. Pushing solely to `LANE_REGISTRY` leaves these arms
        # testing exactly what they test, and ARM 34 supplies its own `publishing` bodies.
        workflows = root / ".github" / "workflows"
        workflows.mkdir(parents=True, exist_ok=True)
        for name in PUBLISHING_WORKFLOWS:
            if publishing is not None and name not in publishing:
                continue          # a fixture that OMITS a lane, so "renamed away" can be driven
            (workflows / name).write_text(
                (publishing or {}).get(name, f'env:\n  ACR: {LANE_REGISTRY}\n'
                 '    run: |\n'
                 '      docker buildx imagetools create --tag "${{ env.ACR }}/memex-portal-ai:v" '
                 '"${{ env.ACR }}/memex-portal-ai:staging"\n'), encoding="utf-8")
        if chart_body is not None:
            chart = root / _CHART
            chart.mkdir(parents=True, exist_ok=True)
            (chart / "configmap.yaml").write_text(
                "data:\n  config.yml: |\n    storage:\n      delete:\n        enabled: true\n"
                + chart_body + "  auth_config.yml: |\n" + acl, encoding="utf-8")
        if extra_chart:
            (root / _CHART / extra_chart[0]).write_text(extra_chart[1], encoding="utf-8")
        if extra_workflow:
            workflows = root / ".github" / "workflows"
            workflows.mkdir(parents=True, exist_ok=True)
            (workflows / "x.yml").write_text(extra_workflow, encoding="utf-8")
        return scratch

    def _fleet(**overrides) -> dict:
        entry = {
            "disposition": "fleet-unlockable",
            "reason": "ours, and this lane cannot lock it",
            "retention": {
                "rule": "nothing-deletes",
                "cleanupAuthorized": False,
                "reason": "measured; nothing deletes",
                "chart": _CHART,
                "deleteGrantedTo": "publisherUsername",
                "maintenance": {"uploadpurging": "168h"},
                "deleters": [
                    {"mechanism": "uploadpurging", "present": True, "verdict": "incomplete uploads only"},
                    {"mechanism": "blob GC", "present": False, "verdict": "no job anywhere"},
                ],
            },
        }
        entry["retention"].update(overrides.pop("retention", {}))
        entry.update(overrides)
        return {"cr.example": entry}

    def _verdict(registries: dict, **kwargs) -> tuple[int, str]:
        with tempfile.TemporaryDirectory() as scratch:
            root = _registry_root(scratch, registries, **kwargs)
            stdout = io.StringIO()
            with contextlib.redirect_stdout(stdout):
                code = check_registry_retention(root)
            return code, stdout.getvalue()

    # The CONTROL: a well-formed record over a chart that agrees passes, and says what it inspected.
    code, output = _verdict(_fleet())
    check(code == 0, f"ARM 33: a well-formed retention declaration was REJECTED — the gate would "
                     f"red on the fix, which is how a gate stops being read: {output}")
    check("1 chart(s) re-derived" in output,
          f"ARM 33: the passing run re-derived ZERO charts, so the chart arm inspected nothing "
          f"while reporting success: {output}")

    code, output = _verdict({"cr.example": {"disposition": "fleet-unlockable", "reason": "r"}})
    check(code == 1 and "has no `retention` block" in output,
          f"ARM 33: a registry declaring nothing about what DELETES from it passed. That is the "
          f"exact state cr.meshweaver.cloud was in until #4230: {output}")

    code, output = _verdict({})
    check(code == 1 and "ZERO registries were" in output,
          f"ARM 33: an EMPTY registries table passed — zero asked and zero problems read "
          f"identically, which is the confusion this family is made of: {output}")

    code, output = _verdict(_fleet(retention={"rule": "nothing-deletes", "deleters": [
        {"mechanism": "uploadpurging", "present": False, "verdict": "v"},
        {"mechanism": "blob GC", "present": False, "verdict": "v"}]}))
    check(code == 1 and "NOT ONE is `present: true`" in output,
          f"ARM 33: an enumeration in which NOTHING is present passed. It reads exactly like a "
          f"clean one and it inspected nothing: {output}")

    code, output = _verdict(_fleet(retention={"deleters": [
        {"mechanism": "uploadpurging", "present": "true", "verdict": "v"}]}))
    check(code == 1 and "expected true, false or" in output,
          f"ARM 33: `present` as the STRING \"true\" passed. Every `is True` reader in this file "
          f"treats it as absent, so one typed quote mark empties the enumeration: {output}")

    code, output = _verdict(_fleet(retention={"chart": ""}))
    check(code == 1 and "names no `chart`" in output,
          f"ARM 33: a `nothing-deletes` claim with no committed source to re-derive it FROM "
          f"passed — a claim that checks itself passes the day it stops being true: {output}")

    code, output = _verdict(_fleet(retention={"chart": "deploy/helm/templates/moved"}))
    check(code == 1 and "not a directory" in output,
          f"ARM 33: a record pointing at a chart that has MOVED passed, having checked nothing: "
          f"{output}")

    # ── ARM 33h: the chart lives in ANOTHER repository (`chartRepository`, core slimming) ────────
    # Core's pull-request lane cannot read that repository, so it must SAY it re-derived nothing —
    # never print the clean sentence over zero charts — and the other repository's gate, handed its
    # checkout as `chart_root`, must re-derive it exactly as before: a CronJob there is RED.
    elsewhere = _fleet(retention={"chartRepository": "Systemorph/Example.Charts"})
    with tempfile.TemporaryDirectory() as scratch:
        root = _registry_root(scratch, elsewhere, chart_body=None)
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            code = check_registry_retention(root)
        output = stdout.getvalue()
    check(code == 0 and "0 chart(s) re-derived" in output and "chart NOT re-derived on this run" in output,
          f"ARM 33h: a record whose chart lives in another repository either failed core's lane "
          f"(which cannot read it) or passed WITHOUT saying it re-derived nothing: {output}")
    with tempfile.TemporaryDirectory() as scratch, tempfile.TemporaryDirectory() as charts:
        root = _registry_root(scratch, elsewhere, chart_body=None)
        _registry_root(charts, {}, extra_chart=None)          # the other repository's chart, good
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            code = check_registry_retention(root, charts)
        output = stdout.getvalue()
        check(code == 0 and "1 chart(s) re-derived" in output,
              f"ARM 33h: the other repository's gate, given its checkout, did not re-derive the "
              f"chart it holds: {output}")
        (Path(charts) / _CHART / "gc.yaml").write_text("kind: CronJob\n", encoding="utf-8")
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            code = check_registry_retention(root, charts)
        output = stdout.getvalue()
        check(code == 1 and "renders a CronJob" in output,
              f"ARM 33h: a CronJob beside the registry in the chart's NEW home passed — the move "
              f"would have taken the arm that matters most out of the gate: {output}")
        (Path(charts) / _CHART / "gc.yaml").unlink()
        # The chart's home is SWEPT as well as re-derived: a deleter in its scripts or workflows
        # invalidates `nothing-deletes` exactly as one in core would (#7127 review). Both shapes,
        # each with the clean run beside it as the control.
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            code = check_registry_retention(root, charts)
        output = stdout.getvalue()
        check(code == 0 and "deleter sweep per checkout:" in output
              and "Systemorph/Example.Charts (" in output,
              f"ARM 33h: with the CronJob gone, the chart's home did not pass, or the run did not "
              f"name the chart's home in its sweep coverage: {output}")
        for planted, body in (
                (Path(charts) / "deploy" / "aks" / "scripts" / "gc.sh",
                 "#!/bin/sh\nregistry garbage-collect /etc/docker/registry/config.yml\n"),
                (Path(charts) / ".github" / "workflows" / "gc.yml",
                 "jobs:\n  gc:\n    steps:\n      - run: registry garbage-collect --delete-untagged\n")):
            planted.parent.mkdir(parents=True, exist_ok=True)
            planted.write_text(body, encoding="utf-8")
            stdout = io.StringIO()
            with contextlib.redirect_stdout(stdout):
                code = check_registry_retention(root, charts)
            output = stdout.getvalue()
            check(code == 1 and "Systemorph/Example.Charts:" in output
                  and "a blob garbage collection" in output,
                  f"ARM 33h: a `garbage-collect` in the chart's home ({planted.name}) passed — "
                  f"the sweep read core alone while the record says nothing deletes: {output}")
            planted.unlink()
    code, output = _verdict(_fleet(retention={"chartRepository": "not a repo"}))
    check(code == 1 and "is not an `owner/name`" in output,
          f"ARM 33h: a `chartRepository` that names no repository passed: {output}")

    # 🚨 THE ONE THAT IS NOT ABOUT JSON. A blob GC arrives as a scheduled job beside the registry,
    # and the record beside it still reads "nothing deletes".
    code, output = _verdict(_fleet(), extra_chart=("gc.yaml", 'kind: "CronJob"\n'))
    check(code == 1 and "CronJob" in output and "Re-derive" in output,
          f"ARM 33: a CronJob rendered beside a registry the record says nothing deletes from "
          f"passed. That is how `registry garbage-collect` arrives: {output}")
    code, output = _verdict(_fleet(), extra_chart=("gc.yaml", "kind: Job\n"))
    check(code == 1 and "Job" in output,
          f"ARM 33: an UNQUOTED `kind: Job` escaped the chart arm — the chart writes `kind:` both "
          f"ways: {output}")

    # …and the timer that IS there must keep saying what the record says it says.
    code, output = _verdict(_fleet(), chart_body=_GOOD_MAINTENANCE.replace("168h", "24h"))
    check(code == 1 and "retains for 24h" in output,
          f"ARM 33: the deletion window MOVED in the chart and the record did not, and it passed. "
          f"A window that moved without a decision is the whole of #3438: {output}")
    code, output = _verdict(_fleet(), chart_body=_GOOD_MAINTENANCE + "      readonly:\n        enabled: true\n")
    check(code == 1 and "maintenance" in output,
          f"ARM 33: a NEW key under `maintenance:` — the one stanza where a distribution deletes "
          f"on a timer — was accepted without the record ever seeing it: {output}")
    code, output = _verdict(_fleet(), chart_body="    storage:\n      redirect:\n        disable: false\n")
    check(code == 1 and "carries nothing" in output,
          f"ARM 33: the `maintenance:` stanza VANISHING from the chart passed. The record then "
          f"declares a timer that is not there, and nobody learns which: {output}")

    # …and nothing anywhere executes a deletion against a registry.
    code, output = _verdict(_fleet(), extra_workflow="jobs:\n  x:\n    steps:\n      - run: crane delete cr.example/x@sha256:aa\n")
    check(code == 1 and "a crane deletion" in output,
          f"ARM 33: an executable deletion landed in a workflow while the record said nothing "
          f"deletes, and it passed: {output}")
    code, output = _verdict(_fleet(), extra_workflow="jobs:\n  x:\n    steps:\n      - run: curl -X DELETE https://cr.example/v2/x/manifests/sha256:aa\n")
    check(code == 1 and "an HTTP DELETE" in output,
          f"ARM 33: a raw HTTP DELETE against a registry passed: {output}")
    # 🚨 …and the sweep must NOT fire on PROSE. The registry's own ConfigMap explains, in a comment,
    # that blobs go only by `registry garbage-collect`. A sweep that reds on the sentence saying a
    # thing does not happen is the defect this file already paid for on 2026-09-07.
    code, output = _verdict(_fleet(), extra_workflow="# blobs are removed only by `registry garbage-collect`\njobs: {}\n")
    check(code == 0,
          f"ARM 33: a deleter named inside a COMMENT was read as a deleter, so the sentence saying "
          f"a thing does not happen would red the lane: {output}")

    # The disposition and the rule are checked against EACH OTHER, in both directions.
    code, output = _verdict({"x.io": {"disposition": "third-party", "reason": "r", "retention": {
        "rule": "not-ours", "reason": "nothing of ours is there",
        "deleters": [{"mechanism": "m", "present": True, "verdict": "v"}]}}})
    check(code == 1 and "still enumerates `deleters`" in output,
          f"ARM 33: a third-party registry enumerated somebody else's deleters, which reads as a "
          f"verdict about OUR artifacts: {output}")
    code, output = _verdict(_fleet(retention={"rule": "not-ours", "deleters": None}))
    check(code == 1 and "may not carry" in output,
          f"ARM 33: a `fleet-unlockable` registry — one holding OUR images — declared `not-ours`, "
          f"a blanket exemption wearing a retention statement's clothes: {output}")

    # A derived protected set must refuse on incomplete, and the gate holds that rather than review.
    _derived = {"rule": "derived-protected-set", "reason": "a cleanup exists",
                "protectedSet": {"axes": [
                    {"axis": "overlay pins", "derivedFrom": "Systemorph/Memex overlays",
                     "onIncomplete": "refuse"}]},
                "cleanup": {"kind": "ExampleCleanup", "repository": "Systemorph/Example.Plugins",
                            "manual": "Hosting/ExampleCleanup", "runsAs": "publisherUsername"},
                "authorizationBlockedBy": ["blob GC is not built"],
                "deleters": [
                    {"mechanism": "maintenance.uploadpurging", "present": True,
                     "verdict": "incomplete uploads only"},
                    {"mechanism": "manifest DELETE by digest", "present": True,
                     "governedBy": "ExampleCleanup", "verdict": "the named cleanup"},
                    {"mechanism": "blob GC", "present": False, "verdict": "no job anywhere"}]}
    code, output = _verdict(_fleet(retention=dict(_derived)))
    check(code == 0, f"ARM 33: a well-formed derived protected set was rejected: {output}")
    check("1 chart(s) re-derived" in output,
          f"ARM 33c: a `derived-protected-set` record SKIPPED the chart arm. Naming a cleanup must "
          f"not stop the search for a second deleter (MeshWeaver#7530): {output}")

    # ── ARM 33c: the cleanup is NAMED and is the ONE deleter accepted (MeshWeaver#7530) ─────────
    def _derived_with(**changes) -> dict:
        body = json.loads(json.dumps(_derived))
        for key, value in changes.items():
            if value is None:
                body.pop(key, None)
            else:
                body[key] = value
        return body
    code, output = _verdict(_fleet(retention=_derived_with(cleanup=None)))
    check(code == 1 and "names no `cleanup`" in output,
          f"ARM 33c: a `derived-protected-set` record that names no cleanup passed — 'a cleanup "
          f"deletes the complement' with no cleanup named checks nothing: {output}")
    _no_kind = _derived_with()
    del _no_kind["cleanup"]["kind"]
    code, output = _verdict(_fleet(retention=_no_kind))
    check(code == 1 and "has no `kind`" in output,
          f"ARM 33c: a cleanup with no kind passed: {output}")
    _other_principal = _derived_with()
    _other_principal["cleanup"]["runsAs"] = "ciUsername"
    code, output = _verdict(_fleet(retention=_other_principal))
    check(code == 1 and "grants `delete` to" in output,
          f"ARM 33c: a cleanup running as an account the ACL does not grant `delete` passed: {output}")
    _unnamed_deleter = _derived_with()
    _unnamed_deleter["deleters"][1].pop("governedBy")
    code, output = _verdict(_fleet(retention=_unnamed_deleter))
    check(code == 1 and "names neither the cleanup" in output
          and "no `deleters` row is" in output,
          f"ARM 33c: a present deleter attributed to NOTHING passed beside a named cleanup — a "
          f"second deleter nobody derived a protected set for: {output}")
    _second_job = _derived_with()
    _second_job["deleters"][1]["governedBy"] = "SomeOtherJob"
    code, output = _verdict(_fleet(retention=_second_job))
    check(code == 1 and "accepts ONE deleting job" in output,
          f"ARM 33c: a row governed by a SECOND job passed: {output}")
    _absent_job = _derived_with()
    _absent_job["deleters"][1]["present"] = False
    code, output = _verdict(_fleet(retention=_absent_job))
    check(code == 1 and "is a claim that the job runs it" in output,
          f"ARM 33c: a row attributed to the cleanup and marked absent passed: {output}")
    code, output = _verdict(_fleet(retention=_derived_with(authorizationBlockedBy=None)))
    check(code == 1 and "no `authorizationBlockedBy`" in output,
          f"ARM 33c: an unauthorized cleanup that does not say what it waits for passed: {output}")
    code, output = _verdict(_fleet(retention=_derived_with(cleanupAuthorized=True)))
    check(code == 1 and "One of the two is false" in output,
          f"ARM 33c: `cleanupAuthorized: true` beside a non-empty blocker list passed: {output}")
    code, output = _verdict(_fleet(retention=_derived_with(cleanupAuthorized=True,
                                                           authorizationBlockedBy=[])))
    check(code == 0, f"ARM 33c: an authorized cleanup with nothing blocking it was rejected: {output}")
    # …and the chart arm still bites: a CronJob beside the registry is RED under this rule too.
    code, output = _verdict(_fleet(retention=dict(_derived)),
                            extra_chart=("gc.yaml", "kind: CronJob\n"))
    check(code == 1 and "renders a CronJob" in output,
          f"ARM 33c: a CronJob beside the registry passed under `derived-protected-set` — the "
          f"named cleanup became a licence for an unnamed one: {output}")
    _loose = json.loads(json.dumps(_derived))
    _loose["protectedSet"]["axes"][0]["onIncomplete"] = "warn"
    code, output = _verdict(_fleet(retention=_loose))
    check(code == 1 and "DELETES what it could not see" in output,
          f"ARM 33: an axis that merely WARNS when its derivation is incomplete passed. On a "
          f"registry with no lock that is not 'protects less', it is 'deletes more': {output}")
    _empty = json.loads(json.dumps(_derived))
    _empty["protectedSet"]["axes"] = []
    code, output = _verdict(_fleet(retention=_empty))
    check(code == 1 and "names no `protectedSet.axes`" in output,
          f"ARM 33: a cleanup deleting the complement of a set nobody wrote down passed: {output}")

    # ── ARM 33d: the named cleanup's blob GC Job — accepted in EXACTLY one shape (#7530) ────────
    # MeshWeaver.Deploy#237 (Plugins#4370 design 1A) renders `registry garbage-collect` as ONE chart
    # Job inside a read-only window applied by the lease holder. The record names it; the gate must
    # accept that file and nothing near it.
    _gc_job = f"{_CHART}/job-registry-gc.yaml"
    _gc_body = ('{{- if not .Values.readOnly }}{{- fail "garbageCollect needs readOnly" }}{{- end }}\n'
                'apiVersion: batch/v1\nkind: Job\nspec:\n  template:\n    spec:\n      containers:\n'
                '        - args: ["garbage-collect", "/etc/registry/config.yml"]\n')
    _gc_row = {"mechanism": "registry garbage-collect (blob GC)", "present": True,
               "governedBy": "ExampleCleanup", "job": _gc_job, "sites": [_gc_job],
               "protectedBy": {"readOnlyWindow": True, "lease": "ExampleCleanup",
                               "deleteUntagged": False},
               "verdict": "the named cleanup's collect"}

    def _gc_record(**row_changes) -> dict:
        body = json.loads(json.dumps(_derived))
        row = json.loads(json.dumps(_gc_row))
        row.update(row_changes)
        body["deleters"] = [d for d in body["deleters"] if d["mechanism"] != "blob GC"] + [row]
        return body

    def _gc_verdict(retention: dict, job_body: str | None = _gc_body,
                    more: dict[str, str] | None = None) -> tuple[int, str]:
        with tempfile.TemporaryDirectory() as scratch:
            root = _registry_root(scratch, _fleet(retention=retention))
            if job_body is not None:
                (Path(root) / _gc_job).write_text(job_body, encoding="utf-8")
            for relative, text in (more or {}).items():
                target = Path(root) / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text(text, encoding="utf-8")
            stdout = io.StringIO()
            with contextlib.redirect_stdout(stdout):
                code = check_registry_retention(root)
            return code, stdout.getvalue()

    code, output = _gc_verdict(_gc_record())
    check(code == 0 and "accepted at 1 named site(s)" in output,
          f"ARM 33d: the named cleanup's own GC Job, in the accepted shape, was rejected — or "
          f"accepted without saying where: {output}")
    code, output = _verdict(_fleet(retention=json.loads(json.dumps(_derived))),
                            extra_chart=("job-registry-gc.yaml", _gc_body))
    check(code == 1 and "renders a Job" in output,
          f"ARM 33d: a GC Job that NO deleter row names passed under `derived-protected-set`: {output}")
    code, output = _gc_verdict(_gc_record(), job_body=_gc_body.replace("kind: Job", "kind: CronJob"))
    check(code == 1 and "renders a CronJob" in output,
          f"ARM 33d: the named Job turned into a CronJob — a collect on a timer nobody holds the "
          f"lease for — passed: {output}")
    code, output = _gc_verdict(_gc_record(), job_body=_gc_body.replace(
        '"/etc/registry/config.yml"]', '"/etc/registry/config.yml", "--delete-untagged"]'))
    check(code == 1 and "passes `--delete-untagged`" in output,
          f"ARM 33d: the named Job with `--delete-untagged` passed — it removes the untagged "
          f"platform manifests beneath every kept index: {output}")
    code, output = _gc_verdict(_gc_record(), job_body=_gc_body + "  schedule: \"@daily\"\n")
    check(code == 1 and "carries a `schedule:`" in output,
          f"ARM 33d: the named Job with a schedule passed: {output}")
    code, output = _gc_verdict(_gc_record(), job_body=_gc_body.split("\n", 1)[1])
    check(code == 1 and "`fail`s a `garbageCollect` without `readOnly`" in output,
          f"ARM 33d: a GC Job beside a chart that does not refuse a collect outside a read-only "
          f"window passed: {output}")
    for _shape, _guard in (("a YAML comment", '# {{- fail "garbageCollect needs readOnly" }}\n'),
                           ("a Helm comment", '{{/* fail "garbageCollect needs readOnly" */}}\n'),
                           ("a word containing fail", 'failure: garbageCollect without readOnly\n')):
        code, output = _gc_verdict(_gc_record(), job_body=_guard + _gc_body.split("\n", 1)[1])
        check(code == 1 and "`fail`s a `garbageCollect` without `readOnly`" in output,
              f"ARM 33d: a read-only guard that exists only as {_shape} was accepted as the "
              f"chart's refusal (#8080 review): {output}")
    code, output = _gc_verdict(_gc_record(), more={f"{_CHART}/job-other.yaml": "kind: Job\n"})
    check(code == 1 and "job-other.yaml:1 renders a Job" in output,
          f"ARM 33d: a SECOND, unnamed Job beside the named one passed: {output}")
    code, output = _gc_verdict(_gc_record(), more={
        "deploy/scripts/collect.sh": "registry garbage-collect /etc/registry/config.yml\n"})
    check(code == 1 and "collect.sh:1 executes a blob garbage collection" in output,
          f"ARM 33d: `garbage-collect` in a file the row does not list passed: {output}")
    code, output = _gc_verdict(_gc_record(protectedBy={"readOnlyWindow": True,
                                                       "lease": "ExampleCleanup",
                                                       "deleteUntagged": True}))
    check(code == 1 and ".protectedBy is" in output,
          f"ARM 33d: a GC row that does not state read-only + lease + no --delete-untagged "
          f"passed: {output}")
    code, output = _gc_verdict(_gc_record(lease=None, protectedBy=None))
    check(code == 1 and ".protectedBy is None" in output,
          f"ARM 33d: a GC row with no `protectedBy` passed: {output}")
    code, output = _gc_verdict(_gc_record(sites=[]))
    check(code == 1 and "no `sites`" in output,
          f"ARM 33d: a GC row with no sites passed — a blanket acceptance: {output}")
    code, output = _gc_verdict(_gc_record(sites=[_gc_job, "deploy/helm/values.yaml"]))
    check(code == 1 and "deploy/helm/values.yaml is listed as a `garbage-collect` site" in output,
          f"ARM 33d: a STALE site — listed, and spelling no collect — passed: {output}")
    # ORDER: the record lands first, the chart Job second. A declared Job the chart does not render
    # yet is PRINTED, never red — and accepts nothing: a collect elsewhere is still RED.
    code, output = _gc_verdict(_gc_record(), job_body=None)
    check(code == 0 and "is declared and NOT rendered" in output,
          f"ARM 33d: a record naming a Job its chart does not render yet either reddened the "
          f"chart's repository (blocking the PR that adds it) or stayed silent: {output}")
    code, output = _gc_verdict(_gc_record(), job_body=None, more={
        "deploy/scripts/collect.sh": "registry garbage-collect /etc/registry/config.yml\n"})
    check(code == 1 and "collect.sh:1 executes a blob garbage collection" in output,
          f"ARM 33d: a declared-but-unrendered Job made a collect elsewhere acceptable: {output}")

    # ── ARM 33b: the three arms the #4315 review found MISSING ──────────────────────────────────
    # 🚨 (1) UNVERIFIED is not ABSENT. `present: false` used to carry both "measured, and it is not
    # there" and "nobody could look", and the second is the row that matters: the fleet registry's
    # storage account is provisioned outside the chart, so whether a blob lifecycle policy deletes
    # referenced layers cannot be read from any committed file. Filed as `false`, the declaration
    # read as fully measured over an open question.
    _open = {"mechanism": "blob lifecycle policy", "present": UNVERIFIED,
             "verdict": "cannot be read from a committed file",
             "verifiedBy": "one read on the storage account"}
    code, output = _verdict(_fleet(retention={"deleters": [
        {"mechanism": "uploadpurging", "present": True, "verdict": "uploads only"}, _open]}))
    check(code == 0, f"ARM 33b: a declaration carrying an UNVERIFIED mechanism was REJECTED. It "
                     f"must be sayable, or the only way to pass is to file the unknown as a "
                     f"measured absence — which is the defect: {output}")
    check("1 mechanism(s) UNVERIFIED" in output and "blob lifecycle policy" in output,
          f"ARM 33b: an UNVERIFIED mechanism did not PRINT, so a green run over an open question "
          f"reads exactly like a fully measured one: {output}")
    _nameless = dict(_open)
    del _nameless["verifiedBy"]
    code, output = _verdict(_fleet(retention={"deleters": [
        {"mechanism": "uploadpurging", "present": True, "verdict": "uploads only"}, _nameless]}))
    check(code == 1 and "names no `verifiedBy`" in output,
          f"ARM 33b: an unknown with no stated way to answer it passed — indistinguishable from "
          f"one nobody intends to answer: {output}")
    # …and what the unknown BLOCKS is the ACT, not the gate.
    code, output = _verdict(_fleet(retention={"cleanupAuthorized": True, "deleters": [
        {"mechanism": "uploadpurging", "present": True, "verdict": "uploads only"}, _open]}))
    check(code == 1 and "cleanupAuthorized: true" in output and "UNVERIFIED" not in output.split("::error")[0].split("\n")[0],
          f"ARM 33b: a cleanup was AUTHORIZED with a deleter nobody had ruled out. On a registry "
          f"with no lock that is a deleter that may be running beside the cleanup: {output}")
    code, output = _verdict(_fleet(retention={"cleanupAuthorized": None}))
    check(code == 1 and "not a boolean" in output,
          f"ARM 33b: a `nothing-deletes` record that never states whether it authorizes a cleanup "
          f"passed — the next reader supplies the default: {output}")

    # 🚨 (2) THE ACL IS THE ONLY EVIDENCE BEHIND ONE VERDICT, and it was not re-derived at all.
    # "an installation holding an instance key cannot delete" is not a grep result — change the
    # rule carrying `delete` to match every account and the verdict is false with every other arm
    # of this gate still green.
    _OPEN_ACL = ('    acl:\n'
                 '      - match: {account: "/.+/"}\n'
                 '        actions: ["push", "pull", "delete"]\n')
    code, output = _verdict(_fleet(), acl=_OPEN_ACL)
    check(code == 1 and "grants the `delete` action" in output,
          f"ARM 33b: an ACL granting `delete` to EVERY authenticated account passed while the "
          f"record said only the publisher may delete: {output}")
    code, output = _verdict(_fleet(), acl="    acl: []\n")
    check(code == 1 and "ZERO ACL rules" in output,
          f"ARM 33b: an ACL that could not be LOCATED passed. An ACL nobody found is not an ACL "
          f"that grants nothing — the check inspected nothing while reporting success: {output}")
    code, output = _verdict(_fleet(retention={"deleteGrantedTo": ""}))
    check(code == 1 and "names no `deleteGrantedTo`" in output,
          f"ARM 33b: a record resting a verdict on the ACL without saying which principal that "
          f"rule may name passed: {output}")
    check("ACL rule(s) read" in _verdict(_fleet())[1],
          "ARM 33b: the passing run does not print how many ACL rules it read, so zero inspected "
          "and zero bad are the same answer")

    # 🚨 (3) THE SPELLINGS ARE THE COMMAND LINE'S. `curl -XDELETE` and `--request=DELETE` execute
    # identically to the spaced forms and matched nothing.
    for _compact in ("curl -XDELETE https://cr.example/v2/x/manifests/sha256:aa",
                     "curl --request=DELETE https://cr.example/v2/x",
                     "curl -X 'DELETE' https://cr.example/v2/x"):
        code, output = _verdict(
            _fleet(), extra_workflow=f"jobs:\n  x:\n    steps:\n      - run: {_compact}\n")
        check(code == 1 and "an HTTP DELETE" in output,
              f"ARM 33b: `{_compact}` was not seen as a deletion. A sweep defeated by a keystroke "
              f"still prints a denominator and a clean verdict: {output}")

    # 🚨 THE SWEEP IS ONLY EVIDENCE ONCE IT HAS BEEN SHOWN ABLE TO MATCH. Every pattern, over a
    # synthetic file carrying each spelling — the control that a zero over the real repository is
    # a measurement rather than a broken regex.
    with tempfile.TemporaryDirectory() as scratch:
        workflows = Path(scratch) / ".github" / "workflows"
        workflows.mkdir(parents=True)
        (workflows / "all.yml").write_text(
            "a: curl -X DELETE https://r/v2/x/manifests/sha256:aa\n"
            "b: curl --request DELETE https://r/v2/x\n"
            "c: crane delete r/x\n"
            "d: skopeo delete docker://r/x\n"
            "e: regctl manifest delete r/x\n"
            "f: oras manifest delete r/x\n"
            "g: az acr repository delete --name r\n"
            "h: registry garbage-collect /etc/config.yml\n", encoding="utf-8")
        hits, scanned, _ = sweep_for_deleters(scratch)
        check(scanned == 1, f"ARM 33: the deleter sweep scanned {scanned} file(s), not 1 — the "
                            f"denominator it prints would describe nothing")
        check({description for _, _, description, _ in hits} == {
                  description for _, description in DELETER_PATTERNS},
              f"ARM 33: the deleter sweep did not match every spelling it claims to — a zero over "
              f"the real repository would then be a broken regex, not a measurement. Matched: "
              f"{sorted({d for _, _, d, _ in hits})}")

    # And this repository's own declaration validates, over a non-zero denominator.
    check(check_registry_retention(str(HERE.parent.parent)) == 0,
          "ARM 33: this repository's own `registries` retention declaration does not validate")

    # ── ARM 34: what this fleet PUBLISHES to a registry, DERIVED from the lanes (#4323) ──────────
    # 🚨 THE ARM FOR THE DEFECT NO OTHER ARM COULD SEE. `.github/acr-retention/instances.json` said
    # of `ghcr.io` *"never published by this fleet"* and *"Nothing this fleet produces is stored on
    # ghcr.io"*, and BOTH fields validated green — because every arm above asks the record what it
    # says, and nothing asked the WORKFLOWS what they do. Measured 2026-09-15 in the job log of
    # run 34918214035 (02:27Z): main-cd's promote job pushed TWELVE tags across three of our own
    # repositories to `ghcr.io/systemorph/`, on a run like every other promoting run. `release.yml`,
    # the lane #4323 named, had never run at all — 0 runs — so the continuous lane is the whole of
    # the publication and the issue's framing understated it.
    HERE_ROOT = str(HERE.parent.parent)

    # (a) THE MEASUREMENT. Derived from the committed lanes, not from the record it checks.
    _targets, _producers, _problems, _references = publish_targets(HERE_ROOT)
    check(not _problems,
          f"ARM 34: the publication derivation could not read this repository's own lanes: "
          f"{_problems}")
    check(_references > 0,
          "ARM 34: ZERO image references were read across the publishing workflows. A derivation "
          "that parses nothing reports exactly like a fleet that publishes nothing — which is the "
          "sentence #4323 is made of")
    check(_targets.get("ghcr.io") == {"systemorph/memex-portal-ai", "systemorph/memex-migration",
                                      "systemorph/mw-plugin-test", "systemorph/mw-core-tests"},
          f"ARM 34: the four repositories this fleet pushes to ghcr.io were not derived: "
          f"{sorted(_targets.get('ghcr.io', []))}. That set is the fact #4323 turns on")
    check(LANE_REGISTRY in _targets,
          f"ARM 34: the registry this lane LOCKS was not among the derived push targets: "
          f"{sorted(_targets)}. It is skipped by name, and a skip over something that was never "
          f"found is not a skip")
    # 🚨 `--tag` IS NOT THE ONLY PUSH, and this is TWO arms because two separate readers decide it.
    # `cr.meshweaver.cloud` receives every consumer-visible tag through `mirror-image-to-registry.sh`
    # — no `--tag` anywhere on the line — and a publication mechanism the derivation cannot see is a
    # host the accounting never has to ask about, which is this issue one register down.
    check("cr.meshweaver.cloud" in _targets,
          f"ARM 34: the fleet's own registry was not derived as a push target: {sorted(_targets)}. "
          f"Its publications go through mirror-image-to-registry.sh, so a derivation that reads "
          f"only `--tag` sees an entire registry as published-to by nothing")
    # A first-instance repository reaches the ACR through `copy-image-in-acr.sh`, a server-side import
    # with no `--tag` on the line either (#9215).
    check(set(_first_instance_repositories(HERE_ROOT)[0]) <= _targets.get(LANE_REGISTRY, set()),
          f"ARM 34: a declared first-instance repository is not derived as pushed to {LANE_REGISTRY}: "
          f"{sorted(_targets.get(LANE_REGISTRY, set()))} — copy-image-in-acr.sh went unread")
    # …and the SECOND reader: that script's destinations routinely sit on the line AFTER the source,
    # behind a `\`. Measured 2026-09-15 by disabling the join: the host survives (phase D's call is
    # one line) and `mw-plugin-test` DISAPPEARS — so the host's presence proves nothing about
    # continuations and the REPOSITORY SET is what this arm has to assert. An arm whose subject is
    # decided elsewhere passes having checked nothing.
    # `memex-control` is the dedicated control instance's image (Memex docs/control-instance.md,
    # Route A): `control-promote` mirrors the accepted image here, and — like `mw-plugin-test` — its
    # destinations sit on CONTINUATION lines, so it is a second repository the join must not drop.
    # `mw-core-tests` is core's own test image (the set's fifth digest, Doc/Architecture/BuildHosts):
    # CD mirrors it beside the portal and migration images. (`mw-build-host`, the standing build
    # hosts' runner image, is no longer published from here: it moved to MeshWeaver.Deploy's
    # build-host.yml with the rest of the build-host deployment.)
    # Plus every line's DECLARED first-instance repository (policy `line-first-instance`): main-cd
    # `first-instance-first` mirrors `$FIRST_IMAGE`, which ranges over `.github/delivery-lines.json`.
    _first_repos, _first_why = _first_instance_repositories(HERE_ROOT)
    check(not _first_why, f"ARM 34: the declared first-instance repositories cannot be read: {_first_why}")
    with tempfile.TemporaryDirectory() as _fi_tmp:
        _fi_none, _fi_why = _first_instance_repositories(_fi_tmp)
        check(_fi_none == [] and "cannot be read" in _fi_why,
              "ARM 34: an UNREADABLE delivery-lines.json must make `$FIRST_IMAGE` a problem, never an empty range "
              f"(got {_fi_none!r}, {_fi_why!r})")
        (Path(_fi_tmp) / ".github").mkdir()
        (Path(_fi_tmp) / ".github" / "delivery-lines.json").write_text(
            json.dumps({"lines": [{"branch": "x", "firstInstanceImageRepository": "cr.example/evil"}]}))
        _fi_bad, _fi_why = _first_instance_repositories(_fi_tmp)
        check(_fi_bad == [] and "not plain names" in _fi_why,
              f"ARM 34: a non-plain first-instance repository must be refused (got {_fi_bad!r}, {_fi_why!r})")
    check(_targets.get("cr.meshweaver.cloud") == {"memex-portal-ai", "memex-migration",
                                                  "mw-plugin-test", "memex-control", "mw-core-tests",
                                                  *_first_repos},
          f"ARM 34: the fleet's own registry was derived with "
          f"{sorted(_targets.get('cr.meshweaver.cloud', []))} rather than all five repositories "
          f"and the declared first-instance ones {_first_repos}. "
          f"`mw-plugin-test` and `memex-control` reach it through mirror calls whose destinations "
          f"are on the CONTINUATION line, and they are the repositories that vanish when the join "
          f"stops")

    # 🚨 A WORKFLOW SPELLS ONE COMMAND ACROSS LINES TWO WAYS, AND ONLY ONE HAS A BACKSLASH
    # (#4362 review). `main-cd.yml:1260` and `:1416` mirror the portal and migration staging tags to
    # the fleet registry inside a YAML FOLDED scalar — `run: >`, the arguments on the following
    # physical lines, no continuation character anywhere — and read line-by-line those calls
    # publish to NOTHING. Driven as a fixture rather than against the live file so the arm keeps
    # its subject when the workflow moves.
    _folded = ('jobs:\n  x:\n    steps:\n      - name: mirror\n        run: >\n'
               '          .github/scripts/mirror-image-to-registry.sh\n'
               '          "src.example/portal:staging"\n'
               '          "folded.example/portal:staging"\n'
               '      - name: next\n        run: echo done\n')
    _folded_lines = dict(_continued_lines(_folded))
    check(any("mirror-image-to-registry.sh" in line and "folded.example/portal:staging" in line
              for line in _folded_lines.values()),
          f"ARM 34: a YAML FOLDED `run: >` command was not joined, so a publication spelled the way "
          f"main-cd spells its fleet-registry mirrors is derived from nothing: {_folded_lines}")
    check(any("echo done" in line and "mirror-image-to-registry.sh" not in line
              for line in _folded_lines.values()),
          "ARM 34: the folded-scalar join swallowed the SIBLING step. A join that runs past the "
          "block's indentation would merge unrelated commands and invent push targets")

    # 🚨 AND THE HOST MAY BE A PLAIN SHELL VARIABLE. `release.yml` writes `"$ACR/$repo:$VERSION"`
    # off the same top-level `env:` map that main-cd reaches as `${{ env.ACR }}`. Expanding only
    # the expression form left `$ACR` as the host — which has no dot, so the Docker-Hub short-name
    # test DISCARDED it silently: a push target dropped with no error by the one derivation whose
    # job is to make a dropped push target impossible.
    with tempfile.TemporaryDirectory() as scratch:
        lanes = Path(scratch) / ".github" / "workflows"
        lanes.mkdir(parents=True)
        (lanes / "main-cd.yml").write_text(
            'env:\n  ACR: shell.example\n'
            '    run: |\n'
            '      docker buildx imagetools create --tag "$ACR/portal:v" "$ACR/portal:staging"\n',
            encoding="utf-8")
        (lanes / "release.yml").write_text(
            'env:\n  ACR: shell.example\n'
            '    run: |\n'
            '      docker buildx imagetools create --tag "${ACR}/migration:v" "x"\n',
            encoding="utf-8")
        _shell, _, _shell_problems, _ = publish_targets(scratch)
        check(_shell.get("shell.example") == {"portal", "migration"},
              f"ARM 34: a bare `$ACR` / `${{ACR}}` host was not expanded from the workflow's own "
              f"`env:` map: {_shell} {_shell_problems}")

        # …and an UNRESOLVABLE one is a PROBLEM, never a silent discard. The order of the two tests
        # is the whole arm: an unresolved host has no dot, so the short-name test would drop it.
        (lanes / "main-cd.yml").write_text(
            'env:\n  ACR: shell.example\n'
            '    run: |\n'
            '      docker buildx imagetools create --tag "$MYSTERY/portal:v" "x"\n',
            encoding="utf-8")
        _, _, _unresolved, _ = publish_targets(scratch)
        check(any("could not resolve" in problem for problem in _unresolved),
              f"ARM 34: an UNRESOLVED registry host was silently discarded as a Docker Hub short "
              f"name instead of reported. A push target dropped with no error is exactly the "
              f"defect this derivation exists to make impossible: {_unresolved}")

    # (b) THIS REPOSITORY'S OWN RECORD now accounts for all of it.
    _live, _ = check_publication_accounting(HERE_ROOT, json.loads(
        (Path(HERE_ROOT) / ".github" / "acr-retention" / ROSTER_PATH).read_text(encoding="utf-8")
    )["registries"])
    check(not _live,
          f"ARM 34: this repository's own `registries` table does not account for what it "
          f"publishes: {_live}")

    # A lane that pushes to one foreign host, used by every negative below.
    _PUBLISHING = {
        "main-cd.yml": 'env:\n  ACR: ' + LANE_REGISTRY + '\n'
                       '    run: |\n'
                       '      docker buildx imagetools create --tag "ghcr.example/us/portal:v" '
                       '"${{ env.ACR }}/portal:staging"\n',
        "release.yml": 'env:\n  ACR: ' + LANE_REGISTRY + '\n'
                       '    run: |\n'
                       '      docker buildx imagetools create --tag "${{ env.ACR }}/portal:v" '
                       '"${{ env.ACR }}/portal:staging"\n',
    }

    def _published(**overrides) -> dict:
        block = {
            "repositories": ["us/portal"],
            "producedBy": [".github/workflows/main-cd.yml"],
            "runFrom": "no installation",
            "retention": {"rule": "operator-retained", "operator": "Someone Else",
                          "reason": "their store, their retention", "cleanupAuthorized": False},
        }
        block["retention"].update(overrides.pop("retention", {}))
        block.update(overrides)
        return block

    def _mixed(**overrides) -> dict:
        entry = {
            "disposition": "third-party",
            "reason": "what we PULL here is somebody else's",
            "publishes": _published(**overrides.pop("publishes", {})),
            "retention": {"rule": "not-ours", "reason": "scoped to what we pull"},
        }
        entry.update(overrides)
        return {"ghcr.example": entry}

    def _accounting(registries: dict, publishing=_PUBLISHING) -> tuple[int, str]:
        return _verdict(registries, publishing=publishing)

    # 🚨 THE READER THAT ONLY LABELS MUST NOT RAISE, AND MUST NORMALIZE LIKE THE ONE THAT REDS
    # (#4362 review). It runs inside the LIVE locking run, where an AttributeError would replace a
    # named blocker with a stack trace; and a repository written with stray whitespace would satisfy
    # the accounting arm — which strips — while matching nothing here, leaving ARM 34b's blocker
    # silently inert over a declaration that reads complete.
    with tempfile.TemporaryDirectory() as scratch:
        record = Path(scratch) / ".github" / "acr-retention"
        record.mkdir(parents=True)
        (record / ROSTER_PATH).write_text('{"registries": ["not", "a", "mapping"]}',
                                          encoding="utf-8")
        check(read_registry_publications(scratch) == {},
              "ARM 34: a non-mapping `registries` raised or returned a verdict from the lenient "
              "publication reader. `read_registry_dispositions` reds on that shape; this one must "
              "hand the run back its named blocker, never a stack trace")
        (record / ROSTER_PATH).write_text(json.dumps({"registries": {"h.example": {
            "publishes": {"repositories": ["  us/portal  ", ""]}}}}), encoding="utf-8")
        check(read_registry_publications(scratch) == {"h.example": {"us/portal"}},
              f"ARM 34: the publication reader did not strip its repository names the way the "
              f"accounting arm does, so a padded value passes the gate and matches no overlay: "
              f"{read_registry_publications(scratch)}")

    # The CONTROL: a mixed host that declares its publication passes.
    code, output = _accounting(_mixed())
    check(code == 0,
          f"ARM 34: a host that DECLARES what this fleet publishes there was rejected — the gate "
          f"would red on the fix: {output}")
    check("2 registry(ies) pushed to" in output and "1 left for the table to account for" in output,
          f"ARM 34: the passing run printed no publication DENOMINATOR. 'nothing publishes here' "
          f"and 'nothing was parsed' are the same output without one: {output}")

    # 🚨 THE DEFECT ITSELF, as a negative control: `third-party` + `not-ours` over a host we push to.
    _bare = _mixed()
    _bare["ghcr.example"].pop("publishes")
    code, output = _accounting(_bare)
    check(code == 1 and "declares no `publishes` block" in output and "us/portal" in output,
          f"ARM 34: a `third-party` host this fleet PUSHES THREE REPOSITORIES TO passed with a "
          f"retention that says nothing of ours is stored there. That is #4323 exactly, and it "
          f"validated green for a day: {output}")

    # A host we push to that the table does not mention AT ALL.
    code, output = _accounting({"other.example": {
        "disposition": "third-party", "reason": "r",
        "retention": {"rule": "not-ours", "reason": "r"}}})
    check(code == 1 and "does not declare that host at all" in output,
          f"ARM 34: a registry this fleet publishes to and the table never names was accepted: "
          f"{output}")

    # 🚨 A `fleet-unlockable` host needs NO `publishes` — its host-level declaration already says
    # our images live there, and its `retention` block already has to say what keeps them. Without
    # this the accounting would demand a second declaration of the same fact on cr.meshweaver.cloud.
    # (A well-formed `derived-protected-set` — named cleanup, enumeration, chart — so the only
    # question left for this arm is the publication accounting.)
    code, output = _accounting({"ghcr.example": _fleet(
        retention=json.loads(json.dumps(_derived)))["cr.example"]})
    check(code == 0,
          f"ARM 34: a `fleet-unlockable` host was made to declare `publishes` as well, so the "
          f"accounting demands the same fact twice: {output}")

    # EQUALITY IN BOTH DIRECTIONS — a missing repository is the gap, a stale one hides the next one.
    code, output = _accounting(_mixed(publishes={"repositories": ["us/other"]}))
    check(code == 1 and "does not name us/portal" in output and "names us/other" in output,
          f"ARM 34: a publication list that misses what we push AND names what we do not was "
          f"accepted in one or both directions: {output}")

    # The retention statement a publication may make, and the three it may not.
    code, output = _accounting(_mixed(publishes={"retention": {"rule": "nothing-deletes"}}))
    check(code == 1 and "expected one of operator-retained" in output,
          f"ARM 34: a publication into somebody else's store claimed `nothing-deletes` — a rule "
          f"whose evidence is a chart we render and an ACL we own, neither of which exists there: "
          f"{output}")
    code, output = _accounting(_mixed(publishes={"retention": {"operator": ""}}))
    check(code == 1 and "names no `operator`" in output,
          f"ARM 34: 'somebody else keeps it' passed with nobody named: {output}")
    code, output = _accounting(_mixed(publishes={"retention": {
        "deleters": [{"mechanism": "theirs", "present": False, "verdict": "none"}]}}))
    check(code == 1 and "does not operate" in output and "deleters" in output,
          f"ARM 34: a publication block enumerated the OPERATOR'S deleters. We cannot measure them "
          f"from a committed file, so the list would be a verdict about OUR artifacts resting on "
          f"nothing: {output}")
    code, output = _accounting(_mixed(publishes={"retention": {"cleanupAuthorized": True}}))
    check(code == 1 and "cleanupAuthorized" in output,
          f"ARM 34: a record authorized a cleanup in a store this fleet does not operate: {output}")
    # 🚨 AND THE STRING "true" — the spelling this file has already paid for twice, on `inForce`
    # and on `present`. Every `is True` reader treats it as absent, so a check that rejects only
    # the singleton lets it through as though a cleanup were forbidden (#4362 review).
    code, output = _accounting(_mixed(publishes={"retention": {"cleanupAuthorized": "true"}}))
    check(code == 1 and "cleanupAuthorized" in output,
          f"ARM 34: `cleanupAuthorized` written as the STRING \"true\" passed as if it were "
          f"`false`: {output}")
    code, output = _accounting(_mixed(publishes={"retention": {"cleanupAuthorized": None}}))
    check(code == 1 and "cleanupAuthorized" in output,
          f"ARM 34: an ABSENT `cleanupAuthorized` passed — it would default to whatever the next "
          f"reader assumes: {output}")

    # 🚨 A WHOLE-HOST STALE BLOCK (#4362 review). Looping over DERIVED hosts alone meant that if
    # both lanes stopped pushing to a host while its `publishes` block stayed, the host was never
    # visited — so the stale check and every validation beneath it passed having inspected nothing,
    # which reads exactly like a clean record.
    code, output = _verdict(_mixed(), publishing={
        "main-cd.yml": 'env:\n  ACR: ' + LANE_REGISTRY + '\n    run: |\n'
                       '      docker buildx imagetools create --tag "${{ env.ACR }}/portal:v" "x"\n',
        "release.yml": 'env:\n  ACR: ' + LANE_REGISTRY + '\n    run: |\n'
                       '      docker buildx imagetools create --tag "${{ env.ACR }}/portal:w" "x"\n',
    })
    check(code == 1 and "publication record outliving its publication" in output,
          f"ARM 34: a `publishes` block for a host NOTHING pushes to any more was never even "
          f"visited, so it exempted itself: {output}")

    # 🚨 `producedBy` IS HELD TO THE DERIVATION, not to the host's name appearing in the file — a
    # comment satisfies a substring test, and a misattributed producer reads as evidence.
    code, output = _accounting(_mixed(publishes={
        "producedBy": [".github/workflows/main-cd.yml", ".github/workflows/release.yml"]}))
    check(code == 1 and "no image reference to that host is derived" in output,
          f"ARM 34: `producedBy` named a lane that pushes only to the LANE registry as a producer "
          f"of a foreign host, and the substring test accepted it: {output}")
    code, output = _accounting(_mixed(publishes={"producedBy": [".github/workflows/release.yml"]}))
    check(code == 1 and ("does not name" in output or "no image reference" in output),
          f"ARM 34: a lane that DOES push to the host went unnamed by `producedBy` and nothing "
          f"noticed — a producer the record has not seen is a publication nobody reviewed: {output}")

    # `runFrom` — the whole difference between a publication and a source this lane must protect.
    code, output = _accounting(_mixed(publishes={"runFrom": ""}))
    check(code == 1 and "states no `runFrom`" in output,
          f"ARM 34: a publication block left unsaid whether any INSTALLATION runs from it: {output}")

    # `producedBy` has to name a lane that actually pushes THERE.
    code, output = _accounting(_mixed(publishes={"producedBy": [".github/workflows/gone.yml"]}))
    check(code == 1 and "not a file in this repository" in output,
          f"ARM 34: `producedBy` pointed at a moved lane and still checked: {output}")

    # A renamed publishing lane must RED, never quietly derive nothing.
    code, output = _verdict(_mixed(), publishing={"main-cd.yml": _PUBLISHING["main-cd.yml"]})
    check(code == 1 or "release.yml is missing" in output,
          f"ARM 34: a MISSING publishing lane did not red. A derivation that reads one of two "
          f"lanes reports exactly like one that read both: {output}")

    # ── ARM 34b: an installation that RUNS from a publication, and the report that names it ──────
    # 🚨 WITHOUT THIS THE `publishes` BLOCK IS PROSE. A host declared `third-party` about what the
    # fleet PULLS may still hold repositories the fleet PUBLISHES, and an overlay pinning one of
    # THOSE is not a third-party pin — it is an installation running OUR images from a store
    # nothing of ours retains, in the one branch (pins here AND there) that otherwise prints
    # success. It fires on nobody today, which is exactly the claim `publishes.runFrom` makes.
    _publication_scan = _scan2("Systemorph/Memex", FIXTURE_OVERLAY_FOREIGN.replace(
        "cr.meshweaver.cloud", "ghcr.io/systemorph"),
        "deployments/aks/memex-cloud/values.memexcloud.public.yaml")
    plan, _, _ = _drive(clean1, clean2 + [_publication_scan],
                        FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                        dispositions={"ghcr.io": ("third-party", "somebody else's")},
                        publications_root=HERE_ROOT)
    check(any("PUBLISHES rather than retains" in blocker for blocker in plan.blockers),
          f"ARM 34b: an installation pinning `ghcr.io/systemorph/memex-portal-ai` — OUR image, on "
          f"a host declared third-party — was waved through as somebody else's: {plan.blockers}")

    # …and the NEGATIVE control: a genuinely third-party pin on the SAME host still passes. Without
    # it the arm above could be firing on the host rather than on the repository.
    _bootstrap_scan = _scan2("Systemorph/Memex", FIXTURE_OVERLAY_FOREIGN.replace(
        "cr.meshweaver.cloud/memex-portal-ai", "ghcr.io/distribution/distribution").replace(
        "cr.meshweaver.cloud/memex-migration", "ghcr.io/oras-project/oras"),
        "deployments/aks/memex-cloud/values.memexcloud.public.yaml")
    plan, _, _ = _drive(clean1, clean2 + [_bootstrap_scan],
                        FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                        dispositions={"ghcr.io": ("third-party", "somebody else's")},
                        publications_root=HERE_ROOT)
    check(not any("PUBLISHES rather than retains" in blocker for blocker in plan.blockers),
          f"ARM 34b: `ghcr.io/distribution/distribution` — the registry service's own image, which "
          f"cannot come from the registry it boots — was read as one of ours. The arm would then "
          f"be firing on the HOST, and the host is precisely the wrong unit: {plan.blockers}")

    # 🚨 AND THE REPORT MUST NOT PRINT OUR OWN IMAGES UNDER "NOT ours to retain" — that is the
    # record's false sentence reproduced in the one artifact a reader checks it against.
    plan, _, _ = _drive(clean1, clean2 + [_publication_scan],
                        FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                        dispositions={"ghcr.io": ("third-party", "somebody else's")},
                        publications_root=HERE_ROOT)
    _printed = io.StringIO()
    with contextlib.redirect_stdout(_printed):
        report(plan, clean1, clean2 + [_publication_scan], REGISTRY_DEFAULT, _inventory(),
               apply=False, release_enabled=False, root=HERE_ROOT)
    _mirror = _printed.getvalue()
    check("this fleet PUBLISHES here" in _mirror and "published by us" in _mirror,
          f"ARM 34b: the protected-set report did not distinguish OUR OWN repositories on a mixed "
          f"host: {_mirror[-1500:]}")
    _ours_block = _mirror.split("this fleet PUBLISHES here")[-1].split("\n\n")[0]
    check("NOT ours to retain" not in _ours_block,
          f"ARM 34b: the report printed this fleet's own published images under 'declared NOT ours "
          f"to retain' — the record's false sentence, reproduced by the report: {_ours_block}")

    # ── ARM 36: `out-of-estate` — our images in a store outside this fleet's reach (#3438) ──────
    # 🚨 THE RULE EXISTS BECAUSE EVERY OTHER ONE WOULD HAVE BEEN FALSE about A client's estate
    # ACR, and it is SAFE only because a host this fleet PUSHES to cannot take it — derived from
    # the lanes rather than read from the record. Both halves are driven here: the control passes
    # and prints, and each refusal fires on its own.
    def _estate(**overrides) -> dict:
        retention = {
            "rule": "out-of-estate",
            "estate": "the client's own subscription, recorded in Systemorph/Umbrella.Memex",
            "cleanupAuthorized": False,
            "reason": "outside this lane's credential; the answer is theirs to give",
        }
        retention.update(overrides.pop("retention", {}))
        for key in overrides.pop("drop", []):
            retention.pop(key, None)
        entry = {"disposition": "fleet-unlockable",
                 "reason": "a client's estate registry; our images, which this lane "
                           "cannot lock",
                 "retention": retention}
        entry.update(overrides)
        return {"cr.example": entry}

    code, output = _estate_out = _verdict(_estate())
    check(code == 0, f"ARM 36: a well-formed `out-of-estate` declaration was REJECTED. Every other "
                     f"rule is a FALSE sentence about a registry in somebody else's subscription, "
                     f"so a gate that refuses this one leaves the lane red with no true answer "
                     f"available: {output}")
    check("OUT OF ESTATE" in output and "measures nothing about it" in output,
          f"ARM 36: an `out-of-estate` host did not PRINT. A green run over a registry this record "
          f"deliberately says nothing about must not read as a measurement of it — 'not ours to "
          f"answer' and 'clean' are different sentences: {output}")
    code, output = _verdict(_estate(retention={"deleters": [
        {"mechanism": "their purge task", "present": False, "verdict": "we looked once"}]}))
    check(code == 1 and "still enumerates `deleters`" in output,
          f"ARM 36: an `out-of-estate` record enumerated somebody else's deleters. Nothing in this "
          f"repository can re-derive that list, so it is a verdict about OUR artifacts resting on "
          f"nothing — the false reassurance this table exists to refuse: {output}")
    for _estate_value, _label in ((None, "ABSENT"), ({"estate": None}, "null"),
                                  ({"estate": ""}, "empty"), ({"estate": 17}, "a number"),
                                  ({"estate": ["them"]}, "a list")):
        code, output = _verdict(_estate(drop=["estate"]) if _estate_value is None
                                else _estate(retention=_estate_value))
        check(code == 1 and "is not a non-empty string" in output,
              f"ARM 36: 'the answer is somebody else's' passed with the estate {_label}. "
              f"🚨 `str(None)` is the STRING \"None\", so a null estate satisfied a truthiness "
              f"test AND rendered as `decided by: None` — a missing estate wearing the costume of "
              f"a named one, in the line whose whole job is to say WHO answers: {output}")
    for _authorized, _label in ((True, "true"), ("false", 'the STRING "false"'),
                                (None, "absent")):
        code, output = _verdict(
            _estate(drop=["cleanupAuthorized"]) if _authorized is None
            else _estate(retention={"cleanupAuthorized": _authorized}))
        check(code == 1 and "must be exactly `false`" in output,
              f"ARM 36: `cleanupAuthorized` written as {_label} passed on a registry this fleet "
              f"cannot even read. It can never be in a position to authorize deleting there: "
              f"{output}")
    # 🚨 THE TRAPDOOR ARM. A host our own publishing lanes push to may not answer the second
    # question with "somebody else's problem" — that is `nothing-deletes` escaped, and
    # `cr.meshweaver.cloud` is exactly such a host.
    _pushes_elsewhere = {name: ('    run: |\n'
                                '      docker buildx imagetools create --tag '
                                f'"{LANE_REGISTRY}/memex-portal-ai:v" "x"\n'
                                '      docker buildx imagetools create --tag '
                                '"cr.example/memex-portal-ai:v" "x"\n')
                          for name in PUBLISHING_WORKFLOWS}
    code, output = _verdict(_estate(), publishing=_pushes_elsewhere)
    check(code == 1 and "PUSHES its own images" in output,
          f"ARM 36: a host THIS FLEET PUBLISHES TO was allowed to declare `out-of-estate`. That is "
          f"the trapdoor out of `nothing-deletes` the rule may not open, and the one registry it "
          f"would have mattered for is our own: {output}")
    # …and a derivation that cannot be trusted refuses the rule rather than allowing it.
    _no_lane_registry = {name: ('    run: |\n'
                                '      docker buildx imagetools create --tag '
                                '"cr.example/memex-portal-ai:v" "x"\n')
                         for name in PUBLISHING_WORKFLOWS}
    code, output = _verdict(_estate(), publishing=_no_lane_registry)
    check(code == 1 and "could not be trusted" in output,
          f"ARM 36: the rule was ALLOWED on a run whose push-target derivation did not even derive "
          f"`{LANE_REGISTRY}`. The refusal above is the whole of this rule's safety, and a "
          f"derivation that cannot refuse must not permit: {output}")
    code, output = _verdict(_estate(disposition="third-party",
                                    retention={"rule": "out-of-estate"}))
    check(code == 1 and "may not carry" in output,
          f"ARM 36: a `third-party` host — one whose images were never ours — declared that OUR "
          f"images there are somebody else's to retain: {output}")
    # The hosts that use the rule are client estates, and a client estate is declared in the
    # PRIVATE roster (`MW_ACR_PRIVATE_ROSTER`), never in this public file — so the report branch
    # below is driven by the fixture declaration, which carries every field the real one does.
    _committed_registries = _estate()
    _estate_hosts = sorted(host for host, entry in _committed_registries.items()
                           if ((entry.get("retention") or {}).get("rule")) == "out-of-estate")
    check(_estate_hosts,
          "ARM 36: the fixture estate declaration does not use `out-of-estate`, so the report "
          "branch below is driven by nothing")

    # ── ARM 36b: the REPORT says so too, and it names the estate (#4400 review) ─────────────────
    # 🚨 ARM 36 validates the RECORD through `check_registry_retention` and never renders a line.
    # A regression to the old *"a cleanup must KEEP"* wording — a protected-set claim over a
    # registry whose own record says this fleet measures nothing about it — would leave the whole
    # suite green, and the report is the one artifact a reader checks the declaration against.
    # The report reads the record's rules from the ROOT, so the fixture reaches it the way a real
    # estate's line does: through the private roster, merged over the committed file.
    _saved_private = os.environ.get(PRIVATE_ROSTER_ENV)
    os.environ[PRIVATE_ROSTER_ENV] = json.dumps({"registries": _committed_registries})
    if _estate_hosts:
        _estate_host = _estate_hosts[0]
        _estate_scan = _scan2("Systemorph/Estate", FIXTURE_OVERLAY_FOREIGN.replace(
            "cr.meshweaver.cloud", _estate_host),
            "deployments/aks/estate/values.estate.yaml")
        plan, _, _ = _drive(clean1, clean2 + [_estate_scan],
                            FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                            dispositions={_estate_host: ("fleet-unlockable", "their estate")},
                            publications_root=HERE_ROOT)
        _printed = io.StringIO()
        with contextlib.redirect_stdout(_printed):
            report(plan, clean1, clean2 + [_estate_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=HERE_ROOT)
        _estate_report = _printed.getvalue()
        _estate_block = next((line for line in _estate_report.splitlines()
                              if line.strip().startswith(_estate_host)), "")
        check("NOT a protected set" in _estate_block,
              f"ARM 36b: the report printed an `out-of-estate` registry's references as a protected "
              f"set a cleanup must KEEP. That contradicts the declaration printed beside it, in the "
              f"artifact a reader checks the declaration against: {_estate_block or _estate_report[-900:]}")
        check("a cleanup must KEEP" not in _estate_block,
              f"ARM 36b: the KEEP wording survived on an `out-of-estate` host: {_estate_block}")
        _declared_estate = str(
            (_committed_registries[_estate_host].get("retention") or {}).get("estate", ""))
        # 🚨 THE ESTATE IS NAMED IN THE PRIVATE ROSTER, NEVER IN THIS PUBLIC LOG (Plugins#4364).
        # This arm used to require the estate's words on the line — and the real estate's words
        # are the client's subscription and tenant, printed in plain text on every nightly run.
        # The line still says that somebody else decides and where that is recorded; WHO is in the
        # private roster, which is where an auditor reads it.
        check(bool(_declared_estate.strip()) and _declared_estate[:40] not in _estate_block,
              f"ARM 36b: the line printed the PRIVATE roster's estate text into the public log — "
              f"a client's subscription and tenant, in a client's own words, which no log mask "
              f"catches: {_estate_block}")
        check(f"decided by: {PRIVATE_PROSE_PLACEHOLDER}" in _estate_block,
              f"ARM 36b: the line no longer says that the estate is recorded in the private "
              f"roster, so a reader is told that nobody answers rather than where the answer "
              f"is kept: {_estate_block}")
        # 🚨 THE NEGATIVE CONTROL: the branch must be chosen by the RULE, not by the disposition.
        # `cr.meshweaver.cloud` is `fleet-unlockable` too, and its references ARE a protected set.
        _keep_scan = _scan2("Systemorph/Memex", FIXTURE_OVERLAY_FOREIGN,
                            "deployments/aks/build/values.build.public.yaml")
        plan, _, _ = _drive(clean1, clean2 + [_keep_scan],
                            FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                            dispositions={"cr.meshweaver.cloud": ("fleet-unlockable", "ours")},
                            publications_root=HERE_ROOT)
        _printed = io.StringIO()
        with contextlib.redirect_stdout(_printed):
            report(plan, clean1, clean2 + [_keep_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=HERE_ROOT)
        check("a cleanup must KEEP" in _printed.getvalue(),
              "ARM 36b: a `fleet-unlockable` registry whose retention is NOT `out-of-estate` lost "
              "its protected-set sentence, so the new branch is firing on the disposition rather "
              "than on the rule — and `cr.meshweaver.cloud`'s references really are a set a "
              "cleanup must keep")
    os.environ.pop(PRIVATE_ROSTER_ENV, None)
    if _saved_private is not None:
        os.environ[PRIVATE_ROSTER_ENV] = _saved_private

    # ── ARM 31: the decided WINDOW is asserted on the record, and the assertion can fail ────────
    # 🚨 The control that matters is the one this repository's own record FAILED on 2026-09-13:
    # `--ago 7d --keep 10` over `memex-portal-ai`, the image both production portals run. It is
    # driven here as a literal so the arm still fires the day the record is right.
    check(check_window_policy("x.yaml", "  - cmd: acr purge --filter 'memex-portal-ai:.*' "
                                        "--ago 7d --keep 10 --untagged"),
          "ARM 31: the exact step this repository carried until 2026-09-13 — a 7-day window with a "
          "ten-build quota over the image both production portals run — passed the window policy")
    check(any("--keep" in problem for problem in
              check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago 90d "
                                            "--keep 10 --untagged")),
          "ARM 31: a BUILD-COUNT QUOTA beside a generous age window passed. `--keep` counts NEWER "
          "BUILDS, so a repository republished many times a day ages its own manifests out in "
          "hours whatever `--ago` says — the age window cannot replace this half (#3842)")
    check(check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --untagged"),
          "ARM 31: a purge step with NO `--ago` at all passed — no age floor is not a long one")
    check(any("could not be read" in problem for problem in
              check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago forever "
                                            "--untagged")),
          "ARM 31: an UNREADABLE `--ago` passed. A window nobody could parse is a window nobody "
          "checked, and it must never spell the same as one that was checked and was fine")
    check(not check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago 30d "
                                            "--untagged"),
          "ARM 31: the DECIDED window itself was rejected — the gate would red on the fix, which "
          "is how a gate gets muted")
    check(not check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago 720h "
                                            "--untagged"),
          "ARM 31: 720h is 30 days and was rejected; the unit table is what makes this a duration "
          "comparison rather than a string match")
    check(parse_ago_days("7d") == 7 and parse_ago_days("1d12h") == 1.5
          and parse_ago_days("30") is None and parse_ago_days("30dx") is None,
          "ARM 31: the `--ago` parser is wrong — a bare number or a trailing character must be "
          "UNREADABLE, never a silent default")

    # ── ARM 31c: the window is read off the INVOCATION, and both `--keep` spellings count ──────
    # Review findings on #4213, each driven as its own arm.
    check(check_window_policy("x.yaml", "  - cmd: echo --ago 30d; acr purge --filter 'a:.*' "
                                        "--untagged"),
          "ARM 31c: a `--ago` sitting on the LINE but not in the `acr purge` INVOCATION satisfied "
          "the window. A `cmd:` is a shell line and may hold more than one command; the flag that "
          "counts is the one on the command that DELETES")
    check(any("BUILD-COUNT QUOTA" in problem for problem in
              check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago 30d "
                                            "--keep=10 --untagged")),
          "ARM 31c: `--keep=10` passed. It is the same quota as `--keep 10`, and a whitespace-only "
          "match reads the compliant spelling and misses the other")
    check(any("bare" in problem for problem in
              check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago 30d --keep")),
          "ARM 31c: a BARE `--keep` passed — a malformed step is not a compliant one")
    check(check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago --untagged"),
          "ARM 31c: a bare `--ago` with no duration passed, so the window was never checked")
    check(any("--ago 7d" in problem for problem in
              check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago 30d "
                                            "--untagged && acr purge --filter 'b:.*' --ago 7d "
                                            "--untagged")),
          "ARM 31c: a SECOND `acr purge` on the same line escaped the window check — every "
          "invocation deletes, so every invocation is checked")
    check(not check_window_policy("x.yaml", "  - cmd: acr purge --filter 'a:.*' --ago=30d "
                                            "--untagged"),
          "ARM 31c: the `--ago=30d` spelling of a COMPLIANT window was rejected")

    # ── ARM 31e: a purge step is read as TOKENS, so quoting cannot hide a flag or invent one ────
    # 🚨 The two attacks are opposite and both defeat a text search.
    check(check_window_policy("x.yaml", '  - cmd: acr purge --include-"locked" '
                                        "--filter 'a:.*' --ago 30d --untagged")
          == [] and
          any("--include-locked" in tokens for tokens in
              purge_invocations('  - cmd: acr purge --include-"locked" --filter \'a:.*\' '
                                "--ago 30d --untagged")[0]),
          "ARM 31e: `--include-\"locked\"` was not seen as `--include-locked`. The shell joins the "
          "quoted fragment and EXECUTES that option — it deletes every manifest the lock protects "
          "— while matching no search for the literal string")
    check(not purge_invocations('  - cmd: echo "acr purge --filter a:.* --ago 30d --untagged"')[0],
          "ARM 31e: text INSIDE A QUOTED ARGUMENT was read as a purge command. `echo \"acr purge "
          "…\"` deletes nothing, so reporting it as a compliant purge describes a command that "
          "does not run")
    check(purge_invocations("  - cmd: acr purge --filter 'a:.*' --ago 30d")[1] == ""
          and len(purge_invocations("  - cmd: acr purge --filter 'a:.*' --ago 30d")[0]) == 1,
          "ARM 31e: an ordinary single purge stopped being read")
    check(len(purge_invocations("  - cmd: acr purge --filter 'a:.*' --ago 30d && acr purge "
                                "--filter 'b:.*' --ago 7d")[0]) == 2,
          "ARM 31e: a second command after `&&` was not read as its own invocation")
    check(check_window_policy("x.yaml", '  - cmd: acr purge --filter "a:.*  --ago 30d'),
          "ARM 31e: a step with UNBALANCED QUOTES passed. It could not be tokenized at all, which "
          "means nothing in it was checked — and that must never spell the same as compliant")
    check(option_value(["acr", "purge", "--keep=10"], "--keep") == (True, "10")
          and option_value(["acr", "purge", "--keep", "10"], "--keep") == (True, "10")
          and option_value(["acr", "purge", "--keep", "--untagged"], "--keep") == (True, None)
          and option_value(["acr", "purge"], "--keep") == (False, None),
          "ARM 31e: the option reader disagrees with itself across the three spellings")

    # ── ARM 31d: a declaration whose switch is not a BOOLEAN is fail-open, and reds ─────────────
    for block in ("pause", "recordAheadOfRegistry"):
        check(any("not a JSON boolean" in problem for problem in
                  check_in_force_is_boolean({block: {"inForce": "true"}}, block)),
              f"ARM 31d: `{block}.inForce` as the STRING \"true\" was accepted. Every reader asks "
              "`is True`, which is False for a string — so a typed quote mark disarms the "
              "interlock, the overwrite guard and the coherence gate at once, while reading to a "
              "human as if it were armed")
        check(check_in_force_is_boolean({block: {}}, block),
              f"ARM 31d: `{block}` with no `inForce` was accepted; every reader treats its absence "
              "as NOT in force, so it declares nothing while looking like a declaration")
        check(check_in_force_is_boolean({block: "yes"}, block),
              f"ARM 31d: `{block}` as a scalar was accepted")
        check(any("present and null" in problem for problem in
                  check_in_force_is_boolean({block: None}, block)),
              f"ARM 31d: `{block}: null` was treated as NO declaration. `dict.get` answers None "
              "for an absent key and for a written null alike, so a present block declaring "
              "nothing would read exactly like a record that never had one and every reader would "
              "walk past it")
        check(not check_in_force_is_boolean({}, block),
              f"ARM 31d: an ABSENT `{block}` was reported as malformed — absent and wrong are "
              "different, and only one of them is a problem")
        check(not check_in_force_is_boolean({block: {"inForce": False}}, block),
              f"ARM 31d: a well-formed `{block}.inForce: false` was rejected")
    check(any("not a JSON boolean" in problem for problem in check_pause_coherence(
              {"tasks": [{"name": "t", "status": "Enabled"}],
               "pause": {"inForce": "true", "since": "s", "reason": "r", "reEnableWhen": "w"}})),
          "ARM 31d: the coherence gate passed an `Enabled` task sitting under a pause whose "
          "`inForce` is a string — the exact record the apply interlock would also walk past")

    # ── ARM 31b: the PAUSE declaration and the recorded statuses cannot contradict each other ───
    check(any("is recorded `Enabled`" in problem for problem in check_pause_coherence(
              {"tasks": [{"name": "t", "status": "Enabled"}],
               "pause": {"inForce": True, "since": "s", "reason": "r", "reEnableWhen": "w"}})),
          "ARM 31b: a record asserting BOTH an in-force pause and an Enabled purge task passed. "
          "`retention_windows` prints the window and never mentions the pause in that state, so "
          "the contradiction is invisible in the report")
    check(any("no `reEnableWhen`" in problem for problem in check_pause_coherence(
              {"tasks": [{"name": "t", "status": "Disabled"}],
               "pause": {"inForce": True, "since": "s", "reason": "r"}})),
          "ARM 31b: a pause with no re-enable condition passed — that is a retention that stopped, "
          "written as if it were a decision")
    check(check_pause_coherence({"tasks": [{"name": "t", "status": "Disabled"}]}),
          "ARM 31b: every task Disabled with NO declaration passed. A stopped retention and a "
          "stale record read identically, and only one of them is a decision")
    check(not check_pause_coherence({"tasks": [{"name": "t", "status": "Enabled"}]}),
          "ARM 31b: an ordinary running retention with no pause block was rejected")
    check(not check_pause_coherence(
              {"tasks": [{"name": "t", "status": "Disabled"}],
               "pause": {"inForce": True, "since": "s", "reason": "r", "reEnableWhen": "w"}}),
          "ARM 31b: this repository's own paused shape was rejected")

    # ── ARM 24d: a roster that declares one installation TWICE decides nothing, and reds ────────
    with tempfile.TemporaryDirectory() as scratch:
        folder = Path(scratch) / ".github" / "acr-retention"
        folder.mkdir(parents=True)
        (folder / ROSTER_PATH).write_text(
            '{"instances": [{"id": "x", "state": "retired", "reason": "old"},'
            ' {"id": "x", "state": "live", "reason": "back"}]}', encoding="utf-8")
        _, problems = read_instance_roster(scratch)
        check(any("declared TWICE" in problem for problem in problems),
              "ARM 24d: a duplicated roster entry was resolved by array order — which lets a stale "
              f"exemption outlive the line written to end it: {problems}")

    # ── ARM 24e: TWO REPOSITORIES MAY EACH DECLARE A `memex`, and both are asked (#3438) ────────
    # The live defect, as a fixture. `Systemorph/Umbrella.Memex` was created 2026-09-14T21:30Z and
    # its control instance is `memex` too — correctly, it is the client's memex — and the lane died
    # on `declared by two overlays … which host answers for it is ambiguous`. The cost was not the
    # red: it is that NEITHER installation was then asked anything, so `memex` — the one actually
    # exposed to the ACR purge — got no locks either, on a run whose green is `pause.reEnableWhen`.
    _CLIENT_OVERLAY = """
config:
  memex_portal:
    Hosting__Deployment: "memex"
portal:
  image: "cr.meshweaver.cloud/memex-portal-ai:3.0.0-ci.8622"
ingress:
  enabled: true
  host: "globex.example.cloud"
"""
    pair2 = [_scan2("Systemorph/Memex", FIXTURE_OVERLAY_INSTANCE,
                    where="deployments/aks/memex/values.memex.public.yaml"),
             _scan2("Systemorph/Umbrella.Memex", _CLIENT_OVERLAY,
                    where="deployments/aks/memex/values.memex.yaml")]
    plan, _, _ = _drive(clean1, pair2, FakeRegistry(_inventory(), FAKE_TAGS),
                        dispositions={"cr.meshweaver.cloud": ("fleet-unlockable", "ours")})
    check(not any("ambiguous" in b for b in plan.blockers),
          f"ARM 24e: two DIFFERENT repositories each declaring a `memex` still collided. An "
          f"installation id is unique inside one deployments repository and nothing larger: "
          f"{plan.blockers}")
    check(not plan.blockers,
          f"ARM 24e: the cross-repository pair produced blockers: {plan.blockers}")
    check(sorted(i.key for i in plan.instances)
          == ["Systemorph/Memex:memex", "Systemorph/Umbrella.Memex:memex"],
          f"ARM 24e: the two installations were not both built: "
          f"{sorted(i.key for i in plan.instances)}")
    check(sorted(i.label for i in plan.instances)
          == ["Systemorph/Memex:memex", "Systemorph/Umbrella.Memex:memex"],
          "ARM 24e: two installations of the same id were LABELLED the same way, so every error "
          "and every report line about one of them would be about either")
    # 🚨 `next(..., None)` RATHER THAN `next(...)`. Under the pre-fix identity one of these does not
    # exist, and a StopIteration would end the suite on a traceback BEFORE any named failure is
    # printed — a red that says nothing about which arm caught what.
    _ours = next((i for i in plan.instances if i.gh_repo == "Systemorph/Memex"), None)
    _theirs = next((i for i in plan.instances if i.gh_repo == "Systemorph/Umbrella.Memex"), None)
    check(_ours is not None and _theirs is not None,
          "ARM 24e: one of the two repositories' installations was swallowed entirely — which is "
          "the live defect: the second declaration is dropped and the FIRST is never asked either")
    check(_ours is not None and _theirs is not None
          and _ours.host == "memex.example.cloud" and _theirs.host == "globex.example.cloud",
          f"ARM 24e: the two installations did not keep their own ingress hosts: "
          f"{getattr(_ours, 'host', None)} / {getattr(_theirs, 'host', None)}")
    check(_ours is not None and _theirs is not None
          and bool(_ours.manifests) and _theirs.out_of_scope,
          "ARM 24e: the pins did not follow the declaring repository — the one pinning in THIS "
          "ACR must have a protected closure and the one pinning elsewhere must be out of scope, "
          f"got {getattr(_ours, 'manifests', None)} / "
          f"out_of_scope={getattr(_theirs, 'out_of_scope', None)}")

    # ── ARM 24f: ONE repository declaring an id TWICE is still ambiguous, and still reds ────────
    same2 = [_scan2("Systemorph/Memex", FIXTURE_OVERLAY_INSTANCE,
                    where="deployments/aks/memex/values.memex.public.yaml"),
             _scan2("Systemorph/Memex", FIXTURE_OVERLAY_INSTANCE,
                    where="deployments/aks/memex-2/values.memex.public.yaml")]
    plan, _, _ = _drive(clean1, same2, FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("SAME repository" in b and "ambiguous" in b for b in plan.blockers),
          f"ARM 24f: one repository declaring `memex` in two overlays passed. Qualifying identity "
          f"by repository must not disarm the collision it was always about: {plan.blockers}")
    check(len(plan.instances) == 1,
          f"ARM 24f: the duplicate was admitted as a second installation: {len(plan.instances)}")

    # ── ARM 24g: the roster is resolved against `repo:id`, and cannot exempt the wrong one ──────
    plan, _, _ = _drive(clean1, pair2, FakeRegistry(_inventory(), FAKE_TAGS),
                        dispositions={"cr.meshweaver.cloud": ("fleet-unlockable", "ours")},
                        roster={"Systemorph/Umbrella.Memex:memex":
                                ("not-installed", "never stood up", "Systemorph/Umbrella.Memex")})
    _states = {i.gh_repo: i.state for i in plan.instances}
    check(_states == {"Systemorph/Memex": "live",
                      "Systemorph/Umbrella.Memex": "not-installed"},
          f"ARM 24g: a roster entry naming its `repo` reached the wrong installation: {_states}")
    plan, _, _ = _drive(clean1, pair2, FakeRegistry(_inventory(), FAKE_TAGS),
                        dispositions={"cr.meshweaver.cloud": ("fleet-unlockable", "ours")},
                        roster={"memex": ("not-installed", "never stood up", "")})
    check(any("Name the `repo`" in b for b in plan.blockers),
          f"ARM 24g: an UNQUALIFIED roster entry for an id TWO repositories declare was applied "
          f"anyway. One line cannot say which of them is not live, and applying it to both exempts "
          f"an installation nobody wrote it about: {plan.blockers}")
    check(all(i.state == "live" for i in plan.instances),
          "ARM 24g: the ambiguous roster entry exempted an installation while reporting the "
          "ambiguity — a blocker beside an applied exemption is the exemption")
    # …and the two shapes that would collide with the `owner/name:id` key itself.
    with tempfile.TemporaryDirectory() as scratch:
        folder = Path(scratch) / ".github" / "acr-retention"
        folder.mkdir(parents=True)

        def _roster_problems(body: str) -> list[str]:
            (folder / ROSTER_PATH).write_text(body, encoding="utf-8")
            return read_instance_roster(scratch)[1]

        check(any("is not an installation id" in p for p in _roster_problems(
                  '{"instances": [{"id": "Systemorph/X:memex", "state": "retired", '
                  '"reason": "r"}]}')),
              "ARM 24g: an `id` carrying the repository inline was accepted, so it could take the "
              "place of a qualified entry while naming no repository the scan produces")
        check(any("is not an `owner/name`" in p for p in _roster_problems(
                  '{"instances": [{"id": "memex", "repo": "Globex", "state": "retired", '
                  '"reason": "r"}]}')),
              "ARM 24g: a `repo` shorthand was accepted; it matches nothing, so the entry would "
              "exempt nobody while reading as a declaration")

    # ── ARM 24h: the ALIAS PAIR — two entries that RESOLVE to one installation (#4396 review) ───
    # 🚨 The roster reader cannot see this one: `memex` and `Systemorph/Memex:memex` are different
    # KEYS, so its own declared-twice check passes them both, and where that id is unique they
    # resolve to the SAME installation. Assigned in key order, a contradictory `not-installed`
    # would win or lose by repository-name casing — and winning would skip a LIVE installation's
    # probe and its running-set protection while the run reported success.
    plan, _, _ = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                        roster={"memex-cloud": ("not-installed", "stale line", ""),
                                "Systemorph/Memex:memex-cloud":
                                    ("live", "", "Systemorph/Memex")})
    check(any("both resolve to the same installation" in b for b in plan.blockers),
          f"ARM 24h: an unqualified entry and a qualified one for the SAME installation were both "
          f"applied, in key order, with the loser invisible: {plan.blockers}")

    # ── ARM 35: the REPOSITORY roster — the half that stops qualification becoming exemption ────
    # 🚨 WITHOUT THIS ARM THE FIX IS THE NEXT DEFECT. Keying by `gh_repo:id` is what lets two
    # repositories each declare a `memex`; on its own it also means a new deployments repository
    # joins the fleet silently, its installations becoming their own slots unread. Both directions
    # are driven, and the CONTROL — a fleet whose repositories are all declared — must pass, or the
    # arm would be a gate that reds on everything and gets ignored.
    check(not check_repository_roster(pair2, {"Systemorph/Memex": "ours",
                                              "Systemorph/Umbrella.Memex": "theirs"}),
          "ARM 35: a fully declared fleet was refused by the repository roster")
    _missing = check_repository_roster(pair2, {"Systemorph/Memex": "ours"})
    check(any("Umbrella.Memex" in p and "does not name it" in p for p in _missing),
          f"ARM 35: a repository carrying deployment overlays that the `repositories` table does "
          f"not name passed. That is a new deployments repository entering the fleet with nobody "
          f"having read a line about it: {_missing}")
    _stale = check_repository_roster(pair2, {"Systemorph/Memex": "ours",
                                             "Systemorph/Umbrella.Memex": "theirs",
                                             "Systemorph/Gone": "decommissioned in 2019"})
    check(any("Systemorph/Gone" in p and "hides the next one" in p for p in _stale),
          f"ARM 35: a declaration for a repository no overlay answers to passed — a stale line "
          f"that accounts for nothing: {_stale}")
    _unreadable = OverlayScan(gh_repo="Systemorph/Dark", files=0)
    _unreadable.unreadable = "the git tree could not be read"
    check(not check_repository_roster([_unreadable], {}),
          "ARM 35: a repository whose tree could NOT be read was reported as an undeclared one. "
          "An absence read through an unreadable tree is not a measured absence, and build_plan "
          "has already made it a blocker")
    # 🚨 …and it is still REACHED (#4396 review). Leaving it out of `seen` made a CORRECTLY declared
    # repository produce the stale-line blocker as well, which says "no repository the fleet scan
    # reached carries an overlay under that name" about one the scan reached and could not read —
    # a second, contradictory sentence pointing the reader at the wrong file.
    check(not check_repository_roster([_unreadable], {"Systemorph/Dark": "declared, unreadable"}),
          "ARM 35: a DECLARED repository whose tree could not be read was ALSO reported as a stale "
          "declaration. Two contradictory blockers about one repository send the reader to delete "
          "the line that is right")
    # ── the DENOMINATOR: only a full discovery may assert that a declaration names nobody ───────
    _partial = check_repository_roster(pair2, {"Systemorph/Memex": "ours",
                                               "Systemorph/Umbrella.Memex": "theirs",
                                               "Systemorph/NotScannedHere": "elsewhere"},
                                       complete=False)
    check(not _partial,
          f"ARM 35: a PARTIAL scan (`--repos` / `--root`) asserted that a declared repository it "
          f"never looked at is gone. Those modes deliberately scan part of the fleet, so the stale "
          f"direction would red every partial run on a record that is right: {_partial}")
    _partial_strict = check_repository_roster(pair2, {"Systemorph/Memex": "ours"}, complete=False)
    check(any("Umbrella.Memex" in p for p in _partial_strict),
          f"ARM 35: a partial scan stopped holding the repositories IN FRONT OF IT to the table. "
          f"The two directions have different denominators; only one of them needs the whole "
          f"fleet: {_partial_strict}")
    # 🚨 …and WHICH invocations supply that denominator, driven as a pure function because `main()`
    # is argparse and nothing here can falsify it (#4400 review). `--root` wins over `--discover`
    # in the branch that builds the repository list, so the pair is a ONE-repository local scan.
    check(scan_is_complete(True, None), "ARM 35: `--discover` alone was not read as a full fleet")
    check(not scan_is_complete(False, None),
          "ARM 35: `--repos` was read as a full fleet, so a partial list would assert that every "
          "repository it did not name is gone")
    check(not scan_is_complete(False, "/checkout"),
          "ARM 35: `--root` was read as a full fleet")
    check(not scan_is_complete(True, "/checkout"),
          "ARM 35: `--root` WITH `--discover` was read as a full fleet. `--root` wins in the branch "
          "that builds the repository list, so that pair scans ONE repository while claiming the "
          "denominator of the whole fleet — and every declared repository it never looked at would "
          "read as gone")
    # …and the same run must still be RED overall, so the skip above can never be a pass.
    plan, _, _ = _drive(clean1, [_unreadable], FakeRegistry(_inventory(), FAKE_TAGS))
    check(plan.blockers,
          "ARM 35: an unreadable overlay tree produced no blocker at all, so skipping it in the "
          "repository roster WOULD be a silent pass")
    # 🚨 AND THE ARM MUST BE LIVE IN THE HARNESS, not only when a test opts in. `_drive` declares
    # the fixture's own repositories by default, so every arm above runs it; drive the missing case
    # through the FULL path to prove the blocker reaches `plan.blockers` rather than a return value.
    plan, _, _ = _drive(clean1, pair2, FakeRegistry(_inventory(), FAKE_TAGS),
                        dispositions={"cr.meshweaver.cloud": ("fleet-unlockable", "ours")},
                        repositories={"Systemorph/Memex": "ours"})
    check(any("Umbrella.Memex" in b and "does not name it" in b for b in plan.blockers),
          f"ARM 35: the repository roster is not on the decision path — a repository the table "
          f"does not name reached the plan with no blocker: {plan.blockers}")
    # The committed table: it parses, it names every repository the fleet scan found on
    # 2026-09-15, and the committed roster entries resolve against it.
    _repos_table, _repo_problems = read_repository_roster(".")
    check(not _repo_problems,
          f"ARM 35: this repository's own `repositories` table does not validate: {_repo_problems}")
    check({"Systemorph/Memex", "Systemorph/MeshWeaver.Deploy"} <= set(_repos_table),
          f"ARM 35: the committed repositories carrying deployment overlays are not all "
          f"declared: {sorted(_repos_table)}")
    # 🚨 THIS repository is declared exactly when its own tree carries an overlay file. The service
    # charts (s1-extract, whisper, ocr, ollama) were its last ones and moved to MeshWeaver.Deploy, so
    # the declaration went with them: the nightly `--discover` run reds a declaration nothing answers
    # to, and a new overlay file here reds an undeclared repository — this pins both, offline.
    _own_overlays: list[str] = []
    for _dir, _subdirs, _files in os.walk("."):
        _subdirs[:] = [d for d in _subdirs if d not in (".git", "bin", "obj", "node_modules")]
        for _name in _files:
            _rel = os.path.relpath(os.path.join(_dir, _name), ".").replace(os.sep, "/")
            if is_overlay_path(_rel):
                _own_overlays.append(_rel)
    _own_overlays.sort()
    check(bool(_own_overlays) == ("Systemorph/MeshWeaver" in _repos_table),
          f"ARM 35: this repository carries {len(_own_overlays)} overlay file(s) "
          f"({_own_overlays[:4]}) but the `repositories` table "
          f"{'declares' if 'Systemorph/MeshWeaver' in _repos_table else 'does not declare'} it — "
          "the nightly fleet scan would red on exactly this")
    with tempfile.TemporaryDirectory() as scratch:
        folder = Path(scratch) / ".github" / "acr-retention"
        folder.mkdir(parents=True)
        (folder / ROSTER_PATH).write_text('{"instances": []}', encoding="utf-8")
        check(any("no `repositories` table" in p for p in read_repository_roster(scratch)[1]),
              "ARM 35: a roster with NO `repositories` table accounted for every repository — an "
              "absent table and a complete one read identically")
        (folder / ROSTER_PATH).write_text(
            '{"repositories": {"Systemorph/Memex": {}}, "instances": []}', encoding="utf-8")
        check(any("has no `reason`" in p for p in read_repository_roster(scratch)[1]),
              "ARM 35: a repository declared with no reasoning was accepted, which is the hand "
              "list this file exists to replace")
    # 🚨 THE PRIVATE ROSTER (`MW_ACR_PRIVATE_ROSTER`) is where a client estate's qualified entries
    # live, so the qualified path is driven through the merge rather than through the public file:
    # a private `repo`-qualified entry and a private repository reach the readers, and a private
    # line that re-declares a committed key is REFUSED rather than silently replacing it.
    _saved_private = os.environ.pop(PRIVATE_ROSTER_ENV, None)
    try:
        with tempfile.TemporaryDirectory() as scratch:
            folder = Path(scratch) / ".github" / "acr-retention"
            folder.mkdir(parents=True)
            (folder / ROSTER_PATH).write_text(json.dumps({
                "repositories": {"Systemorph/Memex": {"reason": "ours"}},
                "registries": {},
                "instances": [{"id": "build", "state": "live", "reason": "ours"}]}),
                encoding="utf-8")
            os.environ[PRIVATE_ROSTER_ENV] = json.dumps({
                "repositories": {"Systemorph/Umbrella.Memex": {"reason": "a client's"}},
                "instances": [{"id": "memex", "repo": "Systemorph/Umbrella.Memex",
                               "state": "not-installed", "reason": "hand-over template"}]})
            _merged_roster, _merged_problems = read_instance_roster(scratch)
            check(not _merged_problems and any(entry[2] for entry in _merged_roster.values())
                  and "build" in _merged_roster,
                  f"ARM 35: the private roster's qualified entry did not reach the instance reader "
                  f"beside the committed one: {_merged_roster} {_merged_problems}")
            check("Systemorph/Umbrella.Memex" in read_repository_roster(scratch)[0],
                  "ARM 35: the private roster's repository did not reach the repository table")
            # 🚨 Plugins#4364: the private roster's PROSE never reaches a reader, so it can never be
            # printed — a mask is exact and case-sensitive, and prose names a client in its own words.
            os.environ[PRIVATE_ROSTER_ENV] = json.dumps({
                "registries": {"acr.acme.example": {
                    "disposition": "fleet-unlockable", "reason": "ACME's own registry",
                    "retention": {"rule": "out-of-estate", "estate": "AcmeCorp",
                                  "cleanupAuthorized": False, "issue": "x#1"}}},
                "instances": [{"id": "acme-control", "repo": "Systemorph/Umbrella.Memex",
                               "state": "not-installed",
                               "reason": "ACME'S OWN estate, portal.example.com", "note": ""}]})
            _doc = read_roster_document(folder / ROSTER_PATH)
            _text = json.dumps(_doc)
            check("ACME" not in _text and "AcmeCorp" not in _text,
                  f"ARM 35: the private roster's prose reached the readers, so the report prints it "
                  f"into the public log past every mask: {_text}")
            _reg = _doc["registries"]["acr.acme.example"]
            _inst = next(e for e in _doc["instances"] if e.get("id") == "acme-control")
            check(_reg["reason"] == PRIVATE_PROSE_PLACEHOLDER
                  and _reg["retention"]["estate"] == PRIVATE_PROSE_PLACEHOLDER
                  and _inst["reason"] == PRIVATE_PROSE_PLACEHOLDER,
                  f"ARM 35: a private prose field was dropped rather than replaced, so a validator "
                  f"that requires it would red on a well-formed roster: {_doc}")
            check(_reg["disposition"] == "fleet-unlockable" and _reg["retention"]["rule"] == "out-of-estate"
                  and _reg["retention"]["cleanupAuthorized"] is False and _inst["state"] == "not-installed"
                  and _inst["repo"] == "Systemorph/Umbrella.Memex" and _inst["note"] == ""
                  and _reg["retention"]["issue"] == "x#1",
                  f"ARM 35 (control): an identifier, a flag or an empty field of the private roster "
                  f"was rewritten — only prose may be: {_doc}")
            # A prose key holding an OBJECT is still prose all the way down: the readers stringify
            # it and print it, so a word inside it with no whitespace must not survive either.
            _nested = redact_private_prose({"reason": {"tenant": "AcmeCorp", "list": ["AcmeCorp"]}})
            check("AcmeCorp" not in json.dumps(_nested),
                  f"ARM 35: a prose key's nested object kept its words, and the readers print it "
                  f"stringified into the public log: {_nested}")
            # …but it stays an OBJECT (#7599 review): the redaction runs BEFORE the validators, and
            # a malformed `estate: {…}` turned into the placeholder STRING would satisfy the
            # retention check's "a non-empty string" test, so redacting must never repair a shape.
            _shaped = redact_private_prose({"retention": {"estate": {"tenant": "AcmeCorp"}},
                                            "reason": {"AcmeCorp": "retired"}})
            check(isinstance(_shaped["retention"]["estate"], dict) and _shaped["retention"]["estate"]
                  and isinstance(_shaped["reason"], dict) and _shaped["reason"]
                  and "AcmeCorp" not in json.dumps(_shaped),
                  f"ARM 35: a prose key's non-empty OBJECT was redacted into a string, so a private "
                  f"`estate: {{…}}` the retention check must refuse now reads as a well-formed "
                  f"one: {_shaped}")
            # …and its KEYS are prose too: nothing under a prose key is an identifier.
            _keyed = redact_private_prose({"reason": {"AcmeCorp": "retired"},
                                           "notes": [{"AcmeCorp": {"AcmeCorp": 1}}]})
            check("AcmeCorp" not in json.dumps(_keyed),
                  f"ARM 35: a key inside a prose field kept its word, and the readers print it "
                  f"stringified into the public log past every mask: {_keyed}")
            # Padding is not prose: the readers `.strip()` an identifier, so a padded one must keep
            # its value and its verdict, never become the placeholder.
            _padded = redact_private_prose({"id": " acme-x ", "state": " not-installed ",
                                            "repo": " Systemorph/X "})
            check(_padded == {"id": " acme-x ", "state": " not-installed ", "repo": " Systemorph/X "},
                  f"ARM 35 (control): a padded identifier was rewritten as prose, so a roster the "
                  f"readers accept after `.strip()` failed validation: {_padded}")
            check(_doc["instances"][0].get("reason") == "ours",
                  f"ARM 35 (control): the COMMITTED roster's prose was redacted; it is public "
                  f"already and is the reviewed record: {_doc['instances']}")
            os.environ[PRIVATE_ROSTER_ENV] = json.dumps({
                "repositories": {"Systemorph/Memex": {"reason": "overridden"}}})
            _, _clash = read_instance_roster(scratch)
            check(any("could not be read" in p for p in _clash),
                  f"ARM 35: a private line re-declaring a committed repository was accepted: {_clash}")
            os.environ[PRIVATE_ROSTER_ENV] = "{not json"
            _, _bad = read_instance_roster(scratch)
            check(any("could not be read" in p for p in _bad),
                  "ARM 35: a malformed private roster read as an empty one")
            os.environ.pop(PRIVATE_ROSTER_ENV, None)
            _public_only, _ = read_instance_roster(scratch)
            check(set(_public_only) == {"build"},
                  f"ARM 35: with no private roster the committed one was not all there is: {_public_only}")
    finally:
        os.environ.pop(PRIVATE_ROSTER_ENV, None)
        if _saved_private is not None:
            os.environ[PRIVATE_ROSTER_ENV] = _saved_private

    # ── ARM 37: the REGISTRY table, both ways — and the sentence an undeclared host used to get ──
    # 🚨 THE LIVE CASE, AND IT IS THE HALF THAT HAD NEVER BEEN CHECKED. The strict direction
    # (`classify_foreign_registries`) refused correctly on 2026-09-17 and the lane was red for six
    # days. What produced that red was the OTHER direction going unguarded three days earlier:
    # A client's estate was deleted on 2026-09-16 and rebuilt in the client's own subscription and
    # tenant on 2026-09-17 with a new ACR, the overlay moved to it the same morning, and the
    # declaration stayed on `clientacr1.azurecr.io` — a registry that no longer exists
    # in any subscription (measured read-only 2026-09-21: the old subscription holds ZERO
    # registries). A well-formed `disposition`, `reason` and `out-of-estate` retention block about
    # nothing validated green the whole time.
    _live = {"clientacr2.azurecr.io": ("fleet-unlockable", "the client's own ACR")}
    _dead = dict(_live, **{"clientacr1.azurecr.io": ("fleet-unlockable", "gone")})
    _referenced = {"clientacr2.azurecr.io"}
    # The CONTROL first, or the arm is a gate that reds on everything and gets ignored.
    check(not check_registry_roster(_referenced, _live, set(), set()),
          "ARM 37: a registry the fleet actually pins in was called a stale declaration")
    _stale_reg = check_registry_roster(_referenced, _dead, set(), set())
    check(any("clientacr1" in p and "NOTHING in the fleet answers to it" in p
              for p in _stale_reg),
          f"ARM 37: a declaration for a registry no overlay pins, nothing publishes to and no lane "
          f"pushes to PASSED. That is exactly the line that stood for six days while the lane "
          f"refused over the ACR that replaced it: {_stale_reg}")
    # 🚨 THE THREE WAYS A HOST IS ANSWERED FOR, each driven on its own — because using overlay
    # references ALONE would deadlock this arm against `check_publication_accounting`: that gate
    # reds when a `publishes` block has no publication, and this one would red when the block's host
    # has no overlay pin. Two gates, opposite demands, one line.
    check(not check_registry_roster(set(), {"ghcr.io": ("third-party", "mixed")},
                                   publishes={"ghcr.io"}, pushed_to=set()),
          "ARM 37: a host whose `publishes` block is what accounts for it was called stale — the "
          "publication gate owns that half and already reds on a block nothing pushes to")
    check(not check_registry_roster(set(), {"cr.meshweaver.cloud": ("fleet-unlockable", "ours")},
                                   publishes=set(), pushed_to={"cr.meshweaver.cloud"}),
          "ARM 37: a host this fleet PUSHES to was called stale. `cr.meshweaver.cloud` carries no "
          "`publishes` block (its disposition already says our images live there), so overlay "
          "references alone would demand deleting the line the publication gate demands exists")
    # …and the DENOMINATOR, exactly as for the repository table: only a full discovery may say that
    # nothing answers to a declaration.
    check(not check_registry_roster(_referenced, _dead, set(), set(), complete=False),
          "ARM 37: a PARTIAL scan (`--repos` / `--root`) asserted that a declared registry it never "
          "looked at is gone — that would red every partial run on a record that is right")
    # 🚨 AND THE LANE'S OWN REGISTRY IS NOT A STALENESS QUESTION. Pins to it are extracted as
    # IN-SCOPE repositories and never reach the foreign set, so "nothing references it" would be a
    # true sentence about the wrong thing; both dispositions are false about the subject of the
    # script, so the entry is the defect.
    _own = check_registry_roster(set(), {LANE_REGISTRY: ("third-party", "wrong on purpose")},
                                 set(), {LANE_REGISTRY})
    check(any("THIS LANE LOCKS" in p for p in _own),
          f"ARM 37: the registry this lane locks was declared as a foreign host and accepted — or "
          f"reported as merely unreferenced, which sends the reader to add an overlay pin: {_own}")
    # 🚨 ON THE DECISION PATH, not merely a return value: the full harness must carry the blocker.
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(),
                        dispositions=dict(FLEET_UNLOCKABLE,
                                          **{"gone.example.io": ("third-party", "deleted")}))
    check(any("gone.example.io" in b and "NOTHING in the fleet answers to it" in b
              for b in plan.blockers),
          f"ARM 37: the registry roster is not on the decision path — a stale declaration reached "
          f"the plan with no blocker: {plan.blockers}")
    # …and this repository's own table declares no entry for the registry it locks.
    _own_table, _ = read_registry_dispositions(".")
    check(LANE_REGISTRY not in _own_table,
          f"ARM 37: this repository's own `registries` table declares `{LANE_REGISTRY}`, the "
          "registry this lane locks, as a foreign host")

    # 🚨 UNDECLARED IS NOT `third-party`, AND THE LANE SAID IT WAS FOR SIX DAYS. `classify_foreign_
    # registries` blocks and `continue`s before assigning `unlockable_registries`, so
    # `resolve_running_sets` read that empty list as "declared, and none fleet-unlockable" and
    # printed *"every one of them declared `third-party`"* about a host the record never mentioned —
    # one line below the blocker saying the record does not account for it. A reader believing the
    # first looks for the entry to change; a reader believing the second concludes somebody already
    # decided the images are not ours. The run's VERDICT was right either way, which is why nothing
    # caught it. ARM 32 holds the other side: a host genuinely declared `third-party` must still get
    # the third-party sentence.
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers())          # no dispositions ⇒ undeclared
    check(not any("every one of them declared `third-party`" in b for b in plan.blockers),
          f"ARM 37: an UNDECLARED registry was reported as 'declared `third-party`'. The report is "
          f"then stating a classification that does not exist, in the one artifact a reader checks "
          f"the record against: {plan.blockers}")
    check(any("not declared in" in b and "at all" in b
              and "cannot say whether ANY registry accounts for what it is running" in b
              for b in plan.blockers),
          f"ARM 37: the undeclared case lost its own sentence about the consequence, so the branch "
          f"either says nothing or says something false: {plan.blockers}")
    check(not any(i.out_of_scope for i in plan.instances),
          "ARM 37: an installation whose registry is UNDECLARED was marked OUT OF SCOPE — an "
          "unknown host would then read as a declared exemption, which is the whole failure mode")

    # 🚨 ARM 37b: AN UNREADABLE OVERLAY TREE STANDS THE STALE DIRECTION DOWN (#5156 review). The
    # first cut passed `fleet_is_complete` straight through, and that flag stays TRUE on a
    # `--discover` whose scan hit a repository it could not read. A declaration answered for only by
    # an overlay in THAT repository then reads as answered for by nothing, and the arm prints a false
    # cause beside the real unreadable-repository blocker — #4396's lesson, one table over: two
    # contradictory blockers about one thing send the reader to delete the line that is right.
    _dark = OverlayScan(gh_repo="Systemorph/Dark", files=0)
    _dark.unreadable = "the git tree could not be read"
    check(not check_registry_roster(set(), _dead, set(), set(),
                                    unreadable=("Systemorph/Dark",)),
          "ARM 37b: a declared registry was called STALE on a scan that could not read one of the "
          "fleet's overlay trees. The reference may be in there; `complete` does not cover this, "
          "because a full --discover stays complete when a tree is unreadable")
    # …and the sibling's remedy is NOT available here, which is why it takes its own argument: a
    # repository's identity is its NAME, so an unreadable one can be counted as reached; a registry's
    # reference lives INSIDE the unread file, so there is no host to credit.
    check(check_registry_roster(set(), _dead, set(), set()),
          "ARM 37b: with every tree readable the stale direction must still assert — standing it "
          "down unconditionally would be the skip-trapdoor, not the fix")
    # 🚨 THE STRICT DIRECTION IS UNTOUCHED BY AN UNREADABLE TREE. An unreadable tree may buy a
    # MISSING assertion; it may never buy a WIDENING, so an undeclared host in front of the run
    # still reds — driven through the full path, with the dark repository in the scan.
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan, _dark],
                        FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers())
    check(any("does not account for" in b for b in plan.blockers),
          f"ARM 37b: an UNDECLARED registry stopped reding because some other repository's tree "
          f"could not be read: {plan.blockers}")
    # 🚨 AND THE STALE HALF ON THE SAME PATH, WITH SOMETHING THAT COULD ACTUALLY GO STALE. Driving
    # this with no dispositions would assert the absence of a blocker over an EMPTY table — a
    # control that cannot fail, which is the shape this file exists to refuse. So a ghost IS
    # declared, and the assertion is that the unread tree stands the arm down anyway.
    _ghost = dict(FLEET_UNLOCKABLE, **{"gone.example.io": ("third-party", "deleted")})
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan, _dark],
                        FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                        dispositions=_ghost)
    check(not any("NOTHING in the fleet answers to it" in b for b in plan.blockers),
          f"ARM 37b: the harness does not derive the unreadable-tree denominator the way run() "
          f"does, so the stale arm fired over an unread tree on the real decision path: "
          f"{plan.blockers}")
    # …and the SAME fixture with every tree readable must produce it, or the arm above is measuring
    # nothing but a fixture that never had a stale host in it.
    plan, _, _ = _drive(clean1, clean2 + [foreign_scan],
                        FakeRegistry(_inventory(), FAKE_TAGS), probe=_answers(),
                        dispositions=_ghost)
    check(any("gone.example.io" in b and "NOTHING in the fleet answers to it" in b
              for b in plan.blockers),
          f"ARM 37b: the control is vacuous — the same declaration does not red even with every "
          f"tree readable, so the arm above proves nothing about the unreadable one: "
          f"{plan.blockers}")

    # 🚨 ARM 37c: THE DIAGNOSTIC NAMES THE HOST IT IS ABOUT, AND NO OTHER (#5156 review). The first
    # cut embedded the client's old hostname and the incident's own narrative in the generic blocker,
    # so a DIFFERENT stale declaration would be reported with a sentence asserting that a specific
    # other registry had replaced it — a false statement pointing an operator at the wrong registry,
    # which is the exact defect class this whole diff removes.
    _other = check_registry_roster(set(), {"someoneelse.example.io": ("third-party", "gone")},
                                   set(), set())
    check(len(_other) == 1 and "someoneelse.example.io" in _other[0],
          f"ARM 37c: the stale blocker did not name the host it is about: {_other}")
    check("clientacr1" not in _other[0] and "clientacr2" not in _other[0],
          f"ARM 37c: the generic stale blocker still names a registry from the incident it was "
          f"written for. On any other host that is a false claim about a replacement: {_other}")

    # ── ARM 25: a roster entry naming nobody is a stale exemption, and reds ─────────────────────
    plan, _, _ = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                        roster={"ghost": ("retired", "decommissioned in 2019", "")})
    check(any("ghost" in b and "exempts nothing" in b for b in plan.blockers),
          f"ARM 25: a roster entry for an installation no overlay declares did not red: {plan.blockers}")

    # ── ARM 25b: a non-live declaration whose portal ANSWERS is stale, and reds (#3848) ─────────
    # ARM 25 covers an exemption naming NOBODY. This covers the other half, which is the one that
    # actually happened: an exemption naming a real installation that has since been stood up. The
    # `fabrikam` line said "never installed — fabrikam.example.com has no DNS record (measured
    # 2026-09-12)" and "Delete this entry the day it is provisioned"; fabrikam went live 2026-09-16
    # and answered for five days while this file still exempted it, so its running images were
    # protected by nothing here and the combo roster derived from this same file covered it
    # nowhere. Nothing contradicted the line, because a non-live installation was never asked.
    plan, _, _ = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                        roster={"memex-cloud": ("not-installed", "never stood up", "")})
    check(any("memex-cloud" in b and "ANSWERS" in b for b in plan.blockers),
          f"ARM 25b: an exemption for a portal that ANSWERS did not red — the stale half of a "
          f"hand-maintained file fails in the looser direction and silently: {plan.blockers}")

    # …and the NEGATIVE control, which is what makes the arm above a test rather than a tautology:
    # an exemption that is still TRUE stays silent. The same roster, the same fixture, and the one
    # thing changed is that nothing answers at that host.
    plan, _, _ = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                        roster={"memex-cloud": ("not-installed", "never stood up", "")},
                        probe=_answers(None, "no such host"))
    check(not any("ANSWERS" in b for b in plan.blockers),
          f"ARM 25b: a still-true exemption was reported as stale, which would make the arm above "
          f"fire on every declaration and train its reader to delete correct lines: {plan.blockers}")

    # ── ARM 26: an installation running an image the registry no longer carries reds ────────────
    plan, _, _ = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers("9" * 40))
    check(any("NO manifest" in b and "memex-cloud" in b for b in plan.blockers),
          f"ARM 26: a running set absent from the registry did not red: {plan.blockers}")

    # ── ARM 27: the EXTRACTOR is controlled on every run, not inferred from the fleet ───────────
    # The 2026-09-12 failure, both ways round. A fleet-shaped absolute ("six repositories pin, so
    # zero is impossible") expired the day #3842 moved the satellites to run-time resolution, and
    # reddened the protection lane two hours before the purge. An instrument-shaped one cannot.
    empty_fleet = [_scan1("Systemorph/Resolver", """
name: resolves-at-runtime
env:
  MW_TEST_IMAGE: meshweaver.azurecr.io/mw-plugin-test
  MW_PORTAL_IMAGE: meshweaver.azurecr.io/memex-portal-ai
""")]
    plan, fails, _ = _drive(empty_fleet, clean2, FakeRegistry(_inventory(), FAKE_TAGS))
    check(not any("AXIS 1" in b for b in plan.blockers),
          f"ARM 27: a fleet that legitimately stopped pinning digests red on AXIS 1: {plan.blockers}")
    check(plan.axis1_image_repos == 1,
          f"ARM 27: the repository naming a platform image was not counted: {plan.axis1_image_repos}")

    nothing = [_scan1("Systemorph/Nothing", "name: no images here\n")]
    plan, _, _ = _drive(nothing, clean2, FakeRegistry(_inventory(), FAKE_TAGS))
    check(any("ZERO repositories naming a platform image" in b for b in plan.blockers),
          f"ARM 27: a fleet reaching for NO platform image at all did not red: {plan.blockers}")

    original_extract = consistency.extract
    try:
        consistency.extract = lambda filename, text: ([], [], [], None, [])
        problems = extractor_control()
    finally:
        consistency.extract = original_extract
    check(any("STOPPED MATCHING" in problem for problem in problems),
          "ARM 27: the digest extractor was broken and the control did not notice — which would "
          "make every 'no pins found' answer in the run worthless while it stayed green")

    # ── ARM 28: a tag lock that did not TAKE is a failure, not a count ──────────────────────────
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    registry.writes_take = False
    plan, fails, registry = _drive(clean1, clean2, registry)
    check(any("the tag lock WRITE succeeded" in f for f in fails),
          f"ARM 28: a tag lock that did not move the attribute was counted as protection: {fails}")
    check(plan.tags_locked_now == 0,
          "ARM 28: tag locks were COUNTED although none took")


    # ── ARM 30: a LOCKED INDEX DOES NOT PROTECT ITS CHILDREN, so the closure is protected ───────
    # Read verbatim from Azure/acr-cli `GetUntaggedManifests`: the `continue` for a locked manifest
    # comes BEFORE the walk that adds an index's children to the ignore list, so a locked index is
    # never walked and each untagged child is then judged on its own — no tags, past `--ago` ⇒
    # deleted, leaving the locked index pointing at nothing. Measured on the live registry
    # 2026-09-12: the index `memex` is RUNNING is locked and BOTH its platform manifests read
    # deleteEnabled true.
    plan, fails, registry = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS))
    locked = {(repo, digest) for repo, digest, enabled in registry.writes if enabled is False}
    check(("memex-portal-ai", RUNNING_AMD64) in locked and
          ("memex-portal-ai", RUNNING_ARM64) in locked,
          "ARM 30: the platform manifests of a protected index were left purgeable — protecting the "
          "index alone makes them STRICTLY LESS safe than leaving it unprotected, because an "
          "unlocked tagged index would at least have been walked")
    check(plan.platform_manifests == 2,
          f"ARM 30: expected 2 platform manifests in the closure, got {plan.platform_manifests}")
    check(not any(m.digest in (RUNNING_AMD64, RUNNING_ARM64) for m in plan.release_candidates),
          "ARM 30: a platform manifest of a protected index was offered as an unlock candidate — "
          "it is pinned BY that index")

    # ── ARM 30b: a closure that could not be READ is not an empty closure ───────────────────────
    registry = FakeRegistry(_inventory(), FAKE_TAGS, children_error="az: request failed")
    plan, _, _ = _drive(clean1, clean2, registry)
    check(any("could not enumerate the platform manifests" in b for b in plan.blockers),
          f"ARM 30b: an unreadable index closure passed as complete: {plan.blockers}")

    # ── ARM 30c: an index that lists NOTHING is malformed, not single-architecture ──────────────
    registry = FakeRegistry(_inventory(), FAKE_TAGS, children={})
    plan, _, _ = _drive(clean1, clean2, registry)
    check(any("lists NO platform manifests" in b for b in plan.blockers),
          f"ARM 30c: an index with no children read as an ordinary image: {plan.blockers}")

    # ══ FITTING THE CAP — Memex#219: three scheduled apply runs CANCELLED at the 30-minute cap ══

    # ── ARM 37: the read-back is BATCHED — one listing per repository decides, per item only as
    # a fallback, and the fallback is the verdict ───────────────────────────────────────────────
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    plan, fails, registry = _drive(clean1, clean2, registry)
    locked_repos = {e.acr_repo for e in plan.to_lock} | {t.acr_repo for t in plan.tags_to_lock}
    check(not fails and plan.locked_now == len(plan.to_lock) > 0
          and plan.tags_locked_now == len(plan.tags_to_lock) > 0,
          f"ARM 37: the clean batched read-back did not confirm every lock: {fails}")
    check(registry.item_reads == [],
          f"ARM 37: a lock the fresh listing CONFIRMED was still read back one `az` at a time "
          f"({len(registry.item_reads)} per-item read(s)) — the serial cost that cut the nightly "
          "run at its cap")
    check(sorted(set(registry.listing_reads)) == sorted(locked_repos)
          and len(registry.listing_reads) <= 2 * len(locked_repos),
          f"ARM 37: the read-back did not list each locked repository once per kind: "
          f"{registry.listing_reads} for {sorted(locked_repos)}")
    # 37b — a listing that could not be read is NOT a verdict: every item falls through to its own
    # read, and a healthy per-item read still confirms it.
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    registry.listing_read_back_error = "INDETERMINATE: the listing timed out"
    plan, fails, registry = _drive(clean1, clean2, registry)
    check(not fails and plan.locked_now == len(plan.to_lock)
          and len(registry.item_reads) == len(plan.to_lock) + len(plan.tags_to_lock),
          f"ARM 37b: an unreadable read-back listing did not fall through to the per-item read "
          f"({len(registry.item_reads)} read(s), failures {fails})")
    # 37c — a listing that answered and OMITTED the item has not confirmed it either.
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    omitted = OVERLAY_PORTAL
    registry.listing_omits = {omitted}
    plan, fails, registry = _drive(clean1, clean2, registry)
    check(registry.item_reads == [omitted] and not fails,
          f"ARM 37c: an item the listing omitted was not re-read on its own: {registry.item_reads}")
    # 37d — NEGATIVE CONTROL for the batching: a write that does not take must still be RED with
    # nothing counted, decided by the per-item read (ARM 11b's case, through the new path).
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    registry.writes_take = False
    plan, fails, registry = _drive(clean1, clean2, registry)
    check(plan.locked_now == 0 and plan.tags_locked_now == 0
          and any("still reads deleteEnabled=true" in f for f in fails)
          and len(registry.item_reads) == len(plan.to_lock) + len(plan.tags_to_lock),
          f"ARM 37d: a lock that did not take was confirmed by the batched read-back: "
          f"locked {plan.locked_now}/{plan.tags_locked_now}, failures {fails}")
    # 37e — a refused credential is ONE refusal line naming the grant, after ONE write — not a
    # pool's worth of identical refusals burying it.
    registry = FakeRegistry(_inventory(), FAKE_TAGS)
    registry.write_refusal = "AuthorizationFailed: the client does not have authorization"
    plan, fails, registry = _drive(clean1, clean2, registry)
    check(len(registry.writes) == 1 and len(registry.tag_writes) == 1,
          f"ARM 37e: a refused credential was asked {len(registry.writes)} manifest and "
          f"{len(registry.tag_writes)} tag write(s); the first refusal must stop the pool")
    check(sum("not allowed to lock" in f for f in fails) == 2
          and not any(f.startswith("could not lock") for f in fails),
          f"ARM 37e: the refusal was not reported once per kind with the grant: {fails}")
    check(any(f"{len(plan.to_lock)} manifest(s) left unprotected" in f for f in fails),
          f"ARM 37e: the refusal does not count what was left unprotected: {fails}")

    # ── ARM 38: the pool really runs concurrently, and the PLAN does not depend on it ───────────
    import threading as _threading

    class _Gauge(FakeRegistry):
        """The fake, with a measured in-flight count on every registry call the pool makes."""

        def __init__(self, *args, **kwargs) -> None:
            super().__init__(*args, **kwargs)
            self._guard = _threading.Lock()
            self.in_flight = 0
            self.peak = 0

        def _hold(self, function, *args):
            with self._guard:
                self.in_flight += 1
                self.peak = max(self.peak, self.in_flight)
            try:
                time.sleep(0.02)
                return function(*args)
            finally:
                with self._guard:
                    self.in_flight -= 1

        def manifests(self, acr_repo):
            return self._hold(super().manifests, acr_repo)

        def set_delete_enabled(self, acr_repo, digest, enabled):
            return self._hold(super().set_delete_enabled, acr_repo, digest, enabled)

        def set_tag_delete_enabled(self, acr_repo, tag, enabled):
            return self._hold(super().set_tag_delete_enabled, acr_repo, tag, enabled)

    def _with_workers(count: str):
        previous = os.environ.get("MW_ACR_LOCK_WORKERS")
        os.environ["MW_ACR_LOCK_WORKERS"] = count
        try:
            return _drive(clean1, clean2, _Gauge(_inventory(), FAKE_TAGS))
        finally:
            if previous is None:
                os.environ.pop("MW_ACR_LOCK_WORKERS", None)
            else:
                os.environ["MW_ACR_LOCK_WORKERS"] = previous

    pooled_plan, pooled_fails, pooled = _with_workers("4")
    serial_plan, serial_fails, serial = _with_workers("1")
    check(pooled.peak > 1,
          f"ARM 38: with 4 workers the registry never saw more than {pooled.peak} call in flight — "
          "the work is still serial, which is what did not fit the 30-minute cap")
    check(serial.peak == 1,
          f"ARM 38 (negative control): with ONE worker the gauge read {serial.peak} in flight, so "
          "it cannot tell concurrent from serial and the arm above proves nothing")
    check([(w.acr_repo, w.digest) for w in pooled_plan.to_lock]
          == [(w.acr_repo, w.digest) for w in serial_plan.to_lock]
          and sorted(pooled.writes) == sorted(serial.writes)
          and pooled_plan.blockers == serial_plan.blockers
          and pooled_fails == serial_fails
          and pooled_plan.locked_now == serial_plan.locked_now,
          "ARM 38: the plan or its verdict depends on the pool — concurrency may change WHEN a "
          "call runs, never what the run decides")
    check(pmap(lambda n: (time.sleep(0.001 * (5 - n)), n)[1], range(5), workers=5)
          == [0, 1, 2, 3, 4],
          "ARM 38: pmap returned results out of input order")
    try:
        pmap(lambda n: 1 // (n - 2), range(4), workers=4)
        check(False, "ARM 38: an exception inside a pooled call was swallowed")
    except ZeroDivisionError:
        pass

    # ── ARM 39: progress is FLUSHED, so a run cut at its cap still says how far it got ──────────
    class _Flushes(io.StringIO):
        flushed = 0

        def flush(self) -> None:
            type(self).flushed += 1
            super().flush()

    sink = _Flushes()
    with contextlib.redirect_stdout(sink):
        progress("probe")
    check("probe" in sink.getvalue() and _Flushes.flushed >= 1,
          "ARM 39: a progress line was not flushed — the three cancelled runs left logs with no "
          "count and no timing in them for exactly this reason")

    # ── ARM 40: the COMMITTED window selects only unreferenced artifacts older than 30 days ─────
    # MeshWeaver#3438. ARM 31 proves the record's FLAGS; this proves what those flags would DELETE.
    # The committed `purge-old-images` record is driven through `purge_selection` over the fixture
    # fleet AFTER the lock planner has protected it, with every fixture artifact aged 400 days —
    # past any window — so the only thing that can spare a referenced item is the protection.
    _root = str(Path(__file__).resolve().parents[2])
    _recorded, _record_error = recorded_purge_invocations(_root, "purge-old-images.yaml")
    check(not _record_error and _recorded,
          f"ARM 40: the committed purge-old-images record could not be read ({_record_error}), so "
          "what it selects was NOT checked")
    # 🚨 DIGESTS NO FIXTURE ARTIFACT CARRIES. The ages are keyed by (repository, digest), and a control
    # sharing a digest with a referenced fixture manifest would age THAT manifest too: a 29-day
    # referenced item then survives on its age, not its lock, and "never a referenced item" proves
    # nothing (review of #6931). Asserted below, not assumed.
    OLD_UNREF, YOUNG_UNREF = "sha256:" + "31" * 32, "sha256:" + "29" * 32
    OLD_UNTAGGED, YOUNG_UNTAGGED = "sha256:" + "3e" * 32, "sha256:" + "2e" * 32
    HAND_LOCKED = "sha256:" + "99" * 32
    _ages = {("memex-portal-ai", OLD_UNREF): 31.0, ("memex-portal-ai", YOUNG_UNREF): 29.0,
             ("memex-portal-ai", OLD_UNTAGGED): 31.0, ("memex-portal-ai", YOUNG_UNTAGGED): 29.0}
    _fixture_digests = {m.digest for group in _inventory().values() for m in group}
    check(not (_fixture_digests & {OLD_UNREF, YOUNG_UNREF, OLD_UNTAGGED, YOUNG_UNTAGGED, HAND_LOCKED}),
          "ARM 40: a control digest is also a fixture artifact's digest, so its age would be applied "
          "to that artifact too and could spare a referenced item without its lock")

    def _controls() -> list[Manifest]:
        return [Manifest("memex-portal-ai", OLD_UNREF, True, True, ["3.0.0-ci.1"]),
                Manifest("memex-portal-ai", YOUNG_UNREF, True, True, ["3.0.0-ci.2"]),
                Manifest("memex-portal-ai", OLD_UNTAGGED, True, True, []),
                Manifest("memex-portal-ai", YOUNG_UNTAGGED, True, True, []),
                Manifest("mw-plugin-test", HAND_LOCKED, False, True, ["3.0.0-ci.3"])]

    def _subjects(registry: FakeRegistry) -> tuple[list[PurgeSubject], dict, dict]:
        subjects: list[PurgeSubject] = []
        media: dict[tuple[str, str], str] = {}
        for group in registry._manifests.values():
            for m in group:
                age = _ages.get((m.acr_repo, m.digest), 400.0)
                media[(m.acr_repo, m.digest)] = m.media_type
                subjects.append(PurgeSubject(m.acr_repo, m.digest, None, age,
                                             not (m.delete_enabled and m.write_enabled)))
                subjects.extend(PurgeSubject(m.acr_repo, m.digest, tag, age,
                                             (m.acr_repo, tag) in registry.locked_tags)
                                for tag in m.tags)
        return subjects, media, registry._children

    def _select(invocations: list[list[str]], registry: FakeRegistry,
                deleted_only: bool = False) -> PurgeSelection:
        """What the invocations SELECT (the window, whatever `--dry-run` says — the tokens are modelled
        as written, every spelling of the flag alike), or with `deleted_only` what they would DELETE."""
        union = PurgeSelection()
        subjects, media, children = _subjects(registry)
        for tokens in invocations:
            one = purge_selection(tokens, subjects, media, children)
            check(not one.problem, f"ARM 40: a recorded invocation could not be modelled: "
                                   f"{one.problem} — {' '.join(tokens)}")
            union.tags |= one.deleted_tags if deleted_only else one.tags
            union.manifests |= one.deleted_manifests if deleted_only else one.manifests
        return union

    if _recorded:
        plan, fails, registry = _drive(
            clean1, clean2, FakeRegistry(_inventory(extra=_controls()), FAKE_TAGS,
                                         locked_tags={("mw-plugin-test", "3.0.0-ci.3")}))
        check(not fails and not plan.blockers,
              f"ARM 40: the fixture fleet did not lock cleanly, so the selection below would be "
              f"measured over an unprotected fleet: {fails} {plan.blockers}")
        referenced_digests = {(w.acr_repo, w.digest) for w in plan.wanted if w.digest}
        referenced_tags = {(t.acr_repo, t.tag) for t in plan.wanted_tags}
        check(len(referenced_digests) >= 5 and referenced_tags,
              f"ARM 40: the fixture references {len(referenced_digests)} manifest(s) and "
              f"{len(referenced_tags)} tag(s); a selection proven over nothing referenced proves "
              "nothing about referenced items")
        chosen = _select(_recorded, registry)
        check(not (chosen.manifests & referenced_digests),
              f"ARM 40: the committed window would DELETE referenced manifest(s) "
              f"{sorted(chosen.manifests & referenced_digests)} — a pinned, running or released "
              "artifact, protected by the lock, selected anyway")
        check(not (chosen.tags & referenced_tags),
              f"ARM 40: the committed window would DELETE referenced tag(s) "
              f"{sorted(chosen.tags & referenced_tags)} — the manifest survives and the pull "
              "still answers `manifest unknown`")
        _age_of = {(s.acr_repo, s.tag if s.tag is not None else s.digest): s.age_days
                   for s in _subjects(registry)[0]}
        too_young = sorted(k for k in chosen.tags | chosen.manifests
                           if _age_of.get(k, 0.0) <= MINIMUM_PURGE_AGE_DAYS)
        check(not too_young,
              f"ARM 40: the committed window selects artifact(s) NOT older than "
              f"{MINIMUM_PURGE_AGE_DAYS} days: {too_young}")
        check(("memex-portal-ai", "3.0.0-ci.1") in chosen.tags
              and ("memex-portal-ai", OLD_UNTAGGED) in chosen.manifests,
              f"ARM 40: an UNREFERENCED 31-day-old tag and untagged manifest were NOT selected — "
              f"a window that selects nothing passes every assertion above: {chosen}")
        check(("memex-portal-ai", "3.0.0-ci.2") not in chosen.tags
              and ("memex-portal-ai", YOUNG_UNTAGGED) not in chosen.manifests,
              "ARM 40: a 29-day-old unreferenced artifact was selected — under the decided floor")
        check(("mw-plugin-test", "3.0.0-ci.3") not in chosen.tags
              and ("mw-plugin-test", HAND_LOCKED) not in chosen.manifests,
              "ARM 40: a LOCKED 400-day-old artifact was selected; `acr purge` skips locked objects "
              "and the record passes no `--include-locked`")
        # 40b — DRY-RUN FIRST: the record as committed deletes nothing at all.
        check(all(dry_run_value(tokens) == (True, "") for tokens in _recorded),
              "ARM 40b: a recorded purge-old-images invocation carries no `--dry-run`. The window "
              "ships report-first (MeshWeaver#3438); dropping the flag is its own reviewed diff "
              "that also lifts `dryRun` in tasks.json")
        as_recorded = _select(_recorded, registry, deleted_only=True)
        # The SELECTION does not depend on how `--dry-run` is spelled (review of #6931): the explicit
        # `--dry-run=true` selects exactly what the bare flag selects, and deletes nothing either.
        _explicit = [["--dry-run=true" if t == "--dry-run" else t for t in tokens] for tokens in _recorded]
        check(_select(_explicit, registry).tags == chosen.tags
              and _select(_explicit, registry).manifests == chosen.manifests
              and not _select(_explicit, registry, deleted_only=True).tags,
              "ARM 40b: `--dry-run=true` selected or deleted differently from `--dry-run`")
        check(not as_recorded.tags and not as_recorded.manifests,
              f"ARM 40b: the record AS COMMITTED would delete {as_recorded} — a dry run that "
              "deletes is not a dry run")
        # 40c — NEGATIVE CONTROLS: each assertion above can fail.
        _, _, unlocked = _drive(
            clean1, clean2, FakeRegistry(_inventory(extra=_controls()), FAKE_TAGS), apply=False)
        unprotected = _select(_recorded, unlocked)
        check(bool(unprotected.manifests & referenced_digests
                   or unprotected.tags & referenced_tags),
              "ARM 40c: with NO lock written the window still spared every referenced item — so "
              "the fixture's referenced items are not past the window, and 'never a referenced "
              "item' above was measured over nothing the window could reach")
        # Every referenced TAG the record's filters REACH is past the window, so with no lock written
        # every one is selected — nothing referenced is spared by its age alone. (A repository no
        # filter names, e.g. the whisper image, is spared by the filter; that is not this question.)
        _reached = {f.partition(":")[0] for tokens in _recorded for f in filter_values(tokens)[0]}
        _reachable_refs = {t for t in referenced_tags if t[0] in _reached}
        check(_reachable_refs and _reachable_refs <= unprotected.tags,
              f"ARM 40c: with NO lock written, referenced tag(s) "
              f"{sorted(_reachable_refs - unprotected.tags)} the record reaches were still spared — "
              "their age, not their lock, protects them, so the assertion above proves nothing about them")
        forced = _select([tokens + ["--include-locked"] for tokens in _recorded], registry)
        check(bool(forced.manifests & referenced_digests),
              "ARM 40c: `--include-locked` still spared every referenced manifest — the model "
              "does not honour the one flag the whole protection rests on")
        short = _select([[t if t != "30d" else "7d" for t in tokens] for tokens in _recorded],
                        registry)
        check(("memex-portal-ai", "3.0.0-ci.2") in short.tags,
              "ARM 40c: a 7-day window spared a 29-day-old unreferenced tag — the age half of the "
              "model cannot fail")
        kept = purge_selection(["acr", "purge", "--filter", "memex-portal-ai:3\\.0\\.0-ci\\.[12]",
                                "--ago", "7d", "--keep", "1"], *_subjects(registry))
        check(kept.tags == {("memex-portal-ai", "3.0.0-ci.1")},
              f"ARM 40c: `--keep 1` did not spare the NEWEST eligible tag only: {kept.tags}")

    # ── ARM 40e: the EFFECTIVE `--dry-run` is read, last-wins, and an unsettled form is RED ─────
    check(dry_run_value(["acr", "purge", "--dry-run"]) == (True, "")
          and dry_run_value(["acr", "purge"]) == (False, "")
          and dry_run_value(["acr", "purge", "--dry-run=true"]) == (True, ""),
          "ARM 40e: the plain spellings of --dry-run were misread")
    check(dry_run_value(["acr", "purge", "--dry-run", "--dry-run=false"]) == (False, ""),
          "ARM 40e: `--dry-run --dry-run=false` read as a dry run — acr-cli's LAST value wins, and "
          "that step DELETES")
    check(dry_run_value(["acr", "purge", "--dry-run=false", "--dry-run"]) == (True, ""),
          "ARM 40e: a later `--dry-run` did not win over an earlier `=false`")
    check(bool(dry_run_value(["acr", "purge", "--dry-run", "false"])[1])
          and bool(dry_run_value(["acr", "purge", "--dry-run=maybe"])[1]),
          "ARM 40e: an unsettled `--dry-run` spelling was accepted instead of RED")
    check(include_locked_value(["acr", "purge", "--include-locked=true"]) == (True, "")
          and include_locked_value(["acr", "purge", "--include-locked", "--include-locked=false"]) == (False, "")
          and include_locked_value(["acr", "purge", "--include-locked=false", "--include-locked"]) == (True, "")
          and include_locked_value(["acr", "purge", "--include-locked=maybe"])[0] is True,
          "ARM 40e: `--include-locked` equals forms / repeats were misread, or an unreadable value "
          "read as OFF — the flag that deletes locked manifests must fail closed")
    _locked = [PurgeSubject("a", "sha256:" + "66" * 32, "t", 400.0, True)]
    check(purge_selection(["acr", "purge", "--filter", "a:.*", "--ago", "1d", "--include-locked=true"],
                          _locked, {}, {}).tags == {("a", "t")},
          "ARM 40e: the model honoured the lock under `--include-locked=true`, which deletes it")
    _untagged = [PurgeSubject("a", "sha256:" + "55" * 32, None, 400.0, False)]
    check(purge_selection(["acr", "purge", "--filter", "a:.*", "--ago", "1d", "--untagged=true"],
                          _untagged, {}, {}).manifests == {("a", "sha256:" + "55" * 32)},
          "ARM 40e: `--untagged=true` skipped manifest selection")
    with tempfile.TemporaryDirectory() as _tmp_lock:
        _rec = Path(_tmp_lock) / ".github" / "acr-retention"
        _rec.mkdir(parents=True)
        (Path(_tmp_lock) / ".github" / "workflows").mkdir(parents=True)
        (Path(_tmp_lock) / ".github" / "workflows" / "release.yml").write_text(
            (Path(__file__).resolve().parents[1] / "workflows" / "release.yml").read_text(encoding="utf-8"),
            encoding="utf-8")
        for _spelling in ("--include-locked=true", "--include-locked=maybe",
                          "--include-locked=false --include-locked"):
            (_rec / "t.yaml").write_text(
                f"steps:\n  - cmd: acr purge --filter 'a:.*' --ago 30d --untagged {_spelling}\n", encoding="utf-8")
            (_rec / "tasks.json").write_text(json.dumps({"tasks": [{"name": "t", "file": "t.yaml", "status": "Enabled"}]}),
                                             encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as _out:
                _code = check_retention_record(_tmp_lock)
            check(_code == 1 and "include-locked" in _out.getvalue(),
                  f"ARM 40e: the record checker accepted `{_spelling}` — locked, referenced manifests "
                  "would be reported protected while the purge deletes them")
    _deleting = purge_selection(["acr", "purge", "--filter", "a:.*", "--ago", "1d", "--dry-run",
                                 "--dry-run=false"],
                                [PurgeSubject("a", "sha256:" + "77" * 32, "t", 5.0, False)], {}, {})
    check(not _deleting.dry_run and _deleting.deleted_tags == {("a", "t")},
          f"ARM 40e: the selection model treated `--dry-run --dry-run=false` as report-only: {_deleting}")

    # ── ARM 40d: a `--dry-run` is DECLARED, and a declaration is still TRUE — both directions ──
    with tempfile.TemporaryDirectory() as _tmp:
        _record_dir = Path(_tmp) / ".github" / "acr-retention"
        _record_dir.mkdir(parents=True)

        def _dry_problems(step: str, block: dict | None, file_name: str = "t.yaml") -> list[str]:
            (_record_dir / file_name).write_text(f"steps:\n  - cmd: {step}\n", encoding="utf-8")
            record = {"tasks": [{"name": "t", "file": file_name}]}
            if block is not None:
                record["dryRun"] = block
            return check_dry_run_declaration(_tmp, record)

        _declared = {"inForce": True, "tasks": ["t"], "liftWhen": "x", "issue": "y"}
        check(not _dry_problems("acr purge --filter 'a:.*' --ago 30d --dry-run", _declared),
              "ARM 40d: a DECLARED dry run was refused — the gate would red on the record it ships")
        check(_dry_problems("acr purge --filter 'a:.*' --ago 30d --dry-run", None),
              "ARM 40d: an UNDECLARED `--dry-run` passed — a purge that deletes nothing then reads "
              "exactly like a retention that runs")
        check(_dry_problems("acr purge --filter 'a:.*' --ago 30d", _declared),
              "ARM 40d: a `dryRun` declaration over a step that DELETES passed — it claims a "
              "report-only task that is not one")
        check(_dry_problems("acr purge --filter 'a:.*' --ago 30d --dry-run --dry-run=false", _declared),
              "ARM 40d: a declared dry run over `--dry-run --dry-run=false` passed — that step DELETES")
        check(_dry_problems("acr purge --filter 'a:.*' --ago 30d --dry-run false", _declared),
              "ARM 40d: an unsettled `--dry-run false` passed instead of RED")
        # The DECLARED file is read: a task whose file is not `<name>.yaml` is still checked.
        (_record_dir / "t.yaml").write_text("steps:\n  - cmd: acr purge --filter 'a:.*' --ago 30d --dry-run\n",
                                            encoding="utf-8")
        check(_dry_problems("acr purge --filter 'a:.*' --ago 30d", _declared, file_name="renamed.yaml"),
              "ARM 40d: a declared dry run whose task names `renamed.yaml` was validated against "
              "`t.yaml` — the destructive step in the file `apply` pushes was never read")
        check(any("could NOT" in p or "NOT checked" in p for p in
                  check_dry_run_declaration(_tmp, {"tasks": [{"name": "t", "file": "missing.yaml"}],
                                                   "dryRun": _declared})),
              "ARM 40d: an unreadable recorded definition was skipped instead of RED")
        check(_dry_problems("acr purge --filter 'a:.*' --ago 30d --dry-run",
                            {"inForce": "true", "tasks": ["t"], "liftWhen": "x", "issue": "y"}),
              "ARM 40d: `dryRun.inForce` as the STRING \"true\" was accepted")
        check(_dry_problems("acr purge --filter 'a:.*' --ago 30d --dry-run",
                            {"inForce": True, "tasks": ["t"]}),
              "ARM 40d: an in-force dry run with no `liftWhen` passed — nobody could say how it ends")

    # ── ARM 41: a tag protected by NAME survives the committed record with NO lock at all ───────
    # MeshWeaver#3438 / Memex#219. A moving label is never locked and the arming marker is pinned by
    # nothing, so the ONLY thing between them and `--ago` is the filter. Every subject below is
    # UNLOCKED and 400 days old, so nothing but the filter can spare it. The record is read from the
    # repository, not restated here.
    _named, _named_problems = name_protected_samples()
    check(not _named_problems and len(_named) >= 20,
          f"ARM 41: the name-protected samples could not be built ({_named_problems}) or are too "
          f"few ({len(_named)}) — a check over a shrunken sample set passes having checked less")
    _named_tags = {tag for tag, _ in _named}
    check({"3-latest", "latest", "main", "edge", "3.1-stable", "3-mac", "3.1.9984",
           "arm-complete-3.1.9984"} <= _named_tags,
          f"ARM 41: a known name-protected tag is missing from the derived samples — the channel "
          f"reader or the marker prefix was not read: {sorted(_named_tags)[:12]} …")
    _identity = ["staging-1f652b7-34040888432", "staging-1f652b7-34040888432-amd64", "1f652b7",
                 "afde4ea-p061976b", "3.0.0-ci.7903", "3.0.0-rc8.ci.6145", "3.0.0-next.43",
                 "3.0.0-rc13"]
    _recorded_all: list[list[str]] = []
    for _file in ("purge-old-images.yaml", "purge-old-ci-releases.yaml"):
        _inv, _err = recorded_purge_invocations(_root, _file)
        check(not _err and _inv, f"ARM 41: {_file} could not be read ({_err}), so what it reaches "
                                 "was NOT checked")
        _recorded_all.extend(_inv)
    _reached_repos = sorted({f.partition(":")[0] for tokens in _recorded_all
                             for f in filter_values(tokens)[0]})
    check(len(_reached_repos) >= 6,
          f"ARM 41: the record reaches only {_reached_repos} — fewer repositories than it names")

    def _named_subjects(age: float, tags: list[str]) -> list[PurgeSubject]:
        out: list[PurgeSubject] = []
        for repo in _reached_repos:
            for index, tag in enumerate(tags):
                digest = "sha256:" + f"{index:064x}"
                out.append(PurgeSubject(repo, digest, tag, age, False))
                out.append(PurgeSubject(repo, digest, None, age, False))
        return out

    def _union(invocations: list[list[str]], subjects: list[PurgeSubject]) -> PurgeSelection:
        union = PurgeSelection()
        for tokens in invocations:
            one = purge_selection(tokens, subjects, {}, {})
            check(not one.problem, f"ARM 41: an invocation could not be modelled: {one.problem}")
            union.tags |= one.tags
            union.manifests |= one.manifests
        return union

    _protected_subjects = _named_subjects(400.0, sorted(_named_tags))
    _sel = _union(_recorded_all, _protected_subjects)
    check(not _sel.tags,
          f"ARM 41: the committed record SELECTS {len(_sel.tags)} tag(s) protected by name with no "
          f"lock written, e.g. {sorted(_sel.tags)[:6]} — a fresh install loses its seed, `arm` "
          "re-arms a set the fleet already took")
    check(not _sel.manifests,
          f"ARM 41: the committed record selects {len(_sel.manifests)} manifest(s) that only a "
          f"name-protected tag names: {sorted(_sel.manifests)[:4]}")
    # …while the window still WORKS on the identity tags: selected past 30 days, spared under it.
    _old_ids = _union(_recorded_all, _named_subjects(31.0, _identity))
    _young_ids = _union(_recorded_all, _named_subjects(29.0, _identity))
    check({tag for _, tag in _old_ids.tags} == set(_identity),
          f"ARM 41: the committed filters no longer reach a per-build identity tag past the window: "
          f"{sorted(set(_identity) - {tag for _, tag in _old_ids.tags})} — a filter that reaches "
          "nothing passes every assertion above")
    check(not _young_ids.tags and not _young_ids.manifests,
          "ARM 41: a 29-day-old identity tag was selected — under the decided floor")
    # NEGATIVE CONTROL: the record as it stood before #3438's name arm (`<repo>:.*`) DOES select them.
    _wide = [[(t.partition(":")[0] + ":.*") if i and tokens[i - 1] == "--filter" else t
              for i, t in enumerate(tokens)] for tokens in _recorded_all]
    _wide_sel = _union(_wide, _protected_subjects)
    check({tag for _, tag in _wide_sel.tags} >= {"3-latest", "latest", "arm-complete-3.1.9984",
                                                 "3.1.9984"},
          "ARM 41: the pre-#3438 `.*` filters spared the name-protected tags too — so the assertion "
          "above was measured over subjects no filter could reach")
    # …and the record CHECK reds on that same wide step, and passes the committed one.
    check(any(check_name_protected_reach("w", tokens, _named) for tokens in _wide),
          "ARM 41: `--check-retention-record` passed a `<repo>:.*` filter that reaches every "
          "release channel")
    check(not any(check_name_protected_reach("c", tokens, _named) for tokens in _recorded_all),
          "ARM 41: `--check-retention-record` refused the committed filters it was proven against")
    # The MODEL searches the tag half (acr-cli `MatchString`) and anchors the repository half.
    _probe = [PurgeSubject("memex-portal-ai", "sha256:" + "ab" * 32, "3.0.0-ci.1", 400.0, False)]
    check(purge_selection(["acr", "purge", "--filter", "memex-portal-ai:ci[.]1", "--ago", "30d"],
                          _probe, {}, {}).tags == {("memex-portal-ai", "3.0.0-ci.1")},
          "ARM 41: an UNANCHORED tag regex did not reach a tag that merely contains it — the model "
          "full-matches where acr-cli searches, and under-selects what the tool deletes")
    check(not purge_selection(["acr", "purge", "--filter", "memex-portal:.*", "--ago", "30d"],
                              _probe, {}, {}).tags,
          "ARM 41: `memex-portal:` reached `memex-portal-ai` — acr-cli anchors the repository half")
    # Fail closed: no arming-marker declaration is a problem, never fewer samples.
    with tempfile.TemporaryDirectory() as _empty:
        check(any("ARM_COMPLETE_PREFIX" in p for p in name_protected_samples(Path(_empty))[1]),
              "ARM 41: a missing arming-marker declaration produced no problem — the marker would "
              "silently stop being checked")

    # ── ARM 41c: the proof is the ALLOWLIST, not the samples (review of #7238) ──────────────────
    # `^3[.]0[.][0-9]+$` reaches no sample and every clean 3.0 release. The check must refuse it
    # because it is not the reviewed allowlist — while the model shows it really reaches `3.0.7`.
    _narrow_but_wrong = ["acr", "purge", "--filter", "memex-portal-ai:^3[.]0[.][0-9]+$",
                         "--ago", "30d", "--untagged"]
    check(not any(_named_tag == "3.0.7" for _named_tag, _ in _named)
          and purge_selection(_narrow_but_wrong,
                              [PurgeSubject("memex-portal-ai", "sha256:" + "cd" * 32, "3.0.7", 400.0,
                                            False)], {}, {}).tags == {("memex-portal-ai", "3.0.7")},
          "ARM 41c: the control is not a control — `3.0.7` is a sample, or the model does not "
          "reach it")
    check(check_name_protected_reach("n", _narrow_but_wrong, _named),
          "ARM 41c: a filter that reaches every clean 3.0 release passed because no SAMPLE matched it")
    check(not check_name_protected_reach(
              "ok", ["acr", "purge", "--filter", "memex-portal-ai:" + IDENTITY_TAG_REGEX, "--ago", "30d"],
              _named),
          "ARM 41c: the reviewed allowlist itself was refused")

    # ── ARM 41d: every filter SPELLING is read, by every consumer (review of #7238) ─────────────
    _wide_value = "memex-portal-ai:.*"
    _spellings = {"--filter V": ["--filter", _wide_value], "--filter=V": ["--filter=" + _wide_value],
                  "-f V": ["-f", _wide_value], "-f=V": ["-f=" + _wide_value], "-fV": ["-f" + _wide_value]}
    _latest = [PurgeSubject("memex-portal-ai", "sha256:" + "ef" * 32, "latest", 400.0, False)]
    for _label, _flag in _spellings.items():
        _tokens = ["acr", "purge", *_flag, "--ago", "30d"]
        check(filter_values(_tokens) == ([_wide_value], ""),
              f"ARM 41d: `{_label}` was not read as a filter: {filter_values(_tokens)}")
        check(check_name_protected_reach("s", _tokens, _named),
              f"ARM 41d: a `.*` filter spelled `{_label}` passed the name check")
        check(purge_selection(_tokens, _latest, {}, {}).tags == {("memex-portal-ai", "latest")},
              f"ARM 41d: the model did not apply a filter spelled `{_label}`")
    # …and the description `verify` compares reads them too.
    with tempfile.TemporaryDirectory() as _spell_dir:
        _spell_file = Path(_spell_dir) / "t.yaml"
        _spell_file.write_text(f"steps:\n  - cmd: acr purge -f '{_wide_value}' --ago 30d\n",
                               encoding="utf-8")
        check(purge_file_description(str(_spell_file))["purges"][0]["filters"] == [_wide_value],
              "ARM 41d: `--describe-purge-file` dropped a `-f` filter, so `verify` would compare "
              "a repository set that is missing it")
    # A flag with no value, or a value that is not `repository:regex`, is an ERROR, never skipped.
    for _bad in (["acr", "purge", "--ago", "30d", "--filter"], ["acr", "purge", "-f", "nocolon"],
                 ["acr", "purge", "--filter=:.*"]):
        check(bool(filter_values(_bad)[1]) and check_name_protected_reach("b", _bad, _named),
              f"ARM 41d: an unreadable filter {_bad[2:]} was skipped instead of RED")
        check(bool(purge_selection(_bad, _latest, {}, {}).problem),
              f"ARM 41d: the model selected over an unreadable filter {_bad[2:]}")
    check(check_name_protected_reach("none", ["acr", "purge", "--ago", "30d"], _named),
          "ARM 41d: a purge step with NO filter passed the name check as reaching nothing")
    # Control: the other options are not mistaken for filters.
    check(filter_values(["acr", "purge", "--filter-timeout-seconds", "60", "--ago", "30d"]) == ([], ""),
          "ARM 41d: `--filter-timeout-seconds` was read as a filter")

    # ── ARM 41b: a DECLARED drift may narrow the TAG half, never move the REPOSITORY half ───────
    def _desc(*filters: str, include_locked: bool = False) -> dict:
        return {"steps": 1, "purges": [{"filters": sorted(filters), "includeLocked": include_locked}]}

    _rec = _desc("memex-portal-ai:^(1f652b7)$", "mw-plugin-test:^(1f652b7)$")
    _p, _n = declared_drift_problems(_desc("memex-portal-ai:.*", "mw-plugin-test:.*"), _rec, "t")
    check(not _p and _n, f"ARM 41b: a declared TAG-half narrowing was refused or not printed: {_p}")
    _p, _ = declared_drift_problems(_desc("memex-portal-ai:.*", "memex-website:.*"), _rec, "t")
    check(any("different set of repositories" in p for p in _p),
          "ARM 41b: a live task reaching a repository the record does not name was excused")
    _p, _ = declared_drift_problems(_desc("memex-portal-ai:.*", "mw-plugin-test:.*",
                                          include_locked=True), _rec, "t")
    check(any("--include-locked" in p for p in _p),
          "ARM 41b: a live `--include-locked` was excused by a declaration")
    _p, _n = declared_drift_problems(_rec, _rec, "t")
    check(not _p and not _n, "ARM 41b: identical definitions produced a problem or a note")
    check(declared_drift_problems({"steps": 0, "purges": []}, _rec, "t")[0],
          "ARM 41b: a live task with no step was excused")

    # ── ARM 42: a customer's deployment never reaches the public log (Plugins#4364) ─────────────
    # 🚨 The shape the first apply run on #7599's code still leaked: a customer portal recorded in
    # the fleet's OWN deployments repository — its record path, its overlay path, its installation
    # id and host printed in clear. Driven through the REAL door (`scan_overlays_local`), the REAL
    # decision path (`_drive`) and the REAL `report()`, and read back through the filter `main()`
    # installs. The fixture customer is neutral; the real one is never named in this repository.
    _client_record = json.dumps({
        "id": "fabrikam", "name": "Fabrikam", "nodeType": "Hosting/Deployment",
        "content": {"host": "fabrikam.example.cloud", "namespace": "fabrikam",
                    "helmRelease": "fabrikam", "keyVaultSecretPrefix": "fabrikam-",
                    "owner": "Fabrikam Holdings", "configPath": "deployments/aks/fabrikam",
                    "imageRepository": "meshweaver.azurecr.io/memex-portal-ai",
                    "pinnedImageTag": "3.0.0-ci.7926",
                    "operator": {"image": "meshweaver.azurecr.io/hosting-operator:main"}}})
    _fleet_record = (_client_record.replace("fabrikam", "memex").replace("Fabrikam Holdings", "Systemorph")
                     .replace('"name": "Fabrikam"', '"name": "Memex"'))
    _client_overlay = (FIXTURE_OVERLAY_INSTANCE
                       .replace('Hosting__Deployment: "memex"', 'Hosting__Deployment: "fabrikam"')
                       .replace("memex.example.cloud", "fabrikam.example.cloud"))
    _client_values = ("fabrikam", "fabrikam.example.cloud", "Fabrikam Holdings")
    with tempfile.TemporaryDirectory() as _tmp:
        _files = {"mesh/Deployments/fabrikam.json": _client_record,
                  "mesh/Deployments/memex.json": _fleet_record,
                  "deployments/aks/fabrikam/values.fabrikam.public.yaml": _client_overlay,
                  "deployments/aks/memex/values.memex.public.yaml": FIXTURE_OVERLAY_INSTANCE}
        for _rel, _body in _files.items():
            (Path(_tmp) / _rel).parent.mkdir(parents=True, exist_ok=True)
            (Path(_tmp) / _rel).write_text(_body, encoding="utf-8")
        _client_scan = scan_overlays_local(_tmp, "Systemorph/Memex", REGISTRY_DEFAULT)
    _withheld, _problems = withheld_identifiers([_client_scan])
    check(not _problems, f"ARM 42: a clean fixture produced withholding problems: {_problems}")
    check(all(value in _withheld for value in _client_values),
          f"ARM 42: a customer record's identifiers were not all withheld: "
          f"{sorted(set(_client_values) - _withheld)}")
    check(not {"memex", "memex.example.cloud"} & _withheld,
          f"ARM 42 (control): the fleet's OWN record was withheld, so the classifier is not "
          f"reading the owner: {sorted(_withheld)}")
    plan, _, _ = _drive(clean1, [_client_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), apply=False)

    def _render(log) -> str:
        with contextlib.redirect_stdout(log):
            report(plan, clean1, [_client_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=HERE_ROOT)
            for _blocker in plan.blockers:
                print(f"::error::{_blocker}")
        log.flush()
        return (log._stream if isinstance(log, PublicLog) else log).getvalue()

    # The falsification first: unfiltered, the fixture DOES reach the log — so a clean read below
    # is the filter's doing, not a report that happened never to print the customer.
    _raw = _render(io.StringIO())
    check("fabrikam" in _raw.lower(),
          "ARM 42 (falsification): the unfiltered report never printed the customer's id, so the "
          "arm below would pass about nothing")
    _store = Withheld()
    _store.add(_withheld)
    _public = _render(PublicLog(io.StringIO(), _store))
    _leaked = sorted(value for value in _client_values if value.lower() in _public.lower())
    check(not _leaked,
          f"ARM 42: the public log carries {len(_leaked)} identifier(s) of a customer's deployment "
          "(values withheld from this message too)")
    check("deployments/aks/memex/values.memex.public.yaml" in _public and "***" in _public,
          "ARM 42 (negative control): the fleet's own overlay path is no longer printed, or nothing "
          "was replaced — a filter that blanks everything would pass the arm above")
    # The filter holds a value split across writes, and is case-insensitive.
    _store_split = Withheld()
    _store_split.add({"fabrikam"})
    _split = PublicLog(io.StringIO(), _store_split)
    _split.write("pinned by FAB")
    _split.write("rikam/values.yaml\n")
    _split.write("tail Fabrikam")
    _split.flush()
    check(_split._stream.getvalue() == "pinned by ***/values.yaml\ntail ***",
          f"ARM 42: a value split across two writes, or in another case, passed the filter: "
          f"{_split._stream.getvalue()!r}")
    # Fail CLOSED on every record that does not say it is the fleet's.
    for _label, _text in (("no owner", json.dumps({"id": "contoso", "content": {}})),
                          ("another owner", json.dumps({"content": {"owner": "Contoso"}})),
                          ("a non-string owner", json.dumps({"content": {"owner": ["Systemorph"]}})),
                          ("unparseable", "{not json")):
        _is_fleet, _ids = record_identity(_text, "mesh/Deployments/contoso.json")
        check(not _is_fleet and "contoso" in _ids,
              f"ARM 42: a record with {_label} was read as the fleet's own, or its id is not withheld")
    _is_fleet, _ = record_identity(_fleet_record, "mesh/Deployments/memex.json")
    check(_is_fleet, "ARM 42 (control): a record owned by the fleet was not read as the fleet's")
    # An overlay naming an installation NO fleet record names is withheld too.
    _orphan = _scan2("Systemorph/Memex", _client_overlay, "deployments/aks/fabrikam/values.yaml")
    _orphan_withheld, _ = withheld_identifiers([_orphan])
    check({"fabrikam", "fabrikam.example.cloud"} <= _orphan_withheld,
          "ARM 42: an installation with no record at all was printed on the strength of having none")
    # A value too short to withhold is a RED, never left in clear.
    _short = OverlayScan(gh_repo="Systemorph/Memex",
                         records=[("mesh/Deployments/ab.json", False, frozenset({"ab"}))])
    check(withheld_identifiers([_short])[1],
          "ARM 42: a two-character customer identifier was neither withheld nor refused")
    # And values to withhold with no filter installed is a RED, not a pass-through.
    try:
        with contextlib.redirect_stdout(io.StringIO()):
            withhold_from_public_log({"fabrikam"})
        check(False, "ARM 42: identifiers were accepted for withholding with no PublicLog installed")
    except SystemExit:
        pass

    # ── ARM 42b: a fleet record exempts only ITS OWN repository's overlay (#7724 review) ────────
    _other_repo = _scan2("Systemorph/Elsewhere",
                         FIXTURE_OVERLAY_INSTANCE.replace("memex.example.cloud",
                                                          "portal.fabrikam.example"),
                         "deployments/aks/memex/values.memex.public.yaml")
    _cross, _ = withheld_identifiers([_client_scan, _other_repo])
    check("portal.fabrikam.example" in _cross,
          "ARM 42b: a fleet record in one repository authorized printing the host of a same-id "
          "overlay in ANOTHER repository that no fleet record names")
    check("memex" not in _cross or "memex.example.cloud" not in _cross,
          "ARM 42b (control): the fleet's own same-repository installation was withheld")

    # ── ARM 42c: a file the scan could NOT read is withheld, not printed (#7724 review) ─────────
    # Both failure paths of `scan_overlays_remote`, through the real report and the step summary.
    _record = "mesh/Deployments/fabrikam.json"
    _overlay = "deployments/aks/fabrikam/values.fabrikam.public.yaml"

    def _fake_gh(tree_path: str, contents):
        def gh_api(endpoint: str, *_args, **_kwargs):
            if "/git/trees/" in endpoint:
                return 0, json.dumps({"tree": [{"type": "blob", "path": tree_path}]}), ""
            return contents(endpoint)
        return gh_api

    _cases = (
        ("a record whose read FAILED", _record,
         lambda endpoint: (1, "", f"HTTP 502: Bad Gateway (https://api.github.com/{endpoint})")),
        ("a record whose body did not DECODE", _record, lambda _endpoint: (0, "{not json", "")),
        ("an overlay whose read FAILED", _overlay,
         lambda endpoint: (1, "", f"HTTP 502: Bad Gateway (https://api.github.com/{endpoint})")),
        # The error is CUT at 200 characters, and a cut through a long path leaves a fragment the
        # whole-path value no longer matches (#7724 review).
        ("an overlay with a LONG path whose read FAILED",
         "deployments/aks/fabrikam/" + "n" * 240 + "/values.yaml",
         lambda endpoint: (1, "", f"HTTP 502: Bad Gateway (https://api.github.com/{endpoint})")),
        # `gh` may quote the URL PERCENT-ENCODED, which neither the raw replacement nor the
        # whole-path filter matches (#7724 review).
        ("an overlay with an ENCODED path whose read FAILED",
         "deployments/aks/fabrikam prod/values.yaml",
         lambda endpoint: (1, "", "HTTP 502: Bad Gateway (https://api.github.com/"
                                  + endpoint.replace(" ", "%20") + ")")),
        # A LITERAL `%20` in the file name, quoted as-is: decoding turns it into a space that the
        # literal path no longer matches (#7724 review).
        ("an overlay with a LITERAL-PERCENT path whose read FAILED",
         "deployments/aks/fabrikam%20prod/values.yaml",
         lambda endpoint: (1, "", f"HTTP 502: Bad Gateway (https://api.github.com/{endpoint})")),
        # REPEATED whitespace, which collapsing before the match would rewrite (#7724 review).
        ("an overlay with a DOUBLE-SPACE path whose read FAILED",
         "deployments/aks/fabrikam  prod/values.yaml",
         lambda endpoint: (1, "", f"HTTP 502: Bad Gateway (https://api.github.com/{endpoint})")),
        ("an overlay with a TAB in its path whose read FAILED",
         "deployments/aks/fabrikam\tprod/values.yaml",
         lambda endpoint: (1, "", f"HTTP 502: Bad Gateway (https://api.github.com/{endpoint})")),
    )
    _saved_gh = consistency.gh_api
    _saved_summary = os.environ.get("GITHUB_STEP_SUMMARY")
    try:
        for _label, _tree_path, _contents in _cases:
            consistency.gh_api = _fake_gh(_tree_path, _contents)
            _unread = scan_overlays_remote("Systemorph/Memex", REGISTRY_DEFAULT)
            check(bool(_unread.unreadable), f"ARM 42c: {_label} did not read as unreadable")
            _unread_withheld, _ = withheld_identifiers([_unread])
            plan, _, _ = _drive(clean1, [_unread], FakeRegistry(_inventory(), FAKE_TAGS),
                                probe=_answers(), apply=False)

            def _render_unread(log) -> str:
                with contextlib.redirect_stdout(log):
                    report(plan, clean1, [_unread], REGISTRY_DEFAULT, _inventory(),
                           apply=False, release_enabled=False, root=HERE_ROOT)
                log.flush()
                return (log._stream if isinstance(log, PublicLog) else log).getvalue()

            with tempfile.TemporaryDirectory() as _summary_dir:
                _summary = Path(_summary_dir) / "summary.md"
                os.environ["GITHUB_STEP_SUMMARY"] = str(_summary)
                check("fabrikam" in _render_unread(io.StringIO()).lower(),
                      f"ARM 42c (falsification): unfiltered, {_label} never reached the report, "
                      "so the arm below would pass about nothing")
                _summary.write_text("", encoding="utf-8")
                _unread_store = Withheld()
                _unread_store.add(_unread_withheld)
                _unread_public = _render_unread(PublicLog(io.StringIO(), _unread_store))
                _summary_text = _summary.read_text(encoding="utf-8")
            check("fabrikam" not in _unread_public.lower(),
                  f"ARM 42c: {_label} printed the customer's identifier into the public log")
            check("fabrikam" not in _summary_text.lower(),
                  f"ARM 42c: {_label} printed the customer's identifier into the step summary")
            check("Systemorph/Memex" in _unread_public,
                  f"ARM 42c (negative control): {_label} withheld the fleet repository's name too")
    finally:
        consistency.gh_api = _saved_gh
        if _saved_summary is None:
            os.environ.pop("GITHUB_STEP_SUMMARY", None)
        else:
            os.environ["GITHUB_STEP_SUMMARY"] = _saved_summary

    # ── ARM 42d: a fleet record vouches for its EXACT id only (#7724 review) ────────────────────
    # `memex-cloud` is redacted as `memexcloud` too; it must not MATCH a `memexcloud` installation.
    _exact = OverlayScan(gh_repo="Systemorph/Memex",
                         records=[("mesh/Deployments/memex-cloud.json", True, frozenset())],
                         fleet_config_paths=["deployments/aks/memex-cloud"],
                         instances=[("memexcloud", "portal.fabrikam.example",
                                     "deployments/aks/memex-cloud/values.yaml")])
    _exact_withheld, _ = withheld_identifiers([_exact])
    check("portal.fabrikam.example" in _exact_withheld,
          "ARM 42d: a fleet record vouched for an installation whose id is only a redaction "
          "spelling of its own, so that installation's host was printed")
    _exact_control = OverlayScan(gh_repo="Systemorph/Memex",
                                 records=[("mesh/Deployments/memex-cloud.json", True, frozenset())],
                                 fleet_config_paths=["deployments/aks/memex-cloud"],
                                 instances=[("memex-cloud", "memex.example.cloud",
                                             "deployments/aks/memex-cloud/values.yaml")])
    check("memex.example.cloud" not in withheld_identifiers([_exact_control])[0],
          "ARM 42d (control): the fleet record's own exact id no longer vouches for it")

    # ── ARM 42e: EVERY overlay path needs a positive fleet association (#7724 review) ───────────
    # Two overlays in a customer directory of the fleet's own repository: one declaring an id no
    # record carries, one declaring none. Both print their path in pin-source and FLOATING lines.
    _unrelated = (FIXTURE_OVERLAY_INSTANCE
                  .replace('Hosting__Deployment: "memex"', 'Hosting__Deployment: "portal-prod"')
                  .replace("memex.example.cloud", "portal-prod.example.cloud"))
    _no_id = ('portal:\n  image: "meshweaver.azurecr.io/memex-portal-ai:3.0.0-ci.7926"\n'
              'operator:\n  image: "meshweaver.azurecr.io/hosting-operator:main"\n')
    with tempfile.TemporaryDirectory() as _tmp:
        _files = {"mesh/Deployments/memex.json": _fleet_record,
                  "deployments/aks/memex/values.memex.public.yaml": FIXTURE_OVERLAY_INSTANCE,
                  "deployments/aks/fabrikam/values.public.yaml": _unrelated,
                  "deployments/aks/fabrikam/extra/values.yaml": _no_id}
        for _rel, _body in _files.items():
            (Path(_tmp) / _rel).parent.mkdir(parents=True, exist_ok=True)
            (Path(_tmp) / _rel).write_text(_body, encoding="utf-8")
        _dir_scan = scan_overlays_local(_tmp, "Systemorph/Memex", REGISTRY_DEFAULT)
    _dir_withheld, _ = withheld_identifiers([_dir_scan])
    plan, _, _ = _drive(clean1, [_dir_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), apply=False)

    def _render_dirs(log) -> str:
        with contextlib.redirect_stdout(log):
            report(plan, clean1, [_dir_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=HERE_ROOT)
        log.flush()
        return (log._stream if isinstance(log, PublicLog) else log).getvalue()

    check("deployments/aks/fabrikam/values.public.yaml" in _render_dirs(io.StringIO())
          and "deployments/aks/fabrikam/extra/values.yaml" in _render_dirs(io.StringIO()),
          "ARM 42e (falsification): unfiltered, the customer-directory overlays never reached the "
          "report, so the arm below would pass about nothing")
    _dir_store = Withheld()
    _dir_store.add(_dir_withheld)
    _dir_public = _render_dirs(PublicLog(io.StringIO(), _dir_store))
    check("fabrikam" not in _dir_public.lower(),
          "ARM 42e: an overlay in a customer directory — declaring an unrelated id, or none — "
          "printed its path into the public log")
    check("deployments/aks/memex/values.memex.public.yaml" in _dir_public,
          "ARM 42e (negative control): the fleet's own overlay, under its record's configPath, "
          "was withheld")

    # ── ARM 42f: a fleet id in a directory no fleet record owns keeps its host withheld ─────────
    # (#7724 review) The host is what an installation is PROBED at, and a failed probe prints it.
    def _host_scan(where: str) -> OverlayScan:
        return OverlayScan(gh_repo="Systemorph/Memex",
                           records=[("mesh/Deployments/memex.json", True, frozenset())],
                           fleet_config_paths=["deployments/aks/memex"],
                           instances=[("memex", "portal.fabrikam.example", where)],
                           overlay_paths=[where])
    check("portal.fabrikam.example" in
          withheld_identifiers([_host_scan("deployments/aks/fabrikam/values.yaml")])[0],
          "ARM 42f: an overlay OUTSIDE the fleet record's configPath, declaring that record's id, "
          "had its host exempted from withholding")
    check("portal.fabrikam.example" not in
          withheld_identifiers([_host_scan("deployments/aks/memex/values.yaml")])[0],
          "ARM 42f (control): the fleet overlay under its own record's configPath lost its host")

    # ── ARM 42g: a non-fleet record's WHOLE path is withheld, parent directories included ───────
    # (#7724 review) `is_deployment_record_path` accepts any parent, so the client may be named by
    # a directory rather than by the record's stem.
    _nested = json.dumps({
        "id": "prod", "nodeType": "Hosting/Deployment",
        "content": {"owner": "Contoso Holdings", "host": "prod.example.cloud",
                    "imageRepository": "meshweaver.azurecr.io/memex-portal-ai",
                    "pinnedImageTag": "3.0.0-ci.7926",
                    "operator": {"image": "meshweaver.azurecr.io/hosting-operator:main"}}})
    with tempfile.TemporaryDirectory() as _tmp:
        _files = {"customers/fabrikam/Deployments/prod.json": _nested,
                  "mesh/Deployments/memex.json": _fleet_record,
                  "deployments/aks/memex/values.memex.public.yaml": FIXTURE_OVERLAY_INSTANCE}
        for _rel, _body in _files.items():
            (Path(_tmp) / _rel).parent.mkdir(parents=True, exist_ok=True)
            (Path(_tmp) / _rel).write_text(_body, encoding="utf-8")
        _nested_scan = scan_overlays_local(_tmp, "Systemorph/Memex", REGISTRY_DEFAULT)
    plan, _, _ = _drive(clean1, [_nested_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), apply=False)

    def _render_nested(log) -> str:
        with contextlib.redirect_stdout(log):
            report(plan, clean1, [_nested_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=HERE_ROOT)
        log.flush()
        return (log._stream if isinstance(log, PublicLog) else log).getvalue()

    check("customers/fabrikam" in _render_nested(io.StringIO()).lower(),
          "ARM 42g (falsification): unfiltered, the nested record path never reached the report, "
          "so the arm below would pass about nothing")
    _nested_store = Withheld()
    _nested_store.add(withheld_identifiers([_nested_scan])[0])
    _nested_public = _render_nested(PublicLog(io.StringIO(), _nested_store))
    check("fabrikam" not in _nested_public.lower(),
          "ARM 42g: a non-fleet record's parent directory reached the public log")
    check("deployments/aks/memex/values.memex.public.yaml" in _nested_public,
          "ARM 42g (negative control): the fleet's own overlay path was withheld")

    # ── ARM 42h: a registry only non-fleet files pin in is withheld (#7724 review) ──────────────
    # The report prints every foreign host, and an UNDECLARED one loudest — a customer's own
    # registry, named after the customer, is exactly the host nobody has declared.
    _foreign_record = json.dumps({
        "id": "prod", "nodeType": "Hosting/Deployment",
        "content": {"owner": "Contoso Holdings",
                    "operator": {"image": "fabrikam.azurecr.io/operator:3.0.0"}}})
    with tempfile.TemporaryDirectory() as _tmp:
        _files = {"mesh/Deployments/prod.json": _foreign_record,
                  "mesh/Deployments/memex.json": _fleet_record,
                  "deployments/aks/memex/values.memex.public.yaml": FIXTURE_OVERLAY_INSTANCE}
        for _rel, _body in _files.items():
            (Path(_tmp) / _rel).parent.mkdir(parents=True, exist_ok=True)
            (Path(_tmp) / _rel).write_text(_body, encoding="utf-8")
        _foreign_scan = scan_overlays_local(_tmp, "Systemorph/Memex", REGISTRY_DEFAULT)
    plan, _, _ = _drive(clean1, [_foreign_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), apply=False)

    def _render_foreign(log) -> str:
        with contextlib.redirect_stdout(log):
            report(plan, clean1, [_foreign_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=HERE_ROOT)
            for _blocker in plan.blockers:
                print(f"::error::{_blocker}")
        log.flush()
        return (log._stream if isinstance(log, PublicLog) else log).getvalue()

    check("fabrikam.azurecr.io" in _render_foreign(io.StringIO()),
          "ARM 42h (falsification): unfiltered, the non-fleet record's registry never reached the "
          "report, so the arm below would pass about nothing")
    _foreign_withheld, _foreign_problems = withheld_identifiers([_foreign_scan])
    _foreign_store = Withheld()
    _foreign_store.add(_foreign_withheld)
    _foreign_public = _render_foreign(PublicLog(io.StringIO(), _foreign_store))
    check("fabrikam" not in _foreign_public.lower(),
          "ARM 42h: a registry only a non-fleet record pins in reached the public log")
    check("deployments/aks/memex/values.memex.public.yaml" in _foreign_public,
          "ARM 42h (negative control): the fleet's own overlay path was withheld")
    # A host a FLEET file also pins is the fleet's, and stays printed.
    _shared = OverlayScan(gh_repo="Systemorph/Memex",
                          records=[("mesh/Deployments/prod.json", False, frozenset()),
                                   ("mesh/Deployments/memex.json", True, frozenset())],
                          foreign=[("cr.meshweaver.cloud", "x", "1", "mesh/Deployments/prod.json"),
                                   ("cr.meshweaver.cloud", "x", "1", "mesh/Deployments/memex.json")])
    check("cr.meshweaver.cloud" not in withheld_identifiers([_shared])[0],
          "ARM 42h (control): a registry the fleet's own record also pins in was withheld")

    # ── ARM 42i: an identifier with a line break is RED, not printed across two lines ───────────
    # (#7724 review) `PublicLog` replaces within one line; a git path may carry a newline.
    _newline = OverlayScan(gh_repo="Systemorph/Memex",
                           overlay_paths=["deployments/aks/fabrikam\nproduction/values.yaml"])
    check(any("line break" in problem for problem in withheld_identifiers([_newline])[1]),
          "ARM 42i: a withheld path carrying a line break was accepted, and the filter cannot "
          "replace a value printed across two lines")
    _plain = OverlayScan(gh_repo="Systemorph/Memex",
                         overlay_paths=["deployments/aks/fabrikam/values.yaml"])
    check(not withheld_identifiers([_plain])[1],
          "ARM 42i (control): a withheld path with no line break was refused")

    # ── ARM 42j: an image repository only non-fleet files reference is withheld (#7724 review) ──
    # `fabrikam-portal` in OUR registry and `fabrikam/portal` in another name the customer as
    # plainly as a host does. The record ALSO pins `memex-portal-ai`, which the fleet pins too: the
    # shared-image control that must stay printed.
    _repo_record = json.dumps({
        "id": "prod", "nodeType": "Hosting/Deployment",
        "content": {"owner": "Contoso Holdings",
                    "imageRepository": "meshweaver.azurecr.io/memex-portal-ai",
                    "pinnedImageTag": "3.0.0-ci.7926",
                    "operator": {"image": "meshweaver.azurecr.io/fabrikam-portal:3.0.0"},
                    "gates": [{"image": "ghcr.io/fabrikam/portal:main"}]}})
    with tempfile.TemporaryDirectory() as _tmp:
        _files = {"mesh/Deployments/prod.json": _repo_record,
                  "mesh/Deployments/memex.json": _fleet_record,
                  "deployments/aks/memex/values.memex.public.yaml": FIXTURE_OVERLAY_INSTANCE}
        for _rel, _body in _files.items():
            (Path(_tmp) / _rel).parent.mkdir(parents=True, exist_ok=True)
            (Path(_tmp) / _rel).write_text(_body, encoding="utf-8")
        _repo_scan = scan_overlays_local(_tmp, "Systemorph/Memex", REGISTRY_DEFAULT)
    plan, _, _ = _drive(clean1, [_repo_scan], FakeRegistry(_inventory(), FAKE_TAGS),
                        probe=_answers(), apply=False)

    def _render_repos(log) -> str:
        with contextlib.redirect_stdout(log):
            report(plan, clean1, [_repo_scan], REGISTRY_DEFAULT, _inventory(),
                   apply=False, release_enabled=False, root=HERE_ROOT)
            for _blocker in plan.blockers:
                print(f"::error::{_blocker}")
        log.flush()
        return (log._stream if isinstance(log, PublicLog) else log).getvalue()

    _repo_raw = _render_repos(io.StringIO())
    check("fabrikam-portal" in _repo_raw and "fabrikam/portal" in _repo_raw,
          "ARM 42j (falsification): unfiltered, the non-fleet record's image repositories never "
          "reached the report, so the arm below would pass about nothing")
    _repo_store = Withheld()
    _repo_store.add(withheld_identifiers([_repo_scan])[0])
    _repo_public = _render_repos(PublicLog(io.StringIO(), _repo_store))
    check("fabrikam" not in _repo_public.lower(),
          "ARM 42j: an image repository only a non-fleet record references reached the public log")
    check("memex-portal-ai" in _repo_public,
          "ARM 42j (negative control): an image the fleet's own files also pin was withheld")

    # ── ARM 42k: a registry diagnostic is filtered BEFORE it is cut (#7724 review) ──────────────
    # `az` stderr is cut to 300 characters; a cut inside a long customer-only repository name left
    # a prefix the withheld value no longer matched — in the log AND the step summary.
    _long_repo = "fabrikam-customer-portal-image"
    _registry_store = Withheld()
    _registry_store.add({_long_repo})
    _saved_az = consistency.az
    _saved_summary = os.environ.get("GITHUB_STEP_SUMMARY")
    try:
        # `_cut_at` is where the repository name STARTS, so the 300-character cut lands inside it.
        _url = " https://meshweaver.azurecr.io/acr/v1/"
        for _cut_at in (280, 285, 290, 295):
            _az_error = ("ERROR: " + "x" * (_cut_at - 7 - len(_url)) + _url
                         + _long_repo + "/_tags 404")
            check(_az_error.index(_long_repo) == _cut_at and _cut_at < 300 < _cut_at + len(_long_repo),
                  f"ARM 42k: the fixture's repository name does not straddle the cut at {_cut_at}")
            consistency.az = lambda _args, _e=_az_error: (1, "", _e)
            with tempfile.TemporaryDirectory() as _summary_dir:
                _summary = Path(_summary_dir) / "summary.md"
                os.environ["GITHUB_STEP_SUMMARY"] = str(_summary)
                _registry_log = PublicLog(io.StringIO(), _registry_store)
                with contextlib.redirect_stdout(_registry_log):
                    _probe = Registry(REGISTRY_DEFAULT)
                    for _read in (_probe.manifests, _probe._list_tags):
                        _, _message = _read(_long_repo)
                        emit(f"  A3 UNREADABLE — {_message}")
                _registry_log.flush()
                _registry_public = _registry_log._stream.getvalue()
                _registry_summary = _summary.read_text(encoding="utf-8")
            check("fabrikam" not in _registry_public.lower(),
                  f"ARM 42k: a registry error cut at {_cut_at} left a customer repository's "
                  "prefix in the public log")
            check("fabrikam" not in _registry_summary.lower(),
                  f"ARM 42k: a registry error cut at {_cut_at} left a customer repository's "
                  "prefix in the step summary")
            check("meshweaver.azurecr.io" in _registry_public or "x" * 50 in _registry_public,
                  "ARM 42k (negative control): the registry diagnostic was blanked entirely")
    finally:
        consistency.az = _saved_az
        if _saved_summary is None:
            os.environ.pop("GITHUB_STEP_SUMMARY", None)
        else:
            os.environ["GITHUB_STEP_SUMMARY"] = _saved_summary

    # ── ARM 43: the step summary stays under GitHub's upload limit at fleet scale (#7991) ───────
    # GitHub uploads NO step summary over 1 MiB — it annotates `$GITHUB_STEP_SUMMARY upload
    # aborted` as an `##[error]` and the run page shows nothing at all. The nightly run wrote the
    # whole per-manifest listing there: 1,925 KiB on 2026-11-17, of which 1,826 KiB was the
    # PROTECTED lines and their `← source` lines (21,688 lines). Drive the REAL report at that
    # scale and hold the summary to the budget, the log to every line, and the summary to the
    # counts and the problems.
    _scale_plan, _, _ = _drive(clean1, clean2, FakeRegistry(_inventory(), FAKE_TAGS),
                               probe=_answers(), apply=False)
    _bulk_sources = [f"Systemorph/Fixture deployments/aks/fleet-{n}/values.yaml" for n in range(60)]
    for _n in range(400):
        _scale_plan.already_protected.append(
            Wanted("memex-portal-ai", "sha256:" + hashlib.sha256(str(_n).encode()).hexdigest(),
                   sources=list(_bulk_sources)))
    for _n in range(1000):
        _scale_plan.release_candidates.append(Manifest(
            "mw-plugin-test", "sha256:" + hashlib.sha256(f"rc{_n}".encode()).hexdigest(),
            False, True, [f"3.0.0-ci.{_n}"], ""))
    _saved_summary = os.environ.get("GITHUB_STEP_SUMMARY")
    try:
        with tempfile.TemporaryDirectory() as _summary_dir:
            _summary = Path(_summary_dir) / "summary.md"
            _summary.write_text("", encoding="utf-8")
            os.environ["GITHUB_STEP_SUMMARY"] = str(_summary)
            _scale_log = io.StringIO()
            with contextlib.redirect_stdout(_scale_log):
                report(_scale_plan, clean1, clean2, REGISTRY_DEFAULT, _inventory(),
                       apply=False, release_enabled=False, root=HERE_ROOT)
            _scale_bytes = _summary.stat().st_size
            _scale_summary = _summary.read_text(encoding="utf-8")
            check(len(_scale_log.getvalue().encode("utf-8")) > SUMMARY_LIMIT_BYTES,
                  "ARM 43 (falsification): the fixture's report is under 1 MiB, so the arm below "
                  "would pass about a summary that could never have overflowed")
            check(_scale_bytes <= SUMMARY_BUDGET_BYTES,
                  f"ARM 43: the step summary is {_scale_bytes // 1024} KiB at fleet scale — over "
                  f"the {SUMMARY_BUDGET_BYTES // 1024} KiB budget, so GitHub's 1 MiB limit "
                  "uploads none of it")
            check(_scale_log.getvalue().count("  PROTECTED  ") == len(_scale_plan.already_protected)
                  and _scale_log.getvalue().count("RELEASE CANDIDATE  ")
                  == len(_scale_plan.release_candidates),
                  "ARM 43: the job LOG lost per-manifest lines — the summary budget must never "
                  "cost the log a line")
            check("…already protected (deleteEnabled false)" in _scale_summary
                  and "job log" in _scale_summary,
                  "ARM 43: the step summary lost the counts, or does not say where the "
                  "per-manifest listing went")
            check("UNPROTECTABLE" in _scale_summary or not any(w.problem for w in _scale_plan.wanted),
                  "ARM 43: a PROBLEM line was dropped from the step summary with the listing")
            # The backstop: whatever grows next, the writer itself refuses to cross the budget and
            # says so ONCE, rather than letting GitHub drop the whole summary.
            _summary.write_text("", encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()):
                for _n in range(SUMMARY_BUDGET_BYTES // 40):
                    emit(f"filler line {_n:08d} " + "x" * 40)
            _backstop = _summary.read_text(encoding="utf-8")
            check(_summary.stat().st_size <= SUMMARY_LIMIT_BYTES
                  and _backstop.count(SUMMARY_CUT_MARKER.strip()) == 1,
                  f"ARM 43: the summary writer crossed the limit ({_summary.stat().st_size} "
                  "bytes) or did not mark the cut exactly once")
    finally:
        if _saved_summary is None:
            os.environ.pop("GITHUB_STEP_SUMMARY", None)
        else:
            os.environ["GITHUB_STEP_SUMMARY"] = _saved_summary

    # ── ARM 29: the harness drives the SAME path as run(), or it guards nothing ─────────────────
    # A self-test whose subject moved and whose roots did not keeps passing about code that is no
    # longer what runs. Compare the calls, mechanically.
    import ast as _ast
    import inspect as _inspect

    def _calls(function) -> set[str]:
        tree = _ast.parse(textwrap.dedent(_inspect.getsource(function)))
        return {node.func.id for node in _ast.walk(tree)
                if isinstance(node, _ast.Call) and isinstance(node.func, _ast.Name)}

    # Excluded on purpose: the report (the harness asserts the PLAN, not its rendering), the
    # builtins, and the three inputs the harness takes as PARAMETERS rather than reading — the two
    # scanners and the roster file.
    run_calls = _calls(run) - {"report", "emit", "print", "Registry", "len", "bool", "sorted",
                               "set", "any", "all", "sum", "read_instance_roster",
                               "read_registry_dispositions", "read_repository_roster",
                               # …and the derived push-target set, for the same reason: it is a
                               # repository-tree read the harness takes as a parameter.
                               "publish_targets",
                               "scan_overlays_local", "scan_overlays_remote",
                               # the scanners' pool wrapper, and the progress lines (reporting,
                               # like `print`), and the pool bound they print
                               "scan_fleet", "progress", "worker_count"}
    missing = run_calls - _calls(_drive)
    check(not missing,
          f"ARM 29: run() calls {sorted(missing)} and the self-test harness does not, so those "
          "steps are unfalsified. Mirror them in _drive.")

    # 🚨 AND THE OTHER DIRECTION, which is the one that stayed green under falsification: every arm
    # above can pass while `run()` no longer PERFORMS the step, because the harness has its own copy
    # of the sequence. Deleting `extractor_control()` from `run()` alone left this self-test green
    # until this check existed. Name the steps the protection decision must make.
    required = {"extractor_control", "read_instance_roster", "read_registry_dispositions",
                "read_repository_roster", "check_repository_roster",
                # Both directions on the registry table, named here for the same reason every other
                # step is: the harness has its own copy of the sequence, so an arm can pass about a
                # step `run()` has stopped taking.
                "check_registry_roster", "publish_targets",
                "build_instances", "classify_foreign_registries",
                "running_repositories_of", "resolve_running_sets", "resolve_and_classify", "classify_tags",
                "read_inventory", "build_plan", "apply_locks", "apply_tag_locks"}
    # expand_platform_closure is called from inside resolve_and_classify, so it is asserted here
    # by name rather than through run()'s own call list.
    if "expand_platform_closure" not in _calls(resolve_and_classify):
        check(False, "ARM 29: resolve_and_classify no longer expands an index to its platform "
                     "manifests, so a locked index would be protected with a hole under it")
    absent = required - _calls(run)
    check(not absent,
          f"ARM 29: run() no longer calls {sorted(absent)}. The self-test drives its own copy of "
          "the sequence, so every arm above would keep passing about a step the nightly job has "
          "stopped taking.")

    for line in failures:
        print(f"::error::self-test: {line}")
    if failures:
        return 1
    print("self-test: official-release protection, the live-installation axis and 25 arms — lock requested on both axes and both overlay shapes, idempotent, "
          "unreadable repo / truncated tree / zero pins / unclassified / malformed / gone / "
          "unresolved tag / indeterminate / unreadable registry all RED with nothing released, "
          "release arm off by default and live when enabled, report-only writes nothing, a lock "
          "write that exits 0 without taking and one whose read-back cannot answer are both RED "
          "and counted as protecting NOTHING, and the two existing pin extractors still agree. AXIS 3: the set an installation is RUNNING is locked though no file pins it, its migration twin with it, the TAG is locked beside the manifest, an installation that did not answer is INCOMPLETE and refuses the unlock arm, silence is never retirement, a stale roster entry and an unknown running set are RED, the digest extractor is controlled against a fixture rather than inferred from the fleet, a tag lock that did not take is counted as protecting NOTHING, a locked INDEX is expanded to the platform manifests acr-cli would otherwise collect out from under it, and the harness provably drives the same path as run(). THE RECORD: every recorded purge step is held to #3842's decided window — at least 30 days by age, no `--keep` build-count quota — with the exact `--ago 7d --keep 10` step this repository carried until 2026-09-13 driven as a literal control, a bare or unreadable `--ago` RED, and the decided window itself proven to PASS; and the pause declaration cannot contradict the statuses it is recorded beside, in either direction. The window is read off each `acr purge` COMMAND — TOKENIZED the way a shell would, so `--include-\"locked\"` is seen as the option it executes as and `echo \"acr purge …\"` is not a purge — every command on the line, `--keep=N` and a bare `--keep` count as quotas, a bare `--ago` is unchecked rather than compliant, and a declaration whose `inForce` is the STRING \"true\" — which every `is True` reader silently treats as absent — is RED in both blocks, as is a block written as an explicit `null`. ANOTHER REGISTRY: an installation whose overlay pins its images somewhere this lane cannot lock is NAMED rather than read as pinning zero (the real `build` overlay shape, whose two `cr.meshweaver.cloud` pins the ACR extractor sees as nothing), an UNDECLARED registry REDS wherever it appears, a declared `fleet-unlockable` one is counted on its own line saying protection there is UNVERIFIED, pinning in BOTH is RED because half covered is not covered, a `*.azurecr.io` that is not this registry is foreign, helm's split repository/tag shape is read, and a reference inside a COMMENT is prose. WHAT DELETES FROM IT (#4230, the SECOND question about the same unit): every declared registry must say what deletes from it or go RED, an empty table is zero-asked rather than clean, a `nothing-deletes` enumeration in which NOTHING is `present` inspected nothing, a `present` written as the STRING \"true\" is RED, the rule and the disposition are checked against EACH OTHER in both directions, a `derived-protected-set` axis that merely WARNS on an incomplete derivation is RED because on a registry with NO LOCK that deletes more rather than protecting less — and the arm that is not about JSON: the committed CHART is re-derived, so a `kind: Job`/`kind: CronJob` rendered beside the registry (quoted or bare), a `maintenance:` window that MOVED, a NEW key in that stanza, the stanza VANISHING, and an executable deletion anywhere in `deploy/`/`.github/` each go RED while the record still reads 'nothing deletes' — with the sweep's every spelling PROVEN to match on a synthetic control, and a deleter named inside a COMMENT proven NOT to. WHAT THIS FLEET PUBLISHES TO IT (#4323, the THIRD question about the same unit): the push targets are DERIVED from the publishing lanes — every `--tag` and every mirror-image-to-registry.sh destination, shell continuations joined, with the two readers falsified SEPARATELY because disabling the mirror call loses a whole registry while disabling the join loses one repository — a `third-party` host this fleet pushes to with no `publishes` block is RED (that is the defect, and it validated green for a day), an undeclared push target is RED, the declared repositories are held to the derived set in BOTH directions, `operator-retained` is the only rule a publication may claim and may enumerate no deleters and authorize no cleanup, a `fleet-unlockable` host is NOT made to declare the same fact twice, a renamed lane REDS rather than deriving nothing — and the two arms that stop the block being prose: an overlay pinning one of OUR published repositories is RED while the bootstrap image on the SAME host is not, and the report never prints our own images under 'declared NOT ours to retain'. WHICH REPOSITORY DECLARES IT (#3438, the identity): an installation is `owner/name:id`, so TWO deployments repositories may each declare a `memex` and both are built, probed at their own hosts and protected against their own repository's pins — while ONE repository declaring an id in two overlays is still ambiguous and still RED, and two installations of the same id can never be LABELLED the same way. The roster resolves against that identity: an entry naming its `repo` reaches only that repository's installation, an unqualified entry for an id two repositories declare is RED rather than applied to either, and an `id` carrying a `:` or a `repo` that is not an `owner/name` is refused before it can exempt nobody while reading as a declaration. AND THE HALF THAT STOPS THE QUALIFICATION BECOMING AN EXEMPTION: every repository whose tree carries deployment overlay FILES must be named in the `repositories` table — an undeclared one is RED on the real decision path, a stale name is RED, a repository whose tree could NOT be read is skipped there and still reds the run, and the control (a fully declared fleet) passes — while the STALE direction, which needs the WHOLE fleet as its denominator, is asserted only over a full discovery, so a `--repos` / `--root` scan neither reds on a record that is right nor stays silent about not having asked. Two roster entries that RESOLVE to one installation are RED rather than applied in key order with the loser invisible, and a DECLARED repository whose tree could not be read does not also produce the contradictory stale line. OUT OF ESTATE: our images in a registry outside this fleet's reach are declared rather than described falsely — the rule PRINTS on every run, may enumerate no deleters, must name its `estate` and must carry `cleanupAuthorized: false`, and it is REFUSED for any host this fleet's own publishing lanes push to and refused outright where that derivation cannot be trusted, which is what keeps it from being a trapdoor out of `nothing-deletes` — and the report calls its references a LIST rather than \"a protected set a cleanup must KEEP\", which would contradict the declaration printed beside it. NAME PROTECTION (#3438, Memex#219): with NO lock written and every subject 400 days old, the committed record reaches no release channel, no arming marker and no official version on any repository it names, still reaches every per-build identity shape past 30 days and none under it — the pre-#3438 `.*` filters proven to reach them as the negative control — the record check reds on such a filter, the purge model SEARCHES the tag half the way acr-cli does, and a declared drift may narrow a TAG half but never move a REPOSITORY. THE PUBLIC LOG (Plugins#4364): a deployment record that is not the fleet's own — another owner, no owner, an unparseable one — has every identifier withheld from the real report through the filter main() installs, an installation no fleet record names is withheld with its host, a split or differently-cased write does not pass, a too-short identifier is RED, and the fleet's own paths are still printed.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Lock every manifest the fleet pins.")
    parser.add_argument("--repos", help="comma-separated owner/name list to scan")
    parser.add_argument("--discover", action="store_true",
                        help="enumerate the fleet from the App installation this token belongs to")
    parser.add_argument("--root", help="read one repository from a local checkout instead")
    parser.add_argument("--registry", default=REGISTRY_DEFAULT)
    parser.add_argument("--apply", action="store_true",
                        help="write the locks (default: report what it WOULD do)")
    parser.add_argument("--release-unpinned", action="store_true",
                        help="also RELEASE locks nothing pins any more — off by design; "
                             "MW_ACR_RELEASE_UNPINNED=true is the other way to ask")
    parser.add_argument("--describe-purge-file", metavar="PATH",
                        help="print, as JSON, the tokenized `acr purge` steps of one task "
                             "definition — the parser acr-retention-tasks.sh shares")
    parser.add_argument("--declared-drift", nargs=3, metavar=("LIVE", "RECORDED", "TASK"),
                        help="hold a DECLARED drift (recordAheadOfRegistry) to the invariants the "
                             "declaration does not excuse — acr-retention-tasks.sh verify")
    parser.add_argument("--check-retention-record", metavar="ROOT",
                        help="assert the committed .github/acr-retention record still describes a "
                             "purge the lock can protect against; no credential, no network")
    parser.add_argument("--chart-root", metavar="DIR",
                        help="with --check-registry-retention: a checkout of the repository a "
                             "`retention.chartRepository` names, so its chart is re-derived here")
    parser.add_argument("--check-registry-retention", metavar="ROOT",
                        help="assert every registry the fleet pins in says what DELETES from it, "
                             "and that the committed chart still agrees (#4230); "
                             "no credential, no network")
    parser.add_argument("--self-test", action="store_true",
                        help="prove every arm fires and stays silent; no network")
    args = parser.parse_args()

    # 🚨 LINE-BUFFERED, so a run cut at its job cap still shows what it did. Piped stdout is
    # block-buffered by default, and the three cancelled nightly runs flushed nothing at all.
    sys.stdout.reconfigure(line_buffering=True)
    if args.self_test:
        return self_test()
    if args.describe_purge_file:
        return describe_purge_file(args.describe_purge_file)
    if args.declared_drift:
        return declared_drift(*args.declared_drift)
    if args.check_retention_record:
        return check_retention_record(args.check_retention_record)
    if args.check_registry_retention:
        return check_registry_retention(args.check_registry_retention, args.chart_root)
    if args.root:
        repos = [args.repos or "local"]
    elif bool(args.repos) == bool(args.discover):
        parser.error("give exactly one of --repos, --discover or --root")
    else:
        repos = (consistency.discover_repos() if args.discover
                 else [r.strip() for r in args.repos.split(",") if r.strip()])

    # 🚨 Every line from here on goes through the public-log filter (Plugins#4364): a customer
    # deployment's identifiers are withheld the moment the scan has read them, in this process's
    # own output, before the runner sees a byte.
    install_public_log()
    masked = mask_private_roster()
    if masked:
        print(f"private roster: {len(masked)} identifier(s) registered as log masks")
    release_enabled = (args.release_unpinned
                       or os.environ.get("MW_ACR_RELEASE_UNPINNED", "").strip().lower() == "true")
    print(f"scanning {len(repos)} repository(ies) on both pin axes: {', '.join(repos)}")
    return run(repos, args.registry, args.apply, release_enabled, args.root,
               fleet_is_complete=scan_is_complete(args.discover, args.root))


if __name__ == "__main__":
    sys.exit(main())
