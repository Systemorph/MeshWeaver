#!/usr/bin/env python3
"""A dependent's `requires` floor is DERIVED: the tool raises it, nobody types it.

    python3 derive-requires-floors.py --root <repo> [--base <sha>]            # the gate: exit 1 on an owed raise
    python3 derive-requires-floors.py --root <repo> [--base <sha>] --write    # derive AND write the raises here
    python3 derive-requires-floors.py --root <repo> [--base <sha>] --plan F   # derive; the edits as JSON in F
    python3 derive-requires-floors.py --apply F --root DIR                    # write a plan onto another tree
    python3 derive-requires-floors.py --self-test

    cross-repository dependencies (rule 3, needs --base):
      --upstream Systemorph/MeshWeaver.Plugins[,Systemorph/…]   repositories whose `<Package>/vX.Y.Z` tags are
                                                                the published releases (default: the fleet's)
      --upstream-cache DIR                                       where their partial clones are kept
      env MW_UPSTREAM_TOKEN                                      a token that can read them (private repositories)

    core surface (rule 4, needs --base):
      --core-surface main         the core line whose sealed sets a package's `minMeshVersion` names
      --core-cache DIR            where core's partial clone is kept
      env GH_TOKEN                a token for the REST listing of core's CD runs (core is public; raises the limit)

THE CANONICAL COPY lives in Systemorph/MeshWeaver `.github/scripts/` and is fetched by the reusable lane
`.github/workflows/node-repo-derive-floors.yml` at the lane's own vintage. It acts on `--root` (default:
the working directory's repository), never on wherever this file sits. It began as
MeshWeaver.Plugins `scripts/check-requires-floor-moves.py` (Plugins #6214 and its predecessors), which
only one repository could run: every satellite (Reinsurance, SocialMedia, Manufacturing, Education)
typed its floors by hand - Reinsurance #365 typed `Process@^4.19.0` for a Process release that lives in
MeshWeaver.Plugins. Doc: core `Doc/Architecture/ModuleVersioning` -> "Request the min version";
MeshWeaver.Plugins `Hosting/PackageFloors.md` -> "Requires floors are derived".

OWNER DIRECTIVE (2026-11-30): "correct instructions that, when new apis are used, it sets floor
automatically." Until then this file was a gate that went RED and told the author what to type:
Crm moved 4.2 -> 4.3 (#6199) while TimeTracking changed (#6202), TimeTracking kept `Crm@^4.2.0`, and
every pull request that merged main went red until a person raised the line by hand (#6209). The
floor is now written by the tool - on a pull request by the `Derive dependency floors` workflow
(.github/workflows/derive-floors.yml), which pushes the derived lines onto the branch with the App
token - and this gate stays RED only while a derived raise is not on the branch yet. Doc:
Hosting/PackageFloors.md -> "Requires floors are derived".

WHY A FLOOR EXISTS - the 2026-10-04 control-instance review outage. Hosting 1.55/1.56 called
`ThreadPreparation.Group`, which exists only in AI 1.21, while the control instance still ran AI
1.20.4: every review start failed with `MissingMethodException`. `requires` is the ONLY declaration
the platform can compare with what loads (core ModuleDependencyFloor, MeshWeaver#6067).

RULE 1 - THE WINDOW (derived, never typed). For a package B that requires A (`A@^X.Y.Z`): let C_A be
the commit that brought A's CURRENT MAJOR.MINOR onto the first-parent line of HEAD (a pull request's
merge ref has main's tip as first parent, so for a dependency bumped on main C_A is that merge, and
for one bumped in this pull request it is the merge ref itself). If B's code (`.cs` under B/, or
anything under its module's project) changed after C_A's parent, B's floor becomes at least `A@^X'.Y'.0`
(A's current MAJOR.MINOR). It is a sound lower bound, not a proof: we cannot know which A members B
uses, but "B changed while A's new minor was in the tree" is exactly when B can start using them,
and a floor higher than needed only delays adoption. A change that bumps A and edits B in the SAME
pull request is the special case where C_A is the pull request itself (`--base` widens the window to
the whole pull request, so the commit order inside it does not matter). A settle of B's lock does NOT
close the window: a settle proves nothing about which members B's code uses, so a stale floor that
reached main is derived by the next pull request that runs (the identical line in each, so they
merge cleanly) and then never again. The rule needs no --base: it
is a property of the tree and its first-parent history, so the same answer comes out on main, on a
merge ref and on a branch (where it can only see less, never invent a raise).
ALWAYS: a floor may not exceed the dependency's own declared version, compared to the PATCH
(`AI@^1.20.5` against AI 1.20.4 can never be met) - that one is RED, never written (lowering a floor
someone raised is not the tool's call).

RULE 2 - A NEW PUBLIC MEMBER (against --base). MeshWeaver.Plugins#4815 added
`LanguageModelCatalogSource.ModelIdsScopedToSource` to AI and set it from OpenAI in the SAME change,
with no version bump: AI's derived patch moved and OpenAI kept `AI@^1.23.0`, and an image that
carried the new OpenAI beside an instance's AI 1.43.14 failed readiness on `MissingMethodException`
(Plugins#5550). So when A's changed sources declare a NEW public member (a name its sources did not
carry at the base) and B's changed code uses it, A's MINOR is BUMPED (`content.version` X.Y ->
X.Y+1, written by the tool) and B's floor raised to it. A derived patch cannot be named in the pull
request that creates it; the minor is the authored unit, so the tool authors it.

RULE 3 - A DEPENDENCY IN ANOTHER REPOSITORY (against --base). Rules 1 and 2 read the dependency's
version from the tree; a satellite's dependency (Reinsurance's `Process`, Manufacturing's `Publish`)
is not in it. Its releases are its `<Package>/vX.Y.Z` tags in the repository that owns it, so the
floor is read from THERE: for every surface item a dependent's change ADDS - a node typed by one of
the dependency's NodeTypes (`"nodeType": "Process/Book"` needs the node `Process/Book` in the
release), or a C# name the dependency declares public (`ProcessMoves`) and the dependent does not
declare itself - the tool finds the FIRST published release of the dependency that carries it and
raises the floor to that exact version (`Process@^4.3.0` -> `Process@^4.5.0`). A surface no
published release carries yet (the dependency's pull request has not merged or not been tagged) is
SAID, never written and never red: nothing can be derived until it is published, and the floor the
author holds is left alone. A floor is only ever raised; the search stays inside the floor's MAJOR.

RULE 4 - CORE SURFACE -> minMeshVersion (against --base, with --core-surface). A package's
`content.minMeshVersion` admits every platform set at or above it, so a change that uses core surface
NEWER than that set ships a package an older mesh syncs and cannot compile. Measured twice in
MeshWeaver.Reinsurance, whose CI compiles only against the newest sealed set and so stayed green:
#345 moved Underwriting onto core's `ChipBarTemplate` (first sealed in 4.0.14544) with the floor at
4.0.13190, and an instance on an older core recorded `CS0103 'ChipBarTemplate'` for
Underwriting/Submission (Reinsurance#454); #451 used `[NodeTypeValidator]` (first sealed in 4.0.16287)
with the floor at 4.0.14544, hand-raised by #452 (Reinsurance#453). So for every C# name a package's
change ADDS (comments and strings stripped, its own repository's declarations excluded) that core
declares public in `src/` at the newest sealed set and that appears nowhere in core's sources at the
set the floor names, the tool finds the lowest set from which EVERY set declares it and raises the
floor to it - the floor the author would have had to type, written instead. "The first set that
declares it" is not that floor: a set's number is the CD run that built it, runs overlap, and a run
that started later can publish an older commit under the higher number (MeshWeaver.Plugins#8313). A name core already used as a word
at the floor is never blamed (core re-declaring `Message` says nothing about which `Message` the
package binds), so the rule misses what only the compiler can attribute (MeshWeaver.Plugins'
`Missing core surface` job covers that from the compile error); a miss is a rule that stays silent,
never a wrong floor. The sets are the core CD runs on the line that promoted one, the only readable ones,
and the one a floor names is SEALED (resolve-platform.py's test, whatever the run concluded afterwards): a
floor older than the oldest of them is judged against that oldest set and SAID.
"""
from __future__ import annotations

import json
import pathlib
import re
import subprocess
import sys
from dataclasses import dataclass, field


def _module_project_dir(root, name, required=False):
    """The project directory of module (assembly) `name`: `<any depth under src/>/<name>/<name>.csproj`.
    When the repository carries MeshWeaver.Plugins' resolver (`scripts/project-closure.py` defining
    `module_project_dir`) THAT is used, so this copy and the repository's own graph can never
    disagree; otherwise the same rule is applied here (exactly one match; two is a hard error; none
    is None unless `required`)."""
    resolver = pathlib.Path(root) / "scripts" / "project-closure.py"
    if resolver.is_file():
        import importlib.util as _iu
        spec = _iu.spec_from_file_location("project_closure_resolver", resolver)
        module = _iu.module_from_spec(spec)
        spec.loader.exec_module(module)
        # 🚨 Only a resolver that HAS `module_project_dir` is THE resolver: a satellite carries an older
        # `project-closure.py` without it (MeshWeaver.SocialMedia, measured on its first lane run:
        # AttributeError), and then the same rule is applied here.
        if hasattr(module, "module_project_dir"):
            return module.module_project_dir(pathlib.Path(root), name, required=required)
    listed = subprocess.run(["git", "ls-files", "-z", "--", "src/"], cwd=root, capture_output=True, text=True)
    candidates = sorted({str(pathlib.PurePosixPath(f).parent) for f in listed.stdout.split("\0")
                         if f.endswith(f"/{name}/{name}.csproj")})
    if len(candidates) > 1:
        raise SystemExit(f"✗ module '{name}' resolves to {len(candidates)} project directories: {', '.join(candidates)}")
    if not candidates and required:
        raise SystemExit(f"✗ module '{name}' has no project under src/")
    return candidates[0] if candidates else None


def _toplevel():
    r = subprocess.run(["git", "rev-parse", "--show-toplevel"], capture_output=True, text=True)
    return pathlib.Path(r.stdout.strip() or ".").resolve()


ROOT = _toplevel()
CARET = re.compile(r"^([A-Za-z0-9_.-]+)@([\^~>=]*)\s*(\d+)\.(\d+)(?:\.(\d+))?")
WRITER = "the `Derive dependency floors` lane (Systemorph/MeshWeaver .github/workflows/node-repo-derive-floors.yml)"
LOCAL = ("python3 <core>/.github/scripts/derive-requires-floors.py --root . --base origin/main --write "
         "(MW_UPSTREAM_TOKEN=$(gh auth token) for a dependency in another repository)")


def mm(version):
    m = re.match(r"^(\d+)\.(\d+)", version or "")
    return (int(m.group(1)), int(m.group(2))) if m else None


def full(version):
    """MAJOR.MINOR.PATCH (a missing patch reads 0) — the unit a floor and a release are judged in."""
    m = re.match(r"^(\d+)\.(\d+)(?:\.(\d+))?", version or "")
    return (int(m.group(1)), int(m.group(2)), int(m.group(3) or 0)) if m else None


def floor_of(req):
    m = CARET.match(req or "")
    return (int(m.group(3)), int(m.group(4)), int(m.group(5) or 0)) if m else None


def raised(req, major, minor):
    """`req` with its floor set to MAJOR.MINOR.0, its operator kept (`Crm@^4.2.0` -> `Crm@^4.3.0`)."""
    m = CARET.match(req)
    return f"{m.group(1)}@{m.group(2)}{major}.{minor}.0"


def raised_to(req, dependency, version):
    """`req` with its floor set to the exact MAJOR.MINOR.PATCH `version`, its operator kept; a bare
    entry (`Process`) gains a caret floor (`Process@^4.5.0`)."""
    m = CARET.match(req)
    op = m.group(2) if m else "^"
    return f"{m.group(1) if m else dependency}@{op or '^'}{version[0]}.{version[1]}.{version[2]}"


def bumped_minor(version):
    """`4.2` -> `4.3`; `4.2.7` -> `4.3.0` (the written form keeps its arity)."""
    parts = version.split(".")
    parts[1] = str(int(parts[1]) + 1)
    if len(parts) > 2:
        parts[2:] = ["0"] * (len(parts) - 2)
    return ".".join(parts)


@dataclass
class Edit:
    """One derived write. kind `requires`: in `package`'s requires, the entry for `dependency` moves
    `old` -> `new`. kind `version`: `package`'s content.version moves `old` -> `new`. kind `platform`:
    `package`'s content.minMeshVersion moves `old` -> `new` (rule 4)."""
    kind: str
    package: str
    old: str
    new: str
    dependency: str = ""

    def describe(self):
        if self.kind == "requires":
            return f"{self.package}/index.json requires {self.old} -> {self.new}"
        if self.kind == "platform":
            return f"{self.package}/index.json content.minMeshVersion {self.old} -> {self.new}"
        return f"{self.package}/index.json content.version {self.old} -> {self.new}"


@dataclass
class Finding:
    """A derived floor the tree does not carry yet (`edits` non-empty: the tool writes them), or a
    problem no write can fix (`edits` empty: RED, said why)."""
    message: str
    edits: list = field(default_factory=list)

    def __str__(self):
        return self.message

    def __contains__(self, text):
        return text in self.message


# A public declaration on an ADDED diff line: a type (`public sealed record X`) or a member
# (`public bool X { get; init; }`, `public static IObservable<T> X(`, `public const string X =`).
# Heuristic by design - it reads one line, so a declaration split over lines is not seen; a miss
# is a rule that stays silent, never a false red.
def _declaration(access):
    return (re.compile(
        rf"^\s*(?:\[[^\]]*\]\s*)*(?:{access})\s+(?:(?:static|sealed|abstract|partial|readonly|ref|unsafe|new|file)\s+)*"
        r"(?:class|record|struct|interface|enum|delegate\s+[\w<>\[\],.? ]+?)\s+(?:struct\s+|class\s+)?([A-Z]\w*)"),
        re.compile(
        rf"^\s*(?:\[[^\]]*\]\s*)*(?:{access})\s+(?:(?:static|virtual|override|abstract|sealed|readonly|required|"
        r"partial|new|async|extern|unsafe|const|event|ref)\s+)*[\w<>\[\],.?()]+(?:<[^=;{]*?>)?\??\s+([A-Z]\w*)\s*(?:[({=;<]|$)"))


PUBLIC_TYPE, PUBLIC_MEMBER = _declaration("public")
ANY_TYPE, ANY_MEMBER = _declaration("public|internal|protected|private|protected internal|private protected")


