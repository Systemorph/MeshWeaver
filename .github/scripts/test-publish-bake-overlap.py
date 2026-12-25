#!/usr/bin/env python3
"""EXECUTE publish-bake-bundles.sh with TWO publishers on one prefix, and prove what gets sealed.

WHY
---
`prebuilt-bundles/<framework-identity>/plugins/` has TWO writers: core CD's `plugins-bake` job
(publishing MeshWeaver.Plugins content at `gate.outputs.plugins_sha`) and the MeshWeaver.Plugins
satellite's own `publish-bake` (publishing its own head). Both call this one script, and they
resolve the SAME framework identity whenever the core surface has not changed between core's tip
and the satellite's pin — the ordinary case, because the identity is breaking-change-keyed.

Interleave them and `publish_one_target` seals a sentinel over a directory holding some of each
one's bytes: one seal, one generation, self-consistent to every consumer, and WRONG. #3460's
read-side generation cannot see it (there is nothing stale to refuse) and the boot seeder cannot
see it (the sentinel is present and every listed bundle exists). The first symptom is
`dependency record mismatch — built against mvid:…, live is mvid:…` on a portal that renders
nothing. MeshWeaver#3461.

Nothing executed this script's publish path before. It talks to Azure Files, it runs only on main
in five repositories, and the first execution of any edit to it is a production publish.

HOW IT STAYS HONEST
-------------------
* The REAL script is run, both times — a copy passes while the real thing rots. The `--script`
  option exists so the same cases can be run against the PRE-FIX script to prove they fail there;
  CI always runs them against the script beside this file.
* The verdict is read off THE BYTES on the fake share, never off the script's own log: each fixture
  bundle's content names the bake that produced it, so "the sealed directory holds bytes from two
  bakes" is a fact about the shelf, not a claim the script makes about itself.
* Three CONTROL cases must PASS (a settled publish, a republish of new content, an already-
  published skip). A harness whose only cases are failures cannot tell "the script refuses
  correctly" from "the script always refuses".
* Every case prints its denominator — files expected, files present, files per bake — and a case
  that finds ZERO files FAILS. A check that looked in the wrong place must go red, not green.
* The stub `az` refuses an argument shape or a `--query` it does not implement, so the script and
  the stub cannot drift apart silently: change the script's query and this harness goes red until
  the stub is taught the new one.

TWO I/O EDGES, TWO STUBS
------------------------
Since 2026-09-08 the script publishes and reads back through `publish-bake-files.py` — ONE process
per phase per target on the Azure SDK, replacing 46 + 46 CLI launches per target — and keeps `az`
only for the per-target decisions (does the sentinel exist, what does a marker say) and the rare
paths (unseal, release marker, architecture backfill). So the harness substitutes BOTH edges over
ONE filesystem share: the stub `az` on PATH, and a fake share backend the helper loads from
`PUBLISH_BAKE_FAKE_SHARE_BACKEND`. They read and write the same files and the same per-file
metadata, so a file the helper uploads is the file the stub's `exists`/`download` answers about.
The second-publisher hooks moved to the fake backend's `upload`, and the harness runs the upload
pool ONE wide so the plan order is the upload order and "hook onto architecture.txt" means what it
always meant; one control case runs the default pool width so the parallel path is exercised too.

WHAT THIS HARNESS CANNOT PROVE
------------------------------
The fake is not Azure Files. It reproduces the parts the script depends on — per-file metadata,
directories, the sentinel written last — and nothing else. Two things are asserted against the REAL
pieces instead: `sdk-check` imports the PINNED SDK the script installs and constructs the clients
the helper uses (no network), so an SDK surface move is red here and not in a production publish;
and the helper's TSV rendering — five fields, `-` for an absent stamp, `absent`/`error` never
disguised as "no digest" — is pinned by running the helper itself against the fake, because that
rendering is what the bash parse asserts a field count on. The lesson behind that case is older
than the helper: the first draft of the CLI-based read used a `--query` shape that knack rendered as
two LINES instead of two columns, so `$2` would have read empty for every file and the
postcondition would have refused every publication in the fleet — and the stub of the day said
nothing, because it was written to match the draft.

Beyond that the script fails CLOSED on an unreadable, empty or unexpectedly-shaped answer, so a
rendering change is a RED publish rather than a silent one.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
DEFAULT_SCRIPT = HERE / "publish-bake-bundles.sh"
HELPER = HERE / "publish-bake-files.py"

IDENTITY = "s0123456789abcdef0123456789abcdef"
SOURCE = "plugins"
ACCOUNT = "portalstore"
SHARE = "memex-data"
TARGET = f"{ACCOUNT}/{SHARE}"
DEST = f"prebuilt-bundles/{IDENTITY}/{SOURCE}"
SENTINEL = "_complete"
# Must match ShippedPrebuiltBundles.PublicationPointerFileName and the POINTER in the script.
POINTER = "_current"

BUNDLES = ["Chess.zip", "Edu.zip", "Store.zip"]
MODULES = ["MeshWeaver.AI.module.nupkg", "MeshWeaver.Maps.module.nupkg"]
# The platform surface the bake writes beside framework-mvid.txt (MeshWeaver#3651) — published
# beside _complete like the other markers, and OPTIONAL: a bake taken with an image that predates
# it publishes none, with a warning, and the gate reports the link check as undetermined.
SURFACE = "platform-surface.json"
# bundles + modules + modules/_index + source-commit.txt + platform-surface.json + architecture.txt
# + repository.txt
EXPECTED_FILES = len(BUNDLES) + len(MODULES) + 5
# 🚨 THE EXACT-RELEASE SURFACE (policy exact-release-surface): the surface the release gate links a
# landed module against lives at _releases/_surface/<release-version>, one per RELEASE — never in
# the publication `_current` names. Mirrors PublishedBundleCatalogue.ReleaseSurfaceDirectoryName.
RELEASES = "prebuilt-bundles/_releases"
RELEASE_SURFACES = f"{RELEASES}/_surface"
# Which read the GATE makes, for the cases that ask "what would the gate link against for release
# X". `release` is the contract (PublishedBundleCatalogue.ReleaseSurfaceOf); `pointer` is the read
# it replaced — the surface inside the generation `_current` names — kept ONLY so the interleaved
# different-surface regression can be shown to FAIL on it (`--gate-contract pointer`).
GATE_CONTRACT = "release"


# ────────────────────────────── the stub `az` ──────────────────────────────
# Written to disk and put first on PATH. It models exactly the surface publish-bake-bundles.sh
# uses, and it REFUSES anything else rather than shrugging: an unimplemented flag or query would
# otherwise let the script drift away from what this harness exercises.
STUB_AZ = r'''#!/usr/bin/env python3
import base64, hashlib, json, os, subprocess, sys
from pathlib import Path

ROOT = Path(os.environ["MOCK_AZ_ROOT"])

def die(msg):
    sys.stderr.write("stub-az: " + msg + "\n")
    sys.exit(64)

argv = sys.argv[1:]
if argv[:2] != ["storage"]:
    if len(argv) < 2 or argv[0] != "storage":
        die("only `az storage …` is modelled; got: " + " ".join(argv))
group, verb = argv[1], argv[2] if len(argv) > 2 else ""
opts, i = {}, 3
while i < len(argv):
    a = argv[i]
    if not a.startswith("--"):
        die("unexpected positional argument %r in: %s" % (a, " ".join(argv)))
    vals = []
    i += 1
    while i < len(argv) and not argv[i].startswith("--"):
        vals.append(argv[i]); i += 1
    # -o tsv arrives as `-o` `tsv` only when the caller writes it that way; the script uses `-o`.
    opts.setdefault(a, []).extend(vals)
# `-o tsv` is written as a short flag; normalise it.
raw = " ".join(argv)
out_tsv = " -o tsv" in raw

def flag(name, required=True):
    v = opts.get(name)
    if not v:
        if required:
            die("missing %s in: %s" % (name, raw))
        return None
    return v[0]

def share_root():
    return ROOT / flag("--account-name") / flag("--share-name")

def meta_path(p):
    return ROOT / ".meta" / flag("--account-name") / flag("--share-name") / (str(p) + ".json")

def emit(v):
    sys.stdout.write(v + "\n")

if group == "storage" and verb == "":
    die("no verb: " + raw)

sub = argv[1]          # directory | file
action = argv[2]       # exists | create | upload | download | delete | show
if sub == "directory":
    name = flag("--name")
    d = share_root() / name
    if action == "exists":
        if opts.get("--query", [""])[0] != "exists" or not out_tsv:
            die("only `--query exists -o tsv` is modelled for directory exists: " + raw)
        if os.environ.get("MOCK_AZ_FAIL_DIR_EXISTS"):
            sys.stderr.write("stub-az: simulated failure answering directory exists for %s\n" % name); sys.exit(1)
        emit("true" if d.is_dir() else "false"); sys.exit(0)
    if action == "create":
        d.mkdir(parents=True, exist_ok=True); sys.exit(0)
    die("unmodelled directory action %r" % action)

if sub != "file":
    die("unmodelled storage group %r" % sub)

path = flag("--path")

if action == "exists":
    if opts.get("--query", [""])[0] != "exists" or not out_tsv:
        die("only `--query exists -o tsv` is modelled for file exists: " + raw)
    emit("true" if (share_root() / path).is_file() else "false"); sys.exit(0)

if action == "upload":
    # Only the architecture BACKFILL still uploads through the CLI (unstamped, onto a sealed
    # incumbent); the publication itself goes through the helper and the fake backend below.
    src = Path(flag("--source"))
    dest_dir = share_root() / path
    # 🚨 The real CLI silently treats an EXTENSIONLESS --path as a DIRECTORY and appends the
    # source basename; the script relies on that for the markers it still uploads this way.
    # Model it by the same rule the script documents: an existing directory wins.
    if dest_dir.is_dir():
        target = dest_dir / src.name
    else:
        target = share_root() / path
    rel = str(target.relative_to(share_root()))
    if opts.get("--metadata"):
        die("a stamped upload through the CLI — the publication's files go through "
            "publish-bake-files.py now; this stub models only the unstamped backfill: " + raw)
    if not target.parent.is_dir():
        sys.stderr.write("stub-az: ParentNotFound for %s\n" % target); sys.exit(1)
    # Two failure shapes for a CLI upload, both measured rather than imagined: a plain failure, and
    # the one this share produced on 2026-09-08 — SUCCESS reported for a file that was never stored.
    if os.environ.get("MOCK_AZ_FAIL_UPLOAD_OF") == target.name:
        sys.stderr.write("stub-az: simulated upload failure for %s\n" % target); sys.exit(1)
    if os.environ.get("MOCK_AZ_DROP_UPLOAD_OF") == target.name:
        sys.exit(0)
    target.write_bytes(src.read_bytes())
    # A hook AFTER a CLI upload landed — the pointer is the only file that still goes this way, so
    # this is how a sibling publication is made to move `_current` in the gap between this run's
    # pointer write and its read-back of it.
    if os.environ.get("MOCK_AZ_AFTER_UPLOAD_OF") == target.name:
        cmd = os.environ["MOCK_AZ_AFTER_UPLOAD_CMD"]
        env = dict(os.environ)
        for k in ("MOCK_AZ_AFTER_UPLOAD_OF", "MOCK_AZ_AFTER_UPLOAD_CMD"):
            env.pop(k, None)
        subprocess.run(["bash", "-c", cmd], env=env, check=False)
    mp = meta_path(rel)
    if mp.exists():
        mp.unlink()
    sys.exit(0)

if action == "download":
    src = share_root() / path
    dest = Path(flag("--dest"))
    if not src.is_file():
        sys.stderr.write("stub-az: ResourceNotFound %s\n" % path); sys.exit(1)
    dest.parent.mkdir(parents=True, exist_ok=True)
    dest.write_bytes(src.read_bytes()); sys.exit(0)

if action == "delete":
    f = share_root() / path
    if not f.is_file():
        sys.stderr.write("stub-az: ResourceNotFound %s\n" % path); sys.exit(1)
    f.unlink()
    mp = meta_path(path)
    if mp.exists():
        mp.unlink()
    sys.exit(0)

if action == "list":
    # The ONE listing the script takes through the CLI: the diagnostic on a read-back refusal
    # (MeshWeaver#3461, #3731) — "what the directory holds now", from inside the job's credential.
    q = opts.get("--query", [None])[0]
    if q != "[].{name:name, bytes:properties.contentLength}" or not out_tsv:
        die("only the refusal diagnostic's listing query is modelled for file list: " + raw)
    d = share_root() / path
    if not d.is_dir():
        sys.stderr.write("stub-az: ResourceNotFound %s\n" % path); sys.exit(1)
    for p in sorted(d.iterdir()):
        if p.is_file():
            emit("%s\t%d" % (p.name, p.stat().st_size))
    sys.exit(0)

# `show` is NOT modelled for the publisher: the per-file read-back is the launch storm this
# harness's subject retired (46 processes per target), and a publish that reaches for it again dies
# here. The re-bind cases (MeshWeaver.Plugins#1785) run the two READERS that do use it —
# bake-scope.sh (the `_complete` publication stamp) and carry-forward-bundles.sh (each carried
# file's digest + stamp) — and opt in with MOCK_AZ_ALLOW_SHOW=1, for exactly those two queries.
if action == "show" and os.environ.get("MOCK_AZ_ALLOW_SHOW") == "1":
    q = opts.get("--query", [None])[0]
    if not out_tsv:
        die("only `-o tsv` is modelled for file show: " + raw)
    f = share_root() / path
    if not f.is_file():
        sys.stderr.write("stub-az: ResourceNotFound %s\n" % path); sys.exit(1)
    mp = meta_path(path)
    md = json.loads(mp.read_text()) if mp.exists() else {}
    if q == "[[metadata.publication || '-']]":
        emit(md.get("publication") or "-")
    elif q == "[[metadata.digest || '-', metadata.publication || '-']]":
        emit((md.get("digest") or "-") + "\t" + (md.get("publication") or "-"))
    else:
        die("unmodelled --query for file show: " + raw)
    sys.exit(0)
die("unmodelled file action %r" % action)
'''


# ────────────────────────────── the stub `gh` (the compare API only) ──────────────────────────────
# The publisher orders two source commits through `gh api repos/<repo>/compare/<base>...<head>` in
# TWO places: the decision-time never-seal-backwards guard, and the pointer-move guard that repeats
# it ~90 seconds later (MeshWeaver#3461 phase 4). Without a stub, `gh` is either absent or the real
# CLI against a real repository, so both guards took their "could not order" arm and the cases below
# would have measured the fallback rather than the guard.
#
# MOCK_GH_AHEAD holds the HEAD-side shas that are to be reported as NEWER than (and containing) the
# base — i.e. `.status == "ahead"`, the real API's answer. MOCK_GH_FAIL makes the call fail the way
# a token without access to a private repository does, which is the arm that measured 5 of 25 core
# re-seals on 2026-09-13.
STUB_GH = r'''#!/usr/bin/env python3
import os, sys

argv = sys.argv[1:]
if not argv or argv[0] != "api":
    sys.stderr.write("stub gh: only `gh api` is implemented\n")
    sys.exit(2)
if os.environ.get("MOCK_GH_FAIL"):
    sys.stderr.write("gh: Not Found (HTTP 404)\n")
    sys.exit(1)
path = argv[1] if len(argv) > 1 else ""
if "/compare/" not in path:
    sys.stderr.write(f"stub gh: unsupported api path {path!r}\n")
    sys.exit(2)
pair = path.split("/compare/", 1)[1]
base, _, head = pair.partition("...")
ahead = os.environ.get("MOCK_GH_AHEAD", "").split()
if head in ahead and head != base:
    print("ahead")
elif base in ahead and head != base:
    print("behind")
elif head == base:
    print("identical")
else:
    print("diverged")
'''


# ────────────────────────────── the fake share backend ──────────────────────────────
# Loaded by publish-bake-files.py from PUBLISH_BAKE_FAKE_SHARE_BACKEND, over the SAME filesystem
# share and the SAME `.meta` sidecars the stub `az` reads and writes. Every second-publisher hook
# lives here now, on `upload`, because that is where the publication's bytes land.
FAKE_BACKEND = r'''
import json, os, subprocess, sys, threading
from pathlib import Path

ROOT = Path(os.environ["MOCK_AZ_ROOT"])
_LOCK = threading.Lock()


def _run_hook(when, rel):
    on = os.environ.get("MOCK_AZ_HOOK_ON")
    if not on or on != rel:
        return
    if os.environ.get("MOCK_AZ_HOOK_WHEN", "before") != when:
        return
    once = os.environ.get("MOCK_AZ_HOOK_ONCE")
    if once:
        marker = Path(once)
        if marker.exists():
            return
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text("fired")
    cmd = os.environ["MOCK_AZ_HOOK_CMD"]
    env = dict(os.environ)
    for k in ("MOCK_AZ_HOOK_ON", "MOCK_AZ_HOOK_CMD", "MOCK_AZ_HOOK_ONCE", "MOCK_AZ_HOOK_WHEN"):
        env.pop(k, None)
    subprocess.run(["bash", "-c", cmd], env=env, check=False)


class FakeShare:
    def __init__(self, account, share):
        self.root = ROOT / account / share
        self.meta = ROOT / ".meta" / account / share

    def _meta(self, path):
        return self.meta / (path + ".json")

    def ensure_directory(self, path):
        (self.root / path).mkdir(parents=True, exist_ok=True)

    def upload(self, path, local, metadata):
        _run_hook("before", path)
        refuse = os.environ.get("MOCK_AZ_FAIL_UPLOAD_PATH")
        if refuse and path.endswith(refuse):
            raise RuntimeError("simulated upload failure for %s" % path)
        counter = os.environ.get("MOCK_AZ_UPLOAD_COUNTER")
        if counter:
            with _LOCK:
                c = Path(counter)
                n = (int(c.read_text()) if c.exists() else 0) + 1
                c.write_text(str(n))
            cap = os.environ.get("MOCK_AZ_FAIL_UPLOADS_AFTER")
            if cap and n > int(cap):
                raise RuntimeError("simulated upload failure (#%d)" % n)
        target = self.root / path
        if not target.parent.is_dir():
            raise FileNotFoundError("ParentNotFound for %s" % target)
        target.write_bytes(Path(local).read_bytes())
        mp = self._meta(path)
        mp.parent.mkdir(parents=True, exist_ok=True)
        mp.write_text(json.dumps(dict(metadata)))
        _run_hook("after", path)

    def list_files(self, directory):
        d = self.root / directory
        if not d.is_dir():
            return {}
        return {p.name: p.stat().st_size for p in d.iterdir() if p.is_file()}

    def delete_file(self, path):
        # 🚨 THE READER'S VIEW, recorded at the instant BEFORE each delete (#3461 phase 5): what
        # `_current` names, whether that generation is sealed, and whether the flat copy at the
        # prefix is still sealed. "A reader is never left with neither" is then a fact about every
        # line of this log rather than a claim about the order the script's lines are written in.
        log = os.environ.get("MOCK_AZ_DELETE_LOG")
        prefix = os.environ.get("MOCK_AZ_DISPOSAL_PREFIX")
        if log and prefix:
            src = self.root / prefix
            pointer = src / "_current"
            named = pointer.read_text().strip() if pointer.is_file() else ""
            gen_sealed = bool(named) and (src / named / "_complete").is_file()
            flat_sealed = (src / "_complete").is_file()
            with _LOCK, open(log, "a") as fh:
                fh.write("%s\t%s\t%d\t%d\n" % (path, named or "-", gen_sealed, flat_sealed))
        _run_hook("before", path)
        fails = os.environ.get("MOCK_AZ_DELETE_FAILS")
        if fails and path.endswith(fails):
            raise RuntimeError("simulated delete failure for %s" % path)
        f = self.root / path
        if not f.is_file():
            return False
        f.unlink()
        mp = self._meta(path)
        if mp.exists():
            mp.unlink()
        # A hook AFTER a delete landed: this is how a LEGACY writer is made to seal the flat copy
        # inside the disposal, which is the one interleaving the deletion order cannot prevent.
        _run_hook("after", path)
        return True

    def delete_directory(self, path):
        d = self.root / path
        if not d.is_dir():
            return False
        d.rmdir()   # raises when not empty, exactly as the share refuses a non-empty directory
        return True

    def get_properties(self, path):
        # Reproduces the ONE way a read-back loop could end early: a command inside a `while read`
        # loop that consumes the loop's stdin. The helper runs OUTSIDE that loop now, and this
        # keeps the case honest if anyone ever moves it back in.
        if os.environ.get("MOCK_AZ_EAT_STDIN") == "1":
            try:
                sys.stdin.read()
            except Exception:
                pass
        fails = os.environ.get("MOCK_AZ_SHOW_FAILS")
        if fails and path.endswith(fails):
            raise RuntimeError("simulated read failure for %s" % path)
        f = self.root / path
        if not f.is_file():
            raise FileNotFoundError("ResourceNotFound %s" % path)
        mp = self._meta(path)
        md = json.loads(mp.read_text()) if mp.exists() else {}
        return md, f.stat().st_size


    # ── the publication lock (MeshWeaver#6877): a file lease, modelled ACROSS PROCESSES ──
    # The lease is a sidecar created with O_EXCL — the one filesystem write that two processes
    # cannot both win — holding the lease id, exactly the "one id holds it, a matching id may
    # re-acquire" rule of an Azure Files file lease.
    #
    # MOCK_LEASE_IGNORE=1 makes THIS process a publisher that takes no lease at all: a writer whose
    # scripts ref predates the lock. Every pre-existing interleaving case runs its hooked second
    # publisher that way — that is the only way it can still interleave, and the byte-level
    # postconditions those cases prove are exactly the guard that remains against such a writer.
    def _lease(self, path):
        return ROOT / ".lease" / self.root.relative_to(ROOT) / path

    def _gone(self):
        named = os.environ.get("MOCK_SHARE_MISSING_NAMES", "").split()
        return os.environ.get("MOCK_SHARE_MISSING") == "1" or self.root.name in named

    def _missing(self):
        if self._gone():
            raise FileNotFoundError("ShareNotFound: the specified share does not exist")

    def lease_acquire(self, path, lease_id):
        self._missing()
        f = self.root / path
        f.parent.mkdir(parents=True, exist_ok=True)
        if not f.exists():
            f.touch()
        if os.environ.get("MOCK_LEASE_IGNORE") == "1":
            return True
        lp = self._lease(path)
        lp.parent.mkdir(parents=True, exist_ok=True)
        try:
            fd = os.open(lp, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        except FileExistsError:
            try:
                return lp.read_text() == lease_id
            except FileNotFoundError:
                return False
        with os.fdopen(fd, "w") as fh:
            fh.write(lease_id)
        if self.root.name in os.environ.get("MOCK_LEASE_ACQUIRED_THEN_LOST", "").split():
            # The lease LANDED, and the process died before it could say so — the window an
            # interrupted acquire leaves (Copilot on #6878).
            raise RuntimeError("simulated interruption after the lease was taken on %s" % path)
        return True

    def lease_state(self, path):
        f = self.root / path
        if not f.exists():
            return False, False, {}, None
        mp = self._meta(path)
        md = json.loads(mp.read_text()) if mp.exists() else {}
        return True, self._lease(path).exists(), md, f.stat().st_mtime

    def lease_set_metadata(self, path, lease_id, metadata):
        if os.environ.get("MOCK_LEASE_IGNORE") == "1":
            return
        lp = self._lease(path)
        if not lp.exists() or lp.read_text() != lease_id:
            raise RuntimeError("LeaseIdMissing: %s is not leased by %s" % (path, lease_id))
        mp = self._meta(path)
        mp.parent.mkdir(parents=True, exist_ok=True)
        mp.write_text(json.dumps(dict(metadata)))

    def lease_release(self, path, lease_id):
        if os.environ.get("MOCK_LEASE_IGNORE") == "1":
            return True
        if os.environ.get("MOCK_LEASE_RELEASE_FAILS") == "1":
            raise RuntimeError("simulated service refusal of the lease release for %s" % path)
        lp = self._lease(path)
        if not lp.exists() or lp.read_text() != lease_id:
            return False
        lp.unlink()
        return True

    def lease_break(self, path):
        # Not used by the current helper (recovery releases the recorded holder's OWN lease). Kept so
        # the hand-off cases can be run against the PRE-review helper, which broke unconditionally,
        # and shown to fail there (`--script` at that commit).
        lp = self._lease(path)
        if lp.exists():
            lp.unlink()

    def share_exists(self):
        return not self._gone() and self.root.is_dir()


def make_backend(account, share):
    return FakeShare(account, share)
'''


# ────────────────────────────── fixtures ──────────────────────────────
class Bake:
    """One producer's bake directory — every byte in it names the bake that made it."""

    def __init__(self, root: Path, name: str, source_sha: str, surface: bool = True,
                 surface_shared: bool = False, extra_bundles: tuple[str, ...] = ()):
        self.name = name
        self.source_sha = source_sha
        self.bundles = list(BUNDLES) + list(extra_bundles)
        self.dir = root / f"bake-{name}"
        (self.dir / "modules").mkdir(parents=True, exist_ok=True)
        (self.dir / "framework-mvid.txt").write_text(IDENTITY + "\n")
        for b in self.bundles:
            (self.dir / b).write_text(f"{b} produced by bake {name} at {source_sha}\n")
        for m in MODULES:
            (self.dir / "modules" / m).write_text(f"{m} produced by bake {name} at {source_sha}\n")
        if surface:
            if surface_shared:
                # 🚨 THE REAL DOCUMENT IS A PROPERTY OF THE PLATFORM IMAGE, NOT OF THE BAKE RUN, so
                # two bakes taken with one image write it byte-identically — measured on the
                # 2026-09-08 incident, where source-commit.txt, repository.txt, architecture.txt,
                # modules/_index AND platform-surface.json were all byte-identical between the two
                # racing publications and only the compiled zips differed. A fixture that made it
                # differ per bake could never reproduce a convergence, and the case below would
                # pass having tested the wrong thing. It carries no "produced by bake" phrase, so
                # the shelf reader counts it as a marker rather than as a second bake's bytes.
                (self.dir / SURFACE).write_text(
                    f"{SURFACE} for the platform image behind {IDENTITY}\n")
            else:
                # The harness reads bytes, not shape, so the fixture line names its producer like
                # every other file — a mix is then a fact about the shelf.
                (self.dir / SURFACE).write_text(
                    f"{SURFACE} produced by bake {name} at {source_sha}\n")


