#!/usr/bin/env bash
# resolve-gate-platform.sh --volume-root <dir> [--tester-digest <sha256:…>] [--portal-digest <sha256:…>]
#                          [--set <3.0.0-ci.N>] [--wait-seconds <N>] [--follow-newer]
#
# Decides WHERE a gate shard takes the platform from, and — when that is the CI platform volume —
# proves the set on it is the one the caller pinned and is COMPLETE, before a single assembly is
# read. Prints `key=value` lines to stdout for the lane to consume (and to $GITHUB_OUTPUT when set).
#
# THE TWO MODES, and why the choice is a MEASUREMENT and not an input (MeshWeaver#4113):
#
#   volume     `<volume-root>` (the runner pod's read-only mount of the CI platform share,
#              /opt/platform — Systemorph/Memex deployments/aks/ci-runners/ci-platform.yaml) EXISTS.
#              The tester's /app and the portal's /app are already on the node; the shard runs the
#              tester as a PROCESS on the runner's .NET and needs no Docker daemon, no registry
#              credential and no pull.
#   container  `<volume-root>` does not exist, OR it has a complete tester set paired with a
#              different valid portal digest, OR the refresh has moved PAST the run's set. The shard
#              pulls BOTH run-pinned images by digest and runs the tester in a container. On a
#              mounted volume that needs a Docker-capable runner; the lane asserts the daemon.
#
# 🚨 A missing, half-written or corrupt set stays RED and names `ci-platform-refresh`; a silent
# fallback there would hide a dead refresh job. A COMPLETE set with a DIFFERENT valid portal digest
# is a distinct fact: the cache directory is keyed only by tester digest, while a portal-only build
# can advance the portal digest without moving the tester. The run's PAIR is absent from that cache,
# so the loud container path takes both resolved images by exact digest. The mounted pair is never
# passed as the run's pair, and a corrupt identity cannot take this path.
#
# THE LAYOUT it reads (owned by ci-platform-refresh.py; Azure Files forbids `:` in a name, so the
# directory is the digest with the first `:` turned into `-`):
#
#   <root>/current                       the newest set's TESTER digest, a FILE, read ONCE
#   <root>/sha256-<hex>/app/             the tester image's /app        (89 files' worth of CLI)
#   <root>/sha256-<hex>/platform-refs/   the PORTAL image's /app        (the reference surface)
#   <root>/sha256-<hex>/platform.json    set, core sha, both digests, installed-at
#   <root>/sha256-<hex>/.complete        the tester digest — the set is COMPLETE only with it
#   <root>/sha256-<hex>.tmp.<pod>/       an install IN FLIGHT, being extracted by that refresh pod
#
# 🚨 A SET CAN BE ABSENT FOR THREE REASONS, AND THEY HAVE OPPOSITE REMEDIES (#4281). Until
# 2026-09-14 this script named two of them — "older than the three kept, or never sealed" — and
# sent the reader to bump the caller's digest. Two refusals measured that morning were NEITHER:
#   • Education run 34809613064 (05:42Z) wanted sha256:cda259b4… and the volume listing printed
#     INSIDE that very refusal contained `sha256-cda259b4….tmp.ci-platform-refresh-29822740-7x7xb`
#     — the exact digest, being extracted as the shard looked. ARRIVING.
#   • Manufacturing PR#89 (~06:5xZ) wanted sha256:0860c392… while the volume held 4c327117,
#     cda259b4 and ce95ac38 — by then cda259b4 had finished, so the volume had advanced and the
#     wanted set had advanced past it. AHEAD.
# In both the caller's digest was RIGHT and merely early, so the remedy the message gave would have
# pinned a gate to an older platform to work around a wait. The three cases:
#
#   ARRIVING     `<SET_DIR>.tmp.<pod>` exists, or `<SET_DIR>` exists without `.complete`. A refresh
#                pod is extracting exactly this digest right now (~200 s on the share).
#   AHEAD        the caller's set has a HIGHER core-CD run number than the newest set installed.
#                The refresh is a CronJob on a 10-minute schedule while a satellite run is
#                triggered by the SEAL, so a run is ahead of the volume by design, for up to one
#                period plus one install.
#   GONE         the caller's set is older than the oldest kept, or was overtaken (a newer set
#                sealed before the refresh's next tick). Whether it ever comes BACK is not a
#                property of this state: since Systemorph/Memex#329 the refresh installs the newest
#                sealed set AND the set each subscribed repository's main last PASSED, so a GONE set
#                that is its repository's main-passed set is re-installed within a tick, and one
#                that is not never returns. The refusals below decide that per case; do not
#                re-introduce a blanket "will never be installed" here.
#
# The first two are WAITED OUT, on the actual condition — `<SET_DIR>/.complete` appearing — under a
# bounded deadline; the third is RED at once, because waiting for it could never end. The wait
# polls, because the share is SMB (no inotify, and `actimeo=30` caches a negative dentry for up to
# 30 s) — it is a wait on a condition, never a sleep for time to pass. `--set` is what makes AHEAD
# and GONE distinguishable; without it only ARRIVING can be seen, and the other two are RED at once.
#
# 🚨 OVERTAKEN BY A NEWER SEALED SET IS DRIFT, NOT A DEFECT (maintainer, 2026-09-09: "We must not pin
# anything. It must be tolerant."; Manufacturing#158). With `--follow-newer` — which the lane passes
# ONLY for a platform it RESOLVED itself, never for a caller's pin, a freeze or a ceiling — a set that
# is GONE or was OVERTAKEN (below the oldest kept, inside the window and absent, or passed while this
# shard waited) is not a red when the volume serves a NEWER COMPLETE set of the SAME MAJOR (the version
# rule: a build serves on the platform of its own major). The shard re-resolves to the newest such set,
# gates against it, emits `rebased=true` with `rebased_from`/`rebased_to`/`tester_digest`/`portal_digest`
# and SAYS so (::notice). Only when NO sealed set of that major is servable does it stay RED. The lane
# records the set each shard gated in the shard's gate log and the fold REFUSES shards that disagree,
# so a fan-out whose parts gated different platforms can never report green.
#
# 🚨 A SET THE REFRESH MOVED PAST, WHEN THE CALLER'S SET MUST NOT MOVE (MeshWeaver.Plugins, 2026-12-23).
# Without `--follow-newer` the shard has to gate EXACTLY the set it was handed — its run's bake was
# compiled against it. A repository that follows its line's build server hands over the set that server
# runs, and a newer set can seal before the refresh installs that one: no refresh brings it back, so
# every shard of every run was red (set 4.0.16609, volume newest #16628). GONE with BOTH digests pinned
# therefore selects the CONTAINER path, by exact digest, with a ::warning. Nothing is substituted, and a
# dead refresh is not hidden: the class needs a NEWER complete set on the volume, which only a refresh
# that ran can put there. ARRIVING, AHEAD and an unclassifiable absence stay what they were.
#
# WHAT IT DOES NOT DO: it never runs `docker`, never reaches a registry, and never writes to the
# volume. It is pure enough to be self-tested against synthetic directories, which is the only way
# the refusals above are known to be able to fire at all.
set -euo pipefail

REFRESH_JOB="ci-platform-refresh (Systemorph/Memex deployments/aks/ci-runners/ci-platform.yaml)"

die() { echo "::error::resolve-gate-platform: $1"; exit 1; }

emit() {  # <key> <value>
  printf '%s=%s\n' "$1" "$2"
  [ -n "${GITHUB_OUTPUT:-}" ] && printf '%s=%s\n' "$1" "$2" >> "$GITHUB_OUTPUT"
  return 0
}

