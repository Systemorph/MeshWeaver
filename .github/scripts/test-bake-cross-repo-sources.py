#!/usr/bin/env python3
"""EXECUTE the publish-bake lane's cross-repository shared-source staging against a stub registry.

WHY
---
A NodeType may declare `shared=@X/Source` where X ships from ANOTHER repository (Globex.Memex's
Widgets → MeshWeaver.Plugins' `BusinessRules/RuleBook/Source`, MeshWeaver.Reinsurance's
`Underwriting/Intake/Source`). `node-repo-publish-bake.yml` compiles ONLY its mount, so before the
compile it stages every such subtree a staged module does not already carry, from the upstreams'
SEALED publications (upstream-sources.py, MeshWeaver#8660), and after the compile it takes the
copies out of the mount and any bundle emitted for them out of the bake.

That shell runs only inside a satellite's publish-bake on main, so without this harness its first
execution would be in THEIR CI, after the merge.

HOW IT STAYS HONEST
-------------------
* The two blocks are EXTRACTED from the workflow between their `[lane-block …]` markers, never
  copied here; a missing marker is RED.
* upstream-sources.py is the REAL script beside this one, at the path the lane runs it from.
* The registry is a local HTTP stub serving the real `prebuilt/<identity>/<source>` shapes; the
  verdict is read off the files on disk at compile time and after the remove block.
* A falsification arm removes the lane's `cp` and must turn the positive case RED.
"""

from __future__ import annotations

import http.server
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
WORKFLOW = HERE.parent / "workflows" / "node-repo-publish-bake.yml"
IDENTITY = "c004e001"


def extract(name: str, text: str) -> str:
    m = re.search(rf"^( *)# \[lane-block {re.escape(name)} begin\]\n(.*?)^ *# \[lane-block {re.escape(name)} end\]",
                  text, re.S | re.M)
    if not m:
        raise SystemExit(f"✗ marker [lane-block {name} begin/end] not found in {WORKFLOW} — the harness cannot extract the lane's block")
    indent = len(m.group(1))
    return "\n".join(line[indent:] if line.strip() else "" for line in m.group(2).splitlines()) + "\n"


def bundle(plugin: str, files: dict) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr("meshweaver/manifest.json", json.dumps({"plugin": plugin, "assemblies": []}))
        for rel, body in files.items():
            z.writestr("meshweaver/content/" + rel, body)
    return buf.getvalue()


# source → {bundle file name: bytes}
PUBLICATIONS = {
    "plugins": {"BusinessRules.zip": bundle("BusinessRules", {
        "index.json": "{}", "RuleBook/Source/RuleBook.cs": "class RuleBook{}",
        "Scope/Source/Scope.cs": "class Scope{}", "Other/Thing.cs": "class Other{}"})},
    "reinsurance": {"Underwriting.zip": bundle("Underwriting", {
        "index.json": "{}", "Intake/Source/Intake.cs": "class Intake{}"})},
}
ASKED: list = []


