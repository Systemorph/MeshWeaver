---
Name: Static-Repo Import (content-addressed, as an Activity)
Category: Architecture
Description: How a static repository (embedded docs, built-in agents, the model catalog, seed graphs) is materialized into a mesh partition — full content + prerender + a Space root — idempotently per content-version, tracked as a content-addressed Activity, through the one canonical upsert verb.
Icon: DatabaseArrowDown
---

# Static-Repo Import

A **static repo** is authored content that ships *with the build* — embedded documentation (`MeshWeaver.Documentation`), the built-in agents (`MeshWeaver.AI`), the model catalog, sample graphs (`samples/Graph/Data`). It is the **source**, never the live serving copy. This doc defines the **one** way to get a static repo into a partition so the partition is **served from the database** like any other.

## The rule

> **A static repo is materialized into its partition through the single canonical upsert verb (`CreateOrUpdateNodeRequest`) — content + prerender + a `Space` root — idempotently per content-version, tracked as a content-addressed `Activity`, then reconciled (prune absent). No bespoke SQL, no hand-rolled `CreateNode`/stream-`Overwrite`, no per-instance races, no content-NULL shells.**

## How to import a static repo (the whole recipe)

To materialize partition **`P`** from a static repo:

1. **Implement `IStaticRepoSource`:**
   - `Partition` → **the target partition name** (e.g. `"Doc"`). This *is* the target; it defaults to the repo's own partition — there is no separate "target" argument, you set it here.
   - `Versioned` → `false` for authored content (fingerprint on content hash so an edited file re-imports); `true` if the nodes carry meaningful versions.
   - `SyncMode` (optional) → the partition's [`PartitionSyncMode`](#per-partition-sync-mode-what-gets-pruned) — what the import PRUNES. Defaults to `FullReplace` (mirror what the source owns — since policy `prune-requires-provenance` it prunes only nodes the source previously put there). Override to `Additive` if users add their own nodes to this partition (the built-in AI catalogs do), or `UpsertOnly` to never prune.
   - `EnumerateSourceNodes()` → the partition's **children, with full `Content`** (e.g. `MarkdownContent`). Children + satellites only — never the `namespace=""` root.
   - `PartitionRoot` (optional) → a curated `Space` root (`NodeType = "Space"`, `MarkdownContent` welcome). Return `null` to get a generic synthesized root.
2. **Register it:** `services.AddSingleton<IStaticRepoSource>(new MyRepoSource())`, gated behind `Features:StaticRepoSync:Partitions` via `AddStaticRepoSync(serveFromPartition)`. For a synced partition the in-memory read-only static provider is skipped so Postgres serves + accepts the import.
3. **That's it.** On boot, `StaticRepoImporter.ImportAll(hub)` runs every registered source. To import one source directly: `StaticRepoImporter.Import(hub, source)`.

Reference implementations: `DocumentationStaticRepoSource`, `AgentStaticRepoSource`, `ModelStaticRepoSource`. The importer: `StaticRepoImporter`.

## Where the import runs — a dedicated hub, never the mesh router

> **The import runs on its own reachable hub (`import/{meshHubId}`), NEVER the root mesh hub.** The bulk upsert traffic — every `CreateOrUpdateNodeRequest`, plus the inner `CreateNodeRequest` each one self-dispatches — must not be processed on the **root mesh hub's** single action block. That hub is the **irreplaceable router**; the moment it is busy creating import nodes it stops routing, every node op times out, and the whole portal wedges (the **2026-06-11 production outage**: 11× `CreateOrUpdateNodeRequest` + 3× `CreateNodeRequest@mesh/<self>` stale >60s while real user `SubscribeRequest`s starved).

`StaticRepoImporter.ImportAll` therefore creates **one dedicated import hub** and runs the whole import on it — the same reachable-hosted-hub pattern as the [`MeshNodeStreamCache`](/Doc/Architecture/MeshNodeStreamCache) cache hub:

```csharp
meshHub.GetHostedHub(
    new Address(ImportAddressType /* "import" */, meshHub.Address.Id),   // process-unique
    config => config
        .AddData()                       // IWorkspace, so the upsert-of-existing path can dispatch
        .WithNodeOperationExecution()    // Create/CreateOrUpdate handled on THIS action block —
                                         // and IMeshService targets it instead of the router
        .WithInitialization(h => h.RegisterForDisposal(routingService.RegisterStream(h))),
    HostedHubCreation.Always);
```

- The `import` address-type is declared **stream-routed** — registered **modularly** by the owning module via `MeshBuilder.AddStreamRoutedAddressType(StaticRepoImporter.ImportAddressType)` in **`AddGraph`** (NOT hard-coded into the core `MeshConfiguration.DefaultStreamRoutedAddressTypes`, which keeps only the framework-core `portal`/`client`/`cache`). The silo's `RoutingGrain` dispatches to it over the cluster memory stream, and `RegisterStream` makes responses (query results, `ImportContent` acks) route back.
- Because the hub carries `WithNodeOperationExecution`, the bulk upserts are **handled locally on the import hub** (the inner self-posted `CreateNodeRequest` stays on it too). The mesh router only sees the occasional read query — never the create storm.
- 🚨 That opt-in is what makes the isolation **real**. Registering the handlers alone was not enough: `IMeshService` used to post every create/move/delete to `hub.GetMeshHub()` unconditionally, so anything the import routed through `IMeshService` walked straight back onto the router and this hub bought nothing. `MeshExtensions.NodeOperationTarget` now walks up to the nearest hub that declared `WithNodeOperationExecution`. The marker is deliberately **separate** from `WithNodeOperationHandlers`: every per-node hub registers the handlers (it must receive ops addressed to its own node), but a per-node hub also carries `AddAccessControlPipeline`, whose permission check is anchored at the **receiving hub's** path — so targeting one would evaluate `Create` against whatever node the caller happened to be rendering.
- Even a **total import failure is isolated**: the boot subscription (`StaticRepoImportHostedService`) is fire-and-forget with an `onError` terminal, so a wedged or failing import can never take down the router. The portal serves regardless.

## What the importer does, per source, per boot

