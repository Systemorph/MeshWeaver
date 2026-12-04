#!/usr/bin/env python3
"""Reuse unchanged gate dependencies from an attested successful publication.

The source selector proves an entry unaffected (test=false). The baseline resolver proves the
toolchain inputs equal. This helper verifies run identity and artifact availability; absence
keeps the normal build leg. It uses the module lane's existing reuse/receipt path, not a builder.
An explicit --artifact-store reads named artifacts only from that store. GitHub still attests run
identity; an unavailable declared store fails, never falls back to GitHub storage or a rebuild.

ONE BUILD PER ASSEMBLY NAME ACROSS THE REUSED AND THE BUILT (MeshWeaver#3732)
A bundle carries its module-owned in-repo siblings: MeshWeaver.AI's bundle carries its own copy of
MeshWeaver.Markdown.Collaboration. "Unaffected" is therefore not enough to reuse an entry. When the
AI sources change and Collaboration's do not, AI is rebuilt in THIS run's compilation and its bundle
carries THIS run's Collaboration, while a reused Essentials bundle carries the publication run's
Collaboration: two compilations, two builds of one assembly name, and the gate refuses the composed
set ("reaches this mesh as more than one build"). Measured on MeshWeaver.Plugins#4253: 0a54b5391a502a2b
riding AI 1.39.2 against 3884878de5cfae41 as Essentials 1.15.17's declared module, reused from main
run 40272452328. So `cohere` withdraws reuse from every entry whose in-repo ProjectReference closure
shares a project with an entry BUILT here, repeating until nothing changes, because a withdrawn entry
is then built and can pull in the next one. Without `--root` the closures cannot be read, so nothing
is reused.

ON A PULL REQUEST THE ENTRY MUST ALSO BE UNCHANGED SINCE THE BASELINE (Plugins Hosting/CiBuildTimeAnalysis.md #3)
A push narrows by the publication baseline, so `test: false` there means "unchanged since the
baseline". A pull request diffs its MERGE-BASE, so `test: false` only means "this pull request did
not change it": main may have changed the module after the baseline published it. So on a run that
does not narrow by the baseline (`--event` pull_request / merge_group) every annotated entry is also
KEYED at the baseline sha and at HEAD with module-build-key.py (the ledger's content address: project
closure, package versions, requires, every Directory.* import and global build input), plus its package's
release version, and is reused only when both sides agree. When a caller project is named with
--key-project (the shelf, the build extension), MSBuild-evaluated inputs no static walk can list may
lie anywhere outside the node packages, so any change there since the baseline withdraws every reuse.
Both trees are keyed with HEAD's matrix entry, so a compiler switch (`build` / `accept`) main made in
its workflow after the baseline is invisible to the keys: any change under .github/ since the baseline
therefore withdraws every reuse too. Anything unkeyable withdraws the reuse; a failure of the comparison itself
keeps every normal build.

ON A PULL REQUEST A BUNDLE WHOSE SHIPPED BYTES ARE UNCHANGED IS NEVER BUILT (MeshWeaver.Plugins, owner
2026-12-04: "for one module we must NOT HAVE A SINGLE BUILD — the container is there and we must not build
a new one"). A validation run publishes nothing, so what it needs from a module is its BYTES, and those are
a function of less than the publication key: the entry project and every in-repo project it references,
the Directory.* files above them, the global build inputs, the compiler (`build`/`accept`) and the
toolchain (equal by construction — the baseline resolver hands out a publication run only on identical
resolved toolchain inputs). NOT in the bytes: another package's node content (`packages` — a package is
in that set because its MODULE project is in the closure, whose tree hash is keyed already, or because it
is `require`d, which no compiler reads), the entry package's own content hash and release version (the
pack stamps them into the manifest, which no gate composes), and the sibling `<dir>.Test` project (it is
RUN, never shipped). Measured on MeshWeaver.Plugins#6368 (run 47274797580): an Essentials content change
moved `packages/Essentials` in the keys of MeshWeaver.AI and MeshWeaver.Import, and ten bundles were built
whose bytes nothing in the diff could reach. So on pull_request / merge_group (`--event`):
  * every `container` entry with a live bundle in the publication run is a candidate, whatever its `test`
    flag — not only the floor. A reused entry whose suite is owed keeps it: `reuse.needTest` carries the
    selector's `test`, the pack leg plans REUSE with that need_test, and the tests lane runs the suite
    (the lane's test-modules narrowing still applies). Only the bundle is taken, never the verdict;
  * the comparison at the baseline and HEAD is over `bundle_inputs`, the bytes view above. An `sdk` entry
    keeps the full key (its pack follows `--deps-closure` and MeshWeaverPackWith items, which no static
    walk lists);
  * the shelf / extension guard asks MSBuild's own evaluation (`--msbuild-evaluation`, the lane's
    msbuild-evaluate.py output at HEAD and at the publication baseline) whether a changed path is in their
    reach — the same predicate node-repo-scope.py uses to let the diff narrow at all. Without an
    evaluation of BOTH trees the blanket rule above stands.
A push (the publishing path) is unchanged: floor entries only, the full key.
"""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile


class ArtifactStoreError(RuntimeError):
    """A declared artifact store failed; do not silently change storage or retain builds."""


def stored_artifacts(store, repo, run_id, attempt=None, expected_store_id=None):
    """List the source run's named artifacts, preserving expiry and partial-rerun semantics."""
    command = [sys.executable, str(Path(__file__).with_name("ci-run-artifacts.py")), "list",
               "--store", store, "--repository", repo, "--run-id", str(run_id),
               "--include-expired", "true"]
    if attempt is not None:
        command.extend(["--attempt", str(attempt)])
    if expected_store_id is not None:
        command.extend(["--expect-store-id", expected_store_id])
    try:
        result = subprocess.run(command, capture_output=True, text=True, timeout=180, check=True,
                                env={k: v for k, v in os.environ.items() if k != "GITHUB_OUTPUT"})
        listing = json.loads(result.stdout)
        if not isinstance(listing, list):
            raise ValueError("artifact listing is not an array")
        return listing
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        detail = getattr(exc, "stderr", "") or str(exc)
        raise ArtifactStoreError(f"declared artifact store failed: {detail.strip()[:600]}") from exc


# The main runs that publish, and so may be a source: node-repo-publication-base.py's
# REUSE_SOURCE_EVENTS. A pull request's baseline may be the daily `schedule` poll or a publication
# `repository_dispatch` when that is the newest green main run on its own toolchain.
SOURCE_EVENTS = frozenset({"push", "schedule", "repository_dispatch"})


