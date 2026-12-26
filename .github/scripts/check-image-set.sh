#!/usr/bin/env bash
#
# Is the COMPLETE deployment image set present in ACR for one commit?
#
#   .github/scripts/check-image-set.sh <short-sha> [--pointers <version> --line-label <label> --moves-latest true|false]
#   exit 0 = complete   exit 1 = something is missing / malformed / could not be verified
#
# 🚨 NO PLUGINS SHA, NO PAIR TAG (policy `platform-module-deploy-separate`). This used to take a
# second argument and require `memex-portal-ai:<sha>-p<plugins-sha>` (MeshWeaver#2622), answering
# exit 2 when only that tag was behind (#4687). The pair tag is retired: main-cd no longer mints it,
# so asking for it would make every new set read as stale, and the rebuild it drove — on every
# MeshWeaver.Plugins merge — is replaced by Plugins' own relevance-classified `rebuild: true`
# dispatch. A second positional argument is now REFUSED, RED, so a caller that still passes one
# says so instead of being quietly answered about something else.
#
# 🚨 THIS FILE IS THE DEFINITION OF "THE SET". Used by BOTH jobs in main-cd.yml that need to
# answer the question, and they MUST agree:
#   * `gate` (reconcile path) asks it to decide whether main's HEAD needs healing at all — a
#     scheduled tick that finds the set complete does nothing and costs one 40 s job;
#   * `verify-images` asks it after a publish, as the assertion that the run actually shipped.
# If those two ever disagreed, the reconciler would either heal forever (it thinks something is
# missing that verify calls fine) or never heal a genuine hole. That is why the answer lives in
# ONE file instead of being duplicated in two `run:` blocks — same reasoning as shard-assign.sh.
#
# 🚨 ADDING AN IMAGE TO THE SET touches THREE places, all in main-cd.yml plus this file:
#   1. its own build job (push ONLY the staging tag),
#   2. the `promote` job (version tag in phase A, pointers in phase B, the commit tag in its last step),
#   3. the `REPOS` list below — otherwise nothing ever asserts it shipped. That list IS the count;
#      every assertion in this file iterates it. `mw-core-tests` (core's built test assemblies, the
#      set's fifth digest — Doc/Architecture/DeployTestSwitchLatest, D3) is its newest member.
#
# 🚨 ADDING A POINTER touches TWO: the `promote` phase that writes it, and the pointer list
# under `--pointers` below. A tag whose only producer is a lane nobody asserts is not a contract, it
# is a coincidence — which is exactly how MeshWeaver#3670 happened. `memex-portal-ai:latest` was
# written by `.github/workflows/release-images.yml`; that lane was DELETED in 28fc2da4b (2026-09-05)
# and its replacement retags `<version>` only, so the tag stopped being rewritten, aged past
# `--ago 7d --keep 10` and was purged by the `purge-old-images` ACR task on 2026-09-07T03:01:32Z.
# No check in this repository ever went red, at any point, because none had ever looked. See
# Doc/Architecture/ImageTagContract.
#
# 🚨 THE PORTAL'S AND THE MIGRATION'S `latest` ARE NOT ASSERTED HERE, and must not be added to the
# phase-B list below. They have a producer again — `arm`'s phase D, beside `<major>-latest`, on every
# ARMED set, protected from retention by name (.github/release-channels.json) — but `arm` often runs
# in a later CD run than the one that promoted the set, so asserting them here would fail on state a
# later phase legitimately has not written, exactly like the portal's `<version>` (below).
#
# 🚨 `--pointers <version>` IS OPT-IN, AND THE OPT-IN IS AN ORDERING FACT, NOT A PREFERENCE.
# `promote` writes A = `<version>` on every repository but the portal; B = the line's label on all of
# them and `mw-plugin-test:latest`; and, as its LAST step, `<short-sha>` on all of them. Phase C — the
# portal's `<version>`, alone, because that single PUT is what arms the self-updater — is `arm`'s. So
# ONLY a caller that runs after `promote` may pass the flag:
#
# 🚨 AND THAT ORDER IS WHAT MAKES THE SHA TAGS AN ANSWER (MeshWeaver#10186). The probe without
# `--pointers` may read "commit tags on every repository" as "this set was promoted" only because
# nothing `promote` owes is written after them. While phase A wrote them first, a promotion that died
# in phase B read as complete and was never repaired. `test-cd-steps.py` runs the job and holds it.
#
#   * `verify-images` (`needs: promote`) passes it — it asserts what the run shipped.
#   * `release.yml` passes it — it promotes an already-promoted set, so phase C is long past.
#   * `gate`'s reconcile probe MUST NOT. It runs BEFORE promote, and this run's version does not
#     exist yet by construction. A version assertion there would answer "incomplete" on every tick
#     forever, and the reconciler would publish forever — the completeness probe must never fail on
#     a pointer a later phase legitimately has not written.
#
# Runnable locally against the real registry, which is how it was verified:
#   az login && .github/scripts/check-image-set.sh 4f0c35c
#   az login && .github/scripts/check-image-set.sh 67cbbe0 --pointers 3.0.0-ci.8079
#
# Why the short SHA and not the version tag: every leg pushes the commit's short SHA, so it is the
# one identity every image of the set shares. The version tag (3.0.0-ci.<n>) is per-RUN, so it is not a
# cross-image identity. (This note used to record a drift between legs computing 3.0.0-rc1.ci.<n>
# and memex-portal-next hand-writing 3.0.0-ci.<n>. Both halves are gone: the rc line is retired —
# every leg mints the clean shape, Doc/Architecture/ReleaseProcess §1 — and portal-next is no
# longer an image: it ships inside memex-portal-ai.)
set -uo pipefail