def surface_text(release: str) -> str:
    """A portal surface fixture: a property of ONE release's image, identical across every bake
    of that image (no "produced by bake" phrase, so the shelf counts it as a marker)."""
    return f"{SURFACE} measured on the portal image of release {release}\n"


class Shelf:
    """The fake Azure Files share, read as a consumer would: by the bytes, not by the log."""

    def __init__(self, root: Path):
        self.root = root
        self.dest = root / ACCOUNT / SHARE / DEST

    def sealed(self) -> bool:
        return (self.dest / SENTINEL).is_file()

    def under(self, sub: str) -> "Shelf":
        """The same share, read at a SUBDIRECTORY of the source dir — i.e. one generation."""
        s = Shelf(self.root)
        s.dest = self.dest / sub
        return s

    def generations(self) -> list[str]:
        """Every publication directory under the source dir (the pointer and markers excluded)."""
        if not self.dest.is_dir():
            return []
        return sorted(d.name for d in self.dest.iterdir()
                      if d.is_dir() and d.name != "modules")

    def pointer(self) -> str:
        f = self.dest / POINTER
        return f.read_text().strip() if f.is_file() else ""

    def stamp(self, rel: str) -> dict:
        """The metadata the publisher wrote on one file — `digest` and `publication`."""
        mp = self.root / ".meta" / ACCOUNT / SHARE / DEST / (rel + ".json")
        return json.loads(mp.read_text()) if mp.is_file() else {}

    def files(self) -> dict[str, str]:
        """path-under-dest -> content, for every published file of THIS publication.

        The sentinel and the pointer are excluded (neither is published content), and so is
        anything under a GENERATION directory: a generation is its own publication, read through
        `under()`. Without that exclusion a flat-copy assertion would silently count the
        generations' files too and pass on a number that means nothing.
        """
        out: dict[str, str] = {}
        if not self.dest.is_dir():
            return out
        skip = set(self.generations())
        for p in sorted(self.dest.rglob("*")):
            if not p.is_file() or p.name in (SENTINEL, POINTER):
                continue
            rel = p.relative_to(self.dest)
            if rel.parts[0] in skip:
                continue
            out[str(rel)] = p.read_text()
        return out

    def bakes_present(self) -> dict[str, int]:
        """bake name → how many published files came from it. THE denominator of every verdict."""
        counts: dict[str, int] = {}
        for content in self.files().values():
            for token in content.split():
                pass
            # every fixture file says "… produced by bake <name> at <sha>"
            parts = content.split(" produced by bake ", 1)
            who = parts[1].split(" at ", 1)[0] if len(parts) == 2 else "<marker>"
            counts[who] = counts.get(who, 0) + 1
        return counts

    def release_marker(self, release: str) -> str | None:
        f = self.root / ACCOUNT / SHARE / RELEASES / release
        return f.read_text().strip() if f.is_file() else None

    def release_surface(self, release: str) -> str | None:
        """The document at _releases/_surface/<release>, or None — what the gate reads now."""
        f = self.root / ACCOUNT / SHARE / RELEASE_SURFACES / release
        return f.read_text() if f.is_file() else None

    def gate_surface(self, release: str) -> str | None:
        """What the release gate links a landed module against for <release>, under GATE_CONTRACT.

        `release`: exactly that release's own document (PublishedBundleCatalogue.ReleaseSurfaceOf) —
        no fallback. `pointer`: the read it replaced — the marker's identity, then the surface in the
        publication `_current` names (or the flat copy without a pointer).
        """
        if GATE_CONTRACT == "release":
            return self.release_surface(release)
        if self.release_marker(release) != IDENTITY:
            return None
        live = self.under(self.pointer()) if self.pointer() else self
        f = live.dest / SURFACE
        return f.read_text() if live.sealed() and f.is_file() else None

    def sealed_mix(self) -> bool:
        """A sentinel over bytes from more than one bake — the defect, stated as a fact."""
        if not self.sealed():
            return False
        return len([b for b in self.bakes_present() if b != "<marker>"]) > 1


# ────────────────────────────── the runner ──────────────────────────────
class Harness:
    def __init__(self, script: Path, workdir: Path):
        self.script = script
        self.work = workdir
        self.shelf_root = workdir / "share"
        self.bin = workdir / "bin"
        self.bin.mkdir(parents=True, exist_ok=True)
        az = self.bin / "az"
        az.write_text(STUB_AZ)
        az.chmod(0o755)
        gh = self.bin / "gh"
        gh.write_text(STUB_GH)
        gh.chmod(0o755)
        self.backend = workdir / "fake_share_backend.py"
        self.backend.write_text(FAKE_BACKEND)

    def base_env(self) -> dict[str, str]:
        return {
            "MOCK_AZ_ROOT": str(self.shelf_root),
            "PUBLISH_BAKE_FAKE_SHARE_BACKEND": str(self.backend),
            # The harness's own interpreter carries the pinned SDK (CI installs it into the same
            # venv this file runs from), so the script does not build a venv per publication —
            # and sdk-check still holds it to the pins on every run.
            "PUBLISH_BAKE_PYTHON": sys.executable,
            # ONE upload at a time, so the plan order is the upload order and a hook "before
            # Store.zip" / "after architecture.txt" means what it always meant. The parallel
            # control case below unsets this.
            "PUBLISH_BAKE_UPLOAD_WORKERS": "1",
            "BAKE_PUBLISH_TARGETS": TARGET,
            "GITHUB_RUN_ATTEMPT": "1",
            # A waiting publisher re-polls the lock this often; the production default is 5 s.
            "PUBLISH_BAKE_LOCK_POLL_SECONDS": "0.2",
        }

    def publish(self, bake: Bake, publisher: str, run_id: str, env_extra: dict | None = None,
                release: str | None = None):
        env = dict(os.environ)
        env["PATH"] = f"{self.bin}{os.pathsep}{env['PATH']}"
        env.update(self.base_env())
        env["GITHUB_REPOSITORY"] = publisher
        env["GITHUB_RUN_ID"] = run_id
        env.pop("EXT_MODULES_DIR", None)
        env.pop("GITHUB_STEP_SUMMARY", None)
        env.pop("RUNNER_TEMP", None)
        for k in ("MOCK_AZ_HOOK_ON", "MOCK_AZ_HOOK_CMD", "MOCK_AZ_HOOK_ONCE", "MOCK_AZ_HOOK_WHEN",
                  "MOCK_AZ_FAIL_UPLOADS_AFTER", "MOCK_AZ_UPLOAD_COUNTER", "MOCK_AZ_SHOW_FAILS",
                  "MOCK_AZ_EAT_STDIN", "MOCK_AZ_DELETE_LOG", "MOCK_AZ_DISPOSAL_PREFIX",
                  "MOCK_AZ_DELETE_FAILS", "MOCK_AZ_FAIL_UPLOAD_PATH", "MOCK_AZ_FAIL_UPLOAD_OF",
                  "MOCK_AZ_DROP_UPLOAD_OF", "MOCK_AZ_AFTER_UPLOAD_OF", "MOCK_AZ_AFTER_UPLOAD_CMD",
                  "MOCK_LEASE_IGNORE", "MOCK_SHARE_MISSING", "PUBLISH_BAKE_LOCK_WAIT_SECONDS",
                  "MOCK_LEASE_RELEASE_FAILS", "MOCK_LEASE_ACQUIRED_THEN_LOST"):
            env.pop(k, None)
        for k, v in (env_extra or {}).items():
            if v is None:
                env.pop(k, None)
            else:
                env[k] = str(v)
        return subprocess.run(
            ["bash", str(self.script), str(bake.dir), SOURCE, bake.source_sha]
            + ([release] if release else []),
            capture_output=True, text=True, env=env,
        )

    def publish_command(self, bake: Bake, publisher: str, run_id: str,
                        env_extra: dict | None = None, release: str | None = None,
                        takes_lock: bool = False) -> str:
        """The same publication, as a shell command a backend hook can run mid-upload.

        By default the hooked publisher takes NO lease (MOCK_LEASE_IGNORE): run synchronously inside
        the outer publication's upload, a lock-respecting one would wait on the outer run forever —
        and an unlocked writer (a scripts ref older than MeshWeaver#6877) is precisely what the
        interleaving cases still have to defend against. `takes_lock=True` is the CURRENT publisher;
        a hook must then start it in the background.
        """
        assigns = {"PATH": f"{self.bin}:$PATH"}
        assigns.update(self.base_env())
        assigns.update({
            "GITHUB_REPOSITORY": publisher,
            "GITHUB_RUN_ID": run_id,
        })
        if not takes_lock:
            assigns["MOCK_LEASE_IGNORE"] = "1"
        assigns.update({k: str(v) for k, v in (env_extra or {}).items()})
        prefix = " ".join(f'{k}="{v}"' for k, v in assigns.items())
        # The content sha may be EMPTY (the framework-producer shape); quoted, so a release
        # version after it stays the FOURTH argument rather than sliding into the third.
        return (f'{prefix} bash "{self.script}" "{bake.dir}" {SOURCE} "{bake.source_sha}"'
                + (f' "{release}"' if release else "")
                + f' > "{self.work}/inner-{run_id}.log" 2>&1')

    def reset(self):
        if self.shelf_root.exists():
            shutil.rmtree(self.shelf_root)
        self.shelf_root.mkdir(parents=True, exist_ok=True)

    def shelf(self) -> Shelf:
        return Shelf(self.shelf_root)


FAILURES: list[str] = []
PASSES: list[str] = []


def check(name: str, condition: bool, detail: str = ""):
    if condition:
        PASSES.append(name)
        print(f"  OK   {name}" + (f" — {detail}" if detail else ""))
    else:
        FAILURES.append(name)
        print(f"  FAIL {name}" + (f" — {detail}" if detail else ""))


def inner_receipt(work: Path, run_id: str) -> str:
    """The final receipt of a publication a backend hook ran — `<no receipt>` when it never got there."""
    log = work / f"inner-{run_id}.log"
    text = log.read_text() if log.is_file() else ""
    return next((l for l in text.splitlines() if l.startswith("bake published:")), "<no receipt>")


def inner_run_succeeded(work: Path, run_id: str) -> bool:
    """A hooked publication ran to its receipt and failed no target. Its exit code is not captured
    (the hook runs it inside the outer run's upload), so success is read off what it printed."""
    log = work / f"inner-{run_id}.log"
    text = log.read_text() if log.is_file() else ""
    return "bake published:" in text and "FAILED" not in text


def denominator(shelf: Shelf) -> str:
    files = shelf.files()
    bakes = shelf.bakes_present()
    return (f"{len(files)}/{EXPECTED_FILES} file(s) present, sealed={shelf.sealed()}, "
            f"by bake: {bakes or '{}'}")


# ────────────────────────────── the cases ──────────────────────────────
def script_code_lines(script: Path) -> str:
    """The script minus its comments — the launch storm is named in a comment as history."""
    return "\n".join(l for l in script.read_text().splitlines() if not l.lstrip().startswith("#"))


def check_helper_shape(script: Path, h: "Harness") -> None:
    """Pin the two things the fake cannot stand in for: the helper's rendering, and the real SDK.

    The bash parse asserts a FIELD COUNT on every row and reads `-` as "no stamp"; a rendering
    change on the helper's side is therefore a fleet-wide false verdict unless it is pinned here.
    And the fake backend never imports the SDK, so `sdk-check` — the same call the script makes
    after its pinned install — is run against the real one: a moved client surface goes red in
    this harness instead of in a production publish.
    """
    print("\nthe bulk helper (the fake cannot prove these; the helper and the real SDK can):")
    code = script_code_lines(script)
    check("the script publishes and reads back through publish-bake-files.py",
          "publish-bake-files.py" in code and code.count('"$PYTHON" "$HELPER"') >= 4,
          "upload, verify, stamp and sdk-check are all routed through the helper")
    check("the script no longer launches a CLI process per file",
          "az storage file show" not in code and "--metadata" not in code,
          "no `az storage file show`, no stamped `az storage file upload` outside comments")
    pins = re.search(r'SDK_PINS=\((.*?)\)', code)
    check("the script pins the SDK it installs", bool(pins) and "==" in (pins.group(1) if pins else ""),
          pins.group(1) if pins else "no SDK_PINS=( … ) in the script")
    if pins:
        pin_list = " ".join(p.strip('"') for p in pins.group(1).split())
        r = subprocess.run([sys.executable, str(HELPER), "sdk-check", "--pins", pin_list],
                           capture_output=True, text=True)
        check("sdk-check passes against the REAL, pinned SDK (clients construct, no network)",
              r.returncode == 0 and "token_intent=backup" in r.stderr,
              f"rc={r.returncode}: {(r.stderr or r.stdout).strip().splitlines()[-1:] }")

    # The rendering, pinned by running the helper against the fake: four states of one shelf.
    h.reset()
    shelf = h.shelf_root / ACCOUNT / SHARE / DEST
    meta = h.shelf_root / ".meta" / ACCOUNT / SHARE / DEST
    (shelf / "modules").mkdir(parents=True)
    meta.mkdir(parents=True)
    (shelf / "stamped.zip").write_bytes(b"12345")
    (meta / "stamped.zip.json").write_text(json.dumps({"digest": "d1", "publication": "P-1-1"}))
    (shelf / "unstamped.zip").write_bytes(b"")
    (meta / "unstamped.zip.json").write_text(json.dumps({}))
    (shelf / "modules" / "half.nupkg").write_bytes(b"xy")
    (meta / "modules").mkdir()
    (meta / "modules" / "half.nupkg.json").write_text(json.dumps({"digest": "", "publication": "P-2-1"}))
    (shelf / "stray.zip").write_bytes(b"not in the manifest")
    manifest = h.work / "shape-manifest"
    manifest.write_text("stamped.zip\td1\nunstamped.zip\td2\nmodules/half.nupkg\td3\n"
                        "missing.zip\td4\nbroken.zip\td5\n")
    (shelf / "broken.zip").write_bytes(b"?")
    env = dict(os.environ, **h.base_env(), MOCK_AZ_SHOW_FAILS="broken.zip")
    r = subprocess.run([sys.executable, str(HELPER), "verify", "--account", ACCOUNT, "--share", SHARE,
                        "--dest", DEST, "--manifest", str(manifest)],
                       capture_output=True, text=True, env=env)
    rows = [l.split("\t") for l in r.stdout.splitlines() if l]
    check("verify answers ONE row per manifest line, in manifest order, and exits 0",
          r.returncode == 0 and [row[0] for row in rows] == [
              f"{DEST}/stamped.zip", f"{DEST}/unstamped.zip", f"{DEST}/modules/half.nupkg",
              f"{DEST}/missing.zip", f"{DEST}/broken.zip"],
          f"rc={r.returncode}, rows={[row[0] for row in rows]}")
    check("every row has exactly FIVE tab-separated fields",
          bool(rows) and all(len(row) == 5 for row in rows),
          f"field counts {[len(row) for row in rows]}")
    by_name = {row[0].rsplit("/", 1)[-1]: row for row in rows}
    check("a stamped file reads ok with both stamps and its length",
          by_name.get("stamped.zip") == [f"{DEST}/stamped.zip", "ok", "d1", "P-1-1", "5"],
          repr(by_name.get("stamped.zip")))
    check("an absent stamp renders '-' — never empty, never 'None'",
          by_name.get("unstamped.zip", [None] * 5)[1:4] == ["ok", "-", "-"]
          and by_name.get("half.nupkg", [None] * 5)[1:4] == ["ok", "-", "P-2-1"],
          f"{by_name.get('unstamped.zip')!r} / {by_name.get('half.nupkg')!r}")
    check("a file the listing does not contain is 'absent', not 'no digest'",
          by_name.get("missing.zip") == [f"{DEST}/missing.zip", "absent", "-", "-", "-"],
          repr(by_name.get("missing.zip")))
    check("a file whose read FAILS is 'error', named on stderr, and the sweep still completes",
          by_name.get("broken.zip") == [f"{DEST}/broken.zip", "error", "-", "-", "-"]
          and "::error::" in r.stderr and "broken.zip" in r.stderr,
          repr(by_name.get("broken.zip")))
    check("the sweep names its cost and its denominator",
          re.search(r"verified 5 file\(s\) under .* in [0-9.]+s: 3 read, 1 absent, 1 unreadable "
                    r"\(5 listed in 2 listing call\(s\)", r.stderr) is not None,
          next((l for l in r.stderr.splitlines() if l.startswith("verified ")), "<no 'verified' line>"))
    check("a file on the shelf that is not in the publication is noted, not read",
          "stray.zip" in r.stderr and not any(row[0].endswith("stray.zip") for row in rows))
    r = subprocess.run([sys.executable, str(HELPER), "stamp", "--account", ACCOUNT, "--share", SHARE,
                        "--path", f"{DEST}/stamped.zip"], capture_output=True, text=True, env=env)
    check("stamp answers the same row shape for one file",
          r.returncode == 0 and r.stdout.strip().split("\t") == [f"{DEST}/stamped.zip", "ok", "d1", "P-1-1", "5"],
          repr(r.stdout.strip()))
    # An EMPTY manifest must not verify nothing and exit 0.
    empty = h.work / "empty-manifest"
    empty.write_text("\n")
    r = subprocess.run([sys.executable, str(HELPER), "verify", "--account", ACCOUNT, "--share", SHARE,
                        "--dest", DEST, "--manifest", str(empty)], capture_output=True, text=True, env=env)
    check("an empty manifest is refused, never verified into a green",
          r.returncode != 0 and "EMPTY" in r.stderr, f"rc={r.returncode}")

    # ── `dispose` (#3461 phase 5): the only helper phase that DELETES from a production share, so
    # ── its reach is pinned directly, not only through the script. `fnmatch`'s `*` crosses `/`, so a
    # ── pattern matched against a full relative path would claim a LIVE generation's bytes.
    h.reset()
    gen_dir = shelf / "Systemorph-MeshWeaver-1-1"
    (gen_dir / "modules").mkdir(parents=True)
    (shelf / "modules").mkdir(parents=True)
    for p in (shelf / "_complete", shelf / "_current", shelf / "Store.zip", shelf / "modules" / "A.module.nupkg",
              gen_dir / "_complete", gen_dir / "Store.zip", gen_dir / "modules" / "A.module.nupkg"):
        p.write_text("x")
    r = subprocess.run([sys.executable, str(HELPER), "dispose", "--account", ACCOUNT, "--share", SHARE,
                        "--dest", DEST, "--keep", "_current", "--match", "*.zip",
                        "--match", "modules/*.module.nupkg", "--match", "_current"],
                       capture_output=True, text=True, env=env)
    check("dispose removes the prefix's seal and its recognised files, and exits 0",
          r.returncode == 0 and not (shelf / "_complete").exists() and not (shelf / "Store.zip").exists()
          and not (shelf / "modules").exists(),
          f"rc={r.returncode}: {r.stderr.strip().splitlines()[-1:]}")
    check("…a pattern never reaches INTO a generation directory, and --keep wins over a pattern",
          (gen_dir / "_complete").is_file() and (gen_dir / "Store.zip").is_file()
          and (gen_dir / "modules" / "A.module.nupkg").is_file() and (shelf / "_current").is_file(),
          f"generation now holds {sorted(str(p.relative_to(gen_dir)) for p in gen_dir.rglob('*'))}")
    r = subprocess.run([sys.executable, str(HELPER), "dispose", "--account", ACCOUNT, "--share", SHARE,
                        "--dest", DEST], capture_output=True, text=True, env=env)
    check("a dispose that recognises NOTHING is refused before it unseals anything",
          r.returncode != 0 and "at least one --match" in r.stderr, f"rc={r.returncode}")
    r = subprocess.run([sys.executable, str(HELPER), "dispose", "--account", ACCOUNT, "--share", SHARE,
                        "--dest", DEST, "--match", "a/b/*.zip"], capture_output=True, text=True, env=env)
    check("a pattern two directories deep is refused",
          r.returncode != 0 and "is not '<glob>' or '<dir>/<glob>'" in r.stderr, f"rc={r.returncode}")


