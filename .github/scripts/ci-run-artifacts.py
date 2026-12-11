#!/usr/bin/env python3
"""Named CI artifacts on an existing shared runner mount, without GitHub storage.

This layer uses ci-artifact-store.py's FileStore for archive transport. It supports only
file: stores: an unsupported backend or an unavailable mount fails, never falls back.
Outer actions choose GitHub storage for callers that have not opted into their own store.
The actions require the run's resolved expected-store-id for file: transfers; the optional CLI
--expect-store-id guards every operation, including empty collection selection, through FileStore's
existing identity check. Omitting it is reserved for local diagnostics, not cross-runner handoffs.

Each repository/run/name owns an independent directory under named/ (separate from the older
runs/ prefix's blanket two-day cleanup). Archives are content-addressed;
the manifest for an attempt is published atomically only after the archive is complete.
Downloads choose the latest published attempt <= the requested attempt, because rerunning
failed jobs does not rerun their successful producers. Names never cross run boundaries.
An explicit overwrite replaces only that attempt's manifest; previous archive bytes remain
immutable. The share's cleanup owns deletion; readers enforce the recorded expiry.

Upload paths are newline-separated literals/globs, with ! exclusions. A directory uploads its
contents, a file uploads its basename, and a glob preserves paths below its first wildcard.
Multiple positive paths use their least common search ancestor; exclusions do not move it.
Only regular files are supported. Symlinks and special files are refused. Downloads verify
the complete archive digest and inventory before writing files and never extract tar links.
No cloud credential is used here. The ONE GitHub call is the seal read below.

🔏 THE SHARE IS NOT A TRUST BOUNDARY — A RUN'S SEALS ARE (Systemorph/Memex#1287)
------------------------------------------------------------------------------
Every job on the self-hosted runners mounts the share read-write, pull requests included, and the
pods cannot be told apart at mount time (a runner pod is created before GitHub hands it a job, the
runner user holds sudo, and the Docker set's privileged `dind` sidecar is root on the node). So a
pull-request job can write ANY path here — a manifest, an archive, a planted attempt `999/` under
a trunk run's name, a whole extra name matching a trunk consumer's pattern — and a digest read
back from the share proves only that the share is self-consistent. What a pull request CANNOT do
is add an artifact to ANOTHER run's GitHub artifact list: the runtime token that uploads one is
scoped to its own run. That list is the run's own, unforgeable channel, so:

  * every upload on a trusted event (anything but `pull_request`) also publishes a tiny GitHub
    artifact, its SEAL, named `ci-seal-<name>@a<attempt>@<archive sha256>` — the digest the
    producing job computed from its own local archive, never one read back from the share;
  * every read on a trusted event (`--seals auto`, the default) selects ONLY what the source run
    sealed: the newest SEALED attempt (a planted later attempt is never chosen), only SEALED names
    (a planted extra name never joins a pattern), and the manifest's digest must be one the seal
    names (a forged manifest or archive is RED, never a fallback to an older attempt).

Seals come from the action's own download of this run's seal artifacts (`--seals-dir`, the runtime
token, no permission needed) or, for another run and for direct callers, from the REST listing
(`actions: read` through CI_ARTIFACT_GITHUB_TOKEN / GH_TOKEN / GITHUB_TOKEN). A pull request's own
reads are unchanged: its run is the attacker's to write anyway. Runs CREATED before SEALED_SINCE
carry no seals by construction; a cross-run read of one is allowed with a warning until they expire.
"""
from __future__ import annotations

import argparse
import contextlib
import fcntl
import fnmatch
import glob
import gzip
import hashlib
import importlib.util
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import sys
import tarfile
import tempfile
import time


SPEC = importlib.util.spec_from_file_location(
    "ci_artifact_store", Path(__file__).with_name("ci-artifact-store.py"))
STORE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(STORE)
Red = STORE.Red
SCHEMA = "meshweaver.ci-run-artifact/1"
NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._ ()+-]{0,239}$")
REPO_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9][A-Za-z0-9_.-]*$")
DIGEST_RE = re.compile(r"^[a-f0-9]{64}$")
SEAL_SCHEMA = "meshweaver.ci-run-artifact-seal/1"
SEAL_PREFIX = "ci-seal-"
SEAL_NAME_RE = re.compile(r"^ci-seal-(?P<name>.+)@a(?P<attempt>[1-9][0-9]{0,8})@(?P<digest>[a-f0-9]{64})$")
# The event whose reads stay unsealed: a pull request's run is its author's to write anyway.
# pull_request_target too: such a run may execute the pull request's code, so its seals would vouch for
# pull-request bytes. It seals nothing and its reads are held to nothing, like a pull request's.
UNSEALED_EVENTS = frozenset({"pull_request", "pull_request_target"})
# When sealing reached the producers (the upload action at Systemorph/MeshWeaver main). A run created
# before it has no seals by construction; a CROSS-run read of one is allowed, loudly, until it expires
# (named artifacts live 1..90 days). A same-run read is always strict.
SEALED_SINCE = "2026-12-14T00:00:00Z"