class Registry(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_GET(self):
        ASKED.append(self.path)
        prefix = f"/api/plugins/bundles/prebuilt/{IDENTITY}/"
        if self.headers.get("Authorization") != "Bearer k" or not self.path.startswith(prefix):
            self.send_response(404); self.end_headers(); return
        parts = self.path[len(prefix):].split("/")
        pub = PUBLICATIONS.get(parts[0])
        if pub is None:
            self.send_response(404); self.end_headers(); return
        if len(parts) == 1:
            body = json.dumps({"bundles": sorted(pub), "generation": "g1"}).encode()
        elif parts[1] in pub:
            body = pub[parts[1]]
        else:
            self.send_response(404); self.end_headers(); return
        self.send_response(200); self.send_header("Content-Length", str(len(body))); self.end_headers()
        self.wfile.write(body)


def nodetype(sources: list) -> str:
    return json.dumps({"nodeType": "NodeType", "content": {"$type": "NodeTypeDefinition", "sources": sources}})


def main() -> int:
    text = WORKFLOW.read_text(encoding="utf-8")
    stage_block = extract("cross-repo-sources-stage", text)
    remove_block = extract("cross-repo-sources-remove", text)

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Registry)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    url = f"http://127.0.0.1:{server.server_address[1]}"
    failures: list = []

    def check(label: str, ok: bool, detail: str = ""):
        print(f"  {'ok  ' if ok else 'FAIL'} {label}")
        if not ok:
            failures.append(f"{label}\n{detail}")

    def run(base: Path, specs: list, *, upstreams="plugins reinsurance", registry=True, own=(), stage=stage_block):
        """Lay out a mount whose Widgets NodeType names `specs`, run stage → probe → remove, return (rc, log)."""
        if base.exists():
            shutil.rmtree(base)
        gate = base / "work" / "mw-platform-gate" / ".github" / "scripts"
        gate.mkdir(parents=True)
        shutil.copy(HERE / "upstream-sources.py", gate / "upstream-sources.py")
        mount = base / "mount"
        (mount / "Widgets" / "Underwriting").mkdir(parents=True)
        (mount / "Widgets" / "index.json").write_text("{}")
        (mount / "Widgets" / "Underwriting" / "RuleBook.json").write_text(nodetype(specs))
        for pkg in own:   # a package the requires closure staged: a top-level folder of the mount
            (mount / pkg / "RuleBook" / "Source").mkdir(parents=True)
            (mount / pkg / "index.json").write_text("{}")
        bake = base / "bake"; bake.mkdir()
        (bake / "Widgets.zip").write_bytes(b"own")
        (bake / "BusinessRules.zip").write_bytes(b"emitted for the staged copy")
        probe = base / "probe"; probe.mkdir()
        script = ("set -euo pipefail\n" + stage
                  + 'printf "%s" "$UPSTREAM_STAGED" > "$PROBE/staged"\ncp -R "$REPO_MOUNT" "$PROBE/at-compile"\n'
                  + remove_block)
        env = dict(os.environ, REPO_MOUNT=str(mount), BAKE=str(bake), PROBE=str(probe),
                   RUNNER_TEMP=str(base / "tmp"), TARGET_IDENTITY=IDENTITY,
                   SEAL_UPSTREAMS=upstreams, REGISTRY_URL=url if registry else "", REGISTRY_KEY="k")
        (base / "tmp").mkdir()
        p = subprocess.run(["bash", "-c", script], cwd=base / "work", env=env, capture_output=True, text=True, errors="replace")
        return p.returncode, p.stdout + p.stderr, mount, bake, probe

    with tempfile.TemporaryDirectory() as tmp:
        t = Path(tmp)

        # 1. Two upstreams, a source from each: staged for the compile, gone from mount and bake after.
        ASKED.clear()
        rc, log, mount, bake, probe = run(t / "c1", ["shared=@BusinessRules/RuleBook/Source",
                                                     "shared=@Underwriting/Intake/Source", "shared=@Widgets/Rating/Source"])
        at = probe / "at-compile"
        check("sources named from TWO upstream publications are in the mount at compile time",
              rc == 0 and (at / "BusinessRules" / "RuleBook" / "Source" / "RuleBook.cs").is_file()
              and (at / "Underwriting" / "Intake" / "Source" / "Intake.cs").is_file()
              and not (at / "BusinessRules" / "Other").exists()
              and sorted((probe / "staged").read_text().split()) == ["BusinessRules", "Underwriting"], f"rc={rc}\n{log}")
        check("after the compile the copies leave the mount and their bundle leaves the bake; the own bundle stays",
              rc == 0 and not (mount / "BusinessRules").exists() and not (mount / "Underwriting").exists()
              and not (bake / "BusinessRules.zip").exists() and (bake / "Widgets.zip").is_file(), f"rc={rc}\n{log}")
        check(f"each publication was read through its sealed index (asked {ASKED})",
              f"/api/plugins/bundles/prebuilt/{IDENTITY}/plugins" in ASKED
              and f"/api/plugins/bundles/prebuilt/{IDENTITY}/reinsurance/Underwriting.zip" in ASKED, log)

        # 2. The package is already a top-level folder (the requires closure staged it): nothing is
        #    read, nothing is removed — the existing callers' shape (Reinsurance stages Process).
        ASKED.clear()
        rc, log, mount, bake, probe = run(t / "c2", ["shared=@BusinessRules/RuleBook/Source"], own=("BusinessRules",),
                                          registry=False)
        check("a package the stage already mounted needs nothing: no registry read, the staged folder and bundle untouched",
              rc == 0 and not ASKED and (mount / "BusinessRules" / "index.json").is_file()
              and (bake / "BusinessRules.zip").is_file() and (probe / "staged").read_text() == ""
              and "nothing to stage from a publication" in log, f"rc={rc} asked={ASKED}\n{log}")

        # 3. No foreign spec, no registry configured: unchanged, nothing asked.
        ASKED.clear()
        rc, log, *_ = run(t / "c3", ["shared=@Widgets/Rating/Source"], upstreams="", registry=False)
        check("a tree naming no other repository's source runs exactly as before", rc == 0 and not ASKED, f"rc={rc}\n{log}")

        # 4. RED, naming the spec: a package no publication carries, and a subtree its bundle lacks.
        rc, log, *_ = run(t / "c4", ["shared=@Crm/Source", "shared=@BusinessRules/Missing/Source"])
        check("a spec no upstream publication resolves is RED, naming it",
              rc != 0 and "shared=@Crm/Source" in log and "shared=@BusinessRules/Missing/Source" in log
              and "refusing to bake" in log, f"rc={rc}\n{log}")

        # 5. RED, naming the spec: a foreign spec and no upstream-sources / registry to read it from.
        rc, log, *_ = run(t / "c5", ["shared=@BusinessRules/RuleBook/Source"], upstreams="", registry=False)
        check("a foreign spec with no upstream to read it from is RED, naming it",
              rc != 0 and "shared=@BusinessRules/RuleBook/Source" in log and "Unresolved cross-repository source" in log,
              f"rc={rc}\n{log}")

        # 6. Falsification: the lane without its `cp` must fail case 1's positive assertion.
        broken = stage_block.replace('cp -R "$d" "$REPO_MOUNT/$pkg"', ":")
        if broken == stage_block:
            check("falsification arm: the lane's cp line was found to remove", False, stage_block)
        else:
            rc, log, mount, bake, probe = run(t / "c6", ["shared=@BusinessRules/RuleBook/Source"], stage=broken)
            check("falsification arm: without the cp the source is NOT in the mount at compile time (the harness can fail)",
                  not (probe / "at-compile" / "BusinessRules" / "RuleBook" / "Source" / "RuleBook.cs").exists(), log)

    server.shutdown()
    if failures:
        print("✗ test-bake-cross-repo-sources FAILED:\n" + "\n\n".join(failures))
        return 1
    print("✓ publish-bake cross-repository sources: named subtrees from several upstream publications are staged for "
          "the compile only and removed (mount + bake) after it; an already-staged package reads nothing; an "
          "unresolvable spec and a spec with no upstream are RED naming it; the falsification arm fails")
    return 0


if __name__ == "__main__":
    sys.exit(main())