def run_cases(script: Path, work: Path, expect_defect: bool) -> None:
    h = Harness(script, work)
    # The pre-fix script has no helper to be faithful about. Every OTHER run asserts it —
    # including `--script` pointed at a copy of the current one.
    if not expect_defect:
        check_helper_shape(script, h)
    core = Bake(work, "core-cd", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
    sat = Bake(work, "satellite", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")

    # ── CONTROL 1: one publisher, empty shelf. Must seal. ──────────────────────────────────────
    print("\ncontrols (a harness whose only cases are failures cannot tell refusing from broken):")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1001")
    s = h.shelf()
    check("a settled publication seals",
          r.returncode == 0 and s.sealed() and len(s.files()) == EXPECTED_FILES,
          f"rc={r.returncode}, {denominator(s)}")
    check("a settled publication holds exactly ONE bake's bytes",
          len(s.files()) > 0 and set(s.bakes_present()) - {"<marker>"} == {"core-cd"},
          denominator(s))

    if not expect_defect:
        check("…and it was one upload process and one read-back process, not one per file",
              r.stderr.count("uploaded ") == 2 and r.stderr.count("verified ") == 1
              and f"uploaded {EXPECTED_FILES} file(s)" in r.stderr and "one process" in r.stderr,
              "one `uploaded N file(s)` line for the publication, one for the sentinel, one sweep")

    # ── CONTROL 1b: the same publication with the DEFAULT pool width (the production shape). ───
    # Every other case runs the pool one wide so the hooks are deterministic; this one exercises
    # the parallel path the fleet actually runs, on a fresh shelf with nothing to interleave.
    h.reset()
    started = time.monotonic()
    r = h.publish(core, "Systemorph/MeshWeaver", "1002", {"PUBLISH_BAKE_UPLOAD_WORKERS": None})
    s = h.shelf()
    if not expect_defect:
        check("a settled publication with the default (parallel) pool seals and verifies every file",
              r.returncode == 0 and s.sealed() and len(s.files()) == EXPECTED_FILES
              and f"{EXPECTED_FILES}/{EXPECTED_FILES} file(s) hold this run's bytes" in r.stdout
              and "12 worker(s)" in r.stderr,
              f"rc={r.returncode}, {denominator(s)}, {time.monotonic() - started:.1f}s")

    # ── CONTROL 2: a second publication of DIFFERENT content reseals cleanly. ──────────────────
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1001")
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "2001")
    s = h.shelf()
    check("a republication of new content reseals",
          r.returncode == 0 and s.sealed() and set(s.bakes_present()) - {"<marker>"} == {"satellite"},
          f"rc={r.returncode}, {denominator(s)}")

    # ── CONTROL 3: the same content again is SKIPPED, and writes nothing. ─────────────────────
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "2002")
    s = h.shelf()
    check("the same content is skipped, not republished",
          r.returncode == 0 and s.sealed() and "already published; skipping" in r.stdout,
          f"rc={r.returncode}, {denominator(s)}")
    # 🚨 …AND THE RECEIPT SAYS SO (#4247). The skip above used to record NO outcome, so the run's
    # final receipt read `targets-published=0 targets-converged=0` — byte-identical to a
    # publication that reached NOTHING. Both readers got it wrong on main-cd #8457/#8459: a human
    # filed two release markers written for "a publication that reached ZERO targets" (the log
    # says twice "holds a COMPLETE publication of THIS content … already published; skipping"),
    # and `resolve-platform.py --verify-source`, which refuses a receipt whose
    # published+converged is zero, passed both sealed sets over as unattributable. `already` is
    # the word that separates "the set is live at this target" from "this reached no target".
    check("…and the receipt COUNTS it as already-published, not as a publication that reached nothing",
          "targets-published=0 targets-converged=0 targets-already=1" in r.stdout,
          "receipt: " + (next((line for line in r.stdout.splitlines() if line.startswith("bake published:")),
                              "<no final receipt>")))

    # ── 🚨 THE UPSTREAM HALF OF THE CONTENT KEY (upstream-publications.txt). ──────────────────────
    # A downstream's types compile its upstream's SOURCE, so the same own commit baked against a
    # MOVED upstream is different content. Keyed on the commit alone, MeshWeaver.Reinsurance
    # 25e0d4323c was re-baked five times against newer Plugins publications (2026-11-30/12-01) and
    # every one was "already published; skipping" — the instances kept bytes they had to DECLINE.
    print("\nupstream key — the same commit against a moved upstream is a new publication:")
    up_old = "plugins=3076f5d40@Systemorph-MeshWeaver.Plugins-46413643418-1"
    up_new = "plugins=89e26a2ce@Systemorph-MeshWeaver.Plugins-46529972207-1"
    downstream = "Systemorph/MeshWeaver.Reinsurance"

    def upstream_marker(shelf) -> str:
        f = shelf.dest / "upstream-publications.txt"
        return f.read_text().strip() if f.exists() else "<absent>"

    # The ONE ordering both publishers call (upstream-order.py): newline-separated as the shares'
    # marker holds it, ';'-joined as the registry config's `upstreams` holds it.
    order_py = Path(__file__).resolve().parent / "upstream-order.py"

    def order(ours: str, theirs: str) -> str:
        return subprocess.run([sys.executable, str(order_py), ours, theirs],
                              capture_output=True, text=True, check=True).stdout.strip()

    two_old = "sat=c1@Systemorph-Example.Satellite-100-1\nplugins=p1@Systemorph-MeshWeaver.Plugins-200-1"
    two_new = "sat=c1@Systemorph-Example.Satellite-100-1;plugins=p2@Systemorph-MeshWeaver.Plugins-300-1"
    for ours, theirs, want, why in (
        (up_old, up_new, "behind", "an older generation of the one upstream"),
        (up_new, up_old, "ahead", "a newer generation of the one upstream"),
        (two_old, two_new, "behind", "newline key vs ';' key, one source older and one equal"),
        (two_new.replace(";", "\n"), two_old.replace("\n", ";"), "ahead", "the mirror, delimiters swapped"),
        ("crm=c@X-5-1;plugins=p@Y-9-1", "crm=c@X-6-1;plugins=p@Y-8-1", "different", "mixed: one older, one newer"),
        (up_new, "", "different", "a shelf with no recorded upstreams"),
        (up_new, "plugins=p@flat", "different", "a generation without a run number"),
        ("plugins=p@A-9-2", "plugins=p@A-9-1", "ahead", "a re-run attempt of the same run"),
    ):
        got = order(ours, theirs)
        check(f"upstream-order: {why} is '{want}'", got == want, f"got {got!r}")

    h.reset()
    r = h.publish(sat, downstream, "3001", {"BAKE_UPSTREAM_PUBLICATIONS": up_old})
    s = h.shelf()
    check("a bake that composed upstreams publishes and records them (non-vacuous control)",
          r.returncode == 0 and s.sealed() and upstream_marker(s) == up_old,
          f"rc={r.returncode}, marker={upstream_marker(s)!r}, {denominator(s)}")
    r = h.publish(sat, downstream, "3002", {"BAKE_UPSTREAM_PUBLICATIONS": up_old})
    check("…the same commit against the SAME upstreams is still skipped as already published",
          r.returncode == 0 and "already published; skipping" in r.stdout and "targets-already=1" in r.stdout,
          f"rc={r.returncode}")
    r = h.publish(sat, downstream, "3003", {"BAKE_UPSTREAM_PUBLICATIONS": up_new})
    s = h.shelf()
    check("…the same commit against a NEWER upstream is REPUBLISHED, not skipped",
          r.returncode == 0 and "targets-published=1" in r.stdout and s.sealed()
          and upstream_marker(s) == up_new and "already published; skipping" not in r.stdout,
          f"rc={r.returncode}, marker={upstream_marker(s)!r}")
    r = h.publish(sat, downstream, "3004", {"BAKE_UPSTREAM_PUBLICATIONS": up_old})
    s = h.shelf()
    check("…and a late run against an OLDER upstream does not seal backwards (superseded)",
          r.returncode == 0 and "targets-superseded=1" in r.stdout and upstream_marker(s) == up_new,
          f"rc={r.returncode}, marker={upstream_marker(s)!r}")
    h.reset()
    r = h.publish(sat, downstream, "3005")
    r2 = h.publish(sat, downstream, "3006", {"BAKE_UPSTREAM_PUBLICATIONS": up_new})
    s = h.shelf()
    check("…a publication sealed before the marker existed is republished ONCE with it",
          r.returncode == 0 and r2.returncode == 0 and "targets-published=1" in r2.stdout
          and upstream_marker(s) == up_new,
          f"rc={r.returncode}/{r2.returncode}, marker={upstream_marker(s)!r}")
    h.reset()
    r = h.publish(sat, downstream, "3008")
    s = h.shelf()
    check("…a root (no upstreams) writes no upstream marker",
          r.returncode == 0 and s.sealed() and upstream_marker(s) == "<absent>",
          f"rc={r.returncode}, marker={upstream_marker(s)!r}")

    # ── 🚨 THE EXACT-RELEASE SURFACE (policy exact-release-surface). ─────────────────────────────
    # One core commit is baked against many portal images whose module closures differ (ci.9468:
    # same core commit, same framework identity, a newer Plugins closure in the image). The
    # publication is keyed by content × framework, so its surface cannot say which image a release
    # carries; each RELEASE therefore records its own, and the shared publication is left exactly
    # as the content key decides — a same-content bake still SKIPS it.
    print("\nexact-release surface — every release records its own surface; the shared publication keeps its key:")
    for source_sha, layout in ((sha, layout) for sha in ("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "")
                               for layout in ("flat", "generation")):
        h.reset()
        tag = f"sha={bool(source_sha)}, layout={layout}"
        old_host = Bake(work, "old-host-" + (source_sha or "none") + layout, source_sha, surface_shared=True)
        new_host = Bake(work, "new-host-" + (source_sha or "none") + layout, source_sha, surface_shared=True)
        (old_host.dir / SURFACE).write_text(surface_text("3.0.0-ci.9400"))
        (new_host.dir / SURFACE).write_text(surface_text("3.0.0-ci.9468"))
        r1 = h.publish(old_host, "Systemorph/MeshWeaver", "4051", {"BAKE_PUBLICATION_LAYOUT": layout},
                       release="3.0.0-ci.9400")
        s = h.shelf()
        incumbent = s.under(s.pointer()) if s.pointer() else s
        check(f"the earlier release publishes and seals (non-vacuous control, {tag})",
              r1.returncode == 0 and incumbent.sealed(), f"rc={r1.returncode}")
        r = h.publish(new_host, "Systemorph/MeshWeaver", "4052", {"BAKE_PUBLICATION_LAYOUT": layout},
                      release="3.0.0-ci.9468")
        s = h.shelf()
        live = s.under(s.pointer()) if s.pointer() else s
        check(f"same content, newer image: the shared publication is SKIPPED, not republished ({tag})",
              r.returncode == 0 and "targets-already=1" in r.stdout and live.sealed()
              and (live.dest / SURFACE).read_text() == surface_text("3.0.0-ci.9400"),
              f"rc={r.returncode}, {denominator(live)}")
        check(f"…and each release carries ITS OWN surface, byte for byte ({tag})",
              s.release_surface("3.0.0-ci.9400") == surface_text("3.0.0-ci.9400")
              and s.release_surface("3.0.0-ci.9468") == surface_text("3.0.0-ci.9468")
              and s.release_marker("3.0.0-ci.9468") == IDENTITY,
              f"9400={s.release_surface('3.0.0-ci.9400')!r}, 9468={s.release_surface('3.0.0-ci.9468')!r}")
        check(f"…and the receipt counts the release surface on every run ({tag})",
              "release-surfaces=1" in r1.stdout and "release-surfaces=1" in r.stdout,
              next((l for l in r.stdout.splitlines() if l.startswith("bake published:")), "<no receipt>"))

    h.reset()
    no_surface = Bake(work, "release-no-surface", core.source_sha, surface=False)
    r = h.publish(no_surface, "Systemorph/MeshWeaver", "4061", release="3.0.0-ci.9500")
    s = h.shelf()
    check("a release whose bake carries no surface records the marker and NO surface — and says so",
          r.returncode == 0 and s.release_marker("3.0.0-ci.9500") == IDENTITY
          and s.release_surface("3.0.0-ci.9500") is None
          and "release-surfaces=0" in r.stdout and "::warning::release 3.0.0-ci.9500" in r.stdout,
          f"rc={r.returncode}")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver.Plugins", "4062")
    check("a publisher that names no release (a node repo) writes no release surface at all",
          r.returncode == 0 and not (h.shelf_root / ACCOUNT / SHARE / RELEASE_SURFACES).exists()
          and "release-surfaces=0" in r.stdout, f"rc={r.returncode}")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "4063", {"MOCK_AZ_FAIL_UPLOAD_OF": "3.0.0-ci.9501"},
                  release="3.0.0-ci.9501")
    s = h.shelf()
    check("a release surface that cannot be written fails the target BEFORE the marker that would announce it",
          r.returncode != 0 and s.release_marker("3.0.0-ci.9501") is None
          and s.release_surface("3.0.0-ci.9501") is None and "FAILED" in r.stdout,
          f"rc={r.returncode}, marker={s.release_marker('3.0.0-ci.9501')!r}")

    # ── THE SECOND `already` BRANCH: a producer that gives NO content sha. ─────────────────────
    # 🚨 Copilot on #4335, and it was right: every case above publishes WITH a source sha
    # (`h.publish` passes `bake.source_sha`), so the framework-producer branch — where the
    # framework identity IS the content key, so any sealed directory is already this publication —
    # writes the new outcome with nothing exercising it. Two production paths, two cases, or the
    # uncovered one regresses to the old uncounted skip unnoticed.
    h.reset()
    sourceless = Bake(work, "framework-identity", "")
    r = h.publish(sourceless, "Systemorph/MeshWeaver", "4001")
    s = h.shelf()
    check("a source-less (framework-identity) publication seals",
          r.returncode == 0 and s.sealed(), f"rc={r.returncode}, {denominator(s)}")
    r = h.publish(sourceless, "Systemorph/MeshWeaver", "4002")
    check("…and the same one again is skipped as already published",
          r.returncode == 0 and "surface unchanged, bake already published; skipping" in r.stdout,
          f"rc={r.returncode}")
    check("…and THAT branch counts it too — the receipt is not silent about the source-less skip",
          "targets-already=1" in r.stdout,
          "receipt: " + (next((line for line in r.stdout.splitlines() if line.startswith("bake published:")),
                              "<no final receipt>")))

    # ── AND THE THIRD SKIP, which is NOT `already`: the decision-time never-seal-backwards. ────
    # The target holds a SEALED publication from a commit that is NEWER and contains this one, so
    # this content is not what it serves — `superseded`, never `already`. (The pointer-time repeat
    # of the same question is covered further down, under the generation layout; this is the one
    # taken before a single byte is uploaded.)
    h.reset()
    older_seal = Bake(work, "older-seal", "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1")
    newer_seal = Bake(work, "newer-seal", "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2")
    r = h.publish(newer_seal, "Systemorph/MeshWeaver", "4101")
    check("the newer content sealed first (the case is not vacuous)",
          r.returncode == 0 and h.shelf().sealed(), f"rc={r.returncode}, {denominator(h.shelf())}")
    r = h.publish(older_seal, "Systemorph/MeshWeaver", "4102", {
        "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
        "GH_TOKEN": "stub", "MOCK_GH_AHEAD": newer_seal.source_sha,
    })
    s = h.shelf()
    check("a target sealed on NEWER content is left alone, and the run still succeeds",
          r.returncode == 0 and "Not sealing backwards; skipping" in r.stdout
          and set(s.bakes_present()) - {"<marker>"} == {"newer-seal"},
          f"rc={r.returncode}, {denominator(s)}")
    check("…and it is counted as SUPERSEDED, never as already-published — the set is NOT live there",
          "targets-superseded=1" in r.stdout and "targets-already=0" in r.stdout,
          "receipt: " + (next((line for line in r.stdout.splitlines() if line.startswith("bake published:")),
                              "<no final receipt>")))

    # ── AN OWN-EMPTY MODULE SET is sealed when the workflow SAYS so, and refused when it does not. ──
    # MeshWeaver#3732: a downstream composes its upstream's modules for the compile surface and
    # seals none of them, so its bake stages ZERO modules while EXT_MODULES_DIR is set. The
    # workflow that knows the split exports SEAL_MODULES_OWN=0 and the script seals an EMPTY
    # modules/_index; the same shape WITHOUT that export is the pre-#2707 workflow skew and stays
    # refused — both directions, on the same bake.
    h.reset()
    downstream = Bake(work, "downstream", "d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0")
    for m in list((downstream.dir / "modules").iterdir()):
        m.unlink()
    ext = work / "ext-modules-composed"
    (ext / "MeshWeaver.AI").mkdir(parents=True, exist_ok=True)
    r = h.publish(downstream, "Systemorph/MeshWeaver.Manufacturing", "3001",
                  {"EXT_MODULES_DIR": str(ext), "SEAL_MODULES_OWN": "0", "EXT_MODULES_UPSTREAM": "1"})
    s = h.shelf()
    index = s.dest / "modules" / "_index"
    check("a bake that composed only UPSTREAM modules (SEAL_MODULES_OWN=0) seals an EMPTY modules/_index",
          r.returncode == 0 and s.sealed() and index.is_file() and index.read_text() == ""
          and "sealing an EMPTY modules/_index by design (MeshWeaver#3732)" in r.stdout,
          f"rc={r.returncode}, sealed={s.sealed()}, index={(index.read_text() if index.is_file() else 'absent')!r}")
    h.reset()
    r = h.publish(downstream, "Systemorph/MeshWeaver.Manufacturing", "3002",
                  {"EXT_MODULES_DIR": str(ext), "SEAL_MODULES_OWN": None, "EXT_MODULES_UPSTREAM": None})
    s = h.shelf()
    check("…and the same bake from a workflow that does NOT export the own count is still refused (skew)",
          r.returncode != 0 and not s.sealed()
          and "Refusing to seal an empty module set that would claim completeness" in r.stdout + r.stderr,
          f"rc={r.returncode}, sealed={s.sealed()}")

    # ── THE PLATFORM SURFACE rides the publication, and its absence is loud, not fatal. #3651 ──
    #
    # The release gate links a landed module against platform-surface.json to answer "would it load
    # on the target"; a bake from an image that predates #3651 writes none. The script must publish
    # the file when the bake carries it (verified like every other file), and must still SEAL when
    # it does not — a satellite on an older tester pin must not lose its publication over a check
    # its consumer already reports as undetermined. Both arms are asserted so neither can rot into
    # "always skipped" or "always required".
    print("\nthe platform surface is published when the bake carries it, and its absence warns:")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1801")
    s = h.shelf()
    if expect_defect:
        check("PRE-FIX: the surface is not published at all",
              SURFACE not in s.files(), denominator(s))
    else:
        check("a bake carrying the surface publishes it beside _complete",
              r.returncode == 0 and s.sealed() and SURFACE in s.files()
              and s.files()[SURFACE].startswith(f"{SURFACE} produced by bake core-cd"),
              denominator(s))
        check("the surface is verified with the rest of the publication",
              f"{EXPECTED_FILES}/{EXPECTED_FILES} file(s) hold this run's bytes" in r.stdout,
              "it is in the manifest, so it is read back before the seal")
    h.reset()
    legacy = Bake(work, "legacy-image", "dddddddddddddddddddddddddddddddddddddddd", surface=False)
    r = h.publish(legacy, "Systemorph/MeshWeaver.Plugins", "1802")
    s = h.shelf()
    if expect_defect:
        check("PRE-FIX: a bake without a surface seals identically",
              r.returncode == 0 and s.sealed(), denominator(s))
    else:
        check("a bake WITHOUT a surface still seals — one file fewer, never a refusal",
              r.returncode == 0 and s.sealed() and SURFACE not in s.files()
              and len(s.files()) == EXPECTED_FILES - 1,
              denominator(s))
        check("…and says so, naming what the gate will not be able to measure",
              "::warning::" in r.stdout and SURFACE in r.stdout and "MeshWeaver#3651" in r.stdout,
              "the absence is loud, not silent")
        check("the verification denominator shrinks with it",
              f"{EXPECTED_FILES - 1}/{EXPECTED_FILES - 1} file(s) hold this run's bytes" in r.stdout,
              "expected/verified both printed for the smaller publication")

    # ── ATTRIBUTION: repository.txt records the CONTENT repository, not the LANE. #3583 ────────
    #
    # This is the marker SealedSyncGate.BelongsTo reads, and it takes the marker branch whenever the
    # marker is non-empty — it never falls back to commit attribution. So a `plugins` seal stamped
    # with core CD's own repository name is not attributable to MeshWeaver.Plugins at all: the
    # gate's `mine` list comes back empty and it returns Go, inert for the one repository it exists
    # to hold. The two cases are one variable apart: same lane, same bake; only whose CONTENT it is
    # differs.
    print("\nattribution — the repository marker names whose CONTENT was baked (#3583):")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1301",
                  {"BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver.Plugins"})
    marker = h.shelf().files().get("repository.txt", "").strip()
    check("the case is not vacuous — a marker was written at all",
          r.returncode == 0 and marker != "", f"rc={r.returncode}, repository.txt={marker!r}")
    if expect_defect:
        check("PRE-FIX: a bake of another repository's content is stamped with the LANE",
              marker == "Systemorph/MeshWeaver", f"repository.txt={marker!r}")
    else:
        check("a bake of another repository's content records THAT repository",
              marker == "Systemorph/MeshWeaver.Plugins", f"repository.txt={marker!r}")

    # The control for it: a lane baking its OWN content still records itself, so the fix cannot be
    # "always write something else".
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1302")
    marker = h.shelf().files().get("repository.txt", "").strip()
    check("a bake of the lane's own content records the lane",
          r.returncode == 0 and marker == "Systemorph/MeshWeaver",
          f"rc={r.returncode}, repository.txt={marker!r}")

    # ── THE PLATFORM RECORD: the publication names the set it was sealed on. MeshWeaver#7337 ────
    #
    # A consumer gate composes its host on THIS record, so the seed and the host are one set by
    # construction. Run against a script that predates the record (`--script <old>`), the first
    # check fails — no platform-set.json is published — which is the negative control.
    print("\nplatform record — the publication names the platform set it was sealed on (#7337):")
    tester_digest, portal_digest = "sha256:" + "a" * 64, "sha256:" + "b" * 64
    platform_env = {
        "BAKE_PLATFORM_SET": "3.1.11076",
        "BAKE_TESTER_REF": f"meshweaver.azurecr.io/mw-plugin-test@{tester_digest}",
        "BAKE_PORTAL_REF": f"meshweaver.azurecr.io/memex-portal-ai@{portal_digest}",
    }
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1401", platform_env)
    raw = h.shelf().files().get("platform-set.json", "")
    try:
        record = json.loads(raw) if raw.strip() else {}
    except ValueError:
        record = {"<unparseable>": raw[:80]}
    check("a lane that names its platform seals platform-set.json inside the publication",
          r.returncode == 0 and h.shelf().sealed()
          and record == {"set": "3.1.11076", "testerDigest": tester_digest,
                         "portalDigest": portal_digest, "identity": IDENTITY},
          f"rc={r.returncode}, sealed={h.shelf().sealed()}, record={record}")
    check("…and it is VERIFIED like every other file — the denominator counts it",
          f"{EXPECTED_FILES + 1}/{EXPECTED_FILES + 1} file(s) hold this run's bytes" in r.stdout,
          "the record is in the manifest and the postcondition, not a side upload")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1402",
                  {"BAKE_PLATFORM_SET": "3.1.11076", "BAKE_TESTER_REF": platform_env["BAKE_TESTER_REF"]})
    check("a PARTIAL record is refused before anything is published",
          r.returncode != 0 and not h.shelf().sealed() and not h.shelf().files()
          and "PARTIAL" in (r.stdout + r.stderr),
          f"rc={r.returncode}, sealed={h.shelf().sealed()}, files={len(h.shelf().files())}")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1403",
                  {**platform_env, "BAKE_PORTAL_REF": "meshweaver.azurecr.io/memex-portal-ai:latest"})
    check("a TAG-followed bake writes NO record (it could compose another build) and says so — and still publishes",
          r.returncode == 0 and h.shelf().sealed() and "platform-set.json" not in h.shelf().files()
          and "carries no sha256 digest" in (r.stdout + r.stderr),
          f"rc={r.returncode}, sealed={h.shelf().sealed()}, files={sorted(h.shelf().files())}")
    # Copilot on #7423: a record-bearing publication REPLACED by a record-less one must not leave
    # the old record under the new seal — a consumer would compose its host on the previous bake's
    # set for bytes it does not describe. Against the script before the fix the record survives.
    h.reset()
    r1 = h.publish(core, "Systemorph/MeshWeaver", "1405", platform_env)
    r2 = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "1406",
                   {**platform_env, "BAKE_PORTAL_REF": "meshweaver.azurecr.io/memex-portal-ai:latest"})
    check("record-bearing → record-less republish removes the previous record (no stale platform)",
          r1.returncode == 0 and r2.returncode == 0 and h.shelf().sealed()
          and "platform-set.json" not in h.shelf().files()
          and h.shelf().bakes_present().get("satellite", 0) > 0
          and "removed the previous publication's" in r2.stdout,
          f"rc={r1.returncode}/{r2.returncode}, sealed={h.shelf().sealed()}, files={sorted(h.shelf().files())}")
    # …and the sealed-skip is untouched: the same content again, record-less, leaves the incumbent
    # (its bytes AND its record) exactly as it was.
    h.reset()
    r1 = h.publish(core, "Systemorph/MeshWeaver", "1407", platform_env)
    before = h.shelf().files().get("platform-set.json")
    r2 = h.publish(core, "Systemorph/MeshWeaver", "1408")
    check("a sealed-skip keeps the incumbent's record with the incumbent's bytes",
          r1.returncode == 0 and r2.returncode == 0 and h.shelf().sealed() and before
          and h.shelf().files().get("platform-set.json") == before
          and "removed the previous publication's" not in r2.stdout,
          f"rc={r1.returncode}/{r2.returncode}, record before={bool(before)}, "
          f"after={bool(h.shelf().files().get('platform-set.json'))}")
    # The control: a lane that predates the record publishes exactly as before, and SAYS it wrote none.
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1404")
    check("a lane that names no platform publishes as before — no record, and says so",
          r.returncode == 0 and h.shelf().sealed() and "platform-set.json" not in h.shelf().files()
          and "no platform record" in r.stdout,
          f"rc={r.returncode}, sealed={h.shelf().sealed()}, files={sorted(h.shelf().files())}")

    # ── OVERLAP A: the other lane dies mid-publication, having overwritten part of ours. ───────
    print("\noverlap — the other lane is STILL IN FLIGHT when we seal:")
    h.reset()
    counter = work / "counter-inflight"
    inner = h.publish_command(
        sat, "Systemorph/MeshWeaver.Plugins", "2101",
        {"MOCK_AZ_UPLOAD_COUNTER": counter, "MOCK_AZ_FAIL_UPLOADS_AFTER": 2},
    )
    r = h.publish(core, "Systemorph/MeshWeaver", "1101", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/{BUNDLES[-1]}",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-inflight",
        "MOCK_AZ_HOOK_CMD": inner,
    })
    s = h.shelf()
    mixed = len(set(s.bakes_present()) - {"<marker>"}) > 1
    check("the fixture really did produce a two-bake directory (the case is not vacuous)",
          mixed, denominator(s))
    if expect_defect:
        check("PRE-FIX: a mix is SEALED", s.sealed_mix(), denominator(s))
    else:
        check("a mix is never sealed", not s.sealed_mix(), denominator(s))
        check("the publisher refuses, naming the mix",
              r.returncode != 0 and "holds a MIX of two publications" in r.stdout,
              f"rc={r.returncode}")
        check("the refusal names the overlapping publication",
              "Systemorph-MeshWeaver.Plugins-2101" in r.stdout,
              "the other lane's run is identified by name")

    # ── OVERLAP B: the other lane finishes and SEALS, then we keep overwriting. ────────────────
    print("\noverlap — the other lane COMPLETES inside a gap in our uploads:")
    h.reset()
    inner = h.publish_command(sat, "Systemorph/MeshWeaver.Plugins", "2201")
    r = h.publish(core, "Systemorph/MeshWeaver", "1201", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/{BUNDLES[1]}",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-complete",
        "MOCK_AZ_HOOK_CMD": inner,
    })
    s = h.shelf()
    check("the fixture really did produce a two-bake directory (the case is not vacuous)",
          len(set(s.bakes_present()) - {"<marker>"}) > 1, denominator(s))
    if expect_defect:
        check("PRE-FIX: a mix is SEALED", s.sealed_mix(), denominator(s))
    else:
        check("a seal written by the other lane over a directory we then overwrote is REMOVED",
              not s.sealed_mix() and not s.sealed(), denominator(s))
        check("the publisher refuses and says the sentinel was removed",
              r.returncode != 0 and f"removed {DEST}/{SENTINEL}" in r.stdout,
              f"rc={r.returncode}")

    # ── OVERLAP C: we are ENTIRELY superseded. The other publication must be left alone. ───────
    print("\noverlap — we are entirely superseded (their publication is whole; leave it):")
    h.reset()
    inner = h.publish_command(sat, "Systemorph/MeshWeaver.Plugins", "2301")
    r = h.publish(core, "Systemorph/MeshWeaver", "1301", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "after",
        "MOCK_AZ_HOOK_ONCE": work / "fired-superseded",
        "MOCK_AZ_HOOK_CMD": inner,
    })
    s = h.shelf()
    only_theirs = set(s.bakes_present()) - {"<marker>"} == {"satellite"}
    check("the fixture really did leave the other lane's publication whole (not vacuous)",
          only_theirs and len(s.files()) == EXPECTED_FILES, denominator(s))
    if expect_defect:
        check("PRE-FIX: the superseded run seals its own sentinel over their bytes",
              s.sealed() and r.returncode == 0,
              f"rc={r.returncode}, {denominator(s)}")
    else:
        check("a whole foreign publication keeps its seal",
              s.sealed() and only_theirs, denominator(s))
        check("the superseded publisher goes RED rather than claiming it published",
              r.returncode != 0 and "entirely superseded" in r.stdout,
              f"rc={r.returncode}")
        check("…and says the shelf describes DIFFERENT content, so it did not converge",
              "describes DIFFERENT content" in r.stdout,
              "a different source sha is what separates this from the convergence case below")

    # ── CONVERGENCE: superseded by a publication of THE SAME CONTENT. #3461, 2026-09-08 ───────
    #
    # The shape that actually bit, and the one the postcondition used to call a failure. Core CD
    # runs 34205409381 and 34206854855 both published `plugins` at source cfac152ef… for identity
    # s057b1e77…; each won one of the two storage targets and each went RED on the other, with the
    # same verdict — "40 of 45 file(s) were overwritten … the remaining 5 are byte-identical".
    # The 40 are bundle zips and module packages (the compile is not reproducible byte-for-byte);
    # the 5 are the markers, the module index and the platform surface, byte-identical BECAUSE it
    # is the same content. Both targets ended sealed with exactly the right bytes, and both CD runs
    # failed — a false red that produced no sealed set and blocked the platform pin behind it.
    #
    # The publication key the sealed-skip uses is CONTENT × FRAMEWORK, so a sibling that published
    # this content and sealed it has made the publication this run was asked for. Reporting that is
    # the same statement the skip makes a minute earlier; refusing was the two ends of one script
    # disagreeing.
    print("\nconvergence — a sibling publishes THE SAME CONTENT and seals it while we are in flight:")
    same_sha = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"
    mine = Bake(work, "run-a", same_sha, surface_shared=True)
    sibling = Bake(work, "run-b", same_sha, surface_shared=True)
    h.reset()
    inner = h.publish_command(sibling, "Systemorph/MeshWeaver", "1902")
    r = h.publish(mine, "Systemorph/MeshWeaver", "1901", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "after",
        "MOCK_AZ_HOOK_ONCE": work / "fired-converged",
        "MOCK_AZ_HOOK_CMD": inner,
    })
    s = h.shelf()
    theirs_only = set(s.bakes_present()) - {"<marker>"} == {"run-b"}
    check("the fixture really did leave the sibling's publication whole (not vacuous)",
          theirs_only and len(s.files()) == EXPECTED_FILES and s.sealed(), denominator(s))
    check("…and this run really did publish first, so it had bytes to lose (not vacuous)",
          f"publication Systemorph-MeshWeaver-1901-1: {EXPECTED_FILES} file(s)" in r.stdout
          and f"→ {TARGET}: {DEST}" in r.stdout,
          "it uploaded a full publication before the sibling overwrote it")
    if expect_defect:
        check("PRE-FIX: the superseded run seals its own sentinel over their bytes",
              s.sealed() and r.returncode == 0, f"rc={r.returncode}, {denominator(s)}")
    else:
        check("a run superseded by an equivalent publication SUCCEEDS",
              r.returncode == 0 and "Superseded by an equivalent publication" in r.stdout,
              f"rc={r.returncode}")
        check("…naming the publication that made it",
              "Systemorph-MeshWeaver-1902-1" in r.stdout)
        check("…and counting it apart from a seal this run did not write",
              "targets-published=0 targets-converged=1" in r.stdout,
              "the summary never claims a publication it did not make")
        check("the sibling's seal is left exactly as it is",
              s.stamp(SENTINEL).get("publication") == "Systemorph-MeshWeaver-1902-1",
              f"_complete is stamped {s.stamp(SENTINEL).get('publication')!r}")
        check("nothing of this run's is on the shelf under their seal",
              theirs_only, denominator(s))

    # The SAME fixture, one variable apart: the sibling never seals. Convergence is a positive
    # proof that the publication EXISTS, so an unsealed directory must stay RED — a run reporting
    # a publication that is not there is the silent-nothing outcome, whoever would have made it.
    print("\n…but an unsealed sibling is not a publication:")
    h.reset()
    counter = work / "counter-unsealed"
    inner = h.publish_command(sibling, "Systemorph/MeshWeaver", "1912",
                              {"MOCK_AZ_UPLOAD_COUNTER": counter,
                               "MOCK_AZ_FAIL_UPLOADS_AFTER": EXPECTED_FILES})
    r = h.publish(mine, "Systemorph/MeshWeaver", "1911", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "after",
        "MOCK_AZ_HOOK_ONCE": work / "fired-unsealed",
        "MOCK_AZ_HOOK_CMD": inner,
    })
    s = h.shelf()
    check("the fixture really did overwrite everything without sealing (not vacuous)",
          set(s.bakes_present()) - {"<marker>"} == {"run-b"} and not s.sealed(), denominator(s))
    if not expect_defect:
        check("an unsealed sibling does NOT converge — the run stays red",
              r.returncode != 0 and "entirely superseded" in r.stdout
              and "has not sealed" in r.stdout, f"rc={r.returncode}")

    # And one variable the other way: the sibling seals the same CONTENT but a different bundle
    # SET. `source-commit.txt` cannot see that, so the sealed listing's digest is what does — the
    # reason the check reads `_complete` rather than trusting the content marker alone.
    print("\n…and an equivalent-looking sibling with a DIFFERENT bundle set is refused:")
    h.reset()
    bigger = Bake(work, "run-c", same_sha, surface_shared=True, extra_bundles=("Extra.zip",))
    inner = h.publish_command(bigger, "Systemorph/MeshWeaver", "1922")
    r = h.publish(mine, "Systemorph/MeshWeaver", "1921", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "after",
        "MOCK_AZ_HOOK_ONCE": work / "fired-widerset",
        "MOCK_AZ_HOOK_CMD": inner,
    })
    s = h.shelf()
    check("the fixture really did seal a WIDER set (not vacuous)",
          s.sealed() and len(s.files()) == EXPECTED_FILES + 1, denominator(s))
    if not expect_defect:
        check("a sibling sealing a different bundle set does NOT converge",
              r.returncode != 0 and "entirely superseded" in r.stdout
              and "lists a different bundle set" in r.stdout, f"rc={r.returncode}")

    # ── THE GENERATION LAYOUT: two interleaved publishers cannot write one directory. #3461 ───
    #
    # Phase 2 of Doc/Architecture/SealedPublicationGenerations. The postcondition above turns an
    # overlap from a silent mix into a loud refusal; it is a postcondition, not mutual exclusion,
    # and it leaves the interval between its last read and the seal. This layout removes the shared
    # directory instead: each publication is written under its own run-unique token, so there is
    # nothing to interleave, and a one-line `_current` pointer says which one applies.
    #
    # 🚨 The selector defaults to `flat`, and the three CONTROL cases at the top of this file are
    # the regression suite for that: they run the same script with no BAKE_PUBLICATION_LAYOUT set
    # and must keep passing byte for byte. These cases opt in explicitly.
    gen = {"BAKE_PUBLICATION_LAYOUT": "generation"}

    print("\ngeneration layout — one publisher, on an empty prefix:")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "3001", gen)
    s = h.shelf()
    tok_a = "Systemorph-MeshWeaver-3001-1"
    ga = s.under(tok_a)
    if expect_defect:
        check("PRE-FIX: the layout selector does not exist, so nothing is written under a token",
              s.generations() == [], f"generations={s.generations()}")
    else:
        check("the publication is written into its own generation directory, and sealed there",
              r.returncode == 0 and ga.sealed() and len(ga.files()) == EXPECTED_FILES,
              f"rc={r.returncode}, generation {tok_a}: {denominator(ga)}")
        check("the pointer names it",
              s.pointer() == tok_a, f"_current={s.pointer()!r}")
        # 🚨 PHASE 5 (#3461): no flat compatibility copy is written any more. Until phase 5 this
        # case asserted the opposite — the copy for pre-pointer readers, refreshed in place.
        check("NO flat compatibility copy is written — the prefix holds the pointer and the generation, nothing else",
              not s.sealed() and s.files() == {} and not (s.dest / "modules").exists(),
              f"flat: {denominator(s)}")
        check("the pointer is NOT stamped — it is written after the postcondition, by construction",
              s.stamp(POINTER) == {}, f"stamp={s.stamp(POINTER)!r}")

    # ── 🚨 PHASE 5 (#3461): THE FLAT COMPATIBILITY COPY IS DISPOSED OF — AFTER THE POINTER, SEAL FIRST.
    # ──
    # ── The prefix below starts as every prefix on the share looked before its first phase-5
    # ── publication: a SEALED flat copy (here published by the flat arm, with no pointer at all — the
    # ── migration case, the hardest one, because until the pointer lands the flat copy is the ONLY
    # ── sealed publication a reader of this prefix has). A generation run then publishes.
    # ──
    # ── Merely ceasing to refresh the copy would leave it sealed and complete while `_current` moves
    # ── on, so every torn pointer read would be served a publication frozen at that moment. What is
    # ── asserted is the approved disposal: the pointer lands, THEN `_complete` goes, THEN the files —
    # ── and the fake backend records the reader's view at the instant before EVERY delete, so "a
    # ── reader is never left with neither" is read off the log, not off the script's own lines.
    print("\nphase 5 — a generation publication disposes of the flat copy it makes obsolete:")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "3500")              # flat — no pointer yet
    s = h.shelf()
    check("the fixture really did start from a SEALED flat copy with no pointer (not vacuous)",
          r.returncode == 0 and s.sealed() and len(s.files()) == EXPECTED_FILES and s.pointer() == "",
          f"rc={r.returncode}, {denominator(s)}, _current={s.pointer()!r}")
    (s.dest / "operator-notes.txt").write_text("not part of any publication\n")
    deletes = work / "deletes-migration.log"
    tok_p5 = "Systemorph-MeshWeaver.Plugins-3501-1"
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3501", {
        "MOCK_AZ_DELETE_LOG": deletes, "MOCK_AZ_DISPOSAL_PREFIX": DEST, **gen,
    })
    s = h.shelf()
    rows = [l.split("\t") for l in deletes.read_text().splitlines()] if deletes.is_file() else []
    if not expect_defect:
        check("the generation publication succeeds, sealed and pointed at",
              r.returncode == 0 and s.pointer() == tok_p5 and s.under(tok_p5).sealed()
              and len(s.under(tok_p5).files()) == EXPECTED_FILES
              and set(s.under(tok_p5).bakes_present()) - {"<marker>"} == {"satellite"},
              f"rc={r.returncode}, _current={s.pointer()!r}: {denominator(s.under(tok_p5))}")
        check("the flat copy is GONE: no seal, no bundle, no module, no marker, no modules/ directory",
              not s.sealed() and set(s.files()) == {"operator-notes.txt"}
              and not (s.dest / "modules").exists(),
              f"flat: {denominator(s)}, files={sorted(s.files())}")
        check("…a file that is not part of the flat publication is LEFT, and named",
              (s.dest / "operator-notes.txt").is_file()
              and "1 unrecognised file(s) left in place: operator-notes.txt" in r.stderr,
              "positive identification: the worst case of a pattern that is too narrow is bytes that stay")
        check("…and the pointer itself is never deleted",
              (s.dest / POINTER).is_file() and not any(row[0].endswith("/" + POINTER) for row in rows),
              f"deleted: {[row[0] for row in rows]}")
        check("the fixture really did record every delete (not vacuous)",
              len(rows) == EXPECTED_FILES + 2,
              f"{len(rows)} delete(s) logged, wanted the seal + {EXPECTED_FILES} file(s) + the "
              f"post-disposal re-read of the seal (the legacy-writer postcondition)")
        check("_complete is the FIRST thing deleted, and ALONE — no other file goes while the flat copy is sealed",
              bool(rows) and rows[0][0] == f"{DEST}/{SENTINEL}"
              and all(row[3] == "0" for row in rows[1:]),
              f"delete order: {[row[0].rsplit('/', 2)[-1] + ('(sealed)' if row[3] == '1' else '') for row in rows]}")
        check("the pointer had already LANDED on a sealed generation before the first delete",
              bool(rows) and rows[0][1] == tok_p5 and rows[0][2] == "1" and rows[0][3] == "1",
              f"at the seal's delete: _current={rows[0][1] if rows else '?'}, generation sealed="
              f"{rows[0][2] if rows else '?'}, flat sealed={rows[0][3] if rows else '?'}")
        check("a reader is NEVER left with neither — at every delete a sealed generation is named",
              bool(rows) and all(row[2] == "1" or row[3] == "1" for row in rows),
              f"{sum(1 for row in rows if row[2] != '1' and row[3] != '1')} of {len(rows)} delete(s) left a reader with neither")
        check("…and the log says what it disposed of, with its denominator",
              f"{EXPECTED_FILES} of {EXPECTED_FILES} recognised file(s) deleted" in r.stderr
              and "seal removed" in r.stderr,
              next((l for l in r.stderr.splitlines() if l.startswith("disposed of the flat")), "<no summary line>"))
        check("…and the announcement names the order the code runs",
              f"then {POINTER}, then disposing of the flat compatibility copy ({SENTINEL} first)" in r.stdout,
              "the generation-layout line must match what the log below it shows")

    # The CONTROL for the migration case: a prefix that is NOT published again keeps its flat copy.
    # The disposal is incremental and per prefix — no sweep of the share — so an identity nothing
    # publishes any more keeps the copy an old image's reader may still be resolving.
    print("\nphase 5 — a prefix that is not published again keeps its flat copy (no sweep):")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3510")
    r = h.publish(core, "Systemorph/MeshWeaver", "3511", gen)         # the SAME content ⇒ a skip
    s = h.shelf()
    check("the fixture really did skip (not vacuous)",
          r.returncode == 0 and "already published; skipping" in r.stdout, f"rc={r.returncode}")
    check("a run that publishes nothing disposes of nothing — the flat copy stays sealed and whole",
          s.sealed() and len(s.files()) == EXPECTED_FILES and s.pointer() == "",
          f"flat: {denominator(s)}")

    # ── The seal cannot be removed ⇒ NOTHING is removed, and the target fails. A sealed flat copy that
    # ── is no longer refreshed is exactly the frozen serve phase 5 exists to end, so it must be red.
    print("\nphase 5 — the flat copy's seal cannot be deleted:")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3520")
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3521", {
        "MOCK_AZ_DELETE_FAILS": f"{DEST}/{SENTINEL}", **gen})
    s = h.shelf()
    if not expect_defect:
        check("the target FAILS, naming the seal it could not remove",
              r.returncode != 0 and "STILL SEALED" in r.stderr, f"rc={r.returncode}")
        check("…and nothing else was deleted: the flat copy is still sealed and whole",
              s.sealed() and len(s.files()) == EXPECTED_FILES
              and set(s.bakes_present()) - {"<marker>"} == {"core-cd"},
              f"flat: {denominator(s)}")
        check("…while the new publication stays live for every pointer-following reader",
              s.pointer() == "Systemorph-MeshWeaver.Plugins-3521-1"
              and s.under("Systemorph-MeshWeaver.Plugins-3521-1").sealed(),
              f"_current={s.pointer()!r}")

    # ── Once the seal is gone, a file that cannot be deleted is storage, not a publication: named,
    # ── and not fatal. Going red here would fail a publication that is live and a prefix no reader
    # ── serves, over bytes the next publication removes.
    print("\nphase 5 — a flat file that cannot be deleted AFTER the seal went:")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3530")
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3531", {
        "MOCK_AZ_DELETE_FAILS": f"{DEST}/{BUNDLES[1]}", **gen})
    s = h.shelf()
    if not expect_defect:
        check("the run succeeds: the prefix is unsealed, so a left-over file serves nobody",
              r.returncode == 0 and not s.sealed() and set(s.files()) == {BUNDLES[1]},
              f"rc={r.returncode}, flat: {denominator(s)}, files={sorted(s.files())}")
        check("…and the left-over is named as a warning, never silently",
              f"::warning::could not delete {TARGET}/{DEST}/{BUNDLES[1]}" in r.stderr
              and "UNSEALED but not fully removed" in r.stderr,
              "a disposal that says nothing about what it left is indistinguishable from a complete one")

    # ── 🚨 THE POINTER DID NOT LAND. The CLI reported SUCCESS for files it never stored on this
    # ── share (39 of 45, 2026-09-08). On the migration prefix the flat copy is then the ONLY sealed
    # ── publication there is: disposing of it on the upload's word alone would leave every reader of
    # ── this prefix with NEITHER. The pointer is read back first, and a pointer that is not there
    # ── disposes of nothing.
    print("\nphase 5 — the pointer upload reports success and stores nothing:")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3540")
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3541", {
        "MOCK_AZ_DROP_UPLOAD_OF": POINTER, **gen})
    s = h.shelf()
    check("the fixture really did lose the pointer (not vacuous)",
          s.pointer() == "" and s.under("Systemorph-MeshWeaver.Plugins-3541-1").sealed(),
          f"_current={s.pointer()!r}, generations={s.generations()}")
    if not expect_defect:
        check("the target FAILS, saying the pointer did not land",
              r.returncode != 0 and "The pointer did not land" in r.stdout, f"rc={r.returncode}")
        check("…and the flat copy — the only sealed publication this prefix has — is untouched",
              s.sealed() and len(s.files()) == EXPECTED_FILES
              and set(s.bakes_present()) - {"<marker>"} == {"core-cd"},
              f"flat: {denominator(s)}")

    # ── 🚨 …AND THE POINTER UPLOAD CAN LEAVE THE PREVIOUS POINTER IN PLACE, which is the shape that
    # ── makes "does `_current` name a sealed generation" too weak a read-back (Copilot's review of
    # ── this PR). The share reports SUCCESS for a file it did not store, so the PREVIOUS pointer
    # ── survives — it resolves to the previous generation, sealed and whole. A check that asked only
    # ── "is a generation live" therefore passed, counted this run as published, and deleted the flat
    # ── copy for a publication nobody points at. The read-back compares against THIS run's token.
    print("\nphase 5 — the pointer upload stores nothing and the PREVIOUS pointer survives:")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3580", gen)        # generation A, pointed at
    tok_a5 = "Systemorph-MeshWeaver-3580-1"
    prefix_dir = h.shelf_root / ACCOUNT / SHARE / DEST
    # A flat copy at the prefix, as a producer still running a pre-phase-5 publisher leaves one.
    for p in sorted((prefix_dir / tok_a5).iterdir()):
        if p.is_file():
            shutil.copy2(p, prefix_dir / p.name)
    (prefix_dir / "modules").mkdir(exist_ok=True)
    for p in sorted((prefix_dir / tok_a5 / "modules").iterdir()):
        shutil.copy2(p, prefix_dir / "modules" / p.name)
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3581", {
        "MOCK_AZ_DROP_UPLOAD_OF": POINTER, **gen})
    s = h.shelf()
    check("the fixture really did leave the PREVIOUS pointer live (not vacuous)",
          s.pointer() == tok_a5 and s.under(tok_a5).sealed()
          and "Systemorph-MeshWeaver.Plugins-3581-1" in s.generations(),
          f"_current={s.pointer()!r}, generations={s.generations()}")
    if not expect_defect:
        check("the read-back compares against THIS run's generation, so the target FAILS",
              r.returncode != 0 and "The pointer did not land" in r.stdout
              and "Systemorph-MeshWeaver.Plugins-3581-1" in r.stdout,
              f"rc={r.returncode} — a previous generation being live is not this publication being live")
        check("…and the flat copy is untouched: nothing was disposed of for a publication nobody points at",
              s.sealed() and len(s.files()) == EXPECTED_FILES,
              f"flat: {denominator(s)}")

    # ── 🚨 THE ONE INTERLEAVING THE ORDER CANNOT PREVENT: a producer still running a pre-phase-5
    # ── publisher refreshes the flat copy — unseal, upload, verify, seal LAST — and its seal lands
    # ── AFTER this disposal's deletes. The prefix would then be SEALED over a set this sweep has
    # ── emptied: a complete-looking flat publication with files missing, which a torn pointer read
    # ── would be served. There is no lease on this store, so the answer is a POSTCONDITION: read the
    # ── sentinel again after the deletes and remove it, turning that into "being republished".
    print("\nphase 5 — a legacy writer SEALS the flat copy inside the disposal:")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3590")             # a flat copy to dispose of
    reseal = (f'printf "Chess.zip\\n" > "{h.shelf_root}/{ACCOUNT}/{SHARE}/{DEST}/{SENTINEL}"')
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3591", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "after",
        "MOCK_AZ_HOOK_ONCE": work / "fired-reseal",
        "MOCK_AZ_HOOK_CMD": reseal,
        **gen})
    s = h.shelf()
    check("the fixture really did re-seal the flat copy mid-disposal (not vacuous)",
          (work / "fired-reseal").is_file(), "the hook fired on the last flat file's delete")
    if not expect_defect:
        check("the re-appeared seal is removed again, so no reader can be served an incomplete set",
              r.returncode == 0 and not s.sealed(),
              f"rc={r.returncode}, flat sealed={s.sealed()} — 'being republished' is the state readers handle")
        check("…and it says so, naming the writer that is still refreshing the copy",
              "was written again WHILE this disposal ran" in r.stderr,
              "a postcondition that fires silently is indistinguishable from one that never fires")

    # ── …and the SIBLING case, which must NOT be red: a newer publication takes the pointer in the
    # ── gap between this run's pointer write and its read-back. Nothing is wrong — that run owns the
    # ── prefix and its own disposal — so this one is `superseded`, exactly as the pre-pointer check
    # ── reports it, and it disposes of nothing.
    print("\nphase 5 — a NEWER publication takes the pointer between the write and the read-back:")
    h.reset()
    older5 = Bake(work, "older-5", "e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5")
    newer5 = Bake(work, "newer-5", "f6f6f6f6f6f6f6f6f6f6f6f6f6f6f6f6f6f6f6f6")
    # 🚨 A flat copy of THIRD-PARTY content: publishing `older5` here would make the run under test
    # skip as already-published, and the case would pass having exercised nothing.
    h.publish(core, "Systemorph/MeshWeaver", "3595")             # a flat copy at the prefix
    inner = h.publish_command(newer5, "Systemorph/MeshWeaver", "3597", {
        **gen, "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
        "GH_TOKEN": "stub", "MOCK_GH_AHEAD": newer5.source_sha})
    r = h.publish(older5, "Systemorph/MeshWeaver", "3596", {
        "MOCK_AZ_AFTER_UPLOAD_OF": POINTER,
        "MOCK_AZ_AFTER_UPLOAD_CMD": inner,
        "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
        "GH_TOKEN": "stub", "MOCK_GH_AHEAD": newer5.source_sha,
        **gen})
    s = h.shelf()
    check("the fixture really did hand the pointer to the newer publication (not vacuous)",
          s.pointer() == "Systemorph-MeshWeaver-3597-1" and inner_run_succeeded(work, "3597"),
          f"_current={s.pointer()!r}, inner receipt: {inner_receipt(work, '3597')!r}")
    if not expect_defect:
        check("the run SUCCEEDS as superseded — a sibling winning the pointer is not this run failing",
              r.returncode == 0 and "A newer publication took the pointer" in r.stdout
              and "targets-superseded=1" in r.stdout,
              f"rc={r.returncode}")
        check("…and it disposes of nothing: the prefix belongs to the run that owns the pointer",
              "disposing of the flat compatibility copy beside it" not in r.stdout,
              "the loser of a pointer race must not delete bytes the winner is responsible for")

    # ── 🚨 A FAILED pointer upload must stop the target where it fails. Until this change the
    # ── per-target subshell ran as an `if` CONDITION, where bash suspends `set -e` for the whole body:
    # ── the failed upload was followed by "this publication is now the live one".
    print("\nphase 5 — the pointer upload FAILS:")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3550")
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3551", {
        "MOCK_AZ_FAIL_UPLOAD_OF": POINTER, **gen})
    s = h.shelf()
    check("the fixture really did fail the pointer upload (not vacuous)",
          "simulated upload failure" in r.stderr and s.pointer() == "", f"_current={s.pointer()!r}")
    if not expect_defect:
        check("the target stops AT the failure — it never claims the publication is live",
              r.returncode != 0 and "now the live one" not in r.stdout
              and "disposing of the flat compatibility copy beside it" not in r.stdout,
              f"rc={r.returncode}")
        check("…and the flat copy is untouched",
              s.sealed() and len(s.files()) == EXPECTED_FILES, f"flat: {denominator(s)}")

    # ── The same suspended `set -e`, on the FLAT arm's seal: a failed `_complete` upload printed
    # ── "sealed:" and was counted as a publication. Asserted on the receipt as well as the exit code.
    print("\nthe seal upload FAILS (flat arm):")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "3560", {
        "MOCK_AZ_FAIL_UPLOAD_PATH": f"{DEST}/{SENTINEL}"})
    s = h.shelf()
    check("the fixture really did fail the seal upload (not vacuous)",
          "simulated upload failure" in r.stderr and not s.sealed(), f"sealed={s.sealed()}")
    if not expect_defect:
        check("the target FAILS and never prints 'sealed:' for a seal that is not there",
              r.returncode != 0 and f"sealed: {TARGET}/{DEST}/{SENTINEL}" not in r.stdout,
              f"rc={r.returncode}")

    # …and on the generation arm, where the next step would have moved the pointer to it.
    print("\nthe seal upload FAILS (generation arm):")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3570")
    tok_unsealed = "Systemorph-MeshWeaver.Plugins-3571-1"
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3571", {
        "MOCK_AZ_FAIL_UPLOAD_PATH": f"{DEST}/{tok_unsealed}/{SENTINEL}", **gen})
    s = h.shelf()
    check("the fixture really did leave the generation unsealed (not vacuous)",
          tok_unsealed in s.generations() and not s.under(tok_unsealed).sealed(),
          f"generations={s.generations()}")
    if not expect_defect:
        check("an unsealed generation is never pointed at, and the flat copy is untouched",
              r.returncode != 0 and s.pointer() == "" and s.sealed()
              and len(s.files()) == EXPECTED_FILES,
              f"rc={r.returncode}, _current={s.pointer()!r}, flat: {denominator(s)}")

    # ── THE HEADLINE: interleave two publishers and neither directory can hold the other's bytes.
    print("\ngeneration layout — two publishers interleaved on one prefix:")
    h.reset()
    inner = h.publish_command(sat, "Systemorph/MeshWeaver.Plugins", "3102", gen)
    r = h.publish(core, "Systemorph/MeshWeaver", "3101", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/Systemorph-MeshWeaver-3101-1/{BUNDLES[1]}",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-gen-overlap",
        "MOCK_AZ_HOOK_CMD": inner,
        **gen,
    })
    s = h.shelf()
    tok_core, tok_sat = "Systemorph-MeshWeaver-3101-1", "Systemorph-MeshWeaver.Plugins-3102-1"
    gc, gs = s.under(tok_core), s.under(tok_sat)
    check("the fixture really did interleave them (both generations exist — not vacuous)",
          sorted(s.generations()) == sorted([tok_core, tok_sat]),
          f"generations={s.generations()}")
    if not expect_defect:
        check("each publisher sealed its OWN generation",
              gc.sealed() and gs.sealed(),
              f"{tok_core}: {denominator(gc)} | {tok_sat}: {denominator(gs)}")
        check("neither generation holds a byte of the other — a mix is UNREPRESENTABLE",
              set(gc.bakes_present()) - {"<marker>"} == {"core-cd"}
              and set(gs.bakes_present()) - {"<marker>"} == {"satellite"},
              f"{tok_core} by bake {gc.bakes_present()}, {tok_sat} by bake {gs.bakes_present()}")
        check("both generations are COMPLETE, so whichever the pointer names is whole",
              len(gc.files()) == EXPECTED_FILES and len(gs.files()) == EXPECTED_FILES,
              f"{len(gc.files())} and {len(gs.files())} of {EXPECTED_FILES}")
        check("the pointer names exactly ONE of them, and it is one that exists",
              s.pointer() in (tok_core, tok_sat), f"_current={s.pointer()!r}")
        # 🚨 Until phase 5 this asserted "the flat copy still races, and is never sealed over a mix":
        # both runs rewrote the flat compatibility copy in place, and the loser went red. Phase 5
        # removed that write, so the two runs share NO directory at all — and both SUCCEED.
        check("nothing is written at the prefix itself any more, so there is nothing left to race",
              not s.sealed() and s.files() == {},
              f"flat: {denominator(s)}")
        check("…and so NEITHER interleaved run goes red — an overlap no longer costs a publication",
              r.returncode == 0 and inner_run_succeeded(work, "3102"),
              f"outer rc={r.returncode}; inner receipt: {inner_receipt(work, '3102')!r}")
        check("…and the generation the pointer names is served whole regardless of what the flat copy holds",
              s.under(s.pointer()).sealed()
              and len(s.under(s.pointer()).files()) == EXPECTED_FILES,
              f"_current={s.pointer()!r}: {denominator(s.under(s.pointer()))}")

    # ── 🚨 AND THE POINTER MUST NOT MOVE BACKWARDS WHEN THE FINISH ORDER INVERTS THE CONTENT ORDER.
    # ── The case above deliberately tolerates either generation winning, because for two runs of
    # ── UNORDERED content either answer is whole and correct. This one is the ordered pair, and it
    # ── is the one thing the generation layout can get silently wrong that the flat layout could
    # ── not: under `flat` an overlap writes ONE directory, so the byte-level postcondition finds
    # ── the other run's bytes and refuses; under `generation` the two write disjoint directories,
    # ── there is no mix to refuse, and whichever run finishes LAST moves `_current` — which, when
    # ── that is the run carrying OLDER content, hands every reader a complete, sealed publication
    # ── of older bytes with nothing red anywhere.
    # ──
    # ── The decision-time never-seal-backwards guard cannot see it: it reads the publication that
    # ── was live ~90 seconds earlier, before the newer run sealed. So the question is asked again
    # ── immediately before the pointer write.
    print("\ngeneration layout — the pointer never moves BACKWARDS (the newer run sealed first):")
    h.reset()
    older = Bake(work, "older-content", "e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1")
    newer = Bake(work, "newer-content", "f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2")
    tok_old, tok_new = "Systemorph-MeshWeaver-3701-1", "Systemorph-MeshWeaver-3702-1"
    # The NEWER content publishes (and moves the pointer) while the OLDER run is still uploading.
    inner = h.publish_command(newer, "Systemorph/MeshWeaver", "3702", {
        **gen,
        "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
        "GH_TOKEN": "stub", "MOCK_GH_AHEAD": newer.source_sha,
    })
    # 🚨 …and then a SEALED FLAT COPY of the newer bytes appears at the prefix — the state a
    # producer still running a pre-phase-5 publisher leaves (a reconcile at an older platform-ref
    # refreshes the copy), i.e. a flat copy ANOTHER run is serving. Without it the newer phase-5
    # run has already disposed of the copy and "the superseded run did not delete it" could not be
    # observed at all — the assertion below would pass on a shelf with nothing to delete.
    prefix_dir = f"{h.shelf_root}/{ACCOUNT}/{SHARE}/{DEST}"
    planted = work / "planted-flat-copy"
    inner = (f'{inner}; cp "{prefix_dir}/{tok_new}"/* "{prefix_dir}"/ 2>/dev/null; '
             f'mkdir -p "{prefix_dir}/modules"; cp "{prefix_dir}/{tok_new}"/modules/* "{prefix_dir}/modules"/; '
             f'if [ -f "{prefix_dir}/{SENTINEL}" ]; then echo planted > "{planted}"; fi')
    r = h.publish(older, "Systemorph/MeshWeaver", "3701", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/{tok_old}/{BUNDLES[1]}",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-backwards",
        "MOCK_AZ_HOOK_CMD": inner,
        "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
        "GH_TOKEN": "stub", "MOCK_GH_AHEAD": newer.source_sha,
        **gen,
    })
    s = h.shelf()
    check("the fixture really did invert the order (both generations exist — not vacuous)",
          sorted(s.generations()) == sorted([tok_old, tok_new]),
          f"generations={s.generations()}")
    check("…and the newer run really did seal first, so there was something to take back",
          s.under(tok_new).sealed(), f"{tok_new}: {denominator(s.under(tok_new))}")
    if expect_defect:
        check("PRE-FIX: the older run moved the pointer onto its own publication, so every reader "
              "serves a COMPLETE, SEALED publication of older bytes and nothing is red",
              r.returncode == 0 and s.pointer() == tok_old,
              f"rc={r.returncode}, _current={s.pointer()!r}")
    else:
        check("the pointer is left on the NEWER publication",
              s.pointer() == tok_new and s.under(tok_new).sealed()
              and len(s.under(tok_new).files()) == EXPECTED_FILES,
              f"_current={s.pointer()!r}: {denominator(s.under(tok_new))}")
        check("…and the older run still SUCCEEDS — its content is contained in what is live, so "
              "this is not a failure to report",
              r.returncode == 0, f"rc={r.returncode}")
        check("…and says so, naming both commits rather than leaving a silent no-op",
              "Not moving the pointer backwards" in r.stdout
              and older.source_sha in r.stdout and newer.source_sha in r.stdout,
              "a pointer that was deliberately not moved must be readable as a decision")
        check("…and the summary counts it, on every run, as its own denominator",
              "targets-superseded=1" in r.stdout,
              "a run that published nothing readers see must never be counted as having published")
        check("the older run's generation is sealed and complete, just named by nothing",
              s.under(tok_old).sealed() and len(s.under(tok_old).files()) == EXPECTED_FILES,
              f"{tok_old}: {denominator(s.under(tok_old))} — retention collects it once it is past the window")
        check("the fixture really did plant a sealed flat copy of the NEWER bytes while the older run was in flight (not vacuous)",
              inner_run_succeeded(work, "3702") and planted.is_file(),
              f"inner receipt: {inner_receipt(work, '3702')!r}, planted={planted.is_file()} — observed "
              "at the hook, so this reads what the older run was handed, not what it left")
        check("the SUPERSEDED run disposes of nothing — the flat copy another run is serving is left sealed and whole",
              s.sealed() and len(s.files()) == EXPECTED_FILES
              and set(s.bakes_present()) - {"<marker>"} == {"newer-content"},
              f"flat: {denominator(s)} — a run that lost the pointer race owns nothing at this prefix")

    # ── 🚨 TWO SAME-SOURCE BAKES CARRYING DIFFERENT SURFACES, INTERLEAVED (Copilot on #5818). ────
    # ── One core commit, one framework identity, two portal images: release A's image predates a
    # ── type that release B's carries. A is slower — paused mid-upload — while B publishes, seals
    # ── its generation and moves `_current`; A then resumes and moves the pointer onto its own
    # ── generation, because two equal source shas cannot be ordered. That is not a defect of the
    # ── pointer (either generation is whole and the content is the same) — it is why the pointer
    # ── cannot carry a per-IMAGE fact. The gate reading the shared surface judged B against A's
    # ── image; under the exact-release contract each release is judged against its own.
    # ── `--gate-contract pointer` runs this case against the read it replaced, and it FAILS.
    print(f"\ngeneration layout — interleaved same-source bakes with DIFFERENT surfaces (gate contract: {GATE_CONTRACT}):")
    h.reset()
    same_sha = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3"
    rel_a, rel_b = "3.0.0-ci.9601", "3.0.0-ci.9602"
    slow_a = Bake(work, "surface-a", same_sha, surface_shared=True)
    fast_b = Bake(work, "surface-b", same_sha, surface_shared=True)
    (slow_a.dir / SURFACE).write_text(surface_text(rel_a))
    (fast_b.dir / SURFACE).write_text(surface_text(rel_b))
    tok_a, tok_b = "Systemorph-MeshWeaver-3801-1", "Systemorph-MeshWeaver-3802-1"
    inner = h.publish_command(fast_b, "Systemorph/MeshWeaver", "3802", {
        **gen, "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver", "GH_TOKEN": "stub",
    }, release=rel_b)
    r = h.publish(slow_a, "Systemorph/MeshWeaver", "3801", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/{tok_a}/{BUNDLES[1]}",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-surface-race",
        "MOCK_AZ_HOOK_CMD": inner,
        "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver", "GH_TOKEN": "stub",
        **gen,
    }, release=rel_a)
    s = h.shelf()
    check("the interleaving really happened: both generations sealed, B's FIRST (not vacuous)",
          sorted(s.generations()) == sorted([tok_a, tok_b]) and s.under(tok_a).sealed()
          and s.under(tok_b).sealed() and inner_run_succeeded(work, "3802") and r.returncode == 0,
          f"generations={s.generations()}, rc={r.returncode}, inner: {inner_receipt(work, '3802')!r}")
    check("…and the shared pointer was left on the SLOWER bake's generation — the surface it holds "
          "is release A's, which is exactly why no gate may read it",
          s.pointer() == tok_a
          and (s.under(tok_a).dest / SURFACE).read_text() == surface_text(rel_a),
          f"_current={s.pointer()!r}")
    check("the gate judges release B against B's OWN surface — not the one the pointer names",
          s.gate_surface(rel_b) == surface_text(rel_b),
          f"gate read for {rel_b}: {s.gate_surface(rel_b)!r}")
    check("…and release A against A's own — the faster publication did not overwrite it",
          s.gate_surface(rel_a) == surface_text(rel_a),
          f"gate read for {rel_a}: {s.gate_surface(rel_a)!r}")

    # ── The writer must decide "already published" from the POINTED-TO directory, not the prefix.
    # Getting this wrong is the silent one: the writer would read the flat compatibility copy while
    # portals served the generation, and republish (or skip) against a publication nobody serves.
    print("\ngeneration layout — 'already published' is read from the generation the pointer names:")
    h.reset()
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3201", gen)
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3202", gen)
    s = h.shelf()
    check("the fixture really did publish once (not vacuous)",
          s.pointer() == "Systemorph-MeshWeaver.Plugins-3201-1", f"_current={s.pointer()!r}")
    if not expect_defect:
        check("the same content is skipped — resolved through the pointer, not off the prefix",
              r.returncode == 0 and "already published; skipping" in r.stdout
              and "Systemorph-MeshWeaver.Plugins-3201-1" in r.stdout,
              f"rc={r.returncode}, generations={s.generations()}")
        check("…and nothing new was written",
              s.generations() == ["Systemorph-MeshWeaver.Plugins-3201-1"],
              f"generations={s.generations()}")

    # ── A pointer this writer will not follow must degrade to the flat layout, exactly as the
    # reader does. The escape shapes are the ones that must never be followed at all.
    print("\ngeneration layout — an unusable pointer degrades to the prefix, never to bytes outside it:")
    for label, value in (("an escaping pointer", "../../etc"),
                         ("a rooted pointer", "/etc"),
                         ("a dot pointer", ".."),
                         ("a blank pointer", "   "),
                         ("a dangling pointer", "Systemorph-MeshWeaver-9999-1")):
        h.reset()
        h.publish(core, "Systemorph/MeshWeaver", "3301")          # a flat publication to fall back to
        (h.shelf().dest / POINTER).write_text(value + "\n")
        r = h.publish(core, "Systemorph/MeshWeaver", "3302")
        if not expect_defect:
            check(f"{label} reads the prefix as its own publication",
                  r.returncode == 0 and "already published; skipping" in r.stdout,
                  f"rc={r.returncode}, pointer={value!r}")

    # ── An unknown layout is refused, not silently treated as flat: the value decides where a
    # publication is written and which directory every reader resolves.
    print("\ngeneration layout — an unrecognised selector is refused:")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "3401", {"BAKE_PUBLICATION_LAYOUT": "generations"})
    if not expect_defect:
        check("a typo'd layout fails loudly and publishes nothing",
              r.returncode != 0 and "is not a known publication layout" in r.stdout
              and not h.shelf().sealed(), f"rc={r.returncode}")

    # ── MIXED LAYOUT: one producer of a prefix has flipped to `generation` and the other has not.
    # ── This is not a hypothetical: `prebuilt-bundles/<identity>/plugins` has TWO producers living
    # ── in TWO repositories (core CD's `plugins-bake` and the MeshWeaver.Plugins satellite's own
    # ── `publish-bake`), so phase 4 CANNOT be one atomic change set — the fleet must pass through
    # ── this state. This lane's own `publication-layout` description names what happens then: "the
    # ── new one moves the pointer, the old one replaces the flat copy in place and never touches
    # ── it, so a pointer-following reader keeps serving its generation and never sees the old
    # ── writer's NEWER publication — a stale serve with nothing red anywhere". The writer now makes
    # ── that state UNREACHABLE rather than merely forbidden: the layout belongs to the PREFIX, so a
    # ── live pointer means this run publishes a generation whatever its caller asked for.
    print("\nmixed layout — a FLAT caller on a prefix a generation publisher pointed at:")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3501", gen)
    tok_gen, tok_flat = "Systemorph-MeshWeaver-3501-1", "Systemorph-MeshWeaver.Plugins-3502-1"
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "3502")     # flat — the default, unflipped
    s = h.shelf()
    if expect_defect:
        check("PRE-FIX: the run wrote the FLAT directory and left the pointer on the generation, so "
              "every consumer serves the OLDER publication while this run reports success",
              r.returncode == 0 and s.pointer() == tok_gen and s.generations() == [tok_gen]
              and set(s.bakes_present()) - {"<marker>"} == {"satellite"},
              f"rc={r.returncode}, _current={s.pointer()!r}, generations={s.generations()}")
    else:
        check("the run publishes a GENERATION although its caller asked for flat",
              r.returncode == 0 and sorted(s.generations()) == sorted([tok_gen, tok_flat]),
              f"rc={r.returncode}, generations={s.generations()}")
        check("…and the pointer names THIS run's publication, so consumers resolve what it sealed",
              s.pointer() == tok_flat and s.under(tok_flat).sealed()
              and len(s.under(tok_flat).files()) == EXPECTED_FILES,
              f"_current={s.pointer()!r}: {denominator(s.under(tok_flat))}")
        check("…and it says so out loud, naming the caller that should be flipped",
              "is on the GENERATION layout" in r.stdout and "publication-layout: flat" in r.stdout,
              "a half-migrated prefix must not be repaired silently")
        check("the earlier generation is untouched — nothing went backwards and nothing was deleted",
              s.under(tok_gen).sealed() and len(s.under(tok_gen).files()) == EXPECTED_FILES
              and set(s.under(tok_gen).bakes_present()) - {"<marker>"} == {"core-cd"},
              f"{tok_gen}: {denominator(s.under(tok_gen))}")

    # ── …and the SKIP path. A flat caller whose content is already the live publication must not
    # ── acquire the prefix at all: its decisions are read from the generation the pointer names
    # ── (unchanged), so it skips — and the pointer stays exactly where the other producer put it.
    # ── Retiring or re-pointing here is what would move consumers BACKWARDS, because the pointer is
    # ── moved BEFORE the flat compatibility copy is refreshed.
    print("\nmixed layout — a FLAT caller with the live content changes nothing (never backwards):")
    h.reset()
    h.publish(core, "Systemorph/MeshWeaver", "3601", gen)
    r = h.publish(core, "Systemorph/MeshWeaver", "3602")            # the SAME content, flat
    s = h.shelf()
    check("the fixture really did skip (not vacuous — nothing was republished)",
          r.returncode == 0 and "already published; skipping" in r.stdout, f"rc={r.returncode}")
    check("the pointer is left on the generation the other producer published",
          s.pointer() == "Systemorph-MeshWeaver-3601-1" and s.generations() == ["Systemorph-MeshWeaver-3601-1"],
          f"_current={s.pointer()!r}, generations={s.generations()}")

    # ── FAIL CLOSED: a file that cannot be read back is refused, not assumed unchanged. ────────
    print("\nfail-closed (an unreadable answer is not a permissive one):")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1401", {"MOCK_AZ_SHOW_FAILS": BUNDLES[0]})
    s = h.shelf()
    if expect_defect:
        check("PRE-FIX: nothing reads the publication back at all, so it seals",
              s.sealed() and r.returncode == 0, f"rc={r.returncode}, {denominator(s)}")
    else:
        check("an unreadable file refuses the seal",
              r.returncode != 0 and not s.sealed()
              and "could not be read back" in r.stdout, f"rc={r.returncode}, {denominator(s)}")
        check("an undecidable verdict does NOT remove a sentinel",
              f"removed {DEST}/{SENTINEL}" not in r.stdout)
        # #3731: the refusal lists what the directory actually holds, from inside the job. The
        # listing is a CLI call after the bulk sweep, so it is a second witness with a second
        # client — asserted so the diagnostic cannot rot into its own "the listing itself failed".
        check("the refusal lists what the directory holds (#3731), and the listing succeeded",
              f"what {TARGET}/{DEST} holds now" in r.stdout
              and f"{BUNDLES[0]}\t" in r.stdout and "the listing itself failed" not in r.stdout,
              "the diagnostic group names the refused file with its byte count")

    # ── UNSTAMPED: a publisher that writes no digest is not one of ours. ───────────────────────
    print("\nan incumbent written by a publisher that stamps no digest:")
    h.reset()
    strip = (f'python3 -c "import json,pathlib;'
             f"p=pathlib.Path(r'{h.shelf_root}/{ACCOUNT}/{SHARE}/{DEST}/{BUNDLES[0]}');"
             f"m=pathlib.Path(r'{h.shelf_root}/.meta/{ACCOUNT}/{SHARE}/{DEST}/{BUNDLES[0]}.json');"
             f'm.write_text(json.dumps({{}}))"')
    r = h.publish(core, "Systemorph/MeshWeaver", "1501", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "after",
        "MOCK_AZ_HOOK_ONCE": work / "fired-unstamped",
        "MOCK_AZ_HOOK_CMD": strip,
    })
    s = h.shelf()
    if expect_defect:
        check("PRE-FIX: an unstamped file is invisible and the publication seals",
              s.sealed() and r.returncode == 0, f"rc={r.returncode}, {denominator(s)}")
    else:
        check("a file carrying no digest is treated as foreign, and the seal is refused",
              r.returncode != 0 and not s.sealed()
              and "no digest recorded" in r.stdout, f"rc={r.returncode}, {denominator(s)}")

    # ── DENOMINATOR: the verification covers the whole publication, and says so. ───────────────
    print("\nthe verification prints its denominator:")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1601")
    if expect_defect:
        check("PRE-FIX: no verification runs, so there is no denominator to print",
              "file(s) carry this run's bytes" not in r.stdout)
    else:
        check(f"every one of the {EXPECTED_FILES} published files is verified before the seal",
              f"{EXPECTED_FILES}/{EXPECTED_FILES} file(s) hold this run's bytes" in r.stdout,
              "expected/verified are both printed")

    # ── The read-back loop is fed by a redirect. A command inside it that ate stdin would end it
    # ── early, and a verification covering a PREFIX would report no foreign bytes and SEAL. The
    # ── helper runs OUTSIDE that loop now; this keeps the case honest if it is ever moved back.
    print("\nthe read-back loop cannot be truncated by something eating its stdin:")
    h.reset()
    r = h.publish(core, "Systemorph/MeshWeaver", "1701", {"MOCK_AZ_EAT_STDIN": "1"})
    s = h.shelf()
    if expect_defect:
        check("PRE-FIX: no read-back loop exists to truncate",
              s.sealed() and r.returncode == 0, f"rc={r.returncode}, {denominator(s)}")
    else:
        check("stdin-eating does not truncate the verification",
              r.returncode == 0 and s.sealed()
              and f"{EXPECTED_FILES}/{EXPECTED_FILES} file(s) hold this run's bytes" in r.stdout,
              f"rc={r.returncode}, {denominator(s)} — all {EXPECTED_FILES} still verified")

    # ── SAME LANE: the shape that was actually measured most often. Two pushes to ONE repo bake
    # ── concurrently and land on one identity; a single owner for the prefix does not touch it.
    print("\nsame lane, two concurrent runs (four such overlaps measured in one day; zero cross-lane):")
    h.reset()
    later = Bake(work, "satellite-later", "cccccccccccccccccccccccccccccccccccccccc")
    inner = h.publish_command(later, "Systemorph/MeshWeaver.Plugins", "2402")
    r = h.publish(sat, "Systemorph/MeshWeaver.Plugins", "2401", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/{BUNDLES[1]}",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-samelane",
        "MOCK_AZ_HOOK_CMD": inner,
    })
    s = h.shelf()
    check("the fixture really did produce a two-bake directory (the case is not vacuous)",
          len(set(s.bakes_present()) - {"<marker>"}) > 1, denominator(s))
    if expect_defect:
        check("PRE-FIX: two runs of ONE repo seal a mix just as readily",
              s.sealed_mix(), denominator(s))
    else:
        check("two runs of ONE repo are caught by the same postcondition",
              not s.sealed_mix() and r.returncode != 0
              and "holds a MIX of two publications" in r.stdout,
              f"rc={r.returncode}, {denominator(s)}")
        check("the refusal names same-lane concurrency, not only the other repo",
              "WITHIN one lane" in r.stdout)

    run_lock_cases(h, work, expect_defect)
    if not expect_defect:
        run_rebind_cases(h, work)
        run_round5_cases(h, work)
        run_registry_lock_cases(h, work)
        run_superseded_guard_cases(h, work)
        run_wrapper_contention_cases(h, work)
        run_scope_none_delivery_cases(h, work)
        run_scope_none_workflow_cases()


