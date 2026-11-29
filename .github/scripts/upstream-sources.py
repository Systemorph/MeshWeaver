#!/usr/bin/env python3
"""upstream-sources.py — give a node repo's COMPILE the shared source it names from ANOTHER repository.

A NodeType may declare `shared=@X/Source` (or `@X/…`) where X is a package that ships from a
different repository — MeshWeaver.Reinsurance's `Underwriting/Submission` declares
`shared=@Process/Source`, and `Process` lives in MeshWeaver.Plugins. The MESH resolves that query
against whatever installed X, so the type compiles on a portal. The two CI compiles did not see X at
all (measured 2026-11-28, Reinsurance PR #343): `compile-check.py` resolved `@X/…` only inside the
repo's own tree, and the gate's mesh-free `compile` verb reads only the gated tree — the upstream
seed reaches the GATE call, never the compile — so both failed CS0246 on `ProcessRule<>`.

This script stages exactly the named upstream source, taken from the SEALED UPSTREAM PUBLICATION
the lane already consumes (its bundles carry the package's node files, `meshweaver/content/**`,
since MeshWeaver#2478). That is the same source an instance installs beside the module bytes the
lane composes, so no new credential and no second, possibly-newer copy of the upstream (a git
checkout of its `main`) enters the compile.

  needed   --repo ROOT
           print the foreign `@X/…` specs of every NodeType in ROOT, one per line as `X<TAB>spec`
           (X = a package that is NOT a top-level folder of ROOT). Exit 0, also when there are none.
  stage    --repo ROOT --out DIR (--bundles DIR | --registry-url URL --identity ID --upstreams "a b")
           for every foreign spec, write the package's `index.json` plus the files under the named
           subtree (or the single `.cs` of the single-file shorthand) to DIR/X/…, from the bundle
           whose manifest names package X. `--bundles` reads a seed already on disk (the gate's
           SEED_DIR); the registry form fetches only the bundles it needs from
           `<url>/api/plugins/bundles/prebuilt/<identity>/<source>[/<bundle>]` with the key in
           $REGISTRY_KEY, the publication pinned by its generation. Writes DIR/.upstream-sources.json
           naming what was staged and from where.
           Exit 3 when the publication cannot be read (infrastructure, not a verdict).
           🚨 RED (exit 1) naming the spec when a named package is in no bundle, or a named subtree
           is in no bundle of its package: a compile that silently ran without it would fail CS0246
           naming a TYPE, and the gate would blame the content.
  --self-test

Nothing in the repo's own tree is ever shadowed: a spec whose X is a top-level folder of ROOT is
not foreign, and `stage` refuses to write into a DIR/X that already exists.
"""
import argparse
import io
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

# The folders compile-check.py does not discover NodeTypes in (its SKIP) — the same set, so both
# agree on which NodeTypes name a foreign source.
SKIP = {"src", "test", "scripts", "e2e", "app", "WhatsNew", ".git", ".github", ".claude", ".worktrees"}
MANIFEST_ENTRY = "meshweaver/manifest.json"   # NuGetPackageWriter.ManifestEntry
CONTENT_FOLDER = "meshweaver/content/"        # NuGetPackageWriter.ContentFolder
RECORD = ".upstream-sources.json"
EXIT_REFUSED = 3   # the publication could not be read — an infrastructure answer, never a verdict


class Refused(Exception):
    """The registry could not answer; the caller exits EXIT_REFUSED with this message."""


# ── which upstream source the tree names ─────────────────────────────────────────────────────────

def is_nodetype(node) -> bool:
    if not isinstance(node, dict):
        return False
    content = node.get("content") or {}
    return content.get("$type") == "NodeTypeDefinition" or node.get("nodeType") == "NodeType"


def spec_target(spec: str):
    """`alias=@X/rest` / `@X/rest` → ("X", "rest"); None for every other form."""
    spec = spec.strip()
    m = re.match(r"^([A-Za-z][A-Za-z0-9]*)=(.*)$", spec)
    if m and m.group(2).startswith("@"):
        spec = m.group(2)
    if not spec.startswith("@"):
        return None
    rel = spec[1:].strip().strip("/")
    pkg, _, rest = rel.partition("/")
    return (pkg, rest) if pkg else None


