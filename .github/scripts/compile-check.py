#!/usr/bin/env python3
"""compile-check.py — the COMPILING PR gate for the plugin node repos.

`validate-repos.py` checks JSON shape + Source presence but never compiles. That hole let
async-broken UWDeepfield source merge and park two production meshes (2026-07-21). This gate closes
it: it compiles every NodeType's C# `Source` against the framework assemblies EXACTLY as the mesh
does on import, and fails on any *regression*.

Faithful mesh reproduction (mirrors scratchpad/build-check.sh, proven against the live compile):
  * ref assemblies = every `<core>/src/*/bin/(Debug|Release)/net11.0/*.dll`, deduped by filename,
    preferring the assembly's OWN project dir + newest mtime;
  * ONE COMPILATION UNIT per NodeType (`UNIT_FILE`): every source concatenated in node-path order
    with the `using` directives hoisted and deduped, which is what
    `DynamicMeshNodeAttributeGenerator.ShapeAuthoredSource` produces and what the portal compiles.
    File-per-`<Compile>` is a DIFFERENT compilation — `#nullable`, `#pragma warning` and the using
    scope are per-FILE in C# — and the gate was blind to every diagnostic that difference creates
    (#4711). `ConcatenatedUnitParityTest` pins the two shapings against each other;
  * `Microsoft.Extensions.AI` is hoisted like any other import (the mesh hoists it too); a set that
    genuinely needs the absent assembly is reported UNVERIFIABLE rather than false-failed;
  * per-type source resolution replays the THREE source queries the mesh compile log shows: the
    type's own `Source` subtree (plus any DECLARED `sources` — never an implicit partition Source; the mesh resolves only what is declared) and the type's own `Test`
    subtree — honouring the `sources` field forms actually present in this repo;
  * …AND the type's `configuration` LAMBDA, wrapped in the same generated `ConfigureHub` method the
    mesh builds around it (`DynamicMeshNodeAttributeGenerator`). That field is C# living in JSON, so
    no compiler ever saw it: on 2026-08-09 `SocialMedia/Post`, `Profile` and `PostsHub` each called
    `AddTracking()` there after the framework deleted it, the sibling gate reported 22/22 clean, and
    all three production portals hit `REFUSING READINESS`. Sources and lambda compile TOGETHER (the
    lambda names types the sources define), so a set is keyed by both.

Ratcheting allowlist (`scripts/compile-check.allow`): the tree carries KNOWN UWDeepfield async-port
debt. An allowlisted type that still fails is reported as known-debt (no gate fail); one that now
compiles clean FAILS the gate ("remove it — it compiles now") so debt only ever shrinks. A
NON-allowlisted failure fails the gate — a real regression.

Exit codes (#6567) — a run that could not answer never shares a code with an answer:
  0  GREEN — at least one NodeType was compiled and judged, no gate fail (or a `--modules` unit
     whose packages declare no NodeType at all, which is SAID, never printed as GREEN);
  1  RED — a real verdict: a new break, a fingerprint drift, a stale allow entry;
  2  usage — an unknown/empty `--modules`, `--image` together with `--refs`, `--gen-allow` together
     with `--modules`, a tree root (MW_REPO_ROOT) that is missing or unreadable (argparse's own code);
  3  REFUSED — the framework checkout is behind its remote (local runs only);
  4  REFUSED — the reference set is absent or short (no shared frameworks, no Rx, a missing
     registry-served module assembly);
  5  REFUSED — nothing was judged: a full run that found no NodeType, or a run whose every set
     was UNVERIFIABLE. A gate that compiled nothing must not read as a gate that passed.
Every refusal ends with ONE line, `✗ REFUSED (exit N): <reason>`, and the `✓ compile gate GREEN`
line is printed only when the count of judged NodeTypes is above zero.

Scope (`--modules A,B,C`): compile ONLY the NodeTypes of the named packages (top-level folders).
The compile was always atomic — every type resolves its own declared source set and builds alone —
but the SELECTION was not: a pull request compiled all 92 NodeTypes of MeshWeaver.Plugins for a
one-package diff ("we wanted to disentangle in atomic units", maintainer, 2026-09-11). The caller
(the repo's CI) decides the unit from `affected-modules.py`; this flag is the per-unit mechanism.
An unknown id and an empty list are both RED — a scoped run that silently compiled nothing would
render exactly like a green gate. The allow-file ratchet is evaluated over the selected set ONLY:
an allowlisted type outside the scope was not compiled, so it is neither "now compiles" nor a ghost.
"""
import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import unicodedata
from pathlib import Path

SCRIPTS = Path(__file__).resolve().parent
# 🚨 THE PLATFORM'S copy is the one implementation, every repo ("centralize scripts as best as
# possible", maintainer, 2026-09-01) — the reusable lane fetches THIS file at the pinned
# platform ref and runs it against the CALLER's tree, so the tree root and the allow-file
# (per-repo POLICY, the only piece that stays in the caller) arrive via the environment.
# Unset, both fall back to the script-beside-the-repo layout so a legacy per-repo copy keeps
# working during migration.
import os as _os
ROOT = Path(_os.environ["MW_REPO_ROOT"]).resolve() if _os.environ.get("MW_REPO_ROOT") else SCRIPTS.parent
ALLOW_FILE = (Path(_os.environ["MW_ALLOW_FILE"]).resolve() if _os.environ.get("MW_ALLOW_FILE")
              else (ROOT / "scripts" / "compile-check.allow" if _os.environ.get("MW_REPO_ROOT")
                    else SCRIPTS / "compile-check.allow"))

# 🚨 EXIT CODES (#6567). Every refusal used to exit 1 — the code of a real compile break — and a
# run that compiled NOTHING printed `✓ compile gate GREEN` and exited 0. Both let a run that could
# not answer pass for one that did. See the module docstring for the table.
EXIT_GREEN = 0
EXIT_RED = 1
EXIT_USAGE = 2
EXIT_REFUSED_STALE = 3
EXIT_REFUSED_REFS = 4
EXIT_REFUSED_NOTHING_JUDGED = 5


def refuse(code: int, reason: str) -> int:
    """The ONE line every refusal ends with, and its distinct exit code. The detail, when there is
    any, is printed before it; this line is what a log reader or a caller greps for."""
    print(f"\n✗ REFUSED (exit {code}): {reason}", flush=True)
    return code


def judged_verdict(n_types: int, n_judged: int, gate_fail: bool, scoped: bool) -> tuple[int, str]:
    """(exit code, kind) for a finished compile. Pure, so the self-test can drive every arm.

    kind is one of "red", "green", "empty-unit", "nothing-judged". `n_judged` counts NodeTypes
    whose set actually compiled to a verdict (ok or fail) — UNVERIFIABLE ones were not judged."""
    if gate_fail:
        return EXIT_RED, "red"
    if n_judged > 0:
        return EXIT_GREEN, "green"
    # A --modules unit made only of packages that declare no NodeType (35 of 78 Plugins packages
    # do: AI, Mail, Stripe, …) has nothing to compile, and its caller ran it because the package
    # CHANGED — red there would block every such pull request for a fact about the package, not a
    # fault. It is SAID, and the GREEN line is withheld.
    if scoped and n_types == 0:
        return EXIT_GREEN, "empty-unit"
    return EXIT_REFUSED_NOTHING_JUDGED, "nothing-judged"

# Directories that are NOT node repos.
# "WhatsNew" is the satellite release-note lane (MeshWeaver#2539/#2608): a CHANGELOG, never a
# package and never module content. Must stay in step with the other scripts' SKIP sets.
SKIP = {"src", "test", "scripts", "e2e", "app", "WhatsNew", ".git", ".github", ".claude", ".worktrees"}

# The implicit global usings the mesh injects into every compiled NodeType source
# (MeshWeaver.Graph/Configuration/DynamicMeshNodeAttributeGenerator.cs). Faithful reproduction
# needs them because the authored .cs rely on them being present without an explicit `using`.
IMPLICIT_USINGS = [
    "System",
    "System.Collections.Generic",
    "System.ComponentModel",
    "System.ComponentModel.DataAnnotations",
    "System.Linq",
    "System.Reactive.Linq",
    "System.Text.Json.Serialization",
    "MeshWeaver.Mesh",
    "MeshWeaver.Messaging",
    "MeshWeaver.Data",
    "MeshWeaver.Domain",
    "MeshWeaver.Graph",
    "MeshWeaver.Graph.Configuration",
    "MeshWeaver.Layout",
    "MeshWeaver.Layout.Composition",
    "MeshWeaver.Layout.Domain",
    "MeshWeaver.Layout.Views",
    "MeshWeaver.Application.Styles",
    "MeshWeaver.ContentCollections",
    "MeshWeaver.Mesh.Services",
    "Microsoft.Extensions.DependencyInjection",
    "Microsoft.Extensions.Configuration",
]

# Not in the local dll set — the mesh provides it. Dropped from the union; a set that truly needs it
# is flagged UNVERIFIABLE instead of being counted as a compile failure.
EXTERNAL_USINGS = {"Microsoft.Extensions.AI"}


# ── discovery ────────────────────────────────────────────────────────────────────────────────────

def is_nodetype(node: object) -> bool:
    # Tolerate any JSON root — a checkout with clients/react/node_modules carries list-root files
    # (dayjs/locale.json …) and discovery must skim past them, not crash (2026-08-29).
    if not isinstance(node, dict):
        return False
    content = node.get("content") or {}
    return content.get("$type") == "NodeTypeDefinition" or node.get("nodeType") == "NodeType"


def node_dir(json_path: Path) -> Path:
    """The node's folder — a node with children exports as X/index.json, so its folder IS X/."""
    return json_path.parent if json_path.name == "index.json" else json_path.with_suffix("")


def discover_nodetypes(root: Path):
    repos = [d for d in root.iterdir() if d.is_dir() and d.name not in SKIP]
    out = []
    for repo in sorted(repos):
        for f in sorted(repo.rglob("*.json")):
            if "node_modules" in f.parts:
                continue
            try:
                node = json.loads(f.read_text(encoding="utf-8"))
            except (json.JSONDecodeError, OSError):
                continue
            if is_nodetype(node):
                out.append((f, node))
    return out


# ── scope: the atomic unit the caller asks for ───────────────────────────────────────────────────

def known_packages(root: Path) -> list:
    """Every PACKAGE: a top-level folder carrying an `index.json` — the node-repo package
    convention (`node-repo-scope.py`, `affected-modules.py`), NOT every non-SKIP folder
    `discover_nodetypes` walks. A checkout also carries `clients/`, `tools/`, `devtools/` … and
    accepting one of those as "known" would let a caller name a non-package, compile zero
    NodeTypes and read a green verdict (Copilot on MeshWeaver#4052)."""
    return sorted(d.name for d in root.iterdir()
                  if d.is_dir() and d.name not in SKIP and (d / "index.json").is_file())


def parse_modules(arg: "str | None", known) -> tuple:
    """Turn `--modules A,B,C` into (sorted selected ids | None for full, error | None).

    🚨 Two refusals, both on purpose. An EMPTY list (`--modules ''`, `--modules ,`) is not "compile
    nothing" — a caller whose selection step produced no ids has a broken selector, and a green
    verdict over zero types is indistinguishable from a green verdict over the unit. An UNKNOWN id
    is refused by name: the ids come from another script's output, so a typo, a renamed package or
    a package deleted on the branch under test would otherwise silently narrow the unit to whatever
    else was in the list."""
    if arg is None:
        return None, None
    ids = [p.strip() for p in arg.split(",")]
    ids = [p for p in ids if p]
    if not ids:
        return None, ("--modules names no package — an empty selection is a broken selector, "
                      "not 'nothing to compile'. Pass the unit's package ids, or omit the flag "
                      "for a full run.")
    known_set = set(known)
    unknown = sorted(set(ids) - known_set)
    if unknown:
        return None, (f"--modules names {len(unknown)} unknown package(s): {', '.join(unknown)} "
                      f"— not a top-level node repo folder under {ROOT} "
                      f"(known: {', '.join(known) or '(none)'})")
    return sorted(set(ids)), None


def package_of(name: str) -> str:
    """The package (top-level folder) a node path or allow-file entry belongs to."""
    return name.split("/", 1)[0]


def in_scope(types, selected) -> list:
    """The discovered (json_path, node) pairs whose package is selected; all of them for None."""
    if selected is None:
        return list(types)
    sel = set(selected)
    return [(p, n) for p, n in types if package_of(p.relative_to(ROOT).as_posix()) in sel]


def scope_allow(allow: dict, selected) -> dict:
    """The allow-file entries the ratchet may judge on this run: only those inside the scope.

    An out-of-scope entry was NOT compiled here, so it can be neither reported as "now compiles —
    remove it" (it was never built) nor as a ghost (its type was never discovered). Judging it
    would make every narrowed leg red on debt that belongs to another unit."""
    if selected is None:
        return dict(allow)
    sel = set(selected)
    return {n: fp for n, fp in allow.items() if package_of(n) in sel}


def evaluate_gate(result: dict, allow: dict, node_set: dict) -> dict:
    """The ratchet, as a pure function of (what compiled, what is allowlisted, what was discovered).

    `result`   node-path -> (status, errors) for every type that was compiled on THIS run;
    `allow`    the allow-file entries ALREADY scoped to this run (see `scope_allow`);
    `node_set` node-path -> source set for every type discovered on this run."""
    clean = sorted(n for n, (st, _) in result.items() if st == "ok")
    unverifiable = sorted(n for n, (st, _) in result.items() if st == "unverifiable")
    failing = {n for n, (st, _) in result.items() if st == "fail"}
    allow_names = set(allow)
    new_breaks = sorted(failing - allow_names)
    # allowlisted-and-still-failing: split into genuine known-debt (fingerprint matches) vs.
    # fingerprint-drift (allowlisted, but a NEW/changed error the entry does not cover → gate FAIL).
    known_debt, fp_drift = [], []
    for n in sorted(failing & allow_names):
        cur_fp = failure_fingerprint(result[n][1])
        exp_fp = allow[n]
        if exp_fp is not None and cur_fp != exp_fp:
            fp_drift.append((n, exp_fp, cur_fp))
        else:
            known_debt.append(n)
    stale_allow = sorted(n for n in allow_names if result.get(n, (None,))[0] == "ok")
    # allowlisted types that vanished from discovery (renamed/removed) — warn, don't gate
    ghosts = sorted(n for n in allow if n not in node_set)
    return {"clean": clean, "unverifiable": unverifiable, "failing": sorted(failing),
            "new_breaks": new_breaks, "known_debt": known_debt, "fp_drift": fp_drift,
            "stale_allow": stale_allow, "ghosts": ghosts}


def write_report(path: Path, verdict: dict, result: dict, *, gate_fail: bool, scope, elapsed: float) -> None:
    """The verdict as MACHINE-READABLE JSON — for a caller that has to relay it, not read it.

    core's `satellite-compat` lane (MeshWeaver, 2026-09-12) runs this gate once per satellite on
    every platform build, inside a matrix of reusable-workflow calls. A matrix `uses:` job has no
    steps of its own and its outputs overwrite each other leg by leg, so the ONLY way the run's
    verdict and the `ci-failure` issue can name WHICH satellite broke and on WHICH NodeTypes is a
    per-leg artifact — and an artifact is worth exactly what the file inside it says. So the file
    carries the same verdict the console prints, keyed the same way, with the FIRST error line of
    every failing type: enough for a triage line, never a second judgement. Written before the
    exit code is decided so a red run has a report too; a run that dies before this point leaves
    no file, and the consumer treats "no report" as "not measured" rather than as clean."""
    first = lambda n: (result.get(n, (None, []))[1] or ["(no CS error captured)"])[0]
    payload = {
        # WHAT was judged, so the verdict is a fact about one tree and not "the satellite":
        # the lane sets these to the checked-out repository and the commit it resolved. A ref
        # like `main` moves; the sha in the report is what the verdict is about.
        "content": {"repository": os.environ.get("MW_CONTENT_REPOSITORY", ""),
                    "sha": os.environ.get("MW_CONTENT_SHA", "")},
        # Cross-repo packages staged beside the content (stage-modules) are part of the tree
        # judged, so the commit they came from is part of the verdict. Absent when none staged.
        **({"stage": {"repository": os.environ["MW_STAGE_REPOSITORY"],
                      "sha": os.environ.get("MW_STAGE_SHA", "")}}
           if os.environ.get("MW_STAGE_REPOSITORY") else {}),
        "gate_fail": bool(gate_fail),
        "scope": "full" if scope is None else list(scope),
        "types": len(result),
        "elapsed_seconds": round(elapsed, 1),
        "clean": len(verdict["clean"]),
        # By NAME as well as by count: compat-verdict.py asks "did this type compile against the
        # PREVIOUS image?", and a count cannot answer for one type.
        "ok": list(verdict["clean"]),
        "known_debt": [{"type": n, "error": first(n)} for n in verdict["known_debt"]],
        "new_breaks": [{"type": n, "error": first(n)} for n in verdict["new_breaks"]],
        "fp_drift": [{"type": n, "expected": e, "actual": a, "error": first(n)} for n, e, a in verdict["fp_drift"]],
        "stale_allow": list(verdict["stale_allow"]),
        "unverifiable": list(verdict["unverifiable"]),
        "ghosts": list(verdict["ghosts"]),
    }
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


# ── source resolution (mirror the mesh's three source queries) ─────────────────────────────────────

def resolve_spec(spec: str, nd: Path, root: Path):
    """Resolve one `sources` entry to a directory (or None). Handles the forms in this repo:
       `namespace:Source scope:subtree`, `shared=namespace:UWDeepfield/Source scope:subtree`,
       `client=namespace:.../Source scope:subtree`, `shared=@Edu/CourseInvite/Source`, `@X/Y/Source`."""
    spec = spec.strip()
    # strip an `alias=` prefix (shared= / client= / catscen= …) in front of a namespace:/@ value
    m = re.match(r"^([A-Za-z][A-Za-z0-9]*)=(.*)$", spec)
    if m and (m.group(2).startswith("@") or m.group(2).startswith("namespace:")):
        spec = m.group(2)
    if spec.startswith("@"):
        target = root / spec[1:].strip()
        # The mesh resolves a single-node shorthand to BOTH an exact-path match and a namespace-
        # subtree match (NodeTypeDefinition.Sources), so `shared=@X/Source/OneFile` names ONE Code
        # node. On disk that node is `OneFile.cs`; a directory of that name is the subtree form.
        # Without this branch a single-file share resolved to a non-existent directory and the
        # consumer failed CS0246 locally while the mesh compiled it fine (Plugins#777's
        # Hosting/PlatformBuildInbox → shared=@Hosting/Deployment/Source/PlatformBuildInboxWatcher).
        if not target.is_dir() and target.with_suffix(".cs").is_file():
            return target.with_suffix(".cs")
        return target
    m = re.match(r"^namespace:(\S+)", spec)
    if m:
        val = m.group(1)
        absolute = root / val            # absolute node path (e.g. UWDeepfield/Source)
        if _is_dir_case_exact(root, val):
            return absolute
        return nd / val                  # relative to the node (e.g. `Source` → <node>/Source)
    return None


def _is_dir_case_exact(root: Path, rel: str) -> bool:
    """`root / rel` is a directory AND every part of `rel` is spelled there exactly as written.

    🚨 Mesh paths are case-SENSITIVE; a Mac's default file system is not (MeshWeaver#9579). A plain
    `(root / "Test").is_dir()` is True on APFS whenever the repo has a top-level `test/`, so the
    ABSOLUTE probe for a node-relative `namespace:Test scope:subtree` took MeshWeaver.Plugins'
    whole `test/` tree into Store/CouponClaim's unit and reported a false CS8803 locally, while
    Linux CI (where `<root>/Test` does not exist) fell through to `<node>/Test` and read it clean.
    Comparing each part against its parent's listing makes the probe answer as Linux does."""
    cur = root
    for part in Path(rel).parts:
        if part in ("", "."):
            continue
        try:
            names = os.listdir(cur)
        except OSError:
            return False
        if part not in names:
            return False
        cur = cur / part
    return cur.is_dir()


# ── cross-repository shared source (`shared=@X/…` where X ships from ANOTHER repository) ───────────
#
# 🚨 The mesh resolves `shared=@Process/Source` against the WHOLE mesh — whatever installed
# `Process`, from whichever repository. This gate resolved `@X/…` only as `<root>/X/…`, so a NodeType
# whose declared source lives in an upstream package (MeshWeaver.Reinsurance's Underwriting/Submission
# → MeshWeaver.Plugins' Process/Source, 2026-11-28) compiled a SHORT set here and failed CS0246 on
# `ProcessRule<>` while the mesh compiles it fine. An upstream source ROOT closes that: a tree whose
# top-level folders are packages (a sibling MeshWeaver.Plugins checkout locally; in CI the upstream
# packages unpacked from the SEALED publication the lane already composes its modules from —
# `upstream-sources.py fetch`, so the source is the one an instance installs alongside those modules).
#
# Three rules keep it honest:
#   * the repo's own tree wins — an upstream root is consulted only for a package X that is NOT a
#     top-level folder here, so nothing in-tree is ever shadowed;
#   * X must be DECLARED by the consuming package (`requires` / `dependsOn` in its index.json) —
#     the install that would put X beside it is what makes the runtime resolution real;
#   * a foreign `@X/…` that resolves nowhere is RED naming the spec — never a quietly shorter set.
UPSTREAM_SOURCES_ENV = "MW_UPSTREAM_SOURCES"
_UPSTREAM_ROOTS_OVERRIDE = None     # set by --upstream-sources (and by the self-test)


def upstream_source_roots() -> list:
    """The upstream source roots, in precedence order: `--upstream-sources`, else
    MW_UPSTREAM_SOURCES (os.pathsep-separated; SET-but-empty means "none", which is what CI passes
    when nothing was fetched), else the sibling MeshWeaver.Plugins checkouts that exist (local)."""
    if _UPSTREAM_ROOTS_OVERRIDE is not None:
        candidates = list(_UPSTREAM_ROOTS_OVERRIDE)
    elif UPSTREAM_SOURCES_ENV in os.environ:
        candidates = [p for p in os.environ[UPSTREAM_SOURCES_ENV].split(os.pathsep) if p.strip()]
    else:
        candidates = sibling_plugins_checkouts()
    own = Path(ROOT).resolve()
    out = []
    for c in candidates:
        p = Path(c).expanduser()
        if p.is_dir() and p.resolve() != own and p.resolve() not in out:
            out.append(p.resolve())
    return out


def foreign_package(spec: str, root: Path) -> "str | None":
    """The package X of an `@X/…` / `alias=@X/…` spec when X is NOT a top-level folder of
    `root` — i.e. the source must come from another repository. None for every other form."""
    spec = spec.strip()
    m = re.match(r"^([A-Za-z][A-Za-z0-9]*)=(.*)$", spec)
    if m and m.group(2).startswith("@"):
        spec = m.group(2)
    if not spec.startswith("@"):
        return None
    rel = spec[1:].strip()
    pkg = rel.split("/", 1)[0]
    if not pkg or (root / pkg).is_dir():
        return None
    return pkg


def declared_dependencies(root: Path, package: str) -> set:
    """The package ids `<root>/<package>/index.json` declares in `requires` and `dependsOn` (a
    requirement's version suffix, if any, is not part of the id)."""
    try:
        content = (json.loads((root / package / "index.json").read_text(encoding="utf-8"))
                   .get("content") or {})
    except (OSError, ValueError, AttributeError):
        return set()
    ids = set()
    for key in ("requires", "dependsOn"):
        for entry in content.get(key) or []:
            if isinstance(entry, str) and (m := re.match(r"\s*([A-Za-z0-9_.\-]+)", entry)):
                ids.add(m.group(1))
    return ids


def resolve_upstream(spec: str, roots) -> "Path | None":
    """`@X/rest` against each upstream root, with the same single-file shorthand as the in-tree
    branch of resolve_spec. None when no root carries it."""
    spec = spec.strip()
    m = re.match(r"^([A-Za-z][A-Za-z0-9]*)=(.*)$", spec)
    if m:
        spec = m.group(2)
    rel = spec[1:].strip()
    for up in roots:
        target = Path(up) / rel
        if target.is_dir():
            return target
        if target.with_suffix(".cs").is_file():
            return target.with_suffix(".cs")
    return None


def apply_unresolved_foreign(result: dict, unresolved_foreign: dict) -> list:
    """Every NodeType with an unresolved cross-repository spec FAILS, the spec leading its errors
    (so the verdict line names the path, not the CS0246 it causes) — whatever its compile said.
    Returns the (node, line) pairs to print."""
    printed = []
    for name, misses in sorted(unresolved_foreign.items()):
        lead = [f"unresolved cross-repository source `{spec}`: {why}" for spec, why in misses]
        result[name] = ("fail", lead + list(result.get(name, ("", []))[1]))
        printed += [(name, line) for line in lead]
    return printed


def resolve_sources(json_path: Path, node: dict, root: Path, unresolved: "list | None" = None) -> frozenset:
    """The `.cs` files one NodeType compiles. `unresolved`, when given, receives
    `(spec, reason)` for every cross-repository `@X/…` spec that resolved nowhere."""
    nd = node_dir(json_path)
    repo = json_path.relative_to(root).parts[0]
    content = node.get("content") or {}
    sources = content.get("sources")
    dirs = []
    if not sources:
        # default (sources == null): own Source subtree ONLY — this matches the mesh exactly.
        # 🚨 Do NOT re-add the partition-root Source here: the gate used to include it, which let
        # 28 NodeTypes compile green locally while failing on-mesh with CS0246 (2026-07-24) — the
        # mesh resolves nothing beyond the declared `sources`. A type that needs the partition
        # model must DECLARE it (e.g. "shared=@<Plugin>/Source").
        dirs.append(nd / "Source")
    else:
        for spec in sources:
            if not isinstance(spec, str):
                continue
            pkg = foreign_package(spec, root)
            if pkg is not None:
                # Another repository's package — see "cross-repository shared source" above.
                roots = upstream_source_roots()
                if pkg not in declared_dependencies(root, repo):
                    reason = (f"`{pkg}` is not a package of this tree and `{repo}/index.json` does not "
                              f"declare it in `requires`/`dependsOn` — declare it, so the install puts "
                              f"`{pkg}` beside `{repo}` and the mesh can resolve this source")
                elif (d := resolve_upstream(spec, roots)) is not None:
                    dirs.append(d)
                    continue
                elif not roots:
                    reason = (f"`{pkg}` ships from another repository and no upstream source root is "
                              f"available — CI unpacks it from the upstream seal (MW_UPSTREAM_SOURCES, "
                              f"node-repo-compile-check.yml); locally check out MeshWeaver.Plugins beside "
                              f"this repo, or pass --upstream-sources <dir>")
                else:
                    reason = (f"no upstream source root carries `{spec.split('@', 1)[1].strip()}` "
                              f"(searched: {', '.join(str(r) for r in roots)})")
                if unresolved is not None:
                    unresolved.append((spec.strip(), reason))
                continue
            d = resolve_spec(spec, nd, root)
            if d is not None:
                dirs.append(d)
    dirs.append(nd / "Test")             # the mesh ALWAYS also queries the type's own Test subtree
    cs = set()
    for d in dirs:
        if d.is_dir():
            cs.update(str(p.resolve()) for p in d.rglob("*.cs"))
        elif d.is_file() and d.suffix == ".cs":
            cs.add(str(d.resolve()))
    return frozenset(cs)


# ── the configuration lambda (NOT a .cs file — and that is exactly why it broke prod) ──────────────

def config_lambda(node: dict):
    """The NodeType's hub-configuration lambda source, or None.

    🚨 THIS IS CODE, and until 2026-08-09 nothing on earth compiled it. It lives in the node JSON
    (`content.configuration`) rather than in a `.cs` file, so a repo-wide grep finds it but no
    compiler ever sees it: not `dotnet build` (node trees are `<None>` content), and not this gate,
    which resolved only `Source/`+`Test/` subtrees. The portal compiles it at RUNTIME —
    `MeshNodeCompilationService` passes `NodeTypeDefinition.Configuration` to
    `DynamicMeshNodeAttributeGenerator.GenerateAttributeSource`, which drops it into a generated
    `ConfigureHub` method.

    That hole took down all three production portals on 2026-08-09. MeshWeaver's `eafd353ed` deleted
    the `AddTracking()` extension on `MessageHubConfiguration`; `SocialMedia/Post`, `Profile` and
    `PostsHub` each still called it from this field. CI was green — the sibling repo's copy of this
    gate reported 22/22 clean on that very tree — and the break surfaced only on the next framework
    bump, which recompiles every dynamic NodeType at once: `SocialMedia/Post` → CompileError, its
    three dependents → UpstreamFailed, and `DynamicTypePreWarmer: REFUSING READINESS`. 39 of this
    repo's NodeTypes carry such a lambda; none of them had ever been compiled either.

    `Configuration` is the field the dynamic-compile path actually reads; `HubConfiguration` is its
    sibling on the same record, so it is honoured as a fallback rather than silently ignored.
    """
    content = node.get("content") or {}
    for field in ("configuration", "hubConfiguration"):
        value = content.get(field)
        if isinstance(value, str) and value.strip():
            return value.strip()
    return None