LOCK_PATH = f"prebuilt-bundles/{IDENTITY}/_publishing.{SOURCE}"


def lease_id_of(holder: str) -> str:
    """The helper's derivation (publish-bake-files.py `lease_id_of`), so a planted lease is one the
    helper could release by naming its holder."""
    import uuid
    return str(uuid.uuid5(uuid.NAMESPACE_URL, f"meshweaver-bake-publication:{holder}"))


def plant_lease(h: "Harness", holder: str, acquired: float | None,
                leased_by: str | None = None, run: tuple[str, str, str] | None = None) -> None:
    """A lease some OTHER publisher holds — written exactly where the fake backend keeps one.

    `holder`/`acquired` is the RECORD on the lock file (None: no record at all); `leased_by` is who
    ACTUALLY holds the lease, when that differs from the record — the hand-off windows Copilot named
    on #6878: a recovered lock re-taken by another waiter, or a fresh holder whose record write has
    not landed, while the file still carries the previous holder's record. `run` is the
    (repository, run id, attempt) a holder in CI records about itself.
    """
    lock = h.shelf_root / ACCOUNT / SHARE / LOCK_PATH
    lock.parent.mkdir(parents=True, exist_ok=True)
    lock.touch()
    lease = h.shelf_root / ".lease" / ACCOUNT / SHARE / LOCK_PATH
    lease.parent.mkdir(parents=True, exist_ok=True)
    lease.write_text(lease_id_of(leased_by or holder))
    meta = h.shelf_root / ".meta" / ACCOUNT / SHARE / (LOCK_PATH + ".json")
    meta.parent.mkdir(parents=True, exist_ok=True)
    if acquired is None:
        if meta.exists():
            meta.unlink()
        old = time.time() - 2 * 3600
        os.utime(lock, (old, old))
    else:
        record = {"holder": holder, "acquired": str(int(acquired))}
        if run:
            record.update(zip(("repository", "runid", "runattempt"), run))
        meta.write_text(json.dumps(record))


