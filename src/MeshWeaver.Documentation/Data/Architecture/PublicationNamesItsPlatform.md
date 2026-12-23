---
Name: The Publication Names Its Platform
Category: Architecture
Description: A sealed upstream publication records the platform set it was baked on, and a satellite gate composes its host on exactly that set — one set identity for host and seed, so a reseal between the gate's preflight and its seed fetch can no longer decline every bundle.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2l9 5-9 5-9-5 9-5z"/><path d="M3 12l9 5 9-5"/><path d="M3 17l9 5 9-5"/></svg>
---

# The Publication Names Its Platform

Policy `publication-names-its-platform` ([Policy Not Prose](../PolicyNotProse)). Refs
MeshWeaver#7337.

## The defect

A satellite gate (`node-repo-gate.yml`, called by every repository that seeds an upstream with
`upstream-seed`) has two inputs:

1. the **platform set** its host is composed on — the caller's preflight resolution, passed in as
   digests, or the set the lane resolves itself when nothing is pinned;
2. the **seed** — the CURRENT sealed publication of each upstream for the framework identity
   (`prebuilt-bundles/<identity>/<source>/`, or the registry's
   `/api/plugins/bundles/prebuilt/<identity>/<source>`).

The identity is the compatibility key (`c<major>e<epoch>`, see
[Module Versioning](../ModuleVersioning)), one per epoch, so the publication under it is resealed
on whatever platform set the upstream last baked on, and every bundle carries that set as its
platform FLOOR (`producerPlatformVersion`). The two inputs were resolved **independently**. When the
upstream resealed on a newer set between the gate's preflight and the shard's seed fetch, every
bundle was declined — `its platform floor 3.1.11076 … is NEWER than the running platform 3.1.11069`
— and the gate failed `bake consumption` on bytes no diff touched. Measured on
MeshWeaver.Reinsurance PR #264, run 39025974143 (a "re-run failed jobs" that reused the first
attempt's pins); the same window exists on a first attempt, because publish-bake runs overlap.

## The rule

**The publication records the set it was sealed on, and the gate takes its platform from the
publication.** One set identity for host and seed, so there is nothing to race.

### The writer: `platform-set.json`

`publish-bake-bundles.sh` writes `platform-set.json` into the publication:

```json
{"identity":"c003e001","portalDigest":"sha256:…","set":"3.1.11076","testerDigest":"sha256:…"}
```

- `set` is the portal image's own `MESHWEAVER_PLATFORM_VERSION` — the value every bundle floor is
  checked against before anything is published (`assert-bake-floor.py`);
- `testerDigest` / `portalDigest` are the two images the bake composed, by digest;
- `identity` is the framework identity the bake was keyed to.

`node-repo-publish-bake.yml` passes the three values (`BAKE_PLATFORM_SET`, `BAKE_TESTER_REF`,
`BAKE_PORTAL_REF`). The record describes the bytes, so it is written only when bytes are: inside
the publication, before the sentinel, in the manifest and verified by the postcondition like every
other file, and uploaded before `architecture.txt` ([Sealed Publication Generations](../SealedPublicationGenerations)).
The sealed-skip leaves the incumbent's record in place, which is still the record of the
incumbent's bytes. A publication that writes NO record removes any record already in its directory
while that directory is unsealed, before its upload: the plan only adds and overwrites, so without
the removal a flat directory republished record-less would seal the previous bake's set over bytes
it does not describe, and consumers would compose on it instead of taking the no-record fallback. It is not a content marker for the convergence verdict: two bakes of one
commit on two platforms are two publications.

Bundles carried forward from an earlier publication (a narrowed bake, a withheld package) were
floored by the run that baked them, while the record names the set of the run that seals the whole
publication. So the floor gate runs a second time over the ASSEMBLED publication, after both carries
and before the publish: a bake frozen to an older set inside one compatibility epoch that would carry
a bundle floored above the set it records is refused rather than sealed, because its consumers would
decline that bundle. `assert-bake-floor.py --self-test` reads the lane and holds that order.

It is optional, and loudly so. A lane at a ref that predates it writes none and says so; a bake that
followed a TAG writes none and warns (a record naming a tag could compose another build); a partial
record is refused before anything is published. The OCI publication carries it as a sidecar
without a change ([Plugin Bundles in the Registry](../PluginBundlesInTheRegistry)), and the
registry's publication index serves it as `platform`.

