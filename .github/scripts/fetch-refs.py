#!/usr/bin/env python3
"""fetch-refs.py — the framework assemblies, taken from the platform IMAGE instead of built.

🚨 THIS IS THE CANONICAL COPY, beside `compile-check.py` (MeshWeaver#9033, #9059). `compile-check.py
--image` loads `fetch-refs.py` from its OWN directory; until this file shipped here it existed only
as MeshWeaver.Plugins' local script, so every run of the canonical with `--image` — from a core
checkout (`MW_PLATFORM_SCRIPTS`) or from a satellite launcher that fetched `compile-check.py` into
`.platform-scripts/main/` — died with `FileNotFoundError: …/fetch-refs.py`. A launcher fetches this
file (and `resolve-platform.py`, which it loads) the same way it fetches `compile-check.py`.

`compile-check.py` needs the framework assemblies to compile every NodeType's Source. CI never
builds them: it copies `/app/.` AND `/usr/share/dotnet/shared/.` out of the RELEASED platform image
in seconds. THE SECOND COPY IS PART OF THE SET, not an extra (Plugins#1911) — see SHARED_FRAMEWORKS
below. This script gives a local run exactly what CI uses:

    python3 .github/scripts/fetch-refs.py              # prints the cache dir; pulls only on a miss
    python3 .github/scripts/compile-check.py --image   # …or let the compile gate do it for you

The set is CACHED per image digest under `~/.cache/meshweaver/refs/<digest12>/` — outside every
repo, so every worktree on the machine shares one copy — and the pull happens once per released set.

🚨 THE SET IS RESOLVED THE WAY CI RESOLVES IT, never written down here (MeshWeaver#3842: no pins).
`resolve-platform.py` — the copy BESIDE this file, or `MW_RESOLVER` — scans the sealed candidates
(it needs a GitHub token; `gh auth token` is used when GH_TOKEN is unset) and `docker manifest
inspect` checks both images with the existing Docker registry login. If no retained sealed set
resolves, the default invocation fails; --latest explicitly selects the promoted-but-maybe-unsealed
image for an exploratory check. The image's assemblies are Linux-built: they compile on macOS but
cannot be EXECUTED there (Doc/Architecture/LocalDevWorkflow).
"""
import argparse
import importlib.util
from functools import lru_cache
import json
import os
import platform as host_platform
import shutil
import subprocess
import sys
from pathlib import Path

SCRIPTS = Path(__file__).resolve().parent
ROOT = SCRIPTS.parent
# OUTSIDE the repo. Two reasons, both learned the hard way: `validate-repos.py` FAILS on any path
# hidden by .gitignore (a module file git ignores is silently never committed), so a cache dir
# inside the tree makes the repo's own validator red the moment you populate it — and a per-repo
# cache re-pulls the same 25 assemblies for every worktree, which is exactly the wait this script
# exists to remove. One cache per machine, shared by every checkout.
CACHE = Path(os.environ.get("XDG_CACHE_HOME") or Path.home() / ".cache") / "meshweaver" / "refs"

# The repo variable CI passes as MW_TEST_IMAGE. Overridable by the same env var, so a fork or a
# private registry needs no edit here.
DEFAULT_IMAGE = "meshweaver.azurecr.io/mw-plugin-test"

# 🚨 THE SHARED FRAMEWORKS ARE PART OF THE SET — issue #1911. `ci.yml` fills its refs dir with TWO
# copies out of the image: `/app/.` AND `/usr/share/dotnet/shared/.` into `shared-frameworks/`.
# This script copied only the first, so a LOCAL run could never contain System.Private.CoreLib.dll
# — the one file `compile-check.py` keys implementation-framework mode on. Every local run
# therefore took the SDK-reference-pack branch, which cannot resolve a container-built assembly's
# direct reference to System.Private.CoreLib's identity, and a pristine `main` reported 17
# NodeTypes "breaking" with CS0012 (and, on a copy of the checker that still pins a NuGet Rx,
# CS1705 against System.Reactive 6.1.0). The errors name the CONTENT; the fault was a short
# reference set. Copying both makes local and CI agree BY CONSTRUCTION rather than by memory.
SHARED_FRAMEWORKS = "shared-frameworks"
# The file whose presence IS implementation-framework mode in compile-check.py. Asserted after the
# copy, because a silently short set does not fail loudly — it misreports content.
IMPL_FRAMEWORK_MARKER = "System.Private.CoreLib.dll"

# 🚨 THE SENTINEL CARRIES A VERSION, and this is why. A cache dir filled before #1911 holds a
# perfectly VALID `/app` extraction — nothing about it is partial — so "no sentinel ⇒ rebuild"
# never fires and every existing per-digest dir would be reused for ever, short of the shared
# frameworks, silently reproducing the false red this fixes. The version is what turns "complete"
# into "complete BY TODAY'S definition of the set".
SENTINEL_VERSION = 2