def added_public_names(diff_text, declarations=None):
    """Names DECLARED public on `+` lines of a unified diff, minus those declared on `-` lines (a
    moved or re-formatted declaration is not new). Pure."""
    kinds = declarations or (PUBLIC_TYPE, PUBLIC_MEMBER)
    added, removed = set(), set()
    for line in diff_text.splitlines():
        if line.startswith(("+++", "---")) or not line[:1] in ("+", "-"):
            continue
        body = line[1:]
        m = next((k.match(body) for k in kinds if k.match(body)), None)
        if m:
            (added if line[0] == "+" else removed).add(m.group(1))
    return added - removed


def added_declared_names(diff_text):
    """Names a diff's `+` lines DECLARE at any access level - the dependent's OWN members, which
    share a name with the dependency's by coincidence (#5360: Gmail's own `SetRead` beside Outlook's)
    rather than use it. Pure."""
    return {m.group(1) for l in diff_text.splitlines() if l.startswith("+") and not l.startswith("+++")
            for k in (ANY_TYPE, ANY_MEMBER) for m in [k.match(l[1:])] if m}


def added_lines(diff_text):
    """The text of every `+` line of a unified diff (headers excluded). Pure."""
    return "\n".join(l[1:] for l in diff_text.splitlines() if l.startswith("+") and not l.startswith("+++"))


def code_only(text):
    """`text` with C# comments (`//`, `///`, `/* */`) and string / char literals removed, so a name
    that is only MENTIONED - in a doc comment, a log message - is not read as a use. A mention binds
    nothing at run time and cannot throw MissingMethodException. A line-oriented scan over diff
    lines: a block comment or raw string opened on a line the diff does not show is not seen, which
    can only keep a mention in (a possible red), never drop a real use. Pure."""
    out, i, n = [], 0, len(text)
    while i < n:
        c, two = text[i], text[i:i + 2]
        if two == "//":
            j = text.find("\n", i)
            i = n if j < 0 else j
        elif two == "/*":
            j = text.find("*/", i + 2)
            i = n if j < 0 else j + 2
            out.append(" ")
        elif text.startswith('"""', i) or (c in "$@" and text[i + 1:i + 4] == '"""') \
                or (two in ('$"', '@"') or text[i:i + 3] in ('$@"', '@$"')) or c == '"':
            k = i
            while text[k] in "$@":
                k += 1
            verbatim = "@" in text[i:k]
            q = len(text[k:]) - len(text[k:].lstrip('"'))
            if q >= 3:  # raw string literal: ends at the same run of quotes
                j = text.find('"' * q, k + q)
                i = n if j < 0 else j + q
            else:
                j = k + 1
                while j < n and text[j] != "\n":
                    if text[j] == "\\" and not verbatim:
                        j += 2
                        continue
                    if text[j] == '"':
                        if verbatim and text[j + 1:j + 2] == '"':
                            j += 2
                            continue
                        break
                    j += 1
                i = j + 1
            out.append('""')
        elif c == "'":
            j = i + 1
            while j < n and text[j] not in "'\n":
                j += 2 if text[j] == "\\" else 1
            i = j + 1
            out.append("' '")
        else:
            out.append(c)
            i += 1
    return "".join(out)




def unsatisfiable(pkgs):
    """A floor above the dependency's own declared version can never be met. RED; never written."""
    out = []
    for b, info in sorted(pkgs.items()):
        for req in info["requires"]:
            m = CARET.match(req)
            if not m or m.group(1) not in pkgs:
                continue
            a_full = full(pkgs[m.group(1)]["version"])
            if a_full and floor_of(req) > a_full:
                out.append(Finding(f"{b}: requires {req}, above {m.group(1)}'s own declared version "
                                   f"{pkgs[m.group(1)]['version']} - that can never be met (the tool raises "
                                   f"floors, it never lowers one: fix the line or {m.group(1)}'s version)"))
    return out


def evaluate(pkgs, moved):
    """RULE 1, pure. moved: {(B, A)} - B's code changed inside A's current-minor window (`windows`).
    Returns one Finding per stale floor, carrying the write that derives it."""
    out = []
    for b, info in sorted(pkgs.items()):
        for req in info["requires"]:
            m = CARET.match(req)
            if not m or m.group(1) not in pkgs or m.group(1) == b or (b, m.group(1)) not in moved:
                continue
            a = m.group(1)
            now = mm(pkgs[a]["version"])
            if not now or floor_of(req) >= (now[0], now[1], 0):
                continue
            new = raised(req, *now)
            out.append(Finding(
                f"{b}: its code changed while {a} {pkgs[a]['version']} was in the tree, and it still requires "
                f"{req}. Derived: {new} - a mesh holding an older {a} would otherwise adopt {b} and throw "
                f"MissingMethodException at first use.",
                [Edit("requires", b, req, new, a)]))
    return out


def evaluate_new_members(pkgs, base_versions, new_public, used_text, own_declared=None):
    """RULE 2, pure. new_public: A -> names A's changed sources declare public and its sources did not
    carry at the base; used_text: B -> the lines this change set ADDED to B's code; own_declared: B ->
    names B's added lines declare itself (a coincidental namesake, not a use). A dependent B that
    starts using a new member of A needs A's MAJOR.MINOR bumped and B's floor raised to it: both are
    written by the tool. Returns Findings."""
    out = []
    for b, info in sorted(pkgs.items()):
        text = code_only(used_text.get(b) or "")
        if not text:
            continue
        for req in info["requires"]:
            m = CARET.match(req)
            if not m or m.group(1) not in pkgs or m.group(1) == b:
                continue
            a = m.group(1)
            # A package NEW in this change has no released version, so no floor of B's can be
            # stale against it, and its whole surface is new by definition: not this rule's case.
            if base_versions is not None and a not in base_versions:
                continue
            own = (own_declared or {}).get(b, set())
            used = sorted(n for n in new_public.get(a, ())
                          if n not in own and re.search(rf"\b{re.escape(n)}\b", text))
            if not used:
                continue
            a_now, a_base = mm(pkgs[a]["version"]), mm((base_versions or {}).get(a))
            bumped = bool(a_now and a_base and a_now > a_base)
            # B's code change IS a release here: its patch is derived from its sources' hash
            # (gen-manifests.py), so no index.json bump of B is needed for B to ship.
            if bumped and floor_of(req) >= (a_now[0], a_now[1], 0):
                continue
            edits = []
            target = pkgs[a]["version"]
            if not bumped:
                target = bumped_minor(pkgs[a]["version"])
                edits.append(Edit("version", a, pkgs[a]["version"], target))
            new = raised(req, *mm(target))
            edits.append(Edit("requires", b, req, new, a))
            out.append(Finding(
                f"{b}: this change adds {', '.join(used)} to {a}'s public surface and {b}'s changed code uses it, while {b} "
                f"requires {req} ({a} {(base_versions or {}).get(a) or '?'} -> {pkgs[a]['version']}). Derived: "
                + ("" if bumped else f"{a} {pkgs[a]['version']} -> {target} and ") + f"{new} - a mesh holding an older "
                f"{a} would otherwise load {b} and throw MissingMethodException at first use (Plugins#5550).",
                edits))
    return out


def read_pkgs(read):
    pkgs = {}
    for name, text in read():
        try:
            c = json.loads(text)
        except json.JSONDecodeError:
            continue
        c = c.get("content", c)
        pkgs[name] = {"version": c.get("version"), "requires": c.get("requires") or [],
                      "module": c.get("module"), "minMeshVersion": c.get("minMeshVersion")}
    return pkgs


def git(root, *args):
    return subprocess.run(["git", *args], cwd=root, capture_output=True, text=True,
                          encoding="utf-8", errors="surrogateescape")


EMPTY_TREE = "4b825dc642cb6eb9a060e54bf8d69288fbee4904"


def comparison_point(root, base):
    """The commit a pull request's change is measured from (mesh-floors.py `comparison_point`).
    A `pull_request` run checks out GitHub's merge ref, whose first parent is main's tip, while
    `pull_request.base.sha` is the base the event RECORDED - possibly many main commits older.
    Measured from that, every package main changed since read as changed BY the pull request: after
    #6199 (Crm 4.3) and #6202 (TimeTracking) landed separately, every open pull request that merged
    main went red on TimeTracking's floor. When HEAD is a merge whose first parent contains `base`,
    that first parent IS the tree the merge was computed against; otherwise the merge base."""
    first = git(root, "rev-parse", "-q", "--verify", "HEAD^1").stdout.strip()
    second = git(root, "rev-parse", "-q", "--verify", "HEAD^2").stdout.strip()
    if first and second and git(root, "merge-base", "--is-ancestor", base, first).returncode == 0:
        return first
    return git(root, "merge-base", base, "HEAD").stdout.strip()


def is_ancestor(root, a, b):
    return git(root, "merge-base", "--is-ancestor", a, b).returncode == 0


def code_paths(root, name, info, cache):
    """git pathspecs for package `name`'s CODE: its `.cs` files, plus its module's project."""
    if name not in cache:
        rel = _module_project_dir(root, info["module"]) if info.get("module") else None
        cache[name] = [f":(glob){name}/**/*.cs"] + ([f"{rel}/"] if rel else [])
    return cache[name]


def version_at(root, rev, name):
    r = git(root, "show", f"{rev}:{name}/index.json")
    if r.returncode != 0:
        return None
    try:
        node = json.loads(r.stdout)
    except json.JSONDecodeError:
        return None
    c = node.get("content", node) if isinstance(node, dict) else {}
    return c.get("version") if isinstance(c, dict) else None


def arrival(root, name, now, limit=400):
    """(commit, start) - the first-parent commit of HEAD that brought `name`'s CURRENT MAJOR.MINOR
    `now`, and the commit its window starts at (that commit's first parent, or the empty tree).
    ("", "HEAD") when only the working tree carries it. None when no arrival is found within `limit`
    version-changing commits (nothing to bound a window with: no raise is derived)."""
    if mm(version_at(root, "HEAD", name)) != now:
        return "", "HEAD"
    log = git(root, "log", "--first-parent", "--diff-merges=first-parent", "--no-patch", "--format=%H", f"-n{limit}",
              "-G", '"version"[[:space:]]*:', "HEAD", "--", f"{name}/index.json")
    for c in log.stdout.split():
        parent = git(root, "rev-parse", "-q", "--verify", f"{c}^1").stdout.strip()
        if not parent or mm(version_at(root, parent, name)) != now:
            return c, parent or EMPTY_TREE
    return None


def windows(root, pkgs, point=None):
    """RULE 1's git half: {(B, A)} where B's code changed inside A's current-minor window. `point`
    (the pull request's comparison point) widens a window whose arrival is IN the pull request to
    the whole pull request. Raises SystemExit on a shallow history (a cut window is no window)."""
    if git(root, "rev-parse", "--is-shallow-repository").stdout.strip() == "true":
        raise SystemExit("✗ the checkout is shallow: a dependency's arrival cannot be found, so no floor can be "
                         "derived - fetch the full history (scripts/git-full-history.sh)")
    moved, arrivals, paths, diffs = set(), {}, {}, {}
    for b, info in sorted(pkgs.items()):
        for req in info["requires"]:
            m = CARET.match(req)
            if not m or m.group(1) not in pkgs or m.group(1) == b:
                continue
            a = m.group(1)
            now = mm(pkgs[a]["version"])
            if not now or floor_of(req) >= (now[0], now[1], 0):
                continue                          # already at the current minor: nothing to derive
            if a not in arrivals:
                arrivals[a] = arrival(root, a, now)
            found = arrivals[a]
            if found is None:
                continue
            commit, start = found
            if not commit:
                start = point or "HEAD"
            else:
                if point and not is_ancestor(root, commit, point):
                    start = point                 # the dependency moved IN this change: the whole change counts
            key = (b, start)
            if key not in diffs:
                diffs[key] = git(root, "diff", "--quiet", start, "--", *code_paths(root, b, info, paths)).returncode == 1
            if diffs[key]:
                moved.add((b, a))
    return moved


def code_changes(root, pkgs, point, changed):
    """For every package whose code this change set touches (its folder's `.cs` or its module's
    project): the NEW public names its diff declares, and the text its diff adds. A name the
    package's code already carried at the point (anywhere, as a word) is not new."""
    new_public, used_text, own_declared = {}, {}, {}
    for p, info in sorted(pkgs.items()):
        roots = [p + "/"]
        rel = _module_project_dir(root, info["module"]) if info.get("module") else None
        if rel:
            roots.append(rel + "/")
        files = sorted(c for c in changed if c.endswith(".cs") and any(c.startswith(r) for r in roots))
        if not files:
            continue
        diff = git(root, "diff", "-U0", point, "--", *files).stdout
        used_text[p] = added_lines(diff)
        own_declared[p] = added_declared_names(diff)
        names = added_public_names(diff)
        # One grep at the point for every candidate: a name the package already carried is not new.
        if names:
            args = ["grep", "-h", "-o", "-w"]
            for n in sorted(names):
                args += ["-e", n]
            seen = set(git(root, *args, point, "--", *[r.rstrip("/") for r in roots]).stdout.split())
            names -= seen
        if names:
            new_public[p] = names
    return new_public, used_text, own_declared


# ─────────────────────────── RULE 3: a dependency in another repository ───────────────────────────

FLEET_UPSTREAMS = ("Systemorph/MeshWeaver.Plugins", "Systemorph/MeshWeaver.Reinsurance",
                   "Systemorph/MeshWeaver.Education")
NODE_TYPE_REF = (re.compile(r'"nodeType"\s*:\s*"([^"]+)"'), re.compile(r"^\s*nodeType:\s*[\"']?([^\s\"']+)"),
                 re.compile(r"^\s*//\s*NodeType:\s*(\S+)"))
STRING_PATH = re.compile(r'"([A-Z][\w.-]*(?:/[A-Za-z][\w.-]*)+)"')
IDENTIFIER = re.compile(r"\b[A-Z]\w*\b")
TAG = re.compile(r"^refs/tags/(.+)/v(\d+)\.(\d+)\.(\d+)$")


