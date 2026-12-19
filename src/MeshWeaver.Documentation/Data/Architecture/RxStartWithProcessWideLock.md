---
Name: Rx StartWith and Merge Take a Process-Wide Lock
Category: Architecture
Description: Why Rx's StartWith and Merge serialise every subscriber in the process on one Monitor, how a pool-stall capture caught 14 workers queued on it during a hub teardown burst, and the inline operators the hub's hot paths use instead.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg>
---

# Rx StartWith and Merge Take a Process-Wide Lock

`source.StartWith(value)` and `a.Merge(b)` look free, but they are not. System.Reactive builds
`StartWith(value)`, `a.Merge(b)`, `Observable.Merge(a, b)` and `sources.Merge()` from
`ToObservable(ImmediateScheduler.Instance)`. On every subscription, `ImmediateScheduler`'s recursive
`Schedule` creates a new `AsyncLockScheduler`. That class is a `LocalScheduler`, and the
`LocalScheduler` constructor calls `System.Reactive.PlatformServices.SystemClock.Register`. `Register`
takes **one process-wide `Monitor`**, on its static `HashSet<WeakReference<LocalScheduler>>`, and adds
an entry to it.

So every subscription of those operators, on every thread of the process, waits for the same lock.

## What it measured

Measured with System.Reactive 7.0.0 on net10.0, in Release. Each operator was subscribed on one thread
while another thread held `SystemClock`'s lock.

| blocks on the lock | does not |
|---|---|
| `StartWith(v)` | `StartWith(Scheduler.CurrentThread, v)`, `Prepend(v)` |
| `a.Merge(b)`, `Observable.Merge(a, b)`, `new[] { a, b }.Merge()` | `new[] { a, b }.ToObservable().Merge()` |
| | `Concat`, `Amb`, `CombineLatest`, `Zip`, `Catch`, `Return`, `Range`, `Generate`, `Repeat`, `Defer` |

Throughput: 640,000 `StartWith` subscriptions on 32 threads take 726 ms, against 28 ms for
`Return(v).Concat(source)`. After 10,000 live `StartWith` subscriptions, 2,570 schedulers were still
registered in the set.

## How it showed up in production (#5799, #5388)

The `[POOLSTALL]` queue-delay capture on memex-cloud `…6b68589447-px94w` was taken on 2026-11-11 at
09:27:09Z. A probe item had waited 5.10 s, and 16,294 items were queued over 39 threads. The capture
printed its largest shape like this:

```
×14:
   at System.Threading.Monitor.Enter_Slowpath(...)
   at System.Reactive.PlatformServices.SystemClock.Register(LocalScheduler)
   at System.Reactive.Concurrency.ImmediateScheduler.Schedule[...]
   at System.Reactive.Linq.ObservableImpl.ToObservableRecursive`1+_[[System.Int64]]...
   …
-> ×14 called from:
   … Amb … Take
   at MeshWeaver.Messaging.MessageHub.StartQuiesceWait(...)
   at MeshWeaver.Messaging.MessageHub.HandleShutdownCore(...)
LOCK waiting to enter a monitor at System.Reactive.PlatformServices.SystemClock.Register(...)
LOCK ×1 candidate holder: … HashSet`1.Add … SystemClock.Register …
```

That is the `StartWith(-1L)` of the Quiescing wait. It ran once per hub during a burst in which 47
hosted `sync/*` hubs were being disposed. Fourteen of the pool's workers were waiting for one lock
inside Rx, and the hubs they were tearing down reported `THE PUMP IS NOT TURNING`.

Holding the lock in a test showed which other hub paths needed it:

- `MessageHub.ApplyTimeout`'s `StartWith`, which runs on **every** request/response;
- the disposal watchdog's `StartWith`;
- the `Merge` calls in `HostedHubsCollection` (the disposal join and the in-flight creation drain),
  in `HubStepsInFlight.Idle` and in `MessageHub`'s dispose legs and subtree progress.

## The rule

On a path that a hub runs per request, per read, per frame or per teardown, use the operators in
`MeshWeaver.Messaging.InlineRxOperators`:

- `source.StartWithInline(value)` instead of `source.StartWith(value)`. It is
  `Observable.Return(value).Concat(source)`.
- `first.MergeInline(second)` and `sources.MergeInline()` instead of `Merge`. These are
  `Return(first).Concat(Return(second)).Merge()` and `sources.Select(Return).Concat().Merge()`.

They behave the same as the Rx operators. The value is emitted synchronously during `Subscribe`, and the
sources are subscribed synchronously and in order. The ordering was measured to be the same even
inside a `CurrentThreadScheduler` trampoline, where a hub turn runs. They are built only from operators
that take no scheduler, so nothing is registered and no lock is taken.

These sites were migrated with the fix:

- `MessageHub`, `HostedHubsCollection` and `HubStepsInFlight`: every site above;
- the `StartWith` calls in `PermissionEvaluator` and `DeclaredPointRead` (the read gate);
- the `StartWith` calls in `MeshNodeStreamExtensions`, `IoPoolRegistry`, `MeshNodeStreamCache`,
  `MeshService` and `RoutingQuiescence`.

### The turns of `sync/*` hubs

#5799's verdict, `THE PUMP IS NOT TURNING`, is printed for hosted `sync/*` hubs: their drain was handed to
`TaskScheduler.Default` and no worker started it. A worker parked on this lock inside one hub's turn is a
worker no other hub's drain gets, so every lock-taking subscription on a turn those hubs take all the time
feeds the starvation. Holding the lock in a test over a hub with live remote streams
(`SyncHubTeardownTakesNoProcessWideRxLockTest`) found two that survived the first migration:

- **Every data write.** `WorkspaceOperations.Change` merged the per-data-source results with
  `applied.Merge()`, subscribed inside the owner's `DataChangeRequest` turn. A `dotnet-stack` of the stuck
  test showed that turn in `Monitor.Enter` under `SystemClock.Register`, called from
  `Merge.Observables` ← `ToArray` ← `DataExtensions.HandleDataChangeRequest`. The client applied the write;
  the owner never did.
- **Every followed read, once per revision.** `ClientSubscriptionReadAdmission.AdmitEachRevision`
  (used by `JsonSynchronizationStream.FollowReadAdmission` and `MeshNodeStreamCache`) built its pipeline
  with `Observable.Merge(a, b)` and each revision's decision with `Refused.Merge(First)`.

Both now use `MergeInline`. The teardown of the `sync/*` hubs themselves already completed under the
hold after #8140; the test keeps it pinned, and with the inline operators pointed back at Rx's own
`StartWith`/`Merge` it parks `Dispose()` for as long as the lock is held.

### Every `src/` call, and a ban that keeps it that way (#9589)

The first two migrations covered the hub's own paths. 242 calls elsewhere in `src/` still took the lock:
layout areas, settings tabs and GitSync views, but also the per-read and per-delete paths of
`MeshWeaver.Mesh.Contract`, `MeshWeaver.Hosting` and `MeshWeaver.Graph`. Every one of them now uses
`InlineRxOperators` (`Prepend` in the two assemblies that cannot see it: `MeshWeaver.Data.Contract` and
`MeshWeaver.Reactive.Assertions`).

The population cannot grow back. `Microsoft.CodeAnalysis.BannedApiAnalyzers` runs on every `src/`
project (root `Directory.Build.props`) against `BannedSymbols.RxProcessWideLock.txt`. A call to a banned
overload is RS0030, and `TreatWarningsAsErrors` turns that into a build error. `test/` is deliberately not
covered, because its negative controls call the locking operators on purpose. The list was found by
MEASURING every overload that takes no scheduler, not by reading names:

| blocks — banned | does not — allowed |
|---|---|
| `StartWith(params T[])`, `StartWith(IEnumerable<T>)` | `Merge(IObservable<IObservable<T>>)` and its `maxConcurrent` form |
| `Merge(a, b)`, `Merge(params IObservable<T>[])` | `Merge(IObservable<Task<T>>)` |
| `Merge(IEnumerable<IObservable<T>>)` and its `maxConcurrent` form | |

`InlineRxOperators` gained `MergeInline(params IObservable<T>[])`. The bounded form's replacement is the existing
`MergeBounded(n)`, which is also stack-safe.

🚨 **The analyzer reads only files named `BannedSymbols.txt` or `BannedSymbols.*.txt`.** A file with any
other name is still handed to the compiler as an additional file, and it enforces nothing. That is exactly
what happened while this change was being made: `RxProcessWideLock.BannedSymbols.txt` produced a clean
build with every banned call still in place. A mistyped documentation id in the file fails just as
silently. `LockingRxOverloadsAreBannedTest` (MeshWeaver.Messaging.Hub.Test) pins all of this:

- it measures every scheduler-free `StartWith` and `Merge` overload of the Rx assembly under test while
  the lock is held, and requires the banned list to EQUAL the set that blocked;
- it resolves every banned id against that assembly;
- it fails when an Rx upgrade adds an overload this table does not measure;
- it checks the wiring and the file name.

Every case is warmed once before the hold. A cold Rx type whose static constructor builds a
`LocalScheduler` singleton registers under the same lock, so without the warm-up a cold run reports the
scheduler-free `Merge` as blocking.

**Three seeds that never seeded.** `.StartWith([])` binds the collection expression to Rx's `params T[]`
ITSELF and so emits nothing. This was measured on an `IObservable<string[]>` and on an
`IObservable<IReadOnlyList<T>>`. Three sites wrote it, each expecting an empty first value:
`GitHubSyncMenuProvider`, `SettingsMenuItemsExtensions` (the person-app lane) and `CreateLayoutArea`
(the partition-owning types). The #9589 migration removed them to keep behaviour; #9670 then made each a
real seed, `.StartWithInline([])`, so each view renders before its provider answers. `StartWithInline`
takes ONE value and has no `params` form, so `[]` is converted to the element type and is emitted once.
`EmptySeedTest` (MeshWeaver.Messaging.Hub.Test) pins both halves: Rx's `StartWith([])` emits nothing,
and `StartWithInline([])` emits exactly one empty value. In `src/` the ban already makes the trap a build
error. A repository that does not carry the ban (an in-mesh source, a satellite) has to watch for the
literal `.StartWith([])` itself.

In-mesh NodeType sources are not covered: they compile live against the portal image, not under this
`Directory.Build.props`.

**Test.** `HubPathsTakeNoProcessWideRxLockTest` holds Rx's `SystemClock` lock on a dedicated thread.
While the lock is held, a request/response round trip and a hub's teardown must both complete; with
the lock held they complete within about 50 ms. The negative control is Rx's own `StartWith`, which
must NOT complete under the same hold. Run against the unfixed hub, the test fails on the round trip:
*"a request/response round trip must not need Rx's process-wide SystemClock lock"*.
`SyncHubTeardownTakesNoProcessWideRxLockTest` (MeshWeaver.Data.Test) does the same over a hub with live
remote streams: its teardown, a write through a remote stream, and a read admission's revisions must all
complete under the hold. It runs `Dispose()` on a thread of its own, because a `Dispose()` that waits for
the lock would otherwise block the test thread and only be measured after the hold ended.

## Related

- [Which Kind of Silence](../WhichKindOfSilence) — the `[POOLSTALL]` capture that named this, and how to read its group headers.
- [Removing Hand-Woven Concurrency Gates](../RemovingHandWovenGates) — the volatile-flag park the test uses.
