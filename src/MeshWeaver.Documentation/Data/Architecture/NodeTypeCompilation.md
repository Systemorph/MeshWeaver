---
nodeType: Markdown
name: NodeType Compilation & Releases
category: Architecture
description: The full lifecycle of a dynamic NodeType — compilation triggers, progress observation, cancellation, release storage, instance pinning, and the verify-before-skip rules that make cold starts self-healing.
icon: /static/NodeTypeIcons/code.svg
---

# NodeType Compilation & Releases

**Compatibility follows the APIs used, not a fixed platform version**
([Module Adoption Policy](@/Doc/Architecture/ModuleAdoptionPolicy), maintainer clarification
2026-09-09). Reuse a compiled artifact only when its cache contract permits it; otherwise compile
the source against the current platform and installed dependencies. A different build identity
alone is a cache miss, not proof of an incompatible feature and not a reason to pin the running
platform. Diagnose concrete missing types, changed member contracts and compiler/load failures.
The explicit `Modules:RequirePrebuilt` policy remains a separate operational choice.
A process can also serve NO dynamic NodeType at all — only the types its image registers in
code — with `Mesh:ClosedTypeSet=true`: see [Closed Type Set](/Doc/Architecture/ClosedTypeSet).

A **dynamic NodeType** carries its behaviour as C# source (`Source/*.cs`) plus a
`configuration` lambda — and that source is compiled **at runtime, on demand**.
You never redeploy the portal to add or change a NodeType. This page is the
canonical reference for the *runtime* side of that story: what triggers a
compile, how to watch or cancel it, where releases are stored, how to pin an
instance to a specific build, and the rules that decide when a NodeType must be
recompiled.

> For *authoring* a NodeType (namespace layout, content record, layout areas, CSV
> data) see [Creating Node Types](/Doc/DataMesh/CreatingNodeTypes). For the design
> rationale behind the release model see the
> [NodeType Release Redesign](/Doc/Architecture/Postmortems/NodeTypeReleaseRedesign) postmortem.
> For compiling the same source **outside** the portal — in CI, so the bytes can be shipped rather
> than recomputed — see [Plugin Packaging](/Doc/Architecture/PluginPackaging).

