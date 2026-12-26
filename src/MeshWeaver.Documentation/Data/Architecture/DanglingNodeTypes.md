---
Name: Dangling NodeTypes
Category: Architecture
Description: >-
  A node can reference a NodeType that resolves to nothing. The two ways it happened, why one is
  refused with a named bypass and the other is reported rather than blocked, and the repair path both
  decisions had to leave open — issue #2993.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2v6"/><path d="M5.5 8.5 9 12"/><path d="M18.5 8.5 15 12"/><circle cx="12" cy="16" r="5"/><path d="m9.5 18.5 5-5"/></svg>
---

# Dangling NodeTypes

An instance can carry a `nodeType` that resolves to **nothing**. It is not an error state you can see:

> A node whose NodeType resolves to nothing has **no per-node hub**. Every read of it waits out
> `NodeTypeEnrichmentHelpers.SlowPathTimeout` and then activates a compilation-error overlay — so
> the node reads as `Unavailable` rather than *failing*, the view renders empty, and a reactive wait
> never completes. Nothing in that picture names the type that is missing.

That is why the live example on production — `rbuergi/_Draft/Globex_TeamProposalQA`, carrying
`nodeType: EmailDraft` — sat unexplained. There were **two** ways to get there, and each had a real
counterparty, which is why issue #2993 was filed as a decision rather than fixed as a patch.

## The rule

> **The CREATE and UPDATE boundaries apply the same NodeType existence rule, from one shared
> predicate. The one exemption is named, narrow, logged, and pinned to a single caller. Deleting a
> NodeType is never blocked — it is reported, naming the instances it stranded.**

The predicate is `NodeTypeResolution` (`src/MeshWeaver.Mesh.Contract/Services/NodeTypeResolution.cs`):
a **NodeType declaration** at the type's **path**, found either as a static node or in persistence.

```csharp
if (string.IsNullOrEmpty(nodeType))                            return NodeTypeVerdict.Registered;
if (hub.ServiceProvider.FindStaticNode(nodeType) is { } s)     return Judge(s, probe);
return persistence.Read(nodeType, options).Take(1).SelectMany(node => node is not null
    ? Observable.Return(Judge(node, probe))                    // ← the content test
    : persistence.Exists(nodeType).Take(1).Select(…));          // ← the old accept, preserved
```

Not a `TypeRegistry` fact and not a compiled assembly — see
[Import Write Ordering](../ImportWriteOrdering) for why those two are deliberately not conflated.

**`Judge` is one-sided.** It refuses only what `INodeTypeDeclarationProbe` can *prove* is not a
declaration, and everything uncertain resolves. That is hole C, below.

## Where each write verb stands