def sentinel_text(ref: str, count: int, shared: int) -> str:
    """What a COMPLETE cache dir records about itself. Pure, so `--self-test` pins the round trip."""
    return (f"version: {SENTINEL_VERSION}\n{ref}\n{count} MeshWeaver assemblies\n"
            f"{shared} implementation-framework assemblies\n")


def sentinel_is_current(text: str | None) -> bool:
    """True only for a sentinel THIS version wrote.

    `None` is "no sentinel" (a half-extracted dir from before staging existed, or nothing at all).
    A sentinel with no `version:` line is the pre-#1911 shape: a complete /app copy with no
    `shared-frameworks/`, which is exactly the set that misreports content — so it is STALE, not
    complete, and the dir is refilled once. Reading the version rather than probing for the file
    keeps "what the set contains" in ONE place: bump this when the set gains a part.
    """
    if not text:
        return False
    first = text.splitlines()[0].strip() if text.splitlines() else ""
    if not first.startswith("version:"):
        return False
    try:
        return int(first.split(":", 1)[1].strip()) == SENTINEL_VERSION
    except ValueError:
        return False


def resolver_source(scripts: Path = SCRIPTS, env: dict | None = None) -> Path:
    """Where the canonical resolver is read from: `MW_RESOLVER` (CI sets it) when it names a file,
    else `resolve-platform.py` beside this script. Pure apart from the file checks, so
    `--self-test` pins the order. Exits naming both when neither exists."""
    env = os.environ if env is None else env
    override = env.get("MW_RESOLVER")
    if override and Path(override).is_file():
        return Path(override)
    sibling = scripts / "resolve-platform.py"
    if sibling.is_file():
        return sibling
    sys.exit(f"error: no platform resolver — neither MW_RESOLVER nor {sibling} exists. A launcher "
             "that fetched fetch-refs.py alone must fetch resolve-platform.py beside it "
             "(core .github/scripts), or set MW_RESOLVER.")


@lru_cache(maxsize=1)
def platform_resolver():
    """Load the same candidate-selection code CI invokes, without a second selection policy."""
    name = "meshweaver_platform_resolution"
    spec = importlib.util.spec_from_file_location(name, resolver_source())
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


def released_digest(image: str, quiet: bool) -> str:
    """Resolve a complete retained set with CI's candidate scan and Docker's registry login."""
    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN") or ""
    if not token and shutil.which("gh"):
        proc = subprocess.run(["gh", "auth", "token"], capture_output=True, text=True)
        token = proc.stdout.strip() if proc.returncode == 0 else ""
    if not token:
        sys.exit("error: no GitHub token (GH_TOKEN, or `gh auth login`) — cannot resolve a "
                 "sealed platform set. Use --latest explicitly to inspect an unsealed image.")
    resolver = platform_resolver()
    log = (lambda message: None) if quiet else (lambda message: print(message, file=sys.stderr))
    try:
        chosen = resolver.choose(
            resolver.github_fetch_with(token),
            lambda repo, tag: current_tag_digest(f"{repo}:{tag}", strict=True),
            repo_of(image), resolver.DEFAULT_PORTAL_IMAGE, log=log,
            # 🚨 `verify_source=True` — the same question `ci.yml` asks (#1565). The set's images
            # are tagged with the BAKE's own source sha, not the run's `head_sha`, so a resolution
            # that skipped verification would look a tag up under the wrong seven characters and
            # either miss it or hand back another set's bytes. This was implicit while this repo
            # carried a forked resolver whose `choose` had no such option and always verified;
            # the canonical makes it a choice, so it has to be MADE here too.
            verify_source=True)
    except resolver.ResolutionError as error:
        sys.exit(f"error: the released platform did not resolve: {error}\n"
                 "Check GitHub and Docker registry access. Use --latest explicitly to inspect "
                 "an unsealed image.")
    digest = chosen.digests["image-digest"]
    if not quiet:
        print(f"# released set {chosen.set_name} (core {chosen.sha[:9]}) → {digest}",
              file=sys.stderr)
    return digest


def run(cmd: list[str], quiet: bool) -> str:
    """Run a command, returning stdout; exit with the command's own message on failure."""
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        err = (proc.stderr or proc.stdout).strip()
        if "docker" in cmd[0] and ("unauthorized" in err or "denied" in err or "authentication" in err):
            err += ("\n\nhint: the registry credential expires — `az acr login -n meshweaver` "
                    "and run this again.")
        sys.exit(f"error: {' '.join(cmd[:3])}… failed:\n{err}")
    if not quiet and proc.stderr.strip():
        print(proc.stderr.strip(), file=sys.stderr)
    return proc.stdout.strip()


