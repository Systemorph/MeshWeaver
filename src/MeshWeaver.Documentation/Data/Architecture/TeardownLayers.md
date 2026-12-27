---
NodeType: Markdown
Name: "Teardown Layers — work finishes, nothing is forced"
Abstract: "The mesh tears down in two layers: the APPLICATION layer (activities, pooled I/O, handler turns) is drained first and given the chance to finish its job; the INFRASTRUCTURE layer (hubs, action blocks, scopes) goes down behind it. Nothing is cancelled on entry and nothing is torn down out of band: a unit of work that stops making progress is detected by a stall budget, cancelled once cooperatively, and reported at Error with everything a reproduction needs. Why the forced teardown was removed, what the five stall verdicts are, and what production measured."
Icon: "<svg viewBox='0 0 24 24' xmlns='http://www.w3.org/2000/svg'><rect width='24' height='24' rx='4' fill='#00695c'/><path d='M5 8h14M5 12h10M5 16h6' fill='none' stroke='white' stroke-width='1.8' stroke-linecap='round'/></svg>"
Thumbnail: "images/DataMesh.svg"
Authors:
  - "Roland Buergi"
Tags:
  - "Architecture"
  - "Disposal"
  - "Lifecycle"
  - "Operations"
---

# Teardown Layers — work finishes, nothing is forced

> **The rule.** A teardown lets the work the mesh has accepted **finish its job**, and it never
> pretends to be done while that work is running. Two layers go down in order: the
> **application layer** — activities, pooled I/O, handler turns — is drained first; the
> **infrastructure layer** — hubs, action blocks, scopes — goes down behind it. Nothing is
> cancelled on entry. A unit of work that has **stopped making progress** for one stall budget is
> *wedged*: it is cancelled once, cooperatively, and reported at **Error** by name with the
> evidence a reproduction needs. A unit that ignores that is reported again and left behind so
> the process can exit — but the hub that owns it stays honestly *pending*, it never signals a
> completion that is not true. **Forced teardown does not exist.**
>
> The hub-level mechanics are in [Hub Disposal Model](/Doc/Architecture/HubDisposalModel); the
> mesh-level order in [Mesh Lifecycle](/Doc/Architecture/MeshLifecycle); the pool drain in
> [Controlled I/O Pooling](/Doc/Architecture/ControlledIoPooling). This page is the policy those
> three implement, and the evidence that fixed it (maintainer directive, 2026-09-04).

---

## Why forced teardown was removed

Until 2026-09-04 every hub armed an 8 s watchdog on `Dispose()`. When the disposal state machine
made no progress for 8 s the watchdog ran the teardown **itself, from its timer thread**: hosted
hubs disposed, callbacks cancelled, registered cleanups run, message service stopped, `Dead`
signalled — while the turn that had wedged the hub was still executing on the action block. Two
things were true of that design and both were measured:

- **It lied about completion.** A parent whose child was force-torn-down advanced to its own
  `ShutDown` phase against a subtree that was mid-flight. In `MeshWeaver.Graph.Test`, the
  `OwnerDisposing` NACK for a patch in flight at teardown could only be minted **after** the force
  had fired, so the waiting caller's whole budget was "the watchdog plus two seconds" — and a
  loaded CI shard lost those two seconds (run 33847949620).
- **It ran in production dozens of times per shutdown, and while serving.** Loki on the public instance
  (2026-08-29 → 09-03) shows `DISPOSAL DEADLOCK DETECTED: Hub sync/… (last progress: sync/… →
  ShutDown). RunLevel=ShutDown` followed by `[FORCE-TEARDOWN] … out-of-band teardown complete
  after 22706ms`, on sync-stream hubs and on the node hubs above them (`AgenticBusiness/Handbook`,
  `app/Northwind`, `rbuergi/OpenStreetMap/Examples`), including at 16:24 on a pod that was not
  shutting down at all. Each of those was a hub reported disposed with work still holding it.

