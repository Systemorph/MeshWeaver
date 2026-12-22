#!/usr/bin/env bash
# compose-sealed-modules.sh — take a gate's module bundles FROM THE SEALED PUBLICATION it seeds,
# never from the registry's package endpoint.
#
#   compose-sealed-modules.sh --identity <framework-identity> --packages "AI Essentials" \
#       --upstreams "plugins [socialmedia …]" --out <dir> \
#       ( --registry-url <url> --registry-key <mwi_…> | --storage-target <account>/<share>[/<base>] )
#
# 🚨 WHY THIS EXISTS (MeshWeaver#2698, 2026-08-29/30). A publication is sealed against the exact
# module bytes its bake composed (`--module`). The registry's package endpoint
# (`/api/plugins/bundles/<pkg>/<version>`) serves whatever the module's OWN lane published last,
# under a content version that does not move when a rebuild changes the bytes. A gate that seeds
# publication X but composes modules from the registry therefore judges NodeType assemblies built
# against one MeshWeaver.AI while running another — and the boot seeder rightly DECLINES every one
# of them ("dependency record mismatch — built against mvid:…, live is mvid:…"). That decline was
# fleet-wide on 2026-08-29: every satellite red, no diff in any of them.
#
# The publication is the unit of consistency. Since MeshWeaver#2707 a sealed publication carries the
# bundles it composed under `modules/` with its own `_index`, and the registry serves them at
# `…/prebuilt/<identity>/<source>/modules[/<bundle>]`. A gate pinned to identity X takes module
# bytes sealed FOR X — from the first upstream (in the order given) whose seal lists the package.
#
# 🚨 NO FALLBACK. An upstream with no seal for this identity, a seal that predates module sealing
# (no `modules/_index` — republish it under a core that carries #2707), or a package no upstream
# sealed, all fail RED naming the identity. Falling back to the registry would reproduce today's
# decline under a green tick — the exact shape a gate must never take.
set -euo pipefail

identity="" packages="" upstreams="" out="" registry_url="" registry_key="" storage_target="" generations="" index_out="" bundles_out=""
while [ $# -gt 0 ]; do
  case "$1" in
    --identity)       identity="${2:-}";       shift 2 ;;
    --packages)       packages="${2:-}";       shift 2 ;;
    --upstreams)      upstreams="${2:-}";      shift 2 ;;
    --out)            out="${2:-}";            shift 2 ;;
    --registry-url)   registry_url="${2:-}";   shift 2 ;;
    --registry-key)   registry_key="${2:-}";   shift 2 ;;
    --storage-target) storage_target="${2:-}"; shift 2 ;;
    # 🚨 The generations the CALLER already resolved, PER SOURCE, on the storage path
    # (MeshWeaver#3461): "<src>=<generation> <src>=<generation> …", an entry per upstream, the
    # value empty for one that is flat. A gate's `seed` step downloads each publication's bundles
    # and this script composes their module bytes; resolving the pointer independently in each
    # would let a pointer that advanced in between hand one gate one generation's BUNDLES and
    # another's MODULES — the cross-step form of the mix the per-module pin already prevents
    # inside one composition.
    #
    # 🚨 PER SOURCE, and that is not decoration: `--upstreams` is a LIST, so one scalar would be
    # applied to every upstream. A gate for `plugins education` would then read education's modules
    # out of a directory named after plugins' generation — or out of nothing. An entry a source has
    # no value for (or no entry at all) means "resolve the pointer for that source yourself".
    --generations)    generations="${2:-}";    shift 2 ;;
    # With `--packages '*'` only: write the ONE source's sealed module index (`modules/_index`, one
    # bundle name per line) to this file, so the caller can prove that what it hands on is the WHOLE
    # publication (MeshWeaver#7409 — main-cd's `published-modules` hands it to the ladder, which
    # refuses a module the index lists but no bundle provides: check-ladder-coverage.py).
    --index-out)      index_out="${2:-}";      shift 2 ;;
    # With `--packages '*'` and `--storage-target` only: ALSO download the ONE source's sealed
    # NodeType bundles — every `*.zip` its `_complete` lists — into this directory, from the SAME
    # publication directory (generation) the module set was read from (MeshWeaver#4413). The combo
    # gate consumes them instead of re-baking the producing repositories' trees from source; the
    # module half and the bundle half of one source must be one publication, or the bundles'
    # dependency records name module builds the gate does not load.
    --bundles-out)    bundles_out="${2:-}";    shift 2 ;;
    *) echo "::error::compose-sealed-modules.sh: unknown argument '$1'"; exit 2 ;;
  esac
