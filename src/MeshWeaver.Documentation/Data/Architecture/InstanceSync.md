---
NodeType: Markdown
Name: "Instance Sync — bi-directional space replication between MeshWeaver instances"
Abstract: "Replicate a Space to another MeshWeaver instance and keep syncing changes as they happen, SharePoint-style. The sync registry lives at {space}/_Sync/{sourceId}; each registration carries a durable change manifest that accumulates while the remote is unreachable and drains on reconnect. The registering instance is the sync CLIENT for both directions — push (change feed → manifest → remote MCP surface) and pull (periodic reconciliation sweep) — so the remote stays passive."
Icon: "<svg viewBox='0 0 24 24' xmlns='http://www.w3.org/2000/svg'><rect width='24' height='24' rx='4' fill='#1565c0'/><path d='M7 9a5 5 0 0 1 9.6-1.5M17 15a5 5 0 0 1-9.6 1.5' stroke='white' stroke-width='2' fill='none' stroke-linecap='round'/><path d='M16.5 4v3.5H13M7.5 20v-3.5H11' stroke='white' stroke-width='2' fill='none' stroke-linecap='round' stroke-linejoin='round'/></svg>"
Authors:
  - "Roland Buergi"
Tags:
  - "Architecture"
  - "Sync"
  - "Replication"
  - "Federation"
---

> **Read first:** [Asynchronous Calls](/Doc/Architecture/AsynchronousCalls) (everything here is reactive, IoPool-bounded) and [Access Context Propagation](/Doc/Architecture/AccessContextPropagation) (worker writes run as system). The GitHub counterpart of this feature is the GitSync engine; instance sync reuses its config-satellite and settings-tab shape.

## What it does

From any Space's **Settings → Instance Sync** tab, a Space admin adds a *syncing party*: the URL
of another MeshWeaver instance plus an ApiToken issued there. The Space is replicated to the
remote instance, and from then on changes keep syncing as they happen — like syncing a
SharePoint library. If the other instance is down, changes **accumulate** in a durable manifest
and are applied when it can be reached again. The tab lists every syncing party with its live
status, and each party can be paused (`Active` off), poked (`Sync now`) or removed (cancel).
The same sources also appear on the platform-admin **Partitions** page through the
`IPartitionSyncSourceProvider` seam (kind: *Remote Instance*).

## The registry: `{space}/_Sync/{sourceId}`

Each syncing party is one MeshNode at `{space}/_Sync/{sourceId}` with content
`InstanceSyncConfig` (project `MeshWeaver.InstanceSync`):

| Field | Meaning |
|---|---|
| `RemoteUrl`, `RemoteToken` | The remote portal and the ApiToken issued **by that remote** |
| `RemoteSpace` | Space id on the remote (blank = same id) |
| `Direction` | `Bidirectional` (default) / `PushOnly` / `PullOnly` |
| `Active` | Uncheck to pause — changes still accumulate, nothing transfers |
| `SyncRequestedAt` | Control-plane trigger stamped by "Sync now" (the Requested-field pattern) |
| `Status`, `LastSyncedAt`, `LastError` | Worker-written, read-only in the GUI |
| `PendingChanges` | **The durable change manifest** (see below) |

`_Sync` is a `_`-prefixed satellite segment, so every content filter (the GitHub export filter
and the instance-sync push filter itself) excludes it: the registry — including the token —
never replicates anywhere, and the worker's own status/manifest writes never re-enter the sync
loop. The GUI edits the config through the standard node-content editor bound directly to the
node stream; there is no hand-rolled form or replica.

## Architecture: the registering instance is the sync client

The remote instance needs nothing but its existing MCP surface (`get` / `create` / `update` /
`delete` / `search`, reached through `McpRemoteMeshClient` with `Authorization: Bearer` — the
same client the mirror feature uses). All sync logic runs on the instance that holds the
registration, exactly like a SharePoint/OneDrive sync client.

An `update` replaces the whole node, and `IRemoteMeshClient.Get` reads the remote copy as the content type of
this build: a member only the remote's build declares is lost there. A caller that is about to update reads
with `GetWithRawContent` instead, which leaves the content as the JSON the remote sent, and carries such
members over. Everything that shows or stores a remote node keeps using `Get`.

