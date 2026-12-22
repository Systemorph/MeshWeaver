#!/usr/bin/env python3
"""check-archived-repo-refs.py — no configuration names an ARCHIVED (or renamed) repository.

    python3 .github/scripts/check-archived-repo-refs.py --org Systemorph [--root .] [PATH ...]
    python3 .github/scripts/check-archived-repo-refs.py --self-test

WHY. A repository that is archived is DISCONTINUED: nothing it holds is the source of anything any
more. A package source, a sync config, a deployment record, an `InstallByDefault`/`preInstall`
list or a registry entry that still names it keeps a live system pointed at a corpse — GitSync
compares every webhook against it, a dispatcher keeps waking it and earns a 403, and nobody notices
because a READ of an archived repository still answers. Measured 2026-12-01: Crm moved from the
satellite repository into MeshWeaver.Plugins on 2026-11-19 and the satellite was archived; twelve
days later the company instance still compared every delivery against the satellite
(owner: "old repo must be 100% discontinued"). A RENAMED repository is the same defect one step
earlier: GitHub redirects the old name, so every read keeps working while a webhook payload always
carries the NEW name and never string-matches the old one (the GitSync warning says exactly this).

THE ARCHIVED SET IS READ, NEVER WRITTEN DOWN. Every distinct `<org>/<repo>` the scan finds is
looked up at check time (`GET /repos/{org}/{repo}`, REST): `archived: true` is a FAILURE, a
`full_name` other than the one written (a rename redirect) is a FAILURE. A hard-coded list would
be one more thing to forget the next time a repository is archived.

WHAT IS SCANNED. Configuration, not prose: every tracked `*.json`, `*.yaml` and `*.yml` under the
given PATHs (default: the whole tree), and in them —
  * JSON: every string VALUE, except a STRING under a prose key (`notes`, `description`, `content`, `body`,
    `markdown`, `text`, `summary`, `message`, `log`, `comment`, `changelog`, `history`) — history
    and changelog prose stay as they were (an OBJECT under `content` is scanned: a MeshNode
    carries its whole configuration there);
  * YAML: every line with its `#` comment removed (a comment is prose).
A reference is `github.com/<org>/<repo>` or a bare `<org>/<repo>` token. Only the `--org` given is
checked; other owners are none of this gate's business.

WHAT IT CANNOT SEE. A repository the token cannot read answers 404, which is indistinguishable
from "no such repository" (an org webhook path such as `<org>/hooks` is one). That is printed as
a notice per reference and is NOT a failure — so run it with a token that can read the org's
private repositories (an App installation token without a `repositories:` restriction), or the
gate is blind to every private archived repository. No token at all is a FAILURE (`--allow-no-token`
for a local look). A REST error other than 404 is a failure: an unverifiable answer is not a pass.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
from pathlib import Path

PROSE_KEYS = frozenset({
    "notes", "description", "content", "body", "markdown", "text", "summary", "message", "log",
    "comment", "comments", "changelog", "history",
})
SUFFIXES = (".json", ".yaml", ".yml")
NAME = r"[A-Za-z0-9_.-]+"


def ref_pattern(org: str) -> re.Pattern[str]:
    """`github.com/<org>/<repo>` (group 1) or a bare `<org>/<repo>` token (group 2)."""
    return re.compile(
        r"(?<![A-Za-z0-9.-])github\.com[/:]" + re.escape(org) + r"/(" + NAME + r")"
        + r"|(?<![A-Za-z0-9_./-])" + re.escape(org) + r"/(" + NAME + r")",
        re.IGNORECASE)


# A bare `<org>/<name>` is ALSO the shape of a mesh path (`Systemorph/Marketing` is a partition in
# the samples), so it counts as a repository reference only where the KEY says it holds one. A
# `github.com/…` URL is unambiguous and counts wherever it stands outside prose.
REPO_KEY = re.compile(
    r"repo|repositor|upstream|dependent|registr|source|plugin|installbydefault|preinstall|uses",
    re.IGNORECASE)


def clean_repo(name: str) -> str:
    name = re.sub(r"\.git$", "", name)
    return name.rstrip(".")


def refs_in_text(text: str, pattern: re.Pattern[str], bare: bool = True) -> list[str]:
    """The repositories `text` names; bare `<org>/<repo>` tokens only when `bare`."""
    out = []
    for m in pattern.finditer(text):
        if m.group(1):
            out.append(clean_repo(m.group(1)))
        elif bare:
            out.append(clean_repo(m.group(2)))
    return out


def strip_yaml_comment(line: str) -> str:
    """The line without its comment: a `#` at the start or after whitespace, outside quotes."""
    quote = None
    for i, ch in enumerate(line):
        if quote:
            if ch == quote:
                quote = None
        elif ch in "'\"":
            quote = ch
        elif ch == "#" and (i == 0 or line[i - 1] in " \t"):
            return line[:i]
    return line


def json_strings(value, key: str | None = None, repo_context: bool = False):
    """(string, holds-a-repository) for every configuration string. The repository context is
    INHERITED: `{"pluginRepos": [{"name": "Org/Repo"}]}` is as much a repository list as
    `{"pluginRepos": ["Org/Repo"]}`, though the innermost key says nothing."""
    if isinstance(value, str) and isinstance(key, str) and key.lower() in PROSE_KEYS:
        return  # a prose STRING (a node's markdown `content`, a record's `notes`) — an object under
        # the same key is still configuration: a MeshNode carries its whole config under `content`
    here = repo_context or (isinstance(key, str) and REPO_KEY.search(key) is not None)
    if isinstance(value, str):
        yield value, here
    elif isinstance(value, dict):
        for k, v in value.items():
            yield from json_strings(v, k, here)
    elif isinstance(value, list):
        for v in value:
            yield from json_strings(v, key, here)


def scan_file(path: Path, rel: str, pattern: re.Pattern[str]) -> list[tuple[str, int, str]]:
    """(file:line-ish, repo) hits. JSON reports line 0 when the value cannot be placed."""
    try:
        text = path.read_text(encoding="utf-8")
    except (UnicodeDecodeError, OSError):
        return []
    hits: list[tuple[str, int, str]] = []
    if rel.endswith(".json"):
        try:
            data = json.loads(text)
        except json.JSONDecodeError:
            # Not JSON after all (a template, JSONC): scan it as text, line by line.
            data = None
        if data is not None:
            lines = text.splitlines()
            for s, bare in json_strings(data):
                for repo in refs_in_text(s, pattern, bare):
                    line = next((i + 1 for i, l in enumerate(lines) if s[:60].replace('"', '\\"') in l
                                 or s[:60] in l), 0)
                    hits.append((rel, line, repo))
            return hits
    # YAML: the key that HOLDS a line's value is the line's own `key:` or, for a list item or a
    # continuation, the nearest less-indented `key:` above it — and, as in JSON, a repository-shaped
    # ANCESTOR makes the whole subtree a repository context (`repos:` → `- name: Org/Repo`). A value
    # held by a prose key is prose, exactly as in JSON: its URLs are history, not configuration.
    stack: list[tuple[int, str]] = []
    for i, line in enumerate(text.splitlines(), 1):
        body = strip_yaml_comment(line)
        if not body.strip():
            continue
        indent = len(body) - len(body.lstrip())
        while stack and stack[-1][0] >= indent:
            stack.pop()
        m = re.match(r"\s*(?:-\s+)?([A-Za-z0-9_.-]+)\s*:(\s|$)", body)
        own = m.group(1) if m else None
        holder = own or (stack[-1][1] if stack else "")
        if holder.lower() in PROSE_KEYS:
            if own:
                stack.append((indent, own))
            continue
        bare = any(REPO_KEY.search(k) for k in [*(k for _, k in stack), own or ""])
        for repo in refs_in_text(body, pattern, bare):
            hits.append((rel, i, repo))
        if own:
            stack.append((indent, own))
    return hits


def tracked_files(root: Path, paths: list[str]) -> list[str]:
    out = subprocess.run(["git", "-C", str(root), "ls-files", "-z", "--", *(paths or ["."])],
                         capture_output=True, check=True).stdout.decode("utf-8")
    return sorted(p for p in out.split("\0") if p.endswith(SUFFIXES))


def github_lookup(token: str | None, api: str):
    cache: dict[str, tuple[str, dict | None]] = {}

    def lookup(org: str, repo: str) -> tuple[str, dict | None]:
        key = f"{org}/{repo}".lower()
        if key in cache:
            return cache[key]
        req = urllib.request.Request(f"{api}/repos/{org}/{repo}",
                                     headers={"Accept": "application/vnd.github+json",
                                              "User-Agent": "archived-repo-refs-check",
                                              **({"Authorization": f"Bearer {token}"} if token else {})})
        try:
            with urllib.request.urlopen(req, timeout=30) as resp:
                result = ("ok", json.load(resp))
        except urllib.error.HTTPError as e:
            result = ("missing", None) if e.code == 404 else (f"error {e.code}", None)
        except (urllib.error.URLError, TimeoutError) as e:
            result = (f"error {e}", None)
        cache[key] = result
        return result

    return lookup


def check(root: Path, org: str, paths: list[str], lookup) -> tuple[list[str], list[str]]:
    pattern = ref_pattern(org)
    hits: list[tuple[str, int, str]] = []
    for rel in tracked_files(root, paths):
        hits.extend(scan_file(root / rel, rel, pattern))
    hits = list(dict.fromkeys(hits))  # one finding per file:line:repository
    failures: list[str] = []
    notices: list[str] = []
    for rel, line, repo in hits:
        state, meta = lookup(org, repo)
        where = f"{rel}:{line}" if line else rel
        if state == "missing":
            notices.append(f"{where}: {org}/{repo} is not a repository this token can read (404) — not checked")
        elif state != "ok" or meta is None:
            failures.append(f"{where}: {org}/{repo} could not be checked ({state}) — an unverifiable answer is not a pass")
        elif meta.get("archived"):
            failures.append(f"{where}: {org}/{repo} is ARCHIVED — point this at the repository the content moved to")
        elif str(meta.get("full_name", "")).lower() != f"{org}/{repo}".lower():
            failures.append(f"{where}: {org}/{repo} was RENAMED to {meta.get('full_name')} — a webhook payload carries the new name and never matches this one")
    return failures, notices


def self_test() -> int:
    ok = True

    def expect(cond: bool, what: str) -> None:
        nonlocal ok
        print(("  ok   " if cond else "  FAIL ") + what)
        ok = ok and cond

    pattern = ref_pattern("Acme")
    expect(refs_in_text("https://github.com/Acme/Old.Repo.git", pattern) == ["Old.Repo"], "a github URL is a reference (.git stripped)")
    expect(refs_in_text("Acme/Live,Acme/Old.Repo", pattern) == ["Live", "Old.Repo"], "a comma list yields every repository")
    expect(refs_in_text("uses: Acme/Live/.github/workflows/x.yml@main", pattern) == ["Live"], "a lane ref is a reference")
    expect(refs_in_text("Other/Old.Repo and https://example.com/x/Acme/Old.Repo", pattern) == [], "another owner, or a foreign URL path, is not")
    expect(refs_in_text("Acme/Old.Repo", pattern, bare=False) == [], "a bare token outside a repository key is a mesh path, not a reference")
    expect(refs_in_text("https://mygithub.com/Acme/Old.Repo", pattern) == [], "a host that merely ends in github.com is not GitHub")
    expect(strip_yaml_comment('  url: "a#b"  # Acme/Old.Repo') == '  url: "a#b"  ', "a YAML comment is prose; a quoted # is not a comment")

    meta = {
        "acme/live": ("ok", {"full_name": "Acme/Live", "archived": False}),
        "acme/old.repo": ("ok", {"full_name": "Acme/Old.Repo", "archived": True}),
        "acme/oldname": ("ok", {"full_name": "Acme/NewName", "archived": False}),
        "acme/hooks": ("missing", None),
        "acme/flaky": ("error 502", None),
    }

    def fake(org: str, repo: str):
        return meta[f"{org}/{repo}".lower()]

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        subprocess.run(["git", "init", "-q", str(root)], check=True)
        files = {
            "mesh/Deployments/a.json": json.dumps({"pluginRepos": [{"url": "https://github.com/Acme/Live"}],
                                                   "notes": "moved from Acme/Old.Repo on 11-19"}, indent=2),
            "deploy/values.yaml": "registries:\n  # was Acme/Old.Repo\n  Plugins:\n    repoPath: https://github.com/Acme/Live\n    notes: moved from https://github.com/Acme/Old.Repo\n    description: >\n      once https://github.com/Acme/Old.Repo\n",
            "docs/History.md": "Acme/Old.Repo was archived",
            "samples/Acme/Marketing/Post.json": json.dumps({"id": "Post", "namespace": "Acme/OldName"}),
        }
        for rel, body in files.items():
            (root / rel).parent.mkdir(parents=True, exist_ok=True)
            (root / rel).write_text(body)
        subprocess.run(["git", "-C", str(root), "add", "-A"], check=True)
        failures, notices = check(root, "Acme", [], fake)
        expect(failures == [] and notices == [], "live references, prose notes (JSON and YAML, block scalars too), YAML comments and Markdown pass")

        cases = [
            ("mesh/Deployments/a.json", json.dumps({"pluginRepos": [{"url": "https://github.com/Acme/Old.Repo"}]}), "ARCHIVED", "an archived repository in a deployment record's source list"),
            ("deploy/values.yaml", "installByDefault:\n  sources: Acme/Live,Acme/Old.Repo\n", "ARCHIVED", "an archived repository in a YAML list value"),
            ("deploy/values.yaml", "pluginRepos:\n  - Acme/Live\n  - Acme/Old.Repo\n", "ARCHIVED", "a bare repository in a YAML list under a repository key"),
            ("mesh/Deployments/b.json", json.dumps({"repos": ["Acme/Live", "Acme/Old.Repo"]}), "ARCHIVED", "a bare repository in a JSON list under a repository key"),
            ("mesh/Deployments/c.json", json.dumps({"pluginRepos": [{"name": "Acme/Old.Repo"}]}), "ARCHIVED", "a bare repository in an object under a repository key (JSON)"),
            ("deploy/values.yaml", "repos:\n  - name: Acme/Live\n  - name: Acme/Old.Repo\n", "ARCHIVED", "a bare repository in an object under a repository key (YAML)"),
            ("Crm/_GitSync.json", json.dumps({"nodeType": "GitHubSyncConfig", "content": {"$type": "GitHubSyncConfig", "repositoryUrl": "https://github.com/Acme/Old.Repo"}}), "ARCHIVED", "an archived repository in a sync config"),
            ("deploy/values.yaml", "url: https://github.com/Acme/OldName\n", "RENAMED", "a renamed repository"),
            ("deploy/values.yaml", "url: https://github.com/Acme/Flaky\n", "could not be checked", "an API error is a failure, never a pass"),
        ]
        for rel, body, want, what in cases:
            original = (root / rel).read_text() if (root / rel).exists() else None
            (root / rel).parent.mkdir(parents=True, exist_ok=True)
            (root / rel).write_text(body)
            subprocess.run(["git", "-C", str(root), "add", "-A"], check=True)
            failures, _ = check(root, "Acme", [], fake)
            expect(len(failures) == 1 and want in failures[0] and failures[0].startswith(rel), f"reds: {what}")
            if original is None:
                (root / rel).unlink()
            else:
                (root / rel).write_text(original)
            subprocess.run(["git", "-C", str(root), "add", "-A"], check=True)

        (root / "deploy/values.yaml").write_text("repository: Acme/hooks\n")
        subprocess.run(["git", "-C", str(root), "add", "-A"], check=True)
        failures, notices = check(root, "Acme", [], fake)
        expect(failures == [] and len(notices) == 1 and "404" in notices[0], "a path the token cannot read is a notice, not a red")

        failures, _ = check(root, "Acme", ["docs"], fake)
        expect(failures == [], "PATH arguments narrow the scan")
    print("self-test:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("paths", nargs="*")
    ap.add_argument("--org", default="Systemorph")
    ap.add_argument("--root", default=".")
    ap.add_argument("--api", default=os.environ.get("GITHUB_API_URL", "https://api.github.com"))
    ap.add_argument("--allow-no-token", action="store_true")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if not token and not args.allow_no_token:
        print("::error::check-archived-repo-refs: no GH_TOKEN — the archived flag of a private repository "
              "cannot be read without one, and an unread flag is not a pass", file=sys.stderr)
        return 1
    failures, notices = check(Path(args.root).resolve(), args.org, args.paths,
                              github_lookup(token, args.api.rstrip("/")))
    for n in notices:
        print(f"::notice title=check-archived-repo-refs: not checked::{n}")
    for f in failures:
        print(f"::error::{f}")
    print(f"check-archived-repo-refs: {len(failures)} failure(s), {len(notices)} unreadable reference(s)"
          + (" — NOT checked, so this is not a clean result for them" if notices else ""))
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