# ── self-test ────────────────────────────────────────────────────────────────────────────────
#     .github/scripts/resolve-gate-platform.sh --self-test
# 🚨 THE "COULD THIS ASSERTION FAIL?" PROOF. Every refusal below is exercised against a synthetic
# volume, and each is asserted to (a) exit non-zero, (b) NAME the refresh job, and (c) emit no
# `mode=container`. The valid pair miss is tested separately. Deleting a guard from the body makes
# this self-test RED; that is the property that makes the guard worth having. Run on every platform
# PR (dotnet-test.yml preflight) beside compose-gate-host.sh's.
if [ "${1:-}" = "--self-test" ]; then
  set +e
  self="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
  tmp="$(mktemp -d)"
  trap 'rm -rf "$tmp"' EXIT
  fail() { echo "SELF-TEST FAILED: $1"; exit 1; }
  D1="sha256:1111111111111111111111111111111111111111111111111111111111111111"
  D2="sha256:2222222222222222222222222222222222222222222222222222222222222222"
  D3="sha256:3333333333333333333333333333333333333333333333333333333333333333"
  P1="sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  P2="sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"

  make_set() {  # <root> <tester-digest> <portal-digest> [set name]
    local root="$1" d="$2" p="$3" name="${4:-3.0.0-ci.1}" dir
    dir="$root/${2/:/-}"
    mkdir -p "$dir/app" "$dir/platform-refs"
    printf 'CLI'  > "$dir/app/mw-plugin-test.dll"
    printf '{}'   > "$dir/app/mw-plugin-test.runtimeconfig.json"
    printf 'X=1\n' > "$dir/platform-refs/meshweaver-surface.manifest"
    printf '{"tfm":"net11.0"}' > "$dir/platform-refs/Memex.Portal.Distributed.runtimeconfig.json"
    printf '{"set":"%s","sha":"deadbeef","image-digest":"%s","portal-image-digest":"%s"}\n' "$name" "$d" "$p" \
      > "$dir/platform.json"
    printf '%s\n' "$d" > "$dir/.complete"
    printf '%s\n' "$d" > "$root/current"
    printf '%s' "$dir"
  }

  # 1. No mount at all ⇒ container mode, exit 0. (The ubuntu-latest path stays byte-identical.)
  out="$("$self" --volume-root "$tmp/absent" --tester-digest "$D1" --portal-digest "$P1" 2>&1)" \
    || fail "a missing volume root must select container mode and exit 0 (got: $out)"
  grep -q '^mode=container$' <<<"$out" || fail "a missing volume root must emit mode=container (got: $out)"

  # 2. The happy path ⇒ volume mode, with every path resolved.
  good="$tmp/good"; dir="$(make_set "$good" "$D1" "$P1")"
  out="$("$self" --volume-root "$good" --tester-digest "$D1" --portal-digest "$P1" 2>&1)" \
    || fail "a complete matching set must be accepted (got: $out)"
  grep -q '^mode=volume$' <<<"$out"                   || fail "a complete set must emit mode=volume (got: $out)"
  grep -q "^tester_app=$dir/app$" <<<"$out"           || fail "tester_app must be <set>/app (got: $out)"
  grep -q "^portal_app=$dir/platform-refs$" <<<"$out" || fail "portal_app must be <set>/platform-refs (got: $out)"
  grep -q '^set=3.0.0-ci.1$' <<<"$out"                || fail "the set name must be reported (got: $out)"
  grep -qi 'docker' <<<"$out" && fail "volume mode must never mention docker (got: $out)"

  # 3. An empty pin (allow-unpinned) follows `current`, read ONCE.
  out="$("$self" --volume-root "$good" --tester-digest "" --portal-digest "" 2>&1)" \
    || fail "an empty pin must follow <root>/current (got: $out)"
  grep -q "^tester_app=$dir/app$" <<<"$out" || fail "an empty pin must resolve the set that 'current' names (got: $out)"

  # ── the refusals. Each must exit non-zero, name the refresh job, and never say mode=container. ──
  # 🚨 `--wait-seconds 0` on every one of them. The absence cases now WAIT (see the header), so a
  # refusal case that did not disable the wait would sit here for seven minutes and then pass the
  # assertion for the wrong reason — a self-test that measures patience rather than the refusal.
  # The wait itself gets its own cases (5a–5d), where it is the subject rather than an obstacle.
  refuses() {  # <label> <root> <tester-digest> <portal-digest> [extra args…]
    local label="$1" root="$2" d="$3" p="$4" o rc; shift 4
    o="$("$self" --volume-root "$root" --tester-digest "$d" --portal-digest "$p" --wait-seconds 0 "$@" 2>&1)"; rc=$?
    [ "$rc" -ne 0 ] || fail "$label must be refused, got exit 0: $o"
    grep -q 'ci-platform-refresh' <<<"$o" || fail "$label must name the refresh job (got: $o)"
    grep -q '^mode=container$' <<<"$o" && fail "$label must NOT fall back to a registry pull (got: $o)"
    return 0
  }

  # 3a. The pinned set is simply not installed (it is outside the refresh's kept window and
  #     is no subscribed repository's main-passed set — never a number here, see the
  #     refusals below).
  refuses "a set the volume does not carry" "$good" "$D2" "$P1"
  # 3b. A half-install: the directory exists, `.complete` does not.
  half="$tmp/half"; hdir="$(make_set "$half" "$D1" "$P1")"; rm "$hdir/.complete"
  refuses "a set without .complete" "$half" "$D1" "$P1"
  # 3c. `.complete` naming ANOTHER digest — a directory reused, or a truncated write.
  wrong="$tmp/wrongmarker"; wdir="$(make_set "$wrong" "$D1" "$P1")"; printf '%s\n' "$D2" > "$wdir/.complete"
  refuses "a .complete that names another digest" "$wrong" "$D1" "$P1"
  # 3d. No CLI in app/ — the directory is not a tester /app.
  nocli="$tmp/nocli"; ndir="$(make_set "$nocli" "$D1" "$P1")"; rm "$ndir/app/mw-plugin-test.dll"
  refuses "a set whose app/ has no mw-plugin-test.dll" "$nocli" "$D1" "$P1"
  # 3e. No surface manifest in platform-refs/ — a host that resolves the fallback identity.
  noman="$tmp/nomanifest"; mdir="$(make_set "$noman" "$D1" "$P1")"; rm "$mdir/platform-refs/meshweaver-surface.manifest"
  refuses "a set whose platform-refs/ has no meshweaver-surface.manifest" "$noman" "$D1" "$P1"
  # 3f. A valid cached pair for the same tester, but a different portal, is a cache MISS. The
  #     container path takes both caller digests; it never reads the cached portal as this one.
  out="$("$self" --volume-root "$good" --tester-digest "$D1" --portal-digest "$P2" 2>&1)" \
    || fail "a valid different portal digest must select the exact-pair container path (got: $out)"
  grep -q '^mode=container$' <<<"$out" || fail "a pair miss must select container mode (got: $out)"
  grep -q 'pair cache miss' <<<"$out" || fail "a pair miss must explain the cache key (got: $out)"
  grep -q '^tester_app=' <<<"$out" && fail "a pair miss must not export the cached tester path (got: $out)"
  # Corrupt provenance and partial sets remain refusals even when the caller wants another portal.
  badportal="$tmp/badportal"; make_set "$badportal" "$D1" "not-a-digest" > /dev/null
  refuses "a cached portal digest that is not valid" "$badportal" "$D1" "$P2"
  refuses "a half-installed set paired with another portal" "$half" "$D1" "$P2"
  # 3g. `current` is absent and no pin was given — nothing names a set.
  nocur="$tmp/nocurrent"; make_set "$nocur" "$D1" "$P1" > /dev/null; rm "$nocur/current"
  refuses "an empty pin with no <root>/current" "$nocur" "" ""
  # 3h. platform.json missing — the set cannot be named, so it cannot be reported.
  nojson="$tmp/nojson"; jdir="$(make_set "$nojson" "$D1" "$P1")"; rm "$jdir/platform.json"
  refuses "a set without platform.json" "$nojson" "$D1" "$P1"

  # 4. Usage refusals.
  "$self" > /dev/null 2>&1 && fail "a missing --volume-root must be refused"
  "$self" --volume-root "$good" --tester-digest "not-a-digest" > /dev/null 2>&1 \
    && fail "a malformed digest must be refused"
  "$self" --volume-root "$good" --tester-digest "$D1" --wait-seconds later > /dev/null 2>&1 \
    && fail "a non-numeric --wait-seconds must be refused"

  # ── 5. THE WAIT (#4281). The measured failure was a shard refusing a set that was ARRIVING. ────
  # 🚨 Each of these has a "could it fail?" partner: 5a would go red if the wait were removed, 5b
  # and 5c would go red if the wait were UNBOUNDED or blind, and 5d proves the classification is
  # what decides — not the clock.

  # 5a. ARRIVING: the set's `.tmp.<pod>` is there and `.complete` lands 3 s later. The shard must
  #     WAIT and then succeed. (This is the 2026-09-14 05:41Z case, four satellites at once.)
  arr="$tmp/arriving"; mkdir -p "$arr"
  adir="$(make_set "$arr" "$D1" "$P1" "3.0.0-ci.8547")"
  mv "$adir" "$adir.tmp.ci-platform-refresh-abc12"
  ( sleep 3; mv "$arr/${D1/:/-}.tmp.ci-platform-refresh-abc12" "$arr/${D1/:/-}" ) &
  started=$(date +%s)
  out="$("$self" --volume-root "$arr" --tester-digest "$D1" --portal-digest "$P1" \
         --set 3.0.0-ci.8547 --wait-seconds 60 2>&1)" \
    || fail "a set that is ARRIVING must be waited for, not refused (got: $out)"
  elapsed=$(( $(date +%s) - started ))
  wait
  grep -q '^mode=volume$' <<<"$out" || fail "an arriving set must end in volume mode (got: $out)"
  grep -qi 'INSTALLING right now' <<<"$out" || fail "the wait must say the set is installing (got: $out)"
  [ "$elapsed" -ge 2 ] || fail "5a completed in ${elapsed}s — it cannot have waited for anything, so it proves nothing"
  [ "$elapsed" -le 40 ] || fail "5a took ${elapsed}s — the wait is not polling the condition"

  # 5b. ARRIVING but it never lands ⇒ RED at the deadline, naming the in-flight directory, and
  #     bounded: the assertion is on the CLOCK, so an unbounded wait fails here rather than hanging.
  stuck="$tmp/stuck"; mkdir -p "$stuck"
  sdir="$(make_set "$stuck" "$D1" "$P1" "3.0.0-ci.8547")"; mv "$sdir" "$sdir.tmp.ci-platform-refresh-dead"
  started=$(date +%s)
  o="$("$self" --volume-root "$stuck" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 12 2>&1)"; rc=$?
  elapsed=$(( $(date +%s) - started ))
  [ "$rc" -ne 0 ] || fail "an install that never completes must be refused at the deadline (got: $o)"
  [ "$elapsed" -le 45 ] || fail "the wait is not bounded — it ran ${elapsed}s against a 12s deadline"
  grep -q 'INSTALLING when this shard arrived' <<<"$o" || fail "the timeout must name the in-flight case (got: $o)"
  grep -q 'Do NOT bump' <<<"$o" || fail "the timeout must not send the reader to bump the digest (got: $o)"
  grep -q '^mode=container$' <<<"$o" && fail "a timed-out wait must NOT fall back to a pull (got: $o)"

  # 5c. AHEAD: the caller's set is newer than everything installed and no `.tmp.` yet — the
  #     2026-09-14 03:43Z / 04:36Z case. Waited, then RED naming the cadence, never the pin.
  ahead="$tmp/ahead"; make_set "$ahead" "$D2" "$P1" "3.0.0-ci.8500" > /dev/null
  refuses "a set AHEAD of the volume" "$ahead" "$D1" "$P1" --set 3.0.0-ci.8547
  o="$("$self" --volume-root "$ahead" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 0 2>&1)"
  grep -q 'had not reached the platform volume' <<<"$o" || fail "the AHEAD refusal must name the cadence (got: $o)"
  grep -q 'Do NOT bump' <<<"$o" || fail "the AHEAD refusal must not send the reader to bump the digest (got: $o)"
  # 5c'. The AHEAD timeout reads the refresh's OWN last verdict off the volume. Each reading below
  #      is asserted by a phrase only it prints, and the others are asserted NOT to print it.
  grep -q 'NO retention.json' <<<"$o" || fail "an AHEAD timeout on a volume with no retention.json must say the refresh never completed a tick (got: $o)"
  stale_at="$(date -u -d '@1000000000' +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || date -u -r 1000000000 +%Y-%m-%dT%H:%M:%SZ)"
  fresh_at="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  verdict_for() {  # <retention.json body> → the AHEAD refusal over it
    printf '%s\n' "$1" > "$ahead/retention.json"
    "$self" --volume-root "$ahead" --tester-digest "$D1" --portal-digest "$P1" \
      --set 3.0.0-ci.8547 --wait-seconds 0 2>&1
  }
  #   STALE: no tick has completed for longer than a tick may take.
  o="$(verdict_for "{\"written-at\": \"$stale_at\", \"space\": {\"refusals\": []}}")"
  grep -q 'HAS NOT COMPLETED A TICK' <<<"$o" || fail "a STALE retention.json must be read as a refresh that stopped completing ticks (got: $o)"
  grep -q "written at $stale_at" <<<"$o" || fail "the stale reading must name when the last verdict was written (got: $o)"
  grep -q 'last COMPLETED a tick' <<<"$o" && fail "a stale verdict must not read as a recent completion (got: $o)"
  #   STALE, with a refusal NAMING this set: staleness does not erase the recorded decline.
  o="$(verdict_for "{\"written-at\": \"$stale_at\", \"space\": {\"refusals\": [{\"rule\": \"current\", \"set\": \"3.0.0-ci.8547\", \"reason\": \"stale but recorded\"}]}}")"
  grep -q 'HAS NOT COMPLETED A TICK' <<<"$o" || fail "a stale verdict with a refusal must still read as stale (got: $o)"
  grep -q 'DECLINED this set.*stale but recorded' <<<"$o" || fail "a stale verdict's refusal for this set must still be shown as the decline (got: $o)"
  #   FRESH, with a refusal NAMING this set: a recent completion and a decline — and never a claim of
  #   current health.
  o="$(verdict_for "{\"written-at\": \"$fresh_at\", \"space\": {\"free-bytes\": 1073741824, \"total-bytes\": 68719476736, \"floor-bytes\": 4294967296, \"refusals\": [{\"rule\": \"current\", \"set\": \"3.0.0-ci.8547\", \"reason\": \"share full\"}]}}")"
  grep -q 'last COMPLETED a tick' <<<"$o" || fail "a FRESH retention.json must be read as a recent completion (got: $o)"
  grep -q 'DECLINED this set.*share full' <<<"$o" || fail "a refusal naming this set must be shown as the decline, in the refresh's words (got: $o)"
  grep -q 'free=1.0GiB of 64.0GiB, install floor=4.0GiB' <<<"$o" || fail "the space reading must be shown (got: $o)"
  grep -qi 'IS completing ticks' <<<"$o" && fail "a recent completion must not be reported as current health (got: $o)"
  grep -q 'HAS NOT COMPLETED A TICK' <<<"$o" && fail "a fresh verdict must not read as a stopped refresh (got: $o)"
  grep -q 'NO retention.json' <<<"$o" && fail "a present retention.json must not read as absent (got: $o)"
  grep -q '^mode=container$' <<<"$o" && fail "reading the verdict must not turn the refusal into a pull (got: $o)"
  #   FRESH, with refusals for OTHER sets only: no decline is claimed for this one.
  o="$(verdict_for "{\"written-at\": \"$fresh_at\", \"space\": {\"refusals\": [{\"rule\": \"main-passed\", \"set\": \"3.0.0-ci.8400\", \"reason\": \"other set\"}]}}")"
  grep -q 'NO refusal naming this set' <<<"$o" || fail "a verdict with no refusal for this set must say so (got: $o)"
  grep -q 'DECLINED this set' <<<"$o" && fail "a refusal for ANOTHER set must not be read as declining this one (got: $o)"
  grep -q 'other set' <<<"$o" || fail "the other refusals must still be shown (got: $o)"
  #   This set's refusal BEYOND byte 2,000: selected before anything is rendered, so it is shown.
  filler="$(printf 'x%.0s' $(seq 1 600))"
  o="$(verdict_for "{\"written-at\": \"$fresh_at\", \"defects\": [{\"repo\": \"o/a\", \"reason\": \"$filler\"}, {\"repo\": \"o/b\", \"reason\": \"$filler\"}, {\"repo\": \"o/c\", \"reason\": \"$filler\"}, {\"repo\": \"o/d\", \"reason\": \"$filler\"}], \"space\": {\"refusals\": [{\"rule\": \"current\", \"set\": \"3.0.0-ci.8547\", \"reason\": \"the late refusal\"}]}}")"
  [ "$(wc -c < "$ahead/retention.json")" -gt 2000 ] || fail "the beyond-2,000-bytes case must actually be larger than 2,000 bytes"
  grep -q 'DECLINED this set.*the late refusal' <<<"$o" || fail "a refusal for this set past byte 2,000 must still be shown as the decline (got: $o)"
  #   EMPTY written-at: when a tick last completed is UNKNOWN — never a fabricated age.
  o="$(verdict_for '{"written-at": "", "space": {"refusals": []}}')"
  grep -q 'UNKNOWN' <<<"$o" || fail "an empty written-at must read as unknown (got: $o)"
  grep -Eq 'HAS NOT COMPLETED A TICK|last COMPLETED a tick' <<<"$o" && fail "an empty written-at must not produce a tick age (got: $o)"
  #   UNPARSABLE: printed whole.
  o="$(verdict_for '{"written-at": "2026-10-31T11:00:00Z", truncated')"
  grep -q 'could not be parsed.*truncated' <<<"$o" || fail "an unparsable verdict must be printed whole (got: $o)"
  rm -f "$ahead/retention.json"

  # 5d. OVERTAKEN inside the kept window, by a caller that pins no portal (so no exact pair to pull): the volume holds #8400 and #8600, the caller wants #8547.
  #     Absent and bracketed ⇒ it was never installed and never will be, so this is RED AT ONCE
  #     even with a generous deadline. The elapsed assertion is what proves the CLASSIFICATION
  #     decided it rather than the clock: remove the early exit and this case waits 600 s.
  past="$tmp/overtaken"; make_set "$past" "$D2" "$P1" "3.0.0-ci.8600" > /dev/null
  make_set "$past" "$D3" "$P1" "3.0.0-ci.8400" > /dev/null
  printf '%s\n' "$D2" > "$past/current"
  started=$(date +%s)
  o="$("$self" --volume-root "$past" --tester-digest "$D1" \
       --set 3.0.0-ci.8547 --wait-seconds 600 2>&1)"; rc=$?
  elapsed=$(( $(date +%s) - started ))
  [ "$rc" -ne 0 ] || fail "an overtaken set must be refused (got: $o)"
  [ "$elapsed" -le 20 ] || fail "an overtaken set must be refused AT ONCE, not waited out (${elapsed}s)"
  grep -q 'moved PAST it' <<<"$o" || fail "the overtaken refusal must say the refresh moved past (got: $o)"

  # 5e. BELOW the oldest kept ⇒ RED at once, and the message must name BOTH histories (purged /
  #     overtaken) rather than asserting one, and point at the retention issue.
  gone="$tmp/gone"; make_set "$gone" "$D2" "$P1" "3.0.0-ci.8600" > /dev/null
  o="$("$self" --volume-root "$gone" --tester-digest "$D1" \
       --set 3.0.0-ci.8001 --wait-seconds 0 2>&1)"; rc=$?
  [ "$rc" -ne 0 ] || fail "a set older than retention must be refused (got: $o)"
  grep -q 'below the OLDEST set kept' <<<"$o" || fail "the retention refusal must name retention (got: $o)"
  grep -q 'PURGED' <<<"$o" || fail "the retention refusal must offer the purged history (got: $o)"
  grep -q 'OVERTAKEN' <<<"$o" || fail "the retention refusal must offer the overtaken history too (got: $o)"
  grep -q 'Memex#329' <<<"$o" || fail "the retention refusal must name the retention issue (got: $o)"
  # 🚨 THE NEW CONTRACT, pinned — without these the diagnostic could regress to the old, WRONG
  # remedy ("re-run the job so it re-resolves") while every assertion above still passed. That is
  # the defect this whole change is about, so leaving it unguarded would be the same mistake again.
  grep -q 'MAIN_PASSED_REPOS' <<<"$o" \
    || fail "the refusal must name the list that decides whether the set comes back (got: $o)"
  grep -q "cannot re-resolve AT ALL" <<<"$o" \
    || fail "the refusal must say that re-running the FAILED jobs cannot re-resolve (got: $o)"
  grep -q 'while your main is red, is forever' <<<"$o" \
    || fail "the refusal must say a FULL re-run returns the same set while main is red (got: $o)"
  grep -q 'WAIT FOR THE SET, NOT FOR THE TICK' <<<"$o" \
    || fail "the refusal must not send the reader to re-run the moment a tick fires (got: $o)"
  # \U0001f6a8 The SHAPE, not one word order. The first version of this guard rejected only
  # `keeps ... the <n> newest`, so `retains the 3 newest`, `keeps the newest 3` and `keeps 3 sets`
  # would all have walked a numeric retention claim back in while --self-test stayed green — a
  # guard narrower than the contract it advertises is the bug it exists to prevent. Two patterns:
  # a retention VERB reaching a digit, and a digit reaching a retention NOUN.
  grep -qiE '(keep|retain|hold)[a-z]*( only)?( the)?( newest| most recent)? [0-9]+' <<<"$o" \
    && fail "no refusal may assert a retention NUMBER — the window is the cluster's to set and a \
number written here goes stale the first time it moves (got: $o)"
  grep -qiE '[0-9]+ (newest|most recent|sealed set|sets kept)|(newest|most recent) [0-9]+' <<<"$o" \
    && fail "no refusal may count the sets kept — see above (got: $o)"
  grep -q 'only ever installs the NEWEST' <<<"$o" \
    && fail "the refresh also installs a missing main-passed set — Memex#329 (got: $o)"

  # 5j. The same two absences with BOTH digests pinned ⇒ the container path at once, naming the exact
  #     pair, exporting no cached path and substituting no set.
  for where in "$past 3.0.0-ci.8547" "$gone 3.0.0-ci.8001"; do
    started=$(date +%s)
    o="$("$self" --volume-root "${where% *}" --tester-digest "$D1" --portal-digest "$P2" \
         --set "${where##* }" --wait-seconds 600 2>&1)"; rc=$?
    elapsed=$(( $(date +%s) - started ))
    [ "$rc" -eq 0 ] && grep -q '^mode=container$' <<<"$o" \
      || fail "a pinned pair the refresh moved past must take the container path (got: $o)"
    [ "$elapsed" -le 20 ] || fail "a set that never comes back must not be waited for (${elapsed}s)"
    grep -q "tester $D1, portal $P2" <<<"$o" || fail "the container path must name the run's exact pair (got: $o)"
    grep -qE '^(tester_app|portal_app|set|tester_digest)=|^rebased=true$' <<<"$o" \
      && fail "the container path must export no cached set (got: $o)"
  done

  # 5g. An EMPTY volume with a pinned caller: the refresh has completed no run, which is the same
  #     "has not caught up" family — waited out, then RED naming the empty volume, never retention.
  empty="$tmp/empty"; mkdir -p "$empty"
  o="$("$self" --volume-root "$empty" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 0 2>&1)"; rc=$?
  [ "$rc" -ne 0 ] || fail "an empty volume must be refused (got: $o)"
  grep -q 'still core CD #none' <<<"$o" || fail "an empty volume must be named as such (got: $o)"
  grep -q 'OLDER' <<<"$o" && fail "an empty volume is not a retention miss (got: $o)"

  # 5f. Without `--set`, the three absences cannot be told apart — and the message must SAY SO
  #     rather than asserting one of them, which is the defect this change is about.
  o="$("$self" --volume-root "$good" --tester-digest "$D2" --portal-digest "$P1" --wait-seconds 0 2>&1)"
  grep -q 'cannot be told apart' <<<"$o" || fail "an unclassifiable absence must say so (got: $o)"
  grep -q 'either older than those three or has never been sealed' <<<"$o" \
    && fail "the old FALSE DICHOTOMY is back — it excluded the case that actually occurs (got: $o)"

  # 5h. THE SEMVER NOTATION (policy `platform-semver-versioning`). A caller on `3.1.<run>` newer
  #     than everything installed is AHEAD — never "gone" — and a SemVer set on the volume counts
  #     toward its newest/oldest. Without the SemVer branch of run_number_of the caller has no
  #     ordinal and the volume reads as holding no set, so both assertions go red.
  semahead="$tmp/semver-ahead"; make_set "$semahead" "$D2" "$P1" "3.1.10000" > /dev/null
  o="$("$self" --volume-root "$semahead" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.1.10050 --wait-seconds 0 2>&1)"; rc=$?
  [ "$rc" -ne 0 ] || fail "a SemVer set AHEAD of the volume must be refused (got: $o)"
  grep -q 'had not reached the platform volume' <<<"$o" \
    || fail "a SemVer caller newer than the volume must be classified AHEAD (got: $o)"
  grep -q 'still core CD #10000' <<<"$o" \
    || fail "a SemVer set on the volume must count as its newest (got: $o)"
  # 5i. Both notations are ONE lineage: the first SemVer set ranks AHEAD of the last ci set.
  mixed="$tmp/semver-mixed"; make_set "$mixed" "$D2" "$P1" "3.0.0-ci.9999" > /dev/null
  o="$("$self" --volume-root "$mixed" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.1.10001 --wait-seconds 0 2>&1)"
  grep -q 'had not reached the platform volume' <<<"$o" \
    || fail "the first SemVer set must rank AHEAD of the last ci set (got: $o)"

  # 6. 🚨 --follow-newer: OVERTAKEN BY A NEWER SEALED SET IS DRIFT, NOT A RED (Manufacturing#158).
  #    6a. The 5d volume (#8600 newest, #8400 oldest, caller wants #8547 — inside the window, absent)
  #        re-resolves to #8600: exit 0, volume mode, the newer set's own paths and portal digest.
  o="$("$self" --volume-root "$past" --tester-digest "$D1" --portal-digest "$P2" \
       --set 3.0.0-ci.8547 --wait-seconds 0 --follow-newer 2>&1)"; rc=$?
  [ "$rc" -eq 0 ] || fail "an overtaken set must re-resolve to the newer sealed set under --follow-newer (got: $o)"
  grep -q '^mode=volume$' <<<"$o"              || fail "a re-resolution must serve from the volume (got: $o)"
  grep -q '^rebased=true$' <<<"$o"             || fail "a re-resolution must say rebased=true (got: $o)"
  grep -q '^rebased_from=3.0.0-ci.8547$' <<<"$o" || fail "a re-resolution must name the set it left (got: $o)"
  grep -q '^set=3.0.0-ci.8600$' <<<"$o"        || fail "a re-resolution must report the NEW set (got: $o)"
  grep -q "^tester_digest=$D2$" <<<"$o"        || fail "a re-resolution must report the new tester digest (got: $o)"
  grep -q "^portal_digest=$P1$" <<<"$o"        || fail "a re-resolution must report the new set's own portal digest (got: $o)"
  grep -q 'overtaken, re-resolved' <<<"$o"     || fail "a re-resolution must SAY so in the log (got: $o)"
  grep -q '^mode=container$' <<<"$o" && fail "a re-resolution must not be a container pair miss (got: $o)"
  #    6b. A set BELOW the oldest kept re-resolves the same way.
  o="$("$self" --volume-root "$gone" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8001 --wait-seconds 0 --follow-newer 2>&1)"; rc=$?
  [ "$rc" -eq 0 ] && grep -q '^rebased=true$' <<<"$o" || fail "a purged set must re-resolve under --follow-newer (got: $o)"
  #    6c. A set that is NOT overtaken is not rebased: the happy path emits rebased=false.
  o="$("$self" --volume-root "$good" --tester-digest "$D1" --portal-digest "$P1" --set 3.0.0-ci.1 --follow-newer 2>&1)"
  grep -q '^rebased=false$' <<<"$o" || fail "a served set must report rebased=false (got: $o)"
  #    6d. The version rule: a newer set of ANOTHER MAJOR is not a substitute: the exact pair, by container.
  major="$tmp/other-major"; make_set "$major" "$D2" "$P1" "4.0.9000" > /dev/null
  o="$("$self" --volume-root "$major" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 0 --follow-newer 2>&1)"; rc=$?
  [ "$rc" -eq 0 ] && grep -q '^mode=container$' <<<"$o" \
    || fail "with only another major newer, the run's OWN pair is pulled (got: $o)"
  grep -q '^rebased=true$' <<<"$o" && fail "no cross-major re-resolution (got: $o)"
  #    6e. Nothing newer is servable (the volume is OLDER than the caller, AHEAD case) ⇒ stays RED.
  older="$tmp/only-older"; make_set "$older" "$D2" "$P1" "3.0.0-ci.8400" > /dev/null
  o="$("$self" --volume-root "$older" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 0 --follow-newer 2>&1)"; rc=$?
  [ "$rc" -ne 0 ] || fail "with no newer sealed set servable the shard must stay red (got: $o)"
  #    6f. Without the flag a pin is NEVER moved (the 5d assertion), re-checked here with a
  #        servable newer set present.
  o="$("$self" --volume-root "$past" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 0 2>&1)"; rc=$?
  grep -q '^rebased=true$' <<<"$o" && fail "a pin (no --follow-newer) must never be re-resolved (got: $o)"
  grep -q '^mode=container$' <<<"$o" || fail "an overtaken pin must be gated by its exact pair (got: $o)"
  #    6h. A PIN overtaken WHILE WAITING: the same exact pair by container, within a poll.
  pin_root="$tmp/pin-overtaken-while-waiting"; make_set "$pin_root" "$D3" "$P1" "3.0.0-ci.8400" > /dev/null
  ( sleep 4; make_set "$pin_root" "$D2" "$P1" "3.0.0-ci.8600" > /dev/null ) &
  started=$(date +%s)
  o="$("$self" --volume-root "$pin_root" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 60 2>&1)"; rc=$?
  elapsed=$(( $(date +%s) - started ))
  wait
  [ "$rc" -eq 0 ] && grep -q '^mode=container$' <<<"$o" \
    || fail "a pin overtaken WHILE WAITING must take the container path (got: $o)"
  [ "$elapsed" -ge 3 ] && [ "$elapsed" -le 40 ] || fail "6h must wait, then end with the overtaking (${elapsed}s)"
  #    6g. THE MANUFACTURING#158 SHAPE: the shard is WAITING for set #8547 (AHEAD of the volume's
  #        #8400), and a refresh installs the NEWER #8600 instead. It must re-resolve to #8600 within
  #        a poll, not die "was overtaken".
  wait_root="$tmp/overtaken-while-waiting"; make_set "$wait_root" "$D3" "$P1" "3.0.0-ci.8400" > /dev/null
  ( sleep 4; make_set "$wait_root" "$D2" "$P1" "3.0.0-ci.8600" > /dev/null ) &
  started=$(date +%s)
  o="$("$self" --volume-root "$wait_root" --tester-digest "$D1" --portal-digest "$P1" \
       --set 3.0.0-ci.8547 --wait-seconds 60 --follow-newer 2>&1)"; rc=$?
  elapsed=$(( $(date +%s) - started ))
  wait
  [ "$rc" -eq 0 ] || fail "a set overtaken WHILE WAITING must re-resolve, not die (got: $o)"
  grep -q '^rebased=true$' <<<"$o" && grep -q '^set=3.0.0-ci.8600$' <<<"$o" \
    || fail "the waiting shard must end on the newer set (got: $o)"
  [ "$elapsed" -le 40 ] || fail "the re-resolution must end the wait, not run it to the deadline (${elapsed}s)"

  echo "resolve-gate-platform.sh self-test: OK (2 container cases, 2 volume cases, 9 refusals, 3 usage refusals, 7 wait cases, 3 overtaken-pin cases, 2 notation cases, 7 follow-newer cases)"
  exit 0
fi

VOLUME_ROOT=""
TESTER_DIGEST=""
PORTAL_DIGEST=""
CALLER_SET=""
FOLLOW_NEWER=0
REBASED=0
REBASED_FROM=""
# The bound on waiting for a set that is ARRIVING or AHEAD, in seconds. It is not a guess and it is
# not a knob to turn up when a run fails: it is the refresh's worst-case latency, and it is
# arithmetic over values that are declared elsewhere —
#   600 s  the CronJob's schedule AS DEPLOYED (Systemorph/Memex ci-platform.yaml, `*/10`). A run
#          that is AHEAD at the instant a tick fires waits one FULL period before the next tick
#          even starts installing; a bound below one period reds the ordinary AHEAD case by
#          arithmetic, whatever the install takes. (Review on #4282 caught a draft of this that
#          budgeted 120 s for a cadence change that had not been applied — the wait ran out at
#          7 min and still reddened a run that would have arrived on the next tick.)
# + 210 s  one install, measured in-cluster at 197 s with the browser on the share
# +  90 s  the runner mount's `actimeo=30` attribute cache, twice over, plus slack
# = 900 s. That is 15 min inside this lane's 30-min job cap — the wait can run out and still leave
# the job time to say why. A shard that waits longer than that is not waiting for the refresh; it
# is waiting for a refresh that is not coming, which is what the refusals below say. Raising it
# would only move a red later into the job; if the CronJob cadence is ever shortened, LOWER this.
WAIT_SECONDS=900
while [ $# -gt 0 ]; do
  case "$1" in
    --volume-root)   VOLUME_ROOT="${2:-}"; shift 2 ;;
    --tester-digest) TESTER_DIGEST="${2:-}"; shift 2 ;;
    --portal-digest) PORTAL_DIGEST="${2:-}"; shift 2 ;;
    --set)           CALLER_SET="${2:-}"; shift 2 ;;
    --wait-seconds)  WAIT_SECONDS="${2:-}"; shift 2 ;;
    --follow-newer)  FOLLOW_NEWER=1; shift ;;
    *) die "unknown argument '$1' (usage: --volume-root <dir> [--tester-digest <sha256:…>] [--portal-digest <sha256:…>] [--set <3.0.0-ci.N>] [--wait-seconds <N>] [--follow-newer])" ;;
  esac
