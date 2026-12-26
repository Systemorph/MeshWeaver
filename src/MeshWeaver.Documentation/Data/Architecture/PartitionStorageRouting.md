---
Name: Partition Storage Routing
Category: Architecture
Description: How MeshWeaver decides which storage adapter / schema / table an object lives in — partitions exist only for queries and object-mapping; schema creation is gated to partition-owning NodeTypes (User, Space)
Icon: Database
---

# Partition Storage Routing

A **partition** is a unit of physical storage isolation. On Postgres it is a **schema** (`{partition}.mesh_nodes` + satellite tables). Partitions are NOT a pervasive abstraction the rest of the system reasons about — they matter for exactly **two** things, and everything else is derived from NodeType configuration.

## Partitions matter for two things

### 1. Queries — fan to every adapter; absent partition → empty
A query is sent to **every** storage adapter. There is **no fan-out decisioning** in the query provider (no "which schemas, pin-vs-fan-out, satellite-vs-mesh_nodes" branching). Each adapter answers for its own data; **if the partition it would read doesn't exist, it returns an empty result** (Postgres `42P01` → empty), never an error and never a slow tree walk. The union of the adapters' answers is the query result.

**One read asks fewer: path resolution** (`PathResolutionService`, every routed message and page load on a cache miss; MeshWeaver#10279). It asks for the deepest node among the prefixes of one path, so it waits only for query providers that can change that answer:

- A provider whose `IMeshQueryProvider.Matches` excludes **every prefix** of the path is not asked. The rule sees all prefixes, not only the partition, because a provider may own a folder (`{owner}/_Mailbox/…`).
- A row at the full path ends the read. Nothing can be deeper.
- An ancestor alone is **not** an answer while a provider that may hold the path is outstanding. Every provider is asked when none claims the path, when the path is a bare partition name, and whenever a rule throws.

So `Matches` must return `true` for any prefix a provider could hold a node at or below. A rule that is too narrow makes that node resolve to its ancestor.

### 2. Mapping an object to its storage adapter — longest-prefix-match wins
To route a single object (read/write/create) to its owning storage adapter, there is **no registry and no NodeType→schema map**. Routing is purely data-driven:

> **Ask every storage adapter for its longest stored path `P` that is a prefix of the target path (the target *starts with* `P`), ordered by length descending. Across all adapters, the adapter with the maximum matching-prefix length wins** — it owns the target path and persists/reads it. (This is `IStorageAdapter.FindBestPrefixMatch` fanned across every adapter, picking the max.)

The winning adapter is simply the one already holding the closest ancestor of the path. A partition root (`rbuergi`) is held by that partition's adapter, so `rbuergi/_UserActivity/x` longest-prefix-matches it and routes there. **If NO adapter has a matching prefix**, nothing owns the path — a read returns empty and a write is refused (unless it is a partition-owning create, below).

The create/read logic layered on top:

- **(a) Create of a partition-owning object** — if the object's NodeType is configured to own a partition (see below) and the operation is *create*, the storage adapter **creates the partition** (the schema + its tables) and **makes the creator the Admin** of that partition. Partition creation happens *here and only here* — never lazily on an arbitrary write. After this, the new partition root exists, so subsequent writes under it prefix-match the new adapter.
- **(b) Lookup** — if the partition exists (an adapter prefix-matches), continue the query against it; otherwise return empty.
- **(c) Find the table to persist within the winning schema** — the **top-level path segment is the partition (schema)** (= the winning adapter). The **table** within that schema is resolved in this order (`PostgreSqlStorageAdapter.ResolveTable`): **path-suffix match first** (`PartitionDefinition.ResolveTable(path)` against `TableMappings` — `_Thread` → `threads`, `_Access` → `access`, …), then — only when the path doesn't match a satellite mapping and the write carries a `nodeType` — **`ResolveTableByNodeType(nodeType)`** (reads the NodeType's declared `StorageTable`), else the partition's primary `mesh_nodes` table. The declarative goal is for `NodeTypeDefinition.StorageTable` to become the sole routing source (see "What this design removes" below); today path-suffix matching is still the primary mechanism.

> **Invariant: it is always clear who saves where.** Schema + table are a deterministic function of the object's path (+ NodeType for the fallback) and its top-level partition. **If the partition does not exist, the write is refused** — the storage layer never conjures a schema for an unrecognised path segment. (This is the root-cause fix for the schema-corruption where any path segment — NodeType names, reserved words, request URLs — spawned a ghost schema.)

## NodeType configuration (the source of truth)

