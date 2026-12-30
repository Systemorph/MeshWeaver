#!/usr/bin/env bash
#
# mirror-image-to-registry.sh <source image ref> <target image ref>...
#
# Copies ONE image (a manifest or a multi-arch index) from the registry it was pushed to into
# another registry, under one or more tags, and PROVES the copy: every target is read back and
# must resolve to the SAME digest as the source. This is how every image CD publishes reaches the
# fleet's own registry, cr.meshweaver.cloud (Doc/Architecture/ContainerRegistryInMemex), beside
# ACR — the same bytes, the same manifest, so a consumer pinned by digest (MW_IMAGE_DIGEST and its
# siblings, every `platform-image-digest:`) resolves the identical object on either host.
#
# `docker buildx imagetools create` with a single source and no annotations copies the descriptor
# as-is — index bytes included — mounting or re-uploading the referenced blobs across registries;
# it is the same operation `promote` has always used to mirror ACR to GHCR ("never a second
# `dotnet publish`: two independent builds of one commit are two compilations"). Credentials for
# BOTH registries come from ~/.docker/config.json — `az acr login` and registry-login.sh both
# write there.
#
# 🚨 THE READBACK IS THE VERIFICATION, and a mismatch is RED. A tag that exists on the target is
# not evidence that it names the bytes the source names (a re-marshalled index, a stale tag left
# by an earlier run, a push that half-landed) — and "verify the IMAGE, never the green tick" is the
# deployment doctrine. Fail-closed on anything that cannot be read: a digest that is not a
# `sha256:` is a failure, never an empty comparison that happens to pass.
#
# 🚨 ONE LOST CONNECTION IS NOT A VERDICT (MeshWeaver#10023). The copy and each digest read get up to
# MW_MIRROR_ATTEMPTS (3) attempts. A repeat is idempotent: the source is addressed by the digest read
# first, blobs already there are not sent again, and the readback still decides. A refusal (login,
# permission) and a digest that DIFFERS are never repeated. The admission is held
# throughout, and no copy attempt starts later than MW_MIRROR_RETRY_WINDOW_SECONDS (1800) after the
# first, half of the hour control keeps it (the digest reads after it add about a minute at most).
#
# `MW_MIRROR_FLOATING=true`, for a caller whose targets are ALL floating tags that another CD run may
# move at the same time (main-cd `promote`, phase B, MeshWeaver#10494): a target that reads back as
# another image exits 3 instead of 1, and the CALLER must then decide whose image belongs there. Every
# other failure stays 1, and without the variable a different image is 1 as well.
set -euo pipefail

SRC="${1:-}"
[ -n "$SRC" ] || { echo "::error::mirror-image-to-registry: usage: mirror-image-to-registry.sh <source image ref> <target image ref>..."; exit 2; }
shift
[ $# -ge 1 ] || { echo "::error::mirror-image-to-registry: at least one target image ref is required"; exit 2; }
command -v docker > /dev/null 2>&1 || { echo "::error::mirror-image-to-registry: docker is not on PATH"; exit 1; }

ATTEMPTS="${MW_MIRROR_ATTEMPTS:-3}"
RETRY_WAIT="${MW_MIRROR_RETRY_SECONDS:-20}"      # doubles after every failed attempt
RETRY_WINDOW="${MW_MIRROR_RETRY_WINDOW_SECONDS:-1800}"
for n in "$ATTEMPTS" "$RETRY_WAIT" "$RETRY_WINDOW"; do
  case "$n" in '' | *[!0-9]*) echo "::error::mirror-image-to-registry: MW_MIRROR_ATTEMPTS, MW_MIRROR_RETRY_SECONDS and MW_MIRROR_RETRY_WINDOW_SECONDS must be whole numbers (got '$n')"; exit 2 ;; esac
done
[ "$ATTEMPTS" -ge 1 ] || { echo "::error::mirror-image-to-registry: MW_MIRROR_ATTEMPTS must be at least 1"; exit 2; }

digest_of() { # <image ref> — the digest of the manifest (or index) the ref resolves to
  local n=1 wait="$RETRY_WAIT" got
  while :; do
    got=$(docker buildx imagetools inspect "$1" --format '{{json .Manifest.Digest}}' | tr -d '"') || got=""
    case "$got" in sha256:*) printf '%s' "$got"; return 0 ;; esac
    [ "$n" -lt "$ATTEMPTS" ] || { printf '%s' "$got"; return 1; }
    echo "digest of $1 could not be read (attempt $n of $ATTEMPTS) — reading it again in ${wait}s" >&2
    sleep "$wait"; n=$((n + 1)); wait=$((wait * 2))
  done
}

