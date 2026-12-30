---
Name: Module Versioning
Category: Architecture
Description: How a package's version is decided — what you author, what the build derives, why an unchanged version means "delivered to nobody", and the one blind spot that made twelve packages undeliverable.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2v6m0 8v6M4.9 4.9l4.2 4.2m5.8 5.8l4.2 4.2M2 12h6m8 0h6M4.9 19.1l4.2-4.2m5.8-5.8l4.2-4.2"/></svg>
---

# Module Versioning

> 🚨 **Rule change, 2026-09-07 (maintainer) — see [Module Adoption Policy](@/Doc/Architecture/ModuleAdoptionPolicy).** Delivery is no longer keyed on SemVer alone: a rebuilt same-version bundle for this platform's identity is adopted, and a fallback generation re-examines every new build. Implemented in [PR #3661](https://github.com/Systemorph/MeshWeaver/pull/3661) (2026-09-08); the sections below describe the mechanism as it runs now.

**A package's version is not decoration. It is the ONLY thing that decides whether anything you
built reaches a portal that already has an older copy.** Get it wrong and the pipeline stays green,
the bytes reach the shelf, and no installation ever asks for them.

This page is the authoring reference for that number. For the *node* revision counter — a different
number entirely — see [MeshNode Versioning](/Doc/Architecture/MeshNodeVersioning). For what a module IS and how a
deployment activates one, see [Modules](/Doc/Architecture/Modules).

