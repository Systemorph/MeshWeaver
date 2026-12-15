---
Name: Rx Subjects Copy Their Observers on Every Subscribe
Category: Architecture
Description: Why a shared Rx subject with many standing readers allocates quadratically under reader churn, how it starved a portal pod until every permission check timed out, and the ReplayOneSubject the query cache uses instead.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 12h4l3-9 4 18 3-9h4"/></svg>
---

# Rx Subjects Copy Their Observers on Every Subscribe

System.Reactive's `Subject<T>`, `AsyncSubject<T>` and `ReplaySubject<T>` keep their observers in an
immutable array. Every `Subscribe` copies the array with one more entry, and every dispose copies it with
one entry fewer. On a subject with N standing observers, one reader that subscribes and leaves therefore
allocates two arrays of N references, 16·N bytes on a 64-bit process.

That is harmless for a private subject with a handful of observers. It is quadratic for a **shared** chain
that many readers stand on while short-lived readers come and go.

## What it did in production

Every reader of a `MeshNodeStreamCache` query chain (`GetQuery`, and with it every permission-fold input)
subscribed to three Rx subjects:

| subject | where | array type it copies |
|---|---|---|
| the replay buffer, `ReplaySubject<IEnumerable<MeshNode>>(1)` | `MeshNodeStreamCache.GetQueryRaw` (`Multicast`) and `FoldInputReplay` | `IScheduledObserver<IEnumerable<MeshNode>>[]` |
| the supersede signal, `AsyncSubject<Unit>` | `MeshNodeStreamCache.QueryChain` (`FollowQuery`'s `TakeUntil`) | `AsyncSubjectDisposable<Unit>[]` |
| the release signal, `Subject<Unit>` | `OwnedConnectionExtensions.AutoConnectOwnedBy` (per-subscriber `TakeUntil`) | `SubjectDisposable<Unit>[]` |

On the company instance, 2026-12-15, one portal pod's `[HEAPSTEP]` line sampled 14–21 GiB allocated per
10 s from 12:45Z to 13:16Z, about 95 % of it those three array types in roughly equal parts. The same
signature had run on that pod since at least 10:43Z, and on the replicas of the 09:00Z roll. The GC paused
~1 s in every 10 s, Orleans logged thread-pool stalls, and `[LIVENESS] poolPending` rose to 4,209 at
13:04:58Z while the pool completed ~500 items per 10 s. From 13:04Z every permission check on the pod
stayed undecided past its 20 s establishment budget, and the callers logged the honest no-verdict refusal
as `DeliveryFailureException`: the virtual data sources of the `Store` hub (46 times in 11 minutes,
MeshWeaver#8875) and the thread chat composer (MeshWeaver#8874). Those log sites were correct; the
host under them was starved.

## The rule

A subject that **many readers subscribe to and leave** — a shared replay, a per-chain signal every reader
takes `TakeUntil` on — must not be an Rx subject. Use
[`ReplayOneSubject<T>`](https://github.com/Systemorph/MeshWeaver/blob/main/src/MeshWeaver.Messaging.Hub/ReplayOneSubject.cs):

- subscribe and dispose are O(1) (a linked-list node under a lock); the observer snapshot is rebuilt only
  at the next emission after a membership change, so churn between emissions costs one copy, not two per
  reader;
- the semantics are `ReplaySubject<T>(1)`'s: the latest value, then every later notification, in order,
  without gap or duplicate; after a terminal, the latest value and then the terminal;
- no observer callback runs under the subject's lock: each observer drains its own queue, so a re-entrant
  notification is delivered after the current one and an observer that throws does not wedge later
  delivery.

A one-shot signal (`AsyncSubject` semantics: `OnNext` + `OnCompleted`, late subscribers told at once) is a
`ReplayOneSubject<Unit>` too.

Private subjects with a few observers can stay Rx subjects; the cost is per standing observer.

## Proof

`ReplayOneSubjectTest` (MeshWeaver.Messaging.Hub.Test) pins each arm of the contract against
`ReplaySubject(1)`. Its allocation test measures 2,000 subscribe/dispose cycles beside 5,000 standing
observers: `ReplayOneSubject` stays under 1 KiB per cycle, and its control arm requires Rx's
`ReplaySubject` to read above 40 KB per cycle on the same churn, so the measurement can see the defect.

## Not established

- **Which readers churn.** The sampler records types, not stacks. The likely churners are one-shot reads
  (`Take(1)`) of a query chain that also has long-lived followers, such as standing permission follows on
  a hot partition's access query. The fix removes the quadratic cost whichever caller it is.
- **Why one pod and not its siblings.** The pod had been up longest, and the cost grows with the number of
  standing readers on the pod.

Related: [Rx StartWith and Merge Take a Process-Wide Lock](../RxStartWithProcessWideLock) · [The Portal Heap Is Hubs](../PortalHeapIsHubs).
