#!/usr/bin/env python3
"""superseded-wake.py — an upstream wake OLDER than the publication it would compose bakes nothing (MeshWeaver#9246).

    python3 superseded-wake.py decide --wake-version 4.0.13492 --upstreams "plugins" \\
        --declaration platform-compatibility.json --targets acct/share[/base] \\
        [--platform-script publication-platform.py]
    python3 superseded-wake.py --self-test

THE FAILURE THIS CLOSES
-----------------------
A `meshweaver-upstream-published` wake carries the platform its upstream publication was sealed on
(`client_payload.version` / `platform_image`), and `node-repo-publish-bake.yml` composes its gate
host on that image. The SEED it composes, though, is the upstream's LIVE publication for the
framework identity — and one identity spans many platform patch builds. Measured 2026-11-18: four
wakes from one upstream arrived together (4.0.13492, …13502, …13516, …13523). The three newer ones
baked green; the 4.0.13492 one composed the 4.0.13523 publication on the 4.0.13492 image and went
RED at install (`PackagePlatformFloorException: … needs platform >= 4.0.13502, and this instance
runs 4.0.13492`), then on every package that requires the refused one. Nothing was wrong with the
content; the wake was simply SUPERSEDED by a newer publication whose own wake bakes it.

THE DECISION (pure, every branch in the self-test)
--------------------------------------------------
Read each composed upstream's live publication record (`platform-set.json`, the set it was sealed
on — publication-platform.py's reader, the same one the satellite gate uses) at the identity the
wake's version addresses, and compare it with the wake's version:

  * a record NEWER than the wake          → `superseded=true`: nothing is baked by this wake; the
                                            newer publication's own wake does it. Green, said by name.
  * every record at or below the wake     → `superseded=false`: bake as always.
  * an upstream with no sealed publication, or one sealed before records existed → not evidence of a
                                            newer publication: `superseded=false` (the lane's own
                                            gates judge it, exactly as before this script).
  * the wake's version, or a record's set, cannot be read or ordered → RED (exit 1). An unreadable
                                            answer never reads as "current" and never as "superseded".

Exit 0 = decided (`superseded=` and `reason=` on stdout and in GITHUB_OUTPUT), 1 = refused.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
import sys
from dataclasses import dataclass
from types import ModuleType
from typing import Callable

HERE = os.path.dirname(os.path.abspath(__file__))


def load_platform(path: str | None) -> ModuleType:
    """publication-platform.py, by path (it carries a dash, so it is loaded, not imported)."""
    target = path or os.path.join(HERE, "publication-platform.py")
    if not os.path.isfile(target):
        raise SystemExit(f"::error::publication-platform.py not found at {target} — the publication's platform "
                         "record cannot be read, so whether this wake is superseded cannot be decided")
    spec = importlib.util.spec_from_file_location("publication_platform", target)
    module = importlib.util.module_from_spec(spec)  # type: ignore[arg-type]
    sys.modules["publication_platform"] = module
    spec.loader.exec_module(module)  # type: ignore[union-attr]
    return module


@dataclass(frozen=True)
class Verdict:
    superseded: bool
    reason: str


def decide(pp: ModuleType, wake_version: str, readings: dict) -> Verdict:
    """Pure. `readings` maps an upstream source to publication-platform's Reading."""
    wake = (wake_version or "").strip()
    if pp.parse_set(wake) is None:
        raise pp.Refusal(f"the wake's client_payload.version '{wake}' is not an orderable platform set — whether "
                         "a newer publication superseded it cannot be decided, so nothing is baked on a guess")
    newer: list[str] = []
    for source, reading in sorted(readings.items()):
        if reading.kind != "record" or reading.record is None:
            continue
        order = pp.compare_sets(reading.record.set, wake)
        if order is None:
            raise pp.Refusal(f"the '{source}' publication records set '{reading.record.set}', which cannot be "
                             f"ordered against the wake's {wake} — refusing rather than guessing which is newer")
        if order > 0:
            newer.append(f"'{source}' is sealed on {reading.record.set}")
    if newer:
        return Verdict(True, f"this wake names platform {wake}, but the live publication it would compose is newer "
                             f"({'; '.join(newer)}) — its floors may exceed the {wake} image, and the newer "
                             "publication's own wake bakes it (MeshWeaver#9246)")
    return Verdict(False, f"no composed publication is newer than the wake's platform {wake}")


def emit(rows: dict[str, str]) -> None:
    output = os.environ.get("GITHUB_OUTPUT")
    for k, v in rows.items():
        print(f"{k}={v}")
    if output:
        with open(output, "a", encoding="utf-8") as handle:
            for k, v in rows.items():
                handle.write(f"{k}={v}\n")


def cmd_decide(args: argparse.Namespace, pp: ModuleType, reader: Callable | None = None) -> int:
    upstreams = (args.upstreams or "").split()
    if not upstreams:
        raise pp.Refusal("--upstreams is empty — there is no composed publication to compare the wake with")
    if pp.parse_set((args.wake_version or "").strip()) is None:
        # Refused BEFORE any read: the identity is addressed by the version.
        decide(pp, args.wake_version, {})
    declaration = pp.load_json(args.declaration, "the platform-compatibility declaration")
    identity = pp.key_for(args.wake_version.strip(), declaration)
    if reader is None:
        if not args.targets:
            raise pp.Refusal("bake-publish-targets is empty — the composed publications cannot be read")
        reader = pp.share_reader(args.targets)
    readings = {src: reader(identity, src) for src in upstreams}
    for src, r in readings.items():
        rec = f": {r.record.text()}" if r.record else ""
        print(f"publication '{src}' @ {identity}: {r.kind}{rec} ({r.where})")
    verdict = decide(pp, args.wake_version, readings)
    emit({"superseded": "true" if verdict.superseded else "false", "reason": verdict.reason})
    return 0


