#!/usr/bin/env python3
"""The THREE Azure-direct readers of a sealed publication, against a share that HAS a generation.

🚨 WHY THIS HARNESS EXISTS (MeshWeaver#3461, phase 3). Phase 1 routed every reader the PORTAL IMAGE
carries through `ShippedPrebuiltBundles.PublicationDirectoryOf`. THREE readers are not in that image
and were therefore not covered: `compose-sealed-modules.sh` on its `--storage-target` (OIDC
fallback) path, `node-repo-gate.yml`'s `seed` step `download-batch`, and — found on 2026-09-14, after
this file had said "two" for a week — `check-release-availability.sh`, the upstream gate every
publishing repo runs. All three composed their paths under the bare
`prebuilt-bundles/<identity>/<source>/` prefix.

That was harmless only while nothing wrote a generation. Since #3461 phase 4 the lane's
`publication-layout` defaults to `generation`, so EVERY prefix carries a pointer from its next
publication on: an unfixed reader here would be left on the flat compatibility copy while every
pointer-following reader has moved on — and at phase 5, when the flat copy is dropped, it would
break outright. `SealedPublicationGenerations.md` names both by name as a PRECONDITION on flipping any
prefix, and NOTHING executed either of their Azure paths before this file: `test-sealed-module-
compose.py` runs the script with `--registry-url` only, and its gate case runs the `seed` step with
`TARGETS=""`, so the whole `download-batch` block was dead to every harness in the repository.

🚨 And MeshWeaver#4172 turned this from tidiness into load-bearing: a downstream publication now
seals only its OWN modules, so an upstream's module bytes are reachable through the upstream's own
seal and nowhere else. There is no downstream copy left to fall back on.

THE DISCRIMINATING FIXTURE, the same trick `bake-scope.sh --self-test` uses: the flat copy and the
generation `_current` names hold files with the SAME NAMES and DIFFERENT BYTES. A reader that
ignores the pointer composes the flat bytes; one that resolves it composes the generation's. The
verdict is which bytes landed, so neither case can pass by accident.

    python3 .github/scripts/test-publication-pointer-readers.py
"""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

try:
    import yaml
except ImportError:  # pragma: no cover — the CI step installs PyYAML
    print("::error::test-publication-pointer-readers.py needs PyYAML to EXTRACT the gate's seed "
          "step (pip install pyyaml). Refusing rather than skipping: a harness that quietly tests "
          "less renders the same green tick as one that tests the lane.")
    raise SystemExit(1) from None

HERE = Path(__file__).resolve().parent
COMPOSE = HERE / "compose-sealed-modules.sh"
PRIME = HERE / "prime-storage-token.sh"
AVAILABILITY = HERE / "check-release-availability.sh"
GATE = HERE.parent / "workflows" / "node-repo-gate.yml"
SEED_STEP_ID = "seed"

IDENTITY = "s0123456789abcdef0123456789abcdef"
SOURCE = "plugins"
ACCOUNT = "acct"
SHARE = "share"
GENERATION = "Systemorph-MeshWeaver-4242-1"
MODULE = "ai.module.nupkg"
BUNDLE = "Store.zip"
OTHER_SOURCE = "education"
OTHER_MODULE = "maps.module.nupkg"
OTHER_FLAT_BYTES = "EDUCATION-FLAT-BYTES"

FLAT_BYTES = "FLAT-COPY-BYTES"
GEN_BYTES = "GENERATION-BYTES"

# A stub `az` whose remote is a directory tree: <root>/<account>/<share>/<path>. Modelled on the
# one in bake-scope.sh --self-test, plus the `file download-batch` verb the gate's seed uses.
#
# 🚨 The batch RECURSES and FLATTENS, exactly as the real CLI does. That is not decoration: it is
# the property that makes reading a prefix holding generations a MIX, and the reason the gate
# refuses an unfollowed pointer rather than taking the reader's fall-back there.
STUB_AZ = r"""#!/usr/bin/env bash
group="$2"
if [ -n "${MOCK_AZ_STATE:-}" ]; then
  echo call >> "$MOCK_AZ_STATE/calls"
  # A blip: the first N calls fail with no answer.
  if [ "$(wc -l < "$MOCK_AZ_STATE/calls")" -le "${MOCK_AZ_BLIPS:-0}" ]; then echo "Connection reset by peer" >&2; exit 1; fi
  # The CLI's own behaviour: a storage token is taken once and cached; the login assertion that
  # buys it expires (the case writes `expired`).
  if [ ! -f "$MOCK_AZ_STATE/token" ]; then
    if [ -f "$MOCK_AZ_STATE/expired" ]; then
      echo "ERROR: AADSTS700024: Client assertion is not within its valid time range." >&2; exit 1
    fi
    touch "$MOCK_AZ_STATE/token"
  fi
fi
verb=""
for a in "$@"; do case "$a" in exists|download-batch|download|list|show) verb="$a"; break;; esac; done
account=""; share=""; path=""; dest=""; name=""; source=""; destination=""; pattern=""
while [ $# -gt 0 ]; do
  case "$1" in
    --account-name) account="$2"; shift 2;;
    --share-name)   share="$2";   shift 2;;
    --path)         path="$2";    shift 2;;
    --dest)         dest="$2";    shift 2;;
    --name)         name="$2";    shift 2;;
    --source)       source="$2";  shift 2;;
    --destination)  destination="$2"; shift 2;;
    --pattern)      pattern="$2"; shift 2;;
    *) shift;;
  esac
done
file="$MOCK_AZ_ROOT/$account/$share/$path"
dir="$MOCK_AZ_ROOT/$account/$share/$name"
case "$group/$verb" in
  directory/exists) { [ -d "$dir" ] && echo true; } || echo false;;
  directory/list)
    # Only the one --query the reader issues: [?type=='dir'].name, -o tsv.
    [ -d "$dir" ] || exit 1
    find "$dir" -mindepth 1 -maxdepth 1 -type d -exec basename {} \;
    ;;
  file/exists)      { [ -f "$file" ] && echo true; } || echo false;;
  file/download)    [ -f "$file" ] || exit 1; mkdir -p "$(dirname "$dest")"; cp "$file" "$dest";;
  file/show)
    # Only the one --query the seed issues: properties.etag, -o tsv. The ETag is a sidecar
    # `<file>.etag` when a case wrote one (a reseal re-uploads the sentinel → a new ETag).
    [ -f "$file" ] || exit 3
    if [ -f "$file.etag" ]; then cat "$file.etag"; else echo '"0x8DC0000000000001"'; fi
    ;;
  file/download-batch)
    # --source is "<share>/<dir>", and the tree already starts at <root>/<account>/<share>.
    # A case may RESEAL the publication while the batch runs (MOCK_AZ_DURING_BATCH, a script).
    if [ -n "${MOCK_AZ_DURING_BATCH:-}" ]; then bash "$MOCK_AZ_DURING_BATCH"; fi
    src="$MOCK_AZ_ROOT/$account/$source"
    [ -d "$src" ] || exit 1
    mkdir -p "$destination"
    find "$src" -type f -name "${pattern:-*}" -exec cp {} "$destination"/ \;
    ;;
  *) echo "stub-az: unmodelled '$group $verb' — teach the stub rather than letting the script fall back" >&2; exit 64;;
esac
"""