```
IMeshChangeFeed ──► InstanceSyncCoordinator (IHostedService, one per process)
                       │  config-node events ⇒ start/stop/poke workers
                       │  content events     ⇒ offer to each worker
                       ▼
                InstanceSyncWorker (one per registration)
                  PUSH: coalesce into PendingChanges manifest (stream.Update, durable)
                        └─ drain pipeline (Subject → Sample → Concat, serialized)
                            └─ per node: Get remote → equal? skip : Create/Update/Delete
                  PULL: periodic sweep — search hits carry version + lastModified,
                        Get only changed nodes, newest-writer-wins, apply as system
```

- **Initial replication** — first drain pushes the whole filtered subtree (root first, so the
  remote provisions the Space partition), then stamps `InitialSyncAt`.
- **Offline accumulation** — a transport failure flips the source to `Offline`, keeps the
  manifest (it lives on the config node, so it survives restarts) and starts a reconnect probe
  with backoff (5s → 60s cap). The probe **is** the feature — "changes accumulate until the
  other instance can be reached again" — not a recovery watchdog for a defect. Entries coalesce
  per path: the drain pushes each node's *current* content, so only the latest pending state
  matters.
- **Restart resume** — the coordinator's boot discovery (one system-identity query for
  `nodeType:InstanceSyncConfig`) restarts every worker; pending manifests drain immediately.
- **Errors are never swallowed** — a remote-rejected node stays in the manifest with
  `Status=Error` + `LastError` on the node (visible in the GUI); a transport failure surfaces
  as `Offline`. Wedges-to-zero: every failure lands on the registration node.

## Loop prevention (the echo problem)

Applying a pulled change locally fires the local change feed, which would re-enter the manifest
and push the change straight back — an infinite ping-pong. Two independent layers stop it:

1. **Recognising the echo by content** — before it writes, the pull-apply registers a fingerprint
   of what it is about to write. The next feed event for that path uses the registration up, and is
   dropped only while the node still holds exactly that content. Any other event is recorded, and so
   is one whose node cannot be read. A deletion is always recorded: an apply never deletes.
2. **Value-equality convergence guard** — every push and pull first compares content
   (name/type/state + canonical JSON) and drops value-equal writes. Any echo that slips past
   layer 1 terminates after one hop instead of oscillating.

Layer 1 used to swallow the next event for the path, whatever it was. The mesh skips a write that
changes nothing and raises no event for it, so a registration could stay behind and swallow the next
real edit. For the same reason the sweep compares a remote node as it would be written here, with
`MainNode` mapped to the local space: compared raw, every node of a space with another id on the
remote looks changed.

## No edit is lost in silence

- **An edit during a pull** — the pull-apply names the local version it decided on. When the node was
  edited since, the write is refused and the next sweep decides again.
- **A change during a drain** — the drain removes exactly the manifest entries it read, so a change
  recorded meanwhile stays pending.
- **An edit that was never recorded**, for example because the process stopped in between. When the
  sweep of a `Bidirectional` source finds a local node that is newer than the remote copy, differs from
  it and is not pending, it records the edit and logs a warning naming the node. The push reads the
  remote again, so a newer remote edit still wins.
- **What the sweep cannot find** — a node created here and never recorded. The remote does not have it,
  which looks the same as a node deleted there. Editing the node records it. A `PushOnly` source has no
  sweep, so there a change that could not be recorded is only logged.

## Links in synced text: write them relative

Sync maps a node's path and its `MainNode` to the remote space. It never changes the text of a page. An
absolute link (`@/MySpace/Page`) therefore keeps naming the space it was written in, and in a copy under
another space id it points at whatever that id means on the remote, or at nothing.

Inside a synced space, link relative to the page: `[Details](Details)` for a child, `[Prices](../Prices)`
for a sibling. The link then works in both copies, whatever the space is called. Use an absolute link
only for a page outside the space.

## Conflict resolution (newest-writer-wins, symmetric → the two instances converge)

