---
Name: The MeshNode Stream Cache — One Handle per Path, One Cache per Silo
Category: Architecture
Description: The process-wide IMeshNodeStreamCache behind GetMeshNodeStream — one shared handle per path per silo, serialized writes, access-gated reads, and the storm breaker for absent nodes.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><ellipse cx="12" cy="5" rx="9" ry="3"/><path d="M3 5v14a9 3 0 0 0 18 0V5"/><path d="M3 12a9 3 0 0 0 18 0"/></svg>
---

# The MeshNode Stream Cache

Every call to `workspace.GetMeshNodeStream(path)` / `Hub.GetMeshNodeStream(path)` resolves the same thing: the **`IMeshNodeStreamCache`** — a singleton that lives once **per silo** and holds **one shared stream handle per node path**. Whatever runs inside that silo — per-node hubs, layout areas, Blazor views, agents, compile activities, routing — reads and writes any node through the same handle. That is the whole trick: *everything in the silo has easy, cheap, coherent access to every node.*

```csharp
// Read — live, authoritative, shared:
Hub.GetMeshNodeStream(path).Subscribe(node => ...);

// Write — same handle; cold until Subscribe:
Hub.GetMeshNodeStream(path)
    .Update(node => node with { Content = ... })
    .Subscribe(_ => { }, ex => logger.LogWarning(ex, "update failed"));
```

<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 760 430" style="width:100%;max-width:760px;height:auto;display:block;margin:20px auto;" font-family="sans-serif">
  <defs>
    <marker id="snc-arr" markerWidth="8" markerHeight="6" refX="8" refY="3" orient="auto"><polygon points="0 0, 8 3, 0 6" fill="#90a4ae"/></marker>
    <marker id="snc-blue" markerWidth="8" markerHeight="6" refX="8" refY="3" orient="auto"><polygon points="0 0, 8 3, 0 6" fill="#1e88e5"/></marker>
    <marker id="snc-orange" markerWidth="8" markerHeight="6" refX="8" refY="3" orient="auto"><polygon points="0 0, 8 3, 0 6" fill="#f57c00"/></marker>
  </defs>
  <rect x="10" y="10" width="500" height="410" rx="14" fill="none" stroke="#5c6bc0" stroke-width="1.5" stroke-dasharray="6 4"/>
  <text x="30" y="36" font-size="13" font-weight="bold" fill="#5c6bc0">Silo A (one process)</text>
  <rect x="30" y="56" width="130" height="44" rx="8" fill="#43a047"/>
  <text x="95" y="74" text-anchor="middle" font-size="11" fill="#fff" font-weight="bold">Blazor view</text>
  <text x="95" y="90" text-anchor="middle" font-size="10" fill="#c8e6c9">Hub.GetMeshNodeStream</text>
  <rect x="30" y="116" width="130" height="44" rx="8" fill="#43a047"/>
  <text x="95" y="134" text-anchor="middle" font-size="11" fill="#fff" font-weight="bold">Thread hub</text>
  <text x="95" y="150" text-anchor="middle" font-size="10" fill="#c8e6c9">streaming writer</text>
  <rect x="30" y="176" width="130" height="44" rx="8" fill="#43a047"/>
  <text x="95" y="194" text-anchor="middle" font-size="11" fill="#fff" font-weight="bold">Agent / activity</text>
  <text x="95" y="210" text-anchor="middle" font-size="10" fill="#c8e6c9">terminal status write</text>
  <rect x="30" y="236" width="130" height="44" rx="8" fill="#43a047"/>
  <text x="95" y="254" text-anchor="middle" font-size="11" fill="#fff" font-weight="bold">Routing / queries</text>
  <text x="95" y="270" text-anchor="middle" font-size="10" fill="#c8e6c9">path resolution, warm-up</text>
  <rect x="230" y="100" width="250" height="200" rx="12" fill="#0d47a1" stroke="#1e88e5" stroke-width="2"/>
  <text x="355" y="126" text-anchor="middle" font-size="13" font-weight="bold" fill="#fff">IMeshNodeStreamCache</text>
  <text x="355" y="143" text-anchor="middle" font-size="10" fill="#90caf9">singleton — one per silo</text>
  <rect x="250" y="156" width="210" height="30" rx="6" fill="#1565c0"/>
  <text x="355" y="176" text-anchor="middle" font-size="10" fill="#fff">"acme/Story"  →  shared handle</text>
  <rect x="250" y="192" width="210" height="30" rx="6" fill="#1565c0"/>
  <text x="355" y="212" text-anchor="middle" font-size="10" fill="#fff">"rbuergi/_Thread/chat-1"  →  shared handle</text>
  <rect x="250" y="228" width="210" height="30" rx="6" fill="#1565c0"/>
  <text x="355" y="248" text-anchor="middle" font-size="10" fill="#fff">"Doc/Architecture/…"  →  shared handle</text>
  <text x="355" y="284" text-anchor="middle" font-size="10" fill="#90caf9" font-style="italic">read + write share one upstream per path</text>
  <line x1="160" y1="78" x2="226" y2="140" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#snc-arr)"/>
  <line x1="160" y1="138" x2="226" y2="170" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#snc-arr)"/>
  <line x1="160" y1="198" x2="226" y2="210" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#snc-arr)"/>
  <line x1="160" y1="258" x2="226" y2="246" stroke="#90a4ae" stroke-width="1.5" marker-end="url(#snc-arr)"/>
  <rect x="560" y="120" width="180" height="160" rx="12" fill="#bf360c" stroke="#f57c00" stroke-width="1.5"/>
  <text x="650" y="146" text-anchor="middle" font-size="12" font-weight="bold" fill="#fff">Owning per-node hub</text>
  <text x="650" y="164" text-anchor="middle" font-size="10" fill="#ffcc80">single-threaded actor</text>
  <text x="650" y="192" text-anchor="middle" font-size="10" fill="#ffe0b2">applies RFC 7396</text>
  <text x="650" y="207" text-anchor="middle" font-size="10" fill="#ffe0b2">merge patches in order</text>
  <text x="650" y="230" text-anchor="middle" font-size="10" fill="#ffe0b2">validates · persists</text>
  <text x="650" y="245" text-anchor="middle" font-size="10" fill="#ffe0b2">broadcasts to all silos</text>
  <line x1="480" y1="180" x2="556" y2="180" stroke="#f57c00" stroke-width="2" marker-end="url(#snc-orange)"/>
  <text x="518" y="172" text-anchor="middle" font-size="9" fill="#ffb74d">merge patch</text>
  <line x1="556" y1="215" x2="480" y2="215" stroke="#1e88e5" stroke-width="2" marker-end="url(#snc-blue)"/>
  <text x="518" y="232" text-anchor="middle" font-size="9" fill="#64b5f6">sync echo</text>
  <rect x="30" y="330" width="450" height="74" rx="10" fill="none" stroke="#5c6bc0" stroke-opacity=".6" stroke-width="1.2" stroke-dasharray="6 4"/>
  <text x="50" y="352" font-size="11" font-weight="bold" fill="#5c6bc0" fill-opacity=".85">Silo B — its own cache, same handles, same owner</text>
  <text x="50" y="372" font-size="10" fill="currentColor" fill-opacity=".6">Each silo caches independently; consistency comes from the single</text>
  <text x="50" y="387" font-size="10" fill="currentColor" fill-opacity=".6">owning hub serialising every silo's patches and echoing the result back.</text>
  <line x1="480" y1="360" x2="600" y2="288" stroke="#f57c00" stroke-width="1.5" stroke-dasharray="4 3" marker-end="url(#snc-orange)"/>
</svg>

*Every consumer in a silo shares one handle per path; cross-silo coherence comes from the owning hub serialising all writers and broadcasting the reconciled state.*

---

## Why a cache at all

A node stream is a subscription to the node's **owning hub** (`SubscribeRequest` → initial frame → live patches). If every view, agent, and handler opened its own subscription, a thread with 30 visible messages would cost 30 upstream subscriptions *per reader* — and a write through one private stream would be invisible to readers holding another. Both problems disappear when there is exactly **one** handle per path:

| Property | What it buys you |
|---|---|
| **One upstream subscription per path** | N views of the same node = 1 `SubscribeRequest`, not N. Subscribing is cheap enough to use everywhere — including one-shot reads (`.Where(n => n is not null).Take(1).Timeout(...)` completes *your* subscription; the handle stays alive for everyone else). |
| **Write-read coherence** | Reads (`Subscribe`) and writes (`.Update(...)`) share the same underlying stream, so a write is always observed — in order — by every reader in the silo. |
| **Owner as the single serializer** | Cross-hub writes ship an RFC 7396 JSON-merge patch to the owning hub, whose single-threaded action block applies every silo's patches in order. Concurrent writers touching different fields both land; there is no last-write-wins on the whole node. |