def stage(root: Path, *, pointer: str | None, generation: bool = True,
          source: str = SOURCE, gen_name: str = GENERATION,
          flat: str = FLAT_BYTES, gen: str = GEN_BYTES, flat_copy: bool = True) -> None:
    """One publication prefix: a flat copy, and optionally a generation with the same names and
    different bytes.

    🚨 `generation` is a SEPARATE knob from `pointer`, and conflating them would have made the
    no-pointer control meaningless: with a generation present and no pointer, the gate's recursive
    batch flattens BOTH publications and which one wins is `find` order — a control that passes by
    coincidence. The true flat layout is what every prefix on every share is today: a flat copy and
    no generation at all.

    `flat_copy=False` is the PHASE-5 prefix (#3461): a generation publication has disposed of the
    flat compatibility copy, so the prefix holds the pointer and its generations and nothing else.
    """
    prefix = root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / source
    staged = [(prefix, flat)] if flat_copy else []
    if generation:
        staged.append((prefix / gen_name, gen))
    for directory, payload in staged:
        (directory / "modules").mkdir(parents=True, exist_ok=True)
        (directory / "_complete").write_text(f"{BUNDLE}\n", encoding="utf-8")
        (directory / "source-commit.txt").write_text("4b97be19\n", encoding="utf-8")
        (directory / "repository.txt").write_text("Systemorph/MeshWeaver.Plugins\n", encoding="utf-8")
        (directory / BUNDLE).write_text(payload, encoding="utf-8")
        module = MODULE if source == SOURCE else OTHER_MODULE
        (directory / "modules" / "_index").write_text(f"{module}\n", encoding="utf-8")
        (directory / "modules" / module).write_text(payload, encoding="utf-8")
    # 🚨 One bundle the FLAT copy carries and the generation does not. Same-named files silently
    # OVERWRITE each other when a recursive batch flattens them, so a mix of two publications can
    # be invisible to a count as well as to a reader — this asymmetric name is what makes the union
    # COUNTABLE, and it is the shape a real supersession has (a publication that dropped a bundle).
    if flat_copy:
        (prefix / "Legacy.zip").write_text(flat, encoding="utf-8")
    prefix.mkdir(parents=True, exist_ok=True)
    if pointer is not None:
        (prefix / "_current").write_text(pointer + "\n", encoding="utf-8")


def environment(workdir: Path, root: Path) -> dict[str, str]:
    binary = workdir / "bin"
    binary.mkdir(parents=True, exist_ok=True)
    az = binary / "az"
    az.write_text(STUB_AZ, encoding="utf-8")
    az.chmod(0o755)
    env = dict(os.environ)
    env["PATH"] = f"{binary}:{env['PATH']}"
    env["MOCK_AZ_ROOT"] = str(root)
    return env


def run_compose(workdir: Path, root: Path, *, upstreams: str = SOURCE, packages: str = "AI",
                generations: str | None = None) -> tuple[subprocess.CompletedProcess[str], Path]:
    out = workdir / "ext"
    out.mkdir(parents=True, exist_ok=True)
    argv = [str(COMPOSE), "--identity", IDENTITY, "--packages", packages,
            "--upstreams", upstreams, "--out", str(out),
            "--storage-target", f"{ACCOUNT}/{SHARE}"]
    if generations is not None:
        argv += ["--generations", generations]
    proc = subprocess.run(argv, capture_output=True, text=True, timeout=180, check=False,
                          env=environment(workdir, root))
    return proc, out / MODULE


def run_compose_bundles(workdir: Path, root: Path, *, packages: str = "*",
                        ) -> tuple[subprocess.CompletedProcess[str], Path]:
    """compose-sealed-modules.sh with --bundles-out: the combo gate's sealed-bundle fetch."""
    out = workdir / "ext"
    bundles = workdir / "bundles"
    out.mkdir(parents=True, exist_ok=True)
    argv = [str(COMPOSE), "--identity", IDENTITY, "--packages", packages,
            "--upstreams", SOURCE, "--out", str(out),
            "--storage-target", f"{ACCOUNT}/{SHARE}", "--bundles-out", str(bundles)]
    proc = subprocess.run(argv, capture_output=True, text=True, timeout=180, check=False,
                          env=environment(workdir, root))
    return proc, bundles


def run_prime(workdir: Path, root: Path) -> subprocess.CompletedProcess[str]:
    """prime-storage-token.sh, as the combo's verify job runs it right after the login."""
    return subprocess.run(["bash", str(PRIME), f"{ACCOUNT}/{SHARE}"], capture_output=True, text=True,
                          timeout=180, check=False, env=environment(workdir, root))