### The reader: the gate composes on the publication's set

Each gate shard reads every upstream's record **before** it composes anything
(`publication-platform.py choose`, fetched at the lane's `scripts-ref`):

| the caller passed | the publication records | the shard composes on |
|---|---|---|
| no digests | set P | **P** |
| no digests + `platform-ceiling` C | P ≤ C | **P** |
| no digests + `platform-ceiling` C | P > C | **RED**, naming P and C — a pull request does not run on a set `main` has not passed, and composing on C would decline every bundle floored above it |
| pinned digests = P | set P | P |
| pinned set older than P | set P | **RED**, naming both — this is the declined case, named before anything is composed |
| pinned set newer than P | set P | the pin, with a warning naming both (transitional, below) |
| anything | no record | its own platform, with a warning that the race stays open for that publication |

Two upstreams sealed on different platforms are RED naming each: one host cannot be both.

**The address comes before the host.** The publication is found by framework identity, and the
host that would report it does not exist yet. The identity is the compatibility key, so it is
computed from the set name (the major) and core's declaration
`src/MeshWeaver.Compiler/platform-compatibility.json` (the current epoch, and each declared break's
`previousEpochCeiling` for the sets before it). The seed step then asserts that the composed host
resolves the same key; a disagreement is RED by name, never a seed read for another identity.
The declaration is read at core `main`, never at the lane's `scripts-ref`: it is append-only, so
the newest copy files every sealed set under the epoch it was built in, while an older copy would
file a set built after an epoch bump under the old epoch — the run would then address the old
epoch's publication and compose an old-epoch host that the identity assertion agrees with.

**A same-attempt shard keeps the bake's pair.** With more than one shard the run's prepared bake
decides the platform once and exports the pair it composed on; every shard of the same attempt
takes that pair and holds it like a pin (`choose --held-by`). A reseal after the bake therefore
never moves a shard's host (which would change the handoff key and make each shard compile
again): a publication the held pair cannot adopt is RED naming both.

**The lane's `platform-set` output is the set the run RESOLVED**, not the one a shard composed on;
each shard names the latter in its log and step summary.

**The seed re-checks.** When the seed step reads each publication (`publication-platform.py verify`,
on every read including a re-read after a reseal mid-fetch), the record must still name the host
the shard composed. A reseal on another set in the minutes between is RED naming both — a re-run
reads the publication that then applies — instead of a wall of declined bundles.

### What a caller passes

