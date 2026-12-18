#!/usr/bin/env bash
# Verify ONE candidate against ONE live instance, and LAND the verdict on that instance.
#
# The producer half of the combo gate (issue #3544). `ComboVerificationGate` on every portal
# consults `Admin/UpdatePolicy` → `content.comboVerifications` before it applies a self-update, and
# until this script existed nothing in the fleet ever wrote one: `mw-combo-verify` was built, was
# documented in Doc/Architecture/CandidateReleaseProtocol, and was invoked by no workflow — so every
# roll ran UNVERIFIED and the gate that exists to notice could not.
#
# 🚨 The verdict is LANDED BEFORE the exit code is decided. A Red that never reaches the instance is
# worse than no verdict at all: the instance's gate would clear a candidate this run proved cannot
# serve it.
#
# 🚨 Every failure here is LOUD and names what to do. There is no `|| true` and no `2>/dev/null` on
# anything whose value is then read — the shape that turns "the call failed" into "the answer is
# empty" (MeshWeaver#2642) and leaves no trace in the log or the exit code.
#
# Inputs, all environment. A missing one is a PREFLIGHT failure in the workflow, never a skip here.
#   INSTANCE_NAME   the instance's name, for the log lines and the summary (both are masked by the
#                   runner when the name is a private one)
#   ARTIFACT_TAG    what the files this script writes are named after — the workflow passes the
#                   matrix SLOT (`slot-3`). 🚨 Never the name: an artifact's name and the file names
#                   inside it are NOT masked, and this repository's artifacts are public (#3848).
#                   Defaults to INSTANCE_NAME for a local run.
#   INSTANCE_PRIVATE  `false` for an installation of this estate, anything else for a client estate's
#                   (a row the private roster names). 🚨 FAILS CLOSED: unset means private. For a
#                   private row this script prints the VERDICT AND COUNTS ONLY — no name, no host,
#                   no response body, no module id, and the verifier's own output is withheld —
#                   because this repository's logs and summaries are public and an installation's
#                   module list is the client's inventory. The verdict is still LANDED on the
#                   instance, in full, where its owner can read it.
#   BASE_URL        where this lander CALLS the instance, e.g. https://memex.meshweaver.cloud — or,
#                   for an instance without a public route, the incoming gate's proxy base
#                   (https://hooks.meshweaver.cloud/<target>; derive-combo-instances.py →
#                   lock-pinned-digests.py GATE_PROXY_BASES). No trailing slash.
#   AUDIENCE        the instance's own identity, which the OIDC token is minted for — https:// + the
#                   ingress.host of its overlay. Defaults to BASE_URL; differs only when BASE_URL is a
#                   gate proxy base, which forwards the Bearer token unchanged.
#   ACTIONS_ID_TOKEN_REQUEST_URL / ACTIONS_ID_TOKEN_REQUEST_TOKEN
#                   set by the runner when the job holds `id-token: write`. The run's OWN identity
#                   is the only credential: a GitHub Actions OIDC token minted per call with
#                   audience = AUDIENCE, which the instance verifies against GitHub's JWKS and
#                   resolves to its `Admin/_BuildPrincipal/systemorph--meshweaver` node (grant
#                   `verify:combo`). No key and no token is stored anywhere (#3848).
#   ACR             e.g. meshweaver.azurecr.io
#   SOURCES         space-separated name=url pairs for --source
#   INSTANCE_IMAGE_REPOSITORY  optional: the image name the installation's deployment record
#                   declares (`imageRepository` without its registry host); used only when the
#                   instance's roll target names no repository (#4413)
#   GITHUB_TOKEN    read access to the module repositories
#   GATE_TIMEOUT    seconds; comfortably under the job's timeout-minutes so the TOOL's budget
#                   fires first and says what did not complete
#   JOB_SECONDS     seconds the job may still spend from the moment THIS script starts, tail included.
#                   The tool's budget is the SMALLER of GATE_TIMEOUT and what is left of this after
#                   the materialisation (see "the budget follows the job's clock" below), so the
#                   tool's own clock always fires before the runner cancels the job.
#   PLATFORM        docker platform to verify, e.g. linux/amd64
#   WORK_ROOT       materialisation root
#   COMBO_VERIFIER  the built verifier's entry assembly (mw-combo-verify.dll). The workflow builds it
#                   ONCE per run in its `build-verifier` job and every slot downloads it (saving R2 of
#                   Doc/Architecture/CiProfile2026-11: seven slots each built it for ~2.2 min). For a
#                   local run: `dotnet publish tools/MeshWeaver.ComboVerifier -c Release -o <dir>` and
#                   point this at <dir>/mw-combo-verify.dll.
#   COMBO_COMPILE_CACHE  optional: a directory that outlives the run, handed to the verifier as
#                   `--compile-cache` (MeshWeaver#8504). The workflow restores it per slot before this
#                   script and saves it after; the verifier passes it to the bake only when the gate
#                   host's tester accepts it. Unset: every NodeType the bake does not adopt compiles.
set -euo pipefail

AUDIENCE=${AUDIENCE:-$BASE_URL}
PRIVATE=true
[ "${INSTANCE_PRIVATE:-}" = "false" ] && PRIVATE=false
if [ "$PRIVATE" = false ]; then
  shown=$INSTANCE_NAME; where=$BASE_URL
else
  shown=${ARTIFACT_TAG:-private}; where="this instance (private roster row)"
fi
# What the audience must be SET TO. `$where` is a description for a private row, never a value to
# configure — so the 401 guidance says where the real value is recorded instead of printing it.
if [ "$PRIVATE" = false ]; then
  audience_value=$AUDIENCE
