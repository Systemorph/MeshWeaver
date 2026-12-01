#!/usr/bin/env python3
"""upstream-order.py <ours> <theirs> — orders two upstream keys of ONE commit.

An upstream key (publish-bake-bundles.sh, THE UPSTREAM MARKER) lists the sealed upstream publications a
bake composed, `<source>=<commit>@<generation>`, separated by newlines (upstream-publications.txt) or by
';' (the registry config's `upstreams`). A generation leaf ends `-<run id>-<attempt>`; run ids grow.

Prints `behind` when every source is at the same or an OLDER generation in <ours> and one is older,
`ahead` for the mirror, `different` otherwise (mixed, a source in one key only, or a generation without
a run number — a flat publication). Only `behind` lets a caller skip; anything else republishes.
The ONE implementation both publishers call, so the shares and the registry cannot order differently.
"""
import re
import sys


def parse(text: str):
    out = {}
    for item in re.split(r"[;\n]", text):
        item = item.strip()
        if not item or "=" not in item:
            continue
        src, rest = item.split("=", 1)
        gen = rest.split("@", 1)[1] if "@" in rest else ""
        m = re.search(r"-(\d+)-(\d+)$", gen)
        out[src] = (int(m.group(1)), int(m.group(2))) if m else None
    return out


def order(ours_text: str, theirs_text: str) -> str:
    ours, theirs = parse(ours_text), parse(theirs_text)
    if not ours or set(ours) != set(theirs) or any(v is None for v in [*ours.values(), *theirs.values()]):
        return "different"
    older = any(ours[k] < theirs[k] for k in ours)
    newer = any(ours[k] > theirs[k] for k in ours)
    return "behind" if older and not newer else "ahead" if newer and not older else "different"


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: upstream-order.py <ours> <theirs>")
    print(order(sys.argv[1], sys.argv[2]))
