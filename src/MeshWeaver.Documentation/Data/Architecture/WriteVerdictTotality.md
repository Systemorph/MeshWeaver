---
Name: Write Verdict Totality
Category: Architecture
Description: Every cross-hub stream.Update must reach a terminal. The base read is the seam where a write can silently reach none — a source that completes with no value settles nothing, posts no patch, and arms no deadline.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 11l3 3L22 4"/><path d="M21 12v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11"/></svg>
---

# Write Verdict Totality

**A writer must always be told what happened.** `GetMeshNodeStream(path).Update(...)` is the only
mutation API, and every caller composes on its terminal: `.Subscribe(onNext, onError)`, a queue that
advances when the write settles, a test that waits for it, a hub whose disposal drains it. A write
that reaches **no** terminal is not a slow write — it is a permanent, silent hang of everything
downstream of it, and nothing is logged, because from the message layer's point of view the request
that started it succeeded long ago.

This page is about the one seam where that used to be possible, and the rule that closes it.

## The three terminations, and the one that had no handler

A cross-hub write (`MeshNodeStreamHandle.UpdateRemote`, reached through
[the one mutation API](../DataAccessPatterns)) is built in two stages:

1. **Read the base** — the node's current state, off this hub's mirror of it.
2. **Diff, post, and wait for the owner's verdict.**

Stage 2 is where every verdict the caller can receive is raised: the no-op short-circuits, the
owner's ack (early or late), each NACK, the delivery failure, and the outer
`VERDICT_TIMEOUT` deadline. All of them live **inside stage 1's `onNext` callback**, because there is
nothing to post until a base has arrived.

Stage 1 subscribed with two of Rx's three terminations:

```csharp
var initialSub = PatchBaseSource(RebaseSource(mirror, …), pendingSelfWrite)
    .Subscribe(
        current => { /* …diff, post, arm every deadline, raise every verdict… */ },
        ex      => { /* …fail the caller… */ });
        // ← no onCompleted
```

So a base read that **completes without a value** settled nothing at all:

- no `OnNext` and no `OnError` on the caller's observer;
- no `PatchDataRequest` posted, so no owner verdict could ever arrive;
- and **not even the outer verdict deadline**, which is armed inside the response wait that a write
  with no base never reaches.

The caller waits for the life of the process.

## Why a mirror ends without a value

This is not a theoretical Rx shape — it is the documented disposal contract. `SynchronizationStream`
does **not** dispose its store; it completes it:

```csharp
// COMPLETE the store — deliberately do NOT dispose it (#1170/#1171). OnCompleted
// detaches every subscriber, and per the Rx grammar a completed subject silently
// ignores any further OnNext/OnError/OnCompleted …
Store.OnCompleted();
```

So a stream that was completed **before it ever carried a value** replays exactly one thing to a new
subscriber: a bare `OnCompleted`. (A stream that did carry one replays value-then-completion, and
`onNext` runs normally — this is only about the empty case.) Three routine paths produce it:

| Path | What happens |
|---|---|
| `Workspace.AcquireRemoteStreamUnchecked` resolves a stream that was **already dead** | It deliberately returns it with an empty lease — "let the caller's subscribe collect the terminal". The terminal is a bare completion. |
| The last **lease** on an evicted mirror is released mid-write | `ReclaimIfUnheld` disposes the stream there and then. A lease taken while the reclaim was deciding used to be granted on the doomed stream; since #5087 the claim and the lease are one compare-exchange and the late lease is refused ([Evicted Stream Retention §10](../EvictedStreamRetention)). |
| The write path's own `Where(change => change.Value is not null)` drops every emission | Filtering introduces a completion the unfiltered source could not produce. |

The first two are load-dependent, and they are why this appeared under **concurrency**: N writers to
one path share one leased mirror, so one of them collecting the bare completion reads as *"N writes
started, N−1 finished"* — with nothing in the log to distinguish it from work still in flight.

## The rule

> **A source that cannot answer must SAY so.**

Every base read passes through one guard, `MeshNodeStreamHandle.RequireBaseState`, which converts an
empty completion into a terminal error:

```csharp
baseRead
    .Select(node => (MeshNode?)node)
    .DefaultIfEmpty(null)
    .SelectMany(node => node is not null
        ? Observable.Return(node)
        : Observable.Throw<MeshNode>(new InvalidOperationException(
            "Update aborted: this hub's mirror ended without ever carrying the node's state, so no "
            + "patch was built and none was posted. The write did NOT land; re-issue it.")));
```