else
  audience_value="the instance's own externally reachable base URL (https:// + the ingress.host of its deployment overlay; withheld here)"
fi
fail() { echo "::error::[$shown] $*"; exit 1; }
note() { echo "[$shown] $*"; }
# A response body, or the fact that one is withheld. Bodies of a private row can name its modules.
body_of() {  # body_of <bytes> <file>
  if [ "$PRIVATE" = false ]; then head -c "$1" "$2"; else printf '(response body withheld: private roster row)'; fi
}

# ── 0. The run's own identity — minted per call, never stored ──────────────────────────────────
# 🚨 Minted FRESH for every request, never once per script. The token lives for minutes and the
# verification in step 3 can run for most of GATE_TIMEOUT, so a token minted up front would be
# expired by the time the verdict is landed — and the landing is the one call that must not fail.
#
# The AUDIENCE is the instance's own base URL (AUDIENCE — not where the call is routed). The portal accepts a build token only for an audience
# it declares (`Plugins:Registry:BuildPrincipalAudience`), so a token minted for one instance cannot
# be replayed at another.
[ -n "${ACTIONS_ID_TOKEN_REQUEST_URL:-}" ] && [ -n "${ACTIONS_ID_TOKEN_REQUEST_TOKEN:-}" ] \
  || fail "no GitHub Actions OIDC token can be requested (ACTIONS_ID_TOKEN_REQUEST_URL/TOKEN unset). The job must hold 'permissions: id-token: write' — the run's own identity is the ONLY credential this lander uses."

mint_token() {
  local body value
  body=$(curl -sS --fail-with-body --connect-timeout 15 --max-time 60 \
    -H "Authorization: bearer $ACTIONS_ID_TOKEN_REQUEST_TOKEN" \
    "$ACTIONS_ID_TOKEN_REQUEST_URL&audience=$(jq -rn --arg a "$AUDIENCE" '$a | @uri')") \
    || fail "the runner refused an OIDC token for audience $where: ${body:0:300}"
  value=$(jq -r '.value // ""' <<<"$body")
  [ -n "$value" ] || fail "the runner's OIDC answer carried no token for audience $where"
  echo "::add-mask::$value"
  TOKEN=$value
}

# What a 401 from the instance means, said once. The instance does not tell a refused caller WHICH
# half is missing, so both provisioning acts are named. Neither is a secret in this repository.
unauthorized_hint="The instance did not accept this run's identity. On $where BOTH must hold: (1) the portal declares the audience — config Plugins:Registry:BuildPrincipalAudience = $audience_value (deployment record extraPortalConfig key Plugins__Registry__BuildPrincipalAudience); (2) a global admin of that instance has created Admin/_BuildPrincipal/systemorph--meshweaver granting verify:combo for workflow_run and workflow_dispatch on refs/heads/main (Doc/Architecture/ComboGateWiring → Provisioning an instance). There is no secret to set."

out_dir=${GITHUB_WORKSPACE:-$PWD}
tag=${ARTIFACT_TAG:-$INSTANCE_NAME}
summary=${GITHUB_STEP_SUMMARY:-/dev/null}

# The verifier is an INPUT of this script, built once per run (see COMBO_VERIFIER above). Asserted
# before the first instance call, so a missing build is a red naming it — never a slot that has
# already asked the instance and then cannot answer.
: "${COMBO_VERIFIER:?COMBO_VERIFIER is not set — the path of the verifier the run built once (mw-combo-verify.dll); the build-verifier job of the workflow publishes it and each slot downloads it}"
[ -f "$COMBO_VERIFIER" ] || fail "COMBO_VERIFIER names no file ($COMBO_VERIFIER) — the run's build-verifier artifact did not reach this slot, so there is no verifier to run."

# ── 1. Which candidate would THIS instance roll to? ───────────────────────────────────────────
# Asked OF THE INSTANCE rather than derived here, because "the newest tag" is not the question the
# gate answers: ReleaseAvailabilityService already walks the completeness rule and names the release
# this environment would actually take. Re-deriving it here would be a second rule.
roll=$out_dir/combo-rolltarget-$tag.json
mint_token
roll_code=$(curl -sS -o "$roll" -w '%{http_code}' --connect-timeout 15 --max-time 120 \
  -H "Authorization: Bearer $TOKEN" "$BASE_URL/api/plugins/roll-target") || roll_code=000
[ "$roll_code" != "401" ] || fail "GET $where/api/plugins/roll-target -> HTTP 401. $unauthorized_hint"
[ "$roll_code" = "200" ] \
  || fail "GET $where/api/plugins/roll-target -> HTTP $roll_code. $(body_of 400 "$roll")"

CANDIDATE=$(jq -r '.selected // ""' <"$roll")
CURRENT=$(jq -r '.current // "?"' <"$roll")
# 🚨 The selection is the POLLER's own (#4413): the registry's portal tags under this instance's
# update policy, so a named candidate has a portal image by construction. An instance on an image
# from before that fix still selects over the published root's `_releases` markers, which name a
# set the fleet promoted but has not armed (no `memex-portal-ai:<version>` yet); the pull below then
# goes red naming the image, which is the truth about that instance until it rolls.
#
# An INDETERMINATE selection is "the instance could not look", never "nothing to roll to" — passing
# it as "nothing to verify" would green a slot on no evidence while the poller may still roll.
if [ "$(jq -r '.indeterminate // false' <"$roll")" = "true" ]; then
  if [ "$PRIVATE" = false ]; then
    fail "the instance could not select a roll target (indeterminate): $(jq -r '.environment // ""' <"$roll") — nothing was verified."
  else
    fail "the instance could not select a roll target (indeterminate; text withheld: private roster row) — nothing was verified."
  fi
