#!/usr/bin/env bash
# mw-core-file.sh <ref> <path> — print Systemorph/MeshWeaver's <path> at <ref> on stdout.
#
# 🚨 WHY THIS EXISTS: the reusable node-repo lanes used to pull every platform script they run with
# one REST call each (`gh api repos/Systemorph/MeshWeaver/contents/<path>?ref=<ref>`). Those calls are
# made with the CALLER's `github.token`, whose budget is per repository and small (1,000 requests an
# hour on the org's plan), and they were the largest single consumer of it: 20–46 counted per CI run in
# MeshWeaver.Plugins, 30-odd of them from the validate lane alone, ~1,000–2,000 an hour on a busy
# afternoon. When the budget ran out (2026-10-07 11:18–11:25Z, 2026-10-05 ~23:00Z) every job of every
# pull request went red on "API rate limit exceeded for installation" while fetching a file.
# Core is a PUBLIC repository, so the same bytes are readable over anonymous git, which spends no
# REST budget at all. Doc/Architecture/CiRestBudget carries the measurement.
#
# One shallow, blob-less fetch per (job, ref); every later read of that ref in the same job is
# local, and the blobs a read needs are fetched on demand. All reads of one ref within a job
# therefore see ONE commit — a moving `main` can no longer hand two steps of the same job two
# different trees, which per-file REST reads could.
#
# Refs: a branch, a tag, or a FULL commit sha. An abbreviated sha (7–39 hex) is refused by SHAPE
# before any fetch — never resolved to a guess, and never to a same-named branch or tag.
#
# Exit status: 0 with the bytes on stdout; non-zero with a line on stderr naming the ref or path
# that could not be read, and the two causes are DIFFERENT codes (#6633):
#   1 — the ref could not be FETCHED: infrastructure (network, GitHub refusing or throttling the
#       read) or a ref that does not exist. Never evidence about the caller's code or its pin.
#   2 — refused by shape before any fetch (an abbreviated sha).
#   3 — the ref was fetched and the PATH is absent at it: the one case a caller may read as "a pin
#       older than the file".
# A caller keeps its own `|| { echo "::error::…"; exit 1; }`, and its message must not guess a cause
# the reader's line already names — a refused read once surfaced as "a pin older than core #3761"
# and sent PR owners after a code fault that did not exist.
#
# `--budget` prints one line with the token's REST budget (GET /rate_limit, which GitHub does not
# count against the budget) so a saturated window is visible in every job's log before it bites.
set -euo pipefail

if [ "${1:-}" = "--budget" ]; then
  token=${GH_TOKEN:-${GITHUB_TOKEN:-}}
  [ -n "$token" ] || { echo "REST budget: no token in this step — not read"; exit 0; }
  body=$(curl -fsS --max-time 10 -H "Authorization: Bearer $token" -H "Accept: application/vnd.github+json" \
           "${GITHUB_API_URL:-https://api.github.com}/rate_limit" 2>/dev/null) \
    || { echo "REST budget: /rate_limit did not answer — not read"; exit 0; }
  # Never fatal: a body that is not the expected JSON is "not read", like an unanswered request.
  python3 - "$body" <<'PY' || echo "REST budget: /rate_limit answered something unreadable — not read"
import datetime, json, sys
try:
    core = ((json.loads(sys.argv[1]) or {}).get("resources") or {}).get("core") or {}
    used, limit, reset = core.get("used"), core.get("limit"), core.get("reset")
except (ValueError, AttributeError, TypeError):
    print("REST budget: /rate_limit answered something unreadable — not read")
    sys.exit(0)
at = (datetime.datetime.fromtimestamp(reset, datetime.timezone.utc).strftime("%H:%M:%SZ")
      if isinstance(reset, int) else "?")
line = f"REST budget of this job's token: {used} of {limit} used, resets {at}"
if isinstance(used, int) and isinstance(limit, int) and limit and used >= 0.8 * limit:
    print(f"::warning title=REST budget nearly spent::{line}")
else:
    print(line)
PY
  exit 0
fi

ref=${1:?mw-core-file: no ref given (usage: mw-core-file.sh <ref> <path>)}
path=${2:?mw-core-file: no path given (usage: mw-core-file.sh <ref> <path>)}
# An abbreviated sha is refused BY SHAPE, before any fetch: git would resolve a 7–39-hex ref as a
# same-named branch or tag if one existed, and read an unrelated tree. A hash-like NAMED ref must be
# spelled refs/heads/… or refs/tags/….
if printf '%s' "$ref" | grep -Eq '^[0-9a-fA-F]{7,39}$'; then
  echo "mw-core-file: '$ref' looks like an ABBREVIATED sha — pass the full 40-hex sha (or refs/heads/… / refs/tags/… for a hash-like name)" >&2
  exit 2
fi
# Keyed by a HASH of the exact ref — injective, unlike a character substitution (`feature/a` and
# `feature_a` must never share a fetched commit).
root="${RUNNER_TEMP:-${TMPDIR:-/tmp}}/mw-core/$(printf '%s' "$ref" | git hash-object --stdin)"
if [ ! -f "$root/.fetched" ]; then
  rm -rf "$root"
  git init -q "$root"
  git -C "$root" remote add origin "${MW_CORE_GIT_URL:-https://github.com/Systemorph/MeshWeaver.git}"
  # git's own stderr is kept (and re-printed) so the verdict below can tell a ref the server says it
  # does NOT HAVE — the caller's pin (#6633 review) — from a read that never got an answer.
  fetch_err="$root.fetch-err"
  if ! git -C "$root" -c advice.fetchShowForcedUpdates=false fetch -q --depth 1 --filter=blob:none --no-tags origin "$ref" 2> "$fetch_err"; then
    cat "$fetch_err" >&2
    if grep -Eq "couldn't find remote ref|not our ref|unadvertised object" "$fetch_err"; then
      echo "mw-core-file: REF NOT FOUND — Systemorph/MeshWeaver answered that it has no '$ref' (a mistyped or deleted branch or tag, or a full sha that is not in the repository). This IS the caller's pin: fix the ref it passes." >&2
    else
      echo "mw-core-file: INFRASTRUCTURE — ref '$ref' of Systemorph/MeshWeaver could not be fetched over git, and the server never said the ref is missing (git's own line above names why: a network failure, GitHub refusing or throttling the read). This is not a fault in the caller's code or its pin." >&2
    fi
    rm -f "$fetch_err"
    exit 1
  fi
  rm -f "$fetch_err"
  git -C "$root" update-ref refs/mw-core/at FETCH_HEAD
  : > "$root/.fetched"
fi
# The fetch is blob-less: the TREE is local, the file's bytes are fetched on first read. So the two
# questions are asked apart (#9262 family, measured 2026-12-19 on three review-answered reds): does the
# path exist at the fetched commit (a tree lookup, no network) — and could its bytes be read. A lazy
# blob fetch that timed out used to be reported as "does not exist … not infrastructure", a pin
# defect that was not there.
git -C "$root" rev-parse --verify -q "refs/mw-core/at:$path" >/dev/null \
  || { echo "mw-core-file: '$path' does not exist at '$ref' of Systemorph/MeshWeaver (the ref WAS fetched, so this is a pin older than the file, not infrastructure)" >&2; exit 3; }
git -C "$root" show "refs/mw-core/at:$path" \
  || { echo "mw-core-file: INFRASTRUCTURE — '$path' exists at '$ref' of Systemorph/MeshWeaver but its bytes could not be fetched (git's own line above names why: a network failure, GitHub refusing or throttling the read). This is not a fault in the caller's code or its pin." >&2; exit 1; }
