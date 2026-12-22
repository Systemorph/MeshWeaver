#!/usr/bin/env python3
"""Generate (or --check) the per-plugin `manifest.lock` files.

Each top-level plugin folder carries a CI-verified `<Plugin>/manifest.lock` — a sidecar,
machine-maintained sync/version index: a sha256 per file (raw bytes, every file in the folder)
plus a deterministic `moduleVersion` derived from the sorted (path, hash) pairs. The mesh node
remains the manifest for the MESH; manifest.lock exists so installers/sync can diff a plugin
cheaply and detect drift. The `.lock` extension keeps it invisible to the node importers and
validators, which only look at `*.json`.

TWO version fields, and the difference matters:

  moduleVersion  a content HASH. Identifies a tree exactly, but is unordered — it cannot express
                 "at least 1.2", so nothing can pin against it.
  version        SemVer `MAJOR.MINOR.PATCH`, the number dependents pin against, and the one
                 `scripts/tag-modules.py` publishes as the git tag `<Module>/vMAJOR.MINOR.PATCH`.

`version` is assembled at build time, never hand-maintained:

  MAJOR.MINOR   AUTHORED in the module's `index.json` (`content.version`, default `1.0`). These
                carry intent — a breaking change, a new feature — so a human owns them.
  PATCH         DERIVED. It counts content changes, not builds: the tree's `moduleVersion` is
                compared against the hash recorded in the highest RELEASE for the series and bumped
                only when they differ. A version that moved on every CI run would leave every
                dependent's pin permanently stale; a version someone had to remember to bump would
                ship two different trees under one number.

🚨 A RELEASE HAS TWO WITNESSES, and reading only one of them is a hole. The `<Module>/vX.Y.Z` tag
is the published label; the trunk's COMMITTED `manifest.lock` is the claim the tag is a label FOR.
They are not simultaneous: a merge lands the lock immediately, and the tag job publishes the tag
minutes later. Derive from tags alone and every branch regenerating inside that window computes the
number main just took — for a different tree — and `--check-versions` passes, because it derives the
same number it is checking (#434, twice in one afternoon). So the baseline is the HIGHEST of the two
witnesses, and the derivation is otherwise unchanged: same patch when this tree's content hash is
the one that release recorded, +1 when it moved.

🚨 BOTH WITNESSES ARE INPUTS, so both are verified, never assumed. A checkout whose tags are a few
hours old derives a number one release too low — and `--check-versions`, reading those same stale
tags, agrees with it. That is a gate going green on evidence it cannot vouch for (AGENTS.md → "A
gate NEVER tests its own inputs"), and it is not hypothetical: it burned three CI cycles on
2026-08-12. Every command that DERIVES a version (the generator and `--check-versions`) therefore
first asks the remote what it has published AND where its default branch points, catches up when it
can, and fails LOUDLY when it cannot. There is no offline/skip branch: an unverifiable baseline is a
red gate, not a green one.

🚨 THIS IS THE CANONICAL COPY, and it is the PLATFORM's (AGENTS.md → "never hand-roll a node
repo's CI"; ModuleBuildArchitecture.md → "scripts are centralized — the lane fetches the platform's
copy at the pin; repos keep only allow-files"). `node-repo-validate.yml` fetches THIS file at the
caller's pinned `platform-ref` and runs it against the caller's tree, exactly as the compile-check
lane runs `.github/scripts/compile-check.py`. It used to be vendored per repo, and the six copies
had drifted to five different vintages by the time this landed (measured 2026-09-07): Plugins 1157
lines, Education 646, Reinsurance 644, SocialMedia 643, Manufacturing 305, a since-archived repo 646. Each fix landed
in one of them — #434 (two witnesses), #942/#1023 (--resolve), #1426 (the trunk baseline) — and the
other five kept the bug. Manufacturing's copy never grew the trunk witness at all.

WHAT STAYS IN THE CALLER — `scripts/gen-manifests.config.json`, its allow-file:

    {"skip": ["src", "test", "scripts", "e2e", "WhatsNew", ".git", ".github", ".claude",
              ".worktrees"],
     "hashModuleSources": false}

  skip                REQUIRED. The top-level directories that are NOT node packages. Per-repo by
                      construction — a name that is a scratch directory in one repo is a shipping
                      package in another — and `validate-repos.py`'s `package_dirs(root)` must
                      return what `plugin_dirs` returns, which the lane's
                      `check-package-enumeration.py` asserts on the checkout and on a fixture.
  hashModuleSources   Optional, default FALSE. When true, a MIXED package's `src/` project (and the
                      in-tree siblings riding its bundle) is hashed into its moduleVersion — the
                      #878 fix — which needs the caller to ship a `scripts/project-closure.py`
                      exposing graph_of / module_owned / riding_siblings. Default false because
                      turning it on MOVES every mixed package's content hash and therefore its
                      published version: measured on MeshWeaver.SocialMedia, whose own
                      project-closure.py answers #878 with a separate `--closure` gate and warns in
                      bold against hashing `src/` here. It is a per-repo DESIGN choice, declared, and
                      never inferred from whether a file happens to exist — a capability that
                      silently degrades on a missing input is the skip-trapdoor shape AGENTS.md
                      forbids. `true` with an unusable project-closure.py is a hard error naming it.
  builderInputs       Optional, default none; needs hashModuleSources. Repo-relative files or
                      directories that every MIXED package's assembly is BUILT WITH though no package
                      contains them: the module-libraries shelf, the build extension. They are hashed
                      into every mixed package's moduleVersion, so a bundle whose content moved because
                      the BUILDER moved gets its own patch number instead of being republished under a
                      number every consumer already holds (MeshWeaver.Plugins#7184). An entry that is
                      not in the tree is a hard error naming it. NOT covered, by construction: what is
                      not in the caller's tree — the platform image and the module builder it carries.

There is deliberately NO default for `skip` and no fallback when the config is missing: the whole
point of enumerating packages is knowing which directories are packages, and a guessed answer either
demands a manifest.lock for a scratch directory or silently stops versioning a real module.

Usage. In CI the lane runs this file directly out of RUNNER_TEMP with `MW_REPO_ROOT` set. Locally,
through the caller's `scripts/platform-script.py`, which resolves THIS file at the repo's pinned
lane sha — the same resolver the compile-check centralization introduced. A caller that has adopted
the lane but not yet grown that resolver still runs its own `scripts/gen-manifests.py` locally; the
two agree, and the resolver is what retires the copy:
    python3 scripts/platform-script.py gen-manifests.py           # (re)write stale/missing manifests
    python3 scripts/platform-script.py gen-manifests.py --check       # exit 1 if any manifest is missing/stale
    python3 scripts/platform-script.py gen-manifests.py --check-versions   # exit 1 if any version is wrong for its tree
    python3 scripts/platform-script.py gen-manifests.py --resolve     # finish a merge whose ONLY conflicts are locks
    …and for a repo whose config declares `lockOwner: main` (see LOCK_OWNERS):
    python3 scripts/platform-script.py gen-manifests.py --materialize # write THIS tree's locks, no network, never commit
    python3 scripts/platform-script.py gen-manifests.py --settle      # MAIN only: write + prove the claim for its settlement PR
    …plus --no-fetch on either deriving command: still VERIFY the baseline against the remote, just
    never write to the object/tag database. It can only make the run stricter — a stale checkout
    fails instead of catching itself up.

Deterministic output (sorted keys, LF, trailing newline); an up-to-date manifest is left
byte-untouched so its recorded sourceCommit survives no-op runs. Stdlib only.
"""
import hashlib
import importlib.util
import json
import os
import re
import subprocess
import sys
from pathlib import Path

# 🚨 ONE answer to "what does this module's bundle contain", not two. The CALLER's
# `scripts/project-closure.py` owns the compiled half's graph AND the module-owned/image-shipped
# split that decides which in-tree siblings RIDE a bundle (Plugins #1118); this file hashes exactly
# that set. Imported by path because its file name is not a Python identifier.
#
# Loaded LAZILY and only for a repo whose config says `hashModuleSources: true` — this file now runs
# against every satellite, and four of them ship no project-closure.py at all. The load is still
# MANDATORY once declared: a repo that asks for module-source hashing and cannot get it fails RED
# naming the missing API, never degrades to a different (and silently smaller) content hash.
_CLOSURE_API = ("graph_of", "module_owned", "riding_siblings")
_CLOSURE_CACHE: dict[Path, object] = {}