fi
if [ -z "$CANDIDATE" ] || [ "$CANDIDATE" = "null" ]; then
  # A real, reportable outcome — and deliberately NOT silence. The instance has nothing to roll to,
  # so there is nothing to verify; the summary says so by name.
  note "NOTHING TO VERIFY — the instance selects no roll target (current=$CURRENT)."
  # shellcheck disable=SC2016  # the backticks are MARKDOWN for the step summary, not a subshell
  printf '### %s — nothing to verify\n\nThe instance selects no roll target (currently on `%s`).\n' \
    "$shown" "$CURRENT" >>"$summary"
  exit 0
fi
note "candidate=$CANDIDATE (currently on $CURRENT)"

# 🚨 WHICH REPOSITORY `selected` names (#4413). The version is a tag in the repository THIS
# instance's poller lists, and that is not always memex-portal-ai: the control instance rolls
# memex-control, whose version tag exists before memex-portal-ai's is armed — and for builds that
# never arm it. Pulling memex-portal-ai:<selected> for control failed "not found" on every run whose
# candidate was not armed yet (runs 41020010827, 41017110305), so the slot was red having verified
# nothing. The instance names the repository on the same answer.
#
# 🚨 AN IMAGE FROM BEFORE IT DID IS READ FROM THE INSTALLATION'S RECORD, NOT A DEFAULT (#4413). The
# fallback used to be memex-portal-ai for everyone — right for a portal, wrong for every control
# instance, which runs memex-control (the image that carries the fleet-control NodeTypes). Measured
# 2026-11-15: a control instance still on a pre-#4413 image was verified against the PORTAL image on
# every run, read RED ("NodeType(s) not registered: Hosting/Deployment" for its Deployments space),
# and kept this lane red on a verdict about an image it does not run. The roster now carries the
# record's `imageRepository` name (derive-combo-instances.py → INSTANCE_IMAGE_REPOSITORY); only a
# record that names none still falls back, and says so.
REPO=$(jq -r '.repository // ""' <"$roll")
if [ -z "$REPO" ] && [ -n "${INSTANCE_IMAGE_REPOSITORY:-}" ]; then
  REPO=$INSTANCE_IMAGE_REPOSITORY
  note "the roll target names no repository (the instance runs an image from before #4413 added it) — using the image its deployment record declares, $REPO."
elif [ -z "$REPO" ]; then
  REPO=memex-portal-ai
  note "the roll target names no repository and the deployment record declares no image — assuming the poller's default, $REPO."
fi
[[ "$REPO" =~ ^[a-z0-9]+([._/-][a-z0-9]+)*$ ]] \
  || fail "the roll target names a repository that is not a registry path, so no image can be pulled for it — nothing was verified."

# ── 2. What does the instance actually run? ────────────────────────────────────────────────────
combo=$out_dir/combo-$tag.json
mint_token
combo_code=$(curl -sS -o "$combo" -w '%{http_code}' --connect-timeout 15 --max-time 180 \
  -H "Authorization: Bearer $TOKEN" "$BASE_URL/api/plugins/combo") || combo_code=000
[ "$combo_code" != "401" ] || fail "GET $where/api/plugins/combo -> HTTP 401. $unauthorized_hint"
if [ "$combo_code" != "200" ]; then
  fail "GET $where/api/plugins/combo -> HTTP $combo_code. $(body_of 400 "$combo") ::: A 404 here means the instance runs a portal image from before #3544 added the route — roll it to an image that serves /api/plugins/combo first. There is deliberately NO fallback: the only other source (Hosting/ModuleInventory) drops readAt, isComplete, caveats and the per-module sync detail, so a verdict derived from it would be about something other than this instance's real module set."
fi
jq -e 'has("modules")' >/dev/null <"$combo" \
  || fail "the combo read from $where is not an InstanceCombo: $(body_of 400 "$combo")"
if [ "$(jq -r '.isComplete' <"$combo")" != "true" ]; then
  # Stated, never swallowed. The reader folds an unreadable source into caveats rather than
  # faulting, and the verifier can then only answer NotVerifiable — which fails this script below.
  if [ "$PRIVATE" = false ]; then
    note "the instance reports an INCOMPLETE combo: $(jq -c '.caveats' <"$combo")"
  else
    note "the instance reports an INCOMPLETE combo: $(jq -r '.caveats | length' <"$combo") caveat(s), text withheld (private roster row)"
  fi
fi
note "combo: $(jq -r '.modules | length' <"$combo") module(s), readAt=$(jq -r '.readAt' <"$combo")"