usage() {
  echo "usage: check-image-set.sh <short-sha> [--pointers <version> --line-label <label> --moves-latest true|false]" >&2
}

SHA=""
POINTER_VERSION=""
CHECK_POINTERS=0
# 🚨 The delivery LINE's floating label (`main`, `main3`) and whether that line moves the tester's
# `latest` (policy `major-lines-run-separately`, .github/delivery-lines.json). Required with
# `--pointers`, never defaulted: a check that assumed `main` would assert another line's pointer and
# read a correct main3 promotion as torn — or a torn one as whole.
LINE_LABEL=""
MOVES_LATEST=""
positional=0
while [ $# -gt 0 ]; do
  case "$1" in
    --pointers)
      CHECK_POINTERS=1
      # Deliberately tolerant of an EMPTY value here: an unresolved version is reported below,
      # AFTER the per-sha diagnostics, so a run whose image leg died still gets "<repo>:<sha>
      # could not be verified" as its headline instead of a usage message about a flag.
      if [ $# -ge 2 ]; then POINTER_VERSION="$2"; shift 2; else shift; fi
      ;;
    --line-label)
      [ $# -ge 2 ] || { echo "::error::check-image-set.sh: --line-label needs a value"; usage; exit 1; }
      LINE_LABEL="$2"; shift 2 ;;
    --moves-latest)
      [ $# -ge 2 ] || { echo "::error::check-image-set.sh: --moves-latest needs true or false"; usage; exit 1; }
      MOVES_LATEST="$2"; shift 2 ;;
    --*) echo "::error::check-image-set.sh: unknown option '$1'"; usage; exit 1 ;;
    *)
      positional=$((positional + 1))
      case "$positional" in
        1) SHA="$1" ;;
        2) echo "::error::check-image-set.sh: a second argument ('$1') used to name the plugins commit for the \`<sha>-p<plugins>\` pair tag, which is retired (policy platform-module-deploy-separate). Pass the core short sha only."; usage; exit 1 ;;
        *) echo "::error::check-image-set.sh: unexpected argument '$1'"; usage; exit 1 ;;
      esac
      shift
      ;;
  esac
