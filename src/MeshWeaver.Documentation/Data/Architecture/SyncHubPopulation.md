---
Name: The sync/ Hub Population
Category: Architecture
Description: A sync/ hub is not an independent population — there is exactly one per SynchronizationStream, and one cross-hub subscription makes two of them. What retires a Started one under a live parent is a single idle sweep whose window is refreshed by the very writes that orphan streams into it.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 6h16"/><path d="M4 12h16"/><path d="M4 18h16"/><circle cx="8" cy="6" r="2"/><circle cx="16" cy="12" r="2"/><circle cx="8" cy="18" r="2"/></svg>
---

# The `sync/` Hub Population

A 26 h production replica held **9 398 `MessageHub` instances**, of which **6 925 were `sync/` hubs
at `RunLevel=Started`** — about 2.7 GB of a 3.5 GB live heap (#3432). This page is what the code says
about where they come from and what is supposed to take them away. It is a **narrowing, not a
diagnosis**: the sections marked 🚨 NOT ESTABLISHED are still open.

🚨 **The cause was established on 2026-09-10, by experiment on a live replica: the READ path minted one
`sync/` hub per `GetDataRequest`.** See [The Read Path Minted a Hub Per Read](../ReadPathStreamMinting),
which also carries the live census that decomposes the population into its holders — and re-scopes the
evicted-stream mechanism to 1 parked stream in 475.

## 1. A `sync/` hub is not a population — it is one field of a stream

`SynchronizationStream<T>`'s constructor mints exactly one, unconditionally, for every stream:

```csharp
// src/MeshWeaver.Data/Serialization/SynchronizationStream.cs
var syncHub = Host.RunLevel > MessageHubRunLevel.Started
    ? null
    : Host.GetHostedHub(
        SynchronizationAddress.Create(ClientId), ConfigureSynchronizationHub, HostedHubCreation.Always);
…
Hub = syncHub;
syncHub.RegisterForDisposal(_ => ReleaseHub());
```

And **one cross-hub subscription builds two streams, hence two hubs**:

| side | who builds it | where |
|---|---|---|
| client | `JsonSynchronizationStream.CreateExternalClient`, `Host` = the subscribing hub | `JsonSynchronizationStream.cs` |
| owner | `Workspace.SubscribeToClient` → `CreateSynchronizationStream` → `ReduceStream(… WithClientId(request.StreamId))`, `Host` = the owner's hub | `Workspace.cs` · `WorkspaceStreams.cs` |

Both carry the **same** `ClientId`, so the two hubs share an address string while living under
different parents.

**This settles the first of #3432's open questions.** The dump's own arithmetic agrees:

```
6 925 Started sync/  +  1 495 Dead sync/  =  8 420
SynchronizationStream total                =  8 461     (0.5 % apart)
```

So there is no separate "sync hub leak" to explain. **The question is entirely "why are there 8 461
live `SynchronizationStream`s"**, and each one costs its own service scope and
`TypeRegistry` (~390 KB, of which ~173 KB is framework metadata duplicated per hub).

## 2. What retires one — three paths, and only one of them applies here

🚨 **This table is about the STREAM's lifetime. The registry-level account — which collection roots a
`sync/` hub, what takes it out, and which `(RunLevel, IsDisposing)` states can persist there — is
**§8 below**, written against the code after the retire-and-replace change, and it is the half that
says which of these hubs *cannot* be removed versus *is removed only when X happens*.**


| path | where | which population it reaches |
|---|---|---|
| the stream is disposed | `SynchronizationStream.Dispose()` disposes its own `Hub` | the 11 |
| the **parent** hub is torn down (circuit ends, `DisposeRequest`, recycle) | `HostedHubsCollection` → the `RegisterForDisposal(_ => ReleaseHub())` hook (#3427) | the 1 485 measured **Dead** |
| the cache releases the path | `MeshNodeStreamCache` idle sweep → `TryReleaseUnwatched` → `DetachUpstreams` → `TearDownEntry` → `stream.Dispose()` | **the Started population — and nothing else does** |

The middle row is #3321 step 3, and it is why the `Dead` bucket exists at all. It does not touch a
hub whose parent is alive. So for a **`Started` `sync/` hub under a live parent — which is this
issue's entire 6 925 — the idle sweep is the only reaper in the process.**

`MeshNodeStreamHandle.DetachUpstreams()` is reachable from nowhere else, and it is also the only
thing that collects the change-feed-**parked** predecessors described below.

## 3. The sweep's predicate, and why traffic defeats it

```csharp
// src/MeshWeaver.Hosting/MeshNodeStreamCache.cs — Entry
public bool TryMarkIdleEvicted(TimeSpan idleWindow)
{
    lock (gate)
    {
        if (evicted || subscribers > 0
            || Environment.TickCount64 - lastActiveAt < (long)idleWindow.TotalMilliseconds)
            return false;
        evicted = true;
        return true;
    }
}
```

Window 10 minutes, swept every minute (`MeshNodeStreamCacheOptions`). Two conjuncts, and the option's
own summary states what refreshes the second: *"Every `GetStream` subscription, unsubscription **and
`Update`** on the path refreshes the window."*

🚨 **The `subscribers` count is NOT the Rx-subscriber trap** `Workspace` warns about. That warning
("the reduce chain subscribes to the stream ITSELF, so an evicted stream measures 2–3 subscribers and
never reaches zero — implemented, measured and reverted") is about a *different, abandoned* mechanism
at the workspace layer. `Entry.subscribers` is a purpose-built refcount moved only by
`TryAddSubscriber`/`RemoveSubscriber` from the cache's own `SharedView`, and the internal hydration
subscription bypasses it. **It genuinely can reach zero.** Anyone reasoning about #3432 from the
`Workspace` comment alone will mis-attribute this.

What actually holds the sweep off is the other conjunct.

## 4. The change-feed orphan — the write both creates it and postpones its collection

🚨 Since [#1174](https://github.com/Systemorph/MeshWeaver/issues/1174) this runs only for change
events no mirror can be held to (a delete, a recreate, a version-less recycle broadcast); a versioned
`Updated` keeps the stream — see [Live Mirrors and the Change Feed](../LiveMirrorsAndTheChangeFeed).
The measurement below predates that.

`Workspace.EvictForPath` runs on **every** change-feed event for an owner path and removes **every
identity's** cached stream for that owner:

```csharp
_evictedRemoteStreams[removed.Value] = 0;
ReclaimIfUnheld(removed.Value);        // disposes ONLY if no declared lease remains
```

The mesh-node cache's hydration is a declared holder **for the entry's whole life** — that is
deliberate, and `MeshNodeStreamHandle.Subscribe` says so: *"The lease lives exactly as long as this
subscription. The shared mesh-node cache's hydration comes through here, so its entry IS the declared
holder of the path's upstream for the entry's whole life — which is what makes every OTHER
(write-scoped) stream for the same path reclaimable on eviction."*

So on the first write to a cached path:

1. the entry's stream **S1** is removed from `_remoteStreamCache` and parked;
2. `ReclaimIfUnheld(S1)` finds the hydration's lease and does **not** dispose it;
3. nothing re-points the hydration — the sweep *"only ever CLOSES idle entries; it never
   re-subscribes anything (the 2026-06-08 rule)"* — so the entry keeps reading **S1** forever;
4. the next reader or writer misses the cache and builds **S2**, which becomes the cached one.

From then on the path holds **two live streams — four `sync/` hubs, ~1.5 MB** — where the design
intends one. Write-scoped streams still churn correctly (an unleased evicted stream *is* reclaimed at
once), so the accumulation is a **floor of one orphaned pair per cached, written path**, not growth
per write.

🚨 **And the same act does both halves:** the `Update` that fires the change-feed event which orphans
S1 is also an `Update` that `Touch()`es the entry, pushing the 10-minute window out. **A path written
at least once every ten minutes can never be released, so its orphan can never be collected.** The
only reaper is switched off by the traffic that feeds it.

That is the answer to *"is the retirement path missing, or present-but-not-firing?"* — **present, and
structurally unable to fire on exactly the paths that generate the garbage.**

## 5. Bounding

Neither cache has memory-pressure eviction or any other TTL:

- `Workspace._remoteStreamCache` — a plain `ConcurrentDictionary` keyed by
  **`(Owner, Reference, Identity)`**, so a path read under N identities holds N streams.
- `MeshNodeStreamCache._streams` — a plain `ConcurrentDictionary` keyed by path. (The
  `MemoryCache` in the same file is the **write**-queue's, not this one's.)

So the live-stream count is bounded only by *(distinct paths × identities) touched since process
start*, with the per-path floor above added on top.

**Since then** `MeshNodeStreamCache._streams` is bounded twice: in time by the idle window (§10.2) and
in number by `MeshNodeStreamCacheOptions.MaxUnwatchedReadStreams` (§11). `_remoteStreamCache` is not
bounded in number.

## 6. 🚨 What is NOT established

🚨 **Partly superseded.** [The Evicted-Stream Retention](../EvictedStreamRetention) closes the
"what holds them" half for one named mechanism, with a controlled two-arm test rather than a dump: a
change-feed eviction parks a remote stream, and `ReclaimIfUnheld` returns without disposing whenever
the stream carries **no lease entry at all** — so every unleased call site (including
`LayoutExtensions.GetControlStream`, i.e. every rendered layout area) retains one stream, and two
`sync/` hubs, per change event. It also rules out static state and timers as roots, and replaces the
referrer walk below with two field reads on the singleton `Workspace`. What stays open is the
magnitude, not the mechanism.

- **Whether the 8 461 are garbage.** A portal with thousands of open Blazor circuits, each holding
  live layout-area streams, is *supposed* to look like this. Sections 1–5 explain the shape of the
  population, not that it is waste.
- **The split** between the per-path floor of §4 and legitimately-live streams. That is the number
  that decides whether #3432 is a leak with a fix or the per-hub DI cost the issue's own third
  outcome row describes.
- **Whether #3427 moved this number.** Still not re-measured; no deployment carried `f41f8bda` at the
  time of the last attempt.

## 7. The discriminator — a ratio, from data the existing plan already collects

#3432's plan calls for a ClrMD **referrer walk**, which is the expensive half and needs a dump that
(measured) restarts the replica. §1 makes a much cheaper reading decisive, and it comes off
`dumpheap -stat`, which that plan already takes:

> **count `MeshNodeStreamCache+Entry` alongside `SynchronizationStream`.**

| reading | what it means | what to do |
|---|---|---|
| streams ≈ **2 ×** entries | the §4 floor dominates: one change-feed orphan plus one live stream per cached path | a fix with a named code path — release the entry's lease on eviction (or re-point the hydration) so `ReclaimIfUnheld` collects S1. Halves the population without touching anyone's live view |
| streams ≈ **1 ×** entries | no orphaning; the population is one stream per cached path | the leak framing is **falsified** — this is per-hub DI cost (#3432's third outcome row); close it and open the metadata-sharing issue |
| streams **≫ 2 ×** entries | something outside the mesh-node cache mints them | look at the identity dimension of `_remoteStreamCache`'s key (§5) before anything else |

No referrer walk, no field traversal, no second dump — one extra line of a histogram the plan already
produces. 🚨 It does **not** replace the referrer walk for the third row; it tells you whether you
need one.

## 8. The registry account: what roots a `sync/` hub, and what takes it out

Sections 1–7 are about the STREAM. This section is about the HUB, read off
`HostedHubsCollection` and `MessageHub` as they stand today. It answers the question the dump's
histogram poses — *what can a `Started` `sync/` hub be?* — by construction rather than by inference,
and it distinguishes **cannot be removed** from **is removed only when X happens**.

### 8.1 One root, and it is the parent's registry

A `sync/{clientId}` hub is a HOSTED hub. There is exactly one creation site (§1), and every hosted
hub enters its parent's registry through one method:

```csharp
// src/MeshWeaver.Messaging.Hub/HostedHubsCollection.cs — Track
private void Track(IMessageHub hub)
{
    messageHubs[hub.Address] = hub;
    hub.RegisterForDisposal(h =>
        messageHubs.TryRemove(new KeyValuePair<Address, IMessageHub>(h.Address, h)));
}
```

`messageHubs` is an instance `ConcurrentDictionary<Address, IMessageHub>` on the collection, whose
lifetime **is the parent hub's**. There is a second root beside it, `retiring`, a
reference-keyed dictionary of hubs taken out from under their address but still tearing down; `Hubs`
enumerates both, which is why a census walking `Hubs` sees a retired hub too.

### 8.2 Three removals, all of them self-driven

| # | what removes the entry | when it runs |
|---|---|---|
| 1 | `Track`'s own registrant | in the hub's **ShutDown** phase — `DisposeImpl` is reached from nowhere else, and it is what walks the composite the registrant sits in |
| 2 | `RetireCorpse` | only from a lookup for that exact address, only with `HostedHubCreation.Always`, only at `RunLevel >= ShutDown`, only while the collection itself is not disposing. Moves the hub to `retiring` |
| 3 | the `retiring` entry's own subscription | on that hub's `DisposalCompleted`, i.e. at `Dead` |

**Nothing else removes a hosted hub from its parent's registry. There is no sweep, no idle eviction,
no cap, and nothing anywhere asks "is this hub still needed".** Removal 1 is the hub disposing
itself; removals 2 and 3 only move a hub that is *already* disposing. So the registry is a pure
consequence of who calls `Dispose()`, and for a `sync/` hub that is: the stream's own
`Dispose()`, the parent's teardown, or a routed `DisposeRequest` — §2's table.

🚨 **Removal 2 is lookup-triggered, not self-triggered.** Retire-and-replace made the *hand-out* safe;
it did not make the registry self-cleaning. A hub wedged at `ShutDown` that no `Always` lookup ever
asks for again stays in `messageHubs` for the parent's life. That is #4883's wedge showing through,
deliberately left there.

### 8.3 The `(RunLevel, IsDisposing)` cross-tab — which cells can persist

`IsDisposing` is `disposalStarted`, set as the FIRST statement of `Dispose()`, before it posts
`ShutdownRequest(Quiescing)`. The `RunLevel` only moves when the action block dequeues that request.

| cell | what it is | can it persist? |
|---|---|---|
| `Started`, **false** | nobody has asked this hub to die | **Yes, indefinitely — by construction, not by defect.** Removal 1 is the only route out and nothing has started it. Whether the hub is garbage is entirely a question about the stream that owns it |
| `Started`, **true** | `Dispose()` ran; the turn was never dequeued | **Yes, unboundedly.** Invisible to a `RunLevel`-only histogram — it reads identically to the row above |
| `Quiescing`, true | draining accepted work, off the block | Bounded by the quiesce budget **only if** the block can dequeue the next phase |
| `DisposeHostedHubs`, true | joined on the hosted subtree | **Yes, unboundedly** — the join carries no deadline by design, so one child that never completes holds it forever |
| `HostedHubsDisposed`, true | — | **No: empty by construction.** The level is declared and never assigned; the phase sequence goes `DisposeHostedHubs` → `ShutDown` |
| `ShutDown`, true | past the flip, not yet past the registrant walk | Microseconds normally; **unbounded if the ShutDown turn wedges**, and then only a lookup takes it out (§8.2) |
| `Dead`, true | terminal | Should not appear in `messageHubs` at all: `Dead` is assigned strictly after `DisposeImpl` has run removal 1. Present ⇒ the removal did not run |
| anything, in `retiring` | retired predecessor | Until `DisposalCompleted` — so a wedged teardown keeps it, visible in `Hubs` and in the owner's disposal join |

### 8.4 A second retention class the histogram cannot see: the registrant composite

A hub's registered cleanups live in one `CompositeDisposable`:

```csharp
// src/MeshWeaver.Messaging.Hub/MessageHub.cs
private readonly CompositeDisposable disposables = new();
public IMessageHub RegisterForDisposal(IDisposable disposable)
{
    disposables.Add(GuardRegistrant(disposable));
    return this;
}
```

**A plain registration is append-only.** `CompositeDisposable.Add` never prunes, and nothing removes
an entry added through `RegisterForDisposal`, so such a registrant is held — with everything its
closure captured — for that hub's whole life. The ONE way out before the hub dies is a DETACHABLE
registration (`RegisterForDisposalDetachable`, or `SubscribeHeldUntilTerminal` built on it): its handle
removes the entry without disposing it, and it is to be used only once the registrant's disposal can
no longer do anything (see the table below). A PLAIN registrant whose own subject is SHORTER-lived than the hub is therefore a monotone
root, and it retains an object graph rather than a hub, which is why no `MessageHub` histogram can
see it.

`MessageHub.DisposalRegistrantCount` is the reading that can, and it is printed in both disposal
diagnostics as `Registrants=`. **A hub whose registrant count climbs with the traffic it has served
is retaining one object graph per unit of that traffic.**

Two classes, both measured in `MeshWeaver.Data.Test`:

| site | growth | status |
|---|---|---|
| `JsonSynchronizationStream.CreateExternalClient` registered the owner-protocol subscription on the SUBSCRIBING hub as well as on the stream | **+1 per remote stream ever opened**, holding the whole `SynchronizationStream` graph (measured: floor 4 → 6 over two streams, still 6 after both were disposed) | **Fixed.** The duplicate bought nothing, and by TWO routes rather than one: the stream's own composite rides its `sync/` sub-hub (a hosted hub of the subscribing hub, torn down in its `DisposeHostedHubs` phase), AND `Workspace.Dispose` disposes every cached remote stream — which its own comment says exists to release exactly this `SubscribeRequest` callback. A hub walks its OWN registrants only later, in `ShutDown`, so the duplicate was the third route and the last to fire. 🚨 The second route is a correction owed to running the negative control: with the sub-hub hook removed the coverage test still passes, so it asserts the OUTCOME and not a route. Pinned by `StreamRegistrantsLeaveTheSubscribingHubTest` |
| the per-request handlers in `DataExtensions` and `MeshDataSource` register one cleanup per request on the OWNING hub — `HandleGetDataRequest`, `HandleSubscribeRequest`, `HandleDataChangeRequest`, `ApplyJsonMergePatchAndUpdate`, `ApplyMeshNodePatchInTurn`, `RegisterOwnerDisposingNack`, `HandleSaveMeshNode`, the unified-reference handlers | **+1 or +2 per request served**, measured over ten answered requests each from a floor of 3: `DataChangeRequest` → 23, `PatchDataRequest` (generic path) → 23, one-shot `GetDataRequest` → 13, `UpdateUnifiedReferenceRequest` → 13 | **Fixed.** A registrant now leaves the hub at the moment its own disposal can no longer do anything, which changes no behaviour: a subscription at its TERMINAL (`hub.SubscribeHeldUntilTerminal(source, subscribe)`), a teardown NACK once its once-only answer gate is CLAIMED (`IMessageHub.RegisterForDisposalDetachable` — the handle removes the registrant WITHOUT disposing it, one shared flag deciding against a racing teardown). A request still in flight when the hub goes down is torn down and NACKed exactly as before. Pinned by `PerRequestRegistrantsLeaveTheOwnerHubTest` (red 4 of 4 on the unfixed build with the readings above; green on the fix) and `PatchAckTotalityTest`'s flush-leg assertion |

🚨 **Still held by design, and NOT a leak this fix touches:** a `GetDataRequest` over a LIVE workspace
reference keeps shipping every change to its requester, so its subscription — and its registrant —
live until the owner goes down. Whether anything should end such a read earlier (the requester's own
`Observe` completes on the first answer) is a separate question, not measured here. A read that ends
EMPTY on a healthy hub also stays registered on purpose: its caller is still owed the teardown NACK.

## 9. The 2026-10-11 census: every `sync/` hub is the fixed complement of a live owner

Three in-process, read-only censuses on images carrying every fix this page names (core
`e438ab89e7`, image `3.1.10517`). They walk the live hosted-hub tree by field reads and resolve
nothing from DI. This is the reading #3432 was closed on, and it is the issue's own third outcome
row: **the `sync/` population is per-hub cost, not retention of `sync/` hubs.** No `sync/` hub was
found outliving or lacking its owner. That moves the lifetime question to the owners and does not
answer it: whether the node hubs themselves retire once idle is NOT established here (end of this
section), so this reading does not say the owners are all needed.

| replica | uptime | hubs | `sync/` | node hubs | last-GC heap |
|---|---:|---:|---:|---:|---:|
| instance A, pod `…5c74fb9855-d9wfp` | 26.7 min | 276 | 228 | 48 | 974 MiB (`GC.GetTotalMemory`) |
| instance B, pod `…688f5555d6-pzvwj` | 30.9 min | 670 | 569 | 101 | 1 303 MiB |
| instance B, pod `…688f5555d6-8f2g5` (the FIRST replica of its generation to boot) | 32.9 min | 4 795 | 3 736 | 1 059 | 5 563 MiB, of which 1 779 MiB fragmented |

**Attribution, instance A** (the v7.2 census, identity exact — a stream counts only when its
`ClientId` equals the hub's `Address.Id`): `sync=228 attributed=228`, every other bucket zero. All
228 read `Started / <not started>` except one `Starting`. Each is one of the owner hub's own
data-source reduces (`MeshNodeReference`, `CollectionReference`, `CollectionsReference` on
`host=X, owner=ds/X`) or one mesh-node cache hydration (`host=cache/…`, 68 of them). The duplicate
discriminator reads `streams=228 distinctPairs=197 excess=31`, and **every** duplicate group reads
`refsEqual=YES hash=SAME`, the configured (deliberately uncached) branch. No group reads
`refsEqual=NO`: the reference that could not be a cache key (`ContentCollectionReference`, 24 of the
80 excess on 2026-09-16) is gone.

**Shape, instance B, the busy replica** — `sync/` hubs per parent:

| `sync/` children | parents | hubs |
|---:|---:|---:|
| 1 | 1 | 1 |
| 3 | 696 | 2 088 |
| 4 | 284 | 1 136 |
| 5–12 | 65 | 354 |
| 157 | 1 (`cache/…`, one per cached path) | 157 |

980 of 1 047 parents hold exactly three or four. A hub that accumulated streams per read, per write
or per subscriber would stand out of that histogram, and the only parent above twelve is the cache
hub, whose count is its entry count. **So the number of `sync/` hubs is bounded per live node hub —
three or four for 980 of the 1 046 non-cache parents, at most twelve for any — plus the cache
entries.** The 66 parents outside three-or-four (one with a single child, 65 with five to twelve,
354 hubs) were NOT attributed stream by stream on this replica; the per-stream attribution was run
on instance A, where the whole excess over the base set (31 of 228) was the configured, deliberately
uncached branch. That is the likely reading of the 65 here and it is an inference, not a
measurement.

🚨 **The working hypothesis is that the heap follows the number of live node hubs, and that on the
first replica of a generation the boot sets that number.** It is a correlation across two replicas,
not a root attribution. Of the 1 059 node hubs on `8f2g5` thirty minutes after it started, 930 fall
in buckets that are not request traffic: 403 are two-segment addresses (NodeType definitions, the
bake), 128 are partition roots, 115 are `…/_Policy`, 115 `…/_Entitlements`, 43 `…/_GitSync`, 82
`Admin/Build/…`, 44 `MeshWeaver/samples/…`. The other 129 were not classified. Its sibling, booted
ninety seconds later and serving the same instance, holds 101 node hubs. The two readings differ
by 958 node hubs and 4 260 MiB of last-GC heap, about 4.4 MiB per node hub (its own scope, type
registry, workspace and its three or four `sync/` hubs would be in that figure). That fan-out is the candidate for the multi-GiB
`[HEAPSTEP]` series every roll prints in its first minutes: the sampled allocation of those steps
is `System.String`, `System.Byte[]`, `Entry[System.String][]` and the resolve-pipeline
handlers and middleware declarations of the DI container then in use (Autofac, since removed in MeshWeaver#7145), which is what hub construction
allocates. `[HEAPSTEP]` names allocated types, not retained roots, and this section has neither a
quiet-process root attribution nor a before/after on one process, so the per-hub figure and the
link to the heap step are to be confirmed, not cited.

🚨 **NOT established:** whether those boot-activated hubs retire once idle. The replica was replaced
by the next roll 20 minutes after the reading (the instance rolled twice inside one hour), so no
second reading on the same process exists, and at 33 minutes an idle activation is only just past
the keep-alive window plus the collection age. The 2026-09-25 reading on a 30 h process (post-GC
floor level at about 3.3 GiB from hour 18) is the newest evidence that the population plateaus. A
replica that lives a day is the instrument; `HubCensusByOwner` (a `Code` node in the operator's own
partition, the script behind the tables above) is the reading to repeat on it.

### The standing census names the satellite shape (#6632)

`meshweaver.hubs.live` (`PlatformMetrics`) is tagged `kind` (the address type), `satellite` and
`runlevel`. `satellite` is the LAST address segment that starts with `_` — `_DocumentPart`,
`_Activity`, `_Thread` — or `none`; never an id. The 2026-10-04/05 OOM burst was ~5,000
`Admin/content/_Documents/…/_DocumentPart/{index}` hubs, which the `kind` tag alone folded into
`kind=Admin`; with the second tag the next burst names its address shape while it happens. The bound
is the meter's own, and it holds for the meter's LIFETIME: at most `MaxSatelliteValues` (32) satellite
values are ever named. A value is admitted the first time it is among the most populous of a scrape
while a slot is free and keeps its name afterwards; every value never admitted folds into `_other`.
A per-scrape top-N would bound one scrape only — values rotating through the top would each leave a
series behind in the metric store. Nothing enforces that a `_` segment is a declared satellite, so
cardinality is not left to the deployment
(`PlatformMetricsTest.SatelliteValues_StayBounded_AcrossScrapesThatRotateTheirValues`).

## 10. Which boot step builds each class of node hub (#6623)

The rule: **a boot step that only needs a node's CONTENT reads it without activating that node's
per-node hub.** `GetMeshNodeStream(path)` is the authoritative LIVE read, and it gets there by
subscribing at the node's own address, which builds the hub. For a one-shot read of many nodes the
store answers with the DURABLE snapshot: exactly what the next activation would load.
`StoredNodeReads.ReadStoredNode` / `ReadStoredNodes` (`MeshWeaver.Mesh.Contract`) is that read:
storage first, the served static node second. It is the same order `ReadNodeAuthoritative` has
always used for the partition bootstrap, and the access-rule gate's `ReadSubjectNode` now delegates
to it.

🚨 **The durable snapshot is not the live record.** Where an owner is live, the row trails it by
one 200 ms persistence-sampler window plus the write, and with no bound after a store write that
FAILED: `MeshDataSource.WriteSampledNode` logs a faulted sampled save and does not retry it, and
`PendingOwnSave` counts the accepted request as saved, so the owner stays ahead of its row until its
next change is written (and a recycle loses the acknowledged state — an owner-side durability
defect, separate from this read). So a caller may use this read only where its decision is safe on
a trailing row, and says why. The two GitSync sweeps are: `BundleKeyedHold.Decide` holds only where
it REPRODUCES the definition's fingerprint from the current Code nodes, so a trailing fingerprint
abstains, and a row trailing only in provenance either misses a hold (the documented `StaleAdopted`
direction) or holds a type's sources in place (nothing written or deleted) until the row
catches up or the shelf releases the hold; `SyncedPartitionDrift.Measure` either
misses drift (abstain) or reports drift that is gone, whose action re-imports at the commit the
source already claims and moves nothing backwards (`NodeTypeDefinitionReads` carries the full
argument).

The step → call → class mapping from reading the code. The census counts address shapes only, so
each attribution below is an inference from code, not a per-address measurement:

| class (census bucket) | boot step | the call that builds the hub | needs the hub? | status |
|---|---|---|---|---|
| two-segment `{Space}/{Type}` (403) | GitSync import of every synced Space: `BundleKeyedHoldReading.Judge`; the seal-arrival pass: `SealedPublicationSyncReconciler.LiveDefinitions` | `GetMeshNodeStream(typePath).Take(1)` for **every** NodeType the listing names | no, content only | **rerouted** to `NodeTypeDefinitionReads.ReadDefinitions` (one batched store read) |
| two-segment (part) | any live instance hub's enrichment: `NodeTypeEnrichmentHelpers` watches `GetMeshNodeStream(nodeType)` | a live subscription | yes, it watches for a new build (stale-build recycle) | left; bounded by the number of live instance hubs |
| two-segment (part) | the bake sweep `DynamicTypePreWarmer.WarmDynamicTypes` | none when every type is baked (`AlreadyBaked` is never activated; the enumeration is a query) | – | already non-activating |
| partition roots (128) | `PackageInstaller.WarmInstalledRoots` | `GetMeshNodeStream(root)`, deliberately | yes, the activation runs the gating pass that writes the cover grants | left |
| partition roots | `StaticRepoImporter.Run`: `EnsureRoot` / `ReadClaimedRoots` | `GetMeshNodeStream(partition)` | the same run then upserts the root, which activates it anyway | left (no gain) |
| `_Activity` (66) | `StaticRepoImporter`: lock / attempt / manifest writes; `ReadNodeManifest` / `ReadContentManifest` | `CreateOrUpdateNodeRequest`, `GetMeshNode` | the writes do; the manifest reads follow the previous import's own write and need the owner's unflushed state | left |
| `_GitSync` (43) | `GitHubSyncService` stamping `LastSync…` on the config | `GetMeshNodeStream(config).Update` | yes, it writes | left |
| `Admin/Build/…` (82) | `BuildProtocolDriver`: chunk claims, chunk `_Activity` create/finish | `UpdateBuildAsHolder`, `CreateNode`, `FinishActivity` | yes, they write | left |
| `_Policy` (115), `_Entitlements` (115) | not attributed in core: the installer's policy reads already go through `IStorageAdapter.Read`; `_Entitlements` is written by the Store plugin | – | – | **open**, to attribute in MeshWeaver.Plugins |

**Pinned by** `NodeTypeSweepActivatesNoHubTest` (MeshWeaver.Documentation.Test). It creates twelve
NodeTypes, runs the sweep's read and watches `HostedHubsCollection.HubAdded`: no hub is built.
The negative control runs the replaced `GetMeshNodeStream` read over the same types with the same
instrument and sees twelve, one per type.

**Not established at the time of the slice:** that the 403 two-segment hubs on `8f2g5` were built by
these two sweeps rather than by enrichment watches or by plugin-side code. The per-address census
below is the reading that was owed.

### 10.1 The per-address census after the slice (#6623)

**Instrument:** a read-only Code node that walks the hosted-hub tree by field reads and prints every
non-`sync` address grouped by shape, with examples (`rbuergi/Script/HubCensusByAddress-20261020`
and `…/HubCensusSatellites-20261020` on the public instance, the per-address successors of
`HubCensusByOwner-20261011`). It writes nothing and resolves nothing from DI. A script run lands on
whichever replica hosts the kernel for that script node, so one node reads one replica.

**Reading, 2026-10-20 ~17:32Z, public instance, one ReplicaSet generation (three replicas):**

| replica | up | hubs | `sync` | node hubs | largest classes |
|---|---|---|---|---|---|
| `wt7pc` (oldest of the generation) | 46.6 min | 1,772 | 1,424 | **348** (was 1,059 on `8f2g5`) | 224 `DoublePendulum/_Entitlements/{viewer}`, 43 `{space}/_Issue/1785`, 28 depth-2, 18 + 17 deeper, 4 partition roots, 4 `_Policy`, 3 `_GitSync` |
| `jrkxs` | 45.2 min | – | – | small | 43 `{space}/_Issue/3922`, 7 `_Policy`, 5 `_Entitlements`, 3 `_GitSync` |

What the reading settles:

- **The two-segment NodeType class is gone.** 28 depth-2 node hubs remain on the oldest replica, and
  they are ordinary live addresses (`Doc/Architecture`, `Edu/Page`, `portal/*`, `Hosting/*`), not a
  sweep over every NodeType.
- **The partition-root, `_Policy` and `_GitSync` standing populations are much smaller.** 4, 4–7 and
  3 are live 45 minutes in, against 128, 115 and 43 on `8f2g5`. That compares two DIFFERENT
  generations with no early reading from these replicas, so it does not establish that the idle path
  retired boot activations (`PackageInstaller.WarmInstalledRoots`, the Store's `PluginHubWarmer`,
  GitSync stamps) — they may never have been built on this generation. §9's lifetime question stays
  OPEN: answering it needs same-process evidence, the activation and the disposal of the same
  address on one replica.
- **The largest remaining class is the Store's gating pass, not a boot step.** The 224
  `DoublePendulum/_Entitlements/{viewer}` hubs were re-activated in one burst at 17:32:11Z, 45 minutes
  after boot: a governed `Logs` read (`Ops/Actions/census6623-doublependulum-gating-logs` on the
  control instance) shows another replica's stream cache (`sender=cache/…`) subscribing every viewer's
  marker in sequence. The reader is `PluginGate.SeedGating` in MeshWeaver.Plugins
  (`Store/Licensing/Source`): on a package whose plan shape is known, it queues a retraction check
  for **every** legacy viewer grant, and each check first reads that viewer's eternal entitlement
  marker through `MeshQueries.FindNode`, whose content leg is `GetMeshNodeStream(path).Take(1)` —
  one activation per purchased viewer, per pass, to learn that a backed grant stays. The fix belongs
  there, and is the `StandardPacks.PacksToVerify` rule: a marker the pass's own subtree listing
  already shows is POSITIVE evidence that the grant is backed, so that viewer needs no targeted read
  at all (a stale positive keeps a grant one pass longer; it can never retract one). Viewers whose
  marker the listing does not show keep every targeted read. That change is
  Systemorph/MeshWeaver.Plugins#4015.
- **`{space}/_Issue/{n}` is a write fan-out, not a read.** One GitHub issue event is upserted by
  `GitHubWebhookProcessor.UpsertFromWebhook` into **every** Space synced from that repository (43 on
  the public instance), and each upsert is a `CreateOrUpdateNodeRequest` the issue node's own hub
  owns, so every issue event builds 43 hubs. A write needs its owner, so no read conversion applies;
  whether an issue belongs in every Space that maps a folder of the repository is a design question,
  not a boot one.

**Still not established:** a census taken within the first ten minutes of a generation, which is when
the `[HEAPSTEP]` steps of #5555 print; this reading is from 45 minutes in, when the standing populations
were much smaller. It also does not separate "never built" from "built and retired" for the
classes that are gone.

### 10.2 Why a boot-built hub stayed, and what now ends it (#6623)

§9 left open whether boot-activated hubs retire once idle. Read from the code and pinned in a
cluster test, the answer is **yes, but only about 25 minutes after the pass**. Nothing pins them
for ever. They simply had no owner of their lifetime once their reader had gone:

| step | what holds the activation | how long |
|---|---|---|
| the pass reads `GetMeshNodeStream(path).Take(1)` as System | the reading process's mesh-node cache keeps a **mirror** subscribed to the owner, heart-beating it every 45 s | until the cache's idle sweep releases it: 10 subscriber-free minutes |
| the mirror is released | nothing at all: the owner's last server-side stream has ended | Orleans' idle collection, `CollectionAge` 15 minutes since the last grain call |

So every node a boot pass touched stayed resident for about 10 + 15 minutes, and on the first
replica of a generation, where the boot passes run, they were all resident at once.

**What ends it now.** A grain-hosted activation counts the server-side streams it serves. Each
stream holds one `GrainSubscriberLeases` lease from its registration until it is disposed, and every
route out of the client-subscription registry ends in that disposal. When the **last** lease is
released, `MessageHubGrain` deactivates the activation through Orleans (`DeactivateOnIdle`), provided:

- **no delivery to it ever carried a person's identity** (`AccessService.ReaderOf`). This flag is
  sticky for the activation's life. A reader who navigates away and back closes and reopens its
  streams, and retiring the hub between the two would rebuild it on every navigation. An
  activation a person has used keeps Orleans' idle collection, exactly as before;
- nothing holds it: not its build, and not a long-running operation (`HoldActivation`);
- it is not an instance singleton (`RelocateOnDrain`), which lives for its own work and not for
  subscribers;
- it is not already tearing down.

A last subscriber that leaves while a hold is up does not lose the decision: it is kept pending and
taken again when the last hold ends. Holds, leases and the decision share one short synchronous
critical section (`_lifetimeGate`, plain counters, nothing awaited inside). A hold or lease is
therefore counted either before the decision, which it blocks, or after it. "After" is the case
every Orleans idle collection already presents: a subscriber rides it out through its re-ask.
A person is recognised at three seams: the grain's `DeliverMessage`, the hub's own delivery
pipeline (a same-silo delivery can reach a hosted hub without passing the grain), and the
subscribe that takes a lease (a hosted child's stream belongs to the same activation). A person
reading through the shared mesh-node cache does NOT mark the owner, because the cache subscribes as
itself. That reuse is the cache's: its mirror holds the lease while the person reads, and for its
10-minute window after.

It runs on the release that brings a count to zero, so there is no timer and no sweep. The
Monolith hosts no grain, registers no lease callback, and is unchanged.

**What this does and does not shorten.** A platform-only activation now ends when its last
mirror goes. For a boot read that is the cache's idle release, 10 minutes after the pass, instead
of 25 minutes. It ends at once for a pass that releases its reads when it finishes
(`IMeshNodeStreamCache.ReleaseIfUnwatched`, the event `ActivityLogAppender` already fires for a
terminal activity). The cache's 10-minute window is unchanged on purpose: it is the reuse heuristic
for the reading process.

**Pinned by** `AnInfrastructureActivationEndsWithItsLastSubscriberTest`
(MeshWeaver.Hosting.Orleans.Test). Four System reads through the silo's cache activate four hubs,
the pass's mirrors are released, and each hub must reach `DisposalCompleted`. On the unfixed grain
none does within the 36 s convergence bound. A second fact covers the conservative half: a node
`TestUser` opened a view of from another process must keep its activation after that view and every
mirror of it have gone. The person is recognised on the view's own subscribe.

That fact first read the node through the client process's mesh-node cache, which by the rule above
never marks the owner. It passed only when the cache's later **teardown** message happened to be
stamped with the test host's standing identity (`SetHostIdentity`, a single-identity host) and reached
the grain before the owner's last lease dropped. A teardown stamped any other way retired the hub, and
main went red intermittently. Released under System, the same teardown retires it every time. A
person fact must put the person on the read itself, never on whatever identity a later message
inherits.

**Not established:** the before/after on a live replica. The reading to take is the per-address
census of §10.1 inside the first 30 minutes of a generation, compared with the same window on a
generation running this change.

## 11. A burst of one-shot reads is bounded in number, not only in time

§10.2 says how LONG an activation outlives a one-shot read: the cache's idle window, ten minutes. It
says nothing about how MANY there can be, and nothing limited that. A caller that reads many distinct
nodes once, such as an agent working through a partition or an MCP client, held a mirror and with it
the node's hubs for every one of them.

**Measured** in the Orleans rig, one silo, nodes of about 20,000 characters, read through
`MeshOperations.Get` under a user's identity:

- 200 reads take 3.5 s and hold 200 node hubs and 1,000 other hubs: about 0.7 MB for each node read.
- Nothing leaks. With the idle window shortened to 20 s, every one of those hubs was gone within 30 s
  and the heap was back where it started. The population is exactly the distinct nodes read inside the
  window.

**The bound.** The cache keeps the most recently used 256 UNWATCHED mirrors
(`MaxUnwatchedReadStreams`) and releases the others early, least recently used first. It checks every
five seconds (`ReadStreamTrimInterval`), because a burst opens thousands of mirrors between two idle
sweeps. A watched mirror is never released, nor is one whose path has an update queue, because an
in-flight write uses the mirror without subscribing to it. The idle window itself is unchanged.

| 1,000 distinct nodes read once | without the bound | with it |
|---|---|---|
| node hubs live 15 s after the last read | 1,001 | 257 |
| managed heap at that point (start: 75 MB) | 764 MB | 259 MB |
| reading one of the last 50 again | 0.1 ms, no store read | 0.1 ms, no store read |
| reading one of the first 50 again | 0.2 ms, no store read | 18 ms, one store point read |

**What it costs.** One activation, so one point read of the store, for a node that is read again after
256 other nodes were used. A process whose unwatched working set inside ten minutes is smaller than the
bound pays nothing. Shortening the window instead would have charged every process for the burst of one.

**What it does not bound.** An activation a PERSON reached directly (§10.2), for example through
`{node}/schema/` or `{node}/content/…`, which is a request to the owner and not a read through the
cache. It keeps Orleans' idle collection after its last stream has ended.

**Pinned by** `ABurstOfReadsHoldsABoundedNumberOfHubsTest` (MeshWeaver.Hosting.Orleans.Test), under the
production idle window: the burst's hubs fall to the bound, a watched node that was used before all of
them stays, the latest reads stay, and a released node is read again like any other.

**Not established:** how large the unwatched population is on a live replica. The `nodeHubs` field of
the `[LIVENESS]` line is the reading to take ([Which Kind of Silence](../WhichKindOfSilence)).

## Related

- [Stream Liveness and the Hub Reference](../StreamLivenessAndTheHubReference) — #3321 step 3, the
  parent-teardown hook that reclaimed the `Dead` half
- [MeshNode Stream Cache](../MeshNodeStreamCache) — the entry, the refcount and the idle sweep
- [Portal Heap Is Hubs](../PortalHeapIsHubs) — the five dumps, the measurement hazard, and the ClrMD
  recipe
- [The Evicted-Stream Retention](../EvictedStreamRetention) — the named retainer, the controlled
  experiment that established it, and the two-field-read measurement that closes #3432