done
case "$WAIT_SECONDS" in
  ''|*[!0-9]*) die "--wait-seconds '$WAIT_SECONDS' is not a whole number of seconds" ;;
esac
[ -n "$VOLUME_ROOT" ] || die "--volume-root is required — it is the path the runner pod mounts the CI platform share at (/opt/platform)"
for d in "$TESTER_DIGEST" "$PORTAL_DIGEST"; do
  [ -z "$d" ] || [[ "$d" =~ ^sha256:[0-9a-f]{64}$ ]] \
    || die "'$d' is not a sha256 digest — pass 'sha256:<64 lowercase hex>' or nothing (allow-unpinned)"
done

# ── the mode ────────────────────────────────────────────────────────────────────────────────
if [ ! -d "$VOLUME_ROOT" ]; then
  emit mode container
  echo "no platform volume at '$VOLUME_ROOT' on runner '${RUNNER_NAME:-?}' — this shard pulls both images and runs the tester in a container (the pre-#4113 path, which is what a GitHub-hosted ubuntu-latest runner takes). The self-hosted ARC scale sets mount the share at /opt/platform; a runner that should have it and does not is a pod started before the mount was added."
  exit 0
fi

# From here on the mount IS there. Only a COMPLETE set paired with another valid portal digest
# may select container mode; every absent, incomplete or corrupt set remains RED.
resolved="$TESTER_DIGEST"
if [ -z "$resolved" ]; then
  # allow-unpinned: the lane follows the tag, so the volume follows `current` — read ONCE, because
  # the share is one live SMB view and a refresh may land mid-job.
  [ -f "$VOLUME_ROOT/current" ] \
    || die "the platform volume at '$VOLUME_ROOT' has no 'current' file, and this caller pinned no image-digest (allow-unpinned), so nothing names a set to gate with. That file is written by $REFRESH_JOB after it installs a set; an empty volume means the refresh has never completed a run. This gate does NOT fall back to a registry pull."
  resolved="$(tr -d '[:space:]' < "$VOLUME_ROOT/current")"
  [ -n "$resolved" ] \
    || die "the platform volume's '$VOLUME_ROOT/current' is empty — $REFRESH_JOB writes the installed set's tester digest there LAST, so an empty file is an interrupted refresh, not an empty registry."
  echo "allow-unpinned: following '$VOLUME_ROOT/current' → $resolved (read once)"