# ── Instrumentation: SIZE and RATE, one line per run ─────────────────────────────────────────
# 🚨 A copy that SLOWED DOWN and an image that GREW look identical in a duration, and a duration
# is all this lane has ever printed. #4566 measured this mirror at 7.5 → 18 min over twelve hours
# and could not tell the two apart from anything the run recorded; the answer (a rate excursion —
# the image is ~2 GiB throughout) had to be derived days later from an unrelated comment. Both
# numbers are printed here so the next excursion is a reading rather than an investigation.
#
# BEST EFFORT, deliberately: this is instrumentation, NOT the gate. The digest readback below is
# what proves the mirror, and nothing here may fail it. Every path resolves to "unknown" instead
# of erroring — a missing jq, a registry that will not serve `--raw`, an unreadable child.
stored_bytes() { # <image ref> — total stored bytes over every manifest in the index, or nothing
  (
    set +e +o pipefail
    command -v jq > /dev/null 2>&1 || exit 0
    ref="$1"
    raw=$(docker buildx imagetools inspect "$ref" --raw 2> /dev/null)
    [ -n "$raw" ] || exit 0
    # Drop a :tag or an @digest so each child can be addressed by digest in the SAME repository,
    # which is where an index's `manifests[]` entries always live.
    repo="${ref%@*}"; repo="${repo%:*}"
    total=0
    if printf '%s' "$raw" | jq -e 'has("manifests")' > /dev/null 2>&1; then
      for d in $(printf '%s' "$raw" | jq -r '.manifests[]?.digest // empty'); do
        one=$(docker buildx imagetools inspect "${repo}@${d}" --raw 2> /dev/null \
              | jq '[(.config.size // 0)] + [(.layers[]?.size // 0)] | add // 0' 2> /dev/null)
        # 🚨 One unreadable child ⇒ NO total. A partial sum would render as a smaller image and
        # read as growth in reverse — worse than "unknown", which at least abstains.
        case "$one" in '' | *[!0-9]*) exit 0 ;; esac
        total=$((total + one))
      done
    else
      total=$(printf '%s' "$raw" \
              | jq '[(.config.size // 0)] + [(.layers[]?.size // 0)] | add // 0' 2> /dev/null)
      case "$total" in '' | *[!0-9]*) exit 0 ;; esac
    fi
    [ "$total" -gt 0 ] && printf '%s' "$total"
    exit 0
  )
}

src_digest=$(digest_of "$SRC") || src_digest=""
case "$src_digest" in
  sha256:*) ;;
  *) echo "::error::mirror-image-to-registry: could not resolve a digest for the SOURCE $SRC (got '${src_digest:-<nothing>}') — is the runner logged in to its registry? Nothing was mirrored."; exit 1 ;;
esac

src_bytes=$(stored_bytes "$SRC") || src_bytes=""

# 🚨 A WRITE TO A LEASE-GOVERNED REGISTRY IS ADMITTED FIRST, OR IT DOES NOT HAPPEN (MeshWeaver#7530,
# owner decision A). `cr.meshweaver.cloud` has no lock, so its cleanup's whole safety margin is the
# registry-maintenance lease on control: this mirror asks control to admit it before the copy and
# reports completion after, so no cleanup starts while it writes and it never writes while a
# cleanup (its DELETEs or its read-only collect window) holds the lease. While the lease is held the
# admission WAITS; control unreachable, a refused signature or no secret is RED. Which hosts are
# governed is read from the record, never listed here (registry-publish-admission.sh governs).
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
governed=$(bash "$HERE/registry-publish-admission.sh" governs "$@") || exit 1
admitted=()
if [ -n "$governed" ]; then
  step="${GITHUB_JOB:-local}/mirror-$(printf '%s\n' "$SRC" "$@" | python3 -c 'import hashlib,sys; print(hashlib.sha256(sys.stdin.buffer.read()).hexdigest()[:12])')"
  complete_admissions() {
    local host
    for host in ${admitted[@]+"${admitted[@]}"}; do bash "$HERE/registry-publish-admission.sh" complete "$step" "$host" || true; done
  }
  trap complete_admissions EXIT
  for host in $governed; do
    bash "$HERE/registry-publish-admission.sh" admit "$step" "$host" || exit 1
    admitted+=("$host")
  done
