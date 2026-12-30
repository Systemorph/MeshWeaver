---
Name: One Promotion Gate
Category: Architecture
Description: A core merge waits on no other repository (policy dependents-verify-on-their-side) — dependents verify a new sealed core set on their own side; always build the newest green core with the newest Plugins, and let exactly one gate decide what the fleet rolls to — the arming of a promoted set on its platform verdict (no longer on MeshWeaver.Plugins' dependent suites for that exact pair, see Platform and Module Deploy). What changed on 2026-09-27, why, and where each piece lives.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12h10"/><path d="M10 6l6 6-6 6"/><rect x="17" y="4" width="3" height="16" rx="1"/></svg>
---

# One Promotion Gate

> 🚨 **Superseded in part by [Platform and Module Deploy](../PlatformAndModuleDeploy)** (policies
> `platform-deploy-control-first`, `platform-module-deploy-separate`, `control-always-latest`).
> The arming mechanics below — the cursor, the completion marker, the resume, the bundle's base —
> are unchanged. What changed: a set is armed on the PLATFORM verdict (its compatibility ladder,
> and the control instance running it), not on a MeshWeaver.Plugins dependent-suites verdict; the
> control image is tagged for every accepted build FIRST (`control-first`), not after the fleet's
> arming; and core CD no longer packs, bakes or seals the Plugins publication. Where the text below
> says otherwise, that page wins.

**Three policies, one design** (register: [Policy Not Prose](../PolicyNotProse)):

| policy | the rule |
|---|---|
| ~~`core-merge-never-blocked`~~ → ~~`dependent-suites-affected-gate`~~ → `dependents-verify-on-their-side` | A core pull request merges on core's OWN required checks; no core job asks MeshWeaver.Plugins (or any satellite) to run anything, waits for it or reads its verdict. The intermediate policy made every core pull request wait on Plugins' affected suites against the candidate; that wait held a core runner per pull request for up to 45 minutes polling another repository, while the polled runs queued for the runners it held, and it was removed. Each dependent now verifies a new SEALED core set on its own side (its push runs and its once-a-day full run). |
| `build-latest-green` | Every CI consumer — Plugins pull requests, Plugins `main`, the image build — takes the NEWEST GREEN core `main` build. A red core `main` falls back to the last green one, never forward into red. No pin to move for ordinary changes; the freeze variable `MW_PLATFORM_REF` stays for incidents. |
| `one-promotion-gate` | The fleet rolls only to an ARMED set. A set is armed on its PLATFORM verdict (see the superseding note above — no Plugins verdict decides arming any more). No MeshWeaver.Plugins verdict decides a core merge either (`dependents-verify-on-their-side`): compatibility is seen in the dependents' own runs. Neither this arming nor the combo gate holds a roll on a core + plugin combination — the combo verdict is advisory ([Combo Gate Wiring](../ComboGateWiring)). |

## Why — measured on 2026-09-27

- **A green core PR waited four hours and was then ejected.** MeshWeaver#5807 was green at 13:21Z,
  sat in the merge queue, and its merge group failed at 17:21Z: *"MeshWeaver.Plugins did not answer
  within 42 min (no verdict yet). Silence is not a pass."* The queue waited synchronously on the
  other repository's runner capacity. (The merge queue on `main` was switched off the same day; the
  ruleset `main pr protection` carries no `merge_queue` rule.)
- **A two-repository change had to cross five hops in series:** core merge → core CD seal → Plugins
  pull request re-resolves the platform (after Plugins `main` had PASSED on it — the main-passed
  ceiling) → full Plugins CI → merge → the portal-image rebuild, queued behind any in-flight CD run.
- **The whole number is in** Systemorph/Memex `docs/build-bottlenecks-2026-09-27.md` (run ids,
  durations).

## The flow now

```
core PR ──(core's own checks)──► core main ──► Build and Test ──► main-cd
                                                                   │
Plugins push to main ──(image-relevant?)──► main-cd rebuild ───────┤  coalesced: one run in flight,
                                                                   │  the newest pending supersedes
                                                                   ▼
            gate: core main HEAD + Plugins main HEAD (at gate time), both in the promotion record
                                                                   │
                         build ─► promote (phases A+B: identity tags, CI pointers)
                                  + promotion record (artifact)    │
                                                                   ├─► verify, platform bake,
                                                                   │   Plugins seal, satellites …
                                                                   │   (CI reads the set NOW)
                                                                   ▼
   Plugins promotion-candidate.yml (poll, RETIRED) ──► core-candidate.yml: suites against the pair
                                                                   │ verdict at
                                                                   │ refs/core-candidate/pair-<core7>-p<plugins7>
                                                                   ▼
                  main-cd `arm` (every run) ──► phase C memex-portal-ai:<version>
                                                phase D <line>-latest pointers
                                                notify-platform-update (the release event)
                                                                   │
                                                                   ▼
                                     the fleet: Continuous on 3.0.0-ci* — rolls to ARMED tags only
```