fi

SET_DIR="$VOLUME_ROOT/${resolved/:/-}"

# ── the volume as it is RIGHT NOW ────────────────────────────────────────────────────────────
# Every one of these re-reads the share on each call: the whole point is that the picture moves
# while this shard looks at it.

listing() {  # every set directory, in-flight ones NAMED as such rather than listed as sets
  local out="" candidate
  for candidate in "$VOLUME_ROOT"/sha256-*; do
    [ -d "$candidate" ] || continue
    case "$candidate" in
      *.tmp.*) out="$out $(basename "$candidate") (INSTALLING now)" ;;
      *)       out="$out $(basename "$candidate")" ;;
    esac
  done
  printf '%s' "${out:- none}"
}

# 🚨 WHY A SET DID NOT ARRIVE, IN THE REFRESH'S OWN WORDS. The refresh writes
# `<root>/retention.json` at the end of every tick it COMPLETES (Systemorph/Memex#343): when it
# wrote it, the share's free/total bytes and install floor, and every refusal (space, capability,
# defect). This shard mounts the same share, so it can read that verdict, and a shard log is the
# one place everybody who meets this red can read. Without it the timeout said only "read that
# CronJob's last runs", which needs the cluster, and every satellite went red at once on
# 2026-10-31 with nothing in any log to tell "the refresh stopped running" from "the refresh ran
# and refused". What the file can and cannot say:
#   * its AGE says when a tick last COMPLETED — never that the refresh is healthy NOW: the ticks
#     after it may all be failing before they write. Older than REFRESH_STALE_SECONDS means none
#     has completed for longer than a tick may legally take — a cluster-side failure;
#   * a DECLINE is claimed only when the verdict records a refusal NAMING THIS SET (by set name,
#     tester digest or core-CD run). A rule-1 failure raises before the file is written, so a
#     verdict without such a refusal proves nothing about this set, and the message says so.
# The relevant fields are SELECTED before anything is rendered — this set's refusals first, then
# the space reading, then the other refusals — and nothing is truncated, so no cap can cut the one
# line that answers. A file that cannot be parsed is printed WHOLE. An absent or empty written-at
# is "unknown", never parsed (GNU `date -d ""` answers today's midnight).
# 2400 s is the Job's activeDeadlineSeconds (a tick under concurrencyPolicy Forbid can hold the
# schedule that long), plus one 10-minute period.
REFRESH_STALE_SECONDS=3000
refresh_verdict() {
  local file="$VOLUME_ROOT/retention.json"
  if [ ! -f "$file" ]; then
    printf '%s' " The volume carries NO retention.json, which the refresh writes at the end of every tick it completes — it has never completed one on this share."
    return 0
  fi
  python3 -I - "$file" "${CALLER_SET:-}" "${CALLER_RUN:-}" "${resolved:-}" "$REFRESH_STALE_SECONDS" <<'PY'
import calendar, json, sys, time
path, want_set, want_run, want_digest, stale = sys.argv[1:6]
raw = open(path, encoding="utf-8").read()
try:
    verdict = json.loads(raw)
    if not isinstance(verdict, dict):
        raise ValueError(f"its root is a {type(verdict).__name__}, not an object")
except ValueError as error:
    print(f" The refresh's last verdict ({path}) could not be parsed ({error}); it reads, whole: {' '.join(raw.split())}", end="")
    sys.exit(0)
written = verdict.get("written-at")
age = None
if isinstance(written, str) and written:
    try:
        age = int(time.time()) - calendar.timegm(time.strptime(written, "%Y-%m-%dT%H:%M:%SZ"))
    except ValueError:
        age = None
space = verdict.get("space") if isinstance(verdict.get("space"), dict) else {}
def entries(value):
    return [e for e in value if isinstance(e, dict)] if isinstance(value, list) else []
refusals = [("space", e) for e in entries(space.get("refusals"))] \
    + [("capability", e) for e in entries(verdict.get("capability-refusals"))] \
    + [("defect", e) for e in entries(verdict.get("defects"))]
def names_this_set(entry):
    named = str(entry.get("set") or "")
    if not named:
        return False
    if named in (want_set, want_digest):
        return True
    return bool(want_run) and named.rsplit(".", 1)[-1] == want_run
def render(kind, entry):
    return f"[{kind}] " + "; ".join(f"{key}={entry[key]}" for key in entry)
mine = [render(kind, e) for kind, e in refusals if names_this_set(e)]
others = [render(kind, e) for kind, e in refusals if not names_this_set(e)]
def gib(value):
    return f"{value / 1024 ** 3:.1f}GiB" if isinstance(value, int) and value >= 0 else "unknown"
out = []
if age is None:
    out.append(f"The refresh's last verdict ({path}) carries no readable written-at ({written!r}), so when a tick last completed is UNKNOWN.")
elif age > int(stale):
    out.append(f"🚨 THE REFRESH HAS NOT COMPLETED A TICK FOR {age}s: its last verdict ({path}) was written at {written}. "
               "Its pod is not being created, not being scheduled, or fails before writing (a registry/GitHub credential, "
               "the resolver, the share, the namespace quota) — a cluster-side failure: read the CronJob's Jobs, pods and "
               "events in namespace ci-platform. What that last verdict recorded still stands, and follows.")
else:
    out.append(f"The refresh last COMPLETED a tick {age}s ago (its verdict, {path}, was written at {written}). That says "
               "nothing about the ticks since, which may be failing before they write.")
if mine:
    out.append("It DECLINED this set: " + " | ".join(mine) + ".")
else:
    out.append("Its last verdict records NO refusal naming this set, so it is not shown to have declined it — the set may "
               "post-date that tick, or a later tick failed before writing.")
out.append(f"Space at that tick: free={gib(space.get('free-bytes'))} of {gib(space.get('total-bytes'))}, "
           f"install floor={gib(space.get('floor-bytes'))}.")
if others:
    out.append("Other refusals in that verdict: " + " | ".join(others) + ".")
print(" " + " ".join(out), end="")
PY
}

