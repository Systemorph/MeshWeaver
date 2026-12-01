#!/usr/bin/env python3
"""The job's GitHub Actions OIDC token for the incoming gate (MeshWeaver.Deploy deploy/incoming-gate → *Proxy
targets*, `requireGitHubOidc`).

Every machine call to `https://hooks.meshweaver.cloud/<target>/…` is checked AT THE GATE: the caller's GitHub
Actions token must verify (GitHub's keys, the target's audience, a Systemorph repository), or — once the target
enforces — the gate answers 401 and nothing reaches the receiver. The token travels in the gate's OWN header,
`X-Gate-Authorization: Bearer <JWT>`, which the gate reads and never forwards: the receiver keeps seeing exactly
the `Authorization` and signature headers the caller meant for it.

    gate-oidc.py header-file <url> <file>    write `X-Gate-Authorization: Bearer <JWT>` to <file> (mode 0600) when
                                             <url> is behind the gate and the job can mint a token; otherwise an
                                             EMPTY file and a ::notice:: naming why. Always exits 0: the gate, not
                                             this script, decides whether a call without one is admitted.
    gate-oidc.py --self-test

    curl … ${hdr:+-H "@$hdr"}     # never the token in an argv (/proc/<pid>/cmdline is readable on the runner)

The job needs `permissions: id-token: write` (a reusable workflow only narrows its caller's grant).
Python callers fetched as single files carry their own copy of `gate_headers` (build-executor.py).
"""

from __future__ import annotations

import json
import os
import sys
import urllib.parse
import urllib.request

GATE_HEADER = "X-Gate-Authorization"
# The gate's proxy bases and the audience each target verifies — the receiver's IDENTIFIER, not its address
# (the same table as build-follow.py PROXY_AUDIENCES).
GATE_AUDIENCES = {
    "https://hooks.meshweaver.cloud/control": "https://control.systemorph.com",
    "https://hooks.meshweaver.cloud/memex": "https://memex.systemorph.com",
}


def audience_for(url: str) -> str | None:
    url = (url or "").strip()
    for base, audience in GATE_AUDIENCES.items():
        if url == base or url.startswith(base + "/"):
            return audience
    return None


def mint(audience: str, env: dict, opener=urllib.request.urlopen) -> tuple[str | None, str]:
    """(token, "") or (None, why). Never raises."""
    url, bearer = env.get("ACTIONS_ID_TOKEN_REQUEST_URL", ""), env.get("ACTIONS_ID_TOKEN_REQUEST_TOKEN", "")
    if not url or not bearer:
        return None, "the job cannot mint a GitHub OIDC token (grant it `permissions: id-token: write`)"
    sep = "&" if "?" in url else "?"
    req = urllib.request.Request(f"{url}{sep}audience={urllib.parse.quote(audience, safe='')}",
                                 headers={"Authorization": f"bearer {bearer}", "Accept": "application/json"})
    try:
        with opener(req, timeout=30) as r:
            value = json.loads(r.read().decode()).get("value")
    except Exception as e:  # noqa: BLE001 — best effort: the gate decides
        return None, f"GitHub refused the OIDC token request ({type(e).__name__})"
    if not isinstance(value, str) or value.count(".") != 2:
        return None, "GitHub answered no OIDC token"
    return value, ""


def gate_headers(url: str, env: dict | None = None, opener=urllib.request.urlopen) -> tuple[dict, str]:
    """({GATE_HEADER: "Bearer <JWT>"}, "") when `url` is behind the gate and a token was minted; ({}, why) when it is
    behind the gate and none could be; ({}, "") when it is not behind the gate."""
    audience = audience_for(url)
    if audience is None:
        return {}, ""
    token, why = mint(audience, dict(os.environ) if env is None else env, opener)
    return ({GATE_HEADER: f"Bearer {token}"}, "") if token else ({}, why)


def header_file(url: str, path: str, env: dict | None = None, opener=urllib.request.urlopen) -> str:
    """Writes the header line (or nothing) to `path`, 0600. Returns why none was written ("" when one was, or when
    the url is not behind the gate)."""
    h, why = gate_headers(url, env, opener)
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as f:
        for k, v in h.items():
            f.write(f"{k}: {v}\n")
    return why


def self_test() -> int:
    import io
    import tempfile
    fails = []

    def check(ok, what):
        print(("PASS " if ok else "FAIL ") + what)
        if not ok:
            fails.append(what)

    check(audience_for("https://hooks.meshweaver.cloud/control/api/version") == "https://control.systemorph.com", "control audience")
    check(audience_for("https://hooks.meshweaver.cloud/memex/api/plugins/combo") == "https://memex.systemorph.com", "memex audience")
    check(audience_for("https://hooks.meshweaver.cloud/controlx/api") is None, "a sibling prefix is not the gate")
    check(audience_for("https://control.systemorph.com/api/version") is None, "a direct URL is not the gate")
    seen = []

    class R(io.BytesIO):
        def __enter__(self):
            return self

        def __exit__(self, *a):
            return False

    def opener(req, timeout):
        seen.append(req.full_url)
        return R(json.dumps({"value": "h.p.s"}).encode())

    env = {"ACTIONS_ID_TOKEN_REQUEST_URL": "https://token.example/t?x=1", "ACTIONS_ID_TOKEN_REQUEST_TOKEN": "req"}
    h, why = gate_headers("https://hooks.meshweaver.cloud/control/api/hooks/Hosting/PlatformBuilds", env, opener)
    check(h == {GATE_HEADER: "Bearer h.p.s"} and why == "", "a token is minted for the gate")
    check(seen and seen[-1].endswith("audience=https%3A%2F%2Fcontrol.systemorph.com"), "with the target's audience")
    h, why = gate_headers("https://hooks.meshweaver.cloud/control/api/version", {}, opener)
    check(h == {} and "id-token: write" in why, "no permission: no header, and the reason")
    h, why = gate_headers("https://example.com/x", env, opener)
    check(h == {} and why == "" and len(seen) == 1, "not the gate: nothing minted")

    def refusing(req, timeout):
        raise OSError("403")
    h, why = gate_headers("https://hooks.meshweaver.cloud/control/health", env, refusing)
    check(h == {} and "refused" in why, "a refused mint is no header, never a crash")
    d = tempfile.mkdtemp()
    p = os.path.join(d, "h")
    header_file("https://hooks.meshweaver.cloud/control/health", p, env, opener)
    check(open(p).read() == f"{GATE_HEADER}: Bearer h.p.s\n" and (os.stat(p).st_mode & 0o777) == 0o600, "the header file, 0600")
    header_file("https://hooks.meshweaver.cloud/control/health", p, {}, opener)
    check(open(p).read() == "", "no token: an EMPTY file (curl sends nothing)")
    print(f"{len(fails)} failure(s)")
    return 1 if fails else 0


def main(argv: list[str]) -> int:
    if argv[1:] == ["--self-test"]:
        return self_test()
    if len(argv) == 4 and argv[1] == "header-file":
        why = header_file(argv[2], argv[3])
        if why:
            print(f"::notice::no gate token for {urllib.parse.urlsplit(argv[2]).path}: {why} — the gate refuses such a call once it enforces")
        return 0
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