### Never block a core merge

`Consolidate test results` needs no cross-repository job: the jobs `Dependent suites (request)` and
`Dependent suites (MeshWeaver.Plugins)`, their credential preflight (`Required CI inputs`) and the
`Breaks-plugins:` body declaration are gone from `dotnet-test.yml`, together with the scripts that
served only them (`await-dependent-verdict.py`, `check-plugins-break-declaration.py`,
`paired-plugins-head.py`). Core dispatches to no repository on a pull request
(`PlatformReleaseNotifyGuard.CoreDispatchesToNoRepository` holds it at zero, with no ledger).

**Where compatibility is verified instead** (policy `dependents-verify-on-their-side`):

- **On the dependent's side.** MeshWeaver.Plugins and every satellite build and test against the
  newest SEALED platform set on their own pushes (affected suites) and once a day (the full run). A
  core change that breaks one of them shows up there, as that repository's red, and is fixed by a
  counterpart pull request in whichever repository owns the defect.
- **On the deploy side — ADVISORY, not a hold.** The fleet rolls only to an ARMED set (below), but
  arming judges the PLATFORM's own evidence, never a dependent's suites. The combo verdict
  ([Combo Gate Wiring](../ComboGateWiring)) is advisory under policy
  `platform-rolls-independently-of-packages`: a Red is named among the roll's advisories and the
  failing modules keep their previous generation, while the platform still rolls; `NotVerifiable`
  and an absent verdict roll unverified, but a RUN of three consecutive `NotVerifiable` verdicts for
  one release line is an alarm (the gate has examined nothing — see *A run of NotVerifiable is an
  alarm* in [Combo Gate Wiring](../ComboGateWiring)). Promotion to stable is never decided by the
  combo verdict: it is the canary soak ([Canary per Major Line](../CanaryPerMajorLine)). So nothing
  on the deploy side replaces the removed pull-request wait — the dependent's own runs are the
  compatibility signal.

Measure the required set through the ruleset endpoint —
`gh api repos/Systemorph/MeshWeaver/rules/branches/main` — never the classic protection endpoint,
which answers 404 for this repository.

### Always build latest

- **The image** — `main-cd`'s `gate` resolves core `main` HEAD and MeshWeaver.Plugins `main` HEAD at
  gate time, and records both in the promotion record (the `<core7>-p<plugins7>` pair tag that
  used to carry them is retired — [Platform and Module Deploy](../PlatformAndModuleDeploy)). A push to
  Plugins `main` that can change the image dispatches a rebuild (Plugins
  `portal-image-rebuild.yml`, `scripts/portal-image-relevance.py`); main-cd's concurrency keeps one
  run in flight and ONE pending, so a burst of merges collapses to the newest — never a queue of
  stale builds, and no run already in flight is cancelled.
