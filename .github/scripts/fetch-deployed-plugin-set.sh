#!/usr/bin/env bash
# fetch-deployed-plugin-set.sh <out-dir> [<repo>]
#
# Downloads the NEWEST published plugin module set — EVERY module bundle the sealed `plugins`
# publication carries, as the newest promoted main-cd run on `main` handed it on
# (`published-module-set`: the bundles plus the publication's own `modules/_index`) — into <out-dir>.
# That platform is what the fleet self-rolls to, so these are the plugin BYTES the running portals
# load: the "plugin N" of the compatibility ladder (Doc/Architecture/PlatformCompatibilityLadder,
# policy platform-backwards-compatibility). The compatibility gate then links THESE unchanged bytes
# against a candidate platform (this pull request's core build).
#
# 🚨 THE WHOLE PUBLICATION, proven (MeshWeaver#7409). This used to fetch four hard-coded modules
# (AI, Markdown.Collaboration, Maps, Payments.Stripe), so a core change that broke any other published
# module passed the ladder green having checked nothing for it. Now the set is the publication's own
# index, and check-ladder-coverage.py refuses a module the index lists but no downloaded bundle
# provides.
#
# 🚨 TWO PRODUCERS, one set (2026-12-11). A line's own publishing run hands on
# `published-module-set`; artifacts live SEVEN days, so a line that publishes less than weekly lost
# its input — `main3` (last publish 2026-12-01) had none from 2026-12-09 and every pull request into
# it went red over a sealed set that still existed. So the default line's hourly tick ALSO re-hands
# on, per declared line, the set the line's floating label names (the newest PROMOTED set), read
# from the same sealed publication, as `ladder-input-<line>` (main-cd.yml `ladder-input`). This
# script takes the line's OWN promoted set whenever one is unexpired, and the copy only when none
# is: every promotion hands on its own set, so while one is readable it is the newest promoted set,
# and a copy (which may have read the label just before a promotion) can never outrank it. Once the
# own set has aged out, the label has not moved for seven days and any copy younger than that names
# it. A `ladder-input-<line>` counts only from a COMPLETED main-cd
# run on the DEFAULT branch whose "Ladder input: re-hand on" job succeeded, and only if the
# `ladder-input.json` it carries names this line.
#
# 🚨 Fails RED — never "nothing to check" — when no promoted run carries a set: a verdict over no
# plugins is not a verdict, and a gate that passed on a missing input is the skip-trapdoor AGENTS.md
# forbids. Needs GH_TOKEN with actions:read (the workflow's own token suffices; artifacts of this
# public repository are readable from fork pull requests too).
set -euo pipefail

out="${1:?usage: fetch-deployed-plugin-set.sh <out-dir> [<repo>]}"
repo="${2:-${GITHUB_REPOSITORY:-Systemorph/MeshWeaver}}"
full_set="published-module-set"
# TRANSITION ONLY: the per-module artifacts main-cd handed on before #7409. Read ONLY while no
# unexpired `published-module-set` exists on main at all (main-cd uploads the full set FIRST, so
# once one exists a run carrying only these cannot be newer). The narrower coverage is said out
# loud as a warning — it is four modules' evidence, never presented as the publication's.
legacy_modules=(MeshWeaver.AI MeshWeaver.Markdown.Collaboration MeshWeaver.Maps MeshWeaver.Payments.Stripe)
coverage_check="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/check-ladder-coverage.py"

