---
Name: MeshNode Versioning
Category: Documentation
Description: How MeshNode.Version counts REAL changes to a node — the node-local revision counter and the no-op gates that protect it
---

# MeshNode Versioning

Every `MeshNode` carries a `long Version`. It is the node's own **revision counter**: it increases by exactly one each time the node is really changed, and by nothing at all when a write turns out to change nothing.

Two rules define it, and everything else on this page follows from them:

1. **`Version = current.Version + 1`** — derived from the node, never from the hub that owns it.
2. **Only a real change mints.** Every write path gates on a content diff *before* it touches `Version`.

```csharp
public static long NextVersion(long currentVersion) => currentVersion + 1;
```

<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 760 300" style="width:100%;max-width:760px;height:auto;display:block;margin:20px auto;">
  <defs>
    <marker id="arr" markerWidth="8" markerHeight="8" refX="7" refY="3.5" orient="auto">
      <path d="M0,0 L8,3.5 L0,7 Z" fill="#90a4ae"/>
    </marker>
    <marker id="arr-green" markerWidth="8" markerHeight="8" refX="7" refY="3.5" orient="auto">
      <path d="M0,0 L8,3.5 L0,7 Z" fill="#43a047"/>
    </marker>
    <marker id="arr-grey" markerWidth="8" markerHeight="8" refX="7" refY="3.5" orient="auto">
      <path d="M0,0 L8,3.5 L0,7 Z" fill="#78909c"/>
    </marker>
  </defs>
  <text x="380" y="26" text-anchor="middle" font-family="sans-serif" font-size="14" font-weight="bold" fill="currentColor" fill-opacity=".85">One Real Change, One Version — No-Ops Cost Nothing</text>

  <text x="36" y="72" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".5">write</text>
  <rect x="96" y="52" width="108" height="34" rx="8" fill="#1b5e20" stroke="#43a047" stroke-width="1.5"/>
  <text x="150" y="74" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#a5d6a7">edit title</text>
  <rect x="236" y="52" width="108" height="34" rx="8" fill="#263238" stroke="#546e7a" stroke-width="1.5" stroke-dasharray="4,3"/>
  <text x="290" y="74" text-anchor="middle" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".55">re-save (same)</text>
  <rect x="376" y="52" width="108" height="34" rx="8" fill="#1b5e20" stroke="#43a047" stroke-width="1.5"/>
  <text x="430" y="74" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#a5d6a7">edit body</text>
  <rect x="516" y="52" width="108" height="34" rx="8" fill="#263238" stroke="#546e7a" stroke-width="1.5" stroke-dasharray="4,3"/>
  <text x="570" y="74" text-anchor="middle" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".55">import re-assert</text>
  <rect x="656" y="52" width="76" height="34" rx="8" fill="#1b5e20" stroke="#43a047" stroke-width="1.5"/>
  <text x="694" y="74" text-anchor="middle" font-family="sans-serif" font-size="11" fill="#a5d6a7">rename</text>

  <line x1="150" y1="88" x2="150" y2="150" stroke="#43a047" stroke-width="1.5" stroke-dasharray="4,3" marker-end="url(#arr-green)"/>
  <line x1="290" y1="88" x2="290" y2="150" stroke="#78909c" stroke-width="1.5" stroke-dasharray="2,4" marker-end="url(#arr-grey)"/>
  <line x1="430" y1="88" x2="430" y2="150" stroke="#43a047" stroke-width="1.5" stroke-dasharray="4,3" marker-end="url(#arr-green)"/>
  <line x1="570" y1="88" x2="570" y2="150" stroke="#78909c" stroke-width="1.5" stroke-dasharray="2,4" marker-end="url(#arr-grey)"/>
  <line x1="694" y1="88" x2="694" y2="150" stroke="#43a047" stroke-width="1.5" stroke-dasharray="4,3" marker-end="url(#arr-green)"/>
  <text x="290" y="120" text-anchor="middle" font-family="sans-serif" font-size="9" fill="#78909c">no-op gate</text>
  <text x="570" y="120" text-anchor="middle" font-family="sans-serif" font-size="9" fill="#78909c">no-op gate</text>

  <rect x="20" y="156" width="720" height="44" rx="8" fill="#263238" fill-opacity=".5" stroke="currentColor" stroke-opacity=".2" stroke-width="1"/>
  <text x="36" y="173" font-family="sans-serif" font-size="11" fill="currentColor" fill-opacity=".5">node.Version</text>
  <rect x="96" y="162" width="108" height="32" rx="8" fill="#37474f"/>
  <text x="150" y="183" text-anchor="middle" font-family="sans-serif" font-size="14" font-weight="bold" fill="#90a4ae">2</text>
  <rect x="236" y="162" width="108" height="32" rx="8" fill="#2c383e"/>
  <text x="290" y="183" text-anchor="middle" font-family="sans-serif" font-size="14" fill="#607d8b">2</text>
  <rect x="376" y="162" width="108" height="32" rx="8" fill="#37474f"/>
  <text x="430" y="183" text-anchor="middle" font-family="sans-serif" font-size="14" font-weight="bold" fill="#90a4ae">3</text>
  <rect x="516" y="162" width="108" height="32" rx="8" fill="#2c383e"/>
  <text x="570" y="183" text-anchor="middle" font-family="sans-serif" font-size="14" fill="#607d8b">3</text>
  <rect x="656" y="162" width="76" height="32" rx="8" fill="#37474f"/>
  <text x="694" y="183" text-anchor="middle" font-family="sans-serif" font-size="14" font-weight="bold" fill="#90a4ae">4</text>
  <line x1="204" y1="178" x2="234" y2="178" stroke="#90a4ae" stroke-opacity=".4" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="344" y1="178" x2="374" y2="178" stroke="#90a4ae" stroke-opacity=".4" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="484" y1="178" x2="514" y2="178" stroke="#90a4ae" stroke-opacity=".4" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="624" y1="178" x2="654" y2="178" stroke="#90a4ae" stroke-opacity=".4" stroke-width="1.5" marker-end="url(#arr)"/>

  <text x="36" y="238" font-family="sans-serif" font-size="10" fill="currentColor" fill-opacity=".45">Version counts REVISIONS OF THIS NODE — contiguous, monotonic, and completely independent of hub traffic,</text>
  <text x="36" y="254" font-family="sans-serif" font-size="10" fill="currentColor" fill-opacity=".45">of other nodes, and of how many times the node happened to be re-saved. A recycle cannot move it.</text>
  <text x="36" y="278" font-family="sans-serif" font-size="10" fill="currentColor" fill-opacity=".35">New node = 1 · never-mutated seeded node = 0 · v(n) → v(n+1) exactly once per real edit.</text>