# The core-CD run number a set name carries, in BOTH notations (policy `platform-semver-versioning`,
# core Doc/Architecture/PlatformVersioning): `3.0.0-ci.8547` → `8547` (and the withdrawn
# `3.1.0-ci.7841` → `7841`); from line 3.1 on, `3.1.10050` → `10050` — the PATCH is the same
# monotonic run number. Empty when the name carries none: a clean `3.0.0` / `3.1.0`, a pointer, a sha.
# 🚨 The SemVer era start (3, 1) is the twin of `PlatformReleaseOrder.SemVerEraStart` and of
# `platform-version.py`'s SEMVER_ERA_START. A `ci.`-only reader classified a SemVer caller as
# "gone" and dropped SemVer sets from the volume's oldest/newest.
SEMVER_ERA_MAJOR=3
SEMVER_ERA_MINOR=1
run_number_of() {
  local name="${1:-}" n
  n="$(printf '%s' "$name" | sed -n 's/.*[.-][cC][iI]\.\([0-9][0-9]*\).*/\1/p')"
  if [ -z "$n" ] && [[ "$name" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]]; then
    local major=$((10#${BASH_REMATCH[1]})) minor=$((10#${BASH_REMATCH[2]})) patch=$((10#${BASH_REMATCH[3]}))
    # A zero patch is a floor or a release (`3.1.0`), never a CD run.
    if [ "$patch" -gt 0 ] && { [ "$major" -gt "$SEMVER_ERA_MAJOR" ] \
        || { [ "$major" -eq "$SEMVER_ERA_MAJOR" ] && [ "$minor" -ge "$SEMVER_ERA_MINOR" ]; }; }; then
      n="$patch"
    fi
  fi
  printf '%s' "$n"
}

installed_run_numbers() {  # one core-CD run number per COMPLETE set on the volume
  local candidate number
  for candidate in "$VOLUME_ROOT"/sha256-*; do
    case "$candidate" in *.tmp.*) continue ;; esac
    [ -d "$candidate" ] || continue
    [ -f "$candidate/.complete" ] || continue
    number="$(run_number_of "$(sed -n 's/.*"set"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' \
      "$candidate/platform.json" 2>/dev/null | sed -n 1p)")"
    [ -n "$number" ] && printf '%s\n' "$number"
  done
  return 0
}

newest_installed() { installed_run_numbers | sort -rn | sed -n 1p; }
oldest_installed() { installed_run_numbers | sort -n  | sed -n 1p; }

# The refresh pod's scratch directory for THIS digest, or empty. Deliberately a glob loop and not
# `ls … | head`: under `set -o pipefail` a non-matching `ls` makes the whole command substitution
# non-zero, and `x="$(…)"` then EXITS the script under `set -e` — a "no install in flight" reading
# would have killed the shard before it could say anything at all. (Measured while writing this:
# the refusal printed nothing and exited 1.)
in_flight() {
  local candidate
  for candidate in "$SET_DIR".tmp.*; do
    if [ -d "$candidate" ]; then basename "$candidate"; return 0; fi
  done
  return 0
}

# 🚨 THE ONE CONDITION. Every wait below is on exactly this and nothing else — not on a duration,
# not on a retry count. `.complete` is the refresh's publication marker; a directory without it is
# a half-install whose assemblies may be a mix of two sets.
set_is_complete() {
  [ -d "$SET_DIR" ] && [ -f "$SET_DIR/.complete" ] \
    && [ "$(tr -d '[:space:]' < "$SET_DIR/.complete")" = "$resolved" ]
}

# A `.complete` that EXISTS and names another digest is corruption, never an arrival — waiting for
# it could never end, so it is RED the moment it is seen, inside the wait as well as before it.
refuse_if_marker_disagrees() {
  local marker
  [ -f "$SET_DIR/.complete" ] || return 0
  marker="$(tr -d '[:space:]' < "$SET_DIR/.complete")"
  [ "$marker" = "$resolved" ] && return 0
  die "'$SET_DIR/.complete' names '$marker' but this shard asked for '$resolved' — the directory and its marker disagree, which $REFRESH_JOB's write order (extract into <digest>.tmp.<pod>, then rename into place) makes impossible for a completed run. Treat the set as corrupt: delete its .complete so the next refresh rebuilds it in place."
}

CALLER_RUN="$(run_number_of "$CALLER_SET")"

# 🚨 THE RE-RESOLUTION (see the header). Moves THIS shard onto the newest COMPLETE set of the caller's
# MAJOR that is newer than the one it asked for. Returns 1 — and changes nothing — unless
# --follow-newer was passed, the caller named a set, and such a set exists, so every `die` below
# stays the answer for a pin, a freeze, or a volume that serves nothing newer.
try_rebase() {
  [ "$FOLLOW_NEWER" = 1 ] && [ -n "$CALLER_SET" ] && [ -n "$CALLER_RUN" ] || return 1
  local want_major="${CALLER_SET%%.*}" candidate name number marker best_run="" best_dir="" best_digest=""
  for candidate in "$VOLUME_ROOT"/sha256-*; do
    case "$candidate" in *.tmp.*) continue ;; esac
    [ -d "$candidate" ] && [ -f "$candidate/.complete" ] && [ -f "$candidate/platform.json" ] || continue
    name="$(sed -n 's/.*"set"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$candidate/platform.json" 2>/dev/null | sed -n 1p)"
    number="$(run_number_of "$name")"
    [ -n "$number" ] && [ "$number" -gt "$CALLER_RUN" ] || continue
    [ "${name%%.*}" = "$want_major" ] || continue
    marker="$(tr -d '[:space:]' < "$candidate/.complete")"
    [[ "$marker" =~ ^sha256:[0-9a-f]{64}$ ]] && [ "$candidate" = "$VOLUME_ROOT/${marker/:/-}" ] || continue
    if [ -z "$best_run" ] || [ "$number" -gt "$best_run" ]; then
      best_run="$number"; best_dir="$candidate"; best_digest="$marker"
    fi
  done
  [ -n "$best_dir" ] || return 1
  REBASED=1
  REBASED_FROM="$CALLER_SET"
  resolved="$best_digest"
  SET_DIR="$best_dir"
  # The newer set's OWN portal digest: the caller's pin names a pair that no longer exists here, and
  # a stale portal pin must not turn the re-resolution into a container-mode pair miss.
  PORTAL_DIGEST="$(sed -n 's/.*"portal-image-digest"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$SET_DIR/platform.json" | head -1)"
  CALLER_SET="$(sed -n 's/.*"set"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$SET_DIR/platform.json" | head -1)"
  CALLER_RUN="$best_run"
  echo "::notice title=Platform set overtaken, re-resolved::the set this run resolved ($REBASED_FROM) is no longer served by $REFRESH_JOB and a NEWER sealed set of the same major is: core CD #$best_run ($CALLER_SET, tester $resolved). A newer sealed set overtaking the one a run resolved is ordinary drift, not a defect. This shard gates against #$best_run and records it in its gate log; the fold refuses a run whose shards gated different sets."
  return 0
}

