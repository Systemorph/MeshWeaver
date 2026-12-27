---
Name: The CD Ledger Records a Failure, Not a Cadence
Category: Architecture
Description: 109 of 109 automated "incomplete image set" alarms recorded a delivery that had not failed — the two windows in which a missing image set is the normal state, the pair tag that cannot be satisfied in steady state because MeshWeaver.Plugins merges faster than a publish takes, the registry fingerprint that separates an attempt from an absence, and the rebuild-cadence decision this deliberately does not make.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 9v4"/><path d="M12 17h.01"/><path d="M10.29 3.86 1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/></svg>
---

# The CD Ledger Records a Failure, Not a Cadence

`main-cd.yml`'s hourly reconciler files an issue when it finds main's HEAD without its deployment
image set:

> **CD: main `<sha>` has an incomplete image set**
>
> main's HEAD `<sha>` is missing part of its deployment image set in ACR, so every self-updating
> install stays on the previous image.

It had filed that issue **109 times** by 2026-09-18, at up to 15 a day. Every one of them was read,
by anybody who looked, as a delivery outage — that is what the words say, and the label is
`ci-failure`.

**Not one of the 109 recorded a delivery that had failed.**

This page is what the alarm was actually firing on, how that was measured, what changed, and the
one question it deliberately leaves open.

## The predicate, and why it is almost always false

`gate` asks `check-image-set.sh` whether main's HEAD has a complete set. That script answers about
four artifacts in ACR:

| Artifact | What it means |
|---|---|
| `memex-portal-ai:<core-short>` | the portal image an install pulls, as a linux amd64+arm64 index |
| `memex-migration:<core-short>` | the schema migration Job's image |
| `mw-plugin-test:<core-short>` | the tester every satellite resolves |
| `memex-portal-ai:<core-short>-p<plugins-short>` | the **pair tag** — provenance, not a thing anything pulls |

