---
nodeType: Markdown
name: CI Content Bake
category: Architecture
description: The CI compile stage bakes the image's shipped content — where the MVID-keyed bundle artifacts come from, how the image ships them, and what boot does with them.
icon: /static/NodeTypeIcons/box.svg
---

# CI Content Bake

> ✅ **Rule change, 2026-09-07 (maintainer) — [Module Adoption Policy](../ModuleAdoptionPolicy), implemented by [#3648](https://github.com/Systemorph/MeshWeaver/issues/3648), [#3649](https://github.com/Systemorph/MeshWeaver/issues/3649), [#3650](https://github.com/Systemorph/MeshWeaver/issues/3650) and [#3651](https://github.com/Systemorph/MeshWeaver/issues/3651).** This page describes the mechanism as it runs after those changes: a declared floor is advisory, a refused generation falls back to the previous one, a new build is adopted eagerly, and a platform roll is held only by a module that provably cannot load on the target.
>
> 🚨 **Superseded for the platform roll** by policy `platform-rolls-independently-of-packages` ([Policy Not Prose](../PolicyNotProse)): no package answer holds the roll any more — it is an advisory; [Release Gates](../ReleaseGates) → "What a refusal does".

Every `.cs` stored in a mesh node compiles **at runtime in the portal** (see
[NodeType Compilation](/Doc/Architecture/NodeTypeCompilation)), and until issue #1660 that was also
the *deploy* path: every image roll changed the framework identity, invalidated every cached
NodeType assembly, and the portal re-compiled the world in-process while users lived inside the
warm-up window. The accepted direction is **load-only runtime**: CI compiles the shipped content
once, and boot *loads* the result.

This page describes workstream 1, step 1 — the pieces that exist and how they fit.

---

## The producer: the content gates persist what they compile

CI already compiles the image's shipped content as a *verdict*: the `doc-gate` job runs
`mw-plugin-test` over `src/MeshWeaver.Documentation/Data` (staged as the `Doc` package) and over the
`samples/Graph/Data` trees. That is the platform's OWN content, and it is the only content the
platform bakes.

🚨 **The platform never syncs or bakes plugin source.** Until 2026-08-27 core CD checked out
`MeshWeaver.Plugins`, Roslyn-compiled every module, and published the result as the `plugins`
source — the same shelf Plugins' own `publish-bake` writes. Two producers, one shelf, and a full
compile of source the platform does not own on every platform push. Removed: Plugins bakes
Plugins and publishes it; the platform's portals *install* it. See
[The Plugin Build Contract](/Doc/Architecture/PluginBuildContract) → "Three rules that follow".

Each of those lanes runs the bake and the gate as **two steps** (`.github/scripts/bake-then-gate.sh`
— the same split `main-cd` makes, described below): `compile <stage> --output <dir>` produces the
bytes, then the gate runs over the same stage with `--seed <dir>` and consumes them. The bake
persists:

- one **prebuilt-assembly bundle** per package — `<package>.zip`, written by `BundleWriter`
  (`MeshWeaver.Plugin.Packaging`): the `meshweaver/manifest.json` manifest (node path → assembly,
  framework identity, source-version provenance, and — #1707 slice 2 — each assembly's per-type
  **dependency record**, which the consumer validates against ITS environment before adopting and
  stamps on adopt) plus each compiled assembly and its symbols;
- `framework-mvid.txt` — the framework identity every bundle in the directory is keyed to.
- `platform-surface.json` — the platform's TYPE SURFACE (MeshWeaver#3651): every assembly the bake
  compiled against and the full type names each exports, keyed to the same identity. The bake runs
  inside the platform image, so it is the one process that can write what that platform carries;
  the release gate reads it back to link an instance's landed modules against a release that is not
  running anywhere it can reach — see [The Module Platform Link Gate](/Doc/Architecture/ModulePlatformLinkGate).
  It is measured with `ModulePlatformSurface.OfRunningPlatform` — the DEFAULT load context only —
  never `OfRunningProcess`: the bake also loads what it builds (each compiled NodeType assembly is
  opened in a collectible context to run its tests), and those stay in the process's assembly list
  until a garbage collection finishes the unload. Measured over every loaded assembly, the document
  listed the bake's own `DynamicNode_*` outputs on one run and not the next, so two builds of one
  tree published different surfaces.

Only types that reached `CompilationStatus.Ok` contribute. A type the gate's known-debt allowlist
tolerates simply has no entry — the consumer compiles it as it would have anyway. A type that
*claims* Ok while the run's assembly store has no bytes for it faults the run: an artifact stage
that ships less than the verdict claims would be the skip-trapdoor shape CI forbids.

Both gates fail RED when a green run produced no bake identity, produced no bundles, or **adopted
none of them** — each is a postcondition of the verdict, never an optional extra. That last one
matters more than it looks: adoption is invisible in a gate verdict by construction (a type the gate
compiled itself renders and tests exactly like one it adopted), so without an explicit assertion the
entire consuming half could stop working with every run still green. `assert-bake-consumption.sh`
reads the gate's own `seed: adopted N of M` line and requires **M > 0** as well as N ≥ M — because
`BakeSeed.Shortfall()` returns a PASS over an *empty* bake ("adopted everything declared" is
vacuously true of nothing), which is exactly the vacuous green the split exists to make impossible.
N may legitimately EXCEED M: `N` counts adoption events and the gate installs every package twice
(the idempotence pin re-installs the unchanged snapshot), so `adopted 32 of 28` is healthy.

🚨 **What the gates' bake is FOR: proving the bake stage still works, on the PR that breaks it.** It
is *not* the delivery lane. A gate job's bundles are keyed to that job's own binaries, and no
shipped image ever contains those (see "The identity rule" below), so `doc-gate` uploads nothing.
What the portals adopt is baked **inside the shipped image** for the platform's content, and
**published by each plugin repo's own `publish-bake`** for plugins — see "The delivery" below.

🚨 **The gate's verdict is not assemblies alone.** A package's committed `content/**` binaries —
course videos, posters, og cards, fonts — are installed and read back on the same run; see
[Gate Content Assets](/Doc/Architecture/GateContentAssets) for the host shape that made them
invisible to the gate for months, and the `content` check that now covers them.

## BAKE is a build step; GATE is a mesh run that CONSUMES one

This is how the bake worked until issue #1763: `mw-plugin-test` stood up an in-process mesh
(`new MeshBuilder(...).AddGraph()`), imported the repo's content, let the **mesh** compile every
NodeType, and `--bake-output` collected what the mesh had produced. That is "compile through mesh
nodes" — the thing #1707 forbids — and it is where the minutes went: mesh startup, the hub
scheduler, and one per-type activation for every type in the tree.

#1763 split CD. **#2064 split the PR lane too** — `dotnet-test.yml`'s `doc-gate` and `plugin-gate`
were still fused, so the platform's own PR gate was doing the very thing CD had stopped doing, and
`--bake-output` no longer appears in that workflow at all. The remaining fused caller is
`node-repo-publish-bake.yml` (the satellite lane).

The two concerns are now split, and they are different kinds of thing:

| | what it is | how it runs |
|---|---|---|
| **BAKE** — produce assemblies | a **build step** | `mw-compiler compile <root> --output <dir>`: resolve NodeType sources from the git tree, compile with `MeshWeaver.Compiler`, emit **DLL + PDB**, write the bundle. No `MeshBuilder`, no `AddGraph()`, no import, no hub. |
| **GATE** — prove it works | a **runtime** check | `mw-plugin-test <root> --seed <dir>`: stand up a mesh, **adopt the bake's assemblies**, render each type's default area, execute its `Tests` area. Rendering and running tests are genuine runtime behaviours; producing an assembly is not. |

**The emergency path is untouched.** A live instance with no usable artifact still compiles its own
— #1707 requires it, because there will always be code that never went through CI. That is
*recovery*, not a build lane.

### The bake compiles in parallel — in dependency order, with the serial bake's output

`compile` used to compile its NodeTypes one at a time, and that loop was the whole cost of a gate
shard's compile phase. It now runs them through `BakeSchedule` (`tools/MeshWeaver.PluginTester`):
at most `--max-parallel <n>` at once (default: one per core; `1` is the serial bake), through the
same `Cascade` `Merge(maxParallel)` gate `mw-plugin-test build` uses for packages — no semaphore,
no thread parked on a wait.

- **Order.** A type starts only after every type it is ordered behind has settled. The order is the
  runtime's own, [`NodeTypeDependencyGraph`](/Doc/Architecture/NodeTypeCompilation): a type whose
  source queries reach into another type's subtree (`shared=@Store/Coupon/Source`) is built after
  that type. Edges *inside* a dependency cycle are dropped (`NodeTypeDependencyGraph.WithoutCycleEdges`)
  — members of a cycle cannot be ordered relative to each other (#1347), and a scheduler waiting on
  them would never start any. Edges into and out of a cycle stay.
- **Why the order changes no bytes.** A bake compile references the framework and its modules only,
  never another NodeType's emitted assembly (MeshWeaver.Plugins#1970: a sibling's source is compiled
  *into* the consumer), so every compile is a pure function of the node set and the reference set.
- **Settled, not green.** Every type reports green to the cascade whatever its verdict. A dependent
  blocked behind a red upstream would be a type the serial bake compiled and the parallel one
  dropped — the same exit code over a smaller denominator.
- **Deterministic output.** A compile never writes the console; it carries its lines back and the fold
  prints them, adds the results and the bundle entries in ordinal path order. The only new lines are
  `bake: compiled N NodeType(s) in X s wall (Y s of compile work, max-parallel=P)` and
  `bake: slowest: …`, the five types that took the most of that work.
- **Isolation.** Each compile attempt writes into a directory of its own. The sanitized type name is
  not unique (`Ctrl/A_B` and `Ctrl/A/B` both become `Ctrl_A_B`, and a case-only pair collides on a
  case-insensitive file system), and the bundle reads each entry's bytes back from that path when it
  writes the bundle. The dependency graph is case-insensitive while the work items are ordinal paths,
  so `BakeSchedule.BuildAfter` orders case-insensitive groups and hands every spelling its group's
  order. A case-only pair is ordered, not refused.
- **Cleanup waits for the compiles.** Disposing the pipeline does not interrupt a compile already
  running on the pool. Termination therefore cancels the running compiles and refuses new ones. The
  NuGet resolver, the IO pools and the work directory are released only when the last compile that
  entered has returned (`TreeBake.BakeLifetime`).
- **Server GC.** `mw-plugin-test` runs with `ServerGarbageCollection`. Roslyn allocates heavily, and
  under workstation GC the parallel compiles serialise on one heap.

**What "identical to the serial bake" means.** The emit is not deterministic: every compile mints a
fresh MVID, which also moves the PE timestamp, the PDB id and the `buildMvid` recorded in the bundle
manifest and in `dependency-edges.json`, and the bundle's zip entries carry their write time. So two
**serial** bakes of one tree already differ in exactly those fields. `ParallelBakeTest` uses that as the
bar: it bakes serially twice, masks exactly those fields, requires the two to agree, and then requires
a parallel bake to agree with them. Agreement covers every output file and every bundle entry, the
per-type verdicts and every log line except the one that reports timing. Its negative control is a
tree whose `Leaf7` source changed: the same comparison must report `Leaf7.dll` and must not report
`Leaf6.dll`. A second case runs a chain through the scheduler with a work item that parks until its
dependent starts. With the edge, the dependent never starts first. With the edge withheld, it does,
and the check catches it.

Measured on the full MeshWeaver.Plugins tree (162 NodeTypes over 78 packages, no modules composed so
63 of them fail fast, 18-core arm64 workstation). Every run produced the same 99 green types and 35
bundles. Logs (198,748 lines) and the masked output were identical:

| max-parallel | GC | wall (compile loop) | Σ compile work |
|---|---|---|---|
| 1 | workstation | 143.3 s | 143.3 s |
| 4 | workstation | 65.9 s | 254.7 s |
| 8 | workstation | 58.3 s | 421.8 s |
| 18 | workstation | 68.2 s | 852.9 s |
| 1 | server | 128.3 s | 128.3 s |
| 18 | server | **27.3 s** | 299.7 s |

A CI runner has fewer cores than this workstation, so expect a smaller multiple there. Read the
`bake: compiled …` line of a shard to get the real number.

### The gate CONSUMES the bake — `--seed <dir>`

`--seed` points the gate at a bake directory. The wiring is one registration and no new pipeline:
the gate registers an `IPrebuiltAssemblyConsumer` over that directory, and `PackageInstaller`'s
existing adopt-before-compile step (#1707 slice 3) asks it for every NodeType it installs. It
delegates to `ShippedPrebuiltBundles.SeedForTypes` — **the same consumption implementation a portal
runs** — so the framework gate, the per-type dependency-record gate and the already-current skip
that decide the verdict are the ones that ship. A gate with no `--seed` resolves nothing and
compiles exactly as before.

What that buys is not speed, it is *what the gate is judging*: with a seed, the assembly that
renders and runs the `Tests` areas **is the assembly that will ship**. Without one, the gate proves
that a private recompile of the same sources worked and publishes different bytes.

Two refusals guard it, because both failures are otherwise invisible:

- **The address check, before the mesh boots.** A bake keyed to a framework identity this process
  does not resolve would be declined assembly by assembly, and the gate would compile the whole
  tree itself and exit GREEN having judged none of the bytes that ship. `--seed` refuses such a
  directory as a usage error naming both identities. Same for a directory with no bundles, no
  `framework-mvid.txt`, or bundles from mixed producers.
- **The consumption postcondition, after the run.** The gate is RED if the bake declared
  assemblies for types it installed and adopted fewer. Adoption leaves no trace in a gate verdict —
  an adopted type renders and tests exactly like a compiled one — so "the consuming half silently
  stopped working" cannot be noticed unless it is a verdict.

### 🚨 The seal carries the modules it composed — a gate composes from the seal, never the registry

A bake composes external modules with `--module` (this run's module-pack artifacts, or an
upstream's) and seals its NodeType assemblies against **those bytes**: every dependency record
names the module's MVID. The registry's *package* endpoint (`/api/plugins/bundles/<pkg>/<version>`)
serves something else — the module's own lane's last build, under a content version that does not
move when a rebuild changes the bytes. A gate that seeded publication X but composed its modules from
the registry therefore ran assemblies built against one `MeshWeaver.AI` while holding another, and
the boot seeder rightly declined every one: `dependency record mismatch — built against mvid:…, live
is mvid:…`. On 2026-08-29 that was every satellite, red at once, with no diff in any of them (#2698).

**The publication is the unit of consistency.** Since #2707:

- `publish-bake-bundles.sh` seals the bundles the repository **OWNS** with the publication —
  `prebuilt-bundles/<identity>/<source>/modules/<pkg>.module.nupkg`, listed in `modules/_index`,
  written strictly before `_complete`. A bake that owns nothing seals an **empty** index, so a
  reader can tell "composed nothing" from "predates module sealing"; a sealed publication with no
  index is republished on the source's next bake even when its content is unchanged — that is what
  converges the fleet without anyone re-baking by hand.
  🚨 **Only its own** (2026-09-13, #3732): a downstream composes its upstream's modules into the
  bake's compile surface and does **not** re-seal them. Until then every satellite re-published the
  four Plugins modules it composed, so one framework identity held five copies of each — and when
  the upstream resealed the identity with a newer build the copies diverged, which is what
  `ReleaseAvailability` answers `SealedSetInconsistent` for. The seal now carries one copy of each
  module, in the publication of the source that owns it; a consumer composes each package from the
  first upstream whose seal lists it, exactly as below. The lane prints both denominators —
  `sealed set: N own module bundle(s) …; M upstream cop(y/ies) composed for the compile surface
  only and NOT sealed here` — and the one-build-per-name verdict still covers the whole COMPOSED
  set, because that is what the bake loads.
- The registry serves the set: `GET …/prebuilt/<identity>/<source>/modules` (the index's list, 404
  *saying* "predates module sealing" for an old seal) and `…/modules/<bundle>` (listed names only).
- `compose-sealed-modules.sh` — called by `node-repo-gate.yml`, `node-repo-compile-check.yml` and
  `node-repo-publish-bake.yml` whenever the repo declares an upstream (`upstream-seed` /
  `upstream-sources`) — takes each `registry-modules` package from the first upstream whose seal
  lists it. **No fallback**: an upstream with no seal for the identity, a seal without a module set,
  or a package no upstream sealed is RED naming the identity. Falling back to the registry would
  reproduce the decline under a green tick. A repo that declares **no** upstream still composes from
  the registry, and the log says so in a `::notice::` — those bytes are the module lane's, and a
  decline against a publication that composed different ones is the reason to declare the upstream.

The registry's package endpoint remains the **runtime** surface — a portal installing `AI@1.2`
gets whatever the module lane published — which is why the platform's own wave seals its module
bundles without publishing them as packages.

### 🚨 An adoption used to lose a race with the first-build kickoff

Adopting a prebuilt assembly writes the NodeType's node, and that write goes through the type's OWN
hub — so `PrebuiltAssemblySeeder.Seed` **activates the hub it is about to stamp**. Activation is
exactly what arms the first-build kickoff (`CompilationStatus is null` + no usable build ⇒ flip
`Pending`), so the seeder's own probe started the Roslyn compile the adoption exists to avoid:

```
54.709  MeshNodeStreamCache: opening shared stream for Widget/Thing   <- the seeder
54.728  First-build kickoff: no usable build - flipping CompilationStatus=Pending
54.7xx  Prebuilt assembly ADOPTED for Widget/Thing ... no compile needed
54.7xx  [ReleaseRequestWatcher] ... satisfied by the existing current build - no compile dispatched
54.8xx  Compiling assembly for Widget_Thing (disk, 0 NuGet refs)      <- overwrites the adoption
```

Every signal said the adoption had worked, because it had. The release request was correctly
*satisfied*; the kickoff simply never asked. So install-time consumption saved nothing anywhere —
on a portal as much as in a gate — and the type was re-stamped over the adopted build milliseconds
later.

`NodeTypeAdoptionRegistry` is the interlock: the seeder reserves the path **before** it opens the
stream, i.e. before the activation that arms the kickoff, and the kickoff waits for the reservation
to clear and then re-evaluates. It **delays, never cancels** — a declined adoption still compiles,
so there is no skip-trapdoor — and the wait is bounded, so a leaked reservation costs a delay rather
than an unbuilt type.

### Source resolution without a mesh

At runtime the mesh performs source discovery: `NodeSources.GetSources` expands the NodeType's
`Sources`/`Tests` queries and asks `workspace.GetQuery`, which reaches the storage adapters. A build
step has none of that, so `MeshWeaver.Compiler` gained a second implementation — `NodeSet` /
`NodeSetQuery` / `NodeSetCompiler` — that answers the same queries against an in-memory node set the
caller assembled from the tree.

That code lives **inside the toolchain assembly on purpose**: which Code nodes a compile consumes is
part of the *generated input* of that compile, exactly like the skeleton generator and the join
order, so it has to sit inside the full-MVID identity boundary. A resolver outside it could change
what a bake consumes without moving the framework identity, and every portal would adopt the changed
bytes as if nothing had happened.

Two rules keep the second implementation honest:

- **Query EXPANSION is not re-implemented.** `CodeQueryResolver.ExpandAll` is the same call the
  runtime makes, so `$self`, the `name=` prefix, the `@`/`@@` shorthand, the bare-namespace rebase
  and the implicit `nodeType:Code` filter cannot fork. The same is true of the `@@`-include walk,
  the dedup/executable filter, the join order, the skeleton and the emit — the tree baker is an
  *orchestrator* of the runtime's own shaping, not a parallel copy of it.
- **Query EVALUATION refuses what it does not understand.** Only `path:`, `namespace:`, `scope:` and
  `nodeType:` are supported — everything `CodeQueryResolver` can emit. Free text (which routes to
  vector search on a real mesh), wildcards, alternations and any other selector make the resolution
  **unestablished**, and the bake then refuses to compile rather than matching less. This is the same
  fail-loud direction `SourceSnapshot` takes at runtime and for the same reason: a source set that is
  short compiles into completely genuine-looking `CS0246`/`CS0103` diagnostics about code that is
  fine.

### The equivalence pin

🚨 **Getting this wrong is silent.** A baker that resolves sources even slightly differently emits
assemblies that are subtly not what the mesh would have built. The bundle is well-formed, the
framework identity matches, every consumer adopts it, and the defect first appears as a page
rendering empty in production — no exception, no log line.

So the equivalence is a **test**, not an argument. `BakeEquivalenceTest`
(`test/MeshWeaver.PluginTester.Test`) bakes one content set BOTH ways and asserts the producers
agree on: the framework identity, the bundle and node-path sets, the resolved source set per type,
the per-type dependency records, and the emitted assemblies' type-and-member surface — over a
fixture that exercises the default `Source/`+`Test/` subtree queries including a nested folder, a
cross-package `shared=@…` query, an `@@` include of a node no query matches, an executable code cell
that must be excluded, and a `// NodeType: Scope` source the `nodeType:Code` filter must exclude.

**Bytes are deliberately not compared** — for a reason that is a property of the platform, not of
this test. See the next section.

## 🚨 A stated property: the mesh-driven bake is NOT byte-reproducible, even against itself

This is not a quirk of the comparison above; it is true of **every bake this platform has ever
produced**, and anyone reasoning about bake artifacts needs it up front.

A NodeType's compile input is the concatenation of its source Code nodes. The mesh discovers them by
folding each query's results into an `ImmutableDictionary<string, MeshNode>` and emitting
`dict.Values` — which is **hash-bucket order over string hashes that .NET randomises per process**.
`NodeCompileShaping.CombineSources` then joins the files in exactly that order. So two runs of the
same mesh-driven bake, over the same commit, on the same machine, concatenate the same sources in
**different orders** and emit **different bytes**. (The generated skeleton independently stamps
`// Generated at: {UtcNow}`, and the emit embeds a temp `pdbFilePath`, so even a fixed order would
not give byte equality.)

Three consequences worth carrying:

- **This is why the framework identity is SURFACE-based, not byte-based.** Hashing emitted bytes
  could never have worked as an identity: it would change on every run without anything changing.
  `FrameworkBuildIdentity` hashes *reference assemblies* — the compiler's own definition of an API
  surface — precisely because that is stable where bytes are not.
- **Any "did these two bakes produce the same thing?" check must compare SURFACE, never hashes.**
  Comparing digests of bake outputs will report differences that do not exist, on every run.
  `BakeEquivalenceTest` compares node paths, resolved source sets, dependency records and the
  emitted assemblies' type-and-member surface; that is the shape such a check has to take.
- **The compiler-driven bake's SOURCE ORDER is deterministic** (query order, then ordinal by path).
  Its emitted bytes are not: each compile mints a fresh MVID (see "The bake compiles in parallel"
  above). That is strictly better and costs nothing, but it does not make the two producers byte-equal — the old lane is the
  non-deterministic one. What the surface comparison proves is that the concatenation order of
  independent top-level declarations does not affect what is emitted, which is why the old lane's
  non-determinism was survivable.

## 🚨 An in-mesh build is the ABSOLUTE FALLBACK — if a pod is sweeping, the bundles are missing

A portal should never compile content at boot. It should ADOPT files CI already produced. When you
see a pod stuck on

```
Health check nodetype_bake: 'NodeType bake in progress — enumerating dynamic NodeTypes'
```

that is not the system working slowly. It is the fallback, and it means **no bundle matched this
image's framework identity**. Treat it as a missing artifact, never as "boots are slow here".

### Where the files actually come from (measured on the control instance, 2026-08-22)

There are two adoption sources. On the date in the heading exactly one of them was carrying anything —
and which one is a property of the image and the volume in front of you, so the table is a
READING, not a standing fact:

| Source | State |
|---|---|
| `prebuilt/` **inside the image** (`ShippedPrebuiltBundles`) | **EMPTY** — `ls /app/prebuilt` returned 0 files on the running portal |
| the published store on the shared volume, `/data/prebuilt-bundles/<identity>/` | **101 identities present** |

So on that reading the store was the only lane feeding adoption — re-run the two `ls` commands
above before assuming it still is. A pod adopts iff its own identity is one of those
directories — and when it is not, it sweeps.

### Why the identity can be missing even though bakes are green

The bake follows releases and the pin governs gates — that separation is right and has been in place
since 2026-08-18. What it does not fix on a busy trunk:

🚨 **`MW_TEST_IMAGE` is `mw-plugin-test:latest`, a MOVING tag.** The bake resolves it at run time;
the instance later rolls to the newest *portal* tag. On a trunk that builds every few minutes those
are different commits, so the bake seals identity A while the instance wants identity B. Three bakes
in one morning published `s429a849…`, `s14290dce…` and `se78f65ed…` while the control instance held for
`se3bf749…` — every job green throughout.

The half that makes this converge is the CONSUMER: an instance must roll to the newest release that
is actually baked, not the newest release that exists. Newest-only selection can never win the race,
because the newest tag is always the one least likely to be baked yet.

### Checking it, in order

1. `ls /app/prebuilt` on the pod — if empty, the image lane is contributing nothing on THIS image.
   🚨 Read it; do not carry an answer. Whether the image lane contributes has flipped before and
   is a property of the image in front of you, not of the fleet.
2. `ls /data/prebuilt-bundles | wc -l` — the store; then whether THIS image's identity is among them.
3. The bake job's `bake published: identity=…` versus the instance's `heldReason` identity. Different
   values are the whole bug.

### Byte-equality IS reachable — through adoption, not through recompilation

Two independent compiles of the same content still cannot be byte-equal, and that is not only the
old lane's fault: `CSharpCompilationOptions` here is not `WithDeterministic(true)`, so Roslyn mints
a fresh MVID per emit, and `DynamicMeshNodeAttributeGenerator` stamps `// Generated at: {UtcNow}`
into the generated skeleton — both are *normalised out of the content key* (`GeneratedInputIdentity`)
precisely because neither can be removed from the bytes. So "compare the digests" remains the wrong
check between producers, and `BakeEquivalenceTest`'s surface comparison remains the right one.

What the split makes byte-equal is something else, and it is the property the gate needs: **the
bytes the gate judges are the bytes the bake produced**, because they are the *same bytes*, adopted
rather than rebuilt. Measured on the Doc tree, comparing the bake's bundle with the bundle a seeded
gate re-emits from its own store:

```
bake/Widget.zip     c97474b87fb87ae4921096ba77c6a3124cddb0d1d2eb72d8d7794bc47a384517
gateout/Widget.zip  c97474b87fb87ae4921096ba77c6a3124cddb0d1d2eb72d8d7794bc47a384517
```

`BakeGateSplitTest` asserts exactly that, with the unseeded gate as its control in the same test:
its bytes must DIFFER, because a compile is not reproducible — which is what makes byte-identity
evidence of adoption rather than of coincidence. If compilation is ever made deterministic, that
control fails loudly instead of the assertion quietly proving nothing.

## The identity rule: adoptable when the SURFACE is unchanged

> **Superseded as the adoption KEY** (policy `platform-backwards-compatibility`): bytes are now keyed
> on the platform compatibility key `c<major>e<epoch>`, shared by every build of one epoch, with the
> producing build as the FLOOR — see [Module Versioning](../ModuleVersioning) and [Deploying Across
> Platform Versions](../DeployingAcrossPlatformVersions). A new platform build therefore does NOT
> require a re-bake or re-seal of any plugin; only a declared break does. **Everything from here
> to the end of this section is HISTORY** — how the retired per-build identity (`s<hash>`) worked
> and why it was replaced; it no longer decides adoption, and "mints a new identity" below no
> longer means "every build is stale". Today that identity survives only as PROVENANCE
> (`FrameworkBuildIdentity.BuildProvenance`), logged and never compared.

*(History)* Adoption was gated by `PrebuiltAssemblySeeder.DeclineReason` on the **framework build identity**
(`NodeTypeCompilationHelpers.FrameworkVersion` / `FrameworkBuildIdentity` — #1660 WS3). For the
hosts that matter here — the bake host and the portals, which both ship a
`meshweaver-surface.manifest` — that identity is the **API-surface hash** `s<hash>`: per compile
reference, the SHA-256 of its *reference assembly* (the compiler's own definition of the API
surface — byte-stable under body-only and private-member edits, changed by any surface change),
hashed over the canonical content-surface set, with the generated-input-shaping exceptions
contributing their full implementation MVID: the toolchain roots `MeshWeaver.Compiler` (THE
compile toolchain since #1707 — skeleton generation, source-query resolution, `@@`-include
shaping, aggregation, options, generator execution, emit; namespace `MeshWeaver.Compiler`) and
`MeshWeaver.NuGet` (the `#r "nuget:"` parser/resolver — what Roslyn is fed and which assemblies a
directive adds), **plus their computed MeshWeaver dependency closure** (Mesh.Contract,
ContentCollections, transitives — the toolchain CALLS into what it links, so a body-only change
in a closure member can change what it emits; the set is derived from the shipped assemblies'
AssemblyRef metadata, so every host computes the identical set and a new toolchain dependency can
never be silently outside the identity). Before #1707 the toolchain lived inside
`MeshWeaver.Graph` and pinned ALL of Graph — the highest-churn assembly — so nearly every merge
rebaked the world; the extraction is what makes "rebuild only when we need to" hold in practice.

Three consequences:

- **a bundle is adoptable across images and internal-only merges** — the bake taken from image X
  seeds at boot on image Y whenever nothing in the content-facing surface changed between them
  ("rebuild only when we need to");
- **a breaking surface change (or any toolchain change) mints a new identity** — every cached and
  published build for the old surface is stale, and the next release bakes fresh;
- **a declined bundle costs exactly what today costs — a compile.** Shipping bundles is strictly
  safe; declines are logged with both identities.

### 🚨 The identity is a property of the BINARIES, not of the source (#1725)

The stability above holds across *rebuilds of the same build invocation*. It does **not** hold
across *different* build invocations of the same source, and a delivery lane was once built on the
belief that it did. Measured on commit `babb3bc` — same sources, same runner path — between the
Build-and-Test job's `dotnet build` output and the `dotnet publish -t:PublishContainer` image the
same commit shipped:

| half of the identity | result |
|---|---|
| implementation MVIDs (`FullMvidAssemblies` — the toolchain closure) | **all differ**, controls (Data, Layout, AI, Utils) included |
| reference-assembly hashes (the other 33 canonical entries) | 29 identical, **4 differ**: `MeshWeaver.Graph`, `MeshWeaver.Hosting`, `MeshWeaver.Kernel`, `MeshWeaver.Markdown.Collaboration` |

The two hosts therefore resolved `sd0d0daa…` and `s377941f…` for one commit. The same four
reference assemblies also differ between the **amd64 and arm64 variants of one multi-arch image**,
so a multi-arch image carries two identities and a bake is valid for the architecture it was taken
on. That is why `publish-bake` is a matrix with **one lane per architecture**, each pinning
`--platform` to its own leg's value and running on that architecture: each lane publishes the
bytes it actually produced, under the identity those bytes resolve. Until then only amd64 was
baked — every AKS node is amd64 — and an arm64 install resolved the other identity and compiled
every NodeType at boot.

None of this is a defect in the identity — it is the identity doing its job. A bake is an ABI
claim about *bytes*, and bytes from another compilation are not the bytes a pod loaded. The
operational rule that follows is absolute:

> **The producer of a bake must be the binaries the consumer runs.** Never publish a bake under
> several identities, never let a pod scan for a "nearest" one, never relax the sentinel or the
> identity check — adopting bytes from an identity you did not resolve is exactly what the check
> exists to prevent.

Manifest-less CI processes (test hosts) fall back to the commit identity `g<sha>` stamped by
`Directory.Build.props`; local manifest-less builds fall back to the identity anchor's MVID
(`MeshWeaver.Compiler.dll` — single-file attributable, which is what lets a packer read it without
loading anything). The commit stamp doubles as provenance everywhere.

### 🚨 …and both hosts must RECORD the same canonical set — the address check (#1814)

The rule above is about the *bytes*. There is a second way for two hosts of one commit to resolve
different identities, and it has nothing to do with bytes: **a canonical assembly that one host's
surface manifest does not record at all.** `ComputeSurfaceIdentity` hashes every name in
`ContentSurfaceAssemblies`, and a name the manifest has no line for contributes the literal
`absent`. So a host that stops *compiling against* an assembly stops recording it — and forks its
identity away from every other host — while its binaries are otherwise identical.

That is what took the public instance's course covers down for two hours on 2026-08-17. The
sequence, measured:

* `feat: Excel/CSV import becomes its own module` (`82481e024`, merged 18:46 that evening) moved
  `MeshWeaver.Import` and its private closure — `MeshWeaver.DataSetReader{,.Csv,.Excel,
  .Excel.BinaryFormat,.Excel.OpenXmlFormat,.Excel.Utils}` and `MeshWeaver.DataStructures`, **eight
  canonical names** — out of both portals' compile reference graphs into the `modules/<Name>/`
  runtime lane. Correct on its own terms: the module lane still contributes `MeshWeaver.Import` to
  the in-mesh compile reference set.
* The manifest is written from `@(ReferencePathWithRefAssemblies)` — a host's **compile**
  references — so those eight lines vanished from the portal's manifest only. `mw-plugin-test`,
  the bake host, still referenced them.
* Measured on the shipped images of `3.0.0-rc4.ci.4276`, both `--platform linux/amd64`:

  | image | manifest | resolves |
  |---|---|---|
  | `mw-plugin-test` (bakes) | 38 lines | `s7293e54297ec28e213bd82f30d59e709` |
  | `memex-portal-ai` (runs) | 54 lines | `sa6d587a25d64d11774f22348664bca0c` |

  The **29 shared entries had byte-identical hashes**. Presence, not drift, was the entire
  difference — and the net line counts (38 vs 54) hide it, because the portal legitimately carries
  25 Blazor/Orleans/hosting names that are outside the canonical set by design.
* Consequence: every bake was published, intact, under an address no pod ever opened. Publication
  succeeded, the CD job was green, `check-release-availability.sh` passed — and each deploy's first
  pod logged `compiled=269 alreadyBaked=0` and spent 10 m 29 s (+1598 MB working set) recompiling
  what CI had already compiled. During that window ~12 instance hubs latched a compilation-fallback
  card and served it to anonymous visitors long after the compile finished.

The manifest itself is emitted by `MeshWeaverSurfaceManifest.targets` at the repo root — a separate file,
imported by the root `Directory.Build.props` **and** by the plugins repo's `src/Directory.Build.props` against
`$(MeshWeaverRoot)`, because the portal hosts live there since #2293. While the targets sat inline in the
props they were invisible to that repo: the first portal image built from it (`3.0.0-rc8.ci.5768`) declared
`MeshWeaverSurfaceManifest=true` and shipped **no** manifest — the fallback identity below, which no bake
matches (#2395). The plugins import is deliberately unconditional: a core checkout without the file is an
MSB4019 error, not a manifest that silently never appears.

**Two checks now stand where nothing stood.**

1. **Offline, at PR time.** `CanonicalContentSurface_IsRecordedByEverySurfaceManifestHost`
   (`FrameworkBuildIdentityTest`) recomputes, from the csproj graph, the compile closure of **every** project
   that sets `MeshWeaverSurfaceManifest=true` and fails naming any canonical assembly a host does
   not record. `CanonicalList_MatchesTheTesterClosure` had always pinned one side of that equality;
   this pins the other, which is the half whose absence let a one-line-per-host change ship.
2. **On the artifact, at release time.** `main-cd`'s `publish-bake` job resolves the identity of the
   **promoted `memex-portal-ai` image** and compares it with the identity the bake published under,
   **before** publishing. The comparison runs the bake image's own `framework-identity` verb:

   ```
   mw-plugin-test framework-identity <app-dir> [--expect <identity>]
   ```

   which resolves the identity of *another* host's `/app` from that directory's manifest and
   assemblies as **files** — nothing is loaded, so one container answers for another image. It
   refuses to answer for a directory with no usable manifest rather than degrading to the fallback
   identity: two manifest-less hosts of one commit resolve the same fallback, and a comparison that
   passes on degraded input is a check that cannot fail. On a mismatch it prints the canonical
   assemblies the target does not record, because "the hashes differ" is not actionable and the real
   defect was eight named assemblies.

Both pulls pin `--platform` to **this lane's** architecture, out loud — never the runner's
default: the identity is per-architecture, so comparing across legs would be meaningless. The bake
above pinned the same value, which is what makes the two sides of this comparison describe the same
bytes. Before the lane was split per architecture that per-arch difference was the *second*
independent way to mint an unread address (`memex.localhost` is arm64 while the bake published
amd64); the same guard covers it either way, because it compares the values two concrete hosts
resolve rather than assuming which architecture either of them is.

### 🚨 …and the bake must compile against the PORTAL, not against the process it runs in (#3022)

The two checks above make the two hosts *record* one identity. They say nothing about what the
bake *compiles against*, and the third outage came from there. After #3041 the identity gate was
green — `mw-plugin-test` and `memex-portal-ai` of `3.0.0-rc9.ci.7534` both resolve
`s8fe4902c0b2f5974f824be2867221dbd`, every one of the 25 assemblies they share is byte-identical —
and the platform's `plugins-bake` was red on four NodeTypes with
`CS0234 'Maps' does not exist in the namespace 'MeshWeaver'`. The bake took its reference set from
the tester image's own `/app` (88 assemblies); the portal's has 219, and `MeshWeaver.Maps.dll` is
one of the **21 `MeshWeaver.*` assemblies that exist only in the portal**. Nothing in the verdict
named a reference — it named `Cornerstone/Pricing` and three map galleries, whose source nobody
had touched. No seal, so no dependent was woken and no portal could adopt any release since.

Since #3022 the node-repo lanes (`node-repo-publish-bake.yml`, `node-repo-gate.yml`) take
**`platform-image` + `platform-image-digest`** (required — the portal), assert with the tester's
`framework-identity /portal --expect <tester identity>` that the two images are **one build**,
compose the **gate host** (`compose-gate-host.sh`: the portal's `/app` with the tester CLI laid
beside it — the portal's bytes win, the tester's manifest and `deps.json` never ride), and run both
verbs from it on the **portal image's own `dotnet`**: `compile … --app /app --shared-frameworks
/usr/share/dotnet/shared` compiles against the portal's `/app` plus its implementation frameworks,
keys `framework-mvid.txt` to the identity **the portal's directory resolves**, computes every
dependency record against the portal's manifest and MVIDs, and **refuses** a host whose compile
toolchain the process is not running (the closure's MVIDs must match member by member — the one
invariant that makes recording the portal's identity honest). The gate's `--app /app` is the
precondition that the process *is* the portal host; a gate running as another host would decline
every bundle and pass. A CS0234/CS0246 the reference set explains is named in the verdict —
`reference set lacks <assembly> (portal-shipped, not composed: modules/…)` — never left reading as
a content bug. The full shape, the measurement table and the cost are in
[Module Build Architecture](/Doc/Architecture/ModuleBuildArchitecture) → "The NodeType bake and its
gate run AS the platform image too".

The address check this section describes stays where it is meaningful: the platform's own Doc bake
(`main-cd.yml` `publish-bake`) still bakes inside the tester image and compares against the
promoted portal. For the node-repo lanes the bake's identity is the portal's by construction; the
lane keeps "the bake is keyed to what the portal's `/app` resolves" as a cheap invariant after the
compile, and the comparison that can lose — the two images being one build — runs before anything
is composed.

🚨 **The fix direction is always "give the host the reference back", never "shrink the canonical
list".** Removing a name would make the two hosts agree by making the identity blind to that
assembly's surface — an under-invalidation, which is how a portal ends up adopting NodeType
assemblies compiled against a framework that has since shifted underneath them: a silent
`TypeLoadException` inside an ALC at activation, the failure mode with no diagnostic and no overlay.
`Memex.Portal.Distributed` therefore declares the eight as compile-only references
(`Private="false" ExcludeAssets="runtime" PrivateAssets="all"`): the manifest records them, while
the bits still ship only via `modules/MeshWeaver.Import/` and nothing downstream inherits the
declaration.

## The image: `prebuilt/` beside the app

`Memex.Portal.Distributed.csproj` accepts `-p:PrebuiltBakeDir=<dir>`: the bundle zips are laid into
`prebuilt/` in the publish output (and therefore the container image). Without the property — every
local build, and the CD legs until they bake in-job — the image simply ships no bundles and boot
behaves exactly as today.

## The consumer: boot seeds before the sweep decides

`ShippedPrebuiltBundles.SeedAll` (`MeshWeaver.Hosting`) runs inside the dynamic-type pre-warm
pipeline, **after** the static repo import settles (the nodes a bundle names must exist) and
**before** [the sweep](/Doc/Architecture/NodeTypeCompilation) probes the assembly store:

1. every `*.zip` under `prebuilt/` (override: `PreWarm:PrebuiltDirectory`) has its **manifest** read
   with `BundleReader.ReadManifest` — a few KB at a known entry, **no assembly decompressed**;
2. the bundle's framework MVID is checked **once** against the running process; a mismatch declines
   the whole bundle, loudly;
3. one enumeration of the mesh's NodeType nodes filters the entries down to types this deployment
   actually holds (an image ships one content set; a mesh serves a subset) — no per-missing-path
   waits. The enumerated **nodes** are kept, not just their paths: they carry the record that
   answers step 4;
4. each remaining entry is asked whether adopting it would change anything —
   `PrebuiltAssemblySeeder.IsAlreadyAdopted`, which defers to the same `NodeTypeBakeStatus.Classify`
   the sweep's probe uses, plus one store probe at the record's `LastCompiledVersion`. An entry the
   store already backs is **skipped entirely**;
5. only the **deviating** entries are extracted (`BundleReader.Read(stream, nodePaths)`) and adopted
   through `PrebuiltAssemblySeeder.Seed`: the bytes land in the assembly store under the node's
   version and the record is stamped exactly as a successful compile stamps it.

> 🚨 **Step 4 is not an optimisation detail — adoption is expensive.** `Seed` opens the type's own
> mesh-node stream, which **activates its per-node hub**, then re-uploads the bytes and writes the
> node. Before the skip, the public instance re-adopted all 43 of its assemblies on every boot — 43
> activations, 43 uploads, 43 writes, **13.5 s of a 101 s warm-up** — to establish that nothing had
> changed since the previous pod did the same. The framework identity is an API-surface hash and is
> stable across internal-only merges, so that is the *common* roll. It also grew the assembly cache
> by a whole generation per boot: `Seed` stamps the version it read *before* its own write, so each
> re-adoption uploaded the same bytes under a new key that nothing ever read.

The skip stays **level-triggered on the store**: the record's claim is believed only when a probe
confirms the bytes are still at that key, so a cleared, remounted or stale-restored assembly volume
re-seeds exactly as before (`BakeState.BytesMissing`). The reported count is `adopted +
already-current`, so the coverage signal below does not collapse to zero on a healthy steady-state
boot.

The sweep's store probe (`NodeTypeBakeStatus`) then classifies each adopted type `Baked` — for fully
covered shipped content the boot log reads `pending=0` and no Roslyn runs. Everything here is
best-effort *and loud*: a corrupt bundle, an unadoptable identity, or a seed that cannot settle is
logged and skipped, and the sweep compiles that type as it always has. Nothing certifies anything
from this path — the bake gate keeps probing the store, which only ever holds what was actually
adopted.

### The published-root walk: one listing per identity, reads only for what is still needed

Before step 1 can run over CI-published bundles, `SeedPublishedRoot` has to **list** them: this
identity's sealed sources, plus — under `Modules:VersionStrictness` `Family`/`Minimum` — a source
this identity does not seal, taken from the newest other admitted identity that does
(`ShippedPrebuiltBundles.WalkFallbackIdentities`). The published root is the shared `/data` Azure
Files volume, where every file operation is a network round-trip, so the walk's **operation count**
is the cost.

> 🚨 **Measured, 2026-10-09, memex pod `…-5d998` (roll to 3.0.0-ci.10310):** `179 prebuilt
> assembly(ies) from 71 shipped bundle(s) … 0 adopted now, 179 already current … in 00:08:24.62`.
> The pod's own log split it. The walk took its one missing source (`meshweaver-content`) from the
> newest identity at 11:45:45, two seconds in. It then read the rest of the share, with no log
> line, until 11:53:29. All 71 bundles were then judged, manifests and store probes included, in
> 38 s. So the bundle pass was not the cost. The cost was a walk that read **every source of every
> admitted identity in full**: pointer, seal, one probe per listed bundle, two markers, the seal
> again, the probes again, and **every bundle's manifest** (a zip open). Only after that did it ask
> whether it still needed any of them. `Family` admits every identity on the platform line, so the
> cost grew with the share's history while the answer stayed "nothing more to take". With mixed
> images, a three-pod roll took about 39 minutes.

The walk now works like this:

- **One listing of the root.** This says which candidate identities are still on the share.
  Retention removes identity directories but keeps their release markers, so a removed candidate
  costs nothing. It used to cost one probe each.
- **One listing per identity on the share.** It names that identity's sources.
- **A read only for a source no newer identity, and not this instance itself, has supplied.**
  First the seal, and only for a sealed one the markers and manifests. The selection rule is
  "newest sealed publication wins", so a source that has already been taken cannot change the
  answer, and it is never read again.

So a no-op pass costs `1 + identities + (a few reads per still-needed source)`. It no longer costs
`identities × sources × bundles`. Selection is unchanged: newest first, the ladder applied, one
publication per source name, and an unsealed copy passed over for the next sealed one.

**Reading it on a pod.** Two lines say where the time went:

- `cross-identity walk over … : N admitted identity(ies), L on the share and listed, R source
  publication(s) read …, T taken — in …`
- the summary line, which now carries `(share walk …, bundle pass …)`. The listing and the judging
  are timed apart, because one total hid which of them ate the boot.

**The regression test** is `CrossIdentityWalkCostIsBoundedTest` (`MeshWeaver.Hosting.Test`). It
runs the walk on a share that counts every operation (`BundleShareIo`, the walk's one IO seam) and
prices each operation at the 2 s round-trip the incident measured. It asserts the bound above. Its
negative control runs the replaced walk's shape on the same fixture and asserts that the old shape
costs an order of magnitude more. Its positive controls pin the selection.

**Not fixed here: the bundle pass is still linear.** It reads one manifest per bundle and makes one
store probe per entry, serially, by design (`Concat`, so a boot does not burst the share). On memex
that was 38 s for 71 bundles and 179 entries. Making it O(1) would need an adopted-set digest per
framework identity. That is a separate change, and it should only be made if the phase timing above
shows the bundle pass dominating.

### A newer module version of the same NodeType supersedes an older bundle entry

A package that moves from one repository to another leaves its old source's sealed publication on
the share. The identity directory then holds two sources that both name the package's NodeTypes:
the old one at the version it had when it moved, the new one at the current version. The walk
lists both, because selection is per SOURCE name. Before this rule the bundle pass tried the old
entry too. The owner declined it before writing, because the live record already named the newer
build. That decline cost one Information line per type per pass (`Prebuilt assembly for … DECLINED
before writing (#2813)`), and the sync reconciler received it as if the type's own source were
behind.

The pass now reads every bundle's manifest once, before the bundle pass, and hands each manifest on,
so a manifest is still read only once (`ShippedPrebuiltBundles.SupersededEntries`). An entry is
skipped when another bundle that states a framework identity names the same node path at a strictly
newer module version. The comparison is numeric, so `4.13.1` is newer than `4.0.10`. An unknown
version is never treated as older, and equal versions keep both entries, so those cases behave as
before. One Information line per pass reports how many entries were superseded.

This does not retire the old publication. Its bundles stay on the share and are still listed, and
the registry's `SealedLaneBundles.Locate` still picks by source name. Dropping or unsealing a moved
package's publication is a separate, deliberate retirement. Test: `ASupersededBundleEntryIsNotSeededTest`.

**The release gate reads the module set by the same rule (MeshWeaver.Plugins#7936).** The old
publication also carries the moved package's MODULE bundle, so the identity's sealed module set
reached that module from two sources at two builds. `PublishedBundleCatalogue.ArtifactsForIdentity`
reported it as a `module X:` conflict, and every package that binds X was held as
`SealedSetInconsistent` (the `[SelfUpdate]` PACKAGE ADVISORY "carries as TWO DIFFERENT builds").
The observation now reads every module bundle of every complete source first, then leaves out a
module bundle whose declared module another bundle declares at a strictly newer version
(`SupersededModuleBundles`, the version from `PluginBundleClient.DeclaredModuleVersion`). The
bundle is left out whole, riding copies included, and one Information line names both bundles.
Equal or unknown versions decide nothing, so a divergence between them is still a conflict, and a
divergent riding copy between two kept bundles is still refused. Test:
`AMovedPackagesOldModuleBundleIsNotASecondProducerTest`.

**The sync reconcile passes over a superseded SOURCE (MeshWeaver#9441).** The reconcile that runs on
every seal announcement asked the webhook matcher, for each sealed source, which sync configs target
its repository. The old publication names the moved package's old repository, which is archived and
which no config targets, so every pass logged `GitHub webhook (seal of '<source>' at <sha>) for
<repository> matched NONE of the N sync config(s)` at Warning. The pass now leaves out a source whose
per-package listing names packages that ANOTHER sealed source of the same identity all seals at a
strictly newer version (`SealedSyncReconcile.IsSuperseded`, the same numeric comparison), and says so
in one Information line per pass naming the sources. A source with no per-package listing, an
unknown or equal version, or one package no other source seals newer is reconciled as before. Test:
`SupersededSealSourceTest`.

## Adopt, then compile on demand — the boot bake is retired everywhere

**Adoption and its coverage report are unconditional; only compiling is configurable.** Every boot
seeds both bundle sources and then probes the assembly store:

1. both bundle sources seed as above (`SeedAll`, then `SeedPublishedRoot`);
2. `DynamicTypePreWarmer.ProbeDynamicTypes` enumerates the mesh's dynamic NodeTypes and asks the
   assembly store about each — the same `NodeTypeBakeStatus.Probe` the sweep uses to decide what to
   build, stopping at the answer;
3. the boot log reports `adopted=N uncovered=M`, and **every uncovered type is NAMED at warning**,
   with the `BakeState` and detail saying *why*.

`PreWarm:DynamicTypes` then decides only whether the leftover is **also** compiled at boot. It is
`false` everywhere, including the fleet.

> 🚨 These two used to be one switch, and the fusion was a real defect: the chart's default is
> `DynamicTypes=false`, so the ordinary deployment adopted **nothing** — it ignored bundles sitting
> in its own image and lazily compiled every type instead. Splitting them is what makes "no boot
> bake" cheap rather than a regression.

Why the sweep is retired rather than tuned: adoption made it redundant. Once the satellite repos
published under the live identity, a prod boot measured `compiled=0 alreadyBaked=84` — the sweep
compiled nothing and still charged 32.1 s of warm-up (64.8 s when adoption was broken). On a *miss*
it was worse than useless: it blocked readiness on compiling types no user had asked for. On a
laptop it was pure waste — one developer machine had **15 generations** under
`/data/assembly-cache/.generations`, fifteen full sweeps that rebuilt what CI had already built.

An uncovered type is still correct: it builds on **first access**, via
`NodeTypeEnrichmentHelpers.WaitForCompileSettled`, when someone actually reaches it. Measured cost
~2.0–2.1 s per type locally (~2.4 s on the fleet), paid once, by that type's first visitor. That is
also the deliberate escape for content with no CI bake *by construction* — a NodeType someone is
authoring on a laptop has no published bundle and never will. What the report refuses is the silent
version: a gap you only discover when a page renders empty.

### What readiness means now

The bake gate certified a bake by **compiling** every type and refusing readiness when one that used
to build no longer did. With nothing compiling at boot there is no such verdict, so
`PreWarm:GateReadiness` is turned **off** rather than left armed — an armed gate with no sweep behind
it reports healthy on every rollout and protects nothing, which is the exact failure it exists to
prevent. (The portal already says so at Critical; `NoValuesFileArmsTheBakeGateWithoutTheSweepBehindIt`
pins it at build time.)

**What that gives up, precisely:** a NodeType that regresses on a new image is no longer caught at
rollout; it surfaces when a user first reaches it. **What replaces it:** the boot coverage report —
a broken bake lane (an identity mismatch declines every bundle wholesale, #1725) shows up as a
coverage collapse in the logs of the *first* pod of a bad roll.

> 🚨 **Do not "fix" this by gating on full adoption coverage.** `uncovered > 0` is the normal steady
> state of a real portal: users author NodeTypes in their own partitions, and those have no CI bake
> by construction — the control instance's live share holds two such types under one user's partition. A coverage gate
> would never go ready.

> 🚨 **A `PreWarm__*` key in a values file does nothing until the configmap renders it.**
> `deploy/helm/templates/memex-portal/config.yaml` enumerates keys explicitly — it does not iterate
> `.Values.config` — so an untemplated key is dropped with no warning from helm, kubectl, or the
> portal. `PreWarm__PrebuiltBundleRoot` was set in `values.aks.yaml` from the day this lane shipped
> while the configmap never rendered it, so every chart-deployed portal ran with the consuming half
> inert and recompiled content CI had already baked for it. Adding a key to a values file is half
> the change; `PlatformBakeLaneGuard.EveryPreWarmKeyInValues_IsTemplatedInTheConfigMap` asserts the
> other half.

## The delivery: main-cd bakes IN THE IMAGE, then publishes

`main-cd`'s **`publish-bake`** job runs the content the image itself embeds — the `Doc` tree, staged
by `.github/scripts/stage-doc-gate.sh`, the same staging the PR gate judges — in **two steps against
the `mw-plugin-test` image this very CD run built and promoted**:

```
docker run … --entrypoint /app/mw-plugin-test "$IMAGE" compile /repo/doc \
  --output /bake --allow /repo/doc-gate.allow --source-sha "$SHA"     # the BAKE — no mesh
docker run … --entrypoint /app/mw-plugin-test "$IMAGE" /repo/doc \
  --allow /repo/doc-gate.allow --seed /bake                            # the GATE — consumes it
```

The gate still fails the job: the platform's own shipped content failing to render or execute its
`Tests` areas against the image that ships it is a release defect, and splitting the steps must not
lose that. `PlatformBakeLaneGuard` pins both halves — `--bake-output` (the mesh-driven bake) is
banned in that job, `--seed` is required, and the bake must come first. The job then copies the
resulting bundles to the portals'
shared storage (`.github/scripts/publish-bake-bundles.sh`), laid out
`prebuilt-bundles/<identity>/<source>/<bundle>.zip` with `platform-surface.json` beside them,
sealed by a `_complete` sentinel written strictly LAST. Each booting pod seeds ONLY its own identity's SEALED source directories
(`ShippedPrebuiltBundles.SeedPublishedRoot`, config `PreWarm:PrebuiltBundleRoot`) before its
sweep — an unsealed or torn publication (a publish that died mid-way) is refused loudly and the
sweep compiles instead. "Rebuild only when we need to" applies to the publish too: when the
identity's directory is already sealed — an internal-only merge resolves the same surface
identity as its predecessor — the script skips with a notice instead of re-uploading. See
[The Continuous Delivery Contract](/Doc/Architecture/ContinuousDeliveryContract)
for the job's preflight discipline and the dependent-repo dispatch.

🚨 Replacing a publication **unseals it first**, on purpose, so nobody can read a mix of old and new
bundles under a stale sentinel — which means the directory is deliberately unreadable for about a
minute and a half, per target, per publish, and the `plugins` prefix has two writers.
[Sealed Publication Reads](/Doc/Architecture/SealedPublicationReads) is the reader's half: the three
answers that window produces (`404` / `503` / `412`), the generation that lets a multi-read consumer
pin one publication instance, and what is still not closed.

### 🚨 CD compiles ONLY what the image embeds — everything else is adopted

The bake is scoped to `src/MeshWeaver.Documentation/Data`, the one tree every portal ships inside
itself (`Memex.Portal.Shared` references `MeshWeaver.Documentation`). Nothing else, on purpose:

| Content | Who bakes it | Why not CD |
|---|---|---|
| node-repo content (Plugins, Education, Reinsurance, SocialMedia) and **Store** packages | each repo's own `node-repo-publish-bake` lane, against the same image ⇒ the same identity | it arrives **already compiled** and is adopted; `main-cd.yml` checks out no other repository, so it could not compile them even by accident |
| `samples/Graph/Data` | nobody — compile-**gated** only | no deployment embeds them, and the control instance receives them over the GitHub link into the `MeshWeaver` partition, where node paths read `MeshWeaver/samples/Graph/Data/ACME/…` while bundles are keyed `ACME/…`. The seeder matches by node **path**, so the bundles are inert everywhere. Measured: 7 packages / 24 assemblies per CD run for bytes nothing can adopt |

So the CD bake is **1 package / 4 assemblies**, down from 8 / 28 when it also baked the samples.
Correctness of the samples content is unaffected — `dotnet-test.yml`'s doc-gate still compiles,
renders and tests both trees on every PR. What changed is only that CD stops *shipping* assemblies
no deployment can use. `PlatformBakeLaneGuard` pins both halves of this: the Doc tree must be baked,
the samples tree must not, and the workflow must check out no other repository.

The end state this serves is a boot that compiles nothing: with the four satellites publishing under
the pods' identity, a prod portal boot reached `compiled=0 alreadyBaked=84` — everything adopted,
nothing rebuilt. The platform's own `Doc` types are the remaining slice, and this lane is what
delivers them.

Three properties fall out of baking in the image rather than shipping a CI artifact across jobs:

- **the identity always matches**, by construction — producer and consumer are the same binaries,
  so there is no compatibility question left to get wrong;
- **the bake is a stronger gate**, not just a producer: it proves the platform's shipped content
  compiles, renders and passes its `Tests` areas against the binaries that actually SHIP. A red
  bake fails CD loudly (the images are already promoted; nothing silently ships less);
- **there is no "nothing to publish" state.** The old lane had one — a reuse-green Build-and-Test
  run produced no artifact and the publish warned and skipped — which is the shape that let a lane
  publishing to an unusable identity look healthy for a whole release train.

The platform deliberately does not call `node-repo-publish-bake.yml` even though the two lanes are
the same idea: it authenticates to the registry by OIDC rather than the reusable workflow's
username/password secrets, and it bakes **two** trees against **two** known-debt ratchets in one
bake directory, where the reusable workflow bakes one mount. Both run the identical publish script,
which is the part that must never drift.

## Retention: the published store is pruned by REFERENCE, never by age alone

The current policy is the 30-day age window and release/consumer protection contract in
[Released Artifact Retention](/Doc/Architecture/ReleasedArtifactRetention) (#3842).
It supersedes the earlier request to keep ten CI builds. Module repositories resolve
the released platform at run time; retention must not restore platform pins.

Every CI build that publishes a bake adds one `<root>/<identity>/` directory to the store, and until
this pass nothing ever removed one. Measured 2026-09-08 on the control instance through its
API: the `/data` share (16384 MiB) had **3 MiB free**; `prebuilt-bundles` held **13398 MiB in 482
identity directories**, `modules` 2269 MiB, `assembly-cache` 704 MiB. A full share truncates writes
silently and reports the failure far from the cause — every runtime NodeType recompile landed as
`Bad IL format`, and CD's bake read-back got `ResourceNotFound` for 39 of 45 files.

### The rule, stated once for two stores

The same required outcome applies to this store and the container registry (#3438):

> **An artifact that anything pins, names, runs or may adopt is kept — regardless of age and
> regardless of how many newer ones exist. Only an artifact NOTHING references is collected, and an
> artifact whose references cannot be READ counts as referenced.**

Registry protection must cover advertised last-green sets and their consumers; the
legacy pin scanner is still a migration component, not that complete inventory. In
this store the following KEEP rules are ORed (`PrebuiltBundleStore.Plan`, `MeshWeaver.Hosting`):

| # | an identity directory is kept when… | why that is a reference |
|---|---|---|
| 1 | it is the framework identity **this process runs** | its own boot and every install-time adoption read it |
| 2 | a **clean release marker** `_releases/X.Y.Z` names it | support has not been established as ended, so official releases stay available |
| 3 | a NodeType record's **adoption stamp** (`CompiledFrameworkVersion`, written by `PrebuiltAssemblySeeder` and by every local compile) names it | a record was built under it; a re-seed may ask for it again |
| 3b | a Deployment reference or registered instance report identifies it, directly or through `_releases/<version>` (`PinnedPlatformReferenceSource`) | running consumers need their adopted version regardless of age; an unresolved version aborts cleanup rather than keeping nothing |
| 4 | it holds the **newest sealed publication per source for each represented major** | a registry can serve consumers on a different major from its own process; unsealed successors cannot displace this protection |
| 5 | its newest content write or a release marker naming it is younger than **30 days** (or an explicitly longer `MinimumAge`) | rapid publishing must not delete recent history; this covers sealed and unnamed identities alike |
| 7 | a source under it is unsealed and younger than `UnsealedGrace` | additional in-flight publication protection; the 30-day floor also applies |
| 8 | its seal **cannot be read** | unreadable is never unreferenced (the modules GC's #2509 rule) |

Everything else is collected **oldest first, one identity at a time**, each removal logged with the
bytes reclaimed. The sentinel of every source is deleted before the directory, so a reader that
lists mid-removal sees "unsealed" and backs off rather than a sealed listing whose bundles are
vanishing. The `-ci` **markers** of a removed identity — and of an identity already gone for longer
than the minimum age — are removed with it, so `_releases/` does not grow forever; a clean release marker
is never removed. The release gates read the same directory
([Release Availability Gates](../ReleaseGates)), so a retired `-ci` version simply reads as
"published no bake" there, which is the truth once its bundles are gone.

**Fail closed, the way `ModuleSetStore.Prune` does.** A store that cannot be listed, or a release
marker that cannot be read, or a consumer version that cannot be resolved, aborts the pass with nothing collected — which identity an unreadable
marker names is unknown, so no identity can be called unreferenced. The NodeType stamps are read
from the mesh on every pass (system-scoped, mesh-wide — the pre-warmer's own enumeration); an
enumeration that cannot be taken aborts that pass too. A removal that fails is counted and the
rest proceeds; a half-removed identity reads as unsealed to every reader and the next pass plans
it again.

**Scope.** This sweep is **identity-level**. The per-source generation retention that follows a
pointer swap (`_current`) is the publisher's, at the end of its own run —
[Sealed Publication Generations](../SealedPublicationGenerations) § Retention — and this pass
never reaches inside a kept identity.

### Where it runs

`PrebuiltBundleRetentionHostedService`, registered by `ConfigureMemexMesh` beside the modules GC
(`AddModuleGenerationsGc`) — the two are sibling collectors of the same volume and run the same way:
registered at boot, never run there; kicked from `ApplicationStarted`, behind `PreWarmCompletion`
so a listing of thousands of files on a network share never shares a window with the boot compiles;
blocking filesystem work on the file-system `IIoPool`, never a hub. Then **recurring**, every
`Interval` (default daily); passes never overlap. Inert without `PreWarm:PrebuiltBundleRoot`.

| key | default | meaning |
|---|---|---|
| `PreWarm:PrebuiltBundleRetention:Delete` | `true` | `false` measures and reports only |
| `PreWarm:PrebuiltBundleRetention:MinimumAge` | `30.00:00:00` | may extend the window; values below 30 days cannot shorten it |
| `PreWarm:PrebuiltBundleRetention:KeepNewestPerSource` | ignored | legacy key retained for compatibility; no count-based cleanup rule |
| `PreWarm:PrebuiltBundleRetention:UnsealedGrace` | `02:00:00` | rule 7 |
| `PreWarm:PrebuiltBundleRetention:Interval` | `1.00:00:00` | the recurrence |

Every pass appends to the ledger `<root>/_retention/ledger.txt` — one line per pass (kept / would
collect / collected, with bytes) and one per removed identity and retired marker — and records its
last result on `PrebuiltBundleRetentionStatus` (a mesh-scoped singleton). There is no on-demand
operator surface in core: the `assembly-cache-prune` Job is a chart object in the private `Memex`
repository, not a wire message, and none is invented here; a pass on demand is a pod restart.

### The free-space signal

`/health` now carries **`data_volume_free_space`** (`DataVolumeHealthCheck`,
`Memex.Portal.ServiceDefaults`, evaluated by `DataVolumeFreeSpace` in `MeshWeaver.Hosting`):
**Degraded** — never Unhealthy, pulling the pod frees nothing — when the volume any configured
store root sits on (`PreWarm:PrebuiltBundleRoot`, `Modules:Root`, plus any `DataVolume:Paths`) has
less than `DataVolume:MinimumFreeBytes` free (default 1 GiB), naming the path, the used and total
bytes; Degraded too when a configured path cannot be measured; Healthy with nothing configured. The
retention above is what keeps it green.

### What fills it: the usage census

The free-space signal says THAT the volume is full, never WHAT fills it. Four writers share it —
`modules/`, `prebuilt-bundles/`, `assembly-cache/` and the CI publisher, which writes the share
directly and logs nothing on any portal — and the retention passes reported at Information, which the
cluster does not ship (see the outcome line below, #6991). On the public instance the 128 GiB share sat at 2–3 MiB free for 33 hours
(#6983) and a fix aimed at one writer shipped without anyone being able to say whether it was the
one.

`/health` therefore also carries **`data_volume_usage`** (`DataVolumeUsageHealthCheck`, evaluated by
`DataVolumeUsage` in `MeshWeaver.Hosting`): the last background walk of each configured data root —
nested store roots fold into their parent, so `/data` is walked once — with every top-level
directory's bytes, files, entry count and newest write, biggest first, and its five largest
children (the identity directory, module generation or NodeType directory that holds the space).
A directory that is another volume's mount point (`/data/dumps`) is named and not counted; a
directory that cannot be enumerated is counted, and the numbers then say they are a floor.

- **Read-only.** The walk enumerates and stats; it never writes or deletes.
- **Off the probe.** It runs in `DataVolumeUsageHostedService` on the file-system `IIoPool`, behind
  the bake, then every `DataVolume:UsageInterval` (6 h, floor 15 min); the check prints the last
  reading.
- **A census.** It carries the census tag, so it prints whatever its status. "NOT MEASURED YET" and
  "no data volume configured" are their own sentences. It is Degraded only when a walk faulted or
  could not read its root.
- **Read it through the control instance**, never the cluster: a `Sample` action
  (`{ "requestedAction": "Sample" }`) captures each replica's `/health` body on `Ops/Status/<id>`.

### What each pass did: one Warning outcome line

The census answers *what fills the volume*; it cannot answer *what the last sweep did*. The cluster
ships only Warning and above to Loki, and every collector of the volume used to report its outcome
at Information, so whether a pass ran, what it removed and whether it refused were all unreadable
(#6991). Each collector now writes **exactly one Warning line per pass**, tagged `pass outcome`:

| collector | runs | outcome line |
|---|---|---|
| prebuilt-bundle retention | at boot and every `Interval` (daily), per replica | `PrebuiltBundleRetention: pass outcome — REPORT ONLY / COLLECTED / ABORTED / INTERRUPTED / FAULTED …`; `PrebuiltBundleRetention: pass STOPPED — …` when its lease ended the pass |
| assembly-cache retention | once per pod start | `AssemblyCacheRetention: pass outcome — REPORT ONLY / COLLECTED / ABORTED / INTERRUPTED / FAULTED …` |
| modules GC | once per pod start | `Modules GC: pass outcome — COLLECTED / FAILED CLOSED / SKIPPED / INTERRUPTED / FAULTED …` |

All three write that line through one type, `PassLedger` (`MeshWeaver.Mesh.Threading`). It records
exactly one outcome per pass (a second one throws). It also owns the pass's step boundary,
`Step(ct)`. When the I/O pool cancels the pass (a teardown drain), the ledger records an
`INTERRUPTED` outcome carrying what the pass removed so far, and throws
`OperationCanceledException`. The hosted wrappers report that cancel as teardown, never as
`FAULTED … nothing was collected`. The verdicts are the open constants `PassOutcome`; the modules
GC adds its own `FAILED CLOSED`. Before the ledger, only the prebuilt-bundle pass had `INTERRUPTED`.
The modules GC logged `CANCELLED` and returned as if it had finished, and the assembly-cache sweep
did not look at its token at all. A cancel changes how much of a plan one pass reaches, never what
the plan collects.

Each carries the **denominator** (what was scanned and its bytes), what was removed or would be,
and what was **kept, counted per KEEP rule** (`live=1, window=612, release-marker=40` —
`PrebuiltRetentionKeepRule`, `AssemblyCacheKeepRule`). The tally is bounded by the number of rules,
never by the size of the store, which is what makes Warning affordable: a pass is one line, a few
hundred bytes. The itemized lists — every kept identity with its reason, every removed directory —
stay at Information, because they scale with the store (811 identities on one share) — and so do
the per-item FAILURES (a directory, file or set record that could not be removed or read): each is
itemized at Information and COUNTED on the outcome line, so N failures never become N shipped lines.
A pass that aborts or faults (`… ABORTED: … NOTHING collected`, `… FAULTED: … faulted — nothing was
collected`) carries the same `pass outcome` tag and is then the pass's only Warning line. The one
deliberate exception: a modules-GC reference record that cannot be READ stays an Error per file — a
corrupt record is a defect to triage, not a retention outcome — and the outcome line says `FAILED
CLOSED` with the count. Per-write eviction in the assembly store (`Assembly cache: evicted …`)
is not a pass — it fires on every compile — and stays at Information.

Three paths that used to break the one-line rule (#7349) now keep it:
- **The prebuilt-bundle ledger is written BEFORE the outcome.** When the append fails (a full
  volume, `_retention` turned into a file), the outcome line ends with `The ledger was NOT written
  (…)` and the exception goes to Information — never a second Warning.
- **A refused `_current` pointer is counted, not logged per source.** Retention resolves pointers
  through the readers' own resolver but at Information, and every outcome line carries
  `N source pointer(s) refused`. A READER (a portal resolving its publication) still warns: for it a
  dangling pointer is a serving problem.
- **A modules GC with no `modules/` folder reports `SKIPPED`** instead of returning silently, so
  "the pass ran and had nothing to sweep" is never confused with "no pass ran".

The prebuilt-bundle outcome also carries the release-surface counts (`… and N release surface(s)
reclaiming …` / `kept N release surface(s)`) added when per-release surfaces became collectable
(#6990).

Read them through a governed `Logs` action on the control instance. Because aborts and faults carry
the tag too, one query finds every pass, whatever its verdict: `{ "requestedAction": "Logs", "query":
"pass outcome" }`. A host whose every pass aborts therefore still answers with one line per pass,
never with silence; zero lines means no pass ran (or the query is wrong — check it against a host
with a known pass).

## Node repos run the same lane — as reusable workflows

Every satellite content repo (MeshWeaver.Plugins, MeshWeaver.Education, MeshWeaver.Reinsurance,
MeshWeaver.SocialMedia, MeshWeaver.Manufacturing) bakes and publishes its own
content through the SAME contract, and since #1707 the jobs live HERE, as reusable `workflow_call`
workflows the satellites call instead of vendoring. Adoption is **per job**: the target is that
every repo calls `node-repo-publish-bake` (the lane whose script contract must not drift), while a
repo whose variant of a gate carries repo-specific machinery (Plugins' Tests-area ratchet,
Education's course checks) keeps that job vendored until the machinery generalizes.

**`node-repo-ci-failure.yml` (2026-09-12) is the lane that gives a red `main` an audience, and its
adoption is staged: core is wired now, the six satellites wire it in follow-up PRs once the lane is
on `main`.** Every satellite runs its full build on `push: [main]` and once a day on `schedule` (the
per-build platform wave was switched off the same day), and a red run there is attached to no pull
request, no reviewer and no check list: it updates nothing and pages nobody. Maintainer, 2026-09-12:
*"put the ci-failure on all repos, in main; triaging is done by [the control instance]; communicate via MCP —
open a thread with a triage agent; pool such connections by portal."* The caller is two jobs at the
end of `ci.yml` (`ci-failure` on `failure()`, `ci-green` on `success()`, both `needs:` every gate
job, both statically unreachable from a pull request; the template is in the lane's header, and each
satellite's caller is recorded as `pending:` in `.github/lane-caller-grants.yml` until its wiring PR
lands). In every repository that calls it the lane does the same thing: **one** open issue labelled
`ci-main-red` with the exact title `ci-main-red: main is red` and a hidden ownership mark in its body
(`<!-- ci-main-red ledger -->`), whose body is a dated ledger with one entry per red run (run URL,
sha, trigger, failed jobs with links, platform set); a close inside seven days is *reopened* rather
than re-filed, so one outage is one story; the run that goes green comments `green again: <run URL>`
and closes it. **A mechanism may only close an issue it opened:** the ledger owns an issue only when
it carries the label *and* the title *and* the mark *and* was authored by the Actions bot
(`github-actions[bot]`, type `Bot` — the one term a human cannot forge, since the other three are
public fields); anything else is logged and left alone, and the label is deliberately not
`ci-failure` — that is `main-cd.yml`'s delivery alert, found by label alone, and sharing it would let
a CD heal close the CI ledger while CI is still red. Each way the lane POSTs a signed event
(`ci-failure` / `ci-green`, HMAC-SHA256 over the exact body in `X-Hub-Signature-256`, the same shape
as the build fact) to the control portal's inbox at `vars.CONTROL_WEBHOOK_URL` —
`https://control.example.com/api/hooks/Hosting/PlatformBuilds` — after validating that the URL is
https, on `control-webhook-host` (the control instance's host) and under `/api/hooks/`, so a
signature never travels to an arbitrary host; it then judges the inbox's `"signature"` verdict the
same three-way way. The issue writes use the caller's `secrets.GITHUB_TOKEN` with `issues: write`
granted on the caller job, never a GitHub App token (the installation holds no `issues` grant, and an
issue filed by any other identity would never be owned); the ledger logic is
`.github/scripts/ci-failure-ledger.py`, fetched at the lane's `scripts-ref` and self-tested at the
start of every run and in core's `workflow-shell` job. Core's own caller is the same two jobs at the
end of `dotnet-test.yml`; `main-cd.yml`'s `ci-failure` issue records a different subject (an image
set that did not publish), is unchanged, and the two never touch each other's issues.

**`node-repo-retry-transients.yml` is the ONE retry steward — core and every satellite call it.** A
red run whose every failed job is proven infrastructure is re-run once; anything unproven stays red
and the decline names the job. The satellites used to carry the steward as hand-copied inline
shell, and the copies drifted: Manufacturing and Reinsurance read job **logs** only, so a
self-hosted runner death — which uploads no log (`/logs` answers 404) and leaves its reason only in
the job's check-run **annotation**, *"The self-hosted runner lost communication with the server"* —
was declined every time with *"GitHub holds no log (HTTP 404) — cannot prove a transient, no
retry"*, and the `ci-main-red` ledger reopened (MeshWeaver.Manufacturing#84). MeshWeaver.Plugins had
fixed exactly that in its own script (Plugins#1849, #2773) and the fix reached no copy. The decision
now lives in `.github/scripts/retry-known-transients.py`, fetched at the lane's `scripts-ref` and
self-tested on every call (and in core's `workflow-shell` job). What it proves, in order:

| A failed job… | is proven by | example |
|---|---|---|
| with NO failed step of its own | a failure-level **annotation** naming GitHub's own sentence | runner lost communication; runner shutdown signal; Actions budget refused the job |
| whose failed step's log is readable | a named **log** signature (the log alone decides — an annotation never overrides it) | ACR `connection refused`, `api.nuget.org` restore resets, App-token mint 5xx |
| whose failed step left NO log (404) | the **runner-gone** annotation only; never for an EXPIRED (410) log | runner died mid-step (Plugins#2773) |
| whose only failed step is a core lane's verdict step, or that echoes a skipped matrix | nothing by itself — excused only beside a proven transient AND only when its log shows an upstream job did not succeed and none of the step's own findings (the step name is not the proof: the same step also fails on a FULL-scope selection mismatch); then the WHOLE run is re-run (a skipped job does not come back from `rerun-failed-jobs`) | `Exactly the selected bundles were built` with `pack job: failure` |

Only the event's `run_attempt` 1 is judged (and the job listing is pinned to that attempt), so the
retry happens once and never loops — and the run is read AGAIN immediately before the POST: if somebody re-ran it in the meantime (a newer attempt, still running, or already decided), the steward does not retry over them. An input the steward cannot read — the job list, a log that is
not 404/410, the annotations (the caller must grant `checks: read`), the rerun POST — is a RED naming
the read, never a quiet decline. Measured on the run that motivated it: the lane's script, dry-run
against MeshWeaver.Manufacturing run 39014906977, names the one failed job's runner-death annotation
and decides a retry, where the inline copy had declined. The caller template is in the lane's
header; each satellite's caller is recorded as `pending:` in `.github/lane-caller-grants.yml` until
its own PR replaces the copy. A caller that must re-run whole runs passes `rerun-scope: all`.

## 🚨 `node-repo-validate` is not one lane among several — it is where the FLEET-WIDE guards run

The other lanes do a repo's own work. `node-repo-validate` also carries the checks that apply to
every repository, and that makes a hand-rolled copy of it a different kind of mistake:

> **The guards live INSIDE the shared lane. A hand-rolled copy therefore opts out of every guard
> that lane grows LATER — silently, retroactively, and invisibly from the repo that made the copy.**

`check-workflow-timeouts.py` (the 45-minute cap) and `check-pr-secret-preflight.py` (every
PR-reachable `secrets.NAME` is asserted by a preflight) are both invoked *inside* it. Neither
existed when the older copies were made, so nobody chose to skip them — the copy chose, months of
commits later. **A repo that forked a lane before a guard was written looks identical to one that
passes it.**

### Calling the lane is NECESSARY and NOT SUFFICIENT — the PIN must carry the guard

🚨 This is the second half of the same trap, and it is the one an adoption table cannot see. The
lane is pinned by a 40-character sha; a caller whose pin PREDATES a guard calls the lane and still
does not run it. Measured against every satellite's `main`, 2026-09-07:

| repo | `node-repo-validate` pin | secret guard in that pin | `check-pr-secret-preflight` verdict on its `main` |
|---|---|:---:|---|
| MeshWeaver.Reinsurance | `1b5350d54` | ✅ | **0 violations** |
| MeshWeaver.Manufacturing | `1b5350d54` | ✅ | 0 (adopted 2026-09-07, #3504) |
| MeshWeaver.Plugins | `c7fef7a2d` | ✅ | 0 (adopted 2026-09-07, #3504) |
| MeshWeaver.SocialMedia | `0a2b9017d` → `c7fef7a2d` | ❌ → ✅ | **4** — incl. `MW_REGISTRY_KEY` → 0 (adopted 2026-09-07 12:30Z, `9dea3668`) |
| MeshWeaver.Education | `8ffbe4762` → `c7fef7a2d` | ❌ → ✅ | **4** → 0 (adopted 2026-09-07, Education#283) |

**Reinsurance is the control**, and it is what makes the table evidence rather than an assertion:
it is the only pre-existing caller whose pin carried the guard from the start, and it was the only
pre-existing caller at zero. Every other row was a repository that *called the lane* and was *not
checked by it* — until the pin moved. The arrows record the move (MeshWeaver#3576), re-measured
the same afternoon with the guard at core `main` against each repo's `origin/main`: 9/9 secrets
asserted on SocialMedia, 6 of 8 reachable on Education with none unasserted — 0
violations on both. 🚨 A caller whose lane sha carries the guard but whose paired
`platform-ref` does not is STILL not checked: the lane fetches the guard at `platform-ref`, and
answers "a pin older than the guard needs the older lane" (Education#278, a Dependabot bump of
the lane alone, red for exactly this) — which is why the two move in ONE commit.

🚨 And `MW_REGISTRY_KEY` in that column is not a hypothetical: an absent `MW_REGISTRY_KEY`
consumed by a PR-reachable job no preflight asserts is exactly Reinsurance#128 —
`compose-sealed-modules.sh: --registry-url needs --registry-key`, a message that names no secret at
all, one job after a GREEN preflight. The three repos above are one Dependabot pull request away
from the same log.

**So a lane pin is not only a reproducibility knob.** The staleness reporter in each caller's
preflight ("Shared CI logic pinned to `<sha>` — cut N days ago") exists for this: a pin nobody bumps
is worse than a moving ref, because the divergence is silent. Bump every `uses:` and its paired
`platform-ref` in ONE commit.

| Workflow | Job it unifies |
|---|---|
| `.github/workflows/node-repo-validate.yml` | JSON/manifest shape gate — the caller's `scripts/validate-repos.py`, plus the PLATFORM's `.github/scripts/gen-manifests.py` (`--check`, main-only `--check-versions`) fetched at `platform-ref` like compile-check.py, configured by the caller's `scripts/gen-manifests.config.json` |
| `.github/workflows/node-repo-compile-check.yml` | the compile gate — every NodeType's resolved Source vs the assemblies of the digest-pinned platform image |
| `.github/workflows/node-repo-gate.yml` | the tester gate — `mw-plugin-test` over the (optionally affected-narrowed) mount, cross-repo `requires` staged in; since #3022 executed by the tester **as the portal** (`platform-image`, composed gate host, `--app /app`) |
| `.github/workflows/node-repo-publish-bake.yml` | the main-only bake + publication — `compile --output` then `--seed` over the full repo or (opt-in) the affected closure, staged-module exclusion, OIDC publish via the canonical `publish-bake-bundles.sh`; since #3022 the bake compiles against and is keyed to the **portal** (`platform-image` + `platform-image-digest`, both required-or-explicit exactly like the tester's) |
| `.github/workflows/node-repo-tag-modules.yml` | the `<Module>/vX.Y.Z` tag publisher (`scripts/tag-modules.py`) |

The design rules the extraction preserves:

- **Every externally-provisioned value is an explicit input/secret** — nothing implicit, so the
  publish-bake preflight can assert the full set and fail RED naming what to provision. The
  caller keeps its own `preflight` job (and the fork exemption) for the gate lane, and gates run
  unconditionally behind `needs:` — no input-shaped `if:` anywhere (no skip-trapdoors).
- **The publish script has one home** — `publish-bake-bundles.sh` in this repo, next to the
  `ShippedPrebuiltBundles` constants its `_complete` sentinel must keep matching. The reusable
  publish-bake checks this repo out (by `platform-ref`, default `main`) and runs it, retiring
  the per-repo vendored copies. This repo is public, so private satellites call the workflows
  and read the script with their default token.
- **Repo-specific policy stays in the caller**: the digest pin (`MW_IMAGE_DIGEST`) and its bump
  cadence — an unpinned image is an explicit `allow-unpinned` opt-in, never a silent fallback —
  gating (`if:`/`needs:` on the `uses:` job), the `repository_dispatch` receiver, the
  module-bundle job of mixed packages, and each repo's `scripts/` (validate / compile-check /
  affected-modules / tag-modules stay caller-side — they encode the repo's own layout).
- **Adoption renames the required checks**: a reusable-called workflow's check runs report as
  `<caller job> / <name>`, so each repo's required-status-check contexts are renamed in the same
  change that adopts a workflow — a context left at the old name would wait forever. On a
  protected repo this is a required step of the adoption, not an afterthought: SocialMedia's
  contexts are now `validate / Validate node repos`,
  `compile-check / Compile every NodeType (vs core)` and
  `test-repos / Compile + render node repos (MeshWeaver from ACR)`.
  🔒 A later **`@ref` bump does NOT rename anything** — it changes neither the caller's job id nor
  the inner job's `name:` — so the contexts stay valid across bumps. Only renaming a job in the
  reusable workflow would break them, which is why that rename is itself a breaking change to
  every caller's branch protection.
- **The caller PINS the workflow ref** — `@<40-char commit sha>`, never `@main`. See below; this
  is the same rule as the image digest, applied to the CI logic instead of the CI runtime.
- **Staged cross-repo modules are excluded from publication** (e.g. Store is staged so
  `requires` resolve but is owned and published by MeshWeaver.Plugins) — each source directory
  seals independently, which is also why no cross-repo bake ORDERING is needed: a dependent
  repo's publication never contains its dependency's bundles, so there is nothing to wait for.
  The framework-release dispatch fans out to all satellites concurrently.

### Rebuild only what a change AFFECTS — `narrow-by-affected`

> *"When updating plugins, we should check from git history which modules are affected, and we
> should rebuild only these."*

The bake used to be the whole repo, every time — every main push and every scheduled release
poll ran ~40 minutes of Roslyn over every package to republish bundles that, for all but a
handful of them, were the ones already sealed in storage. The stated reason was the atomicity of
the publication, and it was a real constraint applied to the wrong half of the job:

> the `_complete` sentinel is written LAST and lists the whole bundle set, and a portal seeds
> **only what the sentinel lists** — so publishing a delta would not ADD bundles, it would
> REPLACE the sentinel and shrink what every portal adopts.

That constrains what is **uploaded**. It says nothing about what must be **recompiled**. With
`narrow-by-affected: true` the two are separated:

| | |
|---|---|
| **compile** | only the modules the diff affects (+ their dependencies, because the tester's fresh mesh installs what it mounts) |
| **publish** | still the complete set — every bundle not rebuilt is carried forward from the current publication before the seal |

Three pieces, in order:

1. **`bake-scope.sh`** decides. 🚨 **Its baseline is the PUBLICATION, not `github.event.before`** —
   the sealed directory carries `source-commit.txt`, and that is the only commit that answers
   "what changed since the bundles that are actually out there". Diffing the push instead would
   silently under-build after any run that did not publish: a cancelled run, a superseded push, a
   red gate, a re-run of an older commit. Reading the baseline off the publication is
   self-correcting — whatever was published is what we diff against, however many runs it took.
2. **The caller's `scripts/affected-modules.py`** answers. It is the caller's file because the
   dependency edges are the caller's content, and it mirrors the runtime's own resolution 1:1
   (`LocalNodeRepo.CollectDependencies`): changed modules → transitive **dependents** → their
   dependencies, emitted dependencies-first. It ships its own `--self-test`.
3. **`carry-forward-bundles.sh`** keeps the publication whole: every bundle the sealed listing
   names that this bake did not produce is downloaded into the bake directory, so
   `publish-bake-bundles.sh` runs **completely unchanged** over a full set and the resulting
   publication is indistinguishable from a full bake's.

**The bias is toward a full bake, always, and out loud.** Narrowing a build is the shape that
produces a *silent* under-build — a module that should have been recompiled and was not becomes a
stale assembly every portal seeds at boot, and the evidence of the miss is the absence of
evidence. So each of these resolves to a FULL bake, naming itself in the log and the job summary:

- the caller ships no `scripts/affected-modules.py`;
- a `repository_dispatch` (a framework release mints a NEW identity — everything is recompiled
  against it), or any event with no meaningful content diff;
- no sealed publication yet for this identity, a malformed target, or an unreadable sentinel;
- **publish targets that disagree** on the published source or bundle set (one narrowed bake
  carries forward one publication, so it cannot serve two);
- a baseline commit this checkout cannot resolve, or one that is not an ancestor of HEAD
  (history rewritten);
- the selector refusing — an **empty diff** is a broken range, never "nothing to do";
- the selector answering ALL modules: a change under `scripts/`, `.github/`, a repo-root file the
  platform's `NOOP_FILES` does not name, or **a module directory that no longer exists**. That last
  one is why a DELETED module still shrinks the publication correctly.

> 🚨 **The MODULE lane's copy of this decision — `node-repo-scope.py` — had two blind spots that
> made "a repo-root file" and "the two `NOOP_DIRS` copies differ" cost a full run each, measured at
> 105 jobs / 345 job-minutes for a one-file documentation diff and at *every pull request three
> satellites ever opened*. Both are closed, with the falsification evidence and the numbers:
> [What a Pull Request Rebuilds](/Doc/Architecture/BuildScopeNarrowing).**

And one verdict that is neither: **`scope=none`**, when the sealed publication already records
*this* commit for *this* identity. It is a positive finding — read from every target, logged with
both shas and an explicit green step, never a grey skip — and it is what the every-30-minutes
release poll hits almost every time it runs. `publish-bake-bundles.sh` already skipped the upload
in that case; nothing had ever gated the 40-minute build in front of it. Such a run still owes the
fleet REGISTRY: under the prefix lock it reads the identity tag and, when a failed registry push left
it stale, delivers the live share publication itself — verified against its own stamps
([Sealed Publication Generations](../SealedPublicationGenerations), #7323).

🚨 **A content-unchanged `none` also requires the COMPOSED module set to be sealed**
(MeshWeaver.Plugins#7502). The module packages a publication seals (`modules/_index`) are chosen by
the caller's `module-artifacts` input, so adding one is a `.github/` change, which owes no module
leg under `ci-paths-owe-no-module-leg`. On Plugins #6306 the run composed `import.module.nupkg`, the
content diff said `none`, and the live publication kept its old eight-module index while every
downstream bake that needed `Import` stayed red. The lane therefore reads the scope twice: the step
`scope-read` decides before staging (its selector must not see staged directories), and the step
`scope` (`bake-scope.sh --seal-set-check`, after the external-modules step) turns that `none` into a
named `full` when an own package in `SEAL_MODULES_DIR` is missing from the index the first reading
recorded. Every later step reads `steps.scope`. The re-read under the publication lock applies the
same check, because `SEAL_MODULES_DIR` is in the job's environment by then.

A **missing** carried-forward bundle is fatal: the only alternatives are "publish less than is
published today" and "stop", and shrinking is the one that fails silently. The job goes red with
the bundle named, and the existing publication stays sealed and intact because nothing has been
written yet.

`narrow-by-affected` is mutually exclusive with `pre-bake-script` (a hook that builds its own
mount owns its composition) — asserted in preflight, not resolved silently at run time. Both
scripts carry `--self-test`, run on every platform PR from `dotnet-test.yml`'s preflight job, and
both are proven non-vacuous by mutation: delete any single fallback and the step goes red.

**Still full, deliberately:** a framework release. A new identity has no publication to carry
forward and every module must be compiled against the new binaries — which is also what makes
that bake the gate that catches an API removal (the 2026-08-09 `AddTracking` outage) before every
portal parks at its next restart.

### 🔒 The workflow ref is PINNED — and bumping it is a deliberate act

Every satellite calls these workflows at an **immutable commit**, never at `@main`:

```yaml
  test-repos:
    needs: [preflight, validate]
    uses: Systemorph/MeshWeaver/.github/workflows/node-repo-gate.yml@731620dc6be030c964aa2c6a1e87ac11a1e6bfc4
```

**Why.** The platform *image* is pinned by digest so CI is reproducible and an image regression
lands on the commit that bumps the pin. The CI *logic* needs that for the same reason and with a
**wider blast radius**: on `@main`, a single edit to a reusable workflow changes **every
satellite's gates at once**, no satellite's PR can reproduce yesterday's behaviour, and *"did my
change break this, or did the shared workflow move under me?"* stops being answerable — that exact
question cost a full day on MeshWeaver.Education. Pinned, the answer is in `git log` of the
caller's own `ci.yml`.

**Why a SHA and not a version tag** (`node-repo-workflows-v1` and friends):

- A tag is **mutable**. Moving it changes all satellites simultaneously with **no commit in any
  satellite** to attribute the change to — the blast radius stays exactly as wide as `@main`, only
  the trigger moves from "someone edited a workflow" to "someone moved a tag". A SHA is what makes
  the bump *be* a satellite commit, which is the entire point.
- It is the digest's analogue: a SHA is to a workflow what a digest is to an image; a tag is
  `:latest`.
- It matches what the callers already do — `MW_PLATFORM_REF` is a full 40-char platform SHA with
  this same rationale beside it. One convention, not two.
- `node-repo-tag-modules` exists to guarantee a module tag is never *"silently moved under everyone
  who pinned it"*. A moving `uses:` tag would be precisely that, for CI logic.

GitHub does **not** allow the `uses:` ref to come from an input, an `env`, or any expression — it
must be a literal — so a `workflow-ref` input is impossible and the SHA lives literally on each
`uses:` line in each caller.

**A reusable-workflow change does not reach the satellites until each one bumps. That is the
point, not a bug**: it is what turns a shared-workflow regression from a simultaneous four-repo
outage into one satellite's PR that goes red and is trivially attributable.

#### How a bump is triggered

The pin is bumped **by the person who changes a reusable workflow**, as the last step of that
change — the platform PR lands first, then one follow-up PR per satellite. Concretely:

1. Merge the `node-repo-*.yml` change to the platform's `main`; note the merge commit.
2. In each satellite that calls the changed workflow, replace the SHA on **every**
   `Systemorph/MeshWeaver/.github/workflows/node-repo-*.yml@…` line — all of them, in **one**
   commit, so a repo never runs two different revisions of the shared contract.
3. Open the PR and let the repo's own gate suite run against the new logic. This is where a bad
   shared workflow surfaces: on the bumping PR, in the repo it affects, attributable to the bump.
4. Repeat per satellite. They may lag each other; each bump is independently revertable.

Adopting a *new* workflow additionally renames that repo's required contexts (previous bullet); a
plain bump does not.

#### Staleness is surfaced, not scheduled

A pin nobody bumps is worse than a moving ref: the satellites diverge in silence and the shared
workflow's fixes never land anywhere. So each caller's **`preflight` job prints the pin's age on
every run** — in the job someone already opens when a gate goes red:

```
workflows pinned to 731620dc6…, cut 3 days ago (2026-08-17T09:45:53Z)
```

Past `STALE_AFTER_DAYS` (30) the step summary adds a **"a bump is due"** callout pointing back
here. This is the same instinct as the known-debt allow-lists — surface staleness at the point of
use rather than inventing a place people must remember to check — and it is deliberately *not* a
scheduled job that opens issues.

Two properties that make the age trustworthy rather than decorative:

- **The SHA is read back out of the caller's own `uses:` lines**, never kept as a second copy that
  could drift from the pin actually in force. A **partial bump** (one caller moved, the rest left
  behind) is therefore reported as *"pins disagree"* instead of averaged into one age.
- **It is a reporter, so it never fails the run** — a red preflight would block every gate on a
  GitHub API blip. Every miss is announced (`::warning::` plus an explicit *age UNKNOWN*): it can
  report nothing, but it cannot fake freshness. 🚨 Note `gh` writes its error body to **stdout**,
  so an emptiness check is not enough to detect an unresolvable SHA — the step validates the
  timestamp's shape.

#### The one ref that still floats, on purpose

`node-repo-publish-bake`'s **`platform-ref` input still defaults to `main`**. It selects the
checkout of the canonical `publish-bake-bundles.sh`, whose bundle layout and `_complete` sentinel
must keep matching the `ShippedPrebuiltBundles` constants in the **portal that consumes** the
bundles — and the portals self-update from `main`. Pinning that to a satellite's cadence would let
a satellite publish in a layout the live portals no longer read. It is the publish *script*
tracking its consumer, not CI logic tracking a moving trunk; pin it (the input exists) only to
bisect a script regression.

The satellites' OIDC publish is **provisioned** (2026-08-17): the Azure managed identity
`github-actions-bake` (in the cluster's resource group) holds *Storage File Data Privileged Contributor* on the
portals' storage account and carries 8 federated credentials — the four satellite repos × the two
GitHub subject formats (classic and immutable; **register both, always** — see
[The Continuous Delivery Contract](/Doc/Architecture/ContinuousDeliveryContract)) — with the
`AZURE_CLIENT_ID` / `AZURE_TENANT_ID` / `AZURE_SUBSCRIPTION_ID` secrets set on all four repos.
**A red publish-bake was designed debt until 2026-08-17 and is a real failure after it** —
treat any surviving allowlist or "credentials pending" reference to a satellite's publish lane
as historical.

### 🚨 Following the release is a POLL in every satellite — and only one repo had it

> 📅 **2026-09-12 — the poll is now the PRIMARY run, not the fallback.** The per-build
> `meshweaver-framework-released` wave is off by default (`Hosting:PlatformBuilds:BroadcastFrameworkReleases`,
> Plugins#1707) and no satellite lists the type; each repo's daily `schedule` resolves the newest
> SEALED set itself (`scripts/resolve-platform.py`, #3842 — not the `:main` tag the table below
> names) and runs the full bake against it. The four-part shape below remains the reason a satellite
> carries the poll at all; the cadence rationale is `Hosting/BuildAndReleaseProcess` (MeshWeaver.Plugins; `get Hosting/BuildAndReleaseProcess` on the control instance's MCP).

**This is the single defect that makes a fleet boot on an identity nobody baked, and it has been
rediscovered at least four times. Read this before touching a bake trigger.**

Two cadences produce the bundles and consume them, and they do not match:

| | minted by | how often (measured 2026-08-22) |
|---|---|---|
| a framework **identity** | every platform `main` merge (`promote` phase C arms `memex-portal-ai:<version>`) | **1733** release-shaped portal tags |
| a **bundle** for that identity | a satellite `publish-bake` run | a handful of pushes per repo per day |

An instance self-updates to the newest release tag. If no satellite baked against *that* release,
`prebuilt-bundles/<identity>/<source>/` does not exist, every pod falls back to the in-mesh Roslyn
sweep, and the boot takes minutes instead of seconds. **The bundles are not missing because
publication is broken — they are missing because nothing told the satellites a release happened.**

So a satellite must **follow the release**. The event comes from the registry instance: its
`PlatformBuildInboxWatcher` dispatches `meshweaver-framework-released` to every repository the
`Hosting/Deployment` records name as a registry source, from the build fact core CD POSTs into
`Hosting/PlatformBuilds` — core itself dispatches to no repository (its `notify-dependents` fan-out,
which discovered subscribers by reading other repositories, was withdrawn on 2026-09-03; the earlier
PAT-driven variant was removed on 2026-08-21 for the same reason — credentials that let one repo
drive another's CI are not the architecture we want). The `schedule` poll below is the FALLBACK, and
a satellite carries it because a lost dispatch must cost one delayed wave, never a fleet held on
stale bundles. A poll needs nothing provisioned and nobody to remember; it uses the ACR credentials
the satellite already has for its gates.

#### The four parts — a repo has ALL of them or it follows nothing

1. **`on: schedule:`** with a cron. Stagger the minute per repo so four repos do not wake together.
2. **A `framework-release` concurrency lane** that `schedule` shares with `repository_dispatch`:

   ```yaml
   concurrency:
     group: ${{ github.workflow }}-${{ (github.event_name == 'repository_dispatch' || github.event_name == 'schedule') && 'framework-release' || github.ref }}
     cancel-in-progress: true
   ```

   🚨 **The schedule MUST be in that lane.** A scheduled run carries the DEFAULT BRANCH ref, so left
   in the `github.ref` group it shares the main-push group and — with `cancel-in-progress` — a
   half-hourly poll can cancel a main run part-way through `tag-modules`, work the scheduled
   replacement does not do and nothing else recovers. Release polling supersedes release polling;
   it never supersedes a push.
3. **A `FOLLOW_RELEASE` bake-target resolution** in `preflight` that resolves **BOTH images of one
   wave** — the tester AND the portal — and passes both down; on a push keep both pins (that bake
   certifies the bits the gates just ran). It must **fail loud** when either digest cannot be
   resolved — a silent fall back to a pin republishes an already-published identity and leaves the
   instance held, reporting success.

   🚨 **BOTH, from ONE tag. Resolving only the tester is the defect this list used to prescribe**
   (this page said "resolve the digest `MW_TEST_IMAGE` currently points at" and stopped there, which
   predates the portal becoming a second required image in MeshWeaver#3022). A caller that moves the
   tester on a release trigger and leaves `platform-image-digest:` a literal composes **two CD
   waves**, and the lanes refuse it by name:

   ```
   framework-identity: MISMATCH — the bake published under 's4e84d301…'
   but '/portal' resolves 's556a0d43…'.
   ::error::the tester image and the platform image do NOT resolve one framework identity
   ```

   Measured 2026-09-08: MeshWeaver.Manufacturing's poll failed this way in its `test-repos` gate
   (Manufacturing#67) and another satellite's in its `publish-bake` — two repositories, one
   recipe, both of them faithful to what this page used to say. MeshWeaver.Reinsurance#179 is the
   landed shape.

4. **`schedule` in the `publish-bake` job's `if:`** — parts 1–3 do nothing if the bake itself is
   still gated to pushes and dispatches.

#### What a wake is entitled to resolve — the set is named by the wake, never by a floating tag

| trigger | how it learns the identity | tester | portal |
|---|---|---|---|
| `push` / `pull_request` | the repo's PIN | `MW_IMAGE_DIGEST` | `MW_PORTAL_IMAGE_DIGEST` |
| `meshweaver-framework-released` | `client_payload.version` | `<tester>:$version` | `<portal>:$version` |
| `meshweaver-upstream-published` | the upstream's payload | `client_payload.image` | `client_payload.platform_image` |
| `schedule` (the poll) | it resolves a moving tag itself | `<tester>:main` | `<portal>:main` |

🚨 **`:main`, never `:latest`, for the poll.** `promote` phase B applies `main` to *every* repository
of the set but `latest` to `mw-plugin-test` **only** — the portal repository deliberately carries no
`latest`, so deriving the portal's tag from `vars.MW_TEST_IMAGE`'s `:latest` yields
`'memex-portal-ai:latest' returned no digest` and reddens every release wake (Reinsurance run
34179478079, 2026-09-08). `mw-plugin-test:main` and `:latest` are the same object, so the poll sees
exactly what it saw before; what changes is that the portal is now resolvable at the same tag.

🚨 **`node-repo-publish-bake.yml` already resolves branch for branch and `node-repo-gate.yml` does
not.** The bake lane reads `client_payload` itself, so a dispatch wake composes one wave there even
when the caller hands it a mixed pair — which is why Crm's `meshweaver-upstream-published` wakes are
green while its poll is red. The gate lane reads no payload at all and takes the caller's two inputs
verbatim. **So the caller is the only place where both lanes can be made to agree, and it must
resolve both halves itself on every release trigger.**

#### A missing upstream publication is a WAIT — and it still fails RED

`upstream 'plugins' has no SEALED publication … for identity <id>` is a fact about the **upstream**,
not about the repository whose run is red. Both lanes refuse it — `node-repo-gate.yml`'s seed and
`node-repo-publish-bake.yml`'s `check-release-availability.sh` gate — and both refuse on **every**
trigger. There is no exit-zero arm, no `continue-on-error:` and no `if:` asking about an input: a
gate that cannot fail is not a gate. What the event changes is what is *said*, never whether the
gate runs.

| the run was | it learned the identity from | an unsealed upstream means |
|---|---|---|
| `push` / `pull_request` | the repo's PIN | **the PIN is wrong** — move it to an identity the upstream has published for |
| `repository_dispatch` | the wake's own payload | the wave is mid-flight — a WAIT |
| `schedule` | a moving tag the run resolved itself | nobody promised the upstream published for it — a WAIT |

**What re-enables a waiting run** is the upstream's own `publish-bake`: on sealing, it POSTs the
publication to the control instance, which dispatches `meshweaver-upstream-published` to every
repository declaring that source. The wake carries **both** images of the upstream's wave, so the
rebuild lands on the identity the dependency is actually sealed for. Measured 2026-09-08 on
a satellite — a `meshweaver-framework-released` run failed the availability gate at 15:36Z and
the `meshweaver-upstream-published` wake for the same set succeeded at 16:01Z.

🚨 **The poll does NOT retry the identity it failed on**, and this lane's message used to claim it
did. A poll **resolves the platform again**, so the next run asks about whatever has been promoted
since — a different identity. Waiting for tomorrow's poll to clear today's is waiting for something
that never happens.

> 🚨 **Historical wording, corrected 2026-09-14 (#3583).** This paragraph used to say the poll
> "re-resolves a *moving tag*". It has not done so since the satellites adopted
> `scripts/resolve-platform.py`: the `schedule` path resolves **the newest platform-SEALED set**
> (`--wait-for-seal 900`), and the reusable lanes do the same when called with empty digests
> (`39caeed993`, 2026-09-12). The conclusion above is unaffected — the set it lands on is a
> different one each poll, which is what makes it no retry — but the mechanism is not a tag, and
> reading it as one put an already-implemented item ("4b") on the open list twice. See
> [Framework Identity Churn](../FrameworkIdentityChurn) → *Second correction*. The dispatch above is the only thing that re-asks the question, and if no wake ever
arrives then the upstream is not publishing for released identities at all — **that is the
upstream's red**, visible on its own `publish-bake` and its own poll, and nothing in the dependent
repairs it.

🚨 **Do NOT "fix" this by having the poll walk back to the newest identity that HAS a complete
publication.** It reads like a narrowing and it is a fallback: an upstream that stops publishing
would leave every dependent's poll green forever, which is the same trapdoor as falling back to the
pin — *"a silent fall back to the pin republishes an already-published identity and leaves the
instance held, reporting success"*, one bullet up. The condition is reported once, at its source.

Use `docker manifest inspect -v … | jq '… .Descriptor.digest'`. **Not**
`imagetools inspect --format '{{.Manifest.Digest}}'`: that template reads a member an OCI manifest
does not carry, so it yields nothing and every scheduled run takes the fail-loud branch.

#### Measured 2026-08-22 — three of four repos followed nothing

Counting occurrences in each repo's `origin/main:.github/workflows/ci.yml`:

| Repo | `schedule:` | `FOLLOW_RELEASE` | followed releases? |
|---|---|---|---|
| **MeshWeaver.Plugins** | 1 | 2 | ✅ |
| MeshWeaver.Education | 0 | 0 | ❌ pushes only |
| MeshWeaver.Reinsurance | 0 | 0 | ❌ pushes only |
| MeshWeaver.SocialMedia | 0 | 0 | ❌ pushes only |

All four follow releases as of 2026-08-22 (Education #195, Reinsurance #80, SocialMedia #46), on
staggered crons in dependency order: Plugins `17,47`, SocialMedia `7,37`, Education `32` (hourly —
a run there boots four disposable meshes), Reinsurance `22,52`.

🚨 **MeshWeaver.Education satisfies part 3 differently, and the grep below reports it as a
ZERO.** It has no pin to diverge from: it deliberately tracks `mw-plugin-test:main`, so its existing
"Resolve the bake image" step already targets the current release on a poll and it carries no
`FOLLOW_RELEASE` variable at all. That is correct, and `:main` IS the newest promoted release —
promote phase B moves the tag in the same job that arms the release in phase C. **Do not "fix" it by
adding the variable**; check that the repo resolves a released image on its poll, by whatever means
its bake target is chosen. Counting a string is a shortcut, and this is the row where the shortcut
lies.

All three carried the `repository_dispatch` receiver and a comment calling it *"DORMANT until the
platform provisions…"* — so the wall of green ticks was truthful about the gates and silent about
the fact that nothing had baked for the current release in weeks.

🚨 **A dormant receiver reads exactly like an armed one.** That is the whole trap, and it is the
same shape as `if: ${{ vars.X != '' }}` on a gate: *the evidence that it did not run is the absence
of evidence.* Do not conclude a repo follows releases because it has a `repository_dispatch:` block.

**Re-measure before acting on that table** — it is a snapshot, and this is exactly the kind of
thing that gets fixed in one repo and left in three:

```bash
for r in MeshWeaver.Plugins MeshWeaver.Education MeshWeaver.Reinsurance MeshWeaver.SocialMedia; do
  printf "%-26s " "$r"
  c=$(gh api repos/Systemorph/$r/contents/.github/workflows/ci.yml --jq .content | base64 -d)
  echo "schedule=$(echo "$c" | grep -c '^  schedule:')" \
       "bake-runs-on-poll=$(echo "$c" | grep -c "event_name == 'schedule'")"
done
```

`schedule=1` and a non-zero `bake-runs-on-poll` are the two that hold for **every** repo. How the
bake TARGET is resolved is the third part and it varies (see the Education note above), so read that
one rather than counting it.

#### The production signature

When this is missing you do not see a red gate. You see:

- an instance **held** on an old version, or rolling and then taking minutes per pod to boot;
- `/data/prebuilt-bundles` holding **many** identities (101 on the public instance, 2026-08-21) and **none**
  of them the one the booting pod resolves;
- `/app/prebuilt` **empty** — the image lane contributes nothing, so the store is the only source;
- boot logs showing a full Roslyn sweep (`compiled=<N>`) instead of `adopted … from … sealed bundles`.

Every one of those reads as "the bake is broken". The bake is fine. Nothing invited it.

See also [Release Availability Gates](/Doc/Architecture/ReleaseGates) → "How a fleet goes
stale while every check is green" — the instance-side half of the same defect, and why the
dispatch was REMOVED rather than provisioned: a publisher must not know its readers, and the
credential to tell them is not worth holding.

**Measured in production, 2026-08-17** — for satellite content the lane is not a design any more,
it is observed behaviour. On the control instance running `3.0.0-rc4.ci.4049` (identity
`s377941f549f721e01ac764e0fb8db84a`), boot
**adopted 68 prebuilt assemblies from 31 sealed bundles in 18.9 s**
and Roslyn-compiled **zero** healthy types (warm-up 32.1 s, `compiled=0`, `alreadyBaked=84`).
The comparable boot before any satellite bake existed did **80 compiles in 64.8 s**.

🚨 That measurement is **satellite content only**. The platform's own publication is NOT adoptable
today — issue #1725: the platform bakes from CI build output while the pod resolves its identity
inside the shipped image, so the identities differ and every boot recompiles the platform's shipped
types. The satellites escape it precisely because they bake INSIDE the image.

## What this step does not do yet

- **DB-resident types** (user/partition content CI cannot see) stay on the runtime bake.
- **A bundle is matched to a deployment by node PATH**, so a portal that mounts a tree somewhere
  other than its canonical root adopts nothing from it. That is why CD no longer bakes the samples
  trees at all (see "CD compiles ONLY what the image embeds"): the control instance holds them under
  `MeshWeaver/samples/Graph/Data/ACME/…` while a bundle from that tree is keyed `ACME/…`. If a
  deployment ever wants them prebuilt, the fix is to agree one canonical path per shipped tree — a
  content-layout question, not an identity one.
- **A narrowed bake still recompiles the affected closure's DEPENDENCIES.** `mw-plugin-test`
  takes no module list — the mount IS the filter — and it has no seed-from-directory seam: it
  compiles every package it discovers under `/repo`. A dependency is mounted because the fresh
  gate mesh must install it for the affected package to activate and for `shared=@…` to resolve,
  and it is then compiled too. Almost every package requires `Store`, so `Store` is recompiled on
  nearly every narrowed run. The win is still large (3–5 packages instead of ~40); closing the
  rest needs the tester to ADOPT a published bundle for a mounted-but-unaffected package — the
  same `PrebuiltAssemblySeeder` path a portal takes at boot, which is #1707 item 5 ("at install,
  check whether a pre-built lib exists and consume it") pointed at the gate.
- **The platform's OWN content bake (`main-cd.yml`'s `publish-bake`) is not narrowed.** It bakes
  `src/MeshWeaver.Documentation/Data` inside the shipped image and fuses gate and bake in one
  `mw-plugin-test` run; its content moves with the platform commit it is baking, so a
  content-diff baseline is a different question from the node repos' one.
- **The cross-repo rebuild cascade is a separate axis.** `narrow-by-affected` answers "which of
  THIS repo's modules changed". "Which repos must rebuild, when an upstream publishes" is the
  `upstream-sources` gate plus each repo's own **`schedule`** — there is no dispatch and no
  dependent list. A repo missing the schedule never rebuilds for a release, and the only symptom is
  an instance HELD on bundles from that repo's source.
- **An arm64 install adopts nothing the amd64 lane publishes** — the two architectures of one image
  resolve different identities (see the identity rule above). Local arm64 installs compile at boot
  as they always have; nothing may paper over this by publishing the same bundles twice.

  🚨 **That rule is now ENFORCED, not just stated** — and it had to be, because it holds only for
  *part* of the identity space. `FrameworkBuildIdentity` resolves **surface identity (`s<hash>`) →
  stamped commit identity (`g<sha>`) → MVID set**. The first is architecture-sensitive (the four
  reference assemblies above genuinely differ), so the two lanes get different directories and
  cannot collide. **`g<sha>` is not**: it is the same string for every CI build of a commit,
  whatever it was built on. Under that identity a second architecture would either be told
  "already published" by the content×framework sealed-skip and ship *nothing* — leaving its pods
  adopting the other architecture's bytes — or unseal and *overwrite* the incumbent. Both silent.

  So `publish-bake-bundles.sh` records the producing architecture beside the content marker
  (`architecture.txt`) and **refuses** a publication whose architecture differs from the one
  already under that identity, rather than skipping or overwriting. An incumbent with no marker
  predates the recording and can only be the amd64 lane, so a non-`linux-x64` bake refuses that
  too. Set `BAKE_ARCHITECTURE` (`linux-x64` | `linux-arm64`) in any lane that is not amd64.

  This is what a per-architecture publish needs *first*: adding an arm64 lane without it does not
  produce two lanes, it corrupts one.

See also: [Plugin Packaging](/Doc/Architecture/PluginPackaging) (the compilation-unit rules and the
MVID rationale) · [Build Coordination](/Doc/Architecture/BuildCoordination) (who bakes when several
replicas boot) · [Modules](/Doc/Architecture/Modules) · [Release Availability
Gates](/Doc/Architecture/ReleaseGates) (who READS these publications, and the
`_releases/<version>` marker that names each release's identity).

## A reconcile must know which release it heals

The release version (`3.0.0-rc8.ci.<run#>`) is minted by `portal-image` **per run**, and a
bake-only reconcile skips that job — so its output is empty there. The first reconcile that ever
fired (2026-08-27, run 33063843072, once #2491 gave the cron its own concurrency lane) published
the bake correctly and then failed the availability assert on an empty argument; quietly, it had
also written **no release marker**, which is the one thing a reconcile exists to write.

The version is not recomputable, but it is **recorded**: promote's Phase C arms the release as
`memex-portal-ai:<version>` on the same digest `promote` tagged `<short-sha>` — the tags
`SelfUpdateHostedService` rolls from. So `publish-bake` resolves the version ONCE, in a `release`
step (this run's output, else the promoted image's tag set via `az acr manifest list-metadata`),
and both the publish and the assert read that step. A sha with no version tag was never armed as
a release; the step stops loudly rather than publishing a marker for an invented version.
Pinned by `PlatformBakeLaneGuard.PlatformBake_ResolvesTheReleaseVersionOnce_AndEveryConsumerReadsIt`.


## The resolver's third question: a FLOOR, and why "newest sealed" is not enough

`resolve-platform.py` answered two questions. A **ceiling** (`main_passed_ceiling`, opt-in behind
`--passed-on-main`) says which sealed set a repository's own `main` has already passed — so a core
set that regresses a satellite reds that satellite's `main` alone instead of every open pull request.
A **freeze** (`MW_PLATFORM_REF`) says which set to take, and overrides the ceiling, because the
likeliest moment to need it is when `main` is red and has passed nothing recently.
When the ceiling cannot be established the resolver REFUSES, and what that refusal says is its
own subject: GitHub has served that listing a weeks-old page three times, and the old wording
closed on "Fix main" — see
[A Stale Run Listing Is Not a Broken Main](../StaleRunListingRefusals).

Neither answers which sets a repository's **source** can still be compiled against. That is a third,
independent fact, and a repository acquires it the moment it adopts a symbol from a newer set.

### What its absence cost, measured

MeshWeaver.Plugins#1821. `src/Memex.LocalMesh` adopted `MeshWeaver.Mesh.Operations.OperationSentinel`.
The adopting pull request compiled clean and merged, because `MW_PLATFORM_REF` was frozen to
`3.0.0-ci.8506`, a set carrying the type. The freeze was then lifted — a repository VARIABLE edit,
no gate, no diff — and the resolver fell back to its ceiling:

```
set=3.0.0-ci.8492
source=the newest sealed platform set this repo's `main` has passed; 50 newer run(s) passed over
…
src/Memex.LocalMesh/LocalMeshApiEndpoints.cs(240,23):
error CS0103: The name 'OperationSentinel' does not exist in the current context
```

Every open pull request red, on a fault none of their diffs could reach.

### The floor

A repository may declare `platform-floor.json` **beside the resolver** (`scripts/` in a vendoring
repository, `.github/scripts/` here) naming the oldest core-CD run number its tree compiles against,
and why. It moves in the diff that needs it, so an adoption and its requirement land together.

It binds **every** path — newest-sealed, ceiling, kept-baseline, and a freeze. A freeze chooses among
the sets that can build a tree; it cannot make an older set carry a symbol that set does not have, so
resolving below the floor has exactly one outcome and the refusal is early and named. **Absent means
no floor** — the platform declares none and no vendoring repository is affected until it writes one.
**Malformed is refused, never read as "no floor"**: a declaration the reader silently ignores is a
guard that passes having checked nothing.

It guards `main()`, which is every CI resolution. It does not guard `fetch-refs.py`, which calls
`choose` directly for local tooling and takes the newest sealed set with no ceiling and no freeze —
so it has no mechanism to resolve backwards past an adoption.

### 🚨 The ceiling was parsed out of a list the same job writes into

The ceiling is recovered from the `::notice title=Platform for this run::` each run publishes. In
MeshWeaver.Plugins the job that resolves also runs the resolver's self-tests **in the same step**, and
those reach `emit`, so FIXTURE set ids were published under the production title on the very job the
reader parses. Measured 2026-09-14 on three consecutive green `main` runs, each carrying the verdict
`3.0.0-ci.8539 — core 77451a10b` beside two fabrications `3.0.0-ci.8207 — core aaaaaaaaa`.

The reader took the first match. It was right only because the verdict happened to sort first —
which the API does not promise and which is not emission order (the fixtures print about seven
seconds *earlier*). The reader now collects **every** annotation under the title and **refuses a run
whose annotations name two different sets**, skipping it with both numbers in the note; `best` is a
max over the other runs examined, so one poisoned run costs a data point, never a wrong ceiling.
Picking a different one of them would still have been a guess.

### 🚨 "Pin the newest sealed set" is necessary and NOT sufficient — it must also VERIFY its source

Measured 2026-09-14, hours after the above. `MW_PLATFORM_REF` was moved to `3.0.0-ci.8547`, the
newest sealed set. Plugins `main` and every open pull request went red on the first job of every run:

```
the freeze names main-cd #8547 (core 1c1d62adf), but its source/release is unverified:
platform-bake job 103845949792 has an incomplete or inconsistent final publication receipt.
Refusing to substitute another set.
```

That job reported `completed success`, and emitted one well-formed receipt — carrying
`targets-published=0`.

🚨 **That refusal was WRONG, and the reading that explained it was wrong with it (#4247).** The set
had NOT "reached no target": job `103845949792`'s own log says, twice — once per target —

```
##[notice]…/pvc-f3e4220c… holds a COMPLETE publication of THIS content under
prebuilt-bundles/s05687ed8a28c3094f8a6034ff20f611f/meshweaver-content
(sentinel present, source 1c1d62adf…) — already published; skipping.
```

and the registry said the same a moment later. A sibling run of the same commit had published it
first, and this bake correctly declined to republish — but the skip recorded NO outcome, so the
receipt was indistinguishable from a publication that reached nothing. `--verify-source` refused on
that ambiguity, and **a whole satellite repository — `main` and every open pull request — was red on
a set that was fine.**

The receipt now carries `targets-already`, and the reach test is
**`published + converged + already > 0`** — the three outcomes that all mean *the set is live at
that target*; only `targets-superseded` means it is not. Full field-by-field reading:
[Reading a Bake Publication Receipt](/Doc/Architecture/BakePublicationReceipt).

What stays true is the SHAPE of the lesson: `--verify-source` is the instrument that answers the
second question, and a set whose content genuinely reached no target must still be refused —
compiling against one is how a run goes green against bytes nobody can load. A receipt from before
2026-09-14 carries no `targets-already`, so an old already-published run still reads as
unattributable; that is history, not a live defect.

So a freeze set under pressure needs **both** tests, and only one of them is visible from a set's
name or its run's colour. Before setting `MW_PLATFORM_REF`, resolve the candidate with the same
verification a run will use:

```bash
python3 scripts/resolve-platform.py --no-registry --verify-source --freeze <set>
```

A set that refuses there will refuse on every run afterwards, in the first job, for the whole
repository. The floor does not help here — a floor is a lower bound, and `8547 > 8506` passes it.
## 🚨 The gate compiles NOTHING — `Modules:RequirePrebuilt` on the seeded mesh

`node-repo-publish-bake.yml` runs two containers: `compile … --output /bake` produces the bake, and
a second, seeded one (`--seed /bake`) stands a mesh up **as the portal** and gates it against those
bundles. The step's own comment states the contract — *"a gate running as another host would decline
every bundle and **compile the tree itself, passing without judging the bytes that ship**"* — and
`--app /app` closes the wrong-host route into it.

It did not close the other route. A bundle DECLINED on its source fingerprint
(`PrebuiltAssemblySeeder`, #2813/#3129/#3583) falls through to `DecideAfterStaleDecline`, whose
`canCompileLocally` input comes from `Modules:RequirePrebuilt` — **absent means OFF, the
compile-fallback default**. The gate set it nowhere, so a decline dispatched Roslyn.

### What that is worth, counted

MeshWeaver.Plugins' red bake (job 103825681160), over the whole log:

| | |
|---|---:|
| `Prebuilt assembly ADOPTED` | 96 |
| `DECLINED before writing` | 2 |
| compiles that SUCCEEDED in the seed | **0** |
| compiles that FAILED in the seed | 2 |

**Nothing has ever compiled successfully in a seeded gate mesh.** The same count across every repo
that calls this lane, on each one's newest successful publish-bake:

| repo | adopted | declined | seed compiles that succeeded |
|---|---:|---:|---:|
| MeshWeaver.Education | 43 | 0 | **0** |
| MeshWeaver.SocialMedia | 43 | 0 | **0** |
| MeshWeaver.Manufacturing | 34 | 0 | **0** |

So no caller depends on the gate compiling; adoption is the path that already carries all of them.
(MeshWeaver.Reinsurance published no successful bake in its newest 25 `main` runs — unmeasured
rather than measured clean.)

### Why the failure was unreadable

The declined type's verdict was `bundle module version 1.2.6, current 1.2: **Compatible**` — bytes
explicitly judged safe to serve. `StaleDeclineAction.AdoptBundle` was available and was passed over,
because `canCompileLocally` said this mesh compiles. The gate then reported 760 × `CS0246`/`CS0103`
on the type's own declared `shared=@…` sources, and the publication never sealed: ~700 commits of a
satellite's `main` reached no portal for two days behind a compile that could not have succeeded.

With `Modules__RequirePrebuilt=true` on the seeded container, `DecideAfterStaleDecline` reaches the
rows it was written for: a compatible bundle is **adopted** — the gate tests the bytes that ship,
which is its whole purpose — and only a genuinely incompatible bundle, or none at all, becomes
`Unservable`, said at Critical. A named verdict replaces an unreadable compile failure, and nothing
that passes today starts failing.

## A set that contradicts itself

Before it publishes, the lane refuses any bundle whose platform floor is above the portal the
publication names. This stops a set from being sealed with a tester and a portal from two different
builds. See [A Set That Contradicts Itself](../SelfContradictingSet).
