---
Name: CI Profile, December 2026
Category: Architecture
Description: "Measured runner-minutes of the six fleet repositories over 24 hours (2026-12-17 06:20Z to 2026-12-18 06:20Z, REST only, 9,187 runs). The fleet spent about 48,000 runner-minutes a day, two thirds of it in MeshWeaver.Plugins pull requests. Three cuts landed: no 15-minute blocking wait in the Plugins review check (about 4,000 a day), a per-slot ledger so the combo verifier re-lands a Green it already landed today instead of re-running the gate (up to about 1,500), and no runner for the retired review-request path (about 1,000 runner jobs a day). The largest remaining item is the merged-tree re-test loop in Plugins, which is an owner decision."
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 3v18h18"/><rect x="7" y="12" width="3" height="6"/><rect x="12" y="8" width="3" height="10"/><rect x="17" y="5" width="3" height="13"/></svg>
---

# CI profile, December 2026

The owner asked on 2026-12-18: *"see again if we build excessively and reduce"*. This page holds the
measurement, the cuts that were made, and the items left for the owner. The previous profile is
[CI Profile, November 2026](../CiProfile2026-11).

Related pages: [Combo Gate Wiring](../ComboGateWiring) ·
[Review Findings Answered](../ReviewFindingsAnswered) · [Reading CI Signals](../ReadingCiSignals) ·
[Staged Pull Request Pipeline](../StagedPullRequestPipeline) · [Merge Queue](../MergeQueue).

## Method

- **Window:** runs *created* 2026-12-17 06:20Z to 2026-12-18 06:20Z, in core, MeshWeaver.Plugins,
  Memex, MeshWeaver.Education, MeshWeaver.Reinsurance and MeshWeaver.Manufacturing.
- **Source:** GitHub REST only. Runs from `actions/runs?created=a..b`, jobs from
  `actions/runs/{id}/jobs?filter=all`. The Plugins listing used 1-hour windows, because three of its
  4-hour windows passed GitHub's 1,000-result cap (1,007, 1,205 and 1,183 runs).
- **Jobs fetched:**
  - **Core:** every run of `MeshWeaver Build and Test`, `Continuous Delivery (main)` and
    `Combo verification`. Up to 30 runs of every other workflow.
  - **Plugins:** 140 of 308 pull-request runs and 46 of 82 push runs of `Plugin Catalog CI`, plus
    15 to 40 runs of every other workflow.
  - **Satellites:** up to 8 runs per workflow.
  - A sampled group is scaled by its run count, per workflow and event.
- **Runner-minutes** are the sum of job run times (`started_at` to `completed_at`).
  - A re-run copies attempt 1's passed jobs with their original timestamps
    ([November profile](../CiProfile2026-11), "One trap"). Such copies are counted once, by
    (job name, start, end).
- **Billing.** Core runs on GitHub-hosted runners in a public repository: 12,476 of its 12,532 minutes.
  Those minutes measure capacity, not money. Every other repository runs on the self-hosted
  `aks-silos` pools.

## 1. The table

### Per repository

| Repository | Runs / day | Runner-min / day | Where |
|---|---|---|---|
| MeshWeaver.Plugins | 5,500 | **32,376** | `aks-silos` (self-hosted) |
| MeshWeaver (core) | 2,643 | **12,532** | GitHub-hosted (12,476) |
| MeshWeaver.Education | 211 | 1,558 | self-hosted |
| Memex | 428 | 833 | self-hosted |
| MeshWeaver.Reinsurance | 192 | 483 | self-hosted |
| MeshWeaver.Manufacturing | 203 | 446 | self-hosted |
| **Fleet** | **9,187** | **~48,200** | |

### Per workflow and trigger (the rows above ~50 runner-min/day)