# GONE, with the run's exact pair pinned: hand the shard to the container path (see the header). Returns
# 1 — and prints nothing — unless the caller's set is known to be older than a complete set on the
# volume and BOTH digests are pinned, so every `die` below stays the answer otherwise.
container_for_overtaken() {
  local newest_now="$1"
  [ -n "$CALLER_RUN" ] && [ -n "$newest_now" ] && [ "$newest_now" -gt "$CALLER_RUN" ] || return 1
  [ -n "$TESTER_DIGEST" ] && [ -n "$PORTAL_DIGEST" ] || return 1
  echo "::warning title=Platform set not on the volume::the refresh has moved PAST ${SET_LABEL}tester ${resolved}: the volume's newest set is core CD #$newest_now, and no refresh re-installs this one unless it is the set a subscribed repository's main last passed. This shard gates the SAME set, by exact digest, through the container path: tester ${TESTER_DIGEST}, portal ${PORTAL_DIGEST}. No other set is substituted. The volume holds:$(listing)."
  emit mode container
  emit rebased false
  exit 0
}

SET_LABEL="${CALLER_SET:+set $CALLER_SET (core CD #$CALLER_RUN), }"
NO_PULL="🚨 This shard does NOT fall back to 'docker pull': a gate that quietly reached the registry would hide a dead refresh job for as long as the registry answers."
NOT_THE_DIGEST="Do NOT bump the caller's image-digest/platform-image-digest: this run resolved a set that exists and is sealed, and the pin is right."

