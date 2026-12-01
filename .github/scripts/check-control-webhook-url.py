#!/usr/bin/env python3
"""Refuse a control handoff addressed to a different portal than the declaration.

The declaration's `url` is a BASE that may carry a path: the control instance has no public route of
its own, so the public repositories reach it through the incoming gate's proxy target
(`https://hooks.meshweaver.cloud/control`, MeshWeaver.Deploy deploy/incoming-gate/README.md → Proxy
targets). The base must be https with a host, no userinfo, no explicit port, no query or fragment and
a normalised path; the inbox is the base + /api/hooks/Hosting/PlatformBuilds, and the webhook URL must
equal it exactly — that equality is the pin on host AND path prefix.
"""

import json
import re
import sys
import urllib.parse
from pathlib import Path


HOOK_PATH = "/api/hooks/Hosting/PlatformBuilds"
# One path segment per `/<segment>`: RFC 3986 unreserved characters only, never `.`/`..`, never empty.
BASE_PATH = re.compile(r"^(/(?!\.\.?(/|$))[A-Za-z0-9._~-]+)*$")


def validate_base(base: str) -> str:
    """`base` without a trailing slash, or ValueError naming why it is not a safe control base."""
    base = base.rstrip("/")
    try:
        u = urllib.parse.urlsplit(base)
        port = u.port
    except ValueError as error:
        raise ValueError(f"control declaration does not parse: {base!r} ({error})") from None
    if u.scheme != "https" or not u.hostname:
        raise ValueError(f"control declaration is not an HTTPS URL: {base}")
    if u.username or u.password or "@" in u.netloc:
        raise ValueError(f"control declaration carries userinfo: {base}")
    if port is not None:
        raise ValueError(f"control declaration names a port: {base}")
    if u.query or u.fragment or "?" in base or "#" in base:
        raise ValueError(f"control declaration carries a query or fragment: {base}")
    if u.hostname != u.netloc.lower() or u.netloc != u.netloc.lower():
        raise ValueError(f"control declaration's host is not a lower-case DNS name: {base}")
    if not BASE_PATH.match(u.path):
        raise ValueError(f"control declaration's path is not a normalised base path: {u.path!r}")
    return base


def expected_url(declaration: Path) -> str:
    return validate_base(json.loads(declaration.read_text())["url"]) + HOOK_PATH


def main() -> int:
    if len(sys.argv) != 3:
        print("usage: check-control-webhook-url.py DECLARATION WEBHOOK_URL", file=sys.stderr)
        return 2
    try:
        expected = expected_url(Path(sys.argv[1]))
    except (OSError, KeyError, TypeError, AttributeError, ValueError, json.JSONDecodeError) as error:
        print(f"::error::cannot read the control instance declaration: {error}")
        return 1
    actual = sys.argv[2]
    if actual != expected:
        print(
            "::error::vars.CONTROL_WEBHOOK_URL targets a different inbox than "
            f".github/control-instance.json: expected {expected}, got {actual}"
        )
        return 1
    print(f"Control webhook matches the declared control instance: {expected}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
