---
Name: Content Indexing Activation
Category: Architecture
Description: Everything that must be true before a mesh actually indexes its content, and the four ways it can be configured correctly and still index nothing — each one measured on a live portal, each one green while it fails.
Icon: Search
---

# Content Indexing Activation

Content indexing is easy to configure and easy to believe you have configured. This page is the
end-to-end chain, written after a live investigation in which **every layer reported success and
nothing was indexed**. It complements [Vector Search](/Doc/Architecture/VectorSearch) (which explains how the query
routes) by answering the prior question: *why is there nothing in the index to route to?*

## The one honest signal

`search_chunks` tells you in one line, and it is the only place in the stack that does:

```json
{"searched": false, "error": "search-not-performed",
 "message": "Content indexing is not active on this deployment: … no embedding provider —
             Embedding:Endpoint plus Embedding:ApiKey for the cloud provider"}
```

🚨 **`"searched": false` is a FAILED sweep, not a clean one.** The envelope deliberately carries no
`count`, precisely so an absent field cannot be misread as "no matches". Treat it the way you would
treat a compiler that did not run.

## The chain, and where each link breaks silently

Indexing activates only when **all three** hold: a mesh database connection string, the
`ContentCollections.Indexing.PostgreSql` module landed, and an **embedding provider** registered.
Two of the three announce themselves. The third is where the failures live.

### 1. The provider is not registered → nothing is ever written

`AddEmbeddings` registers nothing when `Embedding:Endpoint` is empty, and the storage adapter then
substitutes `NullEmbeddingProvider`, which returns `null` and leaves `mesh_nodes.embedding` NULL.
Nothing errors. Every free-text query quietly takes the ILIKE path and matches nothing.

`EmbeddingCapabilityReporter` exists for exactly this and logs the decision at startup — read it
before believing a deployment is indexing:

```
Semantic (vector) search DISABLED — no Embedding:Endpoint is configured.
```

### 2. The model and the column disagree → it fails at FIRST INDEX

The pgvector HNSW index tops out at **2000 dimensions** for the `vector` type. `text-embedding-3-large`
returns **3072** and cannot be indexed; `embed-v-4-0` returns **1536** and can. The pairing looks
correct in config and in the vault, and fails only when the first row is indexed — the worst possible
place to discover it.

### 3. The provider is registered but sends the wrong request shape

Measured on one Azure AI Services resource, 2026-09-06 — the same endpoint, the same key, two models:

| model | `input` as bare string | `input` as array | dimensions |
|---|---|---|---|
| `text-embedding-3-large` | 200 | 200 | 3072 |
| `embed-v-4-0` | **422** | 200 | 1536 |

So a provider that sends a bare string works with the model that cannot be indexed and fails with the
model that can. Through the portal this surfaced as an unhandled `HttpRequestException: 400`, which
is *better* than the silent cases only because something threw.

### 4. The provider works, and the back catalogue is still empty

A node's vector is computed **at write time**. On the day you switch a provider on, every row written
before that has a NULL embedding, and one job fills them in: `MeshNodeEmbeddingBackfill`, which runs
inside the **migration**, walks every schema holding `mesh_nodes`, reconciles the column to the
provider's dimension, and embeds every NULL row.

The migration must therefore have the *same* embedding configuration as the portal. When it does not,
it does not fail — it skips, and reports success:

```
[DocBackfill] 1242 documentation pages found (embeddings OFF — FTS only)
[DocBackfill] done: 161 upserted (0 embedded), 1081 unchanged, 1242 total
[EmbeddingBackfill] no embedding provider configured — skipped (hybrid/FTS search only)
Database migration completed. Version: 55
```

Hybrid recall softens this — a bare-text query ORs in a lexical `LIKE` on name/id/description, so
un-embedded rows do not vanish — which is also why the gap is easy to miss: search still returns
*something*, just never anything semantic.

## Two traps that produce a half-configured fleet

**A vault object added to a live SecretProviderClass reaches only pods that start afterwards.**
`envFrom` is resolved once, at pod start; the CSI driver refreshes the synced Secret on its own
rotation poll. Two pods of one ReplicaSet — same spec, same image — disagreed:

```
…-k8qlc  start 18:54:57Z   Embedding__ApiKey ABSENT
…-xzp5d  start 18:57:30Z   Embedding__ApiKey PRESENT
```

Half the replicas could index and half answered `searched:false`, which reads as an intermittent
feature rather than a configuration error. **After adding a vault object, roll the deployment** so
every replica re-resolves `envFrom`; a green deploy does not imply it.

**The `ApiKey` is optional for the OpenAI-compatible provider.** Without one it sends a dummy bearer,
so configuring `Provider`/`Endpoint`/`Model` *without* the key is worse than configuring nothing: a
provider registers, every call 401s, and the backfill logs-and-skips per row — still green, still
nothing embedded.

## Ordering

1. Land the fix your model needs **in the deployed image** before creating the vault key. A key that
   arrives first turns a clean "not active" envelope into a live exception on every query.