🚨 **The PLATFORM's version is a third number, and it is not authored here.** `PlatformVersion` has
exactly two shapes — `X.Y.Z-ci.<n>` for every continuous build and clean `X.Y.Z` for the release, no
`rc`, no `preview`, no labelled line, ever — stated authoritatively in
[Release Process & Versioning §1](/Doc/Architecture/ReleaseProcess). Read it before writing a
package's `content.minMeshVersion` **floor**: a floor is a platform version, and SemVer §11.4 ranks
pre-release identifiers as text, which is how 42 packages came to declare floors no shipping platform
could ever satisfy (#3554). 🚨 A floor is an **authoring** claim checked at pack time
(`check-module-platform-floor.py` refuses one above the platform the bundle is built against) — at
runtime it is advisory and loadability is measured, never declared
([issue #3648](https://github.com/Systemorph/MeshWeaver/issues/3648)). Getting it wrong therefore
fails your build; it is not a knob for keeping a module off a deployment.

## 🚨 The compatibility LADDER — what keys compiled bytes (policy `platform-backwards-compatibility`)

> Policy [`platform-backwards-compatibility`](../PolicyNotProse): platform builds are **backwards
> compatible within a major and a declared compatibility epoch**. This section is the manual for it;
> every older section below that speaks of "the framework identity" moving on a platform roll
> describes the scheme this one replaced and is kept as the record of why.

**The ladder.** `platform1+plugin1 → platform2+plugin1 → platform2+plugin2 → platform3+plugin2 → …`.
A platform roll keeps the OLD plugin bytes — **no rebuild, no re-seal**. A plugin rolls independently,
built against the platform that is RUNNING. Only a **declared break** (an epoch bump, or a major bump)
steps off the ladder, and it does so on purpose.

**The key.** Compiled NodeType bytes and module bundles are keyed on the platform **compatibility
key** `c<major:D3>e<epoch:D3>` — e.g. `c003e001` — never on a per-build identity:

| what | where |
|---|---|
| the key | `FrameworkBuildIdentity.FrameworkVersion` (== `CompatibilityKey` == `PrebuiltAssemblySeeder.LiveFrameworkMvid` == `ProducerStatedIdentity`), computed by `PlatformCompatibility.KeyOf(major, epoch)` |
| `major` | the `AssemblyVersion` major, derived from `$(PlatformVersion)` |
| `epoch` | `src/MeshWeaver.Compiler/platform-compatibility.json` → `"epoch"` — the ONE source: `Directory.Build.props` reads it into `$(PlatformCompatibilityEpoch)` and stamps `AssemblyMetadata("MeshWeaverCompatibilityEpoch")` into every assembly, and the runtime reads the same file embedded (`PlatformCompatibility.Declaration`) |
| read off a foreign host | `FrameworkBuildIdentity.ResolveIdentityForDirectory(/app)` — the anchor `MeshWeaver.Compiler.dll`'s metadata, no manifest needed (`mw-plugin-test framework-identity … --expect` compares this) |
| the store tag | the whole 8-char key (`v<version>-c003e001-<hash>.dll`), so every build of an epoch hits the previous build's bytes |
| a dependency record's platform entries | `compat:c003e001` (`CompiledDependencies.CreateCompatibilityIdResolver`, `ToolchainIdOf`) — a platform build moves no record; a MODULE entry is its `pkg:` package-version floor when the module carries one, else its `min:` floor ([A floor must move with the module](../DependencyRecordFloor)) |

The per-build surface/commit identity (`s<hash>` / `g<sha>`) is **provenance only** —
`FrameworkBuildIdentity.BuildProvenance`, `ProducerStatedProvenance`,
`ResolveBuildProvenanceForDirectory`, `FrameworkIdentity.ReadProvenance`. It is logged (the pre-warmer
names key, platform build and provenance together) and recorded, and it NEVER decides a cache miss,
an adoption, a load or a roll. `PlatformCompatibilityRatchetGuard` reds any statement that compares
one of those members.

**The RANGE: floor and ceiling.** Within one key, bytes carry a platform range:

| field | bundle manifest | NodeType record | meaning |
|---|---|---|---|
| FLOOR | `producerPlatformVersion` | `CompiledPlatformVersion` | the platform build that PRODUCED the bytes (`PlatformBuildInfo.PlatformVersion` of the compiling/baking process; `mw-plugin-test` images carry `MESHWEAVER_PLATFORM_VERSION` for it) |
| CEILING | `platformCeiling` | `PlatformCeiling` | the highest platform build the bytes claim, **open when absent** |

The one rule, `PlatformCompatibility.DeclineReason(producedKey, floor, ceiling, liveKey, running)`:
**same key AND floor ≤ running ≤ ceiling ⇒ adopt and bind to the running platform; anything else ⇒
declined LOUDLY, both versions named.** There is no other version gate. This rule alone has no
floor to compare when none is stated; what then decides is the measurement below.
Ordering is `PlatformReleaseOrder` (the run ordinal: the patch of `<major>.<minor>.<run>`, or the
`ci.<n>` of a retired tag); a clean release against a run-numbered build is unordered and therefore
never a "newer" reading.

**An unknown producer is measured, never assumed older** (MeshWeaver#10011). A bundle under the same key
that states no producer — or one that cannot be ordered against the running build — is adopted only after
the member-level link check (`ModulePlatformLink` with `ModuleLinkOptions.WithMembers`) resolves every type
and member its bytes use on the running platform, in every lane: the mounted shares, the shared CI
publication and the registry download (`PluginBundleClient.SeedAll`). A build that fails is declined whole,
naming the missing member; the previous build keeps serving or the live source is compiled. A build that
passes is stamped with the running platform, because that is what it was proven on.

The registry that re-serves a bundle states its `producerPlatformVersion` and `platformCeiling` too. Both
halves are needed. Until 2026-12-23 the registry dropped the two fields and the download lane read "none
stated" as "older, accepted" with no check at all, so an instance on 4.0.16493 adopted a Store build that
calls `PackageManifest.Hosts`, a member its platform does not have. Nothing failed at adoption; the
package feed failed with `MissingMethodException` on every later pass.

**What this does not cover.** Bytes from a KNOWN OLDER producer are not measured; the platform repository's
own compatibility gate is what protects them. No link check sees a member that became `required` after the
bytes were compiled: the compiler enforces `required`, the runtime does not, so older bytes construct the
object and leave the member at its default. Give such a member a meaningful default instead.

**Binding.** A plugin/NodeType assembly compiled against platform `3.0.0.0` binds on a platform
stamped `3.1.0.0`: `PlatformBinding.MayBind(compiledAgainst, running)` is `running >= compiledAgainst`,
applied by the module link probe (`ModulePlatformLink`: lower ⇒ linkable with an advisory, higher ⇒
`BindingConflict`, i.e. floor not met), and the NodeType load context and `ModulesAssemblyLoadContext`
resolve every platform name through the default context (TPA roll-forward) — never a private copy,
never an exact-version hard link.

**What a mixed roll does.** Two builds of one epoch serving one mesh (`P2` draining, `P3` new): `P3`
adopts every record `P2` wrote (older floor ⇒ in range) and recompiles nothing. A record `P3` writes
(a source change) carries floor `P3`; `P2` reads it as out of range and — because the ORDER is known
from the run ordinal — **yields unconditionally** (`NodeTypeBuildIdentity.OwnedByANewerPlatformBuild`
→ `DecideFrameworkStale` = `Yield`), overlaying that one type instead of re-keying it backwards. No
re-key war. The census (`bake-report`'s LIVE RECORD CENSUS) counts those records as foreign on `P2`
by the same reader. The ONE roll that crosses from the per-build scheme to the key (old image `s…`,
new image `c003e001`) behaves exactly as every roll did before this change: records re-key once
(the #5353 leaving-yield keeps the draining replica from fighting it), and from then on rolls within
the epoch re-key nothing.

**A DECLARED BREAK.** When compiled bytes must be invalidated — a public API removal or signature
change compiled content can bind, or a change to the skeleton generator
(`DynamicMeshNodeAttributeGenerator`) or any toolchain-generated compile input whose old output is no
longer loadable or correct — bump `"epoch"` in `platform-compatibility.json` and append a `breaks`
entry: `{ "epoch": <new>, "previousEpochCeiling": "<last platform build of the old epoch>",
"reason": "…", "declaredIn": "#<PR>", "members": [...], "affected": [...] }`. Everything built
against the old epoch then declines (its effective ceiling is `previousEpochCeiling`,
`CompatibilityDeclaration.CeilingForEpoch`), and ONLY then does a coordinated rebuild and seal of the
affected plugins sit on the path. Never gate on an exact build identity, never seal or pin an image
around a break: fix compatibility (an `[Obsolete]` forwarder, an API restore, the binder) or declare
the break.

**What a portal that has not rolled gets across a break.** The publish-bake lane's `epoch-leg:
previous` call bakes NodeType content against `previousEpochCeiling` and **carries the previous
epoch's sealed module set forward** for it. It does not rebuild modules, and it never seals this run's
current-epoch module builds under the old key. Before sealing, every carried bundle is verified for its
seal, its identity (`mw-plugin-test module-identity --expect <ceiling identity>`, which refuses a
foreign identity) and its digest. So a module fix reaches an old-epoch portal only when that portal
rolls. Full account: [Framework Identity Churn](../FrameworkIdentityChurn) (#3583).

## The three numbers, and who owns each

| number | lives in | owned by |
|---|---|---|
| **MAJOR.MINOR** — the series | the package root's `index.json` → `content.version` | **you**, by hand |
| **PATCH** | `manifest.lock` → `version` | **the build** (`gen-manifests.py`), never you |
| **`moduleVersion`** — a content hash | `manifest.lock` | the build. Unordered; nothing can pin against it |

You author a series. The build derives the patch against the last published release and settles it
on `main` in `tag-modules`, so a branch never races the trunk for a number.

🚨 **A published tag fixes what its number means.** The derivation reads two witnesses, the
highest `<Module>/vX.Y.Z` tag and the trunk's committed lock. When a tag sits on the highest
patch, only the tag can say "this tree is already released". A trunk lock that claims the same
number for a different hash is two merges that took one number. It derives `patch+1`. It never
vouches for itself. Before this rule, "either witness recorded this hash" let main's own lock pass
`--check-versions`, because on main that witness *is* the tree being checked. Meanwhile
`tag-modules` refused the cut. MeshWeaver.Education main, 2026-10-06:
*"AgenticBusiness/v1.3.6 already released with content 575e2a2fc0c0b921, but the tree is
8deea0be3cad66db"*. The trunk-only case is unchanged: in the window between a merge and its tag
job, the trunk's own record still counts as released.

🚨 **A tag's content is read from its ANNOTATION first.** `tag-modules` writes every tag as
`<Module> <version> (content <hash>)`. Under `lockOwner: main` a moved package is tagged from the
FEATURE merge that moved it — its first claim (MeshWeaver.Plugins#5205) — and the lock committed
at that commit still names the previous release; the settle PR records the released one after.
So the tag witness reads the annotation, and the lock at the tagged commit only for a tag that
carries none. Reading the lock first called the tag's own tree "moved" and demanded `patch+1` on
every settle merge after a first-claim tag: MeshWeaver.Plugins main, 2026-11-09, *"AI:
manifest.lock records version '1.51.5', but this tree's content requires '1.51.6'"* — `AI/v1.51.5`
was annotated `content db7ff9…` and cut at a commit whose lock said 1.51.4 = `7364d8…`. Validate
stayed red, so no package was handed to the registry. Self-test: `_self_test_first_claim_tag`.

🚨 **A first claim the tip still OWES is a taken number, tag or no tag.** `tag-modules` needs
`settle-locks`, so the settle of a feature merge is always derived before that merge's own run
tags its first claim. When the settle changes the moved package's content itself (a
`mesh-floor.lock` witness riding the settle), both witnesses still name the previous release, and
the settle used to hand `committed + 1` to the settled tree — the very number the first claim
tags minutes later for the feature tree. Main's `--check-versions` was then red until the next
settle bumped past it: MeshWeaver.Plugins#1785, four times in three days (Hosting 4.5.53,
Hosting 4.5.56, Process 4.6.0, Mail 4.2.4 — *"Mail: manifest.lock records version '4.2.4', but
this tree's content requires '4.2.5'"*). `derive_release` therefore computes the trunk tip's
content, and when the tip is unsettled for a package and the tree being derived differs from it,
passes over the number the tip owes its own content; `--settle`'s postcondition accepts exactly
that one-past disagreement with `--materialize` (`settled_past_first_claim`). Self-test:
`_self_test_settle_past_pending_first_claim`.

**The hash input is the Git-visible package tree:** tracked files plus non-ignored untracked files
in the working tree. Git-ignored local outputs (for example, a test `.trx` file under a package)
are not package content and do not affect `moduleVersion`. This keeps a developer's post-merge lock
identical to the lock CI derives from the commit; a new non-ignored content file still needs to be
committed with its regenerated lock.

- **Bump the MINOR for a feature. Bump the MAJOR for a break.** That is the whole authoring rule.
- 🚨 **Never hand-edit the PATCH.** It is derived. A hand-set patch is a claim about a tree you did
  not measure.
- 🚨 **Never commit a node's `version` field.** That is `MeshNode.Version`, the owner's persistence
  clock — not authorable content. A committed counter collides with the durable row on a fresh
  mesh, `MonotonicWriteGuard` refuses the write, and the symptom surfaces four causal steps away as
  *"never reached compilationStatus Ok"*. Strip `version`, `lastModified` and `lastModifiedBy` from
  anything you copy out of a live mesh.
- 🚨 **A published version describes exactly one tree, forever.** `tag-modules.py` refuses to move
  an existing tag onto different content. Bump; never re-cut.

## Why an unchanged version means "delivered to nobody"

Module delivery is keyed on **SemVer and nothing else**. Two independent gates close on an unchanged
version, and neither looks at the bytes:

- `ModuleUpdateDecision` — `landedComparison == 0` → `SkipUpToDate`. The verdict is taken **before
  any download**, and the fetch carries no `If-None-Match`, so there is no byte-level fallback.
- `CatalogLayoutAreas` — the manual **Update** button returns `InstallResult(0, 0)` on
  `ModuleVersion` equality, **before** the module half is even composed. The human override does not
  override.

CI still rebuilds the assembly and POSTs it to `bundles/<Package>?version=<unchanged>`. The shelf is
correct. Nobody requests it. **A fresh install gets the new code; every existing portal keeps the old
one forever** — and the repo, CI and the registry all look green. This is
[MERGED is not delivered](/Doc/Architecture/DeployingPluginChanges) one layer down.

## 🚨 A public symbol in-mesh source calls is retired as `[Obsolete]`, never deleted

Same major serves, so a NodeType compiled live from an installed package must keep compiling on a newer
platform of the same major. Commit `4ba41fe5da` deleted `ModelTiers.LegacyAliasesInUse()` (and the
`Heavy`/`Standard`/`Light` aliases, and the `Tiers(heavy, standard, light, utility)` fluent) inside major 4;
the installed Hosting package's `InstanceAction` still called it and PARKED with `CS1061`. There is no
public-API compatibility step in core's build or CD (no ApiCompat / package validation; `check-surface-manifest.py`
walks project references, it does not diff public members), so nothing caught it. Retire such a member as an
`[Obsolete(..., error: false)]` forwarder and pin it with a test (`ModelTiersObsoleteForwardersTest`).

## 🚨 The blind spot: `src/` and mixed packages

A **mixed package** declares `content.module` and ships an assembly built from `src/`.

`gen-manifests.py` enumerates packages with `plugin_dirs()`, which skips the set the repo declares
in `scripts/gen-manifests.config.json` (see "One checker, every repo" below):

```json
{"skip": ["src", "test", "scripts", "tools", "e2e", "app", "clients", "meshweaver", "…"],
 "hashModuleSources": true}
```

That skip is deliberate and correct for *enumeration* — `src/` is not a package, and skipping it is
what keeps this gate independent of step order and of `validate-repos.py`. **Do not "fix" this by
deleting `"src"` from the skip list.** That changes what `moduleVersion` means for every package.
The narrower, correct switch is `hashModuleSources`.

The defect was narrower: for a mixed package, the module's own source under `src/` was **never hashed
into `moduleVersion`** — so a change confined to `src/` moved **no version, by construction**, and was
therefore built, shelved and delivered to nobody.

Measured on 2026-08-29: **12 of 29 mixed packages** were in exactly that state. The worst was the AI
engine itself — `AI/manifest.lock` on `main` was byte-identical to the tag `AI/v1.0.0`
(`version 1.0.0`, `moduleVersion be7ff235b95fb8e4`) across **205 changed `src/` files**. Since
`MeshWeaver.AI` left the portal image, the module bundle is its only delivery channel, and
`Agent/` + `Skill/` content ships as embedded resources inside that assembly — so an edit to a
built-in agent reached nobody, silently.

**The fix belongs in the derivation, not in a checklist.** For a package declaring
`content.module`, the hash must cover what actually ships in that bundle, so a `src/`-only change
moves the hash, moves the derived patch, and is delivered. Nothing to remember.

### What "what actually ships" means — the closure is narrower than the reference graph

Do not hash the whole dependency network. A bundle's contents are decided by `DepsClosure.Derive`,
which walks the module's own `deps.json` from its direct references and **stops at `MeshWeaver.*`
nodes** — those are never bundled, because a bundled copy would shadow the one in `/app`. Diamonds
ride deliberately: `/app` wins in the default load context while the platform carries a copy, and
the module's copy takes over when the platform sheds it, which is what lets platform slim-downs
land with no re-land coordination.

So for a mixed package the hash should cover:

| | in the hash? | why |
|---|---|---|
| the module project's own sources | **yes** | they are the assembly |
| the module's `.csproj` | **yes** | it pins package versions, and a NuGet bump changes the shipped bundle |
| non-`MeshWeaver.*` transitive deps | **yes**, by resolved version | they are bundled alongside the module |
| **module-owned** `MeshWeaver.*` project references | **yes** — and today they are NOT | they RIDE in the bundle (see below), so changing one changes this module's bytes |
| **image-shipped** `MeshWeaver.*` project references | **no** | never bundled — `/app` supplies them, so changing one does not change this module's bytes |

#### 🚨 `MeshWeaver.*` is not one row — the container lane split it in two

The version derivation implemented for the fix above hashes the module's **own project alone**,
on the reasoning that a `MeshWeaver.*` reference is never bundled. **That reasoning is only half
true, and the half it misses is live.**

`DepsClosure.Derive` does stop at `MeshWeaver.*`, and that is what the `sdk` pack path uses
(`--deps-closure`). The **container** path — now the default for nearly every entry — does not use
it. It reads the module's closure manifest and, for every `MeshWeaver.*` sibling in it, asks
`module-owned-platform.sh` one question: *is this project's source in this repo's `src/` and does
the platform host not already ship it?* If yes, the sibling **is copied into the bundle** and
passed as `--with <Name>.dll`, and the job log says so:

🚨 That second half used to read *"and absent from `src/platform-shipped.txt`"* — a hand-maintained
list, which drifted in both directions and put 27 duplicate copies into 14 of 37 bundles. It is now
MEASURED off the pinned image; see [The Platform-Shipped Witness](../PlatformShippedWitness).

```
closure: MeshWeaver.Blazor.dll RIDES — module-owned (its source is in this repo's src/,
         so it is nowhere in the image's /app)
```

It must ride: nothing else would supply it at run time. But the version derivation does not know
that, so **a bundle can change its bytes without moving its version** — the exact defect the
`src/` fix above was written to remove, one hop out.

**Measured on `MeshWeaver.Plugins`, 2026-09-01** (35 matrix entries, 119 module-owned
`MeshWeaver.*` projects): `MeshWeaver.Blazor` is module-owned and rides in **7** published
bundles — `Analysis`, `AppleMaps`, `EntityViews`, `GoogleMaps`, `GraphViews`, `OpenStreetMap`,
`Radzen`. Not one of those seven `manifest.lock` files hashes a single `src/MeshWeaver.Blazor/`
path. An edit there changes what all seven bundles ship and moves none of their versions, so every
existing portal keeps the old copy — `SkipUpToDate`, before any bytes are read.

The `MeshWeaver.AI` example in the row above is *currently* safe only by accident of a transition:
`MeshWeaver.AI` is listed in that repo's `src/platform-shipped.txt` while `MeshWeaver.Blazor.Portal`
still references the engine. That line is marked to leave with MeshWeaver#2599 — **and the moment
it does, every AI-provider bundle joins the seven above.** Do not read "a change to
`MeshWeaver.AI` does not require bumping `MeshWeaver.AI.OpenAI`" as a standing rule; it is a
statement about one entry in one exclusion list on one day.

**The correct scope is the RIDING closure, not the whole reference graph.** Hash the module's own
project plus exactly the `MeshWeaver.*` siblings `module-owned-platform.sh` says ride in its
bundle. That is neither "own project only" (which under-covers, as measured) nor "the whole
closure" (which bumps every dependent on any change and destroys the signal in the number) — it is
the set whose bytes are actually inside the artifact being versioned.

The ProjectReference walker for this already exists — see `scripts/check-surface-manifest.py`
(`assembly names reachable from start through ProjectReference`), `scripts/project-closure.py`,
and the floor rule in `scripts/check-module-floors.py`. Reuse one of those rather than writing a
fourth; the module-owned/image-shipped split is `.github/scripts/module-owned-platform.sh`, the
same script the pack step and the bundle inspection call, so the three cannot disagree.

**Until that lands, `registry-version ≠ manifest-version` is NOT a sound publication baseline.**
It is proposed periodically as a way to narrow the module lane on `push` (Plugins#889 option 3);
version equality does not imply byte equality while any sibling rides, so narrowing on it would
silently under-publish exactly the bundles above. A sound baseline has to be a **commit** — the
analogue of the bake's `source-commit.txt` — diffed with `project-closure.py`, which walks
transitive in-repo `ProjectReference`s and therefore sees riders for free.

> **If you are reading this while that derivation is still landing:** bump `content.version`'s MINOR
> by hand for any `src/`-only change to a mixed package, and say in the PR that you did so and why.

### What a module is built WITH — `builderInputs`

A mixed package's assembly also depends on projects no package contains: the module-libraries shelf
(it resolves the NuGet packages whose files ride the bundle), the build extension, the version pins
both read. When only those moved, the bundle's content changed under an unchanged version, and every
consumer that already held that number kept the old bundle for good (MeshWeaver.Plugins#7184: static
web assets that reached nobody). A repository declares them:

```json
{"hashModuleSources": true,
 "builderInputs": ["src/Acme.ModuleLibraries", "src/Directory.Packages.Acme.props"]}
```

They are hashed into **every** mixed package's `moduleVersion`, so a change to one gives every mixed
package its next patch number, in one settle. Declaring the key for the first time does the same. An
entry that is not in the tree is an error naming it; the way past it is to restore the path or to
remove the entry.

🚨 **Two builds of one version are still not byte-identical, and a registry must not require it.**
The platform image and the builder inside it are not in the caller's tree, so they cannot be hashed
here, and a release republishes the same version against the new image on purpose. Measured on two
consecutive daily runs of one repository: 13 packages kept their version, and 12 of the 13 shipped a
different main assembly under the same framework identity. A rule that refuses "same version,
different content" would have refused those releases.

**What the bundle records instead.** A change in core's module builder moves no package version. So
the pack lane writes one sha256 into every bundle's `meshweaver/manifest.json`, as `builderInputs`
(`.github/scripts/module-builder-inputs.py`; read as `BundleReader.Manifest.BuilderInputs`). It covers
the builder's and packer's source directories in the platform checkout, the lane's recipe version and
the paths the repository declares above. Two bundles of one version with different values were built by
different builders.

- It is a record. Nothing lands, refuses or updates on it, and a consumer keeps the bundle it holds.
- Absent means "not recorded": the bundle was packed by a platform older than the field. The pack step
  says so in a notice.
- Equal values do not promise equal bytes. The platform image is stated by `frameworkMvid`, and the
  .NET SDK a build extension is published with is not covered.
- Different values do not prove different bytes. Whole directories are hashed, and the bundle tester
  shares one with the builder.

## 🚨 Version strictness — what a platform roll ADOPTS (`Modules:VersionStrictness`)

> Maintainer directive, 2026-09-08: *"typically it should accept newer platform versions, especially
> within the same family ⇒ we can have a setting for version strictness; but for dev we should be very
> tolerant and only use min versions."* And earlier: *"for every new platform release we should be
> able to just roll it and the old modules should work — then it is fully decoupled."*

Until this setting, a portal adopted a prebuilt bundle only when it was sealed under the portal's
**exact framework identity** (`<root>/<identity>/<source>/`). Every platform roll therefore adopted
**nothing** until every satellite had re-sealed for the new identity, and on 2026-09-08 — with CD
unable to produce a sealed set at all — that meant no roll. The identity gate is still the safest
statement there is, and it is still the default for the **image's own bundles**; but a bundle's real
requirement is the set of platform TYPES its bytes link against, and that is **measurable** from the
assembly's own metadata (`ModulePlatformLink`, the module lane's gate — see
[Module Platform Link Gate](../ModulePlatformLinkGate)). So adoption now has a strictness, decided
by `PrebuiltAdoptionPolicy` and read once per sweep:

| `Modules:VersionStrictness` | adopts a bundle sealed for another identity when… | default where |
|---|---|---|
| `Exact` | never — this identity's seal only (the rule before 2026-09-08) | — |
| `Family` | its `_releases` marker places it on the **same major line** (3.x on 3.y), its declared floor (`minMeshVersion`) is satisfied, **and every assembly's platform type references resolve** against the running process | every deployment |
| `Minimum` | its floor is satisfied and its links resolve — the platform line is not consulted | a `Development` host (the Monolith, the Aspire dev profiles) |

What the policy does per bundle:

1. **This identity's seal adopts as before** — no link check; the bytes were compiled against exactly
   this platform.
2. Otherwise the identity is placed on a line through the `_releases/<version>` markers
   (`SealedPublicationIndex.ReleasesOf`). `Family` declines an identity no marker names — it cannot
   establish the line and does not guess; `Minimum` does not need the line.
3. A candidate the line and floor admit is **measured**: `ModulePlatformLink.Check` over each
   assembly's type references against the running platform's surface. Linkable → adopted, stamped
   with the **live** dependency ids (`PrebuiltAdoptionPolicy.LiveStampOf`, so the build-currency
   clause does not immediately call it stale); unlinkable → **compiled from source** on a mesh that
   may compile, or **refused loudly** — naming the type and the missing member — on a
   `Modules:RequirePrebuilt` mesh.
4. The sweep takes, for each source this identity has **not** sealed, the newest sealed publication
   among the admitted identities (`ShippedPrebuiltBundles.FallbackPublishedBundlesOf`). A source this
   identity HAS sealed is never shadowed.

What the link check does **not** see, so nobody assumes it does: a member that moved on a type that
still exists. That surfaces at activation (`MissingMethodException`), where the stale-build self-heal
recompiles the type from source — the same fallback a declined bundle takes, one step later.

**Development.** `Minimum` is what "very tolerant" means: yesterday's bakes load on an unreleased
platform unless a type they need is genuinely gone. A developer who wants the production rule sets
`Modules:VersionStrictness=Family` (or `Exact`) in the Monolith's configuration — a configured value
always wins over the environment default.

> 🚨 **What this setting does NOT decide: whether the replicas of one installation converge on one
> sealed set.** [#3417](https://github.com/Systemorph/MeshWeaver/pull/3417) (fix for #3395) settled
> the mechanism — two compiles in one process resolve one module set — and deliberately left the
> POLICY open: whether a replica whose pinned set no longer matches should (a) restart itself,
> (b) flip readiness so the rollout replaces it, or (c) decline to write NodeType compile records
> while it is behind (#3417 → "Still open"; [Modules](../Modules) → "Replicas of ONE deployment can
> run DIFFERENT module sets"). This setting inherits that gap unchanged: every replica reads the same shared storage under the same
> rule, so two replicas of one image choose the same publication **unless a seal lands between their
> boots** — the in-place-republish window [Sealed Publication Reads](../SealedPublicationReads)
> describes, which `Family`/`Minimum` neither widen in kind nor close (they only admit more
> candidate directories). A replica's adoption is written onto the SHARED NodeType record with that
> replica's coordinates, exactly as a local compile is today. Whether replicas must converge — and
> how — is the maintainer's decision, and it is stated here so that it is not settled as a side
> effect of the strictness default.

## The upper cap: `maxMeshVersion` (policy `package-mesh-version-cap`)

A package may author an UPPER platform bound next to its floor, in the same `index.json`
`content`. It is optional. Absent means the package builds against `latest`, which is the normal case.

```json
"content": {
  "minMeshVersion": "3.1.10300",
  "maxMeshVersion": "3.1.10400",
  "capReason": "needs the pre-10401 shape of IFoo until the adapter lands",
  "capTracking": "acme/Feedback/migrate-pkg-to-latest"
}
```

**What it means today: build and test only.** A cap selects the build-server deployment the
package's modules compile and test against: the highest retained, COMPLETE deployment at or above the
floor and at or below the cap. It never holds a platform roll. Whether it also means anything at
runtime is an open question of the design (Deploy, Test the Deploy, Switch Latest, §10 Q2).

**What validates it** (`resolve-platform.py --check-caps`, run by `node-repo-validate.yml` on every
satellite, so every repository inherits it):

| rule | red when |
|---|---|
| well-formed | the cap is not a platform set (`3.1.<run>`, or a retired `3.0.0-ci.<run>`), or a bound is not a JSON string (`"maxMeshVersion": 10400` is RED, never read as "no cap") |
| cap ≥ floor | the floor would refuse the cap, compared exactly as `PlatformFloor.Evaluate` compares: by run number between two published builds, by numeric core otherwise (so a release floor such as `3.1.0` is valid next to a cap, and `4.0.0` is above any `3.1.<run>`) |
| companions | `capReason` or `capTracking` is missing, or either is present without a cap |
| not stale | the cap is at or above `latest`: a cap that restricts nothing becomes a pin the day `latest` overtakes it, so remove it |
| admitted | no COMPLETE build-server deployment lies inside the floor and cap |

A tree with no cap passes and reads nothing. A tree WITH a cap reads the caller's build API
(`vars.MW_BUILD_API`). An empty variable, or an endpoint that does not answer, is RED naming it,
never a skip.

**Resolution.** `resolve-platform.py --from-build-hosts <build API> --packages-root .` writes
`partitions`, a map `{set: [package, …]}`: an uncapped package (or one whose cap admits `latest`) builds
on `latest`, and a capped package builds on the highest COMPLETE deployment in its range. A package with no
fit is RED, never a silent pick of `latest` or of a version below its floor. The floor is applied the
same way in every step (validation, the range, the partition): `PlatformFloor.Evaluate`'s order. A set name
is ordered by its RUN in every spelling the resolver handles: `/hosts` rows are canonicalised, which
rewrites a retired `3.0.0-rc9.ci.7824` as `3.0.0-rc9-ci.7824`, and the run reader used to see no `ci`
label in that spelling and fall back to comparing equal numeric cores, so a build BELOW a package's run
floor was admitted (#7390). The run is now read through the same set parser the range uses. The mode
is OFF by default. No consumer passes the flag until the control instance serves a `latest` deployment,
because the mode has no fallback to the newest sealed set. That holds for the run's baseline too: in this
mode a consumer job never keeps `PLATFORM_BASELINE`; it verifies the deployment it selected or is RED.
Under an incident freeze (`MW_PLATFORM_REF`) the partitions are derived from the FROZEN set the run takes,
so an uncapped package builds on the same set the main `set` output names.

Both questions are read from ONE answer, `GET <build API>/hosts` on the control instance:
`{aliases:{latest, candidate, previous}, versions:[{version, deploymentName, complete, maxReplicas, aliases,
pinned, caps, cappedBy?}]}` (MeshWeaver.Plugins `Hosting/StandingBuildHosts` §7b). `pinned` counts the
queued or running attempts pinned to a version and `caps` the package caps that need it. `cappedBy`, the
capped packages' names, is served only to the build API's worker token, so it is read only when
`MW_BUILD_WORKER_TOKEN` is the bearer (and is then required); without it only `caps` is read. **A 503 is
an outage, never an empty list**: the endpoint refuses a listing it could not read completely (fail closed),
so the reader retries inside a bounded window and then goes RED naming the outage. Read as "nothing
deployed", it would request a deployment that exists and drop a package's retention. `latest` must name a version
that is retained and `complete`. **`complete` is the only readiness the answer carries, and it is not "a
pod is running"**: it says the record holds that version's full set, so the chart renders its Deployment.
The control instance cannot observe pods truthfully, and KEDA scales an idle version to zero, so the
answer has no `ready` field and the resolver reads none. A complete version scaled to zero is a valid
target: a run pinned to it scales it up, and a host claims only after staging that set. A version with
`complete: false` is skipped.

**The cap keeps its deployment, and is debt.** `node-repo-cap-debt.yml` is a reusable lane a repository
calls daily. It does three things:

1. It publishes the repository's whole cap set as one signed `build-caps` event to the control inbox. The
   control plane keeps one `Hosting/BuildCaps/<package>` node per cap. The build hosts' retention reads
   those nodes, so a capped package's deployment is not torn down while the cap stands. A package that is
   missing from the set has had its cap removed, so its node is deleted.
2. It files ONE submitted `Feedback/Feedback` triage item per capped package: "migrate <package> to
   latest", with the cap, `latest`, the distance in platform builds, the cap's age and `capTracking`. The
   item id is the (repository, package, cap) triple, readable slugs plus a digest of the exact names, so
   two packages whose names slug alike (`Foo.Bar`, `Foo-Bar`) never share an item, and the next day
   refreshes it and never files a duplicate. Removing the cap resolves the item. The cleanup matches a
   repository prefix that no other repository's can start with (`O/R` never resolves an item of
   `O/R-Tools`).
3. It REQUESTS the deployment a cap needs when no complete version in `[floor, cap]` is deployed: one
   signed `build-host-deploy-requested` per needed version, in the receiver's shape (`deployment`,
   `version`, `testerDigest`, `portalDigest`, `runnerDigest`, `coreTestsDigest` when the set has an
   `mw-core-tests` image, `reason: cap:<package>`). The digests are the set's own, read from the
   registry by its version tag, so only then does the lane need the registry credential
   (`registry-username` / `registry-password`), and its absence is RED naming it. A set with no runner
   image is RED naming it. The request is sent after the caps are published and the debt is filed,
   so a refused request leaves both in place. The inbox's 202 is acceptance, not a deployment: the
   cap is admitted only once `/hosts` lists the version complete, and the next run reads that. A
   refusal (a 409 included) is RED carrying the receiver's answer.

A daily lane's red is otherwise red in an empty room, so the caller contract also wires the ci-failure
ledger lane under its own `cap-debt-red` label, on both outcomes: a red opens or appends to one issue and
tells the control inbox, and the next green closes it.

🚨 **What is NOT wired yet:**

- The control endpoints exist (MeshWeaver.Plugins #4221), but no satellite calls the lane until its
  inputs are provisioned (the service-user token, the inbox secret and, to request a deployment, the
  registry credential). Until the control instance serves `GET /api/builds/hosts`, admitting a binding
  cap, resolving from the build hosts and the daily lane are all RED, naming that endpoint.
- Main's floor stamp (MeshWeaver.Plugins `Hosting/PackageFloors`) still verifies every package on the one
  set the run resolved. Until consumers adopt the per-package partitions, a capped package's floor can be
  stamped above its own cap, and the validator then reds it.

## Full rebuild when the platform updates

> 🚨 **Superseded for every platform build within one epoch** — see "The compatibility LADDER" above
> (policy `platform-backwards-compatibility`). A platform release no longer moves the key a module is
> declined on, so it no longer obliges a rebuild; the table below still describes what the lanes
> COMPILE, and a full rebuild is owed only behind a DECLARED break.

A module is built against a platform pin. **When the platform releases, the pin moves and EVERY
module must be rebuilt and republished** — not only the ones whose source changed — or every portal
reads `FrameworkDeclined (built against <old>, live <new>)` and adopts nothing.

So the two lanes differ deliberately:

| trigger | bake lane | module lane |
|---|---|---|
| `pull_request` / `merge_group` | the **affected** closure | the **affected** closure |
| `push` to `main` | the **affected** closure, baselined on the PUBLICATION (`source-commit.txt`), never `github.event.before` | **everything** — this lane records no publication marker, and the registry version is not one (see the riding-closure note above) |
| `repository_dispatch` / `schedule` (release-follow) | **everything** | **everything** |
| `workflow_dispatch` | **everything** | **everything** |

The `push` row is the only one where the two lanes differ, and the difference is a **missing
marker, not a policy**: `bake-scope.sh` reads a `source-commit.txt` sealed beside the bundles, so it
knows the commit its own last publication covered. The module lane's scope still answers FULL on a
push — but since 2026-09-02 the **module build ledger** sits below the scope
([ModuleBuildArchitecture](/Doc/Architecture/ModuleBuildArchitecture) → "Content-addressed outputs"):
every selected module is keyed by its whole compiled+tested closure plus both image digests and the
platform ref, and a key the ledger already holds as Published is reused, not rebuilt. So a push
compiles *every module whose key has no usable Published record* — the Plugins#889 baseline, derived
from content rather than from a version or a commit, which is what makes it immune to the riding
blind spot above. Callers opt in with `ledger: required`.

## One checker, every repo

`gen-manifests.py` is the **platform's**, at `.github/scripts/gen-manifests.py`. `node-repo-validate.yml`
fetches it at the caller's pinned `platform-ref` and runs it against the caller's tree, exactly as the
compile-check lane runs `.github/scripts/compile-check.py` (AGENTS.md → *"never hand-roll a node repo's
CI"*; [Module Build Architecture](/Doc/Architecture/ModuleBuildArchitecture) → *"scripts are centralized —
the lane fetches the platform's copy at the pin; repos keep only allow-files"*).

It was vendored per repo until 2026-09-07, and by then the six copies were five different vintages —
MeshWeaver.Plugins 1157 lines, Education 646, Reinsurance 644, SocialMedia 643, Manufacturing
305, a since-archived repo 646. Each fix landed in whichever copy hit the bug and the other five kept it: `#434` (a release has two
witnesses), `#942`/`#1023` (`--resolve`), and `#1426` — the trunk baseline resolved against the remote's
**live tip**, which reds every intermediate commit of a merge-queue group on `main`, because the tree
under test is compared against locks committed *after* it. Manufacturing's copy never grew the trunk
witness at all, so it also had no `--resolve` and no self-test.

**What stays in the caller** is one allow-file, `scripts/gen-manifests.config.json`:

| key | |
|---|---|
| `skip` | **required** — the top-level directories that are NOT packages. Per-repo by construction (a scratch directory in one repo is a shipping package in another), and `validate-repos.py`'s `package_dirs(root)` must return the same packages `plugin_dirs` does, which the lane's `check-package-enumeration.py` asserts on the checkout and on a fixture (see below). There is no default: a guessed skip list either demands a `manifest.lock` for `scripts/` or silently stops versioning a real module. |
| `hashModuleSources` | optional, default **false** — the #878 fix (hash a mixed package's `src/` project, and the siblings riding its bundle, into its `moduleVersion`). It needs the caller's `scripts/project-closure.py` to expose `graph_of` / `module_owned` / `riding_siblings`, and asking for it without one is an **error**, never a quiet fall-back to the smaller hash. Default false because turning it on **moves every mixed package's version** — a release event, not a script upgrade. |
| `builderInputs` | optional, default none, needs `hashModuleSources` — files or directories every mixed package is built WITH, hashed into its `moduleVersion`. See [What a module is built WITH](#what-a-module-is-built-with-builderinputs) |
| `lockOwner` | optional, `branch` (default) or `main` — **who writes the committed `manifest.lock`**. See [Who writes the lock](#who-writes-the-lock) below. An unknown value is an error, never read as the default. |

Both settings are *declared*, never inferred from whether a file happens to exist: a capability that
degrades silently on a missing input is the skip-trapdoor shape AGENTS.md forbids, and here it would
change what a published version means without saying so.

### 🚨 The declared `skip` is NOT the whole rule — ask `--list-packages` for the effective answer

`plugin_dirs()` applies the declared `skip` **and** an implicit rule of its own: a top-level
**dot-directory is never a package**. Tooling writes them (`check-examples.py` builds under
`.example-check/`, `platform-script.py` caches under `.platform-scripts/`) and hashing one as a
module is how a scratch build ends up demanding a `manifest.lock`.

That second half is what makes `check-skip-sets.py` — which asserts
`validate-repos.SKIP == skip_set(root)` — **unable to see a divergence it exists to catch** (#4774).
A repo enumerates its top-level packages twice: here, and in its own `validate-repos.py`. Measured on
five satellites' `main`, the second enumerator has no dot rule, so an undeclared top-level `.foo` is
**skipped by the canonical and walked by the validator** — validated as nodes it does not contain —
while the two *declared* sets are identical and the guard passes. That is the failure
`check-skip-sets.py`'s own docstring names: *"a guard whose subject moved out from under it and that
answers green has checked nothing, which is worse than the drift it exists to catch."*

So a guard compares **effective enumerations**, never declarations:

```bash
MW_REPO_ROOT=$PWD python3 <platform>/.github/scripts/gen-manifests.py --list-packages
```

stdout carries only the package names, one per line, sorted — a caller diffs its own enumerator's
output against that and needs no copy of either rule; the count goes to stderr so an empty answer can
still be told from a broken one. The canonical's `--self-test` pins both directions over a fixture
tree holding a `.example-check/`, a declared skip and two real packages.

**The guard is the platform's, and it calls both enumerators.** `node-repo-validate.yml` fetches
`.github/scripts/check-package-enumeration.py` beside the canonical and runs it on every caller. The
contract is one function: the caller's `scripts/validate-repos.py` exposes
`package_dirs(root) -> list[Path]` — its skip set **and** the dot-directory rule, a pure function of
the top-level names — and its own `main()` enumerates through it. The guard then compares what the two
enumerators *return*, twice:

- **on the checkout**, name for name; and
- **on a fixture** holding every name either side declares, every top-level directory the checkout
  has, a probe dot-directory and a probe package — so a disagreement that needs a directory the tree
  does not happen to contain today (the dot rule, a skip name one side forgot) is red now rather than
  the day a tool writes one.

That second half is what the per-repo `check-skip-sets.py` could never do, and it found a live
instance on the first run: MeshWeaver.Plugins skipped `dist` in both of its SKIP sets and **not** in
the `gen-manifests.config.json` the canonical actually reads — equal declarations, a divergent
verdict. A repo that adopts deletes its `check-skip-sets.py`; the platform guard supersedes it.

🚨 **The ordering.** Until every caller had adopted, a caller whose `validate-repos.py` had no `package_dirs` was NAMED
(`::warning::package enumeration NOT compared`) and not failed — reddening it first would red every
satellite's required `validate` context for a condition none of them can fix without their own PR,
the fleet-wide-red shape a dated guard already produced here. Everything else is red: a missing or
unloadable `validate-repos.py`, a `package_dirs` that raises or returns anything but a list, a
`main()` that does not enumerate *through* `package_dirs` (checked statically — a helper added beside
an untouched `root.iterdir()` walk would otherwise pass while the gate still disagreed), a missing
config, any disagreement.
The flip of the absent case to red is a change to the guard once every caller has adopted, never a
date. Canonical first, repos adopt, guard tightens when it can only pass. **It has now tightened.**
Every caller of the shared validate lane exposes `package_dirs` (FundReporting, Manufacturing,
Reinsurance, SocialMedia, Plugins, and Education last, in MeshWeaver.Education#391), so an absent
function is `::error::… exposes no package_dirs(root)`. A new node repo adopts it on day one.

Adoption is one commit per repo — add the config, drop the vendored copy, give `validate-repos.py`
its `package_dirs(root)`, retire `check-skip-sets.py`, and pass `centralized-gen-manifests: true` to
the lane.
Before merging one, prove it moves nothing:

```bash
MW_REPO_ROOT=$PWD python3 <platform>/.github/scripts/gen-manifests.py --check
MW_REPO_ROOT=$PWD python3 <platform>/.github/scripts/gen-manifests.py --check-versions
```

Both must be green **on the tree as committed** — the canonical has to reproduce every lock the
vendored copy wrote, or the swap republishes modules that did not change. Measured that way on
2026-09-07 across all six repos: identical verdicts everywhere, and Manufacturing gained the trunk
witness (`verified against their tags` → `verified against the published tags and the trunk`).

## Who writes the lock

A `manifest.lock` is DERIVED: its `files` map is a function of the package's tree, its
`moduleVersion` a hash of that map, its `version` a function of the hash and the last release.
Two places can write it, and a repo declares which one does in `gen-manifests.config.json`.

**`lockOwner: branch`** (the default, and the historical contract) — every commit carries locks that
describe its own tree. A pull request runs the generator and commits the output; `--check` reds a
stale lock; `main` re-derives the version in its `finalize-versions` step.

**`lockOwner: main`** — the lock is a MAIN artifact, and a pull request commits **no** lock change.

### Why `main` exists: a lock conflict cannot be prevented while branches write locks

A lock's trailer — `moduleVersion`, `sourceCommit`, `version` — changes on **every** content change to
its module, and its `files` lines are alphabetical neighbours (git conflicts on ADJACENT changed
lines, not only on the same line). So two pull requests that touch one module — or one `src/`
project riding into many bundles — always conflict on its lock, and each merge to `main` turns every
open pull request that touches the same module DIRTY. GitHub decides mergeability on its own
servers, where no custom merge driver runs, so a `.gitattributes merge=` driver cannot prevent the
state; it only helps whoever merges locally, after the fact. Measured on MeshWeaver.Plugins on
2026-09-27: of 21 open pull requests, 10 were conflicting, and every conflicting **non-draft** one
conflicted on generated `manifest.lock` files and nothing else (one merge, #2457, turned seven DIRTY
at once; #2448 went DIRTY four times in three hours). Each DIRTY cost a merge of `main` and a full
CI restart on shared runners.

The only state in which a merge on `main` cannot conflict another pull request over a lock is one in
which pull requests do not write locks. So:

| who | what | how |
|---|---|---|
| a pull request | commits NO lock change | `--check` reds a diff that touches any package's `manifest.lock`, naming the one-line fix (`git checkout <base> -- <locks>`) |
| every CI job that READS a lock | reads the lock THIS tree implies | the lanes run `.github/actions/materialize-locks` after the content checkout: `gen-manifests.py --materialize`, local and network-free, never committed; a byte no-op on a settled tree |
| `main` | the only writer of a committed lock | the caller's settle job opens or refreshes the reserved bot settlement PR; normal required checks validate the generated locks before they merge |
| a developer | nothing | the bare generator writes nothing on a main-owned repo (so the `post-merge` hook commits nothing); `--materialize` gives a local view that must not be committed |

`--materialize` derives the version from the **committed** lock alone — same patch when the
content hash still matches it, +1 when it moved, `.0` for a new series or a new module. That is
`derive_release` with its trunk witness already on disk: a main-owned tree's committed lock IS the
last settled claim it descends from. It reads **no tags**, and that is the point. Every job of one
run materializes independently and must arrive at the same bytes, and most of them check out with
no tags at all (`fetch-depth: 1`), so a derivation that read tags would name one bundle two ways
inside one run.

`--settle` derives with the verified remote (both witnesses, as ever) and **asserts** that its
numbers equal what `--materialize` gives whenever the trunk it derived against is the checkout
itself — the property that makes a bundle named at pull-request time the bundle `main` publishes.

🚨 **One disagreement is accepted, exactly: settled = one past the HIGHEST published tag of the
series, where that tag is at or above the materialized number and EVERY tag from the materialized
number up to it released OTHER content** (`settled_past_published`). The tags are the settle's witness, so where a tag holds the number the
lock implies, the settle moves one past it and `--materialize` cannot see why. Until that settle
merges, a bundle named with the taken number is one the publication decision withholds; once it
merges, the committed lock carries the settled number and both derivations agree again. The
measured shape: `Benchmarks/v1.2.0` was published before Benchmarks had any committed lock, its
content moved, `--materialize` named the moved tree 1.2.0, and `--settle` wrote 1.2.1 and then
refused its own claim (*"settled v1.2.1 but --materialize derives v1.2.0"*), so the settlement PR
could never go green (MeshWeaver.Plugins#5424). A first-claim tag whose package moved again is the
same shape (Hosting and Store on the same tree). On ONE line the gap is one; across delivery lines
it can be more (below). Anything else — past the top tag by more than one, short of it, past an
unpublished number, past a tag in that run for this very content — stays a refusal. Self-test:
`_self_test_published_before_first_lock`, with negative controls that disable the acceptance.

### Removing a package (MeshWeaver#9075)

A **package** is a top-level directory from `plugin_dirs()` that holds a package root,
`<Package>/index.json` — the same rule `mesh-floors.py` (`packages()`) applies. `plugin_dirs()` stays
the NAME enumeration the platform guard compares against `validate-repos.package_dirs`; every lock
the canonical writes, checks, settles or resolves is for a package (`packages()`).

A directory with no root that still holds this tooling's generated files — a `manifest.lock`, a
`mesh-floor.lock` — is what a removal leaves behind. Until #9075 nothing could clear it: `--check`
refused the pull request deleting the lock, and `--settle` treated the folder as a package and
re-locked it (version `1.0.0`, `files` = the witness, `moduleVersion` = the hash of nothing).
Now:

- **The removal pull request may delete the lock with the package.** `check_untouched` accepts the
  DELETION of `<Folder>/manifest.lock` when the tree has no `<Folder>/index.json`. It still refuses
  any change to the lock of a package that exists, and any rewrite of a leftover lock.
- **Main's settle deletes whatever is left.** `generate` (and so `--settle`) deletes every generated
  file in a rootless folder, and the folder if nothing else is in it. A folder that still holds
  other files is named in the log: it is not a package, and nothing hashes or versions it.
- **The settlement validator accepts that deletion.** A settle pull request may delete a generated
  file whose folder has no root at its head. Whether the deletion is right is decided by the
  content-equal comparison at the tip, as for every lock.

So removing a package is one pull request that deletes the folder, or deletes everything but the
generated files. The next settle on `main` finishes the job either way. In a repo with its own floor gate
(`mesh-floors.py check`), a pull request still may not delete a `mesh-floor.lock`. Leave it in place:
the settle deletes it.

### Several delivery lines in one repo (policy `major-lines-run-separately`)

A repo can carry more than one delivery line — MeshWeaver.Plugins builds the v4 line from `main` and
the v3 line from `main3`. Each line's branch owns that line's locks, and both lines share ONE tag
namespace and the registry's `{package}@{version}` key. Three rules follow, all in `gen-manifests.py`:

- **Each line settles on its own settle branch.** The default branch's settle pull request is
  `ci/settle-manifest-locks`; another line's is `ci/settle-manifest-locks-<line>`, opened INTO that
  line (`settlement_branch`). The settlement validator accepts exactly that pairing, so one line's
  settle can never be merged into the other line.
- **Each line derives against its own trunk.** The trunk is `MW_LOCK_TRUNK` when set (the settle
  writer sets it), else the pushed branch of a `push` run, else the base of the line's own settle
  pull request, else the remote's HEAD (`_trunk_branch`). Before this, every run derived against the
  remote's HEAD, so a `main3` settle read `main`'s committed locks — another series — and skipped the
  postcondition that compares the settle with `--materialize`.
- **Tags count from every line.** `released_versions` reads every tag of the series, minus only the
  tags reachable from the verified tip of the derived commit's OWN line and not from that commit
  (the #1426 rule, made same-line: "descends from the commit" alone would also hide a line forked at
  or after it). It used to read the tags REACHABLE from the trunk, which on two lines hides the other
  line's tags and hands their numbers out again.
- **A tree its line never touched keeps its number.** When the trunk's committed lock claims a
  number for this content and that number's tag released this content too, the tree is released as
  that number even though another line has tagged the series higher (`derive_release`). Measured on
  `main3`: Providers' lock and `Providers/v1.3.5` both record its content while `main` tagged v1.3.6
  and v1.3.7 for other content; "one past the top" would have handed the same tree v1.3.8.
- **A named trunk must exist.** A trunk named by `MW_LOCK_TRUNK`, the pushed branch or the settle
  PR's base that the remote does not carry is an error, never "nothing published yet". Measured on MeshWeaver.Plugins `main3` (MeshWeaver.Plugins#5638): after the fork,
  `main` cut `Hosting/v1.92.1`…`v1.92.10` and `AI/v1.52.1`…`v1.52.3` before bumping to `4.x`, and
  Manufacturing, Parties and SharePoint still sit in one series on both lines. So `main3`'s settle
  writes Hosting 1.92.11 and AI 1.52.4, past numbers `--materialize` would name from its pre-fork
  locks (1.92.0, 1.52.1) — the case the generalised `settled_past_published` accepts.

Self-test: `_self_test_two_lines` (tags across lines, the #1426 exclusion kept, each line's settle
branch accepted and the crossed pairs refused, the trunk per event), with negative controls.

What the other checks do on a main-owned tree:

- `--check` — every committed lock is **well-formed** (identity, schema, a `version`, and a
  `moduleVersion` that is the hash of its own `files` — a hand edit or a textual merge of two locks
  fails), no tree would materialize a version BELOW its committed one, and, on a pull request, the
  lock diff is EMPTY. The base is `MW_LOCK_BASE` when set, else the merge ref's first parent (what
  `actions/checkout` gives a `pull_request` run); a pull-request run whose base cannot be read is RED,
  never "no base".
- `--check-versions` — checks every module whose committed lock describes the tree, and NAMES the
  modules it could not check because `main` has not settled them yet (their lock claims no version
  for this tree). `--settle` refuses to finish while any module is unsettled, so the claim that is
  made is always checked.
- `--resolve` — resolves a lock conflict by ADOPTING the trunk's lock (every one of them), so the
  branch leaves the merge carrying no lock change and can never conflict on one again.

🚨 **A caller that declares `lockOwner: main` MUST settle FIRST and publish only what its own settle
claimed.** `--materialize` names a changed module `patch+1` over the committed lock, so two merges that
touch one module before settlement would otherwise claim the same number for different trees. The
first job of every `main` run therefore opens or refreshes one reserved bot PR from the generated
lock files; it never pushes to protected `main`. The validator grants this PR a narrow exception
only when its author, branch, same-repository origin, base branch, changed paths, and generated
contents all match. Every other PR that changes a lock stays red.

**The settlement is checked for CONTENT, not for its base** (policy
[`lock-settlement-content-equal`](../PolicyNotProse)). The validator does not require the PR's base
to be the current `main` tip. It reads the current verified tip, merges the PR onto it in a throwaway
worktree, runs `--settle` there, and accepts the PR only when every regenerated `manifest.lock` is
byte-identical to the one the PR carries. The verdict names the tip it regenerated against. Main
merges every few minutes, so the old rule ("the base must BE the tip") left a settlement refreshed
onto the tip stale again before its own check ran; MeshWeaver.Plugins#4685 was refreshed onto `main`
and `main` moved 15 seconds later. A lock is a function of the tree. A merge since then that touched
no package does not change any lock, and the settlement still holds. Three outcomes are red:

- **A lock would differ.** The verdict names each file and the entries that differ (for example
  `moduleVersion`, `version`, a `files.<path>` hash), with the PR's value beside the regenerated one.
  A new module whose lock neither `main` nor the PR carries counts as a differing lock. The
  comparison reads the MERGED tree, which is what lands, so a valid lock `main` already carries
  counts as carried.
- **The PR does not merge cleanly onto the tip.** The conflicted paths are named, and the next main
  run refreshes the branch.
- **Regeneration could not run** (no verified tip, the scratch worktree could not be made, or
  `--settle` failed or crashed). The verdict says *NOT MEASURED* and stays red. It never passes on no
  evidence.

The caller's checkout is never written. The scratch worktree is removed afterwards, whatever the
outcome. If locks need settlement, that main run reports that it does not own the settled
tree and publishes, seals, and tags nothing. After the bot PR passes the repository's ordinary
required checks and merges, the resulting `main` run sees the settled locks and publishes exactly
what `--settle` derives. MeshWeaver.Plugins' `settle-locks` job and its `own` output are the reference
shape.

**The floor stamp rides the settle** (policy [`floor-stamp-rides-the-settle`](../PolicyNotProse)). A
repo that stamps package floors — `content.minMeshVersion` plus a `<Package>/mesh-floor.lock` witness,
written by `main`'s run once it has compiled and tested the sources — lands that stamp IN the same bot
settlement PR rather than in a second one. The validator therefore also accepts, for an enumerated
package, its `mesh-floor.lock` and an `index.json` whose only change is `content.minMeshVersion` (an
added, deleted or otherwise edited `index.json` is still refused), and the locks must still be exactly
what `--settle` derives for the PR's tree, stamp included. Landing the stamp separately cost a whole
extra merge and main run per source change, because the stamp's own `index.json` edit unsettled the
lock beside it. A lock-only settlement is accepted exactly as before. MeshWeaver.Plugins'
`Hosting/PackageFloors.md` is the caller's manual.

🚨 **A run that withholds its publication must say so, or it becomes the next run's baseline.**
`node-repo-publication-base.py` narrows a push's selection to `git log <baseline>..HEAD`, where the
baseline is the newest *successful* main push. An unsettled merge's run is successful and publishes
nothing, so taken as the baseline it would narrow the settle merge's run to the lock-only diff and
none of the merge's modules would ever publish. Such a run uploads a marker artifact and the caller
passes `--withheld-marker <name>`; a marked run is walked past like a failed one, and the history
union from the older baseline carries its changes into the run that does publish.

🚨 **The SEAL is per package too.** A main run that withholds some packages still seals the rest:
it passes its `withheld` list to `node-repo-publish-bake.yml` as `withhold-packages`, every other
package is sealed at its commit, and each withheld package keeps its previously sealed build
(carried, verified, named in the publication's `sealed-packages.json`). A package is therefore never
sealed with an unsettled lock or an unstamped floor, and the seal no longer waits for a commit at
which nothing waits. See [Module Build Architecture](/Doc/Architecture/ModuleBuildArchitecture) →
"The seal never goes backwards" for the listing and the dependency-floor refusal.

🚨 **The merge commit on `main` carries the locks of the commit before it until the settlement PR
lands.** Everything in CI reads the materialized lock, so no bundle, seal or key sees the stale one;
what reads `main`'s committed tree directly — a GitSynced portal importing `main` unsealed — sees the
new content under the old lock until settlement and treats that module as unchanged until then
(`ModuleSyncDecision`). A failed settlement workflow is red on `main`, never silent.

## Request the min version, then wait until it is deployed (policy `request-min-version-wait-until-deployed`)

A floor says which platform a package needs. Main computes it once a green run has verified the
sources (*Who writes the lock*). That covers what a run has OBSERVED. It cannot cover a change that
needs a platform no run has built on yet. Such a change has to ASK for it, and the run has to wait for
that platform.

1. **The request is WRITTEN by the tool, in the same pull request** (owner, 2026-11-30: *"when new
   apis are used, it sets floor automatically"*). A change that uses core surface the platform its
   tree declares does not carry needs the floor that ships it raised: the package's `minMeshVersion`,
   or the repository's tree floor (MeshWeaver.Plugins `scripts/platform-floor.json`) for a `src/` host
   project, set to the lowest sealed core build from which every one carries the surface. Nobody types it. A pull
   request red on a missing type or member (`CS0117`, `CS1061`, `CS0246`, `CS0234`, `CS0103`,
   `CS1501`, `CS1739`) is checked against core's history; if core added that name after the commit the
   run built on, the job places it on that build and WRITES that floor onto the
   pull request's branch (MeshWeaver.Plugins `scripts/missing-core-surface.py`, job `Missing core
   surface → declare the floor`). Otherwise it is the diff's own error. The job writes nothing, and
   says why, when no sealed build can be named for the commit yet or the branch is a fork; a
   `Requires-platform:` line in the pull request body still requests it for that pull request only. A
   floor is only ever raised, by the tool or the stamp.
2. **A dependency floor is COMPUTED, never typed — in every node repository.** A `requires` entry's
   floor (`Crm@^4.3.0`, `Process@^4.19.0`) is written by the tool, never by the author:
   - a dependency in the SAME repository moved its MAJOR.MINOR and the dependent's code changed after
     it: the dependent requires at least that minor;
   - a change adds a public member to a same-repository package and uses it from a dependent: the
     package's minor is bumped as well;
   - a dependency in ANOTHER repository (a satellite's `Process` or `Publish`, which live in
     MeshWeaver.Plugins): the floor becomes the FIRST PUBLISHED release — the `<Package>/vX.Y.Z` tag in
     the repository that owns it — carrying every node type (`"nodeType": "Process/Book"`) and public
     C# name the change adds. A surface no published release carries yet is SAID on the run and left
     alone; it is derived once that release is tagged, so a cross-repository pair lands its upstream
     half first;
   - core surface — the package's `minMeshVersion`: a C# name the change adds that core declares
     public at the newest sealed set, and that appears nowhere in core's sources at the set the floor
     names, raises the floor to the lowest sealed set from which EVERY set declares it. A repository that compiles only
     against the newest set stays green without it (MeshWeaver.Reinsurance: Underwriting used
     `ChipBarTemplate` and later `[NodeTypeValidator]` with floors admitting sets that lacked them, and
     an older instance recorded `CS0103`). The sets are the core CD runs GitHub still
     lists that promoted one. A floor older than those is judged against the next readable set, and the run says so.
     **The first set declaring a name is not its floor.** A set's number is the CD run that built it,
     and a run that overlapped another can publish an older commit under the higher number: on
     2026-12-22 set 16524 carried a name that 16525 and 16527 lacked, and every set from 16532 on
     carries it (MeshWeaver.Plugins#8313). So each set is read at the commit its `promotion-record`
     names, never at the run's head, and while the newest set lacks the name nothing is written and the
     run says so. A run that promoted its set and then failed, was cancelled or timed out counts as well,
     below the floor, within the range read and as the newest set. It is the floor itself when its set is
     sealed: promote, verify and the platform bake succeeded, by the same test the platform resolver uses.
     A later job that failed does not change that.
     A record that has expired is refused, never read as "no set". A run still in flight is not seen.
     A name core already used as a word at the floor is never blamed. What only the compiler can
     attribute is left to the compile error.

   The derivation is `.github/scripts/derive-requires-floors.py` here, run by the reusable lane
   `.github/workflows/node-repo-derive-floors.yml` that every node repository calls on its pull
   requests (MeshWeaver.Plugins and each satellite keep only a thin caller). It writes the derived
   lines onto the pull request's branch with the meshweaver-cloud App token, so the next run starts on
   them. A floor typed by hand after a red gate is the defect this replaces (a satellite once typed
   `Process@^4.19.0` for a release that lived in another repository); a floor is only ever raised.
   The one pull request it never writes onto is the App's lock settlement (`ci/settle-manifest-locks`,
   or `ci/settle-manifest-locks-<line>`). That PR may carry only locks and floor stamps, so a stale
   floor main owes is written by the next ordinary pull request instead. Writing it onto the settle PR
   turned that PR red and held every unsettled package out of publication (MeshWeaver.Plugins#7622,
   2026-12-18).
   Locally: `python3 <core>/.github/scripts/derive-requires-floors.py --root . --base origin/main
   --upstream fleet --write` with `MW_UPSTREAM_TOKEN=$(gh auth token)`. MeshWeaver.Plugins'
   `Hosting/PackageFloors.md` → *Requires floors are derived* is that repository's manual.
3. **Wait until it is deployed.** A pull request builds on the set its build server RUNS. A
   requirement above that set builds nothing: the run reads `WAITING FOR PLATFORM` with a pending
   `Waiting for platform` status, and is re-run once a build server carrying the requirement is
   deployed. A set that is sealed but not deployed does not count. A wait unmet past its bound
   (12 hours) is reported on the pull request, naming the requirement and the deployed set.
4. **Tests run as the platform they were built against.** A test process reports the set its
   reference assemblies came from (`MESHWEAVER_PLATFORM_VERSION`), so `PlatformBuildInfo.RunningPlatformVersion`
   and every floor check in a test are real. A test that strips `minMeshVersion` from a fixture, or
   pins a `RunningPlatformVersionOverride` to a run-less version, to get past a floor tests nothing.

The mechanism, and the incidents behind it: MeshWeaver.Plugins `Hosting/PlatformResolution` →
*Waiting for platform* (`get Hosting/PlatformResolution`).

## Before you open the PR

On a main-owned repo, none of the generator steps below apply: commit no lock, and prove the diff
carries none with `MW_LOCK_BASE=origin/main python3 scripts/platform-script.py gen-manifests.py --check`
(the lock diff is taken against the merge base, so a branch that is merely behind is not charged
with the locks `main` settled since).

```bash
python3 scripts/platform-script.py gen-manifests.py         # after ANY change to a package folder
                                           # OR to a src/ project a package bundles — both move the lock
python3 scripts/platform-script.py gen-manifests.py --check # what CI runs on your branch
```

`platform-script.py` resolves the platform's copy at the sha this repo's lanes are pinned to, so a
local verdict is CI's verdict. A repo that has not adopted yet still runs `python3 scripts/gen-manifests.py`.

`--check` is a **PR** gate and is entirely local: it asserts your lock describes *your* tree.
`--check-versions` is **main-only** — a branch is never asked to win a race against the trunk.

**The question to ask before merging is not "is it green" but "will anyone receive it":**

1. Did I change a package's node content? → the hash moves and the patch is derived, but **you still
   run `gen-manifests.py` and commit its output**. "Derived, not hand-edited" does not mean
   "generated for you": CI regenerates-and-commits only on `main` (`finalize-versions`), and on a
   branch it merely runs `--check`, which reds `Validate node repos` naming every stale module.
2. Did I change only `src/` of a mixed package? → **the same applies** — editing `src/` alone moves
   the lock of every package that bundles that project, often a dozen at once. Run the generator,
   then confirm `manifest.lock` actually moved: if it did not, the change reaches nobody.
3. Is this a feature or a break? → bump the MINOR or the MAJOR in `index.json` by hand.
4. Am I tempted to edit the patch, or to re-cut an existing tag? → no.

## Related

[Modules](/Doc/Architecture/Modules) · [MeshNode Versioning](/Doc/Architecture/MeshNodeVersioning) ·
[Plugin Packaging](/Doc/Architecture/PluginPackaging) · [Deploying Plugin Changes](/Doc/Architecture/DeployingPluginChanges) ·
[Plugin Registry](/Doc/Architecture/PluginRegistry) · [Plugin Update on Green Build](/Doc/Architecture/PluginUpdateOnGreenBuild) ·
[Deploying Across Platform Versions](/Doc/Architecture/DeployingAcrossPlatformVersions)
