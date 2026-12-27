---
Name: Module Set Convergence
Category: Architecture
Description: One module set per mesh at a time — how a landing wave proposes the set, how boot adopts it, why the mid-wave window is bounded and observable, and what makes a half-landed wave a failure rather than drift.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M12 2v4M12 18v4M2 12h4M18 12h4"/><path d="M4.9 4.9l2.8 2.8M16.3 16.3l2.8 2.8M19.1 4.9l-2.8 2.8M7.7 16.3l-2.8 2.8"/></svg>
---

> 🚨 **Rule change, 2026-09-07 (maintainer) — see [Module Adoption Policy](@/Doc/Architecture/ModuleAdoptionPolicy).** A HELD module is no longer skipped at boot by a floor; the set records the generation that actually loaded, including a fallback to the previous one. Implemented in [PR #3661](https://github.com/Systemorph/MeshWeaver/pull/3661) (2026-09-08); the sections below describe the mechanism as it runs now.

Replicas of one deployment used to run **different module sets**, indefinitely, and nothing made
them converge. This page is the design that ends it: a mesh runs **one module set at a time**, a
landing wave is what moves it, and boot adopts what the mesh declares instead of reading a record
that is still moving underneath it.

Read [Modules](/Doc/Architecture/Modules) first for the landing lane itself — generations, the
per-module activation record, the process-local pin.

## The mechanism, corrected

Issue #3395 was filed as *"two NodeType compiles in ONE boot resolved different module sets, 15
seconds apart"*. That premise is **false**, and the correction matters because it moves the fix from
"find the race inside the process" to "there is no race inside the process".

**It is three processes, sixteen minutes apart.** Measured on the public instance, 2026-09-06: one
Deployment, three portal replicas, one image (`3.0.0-rc9.ci.7693`), started 11:33:39, 11:41:04 and
12:51:21 around a landing wave at 12:18–12:27.

| pod | started | pinned `MeshWeaver.Payments.Stripe` |
|---|---|---|
| `…-b8pfg` | 11:33:39Z | `MeshWeaver.Payments.Stripe@8f251f57` |
| `…-tqhzx` | 11:41:04Z | `MeshWeaver.Payments.Stripe@8f251f57` |
| `…-gqqg7` | 12:51:21Z | `MeshWeaver.Payments.Stripe@458afe55` |

Diffing `/tmp/meshweaver-pinned-modules/*/` across the three: **39 of 40 generations differed**
between the two older pods and the newest. The sidecar named the newest. Only
`MeshWeaver.Social@c000a138` was common to all three.

Inside one process nothing moves: `InstalledModulesFingerprint` is a mesh-scoped singleton whose
hash is computed once in its constructor, `InstalledModuleAssembly` registrations are made once at
`MeshBuilder.InstallAssemblies`, and `MeshNodeCompilationService.meshReferences` is a `Lazy<>`
composed once. What moves is **which process answers**. Those replicas share ONE NodeType node, and
a compile stamps the module set *it* resolved (`CompiledModulesHash` plus the per-assembly
`CompiledDependencies`). `Store/Order` compiled at 12:53:21 on the 12:51 pod; `Store/Plugin` at
13:09:01 on the 11:41 pod. Each replica then reads the other's stamp, `HasUsableBuild` /
`CompiledDependencies.FindMismatch` correctly calls the build stale *for its own environment*, and
rebuilds — so the pair ping-pongs. Where a replica's set genuinely LACKS a module the sources need,
the type does not merely rebuild: it FAILS. Healthy → failed, with no source change, which is
exactly the transition the readiness gate refuses for the whole startup budget.

**And there is a second, sharper shape the incident table cannot show.** A landing wave lands its
modules one at a time and moves each module's activation entry the instant that module's bytes are
down. A replica booting *in the middle* of a wave therefore pins a **torn** set — some modules of
the new wave, the rest of the old — a combination no wave ever produced and nothing was ever tested
against. That is the shape behind "a module that resolved fine fifteen seconds earlier".

## The rule

> **A landing wave does not move what the mesh RUNS. It stages bytes, and when the WHOLE wave is
> done it proposes ONE set. Boot loads the mesh's newest proposal — never its own read of the
> per-module activation record.**

Everything below follows from that one sentence. In particular: **every replica that boots between
two wave completions loads identical bytes**, and no boot can observe a half-landed mix at all.

The stamp stays **one per NodeType**. Fanning `CompiledModulesHash` out per environment was
considered and rejected: it makes the divergence permanent and moves the cost into every read of
every build record, when the divergence itself is what has to go.

## The authority

`ModuleSetStore` (`src/MeshWeaver.PluginCatalog/ModuleSet.cs`) — records under
`modules/sets/` on the deployment's shared volume, beside the module folders they name.

| Record | File | Written by | Says |
|---|---|---|---|
| `ModuleSet` | `<sequence:D9>-<id16>.proposed.json` | the landing wave that completed | "the mesh's module set is N: {module → generation}" |
| `ModuleSetAdoption` | `<sequence:D9>-<id16>.adopted.json` | the first process that BOOTS onto it | "a replica is serving set N" |

- **`Proposed`** = the highest-sequence proposal. This is what a boot loads.
- **`Current`** = the highest proposal that also carries an adoption record — *the mesh is on
  generation N*, as opposed to merely having declared it.
- **`Id`** is the content id: lowercase hex SHA-256 over the ordinal-sorted `name@generation` pairs.
  Two sets with the same id activate the same bytes.

**Why a file and not a mesh node.** Boot is the first reader, and boot runs before the DI container,
before any storage provider is registered and (on PG) before a connection string has been validated
— the same reason the activation record is a file. The set also cannot drift from the DLLs it names:
the landing service writes both onto the same volume.

**Why immutable and monotone.** Each record is written ONCE and never modified, never renamed over.
That removes both defects the activation record was split to remove (#2090/#2189): there is no
read-modify-write to lose an update, and no replace-in-place for a concurrent reader to open into.
`ModuleSetStore.WriteOnce` renames with `overwrite: false`, and a loser whose bytes are identical
treats the refusal as success.

**Conflicts are resolved, not absorbed.** Two replicas can complete a wave at the same instant and
each write sequence N+1. Both files survive, so every reader must resolve the tie the same way
without coordinating: **the ordinally smallest `Id` wins**, and the conflict is REPORTED. Nothing is
lost — a proposal is derived from the activation record, never from the previous proposal, so the
next wave's sequence N+2 carries everything both replicas landed.

**…and a conflict is DECIDED once, not re-decided on every boot (#3656).** The winner is a pure
function of the records, so the loser has no further job the moment anything has read the pair: it
cannot be adopted (`Read` matches an adoption against the WINNER's id), it is not in the GC's
reference set, and the landings behind it ride the next wave whether it survives or not. What it
did do while it survived was make the conflict re-detectable forever — `Prune` only reaches BELOW
the current set, so a duplicate at the newest sequence outlived every pass, and every pod's sweep
re-read it and re-reported the same decided conflict on every boot. The modules GC now retires the
loser (`ModuleSetStore.PruneDuplicateProposals`, gated on the same fail-closed read-fault counter
as every other removal), reporting it once, where it is decided. A record whose id cannot be READ
makes the winner unknown, so nothing at that sequence is retired — the one thing this must never do
is delete the record the mesh resolves to.

**The reader decides from the NAMES and opens only what the decision needs.** Every record's name
carries its sequence and set id (`<sequence:D9>-<id16>.proposed|adopted.json`), so one directory
listing determines the newest proposal and the newest adopted set; `ModuleSetStore.Read` then opens
the proposal files of those two sequences and the one adoption record — nothing else. 🚨 Measured
on the public instance, 2026-09-08: 687 records had accumulated under `modules/sets` (the GC that prunes
them had been fail-closing — see [GC must see the set](#gc-must-see-the-set)), the previous reader
opened every one on every call, and on Azure Files that took 10 s — inside
`pending_module_activation`, the health check the startup probe asks every 10 s with a 5 s
timeout. No new pod could pass the probe; the 8059 rollout sat for hours on two ageing replicas and
KEDA could add nothing. A record no decision depends on is neither read nor reported: a corrupt
superseded record is `Prune`'s to remove, not the reader's to announce on every probe, and the
conflict notice names only the sequences that were actually decided on (the historical
"proposed by more than one replica" lines that used to repeat on every boot are gone).

## The generation is the content address (#3656)

A module's generation directory leaf is `<name>@<16 hex of SHA-256 over the bytes the landing
writes>` — every file's module-relative path, its length and its bytes, ordinal-sorted by path.
Two landings of the same bundle therefore resolve to the **same directory**, and the second one
adopts what is there instead of writing a second copy.

**Why this belongs to convergence and not merely to storage.** The leaf used to be
`<name>@<8 random hex>`, and that is what turned a harmless simultaneity into a permanent
divergence. Every replica reconciles the same feed at boot and on every `ModulePublished`
broadcast, so two replicas deciding to land one published bundle at the same moment is the normal
shape, not a rarity. With a random leaf each wrote the *identical bytes* under a *different* name;
`GenerationsOf` reads the DIRECTORY off the activation record, so the set each derived named a
different generation for that module, and both were proposed at sequence N+1 with different ids —
a conflict about nothing. The cost compounded three ways:

- the loser's generation directory was left behind as garbage;
- the loser's `.proposed.json` sat at the mesh's newest sequence, re-read and re-reported by every
  pod's sweep on every boot;
- the two sets named different directories for identical bytes, so replicas on either side pinned
  different generations and the NodeType stamp ping-ponged — the #3395 symptom, re-created by the
  fix's own plumbing.

Measured on the public instance, 2026-09-08: **100 duplicate sequences, 687 set records, 843 generation
directories**.

With the content address the two landings are one landing: same leaf, same activation entry, same
derived set, and the second replica's `Propose` is the no-op it should always have been — no
conflicting record is ever written. A **genuine** conflict (two replicas landing different content)
still derives two sets and is still reported; the report is now about something that actually
differs.

Two consequences worth stating, because both look surprising until the rule is in view:

- **A bundle republished with identical assemblies is not a new generation.** Its version and
  framework identity move on the activation entry; the directory does not, because the bytes did
  not. What runs is what runs.
- **An existing directory is the right answer, never a collision.** The landing probes for it, and
  catches the rename that loses the race to another replica; it then refreshes the directory's
  timestamp, which is what puts a generation nothing referenced a moment ago back inside the
  [#2303 grace window](/Doc/Architecture/Modules) before the activation entry references it.
  Sixteen hex characters, not the eight the random leaf used: a content address that COLLIDED
  would make a landing adopt somebody else's bytes, where a random one merely failed the rename.
  It also means no legacy `<name>@<8 hex>` directory can ever be mistaken for a content-addressed
  one — the lengths differ.

## Boot — converge, don't serve your own

`MemexConfiguration.ConfigureMemexMesh`, in order:

```
ModuleActivationSidecar.Read(moduleRoot)          // what has LANDED — a moving target
ModuleSetStore.Read(moduleRoot)                   // what the MESH runs — stable between waves
ModuleActivationBoot.ProjectOntoMeshSet(...)      // the convergence
ModuleActivationBoot.ComputeEffectiveModuleEntries(...)
ModuleGenerationPin.PinnedLoadPath(...)           // unchanged (#2509); the PREVIOUS generation is pinned lazily
MeshBuilder.InstallModules(...)                   // the set's generation, or the previous one when that cannot load (#3649)
ModuleSetStore.RecordAdoption(...)                // AFTER the install — records what LOADED, see below
```

`ProjectOntoMeshSet` has three rules, and each is a deliberate refusal to guess:

- An enabled entry whose module the set names loads **the SET's generation**, even when the entry
  has since moved past it. That is the convergence.
- An enabled entry the set does **not** name is **landed but unproposed** — a wave that has not
  completed. It is deferred, loudly, and activates at the first restart after the wave proposes.
  Adopting it is exactly the independent per-replica pin this design removes; adopting *half* a wave
  is the torn set.
- A **disabled** entry passes through untouched. An uninstall deletes the folder, so honouring it is
  not optional and never waits for a set.
- The entry's **`PreviousDirectory`** — the generation boot falls back to when the set's does not
  load here (MeshWeaver#3649) — travels with it onto the set's generation, and is dropped only when
  it names that very generation (the mid-wave shape: the entry moved to D with the set's G as its
  fallback, so G is the head now). A fallback that names an *older* generation than the set's — a
  landing that carried it forward past a displaced generation measured unloadable — is kept, and is
  exactly what boot runs if the set's generation does not load either.

🚨 **One degradation, and it is reported.** The set can only pin what is on the volume. If the pinned
generation's bytes are gone — a replica on the PREVIOUS platform build sweeping by the entries alone
during this change's own rollout, a manual deletion, a partial restore — the two candidates are "run
the generation the entry names" and "run nothing", and running nothing is the *worse* half of #3395:
a missing module is what turns a healthy NodeType into a failed one. So the projection falls back to
the entry and says so on its own channel (`onSetGenerationMissing`, separate from the deferred one,
because that one means "running on no replica" and this module IS running). The next completed wave
re-proposes a set whose bytes exist, and the state is unreachable once every replica sweeps with the
GC change below.

A deployment with **no** set records — every deployment until its first wave after this change —
gets the list back unchanged. Pre-#3395 behaviour, byte for byte, is the migration path; the first
completed wave proposes sequence 1 and the mechanism starts.

**Adoption is recorded after `InstallModules`, not after the read.** The claim is *"this set is
running"*, not *"this set was read"* — a boot that dies earlier must not close a convergence window
it never entered. And since MeshWeaver#3649 the claim says *what* is running: the adoption record
carries `Generations` — the set's generation for every module that loaded as proposed, the
**previous** generation for every module the loader fell back on because the set's does not load on
this platform — and the stand-in `@image` (`FallbackModule.ImageBaselineGeneration`) for a module
running the image-shipped copy because no landed generation loads (MeshWeaver#3735; the stand-in
is not a directory name, so the GC that reads this record reclaims nothing on its account).
`ModuleSetIndex.RunningGenerations` reads it back, `FallbackGenerations` lists the
difference, and `ModuleSetStore.Describe` names the modules that run a previous generation, so the
boot line and the status surfaces say what the mesh runs and not only what it proposed. The
proposal itself is unchanged — a wave proposes what it landed; whether that loads is measured at
every boot, so a replica on a newer platform where the set's generation *does* load adopts it
(rule R3).

## The window, and why it is bounded

A running process cannot adopt new module bytes; restart-as-activation is the model and this design
does not change it. So there IS a window in which replicas genuinely differ, and the design's job is
to make it **short, singular and visible** rather than open-ended and silent.

| | before | after |
|---|---|---|
| replicas booting between two waves | each pins its own snapshot | **identical set** |
| a replica booting mid-wave | a torn mix | the previous complete set |
| distinct sets across a 3-pod rollout | up to 3 (measured: 39/40 generations apart) | at most 2, differing by exactly one wave |
| the window's end | unobservable | `ModuleSetIndex.ConvergencePending` flips false |

`ConvergencePending` is the window stated positively: **the mesh has proposed a set no replica has
booted onto yet.** It opens at the wave's proposal and closes at the first restart. A user hitting an
old replica during it is hitting a replica running the mesh's *previous* set — one coherent set, not
a torn one — and every pod says which set it is on:
`ModuleSetStore.Describe` on the boot line and on `PendingModuleActivations.Read().MeshModuleSet`,
with the per-pod half unchanged from #3417 (`Degraded` on `/health`, naming the modules).

## A half-landed wave is a failure, not drift

A wave that dies before it proposes **proposes nothing**. Three consequences, and they are the
answer to "what breaks it":

1. **The mesh stays on the set it was on.** Nothing half-landed is ever adopted, by anybody. There
   is no drift to detect, because the state that used to drift is no longer reachable.
2. **The modules whose bytes DID land are named.** `ModuleActivationReport.Deferred` carries them,
   and `Describe()` says *"N module(s) have landed but are in NO proposed module set — the landing
   wave that brought them has not completed, so they are running on no replica and a restart will
   not change that"*. Compare with the old behaviour: those modules ran on whichever pods happened
   to boot after their own landing and not on the others, and every surface reported `Healthy`.
3. **It is a THIRD state, never folded into "pending".** "Pending" promises that a restart activates
   this. For a deferred module that promise is false — boot loads the mesh's set and the module is
   not in it — and a restart prompt no restart can clear is the same lie as a green tick over a gate
   that never ran. The same rule already separates HELD entries and missing bytes.

The next completed wave supersedes it: the proposal is derived from the activation record, so
whatever the dead wave landed rides the next one.

## GC must see the set

🚨 The convergence deliberately pins an **older** generation than the activation entry while a
wave's landings wait to be proposed — and that older generation is what every running replica
LOADED. `ModuleLandingService.CollectGarbage` therefore unions
`ModuleSetStore.ReferencedGenerations` (both retained sets) into its reference set. Without it the
sweep would reclaim the very bytes the whole mesh is executing: the 2026-08-27 outage, from the
other side. A set directory that cannot be read counts as a read fault for the same fail-closed
reason the entries do.

🚨 Two more references since MeshWeaver#3649, for the same reason: every entry's
**`PreviousDirectory`** — the generation boot falls back to when the head one does not load here,
which for a Store-only module is the only generation that runs — and the **running generations**
the current set's adoption recorded (`ReferencedGenerations` includes `RunningGenerations`). A
sweep that trusted the head pointers alone would reclaim the generation a replica is executing
because a newer one exists that cannot load — the shape #3649 removes.

The same pass prunes set records below the CURRENT set — never below the proposal, which would take
the mesh's own generations out of the reference set.

## Where a wave ends

Exactly two lanes land modules, and each proposes at its own completion:

- `RegistryUpdateReconciler.ReconcileModules` — the auto-update wave, after its per-package
  `Concat` completes. Deliberately outside the `Concat`: proposing per module would publish every
  intermediate combination as a set the next boot could adopt.
- `CatalogLayoutAreas.InstallOrUpdateCore` → `WithModule` — an interactive or default install. A
  one-package install IS a wave, and a wave that does not propose never activates.

…plus the registry's publish endpoint (`PluginBundleEndpoints`), because a `ShelveModule` landing
also writes an activation entry: a HELD module is skipped at boot by the platform-floor gate exactly
as before, but it must still be IN the set for the boot after a platform update to be able to load
it, which is the whole shelf contract.

All three propose on the landing service's cap-1 IO pool, so a proposal never observes a landing
halfway through. The two CONSUMER lanes propose through `ModuleDependencyFloor.ProposeChecked` →
`ModuleLandingService.ProposeCheckedModuleSet(installed)`, which holds back what an unmet
dependency floor concerns (next section); the registry's publish endpoint keeps the unchecked
`ProposeModuleSet()`, because its shelf is a warehouse filled one CI upload at a time, in no
dependency order, and the bytes it carries are judged by each consumer's own wave. Idempotent: a wave that landed nothing derives
the set that is already proposed and writes nothing — which matters because the reconcile runs at
EVERY boot and normally lands nothing.

None of them can fail its lane. A proposal that cannot be written leaves the mesh on its previous
set — every replica still agrees with every other one — and the next wave proposes again.

**How an existing deployment starts.** The reconcile's wave-end proposal IS the bootstrap: the first
pass after this change derives sequence 1 from the activation record as it already stands and the
mechanism is live from the next boot. Deliberately not done at boot, and deliberately not by every
replica: several replicas bootstrapping at once, mid-wave, would each derive a different sequence 1.
Until it happens, a deployment with no set records gets the activation list back unchanged.

## A set must meet the floors its packages declare (#6067)

A package declares what it needs in `PluginContent.requires` (`AI@^1.20.0`). Until #6067 nothing
compared that range with what LOADS: `PackageDependencyGraph` reads the id half for install
ORDER and nothing else. Measured on the control instance, 2026-10-04: Hosting required
`AI@^1.20.0`, the AI module the set loaded was the 1.19.4 build, and Hosting's sources threw
`MissingMethodException` on every PR review in the fleet — with no surface saying the set was
inconsistent. (The AI entry there was also mislabelled `1.20.1`, which is the other half of #6067
and is fixed where the label is made: [Modules](/Doc/Architecture/Modules) → "A module's bytes
carry ONE version label".)

**The rule (#9295): a package whose requirement is not met holds back itself and what depends on it.
Everything unrelated in the wave is proposed.** `ModuleDependencyFloor.Unmet(installed, landed)` pairs
every install record's `requires` with the dependency's landed, enabled, versioned activation entry
(through the dependency's install record's `module`, else the entry's `<source>/<package>` path) and
keeps every pair outside its range. `ModuleSetPlan` then decides what stays, by three rules applied
until nothing changes any more:

| | What stays on the generation the mesh runs |
|---|---|
| 1 | A module whose own package has an unmet requirement. |
| 2 | Every module that requires a held package, also through a package without a module. |
| 3 | Every dependency whose new version does not work with something that keeps running, when the running version does. |

Rule 3 is about versions that stay. A held module keeps its CURRENT build, and that build has
requirements of its own; a package without a module is live already. If either works with the dependency
that runs and not with the one that would replace it, the dependency stays too, and rule 2 then applies to
whatever requires it. A requirement that the running set does not meet either holds no dependency back:
moving makes nothing worse there.

What a running build requires is read from the set that proposed it (`ModuleSet.Requirements`), because the
install record describes the newer build by then. A set written before that field existed does not say.
There the versions that run together count as working together, and a later build of the same major
serves them.

What the rules guarantee:

- **The set is consistent in itself.** Nothing that moves requires something held back, and what stays works
  with what moves wherever it did before.
- **A boot never loses a module it had.** A held module keeps the generation the newest proposal names. A
  module that no proposal names was not in any boot from the set, and is left out until its requirement is met. Where no
  set was ever proposed, a held module keeps the generation its landing displaced. Two cases remain in which the running
  generation cannot be named: a set record that cannot be read, and a first proposal that would leave out a
  module running in this process. Then nothing is proposed, and an Error says so
  (`[ModuleSet] NOT proposing a module set, a running module would be lost`).
- **Replicas agree.** The plan is computed from records all replicas share, in no particular order, and
  planning again on its own result answers the same set. As before, boots load the newest PROPOSED set, so
  replicas whose images judge a wave differently still run one set.

**A hold can last for weeks**, so three things have to stay true for as long as it does:

- **The clean-up keeps the held build.** The GC counts every generation the newest and the adopted set name as
  referenced, whatever its age, and deletes nothing when a record is unreadable. The shared store is never swept
  of module generations. The set also records each version (`ModuleSet.Versions`), because the landing record
  that stated it is retired while the module is still held.
- **A platform roll within the major loads it.** Should the new platform refuse the held build all the same, the
  build that landed meanwhile is measured next, then the image's copy, so the module is not absent while a build
  that loads lies on the volume.
- **After a MAJOR roll nothing held comes along.** Every major has its own tree and loads only its own builds, so
  each module has to land again. Until it does, the boot logs `[ModuleActivation] N module(s) ran here on
  platform major M and do NOT run on this one`, by name, and the activation report carries the same line.
  `Modules:Required` keeps a new replica unready until the modules it lists run, and the old replicas serve until then.

**The default install follows the same rule.** A package the pass cannot clear (a gate refusal, an ownership hold,
missing parameters, an unreadable record) holds back its own newly landed module and what requires it, by rules 1
to 3, and the rest of the selection is proposed. One whose landed build already runs holds back nothing. Before
#9295 a single such package withheld the whole proposal: measured on one instance on 2026-12-24, every
replica of a roll withheld its proposal, and the next lane that tries came five hours later.

**Where a hold is shown.** Every judged wave records its holds in `modules/sets/held.json` (`ModuleHold`): the
module, the held and the running version, the package that holds it, the requirement, and since when. The package's
card in the catalog says it in one sentence with what ends the hold, and so does the activation report
(`ModuleActivationReport.Held`), whose sentence the health check prints when it is degraded. A hold alone does not
degrade it: the module runs. The file is a report only: no boot and no wave reads it to decide anything,
and a row counts only while the newest set still names another build than the one that landed.

🚨 **One package that nobody updates can hold back a major version.** If AI 5 lands and an installed package
still requires `AI@^4`, AI stays at 4 and so does everything that requires AI, until that package is updated
or uninstalled. The log names it. Before #9295 the same case refused the whole wave for a package without a
module, and moved AI under a module that does not work with it.

**Why.** On 2026-11-23, OpenAI's record on the control instance required `AI@^4.1.0` while the landed AI was
4.0.13, and every proposal for two hours was refused, so unrelated providers stayed off the mesh. Since then
a package with a module held only itself back. A package WITHOUT one still refused the whole set, for as long as
its requirement stood, and nothing checked whether the build that was kept works with the rest of the wave.

🚨 **A standing hold is logged ONCE per change (MeshWeaver#6192, 2026-12-19).** A replica on
an older platform meets the same unmet requirement on every wave until it rolls, and an Error on every wave was at least 2,700
lines a day on one instance's three pods. The landing service remembers each fact by its sentence
and the platform identity (`ModuleSetRefusalLogMemo`): the first sighting is logged at its level, the
same fact on later waves at Debug. A new dependent, requirement, loaded build or
platform is news again, and so is a hold that cleared and came back. "Cleared" means a pass
that JUDGED that dependent's record no longer finds it (a lane whose record read did not include the
dependent says nothing about it, and the unchecked registry-publish proposal judges nothing).

🚨 **The line says what ends the hold, and only a proven wait is not an Error (MeshWeaver#10142).**
Each case has its own message template, because instance telemetry reports the template of an Error and never the
sentence. The signature alone then says which case an instance nobody can read is in:

| Case | Level | Template starts with | What ends it |
|---|---|---|---|
| A module is held for its own requirement | Warning | `[ModuleSet] HOLDING BACK module … its floor is not met` | the dependency lands |
| A module is held because it requires a held package | Warning | `[ModuleSet] HOLDING BACK module … too` | the other hold ends |
| A dependency is held for something that keeps running | Warning | `[ModuleSet] HOLDING BACK module … stays on the build that runs now` | that package moves |
| A package without a module; the dependency's install record holds a version that meets the requirement and needs a newer platform (`HeldUpdate`) | Warning | `[ModuleSet] WAITING for platform …` | the platform roll, and an update by hand after it when its policy is not automatic |
| A package without a module; the dependency updates by itself, and its install record names a version that meets the requirement: held for a platform that runs by now, held for another reason, or installed while its module has not landed yet | Warning | `[ModuleSet] WAITING for an update pass` | the next update pass that brings that version in |
| A package without a module; the dependency is behind and its update policy is not automatic | Error | `[ModuleSet] an installed package's dependency has to be UPDATED BY HAND` | somebody updates the dependency |
| A package without a module; the dependency is ABOVE the required range | Error | `[ModuleSet] an installed package has to be UPDATED` | an update of that package |
| A package without a module; the dependency is behind, and no record says why, or its install record holds a version that meets the requirement and needs a package that is not installed here | Error | `[ModuleSet] an installed package's requirement is NOT met` | the sentence says which: somebody updates the dependency, or installs the package it needs; or uninstalls the package that requires it |

**After a roll the first wave always meets holds that the new platform has just ended** (MeshWeaver#10374): the
records still say *"needs platform ≥ X"* until the next update pass installs those versions. Such a hold no longer
waits for a platform, but it is a wait: until 2026-12-27 it was reported as an Error on every installation that
rolled with a package behind it. The other waits of an update pass come from the registry handing a module over
separately from its listing, so an install record can be ahead of the module that landed.

A package without a module has no `ModuleHold`, so its unmet requirement is recorded in `modules/sets/unmet.json`
and shown by the activation report (`ModuleActivationReport.UnmetRequirements`), with since when and what ends it,
for a wait and for a real case. A wait that lasts is visible there by its start. A row counts while the landed
version it was judged against is still the landed one.

Pinned by `AnUnmetRequirementHoldsBackOnlyWhatDependsOnItTest` (each guarantee, and all of them over generated
package graphs), `ADependentWhoseFloorIsUnmetHoldsItselfBackNotTheWaveTest`, `AModuleSetRefusalSaysWhatEndsItTest`
and `AStandingModuleSetRefusalIsLoggedOncePerChangeTest`.

**The same holds when the dependency is not here at all.** A version check has nothing to compare then,
so a dependent whose required package was installed, but whose module never landed, used to be proposed
without it and failed to link at the next boot. `ModuleDependencyFloor.MissingOnLine` reports it, and the
dependent stays on the generation the mesh runs until its whole dependency set is there: *"package 'X' is
MISSING its module: no copy of 'Y' is landed here"*. A module the image ships, a content-only package and
a package without an install record are not reported, and neither is a dependent without a module.
**The way past a hold:** land the named package (install or update it), or uninstall the dependent. The
mesh keeps running the held modules as they are meanwhile, and nothing unrelated waits.

**Why the proposal, and not boot or the per-module landing.** The proposal is the one step that
moves what the mesh runs (the rule at the top of this page), so it is the one place a set can be
judged as a whole. A per-module landing would judge a half-landed wave — a dependent landing a
moment before its dependency is the normal shape of a wave, not a fault. Boot would need the
install records, which live in the mesh it has not started yet, and could only refuse to start.
🚨 **The proposal is not the only gate, and it was not enough on its own.** On 2026-10-04 a package's
SOURCES moved onto an unmet floor without any module landing at all — Hosting 1.56 (`AI@^1.21.0`)
was GitSync-imported and compiled against the loaded AI 1.20.4. The same floor is therefore also
checked on the import, against the LOADED dependency, and a module that fails it is declined there
([Module Sync Per Manifest Hash](../ModuleSyncPerManifestHash) → rule 1b).

🚨 **A third lane moved a record onto an unmet floor: the installer, updating from the registry (#6192).**
Measured on the control instance on 2026-10-10/11: Governance auto-updated to a version declaring
`Essentials@^1.12.0` while the Essentials module that ran was 1.11.26 (Essentials' partition is
kept by a sync source, so its module lands with the seal, later than the registry serves the
dependent), and AppleWeather to one declaring `AI@^1.27.0` beside AI 1.26.2. The install records
then stated floors the running dependency did not meet, and this check refused every wave on the
deployment — `[ModuleSet] NOT proposing the landed module set`, logged on every reconcile of every
replica, 4,204 lines in one night — until the dependency's module landed. Neither dependent ships
a module of its own, so no module-lane rule could withhold it: the UPDATE has to be held.
The install orchestrator (`CatalogLayoutAreas.InstallOrUpdate`, which the boot install, the
unattended apply and a click on Update all go through) now reads the candidate's `requires` against
the LOADED dependency (`PackageDependencyFloorGate`, the same `ILoadedPackageModules` reading the
import uses) before an update over an existing record: an unmet one is held — nothing fetched, the
installed version and its record unchanged, `heldUpdate` naming the requirement, the module that
runs and its version — and the first pass after a satisfying dependency is loaded applies it.
`PackageUpdateReconciler` asks the same question before it raises a reminder, so a held update is
not offered either. Not gated: a re-install of the recorded content, a sync-owned partition (its
import applies rule 1b, and the record must adopt what the owner landed), and a FRESH install. The
fresh install is not safe by this rule — a dependency installed earlier in the same closure is
landed, not loaded — it is left out because the image ships its own copy of the platform modules
and the registry is routinely ahead of it, so refusing on the loaded reading would fail a new
instance's first boot for every default package above that copy. It is still caught here, at the
proposal. The reading is also per process: while replicas run different generations, one that runs
a satisfying dependency applies the update for all of them, the same limit as the import's rule. Which installer lane moved the
two records was not read from the logs; all of them go through the orchestrator. Pinned by
`PackageDependencyFloorHoldTest`; with the gate unwired the held arms never record a hold.

🚨 **The installer and the proposal now judge the SAME entry, and no reading is never "met" (#6192, reopened).**
Measured on memex.systemorph.com on 2026-10-31: a freshly started replica installed Chat 1.8.0
(`requires AI@^1.43.0`) at 03:16:12Z while the activation record landed `MeshWeaver.AI` at 1.42.3,
and from 03:16:57Z every landing wave on every replica was refused for it. Later candidates
(1.8.1–1.8.3) were held as designed, so the gate was wired, but it judged only the LOADED reading,
and a reading that answered nothing or faulted judged nothing and let the update through. Two
things changed. First, `PackageDependencyFloorGate.Evaluate` also judges the candidate against
the landed activation entry the proposal reads (`UnmetAgainstLanded` →
`ModuleDependencyFloor.Unmet`, over the install records with the candidate in its own record's
place), so an update is only admitted when the next proposal will accept it. Second, a loaded or
landed reading that answers nothing, or faults, HOLDS the update: the record's `heldUpdate` says
the requirement "could not be judged" and why, and the first pass whose readings answer decides
again. Not changed: a host with no module host at all, a candidate that declares nothing, a
dependency that is not on this mesh at all, and a fresh install. (A CONTENT-ONLY dependency was in this
list until 2026-12-25: see the next paragraph.) The registry MODULE lane
(`RegistryUpdateReconciler.AdoptChecked`) now plans each adopt first (`PluginBundleClient.PlanModuleAdoption`,
no transfer). Only a plan that LANDS is guarded: a newer version, a first landing, a repair, a
rebuild or a fallback recovery. The guard is the same dependency verdict plus a binding of the
judged listing to the exact planned bundle, by version, compared case-insensitively. A declined
landing downloads nothing; it does not ride the adopt's policy seam, which several of those paths
bypass. An unchanged module pays no guard reads. The lane had landed Chat's module 1.8.2 at 08:22Z
beside AI 1.42.3 while Chat's content update was held for that same requirement. A broadcast whose
package listing cannot be read declines rather than landing unjudged. The landed reading is taken
WHOLE (`ModuleLandingService.GetCheckedActivation`): a corrupt record that drops the dependency
holds, as the proposal refuses it. A hold decided on the landed entry says so ("is landed at …;
updates once a satisfying build is landed"), since a satisfying build may already be loaded.
Pinned by
`ADependencyUpdateIsJudgedAgainstTheLandedSetTest`. Which of the two readings let the 03:16 install
through, an empty or faulted loaded reading or an image copy reading newer than the landed
entry, was not read from that replica's logs; the change closes both.

🚨 **A content-only dependency is judged on install exactly as on load.** The load of a NodeType judges a
requirement on a package without a module against the version that package's root declares on this mesh
(`NodeTypeDependencyFloorReader.JudgeContentOnly`). The installer did not, so the two disagreed. Measured
2026-12-25: `Governance` was updated from the registry to a version requiring `Store@^4.3.0` while the mesh
held Store 4.2, whose own update waited for a newer platform. The record said installed, and every replica
then refused to load any of its types, among them a control plane other instances were waiting on.
`PackageDependencyFloorGate.Evaluate` now takes the same reading
(`NodeTypeDependencyFloorReader.FirstUnmetContent`) and holds the update; the installed version keeps
serving, and the first pass after the dependency has landed applies it. The GitSync import lane
(`ModuleSyncDecision.DeclineUnmetRequirements`) takes the same reading: the module is declined, and the
version the dependency had is recorded as the condition the next attempt waits for
(Systemorph/MeshWeaver#9390).

🚨 **The per-process limit has a COMPILE half, and it is closed (#6195).** The import and the
installer judge the floor where SOURCES are written; once one replica that meets the floor has
written them, every replica reads them — and a NodeType's hub is placed on whichever replica asks
first. Measured on memex-cloud on 2026-10-28: Hosting 1.73 declares `AI@^1.40.0`; the outgoing
generation ran AI 1.39.8 (its own import declined Hosting on that ground every ten minutes for
hours); during the 04:49–04:57Z roll the `Hosting/Deployment` and `Hosting/PlatformBuildInbox`
hubs (and nine more Hosting types) were placed on those replicas, compiled the stored sources
against AI 1.39.8 and failed with `CS0246 FillOutcome` / `CS0103 NodeDescriptions` / `CS0103
FillResult` — members AI 1.40 ships. That verdict was stamped `Error` on the ONE record every
replica reads; the reboot watchdog declared the instance WEDGED at 05:16Z, and only the next roll's
boot bake (05:21Z, `BatchBake: Hosting/Deployment → Compiled`) cleared it. The compilation service
now asks `INodeTypeDependencyFloor` (PluginCatalog's `NodeTypeDependencyFloorReader`: the partition
root's `content.requires` against the LOADED modules, the same `PackageDependencyFloorGate` rule)
before it reads, emits or loads anything. An unmet floor ends the attempt with
`DependencyFloorUnmetException`, an availability non-verdict: the record goes `Unavailable`, never
`Error`; the type is not parked; and the last good build — the one a satisfying replica compiled —
keeps its coordinates. Abstains on everything it cannot judge (no module host, a root declaring
nothing, no loaded version, an unreadable range or root). The rule has two entries, and both are
held to it. A COMPILE (`CompileAndGetConfigurations`, `GetAssemblyLocation`) is one. The HYDRATION
of an existing build (`GetConfigurationsFromExistingAssembly`) is the other: it is how the contract
handler adopts a published or pinned build, and without the guard an older replica loaded a newer
build whose dependency members it lacks, and the reflection failure was stamped `Error`. The batch
bake's REPORTED outcome reads the same non-verdict predicate as its stamp, so an unmet floor reports
"not evaluated" and never `CompileError`, which would cascade `UpstreamFailed` to dependents. The
compile activity's failure line says "Compile NOT ATTEMPTED", never "Roslyn failed".

Because the floor sits on the ACTIVATION path, both of its reads stay off it. The package root is
read as PERSISTED, through the path resolver, and never through the root's own hub. A package root
is often an instance of a type its own package defines (`Store` is a `Store/Catalog`), and reading
it through its hub made a cold root's activation wait for itself until the read's budget ran out,
after which the floor was silently not judged. The loaded modules are read off the landing
service's maintained activation snapshot (`ServedLoadedPackageModuleReader`) rather than a volume
walk per call, which measured 7–9 s on the fleet's share. The snapshot can lag by its freshness
bound, and a lag only leaves a module unjudged; it never misjudges one, because a generation's
version never changes. The reading is BOUNDED and an expired bound abstains like a failed read: the
path resolver stays silent when its query loses the Initial snapshot and leaves recovery to its
caller, and nothing else encloses this read before Roslyn's own bound. The root comparison is
case-insensitive, as the resolver's own path matching is, so a reference spelled `hosting/Deployment`
is still judged against `Hosting`.

Three rules keep a below-floor replica from doing harm while the roll is mixed, and keep the type
recoverable afterwards. First, an instance activation on a replica below the floor never asks for a
SHARED recompile. A hydration refused by the floor, and a framework-stale build on such a replica,
serve the no-code-change diagnosis naming the unmet requirement and leave the record untouched. No
compile anywhere can give the ACTIVATING replica the dependency it lacks, and routing the refusal
through the unloadable-build self-heal rebuilt a healthy type once per cold activation. Second, the
owner's framework-stale kickoff skips a type whose floor its own replica does not meet, for the same
reason. Third, that kickoff treats `Unavailable` over a stale recorded build as SETTLED, like `Ok`
and `Error`. With the build's coordinates kept, the failed-verdict re-drive (no-build case only) and
the older-platform trigger (`Error` only) both decline such a record, so before this a type a
below-floor replica left `Unavailable` was rebuilt by nobody until a batch bake. Now the first owner
that meets the floor rebuilds it, and the instances' version-gated overlay re-binds on that write.
That holds even when the store already has bytes for the live framework and the re-evaluation
carries forward or is inconclusive. For an `Ok` or `Error` record that case is skipped, because the
instance-activation self-heal binds those bytes. That heal excludes `Unavailable`, so a skip would
leave the type on the overlay everywhere, and the record is rebuilt instead
(`DecideStaleBuildAction(recordUnavailable: true)`).

🚨 **The PLATFORM floor is judged by the same reading (#7467).** The package root also declares
`minMeshVersion`, the platform its sources were written against. A floor on the package lane
(`PackagePlatformFloorGate`) holds an install or update, but once a replica on a newer image has
synced the sources, a replica still on the older image compiled them anyway. Measured on memex-cloud
on 2026-10-26: core added `BuildHostsBlock.PullIdentityClientId`, Hosting started reading it, and
pods on the older image failed with `CS1061` on exactly that member. `NodeTypeDependencyFloorReader`
now judges the root's `minMeshVersion` FIRST, with the one platform-floor rule (`PlatformFloor.Evaluate`
against the running platform). A floor above it ends the attempt before Roslyn with the sentence
*"package X requires platform ≥ N; this instance runs M"*, and the record is stamped `Unavailable`
with that reason — the same non-verdict, the same entries, the same recovery as an unmet `requires`.
This changes WHEN the root is read: the platform floor needs it whatever modules the process loaded
(an older image is exactly the replica with nothing newer loaded), so the root is now read on every
process whose running platform CAN hold a floor. A source build (`-dev`) or an unknown running
version can hold none (`PlatformFloor.CanHold` is false), so those processes still skip the read.
The read is the same persisted, bounded, path-resolver read described above; nothing new blocks.

Pinned by `AnUnmetDependencyFloorIsNotACompileVerdictTest` (with met-floor negative controls for the
compile and the hydration), `ABatchBakeBelowADependencyFloorFormsNoVerdictTest`,
`ACompileDependencyFloorReadsThePackageRootTest` (including a lower-cased reference and a silent
resolver), `ABelowFloorReplicaRequestsNoSharedRecompileTest`,
`AFloorRefusedTypeRecoversWhereTheFloorIsMetTest`,
`APlatformFloorAboveTheRunningPlatformIsNotCompiledTest` (floor above, equal to and below the
running platform, and a source build that never holds) and
`ContentKeyReevaluationTest.DecideStaleBuildAction_AnUnavailableRecordOnAStoreHit_IsRebuilt`.

**What it does not judge, deliberately.** A requirement whose dependency has no landed module here
(content-only, image-shipped, not installed) has no landed version to compare. A range it cannot
parse is unverifiable (`ModuleDependencyFloor.Satisfies` → null) and never refuses; the fleet's
shapes are all caret ranges (115 of 115 `requires` entries in MeshWeaver.Plugins), and `~`, `>=`,
`>` and exact versions are understood too. Choosing a different build of the dependency — for
example the image's copy when it is newer — was considered and not taken: a landed generation is
labelled by its PACKAGE version on its activation entry, while the image's copy has no activation
entry and only the version its image build stamped into the DLL, and nothing guarantees the two
schemes are comparable. Picking "the newer one" across them would be a guess presented as a rule;
refusing loudly names the fix instead.

**The cost, stated.** While a floor is unmet, every consumer wave on that deployment proposes
nothing — including modules unrelated to the unmet pair. That is the set rule applied
consistently (a set is proposed whole or not at all), and the Error lines name exactly which
dependency has to land to release it.

## Rejected alternatives

**Fan the stamp out per environment.** Rejected by the maintainer and by the shape of the problem:
it makes the divergence permanent and pays for it on every read of every build record. The stamp
stays one per NodeType and the sets converge instead.

**Seal the set at LANDING time rather than at wave completion + boot adoption.** A set sealed by the
wave has, by construction, no live holder: the replica that landed the bytes has not loaded them.
Any rule keyed on "is this replica on the mesh's set" would then answer *no* for every replica the
moment a wave finishes. Proposal (by the wave) and adoption (by a boot) are two records for exactly
this reason.

**Have a behind replica restart itself, or flip readiness so the rollout replaces it.** Both are
live options on top of this design and neither is taken here: (b) empties a pod that is serving
correctly, and both change deployment behaviour on evidence this change is the first to produce.
They become *decidable* now that "behind" is a named state with a bounded window rather than an
invisible one. 🚨 One of them was decided by #3478 — a process whose own validation REFUSES it now
publishes nothing at all, which is neither of these two: it neither empties a serving pod nor
replaces it, it stops a pod that will never serve from writing what it compiled. See
[Mesh Admission](/Doc/Architecture/MeshAdmission).

**Decline to write NodeType compile records while behind.** This is option (c) from #3395's open
item and it is now SAFE to build — the adoption record guarantees the mesh's `Current` set always
has a live holder, so the rule can never reach zero eligible writers — but it changes who compiles
and belongs in its own change with its own falsification. It is not in this one.

## Related

[Mesh Admission](/Doc/Architecture/MeshAdmission) ·
[Modules](/Doc/Architecture/Modules) · [Module Build Architecture](/Doc/Architecture/ModuleBuildArchitecture) ·
[Module Versioning](/Doc/Architecture/ModuleVersioning) · [Plugins](/Doc/Architecture/Plugins) ·
[Build Coordination](/Doc/Architecture/BuildCoordination) · [NodeType Compilation](/Doc/Architecture/NodeTypeCompilation)