def annotate(entries, run, sha, artifacts, validation=False):
    """Mark the entries whose bundle the publication run holds as reusable.

    On a push only the floor (`test: false`) qualifies. On a validation run (`validation=True`: a pull
    request or a merge group, which publishes nothing) every `container` entry qualifies, and the mark
    carries `needTest` — the selector's `test` — so a reused bundle whose suite is owed is still tested.
    `bundle_inputs` then decides, per entry, whether the bytes really are the publication's."""
    if (run.get("status") != "completed" or run.get("conclusion") != "success"
            or run.get("event") not in SOURCE_EVENTS or run.get("head_branch") != "main"
            or run.get("head_sha") != sha or not re.fullmatch(r"[0-9a-f]{40}", sha)):
        return entries
    live = {a["name"] for a in artifacts if not a.get("expired")}
    result = []
    for entry in entries:
        name = f"module-bundle-{entry['module']}"
        floor = entry.get("test") is False
        candidate = floor or (validation and (entry.get("build") or "sdk") == "container")
        if candidate and not entry.get("ledger") and name in live:
            mark = {"runId": str(run["id"]), "name": name, "source": run["html_url"]}
            if validation:
                mark["needTest"] = not floor
            entry = {**entry, "reuse": mark}
        result.append(entry)
    return result


_INCLUDE = r"<ProjectReference\s[^>]*Include=(?:\"([^\"]+)\"|'([^']+)')"


def project_closure(root, project):
    """Every in-repo project the entry project compiles, itself included, or None if unreadable.

    The edge rule is module-build-key.py's: a `$(…)`-relative reference is the platform's, which
    enters through the image and not through a walk of this repository. None means the closure
    could not be read, and an unreadable closure cannot be shown to share nothing.
    """
    if not project:
        return None
    root = Path(root).resolve()
    start = (root / project).resolve()
    if not start.is_file():
        return None
    seen, queue = set(), [start]
    while queue:
        current = queue.pop()
        if current in seen:
            continue
        seen.add(current)
        text = current.read_text(encoding="utf-8", errors="replace")
        for a, b in re.findall(_INCLUDE, text):
            include = (a or b).strip()
            if "$(" in include:
                continue
            target = (current.parent / include.replace("\\", "/")).resolve()
            try:
                target.relative_to(root)
            except ValueError:
                continue
            if target.is_file():
                queue.append(target)
    return {t.relative_to(root).as_posix() for t in seen}


def platform_shipped(root):
    """The repo's src/MeshWeaver.* project directories the PLATFORM ships, so no bundle carries them.

    Answered by module-owned-platform.sh, the same script the pack's closure and the bundle
    inspection call, so this helper cannot disagree with what a bundle actually carries. This job
    has no platform image, so the script answers from the DECLARED src/platform-shipped.txt and
    says so on stderr. A stale line there can only make a shared project look shipped when it rides;
    the gate's one-build-per-name refusal still catches that case, by name.
    """
    src = Path(root) / "src"
    if not src.is_dir():
        return frozenset()
    script = Path(__file__).with_name("module-owned-platform.sh")
    owned = subprocess.run(["bash", str(script), str(src)], capture_output=True, text=True,
                           timeout=60, check=True)
    sys.stderr.write(owned.stderr)
    owned_names = {n for n in owned.stdout.strip().split(";") if n}
    names = {d.name for d in src.iterdir() if d.is_dir() and (d.name == "MeshWeaver" or d.name.startswith("MeshWeaver."))}
    return frozenset(names - owned_names)


def rides(project, shipped):
    """Whether a bundle carries this in-repo project: everything but a platform-shipped src/<Name>/."""
    parts = project.split("/")
    return not (len(parts) == 3 and parts[0] == "src" and parts[1] in shipped)


def is_reused(entry):
    return bool(entry.get("reuse")) or entry.get("ledger", {}).get("decision") == "reuse"


REUSE_ONLY_EVENTS = frozenset({"pull_request", "merge_group"})


