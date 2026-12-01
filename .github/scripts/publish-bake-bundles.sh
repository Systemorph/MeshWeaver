#!/usr/bin/env bash
# publish-bake-bundles.sh <bake-dir> <source-name> [<source-sha>] [<release-version>]
#
# Publishes a CI NodeType bake (the directory mw-plugin-test's --bake-output wrote: one
# <package>.zip per package + framework-mvid.txt + platform-surface.json) to the shared storage the portals read at boot
# (#1660 WS3). The portal side is ShippedPrebuiltBundles.SeedPublishedRoot: each pod seeds
# <PreWarm:PrebuiltBundleRoot>/<its-own-framework-identity>/**/*.zip, so the key layout here is
#
#     <base>/prebuilt-bundles/<framework-identity>/<source-name>/<bundle>.zip
#
# where <framework-identity> comes from the bake's framework-mvid.txt. 🚨 This used to say "for CI
# builds: the commit identity g<sha>", and that went stale when the surface identity landed: the
# bake host IS mw-plugin-test, which opts into the surface manifest
# (MeshWeaver.PluginTester.csproj) and therefore resolves the SURFACE identity s<hash>. g<sha> is
# now only the fallback for manifest-LESS processes (FrameworkBuildIdentity). The distinction is
# not cosmetic — s<hash> is architecture-SENSITIVE (four reference assemblies differ between the
# amd64 and arm64 variants of one image) while g<sha> is not, which is exactly what decides
# whether two architectures can publish side by side or collide. See the guard below.
# <source-name> is the
# producing repo's segment (e.g. meshweaver-content, plugins, education) so multiple independent
# producers publish without clobbering; the bundle manifests inside carry the exact source SHA.
#
# <source-sha> is the CONTENT identity — the producing repo's commit the bake was taken from
# (what the caller passed to mw-plugin-test --source-sha). The publication key is content ×
# framework: a sealed directory is skipped only when BOTH match (see the sealed-skip below). The
# portal surface is NOT part of that key: it is published per RELEASE (see THE EXACT-RELEASE SURFACE).
# Omitting it degrades the skip to framework-identity-only — correct for a producer whose content
# lives in the framework repo itself, but a NODE repo must pass it: its content changes while the
# framework identity stays put, and a framework-only skip would freeze its first publication for
# the whole framework release.
#
# ENVIRONMENT
#   BAKE_PUBLISH_TARGETS   whitespace-separated targets, each  <storage-account>/<file-share>
#                          (optionally <storage-account>/<file-share>/<base-path>). These are the
#                          Azure Files shares the portals mount (on AKS: the share behind the
#                          memex-data PVC, mounted at /data — so the portal reads
#                          /data/prebuilt-bundles/... when PreWarm__PrebuiltBundleRoot is
#                          /data/prebuilt-bundles).
#   BAKE_CONTENT_REPOSITORY  owner/name of the repository the BAKED CONTENT came from — recorded in
#                          repository.txt so an instance can attribute the seal (see the marker
#                          below). Defaults to $GITHUB_REPOSITORY, which is the LANE's repository
#                          and therefore right only when the lane bakes its own content.
#   BAKE_UPSTREAM_PUBLICATIONS
#                          optional. The sealed UPSTREAM publications this bake composed, one
#                          `<source>=<commit>@<generation>` per line, sorted (node-repo-publish-bake.yml
#                          reads them off the upstream gate's provenance). Recorded as
#                          upstream-publications.txt — THE UPSTREAM MARKER below — and part of the
#                          content key: a bake of an unchanged commit against a MOVED upstream is a
#                          different publication, not an already-published one. Empty (a root such
#                          as the platform or MeshWeaver.Plugins): no marker, the old key.
#   BAKE_PLATFORM_SET / BAKE_TESTER_REF / BAKE_PORTAL_REF
#                          optional, ALL THREE or none. The platform this bake ran on: the portal
#                          image's own MESHWEAVER_PLATFORM_VERSION and the two image references
#                          (repository@sha256:…) the lane composed. Recorded as platform-set.json —
#                          THE PLATFORM RECORD below — so a consumer gate composes its host on
#                          exactly the set the publication was sealed on (MeshWeaver#7337).
#   BAKE_PUBLICATION_DIR   optional. When set, and ONLY after every target above is published (or
#                          was already), the EXACT publication — every file of the upload plan,
#                          byte-for-byte, then `_complete` LAST — is written into this directory
#                          (replaced wholesale). It is what the registry publisher
#                          (push-bundle-publication.sh) pushes to cr.meshweaver.cloud as the OCI
#                          index for this source × identity (Doc/Architecture/
#                          PluginBundlesInTheRegistry): the shares and the registry receive ONE
#                          set, never two assemblies of "the same" publication. Nothing is written
#                          when a target failed — a publication that reached one target and not
#                          another is unsealed, and the registry must not seal what the shares did
#                          not.
#
# AUTH: `az login` must already have happened (the CD jobs use OIDC). Data-plane access uses
# --auth-mode login with --backup-intent, which requires the identity to hold the
# "Storage File Data Privileged Contributor" role on the target storage accounts. The bulk
# phases — every upload of a publication, and every read-back before the seal — run through
# publish-bake-files.py beside this file, ONE process per phase per target on the Azure SDK with
# the SAME CLI identity (AzureCliCredential + token_intent=backup); see THE BULK PHASES below.
# The remaining `az` calls are the handful of per-target decisions (does the sentinel exist, what
# does the marker say) and the rarely-taken paths (unseal, release marker, architecture backfill).
#
# <release-version> is the PLATFORM VERSION this publication belongs to (main-cd passes the
# promoted `memex-portal-ai:<version>`; node repos pass nothing — they do not define a platform
# release). When given, the script also records the version → framework-identity mapping at
#
#     <base>/prebuilt-bundles/_releases/<release-version>
#
# 🚨 That marker is the ONLY way anything outside the image can learn a release's framework
# identity: the identity is a property of the BINARIES (#1725), resolved by the image itself, so it
# cannot be computed from a tag or a commit. The release gates (#1754 deployment, #1755 build) read
# it to answer "is every deployed package available for the release we are about to roll to"; a
# missing marker therefore means one precise thing — that release published no platform content
# bake — and both gates HOLD on it rather than guessing (fail safe).
#
# 🚨 The marker is written on EVERY run, deliberately OUTSIDE the already-sealed skip below. The
# skip keys on content × framework, and the API-surface identity is breaking-change-keyed, so an
# ordinary release re-resolves the SAME identity and skips the upload — if the marker rode along
# with the bundles, the second and every later release of a surface generation would have no marker
# at all and every environment would be held forever on a release that is in fact perfectly fine.
#
# Loud by design: a missing/empty target list, identity file, or bundle set FAILS — a publish
# step that silently ships nothing is exactly the regression (#1347 → #1660) this lane fixes.
set -euo pipefail

USAGE="usage: publish-bake-bundles.sh <bake-dir> <source-name> [<source-sha>] [<release-version>]"
BAKE_DIR="${1:?$USAGE}"
SOURCE="${2:?$USAGE}"
SOURCE_SHA="${3:-}"
RELEASE_VERSION="${4:-}"

# Whitespace-only counts as unset: `for target in $BAKE_PUBLISH_TARGETS` would iterate zero
# times and the script would report success having published nowhere — the silent-nothing
# outcome this script exists to make impossible.
if [ -z "${BAKE_PUBLISH_TARGETS:-}" ] || ! grep -q '[^[:space:]]' <<<"${BAKE_PUBLISH_TARGETS:-}"; then
  echo "::error::BAKE_PUBLISH_TARGETS is not set (or holds no targets) — provision the repo variable with the portals' storage targets (<account>/<share>[/<base-path>], whitespace-separated). The CI bake cannot reach any portal without it."
  exit 1
fi

IDENTITY_FILE="$BAKE_DIR/framework-mvid.txt"
if [ ! -s "$IDENTITY_FILE" ]; then
  echo "::error::$IDENTITY_FILE is missing or empty — the bake carries no framework identity, so nothing can adopt it."
  exit 1
fi
IDENTITY="$(tr -d '[:space:]' < "$IDENTITY_FILE")"

# 🚨 ARCHITECTURE IS PART OF THE COMPATIBILITY CLAIM, and the identity does not always carry it.
# FrameworkBuildIdentity resolves surface identity (s<hash>) -> stamped commit identity (g<sha>)
# -> MVID set. The FIRST is architecture-sensitive: four reference assemblies genuinely differ
# between the amd64 and arm64 variants of one multi-arch image, so the two resolve different
# s<hash> values and cannot collide. The SECOND is NOT: g<sha> is the same string for every CI
# build of a commit, whatever it was built on.
#
# So the moment a second architecture publishes, a g<sha> lane has two producers writing ONE
# directory, and both outcomes are silent and wrong: same source commit => the sealed-skip below
# fires and the second architecture NEVER publishes while its pods adopt the first one's bytes;
# different source => it unseals and OVERWRITES. Adopting bytes from an identity you did not
# resolve is the exact shape CiContentBake.md forbids ("never publish a bake under several
# identities, never let a pod scan for a nearest one") and it surfaces as a TypeLoadException
# inside a collectible ALC at activation — no overlay, no compile error, nothing to grep.
#
# Recording it makes the collision DETECTABLE, and the guard below makes it LOUD.
BAKE_ARCHITECTURE="${BAKE_ARCHITECTURE:-linux-x64}"
case "$BAKE_ARCHITECTURE" in
  linux-x64|linux-arm64) ;;
  *)
    echo "::error::BAKE_ARCHITECTURE='$BAKE_ARCHITECTURE' is not a known architecture (linux-x64|linux-arm64). It keys a compatibility claim, so an unrecognised value must never be published."
    exit 1 ;;
esac
# -s passes a whitespace-only file; an empty identity would silently publish under
# 'prebuilt-bundles//<source>' — a directory no pod's identity ever resolves to.
if [ -z "$IDENTITY" ]; then
  echo "::error::$IDENTITY_FILE holds only whitespace — the bake carries no framework identity, so nothing can adopt it."
  exit 1
fi

