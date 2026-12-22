#!/usr/bin/env bash
#
# copy-image-in-acr.sh <source image ref> <target image ref>
#
# Copies ONE image (a manifest or a multi-arch index) between two repositories of the SAME Azure
# registry, on the SERVER (`az acr import`), and PROVES the copy: the target is read back and must
# resolve to the source's digest.
#
# WHY NOT `docker buildx imagetools create` (MeshWeaver#9215). That is a CLIENT copy: the runner opens
# one upload session per layer and per platform, and the platforms of one index share layers. Against a
# repository the registry has not created yet, CD run 44046708351 lost such a session — `404 blob
# upload unknown to registry` — and the only cure was a person re-running the job. An import is one
# operation of the registry: no layer passes through the runner and there is no session to lose.
#
# The identity needs `Microsoft.ContainerRegistry/registries/importImage/action`, which AcrPush does
# not carry ("Container Registry Data Importer and Data Reader" does).
#
# Executed against a stub `az` by .github/scripts/test-cd-steps.py.
set -euo pipefail

SRC="${1:-}"
DST="${2:-}"
[ -n "$SRC" ] && [ -n "$DST" ] && [ $# -eq 2 ] \
  || { echo "::error::copy-image-in-acr: usage: copy-image-in-acr.sh <source image ref> <target image ref>"; exit 2; }
HOST="${SRC%%/*}"
case "$HOST" in
  *.azurecr.io) ;;
  *) echo "::error::copy-image-in-acr: $SRC is not on an Azure registry — a server-side import is an ACR operation"; exit 2 ;;
esac
[ "${DST%%/*}" = "$HOST" ] \
  || { echo "::error::copy-image-in-acr: $SRC and $DST are on two registries — use mirror-image-to-registry.sh, which copies between hosts"; exit 2; }
REGISTRY="${HOST%.azurecr.io}"

digest_of() { # <image ref> — the digest its tag names in this registry
  az acr repository show --name "$REGISTRY" --image "${1#*/}" --query digest -o tsv --only-show-errors
}

want=$(digest_of "$SRC") || want=""
case "$want" in
  sha256:*) ;;
  *) echo "::error::copy-image-in-acr: could not resolve a digest for the SOURCE $SRC (got '${want:-<nothing>}') — nothing was copied"; exit 1 ;;
esac

# By DIGEST, so the bytes imported are the ones just read even if the source tag moves in between.
# --force: a re-run over a tag an earlier attempt left behind writes it again, as `--tag` does.
src_repo="${SRC#*/}"
src_repo="${src_repo%:*}"
echo "→ importing $SRC ($want) as $DST"
az acr import --name "$REGISTRY" --source "$HOST/$src_repo@$want" --image "${DST#*/}" --force --only-show-errors

got=$(digest_of "$DST") || got=""
[ "$got" = "$want" ] \
  || { echo "::error::copy-image-in-acr: $DST resolves to '${got:-<unreadable>}' but the source $SRC is $want — the import did NOT land the same manifest"; exit 1; }
echo "verified: $DST = $want (identical to the source)"
