# A standing watch re-opens after a transient fault, and only after one

Most mesh reads are one-shot. A caller asks, gets an answer or a fault, and the next caller asks
again. The layers below are built for that:

- The query fan-in retries a transient connect fault only **before** a provider's first emission
  (`TransientStorageFaults.RetryTransientConnect`). After it, a re-subscribe would mint a second
  `Initial` into a merge that has already closed its accounting.
- The synced-query cache evicts a chain that faulted (`MeshNodeStreamCache.EvictFaultedQuery`) and
  leaves the retry decision to "the next caller".

A **standing** watch has no next caller. It is one subscription held for the process's life, so it
is the caller. If it does not re-open after a fault, nothing will until the process restarts.

## The defect (MeshWeaver#6183)

The pre-warmer's live NodeType-record census (`DynamicTypePreWarmer.ObserveLiveRecordCensus`, the
`LIVE RECORD CENSUS` sentence of `/health`'s `bake-report`) is such a watch. On memex-cloud, pod
`memex-portal-deployment-65fcf777bc-pt5dc`, at 2026-10-05 23:30:44Z, one
`NpgsqlException: Exception while reading from stream → IOException → SocketException (104)
Connection reset by peer` arrived while the PostgreSQL provider streamed the catalog's rows. The
census ended. `/health` then reported that a record re-keyed after boot was "no longer being watched
for" until the replica restarted.

## The rule

`StandingWatchRecovery.ReopenOnTransientFault` re-opens a standing watch when **both** hold:

1. **The fault is typed as transient** (`StandingWatchRecovery.IsTransient`). That means one of:
   - a database connect or I/O fault (`StorageFaults.IsTransientConnectFault`,
     `InfrastructureFault.IsTransient`);
   - the fan-in's stall terminal (`QueryProviderStalledException`). That is an availability failure,
     never a verdict.

   Anything else ends the watch on its first occurrence, as before: a query or schema error, a
   deserialization defect, a disposed mesh. Re-reading a defect only repeats it on a timer.
2. **The budget is not spent.** The watch gets at most 5 re-opens in a row with no emission between
   them. The backoff is 2 s, 5 s, 15 s, 30 s, then 60 s. An emission proves the watch reads again
   and resets the count. When the budget is spent, the last fault surfaces unchanged. A database
   that stays down is reported after about two minutes, not hidden.

Each re-open calls the factory again. For the census that means asking the synced-query cache
again, and the cache has already evicted the faulted chain. So the re-open gets a fresh upstream,
not a replay of the latched fault. A factory that hands back the same cached observable would defeat
the rule.

**A re-open never nests.** The helper is one flat pipeline, and `RetryWhen` re-subscribes it in
place. An earlier version re-opened from inside its own `Catch`. Each fault then wrapped one more
operator layer around the next opening. That chain, and the stack every later emission climbed,
grew with each fault the watch survived, and it was never released. `StandingWatchRecoveryDoesNotNestTest`
pins this structurally: the number of Rx operator objects the live subscription holds is the same
after 1000 faults as after one, and the old shape grows by at least one per fault. It counts objects,
not stack frames. A frame count depends on what the JIT inlined: on a Release CI host the old shape
measured flat.

The gap is never silent. Before each re-open, the hosted service records the interruption on the
census (`NodeTypeBakeReportRegistry.RecordLiveRecordsFault`), so `/health` degrades and says why. The
next reading clears it (`RecordLiveRecords`). A terminal fault is never followed by a reading, so it
stays on `/health`.

## The build-claim handshake: the same fault in a second shape (MeshWeaver#5716)

