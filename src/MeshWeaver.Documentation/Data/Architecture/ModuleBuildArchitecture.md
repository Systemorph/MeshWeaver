---
nodeType: Markdown
name: Module Build Architecture
category: Architecture
description: THE unified build process — every repo, one shape. The platform image is the compiler and the reference set, everything shared is staged once per run, one Roslyn workspace builds the graph fail-fast, outputs are content-addressed in blob storage so unchanged means no compile, and every gate compiles against implementation frameworks.
icon: /static/NodeTypeIcons/code.svg
---

# Module Build Architecture

**This is THE build process, unified across every repo** (maintainer directives, 2026-08-31 →
2026-09-01: *"we want the memex to take care of the build"*, *"update once at beginning for
everyone"*, *"create one roslyn workspace, all plugins to be rebuilt plus dependencies"*,
*"maybe put in blob storage for build"*, *"unify buildprocess"*). The platform repo carries the
mechanics — the reusable lanes, the builder, this page; a consuming repo carries ONLY policy
(which modules, which pins). A repo whose CI deviates from this page is behind, not different.
Never hand-roll a repo's build.

## The pipeline, end to end

```
select ─┬─► prepare (ONCE) ──► build (ONE workspace) ──► pack ─┬─► verify
        │                                                      │
        └─► tests  (a lane of its own — publish: false) ────────┘
             …or INLINE inside pack, before the hand-over, when the call publishes
```

1. **select** — which bundles this diff can reach. The selector can say "these" or
   "everything", never "skip"; a workflow/pin change legitimately selects everything, because
   the compiler itself changed. A `src/` change is bounded by the **compile tree**, not treated
   as "everything". A `main` push builds the **dependency network** changed since the last
   successful run and is never cancelled — see *Per-module deploy* below; a repo that has not
   adopted it cancels a superseded `main` run by construction (*Superseded runs on `main`*).
2. **prepare, once per run** — everything every job consumes identically is staged here, never
   per module: the platform image as a per-digest zstd tarball in the **actions cache (GitHub's
   blob storage, colocated with the runners)**, the tester-app and platform-refs extractions,
   the module-pack tool. On a warm digest the run touches **no registry at all** — measured
   live: `platform image: cache HIT — docker load, no ACR`. A cache miss falls back to pulling
   the same digest-pinned bytes, loudly: a perf fallback, never a verification fallback.
3. **build — one Roslyn workspace.** The builder compiles the selected modules **plus their
   in-repo dependencies as one graph**: every project shares the same
   `PortableExecutableReference` per path (each assembly read from the filesystem once), one
   body pass like csc (parse+declaration diagnostics up front, body diagnostics from the single
   `Emit`), **fail-fast** (the first red blocks every not-yet-started node by name — a sweep
   that must enumerate every verdict opts out of fail-fast instead).
4. **pack fans out from the build's outputs** — it consumes, it never recompiles.
5. **tests — beside the chain, or inline, and `publish` decides which.** See below.
6. **verify** — unconditionally pairs the selection against the receipts; a skipped pack with a
   non-zero selection is RED, and so is a delegated suite that produced no test receipt.

> 📅 **2026-09-12 — where the heavy legs run (`runner`).** `node-repo-module-pack.yml` and
> `node-repo-gate.yml` both take an optional `runner` input (default `ubuntu-latest`, so every
> current caller is unchanged). In the module-pack lane **`pack` and `tests` honour it**;
> `select`, `prepare`, `build-workspace` and `verify` stay on `ubuntu-latest` whatever it says,
> because the middle two `docker pull/save/load/run` the platform and tester images. The label it
> exists for is `aks-silos`, the Systemorph org's self-hosted ARC scale set on the AKS silos pool
> (ephemeral, min 0 / max 8; proven on Memex run 34681270793), and three measured facts about it
> decide what may move: it has **no Docker** (its `arc-runner-scale-set-values.yaml` sets no
> `containerMode`, and the pod is one `ghcr.io/actions/actions-runner:2.337.0` container with no
> dind sidecar — the CLI is there, the daemon is not); it is **non-root** (uid 1001), so the two
> honouring jobs set `DOTNET_INSTALL_DIR=/home/runner/.dotnet` whenever `runner` is not
> `ubuntu-latest` (`actions/setup-dotnet` cannot write `/usr/share/dotnet` there — measured on
> Memex's `runner-proof.yml`); and it ships **no toolchain** (no .NET, Node, `gh` or `zstd` —
> setup-dotnet supplies the SDK as before; the moved legs take only `bash`, `git`, `jq`, `curl`,
> `sudo` and Ubuntu's `python3` from the image). Each runner pod is limited to 2 vCPU / 6 GiB, so
> an opt-in is a measurement of one job family, not a fleet switch. The gate lane declared the
> same input that morning and honoured it nowhere — a shard is a `docker run` of the tester image,
> and `aks-silos` has no daemon — until the **same afternoon**, when the org gained a SECOND,
> Docker-capable scale set: **`aks-silos-dind`** (`containerMode: dind`, a privileged `docker:dind`
> sidecar over `DOCKER_HOST`, min 0 / max 6, on its own pool; proven on Memex run 34694129111 —
> `docker run --rm hello-world` → "Hello from Docker!", Engine 29.8.0, scale-from-zero 157 s; same
> non-root `actions-runner:2.337.0` image, so no `gh`, no `az`, no .NET; runner container limited
> to 6 CPU / 20 GiB, and the tester's container runs in the sidecar's 6 CPU / 16 GiB). Since then
> **`node-repo-gate.yml`'s `gate` job honours `runner`** (`plan` and `verify` stay on
> `ubuntu-latest`); the refusal in `plan` is replaced by the shard's first step asserting
> `docker info` succeeds — RED naming the runner on a label without a daemon, `aks-silos` included
> — and the two lane-script fetches that used `gh api` now `curl` the same endpoint. A caller opts
> in per job family behind a repository variable of its own
> (`runner: ${{ vars.MW_RUNNER_HEAVY || 'ubuntu-latest' }}` on the module-pack call,
> `runner: ${{ vars.MW_RUNNER_GATE || 'ubuntu-latest' }}` on the gate call; both unset today), so
> each move is one edit to revert. The two steps of `pack` that need what the image lacks —
> `gh run download` on the ledger's reuse leg and the `docker cp` fallback when `prepare`'s
> `platform-refs-<digest>` cache entry has been evicted — fail RED naming the missing tool; neither
> skips.

> 📅 **2026-09-12, later — `pack` needs neither Docker nor a registry (Memex#316).** The first
> self-hosted pack leg (MeshWeaver.SocialMedia run 34696706383, runner
> `aks-silos-g5hdc-runner-pmhpw`) died exactly at that "fallback": `platform-refs-sha256:ddefa9b0…
> missed the cache and this runner … has no Docker daemon to pull meshweaver.azurecr.io/memex-portal-ai
> with` — while `prepare` had HIT the same key six minutes earlier (175 MB). Not an eviction:
> **actions/cache versions an entry by the path STRING**, and `${{ runner.temp }}` is
> `/home/runner/work/_temp` on GitHub-hosted but `/home/runner/_work/_temp` under ARC, so every
> self-hosted leg missed by construction and every miss put Docker and ACR on the path. Maintainer
> decision: the leg "should not" need Docker and "should not need acr at all", and runners keep
> the platform installed until the platform updates. So `pack` now takes the pinned image's
> `/app` from, in order: **(1)** the runner's platform mount `/opt/platform/<digest>/`, real only
> when its `.complete` marker holds the digest (an Azure Files volume the runner pods carry,
> refreshed once per sealed set — a directory test, read in place, never a registry call);
> **(2)** the run artifact `platform-refs-<lane>` — `prepare` tars the very `/app` it `docker cp`'d
> (gzip, because the runner image has no `zstd`; 1521 files / 542 MB → 216 MB, proven byte- and
> mode-identical on `sha256:ddefa9b0…`) and uploads it with retention 1 day, guaranteed within the
> run as no cache is; **(3)** neither ⇒ RED naming the mount path, the artifact and `prepare` as
> the job that should have produced it. The job summary states which source was taken. The cache
> restore, the `docker create`/`cp` fallback, `azure/login`, the ACR login and the `acr-*` secrets
> are gone from `pack` — by content, no `docker`, `azure` or `acr` token remains in `pack` or
> `tests`; the per-digest cache lives in `prepare` alone, where it saves the registry pull on a
> hosted runner whose path string never moves. `tests` never consumed an image. The gate lane's
> tester image is #4095's file and still `docker pull`s on `aks-silos-dind`; a pre-pulled-on-node
> → pull → RED ladder of the same shape is noted there, not done here.

**Batched legs (2026-09-12).** GitHub bills every job rounded *up* to a whole minute, and most legs
of this lane were shorter than the unit they were billed in — measured 2026-09-05..12 on
MeshWeaver.Plugins: 4,975 sampled `Module bundles / Module bundle` legs at a **median of 1.1 min**
(p90 8.4), 1,385 `Module bundles` parent legs at 1.1 min, 2,935 `Module tests` legs at 4.0 min (p90
8.2); whole-minute rounding on the sub-minute legs was ≈12 % of Plugins' bill (~4,700 billed
minutes a day) and 25–40 % in Reinsurance / SocialMedia. So `pack` and `tests` now expand
**one leg per batch** of `batch-size` modules (default 6, hard cap 10) — `select` cuts the
selection deterministically (sorted by module name, striped over ⌈n/N⌉ legs so an alphabetical
family such as `MeshWeaver.AI.*` is spread rather than stacked; ≤N modules is one leg, a
single-module repository is unchanged) with `.github/scripts/module-pack-batch.py`, and the same
script keeps one state record per module inside the leg. **A batch is a runner-sharing device,
not a coupling**: every module still builds, packs, uploads its own `module-bundle-<module>`
(kept as a per-module name — the ledger records it and every caller's `module-artifacts`
pattern globs it — through unrolled upload slots), runs its own suite, and on a publishing call
POSTs its own bundle right after its own suite; a phase that fails for one module marks *that*
module failed in that phase, every later phase skips it, the sibling modules complete and
publish, and the leg's last step prints one status line per module and reds the leg over any
failure — so `verify` still reads `pack: failure` and still accounts every module by its own
receipt (a failed module drops none). Receipts, built markers, staged publications and test
evidence are one artifact per batch with one file per module, which every consumer already reads
through `<kind>-<lane>-*` + merge-multiple keyed on the `module` inside each file. No required
context moves; the fleet's protected-job matchers read the caller's job name (`Module bundles`),
which is untouched. Arithmetic for Plugins at N=6: the ~40 sub-minute pack legs of a full run go
from ~40 billed minutes to ~7 (each batch ≈ 6 × 1.1 min of work ≈ 7 min, rounded once), and the
per-leg checkout + SDK install is paid 7 times instead of 40.

Every script that **operates this lane** moves with the lane: selection and newest-only scope,
batch state, the build ledger protocol, the workspace postcondition, ACR transport, and the final
receipt verifier. `select`, `prepare`, `build-workspace`, `pack`, `tests`, and `verify` fetch those
clients from one resolved `build-logic-ref`, falling back to the exact reusable-workflow SHA when
the input is absent. An explicit ref is an advanced compatibility pin: `select` requires an
immutable SHA, verifies that its batching helper exists and supports the loaded workflow's
`--workflow` contract, then self-tests the clients before making a build decision. It fails there
with a migration message rather than letting an older helper fail later in a matrix job.

The separate `meshweaver/` checkout stays at `platform-ref`, because that tree is the framework
source and reference set the module compiles and tests against. Exactly two scripts deliberately
move on that platform axis: `check-module-platform-floor.py`, whose SemVer result is parity-pinned
to the selected runtime implementation, and `module-owned-platform.sh`, which measures the
selected platform's shipped assembly set. The batching self-test reads the exact reusable workflow
identified by GitHub's `job.workflow_repository` and `job.workflow_sha`, verifies that checkout
resolved the stated SHA, and enforces that complete ownership map—including every ledger writer,
the newest-only selector, the production verifier, and the two allowed platform clients. This
closes the 2026-09-12 rollout failure in MeshWeaver.Plugins run 34706516117: the reusable workflow
already contained batched legs, while the released platform pin `4764a607…` predated
`module-pack-batch.py`; all seven test batches therefore stopped before running a suite. A lane
helper or protocol client must always move on the tooling axis, independently of the platform it
verifies.