# The sources whose sealed module sets the gate needs (MeshWeaver#4413; composed below, once the
# tester's framework identity is known). The publication share is asserted HERE — right after the
# combo read and BEFORE either image is pulled — so a missing `vars.BAKE_PUBLISH_TARGETS` is a red
# naming it, not one that arrives after two image pulls. It is not a `preflight` input: that step
# carries only what is needed to REACH the roster derivation (check-combo-verify.py, part one), and
# only a combo that declares a compiled module needs it.
module_sources=$(jq -r '[.modules[].package | select(. != null and ((.compiledModule // "") | length) > 0)
  | (.sourceName // "") | ascii_downcase] | unique | .[]' <"$combo")
if [ -n "$module_sources" ]; then
  : "${BAKE_PUBLISH_TARGETS:?vars.BAKE_PUBLISH_TARGETS is empty — the sealed module publications cannot be read, so the gate would run without the modules this instance lands}"
fi
# EVERY source a package of the combo comes from — whose sealed NodeType bundles the gate reuses
# instead of re-baking that source's tree (MeshWeaver#4413, owner decision option C, step 1). A
# superset of $module_sources.
bundle_sources=$(jq -r '[.modules[].package | select(. != null) | (.sourceName // "") | ascii_downcase
  | select(length > 0)] | unique | .[]' <"$combo")

# ── 4. LAND it — defined here, called once by whichever phase produced the verdict ────────────
# 🚨 The ONE landing, shared by the up-front decision (2b) and the full run (3): a verdict decided
# before the gate is landed exactly like one the gate produced, so the instance's own gate acts on
# it the same way. Body kept at column 0 so check-combo-verify.py reads its instance call as it
# reads the others (a fresh token minted before it, and sent with it).
land_verdict() {
# POST /api/plugins/combo-verification takes the ComboVerification the tool wrote (serialized with
# the very options the endpoint reads it with) and records it through
# UpdatePolicyNodeType.RecordVerification — upsert by candidateTag, newest first, capped — so the
# merge rule exists ONCE, in the portal, and this script no longer re-implements it over a raw mesh
# patch with a global admin's token. 🚨 The route answers 200 only AFTER Admin/UpdatePolicy carries
# this exact verdict, so a 200 here IS the landing. The policy mode (including None) is preserved.
landed=$out_dir/combo-landed-$tag.json
# 🚨 A 504 whose body says "phase":"confirm" means the portal's WRITE completed but its own read-back
# of Admin/UpdatePolicy did not show the verdict within its window (the node is large, so the
# confirmation is slow). The route is an upsert by candidate tag, so re-posting is idempotent: it is
# re-posted with bounded backoff (LAND_RETRIES re-posts, LAND_BACKOFF_SECONDS * n apart; default 3
# over ~2 min) and each answer is read. ONLY that shape is retried — a 4xx, a 401, a non-confirm 5xx
# or an unreachable instance keeps failing at once, as before.
land_attempt=0
while :; do
mint_token
land_code=$(curl -sS -o "$landed" -w '%{http_code}' --connect-timeout 15 --max-time 120 \
  -X POST "$BASE_URL/api/plugins/combo-verification" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  --data-binary "@$verdict") || land_code=000
[ "$land_code" != "401" ] \
  || fail "POST $where/api/plugins/combo-verification -> HTTP 401: the $KIND verdict for $CANDIDATE was NOT landed. $unauthorized_hint"
if [ "$land_code" = "504" ] && jq -e '.phase == "confirm"' >/dev/null 2>&1 <"$landed"; then
  if [ "$land_attempt" -ge "${LAND_RETRIES:-3}" ]; then
    fail "POST $where/api/plugins/combo-verification -> HTTP 504 (phase confirm): the $KIND verdict for $CANDIDATE was NOT CONFIRMED after $land_attempt re-posts to $where: $(body_of 400 "$landed")"
  fi
  land_attempt=$((land_attempt + 1))
  note "HTTP 504 (phase confirm): the write completed but the instance did not confirm it in time; re-posting (idempotent upsert) $land_attempt of ${LAND_RETRIES:-3}"
  sleep $(( ${LAND_BACKOFF_SECONDS:-20} * land_attempt ))
  continue
fi
break
done
[ "$land_code" = "200" ] \
  || fail "POST $where/api/plugins/combo-verification -> HTTP $land_code: the $KIND verdict for $CANDIDATE was NOT landed: $(body_of 400 "$landed")"
jq -e '.recorded == true' >/dev/null <"$landed" \
  || fail "the instance answered 200 but did not confirm the verdict was recorded: $(body_of 400 "$landed")"
note "landed: $(body_of 200 "$landed")"
# The slot's ledger (section 2a): a GREEN that landed is remembered under its key, so the same
# verification asked again today is re-landed instead of re-run. Only Green — a Red or a
# NotVerifiable is always re-examined, because a re-run is how a flaky gate recovers.
if [ "$KIND" = "Green" ] && [ -n "${COMBO_LEDGER:-}" ] && [ -n "${combo_key:-}" ]; then
  mkdir -p "$COMBO_LEDGER"
  cp "$verdict" "$COMBO_LEDGER/$combo_key.json"
  note "ledger: this Green is remembered under key ${combo_key:0:12} for the rest of the UTC day"
fi

{
  # shellcheck disable=SC2016  # the backticks are MARKDOWN for the step summary, not a subshell
  printf '### %s — `%s` → **%s**\n\n' "$shown" "$CANDIDATE" "$KIND"
  jq -r '"- modules: \(.modules | length), passed: \([.modules[] | select(.outcome == "Passed")] | length), failed: \([.modules[] | select(.outcome == "Failed")] | length)"' <"$verdict"
  if [ "$PRIVATE" = false ]; then
    jq -r '.modules[] | select(.outcome != "Passed") | "  - `\(.moduleId)` \(.outcome): \(.failures | join("; "))"' <"$verdict"
    jq -r '.caveats[]? | "  - caveat: \(.)"' <"$verdict"
  else
    jq -r '"- caveats: \(.caveats // [] | length). Module ids, failures and caveat text are withheld for a private roster row; the full verdict is landed on the instance."' <"$verdict"
  fi
} >>"$summary"

# 🚨 THIS JOB IS GREEN WHEN THE VERDICT WAS PRODUCED AND LANDED — whatever its kind (#4413).
# Under policy `platform-rolls-independently-of-packages` the combo verdict is ADVISORY: the
# instance's own gate reads it at decision time, a Red is NAMED on the roll, and the platform still
# rolls. So a Red or a NotVerifiable is a REPORT about the candidate, not a broken check, and a red
# job here would file the fleet's content state as a red main. What stays red is everything that
# stopped a verdict from being produced or landed — every `fail` above, and the 401/non-200/
# not-recorded checks of the landing itself. The kind is in the step summary (written above) and as
# a warning annotation on the run, so it is reported, never swallowed.
#
# 🚨 ONE EXCEPTION, and it is not about the candidate: a RUN of NotVerifiable verdicts. A single
# NotVerifiable is advisory (it neither clears nor refuses — Doc/Architecture/ComboGateWiring), but the
# instance counts the consecutive ones of this candidate's line (answer field `alarm`, true from the
# 3rd) and a gate that has examined NOTHING for several candidates in a row is a broken producer, not a
# run of bad luck: every roll of that line proceeds on zero evidence while each run ends green (the
# state after the compose FATAL of core #8492). The verdict is ALREADY landed above, so failing here
# loses nothing; the red reaches the `combo-red` reporter (one ledger issue + one signed event to
# control triage, sev:M), and the first landed verdict that examined something ends the streak and the
# next green run closes the ledger. It never holds a roll and never holds a promotion — the canary soak
# is still the only gate on stable.
if [ "$KIND" = "NotVerifiable" ] && jq -e '.alarm == true' >/dev/null 2>&1 <"$landed"; then
  fail "COMBO GATE BLIND: $(jq -r '.notVerifiableStreak' <"$landed") consecutive NotVerifiable verdicts for release line $(jq -r '.line' <"$landed") (alarm at $(jq -r '.alarmAfter' <"$landed")) — the gate has verified nothing for this line while its rolls proceed. The verdict for $CANDIDATE IS landed; fix the verification lane (read the NotVerifiable reasons in the step summary), and the next verdict that examines something clears this."
fi
case "$KIND" in
  Green) note "GREEN — verdict landed" ;;
  Red|NotVerifiable)
    echo "::warning::[$shown] verdict is $KIND for $CANDIDATE, LANDED on $where — the instance's own gate names it on the roll (advisory, policy platform-rolls-independently-of-packages). This job is green because the check produced and landed a verdict; read the verdict, not the job colour, for the candidate's state." ;;
  *) fail "the verifier wrote an unknown verdict kind '$KIND' for $CANDIDATE — it was landed, but a verdict this lane cannot classify is a broken check." ;;