shopt -s nullglob
BUNDLES=("$BAKE_DIR"/*.zip)
if [ "${#BUNDLES[@]}" -eq 0 ]; then
  echo "::error::no bundle zips under $BAKE_DIR — a bake that produced nothing must not reach the publish step."
  exit 1
fi

# The completeness sentinel (must match ShippedPrebuiltBundles.CompletionSentinelFileName): its
# PRESENCE means "every bundle of this publication landed", because it is uploaded strictly LAST.
# Its content lists the bundle set, so the reader can detect a listed-but-missing bundle too.
#
# 🚨 The local copy lives in a temp DIRECTORY under its REAL name. That used to be forced by the
# CLI: `az storage file upload` silently treats an EXTENSIONLESS --path as a directory and appends
# the source basename — so uploading a mktemp file to "$dest/_complete" actually attempts
# "$dest/_complete/tmp.XXXX" and fails `ParentNotFound` every time, while every ".zip" beside it
# lands fine. Verified live against the portals' Azure Files share 2026-08-17; with the naive
# shape the seal step can never succeed and every publication stays torn (unreadable to portals)
# forever. The publication's files and the sentinel now go through the SDK helper, which
# addresses the exact path and has no such rule — but the two `az` uploads that remain (the
# release marker and the architecture backfill) still pass the DIRECTORY as --path for this
# reason, and the real-name convention is kept for all of them so no reader has to know which
# uploader a file took.
SENTINEL="_complete"

# ══════════════════════ THE PUBLICATION LAYOUT SELECTOR (MeshWeaver#3461) ══════════════════════
#
#   flat        the historical layout: <identity>/<source>/ IS the publication, replaced IN PLACE.
#   generation  each publication gets its OWN directory <identity>/<source>/<publication token>/,
#               and a one-line `_current` pointer — moved as soon as that directory is SEALED —
#               says which one applies. Once the pointer is moved and read back, the prefix's old
#               FLAT copy is disposed of, its `_complete` first (#3461 phase 5, `dispose_flat_copy`).
#
# 🚨 THE FLEET'S DEFAULT IS `generation`, AND IT IS SET BY THE LANE, NOT HERE. `node-repo-publish-
# bake.yml`'s `publication-layout` input defaults to `generation` (#3461 phase 4) and is always
# passed through to `BAKE_PUBLICATION_LAYOUT`, so no lane run ever reaches the fallback below.
# The fallback stays `flat` on purpose: it is the DIRECT-INVOCATION default — the overlap harness
# and a manual run — and the conservative value is the right one for an invocation that named no
# layout at all. Reading this line as "the fleet publishes flat" is the mistake it used to invite.
#
# The half-migration this used to guard against — a NEW writer and an OLD writer on one prefix, the
# new one moving the pointer while the old one replaces the flat copy in place and never touches it,
# so a pointer-following reader keeps serving its generation and never sees the old writer's NEWER
# publication — is now UNREACHABLE rather than forbidden: the layout belongs to the PREFIX (#4249,
# `pointer_moved_past_us` and the `$PUBLICATION_LAYOUT=generation` assignment below), so a flat
# caller that resolves a live `_current` publishes a generation anyway and says so. `plugins` is the
# only prefix with two producers (core CD's `plugins-bake` and the MeshWeaver.Plugins satellite's own
# `publish-bake`); every other prefix has one, and the lane default is what flips it.
#
# 🚨 WHY A POINTER AND NOT AN ATOMIC DIRECTORY RENAME, measured rather than assumed. The obvious
# design — stage the publication, then rename it over the live one — is NOT AVAILABLE on this store
# through this client. Measured against azure-cli 2.90.0 (the version the read-back query above was
# measured against): `az storage file` offers copy / hard-link / metadata / symbolic-link / delete /
# delete-batch / download / download-batch / exists / generate-sas / list / resize / show / update /
# upload / upload-batch / url — and NO `rename`; `az storage directory` offers create / delete /
# exists / list / show — no `rename`, and its `delete` is documented "Delete the specified EMPTY
# directory". There is no `lease` command under either group either (the SDK the helper runs on has
# one, and since MeshWeaver#6877 it SERIALISES publishers of a prefix — see `publish_to_target` —
# but a lease orders writers, it does not make a multi-file replace atomic for READERS). Even in the REST API, where `Rename Directory` exists (2021-04-10), a
# rename cannot REPLACE an existing directory — the swap would be rename-away plus rename-in, two
# operations with a gap in which the live path does not exist at all. So the smallest write this
# store actually offers is one small FILE, and that is what the pointer is.
#
# 🚨 The pointer write is not atomic either (`az storage file upload` is create-then-put-range, so a
# reader can catch it empty or short) — but it CANNOT PRODUCE A MIX. Every unusable pointer resolves
# to the source directory: absent, blank, unreadable, not a single path segment, or naming a
# directory that is not there. So the worst case degrades to the generation that applied a moment
# ago, never to a set no publisher produced. That is the whole trade, and it is why this is a
# different thing from a shorter version of the same window.
#
# Doc/Architecture/SealedPublicationGenerations carries the phases, the reader contract and what
# each phase does and does not close. 🚨 Phase 5 is what closed the last in-place window: a
# generation publication no longer REWRITES the flat compatibility copy at all (which was unsealed,
# rewritten and re-sealed in place, and raced), it DISPOSES of it — see `dispose_flat_copy`, and
# why "merely stop refreshing it" would have been the wrong phase 5.
PUBLICATION_LAYOUT="${BAKE_PUBLICATION_LAYOUT:-flat}"
case "$PUBLICATION_LAYOUT" in
  flat|generation) ;;
  *)
    echo "::error::BAKE_PUBLICATION_LAYOUT='$PUBLICATION_LAYOUT' is not a known publication layout (flat|generation). It decides where a publication is written and which directory every reader resolves, so an unrecognised value must never be published under."
    exit 1 ;;
esac

# The publication POINTER (must match ShippedPrebuiltBundles.PublicationPointerFileName): one line
# naming the SUBDIRECTORY of a source directory that holds the publication which currently applies.
# Leading underscore so it can never collide with a publication token.
POINTER="_current"

SENTINEL_LOCAL_DIR=$(mktemp -d)
trap 'rm -rf "$SENTINEL_LOCAL_DIR"' EXIT
SENTINEL_LOCAL="$SENTINEL_LOCAL_DIR/$SENTINEL"
for zip in "${BUNDLES[@]}"; do basename "$zip"; done | sort > "$SENTINEL_LOCAL"
# 🚨 THE MODULE SET (MeshWeaver#2698). A publication is sealed against the exact module bytes its
# bake composed; a consumer pinned to this identity must compose THOSE, not the registry's
# package endpoint (which serves the module's own lane's last build under an unmoved version). So
# the composed bundles travel with the publication under modules/, listed in modules/_index —
# written before the top-level sentinel, so "sealed" implies "module set present". A bake dir
# with no modules/ composed nothing and seals an EMPTY index: a reader can then tell "nothing
# composed" from "predates module sealing" (no index at all), and the latter is republished.
MODULES_DIR_NAME="modules"
MODULES_INDEX="_index"
MODULES=("$BAKE_DIR/$MODULES_DIR_NAME"/*.module.nupkg)
# 🚨 A workflow that COMPOSED modules must have STAGED them. EXT_MODULES_DIR is exported by the
# reusable bake's assemble step (before and after #2707 alike); an empty staging dir beside it
# means the CALLING WORKFLOW predates module sealing while this script does not — a version skew
# (the workflow pinned by `uses:`, the script fetched at platform-ref). Plugins run 33284306805
# (2026-08-30) sealed exactly that: an EMPTY set that the new contract reads as "composed nothing",
# so every consumer was told the seal carries no AI. RED, naming the pin to bump — never a seal
# that claims completeness for bytes it did not carry.
if [ -n "${EXT_MODULES_DIR:-}" ] && [ "${#MODULES[@]}" -eq 0 ]; then
  # 🚨 One legitimate empty set (MeshWeaver#3732): a workflow that knows the own/upstream split
  # says so explicitly — SEAL_MODULES_OWN=0 means every module it composed was an UPSTREAM's,
  # taken from that upstream's sealed publication for the compile surface and deliberately NOT
  # re-sealed here (the upstream's own seal carries it; a downstream copy is how one identity ends
  # up holding two builds of one assembly). A workflow that does not export the count is the old
  # skew, and stays refused.
  if [ "${SEAL_MODULES_OWN:-}" = "0" ]; then
    echo "module set: composed ${EXT_MODULES_UPSTREAM:-?} upstream module cop(y/ies) for the compile surface ($(ls "$EXT_MODULES_DIR" 2>/dev/null | tr '\n' ' ')) and owns none — sealing an EMPTY modules/_index by design (MeshWeaver#3732); the upstream's own publication carries those modules."
  else
    echo "::error::this bake composed external modules ($(ls "$EXT_MODULES_DIR" 2>/dev/null | tr '\n' ' ')) but staged none under $BAKE_DIR/$MODULES_DIR_NAME/ — the calling workflow predates module sealing (MeshWeaver#2707) while this script does not. Bump the caller's node-repo-publish-bake.yml pin to a core commit at or after 4584ca3c5. Refusing to seal an empty module set that would claim completeness."
    exit 1
  fi
fi
MODULES_INDEX_LOCAL="$SENTINEL_LOCAL_DIR/$MODULES_INDEX"
: > "$MODULES_INDEX_LOCAL"
for m in ${MODULES[@]+"${MODULES[@]}"}; do basename "$m"; done | sort > "$MODULES_INDEX_LOCAL"

# The CONTENT identity marker: which source commit this publication was baked from. It is NOT
# part of the reader's contract (SeedPublishedRoot seeds only what the sentinel lists; extra
# files are ignored) — it exists solely so the sealed-skip below can compare content, not just
# framework identity. Written BEFORE the sentinel, so a sealed directory always carries a
# consistent marker.
SOURCE_MARKER="source-commit.txt"
SOURCE_MARKER_LOCAL="$SENTINEL_LOCAL_DIR/$SOURCE_MARKER"
printf '%s\n' "${SOURCE_SHA:-unknown}" > "$SOURCE_MARKER_LOCAL"

# The ARCHITECTURE marker — same contract as the content marker: not part of the reader's
# contract (SeedPublishedRoot seeds only what the sentinel lists), written BEFORE the sentinel so
# a sealed directory always carries one, and read by the cross-architecture guard below.
# The PRODUCING REPOSITORY marker (MeshWeaver.Plugins#1430) — same contract as the content marker:
# not part of the reader's contract, written BEFORE the sentinel. It is what lets an instance
# attribute a sealed source to the repository whose green builds it receives, so its sync sources
# advance only to the commit sealed for its own identity (SealedPublicationIndex / SealedSyncGate
# in core). A local run records nothing rather than a guess; the gate attributes such a seal by
# commit instead. Planned BEFORE architecture.txt, which stays the LAST entry of the upload plan
# — the overlap harness runs the plan with a pool of 1 and hooks its second publisher onto that
# file.
#
# 🚨 It is the CONTENT repository, NEVER $GITHUB_REPOSITORY (MeshWeaver#3583). The two differ in
# exactly the case the marker exists for: core CD's `plugins-bake` bakes MeshWeaver.Plugins content
# from a run whose $GITHUB_REPOSITORY is Systemorph/MeshWeaver, so the lane's own name stamped a
# `plugins` seal as the PLATFORM's. SealedSyncGate.BelongsTo takes the marker branch whenever it is
# non-empty and never falls back to commit attribution, so a Plugins green build then found no seal
# attributable to Plugins, `mine` was empty, and the gate returned Go — inert for the one repository
# it was written for, while the satellite's own publish-bake stamped the SAME prefix correctly. The
# same trap one field over from the content sha, which node-repo-publish-bake.yml already warns
# about ("The CONTENT commit, not $GITHUB_SHA. They differ exactly when content-repository is set").
#
# The fallback to $GITHUB_REPOSITORY is correct ONLY for a lane baking its OWN repository's content
# — which is every node repo and core's `meshweaver-content` bake. Both live callers now pass the
# value explicitly, so nothing in the fleet relies on the fallback; it is here for an older
# workflow copy that has not been re-pinned yet, where the lane's own name is the best available
# answer and was the whole answer before this variable existed.
REPO_MARKER="repository.txt"
REPO_MARKER_LOCAL="$SENTINEL_LOCAL_DIR/$REPO_MARKER"
printf '%s\n' "${BAKE_CONTENT_REPOSITORY:-${GITHUB_REPOSITORY:-}}" > "$REPO_MARKER_LOCAL"

ARCH_MARKER="architecture.txt"
ARCH_MARKER_LOCAL="$SENTINEL_LOCAL_DIR/$ARCH_MARKER"
printf '%s\n' "$BAKE_ARCHITECTURE" > "$ARCH_MARKER_LOCAL"

# 🚨 THE UPSTREAM MARKER — `upstream-publications.txt`: which sealed upstream publications this bake
# COMPOSED (`<source>=<commit>@<generation>`, one per line, sorted). Same contract as the content
# marker: not part of the reader's contract, written BEFORE the sentinel, compared by the sealed-skip.
# It exists because the content key used to be the OWN commit alone, and a downstream's types compile
# the upstream's SOURCE (`shared=@Process/Source` and the like) — so its bundles' source fingerprints
# move when the upstream moves, while its own commit does not. Measured 2026-11-30/12-01 on
# MeshWeaver.Reinsurance 25e0d4323c: the publication sealed at 14:30Z was baked against the Plugins
# publication of 3076f5d40 (Process 4.11); five later wakes (meshweaver-upstream-published and the
# daily poll) re-baked against Process 4.13 and each was told "already published; skipping", so
# plugins/reinsurance:c004e001 kept bytes whose fingerprints no instance holding Process 4.13 can
# adopt (PrebuiltAssemblySeeder DECLINED them) — the wake whose whole purpose is the rebake was a
# no-op. A root (no upstreams) writes no marker and keys exactly as before.
UPSTREAM_MARKER="upstream-publications.txt"
UPSTREAM_MARKER_LOCAL="$SENTINEL_LOCAL_DIR/$UPSTREAM_MARKER"
UPSTREAM_KEY=$(printf '%s\n' "${BAKE_UPSTREAM_PUBLICATIONS:-}" | sed 's/[[:space:]]*$//; /^$/d' | LC_ALL=C sort -u)
if [ -n "$UPSTREAM_KEY" ]; then
  HAS_UPSTREAMS=true
  printf '%s\n' "$UPSTREAM_KEY" > "$UPSTREAM_MARKER_LOCAL"
  echo "upstream key: this bake composed $(printf '%s\n' "$UPSTREAM_KEY" | tr '\n' ' ')"
else
  HAS_UPSTREAMS=false
fi

# 🚨 THE PLATFORM SURFACE (MeshWeaver#3651) — `platform-surface.json`, written by the bake beside
# framework-mvid.txt (BakeOutput.PlatformSurfaceFile; the name is ModulePlatformSurface.PublishedFileName
# and PublishedBundleCatalogue.PlatformSurfaceFileName reads it back): the assemblies the platform
# carries and the full type names each exports. The bake runs INSIDE the platform image, so it is
# the one process that can say what that platform has; the release gate reads this document to
# link an instance's LANDED module generation against the target — "would this module load there"
# — which is the ONLY thing that holds a platform roll since #3651. A missing content bake no
# longer holds (the instance compiles at boot, as every PR of that content already proved green),
# and a declared floor never did anything a string could get right.
#
# Published beside _complete like the other markers — not part of the seeder's contract (it seeds
# what the sentinel lists), written BEFORE the sentinel so a sealed directory always carries a
# consistent one, and verified by the postcondition below like every other file.
#
# 🚨 OPTIONAL, and loudly so. A bake taken with an image that predates #3651 writes none, and the
# gate's answer for such a publication is "Indeterminate for the link check" — REPORTED on the
# verdict, neither clearance nor a hold (the boot-time probe and the keep-the-previous-generation
# fallback are the safety net). So its absence is a ::warning:: naming what the gate will not be
# able to measure, never a refusal to publish: refusing here would hold every satellite on an older
# tester pin from publishing at all, which is a worse outage than an unmeasured link. It is NOT a
# skip-trapdoor — nothing is skipped, and the consumer names the absence on every verdict.
SURFACE_FILE="platform-surface.json"
SURFACE_LOCAL="$BAKE_DIR/$SURFACE_FILE"
if [ -s "$SURFACE_LOCAL" ]; then
  HAS_SURFACE=true
else
  HAS_SURFACE=false
  echo "::warning::$BAKE_DIR carries no $SURFACE_FILE — the bake was taken with a platform image that predates MeshWeaver#3651, so the release gate cannot link a landed module against this identity and reports every such module as 'could not be determined' (reported, not a hold). Move the bake image forward to publish the surface."
fi

# ══════════════════════ THE PER-PACKAGE LISTING (MeshWeaver.Plugins#3507) ══════════════════════
# `sealed-packages.json`, written into the bake directory by seal-packages.py: per package, the
# build this publication seals — bundle, the commit it was baked from, version, requires, and
# whether it was CARRIED from an earlier publication because the package waits. A marker like the
# others: written before the sentinel, verified by the postcondition, compared byte-for-byte by the
# convergence verdict (two bakes of one commit with one withheld set write identical listings).
# OPTIONAL: a lane at a ref that predates it writes none, and every reader then takes the old
# single-commit reading — `source-commit.txt` for every bundle `_complete` lists.
PACKAGES_FILE="sealed-packages.json"
PACKAGES_LOCAL="$BAKE_DIR/$PACKAGES_FILE"
if [ -s "$PACKAGES_LOCAL" ]; then
  HAS_PACKAGES=true
  if ! python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); assert isinstance(d.get("packages"), list) and d["packages"]' "$PACKAGES_LOCAL" 2>/dev/null; then
    echo "::error::$PACKAGES_LOCAL is not a per-package listing (a JSON object with a non-empty 'packages' list) — refusing to seal a listing every reader would have to reject."
    exit 1
  fi
else
  HAS_PACKAGES=false
fi

# ══════════════════════ THE PLATFORM RECORD (MeshWeaver#7337) ══════════════════════
# `platform-set.json`: the platform set this publication was sealed on — the set name (the portal
# image's own MESHWEAVER_PLATFORM_VERSION, the version every bundle's `producerPlatformVersion`
# floor is checked against before this script runs) and the TWO image digests the bake composed,
# plus the framework identity it was keyed to. A consumer gate reads it FIRST and composes its host
# on exactly that set, so the seed and the host are one set identity by construction: a gate that
# resolved its platform independently of the seed lost the race whenever this lane resealed on a
# newer set between the gate's preflight and its seed fetch, and every bundle was DECLINED
# ("its platform floor … is NEWER than the running platform"). Doc/Architecture/PublicationNamesItsPlatform.
#
# It describes the BYTES, so it is written only when bytes are: inside the publication, before the
# sentinel, verified by the postcondition like every other file. The sealed-skip leaves the
# incumbent's record in place, which is still the record of the incumbent's bytes. It is NOT a
# content marker (MARKER_RELS): two bakes of one commit on two platforms are two publications, and
# the convergence verdict below treats it as part of the payload it compares by owner, not by bytes.
#
# 🚨 OPTIONAL, like sealed-packages.json: a lane at a ref that predates it passes none, and every
# consumer then names the absence ("predates the platform record") and keeps its own platform. A
# PARTIAL record — some of the three values and not the others, a digest that is not sha256, a set
# name that is not a platform version — is refused: a record a consumer would compose a host on
# must never be a guess.
PLATFORM_RECORD_FILE="platform-set.json"
PLATFORM_RECORD_LOCAL="$SENTINEL_LOCAL_DIR/$PLATFORM_RECORD_FILE"
HAS_PLATFORM_RECORD=false
if [ -n "${BAKE_PLATFORM_SET:-}${BAKE_TESTER_REF:-}${BAKE_PORTAL_REF:-}" ]; then
  if python3 - "$PLATFORM_RECORD_LOCAL" "$IDENTITY" <<'PLATFORM_RECORD_PY'
import json, os, re, sys
out, identity = sys.argv[1], sys.argv[2]
values = {k: os.environ.get(k, "").strip() for k in ("BAKE_PLATFORM_SET", "BAKE_TESTER_REF", "BAKE_PORTAL_REF")}
missing = [k for k, v in values.items() if not v]
if missing:
    sys.exit(f"::error::the platform record is PARTIAL — {', '.join(missing)} empty beside the others. "
             "A consumer composes its host on this record, so it is all three or none.")
version = values["BAKE_PLATFORM_SET"]
if not re.fullmatch(r"\d+\.\d+\.\d+(-([0-9A-Za-z]+\.)?(ci|edge)\.\d+)?", version):
    sys.exit(f"::error::BAKE_PLATFORM_SET '{version}' is not a platform version (X.Y.Z, X.Y.Z-ci.N, X.Y.Z-edge.N).")
digests = {}
for key, name in (("BAKE_TESTER_REF", "testerDigest"), ("BAKE_PORTAL_REF", "portalDigest")):
    ref = values[key]
    digest = ref.rsplit("@", 1)[1] if "@" in ref else ref
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
        # A TAG-followed bake (allow-unpinned, a released-version ref) is a real lane shape, so it
        # is not refused — but a record naming a tag would let a consumer compose a different
        # build than the one these bytes were baked on, so none is written, and that is SAID.
        print(f"::warning::{key} '{ref}' carries no sha256 digest — no platform record is written "
              "for this publication (a record naming a TAG could compose another build); consumers "
              "keep resolving their own platform for it (MeshWeaver#7337).")
        sys.exit(3)
    digests[name] = digest
record = {"set": version, **digests, "identity": identity}
with open(out, "w", encoding="utf-8") as handle:
    json.dump(record, handle, sort_keys=True, separators=(",", ":"))
    handle.write("\n")
PLATFORM_RECORD_PY
  then
    record_rc=0
  else
    record_rc=$?
  fi
  case "$record_rc" in
    0) HAS_PLATFORM_RECORD=true
       echo "platform record: $(cat "$PLATFORM_RECORD_LOCAL")" ;;
    3) rm -f "$PLATFORM_RECORD_LOCAL" ;;   # a tag-followed bake: warned above, no record
    *) exit 1 ;;
  esac
else
  echo "::notice::no platform record (BAKE_PLATFORM_SET / BAKE_TESTER_REF / BAKE_PORTAL_REF unset) — the calling lane predates MeshWeaver#7337, so consumers of this publication cannot take their platform from it and keep resolving their own."
fi

# ══════════════════════ THE TWO-WRITER POSTCONDITION (MeshWeaver#3461) ══════════════════════
#
# 🚨 `<identity>/plugins` HAS SEVERAL WRITERS. Core CD's `plugins-bake` job publishes `bake-source:
# plugins` at `gate.outputs.plugins_sha`, and the MeshWeaver.Plugins satellite's own `publish-bake`
# publishes the same source at its own head. Both call this script; both write one prefix. They
# resolve the SAME framework identity whenever the core surface has not changed between core's tip
# and the satellite's `MW_PLATFORM_REF` pin — which is the ordinary case, because the identity is
# breaking-change-keyed by construction.
#
# Measured on 2026-09-06 (25 core-CD publish jobs, 19 satellite ones): core CD wrote 20 distinct
# identities, the satellite 2, and BOTH of the satellite's were also written by core CD — each time
# the satellite unsealed core's publication and republished it from a different source sha
# (`sf09fa2c9…`: 3e81b03960 → 9717e13e49; `sa55f8190…`: bbb893d673 → 88f1d44a19). Closest
# cross-lane approach 24 minutes; no strict cross-lane time overlap in that window.
#
# 🚨 AND THE SAME LANE OVERLAPS WITH ITSELF, more often than the two lanes overlap with each other.
# The same measurement found FOUR same-identity window overlaps inside the satellite's own CI on
# that one day — three concurrent bakes on `sa55f8190…` at 08:03Z, two of which sealed 24 minutes
# apart — against zero cross-lane ones. That is why "give the prefix a single owner" does not
# close this: the single owner races itself. The postcondition below is publisher-agnostic on
# purpose; it asks "are these MY bytes", never "which repo is the other one".
#
# Everything below `publish_one_target` is single-writer-safe and nothing more. Interleave two runs
# on one prefix and the sealed-skip's answer is stale for whichever loses the race: both unseal,
# both upload, and the last to write `_complete` seals a sentinel over a directory holding SOME OF
# EACH one's bytes. That is one seal with one generation — self-consistent to every consumer, and
# wrong. #3460's read-side generation cannot see it (there is nothing stale to refuse), the boot
# seeder cannot see it (the sentinel is present and every listed bundle exists), and the first
# symptom is `dependency record mismatch — built against mvid:…, live is mvid:…` on a portal that
# renders nothing.
#
# 🚨 A CLAIM TOKEN CANNOT FIX THIS, and it is the obvious thing to reach for. "Stamp a per-run
# marker before unsealing, re-read it before sealing" is check-then-act on ONE MUTABLE CELL, and
# the cell has the wrong asymmetry: if A stamps after B, A re-reads its OWN stamp and seals
# happily over B's bytes. The loser detects the winner; the WINNER detects nothing. There is no
# arrangement of a single marker that fixes that, because the marker records who wrote LAST, not
# whose bytes are on the shelf.
#
# So the postcondition is asserted on THE BYTES, which is what "a mix" actually means. Every file
# this run uploads carries two metadata values:
#
#     digest       the SHA-256 of the exact local bytes uploaded
#     publication  a token unique to this run (and the run that wrote it, by name)
#
# and `verify_publication` re-reads all of them immediately before the seal. A foreign publisher
# that overwrote ANY file leaves ITS digest there, so:
#
#   * every file's digest matches ⇒ the sealed set is byte-for-byte what this run uploaded. Not a
#     mix, by definition — there is nothing else it could be.
#   * any file's digest differs   ⇒ REFUSE TO SEAL. The directory stays sentinel-less, which is the
#     state every reader already skips, and `publication` NAMES the run that overwrote it.
#
# This is symmetric, which the claim token is not: in a genuine overlap BOTH runs find foreign
# bytes and BOTH refuse, so no mix is ever sealed. It needs no coordination between the lanes, no
# lease, no lock, and no staleness heuristic that could deadlock the prefix behind a cancelled run.
# (Since MeshWeaver#6877 publishers DO take a per-prefix lease first — so two current publishers no
# longer interleave at all — and this postcondition stays as the guard against any writer that does
# not: a satellite whose scripts ref predates the lease, or a lease recovered as abandoned.)
#
# 🚨 What it does NOT close, stated so the next session does not re-derive it: the interval between
# the last verification read and the `_complete` upload. A publisher that overwrites a file inside
# that one-upload window still lands under this run's seal. The window shrinks from the whole
# ~90-second publication to a single file upload, and it is why #3461 stays open for the layout
# question (a generation directory plus an atomic pointer swap, which removes republication in
# place entirely). The refusal below is a postcondition, not mutual exclusion.
#
# 🚨 THAT LAYOUT IS DESIGNED AND ITS READER HALF IS LANDED — do not re-derive it either:
# Doc/Architecture/SealedPublicationGenerations. Each publication goes into its OWN directory named
# by $PUBLICATION (already unique per run, already a legal bare name), and a one-line `_current`
# pointer is moved once that directory is sealed and never before it; disjoint directories mean two
# publishers cannot interleave at all, so a mix
# stops being detectable and becomes unrepresentable. Every READER now resolves that pointer and
# falls back to this flat layout when there is none (ShippedPrebuiltBundles.PublicationDirectoryOf),
# so the reader side is already deployed and inert.
#
# 🚨 THE HALF-MIGRATION THAT USED TO BE AN ORDERING RULE IS NOW UNREACHABLE. A new writer and an old
# writer on one prefix was the state to avoid: the new one moves the pointer; the old one replaces
# the flat copy in place and never touches it — so a pointer-following reader keeps serving its
# generation and never sees the old writer's NEWER publication. A stale serve, silent, with nothing
# red anywhere. #4249 made the layout belong to the PREFIX rather than to the caller, so a flat
# caller that resolves a live `_current` publishes a generation too, and the state cannot be entered
# from this file. (bake-scope.sh and carry-forward-bundles.sh are fetched at the SAME platform-ref as
# this file, so those three move together and no pin can carry half of it.)
#
# 🚨 "PAST THE READER PHASE" WAS NEVER THE PRECONDITION — measured 2026-09-07, and this comment used
# to say it was. The reader phase (a4109d422) changed `src/` and documentation only; a producer whose
# `platform-ref` moves past it runs THIS FILE byte-identically, so that condition can be satisfied
# fleet-wide without moving the migration one step. What a producer must be past is the WRITER
# commit. That is why the writer landed behind a per-caller `publication-layout` selector, and why
# the selector's LANE default is now `generation` (#3461 phase 4): the residual precondition — that
# every producer of a prefix RUNS a publisher carrying #4249 — was measured on 2026-09-14 across all
# six node repos, every one of which floats at `@main` with `scripts-ref: main`, so no pinned
# publisher and no pinned reader of these prefixes exists in the fleet.
# Doc/Architecture/SealedPublicationGenerations carries the table and the ordered phases.
#
# Cost: every published file is read back per target, at seal time — deliberately paid in full:
# verifying a SAMPLE would be a guard that passes on the files nobody overwrote. What changed on
# 2026-09-08 is HOW it is paid — see THE BULK PHASES just below. It used to be one `az storage
# file show` process per file (~1–3 s each, 46 per target, on top of 46 upload processes), which
# made this step 5–10 minutes of a bake whose compile is ~7; it is now one process per phase.
sha256_of() { # <file> — hex digest, portable across the CI runner and a developer's macOS
  if command -v sha256sum > /dev/null 2>&1; then
    sha256sum "$1" | awk '{print $1}'
  else
    shasum -a 256 "$1" | awk '{print $1}'
  fi
}

# ═══════════════════════════════ THE BULK PHASES (2026-09-08) ═══════════════════════════════
#
# Maintainer directive, after asking why the bake queue runs so slowly: "how many are there? this
# must be one bulk query ==> optimize this to one bulk query". Measured: a 46-file publication was
# 46 `az storage file upload` launches and 46 `az storage file show` launches PER TARGET — 184 CLI
# processes for two targets, 1–3 s each, so this step took 5–10 minutes of a bake whose compile is
# ~7 minutes. Each launch paid the CLI's start-up, a fresh token lookup and a new connection for
# ONE request.
#
# publish-bake-files.py (beside this file, fetched at the same platform-ref) now does each phase
# in ONE process per target on the Azure SDK: `upload` pushes every file of the plan through a
# bounded thread pool with the two metadata stamps, and `verify` lists the destination ONCE and
# reads every manifest file's properties in the same process over one connection pool, printing
# one TSV row per file that the accounting below consumes. 🚨 The listing cannot carry the stamps
# — Azure Files' List Directories and Files returns names and sizes, never metadata — so the
# per-file property read inside one process IS the bulk read; the helper prints the elapsed time
# so the cost stays measured. Every verdict, bucket and refusal below is UNCHANGED: only the input
# source of the sweep moved.
#
# 🚨 THE SDK IS INSTALLED HERE, PINNED, AND NOT BY THE WORKFLOW. Satellites fetch this script at
# `platform-ref` but run the lane at their `uses:` pin, and the two move independently (the
# EXT_MODULES_DIR refusal above is that exact skew) — a workflow-side install would leave a
# satellite whose ref is newer than its pin running a script whose dependency nobody installed.
# The venv lands under $RUNNER_TEMP (the runner's own scratch, cleaned per job) and the install
# is followed by `sdk-check`, which asserts the installed versions ARE the pins and constructs the
# clients — the positive signal, so a broken install is RED here and never a later "unreadable".
# PUBLISH_BAKE_PYTHON names a python that ALREADY carries exactly these pins (the overlap harness
# passes its own, so twenty publications do not build twenty venvs); sdk-check holds it to the
# same pins. There is no fallback to the per-file CLI path: that is the defect this replaces.
HELPER="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/publish-bake-files.py"
if [ ! -f "$HELPER" ]; then
  echo "::error::$HELPER is missing beside publish-bake-bundles.sh — the two are fetched together at platform-ref; a checkout that carries one without the other cannot publish."
  exit 1
fi
SDK_PINS=("azure-storage-file-share==12.26.0" "azure-identity==1.25.3")
if [ -n "${PUBLISH_BAKE_PYTHON:-}" ]; then
  PYTHON="$PUBLISH_BAKE_PYTHON"
else
  VENV="${RUNNER_TEMP:-$SENTINEL_LOCAL_DIR}/publish-bake-venv"
  python3 -m venv "$VENV"
  "$VENV/bin/pip" install --quiet --disable-pip-version-check "${SDK_PINS[@]}"
  PYTHON="$VENV/bin/python"
fi
"$PYTHON" "$HELPER" sdk-check --pins "${SDK_PINS[*]}"
# The pool width for both phases. 12 is plenty for ~46 small files and well under the share's
# per-client request limits; the harness sets 1 so the plan order is the upload order.
PUBLISH_BAKE_UPLOAD_WORKERS="${PUBLISH_BAKE_UPLOAD_WORKERS:-12}"

# The ONE parse of a read-back row, in one place. Both the per-file verification sweep and the
# sentinel check the convergence verdict makes parse the SAME rendering, so a helper change cannot
# leave one of them reading a shape the other no longer produces. Answers through globals rather
# than stdout: an `::error::` written inside a command substitution would be CAPTURED instead of
# reaching the log.
#
# A row is `<path> <state> <digest> <publication> <length>`, tab-separated, and the field count is
# ASSERTED rather than trusted — the helper's `-` for an absent value is what lets an empty digest
# be told from a missing column. If that rendering ever changes this is a loud refusal on the next
# publish instead of a fleet-wide false verdict (the first draft of the CLI-based read used a
# `--query` shape that rendered two LINES instead of two columns, which would have refused every
# publication in the fleet as "superseded").
#
#   rc 0  STAMP_DIGEST / STAMP_OWNER hold the values ('' where the helper rendered '-')
#   rc 1  unreadable — the helper could not read the file (state error/absent), or no row at all
#   rc 2  the rendering changed; STAMP_RAW/STAMP_FIELDS say what came back
STAMP_DIGEST=""
STAMP_OWNER=""
STAMP_RAW=""
STAMP_FIELDS=0
STAMP_STATE=""
read_stamp_row() { # <row>
  local props="$1" fields
  STAMP_DIGEST=""; STAMP_OWNER=""; STAMP_RAW="$props"; STAMP_FIELDS=0; STAMP_STATE=""
  if [ -z "$props" ]; then
    return 1
  fi
  fields=$(printf '%s' "$props" | awk -F'\t' 'NR == 1 { print NF }')
  STAMP_FIELDS="${fields:-0}"
  if [ "$STAMP_FIELDS" -ne 5 ]; then
    return 2
  fi
  STAMP_STATE=$(printf '%s' "$props" | awk -F'\t' 'NR == 1 { print $2 }')
  case "$STAMP_STATE" in
    ok) ;;
    absent|error) return 1 ;;
    *) return 2 ;;
  esac
  STAMP_DIGEST=$(printf '%s' "$props" | awk -F'\t' 'NR == 1 { print $3 }')
  STAMP_OWNER=$(printf '%s' "$props" | awk -F'\t' 'NR == 1 { print $4 }')
  if [ "$STAMP_DIGEST" = "-" ]; then STAMP_DIGEST=""; fi
  if [ "$STAMP_OWNER" = "-" ]; then STAMP_OWNER=""; fi
  return 0
}
# ONE file, read now — used by the convergence verdict for the sentinel, AFTER the sweep, so a
# sibling that sealed while the sweep ran is seen. `< /dev/null` is discipline kept from when this
# ran inside the manifest loop: a command that consumed stdin there would have ended the loop
# early, having verified a PREFIX of the publication.
read_stamp() { # <account> <share> <path>
  local account="$1" share="$2" path="$3" props
  if ! props=$("$PYTHON" "$HELPER" stamp --account "$account" --share "$share" --path "$path" < /dev/null); then
    STAMP_DIGEST=""; STAMP_OWNER=""; STAMP_RAW=""; STAMP_FIELDS=0; STAMP_STATE=""
    return 1
  fi
  read_stamp_row "$props"
}

# 🚨 THE POINTER RESOLUTION, AND IT MIRRORS THE READER'S EXACTLY — same rules, same fallbacks, same
# order (`ShippedPrebuiltBundles.PublicationDirectoryOf`). If the writer and the readers disagreed
# about which directory is live, the writer would decide "already published" from one publication
# while portals served another, which is the silent stale serve this whole layout exists to prevent.
#
# It NEVER fails; it falls back. Absent, blank, unreadable, not a single path segment, or naming a
# directory that is not there ⇒ the source directory itself, which IS the flat layout. That is what
# makes the migration possible at all: resolution is opt-in BY THE WRITER, never by the reader.
#
# 🚨 A pointer is a NAME. Anything carrying a separator, a root, or a `.`/`..` segment is refused
# outright — a publication pointer must never be able to address bytes outside its own source
# directory. Refused loudly, because it means a publisher wrote something this lane will not follow.
#
# Answers through a global for the same reason read_stamp does: a `::warning::` written inside a
# command substitution would be captured instead of reaching the log.
RESOLVED_DIR=""
resolve_publication_dir() { # <account> <share> <source-dir>
  local account="$1" share="$2" source_dir="$3" exists named local_pointer
  RESOLVED_DIR="$source_dir"
  exists=$(az storage file exists --account-name "$account" --share-name "$share" \
    --path "$source_dir/$POINTER" --auth-mode login --backup-intent --query exists -o tsv \
    --only-show-errors 2>/dev/null || echo "unknown")
  if [ "$exists" != "true" ]; then
    # `unknown` lands here too, deliberately: an unreadable pointer means "the previous generation
    # still applies", which in the flat layout IS the source directory. There is no answer this can
    # give that reaches bytes no publisher produced.
    return 0
  fi
  local_pointer="$SENTINEL_LOCAL_DIR/remote-$POINTER"
  rm -f "$local_pointer"
  if ! az storage file download --account-name "$account" --share-name "$share" \
      --path "$source_dir/$POINTER" --dest "$local_pointer" \
      --auth-mode login --backup-intent --only-show-errors > /dev/null 2>&1; then
    echo "::notice::$source_dir/$POINTER exists but could not be read — reading $source_dir as its own publication directory. A pointer being replaced reads this way, and the next read resolves it."
    return 0
  fi
  named=$(sed -e 's/[[:space:]]*$//' -e 's/^[[:space:]]*//' "$local_pointer" | grep -m1 '[^[:space:]]' || true)
  rm -f "$local_pointer"
  if [ -z "$named" ]; then
    return 0
  fi
  case "$named" in
    # A rooted name always contains a '/', so `*/*` already covers it — shellcheck SC2222 is
    # right that a separate `/*` arm can never match anything this one does not.
    .|..|*/*|*\\*)
      echo "::warning::$source_dir/$POINTER names '$named', which is not a single directory name — a publication pointer may only address a subdirectory of its own source directory. Reading $source_dir as its own publication directory instead."
      return 0 ;;
  esac
  exists=$(az storage directory exists --account-name "$account" --share-name "$share" \
    --name "$source_dir/$named" --auth-mode login --backup-intent --query exists -o tsv \
    --only-show-errors 2>/dev/null || echo "unknown")
  if [ "$exists" != "true" ]; then
    echo "::warning::$source_dir/$POINTER names generation '$named', which is not on the share (exists=$exists) — reading $source_dir as its own publication directory instead. A generation the pointer names must outlive the pointer."
    return 0
  fi
  RESOLVED_DIR="$source_dir/$named"
  return 0
}

# The publication token: unique to THIS invocation, and readable as the run that made it. Metadata
# values are ASCII, and `-o tsv` splits on tabs, so it is restricted to [A-Za-z0-9._-] — a value
# carrying a tab or a space would silently split into two fields and compare equal to a truncation.
PUBLICATION="$(printf '%s-%s-%s' \
  "${GITHUB_REPOSITORY:-local}" "${GITHUB_RUN_ID:-$$}" "${GITHUB_RUN_ATTEMPT:-$(date -u +%s)}" \
  | tr -c 'A-Za-z0-9._-' '-')"

# 🚨 THE LOCK HOLDER IS PER INVOCATION, NOT PER RUN (Copilot's review of #6878). $PUBLICATION names
# the RUN — repository, run id, attempt — and two jobs of one run share it: main-cd's two bake legs
# (BAKE_ARM64) publish from one run, and under an architecture-INDEPENDENT identity they meet on one
# prefix. Holding the lock as $PUBLICATION would let the second leg read the first one's lease as
# "already held by this publication" and walk in, and either leg's EXIT trap would then release it
# under the other. So the holder adds this process and a random component: unique per invocation,
# still readable as the run that made it. A caller that holds the lock ACROSS steps names its own
# holder in BAKE_PUBLISH_LOCK_HOLDER and keeps it (a later step is another process).
LOCK_HOLDER="$PUBLICATION-pid$$-r$RANDOM$RANDOM"

# Quoted by every refusal. It names both shapes because BOTH were measured on 2026-09-06, and the
# more frequent one is the one the issue title does not mention.
OVERLAP_WRITERS="One prefix, several publishers. ACROSS lanes: core CD's 'plugins-bake' job and the MeshWeaver.Plugins satellite's own 'publish-bake' both publish bake-source 'plugins' and resolve the same identity whenever the core surface has not moved between core's tip and the satellite's pin. WITHIN one lane: several main pushes bake concurrently — four same-identity window overlaps were measured in the satellite's own CI on 2026-09-06 alone, against zero cross-lane ones, so 'let the other repo finish' is not the whole answer. Find the publication named above, let it settle, and re-run this one."

# The manifest of what this run publishes: "<path-under-dest><TAB><sha256>", one line per file.
# Built ONCE — the local bytes are identical for every target — and consumed by both the upload
# loop and the verification below, so the two can never disagree about the set.
MANIFEST="$SENTINEL_LOCAL_DIR/manifest"
: > "$MANIFEST"
manifest_add() { # <path-under-dest> <local-file>
  printf '%s\t%s\n' "$1" "$(sha256_of "$2")" >> "$MANIFEST"
}
for zip in "${BUNDLES[@]}"; do manifest_add "$(basename "$zip")" "$zip"; done
for m in ${MODULES[@]+"${MODULES[@]}"}; do
  manifest_add "$MODULES_DIR_NAME/$(basename "$m")" "$m"
done
manifest_add "$MODULES_DIR_NAME/$MODULES_INDEX" "$MODULES_INDEX_LOCAL"
manifest_add "$SOURCE_MARKER" "$SOURCE_MARKER_LOCAL"
if [ "$HAS_SURFACE" = "true" ]; then manifest_add "$SURFACE_FILE" "$SURFACE_LOCAL"; fi
if [ "$HAS_PACKAGES" = "true" ]; then manifest_add "$PACKAGES_FILE" "$PACKAGES_LOCAL"; fi
if [ "$HAS_PLATFORM_RECORD" = "true" ]; then manifest_add "$PLATFORM_RECORD_FILE" "$PLATFORM_RECORD_LOCAL"; fi
if [ "$HAS_UPSTREAMS" = "true" ]; then manifest_add "$UPSTREAM_MARKER" "$UPSTREAM_MARKER_LOCAL"; fi
manifest_add "$REPO_MARKER" "$REPO_MARKER_LOCAL"
manifest_add "$ARCH_MARKER" "$ARCH_MARKER_LOCAL"
# The denominator every verification prints and every refusal quotes. A publication with nothing
# in it cannot be verified into existence, and a zero here would make the sweep below pass having
# read nothing — the exact vacuity a guard must never render as green.
MANIFEST_COUNT=$(grep -c '[^[:space:]]' "$MANIFEST" || true)
if [ "${MANIFEST_COUNT:-0}" -lt 1 ]; then
  echo "::error::the publication manifest is EMPTY — nothing would be verified before the seal, so the seal would claim completeness for an unchecked directory. Refusing."
  exit 1
fi
MARKER_COUNT=4
if [ "$HAS_SURFACE" = "true" ]; then MARKER_COUNT=5; fi
if [ "$HAS_PACKAGES" = "true" ]; then MARKER_COUNT=$((MARKER_COUNT + 1)); fi
if [ "$HAS_UPSTREAMS" = "true" ]; then MARKER_COUNT=$((MARKER_COUNT + 1)); fi
# The NON-PAYLOAD half of the manifest: the markers, the module index and the platform surface —
# everything that describes WHAT was baked rather than the compiled bytes. Two bakes of the same
# content produce byte-identical files here and DIFFERENT bundle zips (the compile is not
# reproducible byte-for-byte), so this split is what lets the convergence verdict below tell "a
# second publication of MY content beat me to it" from "somebody published something else".
# One name per line, so the membership test cannot match a substring.
MARKER_RELS="$SOURCE_MARKER
$REPO_MARKER
$ARCH_MARKER
$MODULES_DIR_NAME/$MODULES_INDEX"
if [ "$HAS_SURFACE" = "true" ]; then
  MARKER_RELS="$MARKER_RELS
$SURFACE_FILE"
fi
if [ "$HAS_PACKAGES" = "true" ]; then
  MARKER_RELS="$MARKER_RELS
$PACKAGES_FILE"
fi
if [ "$HAS_UPSTREAMS" = "true" ]; then
  MARKER_RELS="$MARKER_RELS
$UPSTREAM_MARKER"
fi
is_marker() { # <path-under-dest>
  case "
$MARKER_RELS
" in
    *"
$1
"*) return 0 ;;
  esac
  return 1
}
echo "publication $PUBLICATION: $MANIFEST_COUNT file(s) to publish and verify per target (${#BUNDLES[@]} bundle(s), ${#MODULES[@]} module(s), $MARKER_COUNT marker/index file(s)$([ "$HAS_SURFACE" = "true" ] && echo ", surface published" || echo ", NO platform surface")$([ "$HAS_PLATFORM_RECORD" = "true" ] && echo ", platform record" || echo ", NO platform record"))"

# The upload PLAN: "<path-under-dest><TAB><local-file><TAB><sha256>", one line per file, in the
# order the files used to be uploaded one by one — bundles, modules, modules/_index, the markers,
# architecture.txt last. Built ONCE like the manifest (the local bytes are the same for every
# target) and handed to the helper, which uploads it in one process. The digest is LOOKED UP from
# the manifest rather than recomputed: a file planned that the manifest does not describe would be
# published and never verified, so that is fatal rather than a fresh digest.
PLAN="$SENTINEL_LOCAL_DIR/plan"
: > "$PLAN"
plan_add() { # <path-under-dest> <local-file>
  local rel="$1" src="$2" digest
  digest=$(awk -F'\t' -v k="$rel" '$1 == k { print $2; found = 1 } END { exit !found }' "$MANIFEST") || {
    echo "::error::'$rel' is being uploaded but the publication manifest does not describe it — it would be published and never verified. This is a bug in this script, not in the bake."
    exit 1
  }
  printf '%s\t%s\t%s\n' "$rel" "$src" "$digest" >> "$PLAN"
}
for zip in "${BUNDLES[@]}"; do plan_add "$(basename "$zip")" "$zip"; done
for m in ${MODULES[@]+"${MODULES[@]}"}; do plan_add "$MODULES_DIR_NAME/$(basename "$m")" "$m"; done
plan_add "$MODULES_DIR_NAME/$MODULES_INDEX" "$MODULES_INDEX_LOCAL"
plan_add "$SOURCE_MARKER" "$SOURCE_MARKER_LOCAL"
if [ "$HAS_SURFACE" = "true" ]; then plan_add "$SURFACE_FILE" "$SURFACE_LOCAL"; fi
if [ "$HAS_PACKAGES" = "true" ]; then plan_add "$PACKAGES_FILE" "$PACKAGES_LOCAL"; fi
# Before architecture.txt, which stays the LAST planned upload (SealedPublicationGenerations: "Any
# new marker file is LISTED and UPLOADED before architecture.txt").
if [ "$HAS_PLATFORM_RECORD" = "true" ]; then plan_add "$PLATFORM_RECORD_FILE" "$PLATFORM_RECORD_LOCAL"; fi
if [ "$HAS_UPSTREAMS" = "true" ]; then plan_add "$UPSTREAM_MARKER" "$UPSTREAM_MARKER_LOCAL"; fi
plan_add "$REPO_MARKER" "$REPO_MARKER_LOCAL"
plan_add "$ARCH_MARKER" "$ARCH_MARKER_LOCAL"
PLAN_COUNT=$(grep -c '[^[:space:]]' "$PLAN" || true)
if [ "${PLAN_COUNT:-0}" -ne "$MANIFEST_COUNT" ]; then
  echo "::error::the upload plan holds $PLAN_COUNT file(s) but the manifest describes $MANIFEST_COUNT — the two are built from the same lists, so this is a bug in this script. Refusing: a file in one and not the other is either unpublished or unverified."
  exit 1
fi

# Uploads a whole plan — every file stamped with the two metadata values the postcondition reads
# back — in ONE helper process per target. Fatal on any failure: the helper cancels what is
# pending, names the file on stderr, and the directory stays sentinel-less.
upload_plan() { # <account> <share> <dest> <plan-file>
  local account="$1" share="$2" dest="$3" plan="$4"
  "$PYTHON" "$HELPER" upload --account "$account" --share "$share" --dest "$dest" \
    --plan "$plan" --publication "$PUBLICATION" --workers "$PUBLISH_BAKE_UPLOAD_WORKERS" < /dev/null
}

# Removes a seal that is known to cover a MIX. Called only from the mixed verdict below, and it
# is the other half of the fix: a foreign publisher can finish and seal INSIDE a gap in this run's
# uploads, so refusing to write our own sentinel is not enough — the sentinel already there covers
# a directory we have since partly overwritten. Deleting it returns the prefix to the state every
# reader skips.
#
# 🚨 It is NEVER called on the fully-superseded verdict. A publication whose files carry none of
# our bytes is somebody else's, complete and consistent; deleting its seal would un-publish a good
# publication and strand the identity unsealed until that lane's content next changes. "Some of
# ours, some of theirs" is the only state in which the seal is provably wrong.
unseal_mixed_publication() { # <account> <share> <dest>
  local account="$1" share="$2" dest="$3" present
  present=$(az storage file exists --account-name "$account" --share-name "$share" \
    --path "$dest/$SENTINEL" --auth-mode login --backup-intent --query exists -o tsv \
    --only-show-errors) || present="unknown"
  if [ "$present" != "true" ]; then
    echo "::notice::$dest carries no $SENTINEL (exists=$present) — the mix is already unreadable to every consumer; nothing to remove."
    return 0
  fi
  if az storage file delete --account-name "$account" --share-name "$share" \
      --path "$dest/$SENTINEL" --auth-mode login --backup-intent --only-show-errors > /dev/null; then
    echo "::warning::removed $dest/$SENTINEL — it sealed a directory holding bytes from two publications. The prefix is now unsealed (consumers skip it) rather than serving a mix; the next publication of either lane republishes it wholesale."
    return 0
  fi
  echo "::error::$dest/$SENTINEL seals a MIX and could not be removed — consumers will keep adopting bytes from two publications until a publication of either lane replaces it. Remove it by hand."
  return 1
}

# ══════════════ THE CONVERGENCE VERDICT — the one supersession that is not a failure ══════════════
#
# 🚨 The postcondition below and the sealed-skip in `publish_to_target` are answering the SAME
# question — "is the publication this run was asked to make on the shelf?" — and until this
# function existed they disagreed, because the skip keys on CONTENT × FRAMEWORK while the
# postcondition can only ask "are these MY bytes". A run that finds the shelf unsealed, uploads,
# and is then overwritten by a sibling publishing the SAME content therefore went RED for a
# publication that is present, whole and correct.
#
# Measured on the incident that made this loud: core CD runs 34205409381 and 34206854855 both
# published `plugins` at source cfac152ef023bc8e16203511aa60b50f581d3161 for identity
# s057b1e7785fba6c6ba079e9d84a0c00d on 2026-09-08. Each won one of the two targets and each went
# red on the other, with the same verdict — `40 of 45 file(s) were overwritten … the remaining 5
# are byte-identical`. The 40 are bundle zips and module packages (the compile is not reproducible
# byte-for-byte); the 5 are source-commit.txt, repository.txt, architecture.txt, modules/_index and
# platform-surface.json — byte-identical BECAUSE it is the same content. Both targets ended sealed
# with exactly the right bytes, and both CD runs failed. That is a false red, not a caught defect.
#
# So a supersession converges only on POSITIVE, byte-level proof of all three:
#
#   1. every non-payload file is byte-identical to ours (foreign markers 0, and the neutral markers
#      count reaches MARKER_COUNT — the denominator, so it cannot pass having checked nothing);
#   2. every foreign file names ONE publication, and that publication is stamped (an unstamped file
#      can never satisfy this: '<unstamped>' is not a legal token);
#   3. `_complete` is on the shelf, its digest is the sha256 of OUR listing (so the sealed bundle
#      SET is ours, name for name) and it was sealed by that same publication (so the seal belongs
#      to the bytes, not to some earlier publication a third writer left behind).
#
# Anything less is the superseded RED, unchanged, with the reason named. 🚨 This never touches the
# MIX verdict (ours > 0), never seals, never deletes, and never reports a publication that is not
# there: it reports that SOMEONE ELSE made the exact one this run was asked for. The residual it
# does NOT cover is a sibling that has not sealed yet when this run's sweep ends — 20 seconds, in
# the incident above. Shrinking that further is a bound, not a fix; the fix is the generation
# layout (Doc/Architecture/SealedPublicationGenerations), where the two runs never share a
# directory and neither has to lose.
CONVERGENCE_REASON=""
converged_on_equivalent() { # <account> <share> <dest> <foreign-markers> <neutral-markers> <foreign-owners>
  local account="$1" share="$2" dest="$3" fmark="$4" nmark="$5" owners="$6"
  local distinct count owner expected rc=0
  CONVERGENCE_REASON=""
  if [ "$fmark" -ne 0 ] || [ "$nmark" -ne "$MARKER_COUNT" ]; then
    CONVERGENCE_REASON="the shelf describes DIFFERENT content: $fmark of the $MARKER_COUNT marker/index file(s) differ from this bake's and only $nmark were byte-identical. source-commit.txt, modules/_index and platform-surface.json are byte-identical between two bakes of the same content, so a difference here means the publication on the shelf is not the one this run was asked to make."
    return 1
  fi
  distinct=$(printf '%s\n' $owners | sed '/^[[:space:]]*$/d' | sort -u)
  count=$(printf '%s\n' "$distinct" | grep -c '[^[:space:]]' || true)
  if [ "${count:-0}" -ne 1 ]; then
    CONVERGENCE_REASON="the foreign bytes name ${count:-0} publication(s) ($(printf '%s' "$distinct" | tr '\n' ' ')) — convergence needs exactly one, whole and identifiable."
    return 1
  fi
  owner="$distinct"
  case "$owner" in
    *"<"*|*">"*)
      CONVERGENCE_REASON="the foreign bytes carry no publication stamp, so nothing can establish that they are one publication rather than several."
      return 1 ;;
  esac
  expected=$(sha256_of "$SENTINEL_LOCAL")
  read_stamp "$account" "$share" "$dest/$SENTINEL" || rc=$?
  if [ "$rc" -ne 0 ]; then
    CONVERGENCE_REASON="publication '$owner' has not sealed $dest/$SENTINEL yet (or it could not be read) — an unsealed directory is not a publication, and this run must not report one that does not exist."
    return 1
  fi
  if [ "$STAMP_DIGEST" != "$expected" ]; then
    CONVERGENCE_REASON="$dest/$SENTINEL lists a different bundle set (it holds ${STAMP_DIGEST:-<no digest>}, this bake's listing hashes to $expected) — the sealed publication is not this bake's set, name for name."
    return 1
  fi
  if [ "$STAMP_OWNER" != "$owner" ]; then
    CONVERGENCE_REASON="$dest/$SENTINEL was sealed by '${STAMP_OWNER:-<unstamped>}' but the bytes under it were written by '$owner' — the seal does not belong to the publication on the shelf."
    return 1
  fi
  echo "::warning title=Superseded by an equivalent publication — this content IS published::$account/$share/$dest was published by '$owner' while this run was in flight, and it is byte-for-byte the publication this run was asked to make: all $MARKER_COUNT marker/index file(s) are identical (same source ${SOURCE_SHA:-unknown}, same module set, same platform surface), the sealed listing is this bake's bundle set, and '$owner' sealed it. Only the compiled bundle bytes differ, which two bakes of one commit always do. Nothing of this run reached this target and nothing needed to (MeshWeaver#3461)."
  return 0
}

# THE POSTCONDITION. Runs immediately before the seal. Every file is sorted into three buckets,
# and the buckets are what decide the verdict:
#
#   OURS      the digest matches what we uploaded AND our publication token wrote it. Only this run
#             could have put those bytes there.
#   NEUTRAL   the digest matches ours but another publication wrote it. The bytes are the ones we
#             uploaded, so this file is compatible with BOTH publications and distinguishes
#             nothing. This bucket is not a curiosity: `architecture.txt` is 'linux-x64' in every
#             bake, `modules/_index` is the same list whenever the module set is unchanged, and a
#             bundle a narrowed bake did not touch is byte-identical across two source shas.
#   FOREIGN   the digest differs, or there is none. Somebody else's bytes are on the shelf.
#
#   FOREIGN = 0                → SEAL. Every file is byte-for-byte this run's publication.
#   OURS = 0 and FOREIGN > 0   → SUPERSEDED. Nothing that distinguishes this run survived: the
#                                shelf is another publication, whole and self-consistent. LEAVE ITS
#                                SEAL ALONE and go RED — a run that reports "published" having
#                                shipped nothing is the silent-nothing outcome this script exists
#                                to make impossible, and deleting a good seal would strand the
#                                identity unsealed until that lane's content next changes.
#   OURS > 0 and FOREIGN > 0   → MIX. Refuse, and remove any sentinel over it.
#
# 🚨 Counting NEUTRAL as OURS is the mistake that turns a clean supersession into a false "mix",
# and a false mix DELETES a publication that was never wrong. Measured while building this: with
# the satellite's publication whole on the shelf, `architecture.txt` alone made OURS = 1 and the
# core lane deleted the satellite's seal.
verify_publication() { # <account> <share> <dest>
  local account="$1" share="$2" dest="$3" rel expected actual owner rc ours=0 neutral=0
  local foreign_markers=0 neutral_markers=0 foreign_owners="" table row rows
  local -a foreign=() unreadable=() overlapped=()
  # THE ONE READ-BACK per target: the helper lists the directory once and reads every manifest
  # file's stamps in one process, one row per file. A sweep that cannot run at all (a listing that
  # fails, a credential that expired) leaves the verdict undecidable and is refused like an
  # unreadable file — never read as "nothing foreign".
  table="$SENTINEL_LOCAL_DIR/verify-$(printf '%s' "$account-$share-$dest" | tr -c 'A-Za-z0-9._-' '_')"
  if ! "$PYTHON" "$HELPER" verify --account "$account" --share "$share" --dest "$dest" \
      --manifest "$MANIFEST" --workers "$PUBLISH_BAKE_UPLOAD_WORKERS" < /dev/null > "$table"; then
    echo "::error title=Refusing to seal — the publication could not be read back::$account/$share/$dest: the read-back sweep itself failed (see the helper's ::error:: above), so whether this directory holds one publication or two cannot be established. Refusing rather than assuming — that assumption is what would seal a mix."
    return 1
  fi
  rows=$(grep -c '[^[:space:]]' "$table" || true)
  if [ "${rows:-0}" -ne "$MANIFEST_COUNT" ]; then
    echo "::error title=Refusing to seal — the verification did not cover the publication::$account/$share/$dest: the read-back answered ${rows:-0} row(s) for a manifest of $MANIFEST_COUNT file(s). A sweep that reports on fewer files than it was asked about has NOT shown this publication to be free of another publisher's bytes. Refusing."
    return 1
  fi
  while IFS=$'\t' read -r rel expected; do
    [ -n "$rel" ] || continue
    # 🚨 FAIL CLOSED. A transient fault, an expired credential or a helper shape change must never
    # read as "no digest recorded" — the one answer that is indistinguishable from "another
    # publisher wrote this", and the errors below would then name the wrong cause. An unreadable
    # file is refused as loudly as a foreign one; it is simply refused by name. Nothing inside this
    # loop runs a command that could consume its stdin, and the accounting assertion after it is
    # the belt to that.
    rc=0
    row=$(awk -F'\t' -v k="$dest/$rel" '$1 == k { print; exit }' "$table")
    read_stamp_row "$row" || rc=$?
    if [ "$rc" -eq 1 ]; then
      unreadable+=("$rel (${STAMP_STATE:-no row in the read-back table})")
      continue
    fi
    if [ "$rc" -ne 0 ]; then
      echo "::error::the read-back answered '$STAMP_RAW' for $dest/$rel — one tab-separated row of FIVE fields (path, state, digest, publication, length) with state ok/absent/error was expected from publish-bake-files.py verify. The rendering has changed; this verification cannot be trusted until the parse is updated to match."
      unreadable+=("$rel (unexpected read-back rendering: $STAMP_FIELDS field(s), state '${STAMP_STATE:-}')")
      continue
    fi
    actual="$STAMP_DIGEST"
    owner="$STAMP_OWNER"
    if [ -z "$actual" ]; then
      # Present, but carrying no digest at all: written by a publisher that predates this stamp
      # (a repo still pinned to an older copy of this script) or by something else entirely.
      # Either way its bytes cannot be established, and the seal must not claim them.
      foreign+=("$rel (no digest recorded — written by a publisher that does not stamp one)")
      # '<' and '>' can never occur in a publication token, so an unstamped file can never be
      # counted towards "one foreign publication wrote all of this" below. Fail-closed by shape.
      foreign_owners="$foreign_owners <unstamped>"
      if is_marker "$rel"; then foreign_markers=$((foreign_markers + 1)); fi
      continue
    fi
    if [ "$actual" != "$expected" ]; then
      foreign+=("$rel (we uploaded $expected, the shelf holds $actual, written by publication '${owner:-<unstamped>}')")
      foreign_owners="$foreign_owners ${owner:-<unstamped>}"
      if is_marker "$rel"; then foreign_markers=$((foreign_markers + 1)); fi
      continue
    fi
    if [ "$owner" = "$PUBLICATION" ]; then
      ours=$((ours + 1))
    else
      neutral=$((neutral + 1))
      if is_marker "$rel"; then neutral_markers=$((neutral_markers + 1)); fi
      overlapped+=("$rel ← '${owner:-<unstamped>}'")
    fi
  done < "$MANIFEST"

  # Each element is "<file> ← '<publication>'" and carries spaces, so it is iterated quoted, behind
  # an emptiness test — the same shape as the `foreign` and `unreadable` loops below. (The
  # `${a[@]+"${a[@]}"}` idiom used elsewhere in this file does preserve per-element quoting; this
  # is written the long way because a reader should not have to know that to be sure.)
  if [ "${#overlapped[@]}" -gt 0 ]; then
    for rel in "${overlapped[@]}"; do
      echo "::notice::under $dest: $rel — that publication wrote the very bytes this run uploaded, so two publications overlapped on this prefix (MeshWeaver#3461). Identical bytes distinguish nothing, so this file is not a mix."
    done
  fi

  # 🚨 THE DENOMINATOR, ASSERTED. Every manifest line must have landed in exactly one bucket. It
  # cannot fail by inspection — which is precisely why it is checked: the loop is fed by a
  # redirect, so anything inside it that consumed stdin would end it EARLY, and a verification that
  # covered the first few files would then report "no foreign bytes" and SEAL. A guard that can
  # quietly check less than it claims is the vacuity every gate here is written to avoid. (The
  # row-count assertion above is the same check on the helper's side of the table.)
  local accounted=$((ours + neutral + ${#foreign[@]} + ${#unreadable[@]}))
  if [ "$accounted" -ne "$MANIFEST_COUNT" ]; then
    echo "::error title=Refusing to seal — the verification did not cover the publication::$account/$share/$dest: $accounted of $MANIFEST_COUNT file(s) were accounted for ($ours ours, $neutral byte-identical, ${#foreign[@]} foreign, ${#unreadable[@]} unreadable). The read-back loop ended early, so this publication has NOT been shown to be free of another publisher's bytes. Refusing."
    return 1
  fi

  # An unreadable file leaves the verdict UNDECIDABLE, so it takes precedence over all three and
  # never touches an existing sentinel: we cannot tell a mix from a clean supersession.
  if [ "${#unreadable[@]}" -gt 0 ]; then
    echo "::error title=Refusing to seal — the publication could not be read back::$account/$share/$dest: ${#unreadable[@]} of $MANIFEST_COUNT file(s) could not be read after being uploaded, so whether this directory holds one publication or two cannot be established. Refusing rather than assuming — that assumption is what would seal a mix."
    local entry
    for entry in "${unreadable[@]}"; do echo "::error::could not read back after uploading it: $entry"; done
    # 🚨 WHAT THE DIRECTORY ACTUALLY HOLDS, listed from inside the job. Measured 2026-09-08 on
    # identity s96c0dfb0…: 39 of 45 files were ResourceNotFound on read-back although every upload
    # had returned SUCCESS under `set -e`, on one share only, with NO concurrent writer (verified:
    # nothing in this script deletes anything but the sentinel, carry-forward only downloads, and
    # no other run was publishing in the window). That leaves "the CLI reported success without
    # storing" and "a transient on that share", which the per-file 404s cannot separate — and
    # NOBODY'S LAPTOP CAN ASK: both investigating identities were refused on the share, while this
    # job's identity can read it. So the listing is taken HERE, where the credential exists.
    #
    # Read-only, after the refusal, and deliberately non-fatal: it must never convert a decided
    # refusal into a different exit path. `|| true` is the one place in this file that idiom is
    # right — a diagnostic that fails is still a refusal, and the return below is unchanged.
    echo "::group::what $account/$share/$dest holds now (diagnostic only — the refusal above stands)"
    az storage file list --account-name "$account" --share-name "$share" \
      --path "$dest" --auth-mode login --backup-intent \
      --query "[].{name:name, bytes:properties.contentLength}" -o tsv --only-show-errors \
      < /dev/null || echo "the listing itself failed — that is itself the finding: this identity could not read the directory it had just written"
    echo "::endgroup::"
    return 1
  fi

  if [ "${#foreign[@]}" -eq 0 ]; then
    echo "verified: $account/$share/$dest — $((ours + neutral))/$MANIFEST_COUNT file(s) hold this run's bytes ($ours written by publication $PUBLICATION, $neutral byte-identical from another)"
    return 0
  fi

  local entry
  if [ "$ours" -eq 0 ]; then
    # 🚨 BEFORE the refusal, and it is the only path that can turn a supersession green: the shelf
    # may hold the publication this run was asked to make, sealed by a sibling that raced it. That
    # is PROVED on the bytes or not concluded at all — see converged_on_equivalent.
    if converged_on_equivalent "$account" "$share" "$dest" \
        "$foreign_markers" "$neutral_markers" "$foreign_owners"; then
      return 2
    fi
    echo "::error title=Refusing to seal — this run's publication was entirely superseded::$account/$share/$dest holds nothing that distinguishes this run: ${#foreign[@]} of $MANIFEST_COUNT file(s) were overwritten by another publication while this one was in flight, and the remaining $neutral are byte-identical in both (MeshWeaver#3461). That publication is whole, and is left exactly as it is — sealing OUR sentinel over it would claim a bundle set that is not there. Nothing of this run reached this target."
    echo "::error::this is NOT the same publication as the one this run baked: $CONVERGENCE_REASON"
    for entry in "${foreign[@]}"; do echo "::error::superseded: $entry"; done
    echo "::error::$OVERLAP_WRITERS"
    return 1
  fi

  echo "::error title=Refusing to seal — this directory holds a MIX of two publications::$account/$share/$dest holds $ours file(s) only this run could have written and ${#foreign[@]} written by another publication ($neutral more are byte-identical in both; $MANIFEST_COUNT in total). Sealing now would write a sentinel over bytes from two bakes — one seal, one generation, self-consistent to every consumer and wrong (MeshWeaver#3461). Its first symptom is 'dependency record mismatch — built against mvid:…' on a portal that renders nothing."
  for entry in "${foreign[@]}"; do echo "::error::overwritten during this publication: $entry"; done
  echo "::error::$OVERLAP_WRITERS"
  unseal_mixed_publication "$account" "$share" "$dest" || true
  return 1
}

# The release-marker directory (must match PublishedBundleCatalogue.ReleaseMarkerDirectoryName).
# Leading underscore so it can never collide with a framework-identity directory (s… / g…).
RELEASES_DIR="_releases"
RELEASE_MARKER_LOCAL=""
if [ -n "${RELEASE_VERSION:-}" ]; then
  # A version containing a path separator would escape the directory; the platform's versions are
  # semver tags, so anything else is a caller bug and must be loud, not silently rewritten.
  case "$RELEASE_VERSION" in
    */*|..|.) echo "::error::release-version '$RELEASE_VERSION' is not a plain version string"; exit 1;;
  esac
  RELEASE_MARKER_LOCAL="$SENTINEL_LOCAL_DIR/$RELEASE_VERSION"
  printf '%s\n' "$IDENTITY" > "$RELEASE_MARKER_LOCAL"