| Repository · workflow | Event | Runs | Zero-job | Runner-min / day | On cancelled | On failed |
|---|---|---|---|---|---|---|
| Plugins · `Plugin Catalog CI` | pull_request | 308 | 18 | **20,928** | 2,768 | 1,508 |
| Plugins · `Plugin Catalog CI` | push (`main`) | 82 | **68** | 4,917 | 0 | 0 |
| core · `MeshWeaver Build and Test` | pull_request | 86 | 0 | 4,484 | 126 | 876 |
| Plugins · `Review answered` | pull_request | 290 | 26 | **3,370** | 0 | 1,816 |
| core · `Combo verification` | workflow_run | 104 | 37 | **3,034** | 84 | 149 |
| core · `Continuous Delivery (main)` | workflow_dispatch | 76 | 35 | 1,567 | 0 | 668 |
| core · `MeshWeaver Build and Test` | push (`main`) | 29 | 0 | 1,439 | 0 | 142 |
| Education · `Education Content CI` | repository_dispatch | 12 | 0 | 1,171 | 0 | 289 |
| core · `Continuous Delivery (main)` | workflow_run | 28 | 14 | 1,095 | 0 | 222 |
| Plugins · `Review answered` | pull_request_review | 389 | 134 | **1,060** | 0 | 570 |
| Education · `Education Content CI` | pull_request | 10 | 3 | 406 | 135 | 28 |
| Reinsurance · `Reinsurance Plugins CI` | repository_dispatch | 12 | 0 | 365 | 0 | 0 |
| Plugins · `Derive dependency floors` | pull_request | 289 | 0 | 328 | 8 | 0 |
| Memex · `CI artifact store prune` | workflow_dispatch | 23 | 0 | 319 | 0 | 0 |
| Manufacturing · `Manufacturing Plugin CI` | repository_dispatch | 12 | 0 | 292 | 0 | 0 |
| Plugins · `Review answered (outage retry)` | workflow_run | 816 | (449 skipped) | 250 | 0 | 0 |
| core · `Continuous Delivery (main)` | schedule | 24 | 0 | 244 | 0 | 13 |
| Plugins · `Stage advance` | check_run | 645 | (381 skipped) | 224 | 0 | 0 |
| Plugins · `Retry known transients` | workflow_run | 455 | (317 skipped) | 190 | 0 | 0 |
| core · `Continuous Delivery (main)`, `main3` hourly reconcile | workflow_dispatch | 24 | 0 | 185 | 0 | 0 |
| core · `Review answered` | schedule | 95 | 0 | 151 | 0 | 0 |
| Plugins · `Merged tree current` | workflow_run + push | 537 | (238 skipped) | 176 | 0 | 0 |
| Plugins · `Portal image rebuild (hosts changed)` | push | 82 | 0 | 112 | 0 | 0 |
| Plugins · `Stage advance` | pull_request_review | 389 | 92 | 108 | 0 | 0 |
| Plugins · `Hosting Operator` | schedule | 24 | 0 | 97 | 0 | 0 |
| Plugins · `CI dispatch fallback` | schedule | 141 | 0 | 90 | 0 | 0 |
| `Request review on real change`, all six repositories | schedule + synchronize | **~690** | 0 | ~220 | 0 | 0 |
| Plugins · `Resolve generated-lock conflicts` | push | 82 | 0 | 68 | 0 | 0 |

(The `main3` reconcile row is part of core's 1,567 dispatch minutes. It is listed on its own
because the last profile asked about it.)

### Duplicates, wasted re-runs, cancelled work

- **Combo verification re-verifies.** 104 runs, 51 of them the first on their `main` head and **53 on a
  head an earlier run that day had already verified**. The busiest head ran 18 times, 17 of them
  success. The repeat runs cost **1,722 runner-min/day**; 121 of their slot jobs ran the gate for more than
  5 minutes, the median slot 10 minutes. Each one asked the instance the same question and landed the
  same verdict again: the landing is an upsert by candidate tag.
- **Plugins `Review answered` waited for nothing.** Most first attempts in the sample slept the lane's full
  15.0 to 15.4 minutes and ended red. Attempt 2 then turned them green: 126 runs reached attempt 2 and
  12 reached attempt 3. The wait exists for Copilot's review event, which started no run here. The
  internal reviewer's event does start one: on MeshWeaver.Plugins#7322 the review at 01:43:56Z started a
  `pull_request_review` run at 01:44:00Z (`systemorph[bot]`), which went green.