def config_check_source(lambda_src: str) -> str:
    """Reproduce the `ConfigureHub` method `DynamicMeshNodeAttributeGenerator` generates around the
    lambda, so Roslyn type-checks it against the SAME surface the mesh will.

    Mirrors `GenerateAttributeSource`: `var result = config;` → `result.AddMeshDataSource();` → the
    user lambda bound to `Func<MessageHubConfiguration, MessageHubConfiguration>` → applied. The
    generated `MeshNodeProviderAttribute` subclass, its `Nodes` property and the optional
    `AddContentCollections(…)` block are deliberately NOT reproduced: all three are built from node
    METADATA (path/name/icon, the `contentCollections` list), never from authored code, so they
    cannot carry a user break — while constructing them here would add ref-set requirements that
    could only produce FALSE failures. The lambda is the authored part, and the lambda is what this
    compiles.

    Global namespace, matching the mesh: node `.cs` files declare no namespace, so their types are
    resolved by simple name from here exactly as they are in the generated file.

    The lambda is emitted VERBATIM at column 0 — deliberately never re-indented. C# raw string
    literals (`\"\"\"…\"\"\"`) strip indentation relative to their closing delimiter, so shifting the
    text would silently change the VALUE of any such string inside the lambda. The mesh drops it in
    unmodified too, so verbatim is both the safe choice and the faithful one."""
    return "\n".join(text for text, _ in config_check_lines(lambda_src)) + "\n"


# The NodeType's `configuration` lambda has no authored FILE — it is C# inside the node's JSON, on
# `content.configuration`. So it cannot carry a path, and saying so is better than saying nothing:
# its lines are attributed to CONFIGURATION_ORIGIN with the line number WITHIN the lambda, which is
# what an author needs to find it. The generated wrapper around it is the gate's own and carries
# None, exactly like the import block's standard half.
CONFIGURATION_ORIGIN = "<configuration lambda>"


def config_check_lines(lambda_src: str):
    """The ConfigureHub check as (text, origin) pairs — the lambda's own lines attributed to it."""
    out = [
        ("// Generated by compile-check.py — reproduces the ConfigureHub method that", None),
        ("// DynamicMeshNodeAttributeGenerator.GenerateAttributeSource builds around the NodeType's", None),
        ("// `configuration` lambda, so the lambda is type-checked before it can reach a portal.", None),
        ("internal static class __MeshWeaverConfigurationCheck", None),
        ("{", None),
        ("    private static MessageHubConfiguration ConfigureHub(MessageHubConfiguration config)", None),
        ("    {", None),
        ("        var result = config;", None),
        ("        result = result.AddMeshDataSource();", None),
        ("        Func<MessageHubConfiguration, MessageHubConfiguration> userConfig =", None),
    ]
    # Emitted VERBATIM and at column 0 — see the docstring above; only the provenance is added.
    lambda_lines = lambda_src.split("\n")
    for n, line in enumerate(lambda_lines, 1):
        last = n == len(lambda_lines)
        out.append((line + (";" if last else ""), (CONFIGURATION_ORIGIN, n)))
    out += [
        ("        result = userConfig(result);", None),
        ("        return result;", None),
        ("    }", None),
        ("}", None),
    ]
    return out


# ── reference assemblies ───────────────────────────────────────────────────────────────────────────

def _line_behind(core: "Path | str", rev: str) -> "tuple[int, str] | None":
    """How far `rev` is behind the framework's own delivery line, as (commits, remote ref).

    Core delivers more than one line (`.github/delivery-lines.json`: `main` is the default line,
    `main3` the previous major), and a checkout of one line is NOT stale merely because another
    line moved — measured against `origin/main` alone, every current `main3` checkout was refused
    as hundreds of commits behind once `main` became v4. The lines are read from the checkout's own
    copy of the file (a tree that predates it has the one line, `main`).

    `rev`'s line is the line whose tip CONTAINS it. Among several (a commit older than the fork is in
    both), the one it is fewest commits behind. When no line contains it (local commits on top), it is
    the line it carries the fewest commits beyond — the line it was branched from. Containment, not
    a bare minimum over every line: a line `rev` merely has IN it (a retired line reachable from the
    current one counts 0 for every checkout) must never answer for it, and a stale checkout must be
    measured, and told to pull, against its own line. None when no line's remote ref resolves."""
    core = Path(core)
    branches = ["main"]
    lines_file = core / ".github" / "delivery-lines.json"
    if lines_file.exists():
        try:
            doc = json.loads(lines_file.read_text(encoding="utf-8"))
            declared = [ln.get("branch") for ln in doc.get("lines", []) if isinstance(ln, dict) and ln.get("branch")]
            if declared:
                branches = declared
            else:
                print(f"  ({lines_file} declares no line; measuring against origin/main)", file=sys.stderr)
        except (OSError, ValueError, AttributeError) as exc:
            print(f"  ({lines_file} could not be read ({exc}); measuring against origin/main)", file=sys.stderr)

    def count(spec: str) -> "int | None":
        r = subprocess.run(["git", "-C", str(core), "rev-list", "--count", spec],
                           capture_output=True, text=True, timeout=15)
        n = r.stdout.strip()
        return int(n) if r.returncode == 0 and n.isdigit() else None

    containing, beyond = [], []
    for branch in branches:
        ref = f"origin/{branch}"
        behind, ahead = count(f"{rev}..{ref}"), count(f"{ref}..{rev}")
        if behind is None or ahead is None:
            continue
        (containing if ahead == 0 else beyond).append((behind, ahead, ref))
    if containing:
        behind, _, ref = min(containing)
        return behind, ref
    if beyond:
        behind, _, ref = min(beyond, key=lambda t: (t[1], t[0]))
        return behind, ref
    return None


def _refuse_if_sibling_stale(core: "Path | str") -> None:
    """Refuse a verdict when the framework checkout is behind its remote.

    Every `src/` project compiles against this checkout, so a stale one silently changes the
    compiler's inputs — and CI checks core out FRESH while a developer machine does not.
    MEASURED 2026-08-29, twice within an hour by two independent sessions:

      * 20 commits behind -> phantom RED: `Ambiguous project name
        'MeshWeaver.Markdown.Collaboration'`, because the project core had DELETED was still on
        disk here as well as in the branch under test.
      * 22 commits behind -> false GREEN: `dotnet build` and this gate both passed while being
        structurally incapable of seeing a dangling ProjectReference to that same deleted
        project. It was reported as gate coverage. `main` then failed 24 of 39 jobs and NOTHING
        published to the registry for ANY package.

    A gate that answers confidently from the wrong inputs is worse than one that refuses.

    It never fetches — a silent network call inside a gate is its own trap, and an unreachable
    remote must not read as "current". When freshness cannot be determined (no git, no
    `origin/main`, path gone) it says so and continues: refusing on "cannot tell" would break
    every offline and container run, and CI is not exposed to this hazard anyway.
    """
    # CI is not exposed to this hazard — it checks the framework out FRESH for every run — and a
    # gate that can refuse there is a gate that can break the build for a reason unrelated to the
    # change under test. So it is a no-op on a runner, by construction rather than by argument.
    if os.environ.get("CI") or os.environ.get("GITHUB_ACTIONS"):
        return
    core = Path(core)
    try:
        behind = _line_behind(core, "HEAD")
    except Exception as exc:
        print(f"  (framework freshness unchecked for {core}: {exc})", file=sys.stderr)
        return
    if behind is None:
        return                                   # not a git repo / no line's remote ref — CI's case
    n, ref = behind
    if n > 0:
        print(
            f"\n\u2717 REFUSING TO RUN: the framework checkout is {n} commit(s) behind its remote.\n"
            f"    {core}\n\n"
            "  Every src/ project compiles against it, so this gate's verdict would be meaningless.\n"
            "  This exact staleness has produced BOTH a phantom failure and a false pass.\n\n"
            f"  Fix:  git -C {core} pull --ff-only origin {ref.removeprefix('origin/')}", flush=True)
        # Its own code, not 1 (#6567): "your NodeTypes are broken" and "this run could not answer"
        # must never be the same exit status. Raised, so a script that imports discover_refs exits
        # with the same code.
        sys.exit(refuse(EXIT_REFUSED_STALE, f"framework checkout {core} is {n} commit(s) behind {ref}"))



# 🚨 A HOST-BUILT REFERENCE SET IS DECLARED, NEVER INFERRED. CI's reference set is the
# platform IMAGE's /app (plus its shared frameworks). Those assemblies are container-built for linux, so
# on a Mac they compile but cannot be EXECUTED, and `run-node-tests.py` rightly refuses them (#5080). A
# core `src/*/bin` build CAN run, but a library's bin holds only its own assembly. Without
# System.Reactive.dll it is refused as short, also rightly. That left a Mac no set it could verify
# against. `build-host-reference-set.py` publishes the image's own closure (the tester, plus the
# portal when a MeshWeaver.Plugins checkout is named) on this host into ONE flat directory, and writes
# this manifest beside it. The manifest is the only thing that lets a flat directory without
# System.Private.CoreLib.dll count as complete. Without it, the same directory reads as an image
# extraction that is MISSING its shared frameworks, and stays refused.
HOST_REFERENCE_SET_MANIFEST = "meshweaver-reference-set.json"
HOST_REFERENCE_SET_LAYOUT = "host-build"


def read_host_reference_set(refs_dir) -> "dict | None":
    """The manifest of a host-built reference set at `refs_dir`, or None when there is none.

    A manifest that exists but does not declare the host-build layout is an ERROR, not a None. A file
    that is there and says something else must not quietly turn the directory back into an "image"."""
    path = Path(refs_dir) / HOST_REFERENCE_SET_MANIFEST
    if not path.is_file():
        return None
    try:
        manifest = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        sys.exit(refuse(EXIT_REFUSED_REFS, f"{path} is not readable JSON ({exc})"))
    if not isinstance(manifest, dict) or manifest.get("layout") != HOST_REFERENCE_SET_LAYOUT:
        sys.exit(refuse(EXIT_REFUSED_REFS,
                        f"{path} does not declare layout '{HOST_REFERENCE_SET_LAYOUT}' "
                        f"(got {manifest.get('layout') if isinstance(manifest, dict) else manifest!r})"))
    return manifest


def _refuse_if_host_build_stale(manifest: dict) -> None:
    """A host-built set records the core commit it was published from; refuse when the checkout it
    came from has moved past that commit on its delivery line (`_line_behind`). Same hazard and same exit code as a
    stale sibling checkout (`_refuse_if_sibling_stale`): the set is a snapshot, and a snapshot older
    than main answers about a framework CI no longer runs."""
    if os.environ.get("CI") or os.environ.get("GITHUB_ACTIONS"):
        return
    core, sha = manifest.get("coreRoot"), manifest.get("coreSha")
    if not core or not sha:
        print("  (host-built reference set names no core commit; freshness unchecked)", file=sys.stderr)
        return
    try:
        behind = _line_behind(core, sha)
    except Exception as exc:
        print(f"  (host-built reference set freshness unchecked for {core}: {exc})", file=sys.stderr)
        return
    if behind is None:
        print(f"  (host-built reference set freshness unchecked: no delivery line's remote ref in {core} contains a count for {sha[:12]})", file=sys.stderr)
        return
    n, ref = behind
    if n > 0:
        print(f"\n✗ REFUSING TO RUN: the host-built reference set was published from core {sha[:12]},\n"
              f"  which is {n} commit(s) behind {ref} in {core}.\n\n"
              "  Fix:  update that checkout, then rebuild the set:\n"
              f"    python3 {core}/.github/scripts/build-host-reference-set.py", flush=True)
        sys.exit(refuse(EXIT_REFUSED_STALE, f"host-built reference set is {n} commit(s) behind {ref}"))


def _report_framework_provenance(refs: dict, ref_roots) -> None:
    """Say WHICH framework this verdict was measured against, on every run.

    🚨 A GATE'S VERDICT IS ONLY MEANINGFUL WITH ITS INPUT. This gate's answer depends on framework
    assemblies that move INDEPENDENTLY of the diff under test, so the same commit can be red and
    then green with nothing changed — and without the input printed, that is indistinguishable
    from "the diagnosis was wrong".

    MEASURED 2026-08-29, and it cost two sessions hours:

      * A core carve-out deleted `CommentsExtensions` from source, but the ACR image still carried
        it inside `MeshWeaver.Graph`. The gate reported `CS0433: exists in both …` — a duplicate
        that existed only in the stale INPUT. It went SUCCESS on the identical diff once a
        post-carve-out image published. Same diff, different input, opposite verdict.
      * A sibling core checkout 22 commits behind produced a false GREEN; one 20 behind produced a
        phantom RED. See `_refuse_if_sibling_stale`.

    The staleness REFUSAL above covers the local checkout, where freshness is knowable. A container
    image's contents cannot be compared to a remote the same way, so the honest guard there is
    provenance: print what was resolved, so a surprising verdict can be checked against its input
    in one line instead of being argued about.
    """
    roots = [str(r) for r in (ref_roots or [])]
    where = roots[0] if roots else "(unknown)"
    digest = os.environ.get("MW_IMAGE_DIGEST") or os.environ.get("MW_TEST_IMAGE") or ""
    line = f"framework: {len(refs)} ref assemblies from {where}"
    if digest:
        line += f"  image={digest}"
    print(line)

# Assemblies that are COMPILER-TIME TOOLING, never a reference: Roslyn source generators and analyzers
# ship beside the real assemblies (the tester image lays the SDK's generators out under
# `sdk-generators/`, MeshWeaver#2905) and they carry INTERNAL copies of the public types they
# generate code for — `System.Text.Json.SourceGeneration.dll` declares its own
# `JsonSerializerDefaults`/`JsonIgnoreCondition`. Handed to the compiler as a reference beside
# `System.Text.Json.dll`, every NodeType naming those types fails CS0433 "exists in both"
# (Reinsurance #145: Ifrs17/Engine, UWDeepfield/TreatyRenewalTracking; Manufacturing run 212:
# 12 of 15 types). A generator is consumed through the analyzer channel, never as a reference.
_TOOLING_DIR_PARTS = {"sdk-generators", "analyzers"}
_TOOLING_NAME_SUFFIXES = (".SourceGeneration.dll", ".Generators.dll", ".Generator.dll",
                          ".Analyzers.dll", ".Analyzer.dll", ".CodeFixes.dll")


def is_reference_assembly(path: str) -> bool:
    """False for a Roslyn generator/analyzer assembly — by its directory or by its name."""
    parts = set(Path(path).parts)
    if parts & _TOOLING_DIR_PARTS:
        return False
    return not os.path.basename(path).endswith(_TOOLING_NAME_SUFFIXES)


def discover_refs(refs_arg):
    """Return ({name.dll: path}, search_roots, layout). If --refs is a dir, glob its *.dll. Else
       auto-discover the sibling core build (Debug preferred, else Release), deduped preferring the
       OWN project dir + newest. `search_roots` is the base dir(s) `discover_ai_refs` then scans for
       the Microsoft.Extensions.AI assemblies (which live under `test/*/bin`, not `src/*/bin`).

       `layout` is which of the three documented shapes the set came from, and it decides what a
       COMPLETE set means (see `short_reference_set_refusal`): `"image"` — a FLAT directory of
       assemblies extracted from the platform image (`--image`'s cache, CI's `refs/`), whose
       contents are CONTAINER-built and therefore need the image's shared frameworks too; or
       `"source-build"` — the per-project `<proj>/bin/<cfg>/net11.0` layout of a core checkout
       built on this host with the SDK, which needs the reference pack and no shared frameworks; or
       `"host-build"` — a FLAT directory carrying `HOST_REFERENCE_SET_MANIFEST`: the image's
       closure published on this host by `build-host-reference-set.py`. Like a source build it
       needs the reference pack and no shared frameworks, and unlike an image extraction the
       suites built against it can be EXECUTED here."""
    layout = "source-build"
    if refs_arg:
        # Prefer the PRECISE per-project output glob (the same clean set auto-discovery uses below):
        # <refs>/<proj>/bin/(Debug|Release)/net11.0/*.dll. A bare recursive **/*.dll also sweeps
        # obj/ intermediates, bin/.../ref/ metadata-only reference assemblies and runtimes/<rid>/
        # copies; on some CI runners that larger set deduped by filename to a mix that OMITTED the
        # real framework assemblies, so every NodeType failed CS0246 'MeshWeaver' could not be found
        # (green locally, red in CI with the SAME ~100 ref count). Fall back to recursive when refs
        # points at a FLAT assemblies dir (no src/*/bin layout), the other documented --refs usage.
        dlls = []
        for cfg in ("Debug", "Release"):
            dlls = glob.glob(os.path.join(refs_arg, "*", "bin", cfg, TARGET_FRAMEWORK, "*.dll"))
            if dlls:
                break
        if not dlls:
            dlls = glob.glob(os.path.join(refs_arg, "**", "*.dll"), recursive=True)
            # A flat assemblies dir is the platform-image extraction UNLESS it declares otherwise.
            # The one declaration is the manifest `build-host-reference-set.py` writes: the same
            # closure, published on THIS host with the SDK. It is read, never inferred —
            # "no System.Private.CoreLib.dll" is also exactly what a SHORT image extraction looks
            # like, and that one must stay refused.
            host_build = read_host_reference_set(refs_arg)
            layout = HOST_REFERENCE_SET_LAYOUT if host_build is not None else "image"
        else:
            host_build = None
        if host_build is not None:
            print(f"layout: host-built reference set ({host_build.get('rid', '?')}, core "
                  f"{str(host_build.get('coreSha') or '?')[:12]}"
                  + (f", plugins {str(host_build['pluginsSha'])[:12]}" if host_build.get("pluginsSha") else "")
                  + (", built from UNCOMMITTED core changes" if host_build.get("coreDirty") else "") + ")")
            _refuse_if_host_build_stale(host_build)
        else:
            # `--refs <core>/src` is the documented form, so the checkout is its parent.
            _refuse_if_sibling_stale(Path(refs_arg).resolve().parent)
        search_roots = [refs_arg]
    else:
        # Auto-discover the sibling built core. In a worktree ROOT is under `.worktrees/<name>`, so
        # try the main checkout's sibling too, and the canonical ~/code/MeshWeaver.
        candidates = [
            ROOT.parent / "MeshWeaver",                       # standalone checkout sibling
            ROOT.parent.parent / "MeshWeaver",               # from .worktrees/<name>
            ROOT.parent.parent.parent / "MeshWeaver",        # deeper worktree nesting
            Path(os.path.expanduser("~/code/MeshWeaver")),
        ]
        dlls = []
        core_used = None
        for core in candidates:
            for cfg in ("Debug", "Release"):
                dlls = glob.glob(str(core / "src" / "*" / "bin" / cfg / TARGET_FRAMEWORK / "*.dll"))
                if dlls:
                    core_used = core
                    break
            if dlls:
                break
        if core_used is not None:
            _refuse_if_sibling_stale(core_used)
        search_roots = [core_used] if core_used else list(candidates)
    excluded = [d for d in dlls if not is_reference_assembly(d)]
    if excluded:
        print(f"refs: excluded {len(excluded)} compiler-tooling assembl(ies) (generators/analyzers are not references): "
              + ", ".join(sorted({os.path.basename(d) for d in excluded})))
    dlls = [d for d in dlls if is_reference_assembly(d)]
    seen = {}
    for dll in dlls:
        n = os.path.basename(dll)
        proj = os.path.basename(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(dll)))))
        own = (proj + ".dll") == n
        if n not in seen:
            seen[n] = (dll, own)
        else:
            cur_dll, cur_own = seen[n]
            if (own and not cur_own) or (own == cur_own and os.path.getmtime(dll) > os.path.getmtime(cur_dll)):
                seen[n] = (dll, own)
    # Absolutize: refs are written as <HintPath> into a check.csproj that `dotnet build` runs from a
    # TEMP dir, so a RELATIVE path (what a relative `--refs ../MeshWeaver/src` glob yields — the CI
    # invocation) would resolve against that temp dir, load nothing, and every NodeType would fail
    # CS0246 'MeshWeaver' could not be found (green locally with an ABSOLUTE --refs, red in CI). The
    # source .cs files are already resolve()d (see collect); do the same for refs.
    return {n: os.path.abspath(p) for n, (p, _) in seen.items()}, search_roots, layout


# 🚨 A SHORT REFERENCE SET IS REFUSED, NEVER FILLED WITH A GUESS (#4404; MeshWeaver.Plugins#1911),
# the same shape as MODULE_REFS_NOT_IN_IMAGE below, one layer down. Two holes used to be papered
# over silently:
#
#   * NO SHARED FRAMEWORKS. A refs dir extracted from `/app/.` alone never carries
#     System.Private.CoreLib.dll, so the run never entered implementation-framework mode. /app's
#     assemblies are container-built and reference System.Private.CoreLib's identity DIRECTLY,
#     which the SDK reference pack cannot resolve — so a pristine `main` reported 17 NodeTypes
#     broken with CS0012, naming the CONTENT.
#   * NO System.Reactive. The csproj filled that hole with a NuGet version — first a literal that
#     lagged the platform's Rx major (6.1.0 against 7.0.0: 43 of 89 NodeTypes "broken" with
#     CS1705), then a version read from Directory.Packages.props. Even a correctly derived version
#     is a GUESS about what the image carries, and a guess that compiles is a confident answer to a
#     question this gate cannot ask.
#
# Both produce a CONFIDENT WRONG ANSWER that accuses the content, and the natural response is to
# "fix" source that was never broken. A gate that cannot answer must say so. In CI the set is
# always complete (ci.yml copies /app/. AND /usr/share/dotnet/shared/.), so this never fires there;
# it exists for the hand-run that first found #1911.
def fetch_refs_missing(scripts) -> str | None:
    """The refusal for `--image` when `fetch-refs.py` is not beside this script, or None (#9033).

    `--image` resolves the reference set through `fetch-refs.py` loaded from THIS script's
    directory. Core ships it beside compile-check.py; a launcher that fetched compile-check.py ALONE
    (a satellite's `.platform-scripts/<ref>/`) must fetch it — and the `resolve-platform.py` it
    loads — the same way. Without this check the run died on a bare FileNotFoundError traceback."""
    if (scripts / "fetch-refs.py").is_file():
        return None
    return (
        f"error: --image loads fetch-refs.py from {scripts}, and it is not there.\n"
        "  A launcher that fetched compile-check.py alone must fetch fetch-refs.py and\n"
        "  resolve-platform.py beside it (core .github/scripts — e.g. `platform-script.py fetch-refs.py`),\n"
        "  or pass --refs <dir> (build-host-reference-set.py on a Mac, or a fetch-refs.py cache dir).")


def short_reference_set_refusal(refs, layout: str, where: str = "the reference set") -> str | None:
    """The message refusing a reference set that cannot answer the question, or None. Pure."""
    if layout == "image" and "System.Private.CoreLib.dll" not in refs:
        return (
            f"error: {where} came out of the platform image but carries NO shared frameworks —\n"
            "  System.Private.CoreLib.dll is missing, so this run would compile against the SDK's\n"
            "  reference pack instead of the assemblies the mesh actually loads.\n"
            "  The image's assemblies are CONTAINER-built and reference System.Private.CoreLib's\n"
            "  identity directly, which the ref pack cannot resolve: every NodeType binding one\n"
            "  fails CS0012 naming the CONTENT, which reads as the repository breaking when the real\n"
            "  fault is a short reference set (#1032, #1911). Refusing to report those as breaks.\n"
            "\n  Refill the cache — fetch-refs.py copies /usr/share/dotnet/shared out of the image\n"
            "  the way ci.yml does:\n"
            "    python3 .github/scripts/fetch-refs.py --force   (beside this script; a node repo's\n"
            "    launcher: its scripts/fetch-refs.py --force)\n"
            "  (a dir filled before #1911 is refilled by itself; --force refills one passed by hand.)")
    if "System.Reactive.dll" not in refs:
        return (
            f"error: {where} carries NO System.Reactive.dll.\n"
            "  Every MeshWeaver assembly binds Rx, so without it the NodeTypes that reach\n"
            "  MeshWeaver.Messaging.Hub / Mesh.Contract / Graph cannot be compiled at all.\n"
            "  This gate does NOT restore a NuGet version to fill the hole: a pin here lagged the\n"
            "  platform's Rx major and reported 43 of 89 NodeTypes broken with CS1705, naming the\n"
            "  CONTENT (#1911), and even a derived version is a guess about what the image carries.\n"
            "\n  Use a complete set instead:\n"
            "    python3 scripts/compile-check.py --image   # the platform image's own Rx\n"
            "    python3 <core>/.github/scripts/build-host-reference-set.py   # the same closure, "
            "built on this host")
    return None


# 🚨 THE MODULE ASSEMBLIES THAT LEFT THE PLATFORM IMAGE. These three are registry-served, so the
# pinned image's `/app` does NOT carry them any more (MeshWeaver#2276 moved MeshWeaver.AI out,
# #3175 made Markdown.Collaboration single-producer, and Maps followed). CI tops the reference set
# up from THIS run's module bundles and then asserts each one is present, because the failure mode
# is a misdirection: every NodeType binding a missing module fails with CS0246/CS0103 naming the
# CONTENT, which reads exactly like this repo breaking.
#
# Nothing did that locally, so `--image` — documented as "what CI uses and what actually ships" —
# reported 15 phantom breaks on a pristine checkout of a green `main` (AppleMaps/Gallery,
# Collaboration/Review, Cornerstone/Pricing, Edu/PromptCell, GoogleMaps/Gallery, Hosting/Backup,
# Hosting/Deployment, Hosting/FleetConsole, Hosting/InstanceAction, Hosting/InstanceRequest,
# Hosting/PlatformBuildInbox, MyAi/Panel, OpenStreetMap/Gallery, Providers/ProvidersApp,
# RolePlay/Story). A gate that is red on green main is a gate people learn to ignore.
MODULE_REFS_NOT_IN_IMAGE = ("MeshWeaver.AI", "MeshWeaver.Markdown.Collaboration", "MeshWeaver.Maps")

# The ONE target framework the build-output globs below (and run-node-tests.py's, which imports this
# module) look under. It used to be a literal in a dozen places, so a framework bump left a stale
# copy globbing the old folder and finding nothing.
TARGET_FRAMEWORK = "net11.0"


def sibling_plugins_checkouts():
    """Candidate MeshWeaver.Plugins checkouts beside this one — where the registry-served module
    projects (MODULE_REFS_NOT_IN_IMAGE) are built since they left core's src/. One list, shared by
    discover_module_refs and run-node-tests.py's sibling_plugin_refs.

    `MW_PLUGINS_CHECKOUTS` (os.pathsep-separated) REPLACES the guesses; set to the empty string it
    means "no sibling at all". The exit-code self-test sets it empty: without that, a developer
    machine with a built ~/code/MeshWeaver.Plugins satisfies the "reference set missing the
    registry-served modules" fixture from the HOST, the refusal never fires, and the self-test is
    red on exactly the machines the sibling search was added for (MeshWeaver#9629)."""
    override = os.environ.get("MW_PLUGINS_CHECKOUTS")
    if override is not None:
        return [Path(p) for p in override.split(os.pathsep) if p.strip()]
    return [
        ROOT.parent / "MeshWeaver.Plugins",
        ROOT.parent.parent / "MeshWeaver.Plugins",
        Path(os.path.expanduser("~/code/MeshWeaver.Plugins")),
    ]


def _newest_source_mtime(project_dir: Path) -> float:
    """Newest mtime of any file under a project directory, its bin/ and obj/ output excluded."""
    newest = 0.0
    for dirpath, dirnames, filenames in os.walk(project_dir):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
        for f in filenames:
            try:
                newest = max(newest, os.path.getmtime(os.path.join(dirpath, f)))
            except OSError:
                pass
    return newest