# 🚨 THE LINE (policy `major-lines-run-separately`). Core CD delivers several branches (`main` = v4,
# `main3` = v3), each publishing its OWN set from its own main-cd runs, and every line's runs share
# one artifact listing. This used to read `head_branch == "main"` only, so once `main` published a
# v4 set every `main3` pull request linked v4 module bytes against its 3.1 platform and went RED
# (`references MeshWeaver.Mesh.Contract 4.0.0.0 (this platform carries 3.1.0.0)`) over a change that
# touched no module surface. The line is the branch the build under test is cut for: `MW_CORE_LINE`,
# else the pull request's base, else the pushed ref. Only a branch `.github/delivery-lines.json`
# declares is a line; anything else (a stacked pull request's feature base) reads the declared
# default line and SAYS so.
lines_file="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/delivery-lines.json"
[ -f "$lines_file" ] || { echo "::error::$lines_file is missing — the delivery lines cannot be read, so which line's plugin set to link is unknown; no verdict." >&2; exit 1; }
default_line=$(jq -r '.defaultBranch // empty' "$lines_file")
[ -n "$default_line" ] || { echo "::error::$lines_file declares no defaultBranch — no verdict." >&2; exit 1; }
# The declared lines, schema-checked like defaultBranch: a missing or malformed `lines` is RED, never
# read as "this branch is not a line" (which would quietly fall back to the default line).
declared_lines=$(jq -r 'if (.lines | type) == "array" and (.lines | length) > 0 and all(.lines[]; (.branch | type) == "string")
                         then .lines[].branch else error("lines") end' "$lines_file" 2>/dev/null) \
  || { echo "::error::$lines_file has no well-formed 'lines' array (each entry a 'branch' string) — no verdict." >&2; exit 1; }
# MW_CORE_LINE is the same override resolve-platform.py honours: a caller that knows its line says so.
requested_line="${MW_CORE_LINE:-${GITHUB_BASE_REF:-${GITHUB_REF_NAME:-}}}"
if [ -z "$requested_line" ]; then
  line="$default_line"
  echo "::warning::no delivery line requested (MW_CORE_LINE, GITHUB_BASE_REF and GITHUB_REF_NAME are all empty), so this ladder links the DEFAULT line's plugin set ('$line')."
elif grep -qxF -- "$requested_line" <<<"$declared_lines"; then
  line="$requested_line"
else
  line="$default_line"
  echo "::warning::'$requested_line' is not a declared core delivery line (.github/delivery-lines.json), so this ladder links the DEFAULT line's plugin set ('$line')."
fi

mkdir -p "$out"
# 🚨 EVERY lookup goes through github-api-get.py, never `gh api … || continue` (2026-10-27). That
# shape read a rate limit, a 5xx or a dropped connection as "this run is not a candidate", skipped
# every candidate, and concluded "the deployed plugin set is not available" — a fake verdict over a
# set that existed. Now only a genuine 404 skips a candidate; a rate limit / 5xx / transport failure
# that outlasts the retry budget ends the script RED as NO VERDICT (exit 3, the helper prints when to
# re-run), and any other refusal ends it red (exit 1). One budget covers every lookup below.
api_helper="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/github-api-get.py"
export GITHUB_API_DEADLINE="${GITHUB_API_DEADLINE:-$(( $(date +%s) + ${FETCH_API_BUDGET_SECONDS:-240} ))}"
# api <path> — the JSON on stdout. 404 → return 4 (the caller skips); anything else → exit the script.
api() {
  local rc=0
  python3 "$api_helper" "$1" || rc=$?
  return "$rc"
}
# download_artifact <name> <dir> — the artifact <name> of the CHOSEN run, unpacked into <dir>, through
# the same classifier (MeshWeaver#7448). This was `gh run download … || "if gh printed a rate limit
# above, this is NO VERDICT"`: a sentence that asked the reader to classify the outage the script had
# not. Now a rate limit / 5xx / dropped connection past the budget exits 3 naming the reset, and a 404
# (the artifact expired between the listing and the download) is a plain red, never NO VERDICT.
download_artifact() {
  local name="$1" dir="$2" id rc=0 zip
  id=$(jq -r --arg n "$name" '[.artifacts[] | select(.expired == false and .name == $n) | .id] | first // empty' <<<"$chosen_arts")
  [ -n "$id" ] || { echo "::error::run $chosen advertises $name but its listing carries no id for it — no verdict." >&2; exit 1; }
  zip="$(mktemp "${TMPDIR:-/tmp}/deployed-set.XXXXXX")"
  python3 "$api_helper" "repos/$repo/actions/artifacts/$id/zip" --download "$zip" || rc=$?
  case "$rc" in
    0) ;;
    4) rm -f "$zip"; echo "::error::run $chosen advertised $name (artifact $id) but GitHub answered 404 for its download — it expired or was deleted after the listing; no verdict over a set that cannot be read." >&2; exit 1 ;;
    *) rm -f "$zip"; stop_unless_absent "$rc" "downloading $name (artifact $id) of run $chosen" ;;
  esac
  mkdir -p "$dir"
  python3 -m zipfile -e "$zip" "$dir" \
    || { rm -f "$zip"; echo "::error::the $name artifact of run $chosen downloaded but is not a readable zip — no verdict." >&2; exit 1; }
  rm -f "$zip"
}
# stop_unless_absent <rc> <what> — return 0 for a 404 (skip it), otherwise end the script red.
stop_unless_absent() {
  case "$1" in
    4) return 0 ;;
    3) echo "::error::$2: NO VERDICT — the GitHub API could not be asked (see the line above); this is not a finding that the deployed plugin set is missing. Re-run after the reset." >&2; exit 3 ;;
    *) echo "::error::$2 failed (exit $1) — the deployed plugin set cannot be located; no verdict." >&2; exit 1 ;;
  esac
}