# 🚨 AN EXACT-NAME MISS IS INFRA, NOT A CODE FINDING (policy `report-a-cascade-once`, ReadingCiSignals →
# "An artifact-store miss is NOT MEASURED"). The consumer runs only after its producer finished
# (`needs:`), so a producer that SUCCEEDED has published — a miss then says something about the
# shared store (a cifs client's cached view, a prune, another share behind the same mount path),
# never about the diff. One mechanical re-read after this pause, then the miss is reported as
# NOT MEASURED with what the store DID hold for that name. Nobody files it by hand: the repository's
# main-build ledger lane (node-repo-ci-failure.yml) runs `ci-failure-ledger.py --artifact-misses`,
# which reads the red jobs' logs for the line `main` prints below and keeps ONE `ci-artifact-store-miss`
# ledger issue — appended per red run, closed by the next green `main` (MISS_LEDGER names it).
# A consumer whose producer FAILED must not get here at all: it reports the producer's red once
# (ci-cascade-verdict.py) instead of downloading what was never written.
MISS_RECHECK_SECONDS = 20
# The ledger KEY is ci-failure-ledger.py's MISS_LABEL + MISS_TITLE; test_ci_run_artifacts.py proves
# the label named here and the line printed below are the ones that script files on and matches.
MISS_LEDGER_LABEL = "ci-artifact-store-miss"
MISS_LEDGER = (f"filed automatically on this repository's `{MISS_LEDGER_LABEL}` ledger issue by its main "
               "build's ci-failure lane — nothing to copy anywhere by hand")
MISS_TITLE = "NOT MEASURED — artifact store miss"


class StoreMiss(Red):
    """An exact-name artifact the store does not hold, after one re-read: INFRA, never a code red."""


def boolean(value: str | bool) -> bool:
    """Accept action inputs' true/false strings as well as bare CLI switches."""
    if isinstance(value, bool):
        return value
    if value.lower() in ("true", "false"):
        return value.lower() == "true"
    raise argparse.ArgumentTypeError("expected true or false")


def safe_name(name: str) -> str:
    if not NAME_RE.fullmatch(name) or name in (".", ".."):
        raise Red("artifact name must be 1-240 plain characters, without separators or wildcards")
    return name


def safe_member(name: str) -> str:
    parts = PurePosixPath(name).parts
    if (not name or name.startswith("/") or "\\" in name or "\x00" in name
            or any(p in (".", "..") for p in name.split("/"))
            or any(":" in p for p in parts)):
        raise Red("archive contains an unsafe relative path")
    return name


def no_links(path: Path, stop: Path) -> None:
    """Reject a link in a path being read or written, including the final component."""
    current = path
    while current != stop:
        if current.is_symlink():
            raise Red("artifact path contains a symbolic link")
        if current == current.parent:
            raise Red("artifact path escaped its root")
        current = current.parent


@contextlib.contextmanager
def attempt_lock(folder: Path, attempt: int, blocking: bool = True):
    """Coordinate publishers and expiry cleanup through a stable, never-pruned lock inode.

    The shared mount must support cross-runner flock; infrastructure proves that before enabling
    its pruner. Cleanup uses the same path with LOCK_NB and rereads expiry while holding the lock.
    No polling, lock-file deletion, or stale-lock heuristic is involved: the OS releases the lock.
    """
    locks = folder / ".locks"
    lock = locks / f"{attempt}.lock"
    no_links(lock, folder)
    locks.mkdir(exist_ok=True)
    with lock.open("a+b") as stream:
        fcntl.flock(stream.fileno(), fcntl.LOCK_EX | (0 if blocking else fcntl.LOCK_NB))
        try:
            yield
        finally:
            fcntl.flock(stream.fileno(), fcntl.LOCK_UN)


def lines(values: list[str]) -> list[str]:
    return [line.strip() for value in values for line in value.splitlines() if line.strip()]


def absolute(pattern: str, cwd: Path) -> str:
    return os.path.abspath(os.path.join(cwd, os.path.expanduser(pattern)))


def search_root(pattern: str) -> Path:
    parts = Path(pattern).parts
    for i, part in enumerate(parts):
        if glob.has_magic(part):
            return Path(*parts[:i])
    path = Path(pattern)
    return path if path.is_dir() else path.parent