fi

# ExpectedDbVersion (#4764 (b3); policy db-migration-planned; PluginCatalog ReleaseSchemaMarker):
# the database schema this release's portal image expects, at _releases/_db/<release-version>,
# whose whole content is the integer. A SUBDIRECTORY on purpose — every reader of _releases, the
# portals already deployed included, enumerates FILES only and reads each body as an identity, so a
# second line or a sibling file would be misread by images that predate this field. Written only
# when the caller KNOWS the number (main-cd's portal-image reads DbVersion.Latest off the Plugins
# commit it built); a bake-only reconcile passes none and writes none — absent is UNKNOWN to every
# reader, never zero. Its own temp directory, so nothing that uploads the sentinel directory carries it.
RELEASE_SCHEMA_DIR="_db"
RELEASE_SCHEMA_LOCAL=""
if [ -n "${RELEASE_MARKER_LOCAL:-}" ] && [ -n "${EXPECTED_DB_VERSION:-}" ]; then
  case "$EXPECTED_DB_VERSION" in
    *[!0-9]*) echo "::error::EXPECTED_DB_VERSION '$EXPECTED_DB_VERSION' is not a plain integer — refusing to publish a schema version nobody read"; exit 1;;
  esac
  RELEASE_SCHEMA_LOCAL="$(mktemp -d)/$RELEASE_VERSION"
  printf '%s\n' "$EXPECTED_DB_VERSION" > "$RELEASE_SCHEMA_LOCAL"