# 🚨 THE THREE CLAUSES EVERY RETENTION REFUSAL SHARES, hoisted so they cannot drift apart. Four
# refusals used to each carry their own wording, and that is exactly how three of them ended up
# still asserting "the refresh only ever installs the NEWEST sealed set" after Systemorph/Memex#329
# stopped being true.
KEPT="$REFRESH_JOB keeps three things and purges the rest: 'current' (the newest sealed set), a bounded window of the newest sets by install time, and THE SET EACH SUBSCRIBED REPOSITORY'S main LAST PASSED — the one a pull request in that repository resolves. Deliberately no number here: the window's size is the cluster's to set (Systemorph/Memex deployments/aks/ci-runners/ci-platform.yaml), and a number written into this message goes stale the first time it moves, which is exactly how this message came to tell three sessions that the volume kept three sets when it was keeping sixteen."
REMEDY="WHAT ACTUALLY FIXES IT turns on one question — is this set the one your repository's main last passed? If YES and your repository is subscribed, the refresh INSTALLS it back (Systemorph/Memex#329 — rule 2 installs a missing main-passed set, it does not merely decline to purge it). 🚨 WAIT FOR THE SET, NOT FOR THE TICK: installing one takes roughly 200s of extraction after the tick that starts it, the share is SMB and caches a negative lookup for up to 30s, and a rule-2 install runs AFTER the newest set's, so re-running the moment a tick fires can still land before '.complete' is published. Re-run once the volume actually lists this digest. If your repository is NOT in the refresh's MAIN_PASSED_REPOS, no refresh will ever install this set — add it there; that, and not a re-run, is the fix."
RERUN="🚨 A RE-RUN IS NOT ITSELF A REMEDY, and believing it is costs hours. 'Re-run failed jobs' cannot re-resolve AT ALL — the job that resolved this set SUCCEEDED, so it is not re-run and its output is replayed verbatim. A FULL re-run does re-resolve, and returns the SAME set for as long as your main has not PASSED on a newer one — which, while your main is red, is forever. Measured 2026-09-17 on MeshWeaver.Plugins#2040: three attempts, one resolution (3.0.0-ci.8820) each time. A re-run helps only AFTER the volume carries the set again."

