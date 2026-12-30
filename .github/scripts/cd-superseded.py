#!/usr/bin/env python3
"""Does the commit main-cd is about to publish CONTAIN the newest set its line already published?

    python3 .github/scripts/cd-superseded.py --newest-set --repository mw-plugin-test --major 4
    python3 .github/scripts/cd-superseded.py --target SHA --newest SHA --compare compare.json
    python3 .github/scripts/cd-superseded.py --admit --target SHA --run-number N --repository R --major 4
    python3 .github/scripts/cd-superseded.py --holder --target SHA --version V --staging TAG --repository R --major 4
    python3 .github/scripts/cd-superseded.py --self-test

WHY
---
A platform set's version is `<major>.<minor>.<run#>` — the number of the run that BUILT it — and
every consumer takes "the newest set" by that number: each install's self-updater, and every
satellite lane that resolves "the newest sealed platform". The invariant that makes that sound is
that a higher number never carries OLDER code. The reconcile path has kept it from the start ("it
heals to HEAD, never to the failed commit"); the push path did not.

`workflow_run` fires once per completed "MeshWeaver Build and Test" run, in COMPLETION order, and
two merges a minute apart finish their builds in either order. The delivery runs then queue behind
the one concurrency slot and each publishes the commit it was handed. Measured on 2026-10-14:
CD #10795 published core 04d56c7 (which carried the xunit.v3.assert 4.0.2 fix, #6738) as 3.1.10795;
CD #10796, triggered 21 s later by the build of its PARENT 6b9944c, ran next — its gate logged
`Newest published set: 04d56c7` and still published 6b9944c as 3.1.10796. Every MeshWeaver.Plugins
main run then resolved 3.1.10796, lost the fix, and failed restore with NU1109 on every portal-hosts
unit until a later set (3.1.10799) superseded it again.

It is not enough that the target is not OLDER (MeshWeaver#10114). 4.0.16659 was built from a branch
head and 4.0.16663 from main's state before that merge: neither contains the other, so the higher
number lacked a change the lower one had. A set must contain the newest one below it.

FOUR QUESTIONS
--------------
`--newest-set` (the gate): which set is the newest of this LINE? The highest set number of the line's
major in the repository's tags, with the commit its image carries. Every line writes the same
repositories, so "the newest commit tag" may be another line's. Prints `newest_short=`.

`--target/--newest/--compare` (the gate, before anything is built): `superseded=true` needs a POSITIVE
finding from the GitHub compare JSON of `<newest>...<target>`: `behind` (every change already shipped)
or `diverged` (the target lacks a published change). No set, the same commit, `ahead`, or an unreadable
compare is `superseded=false` and says which. Prints `relation=` and `superseded=`.

`--admit` (right before the tags are written): the same rule against the newest ADMIT_AGAINST sets
numbered below this run, because another lane can publish while this one builds. FAIL-CLOSED: here an
unreadable registry or compare is a refusal (exit 1). A later run delivers; nothing wrong goes out.

`--holder` (`promote` phase B, before AND after it moves the floating tags, #10494): which set do the
line's floating tags belong to, this run's or one promoted meanwhile? The one whose commit contains the
other's; the number decides between two builds of one commit and where commits give no order. Prints
`holder_version=` and `holder_staging=` (the tag its images carry in every repository). FAIL-CLOSED too.
It reads the most recently written tags only: a complete listing takes over a minute, and a set that is
being promoted at the same time has just written its version tag.
"""
from __future__ import annotations

import argparse
import contextlib
import importlib.util
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import time
from typing import Callable
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import az_read  # noqa: E402
import ghrest  # noqa: E402

ADMIT_AGAINST = 3
HOLDER_WINDOW = 200
COMMIT_TAG = re.compile(r"^(?:staging-)?([0-9a-f]{7})(?:-\d+)?$")