def external_uses(root, pkgs, point, changed):
    """For every package whose files this change touches: (node-type paths its ADDED lines name, the
    C# identifiers its added code uses). Node types come from `nodeType` fields (json, md front
    matter, the `.cs` meshweaver header) and from `"A/X"` string literals in added C#; identifiers from
    the added C# with comments and strings removed (`code_only`). Pure except for the one diff."""
    out = {}
    for b, info in sorted(pkgs.items()):
        roots = [b + "/"]
        rel = _module_project_dir(root, info["module"]) if info.get("module") else None
        if rel:
            roots.append(rel + "/")
        files = sorted(c for c in changed if any(c.startswith(r) for r in roots)
                       and c.endswith((".cs", ".json", ".md")) and not c.endswith("manifest.lock"))
        if not files:
            continue
        refs, code = set(), []
        for f in files:
            diff = git(root, "diff", "-U0", point, "--", f).stdout
            lines = [l[1:] for l in diff.splitlines() if l.startswith("+") and not l.startswith("+++")]
            for line in lines:
                for rx in NODE_TYPE_REF:
                    refs.update(m.group(1) for m in rx.finditer(line))
            if f.endswith(".cs"):
                body = "\n".join(lines)
                refs.update(m.group(1) for m in STRING_PATH.finditer(body))
                code.append(code_only(body))
        out[b] = (refs, set(IDENTIFIER.findall("\n".join(code))))
    return out


def declared_in_tree(root):
    """Every name the tree's own C# declares, at any access level: a dependent's namesake of a
    dependency's member is its own, not a use (#5360's lesson, applied to the whole repository)."""
    names = set()
    listed = git(root, "ls-files", "-z", "--", "*.cs").stdout.split("\0")
    for f in (x for x in listed if x):
        try:
            text = (pathlib.Path(root) / f).read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        for line in text.splitlines():
            for k in (ANY_TYPE, ANY_MEMBER):
                m = k.match(line)
                if m:
                    names.add(m.group(1))
    return names


class Upstreams:
    """The published releases of packages that live in OTHER repositories: their `<Package>/vX.Y.Z`
    tags, read over git from partial clones (no blobs until a release's sources are needed, one commit
    deep per release). `repos` are clone URLs or `owner/name` (github.com, authenticated with env
    MW_UPSTREAM_TOKEN when set); `cache` is where the clones live."""

    def __init__(self, repos, cache):
        self.repos = [r for r in repos if r]
        self.cache = pathlib.Path(cache)
        self.cache.mkdir(parents=True, exist_ok=True)
        self._tags, self._fetched, self._names, self._where = {}, set(), {}, {}
        token = __import__("os").environ.get("MW_UPSTREAM_TOKEN", "")
        self._auth = []
        if token:
            import base64
            cred = base64.b64encode(f"x-access-token:{token}".encode()).decode()
            self._auth = ["-c", f"http.https://github.com/.extraheader=AUTHORIZATION: basic {cred}"]

    def _url(self, repo):
        return repo if ("://" in repo or repo.startswith("/")) else f"https://github.com/{repo}.git"

    def _dir(self, repo):
        return self.cache / re.sub(r"[^A-Za-z0-9_.-]", "_", repo)

    def _git(self, repo, *args):
        d = self._dir(repo)
        if not (d / "HEAD").exists():
            d.mkdir(parents=True, exist_ok=True)
            for a in (["init", "-q", "--bare"], ["remote", "add", "origin", self._url(repo)],
                      ["config", "remote.origin.promisor", "true"],
                      ["config", "remote.origin.partialclonefilter", "blob:none"]):
                subprocess.run(["git", *a], cwd=d, capture_output=True, text=True)
        return subprocess.run(["git", *self._auth, *args], cwd=d, capture_output=True, text=True,
                              encoding="utf-8", errors="surrogateescape")

    def tags(self, repo):
        """{package: [(version, ref)]} of `repo`, ascending - one ls-remote per repository."""
        if repo not in self._tags:
            r = self._git(repo, "ls-remote", "--tags", "--refs", "origin")
            if r.returncode != 0:
                raise SystemExit(f"✗ cannot list the release tags of {repo} (exit {r.returncode}): "
                                 f"{(r.stderr or '').strip()[-300:]} - is MW_UPSTREAM_TOKEN able to read it?")
            found = {}
            for line in r.stdout.splitlines():
                m = TAG.match(line.split("\t")[-1].strip())
                if m:
                    found.setdefault(m.group(1), []).append(
                        ((int(m.group(2)), int(m.group(3)), int(m.group(4))), line.split("\t")[-1].strip()))
            self._tags[repo] = {k: sorted(v) for k, v in found.items()}
        return self._tags[repo]

    def locate(self, package):
        """(repo, releases) of the first upstream that tags `package`, or None."""
        if package not in self._where:
            self._where[package] = next(((r, self.tags(r)[package]) for r in self.repos if package in self.tags(r)), None)
        return self._where[package]

    def _fetch(self, repo, ref):
        if (repo, ref) not in self._fetched:
            r = self._git(repo, "fetch", "-q", "--no-tags", "--depth=1", "--filter=blob:none", "origin", f"+{ref}:{ref}")
            if r.returncode != 0:
                raise SystemExit(f"✗ cannot fetch {ref} of {repo}: {(r.stderr or '').strip()[-300:]}")
            self._fetched.add((repo, ref))

    def has_node(self, repo, ref, path):
        """True when the release `ref` carries the node `path` (`Process/Book.json` / `.md`)."""
        self._fetch(repo, ref)
        r = self._git(repo, "ls-tree", "-z", "--name-only", ref, "--", f"{path}.json", f"{path}.md")
        return bool(r.stdout.strip("\0").strip())

    def public_names(self, repo, ref, package, module):
        """Names the release `ref` declares PUBLIC in `package`'s C# (its folder, and its module's
        project under src/ when it has one). Only those blobs are fetched, in one request."""
        key = (repo, ref, package)
        if key in self._names:
            return self._names[key]
        self._fetch(repo, ref)
        specs = [f":(glob){package}/**/*.cs"]
        if module:
            listed = self._git(repo, "ls-tree", "-r", "-z", "--name-only", "--full-tree", ref, "--", "src/").stdout.split("\0")
            dirs = sorted({str(pathlib.PurePosixPath(f).parent) for f in listed if f.endswith(f"/{module}/{module}.csproj")})
            if len(dirs) == 1:
                specs.append(f":(glob){dirs[0]}/**/*.cs")
        # 🚨 Never read the blobs one by one (`cat-file -e`/`--batch`): in a partial clone every read of
        # a missing blob IS a network fetch - measured: over two minutes for one package. A diff from
        # the empty tree prefetches every blob it needs in ONE request (diffcore's batch prefetch) and
        # prints their lines.
        r = self._git(repo, "diff-tree", "-r", "-p", "--no-renames", "--no-color", EMPTY_TREE, ref, "--", *specs)
        if r.returncode != 0:
            raise SystemExit(f"✗ cannot read {package}'s sources at {ref} of {repo}: {(r.stderr or '').strip()[-300:]}")
        names = set()
        for line in r.stdout.splitlines():
            if line.startswith("+") and not line.startswith("+++"):
                for k in (PUBLIC_TYPE, PUBLIC_MEMBER):
                    m = k.match(line[1:])
                    if m:
                        names.add(m.group(1))
        self._names[key] = names
        return names


def first_release(releases, carries):
    """The index of the first release in `releases` (ascending) for which `carries(i)` holds, by
    binary search (a release surface is not withdrawn inside a major); None when even the newest
    does not carry it."""
    if not releases or not carries(len(releases) - 1):
        return None
    lo, hi = 0, len(releases) - 1
    while lo < hi:
        mid = (lo + hi) // 2
        if carries(mid):
            hi = mid
        else:
            lo = mid + 1
    return lo


def derive_external(root, pkgs, uses, upstreams, notes):
    """RULE 3. `uses`: external_uses' answer. For every requires entry of a changed package that names
    a package NOT in this tree, the floor becomes the first published release of that package which
    carries every surface item the change adds. Returns Findings (each with its one write); what
    cannot be derived is appended to `notes`, never red."""
    out = []
    own = None
    for b, (refs, idents) in sorted(uses.items()):
        for req in pkgs[b]["requires"]:
            a = CARET.match(req).group(1) if CARET.match(req) else req.split("@")[0].strip()
            if not a or a in pkgs:
                continue
            types = sorted(r for r in refs if r.startswith(a + "/"))
            if not types and not idents:
                continue
            found = upstreams.locate(a)
            if found is None:
                if types:
                    notes.append(f"{b}: uses {', '.join(types)} of {a}, but no upstream ({', '.join(upstreams.repos)}) "
                                 f"tags a release of {a} - its floor is not derived")
                continue
            repo, releases = found
            cur = floor_of(req)
            major = cur[0] if cur else releases[-1][0][0]
            line = [(v, ref) for v, ref in releases if v[0] == major]
            if not line:
                notes.append(f"{b}: requires {req}, and {repo} has published no {a} {major}.x - nothing to derive from")
                continue
            newest = line[-1][0]
            if cur and cur > newest:
                notes.append(f"{b}: requires {req}, above the newest published {a} ({'.'.join(map(str, newest))} in "
                             f"{repo}) - the floor waits for that release and is left as written")
                continue
            # the window: from the release the floor names (or the major's first, for a bare entry)
            window = [x for x in line if not cur or x[0] >= cur] or line[-1:]
            module = None
            if idents:
                top = upstreams._git(repo, "show", f"{window[-1][1]}:{a}/index.json")
                if top.returncode != 0:
                    upstreams._fetch(repo, window[-1][1])
                    top = upstreams._git(repo, "show", f"{window[-1][1]}:{a}/index.json")
                try:
                    module = (json.loads(top.stdout).get("content") or {}).get("module")
                except (json.JSONDecodeError, AttributeError):
                    module = None
            items = []
            for t in types:
                items.append((t, lambda i, t=t: upstreams.has_node(repo, window[i][1], t)))
            if idents:
                surface = upstreams.public_names(repo, window[-1][1], a, module)
                if own is None:
                    own = declared_in_tree(root)
                for n in sorted(idents & surface - own):
                    items.append((n, lambda i, n=n: n in upstreams.public_names(repo, window[i][1], a, module)))
            need, why, pending = -1, [], []
            for name, carries in items:
                i = first_release(window, carries)
                if i is None:
                    pending.append(name)
                elif i > 0:               # the window's first release (the floor's own) carries it: owed nothing
                    if i > need:
                        need, why = i, [name]
                    elif i == need:
                        why.append(name)
            if pending:
                notes.append(f"{b}: uses {', '.join(pending)} of {a}, which no published {a} carries yet (newest "
                             f"{'.'.join(map(str, newest))} in {repo}) - derived once that release is tagged")
            if need < 0:
                continue
            version = window[need][0]
            if cur and cur >= version:
                continue
            new = raised_to(req, a, version)
            out.append(Finding(
                f"{b}: this change uses {', '.join(why)} of {a}, first published in {a} "
                f"{'.'.join(map(str, version))} ({repo} tag {window[need][1].removeprefix('refs/tags/')}), while {b} "
                f"requires {req}. Derived: {new} - a mesh holding an older {a} would load {b} without it.",
                [Edit("requires", b, req, new, a)]))
    return out


# ─────────────────────────── RULE 4: core surface -> the package's minMeshVersion ───────────────────────────

CORE_REPO = "Systemorph/MeshWeaver"
CORE_CD_WORKFLOW = "main-cd.yml"
#: GitHub lists at most 1000 runs of a filtered query (10 pages of 100); core also deletes old runs.
CORE_RUN_PAGES = 10
#: Core keeps a run's `promotion-record` 30 days (main-cd.yml `retention-days`); a day of margin.
RECORD_DAYS = 29
#: How long before a set a run can have started and still publish after it: the longest of the 500 runs of
#: 2026-12-19…22 took 1.06 h.
RUN_SPAN_HOURS = 6
#: `4.0.16287`: a SemVer-era platform set, MAJOR.MINOR.<core CD run> (resolve-platform.py compose_set_name).
PLATFORM_SET = re.compile(r"^(\d+)\.(\d+)\.(\d+)$")
#: The core line that seals each platform MAJOR (core .github/delivery-lines.json).
LINE_OF_MAJOR = {4: "main"}
CORE_SOURCES = (":(glob)src/**/*.cs",)


def platform_set(text):
    """(major, minor, ordinal) of a SemVer-era platform set, or None (a `-ci.` or `rc` floor, junk). Pure."""
    m = PLATFORM_SET.match((text or "").strip())
    return (int(m.group(1)), int(m.group(2)), int(m.group(3))) if m else None


def platform_resolver():
    """Core's `resolve-platform.py`, which owns the test of a sealed set: the file beside this one, or core's
    main when this script was fetched alone (MeshWeaver.Plugins' check-requires-floor-moves.py does that)."""
    name = "core_resolve_platform"
    if name not in sys.modules:
        import importlib.util
        path = pathlib.Path(__file__).resolve().with_name("resolve-platform.py")
        if not path.is_file():
            import tempfile
            import urllib.request
            url = f"https://raw.githubusercontent.com/{CORE_REPO}/main/.github/scripts/{path.name}"
            path = pathlib.Path(tempfile.mkdtemp(prefix="mw-resolver-")) / path.name
            try:
                with urllib.request.urlopen(url, timeout=30) as r:
                    path.write_bytes(r.read())
            except OSError as e:
                raise SystemExit(f"✗ cannot fetch {url}, the test of a sealed set: {e}")
        spec = importlib.util.spec_from_file_location(name, path)
        module = importlib.util.module_from_spec(spec)
        sys.modules[name] = module
        spec.loader.exec_module(module)
    return sys.modules[name]


def public_core_names(diff_text):
    """(names declared public, every capitalised identifier) on the `+` lines of a diff from the empty
    tree. An attribute class also declares its short name: `[NodeTypeValidator]` uses
    `NodeTypeValidatorAttribute`. Pure."""
    declared, words = set(), set()
    for line in diff_text.splitlines():
        if not line.startswith("+") or line.startswith("+++"):
            continue
        body = line[1:]
        words.update(IDENTIFIER.findall(body))
        for k in (PUBLIC_TYPE, PUBLIC_MEMBER):
            m = k.match(body)
            if m:
                declared.add(m.group(1))
                if m.group(1).endswith("Attribute") and len(m.group(1)) > len("Attribute"):
                    declared.add(m.group(1)[:-len("Attribute")])
    return declared, words