esac
exit 0
}

# ── 2a. ALREADY VERIFIED TODAY — RE-LAND, NEVER RE-RUN (2026-12-18) ─────────────────────────
# 💸 The lane runs after EVERY successful CD run, and CD re-runs one head many times a day (hourly
# reconciles, dispatches). Measured 2026-12-17 06:20Z → 12-18 06:20Z: 104 combo runs, the busiest
# main head verified 17 times, each verify slot ~1–33 minutes on a GitHub-hosted runner — and each
# re-run asked the SAME question (same instance, same candidate, same module combo, same verifier)
# and landed the same Green again (the landing is an upsert by candidate tag). So a slot now keeps a
# ledger of the Greens it LANDED (COMBO_LEDGER, an encrypted per-slot actions cache, written by
# land_verdict) and, when today's key is already in it, re-lands THAT verdict and stops — no image
# pull, no gate.
#
# 🚨 What the key holds, so that "the same question" is exact: the instance's identity (AUDIENCE),
# the image repository and candidate it would roll to, the verifier's commit (GITHUB_SHA — the tree
# this run built mw-combo-verify from), the registry sources, the module publications
# (BAKE_PUBLISH_TARGETS), the UTC DATE (so a remembered Green is at most one day old), and the
# instance's combo as it answered just now — minus only `readAt` and each git-synced module's
# `lastSyncedAt`, the two fields that move without anything installed changing. Any other change —
# a module updated, held, installed or removed, an incomplete combo, a new candidate — is a new key
# and a full verification.
# 🚨 Only a GREEN is remembered (land_verdict). A Red or NotVerifiable is always re-examined: a re-run
# is how a flaky gate recovers, and a streak of NotVerifiable must keep counting.
# 🚨 The re-landing goes through land_verdict exactly like a fresh verdict, so the instance confirms it
# carries the verdict (`recorded == true`) or the slot is red — a ledger entry can never stand in for
# a landing.
combo_key=""
if [ -n "${COMBO_LEDGER:-}" ]; then
  mkdir -p "$COMBO_LEDGER"
  combo_key=$({
    printf '%s\n' "combo-ledger-v1" "$AUDIENCE" "$REPO" "$CANDIDATE" "${GITHUB_SHA:-}" \
      "$(date -u +%F)" "${SOURCES:-}" "${BAKE_PUBLISH_TARGETS:-}"
    jq -S -c 'del(.readAt) | .modules |= map(if (.gitSync | type) == "object" then .gitSync |= del(.lastSyncedAt) else . end)' <"$combo"
  } | sha256sum | cut -d' ' -f1)
  [[ "$combo_key" =~ ^[0-9a-f]{64}$ ]] || fail "the ledger key could not be computed ('$combo_key') — refusing to guess whether this verification already ran."
  remembered=$COMBO_LEDGER/$combo_key.json
  if [ -s "$remembered" ] && jq -e '.verdict == "Green" and .candidateTag == $c' --arg c "$CANDIDATE" >/dev/null 2>&1 <"$remembered"; then
    verdict=$out_dir/combo-verdict-$tag.json
    cp "$remembered" "$verdict"
    KIND=Green
    note "ALREADY VERIFIED TODAY: this slot landed a Green for $CANDIDATE against this exact combo and verifier (key ${combo_key:0:12}) — re-landing that verdict, no gate run."
    land_verdict
    fail "land_verdict returned instead of ending the slot — nothing after it may run"  # unreachable unless it stops exiting
  fi
  note "ledger: no Green landed today under key ${combo_key:0:12} — verifying."
fi

