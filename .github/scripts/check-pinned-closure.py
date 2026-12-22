#!/usr/bin/env python3
"""check-pinned-closure.py — no package resolves BELOW its central pin in a built closure.

    python3 .github/scripts/check-pinned-closure.py [--props Directory.Packages.props] DEPS_JSON ...
    python3 .github/scripts/check-pinned-closure.py --self-test

WHY (MeshWeaver#9211). Core pins packages centrally with transitive pinning OFF, so a pin binds only
a package some project references DIRECTLY. A package that is pinned but reached only through another
package resolves at whatever that package asks for. Measured 2026-11-15: Microsoft.Extensions.AI
.Abstractions was pinned at 11.0.0 and the tester shipped 10.11.0, which turned the platform ladder red
for every module compiled against 11 — found days later, by a module, not by the change that caused it.

WHAT IT READS. The `<PackageVersion Include= Version=>` rows of the props file, and the `libraries` of
each `deps.json` given: the versions the BUILD resolved, not what a project file asks for. A package
that resolves ABOVE its pin is fine (NuGet takes the highest request; a module bound to the pin still
loads). A pinned package the closure does not carry says nothing and is not a finding.

THE FIX for a finding is one versionless `<PackageReference>` in the project that ships the assembly —
never a lower pin. There is no allow list.

It fails when it could not judge: no deps.json, an unreadable one, or a closure that carries none of
the pinned packages — each would otherwise read as a clean result.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path


def version_key(version: str) -> tuple:
    """SemVer order: numeric core (padded to four), then a prerelease sorts before its release."""
    core, _, pre = version.split("+", 1)[0].partition("-")
    if not re.fullmatch(r"\d+(\.\d+){0,3}", core):
        raise ValueError(f"'{version}' is not a plain version")
    numbers = tuple(int(p) for p in core.split("."))
    numbers += (0,) * (4 - len(numbers))
    ids = tuple((0, int(p), "") if p.isdigit() else (1, 0, p.lower()) for p in pre.split(".")) if pre else ()
    return numbers, not pre, ids


def read_pins(props: Path) -> dict[str, tuple[str, str]]:
    """lower-case id → (id, version) for every central pin of the file."""
    pins: dict[str, tuple[str, str]] = {}
    for row in ET.parse(props).getroot().iter():
        if row.tag.rsplit("}", 1)[-1] != "PackageVersion":
            continue
        name, version = row.get("Include") or row.get("Update"), row.get("Version")
        if name and version:
            pins[name.lower()] = (name, version)
    return pins


def check(props: Path, closures: list[Path]) -> tuple[list[str], int]:
    """(findings, the number of pinned packages compared over all closures)."""
    findings: list[str] = []
    compared = 0
    try:
        pins = read_pins(props)
    except (OSError, ET.ParseError) as error:
        return [f"{props} is not a readable props file ({error})"], 0
    if not pins:
        return [f"{props} declares no central pin — nothing could be compared"], 0
    if not closures:
        return ["no deps.json was given — nothing was compared"], 0
    for path in closures:
        try:
            libraries = json.loads(path.read_text(encoding="utf-8"))["libraries"]
        except (OSError, ValueError, KeyError) as error:
            findings.append(f"{path} is not a readable deps.json ({error})")
            continue
        seen = 0
        for key, library in libraries.items():
            name, _, resolved = key.rpartition("/")
            pin = pins.get(name.lower())
            if library.get("type") != "package" or pin is None:
                continue
            seen += 1
            try:
                below = version_key(resolved) < version_key(pin[1])
            except ValueError as error:
                findings.append(f"{path.name}: {name} could not be compared ({error})")
                continue
            if below:
                findings.append(
                    f"{path.name}: {pin[0]} resolves at {resolved}, below its central pin {pin[1]} — another "
                    "package decides the version. Add a versionless <PackageReference> to the src/ project "
                    "that brings it in")
        if seen == 0:
            findings.append(f"{path.name} carries none of the {len(pins)} pinned packages — this is not the platform's closure")
        compared += seen
    return findings, compared


def self_test() -> int:
    ok = True

    def expect(cond: bool, what: str) -> None:
        nonlocal ok
        print(("  ok   " if cond else "  FAIL ") + what)
        ok = ok and cond

    ordered = ["10.0.1", "11.0.0-preview.2", "11.0.0-preview.10", "11.0.0-rc.1", "11.0.0", "11.0.0.1", "11.0.1"]
    expect([v for v in sorted(reversed(ordered), key=version_key)] == ordered, "versions sort as SemVer, prereleases first")
    expect(version_key("11.0") == version_key("11.0.0"), "a short version equals its padded form")
    with tempfile.TemporaryDirectory() as tmp:
        props = Path(tmp) / "Directory.Packages.props"
        props.write_text('<Project><ItemGroup><PackageVersion Include="Acme.Core" Version="11.0.0" />'
                         '<PackageVersion Include="Acme.Unused" Version="2.0.0" /></ItemGroup></Project>')

        def closure(libraries: dict) -> Path:
            path = Path(tmp) / "app.deps.json"
            path.write_text(json.dumps({"libraries": libraries}))
            return path

        package, project = {"type": "package"}, {"type": "project"}
        expect(check(props, [closure({"Acme.Core/11.0.0": package})]) == ([], 1), "a package at its pin passes")
        expect(check(props, [closure({"Acme.Core/11.2.0": package})]) == ([], 1), "a package above its pin passes")
        findings, _ = check(props, [closure({"acme.core/10.0.1": package})])
        expect(len(findings) == 1 and "Acme.Core resolves at 10.0.1, below its central pin 11.0.0" in findings[0],
               "reds: a package below its pin, named with both versions (ids compare case-insensitively)")
        findings, _ = check(props, [closure({"Acme.Core/11.0.0-rc.1": package})])
        expect(len(findings) == 1, "reds: a prerelease of the pinned release")
        findings, _ = check(props, [closure({"Acme.Core/1.0.0": project})])
        expect(len(findings) == 1 and "none of the" in findings[0], "reds: a closure with no pinned package (a project of that name is not one)")
        expect(check(props, [])[0] != [], "reds: no closure at all")
        broken = Path(tmp) / "broken.deps.json"
        broken.write_text("{")
        expect("not a readable" in check(props, [broken])[0][0], "reds: an unreadable closure")
        expect("not a readable" in check(broken, [])[0][0], "reds: a props file that is not XML")
        expect("not a readable" in check(Path(tmp) / "absent.props", [])[0][0], "reds: a props file that is missing")
    print("self-test:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("closures", nargs="*", type=Path)
    ap.add_argument("--props", type=Path, default=Path("Directory.Packages.props"))
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    findings, compared = check(args.props, args.closures)
    for finding in findings:
        print(f"::error::{finding}")
    print(f"check-pinned-closure: {compared} pinned package(s) compared in {len(args.closures)} closure(s), {len(findings)} finding(s)")
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