| Verb | Reaches | NodeType rule |
|---|---|---|
| `CreateNodeRequest` / `CreateNodesRequest` | `MeshExtensions` create path | Refuses (`InvalidNodeType`) — always has |
| `IMeshService.UpdateNode` (the MCP `update` tool) | `NodeUpdatePipeline` | `DanglingNodeTypeValidator`, refusing a **change** to an unresolvable type |
| `CreateOrUpdateNodeRequest` (import, install, copy, webhook, sync) | `MeshExtensions.ApplyUpdateViaStream` | Same rule, inline — the upsert verb runs no `INodeValidator` at all |
| `patch` | `MeshOperations` | `nodeType` is not in `PatchableFields`; refused outright |
| `PackageInstaller.ValidateBulkTypes` | the install path, ahead of its bulk write | Same rule again — the installer pre-validates its own manifest before writing |
| `GetMeshNodeStream(path).Update(...)` | the owning hub | **Unguarded, deliberately** — see [Residuals](#residuals) |

Every guarded row calls the **same** `NodeTypeResolution`, and since hole C that predicate also
refuses a path an occupant holds — so none of them can accept a type the activation boundary will
then refuse.

🚨 **There are FOUR of them, not three, and the bulk two are the ones that matter in production** —
packages and the static importer write in bulk, so a rule applied to the singular create only is
cosmetic. That is not hypothetical: the first revision of the hole-C fix moved the singular create,
`DanglingNodeTypeValidator` and the upsert, and left `CreateNodesRequest`'s phase-4 probe and
`ValidateBulkTypes` on bare `Exists` — under a comment claiming "the same recognition order as the
singular create", which the same diff had just made untrue. A review caught it. **When this
predicate changes, the unit of work is the whole table.**

## Hole A — `update` accepted a NodeType that did not exist

`UpdateAccordingToSourceNode` copied `NodeType` through unvalidated, and no registered
`INodeValidator` produced `InvalidNodeType` for `NodeOperation.Update` — every producer was on the
create path. `ContentDiscriminatorValidator` explicitly returned `Valid()` when the type resolved to
nothing. So `update` was a **supported route to create the orphan condition**.

### The counterparty

`StaticRepoImporter` *relied* on that. Its own comment said so:

```csharp
// A node whose NodeType this pass CANNOT put in place first — carried by no source and
// absent from the mesh, or carried but inside a cycle with it. Only when the node does
// not exist yet: an UPDATE never runs the create path's type check.
bool TypeCannotLand(MeshNode sourceNode, MeshNode? target) => target is null && …
```

`target is null` is the whole point: a node that does **not** exist yet is a reported *blocked
create* (no write attempted — [Import Write Ordering](../ImportWriteOrdering) decision 2); a node
that **already exists** was written anyway, and the update path looking the other way is what let it
land. That covers exactly the cases ordering cannot fix — a cycle where two nodes type each other,
and a type that arrives from another repo.

A blanket refusal would make each of those a per-file **failure**, and `Failed > 0` holds the
caller's git baseline. One cyclic pair would then freeze every *later* commit of the same repo —
which is #2556's non-convergent loop, re-created by the fix for #2993.

### Decision — refuse, with one named bypass

**Refuse on update. Grant `StaticRepoImporter`, and only it, an explicit exemption it has to ask for
by name.** Three properties make that different from leaving the hole open:

1. **It judges a CHANGE, never a state.** An update that keeps the node's current `NodeType` — or
   omits it (`null`, which the merge reads as "keep what state has") — introduces nothing and
   passes. Only a write that *retypes* a node to something unresolvable is refused. (Same carve-out,
   for the same reason, that `ContentDiscriminatorValidator` applies to a round-tripped `$type`.)
   🚨 The "omitted" test is `null`, not null-or-empty, because that is exactly what the merge's
   `sourceNode.NodeType ?? state.NodeType` does: an empty string is a real value the merge writes.
   Clearing a type is still allowed — an untyped node is legal and activates on the mesh default
   chain — but because the resolution rule says so, not because the predicate pretended a clear was
   a no-op.
2. **The bypass is asked for per write, not held open.** The importer sets
   `CreateOrUpdateNodeRequest.AllowUnresolvableNodeType` only when the node **already exists** *and*
   its type is provably unsatisfiable for this pass *and* the write actually changes the type.
   Everywhere else the importer is guarded like every other writer.
3. **It is never silent.** Taking it logs a warning naming the path and the type, and the import
   activity carries a ⚠ line — on every pass, until the type lands.

`UnresolvableNodeTypeBypassGuard` (in `test/MeshWeaver.Documentation.Test`) pins the call-site set:
the declaration, the one reader, the one setter. A new setter fails CI naming the property. A
sanctioned entry that no longer mentions it fails too — a guard whose subject moved while its
expectation did not passes having checked nothing.

> **Why not "warn without refusing"?** Because the warning would be the only thing standing between
> an agent's mistyped `update` and content nobody can read, and the write it warns about is not
> recoverable by the writer: `patch` cannot set `nodeType`, and the node it produced no longer
> answers a point read within a normal budget. A refusal at the boundary is the cheapest place the
> mistake is still cheap.

## Hole B — pruning a NodeType strands its instances

`ComputePrunableNodes` has five guards and none of them is type-aware: a NodeType definition is
pruned exactly like a Markdown page, recursively — source, activity and release history with it.
`PackageInstaller.PruneRemovedNodes` did the same. Nothing checked whether anything still *named*
the type.

### The counterparty

Pruning a retired NodeType is **intended, shipped behaviour** — the What's New entry
*"Retired plugin nodes are pruned on update"* (2026-08-28) says so in as many words, and
[Retiring a NodeType](../RetiringANodeType) documents the opposite failure: a definition the prune
*cannot* reach is a type parked at `compilationStatus: "Error"` that no re-import can clear. So
refusing the prune *outright* would strand the definition instead of its instances — a trade, not a
fix.

### Decision — hold while instances exist, then prune (revised 2026-09-08)

**The first decision (2026-08-28) was "prune, and report": the deletion proceeded and the instances
it stranded were named.** It was revised on 2026-09-08 after it did exactly that on
the control instance:

```
20:29:14Z [StaticRepoImport] Crm: ⚠ Pruned 1 NodeType(s) that still have instances — those instances
          are now STRANDED … 'Crm/Mail' (1): Globex/Team/DueDiligenceMail.
```

The Crm repository had retired `Crm/Mail` two days earlier — deliberately, with its one live record
meant to be retyped on the portal *before* the deploy. That portal's Crm sync had been `Skipped`
since 08-30 ([The Import Marker Records Convergence](../ImportMarkerRecordsConvergence)), so the
retirement arrived late and before the retype; the probe found the instance, the report named it,
and the prune ran in the same breath. A client's record was left with no per-node hub, and the bake
gate then refused readiness on the "regression" of a type whose node no longer existed (see
[The bake gate](#the-bake-gate-a-retirement-is-not-a-regression) below). A warning that cannot be
acted on before the deletion protects nothing.

**Now: a NodeType that still has instances is HELD, not pruned.** `NodeTypeInstanceProbe` asks the
same question as before — *are there instances?* — but its answer is a decision:

- The definition stays, together with its own `{Type}/Source/**` and `{Type}/Test/**` (its default
  sources — pruning those while keeping the definition is the orphan shape
  [Retiring a NodeType](../RetiringANodeType) describes). Sources it draws from elsewhere
  (`shared=@Other/Source`) are the repository's to retire and are pruned as directed; the held type
  keeps serving its last usable build.
- The definition is stamped `NodeTypeDefinition.PendingRetirement` — who retired it, when, and which
  instances keep it alive. The stamp is what the bake gate reads.
- The run counts the hold as **preserved**, so it is not converged and the next sync asks the instance
  question again. Once the instances are retyped or deleted, that sync prunes the type exactly as any
  other retired node. **A retirement is a wait for the instances, never a veto**; a type with no
  instances is pruned on the first pass, as it always was.
- In `Additive` mode the held paths stay in the import manifest under their last token, so they
  remain prune candidates — dropping them would file the type as user-added and leak it for ever.
- A probe that **faults** holds too: the deletion is irreversible, the read is not.

The same rule applies to `PackageInstaller.PruneRemovedNodes` (a node-repo package update), which
now reads every candidate, probes, and deletes only what is not held.

Two things already existed and were not wired together, and that remains the whole of the
mechanism:

- **The detector** — `nodeType:{name}`, which lived only as the hidden query behind the Search
  layout area.
- **The policy** — already written down in the `V53_RetypeBuiltinSlideDeckToPublish` migration:
  *"Deleting the built-ins with those rows in place would strip the views from production content,
  so every install must retype first."* [Retiring a NodeType](../RetiringANodeType) states the same
  rule as step 1 of every retirement: *"Establish the instance count is zero."*

That step was a **manual** one, backed by four hand-written per-incident SQL migrations (`V34`,
`V48`, `V52`, `V53`) and zero automation. `NodeTypeInstanceProbe` makes the automated deletion ask
the same question the operator is told to ask:

- One query **per NodeType actually being deleted** — zero for the overwhelming majority of imports.
- Read **as System and mesh-wide**, because instances of a package's type live in user partitions the
  importer's own viewer cannot see. A report that missed them would read as a clean bill of health.
- Delivered four ways: a ⏸ line in the import activity naming the type and the instances, the
  terminal summary, `StaticRepoImportResult.HeldNodeTypePaths` for callers, and — for a GitHub sync
  source — `GitHubSyncConfig.LastSyncNote`, so the settings tab and the status surface say *"in-mesh
  content the repository does not hold"* without anyone reading a log. The activity's terminal
  status is **Warning** until the retirement completes.

### The bake gate: a retirement is not a regression

The second half of the 2026-09-08 incident was downstream of the prune. The readiness sweep
(`DynamicTypePreWarmer`) had enumerated `Crm/Mail` before the sync pruned it; its compile then failed
with the routing's `No node found at 'Crm/Mail'`, was filed as a `CompileError` on a healthy baseline
— a regression — and the pod refused readiness. The recovery watch subscribed to the missing node,
faulted, and stood by its rule *"a watch that cannot observe a recovery must never be read as one"*:
right for an existing node whose read faults, permanent for a node that is gone.

Two classifications close it, both **content verdicts** like `NoSources` (they never gate, and
dependents inherit `UpstreamContentBroken`), filed under `NodeTypeBakeGateState.Retired` and named in
the `/health` payload:

| Status | When | Established by |
|---|---|---|
| `Retired` | the definition carries `PendingRetirement` (held for instances) | the stamp — `ClassifyCompileFailure`, both drivers |
| `Removed` | the definition node no longer exists | a `path:` **listing** that came back and did not name it — never a point read (NotFound + storm-breaker), never the failure text; a listing that faults answers *present* |

And a regression already recorded on a type whose node then disappears is **withdrawn** into the
same bucket (`RetireRegression`), cascading to its derived verdicts exactly like a retraction — it is
not laundered into a recovery. Pinned by `ARetiredNodeTypeIsNotARegressionTest`.

### The compile log follows the same verdict (#5219)

The bake gate was not the only reader of a retired type's failure. The compile pipeline's single
reporting funnel (`MeshNodeCompilationService` → `CompileDiagnostics.ReportCompileFailure`) logged
**every** failure at `Error`, before and regardless of the classification above. So the red-log
watcher kept ticketing a retirement the gate had already called "not a regression". `Crm/Client` on
memex.systemorph.com did this on every pod boot (incident `0e19a398d30973fc`, 2,206 occurrences by
2026-10-08) while that instance's own `/health` read *"1 retired by their repository — Crm/Client"*.

The level is now chosen by the same `PendingRetirement` predicate `ClassifyCompileFailure` branches on
first. A retired type's failure is reported at **Warning**, with a second line that names the stamp
and says it is expected until the instances are retyped or deleted. Every other failure stays at
**Error**. The compile's ActivityLog still records the full diagnostics as a failed compile. This
does not complete a retirement: the held instances still have to be retyped or deleted, and the next
sync then prunes the type. Pinned by `ARetiredTypesCompileFailureIsNotAnErrorTest`, including a source
guard that fails if the funnel ever logs the report directly again.

### Every compile failure is its source owner's — Warning, with the owner named (2026-11-30)

Retirement was not the only expected failure the watcher ticketed. A failed NodeType compile means
one type's `Source/` did not compile and that type parks; the compiler is not faulty. Logged at
`Error` under `MeshNodeCompilationService`, every such failure reached the red-log watcher, matched no
route, and fell back to a public issue on the **core** repository titled *CompilationException in
EmitPipeline.EmitCore* (#8662, #8658, #8529), one of them for source authored in a client's own
space.

The owner decided that the failure belongs to whoever owns the source, so the funnel now reports
**every** compile failure at **Warning**. Retired types are reported at Warning too, and still carry
their retirement line. No platform-shipped code passes through this funnel, because the platform's
own types are compiled into the image. The line states its owner on its own line, and it is logged
inside a scope that carries the structured fields:

| Field | Value |
|---|---|
| `NodeTypePath` | the type whose compile failed |
| `CompileFailureOwner` | `package` when the type's `CurrentModuleVersion` is set (the partition root is a versioned `Store/Plugin`), otherwise `space` |
| `OwningPackage`, `OwningModuleVersion` | for a package only: the partition root's id and its module version. A space is never named as a package |

The durable signal is still the type's own `CompilationStatus` / `CompilationError`, and the package's
repository refuses a non-compiling NodeType at its PR gate. The log watcher in MeshWeaver.Plugins also
classifies any compile failure it still receives at `Error` (from an image that predates this change,
for example). A package type's failure is routed to the repository the deployment declares for that
package. Any other failure stays private on its incident node and is never filed as a public issue.
Pinned by `ACompileFailureIsTheSourceOwnersTest`.

The **PARKED** line follows the same rule (#8904). `NodeTypeCompileParkRegistry` writes *"NodeType … PARKED
after compile failure"* under `MeshWeaver.Graph.CompileWatcher` milliseconds after the report, once per
park. That line had stayed at `Error`, so a space's own broken source still produced a core-grade
instance-telemetry signature, and triage filed it on the core repository. It is a `Warning` now, and a
re-failure of a parked type refreshes the park without writing the line again. Pinned by
`AParkedCompileFailureIsAWarningTest`.

## Hole C — occupancy is not registration

The predicate above asked `IStorageAdapter.Exists`. That answers *"is a node there"*, and the two
questions come apart the moment **two things want one name**:

> A Store plugin installs its root at the bare path `Feedback`, while its NodeType declaration is
> `Feedback/Feedback`.

An instance naming the bare `Feedback` therefore passed every WRITE boundary — a node *is* at that
path — and was then refused by ACTIVATION, which has applied the content test since #2245
(`NodeTypeEnrichmentHelpers.ProbeCollision`). **A write that accepts and an activation that refuses
is the drift**: the boundaries answer one question two ways.

🚨 **The damage is narrower than hole A's, and saying it hole A's way overstates it.** A type
resolving to *nothing* leaves a node with no per-node hub at all. A type resolving to an *occupant*
does not — measured read-only on the live mesh, the stranded production instance
`rbuergi/Feedback/20260920-1207-…` (`nodeType: Feedback`, version 3) returns its full content
through an ordinary read, while the log for that same instance carries

```
EnrichWithNodeType: path 'Feedback' is occupied by a node that is not a NodeType declaration
('Feedback' is a 'Store/Plugin' node) — instance 'rbuergi/Feedback/20260920-1207-…' has no type
to bind to; applying error overlay
```

So the row is fine and the **hub** is wrong: the page serves the diagnostic instead of the type's
views, and typed requests are NACKed. (That instance also carries `MarkdownContent` under a
`Feedback` NodeType — the same write was malformed twice, and nothing refused either half.)

### There is no fallback, and both tickets said there was

The mechanism is smaller than it looked. Neither `Resolves` nor the activation probe ever looks at
`Feedback/Feedback`: both ask about **one path — the one the instance names**. So "resolution lands
on the plugin node because the declaration is absent from this partition" and "the lookup hits the
plugin root *first* and does not continue on to the declaration" are both descriptions of a search
that does not happen. The declaration's presence or absence is **not an input**, which is why one
ticket filed against a partition that had it and one against a partition that did not produced a
byte-identical log line from a byte-identical code path.

What the platform gets wrong is the predicate, not the search: a path that is *occupied* was counted
as a path where a type is *registered*.

### Decision — one predicate, and it may only ever say "definitely not"

`INodeTypeDeclarationProbe` (`MeshWeaver.Mesh.Contract`) is the seam;
`NodeTypeDeclarationProbe.IsProvablyNotADeclaration` (`MeshWeaver.Graph`) is the single
implementation, applied by the write boundaries **and** by `ProbeCollision`. It has to be a seam
rather than a static helper because the test needs `NodeTypeDefinition`, and `Graph.Contract`
references `Mesh.Contract` and never the reverse — the layer that owns the record supplies the test
to the layer that owns the rule.

It convicts only when **both** hold, for every candidate:

| clause | why it is needed |
|---|---|
| `NodeType` is non-empty and is not `NodeType` | several built-in declarations (Role, Group) leave `NodeType` unset, and one that says `NodeType` is a declaration by construction |
| content does not convert to a `NodeTypeDefinition` | untyped JSON deserialises into one happily, so a degraded row must fall through rather than be convicted |

A false positive refuses a write that would have worked, and the mesh has no way back from that; a
false negative merely leaves the previous behaviour. So the conviction returns a **description**
rather than a `bool` — a non-answer and a clean answer are the same value — and a probe that is not
registered at all convicts nothing.

Measured on the live mesh, read-only: `nodeType:Feedback/Feedback partitions:all` returns **9**
instances over 117 readable partitions, every one naming the qualified declaration path, while
exactly **one** node mesh-wide names the bare path — the instance the incident's own log line
quotes. Refusing the bare form costs nothing that works, and that reading is what
`AnInstanceOfARealDeclaration_IsStillAccepted` pins in `NodeTypePathOccupancyTest`.

### 🚨 A STATIC CLAIM ENDS THE QUESTION — and this is the whole safety argument

The predicate refuses writes, so the thing it may never refuse is the platform's own node types.
Measured read-only across both meshes:

| bare value | control instance | public instance | what `get @<value>` returns |
|---|---|---|---|
| `Feedback` | 22 over 107 readable partitions | 1 over 129 | a `Store/Plugin` node (`PluginContent`) |
| `Agent` | 43 | 48 | a **`Space`** node |
| `Skill` | 121 | 120 | a **`Space`** node |

**164 of those 168 instances name a bare path occupied by a `Space`** — and `Agent`/`Skill` are the
platform's own documented values, with no declaration for either anywhere in the control instance's
untruncated 155-row `nodeType:NodeType` sweep. They work anyway, and the reason is the ordering:

> **`FindStaticNode` is consulted BEFORE persistence, and a statically-claimed path returns
> `Registered` without ever reaching the content test.**

`Feedback` differs because **no provider claims it** — its declaration is a dynamic plugin NodeType
at `Feedback/Feedback` — so it falls through to persistence and meets the plugin root.
`Agent`/`Skill` are claimed by the AI engine's provider, which ships in MeshWeaver.Plugins and which
core cannot see at all.

🚨 **The activation boundary proves this empirically, which is stronger than reading the provider's
source.** It applies the *identical* content test to the *identical* persisted rows, and has since
#2245. Across the incident's five occurrences it names **only `Feedback`** — never `Agent`, never
`Skill`, despite 164 constantly-activated instances. Were the persisted `Space` row what activation
resolved, those instances would be logging collisions continuously.

**So the static winner is never content-tested.** A revision that did test it would have refused 164
of 168 live instances on roll — caught in review, and now pinned by a control that serves exactly
that shape through a custom `IStaticNodeProvider`. Note the trap in building that control: a first
attempt used `Markdown`, whose static node clears the predicate on its own, so it passed with and
without the change and measured nothing.

**Residual risk, unsoftened.** On a host where the AI engine is NOT loaded, `FindStaticNode("Agent")`
is null, the persisted `Space` row decides, and those writes ARE convicted — that is every core test
mesh and any portal without the module. What makes it acceptable is that the failure is a **loud,
self-describing refusal and never a silent stranding**: the write returns
`NodeType 'Agent' is not registered: 'Agent' is a 'Space' node`, and the update path also logs
`DanglingNodeTypeGuard: blocked update … names a path that is OCCUPIED`. The strings to watch are
`is not registered:` with `is a 'Space' node`. A host missing the engine announces itself on the
first such write, with the occupant named and the remedy in the message.

### …a static claim BY A TYPE — static instances are not types (#8814)

"A static provider serves a node at this path" was read as "a type is registered at this path", and
the two diverge for the static **instances** providers serve beside the type registrations — the
built-in roles (`Role/Editor`), the UI contributions (`Admin/UiContribution/About`). Measured on the
public instance on 2026-12-09: the Create form offered both as types, a person picked one, the
create was accepted, and the new node's activation logged *"path 'Role/Editor' is occupied by a node
that is not a NodeType declaration … applying error overlay"* at Critical — the write-accepts /
activation-refuses split of Hole C, reached through the static registry instead of persistence.

The rule is the activation boundary's own: its static fast-path binds a provider node that carries a
`HubConfiguration`, and everything else falls through to the collision probe. So a static node with
**no** `HubConfiguration` that the one-sided predicate convicts is an instance
(`NodeTypeDeclarationProbe.IsStaticInstance`), and three seams now say so: `NodeTypeResolution.Resolve`
returns `Occupied` for it (create, bulk create and retype all refuse), and `CreatableTypesProvider`
neither offers it from the static bucket nor resurrects it from a `CreatableTypes` / global list. The
`Agent`/`Skill` argument above is untouched — their static entries are definition-only type
registrations that DO carry a `HubConfiguration`, which is what the control now serves. Pinned by
`StaticInstancesAreNotNodeTypesTest`.

### 🚨 The probe must not be able to WRITE

`Resolve` reads the row to test its content, and the obvious call — `IStorageAdapter.Read` — is
**not a pure lookup**. `PersistenceService.Read` wraps `ReadCore` in
`LegacyUserPartitionRepair.ReadWithRepair` and is handed a *write* closure: on a miss for a **bare
one-segment path** it can durably write a partition root and a self-admin assignment. Every
built-in NodeType name is exactly that shape — `Markdown`, `Code`, `Space`, `User` — so probing
with `Read` would let a validation check mutate an unrelated partition on every create and every
retype in the mesh, which `Exists` never could.

The seam is `ReadMany`, which the platform already names repair-free in its own words ("No
legacy-partition repair, deliberately") and which `PartitionOwningTypes` reaches for on the same
grounds. It also settles what an unanswered read means: `ReadMany` omits what it cannot produce, so
**absent and unanswered arrive identically** and both fall through to `Exists` — the predicate this
boundary has always used, which is what makes the fallback preserve the previous ACCEPT decision
exactly rather than approximately.

There is deliberately **no** `DefaultIfEmpty(false)` on that `Exists` leg: it would mint "absent"
out of "no answer", and the upsert boundary is built to keep those apart. The **validator** leg is
the one place where silence used to decide — an empty `Validate` meets `NodeUpdatePipeline`'s
`DefaultIfEmpty(null)` and reads as success — and it now refuses, exactly as it already refused a
faulted probe.

### The refusal had to change too

"NodeType 'X' is not registered" sends the reader off to **create a node that is already sitting at
that path**. `NodeTypeResolution.OccupiedMessage` (catalog key `activity.nodeType.pathOccupied`) is
the second negative, and it is worded as the activation boundary's already is — one fact, one
sentence, whichever boundary a reader meets first.

Both halves are in the reader's language. The write refusal is a keyed text; the page an already
stranded instance serves is `NodeTypeEnrichmentHelpers.WithPathOccupiedOverlay` (`ui.pathOccupied*`),
which resolves its copy when it renders for a viewer. The refusal sent to typed requests stays the
English sentence: it is the form logs and callers read.

### The activation half, and why the fix is not complete without it

`ProbeCollision` is reached only when the existence probe ANSWERS. Two routes go round it: an
`Indeterminate` outcome — the 3 s lookup not answering, which is the ordinary state during a
post-roll recompile wave — and a host with no `IMeshQueryCore`. On those the slow path did not wait
at all. `IsCompileSettled`'s first arm says so in its own words:

> *"Not a `NodeTypeDefinition` in ANY readable shape — a plain node at a path used as a type.
> Nothing to wait for; `ApplyStreamResult` applies the default config **deliberately**."*

So the instance bound the **bare default chain** — no type, no areas, no diagnostic — which is this
page's own opening paragraph, reached on purpose. Measured with the fix disabled, the activation
settled in ~3 s (the probe's budget, not `SlowPathTimeout`) with a null `HubConfiguration`, and the
only trace of the cause was the bare `As<NodeTypeDefinition> for Feedback: value is PluginContent`
line at `Error` that a *predicate* on the way emitted, naming neither instance nor reason.

**So this decision REVERSES that branch for one case**, and the ground is that the other route
through the same method already decided the opposite: when the probe answers, `ProbeCollision`
refuses by name. One method giving opposite verdicts for one condition is the drift; the verdict
that names the cause is the one to keep. A proven non-declaration is now a terminal state of the
same bounded wait, ending on the overlay that names the occupant — and because the test is
one-sided, every shape it cannot prove still takes the old branch.

The predicates on the route also stop passing a logger, for the reason `ProbeCollision`'s own doc
comment already gave: a non-convertible type node is their normal input, and reporting a normal
input as a fault is how that line became the *fingerprint's own text* — which is why the incident
could never go quiet however often the underlying defect was fixed.

🚨 **That sweep missed one caller, and it was the one that runs longest** (#5264). Both refusals —
the probe's and `NonDeclarationOverlay` — arm `ArmOverlaySelfHeal` with a null gate, so the overlay
recycles itself once a real declaration lands at the path. That watcher subscribes to the
**occupant's** stream, so every emission it sees is the Store plugin root — and it read each one
through `ContentAs<NodeTypeDefinition>` **with** the logger. The result, measured on the control
instance on 2026-09-22: one `EnrichWithNodeType: path 'Feedback' is occupied …` line from the
refusal, then `As<NodeTypeDefinition> for Feedback could not recover value: JsonException` at
`Error`, once per occupant emission, for the watcher's whole life — the same fingerprint again,
arriving 45 s after the collision line. The watcher now applies the same one-sided
`IsProvablyNotADeclaration` before converting: a proven occupant is "not usable" without comment,
and a real declaration (or degraded content that might be one) still reaches `ContentAs` with the
logger, so a genuine conversion fault on a NodeType stays loud. Pinned by
`OverlaySelfHealWatcherTest.CollisionOverlay_OccupantEmissions_AreNotLoggedAsConversionFaults_AndARealDeclarationStillHeals`
(3 Error lines against the unfixed watcher, 0 with the fix; the positive half proves the watcher
still recycles once a declaration arrives).

🚨 **A second caller outside the route met the same input** (#6525). On-demand content-type
registration (`ContentTypeOnDemandRegistration`, [Dynamic Content Type Registration](../DynamicContentTypeRegistration))
runs when a read cannot type an instance yet, and it asks for the type the instance NAMES — so for an
instance naming the bare `Feedback` it reads the Store plugin root at that path. It handed that
record to the NodeType enumeration's typing, whose logger reports an unconvertible record at `Error`
(right for its own `nodeType:NodeType` enumeration, where every row should be a declaration), and the
fingerprint came back from a `MeshWeaver.Hosting` category. The attempt now applies the same one-sided
`IsProvablyNotADeclaration` first: a proven occupant answers `NotBaked` with the shared occupant
sentence (*'Feedback' is a 'Store/Plugin' node, not a NodeType declaration …*), logged at
`Information` with the attempt, and nothing is converted with a logger. Pinned by
`AnOccupiedNodeTypePathIsNotAConversionFaultTest` (1 Error line naming the occupied path without the
check, 0 with it).

**What this does NOT do: repair the instance.** An instance that names the bare `Feedback` still gets
the overlay — correctly — until its `nodeType` is rewritten to `Feedback/Feedback` through the repair
path below. The write-side refusal (above) stops new ones only on an image that carries it.

## The repair path both decisions had to leave open

`patch` refuses `nodeType` outright, so a **full-node `update` naming a type that does resolve** is
the only way to fix a mistyped node — and it is exactly what hole A's guard would have closed if it
judged a *state* instead of a *change*. It does not:

| Update | Verdict |
|---|---|
| `Markdown` → `No/Such/Type` | **Refused** — introduces the orphan condition |
| `No/Such/Type` → `No/Such/Type` (content edit) | Allowed — round-trip of what is stored |
| `No/Such/Type` → `Markdown` | Allowed — **this is the repair** |

## Residuals

Named here rather than left for the next reader to rediscover:

- **`GetMeshNodeStream(path).Update(...)` is not guarded.** It is the framework's own mutation API,
  used by the compile pipeline and every watcher; a type check there would sit on the hot path of
  writes that are not retypes at all. The two *upsert* verbs are the boundary every external and
  bulk writer crosses.
- **A node still readable is a precondition of repairing it.** Retyping is allowed, but a node whose
  type is already dangling answers a point read only after the slow-path budget expires. Repair works;
  it is slow, and `NodeUpdatePipeline` says so explicitly rather than reporting "not found" (#2992).
- **The repair route races the recycle it triggers.** Retyping recycles the node's hub
  (`NodeTypeRebindWatcher`, #1104), so a second write issued straight after the first can arrive
  while that hub is mid-disposal and be refused — `Hub … is shutting down
  (RunLevel=DisposeHostedHubs) — cannot process RawJson`, surfaced by the upsert as
  `success=False reason=Unknown`. Seen once, in a full-project test run and not in the isolated
  one, i.e. a timing race. It is **not established** whether a plain retry lands, whether an
  ordinary caller can hit the window, or whether the shutdown NACK is already in
  `MeshNodeStreamExtensions`' provably-safe re-enqueue set — that last question decides whether it
  is a defect at all. Filed into bug triage rather than fixed here.
- **A rename does not rewrite instances.** `MoveNodeRequest` on a NodeType leaves every instance
  pointing at the old path — the same stranding as a prune, from a different verb, and not covered by
  the probe.
- **Recognition of a NodeType definition is `ImportWriteOrder.IsNodeTypeDefinition`** — the
  framework's own two-armed test (`Content is NodeTypeDefinition` **or** `NodeType == "NodeType"`),
  reused rather than reimplemented. A definition row that satisfies neither arm is invisible to the
  probe.

## Related

- [Import Write Ordering](../ImportWriteOrdering) — type before instance, the cycle policy, and the blocked-create classification the bypass is the update-side sibling of
- [Retiring a NodeType](../RetiringANodeType) — the manual retirement procedure whose step 1 this automates
- [Static Repo Import](../StaticRepoImport) — sync modes, claims, and what the prune removes
- [NodeType Compilation](../NodeTypeCompilation) — what an unresolvable type does to an activation
- [CQRS and Content Access](../CqrsAndContentAccess) — why the instance probe is a query and the existence check is not