def leases_held(h: "Harness") -> list[str]:
    root = h.shelf_root / ".lease"
    return sorted(str(p.relative_to(root)) for p in root.rglob("*") if p.is_file()) if root.is_dir() else []


def wait_for_receipt(log: Path, bound_seconds: float) -> str:
    """The text of a BACKGROUND publication's log once it has finished (receipt or failure), or
    whatever it holds when the bound runs out — the bound is the case's own deadline, and running
    out of it fails the case rather than passing it."""
    deadline = time.monotonic() + bound_seconds
    while time.monotonic() < deadline:
        text = log.read_text() if log.is_file() else ""
        if "bake published:" in text or "bake publication FAILED" in text:
            return text
        time.sleep(0.2)
    return log.read_text() if log.is_file() else ""


def run_lock_cases(h: "Harness", work: Path, expect_defect: bool) -> None:
    # ── MeshWeaver#6877: two CURRENT publishers of the SAME content, both over an OLDER seal. ──
    # The incident, measured: core CD runs 38916358387 (push) and 38916674091 (schedule) both baked
    # source 945d3faf for identity c003e001, both read "sealed from a3cba298, republish", the push
    # run removed `_complete`, and the schedule run's own unseal then failed `ResourceNotFound` —
    # a red CD over a live, correctly-sealed target. Here the second publisher is started IN THE
    # BACKGROUND from inside the first one's upload, so the two genuinely overlap; with the lease it
    # must WAIT (proved by its own log line), then re-read the shelf and find the publication there.
    print("\n#6877: two current publishers of the same content over an older seal:")
    h.reset()
    older = Bake(work, "older-content", "1111111111111111111111111111111111111111")
    h.publish(older, "Systemorph/MeshWeaver", "6870")
    push = Bake(work, "cd-push", "2222222222222222222222222222222222222222")
    schedule = Bake(work, "cd-schedule", "2222222222222222222222222222222222222222")
    inner = h.publish_command(schedule, "Systemorph/MeshWeaver", "6872", takes_lock=True)
    inner_log = work / "inner-6872.log"
    if inner_log.exists():
        inner_log.unlink()
    waiting = "lock: waiting for publication"
    # The hook returns once the second publisher is SEEN waiting (or after 20 s, which is then a
    # failed case below, never a pass): the first publication only continues once the overlap is real.
    hook = (f'( {inner} ) & '
            f'for i in $(seq 1 100); do grep -q "{waiting}" "{inner_log}" 2>/dev/null && break; '
            f'sleep 0.2; done')
    r = h.publish(push, "Systemorph/MeshWeaver", "6871", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-6877",
        "MOCK_AZ_HOOK_CMD": hook,
    })
    second = wait_for_receipt(inner_log, 60)
    s = h.shelf()
    second_receipt = next((l for l in second.splitlines() if l.startswith("bake published:")),
                          "<no receipt>")
    if expect_defect:
        check("PRE-FIX: two overlapping publishers of one prefix cannot both succeed",
              r.returncode != 0 or "FAILED" in second or "bake published:" not in second,
              f"first rc={r.returncode}; second: {second_receipt}; {denominator(s)}")
        return
    check("the second publisher WAITED for the first (the two runs really overlapped)",
          waiting in second, "its own log names the lease it waited on")
    check("the first publisher republished and sealed",
          r.returncode == 0 and "targets-published=1" in r.stdout,
          f"rc={r.returncode}")
    check("the second publisher re-read the shelf under the lease and found this content ALREADY "
          "sealed — green, nothing written",
          "FAILED" not in second and "targets-already=1" in second_receipt, second_receipt)
    check("the shelf is sealed and holds exactly ONE bake's bytes (the first's)",
          s.sealed() and set(s.bakes_present()) - {"<marker>"} == {"cd-push"}, denominator(s))
    check("no lease is left behind", leases_held(h) == [], " ".join(leases_held(h)) or "none")

    # ── Copilot on #6878: two JOBS of ONE run (main-cd's two bake legs) share repository, run id and
    # ── attempt. The lock holder must still tell them apart, or the second walks in as "already held
    # ── by this publication" and either one's exit releases the lease under the other.
    print("\ntwo jobs of ONE run (same repository, run id and attempt) on one prefix:")
    h.reset()
    h.publish(older, "Systemorph/MeshWeaver", "6880")
    leg2 = h.publish_command(schedule, "Systemorph/MeshWeaver", "6882", takes_lock=True)
    leg2_log = work / "inner-6882.log"
    if leg2_log.exists():
        leg2_log.unlink()
    hook = (f'( {leg2} ) & '
            f'for i in $(seq 1 100); do grep -q "{waiting}" "{leg2_log}" 2>/dev/null && break; '
            f'sleep 0.2; done')
    r = h.publish(push, "Systemorph/MeshWeaver", "6882", {
        "MOCK_AZ_HOOK_ON": f"{DEST}/architecture.txt",
        "MOCK_AZ_HOOK_WHEN": "before",
        "MOCK_AZ_HOOK_ONCE": work / "fired-6882",
        "MOCK_AZ_HOOK_CMD": hook,
    })
    second = wait_for_receipt(leg2_log, 60)
    s = h.shelf()
    second_receipt = next((l for l in second.splitlines() if l.startswith("bake published:")),
                          "<no receipt>")
    check("the second job of the SAME run waits for the first — one run is not one lock holder",
          waiting in second and "already held by this publication" not in second,
          "its own log names the lease it waited on")
    check("…then finds the content already sealed; both green, one bake's bytes, no lease left",
          r.returncode == 0 and "FAILED" not in second and "targets-already=1" in second_receipt
          and s.sealed() and set(s.bakes_present()) - {"<marker>"} == {"cd-push"}
          and leases_held(h) == [], f"first rc={r.returncode}; second: {second_receipt}; {denominator(s)}")

    # ── An ABANDONED lease (its holder provably gone) is broken, loudly, and the run publishes. ──
    print("\nan abandoned publication lock is broken on evidence:")
    h.reset()
    plant_lease(h, "Systemorph-MeshWeaver-dead-1", time.time() - 2 * 3600)
    r = h.publish(push, "Systemorph/MeshWeaver", "6873")
    s = h.shelf()
    out = r.stdout + r.stderr
    check("a lease older than any CI job can live is recovered (its OWN lease released), named, and the run seals",
          r.returncode == 0 and s.sealed() and "released the abandoned publication lock" in out
          and "Systemorph-MeshWeaver-dead-1" in out, f"rc={r.returncode}, {denominator(s)}")
    check("…and the run releases its own lease afterwards", leases_held(h) == [],
          " ".join(leases_held(h)) or "none")

    # ── MeshWeaver.Reinsurance#435: attempt 1 lost its runner and left the lock; attempt 2 could not ask
    # ── GitHub (403) and waited itself red. An earlier attempt of the SAME run is over by definition. ──
    print("\na lock left by an earlier attempt of this very run is recovered without asking anyone:")
    repo = "Systemorph/MeshWeaver.Reinsurance"
    no_token = {"GH_TOKEN": "", "GITHUB_TOKEN": "", "PUBLISH_BAKE_LOCK_WAIT_SECONDS": "1"}
    for title, run, ours, recovered in (
        ("attempt 1's fresh lock is recovered by attempt 2 of the same run", (repo, "435", "1"), "2", True),
        ("…by attempt 10 of it too: attempts are numbers, not text", (repo, "435", "9"), "10", True),
        ("the SAME attempt's lock is another job at work: waited for, red", (repo, "435", "2"), "2", False),
        ("an earlier attempt of ANOTHER run says nothing: waited for, red", (repo, "434", "1"), "2", False),
        ("…nor does the same run id in another repository", ("Systemorph/Other", "435", "1"), "2", False),
        ("a holder that recorded no attempt is not judged by it", (repo, "435", ""), "2", False),
    ):
        h.reset()
        plant_lease(h, "holder-435", time.time(), run=run)
        r = h.publish(push, repo, "435", {**no_token, "GITHUB_RUN_ATTEMPT": ours})
        out = r.stdout + r.stderr
        if recovered:
            check(title, r.returncode == 0 and h.shelf().sealed() and leases_held(h) == []
                  and "released the abandoned publication lock" in out and "of this very run" in out,
                  f"rc={r.returncode}")
        else:
            check(title, r.returncode != 0 and not h.shelf().sealed() and leases_held(h) != []
                  and "Publication lock not acquired" in out, f"rc={r.returncode}")

    # ── Copilot on #6878: the evidence describes the RECORDED holder, and the lease may have changed
    # ── hands since. Recovery must release THAT holder's lease or nothing — never revoke another. ──
    print("\nrecovery never revokes a lease it did not observe (the two hand-off windows):")
    h.reset()
    plant_lease(h, "Systemorph-MeshWeaver-dead-2", time.time() - 2 * 3600,
                leased_by="Systemorph-MeshWeaver-live-2")
    r = h.publish(push, "Systemorph/MeshWeaver", "6878", {"PUBLISH_BAKE_LOCK_WAIT_SECONDS": "1"})
    lease_file = h.shelf_root / ".lease" / ACCOUNT / SHARE / LOCK_PATH
    out = r.stdout + r.stderr
    check("a stale RECORD over a LIVE lease (re-taken, or record not yet written) is not revoked: red, live lease intact",
          r.returncode != 0 and not h.shelf().sealed() and lease_file.is_file()
          and lease_file.read_text() == lease_id_of("Systemorph-MeshWeaver-live-2")
          and "changed hands" in out, f"rc={r.returncode}")
    h.reset()
    plant_lease(h, "Systemorph-MeshWeaver-unrecorded", None)
    r = h.publish(push, "Systemorph/MeshWeaver", "6879", {"PUBLISH_BAKE_LOCK_WAIT_SECONDS": "1"})
    check("a lease with NO recorded holder is never judged abandoned, however old the file: red, lease intact",
          r.returncode != 0 and not h.shelf().sealed() and lease_file.is_file()
          and "Publication lock not acquired" in (r.stdout + r.stderr), f"rc={r.returncode}")

    # ── Copilot on #6878: the publisher's release is armed BEFORE its acquire — a lease that landed in
    # ── an acquire that then failed to report success must not be left behind. ──
    print("\nan acquire interrupted after its lease landed leaves no lease behind:")
    h.reset()
    r = h.publish(push, "Systemorph/MeshWeaver", "6883", {"MOCK_LEASE_ACQUIRED_THEN_LOST": SHARE})
    check("the target fails, publishes nothing, and its lease is released by the armed EXIT trap",
          r.returncode != 0 and not h.shelf().sealed() and leases_held(h) == [],
          f"rc={r.returncode}, leases left {leases_held(h)}")

    # ── Copilot on #6878: a release the service refuses must fail the target, never print a receipt. ──
    print("\na publication lock that cannot be released fails the target:")
    h.reset()
    r = h.publish(push, "Systemorph/MeshWeaver", "6880", {"MOCK_LEASE_RELEASE_FAILS": "1"})
    out = r.stdout + r.stderr
    check("a refused release fails the target (the publication sealed, but the lease is left behind)",
          r.returncode != 0 and "could not be released" in out and "bake publication FAILED" in out,
          f"rc={r.returncode}")
    h.reset()
    r = h.publish(push, "Systemorph/MeshWeaver", "6881",
                  {"MOCK_LEASE_RELEASE_FAILS": "1", "MOCK_AZ_FAIL_UPLOAD_PATH": "architecture.txt"})
    check("…and an ORIGINAL failure is preserved, not replaced, when the release fails too",
          r.returncode != 0 and "FAILED" in (r.stdout + r.stderr), f"rc={r.returncode}")

    # ── A LIVE holder is waited for — bounded — and running out of the bound is RED, not a skip. ──
    print("\na live publication lock is waited for, and the wait is bounded and red:")
    h.reset()
    plant_lease(h, "Systemorph-MeshWeaver-live-1", time.time())
    r = h.publish(push, "Systemorph/MeshWeaver", "6874", {"PUBLISH_BAKE_LOCK_WAIT_SECONDS": "1"})
    s = h.shelf()
    out = r.stdout + r.stderr
    check("a lock held by a live publisher is NOT broken; the run goes red naming it",
          r.returncode != 0 and "Publication lock not acquired" in out
          and "Systemorph-MeshWeaver-live-1" in out and leases_held(h) != [],
          f"rc={r.returncode}")
    check("…having written nothing under the prefix", len(s.files()) == 0 and not s.sealed(),
          denominator(s))
    check("…and the failure does NOT advise removing the (live) target",
          "EXISTS and answers" in out and "does NOT exist" not in out)

    # ── A workflow that holds the lock ACROSS steps hands its token over; the script proves it. ──
    print("\na lock held across steps by the calling workflow (BAKE_PUBLISH_LOCK_HOLDER):")
    h.reset()
    env = dict(os.environ)
    env.update(h.base_env())
    env.update({"GITHUB_REPOSITORY": "Systemorph/MeshWeaver.Plugins", "GITHUB_RUN_ID": "6876"})
    held = "Systemorph-MeshWeaver.Plugins-6876-1"
    a = subprocess.run([sys.executable, str(HELPER), "lock", "acquire", "--account", ACCOUNT,
                        "--share", SHARE, "--path", LOCK_PATH, "--holder", held],
                       capture_output=True, text=True, env=env)
    r = h.publish(push, "Systemorph/MeshWeaver.Plugins", "6876", {"BAKE_PUBLISH_LOCK_HOLDER": held})
    s = h.shelf()
    check("a run told it holds the lock PROVES it, publishes, and leaves the release to its caller",
          a.returncode == 0 and r.returncode == 0 and s.sealed()
          and "is held by this publication" in (r.stdout + r.stderr) and leases_held(h) != [],
          f"acquire rc={a.returncode}, publish rc={r.returncode}, leases {leases_held(h)}")
    rel = subprocess.run([sys.executable, str(HELPER), "lock", "release", "--account", ACCOUNT,
                          "--share", SHARE, "--path", LOCK_PATH, "--holder", held],
                         capture_output=True, text=True, env=env)
    check("…and the caller's release frees it", rel.returncode == 0 and leases_held(h) == [],
          f"release rc={rel.returncode}")
    h.reset()
    r = h.publish(push, "Systemorph/MeshWeaver.Plugins", "6877",
                  {"BAKE_PUBLISH_LOCK_HOLDER": "Systemorph-MeshWeaver.Plugins-never-1"})
    s = h.shelf()
    check("a run told it holds a lock it does NOT hold refuses, writing nothing",
          r.returncode != 0 and "but it does not" in (r.stdout + r.stderr) and len(s.files()) == 0,
          f"rc={r.returncode}, {denominator(s)}")

    # ── The removal advice is for a share that is really gone, and only for that. ──
    print("\nthe remove-the-target advice is reserved for a share that does not exist:")
    h.reset()
    r = h.publish(push, "Systemorph/MeshWeaver", "6875", {"MOCK_SHARE_MISSING": "1"})
    out = r.stdout + r.stderr
    check("a missing share is named as missing, with the removal advice",
          r.returncode != 0 and "does NOT exist" in out and "EXISTS and answers" not in out,
          f"rc={r.returncode}")


