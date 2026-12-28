---
Name: What a Green Build Costs a Synced Space
Category: Architecture
Description: A green build of a repository fans out to every Space that syncs it, and for two years exactly one field decided whether a delivery was free or a full clone. That field is deliberately frozen whenever an import does not fully converge, so a source that could not converge paid the full fetch on every delivery at the source repository's CI cadence. The fix is a second, weaker pointer — and the reason it needs a FINAL verdict rather than merely a recorded one.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3v6"/><path d="M12 15v6"/><circle cx="12" cy="12" r="3"/><path d="M4.2 6.6l2.8 2.2"/><path d="M17 15.2l2.8 2.2"/><path d="M4.2 17.4l2.8-2.2"/><path d="M17 8.8l2.8-2.2"/></svg>
---

# What a Green Build Costs a Synced Space

[GitHub Sync](/Doc/Architecture/GitHubSync) keeps a Space current **without polling**: a green
build of the repository is a webhook delivery, and the delivery imports. That page describes the
feature. This page describes what one delivery **costs**, and the one field that decides it.

The short version:

> A delivery was free only when the source's `lastSyncCommitSha` already equalled the built commit.
> That field is held back — on purpose — whenever an import does not fully converge. So the
> cheapness gate and the convergence guard were **the same field**, and a source that could never
> converge was the source that re-cloned its repository most often.
>
> §7 is the fix: a **second, weaker pointer** — *we have already looked at exactly these bytes* —
> that never touches the conservative baseline. Its whole difficulty is that today's
> re-clone-per-delivery is *also* the retry loop for transient failures, so the new skip has to
> distinguish a verdict re-running cannot change from one that might.

## 1. What actually fires — content CI, not merely something green

`GitHubWebhookProcessor` acts on a `workflow_run` delivery only when the run's conclusion is
`success`, its `head_branch` is the repository's default branch, its trigger is in the
publish-signal allow-list (`push`, `repository_dispatch`, `schedule`, `workflow_dispatch`), **and
its workflow file is the repository's content CI**. The repository-level convention is
`.github/workflows/ci.yml`; core's established exception is `.github/workflows/dotnet-test.yml`.
A run triggered *by another workflow* (`event: workflow_run`) is not a publish signal, and neither
is a green workflow at any other path. Every accepted delivery rewrites
`Admin/_Build/{owner}.{repo}` ([`BuildCompletion`](/Doc/Architecture/SyncRefContract)) and then fans
out to every sync source of that repository.

**Before #3978, trigger and branch were the whole decision.** One merge was not one delivery.
Measured on `Systemorph/MeshWeaver` for the 24 h ending
2026-09-10T17:35Z — 254 green publish-signal runs on `main`:

| Workflow | Trigger | Runs |
|---|---|---:|
| Prod synthetic probe | `schedule` | 87 |
| Chart Gate | `push` | 47 |
| Hosting Operator | `push` | 47 |
| MeshWeaver Build and Test | `push` | 46 |
| Continuous Delivery (main) | `schedule` | 19 |
| Arm credential / Shared rule blocks / Pinned image digests / Lock pinned image digests / Homebrew | `schedule`, `push` | 8 |

`Admin/_Build/Systemorph.MeshWeaver` on the public instance read **version 4778** at
2026-09-10T17:21Z, first written 2026-08-06T07:38:37Z — **4,775 recorded deliveries in 35 days**,
256 of them in the last 24 h (10.7/h, one every 5.6 minutes). The version series matches the run
census above, which is what makes the model checkable rather than inferred.

That old decision had two consequences:

- **Three workflows go green on the same commit**, so a single merge produces roughly three
  deliveries carrying the *same* `head_sha`.
- **A third of the deliveries were a cron, and it builds nothing.** `Prod synthetic probe`
  (`.github/workflows/prod-synthetic-probe.yml`) is `cron: "*/15 * * * *"` — it makes HTTP requests
  to the live portals and asserts on the answers. It produces no artefact and touches no tree. But
  it is a `schedule` run that goes green on the default branch, so the old decision called it a
  publish signal. Its `head_sha` is whatever `main`'s tip happens to be — unchanged between merges.

For a healthy source those extra deliveries looked harmless, and the old allow-list said so
explicitly (`PublishSignalTriggers`):

