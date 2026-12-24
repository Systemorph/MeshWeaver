# A shared query chain must attach a reader in O(1)

Every reader of a `MeshNodeStreamCache` query chain joins three observer lists: the chain's `Replay(1)`, the
release signal `AutoConnectOwnedBy` puts behind each subscriber's `TakeUntil`, and the chain's supersede
signal (`FollowQuery`). Rx's `ReplaySubject`, `Subject` and `AsyncSubject` keep those lists as copy-on-write
arrays. Every subscribe and every dispose therefore allocates an array as long as all the other readers. The
global permission-fold inputs (`$security-roles`, `$security-memberships`, …) are read by every live
permission fold in the process. On those chains a burst of short-lived reads is quadratic in allocation.

Since MeshWeaver#8869 those three lists are `LatestValueSubject<T>` (the `Replay(1)`) and `OneShotSignal`
(the release and supersede signals), both in `MeshWeaver.Messaging`. They keep their observers in a keyed
dictionary under one lock, so attaching and detaching is O(1). The delivery semantics are Rx's: values are
queued under the lock and drained per observer outside it.

## What was measured

**Production, 2026-12-15.** Source: Loki, the `[HEAPSTEP]` lines of `ProcessLivenessHeartbeatService`. The
table sums the three array types `AsyncSubjectDisposable<Unit>[]`, `SubjectDisposable<Unit>[]` and
`IScheduledObserver<IEnumerable<MeshNode>>[]` as a share of all sampled allocation, per ReplicaSet.

| Platform | Public instance | Company instance |
|---|---|---|
| 4.0.15533 – 4.0.15595 (2026-12-14) | 0–19 % | 0–19 % |
| 4.0.15608 | 64 % | 68 % |
| 4.0.15609 | 88 % (6,667 GiB sampled over 669 steps) | 81 % (7,188 GiB over 717 steps) |
| 4.0.15634 | 81 % | 73 % |

The three types arrive in near-equal shares, about 2.2–2.5 GiB each in a 10 s window. That fits the reading
that they are the three lists one subscription joins.

**What it did to the company instance.** The rolling update at 09:00Z on 2026-12-15 left three replicas
serving. From 09:02Z those three had Gen2 collections about once a second, GC pauses of 48–136 s per
10 minutes and ThreadPool queues in the thousands. Two symptoms followed:

- **#8869.** The query fan-in's Initial gate fired `QueryProviderStalledException`: 343 lines on two replicas
  between 09:41Z and 09:48Z. On the worst replica, 254 of 259 carried a ThreadPool reading of ≥ 1,000 queued
  work items (median 3,831).
- **#8867.** Owners' writes timed out under an editor: `MeshNode Unknown … TimeoutException` on every field
  save of one node between 09:51Z and 09:52Z.

The same signature returned on later replicas of the same build (13:00Z, 15:00Z) without a roll. So the roll
concentrated the load, but it is not the cause.

**The fix, in a unit measurement** (`ScalableSubjectsTest`, Release, arm64). One subscribe+dispose with
20,000 other observers attached allocates:

| Subject | Bytes per cycle |
|---|---|
| Rx `ReplaySubject<int>(1)` | 320,376 |
| `LatestValueSubject<int>` | 256 (also 256 at 100 observers) |
| `OneShotSignal` | 112 (also 112 at 100 observers) |

## A shared chain must also share what is derived from its snapshot

Attaching in O(1) removed the array copies. What was left, once they were gone, was the work each reader did
AFTER attaching (MeshWeaver#9614). `GetSharedQuery` hands every hub a memoised observable whose `Select` converts
the rows' content, and a `Select` runs per subscriber. So every permission check converted every membership, role
and grant row of the mesh again, and `ResolveUserGroups` then built the graph of all groups from them to look up
one person. A change to a role or a membership makes every open read re-check at once, so the cost of that moment
was (open reads) x (rows), inside a budget each re-check has to meet on its own. In the allocation samples of
2026-12-22, taken with the arrays already gone, `Enumerator[MembershipEntry]` and `MeshNode[]` were the largest
types that name the permission fold.

A permission input is now converted once per snapshot, for every hub (`PermissionInputSnapshot`), and the group
graph is built once on it. Rules that keep this safe:

- **Rows are shared, verdicts never.** Every check still runs for its own subject and path.
- **Only the platform's own record types are shared**: `GroupMembership`, `Role`, `AccessAssignment` and
  `PartitionAccessPolicy`. One row that converts to anything else, or not at all, sends the whole snapshot down
  the per-reader path, which registers types on demand and reports what did not convert.
- **There is nothing to invalidate.** The conversion is keyed by the snapshot itself. A committed change is a new
  snapshot.

`APermissionInputIsConvertedOncePerSnapshotTest` pins the sharing across two hubs, and that an open check still
follows a membership that is added and removed.

## Not established

- **What multiplied the churn at 4.0.15608.** Between 4.0.15595 and 4.0.15608, core changed only #8865 (a log
  line) and #8866. #8866 made `$security-memberships` the union of the content fan-out and an anchored read of
  `Admin`. Nothing in that change adds a subscription per read. Registry-served modules (MeshWeaver.Plugins)
  also changed in that window. Neither was isolated. The sampler records types, not stacks.
- **How many readers the hot chain held.** No counter records it. The per-cycle cost above is an upper bound on
  what one read now costs, whatever the count.

## Rules

- A subject that many readers share, and that readers attach to and detach from per read, is a
  `LatestValueSubject<T>` or a `OneShotSignal`, never Rx's `ReplaySubject`, `Subject` or `AsyncSubject`.
- Measure with `GC.GetAllocatedBytesForCurrentThread` at two crowd sizes. Keep a negative control that shows
  the Rx subject growing, so the measurement cannot pass vacuously.

Related: [QueryFanInStallTerminal](../QueryFanInStallTerminal) · [LiveQueryRequeryCost](../LiveQueryRequeryCost).