def _load_key_module():
    """module-build-key.py beside this file — the SAME content address the ledger keys builds by."""
    import importlib.util
    path = Path(__file__).with_name("module-build-key.py")
    spec = importlib.util.spec_from_file_location("module_build_key", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def build_inputs(root, entry, mbk):
    """What decides this entry's bundle at `root`: its content address (toolchain constants are equal
    on both sides — the baseline resolver already proved the toolchain) and the RELEASE version its
    package's manifest.lock names (the pack lane checks the reused bundle's version against HEAD's, and
    the content key alone cannot see a change-and-revert that advanced it). Raises ValueError when the
    entry cannot be keyed there."""
    root = Path(root)
    lock = mbk.read_json(root / (entry.get("package") or "") / "manifest.lock")
    version = lock.get("version") if isinstance(lock, dict) else None
    if not isinstance(version, str) or not version:
        raise ValueError(f"{entry.get('package')}/manifest.lock names no release version")
    return {"key": mbk.compute(root, entry, "-", "-", "-")["key"], "version": version}


def bundle_dirs(root, project, mbk):
    """The project directories whose sources a bundle SHIPS: the entry project and every in-repo project
    it references, transitively — NOT the sibling `<dir>.Test` (module-build-key.py's `closure_dirs`
    adds it because the lane runs it; it is never in the bundle)."""
    root = Path(root).resolve()
    start = (root / project).resolve()
    if not start.is_file():
        raise ValueError(f"project {project} does not exist under {root}")
    seen, queue = set(), [start]
    while queue:
        p = queue.pop()
        if p in seen:
            continue
        seen.add(p)
        queue.extend(mbk.project_references(root, p))
    return sorted({p.parent.relative_to(root).as_posix() for p in seen})


def bundle_inputs(root, entry, mbk):
    """What decides a bundle's BYTES at `root` — the validation-run comparison (module docstring, "ON A
    PULL REQUEST A BUNDLE WHOSE SHIPPED BYTES ARE UNCHANGED…"). The publication key minus what only the
    manifest, the suite or another package's node content carries: `packages`, `moduleVersion`, the
    release version and the sibling test project. An `sdk` entry keeps `build_inputs` (its pack reads
    inputs no static walk lists). Raises ValueError when the entry cannot be keyed there."""
    if (entry.get("build") or "sdk") != "container":
        return build_inputs(root, entry, mbk)
    root = Path(root)
    inputs = dict(mbk.compute(root, entry, "-", "-", "-")["inputs"])
    dirs = bundle_dirs(root, entry.get("project") or "", mbk)
    for gone in ("packages", "moduleVersion"):
        inputs.pop(gone, None)
    inputs["closure"] = {d: mbk.tree_hash(root.resolve(), d) for d in dirs}
    inputs["imports"] = mbk.directory_imports(root, dirs)
    return {"bundle": inputs}


def _load_scope_module():
    """node-repo-scope.py beside this file — the SAME evaluated reach the scope narrows by."""
    import importlib.util
    path = Path(__file__).with_name("node-repo-scope.py")
    spec = importlib.util.spec_from_file_location("node_repo_scope", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def evaluated_reach(root, evaluations, projects, scope=None):
    """Every reach entry (a directory, a file or an MSBuild glob) of the named caller projects over the
    given MSBuild evaluations, or None when an evaluation is missing — the caller then keeps the blanket
    rule. ValueError (from node-repo-scope.py) when a named project is in no evaluation."""
    if not projects:
        return frozenset()
    if not evaluations or any(e is None for e in evaluations):
        return None
    scope = scope or _load_scope_module()
    reach = set()
    for project in projects:
        reach |= scope.union_reach(Path(root), list(evaluations), project)
    return frozenset(reach)


def in_reach(changed, reach, scope=None):
    """The changed paths inside `reach` — node-repo-scope.py's own test (a path under a reached directory,
    or matching a reached file or glob; `**` reaches every path). Pure apart from the glob matcher."""
    scope = scope or _load_scope_module()
    return sorted(p for p in changed if p and not p.startswith(NEVER_COMPILED)
                  and any(p.startswith(d + "/") or scope.msbuild_glob_matches(p, d) for d in reach))


# The caller's shelf and build extension are evaluated by MSBuild, whose inputs (linked files,
# explicit imports, property-resolved references) no static walk can enumerate. So when either is
# named, reuse on a pull request also demands that NOTHING outside the node packages changed since
# the baseline: every such path could be one of their inputs. Over-approximate on purpose; the
# directories below hold no compiler input of any project.
NEVER_COMPILED = (".github/", ".claude/")


def outside_packages(changed, package_dirs):
    """The changed paths that lie outside every node package directory (and outside NEVER_COMPILED). Pure."""
    return sorted(p for p in changed if p and not p.startswith(NEVER_COMPILED)
                  and p.split("/", 1)[0] not in package_dirs)


# Each entry's `build` / `accept` (the COMPILER: sdk or container) is part of its content address, but
# both trees above are keyed with HEAD's entry, so a compiler switch main made after the baseline is
# invisible to that comparison. Those fields live in the caller's workflow (its `modules:` input),
# under .github/. So on a pull request any change there since the baseline withdraws every reuse.
MATRIX_CONFIG = (".github/",)


def matrix_config_changed(changed):
    """The changed paths that may define the module matrix (the caller's workflows). Pure."""
    return sorted(p for p in changed if p and p.startswith(MATRIX_CONFIG))


def changed_since(root, sha):
    """The paths changed between `sha` and the working tree at `root`, renames DECOMPOSED.

    `--no-renames` is selection logic, not formatting: with rename detection `--name-only` prints
    only the DESTINATION, so a shelf / extension input moved from tools/ into a node package would
    name only the package path and slip past `outside_packages` while its old location (an MSBuild
    input) changed. `-z` keeps a path containing whitespace whole. Same shape as
    node-repo-scope.py's `changed_files`."""
    out = subprocess.run(["git", "-C", str(root), "diff", "-z", "--no-renames", "--name-only", sha],
                         capture_output=True, text=True, timeout=120, check=True).stdout
    return [p for p in out.split("\0") if p]


def withdraw_all(entries, why):
    """(entries without `reuse`, [(module, why)] for each entry that carried it). Pure."""
    withdrawn = [(e["module"], why) for e in entries if e.get("reuse")]
    return [{k: v for k, v in e.items() if k != "reuse"} for e in entries], withdrawn


def unchanged_since_baseline(entries, head_inputs, base_inputs):
    """(entries, withdrawn): keep `reuse` only on an entry whose build inputs are identical at the
    baseline and at HEAD. `head_inputs` / `base_inputs` map an entry to its inputs or raise
    ValueError (unkeyable ⇒ withdrawn, named). Pure apart from the two callables."""
    result, withdrawn = [], []
    for entry in entries:
        if entry.get("reuse"):
            try:
                same = head_inputs(entry) == base_inputs(entry)
                why = ("its bundle's build inputs changed between the baseline and this tree (this change, "
                       "or main after the baseline published, reaches what the bundle ships)")
            except ValueError as exc:
                same, why = False, f"it cannot be keyed on both trees ({exc})"
            if not same:
                entry = {k: v for k, v in entry.items() if k != "reuse"}
                withdrawn.append((entry["module"], why))
        result.append(entry)
    return result, withdrawn


def baseline_tree_guard(root, sha, extra_projects, evaluations=None):
    """The `since` hook for publication_reuse on a pull request: a worktree at the baseline sha, its
    main-owned locks materialized by the generator beside this script (the one the lane's HEAD used),
    and every annotated entry compared on bundle_inputs (the bytes view). `evaluations`: MSBuild's
    evaluation of HEAD and of the baseline tree; with both, the shelf / extension guard withdraws only for a
    changed path in their evaluated reach, otherwise for any path outside the node packages."""
    mbk = _load_key_module()

    def since(entries):
        if not any(e.get("reuse") for e in entries):
            return entries
        with tempfile.TemporaryDirectory(prefix="publication-baseline-") as tmp:
            base = Path(tmp) / "tree"
            subprocess.run(["git", "-C", str(root), "worktree", "add", "--detach", str(base), sha],
                           capture_output=True, text=True, timeout=300, check=True)
            try:
                generator = Path(__file__).with_name("gen-manifests.py")
                if (base / "scripts" / "gen-manifests.config.json").is_file() and generator.is_file():
                    subprocess.run([sys.executable, str(generator), "--materialize"], capture_output=True,
                                   text=True, timeout=600, check=True, env={**os.environ, "MW_REPO_ROOT": str(base)})
                kept, withdrawn = unchanged_since_baseline(
                    entries, lambda e: bundle_inputs(root, e, mbk), lambda e: bundle_inputs(base, e, mbk))
                changed = []
                if any(e.get("reuse") for e in kept):
                    changed = changed_since(root, sha)
                config = matrix_config_changed(changed)
                if config and any(e.get("reuse") for e in kept):
                    kept, more = withdraw_all(kept, (
                        f"{len(config)} path(s) under .github/ changed since the baseline (e.g. "
                        f"{', '.join(config[:3])}) and could switch a module's compiler (`build` / "
                        f"`accept`), which both trees were keyed with HEAD's value of"))
                    withdrawn += more
                if extra_projects and any(e.get("reuse") for e in kept):
                    reach = evaluated_reach(root, evaluations, extra_projects)
                    if reach is not None:
                        touched = in_reach(changed, reach)
                        if touched:
                            kept, more = withdraw_all(kept, (
                                f"{len(touched)} changed path(s) are in MSBuild's evaluated reach of "
                                f"{', '.join(extra_projects)} (e.g. {', '.join(touched[:3])})"))
                            withdrawn += more
                        else:
                            print(f"publication reuse: no changed path is in MSBuild's evaluated reach of "
                                  f"{', '.join(extra_projects)} (HEAD and the baseline tree)", file=sys.stderr)
                    else:
                        packages = {d.name for t in (Path(root), base) for d in t.iterdir()
                                    if d.is_dir() and (d / "index.json").is_file()}
                        outside = outside_packages(changed, packages)
                        if outside:
                            kept, more = withdraw_all(kept, (
                                f"{len(outside)} path(s) outside the node packages changed since the baseline "
                                f"(e.g. {', '.join(outside[:3])}) and could be an input of "
                                f"{', '.join(extra_projects)} — no MSBuild evaluation of both trees was given"))
                            withdrawn += more
            finally:
                subprocess.run(["git", "-C", str(root), "worktree", "remove", "--force", str(base)],
                               capture_output=True, text=True, timeout=120)
        for module, why in withdrawn:
            print(f"publication reuse: BUILD {module}, not reused: {why}", file=sys.stderr)
        print(f"publication reuse: {sum(bool(e.get('reuse')) for e in kept)} entr(y/ies) unchanged since "
              f"the baseline {sha[:12]} (keyed at both trees)", file=sys.stderr)
        return kept
    return since


def cohere(entries, root, shipped=None):
    """Withdraw publication reuse from every entry that shares a riding project with a built one.

    Returns (entries, withdrawn); withdrawn lists (module, built module or None, reasons). A reused
    bundle was compiled in another run, and a bundle built here carries its own copy of every
    module-owned sibling it references, so two closures that meet on a project both bundles carry
    put one assembly name into the composed set at two builds. A project the platform ships rides
    neither bundle, so meeting there is harmless. Ledger reuse is left alone: the ledger owns that
    decision, and this helper only adds the publication's.
    """
    entries = [dict(e) for e in entries]
    if not any(e.get("reuse") for e in entries):
        return entries, []
    if root is None:
        withdrawn = [(e["module"], None, ["no --root, so the project closures cannot be read"])
                     for e in entries if e.get("reuse")]
        return [{k: v for k, v in e.items() if k != "reuse"} for e in entries], withdrawn
    if shipped is None:
        shipped = platform_shipped(root)
    closures = {}
    for e in entries:
        closure = project_closure(root, e.get("project"))
        # The entry's own project is its bundle's declared module, so it rides whatever the list says.
        closures[e["module"]] = None if closure is None else \
            {p for p in closure if rides(p, shipped) or p == e.get("project")}
    withdrawn = []
    changed = True
    while changed:
        changed = False
        built = [e for e in entries if not is_reused(e)]
        for e in entries:
            if not e.get("reuse"):
                continue
            mine = closures[e["module"]]
            for b in built:
                theirs = closures[b["module"]]
                if mine is None or theirs is None:
                    unread = e["module"] if mine is None else b["module"]
                    shared = [f"the project closure of {unread} could not be read"]
                else:
                    shared = sorted(mine & theirs)
                if shared:
                    e.pop("reuse")
                    withdrawn.append((e["module"], b["module"], shared))
                    changed = True
                    break
    return entries, withdrawn


def publication_reuse(entries, fetch, sha, root, shipped=None, since=None, validation=False):
    """The matrix with publication reuse applied, or the matrix UNCHANGED when it cannot be.

    All or nothing: the annotated list is returned only once coherence has ALSO succeeded. A
    failure after annotation (an unreadable project, a platform witness that fails or times out)
    must not leave the annotations behind, because those are exactly the entries `cohere` had not
    yet cleared, so a reused bundle could sit beside a freshly built one carrying a second build of
    the same assembly. An ArtifactStoreError propagates: a declared store never falls back.
    """
    try:
        run, artifacts = fetch()
        annotated = annotate(entries, run, sha, artifacts, validation)
        if since is not None:
            annotated = since(annotated)
        coherent, withdrawn = cohere(annotated, root, shipped)
    except ArtifactStoreError:
        raise
    except (OSError, ValueError, KeyError, subprocess.SubprocessError):
        print("::warning::publication artifacts unavailable; retaining normal builds", file=sys.stderr)
        return entries
    for module, built, reasons in withdrawn:
        why = (f"it shares {', '.join(reasons)} with {built}, which this run builds, so the reused "
               f"bundle would carry a second build of the same assembly (MeshWeaver#3732)"
               if built else reasons[0])
        print(f"publication reuse: BUILD {module}, not reused: {why}", file=sys.stderr)
    return coherent


def _quietly(call):
    """(call(), what it wrote to stderr). The self-test's failure cases print the same `::warning::`
    the lane prints for a real run, and on a runner that line becomes an ANNOTATION on every run —
    one read as the run's own verdict (\"PR runs logged 'publication artifacts unavailable'\", while the
    run's real call had been handed no baseline at all). Captured here and asserted instead."""
    import contextlib
    import io
    said = io.StringIO()
    with contextlib.redirect_stderr(said):
        result = call()
    return result, said.getvalue()


def self_test():
    entries = [{"module": "Floor", "test": False}, {"module": "Changed", "test": True}]
    run = dict(status="completed", conclusion="success", event="push", head_branch="main",
               head_sha="a" * 40, id=10, html_url="https://example.test/runs/10")
    artifacts = [{"name": "module-bundle-Floor", "expired": False}]
    got = annotate(entries, run, "a" * 40, artifacts)
    assert got[0]["reuse"]["runId"] == "10" and "reuse" not in got[1]
    for change in [dict(conclusion="failure"), dict(event="pull_request"), dict(status="in_progress"),
                   dict(head_branch="other"), dict(head_sha="b" * 40), dict(event="workflow_dispatch")]:
        assert annotate(entries, {**run, **change}, "a" * 40, artifacts) == entries
    # The daily poll and a publication dispatch publish too, so either is a source.
    for event in ("schedule", "repository_dispatch"):
        assert annotate(entries, {**run, "event": event}, "a" * 40, artifacts)[0]["reuse"]["runId"] == "10"
    assert annotate(entries, run, "a" * 40, []) == entries
    assert annotate(entries, run, "a" * 40, [{**artifacts[0], "expired": True}]) == entries
    assert annotate([{**entries[0], "ledger": {"decision": "build"}}], run, "a" * 40, artifacts)[0].get("reuse") is None
    # The wiring, not only the annotation: the lane's "Which selected modules still owe a test
    # run" step writes final.json — the list the pack legs are cut from — and it MUST read this
    # step's annotated output. Cut from the pre-annotation list (Plugins#1853), every reused
    # entry's leg planned BUILD against a global build that had honoured the reuse and emitted
    # nothing; this pins the env line so that regression cannot return in silence.
    lane = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "workflows",
                        "node-repo-module-pack.yml")
    if os.path.exists(lane):
        with open(lane, encoding="utf-8") as fh:
            text = fh.read()
        head = text.split('> "$RUNNER_TEMP/final.json"', 1)[0]
        selection = re.findall(r"SELECTION: \$\{\{ (steps\.[a-z-]+\.outputs\.modules) \}\}", head)
        assert selection and selection[-1] == "steps.reuse.outputs.modules", \
            f"final.json must be cut from the reuse-annotated list, not {selection}"
    # One build per assembly name across the reused and the built (MeshWeaver#3732), in the
    # Plugins#4253 shape: AI changed and references Collab, Collab did not change, Maps shares
    # nothing. Collab must be BUILT with AI, and Maps may still be reused.
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)

        def proj(name, *refs):
            (root / "src" / name).mkdir(parents=True)
            items = "".join(f'<ProjectReference Include="../{r}/{r}.csproj" />' for r in refs)
            items += '<ProjectReference Include="$(MeshWeaverRoot)/src/Platform/Platform.csproj" />'
            (root / "src" / name / f"{name}.csproj").write_text(
                f"<Project><ItemGroup>{items}</ItemGroup></Project>")

        def entry(module, test):
            return {"module": module, "project": f"src/{module}/{module}.csproj", "test": test}

        proj("Collab")
        proj("AI", "Collab")
        proj("Maps")
        proj("Doc", "Collab")
        proj("Shared")
        proj("Wide", "Collab", "Shared")
        proj("Narrow", "Shared")
        live = [{"name": f"module-bundle-{m}", "expired": False}
                for m in ("Collab", "AI", "Maps", "Doc", "Wide", "Narrow")]
        got, withdrawn = cohere(annotate([entry("Collab", False), entry("AI", True), entry("Maps", False)],
                                         run, "a" * 40, live), root)
        by = {e["module"]: e for e in got}
        assert "reuse" not in by["Collab"], "a sibling riding a built bundle must be built with it"
        assert "reuse" in by["Maps"], "an entry sharing no project with a built one stays reused"
        assert withdrawn == [("Collab", "AI", ["src/Collab/Collab.csproj"])], withdrawn
        # Transitive: Narrow shares nothing with AI, only Shared with Wide. Wide is withdrawn because it
        # shares Collab with AI, and once Wide is built here Narrow's reused Shared would be a second
        # build, so Narrow goes on the next pass.
        got, withdrawn = cohere(annotate([entry("Narrow", False), entry("AI", True), entry("Wide", False)],
                                         run, "a" * 40, live), root)
        assert not any("reuse" in e for e in got), got
        assert [w[:2] for w in withdrawn] == [("Wide", "AI"), ("Narrow", "Wide")], withdrawn
        # Nothing built: nothing can diverge, so every unaffected entry stays reused.
        got, _ = cohere(annotate([entry("Collab", False), entry("Doc", False)], run, "a" * 40, live), root)
        assert all("reuse" in e for e in got), got
        # An unreadable closure cannot be shown to share nothing, and without a root nothing is reused.
        ghost = {"module": "Ghost", "project": "src/Ghost/Ghost.csproj", "test": False}
        got, _ = cohere(annotate([ghost, entry("AI", True)], run, "a" * 40,
                                 [{"name": "module-bundle-Ghost"}]), root)
        assert "reuse" not in got[0], got
        got, _ = cohere(annotate([entry("Maps", False)], run, "a" * 40, live), None)
        assert "reuse" not in got[0], got
        # A project the platform ships rides no bundle (module-owned-platform.sh), so two closures
        # meeting only there stay apart: Plugins' MeshWeaver.Blazor is referenced by nearly every
        # module and would otherwise withdraw almost every reuse whenever anything is built.
        proj("MeshWeaver.Shell")
        proj("MeshWeaver.Owned")
        proj("MeshWeaver.Front", "MeshWeaver.Shell")
        proj("MeshWeaver.Side", "MeshWeaver.Shell")
        proj("MeshWeaver.Back", "MeshWeaver.Owned")
        (root / "src" / "platform-shipped.txt").write_text("# the image ships these\nMeshWeaver.Shell\n")
        live += [{"name": f"module-bundle-MeshWeaver.{m}"} for m in ("Side", "Back")]
        got, withdrawn = cohere(annotate([entry("MeshWeaver.Front", True), entry("MeshWeaver.Side", False)],
                                         run, "a" * 40, live), root)
        assert "reuse" in got[1] and not withdrawn, (got, withdrawn)
        got, withdrawn = cohere(annotate([entry("MeshWeaver.Owned", True), entry("MeshWeaver.Back", False)],
                                         run, "a" * 40, live), root)
        assert "reuse" not in got[1], "an owned project rides, so sharing it still withdraws"
        # All or nothing: a coherence failure AFTER annotation (an unreadable project, a platform
        # witness that fails or times out) keeps the normal builds, never the annotations it had
        # not yet cleared (Collab would otherwise stay reused beside the AI built here).
        class Unreadable:
            def __contains__(self, name):
                raise OSError("platform witness failed")
        fetch = lambda: (run, live)
        plain = [entry("Collab", False), entry("AI", True)]
        got, said = _quietly(lambda: publication_reuse(plain, fetch, "a" * 40, root, Unreadable()))
        assert not any("reuse" in e for e in got), got
        assert "publication artifacts unavailable" in said, said
        got = publication_reuse(plain, fetch, "a" * 40, root)
        assert [("reuse" in e) for e in got] == [False, False], got
        got = publication_reuse([entry("Maps", False), entry("AI", True)], fetch, "a" * 40, root)
        assert "reuse" in got[0], "the success path still reuses"

        def store_down():
            raise ArtifactStoreError("declared store unavailable")
        try:
            publication_reuse(plain, store_down, "a" * 40, root)
            raise AssertionError("a declared store failure must not fall back")
        except ArtifactStoreError:
            pass
    # ON A PULL REQUEST: reuse survives only where the build inputs agree at the baseline and HEAD.
    reused = [{"module": "Same", "reuse": {"runId": "10"}}, {"module": "Moved", "reuse": {"runId": "10"}},
              {"module": "Ghost", "reuse": {"runId": "10"}}, {"module": "Built"}]

    def head(e):
        return {"Same": "k1", "Moved": "k2", "Ghost": "k3", "Built": "k4"}[e["module"]]

    def base(e):
        if e["module"] == "Ghost":
            raise ValueError("no such project at the baseline")
        return {"Same": "k1", "Moved": "OLD", "Built": "k4"}[e["module"]]
    got, withdrawn = unchanged_since_baseline(reused, head, base)
    assert [("reuse" in e) for e in got] == [True, False, False, False], got
    assert [w[0] for w in withdrawn] == ["Moved", "Ghost"], withdrawn
    assert "cannot be keyed" in withdrawn[1][1], withdrawn
    # The hook runs BEFORE coherence, inside the all-or-nothing envelope: a hook that fails keeps
    # every normal build, and a withdrawn entry is built (so cohere sees it as built).
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        for name in ("A", "B"):
            (root / "src" / name).mkdir(parents=True)
            (root / "src" / name / f"{name}.csproj").write_text("<Project/>")
        live = [{"name": "module-bundle-A"}, {"name": "module-bundle-B"}]
        mk = lambda m: {"module": m, "project": f"src/{m}/{m}.csproj", "test": False}  # noqa: E731
        drop_b = lambda es: [({k: v for k, v in e.items() if k != "reuse"} if e["module"] == "B" else e) for e in es]  # noqa: E731
        got = publication_reuse([mk("A"), mk("B")], lambda: (run, live), "a" * 40, root, frozenset(), since=drop_b)
        assert [("reuse" in e) for e in got] == [True, False], got

        def broken(es):
            raise subprocess.CalledProcessError(128, ["git", "worktree"])
        got, said = _quietly(lambda: publication_reuse([mk("A"), mk("B")], lambda: (run, live), "a" * 40, root,
                                                       frozenset(), since=broken))
        assert not any("reuse" in e for e in got), "a failed baseline comparison keeps every normal build"
        assert "publication artifacts unavailable" in said, said
        # build_inputs, over the real content address: equal trees agree, a moved closure does not,
        # and neither does an advanced release version on identical content.
        mbk = _load_key_module()
        for t in ("head", "base"):
            (root / t / "src" / "A").mkdir(parents=True)
            (root / t / "src" / "A" / "A.csproj").write_text("<Project/>")
            (root / t / "Pkg").mkdir()
            (root / t / "Pkg" / "manifest.lock").write_text('{"moduleVersion": "m1", "version": "1.2.3"}')
        entry = {"package": "Pkg", "module": "A", "project": "src/A/A.csproj"}
        assert build_inputs(root / "head", entry, mbk) == build_inputs(root / "base", entry, mbk)
        (root / "head" / "src" / "A" / "Code.cs").write_text("class C {}")
        assert build_inputs(root / "head", entry, mbk) != build_inputs(root / "base", entry, mbk), \
            "NEGATIVE CONTROL: a source file main added after the baseline is a different build"
        (root / "base" / "src" / "A" / "Code.cs").write_text("class C {}")
        (root / "head" / "Pkg" / "manifest.lock").write_text('{"moduleVersion": "m1", "version": "1.2.4"}')
        assert build_inputs(root / "head", entry, mbk) != build_inputs(root / "base", entry, mbk), \
            "NEGATIVE CONTROL: a change-and-revert that advanced the release version is not reused"
        (root / "base" / "Pkg" / "manifest.lock").write_text('{"moduleVersion": "m1"}')
        try:
            build_inputs(root / "base", entry, mbk)
            raise AssertionError("a lock with no release version must not key on nothing")
        except ValueError:
            pass
    # The shelf / extension rule: only node-package content may differ since the baseline.
    assert outside_packages(["Pkg/Guide.md", ".github/workflows/ci.yml", ".claude/x.md"], {"Pkg"}) == []
    assert outside_packages(["Pkg/a.md", "src/Shelf/Linked.cs", "Directory.Build.props", "tools/x.props"],
                            {"Pkg"}) == ["Directory.Build.props", "src/Shelf/Linked.cs", "tools/x.props"], \
        "NEGATIVE CONTROL: src/, root and tools/ paths may be MSBuild inputs of the shelf"
    # The matrix rule: a compiler switch lives in the caller's workflow, which neither key sees.
    assert matrix_config_changed(["Pkg/a.md", "src/A/A.cs", "Directory.Build.props"]) == [], \
        "content and source changes alone do not touch the matrix configuration"
    assert matrix_config_changed(["Pkg/a.md", ".github/workflows/ci.yml"]) == [".github/workflows/ci.yml"], \
        "NEGATIVE CONTROL: a workflow edit since the baseline may switch an entry from sdk to container"
    got, more = withdraw_all([{"module": "A", "reuse": {"runId": "1"}}, {"module": "B"}], "why")
    assert not any("reuse" in e for e in got) and more == [("A", "why")], (got, more)
    # The rename rule, on a real repository: a move from tools/ into a package names BOTH ends.
    with tempfile.TemporaryDirectory(prefix="publication-rename-") as tmp:
        def git(*args):
            return subprocess.run(["git", "-C", tmp, "-c", "user.name=t", "-c", "user.email=t@t",
                                   "-c", "commit.gpgsign=false", *args],
                                  capture_output=True, text=True, timeout=60, check=True).stdout
        git("init", "-q")
        (Path(tmp) / "tools").mkdir()
        (Path(tmp) / "Pkg").mkdir()
        (Path(tmp) / "Pkg" / "index.json").write_text("{}\n")
        (Path(tmp) / "tools" / "Shelf Linked.props").write_text("<Project>\n" + "<!-- body -->\n" * 20 + "</Project>\n")
        git("add", "-A")
        git("commit", "-q", "-m", "baseline")
        baseline = git("rev-parse", "HEAD").strip()
        git("mv", "tools/Shelf Linked.props", "Pkg/Shelf Linked.props")
        moved = changed_since(tmp, baseline)
        assert sorted(moved) == ["Pkg/Shelf Linked.props", "tools/Shelf Linked.props"], moved
        assert outside_packages(moved, {"Pkg"}) == ["tools/Shelf Linked.props"], \
            "a shelf input moved INTO a package still changed outside the packages"
        detected = git("diff", "-M", "--name-only", baseline).split("\n")
        assert outside_packages(detected, {"Pkg"}) == [], (
            "NEGATIVE CONTROL: with rename detection the source end vanishes, which is the defect "
            f"changed_since exists to prevent (got {detected})")
    validation_self_test(run)
    print("publication reuse: 47 + 22 assertions passed (the last 22: a validation run's bundle-bytes reuse)")