> **Widening this cannot cause churn.** A sync source already sitting on the built sha is skipped by
> `SkipReason` ("already at this commit"), so a scheduled or dispatched re-verification of an
> unchanged default branch triggers no import at all.

Section 4 shows why that claim was false for the sources where cost mattered. More importantly,
#3978 showed the correctness failure: `Auto-update green armed PRs` wrote more than twenty build
completions for a Reinsurance commit whose real content CI was red. A green Chart Gate could do the
same on core. The fix keys the signal on the workflow path, so probes, deploys and PR updaters can no
longer authorize an import at all. The trigger list is deliberately unchanged: dropping `schedule`
or `repository_dispatch` would also remove genuine content-CI verdicts. Section 4 is about the
accepted deliveries for which the cheapness claim was still false, and §7 is #3945's independent
fix for that cost.

## 2. The one gate that makes a delivery free

`GitHubWebhookProcessor.SkipReason` is the complete list of reasons a source that *targets* the
built repository is nevertheless left alone:

| Skip reason | Meaning |
|---|---|
| `config content could not be read` | the `_GitSync` node's content did not deserialize |
| `direction is ExportOnly` | the source refuses imports |
| `branch 'X' != built branch 'Y'` | the build is not on the branch this source tracks |
| **`already at this commit`** | **`lastSyncCommitSha == headSha`** |
| **`already attempted at this commit with a final verdict`** | **`lastAttemptedCommitSha == headSha` AND `lastAttemptWasFinal` AND `lastAttemptedConfigFingerprint` matches the source's current configuration** (§7) |
| **`already declined at this commit under the condition that still holds`** | the same commit and configuration, and `lastAttemptDeclinedUnder` equals the decline condition recomputed now (§7, "A decline waits for what blocks it") |
| `package … retired by feature flag '…'` | a feature flag declared off names this Space's package ([GitHub Sync](/Doc/Architecture/GitHubSync), "A retired package is not synced") |

Only the last two are a *work* saving. Until the second one existed the saving was keyed on exactly
one field, so deliveries two and three of a merge, and every cron tick until the next merge, were
free **iff** the first delivery advanced `lastSyncCommitSha` to that commit — and §4 is why, for
some sources, it never did.

## 3. What a non-skipped delivery costs

`GitHubSyncService.FetchAndImport` runs in this order:

```text
repoClient.Fetch(repoUrl, commitish, subdirectory, token)   ← git init + fetch --depth 1 + checkout
      ↓                                                       into a fresh temp dir, then read the
ParseSnapshot(snapshot, …)                                    whole worktree into RepoFiles
      ↓                                                     ← every file materialised as a MeshNode
repoClient.GetChangedPaths(baseSha …)                       ← the git diff — only now
      ↓
StaticRepoImporter.ImportSource(…, changedNodePaths)        ← the diff scopes THIS
```