## One cache per silo

The cache is registered as a **singleton on the mesh hub's service provider** — its lifetime *is* the silo's lifetime. Every hub hosted in the silo (grains in Orleans mode, hosted hubs in the monolith) resolves the same instance:

```csharp
var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
// …but you rarely touch it directly — GetMeshNodeStream(path) is the API:
workspace.GetMeshNodeStream(path);   // routes through the cache
```

In a multi-silo cluster each silo holds its own cache with its own handles. That is safe by construction: handles are *mirrors*, and only the **owning hub** (wherever it is activated) mutates authoritative state. A silo's local handle ships patches *to* the owner and receives the reconciled echoes *from* it — so two silos never disagree for longer than one round-trip.

## Reads — upstream under System, subscribers gated individually

There are **two identities on the read path, and they must never be mixed**:

**1. The shared upstream ALWAYS opens under the cache's own infrastructure identity — never a user.** The single `SubscribeRequest` per path is infrastructure: routing, NodeType activation, path-resolution, satellite enumeration and every view read through it, and none of them is attributable to a particular user. So the cache opens that upstream under a **dedicated identity** — `MeshNodeCacheIdentity` (`cache/mesh-node-cache`), applied with `accessService.SwitchAccessContext(...)` — and keeps it alive for the entry's lifetime. It MUST NOT capture the identity of whoever happened to trigger the first read.

**Why a dedicated identity rather than `ImpersonateAsSystem`.** `system-security` is granted `Permission.All` unconditionally; the hydration path needs exactly `Read`. `PermissionEvaluator.GetEffectivePermissions` therefore short-circuits `cache/mesh-node-cache` to **`Permission.Read` and nothing else**, so the bypass is as narrow as the job (`MeshWeaver.Security.Test/MeshNodeCacheIdentityTest` pins that writes under it are denied). `ImpersonateAsHub(meshHub)` is also wrong — it stamps `mesh/{guid}`, a principal no `AccessAssignment` grants, so owners' RLS denies it. (The **synced-query** upstream in the same cache is the one place that does use `ImpersonateAsSystem`: the cache hub is declared `WithPostingIdentity(System)`, and using the Read-only identity there diverged from the hub's posting identity and produced a `sync/<id>` DeliveryFailure storm.)

> 🚨 **A leaked user identity on the upstream wedges the node for everyone.** If an ambient `AccessContext` survives onto the upstream open (or onto a per-path sync hub's `BuildupAction`), RLS evaluates *that* user against the node. If the user lacks `Read`, the read throws `UnauthorizedAccessException` — and because it faults the **shared** stream / sync hub (not just that one subscriber), the hub goes to a **FAILED** state and the node wedges for **everyone, including its legitimate owner**. This is the 2026-06-23 production symptom: a co-active admin's MCP session leaked the admin's identity onto the sync hub for another user's `{user}/_UserActivity/{user}` path; RLS denied the admin, the hub deferred its `SubscribeRequest` >30 s and FAILED, and that user's activity page rendered nothing until a restart. **The fix is the rule above: the upstream / sync-hub `BuildupAction` opens under an explicit infrastructure identity regardless of the ambient context — never whatever happens to be on `AccessService.Context`.**

**2. Each subscriber is gated by ITS OWN `Read`, before the stream is returned.** At the `GetStream` seam the cache evaluates the *current subscriber's* effective permissions on the path locally (`hub.GetEffectivePermissions` → `PermissionEvaluator` scope walk — "who can read the main node can read its satellites"; **no round-trip to the leaf path's own hub**, which is what used to wedge a satellite/cell sub-path that owns no hub) and returns the shared upstream only if the result carries `Read`. A subscriber that lacks `Read` gets an `UnauthorizedAccessException` on **its own** subscription — this denial is per-subscriber and **must not fault the shared upstream**. Per-`(path, user)` results are cached, and an entry is served only while the permission fold's inputs (every `$security-*` query) are unchanged since it was computed — a grant, deny or policy written after it re-evaluates the next read ([Access Control](../AccessControl) → "A cached read verdict follows the fold's inputs"). Hub principals (`sync/`, `mesh/`, `node/`, …) and NodeType-definition paths are **not** users — they fall through to the system upstream rather than being gated (evaluating a hub address yields `Permission.None`, which would otherwise throw a spurious "user 'sync/…' lacks Read").

**3. Writes are validated in the owning hub, not here.** The cache never gates writes. A `.Update(...)` ships a merge patch to the owner, whose `RlsNodeValidator` / `[RequiresPermission(Update)]` pipeline checks the **writer's** `Update` permission on its own single-threaded action block. Read-gating at the cache seam + write-validation at the owner are the two halves of access control on a node stream.

### A pod-hub ADDRESS is answered empty, never routed (#5120)

Two kinds of path can never hold a node, and the cache answers both with an **empty stream** before it gates, caches, routes or opens a breaker: a transient probe's synthetic address ([Transient Node Probes](../TransientNodeProbes)), and a **pod-hub address** — a path whose first segment is one of the mesh's stream-routed address types (`portal/…`, `cache/…`, `mesh/…`, `client/…`, plus module-declared ones such as `import`), decided by `MeshConfiguration.IsPodHubAddress`. That set is the ROUTER's own: `RoutingGrain` sends every such address to the pod that hosts the hub and never to a node grain, so the two cannot disagree about what is a node.

**Why it has to be answered here.** `portal/nodeops-{meshId}` and `cache/{meshId}` carry a workspace but no `MeshNodeReference` reducer, so an upstream `SubscribeRequest` addressed to one reaches `JsonSynchronizationStream.CreateSynchronizationStream` and is refused with a `DataSourceConfigurationException` logged at **Error on the target pod**, while the reader receives a fault. Measured on memex: pod `…-4dpcn` logged `FetchNode UNAVAILABLE for cache/Hj7OStRhsEG9wL7lLfx7Cg` in the same millisecond that pod `…-xs87x` logged the refusal for stream `hm9LIY8mQ0O2lrx70klPIw` — an MCP / API `get` of another pod's cache address, copied out of a log line, which `get` then reported as *"UNKNOWN whether this node exists … retry"*. A pod-hub address is user input with a definite answer; `get` now says `Not found`. The guard logs at Information with the path, so an INTERNAL caller that ever confuses a hub address with a node path stays findable by name rather than being absorbed. Pinned by `APodHubAddressIsNotANodePathTest` (Graph.Test), whose `get` and stream facts fail on the unguarded build with the production shape.

## Writes — a serial queue per path

`handle.Update(fn)` is **cold**: nothing happens until `Subscribe`. On subscribe, the write enters the path's **serial update queue**:

1. Your lambda runs against the **freshest** node state — the previous write's result, whether or not its echo has come back yet (see below).
2. The handle diffs `current` vs `fn(current)` and ships only the JSON-merge patch, **plus the base values it diffed against**.
3. The owner applies it on its action block and broadcasts; your observable completes with the result.

The queue exists because RFC 7396 merges JSON *objects* key-by-key but **replaces arrays wholesale** — two concurrent writers appending to the same `ImmutableList` from the same snapshot would each ship a full-array replacement and the owner would keep only the last one. Serialising per path makes every lambda see its predecessor's result, so list appends compose instead of clobbering. A stuck owner response can't starve the queue: it advances on a bounded signal while the in-flight write keeps waiting for its real terminal.

```csharp
// Three rapid submits — all three message ids land, in order:
hub.SubmitMessage(threadPath, "first");
hub.SubmitMessage(threadPath, "second");
hub.SubmitMessage(threadPath, "third");
```

### 🚨 "Freshest" means the predecessor's RESULT, not the mirror

The queue advances on the **hand-off** — the owner's ack (early or late), a no-op, or a terminal error — and deliberately **never waits for the echo**. So step 1 cannot mean "read the mirror": under load the mirror is still showing the node as it was *before* the write that just released the slot. This page used to say the echo "has already landed", and nothing delivered that.

The distinction is not academic. The base values shipped in step 2 are how the owner detects a stale/reordered cross-hub write: a leaf whose live value has moved past the writer's base is REFUSED (`MeshNodePatchMerge`). A successor that diffed against the un-echoed mirror therefore shipped a base **it had itself superseded one write earlier**, and the owner refused the conflicting leaves of a write that nothing was concurrent with — while the write's *other* leaves applied and the whole thing still acked `Success`. Issues #2305 / #2291: an agent response cell that reached `Status = Completed` with `Summary` holding the answer and `Text` still reading `"Generating response..."`, because only `Text` conflicted. Generalised: a streaming cell's text froze at the first chunk that landed, for as long as the echo lagged the write rate.