def collect(paths: list[str], excludes: list[str], include_hidden: bool,
            cwd: Path) -> dict[str, Path]:
    """Return archive-relative names with GHA's common search ancestor semantics."""
    positive, negative = [], list(excludes)
    for pattern in lines(paths):
        (negative if pattern.startswith("!") else positive).append(
            pattern[1:] if pattern.startswith("!") else pattern)
    if not positive:
        raise Red("upload needs at least one positive path")
    positive = [absolute(p, cwd) for p in positive]
    negative = [absolute(p, cwd) for p in lines(negative)]
    root = Path(os.path.commonpath([str(search_root(p)) for p in positive]))
    excluded: set[Path] = set()
    for pattern in negative:
        for match in glob.glob(pattern, recursive=True, include_hidden=True):
            path = Path(match)
            excluded.add(path)
            if path.is_dir() and not path.is_symlink():
                excluded.update(path.rglob("*"))
    selected: dict[str, Path] = {}
    for pattern in positive:
        for match in sorted(glob.glob(pattern, recursive=True, include_hidden=include_hidden)):
            path = Path(match)
            candidates = [path]
            if path.is_dir() and not path.is_symlink():
                candidates = sorted(path.rglob("*"))
            for candidate in candidates:
                if candidate in excluded:
                    continue
                relative = candidate.relative_to(root).as_posix()
                if relative == "." and candidate.is_symlink():
                    raise Red("upload root is a symbolic link")
                if not include_hidden and any(p.startswith(".") for p in Path(relative).parts):
                    continue
                no_links(candidate, root.parent)
                if candidate.is_dir():
                    continue
                if not candidate.is_file():
                    raise Red("upload matched a special file; only regular files are supported")
                selected[safe_member(relative)] = candidate
    return dict(sorted(selected.items()))


def archive_files(files: dict[str, Path], archive: Path, compression: int) -> list[dict]:
    inventory = []
    with archive.open("wb") as raw, gzip.GzipFile(
            filename="", mode="wb", fileobj=raw, compresslevel=compression, mtime=0) as gz:
        with tarfile.open(fileobj=gz, mode="w", format=tarfile.PAX_FORMAT) as tar:
            for name, source in files.items():
                safe_member(name)
                source_stat = source.stat()
                mode = stat.S_IMODE(source_stat.st_mode) & 0o777
                info = tarfile.TarInfo(name)
                info.size, info.mode, info.mtime = source_stat.st_size, mode, 0
                with source.open("rb") as stream:
                    tar.addfile(info, stream)
                inventory.append({"path": name, "size": info.size, "mode": mode})
    return inventory


def patterns(pattern: str) -> list[str]:
    """Brace alternation used by module-bundle-MeshWeaver.{AI,Maps,...} callers."""
    match = re.search(r"\{([^{}]+)\}", pattern)
    if not match:
        return [pattern]
    return [part for option in match.group(1).split(",")
            for part in patterns(pattern[:match.start()] + option + pattern[match.end():])]


class Unsealed(Red):
    """Bytes under a name the source run never sealed, or that differ from what it sealed."""


def seal_name(name: str, attempt: int, digest: str) -> str:
    """The GitHub artifact name that seals one upload: the name, the attempt and the digest."""
    if not DIGEST_RE.fullmatch(digest) or attempt < 1:
        raise Red("a seal needs a positive attempt and a sha256 digest")
    return f"{SEAL_PREFIX}{safe_name(name)}@a{attempt}@{digest}"


def parse_seal_name(text: str) -> "tuple[str, int, str] | None":
    """(name, attempt, digest) for a well-formed seal name, else None."""
    match = SEAL_NAME_RE.fullmatch(text or "")
    if not match or not NAME_RE.fullmatch(match["name"]) or match["name"] in (".", ".."):
        return None
    return match["name"], int(match["attempt"]), match["digest"]


def seal_glob(name: str = "", pattern: str = "") -> str:
    """The artifact glob that fetches the seals a name or pattern download needs (a superset is safe:
    the reader matches exact names)."""
    if name:
        return SEAL_PREFIX + re.sub(r"([()+])", r"\\\1", safe_name(name)) + "@*"
    if pattern and "\n" not in pattern:
        return SEAL_PREFIX + pattern + "@*"
    return SEAL_PREFIX + "*"


def seals_required(mode: str, event: "str | None" = None) -> bool:
    """`auto`: required on every event but a pull request (and off outside Actions)."""
    if mode in ("required", "off"):
        return mode == "required"
    event = os.environ.get("GITHUB_EVENT_NAME", "") if event is None else event
    return bool(event) and event not in UNSEALED_EVENTS