REBIND = HERE / "rebind-bake-scope.sh"
BAKE_SCOPE = HERE / "bake-scope.sh"
CARRY = HERE / "carry-forward-bundles.sh"
MODULE_DIRS = ["Alpha", "Beta", "Gamma"]

# The CALLER's selector (scripts/affected-modules.py), reduced to what bake-scope.sh reads from it:
# every top-level module directory the range touches is affected, nothing else is mounted, and the
# rest is skipped. The real selector's own semantics are pinned by its own --self-test in the repo
# that owns it; what is under test here is what the lane DOES with its answer.
SELECTOR_STUB = """#!/usr/bin/env python3
import json, subprocess, sys
args = sys.argv[1:]
rng = args[args.index('--range') + 1]
base, head = rng.split('...')
names = subprocess.run(['git', 'diff', '--name-only', base, head], check=True,
                       capture_output=True, text=True).stdout.split()
modules = %s
affected = sorted({n.split('/')[0] for n in names if n.split('/')[0] in modules})
print(json.dumps({'runAll': False, 'affected': affected, 'mount': affected, 'support': [],
                  'skipped': [m for m in modules if m not in affected]}))
""" % MODULE_DIRS


def git(repo: Path, *args: str) -> str:
    return subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True,
                          text=True).stdout.strip()


def content_repo(work: Path, name: str, changes: list[tuple[str, str]]) -> tuple[Path, list[str]]:
    """A linear history: c0 holds every module and the selector; then one commit per change
    (`(module, text)` — the module's file is rewritten to `text`). Returns the repo and its shas."""
    repo = work / name
    if repo.exists():
        shutil.rmtree(repo)
    (repo / "scripts").mkdir(parents=True)
    git(repo, "init", "-q")
    git(repo, "config", "user.email", "harness@example.com")
    git(repo, "config", "user.name", "harness")
    (repo / "scripts" / "affected-modules.py").write_text(SELECTOR_STUB)
    for m in MODULE_DIRS:
        (repo / m).mkdir()
        (repo / m / "module.txt").write_text(f"{m} v0\n")
    git(repo, "add", "-A")
    git(repo, "commit", "-q", "-m", "c0")
    shas = [git(repo, "rev-parse", "HEAD")]
    for module, text in changes:
        (repo / module / "module.txt").write_text(text)
        git(repo, "commit", "-q", "-am", f"{module}: {text.strip()}")
        shas.append(git(repo, "rev-parse", "HEAD"))
    return repo, shas


def plant_publication(h: "Harness", commit: str, stamp: str) -> None:
    """A SEALED flat publication of every module at <commit>, every file stamped by <stamp> exactly
    as publish-bake-bundles.sh stamps it — what a sibling run leaves on the shelf."""
    dest = h.shelf_root / ACCOUNT / SHARE / DEST
    meta = h.shelf_root / ".meta" / ACCOUNT / SHARE / DEST
    if dest.exists():
        shutil.rmtree(dest)
    if meta.exists():
        shutil.rmtree(meta)
    dest.mkdir(parents=True)
    meta.mkdir(parents=True)

    def put(name: str, text: str) -> None:
        (dest / name).write_text(text)
        digest = hashlib.sha256(text.encode()).hexdigest()
        (meta / (name + ".json")).write_text(json.dumps({"digest": digest, "publication": stamp}))

    for m in MODULE_DIRS:
        put(f"{m}.zip", f"{m}.zip sealed by {stamp} at {commit}\n")
    put("source-commit.txt", commit + "\n")
    put(SENTINEL, "".join(f"{m}.zip\n" for m in MODULE_DIRS))


class Lane:
    """One run of the lane's three steps — scope, re-bind under the lock, carry — over the shared
    fake share, as the workflow runs them."""

    def __init__(self, h: "Harness", work: Path, repo: Path, head: str, run_id: str,
                 job: str = "job1"):
        self.h, self.repo, self.head, self.run_id = h, repo, head, run_id
        self.root = work / f"lane-{run_id}-{job}"
        if self.root.exists():
            shutil.rmtree(self.root)
        self.state = self.root / "bake-scope"
        self.bake = self.root / "bake"
        self.bake.mkdir(parents=True)
        # The bake's identity file — what the publish step (and only it) reads from this directory.
        (self.bake / "framework-mvid.txt").write_text(IDENTITY + "\n")
        self.output = self.root / "github-output"
        self.genv = self.root / "github-env"

    def env(self, **extra: str) -> dict[str, str]:
        env = dict(os.environ)
        env["PATH"] = f"{self.h.bin}{os.pathsep}{env['PATH']}"
        env.update(self.h.base_env())
        for k in ("MOCK_LEASE_IGNORE", "MOCK_SHARE_MISSING", "MOCK_SHARE_MISSING_NAMES",
                  "GITHUB_STEP_SUMMARY", "RUNNER_TEMP", "WITHHOLD_PACKAGES"):
            env.pop(k, None)
        env.update({
            "MOCK_AZ_ALLOW_SHOW": "1",
            "IDENTITY": IDENTITY, "SOURCE": SOURCE, "HEAD_SHA": self.head,
            "REPO_DIR": str(self.repo), "EVENT_NAME": "push", "STATE_DIR": str(self.state),
            "GITHUB_REPOSITORY": "Systemorph/MeshWeaver.Plugins", "GITHUB_RUN_ID": self.run_id,
            "GITHUB_OUTPUT": str(self.output), "GITHUB_ENV": str(self.genv),
        })
        env.update(extra)
        return env

    def scope(self, **extra: str) -> tuple[subprocess.CompletedProcess, str]:
        self.output.write_text("")
        r = subprocess.run(["bash", str(BAKE_SCOPE)], capture_output=True, text=True,
                           env=self.env(**extra))
        return r, self.outputs().get("scope", "")

    def bake_what_scope_rebuilt(self, scope: str) -> None:
        """The narrowed bake's output: a bundle for every module the scope rebuilt, at this head."""
        rebuilt = MODULE_DIRS if scope == "full" else json.loads(
            (self.state / "affected.json").read_text())["affected"]
        for m in rebuilt:
            (self.bake / f"{m}.zip").write_text(f"{m}.zip baked by run {self.run_id} at {self.head}\n")

    def rebind(self, original_scope: str, **extra: str) -> subprocess.CompletedProcess:
        self.output.write_text("")
        return subprocess.run(["bash", str(REBIND)], capture_output=True, text=True,
                              env=self.env(ORIGINAL_SCOPE=original_scope, **extra))

    def release(self, **extra: str) -> subprocess.CompletedProcess:
        return subprocess.run(["bash", str(REBIND), "--release"], capture_output=True, text=True,
                              env=self.env(**extra))

    def handed_holder(self) -> str:
        text = self.genv.read_text() if self.genv.is_file() else ""
        return next((l.split("=", 1)[1] for l in text.splitlines()
                     if l.startswith("BAKE_PUBLISH_LOCK_HOLDER=")), "")

    def carry(self) -> subprocess.CompletedProcess:
        return subprocess.run(
            ["bash", str(CARRY), str(self.bake), str(self.state / "published-bundles.txt"), TARGET,
             IDENTITY, SOURCE], capture_output=True, text=True,
            env=self.env(EXPECT_PUBLICATION_FILE=str(self.state / "published-publication.txt")))

    def outputs(self) -> dict[str, str]:
        out: dict[str, str] = {}
        if self.output.is_file():
            for line in self.output.read_text().splitlines():
                k, _, v = line.partition("=")
                out[k] = v
        return out


