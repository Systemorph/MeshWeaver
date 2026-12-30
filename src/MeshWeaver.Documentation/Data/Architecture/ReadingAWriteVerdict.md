---
Name: Reading a Write Verdict
Category: Architecture
Description: A failed cross-hub write names the site that minted its verdict. How to tell an owner that never answered from an owner that answered with its own timeout — they look identical to a user and lead to opposite investigations.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 11l3 3L22 4"/><path d="M21 12v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11"/></svg>
---

# Reading a Write Verdict

A cross-hub write through `GetMeshNodeStream(path).Update(...)` fails closed: on silence past its
confirmation window it faults rather than optimistically succeeding
(see [MeshNodeStreamCache](/Doc/Architecture/MeshNodeStreamCache)). Every user-visible failure
therefore arrives as the same thing — a `MeshNodeStreamException` in a log line — and the
investigation it should trigger depends entirely on **which site minted the error inside it**.

Get that wrong and you spend the day on the wrong hub. This page is the decision procedure.

## The exception is a formatted verdict, not a description

`MeshNodeStreamException` renders its structured `MeshNodeError` verbatim:

```csharp
// src/MeshWeaver.Data.Contract/MeshNodeError.cs
public MeshNodeStreamException(MeshNodeError error)
    : base($"MeshNode {error.Code} at '{error.Path}': {error.Message}")
```

So a log line has the shape `MeshNode {Code} at '{Path}': {Message}`, and **`Code` alone separates
the two investigations.**

## The shapes, and what each one means

| `Code` | Message shape | What actually happened | Where to look |
|---|---|---|---|
| `OwnerUnreachable` | `The owner of '…' returned no verdict for this update within Ns. The patch was posted and may still apply… Request trail: …` | The owner produced **no terminal at all**. The writer's late-response window expired. | The **owner's** activation: is it alive, mid-recycle, pinned dead? |
| `Unknown` | `{ExceptionTypeName}: {message}` — e.g. `TimeoutException: The operation has timed out.` | The owner **answered**, with a NACK carrying its own internal exception. | The owner's **ack chain**: which of its two internal bounds expired. |
| `NotFound` | `Node deleted` / `Node being deleted` from the owner, or `No node found at '…'. Closest ancestor is '…'` / `No node found at '…' — the node was deleted…` from the mesh | There is **no node** at the path: the owner refused a patch that met a deleted node, or the patch never reached an owner because the router resolved only an ancestor (or the address carries a delete tombstone). The router's answer is a `DeliveryFailure` stamped `NodeAbsent`, which the writer maps to `NotFound` — it never parses the sentence (#6626). An update racing a delete ends here. | Nowhere — the node is gone, and the verdict is terminal. Do **not** re-read the exact path: a point read of an absent node is answered by another routing NotFound and opens the storm-breaker on that path, which fast-fails a following write too. If the node is expected to come back, establish its existence with a `scope:children` listing of its parent first, then open its stream ([CQRS and content access](/Doc/Architecture/CqrsAndContentAccess)). |
| `AccessDenied` / `Deserialization` / `Validation` | `Access denied: …` / `Patch deserialization failed: …` / `Validation failed: …` | The owner answered with a classified application-level refusal. | The patch itself. |
| `OwnerDisposing` | `the owner's stream ended before this patch's commit echo arrived — … the write's fate is UNKNOWN; safe to retry …` | The owner **answered**: the stream its ack watcher was on completed before the echo — mirror eviction **while the hub lives**. The writer auto-retries it (a re-enqueue re-diffs, so a merge that did commit is a no-op). | The owner's **stream lifetime** (`ReclaimIfUnheld`, `SynchronizationStream.Dispose`), not its bounds. |
| `OwnerDisposing` | `owner activation disposing before the merge turn ran — the patch was NOT applied; safe to retry against the fresh activation` | The owner **answered from its ShutDown phase**: the patch was in flight when the owner hub tore down. This is the disposal NACK (`RegisterOwnerDisposingNack`), handed to the armed late watch directly; the writer's re-enqueue lands on the fresh activation. | The owner's **teardown** (`HubDisposalModel`): why did the activation go down under a live patch? |