2. Give the **migration** the same `Embedding__*` config and the same key route as the portal.
3. Roll so every replica re-resolves `envFrom`.
4. Backfill: node vectors come from the migration's `MeshNodeEmbeddingBackfill`; **content chunks are
   separate** and are driven from the portal — Settings → Content Indexing → *Re-index all content*
   (`ContentIndexingObserver.ReindexAll`). Indexing is otherwise change-driven (`OnUploaded`), so
   existing files are never picked up on their own.
5. Verify with `search_chunks`: `searched:true` and real hits. Nothing else in the stack is evidence.

🚨 `ReindexAll` anchors its activity at `PartitionOf(collectionPaths.First())`, so collections must be
grouped **by partition** — one activity per partition, never one global call. A Space's collection
path is `{spacePath}/content`.

## What a bulk write announces

An upload through the file browser is announced per file (`IContentUploadObserver.OnUploaded`, raised by
the caller). A write through the gated `SaveContentFile` verb — the MCP/API `upload`, a kernel script, the
chat composer, a cloud sync, the image editor, mail-copy attachments — is announced by the OWNING hub once
the file committed (table below), so no writer of the verb can forget it. Until 2026-12 only
`MeshOperations.Upload` raised the seam, from its own side, and every other `SaveContentFile` writer stored
bytes that never got a `Document` (MeshWeaver.Plugins#7873). The paths that write MANY files at
once announce **once per write** instead, through `IContentUploadObserver.OnFilesWritten(collectionPath,
filePaths)`, raised by the collection after everything has committed and under the writer's identity:

| Write | Raised by | One announcement covers |
|---|---|---|
| Collection→collection import (`ImportContentRequest`) | the import handler, after the last copy | every file the import copied |
| Repository/GitSync content mirror (`SyncContentFilesRequest`) | the producer (`SyncContentFilesBuilder.Post`), once its last delivery answered success — the shape `MeshOperations.Upload` already has | every file the SYNC carried, however many deliveries the producer split it into; the paths travel on no delivery, so the announcement costs no payload budget |
| `IFileContentProvider.SaveFileContent` (AI file writes, data-extension writes) | `FileContentProvider`, after the save | the one file |
| `SaveContentFile` (`SaveContentFileRequest`, inline or staged) | the owning hub's handler, after the file committed, as the delivery's identity | the one file |
| A node picture (`NodeImageUpload.Replace`) | after the node points at it | the one new picture (every upload is a fresh generated name) |

🚨 **Once per write, never once per file.** A boot re-import re-sends every content file of a
repository, and the content index opens an activity per announcement, so a per-file raise would turn
every boot into the node-CRUD burst [Content Route 503](/Doc/Architecture/ContentRoute503) describes (Cause B). The
observer receives the whole set and decides what changed; the content index's observer
(MeshWeaver.Plugins) opens ONE indexing activity for the files whose bytes it does not already hold,
and none at all when a re-import changed nothing. A refused write announces nothing, and a split sync
whose later delivery is refused never announces the files its earlier deliveries wrote — the daily
backfill (MeshWeaver.Plugins `Indexing/ContentIndexingCoverage`) picks those up. The default
implementation is empty, so an observer that does not care about bulk writes is unchanged. Proven by
`ContentBulkWriteAnnouncementTest` and `PictureUploadIsAnnouncedTest`.

## What a delete removes

Indexing is change-driven in BOTH directions. `ContentCollection.DeleteFile` — the surface every
delete path ends in: the file browser, the `content:` unified-reference delete, staging, node-image
replacement and import pruning — raises `IContentUploadObserver.OnDeleted(collectionPath, filePath)`
after the provider delete succeeds; `DeleteFolder` lists the files below the folder first and raises
it once per file. The path pair has the upload's shape (`{Address}/{Name}` via
`ContentCollection.QualifiedPath`, root-relative file path with forward slashes), so a delete names
the same index entry the upload created, and it is raised under the deleting user's identity.

The indexing module's observer answers it by removing the file's chunks and hash row
(`ReplaceFileChunks(…, [])`) and its `Document` node at `{collection}/_Documents/{slug}` — chunks
first, because they are what search serves. Before this seam existed a deleted file's text stayed
retrievable through `search_chunks` (MeshWeaver.Plugins#2605).

🚨 Two limits remain. A file removed **outside** the platform (straight from disk or blob storage)
raises nothing — the change monitor only ingests creations and edits. And files deleted before the
seam shipped keep their stale index entries until they are removed by hand
(`ReplaceFileChunks(collection, file, [])` plus deleting the `Document` node); re-index-all does not
reconcile deletions.

## Why an inert index can also be a *delivery* problem

Everything above assumes the portal can adopt what the registry publishes. When bundles are **not
sealed for the framework identity an instance runs**, the instance adopts nothing and recompiles
every NodeType at boot from mesh source — visible as
`N adoption attempt(s), 0 assembly/assemblies adopted, N MISS(es)`. Any drift in that source then
becomes a compile error, the `nodetype_bake` health check refuses readiness, and the instance cannot
take a new image at all — including one carrying the embedding fix. At that point the indexing
problem is downstream of a delivery problem, and no amount of `Embedding__*` config will move it.

See [Module Versioning](/Doc/Architecture/ModuleVersioning) for what sealing means, and
[Vector Search](/Doc/Architecture/VectorSearch) for the query side.