The replacement is a **stall detector** that observes and reports. It keeps everything the
watchdog got right — it measures a stall, re-armed on every `RunLevel` transition anywhere in the
subtree, so a slow nested teardown never trips it (#1701) — and it stops doing the one thing that
was wrong: it performs no teardown. See the verdicts below — and
[Reading a Disposal Stall Verdict](/Doc/Architecture/DisposalStallVerdicts) for what each field of
the snapshot they print actually measures.

---

## Layer 1 — the application layer drains first

| Work | Where it is tracked | Progress signal | Grace | Kill |
|---|---|---|---|---|
| **Activities** (`RunActivity`) | `ActivityTracker` — one `ActivityRunHandle` per run, labelled with its activity path | `handle.Progress()` on every `ctx.Log(...)` line the run appends | `ActivityStallBudget` (8 s) of **no progress** | the run's cancellation token — the same one a user's cancel request trips |
| **Pooled I/O leaves** (`IIoPool.Invoke/InvokeStream/InvokeBlocking`) | the pool's gate permits and blocking-idle event | a leaf completing (a permit released) | `IoPoolOptions.DrainGrace` (8 s) of **no completion** | `_poolCts` — the pool token linked into every leaf |
| **Handler turns** | the hub's action block (`MessageService`) | a turn completing (`TurnsCompleted`) or a `RunLevel` transition | `DisposalWatchdogTimeout` (8 s) of **no progress** | `CancelExecution()` — the token the handler was given |

The same number everywhere is deliberate: "no progress for 8 s" means the same thing at every
layer, and every grace is a **stall** bound, not a duration. A burst of ten short writes drains in
ten completions, a run that logs a line every second is waited for as long as the caller's outer
budget allows, a backlog of 800 accepted turns drains in 800 turns.

### Activities: `Quiesce`, not `WhenIdle`

`MeshTeardownExtensions.TeardownAsync` (production) and `MonolithMeshTestBase.DisposeAsync`
(tests) both start with `ActivityTracker.Quiesce(ActivityStallBudget)`:

```
idle?            → done at once, Clean
run progressing  → wait (the caller's timeout is the only outer bound)
run stalled      → RequestCancel() once   → listed in report.Cancelled  → Error
run ignores it   → after one more budget  → listed in report.Abandoned  → Error, and the quiesce
                                             no longer waits on it
```

`ActivityRunner` registers each run with `TrackRun(activityPath, () => cts.Cancel())` and calls
`Progress()` from the `ActivityContext.Log` seam, so a run that is writing its log is provably
alive. A run cancelled this way finishes `Cancelled` with the message *"Cancelled by teardown: the
run made no progress while the mesh was shutting down"* and the runner logs it at **Error** — it
is not the ordinary user-cancel outcome, it is a run that did not finish its job.

### Pooled I/O: grace, then cancel, then join

`IoPool.Drain()` used to cancel first and join second, so every in-flight write at teardown was
aborted the instant the mesh decided to go down. It now:

1. **Joins under the grace** — re-acquires the gate's permits one at a time, waiting up to one
   `DrainGrace` for *each*; every acquisition is a leaf that finished (or a free permit), and the
   clock restarts. Blocking leaves are waited for on their idle event under the same grace.
2. **Names what did not finish** — the permits it could not re-acquire are wedged leaves; their
   call sites are captured **now**, before the cancel erases them (`CancelledLeafSites`).
3. **Cancels** — which is also what ends the long-lived pooled *subscriptions* (change feeds hold
   no permit past their subscribe and have no job to finish; ending them is not a kill).
4. **Joins under the drain budget** as before, and reports the residual as before.

`IoPoolRegistry.DrainAll(out residual, out cancelledAfterGrace)` carries both lists; the teardown
report exposes them as `CancelledIoLeaves` / `CancelledIoByPool` and logs each at **Error**.

### A silo stop lets the grains' dispose flushes finish before the lanes go (#9543)

`MessageHubGrain.OnDeactivateAsync` starts its hub's dispose and returns at once: it must not park
the grain turn. The hub's dispose FLUSH, the final save of state that a failed or sampled save left
pending, therefore reaches its serial write lane only after the catalog has reported the grain
deactivated. `IoPoolSiloTeardown` stops last and used to dispose the registry right then, so every
such flush was refused with `Write lane '…' was disposed before this write's turn; the write did not
run`, and its pending state was lost. The control instance logged about 33,000 of these in 24 h
(2026-12-18), in one burst per pod stop.

The grain now hands its hub's `DisposalCompleted` to `IoPoolRegistry.TrackDisposalBeforeRelease`,
and the silo stop waits for every tracked disposal (`WhenTrackedDisposalsSettled`, 15 s) before it
cancels and joins the pools. A disposal still running at the budget is logged at Error by owner:
its flush is lost, and the log says so. Pinned by `DisposeFlushBeforeLaneDisposalTest`.

🚨 **What it tracks is the FLUSH, not `DisposalCompleted` alone (#9684).** The flush is a REACTIVE
dispose action (`RegisterForDisposal(Func<IMessageHub, IObservable<Unit>>)`), which `DisposeImpl`
fires and forgets so a hub never parks on its own final write — and `DisposalCompleted` fires
without it. Tracking `DisposalCompleted` therefore settled the stop's wait while the flushes were
still queued, and the lanes were disposed under all of them at once: the same refusal, one burst of
identical-millisecond `[DISPOSE-ACTION] … dispose action faulted` lines per pod stop, on a build that
carried #9543, with no teardown Error, because nothing tracked was still running (control, 2026-12-21
07:29Z and 07:59Z). `MessageHub.DisposeActionsSettled` now terminates once every fired dispose action
has terminated (completed, or faulted and logged), and the grain tracks
`MessageHubGrainDisposal.UntilFlushed` — `DisposalCompleted` AND that. A flush that hangs is held to
the same 15 s budget and named. Pinned by `DisposeActionFlushBeforeLaneDisposalTest`.

🚨 **The wait follows the QUEUE, not a clock (#9684, second cause).** The hubs of one partition
subtree flush through ONE lane, one write at a time, so a stop needs the length of that queue times the
store's latency. The wait was a flat 15 s, after which every write still queued was refused while the
lane was working through them. On a test cluster with a store that takes 1.8 s per write, twelve
acknowledged writes became eight stored ones after a stop of 15.1 s, the same length the control
instance showed in the stop that logged 18 refusals (2026-12-23 02:11Z). Three things changed:

- **`IoPoolRegistry.WhenAcceptedWritesSettled(standstill, cap)`** replaces the flat wait. It goes on
  while a disposal settles or a lane starts or ends a write, and gives up after 15 s in which neither
  happened.
- **It waits for the lanes too.** A patch from another process is saved by the owner's post-commit flush,
  which queues on the lane by itself; the hub's dispose finds that claim, has nothing left to write and
  settles while the patch still waits. After the disposals the lanes are closed to new writes and the
  ones they accepted run.
- **A hub that is being disposed saves at once.** The persistence sampler used to leave a write made
  during the quiesce phase to the dispose flush, which runs only when the hub has finished waiting for
  its answers (2 s, up to about 42 s when hubs that are themselves stopping owe them). It now writes on
  its next 200 ms tick, on the same per-node chain.

**The bound did not move: 45 s for `IoPoolSiloTeardown`.** The wait may use its own 15 s and at most half
of the 30 s join budget, so 30 s in all, and the join gets what is left, never less than 15 s. Whatever is
still queued then is refused and is LOST: nothing else holds it, and the next activation reads the older
row. The stop says so at Error, naming the hubs, the lanes with their counts, and the paths.

🚨 **One slow statement does not decide over the rest (#9684, third cause).** With the wait above live,
some replica stops still gave up on accepted writes. Each time ONE write was executing and nothing behind
it moved. The slow-write probe of the PostgreSQL adapter (`[PgWrite] slow WRITE … still in the database after
10s`) had a reading for the same replica, lane and time in every case: the statement was active on the server,
blocked by nobody, and waiting on `IO/DataFileRead`. No pool, lock or disposed hub was involved. The database
was reading from disk, and when the stop gave up those statements were 15 to 26 s old. Two rules made that a
loss:

- **A write that executes counted as a standstill.** The stop cancelled it after 15 s, although the store
  had it and was going to answer. Now the 15 s apply only while NO lane has a write on the store. With one
  executing, the wait runs to its cap (30 s), which is no longer than it could take before.
- **Writes of unrelated nodes waited for it.** The lane is serial so that one path's writes keep their
  order; that a whole partition subtree shares it only bounds the load. From the start of the stop's wait
  a write runs as soon as nothing ahead of it concerns its own path, an ancestor or a descendant
  (`SerialWriteLane.AllowOvertaking`). It still takes a slot of the write budget. Only a write that names
  its path can pass or be passed: `Run(io, path)`. A delete and a batch of several paths keep their
  place, and so does everything behind them.
- **A child's save waited for its parent's.** The rule above first held for every ancestor and descendant.
  The next reading found one stop that still lost a write: the save of a node read from disk for 30 s, and
  the accepted save of its child was queued behind it. Two saves of nodes that BOTH exist already may now
  pass each other. They are two rows. In PostgreSQL the upsert, the version-history row, the search text and
  the notification of a child's save touch the child's rows only and read nothing of the parent; the
  permission triggers derive from all committed rows, under locks of their own. Two replicas never had an
  order between such saves either, and a lane goes on to the child when the parent's save fails. A write says so by
  going down as a `StoredRowSave`, which `MonotonicWriteGuardStorageAdapter` declares only for a path this
  process has seen stored (read, resolved, or written with the store's answer in hand) and not deleted since.
  Everything else keeps the strict order: writes of one path, a parent or child being created (a move's
  copies included), whatever stands behind a delete, and any write nobody vouched for.

What this does not change: a statement that needs longer than the cap is cancelled and its state is lost,
unless the store committed it first. The database's own speed decides how often that happens. Pinned by
`OneSlowWriteAtASiloStopTest`, `ASlowParentSaveAtASiloStopTest`, `StoredRowSaveTest`,
`DisposeFlushBeforeLaneDisposalTest` and `SerialWriteLaneLifecycleTest`.

**The bounds around it.** The pod's `terminationGracePeriodSeconds` is 1800 s (`portal.drainSeconds` in the
Helm chart), most of it for the `preStop` drain. What binds this step is the portal host's
`HostOptions.ShutdownTimeout`, 90 s, which all stages of the process's stop share.

**What a caller is told.** A local write is acknowledged when it is committed in memory, so its caller has
already been told yes: that is why losing it matters. A caller on another silo is acknowledged after the
store has the write; when the owner's silo goes first it hears `OwnerUnreachable … NOT confirmed` after
31 s, whether or not the write landed. Pinned by `QueuedWritesAtASiloStopTest` and its two neighbours,
which stop a silo of a real cluster with writes on a lane.

### Handler turns: accepted work drains ahead of the shutdown

`MessageHub.Dispose()` no longer calls `CancelExecution()` on entry. The `ShutdownRequest` that
starts the phases queues FIFO behind whatever the hub had already accepted, and the pump drains it.
A turn that returns on its own is never cancelled.

The one exception is a hub that never finished **starting**: its `InitializeHubRequest` is the
hub's own bring-up, not work anyone handed it — intake is gated behind it, so no accepted turn
can depend on its result — and a bring-up still running when the owner tears down produces
nothing the owner will keep. That turn is cancelled on entry, so a hung initialization releases
the block at once instead of holding its whole ancestry pending for a stall budget; whatever was
parked behind its gates is answered `ShuttingDown` and reported (`[DISPOSE-DISCARD]`). The report
is an Error only when a waiter may take that answer as final. A self-addressed delivery, a
`[ReaskedOnShutdown]` request (`SubscribeRequest`), a request whose producer stamped
`ReasksOnShutdown` on it (`PostOptions.ReaskingOnShutdown()`: the node point read, every node
write's `PatchDataRequest`, an idempotent document append), a message the routing layer may not answer
(`[CanBeIgnored]`, a `DeliveryFailure`) or a REPLY to a request this address issued (#6791) is
re-asked or owed to nobody, and reports at Debug. The table is in [Retiring an Activation](../RetiringAnActivation) → *What is NOT a retirement*.

#### A turn reads a token, never the source behind it (#6958)

`CancelExecution()` runs OFF the action block — from the disposal of a hub that never finished
starting, and from the stall detector — while the turn it cancels reads its token ON the block.
The hub's `TurnCancellation` owns that rotation: each generation captures its token when its
source is minted, `CancelAndRoll()` claims the current generation with one atomic exchange, then
cancels and disposes it. A turn that read the generation just before the roll reads the captured,
now-cancelled token and stops cooperatively. It used to read `.Token` off the source itself, and a
turn landing between the swap and that read threw `ObjectDisposedException: The
CancellationTokenSource has been disposed.` out of `RunHandler`, logged as an unhandled exception
in the delivery pipeline of a `content-type-registration` hub torn down during its own bring-up.
Because the exchange is the claim, two concurrent rolls retire two different generations and
nothing on this path catches `ObjectDisposedException`.

---

## Instance singletons leave a pod when its drain BEGINS

Maintainer, 2026-10-04: "babysitter should be 1 process per cloud". The control instance's always-on
singleton hub, `Hosting/PlatformBuilds`, runs the PR babysitter and the PR steward's intake. After
each roll it sat on a DRAINING pod for up to 30 minutes, and reviews and passes stalled from 09:00 to
09:37. preStop polls `/drain` BEFORE SIGTERM, so nothing in the process knew the pod was leaving
until the grace period ran out.

- **`HostDrainSignal`** is a process-wide DI singleton. The first `/drain` probe from the pod's OWN
  `preStop` calls `Begin()`, and `WhenBegun` replays that once. Only an in-pod probe counts — a loopback
  peer with no `X-Forwarded-For`/`X-Original-For` — because the route is anonymous and reachable
  through the ingress, and beginning is permanent: any other caller only gets the report.
- **`config.RelocateOnDrain()`** opts a hub in as an instance singleton.
- **When drain begins**, that hub's grain hands its address off to another live silo through the
  same `MigrateOnIdle` hand-off as #5256. A 2 s watch on the grain's own scheduler does this, so it
  needs no message. Any delivery that reaches it in the meantime is refused retryably, as from a
  leaving host — but only while it can actually leave (a hand-off is under way, or another silo is
  Active). With nowhere to go (a single-pod instance, a survivor still joining) it keeps serving until
  SIGTERM, exactly as before the signal existed.
- **Every other hub stays.** The drain is waiting for exactly the sessions that hold the pod open.
  That is why this is not folded into `IsLeaving()`.

### Never onto another draining pod (#6865)

Orleans membership cannot tell a draining pod from a healthy one: a pod in its `preStop` drain stays
`Active` for the whole grace period. So when two old pods drained at once (memex-cloud, 2026-10-16,
12:25–12:49Z) `Hosting/PlatformBuilds` was handed from one draining pod to the other and straight back,
about every 2.2 s for 24 minutes. Each copy began a fresh FleetWatch pass, and its writes died with it
(`HubDisposedBeforeResponseException`, `DeliveryFailureException … RunLevel=Quiescing`), so the
`Ops/Status` rows went stale for the whole drain. Two defects combined:

1. **The target was chosen from membership alone**, so the other draining pod counted as a survivor.
2. **The target was spread with `string.GetHashCode`**, which .NET randomises per process. The two
   draining pods had no reason to agree, so each could keep choosing the other.

The fix is a cluster-wide drain signal plus a fixed ranking:

- **A draining silo announces it.** When `HostDrainSignal` begins, `ClusterDrainAnnouncer` calls
  `ISiloDrainNoticeGrain` once for every other Active silo. The grain is keyed by the recipient and
  placed on it with a placement hint. The silo announces again on every membership change while it
  drains, so a pod that joins mid-drain learns it too. That re-announcement fires on the real event
  and never on a timer. The call goes through the router's gated seam, so a host that has begun
  STOPPING asks Orleans for nothing.
- **Each silo keeps a `ClusterDrainRoster`**, the peers that announced their drain. It is pruned on
  membership changes.
- **`MessageHubGrain.AnotherActiveSilo` excludes every draining peer.** It ranks the rest by
  rendezvous hashing with a fixed hash (`DrainHandOffTarget`: FNV-1a 64 plus a mixer, over the
  address and the silo identity). Every process ranks the candidates for one address the same way.
- **When every other silo drains too, there is nowhere to go.** The address STAYS and keeps serving,
  the same as with no survivor at all. It does not move onto a pod that is also leaving. SIGTERM's
  `IsLeaving()` takes over from there.

**New activations follow the same rule (#9479).** `DrainAwarePreferLocalPlacementDirector` replaces
Orleans' prefer-local director for `MessageHubGrain`. A draining silo places a hub that is not up yet
on the silo this ranking names, so a node opened or recycled during a roll is served by the build that
stays. Hubs that are already up are not moved. Pod-bound grains stay local. It is a director and not a
placement filter, because a filter is part of the cluster manifest, which silos of two builds share
during a roll.

Placement is only half of it. Orleans asks a director only for a message that names no silo. A message
addressed to the draining silo from a stale directory entry (the hub there has just ended, and the sender
still remembers it) creates the missing activation on that silo directly. `MessageHubGrain.OnActivateAsync`
therefore applies the same rule: an activation that begins on a draining silo hands its address to the
silo that stays before it serves anything, and Orleans forwards the waiting messages. With no such silo
it is built where it is.

Remaining limit: pods that SIGTERM together without a `preStop` drain announce nothing. There the
hop is bounded and loud, as before.

Pinned by:

- `AnInstanceSingletonLeavesADrainingSiloTest`, a two-silo test. The singleton leaves the draining
  silo within seconds with no message, and the next message is answered from the live silo. An
  ordinary hub on the same silo stays. The test fails when the grain's check is removed.
- `AnInstanceSingletonWithNowhereToGoKeepsServingTest` — one silo, drain begun: the singleton stays
  and answers.
- `TwoSilosDrainingAtOnceTest`, a three-silo test. Two silos drain, and eight singletons on one of
  them settle on the survivor. None is ever placed on the other draining silo, and none moves again
  for four drain-watch ticks. With the fix reverted it fails.
- `AllSilosDrainingKeepTheirSingletonTest` — both silos drain, and the singleton stays where it is
  and answers. With the fix reverted it ping-pongs.
- `DrainHandOffTargetTest` — the score is a pinned constant, so it is the same in every process.
  The pick does not depend on the candidates' order.
- `RelocateOnDrainRegistersItsHubTest` — the opt-in registers its hub with the process's one signal.

### Onto the incoming build, never the outgoing one (#8765)

Excluding draining pods is not enough during a rolling update. The pods of the OUTGOING build that
have not begun to drain yet are still `Active` and not draining, so the rendezvous pick could hand a
singleton to one of them. It then moves again when that pod drains. Worse, when the incoming build
raised a package's platform floor, the outgoing pod cannot load the singleton's NodeType at all
(`… NOT RUN on this replica — package 'Hosting' requires platform ≥ …`). The address then sits on a
replica that serves nothing until that replica drains in turn.

Measured on the control instance, 2026-12-04: the pod hosting `Hosting/PlatformBuilds` began to drain
at 17:24:31Z. Its address went to a pod of the outgoing build, which logged the floor refusal at
17:24:42Z, and the fleet-watch sweep opened its next pass only at about 17:37Z, after that pod had
drained too. Two pods of the incoming build had been `Active` since 17:14Z and 17:20Z. The heartbeat
on every replica correctly filed the sweep OVERDUE at 17:28:44Z (MeshWeaver#8765). The alarm was
right: the sweep really did stand still for about 13 minutes.

The fix lets a silo tell which build each peer runs, and narrows the pick to the replacement cohort:

- **Every silo publishes its build in its grain manifest.** `[PlatformBuildGrainProperty]` on
  `MessageHubGrain` writes `PlatformBuildInfo.PlatformVersion` under `meshweaver.platform-build`.
  Silos already exchange the manifest with every peer, across platform generations
  (`CrossGenerationManifestExchangeTest`), and a peer reads it synchronously. Orleans' silo metadata
  was not used: it needs a second exchange that an older silo cannot answer, and Orleans logs every
  failed fetch at Error, through exactly the roll it would serve.
- **The cohort is the build of the newest-started candidate** (`SiloAddress.Generation` is the start
  instant). That is a replacement pod in a roll forward and in a roll back alike, so the rule does
  not compare version numbers. The rendezvous pick then runs over that cohort only.
- **A candidate whose build is unknown is left out whenever any build is known.** That covers an
  older silo that publishes nothing, which is why the first roll onto this rule already avoids the
  outgoing pods, and a silo whose manifest has not arrived yet. With no build known at all, every
  candidate is eligible, exactly as before. With one build across the cluster, the pick is the plain
  rendezvous pick.

Pinned by `DrainHandOffCohortTest`: the roll-forward pick lands in the incoming cohort for a key whose
plain hash prefers an outgoing pod, a roll back picks the newest-started cohort although its version
is lower, a single build gives the plain pick, unknown builds are eligible only when nothing is known,
and the manifest reader reads only the published property. `PlatformBuildInTheGrainManifestTest`
shows, in a real two-silo cluster, that each silo reads its peer's build from the manifest.

### A below-floor activation leaves without waiting for a drain (#8765, second occurrence)

The cohort rule governs only a DRAIN hand-off. On the public instance, 2026-12-08, a module generation
that raised the Hosting package's platform floor went live at about 06:37Z while `Hosting/PlatformBuilds`
lived on a pod of the outgoing build. That pod could not load `Hosting/PlatformBuildInbox` (`… requires
platform ≥ 4.0.15142; this instance runs 4.0.15135`), so the activation served only the below-floor card.
Each overlay self-heal recycled it, and the next delivery placed it again on the same pod
(`[PreferLocalPlacement]`): four self-heals, "stuck AGAIN", and no pass from 06:32Z until that pod drained
at 06:44Z, while two pods of the incoming build were `Active`. Every replica filed the sweep OVERDUE at
06:42:32Z. Nothing was draining, so the drain hand-off never ran.

The fix moves the decision to the replica that knows it cannot serve the type:

- **The below-floor overlay marks its hub.** `WithBelowPackageFloorOverlay` adds
  `HostDrainExtensions.LeaveWhenBelowFloor()`, which records the hub's address on the process's
  `HostDrainSignal` (`MarkBelowFloor`) and clears it when the hub is disposed.
- **The grain's drain-watch tick hands a marked address off.** It asks for a target of the replacement
  cohort whose build is KNOWN and is not this process's own (`DrainHandOffTarget.ChooseAnotherBuild`),
  logs one Warning naming the target, and migrates there. A silo of the same build is below the same
  floor, and one of unknown build may be, so with no such silo the address stays and the tick asks again.

Pinned by `BelowFloorActivationLeavesForANewerBuildTest`: the incident's cluster picks a replacement pod,
same-build or unknown-build peers give no target, a replica of the newest build does not move to an older
one, and the overlay marks its hub, unmarks it on dispose, and leaves unrelated hubs unmarked.
- `DrainEndpointTest.TheFirstInPodDrainProbe_BeginsTermination_ForTheSingletonsToLeave` and
  `ADrainProbeFromOutsideThePod_Reports_ButNeverBeginsTermination`.

## Layer 2 — the hub goes down behind its work: the stall verdicts

`MessageHub.OnDisposalStall` runs every `DisposalWatchdogTimeout` (8 s) during which nothing in the
subtree changed `RunLevel`. It reads the pump's completed-turn and **dequeued-turn** counters, the
count of drain bodies actually executing, and the executing turn, and reaches exactly one of these:

| Verdict | Condition | Action | Level / event |
|---|---|---|---|
| **busy** | turns completed since the last look | none — keep waiting | Information `[DISPOSE-BUSY]` |
| **wedged turn, first strike** | a turn has held the block for the whole budget | `CancelExecution()` once | **Error** `[DISPOSE-WEDGE]` (7311) |
| **wedged turn, ignores cancellation** | same turn, another budget later | none — report again every budget | **Error** `DISPOSAL DEADLOCK DETECTED` (7312) |
| **ShutDown phase blocked** | the executing turn *is* the `ShutdownRequest` | none — it runs with `CancellationToken.None`; the finding is the registrant that blocks inside `DisposeImpl` / `messageService.Dispose` | **Error** (7314) |
| **the pump is not turning** | queue non-empty, the drain flag latched, **nothing dequeued** for a whole budget, nothing on the block | none — the stall is in THIS hub's turn scheduling; the line prints `drainsInFlight` and the dequeue delta | **Error** (7316) |
| **stalled below** | no turn executing, no progress, **and there is something below** (hosted hubs, an outstanding join, or past `DisposeHostedHubs`) | none — the stall is in a child or a join; the diagnostics name it | **Error** (7313) |
| **unclassified** | none of the above | none — the line states explicitly that it does not identify a cause | **Error** (7317) |

🚨 **The last three are #3593.** "Stalled below" used to be the unguarded fallback, so the
queue-non-empty-but-nothing-dequeued case fell into it and 47 reports in one pod shutdown told their
readers to look at children of hubs still at `RunLevel=Started` — hubs that have asked nothing below
them to do anything. A verdict may only assert what its snapshot measured; the counters that make
that possible, and the two misreadings the old snapshot invited, are in
[Reading a Disposal Stall Verdict](/Doc/Architecture/DisposalStallVerdicts).

Every Error carries the hub address, the message type and its age, the queue depth, the last
progress signal, the `RunLevel`, and the **recursive disposal snapshot** (every hosted hub's
`RunLevel`, queue depths, executing turn, pending callbacks). That is the reproduction: which hub,
which message, how long, what it was waiting on.

**The bound that ends a wedged teardown belongs to the caller**, and it reports rather than
forces: `MonolithMeshTestBase.DisposeTimeout` (30 s) fails the class with the snapshot;
`MeshTeardownHostedService.TeardownTimeout` (30 s) logs an **Error** with the snapshot and lets the
host proceed to `HostOptions.ShutdownTimeout` (90 s); Kubernetes ends the process at its grace
ceiling. At no point does a hub say it has finished when it has not.

### Quiescing waits for a reply a shutting-down sibling still owes

The Quiescing phase gives a hub's pending `Observe` callbacks `QuiesceTimeout` (2 s, 0.5 s in
the test base) to drain, then cancels them and records a leak. Measured with #3261's departed-child
detector, every callback that cancel hit in a whole-mesh teardown was a request to a **sibling hub
that was itself disposing** — `CreateOrUpdateNodeRequest@portal/nodeops-*` from a type hub,
`SubscribeRequest@…` and `PatchDataRequest@Plugins/_Policy` from a `cache/*` hub — and production
shows the identical `[QUIESCE-TIMEOUT] … CreateNodeRequest@portal/nodeops-*` at 2 s. Those replies
were on their way: a disposing hub answers every delivery it accepted before it leaves its owner's
registry (served ahead of its own `ShutdownRequest`, or NACKed `ShuttingDown` by its
`messageService.Dispose()`). Cancelling them discarded accepted work and reported a leak that was
not one.

So on expiry the phase now asks, per pending callback, whether its target resolves — at the mesh
root, the way `HierarchicalRouting` resolves it — to a hub that `IsShuttingDown` and has not
signalled `Dead`. If any does, the budget is **re-armed** (`[QUIESCE-WAIT]`, Information) instead
of cancelled; the wait ends by construction when the reply lands or the sibling has gone. A cycle
breaker (`MaxQuiesceRearms`, 20) covers two hubs each holding a deferred request of the other's:
past it the callbacks are cancelled as before and the case is logged at **Error** (`[QUIESCE-CUT]`,
7315). The stall detector treats a Quiescing hub with owed replies as *busy*.

### The intake gate closes at the FIRST instant of disposal, not the third

Teardown lets accepted work FINISH. That is the whole of this page — and it says nothing about
whether a hub may keep TAKING ON work while it finishes. Until #3506 it did, for a whole phase: the
`MessageService.ScheduleNotify` gate refused new deliveries only from `DisposeHostedHubs` onward,
so the entire `Quiescing` drain was wide open. A hub that had logged `[QUIESCE-START]` — and even
one already past `[QUIESCE-OK]`, having drained everything it owed — kept accepting requests, kept
running their handlers, kept creating hosted hubs for them, and kept registering response callbacks
for the sub-requests those handlers issued.

Work taken on there cannot finish. The quiesce budget is the *only* time a hub has left, and it is
already spent on what it owed at entry; the next phase cancels whatever the new work is waiting for,
and the requester gets a `HubDisposedBeforeResponseException` after burning its whole bound.
Measured on three bake runs (2026-09-06), counting the `RECEIVED runLevel=…` stage in the
request-fate trails `[QUIESCE-TIMEOUT]` prints: **six of nine** pending callbacks at the timeout had
been taken on by a hub that was already `Quiescing`. Every one ended in `forcibly cancelling` —
which is the tell of an unfixed root, and this was the root.

🚨 The cure is the DOOR, not the budget. #3261 settled the other option: a bigger `QuiesceTimeout`
converts a leaked callback into a slower leaked callback, and re-arming (`MaxQuiesceRearms`) exists
for a different case entirely — a reply owed by a sibling that is itself shutting down and *will*
answer.

The gate is now two tiers, and the new one is deliberately NARROWER than the old:

| | `Quiescing` (tier 1, #3506) | `DisposeHostedHubs` and beyond (tier 2) |
|---|---|---|
| `ShutdownRequest` / `DisposeRequest` | passes | passes |
| a reply carrying `PostOptions.RequestId` | **passes** — this is what the drain is waiting for | refused |
| third-party transit to another hub | **passes** — transit is not new work owned by the draining hub | refused — **except** a request a hosted hub of this one accepted before its own teardown, carried until `ShutDown` (see below) |
| fire-and-forget nobody awaits | **passes** — no promise to break, and answering it is the storm shape `AnswerPolicy` prevents | refused (silently) |
| a NEW request addressed to or originating from this hub | **refused**, `ErrorType.ShuttingDown` | refused, `ErrorType.ShuttingDown` |

A new outgoing request owned by the draining hub is also refused: an external target does
not turn it into third-party transit. Otherwise a background pipeline can register new callbacks
after the drain begins. The refusal identifies the originating hub, not the destination; requests
forwarded on behalf of other hubs still pass. The same test fixture pins both cases.

🚨 **Tier 2's transit refusal has one carve-out, because "the children are going down with it" is
true only AFTER they have gone** (#3986). `DisposeHostedHubs` is the phase in which a parent ASKS its
hosted hubs to go down, and each one's `ShutdownRequest` queues behind the work it already accepted.
A request a hosted hub accepted before its own teardown and is sending out now is therefore carried —
in the child's route-up and at the parent's intake, by the one predicate
`MessageHub.CarriesAcceptedWorkOfAHostedHub` — while the parent is IN `DisposeHostedHubs`, only for a
request its originating hub still holds a response callback for, only transit, only while the hosted
hub handing it up is still below `Quiescing` (so it was queued ahead of that hub's own
`ShutdownRequest`), and only while the parent's own parent still routes. Measured: without it, a person's click queued on a busy
`sync/{id}` hub was refused at the per-circuit portal hub's door on circuit close and never ran. See
[Refusing a Lost User Action](../RefusingALostUserAction) for the measurement and its falsifications.

The refusal is the same transient, owner-minted NACK tier 2 already posted — `ShutdownNack.RejectingNow`,
activation identity and all — so a caller reads "ask again at the fresh activation", never "gone",
and `ShutdownNack.IsAnsweredByOwner` still identifies the speaker. Because a `Quiescing` hub can
still post (unlike one past `DisposeHostedHubs`, where `Post` and `ReportFailure` both decline), a
ROOT hub with no parent to carry the NACK answers the sender itself through `ReportFailure` rather
than falling back to the historical silent drop.

`MeshWeaver.Messaging.Hub.Test.QuiescingHubRefusesNewWorkTest` pins both halves: a hub held inside
its drain refuses a new correlated request naming `RunLevel=Quiescing` and never runs its handler,
while the reply settling a callback registered BEFORE the drain still lands and the drain completes.
The second half is not decoration — a fix that refused that reply would make every quiesce end in
the `[QUIESCE-TIMEOUT]` it was built to remove.

🚨 **The gate is at INTAKE, so it cannot un-accept a delivery already in the queue** — and there is
a second, narrower window it does not touch, by construction. `MessageHub.Dispose` freezes
hosted-hub creation SYNCHRONOUSLY on its first statement and only THEN posts the `ShutdownRequest`
that moves `RunLevel` off `Started`, so a delivery admitted at `Started` can still reach a handler
that can no longer create the sub-hub it needs (serving a layout area means creating one for its
`SynchronizationStream`). That door stays open and is answered one layer down, by the
`HubDisposingException` NACK — `MeshWeaver.Layout.Test.SubscribeDuringRecycleTest` pins both doors
side by side, because both are ways a real page reaches a recycling area and the two are answered
by different code. What changed is that the ARRIVAL path no longer reaches the layout stack at all:
it is turned away at the door, before the hub takes on work it has no drain left to finish.

### A refused REPLY is discarded with nobody told

The three shapes above all end with *someone is told*. There is a fourth that did not, and it is an
asymmetry rather than a phase: a delivery a shutting-down hub refuses is answered by NACKing its
**sender**, and a reply's sender is the RESPONDER — the party parked on the message is the
request's originator, and it hears nothing. So an owner's verdict minted on a turn that outlives
the start of teardown could be posted, accepted, refused one turn later in routing, and dropped,
while its caller burned a full 31 s `WriteVerdictBound` (#3303 — it dequeued a merge-queue group
build and reddened five PRs in one afternoon). `HierarchicalRouting` now offers a delivery carrying
a correlation id to the in-process watch still armed for it, on the two arms where it gives up. The
asymmetry, the seam and the deterministic reproduction are in
[Refused Replies During Teardown](/Doc/Architecture/RefusedRepliesDuringTeardown).

### What a hub still discards, and why that is an Error too

**One** thing a disposing hub cannot carry across: deliveries **deferred** behind an initialization
gate that never opened. They were accepted and never ran, so each is answered `ShuttingDown`
(transient, so the sender retries against the fresh activation — the #2176 hang was the silent
version) and logged at **Error** (`[DISPOSE-DISCARD]`, event 7301) with the message type, id,
sender, the gates it sat behind and the run level. A hub that disposes with its gates still shut is
the defect that line points at.

🚨 **Unless the sender is the hub ITSELF — then it is Debug, and the reason is one method down.**
`NackThroughParent` declines a self-addressed delivery with `NACK_DECLINED reason=sender-is-self`:
there is nothing to post an answer *to*, because the pending-response registry that would resolve it
is this hub's own and is cancelled in the same `Dispose` (`CancelCallbacks` errors those subjects
with *"Hub … was disposed before the response arrived"* — a more informative report, reaching the
same reader). So the Error's own sentence, *"the sender is answered `ShuttingDown`"*, was **false**
for exactly that shape, and the defect it told the reader to hunt has no external victim to find.
Measured in [#4178](https://github.com/Systemorph/MeshWeaver/issues/4178): 76 Error lines per
plugin-gate shard, every one a `$model-probe/{guid}` hub discarding its **own** `GetDataRequest`
parked behind `[DataContextInit,MeshNodeInit]` — a lifetime [Transient Node
Probe](/Doc/Architecture/TransientNodeProbes) declares by design ("created, read once, disposed"),
and which `MessageHub.HandleInitialize` already classifies as a recognized shutdown rather than a
failure (#1122–#1125). The rule is the **fact, not the probe**: whenever the sender is this hub,
nobody outside is waiting, so the discard is teardown-internal. The line still fires, still names the
gates — only the level and the sentence follow what actually happened. A delivery from any **other**
sender strands a real waiter on a transient NACK and stays an Error, unchanged.

🚨 **There used to be a second, and it was not real.** Event 7302 reported the turns still in the
MAIN queue when `messageService.Dispose()` ran, at Error, claiming *"the pump stops with this
call"*. **The pump does not stop with that call and cannot**: `Dispose()` is invoked from inside the
hub's own `ShutdownRequest` turn, so `DrainLoop` is one frame below on the same stack and takes the
next turn the moment that turn returns. Measured on the unfixed tree, 3 ms after the Error, on the
same hub: `Hub victim/… is disposing. Not processing DisposeRequest (id=…)` — the pump had dequeued
the very delivery the Error called unprocessed, and the disposing seam in `RunHandler` had dealt
with it (a transient `ShuttingDown` NACK for anything a sender awaits, a silent drop for
`[CanBeIgnored]` traffic nobody awaits). Nothing was left waiting; the drain contract held. The
Error was the defect — it opened [#3647](https://github.com/Systemorph/MeshWeaver/issues/3647) about
a hub that had done exactly what this page says it must.

Two changes, both at the cause rather than at the report:

* **The gate no longer creates the state.** Teardown's own traffic was exempt from the intake gate
  *at every run level*, so a `DisposeRequest` arriving after the hub had begun disposing was
  admitted into a window where `HandleDispose` is a proven no-op (`IsShuttingDown` is already set,
  so no recycle announcement; `MessageHub.Dispose()` returns on its first line). It could do nothing
  but occupy a turn slot. The exemption is now bounded by the phase that can still use it —
  `ShutdownRequest` until `ShutDown`, `DisposeRequest` until `Quiescing` — which is what its own
  comment always said. Pinned by `ShutdownWindowAdmissionTest`, with a control arm proving the
  same message one phase earlier still recycles the hub.
* **The verdict measures instead of narrating.** 7302 now fires only when `drainsInFlight == 0` —
  nothing is running the loop, so nobody will take those turns — which is the one state in which
  "queued and unprocessed" is true. Anything else is a Debug `[DISPOSE-DRAIN]` line. Both name the
  queued deliveries by **type, id and sender**: the queues carry `QueuedTurn` rather than a bare
  closure precisely so a report about the queue can say what is in it. #3647 could not be diagnosed
  past *"a late post beat the pump by milliseconds"* because the old line had only a count.

---

## Errors become issues — in production

Every kill and every discard above is an **Error**, and every Error carries an `EventId`. The
red-log pipeline ([Log watch and triage](/Doc/Architecture/LogWatchTriage)) keys an incident on
*category + event id + exception + top frame* and never on prose, so each verdict shape files as
**one** issue however many hubs reach it, and the prose is free to carry every address, message
type and snapshot a reproduction needs. Triage checks for an existing issue before it files.

That pipeline runs only against production Loki. In a test run the same lines land in the test
output and in the per-test trace (`DISPOSE_WEDGED_WORK`, `DISPOSE_ACTIVITIES_QUIESCED`), and the
test base **does not fail the class** on killed work — the dirty-teardown and quiesce-leak gates
keep their existing verdicts, and a killed run is logged where the test author will see it.

---

## What production measured (Loki, control and public instances, 2026-08-28 → 09-04)

The maintainer's report was *"blocked rolls — disposal seems to be keeping something"*. Two
different things were keeping pods, at two different scales:

- **28 minutes, pod level — not disposal.** `terminationGracePeriodSeconds` is 1800 s and the
  `preStop` hook polls `/drain` until no Blazor circuit is open. In every captured case one real
  signed-in user's tab stayed pinned to the terminating pod, the count sat flat (`1→1`), and preStop
  gave up at 1680 s (`Drain: GIVING UP after 00:28:02 — 1 circuit(s) are STILL OPEN`). Fifteen
  such pods in the window. A Terminating pod keeps its 4 CPU / 8 GiB reservation, the HPA fills
  the remaining slots, and `maxSurge=1` then has no slot for the surge pod — measured on 09-03
  17:14, 6 m 39 s `Pending` until a manual kill freed one. That is a scheduling question
  ([Deployment on AKS](/Doc/Architecture/DeploymentAKS)), not a teardown one.
- **55–61 seconds, process level — disposal, bounded.** After SIGTERM the slow shutdowns were
  `RoutingQuiescence` spending its 30 s on route legs that never landed (3 to 17 of them),
  `IoPoolSiloTeardown` spending its 30 s on a leaf ignoring cancellation, and the sync-stream hubs
  and their node hubs being force-torn-down after 8–23 s. Those are the defects this page's
  verdicts now name individually — and the reason the force was removed: a hub that reported
  itself disposed at 8 s while its work ran on is exactly "keeping something".

One more finding for the operator: `MeshWeaver` logs at `Warning` in the production
`appsettings.json`, so the Information-level teardown narrative (`Drain: TERMINATION BEGUN`,
`MeshTeardownHostedService … drained cleanly`, `IoPoolSiloTeardown: pooled I/O joined`) is
invisible in Loki. Every verdict on this page is therefore an **Error** — not to be loud, but so
that it exists in the one log level that ships.

---

## Rules for adding teardown work

- **A unit of work reports its own progress.** Never invent a heartbeat for it; if it has no
  observable step, it has no claim to be waited for beyond one budget.
- **Cancel is a verdict, never a reflex.** Nothing on the teardown path cancels on entry.
- **Never tear down around a running turn.** If a hub cannot finish, it stays pending and says so.
- **Kills and discards are Errors with event ids and the snapshot attached.** A Warning does not
  ship, and a line without the address, the message type and the age cannot be reproduced.
- **The outer bound reports; it does not force.** Tests fail with the snapshot; the host logs it
  and exits on its own timeout.
