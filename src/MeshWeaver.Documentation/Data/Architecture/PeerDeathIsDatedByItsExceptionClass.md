---
Name: Peer Death Is Dated by Its Exception Class
Category: Architecture
Description: "A silo that is frozen and a silo that is gone produce DIFFERENT Orleans exceptions, so the changeover between them dates the loss of reachability to the second — and with the container exit to corroborate it, the crash. Measured on 2026-09-17, when one pod's SIGSEGV was filed as three separate issues because each replica's view of it was fingerprinted on its own."
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><polyline points="12 6 12 12 16 14"/><path d="m4.9 4.9 14.2 14.2"/></svg>
---

# Peer death is dated by its exception class

> **A peer silo that is REACHABLE-BUT-MUTE and a peer silo that is GONE fail differently, and the
> changeover between the two exception classes timestamps the transition to the second.** A process
> that is frozen — writing a core dump, say — still holds its sockets open, so calls to it connect
> and hang, and die on a client-side timeout. Once its sockets are gone the same calls are refused
> at once. When a log shows `TimeoutException` stopping and
> `SiloUnavailableException` / `ConnectionFailedException` starting, that boundary is when the peer
> stopped being reachable — and everything before it is the peer failing, not a defect where the log
> site is.

🚨 **The transition dates a loss of reachability, not by itself a process exit.** A refusal is equally
what a network partition, an iptables/routing change, a NetworkPolicy edit or an evicted endpoint
produces while the peer is still running. Corroborate before calling it the exit: the container's
`finishedAt`, a restart count, a new silo generation at the same address, or the peer's own last log
line. In the case below the container exit is independently measured and lands **between** the last
timeout and the first refusal, which is what promotes the reading from "unreachable" to "dead".

With that corroboration the pair is the discriminator that settles "why did the silo drop?", and it
is available from an ordinary red-log feed with no cluster access at all.

## The measured case, 2026-09-17

Three issues were opened against the control instance for what turned
out to be one pod's crash. The deployment ran two replicas of
`meshweaver.azurecr.io/memex-portal-ai:3.0.0-ci.8710`:

| | pod | node | Orleans silo |
|---|---|---|---|
| **A** | `…-6c967c7c4c-2k4xb` | `aks-silos-10171001-vmss00001u` | `10.244.5.183:11111` gen `148598547` |
| **B** | `…-6c967c7c4c-kdff5` | `aks-silos-10171001-vmss00001x` | `10.244.3.244:11111` gen `148598327` |

B logs its own address as the sender on every failure line, so **B = 10.244.3.244 is measured**.
A's identity is one inference step, and the pod CIDRs settle it: `Ops/Status/<control>` (scraped,
`notScraped: false`) shows the *replacement* pods as `10.244.5.112` on node `…1u` and `10.244.3.205`
on node `…1x`, so node `…1u` carries `10.244.5.0/24` and node `…1x` carries `10.244.3.0/24`. B on
`…1x` is `10.244.3.244`, consistent; A on `…1u` must be a `10.244.5.x`, and with exactly two replicas
the only other silo in the namespace is `10.244.5.183`. **A = 10.244.5.183.**

### The timeline