**An error, not a value** — and that direction is the whole point. No base means no diff, which means
no `PatchDataRequest` was ever posted: the write *provably* did not happen. Emitting the unchanged
node instead would report "saved" for a write nobody attempted, which is the fail-open that
[the owner's commit verdict](../CqrsAndContentAccess) exists to prevent.

The guard is invisible to every write that has a base — which is all of them, normally. It only adds
a terminal to the case that had none, so it can turn a hang into an error and nothing else.

### Where it was, and why one branch was not enough

The rule was already written down — beside the **conflict re-attempt** branch of `RebaseSource`,
which filters the mirror for a version newer than the one the owner refused and can therefore end
empty. That branch got a `DefaultIfEmpty` guard and a comment stating the rule in general terms. The
**first-attempt** branch — the ordinary write, every caller write in the mesh — was a bare
`mirror.Take(1)` and got none, because the un-filtered shape *looks* like it cannot end empty.

It can: a disposed mirror ends empty whatever you do to it. The guard now wraps both branches at one
seam, and the two diagnostics stay distinct — "the mirror never carried the node" and "the owner
refused this at version N and the mirror never moved past it" send an operator to different places.

The same two-callback subscribe existed on the sync-stream write path
(`WriteViaSyncStream`, the Overwrite/bypass route) and carries the same guard for the same reason.

### The owner side has the same seam

The owner's ack watcher (`ApplyMeshNodePatchInTurn`, `DataExtensions.cs`) is a `.Take(1)` over the
owner's reduced stream waiting for the emission that carries the write, and it was subscribed with the
same two arms. A reduced stream that completes without emitting — mirror eviction disposing a
`SynchronizationStream` while the hub lives — ended the watcher with no ack posted, and the writer
reported `OwnerUnreachable` for a write the owner may have committed (issue #3033). It is now armed
through `ArmPatchAckWatcher` over the `WhenCompletesEmpty` operator — "run this callback if the
source completes without ever having emitted" — which is `RequireBaseState`'s idea in operator form,
with one twist the owner side needs and the writer side does not: the callback must fire ONLY for a
completion that no emission preceded, because on the happy path `Take(1)` completes while the durable
flush started in `onNext` is still in flight, and a bare completion arm would NACK the write that is
about to succeed. Which verdict each path posts, and why the code is `OwnerDisposing`, is in
[Reading a Write Verdict](../ReadingAWriteVerdict).

## The FOURTH outcome — never emits, never completes

The three terminations above are the ones Rx *delivers*. There is a fourth outcome, and it delivers
nothing at all: **a source that neither emits nor completes**. `WhenCompletesEmpty` cannot see it —
there is no completion to observe — and neither can an `onError` arm. It is settled as silence by
every guard on this page.

It is not hypothetical. A stream's `Store` is a `ReplaySubject`, so one that has never published and
is never disposed hands `Take(1)` nothing, for the life of the process. Two owner-side legs had it,
in different shapes (#3194, #3195):

| Leg | What it had | What was missing |
|---|---|---|
| The generic patch path's initial base read | `Take(1)` + empty-completion arm | **No bound anywhere.** The only other bounded watcher on that path is armed *inside* the `onNext` arm, so a stream that never emits never arms it |
| The cold-activation defer | a 10 s bound | **No completion arm.** A completing primary store passes `Take(1)` and *cancels the Timeout* — a terminal disposes the timer — so neither arm runs |

Both now compose through one seam, `DataExtensions.ArmedOneShotRead`:

```csharp
source                      // already filtered by the caller
    .Take(1)
    .Timeout(bound, scheduler)
    .WhenCompletesEmpty(onEmptyCompletion);
```

Four outcomes, four terminals. And the seam exists rather than three hand-written chains for a
second reason: **the bound sits below the caller's filter.** A `Timeout` placed *above* an operator
that drops emissions is re-armed by every dropped one, so on a busy stream it can never fire — a
bound that is present, reviewed, and unreachable, which is exactly what
[Bounds must be ordered](../BoundsMustBeOrdered) is about. Handing the seam an already-filtered
source makes that order structural instead of remembered.

Expiry is not a lost write. On both legs the merge provably never ran, so the verdict is the
auto-retried `OwnerNotReady` / `OwnerDisposing` rather than the caller's 31 s `OwnerUnreachable` —
see [Reading a Write Verdict](../ReadingAWriteVerdict).

## A verdict also needs a route that is CHECKED

Totality is about producing a verdict. It is not finished until one has been *delivered*, and the
two ack gates produced theirs and then discarded it (#3196):

```csharp
if (Interlocked.Exchange(ref ackPosted, 1) != 0) return;   // gate claimed HERE
…
hub.Post(resp, o => o.ResponseFor(request));               // result DISCARDED
```

Claiming first is right — two racing legs must not both answer. But claiming is *also* what disables
the fallback: `RegisterOwnerDisposingNack`'s `tryClaimAck()` now returns false, so its
`ILatePatchVerdictSink` dispatch — the one route that still reaches an armed waiter with no message
routed at all — is skipped. And the post can be refused: with the owner past `DisposeHostedHubs` and
its parent past it too, `MessageService.PostImplGeneric` stamps `POST_REFUSED_SHUTTING_DOWN` and
returns a `Failed` delivery, its own comment noting that *"This site does NOT answer the sender
itself"*. The verdict was thrown away and the door shut behind it.

**Claim, then VERIFY.** The gate still latches first; the verdict now falls through to the sink when
the transport refuses it. The post stays first here, unlike in the disposal NACK — this runs on the
live path, where the caller's `Observe` callback is armed and the message *is* the designed seam.
Missing both routes is then a checked fact (nobody in this mesh is armed, and the transport is gone)
and is logged rather than swallowed, because the remaining case — a caller in another process — is
one the registry cannot see.

## Totality is not enough — the verdict's CODE decides whether the write survives

A terminal that reaches the writer can still be the wrong terminal, and the difference is not
cosmetic: `MeshNodeErrorCode` splits every NACK into two populations, and its own doc says so.

> `OwnerDisposing` and `OwnerNotReady` "are the only auto-retried NACK codes; every other code stays
> terminal."

So a NACK carrying `Unknown` is not a weaker version of `OwnerDisposing` — it is the opposite
instruction. `MeshNodeStreamExtensions` re-enqueues the two retryable codes against the fresh
activation (capped at `MaxOwnerDisposingReenqueues`, re-diffing on each attempt, so a merge that did
commit becomes a no-op); everything else it hands straight to the caller as a failed write.

### The case: a package root recycles mid-install (#3499)

Measured on 2026-09-06 across three independent runs — core `main-cd` **#7937** (`85ab1dfbe`), core
`main-cd` **#7941** (`b8accc2b2`) and the MeshWeaver.Plugins gate on **#1422** — on two different
packages (`Chess`, `Hosting`), with a run in between that sealed cleanly. All three ended the same
way: `GATE FAILED — install: <package>` with `[install] TimeoutException`, and `main-cd` could not
produce a sealed set for the release.

The subtree hubs of a package root are hosted hubs of that root. When the root recycles — the
NodeType rebind watcher, stale-build convergence, or the installer's own retyped-root recycle, all
of which are legitimate — every hub under it goes down with it. In ten of ten `VERDICT_TIMEOUT`
trails on the gate run, the patches those hubs were answering had **already committed**:

```
HANDLER_ENTER → PATCH_MERGE_DISPATCHED → HANDLER_EXIT Processed
→ PATCH_MERGE_TURN entered → PATCH_MERGE_STAMPED v=2 refused=0 → PATCH_ECHO_SEEN  ⇒ (nothing)
```

The merge landed; only the durability leg was still owed, and it faulted on a lifetime scope that
was closing. That fault reached `ClassifyPatchException` — the ONE funnel every owner-side patch
fault passes through — and fell out of its `_ =>` arm as `Unknown`. The writer therefore reported a
**lost write for a patch that had committed**, and the installer failed the package.

### 🚨 Count the base rate before naming a cause

The obvious story — *"a package root is disposed mid-install under a reconcile"* — is what the
symptom looks like, and it is **falsified by the run that sealed**. Counting the four bake jobs, all
with per-request tracing on (`handler-side fate` present in every one, so no count below is a
missing denominator):

| bake job | verdict | `[QUIESCE-TIMEOUT]` | `reconcile failed … disposed before the response arrived` | `VERDICT_TIMEOUT` |
|---|---|---:|---:|---:|
| core `main-cd` #7937 | FAILED `install: Chess` | 6 | 10 | **5** |
| core `main-cd` **#7938** | **SEALED** | **10** | **12** | **0** |
| core `main-cd` #7941 | FAILED `install: Hosting` | 5 | 8 | **0** |
| Plugins #1422 gate | FAILED `idempotence: Chess` | 3 | 7 | **10** |

**The root being recycled under an in-flight reconcile is at its MAXIMUM in the run that sealed.** It
is normal, it is answered (the requester gets a typed `HubDisposedBeforeResponseException`), and it
is not the cause. What separates a seal from a failure is the third column: a write that reached no
verdict at all.

Which also says the two failures are not one bug. #7937 and the gate run are this page's defect.
**#7941 is not**: it has zero unanswered write verdicts and instead carries two
`JsonSynchronizationStream … resubscribe failed` lines — zero in the sealed control — whose parked
stream leaves the *outer* `CreateOrUpdateNodeRequest` with no terminal at all, one layer above the
verdict watcher. That is its own defect, tracked separately, and no amount of correct classification
here would have sealed that run.

Fixing only the silence makes this *worse-looking, not better*: before the fault was caught at all
(#2543) the writer burned the full 31 s `WriteVerdictBound` and reported `OwnerUnreachable`; after,
it got a prompt `Unknown`. Same failed install, 31 seconds sooner.

### 2026-09-07 — `PATCH_FLUSH_FAULTED_SYNC` has never fired, and that refutes the arm it was built for

#3480 added the stage precisely so the next occurrence would name its exception. It has now had a
window, and the reading is a **negative with a denominator**.

**Population.** Every `Bake + publish NodeType assemblies to portal storage` job in core's
`Continuous Delivery (main)` workflow (`303778518`) from #3480's merge
(`8ebce31e8`, 2026-09-06T21:58:47Z) to 2026-09-07T13:31Z: **25 jobs, 18 success / 7 `GATE FAILED`**.
Every one of the 25 head commits verified `git merge-base --is-ancestor 8ebce31e8` — the code was in
the image, this is not a pin-staleness null.

**Sensitivity, checked before the zero was believed.** The stall shape is still occurring: **8 jobs
carry `OwnerUnreachable`** (32 · 15 · 9 · 6 · 3 · 3 · 1 · 1) and **5 carry `PATCH_ECHO_SEEN` stall
trails** (43 · 19 · 8 · 4 · 4). And the trail cannot silently drop a late stage —
`RequestFate.Add` keeps a HEAD plus a **sliding tail**, so *"the newest stages always survive"*.

| stage | occurrences across all 25 jobs |
|---|---:|
| `PATCH_ECHO_SEEN` | 78 |
| `PATCH_FLUSH_FAULTED_SYNC` | **0** |
| `PATCH_FLUSH_SUBSCRIBED` | **0** |
| `PATCH_FLUSH_BOUND_ARMED` / `_BOUND_FIRED` | **0** / **0** |
| `PATCH_ACK` | **0** |

**So arm 1's stated form is refuted.** The 2026-09-06 reading concluded *"the only code between
`PATCH_ECHO_SEEN` and `PATCH_FLUSH_SUBSCRIBED` is the watcher's own onNext; if either leg throws
synchronously the exception escapes"*. #3480 wraps exactly that code in `try`/`catch (Exception)` and
NACKs — and in five stall-carrying jobs it never fired, while the stalls kept their old shape. A
synchronous throw is not what is happening.

**What survives, and it is one stage away from being named.** `flush(committed)` neither returned nor
threw, i.e. it **blocked**. That call is:

```
GetService<IPostCommitFlush>()          ← DI resolve, on the echo thread
  → StoragePostCommitFlush.Flush(node)
      → GetService<IStorageAdapter>() / <IMeshChangeFeed> / <PostCommitFlushRegistry>
      → flushed.Claim(path, version)
      → storage.WriteAndPublishUpdated(node, …)   ← calls adapter.Write EAGERLY, at build time
```

Four DI resolutions and a registry claim run on the commit-echo thread before any `Subscribe`
happens, and `WriteAndPublishUpdated` is `adapter.Write(node, options).Do(…)` — the adapter chain is
CONSTRUCTED, not deferred, at that point. `PersistenceService.Write` is itself properly
`Observable.Defer`red, so the eager part is the composition and the service resolution, not the IO.

🚨 **The next discriminator is one stage, not another sweep:** a `PATCH_FLUSH_RESOLVED` recorded
between `GetService<IPostCommitFlush>()` returning and `.Flush(...)` being called. A trail ending at
`PATCH_ECHO_SEEN` then means the DI resolve parked; one ending at `PATCH_FLUSH_RESOLVED` means
`Flush`'s own body did. Both are answerable causes; today they are one indistinguishable silence.

🚨 **And the window does not yet include #3603** (the upsert's CREATE leg answering instead of
hanging — merged 2026-09-07T14:20:56Z, after the last bake in this population). The `[STALE-CALLBACK]
… CreateOrUpdateNodeRequest@portal/nodeops` half of #2543 is the shape #3603 addresses; **the first
bake on a commit descended from #3603 is the first that can measure it**, and it must be counted
separately from the `PATCH_ECHO_SEEN` half, which #3603 does not touch.

### 🚨 Arm 1 is closed by ORDER, not by another stage (#3510, arm 4 — CD 8078)

The discriminator above was never needed. CD 8078 (`4fedf4549`, bake job 101955088724) carried
fifteen of these trails against a sealed control on the same core commit (8076), and every one of
them opened on the same line:

```
[PackageInstaller] recycling root Chess now that its in-package NodeType has a loadable build …
```

`PackageInstaller` recycles a package's ROOT partition hub the moment its in-package NodeType has a
loadable build. A patch already committed at its per-node OWNER under that root then flushes durably
through a **routed** write to the partition being recycled — and the routed write has no live target,
so the work parks. Whether it parks in the DI resolve, in `AddressFor`'s
`GetHostedHub` → per-address creation `Lazy` (which blocks a second caller for that address), or in
`PersistenceService.TryWriteFrom`'s deferred prologue is a distinction with no difference: all three
run on the owner's echo thread, and the bound that would have answered was armed **after** them.
That is the defect — not which of the three it was.

So the fix is the ORDER, and it needs no new stage. `ArmPatchAckWatcher` now arms the flush bound as
the first thing the echo arm does — before `flush(committed)` is called, let alone subscribed:

```
PATCH_ECHO_SEEN → PATCH_FLUSH_BOUND_ARMED → (build, subscribe) → PATCH_FLUSH_SUBSCRIBED
```

The timer runs on the flush-bound scheduler (the pool), never on the echo thread, so a parked echo
thread cannot suppress it. From `PATCH_FLUSH_BOUND_ARMED` on, the verdict is owed by the flush **or**
by the bound's scheduler — never by nobody. What the bound says is unchanged and still #3112's rule:
the commit IS the verdict, so it acks `true` and lets the flush run on. `FLUSH_OUTLIVED_BOUND` now
also carries `subscribed=`, which separates the two cases the seven occurrences could not:
`subscribed=True` is a genuinely slow flush (storage behind), `subscribed=False` is this arm.

**Denominator, so the effect is readable on the next seal.** ~120 root recycles per bake gate run;
~30 writes missed the 5 s handoff in ~6 roots in BOTH the failed run and the sealed control, so the
race was always present and the seal reddened only when one stranded write happened to be the
idempotence re-install's own (`Chess/_Policy` on 8078). Those `ADVANCE_WITHOUT_HANDOFF` lines are the
5 s handoff warning and can persist; what must not recur is a `[UpdateQueue] FAILED …
OwnerUnreachable … within 31s` whose trail ends at `PATCH_ECHO_SEEN`.

**What this is not.** No bound moved — not the 5 s handoff, not the 10 s flush bound, not the 31 s
`WriteVerdictBound`; widening any of them changes nothing, because a parked write has no target. No
retry, no watchdog, no drain added to the recycle: the recycle is by design and a package install is
supposed to survive its own root recycling (see below). The only change is that a window in which
nobody owed the verdict no longer exists.


### The rule

> **A disposal fault is the OWNER going away, not a verdict about the write.**

The predicate was already written down, one layer over, in
`HubDisposingException.IsDisposedContainer`:

> *"a hub whose scope has been closed cannot serve anything, so a delivery that faults this way must
> be answered as RETRYABLE (the address reactivates) rather than as a result."*

`ClassifyPatchException` now consults it first, ahead of every type-shaped arm, and answers
`OwnerDisposing` with a message that says what the writer may do. The classification walks the
exception **graph** (`ExceptionChain`), not `InnerException` in a loop, so a teardown sitting at any
index of an aggregate still decides it — a chain walker would classify by arrival order, which is a
race.

Three shapes count, and they are the same fact in three vocabularies:

| shape | where it comes from |
|---|---|
| any `ObjectDisposedException` in the graph | a closed DI scope, a disposed subject, a disposed CTS |
| `HubDisposingException` / `HubDisposedBeforeResponseException` | the two typed teardown exceptions — both **derive** from `ObjectDisposedException`, so they are covered by the line above |
| `DeliveryFailureException` with `ErrorType.ShuttingDown` | the messaging layer's word for it (`MessageService.NackThroughParent`) |

**Why every `ObjectDisposedException`, not just the closed-scope shape.** Nothing on this path
disposes anything as a way of *refusing* a patch, so on this path the exception has exactly one
meaning. And the direction of a mistake is asymmetric — the same argument `MeshOperations.IsWriteDenial`
makes for its own default: a false "terminal" loses a write and fails an install, every time; a false
"retryable" costs an idempotent re-diff, capped at two.

### 🚨 The cheap side of that asymmetry is not fully bounded — state it honestly

The re-enqueue this classification feeds is `MeshNodeStreamExtensions`'s
`OwnerDisposing / OwnerNotReady / Conflict` arm, and **#3477** is a measured, open, unreproduced case
where that arm went **dark**: after

```
[UpdateRemote] LATE_NACK_REENQUEUE hub=cache/… target=TestData/late-nack-node attempt=1 code=OwnerDisposing
```

nothing landed and nothing logged for 45 s — no `LATE_ACK`, no second NACK, no error to the caller
(1/330, `LateNackReenqueueTest`, MeshWeaver.Plugins shard 3). Sending more faults down that arm makes
that class **more** likely, and it is silent when it happens.

The two variants are the same mechanism reached two ways: the **direct** arm when the caller's
`Observe` callback is still pending (inside `UpdateResponseWaitBound`, 2 s), and the **late** arm when
the response arrives after that *or* when the owner's own `Post` is refused and `RoutePatchVerdict`
falls through to `ILatePatchVerdictSink`. A closed-lifetime-scope fault takes the **late** half
preferentially — `HostedHubsCollection` closes a hosted hub's scope on `DisposalCompleted`, by which
point `PostImplGeneric` refuses that hub's post — and the late half is exactly where #3477 was
measured.

So the trade is *rarely and recoverably* against *always and fatally*, which is still the right way
round, and it is not "at most two re-diffs". **A first candidate seal after this change should be
read for #3477's signature** — a `LATE_NACK_REENQUEUE` with no terminal after it — because this
change makes it more reachable and nothing yet makes it loud. #3477's own ask is the instrumentation
that would: a `LATE_NACK_REENQUEUED requestId=<new>` stage linking the re-enqueued request's trail to
the original.

### What this does not do

It does not stop the recycle, and it should not: recycling a root whose NodeType changed is the fix
for [a hub bound to the wrong configuration](../NodeTypeCompilation), and a package install that
cannot survive one is the defect. It also widens no bound — not the 2 s quiesce budget, not the 31 s
`WriteVerdictBound`, not the install timeout. The retry it enables already existed and is already
capped; all that changed is that the writer is now told which of the two things happened.

### Sibling defect, still open

A hub that has logged `[QUIESCE-OK]` still **accepts new correlated requests** — the intake gate only
refuses from `DisposeHostedHubs` onward (`MessageService.ScheduleNotify`), so a request taken on in
that window can never be answered. Measured on the same three runs: of nine `[QUIESCE-TIMEOUT]`
trails, six show `RECEIVED runLevel=Quiescing` at the issuing hub, i.e. the callback was registered
*after* teardown began. That is a different bug from this one (here the request was accepted while
the hub was `Started`), it is not fixed by this page's rule, and it is benign in every occurrence
measured so far — the requester gets `HubDisposedBeforeResponseException`, which is a real answer.

## The UPSERT lane is the same rule, one lane over — and totality is now by CONSTRUCTION (#3510, #3674)

`CreateOrUpdateNodeRequest` is a **detached-reply** handler: it returns `Processed()` at once and
owes its `CreateOrUpdateNodeResponse` from chains that outlive the turn. Every one of those chains
is subject to the rule above, and for the same reason — the delivery trail records
`HANDLER_ENTER … → HANDLER_EXIT state=Processed`, so a leg that answers nobody leaves a trail that
looks completed and a caller that waits out its whole budget.

🚨 **"Covered" was asked of the wrong question, and the answer read as more than it was.** The
earlier version of this table judged each leg by *"does it survive the owner being disposed under
it?"* — a real question, pinned by a real test. But the leg that answers "yes" to that can still
answer NOBODY when its source **completes empty**, which is a different termination reached by a
different route. **Every leg now handles all three of Rx's terminations** — the read leg and the
inner create by their own explicit third arm, the other three by composing through
`DetachedReplyOutcome.Of`, which converts value / fault / empty into exactly one emission so the
subscriber cannot fail to answer. The outcome is a `closed` record (`Emitted` / `Faulted` /
`CompletedEmpty`), and each leg reads it with a switch expression, so a leg that forgets a case
does not compile ([Closed Hierarchies and Unions](../ClosedHierarchies)):

| leg | trail stage | its source's empty completion |
|---|---|---|
| read — `gatedExisting` | `UPSERT_READ …` | posts a refusal naming the empty read (#2454). 🚨 Never `DefaultIfEmpty(null)`: the value arm reads `null` as "the node does not exist" and would turn a non-answer into a CREATE |
| no-op probe — `SkipNoOpIfAuthorized` | `UPSERT_READ existing → no-op probe` | falls through to the write path. `GetEffectivePermissions` terminating without emitting is a documented outcome — half of what `HubPermissionExtensions` classifies as `Undetermined`, *"because it FAULTED, or because it terminated without ever emitting (#2742)"* — and against a two-arm `Subscribe` it posted nothing at all |
| NodeType gate — `ApplyUpdateViaStream` | — | refuses, and says the probe produced no answer rather than "not registered" — a verdict and a non-verdict are not the same answer |
| update — `WriteThroughStream` | `UPSERT_WRITE_THROUGH_STREAM` | posts a refusal naming the unconfirmed write. Disposal is separately covered: `RegisterOwnerDisposingNack` mints `OwnerDisposing`, the writer re-enqueues against the fresh activation, the caller is answered `success=True` (`UpsertAnswersWhenTheOwnerGoesAwayTest`) |
| create — `DispatchInnerCreate` | `UPSERT_READ absent → create` | posts a refusal (`UPSERT_CREATE_COMPLETED_EMPTY`), and an `InnerCreateVerdictBound` bounds the no-answer case. Disposal now has a verdict rather than a bound: `RegisterCreateOwnerDisposingNack` mints `OwnerDisposing` and the caller is answered at once — see below |

🚨 **None of this bounds a source that NEVER terminates.** `DetachedReplyOutcome.Of` is about the
three terminations Rx *delivers*; the fourth outcome — never emits, never completes, the section
"The FOURTH outcome" above — reaches no arm at all, and `Of` cannot rescue it, because every
operator it applies is **notification-driven**: `Take(1)` synthesises a completion but only *after
a value*, `Catch` substitutes a sequence but only *after a fault*, `DefaultIfEmpty` fires only *on
a completion*. From a source that has produced nothing, none of them can fire. The one
**clock**-driven operator is `Timeout`, which is why it — and only it — can terminate a silent
source; it is separately present where the source can starve:
`InnerCreateVerdictBound` on the inner create, `NodeOpForwardTimeout` inside the no-op probe, and
`MeshOperationOptions.NestedTimeout` on the read leg. The read leg covers the write guards and the
read of the stored node, everything before the choice between create and update. A store that goes
quiet there used to leave the caller waiting out its own request timeout behind a trail that ended at
`HANDLER_EXIT` (MeshWeaver#9563). Now the trail says `UPSERT_READ started`, then
`UPSERT_READ no verdict`, and the caller is told which step was silent and that nothing was written.
The refusal also ends the wait: a store answer that arrives later finds nobody listening, so it cannot start a write
(`AnUpsertWhoseReadIsNeverAnsweredIsRefusedTest`). Both upsert bounds run on the same clock:
`InnerCreateVerdictBound` is timed on the mesh's `CreateVerdictClock` — the real clock unless a
mesh registers one — so a test pins the "outcome is unknown" refusal by advancing a virtual
scheduler by exactly the production bound rather than waiting it out (`CreateTimeoutOutcomeTest`).
Compose `Of` **around** that bound and both properties hold — the timeout supplies liveness, `Of`
turns whichever termination arrives into an answer. Totality and liveness are different properties;
this section is about the first.

### #3674: the no-op probe is the one that was actually silent, and it is a RE-INSTALL

[#3674](https://github.com/Systemorph/MeshWeaver/issues/3674) reported a
`CreateOrUpdateNodeRequest` that reached *"a hub but no handler"*, followed by
`ADVANCE_WITHOUT_HANDOFF … the owner never acknowledged this write` and a 31-second
`VERDICT_TIMEOUT` — a write neither applied nor refused. Two of its own readings were later
falsified in its thread: the `@` suffix in a request-fate entry names the hub that **recorded** the
stage, not the delivery's target, so two of the three "not mine" verdicts were correct forwards; and
the 8055-vs-8071 regression framing does not hold, because both commits carry the same code in the
respect that matters. What survives every re-reading is the **shape** — the caller of a sanctioned
lifecycle request received no terminal at all.

The instance of that shape reachable with real machinery is the **no-op probe**. A re-install writes
content identical to what is stored, which is exactly a no-op upsert, which is exactly the branch
that asks `GetEffectivePermissions(path, requestedBy)` whether the caller could have written anyway.
An empty completion there used to run neither arm: no `PostOk`, no write path, no log line.

🚨 **That the reported failures took this branch is a FIT, not a measurement.** CD 7950's
`[FAIL] Chess … idempotence: re-install failed` is an idempotent re-install, and a re-install is a
no-op upsert — but no capture names the probe, because a leg that logs nothing leaves nothing to
name it with. The claim this page makes is the narrow one: the branch was silent on an outcome its
own source is documented to produce, and it is not any more.

**Silence is handed to the write path, never resolved locally.** "No verdict" is not "denied" and
certainly not "granted"; it is not an answer this optimisation may act on, so the optimisation steps
aside and the owner stays the single authority on allow/deny — the same thing the probe's FAULT arm
has always done. Answering "skipped" on an unproven authority would be a success-**without**-write,
which is the one outcome worse than the silence.

`UpsertAnswersWhenThePermissionProbeIsSilentTest` pins it, and the lever is the framework's own
`WithPermissionEvaluator` seam narrowed to a single user id — not a mock: the create, the
access-control pipeline and the cache's own write gate (which probes for the CALLER's identity) all
run unchanged. Measured on this repo: without the fix the caller emits **nothing at all** for the
full 36 s bound; with it, answered in 0.7 s.

🚨 **And the reverted run reproduces #3674's reported artefact, not merely its symptom.** The
capture below is from this repository's own test host with the fix backed out — the same
`[STALE-CALLBACK] … CreateOrUpdateNodeRequest@portal/nodeops-…` line the issue quotes, and the same
interleaved `ROUTED onTarget=False state=Forwarded` entries that were read there as *"forwarded by
every hub, handled by none"*:

```text
[STALE-CALLBACK] client/…: 1 callback(s) pending > 30000ms:
  …=CreateOrUpdateNodeRequest@portal/nodeops-…(35000ms)
  AWAITING → POSTED target=portal/nodeops-… → RECEIVED@client/… → ENQUEUED@client/…
  → RECEIVED@mesh/… → ENQUEUED@mesh/… → ROUTED onTarget=False state=Forwarded@client/…
  → RECEIVED@portal/nodeops-… → ENQUEUED@portal/nodeops-…
  → ROUTED onTarget=False state=Forwarded@mesh/…
  → ROUTED onTarget=True state=Submitted@portal/nodeops-…
  → HANDLER_ENTER@portal/nodeops-…
  → UPSERT_READ existing → no-op probe@portal/nodeops-…
  → HANDLER_EXIT state=Processed@portal/nodeops-…
  ⇒ a handler was entered and no reply, completion or fault has been recorded since
```

**Read the two Forwarded lines against the two extra stages this trail carries.** The forwards are
correct — `@` names the hub that RECORDED the stage, and both of those hubs correctly declined a
delivery targeted at `portal/nodeops`. What names the defect is what follows on the target itself:
`ROUTED onTarget=True`, `HANDLER_ENTER`, the leg's own stage, `HANDLER_EXIT state=Processed` — and
then nothing. A trail that stops at a leg's stage is a leg that answered nobody, and it is
distinguishable from a pump that never turned only by whether `HANDLER_ENTER` is present. That
distinction is the reason each leg records a stage at all.

### The CREATE leg's history, and why closing it did not seal the bakes

🚨 **This gap was real, and it was NOT what failed the CD seals — measured 2026-09-07 on CD 7976.** The
one stale callback in that run's Hosting window took the **UPDATE** leg
(`UPSERT_READ existing → update` → `UPSERT_WRITE_THROUGH_STREAM`) and resolved inside 35 s, and the
eight-minute park that actually ran out the install's 600 s bound had **no pending callback anywhere**
— `[STALE-CALLBACK]`, which reports every callback older than 30 s every 5 s, fired zero times
throughout it. An unanswered `CreateOrUpdateNodeRequest` IS a pending callback, so the install was not
waiting on one. The park is inside `PackageInstaller`'s release wave, one step further on; see
[Bake Seal — NodeOps Saturation](../BakeSealNodeOpsSaturation) → "the park is INSIDE the release
wave". Close the create leg on its own merits, not as a fix for the seal.

Measured on core CD 7950: the create leg's trail ends at `HANDLER_EXIT state=Processed` and nothing
follows, and the run contains **zero `[CreateOrUpdate]` lines of any kind** — so neither terminal arm
ever ran. Silence, not a fault. The install then ran out its ten-minute bound with no name for what
happened.

### The create leg's OWNER-SIDE disposal NACK — the asymmetry, and closing it

A bound is not the same answer as a verdict, and for two years the two legs of one verb gave
different ones for the identical event.

| | UPDATE leg | CREATE leg, before | CREATE leg, now |
|---|---|---|---|
| owner disposed under the in-flight write | `RegisterOwnerDisposingNack` mints `OwnerDisposing` at the ShutDown phase | nothing — no `RegisterForDisposal` at all | `RegisterCreateOwnerDisposingNack` mints `OwnerDisposing` |
| when the caller learns | at the disposal, in milliseconds | at `InnerCreateVerdictBound` — **36 s** | at the disposal, in milliseconds (measured: 132 ms) |
| what the caller learns | "provably not applied; retry the fresh activation" | *"the outcome is unknown"* | "the activation `<named>` went away owing the verdict", plus `MeshNodeErrorCode.OwnerDisposing` |
| what the caller can DO | re-enqueue, capped at `MaxOwnerDisposingReenqueues`, and **succeed** | nothing — a bound expiring is not a fact about the write | act on the code; an automatic re-drive is **not** shipped, and the next section says why |

`HandleCreateNodeRequest` returns `Processed()` and owes its reply from a detached chain whose legs
reach the partition bootstrap, the validators, storage and the post-creation handlers. A hub disposed
under any of those produces Rx's **fourth** outcome on that leg — never emits, never completes, never
faults — which is exactly what the `onCompleted` backstop cannot see. #3603's
`InnerCreateVerdictBound` converted the resulting ten-minute silence into a *named refusal*, which is
strictly better than a hang — but it still takes 36 s to say it, and a bound expiring is a statement
about the caller's patience, not about the write. The NACK is the owner **judging**, at the moment it
goes, and that is #3510's stated Expectation: *"the install fails in milliseconds with a name instead
of running out a 10-minute bound."*

Three properties are load-bearing, and each is inherited from the update leg's version:

1. **Eager DI capture.** The parent hub and the logger are resolved on the handler's TURN and closed
   over. A resolve from inside a ShutDown-phase registrant can throw `ObjectDisposedException`
   ("Instances cannot be resolved … from this LifetimeScope") because a hub's lifetime scope, or an
   ancestor's, may already be closed — and the verdict is then never produced at all, which is the
   silence the registration exists to remove.
2. **The transport is the PARENT, and only the immediate parent.** A hub past `DisposeHostedHubs`
   cannot post for itself; correlation rides `ResponseFor`'s RequestId, never the posting hub's
   identity. Walking the chain to the first ancestor that can still post is correct about the caller
   and was measured at ~10× on teardown (`MeshWeaver.Content.Test` 29 s → 176 s) — implemented and
   reverted. There is deliberately **no** `ILatePatchVerdictSink` analogue: that registry serves
   `UpdateRemote`'s armed write watches, whose ~2 s wait has usually closed; a create's waiter is an
   ordinary `hub.Observe` callback that stays armed for the caller's whole budget, so the post *is*
   the designed seam here.
3. **One claim, shared with every other terminal.** The handler's `responded` flag became an
   interlocked claim, so "did anybody answer" is a race-free question across the chain's thread and
   the disposing thread, and `PostCreateVerdict` falls through to the parent when this hub's own post
   is refused — claim-then-VERIFY, because claiming the gate is exactly what disables the NACK
   (#3196, one lane over). 🚨 "Refused" includes `MessageDeliveryState.Ignored`, not only `Failed`:
   the storm breaker and the aggregate shedder return `Ignored` **without enqueueing anything**, so
   reading it as carried would claim the gate, skip the parent, and drop the verdict on the floor.
   `MessageHub.TryDeliverNackInProcess` already rejects exactly that pair.

4. **It survives the translation to an exception.** The sanctioned caller's failure surface is an
   `Exception`, not a response object, so `NodeCreationFailure.ToException` stamps the whole
   `MeshNodeError` on `Exception.Data` under `NodeErrorKey` and the owner NAMES itself in the
   sentence as well. A requester is usually in another process and sees none of the owner's log; a
   verdict it can neither switch on nor attribute is only half delivered.

🚨 **What the code claims here is narrower than on the patch leg, deliberately.** `OwnerDisposing`'s
enum contract says "provably NEVER applied", which is true of a patch NACKed at handler entry. A
create is not that shape: the row may already be written when the hub goes. So the create leg's NACK
claims only what is true — *this activation went away owing the verdict; it did not complete the
create, and a re-drive against the fresh one is meaningful* — and says so rather than promising
rollback. A re-drive is safe whenever a caller chooses one: a create whose row DID land is answered
`NodeAlreadyExists`, a definite verdict, so a retry can never write a second row.

### 🚨 No automatic re-drive ships, and the reason is measured, not stylistic

The obvious symmetry — re-enqueue the way `MeshNodeStreamHandle` does for a patch — was written twice
and is not in the change, because neither site can keep the promise:

| candidate site | why not |
|---|---|
| the upsert's own `DispatchInnerCreate` arm | **structurally unreachable.** The inner create is posted to THIS hub's address (the #981 note explains why it must be), so the only activation whose disposal can mint that NACK for it is this hub — and a hub past `DisposeHostedHubs` cannot take a re-drive. Unreachable code that looks like a recovery is worse than none: it reads as a covered case |
| `MeshService.CreateNode`, the sanctioned caller | **measured against the rig and it does not work.** Node CRUD executes on `portal/nodeops-{meshId}`, a stream-ROUTED address that is unregistered with its hub and is NOT re-materialised by posting to it. The re-post is answered `RouteMessage: NotFound … No node found at 'portal/nodeops-…'`, so the retry buys one extra round trip before the identical failure — a bound-widening band-aid |

Making that address re-form is its own change; until it does, a retry would be a promise the transport
cannot keep. What ships is the verdict — immediate, named, and structured — which is the Expectation
the issue actually states.

`CreateAnswersWhenTheOwnerGoesAwayTest` pins it in three cases, and its lever is a real
`INodeValidator` that never emits — the creation validators are run by `HandleCreateNodeRequest`
itself, so the park is on the seam the create actually traverses. (The issue records two failed
attempts to reproduce this by parking a partition root's primary stream: *"the root's `Version` never
advances after the post, so the create does not route through the parked hub at all."*)

| case | what it pins |
|---|---|
| `OwnerDisposedUnderTheCreate_AnswersOwnerDisposing_InsteadOfGoingSilent` | the verdict itself: code `OwnerDisposing`, `Path` naming the hub that went away |
| `TheSanctionedCallerIsAnsweredAtOnce_NotLeftToItsBudget` | that it survives the trip to `IMeshService.CreateNode`'s exception surface — code on `Exception.Data`, hub named in the words — inside `TestTimeouts.Quick` |
| `ACreateOnAHubThatStaysUp_StillSucceeds` | the control: same hub, same identity, same request shape, path not parked |

Measured on this repository: before the fix the caller emits **nothing at all** for the full 36 s
bound and the trail reads `HANDLER_ENTER → CREATE_CHAIN_SUBSCRIBED → HANDLER_EXIT state=Processed ⇒
(nothing)`; after it, all three finish in **0.9 s** and the sanctioned caller is answered in **132
ms** — the answer arrives at the disposal, not at a bound, which is the positive signal a pass needs.

### A create timeout cannot establish that nothing was written

The inner-create bound guarantees an answer to the upsert caller; it does not establish rollback.
The create handler persists the row before running post-creation handlers and sending its response.
A pending post-creation handler can therefore outlive that bound with the row already present.
The timeout reports an **unknown outcome**, never "NOT applied" or an unconditional safe retry.
`CreateTimeoutOutcomeTest` pins this with a real stored node and a held post-creation handler,
letting the production bound expire without altering its duration.

### 🚨 The recycle is by design, it succeeds, and it is NOT the defect

The disposer is `PackageInstaller.SettleRetypedRoot` — the installer's own ordered recycle of the
root it just retyped from its `Space` placeholder. It fires for every package whose root NodeType is
dynamic, which is **every plugin package** (`retypedRoot` is non-null iff `!rootTypeIsStatic`, and
`Store/Plugin` is dynamic — stated in `PackageInstaller.cs:92` and `PartitionTeardownCoverageGate`).

It is not a race, and it works: zero `root … never answered after its recycle` warnings, and the
same recycle appears 7–12× per bake in every run examined **including the one that SEALED**. A
package install is *supposed* to survive its own root recycling. What it cannot survive is work in
flight across that recycle never being answered.

Everything else was eliminated from code, not from a line's absence: stale-build convergence
(`Modules:AutoRecycleOnStaleBuild` is never set by the tester ⇒ the watcher offers, never disposes),
the overlay self-heal (needs a fault card), `RecycleNode` (one non-test caller — a circuit-only GUI
flow), and MeshWeaver.Plugins (posts no `DisposeRequest` outside tests and its MCP tool). The rebind
watcher is excluded by **ordering**: it fires on the root's *retype*, in the write stage, before the
release waves — while every observed disposal is *after* that package's own adoption.

Because ordering was the only discriminator, `SettleRetypedRoot` now logs its recycle at
Information. It previously logged only its *decline*, so the positive case was attributable to
nobody.

## Lifecycle requests on the node-operations hub reach a verdict by a DEADLINE (#6149, #6107, #6105)

The FOURTH outcome had a second home: the lifecycle handlers on `portal/nodeops-{meshId}`.
`HandleCreateNodeRequest`, `HandleCopyNodeRequest` and `HandleMoveNodeRequest` return `Processed()`
at once and owe their reply from a detached chain, and every leg of those chains — the existence
read, the partition bootstrap's probes, the write guards, a plugin-contributed `INodeValidator`, the
NodeType probe, the save, a per-node create inside a copy — is an observable some other component
supplies. The #981 backstop answers a chain that *completes* unanswered; nothing answered one that
simply went quiet. Production showed it three times in two days, on three request types, with one
trail:

```
ROUTED onTarget=True → HANDLER_ENTER → CREATE_CHAIN_SUBSCRIBED → HANDLER_EXIT state=Processed
… then nothing for the caller's whole 60 s
```

**The shared defect is a missing bound, not a missing reply.** `HandleDeleteNodeRequest` has always
bounded its stages at `MeshOperationOptions.Timeout` — rung 1 of the ladder, "the whole mesh
operation, as its CALLER bounds it", 30 s against the hub's 60 s request timeout. Create, copy and
move carried no rung-1 bound at all, so a silent leg produced silence until the CALLER gave up — and
nested, it was worse: a move's copy leg and a copy's per-node creates were bounded only by the hub's
default 60 s request timeout, the SAME bound their own caller holds, whose clock started first. The
inner verdict could never arrive in time (#6105's "the detached reply chain outlives the 60 s
RequestTimeout").

**The rule now holds for every lifecycle request:**

| Handler | Bound | What the stalled verdict says |
|---|---|---|
| Create | `Timeout` from handler entry, over the chain up to the written row | `Unavailable`, naming the stage: `authorship-source`, `existence-read`, `partition-bootstrap`, `write-guards`, `validators: <validator> (i/n)` (or `validators: resolving`), `nodetype-resolution`, `write-admission`, `write` — though `write-admission` normally answers first, with a definite refusal (see *A flood into one partition* below) |
| Create, after the write | the same deadline, as a VERDICT only — a post-creation handler still running is neither cancelled nor rolled back, because it may yet land its own writes | `Unavailable`: "written, a post-creation step had not finished, the outcome is unknown", naming what the leg was waiting at: `post-creation-handlers: resolving`, `… matching <handler> (i/n)`, `… <handler> (i/n)`, `… <handler> (i/n): discovering additional nodes` or `… <handler> (i/n): additional nodes` — a later completion or compensation is not answered twice |
| Copy | `Timeout` from handler entry | `Unknown` with the `Copy reached no verdict:` prefix, naming the stage and, for the create leg, how many of its target writes were made and when, which are still being written, and how many were withdrawn and where they waited (see *A copy that gives up starts no further write* below) |
| Move | ONE move-wide deadline, `Timeout` from entry; its delete pre-flight's ladder moved one rung inside it (`NestedTimeout` stage, then leg, then absence probe) so the pre-flight can still name the silent descendant first | `Unavailable` naming the stage (`delete-preflight`, `copy`) when nothing at the source was touched; `Unknown` with "the copy had already landed" when it stalls in `delete-source`; a copy that ANSWERED a failure carries the copy's own reason and transcript, never re-derived from the wording |

Each stage is also stamped on the request's fate trail (`CREATE_STAGE …`, `COPY_STAGE …`), so a trail
that ends early names the leg that was running instead of ending at `CREATE_CHAIN_SUBSCRIBED`.

**A copy that gives up starts no further write** (MeshWeaver#10467). Each target create of a copy has a
budget of its own, and it ends after the copy's. On a slow store the copy therefore answered "failed"
while most of its creates still waited for their turn, and they went on to write for seconds. The
copy's creates now carry the copy's group (`CreateNodeRequest.CopyGroup`, resolved by the mesh-scoped
`CopyCreateRegistry`). At the copy's deadline:

- a create that has **not started to write** is withdrawn, whether it is at a validator, waiting for
  admission, queued in the store's lane or still on its way to its handler. It never writes;
- a create that **is writing** finishes, and what it writes stays. The answer names it under "still being
  written", because it is given at the deadline and does not wait for that write;
- a create that had already been **answered with a failure** (a page the target refuses, say) is named
  under "failed". It does not end the copy: every create runs to its own verdict (#6951), so only the
  deadline can leave creates in flight;
- starting and being withdrawn are decided under one lock (`CopyCreateTurn`), so no create is both.

No budget changed. A withdrawn create logs no Error line of its own; the copy's line carries the stage
each one was waiting at. A repeated MOVE continues from the rows that are there (#6310). A repeated plain
COPY is refused, because its target exists. Pinned by `CopyThatGivesUpWithdrawsWaitingPagesTest`.

**What `existence-read` is, and what it is not** (MeshWeaver#7957). The stage opens with
`IStorageAdapter.Read(node.Path)`, made by the detached create chain once `authorship-source` (and the
relocation source) have answered. It stays the reported stage until `partition-bootstrap` is
entered, so two less common legs WRITE under the same name. The first is the Transient → Active
confirmation, which saves the confirmed node when the read finds a `Transient` node at the path.
The second is `PersistenceService.Read`'s legacy-user repair (`LegacyUserPartitionRepair`). For a bare,
one-segment partition-root path it runs in two cases: on a miss, and when the root found is an
upgradable stub (`IsUpgradableStubRoot`: Active, no NodeType, no content). In either case it reads
the legacy `User/{id}` twin and may write the partition root and a self-admin grant. Every other create takes neither leg, and for those the
stage is the read alone. On a Postgres host that read is a direct STORE read, never a hub hop:
the guard decorators (`SubtreeDeletionGuardStorageAdapter` → `MonotonicWriteGuardStorageAdapter` →
`VersionWritingStorageAdapter`) forward it to `PersistenceService`, which asks each partition
provider in turn (`Concat`); the Postgres provider's `PostgreSqlPathRoutingAdapter` picks the
schema's `PostgreSqlStorageAdapter`, whose `Read` is a leaf on the `pg-read:<provider>` I/O pool
(`IoPoolOptions.PostgresRead`, 16 per silo), wrapped in a transient-fault retry (3 retries,
200–800 ms backoff, and an Npgsql connect or command timeout counts as transient). The static and
in-memory providers answer synchronously; the embedded-resource provider is a pooled leaf too.
`AddPartitionStorageHubs`, which would turn the read into a routed `GetDataRequest`, is wired by no
host. Nothing on that path awaits, blocks or bridges outside the pool. The admission is
non-blocking on the subscriber's thread and the work runs on the thread pool, so a parked hub action
block cannot hold this stage. When the create took neither write leg, a stall here therefore means
one of four things: the read pool's
admission queue (all slots held by slower reads), the Npgsql connection pool, a database that does
not answer, or a starved thread pool delaying the leaf. The stage reading cannot tell them apart.
The pool's own wait gauges and the database's metrics for that minute can.

**The validators stage names the validator it is waiting on** (MeshWeaver#6391). The create runs its
`INodeValidator`s one after another (`Concat`), so `stalled at stage 'validators'` named every
registered validator at once. On memex.systemorph.com it fired ten
times in three minutes on one freshly booted pod, for System-written creates
(`Admin/_Notification/…`, `Admin/PlatformVersion/_Activity/startup-…`, `Doc/_Activity/import-…`),
and every core validator answers SYNCHRONOUSLY for a System write — so the reading could not even say
whether a validator was silent or the chain stalled before any was asked. The stage now reads
`validators: resolving` while the scoped validators are constructed (DI), then
`validators: <TypeName> (i/n)` from the moment the chain subscribes to each one, on both the stalled
verdict and the trail. A stall in `resolving` is a blocked construction, not a silent validator; a
stall on a named validator is that validator's read. `LifecycleRequestsAlwaysReachAVerdictTest`
pins it: the silent validator's type name is in the verdict, and the assertion fails on the code
before the change, which said only `validators`.

**The post-creation leg names what it is waiting on, too** (MeshWeaver#6391). Once #6421 was live,
the stalls stopped reading `validators` at all. Read on 2026-10-10 over 14 hours: 18 on the public
instance, on three pods, each in the six minutes after that pod's first process started, every one
`<path> was written, but its post-creation handlers had not finished within 30s`; none on
memex.systemorph.com over the same window. The targets were System-written creates again
(`Admin/PlatformVersion/_Activity/startup-…` first, then `Admin/_Notification/…` about every 70 s).
The fate trail of one of them ends `CREATE_STAGE write (+311ms) → CREATE_CHAIN_EMITTED (+365ms) →
CREATE_POST_HANDLERS_START (+365ms)` and then nothing, on a node-operation hub whose pump is idle.

No registered handler applies to those node types — not the four in `src/`, and not the three the
AI module registers, which are all for `User` — and for a node no handler applies to the leg does
exactly two things: it **resolves** every `INodePostCreationHandler` registration and it asks each
one's `Matches`. A handler a MODULE registered is a forwarding proxy at that point
(`ModuleServiceProxy`, [Live Module Update](../LiveModuleUpdate)), and every call on the proxy —
`Matches` included — first resolves the module's instance from the module's **own** container. So
whether an unrelated node's create can be answered depends on every module's container being able
to build its handler. That holds for every create in the mesh, whatever its type, and only until
the handler exists: a module container builds its shared instances one at a time, so the handler
waits behind whichever singleton of that module is under construction, and once built it is served
without waiting. That is why the stalls are a boot shape.

The stage is therefore refined as the leg enters each step, on the verdict, the log line and the
trail (`CREATE_STAGE post-creation-handlers: …`):

| Stage detail | What the leg is doing |
|---|---|
| `resolving` | DI construction of the handler registrations |
| `matching <handler> (i/n)` | asking registration *i* of *n* whether it applies (`Matches`) |
| `<handler> (i/n)` | running handler *i* of the *n* that apply (`Handle`) |
| `<handler> (i/n): discovering additional nodes` | asking that handler for its `GetAdditionalNodes` and enumerating them, before `Handle` is subscribed |
| `<handler> (i/n): additional nodes` | persisting that handler's `GetAdditionalNodes` |

**One deadline covers the write and this leg** (MeshWeaver#10510). A create whose admission, validators or
write took most of `MeshOperationOptions.Timeout` ends here as well, with handlers that were given only the
rest. When less than half of the budget was left, the log line is therefore a different one:
`… was written only after <written>s of its <budget>s, so its post-creation handlers had not finished in the
<left>s that remained …`. Look first at what was slow up to the write; a handler may still
have hung in the time it had, and `waiting at` names it. The plain line, `… had not
finished within <budget>s …`, means the handlers had at least half of the budget. Error telemetry carries a
line's template and never its values, so the two are told apart there as well.

`<handler>` is the type name, or for a module's proxy
`<registered type or interface> [module <name>, registration <index>]`, read from the module's
CURRENT generation on every call (the proxy outlives a live swap, which may change the implementing
class). It is taken **without
resolving** the instance (`ModuleServiceProxy.Label`): the wait is usually that very resolution, and
a proxy's runtime type is a generated class whose name says nothing. The validators stage uses the
same label, so a validator a module contributes is named the same way.

Pinned twice. `LifecycleRequestsAlwaysReachAVerdictTest` arms a handler that never completes and
reads its type name in the verdict. `ACreateNeverWaitsOnAModuleContainerUnderConstructionTest`
(MeshWeaver.Compiler.Pipeline.Test) loads a real module into its own container, parks its handler's
`Matches`, and creates a node of an unrelated type: the row is written and the verdict reads
`post-creation-handlers: matching INodePostCreationHandler [module …, registration …]`. After the
release the reply to that create carries the SAME `Unavailable` verdict (it was claimed at the
deadline and is not answered twice); only the next create is answered `Ok`. Its control, with
nothing held, succeeds on the first create.

The same test used to park the construction of one of the module's singletons and pin that the
create WAITED on the module's container — the DI container then in use built a container's shared instances
one at a time, so the handler behind the proxy could not be built meanwhile. That state no longer exists:
every shared instance of a module's container is built before the module is published (MeshWeaver#6542,
[Live Module Update](../LiveModuleUpdate) → "Built before published"), so the proxy only reads a built
handler. The test now parks a singleton of the NEXT generation inside its constructor during a live
swap and pins that a create is answered `Ok` meanwhile.

**Two things the repro corrected on the way.** Both come from the leg running INSIDE the chain's
`OnNext`, so a leg that parks its thread is still on the chain's stack when the deadline passes:

- **The chain's own deadline spoke a second time.** `Take(1)` completes the chain only when that
  `OnNext` returns, and Rx's `Timeout` holds an expiry back while an `OnNext` is in flight. So when
  the parked leg finally returned, the stalled fallback was delivered and logged as `reached no
  verdict — stalled at stage write`: a second Error line, for a create that was written and already
  answered, naming a stage that had finished. A stalled fallback after the node was emitted is now
  recorded on the trail (`CREATE_CHAIN_DEADLINE_AFTER_EMIT`) and is no verdict. This is also why a
  process that never returns from the leg shows the post-creation line ALONE, which is what all 18
  production readings show.
- **The 'outcome unknown' line could be written for a create answered `Ok`.** The deadline read the
  once-only gate, wrote the line, and only then claimed the answer; a leg finishing in between
  answered `Ok` under it. The deadline now claims first, so the line exists only for a verdict that
  is the create's answer. `PostCreationVerdictIsSaidOnceTest` makes the window deterministic: it
  releases a parked leg from inside the write of the line and gives it time to answer; the reply is
  the line's verdict, and with the old order it is `Ok`.

**What this does not establish.** The naming and the mechanism are pinned; what holds a module's
container during those boots is not. That the production wait is this one is an inference by
elimination (no handler applies, so nothing asynchronous is left to wait for), which the refined
stage on the next occurrence confirms or refutes in one line. The same three pods are the ones
[evicted as wedged from boot](../ReadingASiloEviction), their host never logged
`Application started`, and no log line carries a thread's stack. Until the dump of one of those
processes is read, a change that lets the create answer without the module's handler would decide
`Matches` on the handler's behalf, and a wider budget would only say the same thing later.

**Each validator gives EXACTLY ONE verdict, and the runner enforces it** (MeshWeaver#6391). The
`INodeValidator` contract is "emits exactly one `NodeValidationResult` and completes".
`RunCreationValidatorsObs` used to trust that, and two ways of breaking it went unnoticed:

- **A validator that answered and stayed subscribed blocked the rest.** `Concat` subscribes to
  validator *i+1* only when validator *i* COMPLETES. So a validator that answered `Valid` from a
  live read (a hot fold that never completes) held every validator after it. As the last one it held
  the create itself, until the create's deadline answered it as a stall at
  `validators: <that validator>`, although that validator had already answered. Now each validator's
  first emission is its verdict (`Take(1)` per validator).
- **A validator that completed WITHOUT a verdict counted as a pass.** `Concat` skipped it, and the
  create went ahead as though it had been approved. This is the #2742 fail-open, which
  [Access Control](../AccessControl) closed inside `RlsNodeValidator` alone. It is now closed for
  every validator: an empty completion refuses the create as `Unavailable`
  (`activity.node.create.validatorGaveNoVerdict`). The refusal names the path and the validator, and
  nothing is written. Unavailable, not `ValidationFailed`, because nothing objected to the request:
  the check was never established.

A validator that **never answers at all** is deliberately **not** given a bound of its own. The
create's deadline already answers it and names it (`validators: <TypeName> (i/n)`). A per-validator
timeout would only turn a stall into a refusal one rung earlier, and would leave the actual defect
in place: why that validator's read does not answer. The production stall that #6391 reports is
still open on that question.

Pinned by `CreationValidatorGivesExactlyOneVerdictTest` (MeshWeaver.Hosting.Test). One test arms a
validator that answers `Valid` and then never completes, followed by one that refuses: the refusal
arrives, and without the refusing validator the create commits. Another arms a validator that
completes empty: the create is refused `Unavailable`, the validator is named, and nothing is stored.
An unarmed control covers both. On the code before the change, the first two were answered only at
the deadline, as a stall, and the empty validator's node was CREATED.

**The deadline must release the hub after a prompt create.** Rx's absolute `Timeout` schedules a
`LocalScheduler.WorkItem` that can remain in its priority queue until the deadline even after the
subscription completes and disposes. Its fallback observable therefore captures only a small
create-stage tracker (path, budget, current stage), never the create handler's closure containing
the hub. The separate post-creation `Timer` likewise routes through a signal that clears its
callbacks when the post-creation chain ends. A CI `MeshHubDisposalLeakTest` root trace exposed the
former path as `LocalScheduler.WorkItem → Timeout.Absolute → Defer → create handler → mesh hub`.
Moving or widening the deadline would only shorten or hide the retention window; the callback
references themselves must be released.

The copy and move deadlines had the same chain, and the create fix did not reach them: each wrote
its fallback as a lambda inside the handler (`Defer(() => Throw(... moveStage ...))`,
`... CopyStageNow() ...`). C# hoists every captured local of a scope into ONE closure object, so a
lambda that reads the live stage shares the display class that also holds `hub`. All three now
build their fallback through one tracker (`LifecycleStageProgress` — operation, subject, budget,
current stage, and for the copy the outstanding target creates), whose `Defer` closes over the
tracker alone. `CreateDeadlineReleasesHubTest` and `CopyMoveDeadlineReleasesHubTest` pin all
three; the copy and move cases failed on the code before the tracker (negative control). `CreateDeadlineReleasesHubTest` keeps the deadline queued
while a real create completes, disposes the mesh and provider, and collects the hub. It passed with
the fix and failed on the pre-fix main commit with the hub still alive.

**Two defects the bound exposed, fixed with it:**

- **The copy subscribed a LONG-LIVED permission fold without `Take(1)`.** `CopyNodeRequest.
  PreserveAuthorship` (every move sets it) gates on `MoveEntitlement`, a fold that re-emits on every
  `AccessAssignment` change and never completes. Every re-emission re-ran the whole copy — a second
  create pass answering "already exists" over the first one's success — and the chain itself could
  never complete.
- **"Source node not found" was decided by a QUERY (#5856).** The copy finds its source in the
  caller's `path:{source} scope:subtree` query, which is eventually consistent; a source the index
  had not yet returned was reported `SourceNotFound` while storage held it, and a move's caller
  concluded its record was gone. The query still decides WHICH paths the caller may copy; the
  missing-source verdict is decided in an order that discloses nothing: first the caller's Read
  on the source (skipped only for the platform) — DENIED ⇒ "not found", UNDETERMINED ⇒ retryable,
  both whatever storage holds — and only for a caller who may read it, storage: absent ⇒
  `SourceNotFound`, stored ⇒ "the query has not caught up", retryable.
- **The move mapped its copy leg's failure by substring** — any message containing "not found" became
  `SourceNotFound`. It now carries the copy's own `RejectionReason`.

**What the deadline cannot establish.** A stalled stage's own work can still land after the verdict
— a write already handed to storage, a create already posted by the copy. The verdict says so ("read
the target before retrying"), which is the same honesty [A create timeout cannot establish that
nothing was written](#a-create-timeout-cannot-establish-that-nothing-was-written) asks of the upsert
lane. And the deadline answers WHICH leg went silent, not WHY: the production occurrences predate the
stage stamps, so their stalled leg is still unknown — the next one names it.

Pinned by `LifecycleRequestsAlwaysReachAVerdictTest` (MeshWeaver.Hosting.Test): a creation validator
that never answers, armed for one path, for a direct create, a copy whose target create stalls and a
move whose copy leg stalls — each answered inside the budget with the stage named, the move's source
left in place — with an unarmed control for create and move. Before the fix the three stalled cases
had no answer inside the window at all.

### A flood into one partition: admitted, then written (#7464)

**The incident.** One bulk import posted 9,400 part-creates into one partition at once; 7,875 of
them (84 %) were answered by the create deadline at stage `write`, "outcome unknown — read the target
before retrying", inside one 52 s window. The callers that issued that flood are bounded now
(MeshWeaver.Plugins #4566 for the content indexer's part writer, #7568 for `NodeCopyHelper`), but the
node-operations hub itself started every create's write the moment its checks passed. A store writes
a partition through a serial lane (the Postgres backend: one `SerialWriteLane` per partition schema),
so the flood queued INSIDE the store, where a write that has not started cannot be told from one that
is running — the deadline could say nothing but "unknown". Any caller that floods reproduces it.

**The rule.** Between `nodetype-resolution` and `write` a create now passes stage `write-admission`
(`CreateWriteAdmission`, mesh-scoped, registered by `AddIoPools`): at most
`MeshOperationOptions.CreateWritesInFlightPerPartition` (default 8) creates of one partition — its
first path segment — write at once (and at most `CreateWritesInFlightPerSubtree` of one subtree,
see "One hot subtree" below), the rest wait in FIFO order, and a slot passes on at the write's
first answer (the committed row), so the post-creation leg never holds one. A create not admitted by
its cutoff — one rung inside the deadline, `deadline − (Timeout − Nest(Timeout))`, i.e. 25 s into a
30 s budget, which leaves an admitted write the last 5 s — is refused BEFORE anything of it reached
the store: `Unavailable`, `activity.node.create.writeNotAdmitted`, "nothing was written. Retrying is
safe." That answer is definite, so it is no timeout terminal and is logged at Warning, not as a stall.
Other partitions never wait behind one partition's queue.

**What it does not do.** It adds no throughput: a partition still commits at its store lane's rate,
and a flood larger than `budget ÷ per-write cost` is still partly refused — now with a known outcome,
promptly, instead of an unknown one at the deadline. It does not re-drive the refused creates; the
caller decides whether to retry. And a write that was ADMITTED and then goes silent in the store is
answered by the deadline at stage `write` — as "nothing was written" when it was still queued in the
store's lane ("Queued in the store at the deadline" below), as "outcome unknown" when the store had started it.

Pinned by `BulkCreateFloodGetsAKnownOutcomeTest` (MeshWeaver.Hosting.Test): 1,000 creates posted at
once into one partition whose store commits one insert per 10 ms against a 3 s budget. Before the fix
712 of 1,000 were answered "reached no verdict … stage 'write'" and the store held up to 971 of the
partition's inserts at once; after it, none stalls, every refusal is `Unavailable` with "nothing was
written", the store holds at most 8, every Ok row is stored and no refused one is, the partition still
commits about 170 rows, and a create into another partition during the flood succeeds.
`CreateWriteAdmissionTest` pins the gate itself on a virtual clock.

### One hot subtree may not take the whole partition (#9339)

**The incident.** On the control instance (2026-12-17/18) the `Hosting` partition's write stage read
"8 writing, 162 waiting" for hours: review-verdict, triage and webhook-inbox creates were refused
"the write stage of partition 'Hosting' stayed saturated" (#9339, MeshWeaver.Plugins#7879), 7,513
creates in 24 h were withdrawn while still queued in a store lane (#9337), and single inbox creates
stalled at stage `write` (#9572). The Postgres backend had already given every top-level subtree
of a partition its own serial lane (MeshWeaver.Plugins#6607), so in the STORE a hot subtree held
back only itself. The admission in front of the store did not know that: it counted slots per
partition, a hot subtree's creates took all eight — queued one behind the other in that subtree's
single lane, each holding its slot while it waited — and every create into a quiet subtree waited
behind them until its cutoff refused it. The head-of-line block the per-subtree lane removed was
rebuilt one layer up.

**The rule.** A create also needs a slot of its SUBTREE — the path's second segment
(`CreateWriteAdmission.LaneOf`; `Hosting/Triage`, `Hosting/PlatformBuilds`) — at most
`MeshOperationOptions.CreateWritesInFlightPerSubtree` (default 2) of the partition's
`CreateWritesInFlightPerPartition`. A freed slot goes to the FIRST waiter whose subtree has room:
FIFO within a subtree, never a block across subtrees. Two per subtree keep one write running and the
next ready in its serial lane, which is all such a lane can use, and leave the other slots to the
partition's other subtrees. The refusal names the subtree:
"the write stage of partition 'Hosting' (subtree 'Triage') stayed saturated …".

**What it does not do.** It does not make a hot subtree faster: its creates are still refused with
"nothing was written" once its lane cannot take them in time, and the writer that floods it must
still be bounded (the round backoff of MeshWeaver.Plugins#7423, the write-embedding cap of
MeshWeaver.Plugins#7834). It stops that flood from refusing everybody else's creates.

Pinned by `HotSubtreeDoesNotStarveItsPartitionTest` (MeshWeaver.Hosting.Test): a store with one
serial lane per subtree, six creates into one subtree whose inserts each run past the 3 s budget, a
partition cap of 4 — and a create into a sibling subtree commits at once. Without the subtree cap it
is refused "stayed saturated" after about 1.5 s. `CreateWriteAdmissionTest` pins the grant order on a
virtual clock.

### Queued in the store at the deadline: withdrawn, nothing written (#7464)

**The residual.** After the flood fix, the creates that still ended "reached no verdict — stalled at
stage `write`" were SINGLE ones (2026-12-08 … 12-11): a webhook inbox create on the control instance,
a feedback event, a usage or budget record on a portal — admitted, then QUEUED in the store's write
lane behind a hot row whose statement ran into the 30 s command timeout, or waiting for a slot of the
store's write budget on a saturated process. When the deadline disposed the chain, the lane withdrew
the write before it ran — on 12-08 the row never landed — but the handler could not tell a queued
write from a running one and answered "outcome unknown, read the target before retrying".

**The rule.** The create subscribes its insert under a `StoreWriteTurn`
(`MeshWeaver.Mesh.Threading`), the ambient tracker a `SerialWriteLane` reports to: QUEUED when the
write enters a lane, STARTED when the lane invokes its leaf. When the deadline fires at stage `write`
and the turn is still QUEUED, `TryWithdraw` — decided under one lock against the lane's start check —
guarantees the lane never runs it, and the create is answered `Unavailable`,
`activity.node.create.writeWithdrawn`: "its write was still waiting for its turn in the store … it was
withdrawn and nothing was written. Retrying is safe." Logged at Warning as `[CreateNode] REFUSED …
withdrawn before it started`. Only a write the lane had STARTED (`CREATE_STORE_WRITE Started` on the
fate trail) keeps the "reached no verdict" answer, because it may have committed — and a write that
never reached a lane (a store with no lane, a write routed to another hub, so the ambient context did
not travel) keeps it too (`CREATE_STORE_WRITE NotQueued`): the turn degrades to the old answer, never
to a false "nothing was written".

**What it does not do.** It does not make the hot row's write faster or the queue shorter — that is
the store's own lane layout (one lane per top-level subtree in the Postgres backend) and the row's
size. It turns the unknown outcome of a write that never started into a known one, so a caller can
retry without a read, and the Error line `stalled at stage write` is left to writes that genuinely ran
past their budget.

Pinned by `QueuedCreateWriteIsWithdrawnTest` (MeshWeaver.Hosting.Test): a create queued behind a 6 s
hot-row write against a 3 s budget is answered `Unavailable` "nothing was written" (before the fix:
"reached no verdict … stage 'write'"), the path is absent after the hot write released the lane, the
lane never invoked the withdrawn insert, and the retry commits; the control — a create whose own
insert runs past the deadline — is still answered "reached no verdict" and its row lands.
`StoreWriteTurnTest` pins the turn on a real lane: queued → withdrawn → never invoked; started →
never withdrawn; never queued → never withdrawn; a closed turn tracks nothing.

**The state is on the Error line, not only on the trail (2026-12-14).** After this fix rolled, a
single webhook-inbox create on a portal still logged `stalled at stage write` — on a build carrying
the withdrawal, in the same 90 s as storage writes behind their flush bound on three pods of the
namespace. The withdrawal had worked (a queued create in the same partition, two hours earlier, was
refused "withdrawn before it started"), so the line meant STARTED or NOT QUEUED — but the fate trail,
the only place that said which, is not in the log store. Those are different defects with different
owners: a started insert that ran past 30 s points at the store or at the external embedding
round-trip the Postgres backend makes INSIDE the lane leaf; a write that never reached a lane points
at the path before the store. The Error line therefore carries it:
`[CreateNode] {Path} reached no verdict within {Budget}s — stalled at stage write; store write: Started (…)`
or `… store write: NotQueued (…)`. Pinned by the control case of `QueuedCreateWriteIsWithdrawnTest`,
which reads the logged line; the queued case asserts no Error line at all.

## What this is NOT

This section is about the STREAM-WRITE fix above (the base read that reached no terminal). The
lifecycle deadlines in the previous section ARE bounds, and deliberately so: they add the rung-1
bound those handlers were missing, which the delete always had.

**The stream-write fix is not a timeout, a retry, or a watchdog.** No bound moves; nothing is re-attempted; no poller is
introduced. The change is that a source termination which previously reached no handler now reaches
one. If you find yourself widening `LateResponseWatchBound` or adding a re-subscribe to "recover" a
write that never answered, the question to ask first is which of the three terminations your
subscribe does not handle.

**It does not make a no-op write fail.** A lambda that returns the node unchanged, or whose diff is
empty, is a legitimate and *successful* write: it completes the caller with the current node and
writes nothing. That has always been handled, on both the own and the remote path — "nothing changed"
is an outcome, not a reason to withhold a verdict. The gap was narrower and stranger: a write with no
base at all.

## Diagnosing a suspected case

1. **Symptom**: N concurrent writes to one path, N−1 completions, no error anywhere, and a
   settle/drain signal that never fires. The process is otherwise healthy.
2. **Look for the missing pair.** In the `MeshWeaver.Mesh.MeshNodeStreamHandle` channel a write logs
   `[UpdateRemote] BEGIN` and then either `POST-PATCH`, `NO-OP`, or an error. A `BEGIN` with **none of
   the three** after it is a write that never got a base.
3. **Confirm the mirror.** `Workspace` logs `disposed superseded remote stream … no declared holder
   remains` when it reclaims one. A reclaim interleaved with a `BEGIN` for the same path is the
   shape above.
4. Since the guard landed, this surfaces as a normal `OnError` naming the path and saying the write
   did not land — so a caller can re-issue it, and `ActivityWriteTracker` / the per-path queue
   release as they should.

## Related

- [Silent Completion](../SilentCompletion) — the general shape this is instance 3 of: an observable
  that completes without emitting is invisible to `.Timeout`, to `Catch`, and to every `SelectMany`.
- [Data Access Patterns](../DataAccessPatterns) — the one mutation API and its read counterparts.
- [CQRS and Content Access](../CqrsAndContentAccess) — why a write's verdict is the owner's commit,
  never a bound expiring.
- [Asynchronous Calls](../AsynchronousCalls) — `.Subscribe(onNext, onError)` as the house shape, and
  what a cold observable owes its subscriber.
- [Bounds Must Be Ordered](../BoundsMustBeOrdered) — the sibling rule for nested deadlines: an inner
  bound must be able to fire first, because it is the only one that knows what starved.