def discover_module_refs(search_roots, include_repo_build: bool = True, plugins_roots=None,
                         tree=None, stale=None):
    """Locate the MODULE assemblies that are no longer in the platform image. CI supplies them in
       the flat `--refs` dir (unpacked from the run's module bundles); locally they come from this
       repo's own `src/<Module>/bin/{Release,Debug}/net11.0/`, since all three are built HERE.
       Returns {name.dll: abspath} for whatever was found — the caller decides what a miss means.
       Prefers Release over Debug, and the newest file within a tier.

       `include_repo_build=False` restricts the search to `search_roots`, so the result is a
       function of the argument alone — what the self-test needs to prove the guard can fire on a
       short reference set even on a machine whose src/ HAS been built.

       🚨 A module the TREE UNDER TEST owns (`<tree>/src/<Module>/<Module>.csproj`) is taken only
       from that tree's own bin, or from a flat reference dir (CI's module artifacts) — never from a
       sibling checkout or a bystander bin, and never when that own build is OLDER than the module's
       sources (MeshWeaver#9677: a worktree with no AI build silently compiled against the primary
       checkout's three-week-old MeshWeaver.AI.dll and reported two false reds). Such a module is left
       out, so the caller's missing-module refusal fires and prints the build command; `stale`, when
       a dict, receives {name.dll: why} for each one left out. `tree` defaults to ROOT when
       `include_repo_build`, else no tree owns anything (the result is a function of the arguments)."""
    found = {}   # name -> (path, release, mtime)
    if tree is None and include_repo_build:
        tree = ROOT
    owned = {name for name in MODULE_REFS_NOT_IN_IMAGE
             if tree is not None and (Path(tree) / "src" / name / f"{name}.csproj").is_file()}
    owned_candidates: dict = {}   # name.dll -> [(path, release, mtime)] — own bin + flat artifacts only

    def consider(dll, release):
        n = os.path.basename(dll)
        if os.path.splitext(n)[0] not in MODULE_REFS_NOT_IN_IMAGE:
            return
        try:
            mt = os.path.getmtime(dll)
        except OSError:
            return
        if os.path.splitext(n)[0] in owned:
            owned_candidates.setdefault(n, []).append((dll, release, mt))   # judged below, never by mtime alone
            return
        cur = found.get(n)
        if cur is None or (release and not cur[1]) or (release == cur[1] and mt > cur[2]):
            found[n] = (dll, release, mt)

    # This repo's own build output first — the three projects live in src/ here.
    if include_repo_build or tree is not None:
        own_root = Path(tree) if tree is not None else ROOT
        for name in MODULE_REFS_NOT_IN_IMAGE:
            for cfg in ("Release", "Debug"):
                for dll in glob.glob(str(own_root / "src" / name / "bin" / cfg / TARGET_FRAMEWORK / f"{name}.dll")):
                    consider(dll, cfg == "Release")
    # …and the sibling MeshWeaver.Plugins checkout, where these projects now live. `plugins_roots`
    # overrides the candidates (the self-test passes its fixture, so no host build can leak in).
    if plugins_roots is None:
        plugins_roots = sibling_plugins_checkouts() if include_repo_build else []
    for base in plugins_roots:
        for name in MODULE_REFS_NOT_IN_IMAGE:
            if name in owned:
                continue                   # the tree under test builds it: a sibling's copy is another tree
            for cfg in ("Release", "Debug"):
                for dll in glob.glob(str(Path(base) / "src" / name / "bin" / cfg / TARGET_FRAMEWORK / f"{name}.dll")):
                    consider(dll, cfg == "Release")
    # …then anything the reference roots already carry (CI's flat dir, a sibling checkout's bins).
    for root in search_roots:
        if not root:
            continue
        root = Path(root)
        for name in MODULE_REFS_NOT_IN_IMAGE:
            for dll in glob.glob(str(root / f"{name}.dll")):
                consider(dll, True)
            if name in owned:
                continue                   # a flat dir is an artifact set; a bin under it is someone's build
            for cfg in ("Release", "Debug"):
                for dll in glob.glob(str(root / "**" / "bin" / cfg / TARGET_FRAMEWORK / f"{name}.dll"),
                                     recursive=True):
                    consider(dll, cfg == "Release")
    # An owned module's own build must not be older than its sources (a flat artifact is exempt: it
    # carries no source to compare against, and CI builds it from this very tree). A stale own build
    # is dropped BEFORE choosing, so a usable flat artifact still wins over it whatever their mtimes.
    for name in sorted(owned):
        own_bin = (Path(tree) / "src" / name / "bin").resolve()
        newest = None
        usable, dropped = [], None
        for cand in owned_candidates.get(f"{name}.dll", []):
            if Path(cand[0]).resolve().is_relative_to(own_bin):
                if newest is None:
                    newest = _newest_source_mtime(Path(tree) / "src" / name)
                if cand[2] < newest:
                    dropped = cand[0]
                    continue
            usable.append(cand)
        if usable:
            found[f"{name}.dll"] = max(usable, key=lambda c: (c[1], c[2]))
        elif isinstance(stale, dict):
            stale[f"{name}.dll"] = (f"{dropped} is older than the newest source under src/{name} — rebuild it"
                                    if dropped else f"the tree under test owns src/{name} but has no build of it")
    # Absolutize — these become <HintPath>s in a csproj that `dotnet build` runs from a TEMP dir.
    return {n: os.path.abspath(p) for n, (p, _, _) in found.items()}


def module_stale_lines(missing_modules, stale: dict) -> str:
    """Why each missing registry-served module was left out (discover_module_refs' `stale`), one line
    each — shared by compile-check and run-node-tests so the two refusals say the same thing."""
    return "".join(f"  {m}.dll: {stale[f'{m}.dll']} (a sibling checkout's copy is never used for it)\n"
                   for m in missing_modules if f"{m}.dll" in stale)


def discover_ai_refs(search_roots):
    """Locate the `Microsoft.Extensions.AI*` assemblies the mesh supplies at runtime but that are
       NOT in the core `src/*/bin` set discover_refs globs (they live under the core's `test/*/bin`
       output and in NuGet). Returns {name.dll: path} for net11.0, or {} if none can be found — in
       which case the AI-using sets stay UNVERIFIABLE. Prefers a build-output dll over a NuGet one,
       newest mtime within a tier."""
    found = {}   # name -> (path, from_build_output, mtime)

    def consider(dll, build_output):
        n = os.path.basename(dll)
        try:
            mt = os.path.getmtime(dll)
        except OSError:
            return
        cur = found.get(n)
        if cur is None or (build_output and not cur[1]) or (build_output == cur[1] and mt > cur[2]):
            found[n] = (dll, build_output, mt)

    for root in search_roots:
        if not root:
            continue
        root = Path(root)
        for cfg in ("Debug", "Release"):
            for dll in glob.glob(str(root / "**" / "bin" / cfg / TARGET_FRAMEWORK /
                                    "Microsoft.Extensions.AI*.dll"), recursive=True):
                consider(dll, True)
        # a flat --refs directory
        for dll in glob.glob(str(root / "Microsoft.Extensions.AI*.dll")):
            consider(dll, True)
    # NuGet fallback (net11.0) only if nothing was found in the build output
    if not found:
        for dll in glob.glob(os.path.expanduser(
                "~/.nuget/packages/microsoft.extensions.ai*/**/lib/net11.0/"
                "Microsoft.Extensions.AI*.dll"), recursive=True):
            consider(dll, False)
    # Absolutize — same reason as discover_refs: these paths become <HintPath>s in a check.csproj
    # that `dotnet build` runs from a TEMP dir, so a RELATIVE path (what a relative `--refs ../refs`
    # glob yields — the CI invocation) resolves against that temp dir, RAR silently DROPS the
    # reference, and every AI-using set fails CS0234 on the Microsoft.Extensions.AI types
    # (green locally with an absolute --refs, red in CI — MeshWeaver.Reinsurance PR #33 hit
    # exactly this with the flat image ref layout).
    return {n: os.path.abspath(p) for n, (p, _, _) in found.items()}


# ── compile ─────────────────────────────────────────────────────────────────────────────────────
# 🚨 THE MESH COMPILES ONE UNIT PER NODETYPE, AND SO DOES THIS GATE (#4711).
#
# `DynamicMeshNodeAttributeGenerator.GenerateAttributeSource` takes the CONCATENATION of a
# NodeType's sources (`NodeCompileShaping.CombineSources` — joined with a blank line, in node-path
# order), strips every file's `using` lines and re-emits them, deduped, at the top of ONE generated
# file. This gate used to hand each source to MSBuild as its OWN `<Compile>` item with a
# `GlobalUsings.cs` alongside: legal C#, and not what ships.
#
# Under `<Nullable>annotations</Nullable>` — what `EmitPipeline.CreateCompilationOptions` sets and
# what this file mirrors when warnings are errors — that difference is not cosmetic. Nullable
# analysis runs only in text that opted in with `#nullable enable`, and in ONE concatenated unit a
# directive in the FIRST file is still in force in the LAST; file-per-`<Compile>` it reaches
# nothing past its own file. Measured on MeshWeaver.Plugins/BusinessRules/Scope, 2026-09-18, same
# tree both ways: this gate said `98 clean` while the bake said `CS8601 12× / CS8602 12×` — 24
# diagnostics in seven committed `Test/Generated/*Proxy.cs` that carry no `#nullable` of their own
# and inherit one from a file sorting ahead of them. The gate could not see them, and the warning
# ratchet then filed the pair under the NODETYPE's name, where nobody who owns it could reproduce
# it. A gate that is blind in one direction is worse than no gate: it is an alibi.
#
# So the unit is built here the way the mesh builds it, and `ConcatenatedUnitParityTest`
# (test/MeshWeaver.Compiler.Pipeline.Test) compares THIS file's output against
# `DynamicMeshNodeAttributeGenerator.ShapeAuthoredSource` directly. Two careful implementations of
# one fold either never converge or never fire, and both are silent — the same reason
# `check-module-platform-floor.py` is pinned to `NuGetVersionComparer`.
UNIT_FILE = "Combined.cs"


def read_source(path) -> str:
    """One node's `.cs` as the mesh holds it: text, with no byte-order mark.

    🚨 `utf-8-sig` is the FAITHFUL read here, not a convenience. .NET's `Encoding.UTF8` writes a
    BOM and `File.ReadAllText` strips it again, so `CodeConfiguration.Code` never carries one.
    Plain `utf-8` keeps U+FEFF as the file's first CHARACTER — harmless at the head of a
    compilation unit, which is why it never mattered while each file WAS a unit, and not harmless
    now that every file after the first lands in the MIDDLE of one. A BOM written mid-file is
    exactly what produced 25 spurious warnings in MeshWeaver.Plugins#2071."""
    return Path(path).read_text(encoding="utf-8-sig", errors="replace")


def node_path_of(path) -> str:
    """The MESH path of a source file: its path under the repo root, without the `.cs`.

    🚨 The join order is part of what gets compiled — a `#nullable enable` in the first file is in
    force in the last — so the gate orders the way `NodeCompileShaping.CollectCompileSources` does:
    by NODE PATH, ordinal. Sorting file paths instead agrees almost always and not always
    (`A/B.cs` vs `A/B.Extra.cs` sort one way as files and the other as node paths, because `.`
    precedes `c` while a prefix precedes its own extension), and "almost always" is not a
    reproduction."""
    p = Path(path)
    try:
        # BOTH sides resolved: `resolve_sources` hands back resolved paths, and on macOS `/tmp` and
        # `/var` are symlinks into `/private`, so comparing a resolved file against an UNRESOLVED
        # root raises and every file silently falls back to its absolute path — which changes the
        # concatenation ORDER, the one thing this function exists to pin.
        return p.resolve().relative_to(Path(ROOT).resolve()).with_suffix("").as_posix()
    except ValueError:
        pass
    # A cross-repository source: its mesh path is its path under the UPSTREAM root it came from
    # (`Process/Source/ProcessModel`), so it sorts into the unit where the mesh puts it.
    for up in upstream_source_roots():
        try:
            return p.resolve().relative_to(up).with_suffix("").as_posix()
        except ValueError:
            continue
    return p.with_suffix("").as_posix()


def combined_lines(pieces):
    r"""`CombineSources` plus the `Split('\n')` / `TrimEnd('\r')` the extractor does — with
    provenance.

    `pieces` is [(node path, text)] in node-path order; the result is [(line, (node path, lineno))]
    — every line remembering which authored file and line produced it, so a diagnostic about the
    unit can name a FILE instead of only the NodeType. That is the other half of #4711: the bake
    reported `CS8602 14× / 1 site(s) / 3 type(s)`, named no file, and the count was then attributed
    to content that did not write it. The single blank line between two files is the `"\n\n"`
    join's, and belongs to neither."""
    out = []
    for i, (name, text) in enumerate(pieces):
        if i:
            out.append(("", None))
        for n, raw in enumerate(text.split("\n"), 1):
            out.append((raw.rstrip("\r"), (name, n)))
    return out


def collation_key(text: str) -> str:
    """`text` as .NET's CULTURE-SENSITIVE `StartsWith`/`EndsWith` sees it.

    🚨 This is not a tidy-up, it is the only way to agree with the mesh. `ExtractUsingStatements`
    tests `trimmed.StartsWith("using ")` and `trimmed.EndsWith(";")` through the parameterless
    overloads, which are **linguistic**, not ordinal — and a linguistic comparison gives Unicode
    FORMAT characters (category Cf: U+FEFF, U+200B–U+200F, U+00AD, U+2060 …) no collation weight at
    all. `Trim()` does NOT remove them (they are not whitespace to `char.IsWhiteSpace`), so they
    survive into `trimmed` and the comparison matches straight through them.

    Measured against the generator itself, 2026-09-18 — each of U+FEFF, U+200B, U+200E, U+00AD and
    U+2060 in front of a `using` line: `StartsWith("using ")` is **True** culture-sensitively and
    **False** ordinally, the directive IS hoisted, and it is emitted VERBATIM with the character
    still on it. Python's `str.startswith` is ordinal and has no such overload, so a faithful
    reproduction has to strip the ignorable characters FOR THE COMPARISON and keep them in the
    emitted text.

    This mattered immediately: seven committed scope proxies in MeshWeaver.Plugins carried a
    mid-file U+FEFF (their generator wrote one; #2071 fixed it), and an ordinal reproduction
    reported a CS1529 the mesh would never have produced — a FALSE RED invented by the gate, on
    content that was fine. `ConcatenatedUnitParityTest` caught it before this landed, which is what
    that test is for."""
    return "".join(c for c in text if unicodedata.category(c) != "Cf")


def _literal_end(code, quote, dollars, verbatim):
    """The index just past the C# string literal whose opening quote is at `quote`."""
    n = len(code)
    fence = 1
    while quote + fence < n and code[quote + fence] == '"':
        fence += 1
    raw = fence >= 3 and not verbatim
    if fence == 2 and not verbatim:
        return quote + 2                                     # the empty string
    i = quote + (fence if raw else 1)
    while i < n:
        c = code[i]
        if c == '"':
            run = 1
            while i + run < n and code[i + run] == '"':
                run += 1
            if raw:
                if run >= fence:
                    return i + run
                i += run
            elif verbatim and run >= 2:
                i += 2                                       # `""` is an escaped quote
            else:
                return i + 1
        elif c == "\\" and not raw and not verbatim:
            i += 2
        elif c == "\n" and not raw and not verbatim:
            return i                                         # unterminated: it ends with its line
        elif c == "{" and dollars:
            run = 1
            while i + run < n and code[i + run] == "{":
                run += 1
            i += run
            # A raw literal opens a hole with as many braces as it has dollars; in the others two
            # braces are an escaped one.
            if (run >= dollars) if raw else run % 2:
                i = _skip_code(code, i, in_hole=True)
        else:
            i += 1
    return n


_LITERAL_OPENER = re.compile(r'(\$*)(@?)(\$*)"')


def _skip_code(code, i, in_hole=False, literals=None):
    """Walk C# code from `i`, stepping over comments, characters, strings and preprocessor lines.

    Returns the index of the `}` that closes an interpolation hole (`in_hole`), else the end of the
    text. Every string literal's (start, end) is appended to `literals` when a list is given."""
    n = len(code)
    depth = 0
    at_line_start = True
    while i < n:
        c = code[i]
        if c == "\n":
            at_line_start = True
            i += 1
            continue
        if c.isspace() or c == "\ufeff":
            i += 1
            continue
        first, at_line_start = at_line_start, False
        if (c == "#" and first and not in_hole) or code.startswith("//", i):
            end = code.find("\n", i)
            i = n if end < 0 else end
        elif code.startswith("/*", i):
            end = code.find("*/", i + 2)
            i = n if end < 0 else end + 2
        elif c == "'":
            i += 1
            while i < n and code[i] not in "'\n":
                i += 2 if code[i] == "\\" else 1
            i += 1 if i < n and code[i] == "'" else 0
        elif c in '"@$' and (opener := _LITERAL_OPENER.match(code, i)):
            dollars = len(opener[1]) + len(opener[3])
            end = _literal_end(code, opener.end() - 1, dollars, bool(opener[2]))
            if literals is not None:
                literals.append((i, end))
            i = end
        elif in_hole and c in "([{":
            depth += 1
            i += 1
        elif in_hole and c in ")]}":
            if c == "}" and depth == 0:
                return i
            depth -= 1
            i += 1
        else:
            i += 1
    return n


def lines_inside_literals(lines):
    """The indexes of the lines that begin inside a string literal: the mesh's
    `LinesInsideLiterals`, which asks the C# lexer. A `using` line there is the literal's text, not
    a directive (#10224).

    One known gap: text switched off by `#if` is scanned like code here, while the lexer skips it.
    It takes an unbalanced quote in such text to make the two disagree."""
    code = "\n".join(text for text, _ in lines)
    # Only a raw or a verbatim literal can hold a line of its own; most sources have neither.
    if not any(opener in code for opener in ('"' * 3, '@"', '@$"')):
        return frozenset()
    literals = []
    _skip_code(code, 0, literals=literals)
    inside, line, start = set(), 0, 0
    for begin, end in literals:
        while line < len(lines) and start <= begin:
            start += len(lines[line][0]) + 1
            line += 1
        while line < len(lines) and start < end:
            inside.add(line)
            start += len(lines[line][0]) + 1
            line += 1
    return inside


def extract_using_statements(lines):
    """`DynamicMeshNodeAttributeGenerator.ExtractUsingStatements`, line for line.

    Takes the provenance-carrying lines and returns (the using LINES as written, the remaining code
    lines with their provenance). The rules are the mesh's, including the ones that look odd: the
    block-comment flag runs over the WHOLE concatenation, a `using var` is a statement and stays,
    a directive containing `(` stays, and a line inside a string literal is never a directive. Reproducing them rather than writing a better parser is
    the point — a better parser would disagree with what ships.

    The prefix/suffix tests run on the `collation_key`, because the mesh's run on a linguistic
    comparison; `Contains("(")` does NOT, because .NET's `string.Contains` is ordinal. Getting that
    split wrong in either direction invents a diagnostic or hides one."""
    usings, code = [], []
    in_comment_block = False
    inside_literal = lines_inside_literals(lines)
    for index, pair in enumerate(lines):
        text = pair[0]
        # Before the comment tracking: a `/*` in a literal opens no comment either.
        if index in inside_literal:
            code.append(pair)
            continue
        trimmed = text.strip()
        key = collation_key(trimmed)
        if key.startswith("/*"):
            in_comment_block = True
        if key.endswith("*/"):
            in_comment_block = False
            code.append(pair)
            continue
        if in_comment_block:
            code.append(pair)
            continue
        if (key.startswith("using ")
                and not key.startswith("using var ")
                and key.endswith(";")
                and "(" not in trimmed):
            # 🚨 The PAIR, not the text: a hoisted directive is MOVED, and a diagnostic on it
            # (CS0246 on a namespace that no longer resolves, CS0105 on a duplicate) lands on the
            # import block — where, without this, `origins` would say None and the gate would print
            # a code with no file. The line moved; its provenance does not have to.
            usings.append(pair)
        else:
            code.append(pair)
    return usings, code


def shape_authored_source(pieces):
    """This file's half of `DynamicMeshNodeAttributeGenerator.ShapeAuthoredSource`:
    (import lines, code lines with provenance).

    The import block is `IMPLICIT_USINGS` (the mesh's `StandardUsings`) followed by every authored
    directive, TRIMMED and deduped against the standard set and against each other — the mesh's own
    dedup, which is what keeps CS0105 off content that correctly imports the same namespace in
    three files.

    🚨 Note what the hoist now IS: a MOVE, not a copy. The old shape left each file's directives in
    place and added a `GlobalUsings.cs` beside them, so an ALIAS had to be dropped from the union
    (a duplicate `using X = Y;` is CS1537, and it failed Hosting/Issue) — leaving a sibling file
    and the configuration lambda unable to see an alias the mesh DOES hoist. With the directives
    actually removed from the code, an alias hoists exactly as the mesh hoists it: that known
    divergence is closed rather than documented."""
    usings, code = extract_using_statements(combined_lines(pieces))
    # (text, origin) throughout: the standard block is the platform's own and carries None; an
    # authored directive keeps the file and line it was hoisted out of.
    imports = [(f"using {ns};", None) for ns in IMPLICIT_USINGS]
    already = {text for text, _ in imports}
    for directive, origin in usings:
        trimmed = directive.strip()
        if trimmed and trimmed not in already:
            already.add(trimmed)
            imports.append((trimmed, origin))
    return imports, code


def names_external(directive: str) -> bool:
    """True iff a hoisted `using` line imports a namespace the local reference set may not carry.

    The mesh hoists it either way, so the directive stays in the unit; this only decides whether a
    failure ENTIRELY attributable to the missing assembly may be reported UNVERIFIABLE instead of
    as a break (see `_is_ai_error`)."""
    body = collation_key(directive.strip())
    if not body.startswith("using "):
        return False
    body = body[len("using "):].strip().rstrip(";").strip()
    if body.startswith("static "):
        body = body[len("static "):].strip()
    if "=" in body:
        body = body.split("=", 1)[1].strip()
    return body in EXTERNAL_USINGS or body.startswith("Microsoft.Extensions.AI")


def build_unit(cs_files, lambda_src):
    """The ONE compilation unit for a source set, plus the line -> origin map.

    Returns (text, origins, imports), where `origins[i]` is the `(node path, line)` that produced
    unit line `i + 1`, or None for a line this file generated itself."""
    pieces = [(node_path_of(f), read_source(f))
              for f in sorted(cs_files, key=node_path_of)]
    imports, code = shape_authored_source(pieces)

    out = []                                        # (text, origin)

    def emit(text):
        out.append((text, None))

    emit("// Generated by compile-check.py — ONE compilation unit, shaped the way")
    emit("// DynamicMeshNodeAttributeGenerator.GenerateAttributeSource shapes the mesh's:")
    emit("// every source concatenated in node-path order, `using` directives hoisted and deduped.")
    emit("")
    for directive, origin in imports:
        out.append((directive, origin))
    emit("")
    # The mesh emits `[assembly: …MeshNodeProvider]` and the generated provider class here. Both
    # are built from node METADATA (path/name/icon, the contentCollections list) and never from
    # authored code, so neither can carry a user break — while constructing them would add ref-set
    # requirements that could only produce FALSE failures. Their absence shifts line numbers
    # against the mesh's own generated file and nothing else: `origins` maps a diagnostic back to
    # authored text using THIS file's line numbering, never the mesh's.
    if any(text.strip() for text, _ in code):
        emit("// User-defined types")
        out.extend(code)
        emit("")
    if lambda_src:
        # The configuration lambda type-checks LAST, where the mesh's generated `ConfigureHub`
        # sits — so it inherits whatever nullable context the last authored file leaves in force,
        # which is what the mesh does to it too.
        out.extend(config_check_lines(lambda_src))
    return "\n".join(t for t, _ in out) + "\n", [o for _, o in out], imports


# 🚨 OPT-IN, and OFF is today's behaviour byte for byte. A repo turns this on only once its
# in-mesh warning debt is actually paid (MeshWeaver.Plugins, 2026-09-17: 87 sites fixed,
# plugin-gate-warnings.allow emptied of every code but the two centrally-suppressed families).
# Defaulting it on would red every satellite that has not, on a gate it cannot pass — which is the
# one thing a ratchet must never do.
WARNINGS_AS_ERRORS = False

# The in-mesh compile's NoWarn when warnings are errors — the PARITY list, and nothing else. It is
# CompileWarning.NotReported spelled for MSBuild, minus CS1701/CS1702 which the SDK's own
# Microsoft.NET.Sdk.CSharp.props already seeds into $(NoWarn) and which this file inherits by
# appending rather than replacing.
PARITY_NOWARN = "CS1591;CS1573;CS1712"

# 🚨 The LENIENT list is NOT a smaller parity list — it is the old behaviour, kept verbatim so that
# leaving the flag off cannot change a verdict. It silences CS1998 (an async method with no await)
# in the one tree where `async` is a hard architectural ban, CS0618 ([Obsolete] use) in the one tree
# whose cellSurface retirement policy depends on those being noticed, and three nullable codes. That
# is exactly why the flag exists.
LENIENT_NOWARN = "$(NoWarn);CS1591;CS1998;CS8618;CS8602;CS8604;CS0618"

ANALYZERS_OFF = """    <!-- 🚨 The MESH runs NO analyzers. `EmitPipeline` builds a bare CSharpCompilation — no
         analyzer references, no analysis level — so an analyzer diagnostic here is a property of
         THIS csproj and cannot exist in production. Measured on MeshWeaver.Plugins: with warnings
         as errors and analyzers left on, CA1416 (platform compatibility) failed 31 of 98 NodeTypes
         with "'HttpClient' is only supported on: 'linux'", because the reference set IS the Linux
         image's implementation assemblies and the analyzer reads their SupportedOSPlatform
         attributes. Exactly the CS1701 shape: a reference-set artefact filed under the content's
         name, unpayable by any author. -->
    <EnableNETAnalyzers>false</EnableNETAnalyzers>
    <AnalysisLevel>none</AnalysisLevel>
    <RunAnalyzers>false</RunAnalyzers>
"""


def build_csproj(work: Path, ref_xml: str, impl_frameworks: bool = False) -> str:
    # 🚨 EXACTLY ONE `<Compile>`, and that is the fix for #4711 — see UNIT_FILE. A csproj with one
    # item per source file is a DIFFERENT COMPILATION from the one the mesh runs: `#nullable`,
    # `#pragma warning`, `#define` and the file-scoped `using` scope are all per-FILE in C#, and the
    # mesh has exactly one file. `build_unit` does the concatenation the generator does; this
    # declares the result.
    compiles = f'    <Compile Include="{UNIT_FILE}" />'
    # 🚨 IMPLEMENTATION-framework mode: when the refs dir carries the platform image's shared
    # frameworks (System.Private.CoreLib present), compile EXACTLY the way the mesh does — against
    # implementation assemblies, no SDK ref pack. The ref pack cannot resolve container-built
    # module assemblies (mw-plugin-test build-project compiles against /app, so its output
    # references System.Private.CoreLib's identity DIRECTLY, not System.Runtime's) — 11 NodeTypes
    # failed CS0012 'System.Private.CoreLib not referenced' on Plugins#1032 the moment the floor
    # bundles were container-built, while the portal compiled the same nodes fine. AspNetCore.App
    # and System.Reactive come from the same refs dir in this mode.
    impl_props = ("    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>\n"
                  if impl_frameworks else "")
    # 🚨 THIS FILE NEVER RESTORES System.Reactive FROM NuGet — in ANY mode (#4404, after
    # MeshWeaver.Plugins#1911). Rx comes from the reference set, full stop: `ref_xml` declares the
    # refs dir's own `System.Reactive.dll` with a HintPath, and that is the exact assembly the
    # platform image runs. A version literal written here was CS1705 BY CONSTRUCTION the day the
    # platform moved to Rx 7, on every NodeType whose set binds MeshWeaver.Messaging.Hub /
    # Mesh.Contract / Graph:
    #
    #   CS1705: Assembly 'MeshWeaver.Messaging.Hub' … uses 'System.Reactive, Version=7.0.0.0' which
    #           has a higher version than referenced assembly 'System.Reactive' … '6.1.0.0'
    #
    # and the message named THIS REPO'S CONTENT ("13 NodeTypes breaking") rather than the reference
    # set. So there is no fallback to restore: a refs dir WITHOUT `System.Reactive.dll` — or, in
    # image layout, without `System.Private.CoreLib.dll` — is REFUSED by
    # `short_reference_set_refusal` in `main` before any set is compiled, naming the refill command.
    # Do not reintroduce a version literal "for the case the refs dir has none": that case exits
    # before reaching this line, and a pin is a second place to forget that the platform moved.
    framework_items = ("" if impl_frameworks else
                       '    <FrameworkReference Include="Microsoft.AspNetCore.App" />\n')
    # 🚨 `annotations`, NOT `enable`, when warnings are errors — and this is the difference between
    # a gate and a false red. The MESH compiles with NullableContextOptions.Annotations
    # (EmitPipeline.CreateCompilationOptions), so nullable ANALYSIS runs only in files that opt in
    # with `#nullable enable`. `enable` here turns it on for every file, so the gate would report
    # CS8618/CS8602 sites that do not exist in production. The lenient path keeps `enable` because
    # it also NoWarns those three codes, which is how the divergence went unnoticed.
    nullable = "annotations" if WARNINGS_AS_ERRORS else "enable"
    wae = "true" if WARNINGS_AS_ERRORS else "false"
    analyzers = ANALYZERS_OFF if WARNINGS_AS_ERRORS else ""
    nowarn = f"$(NoWarn);{PARITY_NOWARN}" if WARNINGS_AS_ERRORS else LENIENT_NOWARN
    # Doc diagnostics are only PRODUCED with the documentation file on — the mesh parses with
    # DocumentationMode.Diagnose, so a gate that leaves this off cannot see a broken cref at all.
    docfile = "true" if WARNINGS_AS_ERRORS else "false"
    return f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <!-- Disable the SDK's implicit usings: the MESH compiler injects ONLY the explicit prelude
         (IMPLICIT_USINGS, lifted from DynamicMeshNodeAttributeGenerator) plus the authored
         `using`s the unit hoists. `ImplicitUsings=enable` would auto-add System.IO / System.Net.Http /
         System.Threading.Tasks / System.Text / … that the mesh does NOT inject — a source missing a
         `using System.IO;` would compile here but fail on the mesh (a false PASS). -->
    <ImplicitUsings>disable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <Nullable>{nullable}</Nullable>
{analyzers}    <TreatWarningsAsErrors>{wae}</TreatWarningsAsErrors>
    <NoWarn>{nowarn}</NoWarn>
    <GenerateDocumentationFile>{docfile}</GenerateDocumentationFile>
    <RestoreSources>$(RestoreSources);https://api.nuget.org/v3/index.json</RestoreSources>
{impl_props}  </PropertyGroup>
  <ItemGroup>
{framework_items}{compiles}
  </ItemGroup>
  <ItemGroup>
{ref_xml}
  </ItemGroup>