# ── 2b. DECIDE BEFORE PAYING (saving R2 of Doc/Architecture/CiProfile2026-11) ────────────────
# A combo that does not assemble into a gate-runnable root — a module whose ref moved past its
# install record, a fetch that failed, an incomplete combo — is NotVerifiable whatever the candidate
# is, and the verifier decided exactly that only AFTER this script had pulled two images, composed
# the gate host and fetched the sealed modules (~4 of a slot's ~10 minutes, measured 2026-11-15 on
# the slots that ended "the combo did not assemble"). Assembling needs only the combo and git, so it
# runs FIRST: `--assemble-only` materialises into the work root and either decides (exit 1, verdict
# written, every reason named) or hands over to the full run, which reuses the same materialised
# root (`--assembled`) instead of fetching it twice.
#
# 🚨 It can decide NotVerifiable and nothing else — never Green, never Red. Only a gate run says
# anything about the candidate; the up-front path is the same fold the one-shot run applied when it
# skipped the gate (InstanceComboVerifier.DecideBeforeGate), asserted below rather than trusted.
# 🚨 A RETIRED package dooms nothing: it is folded out of the verdict, so an instance carrying
# retired packages beside live ones still reaches the gate.
verdict=$out_dir/combo-verdict-$tag.json
src_args=()
# The source list is deployment-record data. Split its validated space-delimited pairs without
# pathname expansion, so a URL containing shell glob characters stays one literal argument.
IFS=' ' read -r -a source_pairs <<<"$SOURCES"
for s in "${source_pairs[@]}"; do src_args+=(--source "$s"); done
PORTAL_IMAGE="$ACR/$REPO:$CANDIDATE"
TESTER_IMAGE="$ACR/mw-plugin-test:$CANDIDATE"
assembly_args=("$combo" "$PORTAL_IMAGE"
  --tag "$CANDIDATE"
  --verdict "$verdict"
  --work-root "$WORK_ROOT/$tag"
  --platform "$PLATFORM"
  "${src_args[@]}")
rm -f "$verdict"
mkdir -p "$WORK_ROOT"
set +e
if [ "$PRIVATE" = false ]; then
  dotnet "$COMBO_VERIFIER" --assemble-only "${assembly_args[@]}"
else
  # A private row's assembly names every module it materialises — withheld, like the verifier's.
  dotnet "$COMBO_VERIFIER" --assemble-only "${assembly_args[@]}" >"$WORK_ROOT/assemble-$tag.log" 2>&1
fi
assemble_exit=$?
set -e
case "$assemble_exit" in
  0)
    [ ! -f "$verdict" ] \
      || fail "the up-front assembly exited 0 (only the gate can answer) yet wrote a verdict file — the two phases disagree, so nothing is landed."
    note "the combo assembles into a gate-runnable root — only the gate can answer; composing it."
    ;;
  1)
    [ -f "$verdict" ] \
      || fail "the up-front assembly exited 1 and wrote no verdict file — nothing was decided, so there is nothing to land."
    KIND=$(jq -r '.verdict' <"$verdict")
    [ "$KIND" = "NotVerifiable" ] \
      || fail "the up-front assembly decided '$KIND' for $CANDIDATE without running the gate. Only NotVerifiable can be decided before the gate — nothing is landed."
    if [ "$PRIVATE" = true ]; then
      note "assembly output withheld (private roster row): $(awk 'END { print NR + 0 }' "$WORK_ROOT/assemble-$tag.log") line(s)"
    fi
    note "verdict=$KIND for $CANDIDATE, DECIDED BEFORE THE GATE: the combo does not assemble into a root the gate can run over (the module entries name each reason), so no candidate image was pulled."
    land_verdict
    fail "land_verdict returned instead of ending the slot — nothing after it may run"  # unreachable unless it stops exiting
    ;;
  *)
    fail "the up-front assembly could not run (exit $assemble_exit) — nothing was verified and nothing is landed. Its output is above (or in its withheld log for a private row)."
    ;;
esac

# ── 3. Verify ─────────────────────────────────────────────────────────────────────────────────

# 🚨 THE GATE HOST — the candidate PORTAL's /app with the candidate set's tester CLI beside it,
# started by the portal image's own `dotnet`: the host every node-repo lane runs since #3022
# (compose-gate-host.sh's header has the argument). Neither image alone is the gate. The portal image
# ships NO /app/mw-plugin-test, so running the tester "inside the candidate image" died in tini with
# exit 127, wrote no report, and landed a NotVerifiable on every live instance as though the candidate
# had been examined (#3848, run 38688576426). The tester image alone is a strict subset of the portal
# (it lacks the AI, Maps, Blazor halves…), so a gate run there reds content that binds them.
# `mw-plugin-test:<version>` is written by the SAME CD run as the portal's `<version>`, in promote's
# phase A — before phase C writes the portal tag a roll-target can name — so it exists whenever the
# candidate does (Doc/Architecture/ImageTagContract). Every docker call is pinned to $PLATFORM.
host_root="$WORK_ROOT/host-$tag"
rm -rf "$host_root"
mkdir -p "$host_root"
extract_app() {  # extract_app <image> <dest>
  local cid
  docker pull -q --platform "$PLATFORM" "$1" >/dev/null \
    || fail "docker pull $1 ($PLATFORM) failed — the candidate set's image is not available here, so nothing can be verified and nothing is landed."
  cid=$(docker create --platform "$PLATFORM" "$1") \
    || fail "docker create $1 ($PLATFORM) failed, so its /app cannot be read."
  docker cp -q "$cid:/app" "$2" || { docker rm "$cid" >/dev/null; fail "could not copy /app out of $1 ($PLATFORM)."; }
  docker rm "$cid" >/dev/null
}
extract_app "$PORTAL_IMAGE" "$host_root/portal-app"
extract_app "$TESTER_IMAGE" "$host_root/tester-app"
# 🚨 ONE BUILD, asserted — the same assertion node-repo-gate.yml makes before it trusts a composition:
# the tester's `framework-identity` verb reads the portal's /app and refuses unless both resolve one
# framework identity, naming the canonical assemblies each side lacks.
id_line=$(docker run --rm --init --platform "$PLATFORM" --entrypoint /app/mw-plugin-test "$TESTER_IMAGE" --print-framework-identity) \
  || fail "the tester image $TESTER_IMAGE ($PLATFORM) could not print its framework identity — the instrument does not start, so nothing was verified and nothing is landed."