def validation_self_test(run):
    """A pull request reuses every bundle whose SHIPPED inputs are unchanged, and nothing else."""
    # annotate: on a validation run every container entry is a candidate and keeps its owed suite.
    live = [{"name": f"module-bundle-{m}"} for m in ("Floor", "Changed", "Sdk")]
    es = [{"module": "Floor", "test": False, "build": "container"},
          {"module": "Changed", "test": True, "build": "container"},
          {"module": "Sdk", "test": True}]
    got = {e["module"]: e for e in annotate(es, run, "a" * 40, live, validation=True)}
    assert got["Floor"]["reuse"]["needTest"] is False, got
    assert got["Changed"]["reuse"]["needTest"] is True, "a reused bundle whose suite is owed is still TESTED"
    assert "reuse" not in got["Sdk"], "an sdk entry's pack reads inputs no static walk lists — never a candidate"
    pushed = {e["module"]: e for e in annotate(es, run, "a" * 40, live)}
    assert "reuse" in pushed["Floor"] and "needTest" not in pushed["Floor"]["reuse"], pushed
    assert "reuse" not in pushed["Changed"], "NEGATIVE CONTROL: a push (the publishing path) reuses the floor only"
    # bundle_inputs: what a pull request compares at the baseline and HEAD.
    mbk = _load_key_module()
    with tempfile.TemporaryDirectory() as tmp:
        def tree(name):
            t = Path(tmp) / name
            for d, refs in (("Collab", ""), ("AI", '<ProjectReference Include="../Collab/Collab.csproj" />'),
                            ("AI.Test", '<ProjectReference Include="../AI/AI.csproj" />')):
                (t / "src" / d).mkdir(parents=True)
                (t / "src" / d / f"{d}.csproj").write_text(f"<Project><ItemGroup>{refs}</ItemGroup></Project>")
                (t / "src" / d / "Code.cs").write_text(f"class {d.replace('.', '')} {{}}")
            for pkg, module, requires in (("AI", "AI", []), ("Essentials", "Collab", ["AI"])):
                (t / pkg).mkdir()
                (t / pkg / "index.json").write_text(json.dumps(
                    {"content": {"module": module, "requires": requires}}))
                (t / pkg / "manifest.lock").write_text('{"moduleVersion": "m1", "version": "1.0.0"}')
            return t
        base, head = tree("base"), tree("head")
        ai = {"package": "AI", "module": "AI", "project": "src/AI/AI.csproj", "build": "container"}
        assert bundle_dirs(head, ai["project"], mbk) == ["src/AI", "src/Collab"], bundle_dirs(head, ai["project"], mbk)
        assert bundle_inputs(head, ai, mbk) == bundle_inputs(base, ai, mbk)
        # The #6368 shape: Essentials' node content moved, so its content hash moved — AI's bytes did not.
        (head / "Essentials" / "manifest.lock").write_text('{"moduleVersion": "m2", "version": "1.1.0"}')
        assert build_inputs(head, ai, mbk) != build_inputs(base, ai, mbk), \
            "the publication key DOES move (packages/Essentials) — the reason this view exists"
        assert bundle_inputs(head, ai, mbk) == bundle_inputs(base, ai, mbk), \
            "another package's node content is not an input of AI's bytes"
        # The entry's own content hash and release version are manifest fields, not bytes.
        (head / "AI" / "manifest.lock").write_text('{"moduleVersion": "m9", "version": "1.0.7"}')
        assert bundle_inputs(head, ai, mbk) == bundle_inputs(base, ai, mbk)
        # The sibling test project is RUN, never shipped.
        (head / "src" / "AI.Test" / "NewTest.cs").write_text("class T {}")
        assert bundle_inputs(head, ai, mbk) == bundle_inputs(base, ai, mbk), "a test-only change ships nothing"
        # NEGATIVE CONTROLS: a referenced project's source, an inherited Directory file, the compiler.
        (head / "src" / "Collab" / "Code.cs").write_text("class Collab { int x; }")
        assert bundle_inputs(head, ai, mbk) != bundle_inputs(base, ai, mbk), \
            "NEGATIVE CONTROL: a referenced project's source is a shipped input"
        (base / "src" / "Collab" / "Code.cs").write_text("class Collab { int x; }")
        assert bundle_inputs(head, ai, mbk) == bundle_inputs(base, ai, mbk)
        (head / "src" / "Directory.Build.props").write_text("<Project />")
        assert bundle_inputs(head, ai, mbk) != bundle_inputs(base, ai, mbk), \
            "NEGATIVE CONTROL: a Directory file above the closure is a compiler input"
        (base / "src" / "Directory.Build.props").write_text("<Project />")
        assert bundle_inputs(head, {**ai, "accept": "targets"}, mbk) != bundle_inputs(base, ai, mbk), \
            "NEGATIVE CONTROL: the compiler contract (`accept`) is an input"
        sdk = {k: v for k, v in ai.items() if k != "build"}
        assert bundle_inputs(head, sdk, mbk) != bundle_inputs(base, sdk, mbk), \
            "NEGATIVE CONTROL: an sdk entry keeps the full key, so a moved release version is a different build"
        # The shelf guard: MSBuild's evaluated reach, both trees, the scope's own predicate.
        evaluation = {"projects": {"src/Shelf/Shelf.csproj": {
            "imports": ["src/Directory.Build.props"], "items": {"Compile": ["src/Shelf/A.cs", "tools/Linked.cs"]},
            "references": [], "declaredPatterns": ["tools/*.props"]}}}
        (head / "src" / "Shelf").mkdir()
        reach = evaluated_reach(head, [evaluation, evaluation], ["src/Shelf/Shelf.csproj"])
        assert in_reach(["src/AI.Test/NewTest.cs", "Essentials/Email/Source/X.cs"], reach) == [], \
            "a test project file and node content are outside the shelf's evaluated reach"
        assert in_reach(["src/Shelf/B.cs", "tools/Linked.cs", "tools/new.props", "src/Directory.Build.props"],
                        reach) == ["src/Directory.Build.props", "src/Shelf/B.cs", "tools/Linked.cs", "tools/new.props"], \
            "NEGATIVE CONTROL: the shelf's directory, its linked item, its glob and its import are in reach"
        assert evaluated_reach(head, [evaluation, None], ["src/Shelf/Shelf.csproj"]) is None, \
            "a missing evaluation of either tree keeps the blanket rule"
        assert evaluated_reach(head, None, ["src/Shelf/Shelf.csproj"]) is None
        unknown = {"projects": {"src/Shelf/Shelf.csproj": {**evaluation["projects"]["src/Shelf/Shelf.csproj"],
                                                           "unknownPatterns": ["$(Prop)/**"]}}}
        assert in_reach(["src/AI.Test/NewTest.cs"], evaluated_reach(head, [unknown, evaluation],
                                                                    ["src/Shelf/Shelf.csproj"])) != [], \
            "NEGATIVE CONTROL: an unresolved pattern reaches every path"
        assert load_evaluations([]) is None and load_evaluations(["one.json"]) is None, \
            "fewer than two evaluations keeps the blanket rule"