1. **Resolve the Space root** — `source.PartitionRoot` or a synthesized generic `Space` — and fold it into the source node set.
2. **Provision the partition schema** (`IPartitionStorageProvider.EnsurePartitionProvisioned`, lowercased, idempotent/promise-cached) **before** anything is written — the marker node in step 4 lives at `{P}/_Activity/…`, *inside* the partition schema, so a fresh partition would otherwise fault (42P01 — there is no lazy schema create; see [GhostSchemaInvariantTests]).
3. **Fingerprint + short-circuit** — `PartitionSourceFingerprint.Compute(nodes + root + inline content files)`. A converged `Succeeded` activity at `{P}/_Activity/import-{fingerprint}` may skip only when the current authoritative import manifest matches the source, including its root (the common case on every boot).
4. **Stamp the marker, then open a fresh attempt** — upsert `{P}/_Activity/import-{fingerprint}` to `Running`. That deterministic node is the durable "version vN imported at T" record — nothing else. It is **not** a lock: a marker left `Running` is deliberately *reclaimed* rather than obeyed, so two replicas booting together can both import. That is safe because every write on the path is an upsert. The run's own log goes to a **fresh** `{P}/_Activity/import-{fingerprint}-{timestamp}-{rand}` node, one per attempt. See *Content-addressed Activity — the marker + the short-circuit* below for why the two roles are split.
5. **Ensure the Space root** (standard step) via the canonical upsert — creating a `Space` triggers eager schema provisioning + the `Admin/Partition/{P}` routing prime + the admin grant; an existing root is updated. This makes the partition routable, listed in `public.top_level_index`, and gives it a landing page. **Exception — a *claimed* root is left untouched:** if the existing root carries `SyncBehavior != Include` (i.e. an admin set `ExcludeThisAndChildren` = "sync: none"), `EnsureRoot` does **not** re-materialise it. Re-materialising would reset the root's `SyncBehavior` back to `Include` and silently re-enable sync — see *Decoupling a partition (sync: none)* below.
6. **Upsert every source node** through **`CreateOrUpdateNodeRequest`** — the single canonical verb (the same one `NodeCopyHelper` uses). It **creates** absent nodes and **updates** existing ones (the owner **re-stamps Version**), running the full pipeline: prerender (`MarkdownContent.Parse`), embedding, satellites, access. **Claimed subtrees are skipped** — both a **child** claimed in the snapshot (`SyncBehavior != Include`) and an **entire partition whose root is claimed** (`ExcludeThisAndChildren`). The partition-root claim is read **authoritatively** (`GetMeshNodeStream`), NOT from the eventually-consistent query snapshot, so a *just-set* decouple is honoured before the read-model catches up (the snapshot lags writes — reading the claim from it re-synced the partition and clobbered the admin's edits: a production `Provider/Anthropic` key reset, 2026-06-25). **Each upsert is independently guarded** (per-file `try/catch`): a single node faulting (bad content, a validator reject, a transient owner timeout) logs a `⚠ Failed to import {path}` line **into the import activity** and the import **continues** — the first failure never aborts the rest of the partition. Failures are tallied. 🚨 The writes are **ORDERED, not a flat fan-out**: a NodeType node lands before every instance that names it, and a type's `Source`/`Test` nodes land before the type — see [Import Write Ordering](../ImportWriteOrdering), which also settles what happens to a type that arrives from another partition or repo, and the cycle policy. Without it a repo shipping an instance of a type it introduces was refused `NodeType 'X' is not registered` and the retry re-ran the identical ordering forever (issue #2556: 6,902 refusals in 90 minutes on the public instance).
7. **Prune (per the partition's [sync mode](#per-partition-sync-mode-what-gets-pruned))** — delete target nodes absent from the source (except governance `_Policy`/`_Access`/`_Activity`, claimed subtrees, and — in `Additive` mode — user-added nodes the source never owned). 🚨 **A NodeType definition that still has instances is HELD, never pruned** (`NodeTypeInstanceProbe`, since 2026-09-08): it stays with its own `Source/`/`Test/` subtree, is stamped `pendingRetirement`, is named on a ⏸ line, and counts as *preserved* so the run is not converged — the next sync asks again and prunes it once the instances are retyped or deleted ([Dangling NodeTypes](../DanglingNodeTypes) → *hold while instances exist*). Then write the **terminal status atomically** onto the ATTEMPT node via `NodeTypeCompilationActivity.Complete`: **`Succeeded`** when every node imported, **`Warning`** (`"N FAILED (see ⚠ above)"`) when any per-file upsert failed — and **`Warning`** too when a claim refused to let a declared node be CREATED (`🚫 … CANNOT BE CREATED`, naming the paths; see *A claim protects a node from being OVERWRITTEN* below) — so the activity log never shows a green Succeeded while hiding failures, and the `⚠` lines pinpoint exactly which files to investigate. A hard fault in provisioning/root/read still `MarkFailed`s the attempt. The same verdict is then stamped on the **marker** (upsert), because that is what the next boot's short-circuit reads.

All writes run under `AccessService.ImpersonateAsSystem` (re-established at each write's own subscribe, since the System identity must reach the cross-hub write — see [AccessContextPropagation.md](/Doc/Architecture/AccessContextPropagation)). **That includes the queued leg**: `IMeshNodeStreamCache` serialises writes per path through a `Concat`, so every write after the first is subscribed on its predecessor's settle thread — the enqueuer's identity is captured at enqueue and carried onto the request, or the import's own progress write would go out unattributed and be refused by the very partition it is repairing (issue #919).

## Per-partition sync mode (what gets pruned)

Upserting the source's nodes is the same in every partition; what **differs is the prune** — which live nodes an import *removes* after the upsert. That policy is the partition's **`PartitionSyncMode`** (`MeshWeaver.Mesh.Contract`), set on the source via `IStaticRepoSource.SyncMode`:

| `PartitionSyncMode` | Prune behavior | Use it when |
|---|---|---|
| `FullReplace` *(default)* | **Mirror what the source owns.** Prune every live node the source PREVIOUSLY put there (the prior import manifest) that is absent from the current source. Since policy `prune-requires-provenance` this is the same set `Additive` prunes: a node created in the partition at runtime is never the repository's to delete ([Sources Sync on Push](../SourcesSyncOnPush)). | The partition is build-owned (e.g. `Doc`). |
| `Additive` | Prune ONLY nodes the source **previously** owned (recorded in the prior import's *manifest*) that are now absent. A node a **user added** — never in any manifest — is **kept**. | Users add their own nodes alongside the shipped ones (the built-in AI catalogs). |
| `UpsertOnly` | **Never prune.** The source can only add/update; nothing is ever removed. | You want the repo to seed content but never delete anything. |

**How `Additive` knows what to keep.** Every import writes a per-partition **manifest** (`{P}/_Activity/import-manifest`) listing exactly the paths the source owned that run. On the next import, `Additive` prunes only *(previous-manifest paths) ∖ (current-source paths)* — so a node the repo **dropped** is still cleaned up, while a node the user **created** (never in a manifest) is never a prune candidate. On the very first import the manifest is empty, so `Additive` prunes nothing.

**Defaults.** `FullReplace` is the default for any source that doesn't opt in. The built-in AI catalogs — **`Skill`, `Agent`, `Provider`, `Harness`** — default to **`Additive`** (their `IStaticRepoSource.SyncMode` returns it), so a user's own skills/agents live safely next to the shipped ones. An operator can override any partition's mode by name via config: `Features:StaticRepoSync:Modes:{Partition}` = `FullReplace` | `Additive` | `UpsertOnly` (env form `Features__StaticRepoSync__Modes__Skill=UpsertOnly`).

> **Sync mode is per-partition; `SyncBehavior` is per-node — they compose.** The mode decides *which extras get pruned*; the per-node `SyncBehavior` (below) still claims/protects *individual* nodes in **every** mode. A node marked `ExcludeThisAndChildren` is never overwritten or pruned regardless of the partition's mode; `Additive`/`UpsertOnly` additionally spare nodes the source never owned.

### Add your own skill/agent that survives sync

Because `Skill`/`Agent`/`Provider`/`Harness` are `Additive`, you can simply **create a node in that partition** (e.g. a new `nodeType:Skill` node under `Skill`, from the GUI or MCP `create`) and it **survives every re-import** — it was never in a shipped manifest, so the importer never prunes it. Editing a *shipped* node instead? Claim it with `SyncBehavior = ExcludeThisAndChildren` (see below) so the next content-version doesn't overwrite your edit. (Since policy `prune-requires-provenance` a hand-added node survives a `FullReplace` partition like `Doc` too — no manifest records it, so no import prunes it.)

## Decoupling a partition (sync: none)

A partition is **DB-owned once seeded**: an admin edits a synced node (a provider's API key, a doc page) and the change must survive the next import. The control is the node's `SyncBehavior` (`MeshWeaver.Mesh.Contract`) — which applies **within every [sync mode](#per-partition-sync-mode-what-gets-pruned)**:

| `SyncBehavior` | Import behavior |
|---|---|
| `Include` *(default)* | Fully synced — overwritten from the source whenever the content-version changes. |
| `ExcludeThisOnly` | This node is left untouched; its children keep syncing. |
| `ExcludeThisAndChildren` | This node **and its whole subtree** are left untouched — **"sync: none"**. |

**Set `ExcludeThisAndChildren` on the partition ROOT to decouple the WHOLE partition.** On the `namespace=""` root (`@Provider`, `@Doc`, …) it makes the importer skip the root *and* every descendant — the partition becomes fully DB-owned and the static source inert. This is how you turn off sync for an entire catalog (e.g. `Provider`, so admin-managed AI keys are never reset). Flip it from the GUI (`StopSyncLayoutArea` toggles `Include ⇄ ExcludeThisAndChildren`) or via `workspace.GetMeshNodeStream(root).Update(n => n with { SyncBehavior = SyncBehavior.ExcludeThisAndChildren })`.

Two importer rules make a root claim **durable** (`StaticRepoImporter`):

- **`EnsureRoot` leaves a claimed root untouched** — it never re-materialises a root whose `SyncBehavior != Include` (re-materialising would reset the claim to `Include` and re-enable sync).
- **The root claim is read authoritatively.** `ReadClaimedRoots` reads each partition root via `GetMeshNodeStream` (the authoritative single-node read), **not** the eventually-consistent snapshot query — a claim set moments before an import would otherwise read back as `Include` and the partition would be re-synced. This is the [CQRS rule](/Doc/Architecture/CqrsAndContentAccess): never decide on a single node's content from `Query`. (The lagged snapshot reading the claim is exactly what re-synced `Provider` and clobbered the admin's Anthropic key, 2026-06-25.)

**An edit on the root is kept in a two-way sync.** The root follows the same rule as every other node (`ImportConflictPolicy.PreservesServerCopyOf`, #10438): what a person changed there since the last sync stays, the import's log says so (`activity.import.keptLocalChange`), and it counts as preserved, so the last-sync time does not move past it. A one-way sync and a forced import write the repository's root, as before.

### 🚨 A claim protects a node from being OVERWRITTEN — never from being CREATED

**Claim the narrowest thing that carries the edit.** `ExcludeThisOnly` claims the node an admin
edits and leaves its children syncing; `ExcludeThisAndChildren` claims the whole branch. Both are
right in their place, and picking the wide one "to be safe" is not safe — it also refuses the
**creation** of every node the source declares underneath, forever. There is nothing to protect on a
path the mesh has no node at, so a claim that blocks a create is wider than the thing it protects.

That is exactly how a deployment's configured AI models went missing (issue #2211): the catalog
seeded `Provider/{name}` as `ExcludeThisAndChildren` to protect an admin's key, which also froze its
`LanguageModel` children — so a model configured **after** the provider node existed could never
materialize. It now seeds `ExcludeThisOnly`; the children carry no credential and stay synced, which
is what makes the configured model list enforceable at all.

**The import reports what a claim refused.** Every claimed skip is counted, and a claimed skip of a
path the mesh has **no node at** is collected as a *blocked create*
(`StaticRepoImportResult.BlockedCreatePaths`) and NAMED in the activity summary and the log. When
there is one, the run's terminal status is **`Warning`**, never `Succeeded`, and the outcome is
`ImportedWithBlockedCreates` — because `Succeeded` at a fingerprint IS the durable short-circuit, so
recording it there froze the divergence permanently and invisibly. A partition the operator
decoupled wholesale ("sync: none" on its root) is the one carve-out: declining everything there is
the instruction, so it is stated rather than escalated.

> 🚨 **An absent source is NOT a removal (declared, not derived).** A source that is unregistered on this process - its module has not landed, or a registration is hidden - makes its partition an *orphan* in `ReconcileSourceOwnedPartitions`. That used to `DeleteNode` the whole partition: on 2026-11-26 the first 4.x pearl pod booted before `MeshWeaver.AI` landed and deleted **1,491 `Provider` nodes**, `_Access` grants included. Now an orphan is retired **only when the declaration retires it** - `Features:StaticRepoSync:RetiredPartitions` (plus the built-in `Command`); every other orphan is "cannot judge", logged at Warning and left alone, marker kept. A declared retirement goes through the manifest-driven `RetireSource` (provenance-gated, `_Access`/`_Policy`/`_Activity` and the partition root spared), never a recursive delete of the root.
>
> 🚨 **A prune is bounded.** One prune that would delete more than `Features:StaticRepoSync:MaxPruneFraction` (default 25%) of a partition - and more than 10 nodes - is refused whole, logged at Error and written to the activity log (`activity.import.pruneRefusedBound`). A single removal, or any prune of 10 nodes or fewer, is never bounded. The bound covers the per-source prune of an import; a retirement named in `RetiredPartitions` is an explicit declaration and is deliberately not bounded - it is already provenance-gated and spares the root, `_Access` and `_Policy`. Raise the fraction deliberately if a mass removal is intended.
>
> 🚨 **To decouple, claim the root; to retire, declare it.** Dropping a partition from `AddStaticRepoSync` no longer deletes anything on its own - it just leaves the partition in place with a Warning. Claim the root ("sync: none") to decouple, or list the partition under `Features:StaticRepoSync:RetiredPartitions` to retire what the source imported.

### Why `CreateOrUpdateNodeRequest`, not CreateNode + Overwrite

The importer must be **idempotent over existing rows** (re-imports, eventually-consistent snapshots, and especially the migration backfill's content-NULL shadow rows). Plain `CreateNode` faults on an existing node; a hand-rolled stream-`Overwrite` re-asserts the *same* Version, which the owner drops as not-newer — so content silently never lands. The canonical `CreateOrUpdateNodeRequest` does the right thing for both cases and **increments the Version on update**, so the write is accepted and persists. This is non-negotiable: do not re-implement create/update in the importer.

### Creates travel in BULK; updates do not — and why that is not a compromise

An import used to cost **one write request and one single-row upsert per node**. Storage has had the
bulk contract all along — `IStorageAdapter.WriteMany`, which the PostgreSQL adapter implements as one
`NpgsqlBatch` **per (schema, table) window**: N upserts, one round-trip, one implicit transaction, the
same upsert SQL the singular `Write` uses. Nothing on the import path reached it, because **a node
write has to route through the mesh's canonical verbs**, and `WriteMany` is an `IStorageAdapter` call
one level below them. Calling the adapter from the importer would have bought the batching by dropping
the typing, access check and per-node-hub observability the write depends on.

The answer is a **bulk verb, not a bypass**. `CreateNodesRequest` is the bulk sibling of
`CreateNodeRequest` and runs the identical pipeline — partition bootstrap once per partition, every
validator including RLS for every node, the type-existence probe per distinct type, then **one**
`WriteMany`, the `Created` change-feed publishes in caller order post-commit, and the post-creation
handlers. So the importer splits each **write stage** (see [Import Write Ordering](/Doc/Architecture/ImportWriteOrdering)
— everything inside a stage may be written concurrently, a stage begins only after the previous one
completed):

| Write | Verb | Why |
|---|---|---|
| **Plain create** (this pass read no node at the path) | `CreateNodesRequest`, chunked at 25 | Nobody owns the node yet — the create is executed by the mesh hub against storage either way, so batching changes only how many times it crosses the wire. |
| **Update** (a node is already there) | `CreateOrUpdateNodeRequest` per node | An update is applied by the node's **own hub** through `GetMeshNodeStream(path).Update(...)`. The mesh hub does not write over a live node, so there is nothing to batch. |
| **Satellite** (`_Access`, `_Policy`, …) **or `AccessAssignment`** | `CreateOrUpdateNodeRequest` per node | Per-node lifecycle guards and MainNode normalization. `CreateNodesRequest.BulkRefusal` is the single statement of that rule — the handler and the importer both ask it, so the two cannot drift. |

Two properties are load-bearing and neither is free:

1. **Per-file isolation survives.** `CreateNodesRequest` is validate-all-then-write: one offender
   refuses the whole request and can name at most one path, while the import's contract is the
   opposite — every other node still has to land, and the one that did not has to be **named**,
   because `Failed > 0` is what holds the git baseline. So a **refused or faulted batch is re-run one
   node at a time**, which attributes the failure to the file that caused it and lands everything
   else. The extra pass is paid only on the failing chunk. Likewise a path the batch reports in
   `CreateNodesResponse.Existing` — the snapshot said "absent", the authoritative read disagreed — is
   an update, and falls through to the per-node verb rather than being dropped.
2. **The chunks are MERGED, not concatenated.** `BatchSize` bounds *concurrent heavy operations*, and
   one bulk request is internally sequential. Running the chunks back to back would cut the import's
   concurrency from ~5 to 1 and could make a large first import **slower** than the per-node path it
   replaces. Merged at `BatchSize`, the bound is unchanged and each of those in-flight operations now
   carries 25 nodes instead of one.

`StaticRepoImportResult.WriteRequests` reports the round-trip count — `⌈bulk creates ÷ 25⌉` plus one
per node written individually — and the import's summary log line carries it, so "did this import
batch?" is answerable from an operator's log rather than by reading code. A first import of 40 fresh
nodes costs **2** requests; it used to cost 40.

## Scope: mesh nodes AND content-collection files

The import materializes both **mesh nodes** (a node's `Content` + prerendered HTML, via the node upsert above) and, for sources that need it, the node's **content-collection files** — the assets a node references through the `content` collection, e.g. an `@@content/logo.svg` image embed on a Space page.

Those files live in a **per-node content collection**, not the node row — and *where* that collection is mapped is a **host decision**, not something every node hub gets automatically. The memex portal (`MemexConfiguration.ConfigureDefaultNodeHub`) maps a **writable** `content` collection only on **Space/partition roots** (`nodePath` with no `/`), rooted at `{Storage:BasePath}/content/{nodePath}`; a read-only embedded source like **`Doc`** instead maps each node's **own embedded `Content/<subpath>` subfolder** as its read-only `content` collection (`AddDocumentation.ConfigureDefaultNodeHub`), so a doc page's `@@content/<file>` embed is served straight from the shipped assembly — no copy needed. Files are read via `IFileContentProvider.GetFileContent("content", "<file>")` **on that node's hub**.

### How content files are synced (collection → collection)

This copy path is for a source whose target nodes have a **writable** per-node `content` collection (e.g. a GitSync Space whose assets ship in a FileSystem source). **The built-in `Doc` partition does NOT use it** — a child doc node like `Doc/DataMesh/UnifiedPath` has no writable `content` collection (the portal maps writable `content` only on Space roots), so the copy had nowhere to land. Instead, `AddDocumentation` maps each Doc node's own embedded `Content/<subpath>` subfolder as its read-only `content` collection, and `@@content/<file>` resolves directly from the shipped assembly. Verified by `DocContentEmbedRenderTest`.

1. A source that needs the copy declares its imports by overriding `IStaticRepoSource.EnumerateContentImports()` → `StaticContentImport(NodePath, SourceCollection, SourcePath, TargetCollection="content", TargetPath="")`, shipping the assets in a source content collection readable on the owning node's hub.
2. After the node upsert the importer's `SyncContentImports` posts the **canonical `ImportContentRequest`** per entry, under `ImpersonateAsSystem`, via the fluent API in `MeshWeaver.ContentCollections`:

   ```csharp
   hub.ImportContent(nodePath)
      .From("<sourceCollection>", "<sourceFolder>")  // source collection + folder
      .To("content")                                 // WRITABLE target collection on the node
      .Post()                                        // → ImportContentRequest to the OWNING node's hub
   ```

   The handler (registered by `AddContentCollectionsInfrastructure`, so every content-enabled node hub has it) resolves both collections via `IContentService` and copies each direct-child file of the source folder **stream-to-stream** so binary assets (svg/png) survive — `GetFiles`/`GetContentAsync` on the source, `SaveFileAsync` on the target — with the **whole copy sealed in one `IIoPool` operation** (the hub action block only subscribes + returns; async never runs on the hub). The file is then served through `/api/content/{address}/content/<file>` — the access-controlled content route, gated on Read of the owning node (issue #587). **No hand-rolled cross-hub `IFileContentProvider` write, no async on a hub path, and no second `ImportContentRequest`** (the type is wire-registered — a duplicate collides). The source collection must be exposed on the node hub (via `ConfigureDefaultNodeHub`) so the node-hub handler can read it.

This is how a source with a writable target collection gets its `@@content/<file>` assets to land on a fresh deployment (e.g. a FileSystem source at `/mnt/content`): the importer copies them into the runtime `content` collection on boot, alongside the nodes. Tests: `ContentImportSyncTest` (monolith, filesystem + embedded sources) and `OrleansContentImportSyncTest` (the distributed cross-grain path — the shape that must not deadlock).

### The same landing, reached from a REGISTRY install (issue #848)

The two paths above are for sources **compiled into the portal**. A course or plugin installed **from the plugin registry** is not one — so for a long time nothing copied its assets, and its `content/**` binaries had to be uploaded to each portal out of band. `PackageInstaller.SyncPackageContent` closes that: after the nodes land it classifies the package's `{package}/content/**` files with the same `ContentAssetMapper` and posts the same **`SyncContentFilesRequest`** (the byte-carrying sibling of `ImportContentRequest`) to the partition ROOT — the one hub where the per-Space `content` collection resolves.

Two things make that work end to end, and both are easy to break again:

- **The bytes must survive the transport.** `RepoFileCodec` classifies a non-UTF-8 blob as binary and puts its bytes on `RepoFile.Binary`, leaving `Content` deliberately **empty**. Any projection that copies only `Content` therefore publishes an empty file — which is exactly what `POST /api/plugins/files` did (`content = 0 chars`). `PackageFile` mirrors `RepoFile` (`Content` + `Binary` + `Bytes`) and every package source must carry both.
- **The install is ADDITIVE, never a mirror.** GitSync mirrors because it owns the whole Space; an install does not, and portals carry assets uploaded by hand that the repo has never tracked. Note that `SyncContentFilesRequest.Mirror` is a declared-`true` bool and so carries `[JsonIgnore(Condition = Never)]` — without it the hub serializer drops an explicit `Mirror = false` (it *is* the CLR default) and the receiving hub rebuilds it as `true`, silently turning an additive sync into a pruning one.

Test: `PackageContentAssetInstallTest` — the bytes land at the exact layout `/api/content/{root}/{file}` resolves to, a text asset still round-trips, and an untracked upload survives a re-install.

### 🚨 One sync is MANY deliveries — the bytes are never sent whole (#2885)

`ContentAssetMapper.ToContentSyncs` still emits **one `StaticContentSync` per Space** — the mirror has to be one authoritative pass over the whole collection — but `SyncContentFilesBuilder.Post` no longer turns that into one message. It partitions the files against `DeliveryPayloadBounds.MemoryStreamBlockBytes` (measured on the base64 form, which is what the message weighs) and posts them with `Concat`, so the portal ever holds one batch. A whole-Space message was 28 MB of course video for `AgenticBusiness` — ~114 MB of transient allocation per hop, which took a production pod down twice — and 141 MB packaged for `AgenticEngineering`, over the frame limit entirely, so that Space's assets silently stopped syncing once the producer-side refusals landed.

The prune does not chunk: it rides the **first** delivery and carries `SyncContentFilesRequest.MirrorKeepPaths`, the full keep set as paths. First rather than last is the safety property — an over-prune would be repaired by the writes queued behind it. Full argument and arithmetic: [Oversized Delivery Refusal](/Doc/Architecture/OversizedDeliveryRefusal) → "The producer that was building it whole". Tests: `ContentSyncIsNeverBuiltWholeTest`, `ContentSyncMirrorSurvivesTheSplitTest`.

## The two primitives

### 1. Source fingerprint — the content-version

A deterministic, order-independent hash over the source node set (children **+ the Space root**) **and the inline content files** the same import mirrors:

```
for each source node:          entry = (path, Versioned ? version : sha256(stable content fields))
for each inline content file:  entry = ("@content:" + node + NUL + collection + NUL + targetPath + NUL + file,
                                        sha256(bytes))
sort entries by path                   // order MUST NOT affect the hash
framed(v)   = utf8ByteCount(v) + ":" + v          // injective, so no separator is needed
fingerprint = sha256( concat over entries of framed(path) + framed(token) )[..16]
```

Changes iff a node or an inline content file is added, removed, or modified — including an edited welcome (the root is in the set). Helper: `PartitionSourceFingerprint.Compute`.

🚨 **The content files are in the set on purpose.** Until 2026-09-15 the fingerprint hashed nodes only, so a commit that only added, edited or removed a content file matched the previous import's marker. The import short-circuited as "already imported": the new file never landed and the removed one was never pruned. The gap stayed hidden while the synthesized Space root stamped `CreatedAt = UtcNow`, which changed the root's token on every import. MeshWeaver#4394 made the root stable and exposed it, and the GitSync prune tests in MeshWeaver.Plugins caught it. A partition with no inline content keeps its fingerprint unchanged. One with content re-imports once after the upgrade.

### Git-diff scope and parsed-source drift

GitSync's changed-path set normally limits writes to files changed between the last synced commit and the fetched head. The repository bytes do not capture every change in how those files are read, though: an older image can deserialize a typed JSON object without a newly-added property, persist the older shape, and later report the same repository commit as up to date. On a later sync, the new image parses that unchanged file into a different source node.

For an existing node outside the Git diff, the importer now compares the current parsed-source token with the prior import manifest. A mismatch is enough evidence to re-evaluate that node through the ordinary upsert and conflict-policy path; a match still skips it. If the manifest is missing, an out-of-diff node remains skipped, preserving the guard against a missing/stale manifest causing a whole-partition rewrite. A drifted path's new token is recorded only once its re-evaluation is actually WRITTEN (see "The manifest claims only what landed" below), so the manifest records it once, not on every sync. Two-way imports still preserve a newer human-authored live node — and a drifted node they preserve keeps its PRIOR manifest token. A Git-diff-scoped pass still cannot stamp a whole-partition success marker.

### The manifest claims only what landed

The per-node manifest (`{P}/_Activity/import-manifest`) is a map of path to source token, and every entry is a **claim**: the mesh holds that token's content at that path. Two skips trust it without reading the node — the per-node "unchanged" skip (entry equals the source token and the node is present) and the partition-level short-circuit (a converged marker plus a manifest that matches every source token). So an entry recorded for content that never landed is permanent: every later non-force import skips the node.

🚨 **A run records the new token only for a path whose write the owner ACKNOWLEDGED** (`StaticRepoImporter.ComputeManifest`, issue #6628). Per path:

| What happened this run | Manifest entry |
|---|---|
| Written — the upsert or bulk create came back with the node | the current source token |
| Refused deterministically, not also written | a refusal entry for the current token ([A Content Verdict Is Per Node](../AContentVerdictIsPerNode)) |
| Failed retryably, not also written | none, so the next pass looks again |
| Anything else: skipped as unchanged, preserved by two-way sync, skipped as claimed, a blocked create, outside a Git-diff scope, a root left untouched because it is claimed | the PREVIOUS entry, or none |
| Pruned (deleted) this run | removed |

An upsert answered "already exists" is **presence, not a write**: nothing was applied, so it counts as a retryable failure and is never claimed (`StaticRepoImporter.AcknowledgedWrites`).

**What went wrong before.** The map used to be built from the SOURCE and narrowed afterwards: a Git-diff-scoped run kept the previous token for out-of-scope paths (#1326) and failures were carved out (#4459). A FULL run, though, claimed every source path that did not fail, including paths it preserved, skipped as claimed, or whose write was answered without being applied. On memex.systemorph.com (2026-10-09) two Code source nodes stayed on the previous revision while their partitions' later non-force updates answered "an earlier FULL import already recorded this exact content", and the NodeTypes compiled against them stayed in `Error` until a forced import. Building the map from what landed makes that claim impossible to write, whichever way the write went missing.

**Why the skip does not read the stored node instead.** Comparing the live node against the source on every skip was considered and rejected. The token is a hash of the RAW source node, while the store holds the materialized node after the owner's merge (prerender, preserved compile state), so no cheap equality exists without a new persisted stamp on `MeshNode`. The only stored-side view the importer holds without extra I/O is its eventually-consistent subtree query, and deciding on a node's content from a query is the CQRS rule's forbidden shape. And a comparison that errs towards "differs" would put no-op upserts into the written set, which is what drives NodeType recompiles (the mass-recompile storm the incremental skip exists to prevent). An honest manifest gives the skip the same safety with no read.

**The cost.** A claimed node, or a claimed partition root, whose source changes now keeps its old entry, so the partition-level short-circuit no longer fires for that partition and each sync runs the full evaluation. That evaluation writes nothing while the claim stands. Two-way preservation already made such a run non-converged, so it changes nothing there.

**What it does not repair.** Entries that an older image already recorded falsely stay until that node's source changes again, or until a forced import (GitSync `op=update force=true`) or a reconciling import rewrites the partition.

`AManifestClaimsOnlyWhatLandedTest` pins the full-run shapes: a preserved node and a claimed node are not claimed, and the next run rewrites each one. It also pins the map rule itself and the "already exists" classification.

The token is a hash over the parsed node with no I/O, and every scoped pass already computed it for every source node when writing the manifest — so detecting drift adds CPU proportional to the partition, never a read or a write.

`ScopedImportMarkerTest` pins all three sides: a parsed-source token change outside the Git diff is re-imported; the same mismatch under two-way sync leaves a newer server edit untouched; and the next pass without the two-way protection re-imports that preserved node instead of skipping it on a claimed token.

### 2. Content-addressed Activity — the marker + the short-circuit

The import is governed by TWO [Activity](/Doc/Architecture/ActivityControlPlane) nodes with deliberately different lifetimes.

**The marker** — `{Partition}/_Activity/import-{fingerprint}`, id = the fingerprint:

- **A `Succeeded` activity records that this fingerprint was imported previously.** The skip also checks its convergence verdict and the current authoritative import manifest; a historical marker alone does not establish the partition's current source. This is the marker's whole job, and it is why the id must be derived from the content.
- **Changed source ⇒ new id** ⇒ a fresh import runs. Old `import-{prevHash}` markers remain as a visible import history.
- It is written **only** through the idempotent upsert (`CreateOrUpdateNodeRequest`), twice per run: `Running` at the start, then the terminal verdict. That verb floors the version on the durable row it just read, so a forked/ghost row is repaired in place rather than silently discarded (#902/#909).
- 🚨 **It is not a lock, and nothing else serialises replicas.** A marker left `Running` — by a crashed import, or by a rollout briefly running two pods — is *reclaimed*, not obeyed: the guard re-imports on anything that is not `Succeeded`. Obeying it was the old behaviour and it wedged a partition into "AlreadyRunning, 0 nodes" forever (the prod Agent/Harness/Command wedge). So two replicas on the same fingerprint can import concurrently. That is safe **only** because every write on the path is an upsert of byte-identical content — do not add a step here that is not idempotent, and do not treat "the lock protects me" as an available argument.

**The attempt** — `{Partition}/_Activity/import-{fingerprint}-{timestamp}-{rand}`, a **fresh id per run**, carrying every progress line, per-file `⚠`/`🗑` diagnostic and the run's terminal summary.

🚨 **An attempt that changed nothing is not kept** (MeshWeaver#9588). A fresh id per run means one node per run, and a diff-scoped run never reaches the short-circuit (#1326), so every push that changed nothing in a partition used to add one more attempt to its `_Activity` — without bound. Once a run concludes `Imported` with nothing written, pruned, requested, failed, preserved, blocked, refused or held (`StaticRepoImporter.AttemptChangedNothing`), its attempt is deleted as System after its terminal write settles, and the marker's summary says *nothing changed* instead of pointing at it. An attempt with any effect or finding keeps its log. Two cases are judged against the previous import. A NodeType retirement held for its instances is a finding the first time; a later run that meets only the same hold (`HeldAgainNodeTypePaths`: the type already carries the mark) leaves no attempt. And the content mirror writes every inline file on every run, so the number written says nothing: the run compares the fingerprint of the files with the one the content manifest recorded (`ContentFilesChanged`), keeps its attempt when they differ, and does not when they are the same. Files copied from another collection (`EnumerateContentImports`) are not compared. The removal is best-effort and bounded: a failed delete leaves the attempt in place with a Warning. The same model as GitSync's own unattended Activity (MeshWeaver#8020).

🚨 The split exists because a deterministic id is a *trap* for anything written many times per run. When one poisoned row sat at `import-{fingerprint}` (memex Store, 2026-08-07: v166, 16 KB, unloadable by its own hub), **every** retry re-targeted that same node and died identically — each progress write burning the full 30 s `no initial state arrived` abort — and the only way out was deleting the row by hand in SQL. Minting the attempt id fresh means a faulted attempt can never be re-targeted; keeping the marker deterministic preserves the content-addressed short-circuit that is the whole point of it (issue #919).

## Why startup, not the SQL migration

The SQL migration (`Memex.Database.Migration`) is a standalone process with **no live mesh** — it cannot post `CreateOrUpdateNodeRequest` or compute prerender through the pipeline. The portal boot **has** the live mesh, so the canonical pipeline is available there. The migration owns **schema** (DDL); static-repo **content** is owned by this startup import. The content-addressed activity is exactly what makes "runs in the portal" safe across replicas (not "runs N times").

(`DocumentationBackfill` — the old raw `INSERT … content = NULL` search-index write in the migration — is now redundant: the imported rows are content-bearing. Its content-NULL rows, if present, are refilled by the import's upsert.)

🚨 **It is NOT harmless on a DB-synced `Doc` partition (#6826).** The backfill still runs on every roll, and its `ON CONFLICT DO UPDATE` rewrites the top-level columns of the very rows the import owns — `node_type`, `name`, `version` (to 1, from any version), `last_modified` — keeping only `content`. It reads the docs with `DocumentationNodeProvider.LoadIndexableNodes()` and no hub, and that parse used to read every authored `.json` node BARE (no NodeType, no name — 19 nodes, all five Doc NodeTypes among them). So on every roll the five definition rows lost their type in the store; the change feed told every running pod's definition hub it had been retyped to "(none)"; each recycled itself (`NodeTypeRebindWatcher`), its `RecycleCascade` asked `ActivationRecycle` to recycle the type, and that request was refused as `unknown NodeType(s)` because the store said the same. The boot import then rewrote the rows (version floored to 2), so every later read found them healthy — one burst of refusals per roll, and Doc NodeType rows that never get past version 2.

- **Fixed in core:** the no-hub parse reads the node file format (`DocumentationNodeProvider.NodeFileFormatOptions`: camelCase keys, string enums), and a `.json` node that still reads without a NodeType THROWS naming the file instead of returning a bare node. `TheDocSearchBackfillKeepsDocNodeTypesTypedTest` pins both parses agreeing and the migration-shaped write keeping all five types known, with a bare row as its negative control.
- **Still owed (MeshWeaver.Plugins, `Memex.Database.Migration`):** when `Doc` is DB-synced the backfill must not write `doc.mesh_nodes` at all — the import owns those rows and `MeshNodeEmbeddingBackfill` already embeds every partition. Until then it still resets the rows' version and `last_modified` on every changed page, and its `DELETE … WHERE NOT (path = ANY(…))` prunes any `doc.mesh_nodes` row the embedded docs do not ship.

## Distributed serving (why this matters)

In the **distributed (Orleans/PG) portal, routing does not consult the in-memory `EmbeddedResourceStorageAdapter`** — so a partition that is only served from the embedded overlay 404s / hangs. The static-repo import is what makes built-in partitions (Doc/Agent/Model) **served from the DB** there. The monolith (in-process embedded routing) works either way, so the cutover is gated by `Features:StaticRepoSync:Partitions` (default `["Doc","Agent","Model"]` for the distributed portal; monolith leaves it empty and keeps in-memory serving).

## Two replicas that declare different content

Most sources mirror a commit or an assembly. A source whose content comes from the RUNNING REPLICA, its settings or the modules it loaded, says so with `IStaticRepoSource.DeclaredByReplica`. During a roll, two such replicas declare different content for one partition, and "absent from my source" is then no evidence of a removal.

**What went wrong (#10332).** A roll that changed only settings gave the new replicas another model list. Each import pruned the model only the other side declared. A watcher that restores missing models answered every prune with another import, so both sides imported about ten times a second for minutes, and every prune tore down a hub that still had messages in flight.

**The order.** Before it writes or prunes, the import records in `{P}/_Activity/import-declarations` what this replica declares, when that content was first declared, and which contributors (`IStaticRepoSource.Contributors`) it came from. Among the replicas the cluster positively knows to be running, one declaration wins: the more complete one, then the one first made later. Every other replica yields: outcome `SupersededByNewerReplica`, nothing written, nothing pruned.

The moment belongs to the content, not to the process, because nothing a replica can know orders the generations of a roll: the ReplicaSet's template hash has no order, and a rollback reuses it.

| Case | Result |
|---|---|
| Old and new replica side by side | The newer declaration wins. What only it dropped is still removed. |
| An old-generation replica is restarted, moved or added during the roll | It shares its generation's earlier moment, so it is still the older one, whenever it started. |
| Rollback | Looks the same as the row above while the replaced replicas run, so it yields, and takes over when the last of them is gone. |
| Failed roll, new replicas gone | They no longer count; the remaining ones take over again. |
| A contributor (a module) is absent on one replica | That replica never overrules a complete one, prunes nothing the contributor put there, and logs a Warning naming what is absent. |
| No cluster (monolith, tests) | No second replica, so no order and no record. |

🚨 Whoever registers such a source imports it again when the cluster's membership changes (`IClusterMembershipFeed`); without that, a replica that yielded would wait for its next start. A record that cannot be read or written, after two more attempts, makes the replica yield too (outcome `DeclarationOrderUnknown`), because importing without an order is the defect itself; only a replica the cluster knows to be its sole member imports anyway. `StaticRepoImportResult.Yielded` covers both outcomes. A replica from before this rule does not know it, so the first roll that brings the rule in is still unordered on the old side.

🚨 **`DeclarationOrderUnknown` is not a verdict, so whoever registers the source must ask again for it too, on a bounded backoff** (Systemorph/MeshWeaver.Plugins#9070). A roll can cause it by itself: the membership change that starts the import can also move the record's owner, and until a new activation answers, every read is refused `ShuttingDown` and ends in `AddressRecyclingException`. Waiting for the next membership change is not enough, because the one just seen may have been the last. The import therefore logs a recycling record as a Warning, and the owner of the source reports the Error when its own attempts are spent. Any other fault of the record is an Error here. A process that is itself leaving (`hub.IsLeaving()`) is refused every read until it is gone; it yields with a Warning, even as the last member, and its successor imports.

## Returning to a previously imported source

A source can move **B → A → B** during a rollback or a change of sealed publication. The old
`import-{B}` activity survives the A import because import history is outside the content prune.
Its success is historical evidence. Before skipping, the importer reads the current
`import-manifest` authoritatively and compares its content tokens with every requested non-empty
node path and the root. A mismatch clears any Git-diff scope and evaluates the full source with the existing conflict
policy. The manifest remains the same path-to-token map; older maps without a root entry receive
one incremental full pass before they can authorize a skip. The root is always recorded as evaluated:
`EnsureRoot` runs independently of the child Git-diff scope. Retaining its previous token after a
scoped root change would incorrectly authorize the previous root's historical marker.

`GitHubSyncService.ReconcileAtCommit` likewise evaluates the whole source, without a Git comparison
or a per-node manifest shortcut. A recorded B SHA makes the Git diff B..B empty even if the live mesh
contains A. Reconciliation preserves two-way human edits and claims; it never sets `Force`. A
subsequent ordinary import of a converged, unchanged source skips with no content writes.

**Measured failure, the public instance, 2026-09-10 UTC.** Store imported the new coupon/course-size source
at 18:55 (`Store/_Activity/9817ab34`, commit `06d8187049f38aa8831a423ed64f32965af424cb`).
A sealed-source reconciliation then imported `f4570459a34a64c4edd9b17a4a9b59a62a50165e` at
19:10 (`Store/_Activity/3f12d540`), restoring the previous source and pruning six new nodes.
At 21:07, attempts `Store/_Activity/a24af2d7` and `Store/_Activity/e348d6d8` targeted the new
Store-equivalent commit `8ee8a1928d278aa74a162353dfa663ffac44c28c` but explicitly skipped on
historical marker `Store/_Activity/import-1c252ab2c7141f07`. `_GitSync` recorded that SHA as seen,
while the actual Plugin source remained at fingerprint `cc84832d2d7d3575` and the new nodes were
absent. This is a bounded historical observation, not a claim about production after later imports
or replica turnover.

`ReturningSourceConvergesTest` drives the real GitSync service and monolith importer, substituting
only the GitHub I/O boundary. Its initial six-case matrix, before the scoped-root follow-up below,
fails on unchanged core `f1a945d5`: B → A → B returns `Skipped` (including
a root-only change); both same-SHA reconciliation cases restore the missing node but leave the
existing source stale; an ordinary import whose recorded SHA is already B skips; and explicit
reconciliation trusts a matching manifest despite measured live drift. The corrected regression
also verifies unchanged repeats and a person's two-way edit with its conflict horizon held. These checks do not establish distributed serialization between replicas that are
concurrently importing different selected publications; durable delivery still requires the intended
publication and actual final source fingerprints to agree.

**Initial local validation:** those six cases are red on unchanged core `f1a945d5` and green
with the initial correction. All 19 targeted Hosting/GitSync cases and 51 existing Graph importer cases pass.
Release builds of the touched projects and test dependencies report zero warnings and errors.
The regression reads actual node content and checks written/pruned paths; it does not assert only
on the sync SHA or on a success message. Production acceptance remains a separate release step.

**Scoped-root follow-up:** `ScopedRootChange_CannotLeaveThePreviousRootsMarkerCurrent` fails on
`7aac375b`: a full B import, followed by A with only `index.json` in the Git diff, writes root A but
retains B's root token; returning to B skips and leaves the actual root at A. Recording the root's
current token independently of the child scope corrects this. The test checks actual root content
and the subsequent ordinary zero-content-write repeat. The new case is red on `7aac375b` and green
with the correction. This follow-up expands `ReturningSourceConvergesTest` from six to seven
executed cases; all 20 targeted Hosting/GitSync cases pass on the corrected source. The initial
six-case and later scoped-root red receipts describe separate validation runs.

**Review controls, 2026-09-11:** a `Versioned` source's revision changes the partition fingerprint;
the manifest deliberately stores authored-content tokens. The new
`VersionOnlySourceRevision_DoesNotRewriteIdenticalContentOrTheOwnerClock` case passes on unchanged
`f1ce3394`: importing identical content at revisions 42 → 43 → 42 → 43 preserves both the content
and the mesh owner's node version. A source revision alone must not manufacture a content write.

The separate `EmptyPathIgnoredByTheFingerprint_DoesNotInvalidateTheCurrentManifest` case exposes
a real mismatch on that same baseline: the fingerprint and manifest writer omit empty paths,
while the returning-source comparison included one. An otherwise unchanged repeat returns
`ImportedWithContentErrors` instead of `Skipped`. Applying the same non-empty-path filter to the
comparison keeps those three decisions consistent. Its comparison map and the test fixture's
source list use immutable collections (correction commit `6dae9421`). All nine cases then pass: the previous seven plus these
two review controls. The 25 existing conflict-policy, scoped-marker and sync-mode cases also pass.
Strict Release `Hosting.Test` and `Graph.Test` builds report zero warnings and errors.
The distinct baseline and corrected receipts are
`/tmp/core3991-review-results/core3991-review-before.trx` and
`/tmp/core3991-review-results/core3991-review-final.trx`; the existing controls are in
`/tmp/core3991-review-results/core3991-review-graph.trx`. The review baseline executes the two new
controls: the version-only case passes and the empty-path case fails.
The strict `Documentation.Test` build and 12 release-note, link and embed integrity cases also pass;
their receipt is `/tmp/core3991-review-results/core3991-review-doc.trx`.

**Removal review:** adding the root to the manifest does not make it a prune candidate. `Run` reads
existing **descendants**, and `ComputePrunableNodes` filters that existing set; manifest keys only
narrow ownership in Additive mode. Claims, incomplete-listing refusal, protected local edits, held
NodeTypes and their source subtrees retain their existing guards. Removing an entire compiled
source partition still uses the independent `Admin/_SourceOwnedCatalogs` registry. Removing its
root index file instead restores the standard synthesized root; it does not remove the partition.

A separate pre-existing boundary remains outside this fix: `Run` derives touched partitions solely
from the current child nodes. If a source removes its **last** child, that list is empty and the
existing-subtree read is empty, so old children are not presented to the prune. The root-inclusive
manifest does not introduce that omission or repair it. This is a source-path finding; no new
runtime test or production claim accompanies it here.

**Integration review, 2026-09-10:** main `89c914b64e6b5ff4c70f36de8604ac84c7c6e29b` changes
`DataExtensions` and read-visibility tests through #3976; PR #3981 head
`b7d011dd2cddb5c105e87c77420fc519d2575938` adds the content-workflow admission gate and adjusts
its webhook fixtures. Neither changes this patch's importer/service/test files. The complete
importer patch, including the scoped-root correction, applies cleanly to each tree and their clean combined tree
`58d388500f458e2a51ba38d4314b7a1e83585be0`, checked with a temporary Git index without changing
any checkout. The two fixes govern different decisions: #3981 determines which CI completion may
request an import; this fix determines whether the requested source is already present.

After the coordinated release hold is lifted, transplant both importer commits in order onto a
fresh checkout of the then-current main; do not cherry-pick only `7aac375b` and lose the scoped-root
correction. Re-read main and the owner's final source first, preserve #3981's workflow-path fields
in the existing webhook fixtures, and rerun the Hosting/GitSync regression selection, Graph importer
selection and documentation/reactive guards on the combined tree. A clean patch application is not
a compiled or tested integration receipt. Ship through the normal core/CD and sealed-publication
workflow; verify the selected publication plus actual Store source/compiled fingerprints after
normal reconciliation. No force import or conflict-policy bypass is part of the transplant.

## 🚨 A CONTENT verdict is final for its fingerprint; a transient failure is not

The marker at `{Partition}/_Activity/import-{fingerprint}` is content-addressed, so the fingerprint
**is** the idempotence key. Re-running at the same fingerprint re-reads the same nodes and re-derives
the same answer — which means re-running is only ever meaningful when something *outside* the content
could have changed.

The skip arm used to recognise `Succeeded` and nothing else, so every non-green verdict re-imported
in full on every trigger. Measured on the public instance (2026-09-02, #3146): **19 complete
passes in 3 h**, each ≈425 identical `InvalidOperationException`s — *"A 'Space' owns its partition,
so it must be top-level"*, *"NodeType 'Northwind/Article' is not registered"* — plus a NodeType
compile of the same sample tree each time, on a portal already at 8/8 replicas. The trigger was a
webhook per green core CI run.

So the outcome now distinguishes **why** a pass failed:

| outcome | lock status | next trigger at the SAME fingerprint |
|---|---|---|
| `Imported` | `Succeeded` | skips |
| `ImportedWithContentErrors` | `Failed` | **re-imports** — but issues no write for the refused node |
| `ImportedWithErrors` | `Warning` | re-imports |
| `ImportedWithRefusedContent` / `ImportedWithBlockedCreates` | `Warning` | re-imports |

🚨 **That `ImportedWithContentErrors` row changed, and the argument above is the reason it had to.**
Until 2026-09-16 it read *"**skips**, logging the recorded verdict"* — the whole PARTITION skipped,
on a marker written because a content verdict was earned. But a content verdict is earned by a
**node**, and `ImportedWithContentErrors` means *"every failure was deterministic"*, not *"everything
failed"*: forty files can land and one be refused. Recording that as a verdict about the partition is
what froze `Hosting` out of the control instance over a single unstorable byte, with the next
import answering *"an earlier FULL import already recorded this exact content"* about content it had
lost. The refusal is now remembered **per node**, in the import manifest, so the failing write is
still never re-issued — #3146's measurement is unchanged — while the rest of the partition is
evaluated again. Full account:
[A Content Verdict Is Per Node](/Doc/Architecture/AContentVerdictIsPerNode).

`ImportedWithContentErrors` is reached only when **every** failure in the pass was a content verdict
(`StaticRepoImporter.IsContentVerdict`), and that is decided on the owner's **structured**
`NodeUpsertRejectionReason`, never on the exception type:

| reason | deterministic? |
|---|---|
| `InvalidPath`, `InvalidNodeType`, `ValidationFailed`, `Unauthorized` | **yes** |
| `Unknown`, `PatchFailed` | no — retryable |

🚨 The type cannot be used for this. `Upsert` wraps **every** failed `CreateOrUpdateNodeResponse` in
one `InvalidOperationException`, and `Unknown` is where *"Persistence read failed: …"* and *"Inner
CreateNode faulted: …"* land — a store that was briefly unreachable, wearing the same exception as a
rule refusal. A first draft of this classifier keyed on the type and would have marked those final;
that is #3101's freeze, re-introduced by the fix for #3146. `Upsert` therefore throws a typed
`UpsertRefusedException` carrying the reason. **One** retryable failure among the pass's failures
keeps the whole pass on the ordinary `Warning` arm.

**Known residual:** a validator that *throws* — including one whose own dependency is briefly
unavailable — is mapped to `ValidationFailed` before the response is built, so it records as final.
The importer cannot separate that from a rule refusal; the place to fix it is the validator contract
(an unavailable dependency should surface as unavailable, not as a refusal). Pinned, so it is not
rediscovered as a surprise, by `FailedImportIsNotRetriedAtTheSameFingerprintTest`.

🚨 Getting that backwards is the more expensive mistake, and it has a number: #3101, a Space frozen
out of the mesh by a green marker nobody re-examined. That is why this is an allow-list of
verdict-shaped faults rather than "anything that is not obviously transient".

The verdict is carried in `ActivityLog.ReturnValue` as `{"outcome": "…"}` — **structured, not parsed
out of the summary line**. A skip decision that read a log message would start silently re-importing
forever the first time somebody re-worded it. `Force` still re-runs regardless; a changed
fingerprint re-runs by construction, because the fingerprint is the marker's id.

## Import / export symmetry

**There is no static-repo exporter in `src/`, and nothing gates the two directions against each
other.** No code writes a `{Partition}/_Activity/export-…` node, and no code checks for an in-flight
`import-*` / `export-*` before starting — consistent with the marker not being a lock (above).
Mesh → repo today is [GitHub Sync](/Doc/Architecture/GitHubSync), which is a separate mechanism with
its own bookkeeping, not the mirror image of this importer. If you add an exporter, do not assume a
mutual-exclusion gate exists to inherit; there is none to inherit.

## Reuse map (do not re-invent)

| Need | Existing piece |
|---|---|
| Upsert one node (create-or-update) | `CreateOrUpdateNodeRequest` (the single canonical verb) |
| Copy/import an existing **mesh** subtree (node + children + satellites) as an activity | `NodeCopyDispatchRequest` + `NodeCopyHelper.CopyNodeTree` (`Force` = overwrite/full-replace) |
| GUI import / copy / export | `ImportLayoutArea` (Import menu: namespace + Mesh Node/File/Folder), `CopyLayoutArea`, `MarkdownExport` |
| Activity node + state machine | `ActivityLog` / `ActivityStatus` / `hub.WatchControlPlane` ([ActivityControlPlane.md](/Doc/Architecture/ActivityControlPlane)) |
| Start/log/finish an activity | `NodeTypeCompilationActivity.Start/AppendLog/MarkSucceeded/MarkFailed`; `Complete(status, messages)` for an **atomic** terminal-status-plus-log write |
| A dedicated reachable hub for off-router bulk work | `GetHostedHub(new Address(type, meshHub.Address.Id), …RegisterStream…)` + `AddStreamRoutedAddressType(type)` — the cache-hub / import-hub pattern ([MeshNodeStreamCache.md](/Doc/Architecture/MeshNodeStreamCache)) |
| Enumerate embedded doc nodes (with content) | `DocumentationNodeProvider.LoadIndexableNodes(jsonOptions)` — **pass the hub's `JsonSerializerOptions`** (camelCase + polymorphic `$type`), else `.json` nodes deserialize bare |
| Prerender markdown | `MarkdownContent.Parse(content, path, path).PrerenderedHtml` |

`ImportNodesRequest` (in `ImportDeleteRequests.cs`) is **dead/unimplemented** — do not use it; this pattern supersedes it.

## Status

Shipped and enabled for `Doc` / `Agent` / `Model` on the distributed portal. The migration backfill is superseded (content-NULL rows are refilled by the import).

## Invariants (tested — `StaticRepoImporterTests`, `PartitionSourceFingerprintTests`)

- Fingerprint is **order-independent** and changes on add/remove/modify.
- Import materializes children **with non-NULL content + `PreRenderedHtml`** (round-tripped from PG) and a `namespace=""` `Space` root.
- Only the **lowercased** partition schema is provisioned — never a verbatim/capital ghost.
- A **changed** source re-imports and **increments the Version** of updated nodes (the canonical-upsert guarantee).
- An import over a **content-NULL row refills its content** (the migration-backfill shadow case).
- A node absent from the source is pruned only when the source **previously owned** it (the prior import manifest), in `FullReplace` and `Additive` alike — a node created at runtime survives (policy `prune-requires-provenance`); `UpsertOnly` prunes nothing (`StaticRepoImporterSyncModeTest`, `ARuntimeNodeSurvivesAnImportTest`).
- A **NodeType definition that still has instances is held, not pruned** — kept, stamped `pendingRetirement`, counted as preserved (not converged) — and **is pruned by the next import once the instances are gone**; a type with no instances is pruned on the first pass (`ImportDanglingNodeTypeTest`).
- Re-run with an unchanged source is a **no-op** (fingerprint short-circuit).
- The import runs on the **dedicated `import/{meshHubId}` hub**, not the root mesh hub — the bulk create/upsert traffic never touches the router (verified end-to-end by `OrleansStaticRepoImportTest` / `OrleansContentImportSyncTest`, which complete only because the import hub is reachable).
- A **single node failing does not abort the import**; it logs a `⚠` line and the activity ends **`Warning`**, not a green `Succeeded`.
- A first import of a whole partition costs **⌈n ÷ 25⌉ write requests, not n** — and a node the batch cannot carry (a satellite) or that a validator refuses is routed around it / re-run individually, so it is still named and everything else still lands (`StaticRepoImportBulkWriteTest`).