def repo_of(image: str) -> str:
    """
    The image WITHOUT its tag. Splitting on the first ':' is wrong the moment a registry carries a
    port — `localhost:5000/team/mw-plugin-test:latest` would become `localhost`, and
    `localhost@sha256:…` pulls nothing. MW_TEST_IMAGE exists precisely so a private registry can be
    used, so only a colon in the LAST path segment can be a tag.
    """
    head, sep, last = image.rpartition("/")
    if ":" not in last:
        return image
    return f"{head}{sep}{last.split(':', 1)[0]}"


# `platform.machine()` and Docker do not spell an architecture the same way, and the mapping is
# the whole difference between "the arm64 member" and "no member for this host".
_DOCKER_ARCH = {"x86_64": "amd64", "amd64": "amd64", "aarch64": "arm64", "arm64": "arm64"}


def select_digest(data, machine: str) -> tuple[str | None, str | None]:
    """The digest to pin for a host of architecture `machine`, and what to say about it.

    Returns `(digest, note)`. A note WITH a digest is an architecture mismatch the caller must
    print; a note WITHOUT one says why nothing resolved. Pure, so `--self-test` pins it without a
    registry.

    🚨 ISSUE #1598. `docker manifest inspect --verbose` of a manifest LIST returns an ARRAY, one
    entry per platform, and carries no list digest anywhere in it. This used to be reduced with
    `data[0]`, which pinned whatever the registry ordered first — amd64 for the tester tag. Pinning
    a digest is precisely what defeats Docker's own per-host selection, so an Apple-silicon host
    then ran the amd64 image emulated and the .NET runtime aborted inside the regex engine
    (`AccessViolationException` in `Regex.Match`) before a single package was touched. The crash
    reads as a platform bug in layout registration, not as "you are running the wrong
    architecture", and Docker's own `WARNING:` line scrolls past in a pull log — which is why an
    unrunnable selection has to become a MESSAGE here rather than a surprise three minutes later.
    """
    wanted = _DOCKER_ARCH.get(machine.lower(), machine.lower())
    entries = data if isinstance(data, list) else [data] if isinstance(data, dict) else []
    members: list[tuple[str, str]] = []
    for item in entries:
        descriptor = item.get("Descriptor") if isinstance(item, dict) else None
        if not isinstance(descriptor, dict):
            continue
        digest = descriptor.get("digest")
        if not (isinstance(digest, str) and digest.startswith("sha256:")):
            continue
        found = descriptor.get("platform")
        architecture = found.get("architecture") if isinstance(found, dict) else None
        members.append((str(architecture or "unknown"), digest))

    # buildx pushes ATTESTATION manifests alongside the runnable ones, and their platform is
    # `unknown/unknown`. They are not images; `data[0]` could pick one.
    runnable = [(a, d) for a, d in members if a != "unknown"]
    if not runnable:
        # A registry that reports no platform at all still resolves — an older single-arch push.
        if len(members) == 1:
            return members[0][1], None
        return None, (f"no manifest for this host: the tag lists {len(members)} member(s) and none "
                      f"declares a runnable architecture")

    for architecture, digest in runnable:
        if architecture == wanted:
            return digest, None

    if len(runnable) == 1:
        architecture, digest = runnable[0]
        return digest, (f"this image is {architecture} and this host is {wanted} — it runs EMULATED, "
                        f"which is how #1598 ended in an AccessViolationException inside the .NET "
                        f"regex engine before any package was touched")
    return None, (f"no manifest for this host: {wanted} is not among "
                  f"{', '.join(sorted(a for a, _ in runnable))}")


def digest_for(data, machine: str, resolve_list, ref: str = "") -> str | None:
    """The digest to hand `docker run`, ordering the two rules. Pure — `resolve_list` is injected.

    🚨 THE HOST CHECK COMES FIRST, and the ordering is the whole correctness of this (review of
    #1603). Substituting the list digest whenever the inspection has more than one entry skipped
    <see>select_digest</see> entirely, and with it both answers it exists to give. An amd64-only
    image wearing buildx's `unknown/unknown` ATTESTATION manifest is a TWO-entry list with no arm64
    member — so on Apple silicon the list digest went to Docker, Docker picked the only member
    there was, and #1598 reproduced exactly: emulated, then an AccessViolationException, in
    silence. A list with no member for this host at all must be refused here rather than deferred
    to Docker, which fails obscurely and much later.

    So: select the host's member first. Only when one was found NATIVELY — a digest with no
    mismatch note — is the list digest substituted, because there the two agree about which
    architecture will run and the list digest is the better pin: one value, identical on an arm64
    developer machine and on amd64 CI, which Docker resolves per host.
    """
    digest, note = select_digest(data, machine)
    if digest is None or note is not None:
        return digest                   # refused, or a mismatch the caller has been told about
    if isinstance(data, list) and len(data) > 1:
        if (whole := resolve_list(ref)) is not None:
            return whole
    return digest