class CoreSets:
    """Core's sealed platform sets on one line, oldest first, as (ordinal, core commit), and what each
    declares public in `src/`. The candidates are core CD's `main-cd.yml` runs - run number = set
    ordinal - read over REST (`runs`, or injected for a test).

    🚨 A RUN'S HEAD SHA IS NOT THE COMMIT ITS SET WAS BUILT FROM. It is the line's tip when the run was
    created; the run's gate builds the newest commit CI vouched for, which can be older (46 of 160 sets
    measured on 2026-12-22), and many runs publish nothing at all. `source` reads the commit from the
    run's own `promotion-record`. The head is an upper bound of it, so it still opens the search.

    Sources come from a blob-less partial clone of core, one commit deep per set, every blob a set
    needs fetched in ONE request.

    🚨 THE HISTORY IS FINITE. GitHub lists at most 1000 runs of a query and core's old runs are
    deleted, so the oldest readable set is a few weeks old. A floor older than that is judged against
    the OLDEST READABLE set: a name absent there was absent at the floor too, so every write is still
    correct, but a name added between the floor and that set is not seen - said in a note.

    🚨 A RUN'S CONCLUSION IS NOT ITS SEAL (2026-12-24, sets 16748 and 16768). Both were sealed, then a later
    job of the run failed, and the resolver and the build servers took them. `sets` lists the runs that ended
    green, plus the newest sealed set; `sealed` asks resolve-platform.py about any other run, and only where
    the answer can decide a floor, because most runs that did not end green sealed nothing."""

    def __init__(self, line, cache, runs=None, url=None, token=None, sources=None, times=None, unlisted=None, jobs=None):
        self.line = line
        self.cache = pathlib.Path(cache)
        self.url = url or f"https://github.com/{CORE_REPO}.git"
        self._token = token if token is not None else __import__("os").environ.get("GH_TOKEN", "")
        self._runs = runs
        self._scan = {}
        # ordinal -> the commit its set was built from (None: the run promoted no set). Injected `runs`
        # without `sources` are sets built from the commit they name.
        self._sources = dict(sources if sources is not None else runs or ())
        self._times = dict(times or {})   # ordinal -> (created, finished)
        self._ids = {}                    # ordinal -> workflow run id
        self._listed = {}                 # ordinal -> the run as listed
        self._jobs = jobs if jobs is not None or runs is None else {}   # ordinal -> job records, for a test
        self._sealed = {}
        self._unlisted = unlisted if runs is not None or unlisted is not None else None   # see `_walk`

    def sets(self):
        if self._runs is None:
            self._runs = self._read_runs()
        return self._runs

    def _get(self, path, raw=False):
        """One REST read of core. The token never follows a redirect: an artifact answers with a signed
        storage URL that refuses a second credential."""
        import urllib.request

        class Unsigned(urllib.request.HTTPRedirectHandler):
            def redirect_request(self, *args):
                new = super().redirect_request(*args)
                if new is not None:
                    new.remove_header("Authorization")
                return new

        req = urllib.request.Request(f"https://api.github.com/repos/{CORE_REPO}/{path}",
                                     headers={"Accept": "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28",
                                              **({"Authorization": f"Bearer {self._token}"} if self._token else {})})
        with urllib.request.build_opener(Unsigned).open(req, timeout=30) as r:
            return r.read() if raw else json.load(r)

    def _keep(self, run):
        """Remember a listed run's id and times; its (ordinal, head), or None when it is not on the line."""
        n = run.get("run_number")
        if run.get("head_branch") != self.line or not isinstance(n, int) or not run.get("head_sha"):
            return None
        self._ids[n] = run.get("id")
        self._listed[n] = run
        self._times[n] = (run.get("created_at") or "", run.get("updated_at") or "")
        return n, run["head_sha"]

    def _list(self, query, pages):
        """The runs of one filtered listing, as (run, kept) pairs."""
        for page in range(1, pages + 1):
            path = f"actions/workflows/{CORE_CD_WORKFLOW}/runs?branch={self.line}&{query}&per_page=100&page={page}"
            try:
                batch = self._get(path).get("workflow_runs") or []
            except Exception as e:  # noqa: BLE001 - any failure is a refusal, never "no sets"
                raise SystemExit(f"✗ cannot list core's sealed sets ({path}): {e}")
            for run in batch:
                kept = self._keep(run)
                if kept:
                    yield run, kept
            if len(batch) < 100:
                return

    def _read_runs(self):
        import datetime
        # A promotion record is kept for a limited time. A run past it says nothing about its set, so it is
        # not listed: a floor that old is judged against the oldest readable set, and SAID.
        oldest = (datetime.datetime.now(datetime.timezone.utc)
                  - datetime.timedelta(days=RECORD_DAYS)).strftime("%Y-%m-%dT%H:%M:%SZ")
        found = dict(kept for run, kept in self._list("status=success", CORE_RUN_PAGES)
                     if run.get("conclusion") == "success" and self._times[kept[0]][0] > oldest)
        # The newest sealed set, when its run did not end green: names only it declares are judged against it.
        green = max(found, default=0)
        later = self._unsuccessful(self._times[green][0] if green else oldest, "")
        newest = next((n for n in sorted(later, reverse=True) if n > green and self.sealed(n)), None)
        if newest:
            found[newest] = self._listed[newest]["head_sha"]
        if not found:
            raise SystemExit(f"✗ core line {self.line} lists no sealed {CORE_CD_WORKFLOW} run whose record is "
                             "still kept - refusing to judge floors against nothing")
        return sorted(found.items())

    def sealed(self, ordinal):
        """Whether the finished run `ordinal` sealed its set: promote, verify and the platform bake succeeded.
        The test is resolve-platform.py's own, never a copy: a floor names a set the resolver takes."""
        if ordinal not in self._sealed:
            resolver = platform_resolver()
            try:
                # Only an injected job list goes without a listed run; a real one without it is a KeyError, refused.
                run = self._listed[ordinal] if self._jobs is None else {"status": "completed"}
                jobs = (self._jobs.get(ordinal, []) if self._jobs is not None else resolver.seal_jobs(
                    lambda path: self._get(path.removeprefix(f"/repos/{CORE_REPO}/")), run, log=lambda line: None))
                self._sealed[ordinal] = resolver.verdict(jobs, run).sealed
            except Exception as e:  # noqa: BLE001 - any failure is a refusal, never "not sealed"
                raise SystemExit(f"✗ cannot read whether core CD #{ordinal} sealed its set: {e!r}")
        return self._sealed[ordinal]

    def sealed_before(self, ordinal, at):
        """Whether `ordinal`, a number below set `at` that is no listed set, is a sealed set all the same."""
        times = [self._times.get(self.sets()[i][0], ("", ""))[0] for i in (at - 1, at)] if at else None
        return bool(times) and ordinal in self._unsuccessful(*times, RUN_SPAN_HOURS) and self.sealed(ordinal)

    def _unsuccessful(self, since, until, lead=0):
        """The ordinals of the runs created between two instants (`since` less `lead` hours) that finished
        WITHOUT success. One of them can have promoted its set and failed, been cancelled or timed out
        afterwards: that set is served like any other, so it moves a floor, and becomes one when it is `sealed`."""
        if self._unlisted is not None:
            return {n for n, _ in self._unlisted}
        import datetime
        form = "%Y-%m-%dT%H:%M:%SZ"
        since = (datetime.datetime.strptime(since, form) - datetime.timedelta(hours=lead)).strftime(form)
        until = until or datetime.datetime.now(datetime.timezone.utc).strftime(form)
        return {n for run, (n, _) in self._list(f"created={since}..{until}", CORE_RUN_PAGES)
                if run.get("status") == "completed" and run.get("conclusion") != "success"}

    def _walk(self, start):
        """The ordinals above the set before `start`, lowest first: every listed set, and every run of
        `_unsuccessful`, listed day by day as the walk advances, so the listing covers exactly the range walked.
        A set of a run that did not end green can lie between the last listed set without a name and the first
        with it, so the walk opens there."""
        import datetime
        sets = [n for n, _ in self.sets()[start:]]
        below = self.sets()[start - 1][0] if start else sets[0]
        if self._unlisted is not None:
            yield from sorted({*sets, *(n for n in self._unsuccessful("", "") if n > below)})
            return
        form = "%Y-%m-%dT%H:%M:%SZ"
        day = datetime.datetime.strptime(self._times[below][0], form)
        now, seen = datetime.datetime.now(datetime.timezone.utc).strftime(form), set()
        while (since := day.strftime(form)) <= now:
            day += datetime.timedelta(days=1)
            until = day.strftime(form)
            found = {n for n in sets if since <= self._times[n][0] <= until}
            found |= {n for n in self._unsuccessful(since, until) if n > below}
            yield from sorted(found - seen)
            seen |= found

    def source(self, ordinal):
        """The core commit set `ordinal` was built from, or None when its run promoted no set. Read once
        per run, and only for the few runs a floor is decided between."""
        if ordinal not in self._sources:
            import io
            import zipfile
            try:
                listed = self._get(f"actions/runs/{self._ids[ordinal]}/artifacts?name=promotion-record").get("artifacts") or []
                record = next((a for a in listed if a.get("name") == "promotion-record"), None)
                sha = None
                if record is not None:
                    if record.get("expired"):
                        raise ValueError("the record has expired, which is not a run that promoted nothing")
                    with zipfile.ZipFile(io.BytesIO(self._get(f"actions/artifacts/{record['id']}/zip", raw=True))) as z:
                        sha = json.loads(z.read("promotion-record.json"))["core_sha"]
                    if not re.fullmatch(r"[0-9a-f]{40}", str(sha)):
                        raise ValueError(f"its core_sha is {sha!r}")
            except Exception as e:  # noqa: BLE001 - any failure is a refusal, never "no set"
                raise SystemExit(f"✗ cannot read what core CD #{ordinal} was built from (its promotion-record): {e}")
            self._sources[ordinal] = sha
        return self._sources[ordinal]

    def declared_from(self, name, start):
        """The lowest sealed set, `start` being the first listed one that can declare `name`, from which EVERY
        set declares it, or None while the newest set lacks it.

        Core's gate refuses a commit older than the newest PUBLISHED set (cd-superseded.py), newest by
        publication TIME, not by number. So the walk ends at the first run created after a carrying set that
        was itself created after every lacking run had finished: from then on the newest published set
        carries the name. Runs up to the set before `start` count as lacking without being read, whatever they
        concluded. A run that did not end green is asked for its seal only when it would be the floor.
        The newest set is read as well, whatever its run concluded, because that gate falls open on an
        unreadable answer. A run still in flight is not seen: it has published nothing a floor can admit yet."""
        sets = self.sets()
        time_of = lambda n: self._times.get(n, ("", ""))
        below = sets[start - 1][0] if start else sets[0][0] - 1
        opened = time_of(sets[max(start - 1, 0)][0])[0]
        before = {n for n, _ in sets[:start]} | {n for n in self._unsuccessful(opened, opened, RUN_SPAN_HOURS) if n <= below}
        lacked_until = max((time_of(n)[1] for n in before), default="")
        listed = {n for n, _ in sets}
        placed, closes = None, ""
        for n in self._walk(start):
            created, finished = time_of(n)
            if closes and created > closes:
                break
            sha = self.source(n)
            if sha is None:
                continue
            if name not in self.scan(sha)[0]:
                placed, closes, lacked_until = None, "", max(lacked_until, finished)
                continue
            if placed is None and (n in listed or self.sealed(n)):
                placed = n
            if placed is not None and not closes and created > lacked_until:
                closes = finished
        if placed is None:
            return None
        last = sets[-1][0]
        served = {n for n in listed if n >= placed} | {placed} | {n for n in self._unsuccessful(time_of(last)[0], "") if n > last}
        newest = next(sha for sha in map(self.source, sorted(served, reverse=True)) if sha)
        return placed if name in self.scan(newest)[0] else None

    def _git(self, *args):
        d = self.cache / "core"
        if not (d / "HEAD").exists():
            d.mkdir(parents=True, exist_ok=True)
            for a in (["init", "-q", "--bare"], ["remote", "add", "origin", self.url],
                      ["config", "remote.origin.promisor", "true"],
                      ["config", "remote.origin.partialclonefilter", "blob:none"]):
                subprocess.run(["git", *a], cwd=d, capture_output=True, text=True)
        return subprocess.run(["git", "-c", "gc.auto=0", "-c", "maintenance.auto=false", *args], cwd=d,
                              capture_output=True, text=True, encoding="utf-8", errors="surrogateescape")

    def scan(self, sha):
        """(declared public, every identifier) of core's `src/` C# at `sha`. Cached per commit."""
        if sha not in self._scan:
            r = self._git("fetch", "-q", "--no-tags", "--depth=1", "--filter=blob:none", "origin", sha)
            if r.returncode != 0:
                raise SystemExit(f"✗ cannot fetch core commit {sha[:12]}: {(r.stderr or '').strip()[-300:]}")
            # A diff from the empty tree prefetches every blob in ONE request (see Upstreams.public_names).
            r = self._git("diff-tree", "-r", "-p", "--no-renames", "--no-color", EMPTY_TREE, sha, "--", *CORE_SOURCES)
            if r.returncode != 0 or not r.stdout:
                raise SystemExit(f"✗ cannot read core's sources at {sha[:12]}: {(r.stderr or '').strip()[-300:]}")
            self._scan[sha] = public_core_names(r.stdout)
        return self._scan[sha]


def derive_core_surface(root, pkgs, uses, core, notes, own=None):
    """RULE 4. For every package whose change adds C#: the names it uses that core declares public at
    the newest set and that appear NOWHERE in core's sources at the set its `minMeshVersion` names
    (absent as a word, so a name core merely re-declared is never blamed). Each is placed on the
    lowest set from which every one declares it (binary search over the runs' heads, which only bound
    what they built, then `declared_from` over the sets around the hit), and the floor rises to the latest of them. Returns Findings; what cannot be judged is a
    note, never red."""
    out = []
    for b, (_refs, idents) in sorted(uses.items()):
        if not idents:
            continue
        raw = pkgs[b].get("minMeshVersion")
        floor = platform_set(raw)
        if floor is None:
            if raw:
                notes.append(f"{b}: minMeshVersion {raw!r} is not a platform set (MAJOR.MINOR.<run>) - its core "
                             "surface is not judged")
            continue
        if LINE_OF_MAJOR.get(floor[0]) != core.line:
            notes.append(f"{b}: minMeshVersion {raw} is on platform {floor[0]}.x, not on core line {core.line} - "
                         "its core surface is not judged")
            continue
        sets = core.sets()
        if own is None:
            own = declared_in_tree(root)
            own |= {n[:-len("Attribute")] for n in own if n.endswith("Attribute") and len(n) > len("Attribute")}
        newest_declared, _ = core.scan(sets[-1][1])
        candidates = sorted(idents & newest_declared - own)
        if not candidates:
            continue
        if floor[2] > sets[-1][0]:
            notes.append(f"{b}: minMeshVersion {raw} is above the newest sealed set {floor[0]}.{floor[1]}.{sets[-1][0]} "
                         "- left as written")
            continue
        at = next(i for i, (n, _sha) in enumerate(sets) if n >= floor[2])
        base = sets[at][0]
        if base != floor[2] and core.sealed_before(floor[2], at):
            base = floor[2]
        if base != floor[2]:
            notes.append(f"{b}: minMeshVersion {raw} is not a core set this lane can read (" + (
                "older than the oldest, " if at == 0 else "") + f"judged against the next one, "
                f"{floor[0]}.{floor[1]}.{sets[at][0]}); core surface added between the two is not judged")
        _, floor_words = core.scan(core.source(base) or sets[at][1])
        window = sets[at:]
        need, why, unsettled = base, [], []
        for name in candidates:
            if name in floor_words:
                continue
            i = first_release(window, lambda k, name=name: name in core.scan(window[k][1])[0])
            if i is None:
                continue
            i = core.declared_from(name, at + i)
            if i is None:
                unsettled.append(name)
            elif i > need:
                need, why = i, [name]
            elif i == need > base:
                why.append(name)
        if unsettled:
            notes.append(f"{b}: uses {', '.join(unsettled)} of core, which the newest sealed set does not carry yet - "
                         "derived once every later set does")
        if not why:
            continue
        new = f"{floor[0]}.{floor[1]}.{need}"
        out.append(Finding(
            f"{b}: this change uses {', '.join(why)} of core, declared in every sealed set from {new} on (core "
            f"{core.source(need)[:10]}), while {b} declares minMeshVersion {raw}. Derived: minMeshVersion {new} - "
            f"a mesh on an older platform would sync {b} and fail to compile it.",
            [Edit("platform", b, raw, new)]))
    return out