The first three are **deliverability**: an install that cannot find them stays on its old image.
The fourth is **provenance**: `promote` phase A stamps it to record which `MeshWeaver.Plugins`
commit the portal hosts were built from ([#2622](https://github.com/Systemorph/MeshWeaver/issues/2622)
— the hosts live in that repo, so a merge there changes what the image should contain while core's
HEAD does not move).

All four shared one exit code. So did the reconciler's verdict, and so did the alarm.

### Window 1 — the pair tag is unsatisfiable in steady state

`gate` resolves `MeshWeaver.Plugins` `main` **afresh on every tick** and demands the pair tag for
*that* commit. Measured per day over 2026-09-10…17, `MeshWeaver.Plugins` `main` takes
**25, 42, 39, 61, 48, 48, 18 and 43 pull-request merges** — a mean of 40 a day, so a mean interval
near 36 minutes and under 25 on the busiest day. A CD publish takes about **43 minutes**
(run `35282036886`: started 22:26:33Z, promote tags written 23:02:57Z, closed 23:06:50Z).

So on a normal day the ref moves at least once while a publish is running. The pair tag a run
writes names a plugins commit that has typically been superseded before `verify-images` reads it
back, and the next tick finds the pairing stale again. It is the shape the memory note *"a LIVE
CENSUS cannot measure PROGRESS — an arrival cancels a completion one-for-one"* describes; the
quietest day measured (18 merges, one per 80 minutes) is the one where a tick could occasionally
find it current.

That is the rate. The **observation** is stronger than the rate and does not depend on it: three
consecutive hourly ticks on one unchanged core commit each resolved a *different* plugins HEAD.

The registry records it plainly. Core commit `0dadacc` sat as main's HEAD for four hours on
2026-09-17 and was built **three times**:

| `3.0.0-ci.N` | written | pair tag | digest |
|---|---|---|---|
| `3.0.0-ci.8883` | 22:03:12Z | `0dadacc-pf23ce32` | `sha256:9bfa9888…` |
| `3.0.0-ci.8885` | 23:04:24Z | `0dadacc-pa89a016` | `sha256:597a7651…` |
| `3.0.0-ci.8886` | 00:05:29Z | `0dadacc-p27029a5` | `sha256:3251daeb…` |

Three issues ([#4667](https://github.com/Systemorph/MeshWeaver/issues/4667),
[#4669](https://github.com/Systemorph/MeshWeaver/issues/4669),
[#4670](https://github.com/Systemorph/MeshWeaver/issues/4670)), three "✅ Healed" closures, one
unchanged source tree, and the `0dadacc` tag moved twice — orphaning the two earlier images. That
is the very shape `main-cd.yml`'s own comment calls a defect under *ONE COMMIT, ONE IMAGE SET*
([#3376](https://github.com/Systemorph/MeshWeaver/issues/3376)).

Across the retained staging tags: **418 publishing builds over 340 distinct core commits** — 78
rebuilds of trees that already had a complete, deliverable set. That is a floor, not a total; a
staging tag can age out.

### The same cycle, measured live

The historical count says what happened. One full cycle was also watched as it ran, on
2026-09-18, which is the same mechanism with no archaeology in it:

| time (Z) | event |
|---|---|
| 02:38 | CD run #8892 publishes `3e7dc7f`. Every publishing job green, `Verify every image shipped` included. Pair tag `3e7dc7f-p752c379`. |
| 03:55 | `MeshWeaver.Plugins` `main` advances to `2648215`. |
| 04:33 | The tick demands `3e7dc7f-p2648215`, does not find it, files [#4678](https://github.com/Systemorph/MeshWeaver/issues/4678). |
| 05:01 | The heal writes `3e7dc7f-p2648215` and `3.0.0-ci.8895`. |
| 05:06 | #4678 self-closes — *"main's HEAD now has the complete image set … verified against ACR"*. |
| 05:30 | The next tick demands `3e7dc7f-pefb2449`, files [#4686](https://github.com/Systemorph/MeshWeaver/issues/4686). **24 minutes after the heal was confirmed.** |

That run's `gate` annotations name one artifact and one only:

```text
memex-portal-ai:3e7dc7f-pefb2449 could not be verified in ACR (az exit 3)
```

`3e7dc7f`, `memex-migration:3e7dc7f` and `mw-plugin-test:3e7dc7f` all resolved, both architectures,
in the same job — and `3e7dc7f-p752c379` and `3e7dc7f-p2648215` were both still in the registry at
05:30. Nothing was deleted; the heal wrote exactly the tag it was asked for; the question simply
changed underneath it.

### Window 2 — a publisher that has not been created yet

The other window has nothing to do with plugins. `gate`'s only wait condition was
`PENDING || (!GREEN && AGE_MIN < 120)` — it waits while CI is *running* and, the instant the
required check concludes green, treats a missing image set as unhealable. But at that instant
nothing has published, and nothing *can* have:

* GitHub takes minutes to CREATE the `workflow_run` delivery run after the required check
  concludes. Measured on `ecc544a`, 2026-09-17: check green **15:29:08Z**, CD run created
  **15:32:54Z** — 3 m 37 s. The scheduled tick decided at **15:30:05Z**, inside that gap, and filed
  [#4608](https://github.com/Systemorph/MeshWeaver/issues/4608).
* The build itself then takes ~43 more minutes.

The `INFLIGHT` probe that `#3376` added cannot cover this: it looks for runs that **already exist**,
and only ones with a **lower run id**. On `0dadacc` the scheduled run (`35276745073`, created
21:27:14Z) was created **34 seconds before** the genuine push-path delivery run (`35276798708`,
21:27:48Z) — newer id, later creation, invisible to the probe in both directions.

## What was measured

Every `ci-failure` issue titled *has an incomplete image set* — 109 of them, the complete
population — was resolved to its heal comment, to that run's `gate` job, and to that job's failure
**annotations**, which name the exact `repo:tag` the probe could not verify.

| What the annotations named | Issues |
|---|---|
| **Only** the pair tag — all three images present and multi-arch | **28** |
| The core sha tags too (i.e. HEAD had no set yet), pair tag included | **79** |
| The core sha tags only (pre-dating the pair check, 2026-08-30) | **2** |
| Unclassified / annotations unreadable | **0** |

For the 25 most recent of the 79, the CD runs on that head sha were then listed, excluding the run
that filed the issue and judging each by its state *at the moment of filing*:

| State when the alarm was filed | Count |
|---|---|
| **No CD run for that commit had ever been created** | **19** |
| The only prior run was a zero-job supersede cancellation | 3 |
| A run was mid-publish, newer than the tick, so the probe could not see it | 3 |
| A prior run had completed and failed to produce the set | **0** |

A zero-job cancellation is the one-pending-slot supersede rule; AGENTS.md says in as many words
that it *"cannot have torn a set or a seal"*.

So: 28 alarms over a complete, deliverable set; 81 over a set whose publisher had not run yet or
was still running. Zero over a failed delivery.

### What it was NOT

Two hypotheses were tested and refuted, because "something is deleting images" and "the heal does
not heal" are very different bugs and neither is this one.

* **Nothing deleted anything.** Both ACR purge tasks read `status: Disabled` live
  (`az acr task list --registry meshweaver`, 2026-09-18) — paused since 2026-09-12 under
  `Memex#219`, exactly as `.github/acr-retention/tasks.json` records. And the annotations name the
  pair tag, not a deleted image; the three sha tags resolved on every pair-only tick.
* **The heal healed.** Every reconcile run completed `Promote`, `Verify every image shipped`, the
  bake and the seal, and published a new `3.0.0-ci.N`. `Verify every image shipped` asserts the
  pair tag for the plugins sha **`gate` resolved at the start of that run** — which is the tag the
  run itself just wrote, so it is true by construction. The detector re-resolves the ref. Same
  script, same registry, same repositories, one parameter read at two different instants: verify
  cannot fail on it, and the detector cannot pass on it.

## What changed

**`check-image-set.sh` answers three things instead of two.**

```text
exit 0  complete, and paired with the plugins commit asked about
exit 1  an image of the set is missing or malformed, OR any read failed   → NOT DELIVERABLE
exit 2  every image present and good, pair tag CONFIRMED ABSENT (az 3)    → DELIVERABLE, HOSTS STALE
```

Two things make exit 2 safe to act on, and both were added after review caught them missing.

**Ordering**: a run that lost a leg **and** whose plugins HEAD moved exits 1, never 2 — exit 2
asserts the set is intact, and saying that over a torn set is the one failure the file exists to
prevent.

**Only a CONFIRMED absence counts.** Exit 2 *promises* that every deliverability image was verified,
and `gate` acts on that promise: complete, no ledger entry, refresh. A 503, a refused pull or an
expired credential establishes nothing about the tag, so treating it as "merely behind" would be
this same defect one layer down — an unreadable answer read as a benign one. Azure CLI exits **3**
for `ResourceNotFoundError` and 1 or 2 for everything else, so the discriminator is the code, never
the absence of an answer; anything but 3 stays RED, naming the failed read.

Both are non-zero, so `verify-images` and `release.yml`, which simply *run* the script, keep today's
behaviour exactly: a pair tag a run just wrote and cannot read back is still red there. Only `gate`
inspects the code.

**A stale host pairing publishes, silently — and only on a green HEAD.**
`gate` still rebuilds ([#2622](https://github.com/Systemorph/MeshWeaver/issues/2622) is unchanged)
but says what it is doing and writes nothing to the ledger, the discipline the batching path already
follows. The branch sits above the required-check guard, which is right for its neighbours —
`bake_only` ships no image, `rebuild` is an operator's explicit dispatch — and was a hole here: a
HEAD whose check settled **red** still has its old complete set, so `COMPLETE` is true and an
unguarded refresh would have built and shipped an untested tree. Not green ⇒ fall through to
`bake_only`, which builds nothing.

**The ledger requires evidence of an attempt, and evidence that nobody is mid-publish.** The
fingerprint is in the registry, not in the API: every publishing leg pushes `staging-<sha>-<run_id>`
**before** `promote` applies a single consumer-visible tag, and the probe reads **all three
publishing repositories** — the .NET legs run in parallel, so a run whose migration leg staged and
whose portal leg died before its push leaves no portal marker at all, which is exactly the torn set
the ledger exists to record. That is
[#1026](https://github.com/Systemorph/MeshWeaver/issues/1026)'s shape. Without a marker, the tick is
not repairing anything: it **is** the publisher, and it says so.

A marker is not evidence of failure while its run is still alive, though. The in-flight tie-break at
the top of `decide` filters to runs with a *lower* id on purpose — two runs deciding at once would
otherwise both defer and neither would publish — so a **newer** run can be mid-publish right here
(on `0dadacc` the scheduled run was created 34 s *before* the genuine delivery run; 3 of the 25
issues measured were that). The ledger therefore asks a second question the tie-break deliberately
does not: is **any** run of this workflow live on this sha, other than me? It decides only whether to
WRITE, never whether to publish, so it cannot re-create the mutual deferral the id filter prevents.

It is a positive, clock-free condition throughout. No grace period, no retry, no widened bound — a
delivery that has not started is a different fact from a delivery that failed, and the probes ask
which. Both **fail towards the alarm**: an unreadable registry answers "attempted", an unanswered
run probe answers "nobody else is publishing", because one extra comment costs less than a missed
delivery hole — and each says which, so a reader is never guessing.

### The question that could not see the publisher

The alarm came back. From 2026-12-20 20:30Z to 2026-12-27 20:30Z the reconciler wrote **12** heal
attempts: 10 opened an *incomplete image set* issue, and 2 were added to an issue another failure had
opened.

| State of the commit when the alarm was raised | Count |
|---|---|
| Another run was **building or promoting** that very commit, and finished it 2 to 15 minutes later | **12** |
| Another run was only queued | 0 |
| Nobody was on it: a real gap | **0** |

In 10 of the 12 the run that raised the alarm then built and promoted a second complete set for the same
commit. In the other 2 the check in [Set Numbers Follow Commit Order](../SetNumbersFollowCommitOrder)
stopped it.

The rule above was right and its question was wrong. Both probes asked GitHub for
`actions/runs?head_sha=<commit>`, which misses the publisher in two ways:

* **A run's `head_sha` is not the commit it delivers.** It is the tip of the line when the run was
  created. The gate chooses the commit later, and since the reconcile delivers the newest *green* commit
  that is often an older one. On 2026-12-27 run 17194 was building `9a723ed` with head `05b78c6`.
* **The listing holds every workflow's runs, newest first.** The probe read one page of 30 or 60. A
  commit of main collects more than a hundred runs within the hour, so even a publisher with the right
  head was off the page (`fbfa22c`, 2026-12-26).

The same question sat in `delivery-verdict` and in `handoff`, so a blind probe also created work. On
2026-12-27 at 19:54:45Z the push run of `9a723ed` did not see that 17194 was building its commit. It
decided to publish, was refused its number, and dispatched a fresh run. That run was 17196: it raised
the alarm and built the set a second time.

`cd-live-publisher.py` now answers all three. It lists the runs of `main-cd` alone and judges each
unfinished one by its jobs. The first job of a publication carries the commit in its name, so the answer
no longer depends on `head_sha`:

| The other run | Stand down for it (`defer_to`) | It counts as a publisher (`live`) |
|---|---|---|
| publishes this commit, or a later state that contains it | yes | yes |
| has not decided, its head is this commit, and it is **older** | yes | yes |
| has not decided, its head is this commit, and it is **newer** | no: two undecided runs must not both stand down | yes |
| its gate declined or failed, or its promotion ended without success | no | no |
| builds a commit that does not contain this one | no | no |
| its gate started more than two hours ago | no | no |

A promotion ends about 20 minutes after its gate starts, so two hours is not a normal wait. A requested
`rebuild` never stands down, but it no longer writes an alarm while another run is on the commit. An
unreadable run list still publishes and still writes to the ledger.

One delay is accepted: when an image build fails, the run counts as a publisher until its promotion job
is skipped. That run turns red by itself, and the next tick finds the gap.

### What this costs

The attempt budget now starts one tick later. A first, ledger-free publish that dies leaves the
staging tags that make the *next* tick open the issue and count attempt 1 — four builds instead of
three before `cd-unhealed`, for a commit that genuinely cannot build. The run that dies is still a
`CD failed on main` alert in its own right, from the `verdict` job, which this does not touch.

## The controls

Both live in the existing harnesses, which **extract** the real step and the real script rather than
restating them.

`test-check-image-set.py` — a *confirmed absent* pair tag alone is exit 2 and a `::notice::`; an
**unreadable** pair read (503, refused) is exit 1 and an `::error::`; a missing image outranks a
stale pair; and a complete correctly-paired set is still exit 0 (the inert control, so "exit 2"
cannot pass by being answered unconditionally).

`test-cd-steps.py` — the `decide` step's cases assert what it **asked GitHub to do**, read from the
recorded `gh` calls, because a decision that prints nothing alarming and still calls
`gh issue create` is precisely the defect and is invisible in stdout. A host-stale set publishes and
files nothing; the same set on a **red** required check publishes *nothing at all*; a green commit
with no staged layers publishes and files nothing; a **newer live run** on the sha suppresses the
ledger entry without touching the publish decision; and three mutation controls pin the other
direction — `ATTEMPTED=true` with no live run still opens the issue and still records attempt 1/3,
an empty probe still fails towards the ledger, and a settled-red check is still reported.

`test-cd-steps.py` also **executes the registry probe itself**, against a stub `az` that models
`acr repository show-tags` per repository. Without that the probe's `--query`, its repository list
and its three branches would be covered by nothing — every `decide` case hands `ATTEMPTED` in as an
environment value, so a malformed query would pass all of them while the production probe answered
wrongly every hour. The cases: nothing staged anywhere ⇒ `false`; a marker in **each** of the three
repositories *alone* ⇒ `true`; a marker for a *different* commit ⇒ `false` (the prefix filter is the
step's own, run through real jmespath); one unreadable repository ⇒ `true`, with a warning naming
it.

Run against the pre-fix tree: two of the script cases and three of the `decide` cases fail there,
including the one that shows the old step calling `gh issue create` with the body *"every
self-updating install stays on the previous image"* for a commit no publisher had touched.

## The decision that is still open

> **Decided: option 2.** MeshWeaver.Plugins' `portal-image-rebuild.yml` dispatches core's `main-cd`
> with `rebuild: true` for a host-relevant push, and core no longer mints or probes the pair tag, so
> a Plugins merge no longer rebuilds the portal by itself. See
> [Platform and Module Deploy → The pair tag, retired](../PlatformAndModuleDeploy).
> The rest of this section is the record of the options as they stood.

### Rebuild only on the image's own inputs

The standing rule is policy [`image-rebuild-own-inputs`](../PolicyNotProse): an image is rebuilt only
when one of its own inputs changed. Two classifiers decide it, one per repository, each owning only
the layout it can see:

| side | classifier | what it decides |
|---|---|---|
| MeshWeaver.Plugins (the hosts) | `scripts/portal-image-relevance.py`, run by `portal-image-rebuild.yml` | evaluates every host project's `Compile`/`Content`/`EmbeddedResource` includes, the control image's linked `Hosting/*/Source/*.cs` included, and dispatches `main-cd` with `rebuild: true` only when a changed path matches one |
| core | `.github/scripts/core-image-relevance.py`, run by `main-cd`'s `relevance` step | skips a core commit whose every changed path since the newest published set is a test, agent configuration, repository-root prose or a standalone client |

Both fail open: an empty, unreadable or possibly-truncated change list rebuilds. The core
classifier treats a compare at GitHub's 300-file cap as possibly truncated, and lists the previous
name of a renamed file, so a file moved out of `src/` still counts as a `src/` change. `.github/`
stays an input, because `main-cd` reads its scripts while it builds and bakes.

#### Which set delivers a commit that was not built

A commit the core classifier skips has no image set of its own, by design. Something still has to
say which set delivers it, and every part of `main-cd` must give the same answer. The `gate` job's
`delivered_by` step decides it once and exposes two outputs, `delivered` and `delivered_by`:

| the commit | `delivered_by` | `delivered` |
|---|---|---|
| has its own complete set in the registry | the commit itself | `true` |
| changed no image input since the newest published set, and that set is complete (`check-image-set.sh`) | the newest published set | `true` |
| changed no image input, but the newest published set is torn | empty | `false` |
| changed an image input, or the classifier could not decide (fail-open), and has no set of its own | empty | `false` |

Three consumers read these outputs. They do not read `complete`, which only describes the
commit's own set:

- `decide` skips the build only when `delivered` is `true`. On both paths, a commit whose newest
  set is torn is therefore built (a heal), not skipped onto a set nobody can pull. A requested
  `rebuild` is never skipped this way.
- `delivery-verdict` raises the stuck-delivery alarm when `delivered` is anything but `true` on a
  green reconcile that published nothing. A green commit that changed an image input and has no
  images still goes red, as before. An empty value also goes red.
- `handoff` owes no publisher to a HEAD that is already delivered, so it no longer dispatches a
  reconcile for a test-only HEAD.

The registry probe for the commit's own set (`acr`) is not run when the classifier has positively
found that nothing since the newest published set is an image input. That commit was never built,
so the probe could only print one `could not be verified` error per repository, on a run that was
right not to build.

This is the fix for MeshWeaver#8066. Before it, only `decide` applied the rule. On `ed888fd`, a merge that
changed one file under `test/`, the push run correctly built nothing (`Newest published set:
ecf71b4; image-relevant changes since: false`). Its `handoff` then dispatched a reconcile. That
reconcile, and every one after it, also declined correctly, and then `delivery-verdict` failed with
*"GREEN and has an INCOMPLETE image set … nobody is publishing it"*. Four CD runs failed and alerted
about images that were correctly never built.

The defect had been there since the reconcile skip was added. It showed only when a test-only merge
stayed main's tip through a reconcile tick. The one earlier test-only tip in the 40 merges before
`ed888fd`, `4626bcd`, was superseded within minutes by a merge that changed an image input. The
step's cases in `.github/scripts/test-cd-steps.py` cover every row of the table, plus the verdict
and handoff readings. Run against the previous verdict and handoff steps, the cases for this
incident fail.

Measured over the Plugins lane's last 60 pushes (2026-10-08 17:28Z to 2026-10-09 18:53Z): 22
dispatched a rebuild and 38 did not. Every one of the 22 named a host input. For example, run
`37976049420` reported `REBUILD: 5 of 6 changed path(s) can reach the published image, first:
Hosting/InstanceAction/Source/InstanceActionPlan.cs`, a file the control image compiles through
`MeshWeaver.Fleet.Control`'s `SourceFolders.props`. Before this, every Plugins merge minted a
rebuild through the pair tag.

### Historical: the options as they stood before the decision

*Everything below this heading describes the state before the decision above, and none of it is
current. It is kept because the measurements are the evidence for the decision.*

At the time, the alarm fix did not stop the rebuild loop, and stopping it needed a decision. That
decision was tracked on [#4688](https://github.com/Systemorph/MeshWeaver/issues/4688), which carries
the same three options and the measurements below.

The reconciler then rebuilt the portal image whenever `MeshWeaver.Plugins` `main` has moved —
so, at a mean 40 merges a day against an hourly tick, up to 24 full multi-arch builds a day, each
publishing a `3.0.0-ci.N` and each a publication event the fleet rolls on. The measured sample of
plugins merges driving those rebuilds is dominated by commits that cannot change the portal image
at all: lock regeneration, i18n mirror syncs, doc and CI changes, `Merge main into <branch> — only
generated manifest.lock files conflicted`.

Core's own side of the same decision then had a relevance filter: `gate`'s `relevance` step skipped
a build when every changed path since the newest published set was image-irrelevant. The plugins
side had **none**, and the core filter could not supply it. When only plugins moved, core HEAD *was*
the newest published set, the compare was empty, and `relevant` stayed `true`.

There were three ways out, none of them free:

1. **A plugins-side relevance filter in core** — compare the published image's plugins provenance
   (recoverable from its own pair tag) against plugins HEAD, and rebuild only when a changed path
   can enter the image. Same shape as the core filter, same fail-open discipline. It encodes another
   repository's layout in this one, which nothing here compiles or checks.
2. **The producer moves to the repo that knows** — `MeshWeaver.Plugins`' own lane dispatches core's
   `main-cd` with `rebuild: true` (the operator door that already exists, documented for exactly
   this case) when a merge touches host paths, and the pair tag leaves the reconciler's publish
   trigger entirely. Architecturally the right owner; it is a cross-repo change, and per AGENTS.md
   the half that removes the automatic producer must land **last**.
3. **Move the host refresh to the daily cadence.** The maintainer's 2026-09-12 directive for how
   this fleet reacts to an upstream repo moving is *"do not recompile and run all tests on every
   platform build; the full run happens once a day"*. Applying it here is an analogy, not a quote.

Whichever is chosen, the alarm is no longer the thing that has to be silenced to choose it.

## No link to the stale portals

The issue body claims every self-updating install stays on the previous image. Measured on the
control instance on 2026-09-18, the fleet is behind for reasons this
defect neither causes nor would fix:

* **The public instance** runs `3.0.0-ci.8411` (built 2026-09-12). Its own `Admin/UpdatePolicy` reads
  *"updates are disabled on this install (Admin/UpdatePolicy = None); the registry was not listed"*,
  with a `heldTag` of `3.0.0-ci.8339` held since 2026-09-11 over ~25 modules unloadable on that
  framework identity. **Self-update is off**; a fresher image would not move it.
* **An SME client instance** runs `3.0.0-ci.8080` behind a deliberate pin that its record calls *"a FLOOR and the
  anchor the ACR retention lock protects"*.
* **The build instance** runs `3.0.0-ci.8411` behind its provisioning pin, and its record notes the self-updater
  cannot check for updates on an instance pulling from `cr.meshweaver.cloud`
  ([#4093](https://github.com/Systemorph/MeshWeaver/issues/4093)).
* **The control instance** runs `3.0.0-ci.8844`, 13 tags behind the newest.

If anything, the loop has been *over*-supplying images. What holds the portals is update policy and
pins, and those are operational decisions, not this lane.

**What is NOT established here**, said plainly: only the public instance's instance-side
`Admin/UpdatePolicy` was read directly. The SME client instance and the build instance have no MCP endpoint in reach, so their
records' `updatePolicy: Continuous` is *intent* — and both records warn in as many words that the
field alone changes nothing the instance does, because the operative setting is the instance's own
node. The enterprise client's instance reads `notScraped: true` with an empty replica list, so its live state is unknown
rather than empty. None of that changes the finding — a fresher image cannot move an install that is
not rolling — but it is three instances taken from their records rather than from themselves.

## See also

- [The Image Tag Contract](/Doc/Architecture/ImageTagContract) — which tags the promotion publishes, and the one that
  had no producer at all
- [Image Pair Skew](/Doc/Architecture/ImagePairSkew) — the same core/plugins pairing seen from the other end: each
  half green, the pair never run
- [Pinned Image Retention](/Doc/Architecture/PinnedImageRetention) — the paused purge tasks, and why republishing
  frequency destroys a pin rather than protecting it
- [Reading CI Signals](/Doc/Architecture/ReadingCiSignals) — how a green wall and a zero-job cancellation are read
- [Continuous Delivery Contract](/Doc/Architecture/ContinuousDeliveryContract) — what a sealed, delivered set is