class Seals:
    """What one run sealed: (name, attempt) -> the digests its producing jobs computed."""

    def __init__(self, entries: "dict[tuple[str, int], set[str]]", source: str):
        self.entries, self.source = entries, source

    def add(self, name: str, attempt: int, digest: str) -> None:
        self.entries.setdefault((name, attempt), set()).add(digest)

    def names(self) -> "set[str]":
        return {name for name, _ in self.entries}

    def attempts(self, name: str, at_most: int) -> "list[int]":
        return sorted((a for n, a in self.entries if n == name and a <= at_most), reverse=True)

    @classmethod
    def from_dir(cls, directory: Path, repository: str, run_id: str) -> "Seals":
        """Seal files the action downloaded from THIS run's GitHub artifacts (runtime token)."""
        seals = cls({}, f"this run's seal artifacts ({directory})")
        if not directory.is_dir():
            return seals
        for path in sorted(directory.rglob("*.json")):
            try:
                doc = json.loads(path.read_text())
                if (doc.get("schema") != SEAL_SCHEMA or doc.get("repository") != repository
                        or str(doc.get("runId")) != str(run_id)):
                    continue
                parsed = parse_seal_name(seal_name(doc["name"], int(doc["attempt"]), doc["archiveSha256"]))
            except (OSError, ValueError, KeyError, TypeError, Red):
                continue
            if parsed:
                seals.add(*parsed)
        return seals

    @classmethod
    def from_github(cls, repository: str, run_id: str, token: str, rest=None) -> "tuple[Seals, dict]":
        """(seals, the run's REST record) from the REST listing of that run's artifacts."""
        if rest is None:
            sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
            try:
                import ghrest as rest  # noqa: PLC0415 — only a sealed read needs GitHub at all
            except ImportError as ex:
                raise Red("a sealed read needs ghrest.py beside this script (fetch it with the "
                          "script when it is fetched one file at a time)") from ex
        try:
            run = rest.get(f"repos/{repository}/actions/runs/{run_id}", token)
            seals = cls({}, f"run {run_id}'s GitHub artifact list")
            url: "str | None" = f"repos/{repository}/actions/runs/{run_id}/artifacts?per_page=100"
            for _ in range(200):
                with rest.request(url, token) as response:
                    page = json.loads(response.read().decode("utf-8"))
                    url = rest.next_link(response.headers.get("Link"))
                for item in page.get("artifacts", []):
                    if item.get("expired") or str((item.get("workflow_run") or {}).get("id")) != str(run_id):
                        continue
                    parsed = parse_seal_name(item.get("name", ""))
                    if parsed:
                        seals.add(*parsed)
                if not url:
                    return seals, run if isinstance(run, dict) else {}
            raise Red(f"run {run_id} lists more artifacts than a seal read will page through")
        except Red:
            raise
        except Exception as ex:  # HTTPError / URLError / a malformed answer — never "no seals"
            raise Red(f"could not read run {run_id}'s seals from GitHub ({type(ex).__name__}: "
                      f"{str(ex)[:200]}) — a trusted read needs `actions: read` on its token") from ex


def github_token() -> str:
    for variable in ("CI_ARTIFACT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"):
        if os.environ.get(variable, "").strip():
            return os.environ[variable].strip()
    return ""