fi

# 🚨 THE EXACT-RELEASE SURFACE (policy `exact-release-surface`; Doc/Architecture/SealedPublicationReads).
# The portal surface the release gate links a landed module against is a property of ONE portal
# IMAGE — memex-portal-ai:<release-version>, whose closure carries whichever Plugins commit that
# image was built with — and NOT of the content publication: one core commit (one source sha, one
# framework identity, one `_current`) is baked again and again against images whose module
# closures differ. Reading it from `<identity>/<source>/_current` therefore made the gate judge
# release X against whichever bake moved the shared pointer LAST — and two same-source bakes
# carrying different surfaces cannot be ordered by their source sha, so the slower one won
# (Copilot on #5818, reproduced with a deterministic interleaving). So the surface is published
# keyed by the release it describes, at _releases/_surface/<release-version>, and the gate reads
# the surface of the release it is gating and nothing else. Every writer of one key measured the
# SAME image (the version is minted per run and a reconcile recovers it off the promoted digest),
# so the write order of one key cannot matter, and there is no shared pointer left to race on.
# A SUBDIRECTORY for the same reason as _db: every reader of _releases enumerates FILES as
# version → identity markers. Written only when this run knows its release AND measured a surface;
# the `platform-surface.json` inside the publication stays as a description of the bake and is
# read by no gate.
RELEASE_SURFACE_DIR="_surface"
RELEASE_SURFACE_LOCAL=""
if [ -n "${RELEASE_MARKER_LOCAL:-}" ] && [ "$HAS_SURFACE" = "true" ]; then
  RELEASE_SURFACE_LOCAL="$(mktemp -d)/$RELEASE_VERSION"
  cp "$SURFACE_LOCAL" "$RELEASE_SURFACE_LOCAL"