Each NodeType declares its storage shape **once, on its NodeType definition** (its `NodeTypeDefinition` content, set in the type's builder — e.g. `SpaceNodeType`, `UserNodeType`, `UserActivityNodeType`). This is implicit, type-level info — NOT a per-instance `MeshNode` property and NOT a hard-coded central dictionary or temporary registry.

**On create, the NodeType definition is loaded and consulted directly.** A `CreateNodeRequest` ships the node (including its NodeType); the create path loads that NodeType's definition and reads off it whether the type owns a partition / which table it persists to / etc. There is nothing to look up in a side registry — the NodeType definition node is the single source, read on demand. (Routing of *existing* objects, by contrast, needs none of this — it is the longest-prefix-match in §2.)

| NodeType | Configured as | Result |
|---|---|---|
| `Space` | **owns a partition** | top-level Space → its own schema; creator becomes Admin |
| `User` | **owns a partition** | top-level User → its own schema; creator becomes Admin |
| `UserActivity` | **owns a table** | stored in its own satellite table inside the owning partition's schema |
| `Thread` / `ThreadMessage` | owns a table | satellite table (`threads`) |
| `AccessAssignment` | owns a table | satellite table (`access`) |
| *(default)* | — | the partition's primary `mesh_nodes` table |

The hard-coded static `PartitionDefinition.StandardTableMappings` / `NodeTypeToSuffix` dictionaries are **already gone** — the defaults now come from the configurable `SatelliteTableMapping.Defaults`, surfaced as `PartitionDefinition.DefaultSegmentTableMappings()` (segment → table) and `DefaultNodeTypeTableMappings()` (nodeType → table). What remains is the `_Thread`/`_Access`/… **path-suffix** matching being the primary router input: the goal is for a node's storage table to come from **its NodeType's configuration** rather than the shape of its path, so adding a new satellite type is a one-line configuration on that NodeType — no central map to edit, no router branch to add.

## The only framework partitions: `public`, `admin`, `auth`

Beyond per-User/Space partitions, the clean model keeps exactly three system schemas, all created **eagerly by the migration** (never lazily, never by an app write):

| Schema | Purpose | Who writes |
|---|---|---|
| `public` | shared tables + central main-node index + the `ensure_partition_schema` stored proc | migration |
| `admin` | version tracking + global catalogs (agents / models / roles) | system, via normal persistence |
| `auth` | access-object lookup **mirror** (User/Group/Role/VUser/ApiToken/Space rows) | **trigger only — application code NEVER writes to `auth`** (`PartitionWriteGuardValidator` rule 1 blocks it). The V27 `mirror_access_object_to_auth_schema` trigger populates it; the schema is provisioned at portal boot by `PostgreSqlPartitionSubscriptionHostedService` (it provisions every registered framework partition), so the trigger has a destination before any user write. **NOT created by the migration's `SchemaInitialization`** — doing so made `auth.mesh_nodes` exist before the fresh-DB check, which mis-classified a fresh DB as non-fresh and ran the legacy `user`-schema repair chain (V05+). |

**Legacy partitions are gone (full cut).** `Portal` / `Kernel` session partitions are removed — compilation / script execution is an **Activity** in the owning partition's `activities` table, not a `kernel` schema (the standalone `kernel/*` address was retired; the kernel runs inside the Activity MeshNode hub). The global `_Access` / `_Activity` / `_UserActivity` / `_Thread` satellite partitions and their global `AccessAssignment`s are removed too: per-partition `_Access` holds grants, and the system identity gets `Permission.All` from the `PermissionEvaluator` fast-path (no data-model grant). `DefaultPartitionProvider` now seeds only `Admin` + `Auth`.

**Content partitions materialized from a static repo** — `Doc` (embedded documentation), sample graphs, seed data — are populated *into* their partition (content + prerender, **served from the DB**, not an in-memory overlay) by the [Static-Repo Import](/Doc/Architecture/StaticRepoImport) pattern: a content-addressed `Activity`, idempotent via a source fingerprint, run once per content-version. The authored files on disk are the **source**; the partition rows are the **serving copy**.

## Implementation status (2026-06-05)

**Done (the ghost-schema corruption fix):**
- `NodeTypeDefinition.OwnsPartition` / `StorageTable` — the declarative, type-level config (set on `Space`, `User`; `StorageTable="user_activities"` on `UserActivity`).
- `OwnsPartitionProvisioningValidator` — the **one** schema-creation trigger. Reads `OwnsPartition` off the NodeType definition (via `FindStaticNode`), requires top-level, and provisions before the root write. Replaces `SpaceTopLevelValidator` (deleted) and User-onboarding's reliance on lazy create. Registered centrally in `AddRowLevelSecurity`.
- `IPartitionStorageProvider.EnsurePartitionProvisioned` — reactive (`IObservable<Unit>`), promise-cached per schema, bridged through a per-adapter `IIoPool` (`pg:Postgres`, cap 1). **No `Observable.FromAsync`** (see [ControlledIoPooling](/Doc/Architecture/ControlledIoPooling)).
- `PostgreSqlPathRoutingAdapter` — the lazy `EnsureSchemaForPartitionSync` is **deleted** from both write paths (`RouteWrite` + `CreateAdapterForTable`). A write to an unprovisioned partition now faults `42P01` ("no partition, no write") instead of conjuring a ghost schema.
- The retired `User` partition is refused before the store sees it. A System create under `User/{id}/…` passed the write guard and surfaced as an unexplained `42P01 relation "user.mesh_nodes" does not exist` (MeshWeaver#9123). `PartitionWriteGuardValidator` now refuses it with a message naming the partition, but only when every writable provider answers that `User` does not exist. A store that still holds the legacy layout, or cannot tell, keeps accepting the write.
- `auth` + `system_access` provisioned at portal boot by `PostgreSqlPartitionSubscriptionHostedService` (NOT the migration — see the `auth` row above and the fresh-DB note below). System-identity activity tracking suppressed (it would otherwise write a `system-security` ghost partition).
- **Fresh-DB migration must fast-forward.** `MigrationRunner` skips the legacy `user`-schema repair chain (V05/V10/V14/V15/V17/V18/V20/V22/V25/V27/V31 — all reference the long-gone `user` schema) when `SchemaInitialization.DetectFreshDbAsync` reports no CONTENT partition schemas. Framework schemas (`admin`/`auth`/`system_*`/`portal`/`kernel`) are excluded from that count so they can never make a fresh DB look non-fresh. V05's backfill, if it does run, sources Users from the `public.top_level_index` matview (not `"user".mesh_nodes`) and writes the self-grant into the user's own partition.

**Pedestrian query-provider retirement (partial, done):**
- The pedestrian `StorageAdapterMeshQueryProvider` no longer serves the storm-relevant shapes for partitioned Postgres: **unscoped/wildcard** → native cross-schema fan-out; **scoped primary (`mesh_nodes`)** → `PostgreSqlPartitionedMeshQuery` delegates to a per-schema `PostgreSqlMeshQuery` over the **cached** adapter (live deltas + the storm-causing `ListChildPaths` scope-walk removed). Gated by `StorageAdapterQueryProviderOptions.DeferToNativeProvider`.
- **Scoped SATELLITE reads** (`_`-prefixed segment / satellite nodeType) are deferred too: the per-schema delegate serves them live (Plugins `SatelliteSyncedInitialTests` — the old "Initial under-returns" claim was the access filter dropping rows for an `Anonymous` caller). Keeping them on the pedestrian was not harmless: its walk cannot see satellite tables, and on a large partition it flooded the shared `pg-read:` pool — see [Query fan-in stall terminal](../QueryFanInStallTerminal) → "Head-of-line starvation of pg-read by the pedestrian satellite walk". Only scoped `source:activity`/`accessed` stay on the pedestrian (the Snowflake fan-out answering them is one-shot), and its walk is now bounded (`WalkConcurrency`).

**Still design / migration debt (the broader query redesign, tracked separately):**
- Retire the pedestrian for scoped `source:activity`/`accessed` too (needs a live native answer on Snowflake) — then the pedestrian walk serves no partitioned shape at all.
- Longest-prefix-match cross-adapter routing (§2) — `FindBestPrefixMatch` exists; the PG router still resolves by first-segment.
- Retiring **path-suffix matching** in favour of reading `StorageTable` everywhere. (The static `NodeTypeToSuffix` / `StandardTableMappings` dictionaries are already deleted — `SatelliteTableMapping.Defaults` replaced them — but `PartitionDefinition.ResolveTable(path)` still matches the path suffix first, and only falls back to `ResolveTableByNodeType`.)
- SQL-side hybrid scoring: cross-schema text scoring is in (`9bdc64ef6`); vector term + single-schema `GenerateSelectQuery` score column remain.
- Query fan-to-all replacing `NeedsFanOut` / `ResolvePinnedPartition` / `EnumerateFanOutAsync`.