def run_availability(workdir: Path, root: Path, *, sources: str = SOURCE,
                     provenance: Path | None = None) -> subprocess.CompletedProcess[str]:
    """The upstream gate every publishing repo runs, asked about ONE identity.

    🚨 It is the THIRD Azure-direct reader of this prefix, and until #4341's follow-up the page and
    this harness both said there were two. It probes a sentinel rather than composing bytes, so its
    discriminating fixture is the opposite of the other two readers': same NAME in both places is
    no good — what tells a resolving reader from a non-resolving one is a prefix whose own sentinel
    is ABSENT while the pointed-at generation's is present.
    """
    workdir.mkdir(parents=True, exist_ok=True)
    env = environment(workdir, root)
    env.update(BAKE_PUBLISH_TARGETS=f"{ACCOUNT}/{SHARE}")
    env.pop("GITHUB_STEP_SUMMARY", None)
    env.pop("SOURCE_PROVENANCE_DIR", None)
    if provenance is not None:
        env["SOURCE_PROVENANCE_DIR"] = str(provenance)
    return subprocess.run(
        [str(AVAILABILITY), "--identity", IDENTITY, *sources.split()],
        capture_output=True, text=True, timeout=180, check=False, env=env)


def seed_step() -> str:
    """The gate's `seed` step, EXTRACTED by its `id:` — never copied.

    Fails RED rather than skipping when the step is gone, has grown an expression this harness
    cannot supply, or has stopped issuing the `download-batch` this case exists to exercise.
    """
    if not GATE.is_file():
        raise SystemExit(f"FAIL: {GATE} is missing — this harness runs the REAL lane, never a copy.")
    workflow = yaml.safe_load(GATE.read_text(encoding="utf-8"))
    for job in (workflow.get("jobs") or {}).values():
        for step in job.get("steps") or []:
            if step.get("id") != SEED_STEP_ID:
                continue
            run = step["run"]
            if re.search(r"\$\{\{", run):
                raise SystemExit(
                    f"FAIL: the '{SEED_STEP_ID}' step now carries a workflow expression this "
                    "harness cannot supply — teach it, never skip it.")
            if "download-batch" not in run:
                raise SystemExit(
                    f"FAIL: the '{SEED_STEP_ID}' step no longer issues the `download-batch` this "
                    "harness drives — it would pass having exercised nothing.")
            return run
    raise SystemExit(f"FAIL: no step with id '{SEED_STEP_ID}' in {GATE}.")


def run_seed(workdir: Path, root: Path, body: str, *, upstreams: str = SOURCE,
             platform: dict[str, str] | None = None,
             ) -> tuple[subprocess.CompletedProcess[str], Path]:
    workdir.mkdir(parents=True, exist_ok=True)
    script = workdir / "seed.sh"
    script.write_text(body, encoding="utf-8")
    runner_temp = workdir / "runner-temp"
    runner_temp.mkdir(parents=True, exist_ok=True)
    # The step before the seed (`publication-platform`, MeshWeaver#7337) fetched this script and
    # decided the host; the seed re-checks every publication it reads against that decision.
    shutil.copy(PUBLICATION_PLATFORM, runner_temp / "publication-platform.py")
    env = environment(workdir, root)
    env.update(
        UPSTREAMS=upstreams, IDENTITY=IDENTITY, TARGETS=f"{ACCOUNT}/{SHARE}",
        REGISTRY_URL="", REGISTRY_KEY="",
        RUNNER_TEMP=str(runner_temp), GITHUB_OUTPUT=str(runner_temp / "outputs"),
        GITHUB_ENV=str(runner_temp / "github-env"),
        EXPECTED_IDENTITY="", PLATFORM_MODE="legacy", RECORDED_SOURCES="",
        COMPOSED_SET="", COMPOSED_TESTER="", COMPOSED_PORTAL="")
    env.update(platform or {})
    proc = subprocess.run(["bash", str(script)], capture_output=True, text=True,
                          timeout=180, check=False, env=env)
    return proc, runner_temp / "upstream-seed" / BUNDLE


PUBLICATION_PLATFORM = Path(__file__).resolve().parent / "publication-platform.py"

FAILURES: list[str] = []
EXECUTED: list[str] = []


def check(case: str, condition: bool, why: str,
          proc: subprocess.CompletedProcess[str] | None = None) -> None:
    # 🚨 COUNTED, never asserted from a literal. The success line used to carry a hand-written
    # number, and a hand-written number is a claim about the harness rather than a reading of it —
    # it said 13 while 12 cases ran. A count that cannot drift from what executed is the only kind
    # worth printing beside a green tick.
    EXECUTED.append(case)
    if condition:
        print(f"  OK   {case}")
        return
    FAILURES.append(case)
    print(f"  FAIL {case}: {why}")
    if proc is not None:
        print(f"    exit={proc.returncode}\n    stdout:\n{proc.stdout}\n    stderr:\n{proc.stderr}")


def read(path: Path) -> str:
    try:
        return path.read_text(encoding="utf-8")
    except OSError as error:
        return f"<unreadable: {error}>"