The `Unknown` row and the classified owner refusals come from one classifier on the **owner**:

```csharp
// src/MeshWeaver.Data/DataExtensions.cs — ClassifyPatchException
_ => (MeshNodeErrorCode.Unknown, ex.GetType().Name),
…
return new MeshNodeError(code, path, $"{prefix}: {ex.Message}", ex.StackTrace);
```

That default arm is the only site in `src/` that mints a `MeshNodeError` whose message is
`{TypeName}: {message}`. **A `MeshNode Unknown at '…': TimeoutException: …` line is therefore proof
that the owner answered** — the writer's own no-verdict path cannot produce it, because it always
stamps `OwnerUnreachable` and always writes a long sentence with a request trail.

> 🚨 **`TimeoutException` in the message does not mean the write timed out.** It means the *owner*
> hit one of its own bounds and told you so. The word is the same; the failing component is not.

## The owner's two internal ack bounds

When the owner accepts a `PatchDataRequest` for a `MeshNode`, it does not ack immediately. It
watches for its own commit echo and then flushes durably — two bounded steps, and **both surface as
`Unknown` + `TimeoutException`**:

```csharp
// src/MeshWeaver.Data/DataExtensions.cs
var postSub = ArmPatchAckWatcher(
    stream
        .Where(c => ChangeContainsStampedWrite(...))   // identity-based echo detection
        .Take(1)
        .Timeout(TimeSpan.FromSeconds(20)),            // ① commit echo
    committed => hub.ServiceProvider.GetService<IPostCommitFlush>()?.Flush(committed.Value!),
    TimeSpan.FromSeconds(10),                          // ② flush bound — a WAIT bound on the ack, not a fate
    AckOnce, d => hub.RegisterForDisposal(d), hubPath, () => hub.IsShuttingDown, patchAckLogger);
```

`ArmPatchAckWatcher` subscribes the echo with all three arms (see "The ack watcher's completion arm"
below). **Only bound ① can mint the timeout NACK.** Bound ② no longer produces a verdict at all —
see "The flush bound is not a verdict" below.

**Which one fired is readable from the elapsed time** between the user's action and the log line:

- **~20 s** and a NACK `Unknown` + `TimeoutException` → ① the commit echo never arrived. The merge turn
  did not reach the stream, or the reduced stream's fan-out is starved. The write's fate is genuinely
  unknown: read the node's `Version` before retrying anything that accumulates.
- **~10 s after the merge**, a SUCCESS, and an owner-side `FLUSH_OUTLIVED_BOUND` warning → ② the commit
  landed and `IPostCommitFlush` (i.e. `StoragePostCommitFlush` → `storage.WriteAndPublishUpdated`) had
  not finished in 10 s. The write applied; the storage behind that owner is slow. This is the signal
  to read when a bulk operation drags — never a reason to retry the write.
- **~31 s** → neither: this is the writer's `OwnerUnreachable` window, and the `Code` will say so.

## The flush bound is not a verdict (#3112)

Reaching the flush at all means the owner's reduced stream emitted the echo **containing this write**:
the merge landed, the `Version` advanced, every mirror is already receiving the new state. Whatever
happens to the durable flush afterwards decides *when* the ack is posted, never *whether* the write
applied. Until #3112 the code disagreed with that: `durable.Take(1).Timeout(10 s)` fed the fault arm, so
a flush still queued at the bound became a NACK `Unknown` + `TimeoutException` — read by the writer as
`LATE_NACK_TERMINAL … the write did NOT apply and is not auto-retryable` and by its caller as a failed
write — and the `Timeout` also **disposed** the flush, cancelling a storage write that had been queued
for the whole bound and handing the row to the persistence sampler, which queued it again. Under the
congestion that made the flush slow, every slow flush became two writes and one false failure.