def derive(root, pkgs, base=None, upstreams=None, notes=None, core=None):
    """Every derived floor the tree does not carry: rule 2 (against `base`) first, then rule 1 over
    the versions rule 2 bumps, so one write converges. Returns (findings, red) - `red` are problems
    no write can fix. Pure on `pkgs` (a copy is bumped)."""
    red = unsatisfiable(pkgs)
    point = None
    findings = []
    work = {k: dict(v) for k, v in pkgs.items()}
    changed_here = set()
    if base:
        point = comparison_point(root, base)
        if not point:
            return [], red + [Finding(f"cannot find the comparison point with {base[:12]} - refusing to derive "
                                      "floors from a change it cannot see")]
        names = [p for p in git(root, "diff", "-z", "--name-only", point).stdout.split("\0") if p]
        names += [p for p in git(root, "ls-files", "-z", "--others", "--exclude-standard").stdout.split("\0") if p]
        base_versions = {n: version_at(root, point, n) for n in work}
        base_versions = {k: v for k, v in base_versions.items() if v is not None}
        new_public, used_text, own_declared = code_changes(root, work, point, set(names))
        findings += evaluate_new_members(work, base_versions, new_public, used_text, own_declared)
        changed_here = set(used_text)
        for f in findings:
            for e in f.edits:
                if e.kind == "version":
                    work[e.package]["version"] = e.new
    moved = windows(root, work, point)
    bumped_here = {e.package for f in findings for e in f.edits if e.kind == "version"}
    moved |= {(b, a) for a in bumped_here for b in changed_here}
    seen = {(e.package, e.dependency) for f in findings for e in f.edits if e.kind == "requires"}
    findings += [f for f in evaluate(work, moved)
                 if (f.edits[0].package, f.edits[0].dependency) not in seen]
    uses = None
    if base and upstreams is not None:
        uses = external_uses(root, work, point, set(names))
        findings += derive_external(root, work, uses, upstreams, notes if notes is not None else [])
    if base and core is not None:
        uses = uses if uses is not None else external_uses(root, work, point, set(names))
        findings += derive_core_surface(root, work, uses, core, notes if notes is not None else [])
    return findings, red


def write_edits(root, edits):
    """Apply derived edits to `root`'s index.json files, touching only the values they name (the rest
    of each file stays bytewise). An edit the tree already satisfies is skipped - a floor is only
    ever RAISED, a version only ever bumped. Returns the edits written."""
    written = []
    for e in edits:
        path = pathlib.Path(root) / e.package / "index.json"
        if not path.is_file():
            raise SystemExit(f"✗ {path}: no such package to write {e.describe()} into")
        text = path.read_text(encoding="utf-8")
        content = json.loads(text).get("content") or {}
        if e.kind == "platform":
            cur = content.get("minMeshVersion")
            have, want = platform_set(cur), platform_set(e.new)
            if want is None:
                raise SystemExit(f"✗ {path}: {e.describe()} names no platform set")
            if have is not None and have[:2] == want[:2] and have[2] >= want[2]:
                continue
            new, n = re.subn(r'("minMeshVersion"\s*:\s*)"' + re.escape(cur or "") + '"',
                             lambda m: f'{m.group(1)}"{e.new}"', text)
            check = lambda c: c.get("minMeshVersion") == e.new
            what = Edit("platform", e.package, cur, e.new)
        elif e.kind == "version":
            cur = content.get("version")
            if mm(cur) and mm(cur) >= mm(e.new):
                continue
            new, n = re.subn(r'("version"\s*:\s*)"' + re.escape(cur or "") + '"',
                             lambda m: f'{m.group(1)}"{e.new}"', text)
            check = lambda c: c.get("version") == e.new
            what = Edit("version", e.package, cur, e.new)
        else:
            reqs = content.get("requires") or []
            entry = next((r for r in reqs if CARET.match(r) and CARET.match(r).group(1) == e.dependency), None) \
                or next((r for r in reqs if r == e.dependency), None)
            if entry is None or (floor_of(entry) or (-1,)) >= floor_of(e.new):
                continue
            target = raised_to(entry, e.dependency, floor_of(e.new))
            new, n = re.subn(re.escape(json.dumps(entry)), lambda m: json.dumps(target), text)
            check = lambda c, t=target, old=entry: t in (c.get("requires") or []) and old not in (c.get("requires") or [])
            what = Edit("requires", e.package, entry, target, e.dependency)
        if n != 1:
            raise SystemExit(f"✗ {path}: cannot locate exactly one place to write {e.describe()} (found {n})")
        if not check(json.loads(new).get("content") or {}):
            raise SystemExit(f"✗ {path}: writing {e.describe()} did not produce the expected value")
        path.write_text(new, encoding="utf-8")
        written.append(what)
    return written


#: The App's lock settlement pull request (gen-manifests.py `SETTLEMENT_PR_BRANCH` / `SETTLEMENT_PR_AUTHOR`;
#: `ci/settle-manifest-locks-<line>` for another delivery line).
SETTLEMENT_BRANCH = "ci/settle-manifest-locks"
SETTLEMENT_AUTHOR = "meshweaver-cloud[bot]"


def settlement_reason(event) -> str | None:
    """Why this pull_request event is the App's lock settlement, on which the lane derives and writes
    NOTHING, or None for any other pull request.

    The settle pull request may carry only locks and floor stamps (gen-manifests.py
    `check_generated_lock_settlement` refuses every other path). Rule 1 derives a stale floor that
    reached main on EVERY pull request, the settle PR included, and writing it there turned the settle
    red ("found Mail/index.json"), which held every unsettled package out of publication
    (MeshWeaver.Plugins#7622, 2026-12-18). The next ordinary pull request derives the same line.
    All three facts are load-bearing: the reserved branch, the App as author, and the same repository.
    A person's pull request on that branch name is derived as usual."""
    pr = event.get("pull_request") if isinstance(event, dict) else None
    if not isinstance(pr, dict):
        return None
    head = pr.get("head") if isinstance(pr.get("head"), dict) else {}
    ref = str(head.get("ref") or "")
    author = (pr.get("user") or {}).get("login") if isinstance(pr.get("user"), dict) else None
    head_repo = str(((head.get("repo") or {}) if isinstance(head.get("repo"), dict) else {}).get("full_name") or "")
    repo = str(((event.get("repository") or {}) if isinstance(event.get("repository"), dict) else {}).get("full_name") or "")
    on_settle_branch = ref == SETTLEMENT_BRANCH or ref.startswith(SETTLEMENT_BRANCH + "-")
    if on_settle_branch and author == SETTLEMENT_AUTHOR and repo and head_repo.casefold() == repo.casefold():
        return (f"{ref} is the App's lock settlement: it may carry only locks and floor stamps, so no floor is "
                "derived or written here (the next ordinary pull request derives any floor main owes)")
    return None


def main(argv):
    def opt(name):
        return argv[argv.index(name) + 1] if name in argv else None

    if "--settlement-event" in argv:
        # Prints `skip=true|false` (a GITHUB_OUTPUT line) and the reason; an unreadable event is NOT a
        # settlement, so the lane derives as before rather than going quiet.
        try:
            event = json.loads(pathlib.Path(opt("--settlement-event")).read_text(encoding="utf-8"))
        except (OSError, ValueError, TypeError) as e:
            print(f"::warning::the event payload could not be read ({e}) — treated as an ordinary pull request", file=sys.stderr)
            event = None
        why = settlement_reason(event)
        if why:
            print(f"::notice title=Lock settlement — no floor derived::{why}", file=sys.stderr)
        print(f"skip={'true' if why else 'false'}")
        return 0
    root = pathlib.Path(opt("--root") or ROOT).resolve()
    if "--apply" in argv:
        edits = [Edit(**e) for e in json.loads(pathlib.Path(opt("--apply")).read_text(encoding="utf-8"))]
        written = write_edits(root, edits)
        for e in written:
            print(f"wrote {e.describe()}")
        print(f"✓ {len(written)} of {len(edits)} derived edit(s) written ({len(edits) - len(written)} already held)")
        return 0
    base = opt("--base")

    def head():
        for ix in sorted(root.glob("*/index.json")):
            yield ix.parent.name, ix.read_text(encoding="utf-8")

    pkgs = read_pkgs(head)
    if not pkgs:
        print("::error::no packages found - this check would pass having checked nothing", file=sys.stderr)
        return 1
    upstreams, notes = None, []
    if opt("--upstream"):
        repos = FLEET_UPSTREAMS if opt("--upstream") == "fleet" else tuple(opt("--upstream").split(","))
        import tempfile
        upstreams = Upstreams(repos, opt("--upstream-cache") or pathlib.Path(tempfile.gettempdir()) / "mw-upstream-releases")
    core = None
    if opt("--core-surface"):
        import tempfile
        core = CoreSets(opt("--core-surface"), opt("--core-cache") or pathlib.Path(tempfile.gettempdir()) / "mw-core-sets")
    findings, red = derive(root, pkgs, base, upstreams, notes, core)
    for n in notes:
        print(f"::notice title=Floor not derived (yet)::{n}")
    edits = [e for f in findings for e in f.edits]
    if opt("--plan"):
        pathlib.Path(opt("--plan")).write_text(json.dumps([e.__dict__ for e in edits], indent=2) + "\n", encoding="utf-8")
        # Beside the plan: how many problems NO write can fix, so a lane that writes the plan can still
        # go red on a run that has both (the exit code alone cannot tell "edits owed" from "refused").
        pathlib.Path(opt("--plan") + ".red").write_text(f"{len(red)}\n", encoding="utf-8")
    if "--write" in argv:
        for e in write_edits(root, edits):
            print(f"wrote {e.describe()}")
        findings = []
    if findings or red:
        print("::error::a floor (requires or minMeshVersion) is below the one derived from what the change uses", file=sys.stderr)
        for f in findings + red:
            print("  " + f.message, file=sys.stderr)
        if findings:
            print(f"  Nothing to type: {WRITER} writes the derived lines onto a pull request's branch and its run "
                  f"says why if it cannot; locally: {LOCAL}. Doc: Hosting/PackageFloors.md -> \"Requires floors "
                  "are derived\".", file=sys.stderr)
        return 1
    print(f"✓ {len(pkgs)} package(s); every requires floor is satisfiable and at least the floor derived from "
          "its dependencies' versions" + ("" if base else " (no --base: rules 2 and 3 not evaluated).")
          + ("" if upstreams is None or not base else f" Rule 3 read the releases of {', '.join(upstreams.repos)}.")
          + ("" if core is None or not base else (f" Rule 4 read core line {core.line}'s sealed sets "
             f"{core._runs[0][0]}..{core._runs[-1][0]}." if core._runs else " Rule 4 found no core surface to judge.")))
    return 0


