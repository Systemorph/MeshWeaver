#!/usr/bin/env python3
"""One registry READ with the Azure CLI, bounded per attempt and asked again.

    python3 .github/scripts/az_read.py acr repository show-tags -n meshweaver --repository R -o tsv
    python3 .github/scripts/az_read.py --self-test

WHY
---
The CLI waits 300 s for a connection and retries by itself, so ONE connection the registry does not
answer holds the step for ten minutes. On 2026-12-26 that ended two deliveries (#10283, #10285): the
gate's tag listing took 898 s and its job was cancelled at 15 minutes, and a promotion's took 505 s
before the next listing failed outright. Over the forty CD runs around them every other full listing
took 48 to 112 s (a listing of every MANIFEST takes longer, up to 188 s: list the tags, #10307). The very same listing answered a minute later in another run.

So an attempt that has not answered within AZ_READ_SECONDS (180) is ended and asked again, at most
AZ_READ_ATTEMPTS (2) times: 370 s for a listing that never answers, inside every caller's job limit. An answer is passed on unchanged: stdout only from the attempt that
succeeded, the CLI's exit code when none did (124 for "no answer in time"). The caller decides what
no answer means; nothing here turns one into a success. Exit 3 is the CLI's "not found", which IS an
answer, and is never asked again.

READS ONLY, and only the ones named in READS: a write that did not answer may still have happened, and
asking again would do it twice. Anything else is refused before the CLI is started.
"""
from __future__ import annotations

import contextlib
import os
import signal
import subprocess
import sys
import tempfile
import time

NOT_FOUND = 3
NO_ANSWER = 124
READS = (["acr", "repository", "show-tags"], ["acr", "repository", "show"], ["acr", "manifest", "list-metadata"])


def _attempt(args: list[str], seconds: float) -> tuple[int, bytes]:
    # Its own process group, ended as a group: `az` is a shell wrapper around python, and ending only
    # the wrapper leaves the python that holds the pipe, so the read would wait for it all the same.
    with tempfile.TemporaryFile() as out:
        process = subprocess.Popen(["az", *args], stdout=out, start_new_session=True)
        try:
            code = process.wait(timeout=seconds)
        except subprocess.TimeoutExpired:
            code = NO_ANSWER
            with contextlib.suppress(ProcessLookupError):       # it ended in this very moment
                os.killpg(process.pid, signal.SIGKILL)
            process.wait()
        out.seek(0)
        return code, out.read()


def read(args: list[str]) -> tuple[int, bytes]:
    """(exit code, stdout) of the first attempt that answered, else the last one's code and no output."""
    if args[:3] not in READS:
        raise ValueError(f"az_read.py asks again, so it takes only {', '.join(' '.join(r) for r in READS)} - not: az {' '.join(args[:3])}")
    seconds = float(os.environ.get("AZ_READ_SECONDS", "180"))
    attempts = int(os.environ.get("AZ_READ_ATTEMPTS", "2"))
    wait = float(os.environ.get("AZ_READ_WAIT", "10"))
    code = NO_ANSWER
    for left in range(attempts - 1, -1, -1):
        code, output = _attempt(args, seconds)
        if code == 0:
            return code, output
        what = f"gave no answer in {seconds:.0f} s" if code == NO_ANSWER else f"exited {code}"
        final = code == NOT_FOUND or not left
        print(f"az {' '.join(args[:3])} {what}" + ("" if final else "; asked again"), file=sys.stderr, flush=True)
        if final:
            break
        time.sleep(wait)
    return code, b""


# ── self-test: a stub `az` whose n-th call behaves as the n-th word of AZ_PLAN says ──────────────
STUB = """#!/bin/sh
n=$(($(cat "$AZ_COUNT" 2>/dev/null || echo 0) + 1)); echo "$n" > "$AZ_COUNT"
case "$(echo "$AZ_PLAN" | cut -d' ' -f"$n")" in
  ok) echo "[1]" ;;
  hang) echo partial; sleep 30; echo late ;;
  missing) echo "not found" >&2; exit 3 ;;
  *) echo partial; exit 1 ;;
esac
"""


def self_test() -> int:
    failed = 0
    with tempfile.TemporaryDirectory() as tmp:
        stub = os.path.join(tmp, "az")
        with open(stub, "w", encoding="utf-8") as handle:
            handle.write(STUB)
        os.chmod(stub, 0o755)
        for name, plan, want, calls in (
            ("an answer is passed on", "ok", (0, b"[1]\n"), 1),
            ("a read that does not answer is ended and asked again", "hang ok", (0, b"[1]\n"), 2),
            ("a refused read is asked again, without its partial output", "err ok", (0, b"[1]\n"), 2),
            ("two without an answer is a failure with no output", "hang hang ok", (NO_ANSWER, b""), 2),
            ("the CLI's own exit code is kept", "err err ok", (1, b""), 2),
            ("'not found' is an answer, asked once", "missing ok", (NOT_FOUND, b""), 1),
        ):
            count = os.path.join(tmp, "count")
            if os.path.exists(count):
                os.remove(count)
            env = {**os.environ, "PATH": f"{tmp}:{os.environ['PATH']}", "AZ_COUNT": count, "AZ_PLAN": plan,
                   "AZ_READ_SECONDS": "1", "AZ_READ_WAIT": "0"}
            env.pop("AZ_READ_ATTEMPTS", None)
            started = time.monotonic()
            done = subprocess.run([sys.executable, os.path.abspath(__file__), "acr", "repository", "show-tags"], env=env,
                                  stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=False)
            took = time.monotonic() - started
            with open(count, encoding="utf-8") as handle:
                asked = int(handle.read())
            good = (done.returncode, done.stdout) == want and asked == calls and took < 20
            failed += not good
            print(f"{'✓' if good else '✗'} {name}"
                  + ("" if good else f": got {done.returncode}, {done.stdout!r}, {asked} call(s), {took:.0f} s"))
    for command in ("acr import", "acr build", "acr repository update", "acr manifest metadata update", "acr task run"):
        try:
            read(command.split() + ["-n", "x"])
            refused = False
        except ValueError:
            refused = True
        failed += not refused
        print(f"{'✓' if refused else '✗'} a write is refused, never repeated: az {command}")
    print(f"\n{'✗ ' + str(failed) + ' case(s) failed' if failed else '✓ all self-test cases passed'}")
    return 1 if failed else 0


def main() -> int:
    if sys.argv[1:] == ["--self-test"]:
        return self_test()
    if not sys.argv[1:]:
        print("::error::az_read.py needs the az arguments of one read", file=sys.stderr)
        return 2
    try:
        code, output = read(sys.argv[1:])
    except ValueError as error:
        print(f"::error::{error}", file=sys.stderr)
        return 2
    sys.stdout.buffer.write(output)
    return code


if __name__ == "__main__":
    sys.exit(main())