elif [ -n "${RELEASE_MARKER_LOCAL:-}" ]; then
  echo "::warning::release $RELEASE_VERSION is recorded without its own $SURFACE_FILE (the bake carries none), so the release gate cannot link a landed module against it: every such link is reported as 'could not be determined' for this release."
fi

ensure_directory() { # <account> <share> <dir-path>
  local account="$1" share="$2" dest="$3" path="" part
  # az storage directory create is not recursive and errors on an existing directory on some CLI
  # versions — create each level only when absent.
  local IFS='/'
  for part in $dest; do
    path="${path:+$path/}$part"
    local exists
    exists=$(az storage directory exists --account-name "$account" --share-name "$share" \
      --name "$path" --auth-mode login --backup-intent --query exists -o tsv --only-show-errors)
    if [ "$exists" != "true" ]; then
      az storage directory create --account-name "$account" --share-name "$share" \
        --name "$path" --auth-mode login --backup-intent --only-show-errors > /dev/null
    fi
  done
}

# The version → framework-identity mapping the release gates read (#1754/#1755). Written on every
# run for every target, never gated on the sealed-skip — see the header. The file NAME is the
# platform version and its CONTENT is the identity, so a reader needs one stat plus one read and
# no listing.
publish_release_marker() { # <account> <share> <base>
  local account="$1" share="$2" base="$3"
  local dir="${base:+$base/}prebuilt-bundles/$RELEASES_DIR"
  ensure_directory "$account" "$share" "$dir"
  # The schema file and the release's own surface land BEFORE the marker they describe, so a
  # reader that finds the marker finds them with it (when this run knows them).
  if [ -n "${RELEASE_SCHEMA_LOCAL:-}" ]; then
    ensure_directory "$account" "$share" "$dir/$RELEASE_SCHEMA_DIR"
    az storage file upload --account-name "$account" --share-name "$share" \
      --path "$dir/$RELEASE_SCHEMA_DIR" --source "$RELEASE_SCHEMA_LOCAL" \
      --auth-mode login --backup-intent --only-show-errors > /dev/null
    echo "release schema: $account/$share/$dir/$RELEASE_SCHEMA_DIR/$RELEASE_VERSION → ExpectedDbVersion $EXPECTED_DB_VERSION"
  fi
  if [ -n "${RELEASE_SURFACE_LOCAL:-}" ]; then
    ensure_directory "$account" "$share" "$dir/$RELEASE_SURFACE_DIR"
    az storage file upload --account-name "$account" --share-name "$share" \
      --path "$dir/$RELEASE_SURFACE_DIR" --source "$RELEASE_SURFACE_LOCAL" \
      --auth-mode login --backup-intent --only-show-errors > /dev/null
    echo "release surface: $account/$share/$dir/$RELEASE_SURFACE_DIR/$RELEASE_VERSION ← this run's $SURFACE_FILE ($(wc -c < "$RELEASE_SURFACE_LOCAL" | tr -d ' ') bytes)"
    echo release-surface >> "$OUTCOMES"
  fi
  # Same directory-as---path trick as the sentinel below: the CLI appends the source basename, and
  # the local file is already named after the version.
  az storage file upload --account-name "$account" --share-name "$share" \
    --path "$dir" --source "$RELEASE_MARKER_LOCAL" \
    --auth-mode login --backup-intent --only-show-errors > /dev/null
  echo "release marker: $account/$share/$dir/$RELEASE_VERSION → $IDENTITY"
}

# How `publish_one_target` below ended — `sealed` (this run wrote the sentinel) or `converged` (a
# sibling had already published this exact content, proved on the bytes). A GLOBAL and not a return
# code, because a function on the left of `||` runs with `set -e` SUSPENDED for its whole body: the
# `|| rc=$?` its caller needed for `return 3` is what made every "fatal by set -e" inside it a no-op.
ONE_TARGET_VERDICT=""

# 🚨 A RECORD-LESS publication must not inherit the previous one's record (Copilot on #7423). The
# upload plan only ADDS and OVERWRITES, and the postcondition reads only what the plan names, so a
# flat directory republished by a bake that writes no record (a tag-followed bake, a lane at a ref
# that predates MeshWeaver#7337) would keep the previous bake's platform-set.json under the new
# seal — and every consumer would compose its host on THAT set for bundles it does not describe,
# instead of taking the no-record fallback. So before the upload, while the directory is unsealed,
# the record is removed. A fresh generation directory has none, so there the read answers false.
# The sealed-skip never reaches this function, so an incumbent's record stays with its own bytes.
retire_stale_platform_record() { # <account> <share> <dest-dir>
  local account="$1" share="$2" dest="$3" present
  present=$(az storage file exists --account-name "$account" --share-name "$share" \
    --path "$dest/$PLATFORM_RECORD_FILE" --auth-mode login --backup-intent --query exists -o tsv \
    --only-show-errors) || {
    echo "::error::could not read whether $account/$share/$dest/$PLATFORM_RECORD_FILE exists — this publication writes no platform record, and sealing it over a previous one would hand every consumer a platform these bytes were not baked on. Refusing; nothing is sealed."
    exit 1
  }
  case "$present" in
    false) return 0 ;;
    true)
      az storage file delete --account-name "$account" --share-name "$share" \
        --path "$dest/$PLATFORM_RECORD_FILE" --auth-mode login --backup-intent --only-show-errors > /dev/null
      echo "platform record: removed the previous publication's $account/$share/$dest/$PLATFORM_RECORD_FILE — this publication names no platform, so its consumers take the no-record fallback (MeshWeaver#7337)." ;;
    *)
      echo "::error::'$present' is not an answer to whether $account/$share/$dest/$PLATFORM_RECORD_FILE exists. Refusing; nothing is sealed."
      exit 1 ;;
  esac
}