**The measurement.** MeshWeaver.Manufacturing PR #48, run 33623113056, `test-repos / Compile + render
node repos`: the gate's disposable mesh installs 37 upstream packages and, per installed NodeType,
re-seeds the sealed bake's prebuilt assembly through one cross-hub `Update` on the type's node. For
`Radzen/Gallery` the trace reads `ADVANCE_WITHOUT_HANDOFF … bound=5000ms` at +5 s, then at
+10.02 s `LATE_NACK_TERMINAL … code=Unknown … msg=TimeoutException` — the owner **answered**, ten
seconds after the post, which is the flush bound measured from an echo that arrived within
milliseconds. The seed logged `seeding Radzen/Gallery … did not complete — the sweep compiles it
instead`, the sweep compiled the type over the adoption stamp that had in fact committed, and the
consumption postcondition reported `adopted 101 of 102 … DECLINED: Radzen/Gallery`. The control arm —
Reinsurance run 33623801785, same seal, same bytes, minutes later — adopted `Radzen.zip 1/1`. Same
store, same code; only the queue depth differed. In the same failing log, `portal/nodeops` held a
`CreateOrUpdateNodeRequest` for 60 s (`[STALE-CALLBACK] … AWAITING`), which is the depth of the queue
the flush was sitting in.

**The shape now.** On the bound the owner acks **Success** — the commit is what "saved" means (#2661),
so this is the truthful verdict — logs `[PatchAck] FLUSH_OUTLIVED_BOUND path=… bound=10000ms` on the
`MeshWeaver.Data.PatchAck` channel, and **leaves the flush running**. The flush's own terminal then
finds the once-only gate claimed: an emission is a no-op; a fault is logged as
`FLUSH_FAULTED_AFTER_ACK` and the sampler — whose claim `StoragePostCommitFlush` releases in `Finally`
— stays the writer of record for that version. A flush that faults **inside** the bound still NACKs
with its classified code: a storage refusal is a fact the caller should hear; slowness is not a
verdict. `PatchAckTotalityTest` pins all three paths on a virtual clock.

Under a genuinely slow store the writer therefore sees the ack arrive late — `LATE_ACK`, the caller
completes with success — and `ADVANCE_WITHOUT_HANDOFF` at 5 s still says the successor diffed against
the mirror. That warning is now the one to read for storage pressure; it is not a failed write.

### Which wait a slow save sat in

`FLUSH_OUTLIVED_BOUND` says that a save is late, not why. When a save that took 10 s or longer ends, the
storage guard (`SubtreeDeletionGuardStorageAdapter`), which every write of a mesh node passes, logs where
its time went (#9572):

```
[StoreWrite] slow save path=… nodes=1 total=12400ms lane=0ms slot=11800ms store=550ms after=20ms elsewhere=30ms
```

| Field | The save was | Look at |
|---|---|---|
| `lane` | queued behind other writes of its own subtree | the write ahead of it: it has a line of its own if it was slow |
| `slot` | at its turn, but every write slot of the process was taken | the saves holding the slots, in any partition |
| `store` | in the backend, its change notification included | the backend's own line; for Postgres `[PgWrite] slow TURN` splits it further |
| `after` | answered, while the caller worked on the answer and still held the lane | the code composed onto that write |
| `elsewhere` | in no write lane | what runs before the store: routing, a hub's queue, the write guards |

It is a reading, not a limit: nothing is stopped by it. Pinned by `ASlowSaveSaysWhereItWaitedTest`.

🚨 **`store` contains the in-process change feed.** An adapter publishes its change notification before it
gives the lane and the slot back, and the feed calls its subscribers one after the other on that thread
([Change Feed Isolation](/Doc/Architecture/ChangeFeedIsolation)). The process-wide feeds let one callback
through at a time, so a subscriber that is slow on a change in one partition also holds a save in an
unrelated one. No bound applies to that work. It is one known way to a slow save with an idle database;
whether it was the cause of a given case is what this line and the backend's line answer.

## The writer of record does not drop a failed write

The persistence sampler is that writer of record, and until this fix its own store write was the
one place a committed state could still vanish. The sampler marks a state *requested* the moment the
hub accepts its `SaveMeshNodeRequest`, and the dispose-time flush (`FlushPendingOwnSave`) persists only
states that were never requested. So a sampled write that **failed** in the store — an outage, a
connect timeout — logged one warning and left its state marked as saved while the row stayed behind:
the change lived only in RAM, and a recycle reloaded the older row.

**The shape now.** A failed sampled write logs `[SaveMeshNode] the store write of … FAILED — the state
is not durable` at **Error**, and un-marks its own save (`PendingOwnSave.MarkWriteFailed`, matched by
reference, so a newer save that superseded it is left alone). The state reads as unsaved again and
is re-attempted by the next sampled save, by a paced retry (below) or, at the latest, by the dispose
flush — which first waits for the hub's last store write to **settle**, so a write that fails after
teardown began is still seen. The flush itself is attempted several times — see *A closing hub asks again* below. Pinned by
`AFailedOwnSaveSurvivesARecycleTest` (MeshWeaver.Graph.Test): the store fails the own save once, the hub
is recycled, and the fresh activation must serve the change from the durable row — with a healthy
store as the negative control.

**A quiet node is retried too (#9040).** "The next save or the dispose flush" covers a node that keeps
changing or whose hub goes away. A node that just reached its LAST state has no next save, and while
anything keeps addressing its hub there is no dispose. Measured 2026-12-24: one database read timeout
failed the save of a queue job's `Succeeded`; the live job was finished, the row still said `Running`,
and the queue's passes — which read their jobs through a query — tried to wake and then to reclaim the
finished job every few seconds for over ten minutes. Each attempt was refused by the queue's own
guard, so nothing ran twice, but the state existed only in RAM.

A store fault therefore schedules its own retry: `PendingOwnSave.ScheduleFailedSaveRetry` nudges the
sampler after 5 s, doubling to at most 5 min, 10 times per state (about 25 min). It is a nudge without
a snapshot, so the sampler stays the one poster, reads the newest state at its tick, and writes nothing
when a newer save went first. The Error line says which case it is: `retried in N s`, or `GAVE UP after
10 retries` — then only the next save or the dispose flush is left, and the store needs a person. A
deletion seal's refusal is not paced; it still waits for the seal's lift.

A shutdown neither waits for a pause nor loses the state with it. When the hub starts shutting down, a
pending retry is due at once (`PendingOwnSave.RetryFailedSaveNow`). The dispose flush alone would be too
late for a hub that is still waiting for an answer: a silo stop can dispose the write lanes before that
hub has finished quiescing. Pinned by
`AFailedOwnSave_OfANodeThatNeverChangesAgain_StillReachesTheStore`, `AFailedOwnSaveIsRetriedPacedTest` and
`APendingRetryAtASiloStopTest`.

**A closing hub asks again (#9034).** The dispose flush used to be ONE attempt, so a second store
failure while the hub closed lost the state: the change was acknowledged, the next activation loaded the
older row, and the log held one `[DISPOSE-ACTION] … faulted` warning without a version. The closing
hub's save is now attempted again after short pauses (`ClosingSavePauses`), and no attempt starts later
than `ClosingSaveWindow` after the first failure, because the next activation may already be running. The
attempts are part of the flush, so a silo stop, which waits for the flush, waits for them within its own
limits. A write that meets a closed lane, or that a deletion refuses, is not attempted again. A state that
is given up is an Error naming path and version: `the closing hub of … could not save version=N.` It ends
in `NOT SAVED` when the store cannot hold the state, and in `NOT CONFIRMED` when any write of it was
cancelled, timed out or lost its connection before the store answered: it may have committed first, so read the
stored version before counting a loss. A database driver wraps the last two in its own exception, and they count
too. An answer from the server, a refused connection and a write that never started leave no doubt, and stay
`NOT SAVED`. A search for losses must look for BOTH texts. Pinned by `AStoreThatFailsTheClosingHubToo_IsAskedAgain_SoTheChangeIsKept` and
`AClosingHubsSaveIsAttemptedAgainTest`.

**A state the store already holds is not written again, and never called lost (#9684).** A remote update is
stored by its own write, so the hub drops its second save of the same state. It used to drop it without telling
its tracker, and `PostCommitFlushRegistry` forgets a stored version after 30 s. A hub that closed later then
wrote the state once more, and when a stopping replica had already closed the write lane the line said
`NOT SAVED` about a version stored minutes earlier. The dropped save now counts as persisted, but only when the
store itself answered for that version (`PostCommitFlushRegistry.IsStored`): a claim, whose write may still
fail, is no proof. Pinned by `AStateTheStoreTookLongBeforeTheStop_IsNeitherWrittenAgainNorCalledALoss`, with
`AStateNewerThanTheStoredOne_IsStillCalledALossWhenTheLaneIsClosed` as the counterpart.

A hub can also stay open longer than the replica waits while no write is running or queued, for example because a
hosted hub holds it. A state that commits in that time is stored at once and does not wait for the last flush
(`AStateCommittedWhileAHostedHubHoldsTheCloseOpen_IsStoredBeforeTheHubHasClosed`). What remains is a state that
commits after the lanes have closed: nothing can store it, and `NOT SAVED` is then true.

**A refusal by an in-flight deletion is not a store fault, and is logged at Information.** When the
write fails with `SubtreeDeletionInFlightException`, the node or a subtree containing it is being
deleted, and the refusal is the designed outcome of that race ([The Recursive-Delete
Drain](../RecursiveDeleteDrain)). The guard that refused it already logs `[SubtreeDeletionGuard] REFUSED
write` at Warning; the save handler's own line drops to Information, and its handling is unchanged
(pending again, re-attempted, or nudged once the seal lifts). If the delete commits, the pending state
is moot; if it aborts, the re-attempt runs as above and a failing dispose flush is still reported. At
Error, an agent thread asked to delete the space it lives in raised a log incident and a ticket for a
correct outcome (#7887; #6953 before it). `MeshDataSourceExtensions.SaveFailureLevel` holds the
decision, pinned by `SaveFailureLevelTest` (MeshWeaver.Graph.Test).

**One write at a time, in order.** A re-attempt follows a failed write quickly, so an OLDER write still
in flight could otherwise land after the newer one — or after the dispose flush — and roll the row
back: the file-system adapter's pool runs writes concurrently and its backend has no conditional
write to refuse the stale one. Every own write and the dispose flush are therefore queued on
`PendingOwnSave.Enqueue`, which starts a write only once the previous one has terminated (either way)
and replays the write's own outcome to its caller. The queue is a chain of eagerly fed
`ReplaySubject`s — the `IoPoolExtensions.Run` shape — so no connection handle is left unowned, and the
flush joins it simply by being the last entry. Pinned by `OwnWritesAreSerializedTest` (same file).

**A queued sampled write that a newer queued state supersedes is skipped (#9034).** Serial order
has a cost when the store is slower than the node changes. The sampler queues one whole-row write per
sampled state, every 200 ms while the node changes, and the PostgreSQL adapter runs one partition's
writes one at a time on a serial lane. Under that load the queue grew by one write per sample, and
every write ran in order, although each is a whole snapshot that the next one replaces.

On the control instance (2026-12-17, 11:00–15:15Z), agent thread nodes under one partition reached
queue depths in the hundreds. The database spent its CPU on states nobody would read. Each pod
shutdown then failed the whole backlog, each queued write with
`ObjectDisposedException: Write lane … was disposed before this write's turn`. That produced one
`[SaveMeshNode] … FAILED — … A newer save of this node already superseded it.` Error per queued
version: 94,042 of 94,711 such lines in eight hours, in bursts that match the pod shutdowns.