def parse_list_digest(stdout: str) -> str | None:
    """buildx's `{{json .Manifest.Digest}}` — a quoted JSON string — as a digest. Pure."""
    try:
        value = json.loads(stdout.strip() or "null")
    except json.JSONDecodeError:
        return None
    return value if isinstance(value, str) and value.startswith("sha256:") else None


def list_digest(ref: str) -> str | None:
    """The manifest-LIST digest, or None when buildx cannot answer.

    🚨 THE BETTER PIN, and the reason this is tried before a child is selected. A list digest is
    ONE immutable value that is identical on an arm64 developer machine and on an amd64 CI runner,
    and Docker resolves it to the host's own member on pull — so "reproduce exactly what CI ran"
    stays true across architectures, which a per-host child digest cannot be. Only asked for a
    tag that actually IS multi-arch, so a single-arch inspection costs no extra registry call.
    """
    proc = subprocess.run(
        ["docker", "buildx", "imagetools", "inspect", ref, "--format", "{{json .Manifest.Digest}}"],
        capture_output=True, text=True)
    return parse_list_digest(proc.stdout) if proc.returncode == 0 else None


def current_tag_digest(image: str, *, strict: bool = False) -> str | None:
    """
    Read a tag's digest; strict resolution distinguishes a missing tag from unavailable metadata.

    A metadata call (`docker manifest inspect`), not a pull — cheap next to a path that may
    extract a whole image. The optional drift warning remains best-effort. Released-set selection
    is strict: only an explicitly missing manifest allows the caller to scan an older release.
    """
    repo = repo_of(image)
    ref = image if image != repo else f"{repo}:latest"
    proc = subprocess.run(["docker", "manifest", "inspect", "--verbose", ref],
                          capture_output=True, text=True)
    if proc.returncode != 0:
        error = (proc.stderr or proc.stdout).strip()
        missing = any(marker in error.lower() for marker in ("manifest unknown", "no such manifest"))
        if strict and not missing:
            raise platform_resolver().ResolutionError(f"cannot inspect {ref}: {error}")
        return None
    try:
        data = json.loads(proc.stdout)
    except json.JSONDecodeError as error:
        if strict:
            raise platform_resolver().ResolutionError(
                f"cannot inspect {ref}: registry metadata is not JSON") from error
        return None
    digest, note = select_digest(data, host_platform.machine())
    if note:
        print(f"# NOTE: {ref} — {note}", file=sys.stderr)
    if (chosen := digest_for(data, host_platform.machine(),
                             lambda reference: list_digest(reference), ref)) is not None:
        return chosen
    if strict:
        raise platform_resolver().ResolutionError(
            f"cannot inspect {ref}: {note or 'metadata has no digest'}")
    return None


def pin_drift_message(pinned: str | None, current: str | None) -> str | None:
    """
    What to tell the reader about the released set, or None when there is nothing to say.

    🚨 ISSUE #3133. `compile-check.py --image` compiles the working tree against the framework
    inside the RELEASED image — the newest sealed set. When that set lags the moving tag (a set
    promoted minutes ago and not yet sealed, or a registry you could not resolve through), every
    legitimate framework change made since reads as a break in YOUR code — eleven of them, on a
    pristine checkout, in the report that opened that issue (then measured against a hand pin). The breaks are honest answers to the wrong question, and
    nothing in the output distinguishes them from a real regression: the only way anyone found
    out was re-running the identical command on `origin/main` and noticing the identical eleven,
    which is exactly the control arm nobody runs.

    🚨 What this deliberately does NOT do is refuse a "digest mismatch". There is never one to
    refuse: the cache key IS the requested digest (`dest = CACHE / key`), so requested and cached
    cannot differ, and a guard on that condition would be dead code the day it landed. The thing
    that is actually behind is the RELEASED SET, and the only way to know is to ask the registry
    what the moving tag points at now.

    Pure, so `--self-test` can pin it without a registry.
    """
    if not pinned:
        return None                     # --latest IS the current tag; nothing to compare
    if current is None:
        return ("# NOTE: could not read the current tag digest — breaks reported below are "
                "measured against the RELEASED set, and this run could not check whether that set "
                "is behind. Re-run the same command on origin/main to get a control arm.")
    if current == pinned:
        return None                     # the released set IS the current tag; say nothing
    return (
        "# ⚠️  THE RELEASED SET IS BEHIND THE CURRENT IMAGE.\n"
        f"#     released (the newest sealed set, as ci.yml resolves it): {pinned}\n"
        f"#     current  (the image's moving tag):                       {current}\n"
        "#     Breaks reported below are measured against the RELEASED framework, so a break may\n"
        "#     belong to the platform rather than to your diff — every framework change made\n"
        "#     since that set reads as a break in your code. Confirm with a control arm first:\n"
        "#       Run the same check in a separate worktree at origin/main.\n"
        "#     …or pass --latest to ask about TODAY's platform (promoted, maybe not yet sealed).")


