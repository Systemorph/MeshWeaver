---
nodeType: Markdown
name: Bundle Delivery Stages
category: Architecture
description: The four independent stages between a merge and a portal serving prebuilt bytes — write, compose, select, deliver — which defect lives at each, and why one symptom (a portal compiling what the registry should have served) has four separate causes that must not be triaged as one.
icon: /static/NodeTypeIcons/box.svg
---

# Bundle Delivery Stages

A portal that compiles a NodeType locally, when a bundle for it exists somewhere, produces **one
symptom with four unrelated causes**. Between 2026-09-06 and 2026-09-09 that symptom was filed four
times — #3461, #3732, #3768, #3583 (+ #3845) — and every thread then re-derived the same shared
vocabulary before discovering it was about a different stage. This page is the map that makes that
unnecessary.

> 🚨 **They are not duplicates and must not be collapsed.** They are four consecutive stages of one
> pipeline. A fix at one stage cannot close a defect at another, and — measured repeatedly — a
> *reading* taken at one stage was routinely attributed to another. That misattribution is the
> expensive part: #3583's 2026-09-11 re-measurement cited `bundle_adoption 0 of 25
> FrameworkDeclined` as proof its own requirement was unmet, when that reading was stage 3's defect
> and was fixed by #4002 **twenty-nine minutes later** (comment 06:44Z, merge 07:13:45Z).

## The pipeline

```
 merge ──▶ ① WRITE ──────▶ ② COMPOSE ─────▶ ③ SELECT ───────▶ ④ DELIVER ──▶ portal serves
           who may mutate   what goes into   which publication  do source and
           a prefix         a publication    is served to whom  bytes arrive in order
