#!/usr/bin/env python3
"""module-builder-inputs.py — one hash over WHAT A MODULE BUNDLE IS BUILT WITH (MeshWeaver.Plugins#7184).

    python3 module-builder-inputs.py --platform <core checkout> --repo <module repository>
    python3 module-builder-inputs.py --self-test

WHY. A package's version is derived from its own sources plus the inputs its repository declares
(`builderInputs`, gen-manifests.py). The module BUILDER lives in core, in no caller's tree, so a change
to it moves no version: measured 2026-11-24, a corrected builder re-published a bundle with 40 static
assets instead of 0 under the SAME version, and nothing in the bundle said why the two differed. The
pack lane states this hash in every bundle's manifest (`builderInputs`), so two bundles of one version
can be compared by what built them. It is a RECORD: nothing refuses or lands on it.

THE HASH = sha256 over the canonical JSON of
  recipe      module-build-key.py's RECIPE_VERSION (the lane's own packing recipe);
  platform    {path → tree hash} of BUILDER_PATHS in the platform checkout the packer was built from;
  repository  {path → tree/file hash} of the `builderInputs` the module repository declares.
A path that is absent hashes as null: absence is an input too, and a checkout older or newer than this
script must still get an answer. The self-test asserts BUILDER_PATHS against core's own tree.

NOT COVERED, on purpose: the platform IMAGE (it moves with every platform build; `frameworkMvid` states
it), what the builder itself references outside BUILDER_PATHS, and the .NET SDK a build extension is
published with. So an equal hash does not promise equal bytes, and BUILDER_PATHS are whole directories,
so an unequal one does not prove different bytes.

Prints the hash on stdout, its inputs on stderr.
"""
from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import sys
import tempfile
from pathlib import Path

# The builder (`build-project`, with the shelf and build-extension seams) and the packer.
BUILDER_PATHS = (
    "src/MeshWeaver.Plugin.Build",
    "src/MeshWeaver.Plugin.Packaging",
    "tools/MeshWeaver.PluginTester",
    "tools/MeshWeaver.PluginTester.Extensibility",
)
CONFIG = "scripts/gen-manifests.config.json"


def _load_key():
    """module-build-key.py beside this file: its tree hash and its recipe, loaded so the two cannot drift."""
    path = Path(__file__).resolve().with_name("module-build-key.py")
    spec = importlib.util.spec_from_file_location("module_build_key", path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


KEY = _load_key()


def path_hash(root: Path, rel: str) -> str | None:
    path = root / rel
    if path.is_dir():
        return KEY.tree_hash(root, rel)
    return KEY.file_hash(path) if path.is_file() else None


def declared(repo: Path) -> list[str]:
    """The repository's `builderInputs`; [] when it declares none. A malformed config raises (gen-manifests refuses it too)."""
    path = repo / CONFIG
    if not path.is_file():
        return []
    config = json.loads(path.read_text(encoding="utf-8"))
    inputs = config.get("builderInputs", []) if isinstance(config, dict) else None
    if not isinstance(inputs, list) or not all(isinstance(x, str) and x.strip() for x in inputs):
        raise ValueError(f"{path}: \"builderInputs\" must be a list of paths")
    return sorted({Path(x).as_posix() for x in inputs})   # one spelling per path, as gen-manifests reads them


def compute(platform: Path, repo: Path) -> tuple[str, dict]:
    inputs = {
        "recipe": KEY.RECIPE_VERSION,
        "platform": {p: path_hash(platform, p) for p in BUILDER_PATHS},
        "repository": {p: path_hash(repo, p) for p in declared(repo)},
    }
    # Every builder path absent is not an old checkout but the wrong directory: a hash of nothing would look like a statement.
    if not any(inputs["platform"].values()):
        raise ValueError(f"{platform} carries none of {', '.join(BUILDER_PATHS)} — it is not a core checkout")
    canonical = json.dumps(inputs, sort_keys=True, separators=(",", ":"))
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest(), inputs


def self_test() -> int:
    failures: list[str] = []

    def check(what: str, ok: bool) -> None:
        if not ok:
            failures.append(what)

    core = Path(__file__).resolve().parents[2]
    if (core / "src").is_dir():     # the pack lane checks out .github/scripts alone; core's own CI has the tree
        for p in BUILDER_PATHS:
            check(f"BUILDER_PATHS names {p}, which is not in core's tree — follow the rename", (core / p).is_dir())

    with tempfile.TemporaryDirectory() as t:
        platform, repo = Path(t) / "core", Path(t) / "repo"
        for p in BUILDER_PATHS:
            (platform / p).mkdir(parents=True)
            (platform / p / "A.cs").write_text("a")
        (repo / "src/Shelf").mkdir(parents=True)
        (repo / "src/Shelf/Shelf.csproj").write_text("1")
        (repo / "src/Module").mkdir()
        (repo / "src/Module/M.cs").write_text("1")
        (repo / "scripts").mkdir()
        (repo / CONFIG).write_text(json.dumps({"builderInputs": ["src/Shelf"]}))
        first = compute(platform, repo)[0]
        check("the same inputs must give the same hash", compute(platform, repo)[0] == first)

        (platform / "src/Other").mkdir()
        (platform / "src/Other/B.cs").write_text("b")
        (repo / "src/Module/M.cs").write_text("2")
        check("NEGATIVE CONTROL: core code outside the builder, or a module's own source, must not move the hash",
              compute(platform, repo)[0] == first)

        for p in BUILDER_PATHS:
            (platform / p / "A.cs").write_text("changed")
            check(f"a changed builder ({p}) must move the hash", compute(platform, repo)[0] != first)
            (platform / p / "A.cs").write_text("a")
        (repo / "src/Shelf/Shelf.csproj").write_text("2")
        check("a changed declared input must move the hash", compute(platform, repo)[0] != first)
        (repo / "src/Shelf/Shelf.csproj").write_text("1")
        check("the hash must return with its inputs", compute(platform, repo)[0] == first)

        (repo / CONFIG).write_text(json.dumps({"builderInputs": ["./src//Shelf", "src/Shelf"]}))
        check("another spelling of the same declared path must not move the hash", compute(platform, repo)[0] == first)

        (repo / CONFIG).unlink()
        check("a repository that declares nothing still gets a hash", len(compute(platform, repo)[0]) == 64)
        for what, args in (("a directory that is no core checkout", (repo, repo)),):
            try:
                compute(*args)
                check(f"{what} must be refused", False)
            except ValueError:
                pass
        (repo / CONFIG).write_text(json.dumps({"builderInputs": "src/Shelf"}))
        try:
            compute(platform, repo)
            check("a builderInputs that is not a list must be refused", False)
        except ValueError:
            pass

    for f in failures:
        print(f"::error::module-builder-inputs self-test: {f}")
    if not failures:
        print("✓ module-builder-inputs self-test: the builder and the declared inputs move the hash, nothing else does")
    return 1 if failures else 0


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--platform", type=Path)
    ap.add_argument("--repo", type=Path)
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args(argv)
    if args.self_test:
        return self_test()
    if args.platform is None or args.repo is None:
        ap.error("--platform and --repo are required")
    try:
        digest, inputs = compute(args.platform, args.repo)
    except (OSError, ValueError) as error:
        print(f"::error::the module builder's inputs cannot be hashed: {error}", file=sys.stderr)
        return 1
    print(json.dumps(inputs, indent=2, sort_keys=True), file=sys.stderr)
    print(digest)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