def warn_if_pin_is_behind(image: str, digest: str | None, quiet: bool) -> None:
    """Emits `pin_drift_message` on stderr. stdout stays the path and nothing else."""
    if quiet or not digest:
        return
    message = pin_drift_message(digest, current_tag_digest(image))
    if message:
        print(message, file=sys.stderr)


def fetch(image: str, digest: str | None, force: bool, quiet: bool) -> Path:
    """Extract /app from the platform image into a per-digest cache dir and return it."""
    if shutil.which("docker") is None:
        # Checked HERE, not only in main(): canonical-compile-check.py --image calls resolve() directly, and
        # without this it died on a raw FileNotFoundError traceback instead of the actionable line.
        sys.exit("error: docker not found — it is how the assemblies come out of the platform image")
    repo = repo_of(image)
    ref = f"{repo}@{digest}" if digest else image
    # Cache key: the digest when resolved; for --latest, the digest docker
    # resolved the tag TO, so a moving tag never silently reuses yesterday's assemblies under the
    # same key.
    key = (digest or "").removeprefix("sha256:")[:12]
    if not key:
        run(["docker", "pull", "-q", ref], quiet)
        resolved = run(["docker", "image", "inspect", ref, "--format", "{{index .RepoDigests 0}}"], quiet)
        key = resolved.split("sha256:")[-1][:12] if "sha256:" in resolved else "latest"
    dest = CACHE / key

    # 🚨 Before the cache short-circuit, deliberately (#3133). The reported case was a cache HIT:
    # the refs for the old set were already on disk, so nothing pulled, nothing printed, and the
    # eleven phantom breaks arrived with no hint that the framework they were measured against
    # was not the current one.
    warn_if_pin_is_behind(image, digest, quiet)

    # 🚨 A SENTINEL marks the cache complete — not the directory's existence, and not "some dll is
    # there". Extraction happens in staging and is renamed in, so a dir this version created is
    # always whole; but a dir left by an EARLIER version (which copied straight into place) can be
    # half a framework, and "it exists" would adopt exactly that poisoned set for good. A partial
    # ref set does not fail loudly — it reports CS0246 breaks that look like the code's fault.
    # No sentinel, or one from an earlier DEFINITION of the set (#1911) ⇒ rebuild once.
    sentinel = dest / ".complete"
    if not force and sentinel_is_current(
            sentinel.read_text(encoding="utf-8") if sentinel.exists() else None):
        if not quiet:
            print(f"# cached: {dest} ({len(list(dest.glob('MeshWeaver.*.dll')))} framework "
                  f"assemblies + the image's shared frameworks)", file=sys.stderr)
        return dest
    if sentinel.exists() and not quiet:
        print(f"# refilling {dest}: it predates the shared-frameworks copy (#1911)", file=sys.stderr)

    if dest.exists():
        shutil.rmtree(dest)
    staging = dest.with_name(dest.name + f".partial.{os.getpid()}")
    if staging.exists():
        shutil.rmtree(staging)
    if not quiet:
        print(f"# pulling {ref}…", file=sys.stderr)
    run(["docker", "pull", "-q", ref], quiet)
    cid = run(["docker", "create", ref], quiet)
    try:
        staging.mkdir(parents=True)
        run(["docker", "cp", f"{cid}:/app/.", str(staging)], quiet)
        # Modules that flipped off the ships-the-bits ProjectReference (MeshWeaver #1644 step 2)
        # live under /app/modules/<Name>/ instead of the app root — the first is
        # MeshWeaver.Markdown.Export. The gate must compile against what IN-MESH compilation
        # sees, and that is the app closure PLUS the installed modules (InstalledModuleAssembly),
        # so a module leaving the app root must not leave this ref set. Hoist each module-folder
        # assembly to the top level — the flat shape both compile-check globs already read.
        # Deliberately ONE level (modules/*/*.dll, not **): deeper files are runtime assets
        # (runtimes/<rid>/ natives, wwwroot/), which are not compile references — a native PE
        # handed to the compiler as a ref fails the check build. The app root wins a filename
        # collision: same-identity duplication is what the publish-time prune removes, so a
        # collision here can only be a stale double-ship, and the app copy is the loaded one.
        for dll in sorted(staging.glob("modules/*/*.dll")):
            if not (staging / dll.name).exists():
                shutil.copy2(dll, staging / dll.name)
        count = len(list(staging.glob("MeshWeaver.*.dll")))
        if count == 0:
            sys.exit(f"error: no MeshWeaver assemblies under /app in {ref} — is that the platform image?")
        # 🚨 …AND the image's SHARED FRAMEWORKS, exactly as the "Take the framework assemblies from
        # the platform image" step of .github/workflows/ci.yml does. /app's assemblies are
        # CONTAINER-built: they reference System.Private.CoreLib's identity DIRECTLY, which the
        # SDK's reference pack cannot resolve. With these present compile-check.py switches to
        # implementation-framework mode and compiles a NodeType the way the mesh does; without
        # them it falls back to the ref pack and reports the CONTENT as broken (#1032, #1911).
        shared_dir = staging / SHARED_FRAMEWORKS
        shared_dir.mkdir(parents=True, exist_ok=True)
        run(["docker", "cp", f"{cid}:/usr/share/dotnet/shared/.", str(shared_dir)], quiet)
        shared_dlls = list(shared_dir.glob("**/*.dll"))
        # 🚨 ASSERT the one file the mode is keyed on. A shared-frameworks copy that silently
        # produced nothing usable is indistinguishable, three minutes later, from this repo's
        # content breaking — which is the entire defect #1911 reports, one layer down.
        if not any(dll.name == IMPL_FRAMEWORK_MARKER for dll in shared_dlls):
            sys.exit(
                f"error: /usr/share/dotnet/shared in {ref} yielded no {IMPL_FRAMEWORK_MARKER} "
                f"({len(shared_dlls)} dll(s) copied).\n"
                "  That file is what switches compile-check.py into implementation-framework mode;\n"
                "  without it every NodeType binding a container-built assembly fails CS0012 naming\n"
                "  the CONTENT, when the real fault is a short reference set (#1911). Refusing to\n"
                "  cache a set that would misreport. Is this the platform image?")
        # The sentinel goes in AFTER both copies returned and the set validated, so it can only
        # ever describe a finished extraction — and it travels with the rename.
        (staging / ".complete").write_text(sentinel_text(ref, count, len(shared_dlls)),
                                           encoding="utf-8")
        # Atomic publish. A concurrent fetch may have won the race; its set is the same set, so
        # keep it and drop ours rather than failing.
        try:
            staging.rename(dest)
        except OSError:
            if not dest.exists():
                raise
            shutil.rmtree(staging, ignore_errors=True)
    finally:
        subprocess.run(["docker", "rm", "-v", cid], capture_output=True, text=True)
        shutil.rmtree(staging, ignore_errors=True)
    if not quiet:
        print(f"# {len(list(dest.glob('MeshWeaver.*.dll')))} framework assemblies + "
              f"{len(list((dest / SHARED_FRAMEWORKS).glob('**/*.dll')))} implementation-framework "
              f"assemblies → {dest}", file=sys.stderr)
    return dest


