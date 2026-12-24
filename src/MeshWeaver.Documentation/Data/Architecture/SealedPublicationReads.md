---
nodeType: Markdown
name: Sealed Publication Reads
category: Architecture
description: How a sealed bundle publication is written and read while it is being replaced — the writer's byte-level postcondition that refuses to seal a mix, the three read answers (404, 503, 412), the generation that pins one publication instance, and what is still not closed.
icon: /static/NodeTypeIcons/box.svg
---

# Sealed Publication Reads

A **sealed publication** is one producing repo's baked content for one framework identity, on the
shared storage every portal mounts and the registry serves:

```
<root>/_releases/<platform-version>       → that release's framework identity
<root>/<identity>/<source>/<bundle>.zip   → the NodeType bundles
<root>/<identity>/<source>/modules/…      → the module bundles the bake composed, + _index
<root>/<identity>/<source>/_complete      → the seal, written strictly LAST
```

[CI Content Bake](../CiContentBake) covers what produces it and what boot does with it. This page is
about the other half: **reading one while it is being replaced.** That is not an edge case — it is
the normal state of the `plugins` prefix for a minute and a half at a time, several times an hour
during a release.

## The window is deliberate, and it cannot be closed in this layout

`publish-bake-bundles.sh` replaces a publication in place, and its first act is to **remove the
seal**:

```bash
# Readers must never seed a mid-replace mix of old and new bundles under a stale sentinel
az storage file delete ... --path "$dest/_complete"
... upload bundles, modules, markers ...
# LAST write — the atomic completeness marker.
az storage file upload ... --source "$SENTINEL_LOCAL"
```

Unsealing first is correct: it is what makes "sealed" mean "every listed bundle is here", so a
reader can never be handed a mix of old and new bundles under a stale sentinel. The cost is a window
in which the directory is deliberately unreadable, and it is **per target** — `BAKE_PUBLISH_TARGETS`
names several shares and the publisher walks them in order, so each gets its own.

Measured on 2026-09-06 (MeshWeaver.Plugins run 34029118937, one publish, two targets):

```
11:56:42  → target 1: prebuilt-bundles/sa55f8190…/plugins (36 bundle(s), 4 module(s))
11:58:11  sealed: target 1/_complete (36 bundle(s))
11:58:18  → target 2: prebuilt-bundles/sa55f8190…/plugins        ← unsealed here
11:58:24  a satellite gate's read lands, 6 seconds in            ← MeshWeaver#3401
11:59:47  sealed: target 2/_complete (36 bundle(s))
```

🚨 **And the prefix had SEVERAL writers** (until #6143 removed core CD's; MeshWeaver.Plugins' own
lane is now the only one). Core CD's `plugins-bake` job and the MeshWeaver.Plugins
satellite's own `publish-bake` both published `bake-source: plugins`, so both wrote
`prebuilt-bundles/<identity>/plugins/`. Attributing a window to "core CD is rolling" is therefore
wrong roughly half the time — the 2026-09-06 red was the satellite's own bake, while two core CD
runs were in flight publishing a *different* identity. And the more frequent overlap is not between
the lanes at all — see "How many writers, measured" below.

## Three answers where there used to be one

`PublishedBundleCatalogue.SealedPublicationOf` reads the seal and returns either the listing plus a
**generation**, or a reason. The prebuilt routes turn that into three distinct statuses, and the
distinction is the whole point — before it, all three were `404`:

| status | meaning | what a consumer does |
|---|---|---|
| `404` | the seal does not list this name | refuse — a permanent mistake |
| `503` + `Retry-After` | the publication exists and is **being replaced right now** | wait it out; it is self-healing |
| `412` | the caller pinned a generation and the publication has since moved | **re-read the publication that now applies** |

The seal's file open decides whether it is present (#3876). A separate `File.Exists` observation
cannot protect a later read: a publisher can remove the seal between those two operations. The
catalogue's seal readers therefore handle `FileNotFoundException` and `DirectoryNotFoundException`
at the read and report an absent seal. Other I/O failures still surface. An existing source without
a seal gets `503` with `Retry-After`; an absent source directory gets `404`. Tests remove the seal
or its parent at the read operation, after an existence check could have observed it. HTTP tests
also remove it between the module routes' first and second catalogue reads. A structured
`ModuleSetReading.PublicationUnavailable` result preserves the transient response on that second
read, distinct from a sealed publication with no module index. All four routes are exercised.

🚨 **An existence check leading an open is the DEFECT SHAPE, not the `_complete` file.** Fixing the
seal readers left two more `File.Exists`-then-open pairs on the very same routes, each throwing the
same unhandled `FileNotFoundException` from a slightly different frame — which is why the incident
kept recurring after it had twice been "fixed". Both are now closed:

- **The module set's own seal.** `SealedModulesOf` probed `modules/_index` and then read it
  unguarded. That index is written strictly *before* `_complete`, so the removal that takes one
  takes the other. An index absent **at the open** is now discriminated by re-reading the seal, and
  the ordering is what makes that sound: the publisher unseals first and retention unseals before
  removing an identity, so a seal that *still reads* means the publication is intact and simply has
  no module set — it **predates module sealing**, permanent, `404`, republish the source — while a
  seal that has gone too means the publication is **being replaced right now**, which sets
  `PublicationUnavailable` and rides the existing transient mapping. The two answers are opposite,
  and collapsing either into the other is the bug.
- **The serve itself.** `Results.File(path, …)` resolves the path *again* when the result executes,
  after the handler has returned — so the listing that stat'ed the file present is several steps in
  the past, and a file removed in between threw out of result execution, past every handler. The
  open now happens **in the handler**, and the already-open handle is what the response streams:
  on POSIX the bytes stay readable through a descriptor after the directory entry is gone, so a
  publication replaced mid-response is served whole from the generation its `ETag` pins rather than
  merely being reported as torn. The share is opened `FileShare.Delete` so a read in flight never
  blocks the publisher.

Both route their failure into the **same** discrimination the seal readers use — source directory
present ⇒ `503` + `Retry-After`, identity directory gone ⇒ `404` — so there is one mapping, not
three. The probe that decides it is `Directory.Exists`, which is **total**: it returns `false` for
every failure rather than throwing, so the race where the directory is removed between the failed
open and the probe answers `404` (the correct answer for a removed identity) and can never produce
a `500`. In the opposite order — present at the probe, removed after — the caller gets `503` and
its next read gets `404`; the consumer contract is built to re-read, so that converges.