class Artifacts:
    """One run's named-artifact namespace, backed by an already mounted FileStore."""

    def __init__(self, store: str, repository: str, run_id: str, attempt: int,
                 expect_store_id: str | None = None, seals: "Seals | None" = None):
        if not REPO_RE.fullmatch(repository or ""):
            raise Red("repository must be owner/name")
        if not re.fullmatch(r"[1-9][0-9]*", str(run_id)) or attempt < 1:
            raise Red("run-id and attempt must be positive integers")
        if not store.startswith("file:"):
            raise Red("named artifacts currently require file:<mounted directory>; no fallback is allowed")
        root = Path(store[5:])
        if not root.is_absolute() or not root.is_dir():
            raise Red("artifact store must name an existing absolute mounted directory")
        self.store = STORE.make_store("file:" + str(root.resolve()))
        self.expect_store_id = expect_store_id
        # Check BEFORE even the writable-root probe: an empty collection on the wrong share
        # must not be accepted as evidence that the producer published nothing (#4761).
        self.store.require_store_id(self.expect_store_id)
        unavailable = self.store.reachable()
        if unavailable:
            raise Red(f"artifact store is unavailable: {unavailable}")
        self.repository, self.run_id, self.attempt = repository, str(run_id), attempt
        self.seals = seals
        self.prefix = f"named/{repository}/{run_id}/artifacts"
        self.root = self.store.root
        no_links(self.root / self.prefix, self.root)

    def name_prefix(self, name: str) -> str:
        return self.prefix + "/" + hashlib.sha256(safe_name(name).encode()).hexdigest()

    def upload(self, name: str, files: dict[str, Path], compression: int = 6,
               retention: int = 7, overwrite: bool = False) -> dict:
        self.store.require_store_id(self.expect_store_id)
        if not files:
            raise Red("cannot publish an empty artifact")
        if not 1 <= retention <= 90:
            raise Red("artifact retention must be between 1 and 90 days")
        prefix = self.name_prefix(name)
        folder = self.root / prefix
        no_links(folder, self.root)
        folder.mkdir(parents=True, exist_ok=True)
        # Advertise in-flight work BEFORE producing any bytes. The pruner preserves active
        # stages, and deletes expired attempts individually rather than deleting name families.
        with tempfile.TemporaryDirectory(prefix="ci-artifact-") as temp, \
                tempfile.TemporaryDirectory(prefix=".publish-", dir=folder) as staging:
            stage = Path(staging)
            archive = Path(temp) / "artifact.tar.gz"
            inventory = archive_files(files, archive, compression)
            digest = STORE.sha256_file(archive)
            key = f"{prefix}/objects/{self.attempt}/{digest}.tar.gz"
            no_links(self.root / key, self.root)
            with attempt_lock(folder, self.attempt):
                locator = self.store.put(key, archive, expect_store_id=self.expect_store_id)
                now = time.time()
                manifest = {"schema": SCHEMA, "repository": self.repository,
                            "runId": self.run_id, "attempt": self.attempt, "name": name,
                            "archiveSha256": digest, "archiveBytes": archive.stat().st_size,
                            "locator": locator, "files": inventory, "createdAt": now,
                            "expiresAt": now + retention * 86400, "retentionDays": retention}
                destination = folder / str(self.attempt)
                staged_manifest = stage / "manifest.json"
                staged_manifest.write_text(json.dumps(manifest, sort_keys=True) + "\n")
                try:
                    os.rename(stage, destination)
                except OSError:
                    if not destination.is_dir():
                        raise
                    old = self.read_manifest(destination / "manifest.json", name)
                    if old["archiveSha256"] == digest:
                        return old
                    if not overwrite:
                        raise Red("artifact name already published in this attempt; overwrite must be explicit")
                    os.replace(staged_manifest, destination / "manifest.json")
                return manifest

    def read_manifest(self, path: Path, name: str | None = None) -> dict:
        no_links(path, self.root)
        try:
            doc = json.loads(path.read_text())
            if (doc["schema"] != SCHEMA or doc["repository"] != self.repository
                    or doc["runId"] != self.run_id or str(doc["attempt"]) != path.parent.name
                    or not isinstance(doc["attempt"], int) or doc["attempt"] < 1
                    or not DIGEST_RE.fullmatch(doc["archiveSha256"])
                    or (name is not None and doc["name"] != name)):
                raise ValueError("identity mismatch")
            prefix = self.name_prefix(doc["name"])
            if path.parent.parent != self.root / prefix:
                raise ValueError("name does not match its directory")
            expected = (f"{self.store.spec}/{prefix}/objects/{doc['attempt']}/"
                        f"{doc['archiveSha256']}.tar.gz#sha256={doc['archiveSha256']}")
            if doc["locator"] != expected or not isinstance(doc["files"], list) or not doc["files"]:
                raise ValueError("invalid archive declaration")
            names = set()
            for entry in doc["files"]:
                member = safe_member(entry["path"])
                if member in names or type(entry["size"]) is not int or entry["size"] < 0:
                    raise ValueError("invalid inventory")
                if type(entry["mode"]) is not int or not 0 <= entry["mode"] <= 0o777:
                    raise ValueError("invalid mode")
                names.add(member)
            if type(doc["archiveBytes"]) is not int or doc["archiveBytes"] <= 0:
                raise ValueError("invalid archive size")
            if not isinstance(doc["expiresAt"], (int, float)):
                raise ValueError("invalid expiry")
            return doc
        except (KeyError, ValueError, TypeError, OSError) as ex:
            raise Red("artifact manifest is invalid or unreadable") from ex

    def list(self, name: str = "", pattern: str = "", include_expired: bool = False) -> list[dict]:
        self.store.require_store_id(self.expect_store_id)
        if self.seals is not None:
            return self.sealed_list(name, pattern, include_expired)
        if name:
            folders = [self.root / self.name_prefix(name)]
        else:
            base = self.root / self.prefix
            folders = sorted(base.iterdir()) if base.is_dir() else []
        selected = []
        for folder in folders:
            no_links(folder, self.root)
            if not folder.is_dir():
                continue
            attempts = [p for p in folder.iterdir() if p.name.isdigit()
                        and 0 < int(p.name) <= self.attempt]
            if not attempts:
                continue
            latest = max(attempts, key=lambda p: int(p.name))
            doc = self.read_manifest(latest / "manifest.json", name or None)
            expired = doc["expiresAt"] <= time.time()
            if expired and not include_expired:
                continue
            if pattern and not any(fnmatch.fnmatchcase(doc["name"], p) for p in patterns(pattern)):
                continue
            selected.append(dict(doc, expired=expired) if include_expired else doc)
        return sorted(selected, key=lambda doc: doc["name"])

    def sealed_list(self, name: str, pattern: str, include_expired: bool) -> list[dict]:
        """What the run SEALED, read from the share and held to the seal (Memex#1287).

        Names come from the seals, never from the share's directories, so a planted extra name
        cannot join a pattern; the attempt is the newest SEALED one at or below this read's, so a
        planted later attempt is never chosen; and that attempt's manifest must carry a digest the
        seal names — a mismatch is RED, never a quiet fall-back to an older attempt."""
        assert self.seals is not None
        selected = []
        for candidate in sorted(self.seals.names()):
            if name and candidate != name:
                continue
            if pattern and not any(fnmatch.fnmatchcase(candidate, p) for p in patterns(pattern)):
                continue
            attempts = self.seals.attempts(candidate, self.attempt)
            if not attempts:
                continue
            manifest = self.root / self.name_prefix(candidate) / str(attempts[0]) / "manifest.json"
            no_links(manifest, self.root)
            if not manifest.is_file():
                continue  # sealed but absent: an exact name reports the miss, a pattern its own count
            doc = self.read_manifest(manifest, candidate)
            sealed = self.seals.entries[(candidate, attempts[0])]
            if doc["archiveSha256"] not in sealed:
                raise Unsealed(
                    f"artifact '{candidate}' attempt {attempts[0]} on the share names archive "
                    f"{doc['archiveSha256']}, but run {self.run_id} sealed {sorted(sealed)} for it "
                    f"({self.seals.source}) — the bytes were replaced after the producer wrote them. "
                    "Refused: a trusted run reads only what its source run sealed (Systemorph/Memex#1287)")
            expired = doc["expiresAt"] <= time.time()
            if expired and not include_expired:
                continue
            selected.append(dict(doc, expired=expired) if include_expired else doc)
        return selected

    def verified_archive(self, doc: dict, destination: Path) -> list[tarfile.TarInfo]:
        key, _ = STORE.split_locator(doc["locator"], self.store.spec)
        no_links(self.root / key, self.root)
        self.store.get(doc["locator"], destination, expect_store_id=self.expect_store_id)
        if destination.stat().st_size != doc["archiveBytes"]:
            raise Red("artifact archive size differs from its manifest")
        with tarfile.open(destination, "r:gz") as tar:
            members = tar.getmembers()
            actual = []
            for member in members:
                safe_member(member.name)
                if not member.isfile():
                    raise Red("artifact archive contains a link, directory, or special file")
                actual.append({"path": member.name, "size": member.size, "mode": member.mode})
            if actual != doc["files"]:
                raise Red("artifact archive inventory differs from its manifest")
        return members

    def what_the_store_holds(self, name: str) -> str:
        """Why an exact name missed, from what the store DOES hold for it — the four known shapes."""
        folder = self.root / self.name_prefix(name)
        if not folder.is_dir():
            return ("the store holds NOTHING under this name for this run (no upload reached this "
                    "share: the producer did not publish it, or published to another share)")
        attempts = sorted(int(p.name) for p in folder.iterdir() if p.name.isdigit())
        staging = [p.name for p in folder.iterdir() if p.name.startswith(".publish-")]
        later = [a for a in attempts if a > self.attempt]
        earlier = [a for a in attempts if a <= self.attempt]
        if staging and not earlier:
            return (f"an upload is still IN FLIGHT ({len(staging)} staging folder(s)) and none is "
                    "published — the producer's upload had not completed when this job read")
        if later and not earlier:
            return (f"published only by LATER attempt(s) {later}, and this job reads attempt "
                    f"{self.attempt} — the wrong attempt number was asked for")
        for attempt in sorted(earlier, reverse=True):
            manifest = folder / str(attempt) / "manifest.json"
            if not manifest.is_file():
                return f"attempt {attempt} has a folder but NO manifest (a partial or pruned publication)"
            try:
                doc = json.loads(manifest.read_text())
                if doc.get("expiresAt", 0) <= time.time():
                    return f"attempt {attempt} was published but has EXPIRED (retention prune window)"
            except (OSError, ValueError):
                return f"attempt {attempt}'s manifest is unreadable"
        return (f"attempts {attempts} are present and readable now — the first read did not see "
                "them (a stale view of the shared mount)")

    def download(self, destination: Path, name: str = "", pattern: str = "",
                 merge_multiple: bool = False, recheck_seconds: float | None = None) -> int:
        selected = self.list(name, pattern)
        if not selected and name and self.seals is not None and not self.seals.attempts(name, self.attempt):
            # Unsealed bytes under the name are not a stale view of the share: a re-read cannot seal them.
            folder = self.root / self.name_prefix(name)
            if folder.is_dir() and any(p.name.isdigit() for p in folder.iterdir()):
                raise Unsealed(
                    f"the share holds '{name}' for run {self.run_id}, but that run sealed no attempt "
                    f"of it ({self.seals.source}) — bytes no job of the run vouched for (planted, uploaded "
                    "by a producer that predates sealing, or this job's seal download failed — see the step "
                    "before this one). Refused: a trusted run reads only "
                    "what its source run sealed (Systemorph/Memex#1287). Re-run the WHOLE run so its "
                    "producers seal what they upload")
        if not selected and name:
            # ONE mechanical re-read: the producer finished before this job started, so a miss on
            # the first read may be this runner's cached view of the share. Never a loop.
            time.sleep(MISS_RECHECK_SECONDS if recheck_seconds is None else recheck_seconds)
            selected = self.list(name, pattern)
            if not selected:
                # 🚨 Name the STORE, not just the absence (#4761). This layer rides on the same
                # FileStore, and `file:<dir>` is a path: two runner pools can mount two different
                # shares behind it, in which case a producer's artifact is genuinely absent here and
                # nothing about the message would have said so.
                raise StoreMiss(
                    "no artifact matches this repository, run, attempt and name after one re-read — "
                    f"{self.what_the_store_holds(name)}. This runner's {self.store.spec} is "
                    f"{self.store.store_id()}, and the job that uploaded prints its own identity "
                    "beside its `store: wrote` line. INFRA, not a code finding: nothing in the diff "
                    f"was measured by this job. A red `main` run carrying this miss is {MISS_LEDGER}")
        if not selected:
            if name:  # unreachable: an exact-name miss raised above
                raise StoreMiss("no artifact matches this repository, run, attempt and name")
            # Pattern/all downloads are collections: an empty collection is valid, as in
            # actions/download-artifact. The constructor and list still validate the store
            # and manifests; unavailable/corrupt storage must never become an empty success.
            return 0
        destination = Path(os.path.abspath(destination))
        if destination.is_symlink():
            raise Red("artifact destination is a symbolic link")
        # Existing ancestors are chosen by the caller, and may include macOS /var -> /private/var.
        # Resolve those once; never follow a link at or BELOW the chosen extraction root.
        destination = destination.parent.resolve() / destination.name
        no_links(destination, destination.parent)
        total = 0
        with tempfile.TemporaryDirectory(prefix="ci-artifact-download-") as temp:
            archives = []
            # Verify ALL archives first, so a corrupt later artifact cannot leave a partial merge.
            for index, doc in enumerate(selected):
                archive = Path(temp) / f"{index}.tar.gz"
                self.verified_archive(doc, archive)
                target = destination if name or merge_multiple else destination / doc["name"]
                for entry in doc["files"]:
                    no_links(target / entry["path"], destination.parent)
                archives.append((doc, archive, target))
            for doc, archive, target in archives:
                with tarfile.open(archive, "r:gz") as tar:
                    for member in tar.getmembers():
                        out = target / member.name
                        out.parent.mkdir(parents=True, exist_ok=True)
                        no_links(out, destination.parent)
                        descriptor, temp_name = tempfile.mkstemp(prefix=".artifact-", dir=out.parent)
                        staged = Path(temp_name)
                        try:
                            with os.fdopen(descriptor, "wb") as output, tar.extractfile(member) as source:
                                shutil.copyfileobj(source, output)
                            staged.chmod(member.mode)
                            os.replace(staged, out)
                        finally:
                            staged.unlink(missing_ok=True)
                        total += 1
        return total