- **CI** — the platform resolver (`.github/scripts/resolve-platform.py`) takes the newest set whose
  platform trio is sealed (promote, verify, platform bake: every one of them runs ~5–30 minutes after
  a green core main commit and none waits for the fleet's gate), resolving a set that is promoted
  but not yet ARMED by the portal's staging tag `staging-<core7>-<run id>` from that run's
  promotion-record artifact (a set promoted before the pair tag's retirement: its
  `<core7>-p<plugins7>` tag). The run head can differ from the commit whose image the gate built, and
  the portal's bare core tag can move on a rebuild of the same core. The resolver checks the recorded
  identity and refuses a missing one instead of selecting the moving bare tag. A red core `main` publishes nothing, so
  the last green set is taken. Plugins pull requests no longer hold back to the set Plugins `main` last
  passed on by default; the label `platform:main-passed` asks for that ceiling.

### Page-one freshness

GitHub can return a cached page 1 of core main-CD runs that is stale but still younger than the
12-hour age guard. That made a consumer quietly choose an older sealed set even though newer sets
had completed (#73). Whenever a resolution has no proven ceiling shortfall — with no ceiling, or
with a caller-supplied main-passed ceiling that page 1 satisfies — the resolver now compares page 1 with a second query for main-CD runs created within that same 12-hour window.
A higher run number is a positive witness that page 1 omitted a run; the resolver re-reads page 1
up to the bounded retry limit and refuses to resolve from it if it remains stale. If the independent
query cannot be read, freshness is unverified and the resolver fails closed. A successful query
with no newer run proves nothing, so the existing age and ceiling rules still decide the result.

### One promotion gate

`promote` (phases A and B) makes a set usable by CI. It no longer ARMS it. The arming writes —
phase C, `memex-portal-ai:<version>` (what `SelfUpdateHostedService` lists, pattern `3.0.0-ci*`);
phase D, the `<major>-latest` / `<major.minor>-latest` / `3.0.0-latest` pointers; and the signed
release event (`notify-platform-update`) — moved to the `arm` job, which runs in EVERY main-cd run
and arms the newest promoted set that is

1. newer than every set already armed (never backwards — re-checked at the pointer write), and
2. carries a `success` verdict from MeshWeaver.Plugins for exactly its pair — key, core commit, base
   (the core commit of the newest ARMED set — below) and Plugins commit all checked
   (`.github/scripts/arm-promoted-set.py`, `--self-test`).

A missing verdict WAITS, a red one is REFUSED, a newer green one supersedes both. *(Historical:
`arm` no longer reads this verdict, and the poller that produced it was retired. See
[Platform and Module Deploy](../PlatformAndModuleDeploy), migration step 6.)* The verdict was
produced asynchronously by MeshWeaver.Plugins' `promotion-candidate.yml`, which polls for the newest
promoted-but-unarmed pair without a verdict and runs `core-candidate.yml` against it; when that run
finishes it dispatches main-cd so the arming does not wait for the hourly reconcile. Core sends
nothing to Plugins for this (`CoreDispatchesToNoRepository` stands); it only READS the verdict ref,
which is ledgered in `PlatformNeverDependsOnPluginsGuard.ApiReadLedger`.

### An arming is COMPLETE only when the whole sequence landed — and it is serialised

The cursor `arm` reads — the newest `<version>` tag on memex-portal-ai — moves at phase C, before phase
D (the line pointers) and before the release event. A failure after phase C would otherwise leave the
set counted as armed and never retried. So `notify-platform-update` writes a non-selectable marker,
`memex-portal-ai:arm-complete-<version>`, only after the build fact was delivered;
`arm-promoted-set.py armed-state` reports whether the newest armed set carries it; and while it does
not and nothing newer is green, `select --resume <version>` re-arms exactly that set (phase C is an
idempotent re-tag of the same digest; phase D and the event run again, and the control instance
consumes a repeated build fact idempotently). A newer green set still wins — arming it moves the
pointers and announces the line past the incomplete one. A set armed before the marker existed has no
promotion record to resume from and is reported, never failed.

Two runs can be in `arm` at once (the push lane and the reconcile lane are separate workflow
concurrency groups), so the job carries its own group, `main-cd-arm`, never cancelled: the read of
the cursor, the selection and the phase-C write happen one run at a time. The release event is a
separate job and re-checks at the send that no newer set was armed meanwhile, so an older set is never
announced after a newer one.

### The bundle's base is the newest ARMED set, never the first parent

A promoted set usually carries several core merges — the batch window coalesces them, and `pending`
takes only the newest unarmed pair and supersedes the older ones instead of queueing them — and ALL
of them reach the fleet the moment the set is armed. The record's `base` is what MeshWeaver.Plugins
diffs from to SELECT its suites and re-runs its control arm AT, and the verdict is pinned to it. A
first-parent base would therefore measure one merge of the bundle and arm every other merge
unmeasured — exactly how #5635/#5647/#5655 would reach the fleet if they landed in one set.

So `promote`'s record step takes `base` from the newest armed set: `arm-promoted-set.py armed-base`
reads memex-portal-ai's manifests (the armed `<version>` tag shares its manifest with the build's
staging tag, which `arm` writes it FROM; a set armed before the pair tag's retirement carries the
`<core7>-p<plugins7>` tag instead). The bare core sha tag can move to a newer build for the same core;
this happened on `3.0.0-ci.9564`, leaving its armed manifest with only the pair tag. The core commit
is resolved from the staging (or legacy pair) tag and checked to be an ANCESTOR of the candidate. `base..candidate` is then
exactly the merges the fleet has not seen. The record says which rule produced `base` in `base_kind`:

| `base_kind` | when | what happens |
|---|---|---|
| `armed` | the normal case | measured and armed as usual |
| `first-parent` | nothing was ever armed, or this commit IS the armed set | measured and armed; nothing wider exists |
| `unresolved` | the armed set could not be read, resolved, or is not an ancestor | promoted for CI as always, but `select` REFUSES to arm it and `pending` does not measure it (a warning names why); the next promoted set retries |

An `unresolved` base never holds CI and never arms merges nobody measured. A record written before
this rule carries no `base_kind` and is judged as before, so no set promoted during the transition is
stranded.

**What the gate does not hold:** promote, `verify-images`, the platform bake, the `plugins` publication (sealed by MeshWeaver.Plugins' own lane since #6143), the
satellites' compatibility legs and every CI resolver. `delivery-verdict` judges platform delivery
without `arm` or `notify-platform-update` (`PlatformDeliveryNeverWaitsOnPluginsGuard.
TheArmingIsNeverAPlatformDeliveryLeg`). What waits for Plugins is only the fleet's roll.

**The override.** `workflow_dispatch` of main-cd with `arm_override: <set>` and `arm_reason` arms
exactly that promoted set without a verdict — for an incident, recorded in the run summary. A set
that has no promotion record is refused, never substituted. A single instance is still forced with
a `Roll` `Hosting/InstanceAction`, not here.

**A ladder that linked nothing is refused as `unmeasured`, never as "does not link".** The ladder job
stages its images in one step and links in the next, and `arm` reads which of the two failed: only a red
link step says a published module does not link. A registry failure while staging is retried
(`.github/scripts/pull-image.sh`); if it persists the set stays unarmed, and the remedy is re-running
that job or a newer green set, not a compatibility fix (MeshWeaver#9944).

### A stalled gate files ONE `fleet-unarmed` issue per major

Waiting and refusing are both correct and both silent: a standing red ladder, or a platform-side
outage, used to freeze fleet updates while every main-cd run stayed green with `nothing to arm`
(MeshWeaver#6042). `arming_frozen` turns exactly one such case red: the LINE'S FIRST INSTANCE
(control, unless the line declares its own — policy `line-first-instance`,
[Major Lines Run Separately](../MajorLinesRunSeparately) §4c) behind past its bound with nothing
armed (policy `control-first-never-silent`), and never on a line whose first instance's record
EXCLUDES its major or names another repository: that is a declared hold, said as a warning and above
this issue's table, never a frozen instance ([Platform and Module Deploy](../PlatformAndModuleDeploy), *A line held by control's
declaration is not a frozen control*). A line that DECLARES no first instance (policy
`line-no-first-instance`, [Major Lines Run Separately](../MajorLinesRunSeparately) §4d) is never
frozen: no instance was handed a build, so its sets arm on the platform evidence alone, and its issue
names that declaration above the table. The other stalls now have their own signal.

- **What is read.** `arm-promoted-set.py select --unarmed-out` writes every promoted set still NEWER
  than the armed one after this run's selection. Each set carries its own verdict: `waiting`,
  `refused`, or `not examined` (older than the ten sets `select` judges). It also carries its run
  link and its promotion time, which is the record artifact's `created_at`. A listing page is 40
  RUNS, not 40 promotions, and the hourly reconcile ticks promote nothing. So for this reading the
  listing pages back until it reaches the armed cursor, up to 200 runs. If it never gets there, the
  reading says so (`window_complete: false`), and the alert clocks the stall from the window's
  oldest run at the least. An incomplete window is never read as "armed".
- **The rule.** The fleet is STALE when the OLDEST of those sets was promoted more than
  `FLEET_UNARMED_ALERT_HOURS` ago. The value is set literally in the `arm` job's last step and
  defaults to **6**. The clock runs from the oldest unarmed set, never the newest: a new set every
  ~20 minutes would reset a newest-set clock, and the stall would never fire. A missing or
  non-positive threshold is RED, never a silent default.
- **The alert.** `fleet-unarmed-alert.py` keeps ONE GitHub issue, labelled `fleet-unarmed`, in core,
  following the `ci-main-red` ledger's ownership rule. It touches only an issue that carries the
  label, the exact title and the hidden mark, AND whose author is the Actions bot. It re-proves that
  ownership immediately before every write, not only when it plans. When stale, it
  files the issue, or rewrites the body to the current table. It comments only when the reading
  changed, never once per tick. On the first run that finds the fleet armed again, it comments
  `armed again` and closes the issue. Duplicates fold into the oldest.
- **One issue per major.** Each delivery line arms its own major (policy
  `major-lines-run-separately`), so "the fleet is unarmed" is a fact about one major. The reading
  names its `major` and `line`. Each major has its own issue, with its own title (`… the 4.x fleet
  unarmed`) and its own hidden mark (`<!-- fleet-unarmed alert major=4 -->`). Only that major's
  `arm` run creates, rewrites or closes it. When both lines shared one issue, the v4 line's cold
  start opened it and the v3 line's armed fleet closed it on every tick (MeshWeaver#8208). An open
  issue of the old shared shape is closed once as superseded, pointing at the per-major issue.
- **Cold start of a major.** When no set of the line's major was ever armed, the reading says so in
  words (`no 4.x set armed yet`, never the cursor `ci.0`) and carries `cold_start: true`. A cursor of
  0 can never be reached by the run listing, so for a cold start the window is complete once the
  listing passes the line's FIRST set of the major: a promotion record of an older major on the
  line's own branch. The stall is then clocked from that first set's promotion. It used to be
  clocked from the oldest run in the bounded listing (measured: 83.6 h off pre-split 3.1 runs, when
  the first 4.x set was 5.6 h old).
- **When it runs.** The alert is the `arm` job's last step, so it runs on every main-cd run,
  including the hourly reconcile. It also runs after a frozen `select`. It never runs after a
  failed arming write (phases C/D), because a set chosen but not written is not armed. The `arm`
  job stays green on a stale reading (a `::warning::` names it): the delivery did succeed, and the
  issue is the alarm.

Both defaults (6 h; a ledger issue rather than the control instance's triage inbox) were chosen
when the alert shipped, and the maintainer may change either. The proofs are
`fleet-unarmed-alert.py --self-test` and the `unarmed_sets` cases of `arm-promoted-set.py
--self-test`, run in main-cd's `arm` job and in the PR build.

### Instances roll only from armed tags — verified

- `SelfUpdateHostedService` rolls to the newest version-shaped tag of `memex-portal-ai`; the fleet's
  `Admin/UpdatePolicy` is Continuous on `3.0.0-ci*` (Systemorph/Memex `scripts/check-no-pins.py`).
  Those tags are written only by `arm`.
- A new instance seeds from `3.0.0-latest`, resolved to its concrete `3.0.0-ci.N` by Memex
  `scripts/resolve-line-pointer.sh`; the pointer moves only in `arm`'s phase D.
- `memex-portal-ai:main` and the identity tags move at promote — they are CI pointers, not a
  roll target of any instance.
- **The control image follows the same gate.** `memex-control` is the same build as
  `memex-portal-ai` under another repository name (`-p:MemexControlImage=true`, which adds
  `MeshWeaver.Fleet.Control` and `MeshWeaver.SelfUpdate.Aks` and closes the type set — see
  [Closed Type Set](../ClosedTypeSet)). Its own lane (`control-image` → `control-acceptance` →
  `control-promote`) stays outside the fleet's delivery verdict, and `control-promote` writes only
  the commit's own tag, `<core7>`. The version tag, `main` and the line pointers are written by
  `control-first`, one run at a time and never backwards, in the same main-cd run that built and accepted the control image: control
  deploys FIRST (policy `platform-deploy-control-first`) and waits for nothing else — not `arm`, not
  a pair tag, not a MeshWeaver.Plugins verdict. It reads no pair tag at all; the version it writes
  is this run's own `V_CONTROL`. The fleet is offered the build only after control runs it (`arm`
  reads control's `/api/version` + `/health` as the control half of the verdict), and
  `control-always-latest.yml` turns a control that never got its tag into a red within the declared
  bound. The former `control-arm` job (`arm-promoted-set.py control-follow`, which followed the
  fleet's arming and the pair tag) is retired — see
  [Platform and Module Deploy](../PlatformAndModuleDeploy). The version tag is written to the fleet
  registry first and to ACR last, so its presence on ACR means both registries carry it.

### Containment is answerable

Every armed set carries its pair — the promotion record's full `core_sha` / `plugins_sha`, and the
release event's `coreSha` / `pluginsSha` (sets promoted before its retirement also carry the
`<core7>-p<plugins7>` tag). "Does image
`3.0.0-ci.N` contain core commit C / Plugins commit P?" is `git merge-base --is-ancestor` of C
against the record's core commit (P against its Plugins commit) — Systemorph/Memex
`scripts/image-contains.py`, which also resolves the tag an instance runs.

## The target set — one definition for CI, the fleet and every test run

> *"We must know which version we want to test and update everyone to latest."* — maintainer,
> 2026-10-04, after a night in which `Plugins/AI` stayed held at 1.18.1 on the control instance
> although the platform had rolled past its floor, and `Plugins/Hosting` had been held since 09-18.

**The target set is what CI tested AND the fleet can run — and every instance converges to it.**

| half | definition | read in CI | read in the mesh |
|---|---|---|---|
| **platform** `T` | the newest set that is **sealed** (promote + verify + platform bake succeeded) **and armed** (its portal carries the version tag `<version>-ci.<n>`, which only `arm` writes) | `resolve-platform.py --armed` | `Admin/UpdatePolicy.latestAvailableTag` — the self-updater lists exactly the armed version tags |
| **modules** `M*` | for each package, the version the registry serves, when its floor is ≤ `T`; a served version above `T` is *awaiting arming*, not a target | the registry's served feed | the reconcile ledger's `served` rows (`MeshWeaver.PluginCatalog.TargetSet`) |

**Why armed, not merely sealed — measured 2026-10-04.** Set `3.0.0-ci.9898` was the newest SEALED set;
a roll of an instance to it failed at the mirror because `memex-portal-ai:3.0.0-ci.9898` did not
exist — it was not armed yet. A set the fleet cannot run is not a target.

**The candidate and the target are one pipeline, not two definitions.** Without `--armed` the
resolver returns the newest sealed set — the CANDIDATE every CI run (and `stamp-floors`, which writes
it onto each package as `minMeshVersion`) tests, so that the platform verdict can ARM it. Arming is what turns the candidate into the target. A host that cannot read an armed tag (no
self-update) falls back to the newest served floor, which is still the resolver's own answer.

**An instance has CONVERGED** when its running platform is at or above `P*` and every installed
package is at its served version. Each instance computes this about itself (`DeploymentReportService`
carries `targetPlatform` and, per module, the installed version, the served version and any hold
with its since-when) and reports it to the control instance, whose fleet view (MeshWeaver.Plugins
`Hosting/ModuleInventory` → `Fleet`) renders every instance against the target set.

**Converging is automatic** (`PackageUpdateReconciler`, `RegistryUpdateReconciler`):

- a module HELD by its platform floor re-evaluates on boot (every roll is a boot), on every
  module-published broadcast and on the safety-net timer; the moment the floor is met the hold is
  CLEARED from the record and the update is decided again;
- a module whose partition a `_GitSync` owns converges the moment that sync has LANDED exactly the
  served content (`IPartitionSourceTracking.SyncedModules`): the install record adopts it without
  writing a node and the module lane lands the matching code — still one writer per partition
  ([One Partition, One Bookkeeping](../OnePartitionOneBookkeeping)). Until then the record says why
  it is held and since when;
- the installer refuses a version above the running platform's floor even over an existing record,
  so a maintenance refresh can never land what the floor holds.

**Every test run starts from it** (`ITestRunPreflight`, maintainer 2026-10-04: *"should be always
beginning of each test run", "done by framework"*): resolve the target set, read what the mesh runs,
converge it (or FAIL fast naming the skew where the run may not change the mesh — and always for a
platform behind the target, because a test run never rolls an image), and record the versions under
test as the run's header. `MeshOperations.RunTests` — every in-mesh Tests-area run, the CI gate's,
an agent's and the PR steward's production validation alike — runs it first and logs the header
into the run's activity. The preflight runs INSIDE the run's budget, not before it: a convergence
pass that outlives `timeoutSeconds` fails the run naming the preflight rather than leaving it silent
(`RunTestsBudgetCoversThePreflightTest`). The monolith test base records the in-process mesh's versions before any
test body. No test opts in.

## Content-neutral pushes do not restart a Plugins pull-request run

A push that only merges `main` into a pull request, or regenerates `manifest.lock` files, changes
nothing the pull request authored. MeshWeaver.Plugins' `pr-supersede.yml` cancels an in-flight run
only when the pull request's AUTHORED diff (everything but generated locks, against the respective
merge-bases) changed; otherwise the run finishes and the new head ADOPTS its verdict
(`scripts/ci-change-set.py`, `adopted-from`). This generalises the resolver bot's lock-only-merge
rule to any author.

## What is still owed

Kept in Systemorph/Memex `docs/build-bottlenecks-2026-09-27.md` → "Recommendations and status", and
filed to bug triage on the control instance.