fi

args=()
for target in "$@"; do args+=(--tag "$target"); done
echo "→ mirroring $SRC ($src_digest) to: $*"
started=$(date +%s)
# By digest, so that a source tag moved between two attempts cannot change what is copied.
SRC_REPO="${SRC%@*}"
case "${SRC_REPO##*/}" in *:*) SRC_REPO="${SRC_REPO%:*}" ;; esac
copy_log=$(mktemp)
attempt=1
wait="$RETRY_WAIT"
while :; do
  if docker buildx imagetools create "${args[@]}" "${SRC_REPO}@${src_digest}" 2>&1 \
      | sed -uE 's/(_state=)[^&" ]*/\1…/g' | tee "$copy_log"; then
    [ "$attempt" -eq 1 ] || echo "::warning::mirror-image-to-registry: $SRC was copied on attempt $attempt of $ATTEMPTS. The attempt before it ended with: $why"
    break
  fi
  why=$(grep -E '^ERROR:' "$copy_log" | tail -n 1) || why=""
  [ -n "$why" ] || why="docker gave no ERROR line"
  spent=$(( $(date +%s) - started ))
  # Only a login or permission answer is final. "not found" is not: a slow registry gives it for an
  # upload session that expired, and the source was already read by its digest.
  if grep -E '^ERROR:' "$copy_log" | grep -qwiE 'unauthorized|denied|forbidden'; then
    echo "::error::mirror-image-to-registry: copying $SRC to $* was REFUSED, so it is not repeated: $why"; rm -f "$copy_log"; exit 1
  fi
  if [ "$attempt" -ge "$ATTEMPTS" ]; then
    echo "::error::mirror-image-to-registry: GAVE UP copying $SRC to $* after $attempt attempt(s) in ${spent}s. The source image exists; the registry did not take it. Last error: $why"; rm -f "$copy_log"; exit 1
  fi
  if [ $((spent + wait)) -ge "$RETRY_WINDOW" ]; then
    echo "::error::mirror-image-to-registry: GAVE UP copying $SRC to $* after $attempt attempt(s) in ${spent}s: another one could outlast the maintenance admission (window ${RETRY_WINDOW}s). Last error: $why"; rm -f "$copy_log"; exit 1
  fi
  echo "::notice::mirror-image-to-registry: attempt $attempt of $ATTEMPTS failed, ${spent}s after the first one started; trying again in ${wait}s: $why"
  sleep "$wait"; attempt=$((attempt + 1)); wait=$((wait * 2))
done
rm -f "$copy_log"
elapsed=$(( $(date +%s) - started ))
# Clamp so a sub-second copy cannot divide by zero. It costs at most one second of accuracy on a
# measurement whose whole point is the difference between seven minutes and eighteen.
[ "$elapsed" -gt 0 ] || elapsed=1

if [ -n "$src_bytes" ]; then
  # MiB for the size a human compares against the last run; kB/s for the rate, because at the
  # 2 MB/s this lane has been measured at an integer MB/s rounds the whole excursion away.
  echo "::notice::mirror $SRC: $((src_bytes / 1048576)) MiB stored, copied in ${elapsed}s — \
≈$((src_bytes / elapsed / 1000)) kB/s effective (one image's stored bytes over the wall time of the copy)"
else
  echo "::notice::mirror $SRC: copied in ${elapsed}s — size unknown, so no rate can be derived"
fi

failed=0
moved=0
for target in "$@"; do
  got=$(digest_of "$target") || got=""
  if [ "$got" = "$src_digest" ]; then
    echo "verified: $target = $src_digest (identical to the source)"
  elif [ "${MW_MIRROR_FLOATING:-}" = true ] && [[ "$got" == sha256:* ]]; then
    echo "moved meanwhile: $target = $got, no longer $src_digest"
    moved=$((moved + 1))
  else
    echo "::error::mirror-image-to-registry: $target resolves to '${got:-<unreadable>}' but the source $SRC is $src_digest — the mirror did NOT land the same manifest. A digest-pinned consumer would resolve a different object on this registry than on the source; refusing to report this image as published there."
    failed=$((failed + 1))
  fi
done
[ "$failed" -eq 0 ] || exit 1
[ "$moved" -eq 0 ] || exit 3
echo "mirrored $SRC → $# target(s), digest $src_digest verified on every one"