> 📅 **2026-09-12, evening — the gate lane left dind behind (MeshWeaver#4113).** The paragraph above
> ends with a gate shard that needs a Docker daemon. It no longer does, because the runner NODES now
> carry the platform: Systemorph/Memex#321 mounts one read-only Azure Files share at
> **`/opt/platform`** in every runner pod of BOTH ARC scale sets, holding, per SEALED set,
> `app/` (the tester image's `/app`) and `platform-refs/` (the portal's), with a `.complete` marker
> written last and the 3 newest sets kept by the `ci-platform-refresh` CronJob. So
> `node-repo-gate.yml` has **two modes**, chosen by measuring the mount and whether it holds the
> run's exact tester-and-portal pair — never by a runner label:
>
> * **volume** — the shard reads both `/app` trees off the share, composes the gate host into
>   `$RUNNER_TEMP` and runs the tester **as a process** on a .NET that `actions/setup-dotnet` puts
>   under `DOTNET_INSTALL_DIR`. No `docker info`, `login`, `pull`, `create`, `cp` or `run`. The
>   `runner` input therefore now accepts the plain, non-privileged **`aks-silos`** set, and that is
>   the label to use; `aks-silos-dind` still works and takes the same path with its sidecar idle.
> * **container** — the mount is absent (a GitHub-hosted `ubuntu-latest` runner, whose `/opt` is
>   empty), or a complete cached tester set names a different valid portal digest. The shard pulls
>   **both** run-pinned images by exact digest and runs the tester in a container. The latter case
>   requires a Docker-capable runner; the plain `aks-silos` set cannot serve it.
>
> 🚨 **A missing, half-written or corrupt mounted set stays RED**, naming
> `ci-platform-refresh`; pulling there would hide a dead refresh job. A complete set with a
> *different valid portal digest* is a cache-pair miss: the directory key contains only the tester
> digest, and a portal-only rebuild can advance the other half without changing that key. The
> resolver logs this distinction and takes the exact-digest container path, never passing the
> cached portal as the run's portal. Its `--self-test` covers both the safe miss and every refusal
> against synthetic volumes. A runner unable to serve that pair from the mount and without a
> Docker daemon fails, naming both conditions.
>
> **What the volume does not carry, measured 2026-09-12 on set 3.0.0-ci.8417:** the .NET host. Both
> images are Ubuntu 24.04 and so is `ghcr.io/actions/actions-runner:2.337.0`, with the same
> `libicuuc.so.74.2` / `libssl.so.3` / `libcrypto.so.3`, so nothing native is missing; the portal's
> `/app` (544 MB, 216 assemblies) carries its own `libSkiaSharp.so`, `libHarfBuzzSharp.so` and
> `libe_sqlite3.so`; chromium and Playwright are portal-only and the tester references neither. But
> in a container the tester is started by the portal image's own `dotnet` — `/usr/share/dotnet`,
> 114 MB, `Microsoft.NETCore.App` **and** `Microsoft.AspNetCore.App` at 10.0.12 — and that is also
> what `--shared-frameworks` names. In volume mode it comes from `setup-dotnet`, and the lane
> ASSERTS that what landed carries every framework the portal's own runtimeconfig declares, at the
> portal's major.minor, printing both sides on every run. The residual is patch-level only
> (servicing freezes the public API within a band). Closing it exactly is a Memex change, not a lane
> change: `ci-platform-refresh.py` extracting the portal image's `/usr/share/dotnet` into
> `<set>/dotnet/` (+114 MB per set) and this lane preferring it.
>
> **Nor does the volume carry the image's ENVIRONMENT — and one variable in it is load-bearing.**
> A running portal identifies itself by `MESHWEAVER_PLATFORM_VERSION`, which rides the portal
> image config. `docker run` inherits it; a process started with the runner's `dotnet` does not,
> and falls back to the assembly's informational version, which under SemVer carries no run number
> (`3.1.0+<sha>`). Every package whose `minMeshVersion` floor names the set it was verified on was
> then refused by the gate's install ("needs platform ≥ 3.1.10365, this instance runs 3.1.0",
> measured on MeshWeaver.Plugins#3237, run 38021386573) — the floor judged against a platform that
> was not the one under test. In volume mode the gate therefore exports the served SET NAME as
> `MESHWEAVER_PLATFORM_VERSION` before the first tester call, and goes RED when that name is not
> a release version the pipeline mints. The set name is the image's version and the same name
> the floor stamp records as `verifiedOn`.

### Where a module's own suite runs — and why `publish` decides

A `needs:` on a `uses:` job waits for the **whole** called workflow, so anything inside the last
job of this lane sits on the critical path of every gate the caller hangs off it. Measured on
MeshWeaver.Plugins run 33656010754, a 39-minute pull request:

```
19.1 -> 32.5  Module bundles (floor) / Module bundle (MeshWeaver.AI)   <-- 13.4 min
                12.7 min  Run the module's tests, when it ships any
                 0.2 min  Build the module — and say which compiler produced it
32.5 -> 32.7  Module bundles (floor) / All selected bundles built
32.8 -> 37.0  Compile every NodeType (vs core)          (a REQUIRED context)
32.9 -> 38.6  test-repos / Compile + render node repos  (the Tests-area gate)
```

The bundle **artifact** — the only thing those two gates consume — was ready 0.2 minutes in. They
waited another 12.7 for a suite they never read. The floor call exists precisely so the gates do
not wait for the other 30 bundles (Plugins#892); the suite put the wait straight back. It also
lengthens the **recovery loop**: a run cannot be re-run until it completes, so a flaked shard's
retry waits out a suite whose verdict nobody is reading — every flake pays that.

So the suite's position is a function of `publish`, the input that already means *trunk* in this
lane's caller contract:

| `publish` | where the suite runs | what the position buys |
|---|---|---|
| `true` | **inline in `pack`**, after the bundle upload, before the hand-over | *a failing suite never publishes* — the registry serves what every installation reads |
| `false` | the **`tests` job**, in parallel with select → prepare → build → pack | nothing is publishable on such a run (the hand-over step's own `if:` is `inputs.publish && …`), so the ordering protected nothing and delayed everything |

It is a switch on the **input**, never on `github.event_name`: the platform's own `main-cd` calls
this lane with `publish: false` for the bake's compose set, and that call is not a pull request —
it wants the fast path for exactly the same reason.

**Moving the suite off the critical path does not move it out of the gate**, and three structural
things say so rather than a comment:

* the `tests` job is part of the called workflow, so a red suite fails the caller's `uses:` job
  exactly as a red inline suite did;
* `verify` — `All selected bundles built`, this lane's one stable context and the one a repo's
  branch protection requires — `needs:` the tests lane and goes RED when it did not succeed. **No
  context is renamed**, so no repo's protection changes;
* a suite that ran in **neither** lane is caught by receipts, not by re-reading two conditions.
  Two mutually exclusive `if:`s can both be false, and a suite that ran nowhere renders exactly
  like one that passed. So every pack receipt records which lane owns its suite
  (`tests: none | inline | lane`), the tests lane drops a receipt of its own, and
  `node-repo-pack-verify.py` fails when a delegated module has no test receipt, when a test
  receipt arrives for a module that delegated nothing, or when the tests lane skipped while
  modules delegated to it.

`bundles-built` is deliberately untouched by all of this: it still answers from the built markers
dropped *before* any suite, so a red suite still does not read as "bundle missing" to a gate that
only COMPOSES the bundle (#2710, Plugins#937). Those are two different questions.

The receipt carries one more thing, and it is the lane's only OUTCOME-level assertion: the
**framework identity the bundle states**, read off the packed manifest on the build and reuse legs
alike. A lane pins one platform, so `verify` refuses a lane whose bundles state more than one — and
refuses an absent identity separately and by name, because "absent" must never read as "agrees".
See [The Module Identity Anchor](/Doc/Architecture/ModuleIdentityAnchor).

## Every stage asserts its OWN postcondition — never the next one's

A stage's exit code answers *"did my work throw?"*. It does not answer *"did I produce what the
next stage requires?"*, and the two were read as one claim until it cost a day.

**The build is where this bites.** `build` reported success and the pack matrix then died, seven
jobs at once, with `the global workspace build produced no MeshWeaver.AI.OpenAI.dll` — on a pull
request whose entire diff was one XML doc comment. The message was accurate and one job too late:
the stage that knew the selection was the green one, and the stage that discovered the gap knew
only its own module. Two enumerators — the projects handed to the build and the modules the matrix
expands — were free to disagree, and nothing compared them.

So the build now checks, before it uploads anything, exactly what its consumers demand, **per
selected entry**:

| the consumer demands | the producer now asserts |
|---|---|
| `<Module>/<Module>.dll` | present and non-empty (a truncated emit reads as "the file is there") |
| `<Module>.closure.txt` | present — without it a pack job cannot know which in-tree siblings ride *this* bundle, and a glob would ride every other module's |
| `platform AssemblyVersion` in the build log | readable — it is the expected side of the binding-identity check every pack job runs, and since `--bind-to-image` it is also the value the builder STAMPED: a module's `AssemblyVersion`/`FileVersion` come from the image, never from the repository's props (the evaluator runs no MSBuild property functions, so a repository cannot derive them, and a literal is right for one platform only) |

Three properties make it a postcondition rather than a second opinion:

* **The same enumerator on both sides.** It is fed the selection the matrix expands, not a
  re-derivation and not a glob of the output directory. A postcondition derived from a *different*
  enumerator is the original defect, one level up.
* **A glob would pass the case it exists to catch.** The workspace legitimately holds every
  entry's assemblies side by side, so "there are DLLs in there" is true in exactly the failure
  being diagnosed. Only a per-selected-module check can see it.
* **No `if:` on it, and its self-test runs first.** The selection-with-no-container-entries case
  is handled *inside* the check (it asserts nothing and says so) rather than by a condition that
  would render as a grey tick indistinguishable from a pass. An unproven postcondition is the
  thing this section is about.

It deliberately never asks the reverse question: the workspace carries in-tree dependencies of
selected modules beside them, so "emitted but not selected" is normal and is not a finding.

**The generalisation, for any stage you add to this lane:** name the artifacts the next stage
opens, and assert them where they are produced. One accurate failure upstream is worth N accurate
failures downstream, and a downstream failure can only ever describe its own shard.

## A bundle states what it was built against — or it is not published (#3211)

A module's published version encodes its **content only**. Rebuild unchanged source against a new
platform and the hash is the same, the version is the same, and the bundle overwrites its own
registry slot with different bytes. So "already landed" can only mean *this content against this
framework*, which is why `ModuleUpdateDecision.Decide` compares **(version, framework identity)**
before answering `SkipUpToDate` (#3154, `Doc/Architecture/Modules`).

That comparison needs something to compare, and the producing end was not supplying it.

**Measured, MeshWeaver.Plugins run 33773265959 (2026-09-03):** every one of the 34 bundles packed

```
warning: MeshWeaver.Compiler.dll not found at …/MeshWeaver.AI.OpenAI/MeshWeaver.Compiler.dll
packed MeshWeaver.Plugin.OpenAI.1.1.11.module.nupkg — … built-against MVID (unrecorded)
```

on **both** compilers. The packer probes for the identity anchor *beside the module*, and where the
anchor is **moves with the platform**:

| how the platform arrives | where `MeshWeaver.Compiler.dll` is |
|---|---|
| pinned **image** (every satellite call) — `platform-refs`, the `docker cp` of its `/app`, passed to the sdk build as `MeshWeaverRefs` and compiled inside by the container build | in `platform-refs`; deliberately **not** in the module's output, which carries no platform assembly |
| built from **source** (core's own `main-cd` call, no image pinned) | beside the module — the platform ProjectReferences are real, so `dotnet publish` copies it |

Only the second case ever matched the default probe, which is why core CD records an identity
(measured: `built-against MVID ce81fd4e…`, run 33779812466) and every satellite records none. The
field was optional, so nothing was red; #3154 shipped into a fleet where every consumer of every
module was permanently in the "up to date — the identity could not be checked" branch.

The asymmetry is why this had to be fixed at the producer. An unknown on the **landed** side heals
after one fetch, because landing writes the identity back. An unknown on the **served** side never
heals: a registry that states no identity will state none next time either.

**Three refusals, all naming what is missing:**

| where | what it refuses |
|---|---|
| `module-pack` (`ModulePackCommand`) | exit 2 when neither `--framework-mvid` nor `--graph-dll` yields an identity — the bundle is not written at all |
| pack step | names the anchor explicitly (`--graph-dll`), picking the location from the table above — and **both** arms are RED when the anchor is not there. The branch decides *where to look*, never *whether to check*. The manifest is then read back and the field asserted on the bytes |
| **publish step** | RED before the POST when the bundle's manifest states none — on the bytes about to be handed over, so the **reuse** leg (an artifact an earlier run packed) is covered too |

**Which identity string lands in the manifest — and why it need not be the portal's.** The packer
reads the anchor with `FrameworkIdentity.ReadIdentity`, which sees only what is IN the assembly: the
stamped `MeshWeaverFrameworkIdentity` (`g<sha>` on every CI build) or, failing that, its MVID. It
cannot see a **surface manifest**, so it never answers the `s<hash>` a portal resolves for itself.
That is fine, because nothing compares a module bundle's value to a live process: `LandFromBundle`
only *records* it, and `ModuleUpdateDecision` compares **served against landed** — both the
producer's own string, so they converge after one landing whatever the flavour. It is also the
finer discriminator of the two: `s<hash>` is breaking-change-keyed and holds still across many
platform commits, while `g<sha>` moves with every one — and "the platform this module was compiled
against moved" is exactly the question being asked. (The `DeclineReason` identity gate lives on the
*bake* bundle path, `BundleReader.Read`/`SeedAll`, and never sees this value.)

The publish-step refusal is the load-bearing one: the inspection runs on the build leg only, and a
guard bound to it alone would pass while pre-#3211 bytes went to the registry. `RECIPE_VERSION`
moved `1` → `2` in `module-build-key.py` for the same reason — the lane now packs different bytes
for the same source, so every recorded key is invalidated and no run reuses a bundle whose publish
would be refused.

**Armed 2026-09-05: the registry's own 400 (#3240).** `ModulePublish.Validate` now refuses a
manifest stating no identity, by name, through the publish route's existing 400 — so the registry no
longer depends on its producers being correct, which is the only version of this check that is worth
having. A registry that trusts its publishers is not a registry.

It was deliberately NOT armed when the producer-side refusals landed (#3237), and the reason is the
reusable part: arming a refusal before every producer can satisfy it takes the fleet's publishes
down instead of the nulls. On 2026-09-03 every one of MeshWeaver.Plugins' 34 bundles still packed
`built-against MVID (unrecorded)` (run 33773265959). The runway was a WARNING at the publish
endpoint naming the package, module and version — a measurement, not a fix — and the arming
criterion was that it fall silent. Both halves, measured on 2026-09-05:

| half | measurement |
|---|---|
| every publishing repo pins `node-repo-module-pack.yml` past #3237 (`da2bb12d3`, 09-03 17:49Z) | MeshWeaver.Plugins `c41a34fda` (09-04 05:57Z), MeshWeaver.SocialMedia `fec69fc66` (09-03 21:27Z). Education and Reinsurance do not call the lane. |
| a full publish wave from each, stating an identity | Plugins run 33941672487 (09-05 03:31Z) `built against: g7d644de95…`; SocialMedia run 33941835795 (09-05 03:27Z) `built against: cef92e9759…`. Both `publish: true`, both jobs green, so the producer-side refusal never fired. |

🚨 The refusal is shape-**agnostic** on purpose: an image-pinned lane states `g<sha>`, a from-source
lane a 32-hex MVID, and `FrameworkIdentity` documents a third (`s<hash>`). Only ABSENCE is refused.
Narrowing it to one shape would red a lane that is stating its identity perfectly well.

## Content-addressed outputs = the module build ledger (as built, 2026-09-02)

*"For Plugins, merge as quickly as possible, as tolerant as possible; only hard conflicts flagged. We
should not start the same build multiple times ⇒ coordinate which packages are in progress; track
progress through memex. Build and test only when we have to: if Plugin X was built against Platform
version Y, we don't have to rebuild this."* (maintainer, 2026-09-02; Plugins#889, #931)

Every module build has a **content address**, and the fleet keeps a **ledger** of what happened at
each address — on the registry portal, as mesh nodes. The lane consults it before it compiles, and
writes it at every transition. This section is the contract; the two scripts that implement it are
`.github/scripts/module-build-key.py` and `.github/scripts/module-build-ledger.py`, both self-tested
on every lane run, and `ModuleBuildLedgerLaneGuard` pins the lane's wiring.

### The key — what a build is a function of

```
K = sha256( canonical JSON of {
      recipe          the lane's build-recipe version (a constant in module-build-key.py; bumped on a
                      byte-changing lane edit, never on a cosmetic one)
      package, module the matrix entry
      entry           {build: sdk|container, accept: <sorted tokens>}
      moduleVersion   <package>/manifest.lock → moduleVersion (the package's content hash, Plugins#878)
      closure         {project dir → tree hash} — the entry project, its sibling <dir>.Test (the lane RUNS
                      it) and every in-repo ProjectReference either reaches, transitively: module-owned
                      MeshWeaver.* siblings RIDE the bundle, so their bytes are the bundle's bytes
      packages        {package → moduleVersion} for every package whose module project is in that
                      closure, and every package the entry `requires`, transitively
      globals         {path → sha256 | null} for src/Directory.Build.props, src/Directory.Build.targets,
                      src/platform-shipped.txt, Directory.Packages.props, global.json, nuget.config …
                      (null records ABSENCE — an input too)
      testerDigest, platformDigest, platformRef
    } )
```

Design decisions, and why:

* **Tree hashes over `moduleVersion` alone.** The version derivation covers the module's own project
  (and, since Plugins#1118, its riders); the key hashes the whole compiled+tested closure directly,
  so it cannot inherit a blind spot in `gen-manifests.py` — `MeshWeaver.Blazor` riding in seven
  bundles unhashed (see [ModuleVersioning](../ModuleVersioning)) is exactly the shape the key must
  never have. A `$(MeshWeaverRoot)`-relative reference is the platform's and never an edge: the
  platform enters through the two digests and `platformRef`.
* **`platformRef` IS in the key, deliberately.** `dotnet test` builds core FROM SOURCE at that ref,
  so the verdict really depends on it. This is also the lever a satellite pulls: a caller whose
  `MW_PLATFORM_REF` tracks `main` gets a new key on every core commit; a caller that pins the ref to
  the promoted set's commit keys identical trees identically across runs. The lane cannot make that
  choice for the caller, and must not hide it.
* **Refusals, not guesses.** A package with no `manifest.lock`, or an entry whose project does not
  exist, cannot be keyed and fails the selection RED — keying on nothing would collide every build.

### The ledger — one node per key

`Admin/ModuleBuilds/<K>`, nodeType `ModuleBuild`, content `ModuleBuildRecord`
(`src/MeshWeaver.Graph.Contract/ModuleBuildRecord.cs`; the type ships in the framework, like `Build`,
so every registry portal has it without a content package): package, module, moduleVersion, version,
platformRef, both digests, **platformIdentity**, status ∈ {Claimed, Built, Tested, Published, Failed},
phase, blocking, attempts, run {repo, runId, attempt, url, event, lane}, claimedAt, heartbeatAt,
finishedAt, bundleSha256, bundleArtifact {repo, runId, name, expiresAt}, tests {passed, failed,
names[]}, failure, previous.

* **Why `Admin/ModuleBuilds` and not `Admin/Build/…`.** `Admin/Build` is the in-portal NodeType
  bake's coordination root ([BuildCoordination](../BuildCoordination)) — its hub arbitrates claims over
  its children with cluster-membership takeover. The CI ledger is a different protocol with a
  different writer, and must not sit where that arbiter enumerates chunks. It stays in the Admin
  partition because the subject of a build decision must not be able to write the decision for
  everyone; the CI user gets a **partition-admin grant scoped to exactly that root**
  (`Admin/ModuleBuilds/_Access/{user}_Access`, `MainNode = "Admin/ModuleBuilds"`) — never a
  global-admin one ([AccessControl](../AccessControl) → "The Admin partition").
* **The wire.** The lane speaks MCP JSON-RPC over HTTP to the portal's `/mcp` (`initialize`, then
  `tools/call` `get` / `create` / `patch`; JSON or SSE answers), `Authorization: Bearer <mw_ token>`
  — the same three tools every MCP client uses, no bespoke route.
* **`platformIdentity` is the PORTAL's.** `prepare` runs the tester's `framework-identity /app` verb
  with the platform image's own `dotnet` over the platform image's `/app` — the `s…` surface identity
  the adopting host resolves (#3022), not the tester image's own and not the `g…` provenance stamp of
  one assembly. That is #931's producer half: the record says which framework these bytes are for.
  The consumer half landed beside it: the registry advertises a module bundle's identity **per
  bundle** on `/api/plugins/bundles/index.json`, and `ModuleUpdateDecision` skips as up to date
  only when the version AND that identity match what is landed — so a rebuild of unchanged
  source against a new platform, which republishes under the same version, is no longer
  invisible to the updater ([Modules](../Modules) → "Already landed means this content against
  this FRAMEWORK").

### The protocol

| step | what it is |
|---|---|
| **claim** | CREATE the node. Creation fails on an existing path, so exactly one run holds a key; *"already exists" is the follower's success case*. After every create the claimant re-reads the node and holds the key only if the record names ITS run — a claim you cannot read back is a claim you do not hold. |
| **heartbeat** | the holder's sign of life: at claim, at pack-job start, after the workspace build, at every transition. A claim whose heartbeat is older than **45 min — the fleet's job cap** — is dead by construction (a job that cannot heartbeat inside its own cap has been killed) and may be taken over; the takeover is itself re-read for the same reason as the claim. |
| **reuse** | a terminal record (Built/Tested/Published) whose bundle **artifact** this run can fetch is not rebuilt. The pack job downloads that run's `module-bundle-<module>` artifact, verifies its sha256 against the record, and runs ONLY the phases the record lacks — tests if this run needs a verdict and none is recorded, publish if this run publishes and nobody has. It drops the same artifact, built marker and receipt a built leg drops, so a caller composing the bundle cannot tell the two apart. |
| **wait** | a fresh, unfinished claim by ANOTHER run: the follower polls the ledger every 30 s (bounded to 40 of `select`'s 45 min). The same key is never built twice at once. |
| **tolerance** | a `Failed` record blocks a later run of the same key only when the same inputs give the same result: a **compile** failure blocks (RED with the holder's run URL and the compiler lines); a **test** failure blocks from the **second** failed attempt on — one re-claim, so a flaky suite does not pin the fleet (`attempts` counts); pack, publish, workspace-abort and cancellation never block. |
| **degrade** | the registry portal answering 5xx or unreachable is **not** a verdict: after a bounded retry honouring `Retry-After`, `select` builds every affected module *without coordination* and says so in yellow in the job summary; every later write is a `::warning`. The ledger may cost a duplicate build, never a green (core #3119). |

**Why run ARTIFACTS, not the actions cache.** The first design keyed bundles in the actions cache
(`module-bundle-<K>`). The cache is **branch-scoped**: a run on `main` can restore only what `main`
created, so the one flow that matters most — the PR built it, the push to `main` reuses it — is
structurally impossible there. Run artifacts are repo-wide; the bundle artifact's retention is 7 days
(the reuse window; the record carries the expiry) and the caller's job needs
`permissions: actions: read` for `gh run download` — without it `select` observes the 403 and answers
*build*, loudly. A bundle in ANOTHER repository's run is never fetchable with this run's token, so
cross-repo keys (the platform CD packing Plugins) are rebuilt rather than reused.

### What this does to the scope

`node-repo-scope.py` still decides what a diff REACHES (a PR narrows; `push`, release-follow and
manual dispatch are FULL). The ledger decides what of that must be COMPILED. So the `push` row is no
longer "full by fiat": it is *every module whose key has no usable Published record* — which is
exactly the baseline Plugins#889 asked for, derived correctly: a cancelled, red or superseded run left
no Published record, so its modules are rebuilt and published; a PR that built and tested the same
bytes minutes earlier is reused and only the hand-over runs. Release-follow (`repository_dispatch` /
`schedule`) still builds everything, correctly: a new platform digest is a new key for every module.
The `repository_dispatch` is memex's event — `meshweaver-framework-released`, emitted by the
registry's `PlatformBuildInboxWatcher` from the build fact core CD POSTs into `Hosting/PlatformBuilds`,
to the repositories the `Hosting/Deployment` records name as registry sources; `schedule` is the
fallback. Core dispatches to no repository (maintainer, 2026-09-03: *"core publishes an event and
finishes"*).
🚨 No longer true since 2026-09-12 (phase 1): the `schedule` poll is the primary and only per-platform run — `meshweaver-framework-released` is emitted only while `Hosting:PlatformBuilds:BroadcastFrameworkReleases` is `true` (default off, Plugins#1707) and no satellite lists the type; release-follow means the daily run resolving the newest SEALED set. See `Hosting/BuildAndReleaseProcess`.

### ABI-keyed rebuild — a dependent rebuilds only when a dependency's PUBLIC SURFACE changed (2026-11-07)

> *"can we reduce amount we rebuild? do we need to rebuild always all dependencies? actually only
> when api changes?!"* — maintainer, 2026-11-07

The key above hashes every in-repo dependency by SOURCE TREE, so an edit to a private method body
in a project forty others reference re-keys, rebuilds and re-tests all forty. A dependent's
compilation is a function of the dependency's **reference assembly** (Roslyn's public-surface
emit, `obj/<cfg>/<tfm>/ref/<Asm>.dll`), not of its method bodies.
`.github/scripts/abi-key.py` (self-tested in `dotnet-test.yml`) keys on that:

| Change to dependency D | Dependents |
|---|---|
| internal only: D's public surface is unchanged at base and head | **skipped**, reason `public API unchanged (surface <hash>)`; D and its own `<D>.Test` compile and test |
| public API: the surface differs (this includes the optional-constructor-parameter binary break, because the signature and its defaults are surface) | rebuilt and tested as before |
| any non-C# file under D (csproj, resource, content, asset, `.razor`), or an added or deleted `.cs` | rebuilt — the surface does not describe it |

What makes a skip sound, every rule erring toward rebuild: only edits of existing `.cs` files that no
`Compile Remove` or resource/content include covers are eligible (`payload_item`), in a project that
switches on no body-driven (interceptor) generator; a
`.Test` unit owns its production sibling; a unit
whose closure holds an `InternalsVisibleTo` friend of D keys on D's FULL assembly (the probe reads
friends from source alone, the declared items in the project file and every `Directory.Build.*` from its
own directory up plus `[assembly:]` attributes, with any unreadable name meaning "every dependent keeps";
the build hosts' manifest adds the compiled attribute blobs; both over-approximate); a unit that
READS a changed file as text (a declared input, a linked include, a census) is never skipped;
a file that does not parse, or that the comparer cannot classify, is an API change; and the caller
re-selects on the diff WITHOUT the verdict's files,
so a unit another changed path reaches stays. Full runs (schedule, platform release, trunk
publication) never consult a verdict.

**The interface (for the GitHub Actions callers and the build hosts alike):**

* `abi-key.py probe --root R --range A...B [--deadline EPOCH] [--cache-dir DIR] --out verdict.json` —
  compares each eligible changed project's **syntax surface** at base and head (see *The probe reads
  Roslyn's syntax tree* below). It builds nothing and never touches the working tree. The verdict lists
  per project `eligible`, `unchanged`, `refasm` (now the head surface hash), `baseRefasm`, `friends`,
  `files` and `reason`, plus `method: "syntax"` and `cache: {hits, misses}`. Two rules decide whether
  it runs at all; both answer with the same envelope, with `unavailable` set and no projects, so
  `decide` keeps every unit:
  * **Short-circuit.** If the range changes an input every project's build imports, the probe
    answers `{"unavailable": "<input> changed — every reference assembly moves; nothing narrowed"}`
    before building anything. Those inputs are every `module-build-key.py` `GLOBAL_INPUTS` basename
    (`global.json`, `nuget.config`, …), every `Directory.*.props|targets` at any depth (the
    `directory_imports` rule, widened), `scripts/platform-floor.json`, and an added or removed
    `<TargetFramework(s)>` line. The caller re-selects every unit on such a path anyway, so the
    builds could narrow nothing. Measured on MeshWeaver.Plugins#5421 (a net11 retarget): the probe
    built anyway, and its job was killed by its own 25-minute limit.
  * **Deadline.** `--deadline <epoch>`. When the comparer's build (90 s, which is 0 on a cache hit)
    plus one parse per file version would not fit in the time left, the probe answers `unavailable`
    without starting. (While the probe still built, it took `--build-seconds` too.) The satellite caller derives
    the deadline from its job's start and `timeout-minutes` (MeshWeaver.Plugins
    `scripts/abi-probe-plan.py`, `Hosting/CiProfile` §9) and holds a reserve back from the job's limit.
    The probe builds no project, so the build probe's head-restore overrun is gone; the only work it
    starts is the comparer's build and one parse call, and the reserve absorbs either estimate running
    long.
* `abi-key.py decide --root R --verdict V --units U.json --reselected ids.json` — per unit
  `skip` (with the reason) or `keep` (with why). Without `--reselected` nothing skips: only the
  caller's re-selection can prove that nothing ELSE in the diff reaches a unit.
* `abi-key.py key --root R --project P --manifest M.json` — the ABI test key of unit P: own
  directories by tree hash, every other closure project by `abi:` (reference assembly + non-C#
  tree), or `full:` when a friend in P's closure sees its internals; plus module-build-key.py's
  globals and imports and the caller's platform identity. Equal keys ⇒ the same public surface,
  own sources, build inputs and platform ⇒ a recorded verdict may be reused.
* `abi-key.py manifest --root R --project P …` — the per-project reference-assembly manifest of
  a built workspace.

🚨 The .NET SDK writes `<version>+<git sha>` into `AssemblyInformationalVersion`, and the
reference assembly carries it (measured). The probe builds with
`-p:IncludeSourceRevisionInInformationalVersion=false`; a host comparing keys across commits must
do the same or pin `InformationalVersion`.

#### The probe reads Roslyn's syntax tree — no builds (2026-11-14)

> *"analyze the Roslyn tree rather than lots of builds"* — owner, 2026-11-14

Until this change the probe built each changed project three times (at head, at base, and at head again
to check determinism) and compared reference assemblies. A two-project change took 400–460 s of a
25-minute job. On MeshWeaver.Plugins#5421 the job ran out of time and was killed.

A reference assembly is a function of a project's DECLARATIONS, never its method bodies. So the probe
now compares those declarations directly. The comparer is `.github/scripts/abi-syntax/`, a small
console on `Microsoft.CodeAnalysis.CSharp`. It sits beside the script because a satellite fetches
`.github/scripts` and must receive it too. Stopper `Directory.*` files keep the solution's props away
from it, and it builds on whatever SDK the lane installed. It parses each changed file, at base and at
head, into a **skeleton**:

* **kept:** every type and member, private and internal ones included, with their modifiers,
  attributes, type parameters, constraints, base lists, parameter defaults, enum values and `const`
  values; preprocessor directives and disabled text, verbatim (so no preprocessor symbol is needed,
  and an `#if` edit is always a change); `using` aliases, `using static`, `global using`, and any
  `using` inside a namespace block;
* **removed:** member bodies (block and expression bodies of methods, constructors, destructors,
  operators, conversions and accessors), constructor initializers, non-`const` field and property
  initializers, comments and whitespace, and plain `using N;` directives at the top of the file. A
  using at that level cannot rebind an existing name: lookup tries every enclosing namespace's
  members first, and two usings of one scope that offer the same name are an ambiguity error, not a
  silent rebinding;
* **marked:** a removed body leaves `{}`, so a body and no body stay distinct (abstract, extern,
  partial, an auto-accessor `get;`). It leaves `__iterator__` when the body yields, and `__field__`
  when an accessor uses `field` (a backing field is struct layout);
* **fail safe** (no surface, so the file counts as changed): a parse error, or top-level statements;
* **compared token for token** (any edit counts as a change): a file that feeds a source generator,
  meaning a partial member declared without a body, or a known generator attribute such as
  `[GeneratedRegex]`, `[LoggerMessage]`, `[JsonSerializable]` or `[GenerateSerializer]`;
* **struct layout:** a non-record struct with a primary constructor keeps its member bodies, because a
  captured parameter becomes a private field there. A record struct's positional parameters are
  properties, so its bodies are stripped like any other.

If every changed file of D has the same skeleton at base and head, D is unchanged. `abi-key.py
--self-test-syntax` builds the real comparer and runs the cases (body edits of every kind, signatures,
modifiers, private-to-public, attributes, defaults, const, enum, `#if`, disabled text, layout,
iterator, partial types, generator input, usings at both scopes, parse errors and top-level statements).
It also runs the cache, and a negative control: with stripping off, a body edit must read as a change.
Core runs it in `dotnet-test.yml` (`CI's own shell (executions: MSBuild reading)`).

**The cache** (owner: *"and the Roslyn cache can be saved"*). A surface is keyed by sha256 of the git
**blob** sha, the comparer's own content hash, and the parse options, and it is stored as
`<cache-dir>/surfaces/<k2>/<key>.json`. An entry counts as a hit only when it names its full key. A
miss parses the file and writes the result back. An unreadable, unwritable or unreachable cache only
means parsing, never a different verdict. The comparer's build is cached the same way, by content hash
plus SDK plus runner, under `<cache-dir>/tool/`. In CI the satellite passes its `file:` artifact store
(the share every runner pod mounts), so nothing is parsed twice across runs.

**Replayed against the old probe (measured 2026-11-15).** The replay covered 179 merged
MeshWeaver.Plugins pull requests. The old build-based probe had printed its verdict in 176 of their
`Classify the change set` logs, and judged at least one project in 44 of them: 95 project verdicts in
all. Each was re-run through the syntax probe over the squash merge commit and its parent:

| old verdict | → syntax verdict | projects |
|---|---|---|
| unchanged | unchanged | **7 of 7** |
| changed | changed | 43 |
| changed | not eligible under the new rules (added/deleted file, `.razor`, a covering include) | 27 |
| changed | `unavailable` (short-circuit: `scripts/platform-floor.json` in the merged range) | 3 |
| changed | **unchanged** | 2 (#5353 `Blazor.Views.Test`, #5355 `Memex.Portal.Shared.Test`) |
| not eligible (base did not build, non-code file) | changed / not eligible / unchanged | 1 / 11 / 1 (#5384) |

Every one of the three disagreements toward "unchanged" is a body-only edit: assertions, and lambdas
removed or added inside test methods. This also measured something the old probe did not account for.
**Roslyn's reference assembly carries the compiler's synthesized private nested types** (`<>c`, lambda
display classes, async state machines), and their fields follow the method bodies. Reproduced on a
one-class library (SDK 11.0.100): an `async` method whose body went from two lambdas to one moved the
reference assembly's sha256 (`6fa667bd…` → `2d475ff3…`). Its metadata differed only in the
`NestedPrivate` types `<>c` (`<>9__0_1` → `<>9__0_0`) and `<>c__DisplayClass0_0`. No dependent can name
those types, so their bytes are not API. The old probe's `public API changed` on #5353 and #5355 was
such a false positive. That is inferred from the repro and the diffs: the old run's assemblies were not
retained. #5384's old probe never compared at all, because its base did not build against the head's
dependencies. Core: 30 merged pull requests were replayed; no old verdict exists there (core does not
run the probe on itself). Two plain top-level `using` additions (#5309) were the only `changed` the
syntax probe gave where the old probe said unchanged; the `using` rule above removed them.

**Cost and cache.** One probe takes at most 1.4 s locally over these ranges, comparer build included
on a warm NuGet cache. The old probe took 26–461 s over the 13 runs whose timing its logs carry. In a
cold chronological pass the cache answered 14 of 154 Plugins surfaces and 1 of 78 core ones (only a
file touched again by the next pull request can hit). A second pass, which is what a re-run or a
merge-only push of the same head does, answered 154 of 154 and 78 of 78.

**Realms too, not only suites (2026-11-08).** *"we are still building way too many packages"*: a
satellite's realm selection (compile-check units, Tests-area gate realms, bundle pack set) comes from its
`scripts/affected-modules.py`, which reached every package whose module closure contains a changed `src/`
project and then that package's `requires` dependents. Both shared lanes now take an `abi-verdict` input
(`node-repo-gate.yml`, `node-repo-module-pack.yml`) and hand it, with the lane's own copy of
`abi-key.py`, to the caller's selector as `MW_ABI_VERDICT` / `MW_ABI_SCRIPT`; the selector asks
`decide` which reached packages keep (their own module project, an InternalsVisibleTo friend, a
reader) and drops the rest — with them, their dependents. Empty input = no change. `.razor` markup is
eligible since the same day: an evaluated `Content` item in a project the Razor SDK compiles, never one
copied or embedded (measured: a markup edit keeps the reference assembly, a new `[Parameter]` moves it;
a plain-SDK `.razor` Content item is payload). `.cshtml` qualifies only when it evaluates the same way —
not measured on an MVC/Razor Pages project, where `PreserveNewest` keeps it payload (no skip).

The bundle key above is deliberately UNCHANGED: a bundle carries its module-owned siblings, so a
reused dependent bundle beside a rebuilt dependency would put one assembly into the composed set at
two builds (MeshWeaver#3732). ABI keying narrows what is COMPILED AND TESTED for validation; what
is PACKED for publication still follows the tree-hash key.

### A pull request's cost follows what it TOUCHES — the floor fallback (2026-11-29)

> *"see that plugins build time does not exponentially grow when we keep adding more modules. should
> stay constant unless i expand its dependency."* — maintainer, 2026-11-29

**The rule:** a pull request's compile follows the affected closure, never the platform build
it happens to resolve. "Unchanged ⇒ no compile" must hold across platform BUILDS of one line.
A module built against platform X serves on platform Y of the same line, so a gate dependency the
diff cannot reach needs no recompile on a new build.

**What broke it.** The workspace compile cache (`workspace-compile-cache.py`) salted every key with
the platform build: its ref and both image digests. Core seals several builds a day. Measured on
MeshWeaver.Plugins across 71 pull-request `build-workspace` jobs (2026-11-22..29):

- 39 distinct salts, and some refs appeared with up to four image digests;
- 10 exact hits;
- `MeshWeaver.AI` compiled in 57 of the 71 jobs, at ~378 s of emit each;
- in 26 of the 71 jobs the diff reached no container entry at all, and the whole ~6.5 min compile
  was the gates' always set.

Publication reuse (`node-repo-publication-base.py`) has the same exact-toolchain rule, and found no
green main run on the PR's set in any run read.

**The fallback** (`workspace-compile-cache.py`, "THE FLOOR FALLBACK"):

- Each entry also gets a floor key: its closure under a platform-free salt plus the line's binding
  `AssemblyVersion`.
- The trunk writes a signed floor record beside each compile it keeps.
- On `pull_request` / `merge_group` only, an entry marked `test: false` (floor-only: nothing in the
  diff reaches it) whose exact key misses is served the newest trunk compile of the same closure on
  the same line.

The record's signature, the archive's signature and digest, and the binding the archive's own log
states are all checked. An entry the diff reaches, and any entry on a run that publishes, is
compiled against its own platform build as before. Main's pushes and the daily full run remain the
compatibility check for each new platform build.

**What it does not change:** a reached entry still compiles its in-repo ProjectReference closure from
source. A PR touching a module that references `MeshWeaver.AI` therefore still compiles AI as a
sibling, because the Roslyn workspace has no binary reuse of in-repo dependencies.

### A pull request does not build a bundle whose shipped bytes it cannot change

Owner, 2026-12-04: *"for one module we must NOT HAVE A SINGLE BUILD — the container is there and we
must not build a new one."* Measured on MeshWeaver.Plugins#6368 (run 47274797580): Essentials node
content plus one new file in `src/MeshWeaver.Mail.MicrosoftGraph.Test`. The lane built **10 of 44**
bundles. Eight were the gates' always set; `MeshWeaver.Markdown.Collaboration` and
`MeshWeaver.SelfUpdate.Aks` were selected because their packages (Essentials, and Hosting, which
requires it) were in the affected node closure; Mail.MicrosoftGraph because its test project changed.
Publication reuse refused every candidate. For AI, Import, Codex and Acp it was because
`packages/Essentials` (a content hash) moved in their keys, though AI's bytes compile nothing from
Essentials' content. For the rest it was because the new test file lay "outside the node packages",
although the scope had already shown, from MSBuild's own evaluation, that the shelf and the build
extension do not reach it.

So on `pull_request` / `merge_group`, `node-repo-publication-reuse.py`:

- treats **every `container` entry** with a live bundle in the publication run as a candidate, not
  only the floor. A reused entry keeps its owed suite (`reuse.needTest`): the bundle is taken, never
  the verdict, and the tests lane still runs it (narrowed by `test-modules` as before);
- compares the baseline and HEAD on **`bundle_inputs`**, the bytes view of the key. It keeps the
  entry project and every in-repo project it references, the `Directory.*` files above them, the
  global build inputs, and `build`/`accept`. It drops the other packages' content hashes, the entry
  package's own content hash and release version (manifest fields no gate composes), and the sibling
  `<dir>.Test` project, which is run, never shipped. An `sdk` entry keeps the full key;
- withdraws reuse for a path changed since the baseline only when it is in the shelf's or the
  extension's **MSBuild-evaluated reach** at HEAD or at the publication baseline. The lane's
  msbuild-eval step now also evaluates that baseline tree. Without both evaluations the old blanket
  rule (any path outside the node packages) stands.

A push, the publishing path, is unchanged: the floor only, on the full key. The exact-toolchain rule
is unchanged too, so a PR on a newer platform set than the newest green main publication still builds.

### A module reached only through its test project is not rebuilt for a suite another lane runs

Measured on MeshWeaver.Plugins#6712 (run 49870849510): four files in `src/Memex.Portal.Shared` and its
test project. The lane rebuilt the MeshWeaver.AI and MeshWeaver.Mcp bundles (an 11-minute workspace
build) because their TEST projects reference `Memex.Portal.Shared`; neither module's own closure does.
The sibling `.Test` hop is in the module's closure only because this lane runs that suite. When the
caller runs it elsewhere, the hop selects a rebuild that nothing tests.

So `node-repo-scope.py --test-modules` (the lane hands its `test-modules` input through) drops, on a
validation run, an entry whose every compiled hit the caller's `project-closure.py --hits` reports in
`testOnly` (reached only through the `.Test` closure) and whose module `test-modules` does not name.
The published bundle stands. `*` (the default, and every trunk publish), a publication diff, or a
caller whose `--hits` answer carries no `testOnly` keeps the old selection. A hit the module's own
closure reaches always selects. MeshWeaver.Plugins runs such a suite once, in its portal-hosts network
leg (`ci-tests.py` `runsIn`); its write-up is `Hosting/CiAffectedClosure` there.

**A skipped test is not a pass.** A suite whose tests were skipped exits 0. The lane hands each passed
suite's result file to the caller's own gate, named by the `test-skip-gate` input, and a non-zero answer
fails the module. A caller that names no gate gets no skip verdict.

### What a satellite passes

```yaml
    permissions:
      contents: read
      actions: read          # gh run download of an earlier run's bundle — without it, no reuse
    uses: Systemorph/MeshWeaver/.github/workflows/node-repo-module-pack.yml@<sha>
    with:
      ledger: required       # default `off` = today's behaviour; the summary says which on every run
      …
    secrets:
      publish-token: ${{ secrets.REGISTRY_PUBLISH_TOKEN }}
      ledger-token:  ${{ secrets.REGISTRY_LEDGER_TOKEN }}   # a mw_ ApiToken of the registry's CI user
```

One-time on the registry portal (as a global admin): create the `Admin/ModuleBuilds` root node,
grant the CI user the `Admin` role there (`MainNode = "Admin/ModuleBuilds"`), mint that user an API
token, store it as the satellite's `REGISTRY_LEDGER_TOKEN`. `ledger: required` with an empty token
is RED in `select` — a ledger that silently did not run and one that ran must never look alike.

## 🚨 Per-module deploy — a merge ships its dependency network, and nothing supersedes it

**Maintainer directives, 2026-09-11**, after MeshWeaver.Plugins `main` published NO module for nine
hours — every merge superseded the run before it reached its publish, the baseline then fell back to
FULL, the full run was superseded in turn, and the release-follow runs went red on an unrelated
portal-host test: *"why do deployments depend on a complete main run?!"* · *"each module should
update individually ⇒ mono-repo"* · *"only flooring"* · *"make sufficient tests"* · *"builds are not
superseded then, however they must be atomic"* · *"no huge runs ever"* · *"on platform build we will
do a full run to ensure compatibility … [it] will also be superseded by next platform run"* · *"we
will only force consistency inside a dependency network, not just all — ever"*.

MeshWeaver.Plugins adopts it first. Every lane default is unchanged, so a repo that has not opted in
keeps the supersede model in the next section.

### The rules

1. **A RUNNING push run on the trunk is never cancelled** — not by the concurrency group
   (`cancel-in-progress` is already false on the default branch) and not by the supersede lane, which
   a per-module repo does not call (`scripts/check-main-runs-not-cancelled.py` refuses the call).
   Every trunk run that STARTS reaches its own verdict. A run that has not started yet is a different
   matter: trunk pushes share ONE concurrency group, so a merge burst collapses to the running run
   plus the newest pending one, and a displaced pending run ends `cancelled` with no job. Rules 2, 4
   and 5 make that loss-free. The union scope carries every change the displaced run held, an older
   leg would have stood down anyway, and the seal never goes backwards. What it gives up is a
   separate verdict per merge inside a burst. A RE-RUN of a trunk push keeps a per-commit group, so
   re-running an older commit never displaces the tip's pending run. Until MeshWeaver.Plugins#3928
   each push was keyed on its commit, and every merge ran its full run concurrently. Measured on
   2026-10-18: 7 main runs of 50–70 jobs in flight at once, while 28 runs, pull requests among them,
   waited for the same runner pools.
2. **A push builds its DEPENDENCY NETWORK, never everything.** The scope is the affected closure —
   the in-mesh `requires`/dependents walk plus the `ProjectReference` compile tree — over the history
   union since the newest SUCCESSFUL trunk run (`node-repo-publication-base.py`). Failed, cancelled
   and in-flight runs after it are walked past, because the union carries every change they held.
   A run that never started (completed with zero jobs in any attempt: cancelled while queued, a
   startup failure) published nothing and is not in the walk at all.
   Only a toolchain change resets to the full set: a run in between that attested a different
   platform set, image or build recipe may have published with it, which git history cannot show.
   The build-logic ref (core `main`'s HEAD, which moves with every core merge) is compared only
   when an attestation lacks `recipe` — the lane's `module-build-key.py` RECIPE_VERSION, which is
   bumped on every byte-changing lane edit (`node-repo-publication-base.py --print-recipe`).
   Unrelated modules are not rebuilt, not retested, not republished.
   **A CI path does not reset to the full set** (owner, 2026-12-17, change 1 of MeshWeaver.Plugins'
   `Hosting/CiOverBuildAudit-2026-12`): a `.github/` or `scripts/` path in the union is handed to the
   caller's selector exactly as on a pull request (policy `ci-paths-owe-no-module-leg`,
   `BuildScopeNarrowing`), the push narrows by the rest of its diff, and the log says `CI path
   changed — verified by the daily full run, not forcing full`. The daily `schedule` run rebuilds
   every module anyway, so that is where a CI-path change meets every module; before this a push
   carrying one went FULL (260–304 runner-minutes each on MeshWeaver.Plugins).
   **A partial publication is a baseline that CARRIES what it withheld** (`--carry-withheld`). A
   successful run whose withheld marker names the packages it held back (rule 4) is the baseline,
   and those packages come back as `publication-carry`; the caller passes them to the lane, which
   selects them (built and tested) on top of the diff, so a withheld package is rebuilt until a run
   publishes it and is never mistaken for published. A marker that names no package list is walked
   past as before. Measured before this rule (MeshWeaver.Plugins, 2026-10-26): nearly every green
   main run withheld 2 of 78 packages, the walk passed all of them, reached zero-job cancelled runs
   with no attestation, and five green runs in a row built the full set.
3. **A module publishes on its OWN verdict.** The module lane needs only the platform resolution and
   the scope — no repo-wide validate gate, no portal-host suite, no sibling module's test. Each leg
   builds, runs the module's own suite, and POSTs one bundle, whole or not at all
   (content-addressed, keyed `{package}@{version}`). A red sibling leaves this module's publication
   untouched; a red leg leaves its module at the version it last published.
4. **Newest wins, per module (`publish-newest-only`).** Runs are no longer cancelled, so two of them
   can build one module and finish in either order — and the registry keeps what arrives last.
   Immediately before the POST the leg fetches the trunk tip and asks the same scope script whether
   a newer commit reaches its module's network. If one does, the leg stands down (receipt
   `publication: superseded`, naming the tip): that commit's own never-cancelled run builds the
   module from a tree that contains this one. A module never goes backwards and never waits for an
   unrelated module.
   **Under staged publishing the check moves with the POST.** With `publish-mode: staged` (one
   verdict per run, MeshWeaver#3878) the pack leg posts nothing, so its in-leg check never runs and
   the hand-over happens at the END of the run, in `node-repo-module-publish.yml`. That lane takes
   `publish-newest-only` (plus the pack call's `module-libraries-project` and
   `build-extensions-project`) and asks the same question right before its own hand-over:
   `module-publication.py superseded` runs node-repo-scope.py `--publication-reach` over the trunk
   tip's diff for every OWED staged record, with this run's and the tip's MSBuild evaluation of the
   shelf and extension, and `publish --superseded` stands the reached modules down by name. A trunk
   that cannot be read, a scope that fails, or a decision that was never written is RED. A staged
   pack call that asks for `publish-newest-only` while its publisher does not, or a publisher asking
   the scope without the pack call's shelf, is refused before merge by `module-publication.py
   check-callers`.
   **A stand-down rests only on a tip run that is RUNNING (2026-11-08).** "That commit's own run
   publishes it" is true only if that run reaches its hand-over, and under a shared trunk
   concurrency group it usually does not: while this run is at its hand-over the tip's run is
   QUEUED, and GitHub cancels a queued run as soon as the next push queues another. Measured on
   MeshWeaver.Plugins on 2026-11-08: every green main run from 08:11Z to 19:24Z printed
   `superseded: 42 of 42 owed module(s) stand down`, each for a tip whose run was then cancelled
   with zero jobs. The registry's shelf kept `MeshWeaver.AI` 1.49.1, `MeshWeaver.AI.OpenAI` 1.6.195
   and Hosting's module 1.81.4 while AI 1.51, OpenAI 1.6.199 and Hosting 1.84.2 were tagged and
   sealed, so no instance had anything newer to adopt. Both checks (the staged publisher and the
   direct leg) now read the tip run's state (`GET …/actions/runs?head_sha=`, filtered to the
   caller's workflow path; `module-publication.py tip-run`) and stand a module down only when that
   run is `in_progress`. Any other state publishes: queued, waiting, absent, completed, or
   `unreadable` (a caller that grants no `actions: read`; the publication lane demands nothing and
   runs with its caller's grant, so the caller decides). Publishing on "cannot tell" is safe here
   because of two other rules. The shelf's head is the highest version it holds, and an older upload
   never displaces it (#3996, [Module Adoption Policy](../ModuleAdoptionPolicy) → "The registry
   shelf"). And a version names one tree (`tag-modules.py`). So a late hand-over of an older tree
   cannot move any module backwards.
   **…and only for a package that run publishes.** A caller that withholds per package (below) can
   have a running tip run that reaches the module and still hands nothing over. A run that stood down
   for it left the package published by nobody while its dependents moved on. Such a caller uploads an
   artifact in which every run states the packages it publishes (`publishes`, an empty list included)
   and names it in the publisher's `publication-scope-artifact`. A module then stands down only when
   the running tip run lists its package. A tip that does not list it, or has not stated its scope
   yet, leaves the hand-over to this run, which is safe for the two reasons above.
   **A staged publisher survives by-design upstream skips.** GitHub's default job condition is
   transitive (actions/runner#2205): one skipped ancestor anywhere — a scoped leg, a wait with
   nothing to wait for — skips the publisher, and the run publishes nothing behind green checks. So
   the publisher and its `build-host-publication.yml` call may open their `if:` with exactly
   `!cancelled() && !failure() && ` followed by the pack call's `publish:` condition (policy
   `publisher-tolerates-upstream-skips`); the publish lane still refuses, by name, every direct need
   that did not report `success`. Any other status function is refused before merge.
   [Module Publication Gate](../ModulePublicationGate) → "The caller's graph".
   **A caller may withhold packages (`publish-withhold`).** A caller whose publication is decided per
   package passes the names of the packages this run must not hand over. Their modules are still
   built, inspected and tested, and their bundle artifacts still reach the caller's gates; only the
   hand-over is left out, and the receipt says `publication: withheld`, which the lane's verdict
   names beside `superseded`. The lane executes the list and does not derive it: which packages
   wait, and that everything depending on a waiting package waits with it, is the caller's
   decision. MeshWeaver.Plugins uses it so that a package whose lock is not settled or whose
   platform floor is not stamped for its sources holds back only its own dependency network,
   instead of the whole tree (`Hosting/PackageFloors` in that repository).
5. **The seal never goes backwards.** The same reordering reaches the NodeType bake. A bake whose
   commit is an ancestor of the commit already sealed answers `scope=none` at decision time
   (`bake-scope.sh`) and skips at write time (`publish-bake-bundles.sh`, through the compare API):
   sealing it would move every instance's sources back, since `SealedSyncGate` holds a repository's
   sources at the sealed commit. The bake is narrowed too (`narrow-by-affected`), so a merge re-bakes
   only what its diff affects.
   **The seal is PER PACKAGE (`withhold-packages`, MeshWeaver.Plugins#3507).** A caller that
   withholds packages from the module hand-over (rule 4) passes the same list to the bake: every
   other package is sealed at this commit, and each withheld package's previously SEALED build — its
   bundle and its module package — is carried forward in its place (`seal-packages.py withhold`,
   then `carry-forward-bundles.sh`, digest- and stamp-verified; a package never sealed stays out, and
   every package requiring it waits with it — carried at its own sealed build, or out — so the seal
   never fails on it. A waiting package that bakes NO bundle and no module package (content only)
   is not "never sealed": no publication seals it, so a requirement on it is not the listing's to
   check — reading it as never-sealed refused a whole seal in Plugins run 38527548962).
   The publication then carries `sealed-packages.json` beside `source-commit.txt`: per package, the
   commit its bytes were baked from, its version, its `requires`, and whether it was carried. Before
   anything is written, `seal-packages.py listing` refuses a seal in which a package's `requires` on
   another package of the same listing is not met by the version the listing seals (the class of
   MeshWeaver#6192). **A `requires` range is not the only tie: SOURCE INCLUDES travel with the bytes.**
   A NodeType whose `sources` read another package's source nodes (`shared=@Store/Core/Source`)
   compiles those files into its assembly, and its bundle's source fingerprint covers them; a
   consumer installs the included package's nodes from THAT package's bundle. So a listing that seals
   the dependent carried and the included package fresh — or the reverse — from commits whose
   included files differ ships bytes every adopter declines (`DECLINED before writing (#2813)`): a
   portal compiles them at boot, and a satellite gate that installs the publication fails
   `bake consumption`. Measured on the `plugins` publication of 2026-10-17: `Hosting` carried, `Store`
   fresh, and every Reinsurance and Manufacturing gate red on `Hosting/InstanceAction`,
   `Hosting/ApprovalInbox` and `Hosting/InstanceRequest`. `withhold --content` therefore keeps such a
   pair on one source set — a fresh package whose included files moved under a carried dependent waits
   too (carried at the build that dependent was compiled against), and a fresh dependent over a
   carried package it no longer matches waits too (carried, or, never sealed, out) — and `listing`
   REFUSES a seal that would introduce such a pair. A pair already split in the sealed publication,
   which no build it holds can repair, is a warning: refusing would keep exactly that publication
   sealed. **And a module package carried back brings its riding siblings at the OLD build:** a
   fresh module package riding any assembly a carried one carries would seal that name twice
   (MeshWeaver.Plugins run 39476483432: `essentials.module.nupkg` carried with
   `MeshWeaver.Markdown.Collaboration` at the previous build, `ai.module.nupkg` fresh riding it — and
   every satellite gate refused the set). So `withhold` carries every such rider too, transitively,
   and `listing` refuses a module set carrying one `MeshWeaver.*` name at two builds — see
   [Module-Owned Siblings Ride](../ModuleOwnedSiblingsRide).
   `source-commit.txt` stays the run's commit, so rule 5's never-seal-backwards is
   unchanged; `bake-scope.sh` narrows from the OLDEST commit the listing names, so a carried package
   is rebuilt the run it becomes publishable. Before this, a seal was one listing for one commit and
   a caller could seal only a commit at which nothing waited — which, under steady merging, almost
   never existed. Readers adopt the listing through `SealedSource.Packages` / `CommitOf(package)`
   and read a publication without one as before: every bundle at `source-commit.txt`.
6. **The platform release is the ONE full run.** `repository_dispatch` and the `schedule` poll
   rebuild and republish everything against the new platform — the compatibility check across the
   whole catalog. It is the only run that is superseded, and only by the next platform run: the
   release lane shares one concurrency group, so a newer platform run replaces a queued older one.
   🚨 No longer true since 2026-09-12 (phase 1): the ONE full run is the satellite's DAILY `schedule`, not a platform release — a platform build triggers nothing in a node repository and is validated by the next day's runs. See `Hosting/BuildAndReleaseProcess`.
7. **Compatibility is decided by floors.** A bundle states the framework it was built against and its
   `minMeshVersion`/`requires` ranges, and an instance adopts it only when they hold. Consistency is
   forced inside a dependency network (rule 2) and never across unrelated modules.
8. **No job spans more than one atomic unit — and the atomic unit IS the dependency network.**
   The maintainer, 2026-09-11 ~19:40–19:50Z, typed in the DeepSign session (Claude Code session
   01R6Cbf8RzXXHJvsjMBYLmjg) and relayed from there verbatim: *"we wanted to disentangle in atomic
   units"* · *"we must not have any job going across the atomic unit"* · *"(atomic unit == all
   dependency patterns in repo)"*. A unit is a changed package together with everything that depends on it (rule 2's
   network). One job covering one whole network is right; a job that covers two UNRELATED networks
   couples their verdicts — one network's red or flake holds the other, and neither can be skipped on
   its own. The shape is the module lane's: one leg per affected network, and a receipt-count aggregate
   (`… / All selected bundles built`) as the one required context. Two items below are therefore
   violations to remove, not costs to accept: a workspace build spanning unrelated networks, and
   portal-host shards that mix test projects from unrelated networks.

### What it costs, and what it does not cover

* **Overlap.** A push landing while an earlier run still builds waits as the one pending trunk run
  (rule 1) and starts once that run ends. If the earlier run SUCCEEDED and withheld nothing, it is
  the newest successful baseline (rule 2), so the waiting run builds only what landed after it. If
  it FAILED, or withheld its publication without naming the packages, it is walked past and its
  changes stay in the waiting run's union; if it withheld named packages, it is the baseline and
  carries them (rule 2). A run that overlaps in time (a re-run, or the release lane) can still rebuild a
  network that another run is building; rule 4 makes that harmless.
* **A red newest leg.** When the newest run's leg for a module fails, rule 4 has already stood the
  older leg down, so the module stays at its previously published version until the fix lands. The
  red is on the trunk and names the module.
* **The seal window.** A module built while a platform release is still sealing can be built against
  the outgoing platform; the release run, and at the latest the daily poll, rebuild it.
* **One workspace per run — a rule 8 violation when the run spans unrelated networks.** A push touching two unrelated networks still compiles them in one
  fail-fast workspace, so a compile error in one stops the other's legs in that run. A workspace per
  network is the next step.
* **Compiled test projects and the portal-host shards have no content key, and each shard mixes
  test projects of unrelated networks in one job (rule 8).** A module is skipped
  when its key is already published, but a `src/` test project has no key and no `Tested` record:
  `node-repo-project-scope.py` narrows WHICH suites run, and every selected suite re-runs from
  scratch on every push. Measured on Plugins run 34618468550 (a pull request, 2026-09-11): the four
  portal-host shards cost 38 + 21 + 19 runner-minutes, plus 11 for a shard cancelled with the run.
  The next step after a workspace per network: a per-project key in the `module-build-key.py` shape
  (the project closure's tree hashes + globals + the platform set) and a `Tested` record per test
  project in the same ledger, so a push re-runs only the projects whose key changed and an unchanged
  one carries its previous verdict — the rule the modules already follow: re-run only when the atomic
  unit actually changed. (Raised by the DeepSign session, 2026-09-11.)
* **An in-flight platform run is not cancelled** by a newer one (rule 6 replaces only a queued one):
  cancelling it mid-seal is the torn publication of Plugins#826.
* **The Tests-area gate narrows a push the same way** (`node-repo-gate.yml` `push-base`). A caller
  that knows the newest green main run its push descends from (MeshWeaver.Plugins: the change set's
  `push-base`) passes it, and the gate runs the caller's `affected-modules.py` closure of
  `<push-base>..HEAD`. A base that is not a full sha, is missing from the checkout, is off HEAD's
  line or equals HEAD, and a range that touches `.github/` or `scripts/`, all run the full set and
  print why. Without the input, a push gates everything, as before.

## 🚨 Superseded runs on `main` — cancelled by construction, selected by the compile tree

> **Repos on per-module deploy (above) do not cancel `main` runs at all** — this section is the
> model for every repo that has not adopted it.

**Maintainer directives, 2026-09-08** (during the control instance's roll block): *"cancel superseded"*,
*"superseded means overlapping code"*, *"they are monorepos — walk the dependency tree, find all
affected code including Roslyn dependencies"*, *"we need to build the compile tree anyway, it's not
even wasted time"*. This section is the rule; the lane implements it.

### Why a superseded `main` run can be cancelled without comparing anything

Every satellite is a **monorepo**: one push to `main` touches some modules and leaves the rest
alone, so two pushes are only "the same work" when the newer one reaches everything the older one
reached. It is tempting to compute both affected sets and compare them. **That comparison is
unnecessary, by construction of the baseline:** a `push` run does not diff against
`github.event.before` — it diffs against the commit the repo's own **sealed publication** records
(`source-commit.txt`), and the ledger rebuilds *every module whose key has no usable Published
record*. A run that is cancelled before it publishes leaves **no** Published record, so the next run
on `main` rebuilds and republishes exactly what the cancelled run would have — plus its own changes.

So for two `push` runs on `main`, **O is superseded by N iff O's commit is an ancestor of N's**
(`compare` API: O is `behind` N). Nothing else needs measuring: `affected(N) ⊇ affected(O)` follows
from both narrowing against the same seal. Cancelling O loses nothing and removes a race — an older
run publishing between a newer run's `select` and its hand-over.

### The two guards, and the two failures they come from

1. **A run that has begun publishing is never cancelled.** Once a superseded run has entered
   `publish-bake`, it finishes and seals; the newer run seals after it, newest identity last. Only
   the hand-over is protected — not select, build or pack: their outputs are content-addressed, so
   the next run reuses identical builds from the ledger and cancelling there loses nothing (a
   guard that also matched the bundle stages would protect every run from its first minute and
   cancel none — measured on the live queue while this was written). Two reasons, both measured:
   * **Torn seals (Plugins#826).** A scheduled poll cancelled a framework-released dispatch *"with
     all 29 bundle jobs running — one of them MID publish-bake, leaving a torn, unsealed
     publication."*
   * **Starvation (Plugins#888).** `main` once shared a single concurrency group — GitHub's
     built-in "newest wins". In a merge burst every new push displaced the previous one before it
     finished: *"main last completed a run at 07:04:52Z; 43 commits / 23 merges landed after it;
     22 of the last 25 main runs were cancelled with jobs=0."* **Nothing published for hours.**
     Protecting past-gates runs is what stops that: in a burst, every run that proves green still
     seals, so the fleet gets a publication roughly every gate-suite length instead of none.
   * 🚨 **`jobs=0` alone is NOT the starvation signature — read the in-flight run beside it.**
     Core's own `main-cd` keeps ONE group on the ref with `cancel-in-progress: false`, so GitHub
     applies both guards itself: the run in flight (past its gates by construction) is never
     touched, and a run still *waiting* is replaced by the next arrival, reporting `cancelled`
     with zero jobs. Measured 2026-09-08: seven such evictions in an hour, both in-flight runs
     sealed, nothing starved — the slot always held the newest commit. What GitHub does not check
     is ancestry, and the hourly reconcile bounds that to one tick. Reading a zero-job
     cancellation as #888 without an in-flight run that was killed is the misread to avoid:
     [Reading CI Signals](../ReadingCiSignals) → "A CD run cancelled with ZERO jobs".
2. **Only `push` → `main` supersedes `push` → `main`.** A `repository_dispatch` (the platform wave)
   and the `schedule` poll are never cancelled by this rule and never cancel anything — the #826
   rule, kept intact. Each `main` push keeps its own concurrency group keyed on the commit, so GitHub
   itself cancels nothing; the lane does, explicitly, under the guards above.
   🚨 No longer true since 2026-09-12 (phase 1), narrowly: the platform-wave half is gone (no `meshweaver-framework-released` dispatch reaches a satellite by default); the never-cancelled rule itself still holds for `schedule` and `meshweaver-upstream-published` — the maintainer's 2026-09-11 decision, enforced by `scripts/check-main-runs-not-cancelled.py`. See `Hosting/BuildAndReleaseProcess`.

The lane cannot pass silently: if it cannot list runs or resolve ancestry it goes **red naming why**
— no `continue-on-error`, no `if: secret-is-set` (AGENTS.md → *"A gate NEVER tests its own inputs"*).
It lives in the platform as a `workflow_call` lane and every satellite calls it first on a `main`
push; never hand-rolled per repo. Proof of shape, 2026-09-08 by hand: three superseded Plugins
`main` pushes cancelled, the one already inside `publish-bake` correctly left to finish.

### Selection reads the compile tree — `src/` changes are no longer "everything"

`affected-modules.py` already walks the dependency tree for **in-mesh content**, 1:1 with the
runtime (`requires`, `sources`/`tests` queries, nodeType-by-path), closed over transitive
**dependents** and then forward dependencies for the mount. Its blind spot is stated in its own
docstring: *"anything else — scripts/, .github/, src/, test/ … → ALL modules (conservative)."* A
change to `src/MeshWeaver.AI` selects every bundle in the repo.

The precise answer is already computed in the same run. `build` compiles *every selected container
entry in ONE workspace*, and the caller's `modules:` input declares the mapping the walk needs —
each entry is `{package, module, project: <csproj>, …}`. So `select` derives the **project graph**
from those `project` files and their transitive `ProjectReference` closure — the same tree the
workspace build resolves moments later, evaluated without compiling — and for a `src/` change it
walks: *changed file → owning project → transitive dependent projects → entries whose `project` is
in that set → packages*, then hands those packages to the existing in-mesh dependents closure.
**The graph is a byproduct of the build the run does regardless; using it in `select` costs nothing
and replaces "everything" with a measured set** — fewer bundles through the gates and the seal on
every `src/` touch, and a supersede relation that stays exact even where the baseline argument
above does not apply (a PR narrowing against `main`).

What stays conservative, deliberately: a change under `.github/` or to the platform pin still
selects everything — the compiler itself changed, and no dependency walk can bound that.

## The compiler is the platform image

A module never runs against a source tree or a NuGet feed: it is loaded into the platform
IMAGE and bound by the assemblies in there. So the honest compiler is that image's own —
`mw-plugin-test build-project` runs INSIDE the pinned platform container; its `/app` is the
reference set, its runtime is the shared-framework surface. No SDK, no restore, no platform
source checkout. A declared mode that cannot run FAILS — there is deliberately no SDK
fallback, because a fallback makes "the container built it" and "the SDK built it"
indistinguishable in a green log.

Additional libraries resolve from the curated **module-libraries shelf**, and a
`PackageReference`'s compile surface is its **transitive closure** from the shelf's deps.json —
exactly what the SDK hands a consumer (`PackageReference Microsoft.Graph` lets code
`using Microsoft.Kiota…`; anything less re-creates that gap as a CS0234 wall).

🚨 **What a module COMPILES against and what its bundle CARRIES are two questions with two
answers.** For the compile the image is authoritative — a module binds the assemblies of the host
it is loaded into. For the bundle it is not: the image is a PORTAL, and a portal with a module
compiled into it also carries that module's private package dependencies, so "`/app` has the file"
is a fact about one host, never a platform guarantee. A bundle carries its own package closure
minus the SHARED FRAMEWORK, exactly as the SDK lane's `--deps-closure` does — see
[ModuleClosureAccounting](../ModuleClosureAccounting) for the rule and the two outages that came
from conflating the two questions.

## Gates compile against IMPLEMENTATION frameworks

Every compile-check extracts the image's `/usr/share/dotnet/shared` beside `/app` and, seeing
`System.Private.CoreLib.dll`, drops the SDK ref pack entirely: the check compiles exactly what
the mesh compiles. This is not a preference — a container-built module references
`System.Private.CoreLib`'s identity directly, which the ref pack cannot resolve (11 NodeTypes
false-red with CS0012 the moment the floor bundles were container-built) and which CS0433-s
beside it. Measured: 80/80 NodeTypes in 44s vs 161s + 11 false regressions.

## The NodeType bake and its gate run AS the platform image too (#3022)

The rule above — *the platform image is the compiler and the reference set* — applied to module
compiles since #2907 and did **not** apply to the NodeType bake until 2026-09-02. The node-repo
bake (`node-repo-publish-bake.yml`) and the node-repo gate (`node-repo-gate.yml`) ran the tester
image against **the tester's own `/app`**: reference set, framework identity and the environment
the per-type dependency records were computed against all came from the process the bake happened
to run in, while the bundles it produced are adopted by the **portal**. Measured on the two images
of one promoted set, `3.0.0-rc9.ci.7534`, both `linux/amd64`:

| | `mw-plugin-test` (baked) | `memex-portal-ai` (adopts) |
|---|---|---|
| assemblies in `/app` | 88 | 219 |
| `MeshWeaver.*` assemblies | 26 | 46 |
| `MeshWeaver.*` only in this image | 1 (`Hosting.Monolith`) | **21** — `Maps`, `AI`, `Markdown.Collaboration`, `ContentCollections.Indexing[.Graph]`, `Blazor[.Portal,.Views]`, `Hosting.{AspNetCore,Blazor,Orleans,PostgreSql,SignalR,Grpc,Embeddings}`, `Connection.Orleans`, `InstanceSync`, `Documentation`, `{Speech,Observability,Markdown.Export}.Contract` |
| the 25 assemblies both carry | byte-identical (25/25) — one build |
| surface-manifest lines | 26 | 46; the 25 shared names carry identical hashes |
| framework identity | `s8fe4902c0b2f5974f824be2867221dbd` | the same |

So the identity gate (#1814/#3041) was green — both hosts record the canonical set identically —
while the bake could not see 21 assemblies every portal compiles against. Five NodeType sources in
MeshWeaver.Plugins bind `MeshWeaver.Maps` (`Cornerstone/Pricing`, the AppleMaps, GoogleMaps and
OpenStreetMap galleries); the day Maps left the tester's closure (#2941) all four went RED in the
platform's `plugins-bake` with `CS0234 'Maps' does not exist in the namespace 'MeshWeaver'`, no
seal was written, no dependent was woken, and no portal could adopt any release since — with every
line of the verdict naming the CONTENT.

**The shape now — the same as the module lane, deliberately:**

* Both lanes take **`platform-image` + `platform-image-digest`** (required; resolved branch for
  branch as the tester's `image-digest`, so a framework release, an upstream's publication and a
  push can never pair two waves). The tester **executes**; the portal **supplies**.
* **Both lanes resolve the platform themselves when called with EMPTY digests** (2026-09-12;
  maintainer rule, verbatim: *"for compile always find latest package of platform and plugins"*).
  A satellite resolves the newest platform-sealed core set at run time (#3842) and re-resolves it
  in the first step of every normal job, so a *Re-run failed jobs* tests the newest packages
  (Education#320/#323, Reinsurance#202, Manufacturing#82, SocialMedia#181, Plugins#1739) —
  but a `uses:` job takes its digests as call-time inputs from the caller's stored `platform-ref`
  outputs, and GitHub offers no hook inside a reusable workflow to re-resolve. So `node-repo-gate.yml`
  (`plan`, then once more per shard against `plan`'s row as `PLATFORM_BASELINE`) and
  `node-repo-publish-bake.yml` (the first platform step of its one job) run core's
  `.github/scripts/resolve-platform.py` — fetched at `scripts-ref` like the other lane scripts —
  whenever both digest inputs are empty and `allow-unpinned` is not set: the newest `main-cd.yml`
  run on `main` whose `Promote: tag the full set`, `Verify every image shipped` and `Bake platform
  content in the shipped image + publish` all succeeded, images present in ACR by the version or
  identity tag; the Plugins publication found on its own (the newest run whose `Plugins: bake +
  seal …` succeeded — possibly an older run; that job left core CD with #6143, so this now names a
  pre-#6143 run, while the publication consumers fetch is MeshWeaver.Plugins' own) and printed beside it in the log, the `::notice` and
  the step summary; the caller's repository variable `MW_PLATFORM_REF` honoured as a freeze (in a
  reusable workflow `vars` resolves from the **caller's** repository — GitHub docs, Variables
  reference). Non-empty digests are taken verbatim and the resolver never runs — a caller that pins
  still pins; one empty digest beside a pinned one is red by name. The caller can then stop
  passing digests: `image-digest: ''` / `platform-image-digest: ''`, and the lane's `platform-set`
  output says what it gated.
* The lane pulls both images, extracts both `/app` trees, and asserts with the tester's own
  `framework-identity /portal --expect <tester identity>` that the two **resolve one identity** —
  they are one build — before it trusts anything else. On a mismatch the verb names the canonical
  assemblies each side lacks.
* It composes the **gate host** (`.github/scripts/compose-gate-host.sh`): the portal's `/app`,
  complete, with the tester CLI laid beside it. The portal's bytes win a shared file; the tester's
  `meshweaver-surface.manifest` never rides (the host's identity is the portal's) and the tester's
  `mw-plugin-test.deps.json` never rides (with an app-local deps.json the dotnet host builds the TPA
  from that file's entries only, and every portal-only assembly would be on disk yet unloadable —
  without it the host probes the directory and every assembly is in the TPA).
* `compile` runs from that host, started by the **portal image's own `dotnet`**, with
  **`--app /app --shared-frameworks /usr/share/dotnet/shared`**: the reference set is the portal's
  `/app` plus its *implementation* frameworks (the ASP.NET Core framework included — a console
  runtime does not have it), never the process's TPA; `framework-mvid.txt` carries the identity
  **the portal's directory resolves**; every dependency record is computed against the portal's
  manifest pairs and MVIDs. The same seam (`BakeHost`) serves the `build` verb.
* 🚨 **One invariant makes recording the portal's identity honest: the toolchain that ran must be
  the portal's own bytes.** The identity folds the implementation MVIDs of the toolchain closure
  (`MeshWeaver.Compiler`, `MeshWeaver.NuGet` and their MeshWeaver dependencies) in because their
  *code* shapes the compile input, and that code executes from the tester's copy. `BakeHost`
  compares the closure member by member against the portal's files and **refuses** a mismatch
  naming both MVIDs — a bake keyed to a host whose toolchain it did not run is never written.
* The gate runs from the same host with `--app /app`, which is a **precondition**, not a
  reference set: the process must resolve the portal's identity (`GateHostCheck`) or the run is
  refused before a mesh boots. A gate running as any other host would not fail — it would decline
  every bundle the bake addressed to the portal, compile the tree itself and exit green having
  judged none of the bytes that ship.
* A reference-set gap is **named in the verdict**. When a NodeType fails with CS0234/CS0246, the
  bake indexes the reference set and the host's `modules/**` (assemblies the image ships outside
  `/app` — not in any reference set unless composed) and appends `reference set lacks <assembly>
  (portal-shipped, not composed: modules/…)` or `no assembly in the reference set declares
  namespace '…'` with its two possible causes. A namespace some reference does declare adds
  nothing — that is a content error, and the compiler's line is the whole truth.

**What this does to the identity gate.** For the node-repo lanes the bake's identity is now the
portal's *by construction*, so "the bake's identity is the one the portal resolves" is an invariant
the lane asserts after the compile (cheap, kept so the day a lane edit drops `--app` is the day it
goes red) rather than a comparison that can lose; the check that *can* lose moved in front of the
composition and asks the honest question — **are the two images one build?** The platform's own
Doc bake (`main-cd.yml` `publish-bake`) still bakes inside the tester image and keeps the original
comparison against the promoted portal, where it is not tautological. `check-image-build-identity.sh`
is a different check (`MESHWEAVER_PLATFORM_VERSION` in the image config) and is unaffected.

**Cost.** One more image pull and `/app` extraction per bake or gate job (~1 min on a runner; the
portal's `/app` is ~300 MB) and a larger reference set for Roslyn to map lazily. Unchanged: what is
compiled, how the publication is sealed, every caller's other inputs.

### The compile-check joins them — `platform-image` on `node-repo-compile-check.yml`

The node-repo **compile-check** was the one gate still judging against the **tester's** `/app`, so
it and the gate disagreed about the same source on the same identity. Measured on
MeshWeaver.SocialMedia#184 (tester `sha256:40480c3d…`, portal `sha256:2d1649e8…`, identity
`c003e001`): the tester's `/app` carries 27 `MeshWeaver.*` assemblies, the portal's 47 — and the
portal-only ones include `MeshWeaver.Testing.InMesh` and `MeshWeaver.Reactive.Assertions`, which
no project in the tester's closure references. So an in-mesh `Tests` NodeType (`MeshTestRunner`,
`MeshTestContext`) compiled in the gate and failed `compile-check` with `CS0234 'InMesh' does not
exist in the namespace 'MeshWeaver.Testing'` — a required red over source the real host compiles
fine.

The lane now takes **`platform-image` + `platform-image-digest`** (optional, a pair: one without the
other is red). With them the reference set is the **portal's** `/app` plus its shared frameworks,
the tester supplies the framework identity, and the lane asserts the two are **one build** with the
same `framework-identity /portal --expect <tester>` the gate runs; a platform image that ships
`mw-plugin-test.dll` (the tester handed in twice) is refused by name. Without them the lane is
unchanged — the platform's own `satellite-compat` caller keeps the tester's set. Satellites pass the
portal digest their `preflight` already resolves for the gate, so both required gates read one
surface by construction. The alternatives were rejected: adding the two testing assemblies to the
tester's closure re-keys the framework identity of every bake host, and packing them into a module
bundle ships test infrastructure in a runtime module while leaving the two gates on different sets.

**A repository's in-mesh tests compile against its OWN modules the way the gate composes them —
from this run's `module` job.** A satellite that builds a module (MeshWeaver.SocialMedia builds
`MeshWeaver.Social`) passes `module-artifacts: module-bundle-<Module>` to both gates, lists the
module in the module-pack call's `always-modules` so a narrowed run still produces the bundle, and
makes both gates `needs:` the module job — the same shape MeshWeaver.Plugins uses for its own
bundles. Never `registry-modules` for your own module: that composes the LAST PUBLISHED build, so a
PR changing the module and its tests together would judge the tests against yesterday's module.

## CI is silent — warn/error plus verdicts

Per-item narration (resource names, per-package resolutions) sits behind `--verbose`; the
default log carries verdicts (start/OK/FAIL, phase timings, the compiler declaration, test
names), warnings, and errors. Docker pulls are `-q`. In-run artifacts expire in 1–3 days.
No component ever publishes from the mesh router — the router names a spokesman
(`RouterCarrier` → the nodeops execution hub) and infrastructure speaks through it.

## Measured (2026-09-01, the night the shape landed)

| | before | after |
|---|---|---|
| MeshWeaver.AI compile (builder) | 161s local / 559s CI (double pass) | **80.6s local** (single pass); ~97% of the remainder is nullable flow analysis in a few very large methods — source-side work |
| NodeType gate | 161s + 11 false CS0012 reds | **80/80 in 44s** (implementation frameworks) |
| Registry trips per warm run | 2 pulls × N jobs (the `connection refused` stampede) | **0** |
| Module pack tool | 48–79s `dotnet build` × N jobs | ~5s download, built once |
| Orleans test suite | ~90 silo boots + disposal drain | **3 clusters** (the mesh pool; see WritingTests § The Mesh Pool) |

## One producer per (module, framework identity) — and the set is what is gated (#3175)

**A module's bytes have exactly one producer for a given framework identity, and every dependent in
a sealed publication was built against THAT build.** This is not a style preference; it is the
invariant the adoption contract already assumes, and on 2026-09-03 it was broken twice in one
morning, with no diff in any repo:

| where | what the record said | what the consumer held | outcome |
|---|---|---|---|
| every satellite gate (Reinsurance 33727661313, Manufacturing 33727661850) | `'MeshWeaver.Maps' built against mvid:4d04617…` | `live is ref:1D8FDE5B…` | 4 of 240 DECLINED, `GATE FAILED`, nothing sealed, the public instance `HOLDING` |
| the public instance on ci.7621 | `'MeshWeaver.Markdown.Collaboration' built against mvid:A` | `live is mvid:B` | SocialMedia adopted 0/4, `/Posts` rendered empty (#3174) |

The first row is a **second producer in space**: a portal host had taken a direct project reference
to `MeshWeaver.Maps`, a Store module. The bake composed Maps with `--module` — the id resolver puts
modules first, so every record said `mvid:` — while every portal and every gate host carried the
app-closure copy and resolved the name from its surface manifest as `ref:`. Two schemes, never
equal, every map gallery declined. The maintainer's ruling closes it structurally: *"all maps should
be in plugins and removed from core — move 100% to plugins."* The portal host references no module
project; a module is landed from the registry and composed into bakes, nowhere else.

The second row was a **second producer in time** until #6143 removed it: core CD's `plugins-modules` rebuilt
`MeshWeaver.Markdown.Collaboration` per platform release to feed the Plugins seal (mvid A), while
the registry's package endpoint serves the Plugins lane's last content-versioned publication (mvid
B) — the bytes a portal actually installs. The availability gate saw it from #3242 on instead of
rolling onto it; **the serve side now resolves it** (#3244, below), so the two producers can no
longer disagree in the archive a consumer installs.

### Across a declared break: the previous epoch's set is carried forward, not produced again (#3583)

The previous-epoch leg (`node-repo-publish-bake.yml` with `epoch-leg: previous`) keeps this
invariant by not producing at all. The previous epoch's identity already has exactly one producer, the
publication its epoch sealed. The leg reads that repository's own sealed module set for the ceiling's
identity, verifies its seal, its identity (`mw-plugin-test module-identity`, which refuses a bundle
built for any other identity) and its digest, and seals those exact bytes again. This run's module
bundles are current-epoch builds and are never downloaded on that leg. A second build would be a
second producer for the old identity, which is the shape this section forbids. See
[Framework Identity Churn](../FrameworkIdentityChurn).

### The third shape: `live is absent` — ZERO producers, not two (2026-09-06)

A bake-consumption decline reads almost identically whether a module has **two** producers or
**none**, and the three fixes are different. Read the TAIL of the line first:

| tail of the decline | shape | what is wrong | fix |
|---|---|---|---|
| `live is ref:<X>` | two producers in SPACE | the host ships the assembly in its app closure *and* the bake composes it as a module | take it out of the host's closure (above) |
| `live is mvid:<Y>` | two producers in TIME | the seal's prebuilt assemblies and the module bytes shipped beside them are different builds | consume ONE sealed publication; re-target an identity whose seal is self-consistent |
| **`live is absent`** | **no producer at all** | the module was never composed into the reference set — the repo's `registry-modules` does not name the package that ships it | name the package in `registry-modules` |

**`registry-modules` says WHAT to compose; `upstream-seed` / `upstream-sources` say WHERE the bytes
come from.** A repo can have the WHERE exactly right — identity-addressed, sealed, no floating
registry reads — and still decline every assembly binding a module it forgot to name. `live is
absent` is therefore a **declaration gap in the consuming repo**, not a producer conflict in the
publication, and looking for a second producer will find nothing.

Measured 2026-09-06: MeshWeaver.SocialMedia and MeshWeaver.Manufacturing each declared
`registry-modules: AI Essentials` while their content binds four modules. Both gates declined the
same eight assemblies — the three `*/Gallery` types against `MeshWeaver.Maps`, and
`Cornerstone/Pricing` plus four `Store/*` types against `MeshWeaver.Payments.Stripe` — each with
`0 new failure(s), 0 stale allow entr(ies)`: everything compiled, every test passed, and the *only*
defect was the missing declarations. Naming all four took them to **114/114** and **103/103**
adopted with zero declines. A third satellite already declared all four and never showed the shape —
the control that makes the reading conclusive.

🚨 **The set is not "the modules we started with".** Core CD's `plugins-modules` packed every module
the content can bind (`AI`, `Essentials`, `Maps`, `Stripe` — since #6143 that list is
`published-modules`' `PUBLISHED_MODULES`, read, not packed) and said so in its own comment:
*"THE SET IS 'EVERY MODULE THE CONTENT BINDS', not 'the two we started with'"*. A satellite whose
list lags that one does not fail loudly — each declined assembly falls back to a **local compile**,
so the bytes the bake shipped are never judged. The gate's `adopted N of M` fatal is what turns that
silence into a red; without it the repo would publish a bake nobody had verified.

### The three controls

1. **The bake refuses a double by name** (`BakeHost.ShippedByHostProblem`, run by `compile` /
   `--bake-output` under both `--app` and in-process). A module composed with `--module` whose
   simple name the host also ships in its application directory — or lists in its surface manifest —
   fails the bake RED: *"two builds of one assembly name in one bake … remove the assembly from the
   platform host's closure or stop composing it."* Caught where both provenances are in one hand,
   never sealed and discovered at the fleet. Pinned by
   `BakeAgainstPlatformHostTest.AComposedModuleTheHostAlsoShips_IsRefusedByName`.
2. **Availability asserts the SET** (`ReleaseAvailability.IsUpdatable` over the observation
   `PublishedBundleCatalogue.ArtifactsForIdentity` makes). For the candidate identity the registry
   reads every complete source's sealed module set — every `MeshWeaver.*` assembly each module
   bundle CARRIES, PE header only, for its MVID — and every sealed bundle's per-NodeType dependency
   record (manifest only, never assembly bytes). Then: every `mvid:` entry naming a module the set
   carries must equal the MVID sealed for it, and no assembly name may appear in the set at two
   MVIDs. A violation is `PackageAvailabilityKind.SealedSetInconsistent` — a HOLD that names the
   bundle, the NodeType, the module and both builds — and it is consumed unchanged by the
   self-update poll, CD's post-promote assertion and `/api/plugins/is-updatable`, because all three
   call the same predicate. Both failure directions are pinned (`SealedSetConsistencyTest`): an
   unreadable or pre-module-sealing module set is `Indeterminate` (hold, named — never
   "compatible"), and a module the set does not carry is not judged, because the gate cannot see the
   bytes a registry install landed.

   🚨 **"No name at two MVIDs" counts RIDING copies, not just declared ones (#3221).** A
   module-owned `MeshWeaver.*` sibling rides every bundle that references it, so one name commonly
   reaches a mesh from many bundles at once — 19 of MeshWeaver.Plugins' 37 module bundles carry a
   copy of an assembly another package declares. That shape is sanctioned and is NOT refused;
   excluding declared modules from the closure would invert the package graph and break solo
   installs. What is refused is the copies DISAGREEING, because the loader keeps whichever it saw
   first and declines every NodeType that recorded the other. Only the DECLARED entry defines what
   the identity's module IS. Full reasoning and the measurement:
   [Module-Owned Siblings Ride](../ModuleOwnedSiblingsRide).

### The third control: the download serves the module its own assemblies record (#3244)

The set check above compares two halves of ONE publication — the sealed bundles' dependency records
against the sealed module set — and passes when they agree. The instance runs neither: it installs
what `/api/plugins/bundles/<pkg>/<version>` hands it, and that route was **asymmetric**. Its NodeType
assemblies resolve through each type's `Release` node for exactly the CALLER's framework identity
(#1751); its module section came off the registry's own `modules/` shelf, which is content-versioned
(Plugins #931) and identity-blind — whatever the module's own lane published last, under a version
that does not move when a rebuild changes the bytes. One archive, two producers, and the consumer's
boot seeder declining every NodeType in it.

**The rule is evidence, not a preference order.** The assemblies about to be written into the archive
carry, per NodeType, the id they were compiled against; for an installed module that id is `mvid:` +
its raw MVID. So the archive *states* which build it needs, and `ServedModuleBytes.Resolve` hands over
the bytes that ARE that build:

| the served assemblies record | what is served |
|---|---|
| nothing for this module | the shelf, unchanged — nothing binds it, so nothing constrains it |
| the build the shelf holds | the shelf (one PE header read; the healthy path costs nothing more) |
| a build a publication sealed for this identity carries | **those** bytes, off `<root>/<identity>/<source>/modules/<bundle>` |
| a build nobody holds | the shelf, plus a `divergence` in the manifest's module section and a warning naming both MVIDs |
| two builds, disagreeing among themselves | the shelf, plus the named disagreement — no single module can satisfy them |

Three properties are load-bearing:

- **Server-side, not client-side.** The other shape — an instance fetching its module bytes from the
  `prebuilt/{identity}/{source}/modules` route directly — needs a whole-source grant (`<source>/*`)
  on every installation, and a whole-source grant deliberately bypasses plan tiering (*"a sealed
  publication carries every plan's bundles"*). Deciding at the registry needs no new grant, no new
  credential and no client change, so the fleet converges on a registry roll rather than on every
  install updating.
- **It is right where a preference order is wrong.** A registry that COMPILED its own NodeTypes
  records its own live module, and the shelf is then the correct answer. "Prefer the seal" would
  serve the wrong bytes there; "serve what is recorded" cannot.
- **The unsatisfiable case is NAMED, not hidden.** When no producer holds the recorded build the bytes
  are unchanged — the registry cannot conjure a build it does not have — but the archive says so, so
  "this lane cannot be satisfied" stops being a fact only a consumer's per-type decline could reveal.

### What the gate still cannot see

The instance's *already-landed* module is still outside every check here, because nothing above runs
until the instance decides to DOWNLOAD. `ModuleUpdateDecision` takes that decision from the index's
advertised **framework** identity against the landed entry's (Plugins#931/#723), never from the
module MVID — so the re-land happens on the module's next republish (a platform release triggers the
owning repo's lane, which is exactly when the two builds diverge, so the ordinary path does converge),
and NOT when a seal for the running identity appears while the shelf sits still. A portal in that
window keeps the build it has, and `ShippedPrebuiltBundles`' `dependency record mismatch … live is
mvid:` line is that residue rather than a new defect.

The remaining structural half was core CD's — moot since #6143 removed `plugins-modules`, so core no
longer produces these bytes at all. As it stood: `plugins-modules` REBUILT the modules it composes instead of taking `registry-modules`, because core
holds no registry credential (`MW_REGISTRY_KEY` is validated in `node-repo-publish-bake.yml` as the
*caller's* secret and is not among core's own). Composing the registry's bytes would make the
publication and the shelf one producer at the source, which is strictly better than resolving them at
serve time — but it needs that credential provisioned, and the resolution above is correct with or
without it.

### Moving a type OUT of an image-shipped assembly into a module (the shadow set's blind spot)

The reference set for a container build is **the whole image's `/app`, minus
`Graph.ShadowedAssemblyNames`** — and that set holds only the assemblies *this run compiles from
source*. Membership is **reachability-driven**: a project joins the graph through a
`ProjectReference` edge under the source root.

That is exactly right until a type MOVES OUT of an image-shipped assembly into a module **in the same
repository**. Then:

- the module's source defines the type;
- the pinned image still ships the assembly that *also* defines it, because the image is one wave
  behind;
- and **the `ProjectReference` edge that would have put the old assembly in the graph — and therefore
  in the shadow set — is precisely the edge the move deletes.**

So the shadow set structurally cannot see the one case that needs it, and the compile fails
`CS0436: … conflicts with the imported type … in '<OldAssembly>'`. It is the duplicate-producer
problem of [One producer per (module, framework identity)](#one-producer-per-module-framework-identity--and-the-set-is-what-is-gated-3175)
one level down: two definitions of one TYPE rather than two producers of one ASSEMBLY, for exactly
one wave. Measured on MeshWeaver.Plugins#1268, moving three Razor views out of
`MeshWeaver.Blazor.Views` into the `MeshWeaver.Markdown.Collaboration` module.

**The remedy is a declaration, not an inference.** The pack lane takes
`superseded-image-assemblies:` (comma- or whitespace-separated), passed to `build-project` as
`--superseded-image-assembly <name>`; each name is added to the shadow set, so the image's stale copy
leaves the reference set for that run.

Three properties are load-bearing:

- **Declared, never inferred.** Resolving such a collision automatically in favour of the source
  would mask a genuine two-producers-of-one-assembly defect — the thing
  `BakeHost.ShippedByHostProblem` exists to make RED. The caller names the assembly.
- **Fails closed.** An empty name, a name the image does not carry, a name the run already builds
  from source, and an entry with **nothing left to supersede** each refuse the build and say which
  entry. An input that quietly does nothing reads exactly like an input that worked.
- **No "is anything else still needed from it?" check.** The compiler already answers that with
  `CS0246`/`CS0234` naming the missing type, which is a positive, specific signal. A second check
  would only be able to agree.

#### The entry cannot outlive its reason (#3223)

A superseded entry is correct for exactly **one wave**. The moment the pin moves onto an image built
AFTER the move, that image's copy no longer defines the moved types — but *the assembly still
exists*, so "the container carries no such assembly" never fires. Nothing in the first three
refusals can see this, because all three read the input's SHAPE and this one is about its LIFETIME.

A stale entry is not untidy, it is live: it keeps a real image assembly out of the reference set, so
the day something legitimately needs a *different* type from it the build dies `CS0246` pointing at
the consuming code with the declaration that caused it nowhere in the message. An allow-shaped entry
that outlives its reason with nothing to retire it is a recurring defect class here.

So `SupersededEntryStaleness` refuses the build, **before a single project compiles**, when the
image's copy of the named assembly defines *none* of the type names this repository's source
declares — the precise statement of "there is nothing left to supersede", since a collision needs one
name on both sides. The error names the entry to delete.

Two choices in it are load-bearing, and both were made against a failure that would otherwise be
routine:

- 🚨 **The source side is the REPOSITORY, never the run's selection.** The pack lane narrows what it
  compiles — a PR-scoped diff, plus a build ledger that hands back reused bundles — so on most runs
  the module that owns the moved type is not in the graph at all. Reading "this run's compilations"
  as the source side would therefore turn the entry RED on ordinary narrowed PRs during exactly the
  one wave the entry exists to serve. The source side is the whole tree under the workspace's source
  root, which the lane mounts and which no selection can shrink.
- 🚨 **A `.razor` component counts as a definition.** The move that motivated the option
  (MeshWeaver.Plugins#1268) was three Razor views, whose types exist in no `.cs` file — a check that
  indexed only C# would call the entry stale in precisely the case it was built for. And matching on
  the folder alone is not enough either: `CS0436` needs the SAME fully-qualified name on both sides,
  so a view that leaves an image-shipped assembly **keeps its old namespace** with an `@namespace`
  directive (or an `_Imports.razor` covering its folder), and its new folder then says nothing about
  its namespace. Both declared forms are read and recorded exactly; the file-name-plus-directory-path
  rule is an additional fallback for the derived case, never the only rule — the `RootNamespace`
  prefix is the Razor SDK's to compute, and a re-derivation that got it wrong would produce the false
  red this check must never produce.

Every other ambiguity is resolved the same way — towards quiet. Type FORWARDERS in the image's copy
count as definitions (a forwarded type is as visible to the compiler as a defined one), and an
image copy whose metadata cannot be READ is a refusal of its own rather than a staleness verdict:
naming the wrong entry to delete is worse than saying nothing.

The index is a syntax parse — no compilation, no semantic model — and it is paid **only on the runs
that pass the option at all**, which is the rare wave after a move. Measured over core's `src/`:
1249 files, 2028 top-level type names, **1.76 s**, with `bin`/`obj`/`.git` never descended into. The
build narrates the file count, the name count and the elapsed time, so a tree that makes it
expensive says so rather than merely being slow.

## Adoption contract (every repo)

1. Pin the reusable lanes (`node-repo-*.yml`) at a MeshWeaver main SHA — never copy them.
2. **Scripts are centralized**: the lane fetches the platform's `.github/scripts/compile-check.py`
   and `.github/scripts/gen-manifests.py` at the pin and runs them against the caller's tree — a
   repo keeps ONLY its `scripts/compile-check.allow` and `scripts/gen-manifests.config.json`
   (policy). Per-repo script copies are retired; three compile-check copies had already drifted
   apart when that landed, and by the time gen-manifests followed on 2026-09-07 its six copies were
   five vintages, so each of #434, #942/#1023 and #1426 was fixed in one repo and live in the rest
   ([Module Versioning](/Doc/Architecture/ModuleVersioning) → "One checker, every repo").
   (*"We can ship in hosting"* — the endgame is a `compile-check` verb inside the tester image
   itself, where the reference set is the container's by construction; the fetched-script stage is
   the unified interim.)
3. Reference this page from the repo's AGENTS.md — the build section defers here.
4. Repo-specific policy (module lists, always-modules, allow-files, registry consumption)
   stays in the caller; mechanics never do.
5. **No job bills GitHub-hosted minutes.** Core's lanes pick their runner through the caller's
   private-visibility org variables `MW_RUNNER` / `MW_RUNNER_DOCKER` (falling back to
   `ubuntu-latest` only where those are invisible — core itself); a private repo's own jobs and
   its `with: runner:` fall back to `aks-silos` / `aks-silos-dind`, never to `ubuntu-latest`
   ([Self-hosted CI runners](/Doc/Architecture/SelfHostedRunners) → "Where jobs run — GitHub
   Actions cost is zero").

## The release: the pipeline ends by calling memex

> 📅 **2026-09-12 — sentence 3's platform half is off by default.** The control instance still
> registers every `platform-build` and still publishes `meshweaver-upstream-published` for a bundle
> publication, but `meshweaver-framework-released` is broadcast only while
> `Hosting:PlatformBuilds:BroadcastFrameworkReleases` is `true` (Plugins#1707), and the satellites no
> longer list the type (Plugins#1709 and the five satellite PRs of the same day). A node repository
> follows the platform by its daily `schedule` against the newest SEALED set — the recommended setup
> for every repo and every install; the wave is the MAJOR-bump exception. Full reference:
> `Hosting/BuildAndReleaseProcess` (MeshWeaver.Plugins; `get Hosting/BuildAndReleaseProcess` on the control instance's MCP).

**The contract (maintainer, 2026-09-03: *"end of github pipeline must call memex, which must
register release and publish event"*) is three sentences:**

1. **Every publishing pipeline ENDS with one call to memex.** Core's CD, after the image set is
   promoted, POSTs the signed platform build (`event: platform-build`) into the control instance's
   `Hosting/PlatformBuilds` inbox (`notify-platform-update`). Every node repository's
   `node-repo-publish-bake.yml` run, after its bundles are sealed for an identity, POSTs the signed
   publication record (`event: bundle-publication` — source, identity, commit, tester + portal image)
   into the same inbox (`register-publication`, its last job). Nothing runs after that call, and no
   pipeline sends a `repository_dispatch` to another repository.
2. **memex REGISTERS the release** as a durable node — `Hosting/PlatformBuilds/<version>` for a
   platform build, `Hosting/Publications/<identity>/<source>` for a bundle publication — the source
   of truth for "what is published for which identity" (what the self-update availability check reads).
3. **memex PUBLISHES the event** from that registration: `FrameworkReleaseBroadcaster` sends
   `meshweaver-framework-released` (platform) or `meshweaver-upstream-published` (bundle publication,
   `client_payload.version` = the identity) to the subscribed repositories — the repositories the
   control instance's `Hosting/Deployment` records name as registry sources. The subscribers' CI
   receives it, resolves both images from the version, builds and publishes for that identity — and
   ends by calling memex (1).
   🚨 No longer true since 2026-09-12 (phase 1) for the platform event: `meshweaver-framework-released` is not published by default and the diagram's `types:` list below no longer includes it in any satellite — only `meshweaver-upstream-published` still wakes a repo. See `Hosting/BuildAndReleaseProcess`.

```
 pipeline (core CD | a node repo's publish-bake)        memex (control instance)              subscriber CI
 ───────────────────────────────────────────────        ────────────────────────              ─────────────
 promote / seal ✅                                       WebhookInbox Hosting/PlatformBuilds
   └─ ONE signed POST ──(platform-build |──────────────▶│ verify HMAC
      bundle-publication)… and FINISH                    ├─ REGISTER  Hosting/PlatformBuilds/<version>
                                                         │            Hosting/Publications/<identity>/<source>
                                                         ├─ subscribers = Hosting/Deployment records'
                                                         │              pluginRepos[].isRegistrySource
                                                         └─ PUBLISH   repository_dispatch ─────────────▶ on: repository_dispatch:
                                                            meshweaver-framework-released |               types: [meshweaver-framework-released,
                                                            meshweaver-upstream-published                        meshweaver-upstream-published]
                                                                                                          → bake for the version → seal → POST memex
```

Where the pieces are: the POST steps in `main-cd.yml` and `node-repo-publish-bake.yml` (this repo);
the inbox watcher, registration and broadcast in the Hosting module's `PlatformBuildInboxWatcher`
(MeshWeaver.Plugins, `Hosting/Deployment/Source`); the broadcaster in `src/MeshWeaver.GitSync`.
`PlatformReleaseNotifyGuard.CoreDispatchesToNoRepository` refuses a dispatch SENDER in any workflow
under `.github/workflows` — there is no ledger — and
`UpstreamBuildGateGuard.TheLaneEndsByRegisteringWithMemex_AndDispatchesToNobody` pins the lane's call.

📅 *2026-09-12 — landed:* MeshWeaver.Plugins#1241 (merged 2026-09-03) wired the platform half; the
watcher registers `Hosting/PlatformBuilds/<source>` and handles `event: bundle-publication` (added
by Plugins#1274, made directed and non-reflexive by #1484/#1485 on 2026-09-07); every satellite
passes `webhook-url`/`webhook-secret` to the lane (the pins themselves are gone since #3842). NOT
landed at the time, by decision: core CD's `plugins-bake` stayed (maintainer, 2026-08-29: *"plugins is top level
— built with platform"*) — reversed by #6143 (policy `platform-module-deploy-separate`), which removed it — the second producer is deduplicated by the register's `IsRepeat` rule.
And since 2026-09-12 the platform broadcast itself is off by default (see the callout above).

**In flight, in this order (the contract is complete only when all have landed):** MeshWeaver.Plugins#1241
wires the platform half (broadcast + system identity + subscribers from the records) and is
observed firing before core withdraws its dispatcher (MeshWeaver#3185, this change); a Plugins
follow-up makes the watcher REGISTER the nodes named in (2) and handle `event: bundle-publication`
(register + `meshweaver-upstream-published`, dependency-scoped through the registry's package
`requires` graph so a publication cannot wake its own upstream); each node repository passes
`webhook-url` / `webhook-secret` to the lane when it moves its pin (the lane is RED, naming them,
until it does — a sealed publication memex was not told about is silent drift). Once Plugins receives
the platform event and publishes its own bundles on it, core CD's `plugins-bake` job is a SECOND
producer of the same publication and is removed — LANDED as #6143.

## Roadmap (agreed, in flight)

* **The one-workspace lane** — landed: one `build-workspace` job compiles the ledger's build subset
  as one graph; pack/tests fan out from it. The consumer half of #931 landed too —
  `ModuleUpdateDecision` compares the served bundle's framework identity, not the version alone.
  The producer half landed with #3211 — a bundle that cannot state what it was built against is
  refused at the packer, at the pack step and at the hand-over (see *A bundle states what it was
  built against — or it is not published*, above). The registry's own 400 in
  `ModulePublish.Validate` is **armed** as of 2026-09-05 (#3240) — it waited on every producer's
  lane pin having moved AND on a publish wave from each stating an identity, both measured before
  arming. Still open: pinning satellites' `MW_PLATFORM_REF` to the promoted set so keys survive
  core commits.
* **`pack-module`, `compile-check` and test verbs inside the tester** — the last runner-side
  `dotnet`/python uses move into the image the fleet already ships.
* **Self-hosted runners with a mounted git mirror + warm image store** (MeshWeaver#2926): bare
  mirror volume, `git worktree add` per run at the release ref, worktree deleted at job end.

* **The hand-over waits for the full source verdict** — landed with MeshWeaver#3878. The POST to
  the live registry moved out of the pack leg (where it fired while the run's sibling suites, the
  portal-host shards, the NodeType compile-check and the Tests-area gate had not reported) into
  `node-repo-module-publish.yml`, downstream of the caller's whole validation set. `pack` stages
  under `publish-mode: staged` and everything a downstream gate consumes stays exactly where it
  was — see [ModulePublicationGate](../ModulePublicationGate).

See also: [ModuleClosureAccounting](../ModuleClosureAccounting) ·
[ModuleOwnedSiblingsRide](../ModuleOwnedSiblingsRide) ·
[ModulePublicationGate](../ModulePublicationGate) ·
[ModuleVersioning](../ModuleVersioning) ·
[NodeTypeCompilation](../NodeTypeCompilation) · [PluginBuildContract](../PluginBuildContract) ·
[BuildProcess](../BuildProcess) · [InMeshBuildAndTest](../InMeshBuildAndTest).