- **To take the publication's set:** no digests. On a pull request, `platform-ceiling:` the
  preflight's `set` (the set the repository's `main` has passed); on `main` nothing. With a ceiling
  the lane resolves exactly that set (the freeze path's selection), so even a publication without a
  record composes on the ceiling.
- **To pin:** digests and `platform-set` as before. A pin is checked against the record, never
  silently replaced.
- `platform-ceiling` beside pinned digests is refused: a pin and a ceiling are two answers to one
  question.

### Transitional: a pin newer than the publication

Every satellite that seeds an upstream pins its preflight's resolution today, and that set is almost
always newer than the set the upstream last baked on. Such a pin adopts every bundle (each floor is
at or below it), so it composes as pinned, with a warning naming both sets. It turns RED once those
callers pass no digests (and `platform-ceiling` on a pull request). A pin OLDER than the
publication's set is RED from the start: that is exactly the declined case.

### The publish-bake lane: a superseded upstream wake bakes nothing

`node-repo-publish-bake.yml` reads the same record on a `meshweaver-upstream-published` wake
(MeshWeaver#9246). The wake names the platform its upstream publication was sealed on, and the
lane composes its host on that image. The seed, however, is the upstream's live publication for
the framework identity, and one identity spans many platform patch builds.

Measured on 2026-11-18: four wakes from one upstream arrived together (4.0.13492 to 4.0.13523). The
oldest wake composed the 4.0.13523 publication on the 4.0.13492 image. The install refused a package
whose floor was 4.0.13502 (`PackagePlatformFloorException`), and every package that required it
failed after it. The three newer wakes baked green.

The job `wake-currency` (`.github/scripts/superseded-wake.py`) runs before `publish-bake`. It reads
each composed upstream's record at the identity the wake's version addresses:

- If a record is newer than the wake, the wake is superseded. `publish-bake` does not run, and a
  notice names both versions. The newer publication's own wake bakes the content.
- If every record is at or below the wake's version, the bake runs as before. An upstream with no
  publication, or with one sealed before records existed, counts as no newer publication.
- If the wake's version or a record's set cannot be read or ordered, the job is red.

The script, `publication-platform.py` and the declaration are read at core `main`, the vintage of
the lane file every caller floats on.

### The publish-bake lane: nothing is carried from a newer set

A narrowed bake rebuilds what changed and carries every other bundle from the live publication. A
carried bundle states the set it was baked on as its floor. When the live publication was sealed on a
NEWER set of the same major than this bake runs on, those floors are above the portal the new
publication names, and the floor gate refuses it. An unchanged package would never be rebuilt, so every
later run would fail the same way. `bake-scope.sh` therefore reads the live publication's
`platform-set.json` before it narrows, and answers *full bake* in that case, naming both sets. A
publication without the record, an older or equal set, and a run with nothing to build are unchanged.

## What this does not cover

- The CI platform volume (`/opt/platform`) keeps the newest sealed sets and each subscribed
  repository's main-passed set. A publication sealed on a set the volume no longer holds is RED on
  a volume runner ("moved PAST it") until the refresh also installs the sets the upstream
  publications name; a container-mode runner pulls it by digest.
- The module set the gate composes (`registry-modules`) is read from the same publication by
  identity; on the registry route it is not pinned to the generation the seed read.
- The ceiling a pull request reads (`main_passed_ceiling` in `resolve-platform.py`) is the set the
  caller's preflight RESOLVED on a passing `main` run. A `main` run that passes no digests gates on
  the publication's set, at or below that one; the ceiling stays the preflight's set, which every
  other suite of that run did pass, and the publication a later pull request composes on was
  sealed by its upstream's own gate on that set.

## Where it lives

| piece | file |
|---|---|
| the record's writer | `.github/scripts/publish-bake-bundles.sh` (THE PLATFORM RECORD) |
| the values the lane passes | `.github/workflows/node-repo-publish-bake.yml`, step `Publish bundles to every portal target` |
| the writer's cases | `.github/scripts/test-publish-bake-overlap.py` ("platform record") |
| the registry index field | MeshWeaver.Plugins `PluginBundleEndpoints.PrebuiltIndex` |
| the gate's decision and re-check | `.github/scripts/publication-platform.py`, `node-repo-gate.yml` step `publication-platform` and the seed step |
| the superseded-wake decision | `.github/scripts/superseded-wake.py`, `node-repo-publish-bake.yml` job `wake-currency` |

## A follower on an older patch serves a newer patch's bundle - measured, not compared

The floor a bundle carries is the build that PRODUCED it, not the oldest platform it runs on. A
follower rolled to a line's stable build (which lags the canary by the soak) therefore declined
every bundle the canary produced - `its platform floor 4.0.14117 … is NEWER than the running
platform 4.0.14099` - and served stale adopted builds for as long as it lagged (measured 2026-11-25).

Within ONE compatibility key (same major, same epoch: the platform's backwards-compatibility
promise) the version comparison no longer decides alone. `PrebuiltAdoptionPolicy.Decide` adopts a
newer-patch bundle PENDING the member-level link check (`ModuleLinkOptions.WithMembers`: every type
and every member the bytes call, by name and signature, resolved against the running process). The
record is then stamped with the RUNNING build, because the bytes were verified to bind here.

- Bytes that call a member the running platform lacks are declined by the measurement, the member
  is named in the reason, and the sweep compiles instead (a require-prebuilt mesh refuses loudly).
- A different key, a ceiling breach and `Modules:VersionStrictness=Exact` still decline on the
  comparison.
- Proven in `test/MeshWeaver.Updates.Test/NewerPatchBundleAdoptionTest.cs`.
- The same rule covers the other two floor sites: install time (`PluginBundleClient.ShippedBuildsOf`
  measures each payload and ships those that link) and the sealed-publication ladder
  (`SealedPublicationIndex.ApplyLadder` no longer holds a newer-patch publication unless called with
  `exact: true`; the per-bundle adoption measures it). Install time has no strictness setting, so it
  always measures.