publish_one_target() { # <account> <share> <dest-dir> <resealing>
  local account="$1" share="$2" dest="$3" resealing="$4"
  # Republishing OVER a sealed directory: UNSEAL first. Readers must never seed a mid-replace
  # mix of old and new bundles under a stale sentinel — deleting the sentinel returns the
  # directory to the not-yet-complete state readers skip, and the re-seal below closes it again.
  if [ "$resealing" = "true" ]; then
    az storage file delete --account-name "$account" --share-name "$share" \
      --path "$dest/$SENTINEL" --auth-mode login --backup-intent --only-show-errors > /dev/null
    echo "unsealed: $account/$share/$dest ($SENTINEL removed — content changed, republishing)"
  fi
  if [ "$HAS_PLATFORM_RECORD" != "true" ]; then
    retire_stale_platform_record "$account" "$share" "$dest"
  fi
  # THE WHOLE PUBLICATION IN ONE PROCESS: every bundle, every module, modules/_index, the markers
  # and the platform surface — the plan built above, in the order they used to go one by one
  # (architecture.txt last; the overlap harness hooks its second publisher onto that order with a
  # pool of 1). The helper creates $dest and $dest/modules first. Every one of these files is
  # strictly BEFORE the sentinel, which is a separate call after the postcondition; the reader
  # contract needs no other ordering. `set -e` stops here on a failed upload, exactly as before.
  upload_plan "$account" "$share" "$dest" "$PLAN"
  echo "module set: $account/$share/$dest/$MODULES_DIR_NAME/$MODULES_INDEX (${#MODULES[@]} bundle(s)); platform surface: $HAS_SURFACE"
  # 🚨 THE POSTCONDITION, between the last content upload and the seal (MeshWeaver#3461). Every
  # file above is read back and must still carry THIS run's digest; a foreign publisher that
  # overwrote any of them makes this refuse, and the directory stays sentinel-less rather than
  # sealed over a mix. See the long note beside verify_publication.
  #
  # rc 2 is the CONVERGENCE verdict: a sibling published this exact content and sealed it while
  # this run was in flight. The target is satisfied and MUST NOT be sealed again — writing our own
  # sentinel over their files would stamp their publication with this run's token and make the
  # next carry-forward read two publications where there is one.
  local verdict=0
  ONE_TARGET_VERDICT=""
  verify_publication "$account" "$share" "$dest" || verdict=$?
  if [ "$verdict" -eq 2 ]; then
    # Named in a global, NOT a return code: the caller does the accounting, and it must be able to
    # tell a seal this run wrote from a publication somebody else made. It used to `return 3`, which
    # forced the caller to write `publish_one_target … || rc=$?` — and a function on the left of `||`
    # runs with `set -e` SUSPENDED for its whole body, so a failed seal upload below printed
    # "sealed:" and was counted as a publication (see the per-target loop).
    ONE_TARGET_VERDICT=converged
    return 0
  fi
  if [ "$verdict" -ne 0 ]; then
    exit 1
  fi
  # LAST write — the atomic completeness marker. Anything that dies before this line leaves the
  # directory sentinel-less: unreadable to portals, re-published wholesale by the next run. A
  # one-line plan through the same uploader, stamped like every other file (the convergence
  # verdict reads the sentinel's digest and token on the next overlapping run).
  printf '%s\t%s\t%s\n' "$SENTINEL" "$SENTINEL_LOCAL" "$(sha256_of "$SENTINEL_LOCAL")" > "$SENTINEL_LOCAL_DIR/seal-plan"
  upload_plan "$account" "$share" "$dest" "$SENTINEL_LOCAL_DIR/seal-plan"
  ONE_TARGET_VERDICT=sealed
  echo "sealed: $account/$share/$dest/$SENTINEL (${#BUNDLES[@]} bundle(s), source ${SOURCE_SHA:-unknown}, platform surface: $HAS_SURFACE)"
}

# Moves the pointer that says which generation applies. The LAST write of a generation publication,
# and the only one a reader has to see for the new publication to become live.
#
# 🚨 Deliberately OUTSIDE the verified manifest, and it is the one file that must be. Everything in
# the manifest is read back and asserted to be this run's bytes immediately before its directory is
# sealed; the pointer is written AFTER that, precisely because it is what CHANGES once the set is
# proven whole. Stamping it would claim it was covered by a postcondition that, by construction, ran
# before it existed.
# 🚨 THE POINTER MUST NEVER MOVE BACKWARDS, AND THE DECISION THAT LET THIS RUN PUBLISH IS ~90 s OLD.
#
# `publish_to_target` resolves LIVE once and asks the never-seal-backwards question there, against
# the publication that was live THEN. Under the flat layout that staleness was covered: a sibling
# that sealed in between wrote the SAME directory, so the byte-level postcondition found another
# run's bytes and refused. Under the generation layout the two runs write DISJOINT directories, so
# there is no mix to refuse — and `move_pointer` would then hand consumers this run's older content:
#
#   A (older content, slow)  resolve LIVE ──────── upload ──────── seal GA ── move _current → GA
#   B (newer content, fast)      resolve LIVE ── upload ── seal GB ── _current → GB
#                                                                        ↑ B is live … then A takes it back
#
# Readers never see a torn directory — they see a COMPLETE publication of older bytes, which is the
# one failure this layout exists to prevent, reached the other way round. So the question is asked
# AGAIN, here, immediately before the one-line write that changes what is served.
#
# 🚨 This is a postcondition, not mutual exclusion — the same thing `verify_publication` says about
# itself, and for the same reason: there is no lease command under either storage group. What it
# buys is that the window shrinks from a whole publication (~90 s) to the gap between this read and
# the pointer upload, and that losing THAT race is no worse than the flat layout's behaviour today.
#
# An unorderable pair keeps today's behaviour (move) and SAYS so, exactly as the decision-time guard
# does — refusing on an unanswerable comparison would mean a run whose content cannot be ordered
# never becomes live at all.
#
# Returns 0 (true) when a NEWER publication became live while this run was in flight.
pointer_moved_past_us() { # <account> <share> <dest>
  local account="$1" share="$2" dest="$3" live_now published_now order
  resolve_publication_dir "$account" "$share" "$dest"
  live_now="$RESOLVED_DIR"
  # No pointer at all (this run is migrating the prefix), or it already names THIS run's
  # generation: there is nothing that could be newer, so there is nothing to order against.
  [ "$live_now" != "$dest" ] || return 1
  [ "${live_now##*/}" != "$PUBLICATION" ] || return 1
  if [ -z "${SOURCE_SHA:-}" ]; then
    # A framework-repo producer has no content identity, so "newer" is not defined for it; the
    # framework identity IS the key and two runs under one identity publish the same surface.
    return 1
  fi
  published_now=$(az storage file download --account-name "$account" --share-name "$share" \
    --path "$live_now/$SOURCE_MARKER" --dest "$SENTINEL_LOCAL_DIR/pointer-$SOURCE_MARKER" \
    --auth-mode login --backup-intent --only-show-errors > /dev/null 2>&1 \
    && tr -d '[:space:]' < "$SENTINEL_LOCAL_DIR/pointer-$SOURCE_MARKER" || echo "")
  rm -f "$SENTINEL_LOCAL_DIR/pointer-$SOURCE_MARKER"
  if [ -z "$published_now" ] || [ "$published_now" = "unknown" ]; then
    echo "::warning::$account/$share: $dest/$POINTER moved to '${live_now##*/}' while this run was in flight, but that generation records no readable $SOURCE_MARKER — this run's pointer move cannot be ordered against it, so it proceeds as before. A generation with no source marker cannot be protected from being replaced."
    return 1
  fi
  order=""
  if [ -n "${GH_TOKEN:-}" ] && [ -n "${BAKE_CONTENT_REPOSITORY:-}" ]; then
    if ! order=$(gh api "repos/$BAKE_CONTENT_REPOSITORY/compare/$SOURCE_SHA...$published_now" --jq .status 2>"$SENTINEL_LOCAL_DIR/pointer-compare.err"); then
      echo "::warning::the compare API refused to order $SOURCE_SHA against $published_now: $(tail -c 400 "$SENTINEL_LOCAL_DIR/pointer-compare.err" | tr '\n' ' ')"
      order=""
    fi
  fi
  if [ "$order" = "ahead" ]; then
    echo "::notice title=Not moving the pointer backwards::$account/$share: while this run was publishing, '${live_now##*/}' became the live publication of $published_now, which is NEWER than this bake's $SOURCE_SHA and contains it. This run's generation $PUBLICATION is sealed and complete on the share, and is deliberately NOT pointed at — moving $POINTER to it would serve older bytes to every reader (MeshWeaver#3461, phase 4). Nothing is lost: the newer publication is live, and this content is contained in it."
    return 0
  fi
  [ -n "$order" ] || echo "::warning::$account/$share: $dest/$POINTER moved to '${live_now##*/}' ($published_now) while this run was in flight and the pair could not be ordered against this bake's $SOURCE_SHA (no GH_TOKEN / BAKE_CONTENT_REPOSITORY, or the compare API refused) — moving the pointer as before. If that publication was newer, this run has just taken it back."
  return 1
}

move_pointer() { # <account> <share> <dest>
  local account="$1" share="$2" dest="$3"
  printf '%s\n' "$PUBLICATION" > "$SENTINEL_LOCAL_DIR/$POINTER"
  # Same directory-as---path shape the sentinel needs: an extensionless --path is re-interpreted as
  # a DIRECTORY by the CLI, which then appends the source basename.
  az storage file upload --account-name "$account" --share-name "$share" \
    --path "$dest" --source "$SENTINEL_LOCAL_DIR/$POINTER" \
    --auth-mode login --backup-intent --only-show-errors > /dev/null
  echo "pointer: $account/$share/$dest/$POINTER -> $PUBLICATION (this publication is now the live one)"
}

# ══════════════════ PHASE 5 — DISPOSING OF THE FLAT COMPATIBILITY COPY (MeshWeaver#3461) ══════════════════
#
# Until phase 5 a generation publication ALSO rewrote `<identity>/<source>/` itself in place, for
# portal images that predate pointer resolution (phase 1, a4109d422). Measured 2026-09-17 against
# the five `Hosting/Deployment` records on the control instance, no deployed reader predates it
# (build and memex-cloud at c84c6c055, memex at afde4eabe/43915af5c, fabrikam at 67cbbe0ee, globex
# has no estate yet), and a framework identity moves on every core commit, so no older image
# resolves a directory a current publisher writes. The copy had one remaining effect: it was
# replaced IN PLACE, so it still raced, and it was the last reason a publish went red on an overlap.
#
# 🚨 "STOP WRITING IT" WOULD HAVE BEEN THE WRONG PHASE 5, and it is the obvious one. The copy already
# on the share would stay there SEALED and COMPLETE while `_current` moved past it — and every reader
# falls back to the source directory on a pointer it cannot follow (a torn read of `_current` while
# it is being replaced: `az storage file upload` is create-then-put-range). That fallback would then
# serve a publication frozen on the day phase 5 landed — self-consistent, sealed, older every hour,
# and permanent rather than bounded by one publication: this issue's own failure mode, reached from a
# third side. So the copy is DISPOSED OF, by the publisher that makes it obsolete:
#
#   1. only once `_current` has been MOVED and READ BACK naming a sealed generation — `pointer_is_live`.
#      A reader must never be left with neither: at every instant before the seal below goes, the
#      flat copy is still sealed; at every instant after, the pointer already names a sealed
#      generation. A pointer that did not land (the CLI has reported success for a file it did not
#      store, measured on this share 2026-09-08) disposes of NOTHING and fails the target.
#   2. `_complete` FIRST, alone. Removing the seal turns the prefix from "a complete, older
#      publication" into "being republished" — the state every reader already backs off from (the
#      seeder compiles, the registry answers 503 + Retry-After, the availability and compose readers
#      refuse). If that one delete fails, nothing else is touched and the target fails.
#   3. then the files, and only files positively identified as the flat publication; see
#      `publish-bake-files.py dispose`. A left-over after step 2 is storage, not a publication.
#
# Incremental and per prefix, deliberately: no sweep of the share. A prefix that is never published
# again keeps its flat copy, which is exactly right — an identity nothing publishes any more is the
# one an old image's reader could still be resolving, and retention collects it with its identity.
#
# 🚨 A superseded run (`pointer_moved_past_us`) disposes of nothing. It returns before the pointer, so
# it never reaches here — and it must not: the newer run it lost to owns the prefix, and may be a
# publisher still refreshing the flat copy (a reconcile run at an older platform-ref) whose seal this
# run would otherwise tear out from under it.
# 🚨 THIS RUN'S OWN GENERATION, not "some sealed generation" — Copilot's review of the phase-5 PR,
# and it is the finding that matters most here. The read-back exists because the CLI has reported
# SUCCESS for a file it never stored (39 of 45, 2026-09-08), and in exactly that case the PREVIOUS
# pointer is still in place: it resolves to the previous sealed generation, so a check that only
# asked "does `_current` name a sealed generation" passes, counts this run as published, and deletes
# the flat copy for a publication that never became live. The comparison is therefore against
# `$dest/$PUBLICATION`; anything else is handled by the caller, which can tell a sibling that moved
# the pointer PAST us (a superseded run, nothing to do) from our own write not landing (red).
pointer_is_live() { # <account> <share> <dest> — true when `_current` resolves to THIS run's SEALED generation
  local account="$1" share="$2" dest="$3" sealed
  resolve_publication_dir "$account" "$share" "$dest"
  if [ "$RESOLVED_DIR" != "$dest/$PUBLICATION" ]; then
    return 1
  fi
  sealed=$(az storage file exists --account-name "$account" --share-name "$share" \
    --path "$RESOLVED_DIR/$SENTINEL" --auth-mode login --backup-intent --query exists -o tsv \
    --only-show-errors 2>/dev/null || echo "unknown")
  [ "$sealed" = "true" ]
}

dispose_flat_copy() { # <account> <share> <dest> — ONLY after pointer_is_live answered true
  local account="$1" share="$2" dest="$3"
  echo "flat copy: $account/$share/$dest/$POINTER names this run's generation $PUBLICATION, sealed — disposing of the flat compatibility copy beside it, $SENTINEL first (MeshWeaver#3461 phase 5)."
  # The patterns are the flat publication's OWN file set, spelled from the names this script
  # publishes, so they cannot drift from it. `*.zip` rather than this bake's bundle names: a flat
  # copy written by an earlier publication may list a bundle this one no longer carries.
  "$PYTHON" "$HELPER" dispose --account "$account" --share "$share" --dest "$dest" \
    --keep "$POINTER" \
    --match '*.zip' \
    --match "$MODULES_DIR_NAME/*.module.nupkg" \
    --match "$MODULES_DIR_NAME/$MODULES_INDEX" \
    --match "$SOURCE_MARKER" \
    --match "$SURFACE_FILE" \
    --match "$PACKAGES_FILE" \
    --match "$PLATFORM_RECORD_FILE" \
    --match "$REPO_MARKER" \
    --match "$ARCH_MARKER" \
    --workers "$PUBLISH_BAKE_UPLOAD_WORKERS" < /dev/null
}

# ONE publication, in whichever layout this caller selected. Everything above this function writes
# ONE directory; this is the only place that knows there can be two.
#
# At `generation` the order is load-bearing and is the whole safety argument:
#
#   1. the generation directory — a fresh path named by this run's publication token, so NO other
#      publisher can be writing it. The #3496 postcondition still runs there and still refuses, but
#      it now asserts something that cannot fail for the reason it was written for.
#   2. the pointer — so a reader either sees the previous generation (intact, sealed, still on the
#      shelf) or this one, and never a directory being filled in. A refusal at 1 fails the target
#      before this, so a run that could not prove its publication never becomes the live one.
#   3. the flat compatibility copy is DISPOSED OF (phase 5, above) — after the pointer, never before.
#      Until phase 5 this step REFRESHED the copy in place, which was the last in-place write of a
#      generation publication and therefore the last thing that raced.
#
# 🚨 RETENTION OF GENERATIONS IS NOT HERE: generations accumulate (~45 small files each) until the
# portal's own `PrebuiltBundleStore` sweep removes the ones nothing names — it holds the consumer
# inventory this publisher does not. The one thing this function deletes is the flat copy its own
# pointer has just made unreachable.
publish_publication() { # <account> <share> <dest> <live-was-sealed>
  local account="$1" share="$2" dest="$3" resealing="$4" generation
  if [ "$PUBLICATION_LAYOUT" = "flat" ]; then
    publish_one_target "$account" "$share" "$dest" "$resealing"
    if [ "$ONE_TARGET_VERDICT" = "converged" ]; then echo converged >> "$OUTCOMES"; else echo published >> "$OUTCOMES"; fi
    return 0
  fi
  generation="$dest/$PUBLICATION"
  echo "generation layout: $account/$share/$dest — publishing into $PUBLICATION/ (a path no other publisher writes), then $POINTER, then disposing of the flat compatibility copy ($SENTINEL first)."
  publish_one_target "$account" "$share" "$generation" false
  if [ "$ONE_TARGET_VERDICT" != "sealed" ]; then
    # A directory named by THIS run's token has no other writer, so nothing else can have sealed it;
    # a verdict other than `sealed` here is a defect, and pointing at the directory would serve it.
    echo "::error::$account/$share/$generation ended '${ONE_TARGET_VERDICT:-<no verdict>}', not sealed by this run — a generation directory has no other writer, so this is not a publication to point at. Refusing to move $POINTER."
    exit 1
  fi
  # 🚨 Asked again here, ~90 seconds after `publish_to_target` asked it: a newer publication may
  # have become live while this generation was being uploaded and verified. Pointing at this one
  # would then serve OLDER bytes, whole and sealed — see pointer_moved_past_us.
  if pointer_moved_past_us "$account" "$share" "$dest"; then
    # The generation stays on the share, sealed and complete, named by nothing. That is exactly the
    # state retention is defined over (unreachable ⇒ collectable once past the window), so it costs
    # storage for at most the retention window and is never served.
    # 🚨 And the flat copy is deliberately NOT touched — see the phase-5 note above.
    echo superseded >> "$OUTCOMES"
    return 0
  fi
  move_pointer "$account" "$share" "$dest"
  # 🚨 READ BACK, never trusted from the upload's exit code: the CLI has reported success for files
  # it did not store on this share (39 of 45, 2026-09-08). A pointer that did not land means this
  # publication is NOT live — so it is not counted as published, and the flat copy, which may be the
  # only sealed publication a reader of this prefix has, is not touched.
  if ! pointer_is_live "$account" "$share" "$dest"; then
    # 🚨 TWO CAUSES, one reading, and they want opposite outcomes. Either a SIBLING moved the pointer
    # onto a NEWER publication in the moment between our write and this read — in which case nothing
    # is wrong, that run owns the prefix and its own disposal, and this run is `superseded` exactly
    # as the pre-pointer check reports it — or OUR write did not land, which is the case the read-back
    # exists for and is RED. `pointer_moved_past_us` is the same ordering question asked of the same
    # compare API, so the two are separated by evidence rather than by a guess.
    if pointer_moved_past_us "$account" "$share" "$dest"; then
      echo "::notice title=A newer publication took the pointer after this one moved it::$account/$share/$dest/$POINTER now names '${RESOLVED_DIR##*/}', whose content is newer than this bake's ${SOURCE_SHA:-unknown} and contains it. This run's generation $PUBLICATION is sealed and complete on the share and is not pointed at; the flat compatibility copy is left to the run that owns the prefix (MeshWeaver#3461 phase 5)."
      echo superseded >> "$OUTCOMES"
      return 0
    fi
    echo "::error title=The pointer did not land — nothing disposed of::$account/$share/$dest/$POINTER does not resolve to THIS run's sealed generation $PUBLICATION after this run moved it (it resolves to '${RESOLVED_DIR##*/}', and no newer publication could be established there). This publication is not live, and the flat compatibility copy is left exactly as it is: removing it now could leave a reader with NEITHER publication. The generation $PUBLICATION is sealed on the share; re-run once the share answers (MeshWeaver#3461 phase 5)."
    exit 1
  fi
  # Recorded before the disposal: the publication IS live at this point, for every reader that
  # follows the pointer. A failed disposal leaves that true and still fails the target.
  echo published >> "$OUTCOMES"
  dispose_flat_copy "$account" "$share" "$dest"
  return 0
}