So the queue **hands each write the node the owner acknowledged taking from its predecessor**, and the write diffs against that. The moment the mirror carries anything newer — the echo, or a genuinely different writer's commit, since the owner mints `Version + 1` on every applied change — the mirror wins again and real cross-mirror conflicts are detected exactly as before. The hand-forward is one-shot (it can inform only the next write), and a `Conflict` re-attempt still re-reads the owner's state. `[UpdateRemote] SELF_REBASE` in the debug log is a write saying it took this path.

🚨 **Acknowledged, not merely computed.** A base taken from the *optimistic* snapshot — a write whose owner ack never arrived — is self-perpetuating, because a write that did not land mints no version and so nothing ever corrects it: a caller that retries the same write then diffs against its own unlanded value, computes an **empty** patch, and skips the write **silently, forever**. `TwoSiloRecycleConvergenceTest` catches exactly that (the post-recycle write retried past a disposing owner and the store never advanced). So a rejected or retried write publishes nothing and its successor reads the mirror — the pre-existing behaviour, which is the correct direction to degrade in.

### 🚨 The queue slot is released by the HAND-OFF, never by the optimistic emit (#2346)

The paragraph above is the *whole* rule only if the successor cannot start before the hand-off is decided — and for a while it could. `UpdateRemote` bounds its wait for the owner's `PatchDataResponse` at `UpdateResponseWaitBound` (~2 s) and then emits the optimistic snapshot so the caller is never stalled; that emission was also what released the queue slot. On a busy owner — a loaded CI runner, a grain still activating, a per-node hub mid-round — the ack simply does not arrive inside that window, so the successor started with **no hand-off at all** and fell straight back to the un-echoed mirror. The fix above therefore worked exactly when it was not needed and did nothing when it was, and the `Status = Completed` / `Text = "Generating response..."` cell came back on a tree that already contained it (#2346, `OrleansAutoExecuteTest`).

Two things follow, and both are now true:

- **A LATE ack publishes just like an early one.** It is the same owner ack; arriving after the caller's optimistic emit changes nothing about what the owner took. It is dispatched through `LatePatchResponseRegistry`, which was already armed for the late-NACK re-enqueue.
- **The slot is released by the hand-off, not by the caller's terminal.** `onLocalState` takes `MeshNode?`: a node publishes a base *and* releases the slot; `null` releases it with nothing to publish (a re-enqueued attempt, a terminal late NACK — verdicts that will never produce a base, and which must not make the successor sit out `QueueAdvanceBound`). An `Overwrite` asserts the whole node and leaves no base, so its own terminal is its hand-off.

The queue slot and the caller's terminal are **independent signals**, and that independence is load-bearing twice: it is what let #2346 fix the successor's base without touching the caller, and it is what let #2661 (below) fix the caller without stalling the successor.

`QueueAdvanceBound` remains the backstop for an owner that never answers at all. Taking it is a real loss of the invariant, so it is no longer silent: `[UpdateQueue] ADVANCE_WITHOUT_HANDOFF` says the successor is about to diff against a mirror that may not carry its predecessor, and the owner's `[MergeGuard]` warning is what you will see if a leaf is then refused.

### 🚨 An earlier save never replaces a later one, and "nothing to change" waits for the save it relies on (#9206)

After `QueueAdvanceBound` the next write starts although the previous one has no answer. The previous one can then still **fail**, or be **repeated** because its owner went away. Both used to break the later write, without an error:

- **The repeat ran the caller's update again**, on state that already held the later write, and put the earlier value back. Now a write that a later one of the same queue has overtaken is repeated exactly as it was first sent, with the version it was based on (`PatchDataRequest.RepeatOfVersion`). The owner applies it only while the node is still at that version. If the node already holds the change, the write is a success. Otherwise it ends with `Conflict` and the text of `MeshNodeError.SaveNotRepeated`, and the caller decides again. The version decides, not the value: a field changed and changed back looks untouched. A write nobody has overtaken is repeated as before.
- **A write that ADDS something says so with `UpdateAtomic`**: a message appended to a list, a report under its own key, a count raised by one. It is run again on the node as it stands, also when a later write has overtaken it, so the addition and the later write are both kept. It lands whole or not at all. Give an entry its id before the call and add it only when it is missing, so a second run changes nothing. If it also SETS a value, such as a status or the time of the last message, compare first: run again, it must leave a later value in place. An `Update` stays what a setter needs: overtaken, it ends with `Conflict`.
- **Which version that is.** The one the owner gave to the state the write was computed on. A base read from the mirror carries it. A base handed over by the previous write carries the number *that* write started from, one behind the owner's, so the owner's number is handed over with it. Creation counts as 1, and an owner loaded from the store goes on from the stored number.
- **Writes that lost their owner together are repeated in their order**: a repeat first waits, bounded, for the outcome of the earlier writes. If one of them failed, its state may be gone and its number given out again, so an overtaken repeat then succeeds only if the node already holds the change.
- **A write that found its change already in place was answered at once**, while the save that had put it there was still on its way to the store. Now that answer waits for the earlier writes of the queue and for the node's running storage write. If those fail, the write decides again on the owner's state, without the one that failed; when there is still nothing to change, the owner confirms it and the write is a success. At the owner, a patch that changes nothing waits for the running storage write too. The waiting ends 31 s after the caller asked (at least 5 s, for a write that spent that time in the queue), with an error that says the save is not confirmed. The queue slot is not held meanwhile, so saves that wait for each other end.
- **A conflict retry keeps its turn** instead of going to the end of the queue, and is not run once a later write has started.

**Update the modules before the platform, or together with it.** A module built before this rule may still add with a plain `Update`. On a platform with this rule, such an addition ends with an error when a later write has overtaken it, instead of being repeated: the caller gets the `Conflict`, and the log a warning. `UpdateAtomic` itself works on older platforms too.

What this does **not** cover:

- A write on the owning hub itself (`GetMeshNodeStream()` without a path) does not use this queue. It runs once, in the owner's turn, and is never repeated, so it keeps its order; but it is answered when it is applied, not when it is stored. An `Overwrite` takes its turn in the queue and counts as a later write, and is never repeated either; it too is answered before it is stored.
- "The node already holds the change" compares every field. When a counter in the patch has moved on since, a write whose text is in place still ends with the error.
- A repeat that adds an entry without an id the update looks for adds it a second time when the first one is already there. That happens when the owner's own save stored it while the write itself was still unanswered. With a plain `Update` it also happens when the owner kept the entry and refused only another field of the same write, such as a count.
- An `UpdateAtomic` whose fields other processes keep changing ends with `Conflict` after two more attempts, and nothing of it is stored; a plain `Update` would have left the fields that did not conflict.
- Two writers in different processes have no order between them; the repeat of one is still decided on the state it finds.
- A write that changes nothing in a process that does not own the node knows only the unanswered writes of its own queue, not another process's running storage write.
- The owner answers a write as applied after 10 s although its storage write still runs (`FLUSH_OUTLIVED_BOUND`). If the store then refuses it, or the process ends first, that writer has already been told "saved". Until something is stored, the node's next save goes to the store again.
- While two storage writes of one node overlap, only the older one is known as running.

Pinned by `ASaveQueuedBehindASlowSaveTest`.

### 🚨 "Saved" means the owner COMMITTED — a bound expiring is not a verdict (#2661)

The optimistic emit above was not only the wrong base for the successor. It was also the **caller's success terminal**, and that made the write path fail **open**: `UpdateRemote` waited `UpdateResponseWaitBound` (~2 s) for the owner's `PatchDataResponse`, and on expiry emitted the locally-computed snapshot and **completed the caller as a success**. A bound elapsing says nothing about whether the owner took the patch.

The refusal case is the one that hurt. An RLS denial is **not** a `PatchDataResponse` — `AccessControlPipeline` posts a `DeliveryFailure{ErrorType.Unauthorized}` correlated to the patch — and `LatePatchResponseRegistry` watched only `PatchDataResponse`. So a denial that lost the race against that bound reached **nothing at all**: the caller's `Observe` callback was already gone, `MessageHub.HandleCallbacks` logged *"No subject found for response message"* and marked the delivery processed, and the caller kept "saved" for a write the owner had refused. The data was safe (the owner denied; the node was unchanged) — the *report* was wrong, which is the silent-failure shape: a UI renders the optimistic value and a workflow proceeds on a write that never landed.

The rule now matches what `add` and `delete` have always done. Those issue a `DataChangeRequest` and answer `Committed`-or-fail off the real verdict; `update` ships a `PatchDataRequest` instead — a cross-hub writer holds only a **mirror**, so its own workspace's `RequestChange` would commit into the mirror and the owner would never see the write — but the owner's ack is if anything **stronger** than `Committed`: it is posted off an identity-gated post-commit emission plus `IPostCommitFlush`'s durable flush. So:

- **The caller's terminal is the owner's verdict, wherever it arrives.** Expiry of `UpdateResponseWaitBound` emits nothing and completes nothing; it only hands the wait from the pending `hub.Observe` callback (whose lifetime is bounded by the hub's quiescing budget) to `LatePatchResponseRegistry`. A **late ack** completes the caller as a success; a **late NACK** faults it, or chains the re-enqueued attempt's verdict to it.
- **`LatePatchResponseRegistry` now watches `DeliveryFailure` too** (`DispatchFailure`, dispatched by a second handler on the cache hub). A late `Unauthorized` faults the caller with the same `UnauthorizedAccessException` the early-denial arm raises.
- **Silence past `LateResponseWatchBound` (30 s) faults, it does not succeed.** That window is built to dominate every owner-side terminal path — the identity-gated ack watcher's 20 s, the 10 s post-commit flush, and the disposal NACK — so a write still unanswered there has not merely found a busy owner; the owner produced no terminal at all. `[UpdateRemote] VERDICT_TIMEOUT` names it, and the error says the patch was posted and may still apply but is **not confirmed**. Completing optimistically here would be the same fail-open, one bound later.

**The cost, stated plainly:** a write to a *busy* owner now waits for that owner's queue to drain to the patch, instead of being told "saved" at ~2 s. That is deliberate — the alternative is reporting outcomes we have not got. Nothing on the successor side got slower: the queue slot is still released by the hand-off, exactly as the section above describes.

## Big strings ship as a SPLICE, not as the whole value

Step 2 above — "ships only the JSON-merge patch" — is per *leaf*, and a changed leaf normally travels
whole. For a field that **grows one chunk at a time** that is quadratic: an agent response cell
re-sent its entire text on every `Sample(100 ms)` tick, and `ExtractBaseValues` re-sent the entire
*previous* text alongside it, so one reply cost `O(ticks × final length)` — **3.8 MB measured for a
20 kB answer**, all of it Large-Object-Heap traffic on the writer and the owner both.

So a changed **string** leaf at least `PatchStringSplice.MinSpliceLength` (1 kB) long, whose change
is smaller than the value, is encoded as a splice instead:

| where | shape |
|---|---|
| in the patch | `{ "$sd": [start, removedLength, "inserted"] }` |
| in `BaseValues`, same leaf | `{ "$sdb": [baseLength, "fingerprint"] }` |

Both halves matter. Splicing only the patch would still leave the base half re-shipping the previous
value every tick, and the round would stay `O(ticks × length)`.

**The owner applies a splice only when it can prove the offsets still address the right characters.**
The fingerprint (length + truncated SHA-256) is compared against the owner's live text:

- **match** → the owner's text *is* the text the writer diffed against, so applying the splice yields
  byte-for-byte the string a whole-value patch would have written. This is the normal path.
- **mismatch** → the owner moved on since the writer's base. The leaf is **refused**: the owner keeps
  its newer value and NACKs `Conflict`, which re-runs the writer's update lambda against the fresh
  state and re-diffs — the same self-healing route a refused scalar takes.

That refusal is the deliberate half of the trade. A splice is never applied at an offset the
fingerprint did not vouch for, so two mirrors splicing the same string concurrently cannot interleave
into corrupted text; the loser re-diffs instead. The cost is that a *disjoint* concurrent edit to a
big string, which the full-value three-way merge would have rebased and landed, now costs a round
trip. For every field this applies to — streaming cells, markdown bodies, prerendered html — that is
a trade of a rare extra round trip against a constant, per-tick, per-viewer megabyte.

Below 1 kB, and for arrays and scalars, nothing changes: the whole value and the whole base still
travel, and `MeshNodePatchMerge` resolves them exactly as before (arrays in particular *need* their
full base — `MergeArray` consumes it to tell a writer's removal from an element the owner dropped).

**Rolling deploys.** The marker lives *inside* the patch, so during the minute or two a rollout has
old and new pods coexisting, a new writer can send a splice to a per-node hub still running the old
image. That owner does not decode `$sd`, merges the marker object into a string-typed field, and the
merged node then **fails to deserialize** — the write is NACKed `Deserialization` and never commits.
Loud and non-destructive, and it self-heals: the mirror never advanced, so the next splice is
computed against the same base and lands the whole missing span once the owner is upgraded.

That failure mode is deliberate. The obvious alternative — carrying splices in a new sibling property
the old owner would simply ignore — degrades instead into an owner that **acks a write it only
partly applied**, which is the acked-write-loss class of [#648](https://github.com/Systemorph/MeshWeaver/issues/648).
A visibly stalled field beats a silently lost one.

## Idle release — quiet paths give their upstream back

A read entry does **not** live for the process lifetime. Like the write-side serial
queues (10-minute sliding expiration), the read cache runs an **idle sweep**: an entry
whose shared stream has had **no live subscriber and no read/write hit for the idle
window** (default 10 minutes; `MeshNodeStreamCacheOptions`) is released — its upstream
`SubscribeRequest` is closed (the owner-side mirror unsubscribes and the 45s sync-stream
heartbeat dies) and the entry is dropped. The **next read transparently re-creates it**,
exactly like a write after write-queue eviction — invisible to callers.

Two hard guarantees:

- **A stream with a live subscriber is never released.** Every subscription registers on
  the entry's refcount; the sweep's evict decision is atomic against subscriber
  attach/detach, and the idle clock restarts at the *last unsubscribe*.
- **The sweep only ever closes.** It never re-subscribes anything (the 2026-06-08 rule);
  re-opening is always driven by the next natural read.

Without this, every path ever read — GUI navigation, per-URL path resolution, routing,
NodeType activation, MCP get/search, synced-query grain warming — leaked a
permanently-connected upstream stream (~1,650 live streams / 37 heartbeats-per-second
measured on a long-lived portal).

### A warm mirror is a KEEP-ALIVE, so "final" must be an event, not a wait

The ten-minute window is a *heuristic about the future*: a path touched just now is
probably about to be touched again. For a node with a **terminal lifecycle** that
heuristic is provably false, and waiting it out is not merely wasteful — it is
self-defeating. The mirror posts a `HeartBeatEvent` to its owner every 45 s
(`SyncStreamOptions.HeartbeatInterval`) *expressly to keep that hub alive*, and that
message re-arms every idle clock the platform has: the cache's own window, an Orleans
grain's collection age, `KernelContainer.DisposeOnTimeout`. So a finished activity does
not sit waiting to be reclaimed — it **prevents its own reclamation**, and it takes the
owning node hub and the `sync/` sub-hubs on both sides with it
([#1324](https://github.com/Systemorph/MeshWeaver/issues/1324)).

`IMeshNodeStreamCache.ReleaseIfUnwatched(path)` is the event-driven counterpart: the same
detach → claim → tear-down protocol as the sweep, and the same **atomic zero-subscriber
guard**, but with the wait replaced by proof from the caller. Its one caller today is
`ActivityLogAppender.Append`, which releases the path in the same write that reports a
status where `ActivityStatus.IsTerminal()` holds — an activity in that state is never
written again, by definition. A reader still watching the finished activity wins the race
and keeps its mirror; the release simply declines and the sweep remains the backstop.

🚨 It is **not** a shorter timer, and must not become one. Nothing about the idle window
changes; what changed is that a caller who *knows* the answer no longer has to wait for
the heuristic to guess it. Measured on `NodeTypeRecompileAlcLeakTest`: 6.5 → 5.0 retained
hubs per compile activity, with the `cache/`-side mirror hubs going 3 → 0.

### Once the mirror is released, the retention is BOUNDED — and the ceiling is 15 minutes

Releasing the mirror does not itself reclaim the activity's own node hub; it removes the
thing that was **stopping** the reclaim. What finishes the job is already there, in the
monolith as well as on Orleans: an **Activity** node hub is one of the few hub kinds that
carries an idle reaper of its own —

```
ActivityNodeType.CreateMeshNode        HubConfiguration = … .AddKernelSubHubHandlers()
  → KernelHubConfigurationExtensions   ParentHub.GetService<IKernelHubConfigurator>()
  → KernelContainer.ConfigureSubHub    .WithInitialization(hub => DisposeOnTimeout(hub))
  → KernelContainer.DisposeOnTimeout   one-shot Timer, KernelHubOptions.IdleDisconnectTimeout
```

registered by `KernelNodeType.AddKernel()`, which `AddGraph()` includes. The timer is
**one-shot and re-armed by every inbound message**, which is exactly why the 45 s heartbeat
above kept it at bay forever — and why, with the terminal release in place, nothing re-arms
it and the hub disposes one window later, taking its `sync/` sub-hubs with it.

So the per-compile `_Activity/compile-<ts>` residual that `NodeTypeRecompileAlcLeakTest`
counts is a **transient with a 15-minute ceiling, not a leak** — that test simply runs for
seconds and cannot watch it expire. Measured unscaled, at production timer values, with the
real 45 s heartbeat present:

| t | per-compile activity hubs | mesh total hubs |
|---:|---:|---:|
| 0 – 885 s | 15 | 51 → 47 |
| 900 s | 5 | 37 |
| **915 s** | **0** | **32** |

13 hubs reclaimed in **915 s = 15.25 min** — one idle window plus the 15 s poll granularity.
(The mesh total's earlier 51 → 47 step near t+660s is the cache's own 10-minute idle sweep,
a different reaper doing a different job.) `CompileActivityHubRetentionTest` is the
CI-affordable guard on the same property, and it measures it directly: the activity hubs
disappear after **exactly one idle window**, with nothing re-arming the timer.

🚨 That test compresses the window **and the heartbeat together**, at production's 1:20
ratio, and the pairing is load-bearing. Shortening only the window would put the 45 s
heartbeat *outside* it: the timer would fire between two heartbeats, the test would pass,
and production — where 45 s sits far inside 15 min — would still reclaim nothing. A guard
that can only pass is not a guard.

🚨 **Do not shorten `IdleDisconnectTimeout` to make a memory figure look better.** The whole
lesson of this section is that the clocks were correct and something was resetting them; a
shorter window would have hidden that defect rather than cured it.

🚨 **Idle means no inbound message AND nothing in flight** (#4422). A running script delivers no
message to the hub that hosts its kernel: it executes on the hosted `kernelExec/…` child, and its
progress lines leave as outgoing writes. Re-armed only by inbound messages, the window therefore
disposed a hub under a script still working 15 minutes after its last input, silently. That is how an
approved OperationRequest died on memex on 2026-09-15. `KernelContainer.IdleState` now holds each
forwarded `SubmitCodeRequest` as a **claim**, taken before the executor is set up and released on the
response, an error or a teardown. On the tick it keeps the hub while any claim is still being set up
or sits on a live executor, and re-arms. A released claim restarts the window, so the reclamation
above is unchanged, one window after the last run. The claims and the close decision are one
immutable snapshot swapped atomically, so a claim and a close are always ordered.
`KernelIdleDisconnectWhileRunningTest` steps through the production window on an injected clock
(`KernelHubOptions.TimeProvider`).

### The idle sweep is not the only reaper — an evicted upstream dies with its last holder

The idle sweep answers *"this path went quiet"*. It cannot answer *"this write is finished
with its mirror"*, and that is the case a busy path is always in: `Workspace.EvictForPath`
retired a path's upstream on **every** change event — including the echo of the writer's own
write — so the next writer diffed against the owner's authoritative state rather than a stale
snapshot. (Since [#1174](https://github.com/Systemorph/MeshWeaver/issues/1174) a versioned
`Updated` keeps the upstream and holds the next writer to the version it announced instead; only a
delete, a recreate and a version-less recycle broadcast still retire it — see
[Live Mirrors and the Change Feed](../LiveMirrorsAndTheChangeFeed).) That eviction is load-bearing; parking the retired stream until the idle sweep
happened to notice was not, and a continuously-written path never meets the sweep's
"zero subscribers **and** ten minutes untouched" condition
([#1324](https://github.com/Systemorph/MeshWeaver/issues/1324)).

Reference counting the stream's Rx subscribers cannot decide it either: the reduce chain
`JsonSynchronizationStream.CreateExternalClient` builds subscribes to the stream **itself**, so
a retired mirror sits at 2–3 subscribers forever and a "dispose at zero" rule never fires.

So holders **declare** themselves. Anything keeping a remote stream past the call that resolved
it takes a lease from `Workspace.AcquireRemoteStreamUnchecked` and disposes it when done:

| holder | lease lifetime |
|---|---|
| this cache's per-entry hydration (`CreateEntry` → `handle.Subscribe`) | the entry's whole life — it *is* the path's one live mirror |
| a cross-hub write (`MeshNodeStreamHandle.UpdateRemote` / `WriteViaSyncStream`) | the write's `Observable.Create` subscription |
| a reduce callback that hands the stream on (`MeshDataSource`, `SyncedQueryDataSourceExtensions`) | **none** — undeclared, so it keeps the conservative parking |

An **evicted** stream with no remaining declared holder is disposed at once — `UnsubscribeRequest`
reaches the owner, and both the client and owner `sync/` hubs die. A stream nobody leased is never
touched by this and is still reclaimed by the idle release above or at workspace disposal. Steady
state on a hot path is therefore ONE live mirror, not one per write.

## The storm breaker — absent nodes can't melt the silo

A read whose owner answers *NotFound* is cached as a **negative entry** with exponential backoff (2 s doubling up to 5 min). While the window is open, re-subscribing to that path replays the cached failure instead of re-opening an upstream subscription — so a loop that keeps re-reading an absent node cannot hammer the routing layer. The entry simply **expires** (the next natural read re-probes once; a successful read clears it immediately) — there is no timer that re-subscribes on its own.

The primary rule still stands: **optional / maybe-absent nodes are read via a query** (empty result on absence), never by pointing an exact-path stream at them. The breaker is the backstop, not the pattern.

A failure that is *not* a genuine missing node — a transient reactivation miss, a request timeout, a lost database connection, or anything else the classifier does not recognise — is recorded in the **transient breaker** instead. Its first `TransientGraceFailures` (3) faults open no window at all (the just-idle-page case keeps its instant re-probe); beyond the grace, re-probes back off 1 s doubling to a 60 s cap. Every fault lands in exactly one of the two breakers — there is no un-broker'd bucket where a fault can repeat unbounded.

### An invalidation is authoritative over a miss that was already in flight

The breaker's failure state is **invalidated by the change feed**: a published change for a path — a
post-commit write, or the `Updated` broadcast `MeshOperations.RecycleCore` publishes — reaches
`OnMeshChange` → `ResetFailureState`, which drops the negative entry and evicts a faulted read entry.
That much always worked. What did not was the **ordering** (#3954):

1. A read — or a queued write — at `P` probes the owner, which answers `NotFound`.
2. `CreateNode(P)` commits and publishes `Created`; the reset drops a negative entry that is *not
   there yet*, so it clears nothing.
3. The `NotFound` from step 1 lands and records a negative **for a path that now exists**.
4. Reads fast-fail `Not found` and writes are suppressed — the breaker gates both — until the
   backoff elapses or *another* change event for `P` arrives.

Step 4 is why the production symptom read as *"only `recycle` fixes it"*: a recycle publishes exactly
such an event. On memex at 05:40Z the `create` succeeded and `search` returned the new row while `get`
kept answering `Not found`, produced from cache without ever reaching the owner.

The fix is the mechanism `PathResolutionService` already uses for the identical fill-after-invalidate
race (`_pendingFills` / `ClaimStillHeld`) — **not** a shorter window, a sweeper, a timer or a retry.
The invalidation already happened at the right time; it simply was not authoritative.

**A probe claims the path before it opens its owner round-trip.** `BeginNegativeProbe` is called by
`CreateEntry` (reads) and by the update queue's dispatch (writes). `_negativeClaims` holds **one
current claim per path**: a new probe *replaces* the previous claim and invalidates it, carrying the
old `FailCount` forward as `PriorFailCount` so a natural re-probe keeps the established exponential
backoff instead of restarting at the 2 s base.

**A negative entry belongs to a generation.** `NegativeEntry` carries the `Claim` it was recorded
under, and every consumer — `GetStreamRaw`'s fast-fail, `UpdateRaw`'s write-side fast-fail and
`IsStormWindowOpen` — checks `IsCurrentNegative` and evicts an entry whose claim is no longer current.
So even an entry that is briefly published by a losing probe can never fast-fail a caller.

**Admission is a compare-and-swap loop.** `TryRecordNegative` validates the claim, builds the entry,
validates again, publishes pair-exact (`TryAdd` / `TryUpdate` against the exact expected pair), and
re-validates once more — retracting pair-exact if an invalidation landed in between. That closes both
interleavings: an invalidation that runs before the write is caught by the checks, and one that runs
between the check and the write swept an empty slot, so the retraction is what stops the entry
outliving it. The symmetric rule holds for clearing: `TryRemoveNegativeGeneration` removes only the
entry belonging to the generation just invalidated, so a path-wide clear can never erase a *newer*
probe's genuine miss or its grown backoff.

**Claims are not a second permanent path cache.** A successful or transient probe completes its claim;
a pending probe torn down before any terminal releases it; only a genuine miss retains one, and then
just for the lifetime of the negative entry it recorded. Cardinality is therefore in-flight probes
plus `_negative`, never one per path ever read. Disposal invalidates and clears the registry with the
rest of the breaker state.

**Consequently `recycle` is no longer load-bearing for this symptom.** It still does what it always
did — publish an `Updated` for the path, which resets the failure state, and that remains the cure for
a genuinely failed era (the 2026-07-19 compile-error wedge). It is now a redundant second cure rather
than the only escape from a window the create should already have closed.

Pinned from both sides: `NegativeCacheInvalidationRaceTest` (MeshWeaver.Hosting.Test) holds one probe
open across the invalidation with a substituted gated owner and covers the CAS interleavings and claim
lifetime; `StaleNegativeAfterARealCreateTest` (MeshWeaver.Graph.Test) drives the same race through the
ordinary pipeline — a real `CreateNode`, the real change-feed broadcast, several probes in flight —
and asserts the user-visible half: `get` answers the node and a follow-up write lands, with no recycle.
Both carry the positive controls, because an admission path that refused *every* verdict would pass a
one-directional test while deleting the storm protection this section exists to describe.

### A write is never answered from a READ's miss (#6045, #6046)

The window fast-fails **writes only when a write minted it** (`NegativeEntry.MintedByWrite`). A read's
miss means "absent when I looked"; a write is the caller asserting the node exists — typically right
after a create. On a multi-replica mesh the one event that retracts a read's miss is the create's
change notification, and it reaches *this* process only when the cross-process relay (PostgreSQL
LISTEN) delivers it. Answering the write from the read's verdict therefore failed the first write after
another replica's **acknowledged** create with `No node found at '…'` for exactly as long as that
notification was late. Now a write past a read-minted window evicts the read's faulted entry
(`EvictFaultedEntry`) and re-asks the owner once. The storm bound is unchanged: a write that still
meets a missing node mints its own window, and that one fast-fails every later write as before.

The routing half of the same defect lived in `PathResolutionService`: it caches every non-null
resolution, and an *ancestor-plus-remainder* resolution — which the router turns into `No node found at
'X/Item'. Closest ancestor is 'X' (remainder='Item')` — is non-null. For a route-shape caller that entry
is a cached negative, retracted only by the same late notification. A route-shape lookup now treats a
cached remainder as a miss and re-asks the store (one query per route that is about to be refused; a
node that exists stays a dictionary hit). Pinned by `ARoutedWriteRightAfterItsCreateTest`
(MeshWeaver.FaultInjection.Test, two silos, relay held) — see
[Fault-Injection Harness](../FaultInjectionHarness).

### A faulted entry is never served twice

Both breakers *suppress* while their window is open. When no window is open, the opposite must hold: the read has to actually re-probe. `GetStreamRaw`'s third guard enforces that — an entry whose hydration terminated with an error is evicted before the read resolves, so `SharedView` opens a fresh upstream.

The eviction (`EvictFaultedEntry`) is the one teardown shared by all **four** triggers that can drop a faulted entry — the storm breaker's window expiry, the transient breaker's, `GetStreamRaw`'s faulted-entry guard, and the change-feed invalidation reset (`ResetFailureState`) — and it must reach **two** layers:

1. the cache's own `Entry`, whose `Replay(1)` holds the terminal error, and
2. the cacheHub **workspace's** remote-stream cache, keyed `(owner, reference, identity)`, which holds the errored `ISynchronizationStream`.

Dropping only (1) re-creates a fresh entry over the same dead stream: no `SubscribeRequest` is posted and the reader gets the *identical exception instance* back. That was #1202 — three probes eleven minutes apart returning the byte-identical request id, a path unreadable for the pod's lifetime, and breakers whose fail counters were frozen at one because no new upstream ever ran the bookkeeping observer again.

The protocol is the idle sweep's: **detach → claim pair-exact → tear down** (a loser re-parks what it detached). Detaching first is what makes disposal safe — a concurrent read builds a new stream with a new `StreamId`, so the `UnsubscribeRequest` for the old one cannot race it. Only a **faulted** entry qualifies; a healthy live entry is never torn down, because a breaker record can outlive the fault that wrote it and severing live subscribers over a stale counter would be a regression.

🚨 The guard lives in `GetStreamRaw`, **never in `GetEntry`** — `GetEntry` is a pin-or-recreate loop, and evicting there spins forever on an entry that faults during creation. Running once per read *call* also bounds the re-probe: only a terminal entry qualifies, so an in-flight probe is shared, giving one new upstream per **fault**, not per read.

### Dropping the entry without the upstream orphans a heartbeat nothing can reach (#3110)

The fourth trigger — the change-feed reset — used to hand-roll its own teardown and dispose only layer (1). That is a second, worse failure than #1202's replay, because **both reclaimers of a warm mirror are keyed on the cache entry**: the idle sweep *iterates* `_streams`, and the event-driven `ReleaseIfUnwatched` (which a terminal activity write fires — see *A warm mirror is a KEEP-ALIVE, so "final" must be an event, not a wait*, above) *looks the path up* in it. Remove the entry and leave the stream attached, and neither can ever reach it again unless that exact path happens to be read once more.

The fault class that matters here is the **transient** one. A `NotFound` disposes the stream's `keepAlive`, so its 45 s `HeartBeatEvent` is already dead — that is what made the old prose ("a terminally errored upstream has already torn down its own keep-alive") look true. An idle-collected grain or a 60 s request timeout is different: the node *exists*, the stream stays live, and the heartbeat keeps firing. Orphan one of those and it heartbeats its owner awake for the process lifetime.

That is exactly what a finished compile activity showed in production: a `HeartBeatEvent` from `cache/…` still routing to `…/_Activity/compile-…` **49 minutes** after it succeeded in about a second — a path nothing reads again, so the accidental self-heal never came, and every compile storm multiplied the set of stale-but-routable activity hubs. The reset now calls `EvictFaultedEntry` like the other three, and `ChangeFeedResetReleasesUpstreamTest` pins it: a control arm releases the same faulted-with-live-upstream state through `ReleaseIfUnwatched` and asserts an upstream really was disposed, so the change-feed arm cannot pass vacuously.

### A forced teardown ENDS its readers — a held read is never left a silent corpse (#5011)

Two teardowns ignore the subscriber count: `Invalidate` (run after a node delete commits) and the cache's own `Dispose`. Both dispose the entry's hydration and its upstream sync stream — and with the upstream goes the stream's heartbeat. Until #5011 neither told the readers still subscribed to the entry: its `Replay(1)` subject was never written again, never completed and never faulted. A reader holding it received no value, no error and no completion, forever, while the thing it held had stopped keeping anything alive.

That is the worst shape for a **process-lifetime holder**. The Hosting package's inbox anchor holds `GetMeshNodeStream` of the fleet watch's owner (`Hosting/PlatformBuilds`) open in every portal process, precisely so the held stream's heartbeat keeps that owner activated. A holder whose entry was torn down this way reads as "holding" while it holds nothing, and it has no terminal on which to log the loss.

So both teardowns now call `Entry.EndReaders(reason)` **after** releasing the hydration and the upstream. A delete ends its readers with a `No node found at '…'` error, the text the missing-node classifiers already match; a disposal ends them with an `ObjectDisposedException`. The storm-breaker bookkeeping observer belongs to the hydration composite, which is disposed first, so these terminals are never recorded as a negative or transient failure for the path. The idle sweep is unaffected, because it only releases an entry with zero subscribers. The faulted-entry evictions are unaffected too: their readers have already received the fault.

Two more rules keep the terminal from leaking:

- **Each reader gets the terminal in isolation.** The subject fans an error out by calling each observer in turn. A reader that throws from `OnError` (one subscribed without an error handler rethrows) used to abort that loop, and every reader after it became a corpse again. `SharedView` now delivers the terminal to each reader inside its own guard and logs the one that threw.
- **Read admission closes with the cache.** After `Dispose`, `GetEntry` refuses new reads with the same `ObjectDisposedException`. It also retires an entry whose factory was already running when `Dispose` began, so an entry created during teardown is never dropped by `_streams.Clear()` with its readers left unended.

Pinned by `AHeldReadIsToldWhenItsEntryIsTornDownTest`. On the shipped shape, both teardown arms waited out their budget with nothing emitted. The throwing-reader arm fails the same way once the isolation is removed.

**What #5011 does NOT owe to this.** `AKilledOwnerSiloIsReactivatedByItsHoldersTest` (Orleans, two silos) measures the case the issue's leading hypothesis named. The owner lives on silo B, silo A holds its stream open with no other traffic, and B is killed (`KillSiloAsync`). The held stream's heartbeat re-activates the owner on A within about a second. Its negative control confirms that the heartbeat is the mechanism: push the heartbeat past the budget and the owner stays dark for the full 45 s. Two limits apply. `KillSiloAsync` still writes `Stopping`/`Dead` to the membership table (Orleans' `MembershipAgent` does so on an ungraceful stop), so the test cannot show a SIGSEGV'd silo that leaves its row `Active` for the survivors to vote out. And it says nothing about a cluster where too few live silos remain to cast the death votes.

### A long-lived editor on a leaving process COMPLETES rather than faults (#5958)

The disposal terminal reaches every reader that is still open, including a node editor in a Blazor
circuit on a pod being replaced. memex-cloud logged `MeshNodeEditorView: Error streaming node at
path …` with this `ObjectDisposedException` five times. Each sighting was on a different pod, and
each fell inside a Roll or Restart of that instance (`Ops/Actions` on the control instance: the
ci-9701 and ci-9758 rolls and three self-update restarts). The cache is disposed with the mesh at
the end of host shutdown, so the editor was not reading a cache that someone had thrown away. Its
process was leaving.

`MeshNodeEditor` now tells the two cases apart with the framework's own predicate. If the fault
carries an `ObjectDisposedException` and the editor's hub `IsLeaving()` (the hub is shutting down,
or `IHostApplicationLifetime.ApplicationStopping` has fired), the editor's stream completes.
Otherwise it errors as before. A disposed cache under a live process is still a defect and still
surfaces as one. Pinned by `ANodeEditorOpenAcrossProcessShutdownTest`. Its leaving arm fails with
the production exception when the classification is removed, and its negative control disposes the
cache under a process that is not leaving and requires the error.

### A hub-owned read ends with its hub, before the cache is torn down (#6078)

The editor rule above classifies the terminal at one consumer. The cause is the teardown order, and
it is fixed there. Long-lived readers on `Hosting/PlatformBuilds` (the PR sweep's review-slot watcher
and the fleet coordinator's ledger wakes) received the same disposal terminal on the outgoing pod of
four rolls. Their hub and the cache's hub are both hosted by the mesh, and the mesh disposed its
hosted hubs as one wave, so the cache hub's ShutDown raced the readers' own.

The cache hub is now declared `WithTeardownAfterSiblings()` (see
[Hub Disposal Model](../HubDisposalModel)). The mesh disposes every other hosted hub first, waits for
them to finish, and then disposes the cache hub. A read that a hub registered for disposal is
released by that hub's ShutDown while the cache is still alive. A read that no hub owns is still
ended with the `ObjectDisposedException`, and so is a read issued after the cache is gone.

### A partition teardown hands its query readers ON — it does not end them (#7719, #7720)

The synced-query side has a third forced teardown: `InvalidatePartition`, run by every partition
teardown (a package uninstall included), drops and releases each query anchored to the partition —
`$security-access:{partition}` and `$security-policy:{partition}` among them. Until #7719 the chain
it released was the very observable `GetQuery` had handed out, so every reader still on it was ended
by `AutoConnectOwnedBy` with `ObjectDisposedException` — *"the owner is disposed"* — although the
cache was alive. That covered both the readers attached at that moment and any reader subscribing
later through a reference composed earlier: the permission fold resolves its queries when it is
composed, not when it is subscribed.

Measured on a production portal: a viewer confirmed the uninstall of the package whose partition
they had open. The `[PartitionTeardown]` line came first, and within one second three things
failed on the same pod. The page's render failed with that exception naming
`$security-access:{partition}`. A one-shot Read check answered *undetermined, refused*. The page's
standing read follow treats a faulted verdict as a refusal (`AdmitEachRevision`), so it ended the
layout stream with *"Access denied … lacks Read permission"* on every area element. #7720 is that
last symptom, and it has the same root as #7719.

So `GetQuery` now hands out a **handle** (`QueryChain.Handle` / `FollowQuery`), never the chain.
The handle resolves the registry's CURRENT chain for its (id, query set) on every subscription. When
`EvictQueryId` **supersedes** a chain, the handle moves its attached readers to a fresh chain,
synchronously and *before* the old chain's connection is released, so the release terminal reaches
nobody. A reader therefore sees the partition's state after the teardown, which is the honest
answer, instead of a disposal that never happened. The generations are a lazily enumerated
`Concat`, so a reader that crosses several teardowns does not nest a subscription per crossing.

What did NOT change: a chain that **faulted** still delivers its real error to the readers attached
to it (#1316). A chain dropped as **unanswered** (#4557) keeps its live readers, because it is not
released. The cache's own **disposal** still ends every reader with `ObjectDisposedException`
(#5135), because a disposed cache has no next chain. And a still-registered entry is shared by every
caller, never duplicated. Pinned by `PartitionTeardownHandsQueryReadersOnTest`. On the pre-fix code
the attached reader and the live permission fold both fail with the production exception. The test
also asserts that a late subscriber through an old handle gets a value. The shared-entry arm is the
negative control.

## A delete tombstone is superseded at the recreate's commit — before `Created` is published

The one read failure a reader is *designed not to retry* is the delete tombstone's verdict: `No node found at '…' — the node was deleted, so this address will not reactivate`. A hub that is going down because its node was **deleted** NACKs an abandoned delivery with that authoritative `NotFound` (instead of the transient `ShuttingDown` a recycling hub answers), and the classifier here turns it into a definitive absence — the stream terminates, the negative entry is recorded, and by contract the caller stops. The verdict is read off `RecentlyDeletedRegistry` (`IAddressTombstones`), which the **delete marks synchronously** before its response returns.

**The recreate must supersede that tombstone with the same discipline — synchronously, at the durable write, before `Created` is published (#3008).** Until it did, the only clear ran inside a *live per-node hub's* change handler: asynchronous, incidental (it needed a hub to be alive for the path at that instant — the delete had just disposed it), and conditional (a same-version recreate was skipped as a self-write echo). So after `Deleted` **and** `Created` had both been observed on the change feed, a fresh subscriber whose `SubscribeRequest` was routed to the still-disposing old hub — the hub stays resolvable until its `ShutDown` phase, potentially seconds after `DisposeHostedHubs` under load — was told, authoritatively, that a node which provably existed again would never come back.

The seam is the outermost storage decorator (`SubtreeDeletionGuardStorageAdapter`), because **every durable write crosses it**: on the write's post-commit emission it calls `RecentlyDeletedRegistry.Supersede(path, version)`, and `StorageAdapterChangeFeedExtensions` composes the `IMeshChangeFeed` publish *downstream* of that emission — so by construction `Created` never reaches a subscriber while the tombstone still reads live. Two rules keep it correct:

- **Supersede, never erase.** A superseded tombstone answers `IsDeleted` / `IsRecentlyDeleted` with `false` (the address is not gone for good; a save there is not a resurrection), but the delete stays on record for the TTL *with the version the recreate landed at*. `MeshNodeTypeSource`'s version floor recognises the recreate's rewind to `Version = 1` through `IsRecreatedAt(path, version)` — a hub whose routing-supplied own-node stream delivers the recreate *after* the commit would otherwise drop it as a stale replay.
- **Only a commit supersedes.** The `null` write sentinel (no adapter owns the path), a `WriteIfVersion` that answers `false`, and a refused write under an active subtree deletion write nothing and leave the tombstone live.

Pinned by `TombstoneSupersededBeforeCreatedTest` (the ordering, hub-free and deterministic) and `RecreateSupersedesTombstoneTest` (the end-to-end shape on a Monolith mesh).

## A recreate invalidates every "not found" still on its way

"Before `Created` is published" is not early enough on its own. Two verdicts about the **deleted** node could still reach a reader that asked **after** the node was created again. Both were seen as `InboxOpenApprovalsTest.APreferencesNodeDeletedAndRecreated_NeverEndsTheFeed` timing out: the inbox's existence listing reported the recreated preferences node, the inbox opened the node's stream, and it was told the node would never come back.

**1. The store announces the row before the tombstone is superseded.** A store publishes a write on its own change feed (`IStorageAdapter.Changes`) *inside* the commit. That feed drives synced queries, so a listing sees the recreated row before the guard's post-commit `Supersede` runs. A reader that follows the CQRS rule (a listing for existence, then the node's stream for content) opens its read in that window. The read's `SubscribeRequest` reaches the old, still-disposing hub, which reads the tombstone as live and answers "will not reactivate". So `RecentlyDeletedRegistry.IsDeleted` (the `IAddressTombstones` verdict a disposing hub asks) now also answers `false` while a write the storage guard ADMITTED to the path is in flight. The guard registers that write before it reaches the store and releases it only once the write terminates, which is after the supersede, so there is no gap. A disposing hub then answers the transient `ShuttingDown`, and the reader waits for the new activation. `IsRecentlyDeleted`, the resurrection guard, is unchanged: an in-flight write never licenses a resurrecting save.

**2. A read entry opened on the deleted node outlives the recreate.** Any reader or writer that touches the path while the node is deleted (every write pins the path's read entry) opens an entry whose request is answered "no node found". That answer is true when it is decided, but it can still be on its way when the node is created again. Until it lands, the entry is neither faulted nor resolved, so `ResetFailureState` leaves it in place, because it evicts faulted entries only. A reader that asks after the recreate joins the entry and gets the deleted node's verdict. The entry now records whether its address was tombstoned when it opened (`OpenedOnDeletedAddress`). On any committed change for the path that is not a delete, `RetireEntryOpenedOnDeletedAddress` tears such an entry down if it has not resolved a node. It uses the same detach, claim and dispose protocol as `EvictFaultedEntry`, and the entry's readers are **moved** to the path's current entry, not ended: `SharedView` re-attaches a reader that receives the cache's internal `ReadEntryRetiredException`. A healthy entry is never touched, and neither is one opened on a live address, so a busy path cannot churn. A background write still in flight on the retired entry fails ("Update aborted: this hub's mirror ended …"). It was a write to a node that did not exist.

"Tombstoned when it opened" means the **unsuperseded** tombstone (`IsRecentlyDeleted`), never the pipeline's `IsDeleted`: the latter already answers `false` while a recreate is admitted but not committed, and a read opened in that window still has its route decided "no node found" against the absent row, so it belongs to the deleted node too. Two orderings keep this race-free. `IsDeleted` reads the admission snapshot **before** the tombstone, because a recreate supersedes before it releases its admission. And `SharedView` installs each attachment attempt's slot before the attempt subscribes, so a retirement that lands while an attachment is still being made can never have its successor overwritten by the stale one.

**3. A recreate can land while the entry is still being built (#8957).** The entry lives in a `Lazy<Entry>`, and a `Lazy` whose factory is still running reports `IsValueCreated == false`. A recreate whose change events all land after `CreateEntry` read the tombstone and opened the upstream, but before the factory returns, found nothing to retire, and the change-feed handler cannot wait on `lazy.Value` without blocking the publisher. So the handler **marks** the `Lazy` instead (a weakly keyed table, so a mark dies with its `Lazy`), then looks at `IsValueCreated` again and retires the entry itself if the factory finished in between. `GetEntry` checks for the mark after `lazy.Value` on every read, the factory's own caller first, and retires a marked entry that is still unresolved and unfaulted before anyone attaches to it. The check sits on the mark and not on the tombstone: the store announces the row before the tombstone is superseded, so a tombstone reading taken right after the factory returns can still say "deleted" for a recreate whose events have already passed. The mark cannot make `GetEntry` spin: the replacement entry is a new `Lazy` with no mark. Pinned by `ARecreateRetiresTheReadOpenedOnTheDeletedNodeTest.ARecreateLandingWhileTheEntryIsBeingBuilt_NeverHandsTheDeletedNodesVerdictToAReader`, which holds the factory open through the test seam `EntryFactoryOpenedForTest` while the recreate commits.

**4. The deleted node's verdict can land inside the retirement itself (#8962).** The retirement decides eligibility (opened on the deleted address, neither resolved nor faulted) and then detaches and tears the entry down. A "no node found" arriving between the two used to go straight into the entry's replay subject and end every reader with the deleted node's verdict; the `Retire` that followed signalled an already-terminated subject, so the readers stayed ended instead of moving. The hydration's terminal (error or completion) now passes through one door, `HydrationTerminal`, created before the hydration subscribes. The retirement **claims** the entry in the same step as the eligibility check, and a claim is refused once the terminal has gone through. A terminal arriving while a claim is held is withheld, because the retirement owns the readers' ending. If the retirement then loses the pair-exact removal, it gives the claim back and the withheld terminal reaches the readers. Pinned by `ANotFoundLandingInsideTheRetirement_NeverEndsTheRetiredReader`. The test releases the delayed verdict through the seam `RetirementClaimedForTest` and waits until it reaches the hydration (`HydrationTerminalForTest`) before the retirement goes on. Without the claim, the background reader ends `No node found` on every run.

**A retired reader that re-attaches after the cache is disposed is refused on the release lane (#8962).** A retired reader moves on its own pool lane. If the cache is disposed between the retirement and the re-attachment (mesh teardown racing a recreate), `GetEntry` refuses with `ObjectDisposedException`. That refusal used to be delivered inline on the reader's lane. A retirement can move several readers at once, so their terminals ran concurrently, which is the lock-order deadlock shape the release lane exists to prevent for a consumer that composes two node reads (review of #7589). A re-attachment refused this way now returns `ReleaseLane.Refuse`, so terminals are delivered one at a time, and the reader's unsubscribe cancels a refusal it has not yet received. A reader's own first subscribe after disposal is still refused inline, inside its own subscribe call. Pinned by `AReaderRetiredAcrossTheCachesDisposal_IsToldOnTheReleaseLane`, which disposes the cache through the seam `ReattachStartingForTest` and checks that the terminal does not arrive inside the re-attachment. With the inline catch restored, the test is red on every run.

Pinned by `ARecreateRetiresTheReadOpenedOnTheDeletedNodeTest` (Hosting.Test). `FaultInjectingStorageAdapter.DelayNextBatchReadAnswer` makes the store decide the deleted path's route at once and deliver the "not found" only after the recreate, so the interleaving is forced rather than raced. The test also covers the admitted-write verdict, both on a mesh and on the bare registry, and includes a negative control with nothing in flight.

The first latch is also pinned end to end, at the dying owner itself, by `AReadOfARecreateReachingTheDyingOwnerTest` (Hosting.Test). The deleted node's owner is held in teardown by a child whose quiesce drain owes a reply that only the test sends. The recreate is held by `FaultInjectingStorageAdapter.HoldWrites` after the guard admitted it and before the store commits it. A read opened in that window is routed to the old owner. The test records the owner's `IAddressTombstones` question and waits for it, so the refusal is observed rather than inferred from elapsed time. The verdict must be "not gone" (so the owner answers "shutting down, ask again"). The write is then released and must commit, and only after that is the teardown released. The next activation must serve the recreate. Without the admitted-write verdict the answer is "gone", and the owner tells the reader "the node was deleted, so this address will not reactivate", every run. That is the answer the inbox test logged when it failed: about 1 run in 200 under parallel load.

## 🚨 Never go around the cache

An ad-hoc `workspace.GetRemoteStream<MeshNode, …>(addr, …)` would open a **separate** stream instance. Writes through it are invisible to every reader on the cached handle (and vice versa) — this exact bug once made compile results never land on a NodeType's node. So the public overloads now **throw `InvalidOperationException`** for `MeshNode` (`Workspace.ThrowIfMeshNode`); framework plumbing that legitimately needs the raw reduce uses the internal `GetRemoteStreamUnchecked` overload.

| ❌ Don't | ✅ Do |
|---|---|
| `workspace.GetRemoteStream<MeshNode, MeshNodeReference>(addr, …)` in app/view code (throws) | `Hub.GetMeshNodeStream(path)` |
| A second handle "just for writing" | `.Update(...)` on the same handle you read from |
| Re-reading an absent optional node in a loop | Read optional nodes via a query (empty-on-absent) |
| Forgetting to `Subscribe` an `Update` | Always `.Subscribe(_ => { }, ex => log…)` — the write is cold, and an unsubscribed handle logs on the `MeshWeaver.Mesh.RequireSubscribe` channel |

## Cross-references

- [Reading a Write Verdict](/Doc/Architecture/ReadingAWriteVerdict) — when a write here fails, which site minted the error and which hub to investigate. An owner that never answered and an owner that answered with its own timeout look identical to a user.
- [CQRS — Queries vs. Content Access](/Doc/Architecture/CqrsAndContentAccess) — when to stream vs. query.
- [Request via Stream Update](/Doc/Architecture/RequestViaStreamUpdate) — building control planes on `.Update` + watchers.
- [Thread Execution Streaming](/Doc/Architecture/ThreadExecutionStreaming) — the canonical writer/renderer pair on one handle.
- [Data Binding](/Doc/GUI/DataBinding) — the Blazor side of the same handle.
- Implementation: `src/MeshWeaver.Hosting/MeshNodeStreamCache.cs` · contract: `src/MeshWeaver.Mesh.Contract` (`IMeshNodeStreamCache`, `MeshNodeStreamHandle`).