`PendingOwnSave.Enqueue` now takes the version a sampled write persists. At its turn, a write is
skipped when a LATER queued write of a state at least as new exists. The skipped state is covered by
that later write, and the dispose flush still writes whatever was not persisted. The rule is narrow on
purpose:
- a later re-post of an OLDER state never supersedes a newer one;
- the dispose flush is never supersedable.

Pinned by `SupersededOwnWritesAreSkippedTest` (same file).

**The dispose flush reads the store, not only what the sampler saw.** The sampler tracks what the
REDUCED own-node stream emits, and that stream lives on its own `sync/` hub, beside the MeshNode
store's `sync/` hub. An own write is an `UpdateStreamRequest` queued on the store's hub, and the
host's DisposeHostedHubs phase disposes both hubs in parallel. When the store's hub is scheduled late,
the reduced stream's hub is gone before the write commits: the store holds the new state, the
reduced stream never emits it, and a flush that trusted the tracker alone wrote the older state. The
fresh activation then served that older state with nothing logged. This is how a kernel run failed
at host shutdown stayed Running (the intermittent `KernelHostDisposedMidRunFailsTheRunTest` timeout):
the executor writes the Failed verdict at the first instant of teardown, and on a loaded runner the
verdict reached the store after the reduced stream had been torn down.