The pre-warm sweep starts with a claim handshake to `Admin/Build`. It already retried "no answer in
time" (`BuildProtocolDriver.RetryUnreachableCoordination`, #1635). Once the attempts were spent it
reported `BuildCoordinationUnreachableException`, which sends the decision to the durable-witness
door (#3404).

But "no answer in time" arrives in two shapes, and the handshake knew only one:

| where the bound fired | what the caller receives |
|---|---|
| in this process | `TimeoutException` |
| in the transport (Orleans' 30 s response or placement timeout) | `DeliveryFailureException`, text `Delivery to 'Admin/Build' failed: Response did not arrive on time in 00:00:30 …` |

The router flattens the second shape to text, because the exception object does not survive the
grain boundary. The handshake read it as a hard verdict. It was not retried and not reported as
unreachable, so the witness was never asked and the whole warm-up faulted on one slow exchange. That
happened on memex-cloud, pod `76cf776847-v4txp`, at 2026-09-24 06:51:10Z.

`TransportTimeout.IsNoAnswerInTime` (`MeshWeaver.Messaging`) is now the one definition of both
shapes. The handshake and the view retry (`AreaErrorClassifier`) both use it. It matches only the
transport's own two timeout phrases, never a NACK that carries a verdict. Re-asking is safe: the
claim registration is idempotent per holder, even if the timed-out request did land.

## The same defect in eight more places

A sweep for watches with no guard of their own found the same shape again: a live query subscribed
once, with an error arm that only logs. Each now re-opens.

| site | what one fault used to cost | how it re-opens now |
|---|---|---|
| `InstanceSecretCatalog` (Graph) | every per-sender key refused until a restart (it fails closed) | `SubscribeHubWatcher`. It stays fail-closed (`Faulted`) from the fault until the re-opened query lists the set again. |
| `UiContributionCatalog` (Graph) | menus frozen at the last known set | `SubscribeHubWatcher`. The next full listing replaces the frozen set. |
| `EventSubscriptionRunner`, both live queries (Graph) | no pending subscription fired, no legacy action migrated | `SubscribeHubWatcher` on each |
| `ImageClosureIngest` inbox (Graph) | no closure record ingested | `SubscribeHubWatcher` over one `InboxDrainWatch` opening (see below) |
| `PartitionRegistry` (Graph) | the fault became a `null` that the shared `Replay(1)` entry served to every later caller | the faulted entry is evicted. Its current callers get `null`, and the next lookup opens a fresh query. It also folds the change feed now: a delta for another partition used to read as "no definition". |
| `RegistryUpdateReconciler` module-published inbox (PluginCatalog) | broadcasts drained only at the next boot | `SubscribeHubWatcher` over one `InboxDrainWatch` opening (see below) |
| `InstanceAutoRegistrationService` consent wait (PluginCatalog) | the fault answered `false`, the waiter filtered it out, and registration never ran until a restart | `StandingWatchRecovery.ReopenOnTransientFault` with no budget, so the wait stays open as long as its waiter does. While waiting, the record's node stream stays LIVE: only its first value is bounded. The query and the node stream are independent feeds, so a record that completes on the node stream after the last query emission still registers. |
| `OutboundEmailSender` outbound-mail watch (portal) | no outbound mail sent until a restart | `SubscribeHubWatcher` (`SubscribeOutboundWatch`). A re-open re-offers every still-New mail; the send queue's re-read of the authoritative node still decides each send. |
| `InvitationEmailSender` invitation watch (portal) | no invitation e-mailed until a restart | `SubscribeHubWatcher` (`SubscribeInvitationWatch`). The in-process claim and the durable `EmailSentAt` stamp still decide each send. |
| `RegistryUpdateReconciler` safety net (PluginCatalog) | a pass that faulted outside the per-registry catch ended every later scheduled pass (`.Repeat()` re-subscribes on completion only) | each tick's pass is caught, logged at Warning, and the next interval runs a fresh one |

**The two inbox drains share one opening, `InboxDrainWatch` (Graph).** The listing and the drain
queue are independent. A `listing.Select(drain).Concat()` pipeline held a listing fault back until
the drain in flight finished, so a hung drain kept a faulted query from being re-opened at all.
Now a listing fault ends the opening at once. A claim belongs to the opening that made it until
its drain has run. When the opening ends, every delivery it claimed and did not finish is released,
so the re-opened watch drains it instead of skipping it as already picked up.

**The secret catalog publishes its entries and its fail-closed flag as ONE snapshot.** They used
to be two fields written one after the other. A verifier reading between the two writes could see
the feed as recovered while the entries were still the pre-outage set.

`SubscribeHubWatcher` re-opens after any fault that does not end the watch for good (its own hub
disposing, poisoned own content, its own node gone). It ends with the hub that owns it. Tests drive
the re-open through its `scheduleReEstablish` seam on a manual clock, never on wall time.

### The hub watcher's cadence is paced

`SubscribeHubWatcher` used to re-open after a fixed 1 s and log every re-open at Error, forever.
During a real outage of its source that was about 3600 Error lines an hour per watcher — and the
Error channel files incidents — plus 3600 fresh opens an hour against the dependency that was
failing. It now has the same shape as `StandingWatchRecovery`, except that it never gives up (a
stopped control-plane watcher leaves its hub half-alive):

- **Backoff.** 1 s, 2 s, 5 s, 15 s, 30 s, then every 60 s, counted over consecutive faults with no
  emission between them. An emission proves the source reads again and restarts the cadence at 1 s,
  so one hiccup still costs one second.
- **Levels.** Each re-open is a Warning naming the watcher, the attempt and the delay. The re-open
  that reaches the 60 s cap is reported once at Error as a sustained outage. The first emission after
  that is reported once at Information. A one-hour outage is about 65 opens and one Error line.
- **Signature.** Unchanged. A caller's `scheduleReEstablish` seam still replaces the timer wholesale,
  so the existing manual-clock tests are unaffected.

`HubWatcherPacesItsReEstablishTest` (`MeshWeaver.Hosting.Test`) pins this on virtual time. Putting
back the fixed 1 s / Error-per-re-open body fails both of its tests.

### A re-open needs the fault to arrive

All readers of a hub's own node share one stream, and a live fault is delivered to them in turn. Rx
rethrows a fault for a subscriber without an error handler. That throw ended the delivery, so every
subscriber behind it heard neither the fault nor another state, and a `SubscribeHubWatcher` among them
never re-opened. The framework had such subscribers itself: the persistence sampler and the compile
kickoffs, until #10146 (below).

`GetMeshNodeStream` now keeps the throw with the subscriber that caused it. It logs a
plain rethrow at Debug, because the stream has already reported the fault, and a failing error handler
at Warning. A fault met while a caller is still subscribing throws at that
caller, as before. `AThrowingSubscriberLosesNobodyTheFaultTest` (`MeshWeaver.Graph.Test`) pins both.

The report must not raise a second fault either. `ILogger.Log` throws when a provider fails to write, or
when the logged exception cannot produce its own text. Where something is still owed after the log line (the
next subscriber, a re-open, an answer to a caller), write to `logger.NeverThrowing()`. The hub watcher, the
change feeds, the node stream cache, the data context, the kernel's runs and the module landing do. A logger
looked up at that moment can also fail in the lookup, so `GetMeshNodeStream` guards the whole report.
`AFailingLogLosesNoFaultTest` (`MeshWeaver.Hosting.Test`) pins it.

### The guard

`StandingQueryWatchRatchetGuard` (`MeshWeaver.Documentation.Test`) counts `.Subscribe(` statements
whose chain opens a live query (`.Query<`, `GetQuery(`, `ObserveQuery`) without one of these:

- a one-shot read: `Take`, `FirstAsync` and similar (a `Timeout` alone is not one: it leaves the
  watch standing);
- a write;
- a re-opening helper;
- a top-level `Catch`;
- a forwarding observer;
- an error arm that releases the chain for the next caller.

It is a ratchet, and the count may only fall. It reads text, not symbols, so it MISSES some watches:
a query subscribed in another statement or by a method's caller, a `GetMeshNodeStream` or
change-feed watch, and a standing chain with a per-item `Take`. A green run means no new watch of
the measured shape, not that every watch is guarded. The baseline is zero: the two sites it counted
at seeding, the portal's e-mail senders, are converted.

### Subscriptions of a hub to its own node (MeshWeaver#10146)

A node hub saves its own node through a standing subscription, the persistence sampler. A fault of the
node's stream ended it, and nothing opened it again. A later write by the hub that is not flushed on
commit then existed only in memory. It was saved when the hub was disposed, and lost if the process died
first. The hub's mark of its own writes and the automatic compile kickoffs had the same shape.

They now read the node through `ActivityControlPlaneExtensions.ReopenAfterFault`. It has the hub
watcher's cadence and the same terminal cases, so a hub that failed to initialize is not retried. The
difference is what re-opens: only the source. State behind it survives the fault:

- a pending save and a paced retry of a failed save are still carried out;
- the replayed state is recognised and not saved again;
- a one-shot kickoff that has run stays spent, so a re-open starts no second build.

The two save subscriptions keep delivering while the hub shuts down, because a quiescing hub still
accepts and acknowledges writes. `OwnNodeSubscriptionsReopenAfterAFaultTest` (`MeshWeaver.Graph.Test`)
pins this on a running hub.

## Tests

- `StandingWatchesReopenAfterAFaultTest` (`MeshWeaver.Graph.Test`),
  `PluginCatalogStandingWatchesReopenTest` and `EmailWatchesReopenAfterAFaultTest`
  (`Memex.Portal.Shared.Test`) cover the sites above with
  one script: the first open throws `QueryProviderStalledException`, the watch survives, the
  re-open runs on the test's clock, and a later emission is processed. Each was proven by putting
  back the unguarded shape, which fails it.
- `LiveRecordCensusReopensAfterTransientFaultTest` runs on a real monolith mesh. A test query provider
  answers the catalog query and then dies mid-stream with the incident's exception chain. The fixed
  census re-opens, reads again, and opens a fresh upstream. The negative control runs the raw census
  through the same fault and shows that it terminates. A non-transient fault still ends the watch,
  with no re-open.
- `BuildCoordinationRetryTest` feeds the handshake the router's exact NACK text. It is retried, and
  once exhausted it is reported as unreachable. A routed NACK that carries a verdict is not retried.

## Related

- [The query fan-in's Initial gate is a bound, not a wait](../QueryFanInStallTerminal)
- [Store unreachable is not a refusal](../StoreUnreachableIsNotARefusal)
