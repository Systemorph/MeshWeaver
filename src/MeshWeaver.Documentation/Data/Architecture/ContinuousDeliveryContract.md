---
Name: The Continuous Delivery Contract
Category: Architecture
Description: >-
  What main-cd.yml guarantees about a published image set — all-or-nothing publication via
  unselectable staging tags, a promote job whose ordering makes rollback unnecessary, and an hourly
  reconciler that heals main's HEAD. Plus the standing rule: verify the IMAGE, never the green tick.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 7l9-4 9 4v10l-9 4-9-4z"/><path d="M3 7l9 4 9-4"/><path d="M12 11v10"/><path d="M8.5 15.5l3.5 1.6 3.5-1.6"/></svg>
---

A merge to `main` publishes **five** container images to `meshweaver.azurecr.io`, and every
self-updating install rolls itself forward by reading one of them. [Release &
Self-Update Strategy](/Doc/Architecture/ReleaseStrategy) describes what that set is and how installs
consume it. This page is about the *guarantee* — what `main-cd.yml` promises about the set, and the
two properties that make a partial or missing release impossible rather than merely loud.

> **Scope.** This contract is about ONE repo's set never being half-published. Coordination BETWEEN
> repos — who released what, and when a dependent repo may start building — is the
> [release event bus](../ReleaseEventBus), which is deliberately a different mechanism: repos
> announce releases as persistent facts and QUERY each other's state, rather than compiling or
> ordering each other's pipelines.

## The set, and why "partial" is the failure that hurts

| Repository | Architectures | What consumes it |
|---|---|---|
| `memex-portal-ai` | linux/amd64 + arm64 | **the self-updater** — the only repository it lists |
| `memex-migration` | linux/amd64 + arm64 | rolled to the same version as the portal, applies schema |
| `mw-plugin-test` | linux/amd64 + arm64 | the plugins repo's CI (ACR **and** a GHCR mirror) |

**🚂 `/next` is not a repository of the set — it rides inside `memex-portal-ai`** (policy
[`portal-next-in-platform-image`](../PolicyNotProse)). The Next.js
front end used to be `memex-portal-next:3.0.0-next.<run>`, published by a MeshWeaver.Plugins lane of
its own, excluded from this set by name, never promoted by `release.yml` and never moved by a roll —
so every deployment that enabled it pinned it, and the pin drifted from the portal it talks to. The
portal-ai leg now builds it from the same Plugins commit as the portal host
(`.github/scripts/build-portal-next-bundle.sh` → `clients/portal-next/scripts/bundle.sh`), publishes
it as `/app/portal-next.zip` (one file: every file in `/app` is an entry of the 1 MiB-capped
[closure record](/Doc/Architecture/ImageClosureAsMeshData)), and asserts it is in the published bytes of every
architecture before `promote`. The portal process unpacks and serves it on a `next` port with a clean
environment (Plugins `PortalNextProcess`); the chart routes `/next` there when `portalNext.enabled` is
set with no image. Same sha, same version, same `3-latest` — nothing to pin, and no path that moves the
portal's image can leave `/next` behind.