def load_evaluations(paths):
    """The MSBuild evaluations named, or None unless exactly two (HEAD's and the baseline's) are readable —
    a reach read off one tree cannot see a path the other tree alone reaches."""
    paths = [x for x in paths if x]
    if len(paths) != 2:
        if paths:
            print(f"publication reuse: {len(paths)} MSBuild evaluation(s) given, not HEAD's and the baseline's — "
                  "the shelf guard keeps the blanket rule", file=sys.stderr)
        return None
    try:
        scope = _load_scope_module()
        return [scope.load_msbuild_evaluation(x) for x in paths]
    except (OSError, ValueError) as exc:
        print(f"publication reuse: an MSBuild evaluation is unreadable ({exc}) — the shelf guard keeps the "
              "blanket rule", file=sys.stderr)
        return None


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--matrix")
    p.add_argument("--run", default="")
    p.add_argument("--sha", default="")
    p.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", ""))
    p.add_argument("--artifact-store", default="",
                   help="explicit named artifact store; empty/gha keeps GitHub storage, no fallback when declared")
    p.add_argument("--root", default=None,
                   help="the repository checkout the matrix projects resolve against; without it nothing is reused")
    p.add_argument("--event", default=os.environ.get("GITHUB_EVENT_NAME", ""),
                   help="the run's event; pull_request / merge_group also key every entry at the baseline and HEAD")
    p.add_argument("--key-project", action="append", default=[],
                   help="a caller compiler-input project (shelf, build extension) whose tree must also be unchanged since the baseline on a pull request; repeatable")
    p.add_argument("--msbuild-evaluation", action="append", default=[],
                   help="msbuild-evaluate.py output for a --key-project tree, HEAD's and the publication "
                        "baseline's (repeatable); with both, the shelf guard reads MSBuild's evaluated reach")
    p.add_argument("--self-test", action="store_true")
    p.add_argument("--expect-store-id", default=None, help="physical store identity resolved by this run's first producer")
    a = p.parse_args()
    if a.self_test:
        self_test()
        return 0
    entries = json.loads(a.matrix)
    own_store = bool(a.artifact_store and a.artifact_store != "gha")
    if own_store:
        try:
            # Check the declared mount even when no unchanged module needs a historical artifact.
            stored_artifacts(a.artifact_store, a.repo, os.environ.get("GITHUB_RUN_ID", "1"),
                             expected_store_id=a.expect_store_id)
        except ArtifactStoreError as exc:
            print(f"::error::{exc}", file=sys.stderr)
            return 1
    validation = a.event in REUSE_ONLY_EVENTS
    if a.run and a.sha and (validation or any(e.get("test") is False for e in entries)):
        if not a.run.isdigit() or not re.fullmatch(r"[\w.-]+/[\w.-]+", a.repo):
            print("::warning::publication artifacts unavailable; retaining normal builds", file=sys.stderr)
        else:
            def api(path, *args):
                return json.loads(subprocess.run(["gh", "api", path, *args], capture_output=True,
                                                 text=True, timeout=60, check=True).stdout)

            def fetch():
                run = api(f"repos/{a.repo}/actions/runs/{a.run}")
                if own_store:
                    return run, stored_artifacts(a.artifact_store, a.repo, a.run, run.get("run_attempt"),
                                                 a.expect_store_id)
                pages = api(f"repos/{a.repo}/actions/runs/{a.run}/artifacts?per_page=100", "--paginate", "--slurp")
                return run, [art for page in pages for art in page["artifacts"]]
            try:
                since = None
                if validation:
                    evaluations = load_evaluations(a.msbuild_evaluation)
                    since = (baseline_tree_guard(Path(a.root), a.sha, [k for k in a.key_project if k], evaluations)
                             if a.root else (lambda es: [{k: v for k, v in e.items() if k != "reuse"} for e in es]))
                entries = publication_reuse(entries, fetch, a.sha, a.root, since=since, validation=validation)
            except ArtifactStoreError as exc:
                print(f"::error::{exc}", file=sys.stderr)
                return 1
    build = [e for e in entries if not e.get("reuse") and e.get("ledger", {}).get("decision") != "reuse"]
    print(f"publication reuse: {sum(bool(e.get('reuse')) for e in entries)} unchanged gate dependencies", file=sys.stderr)
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a") as out:
            out.write(f"modules={json.dumps(entries)}\nbuild={json.dumps(build)}\n")
    print(json.dumps(entries))
    return 0


if __name__ == "__main__":
    sys.exit(main())