def self_test(pp: ModuleType) -> int:
    failures: list[str] = []
    passes = 0

    def check(name: str, ok: bool, detail: object = "") -> None:
        nonlocal passes
        if ok:
            passes += 1
            print(f"  OK   {name}")
        else:
            failures.append(name)
            print(f"  FAIL {name} — {detail}")

    def refused(fn: Callable[[], object]) -> str:
        try:
            fn()
        except pp.Refusal as error:
            return str(error)
        return ""

    digest = {n: "sha256:" + str(n) * 64 for n in range(1, 5)}
    rec = lambda s: pp.Reading("record", pp.Platform(s, digest[1], digest[2]), "share")  # noqa: E731

    print("the reproduction (2026-11-18): four wakes, the live publication on the newest set:")
    live = {"plugins": rec("4.0.13523")}
    v = decide(pp, "4.0.13492", live)
    check("the 4.0.13492 wake is SUPERSEDED by the 4.0.13523 publication", v.superseded, v)
    check("…and the reason names both versions", "4.0.13492" in v.reason and "4.0.13523" in v.reason, v.reason)
    v = decide(pp, "4.0.13523", live)
    check("the 4.0.13523 wake (the live publication's own) is current and bakes", not v.superseded, v)
    print("\ncurrent wakes:")
    check("a record OLDER than the wake is current", not decide(pp, "4.0.13530", live).superseded)
    check("an absent publication is not evidence of a newer one",
          not decide(pp, "4.0.13492", {"plugins": pp.Reading("absent", None, "share")}).superseded)
    check("a publication sealed before records existed is not evidence of a newer one",
          not decide(pp, "4.0.13492", {"plugins": pp.Reading("no-record", None, "share")}).superseded)
    check("ANY newer composed upstream supersedes (two upstreams, one newer)",
          decide(pp, "4.0.13492", {"plugins": rec("4.0.13492"), "reinsurance": rec("4.0.13502")}).superseded)
    check("the legacy notation orders on the same lineage",
          not decide(pp, "3.1.11102", {"plugins": rec("3.0.0-ci.9985")}).superseded)

    print("\nunreadable — RED, never a guess:")
    check("a non-version wake is refused", "not an orderable platform set" in refused(lambda: decide(pp, "latest", live)))
    check("an empty wake version is refused", "not an orderable platform set" in refused(lambda: decide(pp, "", live)))
    check("a record that cannot be ordered against the wake is refused",
          "cannot be" in refused(lambda: decide(pp, "4.0.13492", {"plugins": rec("4.1.0")})))

    print("\nthe command, end to end over a fake share reader:")
    seen: list[tuple[str, str]] = []

    def reader(identity: str, source: str):  # noqa: ANN202
        seen.append((identity, source))
        return rec("4.0.13523")
    decl_path = os.path.join(os.environ.get("RUNNER_TEMP", "/tmp"), f"swd-{os.getpid()}.json")
    with open(decl_path, "w", encoding="utf-8") as handle:
        json.dump({"epoch": 1, "breaks": []}, handle)
    saved = os.environ.pop("GITHUB_OUTPUT", None)
    try:
        ns = argparse.Namespace(wake_version="4.0.13492", upstreams="plugins", declaration=decl_path, targets="")
        rc = cmd_decide(ns, pp, reader)
        check("decide reads the publication at the identity the WAKE's version addresses (c004e001)",
              rc == 0 and seen == [("c004e001", "plugins")], seen)
        check("an unreadable wake version is refused before anything is read",
              "not an orderable" in refused(lambda: cmd_decide(
                  argparse.Namespace(wake_version="x", upstreams="plugins", declaration=decl_path, targets=""),
                  pp, reader)) and len(seen) == 1, seen)
        check("an empty upstream list is refused",
              "upstreams is empty" in refused(lambda: cmd_decide(
                  argparse.Namespace(wake_version="4.0.1", upstreams=" ", declaration=decl_path, targets=""), pp, reader)))
    finally:
        os.remove(decl_path)
        if saved is not None:
            os.environ["GITHUB_OUTPUT"] = saved

    print(f"\n{passes} passed, {len(failures)} failed")
    if failures:
        print("SELF-TEST FAILED: " + "; ".join(failures))
        return 1
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--platform-script", default=None,
                        help="path to publication-platform.py (default: beside this script)")
    sub = parser.add_subparsers(dest="command")
    d = sub.add_parser("decide")
    d.add_argument("--wake-version", required=True)
    d.add_argument("--upstreams", required=True)
    d.add_argument("--declaration", required=True)
    d.add_argument("--targets", default="")
    args = parser.parse_args()
    pp = load_platform(args.platform_script)
    if args.self_test:
        return self_test(pp)
    if args.command != "decide":
        parser.error("a command is required: decide, or --self-test")
    try:
        return cmd_decide(args, pp)
    except pp.Refusal as refusal:
        print(f"::error title=Superseded-wake check refused::{refusal}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