| UTC (2026-09-17) | Event | Basis |
|---|---|---|
| 18:36:35 → 18:37:05 | **A stops answering** — `createdump` suspends every thread and begins writing. The fault is somewhere in this 30 s window, not at its start: the request that first timed out was issued at ~18:36:35 and expired at 18:37:05, and a hang anywhere between the two produces the same line | bounded, not pinned — the operation-start clock is not in the log |
| 18:37:05.302 | first of **8 `TimeoutException: Grain placement operation timed out`** on B, firing at 18:37:05 / 18:37:35 / 18:38:05 — one Polly 30 s budget apart | measured |
| 18:38:04 | **A's container exits 139** (`reason=Error exitCode=139`) | measured (`kubectl describe`) |
| 18:38:05.833 | **last** placement timeout on B | measured |
| 18:38:07.368 | **first** `ConnectionFailedException: Unable to connect to S10.244.5.183` on B | measured |
| 18:38:07.768–770 | **13 `SiloUnavailableException`** on B, deregistering `MessageHubGrain` activations from A's directory partition | measured |
| ~18:38:49 | A's container restarts in place — same pod IP, **new silo generation `148675152`** | inferred from generation arithmetic |
| 18:38:07 → 19:19:50 | 39 further connect failures — A never becomes reachable again for **41 minutes** | measured |
| 18:56:32 | **B takes a SIGSEGV** | measured — its dump is named `coredump.1.1789671392`, and that suffix is a Unix timestamp |
| 18:57:49 | B's container exits 139; a 12.8 GB dump lands on the data volume | measured |
| 19:19:20 → 19:19:41 | **A crashes a SECOND time — `signo 6` (SIGABRT), not SIGSEGV**; 5.2 GB written in 22.75 s, `Target process is alive` | measured (A's own log) |
| 19:19:50 | B's last complaint about A — 9 s after A's second dump completed | measured |
| 19:40:23 / 19:42:16 | replacement pods start on `3.0.0-ci.8844` | measured (`Ops/Status/<control>`) |

Two things in that table were not in any of the three issues. **A crashed twice**, and its second crash
was a *different signal* — `SIGABRT`, which is a `FailFast`/abort path, not the `SIGSEGV` the issues
describe. And B's 41 minutes of connect failures end within ten seconds of that second dump, so the
"A never came back" stretch has an ending as well as a beginning.

🚨 **The retrospective window was reachable, and assuming otherwise would have lost all of this.**
Fleet Loki retention [has been measured as short as one hour](/Doc/Architecture/LogEntriesAreAQueryResult),
which is a good reason to distrust a zero — but it is not a reason to skip the query. Filtering a
`Logs` action to a pod that **no longer exists** makes every returned line in-window by construction
and makes a zero a clean negative; asked that way on 2026-09-18, this deployment still held pod A's
lines back to **06:14:24Z on 09-17**, nearly 24 hours. Measure the coverage; do not assume it.

The same probe shows this instance had also written core dumps on **2026-09-14 at 20:24:45Z**, from
an older replica set — so the 09-17 pair is a recurrence, not a first.

**Read the middle three rows together.** The timeouts stop at 18:38:05.833. The container exits at
18:38:04. The refusals start at 18:38:07.368. One class of failure ends and another begins across
the exit second, and neither class appears on the other side of it. That is not a coincidence to be
argued about — it is the two mechanisms, and it dates A's death without any cluster read.

### What each issue was actually looking at

- The placement timeouts are **B watching A freeze**. `createdump` suspends every thread in the
  target process but the kernel keeps its listening sockets, so Orleans' directory lookup for the
  grain connects and then waits forever, and Polly cuts it at 30 s. The grain named in the timeouts
  is incidental — it is whichever grain happened to need a directory hop into A's partition.
- The deregistration failures are **B watching A's socket close**. The batch was B's own routine
  idle-activation collection; only its *failure* came from A, and it failed at the first instant that
  failing was possible.
- The crash is the event. Both other log sites are downstream of it and neither can be fixed where it
  is logged.

🚨 **A consequence for automated triage.** Each replica fingerprints its own view, so one crash
produced three issues, two of them filed against the surviving pod. An incident whose `pods:` list
names only the *survivor* is a strong hint that the subject is the pod that is missing — a dying
process logs least about its own death.

## The crash itself is a known fingerprint — and it had never been seen in production before

🚨 **Do not re-theorise this crash, and do not fingerprint it on `si_addr`.**
[Debugging Native Crashes](/Doc/Architecture/DebuggingNativeCrashes) carries **sixteen** dissected
sightings between 2026-08-06 and 2026-09-11 of one fault — the runtime dereferencing an object whose
**MethodTable word reads exactly zero**. What all sixteen share is:

```
SEGV_MAPERR · TRAPNO=14 · ERR=0x4 · RIP inside file-backed libcoreclr · MethodTable word == 0
```

🚨 **`si_addr` is explicitly NOT part of that fingerprint.** It is only the offset of the field being
read through the zeroed header — `0x0` for `m_dwFlags` in fourteen sightings, `0x4` for `m_BaseSize`
in two — and the page settles this as a measurement, from two dumps 33 hours apart on the same
runtime binary. So the crashed portal's `[createdump] … signo 11 (000b) code 0001 errno 0000
addr (nil)` establishes **`SIGSEGV` and `SEGV_MAPERR` and nothing more**; the `(nil)` is not
corroboration, and reading it as such is the mistake this paragraph exists to stop.

The fields that would actually decide it — `TRAPNO`, `ERR`, the `RIP` RVA, and whether the word at
the cursor reads zero — were not extracted when the issue was filed, and the dump is still on the
instance's `memex-data` PVC. **Getting them is the whole next step**, and that page gives the recipe.

If they match, this is not a new defect. It would also be the first time the family is seen outside
a CI test host: all sixteen are `FutuRe.Test`, `GitSync.Test` and `Hosting.Orleans.Test`, and this
would be a **production portal**.

### What is NOT ruled out: a disposal overlapping a new instance

The obvious reach is ALC churn, and this instance supplies it spectacularly. `NodeTypeRelease` nodes
carry a store-wide `assemblyStoreVersion`, and each is a distinct compiled assembly (the artifact
path embeds it, `Essentials_Email/v4136-…dll`, and consecutive releases of one NodeType carry
different content hashes and *non-consecutive* numbers, so other NodeTypes consumed the numbers
between):

| Release | UTC | `assemblyStoreVersion` | rate since previous |
|---|---|---|---|
| `Essentials/OperationRequest/…145447` | 14:54:47 | 2731 | — |
| `Essentials/Email/…181121` | 18:11:21 | 4136 | **1,405 assemblies in 3 h 16 m — one every 8.4 s** |
| `Essentials/Email/…185613` | 18:56:13 | 4150 | 14 in 45 m (A already dead) |
| `Essentials/Email/…193655` | 19:36:55 | 4192 | 42 in 41 m |

`Essentials/Email` alone was recompiled **47 times on 2026-09-17** — against a maximum of **seven**
on any other day back to 08-30, and **zero on 09-16** (counted over the complete 79-release history
of that NodeType, `truncated: false`). Every publishing build calls
`EvictSupersededContexts(nodeName, keep: ctx)` → `UnloadContext` → `NodeAssemblyLoadContext.Dispose()`
→ `CompleteUnload()` → `Unload()`, so the portal was minting and retiring collectible load contexts
at roughly one every eight seconds for hours before it died.

🚨 **Read the RCA's elimination list carefully before concluding either way — two of its entries are
flagged `⚠️ Unsound as written (2026-09-11)`, and they are exactly these two.**

- *Use-after-unload of a collectible ALC* was falsified three ways, **but those three arguments
  exclude only "a freed collectible MethodTable being dereferenced"**. The zeroed word belongs to a
  default-context object, so they are silent on **an unload IN PROGRESS** — and the `alc=1`
  checkpoint cannot see a context that is unloading.
- *A teardown-ordering race* was dismissed on clean `DISPOSE_DONE` records, **but `DISPOSE_DONE` is
  written when `Unload()` has been requested, before any context is freed.** The page's own words:
  *"A clean log is exactly what the overlap looks like."*

So the standing guidance — that a SIGSEGV here is **a disposal overlapping a new instance**, not a
runtime fault — is not contradicted by these dumps; it is the reading they leave open, and the
correction is dated the same day. What is excluded is the narrower *stale pointer into an already
unloaded ALC*. What zeroes the word remains unsettled across all sixteen sightings.

That makes an instance retiring a collectible context **every 8.4 seconds** a live and relevant
observation rather than mere background: it is a high rate of exactly the operation the open
hypothesis turns on. It is not evidence that the hypothesis is right — the 2026-08-17 sighting had
eleven collectible NodeType ALCs live and the page still calls that workload rather than cause — but
anyone testing "does an unload overlap something still running" now has a production instance that
does it hundreds of times an hour.

### The separate, real finding: this instance's recompile rate

Independent of the crash, one NodeType recompiling 47 times in a day — and the store taking 1,405
new assemblies in three and a quarter hours — is worth a question of its own. A `NodeType` rebuilds
when any node in its `sourceVersions` set moves, and that set is wide (the `Essentials/OperationRequest`
release of 14:54:47 lists about fifty source nodes, many of them under `Store/**`), so a single
busy source fans out across every NodeType that names it.

## A second case, 2026-09-22 — one departure on the public instance, filed as seven issues

The departed silo is `S10.244.9.90:11111:149090968`. Its generation dates its start to
**14:09:28Z**. The two survivors that logged about it were `…-5c444645f8-8pdzb`
(`S10.244.5.129:11111:149091044`, started 14:10:44Z) and `…-89868db67-xg22d`
(`S10.244.2.195:11111:149092846`, started **14:40:46Z**). The second one belongs to a new
ReplicaSet, so a roll had begun about 45 s before the first line. Generations count seconds from
2022-01-01T00:00:00Z.

| UTC (2026-09-22) | Event | Basis |
|---|---|---|
| ≤ 14:41:00 | Directory lookups into 9.90's partition start hanging | inferred: the first placement timeouts expire at 14:41:30 against a 30 s budget |
| 14:41:30 | First `TimeoutException: Grain placement operation timed out` on xg22d (`messagehub/Doc/Architecture/PolicyNotProse`). Its innermost frame is `PlacementService.cs:602`, which is the `_grainLocator.Lookup(...)` await: the **directory lookup**, not local placement | measured (#5334) |
| 14:41:30 | First `ConnectionFailedException: Unable to connect to S10.244.9.90:11111:149090968, will retry after …` on 8pdzb, raised from `LocalGrainDirectory.LookupAsync` | measured (#5333, #5336) |
| 14:41:41 | First `SocketConnectionException … Error: HostUnreachable`: from these callers, the endpoint could no longer be reached at all. That is a caller-side reachability loss, not by itself proof the pod is gone | measured (#5338, #5342) |
| 14:41:52 | Last placement timeout (8pdzb, `messagehub/user-b/_Install/LinkedIn`). This is within 30 s of the first refusal, so the lookup behind it was issued before the refusals began | measured (#5340) |
| 14:42:06 | Last connect failure | measured (#5338, #5342, #5343) |

This is the same two-mechanism shape as the 09-17 case: first the peer is mute, then it cannot be
reached. Here, though, the survivors never reached that address again before they stopped asking,
and no new generation appeared at it. In the 09-17 case the peer restarted in place under a new
generation. `HostUnreachable` is only the callers' view. A deleted pod produces it, but so do a
broken route or a network policy (see the caveat at the top of this page). So it is consistent with
the pod being deleted rather than restarted, and it does not prove that.

### One event, seven tickets, three log sites

| log site | what it is | issues |
|---|---|---|
| `Polly[3]`, `Source: 'Orleans.Placement/(null)/Retry'` | Orleans' own placement retry giving up | #5333, #5342, #5343 |
| `Orleans.Messaging[100071]` "Failed to address message", `ConnectionFailed` / `HostUnreachable` | the rejected message, one line per message | #5336, #5338 |
| `Orleans.Messaging[100071]` "Failed to address message", placement `TimeoutException` | the same rejection when the lookup hung instead of being refused | #5334, #5340 |

Every sample names the same destination silo, or falls inside its window on the same two pods. None
has a MeshWeaver frame.

### 🚨 `fail: Polly[3] … Handled: 'True', Attempt: '3'` means the retries RAN OUT

Orleans places a grain through the `Orleans.Placement` resilience pipeline
(`OrleansRuntimeResiliencePolicies`). The pipeline puts a `PlacementTimeout` (30 s) around a retry
that runs `PlacementMaxRetries` (3) more times on `OrleansException` or `TimeoutException`, with a
100 ms exponential base delay. Polly's telemetry logs a handled attempt at **Warning**, but it logs
the handled **final** attempt at **Error** (`TelemetryUtil.ReportFinalExecutionAttempt`). So
`fail:` together with `Attempt: '3'` is the fourth and last try. Placement gave up and the message
was rejected. The next line on the same pod is the `Orleans.Messaging[100071]` rejection of that
message. `Handled: True` means only that the exception is one the retry strategy handles. It does
**not** mean the retry absorbed it. Three of the 09-22 issues read it as absorbed.

### What MeshWeaver does with the rejected delivery

The messages are `IMessageHubGrain.DeliverMessage` calls that `RoutingGrain` makes. Two things
happen, depending on the exception:

- **`OrleansMessageRejectionException` (connection failed) is RE-SENT.**
  `RoutingGrain.DeliverToGrainObservable` retries it with a fresh `GetGrain` up to 6 times. The
  delay starts at 250 ms, doubles each time and is capped at 3 s, so the whole budget is about 10 s.
  Once that runs out, `IsDepartedSiloRejection` classifies the failure as `ShuttingDown`. Consumers
  that resubscribe (`SynchronizationStream`, `MeshNodeStreamCache`) ride it out instead of tearing
  down.
- **A placement `TimeoutException` is re-sent ONCE for a NACK, and not at all for a forward
  delivery** (#9473). The message was never addressed to a silo, so sending it again cannot duplicate
  it. That makes it the opposite of a response timeout, where the callee may already hold the request
  (#1172). `OrleansRoutingService.IsPlacementTimeout` tells the two apart by Orleans' own message, and
  only when that message names the grain that was called.
  - **NACK:** `RoutingGrain.DeliverNackToGrainObservable` allows one more attempt. A dropped NACK is
    silent for its sender, which then waits out its whole request budget. The limit is one because an
    attempt can take the full 30 s placement budget while it holds a dispatch slot. A second placement
    timeout is reported at Error as an undeliverable NACK.
  - **Forward delivery:** the sender gets a terminal `Failed` after the first attempt. Whether that
    verdict should be transient is still an open design question.

### What is NOT established

It is **not** known whether 9.90 left gracefully (the roll) or crashed. A graceful stop writes
`ShuttingDown` to the membership table before the process exits (`MembershipAgent`), and the
survivors then stop addressing the silo. Here the survivors kept addressing it for ≥ 36 s after the
refusals began. That fits a row that stayed `Active` until the survivors' probes voted it out.
`Memex.Portal.Distributed` deliberately widens that vote to `ProbeTimeout` 15 s ×
`NumMissedProbesLimit` 5, about 75 s. It would equally fit a graceful stop whose table write did
not complete. The same deployment logged Postgres TLS-handshake cancellations at 14:42 and 14:44
(#5314), and the membership table lives in Postgres. The read that settles it is a `Logs` action
filtered to the pod that owned `10.244.9.90` (a `5c444645f8` pod, started 14:09:28Z), with the
query `Graceful shutdown aborted|Application is shutting down|NT_SIGINFO|Dump successfully written`,
plus that container's exit reason.

## A third case, 2026-12-22 — a heap-exhausted peer dies in the middle of a roll

[#9923](https://github.com/Systemorph/MeshWeaver/issues/9923),
[#9924](https://github.com/Systemorph/MeshWeaver/issues/9924) and
[#9925](https://github.com/Systemorph/MeshWeaver/issues/9925) were filed from instance telemetry within
six minutes. An image roll was in progress, so roll churn was the obvious reading. It was wrong: the
silo every line names was not being replaced. It ran out of heap.

| UTC (2026-12-22) | Event | Basis |
|---|---|---|
| 17:04:08 | **Another** pod leaves as planned: `Application is shutting down...`, silo stop complete in 4.8 s. None of the three signatures follows it | measured |
| 17:10:32 | The dying pod's heap reads 4.20 GiB | measured (`[LIVENESS]`) |
| 17:12:16 → 17:14:23 | Heap 4.36 → 4.31 GiB. Back-to-back stop-the-world collections of about 2.3 s take over; the last tick counts 17.9 s of GC pause in 18.0 s and 18,370 queued work items | measured |
| 17:13:21 → 17:14:54 | Calls to hubs on that pod fail, and senders are answered `Failed` | measured |
| 17:14:29.4 | `Unhandled exception. System.OutOfMemoryException`, then signal 6 | measured |
| 17:14:29.6 → 17:14:52.3 | `createdump` writes 7.2 GB in 22.6 s | measured |
| 17:14:52.8 | First refused connection on the peers | measured |
| 17:14:53.5 → 17:14:56.3 | 9 × `Orleans.Messaging[100071]` with its `Polly[3]` twin (#9923, #9924) | measured |
| 17:14:57.1 | Membership declares the silo dead; the deregistration batch in flight to it breaks (#9925) | measured |
| 17:15:37.8 | The **same pod** logs `Application started`: a restart in place | measured |

**Two checks separate this from roll churn, and both are cheap:**

- **Did the silo in the address log `Application is shutting down...`?** This one did not. That a roll
  is running somewhere in the deployment says nothing about the silo that vanished.
- **Did the same pod name start again?** A rolled pod is replaced under a new name. A crashed container
  restarts under its old one.

🚨 **The harm comes BEFORE the refusals.** Once the socket is closed, a rejected delivery is re-sent
through a fresh placement. While the peer is still up but starved, a call to it times out, and a
`TimeoutException` is terminal for the sender (`Failed`). So the lines that were ticketed mark the
recoverable phase, and the minute and a half before them is where callers failed.

🚨 **The dead process reports nothing about itself.** Instance telemetry keeps its error ledger in
memory and sends it every 15 minutes, so the out-of-memory signatures died with the process. All three
tickets came from survivors. An unexplained burst of these signatures is a reason to look for a crash,
not evidence that there was none.

**Not established:** what retained the heap (the dump was not analysed), whether any write was lost in
the dying process, and the final answer given to each of the 9 rejected deliveries.

## How to use this

1. When a silo "drops", find the two exception classes and the second between them before reading any
   log site as a defect. `TimeoutException` on one side and `SiloUnavailable`/`ConnectionFailed` on
   the other brackets the exit.
2. Identify the peer by **pod CIDR**, not by guessing: a scraped `Ops/Status/<deployment>` gives
   pod→node→IP for the live replicas, and each node owns one pod subnet.
3. Treat an incident whose `pods:` names only surviving replicas as a report *about* the missing one.
4. Read the silo **generation** in the address (`…:11111:148598547`): it is allocated at silo start,
   so a changed generation at an unchanged IP is a container restart in place, and the difference
   between two generations is the difference between their start times in seconds.
5. To get a dead pod's own account, aim a `Logs` action at its **pod name**. A pod that no longer
   exists cannot emit new lines, so every row is in-window by construction, nothing the probe itself
   logs can match it, and a zero is a clean negative. Narrow the `query` to the header lines
   (`NT_SIGINFO|Dump successfully written|Writing minidump` returns three rows per dump) — a bare
   `.` spends the whole 300-line budget on one dump's `ReadVirtual` noise.
6. A `createdump` file name ends in a **Unix timestamp** (`coredump.1.1789671392` = 18:56:32Z), so it
   dates the fault itself, which is earlier than the container's `finishedAt` by however long the
   dump took — 79.7 s for a 12.8 GB dump here. During that write every thread is suspended and the
   sockets stay open, which is precisely the interval the peer spends timing out.

Related: [Debugging Native Crashes](/Doc/Architecture/DebuggingNativeCrashes) ·
[Log Entries Are a Query Result](/Doc/Architecture/LogEntriesAreAQueryResult) ·
[NodeType Compilation](/Doc/Architecture/NodeTypeCompilation) ·
[Operating from the Portal](/Doc/Architecture/OperatingFromThePortal)