def self_test():
    # ── the lock settlement owes no floor (MeshWeaver.Plugins#7622): the App's settle PR is skipped, nothing else ──
    def ev(ref="ci/settle-manifest-locks", author="meshweaver-cloud[bot]", head_repo="Systemorph/MeshWeaver.Plugins",
           repo="Systemorph/MeshWeaver.Plugins"):
        return {"repository": {"full_name": repo},
                "pull_request": {"user": {"login": author}, "head": {"ref": ref, "repo": {"full_name": head_repo}}}}
    assert settlement_reason(ev()), "the default line's settle PR is skipped"
    assert settlement_reason(ev(ref="ci/settle-manifest-locks-main3")), "another line's settle PR is skipped"
    assert not settlement_reason(ev(author="someone")), "a person's PR on the reserved branch is derived"
    assert not settlement_reason(ev(ref="fix/settle-manifest-locks")), "an ordinary branch is derived"
    assert not settlement_reason(ev(ref="ci/settle-manifest-locksmith")), "a prefix without the dash is not the settle branch"
    assert not settlement_reason(ev(head_repo="fork/MeshWeaver.Plugins")), "a fork's branch is never the settlement"
    assert not settlement_reason(ev(repo="")), "an event without its repository is no settlement"
    assert not settlement_reason(None) and not settlement_reason({}) and not settlement_reason({"pull_request": "x"}), \
        "an unreadable event is an ordinary pull request"
    # ── RULE 1, pure: a stale floor inside the window is DERIVED (the write is carried), never typed ──
    pk = {"AI": {"version": "1.21", "requires": [], "module": "MeshWeaver.AI"},
          "Hosting": {"version": "1.56", "requires": ["AI@^1.20.0"], "module": None}}
    got = evaluate(pk, {("Hosting", "AI")})
    assert got and got[0].edits == [Edit("requires", "Hosting", "AI@^1.20.0", "AI@^1.21.0", "AI")], got
    assert not evaluate(pk, set()), "a dependent whose code did not change inside the window keeps its floor"
    pk["Hosting"]["requires"] = ["AI@^1.21.0"]
    assert not evaluate(pk, {("Hosting", "AI")}), "a floor already at the current minor is not touched"
    pk["Hosting"]["requires"] = ["AI@~1.19.3"]
    assert evaluate(pk, {("Hosting", "AI")})[0].edits[0].new == "AI@~1.21.0", "the range operator is kept"
    pk["Hosting"]["requires"] = ["AI@^1.22.0"]
    assert unsatisfiable(pk) and not unsatisfiable(pk)[0].edits, "a floor above the dependency is RED, never rewritten"
    pk["AI"]["version"] = "1.20.4"
    pk["Hosting"]["requires"] = ["AI@^1.20.5"]
    assert unsatisfiable(pk), "a PATCH floor above the dependency's own patch is unsatisfiable"
    pk["Hosting"]["requires"] = ["AI@^1.20.4"]
    assert not unsatisfiable(pk), "a floor equal to the dependency's own version is satisfiable"
    pk["Hosting"]["requires"] = ["Store@^9.0.0", "AI"]
    assert not unsatisfiable(pk) and not evaluate(pk, {("Hosting", "AI")}), "unknown / bare requirements are not judged"
    assert bumped_minor("4.2") == "4.3" and bumped_minor("1.20.4") == "1.21.0"
    # the module directory is resolved ONCE per package, never once per edge (review of #4314, round 7)
    global _module_project_dir
    real, calls = _module_project_dir, []
    _module_project_dir = lambda root, name, required=False: calls.append(name) or "src/MeshWeaver.Ui"
    try:
        cache = {}
        for _ in range(50):
            spec = code_paths(ROOT, "Ui", {"module": "MeshWeaver.Ui"}, cache)
        assert spec == [":(glob)Ui/**/*.cs", "src/MeshWeaver.Ui/"], spec
        assert calls == ["MeshWeaver.Ui"], f"the module dir is resolved once per package: {len(calls)} calls"
    finally:
        _module_project_dir = real
    git_cases()
    core_cases()
    import tempfile
    with tempfile.TemporaryDirectory() as d:
        (pathlib.Path(d) / "scripts").mkdir()
        (pathlib.Path(d) / "scripts" / "project-closure.py").write_text("def other():\n    return 1\n")
        subprocess.run(["git", "init", "-q"], cwd=d, check=True)
        assert _module_project_dir(d, "MeshWeaver.Social") is None, \
            "a project-closure.py without module_project_dir falls back to the built-in rule, never crashes"
    # THE SECOND RULE, modelled on Plugins#4815 / #5550: AI gains a public init setter, OpenAI sets it.
    ai_diff = ("+++ b/src/MeshWeaver.AI/BuiltInLanguageModelProvider.cs\n"
               "+    public bool ModelIdsScopedToSource { get; init; }\n"
               "+    /// <summary>True when ...</summary>\n"
               "+    public bool DeduplicatesWithinItself => IsRoute || ModelIdsScopedToSource;\n"
               "-    public string Moved { get; init; }\n"
               "+    public string Moved { get; init; }\n")
    names = added_public_names(ai_diff)
    assert names == {"ModelIdsScopedToSource", "DeduplicatesWithinItself"}, f"declared names: {names}"
    assert added_public_names("+    public sealed record ModelRelay(string Id);\n") == {"ModelRelay"}
    assert added_public_names("+    public static IObservable<Unit> Land(IMessageHub hub,\n") == {"Land"}
    assert not added_public_names("+        var x = new Foo { Public = true };\n"), "a use is not a declaration"
    used = {"OpenAI": added_lines("+++ b/src/MeshWeaver.AI.OpenAI/OpenAIExtensions.cs\n"
                                  "+            ModelIdsScopedToSource = true,\n")}
    pk3 = {"AI": {"version": "1.43", "requires": [], "module": "MeshWeaver.AI"},
           "OpenAI": {"version": "1.7", "requires": ["Store@^1.0.0", "AI@^1.23.0"], "module": "MeshWeaver.AI.OpenAI"}}
    new = {"AI": {"ModelIdsScopedToSource"}}
    # fails before the fix: #4815's exact shape - no version bump anywhere, the first rule is silent
    assert not evaluate(pk3, set()), "precondition: the first rule alone does not see #4815 (no minor moved)"
    assert evaluate_new_members(pk3, {"AI": "1.43", "OpenAI": "1.7"}, new, used), \
        "a new AI member used by OpenAI with AI unbumped must be refused"
    # AI bumped but OpenAI's index.json untouched: the first rule calls OpenAI unreleased and stays
    # silent, so this rule judges the floor itself
    pk3["AI"]["version"] = "1.44"
    assert evaluate_new_members(pk3, {"AI": "1.43"}, new, used), "a bumped dependency with a stale floor is refused"
    # the fix: AI bumped AND OpenAI's floor raised to it
    pk3["OpenAI"]["requires"] = ["Store@^1.0.0", "AI@^1.44.0"]
    assert not evaluate_new_members(pk3, {"AI": "1.43"}, new, used), "bump + raised floor passes"
    pk3["AI"]["version"] = "1.43"
    pk3["OpenAI"]["requires"] = ["Store@^1.0.0", "AI@^1.23.0"]
    # negative controls
    assert not evaluate_new_members(pk3, {"AI": "1.43"}, new, {"OpenAI": "            Other = true,"}), \
        "a dependent that does not use the new name passes"
    assert not evaluate_new_members(pk3, {"AI": "1.43"}, {}, used), "no new public name in AI passes"
    assert not evaluate_new_members(pk3, {"AI": "1.43"}, new, {"Store": "ModelIdsScopedToSource"}), \
        "a package that does not require AI is not judged"
    assert not evaluate_new_members(pk3, {"AI": "1.43"}, {"AI": {"Model"}}, used), \
        "a name is matched as a whole word, never as a prefix"
    # #5360's false positive: Gmail declares its OWN SetRead beside Outlook's new one - a namesake, not a use
    gmail = ("+    public IObservable<InboxItemOutcome> SetRead(IMessageHub hub, string path, string viewer, bool read)\n"
             "+        => SetRead(path, viewer, read, hub.JsonSerializerOptions);\n"
             "+    internal IObservable<InboxItemOutcome> SetRead(string path, string viewer, bool read, JsonSerializerOptions? o)\n")
    assert "SetRead" in added_declared_names(gmail), "an internal or public declaration is the package's own"
    pk4 = {"Mail": {"version": "1.28", "requires": [], "module": "MeshWeaver.Mail"},
           "Google": {"version": "1.5", "requires": ["Mail@^1.27.0"], "module": "MeshWeaver.Mail.Gmail"}}
    assert not evaluate_new_members(pk4, {"Mail": "1.28"}, {"Mail": {"SetRead"}}, {"Google": added_lines(gmail)},
                                    {"Google": added_declared_names(gmail)}), "a namesake declared by the dependent passes"
    assert evaluate_new_members(pk4, {"Mail": "1.28"}, {"Mail": {"SetRead"}}, {"Google": "mailbox.SetRead(x)"},
                                {"Google": set()}), "the same use without an own declaration is still refused"
    # review of #5578: a MENTION is not a use - comments and string literals are stripped
    for mention in ("            // ModelIdsScopedToSource is set by the declared catalogue",
                    "    /// <see cref=\"LanguageModelCatalogSource.ModelIdsScopedToSource\"/> scopes the ids",
                    "    /* ModelIdsScopedToSource */ var x = 1;",
                    "        logger.LogInformation(\"ModelIdsScopedToSource is {V}\", v);",
                    "        var s = @\"see \"\"ModelIdsScopedToSource\"\" here\";",
                    "        var r = \"\"\"ModelIdsScopedToSource\"\"\";",
                    "        var i = $\"{x} ModelIdsScopedToSource\";"):
        assert not evaluate_new_members(pk3, {"AI": "1.43", "OpenAI": "1.7"}, new, {"OpenAI": mention}), \
            f"a mention is not a use: {mention!r}"
    assert evaluate_new_members(pk3, {"AI": "1.43", "OpenAI": "1.7"}, new,
                                {"OpenAI": "            ModelIdsScopedToSource = true, // set here\n"
                                           "            Name = \"x\","}), \
        "a use beside a trailing comment and a string is still a use"
    assert evaluate_new_members(pk3, {"AI": "1.43", "OpenAI": "1.7"}, new,
                                {"OpenAI": "        var c = '\"'; src.ModelIdsScopedToSource = c == 'x';"}), \
        "a quote inside a char literal does not open a string"
    # review of #5578: a dependency NEW in this change has no base version - skipped, never crashed
    assert mm(None) is None
    assert not evaluate_new_members(pk3, {"OpenAI": "1.7"}, new, used), "a package new in this change is skipped"
    # review of #5578: a message never prints 'None' for a missing base version
    msg = evaluate_new_members(pk3, None, new, used)
    assert msg and "None" not in msg[0] and "AI ? -> 1.43" in msg[0], msg
    print("✓ self-test passed: the TimeTracking/Crm positive control derives and writes Crm@^4.3.0; a settled stale floor is derived once; the window stays shut for a dependent changed before the bump or untouched (an unrelated pull request), and for the 2026-11-30 storm as it really happened (a stale recorded base); bump-and-use in one pull request in either commit order; a bump that arrived on main through a merge; rule 2 bumps the minor and raises the floor in one write; plans apply onto another tree and never lower; rule 3 reads another repository's release tags - a node type and a C# name each raise the floor to the first release carrying them, an old surface, a mention or a namesake raise nothing, an unpublished surface or a floor ahead of the releases is said and left, a bare entry gains a floor; rule 4 raises minMeshVersion to the first sealed core set declaring a name the change uses (#451 -> 4.0.300, #345 -> 4.0.200), never for old surface, a mention, a namesake, a name core already used or one only core tests declare, and says what it cannot judge")


def git_cases():
    """RULE 1's window and the writer, on scratch repositories - the TimeTracking/Crm positive control
    first, then every way the window must stay shut."""
    import tempfile

    quiet = ["-c", "gc.auto=0", "-c", "maintenance.auto=false", "-c", "core.fsmonitor=false",
             "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false",
             "-c", "init.defaultBranch=main"]

    def scenario(body):
        with tempfile.TemporaryDirectory() as d:
            r = pathlib.Path(d)

            def g(*a):
                return subprocess.run(["git", *quiet, *a], cwd=r, check=True, capture_output=True,
                                      text=True).stdout.strip()

            def put(name, version, requires=(), code=None, lock=None):
                (r / name).mkdir(exist_ok=True)
                (r / name / "index.json").write_text(json.dumps(
                    {"id": name, "content": {"$type": "PluginContent", "requires": list(requires),
                                             "minMeshVersion": "4.0.1", "version": version}}, indent=2) + "\n")
                if code is not None:
                    (r / name / "Source").mkdir(exist_ok=True)
                    (r / name / "Source" / "X.cs").write_text(code)
                if lock is not None:
                    (r / name / "manifest.lock").write_text(json.dumps({"sourceCommit": lock}))

            def commit(msg):
                g("add", "-A")
                g("commit", "-qm", msg)
                return g("rev-parse", "HEAD")

            def run(base=None):
                pkgs = read_pkgs(lambda: ((ix.parent.name, ix.read_text()) for ix in sorted(r.glob("*/index.json"))))
                return derive(r, pkgs, base)

            g("init", "-q")
            body(r, g, put, commit, run)

    tt_reqs = lambda floor: ["Store@^4.0.0", f"Crm@^{floor}"]

    # ── POSITIVE CONTROL, the 2026-11-30 shape: Crm 4.2 -> 4.3 (#6199), then TimeTracking changed in a
    # separate pull request (#6202), still requiring Crm@^4.2.0. The tool derives Crm@^4.3.0 and writes it.
    def timetracking(r, g, put, commit, run):
        put("Crm", "4.2", code="class C {}")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T {}")
        c0 = commit("base")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), lock=c0)
        commit("settle")
        put("Crm", "4.3")
        commit("Crm 4.3 (#6199)")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T { void M() {} }", lock=c0)
        commit("TimeTracking changes (#6202)")
        findings, red = run()
        assert not red and [e for f in findings for e in f.edits] == \
            [Edit("requires", "TimeTracking", "Crm@^4.2.0", "Crm@^4.3.0", "Crm")], findings
        before = (r / "TimeTracking" / "index.json").read_text()
        written = write_edits(r, [e for f in findings for e in f.edits])
        after = (r / "TimeTracking" / "index.json").read_text()
        assert len(written) == 1 and after == before.replace('"Crm@^4.2.0"', '"Crm@^4.3.0"'), \
            "the writer changes the one entry and leaves every other byte"
        assert run() == ([], []), "once written, nothing more is derived - the gate is green"
        assert write_edits(r, written) == [], "writing again is a no-op: a floor is only ever raised"
    scenario(timetracking)

    # ── NEGATIVE: TimeTracking changed BEFORE Crm moved - its code cannot use what did not exist yet.
    def before_bump(r, g, put, commit, run):
        put("Crm", "4.2", code="class C {}")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T {}")
        commit("base")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T { void M() {} }")
        commit("TimeTracking changes")
        put("Crm", "4.3")
        commit("Crm 4.3")
        assert run() == ([], []), "a dependent changed only before its dependency's bump keeps its floor"
    scenario(before_bump)

    # ── A SETTLE PROVES NOTHING about what the code uses: TimeTracking changed after Crm's bump and its
    # lock was settled with the stale floor - the floor is still derived, once, by whichever pull request
    # runs next (the write is identical in every one, so they merge cleanly), and then never again.
    def settled_after(r, g, put, commit, run):
        put("Crm", "4.2", code="class C {}")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T {}")
        commit("base")
        put("Crm", "4.3")
        commit("Crm 4.3")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T { void M() {} }")
        c2 = commit("TimeTracking changes")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), lock=c2)
        commit("settle")
        found = run()[0]
        assert found and found[0].edits[0].new == "Crm@^4.3.0", "a settled stale floor is still derived"
        write_edits(r, found[0].edits)
        commit("the first pull request after carries it")
        put("Other", "1.0", code="class O {}")
        commit("an unrelated change")
        assert run() == ([], []), "…once: after that nothing is derived"
    scenario(settled_after)

    # ── THE 2026-11-30 STORM, AS IT HAPPENED: TimeTracking's change (#6202) merged BEFORE Crm's bump
    # (#6199), so TimeTracking's code was compiled against Crm 4.2. A pull request whose RECORDED base
    # predates both used to diff `base...HEAD` over the merge ref, saw "Crm bumped AND TimeTracking
    # changed" and went red on every pull request that merged main (#6209 raised the line by hand).
    def storm(r, g, put, commit, run):
        put("Crm", "4.2", code="class C {}")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T {}")
        c0 = commit("base")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T { void M() {} }")
        commit("Merge #6202 (TimeTracking)")
        put("Crm", "4.3")
        commit("Merge #6199 (Crm 4.3)")
        main_tip = g("rev-parse", "HEAD")
        g("checkout", "-qb", "other", c0)
        put("Other", "1.0", code="class O {}")
        commit("an unrelated pull request")
        g("checkout", "-q", "--detach", main_tip)
        g("merge", "-q", "--no-ff", "-m", "merge ref", "other")
        assert run(c0) == ([], []), "a stale recorded base no longer attributes main's history to the pull request"
    scenario(storm)

    # ── A PULL REQUEST that edits B first and bumps A afterwards: the commit order inside it does not
    # matter with --base (the window widens to the whole change); a bare branch read can only see less.
    def same_pr(r, g, put, commit, run):
        put("Crm", "4.2", code="class C {}")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T {}")
        c0 = commit("base")
        g("checkout", "-qb", "feature")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T { void M() {} }")
        commit("TimeTracking uses the new Crm surface")
        put("Crm", "4.3")
        commit("Crm 4.3")
        assert run(c0)[0], "bump and use in one pull request: derived whatever the commit order"
        g("checkout", "-q", "main")
        put("Other", "1.0", code="class O {}")
        commit("main moves")
        g("merge", "-q", "--no-ff", "-m", "merge ref", "feature")
        assert run(c0)[0], "…and on GitHub's merge ref too"
    scenario(same_pr)

    # ── THE MERGE REF after main moved: Crm's bump arrived on main as a MERGE (first-parent diff), this
    # pull request edits TimeTracking, and the run's recorded base is older than main's tip.
    def bump_on_main(r, g, put, commit, run):
        put("Crm", "4.2", code="class C {}")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T {}")
        c0 = commit("base")
        g("checkout", "-qb", "crm")
        put("Crm", "4.3")
        commit("Crm 4.3")
        g("checkout", "-q", "main")
        g("merge", "-q", "--no-ff", "-m", "Merge #6199", "crm")
        g("checkout", "-qb", "feature", c0)
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T { void M() {} }")
        commit("TimeTracking changes")
        g("checkout", "-q", "main")
        g("merge", "-q", "--no-ff", "-m", "merge ref", "feature")
        found = run(c0)[0]
        assert found and found[0].edits[0].new == "Crm@^4.3.0", "a bump that arrived on main through a merge is found"
        g("checkout", "-q", "feature")
        g("checkout", "-qb", "unrelated", c0)
        put("Other", "1.0", code="class O {}")
        commit("unrelated")
        g("checkout", "-q", "main")
        g("reset", "-q", "--hard", "HEAD^1")
        g("merge", "-q", "--no-ff", "-m", "merge ref", "unrelated")
        assert run(c0) == ([], []), "an unrelated pull request on the same main derives nothing (the #6209 storm)"
    scenario(bump_on_main)

    # ── RULE 2 end to end: AI gains a public member, Provider uses it, nobody bumped anything. The tool
    # bumps AI's minor AND raises Provider's floor in one write, and the next read derives nothing.
    def new_member(r, g, put, commit, run):
        put("AI", "1.43", code="public class S {\n}\n")
        put("Provider", "1.7", ["AI@^1.23.0"], code="class P {\n}\n")
        c0 = commit("base")
        put("AI", "1.43", code="public class S {\n    public bool ScopedIds { get; init; }\n}\n")
        put("Provider", "1.7", ["AI@^1.23.0"], code="class P {\n    object o = new S { ScopedIds = true };\n}\n")
        commit("AI gains ScopedIds; Provider sets it")
        findings, red = run(c0)
        edits = [e for f in findings for e in f.edits]
        assert not red and Edit("version", "AI", "1.43", "1.44") in edits \
            and Edit("requires", "Provider", "AI@^1.23.0", "AI@^1.44.0", "AI") in edits, findings
        assert len([e for e in edits if e.package == "Provider"]) == 1, "rule 1 does not repeat rule 2's raise"
        before = (r / "AI" / "index.json").read_text()
        write_edits(r, edits)
        assert (r / "AI" / "index.json").read_text() == before.replace('"version": "1.43"', '"version": "1.44"')
        commit("derived floors")
        assert run(c0) == ([], []), "after the write, rule 1 and rule 2 both hold"
    scenario(new_member)

    # ── --plan / --apply: the derivation on the merge ref is written onto the HEAD branch's own tree.
    def plan_apply(r, g, put, commit, run):
        put("Crm", "4.3", code="class C {}")
        put("TimeTracking", "4.9", tt_reqs("4.2.0"), code="class T {}")
        plan = r / "plan.json"
        plan.write_text(json.dumps([Edit("requires", "TimeTracking", "Crm@^4.2.0", "Crm@^4.3.0", "Crm").__dict__]))
        import contextlib
        import io
        with contextlib.redirect_stdout(io.StringIO()):
            assert main(["x", "--apply", str(plan), "--root", str(r)]) == 0
        assert "Crm@^4.3.0" in (r / "TimeTracking" / "index.json").read_text()
        put("TimeTracking", "4.9", tt_reqs("4.5.0"))
        with contextlib.redirect_stdout(io.StringIO()):
            assert main(["x", "--apply", str(plan), "--root", str(r)]) == 0
        assert "Crm@^4.5.0" in (r / "TimeTracking" / "index.json").read_text(), "a plan never lowers a floor"
    scenario(plan_apply)
    external_cases(quiet)