By the ShutDown phase every hosted hub has drained its queue, so the store holds every write it
accepted. `FlushPendingOwnSave` therefore reads the own node from the store and adopts it when its
version is strictly newer than both the tracked state and the persisted snapshot
(`PendingOwnSave.TrackCommitted`). A state the sampler already saw, or one loaded from storage, is
never adopted, so a load is still not echoed back. Pinned by `KernelVerdictOutlivesOwnStreamTeardownTest`
(MeshWeaver.Graph.Test), which parks the store's hub until the reduced stream's hub has finished
disposing and then releases it, so the verdict commits late on every run. Without the fix it fails
exactly as the intermittent failure did.

## The ack watcher's completion arm (the gap closed by #3033)

`postSub` used to subscribe with **`onNext` and `onError` only**. If the filtered stream *completed
without emitting* — which `SynchronizationStream.Dispose` does by calling `Store.OnCompleted()`, and
which mirror eviction can do while the hub still lives — then `Take(1)` ended empty, the `Timeout` was
cancelled, **neither arm ran, and no ack was ever posted**. The writer then waited out its full
window and reported `OwnerUnreachable` for a write the owner may already have committed. This was the
exact defect fixed on the *writer* side by `RequireBaseState`
([Write Verdict Totality](../WriteVerdictTotality)), one hub over; `RegisterOwnerDisposingNack` covered
a *disposing hub*, not a stream that completes while the hub lives.