done

for required in identity packages upstreams out; do
  [ -n "${!required}" ] || { echo "::error::compose-sealed-modules.sh: --${required} is required"; exit 2; }
done
# `--packages '*'` — EVERY package the ONE named source sealed for this identity (MeshWeaver#3583).
# The publish-bake lane's previous-epoch leg uses it to CARRY FORWARD its own sealed module set:
# what it must reproduce is exactly what the old epoch's publication holds, so the set is read off
# that seal, never re-listed by the caller. One source only: across several, "every package" would
# be a union nobody sealed together.
ALL_PACKAGES=false
if [ "$packages" = "*" ]; then
  # shellcheck disable=SC2086 # word count of the whitespace-separated list
  set -- $upstreams
  [ $# -eq 1 ] || { echo "::error::compose-sealed-modules.sh: --packages '*' takes exactly ONE --upstreams source (got: $upstreams) — 'every package' across several seals is a union nobody sealed together"; exit 2; }
  ALL_PACKAGES=true
  ALL_SOURCE="$1"
fi
if [ -n "$index_out" ] && [ "$ALL_PACKAGES" != "true" ]; then
  echo "::error::compose-sealed-modules.sh: --index-out applies to --packages '*' only — a caller-chosen package list is not the publication's index"; exit 2
fi
if [ -n "$bundles_out" ] && [ "$ALL_PACKAGES" != "true" ]; then
  echo "::error::compose-sealed-modules.sh: --bundles-out applies to --packages '*' only — the bundles are one source's whole sealed set"; exit 2
fi
if [ -n "$bundles_out" ] && [ -n "$registry_url" ]; then
  echo "::error::compose-sealed-modules.sh: --bundles-out reads the publication from --storage-target; the registry path does not carry it"; exit 2
fi
if [ -n "$registry_url" ]; then
  [ -n "$registry_key" ] || { echo "::error::compose-sealed-modules.sh: --registry-url needs --registry-key"; exit 2; }
elif [ -z "$storage_target" ]; then
  echo "::error::compose-sealed-modules.sh: pass --registry-url/--registry-key or --storage-target"; exit 2
fi
case "$identity" in */*|*..*|"") echo "::error::compose-sealed-modules.sh: identity '$identity' is not a bare name"; exit 2 ;; esac
# A generation is a NAME, exactly as a pointer is: it must never address bytes outside its own
# source directory. Refused rather than sanitised — a caller that passed one is stating a fact.
for _pair in $generations; do
  case "$_pair" in
    *=*) ;;
    *) echo "::error::compose-sealed-modules.sh: --generations takes '<source>=<generation>' entries; '$_pair' is not one"; exit 2 ;;
  esac
  case "${_pair%%=*}" in
    ""|*/*|*..*) echo "::error::compose-sealed-modules.sh: --generations entry '$_pair' does not name a bare source"; exit 2 ;;
  esac
  case "${_pair#*=}" in
    "") ;;
    .|..|*/*|*\\*) echo "::error::compose-sealed-modules.sh: --generations entry '$_pair' does not name a single directory"; exit 2 ;;
  esac
done
[ -z "$generations" ] || [ -n "$storage_target" ] || { echo "::error::compose-sealed-modules.sh: --generations applies to --storage-target only; on the registry path the module-set index names the generation it was read from"; exit 2; }

# The caller's generation for ONE source, or empty when it named none.
generation_of() { # <source>
  local want="$1" pair
  for pair in $generations; do
    [ "${pair%%=*}" = "$want" ] || continue
    printf '%s' "${pair#*=}"
    return 0
  done
}

mkdir -p "$out"
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT

# ── ask the share whether a path exists: true, false, or COULD NOT BE READ ────────────────────
# 🚨 Three answers, never two. `false` is the share's own answer; `unknown` is the absence of one,
# and the reason goes to stderr, because a swallowed reason is what made a login problem read as
# "no SEALED publication" on five combo runs of 2026-12-22 (Doc/Architecture/ComboGateWiring).
# A call that did not land is re-asked a bounded number of times. An EXPIRED sign-in
# (AADSTS700024) is not: the CLI replays the same assertion, so asking again cannot change the answer.
share_exists() { # <file|directory> <account> <share> <path> → true | false | unknown
  local kind="$1" account="$2" share="$3" path="$4" flag=--path answer reason err attempt=0 delay
  [ "$kind" = file ] || flag=--name
  err="$(mktemp)"
  while :; do
    answer=$(az storage "$kind" exists --account-name "$account" --share-name "$share" \
      "$flag" "$path" --auth-mode login --backup-intent --query exists -o tsv \
      --only-show-errors 2>"$err") || answer=""
    case "$answer" in true|false) rm -f "$err"; printf '%s' "$answer"; return 0 ;; esac
    reason=$(tr '\n\r' '  ' < "$err" | cut -c1-400)
    attempt=$((attempt + 1))
    # shellcheck disable=SC2086 # the delays are a word list
    delay=$(printf '%s\n' ${SHARE_READ_DELAYS-5 15} | sed -n "${attempt}p")
    case "$reason" in *AADSTS700024*) delay="" ;; esac
    [ -n "$delay" ] || break
    echo "could not read whether $kind '$path' exists (${reason:-no answer and no error}) — re-asking in ${delay}s, attempt $((attempt + 1))" >&2
    sleep "$delay"
  done
  rm -f "$err"
  echo "::warning title=Sealed publication unreadable::whether $kind '$path' exists could not be read after $attempt attempt(s): ${reason:-no answer and no error}" >&2
  case "$reason" in
    *AADSTS700024*) echo "::warning title=Login assertion expired::the first storage token was asked for after the GitHub login assertion had expired (about 10 minutes after azure/login). Run prime-storage-token.sh right after the login." >&2 ;;
  esac
  printf 'unknown'
}

# ══════════════ THE PUBLICATION POINTER (MeshWeaver#3461, phase 3) ══════════════
#
# A source directory MAY hold `_current`: one line naming the SUBDIRECTORY that holds the
# publication which currently applies. Absent, the source directory IS its own publication
# directory — the flat layout, which every publication ALSO writes as a compatibility copy. Since
# #3461 phase 4 the lane's `publication-layout` defaults to `generation`, so an absent pointer means
# "this prefix has not been published since the flip", not "the fleet is flat".
#
# 🚨 WHY THIS FILE NEEDED IT. Phase 1 routed every reader the PORTAL IMAGE carries through
# `ShippedPrebuiltBundles.PublicationDirectoryOf`; this script is not one of them — it is fetched
# over the contents API onto a runner — so it kept composing paths under the bare prefix. That is
# harmless only while nothing writes a generation. The moment a prefix is flipped, this reader is
# left on the flat compatibility copy while pointer-following readers have moved on; at phase 5,
# when the flat copy is dropped, it breaks outright. `SealedPublicationGenerations.md` names it and
# `compose-sealed-modules.sh` by name as a PRECONDITION on flipping any prefix.
#
# 🚨 And MeshWeaver#4172 made it load-bearing rather than merely tidy: a downstream publication now
# seals only its OWN modules, so an upstream's module bytes are reachable through the upstream's own
# seal and nowhere else. There is no downstream copy left to fall back on.
#
# 🚨 THE RULES ARE THE READER'S, EXACTLY (`ShippedPrebuiltBundles.PublicationDirectoryOf`, and the
# resolvers in publish-bake-bundles.sh, bake-scope.sh and carry-forward-bundles.sh). It NEVER fails;
# it falls back. Absent, blank, unreadable, not a single path segment, or naming a directory that is
# not there ⇒ the source directory. A pointer is a NAME: it must never be able to address bytes
# outside its own source directory. Change one copy, change all of them.
POINTER="_current"
RESOLVED_DIR=""
resolve_publication_dir() { # <account> <share> <source-dir>
  local account="$1" share="$2" source_dir="$3" exists named local_pointer
  RESOLVED_DIR="$source_dir"
  exists=$(share_exists file "$account" "$share" "$source_dir/$POINTER")
  [ "$exists" = "true" ] || return 0
  local_pointer="$(mktemp)"
  if ! az storage file download --account-name "$account" --share-name "$share" \
      --path "$source_dir/$POINTER" --dest "$local_pointer" \
      --auth-mode login --backup-intent --only-show-errors > /dev/null 2>&1; then
    rm -f "$local_pointer"
    return 0
  fi
  named=$(sed -e 's/[[:space:]]*$//' -e 's/^[[:space:]]*//' "$local_pointer" | grep -m1 '[^[:space:]]' || true)
  rm -f "$local_pointer"
  [ -n "$named" ] || return 0
  case "$named" in
    # A rooted name always contains a '/', so `*/*` already covers it — shellcheck SC2222 is
    # right that a separate `/*` arm can never match anything this one does not.
    .|..|*/*|*\\*)
      echo "::warning::$source_dir/$POINTER names '$named', which is not a single directory name — reading $source_dir as its own publication directory."
      return 0 ;;
  esac
  exists=$(share_exists directory "$account" "$share" "$source_dir/$named")
  if [ "$exists" != "true" ]; then
    echo "::warning::$source_dir/$POINTER names generation '$named', which is not on the share (exists=$exists) — reading $source_dir as its own publication directory."
    return 0
  fi
  RESOLVED_DIR="$source_dir/$named"
  return 0
}

# ── re-ask a registry that has not answered yet ───────────────────────────────────────────────
# 🚨 A 5xx is not an answer — it is the ABSENCE of one. Promoting the platform ROLLS the portal
# that serves this registry, so every promotion opens a window in which a dependent repo's gate
# reads a 503 through no fault of its own diff (MeshWeaver#2787: three promotions in one day, six
# repos reading this endpoint). Refusing on it makes the fleet's CI a function of deploy timing.
#
# A DEFINITE answer is untouched and still refuses at once — 404 (unsealed / predates module
# sealing) and 401/403 (no grant) are decisions the registry has already made, and waiting on one
# only delays the message naming it. Same distinction, same reason, as MeshWeaver#2836 on the
# portal side: branch on what the server SAID, never on "the read failed".
#
# 🚨 A retry, NOT a skip-trapdoor: when the attempts are spent the last status is returned and
# every caller still fails RED — a registry that is genuinely down fails the gate exactly as it
# did before, about three minutes later.
#
# 🚨 There is a SECOND copy of this function, in .github/workflows/node-repo-gate.yml (same
# policy, REGISTRY_KEY spelled upper-case there). It is duplicated ON PURPOSE rather than
# factored into a third file: THIS script is fetched from core at a pinned `platform-ref` while
# that workflow is pinned by the caller's `uses:`, so a shared file would be a THIRD
# independently-pinned artefact — the exact skew that once let an old workflow drive a new
# script and seal an empty module set. Change one, change both.
#
# 🚨 <generation> PINS THE PUBLICATION INSTANCE (MeshWeaver#3401). Reading the module-set index
# and then each bundle it names is N+1 reads of a directory the publisher may reseal underneath
# us; sending it as If-Match makes the server answer 412 rather than silently handing back bytes
# from a different publication than the index described. Opt-in: a registry predating #3401
# publishes no generation, the header is then absent, and the behaviour is exactly as before.
registry_get() { # <url> <out-file> [generation] → echoes the final HTTP status
  local url="$1" out="$2" generation="${3:-}" code="" attempt=0
  local -r delays="15 30 60 90"
  # An `if`, not `[ … ] && …`: bash exempts a non-final `&&` operand from `set -e` today, but
  # only because this is not the function's last statement — an `if` cannot become a silent
  # early return when someone moves it.
  local -a precondition=()
  if [ -n "$generation" ]; then precondition=(-H "If-Match: $generation"); fi
  while :; do
    code=$(curl -sS -o "$out" -w '%{http_code}' \
             -H "Authorization: Bearer $registry_key" \
             ${precondition[@]+"${precondition[@]}"} "$url") || code="000"
    case "$code" in
      # Transient: a roll window, a gateway blip, or a connection that never landed (000).
      408|429|5??|000) ;;
      *) printf '%s' "$code"; return 0 ;;
    esac
    attempt=$((attempt+1))
    local delay
    delay=$(printf '%s\n' $delays | sed -n "${attempt}p")
    [ -n "$delay" ] || { printf '%s' "$code"; return 0; }
    echo "registry answered $code for $url — transient (a platform roll looks like this);" \
         "re-asking in ${delay}s, attempt $((attempt+1))" >&2
    sleep "$delay"
  done
}

# ── one upstream's sealed module set (an index), or a RED reason ──────────────────────────────
# Writes the listed bundle names, one per line, into <list-file>, and the publication GENERATION
# the index carried into <generation-file> (empty on a registry that predates MeshWeaver#3401, or
# on the storage path, which reads the share directly). Exit 1 with ::error when the upstream has
# no seal for this identity or the seal predates module sealing — both are stop conditions, not
# misses. 🚨 The list goes to a FILE, never stdout: the first version returned it on stdout and
# the caller captured it, so every ::error this function printed vanished into the list file and
# a red gate showed nothing but "exit code 1" (Manufacturing run 33283588300).
sealed_modules_of() { # <source> <list-file> <generation-file>
  local src="$1" list="$2" genfile="$3"
  : > "$genfile"
  case "$src" in */*|*..*|"") echo "::error::upstream '$src' is not a bare source name"; return 1 ;; esac
  if [ -n "$registry_url" ]; then
    local base="${registry_url%/}/api/plugins/bundles/prebuilt/$identity/$src"
    local code
    code=$(registry_get "$base/modules" "$work/$src.modules.json")
    case "$code" in
      200) ;;
      404)
        echo "::error::upstream '$src' answers 404 for the module set of identity $identity at $base/modules: $(tr -d '\n' < "$work/$src.modules.json" | head -c 300)"
        echo "::error::Either '$src' has no SEALED publication for this identity, or its publication predates module sealing (no modules/_index) — republish '$src' under a core that carries MeshWeaver#2707. Not composing from the registry instead: that is the decline this exists to end."
        return 1 ;;
      401|403)
        echo "::error::the registry refused registry-key for '$src' ($code) — the instance needs a whole-source grant '$src/*'."; return 1 ;;
      *)
        echo "::error::registry answered $code for $base/modules — refusing."; return 1 ;;
    esac
    jq -e '.modules | type == "array"' "$work/$src.modules.json" > /dev/null 2>&1 \
      || { echo "::error::$base/modules answered 200 but not a module-set index (starts: $(head -c 80 "$work/$src.modules.json" | tr -d '\n\r')…)"; return 1; }
    jq -r '.modules[]' "$work/$src.modules.json" > "$list"
    jq -r '.generation // empty' "$work/$src.modules.json" > "$genfile"
  else
    local account="${storage_target%%/*}" rest="${storage_target#*/}"
    local share="${rest%%/*}" base=""
    case "$rest" in */*) base="${rest#*/}" ;; esac
    local prefix="${base:+$base/}prebuilt-bundles/$identity/$src"
    # 🚨 The publication that APPLIES, never the prefix (MeshWeaver#3461). Under the flat layout
    # this resolves to the prefix itself and every path below is byte-identical to what it was.
    # A caller that has ALREADY resolved it for this gate passes it, and that answer wins: two
    # independent resolutions of one pointer are two publications whenever it moves between them.
    local dir pinned
    pinned=$(generation_of "$src")
    if [ -n "$pinned" ]; then
      dir="$prefix/$pinned"
    else
      resolve_publication_dir "$account" "$share" "$prefix"
      dir="$RESOLVED_DIR"
    fi
    # The generation this listing came from — the storage-path analogue of the registry index's
    # `generation` field, and it travels to fetch_module for exactly the same reason: every module
    # of one composition must come from the ONE publication instance the index was read from. Empty
    # under the flat layout, which is what the registry path already writes when it has none.
    case "$dir" in "$prefix"/*) printf '%s\n' "${dir#"$prefix"/}" > "$genfile" ;; esac
    local sealed
    sealed=$(share_exists file "$account" "$share" "$dir/_complete")
    case "$sealed" in
      true) ;;
      false) echo "::error::upstream '$src' has no SEALED publication under $account/$share/$dir for identity $identity (exists=false)."; return 1 ;;
      *) echo "::error::whether upstream '$src' has a sealed publication under $account/$share/$dir for identity $identity COULD NOT BE READ (exists=unknown; the reason is in the warning above). This says nothing about the publication: do not republish '$src' for it."; return 1 ;;
    esac
    if ! az storage file download --account-name "$account" --share-name "$share" \
         --path "$dir/modules/_index" --dest "$work/$src.modules.index" \
         --auth-mode login --backup-intent --only-show-errors > /dev/null 2>&1; then
      echo "::error::upstream '$src' is sealed under $account/$share/$dir but carries no modules/_index — the publication predates module sealing; republish '$src' under a core that carries MeshWeaver#2707."
      return 1
    fi
    grep -v '^[[:space:]]*$' "$work/$src.modules.index" > "$list" || true
  fi
}

# Returns 0 on success, 2 when the publication MOVED under this fetch (412 — the caller re-reads
# the module set that now applies), 1 for every other refusal.
fetch_module() { # <source> <bundle-name> <dest> [generation]
  local src="$1" name="$2" dest="$3" generation="${4:-}"
  if [ -n "$registry_url" ]; then
    local code
    code=$(registry_get \
      "${registry_url%/}/api/plugins/bundles/prebuilt/$identity/$src/modules/$name" "$dest" "$generation")
    case "$code" in
      200) return 0 ;;
      # 🚨 The publication was resealed between the index read and this one (MeshWeaver#3401).
      # Composing what we have would mix module bytes from two publications — the mvid mismatch
      # that DECLINES every NodeType assembly at adoption, silently. Say so and let the caller
      # re-read; never continue on the half we hold.
      412) echo "::notice::the '$src' publication was resealed while its module set was being composed (we held generation ${generation:-<none>}) — re-reading the publication that now applies."; return 2 ;;
      404) echo "::error::'$name' is listed in the '$src' sealed module set for identity $identity but the registry will not serve it — the seal and the store disagree, and that needs a republish. This is NOT the republish window: that answers 503 and is waited out above."; return 1 ;;
      *) echo "::error::could not fetch sealed module $name of '$src' for identity $identity — registry answered $code."; return 1 ;;
    esac
  else
    local account="${storage_target%%/*}" rest="${storage_target#*/}"
    local share="${rest%%/*}" base=""
    case "$rest" in */*) base="${rest#*/}" ;; esac
    # 🚨 PINNED to the generation the index came from (MeshWeaver#3461), which is the storage-path
    # equivalent of the registry path's If-Match. A pointer that moves between the listing and this
    # download cannot mix two publications' module bytes here: the generation directory is not
    # rewritten in place, so these bytes are the ones the index listed. Empty ⇒ the flat layout,
    # and the path is byte-identical to what it was.
    local dir="${base:+$base/}prebuilt-bundles/$identity/$src${generation:+/$generation}"
    az storage file download --account-name "$account" --share-name "$share" \
      --path "$dir/modules/$name" --dest "$dest" \
      --auth-mode login --backup-intent --only-show-errors > /dev/null \
      || { echo "::error::could not download sealed module $name of '$src' for identity $identity from $account/$share/$dir"; return 1; }
  fi
}