- **`Request review on real change` does nothing.** With `copilot-fallback-minutes` at 0, the default and
  what every caller passes, the predicate returns before its first read: *"requests nothing, so it reads
  nothing"*. Yet each event held a runner:
  - Plugins: 94 schedule + 174 synchronize runs.
  - core: 94 + 46.
  - 95 schedule runs in each of Education, Reinsurance, Manufacturing and Memex.
- **Wasted re-runs.** Genuine re-runs of heavy work are small:
  - core: 4 `Build and Test` and 2 CD runs reached attempt 2 or later.
  - Plugins: 72 `Plugin Catalog CI` runs reached attempt 2 and 6 reached attempt 3. Their superseded
    attempts cost 425 runner-min in the sample, about 900 a day. Most are the transient steward
    re-running an infrastructure red, which is its job.
- **Cancelled work.**
  - Plugins PR runs: about 2,770 runner-min/day ran before a cancel. That is
    `pr-supersede.yml` cancelling a run whose authored diff changed, by design.
  - Core cancelled work is 210 runner-min/day.

## 2. Checked tonight

- **Plugins main push runs cancelled while pending: none ran before the cancel.**
  - 82 push runs: 68 cancelled, 12 success, 1 failure, 1 in progress.
  - In the 46 fetched, all 38 cancelled runs have **zero jobs with a start time**. GitHub's one-pending-run
    rule displaced them (`ci.yml` concurrency, *"ONE RUN EXECUTES, ONLY THE NEWEST PENDING ONE WAITS"*).
  - No running main push run was cancelled. The executing push runs cost a median **378 runner-min**
    each.
- **Merged-tree re-tests.** 82 pull requests merged in the window; 72 of them could be matched to
  their `Plugin Catalog CI` runs.
  - Those 72 ran **213 pull-request runs, 2.96 per merged PR**: 14 needed one run, 7 needed seven
    or more, and one needed 18.
  - `merged-tree-guard.py` posted **235 "Merged tree is stale" comments on 54 pull requests**.
  - The cause is structural. `main` took 82 merges in 24 hours, about one every 17.5 minutes, and a heavy
    PR run needs about 55 minutes. So a green PR almost always finds `main` moved in its reach before
    it lands, and re-tests (partially adopted where `ci-change-set.py` can, see
    `partial-verdict-adoption`).
  - A successful PR run costs a median 94 runner-min. The excess of about two runs per merged PR is
    therefore **of the order of 9,000 to 13,000 runner-min/day**.
  - This is the largest item, and it is not cut here: the guard is a gate, and weakening it would
    let two individually green PRs break `main` together (the 2026-10-04 incident). Owner item O1.
- **PRs reopened to escape a poisoned review thread.** In and just after the window, 12 pull requests
  were closed unmerged and reopened under a new number from a `-r2` / `-2` branch. Examples in MeshWeaver.Plugins: #7053 →
  #7429, #7149 → #7377, #7150 → #7543, #7151 → #7544, and #7035–#7037 → #7558/#7559.
  - Each reopen buys at least one full new run, about 68 runner-min on average and 94 for a heavy
    one.
  - That is about **800 to 1,100 runner-min/day** at the observed rate, plus a new review round.
  - Owner item O2.
- **`resolve-generated-conflicts` and `settle-locks`.**
  - The resolver ran on 82 pushes plus 8 schedule ticks: **68 runner-min/day**.
  - Pull requests commit no locks any more (`lockOwner: main`), so it rarely has anything to merge.
  - `settle-locks` is one job of the main push run, so it is inside the 378 runner-min per executing
    push run, not a separate cost.
  - Neither is worth cutting.

## 3. What changed