done
if [ -z "$SHA" ]; then
  echo "::error::check-image-set.sh needs the commit's short sha — the one identity every image of the set shares."
  usage
  exit 1
fi
if [ "$CHECK_POINTERS" -eq 1 ]; then
  if [ -z "$LINE_LABEL" ]; then
    echo "::error::check-image-set.sh: --pointers needs --line-label <the line's floating label, e.g. main or main3> — the pointers are per line, and none is assumed."
    usage; exit 1
  fi
  case "$MOVES_LATEST" in
    true|false) ;;
    *) echo "::error::check-image-set.sh: --pointers needs --moves-latest true|false (got '$MOVES_LATEST') — only the line .github/delivery-lines.json names moves the tester's \`latest\`."
       usage; exit 1 ;;
  esac
fi
REGISTRY="${ACR_NAME:-meshweaver}"

# Reads manifests through ARM (an `az login` is enough — `az acr login` is for docker push creds).
# `az acr manifest show` is an Azure-CLI PREVIEW command group. --only-show-errors suppresses
# its preview warning while retaining registry failures. If it is ever withdrawn, the equivalent is
# `docker buildx imagetools inspect --raw <acr>/<repo>:<tag>` after `az acr login`.
fail=0
summary() { [ -n "${GITHUB_STEP_SUMMARY:-}" ] && echo "$1" >> "$GITHUB_STEP_SUMMARY"; return 0; }
report()  { echo "::error::$1"; summary "- ❌ $1"; fail=1; }
ok()      { echo "$1";          summary "- ✅ $1"; }

summary "### Images for \`$SHA\`${LINE_LABEL:+ (line label \`$LINE_LABEL\`)}"

# THE REPOSITORIES OF THE SET. Every assertion below iterates THIS list — a repository added here
# is asserted for its sha tag and for every set-wide pointer, in one edit.
REPOS="memex-portal-ai memex-migration mw-plugin-test mw-core-tests"

# The three multi-arch .NET legs publish an OCI/Docker image INDEX over both linux architectures.
# Asserting the architectures — not just the tag — is what makes this more than a restatement of
# the job status:
# an index that lost a leg still resolves for one arch, and a swallowed cancellation in
# Microsoft.NET.Build.Containers is exactly how a leg goes missing while reporting success
# (issue #1026; the MW1026 guard in the root Directory.Build.props is the other half of that).
#
# ONE definition of "a good image", reused by the sha check and by the pointer checks — a pointer
# that resolves to a single-arch manifest is as broken as one that does not resolve at all, and
# nothing would be gained by letting the two answers drift apart.
#   assert_index <repo> <tag> <what-a-miss-means>
assert_index() {
  local repo="$1" tag="$2" requirement="$3" m arches status
  if m=$(az acr manifest show --registry "$REGISTRY" --name "$repo:$tag" -o json --only-show-errors); then
    :
  else
    status=$?
    report "$repo:$tag could not be verified in ACR (az exit $status) — see the registry diagnostic above. $requirement"
    return 1
  fi
  arches=$(printf '%s' "$m" | jq -r '[(.manifests // [])[] | select(.platform.os == "linux") | .platform.architecture] | sort | join(",")')
  if [ "$arches" != "amd64,arm64" ]; then
    report "$repo:$tag is not a linux amd64+arm64 image index (architectures: '${arches:-<single-arch manifest>}')"
    return 1
  fi
  ok "$repo:$tag (linux/amd64 + linux/arm64)"
  return 0
}

for repo in $REPOS; do
  assert_index "$repo" "$SHA" "Commit $SHA requires every image of the set." || true
done

# 🚂 memex-portal-next is NOT a repository of the set — and no longer an image at all. /next rides
# the platform release train (policy `portal-next-in-platform-image`): main-cd's portal-ai leg builds it into memex-portal-ai
# (/app/portal-next.zip, .github/scripts/build-portal-next-bundle.sh) and asserts it is in the
# published bytes of every architecture before `promote`. So /next is covered by `memex-portal-ai`
# above, with the portal's sha, version and pointers — there is nothing of its own to assert here.
# (It used to be a separately published image, excluded from this set by name, which every
# deployment had to pin; that lane, MeshWeaver.Plugins portal-next-image.yml, is retired.)