🚨 **The git-diff scope is a WRITE scope, never a fetch scope.** It exists to stop a routine push
re-materialising a whole partition into the live compiler (the public instance's loop of 2026-07-23), and
it does that. It does not, and cannot, avoid the transfer: the diff is computed against
`snapshot.CommitSha`, which only exists once the snapshot has been fetched. So **fetch + parse is
the floor cost of any delivery that is not skipped** — and for a source with no `subdirectory`, that
is the entire repository, every time.

`IGitHubRepoClient` in production is `GitProtocolRepoClient`, so this is a real clone over the git
protocol into a unique temp directory, not a REST tree walk:

```text
git init -q
git fetch -q --depth 1 origin {commitish}
git checkout -q --detach FETCH_HEAD
ReadWorktree(tmp, prefix, pathFilter)          ← the subdirectory is applied HERE
```

🚨 **A `subdirectory` scopes what is PARSED, never what is TRANSFERRED.** There is no
sparse-checkout and no partial-clone filter: the shallow pack is one exchange for the whole tree, and
the prefix is a filter over the worktree afterwards (`GitProtocolRepoClient.Fetch`, "*the git
protocol transfers the (shallow) pack in one exchange, so the filter is applied while reading the
worktree*"). A source watching a four-file subdirectory therefore clones the entire repository on
every non-skipped delivery, exactly like a source watching the root. What the subdirectory does save
is the parse and the write fan-out — which is why a source with **no** subdirectory on a large repo
is the expensive shape: every file in the repository becomes a `MeshNode` in memory.

## 4. 🚨 The freeze: three ways `lastSyncCommitSha` stops advancing

`GitHubSyncService.MayAdvanceBaseline` is the whole decision, and it is **correct**:

```csharp
result.Preserved == 0
  && result.Failed == 0
  && !string.Equals(result.Outcome, "Failed", StringComparison.OrdinalIgnoreCase)
```

Each clause is there because advancing past it lost data or lost content:

| Clause | Why it holds the baseline |
|---|---|
| `Preserved > 0` | a two-way import kept server-newer nodes, so the mesh is AHEAD of the repo. Advancing makes the next diff overwrite the very edits two-way just protected (#675 / #677). |
| `Failed > 0` | some node did not land. Advancing makes the miss PERMANENT — every later delivery answers `already at this commit` while the node is still absent (#2229 item C). |
| `Outcome == "Failed"` | the whole import failed and carries no per-file tally to read. |

Now put that beside section 2. **The gate that makes a delivery free and the guard that protects
un-landed content are reading the same field**, so holding the field for the second reason
necessarily disarms the first:

> A source whose import does not fully converge pays a **full fetch + parse on every accepted
> content-CI delivery**, for as long as it does not converge — and the rate is the repository's
> content-CI cadence, not anything about the source.

🚨 **None of the three clauses may be relaxed** — each is an incident, and the failure mode of
relaxing one is silent data loss or silently-missing content, not a slow sync. The field stays
exactly as conservative as it is; §7 adds a *different* field for the *different* question.

Before these fixes, the allow-list's stated invariant — *"a sync source already sitting on the
built sha is skipped … so a scheduled re-verification triggers no import at all"* — held for every
source that converged and **for no source that did not**. The 15-minute core probe was therefore a
full clone for a non-converging source 87 times in the measured 24 h. After #3978 that probe is not a
delivery at all: only `.github/workflows/dotnet-test.yml` can create core's build record. For a
repeated verdict from the actual content CI, §7's separate attempt pointer makes the unchanged
commit free without weakening any baseline clause.

None of the three freeze conditions resolves by itself:

- a **preserved** node stays preserved until someone commits it back or discards it;
- a node **failed** on a content rule fails identically on the same bytes for ever;
- an import that failed outright fails again until its cause is fixed.

> ⚠️ **`MayAdvanceBaseline` and `StaticRepoImportResult.Converged` are not the same predicate**, and
> the difference is `PruneRefused`. A run whose source listing came back truncated (#3589 / #3614)
> is *not* `Converged` — the marker refuses to record it as such — but `MayAdvanceBaseline` does not
> read that field, so such a run **does** advance `lastSyncCommitSha` and the source is skipped by
> §2's first arm on every later delivery of that commit. That is pre-existing behaviour, deliberately
> untouched here: closing it would make a source pay *more* clones, which is the opposite of this
> page's subject. It is noted because a reader comparing the two predicates will otherwise assume
> one of them is a typo.

### Reading it off a live portal, read-only

**The discriminator is `lastSyncedAt` far behind `lastSyncAttemptAt` with an outcome of
`Imported`.** That pair says: a sync ran, it reported that it imported, and it still did not
reconcile — which is `MayAdvanceBaseline` returning false, which holds `lastSyncCommitSha` too.

> ⚠️ **Two things that look like this and are not.** A frozen `lastSyncedAt` beside outcome
> `Skipped` is the sanctioned no-op (#677) — see *The four facts* in
> [GitHub Sync](/Doc/Architecture/GitHubSync). And a `lastSyncCommitSha` a few hours behind the
> branch tip is normal: the webhook imports **at the commit the build proved**, not at the tip, so
> the recorded sha is the last delivered green commit, not `HEAD`.

Measured across all 67 readable `_GitSync` nodes on the public instance (search returned 67,
`truncated:false`; 67 read, 0 unreadable), 2026-09-10T17:30–17:39Z:

| Source | Repo / subdir | `lastSyncedAt` | `lastSyncAttemptAt` | Outcome | Gap |
|---|---|---|---|---|---|
| `Essentials/_GitSync` | Plugins / `Essentials` | 2026-08-10T07:23:48Z | 2026-09-10T16:10:01Z | `Imported` | **31 d** |
| `Deployments/_GitSync` | Memex / `mesh/Deployments` | 2026-09-09T01:10:46Z | 2026-09-10T15:27:00Z | `Imported` | 1 d 14 h |

`Essentials` sits on `lastSyncCommitSha: 709e7307…`, **436 commits behind** the repository's head,
with at least 11 unimported files under `Essentials/`. It is the **only** one of the 34 sources on
that repository off the shared baseline: its 33 siblings — `Store`, `Publish`, `Hosting`, `Chess`,
`BusinessRules`, … — all carried `f4570459…` with `lastSyncedAt` **equal to** `lastSyncAttemptAt`.
Same repository, same webhook, same schedule; the difference is convergence.

🚨 **Both are on the `Preserved > 0` arm, and it is worth naming HOW that is known**, because it is
the arm §7's skip turns on. Read again 2026-09-10T19:41Z, `Essentials/_GitSync` was at version 378
with `lastSyncAttemptAt` **30 minutes old** and `lastSyncOutcome: Imported` — and `Imported` means
`Failed == 0` and the outcome is not `Failed`, so of `MayAdvanceBaseline`'s three clauses only
`Preserved > 0` can be holding the baseline. By elimination, on live data. Note that it does **not**
carry `twoWay`, so its preservation is the *bidirectional prune* protecting server-side additions
(#604), not two-way overwrite protection — two different mechanisms feeding the same counter.

`Deployments/_GitSync` is the only source in the set carrying `twoWay: true`, i.e. the
kept-not-overwritten half of the same arm — and the **independent** node of the same path on
the control instance reads
`lastSyncedAt: 2026-08-19T20:06:37Z` against a `lastSyncAttemptAt` of 2026-09-10T15:27:00Z: **22
days** of attempts that never reconciled. (The two portals hold two independent nodes here, not a
replica and its lag — read both before concluding anything about either.)

### The check

1. `get @{Space}/_GitSync` and compare `lastSyncedAt` against `lastSyncAttemptAt`. Equal (or within
   the same run) ⇒ converging, nothing to see. A gap of days with outcome `Imported` ⇒ frozen.
2. Only then is the sha worth looking at — it tells you how much the freeze has cost:

```bash
gh api "repos/<owner>/<repo>/compare/<lastSyncCommitSha>...main" \
  --jq '{ahead:.ahead_by, behind:.behind_by, files:(.files|length)}'
```

`behind_by: 0` confirms the recorded sha is still an ancestor (nothing was force-pushed away);
`ahead_by` is how many commits of deliveries the source has been paying for without converging.

Since §7 there is a third pair of fields to read, and for a settled source they are the ones that
explain the frozen dates: `lastAttemptedCommitSha` (what the last attempt *looked at*) and
`lastAttemptWasFinal` (whether looking again could change anything). The settings tab renders the
second as *"this commit has a final verdict — a new commit or an edit of this source re-attempts"*,
so a reader is not left to infer a stopped webhook from a stopped clock.

## 5. What the content-addressed marker does and does not close

[The import marker](/Doc/Architecture/ImportMarkerRecordsConvergence) narrows this a long way. When
a pass refuses nodes and **every** refusal is a verdict about the content, the importer records
`ImportedWithContentErrors`, stamps the fingerprint marker `Failed`, and the next pass at the same
fingerprint short-circuits to `Skipped` — which carries `Failed == 0`, so the baseline finally
advances and section 2's gate re-arms. That turns "every delivery" into "twice per new commit".

Two limits are worth stating exactly:

- **It engages after the fetch.** The marker id *is* the fingerprint of the parsed source, so the
  repository has already been cloned and parsed by the time the short-circuit is reachable. The
  saving is the write fan-out and the NodeType recompiles, not the transfer.
- **It needs the pass to be ALL-deterministic.** `IsContentVerdict` is a deliberately short
  allow-list — `InvalidPath`, `InvalidNodeType`, `ValidationFailed`, `Unauthorized` — and everything
  else, including every unclassified infrastructure fault (`Unknown`: "Persistence read failed…",
  "Inner CreateNode faulted…"), stays retryable, because getting *that* backwards freezes a healthy
  partition out of the mesh (#3101). One `Unknown` among four hundred content verdicts keeps the
  outcome `ImportedWithErrors`, keeps the marker `Warning`, and keeps the partition re-importing on
  every delivery.

## 6. The worst case is a misconfigured source

A `_GitSync` is Space-scoped: its repository (or its `subdirectory`) is expected to hold that
Space's **content tree**. Point one at a repository whose tree is *code* — a framework repo with no
`subdirectory`, say — and the import can never come out clean:

- a `samples/**` tree of sample partitions imports as nodes *under* the Space, and a partition-owning
  type refused there answers `A 'Space' owns its partition, so it must be top-level` (`InvalidPath`);
- content whose `$type` no registry resolves is refused by `ContentDiscriminatorValidator`
  (`ValidationFailed`);
- a file that maps to neither a NodeType nor content is refused as a bare node (`ValidationFailed`).

Every one of those refusals is permanent, so the source never converges, so — by section 4 — it pays
the full clone on **every** delivery of that repository, for ever. `Systemorph/Memex#237` is the
live instance: a `MeshWeaver/_GitSync` on the public instance pointing at
`https://github.com/Systemorph/MeshWeaver` with no subdirectory, 389 refused nodes per pass.

**The fix for that shape is the configuration, not the engine**: give the source a `subdirectory`
that really is a content tree, or delete the source. The engine's own share of the problem was the
one section 4 states — that the cheapness gate had no way to say *"we have already looked at exactly
these bytes for this source"* independently of *"the mesh is known to hold this commit"*. §7 is that
sentence, given a field. It makes a misconfigured source cost **one** clone per new commit instead
of one per delivery; it does not make the source correct, and the configuration is still the fix.

## 7. The fix: two questions, two fields

The engine had one field answering two questions that must be allowed to diverge:

| Question | Who asks it | Field |
|---|---|---|
| *Is the mesh known to hold this commit's content?* | the two-way conflict guard, the diff base, the "up to date?" display | `lastSyncCommitSha` — **unchanged**, still held by `MayAdvanceBaseline` |
| *Have we already looked at exactly these bytes?* | the webhook's cheapness gate | `lastAttemptedCommitSha` + `lastAttemptWasFinal` — **new** |

`RecordSyncResult` writes the new pair on **every import conclusion**, in the same `stream.Update`
patch as the recency stamp. `SkipReason` gains a fifth arm that fires only when *both* halves agree
with the built commit. Nothing else moved: the baseline stays as conservative as #675 / #677 /
#2229 item C need it to be, the next NEW commit still brings the source a full unscoped import, and
the GUI's own **Update to latest** never consults `SkipReason` at all.

### 🚨 Why "already attempted" is not enough on its own

**Today's re-clone-per-delivery is also, accidentally, the retry loop** for exactly the failures the
importer refuses to call final. `IsContentVerdict` is a short allow-list on purpose — `InvalidPath`,
`InvalidNodeType`, `ValidationFailed`, `Unauthorized` — and everything else stays retryable, because
getting *that* backwards freezes a healthy partition out of the mesh (#3101). A store that was
briefly unreachable comes back as `Unknown` ("Persistence read failed…", "Inner CreateNode
faulted…"); the next delivery is the only thing that retries it, and on a quiet repository the next
commit is never.

So a skip keyed on the sha alone would trade one bug for a worse one. The second half is
`StaticRepoImportResult.VerdictIsFinal` — *would running again change the answer?* — which is a
different question from `Converged` (*is the partition now equal to the source?*):

| Outcome shape | `Converged` | `VerdictIsFinal` | Next delivery at the same commit |
|---|---|---|---|
| clean `Imported` | ✅ | ✅ | skipped by §2's **first** arm (the baseline advanced) |
| `Preserved > 0`, nothing failed | ❌ | ✅ | **skipped by the new arm** — the same bytes meet the same server-newer nodes |
| `ImportedWithContentErrors` (every failure a content verdict) | ❌ | ✅ | **skipped by the new arm** — the same bytes break the same rules |
| `ImportedWithErrors` (one or more retryable failures) | ❌ | ❌ | **attempted** — a store blip may not recur |
| outcome `Failed` (the whole import faulted) | ❌ | ❌ | **attempted** — no per-file tally to classify, and unknown means retryable |
| `PruneRefused` (truncated listing) | ❌ | ❌ | attempted — though §4's aside notes the baseline advanced anyway |

`Preserved > 0` is the row that matters most in practice: it is the arm both measured live sources
sit on, and the one the import marker (§5) does nothing for. The preserve decision is taken against
`lastSyncedAt`, which no re-import moves — so a preserved node is preserved identically on every
pass until a person commits it back or discards it.

### What clears the licence

The pair is **written, never merged** — an older value must not survive a conclusion that set none,
or a skip would be licensed for an attempt that never happened. Three things clear it:

- **an export / commit-back**, because it advances the conflict horizon, which is what decides
  *which* live nodes an import preserves — so any earlier "final at commit X" is stale;
- **a hold** (the sealed-publication gate), because no attempt ran, and a seal arriving later is the
  archetype of a condition that clears without the commit moving;
- **a new commit**, trivially — the recorded sha stops matching;
- **an edit of the source** (#4499) — repository, branch, subdirectory, ignore patterns, direction
  or the two-way switch. The licence carries `lastAttemptedConfigFingerprint`, the configuration
  the attempt read under, and a mismatch licenses nothing (next subsection).

🚨 **What does NOT clear it, stated rather than hidden:** a mesh-side change at an unchanged commit —
someone deleting the very node that was being preserved, say. The next green build still skips, and
the source waits for the repository's next commit or for a human pressing **Update to latest**. That
is the same contract `lastSyncCommitSha` has always had for the converging case, and it is the
deliberate price of not re-cloning a repository ten times an hour to discover that nothing changed.

### 🚨 Final for the CONFIGURATION too — and asked by BOTH unattended triggers (#4499)

**Measured on the control instance, 2026-09-16**, through its own `Logs` action: 64
refusal lines in one hour, not truncated — **~32 refusals/hour** — for two Spaces whose configured
subdirectory matched nothing (`DeepSign` in MeshWeaver.Plugins, `UWDeepfield` in
MeshWeaver.Reinsurance), always at the commit this instance's seal named. Each was a full fetch of the
repository and an Activity node, and none could change anything. Two defects composed:

- **The refusal cleared the pair instead of stamping it**, on the reading that a pointer left behind
  would license skipping an import that never ran. But a refusal IS an attempt — the fetch ran and
  the listing was read — and its verdict is as final as a content error: the same commit under the
  same subdirectory lists the same nothing. It is now recorded as `(commit, final)`, final only when
  the listing was complete (an empty answer from a truncated tree says nothing).
- **The seal reconciler never asked.** `SealedSyncReconcile.Decide` runs on every
  `Hosting/PlatformBuilds/<source>` announcement and imported any source whose `lastSyncCommitSha`
  was behind the seal — which a source that cannot converge always is. It now asks the SAME
  predicate as `SkipReason`, `GitHubSyncService.HasFinalVerdictAt`, after the gate, and answers the
  settled case with `Plan.Settled`: a `None` that is logged once and **never recorded as a hold**,
  because a hold clears the pair and would license the next announcement to refuse again.

The reading that kept the pair cleared was protecting something real, and it is now protected
properly: **a verdict is final for the bytes AS THIS SOURCE READS THEM.** The remedy for a refusal is
to edit the source *at the same commit*, and a skip keyed on the commit alone would hold that
correction until the repository happened to move. So the attempt records the fingerprint of every
configuration field the import reads (`GitHubSyncService.SourceFingerprint` — repository, branch,
trimmed and case-sensitive subdirectory, ignore patterns with unset read as the default, direction,
two-way), and the predicate requires it to equal the fingerprint of the configuration the source
carries NOW. This closes the same hole for every final verdict, not only refusals: re-scoping a
settled `Preserved > 0` source by editing its ignore patterns used to wait for a new commit too.

A pair recorded before the fingerprint existed carries none and licenses nothing, so each settled
source is attempted **once** more after the change and records the fingerprint — the safe direction.

### The controls

`GreenBuildSkipsASettledSourceTest` measures both directions **on the clone itself** — the transfer
is the cost, so an assertion on a decision function or on a log line would not be measuring it. The
GitHub transport and one marked storage path are substituted; the webhook processor, the sync
service, the importer and the node streams are real.

- *A content verdict at this commit costs no second clone, and a new commit still does import* — a
  nested `Space` refused with `InvalidPath`, then the same green build again (**no fetch**), then a
  new sha (**fetch, at the commit that build proved**). It also pins `lastSyncCommitSha` still
  `null`: the conservative baseline must not have moved.
- *A failure that might not recur is still attempted at the same commit* — one node whose store
  faults with the production connect-timeout shape, so the pass is `ImportedWithErrors` with
  `VerdictIsFinal == false`; the same green build then **must** reach GitHub. This is the control
  that could falsify the first: a fix that skips everything strands every self-healing source.

### 🚨 A decline waits for what blocks it (#8020)

A module **decline** (policy `module-sync-per-manifest-hash`) is the one verdict about the RUNNING
platform rather than about the bytes: a module whose floor is above the running platform, whose
floor was not stamped for these sources while a newer platform exists, or whose `requires` the loaded
dependency does not meet. A roll or a dependency activation can change that verdict at the same
commit, so it is never recorded as `lastAttemptWasFinal`.

Read as merely "not final", it was retried on every pass. The branch reconcile runs every 10 minutes
on every replica, and each pass re-fetched the declined commit and minted a new Activity for the same
decline. Measured on memex-cloud on 2026-11-02: one declined commit was attempted 14 times and
another 9 times in one day (`Hosting/_Activity/96cb4ef6` is one of them: "platform floor not
stamped, instance runs 3.1.12859 while 3.1.12863 is available").

So the attempt now records **what the decline waits for**, `lastAttemptDeclinedUnder`, beside the
attempt pair. It is written only when the declines are the only thing keeping the verdict from being
final, and it is cleared with the pair. Each declined module contributes one condition
(`ModuleSyncDecision.DeclineCondition`):

| Decline | Waits for | Recorded as |
|---|---|---|
| floor above the running platform | a roll | `{module}:platform={running}` |
| floor not stamped for these sources | the stamp (a new commit) or a roll | `{module}:platform={running};newer={newer}` |
| unmet `requires` | the dependency being loaded, or landing when it ships no module | `{module}:requires {dependency}={loaded version}`, or the version its package root declares |

Both unattended triggers recompute that condition from what the instance has **now** (the running
platform, the newer-platform reading, the loaded modules) and skip the commit while it is unchanged:
`already declined at this commit under the condition that still holds`. The same function stamps the
condition and recomputes it, so the two cannot disagree. A changed condition, a new commit or an edit
of the source re-attempts at once, with the same commit and configuration scoping as
`HasFinalVerdictAt` (`GitHubSyncService.HasDeclineVerdictAt`). The decline is therefore recorded once,
with its reason on `lastSyncNote` and on the one activity that found it.

A decline recorded before this field existed carries no condition and licenses no skip, so each such
source is attempted once more and records it. The test is
`ASyncedPartitionDoesNotGrowWithoutBoundTest.AFloorDecline_IsNotReattempted_UntilItsConditionChanges`:
the same push of the declined commit triggers nothing, and its control changes the newer platform and
sees the same push re-attempt.

**A gap in the Space's node list is the same case** (#10356). Such a pass leaves its deletions out, and the
gap can last: two paths that differ only in letter case always leave a row out. The attempt records it as
`lastAttemptListGap`. While it is recorded for the delivered commit, the triggers first list the Space's
nodes, once per pass, and skip the commit while the list still has a gap
(`GitHubSyncService.WaitsForAWholeListAt`). No fetch, no import, no activity and no new warning; the reason
stays in `lastSyncNote`. When the list is whole, the next pass imports the commit once and deletes what was
owed. The test is `ASyncedPartitionDoesNotGrowWithoutBoundTest.ALastingGapInTheNodeList_IsNotImportedAgain_UntilTheListIsWhole`.

## 8. Why the cron probe stays in the allow-list

A third of core's deliveries come from one workflow that compiles nothing —
`.github/workflows/prod-synthetic-probe.yml`, `cron: "*/15 * * * *"`, whose entire body is `curl`
against the two live portals (no checkout, no restore, no compile, no artefact). Excluding it, or
dropping `schedule` from `PublishSignalTriggers` altogether, looks like the cheapest possible win.
It was measured, and it is not one.

**The window (24 h to 2026-09-10T17:35Z, core `main`, green): 329 runs enumerated against a
`total_count` of 329 — complete.** 254 are publish signals; 75 are `workflow_run`-triggered and
already rejected. `schedule` accounts for 112 of the 254 (44 %), the probe alone for 87 (34 %).

- **The probe publishes no commit that a push run did not already publish.** Its 87 runs cover 34
  distinct `head_sha`s, and every one of them also carried a green `push` run of the content CI.
  (One sha appeared to be probe-only until its push runs were found nine minutes before the window
  opened — a window artefact, not a case.) So the probe's deliveries are *duplicates*: for a
  converging source §2's first arm already answers them for free, and for a settled source §7's new
  arm now does. **Excluding it saves nothing the engine fix does not already save.**
- **No repository in the fleet depends on `schedule`.** All six satellites' content CI fires on
  `push` *and* `repository_dispatch` *and* `schedule`; Memex's has no cron at all. Counting shas
  whose only green content-CI run was a `schedule` run: 51 in the 30 days to 2026-09-10, **none on
  or after 2026-09-01** (the satellites moved from `17,47 * * * *` polling to a daily `03:xx` cron
  plus the `meshweaver-upstream-published` dispatch on 2026-08-29/30). Over the whole of September,
  removing `schedule` would have widened exactly one repository's worst quiet stretch, by six hours.
- **But it would not close the class.** A `push`-triggered run of a workflow that is *not* the
  content CI is admitted exactly as readily as a cron: on core `192a60d84a36`, `Chart Gate` and
  `Hosting Operator` both went green on `push` in the same second that `push MeshWeaver Build and
  Test` **failed**. Narrowing the trigger set would suppress the loudest member of the class and
  leave the rest — and it is the same shape of mistake as the pre-2026-09-02 `event == "push"` test,
  which discarded `Systemorph/MeshWeaver.Reinsurance`'s three green `repository_dispatch` runs and
  left `Underwriting/_GitSync` 38 h behind a merged main with every delivery answering 200 OK.

🚨 **And the class has a correctness half, not only a cost half.** `Auto-update green armed PRs`
(`cron: "*/10 * * * *"` in Reinsurance and SocialMedia) does nothing but call
`gh api … /update-branch` on armed PRs — it checks out nothing — and in the 48 h to
2026-09-10T19:36Z it recorded **20 green build completions for
`MeshWeaver.Reinsurance@7d29a303`** and **40+ for `MeshWeaver.SocialMedia@07cc155e`**, both of them
commits whose content CI had **failed**. That is a delivery authorising an import of a tree no build
proved — the proposition `SyncRefContract` exists to guarantee.

**The conclusion: the trigger event is a proxy for the wrong proposition.**
`PublishSignalTriggers` answers *"how was this run started"*; what the record needs is *"did this
repository's own CONTENT CI prove this tree"*. The discriminator for that is already in the payload —
`workflow_run.path` — and every repository has exactly one such workflow (`ci.yml` in each
satellite, `dotnet-test.yml` in core). #3978 keys admission on that stable path, so the probe,
PR updater, `Deployment Smoke`, `Arm credential`, `Chart Gate` and `Hosting Operator` all fall out
under one rule, no repository loses its genuine signal, and the trigger allow-list stays as wide as
it is. The rule fails closed, with a positive guard against silent freeze: core's policy test pins
its path, and the shared node-repo validation lane fails red if a satellite moves or renames
`.github/workflows/ci.yml`.

## See also

- [Syncing a Space with GitHub](/Doc/Architecture/GitHubSync) — the feature, the webhook setup, and the four facts — the horizon, the baseline, the recency stamp, and §7's attempt pair.
- [The Import Marker Records Convergence](/Doc/Architecture/ImportMarkerRecordsConvergence) — the content-addressed short-circuit and what may write it.
- [Static Repo Import](/Doc/Architecture/StaticRepoImport) — fingerprint, activity lock, upsert, prune.
- [Sync Ref Contract](/Doc/Architecture/SyncRefContract) — what a build completion records and who consumes it.
- [When a Publication Seal Stops Advancing](/Doc/Architecture/PublicationSealStarvation) — the OTHER reason a delivery costs nothing: the publication seal held it. Why that hold can become permanent, and how it is recorded now that a held source is no longer byte-identical to a settled one.