```

| stage | the question | the defect | issue |
|---|---|---|---|
| ① **Write** | may two publishers mutate one prefix at once? | two lanes write `prebuilt-bundles/<identity>/plugins` and an overlap seals a mix | [#3461](https://github.com/Systemorph/MeshWeaver/issues/3461) |
| ② **Compose** | what does a publication *contain*? | a downstream republishes its upstream's modules, and ships siblings the image already has | [#3732](https://github.com/Systemorph/MeshWeaver/issues/3732) |
| ③ **Select** | which publication answers *this* caller? | the registry answered with its OWN identity, not the caller's | [#3768](https://github.com/Systemorph/MeshWeaver/issues/3768) — **fixed** |
| ④ **Deliver** | do source and bytes arrive in order? | sources track HEAD; bundles are baked once per identity, so source runs ahead of bytes | [#3583](https://github.com/Systemorph/MeshWeaver/issues/3583) → [#3845](https://github.com/Systemorph/MeshWeaver/issues/3845) |

Each stage has its own instrument, and reading the wrong one is how the attributions went wrong:

| stage | the instrument that answers for it |
|---|---|
| ① | the publish lane's own `verify_publication` postcondition, and a MIX refusal in the job log |
| ② | the `ext-modules` composition assertion (#3905) — *and its printed denominator* |
| ③ | `/health` → `bundle_adoption`, the `FrameworkDeclined` kind specifically |
| ④ | `BuildProvenance.StaleAdopted` on the NodeType record; the CI gate *"every upstream must be published for that identity"* |

## Why the identity is what couples them

Every stage is keyed on the **framework identity** — SHA-256 over the sorted
`(name, reference-assembly hash)` pairs of the platform image's `ContentSurfaceAssemblies`. It is a
function of the **image**, and it carries no content commit. Two consequences drive all four
defects:

1. **It moves with nearly every platform build.** Measured 2026-09-11/12 (see below): **18 distinct
   identities in 24 hours**.
2. **It is the directory name.** `<root>/<identity>/<source>/…` — so a consumer on a new identity is
   not "slightly behind", it is looking in a directory nobody has written.

That is the shared vocabulary. It is *not* a shared defect.

## Stage ③ is fixed — and this is the clean, closed case

The registry stamped the bundle index with `FrameworkMvid = FrameworkMvid` — its **own** identity —
and `PluginBundleClient.Adopt` compared it once and declined the whole index before requesting any
package. A consumer one image ahead of its registry therefore adopted nothing, however well the
bundles for its identity had been sealed.

#4002 made the consumer state its lane on the index request and the registry answer for that lane
when it holds a sealed publication for it (its own identity otherwise, so a genuine bake gap still
reads as a bake gap). `src/MeshWeaver.PluginCatalog/PluginBundleClient.cs` now sends
`?identity=…&arch=…` on the fetch.

**Measured on the control instance:**

| | 2026-09-11 06:11Z (before) | 2026-09-12 08:0xZ (after) |
|---|---|---|
| adoption attempts | 25 | 25 |
| assemblies adopted | **0** | **25** |
| `FrameworkDeclined` | **25** | **0** |

Both replicas agree. `FrameworkDeclined` is absent from the payload entirely.

### The follow-on: an empty bundle is not a miss

With the identity gate no longer masking it, a second reading surfaced — 13 of those 25 attempts
reported `NoAssemblies`, rendered as *"content the registry was meant to serve is compiled here
instead"*. Every one of the thirteen (`AI`, `Anthropic`, `AppleIntelligence`, `Maps`, `AzureBlob`,
`AzureFoundry`, `Chat`, `Mcp`, `Notifications`, `OpenAI`, …) is a **module package**: it declares no
NodeTypes at all, its module lands correctly through the separate `ModuleLandingService` path, and
nothing whatever is compiled in its place.

🚨 **"This package has no NodeTypes" and "this package's NodeTypes failed to arrive" are different
sentences** — the exact conflation `BundleAdoptionKind` was split up to prevent, reappearing one
value further along. `BundleAdoptionKind.NothingToAdopt` now separates them, and
`BundleOffering.ClassifyEmpty` decides from a **positive declaration** in the manifest (the package
says it ships a module, or content) and never from the absence of assemblies — so a producer that
ships a genuinely empty archive stays `NoAssemblies`, and stays loud.

Two consequences beyond the wording:

- `bundle_adoption` no longer reads **Degraded for ever** on a portal with nothing wrong with it.
  The health check consumes `ledger.Misses` directly, so the flip needs no change in the host.
- On a `Modules:RequirePrebuilt` mesh, a module-only package previously threw
  `PrebuiltRequiredException` and **failed the install of a correctly delivered package**. That flag
  forbids a silent fallback to compiling; a package that compiles nothing has no fallback to forbid.

The ledger's sentence keeps the denominator visible — `… no misses (13 carried no NodeTypes to
adopt)` — because *"25 attempts, 25 adopted, no misses"* would invite the reader to conclude 25
packages were served.

### Content-only packages declare it (#7181)

A **content-only** package — an `index.json` plus harness, plan or documentation files, no NodeType
source and no runtime module — declared neither of the two things above. A registry bundle
deliberately carries no node content (the installer already wrote it), so its manifest had no
`content` list, no `module` section and no `misses`: exactly the empty archive of a producer defect.
Measured 2026-10-26 on `/health` of two portals: `Antigravity`, `Cursor`, `Grok`, `OpenCode` and
`LearningRoadmap` each read `NoAssemblies (the bundle carried no assemblies)`.

The registry now **states** it: `contentOnly: true` in the bundle manifest
(`BundleReader.Manifest.ContentOnly`), written only when it read the package's tree, found its root
and no NodeType in it, and the package declares no module. `BundleReader.DeclaresNothingToAdopt`
accepts that statement as a third positive declaration. It never outranks a producer miss or a
declared assembly that did not arrive, and a consumer never infers it from an empty archive.

The other half of the same finding: a package that **has** NodeTypes but whose registry could serve
none of them (a NodeType never compiled there, bytes the store no longer holds) also arrived empty
and unexplained. The registry now records each such type as a miss, and the consumer's
`NoAssemblies` outcome carries the reasons the producer stated (`BundleOffering.StatedReasons`). Before
this change it carried only the module misses.

## Stage ④ is the one that costs CI today

**Measured 2026-09-11T08:20Z → 2026-09-12T07:51Z on `Systemorph/MeshWeaver.Reinsurance`, counted by
JOB, zero API errors, every run in the window accounted for:**

```
91 "Reinsurance Plugins CI" runs   →  45 success, 13 cancelled, 33 failure
33 failed jobs, classified by failed STEP:
   23  Gate: every upstream must be published for that identity
   10  Bake (compiler --output), then gate a mesh against it (--seed)