def emit(name: str, value: str | int) -> None:
    print(f"{name}={value}")
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a") as stream:
            stream.write(f"{name}={value}\n")


def parser() -> argparse.ArgumentParser:
    cli = argparse.ArgumentParser(description=__doc__)
    commands = cli.add_subparsers(dest="command", required=True)
    for verb in ("upload", "download", "list", "probe"):
        command = commands.add_parser(verb)
        command.add_argument("--store", required=True)
        command.add_argument("--expect-store-id", default=None, help=STORE.EXPECT_HELP)
        command.add_argument("--repository", default=os.environ.get("GITHUB_REPOSITORY", ""))
        command.add_argument("--run-id", default=os.environ.get("GITHUB_RUN_ID", ""))
        command.add_argument("--attempt", type=int)
        command.add_argument("--name", required=verb in ("upload", "probe"), default="")
        if verb == "upload":
            command.add_argument("--path", action="append", required=True)
            command.add_argument("--exclude", action="append", default=[])
            command.add_argument("--if-no-files-found", choices=("warn", "error", "ignore"), default="warn")
            command.add_argument("--include-hidden-files", type=boolean, nargs="?", const=True, default=False)
            command.add_argument("--overwrite", type=boolean, nargs="?", const=True, default=False)
            command.add_argument("--compression-level", type=int, choices=range(10), default=6)
            command.add_argument("--retention-days", type=int, default=7)
            command.add_argument("--seal-out", default="",
                                 help="write this upload's seal file into DIR and emit seal-name / seal-path "
                                      "(the upload action publishes it as a GitHub artifact of the run)")
        else:
            command.add_argument("--seals", choices=("auto", "required", "off"),
                                 default=os.environ.get("CI_ARTIFACT_SEALS", "auto"),
                                 help="hold the read to the source run's seals: auto = on every event but "
                                      "pull_request (Systemorph/Memex#1287)")
            command.add_argument("--seals-dir", default="",
                                 help="seal files of THIS run, downloaded by the action; otherwise the "
                                      "REST listing of the source run is read")
        if verb in ("download", "list"):
            command.add_argument("--pattern", default="")
            if verb == "download":
                command.add_argument("--path", default=".")
                command.add_argument("--merge-multiple", type=boolean, nargs="?", const=True, default=False)
            else:
                command.add_argument("--include-expired", type=boolean, nargs="?", const=True, default=False)
    return cli