</svg>

*A write that changes nothing is completed, acked, and dropped — it never reaches the counter.*

## No `Version` Without a Change

The gate comes first at **every** place a write can land; the bump is what happens *after* it passes. This ordering is load-bearing: the bump would itself manufacture the difference that makes a no-op write look like a change.

| Write path | Where the gate lives |
|---|---|
| Own-node write (`MeshNodeStreamHandle.UpdateOwn`) | `ReferenceEquals` → record `Equals` → `MeshNode.SerializedEquals`; a no-op completes the observable with the unchanged node and applies nothing |
| Cross-hub write (`MeshNodeStreamHandle.UpdateRemote`) | the RFC 7396 merge-patch diff is computed on the lambda's raw output; an empty diff returns without posting |
| Owner applying a cross-hub patch (`DataExtensions.ApplyMeshNodePatchInTurn` and the deferred path) | `JsonNode.DeepEquals(preMerge, postMerge)` — acks success and commits nothing |
| `IMeshService.UpdateNode` (`NodeUpdatePipeline`) | normalises `Version` + `LastModified` to the live values, then `SerializedEquals` |
| The persistence re-stamp (`MeshNodeTypeSource.UpdateImpl`) | record `Equals` ignoring `Version`, confirmed by `SerializedEquals` |

**Why `SerializedEquals` and not plain record `Equals`.** `MeshNode.Content` is an `object?`. A rebuilt-but-identical typed content, a re-parsed `JsonElement` (a struct whose default equality compares the parse buffer), or a content record holding collections (compared by reference) all read as "changed" under record equality while the persisted JSON is byte-identical. Every such write used to mint a version and persist a history row — the "v1170 with no edits" report. `MeshNode.SerializedEquals(a, b, options)` compares the serialized JSON and runs only after the cheap checks already disagreed, so an unchanged node costs nothing.

**`LastModified` is stamped only on a real change.** The audit stamp is applied *after* the diff, never before — otherwise the stamp is the only thing in the patch and every save looks like an edit.