# COMPLETED runs only — an in-progress run may already carry the bundles of a set it has not
# finished promoting — and below, only one whose `promote` job SUCCEEDED: those bundles shipped with a
# promoted set, which is what the fleet rolls to. (A run can be red for other reasons — a satellite
# leg, an arm64 bake — and still have promoted; the promote job, not the run's colour, is the fact.)
# 🚨 The candidates come from the ARTIFACTS, not from a window of runs. This used to scan the last 40
# main-cd runs; a CD outage of ~30 failing/cancelled runs (2026-10-05/06, #10008→#10036) pushed the last
# promoted run out of that window while its four bundles were still downloadable for days — and every
# core pull request's ladder went red over a set that existed. The question is "the newest unexpired
# bundle set from a promoted main-cd run on main", so it is asked of the artifact listing itself, newest
# first; retention (not a run count) is the only horizon.
refresh_set="ladder-input-$line"
# candidates_of <artifact-name> <branch> <kind> — "<created_at> <run id> <kind>" rows (newest first)
# for the unexpired artifacts of that name uploaded by a run on <branch>. A 404 for the listing is an
# empty answer; anything else that is not an answer stops RED.
# 🚨 EVERY LINE SHARES ONE LISTING, newest first, 100 to a page — and a busy line fills page 1 in under
# three days (measured 2026-12-26: 313 `published-module-set`, page 1 back to 12-23), so a quiet line's
# own set sits on a later page. EVERY page is read, up to the first one with nothing unexpired (newest
# first, so what follows has expired too): a candidate on page 1 may still be rejected, and the promoted
# run to fall back to may be on page 2.
# What each listing held is said on stderr (stdout is the answer): "not available" must show what it is
# concluded from (#10227).
candidates_of() {
  local listing rc rows="" more total=0 seen=0 page=0 n live
  while :; do
    page=$((page + 1)); rc=0
    listing=$(api "repos/$repo/actions/artifacts?name=$1&per_page=100&page=$page") || rc=$?
    if [ "$rc" -ne 0 ]; then
      stop_unless_absent "$rc" "listing the $1 artifacts on $repo (page $page)"
      echo "  $1: GitHub answered 404 for the listing (page $page)" >&2
      break
    fi
    more=$(jq -r --arg b "$2" --arg k "$3" '[.artifacts[] | select(.expired == false and .workflow_run.head_branch == $b)
        | {c: (if (.created_at // "") == "" then "-" else .created_at end), r: .workflow_run.id}] | unique_by(.r) | sort_by(.c) | reverse | .[] | "\(.c) \(.r) \($k)"' <<<"$listing")
    [ -z "$more" ] || rows="${rows:+$rows$'\n'}$more"
    n=$(jq '.artifacts | length' <<<"$listing")
    live=$(jq '[.artifacts[] | select(.expired == false)] | length' <<<"$listing")
    seen=$((seen + n))
    total=$(jq --argjson seen "$seen" '.total_count // $seen' <<<"$listing")
    if [ "$live" -eq 0 ] || [ "$seen" -ge "$total" ]; then break; fi
  done
  # The listing can shift between two page requests, so a run may sit on both: keep its first row.
  rows=$(awk 'NF && !have[$2]++' <<<"$rows")
  echo "  $1: $seen of $total artifact(s) read, $(sed '/^$/d' <<<"$rows" | wc -l | tr -d ' ') unexpired from line '$2'" >&2
  [ -z "$rows" ] || printf '%s\n' "$rows"
}
# reject <why> — one line per candidate run passed over, so a "not available" can be read back (#10227).
reject() { echo "  run $run rejected: $1"; }

# The line's own promoted sets first (newest first), then the default line's re-handed-on copies.
# Two plain assignments, never a pipeline: an `exit 3` (NO VERDICT) inside candidates_of must end the
# script, which it does only from a command substitution that `set -e` sees fail. candidates_of
# already orders each list newest first.
own_sets=$(candidates_of "$full_set" "$line" full)
copies=$(candidates_of "$refresh_set" "$default_line" refresh)
candidates=$(printf '%s\n%s\n' "$own_sets" "$copies" | sed '/^$/d')
shape="full"
if [ -z "$candidates" ]; then
  candidates=$(candidates_of "module-bundle-${legacy_modules[0]}" "$line" legacy)
  shape="legacy"
fi

chosen=""
chosen_arts=""
chosen_sha=""
chosen_kind=""
while read -r _created run kind; do
  [ -n "${run:-}" ] || continue
  # The artifact must come from main-cd (any other workflow uploading the same name is not a set).
  run_json=$(api "repos/$repo/actions/runs/$run") || { stop_unless_absent $? "reading run $run"; reject "GitHub answered 404 for the run"; continue; }
  wf=$(jq -r '[.path, .status] | join(" ")' <<<"$run_json")
  case "$wf" in ".github/workflows/main-cd.yml completed") ;; *) reject "it is '$wf', not a completed main-cd run"; continue ;; esac
  arts=$(api "repos/$repo/actions/runs/$run/artifacts?per_page=100") || { stop_unless_absent $? "listing the artifacts of run $run"; reject "GitHub answered 404 for its artifact listing"; continue; }
  names=$(jq -r '[.artifacts[] | select(.expired == false) | .name] | join(" ")' <<<"$arts")
  case "$kind" in
    full) wanted=("$full_set") ;;
    refresh) wanted=("$refresh_set") ;;
    *) wanted=("${legacy_modules[@]/#/module-bundle-}") ;;
  esac
  missing=""
  for w in "${wanted[@]}"; do
    case " $names " in *" $w "*) ;; *) missing="$missing $w" ;; esac
  done
  if [ -n "$missing" ]; then
    reject "no unexpired$missing among the $(jq -r '(.artifacts | length) as $n | "\($n) of \(.total_count // $n)"' <<<"$arts") artifact(s) listed"
    continue
  fi
  jobs=$(api "repos/$repo/actions/runs/$run/jobs?per_page=100") || { stop_unless_absent $? "listing the jobs of run $run"; reject "GitHub answered 404 for its job listing"; continue; }
  # A promoted set: the run's `Promote:` job. A re-handed-on set: that line's "Ladder input: re-hand
  # on" job (it read the set the line's label — moved only by promote — names).
  if [ "$kind" = "refresh" ]; then job="Ladder input: re-hand on $line's "; else job="Promote:"; fi
  promoted=$(jq -r --arg j "$job" '[.jobs[] | select(.name | startswith($j)) | .conclusion] | first // empty' <<<"$jobs")
  if [ "$promoted" = "success" ]; then chosen="$run"; chosen_arts="$arts"; chosen_kind="$kind"; chosen_sha=$(jq -r '.head_sha' <<<"$run_json"); break; fi
  if [ -n "$promoted" ]; then reject "its '$job' job concluded '$promoted', not 'success'"
  else reject "no '$job' job with a conclusion among the $(jq -r '(.jobs | length) as $n | "\($n) of \(.total_count // $n)"' <<<"$jobs") job(s) listed"; fi
done <<<"$candidates"

[ -n "$chosen" ] || { echo "::error::no COMPLETED main-cd run on line '$line' that still holds an unexpired $full_set artifact and PROMOTED its set, and no main-cd run on '$default_line' that re-handed on line '$line''s promoted set as an unexpired $refresh_set (or, before either exists, all four legacy module-bundle-* artifacts) — the deployed plugin set is not available, so no compatibility verdict can be given. What each listing held and why each run was rejected is printed above. The default line's hourly tick re-hands it on (main-cd.yml job ladder-input, read its log); do NOT waive this check."; exit 1; }

if [ "$chosen_kind" = "refresh" ]; then
  shape="refresh"
  download_artifact "$refresh_set" "$out"
  # The copy must say it IS this line's set — a mislabelled upload is red, never linked.
  [ -f "$out/ladder-input.json" ] || { echo "::error::$refresh_set of run $chosen carries no ladder-input.json — no verdict over a set that does not say whose it is." >&2; exit 1; }
  got_line=$(jq -r '.line // empty' "$out/ladder-input.json")
  [ "$got_line" = "$line" ] || { echo "::error::$refresh_set of run $chosen carries a ladder-input.json naming line '${got_line:-<none>}', not '$line' — no verdict over a set that does not say it is this line's." >&2; exit 1; }
  echo "re-handed-on set: $(jq -c . "$out/ladder-input.json")"
  # The platform commit of a re-handed-on set is not the run's (that is the default line's tip).
  chosen_sha=$(jq -r '.tester // empty' "$out/ladder-input.json")
  python3 "$coverage_check" --index "$out/$full_set.index" --bundles-dir "$out"
elif [ "$shape" = "full" ]; then
  download_artifact "$full_set" "$out"
  # 🚨 Every module the publication's index lists must be on the ladder (#7409) — or RED.
  python3 "$coverage_check" --index "$out/$full_set.index" --bundles-dir "$out"
else
  for m in "${legacy_modules[@]}"; do
    download_artifact "module-bundle-$m" "$out/$m"
  done
  n=$(find "$out" -name '*.module.nupkg' | wc -l | tr -d ' ')
  [ "$n" -eq "${#legacy_modules[@]}" ] || { echo "::error::expected ${#legacy_modules[@]} module bundles from run $chosen, found $n"; exit 1; }
  echo "::warning::LADDER COVERAGE NOT MEASURED: no promoted main-cd run on line '$line' holds a $full_set yet, so this ladder links only the ${#legacy_modules[@]} legacy per-module bundles (${legacy_modules[*]}) — NOT every module the sealed plugins publication carries (#7409). The next promoted main-cd run hands on the whole publication."
fi
sha="$chosen_sha"
echo "deployed plugin set: main-cd run $chosen on line $line (platform $sha, $shape set) — $(find "$out" -name '*.module.nupkg' -exec basename {} \; | sort | tr '\n' ' ')"
if [ -n "${GITHUB_OUTPUT:-}" ]; then
  { echo "run=$chosen"; echo "sha=$sha"; echo "shape=$shape"; echo "line=$line"; } >> "$GITHUB_OUTPUT"
fi