| Cut | Repository / PR | Before → expected | Saved runner-min / day |
|---|---|---|---|
| **No 15-minute blocking wait in `Review answered`.** The caller passes `wait-for-review-minutes: 0`. The review event's own run goes green, and its `refresh` job re-runs the older red run. | MeshWeaver.Plugins [#7607](https://github.com/Systemorph/MeshWeaver.Plugins/pull/7607) | ~4,430 → ~400 | **~4,000** (`aks-silos`) |
| **Combo slots keep a ledger of the Greens they landed today.** A repeat re-lands that verdict through `land_verdict` and runs no gate. The key is instance, candidate, verifier commit, sources, publications, UTC date, and the combo minus its read stamps. Red and NotVerifiable are never remembered. See [Combo Gate Wiring](../ComboGateWiring). | core, the pull request that added this page | 1,722 on repeat runs → ~250 (preflight, verifier build, re-landing) | **up to ~1,500** (GitHub-hosted). The real figure depends on how often a combo changes within a day; read it after a week. |
| **No runner for the retired review-request path.** The lane skips its job when `copilot-fallback-minutes` is `"0"`. A positive or malformed value still runs, and a malformed one still goes red. | core, the pull request that added this page (covers Plugins, Education, Reinsurance and Manufacturing, which call the lane at `@main`) | ~1,000 runner jobs → 0 (Memex calls it at `@main3` and keeps its 95) | **~200**, and about 1,000 fewer runner jobs |

No required check name changed, no gate was weakened, and no publication or main run is affected.

## 4. Owner items (not changed here)

These need branch protection, rulesets, runner settings, org Actions policy or a control-record value.

| # | Item | Measured | Expected saving |
|---|---|---|---|
| **O1** | **A merge queue for MeshWeaver.Plugins.** Test the merged tree once, at the head of the queue, instead of re-testing every green PR each time `main` moves in its reach. Core already has one. Enabling it is a branch-protection change. | 2.96 suite runs per merged PR. 235 stale verdicts on 54 PRs in 24 h. One merge every ~17.5 min against a ~55-min heavy run. | **~9,000–13,000** runner-min/day (`aks-silos`) |
| **O2** | **A way to retire a poisoned review thread on the same pull request.** Today the only escape is to close and reopen under a new number. Options are a maintainer resolution the review-answered predicate honours, or a review re-round on demand. | 12 reopen pairs in ~24 h | **~800–1,100** |
| **O3** | **Coalesce the satellites' `repository_dispatch` rebuilds.** Each upstream publication triggers a full satellite run. | 12 a day in each of Education (1,171 runner-min, 289 of them on failed runs), Reinsurance (365) and Manufacturing (292) | **~1,000–1,500** if coalesced to a few a day; a CI-policy change (invariant 8) |
| **O4** | **The standing CI-artifact prune at a longer interval.** It dispatches Memex's prune every hour beside the in-cluster CronJob that already prunes hourly. Set `Hosting:CiArtifactStorePrune:Interval` on the control record, for example to `6:00:00`. | 23 runs, 319 runner-min/day on the non-spot `aks-silos-ops` set | **~265** |
| **O5** | **The hourly `main3` CD reconcile.** | 24 runs, 185 runner-min/day (7.7 min each) | **~150** if it ran every 6 hours; small, listed because it was asked about |
| **O6** | **Memex's `Request review on real change` caller** calls the lane at `@main3`, so the core change above does not reach it. Point it at a line that carries the skip, or drop its `schedule`. | 95 runs, 28 runner-min/day | **~28** |

## What this does not establish

- **Plugins PR runner-minutes are scaled from 140 of 308 runs.** Those were the earlier half of the
  window in listing order, not a random sample.
- **The combo saving depends on how stable a combo is within a day.** The 1,722 runner-min are runs on an
  already-verified `main` head. Whether the instance's module combo was identical on each of them was
  not read: no slot log was opened. The ledger re-verifies whenever it changed.
- **The merged-tree split.** The 2.96 runs per merged PR mix authored fix pushes (review findings) with
  merges of `main` after a stale verdict. The split was not measured, so O1's range is an order of
  magnitude, not a figure.
- **Queue wait and wall time** were not measured this time. Runner-minutes only.
- **Light workflows** are scaled from 10 to 40 sampled runs each.