def _project_closure(root: Path):
    """The caller's project-closure.py, or a hard error saying why its module hashing cannot run."""
    key = root.resolve()
    if key not in _CLOSURE_CACHE:
        path = key / "scripts" / "project-closure.py"
        if not path.is_file():
            raise SystemExit(
                f"✗ gen-manifests: this repo's config sets hashModuleSources=true, which hashes a "
                f"mixed package's src/ project into its moduleVersion, but {path} does not exist. "
                f"Ship it, or set hashModuleSources=false in scripts/gen-manifests.config.json — "
                f"and note that flipping it MOVES every mixed package's version.")
        spec = importlib.util.spec_from_file_location("project_closure", path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        missing = [a for a in _CLOSURE_API if not hasattr(module, a)]
        if missing:
            raise SystemExit(
                f"✗ gen-manifests: {path} does not expose {', '.join(missing)} — the "
                f"module-owned/riding-siblings split (Plugins #1118) that hashModuleSources=true "
                f"depends on. An older project-closure.py cannot answer it, and hashing without it "
                f"would record a DIFFERENT content hash under the same rules. Update that script, "
                f"or set hashModuleSources=false.")
        _CLOSURE_CACHE[key] = module
    return _CLOSURE_CACHE[key]

VERSION_RE = re.compile(r"\d+\.\d+\.\d+")
# `<Module>/vMAJOR.MINOR.PATCH` — the shape scripts/tag-modules.py publishes.
MODULE_TAG_RE = re.compile(r"^.+/v\d+\.\d+\.\d+$")
# Every flag this script understands. An unrecognised one is an ERROR, never a silent fall-through
# to the writer: `--check-verisons` used to sail past both `if` arms, REWRITE the manifests and
# exit 0 — a "check" that mutated the tree and reported success.
KNOWN_ARGS = {"--check", "--check-versions", "--list-packages", "--materialize", "--no-fetch",
              "--resolve", "--self-test", "--settle"}

SCHEMA = "mw-manifest/1"

# 🚨 WHO WRITES THE COMMITTED LOCK — declared per repo in the allow-file (`lockOwner`).
#
#   branch  (default) every commit carries locks that describe its own tree; a pull request
#           regenerates and commits them and `--check` fails a stale one. The historical contract.
#   main    the lock is a MAIN artifact. A pull request commits NO lock change (`--check` fails one
#           that does); main's settle job (`--settle`) regenerates the locks over the merged tree
#           and opens/refreshes the required-check settlement PR; a CI job that reads a lock off a
#           tree main has not settled yet runs `--materialize` first (local, deterministic, never
#           committed).
#
# Why `main` exists: a lock's trailer (`moduleVersion`, `sourceCommit`, `version`) changes on EVERY
# content change to its module, and its `files` lines are neighbours, so two pull requests touching
# one module always conflict on it — and GitHub decides mergeability on its own servers, where no
# merge driver runs. The only state in which a merge on main cannot turn another pull request DIRTY
# over a lock is one in which pull requests do not write locks. Measured on MeshWeaver.Plugins
# (2026-09-27): every conflicting non-draft pull request conflicted on generated locks and nothing
# else. Doc: Doc/Architecture/ModuleVersioning → "Who writes the lock".
LOCK_OWNER_BRANCH = "branch"
LOCK_OWNER_MAIN = "main"
LOCK_OWNERS = {LOCK_OWNER_BRANCH, LOCK_OWNER_MAIN}
SETTLEMENT_PR_BRANCH = "ci/settle-manifest-locks"
SETTLEMENT_PR_AUTHOR = "meshweaver-cloud[bot]"
# 🚦 EVERY DELIVERY LINE SETTLES ITS OWN LOCKS (policy `major-lines-run-separately`). A repo that
# carries more than one delivery line (MeshWeaver.Plugins: `main` for v4, `main3` for v3) owns each
# line's locks on that line's branch, so each line has its OWN settle pull request: the default
# branch's is `ci/settle-manifest-locks` (unchanged), another line's is `ci/settle-manifest-locks-<line>`
# — never one branch for two bases, which would propose one line's evidence onto the other.
# MeshWeaver.Plugins#5638: `main3` was recognised as no settle base at all, so nothing merged there
# since the split ever reached a line-3 instance.
LOCK_TRUNK_ENV = "MW_LOCK_TRUNK"


def settlement_branch(base_ref: str, default_branch: str | None) -> str | None:
    """The settle pull request's head branch for a pull request into `base_ref`, or None when the
    repository's default branch is not known — never a guessed `main` (a fork, or a sibling node
    repo, may not use it), so an event without `repository.default_branch` is no settle at all."""
    if not base_ref or not default_branch:
        return None
    if base_ref == default_branch:
        return SETTLEMENT_PR_BRANCH
    return f"{SETTLEMENT_PR_BRANCH}-{base_ref}"
# 🚨 THE FLOOR STAMP RIDES THE SETTLE (policy `floor-stamp-rides-the-settle`). A node repo that
# stamps package floors (`content.minMeshVersion` + a `<Package>/mesh-floor.lock` witness, written by
# main's run once it has compiled and tested the sources) used to land that stamp as a SECOND bot
# pull request, and the stamp's own index.json change then unsettled the lock it sat beside — a
# source change took four merges to publish (source, stamp, settle, publishing run). The settlement
# pull request may therefore also carry, for an enumerated package, its `mesh-floor.lock` and an
# `index.json` whose ONLY change is `content.minMeshVersion`. Nothing else widens: any other
# index.json change, an added or deleted index.json, or any other path is still refused, and the
# locks must still be exactly what `--settle` derives for the PR's tree (which includes the stamp).
# A lock-only settlement is accepted exactly as before.
FLOOR_FIELD = "minMeshVersion"
FLOOR_WITNESS = "mesh-floor.lock"
# The caller's allow-file. Named by MW_MANIFEST_CONFIG when the lane places it elsewhere; otherwise
# it sits beside the caller's other policy files.
CONFIG_NAME = "gen-manifests.config.json"
_CONFIG_CACHE: dict[Path, dict] = {}


def config_path(root: Path) -> Path:
    override = os.environ.get("MW_MANIFEST_CONFIG")
    return Path(override).resolve() if override else root / "scripts" / CONFIG_NAME


def config(root: Path) -> dict:
    """This repo's declared package policy, or a hard error. NEVER a guessed default.

    A missing/garbled config is fatal on purpose. Every other answer is worse: an empty skip set
    demands a manifest.lock for `scripts/` and `.github/`, and a guessed one silently stops
    versioning a real module — a module whose version never moves is built, shelved, and fetched by
    nobody (#878), which is the failure this whole file exists to prevent.
    """
    key = root.resolve()
    if key not in _CONFIG_CACHE:
        path = config_path(key)
        try:
            raw = json.loads(path.read_text(encoding="utf-8"))
        except FileNotFoundError:
            raise SystemExit(
                f"✗ gen-manifests: {path} not found. This is the PLATFORM's canonical script and it "
                f"does not guess which top-level directories are packages — see the header for the "
                f"file's shape. validate-repos.py's package_dirs(root) must return the same packages "
                f"this file's plugin_dirs does — the lane's check-package-enumeration.py asserts it.")
        except (OSError, json.JSONDecodeError) as ex:
            raise SystemExit(f"✗ gen-manifests: {path} is unreadable: {ex}")
        if not isinstance(raw, dict):
            raise SystemExit(f"✗ gen-manifests: {path} must hold a JSON object, not {type(raw).__name__}.")
        skip = raw.get("skip")
        if not isinstance(skip, list) or not all(isinstance(x, str) for x in skip):
            raise SystemExit(
                f"✗ gen-manifests: {path} has no usable \"skip\" — it must be a list of the "
                f"top-level directory names that are NOT node packages.")
        unknown = set(raw) - {"skip", "hashModuleSources", "builderInputs", "lockOwner"}
        if unknown:
            # A typo'd key is a policy that silently does not apply; `hashModulesSources: true`
            # would read as false and quietly stop hashing src/ into a mixed package's version.
            raise SystemExit(
                f"✗ gen-manifests: {path} has unknown key(s): {', '.join(sorted(unknown))}. "
                f"Known: builderInputs, hashModuleSources, lockOwner, skip.")
        if not isinstance(raw.get("hashModuleSources", False), bool):
            raise SystemExit(f"✗ gen-manifests: {path}'s \"hashModuleSources\" must be true or false.")
        builder_inputs = raw.get("builderInputs", [])
        if not isinstance(builder_inputs, list) or not all(
                isinstance(x, str) and x and ".." not in Path(x).parts and not Path(x).is_absolute()
                for x in builder_inputs):
            raise SystemExit(f"✗ gen-manifests: {path}'s \"builderInputs\" must be a list of "
                             f"repo-relative paths.")
        if builder_inputs and not raw.get("hashModuleSources", False):
            # They extend the module half of the hash; without it the key would silently do nothing.
            raise SystemExit(f"✗ gen-manifests: {path} declares \"builderInputs\" without "
                             f"\"hashModuleSources\": true — they would be hashed into nothing.")
        owner = raw.get("lockOwner", LOCK_OWNER_BRANCH)
        if owner not in LOCK_OWNERS:
            # An unknown owner must not silently read as the default: `"lockOwner": "Main"` would
            # otherwise go on demanding committed locks from every pull request.
            raise SystemExit(
                f"✗ gen-manifests: {path}'s \"lockOwner\" is {owner!r}; known: "
                f"{', '.join(sorted(LOCK_OWNERS))}.")
        _CONFIG_CACHE[key] = {"skip": set(skip),
                              "hashModuleSources": bool(raw.get("hashModuleSources", False)),
                              "builderInputs": sorted({Path(x).as_posix() for x in builder_inputs}),
                              "lockOwner": owner}
    return _CONFIG_CACHE[key]


def skip_set(root: Path) -> set[str]:
    """Directories that are NOT node packages — declared per repo; the lane's
    check-package-enumeration.py holds validate-repos.py's enumeration to this one's. A directory
    in one and not the other either gets validated as nodes it does not contain, or has a
    manifest.lock demanded for a package it is not.

    🚨 The DECLARATION is not the whole rule — see `plugin_dirs`, which also drops every
    dot-directory. A caller's guard that compares this set against its own enumerator's SKIP is
    comparing declarations and will answer green over two enumerations that disagree; ask
    `--list-packages` for the effective answer instead."""
    return config(root)["skip"]


# Files never part of a plugin's content.
EXCLUDE_FILES = {"manifest.lock", ".DS_Store"}


def plugin_dirs(root: Path) -> list[Path]:
    # A DOT-directory is never a package — MeshWeaver.Education's copy grew this rule and the other
    # five never got it. Tooling writes them (`check-examples.py` builds under `.example-check/`,
    # `platform-script.py` caches under `.platform-scripts/`) and hashing one as an extra "module"
    # is how a scratch build ends up demanding a manifest.lock. Every repo's declared skip list
    # already names the dot-directories it happened to hit; this makes the rule the same everywhere
    # instead of each list re-discovering it.
    skip = skip_set(root)
    return sorted((d for d in root.iterdir()
                   if d.is_dir() and d.name not in skip and not d.name.startswith(".")),
                  key=lambda d: d.name)


# 🚨 WHAT A PACKAGE IS (MeshWeaver#9075): a candidate directory from `plugin_dirs` that holds a
# package ROOT — `<Package>/index.json`, the node the mesh imports the partition from. Every lock this
# script writes, checks, materializes, settles or resolves is for a package; `mesh-floors.py`
# (`packages()`) has always required the same root, and the two must agree.
#
# `plugin_dirs` stays the NAME enumeration on purpose: the lane's check-package-enumeration.py holds
# every caller's `validate-repos.package_dirs` (a pure function of top-level names) to it, so a
# root-sensitive `plugin_dirs` would disagree with every validator on a fixture of empty folders.
#
# A candidate with NO root is not a package. When the files it holds are this tooling's own
# GENERATED files — a `manifest.lock`, a floor witness — it is what removing a package leaves behind:
# a GHOST. Before this split, `plugin_dirs` alone decided, so `--settle` re-locked the ghost (version
# 1.0.0, `files` = the witness, moduleVersion = the hash of nothing — measured on MeshWeaver.Plugins
# for `Parties/`, `SharePoint/`), `--check` refused the pull request deleting its lock, and nothing
# could ever finish the removal. Now the writer (`generate`, so `--settle` too) DELETES a ghost's
# generated files, the settlement validator accepts that deletion, and `check_untouched` lets a
# removal pull request delete the lock of a package whose root it deleted.
PACKAGE_ROOT = "index.json"
GENERATED_FILES = ("manifest.lock", FLOOR_WITNESS)


def is_package(directory: Path) -> bool:
    return (directory / PACKAGE_ROOT).is_file()


def packages(root: Path) -> list[Path]:
    """The packages: every `plugin_dirs` candidate that holds a package root (`index.json`)."""
    return [d for d in plugin_dirs(root) if is_package(d)]


def orphaned_generated(root: Path) -> list[str]:
    """Repo-relative paths of GENERATED files (`manifest.lock`, the floor witness) inside a candidate
    directory that has no package root — what a removed package leaves behind. Sorted."""
    return sorted(f"{d.name}/{name}" for d in plugin_dirs(root) if not is_package(d)
                  for name in GENERATED_FILES if (d / name).is_file())


def remove_orphaned_generated(root: Path) -> list[str]:
    """Delete every `orphaned_generated` file (main owns them under `lockOwner: main`; the generator
    writes them under `lockOwner: branch`), then the folder if nothing else is left in it. Returns
    what was deleted. A folder that still holds other files keeps them and is NAMED: it is not a
    package, and nothing hashes, versions or bundles it."""
    removed = orphaned_generated(root)
    for rel in removed:
        (root / rel).unlink()
        print(f"  − {rel}: deleted — {rel.split('/')[0]}/ has no {PACKAGE_ROOT}, so it is not a "
              f"package and this generated file describes nothing (MeshWeaver#9075)")
    for folder in sorted({rel.split("/")[0] for rel in removed}):
        directory = root / folder
        # Finder's `.DS_Store` goes only with the folder itself: when anything else is left, it is
        # not this tooling's to delete.
        if [p.name for p in directory.iterdir()] == [".DS_Store"]:
            (directory / ".DS_Store").unlink()
        try:
            directory.rmdir()
        except OSError:
            print(f"  ⚠ {folder}/ still holds files but has no {PACKAGE_ROOT} — it is not a package; "
                  f"add its root or remove the folder")
    return removed


def list_packages(root: Path) -> int:
    """Prints the EFFECTIVE package enumeration — one name per line, sorted, nothing else.

    🚨 This exists because a repo that enumerates its top-level packages TWICE cannot keep the two
    in step by comparing declarations (#4774). `plugin_dirs` applies the declared `skip` AND an
    implicit dot-directory rule; a caller's `check-skip-sets.py` that asserts
    `validate-repos.SKIP == skip_set(root)` compares only the first half, so equal declared sets
    over different effective enumerations answer green — the guard's own docstring calls that
    "worse than the drift it exists to catch". Measured on five satellites' main: their second
    enumerator has no dot rule, so an undeclared top-level `.foo` is skipped here and walked there.

    The answer is machine-readable on purpose: a caller diffs its own enumerator's output against
    this and needs no copy of either rule. stdout carries ONLY the names, so a reader of the
    diff sees packages and never a banner; every diagnostic a failure needs is on stderr.
    """
    names = [d.name for d in plugin_dirs(root)]
    for name in names:
        print(name)
    # The DENOMINATOR, on stderr so it cannot reach a diff: a caller comparing against an empty
    # answer must be able to tell "this repo declares no packages" from "the enumeration found
    # none", and an empty stdout alone cannot say which.
    print(f"gen-manifests --list-packages: {len(names)} package(s) under {root}", file=sys.stderr)
    return 0


def declared_module(plugin: Path) -> str | None:
    """The assembly a MIXED package ships, from its root `content.module`, or None."""
    idx = plugin / "index.json"
    if not idx.is_file():
        return None
    try:
        content = (json.loads(idx.read_text(encoding="utf-8")) or {}).get("content") or {}
    except (json.JSONDecodeError, OSError):
        return None
    m = content.get("module")
    return m if isinstance(m, str) and m else None


# The project graph and the module-owned split are read once per root: `module_source_files` runs
# for every mixed package, and rebuilding the graph each time would walk every csproj under `src/`
# ~30 times for one identical answer.
_CLOSURE_INPUTS: dict[Path, tuple[dict[str, set[str]], set[str]]] = {}


def _closure_inputs(root: Path) -> tuple[dict[str, set[str]], set[str]]:
    key = root.resolve()
    if key not in _CLOSURE_INPUTS:
        closure = _project_closure(key)
        _CLOSURE_INPUTS[key] = (closure.graph_of(key), closure.module_owned(key))
    return _CLOSURE_INPUTS[key]


def _git_visible_files(root: Path, directory: Path) -> list[Path]:
    """Files in a directory that belong to the Git-visible working tree.

    The lock describes files Git can publish: tracked and non-ignored untracked files. Ignored
    build/test outputs must not move the version (#42).
    """
    relative = directory.relative_to(root).as_posix()
    listed = git(root, ["ls-files", "--cached", "--others", "--exclude-standard", "-z", "--",
                        f":(literal){relative}"], preserve_output=True)
    if listed is None:
        raise SystemExit(f"✗ gen-manifests: could not enumerate Git-visible files under "
                         f"{relative}")
    return sorted(root / name for name in listed.split("\0") if name)


def _project_paths(proj: Path, root: Path) -> list[Path]:
    """The files of one `src/` project directory that get hashed — ENUMERATION only."""
    found: list[Path] = []
    for path in _git_visible_files(root, proj):
        if not path.is_file() or path.name in EXCLUDE_FILES:
            continue
        rel = path.relative_to(proj)
        if rel.parts and rel.parts[0] in {"bin", "obj"}:
            continue
        found.append(path)
    return found


def _hash_project(proj: Path, root: Path, files: dict[str, str]) -> None:
    """Hash one `src/` project directory into `files`, keyed by its repo-relative POSIX path."""
    for path in _project_paths(proj, root):
        files[path.relative_to(root).as_posix()] = hashlib.sha256(path.read_bytes()).hexdigest()


def _module_source_dirs(plugin: Path, root: Path) -> list[Path]:
    """The `src/` directories a MIXED package's version covers — its own project plus every
    in-tree sibling that RIDES its bundle — or `[]` when this repo did not opt in.

    The selection half of `module_source_files`, split for the same reason as `_project_paths`:
    one enumerator, read by the hashing AND by `--resolve`'s safety check.
    """
    # DECLARED, never inferred. A repo that has not opted in keeps hashing exactly the files it
    # hashed before — flipping this moves every mixed package's content hash and therefore the
    # version its dependents pin, which is a release event, not a script upgrade.
    if not config(root)["hashModuleSources"]:
        return []
    module = declared_module(plugin)
    if not module:
        return []
    # 🚨 A declared module whose project cannot be found FAILS, never hashes nothing: an empty
    # list here silently drops the module's sources from its package's moduleVersion, so a source
    # change would publish under the old version. The caller's `module_project_dir`
    # (MeshWeaver.Plugins#4314) resolves the project at ANY depth under src/ (`src/<cluster>/<name>`)
    # and itself refuses a missing or ambiguous name; an older project-closure.py keeps the flat
    # `src/<module>` path, held to the same refusal.
    closure = _project_closure(root)
    resolver = getattr(closure, "module_project_dir", None)
    if callable(resolver):
        try:
            rel = resolver(root, module, required=True)
        except Exception as exc:  # the caller's own layout error, whatever its class is called
            raise SystemExit(f"✗ gen-manifests: {plugin.name} declares content.module {module!r}, "
                             f"which {exc}") from exc
        if not rel:
            raise SystemExit(f"✗ gen-manifests: {plugin.name} declares content.module {module!r}, but "
                             "project-closure.py's module_project_dir found no project for it — a mixed "
                             "package whose module sources cannot be hashed must not be versioned without them.")
        rel = Path(rel).as_posix()
    else:
        rel = f"src/{module}"
    proj = root / rel
    if not proj.is_dir():
        raise SystemExit(f"✗ gen-manifests: {plugin.name} declares content.module {module!r}, but {rel}/ "
                         "does not exist — a mixed package whose module sources cannot be hashed must not "
                         "be versioned without them (hashModuleSources=true). Restore the project, fix the "
                         "declared module name, or drop content.module.")
    dirs = [proj]
    graph, owned = _closure_inputs(root)
    for sibling in closure.riding_siblings(root, rel, graph, owned):
        directory = root / sibling
        if directory.is_dir():
            dirs.append(directory)
    # What the assembly is built WITH (#7184). A declared input that is gone FAILS: skipping it would
    # quietly return every mixed package to a version that does not follow its builder.
    for declared in config(root)["builderInputs"]:
        path = root / declared
        if not path.exists():
            raise SystemExit(f"✗ gen-manifests: builderInputs names {declared!r}, which is not in the "
                             f"tree, so {plugin.name} cannot be versioned. Restore the path, or remove "
                             f"the entry from scripts/{CONFIG_NAME} if no module is built with it any more.")
        if path not in dirs:
            dirs.append(path)
    return dirs


def module_source_files(plugin: Path, root: Path) -> dict[str, str]:
    """The `src/` files a MIXED package's assembly is built from, hashed like its node files.

    🚨 WITHOUT THIS A `src/`-ONLY CHANGE MOVES NO VERSION (#878), so the rebuilt assembly is
    shelved and fetched by nobody. Delivery is keyed on SemVer alone and two gates close on an
    unchanged version BEFORE any bytes are read: `ModuleUpdateDecision` returns `SkipUpToDate`
    with no `If-None-Match`, and the manual Update button returns `InstallResult(0,0)` before the
    module half is composed. Fresh installs get the new assembly; existing portals never do — and
    repo, CI and registry all look green.

    MEASURED 2026-08-29: 12 of 29 mixed packages were in that state. Worst was the engine itself:
    `AI/manifest.lock` byte-identical to tag `AI/v1.0.0` across 205 changed `src/` files, while
    `MeshWeaver.AI` carries `Agent/` and `Skill/` content as embedded resources — so edits to
    built-in agents reached nobody.

    SCOPE — the module's own project PLUS the in-tree siblings that RIDE its bundle, and nothing
    else. That set is the artifact being versioned, and it is neither of the two answers this
    docstring used to weigh (Plugins #1118):

      * not "the own project only" — it UNDER-covers. A `MeshWeaver.*` project whose source lives
        in this repo's `src/` is by construction nowhere in the portal image's `/app`, so when a
        module's closure reaches one the pack lane copies that assembly INTO the bundle (the
        container path's `--with`, from the compiler's own closure manifest; the SDK path's
        `DepsClosure.Derive(..., ownedPlatformNames)`). It MUST ride — nothing else supplies it at
        run time. Measured on `main` @ 22d3c1d8: `MeshWeaver.Blazor` rode 11 bundles and
        `MeshWeaver.Markdown.Collaboration` rode 13, and not one of those 23 packages' locks
        hashed a byte of the assembly it ships. So an edit under `src/MeshWeaver.Blazor/` changed
        what all 11 delivered and moved none of their versions — the #878 defect exactly, one hop
        out, with the same silence: `ModuleUpdateDecision` returns `SkipUpToDate` before any
        download and the manual Update button returns `InstallResult(0,0)` before the module half
        is composed, so fresh installs get the new bytes and existing portals never do.
      * not "the whole reference closure" — it OVER-covers, and that objection stands. An
        IMAGE-SHIPPED sibling (`src/platform-shipped.txt`) is excluded from the bundle precisely
        so it cannot land a same-identity duplicate beside `/app`'s copy, so its bytes are not in
        the artifact and must not move its version. A change to `MeshWeaver.AI` therefore still
        does not alter `MeshWeaver.AI.OpenAI`'s version today — and starts to on the day
        MeshWeaver#2599 takes that line out of `platform-shipped.txt` and the assembly begins to
        ride, which is the correct answer at both moments and needs no edit here.

    The `.csproj` IS included, for the entry and every riding sibling: it pins the package
    versions that ride with them.
    """
    files: dict[str, str] = {}
    for directory in _module_source_dirs(plugin, root):
        _hash_project(directory, root, files)
    return files


def _package_paths(plugin: Path, root: Path) -> list[Path]:
    """The package's OWN Git-visible files that get hashed — ENUMERATION only."""
    return [path for path in _git_visible_files(root, plugin)
            if path.is_file() and path.name not in EXCLUDE_FILES]


def hash_files(plugin: Path, root: Path) -> dict[str, str]:
    """POSIX path (prefixed with the plugin dir name) -> sha256 hex of the raw file bytes.

    The package tree includes tracked files and non-ignored untracked files, but not ignored local
    outputs. For a MIXED package this also covers the `src/` project its assembly is built from AND
    the in-tree siblings that ride its bundle — see `module_source_files` for why, and for why the
    set stops exactly there.
    """
    files: dict[str, str] = {}
    for path in _package_paths(plugin, root):
        files[path.relative_to(root).as_posix()] = hashlib.sha256(path.read_bytes()).hexdigest()
    files.update(module_source_files(plugin, root))
    return files


def hashed_paths(root: Path) -> set[str]:
    """Every repo-relative POSIX path `generate()` would hash, from the SAME enumerators
    `hash_files` reads — never a re-statement of their rules. Ignored local outputs are absent from
    both the hash and the resolver's safety check.
    """
    found: set[str] = set()
    for plugin in packages(root):
        for path in _package_paths(plugin, root):
            found.add(path.relative_to(root).as_posix())
        for directory in _module_source_dirs(plugin, root):
            for path in _project_paths(directory, root):
                found.add(path.relative_to(root).as_posix())
    return found


def module_version(files: dict[str, str]) -> str:
    """sha256 over the sorted (path, hash) pairs with unambiguous framing, truncated to 16 hex.
    sourceCommit is deliberately NOT part of the version — only content counts."""
    h = hashlib.sha256()
    for path in sorted(files):
        h.update(f"{path}\n{files[path]}\n".encode("utf-8"))
    return h.hexdigest()[:16]


def git(root: Path, args: list[str], timeout: int = 30, *,
        preserve_output: bool = False) -> str | None:
    """Run a git command, returning stdout or None when it fails (never raises).

    `subprocess.SubprocessError` is caught alongside `OSError` because the network commands below
    can time out, and an uncaught TimeoutExpired would crash the run rather than being reported as
    "could not reach the remote" — which is the answer the freshness check needs to fail loudly on.
    """
    try:
        out = subprocess.run(["git", *args], cwd=root, capture_output=True, text=True,
                             timeout=timeout)
        if out.returncode != 0:
            return None
        return out.stdout if preserve_output else out.stdout.strip()
    except (OSError, subprocess.SubprocessError):
        return None


def _remote_name(root: Path) -> str | None:
    """The remote that publishes this repo's tags — `origin` when present, else the only one."""
    remotes = [r.strip() for r in (git(root, ["remote"]) or "").splitlines() if r.strip()]
    if not remotes:
        return None
    return "origin" if "origin" in remotes else remotes[0]


def _local_module_tags(root: Path) -> dict[str, str]:
    """`<Module>/vMAJOR.MINOR.PATCH` -> object id, from THIS checkout's tag database."""
    listed = git(root, ["for-each-ref", "--format=%(refname:strip=2)\t%(objectname)", "refs/tags"])
    found: dict[str, str] = {}
    for line in (listed or "").splitlines():
        name, _, oid = line.partition("\t")
        if MODULE_TAG_RE.match(name.strip()):
            found[name.strip()] = oid.strip()
    return found


def _published_module_tags(root: Path, remote: str) -> dict[str, str] | None:
    """The same map as PUBLISHED on `remote`, or None when the remote could not be reached.

    `--refs` drops the peeled `refs/tags/X^{}` lines, so an annotated tag compares as its tag
    object — the same id `for-each-ref` reports locally.
    """
    listed = git(root, ["ls-remote", "--tags", "--refs", remote], timeout=60)
    if listed is None:
        return None
    found: dict[str, str] = {}
    for line in listed.splitlines():
        oid, _, ref = line.partition("\t")
        name = ref.strip().removeprefix("refs/tags/")
        if name and MODULE_TAG_RE.match(name):
            found[name] = oid.strip()
    return found


def _tag_drift(local: dict[str, str], published: dict[str, str]) -> list[str]:
    """Published module tags this checkout is missing, or holds pointing somewhere else."""
    return sorted(f"{name} (published {oid[:8]}, local {local.get(name, 'ABSENT')[:8]})"
                  for name, oid in published.items() if local.get(name) != oid)


def _sample(drift: list[str], limit: int = 5) -> str:
    shown = ", ".join(drift[:limit])
    return shown if len(drift) <= limit else f"{shown}, … (+{len(drift) - limit} more)"


def _trunk_branch() -> str | None:
    """The delivery line this run derives against, when it is named — else None (the remote HEAD).

    🚨 A repo with more than one delivery line has more than one trunk, and the remote's HEAD names
    only the default one. Deriving a `main3` tree against `main`'s locks reads a v4 witness for a v3
    tree (discarded by series, so the #434 window is open again on `main3`), and once `main3` cuts
    tags of its own the settle could not tell them from nothing. So, in order:

      1. `MW_LOCK_TRUNK` names the line explicitly (scripts/floor-proposal.sh sets it);
      2. a PUSH to a branch is that branch's run, and the pushed branch IS its trunk;
      3. the line's own settle pull request derives against its base, exactly as its writer did;
      4. otherwise the remote's HEAD — every single-line repo, every ordinary pull request.
    """
    explicit = os.environ.get(LOCK_TRUNK_ENV, "").strip()
    if explicit:
        return explicit.removeprefix("refs/heads/")
    ref = os.environ.get("GITHUB_REF", "").strip()
    if os.environ.get("GITHUB_EVENT_NAME") == "push" and ref.startswith("refs/heads/"):
        return ref.removeprefix("refs/heads/")
    if is_manifest_lock_settlement_pr():
        base = os.environ.get("GITHUB_BASE_REF", "").strip()
        if base:
            return base
    return None


def _published_trunk(root: Path, remote: str) -> tuple[str, str | None] | None:
    """`(ref, oid)` of the TRUNK, whose committed `manifest.lock` files are the second witness
    every version is derived against: the line `_trunk_branch` names, else the branch `remote`'s
    HEAD points at.

    `--symref` answers both halves in one round-trip: the symbolic line names the default branch
    (never hard-code `main` — a fork, or a sibling node repo, may not use it) and the ordinary line
    carries the tip it currently points at. `oid` is None for a remote that has the symref but no
    commit behind it (a repo nothing has been pushed to): nothing is published there, so there is no
    baseline to derive against — which is a different answer from "could not ask". A NAMED line the
    remote does not carry is the same "nothing published there" answer.
    """
    line = _trunk_branch()
    if line:
        named = git(root, ["ls-remote", remote, f"refs/heads/{line}"], timeout=60)
        if named is None:
            return None
        oid = next((value.strip() for value, _, name in
                    (row.partition("\t") for row in named.splitlines())
                    if name.strip() == f"refs/heads/{line}" and value.strip()), None)
        return f"refs/heads/{line}", oid
    listed = git(root, ["ls-remote", "--symref", remote, "HEAD"], timeout=60)
    if listed is None:
        return None
    ref: str | None = None
    oid: str | None = None
    for line in listed.splitlines():
        value, _, name = line.partition("\t")
        if name.strip() != "HEAD":
            continue
        if value.startswith("ref: "):
            ref = value.removeprefix("ref: ").strip()
        elif value.strip():
            oid = value.strip()
    return (ref, oid) if ref else None


# The verified tip of the line each checkout derives against, recorded by `_trunk_commit` (keyed by
# the resolved root, like _CONFIG_CACHE) and read by `released_versions` for the #1426 exclusion.
_LINE_TIPS: dict[str, str] = {}


def _record_line_tip(root: Path, oid: str) -> None:
    _LINE_TIPS[str(Path(root).resolve())] = oid


def _have_commit(root: Path, oid: str) -> bool:
    """True when this checkout already holds `oid` (and its tree — `git show` needs both)."""
    return git(root, ["cat-file", "-e", f"{oid}^{{commit}}"]) is not None


def _trunk_commit(root: Path, remote: str, fetch: bool) -> tuple[str | None, list[str]]:
    """The trunk commit to derive against, or the reason this run cannot vouch for one.

    🚨 This is the witness the tag set structurally cannot be. A merge writes the new version into
    main's `manifest.lock` at once; the tag job publishes `<Module>/vX.Y.Z` minutes later. Inside
    that window the tag set is genuinely CURRENT with origin — #423's check is right to pass it —
    and yet the highest tag is one release behind what main has already taken. Reading main's
    committed lock is what closes it, because the lock is the fact and the tag is its lagging index.

    Same doctrine as the tag set: fetch the commit when we may, fail LOUDLY when we cannot get it.
    """
    trunk = _published_trunk(root, remote)
    if trunk is None:
        return None, [f"could not resolve which branch '{remote}' publishes "
                      f"(`git ls-remote --symref {remote} HEAD` failed or answered nothing). Its "
                      f"committed manifest.lock files are half the version baseline, so this "
                      f"cannot pass on a baseline it is unable to read. "
                      f"Fix: restore access to '{remote}' and re-run."]
    ref, oid = trunk
    branch = ref.removeprefix("refs/heads/")
    if oid is None and _trunk_branch():
        # 🚨 A NAMED line must exist to have locks or a settle pull request at all, so a remote that
        # does not carry it is a mistake (a typo'd MW_LOCK_TRUNK, a mis-derived line) — never the
        # "nothing published yet" answer below, which would derive with no trunk witness at all
        # (review of MeshWeaver#8404).
        return None, [f"the trunk line '{branch}' (named by {LOCK_TRUNK_ENV}, the pushed branch or the "
                      f"settle pull request's base) does not exist on '{remote}' — "
                      f"`git ls-remote {remote} {ref}` answered nothing. Its committed manifest.lock "
                      f"files are half the version baseline, so nothing is derived without them. "
                      f"Fix: name an existing line."]
    if oid is None:
        print(f"  trunk: nothing published on {remote} yet — no committed baseline to derive from")
        return None, []
    if not _have_commit(root, oid) and fetch:
        print(f"  trunk: {remote}/{branch} is at {oid[:8]}, missing from this checkout — fetching…")
        git(root, ["fetch", remote, ref], timeout=180)
    if not _have_commit(root, oid):
        return None, [f"'{remote}/{branch}' is at {oid[:8]}, which this checkout does not have"
                      f"{'' if fetch else ' (--no-fetch, so it was not fetched)'}. Its committed "
                      f"manifest.lock files are the half of the version baseline that exists BEFORE "
                      f"the tag job runs, so a number derived without them can silently repeat the "
                      f"one {branch} just took. Fix: git fetch {remote} {branch}"]
    head = git(root, ["rev-parse", "HEAD"])
    # A tree with uncommitted or untracked changes is NOT a committed trunk state, whatever
    # commit it sits on — see below. `git()` answers None when the command itself failed, and
    # an unreadable status must read as "not clean", never as clean.
    clean = git(root, ["status", "--porcelain", "-z", "--untracked-files=all"]) == ""
    if head and head != oid and clean \
            and git(root, ["merge-base", "--is-ancestor", head, oid]) is not None:
        # 🚨 #1426: this checkout IS a committed state of the trunk, older than the tip. That is
        # every intermediate commit of a merge-queue group — four PRs land as four pushes inside
        # one minute, and by the time the run for the first of them asks the remote, `HEAD` there
        # already names the fourth. Deriving against the tip then compares this tree with locks
        # that describe trees it never had: Essentials read "lock 1.1.1, content requires 1.1.3
        # (content moved since v1.1.2 committed on the trunk)" on two PRs that never touched
        # Essentials, and every gate downstream of Validate went red with them. A tree that is
        # itself a trunk commit has its baseline in its own committed locks — the fact the tip's
        # lock is a LATER edition of.
        #
        # Both halves of the condition are load-bearing. A PR merge ref or a branch with commits
        # of its own is never an ancestor of the tip. But a branch cut from an OLDER trunk commit
        # whose first edits are still uncommitted sits on an ancestor too — and deriving THAT
        # against itself would let the writer hand an already-published patch number to new
        # content (review of #1427). Such a tree is not a committed trunk state, so the fallback
        # requires a clean tree: an edit in progress keeps deriving against the tip, exactly as
        # before. The self-test holds both negative controls.
        print(f"  trunk: this checkout is a clean {remote}/{branch} @ {head[:8]}, behind the tip "
              f"{oid[:8]} — deriving against itself, not against locks committed after it")
        _record_line_tip(root, oid)
        return head, []
    print(f"  trunk: verified baseline {remote}/{branch} @ {oid[:8]}")
    _record_line_tip(root, oid)
    return oid, []


def derivation_inputs(root: Path, fetch: bool = True) -> tuple[str | None, list[str]]:
    """Verify BOTH witnesses a derived version rests on, and hand back the trunk to derive against.

    Returns `(trunk_commit_or_None, errors)`. A non-empty `errors` means NOTHING may be derived —
    neither written nor checked — because the evidence could not be vouched for.

    The one case that legitimately needs no remote is a repo that HAS no remote: nothing can have
    been published elsewhere, so the local tags are the complete set by construction and there is no
    trunk to compare against. A directory that is not a git checkout at all is an error, not that
    case — there is no history to derive anything from.
    """
    if git(root, ["rev-parse", "--git-dir"]) is None:
        return None, [f"{root} is not a git checkout — module versions are derived from git tags "
                      f"and the trunk's committed manifests, so there is no evidence here to "
                      f"derive them from."]

    remote = _remote_name(root)
    if remote is None:
        print("  tag set: no git remote configured — the local tags are the whole published set")
        return None, []

    errors = _tag_freshness_errors(root, remote, fetch)
    trunk, trunk_errors = _trunk_commit(root, remote, fetch)
    return trunk, errors + trunk_errors


def _tag_freshness_errors(root: Path, remote: str, fetch: bool) -> list[str]:
    """Prove the local tag set IS the published one, or refuse to derive a version from it.

    A derived version is read off the highest release in the series, so the tag database is this
    script's INPUT — not context, not a nicety. A checkout a few hours behind derives one release
    too low, writes that into manifest.lock, and `--check-versions` (reading the same stale tags)
    confirms it. Local green, CI red, and the local green was on absent evidence.

    So: ask the remote what it published, catch up when we can, fail LOUDLY when we cannot. There
    is deliberately NO "skip when offline" branch — that would be the skip-trapdoor AGENTS.md
    forbids, and an unverifiable tag set has to be a red gate.
    """
    published = _published_module_tags(root, remote)
    if published is None:
        return [f"could not reach '{remote}' to verify the tag set is current "
                f"(`git ls-remote --tags {remote}` failed). Versions are derived from PUBLISHED "
                f"tags, so this cannot pass on a tag set it is unable to vouch for. "
                f"Fix: restore access to '{remote}' and re-run."]

    drift = _tag_drift(_local_module_tags(root), published)
    if drift and fetch:
        print(f"  tag set: {len(drift)} published tag(s) missing from this checkout — "
              f"fetching from {remote}…")
        if git(root, ["fetch", "--tags", "--force", remote], timeout=180) is None:
            return [f"`git fetch --tags --force {remote}` failed while catching up on "
                    f"{len(drift)} published tag(s): {_sample(drift)}. Fix: fetch by hand."]
        drift = _tag_drift(_local_module_tags(root), published)

    if drift:
        return [f"this checkout's tag set is STALE — {len(drift)} tag(s) published on '{remote}' "
                f"are missing or differ locally: {_sample(drift)}. Module versions are derived "
                f"from the highest published tag, so every number computed here would be wrong "
                f"(this is exactly the passes-locally / fails-in-CI case). "
                f"Fix: git fetch --tags --force {remote}"]

    print(f"  tag set: verified current with {remote} "
          f"({len(published)} published module tag(s))")
    return []


def declared_series(plugin: Path) -> tuple[int, int]:
    """The module's AUTHORED major.minor from its index.json (`content.version`), default 1.0.

    Major/minor carry INTENT — a breaking change, a feature — so a human owns them. The patch is
    machine-owned (see release_version): nobody should have to remember to bump a number because a
    file changed. Tolerates a missing/short/garbage value rather than failing the whole run: a
    module that never declared a series is simply on 1.0.
    """
    try:
        content = json.loads((plugin / "index.json").read_text(encoding="utf-8")).get("content", {})
        parts = str(content.get("version", "1.0")).split(".")
        return int(parts[0]), int(parts[1]) if len(parts) > 1 else 0
    except (OSError, json.JSONDecodeError, ValueError, IndexError, AttributeError):
        return 1, 0


def released_versions(root: Path, module: str, major: int, minor: int,
                      as_of: str | None = None) -> list[tuple[int, str]]:
    """Every `<module>/vMAJOR.MINOR.PATCH` tag in this series, as (patch, tag), highest first.

    `as_of` leaves out the tags published for commits AFTER it on its own history. The tag job
    publishes a tag for every trunk commit it releases, so when the trunk commit derived against is
    older than the tip (#1426, see _trunk_commit) the tags published for the commits after it are
    not this tree's history and must not be its witness.

    🚨 It does NOT limit the set to tags reachable from `as_of`. The tag namespace — and the
    registry's `{package}@{version}` key — is SHARED by every delivery line of the repo, and a
    series can live on two lines at once (MeshWeaver.Plugins after the v3/v4 split: `main` cut
    `Hosting/v1.92.1`…`v1.92.10` after `main3` forked, and Manufacturing, Parties and SharePoint sit
    in the same series on both). A tag cut on another line is reachable from neither this tree nor
    its trunk, and reading "reachable only" would hand its number out a second time, for other
    content (MeshWeaver.Plugins#5638). So: every tag in the series, minus those reachable from the
    verified TIP of `as_of`'s own line (`_trunk_commit` records it) but not from `as_of` — the tags
    of that same line cut after it. "Descends from `as_of`" alone is not that set: another line
    forked at or after `as_of` descends from it too, and its tags would vanish exactly in the window
    right after a fork (review of MeshWeaver#8404). For the tip itself the set is empty, so the
    normal case reads every published tag; with no recorded tip (a direct caller) nothing is left
    out, which can only derive a HIGHER number, never re-issue one.
    """
    pattern = f"{module}/v{major}.{minor}.*"
    listed = git(root, ["tag", "--list", pattern])
    later: set[str] = set()
    tip = _LINE_TIPS.get(str(Path(root).resolve()))
    if as_of and tip:
        on_line = set((git(root, ["tag", "--list", pattern, "--merged", tip]) or "").split())
        own = set((git(root, ["tag", "--list", pattern, "--merged", as_of]) or "").split())
        later = on_line - own
    found: list[tuple[int, str]] = []
    for tag in (listed or "").splitlines():
        tag = tag.strip()
        if tag in later:
            continue
        try:
            found.append((int(tag.rsplit(".", 1)[1]), tag))
        except (ValueError, IndexError):
            continue                      # a hand-made tag that isn't ours — ignore, never crash
    return sorted(found, reverse=True)


def _lock_at(root: Path, rev: str, module: str) -> dict | None:
    """The `manifest.lock` `module` had at `rev`, or None when there is no readable one there."""
    recorded = git(root, ["show", f"{rev}:{module}/manifest.lock"])
    if recorded is None:
        return None                        # rev predates the manifest (or the module was renamed)
    try:
        lock = json.loads(recorded)
    except json.JSONDecodeError:
        return None
    return lock if isinstance(lock, dict) else None


ANNOTATED_CONTENT = re.compile(r"\(content ([0-9A-Za-z]+)\)\s*$", re.M)


def _tag_annotated_content(root: Path, tag: str) -> str | None:
    """The `(content <hash>)` a tag's ANNOTATION claims, or None when it carries none.

    tag-modules.py writes every tag it cuts as `<Module> <version> (content <hash>)`, labelled with
    the content it RELEASED — and reads its own claims annotation-first (`tagged_content_hash`).
    """
    out = git(root, ["for-each-ref", f"refs/tags/{tag}", "--format=%(objecttype)%00%(contents)"])
    kind, _, contents = (out or "").partition("\0")
    if kind.strip() != "tag":
        return None       # a LIGHTWEIGHT tag: %(contents) is the commit's message, not a claim
    claimed = ANNOTATED_CONTENT.search(contents)
    return claimed.group(1) if claimed else None


def tag_baseline(root: Path, module: str, major: int, minor: int,
                 as_of: str | None = None) -> tuple[int, str | None, str] | None:
    """`(patch, released moduleVersion, label)` of the highest PUBLISHED release in the series
    (reachable from `as_of` when given — see released_versions).

    🚨 THE ANNOTATION FIRST, the lock committed at the tagged commit only as the fallback. Under
    `lockOwner: main` a package is published (and tagged) from the FEATURE merge that moved it —
    its first claim of `committed + 1` (MeshWeaver.Plugins#5205) — and that commit's committed lock
    still names the PREVIOUS release's content; the settle PR records the released one afterwards.
    Reading the lock there called the tag's own content "moved" and derived `patch + 1` for the
    very tree the tag released, so `--check-versions` went red on every settle merge after a
    first-claim tag and the publication hand-over never ran (MeshWeaver.Plugins main, 2026-11-09:
    `AI/v1.51.5` annotated `content db7ff9…`, cut at 9560158 whose lock said 1.51.4 = 7364d8…).
    For a tag cut at a settled commit the two agree, so the order changes nothing there.
    """
    for patch, tag in released_versions(root, module, major, minor, as_of):
        annotated = _tag_annotated_content(root, tag)
        if annotated is not None:
            return patch, annotated, f"tag {tag}"
        lock = _lock_at(root, tag, module)
        if lock is not None:
            return patch, lock.get("moduleVersion"), f"tag {tag}"
    return None


def published_content_at(root: Path, module: str, major: int, minor: int, patch: int,
                         as_of: str | None = None) -> str | None:
    """The content the published tag `<module>/vMAJOR.MINOR.PATCH` released (annotation first, the
    lock at the tagged commit as the fallback — tag_baseline's reading), or None when no such tag is
    published (as `as_of` reads the series)."""
    for tagged, tag in released_versions(root, module, major, minor, as_of):
        if tagged != patch:
            continue
        annotated = _tag_annotated_content(root, tag)
        if annotated is not None:
            return annotated
        lock = _lock_at(root, tag, module)
        return lock.get("moduleVersion") if lock is not None else None
    return None


def trunk_baseline(root: Path, trunk: str, module: str, major: int, minor: int) \
        -> tuple[int, str | None, str] | None:
    """`(patch, recorded moduleVersion, label)` of the release the TRUNK's committed lock claims.

    🚨 This is the witness that exists at MERGE time. Between a merge and its tag job finishing,
    main's lock already says 1.0.30 while the highest published tag is still v1.0.29 — so a branch
    deriving from tags alone computes 1.0.30 a second time, for a different tree, and
    `--check-versions` agrees because it derives the same number it is checking (#434).

    A record from a DIFFERENT major.minor is discarded rather than compared: patch numbers only
    order within a series, so 1.0.30 says nothing about where 1.1 starts.
    """
    lock = _lock_at(root, trunk, module)
    if lock is None:
        return None                        # the module does not exist on the trunk yet
    version = str(lock.get("version", ""))
    if not VERSION_RE.fullmatch(version):
        return None
    trunk_major, trunk_minor, patch = (int(p) for p in version.split("."))
    if (trunk_major, trunk_minor) != (major, minor):
        return None
    return patch, lock.get("moduleVersion"), f"v{version} committed on the trunk"


def derive_release(root: Path, plugin: Path, content_hash: str,
                   trunk: str | None = None,
                   files: dict[str, str] | None = None) -> tuple[str, str]:
    """`(version, the evidence it rests on)` for THIS tree — `_derive_from_witnesses`, then the
    number a pending FIRST CLAIM has already taken is passed over.

    🚨 THE SETTLE RUNS BEFORE THE TIP'S OWN FIRST CLAIM IS TAGGED. Under `lockOwner: main` a
    feature merge that moved a package publishes it from its own run as `committed + 1` for the
    TIP's content (MeshWeaver.Plugins#5205) — but `tag-modules` needs `settle-locks`, so the settle
    of that same tip is always derived while that tag does not exist yet. When the settle then
    changes the package's content itself (a floor witness riding the settle, policy
    `floor-stamp-rides-the-settle`), both witnesses still say `committed`, the derivation hands
    `committed + 1` to the SETTLED content, and minutes later the first claim tags that number
    for the tip's content. The settle merges, and `--check-versions` on main is red until the next
    settle bumps past the tag (MeshWeaver.Plugins#1785: Hosting 4.5.53 on 11-28, Hosting 4.5.56 and
    Process 4.6.0 on 11-29, Mail 4.2.4 on 12-01 — each a witness-only `mesh-floor.lock` change on
    top of a first-claimed tree). So the number the trunk tip owes its own content is TAKEN for
    any other content, tag or no tag yet.

    `files` (this tree's hashed files, as `hash_files` returns them) is what lets the trunk's
    content be computed; without it — or in a repo whose locks are branch-owned — nothing is
    reserved and the result is `_derive_from_witnesses` unchanged.
    """
    version, basis = _derive_from_witnesses(root, plugin, content_hash, trunk)
    owed = _first_claim_owed(root, plugin, trunk, files) if files is not None and trunk else None
    if owed is not None and owed[0] == version and owed[1] != content_hash:
        major, minor, patch = (int(p) for p in version.split("."))
        return (f"{major}.{minor}.{patch + 1}",
                f"{basis}; v{version} is the first claim main@{trunk[:10]} owes its own content "
                f"{owed[1]}")
    return version, basis


def _first_claim_owed(root: Path, plugin: Path, trunk: str,
                      files: dict[str, str]) -> tuple[str, str] | None:
    """`(version, content hash)` the trunk commit's own run first-claims for `plugin`, or None.

    A trunk commit owes a first claim exactly when its tree moved past its own committed lock
    (`materialized_version` then names `committed + 1` for that tree). The trunk's content is
    THIS tree's `files` with every path that differs from `trunk` read back from `trunk` — so a
    clean checkout of the trunk costs one `git diff` and no blob reads.
    """
    try:
        if lock_owner(root) != LOCK_OWNER_MAIN:
            return None
    except SystemExit:
        return None
    lock = _lock_at(root, trunk, plugin.name)
    if lock is None or not VERSION_RE.fullmatch(str(lock.get("version", ""))):
        return None
    trunk_files = _files_at(root, plugin, trunk, files)
    if trunk_files is None:
        return None
    trunk_hash = module_version(trunk_files)
    if trunk_hash == lock.get("moduleVersion"):
        return None                       # the trunk is settled for this package: nothing is owed
    return materialized_version(plugin, trunk_hash, lock), trunk_hash


def _files_at(root: Path, plugin: Path, rev: str, files: dict[str, str]) -> dict[str, str] | None:
    """`files` as `rev` has them: every hashed path that differs between `rev` and the working tree
    (tracked changes and untracked files alike) is re-read from `rev`, or dropped when `rev` lacks
    it. None when git cannot answer — never a guess."""
    diff = git(root, ["diff", "-z", "--no-renames", "--name-only", rev, "--"], preserve_output=True)
    untracked = git(root, ["ls-files", "-z", "--others", "--exclude-standard"], preserve_output=True)
    if diff is None or untracked is None:
        return None
    prefixes = [f"{plugin.name}/"] + [f"{d.relative_to(root).as_posix()}/"
                                      for d in _module_source_dirs(plugin, root)]
    out = dict(files)
    for path in {p for p in (diff + untracked).split("\0") if p}:
        if Path(path).name in EXCLUDE_FILES:
            continue
        if path not in out and not any(path.startswith(prefix) for prefix in prefixes):
            continue
        # ABSENT is decided by `ls-tree` answering an empty listing — never by a failed read: a bad
        # rev, a corrupt object or a timeout must not pass for "added by the working tree", which
        # would hash a wrong trunk tree and re-open the very collision this exists to prevent.
        listed = git(root, ["ls-tree", "-z", "--name-only", rev, "--", path], preserve_output=True)
        if listed is None:
            return None
        if not listed.strip("\0"):
            out.pop(path, None)               # absent at `rev`: added by the working tree
            continue
        try:
            blob = subprocess.run(["git", "cat-file", "blob", f"{rev}:{path}"], cwd=root,
                                  capture_output=True, timeout=30)   # bytes: git() decodes text
        except (OSError, subprocess.SubprocessError):
            return None
        if blob.returncode != 0:
            return None                       # listed at `rev` but unreadable: no evidence
        out[path] = hashlib.sha256(blob.stdout).hexdigest()
    return out


def _derive_from_witnesses(root: Path, plugin: Path, content_hash: str,
                           trunk: str | None = None) -> tuple[str, str]:
    """`(version, the evidence it rests on)` for THIS tree: `major.minor.patch` + a one-line basis.

    Major/minor are authored (declared_series). The PATCH is derived — it counts content changes,
    not builds: compare this tree's content hash against the one recorded in the highest RELEASE
    for the series, and bump only when they differ. That is what makes a pin stable. A version that
    moved on every CI run would leave every dependent's caret pin permanently stale, and a version
    a human had to remember to bump would silently ship two different trees under one number.

    "The highest release" is the highest of the two witnesses — the published tag and the trunk's
    committed lock (see trunk_baseline for why one of them alone is a hole). When only the trunk
    sits on the highest patch (its tag job has not published yet), this tree is already released
    if the trunk recorded its hash.

    🚨 When a PUBLISHED tag sits on the highest patch, the TAG alone decides what that number
    means. A tag is immutable and dependents already resolve it. A trunk lock that claims the same
    number for a different hash is the defect itself: two merges, each validated against a main
    that did not yet hold the other, took the same number. "Either witness recorded this hash"
    let that trunk lock vouch for itself — on main the trunk witness IS the tree being checked — so
    `--check-versions` passed while tag-modules refused the cut ("v1.3.6 already released with
    content 575e…, but the tree is 8dee…", MeshWeaver.Education main, 2026-10-06). A disagreement
    therefore always bumps past the tag; it never re-issues a published number under new content.

    No release in the series from either witness ⇒ `.0`, so a newly declared series starts clean.
    `trunk=None` (a repo with no remote) falls back to tags alone — the pre-#434 behaviour, which is
    correct there because nothing can have been merged elsewhere.
    """
    major, minor = declared_series(plugin)
    published = tag_baseline(root, plugin.name, major, minor, as_of=trunk)
    on_trunk = trunk_baseline(root, trunk, plugin.name, major, minor) if trunk else None
    witnesses = [w for w in (published, on_trunk) if w is not None]
    if not witnesses:
        return f"{major}.{minor}.0", f"nothing released yet in the {major}.{minor} series"
    # 🚦 UNCHANGED ON ITS OWN LINE, while ANOTHER line tagged past it (policy
    # `major-lines-run-separately`). When the trunk's committed lock claims a number for THIS content
    # and the tag of that number released THIS content too, both witnesses agree the tree is released
    # as that number — however high another line has since tagged the series. On one line this
    # cannot arise (a higher tag there moves the trunk's lock with it); across lines it is the
    # ordinary state of a package the forked line never touched. Measured on MeshWeaver.Plugins
    # `main3` @ 3eb032ec (#5638): Providers' lock and `Providers/v1.3.5` both record 5600576d…, while
    # `main` tagged v1.3.6 and v1.3.7 for other content — deriving "one past the top" handed the
    # same tree a second number, v1.3.8 (review of MeshWeaver#8405).
    if on_trunk is not None and on_trunk[1] == content_hash \
            and (published is None or published[1] != content_hash) \
            and published_content_at(root, plugin.name, major, minor, on_trunk[0], trunk) == content_hash:
        return (f"{major}.{minor}.{on_trunk[0]}",
                f"unchanged since {on_trunk[2]}, published with this content")

    patch = max(p for p, _, _ in witnesses)
    highest = [w for w in witnesses if w[0] == patch]
    basis = " and ".join(label for _, _, label in highest)
    if published is not None and published[0] == patch:
        # The published tag decides — see the docstring. The trunk can only agree or be wrong.
        if published[1] == content_hash:
            return f"{major}.{minor}.{patch}", f"unchanged since {basis}"
        return f"{major}.{minor}.{patch + 1}", f"content moved since {basis}"
    if any(recorded == content_hash for _, recorded, _ in highest):
        return f"{major}.{minor}.{patch}", f"unchanged since {basis}"
    return f"{major}.{minor}.{patch + 1}", f"content moved since {basis}"


def release_version(root: Path, plugin: Path, content_hash: str, trunk: str | None = None,
                    files: dict[str, str] | None = None) -> str:
    """The module's SemVer for THIS tree — see derive_release for how it is arrived at."""
    return derive_release(root, plugin, content_hash, trunk, files)[0]


def git_head(root: Path) -> str | None:
    try:
        out = subprocess.run(["git", "rev-parse", "HEAD"], cwd=root, capture_output=True,
                             text=True, timeout=30)
        return out.stdout.strip() if out.returncode == 0 and out.stdout.strip() else None
    except OSError:
        return None


def serialize(manifest: dict) -> str:
    return json.dumps(manifest, indent=2, sort_keys=True) + "\n"


def read_existing(lock: Path) -> dict | None:
    try:
        existing = json.loads(lock.read_text(encoding="utf-8"))
        return existing if isinstance(existing, dict) else None
    except (OSError, json.JSONDecodeError):
        return None


def lock_owner(root: Path) -> str:
    """`branch` or `main` — who writes this repo's committed locks (see LOCK_OWNERS)."""
    return config(root)["lockOwner"]


def _current(existing: dict | None, plugin: Path, files: dict[str, str], version: str) -> bool:
    """True when `existing` describes this tree exactly (files, content hash, identity, a version)."""
    return existing is not None and existing.get("files") == files \
        and existing.get("moduleVersion") == version \
        and existing.get("module") == plugin.name and existing.get("schema") == SCHEMA \
        and VERSION_RE.fullmatch(str(existing.get("version", ""))) is not None


def materialized_version(plugin: Path, content_hash: str, existing: dict | None) -> str:
    """The version this tree's bundles are named with, derived from the COMMITTED lock alone.

    Under `lockOwner: main` the committed lock in any checkout is the last SETTLED claim the tree
    descends from — a pull request never writes one — so it is the trunk witness `derive_release`
    reads, already on disk: same patch when the content hash still matches it, +1 when it moved,
    `.0` for a new series or a new module.

    Lock-only, tag-free and network-free on purpose. Every job of one run materializes
    independently, and each must arrive at the SAME bytes — and most of them check out with no
    tags at all (`fetch-depth: 1`), so a derivation that read tags would name one bundle two ways
    inside one run. The tags are the SETTLE's witness: `--settle` derives the authoritative number
    with the verified remote and asserts it equals this, with exactly one exception — a published
    tag sitting on this number for other content, which the settle moves one past
    (`settled_past_published`; MeshWeaver.Plugins#5424). Until that settle merges, a bundle named
    here with such a number is one the publication decision withholds: the number is taken.
    """
    major, minor = declared_series(plugin)
    committed = str((existing or {}).get("version", ""))
    if not VERSION_RE.fullmatch(committed):
        return f"{major}.{minor}.0"
    c_major, c_minor, c_patch = (int(p) for p in committed.split("."))
    if (c_major, c_minor) != (major, minor):
        return f"{major}.{minor}.0"
    if existing.get("moduleVersion") == content_hash:
        return committed
    return f"{major}.{minor}.{c_patch + 1}"


def materialize(root: Path) -> int:
    """Write every lock this tree implies, WITHOUT a network call and WITHOUT committing anything.

    The step every CI job that READS a lock runs first when the repo's locks are main-owned: a pull
    request carries no lock changes, and main's merge commit carries the locks of the commit before
    it until the settle job lands, so the committed lock is not this tree's. An up-to-date lock is
    left byte-untouched, so on a settled tree this is a no-op.

    A branch-owned repo commits current locks and has them verified by `--check`, so there is
    nothing to materialize there — the call says so and writes nothing.
    """
    if lock_owner(root) != LOCK_OWNER_MAIN:
        print("  = locks are branch-owned here (lockOwner: branch) — every commit carries its own; "
              "nothing to materialize")
        return 0
    commit = git_head(root)
    written = 0
    modules = packages(root)
    for plugin in modules:
        lock = plugin / "manifest.lock"
        files = hash_files(plugin, root)
        content_hash = module_version(files)
        existing = read_existing(lock)
        version = materialized_version(plugin, content_hash, existing)
        if _current(existing, plugin, files, content_hash) and existing.get("version") == version:
            continue
        lock.write_text(serialize({
            "schema": SCHEMA,
            "module": plugin.name,
            "moduleVersion": content_hash,
            "version": version,
            "sourceCommit": commit,
            "files": files,
        }), encoding="utf-8", newline="\n")
        was = f"v{existing.get('version')}" if existing else "no lock"
        print(f"  ✎ {plugin.name}: v{version}, moduleVersion {content_hash}  (committed: {was})")
        written += 1
    print(f"✓ materialized {written} of {len(modules)} lock(s) for this tree — main-owned locks: "
          f"these are NOT to be committed on this PR (main's settle job proposes them after the merge)")
    return 0


def _lock_base(root: Path) -> tuple[str | None, str | None]:
    """`(base commit, None)` a pull request's lock diff is measured against, `(None, None)` when
    this run is not a pull request's, or `(None, reason)` when it is and the base cannot be read.

    `MW_LOCK_BASE` names it explicitly (a commit or ref). Otherwise GitHub's own environment says
    whether this is a pull request: `actions/checkout` puts the PR's MERGE ref at HEAD, whose first
    parent IS the base the pull request is being merged into — exactly the tree a lock diff must be
    empty against. A pull-request run whose base cannot be read is an ERROR, never "no base": the
    check it feeds would otherwise pass having compared nothing.
    """
    explicit = os.environ.get("MW_LOCK_BASE", "").strip()
    if explicit:
        # The MERGE BASE with it, so a branch that is merely behind `origin/main` is not charged
        # with the locks main settled since it was cut (`MW_LOCK_BASE=origin/main` locally).
        base = git(root, ["merge-base", explicit, "HEAD"])
        return (base, None) if base else (None, f"MW_LOCK_BASE={explicit} has no merge base with HEAD here")
    if os.environ.get("GITHUB_EVENT_NAME") not in ("pull_request", "pull_request_target"):
        return None, None
    parents = (git(root, ["rev-list", "--parents", "-n", "1", "HEAD"]) or "").split()
    if len(parents) >= 3:
        return parents[1], None                    # the merge ref: HEAD^1 is the base
    base_ref = os.environ.get("GITHUB_BASE_REF", "").strip()
    remote = _remote_name(root)
    if base_ref and remote:
        base = git(root, ["merge-base", "HEAD", f"{remote}/{base_ref}"])
        if base:
            return base, None
    return None, (f"this is a {os.environ.get('GITHUB_EVENT_NAME')} run, but its base cannot be read: "
                  f"HEAD is not a merge ref and `git merge-base HEAD {remote}/{base_ref or '<base>'}` "
                  f"answered nothing. Fetch the base branch (or set MW_LOCK_BASE) and re-run.")


def is_manifest_lock_settlement_pr() -> bool:
    """True only for the dedicated, same-repository App PR used to settle main-owned locks.

    The author and branch are both load-bearing. A normal PR — including one that happens to use
    the reserved branch name — still cannot commit generated locks. This is a very narrow alternate
    check for the CI-created lock PR, not a general opt-out from the main-owned rule. The branch
    must be THE settle branch of the pull request's base (`settlement_branch`): the default
    branch's own, or `ci/settle-manifest-locks-<line>` into that line — never one line's settle
    into another line.
    """
    if os.environ.get("GITHUB_EVENT_NAME") != "pull_request":
        return False
    event_path = os.environ.get("GITHUB_EVENT_PATH", "").strip()
    if not event_path:
        return False
    try:
        event = json.loads(Path(event_path).read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return False
    pr = event.get("pull_request") if isinstance(event, dict) else None
    if not isinstance(pr, dict):
        return False
    head, base = pr.get("head"), pr.get("base")
    repository = event.get("repository")
    head_repo = head.get("repo") if isinstance(head, dict) else None
    base_repo = base.get("repo") if isinstance(base, dict) else None
    repository_name = os.environ.get("GITHUB_REPOSITORY", "").casefold()
    return bool(
        repository_name
        and isinstance(repository, dict)
        and isinstance(head, dict)
        and isinstance(base, dict)
        and isinstance(head_repo, dict)
        and isinstance(base_repo, dict)
        and str(repository.get("full_name", "")).casefold() == repository_name
        and str(head_repo.get("full_name", "")).casefold() == repository_name
        and str(base_repo.get("full_name", "")).casefold() == repository_name
        and settlement_branch(str(base.get("ref") or ""), repository.get("default_branch")) is not None
        and head.get("ref") == settlement_branch(str(base.get("ref") or ""), repository.get("default_branch"))
        and isinstance(pr.get("user"), dict)
        and pr["user"].get("login") == SETTLEMENT_PR_AUTHOR
    )


def _sans_floor(text: str | None) -> object:
    """An index.json with `content.minMeshVersion` removed, or None when it is absent or not JSON."""
    if text is None:
        return None
    try:
        node = json.loads(text)
    except json.JSONDecodeError:
        return None
    if not isinstance(node, dict):
        return None
    content = node.get("content")
    if isinstance(content, dict):
        node = {**node, "content": {k: v for k, v in content.items() if k != FLOOR_FIELD}}
    return node


def floor_only_change(root: Path, base: str, path: str) -> bool:
    """True when `path` (an index.json) exists at both `base` and HEAD and differs ONLY in
    `content.minMeshVersion` — the one value a floor stamp writes. An added or deleted index.json,
    an unreadable one, or any other change is not a stamp."""
    before = _sans_floor(git(root, ["show", f"{base}:{path}"], preserve_output=True))
    after = _sans_floor(git(root, ["show", f"HEAD:{path}"], preserve_output=True))
    # TYPE-PRESERVING comparison: Python's `==` says `False == 0` and `1 == 1.0`, inside nested
    # dicts and lists too, so a stamp beside a `false`→`0` edit would read as floor-only. Canonical
    # JSON text keeps every type distinct.
    return (before is not None and after is not None
            and json.dumps(before, sort_keys=True) == json.dumps(after, sort_keys=True))


def _removed_package_generated(root: Path, base: str, path: str) -> bool:
    """True when `path` is a top-level `<Folder>/<generated file>` that exists at `base`, is GONE at
    HEAD, and whose folder has no package root at HEAD — the leftover of a removed package
    (MeshWeaver#9075). Anything else (a modification, an addition, a deletion while the package
    still exists, a nested path) is False."""
    folder, _, name = path.partition("/")
    if not folder or name not in GENERATED_FILES or (root / folder / PACKAGE_ROOT).is_file():
        return False
    if (root / path).exists():
        return False
    return git(root, ["cat-file", "-e", f"{base}:{path}"]) is not None


def check_generated_lock_settlement(root: Path, base: str, regenerate=None) -> list[str]:
    """Verify the CI-owned lock PR changes only generated paths, and that its locks are byte-for-byte
    what regenerating them at the CURRENT main tip merged with the PR produces (policy
    `lock-settlement-content-equal`). `regenerate(tree) -> exit code` defaults to `--settle`; the
    self-test injects a failing one."""
    # `--no-renames`: with rename detection a move (`Mod/README.md` → `Mod/mesh-floor.lock`) lists
    # only its allowed DESTINATION and hides the deleted source; both ends must be checked.
    changed = git(root, ["diff", "-z", "--no-renames", "--name-only", base, "HEAD"])
    if changed is None:
        return [f"cannot read the settlement PR diff against {base[:12]} — refusing to accept it"]
    paths = sorted(p for p in changed.split("\0") if p)
    plugins = packages(root)
    expected = {f"{plugin.name}/manifest.lock" for plugin in plugins}
    witnesses = {f"{plugin.name}/{FLOOR_WITNESS}" for plugin in plugins}
    indexes = {f"{plugin.name}/index.json" for plugin in plugins}
    # The settle DELETES a removed package's generated files (MeshWeaver#9075); such a deletion is
    # generated output too. Only a DELETION, only of a generated file, and only where the PR's tree
    # has no package root — whether it is the RIGHT deletion is the content-equal comparison's call.
    removals = {path for path in paths if _removed_package_generated(root, base, path)}
    unexpected = [path for path in paths
                  if path not in expected and path not in witnesses and path not in removals
                  and not (path in indexes and floor_only_change(root, base, path))]
    if not any(path in expected or path in removals for path in paths) or unexpected:
        details = ", ".join(unexpected[:12]) if unexpected else "the PR changes no manifest.lock files"
        return [f"the generated settlement PR must change only existing package manifest.lock files "
                f"(plus, for a floor stamp riding the settle, a package's {FLOOR_WITNESS} and its "
                f"index.json content.{FLOOR_FIELD} alone); found {details}"]

    # 🚨 CONTENT-EQUAL, NOT EXACT-TIP (policy `lock-settlement-content-equal`). This used to accept
    # the settlement only when its base WAS the current main tip. Main merges every few minutes, so a
    # settlement refreshed onto the tip was stale again before its own validate job ran (measured on
    # MeshWeaver.Plugins#4685: refreshed onto main at 19:52Z, main moved 15 s later) and could never
    # go green. A lock is a function of the tree, so the question is whether the bytes the PR carries
    # are what the CURRENT tip, merged with the PR, regenerates — not whether nothing merged since.
    trunk, errors = derivation_inputs(root, fetch=True)
    if errors:
        return [f"NOT MEASURED — cannot verify the settlement PR's baseline, so it is not accepted: {error}"
                for error in errors]
    if trunk is None:
        return ["NOT MEASURED — there is no verified main tip to regenerate the locks against, so the "
                "settlement PR is not accepted"]
    head = git(root, ["rev-parse", "HEAD"])
    if not head:
        return ["NOT MEASURED — cannot read the settlement PR's head commit, so it is not accepted"]
    return _regenerated_at_tip(root, trunk, head, regenerate or (lambda tree: settle(tree, fetch=True)))


def _flatten_lock(value: object, prefix: str = "") -> dict[str, str]:
    """A lock as `dotted.key → canonical JSON text`, so a differing entry can be NAMED (type-preserving:
    `false` and `0` stay distinct, as in `floor_only_change`)."""
    if isinstance(value, dict) and value:
        out: dict[str, str] = {}
        for key, item in value.items():
            out.update(_flatten_lock(item, f"{prefix}.{key}" if prefix else str(key)))
        return out
    return {prefix or "(root)": json.dumps(value, sort_keys=True)}


def _lock_entry_diff(carried: bytes | None, generated: bytes | None, limit: int = 6) -> str:
    """Which entries of one lock differ between what the PR carries and what regeneration wrote."""
    if carried is None:
        return "the PR carries no such lock; regeneration writes one"
    if generated is None:
        return "the PR carries this lock; regeneration writes none"
    try:
        before = _flatten_lock(json.loads(carried.decode("utf-8")))
        after = _flatten_lock(json.loads(generated.decode("utf-8")))
    except (UnicodeDecodeError, json.JSONDecodeError):
        return "the bytes differ and one side is not JSON"
    missing = "(absent)"
    keys = [k for k in sorted(set(before) | set(after)) if before.get(k) != after.get(k)]
    if not keys:
        return "same entries, different bytes (formatting)"

    def short(text: str) -> str:
        return text if len(text) <= 40 else text[:37] + "…"
    shown = [f"{k}: PR {short(before.get(k, missing))} ≠ regenerated {short(after.get(k, missing))}"
             for k in keys[:limit]]
    return "; ".join(shown) + (f"; … {len(keys) - limit} more" if len(keys) > limit else "")


def _regenerated_at_tip(root: Path, trunk: str, head: str, regenerate) -> list[str]:
    """Merge `head` onto `trunk` in a throwaway worktree, regenerate the locks there, and compare.

    Every failure to MEASURE is a refusal that says "NOT MEASURED" — a validator that cannot
    regenerate has no evidence, and no evidence is never a pass. The caller's checkout is never
    written: everything happens in the scratch worktree, which is removed afterwards.
    """
    import shutil
    import tempfile
    at = f"main@{trunk[:12]}"
    scratch = Path(tempfile.mkdtemp(prefix="settlement-verify-"))
    tree = scratch / "tree"
    added = False
    try:
        if git(root, ["worktree", "add", "--detach", "-q", str(tree), trunk], timeout=180) is None:
            return [f"NOT MEASURED against {at} — could not check out the current main tip to regenerate "
                    f"the locks on, so the settlement PR is not accepted"]
        added = True
        if git(tree, ["-c", "user.name=gen-manifests", "-c", "user.email=gen-manifests@invalid",
                      "merge", "--no-ff", "--no-edit", "-q", head], timeout=180) is None:
            conflicted = [p for p in (git(tree, ["diff", "-z", "--name-only", "--diff-filter=U"],
                                          preserve_output=True) or "").split("\0") if p.strip()]
            return [f"the settlement PR does not merge cleanly onto {at}"
                    + (f" (conflicts: {', '.join(conflicted[:12])})" if conflicted else "")
                    + " — the next main run must refresh the generated lock branch"]
        locks = {f"{plugin.name}/manifest.lock" for plugin in packages(tree)}
        locks |= set(orphaned_generated(tree))
        carried = {rel: (tree / rel).read_bytes() if (tree / rel).is_file() else None for rel in locks}
        try:
            rc = regenerate(tree)
        except (Exception, SystemExit) as error:   # a crash is "could not measure", never a pass
            return [f"NOT MEASURED against {at} — regenerating the locks of main merged with this PR "
                    f"crashed ({type(error).__name__}: {error}), so the settlement PR is not accepted"]
        if rc != 0:
            return [f"NOT MEASURED against {at} — regenerating the locks of main merged with this PR "
                    f"failed (gen-manifests.py --settle exited {rc}), so the settlement PR is not accepted"]
        locks |= {f"{plugin.name}/manifest.lock" for plugin in packages(tree)}
        status = git(tree, ["status", "--porcelain", "-z", "--untracked-files=all", "--", "*/manifest.lock"],
                     preserve_output=True)
        if status is None:
            return [f"NOT MEASURED against {at} — cannot read the regenerated locks back"]
        locks |= {entry[3:] for entry in status.split("\0") if len(entry) > 3}
        differing = []
        for rel in sorted(locks):
            generated = (tree / rel).read_bytes() if (tree / rel).is_file() else None
            if generated != carried.get(rel):
                differing.append(f"{rel} ({_lock_entry_diff(carried.get(rel), generated)})")
        if differing:
            return [f"the PR's manifest.lock files differ from the locks generated for {at} merged with "
                    f"this PR ({len(differing)} file(s)): " + " | ".join(differing[:12])
                    + (" …" if len(differing) > 12 else "")]
        print(f"  ✓ content-equal: regenerating every lock at {at} (full: {trunk}) merged with this PR "
              f"reproduces the {len(locks)} lock(s) it carries byte-for-byte")
        return []
    finally:
        if added:
            git(root, ["worktree", "remove", "--force", str(tree)], timeout=120)
        shutil.rmtree(scratch, ignore_errors=True)
        git(root, ["worktree", "prune"])


def check_untouched(root: Path, base: str) -> list[str]:
    """Under `lockOwner: main`, a pull request's diff must change no package's `manifest.lock`."""
    if is_manifest_lock_settlement_pr():
        return check_generated_lock_settlement(root, base)
    generated = {f"{d.name}/manifest.lock" for d in packages(root)}
    out = git(root, ["diff", "-z", "--name-only", base, "HEAD", "--", "*/manifest.lock"])
    if out is None:
        return [f"cannot diff the locks against the base {base[:9]} — refusing to report them untouched"]
    # A package's lock is refused whatever the diff does to it. A top-level lock whose package ROOT
    # this tree no longer has is refused too — UNLESS the diff deletes it: a pull request removing a
    # package takes its lock with it (MeshWeaver#9075). Refusing that left the lock as a ghost
    # nothing could ever remove; main's settle deletes a leftover lock either way, so allowing the
    # deletion here cannot put a lock and its package out of step.
    candidates = {d.name for d in plugin_dirs(root)}
    touched = sorted(p for p in out.split("\0")
                     if p in generated
                     or (p.strip().count("/") == 1
                         and (p.strip().split("/")[0] in candidates
                              or not (root / p.strip().split("/")[0]).is_dir())
                         and not _removed_package_generated(root, base, p.strip())))
    if not touched:
        return []
    return [f"this pull request changes {len(touched)} manifest.lock file(s), and this repo's locks "
            f"are MAIN-owned (lockOwner: main) — main's settle job proposes them after the merge, and a "
            f"lock committed here is exactly what turns every other open pull request DIRTY: "
            + ", ".join(touched[:12]) + (" …" if len(touched) > 12 else ""),
            f"fix: git checkout {base[:12]} -- {' '.join(touched[:12])}"
            + ("" if len(touched) <= 12 else " …")
            + "   (delete a lock that path does not have there), commit, push"]


def check_main_owned(root: Path) -> list[str]:
    """`--check` for a main-owned repo: every committed lock is WELL-FORMED, and the tree's locks
    MATERIALIZE consistently. Staleness against the tree is the expected state of an unsettled
    tree, not an error — main's settle job is what makes it current, and its postcondition
    (`--settle` runs `--check-versions` with nothing unsettled allowed) is where current is required.
    """
    errors: list[str] = []
    for plugin in packages(root):
        existing = read_existing(plugin / "manifest.lock")
        if (plugin / "manifest.lock").exists() and existing is None:
            errors.append(f"{plugin.name}: manifest.lock exists but is unreadable")
            continue
        if existing is not None:
            files = existing.get("files")
            if existing.get("module") != plugin.name or existing.get("schema") != SCHEMA \
                    or not isinstance(files, dict) \
                    or existing.get("moduleVersion") != module_version(files) \
                    or not VERSION_RE.fullmatch(str(existing.get("version", ""))):
                errors.append(f"{plugin.name}: the committed manifest.lock is not self-consistent "
                              f"(module/schema/version shape, or a moduleVersion that is not the hash "
                              f"of its own files) — a hand edit, or a merge that mixed two locks")
                continue
        content_hash = module_version(hash_files(plugin, root))
        version = materialized_version(plugin, content_hash, existing)
        if existing is not None and _is_behind(version, str(existing.get("version"))):
            errors.append(f"{plugin.name}: this tree would materialize v{version}, BELOW the committed "
                          f"v{existing.get('version')} — a version never moves backwards")
    return errors


def check_manifests(root: Path) -> list[str]:
    """Recompute every plugin's manifest and report missing/stale ones. Never writes."""
    if lock_owner(root) == LOCK_OWNER_MAIN:
        errors = check_main_owned(root)
        if errors:
            errors.append("fix: see each line above — main-owned locks are never regenerated by hand")
        return errors
    errors: list[str] = []
    for plugin in packages(root):
        lock = plugin / "manifest.lock"
        files = hash_files(plugin, root)
        version = module_version(files)
        existing = read_existing(lock)
        if existing is None:
            errors.append(f"{plugin.name}: manifest.lock missing or unreadable")
        elif existing.get("files") != files or existing.get("moduleVersion") != version \
                or existing.get("module") != plugin.name or existing.get("schema") != SCHEMA:
            errors.append(f"{plugin.name}: manifest.lock is stale "
                          f"(expected moduleVersion {version})")
        # `version` is checked for PRESENCE and SHAPE only, never recomputed here. Its value depends
        # on which tags the checkout has, and a shallow/tagless clone would otherwise report every
        # manifest stale. The tagging job on main is the authority on the number itself.
        elif not VERSION_RE.fullmatch(str(existing.get("version", ""))):
            errors.append(f"{plugin.name}: manifest.lock has no valid `version` "
                          f"(got {existing.get('version')!r}, expected MAJOR.MINOR.PATCH)")
    if errors:
        errors.append("fix: python3 scripts/gen-manifests.py")
    return errors


def check_versions(root: Path, trunk: str | None = None) -> list[str]:
    """RECOMPUTE every module's version and compare it to what is committed.

    `--check` deliberately validates `version` for shape only, because its correct VALUE depends on
    which tags the checkout has and a tagless clone would report every manifest stale. That leaves a
    hole: a content change committed with a hand-edited or simply un-regenerated version passes the
    gate, and the tag job then publishes a number that does not describe the tree. This closes it —
    the review gate proves the bump was actually done, rather than trusting that someone ran the
    generator.

    🚨 The evidence this reads is verified BEFORE this runs (derivation_inputs), and that is not
    belt-and-braces. The comparison below was once assumed to be self-guarding: with NO tags every
    module computes `major.minor.0`, so a released repo mismatches and fails. That reasoning only
    covers the all-or-nothing case. PARTIAL staleness — the ordinary one, a tag published while you
    were working — is invisible to it: the local set still has a highest tag, the derived number is
    simply one release behind the truth, and a manifest generated moments earlier against those same
    stale tags matches it exactly. Both sides wrong, agreeing, green. CI (fetch-depth: 0) then
    computes the real number and fails. Verifying the input is the only thing that closes it.

    🚨 …and the TRUNK is the second input, for the same reason (#434). A tag set can be perfectly
    current with origin while a merge that has already claimed the next number sits untagged, its
    tag job still running. Deriving against the trunk's committed lock as well is what makes this
    comparison see that number; without it the check derives the very number it is checking.
    """
    errors: list[str] = []
    main_owned = lock_owner(root) == LOCK_OWNER_MAIN
    unsettled: list[str] = []
    for plugin in packages(root):
        files = hash_files(plugin, root)
        existing = read_existing(plugin / "manifest.lock")
        if main_owned and not _current(existing, plugin, files, module_version(files)):
            # A main-owned tree main has not settled yet (a merge commit whose settle job has not
            # landed, or a pull request): its lock claims no version for THIS tree, so there is no
            # claim to check. Named, never silent — and `--settle` refuses to finish while any
            # module is in this list, so the claim that IS made is always checked.
            unsettled.append(plugin.name)
            continue
        expected, basis = derive_release(root, plugin, module_version(files), trunk, files)
        committed = (existing or {}).get("version")
        if committed != expected:
            # The direction says WHICH mistake this is, and they have opposite fixes. Committed
            # BELOW expected means the module changed, or the trunk took this number while you were
            # working, and nobody regenerated. Committed ABOVE it means the releases this comparison
            # needs are missing — running the generator then would not fix anything, it would
            # rewrite a correct version down to a wrong one.
            behind = _is_behind(committed, expected)
            errors.append(
                f"{plugin.name}: manifest.lock records version {committed!r}, but this tree's "
                f"content requires {expected!r} ({basis}) — "
                + ("the module changed, or the trunk released this number while you were working, "
                   "and the version was not regenerated against it"
                   if behind else
                   "the manifest claims a number neither the published tags nor the trunk's "
                   "committed manifest justify. Both were verified against the remote before this "
                   "comparison, so this is a hand-edited or orphaned version, NOT missing evidence"))
    if unsettled:
        print(f"  ⚠ {len(unsettled)} module(s) NOT checked — their committed lock does not describe "
              f"this tree, which under lockOwner: main means main has not settled it yet, so it "
              f"claims no version to check: {', '.join(unsettled[:15])}"
              + (" …" if len(unsettled) > 15 else ""))
    if errors:
        errors.append("fix: merge the trunk if it has moved, then python3 scripts/gen-manifests.py "
                      "— the tag set AND the trunk baseline were verified against the remote first, "
                      "so the expected numbers above are the ones CI computes")
    return errors


def _is_behind(committed: str | None, expected: str) -> bool:
    """True when the committed version is OLDER than expected (a forgotten regeneration)."""
    def parts(text: str | None) -> tuple[int, ...]:
        try:
            return tuple(int(p) for p in str(text).split("."))
        except ValueError:
            return (-1,)
    return parts(committed) < parts(expected)


def settled_past_published(root: Path, module: str, materialized: str, settled: str,
                           content_hash: str, as_of: str | None) -> bool:
    """True for the ONE disagreement `--settle` may have with `--materialize`: the settle wrote the
    number one past a PUBLISHED tag that `--materialize` names, and that tag released OTHER content.

    `--materialize` is lock-only on purpose: every job of a run must name a bundle the same way,
    and most jobs check out with no tags (`fetch-depth: 1`), so a tag-aware materialize would name
    one bundle two ways inside one run. `--settle` runs with the verified remote and sees the tags,
    so where a tag sits on the number the lock implies it moves past it (`derive_release`) and the
    two derivations legitimately disagree — until the settle merges; from then on the committed
    lock carries the settled number and `--materialize` agrees again. The measured shape:
    `Benchmarks/v1.2.0` was published before Benchmarks had any committed lock, its content moved,
    `--materialize` named the moved tree 1.2.0 and `--settle` wrote 1.2.1 and then refused its own
    claim ("settled v1.2.1 but --materialize derives v1.2.0"), so the settlement PR could never go
    green (MeshWeaver.Plugins#5424). The same holds for a first-claim tag whose package moved again.

    🚨 The gap can be MORE than one, and only across delivery lines. A line that forked carries
    its locks from before the fork, while the other line kept cutting tags in the same series —
    MeshWeaver.Plugins `main3` (#5638): its AI lock said 1.52.0, `main` had since published
    `AI/v1.52.1`…`v1.52.3` for other content, so `--materialize` named the moved tree 1.52.1 (a
    taken number) and `--settle` rightly wrote 1.52.4. The rule is the same one, read at the top
    of the series rather than at the materialized number: the settle writes ONE past the HIGHEST
    published tag, so every number from the materialized one up to that tag is taken.

    The bar is exact: the settled number is one past the HIGHEST tag of the series (as `as_of`
    reads them — see released_versions), that tag is at or above the materialized number, and it
    released content other than this tree's. Anything else — the settle behind the materialized
    number, ahead with the top of the series unpublished, or a top tag for this very content —
    stays the failure it was.
    """
    if not (VERSION_RE.fullmatch(materialized) and VERSION_RE.fullmatch(settled)):
        return False
    m_major, m_minor, m_patch = (int(p) for p in materialized.split("."))
    s_major, s_minor, s_patch = (int(p) for p in settled.split("."))
    if (s_major, s_minor) != (m_major, m_minor) or s_patch <= m_patch:
        return False
    def released_content(tag: str) -> str | None:
        released = _tag_annotated_content(root, tag)
        if released is None:
            lock = _lock_at(root, tag, module)
            released = lock.get("moduleVersion") if lock is not None else None
        return released

    tags = released_versions(root, module, m_major, m_minor, as_of)
    if not tags or tags[0][0] != s_patch - 1 or tags[0][0] < m_patch:
        return False
    # 🚨 EVERY number in the taken run released OTHER content (review of MeshWeaver#8405). A tag at
    # or above the materialized number that already released THIS tree would leave one tree under
    # two published numbers — refused, as the top-tag case always was.
    for patch, tag in tags:
        if patch < m_patch:
            break
        released = released_content(tag)
        if released is None or released == content_hash:
            return False
    return True


def settled_past_first_claim(root: Path, plugin: Path, materialized: str, settled: str,
                             content_hash: str, trunk: str) -> bool:
    """True for the second disagreement `--settle` may have with `--materialize`: the settle wrote
    ONE past the materialized number because the trunk tip's own run first-claims that number for
    the tip's content, and the settled content is different (see derive_release). Exact bar: one
    patch past, the trunk owes exactly the materialized number, and for other content."""
    if not (VERSION_RE.fullmatch(materialized) and VERSION_RE.fullmatch(settled)):
        return False
    m = [int(p) for p in materialized.split(".")]
    if [int(p) for p in settled.split(".")] != [m[0], m[1], m[2] + 1]:
        return False
    owed = _first_claim_owed(root, plugin, trunk, hash_files(plugin, root))
    return owed is not None and owed[0] == materialized and owed[1] != content_hash


def settle(root: Path, fetch: bool = True) -> int:
    """MAIN's step: write the locks the merged tree implies, then PROVE they are the claim.

    For a main-owned repo this is the only writer of a committed lock. It is `generate()` — both
    witnesses verified against the remote before anything is written — plus a postcondition that
    cannot pass on an unsettled tree: every lock must describe the tree, and `--check-versions`
    must find nothing unsettled and nothing wrong. When the trunk this derived against IS the
    checkout (the ordinary case: the settle job runs on the tip), the numbers must also equal what
    `--materialize` gives every other job of the run from the committed lock alone — the property
    that lets a pull request's bundle, named at PR time, be the one main publishes.
    """
    # 🚨 ONE trunk for the write AND its postcondition, resolved while the tree is still CLEAN.
    # `_trunk_commit` derives a clean checkout that is an older trunk commit against ITSELF (#1426)
    # and a dirty one against the live tip — and writing the locks dirties the tree. Resolving the
    # trunk a second time after the write therefore compared the claim against a DIFFERENT baseline
    # whenever main had moved past this checkout: measured on MeshWeaver.Plugins main run
    # 36357560255 — generate wrote Hosting 1.33.5 against the checkout, the postcondition re-derived
    # against a newer tip whose own lock already said 1.33.5 and demanded 1.33.6, and the settle
    # went red over a claim that was consistent with the baseline it was written against.
    #
    # No trunk is handed INTO `generate` (an earlier revision did, and any such parameter is a way
    # to skip the vouching). `generate` resolves and vouches for its own trunk, on the same clean
    # tree and before it writes anything — so it arrives at this same commit — and only the
    # POSTCONDITION reuses the one resolved here instead of re-resolving on a tree the write dirtied.
    trunk, unvouchable = derivation_inputs(root, fetch)
    if unvouchable:
        print("✗ --settle: refusing to derive versions from a baseline that cannot be vouched for:")
        for e in unvouchable:
            print(f"  - {e}")
        return 1
    rc = generate(root, fetch, settling=True)
    if rc != 0:
        return rc
    failures: list[str] = []
    for plugin in packages(root):
        files = hash_files(plugin, root)
        if not _current(read_existing(plugin / "manifest.lock"), plugin, files, module_version(files)):
            failures.append(f"{plugin.name}: the lock does not describe the tree after settling")
    failures += check_versions(root, trunk)
    head = git(root, ["rev-parse", "HEAD"])
    if lock_owner(root) == LOCK_OWNER_MAIN and trunk and trunk == head:
        for plugin in packages(root):
            written = read_existing(plugin / "manifest.lock") or {}
            before = _lock_at(root, "HEAD", plugin.name)
            expected = materialized_version(plugin, str(written.get("moduleVersion")), before)
            if written.get("version") != expected and not settled_past_published(
                    root, plugin.name, expected, str(written.get("version")),
                    str(written.get("moduleVersion")), trunk) and not settled_past_first_claim(
                    root, plugin, expected, str(written.get("version")),
                    str(written.get("moduleVersion")), trunk):
                failures.append(
                    f"{plugin.name}: settled v{written.get('version')} but --materialize derives "
                    f"v{expected} from the committed lock — the two derivations disagree, so a "
                    f"bundle named at pull-request time would not be the one main publishes")
    if failures:
        print("✗ --settle: the settled locks are not a claim this tree can make:")
        for f in failures:
            print(f"  - {f}")
        return 1
    print("✓ --settle: every lock describes the merged tree and every version is its claim")
    return 0


def generate(root: Path, fetch: bool = True, settling: bool = False) -> int:
    if lock_owner(root) == LOCK_OWNER_MAIN and not settling:
        # Not an error: the post-merge hook and a habitual `gen-manifests.py` both land here, and
        # the right outcome for both is to write NOTHING a commit could sweep up.
        print("  = this repo's locks are MAIN-owned (lockOwner: main) — nothing written. A pull "
              "request commits no lock; main's settle job proposes them in a required-check PR after the merge.")
        print("    For a local view of this tree's locks (never to be committed): --materialize")
        return 0
    # Deriving a version from a stale tag database is the ORIGINAL sin: the wrong number is written
    # into manifest.lock, and every later check — reading the same stale tags — agrees with it. So
    # both witnesses (the published tags AND the trunk's committed locks) are proven current BEFORE
    # anything is written, not after.
    trunk, unvouchable = derivation_inputs(root, fetch)
    if unvouchable:
        print("✗ refusing to derive versions from a baseline that cannot be vouched for:")
        for e in unvouchable:
            print(f"  - {e}")
        return 1

    written = 0
    commit = git_head(root)
    modules = packages(root)
    # 🚨 TWO PHASES, and the split is the whole fix for #4781. Deriving is cheap to redo and a
    # write is not: a module whose derived number is BELOW its committed one is evidence that this
    # checkout cannot see every release, and that has to stop the run BEFORE anything is rewritten.
    # Writing as we go would leave the earlier modules downgraded and only then refuse.
    plans: list[tuple[Path, dict[str, str], str, str, dict | None]] = []
    for plugin in modules:
        files = hash_files(plugin, root)
        version = module_version(files)
        existing = read_existing(plugin / "manifest.lock")
        # The SemVer is recomputed here, not just shape-checked, because a REVERT needs it: the
        # restored tree hashes to an already-published one, so `files`/`moduleVersion` match and the
        # old skip left `version` pointing at a number that describes a DIFFERENT (later) tree. A
        # published version describes exactly one tree forever, so a revert must move FORWARD.
        plans.append((plugin, files, version, release_version(root, plugin, version, trunk, files),
                      existing))

    # 🚨 NEVER REWRITE A VERSION DOWNWARD — refuse, naming the missing evidence (#4781).
    #
    # The old guard only compared direction for a manifest that was OTHERWISE up to date, so a
    # tagless checkout left an unchanged module alone. It did not cover the case that actually
    # corrupts: a CONTENT change. Then `files`/`moduleVersion` move, the manifest must be rewritten,
    # and `version` went out with whatever the incomplete tag set derived. Measured on a fixture
    # with NO git remote: a committed v1.2.1 was rewritten to v1.2.0, silently, at exit 0 — the
    # exact defect `--check-versions`' own hint warns about, done by the generator itself.
    #
    # A derived number BELOW the committed one can only mean the derivation did not see every
    # release: with a remote, `derivation_inputs` has already proven the tag set current, so it is a
    # hand-edited or orphaned number; with NO remote, nothing proved anything and a release
    # published elsewhere is invisible by construction. Both want a human, and neither wants a
    # silent rewrite — a published version describes exactly one tree forever, so re-issuing a
    # lower number hands an already-published number to a different tree.
    remote_for_hint = _remote_name(root)
    downgrades = [
        f"{plugin.name}: manifest.lock records version {existing.get('version')!r}, and this "
        f"checkout derives {expected!r} — LOWER. Refusing to rewrite it down."
        for plugin, _files, _version, expected, existing in plans
        if existing is not None
        and VERSION_RE.fullmatch(str(existing.get("version", "")))
        and _is_behind(expected, str(existing.get("version")))
    ]
    if downgrades:
        print("✗ refusing to rewrite a committed version DOWNWARD — a published version describes "
              "exactly one tree forever:")
        for d in downgrades:
            print(f"  - {d}")
        # 🚨 THE TWO CASES HAVE OPPOSITE REMEDIES, and saying both would send the reader to the
        # wrong one (Copilot's review of #4917). `check_versions` already draws this distinction on
        # the same comparison; the refusal here must not contradict it.
        if remote_for_hint:
            # `derivation_inputs` has ALREADY proven the tag set and the trunk baseline current
            # against this remote — that is its whole job, and it refuses before reaching here if it
            # could not. So nothing is missing: the committed number is one neither the published
            # tags nor the trunk's committed manifest justify. Fetching again cannot change it.
            print(f"  The tag set and the trunk baseline were verified against "
                  f"'{remote_for_hint}' before this comparison, so NOTHING is missing — the "
                  f"committed number is one neither the published tags nor the trunk's committed "
                  f"manifest justify. A hand-edited or orphaned version, not absent evidence.")
            print("  Fix: correct the `version` in that manifest.lock deliberately (the derived "
                  "number above is the one CI computes), then re-run. Re-fetching tags cannot "
                  "change this result.")
        else:
            print("  This checkout has NO git remote, so nothing could be verified and a release "
                  "published elsewhere is invisible to it by construction — the committed number "
                  "being higher is exactly the evidence that such a release exists.")
            print("  Fix: run the generator where the published tags are. Do NOT correct the "
                  "committed version from here; from inside this checkout a real release and a "
                  "hand-edited number are indistinguishable.")
        return 1

    # A removed package's leftovers go in the same write (MeshWeaver#9075): after the refusal above,
    # so a run that refuses deletes nothing either.
    removed = len(remove_orphaned_generated(root))
    for plugin, files, version, expected_semver, existing in plans:
        lock = plugin / "manifest.lock"
        # 🚨 Only ever rewrite the version FORWARD. On a tagless/shallow checkout release_version
        # computes `major.minor.0` for everything, and blindly writing that would rewrite correct
        # versions DOWN — the very thing `--check-versions`' hint warns about. Comparing direction
        # (rather than equality) makes the tagless case a no-op instead of a corruption.
        semver_stale = VERSION_RE.fullmatch(str(existing.get("version", ""))) is not None \
            and _is_behind(existing.get("version"), expected_semver) if existing else False
        if existing is not None and existing.get("files") == files \
                and existing.get("moduleVersion") == version \
                and existing.get("module") == plugin.name and existing.get("schema") == SCHEMA \
                and VERSION_RE.fullmatch(str(existing.get("version", ""))) \
                and not semver_stale:
            # Reported, not silent. A run that rewrites nothing used to print one summary line
            # indistinguishable from a run that did the work, which is why agents kept having to
            # prove by hand that moduleVersion had actually moved.
            print(f"  = {plugin.name}: unchanged "
                  f"(v{existing.get('version')}, moduleVersion {version})")
            continue  # up to date — leave byte-untouched (preserves its recorded sourceCommit)
        manifest = {
            "schema": SCHEMA,
            "module": plugin.name,
            "moduleVersion": version,
            "version": expected_semver,
            "sourceCommit": commit,
            "files": files,
        }
        lock.write_text(serialize(manifest), encoding="utf-8", newline="\n")
        was = (f"was v{existing.get('version')} / {existing.get('moduleVersion')}"
               if existing else "new manifest")
        print(f"  ✎ {plugin.name}: v{manifest['version']}, moduleVersion {version}  ({was})")
        written += 1

    if removed:
        print(f"✓ {removed} generated file(s) of removed package(s) deleted (MeshWeaver#9075)")
    if written:
        print(f"✓ {len(modules)} module(s): {written} rewritten, "
              f"{len(modules) - written} already current")
        return 0
    if removed:
        print(f"  = {len(modules)} module(s): every manifest.lock already matches this working tree")
        return 0
    # 🚨 A no-op is a real outcome, and it must not read like a job well done. "0 (re)written" next
    # to a ✓ is how a run that hashed nothing you edited passes for a run that regenerated it.
    print(f"⚠ {len(modules)} module(s): NOTHING was rewritten — every manifest.lock already "
          f"matches this working tree.")
    print(f"  If you just edited a module, that edit changed no file this script hashes: wrong "
          f"folder, a name in EXCLUDE_FILES ({', '.join(sorted(EXCLUDE_FILES))}), or unsaved. "
          f"Check `git status` before you push — nothing here was regenerated.")
    return 0


def _unmerged_paths(root: Path) -> list[str] | None:
    """The paths git reports as unmerged — or `None` when git could not answer.

    🚨 `None` and `[]` are OPPOSITE answers and no caller may collapse them. `[]` is "this merge
    has no unmerged paths left"; `None` is "nobody knows". `--resolve`'s closing verification read
    this through `(git(...) or "").strip()`, so a git that could not run became an empty result
    and the run printed `✓ … the merge can be committed` — a verification step incapable of
    failing, over the single question `--resolve` exists to answer (Copilot's review of
    MeshWeaver.Reinsurance#225).
    """
    out = git(root, ["diff", "-z", "--name-only", "--diff-filter=U"])
    if out is None:
        return None
    return sorted({p for p in out.split("\0") if p})


def resolve_conflicts(root: Path, fetch: bool = True, regenerate=None, unmerged_paths=None) -> int:
    """Finish a merge whose only unmerged paths are `manifest.lock` files.

    🚨 A lock has no meaningful three-way merge: both sides are DERIVED from their own tree, so a
    textual merge of two hash sets describes neither. The only correct resolution is to regenerate
    from the merged tree — measured seven times out of seven in one session (#942). This does that
    and stages the result, so a merge that conflicts ONLY on generated files stops being manual.

    The refusal below is the whole safety property. Regenerating while a SOURCE file is still
    unmerged would hash a half-merged tree and stage a lock that describes nothing — a green
    `--check` over content nobody has ever built. So this exits non-zero and names those paths
    instead: a real conflict is still yours to resolve, and only after that does the lock follow.

    `regenerate` and `unmerged_paths` are injectable so the self-test can exercise this function
    itself rather than a re-implementation of its decisions — including the case where git answers
    the opening question and then cannot answer the closing one.
    """
    if regenerate is None:
        # Main-owned: the resolution is not a regeneration but the TRUNK's locks, every one of
        # them — so the branch leaves the merge carrying no lock change at all, and can never
        # conflict on one again (see LOCK_OWNERS).
        regenerate = (lambda: _adopt_trunk_locks(root)) if lock_owner(root) == LOCK_OWNER_MAIN \
            else (lambda: generate(root, fetch))
    unmerged_paths = unmerged_paths or _unmerged_paths
    paths = unmerged_paths(root)
    if paths is None:
        print("✗ --resolve: cannot list unmerged paths (is this a git checkout?)")
        return 2
    # 🚨 GENERATED means "a path `generate()` writes", which is exactly `<package>/manifest.lock`
    # for the packages the config declares — NOT every path ending in `/manifest.lock`. The suffix
    # test called `scripts/manifest.lock` and `Claims/SomeNode/manifest.lock` generated; the
    # regeneration then left them untouched (they are not packages), `git add` staged their
    # CONFLICT MARKERS, and the run reported the merge ready to commit. Copilot's review of
    # MeshWeaver.Reinsurance#225 / MeshWeaver.SocialMedia#208.
    generated = {f"{d.name}/manifest.lock" for d in packages(root)}
    locks = [p for p in paths if p in generated]
    others = [p for p in paths if p not in generated]

    if others:
        print(f"✗ --resolve refuses: {len(others)} non-generated path(s) are still unmerged, and a "
              f"lock regenerated over a half-merged tree would describe a tree nobody has:")
        for o in others[:20]:
            print(f"  - {o}")
        if len(others) > 20:
            print(f"  … and {len(others) - 20} more")
        print("  Resolve those first, then re-run --resolve.")
        return 1

    # 🚨 The unmerged list is not the whole question. `generate()` hashes the WORKING TREE, so an
    # unstaged or untracked edit sitting under a module gets baked into the lock this stages — a
    # hash describing a tree that was never committed, arriving inside a merge commit where nobody
    # is looking for it. During a merge every merged file is staged, so an unstaged change here is
    # not part of the merge and this refuses rather than silently absorbing it.
    loose = _loose_worktree_paths(root, locks)
    if loose is None:
        # Same rule as `_unmerged_paths`: a safety check that cannot read its input REFUSES. It
        # used to read `(git(...) or "")`, so a git that could not run produced an empty list and
        # the refusal passed having established nothing.
        print("✗ --resolve: cannot list the working tree's loose paths, so it cannot be "
              "established that the regeneration would hash only this merge — refusing.")
        return 2
    if loose:
        print(f"✗ --resolve refuses: {len(loose)} unstaged/untracked path(s) would be hashed into "
              f"the regenerated lock, and they are not part of this merge:")
        for path in loose[:20]:
            print(f"  - {path}")
        if len(loose) > 20:
            print(f"  … and {len(loose) - 20} more")
        print("  Stage or stash them, then re-run --resolve.")
        return 1
    if not locks:
        # Not an error, and deliberately not a ✓: "nothing to resolve" must not read like
        # "conflicts resolved".
        print("⚠ --resolve: no conflicted manifest.lock files — nothing was resolved.")
        return 0

    print(f"  {len(locks)} conflicted manifest.lock file(s); regenerating from the merged tree:")
    for lock in locks:
        print(f"  - {lock}")
    rc = regenerate()
    if rc != 0:
        return rc
    # 🚨 STAGE EVERY LOCK THE REGENERATION MOVED, not just the conflicted ones.
    #
    # `generate()` rewrites the WHOLE tree, and a merge can change a module whose lock did not
    # conflict — a module both sides touched compatibly, or one whose closure picked up a file
    # through `project-closure.py`. Staging only `locks` left that module's regenerated lock
    # UNSTAGED, the merge commit went out without it, and the failure surfaced two steps later as
    # a CI-only red: `--check` reads the WORKING TREE, where the lock is correct, while CI checks
    # the COMMITTED tree, where it is stale. Measured on #1023 (2026-09-03) — `Chat: manifest.lock
    # is stale (expected moduleVersion ef2aac72d13f798d)` on a branch whose local `--check` was
    # green.
    #
    # Safe because of the refusal above: `_loose_worktree_paths` has already established that the
    # tree carried no unstaged or untracked edits apart from the conflicted locks, so anything
    # `generate()` has just modified is a product of THIS merge and belongs in it.
    dirty = _dirty_locks(root, generated)
    if dirty is None:
        print("✗ --resolve: regeneration succeeded but the locks it moved cannot be listed — "
              "stage them yourself, and do not commit until `git status` is clean of them.")
        return 2
    changed = sorted(set(locks) | set(dirty))
    if git(root, ["add", "--"] + changed) is None:
        print("✗ --resolve: regeneration succeeded but `git add` failed — stage the locks yourself")
        return 1
    if (extra := [c for c in changed if c not in locks]):
        print(f"  …and {len(extra)} lock(s) the regeneration also moved, which did NOT conflict "
              f"and would otherwise have been left out of the merge commit:")
        for path in extra:
            print(f"  - {path}")
    still = unmerged_paths(root)
    if still is None:
        # 🚨 The one line this whole function exists to be able to print truthfully. `None` here is
        # "git could not tell me", and printing ✓ over it is the false pass Copilot's review of
        # MeshWeaver.Reinsurance#225 named: the locks may be staged and the merge may still be
        # half-resolved, and nothing in this process knows which.
        print("✗ --resolve: the locks are staged, but git could not confirm that no unmerged "
              "paths remain — check `git status` yourself before committing this merge.")
        return 2
    if still:
        print("✗ --resolve: paths are still unmerged after staging:")
        for path in still:
            print(f"  - {path}")
        return 1
    print(f"✓ resolved {len(locks)} generated lock conflict(s) — the merge can be committed")
    return 0


def _adopt_trunk_locks(root: Path, trunk: str = "MERGE_HEAD") -> int:
    """Set every package's lock to the one `trunk` carries (removing a lock `trunk` does not have).

    The main-owned resolution of a lock conflict — and of a legacy branch that still carries lock
    changes: afterwards the branch's diff against the trunk touches no lock. Stages nothing itself;
    `resolve_conflicts` stages every lock this moved.
    """
    if git(root, ["rev-parse", "--verify", f"{trunk}^{{commit}}"]) is None:
        print(f"✗ cannot read {trunk} — adopting the trunk's locks needs the commit being merged in")
        return 2
    for plugin in packages(root):
        rel = f"{plugin.name}/manifest.lock"
        theirs = git(root, ["show", f"{trunk}:{rel}"], preserve_output=True)
        lock = root / rel
        if theirs is None:
            if lock.exists():
                lock.unlink()
                print(f"  - {rel}: removed (the trunk has none yet — its settle job writes it)")
            continue
        if not lock.exists() or lock.read_text(encoding="utf-8") != theirs:
            lock.write_text(theirs, encoding="utf-8", newline="\n")
            print(f"  ✎ {rel}: the trunk's")
    return 0


def _dirty_locks(root: Path, generated: set[str]) -> list[str] | None:
    """Every GENERATED lock git currently reports as changed — staged or not — or `None` when git
    could not answer.

    `git status --porcelain` rather than `diff --name-only`, because after `generate()` a lock may
    be modified in the index, in the working tree, or both, and all three must be staged.

    🚨 `generated` is passed in rather than re-derived from the suffix: the caller stages this list,
    and staging a `manifest.lock` the generator does not own is how a conflicted non-package lock
    got committed with its markers. `None` propagates for the same reason as everywhere else in
    this file — the caller must not read "git could not run" as "nothing moved", which is the
    #1023 miss again with no message.
    """
    out = git(root, ["status", "--porcelain", "-z", "--", "*/manifest.lock"],
              preserve_output=True)  # unstripped: " M <path>" keeps its first column
    if out is None:
        return None
    found: list[str] = []
    for entry in out.split("\0"):
        # "XY <path>" — the status codes are the first two columns, and `-z` leaves the path
        # unquoted. A rename would add its source as a separate entry, which a generated lock never
        # does (the generator only rewrites in place).
        path = entry[3:]
        if path in generated:
            found.append(path)
    return found


def _loose_worktree_paths(root: Path, locks: list[str]) -> list[str] | None:
    """Working-tree paths that are NOT part of this merge but that `generate()` would hash —
    excluding the conflicted locks themselves, which are exactly what this run is about to
    rewrite. `None` when any of its git reads failed. Pure-ish: three git reads, no writes.

    Git-ignored untracked files are not part of `generate()`'s Git-visible hash input. Intersect
    ignored paths with `hashed_paths(root)` anyway, so this safety check remains coupled to the
    actual enumerator if another declared input is added later. Repositories commonly ignore large
    build folders that do not belong in a module lock.
    Copilot's review of MeshWeaver.Reinsurance#225 / MeshWeaver.SocialMedia#208.
    """
    conflicted = set(locks)
    unstaged = git(root, ["diff", "-z", "--name-only"])
    untracked = git(root, ["ls-files", "-z", "--others", "--exclude-standard"])
    ignored = git(root, ["ls-files", "-z", "--others", "--ignored", "--exclude-standard"])
    if unstaged is None or untracked is None or ignored is None:
        return None
    hashed = hashed_paths(root)
    loose = {p for p in unstaged.split("\0") + untracked.split("\0") if p}
    loose |= {p for p in ignored.split("\0") if p and p in hashed}
    return sorted(loose - conflicted)


# The run context the self-test's fixtures must never inherit (see main()'s --self-test).
_SELF_TEST_ENV_ISOLATED = ("GITHUB_EVENT_NAME", "GITHUB_EVENT_PATH", "GITHUB_BASE_REF", "MW_LOCK_BASE",
                           "GITHUB_REF", "GITHUB_REPOSITORY", LOCK_TRUNK_ENV)


def self_test() -> int:
    """Runs --resolve's real function in throwaway repos, including the case it must REFUSE."""
    import tempfile
    failures: list[str] = []

    def g(cwd: Path, *args: str) -> str:
        return subprocess.run(["git", "-C", str(cwd), *args], capture_output=True,
                              text=True, check=False).stdout

    def declare(repo: Path, skip=("scripts", ".git"), hash_module_sources=False) -> Path:
        """Write the caller's allow-file. Every fixture is a repo, so every fixture declares one —
        there is no default, which is the point of case 5."""
        (repo / "scripts").mkdir(parents=True, exist_ok=True)
        cfg = repo / "scripts" / CONFIG_NAME
        cfg.write_text(json.dumps({"skip": list(skip),
                                   "hashModuleSources": hash_module_sources}) + "\n")
        _CONFIG_CACHE.pop(repo.resolve(), None)
        return cfg

    def fixture(tmp: Path, also_conflict_source: bool, name: str | None = None) -> Path:
        """Two branches that both rewrote the same generated lock — the shape #942 measured."""
        repo = tmp / (name or ("both" if also_conflict_source else "lock-only"))
        (repo / "Mod").mkdir(parents=True)
        g(repo.parent, "init", "-q", "-b", "main", str(repo))
        g(repo, "config", "user.email", "t@example.com")
        g(repo, "config", "user.name", "t")
        declare(repo)
        (repo / "Mod" / "index.json").write_text('{"content": {"version": "1.0"}}\n')
        (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "base"}\n')
        (repo / "Mod" / "src.cs").write_text("base\n")
        g(repo, "add", "-A")
        g(repo, "commit", "-qm", "base")
        g(repo, "checkout", "-qb", "feature")
        (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "feature"}\n')
        (repo / "Mod" / "src.cs").write_text("feature\n")
        g(repo, "commit", "-qam", "feature")
        g(repo, "checkout", "-q", "main")
        (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "trunk"}\n')
        if also_conflict_source:
            (repo / "Mod" / "src.cs").write_text("trunk\n")
        g(repo, "commit", "-qam", "trunk")
        g(repo, "checkout", "-q", "feature")
        g(repo, "merge", "main")
        return repo

    with tempfile.TemporaryDirectory() as tmpdir:
        tmp = Path(tmpdir)

        # 1. lock-only conflict → resolved and staged, merge committable
        repo = fixture(tmp, also_conflict_source=False)
        unmerged = g(repo, "diff", "--name-only", "--diff-filter=U").split()
        if unmerged != ["Mod/manifest.lock"]:
            failures.append(f"fixture(lock-only): expected only the lock unmerged, got {unmerged}")

        def regen() -> int:
            (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "regenerated"}\n')
            return 0

        rc = resolve_conflicts(repo, fetch=False, regenerate=regen)
        if rc != 0:
            failures.append(f"lock-only conflict should resolve, got exit {rc}")
        if g(repo, "diff", "--name-only", "--diff-filter=U").split():
            failures.append("lock-only conflict left unmerged paths behind")
        if (repo / "Mod" / "manifest.lock").read_text() != '{"moduleVersion": "regenerated"}\n':
            failures.append("the staged lock is not the regenerated one")

        # 1b. 🚨 A NON-CONFLICTED lock the regeneration ALSO moved must be staged too.
        #
        # This is the #1023 trap (2026-09-03). `generate()` rewrites the whole tree, so a merge can
        # move a lock that never conflicted; staging only the conflicted set left that one unstaged,
        # the merge commit went out without it, and it surfaced as a CI-ONLY red — `--check` reads
        # the working tree, where the lock is correct, while CI checks the COMMITTED tree, where it
        # is stale.
        #
        # 🚨 `Other/manifest.lock` is COMMITTED in the base, not `git add`ed into the merge. A newly
        # added file shows up in `diff --cached` whatever --resolve does, which made the first
        # version of this case pass against the reverted fix — vacuous, and exactly the shape this
        # file warns about elsewhere. Committed-and-then-moved is the only shape that can fail.
        repo1b = tmp / "extra-lock"
        (repo1b / "Mod").mkdir(parents=True)
        (repo1b / "Other").mkdir(parents=True)
        g(repo1b.parent, "init", "-q", "-b", "main", str(repo1b))
        g(repo1b, "config", "user.email", "t@example.com")
        g(repo1b, "config", "user.name", "t")
        declare(repo1b)
        (repo1b / "Mod" / "index.json").write_text('{"content": {"version": "1.0"}}\n')
        (repo1b / "Mod" / "manifest.lock").write_text('{"moduleVersion": "base"}\n')
        (repo1b / "Mod" / "src.cs").write_text("base\n")
        (repo1b / "Other" / "index.json").write_text('{"content": {"version": "1.0"}}\n')
        (repo1b / "Other" / "manifest.lock").write_text('{"moduleVersion": "base"}\n')
        (repo1b / "Other" / "src.cs").write_text("base\n")
        g(repo1b, "add", "-A")
        g(repo1b, "commit", "-qm", "base")
        g(repo1b, "checkout", "-qb", "feature")
        (repo1b / "Mod" / "manifest.lock").write_text('{"moduleVersion": "feature"}\n')
        (repo1b / "Mod" / "src.cs").write_text("feature\n")
        g(repo1b, "commit", "-qam", "feature")
        g(repo1b, "checkout", "-q", "main")
        (repo1b / "Mod" / "manifest.lock").write_text('{"moduleVersion": "trunk"}\n')
        # Other/ moves on the trunk only, so it merges CLEANLY — no conflict, but the merged tree
        # is not what either side's lock described, which is why regeneration moves it.
        (repo1b / "Other" / "src.cs").write_text("trunk\n")
        g(repo1b, "commit", "-qam", "trunk")
        g(repo1b, "checkout", "-q", "feature")
        g(repo1b, "merge", "main")

        def regen1b() -> int:
            (repo1b / "Mod" / "manifest.lock").write_text('{"moduleVersion": "regenerated"}\n')
            (repo1b / "Other" / "manifest.lock").write_text('{"moduleVersion": "also-moved"}\n')
            return 0

        rc = resolve_conflicts(repo1b, fetch=False, regenerate=regen1b)
        if rc != 0:
            failures.append(f"a regeneration that moves a non-conflicted lock should resolve, "
                            f"got exit {rc}")
        # UNSTAGED only: `git diff --name-only` excludes the index, so a lock --resolve staged is
        # correctly silent here while one it left in the working tree is not.
        elif (leftover := g(repo1b, "diff", "--name-only", "--", "*/manifest.lock").strip()):
            failures.append("a NON-conflicted lock the regeneration moved was left UNSTAGED "
                            f"({leftover!r}) — the merge commit would go out without it and CI "
                            "would red on a stale lock while a local --check passed (#1023)")

        # 2. a SOURCE file conflicts too → must refuse, and must not touch the lock
        repo2 = fixture(tmp, also_conflict_source=True)
        before = (repo2 / "Mod" / "manifest.lock").read_text()
        called = []

        def regen2() -> int:
            called.append(True)
            return 0

        rc = resolve_conflicts(repo2, fetch=False, regenerate=regen2)
        if rc != 1:
            failures.append(f"a half-merged tree must be refused with exit 1, got {rc}")
        if called:
            failures.append("refused case still ran the regenerator")
        if (repo2 / "Mod" / "manifest.lock").read_text() != before:
            failures.append("refused case modified the lock anyway")

        # 2b. an UNSTAGED edit under a module would be hashed in — refuse (Copilot's review of
        #     this change: `generate()` reads the working tree, not the index).
        repo2b = fixture(tmp, also_conflict_source=False, name="unstaged")
        (repo2b / "Mod" / "stray.cs").write_text("not part of this merge\n")
        called2b = []
        rc = resolve_conflicts(repo2b, fetch=False,
                               regenerate=lambda: (called2b.append(True), 0)[1])
        if rc != 1:
            failures.append(f"an untracked file under a module must be refused, got {rc}")
        if called2b:
            failures.append("the untracked-file case still ran the regenerator")
        # …and staging it makes it part of the merge, so the resolve proceeds. 🚨 That is the
        # DESIGNED boundary, not an oversight: `git merge` refuses to start against a dirty index
        # at all (measured 2026-09-19: both a staged edit and a staged new file give "Your local
        # changes to the following files would be overwritten by merge"), so during a conflict
        # "staged" means "the merge put it there" unless somebody deliberately `git add`ed
        # something else mid-conflict — which is what this line does.
        g(repo2b, "add", "Mod/stray.cs")
        rc = resolve_conflicts(repo2b, fetch=False, regenerate=lambda: 0)
        if rc != 0:
            failures.append(f"a STAGED file is part of the merge and must not block, got {rc}")

        # 2c. 🚨 A `manifest.lock` THE GENERATOR DOES NOT OWN is a real conflict, not a generated
        #     one. The classifier tested the SUFFIX, so `scripts/manifest.lock` and a NESTED
        #     `Mod/Nested/manifest.lock` both read as generated: `generate()` leaves them alone
        #     (neither is a package), `git add` then stages their CONFLICT MARKERS, and the run
        #     prints "the merge can be committed". Copilot's review of Reinsurance#225 /
        #     SocialMedia#208. Two shapes, because they fail through different doors — one is under
        #     a SKIPPED directory, the other under a real package.
        for name, lock_path in (("skipped-dir-lock", "scripts/manifest.lock"),
                                ("nested-lock", "Mod/Nested/manifest.lock")):
            repo2c = tmp / name
            (repo2c / "Mod").mkdir(parents=True)
            g(repo2c.parent, "init", "-q", "-b", "main", str(repo2c))
            g(repo2c, "config", "user.email", "t@example.com")
            g(repo2c, "config", "user.name", "t")
            declare(repo2c)
            (repo2c / lock_path).parent.mkdir(parents=True, exist_ok=True)
            (repo2c / "Mod" / "manifest.lock").write_text('{"moduleVersion": "base"}\n')
            (repo2c / lock_path).write_text("base\n")
            g(repo2c, "add", "-A")
            g(repo2c, "commit", "-qm", "base")
            g(repo2c, "checkout", "-qb", "feature")
            (repo2c / lock_path).write_text("feature\n")
            g(repo2c, "commit", "-qam", "feature")
            g(repo2c, "checkout", "-q", "main")
            (repo2c / lock_path).write_text("trunk\n")
            g(repo2c, "commit", "-qam", "trunk")
            g(repo2c, "checkout", "-q", "feature")
            g(repo2c, "merge", "main")
            if g(repo2c, "diff", "--name-only", "--diff-filter=U").split() != [lock_path]:
                failures.append(f"fixture({name}): expected {lock_path} unmerged, got "
                                f"{g(repo2c, 'diff', '--name-only', '--diff-filter=U').split()}")
            called2c = []
            rc = resolve_conflicts(repo2c, fetch=False,
                                   regenerate=lambda: (called2c.append(True), 0)[1])
            if rc != 1:
                failures.append(f"an unmerged {lock_path} is NOT a generated lock — the generator "
                                f"writes only <package>/manifest.lock — and must be refused with "
                                f"exit 1, got {rc}")
            if called2c:
                failures.append(f"the {lock_path} case still ran the regenerator")
            if "<<<<<<<" not in (repo2c / lock_path).read_text():
                failures.append(f"fixture({name}) does not reproduce the hazard: {lock_path} "
                                f"carries no conflict markers, so staging it would have been safe")
            # The property that matters: it is STILL unmerged. (`diff --cached` is no test here —
            # git reports every unmerged entry as staged-against-HEAD whatever --resolve did.)
            if g(repo2c, "diff", "--name-only", "--diff-filter=U").split() != [lock_path]:
                failures.append(f"{lock_path} stopped being unmerged — --resolve staged a conflict "
                                f"the generator does not own, markers and all")

        # 2d. An ignored build artifact inside a package is invisible to Git and therefore must
        #     also be invisible to the hash. Otherwise a post-merge hook can commit a lock for
        #     bytes absent from every commit, then the clean rerun refuses the version downward.
        # `.gitignore` is COMMITTED IN THE BASE, so it is not itself a loose path.
        repo2d = tmp / "ignored"
        (repo2d / "Mod").mkdir(parents=True)
        g(repo2d.parent, "init", "-q", "-b", "main", str(repo2d))
        g(repo2d, "config", "user.email", "t@example.com")
        g(repo2d, "config", "user.name", "t")
        declare(repo2d)
        (repo2d / ".gitignore").write_text("*.trx\n")
        (repo2d / "Mod" / "index.json").write_text('{"content": {"version": "1.0"}}\n')
        (repo2d / "Mod" / "manifest.lock").write_text('{"moduleVersion": "base"}\n')
        (repo2d / "Mod" / "src.cs").write_text("base\n")
        g(repo2d, "add", "-A")
        g(repo2d, "commit", "-qm", "base")
        g(repo2d, "checkout", "-qb", "feature")
        (repo2d / "Mod" / "manifest.lock").write_text('{"moduleVersion": "feature"}\n')
        g(repo2d, "commit", "-qam", "feature")
        g(repo2d, "checkout", "-q", "main")
        (repo2d / "Mod" / "manifest.lock").write_text('{"moduleVersion": "trunk"}\n')
        g(repo2d, "commit", "-qam", "trunk")
        g(repo2d, "checkout", "-q", "feature")
        g(repo2d, "merge", "main")
        if g(repo2d, "diff", "--name-only", "--diff-filter=U").split() != ["Mod/manifest.lock"]:
            failures.append("fixture(ignored): expected only the lock unmerged, got "
                            f"{g(repo2d, 'diff', '--name-only', '--diff-filter=U').split()}")
        clean_files2d = hash_files(repo2d / "Mod", repo2d)
        (repo2d / "Mod" / "output.trx").write_text("a build artifact, not part of this merge\n")
        if g(repo2d, "status", "--porcelain").count("Mod/output.trx"):
            failures.append("fixture(ignored) is invalid — Git reports Mod/output.trx even though "
                            "the committed .gitignore excludes it")
        if "Mod/output.trx" in hashed_paths(repo2d):
            failures.append("an ignored build artifact must not appear in the manifest file set")
        if hash_files(repo2d / "Mod", repo2d) != clean_files2d:
            failures.append("an ignored build artifact changed the module hash")
        called2d = []

        def regenerate_without_ignored_file():
            called2d.append(True)
            files = hash_files(repo2d / "Mod", repo2d)
            (repo2d / "Mod" / "manifest.lock").write_text(serialize({
                "schema": SCHEMA, "module": "Mod", "moduleVersion": module_version(files),
                "version": "1.0.0", "files": files,
            }))
            return 0

        rc = resolve_conflicts(repo2d, fetch=False,
                               regenerate=regenerate_without_ignored_file)
        if rc != 0:
            failures.append(f"an ignored build artifact must not block lock regeneration, got {rc}")
        if not called2d:
            failures.append("the ignored-file fixture did not exercise lock regeneration")
        if g(repo2d, "diff", "--name-only", "--diff-filter=U").strip():
            failures.append("lock regeneration with an ignored build artifact left a conflict")
        # A Git-ignored file outside every package is also harmless; scripts/ is skipped.
        (repo2d / "Mod" / "output.trx").unlink()
        (repo2d / "scripts" / "scratch.trx").write_text("ignored, and hashed by nobody\n")
        if "scripts/scratch.trx" in hashed_paths(repo2d):
            failures.append("the negative control is not one — scripts/scratch.trx IS hashed")
        rc = resolve_conflicts(repo2d, fetch=False, regenerate=lambda: 0)
        if rc != 0:
            failures.append(f"an ignored file OUTSIDE every hashed package must not block "
                            f"--resolve, got {rc}")

        # 2e. 🚨 THE CLOSING VERIFICATION MUST BE ABLE TO FAIL. `git()` answers None when it cannot
        #     run, and the final "are any paths still unmerged?" read went through `or ""` — so a
        #     git that could not answer became "no unmerged paths" and the run printed
        #     "✓ … the merge can be committed" over a merge nobody had checked. Copilot's review of
        #     Reinsurance#225. The seam is `unmerged_paths`, injected the way `regenerate` is.
        repo2e = fixture(tmp, also_conflict_source=False, name="verify-fails")
        answers: list[object] = [_unmerged_paths(repo2e), None]
        rc = resolve_conflicts(repo2e, fetch=False, regenerate=lambda: 0,
                               unmerged_paths=lambda _root: answers.pop(0))
        if rc == 0:
            failures.append("--resolve reported the merge committable while git could not say "
                            "whether any path was still unmerged — a verification step that "
                            "cannot fail is not a verification step")
        # Positive control: the same seam, answering truthfully that a path IS still unmerged.
        repo2e2 = fixture(tmp, also_conflict_source=False, name="verify-says-unmerged")
        answers2: list[object] = [_unmerged_paths(repo2e2), ["Mod/src.cs"]]
        rc = resolve_conflicts(repo2e2, fetch=False, regenerate=lambda: 0,
                               unmerged_paths=lambda _root: answers2.pop(0))
        if rc != 1:
            failures.append(f"a path still unmerged after staging must exit 1, got {rc}")
        # …and the seam itself is honest: on a directory that is not a checkout, every one of these
        # readers says None rather than "nothing found". Three separate swallows lived here.
        notrepo = tmp / "not-a-checkout"
        notrepo.mkdir()
        if _unmerged_paths(notrepo) is not None:
            failures.append("_unmerged_paths must answer None outside a checkout, not []")
        if _loose_worktree_paths(notrepo, []) is not None:
            failures.append("_loose_worktree_paths must answer None outside a checkout, not []")
        if _dirty_locks(notrepo, set()) is not None:
            failures.append("_dirty_locks must answer None outside a checkout, not []")

        # 4. 🚨 #1426: a checkout that IS an older committed state of the trunk — every intermediate
        #    commit of a merge-queue group's main push — derives against ITSELF. Two trunk commits,
        #    each with a lock that honestly describes its own tree and a tag published for it; the
        #    older one checked out. The tip's lock (1.0.1, another tree's hash) and the tip's tag
        #    are both LATER than this tree, and both used to be its witness.
        origin = tmp / "origin.git"
        g(tmp, "init", "-q", "--bare", "-b", "main", str(origin))
        repo4 = tmp / "queue-intermediate"
        (repo4 / "Mod").mkdir(parents=True)
        g(tmp, "init", "-q", "-b", "main", str(repo4))
        g(repo4, "config", "user.email", "t@example.com")
        g(repo4, "config", "user.name", "t")
        g(repo4, "remote", "add", "origin", str(origin))
        declare(repo4)
        (repo4 / "Mod" / "index.json").write_text('{"content": {"version": "1.0"}}\n')

        def commit_release(src: str, version: str, tag: str) -> str:
            (repo4 / "Mod" / "src.cs").write_text(src)
            content = module_version(hash_files(repo4 / "Mod", repo4))
            (repo4 / "Mod" / "manifest.lock").write_text(
                json.dumps({"version": version, "moduleVersion": content}) + "\n")
            g(repo4, "add", "-A")
            g(repo4, "commit", "-qm", version)
            g(repo4, "tag", tag)
            return g(repo4, "rev-parse", "HEAD").strip()

        older = commit_release("one\n", "1.0.0", "Mod/v1.0.0")
        tip = commit_release("two\n", "1.0.1", "Mod/v1.0.1")
        g(repo4, "push", "-q", "origin", "main", "--tags")
        g(repo4, "checkout", "-q", older)
        trunk4, unvouchable4 = derivation_inputs(repo4, fetch=True)
        if unvouchable4:
            failures.append(f"the queue-intermediate fixture could not vouch for its baseline: "
                            f"{unvouchable4}")
        elif trunk4 != older:
            failures.append(f"a checkout that is an older trunk commit must derive against ITSELF "
                            f"({older[:8]}), not the tip ({tip[:8]}); got {trunk4!r} (#1426)")
        elif (problems := check_versions(repo4, trunk4)):
            failures.append("an older trunk commit whose lock describes its own tree must pass "
                            f"--check-versions, got: {problems[0]} (#1426)")
        # The control: derived against the TIP — what every run did before — the same tree reads
        # as stale. Without this line a fixture that never reproduced the red would pass vacuously.
        if not check_versions(repo4, tip):
            failures.append("the queue-intermediate fixture does not reproduce #1426 — deriving "
                            "the older commit against the tip should have reported a version problem")
        # Negative control A (review of #1427): the same older commit with an UNCOMMITTED edit
        # is a branch being authored, not a trunk state — it must derive against the tip, or the
        # writer could hand v1.0.1's number to a third tree.
        (repo4 / "Mod" / "src.cs").write_text("three, uncommitted\n")
        trunk4a, _ = derivation_inputs(repo4, fetch=True)
        if trunk4a != tip:
            failures.append(f"an older trunk commit with UNCOMMITTED edits must derive against "
                            f"the tip ({tip[:8]}), got {trunk4a!r} — the writer would reuse a "
                            f"published patch number for new content (#1427 review)")
        g(repo4, "checkout", "-q", "--", "Mod/src.cs")
        # Negative control B: a branch with a commit of its own off the older trunk commit is not
        # an ancestor of the tip and derives against the tip, as every branch always did.
        g(repo4, "checkout", "-qb", "feature", older)
        (repo4 / "Mod" / "src.cs").write_text("three, committed\n")
        g(repo4, "commit", "-qam", "feature")
        trunk4c, _ = derivation_inputs(repo4, fetch=True)
        if trunk4c != tip:
            failures.append(f"a feature branch off an older trunk commit must derive against the "
                            f"tip ({tip[:8]}), got {trunk4c!r}")
        # …and the tip itself still derives against the tip, reading every published tag.
        g(repo4, "checkout", "-q", tip)
        trunk4b, _ = derivation_inputs(repo4, fetch=True)
        if trunk4b != tip:
            failures.append(f"the trunk tip must derive against itself, got {trunk4b!r}")
        elif (problems := check_versions(repo4, trunk4b)):
            failures.append(f"the trunk tip must pass --check-versions, got: {problems[0]}")

        # 5. 🚨 THE CONFIG IS AN INPUT, so it is verified like one. This file is the platform's and
        #    runs against six repos whose package sets differ; the skip list is the ONLY thing that
        #    tells it which top-level directories are packages. Every branch below has to be an
        #    ERROR rather than a default, because each silent alternative is a shipped defect:
        #    guessing an empty skip demands a manifest.lock for `scripts/`, and guessing another
        #    repo's list stops versioning a real module (a module whose version never moves is
        #    built, shelved and fetched by nobody — #878).
        repo5 = tmp / "config"
        (repo5 / "Pkg").mkdir(parents=True)
        (repo5 / "notapackage").mkdir(parents=True)
        g(tmp, "init", "-q", "-b", "main", str(repo5))
        (repo5 / "Pkg" / "index.json").write_text('{"content": {"version": "1.0"}}\n')

        def enumerated(repo: Path) -> list[str]:
            _CONFIG_CACHE.pop(repo.resolve(), None)
            return [d.name for d in plugin_dirs(repo)]

        try:
            enumerated(repo5)
            failures.append("a repo with no gen-manifests.config.json must FAIL, not guess which "
                            "directories are packages")
        except SystemExit as ex:
            if CONFIG_NAME not in str(ex):
                failures.append(f"the missing-config error must name {CONFIG_NAME}, said: {ex}")

        declare(repo5, skip=("scripts", ".git", "notapackage"))
        if (got := enumerated(repo5)) != ["Pkg"]:
            failures.append(f"the declared skip list must drive enumeration; expected ['Pkg'], got {got}")

        # A typo'd key is a policy that silently does not apply — `hashModulesSources: true` would
        # read as false and quietly stop hashing src/ into a mixed package's version.
        (repo5 / "scripts" / CONFIG_NAME).write_text(
            '{"skip": ["scripts", ".git"], "hashModulesSources": true}\n')
        try:
            enumerated(repo5)
            failures.append("an unknown config key must FAIL — a typo'd flag silently does nothing")
        except SystemExit as ex:
            if "hashModulesSources" not in str(ex):
                failures.append(f"the unknown-key error must name the key, said: {ex}")

        # 5b. hashModuleSources is DECLARED, and declaring it without a usable project-closure.py
        #     is an error rather than a quiet fall-back to the smaller hash. A capability that
        #     degrades on a missing input is the skip-trapdoor shape AGENTS.md forbids, and here it
        #     would silently change what a published version MEANS.
        (repo5 / "src" / "Mod.Asm").mkdir(parents=True)
        (repo5 / "src" / "Mod.Asm" / "a.cs").write_text("code\n")
        (repo5 / "Pkg" / "index.json").write_text(
            '{"content": {"version": "1.0", "module": "Mod.Asm"}}\n')
        declare(repo5, skip=("scripts", ".git", "src", "notapackage"))
        off = module_version(hash_files(repo5 / "Pkg", repo5))

        declare(repo5, skip=("scripts", ".git", "src", "notapackage"), hash_module_sources=True)
        try:
            hash_files(repo5 / "Pkg", repo5)
            failures.append("hashModuleSources=true without scripts/project-closure.py must FAIL, "
                            "not fall back to the src-less hash")
        except SystemExit as ex:
            if "project-closure.py" not in str(ex):
                failures.append(f"the missing-closure error must name the script, said: {ex}")

        # An OLD project-closure.py — the shape MeshWeaver.SocialMedia ships, which predates the
        # module-owned/riding-siblings split (#1118) — must be refused for the same reason.
        (repo5 / "scripts" / "project-closure.py").write_text("def graph_of(root):\n    return {}\n")
        _CLOSURE_CACHE.pop(repo5.resolve(), None)
        try:
            hash_files(repo5 / "Pkg", repo5)
            failures.append("a project-closure.py missing module_owned/riding_siblings must FAIL")
        except SystemExit as ex:
            if "module_owned" not in str(ex):
                failures.append(f"the incompatible-closure error must name the API, said: {ex}")

        (repo5 / "scripts" / "project-closure.py").write_text(
            "def graph_of(root):\n    return {}\n"
            "def module_owned(root):\n    return set()\n"
            "def riding_siblings(root, proj, graph, owned):\n    return []\n")
        _CLOSURE_CACHE.pop(repo5.resolve(), None)
        on = module_version(hash_files(repo5 / "Pkg", repo5))
        if on == off:
            failures.append("hashModuleSources must CHANGE a mixed package's content hash — the "
                            "fixture does not reproduce the flip, so the default proves nothing")
        # 5c. A declared module that cannot be found FAILS (it used to hash nothing, silently), and a
        #     caller's `module_project_dir` resolves it at any depth (MeshWeaver.Plugins#4314).
        (repo5 / "Pkg" / "index.json").write_text('{"content": {"version": "1.0", "module": "Mod.Gone"}}\n')
        try:
            hash_files(repo5 / "Pkg", repo5)
            failures.append("a declared module with no src/<module>/ must FAIL, not hash nothing")
        except SystemExit as ex:
            if "Mod.Gone" not in str(ex):
                failures.append(f"the missing-module error must name the module, said: {ex}")
        (repo5 / "Pkg" / "index.json").write_text('{"content": {"version": "1.0", "module": "Mod.Asm"}}\n')
        nested = repo5 / "src" / "cluster" / "Mod.Asm"
        (repo5 / "src" / "Mod.Asm").rename(repo5 / "src" / "cluster")
        (repo5 / "src" / "cluster").rename(repo5 / "src" / "_c")
        nested.parent.mkdir(parents=True)
        (repo5 / "src" / "_c").rename(nested)
        resolver_closure = (
            "def graph_of(root):\n    return {}\n"
            "def module_owned(root):\n    return set()\n"
            "def riding_siblings(root, proj, graph, owned):\n    return []\n"
            "class ProjectLayoutError(Exception): pass\n"
            "def module_project_dir(root, name, required=True):\n"
            "    hits = sorted(str(p.parent.relative_to(root)) for p in root.glob('src/**/' + name + '/a.cs'))\n"
            "    if hits: return hits[0]\n"
            "    if required: raise ProjectLayoutError(f'has no project under src/ ({name})')\n"
            "    return None\n")
        # NEGATIVE CONTROL: without the resolver the flat src/Mod.Asm is gone — that is a failure now.
        _CLOSURE_CACHE.pop(repo5.resolve(), None)
        try:
            hash_files(repo5 / "Pkg", repo5)
            failures.append("a nested module with no resolver must FAIL on the flat path, not hash nothing")
        except SystemExit:
            pass
        (repo5 / "scripts" / "project-closure.py").write_text(resolver_closure)
        _CLOSURE_CACHE.pop(repo5.resolve(), None)
        try:
            if module_version(hash_files(repo5 / "Pkg", repo5)) == off:
                failures.append("a nested module resolved by module_project_dir must be hashed into the version")
        except SystemExit as ex:
            failures.append(f"a nested module resolved by module_project_dir must hash, said: {ex}")
        (repo5 / "Pkg" / "index.json").write_text('{"content": {"version": "1.0", "module": "Mod.Gone"}}\n')
        try:
            hash_files(repo5 / "Pkg", repo5)
            failures.append("the resolver's refusal of a missing module must FAIL the hash")
        except SystemExit as ex:
            if "Mod.Gone" not in str(ex):
                failures.append(f"the resolver's refusal must name the module, said: {ex}")
        (repo5 / "Pkg" / "index.json").write_text('{"content": {"version": "1.0", "module": "Mod.Asm"}}\n')
        _CLOSURE_CACHE.pop(repo5.resolve(), None)

        # 5d. builderInputs (#7184): the same sources with a changed builder input get a new content
        #     hash, unchanged inputs keep it, and a package with no module is not touched by them.
        def with_builder(*inputs):
            declare(repo5, skip=("scripts", ".git", "src", "notapackage"), hash_module_sources=True)
            path5 = repo5 / "scripts" / CONFIG_NAME
            path5.write_text(json.dumps({**json.loads(path5.read_text()), "builderInputs": list(inputs)}) + "\n")
            _CONFIG_CACHE.pop(repo5.resolve(), None)

        shelf5 = repo5 / "src" / "Shelf"
        shelf5.mkdir()
        (shelf5 / "Shelf.csproj").write_text("one\n")
        (repo5 / "src" / "pins.props").write_text("one\n")
        (repo5 / "Plain").mkdir(exist_ok=True)
        (repo5 / "Plain" / "index.json").write_text('{"content": {"version": "1.0"}}\n')
        with_builder()
        undeclared = module_version(hash_files(repo5 / "Pkg", repo5))
        plain = module_version(hash_files(repo5 / "Plain", repo5))
        with_builder("src/Shelf", "src/pins.props")
        first = module_version(hash_files(repo5 / "Pkg", repo5))
        if first == undeclared:
            failures.append("builderInputs must be part of a mixed package's content hash")
        if module_version(hash_files(repo5 / "Pkg", repo5)) != first:
            failures.append("unchanged sources and builder inputs must keep the content hash")
        for changed in (shelf5 / "Shelf.csproj", repo5 / "src" / "pins.props"):
            changed.write_text("two\n")
            if module_version(hash_files(repo5 / "Pkg", repo5)) == first:
                failures.append(f"a changed builder input ({changed.name}) must move the content hash — "
                                "else the rebuilt bundle is republished under the old number")
            if changed.relative_to(repo5).as_posix() not in hashed_paths(repo5):
                failures.append(f"hashed_paths must list the builder input {changed.name}")
            changed.write_text("one\n")
        if module_version(hash_files(repo5 / "Plain", repo5)) != plain:
            failures.append("a package with no module must not move with the builder's inputs")
        with_builder("src/Gone")
        try:
            hash_files(repo5 / "Pkg", repo5)
            failures.append("a builderInputs entry that is not in the tree must FAIL, not hash nothing")
        except SystemExit as ex:
            if "src/Gone" not in str(ex):
                failures.append(f"the missing-builder-input error must name the entry, said: {ex}")
        path5 = repo5 / "scripts" / CONFIG_NAME
        for bad, why in (({"builderInputs": ["src/Shelf"], "hashModuleSources": False}, "without hashModuleSources"),
                         ({"builderInputs": "src/Shelf", "hashModuleSources": True}, "that is not a list"),
                         ({"builderInputs": ["../out"], "hashModuleSources": True}, "outside the repo")):
            path5.write_text(json.dumps({"skip": ["src"], **bad}) + "\n")
            _CONFIG_CACHE.pop(repo5.resolve(), None)
            try:
                config(repo5)
                failures.append(f"builderInputs {why} must FAIL")
            except SystemExit:
                pass

        # …and the default really is the pre-centralization behaviour: with the flag off, the
        # src/ tree is not in the hash even though project-closure.py is now right there.
        declare(repo5, skip=("scripts", ".git", "src", "notapackage"))
        if module_version(hash_files(repo5 / "Pkg", repo5)) != off:
            failures.append("hashModuleSources=false must hash exactly what a vendored copy hashed "
                            "— a satellite adopting this script must not have its versions move")

        # 3. nothing unmerged → a no-op that does not claim to have resolved anything
        repo3 = tmp / "clean"
        repo3.mkdir()
        g(repo3.parent, "init", "-q", "-b", "main", str(repo3))
        g(repo3, "config", "user.email", "t@example.com")
        g(repo3, "config", "user.name", "t")
        declare(repo3)
        # COMMITTED, not just written: --resolve refuses a tree with loose paths, and an untracked
        # config would make this case pass for the wrong reason.
        g(repo3, "add", "-A")
        g(repo3, "commit", "-qm", "declare")
        rc = resolve_conflicts(repo3, fetch=False, regenerate=lambda: 0)
        if rc != 0:
            failures.append(f"a clean tree should be a no-op, got exit {rc}")

        # 6. 🚨 #4781: a CONTENT change in a checkout that cannot account for the committed version
        #    must REFUSE, never rewrite the number down. The fixture is the one the old guard did
        #    not cover — NO git remote at all, so nothing can be verified and a release published
        #    elsewhere is invisible by construction — and a committed version ABOVE anything
        #    derivable here. Measured on the code before this case: `v1.2.1` became `v1.2.0`, at
        #    exit 0, with no line saying so.
        repo6 = tmp / "no-remote-ahead"
        (repo6 / "Mod").mkdir(parents=True)
        g(tmp, "init", "-q", "-b", "main", str(repo6))
        g(repo6, "config", "user.email", "t@example.com")
        g(repo6, "config", "user.name", "t")
        declare(repo6)
        (repo6 / "Mod" / "index.json").write_text('{"content": {"version": "1.2"}}\n')

        def commit6(src: str, version: str, tag: str | None = None) -> None:
            (repo6 / "Mod" / "src.cs").write_text(src)
            files = hash_files(repo6 / "Mod", repo6)
            (repo6 / "Mod" / "manifest.lock").write_text(serialize({
                "schema": SCHEMA, "module": "Mod", "moduleVersion": module_version(files),
                "version": version, "sourceCommit": None, "files": files}))
            g(repo6, "add", "-A")
            g(repo6, "commit", "-qm", version)
            if tag:
                g(repo6, "tag", tag)

        def committed_version() -> str | None:
            return (read_existing(repo6 / "Mod" / "manifest.lock") or {}).get("version")

        # 1.2.0 is released and tagged, so the highest derivable patch here is 1.2.1…
        commit6("one\n", "1.2.0", "Mod/v1.2.0")
        if g(repo6, "remote").strip():
            failures.append("the no-remote fixture has a remote — it would not exercise #4781")
        # …and the committed number is 1.2.5, ABOVE anything this checkout can account for. With no
        # remote nothing proved the tag set complete, so 1.2.1–1.2.5 may well be published elsewhere.
        commit6("one\n", "1.2.5")
        def run_generate(root: Path) -> tuple[int, str]:
            """`generate` plus everything it printed — the refusal's WORDS are the deliverable here,
            and the two cases below must not be able to speak each other's remedy."""
            import contextlib
            import io as _io
            buffer = _io.StringIO()
            with contextlib.redirect_stdout(buffer):
                code = generate(root, fetch=False)
            printed = buffer.getvalue()
            print(printed, end="")
            return code, printed

        # The defect arm: a content change makes the lock stale, so it MUST be rewritten — and the
        # version is the field that must not move backwards while it is.
        (repo6 / "Mod" / "src.cs").write_text("two\n")
        rc6, said6 = run_generate(repo6)
        if "NO git remote" not in said6:
            failures.append("the no-remote refusal must say the checkout has NO git remote and send "
                            "the reader to where the tags are — it must NOT tell them to correct the "
                            f"committed version from here; said: {said6!r}")
        if "Re-fetching tags cannot change this result" in said6:
            failures.append("the no-remote refusal spoke the REMOTE arm's remedy — there is no "
                            "remote to have verified anything against")
        if rc6 == 0:
            failures.append("a content change whose derived version is BELOW the committed one must "
                            "REFUSE (exit 1), not report success (#4781)")
        if committed_version() != "1.2.5":
            failures.append(f"#4781: the committed version was rewritten DOWN to "
                            f"{committed_version()!r} — a published version describes exactly one "
                            f"tree forever, so the generator must never re-issue a lower number")
        # The control — without it this case would pass on a generator that refuses everything. Same
        # fixture, same shape of content change, with the committed number no longer above what is
        # derivable: the rewrite must go through and the version must move FORWARD to 1.2.1.
        g(repo6, "checkout", "-q", "--", "Mod/src.cs")
        commit6("one\n", "1.2.0")
        (repo6 / "Mod" / "src.cs").write_text("three\n")
        rc6b, _ = run_generate(repo6)
        if rc6b != 0:
            failures.append(f"a content change with nothing committed above the derivable set must "
                            f"be written, got exit {rc6b} — the refusal above would then be "
                            f"unconditional and prove nothing")
        elif committed_version() != "1.2.1":
            failures.append(f"the control arm must move the version FORWARD to 1.2.1, got "
                            f"{committed_version()!r}")

        # 7. 🚨 …AND THE SAME REFUSAL WITH A REMOTE SAYS THE OPPOSITE THING (Copilot's review of
        #    #4917). `derivation_inputs` has already PROVEN the tag set and the trunk baseline
        #    current against the remote — it refuses before reaching the comparison if it could not —
        #    so nothing is missing and "fetch the tags" is a remedy that cannot change the result.
        #    The committed number is one no witness justifies: hand-edited or orphaned. Two arms of
        #    one comparison with opposite remedies, which is why the message is split and asserted.
        origin7 = tmp / "origin7.git"
        g(tmp, "init", "-q", "--bare", "-b", "main", str(origin7))
        repo7 = tmp / "remote-ahead"
        (repo7 / "Mod").mkdir(parents=True)
        g(tmp, "init", "-q", "-b", "main", str(repo7))
        g(repo7, "config", "user.email", "t@example.com")
        g(repo7, "config", "user.name", "t")
        g(repo7, "remote", "add", "origin", str(origin7))
        declare(repo7)
        (repo7 / "Mod" / "index.json").write_text('{"content": {"version": "1.0"}}\n')

        def commit7(src: str, version: str, tag: str | None = None) -> None:
            (repo7 / "Mod" / "src.cs").write_text(src)
            files = hash_files(repo7 / "Mod", repo7)
            (repo7 / "Mod" / "manifest.lock").write_text(serialize({
                "schema": SCHEMA, "module": "Mod", "moduleVersion": module_version(files),
                "version": version, "sourceCommit": None, "files": files}))
            g(repo7, "add", "-A")
            g(repo7, "commit", "-qm", version)
            if tag:
                g(repo7, "tag", tag)

        commit7("one\n", "1.0.0", "Mod/v1.0.0")
        commit7("two\n", "1.0.1", "Mod/v1.0.1")
        g(repo7, "push", "-q", "origin", "main", "--tags")
        # Everything published and verifiable; the committed number is nonetheless 1.0.9.
        commit7("two\n", "1.0.9")
        (repo7 / "Mod" / "src.cs").write_text("three\n")
        rc7, said7 = run_generate(repo7)
        if rc7 == 0:
            failures.append("a committed version above every VERIFIED witness must refuse, not be "
                            "rewritten down (#4917 review)")
        if "NOTHING is missing" not in said7 or "hand-edited or orphaned" not in said7:
            failures.append("the remote refusal must say the witnesses were VERIFIED and nothing is "
                            f"missing — a hand-edited or orphaned number; said: {said7!r}")
        if "run the generator where the published tags are" in said7:
            failures.append("the remote refusal spoke the NO-REMOTE arm's remedy — the tags are "
                            "right here and were verified, so sending the reader elsewhere is wrong")
        if (read_existing(repo7 / "Mod" / "manifest.lock") or {}).get("version") != "1.0.9":
            failures.append("the remote arm rewrote the committed version — refusing means refusing")

        # 8. 🚨 #4774: the ENUMERATION is the rule, not the declared skip set — and it is exported.
        #
        # `plugin_dirs` drops dot-directories on top of the declared `skip`, so a repo's SECOND
        # enumerator (`validate-repos.py`) can declare the identical SKIP and still walk a
        # directory this one skips. `check-skip-sets.py` compares the two DECLARATIONS and is
        # therefore blind to it by construction. `--list-packages` is what a caller compares
        # against instead, so the assertions below are on the EFFECTIVE answer.
        #
        # 🚨 Both directions, and a POSITIVE denominator: an assertion that `.example-check` is
        # absent is satisfied by an enumeration that found nothing at all, so the real packages
        # are asserted PRESENT in the same breath — and `Skipped` proves the declared half is
        # still being applied, so the case cannot pass on the dot rule alone.
        import contextlib
        import io as _io

        repo8 = tmp / "enumeration"
        for d in ("Alpha", "Beta", "Skipped", ".example-check", ".platform-scripts"):
            (repo8 / d).mkdir(parents=True)
        (repo8 / "Alpha" / "index.json").write_text("{}\n")
        (repo8 / "Beta" / "index.json").write_text("{}\n")
        (repo8 / ".example-check" / "index.json").write_text("{}\n")
        declare(repo8, skip=("scripts", "Skipped", ".git"))

        enumerated = [d.name for d in plugin_dirs(repo8)]
        if enumerated != ["Alpha", "Beta"]:
            failures.append(
                "plugin_dirs must enumerate exactly the real packages — an UNDECLARED "
                "dot-directory is never one, and a DECLARED skip is still skipped; "
                f"got {enumerated}")

        exported = _io.StringIO()
        with contextlib.redirect_stdout(exported):
            rc8 = list_packages(repo8)
        listed = exported.getvalue().split()
        if rc8 != 0:
            failures.append(f"--list-packages must exit 0 on a readable tree, got {rc8}")
        if listed != enumerated:
            failures.append(
                "--list-packages must print the SAME enumeration plugin_dirs returns, one name "
                f"per line and nothing else — a caller diffs this; enumerated {enumerated}, "
                f"printed {listed}")

        failures.extend(_self_test_main_owned(tmp / "main-owned"))
        failures.extend(_self_test_removed_package(tmp / "removed-package"))
        failures.extend(_self_test_published_tag_wins(tmp / "tag-wins"))
        failures.extend(_self_test_published_before_first_lock(tmp / "published-before-lock"))

    if failures:
        print("✗ gen-manifests self-test:")
        for f in failures:
            print(f"  - {f}")
        return 1
    print("✓ gen-manifests self-test: --resolve regenerates a lock-only conflict, ALSO stages a "
          "non-conflicted lock the regeneration moved, REFUSES a half-merged tree and an unstaged "
          "edit, ignores local build outputs in package hashes, no-ops on a clean one, an older "
          "trunk commit derives against ITSELF (#1426), a "
          "content change whose derived version is BELOW the committed one REFUSES rather than "
          "downgrading it while the same change with nothing committed above the derivable set "
          "still moves FORWARD (#4781) — with the remedy split, since a VERIFIED remote means the "
          "committed number is hand-edited and NO remote means a release is invisible, and each "
          "arm is asserted not to speak the other's, and the per-repo config is REQUIRED — a missing one, a "
          "typo'd key and an unusable project-closure.py each fail rather than defaulting, and "
          "--list-packages exports the EFFECTIVE enumeration (an undeclared dot-directory is not a "
          "package, a declared skip still is not, and the two real ones are), and a trunk lock "
          "that re-claims a PUBLISHED number for other content bumps past the tag instead of "
          "vouching for itself, and a removed package's leftover lock and witness are deleted by "
          "--settle, accepted by the settlement validator and deletable by the removal PR (#9075)")
    return 0


def _self_test_published_tag_wins(repo: Path) -> list[str]:
    """A trunk lock that claims a TAGGED number for a different tree must derive the NEXT number.

    The shape MeshWeaver.Education main reached on 2026-10-06: `AgenticBusiness/v1.3.6` was tagged
    for content A; a second merge, validated against a main without that lock, also committed
    1.3.6, for content B. Both witnesses then sat on patch 6, the trunk one recorded B, and "either
    witness recorded this hash" answered 1.3.6 — while tag-modules refused to re-cut v1.3.6.
    """
    failures: list[str] = []

    def g(*args: str) -> str:
        return subprocess.run(["git", "-C", str(repo), *args], capture_output=True,
                              text=True, check=False).stdout

    (repo / "Mod").mkdir(parents=True)
    g("init", "-q", "-b", "main")
    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    (repo / "Mod" / "index.json").write_text('{"content": {"version": "1.3"}}\n')
    (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "A", "version": "1.3.6"}\n')
    g("add", "-A")
    g("commit", "-qm", "release 1.3.6 = A")
    g("tag", "-a", "Mod/v1.3.6", "-m", "Mod 1.3.6 (content A)")
    (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "B", "version": "1.3.6"}\n')
    g("commit", "-qam", "a second merge re-claims 1.3.6 for B")

    plugin = repo / "Mod"
    for name, content, want in [("the re-claimed tree B (the defect)", "B", "1.3.7"),
                                ("the tagged tree A", "A", "1.3.6"),
                                ("a third tree C", "C", "1.3.7")]:
        got, basis = derive_release(repo, plugin, content, trunk="main")
        if got != want:
            failures.append(f"published tag wins — {name}: expected {want}, derived {got} ({basis})")

    # The trunk-only path is unchanged: with no tag yet at the trunk's number, the trunk's own
    # record still means "already released" (the window between a merge and its tag job).
    (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "D", "version": "1.3.7"}\n')
    g("commit", "-qam", "trunk takes 1.3.7 = D, not tagged yet")
    for name, content, want in [("the trunk's own tree D", "D", "1.3.7"),
                                ("another tree E", "E", "1.3.8")]:
        got, basis = derive_release(repo, plugin, content, trunk="main")
        if got != want:
            failures.append(f"trunk-only window — {name}: expected {want}, derived {got} ({basis})")
    failures.extend(_self_test_first_claim_tag(repo.parent / "first-claim"))
    failures.extend(_self_test_two_lines(repo.parent / "two-lines"))
    return failures


def _self_test_two_lines(repo: Path) -> list[str]:
    """Two delivery lines share ONE tag namespace — and each settles on its own trunk.

    The shape MeshWeaver.Plugins reached after the v3/v4 split (#5638): `main` cut tags in a series
    after `main3` forked, so a `main3` tree reaches neither them nor `main`'s locks, and `main3`'s
    own tags are reachable from no `main` commit. Every assertion carries its negative control.
    """
    failures: list[str] = []

    def g(*args: str) -> str:
        return subprocess.run(["git", "-C", str(repo), *args], capture_output=True,
                              text=True, check=False).stdout.strip()

    (repo / "Mod").mkdir(parents=True)
    g("init", "-q", "-b", "main")
    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    (repo / "Mod" / "index.json").write_text('{"content": {"version": "1.3"}}\n')
    (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "A", "version": "1.3.0"}\n')
    g("add", "-A")
    g("commit", "-qm", "1.3.0 = A")
    g("tag", "-a", "Mod/v1.3.0", "-m", "Mod 1.3.0 (content A)")
    fork = g("rev-parse", "HEAD")
    g("commit", "-q", "--allow-empty", "-m", "main moves on")
    older_main = g("rev-parse", "HEAD")
    g("commit", "-q", "--allow-empty", "-m", "main releases B")
    g("tag", "-a", "Mod/v1.3.2", "-m", "Mod 1.3.2 (content B)")
    main_tip = g("rev-parse", "HEAD")
    g("checkout", "-q", "-b", "main3", fork)
    (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "C", "version": "1.3.1"}\n')
    g("commit", "-qam", "main3 releases 1.3.1 = C")
    g("tag", "-a", "Mod/v1.3.1", "-m", "Mod 1.3.1 (content C)")
    main3_tip = g("rev-parse", "HEAD")
    # A third line forked AT main's current tip: its commits DESCEND from that tip, so "descends from
    # as_of" would hide its tag from main's own derivation (review of MeshWeaver#8404).
    g("checkout", "-q", "-b", "main5", main_tip)
    g("commit", "-q", "--allow-empty", "-m", "main5 releases E")
    g("tag", "-a", "Mod/v1.3.4", "-m", "Mod 1.3.4 (content E)")
    g("checkout", "-q", "main3")

    def patches(as_of: str | None, tip: str | None) -> list[int]:
        _LINE_TIPS.pop(str(repo.resolve()), None)
        if tip:
            _record_line_tip(repo, tip)
        return [p for p, _ in released_versions(repo, "Mod", 1, 3, as_of)]

    for name, as_of, tip, want in [
            ("main3's tip sees main's later tags", main3_tip, main3_tip, [4, 2, 1, 0]),
            ("main's tip sees main3's tag AND the tag of a line forked at that very tip", main_tip, main_tip,
             [4, 2, 1, 0]),
            ("no as_of reads every tag", None, None, [4, 2, 1, 0]),
            # #1426 kept: an older main commit does not read main's LATER tag — and still reads the
            # other lines' tags, which are not its own line's history.
            ("an older main commit skips main's later tag, and only that", older_main, main_tip, [4, 1, 0]),
            ("no recorded tip leaves nothing out (it can only derive higher)", older_main, None, [4, 2, 1, 0])]:
        got = patches(as_of, tip)
        if got != want:
            failures.append(f"two lines — {name}: expected patches {want}, got {got}")
    _LINE_TIPS.pop(str(repo.resolve()), None)
    _record_line_tip(repo, main3_tip)
    plugin = repo / "Mod"
    got, basis = derive_release(repo, plugin, "D", trunk="main3")
    if got != "1.3.5":
        failures.append(f"two lines — a new main3 tree must derive past every line's tags: expected 1.3.5, "
                        f"derived {got} ({basis}); 'reachable only' would hand out a taken number again")
    got, basis = derive_release(repo, plugin, "E", trunk="main3")
    if got != "1.3.4":
        failures.append(f"two lines — the released tree E (NEGATIVE CONTROL: the top tag decides): "
                        f"expected 1.3.4, derived {got} ({basis})")
    # main3's own released tree C, untouched on its line while other lines tagged past it: its lock
    # and its tag agree, so it keeps 1.3.1 — never a second number for one tree (review of #8405).
    got, basis = derive_release(repo, plugin, "C", trunk="main3")
    if got != "1.3.1":
        failures.append(f"two lines — main3's unchanged tree C keeps its own number: expected 1.3.1, "
                        f"derived {got} ({basis})")
    _LINE_TIPS.pop(str(repo.resolve()), None)

    # A NAMED trunk the remote does not carry is an error, never "nothing published" (review of #8404).
    remote = repo.parent / "two-lines-remote.git"
    subprocess.run(["git", "clone", "-q", "--bare", str(repo), str(remote)], capture_output=True, check=False)
    g("remote", "add", "origin", str(remote))
    saved_trunk = os.environ.pop(LOCK_TRUNK_ENV, None)
    try:
        os.environ[LOCK_TRUNK_ENV] = "main3"
        trunk, errors = _trunk_commit(repo, "origin", fetch=False)
        if errors or not trunk:
            failures.append(f"two lines — an existing named line resolves (NEGATIVE CONTROL): {trunk} {errors}")
        os.environ[LOCK_TRUNK_ENV] = "no-such-line"
        trunk, errors = _trunk_commit(repo, "origin", fetch=False)
        if trunk is not None or not errors or "does not exist" not in errors[0]:
            failures.append(f"two lines — a named line the remote lacks must be an ERROR, got {trunk} {errors}")
    finally:
        os.environ.pop(LOCK_TRUNK_ENV, None)
        if saved_trunk is not None:
            os.environ[LOCK_TRUNK_ENV] = saved_trunk
        _LINE_TIPS.pop(str(repo.resolve()), None)

    # The settle pull request of each line, and nothing crossing lines.
    event = repo.parent / "two-lines-event.json"
    saved = {k: os.environ.pop(k) for k in _SELF_TEST_ENV_ISOLATED if k in os.environ}
    try:
        os.environ["GITHUB_REPOSITORY"] = "o/r"
        for head, base, want in [("ci/settle-manifest-locks", "main", True),
                                 ("ci/settle-manifest-locks-main3", "main3", True),
                                 ("ci/settle-manifest-locks", "main3", False),
                                 ("ci/settle-manifest-locks-main3", "main", False),
                                 ("feature/x", "main3", False)]:
            r = {"full_name": "o/r"}
            event.write_text(json.dumps({
                "repository": {"full_name": "o/r", "default_branch": "main"},
                "pull_request": {"head": {"ref": head, "repo": r}, "base": {"ref": base, "repo": r},
                                 "user": {"login": SETTLEMENT_PR_AUTHOR}}}))
            os.environ["GITHUB_EVENT_NAME"] = "pull_request"
            os.environ["GITHUB_EVENT_PATH"] = str(event)
            os.environ["GITHUB_BASE_REF"] = base
            if is_manifest_lock_settlement_pr() is not want:
                failures.append(f"two lines — {head} into {base}: settlement PR should be {want}")
            if want:
                # Fail closed: the same event without the repository's default branch is no settle.
                event.write_text(json.dumps({
                    "repository": {"full_name": "o/r"},
                    "pull_request": {"head": {"ref": head, "repo": r}, "base": {"ref": base, "repo": r},
                                     "user": {"login": SETTLEMENT_PR_AUTHOR}}}))
                if is_manifest_lock_settlement_pr():
                    failures.append(f"two lines — {head} into {base} with NO default_branch must not be a "
                                    f"settlement PR (never a guessed main)")
                event.write_text(json.dumps({
                    "repository": {"full_name": "o/r", "default_branch": "main"},
                    "pull_request": {"head": {"ref": head, "repo": r}, "base": {"ref": base, "repo": r},
                                     "user": {"login": SETTLEMENT_PR_AUTHOR}}}))
            trunk = _trunk_branch()
            if trunk != (base if want else None):
                failures.append(f"two lines — {head} into {base}: trunk should be "
                                f"{base if want else None}, got {trunk}")
        for k in ("GITHUB_EVENT_PATH", "GITHUB_BASE_REF"):
            os.environ.pop(k, None)
        os.environ["GITHUB_EVENT_NAME"] = "push"
        os.environ["GITHUB_REF"] = "refs/heads/main3"
        if _trunk_branch() != "main3":
            failures.append(f"two lines — a push to main3 derives against main3, got {_trunk_branch()}")
        os.environ["GITHUB_REF"] = "refs/tags/Mod/v1.3.1"
        if _trunk_branch() is not None:
            failures.append("two lines — a tag push names no trunk (NEGATIVE CONTROL)")
        os.environ[LOCK_TRUNK_ENV] = "main3"
        if _trunk_branch() != "main3":
            failures.append(f"two lines — {LOCK_TRUNK_ENV} names the trunk, got {_trunk_branch()}")
    finally:
        for k in _SELF_TEST_ENV_ISOLATED:
            os.environ.pop(k, None)
        os.environ.update(saved)
    return failures


def _self_test_first_claim_tag(repo: Path) -> list[str]:
    """A tag cut at an UNSETTLED commit is read by its annotation, not by that commit's lock.

    The shape MeshWeaver.Plugins main reached on 2026-11-09: `AI/v1.51.5` was cut (first claim,
    #5205) at the feature merge whose committed lock still said 1.51.4; the settle PR then
    committed 1.51.5 for the tagged content, and `--check-versions` demanded 1.51.6 for it.
    """
    failures: list[str] = []

    def g(*args: str) -> str:
        return subprocess.run(["git", "-C", str(repo), *args], capture_output=True,
                              text=True, check=False).stdout

    (repo / "Mod").mkdir(parents=True)
    g("init", "-q", "-b", "main")
    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    (repo / "Mod" / "index.json").write_text('{"content": {"version": "1.51"}}\n')
    (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "P4", "version": "1.51.4"}\n')
    g("add", "-A")
    g("commit", "-qm", "settled 1.51.4 = P4")
    (repo / "Mod" / "src.cs").write_text("feature\n")
    g("add", "-A")
    g("commit", "-qm", "feature merge moves Mod to content N; its lock still says 1.51.4 = P4")
    g("tag", "-a", "Mod/v1.51.5", "-m", "Mod 1.51.5 (content N)")
    (repo / "Mod" / "manifest.lock").write_text('{"moduleVersion": "N", "version": "1.51.5"}\n')
    g("commit", "-qam", "settle: 1.51.5 = N")

    plugin = repo / "Mod"
    for name, content, want in [("the tagged tree N on the settled trunk (the defect)", "N", "1.51.5"),
                                ("a further change M", "M", "1.51.6"),
                                ("the pre-feature tree P4 (NEGATIVE CONTROL)", "P4", "1.51.6")]:
        got, basis = derive_release(repo, plugin, content, trunk="main")
        if got != want:
            failures.append(f"first-claim tag — {name}: expected {want}, derived {got} ({basis})")

    # The fallback still holds: an UN-annotated (lightweight) tag is read by its committed lock —
    # even when the COMMIT it points at carries a `(content …)` line (%(contents) would return it).
    g("commit", "-q", "--allow-empty", "-m", "settle: Mod 1.51.5 (content X)")
    g("tag", "Mod/v1.51.6", "HEAD")
    for name, content, want in [("lightweight tag, its lock's tree N", "N", "1.51.6"),
                                ("lightweight tag, another tree M", "M", "1.51.7")]:
        got, basis = derive_release(repo, plugin, content, trunk="main")
        if got != want:
            failures.append(f"lightweight-tag fallback — {name}: expected {want}, derived {got} ({basis})")
    return failures


def _self_test_main_owned(repo: Path) -> list[str]:
    """`lockOwner: main` end to end in a throwaway repo — every assertion has a negative control."""
    import contextlib
    import io as _io
    failures: list[str] = []

    def g(*args: str) -> subprocess.CompletedProcess:
        return subprocess.run(["git", "-C", str(repo), *args], capture_output=True, text=True)

    def quiet(fn, *a, **kw):
        with contextlib.redirect_stdout(_io.StringIO()):
            return fn(*a, **kw)

    def lock_text() -> str:
        return (repo / "Mod" / "manifest.lock").read_text(encoding="utf-8")

    def declare(owner: str) -> None:
        (repo / "scripts").mkdir(parents=True, exist_ok=True)
        (repo / "scripts" / CONFIG_NAME).write_text(json.dumps(
            {"skip": ["scripts"], "hashModuleSources": False, "lockOwner": owner}) + "\n")
        _CONFIG_CACHE.pop(repo.resolve(), None)

    (repo / "Mod").mkdir(parents=True)
    subprocess.run(["git", "init", "-q", "-b", "main", str(repo)], capture_output=True)
    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    declare(LOCK_OWNER_MAIN)
    (repo / "Mod" / "index.json").write_text('{"content": {"version": "1.2"}}\n')
    (repo / "Mod" / "src.cs").write_text("base\n")
    g("add", "-A")
    g("commit", "-qm", "base")

    # A. --settle is the one writer: no remote ⇒ tags-only derivation ⇒ the series' .0.
    if quiet(settle, repo, False) != 0:
        failures.append("main-owned: --settle must write and verify the base tree's lock")
    settled = read_existing(repo / "Mod" / "manifest.lock") or {}
    if settled.get("version") != "1.2.0":
        failures.append(f"main-owned: a new module settles at the series' .0, got {settled.get('version')}")
    g("add", "-A")
    g("commit", "-qm", "settle")
    base = g("rev-parse", "HEAD").stdout.strip()

    # B. The bare generator writes NOTHING a commit could sweep up (the post-merge hook's path)…
    (repo / "Mod" / "src.cs").write_text("feature\n")
    before = lock_text()
    quiet(generate, repo, False)
    if lock_text() != before:
        failures.append("main-owned: the bare generator rewrote a lock — a PR would commit it")
    # …and the negative control: the same call on a BRANCH-owned repo does write.
    declare(LOCK_OWNER_BRANCH)
    quiet(generate, repo, False)
    if lock_text() == before:
        failures.append("control: a branch-owned bare generate must rewrite the stale lock — "
                        "otherwise the main-owned no-op above proves nothing")
    (repo / "Mod" / "manifest.lock").write_text(before, encoding="utf-8")
    declare(LOCK_OWNER_MAIN)

    # C. --materialize: stale content ⇒ patch+1, written, network-free; settled tree ⇒ byte no-op.
    quiet(materialize, repo)
    mat = read_existing(repo / "Mod" / "manifest.lock") or {}
    if mat.get("version") != "1.2.1" or mat.get("moduleVersion") == settled.get("moduleVersion"):
        failures.append(f"main-owned: a content change must materialize 1.2.1 with a new hash, got {mat}")
    again = lock_text()
    quiet(materialize, repo)
    if lock_text() != again:
        failures.append("main-owned: materializing an already-materialized tree must be a byte no-op")
    # A new series starts at .0; an unchanged tree keeps its number.
    plugin = repo / "Mod"
    if materialized_version(plugin, str(settled.get("moduleVersion")), settled) != "1.2.0":
        failures.append("main-owned: an unchanged tree must keep the committed version")
    (repo / "Mod" / "index.json").write_text('{"content": {"version": "1.3"}}\n')
    if materialized_version(plugin, "x", settled) != "1.3.0":
        failures.append("main-owned: a newly declared series must materialize at .0")
    (repo / "Mod" / "index.json").write_text('{"content": {"version": "1.2"}}\n')

    # D. --check on a pull request: the lock diff must be empty. First the clean branch…
    (repo / "Mod" / "manifest.lock").write_text(before, encoding="utf-8")
    g("checkout", "-qb", "feature")
    g("commit", "-qam", "feature: source only")
    if check_untouched(repo, base):
        failures.append("main-owned: a source-only pull request must pass the untouched check")
    if check_main_owned(repo):
        failures.append("main-owned: a STALE but well-formed lock is the expected unsettled state, "
                        f"not an error: {check_main_owned(repo)}")
    # …then the legacy shape: a branch that committed a lock.
    quiet(materialize, repo)
    g("commit", "-qam", "feature: legacy lock commit")
    touched = check_untouched(repo, base)
    if not touched or "Mod/manifest.lock" not in touched[0]:
        failures.append(f"main-owned: a committed lock change must be named, got {touched}")
    # The explicit base reaches the same verdict through the CLI's resolver.
    os.environ["MW_LOCK_BASE"] = base
    try:
        resolved, why = _lock_base(repo)
    finally:
        os.environ.pop("MW_LOCK_BASE", None)
    if resolved != base or why:
        failures.append(f"main-owned: MW_LOCK_BASE must resolve to the base commit, got {resolved} / {why}")

    # D2. The reserved App-authored PR is the sole exception: it must be lock-only, current with
    # main, and byte-for-byte what --settle generates. The same locks from a human or a stale base
    # remain red.
    settlement_repo = repo.parent / "settlement-pr"
    settlement_remote = repo.parent / "settlement-remote.git"
    settlement_repo.mkdir()
    subprocess.run(["git", "init", "-q", "-b", "main", str(settlement_repo)], capture_output=True)
    def sg(*args: str) -> subprocess.CompletedProcess:
        return subprocess.run(["git", "-C", str(settlement_repo), *args],
                              capture_output=True, text=True)
    sg("config", "user.email", "t@example.com")
    sg("config", "user.name", "t")
    (settlement_repo / "scripts").mkdir()
    (settlement_repo / "scripts" / CONFIG_NAME).write_text(json.dumps(
        {"skip": ["scripts"], "hashModuleSources": False, "lockOwner": LOCK_OWNER_MAIN}) + "\n")
    _CONFIG_CACHE.pop(settlement_repo.resolve(), None)
    (settlement_repo / "Mod").mkdir()
    (settlement_repo / "Mod" / "index.json").write_text('{"content": {"version": "1.2"}}\n')
    (settlement_repo / "Mod" / "src.cs").write_text("base\n")
    quiet(settle, settlement_repo, False)
    sg("add", "-A")
    sg("commit", "-qm", "base: settled")
    (settlement_repo / "Mod" / "src.cs").write_text("main content\n")
    sg("commit", "-qam", "main: content awaiting settlement")
    settlement_base = sg("rev-parse", "HEAD").stdout.strip()
    subprocess.run(["git", "init", "-q", "--bare", str(settlement_remote)], capture_output=True)
    subprocess.run(["git", "-C", str(settlement_remote), "symbolic-ref", "HEAD", "refs/heads/main"],
                   capture_output=True)
    sg("remote", "add", "origin", str(settlement_remote))
    sg("push", "-qu", "origin", "main")
    sg("checkout", "-qb", SETTLEMENT_PR_BRANCH)
    quiet(settle, settlement_repo, False)
    sg("add", "-A")
    sg("commit", "-qm", "settle: main-owned locks")
    settled_good = sg("rev-parse", "HEAD").stdout.strip()   # the exact, uncorrupted settlement
    settlement_event_path = settlement_repo.parent / "event.json"
    settlement_event = {
        "repository": {"full_name": "Systemorph/MeshWeaver.Plugins", "default_branch": "main"},
        "pull_request": {
            "user": {"login": SETTLEMENT_PR_AUTHOR},
            "head": {"ref": SETTLEMENT_PR_BRANCH,
                     "repo": {"full_name": "Systemorph/MeshWeaver.Plugins"}},
            "base": {"ref": "main", "sha": settlement_base,
                     "repo": {"full_name": "Systemorph/MeshWeaver.Plugins"}},
        },
    }
    settlement_event_path.write_text(json.dumps(settlement_event), encoding="utf-8")
    old_env = {key: os.environ.get(key) for key in
               ("GITHUB_EVENT_NAME", "GITHUB_EVENT_PATH", "GITHUB_REPOSITORY", "MW_LOCK_BASE")}
    os.environ.update({
        "GITHUB_EVENT_NAME": "pull_request",
        "GITHUB_EVENT_PATH": str(settlement_event_path),
        "GITHUB_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
        "MW_LOCK_BASE": settlement_base,
    })
    try:
        if not is_manifest_lock_settlement_pr() or check_untouched(settlement_repo, settlement_base):
            failures.append("main-owned: a fresh, exact App settlement PR must pass")
        if sg("status", "--porcelain").stdout.strip():
            failures.append("main-owned: verifying an exact settlement PR must not modify its locks")

        settlement_event["pull_request"]["user"]["login"] = "rbuergi"
        settlement_event_path.write_text(json.dumps(settlement_event), encoding="utf-8")
        if is_manifest_lock_settlement_pr() or not check_untouched(settlement_repo, settlement_base):
            failures.append("control: the reserved settlement branch must not exempt a human PR")
        settlement_event["pull_request"]["user"]["login"] = SETTLEMENT_PR_AUTHOR
        settlement_event_path.write_text(json.dumps(settlement_event), encoding="utf-8")

        sg("checkout", "-qb", "settlement-with-extra-file")
        (settlement_repo / "README.md").write_text("not a generated lock\n")
        sg("add", "README.md")
        sg("commit", "-qm", "settlement: unexpected file")
        if not check_untouched(settlement_repo, settlement_base):
            failures.append("main-owned: the settlement PR must refuse any non-lock file")
        sg("checkout", "-q", SETTLEMENT_PR_BRANCH)

        bad_lock = read_existing(settlement_repo / "Mod" / "manifest.lock") or {}
        bad_lock["moduleVersion"] = "0000000000000000"
        (settlement_repo / "Mod" / "manifest.lock").write_text(serialize(bad_lock), encoding="utf-8")
        sg("commit", "-qam", "settlement: incorrect lock")
        if not any("differ from the locks generated" in error
                   for error in check_untouched(settlement_repo, settlement_base)):
            failures.append("main-owned: the settlement PR must refuse a lock that --settle would change")
        sg("checkout", "-qb", "settlement-with-deleted-lock")
        sg("rm", "-q", "Mod/manifest.lock")
        sg("commit", "-qm", "settlement: delete generated lock")
        if not any("differ from the locks generated" in error
                   for error in check_untouched(settlement_repo, settlement_base)):
            failures.append("main-owned: the settlement PR must refuse a deleted lock recreated as untracked")

        # A FLOOR STAMP RIDING THE SETTLE (policy floor-stamp-rides-the-settle): the witness and an
        # index.json whose only change is content.minMeshVersion are accepted beside the locks…
        sg("checkout", "-qb", "settlement-with-floor-stamp", settlement_base)
        (settlement_repo / "Mod" / "index.json").write_text(
            '{"content": {"minMeshVersion": "3.0.0-ci.42", "version": "1.2"}}\n')
        (settlement_repo / "Mod" / FLOOR_WITNESS).write_text('{"verifiedOn": "3.0.0-ci.42"}\n')
        quiet(settle, settlement_repo, False)
        sg("add", "-A")
        sg("commit", "-qm", "settle: locks and the floor stamp")
        stamped = check_untouched(settlement_repo, settlement_base)
        if stamped:
            failures.append(f"main-owned: a settlement carrying a floor stamp must pass, got {stamped}")
        # …and the NEGATIVE CONTROLS: any other index.json change is refused, even beside the floor…
        (settlement_repo / "Mod" / "index.json").write_text(
            '{"content": {"minMeshVersion": "3.0.0-ci.42", "version": "1.3"}}\n')
        quiet(settle, settlement_repo, False)
        sg("commit", "-qam", "settle: a version bump smuggled beside the floor")
        if not any("must change only existing package manifest.lock" in error
                   for error in check_untouched(settlement_repo, settlement_base)):
            failures.append("main-owned: the settlement PR must refuse an index.json change beyond the floor")
        # …a `false`→`0` edit beside the floor is refused (Python's `False == 0` must not decide it)…
        sg("checkout", "-qb", "settlement-floor-and-bool-to-number", settlement_base)
        (settlement_repo / "Mod" / "index.json").write_text(
            '{"content": {"flag": false, "version": "1.2"}}\n')
        sg("commit", "-qam", "main-side: a boolean field")
        bool_base = sg("rev-parse", "HEAD").stdout.strip()
        (settlement_repo / "Mod" / "index.json").write_text(
            '{"content": {"flag": 0, "minMeshVersion": "3.0.0-ci.42", "version": "1.2"}}\n')
        sg("commit", "-qam", "settle: floor plus false→0")
        if floor_only_change(settlement_repo, bool_base, "Mod/index.json"):
            failures.append("main-owned: a false→0 edit beside the floor must not read as floor-only")
        # …a rename of another file ONTO an allowed path is refused at its deleted source…
        sg("checkout", "-qb", "settlement-rename-onto-witness", settled_good)
        (settlement_repo / "Mod" / "README.md").write_text("a page that must not vanish\n" * 20)
        sg("add", "-A")
        sg("commit", "-qm", "main-side: a page")
        rename_base = sg("rev-parse", "HEAD").stdout.strip()
        sg("mv", "Mod/README.md", f"Mod/{FLOOR_WITNESS}")
        sg("commit", "-qm", "settle: the page renamed onto the witness")
        renamed = check_generated_lock_settlement(settlement_repo, rename_base)
        if not any("Mod/README.md" in error for error in renamed):
            failures.append(f"main-owned: a rename onto an allowed path must be refused at its source, got {renamed}")
        # …and a stamp WITHOUT the settled locks it implies is refused by the generated comparison.
        # The lock copied is the EXACT settlement of the unstamped tree (`settled_good`, never the
        # branch tip the earlier case corrupted), so this fails only because the floor moved it.
        sg("checkout", "-qb", "settlement-good-lock-control", settlement_base)
        sg("checkout", "-q", settled_good, "--", "Mod/manifest.lock")
        sg("commit", "-qam", "settle: the exact lock, no floor")
        if check_untouched(settlement_repo, settlement_base):
            failures.append("main-owned: CONTROL — the exact settlement lock without a stamp must pass")
        sg("checkout", "-qb", "settlement-floor-without-locks", settlement_base)
        sg("checkout", "-q", settled_good, "--", "Mod/manifest.lock")
        (settlement_repo / "Mod" / "index.json").write_text(
            '{"content": {"minMeshVersion": "3.0.0-ci.42", "version": "1.2"}}\n')
        sg("add", "-A")
        sg("commit", "-qm", "settle: floor stamp beside a lock that does not describe it")
        if not any("differ from the locks generated" in error
                   for error in check_untouched(settlement_repo, settlement_base)):
            failures.append("main-owned: a floor stamp must not pass beside a lock --settle would change")
        sg("checkout", "-q", SETTLEMENT_PR_BRANCH)

        # CONTENT-EQUAL, NOT EXACT-TIP (policy lock-settlement-content-equal). Main merges while the
        # settlement's checks run; what decides is whether regenerating at the CURRENT tip, merged
        # with the PR, reproduces the bytes the PR carries — and which tip that was is named.
        def worktrees() -> int:
            return sg("worktree", "list", "--porcelain").stdout.count("worktree ")
        sg("checkout", "-q", "main")
        (settlement_repo / "Other.txt").write_text("advance main\n")
        sg("add", "Other.txt")
        sg("commit", "-qm", "main: unrelated advance")
        sg("push", "-q", "origin", "main")
        moved_tip = sg("rev-parse", "HEAD").stdout.strip()
        sg("checkout", "-qb", "settlement-after-main-moved", settled_good)
        # (1) main moved, the locks are unaffected ⇒ PASS. The exact-tip rule refused exactly this
        # ("main advanced after this settlement PR was based on …") — MeshWeaver.Plugins#4685.
        moved = check_untouched(settlement_repo, settlement_base)
        if moved:
            failures.append(f"main-owned: a settlement whose locks are unaffected by main moving must pass "
                            f"(content-equal), got {moved}")
        if sg("status", "--porcelain", "--untracked-files=all").stdout.strip() or worktrees() != 1:
            failures.append("main-owned: content-equal verification must leave the checkout and its "
                            "worktree list exactly as it found them")
        # (2) regeneration cannot run ⇒ RED, "NOT MEASURED", naming the tip — never a pass.
        failed = check_generated_lock_settlement(settlement_repo, settlement_base, regenerate=lambda tree: 1)
        if not any("NOT MEASURED" in e and moved_tip[:12] in e for e in failed):
            failures.append(f"main-owned: a regeneration that fails must be red and NOT MEASURED at "
                            f"main@{moved_tip[:12]}, got {failed}")

        def crash(tree: Path) -> int:
            raise RuntimeError("generator crashed")
        crashed = check_generated_lock_settlement(settlement_repo, settlement_base, regenerate=crash)
        if not any("NOT MEASURED" in e and "generator crashed" in e for e in crashed):
            failures.append(f"main-owned: a regeneration that crashes must be red and NOT MEASURED, got {crashed}")
        if worktrees() != 1:
            failures.append("main-owned: a failed regeneration must still remove its scratch worktree")
        # (3) main moved AND a lock changed ⇒ RED, naming the file, the entry and the tip.
        sg("checkout", "-q", "main")
        (settlement_repo / "Mod" / "src.cs").write_text("main moved the module's content\n")
        sg("commit", "-qam", "main: content the settlement does not describe")
        sg("push", "-q", "origin", "main")
        content_tip = sg("rev-parse", "HEAD").stdout.strip()
        sg("checkout", "-q", "settlement-after-main-moved")
        changed = check_untouched(settlement_repo, settlement_base)
        if not any("Mod/manifest.lock" in e and "moduleVersion" in e and content_tip[:12] in e
                   for e in changed):
            failures.append(f"main-owned: a lock that regenerating at main@{content_tip[:12]} would change "
                            f"must be red, naming the file and the entry, got {changed}")
        sg("checkout", "-q", SETTLEMENT_PR_BRANCH)
    finally:
        for key, value in old_env.items():
            if value is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value

    # E. A hand-edited lock is refused; the unsettled module is NAMED by --check-versions, not failed.
    good = lock_text()
    edited = json.loads(good)
    edited["moduleVersion"] = "0000000000000000"
    (repo / "Mod" / "manifest.lock").write_text(serialize(edited), encoding="utf-8")
    if not check_main_owned(repo):
        failures.append("main-owned: a lock whose moduleVersion is not the hash of its own files "
                        "must be refused")
    (repo / "Mod" / "manifest.lock").write_text(good, encoding="utf-8")
    g("reset", "-q", "--hard", "HEAD~1")               # back to the source-only feature commit
    if quiet(check_versions, repo, None):
        failures.append("main-owned: --check-versions must not fail a module main has not settled")

    # F. --resolve under main-owned ADOPTS the trunk's locks: afterwards the branch touches none.
    g("checkout", "-q", "main")
    (repo / "Mod" / "src.cs").write_text("trunk\n")
    (repo / "Other.txt").write_text("unrelated\n")
    g("add", "-A")
    g("commit", "-qm", "trunk: content")
    quiet(settle, repo, False)
    g("commit", "-qam", "trunk: settle")
    g("checkout", "-q", "feature")
    (repo / "Mod" / "src.cs").write_text("base\n")       # the branch's own source, non-conflicting
    (repo / "Mod" / "Extra.cs").write_text("feature\n")
    quiet(materialize, repo)                              # a legacy lock commit that WILL conflict
    g("add", "-A")
    g("commit", "-qm", "feature: legacy lock")
    g("merge", "-q", "main")                              # conflicts on the lock (and src.cs)
    (repo / "Mod" / "src.cs").write_text("trunk\n")       # resolve the source by hand, as an author would
    g("add", "Mod/src.cs")
    rc = quiet(resolve_conflicts, repo, False)
    if rc != 0:
        failures.append(f"main-owned: --resolve must adopt the trunk's lock, got exit {rc}")
    g("commit", "-qm", "merge main")
    diff = g("diff", "--name-only", "main", "HEAD", "--", "*/manifest.lock").stdout.strip()
    if diff:
        failures.append(f"main-owned: after --resolve the branch must touch no lock, still: {diff}")

    # H. 🚨 --settle on a checkout main has ALREADY moved past (Plugins main run 36357560255): the
    # write and its postcondition must read ONE trunk. The checkout is a clean older trunk commit,
    # so it derives against itself (#1426); the tip's own lock already claims the next number for
    # different content. Re-resolving the trunk after the write (a dirty tree ⇒ the tip) demanded
    # a number the write never derived, and the settle went red over a consistent claim.
    failures.extend(_self_test_settle_behind_tip(repo.parent / "settle-behind-tip"))

    # H2. A settle that changes a FIRST-CLAIMED package's content passes over the claimed number,
    # although the tip's run has not tagged it yet (MeshWeaver.Plugins#1785).
    failures.extend(_self_test_settle_past_pending_first_claim(repo.parent / "pending-first-claim"))

    # G. An unknown owner is refused, never read as the default.
    (repo / "scripts" / CONFIG_NAME).write_text(json.dumps(
        {"skip": ["scripts"], "lockOwner": "Main"}) + "\n")
    _CONFIG_CACHE.pop(repo.resolve(), None)
    try:
        config(repo)
        failures.append("main-owned: lockOwner 'Main' (a typo) must be refused")
    except SystemExit:
        pass
    _CONFIG_CACHE.pop(repo.resolve(), None)
    return failures


def _self_test_removed_package(tmp: Path) -> list[str]:
    """MeshWeaver#9075 — removing a package can be FINISHED. A folder whose package root is gone and
    which holds only generated files (`manifest.lock`, the floor witness) is no package: `--settle`
    deletes them instead of re-locking the folder, the settlement validator accepts that deletion, and
    a removal pull request may delete the lock with the package. Every arm has a negative control."""
    import contextlib
    import io as _io
    failures: list[str] = []
    repo, remote = tmp / "repo", tmp / "remote.git"
    repo.mkdir(parents=True)

    def g(*args: str) -> subprocess.CompletedProcess:
        return subprocess.run(["git", "-C", str(repo), *args], capture_output=True, text=True)

    def quiet(fn, *a, **kw):
        with contextlib.redirect_stdout(_io.StringIO()):
            return fn(*a, **kw)

    def names(dirs: list[Path]) -> list[str]:
        return [d.name for d in dirs]

    subprocess.run(["git", "init", "-q", "-b", "main", str(repo)], capture_output=True)
    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    (repo / "scripts").mkdir()
    (repo / "scripts" / CONFIG_NAME).write_text(json.dumps(
        {"skip": ["scripts"], "hashModuleSources": False, "lockOwner": LOCK_OWNER_MAIN}) + "\n")
    _CONFIG_CACHE.pop(repo.resolve(), None)
    for name in ("Mod", "Gone"):
        (repo / name).mkdir()
        (repo / name / "index.json").write_text('{"content": {"version": "1.0"}}\n')
        (repo / name / "src.cs").write_text(f"{name}\n")
    if quiet(settle, repo, False) != 0:
        failures.append("removed-package: the base tree must settle")
    (repo / "Gone" / FLOOR_WITNESS).write_text('{"verifiedOn": "3.0.0-ci.1"}\n')
    quiet(settle, repo, False)
    g("add", "-A")
    g("commit", "-qm", "base: two settled packages")
    base = g("rev-parse", "HEAD").stdout.strip()
    mod_lock = (repo / "Mod" / "manifest.lock").read_bytes()
    gone_lock = repo / "Gone" / "manifest.lock"
    if not gone_lock.is_file():
        failures.append("removed-package: fixture invalid — Gone/ must start with a settled lock")

    # 1. A whole-package removal deletes the lock WITH the package — accepted…
    g("checkout", "-qb", "remove-whole")
    g("rm", "-rq", "Gone")
    g("commit", "-qm", "remove Gone entirely")
    if check_untouched(repo, base):
        failures.append("removed-package: a pull request deleting a package together with its lock "
                        f"must pass the untouched check, got {check_untouched(repo, base)}")
    # …and the control: deleting the lock of a package that still EXISTS stays refused.
    g("checkout", "-qb", "delete-live-lock", base)
    g("rm", "-q", "Gone/manifest.lock")
    g("commit", "-qm", "delete a live package's lock")
    if not any("Gone/manifest.lock" in e for e in check_untouched(repo, base)):
        failures.append("control: deleting the lock of a package whose index.json is still there "
                        "must stay refused — it is main's lock")

    # 2. The #4975 shape: the root and sources go, the generated files stay behind.
    g("checkout", "-qb", "ghost", base)
    g("rm", "-q", "Gone/index.json", "Gone/src.cs")
    g("commit", "-qm", "remove Gone, leave the generated files")
    ghost = g("rev-parse", "HEAD").stdout.strip()
    if names(plugin_dirs(repo)) != ["Gone", "Mod"]:
        failures.append("removed-package: plugin_dirs is the NAME enumeration the lane's "
                        f"check-package-enumeration.py compares — it must keep Gone, got {names(plugin_dirs(repo))}")
    if names(packages(repo)) != ["Mod"]:
        failures.append(f"removed-package: a folder with no index.json is not a package, got {names(packages(repo))}")
    if orphaned_generated(repo) != ["Gone/manifest.lock", f"Gone/{FLOOR_WITNESS}"]:
        failures.append(f"removed-package: the ghost's generated files must be named, got {orphaned_generated(repo)}")
    # Rewriting a ghost's lock is still a lock change a pull request may not make.
    gone_lock.write_text('{"moduleVersion": "hand-edited"}\n')
    g("commit", "-qam", "touch the ghost lock")
    if not any("Gone/manifest.lock" in e for e in check_untouched(repo, ghost)):
        failures.append("control: REWRITING a ghost's lock (not deleting it) must stay refused")
    g("reset", "-q", "--hard", ghost)

    # 3. Main's settle deletes the ghost and re-locks nothing for it; the real package is untouched.
    subprocess.run(["git", "init", "-q", "--bare", str(remote)], capture_output=True)
    subprocess.run(["git", "-C", str(remote), "symbolic-ref", "HEAD", "refs/heads/main"], capture_output=True)
    g("remote", "add", "origin", str(remote))
    g("push", "-q", "origin", "ghost:main")
    g("checkout", "-qb", SETTLEMENT_PR_BRANCH)
    if quiet(settle, repo, False) != 0:
        failures.append("removed-package: --settle over a ghost must succeed")
    if (repo / "Gone").exists():
        failures.append("removed-package: --settle must delete a ghost's generated files and its folder "
                        f"— left {sorted(p.name for p in (repo / 'Gone').iterdir())}")
    if (repo / "Mod" / "manifest.lock").read_bytes() != mod_lock:
        failures.append("removed-package: settling a ghost away must leave a real package's lock byte-untouched")
    g("add", "-A")
    g("commit", "-qm", "settle: delete the ghost")
    deleted = sorted(g("diff", "--name-only", "--diff-filter=D", ghost, "HEAD").stdout.split())
    if deleted != ["Gone/manifest.lock", f"Gone/{FLOOR_WITNESS}"]:
        failures.append(f"removed-package: the settle must delete exactly the ghost's two files, got {deleted}")
    # 4. …and the settlement validator accepts exactly that deletion (content-equal at the tip).
    verdict = quiet(check_generated_lock_settlement, repo, ghost)
    if verdict:
        failures.append(f"removed-package: a settlement deleting a ghost must be accepted, got {verdict}")
    # Control: a settlement that deletes a LIVE package's lock is still refused.
    g("checkout", "-qb", "settlement-deletes-live", ghost)
    g("rm", "-q", "Mod/manifest.lock")
    g("commit", "-qm", "settlement: delete a live lock")
    if not quiet(check_generated_lock_settlement, repo, ghost):
        failures.append("control: a settlement deleting a live package's lock must stay refused")
    # Control: a settlement that LEAVES the ghost (the old generator) is stale against the tip.
    g("checkout", "-qb", "settlement-keeps-ghost", ghost)
    (repo / "Gone" / "manifest.lock").write_text('{"moduleVersion": "re-locked"}\n')
    g("commit", "-qam", "settlement: re-lock the ghost")
    if not quiet(check_generated_lock_settlement, repo, ghost):
        failures.append("control: a settlement that re-locks a ghost must be refused")
    return failures


def _self_test_settle_behind_tip(tmp: Path) -> list[str]:
    """`--settle` on a clean checkout that main has moved past must pass (see case H above)."""
    import contextlib
    import io as _io
    failures: list[str] = []
    origin, work = tmp / "origin.git", tmp / "work"
    tmp.mkdir(parents=True)
    # Setup commands CHECK their exit code, so a broken fixture names the command that broke
    # rather than surfacing as a misleading assertion further down.
    subprocess.run(["git", "init", "-q", "--bare", "-b", "main", str(origin)], capture_output=True, check=True)
    subprocess.run(["git", "clone", "-q", str(origin), str(work)], capture_output=True, check=True)

    def g(*args: str) -> str:
        return subprocess.run(["git", "-C", str(work), *args], capture_output=True, text=True,
                              check=True).stdout.strip()

    def quiet(fn, *a, **kw):
        with contextlib.redirect_stdout(_io.StringIO()):
            return fn(*a, **kw)

    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    (work / "scripts").mkdir()
    (work / "scripts" / CONFIG_NAME).write_text(json.dumps(
        {"skip": ["scripts"], "lockOwner": LOCK_OWNER_MAIN}) + "\n")
    (work / "Mod").mkdir()
    (work / "Mod" / "index.json").write_text('{"content": {"version": "1.0"}}\n')
    (work / "Mod" / "src.cs").write_text("base\n")
    _CONFIG_CACHE.pop(work.resolve(), None)
    g("add", "-A")
    g("commit", "-qm", "base")
    g("push", "-q", "origin", "HEAD:main")
    if quiet(settle, work, True) != 0:                           # base: Mod 1.0.0, settled
        failures.append("settle-behind-tip fixture: the base must settle")
    g("add", "-A")
    g("commit", "-qm", "base, settled")
    g("push", "-q", "origin", "HEAD:main")
    (work / "Mod" / "src.cs").write_text("first\n")              # M1: an unsettled merge
    g("commit", "-qam", "M1")
    g("push", "-q", "origin", "HEAD:main")
    m1 = g("rev-parse", "HEAD")
    (work / "Mod" / "src.cs").write_text("second\n")             # M2: a legacy merge whose lock
    quiet(generate, work, True, settling=True)                   # claims the next FREE number:
    g("commit", "-qam", "M2 (legacy lock commit)")               # M1 is unsettled, so its own run
    g("push", "-q", "origin", "HEAD:main")                       # first-claims 1.0.1 for "first"
    if (read_existing(work / "Mod" / "manifest.lock") or {}).get("version") != "1.0.2":
        failures.append("settle-behind-tip fixture: the tip's lock should claim 1.0.2 — 1.0.1 is "
                        "the first claim the unsettled M1 owes its own content")
    g("checkout", "-q", "--detach", m1)                          # the run of M1, behind the tip
    rc = quiet(settle, work, True)
    if rc != 0:
        failures.append("--settle on a clean checkout behind the tip must derive the write AND its "
                        "postcondition against ONE trunk — it went red over its own consistent claim")
    elif (read_existing(work / "Mod" / "manifest.lock") or {}).get("version") != "1.0.1":
        failures.append("--settle behind the tip must derive against ITSELF (#1426): M1 claims 1.0.1")
    _CONFIG_CACHE.pop(work.resolve(), None)
    return failures


def _self_test_settle_past_pending_first_claim(tmp: Path) -> list[str]:
    """The shape MeshWeaver.Plugins main reached four times in three days (#1785; Mail 4.2.4 on
    2026-12-01): a feature merge moves a package (its lock still names the previous release), the
    settle of that tip carries a floor witness for it — changing its content again — and is
    derived BEFORE the tip's own run first-claims `committed + 1` for the feature tree. The settle
    must write `committed + 2`; writing `committed + 1` handed one number to two trees and turned
    `--check-versions` red on main once the first claim was tagged."""
    import contextlib
    import io as _io
    failures: list[str] = []
    origin, work = tmp / "origin.git", tmp / "work"
    tmp.mkdir(parents=True)
    subprocess.run(["git", "init", "-q", "--bare", "-b", "main", str(origin)], capture_output=True, check=True)
    subprocess.run(["git", "clone", "-q", str(origin), str(work)], capture_output=True, check=True)

    def g(*args: str) -> str:
        return subprocess.run(["git", "-C", str(work), *args], capture_output=True, text=True,
                              check=True).stdout.strip()

    def quiet(fn, *a, **kw):
        with contextlib.redirect_stdout(_io.StringIO()):
            return fn(*a, **kw)

    def version() -> str | None:
        return (read_existing(work / "Mod" / "manifest.lock") or {}).get("version")

    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    (work / "scripts").mkdir()
    (work / "scripts" / CONFIG_NAME).write_text(json.dumps(
        {"skip": ["scripts"], "lockOwner": LOCK_OWNER_MAIN}) + "\n")
    (work / "Mod").mkdir()
    (work / "Mod" / "index.json").write_text('{"content": {"version": "1.0"}}\n')
    (work / "Mod" / "src.cs").write_text("base\n")
    (work / "Mod" / FLOOR_WITNESS).write_text('{"contentHash": "base"}\n')
    _CONFIG_CACHE.pop(work.resolve(), None)
    g("add", "-A")
    g("commit", "-qm", "base")
    g("push", "-q", "origin", "HEAD:main")
    if quiet(settle, work, True) != 0 or version() != "1.0.0":
        failures.append("pending-first-claim fixture: the base must settle as 1.0.0")
    g("add", "-A")
    g("commit", "-qm", "base, settled 1.0.0")
    g("push", "-q", "origin", "HEAD:main")
    (work / "Mod" / "src.cs").write_text("feature\n")           # the feature merge: unsettled,
    g("commit", "-qam", "feature merge")                          # its run first-claims 1.0.1
    g("push", "-q", "origin", "HEAD:main")
    feature = g("rev-parse", "HEAD")
    feature_hash = module_version(hash_files(work / "Mod", work))

    # NEGATIVE CONTROL: a settle that carries nothing for Mod settles the claimed tree as 1.0.1.
    if quiet(settle, work, True) != 0 or version() != "1.0.1":
        failures.append(f"pending-first-claim: a lock-only settle of the feature tree must claim "
                        f"1.0.1 (the first claim's own number), got {version()}")
    g("checkout", "-q", "--", ".")

    # The defect: the settle also rewrites the floor witness, so its tree is NOT the claimed one.
    (work / "Mod" / FLOOR_WITNESS).write_text('{"contentHash": "feature"}\n')
    rc = quiet(settle, work, True)
    if rc != 0:
        failures.append("pending-first-claim: --settle must accept settling one past the pending "
                        "first claim (its postcondition went red)")
    elif version() != "1.0.2":
        failures.append(f"pending-first-claim: a settle that changes the first-claimed package must "
                        f"pass over 1.0.1, which main@{feature[:8]}'s own run tags for other "
                        f"content — got {version()}")
    g("add", "-A")
    g("commit", "-qm", "settle")
    g("push", "-q", "origin", "HEAD:main")
    # The first claim lands afterwards, as it does on main; the settled trunk must still verify.
    g("tag", "-a", "Mod/v1.0.1", "-m", f"Mod 1.0.1 (content {feature_hash})", feature)
    g("push", "-q", "origin", "Mod/v1.0.1")
    errors = quiet(check_versions, work, g("rev-parse", "HEAD"))
    if errors:
        failures.append(f"pending-first-claim: --check-versions on the settled trunk after the first "
                        f"claim was tagged must pass, got {errors[0]}")
    _CONFIG_CACHE.pop(work.resolve(), None)
    return failures


def _self_test_published_before_first_lock(tmp: Path) -> list[str]:
    """A package TAGGED before it ever had a committed lock, whose content then moved.

    The shape MeshWeaver.Plugins reached with `Benchmarks/v1.2.0` (MeshWeaver.Plugins#5424): the
    tag was cut, annotated with its content, at a commit carrying no `manifest.lock`; the package
    changed afterwards, still with no lock. `--settle` (tags verified) writes 1.2.1, `--materialize`
    (lock-only, as every job of a run must be) names the tree 1.2.0, and the settle used to refuse
    its own claim over that disagreement. Now the settle accepts EXACTLY that one disagreement
    (`settled_past_published`), and once its lock is committed both derivations agree.
    """
    import contextlib
    import io as _io
    failures: list[str] = []
    origin, work, tagless = tmp / "origin.git", tmp / "work", tmp / "tagless"
    tmp.mkdir(parents=True)
    subprocess.run(["git", "init", "-q", "--bare", "-b", "main", str(origin)], capture_output=True, check=True)
    subprocess.run(["git", "clone", "-q", str(origin), str(work)], capture_output=True, check=True)

    def g(*args: str) -> str:
        return subprocess.run(["git", "-C", str(work), *args], capture_output=True, text=True,
                              check=True).stdout.strip()

    def quiet(fn, *a, **kw):
        with contextlib.redirect_stdout(_io.StringIO()):
            return fn(*a, **kw)

    def lock_version() -> str | None:
        return (read_existing(work / "Mod" / "manifest.lock") or {}).get("version")

    g("config", "user.email", "t@example.com")
    g("config", "user.name", "t")
    (work / "scripts").mkdir()
    (work / "scripts" / CONFIG_NAME).write_text(json.dumps(
        {"skip": ["scripts"], "lockOwner": LOCK_OWNER_MAIN}) + "\n")
    (work / "Mod").mkdir()
    (work / "Mod" / "index.json").write_text('{"content": {"version": "1.2"}}\n')
    (work / "Mod" / "src.cs").write_text("released\n")
    _CONFIG_CACHE.pop(work.resolve(), None)
    plugin = work / "Mod"
    g("add", "-A")
    g("commit", "-qm", "Mod published with no manifest.lock")
    released = module_version(hash_files(plugin, work))
    g("tag", "-a", "Mod/v1.2.0", "-m", f"Mod 1.2.0 (content {released})")
    g("push", "-q", "origin", "HEAD:main", "--tags")

    # 1. UNCHANGED content keeps its version: the tagged tree settles and materializes at v1.2.0.
    rc = quiet(settle, work, True)
    if rc != 0 or lock_version() != "1.2.0":
        failures.append(f"published-before-first-lock — the tagged, unchanged tree must settle v1.2.0, "
                        f"got exit {rc}, v{lock_version()}")
    (work / "Mod" / "manifest.lock").unlink(missing_ok=True)
    if materialized_version(plugin, released, None) != "1.2.0":
        failures.append("published-before-first-lock — the unchanged tree must materialize v1.2.0")

    # 2. The content moves after the tag, still with no lock.
    (work / "Mod" / "src.cs").write_text("moved after the tag\n")
    g("commit", "-qam", "content moves after the tag")
    g("push", "-q", "origin", "HEAD:main")
    moved = module_version(hash_files(plugin, work))
    if materialized_version(plugin, moved, None) != "1.2.0":
        failures.append("published-before-first-lock — --materialize is lock-only: no lock ⇒ the series' .0")

    # 3. NEGATIVE CONTROL first — with the postcondition's tag reading disabled, this very settle
    # is refused ("settled v1.2.1 but --materialize derives v1.2.0"), the measured #5424 failure.
    real = globals()["settled_past_published"]
    globals()["settled_past_published"] = lambda *a, **kw: False
    try:
        rc = quiet(settle, work, True)
    finally:
        globals()["settled_past_published"] = real
    if rc == 0:
        failures.append("NEGATIVE CONTROL — with the published-tag acceptance disabled the settle must "
                        "refuse the Benchmarks shape; it passed, so case 4 measures nothing")
    (work / "Mod" / "manifest.lock").unlink(missing_ok=True)

    # 4. …and with it: --settle writes v1.2.1 (past the published v1.2.0) and exits 0.
    rc = quiet(settle, work, True)
    if rc != 0 or lock_version() != "1.2.1":
        failures.append(f"published-before-first-lock — --settle must write and accept v1.2.1, "
                        f"got exit {rc}, v{lock_version()}")

    # 5. Once the settle is committed, the lock-only --materialize agrees: v1.2.1, a byte no-op.
    g("add", "-A")
    g("commit", "-qm", "settle: Mod 1.2.1")
    settled = read_existing(work / "Mod" / "manifest.lock")
    if materialized_version(plugin, moved, settled) != "1.2.1":
        failures.append("published-before-first-lock — on the settled tree --materialize must give v1.2.1")
    before = (work / "Mod" / "manifest.lock").read_bytes()
    quiet(materialize, work)
    if (work / "Mod" / "manifest.lock").read_bytes() != before:
        failures.append("published-before-first-lock — materializing the settled tree must be a byte no-op")

    # 6. A TAGLESS clone of the moved, unsettled history materializes lock-only, like any other job.
    subprocess.run(["git", "clone", "-q", "--no-tags", str(origin), str(tagless)],
                   capture_output=True, check=True)
    _CONFIG_CACHE.pop(tagless.resolve(), None)
    if materialized_version(tagless / "Mod", moved, None) != "1.2.0":
        failures.append("published-before-first-lock — a tagless clone must materialize lock-only v1.2.0")

    # 7. The settle refuses every OTHER disagreement.
    head = g("rev-parse", "HEAD")
    for name, args, want in [
        ("the accepted shape (control)", ("1.2.0", "1.2.1", moved), True),
        ("settled TWO past the tag", ("1.2.0", "1.2.2", moved), False),
        ("settled behind the materialized number", ("1.2.1", "1.2.0", moved), False),
        ("the tag released THIS content", ("1.2.0", "1.2.1", released), False),
        ("no tag on the materialized number", ("1.2.3", "1.2.4", moved), False),
        ("a different series", ("1.2.0", "1.3.1", moved), False),
    ]:
        got = settled_past_published(work, "Mod", args[0], args[1], args[2], head)
        if got != want:
            failures.append(f"settled_past_published — {name}: expected {want}, got {got}")

    # 8. ACROSS DELIVERY LINES (#5638): another line took v1.2.1 and v1.2.2 for other content
    # after this line's lock was written, so the settle writes one past the TOP of the series.
    g("tag", "-a", "Mod/v1.2.1", "-m", "Mod 1.2.1 (content lineA)")
    g("tag", "-a", "Mod/v1.2.2", "-m", "Mod 1.2.2 (content lineB)")
    for name, args, want in [
        ("one past the top of a series another line kept tagging", ("1.2.0", "1.2.3", moved), True),
        ("one past the top, materialized inside the taken run", ("1.2.1", "1.2.3", moved), True),
        ("past the top by two (NEGATIVE CONTROL)", ("1.2.0", "1.2.4", moved), False),
        ("short of the top (NEGATIVE CONTROL)", ("1.2.0", "1.2.2", moved), False),
        ("the top tag released THIS content (NEGATIVE CONTROL)", ("1.2.0", "1.2.3", "lineB"), False),
        ("materialized above the top (NEGATIVE CONTROL)", ("1.2.3", "1.2.4", moved), False),
        # Review of MeshWeaver#8405: a tag INSIDE the taken run already released this tree.
        ("an intermediate tag released THIS content (NEGATIVE CONTROL)", ("1.2.0", "1.2.3", "lineA"), False),
    ]:
        got = settled_past_published(work, "Mod", args[0], args[1], args[2], head)
        if got != want:
            failures.append(f"settled_past_published across lines — {name}: expected {want}, got {got}")
    _CONFIG_CACHE.pop(work.resolve(), None)
    _CONFIG_CACHE.pop(tagless.resolve(), None)
    return failures


def repo_root() -> Path:
    """The tree under test. The lane runs this file out of RUNNER_TEMP, so the caller's checkout
    arrives in the environment — the same `MW_REPO_ROOT` contract compile-check.py takes. The
    fallback covers a copy sitting in a repo's own `scripts/`, which is how the self-test and a
    local `platform-script.py` run resolve it."""
    env = os.environ.get("MW_REPO_ROOT")
    return Path(env).resolve() if env else Path(__file__).resolve().parent.parent


def main() -> int:
    root = repo_root()
    args = sys.argv[1:]
    unknown = [a for a in args if a not in KNOWN_ARGS]
    if unknown:
        # Never fall through to the writer. A mistyped flag reaching `generate()` is a "check"
        # that rewrites the tree and exits 0 — the most convincing possible false green.
        print(f"✗ unknown argument(s): {' '.join(unknown)}")
        print(f"  known: {', '.join(sorted(KNOWN_ARGS))}")
        return 2
    fetch = "--no-fetch" not in args

    if "--check-versions" in args:
        # The published tags AND the trunk's committed locks are this check's evidence. Prove both
        # first: evidence that is stale (or absent, as the untagged-merge window makes the trunk's)
        # makes every number below wrong in the same direction as the manifest it is comparing to,
        # so the comparison would agree with itself and report green.
        trunk, unvouchable = derivation_inputs(root, fetch)
        if unvouchable:
            print("✗ cannot verify module versions — the baseline is not trustworthy:")
            for e in unvouchable:
                print(f"  - {e}")
            return 1
        errors = check_versions(root, trunk)
        if errors:
            print(f"✗ {len(errors) - 1 if len(errors) > 1 else len(errors)} version problem(s):")
            for e in errors:
                print(f"  - {e}")
            return 1
        print(f"✓ every module's version matches its content ({len(packages(root))} module(s) "
              f"verified against {'the published tags and the trunk' if trunk else 'the local tags'})")
        return 0
    if "--self-test" in args:
        # 🚨 HERMETIC: the fixtures must not see the CALLER's run. `_lock_base` and
        # `is_manifest_lock_settlement_pr` read GITHUB_EVENT_NAME / GITHUB_EVENT_PATH / MW_LOCK_BASE,
        # so on the settlement PR's own run (MeshWeaver.Plugins#2487) every fixture took the
        # settlement branch and the self-test went red over the environment, not the code.
        saved = {k: os.environ.pop(k) for k in _SELF_TEST_ENV_ISOLATED if k in os.environ}
        try:
            return self_test()
        finally:
            os.environ.update(saved)
    if "--list-packages" in args:
        return list_packages(root)
    if "--resolve" in args:
        return resolve_conflicts(root, fetch)
    if "--settle" in args:
        return settle(root, fetch)
    if "--materialize" in args:
        return materialize(root)
    if "--check" in args:
        errors = check_manifests(root)
        if lock_owner(root) == LOCK_OWNER_MAIN:
            base, unreadable = _lock_base(root)
            if unreadable:
                errors.append(unreadable)
            elif base:
                errors = check_untouched(root, base) + errors
            else:
                print("  = not a pull request (no MW_LOCK_BASE, GITHUB_EVENT_NAME is not pull_request) "
                      "— there is no lock diff to hold to zero")
            if errors:
                print(f"✗ {len(errors)} main-owned lock problem(s):")
                for e in errors:
                    print(f"  - {e}")
                return 1
            if is_manifest_lock_settlement_pr():
                print("✓ generated main-owned lock settlement: only current manifest.lock files "
                      "changed, and they are byte-for-byte what --settle regenerates at the current "
                      "main tip merged with this PR (the tip is named above)")
            else:
                print("✓ main-owned locks: none changed by this pull request, every committed lock is "
                      "self-consistent, and this tree's locks materialize without moving a version back")
            return 0
        if errors:
            print(f"✗ {len(errors) - 1} stale/missing manifest(s):")
            for e in errors:
                print(f"  - {e}")
            return 1
        print("✓ all manifest.lock files up to date")
        return 0
    return generate(root, fetch)


if __name__ == "__main__":
    sys.exit(main())