def run_rebind_cases(h: "Harness", work: Path) -> None:
    # MeshWeaver.Plugins#1785: a narrowed bake reads the publication BEFORE its ~15-minute compile
    # and carries from it AFTER; a sibling that seals in between makes the carry refuse ("The
    # publication moved between the read and the carry") — three times on one day. Under the lock
    # the lane now re-reads and decides (a) superseded, (b) re-bound, or (c) refused, as before.
    repo, (c0, c1, c2, c3) = content_repo(work, "content", [
        ("Alpha", "Alpha v1\n"), ("Beta", "Beta v2\n"), ("Gamma", "Gamma v3\n")])

    # ── CONTROL: nothing moved — the re-bind changes nothing, holds the lock, and releases it. ──
    print("\n#1785 control: the publication did not move while the bake ran:")
    h.reset()
    plant_publication(h, c0, "Plugins-run-P0")
    lane = Lane(h, work, repo, c2, "7001")
    r, scope = lane.scope()
    check("the fixture narrows: c0…c2 rebuilds Alpha and Beta, carries Gamma",
          scope == "narrowed"
          and json.loads((lane.state / "affected.json").read_text())["affected"] == ["Alpha", "Beta"],
          f"scope={scope!r}; {r.stdout[-300:]!r}")
    lane.bake_what_scope_rebuilt(scope)
    r = lane.rebind(scope)
    o = lane.outputs()
    check("an unmoved publication is re-bound to nothing: rebind=unchanged, publish=true",
          r.returncode == 0 and o.get("rebind") == "unchanged" and o.get("publish") == "true",
          f"rc={r.returncode}, outputs={o}; {(r.stdout + r.stderr)[-400:]!r}")
    handed = lane.genv.read_text() if lane.genv.is_file() else ""
    check("…the lock is held from here to the publish, and its INVOCATION-unique holder is handed to the publish step",
          leases_held(h) != [] and "BAKE_PUBLISH_LOCK_HOLDER=Systemorph-MeshWeaver.Plugins-7001-1-lane-pid" in handed,
          " ".join(leases_held(h)))
    c = lane.carry()
    check("…and the carry runs exactly as before", c.returncode == 0 and "carried forward: Gamma.zip" in c.stdout,
          f"rc={c.returncode}; {(c.stdout + c.stderr)[-300:]!r}")
    # A second job of the SAME run (same repository, run id, attempt) must NOT read this lane's lease
    # as its own (Copilot on #6878): its re-bind waits, bounded, and goes red while the first holds it.
    twin = Lane(h, work, repo, c2, "7001", job="job2")
    twin.scope()
    t = subprocess.run(["bash", str(REBIND)], capture_output=True, text=True,
                       env=twin.env(ORIGINAL_SCOPE="narrowed", PUBLISH_BAKE_LOCK_WAIT_SECONDS="1"))
    check("a second job of the SAME run is refused the lane's lock (one run is not one holder)",
          t.returncode != 0 and "Publication lock not acquired" in (t.stdout + t.stderr),
          f"rc={t.returncode}")
    twin.release()
    rel = lane.release()
    check("the always() release frees every lease it took", rel.returncode == 0 and leases_held(h) == [],
          f"rc={rel.returncode}; {rel.stderr[-200:]!r}")

    # ── (b) moved to an OLDER publication this bake covers — re-bound, and the carry then succeeds. ──
    print("\n#1785 (b): a sibling sealed c1 while this run baked c2 from the c0 publication:")
    h.reset()
    plant_publication(h, c0, "Plugins-run-P0")
    lane = Lane(h, work, repo, c2, "7002")
    _, scope = lane.scope()
    lane.bake_what_scope_rebuilt(scope)
    plant_publication(h, c1, "Plugins-run-P1")
    before = lane.carry()
    check("NEGATIVE CONTROL (the defect): without the re-bind the carry refuses — the publication moved",
          before.returncode != 0 and "The publication moved between the read and the carry" in before.stdout,
          f"rc={before.returncode}")
    for f in lane.bake.glob("Gamma.zip"):
        f.unlink()   # what the refused carry fetched is not part of this bake
    r = lane.rebind(scope)
    o = lane.outputs()
    check("re-read under the lock, c1…c2 affects only Beta, which this bake rebuilt: rebind=rebound",
          r.returncode == 0 and o.get("rebind") == "rebound" and o.get("publish") == "true"
          and (lane.state / "published-commit.txt").read_text().strip() == c1
          and (lane.state / "published-publication.txt").read_text().strip() == "Plugins-run-P1",
          f"rc={r.returncode}, outputs={o}; {(r.stdout + r.stderr)[-500:]!r}")
    c = lane.carry()
    check("…and the carry then takes Gamma from the LIVE publication, bound to its stamp",
          c.returncode == 0 and "carried forward: Gamma.zip" in c.stdout
          and "Plugins-run-P1" in (lane.bake / "Gamma.zip").read_text(),
          f"rc={c.returncode}; {(c.stdout + c.stderr)[-400:]!r}")
    lane.release()

    # ── (a) moved to a publication that already holds this content — nothing to publish, green. ──
    for live, label in ((c2, "the same commit"), (c3, "a NEWER commit containing it")):
        print(f"\n#1785 (a): a sibling sealed {label} while this run baked c2:")
        h.reset()
        plant_publication(h, c0, "Plugins-run-P0")
        lane = Lane(h, work, repo, c2, "7003")
        _, scope = lane.scope()
        lane.bake_what_scope_rebuilt(scope)
        plant_publication(h, live, "Plugins-run-Plive")
        r = lane.rebind(scope)
        o = lane.outputs()
        check(f"a live publication of {label} supersedes this run: green, publish=false",
              r.returncode == 0 and o.get("rebind") == "superseded" and o.get("publish") == "false",
              f"rc={r.returncode}, outputs={o}; {(r.stdout + r.stderr)[-400:]!r}")
        check("…and it hands the registry guard the LIVE publication's commit",
              o.get("live-commit") == live, f"live-commit={o.get('live-commit')!r}")
        check("…and the state the scope read is left as it was (nothing is carried or published)",
              (lane.state / "published-commit.txt").read_text().strip() == c0)
        lane.release()

    # ── (c) moved to a publication this bake does NOT cover — refused, as before. ──
    # The measured shape: a REVERT between the two baselines. c0…r2 nets out Gamma (changed, then
    # reverted), so the narrowed bake did not rebuild it; the sibling sealed r1, where Gamma IS
    # changed, so carrying the live Gamma would seal r1's Gamma under r2.
    rrepo, (r0, r1, r2) = content_repo(work, "content-revert", [
        ("Gamma", "Gamma v1\n"), ("Gamma", "Gamma v0\n")])
    (rrepo / "Beta" / "module.txt").write_text("Beta v2\n")
    git(rrepo, "commit", "-q", "-am", "Beta v2")
    r3 = git(rrepo, "rev-parse", "HEAD")
    print("\n#1785 (c): a sibling sealed a commit whose Gamma this bake did not rebuild:")
    h.reset()
    plant_publication(h, r0, "Plugins-run-P0")
    lane = Lane(h, work, rrepo, r3, "7004")
    _, scope = lane.scope()
    check("the fixture narrows to Beta alone (Gamma's change was reverted before this head)",
          scope == "narrowed"
          and json.loads((lane.state / "affected.json").read_text())["affected"] == ["Beta"],
          f"scope={scope!r}")
    lane.bake_what_scope_rebuilt(scope)
    plant_publication(h, r1, "Plugins-run-P1")
    r = lane.rebind(scope)
    o = lane.outputs()
    check("re-read under the lock, Gamma is affected and was NOT rebuilt: refused, red, named",
          r.returncode != 0 and "Carry-forward refused" in r.stdout and "Gamma" in r.stdout
          and o.get("publish") != "true",
          f"rc={r.returncode}, outputs={o}; {(r.stdout + r.stderr)[-500:]!r}")
    check("…the original state is untouched (nothing re-bound, nothing written)",
          (lane.state / "published-commit.txt").read_text().strip() == r0)
    rel = lane.release()
    check("…and the release still frees the lock after the refusal", rel.returncode == 0 and leases_held(h) == [],
          f"rc={rel.returncode}")

    # ── (b) for a FULL bake: everything was rebuilt, so any moved publication is followed. ──
    print("\n#1785 (b, full bake): the publication moved under a bake that rebuilt everything:")
    h.reset()
    plant_publication(h, r0, "Plugins-run-P0")
    lane = Lane(h, work, rrepo, r3, "7005")
    lane.scope()
    lane.bake_what_scope_rebuilt("full")
    plant_publication(h, r1, "Plugins-run-P1")
    lane.genv.write_text("")      # as if the first reading had named no carry source (no seal then)
    r = lane.rebind("full")
    o = lane.outputs()
    check("a full bake follows the live publication: rebind=rebound, publish=true",
          r.returncode == 0 and o.get("rebind") == "rebound" and o.get("publish") == "true",
          f"rc={r.returncode}, outputs={o}; {(r.stdout + r.stderr)[-400:]!r}")
    check("…and the ADOPTED reading's carry source is handed to the carry steps (BAKE_CARRY_TARGET)",
          f"BAKE_CARRY_TARGET={TARGET}" in lane.genv.read_text(), repr(lane.genv.read_text()[-200:]))
    lane.release()


def lease_on(h: "Harness", share: str) -> Path:
    return h.shelf_root / ".lease" / ACCOUNT / share / LOCK_PATH


def run_round5_cases(h: "Harness", work: Path) -> None:
    """Copilot's third round on #6878: the run-status throttle, release of every target, per-target
    isolation, one global lock order, and a live baseline newer than the checkout."""
    import importlib.util
    import io

    # ── the run-status question is throttled apart from the lease poll ──
    print("\nthe holder's run is asked about at most once a minute, whatever the lease poll does:")
    h.reset()
    lock = h.shelf_root / ACCOUNT / SHARE / LOCK_PATH
    lock.parent.mkdir(parents=True, exist_ok=True)
    lock.touch()
    lease = lease_on(h, SHARE)
    lease.parent.mkdir(parents=True, exist_ok=True)
    lease.write_text(lease_id_of("Systemorph-MeshWeaver-busy-1"))
    meta = h.shelf_root / ".meta" / ACCOUNT / SHARE / (LOCK_PATH + ".json")
    meta.parent.mkdir(parents=True, exist_ok=True)
    meta.write_text(json.dumps({"holder": "Systemorph-MeshWeaver-busy-1", "acquired": str(int(time.time())),
                                "repository": "Systemorph/MeshWeaver", "runid": "1", "runattempt": "1"}))
    spec = importlib.util.spec_from_file_location("publish_bake_files_under_test", HELPER)
    helper = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(helper)
    import urllib.request
    calls = {"n": 0}
    real_urlopen = urllib.request.urlopen

    def counting_urlopen(req, timeout=None):
        calls["n"] += 1
        return io.BytesIO(b'{"status": "in_progress"}')

    saved = {k: os.environ.get(k) for k in ("MOCK_AZ_ROOT", "PUBLISH_BAKE_FAKE_SHARE_BACKEND", "GH_TOKEN")}
    os.environ.update({"MOCK_AZ_ROOT": str(h.shelf_root), "PUBLISH_BAKE_FAKE_SHARE_BACKEND": str(h.backend),
                       "GH_TOKEN": "harness-token"})
    urllib.request.urlopen = counting_urlopen
    try:
        rc = helper.main(["lock", "acquire", "--account", ACCOUNT, "--share", SHARE, "--path", LOCK_PATH,
                          "--holder", "Systemorph-MeshWeaver-waiter-1", "--wait-seconds", "3",
                          "--poll-seconds", "0.05"])
    finally:
        urllib.request.urlopen = real_urlopen
        for k, v in saved.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v
    check("~60 lease polls in 3 s ask GitHub about the holder's run ONCE, not once per poll",
          rc == 1 and calls["n"] == 1, f"rc={rc}, run-status requests={calls['n']}")

    repo, (c0, c1, c2) = content_repo(work, "content-r5", [("Alpha", "Alpha v1\n"), ("Beta", "Beta v2\n")])
    two = f"{ACCOUNT}/zeta-share {ACCOUNT}/{SHARE}"   # deliberately NOT in sorted order

    # ── one global lock order ──
    print("\nthe targets are locked in ONE canonical order, whatever order the caller lists them in:")
    h.reset()
    plant_publication(h, c0, "Plugins-run-P0")
    lane = Lane(h, work, repo, c2, "7101")
    lane.scope(BAKE_PUBLISH_TARGETS=two)
    lane.bake_what_scope_rebuilt("full")
    r = lane.rebind("full", BAKE_PUBLISH_TARGETS=two)
    err = r.stderr
    first, second = err.find(f"lock: acquired {ACCOUNT}/{SHARE}/"), err.find(f"lock: acquired {ACCOUNT}/zeta-share/")
    check("listed `zeta-share memex-data`, locked `memex-data` then `zeta-share` (sorted)",
          r.returncode == 0 and 0 <= first < second, f"rc={r.returncode}, positions {first} < {second}")

    # ── release every configured target, not only the ledger ──
    print("\nthe release frees EVERY configured target, even one the ledger never recorded:")
    ledger = Path(str(lane.state) + ".locks-held")
    ledger.write_text(f"{ACCOUNT}/{SHARE}\n")      # as if cancelled before zeta-share's ledger line
    rel = lane.release(BAKE_PUBLISH_TARGETS=two)
    check("a lease missing from the ledger is still released (holder-specific, so safe for every target)",
          rel.returncode == 0 and not lease_on(h, SHARE).exists() and not lease_on(h, "zeta-share").exists(),
          f"rc={rel.returncode}, left: {leases_held(h)}")

    # ── per-target isolation survives the lock ──
    print("\na target whose lock cannot be taken does not stop the healthy ones:")
    h.reset()
    plant_publication(h, c0, "Plugins-run-P0")
    gone = f"{ACCOUNT}/gone-share {ACCOUNT}/{SHARE}"
    lane = Lane(h, work, repo, c2, "7102")
    lane.scope(BAKE_PUBLISH_TARGETS=gone, MOCK_SHARE_MISSING_NAMES="gone-share")
    lane.bake_what_scope_rebuilt("full")
    r = lane.rebind("full", BAKE_PUBLISH_TARGETS=gone, MOCK_SHARE_MISSING_NAMES="gone-share")
    o = lane.outputs()
    check("the re-bind goes on with the target it DID lock, naming the one it could not",
          r.returncode == 0 and o.get("publish") == "true" and "NOT held on" in r.stdout
          and "gone-share" in r.stdout, f"rc={r.returncode}, outputs={o}; {(r.stdout + r.stderr)[-300:]!r}")
    pub = subprocess.run(["bash", str(DEFAULT_SCRIPT), str(lane.bake), SOURCE, c2], capture_output=True,
                         text=True, env=lane.env(BAKE_PUBLISH_TARGETS=gone, MOCK_SHARE_MISSING_NAMES="gone-share",
                                                 BAKE_PUBLISH_LOCK_HOLDER=lane.handed_holder()))
    out = pub.stdout + pub.stderr
    check("…the publish seals the healthy target and fails the gone one by name: the run is still RED",
          pub.returncode != 0 and (h.shelf_root / ACCOUNT / SHARE / DEST / SENTINEL).is_file()
          and "gone-share does NOT exist" in out, f"rc={pub.returncode}")
    lane.release(BAKE_PUBLISH_TARGETS=gone, MOCK_SHARE_MISSING_NAMES="gone-share")

    # ── a live baseline newer than the checkout is fetched, and recognised as superseding ──
    print("\na sibling sealed a commit pushed AFTER this runner checked out:")
    origin, (o0, o1, o2) = content_repo(work, "content-origin", [("Alpha", "Alpha v1\n"), ("Beta", "Beta v2\n")])
    checkout = work / "content-checkout"
    if checkout.exists():
        shutil.rmtree(checkout)
    subprocess.run(["git", "clone", "-q", str(origin), str(checkout)], check=True)
    (origin / "Gamma" / "module.txt").write_text("Gamma v3\n")
    git(origin, "commit", "-q", "-am", "Gamma v3")
    o3 = git(origin, "rev-parse", "HEAD")
    h.reset()
    plant_publication(h, o0, "Plugins-run-P0")
    lane = Lane(h, work, checkout, o2, "7103")
    _, scope = lane.scope()
    lane.bake_what_scope_rebuilt(scope)
    plant_publication(h, o3, "Plugins-run-P3")
    check("the fixture is honest: the checkout does NOT hold the live commit before the re-bind",
          subprocess.run(["git", "-C", str(checkout), "cat-file", "-e", f"{o3}^{{commit}}"]).returncode != 0)
    r = lane.rebind(scope)
    o = lane.outputs()
    check("the re-bind fetches the live commit and sees it contains this one: superseded, green",
          r.returncode == 0 and o.get("rebind") == "superseded" and o.get("publish") == "false",
          f"rc={r.returncode}, outputs={o}; {(r.stdout + r.stderr)[-400:]!r}")
    lane.release()


LOCK_WRAPPER = HERE / "bake-publication-lock.sh"

# A stand-in for the registry publisher's read–decide–tag (push-bundle-publication.sh): read the
# tag, pause where the real one uploads, then move the tag only if this commit is newer than what
# it READ — exactly the comparison the real publisher makes against its earlier resolve.
TAGGER = """#!/usr/bin/env bash
set -euo pipefail
tag="$1"; me="$2"; commit="$3"; go="$4"
seen=$(cat "$tag")
echo "$me read $seen" >&2
for _ in $(seq 1 300); do [ -e "$go" ] && break; sleep 0.1; done
[ -e "$go" ] || { echo "$me: no go signal" >&2; exit 3; }
if [ "${commit#C}" -gt "${seen#C}" ]; then printf '%s\\n' "$commit" > "$tag"; echo "$me tagged $commit" >&2; fi
"""


def run_registry_lock_cases(h: "Harness", work: Path) -> None:
    # Copilot on #6878: the registry publisher reads the tag, uploads, and moves the tag LAST. An
    # older publisher that read C0, paused, and then tagged C1 after a newer one tagged C2 moves the
    # tag BACKWARDS — ordering cannot help, each compares against what it read. The read–decide–tag
    # therefore runs under the prefix lock (bake-publication-lock.sh), around the registry push in
    # both callers.
    tagger = work / "tagger.sh"
    tagger.write_text(TAGGER)
    tagger.chmod(0o755)

    def env(run_id: str) -> dict[str, str]:
        e = dict(os.environ)
        e["PATH"] = f"{h.bin}{os.pathsep}{e['PATH']}"
        e.update(h.base_env())
        e.update({"IDENTITY": IDENTITY, "SOURCE": SOURCE, "GITHUB_REPOSITORY": "Systemorph/MeshWeaver",
                  "GITHUB_RUN_ID": run_id})
        for k in ("BAKE_PUBLISH_LOCK_HOLDER", "MOCK_LEASE_IGNORE"):
            e.pop(k, None)
        return e

    def overlap(locked: bool, targets_a: str = TARGET, targets_b: str = TARGET) -> tuple[str, str, str]:
        h.reset()
        tag = h.shelf_root / "registry-tag"
        tag.write_text("C0\n")
        go_a, go_b = work / "go-a", work / "go-b"
        for g in (go_a, go_b):
            if g.exists():
                g.unlink()
        go_b.touch()                                   # the newer publisher does not pause
        log_a, log_b = work / "tagger-a.log", work / "tagger-b.log"
        pre = [str(LOCK_WRAPPER), "--"] if locked else []
        a = subprocess.Popen(["bash", *pre, str(tagger), str(tag), "A", "C1", str(go_a)],
                             stdout=open(log_a, "w"), stderr=subprocess.STDOUT,
                             env=dict(env("8001"), BAKE_PUBLISH_TARGETS=targets_a))
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline and "A read" not in (log_a.read_text() if log_a.exists() else ""):
            time.sleep(0.05)
        b = subprocess.Popen(["bash", *pre, str(tagger), str(tag), "B", "C2", str(go_b)],
                             stdout=open(log_b, "w"), stderr=subprocess.STDOUT,
                             env=dict(env("8002"), BAKE_PUBLISH_TARGETS=targets_b))
        # Locked: B must be SEEN waiting on A's lease. Unlocked: B simply runs to completion.
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            text = log_b.read_text() if log_b.exists() else ""
            if ("lock: waiting for publication" in text) if locked else (b.poll() is not None):
                break
            time.sleep(0.05)
        go_a.touch()
        a.wait(timeout=60)
        b.wait(timeout=60)
        return tag.read_text().strip(), log_a.read_text(), log_b.read_text()

    print("\nthe registry's read–decide–tag of two overlapping publishers (older C1 slow, newer C2 fast):")
    final, _, _ = overlap(locked=False)
    check("NEGATIVE CONTROL: without the lock the older publisher moves the tag BACK to C1 (the window named on #6878)",
          final == "C1", f"final tag {final}")
    final, la, lb = overlap(locked=True)
    check("under bake-publication-lock.sh the newer publisher WAITS, re-reads C1, and the tag ends on C2",
          final == "C2" and "lock: waiting for publication" in lb and "B read C1" in lb and leases_held(h) == [],
          f"final tag {final}; leases {leases_held(h)}")
    # Copilot on #6878: two callers with DIFFERENT target sets — a list change in flight (`A B` then
    # `B`), or two repositories publishing one prefix. "The first sorted target" was alpha-share for
    # one and memex-data for the other, so both walked in; locking EVERY target makes the shared one
    # (memex-data) exclude them.
    both = f"{ACCOUNT}/alpha-share {TARGET}"
    final, la, lb = overlap(locked=True, targets_a=both, targets_b=TARGET)
    check("callers with DIFFERENT target sets (`alpha memex` vs `memex`) still exclude each other on the shared target: C2",
          final == "C2" and "lock: waiting for publication" in lb and "B read C1" in lb and leases_held(h) == [],
          f"final tag {final}; leases {leases_held(h)}")
    h.reset()
    held = "Systemorph-MeshWeaver.Plugins-8003-1-lane-pid1-r1"
    acq = subprocess.run([sys.executable, str(HELPER), "lock", "acquire", "--account", ACCOUNT, "--share", SHARE,
                          "--path", LOCK_PATH, "--holder", held], capture_output=True, text=True, env=env("8003"))
    ok_run = subprocess.run(["bash", str(LOCK_WRAPPER), "--", "true"], capture_output=True, text=True,
                            env=dict(env("8003"), BAKE_PUBLISH_LOCK_HOLDER=held))
    check("a caller already holding the prefix (BAKE_PUBLISH_LOCK_HOLDER) is PROVED and keeps its lease",
          acq.returncode == 0 and ok_run.returncode == 0 and "is held by this publication" in ok_run.stderr
          and leases_held(h) != [], f"acquire rc={acq.returncode}, run rc={ok_run.returncode}")
    bad_run = subprocess.run(["bash", str(LOCK_WRAPPER), "--", "true"], capture_output=True, text=True,
                             env=dict(env("8003"), BAKE_PUBLISH_LOCK_HOLDER="Systemorph-MeshWeaver-not-the-holder"))
    check("…and one told it holds a lease it does NOT hold runs nothing and fails",
          bad_run.returncode != 0 and "but it does not" in bad_run.stderr, f"rc={bad_run.returncode}")


GUARD = HERE / "check-registry-names-live.sh"

# A recorder in place of push-bundle-publication.sh --published-commit: answers the tag from a file,
# "<commit> <layout> <current layout>", or nothing when the tag is absent.
REGISTRY_TAG_READER = """#!/usr/bin/env bash
set -euo pipefail
case " $* " in *" --published-commit "*) ;; *) echo "recorder: only --published-commit is modelled" >&2; exit 64 ;; esac
[ -f "$MOCK_REGISTRY_TAG" ] && cat "$MOCK_REGISTRY_TAG"
exit 0
"""


def run_wrapper_contention_cases(h: "Harness", work: Path) -> None:
    # Copilot on #6878: a lock that cannot be taken may belong to a LIVE publisher, so the wrapper
    # must refuse rather than go ahead under the targets it did get; only a share confirmed GONE is
    # skipped. And its release must visit every target, or an acquire interrupted after its lease
    # landed leaves that lease behind.
    marker = work / "wrapped-command-ran"

    def wrap(targets: str, **extra: str) -> subprocess.CompletedProcess:
        if marker.exists():
            marker.unlink()
        e = dict(os.environ)
        e["PATH"] = f"{h.bin}{os.pathsep}{e['PATH']}"
        e.update(h.base_env())
        for k in ("BAKE_PUBLISH_LOCK_HOLDER", "MOCK_LEASE_IGNORE"):
            e.pop(k, None)
        e.update({"IDENTITY": IDENTITY, "SOURCE": SOURCE, "BAKE_PUBLISH_TARGETS": targets,
                  "GITHUB_REPOSITORY": "Systemorph/MeshWeaver", "GITHUB_RUN_ID": "9200",
                  "PUBLISH_BAKE_LOCK_WAIT_SECONDS": "1"})
        e.update(extra)
        return subprocess.run(["bash", str(LOCK_WRAPPER), "--", "touch", str(marker)],
                              capture_output=True, text=True, env=e)

    both = f"{ACCOUNT}/alpha-share {TARGET}"
    print("\nthe registry lock wrapper under contention and interruption:")
    h.reset()
    plant_lease(h, "Systemorph-MeshWeaver-live-registry-1", time.time())   # a LIVE holder of memex-data
    r = wrap(both)
    check("a target held by a LIVE publisher past the bound is a REFUSAL — the command does not run under the other target",
          r.returncode != 0 and not marker.exists() and "refusing to run" in (r.stdout + r.stderr)
          and not lease_on(h, "alpha-share").exists(),
          f"rc={r.returncode}, command ran={marker.exists()}, alpha lease left={lease_on(h, 'alpha-share').exists()}")
    h.reset()
    r = wrap(f"{ACCOUNT}/gone-share {TARGET}", MOCK_SHARE_MISSING_NAMES="gone-share")
    check("…while a share confirmed GONE is skipped, named, and the command runs under the rest",
          r.returncode == 0 and marker.exists() and "does not exist" in (r.stdout + r.stderr) and leases_held(h) == [],
          f"rc={r.returncode}, command ran={marker.exists()}")
    h.reset()
    r = wrap(both, MOCK_LEASE_ACQUIRED_THEN_LOST="alpha-share")
    check("an acquire interrupted AFTER its lease landed leaves no lease behind (the release visits every target)",
          r.returncode != 0 and not marker.exists() and leases_held(h) == [],
          f"rc={r.returncode}, leases left {leases_held(h)}")