# 🚨 PER-TARGET ISOLATION (Plugins #2682, 2026-08-30). Each target is published in its OWN subshell:
# a failure — an unreadable marker, a share that no longer exists, an upload that dies — fails THAT
# target and the loop moves on, so a dead entry in BAKE_PUBLISH_TARGETS can no longer starve the
# live ones. It is NOT a skip: every failed target is named at the end and the script exits 1. For
# three days every Plugins main bake sealed the two live shares and then died on the third (a torn-
# down instance's share, gone from the storage account) — whether anything sealed was ordering luck.
# The refusals inside stay exactly as strict (an unreadable marker is still not an absent one); only
# their blast radius shrinks from "the whole publication" to "this target".
OUTCOMES="$SENTINEL_LOCAL_DIR/outcomes"
: > "$OUTCOMES"
# The per-target subshell's EXIT trap (MeshWeaver#6877). 🚨 A release that FAILS fails the target
# (Copilot's review of #6878): a lease left behind is infinite, every later publisher of the prefix
# would wait out its whole bound on it, and a receipt that reads "published" over that is exactly
# the silent shape this lane refuses. The ORIGINAL failure, when there was one, is preserved.
release_lock_on_exit() {
  local rc=$?
  if ! "$PYTHON" "$HELPER" lock release --account "$ACCOUNT" --share "$SHARE" --path "$LOCK_PATH" \
       --holder "$LOCK_HOLDER" < /dev/null; then
    echo "::error::the publication lock $ACCOUNT/$SHARE/$LOCK_PATH could not be released — failing this target: until it is released or recovered as abandoned, every other publisher of this prefix waits on it."
    [ "$rc" -ne 0 ] || rc=1
  fi
  exit "$rc"
}

# Orders two upstream keys (THE UPSTREAM MARKER) of ONE commit: `behind` when every source the two
# share is at the same or an OLDER generation in <ours> and at least one is older, `ahead` for the
# mirror, otherwise `different` (mixed, a source in one key only, or a generation without a run
# number — a flat publication). A generation leaf ends `-<run id>-<attempt>`; run ids grow. Only
# `behind` skips, so an ordering that cannot be made republishes, as the commit order above does.
upstream_order() { # <ours> <theirs>
  python3 - "$1" "$2" <<'PY'
import re, sys
def parse(text):
    out = {}
    for line in text.splitlines():
        line = line.strip()
        if not line or "=" not in line:
            continue
        src, rest = line.split("=", 1)
        gen = rest.split("@", 1)[1] if "@" in rest else ""
        m = re.search(r"-(\d+)-(\d+)$", gen)
        out[src] = (int(m.group(1)), int(m.group(2))) if m else None
    return out
ours, theirs = parse(sys.argv[1]), parse(sys.argv[2])
if set(ours) != set(theirs) or any(v is None for v in list(ours.values()) + list(theirs.values())):
    print("different"); sys.exit(0)
older = any(ours[k] < theirs[k] for k in ours)
newer = any(ours[k] > theirs[k] for k in ours)
print("behind" if older and not newer else "ahead" if newer and not older else "different")
PY
}

publish_to_target() { # <target> — called in a SUBSHELL by the loop below: `exit 1` fails this target only
  local target="$1"
  ACCOUNT="${target%%/*}"
  REST="${target#*/}"
  SHARE="${REST%%/*}"
  BASE=""
  case "$REST" in */*) BASE="${REST#*/}";; esac
  if [ -z "$ACCOUNT" ] || [ -z "$SHARE" ] || [ "$ACCOUNT" = "$target" ]; then
    echo "::error::malformed BAKE_PUBLISH_TARGETS entry '$target' — expected <account>/<share>[/<base-path>]"
    exit 1
  fi
  # 🚨 BEFORE the sealed-skip below, which `continue`s past everything that follows it. The
  # version → identity mapping must land on EVERY run — including the (common) run whose bundles
  # are already published — or the release gates would hold every environment on a release that is
  # perfectly fine, and an environment frozen for weeks is its own outage. A failure here is fatal
  # by `set -e`, deliberately: a silently missing marker holds everything.
  if [ -n "${RELEASE_MARKER_LOCAL:-}" ]; then
    publish_release_marker "$ACCOUNT" "$SHARE" "$BASE"
    echo marker >> "$OUTCOMES"
  fi
  DEST="${BASE:+$BASE/}prebuilt-bundles/$IDENTITY/$SOURCE"
  # 🚨 ONE PUBLISHER PER PREFIX AT A TIME (MeshWeaver#6877) — taken BEFORE the first read of the
  # prefix, so every decision below (which publication is live, is it sealed, from which source,
  # skip / supersede / republish) is made on a shelf no other publisher is changing. Everything
  # further down was single-writer-safe and nothing more, and the postconditions that guard it can
  # only REFUSE an interleaving, never let two overlapping runs both succeed: on 2026-10-16 two core
  # CD runs (38916674091, 38916358387) published the SAME content to one target; both read "sealed
  # from an older source, republish", the faster one removed `_complete`, and the slower one's own
  # unseal then failed `ResourceNotFound` — a red CD for a target that was alive and, seconds later,
  # correctly sealed. Serialised, the second run reads the first one's seal and reports `already`.
  #
  # The lock is a lease on ONE file beside the source directories, `<identity>/_publishing.<source>`:
  # outside the publication (no reader lists it: readers resolve `<identity>/<source>/`, retention
  # attributes only files under a source directory) and outside every generation. Waiting is
  # bounded and red when exceeded; an abandoned lease is recovered only on evidence, by releasing THAT holder's lease — see `cmd_lock` in
  # publish-bake-files.py. Released by this subshell's EXIT trap on every path out of this function.
  #
  # A workflow that must hold the prefix ACROSS steps (a carry-forward reads the live publication
  # before this script runs) takes the lock itself and passes its token as BAKE_PUBLISH_LOCK_HOLDER;
  # this run then PROVES it holds the lock under that token instead of acquiring, and leaves the
  # release to that workflow.
  LOCK_PATH="${BASE:+$BASE/}prebuilt-bundles/$IDENTITY/_publishing.$SOURCE"
  if [ -n "${BAKE_PUBLISH_LOCK_HOLDER:-}" ]; then
    "$PYTHON" "$HELPER" lock check --account "$ACCOUNT" --share "$SHARE" --path "$LOCK_PATH" \
      --holder "$BAKE_PUBLISH_LOCK_HOLDER" < /dev/null
  else
    # The release is armed BEFORE the acquire (Copilot's review of #6878): an acquire whose lease
    # landed but which failed before reporting success would otherwise exit this subshell with no
    # cleanup installed, leaving an infinite lease behind. The release names this holder's own lease
    # id, so on a lease this run never got it is a named no-op.
    trap release_lock_on_exit EXIT
    "$PYTHON" "$HELPER" lock acquire --account "$ACCOUNT" --share "$SHARE" --path "$LOCK_PATH" \
      --holder "$LOCK_HOLDER" < /dev/null
  fi
  # 🚨 WHICH DIRECTORY IS ALREADY PUBLISHED, resolved by the SAME rules the portal readers use
  # (MeshWeaver#3461). Every question below — which architecture published, is it sealed, from which
  # source commit, does it carry a module set — is a question about the LIVE publication, and under
  # the generation layout that is a subdirectory the pointer names, not the prefix itself. Asking
  # the prefix would answer from the flat compatibility copy while portals served the generation:
  # the writer and the readers would disagree about what is published, which is the silent stale
  # serve this layout exists to prevent. In the flat layout there is no pointer, LIVE == DEST, and
  # every read below is byte-identical to what it has always been.
  resolve_publication_dir "$ACCOUNT" "$SHARE" "$DEST"
  LIVE="$RESOLVED_DIR"
  if [ "$LIVE" != "$DEST" ]; then
    echo "::notice::$ACCOUNT/$SHARE: $DEST/$POINTER names '${LIVE##*/}' — reading the live publication from there."
    # 🚨 THE LAYOUT IS A PROPERTY OF THE PREFIX, NOT OF THIS CALLER — the half-migration this
    # lane's own `publication-layout` description tells operators to avoid, made IMPOSSIBLE here
    # instead of merely forbidden (MeshWeaver#3461, phase 4).
    #
    # A live pointer means some producer of this prefix already writes generations. A run that
    # then published FLAT would write the prefix while every pointer-following reader kept
    # resolving the generation — so it would seal a publication nobody serves and report success,
    # or skip against a directory it is not writing. "A stale serve with nothing red anywhere",
    # in that description's words.
    #
    # Discovering the layout rather than declaring it is what removes the coordination: the two
    # producers of prebuilt-bundles/<identity>/plugins live in TWO REPOSITORIES and cannot merge
    # atomically, so the flip MUST pass through a mixed state. Here the first producer to flip
    # migrates the prefix and every other producer follows on its next publish, in whichever
    # order they merge — no red in anyone else's repository, and no window in which a reader is
    # sent to bytes no publisher considers current.
    #
    # 🚨 Deliberately NOT "delete the pointer and take the prefix back". That inverts the layout
    # on a prefix another producer has already migrated, and it can move consumers BACKWARDS: a
    # run that finds an older flat copy (or, since phase 5, none at all) could skip, retire a NEWER
    # generation, and expose the older bytes — or nothing. Going forward is always safe; going back
    # is not.
    #
    # Everything below is unchanged: LIVE stays the generation the pointer names, so every
    # already-published / architecture / source-commit / module-set decision still reads the
    # publication consumers are actually being served.
    if [ "$PUBLICATION_LAYOUT" = "flat" ]; then
      echo "::warning::$ACCOUNT/$SHARE: $DEST is on the GENERATION layout ($POINTER names '${LIVE##*/}') but this caller passes publication-layout: flat. Publishing a generation, because the layout belongs to the prefix: a flat publication here would be written where no pointer-following reader resolves it. Pass publication-layout: generation on this caller to make it explicit (MeshWeaver#3461, phase 4)."
      PUBLICATION_LAYOUT=generation
    fi
  fi
  # "Rebuild only when we need to" applies to the publish too (#1660 WS3), but the key is
  # CONTENT × FRAMEWORK: a sealed directory is already-published only when the framework
  # identity (the directory) AND the source commit (the marker) both match. A framework-only
  # skip would freeze a node repo's FIRST publication for the whole framework release — every
  # later content merge resolves the same framework identity, finds the seal, and ships nothing.
  #
  # 🚨 The skip keys on the _complete SENTINEL, never on "any file exists": the sentinel is
  # written LAST, after every bundle uploaded, so a publish that died mid-way (cancelled run,
  # network fault) leaves a directory WITHOUT it — and the next publish re-uploads everything
  # (idempotent overwrites) instead of freezing the identity incomplete forever. The read side
  # (ShippedPrebuiltBundles.SeedPublishedRoot) honours the same contract: a source directory
  # without its sentinel is never seeded.
  # 🚨 CROSS-ARCHITECTURE GUARD — runs BEFORE the skip/reseal decision below, because the SKIP is
  # itself one of the two silent failures: a second architecture publishing the same source commit
  # under a g<sha> identity would be told "already published" and ship nothing, leaving its pods to
  # adopt the other architecture's bytes. Refusing is always safe (the lane fails, an operator
  # reads why); overwriting or skipping is not.
  #
  # Deliberately NOT a skip and NOT a warning. A warning here would be read as noise by the one
  # run that most needs to stop, and a skip is the defect.
  # 🚨 EXISTENCE FIRST, and fail CLOSED. Reading the marker with `download … || echo ""` would
  # turn every failure — a transient fault, an expired credential, a CLI error — into "no marker
  # recorded", which is the one answer that lets the publish proceed. A guard whose error path is
  # indistinguishable from its permissive path is not a guard.
  arch_exists=$(az storage file exists --account-name "$ACCOUNT" --share-name "$SHARE" \
    --path "$LIVE/$ARCH_MARKER" --auth-mode login --backup-intent --query exists -o tsv \
    --only-show-errors 2>/dev/null || echo "unknown")
  if [ "$arch_exists" != "true" ] && [ "$arch_exists" != "false" ]; then
    echo "::error::could not determine whether $ACCOUNT/$SHARE holds $LIVE/$ARCH_MARKER (az returned no usable answer). Refusing rather than assuming the marker is absent — that assumption is what would let one architecture overwrite another's publication."
    exit 1
  fi
  published_arch=""
  if [ "$arch_exists" = "true" ]; then
    if ! az storage file download --account-name "$ACCOUNT" --share-name "$SHARE" \
        --path "$LIVE/$ARCH_MARKER" --dest "$SENTINEL_LOCAL_DIR/remote-$ARCH_MARKER" \
        --auth-mode login --backup-intent --only-show-errors > /dev/null 2>&1; then
      echo "::error::$LIVE/$ARCH_MARKER EXISTS under $ACCOUNT/$SHARE but could not be read. Refusing: an unreadable marker is not an absent one."
      exit 1
    fi
    published_arch="$(tr -d '[:space:]' < "$SENTINEL_LOCAL_DIR/remote-$ARCH_MARKER")"
    rm -f "$SENTINEL_LOCAL_DIR/remote-$ARCH_MARKER"
    if [ -z "$published_arch" ]; then
      echo "::error::$LIVE/$ARCH_MARKER under $ACCOUNT/$SHARE is present but EMPTY — the incumbent's architecture cannot be established, so this publication cannot be proven safe. Refusing."
      exit 1
    fi
  fi
  if [ -n "$published_arch" ] && [ "$published_arch" != "$BAKE_ARCHITECTURE" ]; then
    echo "::error::$ACCOUNT/$SHARE holds a publication under $LIVE built for '$published_arch', but this bake is '$BAKE_ARCHITECTURE'. One framework identity cannot hold two architectures: the reference assemblies differ, so pods resolving this identity would adopt bytes they did not build against (TypeLoadException inside a collectible ALC at activation). This means the identity is architecture-INDEPENDENT — a g<sha> commit stamp rather than an s<hash> surface hash — so the two lanes need distinct identities before both can publish. Refusing rather than overwriting '$published_arch'."
    exit 1
  fi
  complete=$(az storage file exists --account-name "$ACCOUNT" --share-name "$SHARE" \
    --path "$LIVE/$SENTINEL" --auth-mode login --backup-intent --query exists -o tsv \
    --only-show-errors 2>/dev/null || echo false)
  # An incumbent with NO architecture marker predates this recording, and the only lane that has
  # ever published is amd64 — so it is treated as linux-x64.
  if [ -z "$published_arch" ] && [ "$complete" = "true" ]; then
    if [ "$BAKE_ARCHITECTURE" = "linux-x64" ]; then
      # 🚨 BACKFILL, and it must happen HERE — before the sealed-skip below, which `continue`s.
      # Without it the two rules deadlock: the arm64 lane refuses an unmarked incumbent and points
      # at this lane to stamp it, while this lane recognises its own publication, skips, and never
      # writes the marker — so the arm64 lane is blocked forever by an instruction that can never
      # be carried out. Stamping is safe precisely because the refusal below is sound: only the
      # amd64 lane has ever published, and this IS that lane.
      #
      # 🚨 Deliberately NOT the stamped uploader (`upload_plan`): this writes onto a publication that is NOT
      # this run's, so stamping it with this run's `publication` token would be a lie — a later
      # verification would read one of somebody else's files as ours. It is safe to leave
      # unstamped because it only ever runs on a directory that IS sealed (`complete = true`), and
      # a publisher that is mid-flight has removed the sentinel — so no concurrent
      # `verify_publication` can be looking at this file while it is written. If this run goes on
      # to republish, `publish_one_target` overwrites it stamped a moment later.
      az storage file upload --account-name "$ACCOUNT" --share-name "$SHARE" \
        --path "$LIVE" --source "$ARCH_MARKER_LOCAL" \
        --auth-mode login --backup-intent --only-show-errors > /dev/null
      echo "::notice::stamped $LIVE/$ARCH_MARKER = $BAKE_ARCHITECTURE on a pre-existing publication (it predates architecture recording). Another architecture can now establish whether it may publish under this identity."
      published_arch="$BAKE_ARCHITECTURE"
    else
      echo "::error::$ACCOUNT/$SHARE holds a COMPLETE publication under $LIVE with no $ARCH_MARKER — it predates architecture recording, so it can only be the linux-x64 lane. This bake is '$BAKE_ARCHITECTURE' and would overwrite it. The next linux-x64 publication to this target stamps the marker automatically (even when it skips the bundles); retry after it has run."
      exit 1
    fi
  fi
  resealing=false
  if [ "$complete" = "true" ]; then
    published_sha=$(az storage file download --account-name "$ACCOUNT" --share-name "$SHARE" \
      --path "$LIVE/$SOURCE_MARKER" --dest "$SENTINEL_LOCAL_DIR/remote-$SOURCE_MARKER" \
      --auth-mode login --backup-intent --only-show-errors > /dev/null 2>&1 \
      && tr -d '[:space:]' < "$SENTINEL_LOCAL_DIR/remote-$SOURCE_MARKER" || echo "")
    # A publication sealed before module sealing existed has no modules/_index. Under the current
    # contract that publication is INCOMPLETE — a consumer cannot compose from it — so it is
    # republished even when the content is unchanged. This is what converges the fleet (#2698):
    # the next bake of each source re-seals it WITH its module set, and nothing is done by hand.
    module_set=$(az storage file exists --account-name "$ACCOUNT" --share-name "$SHARE" \
      --path "$LIVE/$MODULES_DIR_NAME/$MODULES_INDEX" --auth-mode login --backup-intent --query exists -o tsv \
      --only-show-errors 2>/dev/null || echo unknown)
    if [ "$module_set" != "true" ]; then
      echo "sealed publication under $LIVE carries no $MODULES_DIR_NAME/$MODULES_INDEX (exists=$module_set) — it predates module sealing; republishing WITH the module set."
      echo "→ $ACCOUNT/$SHARE: $DEST (${#BUNDLES[@]} bundle(s), ${#MODULES[@]} module(s))"
      publish_publication "$ACCOUNT" "$SHARE" "$DEST" true
      return 0
    fi
    # 🚨 A TARGET THAT ALREADY HOLDS THIS PUBLICATION IS AN OUTCOME, AND IT HAS TO BE COUNTED
    # (#4247). These two branches skip because the target is ALREADY SEALED ON THIS CONTENT — the
    # publication reached it, just not in this run — and they used to record NOTHING. The receipt
    # then read `targets-published=0 targets-converged=0 release-markers=2`, which is
    # indistinguishable from "this publication reached no target at all", and both readers got it
    # wrong: a human read two such receipts (main-cd #8457 and #8459, both on cdb2878bb, where the
    # log says twice "holds a COMPLETE publication of THIS content … already published; skipping")
    # as a bake that wrote release markers for a publication that reached zero targets, and
    # `resolve-platform.py --verify-source` — which refuses a receipt whose published+converged is
    # zero — PASSED BOTH SETS OVER as unattributable. A correct skip must not render as a failed
    # publication; `already` is what tells them apart.
    # The upstream half of the key (THE UPSTREAM MARKER): what the sealed publication composed.
    # Read only when this bake HAS upstreams; absent on the shelf reads as "" (a publication sealed
    # before the marker existed), which differs from any non-empty key and so republishes ONCE.
    # 🚨 Fail CLOSED towards publishing: an unreadable marker is "", never "equal".
    published_upstreams=""
    if [ "$HAS_UPSTREAMS" = "true" ]; then
      # EXISTENCE FIRST, as for the architecture marker: absent is "" (sealed before the marker),
      # an unanswerable or unreadable marker REFUSES this target rather than guessing either way.
      up_exists=$(az storage file exists --account-name "$ACCOUNT" --share-name "$SHARE" \
        --path "$LIVE/$UPSTREAM_MARKER" --auth-mode login --backup-intent --query exists -o tsv \
        --only-show-errors) || up_exists="unknown"
      case "$up_exists" in
        false) ;;
        true)
          if ! az storage file download --account-name "$ACCOUNT" --share-name "$SHARE" \
              --path "$LIVE/$UPSTREAM_MARKER" --dest "$SENTINEL_LOCAL_DIR/remote-$UPSTREAM_MARKER" \
              --auth-mode login --backup-intent --only-show-errors > /dev/null; then
            echo "::error::$LIVE/$UPSTREAM_MARKER EXISTS under $ACCOUNT/$SHARE but could not be read. Refusing: an unreadable upstream key cannot be compared."
            exit 1
          fi
          published_upstreams=$(sed 's/[[:space:]]*$//; /^$/d' "$SENTINEL_LOCAL_DIR/remote-$UPSTREAM_MARKER" | LC_ALL=C sort -u)
          rm -f "$SENTINEL_LOCAL_DIR/remote-$UPSTREAM_MARKER" ;;
        *)
          echo "::error::could not determine whether $ACCOUNT/$SHARE holds $LIVE/$UPSTREAM_MARKER (az answered '$up_exists'). Refusing rather than assuming it is absent or equal."
          exit 1 ;;
      esac
    fi
    if [ -n "${SOURCE_SHA:-}" ] && [ "$published_sha" = "$SOURCE_SHA" ] \
        && [ "$published_upstreams" = "$UPSTREAM_KEY" ]; then
      echo "::notice::$ACCOUNT/$SHARE holds a COMPLETE publication of THIS content under $LIVE (sentinel present, source $published_sha$([ "$HAS_UPSTREAMS" = "true" ] && echo ", the same upstream publications")) — already published; skipping."
      echo already >> "$OUTCOMES"
      return 0
    fi
    if [ -n "${SOURCE_SHA:-}" ] && [ "$published_sha" = "$SOURCE_SHA" ]; then
      # SAME commit, DIFFERENT upstreams. Never seal backwards on the upstream axis either: when
      # every upstream the shelf composed is at least as new as ours (generation run number) and
      # one is newer, a later run of this commit already sealed against newer upstreams.
      order=$(upstream_order "$UPSTREAM_KEY" "$published_upstreams")
      if [ "$order" = "behind" ]; then
        echo "::notice::$ACCOUNT/$SHARE: the sealed publication under $LIVE is of this same commit $SOURCE_SHA but composed NEWER upstream publications ($(printf '%s' "$published_upstreams" | tr '\n' ' ')) than this bake ($(printf '%s' "$UPSTREAM_KEY" | tr '\n' ' ')) — a later run sealed first. Not sealing backwards; skipping."
        echo superseded >> "$OUTCOMES"
        return 0
      fi
      echo "sealed publication under $LIVE is of this same commit $SOURCE_SHA but composed other upstream publications (${published_upstreams:-<unrecorded>}) than this bake ($(printf '%s' "$UPSTREAM_KEY" | tr '\n' ' ')) — the types that compile upstream source carry other fingerprints; republishing ($order)."
      echo "→ $ACCOUNT/$SHARE: $DEST (${#BUNDLES[@]} bundle(s), ${#MODULES[@]} module(s))"
      publish_publication "$ACCOUNT" "$SHARE" "$DEST" true
      return 0
    fi
    if [ -z "${SOURCE_SHA:-}" ]; then
      # No content identity given (framework-repo producer): the framework identity IS the
      # content key, so a sealed directory is already this publication.
      echo "::notice::$ACCOUNT/$SHARE holds a COMPLETE publication under $LIVE ($SENTINEL present) — surface unchanged, bake already published; skipping."
      echo already >> "$OUTCOMES"
      return 0
    fi
    # 🚨 NEVER SEAL BACKWARDS (per-module deploy, maintainer 2026-09-11). A repo on per-module deploy
    # never cancels a push run on its trunk, so two runs can reach this point in either order. When
    # the sealed commit is NEWER than this bake's and contains it, republishing would move every
    # instance's sources BACKWARDS (SealedSyncGate holds a repository's sources at the sealed commit)
    # until the next seal. bake-scope.sh asks this when the bake is narrowed; this is the write-time
    # repeat, because a newer run can seal while this one is still baking. `ahead` = the sealed
    # commit is ahead of this one. A comparison that cannot be made keeps today's behaviour
    # (republish) and SAYS so — it never skips on a guess.
    if [ -n "$published_sha" ] && [ "$published_sha" != "unknown" ]; then
      order=""
      if [ -n "${GH_TOKEN:-}" ] && [ -n "${BAKE_CONTENT_REPOSITORY:-}" ]; then
        # The refusal's own words go to the log: an unorderable pair must say WHY it was unorderable.
        if ! order=$(gh api "repos/$BAKE_CONTENT_REPOSITORY/compare/$SOURCE_SHA...$published_sha" --jq .status 2>"$SENTINEL_LOCAL_DIR/compare.err"); then
          echo "::warning::the compare API refused to order $SOURCE_SHA against $published_sha: $(tail -c 400 "$SENTINEL_LOCAL_DIR/compare.err" | tr '\n' ' ')"
          order=""
        fi
      fi
      if [ "$order" = "ahead" ]; then
        echo "::notice::$ACCOUNT/$SHARE: the sealed publication under $LIVE is from $published_sha, which is NEWER than this bake's $SOURCE_SHA and contains it — a later run sealed first. Not sealing backwards; skipping."
        # SUPERSEDED, not `already`: the target holds a NEWER publication, so THIS content is not
        # what it serves. That is the same state the upload-time race records below, and the
        # distinction is load-bearing for the receipt's reader — `already` says the set is live
        # there, `superseded` says a newer one is.
        echo superseded >> "$OUTCOMES"
        return 0
      fi
      [ -n "$order" ] || echo "::warning::could not order the sealed $published_sha against this bake's $SOURCE_SHA (no GH_TOKEN / BAKE_CONTENT_REPOSITORY, or the compare API refused) — republishing as before."
    fi
    resealing=true
    echo "sealed publication under $LIVE is from source '${published_sha:-<unrecorded>}' but this bake is from '$SOURCE_SHA' — republishing."
  fi
  echo "→ $ACCOUNT/$SHARE: $DEST (${#BUNDLES[@]} bundle(s), ${#MODULES[@]} module(s))"
  publish_publication "$ACCOUNT" "$SHARE" "$DEST" "$resealing"
}