def resolve(force: bool = False, quiet: bool = True, latest: bool = False) -> Path:
    """The importable entry point compile-check.py uses for `--image`."""
    image = os.environ.get("MW_TEST_IMAGE", DEFAULT_IMAGE)
    return fetch(image, None if latest else released_digest(image, quiet), force, quiet)


PINNED = "sha256:" + "b" * 64
OTHER = "sha256:" + "3" * 64


def self_test() -> int:
    """
    🚨 Proves the drift report can still FIRE and can still stay QUIET — issue #3133.

    A warning nobody can trip is the same defect as the check this fixes: it would report nothing
    for ever and read exactly like "the pin is fine". Runs over the pure decision, so it needs no
    registry and no docker.
    """
    failures: list[str] = []

    def expect(label: str, got: str | None, want: str | None) -> None:
        if want is None and got is not None:
            failures.append(f"{label}: expected silence, got {got!r}")
        elif want is not None and (got is None or want not in got):
            failures.append(f"{label}: expected {want!r} in the message, got {got!r}")

    # The case the issue is about: the pin is not what the tag points at any more.
    expect("behind", pin_drift_message(PINNED, OTHER), "IS BEHIND THE CURRENT IMAGE")
    # …and it must name BOTH digests, or the reader cannot act on it.
    behind = pin_drift_message(PINNED, OTHER) or ""
    if PINNED not in behind or OTHER not in behind:
        failures.append("behind: the message must name both the released and the current digest")

    # Silence on the happy path — a warning on every run is a warning nobody reads.
    expect("current", pin_drift_message(PINNED, PINNED), None)
    # --latest IS the current tag; there is no pin to be behind.
    expect("latest", pin_drift_message(None, OTHER), None)
    # 🚨 An unreadable registry must SAY SO, never pass silently as "the pin is fine".
    expect("unknown", pin_drift_message(PINNED, None), "could not read the current tag digest")

    # ── WHICH MEMBER OF A MULTI-ARCH TAG (#1598) ──────────────────────────────────────────────
    # A `docker manifest inspect --verbose` of a manifest LIST is an ARRAY, one entry per
    # platform, and it carries no list digest. Reducing it with `data[0]` pinned whatever the
    # registry happened to order first — amd64 for this tag — so an arm64 host ran the tester
    # emulated until the .NET runtime aborted inside the regex engine, before a single package
    # was touched. These cases are the whole reason the reduction is a named, pure function.
    AMD = "sha256:" + "4" * 64
    ARM = "sha256:" + "e" * 64

    def entry(architecture: str, digest: str) -> dict:
        return {"Descriptor": {"digest": digest,
                               "platform": {"architecture": architecture, "os": "linux"}}}

    def selects(label: str, data, machine: str, want: str | None, note: str | None) -> None:
        digest, got_note = select_digest(data, machine)
        if digest != want:
            failures.append(f"{label}: expected digest {want!r}, got {digest!r}")
        if note is None and got_note is not None:
            failures.append(f"{label}: expected no note, got {got_note!r}")
        elif note is not None and (got_note is None or note not in got_note):
            failures.append(f"{label}: expected {note!r} in the note, got {got_note!r}")

    multi = [entry("amd64", AMD), entry("arm64", ARM)]
    # THE BUG: on Apple silicon this used to answer AMD.
    selects("arm64 host", multi, "arm64", ARM, None)
    selects("aarch64 spelling", multi, "aarch64", ARM, None)
    # CI runs amd64 and must be completely unaffected — this is the control arm.
    selects("amd64 host", multi, "x86_64", AMD, None)
    # A single-arch inspection is a dict, not an array, and stays the answer it always was.
    selects("single-arch", entry("arm64", ARM), "arm64", ARM, None)
    # 🚨 An image that has no member for this host must SAY SO rather than resolve something
    # that aborts on first use — the AccessViolationException in #1598 read as a platform bug.
    selects("single-arch, wrong host", entry("amd64", AMD), "arm64", AMD, "runs EMULATED")
    selects("no member for this host", multi, "s390x", None, "s390x")
    selects("nothing to choose from", [], "arm64", None, "no manifest")
    # buildx-pushed lists carry ATTESTATION manifests whose platform is unknown/unknown. They
    # are not runnable, and `data[0]` could pick one.
    attested = [{"Descriptor": {"digest": "sha256:" + "0" * 64,
                                "platform": {"architecture": "unknown", "os": "unknown"}}},
                entry("arm64", ARM)]
    selects("attestation entries are skipped", attested, "arm64", ARM, None)

    # 🚨 THE LIST DIGEST MUST NOT SHORT-CIRCUIT THE HOST CHECK (review of #1603). Substituting it
    # whenever the inspection has more than one entry skips select_digest entirely, so the two
    # answers it exists to give never arrive: an amd64 image plus its unknown/unknown ATTESTATION
    # is a two-entry list with no arm64 member, and handing Docker the list digest there reproduces
    # #1598 exactly — emulated, then an AccessViolationException — in silence. A list with no
    # member for this host at all must refuse, not defer to Docker.
    def substitutes(label: str, data, machine: str, want: str | None) -> None:
        got = digest_for(data, machine, lambda _ref: LIST)
        if got != want:
            failures.append(f"{label}: expected {want!r}, got {got!r}")

    LIST = "sha256:" + "7" * 64
    # A genuine multi-arch tag WITH this host's member: the list digest is the better pin, because
    # it is the same value here and on amd64 CI and Docker resolves it per host.
    substitutes("host member present ⇒ list digest", multi, "arm64", LIST)
    # 🚨 An image that is amd64 only, wearing an attestation manifest so it LOOKS multi-arch.
    attestation_only = [entry("amd64", AMD),
                        {"Descriptor": {"digest": "sha256:" + "0" * 64,
                                        "platform": {"architecture": "unknown", "os": "unknown"}}}]
    substitutes("attestation is not a second architecture", attestation_only, "arm64", AMD)
    # 🚨 No member for this host: refuse, never hand Docker a list it cannot satisfy.
    substitutes("no member for this host ⇒ nothing", multi, "s390x", None)
    # A single-arch inspection never asks buildx at all.
    substitutes("single-arch ⇒ its own digest", entry("arm64", ARM), "arm64", ARM)
    # …and when buildx cannot answer, the host's own child is the fallback.
    if digest_for(multi, "arm64", lambda _ref: None) != ARM:
        failures.append("buildx unavailable: expected the host's child as the fallback")

    # The manifest-LIST digest is the better pin — one value that is identical on this machine
    # and on amd64 CI, which Docker then resolves per host. Parsed from buildx's own output.
    LIST = "sha256:" + "7" * 64
    if parse_list_digest(f'"{LIST}"\n') != LIST:
        failures.append("list digest: buildx's quoted JSON string must parse to the digest")
    for bad in ("", "null", "not json", '"latest"'):
        if parse_list_digest(bad) is not None:
            failures.append(f"list digest: {bad!r} must not parse as a digest")

    # ── THE CACHE MUST NOT REUSE A PRE-#1911 SET ─────────────────────────────────────────────
    # A dir filled before the shared-frameworks copy is a VALID /app extraction — its sentinel is
    # present and its contents are whole — so nothing about "is it partial?" can tell it apart.
    # Reused, it silently puts every local run back on the SDK reference pack and reports 17
    # NodeTypes broken with CS0012 naming the content. The version in the sentinel is the only
    # thing standing between that dir and another month of false reds, so both directions are
    # asserted here: the shape this version writes is ACCEPTED, and every earlier shape REFILLED.
    def accepts(label: str, text: str | None, want: bool) -> None:
        if sentinel_is_current(text) is not want:
            failures.append(f"sentinel {label}: expected {'accept' if want else 'refill'}, "
                            f"got {'accept' if not want else 'refill'}")

    accepts("this version's own round trip", sentinel_text("img@sha256:abc", 27, 210), True)
    # 🚨 THE PRE-#1911 SHAPE — the exact bytes the previous version wrote, and the case that made
    # this a version rather than a file probe.
    accepts("pre-#1911 (no version line)", "img@sha256:abc\n27 MeshWeaver assemblies\n", False)
    accepts("an older version", f"version: {SENTINEL_VERSION - 1}\nimg\n", False)
    accepts("a newer version", f"version: {SENTINEL_VERSION + 1}\nimg\n", False)
    accepts("no sentinel at all", None, False)
    accepts("an empty sentinel", "", False)
    accepts("a version that is not a number", "version: two\nimg\n", False)
    # The sentinel is also the human-readable record of what the dir holds; a round trip that
    # dropped the shared-framework count would leave "is this set complete?" unanswerable by eye.
    written = sentinel_text("img@sha256:abc", 27, 210)
    if "210 implementation-framework assemblies" not in written:
        failures.append("sentinel: the written record must name the shared-framework count")

    # #9033: the resolver is read from MW_RESOLVER when it names a file, else from beside this
    # script — never from a path that does not exist.
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        here = Path(tmp)
        (here / "resolve-platform.py").write_text("# stub\n")
        override = here / "override.py"
        override.write_text("# stub\n")
        expect("resolver: MW_RESOLVER wins when it is a file",
               str(resolver_source(here, {"MW_RESOLVER": str(override)})), str(override))
        expect("resolver: a dangling MW_RESOLVER falls back to the sibling",
               str(resolver_source(here, {"MW_RESOLVER": str(here / "nope.py")})),
               str(here / "resolve-platform.py"))
        (here / "resolve-platform.py").unlink()
        try:
            resolver_source(here, {})
            failures.append("  resolver: no sibling and no MW_RESOLVER must EXIT, it returned")
        except SystemExit as stop:
            if "resolve-platform.py" not in str(stop.code):
                failures.append(f"  resolver: the refusal must name resolve-platform.py, got {stop.code!r}")

    if failures:
        print(f"✗ fetch-refs self-test: {len(failures)} failure(s)")
        for f in failures:
            print(f"  - {f}")
        return 1
    print(f"✓ fetch-refs self-test: a cache dir written by this version (v{SENTINEL_VERSION}) is "
          "reused and every earlier shape — including a complete pre-#1911 /app-only set — is "
          "refilled, so no run silently compiles without the image's shared frameworks.")
    print("✓ fetch-refs self-test: the drift report fires when the released set is behind (naming "
          "both digests), stays quiet when it is current and under --latest, and reports an "
          "unreadable registry rather than passing it as current; a multi-arch tag resolves THIS "
          "host's member (#1598), skips attestation manifests, and says so when the only member "
          "would run emulated.")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--self-test", action="store_true",
                    help="prove the drift report can still fire and still stay quiet (#3133)")
    ap.add_argument("--latest", action="store_true",
                    help="use the image's :latest tag instead of the newest SEALED set — answers "
                         "'does this still compile against TODAY's platform' (promoted, maybe unsealed)")
    ap.add_argument("--force", action="store_true", help="re-extract even if the cache dir exists")
    ap.add_argument("--quiet", action="store_true", help="print only the path")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if shutil.which("docker") is None:
        sys.exit("error: docker not found — it is how the assemblies come out of the platform image")
    # stdout is ONLY the path, so `--refs "$(python3 scripts/fetch-refs.py)"` works.
    image = os.environ.get("MW_TEST_IMAGE", DEFAULT_IMAGE)
    print(fetch(image, None if args.latest else released_digest(image, args.quiet),
                args.force, args.quiet))
    return 0


if __name__ == "__main__":
    sys.exit(main())