**Where the code lives (since #1707):** everything that shapes a compile's *generated input* —
the skeleton generator (`DynamicMeshNodeAttributeGenerator`), source-query resolution
(`CodeQueryResolver`), `@@`-include shaping, source aggregation/filter/join order, the reference
set, parse/compilation options, source-generator execution, and the emit itself — lives in the
dedicated **`MeshWeaver.Compiler`** assembly, whose full MVID pins the framework build identity.
The mesh-actor half — source discovery against the live mesh, access impersonation, scheduling,
compile-status write-backs — stays in `MeshWeaver.Graph` (`MeshNodeCompilationService`,
`NodeTypeCompilationHelpers`) and orchestrates that toolchain. One pipeline serves every path:
the portal's on-demand compile, the batch bake, and the CI bake host all call the same
`MeshWeaver.Compiler` code.

<svg viewBox="0 0 760 340" xmlns="http://www.w3.org/2000/svg" style="width:100%;max-width:760px;height:auto;display:block;margin:20px auto;" font-family="sans-serif" font-size="13">
  <defs>
    <marker id="arrow" markerWidth="10" markerHeight="7" refX="9" refY="3.5" orient="auto">
      <polygon points="0 0, 10 3.5, 0 7" fill="#90a4ae"/>
    </marker>
    <marker id="arrow-blue" markerWidth="10" markerHeight="7" refX="9" refY="3.5" orient="auto">
      <polygon points="0 0, 10 3.5, 0 7" fill="#1e88e5"/>
    </marker>
    <marker id="arrow-green" markerWidth="10" markerHeight="7" refX="9" refY="3.5" orient="auto">
      <polygon points="0 0, 10 3.5, 0 7" fill="#43a047"/>
    </marker>
  </defs>
  <rect x="0" y="0" width="760" height="340" rx="12" fill="#1a1f2e" opacity="0.7"/>
  <rect x="20" y="20" width="160" height="100" rx="10" fill="#1565c0" stroke="#1e88e5" stroke-width="1.5"/>
  <text x="100" y="47" text-anchor="middle" fill="#fff" font-weight="bold" font-size="14">NodeType</text>
  <text x="100" y="66" text-anchor="middle" fill="#90caf9" font-size="11">{ns}/{Type}</text>
  <text x="100" y="84" text-anchor="middle" fill="#90caf9" font-size="10">Source/*.cs</text>
  <text x="100" y="100" text-anchor="middle" fill="#90caf9" font-size="10">CompilationStatus</text>
  <text x="100" y="114" text-anchor="middle" fill="#90caf9" font-size="10">LatestReleasePath</text>
  <rect x="20" y="200" width="160" height="78" rx="10" fill="#1b3a1b" stroke="#43a047" stroke-width="1.5"/>
  <text x="100" y="225" text-anchor="middle" fill="#fff" font-weight="bold" font-size="14">Instance Hub</text>
  <text x="100" y="245" text-anchor="middle" fill="#a5d6a7" font-size="11">{ns}/{Type}/{id}</text>
  <text x="100" y="262" text-anchor="middle" fill="#a5d6a7" font-size="10">Loads the active</text>
  <text x="100" y="276" text-anchor="middle" fill="#a5d6a7" font-size="10">Release DLL</text>
  <rect x="300" y="110" width="170" height="100" rx="10" fill="#4a1a00" stroke="#f57c00" stroke-width="1.5"/>
  <text x="385" y="137" text-anchor="middle" fill="#fff" font-weight="bold" font-size="14">Compile Activity</text>
  <text x="385" y="157" text-anchor="middle" fill="#ffcc80" font-size="11">_Activity/compile-{id}</text>
  <text x="385" y="175" text-anchor="middle" fill="#ffcc80" font-size="10">Status: Running →</text>
  <text x="385" y="191" text-anchor="middle" fill="#ffcc80" font-size="10">Succeeded / Failed</text>
  <text x="385" y="207" text-anchor="middle" fill="#ffcc80" font-size="10">Roslyn diagnostics</text>
  <rect x="560" y="20" width="170" height="110" rx="10" fill="#1a2744" stroke="#5c6bc0" stroke-width="1.5"/>
  <text x="645" y="47" text-anchor="middle" fill="#fff" font-weight="bold" font-size="14">Release</text>
  <text x="645" y="67" text-anchor="middle" fill="#9fa8da" font-size="11">Release/{yyyyMMdd…}</text>
  <text x="645" y="85" text-anchor="middle" fill="#9fa8da" font-size="10">Compiled DLL path</text>
  <text x="645" y="101" text-anchor="middle" fill="#9fa8da" font-size="10">FrameworkVersion</text>
  <text x="645" y="117" text-anchor="middle" fill="#9fa8da" font-size="10">Immutable snapshot</text>
  <rect x="560" y="200" width="170" height="78" rx="10" fill="#1a2744" stroke="#8e24aa" stroke-width="1.5"/>
  <text x="645" y="225" text-anchor="middle" fill="#fff" font-weight="bold" font-size="14">DLL on disk</text>
  <text x="645" y="245" text-anchor="middle" fill="#ce93d8" font-size="11">AssemblyPath</text>
  <text x="645" y="262" text-anchor="middle" fill="#ce93d8" font-size="10">Never deleted while</text>
  <text x="645" y="276" text-anchor="middle" fill="#ce93d8" font-size="10">any ALC holds it</text>
  <line x1="180" y1="65" x2="298" y2="155" stroke="#f57c00" stroke-width="1.5" marker-end="url(#arrow)" stroke-dasharray="5,3"/>
  <text x="220" y="110" fill="#ffcc80" font-size="10" text-anchor="middle">Pending →</text>
  <text x="220" y="123" fill="#ffcc80" font-size="10" text-anchor="middle">RunCompile</text>
  <line x1="470" y1="145" x2="558" y2="80" stroke="#1e88e5" stroke-width="1.5" marker-end="url(#arrow-blue)"/>
  <text x="526" y="106" fill="#90caf9" font-size="10" text-anchor="middle">mints</text>
  <line x1="645" y1="130" x2="645" y2="198" stroke="#43a047" stroke-width="1.5" marker-end="url(#arrow-green)"/>
  <line x1="560" y1="75" x2="182" y2="75" stroke="#1e88e5" stroke-width="1.5" marker-end="url(#arrow-blue)"/>
  <text x="370" y="65" fill="#90caf9" font-size="10" text-anchor="middle">LatestReleasePath</text>
  <line x1="100" y1="198" x2="100" y2="120" stroke="#43a047" stroke-width="1.5" stroke-dasharray="4,3" marker-end="url(#arrow-green)"/>
  <text x="120" y="168" fill="#a5d6a7" font-size="10">activates</text>
  <line x1="180" y1="229" x2="558" y2="229" stroke="#43a047" stroke-width="1.5" stroke-dasharray="4,3" marker-end="url(#arrow-green)"/>
  <text x="370" y="222" fill="#a5d6a7" font-size="10" text-anchor="middle">loads DLL from release</text>
</svg>

*NodeType compilation lifecycle: source changes trigger the Compile Activity, which mints an immutable Release; instance hubs load the DLL from the active release.*

---

> 🚨 **In CI, what gets compiled and what gets *selected* are decided by the same tree.** The
> module build resolves every selected entry in one Roslyn workspace; that project graph is also
> what tells `select` which bundles a `src/` change reaches (no more "src/ → everything"), and it
> is why a superseded `main` run can be cancelled without comparing affected sets — the next run
> diffs against the sealed publication, not the previous push. The rule, its two guards (torn
> seals, starvation) and the maintainer directives behind it are in
> [Module Build Architecture → Superseded runs on main](/Doc/Architecture/ModuleBuildArchitecture).

## The model in one picture

```
NodeType MeshNode  ──(compile)──►  Release MeshNode            ──►  compiled DLL
{ns}/{Type}                        {ns}/{Type}/Release/{ver}        (on disk / blob)
  Content: NodeTypeDefinition        Content: NodeTypeRelease
    Configuration   (lambda src)       Code, HubConfiguration
    CompilationStatus                  FrameworkVersion
    LatestReleasePath  ────────────►   AssemblyPath
    RequestedReleasePath (pin)         Status (Succeeded/Failed)
    CompiledFrameworkVersion           CompilationActivityPath ──► Activity MeshNode
    CompiledSources {path→version}                                  {ns}/{Type}/_Activity/compile-{id}
```

Three kinds of MeshNode collaborate here:

| MeshNode | Role |
|---|---|
| **NodeType** (`{ns}/{Type}`) | The editable definition — source code, configuration, and compilation state. |
| **Release** (`{nodeTypePath}/Release/{ver}`) | An immutable snapshot of one compile run. Old releases are never deleted; instances already loaded on a release keep running on it. |
| **Compilation Activity** (`{nodeTypePath}/_Activity/compile-{id}`) | The live, observable progress and diagnostics channel for a single compile. |

---

## Triggering a compile

All compile paths converge on `NodeTypeCompilationHelpers.RunCompile`.

### Automatic — the per-NodeType hub kickoff

When a per-NodeType hub activates, `NodeTypeCompilationHelpers.InstallCompileWatcher`
registers two subscriptions on the hub's own MeshNode stream:

- **Kickoff** — on first sight of the `NodeTypeDefinition`, if the NodeType does
  *not* already have a usable build (see [When is a NodeType recompiled?](#when-is-a-nodetype-recompiled--verify-before-skip)
  below) it flips `CompilationStatus = Pending` on its own MeshNode.
- **Watcher** — whenever `CompilationStatus` becomes `Pending`, it creates a
  compile-activity MeshNode and posts a `RunCompileRequest` to that activity's hub.

This is what makes a NodeType "just work" the first time an instance is created,
after a `Source/*.cs` edit, or after a framework redeploy — no operator action
required.

### 🚨 ONE driver runs Roslyn — a resolve request joins the queue, it never starts a second compile

`GetCompilationPathRequest` (`NodeTypeContractHandler`) is how an activating instance hub, a
cross-process probe or a bake consumer asks "where are this type's bytes?". It must **never** run
Roslyn beside the watcher's compile. Two concurrent compiles on one NodeType produce two assemblies
under two `IAssemblyStore` keys, each terminal write-back names its own, and whichever lands second
decides what the record says — the loser's bytes are addressed by nothing, activation resolves a
store key with no content, and the instance silently falls back to the default configuration
(issue #1368).

The handler therefore does not compile. It **dispatches** — `EnsureCompileDispatched` makes one
status-guarded flip to `Pending`, which the watcher turns into the one activity compile — and then
**waits** for that compile to settle before hydrating the answer. The status field is the
single-flight lock.

### 🚨 There is exactly ONE door to `Pending`, and it records what the dispatch is for

A trigger arriving while a compile is in flight is **absorbed** when that compile will produce
byte-for-byte what the trigger asks for, and **parked** otherwise. The discriminator is
`NodeTypeDefinition.DispatchedBuildInputs` — a `fw=…;mod=…;src=…` token
(`NodeTypeCompilationHelpers.BuildInputsToken`) written **in the same update that flips `Pending`**,
recording the framework identity, the installed-module fingerprint and the source snapshot that
dispatch was made against. `IsSatisfiedByInFlightCompile` absorbs only on an exact match.

Two rules keep the field meaningful, and both are mechanical rather than conventions to remember:

1. **Non-null means *in flight*, and nothing else.** Every terminal write — `Ok`, `Error` and
   `Unavailable` alike — clears it. A stamp that outlives its compile makes non-null mean "in
   flight **or** finished at some point", and the absorb read branches on exactly that field.
2. **Every flip to `Pending` goes through `NodeTypeCompilationHelpers.DispatchPending`.** Twelve
   production sites dispatch a compile — the first-build kickoff, the persisted-`Compiling`
   recovery, the framework-stale re-drive, the adoption refusal, the sources watcher's parked
   auto-retry, the release watcher, the failed-verdict re-drive, `EnsureCompileDispatched`, two
   enrichment self-heals, `CreateReleaseRequest`, and the pre-warmer's missing-bytes rebuild — and
   `DispatchPending` is the only place any of them may write the status.

Rule 2 is what makes rule 1 hold. Before #3390 the stamp was a call each door had to remember:
eleven of the twelve did not, so a compile started by any of them was **unstamped**, every request
arriving during it parked, and the parked trigger re-fired on that compile's own terminal
write-back — one logical event, two compiles, each invalidating the type's instance hubs and raising
a *newer build available* adornment (#2544 measured pairs 65 ms apart and seven compiles for one
merge). A write site that simply does not mention a field is invisible on review, which is why
`DispatchedBuildInputsInvariantGuard` now asserts both halves over `src/` — one Pending write, all
terminal writes clearing — classifying the assigned expression rather than matching a spelling, so a
status written as a ternary cannot slip past it.

🚨 **Stamping accurately is not the same as absorbing eagerly, and the difference is the safety
property.** The token describes the inputs the dispatch was made *against*; it promises nothing
about the future. If the sources, the framework or the module set move afterwards, the next
request's token differs and it **parks** — which is also the right answer when one boot resolves two
different module sets seconds apart (#3395): an accurate `mod=` makes that mismatch visible to the
absorb read, where an absent stamp merely hid it behind a park that happened to be correct. Force
(`RequestedReleaseForce`) is never absorbed.

### The store address is a TRIPLE, and it moves together or not at all

`LatestAssemblyCollection`, `LatestAssemblyPath` and `LastCompiledVersion` are not three independent
facts — together they address one blob, and `NodeTypeBatchBake` relies on that in as many words:
*"LastCompiledVersion always names a store key that has bytes."*

`ApplyCompileSuccess` takes each of them from the compile result, falling back to the value already
on the definition when the result carries none. That fallback is the contract: **a compile whose
upload did not happen must leave the previous address exactly as it found it.** The upload is
allowed not to happen — a `NullAssemblyStore`, unreadable bytes, or a fault or timeout, which is
deliberately non-terminal because an upload failure has never failed a compile — and
`result.Version` is set in exactly one place, the projection over a successful `PutWithLocation`. So
a null there does not mean *"the version is missing"*, it means **nothing was stored**.

🚨 Until #3333, `LastCompiledVersion` alone broke that symmetry: it fell back to the node's version
*at stamp time* rather than to the previous stamp. A skipped upload then produced old collection +
old path + **new version** — a key the store never held, so `TryGetAssemblyPath` misses and
activation silently falls back to the default configuration, the #1368 outcome by a different road.
Because the stamp takes its value from the same projection that performs the `Put`, that fallback
was the *only* way the recorded version could disagree with the stored one.

Null is the honest value when nothing was ever uploaded, and it costs nothing: every reader already
applies its own `?? node.Version` (`MeshOperations`, `MeshDataSource`, `NodeTypeDataModelAreas`,
`NodeTypeEnrichmentHelpers`), so the guess belongs at the read — where it is a heuristic — rather
than frozen into the node as a claim about the store.

> 🚨 **The wait must be ORDERED AGAINST THE DISPATCH.** `CompilationStatus == null` reads as
> *settled*, and correctly so: for a static-only type, or one that already has a usable build,
> "never compiled" is a final answer and `EnsureCompileDispatched` deliberately leaves those alone.
> But a subscriber that attaches to the own-node stream *after* the dispatch is not guaranteed to be
> replayed the dispatch's commit — the reduced own-node pipeline seeds a new subscriber from a
> source that can lag a write the same hub has already applied. So the settle question could be
> answered by the **pre-dispatch snapshot**, whose status is still null, and the handler would
> compile inline anyway (issue #3265).
>
> The remedy is the same one `MeshNodeStreamHandle.UpdateOwn` uses for its own echo detection, and
> for the same reason: **accept only a state of the node at-or-past the version this caller
> established** — `NodeTypeContractHandler.SettledAtOrAfter`, gated on the version
> `EnsureCompileDispatched` reached. Never make the predicate stricter instead: refusing a null
> status would hold every static-only and already-built type for the whole 60 s settle budget.

Measured while this was broken (monolith, `DOTNET_PROCESSOR_COUNT=2`, 8 runs of 8): the dispatch
committed `v3 = Pending`, the settle wait was handed `v1` with a null status, two Roslyn runs went
off, and **two terminal success writes landed 16 ms apart** — the handler's first (store key `v1`,
no release path), publishing `CompilationStatus = Ok`; `RunCompile`'s second (store key `v4`, with
the release), re-stamping `CompiledFrameworkVersion`, `LastCompiledVersion` and the assembly
coordinates.

That second write is why **`Status = Ok` alone is not a completion signal** for anything that
intends to *write* to the node. With one driver there is exactly one terminal write and `Ok` is the
last word; with two, the first `Ok` opens a window in which a concurrent writer's field is
overwritten by the tail. Readers are safe either way (both writes describe a real build); writers
must not treat the first `Ok` as "the pipeline is finished".

### The bake ships from a SETTLED record, never from the first one it sees

The record and the store are two states, and a reader that takes them at different moments can
name bytes that are gone. The package installer requests a **release** for every type it installs
(the idempotence re-install too), and `ObserveNodeTypeRelease` completes when the
`RequestedReleaseAt` trigger has been **written**, not when the compile it starts has finished — so a
gate's report, and the bake behind it, can run while that compile is still in flight. The compile's
upload then lands under a newer store version, the file-system store evicts superseded versions at
write (it keeps the newest three), and the record the bake already read names a version the store
no longer holds: *"claims a usable build at v7 but the run's assembly store has NO bytes for it"*
(#3370, #3333 — measured on a tree that already carried the triple fix above).

`BakeOutput.CollectOne` therefore waits for the record to **settle** before it names the bytes —
`CompilationStatus == Ok`, `DispatchedBuildInputs` cleared (a terminal status clears it, #3390),
and no release request the watcher has not handled (the watcher's own pending test:
`RequestedReleaseAt` newer than `LastReleaseRequestHandledAt`) — and, if it never settles inside
the read budget, fails naming what was still in flight. The claim and the payload are read as one
state; no bound was raised. `BakeOutput.NotYetSettled` is the predicate, pinned by
`BakeReadsASettledRecordTest`.

### Explicit — Create Release

**The one entry point is `hub.RequestNodeTypeRelease(nodeTypePath, …)`** (`MeshWeaver.Graph/NodeTypeReleaseExtensions.cs`) — GUI, agents, and tests all call it. It writes the trigger onto the NodeType node via `stream.Update`: `RequestedReleaseAt` (a timestamp, so repeated requests are distinct), plus `RequestedReleaseForce` to bypass the "sources match the last compile" short-circuit and `RequestedReleaseBy` to attribute the release to the caller. The per-NodeType release watcher dispatches only while `RequestedReleaseAt > LastReleaseRequestHandledAt` — an idempotent CAS — and lands on the same `RunCompile`.

> 🚨 **Do not post `CreateReleaseRequest` from new code.** The legacy request/handler pair (`MeshDataSource.HandleCreateRelease`) still exists for already-migrated callers, but the canonical surface is the `stream.Update` trigger above. See [RequestViaStreamUpdate](/Doc/Architecture/RequestViaStreamUpdate).

Use this to capture a named release with author-written `ReleaseNotes`.

#### The pages offer the button only to a viewer who may compile

The request refuses a caller without `Permission.Compile` on the type. Every compile button on the
NodeType pages asks the same question first, so a page never offers a click the request would refuse:
**Recompile** / **Compile** on the Overview, **Create Release** on the Releases and Configuration
panes, and **Recompile** on the compile-failed page (MeshWeaver#8412). The question is
`hub.ObserveCompilePermission(path, userId)` — `Permission.Compile` through the hub's permission
evaluator, the same check the request makes — asked for the viewer the page renders for
(`LayoutAreaHost.ViewerContext`). The node menu already hid Compile and Recycle from that viewer.

- **Denied** — the buttons are disabled, and a line beside them names the permission and the
  partition whose Editor and Admin roles carry it (`ui.compileNotPermitted`). A global admin is not a
  data superuser: an administrator of the instance holds no Compile on a partition where they hold no
  role, so that line is what they see.
- **Not answered yet, or no verdict** — the buttons stay as the compile state decides. A degraded
  permission fold is not a refusal (#974); a click asks again and reports the honest no-verdict.

The verdict is published on the `NodeTypeStatusView` projection (`ReleaseDisabled`, `CompileDisabled`,
`CompileDeniedHint`), so the pages render at once and the buttons follow later grants or
revocations without a reload. The compile-failed page's Recompile goes through the same
permission-checked request (`ReleaseClick`). Before this change it wrote `RequestedReleaseAt` straight
through the stream, so it asked for no Compile permission and stamped no `RequestedReleaseBy`.
Proven by `CompileButtonsFollowTheViewersPermissionTest`.

#### 🚨 A release request builds every source edit written BEFORE it

The watcher may consume a request without compiling — "satisfied by the existing current build" —
when the record reads `Ok` and not `IsDirty`. `IsDirty` compares `CompiledSources` with
`CurrentSourceVersions`, and `CurrentSourceVersions` is what the sources watcher publishes from the
type's synced source query. That query trails a source write: the edit commits on the source node's
own hub and reaches the query a moment later. So "edit, then press Compile" could land the request
inside that window. The request was then stamped handled against the snapshot from before the edit,
nothing was dispatched, and the record sat at `Ok` + `IsDirty` with its request spent — the edit was
never built. Measured on CI as the platform-compatibility ladder's rung 4 (`IsDirty = True`,
`LastReleaseRequestHandledAt == RequestedReleaseAt`, the previous assembly). The race predates the
day it was found: the deterministic repro fails on a build a day older as well.

**The decision is now never drawn from a snapshot older than the request**
(`NodeTypeCompilationHelpers.AwaitSourceSnapshotCurrent`). Before deciding, the watcher reads the
LIVE version of every source the record names from that source's OWNER — one authoritative point
read each, as System — which are the versions the request was made against. It then waits,
reactively on the own node stream, until the published snapshot is at least that new, and only
then runs the unchanged decision: satisfied, absorbed by the compile in flight, or dispatched.
"At least that new" means every path the snapshot still lists shows the owner's version or newer,
and a path the owner deleted is gone. A path the snapshot no longer lists has LEFT the source set
(deleted, retyped away from `Code`, excluded by an edited `Sources`/`Tests` query) and counts as
converged — it was listed when the request was observed, so its absence is newer, never staler.
Demanding the owner's version for such a path would wait forever. The wait ends at the hub's first
instant of teardown (`ShuttingDown`), so no decision reaches a dying hub. Waiting also means a dispatched compile is
dispatched against a record that names the edit, so its source read cannot settle on the pre-edit
set (a set older than the record is refused — "A compile NEVER runs against an unestablished source set" below).
If a source's owner cannot be read, currency is unknown and the request is never treated as
satisfied — it compiles.
**The wait is bounded (#8413)** — `SourceSnapshotWaitBudget`, 30 s. A snapshot that never reaches the owners'
versions would otherwise leave `RequestedReleaseAt > LastReleaseRequestHandledAt` for good, across a restart
too (the same disagreement is rebuilt from the same rows): the installed package version read "Success" while
the page said the source changed and needed a compile, and no person could compile (#8412). Past the budget the
currency is unknown, exactly as for an unreadable owner, and the request compiles; the log says
`the source snapshot did not reach the versions the sources' owners hold`. The watcher reads the definition
through `ContentAs`, never a type test, so a record that arrives as JSON is not a watcher that silently never matches. The legacy `CreateReleaseRequest` handler (`MeshDataSource.HandleCreateRelease`)
decides `AlreadyUpToDate` through the same gate, and then waits for the compile state to settle
AGAIN before deciding, so it never acts on a compile that entered `Pending`/`Compiling` during the
wait.

**One request reads its sources once (#10132).** The watcher runs for every emission of the type's own
node while a request stands, and each run used to read every source again: a type with 283 sources sent
283 more requests for each change of its node. A repeat of a request that is already being decided now
starts nothing. It only makes the watcher look at the current node once more when that decision has
ended, so a decision that ended without a commit is still taken up again. A recycle during the wait
still drops the reads, and the next activation asks once itself.

What it does NOT cover: a source ADDED in the window. The live read only asks for paths the record
already names — a point read of an absent path is the storm shape — so discovering a new source is
still the source query's job.

Proven by `AReleaseRequestBuildsTheEditWrittenBeforeItTest`:
- Every edit followed immediately by a request is built. This fails on the pre-fix code on every
  run.
- A source retyped out of the set right before a request is decided and built without it.
- The gate's rule is pinned as a pure function: a left path is accepted, while a stale or
  owner-deleted listed path is refused.
- An edit with no request after it is not compiled.

### Re-triggering after a source edit

`RunCompile` records a `CompiledSources` snapshot — `{sourceNodePath → version}`
for every `Code`/`Test` node that fed the compile. When you edit a `Source/*.cs`
node, its version bumps. The mismatch against the snapshot marks the NodeType
dirty and triggers a recompile automatically — you never invalidate a cache by
hand.

A disk-cache candidate must also match the generated input for the captured source/test and
configuration snapshot. Its DLL completion time alone cannot cover an edit made while an earlier
compile was running. See [Compile Cache Input Freshness](../CompileCacheInputFreshness) for the
executed stale-byte/current-stamp regression and the unchanged-input cache control.

### 🚨 A release request is never latched behind a wedged in-flight status

`Pending`/`Compiling` is the single-flight lock, and the release-request watcher only acts on a
settled status, so a request that arrives while one is set waits for the compile's own terminal
write. When the compile never lands (a Pending flip no one dispatched, a Compiling whose activity
never started or whose pod is gone) that wait used to be silent and permanent: `requestedReleaseAt`
advanced on every `compile`, `lastReleaseRequestHandledAt` never moved, `compile` timed out with no
activity, and a recycle re-bound the same record. Now a request arriving past `InFlightStaleAfter`
(10 minutes; the floor, never the verdict) reaches the watcher, which settles the status
`Unavailable` (reason in `CompilationError`, Warning in the log) ONLY when no live compile owns it:
the compile activity is absent, finished, or has not been written to within the floor. A Running,
recently written activity (or one that cannot be read) is left alone, with a Warning saying the
request is waiting for it. The settle re-emits the own node at a settled status, so the same
watcher then dispatches the request. Pinned by `AReleaseRequestIsNeverLatchedBehindAWedgedCompileTest`.

### 🚨 …and an abandoned in-flight status does not wait for a request to arrive (#9425)

The settle above fired only when a release request ARRIVED, so with none arriving the lock held for
good: measured on two instances over 72 hours, 96 such settles, median age 70 hours, the oldest 30
days, each cleared only because an unrelated merge happened to raise a request — while the type
served its previous build and a source fix could not reach it. `AbandonedInFlightWatchdog` is the
missing clock, installed on every per-NodeType hub beside the release watcher: while the own record
is `Pending`/`Compiling` it re-checks every `InFlightStaleAfter`, and when the status is past the
floor and no live compile owns it (the same `CompileOwnerIsLive` read — a Running, recently written
activity owns it however long it runs) it raises ONE release request on the own record (Warning
`[AbandonedInFlightWatchdog]`). Everything after that is the path above: settle `Unavailable` with
its reason, then dispatch through the one `Pending` door; the watchdog writes no status itself. It
stops after three raises per activation without the type reaching `Ok` in between (the `Unavailable`
settle a raise itself causes does not count), at Error, so a compile that dies every time is not
re-run every ten minutes forever. Pinned by
`AnAbandonedInFlightCompileIsRedispatchedWithoutARequestTest` (negative control: without the
watchdog the abandoned scenario times out at `Compiling`). Not established by that change: what
abandons the compile in the first place.

### 🚨 A Pending is as old as its dispatch, not as the type's last release (#9425)

Both checks above need the age of a `Pending`, and until this change nothing recorded it: it was read
from `lastReleaseRequestHandledAt` or `lastCompileStartedAt`. Only the release watcher moves the first
when it dispatches; the adoption stamp, the sources watcher and the kickoffs flip `Pending` without
touching either. After a roll or an install, an adoption stamp dispatched a type, and the release
request that followed seconds later read that new `Pending` as old as the type's PREVIOUS release. It
settled the live dispatch `Unavailable` and dispatched again. The Warning then reported an abandoned
state of days or weeks that had never stood, and the watchdog had nothing to report because no
`Pending` had lasted ten minutes.

`DispatchPending`, the one Pending door, now stamps `lastCompileDispatchedAt` with the flip. A
`Pending` that already stands keeps its time, and a request absorbed meanwhile does not make it
younger. A record written before the member existed is still aged by the old marks, so one that really
stands is found. The settle Warning is written once per landed write. 🚨 So a "since" in a Warning from
an older build is an upper bound on the age, not a measurement. Pinned by
`APendingIsAsOldAsItsDispatchTest`.

### 🚨 …and the adoption gate never ends a Pending without an answer (#9425, #9725)

One thing that DID abandon it: the compile watcher's untracked-module gate. For module content it
first waits for this process's in-flight adoptions (`AfterInFlightAdoptions`, #8440), and that wait
completes EMPTY when this process's own prebuilt adoption covers the type — "do not park over a
build that landed". The watcher subscribed only to the answer, so an empty completion ended the
Pending it was called for: no compile, no hold, no `Ok`, no line above Information. A release
request that is not forced keeps the record naming the adopted build when it flips `Pending`, so it
is covered — and that includes the watchdog's own raise after its `Unavailable` settle. The raise
walked into the same empty completion every time, and after three raises the watchdog stopped at
Error. Now a covered Pending is settled `Ok` as the adopted build, through the same settle as #4413,
when the record names a usable, clean build. Otherwise a Warning names it. A gate whose tracking or
install-record read completes without an answer compiles, as an unreadable read already did. Pinned by
`AnAdoptionIsCoveredByIdentityNotByVersionTest.APendingFlipOverACoveredAdoption_SettlesOk_InsteadOfStandingPending`
(negative control: without the settle the record is still `Pending` after the cross-silo window).
The settle asks the registry again on the current record rather than trusting the wait's emptiness
(#9793). On a live hub, a NOT-covered answer (a write landed between the wait and the re-ask) or an
own stream that completed without a record sends the type through the gate once more, which ends in
a compile, a hold or a park. A second such answer for the same `Pending`, or a hub going down, leaves
it for the watchdog with a Warning that says which case it is (`NextStepAfterCoveredSettle`, pinned by
`ACoveredSettleNeverLeavesALivePendingStandingTest`).

### Source and test queries — and naming them

Which Code nodes feed a compile is declared on `NodeTypeDefinition.Sources` /
`Tests` as mesh queries (defaults: `namespace:Source scope:subtree` /
`namespace:Test scope:subtree` — the conventional sibling namespaces). Each entry
may carry an optional `name=` prefix, e.g.
`"shared=@SocialMedia/Post/Source/Platform"`. The name is display-only: the
NodeType side menu groups the resolved files under it (unnamed entries land in
the default `src` / `test` group), while the compiler strips the prefix and
behaves identically. `CodeQueryResolver` is the single expansion/grouping
implementation, so the files shown in the GUI are exactly the files that
compile.

A group whose queries share one root OUTSIDE the type's own subtree — the
`shared=@X/Source` case — gets a heading that LINKS to that root
(`NodeTypeLayoutAreas.SharedGroupHref`), so the reader can open the shared
source itself; the type's own groups stay plain toggles. Before
[#9458](https://github.com/Systemorph/MeshWeaver/issues/9458) every group heading
was a toggle only, and a reader clicking "shared" to reach the shared source got
nowhere.

#### 🚨 `@` is ABSOLUTE and never rebases — so a tree carrying one is not relocatable

The grammar has both forms, and the difference is load-bearing:

| entry | `CodeQueryResolver.Expand` yields | addressed against |
|---|---|---|
| `namespace:Source scope:subtree` (no `/` in the value) | `namespace:{selfPath}/Source scope:subtree` | **the declaring NodeType** — rebased by `RebaseRelativeNamespace` |
| `shared=@Other/Type/Source` | `path:Other/Type/Source` **and** `namespace:Other/Type/Source scope:subtree` | **the mesh root** — verbatim, never rebased |

That is deliberate and must stay so. The dominant use of `shared=@…` is a
genuinely cross-partition include — `Store/Plugin` pulls in
`shared=@Store/Coupon/Source`, `@Store/Core/Source`, `@Store/Licensing/Source`
— and rebasing those under the declaring node's prefix would silently redirect
every one of them.

**The consequence, which is a property to know rather than a bug to fix: a tree
containing an absolute cross-reference cannot be imported under a prefix.**
Import `Northwind/Product` — whose `sources` name
`shared=@Northwind/AnalyticsCatalog/Source/Supplier` — as
`MeshWeaver/samples/Graph/Data/Northwind/Product`, and the reference still
resolves against `Northwind/…`, a root that does not exist on that mesh. The
compile then fails with `CS0246` on the shared types while
`failedSourceQueries` names the two unresolved entries exactly. Nothing is
missing; one reference is un-rebased, and nothing in the compiler can rebase it
without breaking the cross-partition case.

The remedy is at the INSTALL boundary, not in the resolver: **install a package
at the root its sources were authored for.** MeshWeaver#4174 is the worked
instance — the mirrored `samples/` subtree was retired and `Northwind` installed
at its own root as a `Store/Plugin` catalog entry, after which the same
`shared=@…` values resolve as authored.

### Declared source generators

A package can ship a Roslyn **source generator** as plain source, and in-mesh
NodeTypes that use the package get the generated code at compile time — on a
deployed portal, in the bake and in `mw-plugin-test compile`/`build`, with the
same result (policy
[`declared-source-generators`](../PolicyNotProse)). The BusinessRules package
uses it for its scope generator, so an `IScope<TIdentity, TState>` gets its
`…Proxy` implementation generated instead of hand-written.

**Declaring one.** The NodeType that owns the generator lists its source files
in `generators`, as Code node paths **relative to the type**. The files sit
outside `Source/` and `Test/`, so they are not also compiled as ordinary
sources:

```json
{
  "$type": "NodeTypeDefinition",
  "generators": ["GeneratorSource/ScopeCodeGenerator"]
}
```

An entry that is absolute, starts with `@`, or contains `..` is refused: a
package can point only at its own content.

**Who gets it — opt-in per dependent.** The generator runs over:

| compile | gets the generator? |
|---|---|
| the declaring type itself (its own `Source/` + `Test/`) | yes |
| a type whose resolved sources reach into the declaring type's `Source/` or `Test/` (`"shared=@BusinessRules/Scope/Source"`) | yes |
| any other compile — including on an instance where the package is installed | **no** |

The owners are found from the resolved source paths, with the same
`{owner}/Source/…` rule the cell-surface gate uses
(`DeclaredGenerators.CandidateOwners`).

**How it runs.** The mesh compiles the declared files against the host's own
reference set (which carries the Roslyn the process runs), deterministically,
and loads the result into a **collectible load context of its own**. That
context resolves Roslyn from the default context, so the generator implements
the host's `ISourceGenerator`. Built generators are kept by the compile owner's
`SourceGeneratorLedger` — the runtime compile service, or one bake run — never
statically. Two revisions of one generator, for example before and after a
package update, are two builds in two contexts. Neither is refused, unlike a
second build of a `#r "nuget:"` generator, which shares the default context
(#7444).

**Content key.** Each declared generator is recorded in the generated compile
input as
`[assembly: AssemblyMetadata("MeshWeaver.DeclaredGenerator", "{owner} sha256:{hash}")]`,
where the hash covers the generator's file paths and text. Because it is in the
text, it is part of every content key computed over that text: the runtime's,
the bake's, the cross-run compile cache's and the re-evaluation lane's. Editing
the generator therefore rebuilds its consumers, and a compile that runs no
declared generator keeps exactly the key it had.

**Failure is loud.** A declared file that is absent, or a generator that does
not compile, fails the consumer's compile with a message naming the declaring
type and the file. A declaring owner or file that cannot be READ in time is
`Unavailable`, like any other unestablished source set, and is retried. None of
these compiles the type without the generator: that would ship an assembly
missing the code the declaration exists to produce.

**Not covered yet.** Scripts and interactive-markdown cells run no declared
generator. The language-service paths (hover, completion, the `/code`
pre-flight) do not either, so they do not see generated members. Core's local
harness `run-node-tests.py` does not build declared generators.

**Why it is shaped this way.** The earlier plan (MeshWeaver#463,
MeshWeaver.Plugins#54) was to inject the scope generator into every compile on
an instance that installed the plugin. It was changed on purpose:

- **Opt-in.** A package must not change what an unrelated NodeType compiles to.
  The silo wedge that took scopes out of the platform (#463) came from
  scope-using types activating where nobody asked for them.
- **Declared.** The generator a compile runs is named in committed content
  (policy `declared-not-derived`). It is not derived from a DLL that happens to
  sit next to the app. That probe (`GeneratorPipeline.BuiltInGeneratorPaths`) is
  removed: no deployed image ever carried the file, so it could only make a dev
  tree and a portal disagree.
- **Built from source by the mesh.** BusinessRules is a pure content package,
  with no compiled module and no build lane of its own. Module bundles carry no
  analyzer assets. Compiling the declared source where the consumer compiles
  needs neither, and keeps the generator and its consumers in one versioned
  package.

---

## Watching compile progress

Every compile runs on its **Activity hub** at `{nodeTypePath}/_Activity/compile-{id}`,
created by `NodeTypeCompilationActivity.Start`. Subscribe to it as a normal MeshNode
stream:

```csharp
workspace.GetMeshNodeStream(activityPath)
    .Select(n => n.Content as ActivityLog)
    .Where(log => log is not null)
    .Subscribe(log =>
    {
        // log.Status   : Running → Succeeded / Failed / Cancelled
        // log.Messages : streamed Roslyn diagnostics + progress lines
    });
```

The activity path is surfaced in two places:

- `NodeTypeDefinition.LastCompilationActivityPath` — on the NodeType itself.
- `NodeTypeRelease.CompilationActivityPath` — on each release, succeeded *or* failed.

This means you can always drill from a release back into its full Roslyn output,
regardless of whether it compiled successfully.

The NodeType's own `NodeTypeDefinition.CompilationStatus` reflects the terminal
outcome: `Compiling` while in flight, then `Ok` or `Error` (with
`CompilationError` carrying the formatted diagnostics).

### Compile history is bounded: the newest N plus the last failure

Every Roslyn compile writes a NEW `{nodeTypePath}/_Activity/compile-*` record. Before retention,
nothing ever removed one. Measured on memex.systemorph.com on 2026-10-09: 325 records under
`Crm/Interaction` (six weeks), more than 200 under `Store/Installer`, and 79 under
`Hosting/InstanceAction` in nine days. Deleting the retired `Crm/Client` then took more than 60 s,
because the recursive delete paid for every record.

The owner now prunes its own history at the moment it writes the newest record. Right after the
terminal write of a compile's activity, `CompileActivityRetention.Prune` lists the type's
`_Activity` children through the query index (a children listing, where a stale answer is
harmless). It removes, through `IMeshService.DeleteNode` and as System, every compile activity
except these:

- the newest `KeepLast` (default 10),
- the newest one whose status is `Failed`,
- the one this compile just wrote (the one `LastCompilationActivityPath` points at),
- anything that is not a compile activity: neither the `compile` id prefix nor the `Compilation`
  category, or no timestamp.

One prune removes at most `MaxDeletionsPerRun` (default 50), oldest first, so a backlog drains
over successive compiles. A failed removal is logged per row and retried by the next compile. It
never fails the compile. The bounds are declared in configuration:
`Compilation:ActivityRetention:Enabled`, `:KeepLast` (clamped to at least 1) and
`:MaxDeletionsPerRun`. Releases older than the retained window keep their
`CompilationActivityPath`, but the activity it names may be gone.

Pinned by `CompileActivityRetentionTest` (Graph.Test). It checks the selection as a pure rule, a
prune through a real mesh that leaves exactly the newest 10, the last failure and another writer's
activity, idempotence, and the negative control: a disabled policy removes nothing.

---

## Every stage is bounded — a compile can never park at `Compiling`

`CompilationStatus` is also the **single-flight lock**: the compile watcher fires only on a
transition *into* `Pending`, and the `Pending → Compiling` flip inside the owning hub's
serialized `Update` elects exactly one dispatcher. Two concurrent triggers therefore produce
one run — but the corollary is that a trigger arriving while the type is `Compiling` is
**absorbed** by design. So a compile stage that never answers does not merely run late: it
strands the NodeType at `Compiling` for the life of the activation, with nothing able to
restart it.

Every stage consequently has a wall clock, and the compile subscription is guaranteed to
produce exactly one terminal status — an *empty* completion is caught by a totality guard, and
**no** completion by these bounds. All four are tunable on `CompilationCacheOptions`:

| Stage | Option (default) | On expiry |
|---|---|---|
| Source snapshot — the one-shot read of the source set | `SourceSnapshotTimeout` (30 s) | `Unavailable`, naming the source query that never emitted — **not** `Error`; see below |
| `roslyn-compile` — NuGet restore, source generators, `Emit`, disk write | `RoslynCompileTimeout` (5 min) | `Unavailable` naming the leg, the lane occupancy and the GC pause share (`CpuLaneExpiredException`, #6195); the stage is **cancelled**, so an unreachable package feed stops instead of pinning a compile thread, and the failed-verdict re-drive retries it — see [Compiling Off the Thread Pool](../CompileOffTheThreadPool) |
| `assembly-load` — assembly load, `GetTypes`, provider reflection, config instantiation | `AssemblyLoadTimeout` (2 min) | `Error` naming the leg (a running type initializer cannot be interrupted, so the stage is abandoned, not cancelled) |
| `assembly-store-upload` — publishing the bytes to the `IAssemblyStore` | `AssemblyStoreUploadTimeout` (2 min) | **Not** an error: an upload failure has never failed a compile, so the compile settles `Ok` with a warning naming the leg on its ActivityLog — the assembly is usable locally but cross-silo activation will not find it |

A tripped bound is never something to raise: it means a stage stopped answering or ran slower than
its bound, and the message names which one. A `roslyn-compile` expiry is retried automatically (it
formed no verdict); for the others, fix that stage, then retry with **Create Release** / the Compile
button — the terminal status is settled, so the next trigger dispatches normally.

### 🚨 A compile NEVER runs against an unestablished source set

The source snapshot is a stage whose failure is **not** a compile verdict, and it settles
`Unavailable` instead of `Error` (so does a `roslyn-compile` expiry, above).

Discovery races two legs — a direct `IMeshService` read and the cached synced query — and each
leg issues one query per declared `Sources`/`Tests` entry. Those queries can fail
*independently*: a `shared=@Other/Partition/Source` entry crossing into a busy peer silo
answers with a `SubscribeRequest` timeout while the type's own `Source` query answers fine. The
snapshot therefore carries an **establishment verdict** (`SourceSnapshot.IsEstablished`), not
just a list:

| Snapshot | Meaning | What the compile does |
|---|---|---|
| Established, non-empty | every query answered, here are the sources | compile |
| Established, **empty** | every query answered and matched nothing (sources deleted, or a configuration-only type) | compile — a failure then classifies `NoSources`, which does not gate a rollout |
| Any, on a type its repository **retired** | the definition carries `pendingRetirement` (held for its remaining instances), or the definition node no longer exists | a failure classifies `Retired` / `Removed` — content verdicts that never gate; see [Dangling NodeTypes](../DanglingNodeTypes) → *The bake gate* |
| **Unestablished** | at least one query errored or never answered | **refuse**: throw `SourceDiscoveryUnavailableException`, stamp `CompilationStatus.Unavailable` |

A failed leg used to be swallowed (`.Catch(_ => empty)`), so the surviving legs' **partial** set
won the race and reached Roslyn — which then emitted a completely genuine-looking
`CS0246: The type or namespace name 'ScopeLibrary' could not be found` about code that was
fine. The bake readiness gate cannot tell that from a real image regression, so a rollout
stalled on healthy content (issue #1218; the public instance 2026-08-11, 14 of 56 sampled types).

An unestablished report never *wins* the race either — it is held until both legs have
answered, so one dead query cannot veto a healthy cached set. It only settles the snapshot when
nothing else could.

Downstream, the `Unavailable` stamp already means the right thing everywhere: the instance
overlay drops "please correct the code" for the retry copy (#641),
`EnsureCompileDispatched` treats it as "never determined" and re-dispatches on the next
**request** (never a timer), and `DynamicTypePreWarmer.WarmOne` reports `PreWarmStatus.TimedOut`
— which `NodeTypeBakeGateState` files under *not evaluated* rather than as a regression. A real
Roslyn error on an established set is untouched: `Error` → `CompileError` → it still gates.

**The page is in the viewer's language; the reply is not.** Every activation error page takes its
heading, reason, summary and guidance from the text catalog when it renders
(`NodeTypeEnrichmentHelpers.WithCauseOverlay`, #10231). Compiler output, loader messages and
recorded text without a key are shown as recorded, and the reply to a typed request
(`UnhandledMessageNack`) stays English because callers and logs read it.

---

## Activations behind an in-flight compile show LIVE progress — never a silent park

An instance hub activating while its NodeType is `Pending`/`Compiling` waits for the compile
to settle — but only **briefly** in silence. After a short grace
(`NodeTypeEnrichmentHelpers.InFlightOverlayGrace`, 5 s), the activation stops holding every
delivery and settles onto the **compilation-in-progress overlay**
(`WithCompilationInProgressOverlay`):

- **Every area of the instance renders the type's live progress page**
  (`NodeTypeLayoutAreas.CompileProgressView`): current status, the streaming compile
  activity log, and — when more types are queued (the framework-bump warm-up recompiles
  every dynamic type) — the whole sweep as an "N of M types compiled" progress bar with the
  type currently compiling and the queued count. On `Ok` it redirects back to the area the
  caller asked for, so a deep link survives the wait.

  The overlay registers `Overview` by name plus a **catch-all** guarded by
  `LayoutDefinition.HasNamedRenderer` — the type's own areas (`KeyMetrics`, …) do not exist on
  the overlay hub, and covering only `Overview` did not remove the silent park, it relocated it:
  every other area answered `"**Area not found** — No renderer is registered for area
  `KeyMetrics`"`, a terminal-looking verdict for a state that resolves itself in seconds
  (issue #1411). The guard is what keeps the catch-all off areas the default node configuration
  already owns — two renderers for one area are last-wins-*destructive*.
- **Typed requests fail fast** with `ErrorType.CompilationInProgress` naming the NodeType
  (`UnhandledMessageNack`), instead of parking until the caller's own 60 s request timeout.
  Area clients handle that NACK by swapping to the type's `Progress` area
  (`AreaErrorClassifier.TryGetCompilationInProgressNodeType`).
- The standard **overlay self-heal** watches the type: the compile's terminal write advances
  the node version, the watcher recycles the instance, and the next access enriches against
  the settled build.

A compile that settles inside the grace never surfaces any of this — short compiles activate
the real hub directly. The grace is a *visibility* bound, not a compile bound: the compile
keeps running however long it needs (see the stage bounds above).

---

## A floor refusal is its own card — never the timeout card

A replica below its type's **package floor** — the root's `minMeshVersion` (#7467) or a
`requires` range on another package (#6195) — neither compiles nor loads the type, and stamps a
compile it declined as `CompilationStatus.Unavailable`. That status is shared with genuine
"state undetermined" outcomes (a settle wait that timed out), and the instance page used to
render both with the same copy: *"This item's type did not report its compilation state in time …
the last attempt timed out … **Recompile** forces a fresh attempt"* — directly under the floor
sentence (*"package 'Marketing' requires platform ≥ 4.0.13190; this instance runs 3.1.13482"*,
a 3.x memex instance, 2026-11). Nothing timed out, and no compile on that instance can meet a
floor.

So the enrichment asks the floor (`INodeTypeDependencyFloor`) **live, for the replica serving the
page**, before it reads `Unavailable` as "undetermined" — the record is shared, the question is
about this replica, so it is asked rather than parsed out of `CompilationError`. Below the floor,
the instance serves `WithBelowPackageFloorOverlay`: the floor sentence verbatim, copy from the
catalog (`ui.belowPackageFloorIntro` / `ui.belowPackageFloorGuidance`, English and German) that
names it a floor refusal, says **Recompile will not help**, and names the two ways out — upgrade
the instance to a platform (and packages) that meet the floor, or sync the package from the branch
of the instance's own platform line. The NACK is unchanged (`CompilationFailed`, naming the
refusal). Pinned by `BelowPackageFloorPageTest` and
`ABelowFloorReplicaRequestsNoSharedRecompileTest.AnUnavailableRecord_*`.

### A requirement on a content-only package is judged too

A `requires` range is judged against the module the replica LOADED for that dependency — and a
package that ships node sources and **no module** (`Process`) never has one, so until 2026-11-29 such
a requirement was "not judged" and the type compiled against whatever the mesh held. Measured on
memex-cloud: Underwriting 4.6 declares `Process@^4.4.0`, its sync source advanced it while the
instance held Process at 4.3 (the 4.4 update waiting on its platform floor), and
`Underwriting/Offer` and `Underwriting/Submission` compiled, failed `CS1061 RequiresRole` /
`CS0117 HeldRoles` / `CS0117 MenuOffers` and PARKED. `NodeTypeDependencyFloorReader` now reads the
dependency's own package root for each requirement with no loaded module and judges its declared
`content.version` (a two-part series stands for any release of it, so an open range is judged at its highest patch and an exact pin on MAJOR.MINOR) — an unmet one is the same
`Unavailable` floor refusal as an unmet module, never `Error`, never parked. No dependency root, no
version or an unorderable one abstains. Pinned by
`ACompileDependencyFloorReadsThePackageRootTest.AContentOnlyRequirement_*`.

## A fault card must not outlive its cause — the overlay RE-EVALUATES

The overlay is a **degraded binding with a lifetime**, never a verdict. Enrichment binds a
per-instance hub's configuration exactly once — the re-enrichment short-circuit
(`node.HubConfiguration != null`) is what makes activation cheap — so a card applied during a
bad ten seconds is served for the grain's whole lifetime unless something *revokes* it. That
revocation is `ArmOverlaySelfHeal`, and its correctness rests on one rule:

> 🚨 **The heal signal must not share a failure mode with the fault.** Both original heal routes
> — the version-advance and the grace re-read — subscribe
> `meshHub.GetWorkspace().GetMeshNodeStream(nodeType)`: *the same stream whose silence made the
> enrichment slow path time out*. When that stream stops emitting, the fault and its cure vanish
> together and the card is permanent.

That is not hypothetical. On **2026-08-17** (issue #1814) a deploy left the first pod compiling
269 types; page requests inside that window latched the card onto ~12 plugin roots
(`Training`, `Video`, `RolePlay`, `Edu`, `Chess`, `Collaboration`, …). `Store/Plugin` then
compiled **successfully on both pods** — and **1 h 24 m later** an anonymous browser still got
the card, while neither pod had logged a single overlay or "did not settle" event in the
preceding 30–40 minutes. Nothing was retrying. Recycling the twelve roots by hand was the only
remedy, and the card's own copy ("the page recovers automatically … this instance recycles
itself") was straightforwardly false.

So the watcher has a third route that owes the stream nothing:

- **`AuthoritativeTypeRead`** — a one-shot `path:{nodeType}` query through `IMeshQueryCore`, as
  System. It reads the mesh's **query providers (storage)**, not a cached stream, so a mirror
  that can never learn it is stale cannot suppress it.
- **A widening ladder, not a poll** — `45 s → 90 s → 3 min → 6 min`, then **10 min for ever**
  (`ReEvaluationLadder` / `ReEvaluationCeiling`). One read per rung, each capped by
  `ReEvaluationReadTimeout` and serialised with `Concat`, so a slow read can never overlap the
  next rung. At the 2026-08-17 blast radius that steady state is ~72 single-node reads an hour
  across the whole mesh. **The ladder never stops** — a re-evaluation budget that ran out would
  re-create precisely the defect it exists to remove.
- **A faulted or empty read is not a verdict** — it is logged and the ladder asks again. Giving
  up quietly is how the card latched in the first place.
- **Loud on non-convergence** — a re-read that still finds no usable build logs the type's
  status/assembly/framework; past the last rung it does so at `Warning`, next to the existing
  admin notification at `StuckReportDelay`.

### …and the recycle it orders is SPACED, because it destroys its own watcher

The heal disposes the instance hub — taking the watcher with it. The replacement hub arms a
**fresh** watcher whose ladder starts at the first rung, so a pair whose *re-enrichment* keeps
faulting (a type that reports a usable build the instance still cannot bind — #1814's
deterministic cross-hub `Conflict`) would recycle every 45 s for ever. No state inside the
watcher can bound that, because the bound has to outlive the thing being bounded.

`OverlayHealBudget` (mesh-scoped singleton, registered in `AddGraph`) is that memory, keyed by
*(instance, NodeType)*. The **first** heal is never delayed; each further heal inside a 30-minute
window waits out a widening spacing (45 s → 90 s → 3 min → 6 min → 10 min). It **defers** a
recycle, never cancels one, and a pair that heals once and stays healthy is forgotten.

Pinned by `OverlaySelfHealWatcherTest` (silent stream → heals unaided; still-broken type → keeps
its card on single-digit reads per hour; faulted/empty read → ladder continues; non-converging
loop → bounded recycles, with the un-budgeted control in the same test) and
`OverlayHealBudgetTest`.

---

## Cancelling a compile

Compilation is an Activity, so it cancels through the **Activity Control Plane**
(see [ActivityControlPlane](/Doc/Architecture/ActivityControlPlane)) — patch the activity's
`RequestedStatus`, never post a bespoke cancel message:

```csharp
hub.CancelActivity(activityPath);
```

The activity hub's control-plane watcher sees the patch and tears the compile
down; the activity and the NodeType settle to `Cancelled` / the previous status.

---

## Where releases live

Releases are MeshNodes at `{nodeTypePath}/Release/{version}`, with content type
`NodeTypeRelease`:

| Field | Description |
|---|---|
| `Version` | `{yyyyMMddHHmmss}-{hash}` by default (chronologically sortable), or an explicit label supplied at Create-Release time. |
| `Code`, `HubConfiguration`, `ContentCollections` | The exact inputs that were compiled. |
| `FrameworkVersion` | The MeshWeaver version this release was built against. |
| `AssemblyPath` / `PdbPath` | The compiled DLL on disk — stable per `(NodeType, Version)`, never deleted while any ALC may still hold it. |
| `Status` | `Succeeded` (loadable, candidate for "active release") or `Failed` (kept as history; the previous succeeded release stays active). |
| `SourceVersions` / `TestVersions` | `{codeNodePath → LastModified.UtcTicks}` snapshots of the source and test files that went into the release — the release page renders them as navigable lists, so every release knows exactly which file versions it was built from. |

`NodeTypeDefinition.LatestReleasePath` always points at the most recent release;
the full release history is the set of `Release/*` children.

### 🚨 A publication is durable and verified, or it is REFUSED — a full volume publishes nothing

**Measured on the control instance, 2026-09-08.** `/data` — the ReadWriteMany Azure Files share
holding `/data/assembly-cache`, the module generations and the prebuilt bundles — sat at **3 MiB
free of 16 GiB**. Every recompile of `Hosting/InstanceAction` then went through *unchanged*: Roslyn
emitted into the pod-local `.mesh-cache`, the emit was digest-verified there, the bytes were copied
into the store, the terminal write minted `Release/20260908133359-…` naming the copy, and the same
pod's first load of that copy failed with `BadImageFormatException: Bad IL format`. The reader
deleted the fragment "for regeneration", the next activation's store miss compiled again, and the
cycle produced three Releases (v851, v855, v859) in two minutes for bytes that were never there —
while the `InstanceAction` node behind a live deployment restart stayed an untyped `JsonElement` on
both replicas.

Nothing in the pipeline had lied; it had simply never asked. The store copy was
`File.WriteAllBytes` + rename. On a Linux CIFS mount `write(2)` lands in the page cache and returns
success; the server's `ENOSPC` surfaces only on **writeback** — at `fsync` or `close` — and .NET's
`SafeFileHandle` discards `close(2)`'s return value. So the rename published a short file under a
complete-looking, content-hashed name, and `PublishBytes`'s first-publish-wins rule then guaranteed
nobody could ever replace it: an existing name is "identical bytes by construction".

**The rule now.** A store publication (`AtomicFileWrite.PublishBytes`, which
`FileSystemAssemblyStore.PutWithLocation` writes through) is:

1. written to the staging name, **flushed to disk** (`FileStream.Flush(flushToDisk: true)` — the
   `fsync` that surfaces a writeback error where the kernel reports one), closed;
2. **read back by length** and compared with the bytes handed in — which catches a volume that
   dropped bytes without reporting anything at all;
3. renamed into the discovery namespace **only when both agree**. Otherwise the staging file is
   removed, the target never appears, and a `ShortWriteException` carries the path, the bytes
   written, the bytes the volume kept, and the volume's free/total space.

A short write is deliberately **not** read as "the concurrent writer won": on a full volume the
other replica's file is short too, so `PublishBytes` throws rather than answering `false` there.

**The refusal is the compile's verdict.** `UploadToStoreIfNeeded` treats an `IOException` out of the
store as TERMINAL (`AssemblyPublicationException`, carrying the compile's transcript): the terminal
handler writes `CompilationStatus.Error` with the refusal and the disk numbers as
`CompilationError`, skips `TryCreateReleaseNode`, stamps no `LastCompiledVersion` and no assembly
coordinates, and leaves the previous build's coordinates in place. The activity reads **"Assembly
NOT PUBLISHED — Roslyn produced it, but the assembly store did not keep the bytes"**, never "Roslyn
failed" — the reader must be sent to the disk, not to the source. Because it is an infra fault, the
park registry classifies it as non-deterministic: retried within its bound (a volume freed in time
self-heals), then parked with the reason on the record. The "settles Ok with a warning" contract
stays for what it was written for — a blob endpoint that TIMED OUT while the local emit still served
this silo — and for nothing that reports "accepted" over bytes that are not there.

**The reader names what it found.** `NodeAssemblyLoadContext.LoadNodeAssembly` still deletes a file
that fails to load (a fragment under a content-hashed name blocks every republication of those
bytes), but records **why** on `LastLoadFailure` — the exception, the file's length, the volume's
capacity — and `CompileResultFromAssembly` puts that on the verdict instead of "corrupt cached .dll
or a missing dependency". A 4 KiB file on a share with 3 MiB free is a full volume; the record now
says so.

**And `/health` says it first.** `storage_capacity` (Memex.Portal.ServiceDefaults, over the pure
`StorageCapacityHealth.Evaluate`) reports the volume behind the `FileSystemAssemblyStore` root as
**Degraded** — never Unhealthy: a replica on a full share still serves every page whose bytes are
loaded, and pulling it would turn "cannot compile" into "cannot serve" — when free space is below
`AssemblyCache:MinimumFreeMiB` (default 256 MiB), naming the path and the numbers.

**Recovery is operational, not a redeploy:** free space on the volume (the prebuilt-bundle
identity directories are the usual growth; see the retention work tracked separately), then press
Compile on the parked type — or wait for the park registry's bounded re-drive if the space came
back within it. What this change does NOT do: it does not verify an *existing* content-hashed file
at put time (a fragment from before this change is caught at load, above), and it does not reach
`AtomicFileWrite.PublishAsync`, the stream-to-path download path, which has no expected length to
compare against.

Pinned by `ShortWriteIsNotAPublicationTest` (the writer, the store, the reader, the health verdict —
each arm with a production-writer control) and `FullShareRefusesTheCompileTest` (the record a real
mesh writes: `Error` with the numbers, no Release, no pointer, "NOT PUBLISHED" on the activity).

#### A volume that REPORTS it is full is named too (#6940)

The volume can also refuse the write outright: `ENOSPC` (or `EDQUOT` on a share quota) at the
staging file's open, write or flush. That used to surface as the runtime's bare
`IOException: No space left on device : '/data/assembly-cache/<Type>/.tmp-….pdb.tmp'`, which names a
staging file and reads like a defect in the assembly store. `AtomicFileWrite.PublishBytesWith` now
turns it into a `VolumeFullException` (`VolumeFullException.IsOutOfSpace` reads the errno the runtime
carries as `HResult`, the Win32 code on Windows). The exception names the file, the bytes it carried,
and the volume's free and total space read at the moment of refusal, and it says nothing was
published. The staging file is removed as before. Every other IO fault keeps its own type.

Measured on memex-cloud, 2026-10-18 (governed `Logs` actions under `Ops/Actions/bug6940-*` on the
control instance): the first out-of-space line was **not** the assembly store. It was
`/data/modules/sets/000020982-….proposed.json` at 05:25:40Z. The assembly store's first refusal
came at 05:46:16Z, and the last refusal was at 06:42:15Z, on a pod started by the 06:41:43Z reboot.
So the assembly cache was one victim of a shared `/data` volume running out of space. What filled
the volume is **not established**. The retention reports that would say so log at Information, and
the portal's production log level is Warning, so none of them reached Loki.

#### The store's own share: the sibling axis

Within the store, one growth axis was unbounded. Emit is not deterministic, so every compile mints
a fresh MVID and therefore a new content-hashed name. A recompile that does not move the node
version publishes a new **sibling** of that version: a forced release, each replica compiling the
same version, a park-registry retry. Eviction at write kept the newest `KeepVersionsPerType`
**versions** and every sibling of each. Twenty recompiles of one version left forty files that no
record named. Eviction now also keeps only the newest `KeepBuildsPerVersion` (2) **builds** of each
kept version, ranked by write time. A build is a `(version, content hash)` pair, its dll and pdb
together. The just-written build is never a candidate. The safety argument is the one that already
covers an older version: the record names the newest publication by identity, an activation that
loaded an older sibling keeps its mapping, and a reader that still asks for it gets a recoverable
miss.

A publication writes its pdb before its dll, so eviction can meet a build that exists only as its
pdb. Such a build never counts against the build budget, so it can never displace the last dll a
version resolves to. It is never reclaimed while its writer may still be active, which is anything
younger than `InFlightPublicationGrace` (10 minutes). Once older than that it was abandoned and is
reclaimed. A refused dll publication does not delete the pdb it published, because a concurrent
writer of identical bytes shares that name and may be staging its own dll. The orphan is left to the
grace rule. A publication that reuses an existing pdb refreshes its write time, which restarts the
grace, and eviction re-reads a pdb-only file's write time right before deleting it. A retry that
reuses an aged orphan therefore keeps it. Only an openable dll counts as a build: an evicted dll that another replica still holds
stays listed on the shared volume but cannot be opened, so it takes no slot.

Pinned by `FileSystemAssemblyStoreTest.Twenty_recompiles_of_one_version_leave_a_bounded_directory`
and `The_sibling_budget_is_per_version`, and by `VolumeFullIsANamedRefusalTest`, which has a
negative control: a non-space IO fault is not renamed.

---

## Pinning an instance to a fixed release

By default, every instance hub of a NodeType binds to `LatestReleasePath` — a new
release automatically moves them forward. To freeze a NodeType (and all its
instances) on a specific historical build, set
`NodeTypeDefinition.RequestedReleasePath` to that `Release/{version}` path.

- While `RequestedReleasePath` is set, instance hubs resolve to **that** release,
  not `LatestReleasePath`.
- Creating a new release updates `LatestReleasePath` but **does not** touch
  `RequestedReleasePath` — pinned NodeTypes stay put until you clear or move the
  pin deliberately.

This is the supported way to develop against a fixed release: pin the NodeType,
compile freely, then unpin (or re-point) when you're ready to adopt the new build.

---

## When is a NodeType recompiled? — verify-before-skip

The kickoff does **not** trust a bare `CompilationStatus == Ok`. That value is
persisted into the NodeType MeshNode's JSON, so a stale `Ok` can easily outlive
the assembly that produced it — and, conversely, a later failed compile can leave
`Status=Error` behind a perfectly usable earlier build.
`NodeTypeCompilationHelpers.HasUsableBuild` is the gate: a compile is **skipped
only when all of these hold** —

1. `LatestAssemblyCollection` is populated (only a *successful* compile write-back sets it)
2. `LatestAssemblyPath` is populated
3. `CompiledFrameworkVersion` equals the **current** platform compatibility key
   (`FrameworkBuildIdentity.FrameworkVersion` in `MeshWeaver.Compiler`, `c<major>e<epoch>` —
   policy `platform-backwards-compatibility`, see [Module Versioning](../ModuleVersioning) →
   "The compatibility LADDER") **and** the running platform build lies in the record's range:
   `CompiledPlatformVersion` (the producing build — the floor) ≤ running ≤ `PlatformCeiling`
   (open when absent)
4. the dependency clause holds — **record-first** (#1707 slice 2): when the
   definition carries a per-type `CompiledDependencies` record (referenced
   assembly name → surface-id, read off the EMITTED assembly's AssemblyRef
   table + the reserved `!toolchain` entry), every stamped pair must still
   resolve identically in this environment — so a module update invalidates
   only its dependents, and a type that binds no module is valid on any
   deployment regardless of composition. A null record falls back to the
   legacy whole-set `CompiledModulesHash` vs `InstalledModulesFingerprint`
   comparison (null stamp or null caller keep the framework-only behavior)

`CompilationStatus` is deliberately **not** a condition — the assembly fields
self-heal across a stray `Status=Error`. The check is also **metadata-only**: no
store probe, no `File.Exists` — the kickoff prefers a redundant compile over a
blocking store round-trip, and a store that has lost the bytes is caught at
activation (`TryGetAssemblyPath` misses → `TriggerRecompileAndRetry`); the bake
probe's `NodeTypeBakeStatus.Classify` has the `BytesMissing` state for exactly
that gap.

🚨 **The `!toolchain` half of clause 4 is a PROXY, and it now demotes to a trigger
(#1976).** It hashes the toolchain closure's implementation MVIDs — 16 assemblies,
383 commits/30d — so it moves on changes that touch none of a given type's compile
input. When a stale-build verdict has already been formed *and* the store already
holds bytes under the live framework tag, the **re-evaluation lane** regenerates
what a compile would be handed and compares it with the build's stamped `!input`
content key: equal ⇒ the record is restamped and no compile is dispatched;
different ⇒ compile (a NEW invalidation — that branch used to skip
unconditionally); inconclusive ⇒ exactly the behaviour above, and never a
restamp. Full reasoning, including the one half that is deliberately still gated:
[The Toolchain Re-evaluation Lane](../ToolchainReevaluationLane).

**Adopt-before-compile (#1707 slice 3).** "If a pre-built lib exists, take it; only if not,
generate" holds at every entry point, not just at boot: a package INSTALL and a git-sync PUSH
first run their affected types through the deployment's bundle sources
(`IPrebuiltAssemblyConsumer.SeedForTypes` — the image's `prebuilt/` plus the CI-published
identity root, each assembly validated by the framework-identity and dependency-record gates),
and the **release-request watcher satisfies** a request that arrives while the node already holds
a valid build of the current sources — the trigger is consumed without dispatching Roslyn.
`RequestNodeTypeRelease(force: true)` remains the documented escape hatch and always compiles.
Anything not adopted compiles exactly as before — the "generate" branch is untouched.

🚨 **"Always compiles" has to hold in the compile watcher, not only in the release watcher
(#2818).** The release watcher bypasses its satisfied-branch on a force and flips the type
`Pending` — but the on-demand adoption step lives in the *compile* watcher, where every `Pending`
converges, and until #2818 that step asked the bundle sources again regardless of the force. On any
mesh whose bundle still resolved, a force re-adopted the very bytes the operator was trying to
replace and settled "without a Roslyn pass" with a fresh `LastCompileSucceededAt` over the same
`LatestAssemblyMvid`; it only worked where the bundle had gone missing. This is what left the stale
prebuilt of #2813 unrecoverable on a node whose source was already fixed. Now a `Pending` that
carries `RequestedReleaseForce` skips adoption and dispatches (or parks, under `RequirePrebuilt`,
with the park's named reason), and every terminal stamp — `ApplyCompileSuccess`,
`ApplyCompileFailure`, `ApplyGateSettle` — sets the flag back to `false`, so a spent force can never
suppress adoption for a later, unforced trigger. The regression
(`NodeTypeOnDemandAdoptionTest.AForcedRelease_NeverConsultsTheBundleSources`) asserts the
discriminating fact — the forced `Pending` never *consults* the consumer — rather than the MVID
moving, because a force on a type whose bundle does not resolve compiled correctly even before the
fix. Its third phase found the adjacent gap: the on-demand step judged an adoption "landed" by
`HasUsableBuild` alone, which a type's PREVIOUS build already satisfies — so a consumer that
reported an adoption it never wrote back stranded such a type at `Pending`. Landed now also
requires `CompilationStatus == Ok`, which is what a real `PrebuiltAssemblySeeder.Seed` stamps.

Anything else triggers a recompile. This makes a cold hub start **self-healing**:

| Situation | Why the bare record lies | Caught by |
|---|---|---|
| Cleaned-up cache / lost store bytes | The record still points at them | Activation store probe (`BytesMissing`) |
| **MeshWeaver redeployed with a breaking change** | The cached DLL bound against the *old* framework surface (ABI-stale) | Rule 3 |
| Module updated | The cached DLL may bind the replaced module's old ABI | Rule 4 |

### 🚨 Bytes missing on THIS pod are re-FETCHED from what was shipped before anything recompiles (#6052)

The NodeType record is SHARED (database); the assembly store behind it may not be. A per-pod
`FileSystemAssemblyStore` (collection `local`) holds bytes for the pod that wrote them only, so a
type compiled or adopted on pod A leaves a record naming bytes pod B never held. Before #6052 pod
B's only recoveries were `TriggerRecompileAndRetry` — which flips the type `Pending` *through its
owner*, so the compile, and the bytes, landed on pod A again — and after one attempt the
assembly-unavailable card. On a client estate that read `bake-report bytesmissing=93` on both pods.

When the record's bytes were a SHIPPED build, the registry still has them, exactly. So every place
that resolves a record's build — activation (`NodeTypeEnrichmentHelpers.ResolveAssembly`), the
content-type registration pass and the boot sweep's `BytesMissing` set — asks
`ShippedBuildRefetch` (`src/MeshWeaver.Mesh.Contract/Services/IShippedBuildSource.cs`) first:

1. The store's own answer, by identity (`TryGetBuildPath`), as before.
2. On a miss, the registered `IShippedBuildSource` — the plugin catalog's `RegistryShippedBuildSource`
   reads the configured registries through `PluginBundleClient.FetchShippedBuilds` (same index, same
   OCI-by-digest or HTTP route, same compatibility rule as every adoption — policy
   `platform-backwards-compatibility`, never an exact build identity) and writes NOTHING itself. The
   package is the type path's first segment and must be installed here; one download per package is
   shared by every concurrent asker and dropped once it settles.
3. A shipped build is landed under the record's own `(path, version)` **only when its MVID is the
   record's `LatestAssemblyMvid`** — content addressing then puts the same bytes on the same name the
   record already carries, so the record needs no write and no other pod is disturbed. A different
   build (the record names a compile made elsewhere) is not landed: the bind-time identity check
   would refuse it anyway. 🚨 A record that states NO MVID — a legacy record, or a pinned release,
   which carries only a content path — is not refetched at all: nothing could verify the shipped
   bytes are its build, and the bind-time check accepts a missing MVID, so an unverified landing
   would bind the registry's current build under a pinned version.
   A path is not proof either: the store falls back to the version's newest file when none carries
   the record's MVID, so a found file whose MVID is not the record's is refetched too, and when no
   refetch can supply the recorded bytes the store's own answer is returned to the existing
   stale-build recovery unchanged. Every probe runs through the file-system I/O pool.
4. Anything not landed falls through to the recovery that was there before, unchanged.

The boot sweep lands its whole `BytesMissing` set in one source call and probes again, so those
types read `Baked` and are not compiled (`DynamicTypePreWarmer.RefetchBytesMissing`). Pinned by
`BytesMissingRefetchesTheShippedBuildTest` (two stores standing in for two pods; the negative
control is the same resolve with no source, which still misses).

**Not done here:** refusing a local compile outright on a client instance (#6052 ask 1) is a policy
choice (`Modules:RequirePrebuilt`); this change makes the miss recoverable without one.

### A compile that FAILED is re-driven too — one attempt per set of inputs

`HasUsableBuild` and its framework-stale twin both key on **assembly coordinates**, and a failed
compile writes none: `ApplyCompileFailure` stamps neither `LatestAssembly{Collection,Path}` nor
`CompiledFrameworkVersion`. For a NodeType that never compiled successfully *on this deployment*
those stay null forever, so every automatic path used to skip it — the first-build kickoff needs a
`null` status, the recovery kickoff needs `Compiling`, the framework-stale kickoff needs the
coordinates, the release watcher needs a human, and the park registry's source-change auto-retry is
in-memory (a failure that predates the process is not in it). Only a human pressing **Compile** got
such a node out; a redeploy, a framework bump, a module update and a fix to the failing code reached
none of them ([#1793](https://github.com/Systemorph/MeshWeaver/issues/1793); the fix written for
fifteen types parked on the public instance could not reach the nodes it was written for).

So a failure records the one thing it honestly can: **the inputs the verdict was formed from** —
framework identity, installed-module fingerprint, and the source snapshot the compile consumed —
folded into `NodeTypeDefinition.FailedBuildInputs`. The owner-side re-drive fires exactly when the
LIVE inputs differ from that stamp:

| What moved | Effect |
|---|---|
| A new framework (a redeploy, possibly carrying the fix) | one fresh attempt |
| A module update | one fresh attempt |
| An edited / added / removed source | one fresh attempt |
| Nothing — same framework, modules and sources | **no attempt**: the identical failure would reproduce |
| The stamp is `null` (a failure from before this field, or an `Error` baked into a node file) | one fresh attempt — the migration |
| The source set has not been established yet (`CurrentSourceVersions` unwritten) | **no attempt — it WAITS**: "not known yet" is not "no sources", and a compile driven from a set nobody established forms a verdict from evidence the mesh does not have |

**A type that already HAS a build is covered for its sources too** (#9126). A new definition can
arrive before the shared source it names: the compile fails with `CS0246`, the last good build keeps
serving, and the in-memory park that would retry it is lost with the process. When the source half of
`FailedBuildInputs` differs from the live snapshot, the re-drive takes one attempt. A framework or
module move over a recorded build stays with the framework-stale kickoff, and a stale build passes to
the re-drive only after that kickoff has acted, so two kickoffs never claim one state.

#### A type authored definition-first, sources second (#7226)

A NodeType created before its `Source/*` nodes compiles once, at once: the first-build kickoff
fires on the first activation, the default source queries answer — established, and **empty** —
and a configuration that names a type from those sources (`WithContentType<CoreInfo>()`) settles
at `Error` with `CS0246`, the empty fold (`src=0`) and the MISSING SOURCES lead. That verdict is
correct for the evidence it had, and it is **provisional, not final**. The moment a declared source
lands, TWO independent paths re-drive it, with no Compile button and no recycle:

1. **In the process that parked it** — the sources watcher's parked auto-retry
   (`NodeTypeCompileParkRegistry.ShouldRetryForSourceChange`): the snapshot moved since the park,
   so it un-parks and flips `Pending` with the new snapshot.
2. **In any other process, or after a restart** (the in-memory park is gone) — the failed-verdict
   re-drive above: the type has never built (`LastCompileSucceededAt` unset), so
   `IsUnconvergableSourceFailure` does not hold; the new `CurrentSourceVersions` no longer matches
   `FailedBuildInputs`, and the *added source* row takes one attempt.

A source written while that first compile is still running is caught at the terminal stamp instead
(#4280, `SourcesMovedSince`). So the first compile never has to *wait* for sources that may never
come; it converges reactively when they do. A type that stays red with its sources present is a
declaration defect (wrong query, a missing `shared=@…` entry), not this.

Pinned end to end on the real mesh by `ANodeTypeAuthoredBeforeItsSourcesConvergesTest`
(MeshWeaver.Graph.Test): definition first then source ⇒ `Error` then `Ok`; both written together ⇒
`Ok`; and the control, no source ever written ⇒ `Error` naming the unmatched `Source` query.
Measured by mutation while it was written: the first case still passes with either path disabled
alone, and times out with both disabled, so it is not satisfied by anything else.

### A failure formed on an older platform BUILD

The `fw=` half of that token is the platform **compatibility key** (`c003e001`), which is stable
across every build of one major and epoch. So the "new framework" row above does NOT fire on an
ordinary platform build: an additive change — a new framework type the failing source already uses —
moves nothing in the token. And the token re-drive excludes every type that still holds a last good
build, which the framework-stale kickoff does not reach either while the key is unchanged. Measured
on the control instance: `Hosting/ApprovalInbox` failed on `3.0.0-ci.10300` with `CS0246
ClickProgress` and kept serving its morning build on the replica running the build that ships
`ClickProgress`, until someone pressed Compile.

So a failure ALSO records the platform build it was formed on, `NodeTypeDefinition.FailedPlatformVersion`
(`ApplyCompileFailure`, and a gate refusal formed under the live inputs), and the same owner-side
kickoff has a second trigger, `HasFailureFromOlderPlatform`:

| The standing `Error` was formed on… | Effect on this replica |
|---|---|
| an OLDER build than the one running (or the stamp is `null`) | one fresh attempt; the last good build, if any, keeps serving until it succeeds |
| THIS build | **no attempt** — settled |
| a NEWER build (an older replica during a roll) | **no attempt** — two images never ping-pong a type |
| an unordered build (a local `-ci.0`, an unparseable or unknown version) | **no attempt** |

A process that does not know its own build stamps the unordered marker `(unknown)`, never the previous
failure's build, and an absent stamp is retried only by an ORDERED live build — so neither shortcut
bypasses the ordering. Every writer of a fresh verdict stamps it (`ApplyCompileFailure`, the gate
settle, the contract handler's failure write-back) and every success clears it (`ApplyCompileSuccess`,
`ApplyResolvedSuccess`, prebuilt adoption).

The flip to `Pending` stamps the live build in the same write, a success clears it, and the failure
ledger keys on the build as well as the token — so the bounds below hold for this trigger unchanged.
`FailedPlatformVersion` is operational state exactly like `FailedBuildInputs`.

It is bounded three ways, and the first is the one that does the work:

1. **Structural.** The flip to `Pending` writes the live token **in the same update**, so the trigger
   the re-drive fires on is false the instant it fires. A reconcile that can re-arm its own trigger
   is the 257,000-version write-storm shape; the stamp forecloses it.
2. **Loud.** A process-wide ledger (`NodeTypeCompileParkRegistry.RecordFailureRedrive`) logs an
   **error naming the path** the moment a type is re-driven twice for the *same* inputs — i.e. the
   moment (1) provably did not hold. Non-convergence is never quiet.
3. **Terminal.** Past `MaxAutomaticFailureRedrives` the kickoff gives up for the hub's lifetime and
   says so, naming the type, its error and the remedy. An explicit Compile refunds the budget.

**The boot-time bake obeys the same stamp (MeshWeaver#8529).** The batch bake classifies from the
store, and a `CompilationStatus.Error` type is `PreviouslyBroken` ⇒ needs a bake — so before this rule
every pod re-compiled every standing failure on every boot. Measured on memex-cloud: six broken user
types × ~58 pods in two days of rolls, ~4 minutes and ~2.9 GB of working set per pod, the identical
`CS0246` each time, 328 incident occurrences and rising. `NodeTypeBatchBake.BakeResolved` now asks
`NodeTypeCompilationHelpers.IsStandingFailureCurrent` first: when the failure's `FailedBuildInputs`
equal the live token (framework key, installed modules, the source set THIS pass resolved fresh) and
`FailedPlatformVersion` is not older than the running ordered build, the type is reported
`CompileError` with "not re-attempted" and nothing is compiled or written. A source edit, a module
update or a newer platform build earns exactly one fresh attempt, which re-stamps. Every uncertainty
about the verdict (no stamp, `Unavailable`, a different token) compiles; the one exception is a
running build whose version is unordered (a local `-dev` build), which cannot claim to be newer than
the failing build and so only source and module changes re-attempt there, as on activation.

**What a burst on a build that carries the rule is — and is not.** Measured on memex-cloud after the
roll to the build with the rule (2026-11-27): three bursts of the same six types, each ONE attempt per
type, each on a pod whose *installed module set* differed from the one the standing stamp was formed
under (the first pod of the new build; two KEDA scale-up pods that fetched newer module builds, their
`[ModuleLoad]` mvids differing in 47 of 47 modules). The four pods that shared the first module set
all logged `NOT RE-COMPILED`. So a module-set change IS the by-design second trigger ("a module update
may ship the symbol the source needs"): one attempt per distinct module set, re-stamped by that
attempt. Two consequences are pinned: (1) the failure stamp is the set the compile CONSUMED
(`ApplyCompileFailure(consumedSources:)`), never the record's `CurrentSourceVersions`, which only the
type's own hub watcher refreshes and which can lag a bake-only pod's fresh discovery — a stamp from the
lagging snapshot could never equal the next pod's token; (2) the per-type outcome line of the bake
carries the verdict's SHAPE (`CS0246 x2`), not a third copy of the diagnostics, so one attempt reads as
one attempt (the reporting funnel's record holds the complete text, once).

The re-drive is **owner-driven, never caller-driven**. It fires from the type's OWN hub on facts the
node already holds; no request, and no requester's identity, is an input. The compile runs as System
and its activity row lands in the owning partition attributed to System — exactly as the first-build,
recovery and framework-stale kickoffs have always done — and no user's `RequestedReleaseAt` /
`RequestedReleaseBy` is touched, so nothing is misattributed. An unauthorized caller who merely
activates the hub therefore gains no lever: the trigger is a property of the persisted record, and
the three inputs that can move it (framework identity, installed modules, the type's own source
nodes) are all writable only by principals who already hold that access.

And when the re-drive **declines** — a type settled at `Error`/`Unavailable` whose verdict was formed
under exactly the live inputs — the hub logs one warning per activation naming the type, its error
and why nothing will retry it. That state is correct and bounded, and before that line it was also
completely silent: nothing anywhere named a NodeType that is broken and will not be retried.

> 🚨 `FailedBuildInputs` is **mesh-owned operational state**: exports strip it, imports preserve the
> live node's value, and `ShippedNodeTypeStateTest` bans it from committed node files. An authored
> token that happened to match the importing deployment's live inputs would suppress precisely the
> retry it exists to grant.

> 🚨 **A CREATE is an import too.** The ownership rule (`NodeTypeOperationalContent`) used to run
> only inside the owner's *update* merge, and the installer's bulk path writes to persistence with
> no merge at all — so a type definition created from a file (a package installed into a fresh
> mesh, a first import) landed with the file's embedded verdict as its INITIAL live state. Measured
> 2026-09-06 (#3474): MeshWeaver.Plugins' node files, last written by GitSync before the export
> strip existed, carried `compilationStatus: Ok`, a foreign `compiledFrameworkVersion` and
> `latestAssemblyPath`, and for Store a standing `requestedReleaseForce: true`. Every fresh
> disposable mesh framework-stale-kicked Store's core types into a FORCED live-source compile at
> boot (#2824 honours the flag off the node), the boot sweep then adopted the shipped prebuilt over
> that compile, and every `Edu/Exercise` instance came up bound to a foreign assembly path and never
> answered. Now the two repo→mesh importers strip it where a repo file becomes a node — the
> installer's `AsAuthored` (every package file, both parse sites) and GitSync's `ParseFile`
> (every imported repo file, AND the static-repo snapshot: `ParseSnapshot` builds the nodes an
> `InMemoryStaticRepoSource` serves for the `serveFromPartition` partitions by mapping every
> file through `ParseFile`, so that path is covered only for as long as the two stay joined) — and
> `PackageInstaller.BulkSave` and `PreserveLiveOperational(incoming, live: null)` strip as well:
> with no live node there is nothing to prefer, and the operational members are ABSENT until this
> mesh writes them. 🚨 Deliberately NOT in the owner's generic create handlers: an in-process
> creator (a move, a restore, a test fixture) legitimately carries compile state, and the
> file-backed persistence reads the mesh's OWN nodes back through the same parser registry —
> the rule is about files that come from a repo, so it sits at the two seams where they enter.

### 🚨 A stale-source decline never leaves a DANGLING record

The decline-before-writing branch of `PrebuiltAssemblySeeder` (#2813) leaves "the live build's
coordinates in place" so the build that is serving keeps serving. That reasoning assumed the live
build resolves on the process that declined. On a pod that has **restarted** since that build, the
coordinates name a `local` collection path (`FileSystemAssemblyStore` — the pod's own `/tmp`) in a
pod that no longer exists: no process can load them, and nothing dispatched a compile (the branch's
own comment claimed "the caller compiles" — the sweep reads a decline as compile-instead only for a
bundle declined WHOLE). Measured on the control instance, 2026-09-08: `Crm/Client` pointed at
`Crm_Client/v31756-….dll` in the `local` collection of a replaced pod; both current replicas
degraded every read of its content (`MeshNodeContentDegradedException`) for hours.

The rule now (`PrebuiltAssemblySeeder.AfterStaleDecline`, pure, pinned in
`StaleDeclineNeverDanglesTest`): after a stale-source decline the seeder **probes the store** for the
build the record claims; when it does not resolve on this process, the coordinates are cleared and a
compile of the live source is dispatched **through the one door** (`Pending` with its inputs token) —
once per decline, never per activation (a record already `Pending`/`Compiling` is left to the
compile it carries). On a `Modules:RequirePrebuilt` mesh nothing is cleared and the seeder logs
Critical: nothing that process can do will serve the type. The decline's outcome is reported to the
sweep (`SeedOutcome.DeclinedStaleSources…`), which hands the declined paths to the sync reconciler —
see [Sealed Publication Reads](../SealedPublicationReads) → "The seal triggers the sync".

> 🚨 **The probe is a fact about THIS process, written onto a SHARED record.** Measured 2026-09-08:
> no host overrides the default `IAssemblyStore`, which is rooted per PROCESS
> (`/tmp/MeshWeaver-AssemblyStore-pid<pid>`, `PersistenceExtensions.RegisterDefaultAssemblyStore`),
> so a build compiled on one replica is never loadable by another — the coordinates a compile stamps
> are per-process facts on a node every replica shares (#3395's shape, for NodeType builds). This
> rule therefore fires once per replica per sweep whenever the bundle is declined: each replica
> clears the other's unloadable coordinates and compiles its own — bounded by sweeps (boot, install,
> push), never per activation, and no worse than the activation-time "bytes missing" self-heal that
> already recompiled on first access. It does not make replicas converge; whether they must — and
> in particular option (c) of #3417's open policy, *a replica that is behind declines to write
> NodeType compile records* — is the maintainer's decision. If (c) is chosen, this dispatch is one
> of the writes it must suppress; the seam is `AfterStaleDecline`'s `canCompileLocally` argument.

### 🚨 An ADOPTED build must say whether it was ever checked against the source

Adoption — taking a prebuilt assembly from a bundle instead of compiling — is what makes installs
and restarts cheap. It is also, until #2813, the one path that could make a NodeType assert something
nobody established.

`PrebuiltAssemblySeeder.Seed` writes CROSS-HUB, so it cannot read the owner's live source snapshot
(#1834); it asks instead, via `RequestedSourceStampAt`, and the owner answers by stamping
`CompiledSources = CurrentSourceVersions`. **That stamp is what makes `IsDirty` false**, which is
what `InstallReleaseRequestWatcher`'s "satisfied by the existing current build" branch requires and
what makes an adoption stick.

And it is also how an adopted build lied. The two signals an operator is taught to trust —
`CompilationStatus.Ok` and `CompiledSources == CurrentSourceVersions` — both read clean **whether or
not the bytes have anything to do with the live source**, because the adoption writes the second one
itself. The staleness detector was never broken; it was answering a question the adoption had already
answered for it. On 2026-08-30 a GitSync `update` pulled new source, adopted a prebuilt built from
older source, reported `Succeeded`, and the stale code destroyed four client documents' bodies — one
unrecoverable. Only forcing a compile moved the MVID.

#### The check, and where it can be made

The producer records a **content** fingerprint of the sources the bytes were built from. It has to
be content, not versions: `CurrentSourceVersions` is `{path → LastModified.UtcTicks}`, mesh-LOCAL
modification times the producer cannot know and does not have (the bake writes zeros), so a
fingerprint over ticks would never match and every adoption would be refused.

**What exactly is hashed — `NodeTypeSourceFingerprint` (in `MeshWeaver.Compiler`).** The fingerprint
is taken over the *compile input*: the `NodeCompileShaping.CollectCompileSources` fold — deduplicated
ordinal-ignore-case, executable cells and blank files dropped — reduced to
`(node path, SHA-256 of the code text)`, **plus the `@@`-include closure** as
`(@@{resolved path}, SHA-256 of the code text)`, folded with `PartitionSourceFingerprint`, which
sorts by path so enumeration order cannot reach the result. Both the runtime and the bake call
*that* fold already, so they cannot fork on which files count.

The obvious alternative — hashing the source MeshNodes' serialised content — is unusable across
processes, and each of its three failure modes produces a **false refusal**, which is an outage
strictly worse than the staleness bug:

- **Run bookkeeping churns it.** `CodeConfiguration` carries `LastExecutedAt` / `LastExecutedBy` /
  `LastExecutedCodeHash` / `LastActivityPath`, written when a reader presses **Run** on a code cell.
  The live hash would move with no source change at all, and no producer can know those values.
- **The two sides serialise differently by design.** The consumer has a hub and therefore a
  TypeRegistry (polymorphic `$type` discriminators); the compiler-driven bake deliberately has
  neither — `TreeNodeLoader` materialises exactly the two content types a compile reads and leaves
  everything else null, precisely so a half-populated registry cannot degrade content to
  `JsonElement`. Two honest readers, two different JSON strings.
- **Node metadata is not compile input.** A description, an icon, an order: none of them change a
  byte of the emitted assembly.

It lives in `MeshWeaver.Compiler` because `FrameworkBuildIdentity.FullMvidAssemblies` is that
assembly's transitive closure, and adoption is *already* gated on the framework identity matching —
so a producer and a consumer that can adopt across each other necessarily run the same
implementation of this hash. Anywhere else, two meshes could disagree about the shape while agreeing
about the gate.

The comparison happens on the **owner**, in `ApplyAdoptedSourceStamp` — one pure function shared by
all three writers that can fulfil the request, so turning assert into check fixes all three at once:

| bundle stamp | matches the live one | outcome |
|---|---|---|
| yes | yes | adopt; `BuildProvenance = AdoptedVerified` |
| yes | **no**, and NOT ONE declared source query has matched a node here (#4208) | 🚨 **DEFER** — the record is returned untouched, so the one-shot stamp request is left **standing**; the sources watcher's next publication judges it |
| yes | **no**, same module MAJOR (or versions nobody recorded), **within the stale-adoption bound** | the build keeps serving as `StaleAdopted` (#3583); a mesh that compiles module content also flips `Pending` |
| yes | **no**, same module MAJOR but **more MINOR versions behind than the stale-adoption bound** (Memex#668) | 🚨 **refuse** exactly as a MAJOR bump — `AdoptionRefused`, the notice *"Build too far behind its source …"* names both versions, the distance and the bound |
| yes | **no**, module **MAJOR** bump | 🚨 **refuse** — no stamp, `AdoptionRefused` |
| no (legacy), or the owner's own not published yet | — | adopt, **keep the stamp**; `AdoptedUnverified` |
| no (legacy), bundle module version **older** than the live source's | — | 🚨 proven behind, not unknown: the version rule above applies (`StaleAdopted` within the bound, refused past it or across a MAJOR) |

> 🚨 **A held build is never downgraded** (`PrebuiltAssemblySeeder.HeldBuildOutranks`, asked by
> `StandingBuildKept` before anything is uploaded). Over a build usable on this process the seeder
> refuses, and logs at Information naming both versions: (1) a bundle of a strictly LOWER module
> version than the held build's; (2) a fingerprint-less bundle over a build adopted WITH a
> fingerprint (`AdoptedVerified` or `StaleAdopted`); (3) over a `StaleAdopted` hold, anything but a
> bundle whose fingerprint equals the live one at a known module version not lower than the held
> one. Measured on a client test instance (2026-11-29): an underwriting NodeType held 4.4.0 as
> `StaleAdopted`, and 23 s later a fingerprint-less 4.3.0 bundle replaced it and was stamped
> `AdoptedUnverified`, so the instance served pre-4.4.0 code while the record read 4.4.0. Pinned by
> `AHeldBuildIsNeverDowngradedTest`.
>
> Intended trade-off: once a record holds a fingerprinted build, a producer that ships only
> fingerprint-less (pre-#2813) bundles can no longer replace it. On a `Modules:RequirePrebuilt` mesh
> the held bytes keep serving, and the `StaleAdopted` hold notice names the bundle it awaits. The way
> out is a REBAKE: every current bake stamps the fingerprint, so a bake of the live source at the held
> module version or higher lifts the hold. A framework roll, or bytes missing on the process, also
> lift the protection, because the held build is then no longer usable here (it is no longer `Baked`).
> There is no force-adopt, on purpose. Adopting older or unprovable bytes over a held build is the
> defect this rule closes.

> 🚨 **"The live one establishes nothing" is a THIRD answer, not a flavour of "no"** (#4208).
> `NodeTypeSourceFingerprint` has no null: an EMPTY compile input folds to
> `e3b0c44298fc1c14`, a perfectly ordinary-looking 16-character value, and every
> `is { Length: > 0 }` guard accepts it — including the one this table's last row exists for. So a
> NodeType activated **before** the sources it declares have been imported publishes a live
> fingerprint that disagrees with every producer, and "the source moved past these bytes" gets read
> off a set nobody established.
>
> Measured on MeshWeaver.Reinsurance#204, gate shard 1/1, 2026-09-13. `Reinsurance/AggregateSection`
> declares the three source queries every Reinsurance NodeType declares, and sorts **first** in its
> namespace — ahead of the `Reinsurance/Source/*` nodes the two `shared=@…` entries read:
>
> ```
> 16:16:50.758 bake-seed  Prebuilt assembly ADOPTED … (framework s5c186d0c…, module version 1.0.21)
> 16:16:50.760 CompileWatcher [AdoptedSourceStamp] …: the source moved past the adopted build
>                            (bundle fingerprint 2c12e765f7b3f3e9, live e3b0c44298fc…)
> 16:16:55.310 MeshNodeCompilationService  Failed to compile assembly …
>              MISSING SOURCES: 3 of 3 declared source queries … matched NO nodes on this mesh
>              CS0246 (line 68): 'Premium' could not be found …
> 16:16:55.383 CompileWatcher  NodeType … PARKED after compile failure
> ```
>
> The refusal dispatched a compile, that compile ran against nothing, and Roslyn's completely
> genuine-looking `CS0246`s parked the type — seconds before its 26 sources landed. `AmountType` and
> every later sibling, with the identical queries, adopted green.
>
> **The cure is to DEFER, never to refuse.** `NodeTypeCompilationHelpers.CanJudgeAdoption` is the one
> predicate every writer asks before spending the one-shot request — the adopted fingerprint absent
> (a legacy bundle needs no live counterpart), or the two **equal** (including the honest empty==empty
> of a type that genuinely compiles from no sources), or **a declared source query matched a node**.
> False means the judgement is postponed, not answered: the request stays standing and the sources
> watcher — a live synced query, no timer and no poll — fulfils it in the same write that establishes
> the value. Nothing is stranded meanwhile, because `CompiledSources` and `CurrentSourceVersions` are
> both empty, so `IsDirty` is false and the install's release request is satisfied by the adopted
> build instead of compiling it.
>
> 🚨 **The witness is the SNAPSHOT, not the hash**, and the difference is not cosmetic. The tick
> snapshot counts every MATCHED node; the fingerprint is folded over `CollectCompileSources`, which
> deliberately drops executable cells and blank files. A type whose only matched node is one of those
> has an established source set AND the empty fold — reading the hash as the witness would defer its
> adoption **indefinitely**, trading this park for a permanent hold. "Did any declared query match a
> node?" is the question the incident is actually about.
>
> **Residue, named rather than assumed.** A source set that is empty because it was DELETED is
> indistinguishable from one not yet imported — no witness anybody holds separates them — so its
> stamp request stays standing indefinitely. Bounded and benign: the adopted build keeps serving,
> `IsDirty` is false, nothing recompiles and nothing parks, and the owner logs a Warning naming the
> type on every judgement attempt.
>
> 🚨 The seeder's **pre-write decline** asks the same question, for the same reason: its premise —
> *"sources only ever move the live fingerprint further from a bundle baked earlier"* — does not hold
> for a set nobody established, and a decline there reaches `AfterStaleDecline`, which on a record
> whose build does not resolve here dispatches the very compile this exists to prevent.

> 🚨 **The legacy row keeps the stamp deliberately.** Withholding it makes every legacy-bundle type
> `IsDirty` on arrival, the `!IsDirty` absorb branch stops firing, and every install recompiles
> everything — the 43 activations / 13.5 s of boot the prebuilt lane exists to remove. On a
> `Modules:RequirePrebuilt` mesh a local compile is refused by design, so not stamping would **park
> every legacy-bundle type**: the outage that refusing unproven bundles was rejected to avoid,
> arriving through a different door. A bundle with no fingerprint is of **unknown** provenance, not
> **proven stale**, and those deserve different answers. The requirement is VISIBILITY, not refusal.

`BuildProvenance` is operational (stripped on export, preserved from the live node on import), and a
control plane reads it off the NodeType node through `GetMeshNodeStream(path)`. The compile-state
satellite that used to mirror it is [retired](../CompileStateSatelliteRetired) and no longer updated.

#### The stale-adoption bound (Memex#668)

"Same MAJOR keeps serving" said nothing about **how far** behind. Measured on memex.systemorph.com:
`Hosting/InstanceAction` served an adopted build at module version 1.29.7 over source at 1.56 —
twenty-seven MINOR versions, across a change to how operations are signed — and every dispatch the
old build signed failed verification downstream. `Hosting/Deployment` on the control instance sat
the same way (adopted 1.57.0 over 1.59, a build of a different source set) while its compile failed.
Nothing on the node or on `/health` said how old the serving build was.

The rule (`StaleAdoptionBound`, policy `stale-adoption-bound` in
[Policy Not Prose](../PolicyNotProse)):

- **Past the bound the build is refused**, in all three places a stale build can be kept serving:
  the owner's judgement (`ApplyAdoptedSourceStamp`), the compile watcher's delivery gates
  (`BuildDeliveryHold.Settle`) and the bundle seeder's stale-decline adoption
  (`PrebuiltAssemblySeeder`). On a mesh that compiles, the coordinates are cleared and the live
  source is compiled — **if that compile fails the type has no build, by design**: an arbitrarily
  old program must not keep running behind a red compile. On a mesh that cannot compile the
  coordinates are kept, the execute-time gate refuses them, and the type reads `Unavailable`
  with the notice. Each refusal of a SERVING build logs at **Error** with both versions, the
  distance and the bound — **once per hold**: when the compile watcher re-checks a record that
  already carries the same refusal (same hold kind, same adopted and current module versions,
  `BuildDeliveryHold.IsUnchangedHold`), the line is said at Information. Measured on the public
  instance, 2026-12-01 → 12-07: NodeTypes of a partition that tracks no source on that mesh re-said
  the same refusal at Error on every re-check (398 Error lines of that logger in seven days), and
  instance telemetry re-reported the same fingerprint each time. A move on either side is a new
  fact and is an Error again.
  The owner's judgement (`ADOPTION REFUSED … (Memex#668)`) follows the same rule. The execute-time
  gate says a refused type once per type and refusal: at **Warning** where the mesh compiles module
  content, because the refusal already asked for the compile that ends it (MeshWeaver#10182), and at
  **Critical** where only a new bundle can. The following instances of that type are said at
  Information, each still named (MeshWeaver#10097).
- **A refused adoption does not cover the type.** The compile watcher skips a compile when this
  process's own adoption already is the build (`NodeTypeAdoptionRegistry.StampNaming`). A record
  whose owner refused that adoption, or found it stale, is not covered, so the compile the refusal
  asks for runs. Until 2026-12-24 a refused bundle that carried no source fingerprint still read as
  covered, and the type stood at `Pending` with no build until a forced release, a build of the
  current source or a restart.
- **A bundle without a fingerprint that the owner already refused is not written again** while
  neither module version nor the bound has moved (`PrebuiltAssemblySeeder.OwnerAlreadyRefused`).
- **A bundle the seeder declines is not a refusal of a serving build**, so it is said at the level
  its consequence earns (`PrebuiltAssemblySeeder.StaleBoundLogLevel`, MeshWeaver#8744/#8745). The
  decline warning always prints the distance and the bound. The bound refuses only one thing there
  — adopting the bytes as the last build — so it adds a line only where that adoption would
  otherwise have happened: **Warning** when a compile of the current source follows, **Critical**
  when nothing can serve the type. Where the live build serves here or a compile is already in
  flight, the bound changed nothing and adds nothing. Until 2026-12-02 the seeder said it at Error
  before any of that was known — 741 Errors in five hours on one instance, every one followed by a
  compile, none unservable.
- **Within the bound it keeps serving, loudly**: the judgement's warning carries the distance and
  the bound, and `bake-report`'s live record census prints `STALE-BUT-SERVING: …` on every reading
  (per partition, the furthest distance, how many are past the bound) — `none` is printed as such.
  A stale record past the bound **degrades** `bake-report`: the judgement refuses those, so one on
  the record has not been re-judged since (a release request re-runs it).
- **Configured, never hard-coded**: `Modules:StaleAdoptionMaxMinorVersionsBehind` (default 5, the
  value policy `stale-adoption-bound` sets). A negative value disables the bound — and every judgement prints that
  it is disabled. When either version cannot be read nothing is measured and nothing is refused on
  this rule (the INCONCLUSIVE rule the MAJOR check follows).

What it does **not** cover: the bound is a version distance, not a wall-clock age (neither side
records when its build was made); and a type that **compiled** here (`Compiled`, not adopted) whose
next compile fails keeps its last compiled build as before.

#### "The write did not converge" means a CONFIRMED stamp is still standing, and nothing less

`InstallAdoptedSourceStampWatcher` logs one line at Error: *"the adopted build's source stamp was
committed for request {RequestedAt} and the request is still standing with IsDirty=true — the write
did not converge"*. The watcher is not retried, because a reconcile that cannot converge must name
itself once, not spin (#223). The line only means that if **committed** means that a write
**landed and consumed** the request.

The watcher used to advance its commit mark inside the write's lambda, before the stamp was applied,
which made "committed" mean only that a pass had run. Two ordinary outcomes then produced the Error
with nothing wrong (#1105):

- **The write faulted after its lambda ran.** The failure was already reported at Warning, and the
  request stayed open.
- **The stamp deferred its own judgement.** `ApplyAdoptedSourceStamp` returns the definition
  untouched, with the request standing, while the adoption cannot be judged because the live set is
  still short of the paths the bundle was built from (#4280). The watcher's `Where` asked the same
  question on the emission, but the lambda runs on the owner's *current* node, which can be earlier
  in an install than the emission was.

**Across a version move, an absent bundle path is a deletion, not an arrival.** The #4280 path
witness waits for every path the bundle names. That is right while the bundle and the live source
are the same release, and wrong once the live source is a strictly newer module release
(`CanJudgeAdoption` with `adoptedModuleVersion`/`currentModuleVersion`, `BundleIsAnOlderRelease`):
a path the newer release deleted or renamed never lands, so the judgement deferred for as long as
the old bundle stood. Measured on the company instance, 2026-11-28: `Crm/Counterparty` on 4.2
source kept serving the 4.0.10 bundle as `AdoptedVerified` through two governed provisions. 4.2 had
renamed two shared sources that the 4.0.10 bundle names, so the seeder's pre-write decline deferred,
each release's non-forced compile re-adopted 4.0.10, and the owner's stamp deferred too. Now, when
the live source is the newer release, the path witness and the include-presence witness are
skipped and the fingerprints are judged (an include closure not computed yet still defers):
the seeder declines the stale bundle, and the owner records `StaleAdopted` or `AdoptionRefused` and
compiles the live source. Within one release, and whenever either version is unknown, the deferral
stands unchanged. Pinned by `AdoptionIsJudgedPastPathsANewerReleaseDeletedTest`.

In both cases the next emission is the one that should fulfil the request. The mark reported it as a
failure instead. Measured on the public instance: `Store/Order` logged the Error at 2026-09-22
22:54:24Z. A read 74 s later showed `requestedSourceStampAt` absent,
`currentSourceFingerprint == adoptedSourceFingerprint` and `buildProvenance: AdoptedVerified`. The
request had converged; only the log said it had not.

The mark now lives in `AdoptedSourceStampLedger` and moves only in the write's `onNext`, and only
when the **committed** definition no longer carries the request. The write itself is the pure
`StampOnce`, which touches no mark. A pass that leaves the request standing is logged at Debug, and
a faulted write says the request stays open. So the Error now means one thing: a write was confirmed
to consume the request, and a later emission of that same request is still dirty. That is real
non-convergence, and it stays loud. Pinned by `AdoptedSourceStampCommitIsConfirmedTest`
(`MeshWeaver.Compiler.Pipeline.Test`).

#### Whether the refused bytes keep serving is CONDITIONAL

`Seed` has already stamped the adopted build's assembly coordinates by the time the owner judges it,
so a refusal that changes nothing else leaves proven-stale code executing. Both answers are wrong in
one direction, and the fork is decided at the point of refusal rather than by assuming how a flag is
set on a mesh nobody can see:

- **this mesh can compile** → **clear** the coordinates. The `Pending` flip has already dispatched a
  fresh compile, so the type is unserviceable for seconds — and "marked and still serving" is exactly
  the state that lets an armed control-plane node fire pre-fix code unattended.
- **`Modules:RequirePrebuilt`** → **keep** them, and log `Critical` naming the type. The local compile
  that would replace the bytes is refused by design, so clearing leaves the type with no assembly at
  all, indefinitely — an outage with no recovery path, self-inflicted by a guard. Only a rebake fixes
  it, and the log says so.

> 🚨 Do not collapse this to "`RequirePrebuilt` is unset everywhere". It is measured absent on
> **the control instance** and **the public instance** (#2194 item 3 records the same) — two instances, saying nothing about
> client instances, local installs, or any external instance the registry serves.

#### 🚨 A module's content this mesh does not TRACK never compiles here — it errors, named

Every route above ends in the same fallback: when the bundle is refused, or no bundle for this
framework identity has landed, **compile the live source instead**. That fallback is honest on
exactly one kind of partition — one whose files TRACK the module's repository (a configured
`_GitSync`), because there "the live source" is the repository at some commit and a local build of
it is the same code the bake would have produced. On a partition nothing syncs, "the live source" is
whatever an install left behind. Measured on **the control instance**, 2026-09-07 (#3583): the `Feedback` partition
held four of the bundle's five files and no `_GitSync`; every `Feedback` bundle was refused on
fingerprint (the bundle knew about the fifth file); and on every roll the portal compiled the
leftover copy — old code, reading as current, with no line anywhere saying so. The maintainer's rule
is the one this section implements: **a module whose sources this mesh does not sync is never
self-baked here — it errors, and the error names the fix.**

The decision is taken in the ONE place every compile passes through, the compile watcher's
`DispatchOrPark` (the same gate that parks a `Modules:RequirePrebuilt` mesh), from two facts that are
already in hand there:

1. **Is this a MODULE's content?** Either a bundle entry on this identity NAMED the type in the
   adoption pass that just ran — adopted, already current, or *declined* — or the record carries
   adoption provenance from an earlier identity (`AdoptedSourceFingerprint` survives a local
   compile; `BuildProvenance` is reset by one, so it only ever adds). The pass reports the first
   through a witness the consumer exposes (`IPrebuiltAssemblyConsumer.SeedForTypes(paths, onOffered)`,
   defaulted so an older consumer reads as "nothing offered"). Authored content — never offered,
   never adopted — is not a module's and compiles exactly as before.
2. **Does the partition TRACK a source?** `IPartitionSourceTracking` (MeshWeaver.Graph.Contract),
   the one-bit seam the sync layer implements — the GitHub provider answers *true* when at least one
   `_GitSync` of the partition names a repository (a config node with an empty repository is the
   settings tab's "not configured" state, not tracking). It is the SAME object that feeds the
   Partition Sync administration page, so the page and the gate cannot disagree. A mesh with no
   implementation registered — a local mesh, CI's disposable meshes, the bake host — has no notion of
   tracking and compiles as before.
   **A partition the running image materializes is tracked too** (#6930, 2026-11-20): when a
   registered `IStaticRepoSource` with `SyncMode` `FullReplace` names the partition (`Doc` on every
   portal), the static-repo import rewrites it from the image on every boot and prunes what the image
   does not ship (an `Additive` source keeps foreign nodes, so its partition stays gated), so its live source is exactly what the image ships —
   never an install's leftover copy. Measured on the company instance right after its roll to
   platform 4: the shelf held the documentation's bundles only from a NEWER platform build
   (4.0.13721 over the running 4.0.13719, declined on their platform range), four `Doc` example
   types held only a platform-3 build that does not load on platform 4, and the gate parked each at
   Error with "partition 'Doc' tracks no source". The answer comes from
   `NodeTypeCompilationHelpers.IsMaterializedFromTheImage`. Pinned by
   `AnImageShippedPartitionIsTrackedTest`.

Module content **and** an untracked partition → the type PARKS with
`PrebuiltAssemblySeeder.UntrackedPartitionParkReason`: deterministic, the attempt counter at zero,
the reason naming the partition, whether a bundle was declined or simply absent (a decline names no
cause in the reason — the seeder's own `Prebuilt assembly … DECLINED` line does: a source
fingerprint, a platform range, a dependency; #6930 measured a platform-range decline reported as a
fingerprint one), and the two fixes —
add a sync source for the partition and sync it, or publish/rebake the package for this identity —
"then request a release to retry". It lifts through the same doors as every other park: a source
change (the sync that was missing) re-drives it, and a release request after the rebake re-runs the
adoption pass, which now adopts. On a registry-fed mesh it also lifts by itself once the bundle is published
(#10356): the park writes `DeliveryHoldReason`, so the reconcile asks for the bundle as it does for a held type
([Bundle Delivery Stages](/Doc/Architecture/BundleDeliveryStages)). `RequestedReleaseForce` does NOT bypass it: a force means "build
the live source", and on such a partition the live source is the problem.

**"Tracks no source" is the normal state of a registry-installed package, and the reason says so**
(Systemorph/Memex#1317, 2026-12-10). A package that reaches an instance through the registry
(install-defaults, auto-update) has no `_GitSync` by design, and its newer source routinely lands a
few minutes before the bake for this identity — so the bundle on hand is declined on fingerprint and
the type is HELD (it keeps serving its last build within the stale-adoption bound), until
`HeldNodeTypeBundleRetry` adopts the next bundle with nobody acting. Measured on the public
instance 2026-12-09: source 4.92 landed, the 4.91.0 bundle was declined at 23:01Z, the 4.92.0
bundle was adopted at 23:05Z. The reason used to call this "an install's leftover copy" and lead
with "add a sync source", and triage turned a hold that was simply mid-update into a request for an
owner to provision or uninstall the partition. It now says what is true — held until the bundle
built from the current source is published, then adopted with no action — and names a person's
fixes (rebake and publish; a sync source only if this mesh should track that source itself) for the
case where that bundle never arrives. The log LEVEL is unchanged. Pinned by
`UntrackedModuleContentNeverCompilesHereTest.TheReason_SaysHeldUntilTheBundleArrives_NotALeftover`.

**The gate judges after the boot bundle seeding, never during it** (#8440). On the build instance's
platform-4 roll pod (2026-11-20 14:06:44.508) the watcher parked `Essentials/ActionLink` — "no prebuilt
build for it landed" — and 78 ms later the registry pass logged `Prebuilt assembly ADOPTED` for it. The
park wrote Error; the adoption's stamp was held until readiness (#5544); readiness waited on the bake;
the bake read the park; `Essentials/ActionLinkDefinition` went UpstreamFailed and counted as a
regression; every new pod replayed it and the roll stayed on the old image. A per-type reservation
(`NodeTypeAdoptionRegistry.Reserve`) covers a type only from the moment ITS seed starts, and a pass
reaches its types one after the other. So the warm-up now HOLDS the whole seeding
(`NodeTypeAdoptionRegistry.HoldBootSeeding`, taken when the warm-up service is CONSTRUCTED — the host
resolves every hosted service before it starts any, so before the silo or the HTTP server admit an
activation — until the image shelf, the published root and every `IBootBundleSource` have been offered,
or the host stops), and the gate waits on that hold, then on the type's
own reservation, then re-reads the record (`NodeTypeCompilationHelpers.AfterInFlightAdoptions`): a type
this process's ledger covers, or whose record is `Ok` with a usable build, is not judged at all. The
ledger goes on covering a type whose sources have not landed yet: the fold of an empty source set is no
evidence that the source moved (#10347). The waits
are bounded (`BootSeedingWaitBudget`, 10 min; the reservation budget) and a timeout judges as before,
named. A type nothing adopted still parks once the pass is done. Pinned by
`TheGateDoesNotParkAheadOfAnInFlightAdoptionTest` and `TheWarmUpHoldsTheBootSeedingFromConstructionTest`.

**The hold says why, on the record** (#6832). A type that still holds a build is not parked but
HELD — `Ok`, `BuildProvenance: StaleAdopted` (or `Unavailable` + `AdoptionRefused` past the
stale-adoption bound or across a MAJOR) — and an `Ok` record carries no `compilationError`. The gate's
reason used to go only there, so a release request answered by a hold read as handled
(`lastReleaseRequestHandledAt == requestedReleaseAt`) with no new build and nothing saying why; two
recycles in a row looked exactly like a broken recycle. Every hold now writes
`NodeTypeDefinition.DeliveryHoldReason`: the gate that refused (this one, or `Modules:RequirePrebuilt`),
both module versions and fingerprints, and the fix. A build of the live source or a fresh adoption
clears it. Read it first when a type serves an old build after a release request or a recycle: if it
names this gate, recycling again changes nothing — publish a bundle of the current source for this
framework identity, or add a sync source for the partition. Pinned by `AHeldReleaseRequestSaysWhyTest`.

**The NodeType page shows it** (#7356). The Overview and the Configuration pane render a
delivery-hold block for ANY record that carries `DeliveryHoldReason`: a localized headline
("Serving the last build — delivery hold" for an `Ok` record, "Delivery hold: the last release
produced no new build" otherwise) and the recorded reason verbatim. The reason is mesh-written
operator data, so it is not translated. On an `Ok` record the Overview's compile chip reads the
held state instead of "Up to date" or "Source changed". The page keys on the reason, not on
`BuildDeliveryHold.IsHeld`. That predicate reads the provenance, and the unknown-membership hold
keeps `Compiled`, so before this change a release that hold answered looked successful on the page.
`IsHeld` itself was left as it is: its only caller is the notifier's transition test, and widening
it would make that hold send notifications. Whether it should is an open owner decision. The
decision lives in `NodeTypeStatusView.From`, and the block is the `BuildDeliveryHoldTemplate`
bound to it. The compile-progress overlay redirects as soon as a record is `Ok`, so it never shows
a serving hold. Pinned by `ADeliveryHoldIsShownOnTheNodeTypePageTest`.

**The boot sweep's batch compile asks the same question first** (#6930). The batch drives Roslyn
directly — no activation, no compile watcher — so for a long time it never reached `DispatchOrPark`
at all. Measured on memex.systemorph.com between 2026-10-17 18:55Z and 2026-10-18 07:56Z, the
leftover `SocialMedia/SocialTests` (a module's content, in a partition with no sync source) logged
`BatchBake: … → CompileError` on 51 pod boots and `Compile watcher: … PARKING … (offered by a
bundle: True)` exactly twice — and both parks came on pods whose own boot had batch-compiled it
minutes earlier, with the same bundle in place. The verdict depended on which route reached the
type first; the bundle offer never flapped. The batch now asks
`NodeTypeCompilationHelpers.RefusedByUntrackedModuleGate` before it compiles. That check uses the
watcher's own witnesses: one tracking vote per partition, the record's adoption provenance, and the
offer from the same `SeedForTypes(paths, onOffered)` pass, asked only for types in untracked
partitions. Every type it names leaves the batch: the sweep flips it `Pending` and waits for the
watcher, whose gate holds or parks it as on any other trigger. A host with no tracking seam names
nothing, and its batch is unchanged. These properties keep the verdict intact across that hand-off:
- **A type the gate's own offer pass ADOPTED on this process is reported baked, not handed off.**
  It is classified from this process's adoption ledger and re-probed against this replica's store.
  On a readiness-gated replica the shared stamp is held, so the watcher would otherwise park a
  type this process can serve.
- **A forced flip on an untracked partition still runs the watcher's adoption pass.** A force
  skips adoption only where a live-source build is legal, that is, on a tracked partition. The
  adoption pass is the watcher's only source of the offer witness, so skipping it would let an
  offered-only type read as authored content and be compiled. This covers a record the hand-off
  flips and one a previous process left persisted at `Pending`.
- **An incomplete offer pass fails closed.** The pass is incomplete when its budget runs out, or
  when it returns normally without having read every bundle. That covers a bundle it could not
  read, a manifest it could not read, and a published source it skipped. The consumer reports this
  through `IPrebuiltAssemblyConsumer.SeedForTypes(paths, onOffered, onIncomplete)`. A consumer
  written before this overload reports nothing, as it did before. A bundle without a manifest, or
  with a manifest that states no framework identity, counts as unreadable (hollow), not as a
  framework decline. A bundle that names a different framework identity is still declined. A
  bundle that lists no NodeType assemblies but declares a module or content, and records no
  producer misses, is a complete delivery (`BundleReader.DeclaresNothingToAdopt`, the one rule the
  registry lane's `BundleOffering.ClassifyEmpty` also reads): it names no NodeType, so it leaves
  the pass complete. A producer miss (`"<node path>: <reason>"`) names the type the bundle is
  short of, whatever else the bundle carries: that type is witnessed as offered, exactly like a
  present entry, so only it is held or parked, and the bundle's other entries still adopt. The
  plugin-bundle endpoint writes that format, and also reports a module-file divergence as
  `"module '<name>': …"`, which names no NodeType and is ignored here. A bundle with no assemblies
  whose every miss is attributed in this way still counts as hollow for the delivery report, but
  its membership is known, so it does not make the pass incomplete. A miss that names no node path
  does. A
  publication pointer the walk will not follow (it names a generation that is not on disk, or it is
  empty, unreadable or escaping) also makes the pass incomplete, even when the sealed flat
  publication behind it is read: the publication the pointer names was never asked about. A type the pass did not ask about has
  unknown membership, so every candidate in an untracked partition goes through the watcher.
- **The watcher parks only a type of unknown membership with nothing else to go on** (owner
  decision on #7015). When its own offer discovery is incomplete, it parks a type only if the type
  has no adoption history and its partition has no sync source. The park reason is
  `PrebuiltAssemblySeeder.UnknownModuleMembershipParkReason`, which names why discovery was
  incomplete. Every other type keeps its verdict: a type in a partition with a sync source
  compiles, and a type with adoption history goes to the untracked-module gate as before. The park
  lifts like any other: repair the bundle or add a sync source, then request a release. If such a
  type still names a usable build, that build keeps serving (`Ok`, with the reason in
  `DeliveryHoldReason`). Its provenance stays `Compiled` (`BuildDeliveryHold.SettleUnknownMembership`).
  A delivery provenance such as `StaleAdopted` would itself count as module-content evidence and
  outlive the incomplete pass. The authored source would then never compile again, even after a
  complete pass that found no bundle naming the type.
- **Verifying this process's own adoptions is bounded.** An adoption that cannot be verified in
  time is reported as not evaluated. It is still refused a compile, and it is not handed to the
  watcher. The same applies when the store lookup itself faults. The bake probe folds that fault
  into a `BytesMissing` entry flagged `ProbeFailed`, and the verification reads the flag, so the
  adoption counts as not evaluated rather than as a confirmed miss.
- **An adoption the WATCHER makes counts for this replica too.** The preflight pass can stop short
  of a type's bundle, so the type is handed to the watcher with no local adoption, and the
  watcher's own per-type pass then adopts it. On a readiness-gated replica the shared stamp is
  held, so the watcher reads no usable build. When the hand-off does not end in a usable build,
  the sweep re-reads this process's adoption ledger
  (`DynamicTypePreWarmer.ReclassifyIfAdoptedHere`). A type adopted here, and re-probed baked, is
  reported baked; one whose adoption cannot be verified in time is reported not evaluated.
- **The watcher's answer is the first terminal record whose version is above the hand-off write.**
  It never depends on seeing a `Pending` frame, and a stale terminal replay is never taken for the
  answer. A hand-off write that fails is reported as a fault at once.
- **An `Ok` answer is re-probed on this replica before it counts as baked.** The hold judges the
  record, not the store, so a held build whose bytes are gone is reported as a fault. One
  per-type budget covers both the hand-off and this re-probe. Pinned by `TheBootBakeAsksTheUntrackedModuleGateTest`: two
identical records, one reached by the watcher and one by the batch, must end word for word the
same, with no Roslyn pass on either.

**A declared module version parks only where no install record exists** (#7336, owner decision:
"park only if there is no install record"). The classifier above reads what a BUNDLE said (an offer
in this pass, or adoption history), so a module's leftover copy that never adopted a bundle and is
offered none read as authored and compiled — and failed — on every pod boot (`SocialMedia/SocialTests`
on the control instance: a removal failed on its last step, the partition root still declared module
version `1.1`, no `_GitSync`, no install record). The record carries a DECLARED signal too:
`NodeTypeDefinition.CurrentModuleVersion`, the partition root's `content.version`, which the sources
watcher publishes. In an untracked partition a type with that signal and no bundle offered is parked
with `PrebuiltAssemblySeeder.DeclaredModuleWithoutInstallRecordParkReason` (keyed text
`compile.refusal.declaredModuleNoInstallRecord`) unless an install record names its partition — a
`Package` node at `Plugins/{id}` whose `targetPartition` (or, by default, its id) is the partition.
Registry-installed packages have that record and keep compiling locally. The record read follows the
CQRS split: a fresh `path:Plugins scope:children nodeType:Package` listing for which records exist,
then each record's own node for its target (`NodeTypeCompilationHelpers.InstalledPartitions`). A type
that still holds a build is HELD instead, with the reason in `DeliveryHoldReason` and its provenance
KEPT (as the unknown-membership hold does), so an install record that lands later lifts it on the next
release. Unreadable records are not a verdict: the type compiles. The boot sweep's batch asks the same
question (`RefusedByUntrackedModuleGate`). Pinned by `ADeclaredModuleParksOnlyWithoutAnInstallRecordTest`.

Whether the answer could be read is never a verdict: a fault or a timeout while asking the tracking
seam compiles, as the mesh did before the gate existed — a stranded type is worse than a redundant
compile, and the refusal is only ever formed from a positive *false*.

| partition tracks a source | module content (offered / adopted before) | outcome |
|---|---|---|
| yes | yes | compile the live source (today's behaviour — Crm and Edu on the production portals) |
| no | **yes** | **PARK, named** (#3583 — Feedback on the control instance) |
| no | no, but the partition root **declares a module version** and **no install record** names the partition | **PARK, named** (#7336) |
| no | no, the root declares a module version, and an install record names the partition | compile (a registry install with no bundle offered, dev builds included) |
| no | no | compile (authored content in a user's own space) |
| unknown (no seam registered) | any | compile (local / CI / bake host) |

#### 🚨 The path the fingerprint actually travels — and why it was INERT for months

The comparison above shipped complete, and for months it could not fire. Nothing was broken in it;
the value it compares simply never arrived, and every part of the system reported success:

1. `PrebuiltAssemblySeeder.Seed` had a **seven-parameter convenience overload** that hard-coded
   `sourceFingerprint: null`. Both production callers — `PluginBundleClient` and
   `ShippedPrebuiltBundles` — bound to it, so `AdoptedSourceFingerprint` was never written, the
   first guard in `ApplyAdoptedSourceStamp` short-circuited, and **every adoption on every mesh
   returned `AdoptedUnverified`**. That overload is now `[Obsolete(error: true)]`: passing null is
   still allowed (a legacy bundle genuinely records none) but must be *written at the call site*,
   where a reviewer sees the claim being waived. It is obsoleted rather than **deleted** because
   deleting public framework surface is a breaking change to in-mesh code no compiler can see, and
   the live-mesh sweep AGENTS.md requires could not be completed — `search_chunks` answers
   `"searched": false` on both reachable deployments, which is a FAILED sweep, not a clean one. Both
   repos' node trees were swept by hand and hold no caller, so the symbol stays (nothing already
   compiled breaks) while every source call site now fails loudly, at the call, with the reason.
2. **No producer wrote one.** `BundleWriter.AssemblyEntry.SourceFingerprint` /
   `BundleReader.AssemblyRef` / `BundleReader.Payload` now carry it end to end, and all three bake
   producers record it — the compiler-driven `TreeBake` and `CascadeBuild` from the tree, the
   mesh-driven `BakeOutput` through the same `NodeSources.GetSources` query the owning hub reads.
3. **The live half was computed only when it was already too late to matter.** The owner computed
   `CurrentSourceFingerprint` only "when there is something to compare it against" — a condition
   unsatisfiable in the ordering the incident took. The owner publishes its snapshot first; the
   adoption's patch then lands carrying both the adopted fingerprint and the stamp request, and the
   sources watcher does **not** re-run, because its `DistinctUntilChanged` keys on the source
   *queries*, which did not change. The judgement then read an absent live value and took the
   "inconclusive" branch. It is now computed on **every** publication (a SHA over text already in
   hand, on a path where a Roslyn compile is about to cost four orders of magnitude more), the
   idempotency check includes it so a node persisted before the field existed self-heals on its next
   activation, and the two writers that cannot compute it — the standalone stamp watcher and the
   release-request watcher — now **wait** rather than consume the one-shot request on an absence.

> 🚨 **The lesson is the general one:** *"the fix merged" is not "the fix runs."* A guard whose
> input is never supplied is indistinguishable from a guard that passes. The regression that pins
> this one is `AdoptedBuildSourceStampTest`, which drives a real bundle through
> `BundleWriter → BundleReader → ShippedPrebuiltBundles → Seed → the owner's stamp` on a real mesh and
> asserts all three rows of the table; a unit test over the pure function cannot see any of the four
> links above.

**Producer and consumer must hash identically, or every good bundle is refused.** That equality is
pinned twice. `BakeEquivalenceTest` bakes one content set both ways — through a real mesh (whose
value *is* the consumer-side value) and through the mesh-free tree bake — and asserts the
fingerprints are equal, non-empty, and different for different types. And the PR lane asserts it on
the REAL trees: `bake-then-gate.sh` stages the bake and the gate from the same tree, so an
`ADOPTION REFUSED` line in that run can only mean the two producers hash the same content
differently, and `assert-bake-consumption.sh` fails on it by name.

> 🚨 That second check exists because a false refusal is otherwise INVISIBLE in CI, in the same way
> the original defect was. `Seed` returns `true`, the adopted/declared counts balance (the owner
> refuses *afterwards*, when it stamps), the type flips to `Pending`, recompiles locally, and every
> per-type verdict is green. Only the log says anything — and only because the refusal logs at
> `Error`, above the gate's default level.

#### An `@@` is a directive only in CODE

`NodeCompileShaping.FindCodeIncludes` is the one scan the resolver and the fingerprint share: an `@@path`
inside a `//` or `///` comment, a `/* */` comment or a string/character literal (regular, verbatim,
interpolated, raw) is prose, is never read from the mesh, and is left as authored. Substitution is
positional, so the same text in a comment next to a real directive is not rewritten. Pinned by
`IncludesInCommentsTest`.

#### 🚨 The fingerprint covers the `@@`-include closure — both sides resolve before hashing

An `@@` include pulls a Code node that **no source query matches**. It reaches the emitted assembly
(`NodeSetCompiler.ResolveInputs` substitutes it after the fold) and it used to be absent from the
hash — so editing an included-only snippet moved neither `AdoptedSourceFingerprint` nor
`CurrentSourceFingerprint`, and a prebuilt assembly baked *before* that edit still adopted as
`AdoptedVerified`.

That is the worst of the three rows to be wrong on. `AdoptedUnverified` says "nobody established
where these bytes came from", and an operator reads it as the warning it is. `AdoptedVerified` is an
**assertion** that the shipped bytes match the source this mesh holds — standing over source that
was never hashed, it is a *false verification*, which is the #2813 incident one layer in. So both
halves now resolve includes first (#2948):

- **The producer** already substituted them, so it simply keeps what it pulled in.
  `NodeCompileShaping.ResolveCodeIncludes` takes an optional collector and records
  `resolved path → code text` at the point it consumes each include; `ResolveInputs` hands that back
  on `CompileInputs.ResolvedIncludes`, and `TreeBake` / `CascadeBuild` fold it straight into the
  fingerprint. **No second walk, no second read, and no blocking bridge** at a synchronous build
  step: the tree bake calls the walk through `NodeCompileShaping.ResolveCodeIncludesInMemory`, whose
  reader is typed as a plain synchronous function over the in-memory `NodeSet`. Each hit is lifted
  with `Observable.Return`, so the one reactive walk completes inside `Subscribe` and the value is
  taken from the subscription. It used to be collected with Rx's blocking `.Wait()`, which was correct
  only while the reader happened to be synchronous, and would have parked the build thread as soon as
  anyone changed that. The reader's type now rules an asynchronous reader out, and a chain that ever
  stops completing inside `Subscribe` throws instead of waiting.
- **The consumer** resolves it through the mesh, in the one place that already holds the live source
  nodes: the sources watcher (`NodeTypeCompilationHelpers.InstallSourcesWatcher`). Resolving a closure
  means mesh READS, which a pure `Update` lambda cannot make — so the fingerprint moved *out* of that
  lambda into an observable step ahead of it — composed with `Switch()`, so a newer source set supersedes an in-flight
  resolution rather than racing it.

The cost is bounded by the shape of the walk, not by the size of the mesh:
`CollectIncludeClosure` scans each source's text for `@@` and **issues no read at all** when there
is none, which is almost every type. Only a type that actually has includes pays, and it pays the
same reads its own compile would.

**Why the walk is order-stable and cycle-safe.** A fingerprint that moves when nothing changed is
*phantom staleness* — endless recompiles, or a false refusal — so three properties are load-bearing:

1. **Order cannot reach the result.** The closure is keyed by *resolved path* and returned sorted
   (ordinal); `PartitionSourceFingerprint` then sorts again. The roots are walked in
   `CollectCompileSources` order — itself ordinal by node path — and **serially**, one `SelectMany`
   chain and never a `Merge`, so there is no read interleaving to observe either.
2. **Suppression is result-preserving.** The per-root visited set skips a path that root already
   walked. Skipping a re-read of the *same* anchored path can only re-derive an entry that is
   already present, so which parent reached a shared snippet first cannot change the closure.
3. **A cycle terminates.** `A → B → A` adds each path to the visited set once; the second visit
   takes the already-added branch, reads nothing and recurses no further. A self-include is the same
   case with one hop.

**And an unreadable include is INCONCLUSIVE, never absent.** This is the direction that would hurt.
The producer's lookup is in-memory and never stalls; a consumer that quietly treated a stalled read
as "the include is gone" would hash a *shorter* closure, which is indistinguishable from a stale
bundle — so a perfectly good adoption is **refused**, and on a `Modules:RequirePrebuilt` mesh that
is terminal and needs a human to rebake. `SourceFingerprintIncludeReader` therefore uses
`GetMeshNodeOutcome` and keeps the three states apart: `Present` contributes, `Absent` contributes
nothing (it contributes nothing to the bytes either — the directive stays verbatim, so both sides
agree), and `Unavailable` / `DeleteInProgress` / a timeout raise
`SourceIncludeUnavailableException`. The watcher catches exactly that, logs it, and **leaves the
previously published `CurrentSourceFingerprint` standing** — the judgement then takes the "nothing
has been compared" branch (`AdoptedUnverified`). Same rule as the emit canary (#890): a probe must
not answer its scariest branch on its own inability to run.

#### Two things this deliberately does NOT do

- **The include closure is NOT added to `CompiledSources` / `CurrentSourceVersions`.** So
  `IsDirty` still does not notice an included-only edit, and the sources watcher — which re-runs on
  its source *query* — does not re-publish until the type's own source set moves or its hub
  reactivates. That is the recompile-*trigger* half, and it is a different mechanism: a change feed,
  not a hash. It is also a producer/consumer contract — the bundle manifest's `sourceVersions`
  mirrors the RAW query match on both bakes, which `BakeEquivalenceTest` pins deliberately (an
  include target is asserted *absent* from `sourceVersions` and *present* in the emitted surface and
  in the fingerprint's input). What #2948 closes is the **verified claim**, which is decided by the
  two fingerprints and nothing else.
- **Refusing to LOAD is the second line of defence.** The damage needs two ingredients — stale bytes
  *and something armed to run them*. A type that renders read-only pages from unverified bytes is a
  degraded system; a type that WRITES from them is the incident. The execute-time half is
  [The Execute-Time Build-Provenance Interlock](/Doc/Architecture/ExecuteTimeInterlock) (#2820):
  a type whose provenance is `AdoptionRefused` is never given a durable, write-capable per-instance
  hub and is never joined into a kernel session's cell surface, while its own pages keep rendering
  so an operator can diagnose it. `AdoptedUnverified` is deliberately NOT refused there either, for
  exactly the reason the legacy row above keeps its stamp.

> `BuildProvenance` is reset to `Compiled` by `ApplyCompileSuccess`: Roslyn built those bytes here,
> from the source this mesh holds, so nothing about an earlier adoption survives a successful local
> compile. Without that reset the field was write-once-per-adoption — a type refused as stale and
> then recompiled kept reading `AdoptionRefused` forever, which turns the operator signal into noise
> and would make the execute-time interlock refuse a type whose source it had just compiled itself.
> `ApplyCompileFailure` deliberately does *not* reset it: after a failed compile the bytes in place
> are still whatever the refusal left, so the refusal is still the true story.

> 🚨 **Do not use `LatestReleasePath` vs the NodeType as a staleness signal.** It lags routinely —
> a healthy type can serve perfectly with its release pointer several versions behind, and a check of
> that shape fires constantly on healthy meshes. The fingerprint comparison above is the signal
> precisely because it does not have this problem.
### 🚨 When the PROCESS cannot emit — a failure that is not a verdict at all

Everything above assumes the compile *found something out*. Sometimes it does not: Roslyn's `Emit`
**throws** instead of returning diagnostics, and from that moment the process cannot emit any
assembly at all. This is [#890](https://github.com/Systemorph/MeshWeaver/issues/890) — a
`NullReferenceException` inside `Cci.MetadataWriter.GetConsolidatedTypeParameters`, reading a
`ContainingType` that the guard immediately above it had just read as non-null.

**The condition is total and permanent, not intermittent.** Measured on run `33322993649` shard 1
(2026-08-30): the first throw landed at 16:42:42.375, and across the remaining 6 m 15 s of that
process **7 of 7** compiles that reached the metadata writer failed identically and **none**
succeeded. Compiles that only needed *diagnostics* kept working perfectly — the deliberately-broken
NodeTypes in `NodeTypeCompileParkTest` still reported their real `CS1040`/`CS0246` codes — so parse
and bind were healthy and only the **emit** was dead. That split is the fastest way to recognise it
in a log: correct `CS####` for broken source, `NullReferenceException` for source that should
succeed.

**Replicated independently in MeshWeaver.Plugins** — run
[`33760859754`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/33760859754) shard 3,
2026-09-03, a `push` to `main`, `MeshWeaver.Hosting.Monolith.Test`. Onset **13:34:23.568**, 1.3 s
into `CodeEditRecompileTest.CodeEdit_ExplicitRelease_IsUpToDate_RecompilesOnSourceChange` and 33 s
into the process; it is the **first** `NullReferenceException` in the whole trace, so it is not
downstream of an earlier fault. Then **39 of 39** compile faults over the next 13 m 21 s were that
same NRE with `canary=BELOW-ROSLYN` — **zero** `CompilationException` — across 12 unrelated node
paths and partitions. Parse and bind stayed healthy throughout, on two independent readings:
correct `CS0103`/`CS1591` diagnostics were still returned at **13:41:55, +7 m 32 s** after onset,
and `BrokenNodeTypeAccessTest` **passed at +13 min**.
Memory was flat (managed 147 MiB / RSS 961 MiB) through the final wedge, and
the ten test hosts that ran after it **on the same runner were clean**, so the condition is
process-scoped, not machine-scoped. Two repos, two harnesses, two shard layouts, one shape.

🚨 **Onset is not a warm-up threshold.** Core's occurrence fired 130 s and 199 `TEST START`s into the
host; this one fired at 33 s and 12, with `alc=1`, `asm=138`, `gc2=4` — no ALC churn, no memory
pressure, and the two ALC-heavy suites (`NodeTypeRecompileAlcLeakTest`,
`NodeAlcUnloadTeardownOrderingTest`) ran **after** the onset, not before it. Any hypothesis that
needs a precursor workload has to explain that.

**It is not a MeshWeaver defect and no compile-side change fixes it.** `EmitPipeline`'s canary
answers that at the first throw, in two legs: re-emit a trivial, freshly parsed, known-good
compilation against the same references, then — if that fails too — against an image-backed CoreLib
that shares neither the `MetadataReference` instances nor their file mappings. `REFERENCES` and
`BELOW-ROSLYN` both mean **the control could not emit either**.

#### What that changes about the verdict

A compile that aborts this way has learned **nothing** about the code it was handed, so recording
`CompilationStatus.Error` states a verdict that was never formed — and it is durable: the same write
stamps `FailedBuildInputs`, the re-drive above reads it back as *"formed under exactly the live
inputs"*, and declines. The type is left saying *"your code is broken"* about code nothing evaluated,
retried by nothing until a human presses **Compile** or an input genuinely moves.

So `IsAvailabilityNonVerdict` treats it as the third availability fact, beside an unestablished
source set and a recycling address: status `Unavailable`, no verdict recorded, the park budget
untouched, and the type re-drivable — which is what lets a later, healthy process compile it. The
bake gate filing this as *unevaluated* rather than as a code regression is the correct reading: a
bake whose process cannot emit has evaluated nothing.

🚨 **The predicate reads the VERDICT, never the presence of a canary.** Every emit-phase throw
carries one, and three of the five verdicts deliberately withhold the claim — `OK` (the control
emitted fine against the same references, so the fault *is* this compilation's inputs — a genuine
`Error`), `INCONCLUSIVE` (the control could not be built, so leg 2 never ran) and `DIVERGENT` (both
legs failed, in different frames). Widening this to "any infrastructure fault" is the blind spot
`SourceSnapshotEstablishmentTest.EveryOtherCompileFailure_StillStampsError` exists to refuse.

#### Reading it in CI — one event, many names

One poisoned process reports as up to ten unrelated test failures; across 2026-08-22→08-29 that was
**9 events wearing 37 distinct test names**, 23 % of all failing test names in the week. Every
occurrence has cost a fresh and always-identical misdiagnosis. In run `33322993649` all five
failures — three `NodeTypeCompileParkTest`, one `CodeEditRecompileTest`, one
`ReleaseRequestWatcherHighWaterTest` — were this one event, and the shard's `exit=124` was its
consequence, not a second problem.

Two readings that look right and are not:

- **"The retry compiled stale source."** It did not. The retry runs a real compile; the broken
  source's `CS####` lines in the same test's output belong to the *first* compile, before the fix was
  written. The retry's own error is the `NullReferenceException`. Compare timestamps, not adjacency.
- **"That one is just a slow shard."** `ReleaseRequestWatcherHighWaterTest`'s compile threw **174 ms**
  after `TEST START`; the 50 s wait that followed was waiting for an `Ok` that could never arrive.
- 🚨 **"It's a compile suite and it hit the cap, so it's this."** The 2026-08-13 sweep found that
  `exit=124` on `MeshWeaver.Hosting.Monolith.Test` was *almost entirely* this defect. **That has
  stopped being true.** Measured 2026-09-03→04 on MeshWeaver.Plugins: **3** such timeouts in 122
  runs, of which **1** carries the signature and **2 carry none** — read on the authoritative sink
  (467 and 560 `[FAULT]` records each, zero `canary=`), so the nulls are not the job log's
  failing-tests-only blind spot. Both nulls wedged **inside one compile test that never ended** (one
  unclosed `TEST_START` for the whole 15-minute cap, `methodTimeout` never firing) — a hang, not
  this defect's fast many-failure cascade, and both were in this issue's own blame set
  (`NodeTypeReleaseGateTest`, `CodeEditRecompileTest`). **Discriminate on the verdict, never on the
  suite name plus the exit code**; folding a live wedge into a known-upstream defect hides it.

**Test stand-in compiles carry the canary too.** The defect is not confined to `EmitPipeline`:
`Memex.Portal.Shared.Test` compiles small stand-in assemblies in memory against the shared
platform reference set, and on Linux x64 those compiles have failed with the same NRE, with
`CS0246`/`CS0234` for a stand-in passed right there as a reference, and with a "successful" emit
missing its own type ([#5212](https://github.com/Systemorph/MeshWeaver/issues/5212#issuecomment-6011465804)) —
each reading as a defect of whichever test compiled next. Every such compile now goes through ONE
helper, `StandInCompile.Emit`, which on failure (diagnostics or a throw) runs
`EmitPipeline.ProbeSharedEmitState` against that compilation and appends
`EmitPipeline.ProbeSharedEmitState (#5212 / #890): canary=…` to the failure message and the test
output. It is a diagnostic only — the test still fails, with no retry and no fallback compiler. Read
it like any other `canary=` line: `canary=OK` means the test's own source is wrong; any other
verdict means the process cannot emit, and the red belongs to #5212, not to the test.
`StandInCompileFailureNamesTheEmitCanaryTest` pins that the verdict is there.

> 🚨 **The core dump the canary used to ask for cannot be captured this way.**
> `DOTNET_DbgEnableMiniDump` fires on a *signal*, and this process never crashes — it throws a
> managed exception and keeps running until CI's per-suite wall-clock cap kills it (`exit=124`, no
> dump): 8 minutes on core's shards, **15 minutes** on MeshWeaver.Plugins' `Portal hosts` shards,
> so the cap is a property of the harness and not a fingerprint to grep for. That is why weeks of
> "capture a core dump" produced none. Its SIGSEGV twin,
> [#613](https://github.com/Systemorph/MeshWeaver/issues/613), *does* dump — see
> [Debugging Native Crashes](/Doc/Architecture/DebuggingNativeCrashes) for the invariant the two share (a single
> 8-byte word reading exactly zero while its block stays coherent) and for how to read one.
> **The verdict no longer asks for one** — see leg 3 below.

#### Leg 3 — DISSECT the null, because the dump route is closed

The verdict's own text called the remaining ambiguity a RESIDUAL: *"both legs still run on the one
CLR, so this does not separate a corrupted heap from a miscompiled Roslyn method"*, and it resolved
that by asking for a core dump — **an instruction that cannot be carried out on this defect at all**,
for the reason in the box above. From 2026-08-28 to 2026-09-04 every occurrence carried it and
produced **zero** dumps. A remedy nobody can execute is the prose form of a gate that cannot fail:
it looks like a next step and it is a dead end.

Legs 1 and 2 both ask *can this process EMIT?* Neither asks the far cheaper question the stack
points straight at — **can it still perform the READ the emit dies on?** Every #890 stack ends in
`NamedTypeSymbol.Microsoft.Cci.ITypeDefinitionMember.get_ContainingTypeDefinition()`, which in a
Release Roslyn reduces to `return this.ContainingType.GetCciAdapter();`, called from
`MetadataWriter.GetConsolidatedTypeParameters` — whose guard (`AsNestedTypeDefinitionImpl`) read
that *same* `ContainingType` as non-null microseconds earlier. Leg 3 makes both of those reads
directly, on symbols bound **after** the fault, with no emit, no metadata writer and no PE stream:

| verdict | what it means | where it sends triage |
|---|---|---|
| `dissect=SYMBOL-GRAPH-BROKEN` | the ordinary `ContainingType` property reads **null** for a nested source type | the broken read is the property, not emit — every consumer of a nested symbol in the process is affected |
| `dissect=GUARD-READ-BROKEN` | the **top-level** type's `ContainingType` reads **non-null**, when it is null by construction | that is the read `AsNestedTypeDefinitionImpl`'s guard makes — #890 in ONE property read, needing no corrupted symbol at all (see the polarity note below) |
| `dissect=REPRODUCED-OUTSIDE-EMIT` | the public property reads correctly, the Cci explicit interface implementation on the **same symbol** does not | #890 in ONE property call — the smallest repro it has ever had, and what a `dotnet/runtime` report needs |
| `dissect=READS-HEALTHY` | **all three** reads answer correctly, microseconds after `Emit` threw on this exact shape | neither a corrupted object graph nor a wrong guard read predicts that; code that is wrong only when reached from `MetadataWriter`'s call site — where both reads are INLINED into `getConsolidatedTypeParameters` — does. Run the split-arm `DOTNET_TieredPGO=0` re-run |
| `dissect=UNAVAILABLE(…)` | the probe could not run | its **own** verdict, never folded into the others |

##### 🚨 Both polarities — the read that fails is a NULL that must stay null

Leg 3 shipped reading only `Leaf<V>.ContainingType` and `Inner<U>.ContainingType`, **two reads that
must come back NON-null**, and the first two readings it ever produced were earned on that half
alone. Look at what the metadata writer actually does, though:

```csharp
// AsNestedTypeDefinitionImpl — the GUARD
if ((object)ContainingType != null && IsDefinition && ContainingModule == …) return this;
// ITypeDefinitionMember.ContainingTypeDefinition — reached ONLY when the guard answered TRUE
return ContainingType.GetCciAdapter();          // NRE iff ContainingType is null
```

`getConsolidatedTypeParameters` recurses **up the containing chain**, calling those two back to back
on the same object, so it walks `Leaf` → `Inner` → `MwEmitCanary` — and at the **top-level** type the
guard is supposed to answer FALSE and stop. **If that read answers TRUE, the property is then called
on a type whose `ContainingType` is null *correctly*, and it throws the #890 NRE at the #890 frame.**
No corrupted symbol, and no pair of disagreeing reads, is required — which is the framing this issue
had carried since 2026-08-13 (*"two reads of a readonly reference field, no writer in between,
different answers"*). A probe that only asks *"does a non-null read come back non-null"* cannot see
that shape and reports it as `symbol:OK`. The top-level read is now made too, and it must come back
NULL; the classification is a pure function so the branch a healthy Roslyn can never produce is still
covered by a test.

🚨 **The Cci leg deliberately stays on the NESTED type.** On a perfectly healthy process,
`get_ContainingTypeDefinition` called on a top-level type throws a `NullReferenceException` at the
exact frame every #890 stack names — correctly, because the containing type really is null. Probing
it there would manufacture this defect's signature on every healthy run. **The frame is not the
finding; the metadata writer having REACHED it is.**

🚨 **`UNAVAILABLE` is the branch that has to stay impossible on a healthy process.** Leg 3 reaches
Roslyn's internal symbol model by reflection (`PublicModel.Symbol.UnderlyingSymbol`, then the
interface map for `Microsoft.Cci.ITypeDefinitionMember`), because there is no public route to the
method the stack dies in. A Roslyn rename would turn every future occurrence into a permanent
non-answer with nothing going red — the same way a file-backed leg 2 silently stopped being a
control. `EmitCanaryDissectionTest.OnAHealthyProcess_BothReadsResolveAndAnswerCorrectly` is what
refuses that: it asserts `symbol:OK` **and** `cci:OK`, and renaming the reflected member turns it
red naming the member (measured — `cci:UNAVAILABLE(no UnderlyingSymbol… on NonErrorNamedTypeSymbol)`).

A local control — our own nested generic plus an explicit interface implementation — was considered
and deliberately left out. Its *failing* branch would be informative; its *passing* branch is not,
because a different jitted method reading correctly says nothing about Roslyn's, and a probe whose
green means nothing is the shape this canary keeps having to remove.

**What the verdict says instead of "capture a dump":** re-run **SPLIT-ARM** with
`DOTNET_TieredPGO=0` (sharper) or `DOTNET_TieredCompilation=0`, and read it together with the
`dissect=` line. At ~1 % per run a single clean arm proves nothing — that caveat is part of the
instruction, because an experiment stated without it gets read as a fix.

#### Leg 4 — vary the NESTING, inside a real emit

Leg 3 asks its question from OUTSIDE the emit, and that is its ceiling. It reaches the symbols by
reflection, so it exercises `get_ContainingTypeDefinition`'s **own** compiled body from a caller that
is not `MetadataWriter`. If the fault is code that is wrong only where the writer reaches it — the
hypothesis the readings themselves point at — leg 3 answers `READS-HEALTHY` **by construction**, no
matter how broken the process is. Four unanimous readings (2026-09-05, 09-06 ×2, 09-07) are exactly
what that ceiling looks like from the outside, and no amount of further reading narrows it.

Leg 4 stays inside a real `Emit` and varies **one** thing instead: whether the compilation contains a
nested type at all. Same references as leg 1, same process, microseconds later —
`EmitPipeline.FlatCanarySource`, a single **top-level, non-generic, member-less** class.

**Why that discriminates.** `MetadataWriter.GetConsolidatedTypeParameters` opens with
`typeDef.AsNestedTypeDefinition(Context)` and returns IMMEDIATELY when that answers null. For a
top-level type the recursive overload — and with it the `ITypeDefinitionMember.ContainingTypeDefinition`
call every #890 stack dies in — is never reached. The class carries no members either, so the
`NamedTypeSymbol` overload of that getter has exactly one caller left in that emit:
`AsNestedTypeDefinitionImpl`'s guard having answered TRUE for a type whose containing type is null by
construction.

| verdict | meaning | where it sends triage |
|---|---|---|
| `flat=EMITS` | a flat compilation emits while the nested one cannot, same process, same references | **the process is NOT emit-dead.** The fault needs the nested/generic walk and the guard is intact; `PROCESS CANNOT EMIT` is true of the workload (nested-generic throughout, so the blast radius is unchanged) and false of emit as such |
| `flat=SAME-FRAME@…` | the flat emit died in the SAME frame as the nested one | 🚨 the writer reached that frame with **no nested type anywhere in the compilation** ⇒ the guard read TRUE where it must read FALSE. #890 in ONE method — no recursion, no generics, no nesting. That is the `dotnet/runtime` report |
| `flat=OTHER-FRAME@…` | the flat emit failed at a different frame | two frames are two faults until shown otherwise; both sites are printed and nothing is concluded |
| `flat=INCONCLUSIVE(…)` | diagnostics, or a throw with no recorded site | it cannot be compared, so it says nothing — never folded into a conclusion |
| `flat=NOT-RUN` / `flat=UNAVAILABLE(…)` | no probe supplied / the probe itself faulted | an absent reading is visible as absent |

It runs on exactly the two verdicts leg 3 runs on (`BELOW-ROSLYN`, `DIVERGENT`) and never on
`REFERENCES` — there the pristine leg emitted, so the process demonstrably can emit and the nesting
question does not arise.

🚨 **This replaces an assumption that has been load-bearing since the canary was written.** The
source comment asserted *"a flat class would emit fine even on a poisoned writer and the canary would
answer healthy wrongly"*. Nothing ever measured it, and it is why every occurrence has been read as
`PROCESS CANNOT EMIT` — a claim about emit as such, on evidence that only ever exercised one shape.
Both branches of leg 4 are informative and neither was previously observable.

🚨 **The mutation guard is the leg** (`EmitCanaryFlatLegTest`). The discriminator holds only while
the flat source really has no nested type, no generic arity and no members — a field added "for
realism" is a second `ITypeDefinitionMember`, i.e. a second caller of a `ContainingTypeDefinition`
getter, and `flat=SAME-FRAME` silently stops meaning what it says. The shape is asserted off Roslyn's
own binding (`SourceModule.GlobalNamespace`, `ContainingType`, `Arity`, members), not by matching the
literal, so a rewrite that preserves the shape passes and one that does not cannot.

#### Leg 5 — implemented 2026-09-13 (`PrivateRoslynCopy`)

The pristine-COMPILER control specified below (see *"Leg 5 — a pristine COMPILER control — is
the experiment that settles it"*) is built: `PrivateRoslynCopy.Emit` in `MeshWeaver.Compiler`.
It rides the same two verdicts legs 3 and 4 ride (`BELOW-ROSLYN`, `DIVERGENT`), on both emit paths
(the disk emit's catch and, since the same change, `EmitToMemory`'s — a deployment emitting to
memory used to lose every `#890` reading). The readings and what they settle are in that
section's table — one `compiler=` format, spelled once:

- `compiler=PRIVATE-COPY-EMITS` / `compiler=PRIVATE-COPY-THREW <Type> at <frame>` — the two
  answers;
- `compiler=PRIVATE-COPY-DIAGNOSTICS(<ids>)` — the private copy compiled and REFUSED the canary, a
  shape no other leg has ever produced for this source; read the ids before drawing anything;
- `compiler=UNAVAILABLE(…)` / `compiler=NOT-RUN` — the leg could not run / no probe supplied.
  🚨 `THREW` is reserved for a throw from the private copy's `Emit` STAGE; a throw from parse,
  reference, options or create is `UNAVAILABLE(stage=… threw …)` — the control was never asked to
  emit, so it has not answered.

Implementation facts that matter for reading it: both assemblies are loaded from freshly read
bytes into one collectible `AssemblyLoadContext` that serves them to each other and lets every
other dependency (BCL, `System.Collections.Immutable`, `System.Reflection.Metadata`) fall through
to the default context; the canary is driven by reflection against an image-backed CoreLib
reference the private copy builds itself (leg 2's shape); the reflection binds the private copy's
own types by full name and fills every optional parameter with its declared default; the context
is unloaded after the emit. Cost: ~1 s on a healthy process including both loads, on the
already-failing path only.

The first successful private-copy control in a process also emits the same source 63 more times
before unloading that **same** copy. Its `held=` suffix reports the first failed attempt and
throw site, a non-emit diagnostic, or `EMITS(64/64)`. Later failures keep the cold control
without repeating this work. `held=THREW` after a successful cold emit is direct evidence that
the fault can develop inside one compiler copy. `held=EMITS(64/64)` is deliberately weaker:
the probe does not independently observe a JIT promotion, so 64 successful calls alone do not
exclude a tiering fault or establish a bad image mapping. Calling `Emit` repeatedly would instead
load 64 cold copies and cannot make this measurement.

🚨 **The control that cannot run is the trap this leg is most exposed to**, and
`EmitCanaryPrivateCompilerLegTest` is the guard: on a healthy process the only acceptable reading
is `PRIVATE-COPY-EMITS`, twice in a row (the context is re-created per run). A Roslyn upgrade that
renames a type or reshapes `Create`/`Emit` turns the reflection into `UNAVAILABLE` — visibly, as a
red test, not silently on the next occurrence.

**It has been read.** The three occurrences of 2026-09-21/22 each print a `compiler=` reading on the
same line as `canary=`, `dissect=` and `flat=`, and all three read `PRIVATE-COPY-EMITS` — the
occurrence table and what the readings settle are under *"the first three `compiler=` readings"*
further down this page. Every `BELOW-ROSLYN` on this page is therefore to be
taken as "not the references and not the source", no more. The tiering residual stated below is
unchanged and is now the only followable step: a `PRIVATE-COPY-EMITS` does not separate fresh mapping
from fresh native code, and the follow-up is to tier ONE private copy — not to call the leg again,
which unloads its context per invocation and so only ever measures cold code.

#### Leg 6 — the IMAGE leg (`RoslynImageIntegrity`, #5212), and the second shape it covers

Leg 5 left three candidates: the shared copy's **image**, its **mapping**, or the **native code**
produced for it — and this page said only the third "can get worse while a process runs". 🚨 **That
was wrong, and it is now measured.** The runtime executes an IL-only assembly loaded from a path out
of a live file mapping: an IN-PLACE write to that file (truncate + write — what `File.WriteAllBytes`
and `File.Copy(…, overwrite: true)` do to an existing path, or any writer through a hard link to
the same inode) changes the metadata and IL the runtime reads for every method it has not compiled
yet, and for every method it re-compiles at tier 1, inlinees included.
`RoslynImageIntegrityTest.AnAssemblyRewrittenInPlace_IsReadFromTheNewBytes_InTheSameProcess` is the
deterministic repro: an assembly loaded by path, its file rewritten in place with a same-layout
build, reads the NEW metadata and IL inside the same process. That shape — acquired mid-process,
deepening as more code tiers up, and immune in a private copy loaded from fresh bytes — is #890's,
so "the mapping did not change" has to be READ at the failure, not assumed.

Leg 6 reads it. `RoslynImageIntegrity.EnsureBaseline` takes one reading per process at the first
`EmitCompilationToDirectory` (≈0.1 s, measured: the mapped metadata block via
`Assembly.TryGetRawMetadata`, the IL of the ~11 000 methods in `Microsoft.Cci` and the C# symbol and
emit namespaces read through the runtime, and the file's SHA-256), and every non-`OK` canary
appends a fresh reading compared with it:

| reading | means |
|---|---|
| `image=INTACT(…)` | image and mapping read exactly as at the first compile and match the file (a change made BEFORE the first compile of this process, rewriting file and mapping alike, cannot be seen — the baseline is that moment) ⇒ with `compiler=PRIVATE-COPY-EMITS` the only shared-copy state left is the **native code** (JIT output or the code heap). Go to the `DOTNET_TieredPGO=0` split arm and the JIT listing — never the file |
| `image=REWRITTEN-IN-PLACE(…)` | file AND mapped bytes changed: something wrote into a loaded compiler image. Find the writer; no runtime report |
| `image=MAPPED-CHANGED(…)` | mapped bytes changed, file did not: the image's pages were altered in memory |
| `image=FILE-REPLACED(…)` | the path names new bytes but the mapping reads the original (a rename) — not the cause |
| `image=NO-BASELINE(…)` | no first-compile reading in this process (a caller that emits through Roslyn directly); only mapped-vs-disk was compared, and they agree |
| `image=NO-BASELINE-MAPPED-DIFFERS(…)` | no baseline, AND the metadata the runtime executes from is not the metadata of the file at that path now — the image was rewritten or corrupted at some point before |
| `image=NOT-COMPARED(…)` | a baseline exists but no image could be compared with it (its entries, or the current reading, were unavailable) — it says nothing either way, and is never reported as `INTACT` |
| `image=UNAVAILABLE(…)` | the leg could not read the images (single-file host, no raw metadata, or the probe itself faulted) — it says nothing either way |

It also appends `host=(runtime, RID, CPU model, ISA flags, and whichever of the five tiering knobs `DOTNET_TieredCompilation`, `DOTNET_TieredPGO`, `DOTNET_ReadyToRun`, `DOTNET_TC_QuickJitForLoops`, `DOTNET_OSR_HitLimit` are set — no other variable is read, so an absent knob outside these five says nothing)` — the
variables a native-code fault depends on, which no earlier occurrence recorded, so occurrences can
be compared by CPU and instruction set instead of by guess.

**The second shape (#5212 shape b), which no leg saw.** On Plugins run 37535577344 the emit did NOT
throw: the image was published (the digest check proved the file is the image Roslyn returned), and
the first `GetTypes()` failed with *"Could not load type 'X' … because the format is invalid"* — for
every type, and for every compile after it in the process (96 lines). The failing test set was
identical to an occurrence one run earlier that DID throw `canary=BELOW-ROSLYN`. Since
`ProbeSharedEmitState` only runs on a throw, it never ran, and nine NodeTypes read as broken content.
`EmitPipeline.ProbeEmittedImageLoads` now runs on that load failure (the
`Failed to extract NodeTypeConfigurations … format is invalid` warning — keyed on a
`BadImageFormatException`, directly or among the loader exceptions, and otherwise on the loader's
*"format is invalid"* text, because the `TypeLoadException` shape carries no distinguishing type or
HResult; .NET ships CoreLib's messages in English only, so the text is stable across hosts but can
change between runtime versions, and a reworded message would leave shape b unprobed): it emits the nested canary
through the shared compiler, loads it from bytes and realises its types.
`loadcanary=INVALID-IMAGE(…)` (a type that cannot be realised, or a `BadImageFormatException` from
the load itself) ⇒ the process writes invalid metadata for a known-good source — the
loader-side exit of the same fault; `loadcanary=LOADS(…)` ⇒ the invalid image is specific to that
compilation; `loadcanary=DIAGNOSTICS(<ids>)`, `loadcanary=THREW <Type> at <frame>` (the probe
threw outside the loader's own refusals — building the reference set, compiling, emitting, or a
load failure that is neither a type-load nor a bad-image one; the type and frame say which) and `loadcanary=UNAVAILABLE(…)` (no CoreLib to reference) mean the
control could not answer. The load verdict is taken once per process (INVALID-IMAGE already
attributes every later load failure to itself); the image and host legs ride along fresh on every
line.

**What this does NOT do:** it does not fix #890/#5212 and does not change any verdict or status
(`IsProcessEmitFailure` still keys on the unchanged `canary=` prefix). It decides which of the three
open candidates the next occurrence belongs to.

#### The first `dissect=` readings, 2026-09-06 — and what they do and do not settle

Leg 3 landed 2026-09-04 and its first readings arrived immediately. Two occurrences, both in
MeshWeaver.Plugins `Plugin Catalog CI`, both on platform commits that carry leg 3:

| occurrence | run / job | shard | first poisoned type | ending |
|---|---|---|---|---|
| 2026-09-05 19:34Z | [`33986905290`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/33986905290) / `101362087452` | 3 | `type/CleanType12835552…` | `exit=124` |
| 2026-09-06 05:50Z | [`34014658302`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/34014658302) attempt 1 / `101436270797` | 2 | `TestData/SelfHeal4b9026c1…` | `17 failing tests` |

**Every reading, in both sinks of both occurrences, is `dissect=READS-HEALTHY symbol:OK cci:OK`** —
78/78 and 53/53 for the first, 62/62 and 28/28 for the second; **zero** `SYMBOL-GRAPH-BROKEN`,
`REPRODUCED-OUTSIDE-EMIT`, `UNAVAILABLE` or `NOT-RUN`. All faults in each occurrence carry one pid
(`3033`, `2800`).

🚨 **Read that verdict against what leg 3 measured at the time, not against what it names.** Those
readings were produced by the two NON-null reads only — the top-level, null-polarity read is added by
this change, and a process broken in that direction would have answered `symbol:OK` too. So the two
`READS-HEALTHY` readings **exclude a symbol graph whose nested containers read null**, and they do
**not yet** exclude a guard read that answers TRUE for a top-level type. The next occurrence, on a
platform commit carrying the third read, is the first one whose `READS-HEALTHY` means what the word
says.

**Two things the readings do settle**, and they are worth having:

- `get_ContainingTypeDefinition` **called directly** — the exact frame every #890 stack dies in —
  answers correctly on symbols bound microseconds after `Emit` threw on that very shape. The
  method's own compiled body is not the broken thing.
- Combined with `BELOW-ROSLYN` (references, mappings and source already excluded), what is left is
  code that is wrong only where `MetadataWriter` reaches it — i.e. the **inlined** copies of the
  guard and the property inside `getConsolidatedTypeParameters`. **That is the split-arm
  `DOTNET_TieredPGO=0` hypothesis, and it remains UNTESTED.**

🚨 **Two sweep traps this measurement walked into, both worth inheriting.** `GET
/actions/runs/{id}/jobs` defaults to `filter=latest`, so attempt-1 shard jobs of a re-run run are
invisible — the 2026-09-06 occurrence is on attempt 1 of a run whose **overall conclusion is
`success`**, because attempt 2 re-ran that shard and passed. A sweep over non-success jobs of the
latest attempt finds only the first occurrence. And the trace artifact is written only when a suite
FAILED (measured: 29 of 609 `teardown-stragglers-*` artifacts carry
`_meshweaver-test-trace.log`), so **both** known sinks are failure-gated: an occurrence that reddened
no test would be invisible to either.

#### The rate has not moved — a null here is worth ~half a coin toss

Continuing where the 2026-09-03→04 sweep ended, **2026-09-04T06:34Z → 22:01Z** on MeshWeaver.Plugins
`Plugin Catalog CI`: **73** completed runs, **287** `Portal hosts (shard N)` jobs, all **93**
non-success shard logs fetched (**0** unfetchable), detector calibrated first against the known
occurrence (job `100666643224` → **56** `canary=BELOW-ROSLYN`, **20** `PROCESS CANNOT EMIT`, the
counts that occurrence's own report published). **0 occurrences.**

🚨 **That null is not evidence of anything.** At the last measured ~1 %/run, P(0 in 73) ≈ 48 % — a
coin toss. The positive control holds (the exposure suite `MeshWeaver.Hosting.Monolith.Test` really
did run in the window: runs `33881146362`, `33879617931`, `33879408750`), so the sweep had somewhere
to look; it simply did not look at enough runs to say anything. The last confirmed occurrence is
`33760859754`, 2026-09-03. **Read a #890 sweep the way the 2026-08-09 close should have been read:
state the expected count beside the observed one, or do not state the null.**

#### 2026-09-07 — the fourth `dissect=` reading, and the precursor search that came with it

MeshWeaver.Plugins run [`34110361260`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/34110361260),
job `101705567486`, `Portal hosts (shard 3)`, attempt 1 of PR #1463. **94 `canary=BELOW-ROSLYN`, 28
`PROCESS CANNOT EMIT`, 94 `dissect=READS-HEALTHY symbol:OK cci:OK`** — a fourth occurrence agreeing
with the first three, on a platform commit that carries the third read, so this one's `READS-HEALTHY`
does mean what the word says. Both legs threw, both in
`NamedTypeSymbol.Microsoft.Cci.ITypeDefinitionMember.get_ContainingTypeDefinition`; the frames are
byte-identical to 2026-09-05 and 09-06. 13 failing tests across 4 classes, shard `KILLED (exit 124)`.

**#3425's attribution fix works.** `PROCESS CANNOT EMIT` now carries its exception, so it reaches
`_meshweaver-test-trace.log`: **40** records there, against a measured **0 · 0** on the two 09-06
occurrences. The line whose whole job is *"attribute the failures that follow to this line"* is on the
authoritative sink for the first time.

##### What ran immediately BEFORE the first failure — and what that excludes

Read from `_meshweaver-test-trace.log` (`teardown-stragglers-34110361260-1-shard3`), pid `3039`, host
first line `10:28:38.948`. First poisoned compile `type/OverlayDemo` at **`10:29:50.936` — 72.0 s into
the host, after 167 `TEST_START`s** — 263 ms into
`MeshNodeLanguageServiceTest.OverlayCompletions_CompleteAgainstProposedText`, **which then PASSED**.
21 distinct paths were poisoned over the following 13 m 11 s, ending at `10:43:01`.

Three candidate precursors were checked against the 2026-09-06 21:02Z occurrence
([`34059122838`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/34059122838), pid
`3040`, onset `21:01:37.955`, 55.4 s / 48 `TEST_START`s in). All three are **refuted**:

| candidate, and why it looked good on 09-07 | measured on 09-06 | verdict |
|---|---|---|
| **A cancelled Roslyn `Emit`.** `CompileLegBoundWedgeTest.HungRoslynLeg_…` fired 17.4 s before onset (`TimeoutException: Compile leg 'roslyn-compile' for 'TestData/RoslynLegWedgeType'`) — `BoundLeg` disposes a `CancellationDisposable` on the bound, so Roslyn is cancelled mid-emit by design | **zero** `Compile leg` timeouts anywhere in that host before its onset | refuted |
| **A gen2 GC.** `gc2` went 51 → 52 → 53 in the 800 ms before onset | `gc2 = 16`, **unchanged for the 4.5 s** before onset | refuted |
| **ALC churn.** `alc=4 asm=149` at onset, after two ALC-heavy classes | `alc=1 asm=153`; the ALC-heavy class was the one running AT onset, not before it (and 09-03 was `alc=1 asm=138`) | refuted — confirms the 2026-09-04 finding |

The onset is simply **the first emit attempted after the poisoning**, and the "first poisoned type" is
whatever the running test happened to compile: `type/OverlayDemo` under a language-service test,
`type/AlcUnloadLiveProbeStory` under an ALC-unload test, `TestData/CodeEditType` under a recompile
test. The warm-up spread is now 4× wider than the number two doc pages used to quote — 33 s / 12
starts, 55 s / 48, **72 s / 167**, 130 s / 199 — so **onset timing constrains nothing**.

🚨 **The honest conclusion, stated as a limit rather than a lead: the poisoning event is not visible
in any sink the platform writes.** `_meshweaver-test-trace.log` takes a record only for an `ILogger`
call carrying an exception at Warning-or-worse, so it can see the poisoning event only if that event
is itself a logged fault — and the last fault before onset differs completely between occurrences (a
hub-disposal cascade on `type/AppendDemo` on 09-07; `CompileStateMirror` satellite-write failures on
09-06). **No event on the authoritative sink discriminates a poisoned process from a healthy one.**
Adding a fifth read-probe would not change that; leg 4 and the split-arm run are the two instruments
left, and they measure different things — mechanism and population.

#### 2026-09-10 — the first `flat=EMITS` in the wild, a local negative, and the control NO leg has ever been

MeshWeaver.Plugins run [`34519677252`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/34519677252),
job `103014057395`, `Portal hosts (shard 2)`, PR #1630. Runner `ubuntu-24.04`, **runtime `10.0.12`,
SDK `10.0.401`, `linux-x64`** (read off the job's own `dotnet-install` lines, not assumed).

| reading | count |
|---|---|
| `canary=BELOW-ROSLYN` | **64** |
| `PROCESS CANNOT EMIT (#890)` | **64** (job log) |
| `dissect=READS-HEALTHY symbol:OK cci:OK` | **64** |
| `flat=` verdict | **`flat=EMITS`** |
| distinct failed tests / classes | **14 / 8** |

Both legs threw at `NamedTypeSymbol.Microsoft.Cci.ITypeDefinitionMember.get_ContainingTypeDefinition`,
byte-identical to every prior occurrence. **`flat=EMITS` is the reading leg 4 was built for**: a
top-level, non-generic, member-less class emitted fine in the same process microseconds after the
nested source could not, so this process was **not emit-dead** and the fault needs the recursion.
Note that this contradicts the 2026-09-08 occurrence's `flat=SAME-FRAME` — the flat leg's answer is
**not constant across occurrences**, so neither branch may be quoted as a property of the defect.

🚨 **ALC churn is refuted a third time, and this time by a whole-process constant rather than a
before/after comparison.** All **51** `INIT_MEM`/`DISPOSE_MEM` records of pid `3233` — from
`19:25:08.743` to the onset at `19:26:44.700` — read `alc=1`. Not "one at onset": one throughout.
`asm` moved 110 → 121, `gc2` 2 → 12, RSS 149 → 526 MiB. Onset landed 462 ms into
`CompileSingleDriverConsistencyTest.ConcurrentRequests_OnFreshNodeType_BothSucceedConsistently`, the
first test of its class, ~96 s into the host — and per the rule above that says nothing: onset is the
first emit attempted after the fault, and the test that owns it is whichever one was running.
**A concurrency test being first is not evidence that concurrency is the trigger.**

🚨 One caveat that applies to every occurrence report on this thread: **a compile that returns real
diagnostics does not prove the metadata writer was healthy.** `Emit` returns before the writer runs
when the compilation has errors, so the deliberately-broken NodeTypes (here
`PreWarmTestBatchDown/Broken` at `19:25:24`, a correct `CompilationException`) establish that parse
and bind work — never that the writer did.

##### `exit 124` is arithmetic, not a second fault

Measured end to end on this job. Onset `19:26:44.700`; last `PROCESS CANNOT EMIT` `19:38:38.462`; the
final test — `CellSurfaceScriptingSeamTest.CellSurfacePackType_IsCallableByBareName_FromAKernelCell` —
failed at `19:39:37.597` with *"Expected the observable to emit a value matching the predicate within
60s"* and its own `[WATCHDOG-SOFT] … ran 60.0s`; the mesh then disposed **clean in 14 ms** ("all
pooled I/O joined, async dispose queue drained"); the harness killed the host at `19:40:03`.

So after the fault every compile-dependent test burns its full reactive budget instead of finishing
in ~1 s, and thirteen minutes of that exhausts the wall-clock cap. **The 124 is the accumulated cost
of the poisoning, not an independent hang** — which is exactly why raising the cap is refused: it
would buy more 60-second waits and end the same way, one verdict later.

##### A local negative worth having: the emit loop alone does not reach the state

Run in Docker on the CI runtime — `mcr.microsoft.com/dotnet/sdk:10.0` resolving **SDK 10.0.401 /
runtime 10.0.12**, the same pair CI installs — driving `EmitPipeline`'s own shapes: the canonical
parse options (`DocumentationMode.Diagnose`), the canonical compilation options
(`DynamicallyLinkedLibrary` + `OptimizationLevel.Debug` + `Platform.AnyCpu`), `Emit` to memory with a
portable PDB and an XML doc stream, 175 `CreateFromFile` references off
`TRUSTED_PLATFORM_ASSEMBLIES`, six rotating nested-generic source shapes, 4 threads, and a collectible
`AssemblyLoadContext` loaded from the emitted bytes and unloaded every 7th emit.

Run on **both** architectures, because a JIT-codegen hypothesis is architecture-specific and an
arm64-only null would say nothing about a `linux/x64` runner:

| arch | how | emits | failures | elapsed | GC |
|---|---|---|---|---|---|
| `linux/arm64` | native | **400,000** | **0** | 144 s | `gc0=80268 gc1=71050 gc2=294` |
| `linux/x64` | **Rosetta** translation (a `--vz-rosetta` VM), same image, `arch=X64` confirmed in-process | **400,000** | **0** | 276 s | `gc0=82330 gc1=70033 gc2=701` |

**800,000 emits, zero events**, against ~20–40 expected at the measured CI rate (roughly one
occurrence per 20,000–40,000 compiles). So the null is worth stating: **whatever precedes the fault is
not in the emit path.** Roslyn, the reference set, collectible-ALC load/unload, GC pressure and
concurrent emits — on the exact runtime, on CI's architecture — do not reach it.

🚨 **Two traps for whoever repeats this.** First, `--platform linux/amd64` under colima's default
`qemu-x86_64` binfmt is **not** a usable arm: `dotnet restore` dies with `Segmentation fault (core
dumped)` and a 4-thread emit loop never reaches its first progress checkpoint. Rosetta (a separate
`colima start <profile> --vm-type vz --vz-rosetta` profile, so the existing VM is untouched) runs the
same image at ~1,450 emits/s and emulates x86-64 TSO, so the JIT emits and executes the same x64 code
CI does. Second, **build the project on the native arch and run the published IL under the emulated
one** (`FROM --platform=$BUILDPLATFORM … AS build`): MSBuild does not survive the emulation, the
output is portable, and nothing about the build platform reaches what is executed.

The residual is now the WORKLOAD, not the architecture: the harness is an emit loop, and the CI host
is a whole mesh test suite. Note that the CI host runs **Workstation** GC — #1605's crash frame is
`WKS::gc_heap::find_first_object` — which is what the harness ran too, so that is not the difference
either.

##### 🚨 The control no leg has ever been: the COMPILER itself

Leg 1 varies the `MetadataReference` instances. Leg 2 varies the instances **and** their file
mappings. Leg 4 varies the source shape. Leg 3 leaves the emit altogether. **All four execute the
same `Microsoft.CodeAnalysis.dll` and `Microsoft.CodeAnalysis.CSharp.dll`** — the same loaded
`Assembly` objects, the same mapped image, the same JIT-compiled native code, the same statics. Those
two files contain every symbol the verdict names — and **the fault spans both of them**, measured by
scanning the 5.9.0 assemblies rather than assumed:

| symbol | `Microsoft.CodeAnalysis.dll` | `Microsoft.CodeAnalysis.CSharp.dll` |
|---|---|---|
| `FullMetadataWriter`, `GetConsolidatedTypeParameters` (the caller, and the two stack frames) | **present** | absent |
| `AsNestedTypeDefinitionImpl` (the guard that must answer FALSE) | absent | **present** |
| `ITypeDefinitionMember` (the getter that throws, on `NamedTypeSymbol`) | present | **present** |

So `BELOW-ROSLYN`'s closing sentence — *"the broken state is below Roslyn (CLR heap / JIT / GC), so no
reference-set change can fix it"* — reads **"not the references"** as **"not Roslyn"**, and there is a
third possibility sitting between them that no leg has ever varied: *Roslyn's own image, mapping or
native code, in this process*. That would produce every observation on this thread — total, permanent,
process-scoped, on freshly parsed source, with parse and bind healthy and direct symbol reads correct
(reflection dispatches to whatever native code the method currently has, which need not be the copy
the writer's call site reaches).

**This is the third time the same reasoning error has been found on this issue**, and the pattern is
now explicit enough to name: *a control is only a control for what it does not share.* Leg 2 found it
in the CoreLib file mapping; leg 3's polarity note found it in the reads the dissection made; this
finds it in the compiler binary that every leg shares by construction.

**Leg 5 — a pristine COMPILER control — is the experiment that settles it**, and it is the exact
analogue of what leg 2 did for CoreLib:

1. Create a collectible `AssemblyLoadContext` and load **both** Roslyn assemblies into it from
   *freshly read bytes* (`LoadFromStream(new MemoryStream(File.ReadAllBytes(location)))`) — fresh
   managed bytes, no shared mmap, no shared page-cache pages, and a fresh JIT from IL.
   Per the table above this is not a detail: the caller and the guard live in **different**
   assemblies, so loading either one alone is a dead probe that leaves half the fault on the shared
   copy.
2. Drive the same `EmitCanarySource` through the private copy by reflection and record the outcome.

| verdict | what it settles |
|---|---|
| `compiler=PRIVATE-COPY-EMITS` | a second, freshly loaded and freshly JIT-compiled Roslyn emits the shape the shared one cannot ⇒ the fault travels with **this process's copy of the compiler**, not with the CLR heap. `BELOW-ROSLYN`'s "below Roslyn" is then void, the `dotnet/runtime` venue is wrong, and the search moves to the image, its mapping, or the native code produced for it |
| `compiler=PRIVATE-COPY-THREW@<same frame>` | the compiler binary is intact and freshly compiled code fails identically ⇒ **the first evidence that actually earns `BELOW-ROSLYN`**, and the first thing a `dotnet/runtime` report could carry that is not an absence |
| `compiler=PRIVATE-COPY-DIAGNOSTICS(<ids>)` | the private copy compiled the canary and refused it with diagnostics — a shape no other leg has produced for this source; read the ids before concluding anything |
| `compiler=UNAVAILABLE(…)` / `NOT-RUN` | the private copy could not be built or driven (a stage before `Emit` threw, no on-disk image, the context handed the shared assembly back) — its own verdict, never folded into either of the above (the same rule leg 2's `INCONCLUSIVE` follows) |

Two residuals, stated because the leg is only a control for what it does not share: the BCL,
`System.Collections.Immutable` and `System.Reflection.Metadata` still resolve to the Default context,
and the private copy starts cold at tier 0 with no profile — so a `PRIVATE-COPY-EMITS` on a single
emit does not by itself separate "fresh mapping" from "fresh native code". The follow-up is one more
step, not another design: tier the private copy. If it then fails, the fault is in what tiering
produces; if it never does, it is in the shared image or its mapping. 🚨 **That step is not "call
`PrivateRoslynCopy.Emit` again".** It creates its own `AssemblyLoadContext` per invocation and unloads
it in `finally`, so N calls are N cold copies and measure the same tier-0 code N times. Tiering needs
ONE copy held loaded while the emit is repeated inside it, with the unload deferred to the end — a
second entry point on the same class, not a loop at the existing one.

🚨 **This also supersedes the split-arm `DOTNET_TieredPGO=0` run as the cheapest next measurement.**
That experiment needs ~5 events in the control arm for a one-sided Fisher *p* ≈ 2⁻ᵃ to mean anything —
~500 control runs at ~1 %/run, ~1000 runs total. Leg 5 asks the same question of the **next single
occurrence**, for one ~10 MB read on a path that is already dead.

##### Is this the same root cause as the #613/#1605 SIGSEGV? Consistent — not established

Both are on runtime **10.0.12**, `linux-x64`, and both are *"one value is wrong while everything around
it reads correct"*. But #1605 SIGNALS (a `SIGSEGV`, a `createdump` core, a zeroed MethodTable word on a
live object in `WKS::gc_heap::find_first_object` — see
[Debugging Native Crashes](/Doc/Architecture/DebuggingNativeCrashes)) and #890 never signals; and #890's
`READS-HEALTHY` + `flat=EMITS` say the object graph the writer is walking is intact, which is the
opposite of heap corruption. **Leg 5 is also the discriminator here**: `PRIVATE-COPY-EMITS` puts #890
in the compiler's own image and separates the two; `PRIVATE-COPY-THREW` leaves them joinable.

#### 2026-09-19 → 09-22 — the first four `compiler=` readings, and what they settle

Leg 5's closing condition was *"the reading on an occurrence"*. **Four** occurrences carried it inside
four days, all in MeshWeaver.Plugins `Plugin Catalog CI`, all the job
`portal-hosts (Hosting.Monolith.Test)`, all ending `exit 124` with no verdict — on four different
platform sets and four unrelated branches:

| occurrence | run / job | platform set (core) | `canary=` | `dissect=` | `flat=` | `compiler=` |
|---|---|---|---|---|---|---|
| 2026-09-19 08:22Z | [`35430730563`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/35430730563) / `105867058225` | `3.0.0-ci.8963` (`31be311dc`) | `BELOW-ROSLYN` ×52 | `READS-HEALTHY` ×52 | `EMITS` ×52 | `PRIVATE-COPY-EMITS` ×52 |
| 2026-09-21 13:36Z | [`35606133491`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/35606133491) / `106355181093` | `3.0.0-ci.9088` (`88cd4b7b4`) | `BELOW-ROSLYN` ×40 | `READS-HEALTHY` ×40 | `SAME-FRAME@…get_ContainingTypeDefinition` ×40 | `PRIVATE-COPY-EMITS` ×40 |
| 2026-09-21 22:41Z | [`35661949332`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/35661949332) / `106544668720` | `3.0.0-ci.9108` (`b1aa8a9e5`) | ×58 | ×58 | `EMITS` ×6, **then** `SAME-FRAME@…` ×52 | ×58 |
| 2026-09-22 11:37Z | [`35722501930`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/35722501930) / `106742555061` | `3.0.0-ci.9168` (`620a4893a`) | ×58 | ×58 | `EMITS` ×58 | ×58 |

**1. `PRIVATE-COPY-EMITS`, unanimously — four for four.** A second Roslyn, loaded from fresh bytes into its own
collectible context and never executed in this process before, emits the very source the shared copy
cannot — same process, same CLR, same heap, microseconds apart. So `BELOW-ROSLYN`'s closing sentence
is void on all three: the fault travels with **this process's copy of the compiler**, and the
`dotnet/runtime` venue is wrong. Every `BELOW-ROSLYN` earlier on this page is to be read as "not the
references, not the mappings and not the source", no more — which is what the leg-5 section said it
would take, now measured rather than predicted.

**2. `flat=` is a phase, not a property of an occurrence — and that settles an open contradiction.**
The 2026-09-21 22:41Z occurrence read `flat=EMITS` for its first six failures and `flat=SAME-FRAME` for the
following fifty-two, **in one process**. So the 2026-09-08 (`SAME-FRAME`) versus 2026-09-10 (`EMITS`)
disagreement recorded above is not two defects and not an unstable probe: it is one defect read at two
depths. It also retires *"the mechanism is confined to `GetConsolidatedTypeParameters`' recursion"* as a
general claim — true of the shallow phase only. Once it deepens, `public class MwFlatEmitCanary { }` —
one top-level, non-generic, member-less class, no recursion anywhere in the compilation — cannot emit
either, and the guard `AsNestedTypeDefinitionImpl` makes has read TRUE where it must read FALSE.

**3. The fault is ACQUIRED, and it deepens — neither is an inference.** In the newest occurrence
`OverlaySelfHealInstanceRecycleTest.OverlaidInstance_SelfRecycles_WhenTypeCompilesGreen` **passed** at
12:52:07.654Z, and what that test asserts is exactly the missing positive: a NodeType reaching
`CompilationStatus == CompilationStatus.Ok` *with a usable build*, whose instance then renders a
marker. So this process emitted successfully 33 seconds before its first poisoned emit at 12:52:40Z —
it did not start unable to emit, and no image or mount arrived broken. The 2026-09-21 22:41Z occurrence supplies
the other half from inside one process: `flat=EMITS` for six failures, then `flat=SAME-FRAME` for
fifty-two. **Acquired, then progressive.** That is the shape a tier-up produces and not the shape a
bad file produces, which is why the residual below is worth spending a measurement on.

**4. The pair is sharper than either half.** `SAME-FRAME` says the shared copy cannot emit the
smallest possible compilation; `PRIVATE-COPY-EMITS` says a cold copy of the same compiler can, then and
there. Of the three candidates leg 5 leaves open — the image, its mapping, or the native code produced
for it — only the third can get *worse while the process runs*. An image does not rot and a mapping
does not un-map itself six failures in. **The follow-up the leg-5 section already names is now the only
followable one: tier ONE private copy and re-emit inside it.** Nothing here yet excludes a corrupted
static reachable only from `MetadataWriter`'s call site, which is why that step is a measurement and
not a conclusion.

🚨 **Two things the obvious shape gets wrong.** *It measures nothing:* `PrivateRoslynCopy.Emit`
creates its own `AssemblyLoadContext` per invocation and unloads it in `finally`, so calling it in a
loop produces N cold copies — the same tier-0 code, N times — and can never tier anything. *And it is
the most expensive shape available:* `ProbeSharedEmitState` runs once per failed emit ATTEMPT and
`EmitToDiskWithRetry` makes `DiskEmitAttempts` of them per compile, so one occurrence is already
**58 probe runs across its 26 NRE compile failures** (measured 2026-09-22) — each one two ~15 MB
assembly loads and an unload. A loop at that call site multiplies that by the iteration count and
turns a suite that dies at the 900 s cap into one that dies there sooner with less printed. The
experiment is ONE copy held loaded across repeated emits, armed once per PROCESS by the first
`BELOW-ROSLYN` and read by the later ones — one pair of loads, N emits — and the cost model is part of
the change, not an afterthought.

**5. The cleanest control there is: the SAME job, re-run on the SAME head and the SAME set, passes.**
`35722501930` attempt 1 killed `portal-hosts (Hosting.Monolith.Test)` at `exit 124` with 58 canary
blocks. Attempt 2 of the same run — head `353b8137b` unchanged, `platform mount: set 3.0.0-ci.9168
(core 620a4893a)` unchanged, same runner pool — reported **`Test run summary: Passed! total: 813,
failed: 0`** with **zero** `canary=BELOW-ROSLYN`, in 14 min against the 900 s cap. One comparison
excludes the pull request's diff *and* the platform set *and* the content of the suite, because none
of them changed between the two attempts. 🚨 It is also the reason this failure mode is so expensive
to read: a re-run clears it, which makes it look like a flake to re-run and like the PR's fault to
anyone who only saw attempt 1. It is neither — it is a process that stopped being able to emit, and
the next process did not.

**6. The platform set is not the variable — the population says so too.** The four occurrences sit on
four different sets, and
`git diff 6b3fda2a4..620a4893a -- src/MeshWeaver.Compiler src/MeshWeaver.Compiler.Pipeline` is **empty**
across the pair that brackets the newest of them; `Microsoft.CodeAnalysis.CSharp` (5.9.0) and
`global.json` are unchanged over the same range. A pass-then-fail across a ceiling move is therefore
not evidence about the ceiling — measured on PR #2231, which ran the same suite green
(`total: 813, failed: 0`, run `35700505749`, set `3.0.0-ci.9141`) four hours before it was killed at
`3.0.0-ci.9168` with no diff of its own in between.

**7. The rate, with its denominator, and why `main` cannot supply the control.** Since
2026-09-19T00:00Z the unit ran **201** times across the workflow: 153 `success`, 39 `cancelled`
(superseded pushes), 1 still running, **8 `failure` — of which 4 are this defect** and the other 4
carry no `canary=` and no `exit 124` at all. Over the narrower 2026-09-21T00:00Z window it is 102
executions and 3 of 3 failures. 🚨 A `cancelled` shard can *carry* the defect (this thread's
2026-09-12 correction is exactly that mistake), so the 22 cancelled of the narrow window were read
rather than assumed: 18 logs clean of both `canary=BELOW-ROSLYN` and `PROCESS CANNOT EMIT`, 4 with no
retrievable log ⇒ **3 of 96 determined, 6 undetermined there**. The rate is a floor either way.
🚨 **And all 201 are `pull_request` runs.** The unit was **not selected on `main` once** in four days
(main's `portal-hosts` units were `Kernel.Test`, `network-133`, `Json.Test`, … — measured on runs
`35719210050` and `35712737331`). So "it passes on `main`" is a **zero denominator, not a green**, and
a single local re-run on `main` cannot supply the control either: at ~2 % per run it comes back clean
whether or not the defect is live, which is a control that cannot fail. **The population across
unrelated branches is the control**, and it attributes the failure to no pull request. The four branches —
`fix/4740-plugins-runner-timeouts`, `fix/incident-fold-dedupe`, `fix/hosting-bake-probe` and
`fix/ai-stream-cancel` — share nothing but the defect.

**8. Not observed in core's own CI in the same window — on a denominator too small to mean much.** The
24 `MeshWeaver Build and Test` runs since 2026-09-20 carry 13 failed jobs between them, and none of
those logs contains `PROCESS CANNOT EMIT`, `canary=BELOW-ROSLYN` or `exit 124`. Read it as
*localising the observation*, not as an exoneration: 13 failures is thin, and core's suites do not
drive in-process NodeType compilation at anything like the volume of the Plugins Monolith unit, so a
zero here is close to what a healthy world and a sampling miss would both produce.

**9. What kills the job is arithmetic, not a wedged test.** There is no hanging test to name. From the
first poisoned emit every compile-gated assertion spends its entire window and then fails — on
2026-09-22, 11 tests failed and 9 of them burned a full 50 s / 60 s / 90 s / 120 s window — so the
900 s cap is spent on **138 recorded test starts** (two instruments agree: 138 `TEST_START` events and
136 per-test log files in the straggler artifact) out of the **813** the suite totals when healthy. The last test
to *start* (`NodeTypeRecompileAlcLeakTest.RecompilingANodeType_ReleasesEverySupersededLoadContext`,
13:05:33Z) was 24 s into a 120 s window when `SIGTERM` arrived; it was not stuck. Read `exit 124` here
as *"the process stopped being able to emit at 12:52:40Z"*, and look for the first `PROCESS CANNOT EMIT`,
never for the last test name.

**10. The straggler capture is not a lead on this.** `0 UNHANDLED, 120 first-chance` is exactly what the
design produces, and neither half points anywhere: `TeardownStragglerCapturer` *was* loaded — its module
initializer ran, which the 120 records prove — but its first-chance filter is
`IsTeardownDisposedStraggler` (the disposed-service-scope and `MemoryCache` shapes only), so an emit `NRE`
was never eligible; and the `NRE` is **caught** in `EmitPipeline.EmitCompilationToDirectory`, stamped
with the canary verdict and turned into a compile failure on the node, so it never reaches
`AppDomain.UnhandledException`. All 120 records on 2026-09-22 were `ObjectDisposedException`, zero were
`NullReferenceException`.

🚨 **Record-keeping correction:** the recurrence comment of 2026-09-21 cites run `35661935491`; that run
carries no `Hosting.Monolith.Test` job. The occurrence is job `106544668720` in run `35661949332`.

#### 2026-09-23/24 — three occurrences on `main`, one onset position, and the capture that reads the code

The first readings from `main` ([#5212](https://github.com/Systemorph/MeshWeaver/issues/5212)), and
the first outside `Hosting.Monolith.Test`: MeshWeaver.Plugins `Plugin Catalog CI`, job
`portal-hosts (network-133 · leg 4/8)`, suite `MeshWeaver.PluginCatalog.Test`, runtime **10.0.12**
`linux-x64`, Roslyn 5.9.0.

| run / job (attempt 1) | platform set (core) | `canary=` | `dissect=` | `flat=` | `compiler=` | first poisoned compile |
|---|---|---|---|---|---|---|
| [`35906530904`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/35906530904) / `107342449379` | `3.0.0-ci.9263` (`9a61fed96`) | `BELOW-ROSLYN` ×43 | `READS-HEALTHY` ×43 | `SAME-FRAME@…` ×43 | `PRIVATE-COPY-EMITS` ×43 | `Widget/Thing`, 2026-09-23 19:34:34Z |
| [`35974400848`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/35974400848) / `107555406130` | `3.0.0-ci.9287` (`bf5ac8552`) | `BELOW-ROSLYN` ×43 | `READS-HEALTHY` ×43 | `EMITS` ×43 | `PRIVATE-COPY-EMITS` ×43 | `Widget/Thing`, 08:45:39Z |
| [`35985209459`](https://github.com/Systemorph/MeshWeaver.Plugins/actions/runs/35985209459) / `107589527570` | `3.0.0-ci.9296` (`8d3fd9f5d`) | ×41 | ×41 | `EMITS` ×41 | ×41 | `Widget/Thing`, 10:27:55Z |

Each attempt 2 passed on the same head and platform set as its own attempt 1. The stack is byte-identical to every earlier
occurrence: `FullMetadataWriter.CreateIndicesForNonTypeMembers` → `getConsolidatedTypeParameters`
**twice** → `NamedTypeSymbol.ITypeDefinitionMember.get_ContainingTypeDefinition`. Two recursion
frames means the writer walked `Inner` → `MwEmitCanary` and the guard admitted the TOP-LEVEL type.

**The denominator.** 87 executions of that job from 2026-09-23T00:00Z to 2026-09-24T14:00Z (all
attempts, every event; 84 of them ran `PluginCatalog.Test`), **3 carry the canary** — ≈3.5 % per
execution of this one leg, against ≈2 % per execution measured for
`Hosting.Monolith.Test` on 2026-09-22. The two newest `main` runs at the time of writing
(`36002604963`, `35997990577`) are red for unrelated reasons and carry no canary.

**The whole workflow over the same window.** Every non-success job of every `Plugin Catalog CI`
attempt from 2026-09-23T06:46Z to 2026-09-24T14:00Z (1,060 job logs read) carries **six** occurrences:
the three above, and three in `portal-hosts (network-133 · leg 1/8)` — `Hosting.Monolith.Test`, the
suite of every earlier occurrence — runs `35828369047` (`main`), `35846873901` and `35858189010` (pull
requests), first poisoned compiles `TestData/UploadLegWedgeType`, `TestData/SatisfiedType`,
`TestData/SatisfiedType`. Four of the six are on `main`.

**One onset position, three times.** The test order is deterministic, and in ALL THREE occurrences the first
poisoned emit is the same test start of the leg (the 155th in its trace) — `RetiredNodePruneTest.SharedSourceChange_…` compiling
`Widget/Thing` — after `CommercialPackageAuthorizationTest`'s three 15 s waits. Earlier emits in the
same host succeeded (`PluginDependencyOrderTest.ADependentsSource_CompilesAgainstTheTypeItsDependencyShips`
asserts `CompilationStatus.Ok` and passed ~2 min before onset), so this is the ACQUIRED shape again (checked on the 10:27 host).
What the position does and does not say: the same workload, in the same order, poisons roughly one
process in 29 and not the rest. So the outcome is not determined by the workload's content or
order ALONE — some condition is decided **per process** — while the fixed position may well be the
deterministic trigger that exposes it once a process carries that condition.

**A per-process emit harness does not reach it either.** The 2026-09-10 local negative ran 800,000
emits in ONE process per architecture — one draw of whatever is decided per process. Re-run as a
POPULATION instead (osx-arm64, runtime 10.0.11, the pipeline's own options — `ConcurrentBuild` off,
`DocumentationMode.Diagnose`, portable PDB + XML doc — six shapes including `EmitCanarySource` and
`FlatCanarySource`, semantic-model traffic before each emit, collectible load/unload every 7th emit, 4
threads): **≥600 processes × 1,500 emits, 0 occurrences**. At the leg's ≈3.5 % that would have been ≈21;
so the emit loop plus its own binding traffic does not reach the state, and the missing ingredient is
in what the mesh host does besides emitting.

**Why the evidence now points at the tier-1 code of the guard's call path — a hypothesis, stated as
one.** Everything measured fits one mechanism and nothing measured contradicts it:

- the fault is per-process at a fixed workload (above) — dynamic-PGO class profiles are collected by
  racy, randomly-sampled probes, so the *shape* of the tier-1 code differs from process to process;
- it is ACQUIRED after successful emits (checked on the 10:27 host) and it DEEPENS (`flat=EMITS` →
  `SAME-FRAME` inside one process on 2026-09-21), which is what successive methods reaching tier 1
  produce;
- a fresh private copy of the compiler emits the same source in the same process — that copy runs
  cold tier-0 code;
- `dissect=` reads correctly when the getter is called directly — a different call site, a different
  compiled copy of the same logic.

Locally, the tier-1 listing of `NamedTypeSymbolAdapter.AsNestedTypeDefinitionImpl` — which the JIT
names `NamedTypeSymbol:AsNestedTypeDefinitionImpl`, because in a Release Roslyn the adapter is a
partial of `NamedTypeSymbol` rather than a separate type — inlines
`SourceMemberContainerTypeSymbol.ContainingType` (`_containingSymbol as NamedTypeSymbol`) behind a
guarded-devirtualisation check AND a profile-guided cast expansion that hard-codes the likely
container class's `MethodTable` — exactly the read the guard makes, specialised by exactly the data
that varies per process. That is **not** evidence that this code is wrong on CI (the local listing is
correct), and it does not exclude a runtime fault that corrupts one compiled body. It is the reason
the next occurrence must carry the code.

🚨 **The capture — what the next occurrence carries.** MeshWeaver.Plugins'
`scripts/portal-hosts-run-suites.sh` sets, for every suite it runs:

```text
DOTNET_JitStdOutFile=<suite>/bin/Release/net*/test-logs/jit-890-listing.log
DOTNET_JitDisasm=AsNestedTypeDefinitionImpl *getConsolidatedTypeParameters*
  Microsoft.Cci.FullMetadataWriter:CreateIndicesForNonTypeMembers
  Microsoft.CodeAnalysis.CSharp.Symbols.NamedTypeSymbol:*ContainingTypeDefinition
  Microsoft.CodeAnalysis.CSharp.Symbols.SourceMemberContainerTypeSymbol:get_ContainingType
  Microsoft.CodeAnalysis.CSharp.Symbol:get_ContainingType
```

`JitDisasm` works on release runtimes and prints every tier the JIT produces for those six methods
(Tier0, Instrumented Tier0, Tier1) with its PGO kind and its inlinees — ≈240 KB for 20,000 emits
locally. It is written on EVERY run — a green run pays the JIT's listing work and the local write for
those six methods' few compilations (≈18 listings per host), which is small but not zero — and it sits
in `test-logs/`, which the collect step uploads **only when a suite failed**, so artifact storage is
spent only on a red run, and the `teardown-stragglers-*` artifact of the next occurrence holds the
exact native code that answered the guard. 🚨 Class-qualified patterns need the **namespace**:
`NamedTypeSymbol:*ContainingTypeDefinition` matches nothing, measured. The listings the private copy
compiles after the fault are Tier0 and come AFTER the shared copy's; read the last `(Tier1)` listing
of each method before the first `PROCESS CANNOT EMIT`.

How to read it: in the failing host's last Tier1 `AsNestedTypeDefinitionImpl` (or the caller it was
inlined into), follow the `ContainingType` null test. Correct code leaves the guard on the null
branch for a container whose `MethodTable` is a namespace symbol; a listing in which that branch is
unreachable, or which returns the container itself, is the defect in one screen and a
`dotnet/runtime` report with its own repro. A listing that is correct excludes the codegen hypothesis
for that occurrence and sends the search to the runtime state under it.

**One more reading, and why it is not yet a lead.** In the 10:27 occurrence, 51 s before onset, a
compile of `BulkPack/Thing` whose test was already tearing its mesh down reported `Could not load type
'Thing' … because the format is invalid`. That text is also the documented shape of a load into a
collectible context that is being unloaded (the pin section below), the 08:45 occurrence has no such
line (its fault budget was suppressing records in the same window), and a single instance is a
single instance. Recorded so the next occurrence is checked for it, not concluded from.

**Not established.** Whether production replicas ever reach this state: a `Logs` read of
`PROCESS CANNOT EMIT` over the last 3 h on the control instance returned 0 with no positive control, and the
3-day and 12-hour reads on the control and public instances were refused by Loki (timeout, then `429`). The
per-process rate above is a test-host rate and says nothing about a portal either way. Nor is the
harness null a statement about `linux-x64`: it ran on arm64, and a codegen hypothesis is
architecture-specific.

#### The defect, in one listing — the JIT drops the `isinst`, and Tiered PGO off removes it

The capture above was finally read on core, where a workload change made the condition frequent:
the class split that #6128 shifted moved `InstallNeverInheritsRepoCompileVerdictTest` into
`Memex.Portal.Shared.Test` part 1/2, behind the stand-in emits of `ModulePlatformMemberLinkTest`,
`ModuleLinkVersionTest` and friends. From then on that part poisoned in **4 of 12** `main` runs
(`InstallNeverInherits…` and both `ModulesUpdateIndependentlyOfThePlatformTest` cases, or the whole of
`ModuleLinkVersionTest` when the onset came earlier) — no diff in those pull requests was involved.

**The reproduction in CI's own shape** (experiment branch `exp/890-tieredpgo-split-arm`, run
[`37647154163`](https://github.com/Systemorph/MeshWeaver/actions/runs/37647154163)): the very
`build-output-3` artifact of a poisoned pull-request run, part 1/2 launched exactly as the shard launches
it (`dotnet Memex.Portal.Shared.Test.dll -class …`), 14 runners per arm, on whatever `ubuntu-latest` hosts
GitHub assigned (EPYC 7763 without AVX-512, EPYC 9V74/9V45 and Xeon with it):

| arm | poisoned | clean |
|---|---|---|
| defaults + `DOTNET_JitDisasm` capture | **4** | 10 |
| `DOTNET_TieredPGO=0` | **0** | 14 |
| the FIX build (#6254's own `build-output`, Tiered PGO off from its runtimeconfig, no env knob; run [`37652533236`](https://github.com/Systemorph/MeshWeaver/actions/runs/37652533236)) | **0** | 14 |

Off against on is therefore 0 of 28 against 4 of 14 (one-sided Fisher *p* ≈ 0.009). In the fix build's
listing, Tier-1 `AsNestedTypeDefinitionImpl` carries no profile data and does not inline
`ContainingType` at all: it makes the virtual call, whose standalone body casts. With no guarded inline,
the cast has nothing to be dropped from.

**And the mechanism, 14 of 14.** The Tier-1 listing of
`NamedTypeSymbol:AsNestedTypeDefinitionImpl` inlines `SourceMemberContainerTypeSymbol.ContainingType`
(`_containingSymbol as NamedTypeSymbol`) behind a guarded devirtualisation. In all **10** clean hosts the
inlined body keeps the cast — a likely-class compare, then `CORINFO_HELP_ISINSTANCEOFCLASS`. In all **4**
poisoned hosts it is gone:

```text
G_M000_IG07:
       mov      rax, gword ptr [rbx+0x38]     ; _containingSymbol, NO isinst
       jmp      SHORT G_M000_IG04             ; → test rax, rax / jne: "is nested"
```

So for a top-level type the namespace container reads as a non-null containing type, the guard admits
it, and `get_ContainingTypeDefinition` — whose own, separately compiled `ContainingType` still casts —
returns null and the writer dereferences it. That one listing explains every reading this page
collected: `dissect=READS-HEALTHY` (a direct call goes through the correct standalone method),
`flat=SAME-FRAME` (one member-less top-level class is enough), `compiler=PRIVATE-COPY-EMITS` (a cold copy
runs tier-0 code), the acquired onset (the method reaches tier 1 after enough emits) and the per-process
lottery (which code tier 1 produces depends on the profile that process collected). It is independent
of the ISA (both VEX and EVEX hosts poisoned). The standalone `ContainingType` in a poisoned host still
casts, so this is the inliner's copy only. *Why* the cast is folded is not established — the listing
shows the result, not the JIT phase; the profile-driven cast expansion is the suspect, because the
dropped cast and the surviving one differ only in which PGO data fed them.

**The remedy is the supported runtime switch, at the narrowest place that covers every compiling host:**
`<TieredPGO>false</TieredPGO>` in the root `Directory.Build.props` (every executable under `src/`,
`tools/` and `memex/`, including the bake host `mw-plugin-test`) and in `test/Directory.Build.props`
(which does not import the root). It reaches the runtime as `System.Runtime.TieredPGO: false` in each
host's runtimeconfig — the file a `dotnet <name>.dll` launch reads, which is how CI's shards start
hosts. Two guards pin that it arrives, one per props file: `TieredPgoIsOffInEveryCompilingHostTest`
(a test host, `test/Directory.Build.props`; negative control: a build with `-p:TieredPGO=true` fails
both of its assertions) and `BakeHostRunsWithTieredPgoOffTest` (the runtimeconfigs of `mw-plugin-test`
and `mw-combo-verify`, which inherit the root; negative control: deleting the root property alone turns
both cases red while the test tree's copy stays). This is a workaround for a runtime defect, stated as
one: the defect is in the .NET 10 JIT, not in this repository, and the switch is removed only with a
measurement on a runtime that fixes it — the arm above, re-run. The portal hosts live in
MeshWeaver.Plugins and need the same property there.

**The environment half — policy [`tiered-pgo-off-5212`](../PolicyNotProse), tracked in
[#5212](https://github.com/Systemorph/MeshWeaver/issues/5212).** The runtimeconfig property reaches only
hosts BUILT from this tree at or after the commit that added it; a satellite lane runs the tester and the
portal image at whatever pin it holds, and the portal hosts are built in MeshWeaver.Plugins. So the same
switch is also set as `DOTNET_TieredPGO=0`, which the runtime reads from the process environment and which
wins over the runtimeconfig:

- **Core CI** — job `env` on the `test`, `doc-gate` and `platform-compat` jobs of `dotnet-test.yml`.
- **Satellite lanes** — job `env` on `node-repo-compile-check` (its `dotnet build` compiler server),
  `node-repo-gate` (`gate`), `node-repo-module-pack` (`build-workspace`, `pack`, `tests`) and
  `node-repo-publish-bake` (`publish-bake`), plus `-e DOTNET_TieredPGO=0` on every `docker run` that
  emits, because the runner's environment does not cross into a container.
- **Portals** — `DOTNET_TieredPGO: "0"` in each portal Deployment record's `extraPortalConfig`, rendered by
  the chart into the `memex-portal-config` ConfigMap (fed to the container through `envFrom`) only when the
  key is present. A record change reaches a running instance only through a Reconcile, and only on the
  next process start.

Every one of these carries a comment naming #5212 and is removed when the runtime fix ships, together with
the runtimeconfig property — after the split arm above is re-run on that runtime.

### Framework-version freezing

A compiled NodeType DLL references the MeshWeaver framework assemblies present
at compile time. When MeshWeaver is **redeployed at a new version**, those
assemblies change and the cached DLL may be ABI-incompatible — so a release is
only usable while the framework version matches.

> 🚨 **The key is the platform COMPATIBILITY KEY now** (policy `platform-backwards-compatibility`).
> `RunCompile` stamps `CompiledFrameworkVersion` with `c<major:D3>e<epoch:D3>` (e.g. `c003e001`) —
> stable across every platform build of one major and one declared epoch — and
> `CompiledPlatformVersion` with the producing platform build (the floor). A platform roll within
> the epoch therefore recompiles NOTHING; bytes a NEWER build produced are refused by an older
> replica, which YIELDS rather than re-keying the record backwards. The per-build identity the rest
> of this section describes is still resolved — as `FrameworkBuildIdentity.BuildProvenance`,
> provenance only, logged and recorded but never deciding. 🚨 **A developer who changes the skeleton
> generator or any toolchain-generated compile input in a way that must invalidate compiled bytes
> BUMPS THE EPOCH** in `src/MeshWeaver.Compiler/platform-compatibility.json` and declares the break
> there (see [Module Versioning](../ModuleVersioning) → "A DECLARED BREAK") — the per-build MVID no
> longer does it for them.

`RunCompile` stamps `NodeTypeDefinition.CompiledFrameworkVersion` with
`NodeTypeCompilationHelpers.FrameworkVersion` on every success. The PROVENANCE identity described
below is resolved once per process (`FrameworkBuildIdentity.BuildProvenance`,
[#1660](https://github.com/Systemorph/MeshWeaver/issues/1660) WS3):

- **Hosts with a surface manifest** (the portals and the CI bake host, which
  build with `MeshWeaverSurfaceManifest=true`) — the **API-surface identity**
  `s<hash>`: per compile reference, the SHA-256 of its *reference assembly*
  (the compiler's own definition of the API surface — byte-stable under
  body-only and private-member edits, changed by any surface change), hashed
  over the canonical content-surface set, with the generated-input-shaping
  exceptions contributing their full implementation MVID: the toolchain roots
  `MeshWeaver.Compiler` (THE compile toolchain since #1707 — skeleton
  generation, source-query resolution, include shaping, aggregation, options,
  generator execution, emit) and `MeshWeaver.NuGet` (the `#r "nuget:"`
  parser/resolver), plus their computed MeshWeaver dependency closure — the
  toolchain calls into what it links, so a body-only change in a closure member
  (Mesh.Contract, ContentCollections, …) must recompile content too.
  "Rebuild only when we need to": an internal-only
  framework release keeps the identity, so every cached and CI-published build
  stays valid; a breaking surface change mints a new one, and the CI bake for
  the new surface seeds at boot instead of recompiling per pod.
- **Manifest-less CI processes** (test hosts) — the **commit identity** `g<sha>`
  stamped as `AssemblyMetadata("MeshWeaverFrameworkIdentity")` by
  `Directory.Build.props` (CI compile inputs are commit-deterministic — no run
  number or timestamp reaches any compiled attribute). Kept everywhere as
  logged PROVENANCE.
- **Manifest-less local builds** — the identity anchor's **MVID**
  (`MeshWeaver.Compiler.dll`; a content hash of the compiled module, no stamp
  present). Content-exact for a dirty working tree — stable across rebuilds
  that don't change the toolchain's bytes, changed whenever they do. Note that
  every host compiling against a *persistent* assembly store (the portals, the
  CI bake host, mw-plugin-test) ships a surface manifest and resolves the
  surface identity even locally — the MVID fallback governs test hosts and
  ad-hoc tools.

On a framework-version mismatch the NodeType recompiles and **mints a new release**
for the new framework. The old release is left intact as history so instances still
loaded on it keep running until they cycle.

### 🚨 ONE POD BAKES — and cluster membership, not a clock, decides when another may take over

Rule 3 makes every pod on a new image discover the same framework-stale cache at once. The cache is
shared but the *decision* to rebuild is per-process, so with `maxSurge` during a rollout — or any
`replicas > 1` — every replica independently starts the same sweep over the same NodeTypes into the
same volume. That is not merely duplicated work: it is concurrent cold Roslyn compiles of the SAME
type, which is precisely the storm the sequential, dependency-ordered sweep exists to prevent (four
of them on the control instance, 2026-07-28 04:05, dropped six plugin roots to the "did not settle" overlay and
needed a scale-to-zero).

Coordination is the **build protocol**: candidates register a claim on the `Admin/Build` node and its
own hub grants exactly one, while everyone else waits on the per-fingerprint GO. There is no lease
file any more — [BuildCoordination](/Doc/Architecture/BuildCoordination) is the mechanism, and its
"[Who becomes the build master](/Doc/Architecture/BuildCoordination#who-becomes-the-build-master)" section carries the
takeover rule: **cluster membership decides, not a clock** — gone → take over immediately, alive →
never take over however old the heartbeat looks, unknown → the `ClaimStaleAfter` fallback for hosts
with no cluster.

**What the claim does NOT fix.** `NodeTypeBatchBake.WriteStamp` is a read-modify-write at
`NextVersion`, and the monotonic write guard bounces the loser (`compile-state stamp … was REFUSED`),
so the bytes land on the share while the record does not name them. The claim removes one of the
two writers that can race there — a second baker — but the other is the type's OWN per-node hub,
which stamps compile state from the activation path, the sources watcher and the release watcher, and
is legitimately live while a batch bake runs. The loser's outcome is already correct: the bytes are
durable and content-addressed, the record stays pending, and the level-triggered probe (which asks
the STORE, not the record) re-bakes and re-stamps on the next pass.

### 🚨 That means one whole GENERATION of assemblies per deploy — and the store never removed one

`FileSystemAssemblyStore` keys every file `v{version}-{frameworkTag}-{contentHash}.dll`, where the
tag is the first 8 chars of the framework version. That tag is what stops a new image loading the
previous image's bytes (`BadImageFormatException` → failed grain activations → a portal-wide wedge,
prod 2026-06-20) — so a **fresh set of files for the whole fleet on every published build is
correct**, and making the tag stable is not the fix.

What was missing is anything that ever removes an old set. Measured on the control instance 2026-08-12:

| | |
|---|---|
| DLLs under `/data/assembly-cache` | 7817 |
| distinct framework generations | 93 |
| size | 3.2 GB of a 16 GiB share |
| **loadable by the running image** | **83 files — 1%** |

The share is not private to the compiler. `/data` also holds the **DataProtection key ring**
(`/data/dataprotection-keys`), the NuGet package cache and the Graph storage base path, so filling it
is not a contained failure: key persistence and the compile cache fail together, and a full SMB share
reports write failures far from their cause.

#### What proves a generation is unreferenced

Not its age, and not a count. A pod's generation is fixed for its whole life (it is its image's
MVID), and a fully warm pod can go days without touching the share — so **file age says nothing at
all about whether a generation is in use**, and a count is blind to a pod that has not rolled inside
the window.

The proof is a **live claim**. Every process that owns a filesystem assembly cache re-asserts
`{root}/.generations/{tag}/{holder}` on an interval, and a generation any live claim names is never
collected. The claim's instant is written into the file's **content**, not its last-write metadata:
SMB metadata caching can report a timestamp that is stale while the holder is alive, and a
falsely-stale claim is the one misreading that deletes a live generation.

Every rule is a KEEP rule and they are ORed — a generation survives if **any** holds:

| Keep rule | Covers |
|---|---|
| it is the sweeping process's own framework | a failed claim write must never let a pod delete what it is loading |
| a claim younger than `ClaimTtl` (24 h) names it | another pod is still running that image |
| it is among the `KeepGenerations` (3) most recently written | rollback headroom — and the rollout that first introduces claims, where the outgoing image is not asserting one yet |
| its newest file is younger than `MinimumAge` (at least 30 d) | preserve 30 days of history regardless of newer generation count; configuration may extend but cannot shorten this floor |

Anything the sweep cannot attribute to a generation — the claim files, an untagged pre-2026-06 DLL,
any foreign file — is counted and **never deleted**, and any error reading the tree or the claims
**aborts the sweep with nothing collected**. Note the polarity: the coordination path around the bake
(the build-protocol claim) fails **open**, because being wrong there costs duplicated work; this one
fails **closed**, because being wrong here deletes an assembly a live pod is about to load.

Deletion is **off by default** (`AssemblyCache:Retention:Delete`). Until it is armed the sweep
measures the cache and logs exactly what it would remove — which is the evidence a deployment should
arm it against.

Code: `AssemblyCacheGenerations` (`src/MeshWeaver.Graph/Configuration/AssemblyCacheRetention.cs`),
wired by `AddAssemblyCacheRetention` (`src/MeshWeaver.Hosting/AssemblyCacheRetentionHostedService.cs`).
`BlobAssemblyStore` is unaffected: it keys `v{version}` with no framework tag, so a new image
overwrites rather than accrues.

#### 🚨 The cache grows on a SECOND axis, and generation retention is blind to it

Generations are one axis. The other is **per-type version accumulation *inside* one generation** —
one dll/pdb pair per recompile, forever, every file carrying the same tag. Measured on the public instance
2026-08-22, when the 16 GiB `/data` PVC hit 100% and every NodeType recompile failed with
`No space left on device` (surfacing four steps away as `compilationStatus: Error`, while the
migration pod crash-looped 66 times):

| | |
|---|---|
| files in `Store_Plugin`'s directory alone | **4,184** (`v100` … `v8800+`, since June) |
| framework generations they span | **one** |

Keeping three *generations* of that shape still keeps ~12.5k files, so no setting of
`KeepGenerations` could ever have been the answer. The collector for this axis is therefore in the
**writer**: after `FileSystemAssemblyStore.PutWithLocation` publishes a new version it prunes that
type's directory to the newest `KeepVersionsPerType` versions (default **3**, override
`AssemblyCache:Retention:KeepVersionsPerType`). The pass that made the directory grow is the one
that trims it, so nothing has to walk the tree to discover the growth.

**Why this one may delete on defaults while the generation sweep may not.** Different worst cases:

| | generation sweep | per-type eviction |
|---|---|---|
| removes | a whole framework generation | older versions **within the writer's own generation** |
| whose bytes belong to | possibly **another image**, on another live pod | this image |
| worst case of a wrong answer | `BadImageFormatException` → failed grain activations → portal wedge | a cache **miss** → `TryGetAssemblyPath` returns null → activation recompiles |
| therefore needs | a live **claim** before deleting; armed by an operator | nothing beyond staying inside its own tag |

Eviction never crosses the tag boundary, only removes names
`AssemblyCacheFileName.Parse` attributes to this store (so `.tmp-*` leftovers, bake leases, claim
files and pre-tag legacy DLLs are untouchable), never removes the file it just wrote, and treats a
delete that throws as "leave it alone" — a file that will not unlink is one something is holding.
Both collectors share that one parser deliberately: two collectors disagreeing about which names this
store wrote is how one of them would remove a file the other treats as foreign.

### 🚨 In-MEMORY generations accumulate the same way — a superseded build stays ROOTED while any instance serves it

The store section above is about disk; the same generation arithmetic plays out inside every
process that hosts instance hubs, and there the unit is an **AssemblyLoadContext**. Every publish
of a usable build mints a new collectible ALC; *collectible* only means "may unload once nothing
roots it" — and a serving instance hub roots the build it bound. The stale-build banner ("a newer
build of this type is available — Recycle") deliberately leaves every instance on its old build
until a human clicks, so in a sync-heavy window each publication wave stacks one more full
assembly generation — types × Roslyn artifacts — onto the silo hosting the type hubs. The
eviction fix on the compile path (#605) cannot free any of it: eviction drops the store's
reference, not the instance's.

Measured, 2026-08-25 (issue #2194): two of the public instance's silos flat at 2.7–4.5 GB for five hours, then
a hard inflection the moment the first scheduled bake tick after a framework-pin bump published a
full-catalog rebake, followed by five content merges — six publication waves in four hours. The
two type-hosting silos climbed ~2.5 GB/h to 17–20 GB and four cores of GC; every other replica
stayed ≤3.6 GB. Nothing intervened: no OOMKill (the pod limit was never reached), no probe
failure (after startup, readiness and liveness both watch `/alive`, a process-up check a
thrashing pod still answers), no alert — the pods served hung requests as Ready for 3½ hours
until a human read `kubectl top`. The same stranded instances also produced the visible half:
old and new assemblies serving side by side (`$type` registration mismatches), pages wedged until
the type and instance hubs were recycled by hand.

The missing piece is **convergence**, and it is policy, not plumbing. What that default costs a
reader who has just rolled a fix — and the update contract for what a recycle binds (the newest
build the record names, by content hash and MVID; the old build keeps serving until the dispose) —
is [Stale State Until a Recycle](/Doc/Architecture/StaleStateUntilRecycle).
`Modules:AutoRecycleOnStaleBuild` (#2192, default **off**) turns the banner's offer into an
automatic self-recycle — when a NodeType publishes a usable build whose assembly differs from the
one an instance bound, the instance posts its own `DisposeRequest`, re-activates on the new
build, and the superseded ALC unroots and collects. Anywhere the catalog updates itself — every
self-updating portal — leaving the key off means choosing the accumulation above; #2194 tracks
the prod enablement. The structural end state is stronger still: DLL-only module adoption
("never ship uncompiled state") removes in-portal recompilation altogether, so a publication
wave costs an assembly load instead of a Roslyn generation.

> 🚨 **Convergence is the missing piece for the mechanism above, and it is not the whole story —
> measured 2026-09-04.** The spiral recurred on 09-03 with `Modules:AutoRecycleOnStaleBuild` live
> on both production namespaces. Counted over one replica's entire 28-hour life (186 137 lines,
> with `info:` confirmed shipping): **zero** `Stale-build offer:`, **zero** `Stale-build
> convergence:`, **zero** `self-heal recompile`, **zero** `BatchBake:` — no build was ever
> superseded, so convergence had nothing to converge, while the managed heap still grew from
> 6 856 to 10 065 MB across **267 gen2 collections**. Two things the paragraph above does not
> cover were doing it instead: **no hub or grain deactivates at all** (`deactivating: reason=` is
> 0 across five replicas and 514 687 lines), so the *lifetime* ALC lease an instance hub takes is
> never released; and replicas boot having adopted as few as **8 of 377** dynamic NodeTypes, so
> the other 369 each pay a Roslyn compile on **first access** and pin it — the same accumulation
> as a publication wave, arriving as a drip and driven by bundle coverage rather than
> supersession. Note also that "no OOMKill (the pod limit was never reached)" above understates
> why: the GC's own hard limit is 75 % of the container limit, so the runtime defends memory with
> a sustained 0.66 GC pause share rather than letting the kubelet restart the pod.
> [Why a GC-bound pod stays in rotation](../WhyAGcBoundPodStaysInRotation) has the full
> derivation.

**Triage fingerprint** — intermittent hangs while most requests succeed, on a portal that
recently synced or baked: suspect a degraded-but-Ready replica, not a global wedge. One or two
pods far above their siblings in BOTH memory and CPU in `kubectl top pods` is this incident
(a break-glass read — the per-replica sample is not on the Hosting API yet,
[OperatingFromThePortal](/Doc/Architecture/OperatingFromThePortal)); replace them with a `Restart`
`Hosting/InstanceAction` (the rolling restart grace-drains each pod and the Deployment replaces
it), and read #2194.

### 🚨 A THIRD root holds a generation, and neither eviction reaches it — the kernel's reference memo

`CompilationCacheService` evicts superseded `NodeAssemblyLoadContext`s, and
`Modules:AutoRecycleOnStaleBuild` converges the instances that root them. Both act on the ALC.
Neither touches the **native metadata mapping** a Roslyn `PortableExecutableReference` owns — and
`KernelScriptReferences.Materialized`, the process-global memo that makes ~350 script references
cost one materialization instead of one per kernel session (#2480 / #2578), was keyed by absolute
path with no eviction and no bound.

For framework assemblies that is exactly right: their paths are stable, so the key space is the
assembly set. For NodeType assemblies it is not a bound at all. `EmitPipeline.EmitToDiskWithRetry`
publishes every recompile into a brand-new `{nodeName}_{ticks}_{guid}/` directory that is never
reused, and the cell-surface seam (`KernelExecutor.EnsureCellSurfaceReferences`, #1649) feeds
exactly those paths in through `GetOrCreateFromFile`. `MetadataReference.CreateFromFile`
memory-maps the PE, and the entry survives **both** the ALC's `Unload()` **and** the file's
deletion — so one recompile of a `cellSurface: true` NodeType that any session had referenced left
one more mapping alive for the life of the process, in the same class of memory the eviction above
exists to reclaim.

The class doc's own NoStaticState compliance claim was half right and half wrong, and the half that
was wrong is the one the allowlist rested on. *"Holds no `Type`s and no AssemblyLoadContexts — it
can pin neither meshes nor collectible NodeType contexts"* is true of the **object graph**: no
managed reference into the collectible context is retained, which is why nothing here ever showed
up as a pinned ALC. *"Bounded by the set of assemblies on disk"* is true only if that set is
bounded, and for per-recompile release directories it is not. **The fix makes the claim true rather
than restating it**: a file that belongs to a COLLECTIBLE load context is materialized as an
ordinary, UNMEMOIZED reference whose lifetime is the caller's — for the cell-surface seam that is
the kernel SESSION, which already holds the generation's `CellSurfaceAssembly.Lease` and drops both
when the session dies. The memo keeps exactly the sharing it was written for, over stable paths
only, and `KernelScriptReferences.IsMemoized(path)` makes the bound assertable from a test — per
PATH rather than as an entry count, because the count moves with whatever else the shard loaded.

The same file carried a second generation-ambiguity: `TryResolveByIdentity` matched the live
AppDomain on **simple name only**, without the `IsCollectible` filter its sibling at
`MaterializeCurrentAssemblies` carries for a documented reason. Superseded generations linger in
`GetAssemblies()` until they are collected, so which one a script compilation got was whichever the
enumeration reached first — arbitrary, possibly stale, and indistinguishable from the current one
at the call site (the `CS0433`-between-two-generations shape). It now declines collectible
assemblies and answers `null`, which sends the caller to the sibling probe and then to Roslyn's own
resolver. A cell-surface set a session legitimately sees is declared per session and added to its
`ScriptOptions` explicitly, so it never needed this path.

### 🚨 A READ must never re-order generations — only a PUBLISH supersedes

`EvictSupersededContexts` is what bounds `_loadContexts` to the current generation per NodeType, and
its trigger used to be *"a path-keyed context was newly created"*. That is a proxy for *"a recompile
published"*, and it is wrong for every **reader**: an assembly-hydration scan of a package's SHIPPED
build (`GetConfigurationsFromExistingAssembly`) and a kernel session resolving a cell-surface pack
(`CellSurfaceAssemblyProvider`) both create a path-keyed context, and neither is evidence about
which build is current. Under the old trigger either would supersede the generation a concurrent
rebuild had just published.

That alone would be a correctness wart. What made it an outage-shaped defect is that `PinForScan`
**re-resolves** when a pin is refused — the recovery loop that exists so a transient supersession
cannot park a NodeType (#1151). The re-resolve created a context, and creating a context evicted the
peers. So two scans of two generations of ONE NodeType each destroyed the context the other had just
created:

| step | scan A (`pathA`) | scan B (`pathB`) |
|---|---|---|
| 1 | resolves → creates ctxA, evicts ctxB | |
| 2 | | resolves → creates ctxB, evicts ctxA |
| 3 | `Pin()` refused → re-resolves, evicts ctxB again | |
| 4 | | `Pin()` refused → re-resolves, evicts ctxA again |
| … | | |
| n | attempt 3 → `ObjectDisposedException` escapes | |

`CompileResultFromAssembly` catches that throw, records `CompilationStatus.Error`, and the watcher
**PARKS** the NodeType — a millisecond-wide race turned into `compile:Failed` for a package whose
source is fine. Measured as #4013: `PluginGateRunnerTest.SelfTypedRootWithStaleCompileStamp` (the
rebuild publishes while the shipped stale stamp is read — exactly two generations, exactly two
scans) failed **1 of 362** in a merge-queue group build whose PR run was 7 049 tests / 0 failed on
the same commit, dequeuing a documentation-only PR.

The fix names the trigger honestly. `ICompilationCacheService` now has two doors:
`GetOrCreateLoadContextForPath` is a READ and supersedes nothing, and `PublishLoadContextForPath`
supersedes — reached only through `PinForScan(..., publishesTheBuild: true)` from the post-emit scan,
the one moment a new generation actually exists. A **retry never supersedes**, whoever asked: a
recovery that destroys its peers is what turned one supersession into a ping-pong. The eviction now
fires where a generation is born rather than wherever somebody happened to ask for an unfamiliar
path.

🚨 **What the narrowed trigger costs — stated, not claimed away.** The key space that grows
*without bound* is the per-emit `{nodeName}_{ticks}_{guid}/` directory set, and every emit
publishes, so that half is evicted exactly as before. What is no longer evicted the moment it
appears is a generation a process only **hydrated**: an `IAssemblyStore` path is keyed
`v{version}-{frameworkTag}-{hash}.dll` and is content-addressed (one file per distinct build — it
was first-write-wins per version until 2026-10-03, see
[Stale State Until a Recycle](/Doc/Architecture/StaleStateUntilRecycle) → "The next activation binds
the newest build"), so a silo reading a build another silo compiled keeps the previous build's context until the NodeType hub disposes
(`UnloadNodeContexts`, which `Modules:AutoRecycleOnStaleBuild` drives on a stale build). That
residue is bounded by the number of distinct BUILDS one hub outlives — a same-version recompile of different bytes is its own build and counts — not by the emit count — and it is the
deliberate price of the correctness clause. A read that superseded would evict the CURRENT
generation's context and then re-create one under the same path, putting **two live ALCs behind one
file**: the two-generations split the section below is about, manufactured by the reclaim itself.

🚨 **What was NOT changed, deliberately.** The issue's suggested shape was *"treat an unloading
context as a cache miss in `Pin()`"*. `PinForScan` already does exactly that — twice — and the
residue was the exhaustion, not the refusal. Making `Pin()` itself succeed on an unloading context
would be the wrong repair in the other direction: `Pin()`'s two-state test and `IsClosedToLoads()`'s
three-state test answer **different questions** (*may I START a scan?* vs *may I LOAD inside a scan
I already hold?*), and both are right. With a pin outstanding, `Dispose` is provably still waiting,
which is why a LOAD is safe; with none, the drain may already be over, so a new scan would be the
`TypeLoadException '…format is invalid'` tear the pin exists to prevent. The refusal is the
contract; the recovery was the defect.

### 🚨 One build at two paths is ONE generation — a read reuses, it never duplicates

The "narrowed trigger" section above priced its residue at *generations a process only
**hydrated***, and pictured a foreign silo's build. It missed the commonest hydration of all: the
process's **own** publish. The post-emit scan publishes from the compile's
`{nodeName}_{ticks}_{guid}/` directory; `UploadToStoreIfNeeded` then copies those bytes into the
assembly store as `v{version}-{frameworkTag}-{hash}.dll`; and every instance activation resolves
the **store** path (`MeshDataSource` / `NodeTypeEnrichmentHelpers` →
`IAssemblyStore.TryGetAssemblyPath` → `GetConfigurationsFromExistingAssembly`). Two paths, one
generation. While reads superseded, that read quietly evicted the publish's context. Once they
stopped, every locally compiled generation got a **second collectible context over identical
bytes** — and the instance hub's lifetime lease (`LeaseNodeContexts`, which leases *every* context of
the NodeType) pinned both for the hub's whole life.

Measured by `NodeTypeRecompileAlcLeakTest.RecompilingANodeType_WithALiveInstance_StillReleasesSupersededContexts`
(MeshWeaver.Plugins, `Portal hosts (shard 3)`), which prints the file each live context was loaded
from:

| | contexts | loaded from |
|---|---|---|
| instance activated | 2 | `…/assembly-store…/AlcLeakTest_LeakType/v3-1a9794ba-dd22c75f5a55.dll` **and** `…/mesh-cache…/AlcLeakTest_LeakType_8df1004b5063522_…/AlcLeakTest_LeakType.dll` — the same build |
| after each of 3 recompiles | 3, 3, 3 | those two, plus the current emit |

Flat, not per-recompile — so not the unbounded curve the assertion's message describes — but a
doubled pin on every generation a live instance runs, in every monolith and on every replica that
compiles. The assertion (`≤ 2`: the current build plus the one generation the instance runs) was
right; the core change was wrong. Across the 42 shard-3 runs from 05:10Z to 11:32Z on 2026-09-11 it
failed **6 of 6** on core sets 8345/8350/8352 (all carrying #4017, `b128b804d`) and **0 of 36**
on sets 8323–8340; the same Plugins commit `401fcadb` passed at 09:56Z on 8340 and failed at 10:09Z
on 8345.

The repair keeps #4013's rule — **a read never supersedes** — and closes the duplicate at its
source. `ResolveLoadContextForPath`, on a READ of a path it has not seen, asks whether a live
(not retired) context of the NodeType already serves the same build — **same MVID**, read from the
loaded assembly or, failing that, from the file's metadata via `ServedBuildIdentity.OfFile` (a header
read, nothing loaded) — and if so answers that context, aliased under the new path. It is a REUSE:
nothing is evicted, so the ping-pong above cannot come back through it. Three details make the alias
safe:

- **Eviction is by CONTEXT, not by key.** A read may alias the store path to the very context a
  publish is keeping; a key-based evictor would dispose the build it had just published.
- **A retired context is never aliased.** A publish can retire the context between the search and
  the alias (its evictor enumerated before the alias key existed); the resolver then drops its own
  alias and creates a fresh context, exactly as a first read of that path always did.
- **One lease per context.** `LeaseNodeContexts` leases each context once however many keys name it,
  so releasing the hub's one lease performs the deferred unload.
- **A context that can no longer LOAD its build is never aliased (#5555).** The MVID is read once,
  from the header, and outlives the file. Re-adopting identical bytes lands them under a new store
  name (`v{node version}-{tag}-{hash}.dll`) and the retention sweep deletes the old name, so a context
  over the old name that never loaded its assembly still reports the build's MVID while it can load
  nothing. Aliasing a read of the present copy to it made every load answer *"No file at"* the deleted
  path, and every recompile's identical bytes were aliased back to the same dead context — a
  permanent loop. Measured on memex.systemorph.com 2026-10-07: `Store/Plugin` instances failed 604
  times in 25 minutes on one pod (*"Failed to load assembly at …/v18979-c003e001-1db01ff9e178.dll —
  No file at …/v14766-c003e001-1db01ff9e178.dll"*), the type node was written ~6,900 times in 15 hours
  (v12083 → v18986), the recycle-on-new-build rule read each re-adoption as a new build (2,126
  recycle jobs for that type alone), and the replica held an 11+ GiB heap with GC taking more than
  half of wall time. The resolver now makes the candidate's bytes RESIDENT before aliasing to it
  (`NodeAssemblyLoadContext.TryMakeResident` — load the assembly; a load that loses the deletion race
  skips the candidate). An existence check would not do: the sweep can delete the file between the
  check and the caller's load, so loading is the only durable guarantee. Pinned by
  `ScanPinSupersessionTest.AReadIsNeverAliasedToASameBuildContextThatCanNoLongerLoadIt` (red on the
  old resolver) and its control `ASameBuildContextThatHasLoadedItsAssemblyIsStillReusedAfterItsFileIsGone`.

No identity ⇒ no alias: an unreadable file, or an in-memory context, resolves a fresh context as
before. Pinned in core by `ScanPinSupersessionTest.AReadOfTheStoreCopyOfThePublishedBuildIsThatBuildsContext`,
`…AReadOfASupersededBuildsStoreCopyGetsItsOwnContextAndDoomsNothing` and
`…AnAliasedGenerationIsLeasedOnceAndReclaimedByTheNextPublish`.

🚨 **What this does NOT close.** A replica that never compiles a type still reads each new VERSION
another replica published (a different build, a different MVID), and those reader-created contexts
are still reclaimed only when the NodeType hub disposes — the residue the section above states. The
alias removes the same-build duplicate; it does not decide which of two *different* builds is current,
and must not (#4013).

### 🚨 Reading a node's content ACROSS two generations already works — #3911's headline, re-measured

The 2026-09-10 control-instance incident (#3911) reported two collectible builds of
`Hosting/InstanceAction` in one pod and attributed the dead control plane to
`node.ContentAs<InstanceActionContent>(…)` returning `null` across them —
*"`null → Observable.Empty → silence`"*. **That link does not survive measurement.**
`ObjectAsExtensions.As<T>` recovers a same-SHORT-NAMED foreign type by a JSON round-trip, and it
does so on the collectible path too, in both directions — asserted against two genuinely
collectible generations in `TwoCollectibleGenerationsContentReadTest`, which is the case
`ContentAsForeignAssemblyContentTest` (two static types in one non-collectible assembly) does not
reach. The collectible branch is the one worth checking, because `PolymorphicTypeInfoResolver`
deliberately refuses to auto-register a collectible type and formats the discriminator without
registering it; the round-trip survives that.

So the cross-generation READ was never the silence, and a change aimed at `ContentAs` would have
moved nothing. The part of #3911 that HAS been answered is the recompile LOOP that produced two
generations in the first place: a process running a module generation other than the one its
activation record names ([Module Generation Substitution](../ModuleGenerationSubstitution) —
`Assembly.LoadFrom` silently returns an already-loaded byte-identical copy from another path, which
is why `compiledDependencies` disagreed with the runtime and the stale-build kick fired after every
activation restart).

**#3911 is therefore not closed by either page.** Its third ask — *the NodeType compiler must
reference the LOADED module generation, not the image's `/app` copy* — is still open, and that page
is explicit that it does not assert the MVID/generation pairing #3911 reported. What the two pages
together do settle is which hypotheses are dead: not the read, and not `ContentAs`.

### 🚨 A LEAVING pod never touches shared NodeType state — the adoption sweep observes host shutdown

The NodeType node is **one record for the whole deployment**. Every generation of pods reads its
assembly coordinates, and every generation's adoption sweep writes them — which is fine while every
writer is a pod that will go on serving the type, and a clobber the moment one of them is not.

**What was measured (issue #3129, the control instance, 2026-09-02).** A rollout left the old pod
terminating for 27 minutes (`terminationGracePeriodSeconds=1800`, circuits still held, 11.8 GB,
3–5 s GC stalls every ~4 s). While draining it kept running the prebuilt-bundle adoption sweep
against the shared NodeType nodes, and Loki shows the loop verbatim:

```
ADOPTION REFUSED for Underwriting/Workbench (#2813): bundle fingerprint aa0e63c8… vs live 572495ee…
→ coordinates cleared, Roslyn compile dispatched
→ LATE_NACK_TERMINAL code=Unknown TimeoutException (+10 s)   [UpdateQueue] FAILED path=Underwriting/Workbench elapsedMs=12344
→ ShippedPrebuiltBundles: seeding … did not complete — the sweep compiles it instead
→ next access repeats (Workbench/Guideline every 30–90 s; Crm/Client 388× in 30 min)
```

All 1424 `ADOPTION REFUSED` and 350 `[UpdateQueue] FAILED` lines of the window were on the dying
pod; the two new pods logged 0 of either. **The cross-generation effect IS the reported
navigation hang:** because the old pod kept clearing `Underwriting/Workbench`'s coordinates, the
NEW pods logged `Overlay self-heal: instance 'Underwriting/Desk' still stuck on NodeType
'Underwriting/Workbench' after 120s` → self-heal compile → Release, ~2 minutes later. A ≥120 s
hang per Underwriting type, per roll — three rolls that day.

**The clobber, step by step.** `PrebuiltAssemblySeeder.Seed` stamps the bundle's assembly
coordinates onto the node *first* and asks the owner to judge the adoption *second*
(`RequestedSourceStampAt`, #1834 — the seeder's snapshot may predate the owner's source
publication, so only the owner can compare fingerprints). When the bundle is stale the owner
**refuses** (#2813) and, because the coordinates on the node at that moment are the *rejected*
bundle's, it **clears** them so proven-stale bytes stop executing — that clear is required by the
#2813 design and stays. The build that was actually serving on the healthy pods is already gone at
that point: the stamp replaced it one write earlier. Each access on the draining pod re-ran the
sequence (the Pending flip's on-demand adoption), so the shared record was wiped every 30–90 s for
as long as the pod lived.

**Why the grace period is the amplifier, not the cause.** Thirty minutes is how long the wrong
writer stayed alive; the defect is that it wrote at all. Cutting the grace period would shorten the
window and leave the same clobber in it — a band-aid.

**The rule.** *A hub that is leaving does not START a sweep pass, does not STAMP, does not CLEAR
coordinates, and does not DISPATCH a compile through the refusal path.* The predicate is
`hub.IsLeaving()` (`HubLeavingExtensions`, `MeshWeaver.Mesh.Contract`), and it reads **two**
signals:

- `IMessageHub.IsShuttingDown` — this hub's own teardown or an ancestor's cascade; the shape #3109
  gave BuildupActions and `SubscribeHubWatcher` gives emissions.
- `IHostApplicationLifetime.ApplicationStopping` — the **process** is leaving. This is the signal
  that was live for the whole window above and the reason the hub signal alone would have changed
  nothing: the mesh is disposed by `MeshTeardownHostedService.StoppedAsync`, i.e. at the very END
  of host shutdown, after Kestrel has finished with the circuits the pod still holds. Every one of
  the 1424 refusals was issued by a watcher `SubscribeHubWatcher` would have dropped had
  `IsShuttingDown` been true — so on a draining pod it was false the entire time. It is the same
  token `OrleansRoutingService` already consults for its shutdown routing decisions.

It is asked at four places, and every route into adoption converges on them: the start of a
`ShippedPrebuiltBundles` pass (no pass starts — boot, on-demand from the compile watcher, a push's
recompile, an install); `PrebuiltAssemblySeeder.Seed` at **subscribe** time (the seeder runs one
`Seed` per assembly under `Concat`, so a pass in flight stops at its next node boundary) and again
inside the write lambda (an unchanged node is a no-op `Update`); and
`ApplyAdoptedSourceStampAndReport` on the **owner**, reached from the stamp watcher, the sources
watcher's fold and the release watcher's fold — a leaving owner judges nothing and leaves the
request standing for the owner activation on a pod that stays. The answer everywhere is the
caller's ordinary "not adopted / nothing to do" signal, so nothing is ever parked on it.

**The release leg follows the same rule (issue #5629).** A GitSync recompile wave in flight on a
draining control-instance pod (2026-09-24 00:49:10Z) issued fifteen release trigger writes in 3 ms, each refused
by the pod's own router — `Host is shutting down, cannot route to Manufacturing/…` — and each filed
at Error as `a TRANSIENT HUB OR ROUTING MISS`. Nothing leaving can route a write, so the attempt was
never possible. Now:

- `ObserveNodeTypeRelease` asks `hub.IsLeaving()` at **subscribe** time, before it resolves anything
  from the hub's container (a disposing hub may resolve nothing), and answers `false` with the class
  `NodeTypeReleaseFailure.HostLeaving` — the caller is still answered, and the shared record is not
  touched;
- `ReleaseAffectedNodeTypes` routes both its log line and its progress line through the CLASSIFIED
  refusal, so a declined leg is a Warning on the sync's activity rather than an Error that flips it.
  Each leg asks at its own subscribe, so a drain that begins mid-wave is judged per leg;
- a write that raced past the gate and came back as the router's shutdown refusal is classified
  `HostLeaving` while the leaving probe still answers yes (both halves required: the text alone is
  also what a staying host reports about a peer, and the probe alone would claim any fault that lands
  during a drain).

`HostLeaving` logs at **Warning** — the one release-failure class whose level was decided with it. It
is not silence, because the release genuinely did not happen: the types keep the assemblies they had,
and **no path in `src/` re-requests them on another pod** (a source read, not a measurement) — the sources watcher marks them `IsDirty`, which
offers the Compile affordance but does not compile. A wave cut off by a drain therefore stays stale
until the next sync that touches those sources or a manual Compile. Pinned by
`LeavingHubReleaseRequestTest` (`MeshWeaver.Compiler.Pipeline.Test`; negative control: without the
gate the leaving leg does not even answer — it faults on the disposed container) and
`ReleaseFailureClassIsInTheTemplateTest.TheRoutersShutdownRefusal_IsHostLeavingOnlyOnAHostThatIsLeaving`
(`MeshWeaver.Graph.Test`; without the rule the production exception classifies `TransientHubFailure`).

**Decline before you write.** The seeder also now refuses to *start* the stamp-then-refuse
sequence when the refusal is already decidable from the owner's snapshot in hand: a bundle whose
`SourceFingerprint` disagrees with a **published** live `CurrentSourceFingerprint` is declined
before any write, exactly like a framework or dependency mismatch, and the live build's
coordinates are never replaced. The owner's three-way check stays for the pre-publication window
the snapshot cannot decide (no live fingerprint yet) and as the last line of defence. A decline is
always safe — a compile follows; a write a refusal must undo is not.

**What a leaving pod still does, deliberately.** A user still held on the draining pod who opens a
type with no usable build gets a compile dispatched by the ordinary first-access kickoff — that
result is a *new* version, clobbers nothing, and #3115 made its result write land under the pod's
own flush bound. Only the refusal-driven clear-and-compile, whose sole effect on a shared record
is destructive, is withheld.

**Triage fingerprint** — `Overlay self-heal: … still stuck on NodeType … after 120s` on the new
pods right after a roll, while a pod of the *previous* ReplicaSet is still `Terminating`: read
that pod's log for `ADOPTION REFUSED`. Pinned by `LeavingHubAdoptionSweepTest`
(`MeshWeaver.Compiler.Pipeline.Test`): the same seed on a shutting-down hub leaves the shared
record byte-for-byte untouched, and on a live hub adopts.

---

### 🚨 The batch bake compiles the definition the mesh holds WHEN IT COMPILES (2026-09-11)

A pod's bake sweep enumerates every NodeType definition **once, at its start**
(`DynamicTypePreWarmer.WarmDynamicTypes` → `DynamicTypesOf`), the batched discovery pass
(`NodeTypeBatchBake.ResolveSources`) resolves source sets from those enumerated definitions later,
and the sequential compile reaches each type minutes after that. `BakeOne` used to hand the
compiler the **enumerated** node together with the **later** source set. A module update landing
inside that window moves a definition and its files together, and the pair Roslyn received was
neither the old content nor the new one.

Measured on the control instance, new pod on `3.0.0-ci.8372` started 18:50Z, while the Hosting
module moved 1.15 → 1.16 (Plugins `cff9fb34cb`, which added `FleetWatch` and its
`shared=@Hosting/InstanceAction/Source/ObservationQueries` entry together):

| When (UTC) | `Hosting/Issue` |
|---|---|
| 18:53:04 — v458 | no `sources` (the defaults), module 1.15, fingerprint `ca01bf82…` `AdoptedVerified` |
| 18:53:51 — v462 | `sources` = own `Source` + the `shared=` entry, module 1.16; `FleetWatch` in the source set |
| ~18:55 — the pod's batch compile | "Executed source queries (2)" (the 1.15 definition) over a set holding `FleetWatch` → `CS0103 'ObservationQueries'` → a CompileError on a previously healthy type → readiness refused ~30 min |

Nothing read anything partially and no resolver dropped the `shared=` entry: v458 genuinely declared
no sources, and the pod's prebuilt DECLINE of the 1.16 bundle (`d251868c…` against the live
`ca01bf82…`) was correct when it was taken. A fresh pod on the same image baked the type cleanly.
It is not a regression of the core range the image moved across either: the repro below fails
identically on `45306a33e` and on `74d4c8527`.

**The rule now:** `NodeTypeBatchBake.CurrentCompileInput` re-reads the type's row immediately before
the compile, through the same `IStorageAdapter.Read` the compile stamp already uses (never a routed
point read, which on a type a sync has just pruned opens the storm-breaker), and compiles THAT row.
The batch's pre-resolved set is reused only when both witnesses say it is still the set: the row
declares the very source queries the batch resolved it with, AND the row's own
`CurrentSourceVersions` record is absent or names exactly the versions the batch holds. Otherwise the
sources are resolved again from the current queries through the batch's own bounded,
truncation-checked `RunQuery` (same `DiscoveryUnestablished` invariant), and the row is read once more
afterwards; a definition that moved AGAIN meanwhile is not compiled. One deadline covers the re-read,
any re-resolution, the compile and the stamp — the compile gets only the time that is left.

Every "I don't know" is a non-verdict (`TimedOut`, "not evaluated"), never a compile of a pair nobody
can vouch for: a re-read that faults or runs out of budget, a row that no longer reads as a
`NodeTypeDefinition`, a current source set that cannot be established, a definition that moved again.
A row absent from storage is confirmed by a listing and reported `Removed` WITHOUT a compile or a
stamp — the stamp's insert-if-absent would otherwise re-create the type its repository just pruned.

**What it does NOT establish: an atomic snapshot.** Neither a row read nor a query is a transaction,
and the version record lags the files by the sources watcher's own latency, so a source edited in the
last instant before the compile can still be compiled at its earlier version. That residue heals
itself — `CompiledSources` records what was compiled, the watcher's newer record reads dirty, the type
rebuilds — and a verdict it produces is the one #1214's recovery watch exists for (see the residue
note below).

**Test:** `ABakeCompilesTheDefinitionItResolvedTest` (MeshWeaver.Hosting.Test) runs the sweep's own
enumeration, discovery and compile against a real monolith mesh. Its repro moves a consumer's
definition between enumeration and compile, adding a single-node `shared=` entry, and expects the
verdict the CURRENT content earns — `Compiled` for sound content, a gating `CompileError` naming the
genuine defect for broken content. Without the fix both cases fail with the production text
(`Executed source queries (2)` … `CS0103 The name 'LibAnswers' does not exist`) on `45306a33e` and on
`main`; two controls — an unmoved definition compiles from the batch set, and a genuine compile
error still gates — pass on all three. Three further cases pin the review's findings (#4051): a source
edited under UNCHANGED queries is compiled as it now stands once its version record moved; a moved
definition whose current source set cannot be established inside the per-type deadline is `TimedOut`,
never a `CompileError`; and a type pruned during the sweep is `Removed` and is NOT re-created by a
stamp.

**Residue, named rather than closed.** A mesh that is itself torn when the compile runs — the file
has landed and its definition has not — still earns a CompileError, because that is what the content
IS at that instant. Its cure remains #1214's `WatchForRecovery`, which retracts the regression on a
fresh usable build on THIS image. Whether that watch can be starved when the type's own hub is hosted
by a previous-generation pod (whose rebuild is stamped for the old framework) is consistent with this
incident's ~30-minute hold but was not established here.

## A write that does not touch the code is not a source change

The source snapshots (`CurrentSourceVersions`, `CompiledSources`) are keyed on each source node's
`LastModified`, and every write stamps it — an AI description round, an icon, a rename. Read naively, each
such write is an edit: the snapshot moves, the type reads dirty, a release is minted and the owner
recompiles (measured on the public cloud instance: a full compile 3-4 s after a description round, twice,
identical diagnostics), and a failing type has its failure re-drive re-armed for nothing.

The bytes depend on the source's **code text and nothing else**, so each generation also records a digest of
every source's code (`CurrentSourceDigests`). A source whose digest equals the previous generation's **keeps
that generation's version** (`SourceVersionCarry`), in all three places that fold a snapshot — the sources
watcher, the compile's consumed snapshot and `IsSourcesUpToDate` — so they keep agreeing. The version stays an
ordered timestamp on purpose: the freshness checks (`SourceSetFreshness`, the release request's snapshot
wait) rely on order, which a bare content hash cannot give; the wait additionally accepts an owner whose
digest still matches the snapshot's. A digest that is unknown (a record written before the field existed, a
node that is not typed code) carries nothing: the old behaviour, never a skipped compile. Pinned by
`AMetadataWriteIsNotASourceChangeTest` (each negative control has its positive twin: a code edit still moves
the snapshot).

## 🚨 That recompile can FAIL — and nothing upstream can warn you

Rule 3 guarantees a framework upgrade recompiles **every** dynamic NodeType. That recompile
builds source **stored in the mesh** against the **new** framework — and nothing in the build
pipeline has ever type-checked it.

### Where NodeType source actually lives

|  | Repo file | Mesh node |
|---|---|---|
| Example | `samples/Graph/Data/SocialMedia/Post/Source/*.cs` | `SocialMedia/Post/Source/*` |
| Role | **import seed** — declared `<None Include="**/*" …>` in `MeshWeaver.Samples.Graph.csproj` | **the runtime source of truth** |
| Compiled by `dotnet build` / CI | **Never.** It is content, not code — no `<Compile>` item, no `-warnaserror`, no test | Compiled at runtime by `RunCompile` |
| Edited by | git | in-mesh edit, `Patch`, GitSync import |

🚨 **The `configuration` lambda is C# inside a JSON string field**, so it is not reached by any
`.cs`-shaped search or build. A `grep --include='*.cs'` for a deleted symbol comes back clean while
three NodeTypes still call it from their JSON. Search the node JSON too.

### The failure cascade

A failed type produces no assembly, so everything downstream of it is *skipped* rather than built
(`NodeTypeDependencyGraph.FirstBlockedBy`), and `DynamicTypePreWarmer` refuses readiness for any
type that regressed against its pre-bake baseline:

```
framework API deleted in src/  →  in-mesh caller no longer compiles
  → NodeType = CompileError
  → every dependent = UpstreamFailed          (transitive, in topological order)
  → DynamicTypePreWarmer: REFUSING READINESS
  → instance hubs never activate → each SubscribeRequest waits the full 60 s → faults
  → hung pages, failed liveness probes, dropped silo
```

The shape in the log is a `CS1061` / `CS0103` against framework surface:

```
CS1061: 'MessageHubConfiguration' does not contain a definition for 'AddTracking'
```

**A timeout is not a verdict, and it does not cascade like one.** The chain above starts with a
`CompileError` — Roslyn's answer that the type is broken. When the sweep instead gets *no* answer
(`TimedOut`: the per-type budget elapsed, typically a cross-silo `SubscribeRequest` during a roll),
that is not evidence of breakage and must never stall a rollout. So the two cascade differently:

| Upstream outcome | Dependent reported as | Refuses readiness? |
|---|---|---|
| `CompileError` / `Faulted` | `UpstreamFailed` | **yes** |
| `TimedOut` | `UpstreamUnevaluated` | no |
| `UpstreamUnevaluated` | `UpstreamUnevaluated` | no |

Both no-answer statuses are filed by `NodeTypeBakeGateState` under *unevaluated* — they can never
set `Regressed`, but they are **named in the `/health` payload**, because non-blocking must not mean
invisible. Only a failure on a type that was **healthy before this image** gates at all: a type
already sitting at `Error` before the deploy is pre-existing damage, and gating on it would let one
abandoned NodeType freeze every future rollout.

That distinction is what makes the readiness gate safe to arm. Counting timeouts as regressions
stalled the public instance on 2026-08-02 with "7 NodeType(s) regressed" and not one `CS####` diagnostic;
counting only *direct* timeouts leniently still let one timed-out shared source gate through its
dependents, which reproduced the same stall one hop downstream.

### A sweep that ERRORED is not a sweep that passed

The leniency above is about *individual types* the sweep could not evaluate. It does **not** extend
to the sweep itself failing. If the ENUMERATION errors or times out, the pod has verified nothing at
all, and that is `BakePhase.Faulted` — **refuses readiness**, exactly like a regression:

| Sweep terminal | Phase | `/health` | Why |
|---|---|---|---|
| Enumerated, every type settled | `Complete` | Healthy | the bake ran |
| Enumerated, found **zero** types | `Complete` | Healthy | emptiness is an *answer*; a fresh mesh must serve |
| Enumeration **threw / timed out** | `Faulted` | **Unhealthy** | nothing was measured — there is no bake to certify |
| Pre-warm switched off | `NotStarted` | Healthy | nothing is being measured *and nothing claims to be* |

The last two rows are the whole point, and they are easy to conflate. The health check's documented
policy — *"fail CLOSED on a regression, fail OPEN on 'not running'"* — is scoped to `NotStarted`,
i.e. the gate is **disabled** ("a configuration mistake must never black-hole a pod"). A sweep that
**errored** was armed and measuring and simply failed to, which is a different thing; the same
switch already reports `Running` — a pod that knows strictly *more* than a faulted one — as
Unhealthy.

`WarmDynamicTypes` used to swallow the enumeration fault and return `Observable.Empty`, so both
"found nothing" and "could not look" reached the subscriber as the same empty completion and the
gate marked itself `Complete` → Healthy. The retired pre-run bake Job carried the counterpart guard
from outside the portal — *"FINDING NOTHING IS NOT PASSING … a gate that certifies 'I verified
nothing' is worse than no gate"*, exit 3, with a `Bake:AllowEmpty` escape — and named that `Catch`
as the reason it had to. Retiring the Job (#1357) removed the guard; the distinction now lives at
the source, where it can be made honestly.

**Cold start.** On a roll this is free: `maxSurge:1 / maxUnavailable:0` keeps the old pod serving
while the new one refuses. On a *first* deployment there is no predecessor, so the pod fails its
`startupProbe` and restarts — re-running the sweep each time, which is what clears a transient cause
without anybody adding a retry. That is the same trade `Regressed` already makes, and the likeliest
environmental cause of a blind enumeration (an unmigrated database) is refused earlier and more
precisely by `DbVersionGate`. The escape hatch is `PreWarm:AllowUnprovenBake` — it relaxes the
verdict only, never the record: the phase stays `Faulted` and the payload keeps saying the bake was
never proven. It cannot waive a real regression.

### 🚨 The pre-prod sweep is ACCESS-FILTERED — it agrees with the gate only over what the sweeper can read

`search 'nodeType:NodeType content.compilationStatus:Error partitions:all' limit:200` reads the
same field `ClassifyDetailed` branches on, so its VERDICT per row matches the gate's. Its
**denominator does not**. The sweep runs as the person typing it and the gate runs as the system,
and those see different sets of rows (the bare form without `partitions:all` is refused since
#4274 — it used to be served from whichever partitions the fan-out enumerated and answer a clean 0;
the envelope now carries `coverage.partitions`, the list it actually read — see
[Search Coverage and Refusal](/Doc/Architecture/SearchCoverageAndRefusal)):

| | runs as | rows considered |
|---|---|---|
| `DynamicTypePreWarmer` boot sweep (the gate) | system | every NodeType in every partition on this replica |
| `search`, `get`, `get_diagnostics` (the pre-prod sweep) | the caller | only the NODES the caller may read |

`IMeshQueryProvider.Query` filters through `ValidateRead`; `IMeshQueryCore.Query` does not
(`StorageAdapterMeshQueryProvider`, `useSecurityFilter`). So **a NodeType parked at `Error` inside a
partition the sweeper has no grant on is not counted — the sweep returns a smaller number, never an
error**, and the two instruments part company exactly where it matters.

🚨 **"Rows the caller may read" is per NODE, not per partition** — a grant can sit on a single node
below a partition root, so a sweeper denied `Initech` may still be shown one NodeType inside it.
Which is why the denominator has to be counted, never inferred from the list of partitions you can
open. (`autocomplete` joined this filtered set in #3890 and is *not* a compilation instrument: it
returns suggestion projections — path, name, node type, icon — and never a `compilationStatus`.)

🚨 **And `get`/`get_diagnostics` answer `Not found` for a node they may not read.** Denied and
absent are the same string. That is not a hypothetical reading of the code:

> #1391 recorded `BinaryClickerV2/BinaryToggle` at `CompileError` on every boot of the control
> instance's namespace, and noted in the same thread that *"`BinaryClickerV2` is not visible to an admin MCP
> read"* — it is a private partition. It was then **closed** on
> `get_diagnostics @BinaryClickerV2/BinaryToggle → {"status":"Unknown","message":"Not found: …"}`,
> read as *the type is gone*. It was not gone. Four weeks later the same `CS1929` on the same two
> source nodes re-surfaced, unchanged, as #3883 — while
> `search 'nodeType:NodeType content.compilationStatus:Error'` on that portal returned **0**.

**Positive control for "denied, not deleted".**

🚨 **This control used to have a second step that no longer exists, and its removal is the
point.** `autocomplete '@/<Namespace>/'` ran `RunQueryNodes(…, useSecurityFilter: false)` with the
caller's identity dropped, so it enumerated names, paths and node types the caller could not `get` —
which is what made it a witness here, and is also why it was a **disclosure surface**. On
the control instance, 2026-09-10, that drill-down named five `Initech/*` nodes, with their titles,
to an identity whose `get` and `search` on the very same paths answered nothing. #3890 closed it:
the drill-down now resolves the viewer and runs the same `ValidateRead` chain as `get`, so a
suggestion and a point read agree by construction. **There is no caller-run read that separates
denied from deleted any more, and there should not be one** — a control that works by publishing
someone else's document titles is a disclosure wearing an instrument's colours.

🚨 **And do not read a WRITE tool's permission refusal as an existence proof.** `compile` answers
*"Compile requires Compile permission on the target NodeType — it schedules a Roslyn build and
records an activity under the node. Ask someone with editor access to the node (or a platform
admin) to do it."*, which reads exactly like *"the node is there, you may just not build it"*. It is
not. Measured on the control instance, 2026-09-11, three calls, one answer:

| call | answer |
|---|---|
| `compile @BinaryClickerV2/BinaryToggle` | `Compile requires Compile permission on the target NodeType …` |
| `compile @BinaryClickerV2/NoSuchNodeType_zzz9999` *(negative control)* | **byte-identical** |
| `compile @ThisPartitionDoesNotExist_zzz9999/NoSuchType` *(negative control)* | **byte-identical** |

The authorization runs before the node is resolved, so the refusal is emitted for a path that could
never exist. `recycle` is the same, measured the same way and the same day: *"Recycle requires
Update permission on the target node …"* for `@BinaryClickerV2/BinaryToggle` **and** for
`@ThisPartitionDoesNotExist_zzz9999/NoSuchType`. **Run the invented-path control before quoting any
refusal as evidence about a real node** — the same discipline the `Not found` string already
demands, on the tools that look like they answer differently.

What is left is one read you can run and one answer that comes from the system:

1. `get @Admin/Partition/<Namespace>` — the partition record survives its data. `Active` means the
   partition was never torn down. This narrows the question to the PARTITION; it never answers
   about the node. Ask a partition you CAN read the same way as the negative control, otherwise a
   broken instrument reads like a deleted node.
2. **The pod's `nodetype_bake` payload — the only instrument with the full denominator.** The boot
   sweep (`DynamicTypePreWarmer`) enumerates `nodeType:NodeType` mesh-wide under
   `ImpersonateAsSystem`, so it sees every NodeType in every partition on the replica, not the ones
   you may read. And its buckets already draw the distinction this section needs — but they are
   FOUR different statements, not one, and reading them as one is its own false negative:

   | bucket | what it actually says |
   |---|---|
   | `Regressions` | the type EXISTS and failed to build on this image — an image verdict, and the only gating one |
   | `Unevaluated` | NO verdict was reached (the warm timed out, or an upstream was itself unevaluated) — evidence of nothing, in either direction |
   | `ContentBroken` | a CONTENT verdict (`NoSources` / `UpstreamContentBroken`): the type node is still there, its source queries now match ZERO Code nodes — its SOURCES were deleted out from under it |
   | `Retired` / `Removed` | the repository withdrew the type, or a listing no longer names the node at all (`PreWarmStatus.Removed`, established by a LISTING that came back — never by a point read) |

   So `Regressions` is "denied, not deleted" answered from the system side; `Retired`/`Removed` is
   "deleted" answered the same way; `ContentBroken` is the half-way case worth naming out loud (the
   type survived, its sources did not); and `Unevaluated` must never be read as either.
   🚨 Read the arming caveat below before trusting its silence.

🚨 **And re-read what the sweep is actually FOR.** Its question is not *"does this node
exist"* but *"is anything broken"*, and step 2 answers that one over the whole mesh regardless of
who may read what. Denied-versus-deleted was only ever load-bearing because the instrument you were
allowed to run had a hole in its denominator; name the denominator and the distinction stops
deciding anything. **Where you genuinely must know about one node in a partition you cannot read,
the answer is its OWNER's** — ask them, or elevate (break-glass, their decision, never a sweep
step). 🚨 **Until you have one of those, a `Not found` from outside your readable denominator has
told you nothing and cannot close an issue.** That is precisely how #1391 was closed on a false
negative and re-filed unchanged, four weeks later, as #3883.

**So a zero from this sweep is not a green mesh; it is a green *readable* mesh.** State the
denominator with the result — "0 of N NodeTypes over M readable partitions" — and when the deploy
being gated spans partitions the sweeper has no grant on, the honest instruments are the ones that
run as the system: the pod's own `nodetype_bake` health payload, which names every non-`Ok` type it
enumerated, and the boot line's `compileErrors=` / `previouslybroken=` counters. Elevation to read
someone else's partition is break-glass and is the owner's decision, never a sweep step.

🚨 **`nodetype_bake` is CONDITIONAL, and an absent check reads exactly like a passing one.**
It is not in this repo — the state lives here (`src/MeshWeaver.Hosting/NodeTypeBakeGate.cs`) but the
`IHealthCheck` that surfaces it belongs to the host, `Memex.Portal.Distributed` in
**MeshWeaver.Plugins** (`Program.cs`, registered as `nodetype_bake`), so grepping core's `src/` for
the name finds nothing and reads as "no such instrument". Two ways its silence means nothing:

- **It is registered only `if (gateBake)`.** With readiness gating off the check is not present at
  all, and `/health` names no NodeType because none was asked for — not because none failed.
- ~~`GateReadiness=true` with `DynamicTypes=false` is registered, permanently green~~ — **retired
  2026-11-27 (owner: "we must bake at build").** With the sweep off, an armed gate certifies the
  ADOPTION of the CI-built bundles (`NodeTypeBakeGateState.ApplyAdoption`): it is Running while the
  bundles are seeded and probed, Complete when every gate-relevant dynamic type arrived as an adopted
  bundle, and Faulted (unproven, so `PreWarm:AllowUnprovenBake` and a served-build witness relax it)
  when a type a previous image served has no CI-built bundle on this one. Nothing compiles at boot.
  The canonical configuration is therefore `GateReadiness=true`, `DynamicTypes=false`; the sweep
  (`DynamicTypes=true`) is for authoring NodeTypes locally and for the build host that produces the
  bundles.

So before trusting a green `nodetype_bake`, confirm the check is REGISTERED **and** ARMED — the
payload must name a positive count of types it actually enumerated. A verdict with no denominator is
the skip-trapdoor this whole page argues against, wearing a health check's colours.

🚨 **Third way its silence means nothing: the check exists in `main` and not in the RUNNING IMAGE.**
`/health` is served by the image the pod booted, never by the branch you are reading, and the gap
between the two is routinely a day's worth of merges. Measured 2026-09-11 on
**the control instance**, a portal whose `/health` was *already* `Degraded` — so plainly reachable
and reporting — and which published exactly five checks: `content-types`,
`pending_module_activation`, `required_modules`, `bundle_adoption` and the roll-up. **No
`bake-report`, no `source-discovery`, no `nodetype_bake`.**

| | |
|---|---|
| running image (`/api/version`) | `3.0.0+45306a33e`, built **2026-09-10T23:37:03Z** |
| `bake-report` / `source-discovery` first appear in | `5cf38a690` *feat(#3703,#3704): publish the two bake verdicts on /health*, **2026-09-11T08:09Z** |
| `git ls-tree 45306a33e -- src/MeshWeaver.Hosting/NodeTypeBakeReportRegistry.cs` | *(empty — file absent at that commit)* |
| positive control, same command, same commit, `AGENTS.md` + `DynamicTypePreWarmer.cs` | both listed |
| distance | **58 commits** behind `main` |

The instrument had landed in core nine hours after that image was built. Nothing was
misconfigured and nothing was refusing — the code simply was not in the binary. **So check the
running commit before concluding a check is unarmed, and run the `ls-tree` with a control**: an
empty `ls-tree` exits 0 whether the path is absent or the commit is wrong, which is the same
shape of false negative as everything else on this page.

### The obligation on framework changes

Removing or renaming any public framework surface — extension methods on
`MessageHubConfiguration` / `IMessageHub`, `Controls.*`, `host.*` helpers, content base types — is
a **breaking change to code the compiler cannot see**. Before deleting one:

1. `grep -rn "<Symbol>" content samples/*/Data` — catches in-repo node source. **Grep the node
   JSON too, without a `--include='*.cs'`**: a `Code` node stores its C# in a `content.code` string
   and a NodeType stores its `configuration` lambda the same way, so a `.cs`-only sweep reports
   *"no callers"* over a page full of them.
2. **Grep every OTHER node repository** — `MeshWeaver.Education`, `.Plugins`, `.Reinsurance`,
   `.SocialMedia`, `.Manufacturing`, `Memex`. A symbol on the cell surface is called by bare name
   from content this repository has never seen.
3. Search the **live mesh** (`search_chunks`) — catches nodes that drifted from the repo.
   🚨 An answer carrying `"searched": false` is a **failed** sweep, not a clean one: that
   deployment has no embedding provider, nothing was searched, and the envelope deliberately
   carries no `count` so an absent field cannot be read as "no callers". Sweep on another
   deployment or stop.
4. Port or delete the callers in the same change, then sweep.

#### 🚨 A cell-surface symbol has no retirement that ends in a delete

Steps 1–4 can reach zero and still be wrong, because they only cover content **somebody can edit**.

Installing a course or an app **copies** its nodes into the installer's own space. The copy is a
snapshot: the cell inside it is that person's content, its code is whatever it said on the day they
installed, and no repository change and no plugin update rewrites it. So for a type published with
`cellSurface: true` — reachable by bare name from every kernel session in the mesh — there is no
state a caller sweep can establish that means "nothing calls this any more".

That is not a hypothetical either. #975 retired `TrainingSimResponder` on a "no callers left"
reading of core and `MeshWeaver.Plugins`. Thirteen callers were live in `MeshWeaver.Education` (five
of them C# inside a JSON string), and behind those an unknown number of installed copies. Every
live prompt cell in the AgenticEngineering course failed with `CS0103: The name
'TrainingSimResponder' does not exist in the current context`, showing learners a page that promised
a prompt box and a ✨ button and rendered neither. Fixing the course repaired the central pages and
every future install and **nothing already installed** (Plugins#1258).

**And the copies cannot be enumerated, by design.** A learner's copy lives in *their* partition, so
no sweep any agent can run may read it — row-level security is doing exactly its job. Measured on
the control instance: `rbuergi/AgenticEngineering/Introduction/Exercise/AskForATable` is a **2026-08-13** snapshot
that still carries the cell INLINE (a ```` ```csharp --render Chat ```` block in the markdown body
plus a `codeSubmissions` entry) — a shape the central course stopped using on 2026-08-21, when the
cell became a separate `Source/Chat` node. That copy calls `TrainingSimResponder.Live`, and it is
merely the one copy the sweeper happened to own. So "how many callers are left" is not a hard
question here; it is an **unanswerable** one.

**So the last step is a forwarder, not a delete.** Keep the old name on the same cell surface as a
shim that delegates to the successor, `[Obsolete]` as a *warning* — never `error: true`, which would
break the very copies it exists to keep compiling, and warnings never reach a cell anyway, since the
kernel only surfaces `CompilationErrorException`. Pin its surface with a test in the NodeType's
`Test/` area so the shim cannot be narrowed by accident; a parameter quietly dropped from a
forwarder is the same invisible break one layer down. The shim may go when the installed copies are
gone — which is a fact about a running mesh, not about a repository.

**Store Repair is not a substitute for the shim.** A learner *can* pull a page back from the central
course — the per-item repair dialog (`Store/Installer`, with `ContentFingerprint` telling *missing*
from *unmodified* from *edited*) exists precisely so one broken exercise does not mean reinstalling
a course. But it is the wrong remedy for a break the platform caused: it asks every affected learner
to notice a dead page, go looking for the dialog, and confirm an overwrite that **discards their own
work** on any page they have edited. Repair is for a copy the learner damaged. A forwarder is for a
copy *we* damaged.

**ADDING a symbol has the same hazard, in reverse.** In-mesh source that references a brand-new
framework helper compiles only once the image carrying it has actually shipped — and node content
reaches a portal by a completely different route from the image (a GitSync/plugin sync, or an MCP
edit, either of which can land first). Merging both halves in one PR does **not** make them arrive
together.

That is not hypothetical: #1386 moved a copy-pasted Article extractor into compiled framework code
as `MarkdownBody.Of`, and the in-mesh callers referencing it went out before the image did.
`ACME/Article`, `Cornerstone/Article` and `Northwind/Article` sat at `CS0103: The name
'MarkdownBody' does not exist in the current context` on the public instance until the portal self-updated
to the image that contained it, at which point all three returned to `Ok` on their own.

So when a framework change and its in-mesh callers ship together, **the framework half must land
first**, and the content half is only safe once the target portal reports the image that carries
it. The failure is invisible to CI in exactly the same way a deletion is, and it reads identically
to a content defect.

### The pre-prod sweep

`Search('nodeType:NodeType partitions:all')` → `LspDiagnosticsForNode('@{path}')` per type (reads the *cached*
compilation, no re-emit) → fix roots first, since one red upstream reports as a failure in every
dependent → re-check until every type reads `Ok`. Warnings are in scope: an unregistered `$type`
leaves content as an untyped `JsonElement`, which renders **empty** rather than erroring. The full
protocol lives in the `/code` skill.

---

## 🚨 A declined release request is re-judged when its cause moves

A delivery gate that answers a release request by keeping the last build (`BuildDeliveryHold.Settle`, the record names the reason in `deliveryHoldReason`) does not make the request *handled* for good. A held type (`StaleAdopted` / `AdoptionRefused`) is judged again whenever the inputs its decline was formed under change: a source publication, a module-set change (a new bundle), a platform roll. The rule is `DeclinedReleaseLedger`, asked by two callers:

- **The release watcher** re-judges a held record whose live inputs (`BuildInputsToken`: framework, module-set hash, published source versions) differ from the ones this process last judged it under, or that this process has not judged yet.
- **The boot sweep** (`DynamicTypePreWarmer`) no longer counts a held type as baked; it goes through the compile watcher, whose adoption pass lifts the hold if a bundle is there now and restates it unchanged if not.

It never loops: the inputs are claimed before the judgement is dispatched, so an unchanged input cannot re-fire it, and a decline that declines again settles. Re-judging costs the adoption pass, not a Roslyn compile.

---

## The existence probe is shared, one per NodeType

`EnrichWithNodeType` starts every per-node activation with a one-shot `path:{nodeType}` probe. That probe
is **coalesced**: one in-flight probe per NodeType, shared by every waiter (`NodeTypeProbeCache`, scoped to
the mesh query core). A `Registered` answer is kept for the life of the mesh; `Missing` and `Indeterminate`
are kept for 5 s so a burst shares one answer, then re-asked so a type registered a moment later is found.
Before this, a burst of activations of one type (memex 2026-11-23: about 700 activations of one benchmark
NodeType) issued 700 probes, each waiting out the 3 s budget on the same stalled partition query, and the
parked continuations starved the silo thread pool. A faulted probe is logged once, not once per waiter.

The shared probe is a **refcounted connection**, not a fire-and-forget subscription: it runs while an
unfinished waiter is subscribed and is disposed when the last one leaves (a later waiter starts it again).
A probe nobody owned outlived the mesh that asked: its in-flight `path:{type}` query kept a lease on a
module generation's `IMeshQueryProvider` past teardown, so the collectible context could not unload
(Plugins#1785, `AiLiveUpdateTest` teardown). Anything that holds a module lease must end with its caller.

## Quick reference

| I want to… | Do this |
|---|---|
| Compile a NodeType for the first time | Nothing — activating any instance hub kicks it automatically |
| Force a recompile | Edit a `Source/*.cs` node, or click **Create Release** |
| Capture a named, annotated release | **Create Release** (sets `ReleaseNotes`) |
| Watch a compile | Subscribe to `{nodeTypePath}/_Activity/compile-{id}` (`ActivityLog`) |
| Read diagnostics of a failed compile | `NodeTypeRelease.CompilationActivityPath` → that Activity's `Messages` |
| Cancel a running compile | `hub.CancelActivity(activityPath)` |
| List releases | The `Release/*` children of the NodeType |
| Find the current release | `NodeTypeDefinition.LatestReleasePath` |
| Tell whether the LATEST build has a release at all | `NodeTypeDefinition.UnreleasedBuildPath` — null when it does; otherwise the id the create was minting, with `UnreleasedBuildReason` and its class `UnreleasedBuildFailureClass` beside it; an `Unavailable` one is re-issued by the holding activation once the store answers again (#5057, #7072, [Release Failure Classes](../ReleaseFailureClasses)) |
| Pin instances to a fixed release | Set `NodeTypeDefinition.RequestedReleasePath` |
| Understand why it recompiled | `HasUsableBuild` failed rule 2 (assembly gone) or rule 3 (framework changed) |
| Understand a "Compile leg '…' did not complete within Ns" error | That stage stopped answering — see [Every stage is bounded](#every-stage-is-bounded--a-compile-can-never-park-at-compiling) |
| Delete or rename a public framework API | Grep `content` + `samples/*/Data` + **every other node repo, JSON included** and search the live mesh (`searched:false` = failed sweep) — CI never compiles in-mesh source |
| Delete a symbol published with `cellSurface: true` | You cannot. Installed copies call it and nobody can edit them — leave an `[Obsolete]` forwarder and pin its surface with a test (#1258) |
| Add a framework API that in-mesh source will call | Ship the framework half FIRST; the content half is safe only once the portal reports the image carrying it (#1386) |
| Check the mesh is shippable | `Search('nodeType:NodeType partitions:all')` (the bare form is refused, #4274; read its count against the envelope's `coverage.partitions`) → `LspDiagnosticsForNode` per type → every one reads `Ok` |
| Understand why one bad NodeType took the portal down | `CompileError` → dependents `UpstreamFailed` → readiness refused → 60 s hub-activation faults |