🚨 **The same shape a fourth time — on the per-package BUNDLE route, off the assembly store
(#3876, reopened 2026-09-26).** `GET /api/plugins/bundles/{plugin}/{version}` resolves each
NodeType's bytes to a PATH (`IAssemblyStore.TryGetAssemblyPath`) and each module file to a shelf
path, and opens them only when `NuGetPackageWriter.Write` builds the archive. Between the two, the
store's own housekeeping can remove the file: `FileSystemAssemblyStore` evicts every version of a
type beyond the newest three on each write, so a type recompiled a few times while a consumer
downloads loses the version the route resolved. Measured on the public instance 2026-09-26 17:38Z (pod
`memex-portal-deployment-6c7669df84-9b4rz`, six occurrences; the frames' line numbers match `main`
and the image the public instance served that day, `4c8530d7dd`, line for line):
`FileNotFoundException` for `/data/assembly-cache/Collaboration_Review/v1172-….dll` out of the
route's `File.OpenRead`, an unhandled 500. The type's record has moved on by then, so the answer is
the transient one: the route maps a missing file or directory at the open to **`503` +
`Retry-After: 30`** (`PluginBundleEndpoints.TransientWhenServedBytesMoved`), and the consumer's
re-read resolves the version that now exists. Any other I/O fault still surfaces.
`BundleServeRaceIsTransientTest` writes a real archive whose entry opens a real file deleted after
it was resolved (file, and whole directory), asserts the `503` and its header, pins that the
unmapped write really does fault with `FileNotFoundException`, and that a different `IOException`
passes through untouched. `BundleServeRaceOnTheRouteTest` pins it on the WIRE, through the real
authenticated route: a healthy bundle is served `200` first (positive control), then a DANGLING
symbolic link in the landed generation's `wwwroot` — listed by the walk, unopenable at the archive
write, no seam and no timing — must answer `503` with `Retry-After: 30`. With the operator removed
from the route the same request throws the production `FileNotFoundException`.

🚨 **…but on the share a listed-and-unopenable dll is NOT a race, and the `503` became permanent
(#4528, 2026-09-30).** The `503` above is honest only if the NEXT read resolves something else. On
`/data/assembly-cache` it did not: the same name failed request after request — `MyAi_Panel/v751-…`
four times in 30 s, `SocialMedia_Profile/v1413-…` and `LinkedIn_TileMigration/v643-…` twice each
(public instance, 2026-09-26 19:55–19:58Z) — and once #5769 turned the `500` into a `503`, the
control instance's `plugin-registry-bundles` fetch exhausted four `503`s spaced by `Retry-After: 30`
on every pass from 09-26 to 09-30 (`Admin/_LogIncident/613ea204988e9e23`, 29 occurrences, every
sample `Attempt: 3`, 6.2–7.5 s per attempt — the download's authoritative activation read, then a
fast failure at the open). The cause is the store's LOOKUP, not the route: `TryGetAssemblyPath`
returned the newest name the directory LISTED. On the Azure Files share an evicted dll that another
replica still holds open (an `AssemblyLoadContext` maps what it loaded for its whole life) is only
delete-pending — it stays in every listing and every new open fails with ENOENT until the last
handle closes. So the lookup said "hit" for bytes nobody could read, for as long as a pod elsewhere
lived. `FileSystemAssemblyStore.NewestOpenable` now proves each candidate with an open before
returning it: an unopenable name is skipped and logged, an openable sibling of the same version is
taken, and none is a MISS — which the route already handles as designed (the type is counted as a
miss, the consumer compiles it) and activation already recovers from (recompile). The same probe
guards `Put`'s first-write-wins, which would otherwise have "won" with the dead name and made the
version unrecoverable by any recompile. Pinned by three `FileSystemAssemblyStoreTest` cases on a
dangling symlink (listed, unopenable), each red on the old lookup. Only ABSENCE is classified; any
other open fault still surfaces. The route's `503` stays for what it is honest about — a file that
vanishes between a proven lookup and the archive write.

**Not established from here:** that delete-pending (rather than, say, a stale SMB directory cache)
is the share-side mechanism — both present as "listed, ENOENT on open" and the fix covers both; and
whether identical bytes re-published over a still-delete-pending name succeed (the atomic rename
onto such a name is not exercised locally).

🚨 **The bytes are served under the SEAL's spelling, never the request's.** The name match is
case-insensitive and the share is not, so composing the requested name served `store.zip` out of a
publication that sealed `Store.zip`: an open that fails on Linux for a permanent client mistake,
which would now wear the transient answer and have that caller retry for ever. The listing verified
one exact name present; that is the name the response opens.

🚨 **The BOOT SEEDER reads the same seal, and it is the reader with no status to return.**
`ShippedPrebuiltBundles.CompletePublishedBundlesOf` walks every source under one identity and skips
an unsealed one deliberately — the sweep compiles it instead. It kept the racing `File.Exists`
after the catalogue's readers were fixed, and the consequence there is worse than a wrong status:
the `FileNotFoundException` left the loop and reached `SeedBundles`' outer `Catch`, which abandons
**the whole identity's adoption pass**. One source being replaced during a boot therefore made every
*other* sealed source on that identity recompile as well — a publication window costing far more
than the publication it was in. The seeder now reads through the same operation and skips only the
source whose seal went away, and its warning says WHICH absence it saw: a publication directory
that is present but unsealed (it died before the seal, or is being replaced right now) versus one
that has been removed. Two implementations of one classification is how the divergence happened, so
there is now exactly one — `ShippedPrebuiltBundles.ReadSealLines`, beside the sentinel's own name,
which `PublishedBundleCatalogue` delegates to (`MeshWeaver.PluginCatalog` depends on
`MeshWeaver.Hosting`, so the shared operation can only live on that side).

🚨 **A `404` for a name the index just listed used to be the *only* signal for all of this, and it
named the wrong thing.** The route re-evaluates the seal on every request, so a `404` on
`Export.zip` was equally consistent with *some other* bundle having gone absent a moment earlier —
the name in the error was where the fetch loop happened to be, not what broke. That is what cost the
original #3401 investigation its first two rounds.

## The generation: one publication INSTANCE

A consumer does **N+1 reads** — the index, then each bundle it names — of a directory that can be
resealed underneath it. Statuses alone cannot express that: each individual read is served from a
complete, self-consistent seal, and only the *set* is torn.

So the index carries a `generation` (also the `ETag`), and a bundle fetch pins it with `If-Match`:

```
GET …/prebuilt/<identity>/plugins            → {"bundles":[…], "generation":"a1b2c3d4"}
GET …/prebuilt/<identity>/plugins/Export.zip    If-Match: a1b2c3d4
```

The token folds the seal's **listing** together with the **instant the seal was written**, so a
reseal to an identical bundle list is still a different generation — which it is, because the bytes
behind those names may have changed. It is **opt-in**: a registry that predates it publishes no
generation, the consumer then sends no `If-Match`, and behaviour is unchanged. That is what keeps a
satellite on an older portal working.

## The consumer contract

Every consumer of a sealed publication obeys the same four rules.

1. **Read the index, then pin what it said.** Every bundle fetch carries the generation its listing
   came from.
2. **On `503`, wait** — the existing `15 30 60 90` backoff. This is not a retry papering over a
   fault: `503 + Retry-After` is the server saying "this exists and is being replaced", and waiting
   is what that status means.
3. **On `412`, read the publication that NOW applies** — re-read the index and start the fetch over,
   at most `RESTARTS` (2) times, then go **RED naming #3401**. The bound is what keeps this a read
   rather than a poll: a publisher resealing faster than a read completes is a real condition, and
   it must be reported, not absorbed.
4. **Discard the half you hold.** A bundle from the superseded publication is deleted before the
   re-read. Without this, a name the rejected seal listed and the new one does not would linger in
   the seed — a bundle from a publication the consumer refused, which is exactly the mix the
   precondition exists to prevent.

🚨 **Rules 3 and 4 are a pair.** Detecting the move and then giving up trades a *silent* mix for a
*guaranteed red* on every overlapping publish — a satellite's pin-move PR going red for a defect
that is not in it. Detecting the move and continuing on the half already fetched is worse still.

### The four consumers

| consumer | reads | lives in |
|---|---|---|
| `node-repo-gate.yml`, the upstream seed | the bundle index + each bundle | this repo, pinned by each satellite's `uses:` |
| `.github/scripts/compose-sealed-modules.sh` | the module-set index + each module | this repo, fetched at each satellite's `platform-ref` |
| `memex build plugin` (`BuildPluginCommand`) | both | MeshWeaver.Plugins `src/MeshWeaver.Cli` |
| the REGISTRY, on behalf of a consumer one lane ahead of it | one package's bundle, for the CALLER's identity | `memex/Memex.Portal.Shared/Api/PluginBundleEndpoints.cs` |

The `registry_get` backoff is **duplicated on purpose** between the workflow and the script: the
workflow is pinned by the caller's `uses:` while the script is fetched at `platform-ref`, so a
shared file would be a third independently-pinned artefact — the skew that once let an old workflow
drive a new script and seal an empty module set. **Change one, change both.**

### Why the module lane matters most

A mixed *bundle* seed usually fails loudly at compile. A mixed **module set** does not: module bytes
from two publications are the mvid mismatch that makes the boot seeder DECLINE every NodeType
assembly built against them —

```
dependency record mismatch — built against mvid:…, live is mvid:…
```

— which is invisible in CI and surfaces only when a portal boots and renders nothing. That is the
failure `assert-bake-consumption.sh` exists to catch, and it is why the module lane is pinned even
though its window is the same size as the bundle lane's.

### The fourth consumer: a portal one image ahead of its registry

The first three read the share directly, over a credential of their own. The fourth reads it
**server-side, inside the registry**, on behalf of a portal that has none — and it exists because a
sealed publication is the only thing a registry can hand a consumer whose framework build identity
is not its own.

**Why a registry cannot answer an off-lane caller from its mesh.** Since #1751 the bundle route
resolves an off-lane caller's assemblies through each NodeType's `Release` node, which records, per
`(identity, architecture)`, which assembly-store version holds bytes *proven* built for that lane.
That rule is right and it stays. What it cannot do is FIND bytes:

- a `ReleaseArtifact` is minted in exactly ONE place — a compile, in this mesh, stamping the
  compiling process's own `FrameworkVersion` and `ReleaseArchitecture.Live`
  (`NodeTypeBuildState.TryCreateReleaseNode`). There is no append path and no route by which a
  portal records an artifact for an identity it does not run;
- adoption mints none at all: `PrebuiltAssemblySeeder.Seed` writes `LastCompiledVersion` and never a
  release, which is precisely why the own-lane branch reads `LastCompiledVersion` rather than a
  release;
- so the only artifacts that exist for a lane the registry no longer runs were written by a compile
  **in a pod that has since been replaced** — and an in-portal compile writes
  `collection: "local"`, which `FileSystemAssemblyStore` defines as *"the bytes live in the local
  filesystem cache only; cross-silo readers must recompile"*.

Measured on the fleet registry on 2026-09-11: `Store/Plugin` did hold a release naming the
consumer's identity — `s3e3c8023…`, written 01:11Z — and its artifact was
`collection: "local", contentPath: "Store_Plugin/v13725-s3e3c802-…dll"`. Resolvable, and
unreachable. **Off-lane serving out of the mesh is empty by construction, not by accident.**

**What the registry does have** is the publication the producing repo's bake sealed for that
identity, on the share it already mounts and already serves at
`…/prebuilt/{identity}/{source}/{bundle}`. `SealedLaneBundles` (in `MeshWeaver.PluginCatalog`) is the
lookup that lets the PACKAGE route reach it, so the decision stays inside the per-package grant —
the same reasoning `ServedModuleBytes` records for the module half (#3244): a consumer
fetching the prebuilt route itself would need a whole-source grant, and a whole-source grant
deliberately bypasses plan tiering.

### The stamp the index puts on that answer

The index's top-level `frameworkMvid` says **which lane the bundles listed under it resolve for**. It
used to say something narrower and, since #1751, untrue: *this portal's own bake*. Because
`PluginBundleClient.Adopt` compares that value ONCE and declines the whole index before requesting
any package, the download route's lane-awareness and the module half's sealed read were both
unreachable for exactly the consumer they exist for.

Measured on the fleet's own portals, twice, with a different identity pair each time:

| when | consumer | registry | `bundle_adoption` |
|---|---|---|---|
| 2026-09-09 | the control instance `s414bfb2…` | the public (registry) instance `s72c27af…` | 25 attempts, **0 adopted**, 25 `FrameworkDeclined` |
| 2026-09-11 | the control instance `s3e3c802…` | the public (registry) instance `s01d65c9…` | 25 attempts, **0 adopted**, 25 `FrameworkDeclined` |

Both readings are the whole population of that process's attempts, not a truncation: the ledger's
capacity is 500 and the payload names ten then counts the rest. The second was taken on portals
already running #3946, which fixed a *different* decline (a dependency record's module entry) — so
that fix does not touch this one, and the count did not move.

On 2026-09-11 the registry's share held **561** identity directories, and
`s3e3c80238a740a8cb895a72b0bfb9cd6` — the consumer's own live identity — was among them with
`plugins` sealed at 00:33Z. **The bytes were on the registry's own disk while every consumer
adoption was declined.**

So the rule is now:

1. a caller that states no lane gets this portal's identity, byte for byte as before — which is
   every already-deployed consumer;
2. a caller that states its lane and for which this registry **holds a sealed publication** is told
   THAT lane, and each package is served out of that publication;
3. a caller that states a lane this registry holds nothing for is told **this portal's own
   identity** — so it declines and compiles, exactly as before.

🚨 **Rule 3 is not a leftover, it is the point.** Claiming the caller's lane with nothing sealed for
it would turn one cheap, named `FrameworkDeclined` into N downloads that each resolve nothing — a
bake gap wearing a serving offer's colours. And nothing in any of this relaxes the adoption gate:
the archive states the identity it was sealed for, and `PrebuiltAssemblySeeder.DeclineReason`
(ordinal equality) still decides, first for the archive and then per assembly as it seeds.

Both directions are pinned by `test/Memex.Portal.Shared.Test/PluginBundleSealedLaneTest.cs`, which
asks the same endpoint with a sealed lane and an unsealed one and asserts the two different answers
— a change that served everybody would pass only the first.

### The module version on each assembly (#6831)

The bundle's top-level `version` is the version the package is **advertised** at. On the own-lane
branch the registry assembles the archive from each NodeType's `LastCompiledVersion`, which is
whatever build the record holds now, and that can be an older adoption. Measured 2026-10-12: the
registry advertised `Personal` at 1.1.1 while `Personal/PersonalApp` still served the 1.0.1 build
(the same MVID on two instances; 1.1.1's only bake had been cancelled). The consumer stamped
`adoptedModuleVersion: 1.1.1` on the 1.0.1 bytes, so a record whose provenance names a version
that was never baked looked like a fresh build.

The registry therefore states each assembly's own version:
- Each assembly's manifest record carries `moduleVersion`, read off the record that names the
  bytes by `PrebuiltAssemblySeeder.ModuleVersionOfBuild`:
  - the version is `BuiltModuleVersion`, recorded in the same write that names the bytes: an
    adoption records the producer's stated version, and a local compile records the
    `CurrentModuleVersion` of the definition the compile was HANDED — never the live record's at
    the stamp. When any compile input moved while the compile ran (configuration, module version,
    source fingerprint, `@@`-include list or source versions — the source-version dictionaries
    see neither the configuration nor the includes), the compile read one side of that update or
    the other and nothing records which, so the version is **unknown**;
  - the contract handler's resolve write (`ApplyResolvedSuccess`), which compiles locally on a
    store miss or a foreign identity, names new bytes without being able to establish their
    version: it records **unknown** keyed to them, so a record adopted before the pair existed
    no longer advertises the adoption's `AdoptedModuleVersion` over bytes compiled here. A hydrate
    of the bytes the record already names keeps the pair;
  - it counts only while its `BuiltModuleVersionMvid` is the record's `LatestAssemblyMvid`, so a
    writer that names new bytes without their version yields **unknown**, never the old bytes'
    version;
  - the endpoint serves, on its own lane, the build the record NAMES — by its content-hashed
    `LatestAssemblyPath` and `LatestAssemblyMvid` (`IAssemblyStore.TryGetBuildPath`), the bytes the
    next activation binds — never the newest file under the store key, which several builds can
    share. And it states the record's version only when the served file's MVID IS the record's
    `LatestAssemblyMvid`: `TryGetBuildPath` falls back to the key's newest file when it cannot find
    the named bytes, and that file's version is **unknown**. Off the lane the Release artifact is
    selected as before, under the same MVID rule;
  - a record written before that pair existed says only what an adoption it was judged on says
    (`AdoptedVerified`/`AdoptedUnverified` → `AdoptedModuleVersion`); every other historical
    record is unknown.

  Neither of the older fields can say it. `AdoptedModuleVersion` survives a local compile, and a
  delivery hold (`BuildDeliveryHold.Settle`) relabels a locally compiled build `StaleAdopted`
  without touching its bytes, so adopt 1.0.1 → compile 1.1.1 → hold for 1.1.2 would label the 1.1.1
  bytes 1.0.1. `CurrentModuleVersion` follows the source, and an `@@`-include-only edit moves it
  without making the type `IsDirty`, so the same bytes would read 1.1.2.
- The manifest carries `moduleVersionPerAssembly: true`. Under it, an assembly with no stated
  version is **unknown** to the consumer (`BundleReader.Manifest.ModuleVersionOf`); it never
  inherits the top-level `version`.
- A bake's sealed bundle carries no flag, because every assembly in it was built at the bundle's
  version, so that path reads exactly as before.
- The consumers (`PluginBundleClient`, `ShippedPrebuiltBundles`) stamp `Payload.ModuleVersion`.

Pinned by `test/Memex.Portal.Shared.Test/RegistryStatesTheServedBuildsModuleVersionTest.cs` and,
for the compile-to-hold, include-only, update-during-compile and compile-after-old-adoption
transitions,
`test/MeshWeaver.Compiler.Pipeline.Test/BuiltModuleVersionFollowsTheBytesTest.cs`.

### The source fingerprint on each assembly (#9409, #9542)

A bundle is only as useful as what it says its bytes were built from: a consumer holding a
fingerprinted build refuses one that states no fingerprint (`HeldBuildOutranks`). Every bake records
one, so the bundles without it came from the ordinary route, which assembles the archive from the
registry's own records. Two kinds of record had nothing to state:

- **adopted ones**, whose producer fingerprint the serve dropped (#9542);
- **types the registry compiled itself**, because their source reached it ahead of the sealed bake.
  The compile recorded no fingerprint at all. `CurrentSourceFingerprint` could not stand in for it,
  because it follows the live source and not the bytes.

A compile therefore records `BuiltSourceFingerprint`: `NodeTypeSourceFingerprint` over exactly the
source snapshot it shaped and the `@@` closure its own substitution collected, the same value a bake
records for the same source. It is keyed to the bytes by `BuiltSourceFingerprintMvid`, so a writer
that names other bytes makes it unknown, and a delivery hold, which relabels only the provenance,
does not. A disk-cache hit states it too, since the hit is granted only when the snapshot regenerates
the cached build's input digest. An empty source set and an include left verbatim state nothing: a
wrong fingerprint would be worse than none, because consumers adopt on equality.

An adoption records its producer's fingerprint in the same pair. `AdoptedSourceFingerprint` alone is
not enough: the contract handler's resolve write can compile locally and name new bytes while the
record keeps its adopted provenance, and those bytes must not be passed off as the producer's.

`PrebuiltAssemblySeeder.SourceFingerprintOfBuild` is the one reader, for compiled and adopted
records alike. A record written before the pair existed states its adopted fingerprint only while its
module-version pair still describes the adopted bytes. The registry endpoint asks it once the build it runs on carries it. A record compiled
before the field existed stays unknown until its type is next compiled or adopted.

Pinned by `test/MeshWeaver.Compiler.Pipeline.Test/ABuildStatesTheSourceItWasCompiledFromTest.cs`.

### Three refusals the lookup carries, and why each is not optional

Reaching the share from the PACKAGE route turns a value that used to be compared into a value that
selects a directory and a file. Each of the three checks below closes something that the route did
not previously have, and each has a control that reddens when it is removed.

1. **The identity must be a bare name.** It arrives on a query string and is composed under the
   published root, so `?identity=../…` would read outside the lane it names. The route answers
   `400` — the same rule and the same answer the `/prebuilt/{identity}/{source}` segments already
   applied — and `SealedLaneBundles.IsBareName` restates it at the layer that builds the path, so an
   entry point added later inherits the check rather than the hole.
2. **The lookup is scoped to the source the ENTITLEMENT decision resolved.** The grant is a
   `(source, package)` pair and `PackageOriginAnchor` is the authority on which source carries a
   package. A lookup that scanned every source directory and took the first matching file name would
   let a caller granted one source receive another's bytes whenever two sources publish the same
   package id — a grant boundary crossed inside something shaped like a file search. Only a
   genuinely unknown binding (no anchor, no stamped record) widens the scan; a named source that
   matches no directory answers "nothing sealed for you here", and the caller compiles.
3. **The archive's OWN manifest identity is checked before anything is served**, through
   `PrebuiltAssemblySeeder.DeclineReason` — the same function the consumer applies to the same
   bytes. The directory a bundle is filed under is a filing convention; the manifest is the
   producer's claim, and only the claim may be believed. Without this a mislabelled archive would be
   restamped with the requested identity on the way out, and the consumer's gate — seeing a manifest
   that agrees with its own live framework — would adopt bytes baked for another one. That is the
   single outcome this entire lane exists to prevent.

The read itself runs on the filesystem `IIoPool`, not the request thread: the publication is a
mounted share and a bundle is the whole weight of a package, so concurrent boot downloads would
otherwise hold request threads on a slow mount.

## How many writers, measured

The issue that opened this ([#3461](https://github.com/Systemorph/MeshWeaver/issues/3461)) names two
lanes and asks which should own the prefix. Measuring first changed the answer, so the numbers are
here rather than in a comment. **2026-09-06, one day: 25 core-CD publish jobs and 19 satellite ones
examined; every job log fetched, none expired.**

| | core CD `plugins-bake` | satellite `publish-bake` |
|---|---|---|
| distinct framework identities written | 20 | 2 |
| identities written by BOTH lanes | 2 | 2 |
| closest cross-lane approach on one identity | \-- | 24 min |
| strict cross-lane time overlaps | 0 | 0 |
| **same-lane time overlaps on one identity** | \-- | **4** |

Both shared identities were the satellite unsealing core's publication and republishing it from a
different source sha (`sf09fa2c9…`: `3e81b03960` → `9717e13e49`; `sa55f8190…`: `bbb893d673` →
`88f1d44a19`). They collide because the identity is **breaking-change-keyed**: four consecutive
image pairs in that same day resolved the *same* `s<hash>`, which is exactly what lets a frozen
satellite pin land on an identity core CD is still publishing to.

🚨 **Two conclusions, and the second is the one that decides the design.**

1. **Neither lane can be removed.** Core CD wrote 20 identities, 18 of them reachable by no other
   producer — a surface change mints a new identity that the satellite, pinned to an older core,
   cannot publish to until its pin moves. The satellite wrote the only fresh *content* for its own
   identity, and core CD batches, so dropping it would make plugin content delivery wait on core
   merges. "Give the prefix a single owner" costs real coverage in both directions.
2. **The single owner would race itself anyway.** The only overlaps actually measured were
   *within* one lane — three concurrent bakes on `sa55f8190…` at 08:03Z, two of which sealed 24
   minutes apart, plus three more pairs the same day — against zero cross-lane ones. A rule about
   which *repository* owns the prefix does not address that at all.

So the fix is publisher-agnostic: it asks *"are the bytes on the shelf the ones I uploaded"*, never
*"which repo is the other one"*.

### Reproduced a third time, on a different day — 2026-09-10

The two conclusions above are load-bearing enough to be worth an independent re-measurement rather
than a citation. **2026-09-09 20:00Z → 2026-09-10 18:09Z, 22 hours: 61 bake jobs that ran to a
terminal conclusion** (33 core CD, 28 satellite), every job log fetched, none expired, **zero
unreadable identities**.

| | core CD `plugins-bake` | satellite `publish-bake` |
|---|---|---|
| executed to `success`/`failure` | 33 | 28 |
| **sealed a publication** | 16 | 20 |
| skipped — already published, content × framework | 2 | 7 |
| published nothing (failed before the publish) | 15 | 1 |

36 distinct sealed publications over **19 distinct prefixes**. And:

- 🚨 **7 of the 19 prefixes were written by BOTH lanes — and in all 7 the two lanes carried
  DIFFERENT source commits.** So the premise of #3461 holds exactly: the framework identity is a
  property of the *platform image's* reference surface, it carries no content commit, and `plugins`
  is a constant, so the two lanes address one directory routinely. When they meet there the
  content × framework sealed-skip **cannot** fire, because the content differs — each lane genuinely
  unseals and overwrites the other's publication.
- 🚨 **Concurrent publications on one prefix: 4. All four SAME-lane. Cross-lane: 0.** That is the
  same answer as 2026-09-06 and 2026-09-08, from a third day and a differently built measurement —
  three independent reproductions. All four carried different content, so all four are cases where
  the #3496 postcondition is the only thing between the two runs and a sealed mix.

The one cross-lane pair that came close is worth writing down because it shows the *mechanism* that
keeps them apart, which is not luck about timing. On identity `s546f29f9…`, core CD run
`34430130924` sealed at **03:27:37.327Z**; satellite run `34430082656` reached its own publish at
**03:30:57Z**, found *"holds a COMPLETE publication of THIS content"* on both shares and skipped.
They were baking the **same** plugins commit (`3f7686da2…`), because core CD resolves the plugins
tip at its gate — so the common cross-lane case is redundant work that the skip absorbs, and the
dangerous case needs the satellite to have moved on, which is the same-lane shape by another road.

**Nothing here changes the design.** A rule about which *repository* owns the prefix would have
addressed **0 of the 4** contentions measured on this day, as it would have addressed 0 of the ones
measured on the previous two. What removes them is the layout — a publication written into its own
directory is disjoint from every other publication whoever wrote it — which is
[Sealed Publication Generations](/Doc/Architecture/SealedPublicationGenerations).

## The writer's postcondition

`publish-bake-bundles.sh` stamps every file it uploads with two metadata values —

```
digest       the SHA-256 of the exact local bytes uploaded
publication  a token unique to this run (repository + run id + attempt), which also NAMES it
```

— and reads all of them back immediately before writing `_complete`. Each file lands in one of three
buckets, and the buckets are the verdict:

| bucket | meaning |
|---|---|
| **ours** | digest matches *and* our token wrote it — only this run could have put those bytes there |
| **neutral** | digest matches, another publication wrote it. Compatible with both; distinguishes nothing |
| **foreign** | digest differs, or there is none. Somebody else's bytes |

- **foreign = 0** → seal. The directory is byte-for-byte this publication.
- **ours = 0, foreign > 0** → *superseded*. Nothing distinguishing survived; the shelf is another
  publication, whole. **Leave its seal alone.** Whether that is red depends on WHOSE publication it
  is — see "Superseded is not always a failure" below.
- **ours > 0, foreign > 0** → a **mix**. Refuse, and delete any sentinel over it, because a
  publisher can finish and seal inside a gap in our uploads: refusing to write *our* sentinel is not
  enough when the one already there covers a directory we have since partly overwritten.

🚨 **The neutral bucket is not a nicety.** `architecture.txt` is `linux-x64` in every bake,
`modules/_index` is the same list whenever the module set is unchanged, and a bundle a narrowed bake
did not touch is byte-identical across two source shas. Counting those as *ours* turns a clean
supersession into a false "mix" — measured while building this, `architecture.txt` alone made
`ours = 1` and the core lane deleted the satellite's perfectly good seal.

🚨 **A claim token cannot do this job**, and it is the obvious thing to reach for. "Stamp a marker
before unsealing, re-read it before sealing" is check-then-act on one mutable cell with the wrong
asymmetry: whoever stamps *last* re-reads its own marker and seals happily over the other's bytes.
The loser detects the winner; the winner detects nothing. No arrangement of a single marker fixes
that, because a marker records who wrote last, not whose bytes are on the shelf.

### What the postcondition costs — one process per phase, not one per file

Every file is read back, never a sample — a sample is a guard that passes on the files nobody
overwrote. What changed on 2026-09-08 is how that is paid. Until then the script published with one
`az storage file upload` **process per file** and verified with one `az storage file show` process
per file: for the ~46-file publication the lanes produce that was **184 CLI launches for two
targets**, each paying the CLI's start-up, a token lookup and a fresh connection for one request, at
1–3 s apiece — so "Publish bundles to every portal target" took **5–10 minutes** of a bake whose
compile is ~7. The maintainer's directive, after asking why the bake queue ran so slowly: *"how many
are there? this must be one bulk query"*.

It is now `publish-bake-files.py` beside the script, **one process per phase per target** on the
Azure SDK with the same CLI identity (`AzureCliCredential` + `token_intent=backup`, the SDK's form of
`--auth-mode login --backup-intent`):

| phase | before | after |
|---|---|---|
| upload | 46 processes per target, sequential | 1 process: parent directories ensured, then every file through a 12-wide thread pool, stamped `digest` + `publication` |
| read-back | 46 processes per target, sequential | 1 process: the destination and `modules/` **listed once**, then every manifest file's properties over one connection pool, one TSV row per file |
| seal | 1 process | 1 process (a one-line plan through the same uploader) |
| per target | ~93 launches | 3 launches + a handful of `az` decisions (sentinel present? marker content?) |

🚨 **The listing cannot carry the stamps.** Azure Files' *List Directories and Files* returns names
and sizes, never metadata, so the per-file `get_file_properties` inside one process **is** the bulk
read; the helper prints `verified N file(s) … in S s (L listed in K listing call(s))` so the cost
stays measured rather than assumed. The verdict logic did not move: bash still sorts every row into
*ours* / *neutral* / *foreign* / *unreadable*, asserts the denominator, and refuses exactly as above
— only the **input source** of the sweep changed. A row is five tab-separated fields (path, state,
digest, publication, length) with `-` for an absent stamp and `absent` / `error` as states in their
own right, so a transient fault can never read as "no digest recorded"; the parse asserts the field
count and refuses on any other shape. The SDK is installed **by the script**, pinned, followed by
`sdk-check` as the positive signal — a satellite fetches the script at `platform-ref` and runs the
lane at its `uses:` pin, and the two move independently, so a workflow-side install would leave the
newer script without its dependency.

Measured locally against the overlap harness's fake share: the whole suite — about twenty-five full
publications (upload, read-back, seal, plus `sdk-check` each, the generation-layout cases writing
two directories apiece) — in 25 s wall; under a second per publication, where the CLI shape spent
minutes per target.

### Superseded is not always a failure — the convergence verdict

🚨 **The postcondition and the sealed-skip answer the same question and used to disagree,
and the disagreement is what made core CD fail.** The skip at the top of `publish_to_target` says a
sealed directory is already-published when the framework identity *and* the source commit match —
the publication key is **content × framework**, and a different run's bytes for the same key are
explicitly acceptable. The postcondition can only ask *"are these MY bytes"*. So a run that finds the
shelf unsealed, uploads, and is then overwritten by a sibling publishing the **same content** was
told it had shipped nothing, when in fact the publication it was asked to make was on the shelf,
whole and sealed.

**Measured — 2026-09-08, the incident that made it loud.** Core CD runs `34205409381` and
`34206854855` both published `plugins` at source `cfac152ef023bc8e16203511aa60b50f581d3161` for
identity `s057b1e7785fba6c6ba079e9d84a0c00d`. `BAKE_PUBLISH_TARGETS` holds two shares; each run won
one and each went red on the other, with the same verdict: *40 of 45 file(s) were overwritten … the
remaining 5 are byte-identical*. The **40** are bundle zips and module packages — the compile is not
reproducible byte-for-byte. The **5** are `source-commit.txt`, `repository.txt`, `architecture.txt`,
`modules/_index` and `platform-surface.json`, byte-identical *because it is the same content*. Both
shares ended sealed with exactly the right bytes; both CD runs failed; the run produced no sealed set
and the platform pin behind it did not move.

So `ours = 0, foreign > 0` now converges instead of failing, on **positive byte-level proof of all
three** — nothing inferred, nothing waited for:

1. every **non-payload** file is byte-identical to this bake's (foreign markers `0`, *and* the
   neutral-marker count reaches `MARKER_COUNT` — the denominator, so it cannot pass having checked
   nothing);
2. every foreign file names **one** publication, and that publication is stamped — an unstamped file
   can never satisfy it, because `<unstamped>` is not a legal token;
3. `_complete` is on the shelf, its digest is the SHA-256 of **this bake's own listing** (so the
   sealed bundle *set* is ours, name for name — a same-content sibling with a wider set is refused)
   and it carries that same publication token (so the seal belongs to the bytes under it, not to an
   earlier publication a third writer left behind).

Anything less is the superseded **red**, unchanged, with the reason printed beside it. Convergence
never touches the **mix** verdict, never seals, never deletes, and never reports a publication that
is not there — it reports that *somebody else made the exact one this run was asked for*, names
them, and counts it as `targets-converged` rather than `targets-published` so no summary claims a
seal this run did not write.

🚨 **What it does not cover, stated so nobody re-derives it:** a sibling that has **not sealed
yet** when this run's sweep ends. In the incident that was 21 seconds on one target and −0.24
seconds on the other — so of those two reds, one converges and one does not. Closing that gap by
looking again later would be a retry, and by looking more slowly would be a bound; the fix is the
generation layout, where the two runs never share a directory and neither has to lose.

The same two stamps close the carry-forward (below): `carry-forward-bundles.sh` verifies each
bundle it downloads against the digest the publication records, and refuses when the carried set
names more than one `publication` — which is what "the publication was replaced while I was reading
it" looks like from inside a narrowed bake.

## The seal triggers the sync — the publication and the sources are ONE unit

A sealed publication is bytes compiled from **one commit** of the producing repository
(`source-commit.txt`). The instance's SOURCES for that repository live in the mesh and advance only
through the git sync. They must be the same commit, or every bundle is — correctly — declined on its
source fingerprint (#2813) and the instance compiles every type from whatever it holds.

Measured on the control instance, 2026-09-08, two ways they were NOT the same commit:

1. **The hook fires before the seal.** The `workflow_run` green-build hook arrives when the
   repository's build goes green, which is BEFORE its publish-bake job seals the bundles for this
   identity. `SealedSyncGate` held the source — "not sealed for this instance; it advances when it
   is" — correctly. Nothing re-fired when the seal landed minutes later, so *when it is* was never.
2. **"At the commit" was a claim, not a fact.** The config recorded `lastSyncCommitSha = 76cdb553b`
   with outcome `Skipped`: the importer's content marker matched, so it never read the partition.
   Three `Crm/Source/Mail*` files a commit had deleted were still in the mesh — kept from
   the prune because the conflict horizon was frozen and, judged by timestamp alone, the previous
   import's own writes read as "newer on the server". 25 live sources against a bake of 22; no bake
   of that repository could ever match again.

What closes both, in one seam (`IPublicationSyncReconciler`, implemented by the git-sync layer as
`SealedPublicationSyncReconciler`, invoked by `ShippedPrebuiltBundles.SeedPublishedRoot` after every
publication sweep with what it sealed and what it declined):

- a source **behind** the seal is imported at the sealed commit — the seal IS the evidence the gate
  was waiting for (`SealedSyncReconcile.Action.ImportAtSealedCommit`);
- a source **at** the sealed commit whose types were nevertheless declined on their source
  fingerprint is re-imported at that commit with the content-skip bypassed
  (`ImportConflictPolicy.Reconcile` → `GitHubSyncService.ReconcileAtCommit`) — every conflict
  protection stays armed;
- and **only a person's write is a server edit** (`ImportConflictPolicy.IsHumanEdit`): a node the
  import itself wrote (system identity, or no author) is never preserved from the prune, however
  new its clock. That is what lets a repository's deletion reach an instance whose horizon is held.

A hold is written onto the config (`GitHubSyncConfig.LastSyncNote`, outcome `Held`) and logged at
Warning **once per reason**, never per delivery. The pure decisions are pinned in
`SealedSyncReconcileTest` and `ImportConflictPolicyTest`.

## What is NOT closed

Stated plainly, because a page that only lists what works is how the next session repeats this.

- 🚨 **The postcondition is a postcondition, not mutual exclusion.** It leaves one window: between
  the last verification read and the `_complete` upload. A publisher that overwrites a file inside
  that single-upload window still lands under this run's seal. That shrinks the exposure from the
  whole ~90-second publication to one file upload, and it is why the *layout* question stays open —
  a generation directory plus an atomic pointer swap removes republication in place entirely, and
  is the shape the read side already pins.

  **That layout is now designed, and BOTH its reader half and its writer half are landed**:
  [Sealed Publication Generations](../SealedPublicationGenerations) carries the directory shape, the
  resolution rules, the retention rule, and — the part that decides the order — why a *new* writer
  and an *old* writer on one prefix is the half-migration to avoid: the pointer-following reader
  would keep serving its generation and never see the flat writer's newer publication, a stale serve
  with nothing red anywhere. The writer is behind a `publication-layout` selector whose lane
  default moved from `flat` to **`generation`** at phase 4 (2026-09-14), so **every producer now
  writes generations** — the six node repos by that default (and core CD's `plugins-bake`, until
  #6143 removed it, by its own explicit input). 🚨 **And since phase 5 (2026-09-17) the FLAT COMPATIBILITY COPY is DISPOSED OF
  rather than rewritten**: once `_current` has moved and been read back, the prefix's own
  `_complete` is deleted first and then the files it positively identifies, so nothing is written at
  the prefix in place any more and the window in this section's first paragraph has no subject left.
  Merely ceasing to refresh it would have been the wrong change — the copy would have stayed sealed
  and complete while the pointer moved past it, which is a *permanent* stale serve to any reader
  that cannot follow the pointer. 🚨 **The reading a reader gets from a pointer it cannot follow is
  therefore no longer a publication**, and the readers that DECIDED on that fall-back rather than
  serving it were fixed with the same phase (the seal index and the gate that consumes it, the
  release gate's denominator, the retention identity rules, and the availability gate's wording).
  **Generation retention — the stated
  precondition on flipping — has landed too**: the portal's own `PrebuiltBundleStore` sweep now
  collects a generation no `_current` names, whose pointer resolved cleanly, whose own seal could be
  read, and that is older than the 30-day window, applying the identity rules' fail-closed discipline
  one level down. Every producer's pin has reached the writer and flipped, and since #6143 every
  prefix has ONE producer — `plugins` is written by MeshWeaver.Plugins' own lane alone — so no
  migration step remains here.

  🚨 That page also records what an **OCI registry** does and does not close, since the fleet is
  moving plugin bundles into one: content-addressed blobs make a mix unrepresentable, but a **tag**
  is a mutable last-writer-wins reference and simply moves the defect unless the seal names
  **digests** — the rule already in force for images via `MW_IMAGE_DIGEST`.
- **A refused publication leaves the prefix unsealed**, which every consumer skips — correct, and
  it means an overlap now costs a red lane and a re-run rather than a portal that renders nothing.
  It is not free: the identity serves nothing until either publisher runs again.
- 🚨 **Expect the reds, and do not read them as noise.** The four same-lane overlaps measured on
  2026-09-06 were, every one of them, a mix being sealed in silence. Under the postcondition each
  becomes a red publish job in the repo that lost the race. That is four reds a day the fleet did
  not have before, and it is the correct number: the alternative is four sealed mixes a day, which
  is what the fleet actually had. Whoever is holding the loser's re-run should not "fix" it by
  loosening the check.
- **How often it bites, with the denominator it needs — measured 2026-09-08.** 30 core-CD runs
  examined; 3 had not reached the bake job, 16 were cancelled before it and 2 decided not to
  publish, leaving **9 core-CD bake jobs that actually executed**. Counting every publication of
  either lane that had a same-identity run overlapping it in time — 4 core-CD plus 5 satellite
  `publish-bake` — the corrected rate is **2 failures / 9 overlapping publications (22%)**, and both
  failures are the two halves of the single mutual supersession above. 🚨 **All 9 overlaps were
  same-lane; zero were cross-lane**, which reproduces the 2026-09-06 finding on a different day and
  is the second independent measurement saying that "one owner per prefix" addresses none of this.
  The convergence verdict takes that 2 to 1; the layout takes it to 0. **2026-09-10 makes it three**
  — 4 same-lane contentions, 0 cross-lane, over 61 executed bake jobs; see "Reproduced a third time"
  above, which also measures the thing the earlier two did not: **every** prefix the two lanes shared
  that day, they shared carrying *different* content, so the sealed-skip cannot separate them and the
  premise of #3461 is confirmed rather than narrowed.
- **The window itself remains — in THIS layout.** It cannot be removed here: in-place replacement
  means unsealed time, and the alternative was a layout migration every reader had to land first
  (the portal boot seeder, the gate's Azure-direct paths, and every pinned satellite workflow copy).
  That migration is now complete through phase 5, so what is left is the pointer's own one-line
  write — and an atomic rename would remove even that.
- 🚨 **THREE Azure-direct readers addressed the PREFIX rather than the publication**, and this
  entry said TWO until 2026-09-14. `compose-sealed-modules.sh` and `node-repo-gate.yml`'s inline
  `download-batch` composed their paths under `prebuilt-bundles/<identity>/<source>/` directly, so
  they read the flat copy whatever the pointer says; **both were fixed in phase 3**, which is what
  made phase 4's default move safe for them. The third is `check-release-availability.sh` — the
  upstream gate `main-cd`, `release.yml` and every node repo's `publish-bake` run — which probed the
  prefix's own sentinel and therefore answered *"no sealed publication"* for the ~90 s of every
  generation publish in which the flat compatibility copy is unsealed; routed through the same
  resolution now. All three are executed by `test-publication-pointer-readers.py` (**26 cases over
  the three readers** since phase 5, which added the phase-5 prefix — a pointer, its generation and
  no flat copy — for each of them, plus the two faulted-pointer cases the availability gate must
  call CANNOT-DETERMINE rather than an absent upstream). They are named as phase 3's precondition on
  [Sealed Publication Generations](../SealedPublicationGenerations); the publish lane's own two
  readers (`bake-scope.sh`, `carry-forward-bundles.sh`) already resolve it.
- **The Azure-direct read path carries no generation.** `az storage file download-batch` against the
  share has no server to ask, so `--storage-target` consumers still do unpinned N+1 reads. The lanes
  all pass `--registry-url`; the storage path is the OIDC fallback.

## Verification

Both harnesses provoke the interleave deterministically rather than racing it, and both fail when
the pin is removed:

- `test/Memex.Portal.Shared.Test/SealedModuleCompositionTest.cs` — the REAL registry endpoints in a
  TestServer, the REAL `memex build plugin` composition against them, and a publisher that reseals
  between the first module fetch and the second. Unpinned, it composes `MeshWeaver.AI` from
  generation 1 and `MeshWeaver.Essentials` from generation 2 and says nothing.
- `.github/scripts/test-sealed-module-compose.py` — runs the REAL `compose-sealed-modules.sh`
  against a stub registry that republishes mid-composition. Four cases: settled, resealed once,
  reseal storm, and a registry publishing no generation at all. It asserts `If-Match` was actually
  sent, because a script that stopped pinning would still compose two files and pass on the outputs
  alone.
- `.github/scripts/test-publish-bake-overlap.py` — runs the REAL `publish-bake-bundles.sh` **twice,
  interleaved**, against a stub share, and reads the verdict off the BYTES rather than off the
  script's own log: each fixture bundle names the bake that produced it, so "the sealed directory
  holds two bakes" is a fact about the shelf. Both I/O edges are substituted over ONE filesystem
  share — the stub `az` on PATH for the per-target decisions, and a fake share backend the bulk
  helper loads from `PUBLISH_BAKE_FAKE_SHARE_BACKEND` for the uploads and the read-back — with the
  upload pool one wide so the second-publisher hooks fire at a named file; one control runs the
  default (parallel) pool. The helper's row rendering is pinned by running the helper itself, and
  `sdk-check` runs against the REAL pinned SDK. **82 assertions** (the generation-layout cases
  included — see [Sealed Publication Generations](../SealedPublicationGenerations)) — three controls
  that must PASS (settled publish, republish of new content, already-published skip), the other lane
  in flight, the other lane completing inside a gap, a full supersession, an unreadable read-back, an
  unstamped incumbent, two concurrent runs of ONE repo, and the three convergence arms (a sibling
  publishing the SAME content and sealing it → success; the same sibling **not** sealing → still red;
  the same sibling sealing a **different bundle set** → still red). The convergence fixture pins
  `platform-surface.json` to the platform rather than to the bake, because that is what the incident
  measured — a fixture that made it differ per bake could not reproduce a convergence and the case
  would pass having tested the wrong thing. `--expect-defect` runs the same cases against the pre-fix
  script and asserts the opposite; run against `main`'s script with the ordinary arms, 5 of the 47
  fail, which is the negative control for the convergence verdict.
- `carry-forward-bundles.sh --self-test` — eleven cases, now executed by CI for the first time
  (this script runs only inside a node repo's publish lane, so the first execution of an edit used
  to be a production publish). It covers the shrink refusals it has always owed plus the
  one-publication postcondition, the digest mismatch, the fail-closed unreadable stamp, and the
  adoption path where an incumbent predates stamping and the check reports — with numbers — that it
  proved nothing.

### In production — and why a retrospective log sweep cannot settle it

The harnesses above prove the three answers in a TestServer. They cannot prove a deployed portal
stopped throwing, and #3876 stayed open on exactly that bar after its four readers and two route
opens were fixed. What the portal can and cannot answer, measured 2026-09-11:

- **The durable counter is the incident node, not the log.** `Admin/_LogIncident/<fingerprint>` on
  the **control instance** (the same path on the public instance answers
  `Not found`) carries `occurrences`, `firstSeen`, `lastSeen` and the pod names, and it outlives
  Loki's retention. For `af1ee515fdf60bd1` it read **7 occurrences, last 2026-09-10T02:35:29Z**.
- 🚨 **The ISSUE is not that counter, and can silently stop tracking it.** The node also carries
  `occurrencesAtLastComment` plus, when the automation cannot post, `status: "Failed"` and the
  reason — here `"Resource not accessible by integration"`, stuck at **5** while the count had
  reached 7. Two recurrences after the issue was filed were never folded into it, so **a quiet
  issue thread is not a quiet incident**. Read the node, never the thread.
- **What discriminates a pre-fix occurrence from a live one is the pod's ReplicaSet hash**, not the
  timestamp. All 7 fall on `77cfc55bfc` and `bf77c847`, while the fixes merged 2026-09-10 00:47Z
  (#3877), 12:07Z (#3885) and 18:57Z (#3957) — the last occurrence is 1 h 48 m after the first of
  those and still on the *previous day's* ReplicaSet, so it ran an image predating it. Confirm what
  a replica carries by FILE/SYMBOL against the commit `/api/version` reports, never by merge
  ancestry (a queue-merged commit fails `is-ancestor`).
- 🚨 **`Logs`' `sinceMinutes` is a REQUEST, not a coverage guarantee, and the run never reports the
  window it actually covered.** `{ "requestedAction": "Logs", "query": "_complete",
  "sinceMinutes": 2880 }` against the public instance returned `entryCount: 0` carrying its `logQl` — an
  answer by the rule in [Operating From The Portal](../OperatingFromThePortal), and still worth
  nothing here: the positive control, the same query for a string that *does* occur, landed **21
  lines spanning only 05:29Z–06:24Z**. The zero evidences under an hour rather than the two days
  asked for, and the known occurrences are simply outside what Loki still holds. **Date the oldest
  line a positive control returns before reading any `Logs` zero as absence** — against a window a
  ~90 s republish can hide in, a retrospective sweep cannot settle this at all.

So the verification that remains is a **live** one — a satellite gate reading the route through a
real mid-replace window, or through a pruned identity, which is permanent and never self-heals —
and the instrument that records it either way is the incident node's own counter.

## The release gate reads the surface of the release it gates

Policy `exact-release-surface` ([Policy Not Prose](../PolicyNotProse)). The portal type surface the
release gate links a landed module against ([Module Platform Link Gate](../ModulePlatformLinkGate))
is a fact about ONE portal image, and every published release records its own:

```
prebuilt-bundles/_releases/<release-version>            → the release's framework identity (unchanged)
prebuilt-bundles/_releases/_surface/<release-version>   → platform-surface.json measured on THAT release's image
prebuilt-bundles/<identity>/<source>/…/platform-surface.json → the bake's description; read by no gate
```

### Why the publication cannot carry it

A content publication is keyed by content × framework identity, and one core commit is baked
against many portal images whose module closures differ: the image is built from a Plugins commit
that moves independently of core, without changing the core commit or the framework identity.
Two incidents came out of reading the surface from the publication `_current` names:

- **Stale (ci.9468, 2026-09-27).** ci.9468 measured its portal surface at 15:56 UTC, but both share
  targets skipped publication because core commit `2bb14d8` was already sealed. The live surface
  stayed the 10:08 UTC document, whose `MeshWeaver.AI` entry omitted `MeshWeaver.AI.ProviderRouting`,
  and the gate held the release over the landed OpenAI module — a correct hold on the document it
  received, which described another image.
- **Backwards (review of #5818).** The first fix republished the publication whenever the surface
  differed. In the generation layout two same-source bakes then write disjoint generations, and
  whichever moves `_current` LAST wins; the never-backwards guard orders source commits, and two
  equal commits cannot be ordered, so a slower bake of the OLDER image took the pointer back. A
  deterministic interleaving of the real publisher reproduced it: the newer surface sealed, and the
  pointer then named the older generation.

The pointer is not wrong in either case — both generations are whole and carry the same content.
It simply cannot answer a per-image question, so nothing that gates may ask it one. The choice was
between this contract and shared canonical surfaces with producer provenance plus an ordering over
images; the per-release key needs no ordering at all, because every writer of one key measured the
same image.

### The contract

- **The publisher** (`publish-bake-bundles.sh`, `RELEASE_SURFACE_DIR`) writes the bake's
  `platform-surface.json` to `_releases/_surface/<release-version>` on EVERY run that names a
  release and carries a surface — before the sealed-skip, like the marker, and before the marker
  itself, so a reader that finds the marker finds the surface. A failed write fails that target
  before the marker announces the release. A run that names a release but carries no surface warns
  and writes none. The receipt counts `release-surfaces=N` on every run. Only core CD's
  `meshweaver-content` bake passes a release version, and it measures the promoted
  `memex-portal-ai:<version>` image itself (the identity is verified against the bake first).
- **The shared publication is untouched by the surface.** Its skip key is content × framework
  again: a same-content bake against a newer image SKIPS the publication and records only the new
  release's surface. Nothing republishes over a surface difference, so there is no pointer race to
  win or lose.
- **`release.yml`** carries `_surface/<ci-version>` to `_surface/<clean>` byte for byte, beside
  `_db` and the marker: the clean tag is a retag of the very image the continuous build measured.
- **The gate** (`PublishedBundleCatalogue.Read` → `ReleaseSurfaceOf`) reads exactly
  `_releases/_surface/<target-version>`. No fallback: a release without one is UNMEASURED — every
  link check Indeterminate, reported on the advisories and neither a hold nor clearance, exactly as
  a pre-#3651 publication always was. A document that does not parse, or that names a framework
  identity other than the marker's, is the same advisory, named.
- **"Latest" views are derived, never authoritative.** Anything that wants "the newest surface"
  picks the newest release (`_releases` markers, SemVer-ordered by the caller) and reads that
  release's document; nothing reads the publication's copy to decide.

### Transition

Releases published before this contract carry no per-release surface, so their link checks become
advisories rather than holds — the newest release, which a roll targets, carries one from its first
CD run on this publisher. A portal still running the previous reader keeps reading the publication's
copy until it rolls; that copy now changes only with the content (each core commit republishes it),
so it can be stale for a same-commit reconcile, as before the first fix, and never moves backwards.
`PrebuiltBundleRetention` retires `_releases/_surface/<version>` together with that version's
marker, and removes an orphan continuous-build surface once it is past the retention window (MeshWeaver#6990,
[Prebuilt Bundle Retention](../PrebuiltBundleRetention) → "Per-release surfaces follow their
marker"). `_releases/_db/*`, a few bytes per release, is still not collected.

### Evidence

- `.github/scripts/test-publish-bake-overlap.py` — *exact-release surface*: for flat and
  generation layouts, with and without a content sha, a same-content bake against a newer image
  skips the publication and each release carries its own surface; a surface-less bake writes none
  and warns; a node repo (no release) writes none; a failed surface write fails the target before
  the marker. *Interleaved same-source bakes with DIFFERENT surfaces*: release A's bake is paused
  mid-upload while B publishes and seals; A then takes `_current` (asserted — that is the race), and
  the gate still reads B's surface for B and A's for A. Falsified two ways: `--gate-contract pointer`
  (the read this replaced) fails exactly that assertion — B judged against A's image — and the
  previous publisher (head `6472b7f05`) fails it under either read.
- `ReleaseLinkGateTest` — `EachReleaseIsJudgedAgainstItsOwnSurface_NeverThePublicationsShared`
  (two releases, one identity, one publication whose surface is the wrong answer in both
  directions), `AReleaseWithNoSurfaceOfItsOwn_IsUnmeasured_EvenWhenThePublicationCarriesOne`,
  `AReleaseSurfaceNamingAnotherIdentity_IsNotLinkedAgainst`. Against the previous reader the first
  fails in both directions.
- `PlatformBakeLaneGuard.TheExactReleaseSurface_IsWrittenCarriedAndReadUnderOneDirectoryName` pins
  the one directory name across the publisher, `release.yml` and the reader.

Related: [CI Content Bake](../CiContentBake) · [Plugin Build Contract](../PluginBuildContract) ·
[Bake Identity Mismatch](../BakeIdentityMismatch) · [Module Build Architecture](../ModuleBuildArchitecture)