The watcher is now armed through one pure composition, `DataExtensions.ArmPatchAckWatcher`, built on
the `WhenCompletesEmpty` operator — "run this callback if the source completes without ever having
emitted" — so every path posts exactly one terminal:

| Path | Verdict |
|---|---|
| commit echo arrives, flush emits | `Success` — posted once, on the flush's emission |
| **echo stream ends without the echo, owner alive** | NACK `OwnerDisposing`, message `the owner's stream ended before this patch's commit echo arrived — … the write's fate is UNKNOWN; safe to retry …` |
| **echo stream ends without the echo, owner shutting down** (`hub.IsShuttingDown`) | **nothing from the watcher** — the ShutDown-phase disposal NACK (`RegisterOwnerDisposingNack`) is the verdict; see the third point below |
| flush ends without emitting | `Success` — `IPostCommitFlush.Flush` is contracted to complete empty for entity types it does not persist, so the in-memory commit is the durable state (the same verdict as when no hook is registered) |
| **flush outlives its 10 s bound** | `Success` on the bound, `FLUSH_OUTLIVED_BOUND` logged, the flush keeps running (#3112 — see "The flush bound is not a verdict") |
| the echo stream faults, or the flush faults inside its bound | NACK with `ClassifyPatchException`'s code (the echo bound's timeout stays `Unknown` + `TimeoutException`) |