When the **same node** is edited on both instances within a sweep interval, the resolution is
**newest-writer-wins by `LastModified`, applied symmetrically on BOTH the pull and the push side**,
so the two instances always **converge** on the newer write:

- **Pull** (`PullOne`) applies a remote node only when it is *strictly newer* than the local one;
  a local node that is newer or equal is kept (ties favour the local / push direction).
- **Push** (`PushNode`) is the mirror **for a `Bidirectional` source**: it **skips** the upsert when
  the remote node is *strictly newer* — it never clobbers a newer remote — and the next pull sweep
  brings that newer remote local. Without this the push upserted unconditionally, so an older local
  edit overwrote a newer remote one and the newer edit was lost (LWW violated); the symmetric guard is
  what makes the round trip actually converge. The guard is **scoped to `Bidirectional`**: a
  `PushOnly` source runs no pull sweep and is authoritative-local by definition, so it always pushes
  (skipping there would strand the newer remote *and* permanently block the local edit from
  propagating).

Net effect: the node with the greatest `LastModified` wins **on both sides**. Resolution is at
**whole-node** granularity, not a field-level merge — two sides editing *different fields* of the
same node still resolve to the newer whole node (the older side's field edit is superseded).

## Known limitations (v1)

- **Whole-node, not field-level** — concurrent edits to *different fields* of one node do not
  merge; the newer whole node wins. A field-level (RFC 7396) merge is the follow-up if both edits
  must survive.
- **Delete-vs-edit** — a local delete pushes unconditionally, so a delete supersedes a concurrent
  remote edit (delete-wins), regardless of stamps. While the remote has not taken it, the entry stays
  pending and a pull does not bring the page back. When it finally runs, the page is read again first:
  one that exists locally by then is pushed, not deleted.
- **Remote deletes don't propagate on pull** — only local deletes push. In a symmetric setup
  (a registration on each side) deletes propagate both ways via each side's push.
- **Clock skew** between instances shifts newest-writer-wins fairness; stamps come from each
  instance's own clock.
- **One coordinator per process** — multi-replica portals would run duplicate workers. The
  equality guard makes duplicate pushes converge, but the intended deployment is the standard
  single-replica portal; a single-activation grain is the follow-up for scale-out.
- The pull sweep enumerates via the remote `search` envelope (now carrying `version` +
  `lastModified` per hit); listings beyond the per-level search cap are walked per-namespace
  and logged loudly when still truncated — never silently dropped.

## Permissions (a Space-editor capability)

Configuring or running instance sync is an **editor-level** operation, gated on `Permission.Update`
on the Space — the right that comes with the **Editor** role (and Admin/Owner); Viewer/Commenter
cannot. The "Synchronizations" node-menu item and the sync management area self-gate on it
(`InstanceSyncMenuProvider`), so the whole feature is invisible to users who can only read the
Space. (This is distinct from `Permission.Sync`, which governs the *static-repo* import overwrite of
read-only partitions and is deliberately NOT part of Editor/`All`.)

## Who the sync signs in as

| `signIn` | The remote sees | Who may set it |
|---|---|---|
| `Token` (default) | The holder of the stored token, with that person's rights | An editor of the space |
| `Instance` | This instance's own service identity, with full rights in the spaces declared for it there | A platform admin |

Use `Instance` for a machine. No token is stored, the change log names the machine, and nothing stops when a person
leaves. The setup, the rules and how to cut a machine off: [Instance Identity](../InstanceIdentity).

## Testing

`test/MeshWeaver.InstanceSync.Test` runs the full loop against an in-memory
`IRemoteMeshClient` fake (the interface's sanctioned test seam) with tight intervals:
initial replication, incremental push, offline accumulation → reconnect drain, restart resume,
pull, echo suppression, and direction gating. **`InstanceSyncConflictTest`** covers the
conflict/round-trip/offline guarantees end-to-end: local↔remote round-trip convergence,
concurrent same-node edits (newer wins on both sides, remote-newer and local-newer),
the offline "long flight" (accumulate while unreachable → drain → converge on reconnect), and
whole-node resolution of different-field concurrent edits.