# ── one whole composition, against ONE publication instance per upstream ──────────────────────
# Reads every upstream's module set (in the order given; the first seal listing a package wins),
# then fetches each wanted package PINNED to the generation that listing came from. Returns 0 on
# success, 2 when a publication moved mid-composition (the caller re-reads), 1 on any refusal.
compose_once() {
  local src pkg wanted name frc
  for src in $upstreams; do
    sealed_modules_of "$src" "$work/$src.list" "$work/$src.generation" || return 1
    echo "upstream '$src' sealed $(grep -c '[^[:space:]]' "$work/$src.list" || true) module bundle(s) for identity $identity"
  done

  composed=0
  : > "$work/composed.list"
  if [ "$ALL_PACKAGES" = "true" ]; then
    # The packages ARE the seal's listing: `<pkg>.module.nupkg` → `<pkg>`. An EMPTY listing is a
    # sealed publication that owns no module, which is a legitimate answer and composes nothing.
    packages=$(sed -n 's/\.module\.nupkg$//p' "$work/$ALL_SOURCE.list" | tr '\n' ' ')
    echo "--packages '*': '$ALL_SOURCE' sealed [${packages% }] for identity $identity"
  fi
  for pkg in $packages; do
    wanted="$(printf '%s' "$pkg" | tr '[:upper:]' '[:lower:]').module.nupkg"
    found=""
    for src in $upstreams; do
      name=$(awk -v w="$wanted" 'tolower($0) == w { print; exit }' "$work/$src.list")
      if [ -n "$name" ]; then
        frc=0
        fetch_module "$src" "$name" "$out/$name" "$(cat "$work/$src.generation")" || frc=$?
        if [ "$frc" = 2 ]; then
          # 🚨 DISCARD THE HALF WE HOLD. A module bundle taken from the publication that has now
          # been superseded must not survive into the compile surface: mixing two publications'
          # module bytes is exactly the mvid mismatch that DECLINES every NodeType assembly at
          # adoption, and a stale file in $out would be composed as a `--module` regardless.
          rm -f "$out/$name"
          while IFS= read -r stale; do rm -f "$stale"; done < "$work/composed.list"
          return 2
        fi
        [ "$frc" = 0 ] || return "$frc"
        printf '%s\n' "$out/$name" >> "$work/composed.list"
        echo "composed $pkg from the sealed publication of '$src' for identity $identity ($name)"
        found="$src"; break
      fi
    done
    if [ -z "$found" ]; then
      echo "::error::no sealed upstream publication ($upstreams) for identity $identity carries module package '$pkg' (looked for $wanted). The upstream that owns it must compose it in its bake (module-artifacts / registry-modules) so its seal carries it; composing it from the registry here would be the decline this replaces."
      return 1
    fi
    composed=$((composed + 1))
  done
}