tester_identity="${id_line#*identity=}"; tester_identity="${tester_identity%% *}"
[ -n "$tester_identity" ] || fail "could not read a framework identity from the tester image $TESTER_IMAGE (got: '$id_line')."
docker run --rm --init --platform "$PLATFORM" -v "$host_root/portal-app:/portal:ro" \
  --entrypoint /app/mw-plugin-test "$TESTER_IMAGE" framework-identity /portal --expect "$tester_identity" \
  || fail "$TESTER_IMAGE and $PORTAL_IMAGE do NOT resolve one framework identity (the verb's output above names what each side lacks) — they are not one build, so a gate composed from them would judge neither. Nothing was verified and nothing is landed."
bash .github/scripts/compose-gate-host.sh "$host_root/portal-app" "$host_root/tester-app" "$host_root/host"
note "gate host: $PORTAL_IMAGE /app + the $TESTER_IMAGE CLI, framework identity $tester_identity ($PLATFORM)"

# ───── THE MODULE HALF OF THE COMBO (MeshWeaver#4413) ─────
# 🚨 An instance runs every installed package's COMPILED MODULE (the combo names it per package as
# `package.compiledModule`): the portal image ships only its boot modules, and AI, Chat,
# Collaboration and the rest are LANDED per package. The tester image ships no module at all. So a
# gate handed only the CONTENT registers no `Skill`/`Agent` type, `Store` (first in install order)
# fails "NodeType(s) not registered: Skill", and every later package "NodeType 'Store/Plugin' is not
# registered" — measured as 54 of 54 red on every slot that reached the gate, a verdict about the
# CONTENT whose cause was the INSTRUMENT.
#
# The bytes come from where every gate in the fleet takes them: the publication SEALED for this
# candidate's framework identity, per source (compose-sealed-modules.sh — the unit of consistency,
# no registry fallback), read with the same OIDC login the ACR pull above used, exactly as main-cd's
# `published-modules` job reads it. `--packages '*'` takes each source's whole sealed set; the
# verifier then loads ONLY the modules this combo declares (ComboModuleSet) and names the declared
# ones no seal carries. A source with no seal for this identity is RED here — never a gate run
# without the modules the instance lands.
module_args=()
sealed_args=()
# 🚨 THE SEALED NODETYPE BUNDLES (MeshWeaver#4413, option C step 1). Every source's publication
# also seals the NodeType bundles its own lane baked for this identity; the verifier reuses each one
# whose package is byte-for-byte this instance's tree (SealedBundleReuse) and bakes only the rest. A
# module source's bundles are fetched by the SAME compose call as its modules, from the SAME
# publication directory, so the two halves cannot come from two publications. For a source that
# lands no module, a failed fetch is NOT a red: it costs only the reuse, its packages are then baked
# from source exactly as before, and the line below says so by name.
if [ -n "$module_sources" ] && printf '%s\n' "$module_sources" | grep -qx ''; then
  fail "a package in the combo read from $where declares a compiled module but names no source, so there is no sealed publication to take its module from — nothing was verified and nothing is landed."
fi
sealed_root="$host_root/sealed-bundles"
rm -rf "$sealed_root"
storage_target="${BAKE_PUBLISH_TARGETS:-}"
storage_target="${storage_target%% *}"
if [ -n "$module_sources" ]; then
  bundles_root="$host_root/module-bundles"
  rm -rf "$bundles_root"
  mkdir -p "$bundles_root"
fi
sealed_sources=0
while IFS= read -r src; do
  [ -n "$src" ] || continue
  is_module_source=false
  if printf '%s\n' "$module_sources" | grep -qx -- "$src"; then is_module_source=true; fi
  if [ -z "$storage_target" ]; then
    # Only reachable for a source that lands no module: a module source asserted the share above.
    note "sealed-bundle reuse is OFF for a source: vars.BAKE_PUBLISH_TARGETS is empty, so its publication cannot be read — its packages are baked from source."
    continue
  fi
  mkdir -p "$sealed_root/$src"
  if [ "$is_module_source" = true ]; then
    modules_out="$bundles_root/$src"
  else
    modules_out="$host_root/unused-modules/$src"
  fi
  mkdir -p "$modules_out"
  set +e
  if [ "$PRIVATE" = false ]; then
    bash .github/scripts/compose-sealed-modules.sh --identity "$tester_identity" --packages '*' \
      --upstreams "$src" --out "$modules_out" --storage-target "$storage_target" \
      --bundles-out "$sealed_root/$src"
  else
    mkdir -p "$WORK_ROOT"
    bash .github/scripts/compose-sealed-modules.sh --identity "$tester_identity" --packages '*' \
      --upstreams "$src" --out "$modules_out" --storage-target "$storage_target" \
      --bundles-out "$sealed_root/$src" >>"$WORK_ROOT/modules-$tag.log" 2>&1
  fi
  compose_exit=$?
  set -e
  if [ "$compose_exit" -ne 0 ]; then
    if [ "$is_module_source" = true ]; then
      if [ "$PRIVATE" = false ]; then
        fail "the sealed module set of source '$src' for framework identity $tester_identity could not be composed (exit $compose_exit, above) — the gate would run without modules this instance lands, so nothing was verified and nothing is landed."
      else
        fail "a source's sealed module set for framework identity $tester_identity could not be composed (exit $compose_exit; source and output withheld: private roster row) — nothing was verified and nothing is landed."
      fi
    fi
    rm -rf "${sealed_root:?}/$src"
    if [ "$PRIVATE" = false ]; then
      note "source '$src' lands no module and its sealed publication for identity $tester_identity could not be read (exit $compose_exit, above) — none of its bundles is reused; its packages are baked from source."
    else
      note "a source that lands no module could not be read for identity $tester_identity (exit $compose_exit; withheld: private roster row) — its packages are baked from source."
    fi
    continue
  fi
  sealed_sources=$((sealed_sources + 1))
  sealed_args+=(--sealed-bundles "$sealed_root/$src")