def needed(root: Path) -> list:
    """[(package, spec)] — every foreign `@X/…` spec a NodeType of `root` declares, sorted, unique."""
    own = {d.name for d in root.iterdir() if d.is_dir()}
    found = set()
    for top in sorted(d for d in root.iterdir() if d.is_dir() and d.name not in SKIP):
        for f in sorted(top.rglob("*.json")):
            if "node_modules" in f.parts:
                continue
            try:
                node = json.loads(f.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                continue
            if not is_nodetype(node):
                continue
            for spec in (node.get("content") or {}).get("sources") or []:
                if isinstance(spec, str) and (t := spec_target(spec)) and t[0] not in own:
                    found.add((t[0], spec.strip()))
    return sorted(found)


# ── the bundles ──────────────────────────────────────────────────────────────────────────────────

def bundle_package(data) -> "str | None":
    """The package a bundle's manifest names — `data` is the bundle's bytes or a path to it (a path
    is read lazily: a seed holds every bundle of a publication, and only the manifest is needed)."""
    try:
        with zipfile.ZipFile(io.BytesIO(data) if isinstance(data, bytes) else data) as z:
            manifest = json.loads(z.read(MANIFEST_ENTRY))
    except (KeyError, ValueError, OSError, zipfile.BadZipFile):
        return None
    return manifest.get("plugin") or manifest.get("Plugin")


def safe_relative(name: str) -> "str | None":
    """A content entry's package-relative path, or None for one that would escape the package."""
    rel = name[len(CONTENT_FOLDER):]
    parts = rel.split("/")
    if not rel or rel.startswith("/") or any(p in ("", ".", "..") for p in parts) or "\\" in rel:
        return None
    return rel


def wanted(rel: str, subtrees: set) -> bool:
    """index.json always (it makes X a package); otherwise a file under a named subtree, or the
    `<subtree>.cs` of the single-file shorthand (`@X/Source/OneFile`). An empty subtree = all."""
    if rel == "index.json":
        return True
    for sub in subtrees:
        if not sub or rel == sub + ".cs" or rel.startswith(sub + "/"):
            return True
    return False


def stage_from_bundle(data: bytes, package: str, subtrees: set, out: Path) -> dict:
    """Write the wanted files of one bundle under out/package/. Returns {subtree: files written}."""
    hits = {sub: 0 for sub in subtrees}
    dest = out / package
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        for info in z.infolist():
            if info.is_dir() or not info.filename.startswith(CONTENT_FOLDER):
                continue
            rel = safe_relative(info.filename)
            if rel is None or not wanted(rel, subtrees):
                continue
            target = dest / rel
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(z.read(info))
            for sub in subtrees:
                if rel != "index.json" and (not sub or rel == sub + ".cs" or rel.startswith(sub + "/")):
                    hits[sub] += 1
    return hits


class LocalBundles:
    """The bundles of a seed already on disk (the gate's SEED_DIR)."""

    def __init__(self, directory: Path):
        self.directory = directory
        self._by_package = None

    def where(self) -> str:
        return str(self.directory)

    def find(self, package: str):
        if self._by_package is None:
            self._by_package = {}
            for b in sorted(self.directory.glob("*.zip")):
                pkg = bundle_package(b)
                if pkg:
                    self._by_package.setdefault(pkg.casefold(), b)
        hit = self._by_package.get(package.casefold())
        return (hit.read_bytes(), {"bundle": hit.name, "from": str(self.directory)}) if hit else None


class RegistryBundles:
    """Only the bundles needed, from each upstream's sealed publication on the registry — the same
    `prebuilt/<identity>/<source>` index the gate's seed reads, pinned by its generation."""

    def __init__(self, url: str, key: str, identity: str, upstreams: list, opener=None):
        self.url, self.key, self.identity, self.upstreams = url.rstrip("/"), key, identity, upstreams
        self.opener = opener or self._http
        self._indexes = {}

    def where(self) -> str:
        return f"{self.url} (identity {self.identity}, upstreams {' '.join(self.upstreams)})"

    @staticmethod
    def _http(url: str, headers: dict) -> tuple:
        delays = [15, 30, 60, 90]
        while True:
            req = urllib.request.Request(url, headers=headers)
            try:
                with urllib.request.urlopen(req, timeout=300) as r:
                    return r.status, r.read()
            except urllib.error.HTTPError as e:
                code, body = e.code, e.read()
            except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
                code, body = 0, str(e).encode()
            # Transient — a roll window, a reseal (503 + Retry-After), a gateway blip — waited out;
            # everything else is the registry's answer.
            if code in (0, 408, 429) or 500 <= code < 600:
                if delays:
                    d = delays.pop(0)
                    print(f"registry answered {code or 'no connection'} for {url} — re-asking in {d}s", file=sys.stderr)
                    time.sleep(d)
                    continue
            return code, body

    def _index(self, src: str):
        if src not in self._indexes:
            base = f"{self.url}/api/plugins/bundles/prebuilt/{self.identity}/{src}"
            code, body = self.opener(base, {"Authorization": f"Bearer {self.key}"})
            index = None
            if code == 200:
                try:
                    index = json.loads(body)
                except ValueError:
                    index = None
            if not isinstance(index, dict) or not isinstance(index.get("bundles"), list):
                raise Refused(f"::error::the '{src}' publication for identity {self.identity} is unreadable at "
                                 f"{base} (HTTP {code}) — cannot stage the upstream source this tree names")
            self._indexes[src] = (base, index)
        return self._indexes[src]

    def find(self, package: str):
        for src in self.upstreams:
            base, index = self._index(src)
            for name in index["bundles"]:
                if not isinstance(name, str) or Path(name).stem.casefold() != package.casefold():
                    continue
                headers = {"Authorization": f"Bearer {self.key}"}
                if index.get("generation"):
                    headers["If-Match"] = str(index["generation"])
                code, data = self.opener(f"{base}/{name}", headers)
                if code != 200:
                    raise Refused(f"::error::{base}/{name} answered HTTP {code} — the '{src}' publication lists "
                                     f"it but would not serve it (resealed mid-read? re-run)")
                if (bundle_package(data) or "").casefold() != package.casefold():
                    raise Refused(f"::error::{base}/{name} is not package {package}'s bundle "
                                     f"(its manifest names '{bundle_package(data)}')")
                return data, {"bundle": name, "from": f"{src}@{index.get('generation') or 'flat'}"}
        return None


def stage(root: Path, out: Path, bundles) -> int:
    specs = needed(root)
    if not specs:
        print("upstream sources: no NodeType names another repository's source — nothing to stage")
        return 0
    by_pkg = {}
    for pkg, spec in specs:
        by_pkg.setdefault(pkg, {}).setdefault(spec_target(spec)[1], []).append(spec)
    out.mkdir(parents=True, exist_ok=True)
    record, errors = {"staged": []}, []
    for pkg, subs in sorted(by_pkg.items()):
        if (out / pkg).exists():
            errors.append(f"{out / pkg} already exists — refusing to overwrite a tree folder with upstream source "
                          f"(specs: {', '.join(s for v in subs.values() for s in v)})")
            continue
        hit = bundles.find(pkg)
        if hit is None:
            errors.append(f"package `{pkg}` is in no bundle of {bundles.where()} — unresolved: "
                          + ", ".join(s for v in subs.values() for s in v)
                          + f". Declare `{pkg}` in the consumer's requires AND make sure its publication carries it "
                            "(a package merged upstream reaches the seal on the upstream's next publish-bake)")
            continue
        data, origin = hit
        hits = stage_from_bundle(data, pkg, set(subs), out)
        for sub, n in sorted(hits.items()):
            if n == 0:
                errors.append(f"bundle {origin['bundle']} ({origin['from']}) carries package `{pkg}` but nothing under "
                              f"`{pkg}/{sub}` — unresolved: {', '.join(subs[sub])}")
        files = sum(hits.values())
        record["staged"].append({"package": pkg, "subtrees": sorted(subs), **origin, "files": files})
        print(f"upstream sources: {pkg} — {files} file(s) under {', '.join(f'{pkg}/{s}' if s else pkg for s in sorted(subs))} "
              f"from {origin['bundle']} ({origin['from']}) → {out / pkg}")
    (out / RECORD).write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8")
    for e in errors:
        print(f"::error title=Unresolved cross-repository source::{e}")
    return 1 if errors else 0


# ── self-test ────────────────────────────────────────────────────────────────────────────────────

def _bundle(plugin: str, files: dict) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr(MANIFEST_ENTRY, json.dumps({"plugin": plugin, "assemblies": []}))
        for rel, text in files.items():
            z.writestr(CONTENT_FOLDER + rel, text)
    return buf.getvalue()


def _self_test() -> int:
    import contextlib
    import tempfile
    failures = []

    def check(label, ok):
        if not ok:
            failures.append(f"  {label}")

    process = _bundle("Process", {
        "index.json": "{}", "Transition.json": "{}", "Guide.md": "# g",
        "Source/ProcessModel.cs": "class R{}", "Source/ProcessAreas.cs": "class A{}",
        "Lib/One.cs": "class One{}", "Lib/Two.cs": "class Two{}", "Test/T.cs": "class T{}",
        "../escape.cs": "class E{}",
    })
    with tempfile.TemporaryDirectory() as tmp:
        base = Path(tmp)
        repo, seed = base / "repo", base / "seed"
        (repo / "Uw").mkdir(parents=True)
        (repo / "Uw" / "index.json").write_text(json.dumps({"content": {"requires": ["Process"]}}))
        (repo / "Uw" / "Sub.json").write_text(json.dumps({"nodeType": "NodeType", "content": {
            "$type": "NodeTypeDefinition",
            "sources": ["namespace:Source scope:subtree", "shared=@Uw/Source", "shared=@Process/Source",
                        "@Process/Lib/One"]}}))
        seed.mkdir()
        (seed / "process.zip").write_bytes(process)
        (seed / "store.zip").write_bytes(_bundle("Store", {"index.json": "{}"}))

        got = needed(repo)
        check(f"needed lists the foreign specs only, got {got}",
              got == [("Process", "@Process/Lib/One"), ("Process", "shared=@Process/Source")])

        out = base / "out"
        with contextlib.redirect_stdout(io.StringIO()):
            rc = stage(repo, out, LocalBundles(seed))
        staged = sorted(p.relative_to(out).as_posix() for p in out.rglob("*") if p.is_file())
        check(f"stage from a seed exits 0, got {rc}", rc == 0)
        check(f"stage writes index.json, the named subtree and the single file — nothing else, got {staged}",
              staged == [RECORD, "Process/Lib/One.cs", "Process/Source/ProcessAreas.cs",
                         "Process/Source/ProcessModel.cs", "Process/index.json"])
        check("a content entry escaping the package is never written", not (base / "escape.cs").exists()
              and not (out / "escape.cs").exists())
        rec = json.loads((out / RECORD).read_text())
        check(f"the record names the bundle it staged from, got {rec}",
              rec["staged"][0]["package"] == "Process" and rec["staged"][0]["bundle"] == "process.zip")

        # 🚨 RED, naming the spec: a package no bundle carries, and a subtree its bundle lacks.
        (repo / "Uw" / "Sub.json").write_text(json.dumps({"nodeType": "NodeType", "content": {
            "$type": "NodeTypeDefinition", "sources": ["shared=@Process/Missing", "shared=@Crm/Source"]}}))
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            rc = stage(repo, base / "out2", LocalBundles(seed))
        text = buf.getvalue()
        check(f"an unresolvable spec is RED, got {rc}", rc == 1)
        check("the RED names the package no bundle carries and its spec",
              "`Crm` is in no bundle" in text and "shared=@Crm/Source" in text)
        check("the RED names the subtree the bundle lacks and its spec",
              "Process/Missing" in text and "shared=@Process/Missing" in text)

        # The own tree is never shadowed: X that is a top-level folder is not foreign…
        (repo / "Process").mkdir()
        check("a package of the own tree is not foreign", needed(repo) == [("Crm", "shared=@Crm/Source")])
        (repo / "Process").rmdir()
        # …and stage refuses to write into an existing folder.
        (base / "out3" / "Process").mkdir(parents=True)
        (repo / "Uw" / "Sub.json").write_text(json.dumps({"nodeType": "NodeType", "content": {
            "$type": "NodeTypeDefinition", "sources": ["shared=@Process/Source"]}}))
        with contextlib.redirect_stdout(io.StringIO()):
            rc = stage(repo, base / "out3", LocalBundles(seed))
        check(f"stage refuses to overwrite an existing folder, got {rc}", rc == 1)

        # The registry form: the index, the generation pin, and only the bundle it needs.
        asked = []

        def opener(url, headers):
            asked.append((url, headers.get("If-Match")))
            if url.endswith("/prebuilt/c004e001/plugins"):
                return 200, json.dumps({"bundles": ["Store.zip", "Process.zip"], "generation": "g7"}).encode()
            if url.endswith("/plugins/Process.zip"):
                return 200, process
            return 404, b""

        reg = RegistryBundles("https://r.example/", "k", "c004e001", ["plugins"], opener=opener)
        with contextlib.redirect_stdout(io.StringIO()):
            rc = stage(repo, base / "out4", reg)
        check(f"stage from the registry exits 0, got {rc}", rc == 0)
        check(f"the registry form fetches the index and ONLY the needed bundle, pinned, got {asked}",
              asked == [("https://r.example/api/plugins/bundles/prebuilt/c004e001/plugins", None),
                        ("https://r.example/api/plugins/bundles/prebuilt/c004e001/plugins/Process.zip", "g7")])
        check("the registry-staged source is on disk",
              (base / "out4" / "Process" / "Source" / "ProcessModel.cs").is_file())

        # An unreadable publication is REFUSED (exit 3 in main), never read as "not carried".
        dead = RegistryBundles("https://r.example", "k", "c004e001", ["plugins"], opener=lambda u, h: (404, b""))
        try:
            with contextlib.redirect_stdout(io.StringIO()):
                stage(repo, base / "out6", dead)
            check("an unreadable publication must be refused", False)
        except Refused as e:
            check(f"the refusal names the publication, got {e}", "prebuilt/c004e001/plugins" in str(e))

        # Nothing foreign: exit 0, no record needed.
        (repo / "Uw" / "Sub.json").write_text(json.dumps({"nodeType": "NodeType", "content": {
            "$type": "NodeTypeDefinition", "sources": ["shared=@Uw/Source"]}}))
        with contextlib.redirect_stdout(io.StringIO()):
            rc = stage(repo, base / "out5", LocalBundles(seed))
        check(f"a tree naming no foreign source stages nothing and exits 0, got {rc}",
              rc == 0 and not (base / "out5").exists())

    if failures:
        print("✗ upstream-sources self-test FAILED:\n" + "\n".join(failures))
        return 1
    print("✓ upstream-sources: the foreign `@X/…` specs are found (the own tree never counts); a seed on disk and "
          "the registry's sealed publication (index + generation-pinned bundle, only the one needed) each stage "
          "index.json + exactly the named subtree / single file; an escaping entry is never written; a package "
          "in no bundle, a subtree its bundle lacks and an existing target folder are each RED naming the spec; an "
          "unreadable publication is REFUSED, never read as 'not carried'")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    ap.add_argument("command", nargs="?", choices=["needed", "stage"])
    ap.add_argument("--repo")
    ap.add_argument("--out")
    ap.add_argument("--bundles", help="a directory of bundles already on disk (the gate's seed)")
    ap.add_argument("--registry-url")
    ap.add_argument("--identity")
    ap.add_argument("--upstreams", help="space-separated upstream sources, in precedence order")
    ap.add_argument("--self-test", action="store_true")
    a = ap.parse_args()
    if a.self_test:
        return _self_test()
    if not a.command or not a.repo:
        ap.error("a command and --repo are required")
    root = Path(a.repo)
    if a.command == "needed":
        for pkg, spec in needed(root):
            print(f"{pkg}\t{spec}")
        return 0
    if not a.out:
        ap.error("stage needs --out")
    if a.bundles:
        source = LocalBundles(Path(a.bundles))
    elif a.registry_url and a.identity and a.upstreams:
        key = os.environ.get("REGISTRY_KEY", "")
        if not key:
            print("::error::stage from the registry needs $REGISTRY_KEY (the lane's registry-key secret)")
            return 2
        source = RegistryBundles(a.registry_url, key, a.identity, a.upstreams.split())
    else:
        ap.error("stage needs --bundles, or --registry-url + --identity + --upstreams")
    try:
        return stage(root, Path(a.out), source)
    except Refused as e:
        print(str(e))
        return EXIT_REFUSED


if __name__ == "__main__":
    sys.exit(main())