**…and on EVERY write path that mints a version, own and cross-hub alike.** `MeshNodeStreamHandle.ApplyAuditStamp` is the one decider, and `UpdateOwn` calls it after its no-op gate exactly as `UpdateRemote` and the sync-stream write-through do. The own path used to skip it: an own-hub write — a thread hub claiming, rolling back and re-claiming a round, a NodeType recording its compile state — bumped `Version` and left `LastModified` where the last *cross-hub* write had put it. Version order and timestamp order then disagreed, and every reader of "when did this node last change" saw a busy node as quiet: ThreadSupervisor reported *"no change to the node since T"* for a hub writing at hub speed (Systemorph/MeshWeaver.Plugins#2229, defect D), and `sort:LastModified-desc` and the node page's *Updated* line carried the same stale instant. `AdoptPersisted` stays unstamped — adopting a durable row is an observation, not a change. `LastModifiedBy` moves only when the write carries an authenticated identity; an own write with none (a watcher reacting to an emission) keeps the previous author rather than inventing one. Pinned by `OwnWriteStampsLastModifiedTest`.

## 🚨 Never Author `Version` in a Source File — Use SemVer

`Version` is the OWNER's persistence clock. It is `[Editable(false)]`, it means "revision N of this
node", and it belongs to the hub that owns the node. **A node file in a source repo must never carry
it.**

A committed `Version` is a snapshot of some *other* mesh's clock. On a fresh mesh it collides with
the durable row and the store correctly refuses the write:

```
[MonotonicWriteGuard] REFUSED a backward write to Store: incoming Version=1 is BELOW the
    stored Version=249 … forked lineage: stale activation seed or a second writer
MeshWeaver.PluginCatalog.Catalog: Install of Store failed.
```

**What that costs is out of all proportion to the symptom, and the symptom names the wrong thing.**
The refused write fails the INSTALL; the partition then has no readable root, so every subscribe is
denied (799 of them in one observed run); its NodeTypes never compile because nothing readable
reaches them; and the harness finally reports *"Store/Plugin never reached compilationStatus Ok"* —
a compile error, five minutes and four causal steps from the actual failure. It reads as a flaky
compile for as long as you let it.

Found 2026-08-06 across **every** node repo — 13 modules carrying counters as high as 4489, each a
fork waiting for a fresh mesh.

**The rule:** a module's authored version is **SemVer** — `manifest.lock`'s `version` (and
`content.version` for the series), published as the git tag `<Module>/vMAJOR.MINOR.PATCH`. The
persistence counter is never authored, only minted. Two different things that happened to share a
field name, which is exactly how this went unnoticed.

🚨 **Do not "fix" a fork by relaxing the guard.** Its own message says it: *"Find the writer that
adopted a stale own-node snapshot; do not relax this guard."* A regressing write is a stale snapshot
about to destroy acknowledged data. When a fork appears, find the writer — and check first whether
the writer is a checked-in file.

## Only the Owner Mints

A client/subscriber writing a node it does not own (a cross-hub `GetMeshNodeStream(path).Update(...)`) **carries the base version it last observed** and lets the owner assign the fresh value on apply. It never increments client-side. A pre-incremented client version (the old `Math.Max(existing, …) + 1`) ships a frame whose base is already out of date by the time it lands, and the owner's version-guarded merge mishandles it. See [DataSyncAndCrdt](/Doc/Architecture/DataSyncAndCrdt) §2 ("a subscriber never mints a version").

**Write through the live lambda parameter.** `stream.Update(node => node with { … })` must transform the node it is handed — the live, owner-reconciled value — never discard it and slam a separately-read full node (`_ => fetchedNode`). The owner computes the diff it applies against that live value; a discarded parameter bases the diff on a stale snapshot and can clobber a concurrent edit.

**A whole-node write states the version it was read at.** `stream.Update` needs no version check: the lambda is handed the live node and only its diff travels. A write that carries a whole node instead — a `SaveMeshNodeRequest` from anyone but the owning hub, forwarded as a `CreateOrUpdateNodeRequest` — has no such base, and full-instance mode takes `Content` wholesale without reading the incoming `Version`. It therefore carries `CreateOrUpdateNodeRequest.SnapshotVersion`, and a snapshot taken before the node's latest write is refused with both versions named rather than applied. An older snapshot that would change nothing is acknowledged as unchanged — which is every "write, then save what the write returned", because the node a cross-hub `Update` returns is at the base version, never the minted one. See [Participant Ingress](../ParticipantIngress) → "The forwarded save keeps its version" for the measured lost update this closes.

**Each write bumps once.** The write path that commits a change is the one that bumps. `MeshNodeTypeSource.UpdateImpl` re-stamps only a node whose incoming version did **not** already advance past what it previously carried (a sync-stream value update, a client-carried base version) — re-stamping a node the write path already bumped would count one edit twice.

### A data change mints when it commits, not after

`UpdateImpl` runs **after** the store content is fixed (`ITypeSource.Update` is side-effect-only), so a
version it mints lands only in the type source's own diff bookkeeping — never in the committed node.
That was the whole story for a `DataChangeRequest` that carried a node at the version it replaced (read
the node, change it, send it back: a synced subscriber's write-back, an undo, an in-mesh script). The
owner answered `Committed`, every reader saw the new content **at the old version**, and the change was
never persisted: the persistence sampler's save carried the version the create had already made durable,
so `HandleSaveMeshNode` dropped it as "already persisted" (the `<=` predicate below), the dispose flush
skipped it on the same predicate, and a recycle reloaded the older row. An acknowledged change was
silently gone.

So the change pipeline now asks the type source before it merges: `ITypeSource.PrepareCommit(current,
incoming)` runs inside the stream's apply turn (`WorkspaceOperations.UpdateDataChangeRequest`), and what
it returns is what commits. `MeshNodeTypeSource` mints there with the same rule as `UpdateImpl`
(`AdvanceVersion`): a node that changed but did not advance past the stored version commits at its
`NextVersion`, a node the sender already advanced keeps its version, a node equal to the stored one but
for its version is not a change — and when it carries an OLDER version the stored node commits in its
place, because the stale copy would otherwise rewind the stored version and the next mint would re-use
one already made durable — and a node the store does not hold yet is a create. `UpdateImpl` then
finds nothing left to mint, so one edit is still one bump.

Pinned by `ADataChangeOfTheOwnNodeSurvivesARecycleTest` (MeshWeaver.Graph.Test): a data change at the
current version is sent to the node's own address, the hub is recycled at once, and the durable row and
the fresh activation must carry the change at an advanced version. The negative control sends the same
change with the version already advanced, the one shape that was always persisted. A third case sends
an unchanged copy at an older version and asserts the live version does not go back.

## Not the Hub Clock (#325)

`MessageHub.Version` increments once per message dispatch — it counts **operations the hub processed**. `MeshNode.Version` used to be stamped from it (`max(hubVersion, current + 1)`), which had two consequences that are now gone:

- **Unrelated traffic moved the number.** A node touched under message 3 and again under message 47 jumped `3 → 47`. The version described the hub's workload, not the node's history.
- **A recycle rolled it backward.** The hub clock resets to **0** on every activation, so a deactivate → reactivate cycle (idle-release, `Recycle`/`DisposeRequest`, a replica restart) stamped the node's next write with the fresh *low* clock. A caller re-reading the node saw an OLDER version than the writes it had just confirmed — the write-rollback / "v113 read back as v3" of [issue #325](https://github.com/Systemorph/MeshWeaver/issues/325).

A node-local counter is monotonic across activations **by construction**: the node loads its persisted `Version` verbatim on activation (`MeshNodeTypeSource.BuildInstanceCollection` leaves it alone — a load is a read), and the next write is that value `+ 1`.

> **The hub clock is untouched, and that matters.** `Hub.Version` also stamps the owning hub's **layout-area render Fulls**, and the sync-stream *frame* version rides it. Re-seeding the shared clock from a node version was tried (`SetInitialVersion(node.Version)`) and reverted: layout Fulls advance per *render* and run far ahead of a doc/static node's low `Version`, so seeding it backward made the monotonicity guard drop every later Full — the prod 2026-06-18 "cannot find pinned doc" wedge. Likewise, flooring the *frame* version at a content baseline broke the normal single-hub data-load frame sequence (the `PageLoadingTest` / `SourceDocumentDataLoadingTest` hangs) and the activity/export relay. The two clocks stay separate: node revisions on the node, render/frame ordering on the hub.
>
> The residual cross-**silo** mirror-drop (#325 symptom 2, "index vs node-resolution split-brain", multi-replica only — the monolith heals it via the heartbeat resubscribe) is fixed **on the mirror side, scoped precisely to the resubscribe path** so no normal frame is touched. After an owner grain idle-recycles, a mirror on another silo that cached the higher pre-recycle frame version would drop the recycled owner's low post-recycle resubscribe Full under the guard (`version < Current.Version`) and stay orphaned. But that mirror **already detected it is behind** — `JsonSynchronizationStream.CreateExternalClient`'s version-gated resubscribe fires only when the change feed announced a *higher node version than the mirror holds* — and it is asking for a fresh authoritative snapshot. So the resubscribe **arms a one-shot latch** (`SynchronizationStream.ExpectResubscribeFull`); the next `Full` that reaches `UpdateStream` consumes the latch and is accepted even though its frame version regressed, then the mirror adopts that re-based clock. Only a `Full` consumes the latch (a stray reordered patch is still dropped), and it is set **only when the mirror is genuinely behind** (`receivedVersion < announcedVersion`) — so it can never clobber a newer optimistic write with a stale snapshot. Proven by `TwoSiloRecycleConvergenceTest` and guarded by `PageLoadingTest` / `SourceDocumentDataLoadingTest` / `ExportDocumentScriptRelayTest` / `DataChangeStreamUpdateTest` / `InlineEditingTest`.

## The Activation Seed Is Durable Storage — and the Store Refuses a Backward Write

`current.Version + 1` only holds if the value it counts from is the node's **real** persisted version. Two invariants make that true, and both exist because they were once violated — with durable data loss.

**1. A (re)activating hub seeds its own node from `IStorageAdapter`, not from a cache.** The routing layer attaches an own-node observable at hub instantiation (`WithOwnNodeStream`, set by `MessageHubGrain` / `MonolithRoutingService`). That stream is one-shot on both hosts — the resolved node, then completion (`MonolithRoutingService`: `Observable.Return(enriched)`; `MessageHubGrain` the same since [A Hub That Pins Its Own Cache Entry](../AHubThatPinsItsOwnCacheEntry), which is why it no longer hands the hub the live cache view of its own path) — and on Orleans it is the only source of the *enriched* node, whose `HubConfiguration` delegate storage cannot hold; but it is **not durable state**: `PathResolutionService` memoizes the resolved `AddressResolution` *including its `MeshNode` snapshot*, invalidated only by the per-silo change feed, and `MeshNodeStreamCache` replays its last seen value. A hub that adopted such a snapshot as its live own-node state came up on an arbitrarily old node — which the persistence sampler then wrote back **over newer durable data**. So `MeshNodeTypeSource.Initialize` **merges** a one-shot durable read with the routing stream. Merge, not replace: a slow or faulted storage read never delays activation (the routing stream still seeds, and a node that has never been persisted reads back `null` and is simply dropped), while a stale routing emission loses to the durable one on version.

**2. A hub never adopts an own-node emission whose `Version` regresses.** `MeshNodeTypeSource` keeps a per-hub floor raised by every state it adopts — the durable seed, a routing emission, **and every local write committed through `UpdateImpl`** (the last is load-bearing: the durable read is asynchronous on a real backend and can land *after* a local write already advanced the in-RAM node). Only a **strictly** lower version is dropped; equal passes, because a never-mutated node sits at its seed version forever. The one legitimate rewind — a same-path recreate restarting at `Version = 1` — is recognised through the existing delete tombstone (`RecentlyDeletedRegistry`) and resets the floor.

**3. The store itself refuses a backward write.** `MonotonicWriteGuardStorageAdapter` is the outermost `IStorageAdapter` decorator (composed alongside the version writer, so every consumer that resolves `IStorageAdapter` from DI gets it). Since the counter only ever moves forward, a write whose `Version` is below the stored one is **never** a newer state — it is a stale snapshot about to destroy acknowledged data, and it is refused with an `Error` log naming both versions; the write emits the stored (winning) node rather than throwing, so a data-integrity save cannot fault a create or dispose-flush chain. A per-path in-process high-water mark (fed by writes *and* reads, so it costs no extra I/O) is only a cheap **filter**: a suspected regression is verified against a real read of the current row before anything is refused, so a stale mark — another replica deleted and recreated the node, the store was restored out of band — can never refuse a legitimate write. Re-persisting an *unchanged* node at its existing version is accepted: the guard refuses only a **strictly** lower version. There is deliberately **no bypass hatch**: every framework rewind already writes *forward* (version restore re-stamps `Version = 0` so the owner mints a new top version; imports and GitSync go through the owner's `stream.Update`; a delete drops the row, so a recreate faces no stored row at all).

Pinned by `StaleActivationSeedRollbackTest` (deterministic: recycle the owner, advance the durable row out of band, assert the reactivated hub serves durable state and never rolls the store back) and `MonotonicWriteGuardTests`.

## One Change, One Durable Write

An own MeshNode has exactly **two** ways to reach storage, and for any given change only one of them may run.

| Route | Who | When |
|---|---|---|
| **Post-commit flush** — `DataExtensions.ApplyMeshNodePatchInTurn` → `IPostCommitFlush.Flush` → `IStorageAdapter.Write` | the owner, off-turn on the reduced stream's post-commit emission | a **cross-hub patch** (`PatchDataRequest`, i.e. any `stream.Update` from a mirror). The caller's `PatchDataResponse` ack chains off this write, which is what gives `stream.Update` read-after-write. |
| **Persistence sampler** — `MeshDataSource`'s own-stream `Sample(200 ms)` → `SaveMeshNodeRequest` → `HandleSaveMeshNode` → `IStorageAdapter.Write` | the owner hub's inbox | every **own-node** change (`UpdateOwn`, a reconcile, the type source's re-stamp) — everything that never went through a patch. |

For a patch, both used to fire. That is not merely a wasted write: **the two are never ordered against each other** — the flush writes from an emission thread, the sampler through the inbox — so under a sustained write rate the row advances while the sampler's message queues, and its write lands as a strict version **regression**. The guard above then reports a `CONFLICT` for a **strictly sequential** writer and resolves it by merging; with no common ancestor that merge keeps the string **superset** and the array **union**, so *a deletion the newer write made is silently re-added*. Resurrection is a deliberate trade-off for a genuine conflict (`MeshNodePatchMerge.TryMergeTwoWay`) — never for one the framework manufactured against itself, and the noise also devalued the guard's alarm into background chatter ([issue #1249](https://github.com/Systemorph/MeshWeaver/issues/1249)).

**`PostCommitFlushRegistry` is what keeps it to one.** The flush records `path → durable version` on the write's emission; `HandleSaveMeshNode` and the dispose-time `FlushPendingOwnSave` drop any sampled state at or below that mark. Three properties make the predicate sound:

- **A version, not a snapshot stamp.** The sampler's gate chain runs in the *same synchronous fan-out* as the flush and — having subscribed at hub init — runs **first**, so nothing the flush stamps can be visible to it. The mark is therefore read at **handler** time, after the flush settled. `OwnNodeCache.PersistedSnapshot` cannot serve here — and, it turned out, could not serve the initial-**load** echo it was written for either: see below.
- **`<=` cannot suppress newer content.** Two distinct own states never share a version — every write path mints, and a data change that arrives at or below its previous version is minted at commit by `MeshNodeTypeSource.PrepareCommit` (see "A data change mints when it commits, not after" above; before that, the mint happened only in `UpdateImpl`'s bookkeeping, and this predicate dropped the change).
- **It fails open.** The mark is raised only on a write that actually emitted (a failed flush, or the try-then-claim `null` sentinel, leaves the sampler as the writer of record), and it is dropped on delete so a same-id recreate at `Version = 1` is never read as already-persisted.
- **A save of a deleted node is never written.** Dropping the mark also lets through a save of the deleted node that was still waiting in its owner's inbox, and the version guard does not stop it either: the recreate restarts at version 1, below it. The owner therefore asks, when the write's turn comes, whether the state belongs to a node that was deleted since, by the deletion flag or by the creation date of the recreate it adopted. Pinned by `ADyingOwnerNeverOverwritesTheRecreateTest`.

It is registered at the mesh **root** (`MeshBuilder`, next to `RecentlyDeletedRegistry`) because the flush is a mesh-level singleton while its reader runs on the per-node owner hub; a hub-level registration would hand each side its own instance and neither would see the other's writes.

Pinned by `PatchWriteRouteCollapseTest`: one patch ⇒ exactly one durable write; a sequential writer's deleted text is not resurrected; and a genuine second writer still trips the guard, merge and `_Activity/write-conflict-*` record.

### The activation seed is an observation, and it goes on the same mark

A hub's **durable activation seed** — the row `MeshNodeTypeSource.DurableSeed` reads at startup — is
state the hub did not mint, so it must never reach either write route. That was supposed to be the
job of the sampler's initial-load gate, a reference comparison against
`OwnNodeCache.PersistedSnapshot`. **It does not hold, and never did.** `PersistedSnapshot` is one
slot, while `Initialize` builds **two** collections back to back — the durable seed, then the
routing-supplied leg — before the workspace hands either to the sampler. The slot therefore holds
the *routing* instance, the *seed* emission fails the reference test, and the sampler dispatches the
row the hub had just read as though it were a local edit.

On a quiet node that is an equal-version rewrite and invisible. On a node another replica is writing
it is the regression this whole page is about: the guard refuses the echo, `AdoptDurableTruth`
correctly rebases the refusing owner at `durable + 1`, and a hub that **never edited anything** ends
up holding a revision the store never held, with an `_Activity/write-conflict-*` record to match
([issue #2008](https://github.com/Systemorph/MeshWeaver/issues/2008) — it surfaced as an
intermittent cross-process test failure at ~1.3% of CI runs, because whether the echo or the real
write reached the store first was a coin flip).

So `DurableSeed` raises the same high-water, through `PostCommitFlushRegistry.RecordObservedDurable`
— a **read-sourced** raise, distinct from `Record`: it never resolves an in-flight `Claim`, because
a read is not a completed write and answering a waiter "persisted" on a write that may still fail
would trade this duplicate-write bug for a lost-write one. `MeshNodeStreamHandle.AdoptPersisted`
already did the equivalent for the *other* durable-observation path (a storage change notification);
the activation seed was the one that did not. A real edit is unaffected — `UpdateImpl` mints it
strictly above the seed, so it is above the mark and still writes.

Pinned by `CrossProcessChangeFeedTest.AMirroringProcess_NeverWritesTheNode_NotEvenItsActivationSeed`:
a process that only mirrors a node performs **zero** writes to it.

## Never-Mutated Nodes Keep Their Seed Version

A node loaded from persistence — or seeded via `AddMeshNodes` / `IStaticNodeProvider` — and **never** written through `Update` keeps whatever `Version` it was created with, typically `0`. The `HandleSaveMeshNode` path persists the node's `Version` verbatim; it does **not** synthesise a bump on save. So a static config node legitimately reads back as `Version == 0`.

The same holds for a hub *reactivating*: its already-durable node is re-added to a fresh in-memory collection, but re-persisting it is not a change, so it keeps its version.

## Created Nodes Start at Version 1

`HandleCreateNodeRequest` stamps new nodes as follows:

```csharp
Version = node.Version > 0 ? node.Version : 1
```

A freshly created node gets `Version = 1` unless the caller explicitly supplied a higher value (for example, an import flow replaying historical versions). The reason is serialisation, not semantics: the hub's `JsonSerializerOptions` uses `DefaultIgnoreCondition = WhenWritingDefault`, so `Version = 0` would be **omitted** from the persisted JSON entirely. Starting at `1` guarantees the field is always present on the wire and in storage.

## Version Semantics at a Glance

| Situation | `Version` value |
|---|---|
| Seeded static / config node, never mutated | `0` (its seed value) |
| Node created via `CreateNodeRequest` | `1` (or caller-supplied, if > 0) |
| Node really changed through a write path | `previous + 1` |
| Write that changes nothing (identical upsert, re-import, re-save) | unchanged — no bump, no history row |
| Owning hub recycled and reactivated | unchanged — the durable value is loaded verbatim |
| Persisted via `HandleSaveMeshNode` | verbatim — no synthetic bump |

## 🚨 A Version Row's Timestamp Is Not the Write's Clock

`GetVersions` reports each row's `lastModified`, and that column is the node's **`LastModified`
field** — not when the row was written. Only `IMeshService.UpdateNode` re-stamps it
(`NodeUpdatePipeline` sets `LastModified = DateTimeOffset.UtcNow` inside the apply lambda, and only
when the write really changes something). **`workspace.GetMeshNodeStream(path).Update(...)` does
not.** A caller writing `node with { Content = … }` carries the field through untouched.

So a burst of control-plane writes — the shape every `RequestedX` watcher has, where each pass
stamps progress onto the node it watches — produces several versions that all carry the timestamp
of whichever earlier write last went through `UpdateNode`. Measured on a production request
(Systemorph/MeshWeaver.Plugins#1320): versions 3–6 all read `11:15:32`, while the content those
versions carry says `startedAt: 15:59:11` and the child node the same pass created carries
`createdDate: 15:59:11.286Z`. Four hours and forty-four minutes of the story are invisible in the
version list, and reading it as a write log says the opposite of what happened.

**To date a write, read something the framework stamps at write time**: the content's own
timestamps, or a node the pass CREATED (`CreateNodeRequest` always stamps `CreatedDate`). Use the
version list for *what changed and in what order*, never for *when*.

## Types That Keep No History

Every write is snapshotted into version history by default — the `VersionWritingStorageAdapter`
decorator chains `IVersionQuery.WriteVersion` off each persisted write, and on Postgres a per-schema
trigger (`mesh_node_copy_to_history`) records one as well. That is right for documents and wrong for
a **transient** type: a request that carries confidential input only until it is answered (a
`Governance/NameCheck` request holds submitted source lines from a private repository until the
watcher clears them) would otherwise keep that input in history for as long as the history exists.

A NodeType opts out with `KeepsHistory = false` on its `NodeTypeDefinition` — in C#, or in an
in-mesh NodeType node's content:

```json
"content": {
  "$type": "NodeTypeDefinition",
  "keepsHistory": false,
  "configuration": "config => config.WithContentType<NameCheckContent>()…"
}
```

> 🚨 **The `false` must survive the hub serializer.** The mesh serializes with
> `WhenWritingDefault`, and `false` is `default(bool)`, so without an override an explicit
> `keepsHistory: false` was dropped by the first write that went through the hub (every import does
> one) and the reader re-applied the `true` initializer. The type then kept history while its JSON
> said it did not, and a test that planted the JSON straight into the store could not see it.
> `KeepsHistory` therefore carries `[JsonIgnore(Condition = JsonIgnoreCondition.Never)]`, like
> `IncludeGlobalTypes`, and `NodeTypeOffSwitchesSurviveTheWireTest` checks every true-defaulted flag
> of `NodeTypeDefinition` the same way. A type imported before the fix reads `true` until its source
> is imported again or its package updated; its token changes then, because only a declared `false`
> serializes differently. To verify on a portal, `get` the NodeType node and read `keepsHistory`.

What the storage layer then does for a node of that type:

| Event | Behaviour |
|---|---|
| Write | **No snapshot** is written, and the node's newest `DiscardPerWrite` (8) recorded versions are **discarded** (`IVersionQuery.DiscardNewestVersions`) right after the write — a store that snapshots on its own (the Postgres trigger) has recorded this write's by then. The discard is bounded: a type that opted out *after* history accumulated keeps that backlog until the data-retention sweep drains it (every version but the newest, in bounded batches — [Data Retention → Short-lived history](../DataRetention)), never inside one write. |
| Delete (`Delete`, `DeleteIfExists`, `DeleteMany`) | The node is read first (its type decides), deleted, then its history is purged. |
| An ordinary type | Unchanged: every write snapshots, a delete keeps the history (point-in-time restore depends on it). |

The decision is taken **in the storage layer**, with no hub and no routing: the definition of an
in-mesh type is read off the storage the decorator wraps (a primary-key read of the NodeType row),
a C#-registered one off the host's static nodes — **once per type**, then cached. The cached
verdict is dropped when the definition changes: at once when this decorator writes or deletes it,
and through the storage change feed when another replica does. A write that lands in the window
before another replica's opt-out reaches the feed still gets a snapshot, and the node's next write
or its delete purges it. **A definition that cannot be read keeps history** for that write — the
failure mode is a retained snapshot, never a destroyed one — and is asked again on the next.

🚨 **`PurgeVersions` answers a statement, never a guess.** `true` means the store holds no history
for the path any more; `false` means the store cannot purge. The interface default answers `true`
only for a store that retains nothing (`RetainsHistory = false`) — a retaining store that has not
implemented the purge answers `false`, and the decorator logs a Warning naming the store and the
path, because a retained snapshot of a type that declared it keeps none is exactly the fact an
operator must be able to see. Core implements it for `FileSystemVersionStore`, `RoutingVersionQuery`
and `NoOpVersionQuery`; the database backends live in MeshWeaver.Plugins and implement it there.

🚨 **Not transactional with the write.** On a store whose history is written by a trigger, the
snapshot exists between the write's commit and the purge that follows it. A reader of history in
that window can see it; nothing survives it.

## What This Is Not

This is in-mesh change tracking for the live `MeshNode` graph. It is entirely unrelated to **data versioning** of the *content* held by NodeTypes — historical queries, time-travel, and the `{path}@V{n}` snapshot convention are a separate concern covered in [DataVersioning](/Doc/Architecture/DataVersioning) (which is a guide to backend mechanisms, not a framework API).