# 🚨 A COMPOSITION READS ONE PUBLICATION, OR NONE (MeshWeaver#3401). The index and the N bundle
# fetches are N+1 reads of a directory the publisher unseals, rewrites and re-seals — roughly a
# minute and a half per target, per publish, and both core CD and the Plugins satellite publish
# the `plugins` prefix. When that lands mid-composition the server answers 412 and this restarts
# against the publication that now applies; it never keeps the half it holds, and it never
# retries the read that failed. The bound is what makes it a read rather than a poll: a publisher
# resealing faster than a composition completes is a real condition, and it goes RED naming
# itself instead of spinning.
RESTARTS=2
composed=0
attempt=0
while :; do
  rc=0
  compose_once || rc=$?
  [ "$rc" = 2 ] || break
  attempt=$((attempt + 1))
  if [ "$attempt" -gt "$RESTARTS" ]; then
    echo "::error::the upstream publication(s) ($upstreams) for identity $identity were resealed under every one of $((RESTARTS + 1)) composition attempts — the publisher is republishing faster than a module set can be read. This is MeshWeaver#3401, not a fault of this repo's diff: re-run once the upstream's publish-bake has settled."
    exit 1
  fi
done
[ "$rc" = 0 ] || exit "$rc"
if [ -n "$index_out" ]; then
  cp "$work/$ALL_SOURCE.list" "$index_out"
  echo "wrote the '$ALL_SOURCE' sealed module index ($(grep -c '[^[:space:]]' "$index_out" || true) bundle(s)) to $index_out"