waited=0
if ! set_is_complete; then
  refuse_if_marker_disagrees
  newest="$(newest_installed)"
  flight="$(in_flight)"
  # ARRIVING is an OBSERVATION, not an assumption: either a refresh pod's scratch directory for
  # exactly this digest, or the set directory itself already renamed into place but not yet marked.
  if [ -n "$flight" ] || [ -d "$SET_DIR" ]; then
    reason=arriving
  elif [ -n "$CALLER_RUN" ] && { [ -z "$newest" ] || [ "$CALLER_RUN" -gt "$newest" ]; }; then
    # AHEAD also covers an EMPTY volume: nothing complete on it means the refresh has not finished
    # a run yet, which is the same "the volume has not caught up" family and is waited out the same
    # way. The timeout message below names it (`#none`) rather than claiming a retention miss.
    reason=ahead
  else
    reason=gone
  fi

  if [ "$reason" = gone ] && try_rebase; then
    reason=rebased
  fi

  if [ "$reason" = gone ]; then
    container_for_overtaken "$newest" || true
    oldest="$(oldest_installed)"
    # 🚨 BELOW THE OLDEST KEPT IS GENUINELY AMBIGUOUS and the message says so rather than picking
    # one. The volume cannot tell "installed once, then purged" from "never installed, because a
    # newer set sealed first" — both leave exactly no trace. Naming one of them would be the same
    # mistake this whole change is about; the remedy happens to be the same for both.
    if [ -n "$CALLER_RUN" ] && [ -n "$oldest" ] && [ "$CALLER_RUN" -lt "$oldest" ]; then
      die "the platform volume at '$VOLUME_ROOT' does not carry ${SET_LABEL}tester digest ${resolved}: core CD #$CALLER_RUN is below the OLDEST set kept (#$oldest). Two histories end here and the volume cannot tell them apart: the set was installed and has since been PURGED, or it was OVERTAKEN before its turn came and was never installed at all. $KEPT $REMEDY $RERUN $NOT_THE_DIGEST The volume holds:$(listing). $NO_PULL"
    fi
    if [ -n "$CALLER_RUN" ] && [ -n "$newest" ]; then
      die "the platform volume at '$VOLUME_ROOT' will never carry ${SET_LABEL}tester digest ${resolved}: the refresh has moved PAST it — the volume's newest set is core CD #$newest and its oldest is #${oldest:-?}, so #$CALLER_RUN is INSIDE the kept window and absent, which means it was overtaken (a newer set sealed before the refresh's next tick) and never installed. $KEPT $REMEDY $RERUN $NOT_THE_DIGEST The volume holds:$(listing). $NO_PULL"
    fi
    die "the platform volume at '$VOLUME_ROOT' carries no set for tester digest ${resolved}, and this caller passed no --set (or one carrying no core-CD run number — it got '${CALLER_SET:-}'), so which of the three absences this is cannot be told apart here. $REFRESH_JOB runs every 10 minutes. $KEPT So a set is absent because it is (1) PURGED — outside the window and not any subscribed repository's main-passed set; (2) OVERTAKEN — a newer set sealed before the refresh's next tick, so it was never installed; or (3) ARRIVING — which this shard waits out on its own and would have said so. For (1) and (2) alike, see Systemorph/Memex#329: the remedy is the main-passed rule carrying the set, never a re-run. Pass --set <3.0.0-ci.N> (the resolver's \`set\` output) to have the three named apart. The volume holds:$(listing). $NO_PULL"
  fi

  # ── the bounded wait, on the condition itself ───────────────────────────────────────────────
  if [ "$reason" = rebased ]; then
    :  # the caller's set was GONE and a newer sealed one is already here and complete — nothing to wait for
  elif [ "$reason" = arriving ]; then
    echo "::notice::the set for ${SET_LABEL}tester ${resolved} is INSTALLING right now (${flight:-$SET_DIR}) — waiting up to ${WAIT_SECONDS}s for its .complete. An install takes ~200 s on the share."
  else
    echo "::notice::this run resolved ${SET_LABEL}which is NEWER than the volume's newest installed set (core CD #${newest:-unknown}) — the refresh is a 10-minute CronJob and this run was triggered by the seal, so it is ahead of the volume. Waiting up to ${WAIT_SECONDS}s for it to arrive."
  fi
  started_waiting="$(date +%s)"
  deadline=$(( started_waiting + WAIT_SECONDS ))
  while [ "$REBASED" = 0 ] && ! set_is_complete; do
    refuse_if_marker_disagrees
    waited=$(( $(date +%s) - started_waiting ))
    newest="$(newest_installed)"
    flight="$(in_flight)"
    # The refresh overtook us WHILE we waited: nothing will ever install this set now, so the wait
    # ends here rather than at the deadline — the remedy is a re-run, not more patience.
    if [ -z "$flight" ] && [ ! -d "$SET_DIR" ] && [ -n "$CALLER_RUN" ] && [ -n "$newest" ] \
       && [ "$newest" -gt "$CALLER_RUN" ]; then
      if try_rebase; then break; fi
      container_for_overtaken "$newest" || true
      die "while this shard waited ${waited}s for ${SET_LABEL}tester ${resolved}, $REFRESH_JOB installed core CD #$newest instead — #$CALLER_RUN was overtaken. $KEPT $REMEDY $RERUN $NOT_THE_DIGEST The volume holds:$(listing). $NO_PULL"
    fi
    if [ "$(date +%s)" -ge "$deadline" ]; then
      if [ "$reason" = arriving ]; then
        die "the set for ${SET_LABEL}tester digest ${resolved} was INSTALLING when this shard arrived (${flight:-$SET_DIR}) and its .complete did not land within ${waited}s. The digest is right and was merely early, so $NOT_THE_DIGEST An install takes ~200 s on the share, so a wait that runs out means the refresh pod died mid-extract or the share stalled — read that pod's log. $REFRESH_JOB.$(refresh_verdict) The volume holds:$(listing). $NO_PULL"
      fi
      die "${SET_LABEL}tester digest ${resolved} had not reached the platform volume at '$VOLUME_ROOT' after ${waited}s — the volume's newest installed set is still core CD #${newest:-none}. $REFRESH_JOB is a 10-minute CronJob that takes ~200 s to install, so a run triggered by the seal is ahead of it by design and this shard waits; a wait that runs out means the refresh is not running, is failing, or is further behind than one period.$(refresh_verdict) $NOT_THE_DIGEST The volume holds:$(listing). $NO_PULL"
    fi
    # SMB has no inotify and the runner's mount caches attributes for 30 s (`actimeo=30`), so the
    # condition is re-READ on an interval. This is a poll of the condition, not a sleep for time.
    sleep 10
  done
  waited=$(( $(date +%s) - started_waiting ))
  if [ "$REBASED" = 1 ]; then
    echo "::notice::re-resolved to ${CALLER_SET} (core CD #${CALLER_RUN}), tester ${resolved}, after ${waited}s."
  else
  echo "::notice::${SET_LABEL}tester ${resolved} became complete on the volume after ${waited}s — the shard waited for the refresh instead of failing on a digest that was merely early."
  fi
fi
[ -f "$SET_DIR/app/mw-plugin-test.dll" ] \
  || die "'$SET_DIR/app' has no mw-plugin-test.dll — that directory is meant to be the TESTER image's /app, and $REFRESH_JOB asserts the same file before it writes .complete. A set that passed that assertion and lacks it now has been damaged on the share."
[ -f "$SET_DIR/app/mw-plugin-test.runtimeconfig.json" ] \
  || die "'$SET_DIR/app' has no mw-plugin-test.runtimeconfig.json — the CLI cannot be started without it, and compose-gate-host.sh refuses a tester directory without it. See $REFRESH_JOB."
[ -s "$SET_DIR/platform-refs/meshweaver-surface.manifest" ] \
  || die "'$SET_DIR/platform-refs' has no meshweaver-surface.manifest — that directory is meant to be the PORTAL image's /app, and a host without a manifest resolves the fallback identity no bake may be keyed to. See $REFRESH_JOB."
[ -f "$SET_DIR/platform.json" ] \
  || die "'$SET_DIR' has no platform.json — $REFRESH_JOB writes it with the set name, the core sha and both image digests, and without it this shard cannot say WHICH platform it gated against. A run whose platform cannot be named is not a reproducible gate."

set_name="$(sed -n 's/.*"set"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$SET_DIR/platform.json" | head -1)"
core_sha="$(sed -n 's/.*"sha"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$SET_DIR/platform.json" | head -1)"
portal_on_volume="$(sed -n 's/.*"portal-image-digest"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$SET_DIR/platform.json" | head -1)"
tester_on_volume="$(sed -n 's/.*"image-digest"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$SET_DIR/platform.json" | head -1)"

# 🚨 The cache directory is keyed by TESTER digest alone, although a portal-only build can advance
# the portal digest independently. The run pins both; a different VALID cached portal is a missing
# pair, not evidence that either pin is wrong. A corrupt cached digest or a tester provenance that
# disagrees with the complete marker is still RED. When platform.json records no portal digest (a
# manual bootstrap), the lane's own framework-identity assertion compares the two /app trees.
if [ -n "$PORTAL_DIGEST" ] && [ -n "$portal_on_volume" ] && [ "$PORTAL_DIGEST" != "$portal_on_volume" ]; then
  [[ "$portal_on_volume" =~ ^sha256:[0-9a-f]{64}$ ]] \
    || die "'$SET_DIR/platform.json' names an invalid portal-image-digest '$portal_on_volume' — the cache cannot establish its provenance. $REFRESH_JOB must repair it."
  [ "$tester_on_volume" = "$resolved" ] \
    || die "'$SET_DIR/platform.json' names tester image-digest '${tester_on_volume:-missing}' but the complete set is for ${resolved} — corrupt provenance. $REFRESH_JOB must repair it."
  echo "::warning title=Platform pair cache miss::the COMPLETE set for tester ${resolved} is cached with portal ${portal_on_volume}, but this run resolved portal ${PORTAL_DIGEST}. The cache key contains only the tester digest, so a portal-only rebuild leaves this run's pair absent. Pull BOTH run-pinned images by digest; never compile or test against the cached portal."
  emit mode container
  exit 0
fi
if [ -z "$portal_on_volume" ]; then
  echo "::notice::'$SET_DIR/platform.json' records no portal-image-digest (a set laid down before $REFRESH_JOB owned the install), so the caller's platform-image-digest could not be cross-checked here. The pairing is still asserted — by the framework-identity step below, which compares the two /app trees themselves."
fi

emit mode volume
emit waited "$waited"
emit dir "$SET_DIR"
emit tester_app "$SET_DIR/app"
emit portal_app "$SET_DIR/platform-refs"
emit digest "$resolved"
emit set "${set_name:-unknown}"
emit core_sha "${core_sha:-unknown}"
emit tester_digest "$resolved"
emit portal_digest "${portal_on_volume:-}"
if [ "$REBASED" = 1 ]; then
  emit rebased true
  emit rebased_from "$REBASED_FROM"
  emit rebased_to "${set_name:-unknown}"
  echo "platform RE-RESOLVED: asked for $REBASED_FROM, overtaken by a newer sealed set; gating against ${set_name:-unknown}."
else
  emit rebased false
fi
echo "platform from the volume: set ${set_name:-unknown} (core ${core_sha:-unknown}) at '$SET_DIR' — app/ $(find "$SET_DIR/app" -maxdepth 1 -name '*.dll' | wc -l | tr -d ' ') assemblies, platform-refs/ $(find "$SET_DIR/platform-refs" -maxdepth 1 -name '*.dll' | wc -l | tr -d ' ') assemblies. No registry, no daemon, no pull."
