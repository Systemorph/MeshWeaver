---
NodeType: Markdown
Name: "Reading a Disposal Stall Verdict"
Abstract: "What every field of a hub's disposal snapshot actually measures — and the three that were read as evidence while measuring nothing: exec was a hard-coded literal 0, deliveryActionCompleted printed the negation of its own name, and 'last progress -> Started' is the watchdog's own BehaviorSubject echo. The verdict taxonomy, the hole that sent 47 reports to children that were not the problem (#3593), and the two counters that now discriminate a pump that never ran from one blocked before its handler."
Icon: "<svg viewBox='0 0 24 24' xmlns='http://www.w3.org/2000/svg'><rect width='24' height='24' rx='4' fill='#00695c'/><path d='M12 6v6l4 2' fill='none' stroke='white' stroke-width='1.8' stroke-linecap='round' stroke-linejoin='round'/><circle cx='12' cy='12' r='7.2' fill='none' stroke='white' stroke-width='1.6'/></svg>"
Thumbnail: "images/DataMesh.svg"
Authors:
  - "Roland Buergi"
Tags:
  - "Architecture"
  - "Disposal"
  - "Diagnostics"
  - "Operations"
---

# Reading a Disposal Stall Verdict

> **The rule this page exists to enforce: a verdict may only assert what its snapshot measured.**
> `MessageHub.OnDisposalStall` publishes an Error line that production triage files as an issue and
> that a human then acts on. Every clause in it is read as a measurement — so a field that is a
> constant, a field whose printed name is the negation of its datum, and a clause that reports the
> instrument's own echo are not cosmetic problems. They send readers to the wrong place, and in
> [#3593](https://github.com/Systemorph/MeshWeaver/issues/3593) they did it 47 times in one pod
> shutdown.

For the shutdown state machine itself see [Hub Disposal Model](/Doc/Architecture/HubDisposalModel);
for the policy the phases implement — accepted work finishes, wedged work is reported, nothing is
forced — see [Teardown Layers](/Doc/Architecture/TeardownLayers). This page is about **reading the
report**.

---

## The report that started this

On a public-instance pod, 47 `sync/*` hubs logged event **7313** at the same moment:

```text
DISPOSAL DEADLOCK DETECTED: Hub sync/XXXX made no teardown progress for 00:00:08
(last progress: sync/XXXX -> Started). RunLevel=Started, queue depth 1. No turn is executing on
this hub, so the stall is in a hosted hub or a join it is waiting on — the diagnostics below name
it. Disposal is NOT forced.
Hub sync/XXXX RunLevel=Started Disposal=Pending Queue(buffer=1,deferred=0,exec=0,openGates=0,
deliveryActionCompleted=False)
```

Read literally, that line says: nothing is executing, no drain is running, the delivery action has
*not* completed, and the hub last progressed *to* `Started`. Three of those four are artefacts of
the instrument.

### Misreading 1 — `exec=0` measured nothing

`MessageService.GetQueueSnapshot` returned a **hard-coded literal `0`** in that position, a
leftover from the TPL-Dataflow pump that had an `executionBlock` whose count it once named. The turn
loop that replaced it has no such block, and nothing updated the tuple. So `exec=0` was true of
every snapshot ever taken, on every hub, in every state — a verification step that cannot fail.

It is now **`drainsInFlight`**, an `Interlocked` count of `DrainOne` bodies actually executing:
`0` while the pump is idle *or* while a scheduled drain has not started, `1` while a turn is being
pumped, transiently `2` when an async turn's terminal schedules the next drain before the previous
body unwinds.

### Misreading 2 — `deliveryActionCompleted=False` meant a drain WAS in flight

The field was `!draining`, printed under a name that reads like a completion flag. So
`deliveryActionCompleted=False` did not mean "the pump has not finished" in any useful sense — it
meant **`draining == true`**: a drain had been scheduled and the loop had not yet found the queue
empty. This is the single most load-bearing field in the report, and its name asserted the opposite
of its datum. It is now printed as **`draining`**, with the value unnegated.

### Misreading 3 — `last progress: … -> Started` is the watchdog's own echo

`runLevelChanged` is a `BehaviorSubject`. The stall detector subscribes to `DisposalProgress`
*inside* `Dispose()`, so the subject immediately replays the **current** level as the first
"progress" signal — an observing-from-here mark, not a transition that happened after `Dispose()`.
A hub that never moved at all still reports `-> Started`.

---

## What the snapshot actually measures

`Queue(buffer=…,deferred=…,drainsInFlight=…,openGates=…,draining=…,drainsAwaitingScheduler=…)` plus `Executing(type, ms)`:

| Field | Source | Means | Does **not** mean |
|---|---|---|---|
| `buffer` | `mainQueue.Count` | turns waiting to be pumped | anything about who put them there |
| `deferred` | `deferredQueue.Count` | turns parked behind a closed initialization gate | that they will ever run |
| `drainsInFlight` | live `Interlocked` count | `DrainOne` bodies executing right now | that one is making progress |
| `openGates` | `gates.Count` | initialization gates still **closed** (the name is historical) | that traffic is blocked — system messages and awaited replies pass |
| `draining` | the `draining` flag | a drain is scheduled *or* running; the loop has not yet found the queue empty | that a thread is executing it — pair it with `drainsInFlight` |
| `drainsAwaitingScheduler` | `drainsScheduled - drainsStarted` | drains the turn scheduler ACCEPTED and has not started — on a hosted hub, work sitting on the pool's global queue | that the hub is at fault — a value > 0 hands the stall to the scheduler (M1, below) |
| `Executing(T, ms)` | `currentlyExecutingMessageType` | a **handler** is on the block, and for how long | that no turn is in flight — it is set by `RunHandler`, so a turn still in `NotifyAsync`'s pre-handler stages reads as absent |

And two counters the verdicts read but do not print raw:

| Counter | Incremented | Blind to |
|---|---|---|
| `TurnsCompleted` | `RunHandler`'s `.Finally` | every turn that never reached a handler — including one never dequeued |
| `TurnsDequeued` | `DrainLoop`, at the moment the turn leaves `mainQueue` | nothing on the dequeue path; this is the counter that separates "never started" from "wedged in a handler" |

🚨 **`TurnsCompleted` and `TurnsDequeued` are not the same measurement wearing two names.** A pump
whose scheduled drain never runs leaves *both* frozen — which is exactly why the completed-turn
counter alone could not tell that case apart from a hub wedged inside a handler, and why the stall
fell into the wrong bucket.

---

## What #3593 established, and what it did not

**Established**, after the three misreadings are removed:

- `RunLevel=Started`, `Disposal=Pending`, `buffer=1`, `deferred=0`, `openGates=0`.
- `draining == true` — a drain **was** latched.
- `CurrentMessage == null` — the 7313 branch requires it, and `RunHandler` sets
  `currentlyExecutingMessageType` as its first side effect, so an in-flight *handler* always has it
  set. Every pre-handler stage of `NotifyAsync` is synchronous.
- `TurnsCompleted` unchanged across the whole 8 s window.

⇒ **No turn was in flight while `draining` was latched true**, and the one queued item is the
`ShutdownRequest` that `Dispose()` posted. The hub was not waiting on a child: at `RunLevel=Started`
it has not reached `DisposeHostedHubs` and has asked nothing below it to do anything.

**Not established at the time** — the mechanism. Three candidates were carried for eight days
(the third was added later; see below), because the instrumentation of the day could not
discriminate any of them. 🚨 **It is established now: the answer is M1, and the reading that settles
it was taken in-process rather than waited for in production — see *"Resolved 2026-09-15 (#3593) —
M1, measured"* at the end of this section.** The table below is kept as the discriminator it was,
and because the counters it describes are what produced the answer.

| | **M1 — the wake-up was never delivered** | **M2 — a drain body is blocked before the handler** |
|---|---|---|
| Mechanism (**this is the one it was**) | `ScheduleDrainOne` used `Task.Factory.StartNew(…, turnScheduler)` **without** `TaskCreationOptions.PreferFairness`. From a thread-pool thread that enqueues onto that thread's **local LIFO** work-stealing queue. `HostedHubsCollection.DisposeHubsReactive` disposes every child sequentially on one thread, so N children's drains land in one thread's local queue, reachable only by stealing. | A `DrainOne` **is** running and is blocked synchronously ahead of the handler — the `GetHub` convoy `HostedHubsCollection` documents from two `dotnet-stack` captures: `Monitor.Enter_Slowpath ← GetHub ← RouteStreamMessage ← DrainOne`. |
| Reproduces all measured fields on N children at once? | yes | yes |
| `drainsInFlight` | **0** | **≥ 1** |
| `TurnsDequeued` | **unchanged** — the body never ran | **advanced** — the body dequeued the turn it is now stuck in |

That table *is* the discriminator, and it is why the counters were added: neither reading existed
when the 47 reports were filed.

### M3 — the latch leaked, and nothing was ever scheduled

🚨 **`drainsInFlight == 0` does not mean a drain is queued.** It means no drain body is *running*,
and the verdict's own prose used to close that gap by assertion — *"the drain flag is latched (a
drain **is** scheduled on this hub's TaskScheduler)"* — which nothing measured. Two states read
identically:

| | **M1** — the scheduler holds it | **M3** — nothing is outstanding |
|---|---|---|
| `drainsInFlight` | 0 | 0 |
| `drainsAwaitingScheduler` (`drainsScheduled - drainsStarted`) | **> 0** | **0** |
| Owner | the `TaskScheduler` — it accepted work and is not running it | **this file** — `MessageService` |

M3 was **reachable**. `draining = true` is set inside the turn gate in `KickDrain` and the schedule
happens *outside* it; `Terminal()` re-schedules with the latch still held. A throw from
`Task.Factory.StartNew` at either site left the flag set with nothing outstanding — and since
`KickDrain` returns immediately whenever the flag is set, the pump was then frozen **for the life of
the hub**, silently, with the verdict blaming a scheduler that had never been asked. A real
scheduler throws here: a completed `ConcurrentExclusiveSchedulerPair`, or an Orleans activation torn
down underneath the hub.

`ScheduleDrainOne` now releases the latch and logs an Error naming the scheduler when a schedule
fails, so the invariant *"`draining` ⇒ a drain is running or queued"* holds by construction and
every verdict that reads it is entitled to.

🚨 **M3 is almost certainly NOT what the 47 reports were**, and saying so is the point of listing
it. `Task.Factory.StartNew` on `TaskScheduler.Default` does not throw, and a hosted hub gets a
**fresh** `MessageHubConfiguration` (`IServiceProvider.CreateMessageHub`) — nothing copies a parent's
`TaskScheduler`, and `WithTaskScheduler`'s own contract says to use the grain's scheduler *only* for
the root grain hub. So `sync/*` hubs run on the default pool scheduler, where M3 is unreachable and
a dead activation scheduler cannot reach them either. M3 is a real defect with the identical
fingerprint, found by reading the code and closed; it narrows the candidate set for the incident
rather than explaining it. **What remains for the reported population is M1-by-pool-starvation or
M2**, and the next occurrence prints which.

🚨 **It does not fall back to another scheduler.** The turn scheduler is the hub's serialisation
guarantee — under Orleans it *is* the grain's activation scheduler — so running a turn elsewhere
would break the actor model to keep a queue moving. Releasing the latch is the honest recovery: the
next post tries again and reports again, instead of the pump going dark.

### A parent's snapshot names its children's M1 (#5820)

A parent parked at `DisposeHostedHubs` (7313) appends the recursive snapshot of every hosted hub
and says the stall is *"in a hosted hub or a join it is waiting on — the diagnostics below name
it"*. Until #5820 those child lines did **not** print `drainsAwaitingScheduler`, so a child reading
`buffer=2,drainsInFlight=0,draining=True` could not be told apart from M3 — and #5820's child, which
was also still `Starting` (`openGates=1`), was investigated as a closed initialization gate. A
private control then showed a closed gate alone does not stall a parent: lifecycle frames bypass it.
The same replica's heartbeat three seconds earlier read **113,021 pending pool work items**, the
M1-by-starvation shape of #5799 — so the child line now carries the counter, and a parent verdict
over a starved child reads `drainsAwaitingScheduler=1` directly. Pinned by
`DisposalStallNamesThePumpTest.AParentsSnapshot_NamesAChildDrainTheSchedulerHasNotStarted`.

That makes the verdict honest; it does not end the stall. The owner of M1-by-starvation is whatever
floods the pool, and in #5799/#5820 the `[HEAPSTEP]` lines of the same minute name per-hub
construction metadata as the heaviest allocation (`Entry[System.String][]`,
`Func<JsonDerivedType,bool>`, the resolve-pipeline handlers of the DI container then in use — Autofac, since removed in MeshWeaver#7145) — the per-hub metadata
multiplication tracked on #5555.

A second owner was named later from a `[POOLSTALL]` capture taken 6 s after a burst of 47 of these
verdicts: 14 of 41 pool workers were parked in Rx's process-wide `SystemClock` lock, which `StartWith`
and `Merge` take on every subscription, inside hub turns. Such a worker runs no other hub's drain. The
hub's own teardown, every data write's merge in the owner's `DataChangeRequest` turn, and the read
admission every followed stream runs per revision no longer take it, and
`SyncHubTeardownTakesNoProcessWideRxLockTest` holds the lock over a hub with live `sync/*` hubs to keep
it that way — see [Rx StartWith and Merge Take a Process-Wide Lock](../RxStartWithProcessWideLock).

### What Orleans makes of M1

`MessageHubGrain` wires the **root grain hub's** turn scheduler to the grain's
**`ActivationTaskScheduler`** (`.WithTaskScheduler(grainScheduler)`), and the same file already
records the consequence one hazard over: *"when a stuck round wedges that scheduler, any rescue that
is itself a hub message can never be processed"* (#147). For a hub on that scheduler, M1 has a
specific shape — a wedged or already-deactivated activation parks every turn it will ever take — and
the verdict now hands the stall to that scheduler by measurement rather than by assertion.

🚨 It does **not** apply to hosted hubs, which is what the 47 reports were: hosted hubs are built
from a fresh configuration and stay on `TaskScheduler.Default`. Since the fix below, a
`drainsAwaitingScheduler > 0` on a `sync/*` hub means the pool genuinely has no thread to give —
the drain is on the global queue, so it is not hiding on one — not a dead activation. The owner is
the same (the scheduler), the remedy is not.

### Resolved 2026-09-15 (#3593) — M1, measured: the drain rode the POSTING thread's own queue

For eight days this page said *"do not fix this by adding `PreferFairness` — it is one of the live
hypotheses, and making a symptom rarer while the mechanism is unmeasured is the band-aid this
repository refuses."* That was the right call then and it is discharged now, because the mechanism
was **measured** rather than guessed, twice — once against the runtime, once against the hub.

**The runtime reading.** `Task.Factory.StartNew(…, TaskScheduler.Default)` issued *from a thread-pool
worker* enqueues onto **that worker's local LIFO queue**. Measured on an 18-core host, with every
worker occupied by a non-blocking loop and one such task queued from each:

| what was queued | drains started after 20 s | `ThreadPool.ThreadCount` | `PendingWorkItemCount` |
|---|---|---|---|
| `DenyChildAttach` (local queue) | **0 / 18** | 18 → 18 (never grew) | 18, flat for the whole 20 s |
| `DenyChildAttach \| PreferFairness` (global queue) | 18 / 18 by ~4.7 s | 18 → **19** (a thread was injected) | 0 |

So the stall is not "slow under load": work on a busy worker's local queue is reachable by **neither**
work-stealing (no worker is idle to steal) **nor** the pool's starvation detection, which does not
look there and therefore never injects a thread. It waits for the worker that enqueued it to return
to the dispatcher — and for the hub pump that worker is running, "return to the dispatcher" means
"that *other* hub's queue emptied". **Unbounded, and a cross-hub coupling the actor model forbids.**

**Why the poster is always somebody else's thread.** `KickDrain` runs inline on whoever posted. A
mass teardown posts every child's `ShutdownRequest` from ONE worker — `HostedHubsCollection
.DisposeHubsReactive` calls `h.Dispose()` sequentially inside the owner's own turn — so N children's
drains pile onto that one worker's local queue. That is the population shape of the incident exactly:
47 `sync/*` siblings, one cascade, 41 ms apart.

**The hub reading**, from `PumpDrainReachabilityTest` — a hub whose drain is scheduled from another
hub's turn while that turn is parked. Unfixed, the verdict prints the incident's own fingerprint:

```
DISPOSAL DEADLOCK DETECTED: Hub victim/… made no teardown progress for 00:00:08
(last progress: victim/… → Started). RunLevel=Started, queue depth 1.
THE PUMP IS NOT TURNING: the drain flag is latched, drainsInFlight=0,
drainsAwaitingScheduler=1, and NO turn was dequeued in that window (0 dequeued in total…)
Hub victim/… RunLevel=Started Disposal=Pending Queue(buffer=1,deferred=0,drainsInFlight=0,openGates=0,draining=True)
```

Read against the discriminator table above — `drainsInFlight=0`, `TurnsDequeued` delta `0`,
`drainsAwaitingScheduler=1` — that is **M1**, and it is every field of the 47 reports plus the two
that did not exist when they were filed.

**The fix**, one flag in `MessageService.ScheduleDrainOne`:

```csharp
Task.Factory.StartNew(DrainOne, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach | TaskCreationOptions.PreferFairness,
    turnScheduler);
```

The drain goes to the **global** queue: visible to every worker, and visible to the pool's own
starvation detection, so a saturated pool grows to service it. What is left is the pool's bounded,
self-healing back-pressure instead of a wait on an unrelated hub. Nothing else changed — no
`PreferFairness` anywhere else, no retry, no re-kick, no widened bound, no watchdog: **M2 and M3 are
untouched**, and the verdict still names them if they ever fire.

🚨 **The negative control ran.** With only the flag removed and the test project rebuilt, the test
fails in 12 s with the verdict above; with it, green in 406 ms. One line is the whole difference.

### Resolved 2026-11-24 (#5799): teardown no longer rides the pool

`drainsAwaitingScheduler>0` on a hosted hub meant the pool had accepted the drain and not run it. Seven
changes (#5931 the snapshot field, #5971 parked registry threads, #7314 allocation drivers, #7877 the
update-backlog writer, #8137 idle-worker count, #8140 and #8385 the `SystemClock` lock) each removed one
thing that held or flooded the pool, and the verdict kept firing (1,224 occurrences, 1,106 on memex-cloud),
because the drain was still a pool work item: it waits behind everything queued before it (the 2026-11-24
heartbeat read `poolThreads=34 poolPending=2865`), whatever put that backlog there.

From the moment `Dispose()` begins, a hub on `TaskScheduler.Default` now drains on the mesh's
`DisposalDrainLane` (dedicated threads, one lane per mesh registered by `AddIoPools`, at most 64 threads, saturation logged,
kept parked, built on the sanctioned `LimitedConcurrencyLevelTaskScheduler`). A drain already queued on the pool when disposal began is superseded: a new drain is
scheduled on the lane and the pool item becomes a no-op (generation check in `MessageService.DrainOne`).
Orleans grain hubs keep their activation scheduler. Pinned by `DisposalDrainLaneTest`. So a
`THE PUMP IS NOT TURNING` verdict on a hosted hub after this change is no longer "the pool is busy"; read
it as a lane or latch defect.

**Recurrence 2026-11-25 (4 verdicts after the roll, 3 `sync/*` hubs, `RunLevel=Started`, `drainsAwaitingScheduler=1`,
0 dequeued).** The stalled drain was queued and never started during a mass teardown (a `Feedback/Inbox` recycle
loop plus dozens of `Ops/Issue/*` hubs; one dispose action faulted on a 30 s Npgsql timeout at 07:59:36). What is
established: the pump verdict did not name its scheduler, and the lane's 16-thread cap is reachable by any
teardown turn that blocks. What is NOT established: which turn blocked. The dispose action that timed out
(`MeshDataSource.FlushPendingOwnSave`) writes through the storage adapter's write lane (an `IIoPool` leaf), so it
does not hold a lane thread. Therefore: the cap is 64 (a burst must not start hundreds of threads); a drain queued
while all lane threads run drains logs `[DISPOSAL-LANE] saturated` naming the oldest holders and the message each
is executing; and the pump verdict names the scheduler (`on disposal-lane(...)` / `(pool, no disposal lane
resolved)`). The next recurrence will name the blocking turn. Pinned by `DisposalDrainLaneTest`
(`ADisposeActionDoingSlowIo_DoesNotHoldALaneThread`, `AStuckLane_WarnsNamingTheBlockingTurns`).

**Measured 2026-11-26 on image 4.0.14261: a full lane is a mass teardown, not a stuck lane (#5799).** After the
cap and the watchdog fix, `DISPOSAL DEADLOCK DETECTED` went to 0 in 2 h (23 in the prior 24 h) while the lane
logged `saturated` 45 times in 3 h (memex-cloud 40, memex 9, build 5, control 3 over the 3 h window). The
holders named by every one of those lines: a `sync/*` hub running its `ShutdownRequest` (193 of 198 named
holders on memex-cloud; the rest `between turns`), and the OLDEST holder never older than 252 ms (memex-cloud
185, memex 252, build 116, control 91). No turn blocked, no slot leaked (a leaked slot would show an age that
grows), and the same windows carry no stall verdict, `QUIESCE-TIMEOUT` or `FORCE-TEARDOWN`. The bursts coincide
with a parent disposing every hosted child in one call (`HostedHubsCollection.DisposeHubsReactive` — e.g. a
module container ending during a package uninstall at 20:21:54Z: hundreds of `RunLevel=DisposeHostedHubs`
rejections in the same second). The lane is the bound on that burst, and the burst drains in milliseconds.
So the lane now reports by what distinguishes the two cases, the age of the oldest holder:
`[DISPOSAL-LANE] stuck (saturated)` (Warning: oldest holder past `DisposalDrainLane.DefaultStuckAfter`, 1 s — a turn is
blocking — or the lane continuously full past `DefaultSustainedAfter`, 30 s — churn) versus `[DISPOSAL-LANE] burst absorbed (saturated)` (Information, with the oldest holder's age, so bursts stay
countable). Read a `stuck` line as the original defect; read `burst absorbed` as the cap working.

**Measured 2026-12-01 on memex-cloud: a hub QUEUED behind a burst is a wait, not a deadlock (#8709).** Three
waves of grain deactivations (trigger not established) (00:00:31Z, 00:02:33Z, 00:06:16Z, one pod) each tore down thousands of
`sync/*` hubs; 436 Error records of this site (433 the same signature) reported `DISPOSAL DEADLOCK DETECTED … drainsAwaitingScheduler=1 on disposal-lane
(liveThreads=64/64, drainsRunning=64, tasksQueued=…)` at Error 7316 — one red-log incident. The lane queue
peaked at 2,517 drains and fell to ~100 within three seconds of each wave's reports, and the lane logged no
`stuck` Warning in the six minutes (no holder past 1 s, never full for 30 s); nothing was reported after
00:06:19Z. Every reported hub was waiting its FIFO turn on a lane that never stopped finishing drains: the lane
was throughput-bound, and the wait exceeded the 8 s budget only because the queue ahead of it was that long.
So the lane now counts the drains it FINISHES (`IDisposalDrainScheduler.DrainsCompleted`, also printed as
`drainsCompleted=` in the lane state), and a pump verdict whose drain the lane accepted but has not started,
while the lane finished other drains in the same budget, is Information `[DISPOSE-QUEUED]` instead of 7316
(`DisposalStallRules.QueuedBehindAMovingLane`). A lane that finished NOTHING in the budget still gets 7316
(`DisposalQueuedBehindAMovingLaneTest` holds both directions). The wait is bounded: after `DisposalStallRules.MaxQueuedBudgets` (7 budgets, about a minute) of `[DISPOSE-QUEUED]` the verdict is 7316 again, so a drain the lane never reaches still files an incident. A lane that stays full is still reported, once
per lane rather than once per hub, by its own `stuck` Warning (`DefaultSustainedAfter`).

### A running drain also has to return its worker

Global queueing does not preempt a drain that is already running. The original `DrainLoop`
trampoline ran synchronous turns until its queue became empty. A handler that posts its next turn
before completing can therefore keep the queue nonempty forever and hold one scheduler worker
indefinitely. This is a separate source of starvation from the local-queue defect above; #4847
records queued drains receiving no worker even with `PreferFairness` deployed.

Each drain now processes at most **64 synchronous turns**, then schedules its continuation on the
same configured scheduler. The `draining` latch stays set during that handoff, so posts only append
to the existing FIFO and cannot start a competing drain. An asynchronous turn retains its existing
completion-driven handoff. An empty queue releases the latch without scheduling more work. The
batch size amortizes task scheduling without permitting unbounded worker ownership; it does not
change any handler deadline, retry policy, or queue capacity.

`PumpDrainFairnessTest` uses two real hubs sharing a single-worker scheduler. The first turn of a
1,024-turn self-post chain disposes its peer. Before this change the peer starts Quiescing only
after all 1,024 turns have run; after it, the peer advances while the chain still has work. The test
also checks that every original turn arrives in order and on the original scheduler. It does not
depend on wall-clock starvation or on changing the process-wide thread pool.

This proves the unbounded worker-ownership defect and its correction. It does not establish which
work occupied every production worker during #4847's historical snapshots; that attribution still
requires the per-pod evidence described by the incident.

---

## The verdict taxonomy, and the hole

`OnDisposalStall` runs once per stall budget (8 s of no `RunLevel` movement anywhere in the subtree)
and reaches exactly one verdict:

| Verdict | Condition | Event |
|---|---|---|
| **busy** | turns completed since the last look | Information `[DISPOSE-BUSY]` |
| **busy — young turn** | the turn on the block is younger than the budget | Information `[DISPOSE-BUSY]` |
| **quiescing, reply owed** | a pending callback is owed by a shutting-down local hub | Information `[DISPOSE-BUSY]` |
| **queued behind a moving lane** | the disposal lane accepted this hub's drain and has not started it, **and** finished other drains in the budget, for at most 7 budgets (#8709) | Information `[DISPOSE-QUEUED]` |
| **wedged turn, first strike** | a turn held the block for a whole budget | **Error** `[DISPOSE-WEDGE]` (7311) |
| **wedged turn, ignores cancellation** | same turn, a budget later | **Error** (7312) |
| **ShutDown phase blocked** | the turn on the block *is* the `ShutdownRequest`, **and** `RunLevel >= ShutDown` | **Error** (7314) |
| **phase below ShutDown blocked** | the turn on the block *is* the `ShutdownRequest`, **and** `RunLevel < ShutDown` | **Error** (7318) |
| **the pump is not turning** | queue non-empty, `draining` latched, nothing dequeued for a whole budget, nothing on the block | **Error** (7316) |
| **stalled below** | none of the above, **and there is something below** | **Error** (7313) |
| **unclassified** | none of the above | **Error** (7317) |

The budget counts time in which the process could **run**. Time it was paused for garbage collection is left
out (#9996): a process that spends most of its time in collections turns no pump either, and that is memory
pressure, not a deadlock. A real stall is still judged, after a full budget of running time. Other reasons for a
process to stand still, such as CPU throttling, are not left out.

The last three are the repair.

**7316 is the verdict the hole needed.** "Queue non-empty, drain latched, nothing dequeued" had no
bucket, so it fell through to the catch-all. It now names the pump, prints `drainsInFlight` and the
dequeue delta, and says in the line itself which reading means what:

```text
THE PUMP IS NOT TURNING: the drain flag is latched, drainsInFlight=0,
drainsAwaitingScheduler=1, and NO turn was dequeued in that window (0 dequeued in total since
Dispose()). … MECHANISM: the turn scheduler ACCEPTED 1 drain(s) and has not run them
(drainsInFlight=0). The stall is in THAT SCHEDULER, not in this hub: under Orleans the hub's turn
scheduler IS the grain's ActivationTaskScheduler (MessageHubGrain.WithTaskScheduler), so a wedged
or already-deactivated activation parks every turn this hub will ever take.
```

The `MECHANISM:` clause is chosen from the two counters, never asserted: `drainsInFlight > 0` names
M2, `drainsAwaitingScheduler > 0` names M1 and hands the stall to the scheduler, and zero on both
names M3 — a defect in `MessageService.ScheduleDrainOne`, which that method now makes unreachable.

**7313 is now guarded.** "The stall is in a hosted hub or a join it is waiting on" is printable only
when there *is* something below — hosted hubs still in the collection, an outstanding hosted-hub
join, or a teardown that has reached `DisposeHostedHubs`. As an unguarded fallback it asserted a
cause the snapshot could not support.

**7317 says it does not know.** A verdict that picks the nearest bucket teaches every subsequent
reader to trust a claim it never earned; an explicit unknown that prints the measurement is worth
more than a confident wrong one. Its usual real cause is a pending callback owed from outside this
mesh, which the attached recursive snapshot lists.

**7314 is now guarded too, and 7318 is the half it used to swallow.** This is the same repair as
7313's, one row down, and it went unmade for twelve days because nothing tested 7314 at all — there
was no reference to `DisposalShutDownPhaseBlocked` anywhere outside the site that emits it.

`DisposeImpl` → `disposables.Dispose` and `messageService.Dispose` are reached **only** from
`case MessageHubRunLevel.ShutDown:` in `HandleShutdownCore`. So below that phase the hub has not
touched its registrants, and 7314's *"a registered cleanup is BLOCKING inside DisposeImpl or
messageService.Dispose … find the registrant"* is **false by construction** — there is no registrant
to find. It was nonetheless printed for any `ShutdownRequest` turn at any phase, because the branch
keyed on the message type alone.

The cost was a full investigation: on 2026-09-19 a hub reported `RunLevel=Quiescing` with
`Executing(ShutdownRequest, 253055ms)`, and the search went through every disposal registrant of a
`sync/*` hub — a dozen of them, in `SynchronizationStream` and `JsonSynchronizationStream`, none
reachable at that phase — before the phase in the report's own text settled it.

7318 states what IS true below ShutDown: no registrant has run, so the finding is the phase
**transition**. Its guidance is **per phase**, because the two phases below ShutDown are bounded by
different things and a verdict citing the wrong one would be this page's own subject in miniature:

- **at `Quiescing`** — bounded by `QuiesceTimeout` (default 2 s) × `MaxQuiesceRearms` (20) ≈ 42 s,
  each re-arm logging `[QUIESCE-WAIT]`. An elapsed far past that with an idle pump means the
  transition was never made, and the `[QUIESCE-*]` lines say which half:
  - `[QUIESCE-START]` with **none** of `[QUIESCE-OK]` / `[QUIESCE-WAIT]` / `[QUIESCE-TIMEOUT]` ⇒ the
    quiesce wait never completed.
  - a `[QUIESCE-OK]` or `[QUIESCE-TIMEOUT]` ⇒ it did, and the phase-advancing `Post` is what did not
    land — which is why that `Post` is now wrapped (below).
- **at `DisposeHostedHubs`** — no such ceiling: the phase waits on the children, so the reading is the
  recursive snapshot, and the child that has not reached `Dead` is the finding.

### The Quiescing→DisposeHostedHubs advance is now as fault-tolerant as its sibling

`PostShutDownPhase` has always caught a failed `Post` and called `SignalDisposalFaulted`, so waiters
on `DisposalCompleted` are released rather than hanging. The transition one phase earlier was a bare
`Post` in the Quiescing branch's `finally` — and the `catch` a few lines above it exists precisely
because a throw there *"would wedge the dispose state machine at Quiescing forever (worse than the
original hang)"*. **The one statement that comment is about sat outside it.**

A lost `Post` there leaves exactly the 2026-09-19 shape: `RunLevel=Quiescing`, `Disposal=Pending`,
`buffer=0`, `drainsInFlight=0`, `draining=False` — nothing queued, nothing running, no further line
of its own — with every ancestor blocked behind it in `DisposeHostedHubs` until an outer bound ends
the process. `PostDisposeHostedHubsPhase` now force-faults instead, which is the opposite of
swallowing: the fault is reported and the waiters above are freed.

### `Executing(T, ms)` could describe a turn no thread was in

The 2026-09-19 snapshot is **self-contradictory** under this file's own invariants, and that is the
finding rather than a curiosity: `Executing(ShutdownRequest, 253055ms)` together with
`drainsInFlight=0` and `draining=False`. A handler holding the block synchronously requires
`drainsInFlight >= 1` (a turn runs only inside `DrainOne`); a turn parked asynchronously leaves
`DrainLoop` without clearing the latch, so it requires `draining=True`. Neither held.

The cause is that the tracker's stamp and its clear were not one operation: `RunHandler` set
`currentlyExecutingMessageType` near its top and cleared it in a `.Finally` attached some 260 lines
later, so any throw between the two left the field set with nothing to clear it — `Observable.Defer`
turns such a throw into a downstream `OnError` with the `Finally` never attached. The elapsed then
reads as "time since a stamp nobody cleared", and a verdict keys on it.

`ExecuteOnTarget` now stamps through `Observable.Using`, which disposes its resource both when the
sequence terminates and when the observable factory throws, so no exit path can stamp without arming
the clear. `turnsCompleted` deliberately stays in `RunHandler`'s `Finally`: it counts HANDLER
completions and is meant to be blind to a turn that never reached one — that asymmetry is what lets
the watchdog tell *the pump is busy* from *the pump never handed work over*.

🚨 **Read `Executing(T, ms)` against `drainsInFlight` before believing the elapsed.** The pair being
inconsistent is itself a report about the reporter, and it is the second time a field on this snapshot
has described something it could not measure — the first was `exec=0`, a hard-coded literal.

### 7314 names the step, and the registrant, that holds the block (#6883)

The guard above made 7314 true about the PHASE. It was still not specific about the STEP. The
ShutDown phase runs four pieces of other people's code inline on the action block, in this order:

| Step (`ShutDownStep(…)`) | What runs inline | Who to look for |
|---|---|---|
| `erroring pending callbacks` | each pending response subject's `OnError`, and with it every subscriber's error continuation | a subscriber of the callback named in `ErroringCallback(type → target, ms)`. The registry is cleared *before* the callbacks are errored, so `PendingCallbacks` cannot list it. |
| `reactive dispose actions` | each `RegisterForDisposal(Func<IMessageHub, IObservable<Unit>>)` factory, then the subscription to their merged chain | two sites, either of which can block: an action's factory before it returns its observable, and the synchronous body of that observable's subscription (an `Observable.Create` / `Defer` chain runs when the merged chain subscribes) |
| `registrant walk` | each registered synchronous cleanup's `Dispose`, in registration order | the registrant named in `DisposingRegistrant(…)`. Innermost comes first; an outer entry is a cleanup that registered the inner one while it ran. |
| `messageService.Dispose` | opening the init gates, answering the deferred deliveries, stopping the timers | the message service, not a registrant |

The verdict printed "find the registrant" for all four. It now records the step it entered (one
immutable mark the ShutdownRequest turn swaps, read by the detector from its own thread). Each
guarded registrant the walk runs pushes itself on a stack while its `Dispose` runs, so the line says
which. The stack belongs to the walk thread alone. Once the composite is disposed, a late
`RegisterForDisposal` runs its cleanup inline on the *registering* thread, which holds no part of
the block. A single shared stamp let such a cleanup overwrite the blocked entry's stamp and clear it
on return, and a nested registration's return erased its outer cleanup the same way. Both read as
"between entries" while the entry still blocked. The registrant is
described by the delegate it was registered as — `RegisterForDisposal(Action<IMessageHub>)` keeps the
delegate, so a lambda prints as its declaring class and enclosing method rather than as Rx's
anonymous disposable — or by its own type. "Find the registrant" is printed only when one is running.
Each of the other three steps says that no registrant is involved, and names what is.

🚨 **`Registrants=0` is what the walk itself reports.** Rx's `CompositeDisposable.Dispose` swaps its
list out and zeroes its count *before* it disposes a single entry. So from the first instant of the
walk, `DisposalRegistrantCount` reads 0 whatever is still to run. #6883 printed
`Registrants=0` beside "find the registrant", and the report read the pair as a contradiction, with a
candidate cause "the block is ahead of the registrants". The opposite holds. Every hosted hub has at
least its own registry removal registered, so a hosted hub at ShutDown that reads 0 has *begun* its
walk. The snapshot now says so on the line: `Registrants=0 (walk begun: …)`.

**The owner could not see the child it was waiting on.** A hosted hub's registry removal is one of
its registrants. So partway through its own walk a child leaves `HostedHubsCollection.Hubs`, while
the owner's disposal join, which took its snapshot earlier, is still waiting on it. #6883's owner
(a partition root at `DisposeHostedHubs`) printed 7313 at the same two instants as its `sync/*` child
printed 7314. The owner's line said *"it has 0 hosted hub(s) below it … the diagnostics below name
it"*, and its recursive snapshot was its own line alone. `Hubs` now also carries every hub the join
has disposed and not yet seen `DisposalCompleted` from, so the owner's snapshot names that child
until it is Dead.

**What #6883 established, and what it did not.** The child's stall resolved on its own: the detector
reports every budget while a stall lasts, and the pod logged two verdicts (16 s and 24 s) and no
third. So the ShutDown phase held the block for between 24 s and 32 s and then completed, and the
owner's 7313s stopped at the same moment. `Registrants=0` places the block inside the registrant walk
or after it (`messageService.Dispose`). It is not ahead of the registrants. Which registrant it was,
and what it waited on, was **not** established: the pod's retained lines carry no stack and no other
line for that hub. The next occurrence names it. Read `ShutDownStep(…)` and `DisposingRegistrant(…)`
on the 7314 line, and the child's line inside its owner's 7313. A 24–32 s window is suggestive of a
30 s bound somewhere in a synchronous wait, but that is a hypothesis; no code path has been shown to
produce it. `ShutDownPhaseStallVerdictTest` builds both shapes. One is an owner whose `sync/*` child
parks inside its walk; the other is a hub parked in a reactive dispose action. The test asserts on
the emitted verdicts.

### The step is in the 7314 TEMPLATE, so a telemetry report carries it (#9846)

Instance error telemetry ships a log record's TEMPLATE, never the rendered line
(`ErrorSignatureCollector`, see `Doc/Architecture/InstanceTelemetry`). Everything the sections above
added to 7314 (`ShutDownStep(…)`, `DisposingRegistrant(…)`, the area a layout host is disposing) lives
in its `{Finding}` and `{Diagnostics}` parameters, so it stays in the reporting instance's own log.
With one template for all four steps, every 7314 from every instance hashed to one signature
(`be357286c5697c03`). #9137 (platform 3.1.12840) and #9846 (4.0.16313, an instance whose log is not in
the cluster's Loki) therefore said only "the ShutDown phase blocked". They could not say whether a
callback continuation, a reactive dispose action, a registrant or the message service held the block,
and nobody could read the line that did.

The verdict now logs one literal template per step: `… held the action block for {ElapsedMs}ms in step
[registrant walk]. {Finding} …`, and likewise for `[erroring pending callbacks]`,
`[reactive dispose actions]`, `[messageService.Dispose]`, and `in an unrecorded step` when no step was
marked. The event id stays 7314, the shared prefix and the words `held the action block` stay, so
existing readings still match. Each step now has its own signature, and the filed issue names the
step. `ShutDownPhaseStallVerdictTest` asserts the step on the captured `{OriginalFormat}` for the
registrant-walk, reactive-action and callback shapes; with one shared template, those three assertions
fail.

What this does not do: name the registrant in telemetry. A registrant's name is not a fixed string, and
a template must stay literal. The registrant is still read from the instance's own log.

### A stream's composite names its blocking ENTRY (fb-5fda895c)

The #6883 naming stopped one level too high. A synchronization stream registers its whole lifetime
on its `sync/{id}` hub as ONE composite (`SynchronizationStream.streamDisposables`, with the remote
keep-alive composite nested inside it). Builds carrying #8713 still logged 7314 on `sync/*` hubs,
eleven at once on one pod on 2026-12-03 and again on 2026-12-04, each for 16 s then 24 s, and every
line read `DisposingRegistrant(System.Reactive.Disposables.CompositeDisposable, …)`. That names a type
with dozens of instances and no line to open.

Both composites are now a `TrackedCompositeDisposable` (`MeshWeaver.Messaging`). It records the entry
it is disposing, and the registrant description appends it whenever a registrant reports one
(`IReportsRunningDisposal`). The line reads:

```
DisposingRegistrant(MeshWeaver.Messaging.TrackedCompositeDisposable → entry 2/4: MeshWeaver.Messaging.TrackedCompositeDisposable, 16004ms → entry 2/2: System.Reactive.Disposables.AnonymousDisposable(My.Type.MyCleanup), 16004ms, 16004ms)
```

`entry i/n` is the entry's position, which is the order it was added in. An entry is named by its type
and the first delegate field it holds. `Disposable.Create(action)` and `MeshWeaver.Utils.AnonymousDisposable`
keep their action in such a field, so for them the name is exact. For a type that holds several
delegates it is a heuristic, so read the type beside it. The name is read before the entry runs,
because Rx's anonymous disposable clears its action as it runs it.

🚨 **It keeps Rx's contract, because callers depend on it.** `IsDisposed` turns true *before* any entry
is disposed, `Add` on a disposed composite disposes the item on the spot, and `Remove` disposes what it
removes and does nothing on a disposed composite. The first attempt walked a registered Rx composite
entry by entry from the hub with `Remove`. That left `IsDisposed` false while the entries ran, and
`OwnedConnectionExtensions.Register` reads it from inside an entry to tell an owner release from a
terminated chain. A subscriber waiting on an in-flight content collection then never got its
terminal (`InFlightCollectionReleasedWithItsHubTest`, 3/3 red locally). `TrackedCompositeDisposableTest`
pins each rule against Rx's own type. One difference is deliberate: an entry that throws does not end
the walk. Every entry still runs, and the fault is rethrown afterwards. Rx ended on the first throw and
skipped every entry after it.

`ShutDownPhaseStallVerdictTest.ABlockingEntryOfARegisteredComposite_IsNamed_AndEveryEntryRunsOnce`
builds the stream's shape and asserts the name, the order and that every entry ran exactly once.
With Rx's composite it fails on the name.

**Not established yet.** Which entry blocked in the 2026-12-03/04 sightings, and what it waited on.
Read from code, no entry the stream registers waits synchronously. The next 7314 on a `sync/*` hub
names it. A composite registered elsewhere still prints its type only: switch it to the tracked
composite where a stall shows it.

---

## The order to read a 7313 / 7316 in

1. **`draining` and `drainsInFlight` together.** `draining=True, drainsInFlight=0` is a scheduled
   drain that has not run — a scheduler question, not a hub question. `draining=True,
   drainsInFlight>0` with no `Executing(…)` is a drain body blocked ahead of its handler.
2. **The dequeue count in the line.** Zero since `Dispose()` means nothing this hub was asked to do
   has begun; a non-zero count with a frozen `RunLevel` means work is moving and something specific
   is not.
3. **`Executing(T, ms)`.** Present ⇒ read 7311/7312/7314/7318 instead; the turn is named. 🚨 But check
   it against `drainsInFlight` first: `Executing(…)` with `drainsInFlight=0` **and** `draining=False`
   is impossible for a live turn, so the elapsed is a stale stamp and the verdict keyed on a turn no
   thread is in. And `T == ShutdownRequest` splits on the phase — 7314 (at or past ShutDown) means
   one of the phase's four inline steps is blocking, and `ShutDownStep(…)` / `DisposingRegistrant(…)`
   say which (a registrant only in the walk); 7318 (below it) means no registrant has run and the
   finding is the transition.
4. **The recursive snapshot below the line.** It carries every hosted hub's `RunLevel`, queue
   depths, executing turn and pending callbacks — that is the reproduction.
5. **`last progress`** — last, and only for the address. Its *level* may be the `BehaviorSubject`
   echo described above.

---

## Who asked for the teardown, and why

`[QUIESCE-START]` names the requester **and the reason** (#3510):

```
[QUIESCE-START] Hosting: requested by portal/nodeops-1 (routed DisposeRequest); why: PackageInstaller.SettleRetypedRoot: recycling the root 'Hosting' WHILE INSTALLING that package …; 4 pending callbacks …
[QUIESCE-START] Hosting: requested by itself — a self-posted DisposeRequest (Hosting), i.e. a rebind or self-heal recycle; why: NodeType rebind: node 'Hosting' is now typed 'Store/Plugin' but its hub activated on '(none)'; …
[QUIESCE-START] Hosting: requested by a direct Dispose() (no routed DisposeRequest); why: reason not stated by the caller; …
[QUIESCE-START] Hosting/Admin/_Activity/compile-state: requested by a cascade from its owner Hosting; why: the owner's own teardown — Hosting was torn down by portal/nodeops-1 (routed DisposeRequest); why: PackageInstaller.SettleRetypedRoot: recycling the root 'Hosting' WHILE INSTALLING that package …
```

**Why it was missing, and why the obvious source could not supply it.** `Dispose()` posts its
`ShutdownRequest` to ITSELF, so that message's `Sender` is always the dying hub — the field that
looks like it answers "who asked" is the one field that cannot. The discriminating fact is one frame
earlier: whether a `DisposeRequest` arrived over the bus at all, and from where. That is recorded in
`HandleDispose`, where such a request is *honoured* (not merely received — the root-mesh refusal
returns without disposing).

**The four readings, and what each rules out:**

| line says | means | rules out |
|---|---|---|
| a named sender | another hub asked — e.g. `PackageInstaller` posting to a package root | a recycle; a host teardown |
| `itself — a self-posted DisposeRequest` | an automatic recycle: `NodeTypeRebindWatcher`, the stale-build convergence, `WithOverlaySelfHeal` | an external actor |
| `a cascade from its owner <address>` | this hub went down because its OWNER did; the `why:` carries the owner's own attribution | this hub having been asked at all |
| `a direct Dispose() (no routed DisposeRequest)` | host teardown or a `using` | **the whole message path** |

### The `why:` field, and why WHO alone was not enough

Three of core's recyclers post to their **own** hub — `NodeTypeRebindWatcher`, the stale-build
convergence in `NodeTypeEnrichmentHelpers`, and `WithOverlaySelfHeal` — so the self-posted reading is
**one word covering three states** ([Controls That Cannot Fail](/Doc/Architecture/ControlsThatCannotFail)).
#3510's leading hypothesis was exactly *"which of those was it?"*, and the sender could never answer
it. `DisposeRequest.Reason` closes that: the poster always knew, and now the request carries it.

🚨 **An omission is REPORTED, never blank.** A `DisposeRequest` posted without a reason prints
`why: reason not stated by the caller` (`DisposeRequest.ReasonNotStated`) — the same rule as
`NodeDiagnosticsOutcome`: a field that simply disappears reads to the next person as *"there was
nothing to report"*. One core poster is still unnamed at the time of writing —
`MeshOperations.cs`'s recycle — and it is that token that says so.

### The cascade reading is the one #3510 actually needed

A hosted hub is torn down by `HostedHubsCollection.DisposeHubsReactive` calling `Dispose()` on it —
a **direct** dispose, so before this every cascaded child printed the fourth line above: the same
sentence a `using` produces. That is #3510's trail one level down. Its stranded writes were owed by
those children (`Hosting/*/_Activity/compile-state`, `Hosting/_Access/Public_Access`), so the child's
line is where a reader lands — and it attributed the teardown to nobody. The root recycle that took
it was invisible from there.

The child now names the cascade, its owner, **and the originating teardown**, which is propagated
unchanged down the tree (so the string cannot grow with depth and a leaf still names the event that
started it). One line, no second log to correlate against.

🚨 The third is not an absence of information — it is the deduction #3510 could not make. That issue
turned on one unknown: the Hosting root was disposed at 23:37:51Z *while its own 145-file install was
in flight*, its per-node children went with it, the writes they owed acks for were stranded, four
creates never got a reply and the install ran out a ten-minute bound. Its own words: *"Who disposed
the root is not in the log at this level"* — so the leading hypothesis (a NodeType rebind posting
`DisposeRequest` to the root) stayed a hypothesis, and its Expected section asks for this line.

🚨 The **self-posted** case is called out rather than printed as an address on purpose: the automatic
recycles post to their own hub, so a bare sender renders `Hosting: requested by Hosting` — true,
useless, and easy to misread as a routing oddity. That case is #3510's leading hypothesis, so it is
the one reading that must not be ambiguous.

**This names the disposer; it does not stop the wedge.** #3510's other two Expectations — deferring a
recycle while an install holds the root, or NACKing every in-flight write under it so the install
fails in milliseconds with a name — are untouched here. `QuiesceStartNamesTheAskerTest` pins all four
readings plus both halves of the `why:` field, and the line is `Information`: a test asserting it must raise its own filter
(`AddFilter("MeshWeaver", LogLevel.Information)`), because `TestBase` binds levels from
`test/appsettings.json` and an Information line is otherwise dropped before any provider sees it.

### Where the `why:` is READ — the gate log already asks for it

`PluginGateRunner` raises three categories to `Information` for exactly this question
(`RecycleAttributionCategories`: `MeshWeaver.Graph.Configuration`,
`MeshWeaver.PluginCatalog.PackageInstaller`, `MeshWeaver.Messaging.MessageHub`), because the gate
otherwise runs at `Warning` and every candidate recycler announced itself into a sink with no
listener. So the reason surfaces in the bake gate log with no further wiring — which is the one log
where the six occurrences of #3510 were read.

### The rebind hypothesis: possible by construction, excluded by measurement

#3510's leading candidate was `NodeTypeRebindWatcher`. Read from code, it **can** fire against the
root of the package currently installing, and that is worth stating plainly because two eliminations
in the thread read as stronger than they are:

- the watcher is armed on **every** instance hub at initialization (`WithInitialization` →
  `RegisterForDisposal(Arm(...))`), package roots included;
- `RequiresRebind` fires on any post-commit `Created`/`Updated` event for that node whose `NodeType`
  differs from the one its hub bound — and the installer's placeholder dance **retypes the root**,
  which is precisely such an event;
- it posts at most ONE self-`DisposeRequest` (`Take(1)`), and skips a hub already `IsDisposing`.

So "it cannot happen" is false. What is true is that it has **never been the observed disposer**:
every measured occurrence carries `PackageInstaller`'s own recycle line at the disposal timestamp,
and the two are separated by ORDERING — the rebind fires at the retype, in the WRITE stage; the
installer's `SettleRetypedRoot` fires after the package's own adoption wave. They are also separated
by TRANSPORT, which is the cheaper discriminator now that the line exists: the rebind posts to
**itself**, and `SettleRetypedRoot` posts from the node-operation issuing hub, so one reads
`requested by itself — a self-posted DisposeRequest` and the other `requested by portal/nodeops-… (routed
DisposeRequest)`. With the reason attached, no ordering argument is needed at all.

## Sighting 2026-09-10 — a verdict that was MINTED and still did not reach the waiter

Recorded here because the evidence is a CI log that ages out, and because it is the *other* half of
#3510's family: a caller owed a reply from an owner that has gone away.

**Measured.** `MeshWeaver.Graph.Test.NackReachesTheWaiterDuringTeardownTest.OwnerDisposingUnderMeshTeardown_StillAnswersTheWaitingCaller`
failed on shard 4 of run
[34513634943](https://github.com/Systemorph/MeshWeaver/actions/runs/34513634943)
(PR #3956, 2026-09-10T18:29:17Z), `Graph.Test Total: 1519, Failed: 1`:

```
Did not expect collection {"3YOdHJMOHEKUFJlwHFjJmg"} to contain "3YOdHJMOHEKUFJlwHFjJmg"
because the owner minted an OwnerDisposing NACK for this …
  NackReachesTheWaiterDuringTeardownTest.cs(242,0)
```

Its own trace, in order:

```
[write]   patch posted with marker teardown-nack-d3197828e2; owner merge is parked
[fence]   caller is armed on the late watch (request=3YOdHJMOHEKUFJlwHFjJmg)
[dispose] mesh disposal invoked — parent is past DisposeHostedHubs
[owner]   TestData/teardown-nack-node is Dead — its disposal registrants have run
```

**Not the diff, and not a catalogued flake.** #3956 touches `deploy/whisper/**` plus two doc pages
and cannot reach `MeshWeaver.Graph.Test`; six sibling PRs built in the same window (#3952, #3957,
#3955, #3959, #3947, #3946) have zero failing jobs; neither twin is in `.github/known-flakes.json`.

### It is a DIFFERENT seam from #3510's, and the difference is where the verdict is

| | #3510's trail | this sighting |
|---|---|---|
| the owner | **lives** — the ROOT under it is recycled | **dies** — it reaches `Dead` |
| the verdict | **never minted**: `PATCH_MERGE_STAMPED → PATCH_ECHO_SEEN → (nothing)`, no bound armed, nobody owes one | minted by the ShutDown-phase registrant, per the assertion this test makes |
| what the caller sees | `ADVANCE_WITHOUT_HANDOFF` at 5 s, then `OwnerUnreachable … no verdict within 31s` | silence, then the full 31 s budget |

So they are two points on one lane, not one defect: #3510 is *nobody owns the answer*, this is *the
answer exists and the waiter does not observe it*. Both surface identically to the caller, which is
why the two get conflated on a first read.

### 🚨 The one thing to check first on the next occurrence

The test's precondition is `owner.RunLevel == Dead`, and its assertion message reads it as *"the
owner is now terminally Dead, so its ShutDown-phase registrant has already run"*. **That implication
holds on ONE of the three paths to `Dead`.** `HandleShutdownCore`'s ShutDown case sets `Dead` in the
success path (after `DisposeImpl()`), **again in the `catch`**, and **again in the `finally`
backstop** — so a `DisposeImpl()`/`messageService.Dispose()` that threw reaches `Dead` with the
registrant's work incomplete, and the precondition is satisfied without the causal fact it stands
for. That is the [Controls That Cannot Fail](/Doc/Architecture/ControlsThatCannotFail) shape *an
input the operator supplies*, applied to a precondition instead of a check.

This is stated as **the first hypothesis to eliminate, not as the cause** — the run carries no
evidence of which path was taken, which is precisely the gap. The discriminator is one line: the
`catch` logs `Error during shutdown of hub {address}` and the success path does not. Read that
before reading anything else, and see [Teardown Verdicts Are Causal](/Doc/Architecture/TeardownVerdictsAreCausal)
for why the precondition was made causal in the first place.

🚨 **Both twins must move together.** `NackReachesTheWaiterDuringTeardownTest` and
`LateNackReenqueueTest` are hand-synced with copies in MeshWeaver.Plugins, compared by that repo's
`TeardownTwinParityTest` at `MW_PLATFORM_REF` — so it reddens in the PIN BUMP, not in core. A change
to what either twin asserts is not done until the Plugins copy carries it (break shape 7; see
[Cross-Repo Pair Gate](/Doc/Architecture/CrossRepoPairGate) → "Shape 7's worst form").

## Resolved 2026-09-11 (#4023): the answer was dropped by the mesh's ROUTER, not by the NACK

The sighting above recurred on MeshWeaver.Plugins run 34581527040 (`Portal hosts (shard 2)`), and
it was reproduced locally: **4 failures in 3,600 iterations** of the test body under CPU contention
(`DOTNET_PROCESSOR_COUNT=2` plus 18 spinning processes), **0 in 200** without it. Each iteration
recorded the armed request's fate trail with extra stages, including — the instrument that decided
it — every stage of the REPLY's own journey mirrored onto its request's trail. The ledger's own
verdict already said *"a reply WAS posted … chase the response delivery"*; until then nothing
recorded that delivery.

### The first hypothesis held — and proved nothing about a NACK

The check this page prescribed came back clean: no `Error during shutdown of hub` in the failing
job (126,780 bytes, ANSI-stripped), and the ShutDown-phase registrant is on every failing trail at
`runLevel=ShutDown`. But it ran with **`claimed=False`**: the once-only ack gate had already been
claimed by a **success** ack. The owner had COMMITTED the patch (`PATCH_MERGE_STAMPED v=2 refused=0
→ PATCH_ECHO_SEEN → PATCH_ACK ok`). In no failing iteration was an `OwnerDisposing` NACK minted, so
"the owner minted an OwnerDisposing NACK" — the assertion's own premise — was false every time it
failed. "The registrant ran" is necessary and not sufficient: read `claimed=` before drawing
anything from it.

### Why #2778's fix "stopped holding": it did not — the test moved off it

- **#2868's direct `Dispatch` never failed.** In every iteration where the registrant claimed the
  gate it dispatched and the watch was consumed (41 of 200 unstressed, 42 of 400 stressed).
- **#3291 moved the test onto another path** (`f92305ae1`, 2026-09-04, "no forced teardown"). The
  parked merge turn now releases on `owner.IsShuttingDown` — which flips at the FIRST instant of
  `Mesh.Dispose()`, through the `CloseCreation` cascade, while the owner is still `Started`. The
  queued merge then commits, the live ack claims the gate, and the registrant correctly stands down.
  Which route the answer took to the armed watch, over 400 stressed iterations:

| iterations | route | since |
|---|---|---|
| 347 | live ack; the owner's route-up finds the parent past `DisposeHostedHubs` and hands it to `IUndeliverableReplySink` | 97a0284f5 (#3303) |
| 42 | the merge did not commit; the ShutDown-phase registrant's direct `Dispatch` | #2868 (#2778) |
| 10 | live ack; the owner's own post is refused and falls through to the sink | #3196 |
| **1 — FAIL** | live ack on the **ordinary** route (owner → mesh → caller's `cache/…` hub), parent still below `DisposeHostedHubs` | — |

So the test stopped exercising #2778's seam in about nine iterations of ten, and started exercising
"does a committed write's ack survive routing through a tree being torn down". That depends on
three OTHER seams, and the fourth route had a hole.

### The failing trail, and the ordering it shows

Two v3 captures, **identical** in shape (iterations 335 and 927; 335 shown):

```
PATCH_ACK ok                        @TestData/teardown-nack-node   +50ms
RESPONSE_POSTED target=cache/…      @TestData/teardown-nack-node   +50ms
RECEIVED runLevel=Started           @TestData/teardown-nack-node   +50ms   (post accepted; routed up)
RECEIVED runLevel=Quiescing         @mesh/…                        +50ms   (a reply is exempt at the Quiescing tier)
QUEUED queue=main depth=4           @mesh/…                        +50ms
ROUTED onTarget=False state=Forwarded @mesh/…                      +67ms   (after the mesh's own DisposeHostedHubs turn)
  — never RECEIVED @cache/… —
DIAG registrant claimed=False runLevel=ShutDown @TestData/teardown-nack-node +125ms
```

Snapshot at the owner's `Dead`: `mesh RunLevel=DisposeHostedHubs`; `cache/… RunLevel=Quiescing
Queue(buffer=0,deferred=0) PendingCallbacks=1[…PatchDataRequest@TestData/teardown-nack-node]` — the
caller's hub alive, its queue empty, waiting for exactly this reply. The watch was **still armed
5,001 ms later**: the caller's own 2 s response wait expires first, and that branch deliberately
leaves the watch armed, so the writer does burn the full 31 s `WriteVerdictBound` and reports
`OwnerUnreachable` for a write that was applied. The remaining teardown is the discriminator: 1,849 ms
locally and 1,948/1,949 ms in both CI failures (the caller's hub waiting out its 2 s quiesce budget),
against a passing maximum of 69–107 ms.

In the passing ordinary-route iterations `RECEIVED @cache` is recorded BEFORE the mesh's own
`ROUTED` stage — the hand-over is inline. Here the mesh reports `Forwarded` and nothing arrives,
which rules out both of `RouteAlongHostingHierarchy`'s direct branches and leaves the routing HANDLER
that runs ahead of them: `MeshBuilder` hands every delivery not addressed to the mesh itself to
`IRoutingService.DeliverMessage`.

### The defect: the third site of "nobody is waiting"

`RoutingServiceBase.RouteInMesh` dropped every delivery once the mesh reached `DisposeHostedHubs` —
no NACK, no log, and `Forwarded` returned — under the comment *"recipients are likely also
disposing"*. That is the sentence #2778 removed from the owner's disposal NACK and #3303 removed
from `HierarchicalRouting`'s route-up refusal. It is false here for the same reason: a hosted hub
whose parent is in `DisposeHostedHubs` has only just been ASKED to dispose, and what a Quiescing hub
does is wait for the replies it is owed.

**The fix** (`RouteReplyDuringMeshTeardown`) is scoped exactly as #3303 scoped its seam: at that
run level a delivery carrying `PostOptions.RequestId` — an answer — is still delivered to a recipient
that ALREADY exists, in the order the live path serves the two recipient kinds: a hosted hub
(`HostedHubCreation.Never`; nothing is built during teardown), then a recipient registered with the
router as a stream (portal and session hubs register this way, and can exist with no hosted hub).
Ordering is the live path's too: while an activation serializer for the address is draining, the
answer joins its queue (#1145), and the serializer carries it on at this run level instead of
dropping it. Everything else keeps the historical drop. The recipient's own intake gate still decides —
a Quiescing hub admits answers by design, a hub past its own `DisposeHostedHubs` refuses them — so
the change adds no admission rule; it stops pre-empting that gate. There is no undeliverable-reply
sink on this path: the mesh hands the router a PACKAGED (`RawJson`) delivery the sink cannot type,
so the case with no live recipient stays a drop, now named on the request's trail
(`REPLY_UNROUTABLE_DURING_MESH_TEARDOWN`).

**Where it applies.** `RoutingServiceBase` backs `MonolithRoutingService` — the monolith and every
CI test mesh. `OrleansRoutingService` implements `IRoutingService` separately and carries no such
guard; a distributed portal does not take this path.

### The controls, and the evidence each can fail

`ReplyRoutedDuringMeshTeardownReachesItsWaiterTest` holds the state open by construction — a
mesh-hosted hub's action block parked on an accepted turn, so it stays below `DisposeHostedHubs`
while the mesh cannot leave it — and hands deliveries to `IRoutingService` exactly as the mesh's
handler does. Every fact is judged once the mesh is `Dead`, after which nothing more can arrive, and
every route error is recorded and asserted absent, so a router that THROWS cannot pass a "not
delivered" check (a review finding on the first version, which only logged it).

| build | answer → hosted hub | answer → registered-stream recipient (no hosted hub) | uncorrelated traffic still refused |
|---|---|---|---|
| unfixed router | **fails** | **fails** | passes |
| the fix | passes | passes | passes |
| over-broad fix (carry everything) | fails on its uncorrelated check | fails on its uncorrelated check | **fails** |
| no registered-stream hook | passes | **fails** | passes |

The stream fact also asserts its own precondition — the recipient has no hosted hub — so it cannot
pass by exercising the hosted-hub branch instead.

### Still open: judging the ordinary route at the owner's `Dead` is a race

One of the four local failures was different (iteration 220 of an earlier run): the reply had reached
the caller's hub queue and was delivered **12 ms after** the assertion. Judging at the owner's `Dead`
is exact for the registrant and sink routes, which complete on the owner's own turns, and not for
the ordinary route, whose last two queues are crossed afterwards — see the correction in
[Teardown Verdicts Are Causal](/Doc/Architecture/TeardownVerdictsAreCausal). Seen once in 3,600
stressed iterations and never in CI. Closing it is a change to what BOTH twins assert (break shape
7), and is not part of this change.

### Hypotheses killed, each by a measurement

- **A drop at the root's "no route while disposing" arm** — zero such stages; `messageHubs` still
  returns a disposing child while it is registered.
- **An asynchronous turn holding the caller's hub** — its queue is empty in the snapshot, and every
  handler it carries is synchronous.
- **Queue depth on arrival** — an iteration passed with the reply behind the same depth of 3, taken
  38 ms after queueing.
- **The owner's commit push holding the caller's hub** — `DataChangedEvent` is handled on the
  synchronization sub-hub, synchronously.
- **Thread-pool starvation** — every monolith hub drains on `TaskScheduler.Default`, and the owner
  went `Started → Dead` in about 80 ms in the very iteration where the reply was lost.

## A REQUEST accepted while live, routed after the mark: refused back to its sender, never dropped

The #4023 fix carried ANSWERS past `DisposeHostedHubs` and kept "the historical drop" for everything
else, on the ground that *"new requests have nothing to finish here"*. That is true of a request that
ARRIVES after the mark — the mesh's intake refuses those, and a hosted hub's route-up refuses them
with a NACK — but not of a request the mesh ACCEPTED while it was live and whose route ENDED after
the mark. Routing a delivery to a not-yet-activated address is asynchronous (path resolution, hub
creation, the per-address activation queue of #1145), so that window is ordinary.

### What was measured

A MeshWeaver.Plugins PR went red on `portal-hosts (Memex.Portal.Shared … leg 4/4)` although its test
(`HeldNodeTypeBundleRetryTest`, 3 ms) passed: the teardown check found one callback pending past the
quiesce budget. Its trail:

```
AWAITING SubscribeRequest→Plugins/_Policy     @cache/…   +0ms
RECEIVED runLevel=Starting                    @cache/…   +0ms
RECEIVED runLevel=Started                     @mesh/…    +1ms   (accepted while live)
QUEUED queue=main depth=1                     @mesh/…    +1ms
ROUTED onTarget=False state=Forwarded         @mesh/…    +26ms  (Mesh.Dispose() ran at ~+13ms)
  — no hub ever RECEIVED it, nothing refused it —
```

The request came from a startup job (`InstalledPackageRepairService` → `EnsureRecordsPartitionReadable`
writing `Plugins/_Policy`) still in flight when the test ended. The target's hub was never activated,
so no per-node hub — and therefore not the access gate — was on the trail: the request ended inside
the mesh's router.

### The defect: every place that ended a route in teardown declined to answer

Every branch of `RoutingServiceBase` that ends a route once the mesh is past `DisposeHostedHubs`
declined to answer a request: the activation queue's teardown guard (`RouteOne`), the top of
`RouteInMesh` and the retry in `EnqueueForActivation` (both dropped non-replies), the NotFound and
route-failure NACKs (`PostNotFound`, `NackRouteFailure`, and `MonolithRoutingService.PostNotFound` —
the usual end of such a route, because `Mesh.Dispose()` freezes hub creation), each guarded by
`Mesh.RunLevel < DisposeHostedHubs`, and the queue's `Dispose`, which cut queued and in-flight routes
silently. Each was the "nobody is waiting" assumption again.

### The fix, and why it cannot storm

`RoutingServiceBase.AnswerRequestRefusedDuringMeshTeardown` gives such a request ONE terminal
`DeliveryFailure` — `ErrorType.ShuttingDown` with the routing layer's own sentence ("Mesh is shutting
down, cannot route to …"), or the verdict the route had already reached (an authoritative NotFound) —
and hands it to the sender the way every teardown-time answer of this router goes: to a recipient that
ALREADY exists (hosted hub, else registered stream), whose own intake decides. The mesh's `Post` is not
used: past `DisposeHostedHubs` its intake admits a reply only until `ShutDown`, and the activation queue
can be disposed later than that. With no live recipient the drop is NAMED on the request's trail
(`REQUEST_REFUSED_DURING_MESH_TEARDOWN`, then `REPLY_UNROUTABLE_DURING_MESH_TEARDOWN`). Each delivery in
the activation queue is answered at most once, by whoever CLAIMS it: its route, when the route STARTS
and before any side effect (the route's verdict or fault NACK then answers), or the queue's `Dispose`,
for a delivery whose route never started. The claim used to be taken when the route reached its
verdict. That raced `Dispose` on another thread: a route that had already handed a request to its
recipient was still refused as "cannot route" (pinned by
`ARequestAlreadyHandedToItsRecipient_IsNotRefusedByTheQueueTeardown`). A route that `Dispose` cuts
mid-flight therefore keeps the historical drop.

**Not covered: a sender that is a hosted hub, waiting behind a queue head that stays pending.** The
queue's `Dispose` runs in the mesh's `ShutDown` phase (a `RegisterForDisposal` action), and that phase
starts only after every hosted hub has finished disposing. So its refusal can reach a registered stream,
but never a hosted sender, which has already sat out its quiesce budget by then. The measured case is
the queued request whose route runs after the mark (above), not this one; this case keeps the
historical behaviour.

It answers only a request whose sender is waiting — one posted through `hub.Observe`, which stamps
`PostOptions.AcceptsProgress` on every request it awaits — never fire-and-forget traffic, never a
reply, never a `DeliveryFailure` or a `[CanBeIgnored]` message (`AnswerPolicy`). The answer is
classified as a ROUTE refusal (no owner banner), so the sync stream rides it out paced and bounded on
its time axis (#6729) and the node stream cache files it in its transient breaker; neither re-asks
unpaced, and a hub that is going down disposes its streams before either budget runs out.

### The controls

`MeshWeaver.Graph.Test.RequestRoutedDuringMeshTeardownIsAnsweredTest` builds the state with fences
only: the activation queue for a real, never-activated node is held at its head (a delivery to a
recipient registered with `IRoutingService.RegisterStream` whose answer is withheld); the sender's real
`Observe` posts the request while the mesh is `Started`, and a marker the sender posts next arrives at a
live hub only after the mesh has queued the request; the sender is parked so it stays below
`DisposeHostedHubs`; the mesh is disposed and waited past the mark; only then is the head released.

| build | request routed in `DisposeHostedHubs` | request in a live mesh |
|---|---|---|
| unfixed router | **fails** — the callback ends in `HubDisposedBeforeResponseException` at the sender's quiesce budget | passes |
| the fix | passes — one `ShuttingDown` NACK, nothing delivered to the target | passes |

`ReplyRoutedDuringMeshTeardownReachesItsWaiterTest` still pins that traffic nobody waits for is refused
without an answer during teardown.

**What this does not cover.** `AccessControlPipeline`'s refusal for a delivery that reaches a hub
whose scope is already gone still skips its NACK when the parent is past `DisposeHostedHubs` ("nobody
is waiting anyway"). That branch was not on this trail — the request never reached a per-node hub —
and it has no deterministic test yet, so it is left unchanged here.

## The install holds the root: deferring a recycle instead of stranding a write (#3510)

Naming the disposer (the section above) made the next occurrence a read. It did not stop the
teardown. This is the part that does.

### What was measured

> The `Hosting` root hub was disposed at 23:37:51Z while `Hosting`'s own 145-file install was in
> flight. Its per-node children — the owners of `Hosting/*/_Activity/compile-state`,
> `Hosting/_Access/Public_Access` — went with it. The `nodeops` handler had already written through
> those node streams and returned `Processed()`, owing its reply to the write's ack; the ack never
> came (`[UpdateQueue] ADVANCE_WITHOUT_HANDOFF … the owner never acknowledged this write`), so the
> reply was never posted, the installer's `Observe` never fired, and the install ran out its
> ten-minute bound as `[FAIL] Hosting — install: TimeoutException`.

Six occurrences, four lost bake seals, one package every time.

### The rule

> **The install is the writer that owns the root's lifetime.** While an install holds a package
> root, a recycle aimed at that root **waits**, and runs the moment the install releases it.

`PackageRootInstallLeases` (mesh-scoped singleton, `MeshBuilder`) is that statement in code.
`PackageInstaller.Install` and `InstallNodeRepoDelta` take a lease on
`TargetPartitionOf(id, manifest)` for the whole run; `HubRecycleExtensions.RecycleNode` and
`NodeTypeRebindWatcher` consult it before posting their `DisposeRequest`.

### Why DEFER and not NACK

The issue offered two remedies. The second — answer every in-flight write under the recycling root
with a NACK the handler turns into the caller's reply — was **measured wrong one lane over**, in
[#3112](https://github.com/Systemorph/MeshWeaver/issues/3112): faulting a write at
`ADVANCE_WITHOUT_HANDOFF` reports failure for a write that **may well have committed**, because the
caller's terminal has already fired at `LOCAL_EMIT` and the 5 s handoff bound is the *writer's*
patience, not a statement about the store. A false "your write failed" is worse than a slow one.

What the NACK arm *can* do correctly is already done and already green: the UPDATE leg's
`RegisterOwnerDisposingNack` mints `OwnerDisposing` — a code the writer **re-enqueues** rather than
surfaces — and `UpsertAnswersWhenTheOwnerGoesAwayTest` pins it. That is the owner *answering*, not
the writer *guessing*, and it is why extending it further is not the remedy left open here.

So: defer. And deferring has exactly one obligation.

### "The install released the root" — why that state always arrives

The lease is taken through `Observable.Using`, so the handle is disposed on **OnCompleted**, on
**OnError**, and on **unsubscribe** — the complete set of ways an Rx subscription can end.

| the install… | releases because |
|---|---|
| succeeds | `Using` disposes the resource on the terminal |
| **faults** | same terminal path — an install that fails is exactly when a deferred recycle must not be stranded |
| is abandoned (its caller's budget elapses, the caller's hub goes down) | the unsubscribe disposes the resource |
| never ends at all | the mesh does — the registry is a mesh-scoped instance, not static state |

🚨 **There is deliberately no timer that force-releases a lease.** "Defer" has to mean *wait for a
state that always arrives*, never *wait a while*: a clock would hand the recycle back the very race
the lease removes, and it is the band-aid this repository refuses. The cost of that choice is that a
leaked lease would be an un-recyclable root — so the release arms are pinned by name
(`AnInstallReleasesItsRoot_OnCompletion_OnFault_AndOnUnsubscribe`,
`AnInstallThatFAILS_StillReleasesItsRoot`) and **a deferral is never silent**: it logs once when it
defers, naming the holder, and once when it proceeds.

### Scope: the ROOT PATH exactly, never the subtree

The lease key is the whole path, and a recycle defers only when its target **is** that path. That is
not conservatism, it is a deadlock avoidance that has to be stated:

- an install **waits** on work beneath its own root — `PackageInstaller.MayPublishIntoRoot` holds
  until the root's in-package NodeType has a loadable build;
- the recyclers that serve those rebuilds — `NodeTypeEnrichmentHelpers`' stale-build convergence and
  `WithOverlaySelfHeal` — live on the per-type hubs **beneath** the root.

Deferring those against the install that is waiting for them would deadlock the install. They are
out of scope, by design.

### And the installer's own recycle is NOT deferred

`PackageInstaller.SettleRetypedRoot` is the lease **holder**. Its teardown is the install's own
ordered act: it sits between the two `RequestReleases` waves because the deferred wave's compiles
read a root that must already carry the package's own binding (#1732), and `WaitForRootReady` holds
the install until the address answers again. A holder deferring against its own lease is a deadlock,
so it posts directly — and the code says so at the post.

What the lease removes is the **second, unordered** teardown. `NodeTypeRebindWatcher` is armed on
every instance hub at activation, package roots included, and `RequiresRebind` fires on precisely
the event the installer's placeholder dance produces — the root's retype. Before this it could post
a `DisposeRequest` at any moment of the write stage, including on top of the fresh activation
`SettleRetypedRoot` had just waited for. It now waits; and because its subscription is registered
for disposal on the hub it would recycle, the installer's own recycle **cancels** it rather than
replaying it afterwards. One recycle per install, not two.

### Both directions, and why the second one is the one to watch

#3965 measured that **a root recycling with no install of its own is the COMMON case**. A change
that deferred every recycle would satisfy the regression case and break the mesh's ability to rebind
a hub at all — a hub left serving the configuration it was born with, which is #1104 all over again.
Every regression case therefore has a paired control holding no lease:

| regression | control |
|---|---|
| `ARetypeOfARootAnInstallHolds_DoesNotRecycleUntilTheInstallReleasesIt` | `ARetypeWithNoInstallHoldingTheRoot_RecyclesAtOnce` |
| `WhileAnInstallHoldsTheRoot_TheRecycleWaitsAndThenRuns` | `WithNoInstallHoldingTheRoot_TheRecycleProceedsAtOnce` |
| `TheRootIsHeldWhileTheInstallRuns_AndReleasedWhenItFinishes` | `AnInstallThatFAILS_StillReleasesItsRoot` |

plus `ALeaseOnANeighbouringRoot_DoesNotDeferThisOne` and
`WithNoLeaseRegistryAtAll_TheRecycleIsUnchanged`, because a fix that keyed on a prefix — or became a
hard dependency on the registry — would look in production exactly like a recycle that never
happened.

Each deferral case asserts the recycle **then runs**, not merely that it did not run. A change that
swallowed the recycle would pass a "did not tear down" assertion and silently re-break #1104.

### The lease names the root the install WRITES under — not the record's partition

The three package kinds do not agree on how that root is derived, and `TargetPartitionOf` answers a
different question (which partition an install *record* is about). `InstallCode` falls back to the
shared `type` partition when a manifest declares no `targetPartition`; the record rule falls back to
the package id. A lease keyed on the record rule would hold `<id>` for a blank-target Code package
whose writes land in `type/<id>` — **a lease on a root nothing is writing to**, which in the log and
in every other test reads exactly like a lease that is working, while the root that IS being written
stays freely recyclable. `PackageInstaller.InstallRootOf` is the one definition, pinned by
`TheLeaseNamesTheRootTheInstallWritesUnder_ForEveryKind` including the control that the other kinds
still resolve to the package id.

### The reach of the gate, and the three teardowns outside it

🚨 **A guard whose reach is assumed rather than written down gets read as a guarantee it does not
keep** — the same defect as the installer's own recycle line, which claimed *"work in flight beneath
this root is answered by the teardown"* and was measurably false one lane over. So, explicitly: the
lease is consulted by `HubRecycleExtensions.RecycleNode` and `NodeTypeRebindWatcher`. These still
post a `DisposeRequest` without consulting it:

| poster | why it is outside | |
|---|---|---|
| `PackageInstaller.SettleRetypedRoot` | it is the lease HOLDER; a holder deferring against its own lease is a deadlock, and its recycle is ordered and waited on | **deliberate** |
| `NodeTypeEnrichmentHelpers` (stale-build convergence, overlay self-heal) | they recycle per-TYPE hubs *beneath* a root, which is work the install is often waiting for | **deliberate** |

🚨 **`MeshOperations.Recycle` — the operations / MCP verb — used to head that table as the one
UNCOVERED case**, and it is the one an operator can reach by hand: it posted its own
`DisposeRequest` and consulted nothing, so recycling a package root mid-install reproduced CD 7950's
harm exactly. It now composes `HubRecycleExtensions.WhenNoInstallHoldsRoot` — the same gate
`RecycleNode` waits on, made public for this and deliberately NOT re-derived, because two copies of
this predicate is how a rule that holds on one surface and not the other drifts apart.

Two things about WHERE the hop sits, both load-bearing. **After the permission fold**: a caller who
may not recycle is refused at once and never waits on somebody else's install. **Before
`RecycleCore`**: the release-request stamp `RecycleCore` issues is itself a write into the root the
install is writing, so gating only the `DisposeRequest` would still let that write race the install
— which is why `OperatorRecycleWaitsForTheInstallHoldingTheRootTest` asserts the operation emits
NOTHING rather than merely that the hub survived. Its negative control (the hop removed, both
projects rebuilt) emits `{"status":"Recycled", …}` while the lease is held; the pass-through case
stays green.

### 🚨 A gate is only as wide as the writers that TAKE the lease, and there was exactly ONE

The table above asks "who posts a `DisposeRequest` without consulting the lease". There is a second,
quieter question with the same consequence and no entry anywhere: **who WRITES a whole tree under a
root without taking one.** A writer that holds nothing is invisible to the gate — both consulting
sites find no holder, both proceed, and the log shows a recycle that looks perfectly ordinary. It is
the same failure mode as an un-run gate: "nobody was installing" and "the installer did not say so"
are indistinguishable from the outside.

Measured 2026-09-14 on `main`: `grep -rn "HoldDuring\|leases\.Hold" src` returned **one** production
site — `PackageInstaller.HoldRootDuringInstall`. Every other writer that lands a package-shaped tree
held nothing:

| writer | what it writes | held a lease |
|---|---|---|
| `PackageInstaller.Install` / `InstallNodeRepoDelta` | the package's tree under its root | yes |
| `GitHubActivityExtensions`' FOUR import entry points | the whole Space tree, **including the `NodeType` retypes `RequiresRebind` fires on** | **no** → now yes |
| the Plugins-side `Store/Publishing/Source/SystemInstall` plan (`CreateRoot` → `RetypeRoot` → `WireSync` → `ImportLatest` → `CompileAllTypes`) | a provisioned Space, root retype included | **no** (MeshWeaver.Plugins; separate change) |

The GitSync half is closed by `GitHubActivityExtensions.HoldSpaceDuringImport`, which wraps **all
four** import entry points in `PackageRootInstallLeases.HoldDuring` keyed on the Space path:
`UpdateToLatestFromGitHub`, `UpdateToProvenCommitFromGitHub`, `ReconcileAtProvenCommitFromGitHub` and
`ReimportFromGitHub`. `CommitToGitHub` is deliberately NOT wrapped: it exports the Space to the repo
and writes no mesh nodes, so holding there would defer recycles for a reader.

🚨 **The fourth one is the lesson, not a footnote.** `ReimportFromGitHub` — the settings tab's manual
re-import — was missed on the first pass because it is the one import that does not go through
`TriggerAuthorizedAsSystem`, so it did not match the shape the other three share. It writes the same
tree they do. A reader who took "the import entry points are covered" on trust would have inherited
exactly the defect this section names: a guard whose reach is assumed reads as a guarantee it does
not keep. Enumerate the writers; do not pattern-match them.

Everything the installer's lease gets, this gets for the same reasons and by the same mechanism: the
hold is `Observable.Using`, so it is released on completion, on fault and on unsubscribe, with no
timer; the key is the Space path matched exactly, so per-type hubs beneath it still recycle and the
import cannot deadlock against the rebuilds it triggers; and a host with no registry passes straight
through, because a mesh that has no registry has no gate to protect either.

`GitSyncImportHoldsTheSpaceRootTest` pins all three release arms, the pass-through control, and — the
control that matters most, because #4009's own review caught exactly this in the installer — that a
**sibling** Space is not held. A lease on the wrong root reads in the log exactly like a lease that
is working.

🚨 **Established from code, not from a measured occurrence on those paths.** No bake failure has yet
been attributed to a GitSync import losing its root; what is measured is that the gate could not see
it. That is the claim.

### Two repairs considered and REJECTED, with the reason

Both were raised in review, both look right, and both are wrong as stated. Recording why is the
point — the next reader will have the same two ideas.

**1. "Make `SettleRetypedRoot` wait for every holder that is not its own."** Two packages can target
one partition, so install A's recycle can tear down a root install B is writing under — a real hole.
But B's own `SettleRetypedRoot` would symmetrically wait for A's lease: **two installs each holding
and each waiting is a mutual deadlock**, which no timeout may resolve (raising one is the band-aid,
and dropping one recycle re-breaks #1732). The sound repair is to serialise installs per root, which
is a different change with its own risk. Until then this is a **known residual**, not a covered case.

**2. "Make the release hand the root atomically to the waiting recycler."** The wide window — the
scheduler hop between the release and the waiter's continuation — *is* closed: `WhenReleased`
re-evaluates the condition on the far side of the hop, recursing on the next genuine release (not a
timer, not a retry, not a poll). What is left is the caller's own emission-to-post distance, with
nothing in between. Closing *that* would mean either posting a teardown from inside the registry's
own synchronisation, or letting a pending recycle RESERVE the root — and a reservation a new install
has to queue behind inverts the priority this whole mechanism exists to protect.

### What this does NOT claim

It does not claim the install can no longer lose a write. Besides the two residuals above, a root
**beneath** an install still hosts per-type recyclers that are deliberately not deferred, and the
installer's own `SettleRetypedRoot` still tears a root down while that root's background pipeline may
be issuing correlated requests — the shape `RetypedRootRecycleNeedsAJobTest` records and #3800
narrowed by declining the recycle when the install wrote nothing. What is closed is the class the
issue named: **the automatic rebind recycle no longer takes a package root down while that package's
own install is writing under it.**

## When the stall is a flood: a stream's update backlog names its writer (#5799)

A disposal stall on a hosted `sync/*` hub reads as pool starvation (`drainsAwaitingScheduler=1`,
nothing dequeued). On memex-cloud, at about 17:42Z on 2026-11-03, the reading also had a named
producer: one owner-side read stream, `sync/ozG3lni4fUqKWuzhIt58Ww`, serving one learner's read of a
quiz node, held **408,637** queued `UpdateStreamRequest`s. Once a worker was free it drained them at
about 12,000 a second, each turn taking 0 ms. Its depth stayed at exactly 408,637 for the whole 8 s
stall, so nothing was arriving while it waited. The backlog had built up before the stall began.

Nothing in the logs could say who posted them. An `UpdateStreamRequest` carries only delegates, so
the hub's queue depth was the only evidence. On an owner-side read stream two kinds of code post
them:

- a layout area's writers, which every render, nested-area emission, `UpdateData` and progress
  line goes through (`LayoutAreaHost` → `Stream.Update`), when the stream serves a
  `LayoutAreaReference`;
- the re-assert of a re-subscribe with the same stream id (`alreadyServing.Update`), when it
  serves a node. Both re-ask paths on the subscriber side allow only one request in flight and log
  at Information. The query for that stream id found none of those lines, so this path is unlikely
  but not excluded.

**The instrument.** `SynchronizationStream` now counts the writes it has posted that have not
started yet. When that count reaches `SyncStreamOptions.UpdateBacklogWarningDepth` (default 1,000),
and again at each tenfold, it logs **one** Warning per depth:

```
[SYNC_STREAM] Update backlog on hub {Hub} (stream {StreamId}): {Depth} writes queued and not yet
started (reporting depth {Threshold}) — the write that crossed it came from {Writer}. Reference
{Reference}, owner {Owner}, subscriber {Subscriber}.
```

`{Hub}` is the sync hub's own address (`sync/{ClientId}`), the one the disposal-stall and
pump-depth lines name, so a search for the stalled hub finds this line. `{Writer}` is the declaring type and method of the delegate the caller wrote. For the value-form
`Update`/`SetFull` that is the caller's transform, not the stream's own wrapper. For a lambda it is
the caller's method as the compiler named it, for example `MeshWeaver.Layout.Composition.LayoutAreaHost.<UpdateArea>b__0`.
The instrument only observes: no write is dropped, refused or delayed.
`UpdateBacklogNamesItsWriterTest` reproduces the flood deterministically: one turn posts 1,500
further writes, and none of them can start while that turn runs. The test pins the named writer.
A negative control posts the same number of writes one after another and is never reported.

**Why there is no "refuse the no-op update" guard at post time.** A no-op is already refused where
it can be decided: the value-form `Update` returns null when the transform leaves the value equal,
and `SetCurrent` does not emit a value-equal patch. Deciding it earlier, when the write is posted,
would mean evaluating the transform against a `Current` read outside the turn. That is the
stale-capture defect described under #945 in `JsonSynchronizationStream`. A layout-area render
(`PushRenderResult`) emits a Full on purpose, so its value-equal re-render is not a no-op either.

**Not established yet:** which writer posted the 408,637 writes, which reference that stream served,
and over what window they built up. The next occurrence names the writer in its first Warning.
Read that line before anything else.

## A drain that is running and began since the last look is progress (#6156)

The detector read "no phase transition for 8 s" as a stall even when a quiesce drain was executing: the
verdict printed `drainsInFlight=1` with no turn on the block, and the next diagnostics line read
`RunLevel=Dead, Disposal=Completed`. The turn counters only move when a handler completes, and the
young-turn check only sees a turn that is on the block at the snapshot instant; a drain loop between two
turns, or unwinding the final `ShutdownRequest`, has neither. `DisposalStallRules.InFlightDrainIsProgress`
now counts a drain as progress when one is in flight, no turn is on the block, and the pump's
`DrainsStartedCount` advanced since the previous look (`[DISPOSE-BUSY] ... a drain is in flight and N
drain(s) began`). The SAME drain in flight across a whole budget with nothing completing is unchanged and
still reaches the verdicts, as does any turn on the block older than the budget. Pinned by
`DisposalStallRulesTest`.

## What this page does not claim

The wedge in #3593 is **not fixed**. What changed is that the next occurrence is nameable: the
verdict no longer sends readers to children that were never asked to dispose, and `drainsInFlight`
plus the dequeue counter decide M1 versus M2 from the log alone. The regression test
(`DisposalStallNamesThePumpTest`) builds the state directly — a hub whose `TaskScheduler` stops
delivering threads after bring-up — and asserts on the emitted verdict, deliberately **not** on
disposal completing.

Related: [Debugging Disposal, Storms and Leaks](/Doc/Architecture/DebuggingDisposalAndLeaks) ·
[Debugging Message Flow](/Doc/Architecture/DebuggingMessageFlow) ·
[Asynchronous Calls](/Doc/Architecture/AsynchronousCalls).