```

The 23 are stage ④ in CI rather than on a portal:

```
release availability: 1 of 2 source(s) are not available for framework identity sf0f9ef77…
  • crm — no sealed publication under prebuilt-bundles/sf0f9ef77…/crm
```

- `crm` missing in **23 of 23**; `plugins` in 13 of 23.
- **18 distinct framework identities** across the 23 — each wake asks about a new one.
- All 23 were `repository_dispatch`, i.e. the `meshweaver-upstream-published` wake.

The gate is correct and its message is accurate (*"This is a WAIT on the upstream, not a defect in
this repository"*). What the number shows is the **shape**: nothing bakes for the identities that
are live, so a consumer that resolves a new identity finds an empty directory, and the wake that is
supposed to rescue it arrives for a *different* identity than the next one it will resolve.

The 10 remaining failures are Reinsurance content-gate failures (7 `render:`, 3 `tests:`, all on
`Ifrs17/*`) and belong to none of these five issues.

### Stage ④ on a portal: a bake that lands after its source (2026-10-18)

The order "source first, bytes later" is a hold, never a failure. The type keeps serving its last
build (`BuildProvenance.StaleAdopted`, with the reason in `deliveryHoldReason`) until a bundle for
the current source arrives. The defect was that, on a registry-fed portal, **nothing ever asked
again**. Measured on an enterprise client's test instance: a Reinsurance source landed at 06:56Z,
its bake `plugins/reinsurance:c003e001` was published at 07:43Z, and the type was still held when
the pod was replaced an hour later. Four things combined:

- The hold lifts only on a source change or on a release request "after the rebake", and no
  component issued that request.
- The registry reconcile's content lane compares `ModuleVersion`, a hash over the source. A rebake
  does not move it, so every pass read the package as up to date.
- The module lane visits only packages that declare a compiled module.
- The published root is the snapshot `bundle-fetch` pulled when the pod started.
  `PublicationSealArrivalService` listens for `Hosting/PlatformBuilds/*` announcements, which only
  the fleet's own instances receive, and it reconciles git-synced partitions only.

**The repair is the reconcile's held-NodeType lane** (`HeldNodeTypeBundleRetry`, run by
`RegistryUpdateReconciler.ReconcileFromFeed` after the module lane, and by a module-published
broadcast's drain for the announced package after `ReconcileModule`, which skips a package with no
compiled module). On every pass (boot, a broadcast, a safety-net tick) it reads `bake-report`'s live census
(`NodeTypeLiveRecordCensus.AwaitingBundle`, the records with a `deliveryHoldReason`). It asks the
registry's bundle index about those types' packages, and it calls `PluginBundleClient.Adopt` for
each package whose advertised bundle this process has not tried yet. The bundle is identified by
its digest-addressed artifact, or by version and URL. The adoption runs the install's own
per-assembly gates. Bytes that still disagree with the source are declined by name and the hold
stands. Bytes that match are adopted and the hold lifts, with no new pod and no compile. An
unchanged index costs no download, and a mesh with nothing held does not read the index at all.

Five properties keep the lane honest:

- It adopts only for a package this mesh has INSTALLED (its `Plugins/{package}` record). A held
  NodeType in a partition that merely shares an advertised package's id never makes the lane adopt
  that package.
- It plans from the SAME index snapshot its adoption reads (the client's pass index), so a
  rebake landing between lanes is never recorded as tried while the older bundle was downloaded.
- A bundle counts as tried only once it was INSPECTED (its bytes arrived and were judged). A
  failed or stalled transfer, a 404 for advertised bytes and a failed store write are not recorded,
  so the next pass asks again.
- Each adoption is bounded by the module lane's per-package budget, so one stalled package cannot
  stop the reconciler's single lane.
- It runs as System, like every other adoption, because the record stamp that lifts a hold is a
  write.

Pinned by `HeldNodeTypeBundleRetryTest` and
`RegistryUpdateReconcilerTest.ABroadcastForAModulelessPackage_RetriesItsHeldNodeTypes`.

**A type parked with nothing to serve waits in the same lane** (2026-12-27, #10356). A type is held only
while it still has a build to serve. Without one, for example when it never ran on this framework identity,
the gate parks it at `Error`. That park carried no `deliveryHoldReason`, so the lane did not see it, and the
error page stayed after the bundle had arrived: until a source change, a release request or a restart. A park
that a bundle can end now writes its reason there too, so the next pass that finds the bundle adopts it. The
process's own park entry goes when the type's owner sees the record `Ok` with a usable build, also when
another replica ran the adoption. A refusal by a closed type set or a retired package writes no such reason: no
bundle ends it. Pinned by `AParkedTypeIsServedWhenItsBundleLandsTest`.

**A miss another replica resolved is asked about once more** (2026-12-26, #9874). The NodeType
records are shared by every replica, but `bundle_adoption` reports a ledger that belongs to one
process. When one replica adopts a bundle, the hold lifts for all of them, so the others had no held
type left to retry for and kept naming their old miss until they restarted. Each pass therefore also
looks at the packages this process adopted only in part, or whose bytes never arrived here (a failed
download or a 404 at boot, #10306). If all NodeType records of such a package are
settled (`NodeTypeLiveRecordCensus.SettledPartitions`: none held, none keyed to another framework,
none untyped), it runs the same adoption once more. For a build the records already name, the adoption
answers "already served" and writes nothing, and the miss is replaced. A type the bundle really does
not cover stays a miss.

The retry is bounded to one per state of the package's records: it runs again only when one of them
names another build, or when the transfer failed (one request per pass, no further database read). The decision reads only the census and the ledger,
both in memory, so a pass with nothing due reads neither the database nor the index. Pinned by
`AMissAnotherReplicaResolvedTest`.

A package without any NodeType, such as one that ships only guides and skills, has no record that could
settle (2026-12-30, #9874). It was therefore never asked about again, and one failed download at boot kept
`bundle_adoption` degraded until the process restarted. `NodeTypeLiveRecordCensus.SettledStampOf` now tells
"no record" from "a record still unsettled", and the first counts as settled. Pinned by
`AMissAnotherReplicaResolvedTest.APackageWithoutNodeTypes_IsAskedAgain_AfterAFailedDownload`.

**A package the index did not offer is held against the index again** (2026-12-28, #9874). `NotAdvertised`
and `FrameworkDeclined` are answers about the REGISTRY, not about the package: they change when the registry
is rolled or publishes. A consumer that booted before its registry was rolled kept the miss until its own
restart, although the registry listed the package by then. Each pass now looks for such a package (settled
records, as above) in the index and adopts it as soon as the index offers it. Until then it stays a miss,
nothing is downloaded, and nothing is recorded, so the next pass looks again. Pinned by
`AMissAnotherReplicaResolvedTest.APackageTheIndexDidNotOffer_IsAdopted_OnceItDoes`.

**A held type asks for the SEALED bake first** (2026-11-30). On the registry's own framework
identity, the ordinary bundle route serves the registry's OWN build of each NodeType: no source
fingerprint, labelled with the module version the registry built it at. A `StaleAdopted` hold lifts
only on a bundle whose fingerprint equals the live source (`PrebuiltAssemblySeeder.HeldBuildOutranks`),
so that route can never lift it. Measured on the build instance, which shares the registry's
identity: ten `Hosting/*` types were offered fingerprint-less 4.5.59 / 4.5.61 builds and refused
them 908 times in 24 h, while the bake sealed for that identity was on the registry's share. The lane
therefore adopts through `PluginBundleClient.AdoptSealed`, the registry's sealed download
(`GET /api/plugins/bundles/sealed/{plugin}/{version}`, served by MeshWeaver.Plugins'
`PluginBundleEndpoints`), and takes the ordinary route only when that answers 404 — nothing sealed
lists the package, or the registry predates the route. A sealed bake whose fingerprint still
disagrees is refused by name and the hold stands. Pinned by `AHeldTypeAsksForTheSealedBundleTest`.

**The refusal is said once.** The same bytes re-offered to the same hold are not a new fact: the
seeder's `REFUSED` line is written at Information once per (NodeType, held MVID, offered MVID) on a
process (`NodeTypeAdoptionRefusalLog.FirstHeldBuildRefusal`) and at Debug after that. New bytes on
either side are reported again. Pinned by `AHeldBuildRefusalIsSaidOnceTest`.

## Stage ② — what the guard sees, and what it does not

> **2026-09-13 — defect 1 fixed at the lane.** The `ext-modules` step of `node-repo-publish-bake.yml`
> keeps this repository's own module bundles and the ones composed from an upstream's seal in two
> directories; both are composed into the compile surface and both take part in the one-build
> verdict, but only the own ones are staged for `modules/_index`. A satellite that owns no module
> seals an EMPTY index, which `publish-bake-bundles.sh` accepts only when the workflow exports
> `SEAL_MODULES_OWN=0` (a workflow that exports nothing is still the pre-#2707 skew, refused).
> Replayed on Crm's and Education's 2026-09-12 composition (four upstream packages, no own module):
> before, `sealing MeshWeaver.AI as module package 'AI'` ×4 and a four-entry index; after, four
> `composed only: … NOT in this publication's seal` lines and `sealed set: 0 own module bundle(s)
> …; 4 upstream cop(y/ies) … NOT sealed`. Core's `plugins-bake` (four own artifacts, no upstream)
> is unchanged: `sealed set: 4 own …; 0 upstream`. The guard's denominator is still the COMPOSED
> set (4 on those repositories) — the population the bake loads — and pointing it at a
> publication's ~40 module bundles remains the module-pack lane's change.


🚨 **#3905's assertion was green in all 10 of those bake jobs — over a denominator of 4:**

```
module set: 4 MeshWeaver.* assembly file(s) across 4 bundle(s), 4 distinct name(s),
            0 carried by more than one bundle, 0 carried at more than one BUILD
```

The 15-copies / 3-builds population #3732 measured lived across a publication's ~40 *module*
bundles, which the `ext-modules` composition step does not see. **The guard is real and prints its
denominator honestly; it is not yet pointed at the population that had the defect.** Reading its
green as "stage ② is clear" is the denominator error this fleet keeps making.

🚨 **The log trap that makes this worse:** in a GitHub Actions log the `echo "module set: $COPIES …"`
line (the script text) appears *before* the executed output line carrying the numbers. Grepping for
the words alone matches the echo and reports the assertion as present — or as failing — in runs
where it never ran. Match on the digits.

## Stage ① — the claim that changed

#3461 was filed as *"an overlap seals a mix **no reader can detect**"*. That is no longer true of the
whole window. `publish_one_target` now runs `verify_publication` between the last content upload and
the seal: every uploaded file is stamped with a per-run `publication` token, all stamps are re-read,
and a set carrying another run's token is **refused, with the foreign seal removed**.

What remains is a genuine residual, and the script states it against itself:

> the interval between the last verification read and the `_complete` upload. A publisher that
> overwrites a file inside that one-upload window still lands under this run's seal.

Two further corrections that the thread has outgrown, both worth recording because each was acted
on as if true:

- **"One owner per prefix" would not have helped.** Three independent measurements (09-06, 09-08,
  09-10) found **zero cross-lane contention**; all 4 observed concurrent publications on one prefix
  were **same-lane**. The premise that both lanes address one directory is confirmed (7 of 19
  prefixes, with different source commits) — but the race that actually happens is in-place mutation
  by *either* lane, which only the generation layout removes.
- **The retention sweep is NOT dead.** `AddPrebuiltBundleRetention` was reported as having zero
  callers; it is registered at `memex/Memex.Portal.Shared/MemexConfiguration.cs`. The search covered
  `src/` and `test/` and this repository ships code from **three** roots. (#3963, closed.)

The landing-order defect recorded on that thread — a later-finishing publication with *older* content
displacing a newer landed module — was fixed by #3996: `ModuleLandingService` compares versions
before moving the head, and `ModuleUpdateDecision` answers `SkipOlder`.

## Re-adjudicated 2026-09-13, after the daily-wave refactor

The five issues were re-read against `main` (`cdb2878bb`) the day after the satellites moved to the
daily wave (Plugins#1707/#1709, core #4085). What each stage looked like that morning, with the
instrument and its denominator:

| stage | reading, 2026-09-13 | verdict |
|---|---|---|
| ① write (#3461) | `verify_publication` read over every `plugins` publish job of both lanes, 2026-09-12T08:00Z → 09-13T08:00Z, by job: core `plugins-bake` **25** executed (23 sealed, 2 converged-skip), Plugins `publish-bake` **10** (8 sealed, 1 converged-skip, 1 *"a later run sealed first — not sealing backwards"* skip). **62 of 62** target verifications read `N/N file(s) hold this run's bytes … 0 byte-identical from another`; **0** MIX refusals, 0 superseded, 0 verify-incomplete. 20 distinct identities; **6 written by both lanes, all 6 with different Plugins commits**, hours apart — the routine same-prefix/different-content case, with no overlap in the window. Phase 4 was unreachable from every producer at the time of that reading: `publish-bake-bundles.sh:203` and `node-repo-publish-bake.yml:335` defaulted `flat`, and none of the seven callers (core, Plugins, five satellites) passed `publication-layout`. 🚨 **Both halves of that have since moved**: core's `plugins-bake` passes `publication-layout: generation` (#4269, with the pointer-ordering defect its review found fixed in #4273), and on 2026-09-14 the LANE'S DEFAULT moved to `generation`, which is what flips the five single-producer prefixes — none of the six node repos passes the input, and all six float at `@main` with `scripts-ref: main`. The script's own `BAKE_PUBLICATION_LAYOUT` fallback stays `flat` and is the direct-invocation default only. 🚨 Two things the same logs showed: the never-seal-backwards guard was a **no-op in the core lane** — 5 of 25 core re-seals logged `the compare API refused to order …: gh: Not Found (HTTP 404)` → `republishing as before`, because the publish step compared with core's own `github.token`, which cannot read the private Plugins repo (fixed the same day: the step now uses the content repository's App token, the checkout's own expression); and the two lanes seal **different module sets** for one identity by construction (core 4 modules / 45 files, Plugins 5 / 46 with `defaultviews`), so "same content" across lanes is never byte-identical. | open — **phase 4 landed 2026-09-14** (core's `plugins-bake` in #4269/#4273, then the lane default for all six prefixes); **phase 5 open**, and it is the one that stops the reds |
| ② compose (#3732) | `/health` ×10 per portal: `pending_module_activation` absent on all **5** distinct replica payloads (3 public-instance + 2 control-instance) — half 1 met for the second day; `content-types` Degraded on all 5 with **different** sets per replica (`SocialMedia/Post ×31` dark on public-instance replicas A and B, fine on C), while the node record reads `AdoptedVerified`, one MVID, fingerprints equal — the per-record/per-replica gap #4071 names. The guard's denominator is still **4** (`node-repo-publish-bake.yml`, the composed set). 🚨 The thread's "defect 1 is #3760" was wrong: #3760 (merged 2026-09-12T18:11Z) publishes to `cr.meshweaver.cloud`; composition is decided in the lane's `ext-modules` step and its seal staging — **fixed the same day by #4172**, which stages only the repository's OWN bundles (see *Stage ② — what the guard sees* above, and [CI Content Bake](../CiContentBake) → *The publication is the unit of consistency*). | open — guard population and half 2; defect 1 landed in #4172 |
| ③ select (#3768) | `bundle_adoption` on the control instance, both replicas: 24–26 attempts, 21–25 adopted (13 carried no NodeTypes), **1 miss** `LearningRoadmap: NoAssemblies` — a producer-side empty archive, correctly loud; `FrameworkDeclined` absent. | closed, stays closed |
| ④ deliver (#3583 → #3845) | The wave removed neither half. The **report** moved: core CD's per-build `plugins` registration wakes every satellite via `meshweaver-upstream-published` (Crm 23 / SocialMedia 24 / Manufacturing 23 runs in 19 h; Education 42 `framework-released` on top, Education#320 unmerged; Reinsurance 0) — [The Release Wave](../TheReleaseWave) → *After phase 1*. The **condition** became total: since #3760 (18:11Z) every satellite publish-bake fails at the lane's preflight on the unprovisioned publisher password — **66 of 66** jobs, the five daily runs included (#4142) — so no satellite has sealed anything for any identity since. #3845's five holes all hold (`SealedSyncGate.cs:56-57`, `ModuleDiscoveryService.cs:694`, `GitHubActionArea.cs:86`, `GitHubSyncSettingsTab.cs:407`, #4063). | both open — the bake-side decision (identity churn options) is still Roland's |

Two neighbours were adjudicated in the same pass and are recorded where they belong: #3878 (the
whole-run registry hand-over) is **closed** — it landed, was verified three times in production, and
was reversed nine hours later by the per-module-deploy directive
([Module Publication Gate](../ModulePublicationGate) carries the dated supersession); #3842 /
Plugins#1565 (no platform pins) are **delivered** — zero pin literals and zero sha-pinned lane refs on
all six repositories' `main`, with the resolver-copy drift (seven copies, six sizes) as the one
residual, on [The Release Wave](../TheReleaseWave).

## How to triage the next one

1. **Name the stage before naming the issue.** The four instruments above answer different
   questions; a reading from one is not evidence about another.
2. **Quote the denominator with every zero.** A green guard over 4 names and a green guard over 40
   are different claims. `search` is RLS-filtered and `/health` is per-replica — say which replica,
   and how many distinct payloads you saw.
3. **Count CI by job, not by run.** One run carries several jobs and a re-run hides executions.
4. **Read the executed line, not the script echo.**

## Reading

- [Sealed Publication Reads](../SealedPublicationReads) — stage ① and ③, the read answers and the seal
- [Sealed Publication Generations](../SealedPublicationGenerations) — the layout that removes stage ①'s residual
- [CI Content Bake](../CiContentBake) — what produces a publication; §"an identity nobody baked"
- [Module Adoption Policy](../ModuleAdoptionPolicy) — stage ④ on a live portal
- [Module Owned Siblings Ride](../ModuleOwnedSiblingsRide) — stage ②, one name one build
- [Rolling Update Build Tolerance](../RollingUpdateBuildTolerance) — one identity per NodeType record (#4071)
- [Publication Seal Starvation](../PublicationSealStarvation) — when stage ④'s gate never releases (#4063)