# 🚨 THE SUBSHELL MUST NOT RUN AS A CONDITION, and for two weeks it did (#3461 phase 5, found while
# adding the one step that DELETES). Bash ignores `set -e` for every command inside an `if`/`while`
# condition or a `&&`/`||` list — including the whole body of a subshell or function run there. The
# per-target loop used to be `if ( publish_to_target "$target" ); then`, so from #2682 on EVERY
# "fatal by `set -e`" in this file was a no-op inside a target: a failed `_complete` upload printed
# "sealed:" and counted the target as published; a failed pointer move printed "this publication is
# now the live one"; a failed release marker went unnoticed. Only the explicit `exit 1`s were real.
# So the subshell runs as a plain command with errexit re-armed INSIDE it, and its status is read
# afterwards. `set +e` around it is only for this script's own top level, which must survive a
# failed target to try the next one.
FAILED=()
for target in $BAKE_PUBLISH_TARGETS; do
  set +e
  ( set -e; publish_to_target "$target" )
  target_rc=$?
  set -e
  if [ "$target_rc" -ne 0 ]; then
    FAILED+=("$target")
    echo "::error::target $target FAILED (see above) — continuing with the remaining targets so a dead target cannot starve the live ones"
  fi
done
PUBLISHED=$(awk '/^published$/ { c++ } END { print c + 0 }' "$OUTCOMES")
MARKERS=$(awk '/^marker$/ { c++ } END { print c + 0 }' "$OUTCOMES")
# Targets that received THIS release's own surface (_releases/_surface/<version>) — the one the gate
# reads. Printed on every run, including zero, so "no surface reached the gate" is a number.
RELEASE_SURFACES=$(awk '/^release-surface$/ { c++ } END { print c + 0 }' "$OUTCOMES")
# Targets a sibling publication of THIS content had already sealed by the time this run's
# postcondition ran (MeshWeaver#3461). Counted separately from `published` so the summary never
# claims a seal this run did not write — and printed on every run, including zero, so the number
# is a denominator rather than an occasional line.
CONVERGED=$(awk '/^converged$/ { c++ } END { print c + 0 }' "$OUTCOMES")
# Targets that ALREADY held this exact publication, sealed, when this run asked (#4247) — the
# common shape when two runs bake the same content, and the ordinary shape of a re-run. Counted
# separately and printed on every run, including zero, for the same reason the two below are: a
# skip that records nothing is indistinguishable from a publication that reached nothing, and a
# reader that must tell them apart was deciding on that ambiguity.
ALREADY=$(awk '/^already$/ { c++ } END { print c + 0 }' "$OUTCOMES")
# Targets where a NEWER publication became live while this run was uploading, so this run's sealed
# generation was deliberately not pointed at (MeshWeaver#3461, phase 4). Counted separately and
# printed on every run, including zero, for the same reason `converged` is: the summary must never
# report a serve this run did not make, and a number that only appears when non-zero is a number
# nobody can use as a denominator.
SUPERSEDED=$(awk '/^superseded$/ { c++ } END { print c + 0 }' "$OUTCOMES")
if [ "${#FAILED[@]}" -gt 0 ]; then
  echo "::error::bake publication FAILED on ${#FAILED[@]} of $(printf '%s\n' $BAKE_PUBLISH_TARGETS | wc -l | tr -d ' ') target(s): ${FAILED[*]} — identity=$IDENTITY source=$SOURCE. Every OTHER target above was published and sealed; these were not."
  # 🚨 WHICH KIND OF FAILURE, asked of the share rather than assumed (MeshWeaver#6877). This line used
  # to tell every reader to remove the target from BAKE_PUBLISH_TARGETS — right for a torn-down
  # instance's share (Plugins #2682), and exactly WRONG for the 2026-10-16 incident, where a path
  # INSIDE a live share vanished under a concurrent publisher while the other run was writing that
  # same share successfully. Removing a live target would have stopped every later publication from
  # reaching that portal. So each failed target's SHARE is probed, and the advice follows the answer.
  for failed_target in "${FAILED[@]}"; do
    f_account="${failed_target%%/*}"; f_rest="${failed_target#*/}"; f_share="${f_rest%%/*}"
    share_state=$("$PYTHON" "$HELPER" share-exists --account "$f_account" --share "$f_share" < /dev/null 2>/dev/null || echo unknown)
    case "$share_state" in
      false)
        echo "::error::$failed_target: the share $f_account/$f_share does NOT exist — a torn-down instance's share belongs OUT of BAKE_PUBLISH_TARGETS. Remove it there; never route around it." ;;
      true)
        echo "::error::$failed_target: the share $f_account/$f_share EXISTS and answers, so this target is NOT dead — do NOT remove it from BAKE_PUBLISH_TARGETS. The failure is the one named above for this target (a path inside the share, a refusal, a lock not acquired); fix that." ;;
      *)
        echo "::error::$failed_target: whether the share $f_account/$f_share still exists could not be established from this job — read the failure above before touching BAKE_PUBLISH_TARGETS." ;;
    esac
  done
  exit 1
fi

# ═══════════ THE LOCAL COPY FOR THE REGISTRY PUBLISHER (Doc/Architecture/PluginBundlesInTheRegistry) ═══════════
#
# The registry is a SECOND target for the same publication, not a second publication: it gets the
# plan's files — the same local bytes every share received, checked against the manifest's digests
# as they are copied — and the sentinel last, in the layout push-bundle-publication.sh refuses to
# push half of. Written only here, after the per-target loop has proven every share sealed (or
# already held this content), so the registry never carries a set the shares refused. Whether the
# registry ALREADY holds this content is the publisher's own sealed-skip (`--skip-if-published`),
# keyed on source-commit.txt exactly as the share skip above is — so a share that skipped and a
# registry that has never seen this identity still converge on the first run.
materialise_publication() { # <directory>
  local dir="$1" rel src digest copied=0
  rm -rf "$dir"
  mkdir -p "$dir"
  while IFS=$'\t' read -r rel src digest; do
    [ -n "$rel" ] || continue
    mkdir -p "$dir/$(dirname "$rel")"
    cp "$src" "$dir/$rel"
    if [ "$(sha256_of "$dir/$rel")" != "$digest" ]; then
      echo "::error::BAKE_PUBLICATION_DIR: '$rel' copied into $dir does not hash to the digest the shares were verified against ($digest) — the local copy would not be the publication the shares hold. Refusing to hand it to the registry publisher."
      exit 1
    fi
    copied=$((copied + 1))
  done < "$PLAN"
  if [ "$copied" -ne "$PLAN_COUNT" ]; then
    echo "::error::BAKE_PUBLICATION_DIR: $copied of $PLAN_COUNT planned file(s) were copied into $dir — a partial copy is an unsealed publication, and the registry publisher must never see one that looks whole. Refusing."
    exit 1
  fi
  cp "$SENTINEL_LOCAL" "$dir/$SENTINEL"
  echo "publication materialised: $dir ($copied file(s) + $SENTINEL, the set the share targets hold) — for the registry publisher"
}
if [ -n "${BAKE_PUBLICATION_DIR:-}" ]; then
  materialise_publication "$BAKE_PUBLICATION_DIR"
fi

echo "bake published: identity=$IDENTITY arch=$BAKE_ARCHITECTURE source=$SOURCE source-sha=${SOURCE_SHA:-unknown} bundles=${#BUNDLES[@]} surface=$HAS_SURFACE targets-published=$PUBLISHED targets-converged=$CONVERGED targets-already=$ALREADY targets-superseded=$SUPERSEDED release=${RELEASE_VERSION:-none} release-markers=$MARKERS release-surfaces=$RELEASE_SURFACES"