fi
# ── the source's sealed NodeType bundles (MeshWeaver#4413) ────────────────────────────────────
# Read from the publication directory the module set above came from — the generation it recorded —
# so the two halves are one publication. 🚨 Every name `_complete` lists is fetched or the script
# fails RED: a seal that lists a bundle the store will not serve is a seal and a store that disagree,
# and handing on part of it would let the gate rebuild the rest silently. The listing is read by
# NAME, never by a recursive batch: the CLI flattens what a batch finds, and a flat prefix may hold
# generation subdirectories whose bundles would be mixed in.
if [ -n "$bundles_out" ]; then
  mkdir -p "$bundles_out"
  b_account="${storage_target%%/*}"; b_rest="${storage_target#*/}"
  b_share="${b_rest%%/*}"; b_base=""
  case "$b_rest" in */*) b_base="${b_rest#*/}" ;; esac
  b_generation=$(cat "$work/$ALL_SOURCE.generation")
  b_dir="${b_base:+$b_base/}prebuilt-bundles/$identity/$ALL_SOURCE${b_generation:+/$b_generation}"
  az storage file download --account-name "$b_account" --share-name "$b_share" \
    --path "$b_dir/_complete" --dest "$work/$ALL_SOURCE.complete" \
    --auth-mode login --backup-intent --only-show-errors > /dev/null \
    || { echo "::error::could not read $b_account/$b_share/$b_dir/_complete — the '$ALL_SOURCE' publication's bundle listing for identity $identity cannot be read, so its bundles cannot be handed on."; exit 1; }
  fetched_bundles=0
  while IFS= read -r b_name; do
    b_name="${b_name%%[[:space:]]*}"
    case "$b_name" in
      "") continue ;;
      */*|*..*) echo "::error::$b_dir/_complete lists '$b_name', which is not a bare bundle name — refusing to fetch outside the publication."; exit 1 ;;
      *.zip) ;;
      *) continue ;;
    esac
    az storage file download --account-name "$b_account" --share-name "$b_share" \
      --path "$b_dir/$b_name" --dest "$bundles_out/$b_name" \
      --auth-mode login --backup-intent --only-show-errors > /dev/null \
      || { echo "::error::'$b_name' is listed in $b_account/$b_share/$b_dir/_complete but could not be downloaded — the seal and the store disagree, and that needs a republish of '$ALL_SOURCE'."; exit 1; }
    fetched_bundles=$((fetched_bundles + 1))
  done < "$work/$ALL_SOURCE.complete"
  echo "fetched $fetched_bundles sealed NodeType bundle(s) of '$ALL_SOURCE' for identity $identity into $bundles_out"
fi
echo "composed=$composed"