def write_seal(directory: Path, doc: dict) -> None:
    """The seal file of one upload: what the producing job computed, for the action to publish."""
    name = seal_name(doc["name"], int(doc["attempt"]), doc["archiveSha256"])
    directory.mkdir(parents=True, exist_ok=True)
    seal = {"schema": SEAL_SCHEMA, "repository": doc["repository"], "runId": str(doc["runId"]),
            "attempt": int(doc["attempt"]), "name": doc["name"], "archiveSha256": doc["archiveSha256"]}
    # One file per seal, named by the seal, so a merge-multiple download of many seals never collides.
    path = directory / (hashlib.sha256(name.encode()).hexdigest()[:32] + ".json")
    path.write_text(json.dumps(seal, sort_keys=True) + "\n")
    emit("seal-name", name)
    emit("seal-path", str(path))


def resolve_seals(args, rest=None, now: "str | None" = None) -> "Seals | None":
    """The seals a read is held to, or None when it is not held (a pull request, outside Actions, or a
    cross-run read of a run created before sealing existed — said, never silent)."""
    if not seals_required(args.seals):
        return None
    if args.seals_dir:
        return Seals.from_dir(Path(args.seals_dir), args.repository, str(args.run_id))
    token = github_token()
    if not token:
        raise Red("this read runs on a trusted event and must be held to the source run's seals, but no "
                  "seals directory was given and no GitHub token is in CI_ARTIFACT_GITHUB_TOKEN / GH_TOKEN "
                  "/ GITHUB_TOKEN to read them (Systemorph/Memex#1287)")
    seals, run = Seals.from_github(args.repository, str(args.run_id), token, rest)
    created = str(run.get("created_at") or "")
    # The pre-sealing allowance is for a TRUSTED source run only: a pull request's run never seals,
    # so reading one from a trusted run is refused whenever it was created.
    if created and created < SEALED_SINCE and not seals.entries and run.get("event") not in UNSEALED_EVENTS:
        # STDERR, never stdout: `list` answers its JSON on stdout, and a caller parses all of it
        # (node-repo-publication-base.py store_listing). On stdout this line made every trusted
        # cross-run listing of a pre-sealing run "an invalid listing" and reddened every main run.
        print(f"::warning title=Unsealed source run::run {args.run_id} was created {created}, before "
              f"producers sealed their uploads ({SEALED_SINCE}); its artifacts are read WITHOUT the seal "
              "check (Systemorph/Memex#1287) — this ends as those runs expire", file=sys.stderr)
        return None
    return seals