Three things about that shape are load-bearing:

- 🚨 **The completion arm is guarded on "no emission was ever observed".** A bare
  `onCompleted => AckOnce(false)` would NACK every *successful* write: on the happy path `Take(1)`
  emits the echo and completes immediately, while the inner flush is still in flight, and `AckOnce`
  latches — the completion arm would win the race against the flush's later `AckOnce(true)`.
  `WhenCompletesEmpty` fires only for a completion that no emission preceded.
- **`OwnerDisposing`, not `OwnerUnreachable` and not a new code.** A stream ending under a live patch
  *is* the owner's stream going away, which is what the code means; it is the code the writer
  auto-retries (bounded — `MaxOwnerDisposingReenqueues`), and a re-enqueue re-runs the update lambda
  against the **fresh** state and re-diffs, so a merge that did commit before the stream ended becomes a
  no-op. (Once a later write of the same queue has started, the re-enqueue sends the first patch again
  instead, tied to the version it was based on — [The Node Stream Cache](../MeshNodeStreamCache), #9206.)
  "Fate unknown, safe to retry" is the honest verdict — and because the timeout verdict stays
  `Unknown`, the two are separable by `Code`.
- 🚨 **The completion arm stands aside when the OWNER is shutting down** (`hub.IsShuttingDown`, passed
  to `ArmPatchAckWatcher` as `ownerIsShuttingDown`). An owner hub's teardown completes the very same
  stream — its sync hub disposes in the `DisposeHostedHubs` phase and `Store.OnCompleted()`s — but that
  completion is not the eviction case, and answering it from the watcher broke both teardown-NACK tests
  on 2026-09-02 (`LateNackReenqueueTest`, `NackReachesTheWaiterDuringTeardownTest`). Two defects in one
  claim of the once-only ack gate: **one phase too early** — a hosted hub leaves its parent's registry
  only in its ShutDown phase ([Hub Disposal Model](../HubDisposalModel)), so a "safe to retry against
  the fresh activation" minted at DisposeHostedHubs sent the writer's immediate re-enqueue into the
  *dying* activation, which rejected it `ShuttingDown`, and the write failed `Unknown`; and **the wrong
  transport** — `hub.Post` from a hub past Quiescing is dropped under a whole-mesh teardown, and with
  the gate already claimed the disposal registrant's direct `ILatePatchVerdictSink.Dispatch` (the one
  route that still reaches the armed waiter) was skipped, so the caller burned its whole verdict budget
  in silence (#2778's shape again). The ShutDown-phase `RegisterOwnerDisposingNack` — registered on the
  same hub, total for a disposing hub — therefore owns the verdict for a patch in flight at owner
  teardown, and the watcher's arm fires only while the owner lives.

The generic deferred path (`ApplyJsonMergePatchAndUpdate`, non-MeshNode data hubs) had the same gap
twice over — its initial `stream.Take(1)` read had *neither* an error nor a completion arm, and its
`Skip(1).Take(1)` echo watcher had no completion arm — and is closed by the same two seams. An empty
initial read NACKs `OwnerDisposing` with `the patch was NOT applied` (there the write provably never
ran).

## "Nothing to change" is not a success after a store refusal (#10282)

When the store refuses a write, the writer hears the refusal, but the owner keeps the refused state in
memory and every mirror carries it. A writer that then repeated the same change found nothing to change
and was told **Success**, although no store had ever taken the write. The two places that decide
"nothing to change" are the writer's own no-write exits (`UpdateRemote`) and the owner's
`PATCH_MERGE_NOCHANGE`.

`PostCommitFlushRegistry.NoteRefused` now marks the path, at the owner when its flush faults and at the
writer when the owner answers `Unknown`. While the mark stands, neither place takes its shortcut: the
patch is committed and flushed like any other, and the store's answer is the writer's answer. The next
write the store takes removes the mark.

**One gap is known.** The writer's mark lives in the writer's process. A writer in another process that
never heard a refusal itself, and whose change is already in its mirror because someone else's refused
write put it there, still finds nothing to change.

It is left open on purpose: it needs a lasting refusal, an identical change and a writer that heard no
refusal, which is too rare for an added round trip. Should it ever be seen, the outline is: a mirror
already knows the version the change feed announced as stored (`Workspace.AnnouncedVersionFor`). A
writer that finds nothing to change on a mirror NEWER than that version, or with no announced version,
asks the owner with an empty patch instead of completing; the owner then answers by the rule above. That
patch must carry no audit stamp, or every repeated save would mint a version. This is untried.

`AStoreRefusalOfAnUpdateIsAnsweredTest` pins both places, and
`AStoreRefusalOfAnUpdateIsAnsweredAcrossSilosTest` pins two processes writing the same node at once.

## A tool's "landed" is the verdict, never a read-back (#6635)

The MCP `patch` and `update` verbs (`MeshOperations`) answer `Patched:` / `Updated:` on the owner's
commit verdict — what `IMeshService.UpdateNode` emits — and nothing else. That verdict is total: the
owner acks only after its identity-gated commit echo and only when every key merged (a partial or
total three-way refusal is a `Conflict` NACK), and every refusal, early or late, faults the call.
The version printed beside the answer is read from the live mirror for display only and can never
turn a landed write into a failure.

Until #6635 the verbs confirmed instead by re-reading the caller's own fields from the LIVE node.
That asks a different question — "does the node *still* hold my values?" — and a field another
writer legitimately consumes answers it "no". Measured on the control instance: a patch carrying a
review and `requestedAction: PostReview` committed at v279, the item's control plane cleared the
intent at v281 63 ms later, and the tool answered *"did not land within the confirmation window …
retry"* after 10 s — inviting a retry of a non-idempotent request that had already been accepted.
`AConsumedIntentIsNotALostWriteTest` pins it with an owner-side watcher that clears the intent the
moment it lands; on the read-back confirmation it is red on its first round with that exact message.

## Procedure

1. **Read the `Code`, not the prose.** `OwnerUnreachable` and `Unknown` lead to different hubs.
2. **Measure the elapsed time.** It names which bound expired.
3. **Read the node's `Version`.** If it advanced, the write landed and only the ack failed — do not
   retry a non-idempotent write.
4. **Only then look at the owner.** For `OwnerUnreachable`, ask whether the activation was alive at
   all; for `Unknown` + `TimeoutException`, ask what kept the commit echo from the owner's reduced
   stream for 20 s (the flush bound cannot produce this code any more — a slow flush is a
   `FLUSH_OUTLIVED_BOUND` warning beside a successful write).

## See also

- [MeshNodeStreamCache](/Doc/Architecture/MeshNodeStreamCache) — the write path, its serial queue,
  the late-response registry and the fail-closed verdict.
- [Durable But Unreadable](/Doc/Architecture/DurableButUnreadable) — the other way a write's durable
  state and its reported outcome disagree.
- [Debugging Message Flow](/Doc/Architecture/DebuggingMessageFlow) — finding the exact broken edge
  once you know which hub to inspect.
- [CQRS and Content Access](/Doc/Architecture/CqrsAndContentAccess) — why the index can answer while
  the owning per-node hub cannot.