def external_cases(quiet):
    """RULE 3 on scratch repositories: an UPSTREAM repository that tags three releases of `Proc`, and a
    satellite whose packages require it - the positive controls for a node type and a C# name, then
    every way nothing may be written."""
    import tempfile

    with tempfile.TemporaryDirectory() as d:
        d = pathlib.Path(d)

        def g(cwd, *a):
            return subprocess.run(["git", *quiet, *a], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()

        up = d / "upstream"
        up.mkdir()
        g(up, "init", "-q")
        g(up, "config", "uploadpack.allowFilter", "true")
        g(up, "config", "uploadpack.allowAnySHA1InWant", "true")

        def release(version, files):
            for name, text in files.items():
                (up / name).parent.mkdir(parents=True, exist_ok=True)
                (up / name).write_text(text)
            g(up, "add", "-A")
            g(up, "commit", "-qm", f"Proc {version}")
            g(up, "tag", f"Proc/v{version}")

        index = lambda v: json.dumps({"id": "Proc", "content": {"version": v, "requires": []}})
        release("4.0.0", {"Proc/index.json": index("4.0"), "Proc/Transition.json": "{}",
                          "Proc/Source/A.cs": "public sealed class Alpha\n{\n}\n"})
        release("4.1.0", {"Proc/index.json": index("4.1"), "Proc/Book.json": "{}"})
        release("4.2.0", {"Proc/index.json": index("4.2"),
                          "Proc/Source/B.cs": "public static class Beta\n{\n    public static int Gamma(int x) => x;\n}\n"})
        release("4.2.1", {"Proc/Domain.json": "{}"})      # published Domain at 4.2.1 ...
        g(up, "tag", "-d", "Proc/v4.2.1")                   # ... then withdrawn: Domain is unpublished

        sat = d / "satellite"
        sat.mkdir()
        g(sat, "init", "-q")

        def put(name, requires, files=None):
            (sat / name).mkdir(exist_ok=True)
            (sat / name / "index.json").write_text(json.dumps(
                {"id": name, "content": {"version": "4.3.0", "requires": list(requires)}}, indent=2) + "\n")
            for f, text in (files or {}).items():
                (sat / name / f).parent.mkdir(parents=True, exist_ok=True)
                (sat / name / f).write_text(text)

        def commit(msg):
            g(sat, "add", "-A")
            g(sat, "commit", "-qm", msg)
            return g(sat, "rev-parse", "HEAD")

        def run(base):
            notes = []
            pkgs = read_pkgs(lambda: ((ix.parent.name, ix.read_text()) for ix in sorted(sat.glob("*/index.json"))))
            found, red = derive(sat, pkgs, base, Upstreams([str(up)], d / "cache"), notes)
            return [e for f in found for e in f.edits], red, notes

        def node(t):
            return json.dumps({"id": "X", "nodeType": t}, indent=2) + "\n"

        put("Claims", ["Store", "Proc@^4.0.0"], {"Source/C.cs": "class C {}\n"})
        put("Home", ["Proc"])
        c0 = commit("base")

        # ── POSITIVE: a node typed by a node type first published in Proc 4.1.0
        put("Claims", ["Store", "Proc@^4.0.0"], {"Claim/Book.json": node("Proc/Book")})
        commit("Claims declares its book")
        edits, red, notes = run(c0)
        assert not red and edits == [Edit("requires", "Claims", "Proc@^4.0.0", "Proc@^4.1.0", "Proc")], (edits, notes)
        before = (sat / "Claims" / "index.json").read_text()
        write_edits(sat, edits)
        assert (sat / "Claims" / "index.json").read_text() == before.replace('"Proc@^4.0.0"', '"Proc@^4.1.0"')
        commit("derived")
        assert run(c0)[0] == [], "once written, nothing more is derived"

        # ── POSITIVE: a C# name first declared public in Proc 4.2.0 - the floor names that exact release
        put("Claims", ["Store", "Proc@^4.1.0"], {"Source/C.cs": "class C { int M() => Beta.Gamma(1); }\n"})
        commit("Claims calls Beta")
        edits, _, _ = run(c0)
        assert edits == [Edit("requires", "Claims", "Proc@^4.1.0", "Proc@^4.2.0", "Proc")], edits

        # ── NEGATIVE: a name the floor's own release already carries; a mention in a comment or string;
        # a namesake the satellite declares itself
        g(sat, "reset", "-q", "--hard", c0)
        put("Claims", ["Store", "Proc@^4.0.0"], {"Source/C.cs": "class C { object a = new Alpha(); // Beta.Gamma\n"
                                                                 "  string s = \"Beta\"; }\n"})
        commit("only old surface, and mentions")
        assert run(c0)[0] == [], "a surface the floor's release carries, or a mention, derives nothing"
        put("Claims", ["Store", "Proc@^4.0.0"], {"Source/C.cs": "class C { int M() => Beta.Gamma(1); }\n",
                                                  "Source/Own.cs": "internal static class Beta\n{\n    internal static int Gamma(int x) => x;\n}\n"})
        commit("a namesake of its own")
        assert run(c0)[0] == [], "a name the satellite declares itself is its own, not the dependency's"

        # ── NOTE, never written: a node type no published release carries (the dependency's pull request
        # is still open), and a floor above the newest release (Reinsurance #365's shape before Process 4.19)
        g(sat, "reset", "-q", "--hard", c0)
        put("Claims", ["Store", "Proc@^4.0.0"], {"Claim/Domain.json": node("Proc/Domain")})
        commit("uses an unpublished type")
        edits, red, notes = run(c0)
        assert edits == [] and not red and any("no published Proc carries" in n for n in notes), (edits, notes)
        put("Claims", ["Store", "Proc@^4.9.0"], {"Claim/Book.json": node("Proc/Book")})
        commit("a floor ahead of the releases")
        edits, red, notes = run(c0)
        assert edits == [] and not red and any("above the newest published Proc" in n for n in notes), (edits, notes)

        # ── A BARE entry gains a caret floor; a package the upstreams do not tag is said, not judged
        g(sat, "reset", "-q", "--hard", c0)
        put("Home", ["Proc", "Elsewhere"], {"Book.json": node("Proc/Book"), "Other.json": node("Elsewhere/Type")})
        commit("Home uses Proc/Book and an untagged package")
        edits, red, notes = run(c0)
        assert edits == [Edit("requires", "Home", "Proc", "Proc@^4.1.0", "Proc")], edits
        assert any("Elsewhere" in n for n in notes), notes
        write_edits(sat, edits)
        assert json.loads((sat / "Home" / "index.json").read_text())["content"]["requires"] == ["Proc@^4.1.0", "Elsewhere"]
        assert first_release([], lambda i: True) is None and first_release([1, 2, 3], lambda i: i >= 1) == 1


def core_cases():
    """RULE 4 on scratch repositories: a CORE whose three sealed sets add `ChipBarTemplate` (set 200) and
    `NodeTypeValidatorAttribute` (set 300), and a satellite whose Underwriting package declares a floor -
    the Reinsurance #451/#452 positive control first, then every way nothing may be written."""
    import tempfile

    quiet = ["-c", "gc.auto=0", "-c", "maintenance.auto=false", "-c", "core.fsmonitor=false",
             "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false"]
    with tempfile.TemporaryDirectory() as d:
        d = pathlib.Path(d)

        def g(cwd, *a):
            return subprocess.run(["git", *quiet, *a], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()

        core = d / "core"
        core.mkdir()
        g(core, "init", "-q")
        g(core, "config", "uploadpack.allowFilter", "true")
        g(core, "config", "uploadpack.allowAnySHA1InWant", "true")
        sets = []

        def seal(ordinal, files):
            for name, text in files.items():
                (core / name).parent.mkdir(parents=True, exist_ok=True)
                (core / name).write_text(text)
            g(core, "add", "-A")
            g(core, "commit", "-qm", f"set {ordinal}")
            sets.append((ordinal, g(core, "rev-parse", "HEAD")))

        seal(100, {"src/MeshWeaver.Layout/Controls.cs": "public static class Controls\n{\n    public static object Stack() => null;\n}\n",
                   "src/MeshWeaver.Data/Message.cs": "internal sealed class Envelope { public string Message { get; init; } }\n"})
        seal(150, {"src/MeshWeaver.Data/Other.cs": "public sealed class Unrelated\n{\n}\n"})
        seal(200, {"src/MeshWeaver.Layout/ChipBar.cs": "public static class ChipBarTemplate\n{\n}\n",
                   "src/MeshWeaver.Data/Message.cs": "public sealed class Envelope { public string Message { get; init; } }\n"})
        seal(250, {"src/MeshWeaver.Data/Other.cs": "public sealed class Unrelated\n{\n    public int X { get; init; }\n}\n"})
        seal(300, {"src/MeshWeaver.Graph/NodeTypeValidatorAttribute.cs":
                   "public sealed class NodeTypeValidatorAttribute : System.Attribute\n{\n}\n",
                   "test/MeshWeaver.Graph.Test/Only.cs": "public sealed class OnlyInCoreTests\n{\n}\n"})

        sat = d / "satellite"
        sat.mkdir()
        g(sat, "init", "-q")

        def put(floor, files=None, name="Underwriting"):
            (sat / name).mkdir(exist_ok=True)
            content = {"version": "4.48", "requires": []}
            if floor is not None:
                content["minMeshVersion"] = floor
            (sat / name / "index.json").write_text(json.dumps({"id": name, "content": content}, indent=2) + "\n")
            for f, text in (files or {}).items():
                (sat / name / f).parent.mkdir(parents=True, exist_ok=True)
                (sat / name / f).write_text(text)

        def commit(msg):
            g(sat, "add", "-A")
            g(sat, "commit", "-qm", msg)
            return g(sat, "rev-parse", "HEAD")

        def run(base, visible=None, sources=None, times=None, unlisted=(), jobs=None):
            notes = []
            pkgs = read_pkgs(lambda: ((ix.parent.name, ix.read_text()) for ix in sorted(sat.glob("*/index.json"))))
            cs = CoreSets("main", d / "cache", runs=list(visible or sets), url=str(core), token="",
                          sources=sources, times=times, unlisted=unlisted, jobs=jobs)
            found, red = derive(sat, pkgs, base, None, notes, cs)
            return [e for f in found for e in f.edits], red, notes

        put("4.0.200", {"Submission/Source/Form.cs": "class Form { object c = ChipBarTemplate.Build(); }\n"})
        c0 = commit("base")

        # ── POSITIVE (#451): an attribute first sealed in 300, the floor at 200 -> derived 4.0.300 and written
        put("4.0.200", {"Submission/Source/Validator.cs": "[NodeTypeValidator]\nclass SubmissionCreateValidator { }\n"})
        commit("#451")
        edits, red, notes = run(c0)
        assert not red and edits == [Edit("platform", "Underwriting", "4.0.200", "4.0.300")], (edits, red, notes)
        before = (sat / "Underwriting" / "index.json").read_text()
        write_edits(sat, edits)
        assert (sat / "Underwriting" / "index.json").read_text() == before.replace('"4.0.200"', '"4.0.300"')
        commit("derived")
        assert run(c0)[0] == [], "once written, nothing more is derived"
        assert write_edits(sat, [Edit("platform", "Underwriting", "4.0.200", "4.0.250")]) == [], "a floor is never lowered"

        # ── SET NUMBERS DO NOT FOLLOW COMMIT ORDER (MeshWeaver.Plugins#8313, the 2026-12-22 shape): set 300
        # declares the name, 310 and 320 overlapped it and were built from its ancestors, 330 is the first
        # from which every set declares it. Every run's HEAD already carries the name.
        g(sat, "reset", "-q", "--hard", c0)
        put("4.0.200", {"Submission/Source/Validator.cs": "[NodeTypeValidator]\nclass SubmissionCreateValidator { }\n"})
        commit("#451 again")
        old, new = sets[3][1], sets[4][1]
        listed = sets + [(n, new) for n in (310, 315, 320, 330, 400, 410)]
        built = {**dict(sets), 310: old, 315: None, 320: old, 330: new, 400: new, 410: new}
        clock = {n: (f"T{n - 280:03}", f"T{n - 230:03}") for n, _ in listed}
        def floor_written(**changed):
            sources = {**built, **{int(k[1:]): v for k, v in changed.items()}}
            edits, red, notes = run(c0, visible=listed, sources=sources, times=clock)
            assert not red
            return [e.new for e in edits], notes
        assert floor_written()[0] == ["4.0.330"], floor_written()
        assert floor_written(_310=new, _320=new)[0] == ["4.0.300"], "negative control: in commit order the first set IS the floor"
        assert floor_written(_330=None)[0] == ["4.0.400"], "a run that promoted no set is never the floor"
        for lacking in ({"_330": old, "_400": old, "_410": old}, {"_410": old}):
            edits, notes = floor_written(**lacking)
            assert edits == [] and any("newest sealed set does not carry yet" in n for n in notes), (lacking, edits, notes)
        # A run that promoted its set and was cancelled before the set was sealed still moves the floor, and
        # never becomes it.
        for gone, want in ((old, ["4.0.330"]), (new, ["4.0.300"])):
            edits = run(c0, visible=listed, sources={**built, 310: new, 320: new, 325: gone},
                        times={**clock, 325: ("T045", "T095")}, unlisted=[(325, new)])[0]
            assert [e.new for e in edits] == want, (gone, edits)
        # THE GATE COMPARES WITH THE NEWEST SET BY TIME: 310 lacks the name and finishes last, so a run created
        # after it is still compared with 310 and may lack the name too. The walk goes on past it.
        slow = {**clock, 310: ("T030", "T300"), 330: ("T050", "T100"), 400: ("T310", "T320"), 410: ("T500", "T550"),
                420: ("T600", "T650")}
        edits = run(c0, visible=listed + [(420, new)], sources={**built, 320: new, 400: old, 420: new}, times=slow)[0]
        assert [e.new for e in edits] == ["4.0.410"], edits
        # #9939: a run below the range that promoted a set without the name, failed and ended LAST keeps the walk
        # open, so 340, compared with it, is read. Negative control: it ended early, and 340 is past the walk.
        late = {**clock, 300: ("T020", "T070"), 330: ("T080", "T100"), 340: ("T150", "T160"), 400: ("T310", "T320"), 410: ("T500", "T550")}
        for ended, want in (("T300", ["4.0.400"]), ("T060", ["4.0.300"])):
            edits = run(c0, visible=listed + [(340, new)], sources={**built, 290: old, 310: new, 320: new, 340: old},
                        times={**late, 290: ("T010", ended)}, unlisted=[(290, new)])[0]
            assert [e.new for e in edits] == want, (ended, edits)
        # 🚨 A SEALED SET IS A FLOOR WHATEVER ITS RUN CONCLUDED (2026-12-24, the shape of sets 16748 and 16768):
        # 260 and 270 carry the name and were sealed, then `Arm the fleet` failed; 300 is the first green run.
        def ended(arm="failure", **trio):
            return [{"name": name, "status": "completed", "conclusion": trio.get(label.replace(" ", "_"), "success")}
                    for label, name in platform_resolver().REQUIRED_JOBS] + [
                   {"name": "Arm the fleet", "status": "completed", "conclusion": arm}]
        in_order = {**built, 310: new, 320: new}
        def with_red(jobs, floor_only=False, **changed):
            edits, red, notes = run(c0, visible=listed, sources={**in_order, 260: new, 270: new, **changed.get("sources", {})},
                                    times={**clock, 260: ("T-20", "T000"), 270: ("T-10", "T010")},
                                    unlisted=[(260, new), (270, new)], jobs=jobs)
            assert not red
            return notes if floor_only else [e.new for e in edits]
        assert with_red({260: ended(), 270: ended()}) == ["4.0.260"], "the lowest sealed set is the floor"
        for job in ("promote", "verify", "platform_bake"):
            assert with_red({260: ended(**{job: "failure"}), 270: ended()}) == ["4.0.270"], f"{job} failed: not sealed"
        assert with_red({}) == ["4.0.300"], "negative control: neither was sealed"
        assert with_red({260: ended(), 270: ended()}, sources={270: old}) == ["4.0.300"], "270 lacks the name: 260 is no floor"
        # A floor that names such a set is judged against that set itself, not against the next green run.
        put("4.0.260", {"Submission/Source/Validator.cs": "[NodeTypeValidator]\nclass SubmissionCreateValidator { }\n"})
        for jobs, sources, want in (({260: ended()}, {}, []), ({260: ended(), 270: ended()}, {260: old}, ["4.0.270"])):
            assert with_red(jobs, sources=sources) == want, (sources, want)
            assert not any("is not a core set" in n for n in with_red(jobs, True, sources=sources)), "260 is a set"
        assert any("judged against the next one, 4.0.300" in n for n in with_red({}, True)), "negative control: 260 is no set"
        put("4.0.200")
        # The newest set is judged too when its run did not end green, and one that sealed nothing is not taken.
        for sealed, want in ((ended(), [300, 420]), (ended(verify="failure"), [300, 410]), ([], [300, 410])):
            cs = CoreSets("main", d / "cache", url=str(core), token="", jobs={410: ended(), 420: sealed})
            cs._list = lambda query, pages: ((r, cs._keep(r)) for r in (
                {"run_number": n, "id": n, "head_branch": "main", "head_sha": new, "status": "completed", "conclusion": c,
                 "created_at": f"2099-01-0{i}T00:00:00Z", "updated_at": f"2099-01-0{i}T01:00:00Z"}
                for i, (n, c) in enumerate(((300, "success"), (410, "failure"), (420, "failure")), 1))
                if query != "status=success" or r["conclusion"] == "success")
            assert [n for n, _ in cs.sets()] == want, (cs.sets(), want)
        # The seal is read through the resolver's own reader, and an unreadable one is refused.
        cs = CoreSets("main", d / "cache", url=str(core), token="")
        cs._listed = {n: {"id": n, "run_number": n, "status": "completed", "conclusion": "failure"} for n in (420, 430)}
        def job_list(path, raw=False):
            assert path.startswith("actions/runs/420/jobs"), path
            return {"jobs": ended(), "total_count": 4}
        cs._get = job_list
        assert cs.sealed(420) is True
        for number in (430, 440):      # 430: its jobs cannot be read; 440: never listed
            try:
                cs.sealed(number)
                raise AssertionError("an unreadable seal must be refused")
            except SystemExit as refused:
                assert f"cannot read whether core CD #{number} sealed its set" in str(refused), refused
        # Plugins#8320: the newest set is read whatever its run concluded.
        for gone, want in ((old, []), (new, ["4.0.330"]), (None, ["4.0.330"])):
            edits = run(c0, visible=listed, sources={**built, 420: gone}, times={**clock, 420: ("T900", "T950")},
                        unlisted=[(420, new)])[0]
            assert [e.new for e in edits] == want, (gone, edits)
        # The unsuccessful runs are listed for the whole range walked, not for its first day only.
        cs = CoreSets("main", d / "cache", runs=[(300, new), (310, new), (400, new), (410, new)], url=str(core), token="",
                      sources={300: new, 310: old, 390: old, 400: new, 410: new},
                      times={300: ("2026-01-01T00:00:00Z", "2026-01-01T05:00:00Z"), 310: ("2026-01-01T01:00:00Z", "2026-01-04T12:00:00Z"),
                             400: ("2026-01-04T11:00:00Z", "2026-01-04T13:00:00Z"), 410: ("2026-01-05T00:00:00Z", "2026-01-05T01:00:00Z")})
        cs._unlisted, asked = None, []
        failed = {"run_number": 390, "head_branch": "main", "head_sha": new, "status": "completed", "conclusion": "failure",
                  "created_at": "2026-01-04T10:00:00Z", "updated_at": "2026-01-04T14:00:00Z"}
        def listing(path, raw=False):
            asked.append(path)
            since, until = re.search(r"created=([^.]+)\.\.([^&]+)&", path).groups()
            return {"workflow_runs": [failed] if since <= failed["created_at"] <= until else []}
        cs._get = listing
        assert cs.declared_from("NodeTypeValidator", 0) == 400 and list(cs._walk(0)) == [300, 310, 390, 400, 410], asked
        asked.clear()
        cs._sources.update({310: new, 390: new})
        assert cs.declared_from("NodeTypeValidator", 0) == 300 and len(asked) == 6, asked      # 4 days walked, before, after
        # An expired record is a set nobody can read: refused, never "no set".
        cs = CoreSets("main", d / "cache", runs=[], url=str(core), token="", sources={})
        cs._ids = {300: 1}
        cs._get = lambda path, raw=False: {"artifacts": [{"id": 1, "name": "promotion-record", "expired": True}]}
        try:
            cs.source(300)
            raise AssertionError("an expired record must be refused")
        except SystemExit as refused:
            assert "expired" in str(refused), refused
        cs._get = lambda path, raw=False: {"artifacts": []}
        assert cs.source(300) is None, "a run without a record promoted no set"
        # the head of the floor's own set carries the name, the commit it was built from does not
        assert floor_written(_200=sets[0][1])[0] == ["4.0.330"]

        # ── POSITIVE (#345): the floor names a set that is not a run (between 100 and 150) -> the next set judges it
        g(sat, "reset", "-q", "--hard", c0)
        put("4.0.120", {"Submission/Source/Form.cs": "class Form { object c = ChipBarTemplate.Build(); object s = Controls.Stack(); }\n"})
        commit("#345")
        edits, _, notes = run(c0)
        assert edits == [Edit("platform", "Underwriting", "4.0.120", "4.0.200")], edits
        assert any("judged against the next one, 4.0.150" in n for n in notes), notes

        # ── NEGATIVE: surface the floor's set already declares; a mention; a namesake the satellite declares;
        # a name core used as a word before declaring it public (`Message`); a name only core's TESTS declare
        g(sat, "reset", "-q", "--hard", c0)
        put("4.0.200", {"Submission/Source/A.cs": "class A { object c = ChipBarTemplate.Build(); // NodeTypeValidator\n"
                                                  "  string s = \"NodeTypeValidator\"; string m = e.Message; object o = new OnlyInCoreTests(); }\n"})
        commit("old surface and mentions")
        assert run(c0)[0] == [], run(c0)
        put("4.0.200", {"Submission/Source/V.cs": "[NodeTypeValidator]\nclass V { }\n",
                        "Submission/Source/Own.cs": "internal sealed class NodeTypeValidatorAttribute : System.Attribute { }\n"})
        commit("a namesake of its own")
        assert run(c0)[0] == [], "a name the satellite declares itself is its own, not core's"

        # ── NOTES, never written: no floor / a pre-SemVer floor / another major; a floor above the newest
        # set; a floor older than the oldest readable set (judged against that set, and SAID)
        for floor, said in ((None, None), ("3.0.0-ci.7845", "not a platform set"), ("3.1.500", "not on core line"),
                            ("4.0.900", "above the newest sealed set")):
            g(sat, "reset", "-q", "--hard", c0)
            put(floor, {"Submission/Source/V.cs": "[NodeTypeValidator]\nclass V { }\n"})
            commit(f"floor {floor}")
            edits, red, notes = run(c0)
            assert edits == [] and not red and (said is None or any(said in n for n in notes)), (floor, edits, notes)
        g(sat, "reset", "-q", "--hard", c0)
        put("4.0.50", {"Submission/Source/V.cs": "[NodeTypeValidator]\nclass V { }\n"})
        commit("floor before the readable history")
        edits, red, notes = run(c0, visible=sets[1:])
        assert edits == [Edit("platform", "Underwriting", "4.0.50", "4.0.300")], edits
        assert any("older than the oldest" in n for n in notes), notes
        assert platform_set("4.0.16287") == (4, 0, 16287) and platform_set("3.0.0-ci.7845") is None
        assert public_core_names("+public sealed class NodeTypeValidatorAttribute : Attribute\n")[0] == \
            {"NodeTypeValidatorAttribute", "NodeTypeValidator"}


if __name__ == "__main__":
    if "--self-test" in sys.argv:
        self_test()
        sys.exit(0)
    sys.exit(main(sys.argv))