`.github/scripts/check-image-set.sh` **is** the definition of that set. It is asked by two jobs —
`gate` on the reconcile path, `verify-images` after a publish — and lives in one file precisely so
those two can never disagree. Both now pass the same, once-resolved plugins sha (see
[The set is keyed on a PAIR of commits](#the-set-is-keyed-on-a-pair-of-commits-not-on-cores-alone)). It asserts the **architectures**, not just tag existence: an image
index that lost a leg still resolves for one architecture, and a swallowed cancellation in
`Microsoft.NET.Build.Containers` is exactly how a leg goes missing while its job reports success.

The portal's two architecture publishes run in sequence inside its one build job. The .NET
container target otherwise starts both inner builds in parallel, while their shared project
references write to the same non-RID `bin/Release/net10.0` directory. In run 36357110477,
`MeshWeaver.Blazor.Portal` built twice there and `Memex.Portal.Gui` then failed with MSB3030 while
copying the Portal XML documentation file that had disappeared. `ContainerPublishInParallel=false`
serializes those inner builds.

That flag sat on the portal job's ONE call site, so the control image — the same host, published
the same multi-arch way — kept racing: in run 38964235557 its two inner publishes each ran the
module-closure lane of MeshWeaver.Plugins `src/MeshModulesPublish.targets` into a RID-specific `modules/` folder,
which makes the two `Publish` requests on one closure module distinct build configurations that
MSBuild runs concurrently, and both wrote that module's RID-agnostic
`obj/Release/net10.0/<Name>.deps.json` (`MSB4018`, `IOException … being used by another process`,
#6889). The default now lives in `MeshModulesPublish.targets` itself: every host that imports it
publishes its architectures one after the other, whichever workflow calls it. The publish retry
names an MSBuild error as an MSBuild error — only `error CS…` is reported as a compiler
diagnostic — and retries neither.

A partial set is worse than no set: the self-updater sees a new `memex-portal-ai` version and rolls
the portal onto it, while the migration image or the bake certification for that commit does not
exist. That is how a portal increment the bake gate never certified reached production.

### The set was keyed on a PAIR of commits — retired

> **Retired.** main-cd no longer mints the pair tag and `check-image-set.sh` no longer takes a
> plugins sha. A host change reaches the image through MeshWeaver.Plugins' relevance-classified
> `rebuild: true` dispatch, and `arm` arms from the build's staging tag. See
> [Platform and Module Deploy → The pair tag, retired](../PlatformAndModuleDeploy).
> The section below is kept as the record of why the tag existed.

🚨 **The portal HOSTS live in `MeshWeaver.Plugins`**, so core's HEAD does not, by itself, say what is
in a portal image. A merge in that repo which edits a file shipping *in* the image — an
`appsettings.json`, a `.csproj` — changes what the image ought to contain while core's sha stands
still. Keyed on core alone the reconciler asked "does HEAD have a complete set?", answered *yes*, and
did nothing; the fix had **no producer that would ever rebuild it**. Not hypothetical: Plugins#814
fixed fresh-install engine activation at 14:54Z and the newest image predated it (#2622).

So `promote` phase A stamps a **pair tag** alongside the sha tag:

```
memex-portal-ai:<core-short>-p<plugins-short>
```

and `check-image-set.sh` takes the plugins sha as an optional second argument. Given one, the pair
tag is part of "the set" — so a plugins-only host merge makes the set *incomplete* on core's next
reconcile tick and the reconciler heals it **on its own**, instead of waiting for an unrelated core
merge or for a human to remember `rebuild`. Given no second argument it behaves exactly as before,
so every other caller is unaffected.

🚨 **The plugins sha is resolved ONCE, by `gate`, and threaded** to `promote` and `verify-images` as
a job output. This is a correctness condition, not tidiness. A run takes ~20 minutes; if
`verify-images` re-resolved, a plugins merge landing inside that window would make it look for
`…-pB` on an image the run correctly built from `A`, and a **successful publish would go red**. Cry
wolf, and the ledger becomes noise. Resolving once means the identity is minted by the run that owns
it — the same discipline as the staging tag — and the next reconcile tick re-resolves and correctly
finds the set stale, which is the desired behaviour at the right moment.

The `rebuild` input (#2825) remains as the operator escape hatch; it is no longer the only way this
case is noticed.

## Property 1 — all-or-nothing publication

Each of the five build legs pushes its layers under a per-run **staging tag** and nothing else:

```
staging-<short-sha>-<run_id>
```

The staging tag is **unselectable by construction, not by convention.**
`VersionSelect.PlatformVersionTag` is

```csharp
private static readonly Regex PlatformVersionTag =
    new(@"^\d+\.\d+\.\d+([-+].*)?$", RegexOptions.Compiled);
```

and `PickTarget` filters every candidate tag through it, so a `staging-…` tag can never be selected
by any self-updater on any install, whatever the update policy. That regex is not decorative — it
exists because an all-digit git-sha tag once parsed as version `6943991.0.0`, sorted above every real
`3.x` release, and froze every portal on `ci.122`.

Only after **all five legs succeed** does the `promote` job apply real tags, and promotion is a
manifest-only operation (`docker buildx imagetools create`) — the layers are already in the registry,
so it costs seconds.

**Why staging-then-promote rather than build-to-archive:** the bytes have to reach the registry for a
push to happen at all, so pushing them to a staging tag costs exactly what pushing them to the real
tag costs. The only thing worth withholding is the **tag**, because the tag is the entire consumer
contract.

### Rollback by ordering, not by compensation

Tagging five repositories is not one atomic act, and a compensating delete cannot work anyway — for a
moving pointer like `latest`, untagging *destroys* it rather than reverting it. So the writes are
**ordered so that a mid-flight failure is unobservable**, and since policy
[`one-promotion-gate`](../PolicyNotProse) they are split across TWO jobs: `promote` makes the set
usable by CI (phases A and B, in the run that built it), and `arm` makes it the FLEET's (phases C and D
plus the release event, in whichever later run finds the set's MeshWeaver.Plugins verdict green —
[The One Promotion Gate](../OnePromotionGate)):

| Phase | Job | What it writes | If it fails here |
|---|---|---|---|
| **A** | `promote` | the version tag (`<version>`) on every repo **except** `memex-portal-ai` | no consumer-visible release; the residue is inert tags nothing resolves |
| **B** | `promote` | CI pointers — `main` everywhere, `latest` on `mw-plugin-test`, the GHCR mirror | still nothing an INSTALL selects; CI resolves the set from here on |
| **commit tags** | `promote`, its LAST step | `<sha>` on every repo of the set in ACR, the portal last | the reconciler reads the set as INCOMPLETE and publishes it again (below) |
| **C** | `arm` | **`memex-portal-ai:<version>`** — one manifest PUT | a single PUT either happened or did not; there is no half-armed image |
| **D** | `arm` | the line pointers `<major>-latest` / `<major.minor>-latest` / `<patch>-latest` | the set is armed but the pointers lag — the arming is INCOMPLETE and is resumed (below) |
| event | `notify-platform-update` | the signed release event, then the marker `memex-portal-ai:arm-complete-<version>` | the set is armed but unannounced — INCOMPLETE, resumed |

🚨 **The commit tags are written last because they are what "complete" means**
([MeshWeaver#10186](https://github.com/Systemorph/MeshWeaver/issues/10186)). The reconciler asks one
question — does `<sha>` resolve on every repository of the set? — so everything a promotion owes (the
versions, the pointers, the GHCR mirror, the promotion record `arm` reads) has to be behind that
answer. Phase A used to write them first. A promotion that died in phase B then read as a complete
set: the reconciler took the bake-only path, nothing promoted the commit again, and because no record
had been uploaded `arm` never offered it to an instance. A rebuild that dies half-way leaves the
commit's earlier complete set in place on every ACR repository. `test-cd-steps.py` runs the job's
tag-writing steps in order against a stub registry, fails one write at a time, and asks the real probe
what it reads. **Never add a write to `promote` after that step.**

Phase C is the **arming write** and nothing else is, because `SelfUpdateHostedService` lists tags for
`memex-portal-ai` **only**, picks the newest `^\d+\.\d+\.\d+` one, and patches the portal Deployment
to it. Everything the roll will need — the matching `memex-migration:<version>`, the bake image that
certified these node types — is already tagged by phase A, possibly runs earlier. **Do not move phase
C before phase A's tags exist, and do not let anything an install selects be written before it.**
What follows phase C (D and the event) is NOT selectable by any install, so it may fail without a
half-armed release — but it must not be FORGOTTEN: the cursor (the newest `<version>` tag) has already
moved, so `arm` reads the `arm-complete-<version>` marker, and while the newest armed set lacks it and
nothing newer is green, re-arms exactly that set (C is an idempotent re-tag, D and the event run
again). `arm` is serialised across runs (job concurrency `main-cd-arm`), and the event re-checks at
the send that no newer set was armed meanwhile, so an older set is never announced after a newer one.

🚨 **The roll patches the portal and NOTHING else** — since #2797 there is no second PATCH, and a
guard in MeshWeaver.Plugins fails the build if one comes back. The matching `memex-migration` image
that phase A tagged is therefore *available* to the roll but never *run* by it: only `helm upgrade`
mints the migration Job. That is why a release which bumps the schema is un-takeable by self-update
at all — [The Self-Update Schema Wall](/Doc/Architecture/SelfUpdateSchemaWall).

One deliberate coupling: the GHCR mirror sits in **phase B**, so a GHCR outage *blocks* the release
rather than silently leaving the plugins repo's `latest` stale. `check-image-set.sh` only observes
ACR, so a GHCR miss placed after the arming write would never be reconciled and nothing would notice.

## Property 2 — self-healing, and what it heals *to*

A failed CD run used to be terminal. Nothing re-attempted it, so the commit simply never got an image
and the hole closed only incidentally, when some later PR merged — which publishes the *later*
commit, so the failed commit's set is never completed, only superseded. The state did not heal, it
was papered over.

An hourly `schedule` (plus `workflow_dispatch`) now enters the same job graph through `gate`. It is
a **reconciler, not a retry**: it asks *"does main's current HEAD have a complete image set in
ACR?"* — observed state, answered by the same script `verify-images` uses — and drives a publish only
when the answer is no. It wraps no failing operation and suppresses no failure signal.

Four properties worth knowing before you rely on it:

**It heals HEAD, never the failed commit — and that is soundness, not laziness.** The version tag
comes from the *building* run's number, so re-publishing older code would mint a **higher**
`-ci.<n>` for it. Every install would then roll "forward" onto older code, breaking the monotonic
build-number invariant `VersionSelect` depends on to mean "pick the newest". HEAD is also the
declared desired state, and reconcilers converge on desired state rather than on history.

**It does not cry wolf.** It asks the registry *first* — a complete set means nothing is wrong
whatever the check says — and when the set is incomplete it reads the required check's **status as
well as its conclusion**. Those are not interchangeable: `conclusion` is `null` both while
Build-and-Test is running and when it never ran at all, so a conclusion-only reading would post "main
cannot be published" for a perfectly healthy commit on any tick landing shortly after a merge.
Running, or merged minutes ago with no check yet, means **wait silently**.

**🚨 A `pending` run is ambiguous, and NO snapshot predicate can resolve it — measured both ways
(2026-09-17). OPEN DECISION.** The reconciler's first question is *"is an older run of this workflow
already publishing this commit?"* (#3376, so one commit yields ONE image set), and both that probe
and the stuck-delivery verdict below answer it with `.status != "completed"`. GitHub reports a run
held behind a concurrency group as **`pending`**, and that status has been observed resolving **both
ways**:

| date | the pending run | deferring to it was |
|---|---|---|
| 2026-09-10 | `workflow_run 34506317727`, pending behind the preceding delivery — **subsequently built** | **right**; not deferring duplicated `c3b6fdf`'s whole image set |
| 2026-09-17 | `35252764043` and `35246058388`, pending in the same lane — **evicted, zero jobs each** | **wrong**; delivery stopped |

🚨 **And the two are indistinguishable at decision time.** This lane is `cancel-in-progress: false`,
so GitHub holds one in-progress run **plus one pending** and evicts the pending one *when the next
merge arrives* — a run that did not exist when the decision was made. At 17:26:42Z run `35252764043`
was five seconds old and the newest in its lane; it looked exactly like 09-10's. What tipped it was
the future.

What the 09-17 side cost: **77 of 150** runs of this workflow `cancelled`, every sampled one with
`total_count: 0` jobs; reconcile **#8842** deferred to pending **#8841** and **#8847** to pending
**#8846**, both evicted; **nothing published after run #8839 (15:53Z)** — including `6e21e91b`, the
commit carrying the #4602 gate fix. Every run reported `success` or `cancelled`; none reported a
failure, because the *same* predicate suppresses the stuck-delivery alarm below *"only while a run is
observably live"*.

**So the defect is NOT the predicate's snapshot — it is that a deferral is never revisited.** The
design says *"if that run fails, the next reconcile tick heals HEAD"*, and that recovery did not fire
because each hourly tick found a **new** pending run on a **new** HEAD and deferred again. Two
consecutive ticks deferred; a quiet hour would have healed it, which is why this is a stall rather
than a permanent stop — but "eventually, if merges pause" is not a delivery guarantee, and the alarm
is silent throughout.

🚨 **Do not "fix" this by narrowing the predicate to `in_progress`/`queued`.** That was tried on
2026-09-17 and `.github/scripts/test-cd-steps.py` rejected it in two cases written for the 09-10
incident — correctly: it trades a visible stall for a silent duplicate delivery, and the duplicate is
the one that mints two digests for one commit.

### Revisiting a deferral needs a CARRIER, and there is none today

The obvious repair is *"the next tick resolves what this tick could not: the run we deferred to
either executed jobs or it did not"*. The **evidence** for that is real and unambiguous —
`/runs/<id>/jobs --jq .total_count` is `0` for a run that never executed a step. What is missing is
the **carrier**, and both halves were checked on 2026-09-17:

- **Nothing persists the deferral.** The `#3376` defer path calls `decision false …` and `exit 0`;
  `decision` writes `publish=` to `$GITHUB_OUTPUT` and a line to the job summary. The verdict step's
  `deferred_to` / `deferred_status` are read by exactly one consumer — the summary step of **the same
  run** (`main-cd.yml`, the `DEFERRED_TO`/`DEFERRED_STATUS` env of the summary). Nothing survives the
  run.
- **And the target MOVES between ticks**, so the next tick cannot rediscover it: reconcile **#8842**
  targeted `cf64edd`, reconcile **#8847** targeted `92c13083`. Both probes filter `head_sha=$SHA`, so
  last tick's deferred-to run is on a different commit and is invisible to this tick — recorded or
  not.
- **Where the target *does* hold still, the evidence is redundant**: at the next tick the deferred-to
  run is `completed`, so `.status != "completed"` already stops deferring and the tick publishes.
  That is the "a quiet hour heals it" path, and it already works.

That reads like a call for a **durable, run-id-keyed** record of the deferral, revisited on a later
tick whatever its target — and the contract's healing ledger is deliberately *"the `ci-failure`
issue … no new state store"*, so the carrier looked like a decision rather than a detail.

**It is neither: no carrier is needed, because the question does not have to be asked at the next
tick.** See the section below — the run that HOLDS the lane can answer it, and it answers it at the
one moment the answer is free.

### The answer is DISCHARGED at release time, not carried to the next tick (#4652)

Two shapes were weighed against the measured lane. The measurement, over the 21.7 h to
2026-09-17T19:29Z, is the whole argument:

| | measured |
|---|---|
| push-lane arrivals | **77** (median gap 8.3 min) |
| of those, **discarded** by the one-pending-slot rule | **61** |
| runs that actually executed | **14** — 12 success, 2 failure |
| wall clock of an executing run | **35–107 min**, median ~67 |
| lane busy | **16.1 h of 21.7 h — 74 % saturated** |

**Shape A — "stop discarding queued work" — is wrong, and the numbers say so without appeal to
taste.** The lane is one group with `cancel-in-progress: false`, so *not* discarding means every
arrival executes in turn: 77 × ~67 min ≈ **86 h of lane time inside a 21.7 h window**. The lane
would fall behind without bound and every publication would ship a commit hours stale — the
opposite of continuous delivery. Runner minutes are the lesser objection; latency growing without
bound is the fatal one. (Two runs publishing one framework identity concurrently is separately
forbidden — see #3461.) **The supersede rule is correct and stays.** Discarding queued work is the
only reason the lane keeps up at all.

**Shape B — "hand off on completion" — is right, with one correction.** The run holding the lane is
the only party that can see both *what it built* and *what HEAD is now*, and it sees it at the exact
moment the lane frees. So `delivery-verdict` ends with a `handoff` step: if main's HEAD is green,
this run is not its publication, and **no run of this workflow is queued or running on HEAD**, it
dispatches one. The correction shape B needed: a dispatch used to land in the **push** lane, where
GitHub can discard it — reproducing the defect one level along. `workflow_dispatch` now shares the
**reconcile** lane, which the file had already wanted for an unrelated reason (the seal step's
claim-then-rank workaround exists because the two lanes could overlap; they no longer can).

Why it does not become a retry loop, and why it costs almost nothing:

- **Bounded at one hop, by construction.** A run that was itself dispatched does not dispatch again,
  so one terminating lane holder produces at most one extra run. Without that, a deterministic
  promote failure would hand itself on forever. The dispatched run also consumes the ordinary
  per-commit heal budget.
- **A queued successor counts as covered** — not because queuing is a promise, but because whichever
  run finally executes runs this same step when *it* terminates. That is what closes the loop the
  discard used to open, and it is why the saturated case dispatches nothing at all.
- **It is gated on a GREEN head**, so it never invents a run the gate would decline. A green HEAD
  normally already has its own `workflow_run` run; the step therefore fires in precisely the two
  holes — HEAD's run was **discarded**, or it **executed and failed**.
- **An unanswered probe dispatches nothing** and says so as a warning naming the unanswered
  question. This step *creates* work, so guessing would cost a duplicate image set (#3376); not
  dispatching degrades to the hourly reconcile, which is where delivery stood before it existed. A
  dispatch that is *refused*, by contrast, is RED — that is the state where HEAD is green and nobody
  at all is publishing it.

🚨 **The root, stated plainly: the ambiguity exists only because a pending run can be evicted, and it
is irreducible AT PROBE TIME** — `pending` genuinely means "will build" whenever the run survives
(2026-09-10), and a pending run has no job count to tell the two apart. It is *not* irreducible at
RELEASE time, which is why the fix lives there and why narrowing either probe was the wrong move.

🚨 **And do not read the eviction as the cause of every stall.** On the night this was diagnosed the
2-hour gap was **two consecutive executed runs failing** — 35257430439 on a real test failure in the
module-pack leg, 35261268480 on an `azure/login` OIDC token-fetch timeout — each with a queued
successor that started immediately. The deferral defect was live and measured on all three ticks,
but what cost the two hours was that a single failed leg costs a whole ~67-minute publication.
Measure which of the two you have before fixing either: `gh api …/actions/runs/<id>/jobs
--jq .total_count` is `0` for a discarded run and non-zero for one that failed.

> 🚨 **The registry was never the problem, and this is how to tell.** The same night produced
> `az exit 3` / *"the registry did not answer"* reports, which read like a credential outage. Run
> **#8839** — 1h40m before the stall was diagnosed — ran `Build + push` (×3), `Mirror portal-ai to
> the fleet registry`, `Promote: tag the full set` and **`Verify every image shipped`**, all
> `success`. That is the whole credential path exercised end to end. When delivery stops, ask first
> **whether any job ran at all**: `gh api …/actions/runs/<id>/jobs --jq .total_count`. A run that
> executed zero jobs cannot have hit the registry, and reading its cancellation as an outage sends
> the next hour to Azure instead of to the workflow.

**It terminates.** Each tick is one attempt and does not re-trigger itself. Persistent failure is
bounded at **3 attempts per commit**, with the `ci-failure` issue as the ledger — no new state store.
The slot is consumed when an attempt *starts*, so a run that dies without reporting cannot buy
infinite retries; a new HEAD resets the budget naturally (the marker carries the SHA); on exhaustion
it stops, says so **once** (`🛑 Automatic healing STOPPED …`) and labels the issue `cd-unhealed`. A
successful heal comments `✅ Healed <sha>` on the same issue **and CLOSES it**, so the ledger cannot
only grow — see below.

### 🚨 The ledger must CLOSE itself, or an alert stops being an alert (#3176)

The heal comment used to end *"Close this issue if nothing else is outstanding"* and then close
nothing. `gate` and `alert-on-failure` both append to whichever `ci-failure` issue is **open**, so
the first one ever filed absorbed every attempt and every heal from then on. #3176 reached **324
comments across four days and a dozen unrelated causes**, and its title — one commit's incomplete
image set — had been false since its first day. The maintainer's own root-cause comment had to open
by *restating the issue's premise*, because the premise had expired.

That destroys both of the things an alert is for:

| property | what it should mean | what an immortal ledger made it mean |
|---|---|---|
| **existence** | delivery is broken right now | nothing — the issue is always open |
| **age** | how long the outage has lasted | how long ago the *first ever* outage was |

So `verify-images` now closes it on the successful heal. **Nothing is lost:** the issue and every
comment stay exactly where they were, searchable; the next failure files a **fresh** issue (both
`gate` and `alert-on-failure` create one when none is open), so an alert's title names its own cause
and its age is its own outage's age. Closing also hands the reconciler a **fresh heal budget** — the
same effect the `🛑 Automatic healing STOPPED` comment asks a human for.

🚨 **The comment is fatal, the close is a warning**, and the asymmetry is reasoned rather than
convenient (AGENTS.md's test is *what does a failure here hide?*). A lost heal **comment** hides the
delivery record. A failed **close** hides nothing: the issue simply stays open — which is the
behaviour that shipped for months — and the very next successful heal finds the same open issue and
closes it, so a transient 403 is self-correcting. Making the close fatal would instead red
`verify-images`, which both `delivery-verdict` and `alert-on-failure` read as a broken delivery: an
alert about the alerting, on a run that delivered.

The step carries `id: heal` and takes every value through `env:`, because
`.github/scripts/test-cd-steps.py` **extracts it from the workflow and executes it** against a
stubbed `gh`. Its cases assert on the recorded `gh` invocations rather than on stdout — a step that
prints the word *closing* and calls no `gh issue close` is the defect, not the fix, and the two are
identical in a log. The harness refuses to run at all if the step stops calling `gh issue close`.

**It cannot publish an untested tree.** The `workflow_run` path still requires
`event == 'push' && head_branch == 'main'` — that gate is what stops a **fork's** `pull_request` run
(whose `head_branch` can also be `"main"`) from publishing untrusted code with this repo's secrets,
so it must never be relaxed. The reconcile paths do not read the event payload at all: they resolve
the target as the tip of *this* repo's `main` through the API and re-check `Consolidate test results`
on it. A fork's code can never be the tip of `Systemorph/MeshWeaver`'s `main`, so the safety property
is preserved by a stronger check rather than by a proxy.

### 🚨 One open issue per CAUSE, not one per run (2026-12-20)

The close above has a cost the two-rule design did not price: a cause that an image heal does **not**
end is closed under it anyway, and the next red files it again. Measured 2026-12-16 … 12-20: **40**
`CD failed on main: run <id>` issues, almost all the `arm` job's `FLEET DELIVERY FROZEN ON CONTROL`
— every image published and healed, so each issue was closed by the heal about 20 minutes after it
opened, the next run filed the next one, and each was then closed by hand as a duplicate of the open
`control-lag` issue that already tracked the freeze.

`alert-on-failure` now runs `.github/scripts/cd-failure-filer.py`. A **cause** is one failed direct
need plus the normalized signature of its `::error` annotations (shas, numbers, versions, timestamps
and URLs masked; the generic *Process completed with exit code N* dropped beside a specific error):

| the red | where it goes |
|---|---|
| `arm` with `FLEET DELIVERY FROZEN ON …` | a comment on the open `control-lag` issue (frozen on control) or this major's open `fleet-unarmed` issue — never a `ci-failure` issue, which a heal would close under it |
| a cause an open `ci-failure` issue carries the mark of | a comment on that issue |
| a cause no open issue tracks — a different job, or the same job with a different signature | a **new** issue, carrying its mark |

Only issues the Actions bot opened are targets (a label or a hidden mark is a public field; the author
is not). A freeze with neither alert issue open is filed like any other cause, never dropped. And since
several `ci-failure` issues can now be open at once, the heal closes **every** open one, not `--limit 1`.
The filer's `--self-test` proves each row; `--self-test --legacy` runs the same cases against the old
rule and fails 8 of 17.

### 🚨 The third state the reconciler cannot see — a SUPPRESSED trigger

The paragraph above distinguishes two readings of an absent conclusion: *running* and *never ran*.
There is a third, and it is indistinguishable from the second by any amount of polling —
**the push that would have started CI was suppressed, so the check will never exist.**

GitHub performs an auto-merge as the identity that ARMED it, and **a push created with
`GITHUB_TOKEN` deliberately does not trigger workflow runs** — the recursion guard that stops
automation from re-triggering itself. So a lane that arms auto-merge with `secrets.GITHUB_TOKEN`
produces merges that land normally and start *nothing*: no `MeshWeaver Build and Test`, no
`Chart Gate`, no `Hosting Operator`. Measured on 2026-09-01 (#2916):

| main commit | merged by | `push`-event runs |
|---|---|---|
| `8cc1cc6e` | rbuergi (human) | Build and Test, Chart Gate, Hosting Operator |
| `19628536` · `b3e6ae65` · `04d25efa` · `dc6c5a45` | `github-actions[bot]` | **none** |

`gh api repos/Systemorph/MeshWeaver/commits/dc6c5a45d/check-runs` answered `0`. The reconciler read
`absent/none`, correctly declined to publish an untested tree, and waited — for six hours, across
four commits, while every install stayed on the previous image and every dashboard stayed green.

**This is the skip-trapdoor rule one level down.** `AGENTS.md` warns that GitHub paints a skipped
job the same colour as a passed one; here a *suppressed trigger* renders exactly like a slow one.
The absence is the symptom, and absence is the one thing polling cannot age out of, because
"not yet" and "never" produce byte-identical readings.

**The cure is at the credential, not at the gate.** Do not teach the reconciler to accept weaker
evidence — the green-tree marker (`refs/ci-green/<tree>/<epoch>`) would let CD publish, but
`Chart Gate` and `Hosting Operator` would stay silently dead, so that trades one invisible hole for
two. The merge must simply be performed by an identity whose pushes trigger workflows: a minted
GitHub App installation token (`actions/create-github-app-token`, requesting
`permission-contents: write` **and** `permission-pull-requests: write` — arming is the
`enablePullRequestAutoMerge` mutation, the merge itself writes to the branch). `auto-arm.yml` does
this, fails RED naming the grant when the App lacks it, and never falls back;
`ArmedMergeMustTriggerMainsPushLanesGuard` fails the build if anyone reintroduces `GITHUB_TOKEN`
there.

That guard reads configuration, which is normally the weak shape — deliberately, and the file says
so. The outcome ("did the merge start main's push lanes?") is unobservable from a pull-request run
by construction: it can only be seen on main, after the merge, and what you would inspect is
precisely what is missing. The credential is the only place a pre-merge check can stand, and it is
causal rather than correlated — with `GITHUB_TOKEN` the trigger is suppressed 100% of the time.

### 🚨 "INCOMPLETE" is a snapshot; "STUCK" is a claim about the future — the third verdict

`delivery-verdict` is the job that makes a green-but-shipped-nothing reconcile loud. It reaches its
verdict from four `gate` outputs — `reason`, `publish`, `complete`, `green` — and until #3513 it
concluded **"delivery is stuck"** from `reason=reconcile publish=false complete=false green=true`.

Those four facts describe main at **one instant**. "Stuck" is a claim about what happens **next**,
and the two come apart in exactly one situation, which happens every day: the image set is
incomplete *because a publication is halfway through creating it*.

**Measured 2026-09-07, twice inside forty minutes.** The hourly `schedule` reconcile fires at
`:23`; a `workflow_run` publish takes ~20 min to reach `promote` and ~80 min to seal. When one
straddles the top of the hour, the reconcile reads the intermediate state as a terminal one:

| run | event | head | outcome |
|---|---|---|---|
| 7962 | `workflow_run` | `6577052` | publishing; **sealed 01:38:49Z** |
| **7963** | `schedule` | `6577052` | **FAILED 01:07:47Z** — "delivery is stuck" |
| 7964 | `workflow_run` | `93dd889` | publishing; **sealed 02:32:25Z** |
| **7965** | `schedule` | `93dd889` | **FAILED 01:43:01Z** — same message |
| 7966 | `schedule` | `93dd889` | success — arrived *after* 7964 finished |

Nothing was wrong either time. 7940 on `62039c9` at 21:24Z is the same shape the evening before.

🚨 **The gate had already worked it out and the verdict could not hear it.** `gate`'s own #3376
probe found the twin and logged the right answer —

```text
⏳ An older run of this workflow is still publishing `6577052`:
   …/actions/runs/34069402974 — deferring, so one commit yields ONE image set
```

— but `decision false "…"` writes only a **boolean**. The *reason* the gate declined reached the
step summary and the log and nothing the verdict could read, so the verdict re-derived a diagnosis
from `publish=false` and got a different one. That is the general defect, not a CD quirk: **a
consumer that reconstructs a producer's conclusion from a coarse output will eventually reconstruct
a different one.**

**Why "skip the check while a run is in flight" is the wrong fix.** GitHub paints a skipped job the
same colour as a passed one, so a skip converts a false red into an invisible hole — and the window
in which publishes happen *is* the window this alarm exists to watch. Silencing it there deletes
most of its coverage. The job must **conclude**, not decline to conclude.

**The shape that ships.** `delivery-verdict` asks the question its claim depends on, itself, at
verdict time, and answers with a third verdict:

```bash
gh api "repos/$REPO/actions/runs?head_sha=$SHA&per_page=50" \
  --jq "[.workflow_runs[] | select(.name == \"$WORKFLOW_NAME\" and .id != $RUN_ID
                                   and (.status == \"in_progress\" or .status == \"queued\"))]
        | sort_by(.id) | .[0] // empty
        | \"\(.id) \(.status) \(.run_started_at) \(.html_url)\""
```

| finding | verdict |
|---|---|
| a run of this workflow is `queued`/`in_progress` on this exact commit | **incomplete because a publication is in flight** — green, naming the run, its status and its start |
| no such run | **incomplete and nobody is fixing it** — the original red, now carrying the negative finding that makes it a measurement |
| the probe could not be answered | **red, fail-closed** — an unanswered probe is never reassurance |

Four properties are load-bearing, and each closes a way this could have become a band-aid:

- **It re-reads; it does not relay.** Piping the gate's `⏳` decision through as an output would have
  been shorter and would have repeated the defect one level along — the gate's reading is *also* a
  snapshot, taken before any leg ran. The probe is the freshest reading available at the moment the
  claim is made, and the claim is exactly as narrow as the reading.
- **It is self-limiting without a timer.** No sleep, no retry, no widened window. Suppression lasts
  precisely as long as a run is *observably live*, and a run cannot be live indefinitely: every job
  in this repo carries a literal `timeout-minutes` ≤ 45, so GitHub itself terminates a hung
  publication, after which the next hourly tick finds nothing in flight and reds. **The bound is
  GitHub's, enforced by GitHub** — never a number written here to make a red go away.
- **`.id != $RUN_ID` excludes this run and nothing else.** Dropping it is the catastrophic edit:
  every reconcile would find *itself* "in flight" and the alarm would be silenced forever, with a
  green tick — strictly worse than the false red. `gate`'s #3376 probe looks only at **older** runs
  because it must break a tie between two runs that would otherwise both defer; this step decides
  nothing and acts on nothing, so **any** live run on the commit — older or newer, push lane or
  reconcile lane — is a fact that falsifies "nobody is publishing it".
- **The probe sits inside one branch.** Every other verdict (red main, empty gate output, cancelled
  tip, the legitimate PR-triggered no-op) is exactly as loud as before, live run or not. "A run is
  in flight" must never become a universal excuse.

🚨 **The coverage is provably unchanged for the case the job exists to catch**, and "provably" is
literal: `.github/scripts/test-cd-steps.py` EXTRACTS this step from `main-cd.yml` by its `id: verdict`
and executes it against fixtures, driving the step's **real `--jq` filter** over a real
`workflow_runs` payload — a hand-supplied answer would prove nothing about the filter, which is the
whole discriminator. Both arms are cases: *a green, incomplete main with nothing in flight is still
RED*, and *run 7963's exact conditions no longer red*. So are the self-exclusion case, the
other-workflow case, the completed-run case, the fail-closed case, and one case per untouched
branch. Sabotaging the fix three ways (drop `.id != $RUN_ID`; make the branch exit 0 without
probing; treat an unanswerable probe as "in flight") reds 7, 16 and 3 cases respectively.

**Two corrections to the report, both measured, because the denominator matters.** #3513 lists run
7940 (`62039c9`, 21:24Z) as a third instance. It is not: its gate read `publish=true`, it *did*
publish, its migration-image leg failed, and its red came from the "a publishing run must have RUN
every leg" step. Same for 7946 — a genuine red about a genuinely failed build. The false-red
population is **7963 and 7965**, and the probe cannot reach either of those reds, because the stuck
branch requires `publish != true`.

🚨 **And one sibling of this shape is still OPEN, in the same branch.** The reconcile's
`⏭️ differs from the newest published set only in image-irrelevant paths` decision also produces
`reason=reconcile publish=false complete=false green=true`, so it too reads as "stuck" — and unlike
the in-flight case there is nothing live to find, so it stays red on every tick until a relevant
commit lands. It is now **reachable**: the `--detail` fix made the relevance probe resolve a newest
published set (`Newest published set: 8ef74ed` in run 7963's gate log, where it used to read
`<none>` and fail open). It was deliberately NOT folded into this change: whether a tip whose only
delta is `clients/react-native` or `clients/voice-gateway` counts as *deliverable* is a policy call,
not a reading of evidence, and the verdict cannot see `relevant` at all — `gate` exposes it as a
step output, never a job output. Fixing it means adding that output and deciding the policy, in a
change that says so.

**The recurring shape to carry away.** An instrument that reads a snapshot and reports it as a fact
is wrong in one direction only — it converts *transient* into *terminal*. The other three instances
found the same night were a run's `created_at` read as its start time (it is QUEUE time; the 45-min
cut is per **job**, from that job's own start), a merge time read from a commit's committer date,
and a status read twenty minutes stale and asserted as current. The cure is never a wait: it is to
**re-read at the moment of the claim, and to state the claim only as far as the reading reaches.**

### A gate that was ended half-way established nothing

The gate names its commit first and looks for the images later. When it is ended in between, `reason`,
`sha` and `green` exist and the answer about the images does not. The verdict is then red, unless a
fresh run was already dispatched to deliver instead, and says only that: *the delivery gate ended 'cancelled' … does NOT establish whether its image set
exists*. Until 2026-12-26 a reconcile read the missing answer as "INCOMPLETE" and reported stuck delivery
for a commit whose complete set another run had just published (#10285), and a push ended green.

The usual reason for such an end is a read that never returns: the Azure CLI waits 300 s for a
connection and retries by itself. Every registry listing of `main-cd.yml` therefore goes through
`.github/scripts/az_read.py`, which ends an attempt after 180 s and asks again once (a
healthy full listing of the tags takes 48 to 112 s; one of every manifest takes up to 188 s and is not
used, #10307). No answer stays no answer; the caller decides what it means.

## The standing trap — verify the IMAGE, never the tick

CD's `workflow_run` trigger reacts to a **real push**, and — more exactly — to one that
**completes**. The consequences below all trip people up, and all are silent:

1. **No Build-and-Test run on the merge commit at all** (a CI incident, a stalled queue). CD reacts
   to that workflow completing; with nothing to react to it sits `SKIPPED`.
2. **`workflow_dispatch` of Build-and-Test can never ship on its own.** `gh workflow run "MeshWeaver
   Build and Test" --ref main` runs, and genuinely tests the merge commit — so main shows a **green
   Build-and-Test**. But its `event` is `workflow_dispatch`, not `push`, so the `workflow_run` gate
   still skips. It is the most convincing possible "it shipped" signal, with no image behind it.

3. **Build-and-Test settled RED on main.** CD's push path then decides "⛔ nothing will be built" —
   and until 2026-08-22 that run ended **SUCCESS**, with the refusal visible only in its step
   summary. One flaky shard (`ProbeHubCostTest`, a probe hub racing its own dispose — fixed the
   same day) kept CD reporting green no-ops for hours while both production instances waited on
   the release it was not building. Since then `delivery-verdict` FAILS on that state and
   `alert-on-failure` pages it: **a red main is an incident for a continuously-delivered product,
   never a quiet skip.** The operator move is unchanged by the alarm: read the failing test; a
   flake → `gh run rerun <id> --failed` (a green rerun fires a fresh `workflow_run`, which
   publishes by itself); a real failure → fixing main IS the release path.

4. 🚨 **A merge burst cancels its own runs, and publishes nothing.** `dotnet-test.yml` groups by
   `build-test-${{ … || github.ref }}`, so every push to main shares the group `refs/heads/main` and
   each merge **cancels the in-flight run of the one before it** (#2316 — worth ~28% of runner
   demand, keep it). CD still **fires** on those runs — this workflow subscribes with
   `types: [completed]` and a cancelled run counts as completed — but the delivery gate keys on the
   required check **`Consolidate test results` reaching `success` for that SHA**, which a cancelled
   run never produces (and gating on the required check rather than the run's umbrella conclusion is
   deliberate — see the DELIVERY GATE comment). So CD wakes, decides "nothing will be built", and
   through a burst nothing publishes. Observed 2026-08-26: #2316 merged 12:55:25Z, the next
   **five** main runs cancelled back-to-back, 45 minutes with no completed run.

   Publishing only the burst's **tip** is the right outcome — intermediate commits never needed
   their own image set, and it is the same batching `CD_BATCH_WINDOW_MINUTES` wants. The hazard is
   that the burst must **end**: while merges keep arriving the tip run is cancelled every time, the
   push path stops publishing altogether, and the hourly reconciler quietly becomes the only
   publisher — which reads exactly like "CD is frozen".

   **Ordinary merges should still be batched** — the tip's image contains them all. The wait is owed
   only to a merge that must ship **on its own** (a CD fix, a hotfix under verification): merge it,
   wait for **that merge commit's** Build-and-Test to complete, and confirm the completed run's
   **head SHA is your merge commit** — "a run completed" and "the run for my commit completed"
   diverge during precisely the burst this is about.

   🚨 **And a merge cancels whatever is in flight, including a run another session is waiting on.**
   With several sessions merging into one repo, "wait for the run" only works if everyone waits —
   two sessions each merging politely still cancel each other. Check for an in-flight run someone is
   gating a deploy on before you merge, and hold if there is one.

   🚨 **A hold does not propagate to subagents.** An agent told to "root-cause and open a PR" will
   merge on green, because that is this repo's documented default. On 2026-08-26 one hold was broken
   three times — once by the operator and twice by subagents — each time by a correct fix landing at
   the wrong moment. Push the hold to every running agent explicitly and disarm any armed
   auto-merge: **a constraint is only as complete as the set of hands it reaches.** 🚨 Do not diagnose this from the tag alone: "no new tag" here has at
   least three causes — the batch window, a repoint/version-step failure on a run that *did*
   complete, and this. They stack, and naming only one leaves the other live.

Two diagnosis cheats, both learned the hard way on 2026-08-22:

- **A CD run with ZERO jobs** ("This run likely failed because of a workflow file issue") means the
  workflow FILE is invalid — every run since the breaking merge produced nothing. The classic cause
  is a `needs:` naming a deleted job. Parse before pushing:
  `python3 -c "import yaml; d=yaml.safe_load(open('.github/workflows/main-cd.yml')); jobs=set(d['jobs']); print([(n,dep) for n,j in d['jobs'].items() for dep in ([j.get('needs')] if isinstance(j.get('needs'),str) else j.get('needs') or []) if dep not in jobs])"`
- **A green CD run whose jobs are all `skipped`** shipped nothing by decision — read the `Decide`
  step's last line for which branch fired, and believe that line over the tick.

**Neither of the first two is terminal now**, because the reconciler reads the *check on the
commit* rather than the event that produced it — so a dispatched Build-and-Test does eventually
lead to an image, within one reconcile tick. To kick CD by hand, use its own door:

```bash
gh workflow run main-cd.yml --ref main     # heals HEAD; cannot publish an untested tree
```

But the rule underneath is unchanged and applies to every "did it deploy?" question:

```bash
# 1. Does the image exist, for the commit you care about?
.github/scripts/check-image-set.sh <short-sha>      # the exact assertion CD itself makes

# 2. What is actually in the registry, newest first?
az acr repository show-tags -n meshweaver --repository memex-portal-ai --orderby time_desc --top 5 -o tsv

# 3. What is the cluster actually running? (the Fleet Console /Hosting/Console answers this per
#    instance; the cluster read is break-glass — /Doc/Architecture/OperatingFromThePortal)
az aks command invoke -g <aks-resource-group> -n <aks-cluster> --command \
  "kubectl get deploy -A -o custom-columns=NS:.metadata.namespace,IMAGE:.spec.template.spec.containers[0].image --no-headers | grep memex-portal-ai"
```

Installs then pick the image up **on the publication event, not on a timer** (#1773): each install
checks once at startup — catching anything published while it was down — and then once per build
completion it observes, across the whole `Admin/_Build` collection rather than one configured repo.
`SelfUpdateOptions.RetryInterval` (6 h) is only the backstop after a failed check, never the normal
path, and a `kubectl rollout restart` still forces an immediate check via the startup pass.

Together with the reconciler's hourly cadence, that bounds merge → running image at roughly
1 h of reconcile wait plus the ~20 min build — the reconcile tick, **not** the batch window, is
what sets that tail.

🚨 The same change makes **publication frequency equal to portal-restart frequency**: nothing paces
the rolls, so each published set restarts every install that selects it. That is the reason the tick
is hourly and not faster, and it is tracked as #1778 rather than papered over with a slower CD.

### A promoted tag is not a deployable tag — the seal is the discriminator

The rule above stops at the image. **A tag whose images all exist, and are all pullable, can still be
unusable**, and the two checks that sound like they say otherwise are green in exactly that state:

- **`Promote: tag the full set (all-or-nothing)`** green means the three platform images
  (`memex-portal-ai`, `memex-migration`, `mw-plugin-test`) carry the tag.
- **`Verify every image shipped`** green means they are pullable.
- **Neither says anything about the plugin modules.** The binding fact is whether the `plugins`
  publication is sealed *for that platform identity*. Until #6143 that was core CD's own job
  **`Plugins: bake + seal the publication for this identity`** (the measurements below are from that
  era); since #6143 core CD bakes and seals no module, and MeshWeaver.Plugins' own lane (`node-repo-publish-bake.yml`) is the only writer of the `plugins` publication, so read that lane's run, or ask `check-release-availability.sh <version> plugins`.

Measured on two consecutive runs, 2026-09-03 — `33746020109` (`ci.7669`) and `33749847612`
(`ci.7674`), both seals FATALing on the one-producer guard (#3175):

```text
Promote: tag the full set (all-or-nothing)                 success
Verify every image shipped                                 success
Plugins: bake + seal the publication for this identity     FAILURE
  └─ Register the publication with memex                   skipped
```

Both tags are **platform-present, plugin-modules-absent** for their framework identity. Rolling to
one produces the half-broken state the standing availability rule forbids — *all plugins available
for the correct platform version, else nothing goes*
([Release Availability Gates](/Doc/Architecture/ReleaseGates)). And note the skipped step: a failed
seal never registers the publication with the control instance, so the availability predicate has no record to
read. **The number of images promoted was never the question.** The operator-facing checklist for
choosing a target is [The Self-Update Schema Wall](/Doc/Architecture/SelfUpdateSchemaWall) →
"What makes a tag a safe target".

### 🚨 …and a GREEN `main-cd` run can have sealed nothing at all

The section above is the case where the seal **failed**. The commoner and nastier one is where it
never ran: **a `main-cd` run concludes `success` with every publishing job `skipped`.** That is the
skipped-reads-as-passed trap sitting on the seal signal itself, and lifting a hold on it sends
someone to merge against a platform set that never existed.

Measured, with a positive control:

| run | conclusion | Promote | Verify | Bake platform | Plugins seal | sealed? |
|---|---|---|---|---|---|---|
| **#8860** (`35259738026`, 18:35Z) | **success** | skipped | skipped | skipped | skipped | **NO** |
| **#8844** (`35250215485`, 17:01Z) | success | success | success | success | success | yes |

**So the test for "a set was sealed carrying commit X" is those four job conclusions, never the
run's** — each `success`, none `skipped`:

```text
Promote: tag the full set (all-or-nothing)
Verify every image shipped
Bake platform content in the shipped image + publish (…)
Plugins: bake + seal the publication for this identity
```

Two reading tells, both from the measurement:

- the bake job's name renders the **literal** `${{ matrix.arch }}` when it was skipped (no matrix to
  expand) and a real arch — `linux-x64` — when it ran, so the name itself distinguishes them;
- the seal is **two** nested jobs when it actually runs (`… / Bake + publish NodeType assemblies to
  portal storage` and `… / Register the publication with memex`), so match on the prefix.

🚨 **The green is CORRECT, and that is the point.** #8860 was a scheduled reconcile that deferred —
its gate log reads `⏳ An older run of this workflow is still publishing cfa87e9 … deferring`, and
not publishing was the right answer. Nothing in the run misbehaved. What is wrong is reading its
conclusion as *"a set was sealed"*. (Worse, in that instance the run it deferred to was then
discarded with zero jobs — see "The answer is DISCHARGED at release time" above — so nothing
published for that commit at all.)

**The run's conclusion answers neither question, in either direction.** A green run can have shipped
nothing, as here; and a **red** run can have shipped everything — that is the `satellite-compat`
case this page already describes, where delivery completed and the colour is about compatibility.
Read the jobs.

**Downstream, this explains a satellite red that has nothing wrong with the satellite.** A persistent
`no sealed publication for source 'plugins' under framework identity <id>` in a dependent repo is
exactly what a green CD run that skipped the Plugins seal produces. Check the four jobs on the
sealing run **before** concluding anything about the dependent repo.

### A set is named by its RUN — and the pending slot cancels runs under commits that stay valid

A sealed set's name is `<PlatformVersion>-ci.<run number>`, and the run number is the one thing about
a set that is **not** a property of the commit. `main-cd`'s one-pending-slot rule (#3379) holds at
most one run waiting behind the ones in flight, and every merge to `main` **cancels the pending run
and re-queues a new one on the newer tip** — the commit that was waiting is still perfectly valid,
still on `main`, and will still be *inside* whatever set eventually seals; only the run that would
have named it is gone. Measured on 2026-09-06 while three sessions coordinated one satellite pin move:
7910 (`db2e79990`) was cancelled by 7911 on the same commit, 7911 by 7912 on `3b6423939`, and three
people wrote a wrong run number inside one hour, two of them twice.

So a run number is meaningful only **after the slot has started and the seal has read `success`**, and
naming a target set before that is naming something that does not exist yet. The protocol that
survives it:

- **State the requirement as a commit, not a run** — "the first sealed set cut from `db2e79990` or
  later" cannot go stale; "`ci.7911`" went stale in four minutes.
- **Name the set only when its bake/seal jobs read `success`** (read the JOB; a run's green tick with
  the seal skipped is not a set), and **send the name together with its digests in one message** —
  a digest without its run number, or a run number without its digests, is a question, not an
  instruction.
- **Parameterise pin-bump PRs on a placeholder** until then; a body claiming a number that was
  cancelled is the kind of stale claim that survives into a release note.

### 🚨 A higher number never carries OLDER code — the push path declines a superseded commit

Every consumer takes "the newest set" by its number: each install's self-updater, and every
satellite lane that resolves *the newest sealed platform*. That is sound only while a higher number
never names older code. The reconciler always kept that ("it heals to HEAD, never to the failed
commit"); the **push path** did not, and it is the path where order can invert. `workflow_run` hands
delivery each commit when its Build-and-Test **completes**, and two merges a minute apart finish
their builds in either order; the delivery runs then queue behind the one slot and each publishes
what it was handed.

Measured on 2026-10-14. Core `6b9944c` and its child `04d56c7` (the `xunit.v3.assert` 4.0.2 fix,
#6738) merged a minute apart. The child's build finished first: CD #10795 published `04d56c7` as
`3.1.10795`. CD #10796, triggered 21 s later by the PARENT's build, ran next. Its gate logged
`Newest published set: 04d56c7` and then published `6b9944c` as `3.1.10796`. Every
MeshWeaver.Plugins `main` run resolved `3.1.10796`, lost the fix, and failed restore with `NU1109`
(`xunit.v3.assert` 4.0.2 → 4.0.1) on every `portal-hosts` unit, until `3.1.10799` superseded it.

So `main-cd`'s *Decide* step now asks, on BOTH paths and before every other verdict: is the target
strictly **behind** the newest published set (GitHub's compare `newest...target` reads
`status: behind`, `ahead_by: 0`)? If so, it declines with `⏭️ … is OLDER than the newest published
set`. Nothing is lost, because the newer set already carries every change of the older commit. The
rule and its self-test live in `.github/scripts/cd-superseded.py`; the PR lane runs the self-test.
An unreadable compare or no published set is **not** superseded, so in those cases the decision is the
one it was before this check existed. A target that has **diverged** from the newest set is declined too
since [MeshWeaver#10114](https://github.com/Systemorph/MeshWeaver/issues/10114): it lacks a change that already shipped.

That check compares with the newest **published** set. The other half of the rule, a run that waited
and would put newer code under a **lower** number, is
[Set Numbers Follow Commit Order](../SetNumbersFollowCommitOrder).

## Property 1a — how the set already spans repos, and what the GUI move actually breaks

🚨 **Correction, 2026-08-26.** An earlier draft of this section claimed the shipped artefacts have
"two publishers on two independent triggers" and proposed unifying them. **That was wrong**, and the
evidence is in this pipeline's own comments — read them before proposing anything here.

**What is actually true:**

- **There is no node-package feed, and no lane that could publish to one.** Until 2026-08-30
  `MeshWeaver.Plugins/publish-packages.yml` packed every node package against a NuGet *floor* (dry
  run, publishing nothing); the maintainer retired it — in-mesh source runs inside the portal
  image, so its reference set is the image plus the modules the publication was sealed against
  (`node-repo-compile-check.yml`), and nothing a node repo builds reaches a package feed. So there
  is no second publisher, and **no package-release event to hang a webhook on**.
- **Consumers fetch BUNDLES from the registry portal** (`/api/plugins/bundles`) — *"assembled from
  the very bytes that portal runs"*. Distribution is bundles, not a feed.
- **Coordination already exists, and it is not a shared pipeline.** Each node repo's
  `node-repo-publish-bake` lane bakes and publishes its own content **under the SAME framework
  identity, from the SAME image**. That identity is what makes the sets composable.
- **`main-cd.yml` checks out no other repository — deliberately.** Its own words: *"there is not one
  `repository:` input in this file, so it could not compile them even by accident — and must never be
  given the chance."* Content a deployment receives ALREADY BUILT must be **adopted, not rebuilt**;
  recompiling it is the expensive half of a bake and re-does work another lane already did.

So "build everything, publish everything from one pipeline" is not a gap to close — it is a reversal
of a constraint this file states and defends. That may still be the right call, but it is a
**maintainer decision to change a deliberate design**, not a repair, and it should be argued against
the reason above rather than around it.

### What the GUI move DOES break

The real exposure is narrower and is not about publication at all:

1. **Nothing compiles the moved portal hosts.** `MeshWeaver.Plugins/ci.yml` builds named
   `MeshWeaver.*` module rows; `Memex.Portal.Gui` / `Monolith` / `Distributed` are not rows. Today a
   break is still caught by **core's image build** — which the deletion removes. Coverage reaches
   zero at that moment, silently, because nothing reports a check that is not there.
2. **The template needs a run with both trees — RESOLVED, and by moving the generator.** It COPIES
   six project directories and rewrites their `ProjectReference`s to `PackageReference`s. Three of
   the six leave with the GUI and three stay, so neither repo has all six. This paragraph used to
   conclude that moving the generator "does not help"; that was wrong, and the reason is a detail
   that did not exist when it was written: **MeshWeaver.Plugins' CI already clones the platform**
   (for `check-surface-manifest.py --core`), so it is the one place both trees are present. The
   generator now lives there and takes `--core <MeshWeaver checkout>`, with each of the six projects
   tagged by the root it resolves against.

   The trap that made this expensive to see: the generator reads **core's** tree, so its failures do
   NOT clear when files land in plugins — the dependency runs the opposite way from how it looks.

**The maintainer's ordering for the template** — `build all−template → package all−template →
build+test template → pack template` — follows from the rewrite: the generated solution resolves
against PACKAGES, so it cannot be built before they exist. The template is **downstream of
publication**, not another leg.

### If the pipelines are ever unified, the mechanism already exists

Every image leg pushes only a non-selectable `staging-<sha>-<run_id>`; `promote` applies the real
tags after all legs succeed. Extending atomicity means adding legs to that same `needs:` — never a
second gate that has to be kept in step with the first.

And the event rule composes only one way: plugins CI must NOT subscribe to a platform-released event
(verified — zero `repository_dispatch` in its three workflows). Whoever publishes, emits, on an
OBSERVED publication — the same reason `delivery-verdict` must not pass on an empty verdict (#2311),
and `FrameworkReleaseBroadcaster` fires on a real release rather than from a CI step that runs
regardless.

## Changing the pipeline

Adding a sixth image touches **three** places, and missing any one of them recreates the exact hole
this contract closes:

1. its own build job, pushing **only** the staging tag;
2. the `promote` job — version tags in phase A, CI pointers in phase B, the commit tags in its last step; an image an INSTALL selects
   by is additionally written by `arm` (phases C/D), never by `promote`;
3. `check-image-set.sh` — otherwise nothing ever asserts it shipped.

`check-image-set.sh` identifies the set by **short SHA** and not by version tag, because the SHA is
the one identity all four images share: the version tag is per-RUN.

> This paragraph used to record a "known, deliberate wart" — `memex-portal-next` hand-writing
> `3.0.0-ci.<n>` while every .NET leg computed `3.0.0-rc1.ci.<n>`. **Both halves of it are gone.**
> The rc line is retired, so every leg mints the one continuous shape
> ([Release Process & Versioning §1](/Doc/Architecture/ReleaseProcess)), and portal-next is no longer
> an image with a tag of its own: the portal-ai leg builds it INTO `memex-portal-ai` (see
> [the set](#the-set-and-why-partial-is-the-failure-that-hurts)), so it carries that leg's version.
> Kept as a note only so a reader who remembers the wart knows it was resolved rather than overlooked.

## The ladder — the platform delivery never waits on a Plugins seal

Policy `platform-backwards-compatibility` ([Policy Not Prose](../PolicyNotProse)): platform builds are
backwards compatible **within a compatibility epoch**. So platform and plugins roll as SEPARATE,
independent steps, one rung at a time:

| Rung | What runs | What had to happen first |
|---|---|---|
| platform 1 + plugin 1 | — | — |
| platform 2 + plugin 1 | the new platform, the plugin bytes the install already ran | the platform set is promoted, verified and baked — **nothing on the Plugins side** |
| platform 2 + plugin 2 | plugins built against the RUNNING platform | the plugin's declared floor is ≤ the running platform — **no platform roll** |
| platform 3 + plugin 2 | … and so on | … |

Only a declared compatibility break (an epoch bump) breaks the ladder, and only then is a plugin seal
for the new line a precondition of anything. On the ordinary path, a Plugins seal is never on a
platform roll's critical path, and a platform roll is never on a plugin roll's.

**What `main-cd.yml` does with that.** The PLATFORM set — the image legs, `promote`,
`verify-images`, `publish-bake` (platform content + the `_releases/<version>` marker) and
`notify-platform-update` — is delivered, announced and judged on its own:

* **`delivery-verdict`** (`CD delivered, or had a good reason not to`) needs only those jobs. It
  reads no `plugins-*` or `satellite-compat*` result, directly or through a need of a need.
* **The `handoff` step's `DELIVERY_LEGS`** carries platform legs only. A Plugins red used to count as
  "HEAD's publication is incomplete" and dispatched a FULL re-publish of a platform set that was
  already complete — a new build number over identical bytes.
* **`alert-on-failure`** keys on a DIRECT need failing (`always() && contains(needs.*.result,
  'failure')`), never on `failure()`, which is true when any ANCESTOR failed — and the compatibility
  legs have `published-modules` (until #6143, `plugins-modules`) as an ancestor. A satellite-compat leg that RAN and broke is still a
  direct need, so a measured break is still filed on `ci-failure`.
* **`report-plugins-seal`** — *removed by #6143 together with `plugins-modules`, `plugins-bake` and
  the seal probe; since #6143 core CD bakes and seals no module, and MeshWeaver.Plugins' own lane (`node-repo-publish-bake.yml`) is the only writer of the `plugins` publication. Recorded as it ran:* (`Plugins seal + satellite compatibility for this set (reported — never
  gates the platform)`) judged the Plugins seal the run attempted: RED when a DUE seal did not reach
  `success`, and it writes the durable artefact — a comment on the open `cd-plugins-seal` issue under
  a `cd-seal-leg-failed:` marker that the reconcile's attempt ledger does not count. The re-seal
  itself is the reconcile's seal probe (`gate.plugins_seal_due`, see
  [CD Reconciles the Plugins Seal](../CdReconcilesThePluginsSeal)), which re-bakes that one leg and
  moves no tag. The satellite-compatibility relay lives in this job too, because its legs compile
  against this run's module bundles.

Why it had to change, measured: CD runs 9309, 9311, 9313, 9315, 9316, 9317 and 9320 (2026-09-24) went
red on `Plugins: pack the module bundles … / Module tests` — a MeshWeaver.Plugins unit test — over
platform sets that were promoted, verified and baked. Run 9317 on `651ee2d` promoted and baked, then
reddened the platform verdict; its handoff dispatched 9320, which failed the same Plugins test again;
the first all-green set for that commit was 9321, a host-refresh publish an hour later.

`PlatformDeliveryNeverWaitsOnPluginsGuard` (MeshWeaver.Documentation.Test) holds every one of those
properties against the workflow's YAML — the needs TRANSITIVELY — each with a negative control that
re-introduces the coupling and must be caught; `test-cd-steps.py` runs the handoff step itself over
the platform-only legs. The same guard refuses a pinned platform image tag in any chart value,
compose file or Deployment record shipped under `deploy/` — the ordinary path never needs a pin.

## After the promote — the bake publication and the dependent-repo dispatch

Two post-promote legs ride every armed release (#1660 WS3):

**`publish-bake`** runs the content the image itself embeds (the `Doc` tree — and **only** that:
node-repo content, Store packages and the samples trees arrive already compiled or are gate-only,
see [CI Content Bake](/Doc/Architecture/CiContentBake)) **inside the `mw-plugin-test` image this run
just built and promoted**, in two steps (#1763): `mw-plugin-test compile … --output /bake` — the
BAKE, a build step with no mesh in it — and then `mw-plugin-test … --seed /bake` — the GATE, a mesh
that CONSUMES that bake, so what renders and runs its `Tests` areas is the assembly about to be
published. A red gate still fails the job. It then copies the bundles onto the portals' shared
storage,
laid out `prebuilt-bundles/<framework-identity>/<source>/<bundle>.zip`
(`.github/scripts/publish-bake-bundles.sh`). Baking in the image is not an implementation detail —
it is the whole correctness argument. The framework identity is derived from the **binaries a host
ships**, so two different compilations of one source resolve different identities; until #1725 this
job published a Build-and-Test *artifact* — a different compilation — under an identity **no pod
ever resolves**, and every pod re-compiled ~80 platform NodeTypes on every boot behind a green
tick. Producer and consumer are now the same binaries, so the compatibility question cannot be got
wrong. Architecture is part of the identity too (the amd64 and arm64 variants of one image resolve
differently), so the bake is pinned to `--platform linux/amd64`, the architecture every AKS node
runs.

The same job also records **`prebuilt-bundles/_releases/<version>`**, a one-line marker holding the
framework identity this release resolved. That marker is the only way anything outside the image can
answer "which identity is release X?" — the identity is a property of the binaries, so it cannot be
computed from a tag or a commit — and it is what the [release availability
gates](../ReleaseGates) read before an environment is rolled or a dependent repo is built. It is
written on **every** run, deliberately outside the already-published skip below: the skip is the
common case for an unchanged surface, and a marker that rode along with the bundles would be absent
for every release after the first of a surface generation.

The identity stays equal across internal-only merges: when the identity's directory is already
**sealed** (the `_complete` sentinel the publisher writes strictly LAST, after every bundle), the
script skips with a notice instead of re-uploading ("rebuild only when we need to"). A publish that
died mid-way leaves no sentinel — the next run re-publishes wholesale, and the portal reader refuses
unsealed or torn directories, so a partial publication can neither freeze nor be seeded.
Each booting pod seeds its own identity's bundles (`PreWarm:PrebuiltBundleRoot` →
`ShippedPrebuiltBundles.SeedPublishedRoot`) before its NodeType sweep, and compiles only what CI
did not bake. **For satellite content this is measured, not aspirational**: on 2026-08-17 the control instance
(`3.0.0-rc4.ci.4049`, identity `s377941f549f721e01ac764e0fb8db84a`) adopted 68 prebuilt assemblies
from 31 sealed bundles in 18.9 s and compiled zero healthy types (`compiled=0`, `alreadyBaked=84`),
against 80 compiles / 64.8 s on the comparable boot before the satellite bakes existed.
🚨 **For the platform's OWN content it is still aspiration** — issue #1725: CI bakes it from the
Build-and-Test *build output*, while the pod resolves its identity inside the *shipped image*, so
the two identities differ and no pod can adopt the platform bake. The satellites are unaffected
because they bake INSIDE the shipped image, which is why only their publications match today. Its
configuration is **preflighted red, never skipped**: repo variable
`BAKE_PUBLISH_TARGETS` names the Azure Files targets (`<account>/<share>[/<base-path>]`,
whitespace-separated), and a missing value fails the job naming exactly that — a grey skip here
would silently restore the every-pod-rebakes-everything regression (#1347). There is no
"nothing to publish" branch any more: the bake happens in this job, so it either produces bundles
or fails red. Because it re-runs the content gate against the binaries that SHIP, a red here is a
genuine release defect — the images are already promoted, and nothing quietly ships less.

🚨 **The reconciler does not heal a failed bake publication.** `gate` asks the registry whether the
IMAGE set is complete, and by the time this job runs `promote` has already made it so — so a run
that publishes its images and then loses this job is not re-attempted, and the bundles land only on
the next successful CD publish (until then pods compile shipped content at boot, exactly as before
the lane existed). That asymmetry is why reaching the registry here is retried like the infra it is:
five attempts with backoff, then a loud error naming it a REGISTRY/INFRA failure. CD run
`32028644747` lost the job to a single `az acr login` → `[Errno 111] Connection refused` while four
sibling jobs in the same run reached the same registry fine. `alert-on-failure` still files the red
on the `ci-failure` issue, so a genuinely broken bake is never silent.

**`platform-ladder-compat` — the deployed plugin BYTES on the promoted image.** Where
`satellite-compat` recompiles satellite SOURCE, this job takes the four module bundles the fleet ran
before this promote (the same baseline bundles `satellite-compat-image` verified) and links them,
unchanged, against the portal image this run promoted — types, assembly versions and every member by
signature (`mw-plugin-test platform-link`). It is rung 2 of the
[Platform Compatibility Ladder](/Doc/Architecture/PlatformCompatibilityLadder) measured on the image
that ships; the same check already blocks every core pull request (`Platform compatibility: deployed
plugin set links against this platform (ladder)`, a need of `Consolidate test results`). Additive
here: it gates no later job.

**`satellite-compat` (2026-09-12) — every core build MEASURES every satellite, none of them blocks
it.** The fleet assumes the platform is backwards compatible within a major, so the satellites
(SocialMedia, Reinsurance, Education, Manufacturing; Plugins was built inside this run until #6143) rebuild
once a day rather than on every platform build — which took away the only per-build evidence that a
core merge did not break them. This job is the counterweight: after `promote`, one leg per satellite
in parallel runs the same reusable compile gate the satellites run on their own pull requests
(`node-repo-compile-check.yml`, pointed at the satellite's `main` through the read-only fleet-reader
App, recording the sha it resolved in the leg's verdict) against the tester **this run** promoted — pulled from its GHCR mirror at the digest
`satellite-compat-image` asserts equal to ACR's — plus the module bundles of the sealed `plugins`
publication `published-modules` reads for this identity (until #6143, the bundles this run packed
and its own `plugins-bake` sealed) — **and a second time against the set the fleet is on**, the
control that makes the red attributable (maintainer pushback, 2026-09-12: *"why fail
compatibility?"* — one compile cannot say which side moved). `gate` records `mw-plugin-test:main`'s
digest and `3.0.0-ci.<run>` tag before `promote` moves the pointer; `satellite-compat-image` verifies
GHCR holds that digest and re-uploads the four module bundles the run that built it packed; each leg
compiles against both sets and `compat-verdict.py` classifies **per NodeType**: compiled at the
baseline and not now → **this build broke it**, the only red; failed at the baseline too → already
broken, satellite side, green with an advisory (its own daily run and ci-main-red issue own it);
*absent* from the baseline report (newer than the set the fleet is on) → **unjudged**, its own row,
green with an advisory — only previous-compiled-ok → new-fails licenses the word "broke", and
absence licenses neither "broke" nor "already broken"; no baseline at all → a **refusal to judge**,
green with an advisory, new-image failures listed *unjudged* — an unestablished baseline never reads
as "core broke it" nor as "fine". Both digests are in every verdict. **The baseline compile uses the
baseline run's module bundles** (the four Plugins-packed modules, fetched from the run whose number
the baseline's `3.0.0-ci.<run>` tag names), never this run's, although this run's are already at
hand: the modules are Plugins content that moves between sets, and compiling the previous image with
this run's bundles would make a Plugins-side move between the two compiles fail the baseline reading
too and be filed as "already broken" (or fail it spuriously where the new bundle needs new core
surface) — attributing a Plugins move to the satellite, or hiding a core break behind it. A future
"we already have this run's bundles, why download the old ones" optimisation would break exactly
that attribution. Measured on that lane, a compile costs ~2 min on an unbilled `ubuntu-latest`
runner, two per leg. The semantics are *red but not blocking*, and both halves are the point: it
does not gate `promote` or `notify-platform-update` (the set is published and every
instance gates itself; a satellite's compile must never hold a veto over the platform's delivery —
`PlatformNeverDependsOnPluginsGuard` pins the direction), yet a failing leg fails the job, so the run
is red. **A red satellite leg turns the run RED while delivery has completed; the run's colour then
says compatibility, not shipping** — which is why the verdict's summary and the alert open with
`🚨 DELIVERY COMPLETED — this run is red because this core build BROKE N satellite(s): … (previous
image compiled, new image does not). Nothing failed to ship.` `alert-on-failure` files it on the `ci-failure` issue naming the satellite, the set and the
first failing types (from each leg's `verdict-artifact`), and the run's compatibility report renders every leg
under **Compatibility** — and goes red itself if the gate was *skipped* on a publishing run, because
a skipped measurement painted grey is the one outcome worse than a red one. `fail-fast: false`, no
`continue-on-error`, no `if:` on a credential: `preflight` asserts `FLEET_READER_APP_ID` /
`FLEET_READER_APP_PRIVATE_KEY` red. A red here means "this set breaks that satellite's NodeTypes";
the fix lands in the satellite (its source or its allow-file ratchet) or in core if a surface it
should not have broken moved, and the daily rebuild will not repair it on its own. The lane measures
the whole matrix rather than the satellites whose NodeTypes reference the changed surface: nothing
in the run knows which satellite binds what, and a matrix that guessed would skip exactly the leg it
should have run — if the five concurrent jobs per build ever matter against the org's job ceiling,
that narrowing is the honest lever, not a shorter timeout.

### The release EVENT — the pipeline calls the control instance; it registers and publishes

**The contract (maintainer, 2026-09-03: *"end of github pipeline must call [the control instance], which must
register release and publish event"*) is three sentences:**

1. **Every publishing pipeline ENDS with one call to the control instance.** Core's CD, after the image set is
   promoted, POSTs the signed platform build (`event: platform-build`) into the control instance's
   `Hosting/PlatformBuilds` inbox (`notify-platform-update`). Every node repository's
   `node-repo-publish-bake.yml` run, after its bundles are sealed for an identity, POSTs the signed
   publication record (`event: bundle-publication` — source, identity, commit, tester + portal image)
   into the same inbox (`register-publication`, its last job). Nothing runs after that call, and no
   pipeline sends a `repository_dispatch` to another repository.
2. **The control instance REGISTERS the release** as a durable node — `Hosting/PlatformBuilds/<version>` for a
   platform build, and for a bundle publication `Hosting/PlatformBuilds/<source>` (NodeType
   `Hosting/Publication`: the source, its repository, the sealed identity + digest and the
   **upstreams the record declares** — the lane's `upstream-sources`, sent as `upstreams`). That
   record is the source of truth for "what is published for which identity" and for "who depends on
   whom".
3. **The control instance PUBLISHES the event** from that registration, and **the two events have DIFFERENT
   audiences.** A platform release concerns every registry source, so `meshweaver-framework-released`
   goes to every repository the control instance's `Hosting/Deployment` records name as a registry
   source. A bundle publication concerns only what depends on it, so `meshweaver-upstream-published`
   goes to the **registered repositories whose declared upstreams name the publishing source — never
   the publisher itself, never a repository that does not depend on it** (the graph is directed:
   Reinsurance depends on Plugins, never the reverse, and nothing depends on itself), and a re-registration
   of an identity + digest already on record is the same sealed bytes, **not an event**. The
   subscribers' CI receives it, resolves both images from the payload, builds and publishes for that
   identity — and ends by calling the control instance (1).
   🚨 No longer true since 2026-09-12 (phase 1) for the platform event: `meshweaver-framework-released` is broadcast only while `Hosting:PlatformBuilds:BroadcastFrameworkReleases` is `true` (default off, Plugins#1707) and no satellite lists the type; a node repo follows the platform by its daily `schedule` against the newest SEALED set. `meshweaver-upstream-published` is unchanged. See `Hosting/BuildAndReleaseProcess` (MeshWeaver.Plugins).

   🚨 **Why the audience is a rule and not a list (2026-09-07, MeshWeaver.Plugins#1484).** Until that
   day a publication was fanned out to the RELEASE audience. a satellite published → the control instance woke it and
   Reinsurance → both rebaked unchanged inputs, sealed the same digest and registered it again →
   the control instance woke both again: one crm digest broadcast 8–10 times, a run on each satellite every 3–5 s,
   100+ runs per satellite in an hour, the App's API limit exhausted, the organisation's Actions
   queue backed up behind it. A loop like that has no terminating condition, so the fix is not a
   throttle but the two pure rules above (`DependentsOf`, `IsRepeat`, pinned by `DeploymentTests`),
   plus a refusal on the receiving side: the lane reds a wake whose `client_payload.source` is its own
   `bake-source` instead of baking (a bake would re-register the same bytes and hand the sender its
   next trigger). A repository that has registered no declaration is woken by nobody's publication
   and rebakes on its schedule poll — the warning on the control instance names `upstream-sources` as the input that
   joins the wave.

```
 pipeline (core CD | a node repo's publish-bake)        control instance                      subscriber CI
 ───────────────────────────────────────────────        ────────────────                      ─────────────
 promote / seal ✅                                       WebhookInbox Hosting/PlatformBuilds
   └─ ONE signed POST ──(platform-build |──────────────▶│ verify HMAC
      bundle-publication)… and FINISH                    ├─ REGISTER  Hosting/PlatformBuilds/<version>
                                                         │            Hosting/PlatformBuilds/<source>  (Hosting/Publication:
                                                         │              repo, identity, digest, declared upstreams)
                                                         ├─ audience: platform-build     → every registry source
                                                         │            (Deployment records' pluginRepos[].isRegistrySource)
                                                         │            bundle-publication → registered repos whose
                                                         │            upstreams name <source>; never <source> itself;
                                                         │            same identity+digest again = no event
                                                         └─ PUBLISH   repository_dispatch ─────────────▶ on: repository_dispatch:
                                                            meshweaver-framework-released |               types: [meshweaver-framework-released,
                                                            meshweaver-upstream-published                        meshweaver-upstream-published]
                                                                                                          → bake for the version → seal → POST control
```

Where the pieces are: the POST steps in `main-cd.yml` and `node-repo-publish-bake.yml` (this repo);
the inbox watcher, registration and broadcast in the Hosting module's `PlatformBuildInboxWatcher`
(MeshWeaver.Plugins, `Hosting/Deployment/Source`); the broadcaster in `src/MeshWeaver.GitSync`.
`PlatformReleaseNotifyGuard.CoreDispatchesToNoRepository` refuses a dispatch SENDER in any workflow
under `.github/workflows` — there is no ledger — and
`UpstreamBuildGateGuard.TheLaneEndsByRegisteringWithMemex_AndDispatchesToNobody` pins the lane's call.

**In flight, in this order (the contract is complete only when all have landed):** MeshWeaver.Plugins#1241
wires the platform half (broadcast + system identity + subscribers from the records) and is
observed firing before core withdraws its dispatcher (MeshWeaver#3185, this change); a Plugins
follow-up makes the watcher REGISTER the nodes named in (2) and handle `event: bundle-publication`
(register + `meshweaver-upstream-published` — LANDED as MeshWeaver.Plugins#1484's fix: dependency-scoped
through the DECLARED upstreams the record carries, not the package `requires` graph, so a publication
cannot wake its publisher or a non-dependent); each node repository passes
`webhook-url` / `webhook-secret` to the lane when it moves its pin (the lane is RED, naming them,
until it does — a sealed publication the control instance was not told about is silent drift). Once Plugins receives
the platform event and publishes its own bundles on it, core CD's `plugins-bake` job is a SECOND
producer of the same publication and is removed — LANDED as #6143: MeshWeaver.Plugins' own lane is
now the only writer of `plugins`.

**Fallback.** Each repository's `schedule` poll (`Resolve the bake target` in its ci.yml) still reads the
registry and bakes for the identity it finds, so a lost dispatch costs one delayed wave.

🚨 **The history, because the second dispatcher was justified by it.** The control-instance hop was designed on
2026-08-23 and was silent until 2026-09-03 — not because a mesh hop is unreliable, but because
**the broadcaster had no caller**: `FrameworkReleaseBroadcaster.Broadcast` was registered in DI and
invoked by nothing in either repository (the in-mesh call site carried a comment explaining why a
since-retired NuGet-floor lane could not compile the reference). On top of that the inbox watcher ran
with no identity, so on the control instance every background delivery was refused
(`AccessContext must never be null … hub=Hosting/PlatformBuilds`, the public instance 2026-09-03 04:22–07:41Z)
and replayed at the next arm. Core meanwhile grew `notify-dependents` — twice (2026-08-22, deleted;
2026-08-29 → 2026-09-03, deleted) — as "a second, independent path to the same event". Two emitters
for one event is precisely the cross-repo coupling the rule forbids; both defects in the control-instance hop
were fixed in MeshWeaver.Plugins before the core dispatcher was withdrawn.

🚨 **The notify job is a GATE, not a reporter (#2235).** It was written reporter-class — "losing one
notification costs one delayed rebake wave" — with an input-shaped `if [ -z "$SECRET" ] … exit 0`
and a `::warning::` on every non-2xx. Result: **zero releases broadcast between 2026-08-22 and
2026-08-25, and a green tick on every promote.** Now `preflight` asserts `PLATFORM_WEBHOOK_URL` +
`PLATFORM_WEBHOOK_SECRET` RED naming what to provision, every non-2xx is `exit 1` with a message
naming which of the three causes it is, and both jobs are in `alert-on-failure`'s `needs` so the
failure is filed rather than merely rendered. It runs after `promote`, so failing it cannot
unpublish anything — the images ship and the installs still self-update; what changes is that
"nobody was told" stops looking like success. `PlatformReleaseNotifyGuard`
(`test/MeshWeaver.Documentation.Test`) pins all of it.

🚨 **A 2xx still does NOT prove the wave ran.** The inbox is deliberately dumb, so 2xx means
*stored*. The half CD cannot see is the shared HMAC: an unset or mismatched
`Hosting:PlatformWebhookSecret` on the control instance (Key Vault → `Hosting-PlatformWebhookSecret`;
see `Systemorph/Memex deployments/aks/example/secretproviderclass.yaml`) makes the watcher drop every delivery as
unverifiable, and the POST still answers 2xx. The close condition for the mechanism is therefore
observed on the SATELLITES — a `repository_dispatch` run whose payload carries `source: memex`, plus
the pin-bump PR — and in the control instance's log: `[PlatformBuilds] release broadcast for
<version>: N subscriber(s) dispatched.` Never a green tick in CD.
🚨 No longer the close condition since 2026-09-12 (phase 1): with the broadcast off by default the watcher logs the build fact as *consumed* and dispatches nobody; the mechanism's close condition is that log line, and the platform build is validated by the satellites' next daily runs. See `Hosting/BuildAndReleaseProcess`.

Provisioning state (2026-08-17): the satellites' **publish** credentials ARE provisioned. The Azure
managed identity `github-actions-bake` (in the cluster's resource group) holds *Storage File Data
Privileged Contributor* on the portals' storage account, carries **8 federated credentials — the
four satellite repos × two subject formats** (below) — and `AZURE_CLIENT_ID` / `AZURE_TENANT_ID` /
`AZURE_SUBSCRIPTION_ID` are set on all four. A red publish-bake was designed debt until 2026-08-17
and is a real failure after it.

**The cascade is a DAG, not a fan-out.** A satellite that depends on another declares
`upstream-sources` and, if its upstream has not published for the target framework, exits without
building — and comes back on its own schedule. See [Release Availability Gates](../ReleaseGates).

### 🚨 Register BOTH OIDC subject formats — the classic one AND the immutable one

GitHub is rolling out **immutable** OIDC subjects that embed numeric ids
(`repo:Systemorph@77832550/<Repo>@<repoId>:ref:refs/heads/main`) alongside the classic name-based
form (`repo:Systemorph/<Repo>:ref:refs/heads/main`) — and **which one a repo presents varies per
repo inside the same org at the same moment.** Measured 2026-08-17: Education and SocialMedia
presented the immutable form while MeshWeaver.Plugins presented the classic one, so "tidying" all
four to immutable broke Plugins with

```
AADSTS700213: No matching federated identity record found for presented assertion subject '<…>'
```

**The durable arrangement is two federated credentials per repo — one classic, one immutable** —
each still precisely scoped to repo + branch (no wildcard subject, no org-wide credential). It
costs nothing, and it survives a repo flipping format under you:

```bash
REPO=MeshWeaver.Plugins           # the repo you are wiring
SHORT=plugins                     # its short name, used only in the credential's --name
REPO_ID=$(gh api repos/Systemorph/$REPO --jq .id)
ORG_ID=$(gh api orgs/Systemorph --jq .id)
ISSUER=https://token.actions.githubusercontent.com
# BOTH of the following, never just one:
az identity federated-credential create -g <aks-resource-group> --identity-name github-actions-bake \
  --name "gh-$SHORT-main-classic" --issuer "$ISSUER" \
  --subject "repo:Systemorph/$REPO:ref:refs/heads/main" --audience api://AzureADTokenExchange
az identity federated-credential create -g <aks-resource-group> --identity-name github-actions-bake \
  --name "gh-meshweaver-$SHORT-main" --issuer "$ISSUER" \
  --subject "repo:Systemorph@$ORG_ID/$REPO@$REPO_ID:ref:refs/heads/main" --audience api://AzureADTokenExchange

# What is registered today (expect 2 rows per repo, 8 in total):
az identity federated-credential list --identity-name github-actions-bake -g <aks-resource-group> \
  --query "[].{name:name,subject:subject}" -o tsv
```

When `AADSTS700213` appears, **copy the presented subject verbatim out of the error message and add
a credential for it, KEEPING the existing one.** Deleting the other format is what turns one repo's
green lane red.

## See also

- [Deploying Across Platform Versions](/Doc/Architecture/DeployingAcrossPlatformVersions) — the ladder end to end: which image a portal rolls to, which plugins it runs afterwards, and what "build complete" means on the compatible and the breaking path.
- [Release & Self-Update Strategy](/Doc/Architecture/ReleaseStrategy) — the two channels, the update policy node, and how each install applies an update.
- [Release Process & Versioning](/Doc/Architecture/ReleaseProcess) — where the version number comes from.
- [Deployment](/Doc/Architecture/Deployment) — the route router (AKS vs Container Apps).
- [Deploying Plugin Changes](/Doc/Architecture/DeployingPluginChanges) — what the `mw-plugin-test` leg is for.
- [The Platform Compatibility Ladder](/Doc/Architecture/PlatformCompatibilityLadder) — why a platform roll never needs the plugins rebuilt, and the checks that prove it on every platform build (policy `platform-backwards-compatibility`).
- [The Self-Update Schema Wall](/Doc/Architecture/SelfUpdateSchemaWall) — which releases an install can take by itself, and the three conditions a tag must clear before it is a safe helm target.