def _platform_version():
    spec = importlib.util.spec_from_file_location(
        "platform_version", os.path.join(os.path.dirname(os.path.abspath(__file__)), "platform-version.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


PV = _platform_version()


def sets_of_line(manifests: list[dict], major: str) -> list[tuple[int, str, str]]:
    """(number, version, short commit) of every set of the line, newest number first. Pure.

    The commit is empty when the tags do not name exactly ONE (a rebuild takes the bare commit tag
    along, and staging tags are cleaned up)."""
    found = []
    for row in manifests:
        tags = row["tags"]
        versions = [t for t in tags if PV.line_of(t) == str(major) and PV.ordinal(t) is not None]
        if not versions:
            continue
        commits = {m.group(1) for t in tags if (m := COMMIT_TAG.match(t))}
        found += [(PV.ordinal(v), v, next(iter(commits)) if len(commits) == 1 else "") for v in versions]
    return sorted(found, reverse=True)


def commit_of(published_set: tuple[int, str, str]) -> str:
    """The commit of the newest set, for the gate; without it the gate says so and `--admit` decides."""
    if not published_set[2]:
        raise ValueError(f"the tags of set {published_set[1]} do not name exactly one commit")
    return published_set[2]


def admit(target: str, number: int, sets: list[tuple[int, str, str]],
          compare_of: Callable[[str, str], dict]) -> tuple[bool, list[str]]:
    """Whether `target` may be tagged as set `number`: it contains the newest sets below it. Pure.

    A set loses its commit tag when a rebuild of the SAME commit takes the tag along, so that commit is
    still named by the set that took it, and is compared there. Refusing instead would stop a line for a
    state no later run repairs. When NO set below can be compared, there is no answer: refused."""
    lines, allowed, seen = [], True, set()
    below = [s for s in sets if s[0] < number]
    if below and not any(short for _, _, short in below):
        raise ValueError(f"none of the {len(below)} published sets below {number} names its commit")
    for _, version, short in below:
        if len(seen) == ADMIT_AGAINST:
            break
        if short in seen:
            continue
        if not short:                                 # said, never silent
            lines.append(f"::warning::{version} was NOT compared: its tags do not name exactly one commit")
            continue
        seen.add(short)
        if target.startswith(short):
            lines.append(f"{version} carries the same commit {short}")
            continue
        compare = compare_of(short, target)
        if compare.get("status") in ("ahead", "identical"):
            lines.append(f"{target[:7]} contains {version} ({short})")
            continue
        allowed = False
        lines.append(f"::error::refusing to tag {target[:7]} as set {number}: it does not contain {version} ({short}), which is "
                     f"already published (compare: {compare.get('status')}). Every consumer takes the highest number and would "
                     f"lose that set's change. Nothing was tagged; the next run delivers a commit that contains both.")
    return allowed, lines or [f"the line has no published set below {number}"]


def holder(target: str, version: str, staging: str, manifests: list[dict], major: str,
           compare_of: Callable[[str, str], dict]) -> tuple[str, str, list[str]]:
    """(version, staging tag, why) of the set the line's floating tags belong to. Pure.

    The staging tag is empty when the set's image does not carry exactly one."""
    number = PV.ordinal(version)
    if number is None or PV.line_of(version) != str(major):
        raise ValueError(f"this run's own version {version!r} is no set of line {major}.x")
    sets = sets_of_line(manifests, major)
    if not sets:
        raise ValueError(f"the listing names no set of line {major}.x, not even this run's own")
    others = [s for s in sets if s[0] > number][:ADMIT_AGAINST] + [s for s in sets if s[0] < number][:ADMIT_AGAINST]
    best, lines = (number, version, target), []
    for other in others:
        by_number = other[0] > best[0]
        if not other[2]:
            newer, why = by_number, "its tags do not name exactly one commit, so the number decides"
        elif best[2].startswith(other[2]) or other[2].startswith(best[2]):
            newer, why = by_number, "the same commit, so the number decides"
        else:
            status = compare_of(best[2], other[2]).get("status")
            if status not in ("ahead", "behind", "diverged"):
                raise ValueError(f"the compare {best[2][:7]}...{other[2]} answered {status!r}")
            newer, why = by_number if status == "diverged" else status == "ahead", f"compare: {status}"
        lines.append(f"{other[1]} ({other[2] or '?'}) is {'newer' if newer else 'not newer'} than {best[1]} ({best[2][:7]}): {why}")
        if newer:
            best = other
    if best[1] == version:
        return version, staging, lines
    tags = {t for row in manifests if best[1] in row["tags"] for t in row["tags"] if t.startswith("staging-")}
    return best[1], tags.pop() if len(tags) == 1 else "", lines


def classify(target: str, newest: str, compare: dict | None) -> tuple[bool, str]:
    """(superseded, reason)."""
    target = (target or "").strip()
    newest = (newest or "").strip()
    if not newest:
        return False, "no published set to compare against"
    if not target:
        return False, "no target commit was named — cannot judge"
    if target.startswith(newest) or newest.startswith(target):
        return False, f"{target[:7]} IS the newest published set — the one-commit-one-set rule decides"
    if not isinstance(compare, dict):
        return False, f"the compare {newest[:7]}...{target[:7]} could not be read — not judged superseded"
    status = compare.get("status")
    ahead = compare.get("ahead_by")
    behind = compare.get("behind_by")
    if status == "behind" and ahead == 0 and isinstance(behind, int) and behind > 0:
        return True, (f"{target[:7]} is {behind} commit(s) BEHIND the newest published set {newest[:7]} — "
                      f"every change in it already shipped, and publishing it would give older code a higher version")
    if status == "diverged" and isinstance(behind, int) and behind > 0:
        return True, (f"{target[:7]} LACKS {behind} commit(s) of the newest published set {newest[:7]} (diverged) — "
                      f"publishing it would give a higher version to code without a change that already shipped")
    return False, f"{target[:7]} is '{status}' relative to {newest[:7]} (ahead {ahead}, behind {behind}) — not superseded"


def _load(path: str | None) -> dict | None:
    if not path:
        return None
    try:
        with open(path, encoding="utf-8") as fh:
            value = json.load(fh)
    except (OSError, ValueError):
        return None
    return value if isinstance(value, dict) else None


def self_test() -> int:
    t = "6b9944cbde4e294acaa7905fbb8cc1c958628fc0"
    n = "04d56c739b2f0c1e9a7d3b6c5e4f8a1d2c3b4a59"
    cases = [
        # (name, target, newest, compare, expected)
        ("the 2026-10-14 shape: parent published after its child", t, n,
         {"status": "behind", "ahead_by": 0, "behind_by": 2}, True),
        ("a newer commit is never superseded", t, n,
         {"status": "ahead", "ahead_by": 2, "behind_by": 0}, False),
        ("the same commit is left to the one-commit-one-set rule", t, t[:7], None, False),
        ("no published set at all", t, "", None, False),
        ("an unreadable compare falls back to publishing", t, n, None, False),
        ("the 2026-12-23 shape: main's state before the merge, after the branch head was published (#10114)",
         "e4e19a3d8", "bef7788e6", {"status": "diverged", "ahead_by": 4, "behind_by": 1}, True),
        ("identical trees with different shas are not superseded", t, n,
         {"status": "identical", "ahead_by": 0, "behind_by": 0}, False),
        ("behind_by 0 is not a positive finding", t, n,
         {"status": "behind", "ahead_by": 0, "behind_by": 0}, False),
        ("a missing target is never judged", "", n,
         {"status": "behind", "ahead_by": 0, "behind_by": 2}, False),
    ]
    failed = 0
    for name, target, newest, compare, expected in cases:
        got, reason = classify(target, newest, compare)
        mark = "✓" if got == expected else "✗"
        if got != expected:
            failed += 1
        print(f"{mark} {name}: superseded={str(got).lower()} — {reason}")
    # The file reader: an unreadable or non-object file is "could not be read", never a crash.
    with tempfile.TemporaryDirectory() as tmp:
        bad = os.path.join(tmp, "bad.json")
        with open(bad, "w", encoding="utf-8") as fh:
            fh.write("[not json")
        arr = os.path.join(tmp, "arr.json")
        with open(arr, "w", encoding="utf-8") as fh:
            fh.write("[]")
        for label, path in (("malformed", bad), ("non-object", arr), ("absent", os.path.join(tmp, "nope.json"))):
            got, _ = classify(t, n, _load(path))
            ok = got is False
            failed += 0 if ok else 1
            print(f"{'✓' if ok else '✗'} a {label} compare file is read as unreadable, not superseded")

    def check(name: str, got: object, want: object) -> None:
        nonlocal failed
        failed += got != want
        print(f"{'✓' if got == want else '✗'} {name}" + ("" if got == want else f": got {got!r}, want {want!r}"))

    def row(*tags: str) -> dict:
        return {"digest": "sha256:0", "tags": list(tags)}

    rows = [row("3.1.16834", "59c85b7", "staging-59c85b7-51664978357", "main3"), row(), row("staging-0000000-9"),
            row("4.0.16663", "e4e19a3", "staging-e4e19a3-51275906948", "main"),
            row("4.0.16659", "staging-bef7788-51274454814")]      # a rebuild moved its bare commit tag away
    check("the newest set is the line's own, although another line published later",
          sets_of_line(rows, "4"), [(16663, "4.0.16663", "e4e19a3"), (16659, "4.0.16659", "bef7788")])
    check("...and the other line sees only its own", sets_of_line(rows, "3"), [(16834, "3.1.16834", "59c85b7")])
    check("the newest is the highest NUMBER, whatever order the registry lists", sets_of_line(rows[::-1], "4")[0][0], 16663)
    # The registry as #10112 and #10119 met it: the highest number was pushed long ago, a lower one late.
    # Asked through `main`, so a window is caught wherever it is put back (#10127): in the one command that is
    # known to list everything (any other is refused here), in what `tagged` returns, or in what `main` uses.
    # 20,000 tags on each side: a cut that keeps more than that from one end goes unnoticed, and it is far
    # above any window somebody would write. The second block reuses the first one's digests and names, each made unique.
    filler = [(f"sha256:{n}", [f"staging-{n:07d}-1"]) for n in range(20000)]
    listed = [{"name": name, "digest": digest} for digest, names in
              filler + [("sha256:late", ["4.0.16659", "bef7788"]), ("sha256:high", ["4.0.16663", "e4e19a3"]),
                        ("sha256:quiet", ["3.1.16834", "59c85b7"])]
              + [(f"{digest}-old", [f"{names[0]}0"]) for digest, names in filler] for name in names]
    whole = ["acr", "repository", "show-tags", "-n", "meshweaver", "--repository", "any",
             "--detail", "-o", "json", "--only-show-errors"]

    def az(cmd: list[str]) -> tuple[int, bytes]:
        if cmd != whole:
            raise AssertionError(f"not the command that is known to list every tag: {cmd}")
        return 0, json.dumps(listed).encode()

    def newest_short(major: str) -> str:
        printed = io.StringIO()
        with (mock.patch.object(az_read, "read", az), contextlib.redirect_stdout(printed),
              mock.patch.object(sys, "argv", ["", "--newest-set", "--repository", "any", "--major", major])):
            main()
        return (printed.getvalue().splitlines() or ["main printed nothing"])[-1]
    check("a late push of a lower number does not hide the highest one", newest_short("4"), "newest_short=e4e19a3")
    check("a quiet line's set is found behind any number of others", newest_short("3"), "newest_short=59c85b7")
    with mock.patch.object(az_read, "read", az):
        check("...and the lower set is still there to be compared with",
              sets_of_line(tagged("any"), "4"), [(16663, "4.0.16663", "e4e19a3"), (16659, "4.0.16659", "bef7788")])
    for bad in (row("4.0.9000"), row("4.0.9000", "aaaaaaa", "bbbbbbb")):
        try:
            admit("e4e19a3", 9001, sets_of_line([bad], "4"), lambda base, head: {"status": "ahead"})
            check("when no published set names exactly one commit, there is no answer", "answered", "raised")
        except ValueError:
            check("when no published set names exactly one commit, there is no answer", "raised", "raised")
    moved = sets_of_line([row("4.0.16664", "main"), row("4.0.16663", "e4e19a3")], "4")      # 16663 rebuilt it and took the tag
    allowed, lines = admit("cd6303a", 16670, moved, lambda base, head: {"status": "ahead"})
    check("a newest set whose commit tag a rebuild took does not stop the line", allowed, True)
    check("...the run says that it was not compared", any("4.0.16664 was NOT compared" in text for text in lines), True)
    check("...and its commit is still compared, at the set that took the tag",
          admit("bef7788", 16670, moved, lambda base, head: {"status": "diverged"})[0], False)

    relation = {("bef7788", "e4e19a3"): "diverged", ("e4e19a3", "cd6303a"): "ahead", ("bef7788", "cd6303a"): "ahead",
                ("e4e19a3", "d00d000"): "behind", ("bef7788", "d00d000"): "behind"}

    def ask(target: str, number: int, sets: list[tuple[int, str, str]]) -> bool:
        return admit(target, number, sets, lambda base, head: {"status": relation[(base, head)]})[0]
    both = sets_of_line(rows, "4")
    check("the measured pair: 16663 is refused after 16659", ask("e4e19a3", 16663, both), False)
    check("the merge that contains both is admitted", ask("cd6303a", 16670, both), True)
    check("an older commit is refused under a higher number", ask("d00d000", 16670, both), False)
    check("a rebuild of the newest set's commit is admitted", ask("e4e19a3", 16670, both[:1]), True)
    check("...but not when an older set still holds a change it lacks", ask("e4e19a3", 16670, both), False)
    check("the first set of a line is admitted", ask("e4e19a3", 16663, []), True)
    check("a re-run of the same number is not judged against itself", ask("e4e19a3", 16663, both[:1]), True)
    check("a set with a HIGHER number does not hold a lower one back", ask("bef7788", 16659, both), True)

    # --holder (#10494): c1 → c2 → c3 is the line; x left it at c1.
    order = {"c100000": 1, "c200000": 2, "c300000": 3}

    def ordered(base: str, head: str) -> dict:
        if "d000000" in (base, head):
            return {"status": "diverged"}
        return {"status": "ahead" if order[head[:7]] > order[base[:7]] else "behind"}

    def held(version: str, commit: str, *others: dict) -> tuple[str, str]:
        own = row(version, f"staging-{commit}-1", commit)
        return holder(commit + "0" * 33, version, f"staging-{commit}-1", [own, *others], "4", ordered)[:2]
    c1, c3 = row("4.0.101", "staging-c100000-7"), row("4.0.103", "staging-c300000-9")
    mine = ("4.0.102", "staging-c200000-1")
    check("holder: alone, the run's own set holds the floating tags", held("4.0.102", "c200000"), mine)
    check("holder: an older commit does not take them", held("4.0.102", "c200000", c1), mine)
    check("holder: a newer commit does, and is named by its staging tag", held("4.0.102", "c200000", c1, c3), ("4.0.103", "staging-c300000-9"))
    check("holder: a newer commit takes them although its number is LOWER",
          held("4.0.102", "c200000", row("4.0.100", "staging-c300000-9")), ("4.0.100", "staging-c300000-9"))
    check("holder: an older commit does not take them although its number is HIGHER",
          held("4.0.102", "c200000", row("4.0.104", "staging-c100000-7")), mine)
    check("holder: a rebuild of the same commit takes them by its number",
          held("4.0.102", "c200000", row("4.0.103", "staging-c200000-9", "c200000")), ("4.0.103", "staging-c200000-9"))
    check("holder: without an order between the commits the number decides",
          (held("4.0.102", "c200000", row("4.0.103", "staging-d000000-9"))[0], held("4.0.102", "c200000", row("4.0.101", "staging-d000000-9"))[0]),
          ("4.0.103", "4.0.102"))
    check("holder: another line's set never takes them", held("4.0.102", "c200000", row("3.1.103", "staging-c300000-9")), mine)
    check("holder: a newer set without exactly one staging tag is named without one",
          held("4.0.102", "c200000", row("4.0.103", "c300000")), ("4.0.103", ""))
    for name, act in (("an unreadable compare", lambda: holder("c2" + "0" * 38, "4.0.102", "s", [c3], "4", lambda base, head: {})),
                      ("an empty listing", lambda: holder("c2" + "0" * 38, "4.0.102", "s", [], "4", ordered))):
        try:
            act()
            check(f"holder: {name} is no answer", "answered", "raised")
        except ValueError:
            check(f"holder: {name} is no answer", "raised", "raised")
    if failed:
        print(f"\n✗ {failed} self-test case(s) failed", file=sys.stderr)
        return 1
    print("\n✓ all self-test cases passed")
    return 0


def tagged(repository: str, newest: int | None = None) -> list[dict]:
    """Every TAGGED manifest with its tags. No window is safe: all lines share the repository, so a quiet
    line's sets drop out of one (#10112), and a late run with a lower number can stand in it while the
    highest number does not (#10119). Without `--top` the CLI follows every page. The tags are read, not
    the manifests: those are mostly untagged children, and one full listing of them took 175 s.
    `newest` reads only that many of the last written tags, for `--holder` alone."""
    cmd = ["acr", "repository", "show-tags", "-n", "meshweaver", "--repository", repository,
           "--detail", "-o", "json", "--only-show-errors"]
    if newest:
        cmd += ["--orderby", "time_desc", "--top", str(newest)]
    rows: dict[str, dict] = {}
    code, listing = az_read.read(cmd)       # bounded, and asked again there
    if code:
        raise OSError(f"the tags of {repository} could not be listed (az exit {code})")
    for tag in json.loads(listing):
        rows.setdefault(tag["digest"], {"digest": tag["digest"], "tags": []})["tags"].append(tag["name"])
    return list(rows.values())


def retried(read: Callable[[], object], attempts: int = 3, wait: float = 10) -> object:
    for left in range(attempts - 1, -1, -1):
        try:
            return read()
        except (OSError, ValueError, subprocess.SubprocessError) as error:
            if not left:
                raise
            print(f"retrying after: {error}", file=sys.stderr)
            time.sleep(wait)
    raise AssertionError("unreachable")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--target")
    ap.add_argument("--newest", default="")
    ap.add_argument("--compare")
    ap.add_argument("--newest-set", action="store_true")
    ap.add_argument("--admit", action="store_true")
    ap.add_argument("--holder", action="store_true")
    ap.add_argument("--version")
    ap.add_argument("--staging")
    ap.add_argument("--repository")
    ap.add_argument("--major")
    ap.add_argument("--listing-out", help="also write the complete listing here (JSON: digest, tags), for a later step of the job")
    ap.add_argument("--run-number", type=int)
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if args.newest_set or args.admit or args.holder:
        if not args.repository or not args.major:
            ap.error("--repository and --major are required")
        if args.admit and not (args.target and args.run_number):
            ap.error("--admit needs --target and --run-number")
        if args.holder and not (args.target and args.version and args.staging):
            ap.error("--holder needs --target, --version and --staging")
        try:
            if args.holder:
                repo = os.environ["GITHUB_REPOSITORY"]
                version, staging, lines = holder(args.target, args.version, args.staging, tagged(args.repository, HOLDER_WINDOW),
                                                 args.major, lambda base, head: retried(
                                                     lambda: ghrest.gh_json(f"repos/{repo}/compare/{base}...{head}")))
                print("\n".join([*lines, f"holder_version={version}", f"holder_staging={staging}"]))
                return 0
            listing = tagged(args.repository)
            if args.listing_out:
                part = f"{args.listing_out}.part"
                with open(part, "w", encoding="utf-8") as handle:
                    json.dump(listing, handle)
                os.replace(part, args.listing_out)       # the whole listing, or no file
            sets = sets_of_line(listing, args.major)
            if args.newest_set:
                print(f"newest set of line {args.major}.x in {args.repository}: {sets[0][1] if sets else '<none>'}")
                print(f"newest_short={commit_of(sets[0]) if sets else ''}")
                return 0
            repo = os.environ["GITHUB_REPOSITORY"]
            allowed, lines = admit(args.target, args.run_number, sets, lambda base, head: retried(
                lambda: ghrest.gh_json(f"repos/{repo}/compare/{base}...{head}")))
        except Exception as error:  # noqa: BLE001 - whatever failed, there is no answer to give
            print(f"::error::could not establish which sets of line {args.major}.x are published in {args.repository} ({error})")
            return 1
        print("\n".join(lines))
        return 0 if allowed else 1
    compare = _load(args.compare)
    superseded, reason = classify(args.target or "", args.newest, compare)
    print(reason)
    print(f"relation={(compare or {}).get('status') or 'unknown'}")
    print(f"superseded={'true' if superseded else 'false'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