def main() -> int:
    body = seed_step()

    with tempfile.TemporaryDirectory() as temporary:
        base = Path(temporary)

        # ── 1. THE PROPERTY: a pointed-at generation is what both readers read ────────────
        print("a prefix whose _current names a generation:")
        root = base / "pointed" / "remote"
        stage(root, pointer=GENERATION)

        proc, module = run_compose(base / "pointed" / "compose", root)
        check("compose-sealed-modules.sh --storage-target composes the GENERATION's module bytes",
              proc.returncode == 0 and read(module) == GEN_BYTES,
              f"composed {read(module)!r}, wanted {GEN_BYTES!r}. A reader that ignores the pointer "
              "takes the flat compatibility copy — which at phase 4 is a DIFFERENT publication and "
              "at phase 5 is not there at all", proc)

        proc, bundle = run_seed(base / "pointed" / "seed", root, body)
        check("node-repo-gate's seed download-batch seeds the GENERATION's bundle bytes",
              proc.returncode == 0 and read(bundle) == GEN_BYTES,
              f"seeded {read(bundle)!r}, wanted {GEN_BYTES!r}", proc)
        seeded = sorted(p.name for p in bundle.parent.glob("*.zip")) if bundle.parent.is_dir() else []
        check("…and it did NOT also flatten the flat copy's bundles into the same seed directory",
              proc.returncode == 0 and seeded == [BUNDLE],
              f"the seed holds {seeded}, wanted exactly ['{BUNDLE}']. `download-batch` recurses and "
              "the CLI flattens, so a prefix read flat lands EVERY generation's *.zip in one "
              "directory — and same-named files overwrite each other, so the mix is invisible to "
              "the step's own count as well as to the compiler", proc)

        # ── 2. THE CONTROL: no pointer ⇒ byte-identical to the flat behaviour ─────────────
        print("the same prefix with NO pointer (today's layout, and the one that must not change):")
        root = base / "flat" / "remote"
        stage(root, pointer=None, generation=False)

        proc, module = run_compose(base / "flat" / "compose", root)
        check("compose-sealed-modules.sh reads the prefix itself when there is no pointer",
              proc.returncode == 0 and read(module) == FLAT_BYTES,
              f"composed {read(module)!r}, wanted {FLAT_BYTES!r}. Resolution is opt-in BY THE "
              "WRITER; a reader that needed a pointer would break every prefix in the fleet", proc)

        proc, bundle = run_seed(base / "flat" / "seed", root, body)
        check("the gate's seed reads the prefix itself when there is no pointer",
              proc.returncode == 0 and read(bundle) == FLAT_BYTES,
              f"seeded {read(bundle)!r}, wanted {FLAT_BYTES!r}", proc)

        # ── 3. A DANGLING pointer: the reader contract falls back; the BATCH may not ──────
        print("a pointer naming a generation that is not on the share:")
        root = base / "dangling" / "remote"
        stage(root, pointer="Systemorph-MeshWeaver-9999-1", generation=False)

        proc, module = run_compose(base / "dangling" / "compose", root)
        check("compose-sealed-modules.sh falls back to the prefix, exactly as the reader contract says",
              proc.returncode == 0 and read(module) == FLAT_BYTES,
              f"composed {read(module)!r}, wanted {FLAT_BYTES!r}", proc)
        check("…and it names the dangling pointer instead of falling back in silence",
              "is not on the share" in proc.stdout + proc.stderr,
              "a silent fallback is indistinguishable from a resolution", proc)

        proc, bundle = run_seed(base / "dangling" / "seed", root, body)
        check("the gate's seed takes the SAME fall-back when nothing else is under the prefix",
              proc.returncode == 0 and read(bundle) == FLAT_BYTES,
              f"seeded {read(bundle)!r}, wanted {FLAT_BYTES!r}. A dangling pointer over a prefix "
              "that holds no generation is the ordinary fall-back — refusing here would red every "
              "gate over a swept-away pointer for no safety gained", proc)

        # ── 4. THE ORPHAN: a generation on the share with NO pointer ──────────────────────
        # A generation publish seals its directory and THEN moves the pointer, so a failed or
        # interrupted pointer upload leaves exactly this. The pointer file says nothing, and a
        # reader that asked only about `_current` would flatten both publications.
        print("a generation on the share with NO pointer at all (an interrupted pointer move):")
        root = base / "orphan" / "remote"
        stage(root, pointer=None)

        proc, module = run_compose(base / "orphan" / "compose", root)
        check("compose-sealed-modules.sh reads the flat copy — a POINT read of a prefix is safe",
              proc.returncode == 0 and read(module) == FLAT_BYTES,
              f"composed {read(module)!r}, wanted {FLAT_BYTES!r}", proc)

        proc, _ = run_seed(base / "orphan" / "seed", root, body)
        check("the gate's seed REFUSES, because its BATCH would flatten both publications",
              proc.returncode != 0 and "3461" in proc.stdout + proc.stderr,
              "the condition has to be a property of the BYTES, not of the pointer file: checking "
              "only `_current` misses the orphan entirely, and the recursive batch then lands two "
              "publications' *.zip in one seed directory where same-named files overwrite each "
              "other — invisible to the step's own count", proc)

        # ── 5. ONE PUBLICATION PER GATE: the seed's generation reaches the composition ────
        print("the generation the seed read is what the module composition uses:")
        root = base / "carried" / "remote"
        stage(root, pointer=GENERATION)
        work = base / "carried" / "seed"
        proc, bundle = run_seed(work, root, body)
        check("the seed exports the generation it read",
              proc.returncode == 0
              and f"SEED_GENERATIONS={SOURCE}={GENERATION}"
              in read(work / "runner-temp" / "github-env"),
              "without it the composition resolves the pointer a SECOND time, so a pointer that "
              "advances between the two steps hands one gate one generation's bundles and "
              f"another's module bytes. GITHUB_ENV held: {read(work / 'runner-temp' / 'github-env')!r}",
              proc)

        # …and the script honours it even when the pointer has since moved elsewhere.
        moved = base / "carried" / "remote" / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE
        (moved / "_current").write_text("Systemorph-MeshWeaver-9999-1\n", encoding="utf-8")
        proc, module = run_compose(base / "carried" / "compose", root,
                                   generations=f"{SOURCE}={GENERATION}")
        check("…and --generations wins over a pointer that has moved since",
              proc.returncode == 0 and read(module) == GEN_BYTES,
              f"composed {read(module)!r}, wanted {GEN_BYTES!r}. A caller that has already resolved "
              "the publication is stating a fact; re-resolving it would be the cross-step mix", proc)

        # ── 6. TWO UPSTREAMS, and the pin is PER SOURCE ───────────────────────────────────
        # 🚨 `upstream-seed` is a LIST. One scalar generation would be applied to every upstream,
        # so a gate for `plugins education` would read education's modules out of a directory named
        # after plugins' generation — and a flat source following a generation source would inherit
        # the previous one's value. The fixture makes the two sources' generation names DIFFERENT
        # and the second one FLAT, so a scalar cannot produce this result by any route.
        print("two upstreams, one on a generation and one flat:")
        root = base / "two" / "remote"
        stage(root, pointer=GENERATION)
        stage(root, pointer=None, generation=False, source=OTHER_SOURCE,
              flat=OTHER_FLAT_BYTES, gen=OTHER_FLAT_BYTES)
        work = base / "two" / "seed"
        proc, _ = run_seed(work, root, body, upstreams=f"{SOURCE} {OTHER_SOURCE}")
        exported = read(work / "runner-temp" / "github-env")
        check("the seed exports ONE entry per source, and only for the source that has a generation",
              proc.returncode == 0
              and f"SEED_GENERATIONS={SOURCE}={GENERATION}" in exported
              and f"{OTHER_SOURCE}=" not in exported,
              "a scalar export applies one source's generation to every upstream, and leaves a "
              f"flat source carrying the previous one's value. GITHUB_ENV held: {exported!r}", proc)

        proc, module = run_compose(base / "two" / "compose", root,
                                   upstreams=f"{SOURCE} {OTHER_SOURCE}", packages="Maps",
                                   generations=f"{SOURCE}={GENERATION}")
        maps = module.parent / OTHER_MODULE
        check("…and the FLAT upstream's module is read from its own prefix, not from that generation",
              proc.returncode == 0 and read(maps) == OTHER_FLAT_BYTES,
              f"composed {read(maps)!r}, wanted {OTHER_FLAT_BYTES!r}. A pin applied to every "
              "upstream would look for this module under a directory named after the OTHER "
              "source's generation — which is not there, so the gate reds on a publication that "
              "is perfectly fine", proc)

        # ── 7. THE THIRD AZURE-DIRECT READER: the upstream availability gate ─────────────
        # 🚨 THE WINDOW THIS CLOSES, and why it is a live defect rather than phase-5 preparation.
        # `publish_publication` at `generation` seals the generation, moves `_current`, and only
        # THEN refreshes the flat compatibility copy — and `publish_one_target` begins that refresh
        # by DELETING the flat `_complete` (the unseal that stops a reader seeding a mid-replace
        # mix). For that whole upload-and-verify interval the PREFIX has no sentinel while the
        # publication is sealed, live and pointed at. A gate that probes the prefix answers `false`
        # and reports "no sealed publication under …" — the one message that means "an upstream has
        # not published yet", for a publication that is perfectly fine. That message held
        # MeshWeaver.Reinsurance 23 times in 24 hours (#3583), so a false one is expensive.
        #
        # The fixture IS that window: generation sealed, `_current` naming it, prefix sentinel
        # REMOVED. A reader that ignores the pointer says ABSENT; one that follows it says sealed.
        print("the availability gate, during the window in which the flat copy is unsealed:")
        root = base / "avail-window" / "remote"
        stage(root, pointer=GENERATION)
        (root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE / "_complete").unlink()
        proc = run_availability(base / "avail-window" / "run", root)
        check("check-release-availability.sh reads the POINTED-AT publication, not the prefix",
              proc.returncode == 0 and "sealed:" in proc.stdout
              and "no sealed publication" not in proc.stdout,
              "a reader that probes the prefix answers ABSENT here and holds every publishing "
              "repo's build on a publication that is sealed and live", proc)

        # 🚨 WHERE the live publication's bytes came from — what node-repo-publish-bake.yml stages
        # the upstream's SOURCE at (stage-sealed-upstream.sh). Staging the stage repo's HEAD paired
        # one commit's sealed bytes with a later commit's package floors (a Plugins merge raised
        # Store's minMeshVersion past every sealed platform set, and every satellite bake that
        # started after it refused Store). Discriminating: the flat copy and the pointed-at
        # generation record DIFFERENT commits and listings, so only the pointer-following answer passes.
        print("the availability gate records the provenance of the POINTED-AT publication:")
        root = base / "avail-commit" / "remote"
        stage(root, pointer=GENERATION)
        prefix = root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE
        flat_sha, gen_sha = "f" * 40, "a1" * 20
        gen_listing = '{"packages":[{"package":"Store","sourceCommit":"' + "b2" * 20 + '"}]}'
        (prefix / "source-commit.txt").write_text(flat_sha + "\n", encoding="utf-8")
        (prefix / "sealed-packages.json").write_text('{"packages":[]}', encoding="utf-8")
        (prefix / GENERATION / "source-commit.txt").write_text(gen_sha + "\n", encoding="utf-8")
        (prefix / GENERATION / "sealed-packages.json").write_text(gen_listing, encoding="utf-8")
        prov = base / "avail-commit" / "prov"
        proc = run_availability(base / "avail-commit" / "run", root, provenance=prov)
        def got(name: str) -> str:
            f = prov / f"{SOURCE}.{name}"
            return f.read_text(encoding="utf-8") if f.exists() else "<absent>"
        check("check-release-availability.sh records the LIVE publication's commit, generation and listing",
              proc.returncode == 0 and got("commit") == gen_sha + "\n"
              and got("generation") == GENERATION + "\n" and got("listing") == "present\n"
              and got("sealed-packages.json") == gen_listing,
              f"got commit={got('commit')!r} generation={got('generation')!r} listing={got('listing')!r} — "
              "a caller staging source from any other publication pairs it with bytes it was not baked "
              "beside", proc)

        # …and a publication with neither marker records an EMPTY commit and an ABSENT listing,
        # loudly, without changing the availability verdict — the caller that needs them refuses.
        print("the availability gate with a sealed publication that records no provenance:")
        root = base / "avail-nocommit" / "remote"
        stage(root, pointer=GENERATION)
        (root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE / GENERATION
         / "source-commit.txt").unlink()
        prov = base / "avail-nocommit" / "prov"
        proc = run_availability(base / "avail-nocommit" / "run", root, provenance=prov)
        check("…and a missing marker records an EMPTY commit and an absent listing, never a guess",
              proc.returncode == 0 and got("commit") == "\n" and got("listing") == "absent\n"
              and "source-commit.txt could not be read" in proc.stdout,
              f"got commit={got('commit')!r} listing={got('listing')!r}: an unknown commit must reach "
              "the caller as unknown, so it refuses rather than staging the default branch", proc)

        # The control that keeps the case above from passing by never refusing: same reader, same
        # fixture shape, NOTHING sealed anywhere. It must still say ABSENT, and say it in the
        # wording #3583 pinned.
        print("the availability gate with nothing sealed anywhere:")
        root = base / "avail-absent" / "remote"
        stage(root, pointer=GENERATION)
        prefix = root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE
        (prefix / "_complete").unlink()
        (prefix / GENERATION / "_complete").unlink()
        proc = run_availability(base / "avail-absent" / "run", root)
        check("…and it still REFUSES when the publication really is not sealed",
              proc.returncode == 1 and "no sealed publication" in proc.stdout + proc.stderr,
              "a gate that cannot refuse is not a gate — this is what stops the case above from "
              "passing because the script always exits 0", proc)

        # 🚨 THE FALL-BACK BRANCH OF THE NEW RESOLVER, asked for by the review of #4345 and worth
        # its own case: a DANGLING pointer must degrade to the prefix — this gate's own previous
        # behaviour — rather than reporting the upstream absent. A resolver that treated "the
        # generation named is not there" as "nothing is published" would turn an interrupted
        # pointer move into a fleet-wide hold, which is strictly worse than the defect it replaces.
        print("the availability gate with a pointer naming a generation that is not there:")
        root = base / "avail-dangling" / "remote"
        stage(root, pointer="Systemorph-MeshWeaver-9999-9", generation=False)
        proc = run_availability(base / "avail-dangling" / "run", root)
        check("check-release-availability.sh degrades a DANGLING pointer to the prefix, and says so",
              proc.returncode == 0 and "sealed:" in proc.stdout
              and "is not on the share" in proc.stdout,
              "an unusable pointer must mean the source directory — the reader contract, and this "
              "gate's behaviour before the resolution was added — announced, never in silence", proc)

        # The flat control: no pointer at all, prefix sealed — the layout every prefix had before
        # #4269/#4341, which must answer exactly as it did.
        print("the availability gate on a flat prefix (the pre-generation layout):")
        root = base / "avail-flat" / "remote"
        stage(root, pointer=None, generation=False)
        proc = run_availability(base / "avail-flat" / "run", root)
        check("…and a flat prefix with no pointer answers sealed, exactly as before",
              proc.returncode == 0 and "sealed:" in proc.stdout,
              "the fallback is this gate's previous behaviour and must be byte-for-byte intact",
              proc)

        # ── 8. PHASE 5 (#3461): THE FLAT COPY IS GONE ─────────────────────────────────────
        # A generation publication now DISPOSES of the flat compatibility copy once its pointer has
        # landed, so the prefix a reader meets is the pointer and its generations — nothing to fall
        # back on. Every reader must still read the pointed-at publication WHOLE (the property), and
        # a pointer it cannot follow must never be reported as "the upstream has not published"
        # (the refusal the #3583 wording is reserved for).
        print("the phase-5 prefix — a pointer, its generation, and NO flat copy:")
        root = base / "p5" / "remote"
        stage(root, pointer=GENERATION, flat_copy=False)

        proc, module = run_compose(base / "p5" / "compose", root)
        check("compose-sealed-modules.sh composes the generation's module with no flat copy beside it",
              proc.returncode == 0 and read(module) == GEN_BYTES,
              f"composed {read(module)!r}, wanted {GEN_BYTES!r}", proc)

        proc, bundle = run_seed(base / "p5" / "seed", root, body)
        seeded = sorted(p.name for p in bundle.parent.glob("*.zip")) if bundle.parent.is_dir() else []
        check("the gate's seed seeds exactly the generation's bundles with no flat copy beside it",
              proc.returncode == 0 and read(bundle) == GEN_BYTES and seeded == [BUNDLE],
              f"seeded {seeded} holding {read(bundle)!r}", proc)

        proc = run_availability(base / "p5" / "avail", root)
        check("check-release-availability.sh answers sealed with no flat copy beside the generation",
              proc.returncode == 0 and "sealed:" in proc.stdout, "the live publication IS sealed", proc)

        # 🚨 A pointer that EXISTS and cannot be followed, over a prefix whose flat copy is gone.
        # Before phase 5 the fall-back landed on a sealed flat copy and answered "sealed"; now it
        # lands on nothing. That is "which publication applies could not be read" — a torn read of
        # the one small file write that replaces `_current` — and it must say so, never ABSENT.
        for label, pointer in (("a DANGLING pointer", "Systemorph-MeshWeaver-9999-9"),
                               ("a BLANK pointer", "   ")):
            print(f"the phase-5 prefix with {label} and no flat copy:")
            key = "p5-" + label.split()[1].lower()
            root = base / key / "remote"
            stage(root, pointer=pointer, flat_copy=False)
            proc = run_availability(base / key / "avail", root)
            out = proc.stdout + proc.stderr
            check(f"check-release-availability.sh refuses {label} as CANNOT DETERMINE, never as an absent upstream",
                  proc.returncode == 1 and "CANNOT DETERMINE" in out
                  and "no sealed publication under" not in out and "3461" in out,
                  "a faulted pointer over a disposed flat copy is an unreadable reading; answering "
                  "'no sealed publication' sends the reader to an upstream that did publish (#3583)",
                  proc)

        # The control that keeps the two cases above honest: NO pointer and nothing sealed is a real
        # absence, and must still be reported as one — or the gate could never say ABSENT again.
        print("the phase-5 control — no pointer, nothing sealed:")
        root = base / "p5-absent" / "remote"
        (root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE).mkdir(parents=True)
        proc = run_availability(base / "p5-absent" / "avail", root)
        check("…and a prefix with no pointer and nothing sealed is still ABSENT, not undetermined",
              proc.returncode == 1 and "no sealed publication under" in proc.stdout + proc.stderr
              and "CANNOT DETERMINE" not in proc.stdout + proc.stderr,
              "the fault split must not swallow the genuine absence", proc)

        proc, _ = run_compose(base / "p5-dangling" / "compose",
                              base / "p5-dangling" / "remote")
        check("compose-sealed-modules.sh REFUSES a dangling pointer over a disposed flat copy",
              proc.returncode != 0 and "no SEALED publication" in proc.stdout + proc.stderr,
              "there is nothing to compose from, and composing nothing would be the silent failure", proc)

        proc, _ = run_seed(base / "p5-dangling" / "seed", base / "p5-dangling" / "remote", body)
        check("the gate's seed REFUSES a dangling pointer over a disposed flat copy",
              proc.returncode != 0, "a seed of nothing is an empty seed, which the step refuses", proc)

        # ── THE PUBLICATION NAMES THE PLATFORM (MeshWeaver#7337) ─────────────────────────────
        # The seed reads the platform record IN THE GENERATION it seeds and refuses one the host was
        # not composed on. Without the check (the step before this change) both cases below seed
        # happily — the first is the reproduction, a reseal on a newer set after composition.
        print("the platform record in the generation the seed reads (#7337):")
        host = {"set": "3.1.11076", "testerDigest": "sha256:" + "3" * 64, "portalDigest": "sha256:" + "4" * 64}
        resealed = {"set": "3.1.11080", "testerDigest": "sha256:" + "5" * 64, "portalDigest": "sha256:" + "6" * 64}
        composed = dict(PLATFORM_MODE="publication", COMPOSED_SET=host["set"],
                        COMPOSED_TESTER=host["testerDigest"], COMPOSED_PORTAL=host["portalDigest"])
        for label, record, ok in (("the record names the host's set", host, True),
                                  ("the record names a set the host was NOT composed on (resealed)", resealed, False)):
            slug = "rec-ok" if ok else "rec-moved"
            root = base / slug / "remote"
            stage(root, pointer=GENERATION)
            (root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE / GENERATION
             / "platform-set.json").write_text(json.dumps(record), encoding="utf-8")
            proc, bundle = run_seed(base / slug / "seed", root, body, platform=composed)
            if ok:
                check(f"{label}: the seed proceeds and seeds the generation",
                      proc.returncode == 0 and read(bundle) == GEN_BYTES, f"seeded {read(bundle)!r}", proc)
            else:
                check(f"{label}: the seed REFUSES, naming both sets",
                      proc.returncode != 0 and "RESEALED" in proc.stdout and "3.1.11080" in proc.stdout
                      and "3.1.11076" in proc.stdout,
                      "a seed from another set than the host is the DECLINE wall #7337 removes", proc)
        # A MIXED seed (one upstream recorded, this one predating the record): the shard composes in
        # mode `publication` off the OTHER upstream's record. This one's unchanged record-less
        # generation is the documented fallback and must seed; only an upstream that HAD a record when
        # the host was chosen and lost it is a reseal. NEGATIVE CONTROL: the same generation with this
        # source named as recorded is refused — the shard-wide mode alone refused it on every re-run.
        for label, recorded, ok in (("mixed seed: this upstream never had a record (another one decided)", "crm", True),
                                    ("mixed seed CONTROL: this upstream HAD a record and lost it", f"crm {SOURCE}", False)):
            slug = "mixed-ok" if ok else "mixed-lost"
            root = base / slug / "remote"
            stage(root, pointer=GENERATION)
            proc, bundle = run_seed(base / slug / "seed", root, body,
                                    platform={**composed, "RECORDED_SOURCES": recorded})
            if ok:
                check(f"{label}: the seed proceeds", proc.returncode == 0 and read(bundle) == GEN_BYTES,
                      f"seeded {read(bundle)!r}", proc)
            else:
                check(f"{label}: REFUSED", proc.returncode != 0 and "predates the record" in proc.stdout,
                      "a recorded upstream resealed by a pre-record lane has unknown floors", proc)
        # ── A RESEAL DURING THE FETCH on the FLAT share route (no pointer, resealed in place) ──
        # The record is checked, then `download-batch` runs; a publisher that reseals the prefix in
        # between (deletes `_complete`, uploads new bundles and record, re-uploads `_complete`) must
        # not be seeded as the publication that was checked. The seal's ETag and the record's bytes
        # are held across the batch. NEGATIVE CONTROL first: the same flat prefix with no reseal seeds.
        print("a reseal of a FLAT publication while the seed fetches it (#7337):")
        for slug, label, reseal, ok in (
                ("flat-steady", "NEGATIVE CONTROL: flat prefix, record names the host, nothing resealed", None, True),
                ("flat-reseal-newer", "resealed on a NEWER set during the batch", resealed, False),
                ("flat-reseal-same", "resealed by a pre-record lane during the batch (record unchanged, new seal)", "same", False)):
            root = base / slug / "remote"
            stage(root, pointer=None, generation=False, flat_copy=True)
            prefix = root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE
            (prefix / "platform-set.json").write_text(json.dumps(host), encoding="utf-8")
            workdir = base / slug / "seed"
            platform = dict(composed)
            if reseal is not None:
                hook = base / slug / "reseal.sh"
                lines = ["set -e", f"echo NEW-BYTES > '{prefix / BUNDLE}'",
                         f"echo '\"0x8DC00000000000FF\"' > '{prefix / '_complete'}.etag'"]
                if isinstance(reseal, dict):
                    lines.append(f"cat > '{prefix / 'platform-set.json'}' <<'J'\n{json.dumps(reseal)}\nJ")
                hook.write_text("\n".join(lines) + "\n", encoding="utf-8")
                platform["MOCK_AZ_DURING_BATCH"] = str(hook)
            proc, bundle = run_seed(workdir, root, body, platform={**platform, "RECORDED_SOURCES": SOURCE})
            if ok:
                check(f"{label}: the seed proceeds", proc.returncode == 0 and read(bundle) == FLAT_BYTES,
                      f"seeded {read(bundle)!r}", proc)
            else:
                check(f"{label}: REFUSED, naming the reseal",
                      proc.returncode != 0 and "RESEALED while this seed fetched it" in proc.stdout + proc.stderr,
                      "bundles from a publication nobody checked against the host would be seeded", proc)

        root = base / "rec-identity" / "remote"
        stage(root, pointer=GENERATION)
        proc, _ = run_seed(base / "rec-identity" / "seed", root, body,
                           platform={**composed, "EXPECTED_IDENTITY": "c003e001"})
        check("the address the platform was decided by and the host's identity disagree: REFUSED",
              proc.returncode != 0 and "c003e001" in proc.stdout and IDENTITY in proc.stdout,
              "the decision read another identity's publication", proc)

        # The no-record fallback: `choose` still ADDRESSED c003e001, found no record, and kept this
        # run's platform — whose host (a platform predating compatibility keys) measures an `s…`
        # identity. Nothing was decided from the c-key publication, so the host's own identity is
        # the address and the seed must proceed (#7424 review). The case above, same addresses in
        # `publication` mode, is its negative control.
        root = base / "legacy-identity" / "remote"
        stage(root, pointer=GENERATION)
        proc, bundle = run_seed(base / "legacy-identity" / "seed", root, body,
                                platform={"EXPECTED_IDENTITY": "c003e001", "PLATFORM_MODE": "legacy"})
        check("legacy (no record): a synthesized address beside a pre-compatibility host identity is NOT refused",
              proc.returncode == 0 and read(bundle) == GEN_BYTES,
              f"seeded {read(bundle)!r} — the no-record fallback was refused on an address nothing was read from", proc)

        # ── compose --bundles-out: the combo's sealed NodeType bundles (MeshWeaver#4413) ──────
        # The combo gate reuses each source's sealed bundles instead of re-baking them. They must
        # come from the SAME publication directory the module set was read from, by NAME off
        # `_complete` — never a recursive batch, which would flatten the flat copy's Legacy.zip in.
        print("compose --bundles-out (the combo's sealed bundles, #4413):")
        for label, pointer, generation, want in (
                ("a pointed generation", GENERATION, True, GEN_BYTES),
                ("the flat layout (no pointer)", None, False, FLAT_BYTES)):
            slug = "bundles-gen" if pointer else "bundles-flat"
            root = base / slug / "remote"
            stage(root, pointer=pointer, generation=generation)
            proc, bundles = run_compose_bundles(base / slug / "compose", root)
            held = sorted(p.name for p in bundles.glob("*")) if bundles.is_dir() else []
            check(f"--bundles-out over {label}: exactly the listed bundle, the module set's publication's bytes",
                  proc.returncode == 0 and held == [BUNDLE] and read(bundles / BUNDLE) == want,
                  f"held {held} with {read(bundles / BUNDLE)!r}, wanted [{BUNDLE!r}] with {want!r} — a "
                  "bundle from another publication than its module set carries dependency records "
                  "naming module builds the gate does not load", proc)

        root = base / "bundles-missing" / "remote"
        stage(root, pointer=GENERATION)
        (root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE / GENERATION / BUNDLE).unlink()
        proc, _ = run_compose_bundles(base / "bundles-missing" / "compose", root)
        check("--bundles-out REFUSES a listed bundle the store will not serve",
              proc.returncode != 0 and "seal and the store disagree" in proc.stdout,
              "handing on part of a seal would let the gate rebuild the rest silently", proc)

        proc, _ = run_compose_bundles(base / "bundles-named" / "compose", root, packages="AI")
        check("--bundles-out with a named package list is a usage error",
              proc.returncode == 2 and "--packages '*' only" in proc.stdout,
              "the bundles are one source's whole sealed set, never a caller's subset", proc)

        # ── A read that did not answer is neither "sealed" nor "not sealed" (2026-12-22) ──────────
        print("compose: an unreadable share (the combo's largest slot, 2026-12-22):")
        no_seal = "has no SEALED publication"

        def share_state(slug: str, **knobs: str) -> tuple[Path, Path, Path]:
            root, state = base / slug / "remote", base / slug / "state"
            stage(root, pointer=GENERATION)
            state.mkdir(parents=True)
            for name in ("MOCK_AZ_BLIPS", "SHARE_READ_DELAYS"):
                os.environ.pop(name, None)
            os.environ.update(MOCK_AZ_STATE=str(state), SHARE_READ_DELAYS="0 0", **knobs)
            return base / slug / "compose", root, state

        try:
            work, root, state = share_state("assertion-expired")
            (state / "expired").touch()
            proc, module = run_compose(work, root)
            out = proc.stdout + proc.stderr
            check("an expired login assertion is REFUSED as unreadable, with the reason",
                  proc.returncode != 0 and not module.exists() and "COULD NOT BE READ" in out
                  and "AADSTS700024" in out and no_seal not in out,
                  "an unreadable publication must never be reported as an absent one", proc)
            check("…and is not re-asked: one call per question",
                  len((state / "calls").read_text().splitlines()) == 2,
                  "the CLI replays the same assertion, so a retry only costs time", proc)

            work, root, state = share_state("assertion-primed")
            primed = run_prime(work, root)
            (state / "expired").touch()
            proc, module = run_compose(work, root)
            check("a token taken right after the login still serves once the assertion has expired",
                  "storage token: taken" in primed.stdout and proc.returncode == 0
                  and read(module) == GEN_BYTES, f"composed {read(module)!r}", proc)

            work, root, state = share_state("blip", MOCK_AZ_BLIPS="2")
            proc, module = run_compose(work, root)
            check("a blip is re-asked and named, and the pointed generation is composed",
                  proc.returncode == 0 and read(module) == GEN_BYTES
                  and "Connection reset by peer" in proc.stderr, f"composed {read(module)!r}", proc)

            work, root, state = share_state("outage", MOCK_AZ_BLIPS="999")
            proc, module = run_compose(work, root)
            out = proc.stdout + proc.stderr
            check("an outage is bounded and REFUSED as unreadable",
                  proc.returncode != 0 and "COULD NOT BE READ" in out and no_seal not in out
                  and len((state / "calls").read_text().splitlines()) == 6,
                  "three attempts per question, two questions, then a refusal", proc)
            primed = run_prime(work, root)
            check("priming over an outage warns and leaves the verdict to the reader",
                  primed.returncode == 0 and "No storage token" in primed.stdout, "it is not the gate", primed)

            work, root, state = share_state("absent")
            shutil.rmtree(root / ACCOUNT / SHARE / "prebuilt-bundles" / IDENTITY / SOURCE)
            proc, _ = run_compose(work, root)
            check("a share that ANSWERS false is still an absent seal, asked once",
                  proc.returncode != 0 and no_seal in proc.stdout
                  and len((state / "calls").read_text().splitlines()) == 2,
                  "a definite answer is never retried or softened", proc)
        finally:
            for name in ("MOCK_AZ_STATE", "MOCK_AZ_BLIPS", "SHARE_READ_DELAYS"):
                os.environ.pop(name, None)

    print("")
    if FAILURES:
        print(f"::error title=publication-pointer readers::{len(FAILURES)} case(s) failed — "
              "an Azure-direct reader that ignores `_current` serves a publication nobody points "
              "at, silently (MeshWeaver#3461).")
        return 1
    print(f"test-publication-pointer-readers: {len(EXECUTED)} case(s) executed over 3 readers — all green.")
    return 0


if __name__ == "__main__":
    if shutil.which("bash") is None:  # pragma: no cover
        raise SystemExit("FAIL: bash is required.")
    sys.exit(main())