def run_superseded_guard_cases(h: "Harness", work: Path) -> None:
    # The superseded path (MeshWeaver.Plugins#1785) publishes nothing, so a sibling that sealed the
    # shares and then failed its registry push would leave it GREEN over a stale tag. Its guard reads
    # the tag under the lock and goes red unless the tag names the live commit in the current layout
    # (or a newer commit containing it).
    reader = work / "registry-tag-reader.sh"
    reader.write_text(REGISTRY_TAG_READER)
    reader.chmod(0o755)
    tag = work / "registry-tag"
    live = "c" * 40

    def guard(names: str | None, **extra: str) -> subprocess.CompletedProcess:
        h.reset()
        if names is None:
            if tag.exists():
                tag.unlink()
        else:
            tag.write_text(names + "\n")
        e = dict(os.environ)
        e["PATH"] = f"{h.bin}{os.pathsep}{e['PATH']}"
        e.update(h.base_env())
        for k in ("BAKE_PUBLISH_LOCK_HOLDER", "MOCK_LEASE_IGNORE", "GH_TOKEN", "MOCK_GH_AHEAD"):
            e.pop(k, None)
        e.update({"IDENTITY": IDENTITY, "SOURCE": SOURCE, "BUNDLE_REGISTRY": "registry.example",
                  "LIVE_COMMIT": live, "PUSH_BUNDLE_PUBLICATION": str(reader), "MOCK_REGISTRY_TAG": str(tag),
                  "GITHUB_REPOSITORY": "Systemorph/MeshWeaver.Plugins", "GITHUB_RUN_ID": "9100"})
        e.update(extra)
        return subprocess.run(["bash", str(LOCK_WRAPPER), "--", str(GUARD)], capture_output=True, text=True, env=e)

    print("\nthe superseded path does not stay green over a registry that lacks the live publication:")
    r = guard(f"{live} 2 2")
    check("the tag names the live commit in the current layout: green", r.returncode == 0 and "Verified" in r.stdout,
          f"rc={r.returncode}")
    newer = "d" * 40
    r = guard(f"{newer} 2 2", GH_TOKEN="stub", BAKE_CONTENT_REPOSITORY="Systemorph/MeshWeaver.Plugins",
              MOCK_GH_AHEAD=newer)
    check("the tag names a NEWER commit containing the live one: green", r.returncode == 0 and "NEWER" in r.stdout,
          f"rc={r.returncode}")
    for label, names in (("a stale commit", f"{'b' * 40} 2 2"), ("an ABSENT tag", None),
                         ("the live commit in an OLDER layout", f"{live} 1 2")):
        r = guard(names)
        out = r.stdout + r.stderr
        # NEGATIVE CONTROL, by construction: before this guard the superseded path ran no step at all,
        # so each of these states ended green.
        check(f"{label}: RED, naming the tag and the live commit (the superseded path used to be green here)",
              r.returncode != 0 and "registry does not carry the live publication" in out and live in out,
              f"rc={r.returncode}")
    check("…and the guard ran under the lock and released it", leases_held(h) == [], " ".join(leases_held(h)) or "none")


DELIVER = HERE / "deliver-live-publication.sh"
WORKFLOW = HERE.parent / "workflows" / "node-repo-publish-bake.yml"

# A recorder in place of push-bundle-publication.sh. `--published-commit` answers the tag from a
# file ("<commit> <layout> <current layout>", nothing when absent; MOCK_REGISTRY_UNREADABLE makes it
# fail the way an unreachable registry does). A push records its arguments, copies the directory it
# was handed (what would reach the registry) and moves the "tag" to that directory's source commit
# in the CURRENT layout — what the real publisher does when it pushes.
REGISTRY_RECORDER = """#!/usr/bin/env bash
set -euo pipefail
dir=""; ro=0
for a in "$@"; do [ "$a" = "--published-commit" ] && ro=1; done
if [ "$ro" -eq 1 ]; then
  [ -z "${MOCK_REGISTRY_UNREADABLE:-}" ] || { echo "oras: Get https://registry.example/v2/: connection refused" >&2; exit 1; }
  [ -f "$MOCK_REGISTRY_TAG" ] && cat "$MOCK_REGISTRY_TAG"
  exit 0
fi
printf '%s\\n' "$*" >> "$MOCK_REGISTRY_PUSH_ARGS"
while [ $# -gt 0 ]; do case "$1" in --dir) dir="$2"; shift 2 ;; *) shift ;; esac; done
rm -rf "$MOCK_REGISTRY_DELIVERED"; cp -R "$dir" "$MOCK_REGISTRY_DELIVERED"
printf '%s 2 2\\n' "$(tr -d '[:space:]' < "$dir/source-commit.txt")" > "$MOCK_REGISTRY_TAG"
echo "bundle-publication: index=sha256:recorded"
"""


def run_scope_none_delivery_cases(h: "Harness", work: Path) -> None:
    # MeshWeaver#7323: a lane run whose scope is `none` (the shares already hold this content) used to
    # skip the registry entirely, so a tag left stale or absent by a sealing run's FAILED registry push
    # stayed that way for every later run of that content — its own re-run included. Before this
    # change deliver-live-publication.sh did not exist, so every case below is red on that tree.
    recorder = work / "registry-recorder-7323.sh"
    recorder.write_text(REGISTRY_RECORDER)
    recorder.chmod(0o755)
    tag = work / "registry-tag-7323"
    delivered = work / "registry-delivered-7323"
    push_args = work / "registry-push-args-7323"
    live_sha = "e" * 40
    tester, portal = "sha256:" + "a" * 64, "sha256:" + "b" * 64
    bake = Bake(work, "sealing-7323", live_sha)
    share_dest = h.shelf_root / ACCOUNT / SHARE / DEST
    meta_dest = h.shelf_root / ".meta" / ACCOUNT / SHARE / DEST

    def seal_live() -> tuple[Path, str]:
        """A REAL generation-layout publication by the current publisher — platform record included —
        so the comparison below covers every sidecar the publisher writes today."""
        h.reset()
        r = h.publish(bake, "Systemorph/MeshWeaver.Plugins", "7323", {
            "BAKE_PUBLICATION_LAYOUT": "generation", "BAKE_PLATFORM_SET": "3.1.11076",
            "BAKE_TESTER_REF": f"meshweaver.azurecr.io/mw-plugin-test@{tester}",
            "BAKE_PORTAL_REF": f"meshweaver.azurecr.io/memex-portal-ai@{portal}"})
        gen = (share_dest / POINTER).read_text().strip() if (share_dest / POINTER).is_file() else ""
        if r.returncode != 0 or not gen:
            raise RuntimeError(f"fixture: the sealing publication failed (rc={r.returncode}): "
                               f"{(r.stdout + r.stderr)[-400:]}")
        return share_dest / gen, gen

    def tree(root: Path) -> dict[str, bytes]:
        if not root.is_dir():
            return {}
        return {str(p.relative_to(root)): p.read_bytes() for p in sorted(root.rglob("*")) if p.is_file()}

    def deliver(registry_names: str | None, run_id: str, **extra: str) -> subprocess.CompletedProcess:
        if delivered.exists():
            shutil.rmtree(delivered)
        if push_args.exists():
            push_args.unlink()
        if registry_names is None:
            if tag.exists():
                tag.unlink()
        else:
            tag.write_text(registry_names + "\n")
        e = dict(os.environ)
        e["PATH"] = f"{h.bin}{os.pathsep}{e['PATH']}"
        e.update(h.base_env())
        for k in ("BAKE_PUBLISH_LOCK_HOLDER", "MOCK_LEASE_IGNORE", "GH_TOKEN", "MOCK_GH_AHEAD",
                  "MOCK_REGISTRY_UNREADABLE", "BAKE_CONTENT_REPOSITORY"):
            e.pop(k, None)
        e.update({"IDENTITY": IDENTITY, "SOURCE": SOURCE, "BUNDLE_REGISTRY": "registry.example",
                  "PUSH_BUNDLE_PUBLICATION": str(recorder), "MOCK_REGISTRY_TAG": str(tag),
                  "MOCK_REGISTRY_DELIVERED": str(delivered), "MOCK_REGISTRY_PUSH_ARGS": str(push_args),
                  "MOCK_AZ_ALLOW_SHOW": "1", "GITHUB_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
                  "GITHUB_RUN_ID": run_id,
                  # The lane passes both, so a different commit is ORDERED by default: the stub
                  # answers every other commit as OLDER than the live one (`behind`).
                  "GH_TOKEN": "stub", "BAKE_CONTENT_REPOSITORY": "Systemorph/MeshWeaver.Plugins",
                  "MOCK_GH_AHEAD": live_sha})
        e.update(extra)
        return subprocess.run(["bash", str(LOCK_WRAPPER), "--", str(DELIVER)], capture_output=True,
                              text=True, env=e)

    def tag_now() -> str:
        return tag.read_text().strip() if tag.exists() else "<absent>"

    def tail(r: subprocess.CompletedProcess) -> str:
        return repr((r.stdout + r.stderr)[-300:])

    print("\nscope=none: a run that bakes nothing still proves — or repairs — the registry tag (#7323):")
    gen_dir, gen = seal_live()
    live = tree(gen_dir)
    check("FIXTURE: the live publication is a real generation holding every sidecar the publisher writes",
          {"_complete", "source-commit.txt", "platform-set.json", "platform-surface.json",
           "repository.txt", "architecture.txt", "modules/_index"} <= set(live)
          and len([k for k in live if k.endswith(".zip")]) == len(BUNDLES),
          f"generation {gen}: {sorted(live)}")

    r = deliver(f"{live_sha} 2 2", "9301")
    check("the tag already names the live commit in the current layout: verified, nothing downloaded or pushed",
          r.returncode == 0 and "Verified" in r.stdout and not delivered.exists() and not push_args.exists(),
          f"rc={r.returncode}; {tail(r)}")
    newer = "f" * 40
    r = deliver(f"{newer} 2 2", "9302", GH_TOKEN="stub", BAKE_CONTENT_REPOSITORY="Systemorph/MeshWeaver.Plugins",
                MOCK_GH_AHEAD=newer)
    check("the tag names a NEWER commit containing the live one: verified, the tag is not moved back",
          r.returncode == 0 and "NEWER" in r.stdout and not push_args.exists() and tag_now() == f"{newer} 2 2",
          f"rc={r.returncode}; tag {tag_now()}")

    for label, names in (("stale (an older commit)", f"{'b' * 40} 2 2"), ("ABSENT", None),
                         ("the live commit in an OLDER layout", f"{live_sha} 1 2")):
        before = names or "<absent>"
        r = deliver(names, "9303")
        got = tree(delivered)
        # NEGATIVE CONTROL, by construction: the pre-state is one a `scope=none` run left untouched.
        check(f"NEGATIVE CONTROL: the tag is {label} before the run — the state scope=none used to leave",
              before != f"{live_sha} 2 2", f"tag before: {before}")
        check(f"a tag that is {label} receives the LIVE SHARE publication, byte for byte, and moves to it",
              r.returncode == 0 and got == live and tag_now() == f"{live_sha} 2 2"
              and "Registry repaired" in r.stdout,
              f"rc={r.returncode}; delivered {sorted(got)} vs live {sorted(live)}; tag {tag_now()}; {tail(r)}")
    # THE DISCRIMINATING FIXTURE (as test-publication-pointer-readers.py): a flat copy at the prefix
    # with the SAME names and DIFFERENT bytes. A delivery that ignored `_current` would push the flat
    # bytes; the reader's rules push the generation's.
    for name, text in (("source-commit.txt", "b" * 40 + "\n"), (SENTINEL, f"{BUNDLES[0]}\n"),
                       (BUNDLES[0], "a flat decoy no reader serves\n")):
        (share_dest / name).write_text(text)
    r = deliver(f"{'b' * 40} 2 2", "9303")
    got = tree(delivered)
    check("…from the generation `_current` names, never the flat copy beside it",
          r.returncode == 0 and got == live and tag_now() == f"{live_sha} 2 2",
          f"rc={r.returncode}; delivered {sorted(got)}; tag {tag_now()}; {tail(r)}")
    args = push_args.read_text() if push_args.exists() else ""
    check("…pushed with the publishing path's flags: --skip-if-published and the run's immutable tag",
          "--skip-if-published" in args and "--tag-run 9303" in args, args.strip())
    check("…under the lock, which it released", leases_held(h) == [], " ".join(leases_held(h)) or "none")

    def restamp(rel: str, **fields) -> None:
        mp = meta_dest / gen / (rel + ".json")
        md = json.loads(mp.read_text())
        for k, v in fields.items():
            if v is None:
                md.pop(k, None)
            else:
                md[k] = v
        mp.write_text(json.dumps(md))

    stale = f"{'b' * 40} 2 2"
    gen_dir, gen = seal_live()
    (gen_dir / BUNDLES[0]).write_text("bytes no publisher stamped\n")
    r = deliver(stale, "9304")
    check("a share file that does not hash to its own digest stamp is NOT delivered: red, nothing pushed",
          r.returncode != 0 and "Refusing to deliver it" in (r.stdout + r.stderr) and not push_args.exists()
          and tag_now() == stale, f"rc={r.returncode}; tag {tag_now()}; {tail(r)}")

    # Copilot on the first draft (#6878): a MISSING publication stamp was counted as an owner, so a set
    # stamped by nobody passed as "one publication". Every file unstamped is exactly that shape.
    gen_dir, gen = seal_live()
    for p in sorted(gen_dir.rglob("*")):
        if p.is_file():
            restamp(str(p.relative_to(gen_dir)), publication=None)
    r = deliver(stale, "9305")
    check("a publication whose files carry NO publication stamp is refused — '-' is never an owner",
          r.returncode != 0 and "carries no publication stamp" in (r.stdout + r.stderr)
          and not push_args.exists() and tag_now() == stale, f"rc={r.returncode}; {tail(r)}")
    gen_dir, gen = seal_live()
    restamp("platform-set.json", publication="Systemorph-MeshWeaver-other-run-1")
    r = deliver(stale, "9306")
    check("a set stamped by TWO publications is refused as a mix",
          r.returncode != 0 and "not ONE publication" in (r.stdout + r.stderr) and not push_args.exists(),
          f"rc={r.returncode}; {tail(r)}")

    # Copilot on #7545: a tag naming a commit that cannot be ORDERED against the live one was "stale",
    # so the repair ran — and the publisher's own fallback on an unorderable compare republishes,
    # rolling a NEWER tag backwards. Both unorderable shapes: the compare refused, and no token.
    for label, extra in (("the compare API refused", {"MOCK_GH_FAIL": "1"}), ("no GH_TOKEN", {"GH_TOKEN": ""})):
        gen_dir, gen = seal_live()
        r = deliver(f"{newer} 2 2", "9309", **extra)
        check(f"a tag naming a commit that cannot be ordered ({label}) is RED, nothing pushed, the tag not moved",
              r.returncode != 0 and "could not be ORDERED" in (r.stdout + r.stderr) and not push_args.exists()
              and tag_now() == f"{newer} 2 2", f"rc={r.returncode}; tag {tag_now()}; {tail(r)}")

    # Copilot on #7545: a FAILED `directory exists` for the generation `_current` names read as
    # "absent" and fell back to the flat prefix — here an OLDER publication the tag already names, so
    # the run went green ("Verified") while `_current` served a newer generation.
    gen_dir, gen = seal_live()
    older = "b" * 40
    for name, text in (("source-commit.txt", older + "\n"), (SENTINEL, f"{BUNDLES[0]}\n"),
                       (BUNDLES[0], "an older flat publication\n")):
        (share_dest / name).write_text(text)
    r = deliver(f"{older} 2 2", "9310", MOCK_AZ_FAIL_DIR_EXISTS="1")
    check("a generation whose existence az could not answer is RED — never a fallback to the flat prefix",
          r.returncode != 0 and "could not say whether generation" in (r.stdout + r.stderr)
          and "Verified" not in r.stdout and not push_args.exists(), f"rc={r.returncode}; {tail(r)}")

    # Copilot on #7545: a publication without modules/_index (which the publisher always writes) was
    # delivered module-free and reported repaired.
    gen_dir, gen = seal_live()
    (gen_dir / "modules" / "_index").unlink()
    r = deliver(stale, "9311")
    check("a publication missing modules/_index is refused as INCOMPLETE, nothing pushed",
          r.returncode != 0 and "carries no modules/_index" in (r.stdout + r.stderr) and not push_args.exists()
          and tag_now() == stale, f"rc={r.returncode}; tag {tag_now()}; {tail(r)}")

    # MeshWeaver#8930 (review of #7545): bake-scope.sh decides `none` WITHOUT the lock, and this
    # script delivered the FIRST target's publication. A sibling publisher that sealed NEWER content
    # on target B after that read (and failed on A) left the targets disagreeing, and the repair still
    # delivered A's commit. Under the held locks every target is re-read; a disagreement is RED.
    second = f"{ACCOUNT}/{SHARE}-b"
    second_dest = h.shelf_root / ACCOUNT / f"{SHARE}-b" / DEST
    second_meta = h.shelf_root / ".meta" / ACCOUNT / f"{SHARE}-b" / DEST

    def mirror_to_second() -> None:
        for root, dest in ((share_dest, second_dest), (meta_dest, second_meta)):
            if dest.exists():
                shutil.rmtree(dest)
            shutil.copytree(root, dest)

    gen_dir, gen = seal_live()
    mirror_to_second()
    r = deliver(stale, "9312", BAKE_PUBLISH_TARGETS=f"{TARGET} {second}")
    check("NEGATIVE CONTROL: two targets serving the SAME publication still deliver it, byte for byte",
          r.returncode == 0 and tree(delivered) == tree(gen_dir) and tag_now() == f"{live_sha} 2 2",
          f"rc={r.returncode}; tag {tag_now()}; {tail(r)}")
    gen_dir, gen = seal_live()
    mirror_to_second()
    (second_dest / gen / "source-commit.txt").write_text("c" * 40 + "\n")
    r = deliver(stale, "9313", BAKE_PUBLISH_TARGETS=f"{TARGET} {second}")
    check("targets that DISAGREE on the sealed commit under the lock are RED: nothing pushed, the tag not moved",
          r.returncode != 0 and "publish targets DISAGREE" in (r.stdout + r.stderr) and not push_args.exists()
          and tag_now() == stale, f"rc={r.returncode}; tag {tag_now()}; {tail(r)}")
    gen_dir, gen = seal_live()
    mirror_to_second()
    (second_dest / gen / SENTINEL).write_text(f"{BUNDLES[0]}\n")
    r = deliver(stale, "9314", BAKE_PUBLISH_TARGETS=f"{TARGET} {second}")
    check("targets that disagree on the sealed LISTING (same commit) are RED as well",
          r.returncode != 0 and "publish targets DISAGREE" in (r.stdout + r.stderr) and not push_args.exists(),
          f"rc={r.returncode}; {tail(r)}")
    for dest in (second_dest, second_meta):
        if dest.exists():
            shutil.rmtree(dest)

    gen_dir, gen = seal_live()
    r = deliver(stale, "9307", MOCK_REGISTRY_UNREADABLE="1")
    check("a registry that cannot be READ is red and nothing is pushed — never 'absent', never repaired blind",
          r.returncode != 0 and "could not be" in (r.stdout + r.stderr) and not push_args.exists(),
          f"rc={r.returncode}; {tail(r)}")
    h.reset()
    r = deliver(stale, "9308")
    check("a share holding no sealed publication is red, not a green over an unproven tag",
          r.returncode != 0 and "no SEALED publication" in (r.stdout + r.stderr) and not push_args.exists(),
          f"rc={r.returncode}; {tail(r)}")
    check("…and every refusal released the lock", leases_held(h) == [], " ".join(leases_held(h)) or "none")


def workflow_steps(text: str, job: str) -> list[dict[str, str]]:
    """The steps of one job of a workflow, as {name, if, run, uses, id} — read from the TEXT, so the
    harness needs no YAML library. A step starts at `      - ` under the job's `steps:`."""
    lines = text.splitlines()
    try:
        start = lines.index(f"  {job}:")
    except ValueError:
        return []
    steps: list[dict[str, str]] = []
    cur: dict[str, str] | None = None
    in_steps = False
    for line in lines[start + 1:]:
        if re.match(r"^  [A-Za-z0-9_-]+:\s*$", line):
            break                                   # the next job
        if line.strip() == "steps:":
            in_steps = True
            continue
        if not in_steps:
            continue
        m = re.match(r"^      - (name|uses|id|if|run):\s*(.*)$", line)
        if m:
            cur = {m.group(1): m.group(2).strip()}
            steps.append(cur)
            continue
        m = re.match(r"^        (name|if|run|uses|id|continue-on-error):\s*(.*)$", line)
        if m and cur is not None:
            cur[m.group(1)] = m.group(2).strip()
    return steps


def run_scope_none_workflow_cases() -> None:
    # The script above only helps if the lane RUNS it on `scope=none`, with everything it needs: the
    # storage login, the platform checkout it lives in, a venv the lock wrapper can build (Copilot on
    # the first draft: the probe/heal steps were gated off on exactly this path, so a runner without
    # ensurepip would fail the lock), ORAS and the registry login. Read off the workflow itself.
    print("\nthe lane runs the scope=none registry repair, with every step it depends on (#7323):")
    steps = workflow_steps(WORKFLOW.read_text(), "publish-bake") if WORKFLOW.is_file() else []
    check("the publish-bake job's steps were read (a guard whose subject moved must go red)",
          len(steps) > 40, f"{len(steps)} step(s) in {WORKFLOW}")
    idx = {s.get("name", s.get("uses", "")).strip('"'): i for i, s in enumerate(steps)}
    repair = next((i for i, s in enumerate(steps) if "deliver-live-publication.sh" in s.get("run", "")), None)
    check("a step runs deliver-live-publication.sh under the prefix lock exactly when the scope is `none`",
          repair is not None and "bake-publication-lock.sh --" in steps[repair].get("run", "")
          and steps[repair].get("if", "") == "steps.scope.outputs.scope == 'none'"
          and "continue-on-error" not in steps[repair],
          repr(steps[repair] if repair is not None else None))
    for name in ("Azure login (OIDC)", "Fetch the canonical publish script (platform repo)",
                 "Prove this runner's python3 can build a venv", "Install ORAS (pinned, from the platform checkout)",
                 "Log in to the fleet registry (publisher)"):
        i = idx.get(name)
        cond = steps[i].get("if", "") if i is not None else "<missing step>"
        check(f"'{name}' runs before the repair and is not gated off on `scope=none`",
              i is not None and repair is not None and i < repair and "scope" not in cond,
              f"if: {cond or '<none>'}")
    for name in ("Heal — an interpreter with pip, only because the probe failed",
                 "Assert the healed interpreter builds a venv"):
        i = idx.get(name)
        cond = steps[i].get("if", "") if i is not None else "<missing step>"
        check(f"'{name}' fires on a failed probe whatever the scope",
              cond == "steps.venv-probe.outputs.ok != 'true'", f"if: {cond}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--script", type=Path, default=DEFAULT_SCRIPT,
                    help="the publish script to execute (default: the one beside this file)")
    ap.add_argument("--expect-defect", action="store_true",
                    help="assert the PRE-FIX behaviour instead: overlaps seal a mix. Used to "
                         "falsify the guard by running these same cases against the old script.")
    ap.add_argument("--gate-contract", choices=("release", "pointer"), default="release",
                    help="which surface read the gate model makes: `release` (the contract — "
                         "_releases/_surface/<version>) or `pointer` (the read it replaced — the "
                         "surface `_current` names). `pointer` exists only to falsify the "
                         "interleaved different-surface regression; CI always runs `release`.")
    args = ap.parse_args()
    global GATE_CONTRACT
    GATE_CONTRACT = args.gate_contract

    if not args.script.is_file():
        print(f"::error::{args.script} does not exist — nothing to execute. A harness that cannot "
              f"find its subject must go red, never green.")
        return 1

    print(f"publish-bake overlap harness — executing {args.script}")
    print(f"  identity {IDENTITY}, source '{SOURCE}', {EXPECTED_FILES} file(s) per publication "
          f"({len(BUNDLES)} bundle(s), {len(MODULES)} module(s), 5 marker/index/surface file(s))")
    with tempfile.TemporaryDirectory(prefix="publish-bake-overlap-") as tmp:
        run_cases(args.script, Path(tmp), args.expect_defect)

    total = len(PASSES) + len(FAILURES)
    if total == 0:
        print("::error::the harness ran ZERO assertions — a case list that executes nothing "
              "renders the same green tick as one that passes. Refusing.")
        return 1
    print(f"\n{len(PASSES)} passed, {len(FAILURES)} failed, {total} assertion(s) total.")
    if FAILURES:
        print("::error title=publish-bake overlap harness failed::"
              + "; ".join(FAILURES))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