done <<<"$bundle_sources"
rm -rf "$host_root/unused-modules"
if [ -n "$module_sources" ]; then
  module_args=(--module-bundles "$bundles_root")
  note "module half: the sealed module set of $(printf '%s\n' "$module_sources" | grep -c .) source(s) composed for identity $tester_identity"
fi
if [ "${#sealed_args[@]}" -gt 0 ]; then
  sealed_args+=(--framework-identity "$tester_identity")
fi
note "sealed NodeType bundles: fetched from $sealed_sources of $(printf '%s\n' "$bundle_sources" | grep -c . || true) source(s) for identity $tester_identity"

# 🚨 A private row's verifier output names every module it materialises, so it goes to a file that
# is never uploaded and only its line count is printed. The verdict below carries the counts.
# `--assembled`: the root phase 2b materialised, reused rather than fetched a second time.
# 🚨 THE BUDGET FOLLOWS THE JOB'S CLOCK (#4413). `GATE_TIMEOUT` is a CEILING, not a promise: the
# tool's clock starts HERE, after the materialisation above, which takes 1 to 11 minutes depending
# on how many sealed bundles the slot fetches (run 46229153847: 10.7 min on the largest slot). A
# fixed budget that assumed "about 8 minutes of setup" therefore outlived the job's own cap on the
# slowest slot: the runner cancelled it at 45 minutes, no verdict was landed, and the whole
# `Combo verification ran, or said why not` gate went red on a verdict that should have been a
# landed NotVerifiable naming the phase that ran out. Bash's `SECONDS` counts from this script's start.
gate_budget=$GATE_TIMEOUT
if [ -n "${JOB_SECONDS:-}" ]; then
  left=$(( JOB_SECONDS - SECONDS ))
  # Best-effort floor: with under 2 minutes left the tool cannot land a useful verdict either way;
  # 120s lets it fail fast and say why, and the 90s slack in JOB_SECONDS usually still covers it.
  [ "$left" -lt 120 ] && left=120
  [ "$left" -lt "$gate_budget" ] && gate_budget=$left
fi
note "tool budget ${gate_budget}s (ceiling ${GATE_TIMEOUT}s; ${SECONDS}s of the job's clock already spent materialising)"
verifier_cmd=(dotnet "$COMBO_VERIFIER" --assembled
  "$combo" "$PORTAL_IMAGE"
  --host "$host_root/host"
  --tag "$CANDIDATE"
  --verdict "$verdict"
  --work-root "$WORK_ROOT/$tag"
  --platform "$PLATFORM"
  --gate-timeout "$gate_budget"
  "${src_args[@]}"
  ${module_args[@]+"${module_args[@]}"}
  ${sealed_args[@]+"${sealed_args[@]}"})
if [ -n "${COMBO_COMPILE_CACHE:-}" ]; then
  mkdir -p "$COMBO_COMPILE_CACHE"
  verifier_cmd+=(--compile-cache "$COMBO_COMPILE_CACHE")
fi
set +e
if [ "$PRIVATE" = false ]; then
  "${verifier_cmd[@]}"
else
  mkdir -p "$WORK_ROOT"
  "${verifier_cmd[@]}" >"$WORK_ROOT/verifier-$tag.log" 2>&1
fi
verify_exit=$?
set -e
[ "$PRIVATE" = false ] || note "verifier output withheld (private roster row): $(awk 'END { print NR + 0 }' "$WORK_ROOT/verifier-$tag.log") line(s)"

# 🚨 A missing tester is a broken INSTRUMENT, not a verdict about the candidate: the verifier asserts
# its gate host before assembling anything, writes no verdict, and exits TESTER_MISSING_EXIT
# (DockerImageGate.TesterMissingExitCode). Nothing is landed — an instance must never read "the
# instrument was absent" as "the candidate was examined and could not be verified".
TESTER_MISSING_EXIT=3
[ "$verify_exit" -ne "$TESTER_MISSING_EXIT" ] \
  || fail "the composed gate for $CANDIDATE ($PLATFORM) is not runnable — its host lacks the tester CLI, its runtimeconfig or the portal's manifest, or the combo's compiled modules could not be composed (MeshWeaver#4413) — so there is no instrument to run: nothing was verified and NOTHING was landed. The verifier's message names what is missing (above, or in its withheld log for a private row)."
[ -f "$verdict" ] || fail "mw-combo-verify exited $verify_exit and wrote no verdict file — nothing was verified, so there is nothing to land."
KIND=$(jq -r '.verdict' <"$verdict")
note "verdict=$KIND for $CANDIDATE (tool exit $verify_exit)"

land_verdict