def main(argv: list[str] | None = None) -> int:
    args = parser().parse_args(argv)
    try:
        attempt = args.attempt
        if attempt is None:
            # A cross-run consumer asks for the source run's latest publication, not this run's
            # attempt number. Same-run composite actions always pass the attempt explicitly.
            same_run = (args.run_id == os.environ.get("GITHUB_RUN_ID")
                        and args.repository == os.environ.get("GITHUB_REPOSITORY"))
            attempt = (int(os.environ.get("GITHUB_RUN_ATTEMPT", "1"))
                       if same_run or args.command == "upload" else sys.maxsize)
        seals = None if args.command == "upload" else resolve_seals(args)
        artifacts = Artifacts(args.store, args.repository, args.run_id, attempt,
                              expect_store_id=args.expect_store_id, seals=seals)
        if args.command == "upload":
            safe_name(args.name)
            if not 0 <= args.retention_days <= 90:
                raise Red("retention-days must be 0-90 (0 uses the 7-day default)")
            retention = args.retention_days or 7
            files = collect(args.path, args.exclude, args.include_hidden_files, Path.cwd())
            if not files:
                if args.if_no_files_found == "error":
                    raise Red("no regular files matched the upload paths")
                if args.if_no_files_found == "warn":
                    print("::warning::no regular files matched; no artifact was published")
                emit("store-id", artifacts.store.store_id())
                emit("file-count", 0)
                return 0
            doc = artifacts.upload(args.name, files, args.compression_level,
                                   retention, args.overwrite)
            emit("artifact-id", "")  # It is not a GitHub artifact and has no GitHub id.
            emit("artifact-digest", doc["archiveSha256"])
            emit("artifact-url", "")  # A file locator is not a browser URL.
            emit("artifact-locator", doc["locator"])
            emit("store-id", artifacts.store.store_id())
            emit("file-count", len(doc["files"]))
            if args.seal_out:
                write_seal(Path(args.seal_out), doc)
        elif args.command == "download":
            if args.name and args.pattern:
                raise Red("choose name or pattern, not both")
            count = artifacts.download(Path(args.path), args.name, args.pattern, args.merge_multiple)
            emit("store-id", artifacts.store.store_id())
            emit("download-path", str(Path(args.path).resolve()))
            emit("file-count", count)
        elif args.command == "list":
            print(json.dumps(artifacts.list(args.name, args.pattern, args.include_expired), sort_keys=True))
        else:
            docs = artifacts.list(args.name)
            if not docs:
                return 1
            with tempfile.TemporaryDirectory(prefix="ci-artifact-probe-") as temp:
                artifacts.verified_archive(docs[0], Path(temp) / "artifact.tar.gz")
            emit("present", "true")
        return 0
    except Unsealed as ex:
        print(f"::error title=Unsealed CI artifact::ci-run-artifacts: {ex}", file=sys.stderr)
        return 1
    except StoreMiss as ex:
        print(f"::error title={MISS_TITLE}::ci-run-artifacts: {MISS_TITLE} (infra) — {ex}", file=sys.stderr)
        return 1
    except (Red, OSError, tarfile.TarError, EOFError) as ex:
        print(f"::error::ci-run-artifacts: {ex}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