# ── THE POINTERS: every named tag the promotion publishes, on every repository it publishes it to ──
#
# 🚨 MeshWeaver#3670. Everything above is keyed on the commit's short sha, so it says NOTHING about
# the tags consumers actually name. `memex-portal-ai:latest` stopped resolving in ACR and every check
# in this repository stayed green, because no check had ever looked. A tag with no producer is not a
# contract; before relying on one, ask what rewrites it and what deletes it.
#
# What the promotion publishes, and therefore what is asserted here:
#   * `main`      — SET-WIDE. Phase B writes it on all three, so a promoted set where only one half
#                   carries it is what this makes unrepresentable.
#   * `<version>` — SET-WIDE. Phases A (migration, tester) and C (portal) write it; all three legs
#                   compute $(Version) from the same root props under the same GITHUB_RUN_NUMBER, so
#                   the three values are equal BY CONSTRUCTION and one argument covers the set.
#   * `latest`    — REPO-SCOPED to `mw-plugin-test`, which phase B writes alongside `main`. It is
#                   what the satellites resolve as `vars.MW_TEST_IMAGE`, so it is a real consumer
#                   contract — but it is the TESTER's, not the set's. The portal's and the
#                   migration's `latest` move in `arm`, not `promote`; see the header. Do not
#                   generalise this line into the loop.
#
# No `if:` on a variable and no tolerated failure anywhere in here: a pointer that cannot be checked
# is reported RED naming the failed read, exactly like one that is missing. A gate that can decline
# to run is indistinguishable from one that passed.
if [ "$CHECK_POINTERS" -eq 1 ]; then
  summary "### Pointers"
  for repo in $REPOS; do
    assert_index "$repo" "$LINE_LABEL" \
      "Phase B must publish the line label \`$LINE_LABEL\` on all three repositories (Doc/Architecture/ImageTagContract)." || true
  done
  if [ "$MOVES_LATEST" = "true" ]; then
    assert_index mw-plugin-test latest \
      "Satellites resolve this tag as \`vars.MW_TEST_IMAGE\`; phase B must publish it beside \`mw-plugin-test:$LINE_LABEL\`." || true
  else
    ok "mw-plugin-test:latest not asserted — the line labelled \`$LINE_LABEL\` does not move it (.github/delivery-lines.json)"
  fi
  if [ -z "$POINTER_VERSION" ]; then
    report "--pointers was given an EMPTY version, so the set's immutable pointer could not be asserted. The caller must pass the version this run promoted (every leg's \$(Version), e.g. 3.0.0-ci.8079). An empty value means the leg that computes it never ran — the set is not promoted."
  else
    # 🚨 NOT the portal's `<version>` (policy `one-promotion-gate`): that tag is the
    # ARMING write — what SelfUpdateHostedService rolls to — and main-cd's `arm` job makes it only
    # once MeshWeaver.Plugins' dependent suites passed against this set's pair, often in a LATER
    # run. Asserting it here would red every promoted set that is still waiting for its verdict.
    for repo in memex-migration mw-plugin-test mw-core-tests; do
      assert_index "$repo" "$POINTER_VERSION" \
        "Version $POINTER_VERSION must resolve on the migration, the tester and the core test image (promote's phase A). The portal's is the arming write (main-cd \`arm\`), asserted nowhere here." || true
    done
  fi
fi

if [ "$fail" -ne 0 ]; then
  echo "::error::The complete image set for main $SHA could not be verified — see the errors above for missing or malformed images, or failed registry reads. A failed read does not establish that an image is absent; this gate remains red until the complete set is verified."
  exit 1
fi
echo "All images exist in ACR for $SHA${POINTER_VERSION:+, and every promoted pointer resolves ($POINTER_VERSION)}."
