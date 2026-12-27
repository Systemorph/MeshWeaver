# The query fan-in's Initial gate is a bound, not a wait

`MeshQuery.MergeProviderObservables` is the one fan-in every mesh query goes through. It subscribes
every registered `IMeshQueryProvider` and emits ONE merged `Initial` frame — the union of their
slices — and it gates that frame on **every** provider having delivered one. It has to: a missing
slice and an empty slice are indistinguishable from the merge's side, so answering before every
provider has spoken would be answering with a result set nobody assembled.

That gate had three possible provider terminals and only two of them were represented.

| the provider… | what the merge does | how it is reported |
|---|---|---|
| emits an `Initial` | unions its slice | the merged frame |
| **completes** without one | counts it empty so the merge proceeds | `QueryResultChange.SilentProviders` names it on the frame (#4557), and `MeshNodeStreamCache` refuses to keep that frame as the cached answer |
| **neither emits, completes nor errors** | *used to wait for ever* | **now** `QueryProviderStalledException`, naming the providers that did not answer |

The third row is what this page is about. Policy
[`query-fanin-stall-terminal`](../PolicyNotProse).

## What the hang actually cost

A stalled provider produced a consumer that hung with **no error, no consumer-side log line and
nothing to grep**. The only trace was a warning from `MeshQuery`'s own `InitialStallProbe`, which
detected the condition at 20 s and deliberately only logged it. Measured on the control instance over the 400
minutes to 2026-09-21T04:12Z: **200+ of those warnings**, alongside 95 `No MeshNode emitted for`
faults (~14/hour) — and nothing acted on any of them, because a warning is not a terminal and the
consumers that could have acted were the ones parked.

Earlier instances of the same shape, from the code that documents them: CI 2026-07-21, where
`ExportImportAccessControlTest` was watchdog-killed at 60 s with a flat heap and not one log line;
and issue #1446, where a `CreateNodeRequest` sat `Executing` for 33 s until its *caller's*
`RequestTimeout` ended it — naming the caller's impatience rather than the read that starved.

## Why a warning could not simply become "count it empty"

The fan-in already has a permissive shape for an unanswered provider — count it empty and name it on
the frame — and reaching for that here would have been a hole rather than a diagnosis. The argument
is [Access Control](../AccessControl) → "The convergence contract": `ObserveScopePolicies`'
contribution is **subtractive** (`PermissionCap`, `BreaksInheritance`, and their *absence widens*),
so an empty policy snapshot handed to the permission fold is a verdict that ignores every runtime
cap. `ObserveEffectiveAssignments` and `ObserveAllMembershipNodes` are the same. There is **no
permissive seed that is not a hole and no conservative seed that is not a spurious denial**, so the
only sound terminal for a starving read is an **error**.

## Why the consumers needed no change

Because the seeding rule above had already forced them to classify a fault correctly. The terminal is
the input they were built for and never received:

- **`CheckPermissionOutcome`** → `PermissionCheckOutcome.Undetermined`, whose `IsGranted` is `false`,
  reported on the bus as `ErrorType.Unavailable` — retryable, and never "Access denied" (#974, #2742).
- **`RlsNodeValidator`** → `NodeRejectionReason.Unavailable`; the write does not proceed and the
  message says the check *could not be established*, not that access was refused (#1446).
- **`AnonymousGate`** → `Undetermined`, warned once naming the path; `AllowAnonymous` projects to
  `false`.
- **`MeshNodeStreamCache.EvictFaultedQuery`** → drops the `(id, query set)` chain, so a `Replay(1)`
  cannot replay one terminal to every later subscriber for the life of the process (#1316).
- **`PartitionOwningTypes`** → already `.Timeout(→ null).Catch(→ null)`, a tri-state every caller
  fails closed on. Its own 10 s bound fires *before* the fan-in's, so its behaviour is unchanged.

## The budget is rung 4, and deriving it was not optional

The probe's diagnostic delay was a hard-coded **20 s** — *exactly*
`MeshOperationOptions.PermissionEstablishmentBudget` at the production default. Promoting that
constant to a terminal as-is would have recreated issue #1198's defect precisely: equal is not an
ordering, the outer clock starts first, so the fan-in could never win and every stalled read would
still have been reported as "the check could not be established" with no provider named.

`MeshOperationOptions.QueryInitialBudget` is therefore `Nest(PermissionEstablishmentBudget)` — one
configured value, every rung derived, strictly contracting, the collision unrepresentable:

| rung | what it bounds | default |
|---|---|---|
| `Timeout` | the mesh operation, as its caller bounds it | 30 s |
| `NestedTimeout` | a handler running inside one of that operation's stages | 25 s |
| `PermissionEstablishmentBudget` | one authorization fold inside such a handler | 20 s |
| **`QueryInitialBudget`** | **one query fan-in's Initial, inside such a fold** | **15 s** |

15 s is roughly twice the observed healthy worst case for a cold provider under suite load
(single-digit seconds). A false positive is self-correcting and cheap — the answer is a retryable
availability failure and the cache re-probes on the next read; a false negative is the hang, and is
neither.

🚨 **The ladder reaches the unsecured surface only because it is passed explicitly.** The
`IMeshQueryCore` registration constructs `MeshQuery` with a **null hub**, so the fan-in's own lazy
`hub.ServiceProvider` lookup cannot run — and the security fold reads through exactly that
registration. `PersistenceExtensions` therefore hands it `sp.GetService<MeshOperationOptions>()`,
where `sp` is the MESH's provider.

**So the ladder is configured on the mesh, never on a hub:**

```csharp
builder.WithMeshOperationTimeout(TimeSpan.FromSeconds(10));
```

The older `ConfigureHub(c => c.WithMeshOperationTimeout(…))` registers the options in one hub's own
services. The mesh's provider cannot see them, so the operation used the configured bound while the
fan-in inside it kept the default 15 s — an inner bound longer than the outer one, the shape #1198
rules out (MeshWeaver#9201). That overload is `[Obsolete]`.

## The stall names the stage

Naming the provider says where the fan-in saw the stall, not what the provider was doing. The read
check of a row (`ValidateRead`) has a bound and a warning of its own, but that bound is
`PermissionEstablishmentBudget` (20 s) and the fan-in around it ends at `QueryInitialBudget` (15 s).
For a first answer the inner warning can therefore never appear, and a permission check that never
answered was reported as a slow store (Plugins#8335). No budget moves: the outer terminal reports the
inner state.

`StorageAdapterMeshQueryProvider` returns a query that can say how far it has got
(`IReportsInitialStage`). The fan-in asks only when the terminal runs. While the query runs it costs a
few field writes, plus one small object for each row checked, let go when the first answer is out.

| where | what it says |
|---|---|
| **the log line**, `Stage reached:` | opening the change feeds, reading rows, or checking access: how many checks have not answered, their node type and validator, and the KINDS of permission input without a first answer (access assignments, access policies, group memberships, account locks, …) |
| **the log line**, `asked by` | who asked: the constant name the caller put on its request with `MeshQueryRequest.AskedBy("…")`, or `an unnamed caller`. Several callers ask the same query text, and only this tells them apart |
| **the exception** (`QueryProviderStalledException.Stage`) | the stage only, and one sentence for "reading" and "checking" |

- 🚨 **The exception reaches the caller.** "Checking a row" would tell them that a row they may not read
  exists, so the detail is in the log alone.
- **The added detail names no path and no identity.** A NodeType can lie in a person's home, so only the
  last segment of its path is printed, and an input's partition never is.
- **"No permission input ... is waiting for its first answer"** covers the inputs shared by the whole mesh,
  those of the `Admin` partition and those of EVERY partition with an open check. They had all answered and
  the check still gave no verdict: look at the validator, or at the hand-over of its answer, not at the store.
- **"could not be looked up"** means this process has no stream cache to ask. It says nothing about the inputs.
- An input is reported when anybody in this process waits for its first answer, so it is a lead, not proof
  that this row's check waited for that one.
- A provider in another assembly reports its stage by implementing the public `IReportsInitialStage` on
  the very object its `Query` returns; an operator chained around that object hides the report. A provider
  that does not implement it reads `not reported by the provider`.

## The exception is deliberately not a `TimeoutException`

`QueryProviderStalledException` lives in `MeshWeaver.Data.Contract` — the same assembly, and for the
same reason, as `StorageFaults`: the layers that must recognise it sit on opposite sides of the
assembly graph (`MeshWeaver.Hosting` raises it, `MeshWeaver.Graph` names it, `MeshWeaver.Layout`
classifies it, and `MeshWeaver.Mesh.Contract` *references* `MeshWeaver.Layout`).

It does not derive from `TimeoutException`, and that is a decision rather than an omission. Several
catch arms in the tree match that type to mean "MY OWN bound elapsed" and then print their own budget
(`MeshOperations`, `MeshNodeCompilationService`, `BuildProtocolDriver`); inheriting it would hand them
a fault they would re-attribute to themselves — the exact misattribution
`StreamPostGuardTimeoutException` was minted to prevent, in reverse. It also keeps the stall out of
`TransientStorageFaults.RetryTransientConnect`'s class and out of
`AreaErrorClassifier.IsTransientHubFailure`'s bounded retry: **a stalled provider must be fixed, never
retried behind the caller's back.**

What *does* classify it is `AreaErrorClassifier.IsStorageUnavailable`, so a render that hits one shows
the host's **localized** "temporarily unavailable, worth re-opening" frame instead of a generic panel
carrying a framework sentence and provider class names at an end user.

## Where the terminal is armed, and what it holds

A terminal has to REACH the observer, so the timer's callback necessarily holds the merge's fault sink
— and transitively the observer chain and its hub — while it is armed. `InitialStallProbe.MarkSeen`
therefore disposes the arm the instant the last provider's `Initial` lands, so the rooting window is
exactly the window in which the query has no answer.

This makes the `TimerQueue` root shape that
[Debugging Disposal and Leaks](../DebuggingDisposalAndLeaks) hunts **shorter-lived than before**, not
newly introduced:

- a **healthy** query now roots nothing for the budget, where the old log-only probe stayed armed for
  its full delay;
- a **stalled** query's observer chain was already rooted *for ever* by the provider's own pending
  subscription, and firing releases both.

## Four consumers that needed work anyway

Making the stall terminal turned four latent defects from unreachable into routine. None is an open
door; each turned a hang into something worse, so each is fixed in the same change.

1. **`MeshDataSource.HandleRunTests`** had a one-arm `.Subscribe(onNext)` directly on the fan-in. Rx
   hands an unhandled `OnError` to its default handler, which **rethrows on the delivering pool
   thread** — an unhandled exception *and* a `RunTestsRequest` that never gets a response. It now
   answers the caller with the failure.
2. **`UserIdentityCache`** — the portal's user directory — opened its read once in the constructor over
   a `Publish()`. One terminal set its failure reason for the life of the **process**: every `Lookup`
   answered `Unavailable`, every `WhenDetermined` waited on a snapshot that could never arrive, and
   only a pod restart cleared it. This was the one latch on the fan-in with **no repair path at all**.
   The chain is now re-openable and `IndexChanged` is a stable façade over an instance `Subject`, so a
   terminal is not replayed to later waiters. Nothing re-subscribes on its own — no timer, no poller:
   the dead chain is dropped and the **next caller** re-opens it, which on a live portal is the next
   request or circuit start, and that chain's first snapshot un-parks whoever was already waiting.
   Same discipline as `EvictFaultedQuery`, one class over.

   🚨 **The re-open window has exactly two ways to lie, and both are about identity** (found by review
   on the change that introduced it). `Classify` answers `Found(hit)` *before* it consults either
   flag — a hit outranks both, by design — so keeping the dead chain's rows serves a user deleted or
   renamed since the terminal, and *retaining the unavailable state does not close that*: the hit wins
   over it too. And clearing the failure before lowering the hydrated flag lets a reader see "healthy
   and authoritative" over the dead index, so a MISS becomes a definitive **Unknown** — "no such
   user", which is the false actionable verdict #974/#637 exist to prevent and the exact input that
   drives onboarding. The cure is `Apply`'s own Initial/Reset order reused verbatim — **down first,
   clear, then un-fail** — under which the worst a concurrent reader observes is `Unavailable`, which
   `UntilDetermined` turns back into a pending question. Pinned by
   `UserIndexReopenDoesNotServeADeadSnapshotTest`, whose control is that the released replacement
   chain does fill the index again: a permanent blackout would be the opposite failure and must not
   pass.
3. **`EventSubscriptionRunner.WatchTriggerNodeType`** keyed its one-watch-per-node-type guard on a
   dictionary entry it never removed on a terminal, so a faulted watch was **dead for the life of the
   runner** — silently stranding the deferred invite/grant reconcile (a user onboards and gets no
   access). The entry is now dropped pair-exact, so the next emission that needs the watch rebuilds it.
4. **`MeshNodeBindingExtensions.Exists`** promised to "stay subscribed so a late answer still lands".
   Its `ReadBudget` (10 s) still degrades to `false` and draws the control empty *first*; past the
   fan-in's wider bound the read faults, and that fault is deliberately **not** caught — a
   `.Catch(→ false)` would turn "nobody can answer this" into the value a real absence produces. The
   doc comment now says so.

## The four fail-open consumers, and why the terminal does not reach them

Four consumers in `src/` answer a fault with a MORE permissive value than silence. All four already
reach that value through **their own bound, which is strictly shorter than rung 4**, so the terminal
changes nothing for them — but the relationship is worth stating, because it is what makes "no new
open door" a checkable claim rather than a hope.

| consumer | permissive answer | its own bound |
|---|---|---|
| `CreatableTypesCreationValidator` | `NodeValidationResult.Valid()` — the create proceeds (a **recorded** fail-open decision; `Permission.Create` is the real gate) | 10 s |
| `SpaceAdminInvariantValidator` | `Valid()` — last-admin removal not blocked | 10 s |
| `PluginSurfaceProbe.Exists` | `false` — "not here" | 800 ms |
| `NotificationService.HasRoutingRules` | `false` — send now rather than defer to triage | its `LookupTimeout` |

A deployment that configures `MeshOperationOptions.Timeout` low enough to drive rung 4 under 10 s puts
the first two back in the fan-in's reach — but a fault there is already their documented answer, so
the direction is unchanged.

## The dependent half (MeshWeaver.Plugins)

This is **break shape 7** — behaviour changing behind an unchanged signature — so no gate sees it, and
Plugins carries **no core pin any more**: every run resolves the newest *sealed* `main-cd` set, so this
reaches it on the next seal with nothing to co-ordinate. Swept read-only; what the sweep found, so the
next session does not have to re-derive it.

**Compatible already.** No custom `IPermissionEvaluator`, no `ObserveScopePolicies` call site, no
`RlsNodeValidator` override, no `NodeRejectionReason.Unavailable` use, and no `Subscribe(onNext)`
without an `onError` arm on a mesh-query chain. No Plugins test asserts that a query must hang — every
"hang" test asserts the opposite. `ContentGateUndeterminedTest` already requires a faulted *and* a
silent evaluator to yield **503, not 404**, and `PermissionSwallowRatchetGuard` fails the build on
`CheckPermission(...).Catch(→ verdict)`.

**What the Plugins half is:**

1. `Hosting.Monolith.Test/StarvedPermissionReadTest` is written *around* the old behaviour — its class
   doc states the leg "never errors … so it can only STALL" and contrasts it with a throwing provider
   that "fails fast today". Its assertions still hold (`UnestablishedCheck` produces "could not be
   established" on the fault arm too), but its prose is now wrong and its 20 s
   `MeshOperationOptions.Timeout` contracts to a 5 s rung, so its elapsed expectations want revisiting.
2. `CompileSourceSnapshotWedgeTest` becomes timing-sensitive: its `Release()` may land after the
   terminal has already ended the subscriptions it means to flush.
3. `Store/Core/Source/MeshQueries.cs` documents relying on the hang — *"waiting writes nothing,
   guessing rewrote everything"*. The invariant it protects **survives** (an error writes nothing
   either), but the paragraph describes a contract that no longer exists.
4. `Store/Catalog/Source/StoreCatalogLayoutAreas.cs`'s `.Catch(→ empty / ViewerFacts.Anonymous)` on the
   entitlement reads will render a *confident wrong* answer — "Get" for a plugin the viewer has bought
   — where a stall used to show a spinner. This is the one place the terminal makes a user-visible
   statement worse rather than better, and it is a Plugins-side decision.
5. `LogIncidentControlPlane`'s unbounded incident watch now retries once a minute against a
   permanently stalled provider and escalates at five — new, bounded, visible noise.

## The terminal reached a subscriber with no error arm — and killed the process (2026-09-23, #5650)

The "compatible already" sweep above said Plugins had **no `Subscribe(onNext)` without an `onError`
arm on a mesh-query chain**. That was wrong: it did not reach the `.razor` components. Two public-instance
replicas died of it — `…-wl8mv` at 17:57:09Z and `…-n7g6b` at 18:10:36Z — with `createdump` reporting
`Unwind: exception type MeshWeaver.Mesh.QueryProviderStalledException`. The runtime's stderr trace
(a `Logs` action filtered to `stream="stderr"`) is the same on both:

```
Unhandled exception. MeshWeaver.Mesh.QueryProviderStalledException: Query provider(s) [...] did not
  emit an Initial within the query fan-in's 15s bound for query
  'namespace:Admin/_Notification nodeType:Notification sort:CreatedAt-desc' (user '…')
   at System.Reactive.Stubs.<>c.<.cctor>b__2_1(Exception ex)          ← Rx's default onError: rethrow
   at System.Reactive.AnonymousSafeObserver`1.OnError(Exception error)
   at System.Reactive.Linq.ObservableImpl.Switch`1._.InnerObserver.OnError(...)
   at System.Reactive.Linq.ObservableImpl.CombineLatest`2._.SourceObserver.OnError(...)
   at MeshWeaver.Hosting.Persistence.Query.MeshQuery.<>c__DisplayClass26_4`1.<MergeProviderObservables>b__11(...)  MeshQuery.cs:886
   at MeshWeaver.Hosting.Persistence.Query.MeshQuery.InitialStallProbe...   ← the stall timer
   at System.Threading.TimerQueueTimer...
```

The query is the PLATFORM bell (`NotificationService.BellQuery(PlatformAddressee)`), and the chain is
`NotificationFeed.ForViewer` (MeshWeaver.Plugins, `MeshWeaver.Blazor.Portal`) —
`IsGlobalAdmin → Select(CombineLatest(one Query per bell leg)) → Switch` — subscribed by
`NotificationCenter.razor` and `NotificationCenterPanel.razor` with a single `onNext` argument. The
terminal did exactly what it is for: it faulted the one query that had no snapshot. Nothing owned the
fault, so Rx's default `onError` rethrew it on the stall timer's pool thread, where it was unhandled.

The terminal is correct and stays; the defect is the owner that was never wired. The bell is the
owner, so the bell takes the fault: it logs it and renders the bell as unavailable (a warning glyph
whose tooltip and accessible name are the localized `error.checkUnavailable`), and the panel says the
same. The fix is in MeshWeaver.Plugins, with a deterministic test that stalls a query provider and
asserts the bell's feed delivers the `QueryProviderStalledException` to its error arm.

**Why no guard saw it.** Core's `SubscribeErrorArmRatchetGuard` does select `.razor` files (its file
selection is `SourceScan`'s `.cs`/`.razor`/`.csx`, and its self-test now plants a bare subscription
in a `.razor` `@code` block and fails if the scan misses it) — but core holds no `.razor` files, and
it cannot see another repository. MeshWeaver.Plugins, which holds every Blazor component in the
fleet, had **no copy of the guard at all**. The follow-up sweep (MeshWeaver.Plugins, `Memex.Hosts.Test`
`SubscribeErrorArmRatchetGuard`) gives Plugins its own ratchet over `src/` and every module's in-mesh
`Source/`, `.razor` included, and converted the one-armed subscriptions it found; the platform
checkout that CI nests inside the Plugins workspace is deliberately outside its roots. Like the core
copy it counts only a visible lambda — a `Subscribe(MethodGroup)` is textually identical to
`Subscribe(observer)` and is not counted, so the sweep read those by hand.

### Production verification of the subscriber fix (2026-09-27)

The control instance's `Ops/Actions/verify-5650-memex-20260927-unwind` ran a real `Logs` action
at 10:54Z over the preceding 1,440 minutes in the control instance's namespace. Its query was
`Unwind: exception type|Stack overflow|Gathering state for process`. It finished `Done`, with
**0 lines read, 0 failed writes, and `truncated: false`**. This window starts after the
2026-09-26 04:06Z deployment of the subscriber fix, meeting #5650's required 24-hour window.

The positive control, `Ops/Actions/verify-5650-memex-20260927-startup`, read **126**
`[PlatformStartup]` lines over the same namespace and duration, without truncation. Its persisted
entries include the startup of ci.9445: `Ops/Logs/memex-1790493032329207595-fb8bbb-7vcp8`.
Thus the zero comes from a live log instrument, not an empty namespace or failed query.

The fleet sample at 10:52Z reported `notScraped: false`, one generation, and **3/3 ready replicas**
on ci.9445, core `db9f332bf3d9fa9935799ccbfda4ef0f7fed221e`. GitHub's commit comparison confirms
that this commit descends from the core guard fix (`8df1ddc4ee`). The ci.9445 publication's CD run
`36299288833` built the portal from Plugins `fec0e4d`, which descends from the bell fix
(`5617d2be4d9acd753912311bec3a9c258cf5a771`). The initial deployment provenance is recorded in
#5650's 2026-09-26 post-roll reading.

This verifies the process-death defect caused by the subscriber's missing error arm. It does not
establish why the underlying query providers stalled, which remains a separate investigation
(#5315). Nor does this quiet window exercise the large-export trigger required by #5649.

## What is pinned, and what is not

- **`QueryFanInStallIsTerminalTest`** (`test/MeshWeaver.Hosting.Test`) — a stalled provider faults and
  names itself; the **control** is the same merge with the same budget where both providers answer and
  nothing faults, held live *past* the budget so the arm-release is what is measured. Plus the
  single-provider branch both ways, the "completes without an Initial is named, not faulted"
  separation, and the ladder's strict contraction at three configured values.
- **`StalledPolicyReadFailsClosedTest`** (`test/MeshWeaver.Graph.Test`) — one user, one role, two
  partitions, and a provider that stalls one partition's `_Policy` read on a real monolith mesh: the
  control partition still **allows**, and the stalled one answers `Undetermined` with the provider
  named, for a caller who holds Admin there. Its negative control is that with the terminal disarmed
  the stalled assertion does not fail on a value — it never arrives at all.

- **`PluginBundleStalledReadTest`** (`test/Memex.Portal.Shared.Test`) — both plugin-bundle routes
  answer a stalled catalogue read with **503 + `Retry-After`**; its control is the same host with the
  provider answering, which serves 200.

**Not established.** Nothing here was exercised against PostgreSQL or a multi-silo Orleans mesh; both
tests run on an in-memory monolith, so what is measured is the fan-in, the fold and the classifiers,
not a real partitioned provider's timing. The 15 s default is calibrated against the healthy worst
case *recorded in the probe's own comment*, not against a fresh measurement of the deployed fleet.

## The first fleet readings (the public instance, 2026-09-22)

The terminal's first day on a PostgreSQL fleet filed four incidents: #5315, #5345, #5390 and #5393.
They read as "the Postgres provider stalls", and the question each one asks is whether to fix the
provider or the budget. Neither is the answer.

**Every occurrence falls inside a ThreadPool-starvation episode on the same pod**, logged by other
instruments:

| incident | pod · window | starvation on the same pod |
|---|---|---|
| #5315 (9 activations at filing, 13:41:30–13:43:23Z; a 10th at 13:46:48Z was folded in as a recurrence) | `7cc85f47c-nm2qp` · 13:41:30–13:46:48Z | routing legs waiting for pool threads 13:36:07–13:49:40Z (#5306, #5313, #5316, #5317); TLS handshake to Postgres timing out on a new connector 13:42–13:47Z (#5314) |
| #5345 (2 HTTP 500s) | `5c444645f8-8pdzb` · 14:43:42Z | 88 CompileWatcher stalls 14:43:02–14:43:35Z (#5344); routing starvation 14:41:08–19Z and 14:45:45–14:47:37Z (#5335, #5349) |
| #5390 (108 activations) | `857546649-2c25b` · 18:49:44–56Z | `.NET Thread Pool execution stalled for 24.7s` at 18:47:10Z (#5388); routing legs starved 18:47:40–18:49:57Z (#5389, #5391) |
| #5393 (4 activations) | `857546649-2c25b` · 18:53:19Z | the same episode as #5390, 3.5 minutes later |

The finding the four share is **starvation of the process**, not one query shape. The three grain
incidents (#5315, #5390, #5393) timed out on trivial single-schema reads: an `IN` list of ancestor
paths (`path:"A/B/C"|"A/B"|"A"`). #5345 timed out on a different query, the catalogue listing
`namespace:Plugins nodeType:Package`. In every case the provider did not starve. The **process**
starved, and the provider was where the fan-in saw it. All four occurred before
[NodeType compiles moved off the ThreadPool](../CompileOffTheThreadPool) (#5327, merged 20:27Z that
day), and the CompileWatcher burst next to #5345 is that defect's signature.

**The provider set in the message is set by the query shape, not by the fault.** #5315 names
`StorageAdapterMeshQueryProvider` *and* `PostgreSqlPartitionedMeshQuery`, while #5390/#5393 name only
the latter. `StorageAdapterMeshQueryProvider.DefersToNativeProvider` returns *false* for a path with a
`_`-prefixed segment (`_Access`, `_Entitlements`, `_Activity`, `_Install`: every #5315 path) and
*true* for a plain primary path (`Admin/Build/Radzen`, `Pricing/Guideline`). A deferring provider
answers with an empty Initial at once, so only the leg that really reads Postgres is left to be named.

**A faulted grain activation is the designed outcome.** The activation resolves its node by
longest-prefix match over the ancestor list. A partial answer would bind the hub to the wrong ancestor
or report a present node as absent. So the activation faults, `TryDeactivateOnIdle` discards it, and
the next access resolves again from scratch. Access consumers read the same fault as `Unavailable`,
fail-closed (see above).

**An HTTP route needs one more step: it must map the fault.** The plugin-bundle routes let it escape
as an unhandled exception, so ASP.NET answered a bare **500** and logged the stall as a defect of the
endpoint (#5345). The routes now answer **503 + `Retry-After`** through
`InstanceAuthResponses.UnavailableOnAStalledRead`. That is the instance-key 503 convention, and the
fault classifier is `AreaErrorClassifier.IsStorageUnavailable`, the same one the GUI uses. Any other
fault still escapes, so a real defect still surfaces.

**Not established from these readings.** No per-pod CPU, GC or Npgsql pool metrics for the windows
were read (the control instance's `Logs`/`Sample` were unavailable), so a GC pause and a
connection-pool wait cannot be excluded as contributors. The portal's Npgsql pool is `MaxPoolSize = 50`
while the query leaves run on the 256-slot `FileSystem` IoPool and bypass the per-adapter
`pg-read:` cap, so connection waits under a burst are *possible*; nothing here shows they happened.
Whether #5327 alone ends the starvation episodes is the post-roll question: read
`MeshWeaver.Hosting.Orleans.MessageHubGrain` `QueryProviderStalledException` lines on the public instance
over a window that includes a roll of an image carrying #5327.

## What the Initial queues behind: one full re-read per change (2026-09-23)

The terminal fired again on 2026-09-23, on images that carry #5327. Two issues recorded it:

- #5315: 12 `[ACTIVATE]` faults, the latest at 13:26:31Z on `5f95fb94dc-t9222`.
- #5344: 2,109 CompileWatcher faults, including 13:26–13:34Z on the `5f95fb94dc` pods and 14:45Z on
  `777677694-hjkc8`.

So moving compiles off the shared ThreadPool (#5327) did not remove the stall. What is left is where
the Initial's 15 s goes. The clock starts at Subscribe (see *Where the terminal is armed*), so the
budget covers the SQL and also every queue the read waits in before it runs.

**Where a Postgres read actually waits.** An anchored query is served by the per-schema
`PostgreSqlMeshQuery`. Its leaf runs on the `FileSystem` pool (256 slots). Inside that slot it calls
`PostgreSqlStorageAdapter.QueryNodesAsync`, which takes a slot on `pg-read:Postgres` through
`ReadPooled`. That pool is **one per process**, with a cap of 16, shared by every per-schema adapter.

This corrects the sentence above that said the leaves "bypass the per-adapter `pg-read:` cap". They do
not bypass it. They hold a `FileSystem` slot while they wait for a `pg-read` slot. The one reading of
that pool's queue ([Controlled IO Pooling](../ControlledIoPooling), the control instance, 828 minutes):

- 31.9 M admissions, about 640 per second;
- mean wait **342 ms**;
- 48,122 waits over a second.

In steady state the gate every Initial must pass is already saturated.

**What fills it: the live pipelines queued one full read PER change notification.** Both per-schema
providers re-ran a live query with `changeBuffer.Select(_ => RunQuery()).Concat()`:

- `StorageAdapterMeshQueryProvider` (core). On partitioned Postgres it serves every path with a `_`
  segment: `_Access`, `_Activity`, `_Install`, and so on.
- `PostgreSqlMeshQuery` (Plugins). It serves every anchored query.

So a burst of N writes under one live query's scope cost N back-to-back full reads. The queue had no
bound, and it grows fastest exactly when the pool is contended. Under contention each read waits
longer, more notifications pile up behind it, and every one of them is another full read.

A pod start is the extreme case. Hundreds of Initials are issued together (grain activations, one
sources watcher per NodeType space), each fault re-establishes a second later, and writes from every
replica keep arriving through the merged change feed. Plugins#2328 measured the same shape on the
fan-out provider: one home load ran the same union about 35 times in 11 s.

**The fix removes the queue, not the bound.** Both providers now use
`CoalesceWhileRunning` (`MeshWeaver.Reactive.CoalesceWhileRunningExtensions`; the Plugins fan-out
provider has used an identical internal copy since #2328):

- only one re-query runs at a time;
- any number of triggers that arrive while it runs fold into **one** follow-up;
- the follow-up starts after the last of them arrived, so it reads every write they announced.

This is not a debounce. There is no timer, and an idle query re-runs at once, so the race behind the
old 100 ms `Buffer` does not come back. The answer is the queue's last answer, without the reads in
between.

Both halves are pinned by a test that holds a re-query in flight, delivers a burst of 12, and counts
the reads:

| test | with the fix | per-change `Concat` (negative control) |
|---|---|---|
| `LiveRequeryCoalescingTest` (core, in-memory store) | 2 walks | 12 walks |
| `LiveRequeryCoalescingPgTests` (Plugins, real Postgres) | 2 re-queries | more than 2 within 3 s |

The 15 s budget is unchanged (policy `query-fanin-stall-terminal`).

**Not established.**

- The share of the ~640 reads per second that per-change re-queries account for. No per-query read
  census exists, and the control instance's `Logs`/`Sample` were unavailable.
- Whether coalescing alone keeps a pod start inside 15 s. The boot wave of Initials, and the watcher
  re-establish storm, are other contributors this change does not touch.
- The post-roll reading that decides both: on a roll of an image carrying both halves, count
  `QueryProviderStalledException` lines within 15 minutes of pod start, at `[ACTIVATE]` and at
  `Sources watcher faulted`, against the 2026-09-23 counts above.

## One request of many exact paths: one read, not one per query (2026-09-25)

The coalescing above was live on the public instance (image `3.0.0-ci.9291`, core #5615 + Plugins#2337) and
the terminal fired again: 12 lines on pod `589ff8f895-ghgjt`, 2026-09-24 14:17:44Z–14:30:51Z, in
four bursts of three, each naming only `StorageAdapterMeshQueryProvider` and a query of the shape
`path:AppleMaps/_Entitlements/{user} select:path` for a different user (`iser.steinmetz`,
`kalpesh.patel`, `beat`, `rbuergi`, `goedel`, …), run as `system-security`.

**Who issues it.** The bursts of three are `StandardPacks.MaxUserConcurrency` (3): the Store's
all-users standard-pack sweep (`StandardPacks.EnsureForAllUsers`, MeshWeaver.Plugins). Its per-user
`Prefetch` asks ONE `MeshQueryRequest` for the viewer's entitlement records over every free pack —
`Entitlements.BatchQueries`, two exact `path:` queries per pack (the `_Entitlements` marker and the
`_Access` grant). With about fifteen free packs that is about thirty queries in one request. The
fan-in's message names only `request.Query`, the FIRST of them, and `AppleMaps` sorts first.

**Why it misses 15 s.** `StorageAdapterMeshQueryProvider.CollectMatched` ran the request's queries
one after the other (`Concat`), and each exact query issued its OWN `ReadMany`. So one request of
thirty exact paths was thirty SEQUENTIAL storage round-trips. On partitioned Postgres each one first
waits for a slot on the process-wide `pg-read:Postgres` pool (cap 16; mean queue wait 342 ms in the
one reading of it, see *What the Initial queues behind*). Thirty waits in series is the 15 s budget,
with nothing stuck. The same pod logged the load around it: routing back-pressure at 14:44:12Z with
63 legs waiting for a pool slot, the latest dispatch targets `{plugin}/_Entitlements/{user}` and
`{user}/_Install/{pack}` — the per-pack owner reads the sweep falls back to when its prefetch fails.
A failed prefetch therefore made the sweep MORE expensive, which is the wrong direction for a fault
caused by load.

**A second defect in the same read.** The provider applied its result exclusions
(`IsExcludedFromResults`: satellite rows, partition roots) once, over the union, judged against the
FIRST query's parse. The first query targets `_Entitlements`, which is not a configured satellite
segment, so every `_Access` row the second half of the request asked for was excluded as if nobody
had asked. The prefetch read every viewer's grants as absent, so a pack entitled by grant alone was
never settled from the listing and always took the per-pack owner reads.

**The fix (core, `StorageAdapterMeshQueryProvider`).**

- `CollectMatched` collects the exact-path probes of EVERY query in the request and reads their
  union with ONE `ReadMany` (`ReadProbes`). Each query then picks the paths it asked for out of that
  one read and applies its own filter. Walk scopes are unchanged.
- The exclusions run per query, against the query that found the node.
- A fault keeps its isolation. One batched read has one terminal, so a fault on one path would end
  the whole batch and empty every query's answer. When the batch faults, its paths are read again
  one at a time, each with its own catch. Paths that read cleanly keep their rows. Only a path whose
  own read faults is dropped, and that sets `SnapshotIncomplete`. The per-path cost is paid only
  when a fault happens.

`ExactProbeBatchingTest` (`test/MeshWeaver.Hosting.Test`) pins both. Thirty exact queries reach the
store as one `ReadMany` carrying all thirty paths, and the Initial holds every record that exists,
grants included. Negative control, run against the unfixed provider: the Initial lacks all three
grants, and a two-query request makes 2 `ReadMany` calls where the fix makes 1. A second case pins
per-query attribution: a node probed by a query whose `nodeType:` does not match stays out. A third case pins
the fault isolation: with one query's path poisoned, the other two queries keep their rows and the
frame is marked incomplete. Its negative control is the batch without the per-path re-read, which
answers with an empty Initial.

The 15 s budget is unchanged (policy `query-fanin-stall-terminal`).

**Not established.**

- The count of free packs on the public instance, and so the exact query count per prefetch, is inferred
  from the `…/_Entitlements/morenocaro` writes one onboarding logged, not read from the catalogue.
- On Postgres the one `ReadMany` still becomes one pooled point read per path, in parallel:
  `PostgreSqlPathRoutingAdapter` (MeshWeaver.Plugins) has no `ReadMany` override, so the interface
  default fans out to `Read`. The per-schema adapter's batched `ReadMany` (one statement per table)
  is not reached. The core change turns thirty serial round-trips into thirty parallel ones; a
  routing override would make them one per schema and table.
- Whether this ends the terminal on the public instance. A `Logs` reading over every pod
  (`|~ "did not emit an Initial"`, 885 minutes to 05:05Z on 2026-09-25,
  `Ops/logs-memexcloud-20260925-entstall-f-allstall`) read 18 lines, none after 14:30:51Z on
  2026-09-24. The sweep that stalls runs rarely, so a quiet window says little; the next reading has
  to cover a sweep on an image carrying this change.

## Head-of-line starvation of pg-read by the pedestrian satellite walk (2026-10-04)

The terminal kept firing on the control instance: 200 `QueryProviderStalledException` lines between
2026-09-27 and 2026-10-04, 167 of them on one pod. Two shapes recur. Both name a provider that missed
the 15 s Initial bound:

- `PostgreSqlPartitionedMeshQuery` on `path:Hosting/PlatformBuilds`, a one-row exact probe.
- `StorageAdapterMeshQueryProvider` on `namespace:Admin scope:descendants nodeType:Thread
  sort:LastModified-desc limit:500 select:…`.

Routing (`PathResolutionService`) waits for every provider that may hold a deeper node than the ones
already found, so a stall here can also be a routing stall
([Partition Storage Routing](/Doc/Architecture/PartitionStorageRouting) says which providers that is).

The second query is the thread supervisor's sweep (MeshWeaver.Plugins `ThreadSupervisor.Scan`): it
reads the newest threads mesh-wide with `partitions:all`, and separately under `Admin`, which
`partitions:all` leaves out.

**The read that floods the pool.** `StorageAdapterMeshQueryProvider.DefersToNativeProvider` deferred
unscoped and scoped-primary queries to the native partitioned provider, but kept every scoped
SATELLITE read local (a `_` segment, a satellite nodeType such as `Thread`, or
`source:activity`/`accessed`). The reason given in the code was that the native delegate's satellite
Initial under-returned pre-existing rows. Plugins `SatelliteSyncedInitialTests` has since shown that
claim was the access filter correctly dropping rows for an `Anonymous` caller, and both native
providers (`PostgreSqlPartitionedMeshQuery`, `SnowflakePartitionedMeshQuery`) route scoped satellite
reads to their per-schema delegate.

The pedestrian's own shortcut for scoped adapters (`persistence is IScopedQueryStorageAdapter`)
never fires on the partitioned backends: its persistence there is the path-routing adapter, which is
only an `IStorageAdapter`. So the Admin/Thread query ran the full pedestrian walk: a
`ListChildPaths` per node and a `Read` per path, about 2×N `pg-read:Postgres` admissions for a
partition of N nodes. The walk expanded with unbounded `SelectMany`s, so every listing of a level
and every read was subscribed at once and queued at once on the ONE process-wide FIFO pool (cap 16).
Every read issued after it, including the one-row `path:Hosting/PlatformBuilds` probe, waited behind
the walk's whole remainder.

And the walk could not find a single thread. Threads live in the `threads` satellite table under
node-less `_Thread` segments. A `mesh_nodes` child listing never returns those segments, so the walk
never reaches them.

**The fix (core, `StorageAdapterMeshQueryProvider`), two parts.**

1. **Defer scoped satellite reads.** With `DeferToNativeProvider` set, the pedestrian now defers
   every scoped read except `source:activity` / `source:accessed`. Those two the native provider
   answers from its cross-schema fan-out, which is one-shot on Snowflake, so the pedestrian keeps
   them rather than risk a live query losing its re-query trigger. Backends without a native
   provider (in-memory, file system, single schema) are unchanged.
2. **Bound the walk.** One query's walk now keeps at most `WalkConcurrency` (4) `ListChildPaths`
   calls and at most 4 `Read` calls outstanding. The walk is breadth-first, one level at a time.
   Leaves run in chunks joined by an enumerable `Concat`. This is deliberately not
   `Merge(maxConcurrent)`: Rx's bounded `Merge` subscribes the next queued inner from inside the
   previous inner's `OnCompleted`, so a run of synchronously completing leaves recurses once per
   leaf. Measured on Rx 7, 4 delayed and 200,000 synchronous inners overflow the stack. The total
   work is unchanged. This is fairness, not headroom: no pool cap and no timeout moved.

`PedestrianWalkHeadOfLineTest` (`test/MeshWeaver.Hosting.Test`) pins both parts. The rig is a store
that is NOT an `IScopedQueryStorageAdapter`, whose `ListChildPaths` and `Read` run through one
`IoPool` of cap 2 with 20 ms latency, seeded with 1,020 nodes under `Admin`:

| case | with the fix | unfixed provider (negative control) |
|---|---|---|
| Admin/Thread, `DeferToNativeProvider` on: storage requests | 0 | the full walk; no Initial within 5 s |
| Admin/Thread, defer off: peak outstanding on the pool | ≤ 8 | 2,001 (about 2×N) |
| walk requests granted ahead of any one request of a second scoped query, counted at the pool's gate | 2 (bound: 8) | 958 (14.4 s) |

The 15 s budget is unchanged (policy `query-fanin-stall-terminal`).

**The third row is a queue position read at the gate, not a stopwatch.** It used to read "the
second query's Initial arrives in under 2 s", and that measured the runner rather than the walk: every
leaf of the rig is a 20 ms timer plus thread-pool hops, so on a loaded CI host the same fair walk read
5.1 s and failed (core `main`, run 39147246595, shard 2, 2026-10-18). Stretching each leaf to 400 ms
reads 2.4 s on the clock for an unchanged walk. The test now stamps each of the second query's
requests when it ARRIVES at the pool's gate (the pool's prologue hook, on the request's own flow) and
counts the walk requests granted before it is granted. No hop before the gate, between the second
query's stages or after its Initial falls inside that window, so the reading does not move with the
host's load. With a FIFO gate and a walk of at most 8 outstanding, it cannot exceed 8.

**Not established.**

- No production timing data. The control instance gave no per-query census of pool admissions, so
  the share of the stalls this walk caused is inferred from the mechanism, not measured.
- How often the Admin/Thread query ran on the stalled pod. Its issuer is the thread supervisor's
  sweep (MeshWeaver.Plugins `ThreadSupervisor.Scan`, the `newest/Admin` query, run as the system
  identity, `LookbackLimit` 500). The sweep was documented as running every 60 s when it shipped,
  which would repeat the whole walk every minute. The interval in force on the control instance
  was not read.
- Whether the event log or the instance store share the 50-connection data source with
  `pg-read:Postgres`. If they do, they compete for the same connections, which this change does not
  touch.
- The pedestrian's `source:activity` walk on the partitioned backends is now bounded but still
  runs, and it cannot see satellite rows either. Retiring it needs a live native answer on Snowflake
  first.

## A delta that arrives before the merged Initial belongs to it (2026-10-18)

The gate waits for EVERY provider's Initial, so one provider can answer early, see a write land and
emit its live delta while another provider has not answered yet. The merge ran that delta through
the LIVE dedup, whose set of live paths is filled only when the merged Initial is emitted:

- a `Removed` found its path "never live" and was dropped. The merged Initial then carried the row
  out of the early provider's held hits, so the result set kept a node that no longer existed. No
  later write to that path ever comes for a deleted node, so it stayed for the life of the query;
- an `Added` or `Updated` was forwarded AHEAD of the Initial. Every consumer folds the Initial as a
  reset, so that delta was erased.

Measured as a webhook inbox listing that kept reporting a delivery its drain had already deleted:
`RegistryUpdateReconcilerTest.ABroadcastFromAnUnknownRegistry_IsDroppedWithoutARequest`, red for
108 s on run 39153661189. The unknown-registry drain deletes its delivery at once, while the test's own
listing was still being opened. The monolith fans that listing out to three providers
(`StorageAdapterMeshQueryProvider`, `StaticNodeQueryProvider`, `AppDirectoryQueryProvider`).

The fix: before the merged Initial is out, `MeshQuery.FoldIntoPendingInitial` applies the delta to
the hits the Initial will carry, with the live path's semantics:

- an `Added` or `Updated` replaces whichever provider's copy of the path is held, so the newest
  announcement wins;
- a `Removed` takes the path out, whichever provider held it.

Two refinements came out of review:

- A removed path stays MARKED until the Initial is out. A provider whose Initial arrives later may
  have read before the removal, and its copy must not resurrect the row. An `Added` or `Updated`
  clears the mark, so a re-created row is kept.
- A delta without `Scores` keeps the rank of the copy it replaces. The storage provider's live
  frames carry none, and a re-read row must not drop below a weaker match under `Limit`.

After the Initial, nothing changes. `PreInitialLiveDeltaFoldTest` (`test/MeshWeaver.Hosting.Test`)
pins all three delta kinds, both refinements and the post-Initial control. Its providers are `ReplaySubject`s, so the
merge replays the early provider's Initial and delta before the late provider's Initial: exactly the
race's ordering, with no clock in it. Without the fold, the three delta-kind tests and the overlapping-Initial test are red. Against the fold without the two refinements, the overlapping-Initial test and the rank test are red.

**Not established.** The CI run left no trace of which provider answered first. The 108 s failure is
attributed to this window from the mechanism and the test's shape (an immediate delete, racing the
open of a fresh listing), not from a recorded interleaving.

## The merge never calls its consumer under its gate (2026-10-25)

The merge mutates its state under one gate: provider hits, the live set, the terminal flag. It used
to call `observer.OnNext` / `OnError` / `OnCompleted` inside that gate as well. That is half of a
lock-order deadlock, because the consumer is not inert. It can run on synchronously into work that
needs another lock.

Measured on CI as `CaseOnlyRenameKeepsATargetEditedBeforeItsCleanupTest` (main run 40129840536,
#7117's run 40136105238). Leg 1 of a case-only rename issued its two staging creates, and both
stalled at stage `write` and never answered. Reproduced locally, the two thread stacks were:

- **Thread B** delivered a provider's Initial into the merge and held the merge's gate. Under it, the
  merged Initial reached a create's `CreatableTypesCreationValidator`. The create then ran on
  synchronously into its storage write. The write's change notification needs the storage feed's own
  serializing `Observable.Merge` gate, and B blocked on it.
- **Thread A** held that feed gate, delivering an earlier write's change into a live query over the
  same store (`StorageAdapterMeshQueryProvider` → the merge), and blocked on the merge's gate.

The feed gate is Rx's: `Observable.Merge` serializes its sources with a lock held while it delivers
downstream. In production that is `PersistenceService.Changes`, the merge of every partition
provider's feed. In the fault-injection rig it is `FaultInjectingStorageAdapter.Changes`. Either way
it is library behaviour, so the half we own is the merge's.

The fix is `GateFreeEmitter` (`src/MeshWeaver.Hosting/Persistence/Query`). Under the gate the merge
only ENQUEUES its frames. After it leaves the gate, it drains them. One thread drains at a time. A
thread that finds a drain already running leaves its frames to that drain and returns at once, so it
is never blocked by a busy consumer. Order is still the gate's order, because every enqueue happens
under it. A frame the consumer produces re-entrantly is delivered after the frame it is handling,
never nested inside it. All three emitting sites use it: the multi-provider merge, the
single-provider path and the snapshot fan-out (`CombineAnswers`).

`AQueryMergeNeverHoldsItsGateWhileItsConsumerRunsTest` (`test/MeshWeaver.Hosting.Test`) pins it with
no storage and no clock. While the consumer handles the merged Initial, a second provider delivers a
live delta from another thread. That delivery must return while the consumer is still busy, and the
delta must arrive after the Initial, exactly once. Without the emitter the delivery stays blocked for
the whole 5 s bound and the test is red.

Releasing the merge's own gate is not enough when an Rx operator between the providers and the
consumer holds a lock of its own. The snapshot fan-out combined its providers with `CombineLatest`,
which calls its subscriber under its own serializing lock. So the consumer still ran under a lock a
second provider's delivery needed, and the same cycle stayed open on the snapshot `Query` and on
`Autocomplete`. The fan-out now keeps each provider's latest answer itself, under its gate, and
emits through the same emitter. `ASnapshotFanOutNeverHoldsALockWhileItsConsumerRunsTest` pins both
surfaces the same way. With `CombineLatest` the delivery stays blocked for the whole bound.

**Not established.** This rig pins the merge's half only. Two things were not measured: that no other
lock held across a callback closes a similar cycle somewhere else on the write path, and how often
the production `PersistenceService` feed actually meets this interleaving. The CI failures were the
first test of a fresh process each time. A cold process widens the window, but that is an inference
from where they ran, not a measurement.

### A drain delivers only what was queued when it began (#7277)

The first version of the emitter made the drain a thread HIJACK. Whichever thread took the drain went
on delivering every frame other threads queued while it was busy, for as long as they kept arriving.
The thread that most often takes the first drain is the Query pool's setup leaf
(`IoPool.SubscribeThroughPool`). When a provider answers its Initial synchronously, the merged Initial
is completed inside `source.Subscribe`, so the setup leaf delivers it. That part is by design. Under
the old rule the setup leaf then went on delivering the live change feed. It was still counted as an
in-flight leaf and still held a Query-pool permit. A consumer that writes in response to a frame feeds
its own change straight back into the queue, so the leaf could stay in flight indefinitely. A silo
stop's 30 s join then expired over it:
`Did NOT report: Query=1`, naming an `Observable.Using` over `MeshQuery+QueryMembers`. The emitter landed the day before the
first occurrence.

Now a drain delivers at most the frames that were queued when it took the drain, its own frame
included. Anything queued after that goes to ONE leaf on the mesh's Query pool, a tracked blocking leaf
(`IIoPool.InvokeBlocking`) that owns the drain until the queue is empty. The draining flag stays taken
across the hand-off, so order is unchanged and no producer can overtake. No producer's thread outlives
its own frame.

The leaf is never a bare scheduler hop. It runs the consumer, and the consumer may use the service
scope, so the pool's teardown has to wait for it, and its residual names it if it outlives the join.
It checks the pool's token between frames, so a drain stops it at the next frame boundary. Only one
leaf exists at a time. Its subscription goes into a slot that is published before it subscribes, so a
late assignment from a leaf that already finished cannot dispose the next one.

A hand-off the pool cancels terminates the consumer with that cancellation and releases the queue.
Not every owner sits under a pooled subscription that would terminate it on teardown; autocomplete does
not. A hand-off ended by the subscription itself owes the consumer silence. If the consumer throws
inside the leaf, there is no caller to fault, so `MeshQuery` logs the exception at Error.

`QuerySetupLeafDrainTest` (`test/MeshWeaver.Hosting.Test`) pins it with a real `IoPool`. The consumer
answers the synchronous Initial by queueing a live frame, then parks inside that live frame. The
only leaf left in flight while the consumer is parked must be the handed-off batch. Without the
hand-off, the setup leaf is the parked thread. A second test parks a handed-off batch and disposes the
pool: `IoPool.Disposed` must not fire until the batch finishes. With an untracked hand-off it fires at
once. Two more tests pin the slot and the cancellation. One holds back a finished leaf's assignment
until the next leaf is running; the next leaf must still deliver. The other cancels a running leaf
through the pool; the consumer must receive the cancellation, and the frame behind it must not be
delivered. Each test fails with its half of the fix reverted.

**Not established.** This is the only mechanism found by which the named leaf stays in flight without
anything blocking. Nobody has read a stack of the production leaf. A consumer that blocks inside its
handling of the Initial itself still runs on the setup leaf. That is by design, and the per-leaf stack
capture in [Controlled IO Pooling](../ControlledIoPooling) names such a consumer if it happens.

## A stall on a backlogged replica (2026-11-11, #8097, #8100, #8101, #8102)

Four standing queries filed four tickets within ten minutes, all on one replica of the company
instance: `InstanceSecretCatalog`, `InstanceGitHubAppCatalog`, `InstancePackageSourceCatalog` and
the triage assignment pass. Each one read like a defect in its own provider, and none of them was.

**What the queries were.** Each was a plain structured listing such as
`namespace:Admin nodeType:InstanceSecret`, run as system, with no free text. So the embedding path
(MeshWeaver.Plugins#5383) does not apply to them.

**What the replica was doing.** Its `[LIVENESS]` heartbeat stayed on time, at about 10.2 s per
10 s tick. Its ThreadPool queue did not:

| time (UTC) | queued work items | threads | GC share of the tick | heap |
|---|---|---|---|---|
| 14:28:03 | 3,991 | 39 | ~12 % | 3.8 GiB |
| 14:40:23 | 48,807 | 42 | ~30 % | 6.2 GiB |
| 14:40:57 (`[POOLSTALL]`) | 69,012 | 42 | — | — |
| 14:47:59 | 31,173 | 42 | ~34 % | 4.6 GiB |

Its three sibling replicas, on the same image and in the same minutes, read 0 to 377 queued items
and 0.3–17 % GC. On the same replica, store writes failed with Npgsql timing out while it **opened**
a connector, and the token-validation canary's store read timed out (#8098). Those are the same
backlog. A connect continuation waits in the same queue, so a backlogged process cannot open a
connection in time even when the database is healthy. The siblings wrote to the same database
without error.

**What was busy.** The queue-delay probe from #8071 captured its first production stall at
14:40:57Z: 44 workers in 21 shapes. The largest shape, 20 of the 44 workers, was a hub's message
drain (`MessageService.DrainLoop`) subscribing into a chain about ten levels deep of
`SelectMany`/`Return`, with the innermost frame growing a `CompositeDisposable`'s list. The erased
generics do not name the handler. Finding which producer floods the pool is the open question of
#5388.

**What changed.** The fault now carries the reading. `QueryProviderStalledException` records
`ThreadPoolPending` and `ThreadPoolThreads` when the stall terminal runs. The two travel as a pair:
the constructor refuses one without the other. At `BackloggedPendingThreshold` (1,000 queued items)
or more, the message says the replica was backlogged and sends the reader to that replica's
`[LIVENESS]` and `[POOLSTALL]` lines first. Below it, the message still says to fix the provider. The
warning log line states the same threshold.

The reading is not exact at the bound. The terminal is an `Observable.Timer` callback on Rx's
default scheduler, which is a ThreadPool work item, so on a backlogged replica it runs only when a
worker reaches it, late by about the queue delay. The count is of the queue at that later moment. A
late terminal is itself a symptom of the backlog, so the reading still points the right way. It is
not a measure of the queue's peak. The budget is unchanged (policy
`query-fanin-stall-terminal`). A reading is no reason to retry or to raise any bound. It only says
where the cause is.

**Not established.** What flooded the pool. When the backlog began: the replica already held 3,991
queued items at the first tick read, 14:28Z. Whether the 1,000-item threshold is the right line: it
separates every reading above, but it is not calibrated against a larger sample.

## The warning names the I/O pools that had work queued (2026-12-22, Plugins#8116)

A provider that does not answer inside the bound is either slow in the database or still waiting for a
slot on an I/O pool such as `pg-read:Postgres`. The stall warning could not tell the two apart. It now
ends with the reading `IoPoolQueueReport.Describe` takes when the terminal runs, in one of three forms:

| the warning says | what it means |
|---|---|
| `I/O pools with work queued at that moment: pg-read:Postgres(cap 16) 40 waiting, 16 in flight …` | that pool had a queue when the bound elapsed. It is a lead: the provider's own leaf may be one of the 40, or not |
| `no I/O pool had work queued at that instant …` | nothing was waiting for a slot at that instant. Look at the statement, not at a cap |
| `I/O pool queueing was not measured …` | the query runs without a hub, so nothing was asked |

It is a reading of one instant. A leaf that waited for most of the bound and got its slot just before is
not in it. Covering the whole window would need a snapshot of every pool when each query is armed, and
every healthy query would pay for it. Only an accepted terminal takes the reading. The exception and its
message are unchanged. Pinned by `AStalledQueryNamesTheQueuedPoolTest`.

## The flood was the teardown watchdog (2026-12-10, #8827, #8828)

Two shapes on the public instance on one day. One was a flood that the platform caused itself. The
other was a slow provider, and its stall reached the caller unclassified.

**18:29Z, one replica, a mass teardown.** A wave of grain deactivations started at 18:29:35, with
hundreds of `Hub … is shutting down (RunLevel=DisposeHostedHubs)` rejections in two seconds. The
heartbeat read `poolPending=0` at 18:29:34 and 2,587 at 18:29:44. The queue census at 18:29:45.741
named the producer:

| queued items | what each one runs |
|---|---|
| 3,793 of 5,499 | `PeriodicTimer → MessageHub.<Dispose>` — each disposing hub's own 8 s stall-detector timer |
| 851 | Orleans `GrainTimer` |
| 181 | `MessageService.ScheduleDrainOne` |

That reading came eight seconds after the wave began, which is the detector's budget. Every hub armed
its own `Observable.Timer(8 s, 8 s)` at `Dispose()`. Hubs that arm in the same second also fire in the
same second, so the detector that exists to explain a stall flooded the pool with thousands of work
items. The queue-delay capture then took its dump, which suspended the 5 GiB process for 6.7 s
(`.NET Runtime Platform stalled for 00:00:06.707`, with GC pause 0). The queue grew to 7,923. Every query
fan-in on the replica missed its 15 s Initial gate. A layout area reported the stall at Error (#8827).
42 hubs' detectors then read the starved pool as `THE PUMP IS NOT TURNING` (7316, #8828).

**What changed.** Disposing hubs now share ONE timer, `DisposalWatchdogRegistry`, the same fix #5388
made for the stale-callback scan. A hub arms a watch at `Dispose()`. A progress signal moves the
watch's deadline out by the budget, without a lock or a verdict. One tick per second walks the watches
on one pool item and runs each overdue verdict serially. N disposing hubs cost one work item per
second, not 2N in the same instant. A verdict now fires 8–9 s after the last progress instead of at
exactly 8 s. Pinned by `DisposalWatchdogRegistryTest`: 4,000 armed watches start one timer, and their
verdicts run on one thread.

**The capture could not read its own dump.** The `[POOLSTALL]` line said only that the workers'
stacks could not be read: `ELF file … reports 14392 program headers, which exceeds the maximum of
10000`. A Linux core has one program header per memory mapping. ClrMD's default `DataTargetLimits` are
guards for untrusted dumps. `BlockedThreadStacks` only opens the dump it has just written of its own
process, so it now loads that dump with raised count limits (`OwnDumpOptions`). Pinned by
`OwnDumpProgramHeaderLimitTest`, which writes a synthetic core with the measured 14,392 headers. The
6.7 s suspension is still the cost of a capture on a large process.

**12:22Z, another replica, a slow provider.** A `partitions:all` free-text search hit the 15 s bound
with `0 queued` work items, so the replica was not backlogged. `[CrossSchema] SLOW mesh_nodes: 10543ms`
across 149 of 368 partition schemas finished 167 ms after the bound. The fan-in classified the stall
correctly as transient, store stall and retryable. The `search` tool then answered `"Error: …"`, the
same shape as a malformed query. It now answers a JSON envelope with `status: unavailable` and
`retryable: true`, the fault's kind and layer, and the remedy that fits the reading: retry for a
backlogged replica, or anchor the query with `namespace:`/`path:` for a slow provider. The fan-in
already logs the stall at Warning, so the tool logs it at Information. Pinned by
`AStalledSearchIsAClassifiedAnswerTest`.

**Not established.** What started the 18:29:35 deactivation wave. Its shape matches an activation
collection sweep, but no line names the trigger. What the 78 workers were running while the queue
built: the dump that would have named them was refused unread. Whether the 18:29 queries would have
met the bound without the 6.7 s capture suspension.

## The echoed query carries its shape, never a person's data (2026-12-19/20, Plugins#6931)

The terminal, its timeout report and the fan-in's warnings echo the query they served, for
attribution, and that text leaves the process: log lines reach the log store, fault messages reach
error telemetry and the issues filed from it. A directory lookup shaped
`nodeType:User partitions:all content.email:<value>` therefore copied a person's address into all of
them. Every site that echoes a query now passes it through **`QueryTextRedaction.Redact`**
(`MeshWeaver.Hosting.Persistence.Query`): the value of a contact field (`email`, `mail`, `phone`,
`mobile`, with their joined/hyphenated/snake_case variants) and any bare e-mail address become
`<redacted>`; node type, partitions and field names stay, because that shape is what finds the
stalled provider.

- Covered: the stall fault (`Message` and `Query`), the `ITimeoutTerminalObserver` report, the
  fan-in's retry and "completed WITHOUT an Initial" warnings (MeshWeaver#9731), and the storage
  adapter provider's "pipeline threw" / "stopped" lines plus the static provider's debug line.
- The helper is **public** so a store host outside this assembly (PostgreSQL, SQLite, Cosmos in
  MeshWeaver.Plugins) redacts with the same pattern instead of growing its own.
- Rule: never interpolate a raw query into a log line or a fault message.

Pinned by `QueryTextRedactionTest`, `QueryTextRedactionHelperTest` and
`StorageAdapterFaultLogRedactsQueryTest` (test/MeshWeaver.Hosting.Test).

## See also

- [Access Control](../AccessControl) → "The fold can produce NO answer, and that is a third outcome",
  "The convergence contract", "The stall is now that error"
- [Hub Initialization Failure](../HubInitializationFailure) → "Resolving the node is a READ" (#1186 —
  the consumer-side half: a floor snapshot is not a resolution)
- [Policy Not Prose](../PolicyNotProse) → `query-fanin-stall-terminal`
- [CQRS and Content Access](../CqrsAndContentAccess) — what a query may and may not be asked