</Project>'''


def compile_set(work: Path, cs_files, ref_xml: str, restored: bool, ai_available: bool,
                lambda_src: str | None = None, impl_frameworks: bool = False):
    """Return (errors, needs_external, infra_error).

    `infra_error` is set when `dotnet build` exits NONZERO but produced NO `CS` diagnostic — a
    restore/SDK/MSBuild failure (NU… / NETSDK… / MSB… codes). Those must FAIL the set, not pass it:
    an unavailable restore or broken ref set otherwise leaves `errors` empty and the set reads OK,
    silently letting anything through. We capture a representative non-CS line as the reason.

    `lambda_src` is the NodeType's `configuration` lambda (see `config_lambda`). When present it is
    compiled ALONGSIDE the sources, in the same compilation AND the same FILE, exactly as the mesh
    does — the sources define the types the lambda names, so the two only type-check together, and
    the lambda sits last so it inherits whatever `#nullable` context the sources leave in force."""
    unit, origins, imports = build_unit(cs_files, lambda_src)
    needs_external = (not ai_available) and any(names_external(d) for d, _ in imports)
    # One file, rewritten per set — so no stale text from the previous set can survive, which the
    # old shape needed an explicit unlink() for.
    (work / UNIT_FILE).write_text(unit, encoding="utf-8")
    (work / "check.csproj").write_text(
        build_csproj(work, ref_xml, impl_frameworks=impl_frameworks), encoding="utf-8")
    cmd = ["dotnet", "build", "check.csproj", "--nologo", "-v", "q"]
    if restored:
        cmd.insert(2, "--no-restore")
    proc = subprocess.run(cmd, cwd=work, capture_output=True, text=True)
    out = proc.stdout + proc.stderr
    # One entry per DISTINCT diagnostic (code + message), carrying the AUTHORED FILE AND LINE of its
    # first site — the attribution #4711 is half about. MSBuild reports against `Combined.cs`, whose
    # line numbers are this file's; `origins` maps them back to the node path the text came from.
    #
    # 🚨 The dedup KEY deliberately excludes the origin. `failure_fingerprint` counts these entries,
    # and every allow-file line in the fleet pins a count taken under the old key — keying per site
    # would turn one CS8602 into twelve and red every baselined type at once, which is a ratchet
    # change wearing an attribution change's clothes.
    by_key = {}
    for line in out.splitlines():
        m = re.search(r"error (CS\d+): (.*?)(?: \[|$)", line)
        if not m:
            continue
        key = f"{m.group(1)}: {m.group(2).strip()}"
        if key in by_key:
            continue
        loc = re.search(r"\((\d+),\d+\): error CS", line)
        origin = None
        if loc:
            index = int(loc.group(1)) - 1
            if 0 <= index < len(origins):
                origin = origins[index]
        if origin is None:
            by_key[key] = key
        else:
            where = origin[0] if origin[0].startswith("<") else f"{origin[0]}.cs"
            by_key[key] = f"{key}  [{where}:{origin[1]}]"
    errors = list(by_key.values())
    infra_error = None
    if proc.returncode != 0 and not errors:
        # nonzero exit with no CS diagnostic ⇒ restore/SDK/MSBuild failure. Capture the first
        # actionable non-CS diagnostic (NU/NETSDK/MSB/error) so the failure names its cause.
        for line in out.splitlines():
            m = re.search(r"error ((?:NU|NETSDK|MSB)\w*\d*|[A-Z]+\d+): (.*?)(?: \[|$)", line)
            if m:
                infra_error = f"{m.group(1)}: {m.group(2).strip()}"
                break
        if infra_error is None:
            for line in out.splitlines():
                if re.search(r"\berror\b", line, re.IGNORECASE):
                    infra_error = line.strip()[:200]
                    break
        if infra_error is None:
            # 🚨 Name what the process DID print (#7596): the bare "no diagnostic captured" left a
            # recurring CD red with nothing to read — an unhandled CLI exception carries no word
            # "error", so the two scans above miss it and the cause died with the work directory.
            infra_error = (f"dotnet build exited {proc.returncode} with no diagnostic captured"
                           f"{output_tail(out)}")
    return errors, needs_external, infra_error


def output_tail(out: str, lines: int = 6, width: int = 400) -> str:
    """The last non-empty lines of a process's output, as a suffix for a failure reason. Pure."""
    kept = [line.strip() for line in out.splitlines() if line.strip()][-lines:]
    if not kept:
        return " (the process printed nothing)"
    return " — last output: " + " | ".join(kept)[-width:]


def restore_dir(work: Path, ref_xml: str, impl_frameworks: bool) -> "str | None":
    """Restore one work directory's generated project. None on success, else the reason.

    The project is the one `compile_set` writes for EVERY set (`build_csproj` reads neither the
    sources nor the lambda), so a directory restored here builds every later set `--no-restore`."""
    (work / "check.csproj").write_text(
        build_csproj(work, ref_xml, impl_frameworks=impl_frameworks), encoding="utf-8")
    proc = subprocess.run(["dotnet", "restore", "check.csproj", "--nologo", "-v", "q"],
                          cwd=work, capture_output=True, text=True)
    if proc.returncode == 0:
        return None
    return f"dotnet restore exited {proc.returncode}{output_tail(proc.stdout + proc.stderr)}"


# ── parallel builds ────────────────────────────────────────────────────────────────────────────
# Every distinct set is its OWN compilation (one `dotnet build` of one generated project), and no
# set reads another's output, so the sets are independent work. Built one after another they were
# the whole critical path of a Plugins pull request that touches Hosting: 48 sets, 409 s
# (MeshWeaver.Plugins run 40743963637, job 123031227197). The in-mesh lane compiles the same
# NodeTypes through one shared gate since core #7465; this is the same shape for this gate.
#
# A set is unchanged by running beside another: each worker owns its own work directory (its own
# Combined.cs, check.csproj and obj/), the verdicts are printed in the serial order, and every
# number that used to be printed still is. Only the wall clock changes.
PARALLEL_ENV = "MW_COMPILE_CHECK_PARALLEL"
# What one concurrent `dotnet build` of a generated set is BUDGETED: its MSBuild node plus its share
# of the shared compiler server, against the platform's ~580 reference assemblies. A conservative
# budget, not a per-build measurement: on a developer machine the whole dotnet process tree grew by
# under 1 GiB going from one build at a time to four on the Plugins Hosting unit. Memory only ever
# NARROWS the width below the CPU count; it never widens it.
PER_BUILD_BYTES = 1536 * 1024 * 1024


def available_cpus() -> int:
    """CPUs this process may actually use: the affinity mask, narrowed by a cgroup v2 CPU quota (a
    runner pod's `cpu.max`). `os.cpu_count()` alone reports the NODE's CPUs inside a container."""
    try:
        cpus = len(os.sched_getaffinity(0))
    except (AttributeError, OSError):
        cpus = os.cpu_count() or 1
    try:
        quota, period = Path("/sys/fs/cgroup/cpu.max").read_text().split()[:2]
        if quota != "max" and int(period) > 0:
            cpus = min(cpus, max(1, -(-int(quota) // int(period))))
    except (OSError, ValueError):
        pass
    return max(1, cpus)


def available_memory() -> "int | None":
    """Bytes this process may still use: the cgroup v2 limit minus what the cgroup holds, else the
    kernel's MemAvailable. None where neither can be read (macOS): memory then does not bound."""
    try:
        limit = Path("/sys/fs/cgroup/memory.max").read_text().strip()
        if limit != "max":
            used = int(Path("/sys/fs/cgroup/memory.current").read_text().strip())
            return max(0, int(limit) - used)
    except (OSError, ValueError):
        pass
    try:
        for line in Path("/proc/meminfo").read_text().splitlines():
            if line.startswith("MemAvailable:"):
                return int(line.split()[1]) * 1024
    except (OSError, ValueError, IndexError):
        pass
    return None


def compile_parallelism(sets: int, override: "str | None", cpus: int,
                        memory: "int | None") -> "tuple[int, str]":
    """(builds at a time, the reason printed for it). Pure.

    An explicit override wins and must be a positive integer: anything else raises ValueError,
    which the caller refuses as a usage error, so a typo can never quietly fall back to one build
    at a time or to the machine's whole width. Without one: one build per usable CPU, no more
    than memory holds at PER_BUILD_BYTES each, and never more than there are sets."""
    if override is not None and override.strip() != "":
        if not re.fullmatch(r"[1-9][0-9]*", override.strip()):
            raise ValueError(f"{PARALLEL_ENV}={override!r} is not a positive integer")
        n = int(override.strip())
        return max(1, min(n, sets)), f"{PARALLEL_ENV}={n}"
    width, why = cpus, f"{cpus} usable CPU(s)"
    if memory is not None:
        by_memory = max(1, memory // PER_BUILD_BYTES)
        if by_memory < width:
            width, why = by_memory, (f"{memory // (1024 * 1024)} MiB available at "
                                     f"{PER_BUILD_BYTES // (1024 * 1024)} MiB per build")
    return max(1, min(width, sets)), why


# ── the verdict cache ──────────────────────────────────────────────────────────────────────────
# A set's verdict is a pure function of what `dotnet build` is handed: the generated unit
# (Combined.cs), the generated project, the BYTES of every reference assembly, the SDK, and this
# checker (its rules shape both the unit and the project). On a pull request most sets are
# unchanged — measured 2026-11-08 (MeshWeaver.Plugins run 42504770966): a 113-set unit took
# 1037.5 s of build work, 267.9 s wall on 4 workers, for a diff that changed none of those types'
# sources. With `MW_COMPILE_CHECK_VERDICT_CACHE=<dir>` a set whose key is in <dir> is NOT built:
# its recorded verdict (errors, needs_external) is reused. Only verdicts with no infra error are
# kept (an infra error is not a property of the inputs). A record that does not parse or does not
# carry its own key is a miss; any I/O error is a miss; nothing here can change a verdict.
# 🚨 ONLY A TRUNK-SIGNED RECORD IS EVER READ. The cache directory sits on a share every CI job can
# write, pull-request jobs included, so a "clean" record a PR planted under a key the trunk later
# computes would let a broken NodeType through the trunk's gate. A record counts only when an Ed25519
# signature by a PINNED trunk key (`MW_COMPILE_CHECK_VERDICT_TRUST` = a file of PEM public keys, the
# content repo's `.github/ci-cache-signing.pub`) vouches for the sha256 of its bytes. Writing
# (`MW_COMPILE_CHECK_VERDICT_CACHE_WRITE=1`, a trusted run) records the verdict and appends its CLAIM
# ({entry, sha256}) to `MW_COMPILE_CHECK_VERDICT_CLAIMS`; the caller hands those claims, through the
# run's own artifacts, to the one job holding the key (`--sign-verdicts`, `CI_CACHE_SIGNING_KEY` from
# an environment that admits the default branch only). No pinned key ⇒ nothing is read. Signatures go
# through the `openssl` CLI (Ed25519, `pkeyutl -rawin`); every failure is "not trusted".
VERDICT_CACHE_ENV = "MW_COMPILE_CHECK_VERDICT_CACHE"
VERDICT_CACHE_WRITE_ENV = "MW_COMPILE_CHECK_VERDICT_CACHE_WRITE"
VERDICT_TRUST_ENV = "MW_COMPILE_CHECK_VERDICT_TRUST"
VERDICT_CLAIMS_ENV = "MW_COMPILE_CHECK_VERDICT_CLAIMS"
SIGNING_KEY_ENV = "CI_CACHE_SIGNING_KEY"
VERDICT_RECIPE = "compile-check-verdict/v1"


def _cache_claim(entry: str, sha: str) -> bytes:
    return f"{VERDICT_RECIPE}\n{entry}\n{sha}\n".encode("utf-8")


def _openssl(args) -> bool:
    try:
        return subprocess.run(["openssl", *args], capture_output=True, timeout=60).returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False


def cache_sign(message: bytes, private_pem: str) -> "str | None":
    """Base64 Ed25519 signature of `message` with `private_pem`, or None."""
    import base64
    import tempfile
    if not private_pem.strip():
        return None
    with tempfile.TemporaryDirectory() as tmp:
        key, msg, out = Path(tmp, "k.pem"), Path(tmp, "m"), Path(tmp, "s")
        key.write_text(private_pem if private_pem.endswith("\n") else private_pem + "\n")
        os.chmod(key, 0o600)
        msg.write_bytes(message)
        if not _openssl(["pkeyutl", "-sign", "-inkey", str(key), "-rawin", "-in", str(msg), "-out", str(out)]):
            return None
        return base64.b64encode(out.read_bytes()).decode("ascii")


def cache_public_keys(text: str) -> list:
    """Every PEM public key in `text` (more than one pins a rotation)."""
    keys, cur = [], []
    for line in text.splitlines():
        if line.startswith("-----BEGIN PUBLIC KEY-----"):
            cur = [line]
        elif cur:
            cur.append(line)
            if line.startswith("-----END PUBLIC KEY-----"):
                keys.append("\n".join(cur) + "\n")
                cur = []
    return keys


def cache_verify(message: bytes, signature_b64: str, trusted: list) -> bool:
    """True only for a valid Ed25519 signature of `message` by one of the `trusted` PEM keys."""
    import base64
    import tempfile
    if not trusted or not signature_b64:
        return False
    try:
        raw = base64.b64decode(signature_b64.strip(), validate=True)
    except (ValueError, TypeError):
        return False
    if len(raw) != 64:
        return False
    with tempfile.TemporaryDirectory() as tmp:
        msg, sig = Path(tmp, "m"), Path(tmp, "s")
        msg.write_bytes(message)
        sig.write_bytes(raw)
        for i, pem in enumerate(trusted):
            pub = Path(tmp, f"p{i}.pem")
            pub.write_text(pem)
            if _openssl(["pkeyutl", "-verify", "-pubin", "-inkey", str(pub), "-rawin", "-in", str(msg),
                         "-sigfile", str(sig)]):
                return True
    return False


def references_digest(refs: dict) -> "str | None":
    """sha256 over every reference assembly's NAME and BYTES — never its path (runners differ).
    None when any reference cannot be read: an unkeyable set turns the cache off, never a placeholder."""
    import hashlib
    h = hashlib.sha256()
    for name, path in sorted(refs.items()):
        try:
            data = Path(path).read_bytes()
        except OSError:
            return None
        h.update(f"{name} {hashlib.sha256(data).hexdigest()}\n".encode())
    return h.hexdigest()


def toolchain_identity() -> "str | None":
    """The SDK that builds every set (`dotnet --version`), and this checker's own bytes. None when the
    SDK cannot be named: an unkeyable toolchain turns the cache off, never a shared placeholder."""
    import hashlib
    try:
        proc = subprocess.run(["dotnet", "--version"], capture_output=True, text=True, timeout=60)
        sdk = proc.stdout.strip() if proc.returncode == 0 else ""
        me = hashlib.sha256(Path(__file__).read_bytes()).hexdigest()
    except (OSError, subprocess.SubprocessError):
        return None
    if not re.fullmatch(r"\d+\.\d+\.\d+\S*", sdk):
        return None
    return f"sdk={sdk} checker={me} wae={WARNINGS_AS_ERRORS}"


def verdict_key(unit_text: str, csproj_text: str, refs_digest: str, toolchain: str,
                ai_available: bool, impl_frameworks: bool) -> str:
    """The content key of one set's verdict. Pure."""
    import hashlib
    h = hashlib.sha256()
    for part in (VERDICT_RECIPE, toolchain, refs_digest, f"ai={ai_available} impl={impl_frameworks}",
                 csproj_text, unit_text):
        h.update(part.encode("utf-8"))
        h.update(b"\0")
    return h.hexdigest()


def read_verdict(cache: Path, key: str, trusted: list):
    """(errors, needs_external, None) recorded under `key` AND signed by a trusted trunk key, else None."""
    import hashlib
    try:
        data = (cache / key[:2] / f"{key}.json").read_bytes()
        signature = (cache / key[:2] / f"{key}.sig").read_text(encoding="ascii", errors="replace")
    except OSError:
        return None
    if not cache_verify(_cache_claim(key, hashlib.sha256(data).hexdigest()), signature, trusted):
        return None   # unsigned, signed by an unpinned key, or bytes changed since the trunk signed them
    try:
        rec = json.loads(data.decode("utf-8"))
        if rec.get("key") != key or not isinstance(rec.get("errors"), list):
            return None
        return [str(e) for e in rec["errors"]], bool(rec.get("needsExternal")), None
    except (ValueError, AttributeError, UnicodeDecodeError):
        return None


def write_verdict(cache: Path, key: str, outcome) -> "dict | None":
    """Record a verdict atomically (temp file, then rename) and return its CLAIM {entry, sha256} for the
    trunk signer, or None. Infra errors are never recorded. Unsigned, the record is never read."""
    import hashlib
    errors, needs_external, infra_error = outcome
    if infra_error is not None:
        return None
    data = json.dumps({"key": key, "recipe": VERDICT_RECIPE, "errors": list(errors),
                       "needsExternal": bool(needs_external)}).encode("utf-8")
    try:
        d = cache / key[:2]
        d.mkdir(parents=True, exist_ok=True)
        tmp = d / f".{key}.{os.getpid()}.tmp"
        tmp.write_bytes(data)
        os.replace(tmp, d / f"{key}.json")
    except OSError:
        return None
    return {"entry": key, "sha256": hashlib.sha256(data).hexdigest()}


def sign_verdicts(cache: Path, claims: list, private_pem: str) -> int:
    """Sign each claim with the trunk key; the signature lands beside its record. Returns the count."""
    n = 0
    for c in claims:
        key, sha = str(c.get("entry", "")), str(c.get("sha256", ""))
        if not re.fullmatch(r"[0-9a-f]{64}", key) or not re.fullmatch(r"[0-9a-f]{64}", sha):
            continue
        signature = cache_sign(_cache_claim(key, sha), private_pem)
        if signature is None:
            return n
        try:
            d = cache / key[:2]
            d.mkdir(parents=True, exist_ok=True)
            tmp = d / f".{key}.{os.getpid()}.sig.tmp"
            tmp.write_text(signature, encoding="ascii")
            os.replace(tmp, d / f"{key}.sig")
            n += 1
        except OSError:
            pass
    return n


def set_key(sources, lam, ref_xml: str, impl_frameworks: bool, refs_digest: str, toolchain: str,
            ai_available: bool) -> str:
    """The key of one ((sources, lambda)) set: the unit and project exactly as compile_set writes them,
    the project WITHOUT its reference paths (the digest names the references by content)."""
    unit, _, _ = build_unit(sources, lam)
    csproj = build_csproj(Path("."), "", impl_frameworks=impl_frameworks)
    return verdict_key(unit, csproj, refs_digest, toolchain, ai_available, impl_frameworks)


def _remove_work_dir(work: Path) -> None:
    """Remove one work directory; a failure is NAMED on stderr, never swallowed."""
    def warn(_fn, path, exc):
        print(f"  warning: could not remove compile-check work directory {path}: "
              f"{exc if isinstance(exc, BaseException) else exc[1]}", file=sys.stderr)
    if sys.version_info >= (3, 12):
        shutil.rmtree(work, onexc=warn)
    else:
        shutil.rmtree(work, onerror=warn)


_WORK_PREFIX = "compile-check-"
_LEGACY_ORPHAN_AGE_S = 24 * 3600


def _pid_alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except (PermissionError, OSError):
        return True     # it exists (another user's) or cannot be probed: never sweep what may be live
    return True


def sweep_orphan_work_dirs(tmp_root: "Path | None" = None, now: "float | None" = None) -> int:
    """Remove the work directories of compile-check runs that are no longer alive (#9305).

    The `finally` in compile_sets cleans every exit Python sees, but a run that is KILLED (SIGKILL,
    SIGTERM from a harness or an agent stopping a background job, a host sleep that loses the
    process) runs no `finally`: one such run on a Mac left 18 directories of ~240 MB at once. Each
    directory names its owner's pid (`compile-check-p<pid>-…`), so the next run removes exactly the
    directories whose owner is gone and never touches a concurrent run's. A directory from before the
    pid naming is removed only once it is a day old — no run lasts that long."""
    import time
    import tempfile
    root = Path(tmp_root or tempfile.gettempdir())
    now = time.time() if now is None else now
    removed = 0
    try:
        entries = list(root.iterdir())
    except OSError:
        return 0
    for d in entries:
        if not d.name.startswith(_WORK_PREFIX) or not d.is_dir() or d.is_symlink():
            continue
        m = re.match(rf"{re.escape(_WORK_PREFIX)}p(\d+)-", d.name)
        if m:
            if int(m.group(1)) == os.getpid() or _pid_alive(int(m.group(1))):
                continue
        else:
            try:
                if now - d.stat().st_mtime < _LEGACY_ORPHAN_AGE_S:
                    continue
            except OSError:
                continue
        _remove_work_dir(d)
        removed += 0 if d.exists() else 1
    if removed:
        print(f"  compile-check: removed {removed} work director(y/ies) left by killed run(s) in {root}",
              file=sys.stderr)
    return removed


def compile_sets(ordered, ref_xml: str, ai_available: bool, impl_frameworks: bool, workers: int,
                 cache: "Path | None" = None, refs_digest: str = "", toolchain: str = "",
                 stats: "dict | None" = None, cache_write: bool = False, trusted: "list | None" = None,
                 claims: "list | None" = None):
    """Yield (item, compile_set result, seconds) for each ((sources, lambda), names) item, in the
    ORDER GIVEN, building up to `workers` sets at once. Each worker borrows one work directory for
    the duration of a build, so two builds never share a project file or an obj/ directory.

    🚨 RESTORES RUN ONE AT A TIME, BEFORE ANY BUILD (#7596). The restore is the half of a build
    that touches state SHARED across processes — the CLI's first-use setup, the NuGet caches — and
    on a cold runner four simultaneous first builds lost that race: one build of the first wave
    exited 1 with nothing on its output, in one compatibility leg after another, while the SAME
    sets built clean in the same job's second, warm invocation. Restoring serially up front keeps
    the race out and costs one small restore per worker.

    🚨 A DIRECTORY COUNTS AS RESTORED ONLY WHILE ITS RESTORE IS KNOWN GOOD. The flag used to flip
    after ANY build, so one failed restore turned every later set that drew that directory into
    `NETSDK1004: Assets file … not found` — one infra fault reported as dozens of NodeType breaks
    (53 in one leg). A directory whose restore failed restores again on its next build instead."""
    import queue
    import tempfile
    import time
    from concurrent.futures import ThreadPoolExecutor

    keys = {}
    cached = {}
    if cache is not None:
        for index, item in enumerate(ordered):
            (sources, lam), _ = item
            try:
                keys[index] = set_key(sources, lam, ref_xml, impl_frameworks, refs_digest, toolchain,
                                      ai_available)
            except Exception:   # a key that cannot be computed is a miss, never a verdict
                continue
            hit = read_verdict(cache, keys[index], trusted or [])
            if hit is not None:
                cached[index] = hit
    if stats is not None:
        stats.update(hits=len(cached), keyed=len(keys))

    dirs = queue.Queue()
    restored = {}
    made = []   # every work directory minted here — removed on EVERY exit (success, failure, abandoned generator)
    sweep_orphan_work_dirs()   # …and what a KILLED run could not remove (#9305)
    try:
        # Only as many work directories (and restores) as the MISSES can use: a cached set never borrows one.
        for _ in range(min(len(ordered) - len(cached), max(1, workers))):
            work = Path(tempfile.mkdtemp(prefix=f"{_WORK_PREFIX}p{os.getpid()}-"))
            made.append(work)   # registered BEFORE the restore, so a restore that raises still leaves nothing
            restored[work] = restore_dir(work, ref_xml, impl_frameworks) is None
            dirs.put(work)

        def build(indexed):
            index, item = indexed
            if index in cached:
                return cached[index], 0.0
            (sources, lam), _ = item
            work = dirs.get()
            try:
                started = time.time()
                outcome = compile_set(work, sources, ref_xml, restored[work], ai_available,
                                      lambda_src=lam, impl_frameworks=impl_frameworks)
                # CS errors still mean the restore worked; only an infra error (no CS diagnostic at
                # all) leaves this directory's restore in doubt, so its next build restores again.
                restored[work] = outcome[2] is None
                if cache is not None and cache_write and index in keys:
                    claim = write_verdict(cache, keys[index], outcome)
                    if claim is not None and claims is not None:
                        claims.append(claim)
                return outcome, time.time() - started
            finally:
                dirs.put(work)

        with ThreadPoolExecutor(max_workers=max(1, workers)) as pool:
            # `map` yields in submission order as each result is ready, so the log keeps the serial
            # order and streams while later sets are still building.
            for item, (outcome, seconds) in zip(ordered, pool.map(build, list(enumerate(ordered)))):
                yield item, outcome, seconds
    finally:
        for work in made:
            # Never silent: a directory that survives (a file still held by a dead child, a permission
            # error) is NAMED, so a recurring leak stays visible instead of re-accumulating unseen.
            _remove_work_dir(work)


# ── diagnostics classification ─────────────────────────────────────────────────────────────────

def _is_ai_error(err: str) -> bool:
    """True iff a diagnostic is attributable to the absent Microsoft.Extensions.AI assembly (used
       only when the AI dlls could not be located — see `names_external`)."""
    return ("Microsoft.Extensions.AI" in err
            or "namespace name 'AI'" in err
            or "'AI' does not exist" in err)


# ── allowlist ────────────────────────────────────────────────────────────────────────────────────

def failure_fingerprint(errors) -> str:
    """A stable fingerprint of a set's failure: the sorted multiset of error codes (e.g.
       `CS0121:1` or `CS0246:2,CS8602:1`). Pins WHAT fails, so a NEW/changed error inside an
       already-allowlisted type is detected even though the type stays allowlisted."""
    from collections import Counter
    codes = Counter()
    for e in errors:
        if not e:
            continue
        head = e.split(":", 1)[0].strip()
        codes[head] += 1
    return ",".join(f"{c}:{n}" for c, n in sorted(codes.items()))


def read_allow():
    """Return {name: fingerprint-or-None}. Line format: `Type/Name  fp=<fingerprint>  # comment`.
       A missing `fp=` (legacy line) maps to None → fingerprint check is skipped for that entry."""
    if not ALLOW_FILE.exists():
        return {}
    out = {}
    for line in ALLOW_FILE.read_text(encoding="utf-8").splitlines():
        line = line.split("#", 1)[0].strip()
        if not line:
            continue
        parts = line.split()
        name = parts[0]
        fp = None
        for p in parts[1:]:
            if p.startswith("fp="):
                fp = p[len("fp="):]
        out[name] = fp
    return out


# ── main ───────────────────────────────────────────────────────────────────────────────────────

def _self_test() -> int:
    """The shaping of the ONE compilation unit, against what the mesh actually builds (#4711).

    Every assertion here is about a property that, when it was wrong, produced a CONFIDENT GREEN
    rather than an error: the gate compiled a different program from the portal and said the
    content was clean. The using-directive rules are asserted directly because a shape bug in them
    is invisible to any compile run — it reappears as a diagnostic on, or a missing diagnostic
    about, something else entirely.
    """
    import tempfile

    failures = []

    # ── the extractor, on the shapes that actually occur in node source ────────────────────────
    # A directive is MOVED to the top of the unit (it is deleted from the code); a `using`
    # STATEMENT and a commented-out line stay exactly where they are.
    hoist_cases = [
        # line                                                          hoisted?
        ("using MeshWeaver.Data;",                                      True),
        ("    using MeshWeaver.Layout;",                                True),
        ("using static MeshWeaver.Layout.Controls;",                    True),
        ("using static MeshWeaver.ContentCollections.ContentCollectionsExtensions;", True),
        # 🚨 An ALIAS now hoists, and that is the point of the move-not-copy shape: while
        # GlobalUsings.cs sat ALONGSIDE source that still declared it, hoisting one was CS1537 and
        # failed Hosting/Issue — so aliases were dropped and a sibling file could not see one the
        # mesh DOES hoist. The mesh hoists it; so does this.
        ("using Snap = IssueDetectors.StatusSnapshot;",                 True),
        ("using LayoutOption=MeshWeaver.Layout.Option;",                True),
        # NOT directives.
        ("using var stream = File.OpenRead(path);",                     False),
        ("        using var scope = svc.CreateScope();",                False),
        # 🚨 The `using var` STATEMENT with NO PARENTHESES — the one shape the `using var ` guard
        # is the ONLY thing standing between and a hoist. Every other statement here also carries a
        # `(`, so a table without this line passes with the guard DELETED: it asserts the paren
        # check twice and the guard not at all. Hoisting it yanks the variable out of its method
        # (CS8805/CS0103), which is the mesh's own recorded reason for the branch.
        ("            using var handle = state.Handle;",                False),
        ("// using MeshWeaver.Fake;",                                   False),
        ("using (var scope = svc.CreateScope()) { }",                   False),
    ]
    # 🚨 A Unicode FORMAT character in front of the directive — the byte-order mark a generator
    # writes mid-file, and its relatives. `Trim()` does not remove them on either side, but the
    # mesh's prefix test is LINGUISTIC and matches straight through them, so the directive IS
    # hoisted. An ordinal reproduction invents a CS1529 on content the portal compiles: measured on
    # seven committed scope proxies in MeshWeaver.Plugins before `collation_key` existed.
    hoist_cases += [(chr(c) + "using MeshWeaver.Data;", True)
                    for c in (0xFEFF, 0x200B, 0x200E, 0x00AD, 0x2060)]
    # …and a WHITESPACE character is trimmed away by both, which is a different mechanism with the
    # same outcome — listed so the two are not conflated.
    hoist_cases += [(chr(c) + "using MeshWeaver.Data;", True) for c in (0x0009, 0x0085, 0x00A0)]
    for line, hoisted in hoist_cases:
        usings, code = extract_using_statements([(line, ("F", 1))])
        got = bool(usings)
        if got != hoisted:
            failures.append(f"  {line!r}: hoisted={got!r}, expected {hoisted!r}")
        if got == bool(code):
            failures.append(f"  {line!r}: a line must land in EXACTLY one of usings/code")
    # 🚨 …and the character STAYS on the hoisted line. The mesh emits `userUsing.Trim()`, and
    # `Trim()` is not linguistic — so the import block carries a `<U+FEFF>using …;` line verbatim,
    # and the ordinal dedup therefore treats it as a DIFFERENT import from the clean spelling.
    # Normalising it here would be tidier and would disagree with what ships.
    marked = "\ufeffusing MeshWeaver.SomethingElse;"
    usings, _ = extract_using_statements([(marked, ("F", 1))])
    if [text for text, _ in usings] != [marked]:
        failures.append(f"  a hoisted directive must be emitted VERBATIM, got {usings!r}")
    imports, _ = shape_authored_source([("F", marked)])
    if imports[-1][0] != marked:
        failures.append(f"  the import block must carry the mark verbatim, got {imports[-1][0]!r}")
    # 🚨 …and it keeps the file and line it was MOVED from, so a diagnostic ON a hoisted directive
    # is attributable. Without this the import block is the one region `origins` cannot name — the
    # gap Copilot found on #4727.
    if imports[-1][1] != ("F", 1):
        failures.append(f"  a hoisted directive lost its provenance: {imports[-1][1]!r}")

    # A block comment carries a `using` line through verbatim — the mesh's flag, spanning files.
    usings, code = extract_using_statements(
        [(t, ("F", i)) for i, t in enumerate(["/*", "using MeshWeaver.Gone;", "*/"], 1)])
    if usings:
        failures.append(f"  a `using` inside a block comment was hoisted: {usings!r}")

    # ── THE CONTROL: one unit, so file 1's `#nullable enable` is in force in file N ────────────
    # This is the defect. Under file-per-`<Compile>` the directive reached nothing past its own
    # file, `<Nullable>annotations</Nullable>` therefore ran no nullable analysis on the others,
    # and the gate reported clean over source the bake then failed.
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp)
        srcdir = fixture / "Pkg" / "T" / "Source"
        srcdir.mkdir(parents=True)
        (srcdir / "A.cs").write_text(
            "#nullable enable\nusing MeshWeaver.Data;\npublic record A(string Name);\n",
            encoding="utf-8")
        # Sorts AFTER A by node path, declares no `#nullable` of its own — the generated-proxy
        # shape that produced the 24 unseen diagnostics on BusinessRules/Scope.
        (srcdir / "Z.cs").write_text(
            "public class Z\n{\n    public string? S;\n    public int L => S.Length;\n}\n",
            encoding="utf-8")
        # A BOM'd file, which is what .NET writes: concatenated, its U+FEFF would land MID-UNIT.
        (srcdir / "M.cs").write_text("public record M();\n", encoding="utf-8-sig")
        # `A.Extra` sorts before `A` as a FILE PATH ("A.Extra.cs" < "A.cs") and after it as a NODE
        # PATH ("A" < "A.Extra") — the case that makes file-path order not a reproduction.
        (srcdir / "A.Extra.cs").write_text("public record AExtra();\n", encoding="utf-8")

        global ROOT
        saved_root = ROOT
        ROOT = fixture
        try:
            files = [str(srcdir / n) for n in ("Z.cs", "A.cs", "M.cs", "A.Extra.cs")]
            unit, origins, imports = build_unit(files, None)
            unit_lines = unit.split("\n")

            def line_of(needle):
                return next((i for i, t in enumerate(unit_lines, 1) if needle in t), None)

            nullable_at, z_at, a_at, extra_at, m_at = (
                line_of("#nullable enable"), line_of("class Z"), line_of("record A(string Name)"),
                line_of("record AExtra"), line_of("record M("))
            if None in (nullable_at, z_at, a_at, extra_at, m_at):
                failures.append(f"  unit is missing a fixture declaration: "
                                f"nullable={nullable_at} A={a_at} AExtra={extra_at} "
                                f"M={m_at} Z={z_at}")
            else:
                # THE property: the directive precedes the file that never asked for it.
                if not nullable_at < z_at:
                    failures.append("  `#nullable enable` from the first file does not precede the "
                                    "last file's code — the unit is not concatenated")
                # …in NODE-PATH order, which is not file-path order.
                if not a_at < extra_at < m_at < z_at:
                    failures.append(f"  node-path order violated: A={a_at} A.Extra={extra_at} "
                                    f"M={m_at} Z={z_at}")
            if unit.count("#nullable enable") != 1:
                failures.append("  the directive was duplicated or dropped")
            if "﻿" in unit:
                failures.append("  a byte-order mark reached the unit — read_source must strip it")
            # The hoist is a MOVE: the directive is gone from the code and present once on top.
            if unit.count("using MeshWeaver.Data;") != 1:
                failures.append("  `using MeshWeaver.Data;` is duplicated: the hoist copied "
                                "instead of moving, or the dedup against IMPLICIT_USINGS broke")
            if ([t for t, _ in imports[:len(IMPLICIT_USINGS)]]
                    != [f"using {ns};" for ns in IMPLICIT_USINGS]):
                failures.append("  the standard import block is not emitted first, verbatim")
            # …and a diagnostic on that line can be ATTRIBUTED — the half the bake could not do.
            if z_at is not None and origins[z_at - 1] != ("Pkg/T/Source/Z", 1):
                failures.append(f"  origin of the `class Z` line is {origins[z_at - 1]!r}, "
                                "expected ('Pkg/T/Source/Z', 1)")
            if nullable_at is not None and origins[nullable_at - 1] != ("Pkg/T/Source/A", 1):
                failures.append(f"  origin of the `#nullable` line is {origins[nullable_at - 1]!r}, "
                                "expected ('Pkg/T/Source/A', 1)")
            if any(o is not None for o in origins[:len(IMPLICIT_USINGS)]):
                failures.append("  a generated header line claims an authored origin")
            # The configuration lambda type-checks LAST, where the mesh's ConfigureHub sits.
            # `find`, never `index`: a missing substring must be a NAMED failure, not a traceback —
            # an assertion that crashes still stops the run, but it stops it saying nothing useful.
            with_lambda, lambda_origins, _ = build_unit(files, "config => config")
            # 🚨 The lambda has no authored FILE — it is C# inside the node's JSON — so it is
            # attributed to CONFIGURATION_ORIGIN with its line WITHIN the lambda. Saying "this is
            # the configuration lambda, line N" is the whole difference between a diagnostic an
            # author can find and a code with no location, which is what it had before #4727.
            lines_wl = with_lambda.split("\n")
            lam_line = next((i for i, t in enumerate(lines_wl, 1) if t == "config => config;"), None)
            if lam_line is None or lambda_origins[lam_line - 1] != (CONFIGURATION_ORIGIN, 1):
                failures.append(
                    "  the configuration lambda is not attributed to "
                    f"{CONFIGURATION_ORIGIN}: line={lam_line}, "
                    f"origin={lambda_origins[lam_line - 1] if lam_line else None!r}")
            lambda_at = with_lambda.find("__MeshWeaverConfigurationCheck")
            sources_at = with_lambda.find("class Z")
            if lambda_at < 0 or sources_at < 0 or lambda_at < sources_at:
                failures.append("  the configuration lambda is emitted BEFORE the sources (or one "
                                f"of them is absent: lambda@{lambda_at}, sources@{sources_at}) — it "
                                "would not inherit the nullable context the mesh gives it")
        finally:
            ROOT = saved_root

    # 🚨 …and the csproj must declare EXACTLY ONE `<Compile>`. This is the assertion that fails on
    # the pre-#4711 shape by construction: that one emitted GlobalUsings.cs + one item per source.
    for impl in (False, True):
        proj = build_csproj(Path("/tmp"), "", impl_frameworks=impl)
        if proj.count("<Compile Include=") != 1 or f'<Compile Include="{UNIT_FILE}"' not in proj:
            failures.append(f"  the generated csproj (impl_frameworks={impl}) does not compile "
                            f"exactly one file — the mesh compiles one, so the gate must too")

    # The external-import classifier decides only whether a failure MAY read UNVERIFIABLE.
    for directive, external in (("using Microsoft.Extensions.AI;", True),
                                ("using Microsoft.Extensions.AI.Evaluation;", True),
                                ("using static Microsoft.Extensions.AI.ChatOptions;", True),
                                ("using Ai = Microsoft.Extensions.AI.ChatRole;", True),
                                ("using MeshWeaver.Data;", False),
                                ("using Microsoft.Extensions.Configuration;", False)):
        if names_external(directive) != external:
            failures.append(f"  names_external({directive!r}) != {external!r}")

    # The reference set must never carry a Roslyn generator/analyzer beside the assembly it generates
    # for (CS0433 "exists in both" on every NodeType naming a System.Text.Json type — Reinsurance #145).
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        flat = os.path.join(tmp, "app")
        os.makedirs(os.path.join(flat, "sdk-generators"))
        for name in ("System.Text.Json.dll", "System.Text.Json.SourceGeneration.dll", "MeshWeaver.Data.dll",
                     "Some.Analyzers.dll"):
            open(os.path.join(flat, name), "wb").close()
        open(os.path.join(flat, "sdk-generators", "Microsoft.Extensions.Logging.Generators.dll"), "wb").close()
        open(os.path.join(flat, "sdk-generators", "Innocent.Name.dll"), "wb").close()  # by DIRECTORY, not name
        refs, _, _ = discover_refs(flat)
        kept = set(refs)
        if kept != {"System.Text.Json.dll", "MeshWeaver.Data.dll"}:
            failures.append(f"  reference-set filter kept {sorted(kept)!r}; expected only System.Text.Json.dll + MeshWeaver.Data.dll")
        if not is_reference_assembly(os.path.join(flat, "System.Text.Json.dll")):
            failures.append("  is_reference_assembly refused the real System.Text.Json.dll")

    # 🚨 THE SHORT-REFERENCE-SET REFUSAL MUST BE ABLE TO FIRE (#4404, MeshWeaver.Plugins#1911). It
    # exists because the two holes it refuses do not LOOK like holes: they look like 17 NodeTypes
    # breaking with CS0012, or 43 with CS1705, naming source that was never touched. A refusal that
    # quietly finds nothing to refuse is indistinguishable from a complete reference set — so a
    # DELIBERATELY SHORT set is asserted to fail, and a complete one to pass, in both layouts.
    complete_image = {"MeshWeaver.Messaging.Hub.dll": "/x/MeshWeaver.Messaging.Hub.dll",
                      "System.Reactive.dll": "/x/System.Reactive.dll",
                      "System.Private.CoreLib.dll": "/x/shared-frameworks/System.Private.CoreLib.dll"}

    def refuses(label: str, refs_set, layout: str, want):
        got = short_reference_set_refusal(refs_set, layout, "the set")
        if want is None and got is not None:
            failures.append(f"  refusal {label}: expected a PASS, got:\n{got}")
        elif want is not None and (got is None or want not in got):
            failures.append(f"  refusal {label}: expected {want!r} in the refusal, got {got!r}")

    # The measured case: exactly what an /app-only extraction produced — a complete set with no
    # shared frameworks beside it.
    no_shared = {k: v for k, v in complete_image.items() if k != "System.Private.CoreLib.dll"}
    refuses("an image set with no shared frameworks", no_shared, "image",
            "System.Private.CoreLib.dll is missing")
    # …and it must name the one command that fixes it, or the reader is left where #1911 started.
    refuses("the refusal names the refill", no_shared, "image", "scripts/fetch-refs.py --force")
    # The other hole the csproj used to fill with a NuGet version.
    refuses("a set with no Rx",
            {k: v for k, v in complete_image.items() if k != "System.Reactive.dll"},
            "image", "NO System.Reactive.dll")
    refuses("a source build with no Rx",
            {"MeshWeaver.Messaging.Hub.dll": "/x/bin/Release/net11.0/MeshWeaver.Messaging.Hub.dll"},
            "source-build", "NO System.Reactive.dll")
    # 🚨 THE CONTROL ARM. A refusal that also fires on a GOOD set is a gate nobody can use: a complete
    # image cache, and the host-SDK core build that legitimately has no shared frameworks, must pass.
    refuses("a complete image cache", complete_image, "image", None)
    # #9033: --image with no fetch-refs.py beside the script is a NAMED refusal, never a traceback;
    # with it present there is nothing to refuse.
    import tempfile as _tempfile
    with _tempfile.TemporaryDirectory() as _tmp:
        _dir = Path(_tmp)
        _msg = fetch_refs_missing(_dir)
        if _msg is None or "fetch-refs.py" not in _msg or "--refs" not in _msg:
            failures.append(f"  --image without fetch-refs.py: expected a refusal naming it and --refs, got {_msg!r}")
        (_dir / "fetch-refs.py").write_text("# stub\n")
        if fetch_refs_missing(_dir) is not None:
            failures.append("  --image with fetch-refs.py beside the script must not refuse")
    if fetch_refs_missing(SCRIPTS) is not None:
        failures.append(f"  the canonical directory {SCRIPTS} must ship fetch-refs.py beside compile-check.py (#9033)")
    refuses("a core source build (the ref pack is correct there)",
            {"MeshWeaver.Messaging.Hub.dll": "/c/src/X/bin/Release/net11.0/MeshWeaver.Messaging.Hub.dll",
             "System.Reactive.dll": "/c/src/X/bin/Release/net11.0/System.Reactive.dll"},
            "source-build", None)
    # 🚨 THE HOST-BUILT FLAT SET. It has no System.Private.CoreLib.dll, legitimately, so it must PASS
    # as `host-build` and must NOT pass as `image`. The classification is read from its manifest. A
    # flat directory WITHOUT the manifest has to keep reading as an image extraction, which is the
    # case that keeps a short /app-only extraction refused.
    host_set = {"MeshWeaver.Messaging.Hub.dll": "/h/MeshWeaver.Messaging.Hub.dll",
                "System.Reactive.dll": "/h/System.Reactive.dll"}
    refuses("a complete host-built set (no shared frameworks, by design)", host_set,
            HOST_REFERENCE_SET_LAYOUT, None)
    refuses("a host-built set with no Rx", {"MeshWeaver.Messaging.Hub.dll": "/h/MeshWeaver.Messaging.Hub.dll"},
            HOST_REFERENCE_SET_LAYOUT, "NO System.Reactive.dll")
    with tempfile.TemporaryDirectory() as flat_tmp:
        flat_dir = Path(flat_tmp)
        for n in host_set:
            (flat_dir / n).write_bytes(b"")
        _, _, undeclared = discover_refs(str(flat_dir))
        if undeclared != "image":
            failures.append(f"  a flat dir WITHOUT {HOST_REFERENCE_SET_MANIFEST} classified as {undeclared!r}; "
                            "expected 'image' (it must not pass without its shared frameworks)")
        (flat_dir / HOST_REFERENCE_SET_MANIFEST).write_text(
            json.dumps({"schema": 1, "layout": HOST_REFERENCE_SET_LAYOUT}), encoding="utf-8")
        _, _, declared = discover_refs(str(flat_dir))
        if declared != HOST_REFERENCE_SET_LAYOUT:
            failures.append(f"  a flat dir WITH {HOST_REFERENCE_SET_MANIFEST} classified as {declared!r}; "
                            f"expected {HOST_REFERENCE_SET_LAYOUT!r}")
        (flat_dir / HOST_REFERENCE_SET_MANIFEST).write_text(json.dumps({"layout": "image"}), encoding="utf-8")
        try:
            discover_refs(str(flat_dir))
            failures.append("  a manifest declaring another layout was ACCEPTED; it must be refused, "
                            "never quietly read as an image")
        except SystemExit as exc:
            if exc.code != EXIT_REFUSED_REFS:
                failures.append(f"  a manifest declaring another layout exited {exc.code}, "
                                f"expected {EXIT_REFUSED_REFS}")
    # 🚨 …and NO version may come back. The generated csproj must never restore Rx from NuGet, in
    # either mode: that restore is what compiled the platform's Rx 7 assemblies against a 6.1.
    for impl in (False, True):
        if "System.Reactive" in build_csproj(Path("/tmp"), "", impl_frameworks=impl):
            failures.append(f"  the generated csproj names System.Reactive (impl_frameworks={impl}) "
                            "— a guessed Rx version is back")

    # 🚨 BOTH WARNING MODES, PROPERTY BY PROPERTY. `--warnings-as-errors` is a global flipped in
    # main(), so until this block the self-test only ever saw the LENIENT project: a regression
    # could leave TreatWarningsAsErrors false, keep `Nullable=enable`, leave the analyzers on, or
    # drop the documentation file — and the canonical gate self-test would stay green while the
    # opt-in silently measured nothing. Two contracts are pinned here, and they pull in opposite
    # directions: strict must actually BE strict, and the default must stay byte-for-byte what it
    # was before the flag existed. The global is saved and restored the way `ROOT` is above, so
    # the checks after this one see the mode they were written for.
    global WARNINGS_AS_ERRORS
    saved_warnings_as_errors = WARNINGS_AS_ERRORS
    try:
        WARNINGS_AS_ERRORS = True
        strict = build_csproj(Path("/tmp"), "")
        WARNINGS_AS_ERRORS = False
        lenient = build_csproj(Path("/tmp"), "")
    finally:
        WARNINGS_AS_ERRORS = saved_warnings_as_errors
    # 🚨 THE EXPECTED VALUES ARE LITERALS, never `PARITY_NOWARN`/`LENIENT_NOWARN` interpolated
    # back in. An assertion built from the constant it is checking is self-referential: adding
    # `CS0618` to PARITY_NOWARN would move the constant AND the expectation together and stay
    # green, while the strict gate silently stopped matching the documented parity contract. The
    # two constants are therefore pinned by VALUE first, and the projects compared against spelled-
    # out property strings. Changing the contract means changing these literals, in this commit,
    # which is the whole point of the check.
    if PARITY_NOWARN != "CS1591;CS1573;CS1712":
        failures.append(f"  PARITY_NOWARN is {PARITY_NOWARN!r}, not the documented parity list "
                        "'CS1591;CS1573;CS1712' (core's Directory.Build.props NoWarn minus the "
                        "SDK's own CS1701;CS1702) — this is a POLICY change, not a refactor: "
                        "update Doc/Architecture/InMeshWarningStandard and CompileWarning."
                        "NotReported in the same commit, then this literal")
    if LENIENT_NOWARN != "$(NoWarn);CS1591;CS1998;CS8618;CS8602;CS8604;CS0618":
        failures.append(f"  LENIENT_NOWARN is {LENIENT_NOWARN!r} — the default mode must stay "
                        "byte-for-byte what it was before --warnings-as-errors existed")
    # The full property set of each mode, spelled out. `EXACT` is compared as a whole property
    # element, so a value that merely CONTAINS the expected one cannot pass.
    strict_props = [
        "<Nullable>annotations</Nullable>",
        "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
        "<NoWarn>$(NoWarn);CS1591;CS1573;CS1712</NoWarn>",
        "<GenerateDocumentationFile>true</GenerateDocumentationFile>",
        "<EnableNETAnalyzers>false</EnableNETAnalyzers>",
        "<AnalysisLevel>none</AnalysisLevel>",
        "<RunAnalyzers>false</RunAnalyzers>",
    ]
    lenient_props = [
        "<Nullable>enable</Nullable>",
        "<TreatWarningsAsErrors>false</TreatWarningsAsErrors>",
        "<NoWarn>$(NoWarn);CS1591;CS1998;CS8618;CS8602;CS8604;CS0618</NoWarn>",
        "<GenerateDocumentationFile>false</GenerateDocumentationFile>",
    ]
    for label, proj, wanted, unwanted in (
        # Strict = how the MESH compiles: warnings are errors, the NoWarn narrows to the parity
        # list, `annotations` (never `enable` — that would switch the whole CS86xx family on across
        # the fleet at once), analyzers off (the mesh runs none), and the documentation file ON,
        # without which the doc diagnostics are not PRODUCED and the standard is a tick over
        # nothing.
        ("strict", strict, strict_props,
         lenient_props + ["<EnableNETAnalyzers>true</EnableNETAnalyzers>"]),
        # Lenient = the pre-flag behaviour, unchanged — and it must carry NONE of the strict
        # properties, the analyzers-off block included.
        ("lenient", lenient, lenient_props, strict_props),
    ):
        for needle in wanted:
            if needle not in proj:
                failures.append(f"  the {label} csproj does not carry {needle} — "
                                "the warning mode no longer selects the properties it documents")
        for needle in unwanted:
            if needle in proj:
                failures.append(f"  the {label} csproj carries {needle}, which belongs to the "
                                "other mode — the two modes have bled into each other")
    if WARNINGS_AS_ERRORS != saved_warnings_as_errors:
        failures.append("  the self-test left WARNINGS_AS_ERRORS changed — every check after it "
                        "would run in the wrong mode")

    # 🚨 THE MODULE-REFS GUARD MUST BE ABLE TO FIRE. Its whole job is to refuse a run whose
    # reference set is short, so a guard that silently finds nothing to complain about reads
    # exactly like a complete reference set — the failure this gate exists to stop being
    # misreported. Assert both directions against a temp tree, with no build output anywhere.
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        empty = Path(tmp) / "empty"
        empty.mkdir()
        found = discover_module_refs([str(empty)], include_repo_build=False)
        if found:
            failures.append(f"  module-refs discovery found {sorted(found)} under an EMPTY root")
        stocked = Path(tmp) / "refs"
        stocked.mkdir()
        for name in MODULE_REFS_NOT_IN_IMAGE:
            (stocked / f"{name}.dll").write_bytes(b"")
        # A decoy that is NOT one of the three must never be collected.
        (stocked / "MeshWeaver.Layout.dll").write_bytes(b"")
        found = discover_module_refs([str(stocked)], include_repo_build=False)
        if sorted(found) != sorted(f"{m}.dll" for m in MODULE_REFS_NOT_IN_IMAGE):
            failures.append(f"  module-refs discovery returned {sorted(found)}, "
                            f"expected exactly {sorted(f'{m}.dll' for m in MODULE_REFS_NOT_IN_IMAGE)}")
        # Every name must be absolute — a relative HintPath resolves against dotnet's temp dir and
        # RAR drops the reference silently (the whole reason discover_refs absolutizes too).
        if any(not os.path.isabs(v) for v in found.values()):
            failures.append("  module-refs discovery returned a RELATIVE path")
        # Sibling-Plugins discovery: positive control (a built dll under a Plugins checkout is
        # found) and negative control (a wrong-framework folder is not).
        if True:  # scope for the controls below
            fake_core = Path(tmp) / "work" / "MeshWeaver"
            fake_core.mkdir(parents=True)
            plug = Path(tmp) / "work" / "MeshWeaver.Plugins" / "src"
            good = plug / "MeshWeaver.AI" / "bin" / "Release" / TARGET_FRAMEWORK
            good.mkdir(parents=True)
            (good / "MeshWeaver.AI.dll").write_bytes(b"")
            wrong = plug / "MeshWeaver.Maps" / "bin" / "Release" / "net0.0"
            wrong.mkdir(parents=True)
            (wrong / "MeshWeaver.Maps.dll").write_bytes(b"")
            found = discover_module_refs([], include_repo_build=False,
                                         plugins_roots=[Path(tmp) / "work" / "MeshWeaver.Plugins"])
            if "MeshWeaver.AI.dll" not in found:
                failures.append("  module-refs discovery missed MeshWeaver.AI.dll in a sibling "
                                "MeshWeaver.Plugins checkout")
            if "MeshWeaver.Maps.dll" in found:
                failures.append("  module-refs discovery took a dll from a foreign target-framework folder")
            # MW_PLUGINS_CHECKOUTS replaces the guessed siblings: set to the fixture, discovery
            # (on its DEFAULT candidates, no plugins_roots) finds the fixture's build; set EMPTY it
            # takes nothing from any sibling — whatever this host has built. The only module dlls
            # it may still report then come from this repo's own src/ build.
            saved = os.environ.get("MW_PLUGINS_CHECKOUTS")
            try:
                os.environ["MW_PLUGINS_CHECKOUTS"] = str(Path(tmp) / "work" / "MeshWeaver.Plugins")
                if sibling_plugins_checkouts() != [Path(tmp) / "work" / "MeshWeaver.Plugins"]:
                    failures.append("  MW_PLUGINS_CHECKOUTS did not replace the sibling guesses")
                via_env = discover_module_refs([])
                if not str(via_env.get("MeshWeaver.AI.dll", "")).startswith(str(Path(tmp))):
                    failures.append("  MW_PLUGINS_CHECKOUTS=<fixture>: discovery did not take "
                                    "MeshWeaver.AI.dll from the fixture's build")
                os.environ["MW_PLUGINS_CHECKOUTS"] = ""
                if sibling_plugins_checkouts():
                    failures.append("  MW_PLUGINS_CHECKOUTS='' must mean no sibling checkout at all")
                own_src = str(ROOT / "src")
                leaked = sorted(n for n, pth in discover_module_refs([]).items()
                                if not str(pth).startswith(own_src))
                if leaked:
                    failures.append(f"  MW_PLUGINS_CHECKOUTS='': discovery still took {leaked} "
                                    "from outside this repo's own build")
            finally:
                if saved is None:
                    os.environ.pop("MW_PLUGINS_CHECKOUTS", None)
                else:
                    os.environ["MW_PLUGINS_CHECKOUTS"] = saved


    # 🚨 THE SCOPE MUST SELECT EXACTLY THE UNIT AND REFUSE EVERYTHING ELSE. `--modules` turns
    # one full run into one leg per atomic unit (Plugins CI, 2026-09-11), and every failure mode
    # of a narrowing is silent: a leg that compiled nothing, a typo that dropped a package, or a
    # ratchet that reds the leg on another unit's debt all render as verdicts. Asserted over a
    # fixture tree with no dotnet — pure selection and gate arithmetic.
    scope_failures = []
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp)
        for pkg, ntypes in (("Alpha", ("One", "Two")), ("Beta", ("Three",)), ("Gamma", ())):
            (fixture / pkg).mkdir()
            (fixture / pkg / "index.json").write_text('{"content": {"$type": "PluginContent"}}',
                                                     encoding="utf-8")
            for t in ntypes:
                (fixture / pkg / f"{t}.json").write_text(
                    '{"content": {"$type": "NodeTypeDefinition"}}', encoding="utf-8")
        (fixture / "scripts").mkdir()          # a SKIP dir is never a package
        # A non-package folder a checkout carries anyway (clients/, tools/, devtools/): it has no
        # index.json, so it is not a package even though discovery walks it — and naming it must
        # be refused, or an empty unit reads as a green verdict.
        (fixture / "clients").mkdir()
        (fixture / "clients" / "Stray.json").write_text(
            '{"content": {"$type": "NodeTypeDefinition"}}', encoding="utf-8")
        saved_root = ROOT          # `global ROOT` is declared once, above
        ROOT = fixture
        try:
            pkgs = known_packages(fixture)
            if pkgs != ["Alpha", "Beta", "Gamma"]:
                scope_failures.append(f"  known_packages = {pkgs!r}, expected Alpha/Beta/Gamma")
            types = discover_nodetypes(fixture)
            names = lambda ts: sorted(p.relative_to(fixture).as_posix() for p, _ in ts)
            # a subset selects ONLY those packages
            sel, err = parse_modules("Beta,Alpha", pkgs)
            if err or sel != ["Alpha", "Beta"]:
                scope_failures.append(f"  subset: parse_modules -> ({sel!r}, {err!r})")
            if names(in_scope(types, ["Alpha"])) != ["Alpha/One.json", "Alpha/Two.json"]:
                scope_failures.append(f"  subset: in_scope(Alpha) = {names(in_scope(types, ['Alpha']))!r}")
            if names(in_scope(types, ["Gamma"])) != []:
                scope_failures.append("  subset: a package with no NodeTypes must select zero, not error")
            if names(in_scope(types, None)) != names(types):
                scope_failures.append("  full: in_scope(None) must be every discovered type")
            # an unknown id is refused BY NAME
            sel, err = parse_modules("Alpha,Zeta", pkgs)
            if sel is not None or not err or "Zeta" not in err:
                scope_failures.append(f"  unknown id: expected a refusal naming Zeta, got ({sel!r}, {err!r})")
            sel, err = parse_modules("scripts", pkgs)
            if sel is not None or not err:
                scope_failures.append("  unknown id: a SKIP dir must not be selectable as a package")
            sel, err = parse_modules("clients", pkgs)
            if sel is not None or not err or "clients" not in err:
                scope_failures.append("  unknown id: a folder with no index.json is not a package, "
                                      f"even though discovery walks it — got ({sel!r}, {err!r})")
            # an empty list is refused — never 'compile nothing' silently
            for empty in ("", ",", " , "):
                sel, err = parse_modules(empty, pkgs)
                if sel is not None or not err:
                    scope_failures.append(f"  empty: {empty!r} must be refused, got ({sel!r}, {err!r})")
            if parse_modules(None, pkgs) != (None, None):
                scope_failures.append("  omitted flag must mean a full run")
            # the ratchet ignores out-of-scope allow entries in BOTH directions
            allow = {"Alpha/One": "CS0246:1", "Beta/Three": "CS0246:1", "Gamma/Gone": None}
            scoped = scope_allow(allow, ["Alpha"])
            if set(scoped) != {"Alpha/One"}:
                scope_failures.append(f"  scope_allow(Alpha) = {sorted(scoped)!r}, expected Alpha/One only")
            if scope_allow(allow, None) != allow:
                scope_failures.append("  scope_allow(None) must keep every entry")
            # Alpha's leg: Alpha/One now compiles → stale (ratchet reds it); Beta/Three's entry is
            # outside the scope → neither stale nor ghost; Gamma/Gone → not a ghost here either.
            result = {"Alpha/One": ("ok", []), "Alpha/Two": ("ok", [])}
            node_set = {"Alpha/One": frozenset(), "Alpha/Two": frozenset()}
            v = evaluate_gate(result, scoped, node_set)
            if v["stale_allow"] != ["Alpha/One"] or v["ghosts"] or v["new_breaks"] or v["known_debt"]:
                scope_failures.append(f"  ratchet in scope: {v!r}")
            # Beta's leg, still failing with the pinned fingerprint → known debt, nothing red.
            v = evaluate_gate({"Beta/Three": ("fail", ["CS0246: x"])}, scope_allow(allow, ["Beta"]),
                              {"Beta/Three": frozenset()})
            if v["known_debt"] != ["Beta/Three"] or v["stale_allow"] or v["ghosts"] or v["new_breaks"]:
                scope_failures.append(f"  ratchet known-debt: {v!r}")
            # …and a changed error inside an allowlisted type is drift, a new type is a break.
            v = evaluate_gate({"Beta/Three": ("fail", ["CS0246: x", "CS0103: y"]),
                               "Beta/Four": ("fail", ["CS0246: z"])},
                              scope_allow(allow, ["Beta"]), {"Beta/Three": frozenset(), "Beta/Four": frozenset()})
            if [d[0] for d in v["fp_drift"]] != ["Beta/Three"] or v["new_breaks"] != ["Beta/Four"]:
                scope_failures.append(f"  ratchet drift/break: {v!r}")
            # The FULL run still sees the whole allow-file — Gamma/Gone is a ghost there.
            v = evaluate_gate(result, scope_allow(allow, None), node_set)
            if v["ghosts"] != ["Beta/Three", "Gamma/Gone"]:
                scope_failures.append(f"  full-run ghosts: {v['ghosts']!r}")
        finally:
            ROOT = saved_root
    failures.extend(scope_failures)

    # 🚨 THE REPORT MUST CARRY THE VERDICT, IN BOTH COLOURS. A relayed verdict is read by a job
    # that cannot see this console (core's satellite-compat lane names the failing satellite and
    # its types from the file alone), so a report that says "green" for a red gate — or names no
    # type — would make that lane certify compatibility it never measured.
    with tempfile.TemporaryDirectory() as tmp:
        rep = Path(tmp) / "nested" / "verdict.json"
        result = {"Pkg/Broken": ("fail", ["CS0246: 'Gone' could not be found", "CS0103: second"]),
                  "Pkg/Fine": ("ok", []), "Pkg/Debt": ("fail", ["CS0246: x"])}
        allow = {"Pkg/Debt": failure_fingerprint(["CS0246: x"])}
        v = evaluate_gate(result, allow, {n: frozenset() for n in result})
        write_report(rep, v, result, gate_fail=bool(v["new_breaks"]), scope=None, elapsed=12.34)
        got = json.loads(rep.read_text(encoding="utf-8"))
        if got.get("gate_fail") is not True:
            failures.append(f"  report: a NEW break must read gate_fail=true, got {got.get('gate_fail')!r}")
        if [b.get("type") for b in got.get("new_breaks", [])] != ["Pkg/Broken"]:
            failures.append(f"  report: new_breaks must name Pkg/Broken, got {got.get('new_breaks')!r}")
        if got.get("new_breaks", [{}])[0].get("error") != "CS0246: 'Gone' could not be found":
            failures.append("  report: a break must carry its FIRST error line")
        if [d.get("type") for d in got.get("known_debt", [])] != ["Pkg/Debt"] or got.get("clean") != 1:
            failures.append(f"  report: known_debt/clean counts wrong: {got!r}")
        if got.get("ok") != ["Pkg/Fine"]:
            failures.append(f"  report: the clean types must be listed by NAME, got {got.get('ok')!r}")
        if got.get("scope") != "full" or got.get("types") != 3:
            failures.append(f"  report: scope/types wrong: {got.get('scope')!r}/{got.get('types')!r}")
        os.environ["MW_CONTENT_REPOSITORY"] = "Systemorph/Fixture"; os.environ["MW_CONTENT_SHA"] = "abc1234"
        try:
            write_report(rep, v, result, gate_fail=True, scope=None, elapsed=1)
            got = json.loads(rep.read_text(encoding="utf-8"))
            if got.get("content") != {"repository": "Systemorph/Fixture", "sha": "abc1234"}:
                failures.append(f"  report: content repository/sha not recorded: {got.get('content')!r}")
            if "stage" in got:
                failures.append(f"  report: a stage entry without staging: {got.get('stage')!r}")
            os.environ["MW_STAGE_REPOSITORY"] = "Systemorph/Stage"; os.environ["MW_STAGE_SHA"] = "def5678"
            write_report(rep, v, result, gate_fail=True, scope=None, elapsed=1)
            got = json.loads(rep.read_text(encoding="utf-8"))
            if got.get("stage") != {"repository": "Systemorph/Stage", "sha": "def5678"}:
                failures.append(f"  report: stage repository/sha not recorded: {got.get('stage')!r}")
        finally:
            del os.environ["MW_CONTENT_REPOSITORY"]; del os.environ["MW_CONTENT_SHA"]
            os.environ.pop("MW_STAGE_REPOSITORY", None); os.environ.pop("MW_STAGE_SHA", None)
        green = {"Pkg/Fine": ("ok", [])}
        write_report(rep, evaluate_gate(green, {}, {"Pkg/Fine": frozenset()}), green,
                     gate_fail=False, scope=["Pkg"], elapsed=1)
        got = json.loads(rep.read_text(encoding="utf-8"))
        if got.get("gate_fail") is not False or got.get("new_breaks") or got.get("scope") != ["Pkg"]:
            failures.append(f"  report: a clean gate must read gate_fail=false with no breaks, got {got!r}")

    _self_test_exit_codes(failures)
    _self_test_parallel(failures)
    _self_test_no_temp_leak(failures)
    _self_test_owned_module_refs(failures)
    _self_test_verdict_cache(failures)
    _self_test_upstream_sources(failures)
    _self_test_case_exact_namespace(failures)

    if failures:
        print("✗ compile-check self-test FAILED:")
        print("\n".join(failures))
        return 1
    print(f"✓ one concatenated unit (#4711): {len(hoist_cases)} using-directive shape(s) "
          "(incl. the format characters .NET's linguistic StartsWith matches through); a "
          "`#nullable enable` in the FIRST file reaches the LAST; node-path order, not file-path "
          "order; no BOM mid-unit; the hoist is a move; the lambda type-checks last; every "
          "diagnostic line maps back to its authored file; and the csproj compiles exactly one file")
    print("✓ parallel builds: the width follows CPUs, memory and the override (a non-integer override "
          "is refused), results stream in the serial order, no two builds share a work directory, "
          "each directory restores once, serially and before any build, a restore in doubt is redone "
          "(#7596), and four workers do overlap")
    print("✓ short-reference-set refusal: fires on an image set with no shared frameworks and on any "
          "set with no System.Reactive, names the refill, stays silent on a complete image cache and "
          "on a core source build — and the generated csproj restores no Rx version (#4404)")
    print("✓ --warnings-as-errors: the strict project carries TreatWarningsAsErrors, the parity "
          f"NoWarn ({PARITY_NOWARN}), `annotations`, the documentation file and the analyzers-off "
          "block; the default project carries none of them and keeps the pre-flag property set; "
          "and the global is restored (#4596)")
    print(f"✓ module-refs guard: detects a short reference set, collects exactly "
          f"{len(MODULE_REFS_NOT_IN_IMAGE)} registry-served assemblies, absolutized")
    print("✓ cross-repository sources: a declared `shared=@X/…` whose X ships from another repository "
          "resolves from the upstream root (single-file shorthand too) and sorts by ITS node path; the "
          "own tree always wins; an undeclared X, a missing root and a root without the path are each "
          "an unresolved spec NAMING the path — and main() turns one into a RED verdict")
    print("✓ --modules scope: a subset selects only its packages, an unknown id and an empty list "
          "are refused, the ratchet judges the unit's allow entries only")
    print("✓ --report: the JSON verdict carries gate_fail in both colours, every new break with its "
          "first error, the known-debt list, the scope, and the content repository + sha it judged")
    print(f"✓ exit codes (#6567): a stale framework checkout exits {EXIT_REFUSED_STALE}, a short or "
          f"absent reference set {EXIT_REFUSED_REFS}, a full run that judged nothing "
          f"{EXIT_REFUSED_NOTHING_JUDGED} — each with one `REFUSED` line and no GREEN line; a "
          "NodeType-less --modules unit says NOTHING TO COMPILE; GREEN only over a judged count > 0")
    return 0


def _self_test_case_exact_namespace(failures: list) -> None:
    """A node-relative `namespace:Test` must not resolve to a top-level `test/` folder on a
    case-insensitive file system (MeshWeaver#9579). The fixture is built so the answer is the same
    on Linux and on a Mac: the probe must say `<node>/Test` on both."""
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        (root / "test" / "samples").mkdir(parents=True)                 # a lower-case top-level folder
        (root / "Store" / "CouponClaim" / "Test").mkdir(parents=True)   # the node's own Test/
        (root / "Shared" / "Source").mkdir(parents=True)
        nd = root / "Store" / "CouponClaim"
        got = resolve_spec("namespace:Test scope:subtree", nd, root)
        if got != nd / "Test":
            failures.append(f"  case-exact namespace: `namespace:Test` must resolve to the node's own "
                            f"Test/, never to a top-level `test/` folded onto it; got {got}")
        got = resolve_spec("namespace:Shared/Source scope:subtree", nd, root)
        if got != root / "Shared" / "Source":
            failures.append(f"  case-exact namespace: an exactly-spelled absolute path must still "
                            f"resolve absolute; got {got}")
        if _is_dir_case_exact(root, "shared/source"):
            failures.append("  case-exact namespace: a mis-cased absolute path was accepted")


def _self_test_upstream_sources(failures: list) -> None:
    """A `shared=@X/…` naming a package of ANOTHER repository (MeshWeaver.Reinsurance's
    Underwriting/Submission → MeshWeaver.Plugins' Process/Source, 2026-11-28) resolves from the
    upstream source root — and never silently resolves to nothing."""
    import tempfile
    global ROOT, _UPSTREAM_ROOTS_OVERRIDE
    saved_root, saved_override = ROOT, _UPSTREAM_ROOTS_OVERRIDE
    saved_env = os.environ.pop(UPSTREAM_SOURCES_ENV, None)

    def check(label, ok):
        if not ok:
            failures.append(f"  upstream sources: {label}")

    with tempfile.TemporaryDirectory() as tmp:
        base = Path(tmp).resolve()
        repo, up = base / "repo", base / "plugins"
        (repo / "Uw" / "Sub" / "Source").mkdir(parents=True)
        (repo / "Uw" / "index.json").write_text(json.dumps(
            {"id": "Uw", "content": {"$type": "PluginContent", "requires": ["Store", "Proc"]}}), encoding="utf-8")
        (repo / "Uw" / "Sub" / "Source" / "Own.cs").write_text("public record Own();\n", encoding="utf-8")
        (repo / "Uw" / "Shared" / "Source").mkdir(parents=True)
        (repo / "Uw" / "Shared" / "Source" / "Mine.cs").write_text("public record Mine();\n", encoding="utf-8")
        (up / "Proc" / "Source").mkdir(parents=True)
        (up / "Proc" / "Source" / "ProcessModel.cs").write_text("public record Rule();\n", encoding="utf-8")
        (up / "Proc" / "Lib").mkdir(parents=True)
        (up / "Proc" / "Lib" / "One.cs").write_text("public record One();\n", encoding="utf-8")
        # The upstream root ALSO carries an `Uw` — it must never shadow the own tree's.
        (up / "Uw" / "Shared" / "Source").mkdir(parents=True)
        (up / "Uw" / "Shared" / "Source" / "Theirs.cs").write_text("public record Theirs();\n", encoding="utf-8")
        type_json = repo / "Uw" / "Sub.json"

        def node(*specs):
            return {"nodeType": "NodeType", "content": {"$type": "NodeTypeDefinition",
                                                       "sources": ["namespace:Source scope:subtree", *specs]}}

        def names(files):
            return sorted(Path(f).name for f in files)

        ROOT = repo
        try:
            _UPSTREAM_ROOTS_OVERRIDE = [str(up)]
            misses = []
            got = resolve_sources(type_json, node("shared=@Proc/Source", "@Proc/Lib/One",
                                                  "shared=@Uw/Shared/Source"), repo, misses)
            check(f"the declared upstream source and the single-file shorthand resolve, got {names(got)}",
                  names(got) == ["Mine.cs", "One.cs", "Own.cs", "ProcessModel.cs"])
            check(f"a resolved spec is not reported unresolved, got {misses}", misses == [])
            check("the own tree wins over an upstream root carrying the same package",
                  "Theirs.cs" not in names(got))
            check(f"an upstream file sorts by ITS node path, got {node_path_of(up / 'Proc' / 'Source' / 'ProcessModel.cs')!r}",
                  node_path_of(up / "Proc" / "Source" / "ProcessModel.cs") == "Proc/Source/ProcessModel")

            misses = []
            resolve_sources(type_json, node("shared=@Proc/Missing/Source"), repo, misses)
            check(f"a path the upstream root does not carry is unresolved NAMING it, got {misses}",
                  len(misses) == 1 and misses[0][0] == "shared=@Proc/Missing/Source"
                  and "Proc/Missing/Source" in misses[0][1])

            misses = []
            got = resolve_sources(type_json, node("shared=@Other/Source"), repo, misses)
            check(f"an UNDECLARED foreign package is unresolved and says to declare it, got {misses}",
                  len(misses) == 1 and "does not declare" in misses[0][1] and names(got) == ["Own.cs"])

            _UPSTREAM_ROOTS_OVERRIDE = []
            misses = []
            got = resolve_sources(type_json, node("shared=@Proc/Source"), repo, misses)
            check(f"with NO upstream root the spec is unresolved, never silently dropped, got {misses}",
                  len(misses) == 1 and "no upstream source root" in misses[0][1]
                  and names(got) == ["Own.cs"])

            # MW_UPSTREAM_SOURCES is read when no flag is given; set-but-empty means none.
            _UPSTREAM_ROOTS_OVERRIDE = None
            os.environ[UPSTREAM_SOURCES_ENV] = str(up)
            check("MW_UPSTREAM_SOURCES supplies the root", upstream_source_roots() == [up])
            os.environ[UPSTREAM_SOURCES_ENV] = ""
            check("an EMPTY MW_UPSTREAM_SOURCES means no root (no sibling fallback in CI)",
                  upstream_source_roots() == [])
            os.environ.pop(UPSTREAM_SOURCES_ENV, None)

            # In-tree forms are untouched: no foreign package, no upstream lookup.
            check("an in-tree `@Uw/…` is not foreign", foreign_package("shared=@Uw/Shared/Source", repo) is None)
            check("a `namespace:` spec is not foreign", foreign_package("namespace:Proc/Source scope:subtree", repo) is None)
            check("`@Proc/…` is foreign", foreign_package("@Proc/Source", repo) == "Proc")
        finally:
            ROOT, _UPSTREAM_ROOTS_OVERRIDE = saved_root, saved_override
            os.environ.pop(UPSTREAM_SOURCES_ENV, None)
            if saved_env is not None:
                os.environ[UPSTREAM_SOURCES_ENV] = saved_env

    # …and an unresolved spec FAILS the type even when its shorter set compiled clean, leading with
    # the spec — and the gate then counts it as a NEW break.
    result = {"Uw/Sub": ("ok", []), "Uw/Other": ("ok", [])}
    apply_unresolved_foreign(result, {"Uw/Sub": [("shared=@Proc/Source", "no upstream source root")]})
    check(f"an unresolved spec turns a clean compile RED and leads with the spec, got {result['Uw/Sub']}",
          result["Uw/Sub"][0] == "fail" and "shared=@Proc/Source" in result["Uw/Sub"][1][0])
    check("a type without unresolved specs keeps its verdict", result["Uw/Other"] == ("ok", []))
    verdict = evaluate_gate(result, {}, {"Uw/Sub": frozenset(), "Uw/Other": frozenset()})
    check(f"the gate reports it as a NEW break, got {verdict['new_breaks']}", verdict["new_breaks"] == ["Uw/Sub"])


def _self_test_owned_module_refs(failures: list) -> None:
    """MeshWeaver#9677: a module the tree under test OWNS is taken from that tree's own, current build
    (or a flat artifact dir) and never from a sibling checkout — a missing or stale own build is left
    out and named, so the missing-module refusal fires instead of a false red against old code."""
    import tempfile as _tf
    with _tf.TemporaryDirectory() as tmp:
        base = Path(tmp)
        tree, sib, flat = base / "worktree", base / "MeshWeaver.Plugins", base / "flat"
        name = "MeshWeaver.AI"
        proj = tree / "src" / name
        proj.mkdir(parents=True)
        (proj / f"{name}.csproj").write_text("<Project />")
        (proj / "Agent.cs").write_text("class A {}")
        sib_bin = sib / "src" / name / "bin" / "Release" / TARGET_FRAMEWORK
        sib_bin.mkdir(parents=True)
        (sib_bin / f"{name}.dll").write_bytes(b"")
        os.utime(proj / "Agent.cs", (1_000_000, 1_000_000))
        os.utime(proj / f"{name}.csproj", (1_000_000, 1_000_000))
        os.utime(sib_bin / f"{name}.dll", (2_000_000, 2_000_000))   # the sibling copy is NEWER than the source

        def run(**kw):
            stale: dict = {}
            got = discover_module_refs([], include_repo_build=False, plugins_roots=[sib], stale=stale, **kw)
            return got.get(f"{name}.dll"), stale.get(f"{name}.dll", "")

        # NEGATIVE CONTROL: no tree owns the module -> the sibling's build is taken (unchanged behaviour).
        got, _ = run()
        if got != os.path.abspath(sib_bin / f"{name}.dll"):
            failures.append(f"  owned-module refs: with no owning tree the sibling build must be taken, got {got}")
        # The tree owns it and has NO build -> nothing is taken, and the reason is named.
        got, why = run(tree=tree)
        if got is not None or "no build" not in why:
            failures.append(f"  owned-module refs: a sibling copy stood in for the tree's missing build ({got!r}, {why!r})")
        # The tree's own build is current -> it is taken over the (newer) sibling copy.
        own_bin = proj / "bin" / "Release" / TARGET_FRAMEWORK
        own_bin.mkdir(parents=True)
        (own_bin / f"{name}.dll").write_bytes(b"")
        os.utime(own_bin / f"{name}.dll", (1_500_000, 1_500_000))
        got, why = run(tree=tree)
        if got != os.path.abspath(own_bin / f"{name}.dll") or why:
            failures.append(f"  owned-module refs: the tree's current own build was not taken ({got!r}, {why!r})")
        # A source newer than the own build -> STALE: left out, named.
        os.utime(proj / "Agent.cs", (1_800_000, 1_800_000))
        got, why = run(tree=tree)
        if got is not None or "older than the newest source" not in why:
            failures.append(f"  owned-module refs: a stale own build was used ({got!r}, {why!r})")
        # A flat artifact dir (CI's module bundles) still supplies an owned module — also when it is
        # OLDER than a stale own build (the stale build is dropped before choosing, never after).
        flat.mkdir()
        (flat / f"{name}.dll").write_bytes(b"")
        os.utime(flat / f"{name}.dll", (1_200_000, 1_200_000))   # older than own (1_500_000), own is stale
        stale1: dict = {}
        got = discover_module_refs([str(flat)], include_repo_build=False, plugins_roots=[sib], tree=tree,
                                   stale=stale1).get(f"{name}.dll")
        if got != os.path.abspath(flat / f"{name}.dll") or stale1:
            failures.append(f"  owned-module refs: an older flat artifact must replace a stale own build, got {got!r} {stale1!r}")
        os.utime(flat / f"{name}.dll", None)
        stale2: dict = {}
        got = discover_module_refs([str(flat)], include_repo_build=False, plugins_roots=[sib], tree=tree,
                                   stale=stale2).get(f"{name}.dll")
        if got != os.path.abspath(flat / f"{name}.dll"):
            failures.append(f"  owned-module refs: a flat artifact dir must still supply an owned module, got {got!r}")


_DEAD_PID_TRIES = 5


def _spawn_exited_pid() -> int:
    """Start a child that exits at once, reap it, and return its (now dead) pid."""
    import subprocess as _sp
    child = _sp.Popen([sys.executable, "-c", "pass"])
    child.wait()
    return child.pid


def _obtain_dead_pid(live_pid: int, spawn, alive, tries: int = _DEAD_PID_TRIES) -> int | None:
    """A pid that is not `live_pid` and not alive, or None when `tries` spawns yield none (#9757).
    A recycled pid would make the "dead" directory look alive and flake the sweep count (#9754)."""
    for _ in range(tries):
        pid = spawn()
        if pid != live_pid and not alive(pid):
            return pid
    return None


def _self_test_no_temp_leak(failures: list) -> None:
    """compile_sets mints its work directories with mkdtemp and must remove every one on EVERY exit.

    Measured on a CI host: 7.2 GB of `compile-check-*` directories (each a restored project plus its
    obj/bin) and one ENOSPC — nothing ever removed them. Four exits, one fresh TMPDIR each so a
    leftover is counted rather than guessed: success, a build that raises, a restore that raises, and
    a generator abandoned after its first result."""
    import tempfile
    global compile_set, restore_dir
    real, real_restore = compile_set, restore_dir
    ordered = [((frozenset(), str(i)), [f"Pkg/T{i}"]) for i in range(4)]

    minted = []

    def ok_restore(work, ref_xml, impl_frameworks):
        minted.append(work)
        (work / "obj").mkdir()
        (work / "obj" / "x.bin").write_bytes(b"x" * 16)
        return None

    def ok_build(work, sources, ref_xml, restored, ai_available, lambda_src=None, impl_frameworks=False):
        return [], False, None

    def bad_build(*a, **k):
        raise RuntimeError("build blew up")

    def bad_restore(work, ref_xml, impl_frameworks):
        minted.append(work)
        raise RuntimeError("restore blew up")

    def run(build, restore, how):
        """(directories left behind, directories minted, whether a RuntimeError escaped)."""
        global compile_set, restore_dir
        with tempfile.TemporaryDirectory() as sandbox:
            saved = tempfile.tempdir
            tempfile.tempdir = sandbox
            compile_set, restore_dir = build, restore
            minted.clear()
            raised = False
            try:
                gen = compile_sets(ordered, "", True, False, 2)
                try:
                    if how == "abandon":
                        next(gen)
                        gen.close()
                    else:
                        list(gen)
                except RuntimeError:
                    raised = True
                left = len(list(Path(sandbox).iterdir()))
            finally:
                tempfile.tempdir = saved
                compile_set, restore_dir = real, real_restore
            return left, len(minted), raised

    for label, build, restore, how, must_raise in (
            ("a successful run", ok_build, ok_restore, "all", False),
            ("a build that raises", bad_build, ok_restore, "all", True),
            ("a restore that raises", ok_build, bad_restore, "all", True),
            ("an abandoned generator", ok_build, ok_restore, "abandon", False)):
        left, made, raised = run(build, restore, how)
        # The case must have EXERCISED the cleanup: directories were minted, and the raising cases
        # really raised - otherwise "nothing left" would pass over a run that tested nothing.
        if made == 0:
            failures.append(f"  temp leak: {label} minted no work directory - the case exercised nothing")
        if raised != must_raise:
            failures.append(f"  temp leak: {label} {'did not raise' if must_raise else 'raised'} as the case requires")
        if left:
            failures.append(f"  temp leak: {label} left {left} work director(y/ies) behind")
    # #9757: the dead-pid search has an exhaustion path - every spawn live's pid or still alive -> None.
    if _obtain_dead_pid(7, lambda: 7, lambda _: False) is not None \
            or _obtain_dead_pid(7, lambda: 8, lambda _: True) is not None \
            or _obtain_dead_pid(7, lambda: 8, lambda _: False) != 8:
        failures.append("  temp leak: the dead-pid search does not report exhaustion (or does not find a dead pid)")
    # #9305: a KILLED run runs no `finally`; the next run sweeps exactly the dead owners' directories.
    import subprocess as _sp
    with tempfile.TemporaryDirectory() as sandbox:
        root = Path(sandbox)
        # The live owner first, then a dead pid that is NOT live's and not reused by now (review on
        # #9754: a recycled pid would make the "dead" directory look alive and flake the count).
        live = _sp.Popen([sys.executable, "-c", "import time; time.sleep(30)"])
        dead_pid = _obtain_dead_pid(live.pid, _spawn_exited_pid, _pid_alive)
        if dead_pid is None:
            # #9757: say WHY the check could not run, instead of reading as a broken sweep.
            live.kill()
            live.wait()
            failures.append(f"  temp leak: could not obtain a dead pid after {_DEAD_PID_TRIES} tries "
                            "- the orphan-sweep case did not run")
            return
        try:
            for name in (f"{_WORK_PREFIX}p{dead_pid}-a", f"{_WORK_PREFIX}p{live.pid}-b",
                         f"{_WORK_PREFIX}p{os.getpid()}-c", f"{_WORK_PREFIX}legacyold", f"{_WORK_PREFIX}legacynew",
                         "unrelated-dir"):
                (root / name / "obj").mkdir(parents=True)
            os.utime(root / f"{_WORK_PREFIX}legacyold", (0, 0))
            removed = sweep_orphan_work_dirs(root)
            left = sorted(p.name for p in root.iterdir())
        finally:
            live.kill()
            live.wait()
        want = sorted([f"{_WORK_PREFIX}p{live.pid}-b", f"{_WORK_PREFIX}p{os.getpid()}-c",
                       f"{_WORK_PREFIX}legacynew", "unrelated-dir"])
        if removed != 2 or left != want:
            failures.append(f"  temp leak: the orphan sweep removed {removed} (want 2: the dead pid's and the "
                            f"day-old legacy directory) and left {left} (want {want})")
    if not any("temp leak" in f for f in failures):
        print("\u2713 no temp leak: a successful run, a build that raises, a restore that raises and an abandoned generator each remove every compile-check work directory; a KILLED run's are swept by the next run (dead pid, day-old legacy), a live run's never (#9305)")


def _self_test_verdict_cache(failures: list) -> None:
    """The verdict cache serves a set only when EVERYTHING the build reads is unchanged."""
    import tempfile

    def check(label, ok):
        print(f"  {'✓' if ok else '✗'} verdict cache: {label}")
        if not ok:
            failures.append(f"verdict cache: {label}")

    base = verdict_key("class A {}", "<Project/>", "r1", "sdk=1", True, True)
    check("the key is deterministic", base == verdict_key("class A {}", "<Project/>", "r1", "sdk=1", True, True))
    check("a source change misses", base != verdict_key("class A { }", "<Project/>", "r1", "sdk=1", True, True))
    check("a project change misses", base != verdict_key("class A {}", "<Project />", "r1", "sdk=1", True, True))
    check("a reference-byte change misses", base != verdict_key("class A {}", "<Project/>", "r2", "sdk=1", True, True))
    check("an SDK or checker change misses", base != verdict_key("class A {}", "<Project/>", "r1", "sdk=2", True, True))
    check("the AI / framework mode is keyed", base != verdict_key("class A {}", "<Project/>", "r1", "sdk=1", False, True)
          and base != verdict_key("class A {}", "<Project/>", "r1", "sdk=1", True, False))
    with tempfile.TemporaryDirectory() as tmp:
        d = Path(tmp)
        a, b = d / "a.dll", d / "b.dll"
        a.write_bytes(b"1"); b.write_bytes(b"2")
        r1 = references_digest({"A.dll": str(a), "B.dll": str(b)})
        moved = d / "x"; moved.mkdir(); (moved / "a.dll").write_bytes(b"1")
        check("references are keyed by content, not path",
              r1 == references_digest({"A.dll": str(moved / "a.dll"), "B.dll": str(b)}))
        b.write_bytes(b"3")
        check("a reference's bytes are keyed", r1 != references_digest({"A.dll": str(a), "B.dll": str(b)}))
        check("an unreadable reference makes the set UNKEYABLE (cache off), never a placeholder",
              references_digest({"A.dll": str(d / "missing.dll")}) is None)
        # Two keys: the TRUNK's (pinned) and another — what a pull request could make for itself.
        keys = []
        for name in ("trunk", "pr"):
            k_dir = d / name; k_dir.mkdir()
            priv, pub = k_dir / "k.pem", k_dir / "k.pub"
            ok = _openssl(["genpkey", "-algorithm", "ed25519", "-out", str(priv)]) and \
                _openssl(["pkey", "-in", str(priv), "-pubout", "-out", str(pub)])
            keys.append((priv.read_text(), pub.read_text()) if ok else ("", ""))
        (trunk_priv, trunk_pub), (pr_priv, _) = keys
        check("openssl can make an Ed25519 test key (the signature path is exercised)", bool(trunk_priv and pr_priv))
        if not (trunk_priv and pr_priv):
            return
        trusted = cache_public_keys(trunk_pub)
        cache = d / "cache"
        claim = write_verdict(cache, base, (["CS0001: x"], False, None))
        check("a written verdict returns its claim to sign", claim is not None and claim["entry"] == base)
        # 🚨 THE POISONING CASES — what a pull request can write must never decide a verdict.
        check("an UNSIGNED record (what a pull request's own step can write) is IGNORED",
              read_verdict(cache, base, trusted) is None)
        (cache / base[:2] / f"{base}.sig").write_text(cache_sign(_cache_claim(base, claim["sha256"]), pr_priv) or "")
        check("a record signed by a NON-trunk key is IGNORED", read_verdict(cache, base, trusted) is None)
        check("the trunk signer signs the claim", sign_verdicts(cache, [claim], trunk_priv) == 1)
        check("a TRUNK-signed record is read back", read_verdict(cache, base, trusted) == (["CS0001: x"], False, None))
        check("with no trusted key pinned no record is read", read_verdict(cache, base, []) is None)
        rec = cache / base[:2] / f"{base}.json"
        good = rec.read_bytes()
        rec.write_text(json.dumps({"key": base, "recipe": VERDICT_RECIPE, "errors": [], "needsExternal": False}))
        check("a pull request REPLACING a trunk-signed failure with a CLEAN record is IGNORED (the signature names the old bytes)",
              read_verdict(cache, base, trusted) is None)
        rec.write_bytes(good)
        other = verdict_key("class B {}", "<Project/>", "r1", "sdk=1", True, True)
        check("an infra error is never recorded", write_verdict(cache, other, ([], False, "NU1101: infra")) is None
              and read_verdict(cache, other, trusted) is None)
        forged = {"key": "someone-else", "errors": []}
        rec.write_text(json.dumps(forged))
        sign_verdicts(cache, [{"entry": base, "sha256": __import__("hashlib").sha256(rec.read_bytes()).hexdigest()}], trunk_priv)
        check("a trunk-signed record that does not carry its own key is a miss", read_verdict(cache, base, trusted) is None)
        check("the signer refuses a malformed claim", sign_verdicts(cache, [{"entry": "../x", "sha256": "0" * 64}], trunk_priv) == 0)
        # compile_sets: a TRUNK-signed set is not built; a missed one is built and recorded.
        calls = []
        real = globals()["compile_set"]
        real_restore = globals()["restore_dir"]
        try:
            globals()["compile_set"] = lambda work, srcs, *a, **k: (calls.append(srcs) or ([], False, None))
            restores = []
            globals()["restore_dir"] = lambda *a, **k: restores.append(1)
            src1, src2 = d / "One.cs", d / "Two.cs"
            src1.write_text("class One {}"); src2.write_text("class Two {}")
            items = [((frozenset([src1]), None), ["One"]), ((frozenset([src2]), None), ["Two"])]
            cache2 = d / "cache2"
            st: dict = {}
            list(compile_sets(items, "", True, True, 2, cache=cache2, refs_digest="r", toolchain="t", stats=st,
                              trusted=trusted))
            check("a READ-ONLY run (the default) records nothing", len(calls) == 2 and not any(cache2.rglob("*.json")))
            calls.clear(); st = {}; claims: list = []
            list(compile_sets(items, "", True, True, 2, cache=cache2, refs_digest="r", toolchain="t", stats=st,
                              cache_write=True, trusted=trusted, claims=claims))
            check("a cold cache builds every set and a trusted run records it with its claims",
                  len(calls) == 2 and st.get("hits") == 0 and len(claims) == 2)
            calls.clear(); st = {}
            list(compile_sets(items, "", True, True, 2, cache=cache2, refs_digest="r", toolchain="t", stats=st,
                              trusted=trusted))
            check("records NOT YET signed by the trunk are not trusted — every set is built again",
                  len(calls) == 2 and st.get("hits") == 0)
            sign_verdicts(cache2, claims, trunk_priv)
            calls.clear(); st = {}; restores.clear()
            out = list(compile_sets(items, "", True, True, 2, cache=cache2, refs_digest="r", toolchain="t", stats=st,
                                    trusted=trusted))
            check("a trunk-signed warm cache builds nothing and returns the recorded verdicts in order",
                  calls == [] and st.get("hits") == 2 and [o[0][1] for o in out] == [["One"], ["Two"]])
            check("an all-hit run restores no work directory", restores == [])
            src2.write_text("class Two { int x; }")
            calls.clear(); st = {}; restores.clear()
            list(compile_sets(items, "", True, True, 2, cache=cache2, refs_digest="r", toolchain="t", stats=st,
                              trusted=trusted))
            check("a changed source is built again, the unchanged one is not",
                  len(calls) == 1 and st.get("hits") == 1)
            check("a partial hit restores only as many work directories as the misses use (1, not 2)",
                  len(restores) == 1)
            calls.clear()
            list(compile_sets(items, "", True, True, 2, cache=cache2, refs_digest="r-changed", toolchain="t", stats={},
                              trusted=trusted))
            check("changed reference bytes rebuild every set", len(calls) == 2)
        finally:
            globals()["compile_set"] = real
            globals()["restore_dir"] = real_restore


def _self_test_parallel(failures: list) -> None:
    """Parallel builds change the wall clock and NOTHING else: verdicts come back in the serial
    order, no two concurrent builds share a work directory, every directory restores exactly once,
    and the width is what the inputs say — an override that is not a positive integer is refused."""
    import threading
    import time
    gib = 1024 * 1024 * 1024
    width_cases = [
        # (sets, override, cpus, memory,      expected)
        (48, None, 8, None,                    8),   # CPUs bound
        (48, None, 8, 6 * gib,                 4),   # memory bounds below the CPUs
        (48, None, 8, 0,                       1),   # no memory left still builds, one at a time
        (3,  None, 8, None,                    3),   # never wider than the work
        (48, "2", 8, None,                     2),   # the override wins …
        (48, "64", 8, None,                    48),  # … but never wider than the work
        (48, "", 8, None,                      8),   # an EMPTY variable is "not set"
        (0,  None, 8, None,                    1),
    ]
    for sets, override, cpus, memory, expected in width_cases:
        got, _ = compile_parallelism(sets, override, cpus, memory)
        if got != expected:
            failures.append(f"  parallelism({sets}, {override!r}, {cpus}, {memory}) = {got}, expected {expected}")
    for bad in ("0", "-1", "two", "1.5"):
        try:
            compile_parallelism(48, bad, 8, None)
            failures.append(f"  parallelism: the override {bad!r} was ACCEPTED — a typo must be refused, "
                            "never read as one build or as the whole machine")
        except ValueError:
            pass

    # The pool, with compile_set replaced by a fake that finishes the EARLY sets LAST, so a pool that
    # yielded in completion order would print them out of order — and restore_dir replaced by a fake
    # that records WHEN each restore ran relative to the builds (#7596).
    global compile_set, restore_dir
    real, real_restore = compile_set, restore_dir
    lock = threading.Lock()
    state = {"live": 0, "peak": 0, "dirs": set(), "build_restores": [], "clash": False,
             "restores": [], "restore_live": 0, "restore_peak": 0, "restore_during_build": False,
             "built": 0}

    def fake_restore(work, ref_xml, impl_frameworks):
        with lock:
            state["restore_live"] += 1
            state["restore_peak"] = max(state["restore_peak"], state["restore_live"])
            if state["live"] or state["built"]:
                state["restore_during_build"] = True
            state["restores"].append(work)
        time.sleep(0.01)
        with lock:
            state["restore_live"] -= 1
        return None

    def fake(work, sources, ref_xml, restored, ai_available, lambda_src=None, impl_frameworks=False):
        with lock:
            if work in state["dirs"]:
                state["clash"] = True
            state["dirs"].add(work)
            state["live"] += 1
            state["peak"] = max(state["peak"], state["live"])
            if not restored:
                state["build_restores"].append(work)
        time.sleep(0.02 * (10 - int(lambda_src)))
        with lock:
            state["dirs"].discard(work)
            state["live"] -= 1
            state["built"] += 1
        return [f"E{lambda_src}"], False, None

    def reset():
        state.update(live=0, peak=0, build_restores=[], restores=[], restore_live=0,
                     restore_peak=0, restore_during_build=False, built=0)

    ordered = [((frozenset(), str(i)), [f"Pkg/T{i}"]) for i in range(10)]
    compile_set, restore_dir = fake, fake_restore
    try:
        got = [(item[1][0], outcome[0][0]) for item, outcome, _ in
               compile_sets(ordered, "", True, False, 4)]
        wide = dict(state, restores=len(state["restores"]), build_restores=len(state["build_restores"]))
        reset()
        list(compile_sets(ordered, "", True, False, 1))
        serial = dict(state, restores=len(state["restores"]), build_restores=len(state["build_restores"]))
    finally:
        compile_set, restore_dir = real, real_restore
    if got != [(f"Pkg/T{i}", f"E{i}") for i in range(10)]:
        failures.append(f"  parallel: results came back out of the serial order: {got}")
    if state["clash"]:
        failures.append("  parallel: two concurrent builds shared ONE work directory")
    # NEGATIVE CONTROL for the width: four workers must actually overlap, or this test would pass
    # over a pool that silently ran serially.
    if wide["peak"] < 2:
        failures.append(f"  parallel: four workers never ran two builds at once (peak {wide['peak']})")
    if wide["restores"] != 4:
        failures.append(f"  parallel: four work directories restored {wide['restores']} times, expected 4")
    # 🚨 #7596: restores are serial and all done before the first build, so no build restores.
    if wide["restore_peak"] != 1:
        failures.append(f"  parallel: {wide['restore_peak']} restores ran at once — the cold-runner race "
                        "of #7596; restores must run one at a time")
    if wide["restore_during_build"]:
        failures.append("  parallel: a restore ran while a build was running or after one had finished "
                        "— restores must all complete before the first build (#7596)")
    if wide["build_restores"]:
        failures.append(f"  parallel: {wide['build_restores']} build(s) restored although their "
                        "directory's up-front restore succeeded")
    if serial["peak"] != 1:
        failures.append(f"  parallel: one worker ran {serial['peak']} builds at once")
    if serial["restores"] != 1:
        failures.append(f"  parallel: one worker restored {serial['restores']} times, expected once")

    # 🚨 #7596, the cascade: a directory whose restore is in doubt must restore again on its next
    # build. One worker, so every set draws the same directory; the up-front restore fails, so the
    # first build must restore; that build fails with an INFRA error (no CS diagnostic), so the
    # second must restore AGAIN; the second succeeds with a CS error (a restore that worked), so the
    # third may skip it. The old flag flipped after any build: the second build ran `--no-restore`
    # into a missing project.assets.json — NETSDK1004 for every later set in that directory.
    calls = []

    def failing_restore(work, ref_xml, impl_frameworks):
        return "dotnet restore exited 1 (the process printed nothing)"

    def flaky(work, sources, ref_xml, restored, ai_available, lambda_src=None, impl_frameworks=False):
        calls.append(restored)
        if len(calls) == 1:
            return [], False, "dotnet build exited 1 with no diagnostic captured"
        return [f"CS0000: E{lambda_src}"], False, None

    compile_set, restore_dir = flaky, failing_restore
    try:
        list(compile_sets(ordered[:3], "", True, False, 1))
    finally:
        compile_set, restore_dir = real, real_restore
    if calls != [False, False, True]:
        failures.append(f"  parallel: restored flags per build were {calls}, expected "
                        "[False, False, True] — a failed restore or an infra-failed build must leave "
                        "the directory to restore again, never `--no-restore` into missing assets")

    # The failure reason names what the process printed (#7596).
    if output_tail("") != " (the process printed nothing)":
        failures.append(f"  output_tail(''): {output_tail('')!r}")
    tail = output_tail("a\n\nUnhandled exception. System.IO.IOException: in use\n")
    if "Unhandled exception. System.IO.IOException: in use" not in tail:
        failures.append(f"  output_tail dropped the last line: {tail!r}")


def _self_test_exit_codes(failures: list) -> None:
    """🚨 EVERY REFUSAL MUST EXIT WITH ITS OWN CODE, AND NOTHING-COMPILED MUST NOT READ GREEN (#6567).

    Driven END TO END: this very script is run as a subprocess against fixture trees, so what is
    asserted is the exit status and the log a CI step or an agent actually sees — not a helper's
    return value that main() might fail to propagate. Before #6567 the three refusal arms exited 1
    (the code of a real compile break) and the nothing-compiled arm printed `✓ compile gate GREEN`
    and exited 0; each arm below was red against that script."""
    import shutil
    import tempfile

    # The pure arm table first, including the controls: a judged run is GREEN, a fail is RED.
    table = [
        # (types, judged, gate_fail, scoped) -> (code, kind)
        ((3, 3, False, False), (EXIT_GREEN, "green")),
        ((3, 1, False, True), (EXIT_GREEN, "green")),
        ((3, 3, True, False), (EXIT_RED, "red")),
        ((0, 0, True, False), (EXIT_RED, "red")),      # an empty_declared hole is still RED
        ((0, 0, False, False), (EXIT_REFUSED_NOTHING_JUDGED, "nothing-judged")),
        ((2, 0, False, False), (EXIT_REFUSED_NOTHING_JUDGED, "nothing-judged")),  # all unverifiable
        ((2, 0, False, True), (EXIT_REFUSED_NOTHING_JUDGED, "nothing-judged")),
        ((0, 0, False, True), (EXIT_GREEN, "empty-unit")),
    ]
    for args_, want in table:
        got = judged_verdict(*args_[:3], scoped=args_[3])
        if got != want:
            failures.append(f"  exit codes: judged_verdict{args_} = {got!r}, expected {want!r}")
    codes = [EXIT_GREEN, EXIT_RED, EXIT_USAGE, EXIT_REFUSED_STALE, EXIT_REFUSED_REFS,
             EXIT_REFUSED_NOTHING_JUDGED]
    if len(set(codes)) != len(codes):
        failures.append(f"  exit codes: not distinct: {codes}")

    tmp = Path(tempfile.mkdtemp(prefix="cc-exit-selftest-"))
    try:
        def stub(d: Path, *names: str) -> Path:
            d.mkdir(parents=True, exist_ok=True)
            for n in names:
                (d / n).write_bytes(b"MZ")
            return d

        modules = [f"{m}.dll" for m in MODULE_REFS_NOT_IN_IMAGE]
        complete = stub(tmp / "refs-complete", "System.Private.CoreLib.dll", "System.Reactive.dll", *modules)
        no_shared = stub(tmp / "refs-no-shared", "System.Reactive.dll", *modules)
        no_modules = stub(tmp / "refs-no-modules", "System.Private.CoreLib.dll", "System.Reactive.dll")
        empty_refs = (tmp / "refs-empty"); empty_refs.mkdir()
        empty_repo = (tmp / "repo-empty"); empty_repo.mkdir()
        # A repo whose one package declares no NodeType — 35 of 78 Plugins packages are this shape.
        typeless = tmp / "repo-typeless"
        (typeless / "Mail").mkdir(parents=True)
        (typeless / "Mail" / "index.json").write_text('{"nodeType": "Store/Plugin"}', encoding="utf-8")

        # A framework checkout one commit behind its origin/main, with an image-shaped refs dir in it.
        core = tmp / "core"
        stub(core / "src", "System.Private.CoreLib.dll", "System.Reactive.dll", *modules)
        git_env = {**os.environ, "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@t",
                   "GIT_COMMITTER_NAME": "t", "GIT_COMMITTER_EMAIL": "t@t", "GIT_CONFIG_GLOBAL": os.devnull}
        git_ok = True
        for cmd in (["init", "-q"], ["commit", "-q", "--allow-empty", "-m", "a"],
                    ["commit", "-q", "--allow-empty", "-m", "b"],
                    ["update-ref", "refs/remotes/origin/main", "HEAD"], ["reset", "-q", "--hard", "HEAD~1"]):
            if subprocess.run(["git", "-C", str(core), *cmd], env=git_env, capture_output=True).returncode != 0:
                git_ok = False
                break
        if not git_ok:
            failures.append("  exit codes: could not build the stale-checkout fixture (git) — the "
                            "stale arm would go unexercised, which is exactly the trap this guards")

        # Two delivery lines: a checkout current on origin/main3 while origin/main has moved on is
        # NOT stale (the v3 line refused as "behind origin/main" once main became v4); one commit
        # behind main3 still is, and is named against main3.
        lines_core = tmp / "core-lines"
        (lines_core / ".github").mkdir(parents=True)
        (lines_core / ".github" / "delivery-lines.json").write_text(
            json.dumps({"lines": [{"branch": "main"}, {"branch": "main3"}]}), encoding="utf-8")
        lines_ok = True
        for cmd in (["init", "-q"], ["add", "-A"], ["commit", "-q", "-m", "a"],
                    ["commit", "-q", "--allow-empty", "-m", "b"], ["update-ref", "refs/remotes/origin/main3", "HEAD"],
                    ["commit", "-q", "--allow-empty", "-m", "c"], ["commit", "-q", "--allow-empty", "-m", "d"],
                    ["update-ref", "refs/remotes/origin/main", "HEAD"], ["reset", "-q", "--hard", "HEAD~2"]):
            if subprocess.run(["git", "-C", str(lines_core), *cmd], env=git_env, capture_output=True).returncode != 0:
                lines_ok = False
                break
        if not lines_ok:
            failures.append("  line staleness: could not build the two-line fixture (git)")
        else:
            current, stale = _line_behind(lines_core, "HEAD"), _line_behind(lines_core, "HEAD~1")
            if current != (0, "origin/main3"):
                failures.append(f"  line staleness: a checkout current on main3 must be 0 behind its own line; got {current}")
            if stale != (1, "origin/main3"):
                failures.append(f"  line staleness: one commit behind main3 must be (1, origin/main3); got {stale}")
            legacy = _line_behind(core, "HEAD") if git_ok else (1, "origin/main")
            if legacy != (1, "origin/main"):
                failures.append(f"  line staleness: a tree with no delivery-lines.json measures against main; got {legacy}")
            # A line that is merely reachable (here main3's tip is inside main, as a retired line
            # would be) must never answer for a checkout of the other: one behind main is stale.
            masked = _line_behind(lines_core, "origin/main~1")
            if masked != (1, "origin/main"):
                failures.append(f"  line staleness: a reachable line must not mask a stale main checkout; got {masked}")

        # Diverged lines: main3 a-m1-m2-m3, main a-v1. A main3 checkout two behind its own line is
        # only ONE commit behind main, but main does not contain it: it is (2, origin/main3), and the
        # remedy names main3. A main3 tip with a local commit on top belongs to main3, 0 behind.
        div = tmp / "core-diverged"
        (div / ".github").mkdir(parents=True)
        (div / ".github" / "delivery-lines.json").write_text(
            json.dumps({"lines": [{"branch": "main"}, {"branch": "main3"}]}), encoding="utf-8")
        div_ok = True
        for cmd in (["init", "-q"], ["add", "-A"], ["commit", "-q", "-m", "a"],
                    ["commit", "-q", "--allow-empty", "-m", "m1"], ["commit", "-q", "--allow-empty", "-m", "m2"],
                    ["commit", "-q", "--allow-empty", "-m", "m3"], ["update-ref", "refs/remotes/origin/main3", "HEAD"],
                    ["checkout", "-q", "--detach", "HEAD~3"], ["commit", "-q", "--allow-empty", "-m", "v1"],
                    ["update-ref", "refs/remotes/origin/main", "HEAD"],
                    ["checkout", "-q", "--detach", "origin/main3"], ["commit", "-q", "--allow-empty", "-m", "local"]):
            if subprocess.run(["git", "-C", str(div), *cmd], env=git_env, capture_output=True).returncode != 0:
                div_ok = False
                break
        if not div_ok:
            failures.append("  line staleness: could not build the diverged-lines fixture (git)")
        else:
            stale3 = _line_behind(div, "origin/main3~2")
            if stale3 != (2, "origin/main3"):
                failures.append(f"  line staleness: a stale main3 checkout is measured against main3, not the nearer main; got {stale3}")
            local3 = _line_behind(div, "HEAD")
            if local3 != (0, "origin/main3"):
                failures.append(f"  line staleness: a main3 tip with a local commit belongs to main3; got {local3}")

        def run(repo: Path, *argv: str) -> tuple[int, str]:
            env = {k: v for k, v in os.environ.items() if k not in ("CI", "GITHUB_ACTIONS")}
            # No sibling MeshWeaver.Plugins: each case is a function of its fixture alone, never
            # of what happens to be built on this host (MeshWeaver#9629).
            env.update(MW_REPO_ROOT=str(repo), MW_ALLOW_FILE=str(tmp / "none.allow"),
                       MW_PLUGINS_CHECKOUTS="")
            p = subprocess.run([sys.executable, str(Path(__file__).resolve()), *argv],
                               env=env, capture_output=True, text=True, timeout=120)
            return p.returncode, p.stdout + p.stderr

        cases = [
            # (label, repo, argv, expected code, text that must appear)
            ("image refs without the shared frameworks", empty_repo, ["--refs", str(no_shared)],
             EXIT_REFUSED_REFS, "System.Private.CoreLib.dll is missing"),
            ("a reference set missing the registry-served modules", empty_repo, ["--refs", str(no_modules)],
             EXIT_REFUSED_REFS, "registry-served module"),
            ("no reference assemblies at all", empty_repo, ["--refs", str(empty_refs)],
             EXIT_REFUSED_REFS, "no framework reference assemblies"),
            ("a full run over a tree with zero NodeTypes", empty_repo, ["--refs", str(complete)],
             EXIT_REFUSED_NOTHING_JUDGED, "nothing was judged"),
            ("an unknown --modules id", typeless, ["--refs", str(complete), "--modules", "Nope"],
             EXIT_USAGE, "Nope"),
            # Both usage errors below are refused before the reference set is read: with an EMPTY
            # refs dir they would otherwise exit 4, which names the wrong mistake.
            ("--gen-allow with --modules, before any reference lookup", typeless,
             ["--refs", str(empty_refs), "--gen-allow", "--modules", "Mail"],
             EXIT_USAGE, "--gen-allow was combined with --modules"),
            ("a tree root that does not exist", tmp / "no-such-root", ["--refs", str(complete)],
             EXIT_USAGE, "not a readable directory"),
        ]
        if git_ok:
            cases.append(("a framework checkout behind origin/main", empty_repo,
                          ["--refs", str(core / "src")], EXIT_REFUSED_STALE, "behind origin/main"))
        for label, repo, argv, want, text in cases:
            code, out = run(repo, *argv)
            if code != want:
                failures.append(f"  exit codes: {label}: exit {code}, expected {want}\n{out[-800:]}")
            if want != EXIT_GREEN and f"REFUSED (exit {want})" not in out:
                failures.append(f"  exit codes: {label}: no one-line `REFUSED (exit {want})` reason")
            if text not in out:
                failures.append(f"  exit codes: {label}: expected {text!r} in the output")
            if "compile gate GREEN" in out:
                failures.append(f"  exit codes: {label}: printed the GREEN line without judging anything")

        # --gen-allow over a run that judged nothing must refuse BEFORE writing: an empty rewrite
        # would erase the ratchet and exit 0 (#6567 review). The sentinel proves the file survived.
        sentinel = "Some/Type  fp=CS0103  # sentinel debt\n"
        (tmp / "none.allow").write_text(sentinel, encoding="utf-8")
        code, out = run(empty_repo, "--refs", str(complete), "--gen-allow")
        if code != EXIT_REFUSED_NOTHING_JUDGED or f"REFUSED (exit {EXIT_REFUSED_NOTHING_JUDGED})" not in out:
            failures.append(f"  exit codes: --gen-allow over a tree with zero NodeTypes: exit {code}, "
                            f"expected {EXIT_REFUSED_NOTHING_JUDGED} with a REFUSED line\n{out[-800:]}")
        if (tmp / "none.allow").read_text(encoding="utf-8") != sentinel:
            failures.append("  exit codes: --gen-allow judged nothing and still REWROTE the allow-file")
        (tmp / "none.allow").unlink()

        # THE CONTROL ARM: a NodeType-less --modules unit is not a failure (its caller ran it because
        # the package changed) — exit 0, said in words, and still never the GREEN line.
        code, out = run(typeless, "--refs", str(complete), "--modules", "Mail")
        if code != EXIT_GREEN or "NOTHING TO COMPILE" not in out or "compile gate GREEN" in out:
            failures.append(f"  exit codes: a NodeType-less unit must exit 0 saying NOTHING TO COMPILE "
                            f"and never GREEN; got exit {code}\n{out[-800:]}")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def main() -> int:
    ap = argparse.ArgumentParser(description="Compiling PR gate for the plugin node repos.")
    ap.add_argument("--refs", help="directory of framework ref assemblies (CI); "
                                    "else auto-discover ../MeshWeaver built src/*/bin")
    ap.add_argument("--image", action="store_true",
                    help="compile against the assemblies from the PLATFORM IMAGE (what CI uses and "
                         "what actually ships), cached per digest under ~/.cache/meshweaver/refs/ — see fetch-refs.py")
    ap.add_argument("--warnings-as-errors", action="store_true",
                    help="hold in-mesh C# to the same standard src/ is held to: warnings become "
                         "ERRORS, NoWarn narrows to the parity list (CS1591;CS1573;CS1712 plus the "
                         "SDK's own CS1701;CS1702), the documentation file is generated so doc "
                         "diagnostics are produced at all, and the nullable context becomes "
                         "`annotations` to match the mesh. OPT-IN: a repo turns it on once its "
                         "in-mesh warning debt is paid.")
    ap.add_argument("--sign-verdicts", metavar="CLAIMS",
                    help="sign the verdict claims in CLAIMS (JSON lines {entry, sha256}) with CI_CACHE_SIGNING_KEY, "
                         "beside their records in MW_COMPILE_CHECK_VERDICT_CACHE — the trunk signer's verb, and "
                         "nothing else is done")
    ap.add_argument("--self-test", action="store_true",
                    help="check the unit shaping against its known shapes and exit")
    # nargs="*", not "+": a source-LESS NodeType is a real case (its `configuration` lambda is
    # still code), and argparse refuses an empty "+" list outright — which would make the parity
    # test unable to compare the one shape that has no authored source at all.
    ap.add_argument("--emit-unit", nargs="*", metavar="FILE",
                    help="print, as JSON, the import block and the code this file would shape the "
                         "named sources into — the two halves of "
                         "DynamicMeshNodeAttributeGenerator.ShapeAuthoredSource. The files are "
                         "combined in the ORDER GIVEN (the caller owns the order; the gate itself "
                         "sorts by node path). Compiles nothing and reads no reference set — this "
                         "is what ConcatenatedUnitParityTest compares the C# generator against.")
    ap.add_argument("--gen-allow", action="store_true",
                    help="regenerate scripts/compile-check.allow from the current failures")
    ap.add_argument("--upstream-sources", metavar="DIR", action="append",
                    help="a tree whose top-level folders are UPSTREAM packages (another repository's) "
                         "that a cross-repository `shared=@X/…` source resolves from; repeatable. "
                         f"Overrides ${UPSTREAM_SOURCES_ENV} and the sibling MeshWeaver.Plugins checkout.")
    ap.add_argument("--modules", metavar="A,B,C",
                    help="compile ONLY the NodeTypes of these packages (top-level folders) — the "
                         "atomic unit the caller selected; the allow-file ratchet is judged over "
                         "them alone. An unknown id or an empty list is RED. Omit for a full run.")
    ap.add_argument("--report", metavar="PATH",
                    help="also write the verdict as JSON to PATH (see write_report) — what a caller "
                         "that has to RELAY the result reads, e.g. core's per-satellite compat lane. "
                         "Never changes the exit code.")
    args = ap.parse_args()

    global _UPSTREAM_ROOTS_OVERRIDE
    if args.upstream_sources:
        _UPSTREAM_ROOTS_OVERRIDE = list(args.upstream_sources)

    global WARNINGS_AS_ERRORS
    WARNINGS_AS_ERRORS = args.warnings_as_errors
    if WARNINGS_AS_ERRORS:
        print("mode: WARNINGS ARE ERRORS — NoWarn is the parity list "
              f"({PARITY_NOWARN} + the SDK's CS1701;CS1702), nullable context `annotations` "
              "(as the mesh compiles), documentation file ON")

    if args.self_test:
        return _self_test()

    if args.sign_verdicts:
        cache_dir = os.environ.get(VERDICT_CACHE_ENV, "").strip()
        key = os.environ.get(SIGNING_KEY_ENV, "")
        if not cache_dir or not key.strip():
            print(f"compile-check: --sign-verdicts needs {VERDICT_CACHE_ENV} and {SIGNING_KEY_ENV} — nothing signed")
            return 0
        claims = []
        for path in args.sign_verdicts.split(","):
            try:
                claims += [json.loads(l) for l in Path(path).read_text(encoding="utf-8").splitlines() if l.strip()]
            except (OSError, ValueError):
                print(f"compile-check: --sign-verdicts could not read {path} — skipped")
        n = sign_verdicts(Path(cache_dir), claims, key)
        print(f"compile-check: verdict cache — {n} of {len(claims)} claim(s) signed with the trunk key")
        return 0

    if args.emit_unit is not None:        # [] means 'a source-less set', not 'not asked'
        imports, code = shape_authored_source(
            [(node_path_of(f), read_source(f)) for f in args.emit_unit])
        json.dump({"imports": [text for text, _ in imports],
                   "code": "\n".join(text for text, _ in code)},
                  sys.stdout, indent=2)
        print()
        return 0

    # A usage error is refused before ANY work, so its exit code names the caller's mistake rather
    # than whatever later step the doomed run happened to reach first (#6568 review: with no refs,
    # `--gen-allow --modules X` used to exit 4 before this combination was ever checked).
    if args.gen_allow and args.modules is not None:
        # A regenerated allow-file describes the WHOLE tree; a scoped run has only seen part
        # of it and would silently drop every other unit's debt from the ratchet.
        print("error: --gen-allow needs a full run — it rewrites the allow-file for every "
              "package, and a scoped run has not compiled the others. Drop --modules.")
        return refuse(EXIT_USAGE, "--gen-allow was combined with --modules")

    # Resolve the scope BEFORE touching the reference set: a broken selection must be refused in
    # milliseconds and by name, not after an image pull. A tree root that is missing or unreadable
    # (a mis-set MW_REPO_ROOT) is a caller error too, and is refused like one rather than escaping
    # as a traceback with the exit code of a real compile break (#6568 review).
    try:
        packages = known_packages(ROOT)
    except OSError as e:
        print(f"error: the tree root {ROOT} cannot be enumerated: {e}")
        return refuse(EXIT_USAGE, f"the tree root (MW_REPO_ROOT) is not a readable directory: {ROOT}")
    selected, scope_error = parse_modules(args.modules, packages)
    if scope_error:
        print(f"error: {scope_error}")
        return refuse(EXIT_USAGE, "the --modules selection is not a unit this tree has")
    if selected is None:
        print(f"scope: full — every NodeType in all {len(packages)} package(s)")
    else:
        print(f"scope: {len(selected)} of {len(packages)} package(s) — {', '.join(selected)}")

    refs_arg = args.refs
    if args.image:
        if args.refs:
            print("error: --image and --refs name two different reference sets — pass one")
            return refuse(EXIT_USAGE, "--image and --refs were both given")
        missing = fetch_refs_missing(SCRIPTS)
        if missing:
            print(missing)
            return refuse(EXIT_USAGE, "--image needs fetch-refs.py beside compile-check.py")
        import importlib.util
        spec = importlib.util.spec_from_file_location("fetch_refs", SCRIPTS / "fetch-refs.py")
        fetch_refs = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(fetch_refs)
        refs_arg = str(fetch_refs.resolve(quiet=False))

    refs, ref_roots, layout = discover_refs(refs_arg)
    _report_framework_provenance(refs, ref_roots)
    if not refs:
        # The image is the ZERO-BUILD path and the one CI uses; say so here rather than leaving
        # "build ../MeshWeaver" (11 minutes) as the only visible answer.
        print("error: no framework ref assemblies found.\n"
              "  python3 scripts/compile-check.py --image   # take them from the platform image "
              "(cached under ~/.cache/meshweaver/refs/, pulls once per pin)\n"
              "  …or pass --refs <dir>, or build a core checkout next to this repo.")
        return refuse(EXIT_REFUSED_REFS, "no framework reference assemblies were found")
    # 🚨 …and a set that is PRESENT can still be short. Refuse before compiling anything: the
    # breaks a short set produces name the CONTENT, and cost an hour of "fixing" source that was
    # never broken (#1911, #4404).
    if (refusal := short_reference_set_refusal(
            refs, layout, ref_roots[0] if ref_roots else "the reference set")) is not None:
        print("\n" + refusal)
        return refuse(EXIT_REFUSED_REFS, refusal.splitlines()[0].removeprefix("error: ").rstrip(" —"))
    # Supply the Microsoft.Extensions.AI assemblies (mesh-provided at runtime, not in src/*/bin) so
    # AI-using sets compile for real instead of being masked as UNVERIFIABLE. If they genuinely can't
    # be found, ai_available stays False and those sets fall back to UNVERIFIABLE (AI-only errors).
    ai_refs = discover_ai_refs(ref_roots)
    refs.update(ai_refs)            # AI names aren't in the core src set, so this never clobbers
    # 🚨 The registry-served modules the image no longer carries. CI unpacks them from this run's
    # bundles into the flat --refs dir; locally they come from src/<Module>/bin. Either way they
    # must be PRESENT, because their absence does not look like an absence — it looks like fifteen
    # NodeTypes breaking (see MODULE_REFS_NOT_IN_IMAGE). Refuse with the real cause instead.
    module_stale: dict = {}
    module_refs = discover_module_refs(ref_roots, stale=module_stale)
    for name, path in module_refs.items():
        refs.setdefault(name, path)   # never clobber a copy the reference set already carries
    missing_modules = [m for m in MODULE_REFS_NOT_IN_IMAGE if f"{m}.dll" not in refs]
    if missing_modules:
        print(module_stale_lines(missing_modules, module_stale), end="")
        print("\nerror: the reference set is missing "
              f"{len(missing_modules)} module assembl{'y' if len(missing_modules) == 1 else 'ies'} "
              "that the platform image no longer ships:\n"
              + "".join(f"    {m}.dll\n" for m in missing_modules)
              + "  These are registry-served (MeshWeaver#2276 / #3175), so `/app` does not carry\n"
                "  them and --image alone cannot supply them. Every NodeType that binds one fails\n"
                "  with CS0246/CS0103 naming the CONTENT — which reads as this repo breaking when\n"
                "  the real fault is a short reference set. Refusing to report those as breaks.\n"
                "\n  They are built in the sibling MeshWeaver.Plugins checkout (src/<Module>); build them\n  once, then re-run this command:\n"
              + "".join(
                  f"    dotnet build <MeshWeaver.Plugins>/src/{m} -c Release -p:MeshWeaverRoot=$HOME/code/MeshWeaver/\n"
                  for m in missing_modules)
              + "  (CI needs none of this: it unpacks the same assemblies from the run's module\n"
                "  bundles and asserts each one — .github/workflows/ci.yml, 'Compile-check every\n"
                "  NodeType'.)")
        return refuse(EXIT_REFUSED_REFS, "the reference set is missing registry-served module "
                                         "assemblies: " + ", ".join(missing_modules))
    print(f"module refs: {len(MODULE_REFS_NOT_IN_IMAGE)} registry-served assembl(ies) present "
          + ", ".join(sorted(MODULE_REFS_NOT_IN_IMAGE)))
    ai_available = bool(ai_refs)
    ref_xml = "\n".join(
        f'    <Reference Include="{os.path.splitext(n)[0]}"><HintPath>{p}</HintPath></Reference>'
        for n, p in sorted(refs.items()))

    # The refs dir carrying the platform's shared frameworks (System.Private.CoreLib present)
    # switches every set to implementation-framework mode — see build_csproj.
    impl_frameworks = "System.Private.CoreLib.dll" in refs
    if impl_frameworks:
        print("mode: IMPLEMENTATION frameworks — compiling against the image's own assemblies "
              "(no SDK ref pack), exactly as the mesh compiles a NodeType")

    all_types = discover_nodetypes(ROOT)
    types = in_scope(all_types, selected)
    if selected is not None:
        print(f"scope: {len(types)} of {len(all_types)} discovered NodeType(s) are in the unit; "
              f"{len(all_types) - len(types)} outside it are not compiled here")
    # Group by (resolved source set, configuration lambda). The lambda is part of the KEY, not just
    # of the payload: two NodeTypes can share a source set while carrying different lambdas, and one
    # compile can only prove the lambda it actually contains. Types that share BOTH still collapse to
    # a single build, so the grouping keeps its speed-up.
    sets = {}                       # (frozenset, lambda|None) -> list of node-path str
    node_set = {}                   # node-path str -> frozenset
    empty_declared = {}             # node-path str -> reason (declares/expects sources but got 0 .cs)
    unresolved_foreign = {}         # node-path str -> [(spec, reason)] — cross-repo @X/… found nowhere
    if any(foreign_package(s, ROOT) for _, n in types
           for s in ((n.get("content") or {}).get("sources") or []) if isinstance(s, str)):
        roots = upstream_source_roots()
        print("upstream sources: this tree declares cross-repository `@X/…` sources; resolving them from "
              + (", ".join(str(r) for r in roots) if roots else "NO upstream root (each such spec is RED)"))
    for json_path, node in types:
        misses = []
        s = resolve_sources(json_path, node, ROOT, misses)
        if misses:
            unresolved_foreign[node_dir(json_path).relative_to(ROOT).as_posix()] = misses
        nd = node_dir(json_path)
        name = nd.relative_to(ROOT).as_posix()
        repo = json_path.relative_to(ROOT).parts[0]
        node_set[name] = s
        lam = config_lambda(node)
        # A lambda is compiled even with no .cs of its own — the mesh generates ConfigureHub either
        # way, so a source-less NodeType's configuration is still code that has to type-check.
        if s or lam:
            sets.setdefault((s, lam), []).append(name)
        if not s:
            # No .cs resolved. Distinguish a genuinely source-less type (a pure empty-record
            # dimension: no `sources` field AND no Source folder — correctly skipped) from a type
            # that DECLARES/expects sources but resolves to nothing (a typo'd `shared=@…` path or a
            # missing/empty Source folder — a real hole the mesh compile would hit).
            content = node.get("content") or {}
            declared = content.get("sources")
            own_source = (nd / "Source").is_dir()
            root_source = (ROOT / repo / "Source").is_dir()
            if declared:
                empty_declared[name] = ("declares a `sources` list that resolves to no .cs files — "
                                        "check for a typo'd shared=@ path or a missing Source folder")
            elif own_source or root_source:
                empty_declared[name] = "has a Source/ folder that resolves to zero .cs files"
            # else: no sources declared and no Source folder → legitimately source-less; skip.

    with_lambda = sum(1 for (_, lam) in sets if lam)
    print(f"compile-check: {len(types)} NodeType(s), {len(sets)} distinct source set(s) "
          f"({with_lambda} with a configuration lambda), {len(refs)} ref assemblies")
    try:
        workers, why = compile_parallelism(len(sets), os.environ.get(PARALLEL_ENV),
                                           available_cpus(), available_memory())
    except ValueError as e:
        print(f"error: {e}")
        return refuse(EXIT_USAGE, str(e))
    print(f"compile-check: {workers} build(s) at a time — {why}\n")

    # compile each distinct set; map result back to every node sharing it
    result = {}                     # node-path -> ("ok"|"fail"|"unverifiable", [errors])
    import time
    t0 = time.time()
    ordered = sorted(sets.items(), key=lambda kv: sorted(kv[1])[0])
    work_seconds = 0.0
    cache_dir = os.environ.get(VERDICT_CACHE_ENV, "").strip()
    cache = Path(cache_dir) if cache_dir else None
    cache_stats: dict = {}
    cache_write = os.environ.get(VERDICT_CACHE_WRITE_ENV, "").strip() == "1"
    refs_digest = toolchain = ""
    if cache is not None:
        t_key = time.time()
        refs_digest, toolchain = references_digest(refs), toolchain_identity()
        if refs_digest is None or toolchain is None:
            print("compile-check: verdict cache OFF for this run — "
                  + ("a reference assembly could not be read" if refs_digest is None else "the SDK version could not be read")
                  + "; every set is built")
            cache, refs_digest, toolchain = None, "", ""
    trust_file = os.environ.get(VERDICT_TRUST_ENV, "").strip()
    trusted = cache_public_keys(Path(trust_file).read_text()) if trust_file and Path(trust_file).is_file() else []
    verdict_claims: list = []
    if cache is not None:
        print(f"compile-check: verdict cache {cache} ({'read-write' if cache_write else 'read-only'}; "
              f"{len(trusted)} trusted trunk key(s){'' if trusted else ' — no record can be read'}) — references {refs_digest[:12]} "
              f"({len(refs)} assemblies, keyed in {time.time() - t_key:.1f}s), {toolchain.split(' checker=')[0]}")
    for i, (((s, lam), names), (errors, needs_external, infra_error), seconds) in enumerate(
            compile_sets(ordered, ref_xml, ai_available, impl_frameworks, workers,
                         cache=cache, refs_digest=refs_digest, toolchain=toolchain, stats=cache_stats,
                         cache_write=cache_write, trusted=trusted, claims=verdict_claims), 1):
        work_seconds += seconds
        if infra_error:
            # nonzero build with no CS diagnostic (restore/SDK/MSBuild) — a real, gating failure.
            status, errors = "fail", [infra_error]
        elif not errors:
            status = "ok"
        elif needs_external and all(_is_ai_error(e) for e in errors):
            # AI dlls not locatable AND every diagnostic is attributable to the missing AI types.
            status = "unverifiable"
        else:
            # any error (incl. a non-AI error in an AI-using set) is a genuine compile failure.
            status = "fail"
        for name in names:
            result[name] = (status, errors)
        tag = {"ok": "OK", "fail": "FAIL", "unverifiable": "UNVERIFIABLE"}[status]
        lead = sorted(names)[0]
        extra = f"  (+{len(names)-1} sharing)" if len(names) > 1 else ""
        print(f"  [{i}/{len(sets)}] {tag:12} {lead}{extra}"
              + (f"    {errors[0]}" if errors else ""))
    elapsed = time.time() - t0
    if cache is not None:
        print(f"\ncompile-check: verdict cache — {cache_stats.get('hits', 0)} of {len(sets)} set(s) reused "
              f"(trunk-signed, not built), {len(sets) - cache_stats.get('hits', 0)} built")
        claims_out = os.environ.get(VERDICT_CLAIMS_ENV, "").strip()
        if cache_write and claims_out and verdict_claims:
            try:
                with open(claims_out, "a", encoding="utf-8") as fh:
                    for c in verdict_claims:
                        fh.write(json.dumps(c) + "\n")
                print(f"compile-check: verdict cache — {len(verdict_claims)} record(s) written, awaiting the trunk signature ({claims_out})")
            except OSError:
                pass
    if sets:
        print(f"\ncompile-check: {len(sets)} build(s), {work_seconds:.1f}s of build work in "
              f"{elapsed:.1f}s wall on {workers} worker(s) — parallel speed-up "
              f"{work_seconds / elapsed if elapsed > 0 else 1.0:.1f}×")

    # NodeTypes that declare/expect sources but resolved to zero .cs — a real hole (never compiled),
    # so they FAIL the gate (subject to the same allowlist ratchet as compile failures).
    for name, reason in sorted(empty_declared.items()):
        result[name] = ("fail", [f"no resolvable source: {reason}"])
        print(f"  [--] {'FAIL':12} {name}    no resolvable source: {reason}")
    # …and a cross-repository `@X/…` that resolved nowhere is RED NAMING THE SPEC, whatever the
    # compile of the shorter set said: a set that compiled without a source the mesh would add is
    # not the set the mesh compiles, and a CS0246 that names a type rather than the path sends the
    # author looking in the wrong file.
    for name, line in apply_unresolved_foreign(result, unresolved_foreign):
        print(f"  [--] {'FAIL':12} {name}    {line}")

    allow_all = read_allow()
    allow = scope_allow(allow_all, selected)
    if selected is not None and len(allow) != len(allow_all):
        print(f"\nallow: {len(allow)} of {len(allow_all)} entr(ies) are inside the unit; the other "
              f"{len(allow_all) - len(allow)} belong to packages not compiled here and are not judged")

    # ── gate evaluation ──
    failing = {n for n, (st, _) in result.items() if st == "fail"}

    if args.gen_allow:
        # (--gen-allow with --modules is refused before any work; see the top of main.)
        # 🚨 A rewrite needs the same positive count as a verdict (#6567): a run that compiled
        # nothing (0 NodeTypes found, or every one UNVERIFIABLE) would write an EMPTY allow-file and
        # exit 0 — erasing the ratchet while reading like a successful re-baseline. Refuse first.
        n_judged_gen = sum(1 for st, _ in result.values() if st in ("ok", "fail"))
        if n_judged_gen == 0:
            return refuse(EXIT_REFUSED_NOTHING_JUDGED,
                          f"--gen-allow judged nothing (full tree): {len(types)} NodeType(s) found, "
                          f"0 compiled — {ALLOW_FILE.name} was NOT rewritten")
        lines = [
            "# compile-check.allow — the compile-debt backlog (RATCHET: must only ever SHRINK).",
            "#",
            "# Each NodeType listed here fails to compile against the current core. They are",
            "# grandfathered so the gate can go green on the existing tree, but the ratchet is",
            "# one-way: a NEW non-allowlisted compile failure FAILS the PR, and fixing an",
            "# allowlisted type means REMOVING its line here (the gate FAILS if an allowlisted",
            "# type now compiles CLEAN). Debt only shrinks, never silently lingers.",
            "#",
            "# The obligation these encode is AGENTS.md's 'Reactive, never async' rule plus the",
            "# node-native self-containment rule (Source must compile from core framework types",
            "# only). Two known debt categories seed this file:",
            "#   * UWDeepfield async-port debt — any UWDeepfield type whose Source still uses",
            "#     async/await/Task in hub- or view-reachable code (the 2026-07-21 two-mesh park).",
            "#   * vendored-framework symbol collision — a plugin that VENDORS a core framework's",
            "#     source (BusinessRules, awaiting the core injection seam, PR #54) collides with",
            "#     that framework's dll when compiled against the FULL local core; it compiles on",
            "#     the mesh (which does not load that assembly). Remove once core ships the seam.",
            "#",
            "# Each entry pins a FINGERPRINT of the expected failure (`fp=<codes>` — the sorted",
            "# multiset of error codes). A name-only allowlist would let NEW debt grow inside an",
            "# already-listed type; the fingerprint fails the gate if the type's CURRENT failure",
            "# differs from the recorded one (a new or changed error), even while it stays listed.",
            "#",
            "# Generated by: python3 scripts/compile-check.py --gen-allow",
            "#",
        ]
        for n in sorted(failing):
            errs = result[n][1]
            err = errs[0] if errs else "(no CS error captured)"
            fp = failure_fingerprint(errs)
            lines.append(f"{n}  fp={fp}  # {err}")
        ALLOW_FILE.write_text("\n".join(lines) + "\n", encoding="utf-8")
        print(f"\nwrote {ALLOW_FILE.relative_to(ROOT)} with {len(failing)} known-broken type(s).")
        return 0

    verdict = evaluate_gate(result, allow, node_set)
    clean, unverifiable = verdict["clean"], verdict["unverifiable"]
    new_breaks, fp_drift = verdict["new_breaks"], verdict["fp_drift"]
    known_debt, stale_allow, ghosts = verdict["known_debt"], verdict["stale_allow"], verdict["ghosts"]

    print(f"\n── summary ──  {len(clean)} clean · {len(known_debt)} known-debt · "
          f"{len(new_breaks)} NEW break(s) · {len(fp_drift)} fingerprint-drift · "
          f"{len(stale_allow)} stale-allow · {len(unverifiable)} unverifiable   ({elapsed:.0f}s)")

    gate_fail = False

    if new_breaks:
        gate_fail = True
        print(f"\n✗ {len(new_breaks)} NON-allowlisted NodeType(s) FAIL to compile (regression):")
        for n in new_breaks:
            print(f"  - {n}\n      {result[n][1][0] if result[n][1] else '(no CS error captured)'}")

    if fp_drift:
        gate_fail = True
        print(f"\n✗ {len(fp_drift)} allowlisted type(s) have a CHANGED failure fingerprint "
              f"(new/uncovered error — allowlist does not cover it):")
        for n, exp_fp, cur_fp in fp_drift:
            print(f"  - {n}: allow pins fp={exp_fp} but now fp={cur_fp}")
            print(f"      {result[n][1][0] if result[n][1] else ''}")
            print(f"      fix the new error, or re-baseline with --gen-allow if it is expected debt")

    if stale_allow:
        gate_fail = True
        print(f"\n✗ {len(stale_allow)} allowlisted type(s) now COMPILE CLEAN — remove from "
              f"{ALLOW_FILE.name} (ratchet):")
        for n in stale_allow:
            print(f"  - remove {n} from compile-check.allow — it compiles now")

    if known_debt:
        print(f"\n⚠ {len(known_debt)} known-debt type(s) still failing (allowlisted, not gating):")
        for n in known_debt:
            print(f"  - {n}: {result[n][1][0] if result[n][1] else ''}")

    if unverifiable:
        print(f"\n? {len(unverifiable)} UNVERIFIABLE (needs Microsoft.Extensions.AI, absent locally):")
        for n in unverifiable:
            print(f"  - {n}")

    if ghosts:
        print(f"\n⚠ {len(ghosts)} allowlisted type(s) no longer exist (clean up allow): "
              + ", ".join(ghosts))

    # 🚨 The positive verdict needs a POSITIVE count (#6567): a NodeType whose set compiled to ok or
    # fail. 0 judged printed `✓ compile gate GREEN … 0 clean` and exited 0 — a gate that compiled
    # nothing reading exactly like a gate that passed.
    n_judged = sum(1 for st, _ in result.values() if st in ("ok", "fail"))
    code, kind = judged_verdict(len(types), n_judged, gate_fail, scoped=selected is not None)
    unit = "full tree" if selected is None else f"unit {', '.join(selected)}"
    if kind == "green":
        print(f"\n✓ compile gate GREEN ({unit}): {n_judged} NodeType(s) compiled — {len(clean)} clean, "
              f"{len(known_debt)} known-debt (shrinking), no new breaks.")
    elif kind == "empty-unit":
        print(f"\n○ compile gate: NOTHING TO COMPILE ({unit}) — the selected package(s) declare no "
              "NodeType, so no verdict was needed. This is not a GREEN.")
    if args.report and kind != "nothing-judged":
        write_report(Path(args.report), verdict, result, gate_fail=gate_fail, scope=selected, elapsed=elapsed)
        print(f"verdict written to {args.report}")
    if kind == "nothing-judged":
        # No report either: a caller relaying the verdict (compat-verdict.py) reads a missing report
        # as "the gate died before judging anything" — which is exactly what happened.
        return refuse(code, f"nothing was judged ({unit}): {len(types)} NodeType(s) in scope, "
                            f"{len(unverifiable)} unverifiable, 0 compiled — check MW_REPO_ROOT / "
                            "the working directory and the AI reference assemblies")
    return code


if __name__ == "__main__":
    sys.exit(main())
