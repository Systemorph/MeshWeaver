---
Name: Dependency Major Upgrades
Category: Architecture
Description: How to cross a dependency's MAJOR version boundary here — the five things a green -warnaserror build cannot see, the differential method that replaces them, and the ledger of boundaries we have actually crossed.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2v6"/><path d="m15.5 5.5-3.5 3-3.5-3"/><path d="M5 12h14"/><path d="M7 12v4a2 2 0 0 0 2 2h6a2 2 0 0 0 2-2v-4"/><circle cx="12" cy="21" r="1"/></svg>
---

# Dependency Major Upgrades

The standing directive is to run the **latest** version of every library, at minimum current within
the minor line. A **major** boundary is the exception that needs a decision and a method, because it
is the one place where the compiler stops being a witness.

This page is the method and the ledger. [Dependency Licensing](../DependencyLicensing) covers which
licences may be adopted at all; this page covers how to cross a boundary once the licence is clear.

## Why a major is different here

A clean `dotnet build -c Release -warnaserror` is the normal standard of proof in this repository.
For a major bump it is close to worthless, for five independent reasons:

| What a green build cannot see | Why |
|---|---|
| **In-mesh source** | Every `.cs` stored in a mesh node — NodeType `Source/*.cs`, Scripts, layout areas — compiles at RUNTIME in the portal. A NodeType's `configuration` lambda is C# inside a JSON string, invisible even to `grep --include='*.cs'`. |
| **Authored CONTENT** | A parser bump changes how *data already in the tree* is read. Nothing compiles that data, so nothing fails when it starts parsing differently. |
| **The satellite repositories** | `MeshWeaver.Plugins` has **no `Directory.Packages.props` of its own**. Its `src/Directory.Packages.props` IMPORTS core's, at the commit named by `MW_PLATFORM_REF`. A one-line edit here therefore chooses what *another repository* compiles against — and core CI is green by construction, because nothing here references what broke. |
| **Behaviour behind an unchanged signature** | The shape no surface detector can see. The method below attacks it with a corpus and with the library's own compatibility baseline, not with a diff. |
| **Rules an ANALYZER would have enforced** | A new major can ship analyzers — and your build may never load them (`ExcludeAssets`, `PrivateAssets`, a suppressed `/analyzer:` argument). Then the build is green about nothing: the rules were never evaluated, and the green reads exactly like a pass. The instrument matters as much as the question — a static `-getItem:Analyzer` misses every package analyzer; see step 6. |

🚨 The `Satellite package pins (removal declared)` gate does **not** cover this. It fires on a
`PackageVersion` being **removed**, not bumped — a bump keeps the `Include` and so never trips it.
The satellite reads a bump only when somebody moves its pin, on another day, in another pull
request.

### A MINOR sweep can break the satellites too — a pin below core's own resolved graph

The satellite blind spot is not limited to majors. `CentralPackageTransitivePinningEnabled` is
unset, so a `PackageVersion` governs only the projects that reference the package **directly**;
everywhere else the highest floor in the graph wins. Measured after the minor/patch sweep #7206:
it moved `ModelContextProtocol.Core` to 2.3.0 (referenced by `MeshWeaver.Hosting`), whose nuspec
requires `Microsoft.Extensions.AI.Abstractions >= 10.11.0` — while the pin stayed at 10.8.3 and the
`ModelContextProtocol` / `.AspNetCore` pins stayed at 2.2.0 (which pin `.Core` **exactly**). Core
built green: nothing in core references the lifted package directly. MeshWeaver.Plugins, built with
`-p:MeshWeaverRoot=<core main>`, failed restore — `NU1605` in `MeshWeaver.AI` and
`NU1107` in `MeshWeaver.Mcp`.

Why the sweep left the rest behind: a pin consumed **only** by satellites is invisible to core's
Dependabot, which updates what core's own projects reference. So the family split exactly along the
repository boundary. Two guards in `PackageFamiliesMoveTogetherGuard` now hold it:

- **Named families** `ModelContextProtocol` and `Microsoft.Extensions.AI` must agree on one base
  version, like Roslyn, NuGet, Aspire and Rx before them.
- **`NoPinSitsBelowWhatThePlatformGraphResolves`** reads the test assembly's own `.deps.json` (a
  closure that contains `MeshWeaver.Hosting`) and fails on any pin below the version that graph
  resolves. It is family-agnostic, so it also caught four `Microsoft.Extensions.*` pins left at
  10.0.12 while their siblings moved to 10.0.13. It compares the FULL NuGet version
  (`NuGetVersionComparer`), so a pin at `1.0.0-preview.1` under a resolved `1.0.0` or
  `1.0.0-preview.2` is a downgrade too; only family alignment works on base versions. Its
  denominator is the incident edge itself (both `ModelContextProtocol.Core` and
  `Microsoft.Extensions.AI.Abstractions` must be in the graph), never a count of pins found: the
  SDK drops a package from `.deps.json` when the shared framework carries it at an equal or higher
  version, so the same commit showed 47 pins on a developer host and 28 on CI's newer SDK.

The fix moves the whole chain together: the MCP SDK to 2.3.0, `Microsoft.Extensions.AI*` to
10.11.0, `OpenAI` to 2.14.0 (the floor of `Microsoft.Extensions.AI.OpenAI` 10.11.0) and
`System.ClientModel` to 1.15.0 (the floor of `OpenAI` 2.14.0), since the satellites reference each
of those directly.

## The method

Six steps, in order. Each produces a positive artefact; none of them can pass by returning nothing.

### 1. Measure the premise against the live registry

Never adopt a target version asserted by an earlier session, an issue, or a memory. Ask nuget.org,
and **gate the read on HTTP status AND byte count** — a failed request's empty body greps to zero
and reads exactly like "no such version".

🚨 **PRINTING the status and the byte count is not GATING on them.** Plain `curl -sS -o file -w …`
exits **0** on an HTTP 404, writes the error body into the output file, and prints a tidy
`HTTP=404 BYTES=14` that a hurried reader skims as evidence. That is this repository's own
"a verification step that cannot fail is not a verification step" rule, violated in the one place it
is being taught. Make the command *refuse*:

```bash
curl -sS --fail-with-body -o idx.json \
     -w "HTTP=%{http_code} BYTES=%{size_download}\n" \
     "https://api.nuget.org/v3-flatcontainer/<package-id-lowercased>/index.json" \
  || { echo "registry read FAILED — premise unmeasured, do not proceed"; exit 1; }
[ -s idx.json ] || { echo "registry read returned an EMPTY body — do not proceed"; exit 1; }
```

`--fail-with-body` turns a 4xx/5xx into a non-zero exit while still keeping the body to look at, and
the `-s` test refuses a zero-byte success. Measured while writing this page: a guessed path for Rx's
suppression file answered **HTTP 404, 14 bytes**, and a `grep -c` over that file scores **0** — which,
unguarded, reads as "zero suppressions, all clear".

### 2. Read the licence at the NEW major, not at the old one

A licence can change **at** a major boundary — that is exactly how `JsonPatch.Net` 5.0.0 moved
json-everything's published binaries to a maintenance fee, which is why the Aspire family is pinned.
Compare the `<license>` element of both nuspecs; a change is a **stop-and-report**, never a call to
make alone.

```bash
curl -sS --fail-with-body -o new.nuspec \
     -w "HTTP=%{http_code} BYTES=%{size_download}\n" \
     "https://api.nuget.org/v3-flatcontainer/<id>/<new>/<id>.nuspec" \
  || { echo "nuspec read FAILED — licence unread, do not proceed"; exit 1; }
[ -s new.nuspec ] || { echo "empty nuspec — do not proceed"; exit 1; }
```

🚨 The same trap as step 1, and worse here: an unguarded `grep '<license'` over a 404 body finds
nothing, and "no licence element" is easy to misread as "no licence change".

🚨 **The `Dependency licences` gate is a second opinion, not the first — and its count is a
DENOMINATOR you have to read.** `check-licenses.py` resolves licences from the **restored** dependency
graph in the local NuGet cache, so the "N shipping packages checked" it prints is however much *this
worktree happened to restore*. Run it after a full solution restore and it reports 257 here; run it
in a worktree that restored three projects and it reports a fraction of that and still says
"passed". Quote the number with the claim, and treat a small one as a partial sweep rather than a
clean one. It is also no substitute for reading the two nuspecs yourself: the gate answers "is every
restored package's licence acceptable", never "did THIS package's licence change at THIS boundary".

### 3. Diff the real public API, don't read the release notes alone

Release notes are a summary written by someone who was not thinking about this codebase — and they
can be actively misleading. Rx 7.0.0, 7.0.0-rc.1 and 7.0.0-preview.20 ship **byte-identical**
release bodies, an auto-generated cumulative changelog reaching back to 2021; most items people cite
as "new in Rx 7" actually shipped in 6.1.0.

So download both `.nupkg`s, extract the assembly for the TFM we actually resolve, and enumerate the
public surface of each with `MetadataLoadContext`. Sort, normalise away the assembly-qualified
version stamps (they otherwise dominate the diff), and `comm` the two lists.

The **removal** set matters first: check it against what this repository and the satellites actually
call.

🚨 **But "additions cannot break a consumer" is FALSE, and believing it is how a major audit misses
an entire break class.** Additions cannot break a **caller**. They routinely break an
**implementer**: a member added to an interface with no default implementation, or an `abstract`
member added to an abstract class, breaks every outside type that implements it — `CS0535` at the
dependent's next pin move, long after this repository went green. This page's own YamlDotNet entry is
an instance: 18.0.0 added `HasParseMethod` and `Parse` to `ITypeInspector` with no default
implementation, and that is the single declared breaking change of that major. It missed us only
because neither repository implements the interface.

So the addition set is **not** dismissible — partition it. Additions to *static* types, to sealed
types, and new overloads are caller-only and safe to skim. Additions of abstract or
default-less members to a type an outside assembly may implement are **removals in disguise**, and
get the same treatment: enumerate them, then search both repositories for implementers. (Core
carries the mirror-image obligation on its own surface — the
`Interface additions (implementers declared)` gate — for exactly this reason.) One more caller-side
trap that an addition can cause here: a new overload can make a dependent's `<see cref>` ambiguous,
`CS0419` under `-warnaserror`.

🚨 **Filter on accessor visibility, or the tool will invent removals.** `Type.GetMembers` with
`BindingFlags.NonPublic` returns non-public properties too, and a naive dump lists them. Doing
exactly that on Rx produced one phantom removal — `CurrentThreadScheduler.Time`, a property with no
public or protected accessor, which no consumer could ever have called — out of 138 such non-public
entries. Excluding them, the true removal count was zero. A removal you cannot call is not a removal.

### 4. Ask the library whether IT thinks it broke

Cheaper and stronger than inference, and routinely skipped. A package that sets
`EnablePackageValidation` with a `PackageValidationBaselineVersion` carries a machine-generated list
of every difference against that baseline, with a suppression entry for each one the maintainers
accepted. Read the suppressions: if none of them is a behavioural or core-API break, that is the
maintainers' own statement that the release is a packaging release.

🚨 **Read them per-TFM, and never summarise the list in aggregate.** Each entry carries a `Left` and
a `Right` naming the two *assets* compared, and a suppression list mixes baseline-vs-new comparisons
with cross-TFM ones inside the same package. Rx's 57 read as "all UI omissions" in aggregate, but six
of them name core types (`ThreadPoolScheduler`, `NotificationKind`) — and those six turn out to
compare `netstandard2.0` against `uap10.0.18362`, TFMs this repo never resolves. The question is
never "is the list clean", it is **"does any entry name the asset pair I actually resolve"** — which
`project.assets.json` tells you exactly (`compile` and `runtime` per package, per target).

Also check the ADRs: a change that *would* alter semantics but is still `Status: Proposed` has not
shipped, however much the release notes discuss it.

### 5. Run the change against the CORPUS, not only the suite

This is the step that finds behaviour changes behind unchanged signatures, and it is the one most
often skipped. It applies whenever the library *processes artefacts we store* — a parser, a
serializer, a formatter.

Build the *same* probe program twice — identical source, two project files differing only in the
pinned version — configured **exactly** as production configures the library. Run both over every
artefact in the tree the library actually processes, and emit one stable, hashed line per artefact.
Then diff the two outputs. A zero-line diff over a few thousand real inputs is a far stronger
statement than any suite.

🚨 **Control the instrument before believing its zero.** A probe that cannot report a difference
reports zero for the wrong reason. Two checks, both cheap:

- **Negative control** — count distinct hashes. If the corpus collapses to a handful, the hash is
  not discriminating and the zero is vacuous.
- **Positive control** — mutate one cell of one output file and re-run the diff. It must fire.

The same discipline applies to a *sweep* for a removed symbol: state the denominator. "Zero hits"
means nothing without "…out of N files that contain the thing I was looking near".

### 6. Build and run the full suites, and never re-run a red

Build every touched project and its dependents `-c Release -warnaserror`, one project per
invocation, and read a literal `0 Error(s)` plus an elapsed time that makes sense — a two-second
"Build succeeded" is an up-to-date no-op, not a build. Confirm the new assembly actually landed next
to the test binary, because a props edit that did not take reads identically to one that did — and
prefer hashing it against the downloaded `.nupkg`'s asset to reading a version string, since the
hash also tells you *which* TFM asset you resolved.

🚨 **If the new major ships an ANALYZER, prove your build actually runs it before you read the green
as evidence.** A package can ship analyzers your compilation never loads — wrong folder convention,
`ExcludeAssets`, a `PrivateAssets` default — and then a clean `-warnaserror` build says nothing
whatever about the rules that analyzer enforces. 🚨 **Read the csc command line, not a static
item list.** A bare `dotnet msbuild <proj> -getItem:Analyzer` evaluates the project WITHOUT running
any target, and package analyzers are only added to `@(Analyzer)` by the SDK's
`ResolveLockFileAnalyzers` target during the build — so it lists the SDK's own analyzers and **none**
that arrive through a package, xunit's and Rx's included (measured 2026-12-20, SDK 11.0.100, on
`MeshWeaver.Data.Contract`: 2 entries, both `Microsoft.CodeAnalysis.*NetAnalyzers`). Two instruments
that do see them:

- `dotnet msbuild <proj> -t:ResolveLockFileAnalyzers -getItem:Analyzer` after a restore — same
  project, 5 entries including `System.Reactive.Analyzers.dll` and the `BannedApiAnalyzers` pair;
- the real compile: `dotnet build <proj> --no-incremental -v:d` (or `-bl` and the binlog's `Csc`
  task) and read the `/analyzer:` arguments csc was actually handed. This is the authoritative one.

**Demand a positive control** either way — an empty list means "the instrument is broken" just as
readily as "no analyzer" — and for the analyzer's RULES, not just its loading, make one: a scratch
project that commits the violation and shows the diagnostic. Only then does a clean `-warnaserror`
build count as evidence about those rules. This page once got exactly this wrong about Rx 7 (see the
ledger), and the mistake is one-directional: it reads as reassurance.

Then run the **full** suites, not a filter. A major bump is exactly where a filtered run lies.

🚨 **Prefer the test executable to `dotnet test` for the long suites.** These are xUnit v3
executables; `dotnet test` drives them through the VSTest bridge, and on the longer suites here that
bridge has been seen to die with `SIGABRT` after ~70 s, print **no results at all**, and still exit
**0** — a textbook false pass. Running
`test/<Project>/bin/Release/net11.0/<Project>` directly prints an explicit
`=== TEST EXECUTION SUMMARY ===` with totals, which is the positive signal to demand.

And a red after a major bump is a real behavioural change until proven otherwise — that is the entire
point of the exercise, so it is investigated, never re-run.

**Investigated means EXONERATED BY MEASUREMENT, not argued away.** Two discriminators do almost all
the work, and both give a positive answer rather than an absence:

- 🚨 **Ask whether the failing suite was ALREADY running the new version.** Where the bump closes a
  split family (below), some test projects resolved the new major long before the pin moved — so the
  runtime under those suites did not change at all, and only the *compile* surface did. Read it off
  the binary, not off the props file: hash the library beside that suite's test assembly against the
  downloaded `.nupkg` asset. On the Rx crossing this settled the question outright — the suite that
  went red was one of the eight already resolving 7.0.0, so the bump could not have changed what it
  ran.
- 🚨 **A/B the property the red is actually about, on one machine.** Build the failing suite at the
  merge base and at your branch and measure the thing that failed — peak RSS, elapsed time, the
  assertion's own quantity. "It passes locally" is not that measurement; a guard can be deliberately
  CI-only.

That last point is the trap worth naming: **a test-infrastructure guard can be armed only on CI, so
a green local run is not a control at all.** `MonolithMeshTestBase` carries a memory watchdog that
`FailFast`s the host when process RSS crosses 6 GiB, and it does so **only** when `CI` or
`GITHUB_ACTIONS` is set — on a dev machine it logs the breach and keeps going, by design. The
resulting CI signal is `exit=134 SIGNAL SIGABRT` plus a synthetic `<Project>.HOST_CRASHED` trx
entry, which reads exactly like a native crash and invites a hunt for a disposal or scheduler bug
that is not there. The `FailFast` message names the real cause (a cumulative compiled-factory
leak of the DI container then in use — Autofac, since removed in MeshWeaver#7145 — from non-shared test classes), and the threshold is fixed, so a shard
sitting near it crosses on run-to-run noise. Read the message before believing the signal shape.

## Ledger

### System.Reactive 6.1.0 → 7.0.0 — a packaging release, and a SPLIT FAMILY it closed

Measured 2026-09-11.

| Step | Result |
|---|---|
| Registry | `https://api.nuget.org/v3-flatcontainer/system.reactive/index.json` → HTTP **200**, **974 B**. Newest stable **7.0.0**; no 7.0.1 exists. |
| Licence | **MIT at both ends**, unchanged. Assembly identity holds too: public key token `94bc3704cddfc263` unchanged, only `AssemblyVersion` moves 6.1.0.0 → 7.0.0.0. |
| API removals | **ZERO** public or protected members, once non-public entries are excluded (step 3) — on *both* asset pairs this repo actually resolves, read straight off `project.assets.json`: compile `lib/net6.0` → `ref/net8.0` (0 removals) and runtime `lib/net6.0` → `lib/net8.0` (0 removals, 16 additions). The 16 are `ObservableEx.CombineLatest`/`Zip` overloads for 9–16 sources, on a type nothing here references. The probe excluded **138** non-public-accessor properties on each side — the exact population that manufactures phantom removals. |
| API additions (the implementer half of step 3) | **Nothing implementer-obliging.** All 16 additions are methods on ONE type, `System.Reactive.Linq.ObservableEx`, which is static (69 methods, no constructor) — so they are caller-only overloads. **Zero** public types were added, and no member was added to any interface or abstract class, so there is no `CS0535` shape for a satellite to meet at its next pin move. |
| Surface we rely on | `System.Reactive.Linq.Observable` is byte-identical at **656 members**; every `Subject`/`ReplaySubject`/`BehaviorSubject`/`AsyncSubject`, every `System.Reactive.Disposables` type and every scheduler are member-identical. |
| Upstream's own verdict | `ApiCompatSuppressions.xml` at tag `rxnet-v7.0.0` (HTTP 200, 22,564 B) carries **57** entries: 51 `CP0001` (40 naming Windows-UI/WinRT types, 11 `AsyncInfoObservable`/`IEventPatternSource`), 5 `CP0008` and 1 `CP0002`. 🚨 The six non-`CP0001` ones DO name core types (`ThreadPoolScheduler`, `NotificationKind`), so "all are UI omissions" would be wrong — but every one of them is a **cross-TFM** comparison against `netstandard2.0` or `uap10.0.18362`, and **none involves the `net8.0` pair this repo resolves**. Both types, and the `CP0002` member, are present in `ref/net8.0` and `lib/net8.0` alike. |
| In-mesh sweep | **31 of 638** in-mesh artefacts reference Rx — 30 of 93 `.cs` node sources, and 1 of 545 node `.json` (`samples/Graph/Data/Northwind/AnalyticsCatalog.json`, Rx inside escaped source). None compiles in CI. Since the removal set on the resolved assets is empty, there is nothing for any of them to have used. |
| Suites | **15 suites, 6,944 tests, 0 errors, 0 failures** (2 skipped), run as the test executables against the merged tree: Graph 1545 · Memex.Portal.Shared 1293 · Compiler.Pipeline 859 · Hosting 619 · Data 508 · Layout 496 · Messaging.Hub 409 · Documentation 397 · PluginTester 362 · Hosting.Orleans 259 · ContainerImages 112 · ContentCollections 28 · Testing.Xunit 23 · Cli 19 · Deployment.Contract 15. (`MeshWeaver.Security.MeshTest` is not a suite — `OutputType=Library`, zero `[Fact]`/`[Theory]`.) |
| The one CI red, and how it was cleared | Shard 2 aborted `MeshWeaver.Compiler.Pipeline.Test` with `exit=134 SIGNAL SIGABRT` and a synthetic `HOST_CRASHED` trx entry — the **CI-only** `MonolithMeshTestBase` memory watchdog `FailFast`ing at **6,256 MiB observed / 6,144 MiB threshold**, 1.8% over, naming the DI container `Reflection.Emit` leak as the cause. Exonerated by two positive measurements, not by re-running: (a) that suite references `Microsoft.Reactive.Testing`, so it **already resolved Rx 7.0.0 on the merge base** — proven by hashing the `System.Reactive.dll` beside the control build, `e8070137…`, identical to the 7.0.0 `lib/net8.0` asset — meaning the bump changes nothing it *runs*; (b) an A/B of peak RSS on one machine: merge base **1,843 MiB**, this branch **1,616 MiB**, i.e. *lower*. |

**The defect this bump actually fixed was not a version being old.** `Microsoft.Reactive.Testing` was
already pinned at **7.0.0** while `System.Reactive` read **6.1.0**. The testing package depends on
`System.Reactive >= 7.0.0` (its nuspec: `<dependency id="System.Reactive" version="7.0.0" …/>`), and
with `CentralPackageTransitivePinningEnabled` unset — it appears in `Directory.Packages.props` only
in prose, never as a property — the higher version wins, **but only in the projects that reference
the testing package**. Exactly **8** test projects do. Everything else resolved 6.1.0. After the
change, all **52** Rx-resolving projects in the tree report `System.Reactive/7.0.0` and **none**
reports 6.1.0.

So the suite that gates the platform was exercising a different Rx **major** from the one the portals
shipped, and nothing anywhere was red. That is the one skew a test suite must never have, and no
control could see it: `PackageFamiliesMoveTogetherGuard` was keyed on a shared **prefix**, and
`System.Reactive` and `Microsoft.Reactive.Testing` share none. The guard now carries a second shape,
`NamedFamilies`, that lists a family's members explicitly — with its own negative control, because a
guard that has never been seen to fail is not a guard.

**Where the real change is, and why an API diff alone would miss it.** Rx 7 removed the Windows UI
surface — `DispatcherScheduler`, `ControlScheduler`, `CoreDispatcherScheduler`, `ControlObservable`,
`DispatcherObservable`, `WindowsObservable` and friends — from the **reference** assemblies while
keeping them in `lib`. That is *source*-breaking, not binary-breaking, and it is invisible to a diff
taken against `lib`. Those types now live in the separate `System.Reactive.Wpf`,
`System.Reactive.Windows.Forms`, `System.Reactive.WindowsRuntime` and `System.Reactive.Uwp`
packages.

🚨 **It is confined to the WINDOWS target frameworks, and that is why the diff above still reads
zero.** Those symbols only ever existed in the Windows-flavoured assets — measured by raw presence:
`DispatcherScheduler` is in 7.0.0's `lib/net472`, `lib/net8.0-windows10.0.19041` and
`lib/uap10.0.18362` and in *none* of its `ref/` assemblies, and it is in no `net6.0`/`net8.0` asset
of either version. This repo resolves the non-Windows `net8.0` pair and declares no `*-windows*` TFM,
so the source break cannot reach it. Read the removal count without that qualification and you would
conclude either that the diff was broken or that the break was ours. (The nine pre-6.x facades — `System.Reactive.Core`, `.Linq`, `.Interfaces`,
`.PlatformServices`, `.Providers`, `.Experimental`, `.Compatibility`, `.Runtime.Remoting`,
`.Windows.Threading` — are frozen at 6.1.0; no 7.0.0 of them exists. We reference none.)

🚨 **The package now ships a Roslyn analyzer, and csc LOADS it.** Rx 7 adds
`analyzers/dotnet/System.Reactive.Analyzers.dll` (6.1.0 ships none), emitting **RXNET0001–RXNET0004**
at Warning, which `-warnaserror` would promote to errors. An earlier version of this entry called it
INERT — "csc never loads it" — on the strength of a static `-getItem:Analyzer` returning no Rx entry
and of the analyzer appearing only in `project.assets.json`'s `libraries` file manifest. Both
observations are true and neither means anything: the static item list misses every package
analyzer (step 6), and NuGet never lists analyzers under `targets` — the SDK reads them from the
`libraries` file list, and `analyzers/dotnet/` with no language subfolder means "every language", not
"no language". **Measured 2026-12-20** (SDK 11.0.100, core `main`, `MeshWeaver.Data.Contract`, `dotnet
build -c Release -warnaserror --no-incremental -v:d`): the `Csc` command line carries
`/analyzer:…/system.reactive/7.0.0/analyzers/dotnet/System.Reactive.Analyzers.dll`, and the build is
`0 Warning(s) 0 Error(s)`.

**What the rules fire on, with a positive control.** The four rules name only the Windows UI surface
that moved to `System.Reactive.Wpf` / `.WindowsForms` / `.WindowsRuntime` / `.Uwp`
(`DispatcherScheduler`, `ControlScheduler`, `CoreDispatcherScheduler`, `ObserveOnDispatcher`,
`SubscribeOnDispatcher`, `WindowsObservable`, …). A scratch `net11.0` project referencing only
`System.Reactive` 7.0.0 that calls `Observable.Return(1).ObserveOnDispatcher()` reports
`error CS1061` **and** `warning RXNET0002: The 'ObserveOnDispatcher()' extension method has moved. Add
a reference to the System.Reactive.Wpf NuGet package.` So the analyzer is live, and it is a hint that
rides on a compile error: on a non-Windows target the API it names is absent from the reference
assembly, so any code that would trip RXNET0001–0004 already fails with `CS0246`/`CS1061`.

**So a clean `-warnaserror` build IS evidence that this codebase trips none of RXNET0001–0004** — the
analyzer ran and said nothing. The source sweep stays as a second, independent reading: the
repository declares no Windows-flavoured target framework (zero `*-windows*` TFMs in any `.csproj` or
`.props`) and references none of the Windows UI types the four rules name (0 hits), swept against a
positive control of the **581** `.cs` files under `src/` and `test/` that *do* contain `IObservable`.
No pre-6.x Rx facade package is referenced either. A satellite that grows a WPF or WinForms surface
would meet these rules as build errors.

**Behaviour: no change found.** The four things that would be correctness changes here — scheduler
defaults, `ObserveOn`/`SubscribeOn` semantics, error-propagation timing, and completion/disposal
ordering — are unchanged, and that matters because this codebase's action block is an error boundary
and a disposal fence, so a shift in when Rx signals disposal would be a correctness change rather
than a performance note. Every item in the Rx 7.0 milestone is packaging, analyzers, tooling, docs,
or the annotation below. Two things often *attributed* to Rx 7 in fact shipped in 6.1.0 and were
already in force here: the `RefCount` fixes and the opt-in `ResetExceptionDispatchState`. And ADR
0004 (`Rx.NET/Documentation/adr/0004-onerror-to-throw.md` at tag `rxnet-v7.0.0`, HTTP 200, 14,436 B),
which would change when `OnError` becomes a thrown exception, reads `Status: Proposed` — that is, not
implemented.

🚨 **All of that is still upstream's word about itself, so pair it with OUR OWN observation of the
property that matters.** `MeshWeaver.Messaging.Hub.Test` carries **40** `[Fact]`/`[Theory]` tests
across **31** files whose whole subject is disposal, teardown, quiescing, shutdown admission and
turn/backlog ordering — `RoutedDisposeRequest_Announces_Once_AndBeforeTheTeardownStarts`,
`GateOpenMustNotLetARunningTurnOvertakeTheBacklog`, `InitializationStopsAtTeardownStart`,
`ShutdownWindowAdmission`, the `DisposalStall*`/`DisposalRace*` family, and the rest. Every one
passes on Rx 7 (that suite: 409/409). That is the closest thing to a direct measurement of
"completion and disposal ordering did not shift" that this repository can make, and it is the check
to repeat on any future Rx boundary — a suite total alone would not have told you the ordering
tests were even in it.

The single compile-surface change is a nullability annotation:
`OfType<TResult>(this IObservable<object>)` became `IObservable<object?>`. It widens what is
accepted, so it cannot break a caller that compiled before.

**Target frameworks.** Rx 7 drops the `net6.0` asset and adds `ref/` assemblies (6.1.0 had none), so
the compile surface and the runtime surface are now genuinely different artefacts — which is exactly
why the UI removal above is invisible to a `lib`-only diff. `netstandard2.0` is still shipped, so a
net6/net7 consumer still resolves *something*; it is simply unsupported. We are on net11.0 and
resolve `net8.0`.

**One trap worth knowing, in the sibling product.** Ix.NET's `System.Linq.Async` v7 removed its LINQ
implementation from the reference assemblies in favour of .NET 10's own
`System.Linq.AsyncEnumerable`. A project still on `System.Linq.Async` **v6** that moves to .NET 10
gets ambiguity errors from two LINQ implementations. The platform references no Ix.NET package at
all any more (`System.Interactive` was removed — see [NuGet Runtime Assets](../NuGetRuntimeAssets)),
so this does not reach us — but it is the shape to check if an Ix reference is ever added.

**What this bump changes for MeshWeaver.Plugins.** `MeshWeaver.Blazor`, `MeshWeaver.Blazor.Views`,
`MeshWeaver.InstanceSync` and `MeshWeaver.LogWatcher` reference `System.Reactive` versionless off
this repo's list, and three test projects reference `Microsoft.Reactive.Testing` the same way. They
move to Rx 7 when the satellite's `MW_PLATFORM_REF` next moves. Blazor Server is not a Windows-UI
framework in the analyzer's sense, so RXNET0001–0004 do not fire there either — verified by the same
sweep.

### YamlDotNet 16.3.0 → 18.1.0 — two majors, zero adaptation

Measured 2026-09-11.

| Step | Result |
|---|---|
| Registry | `…/v3-flatcontainer/yamldotnet/index.json` → HTTP **200**, 5,860 B. Newest stable **18.1.0**; 270 versions listed. |
| Licence | **MIT at both ends** — `<license type="expression">MIT</license>` in the 16.3.0 and 18.1.0 nuspecs alike. No change. |
| API removals | **6 public members** across both majors: `Accepts(Type)` on the five built-in date/time converters (refactored onto the new `ScalarConverterBase<T>`, so still present by inheritance), and `YamlDotNet.Core.Tokens.Scalar.IsKey`. `IYamlTypeConverter` is **byte-identical** between the two. |
| Our usage | Six symbols total — `DeserializerBuilder`, `SerializerBuilder`, `IDeserializer`, `ISerializer`, `DefaultValuesHandling`, `YamlException` — all present in both. **Zero** custom `ITypeInspector`, `IYamlTypeConverter`, `INodeDeserializer` or `TypeInspectorSkeleton` implementations in either repository. |
| Corpus | **1,817 front matters** across core and MeshWeaver.Plugins parsed and re-serialised by both versions: **0 differing lines**. 1,799 parsed OK with identical value hashes and identical re-emit hashes; the same 18 files raised the same `SemanticErrorException` on both. |
| Suites | `MeshWeaver.Documentation.Test` 390 passed / 0 failed; `MeshWeaver.Hosting.Test` full suite green. |

**The two declared breaking changes both miss us, and it is worth recording why** — each would have
been invisible in a build:

- **18.0.0 added two members (`HasParseMethod`, `Parse`) to `ITypeInspector`** with no default
  implementation. That breaks *implementers*, not callers. Neither repository implements the
  interface, so nothing had to change — but a satellite that grew a custom type inspector would
  break at its next pin move, not here.
- **18.1.0 introduced a default maximum YAML nesting depth of 130.** Node front matter is a flat map
  of scalars plus the occasional string list — depth 2 to 3 — so the ceiling is two orders of
  magnitude away. It is a real behaviour change with a real (if distant) failure mode: a document
  deeper than 130 now throws where it previously parsed. `DeserializerBuilder.WithMaximumRecursion(n)`
  is the lever if that day ever comes.

One adjacent change was checked and does not reach us: **17.1.0** gave `MergingParser` a default cap
of 100k events. Neither repository constructs a `MergingParser`.

**What this bump changes for MeshWeaver.Plugins.** `src/MeshWeaver.AI` (skill and agent front
matter) and `src/MeshWeaver.Publish` (slide front matter) carry versionless `YamlDotNet` references
resolved from core's list, so both move to 18.1.0 when the satellite's `MW_PLATFORM_REF` next moves.
Both were included in the 1,817-file corpus run above, and neither implements an extension point
that 18.0.0 broke.

**Since then YamlDotNet has left the fleet.** Core reads and writes YAML with its own
[`MeshWeaver.Yaml`](../TolerantYaml) (#7180); MeshWeaver.Plugins ported both modules above to it
(MeshWeaver.Plugins#4227), and the `PackageVersion` entry and the platform's last reference were then
removed. This entry stays as the record of that bump.

### xunit.v3 3.2.2 → 4.0.1 — the major where the ANALYZERS were the whole cost

Measured 2026-09-15.

| Step | Result |
|---|---|
| Registry | `…/v3-flatcontainer/xunit.v3/index.json` → HTTP **200**, 572 B; same for `xunit.v3.assert`, `xunit.v3.extensibility.core` and `xunit.v3.runner.console`. Newest stable **4.0.1** for all four (31 versions listed). `xunit.runner.visualstudio` → HTTP **200**, 2,232 B, newest stable **4.0.0** (101 versions), adopted separately in #4260. |
| Licence | **Apache-2.0 at both ends**, unchanged (`<license type="expression">Apache-2.0</license>` in the 3.2.2 and 4.0.1 nuspecs alike). |
| API removals we touch | **One.** `XunitTestAssembly(Assembly, string configFileName, Version, string uniqueID)` is deprecated; the replacement reorders the tail into optional named parameters, so `MeshTestFramework` passes `version:` by name. Nothing else in `src/` or `test/` constructs an xunit extensibility type. |
| Rules an analyzer would have enforced | **This was the entire cost of the bump.** Built at the merge base with only the four `PackageVersion` lines and the `version:` fix applied, `dotnet build MeshWeaver.slnx -c Release -warnaserror -p:CIRun=true` reported **708 errors: 707 distinct `xUnit1069` sites across 260 files and 12 test projects, plus 1 `xUnit1056`** — Graph 470 · Memex.Portal.Shared 258 · Hosting 224 · Hosting.Orleans 120 · Portal.E2E 102 · Messaging.Hub 100 · PluginTester 48 · Compiler.Pipeline 32 · Layout 26 · Data 16 · ContainerImages 10 · Documentation 8. Every failing project is a leaf, so nothing was skipped behind a failed dependency and 707 is exact, not a floor. |
| The decision | `xUnit1069` — *a test declaring a `Timeout` must reference `TestContext.Current.CancellationToken`* — is the rule this repository most needs, because a wait that ignores the token outlives the verdict and the runner carries the blocked body into the next test. It was **threaded through all 707, not added to `NoWarn`**; `xUnit1056` was fixed by making `SharedOrleansFixture`'s shape-driven constructor `internal`. |
| Suites | Run against the merged tree — see #4264's pull request for the per-project run lines. |

**The behaviour change no API diff shows: `dotnet test` changed RUNNER.** xunit.v3 4.x ships
Microsoft.Testing.Platform **v2**, which refuses the VSTest target on the .NET 10 SDK outright —
`error : Testing with VSTest target is no longer supported by Microsoft.Testing.Platform on .NET 10
SDK and later`. So the repository opts in through a root `global.json`
(`{"test": {"runner": "Microsoft.Testing.Platform"}}`) and every `dotnet test` invocation is now
an MTP one. What survives: the project path (file or directory), `-c`, `--no-build`, `--no-restore`,
`--results-directory`, and `--filter "FullyQualifiedName~…"`. What does not: `-l:trx` / `--logger`
(→ `--report-xunit-trx` + `--report-xunit-trx-filename`), `--blame-hang-*` (no equivalent without
the `Microsoft.Testing.Extensions.HangDump` extension, which this tree does not reference;
`--long-running <s>` names the hung test instead), and **`-warnaserror`, which fails in the worst
possible way — `Zero tests ran`, exit 5**, a run that executed nothing while reading like a tooling
hiccup. `.github/workflows/flake-repro.yml` and `test/Directory.Build.props` (whose always-on
`<VSTestLogger>trx</VSTestLogger>` is inert under MTP) were adapted in the same change. CI's own
shards are untouched: they launch each project's native xunit v3 host (`dotnet <Name>.dll -trx …`)
and never call `dotnet test`.

**What this bump costs MeshWeaver.Plugins at its next pin move, and it is not small.** Its `*.Test`
projects import core's `test/Directory.Packages.props` (which imports core's root list), so moving
`MW_PLATFORM_REF` past this commit brings the 4.x analyzers with it. Measured by text scan of that
repository's working tree on 2026-09-15: **2,646 timed tests in 634 files, 2,184 of which reference
no cancellation token at all** — a *floor* for what its `-warnaserror` build will report, since the
analyzer also rejects a body that references some other token. That satellite also needs its own
`global.json` before any `dotnet test` there will run.

**Where `global.json` reaches, measured rather than assumed.** `dotnet test` selects its runner from
the first `global.json` found walking **UP from the current directory**. Measured on the .NET
10.0.400 SDK, 2026-09-15, with `dotnet test --help` as the instrument (it announces which runner it
is): a `global.json` in a **sibling** directory of the cwd does **not** apply — the help still says
*".NET Test Command for VSTest"* — while one in the cwd or in an **ancestor** does. That settles a
question two reviews got wrong in opposite directions. **Two** core-owned reusable workflows invoke
`dotnet test` against satellite suites — `node-repo-module-pack.yml` (a module's sibling `*.Test`
project, ×2 call sites) and `node-repo-platform-canary.yml` (the scheduled pin-vs-main canary) — and
both keep the platform in a **sibling** checkout (`$GITHUB_WORKSPACE/meshweaver`, `…/core-pin`,
`…/core-main`), and `dotnet test` reads its runner from the first `global.json` walking up from its
**cwd**. So the rule both lanes apply is: read the caller's `global.json` **and** the platform's;
run under Microsoft.Testing.Platform when either selects it, with xunit's MTP reporter
(`--report-xunit-trx`, `--report-xunit-trx-filename`), otherwise under VSTest (`-warnaserror`,
`--logger "trx;…"`). The cwd is the **caller's checkout by default**, and the **platform's
checkout only when the platform alone selects MTP**, which is the one way to make its
`global.json` the one found. Both are executed against temp checkouts in CI's own shell
(`.github/scripts/test-module-pack-test-runner.py`, `.github/scripts/test-platform-canary.py`).

🚨 **"Nothing about a 3.x caller changes" was false, and it darkened main-cd the hour the upgrade
merged (#4414).** A satellite does not pick its own xunit.v3 version: it builds with
`-p:MeshWeaverRoot=` the platform checkout and consumes the platform's `Directory.Packages.props`
versionless, so the moment core moved to 4.x **every** caller's suite was a 4.x suite. And xunit.v3
4.x refuses the VSTest target on .NET 10 outright — `Testing with VSTest target is no longer
supported by Microsoft.Testing.Platform on .NET 10 SDK and later` — so a caller with no
`global.json` (MeshWeaver.Plugins, 2026-09-15) was run under VSTest against a framework that
refuses it. main-cd's Plugins pack failed `MeshWeaver.AI`, `Markdown.Collaboration` and
`Payments.Stripe` with nothing executed, no set sealed, and the lane recorded it as "the module's
own suite failed". The runner follows the **framework**, and the **platform** pins the framework.
So both lanes now select Microsoft.Testing.Platform when EITHER checkout's `global.json` does, and
when only the platform's does they run `dotnet test` **from the platform checkout** on the suite's
absolute path, which makes that `global.json` the one found. Measured: from the caller's cwd, the
refusal above and no trx; from the platform's, 36 of 36 run and `ledger.trx` written. The build is
untouched — `Directory.Build.props` and the NuGet config resolve from the project's directory, not
the cwd. A repo that moves its own runner still lands no core PR; a repo that does not move is
carried by the platform it compiles against — for the RUNNER. Its code needs one more thing:
`xUnit1069` is a **warning** by default, and it stops a build only where warnings are errors. Core's
`test/Directory.Build.props` does not import the root, so core's test projects never had
`TreatWarningsAsErrors`; MeshWeaver.Plugins' `*.Test` projects live under `src/` and inherited it,
so the same rule was `error xUnit1069` there (measured 2026-09-15, `MeshWeaver.AI.Test` against
core main: 269 distinct sites). MeshWeaver.Plugins#1920 aligned its test projects with core's
policy; after it, main-cd run 34964034139 built the same suites with the advisories as warnings and
ran them green. A satellite that applies warnings-as-errors to its tests meets the rule as an error
the day its platform set carries 4.x. The warnings are not the finish line either: a timed test that
ignores the token still outlives its verdict, so each one is threaded, as core did for its 707.

Three more measurements the lanes are built on, same SDK and day: `-p:` properties **do** reach the
build under MTP (falsified with `-p:LangVersion=7.0` → `error CS8630`, exit 1), so
`-p:MeshWeaverRoot=…` and `-p:CIRun=true` survive the flip; xunit's trx reporter writes the **same**
`TeamTest/2010` schema the canary's parser already reads (`ResultSummary`, `Counters`,
`UnitTestResult outcome`), so no parser moved; and 🚨 **both `-warnaserror` and `--logger` end an
MTP run as `Zero tests ran`, exit 5** — no trx, nothing executed. That is the failure shape to fear,
because the module-pack lane records it as *"the module's own suite failed"* and the canary records
it as *"comparison incomplete"*; neither says "this lane passed the wrong flags".

🚨 **And the canary's build-failure classifier had to widen for this bump specifically.** It read
`error (?:CS|FS|BC)[0-9]+` to decide whether a failed build was the code's fault or the
infrastructure's — so ~2,000 `error xUnit1069` at core main, the break this whole entry is about,
classified as **unknown**, which suppresses the report and preserves the tracking issue rather than
raising one. It now matches any diagnostic id except `MSB`/`NU`/`NETSDK`, which stay
infrastructure.

**A patch release can add a rule too: 4.0.2 → 4.0.3 brought `xUnit1073`** — *a
`[CollectionDefinition]` that no `[Collection]` names is never used*. Measured 2026-11-09 with only
the three `PackageVersion` lines of #8034 applied, `dotnet build -c Release -warnaserror` reported
exactly one error each in `MeshWeaver.Graph.Test` (`SamplesGraphData`) and
`MeshWeaver.Hosting.Orleans.Test` (`OrleansClusterCollection`). Both were truly dead — no
`[Collection]` in either assembly named them, by literal, `nameof` or `typeof`; the Orleans classes
take their cluster from `OrleansMeshTestBase`, and no Graph test class joined the serialized
collection. Both definitions were **deleted, not suppressed**: a definition nothing joins changes no
scheduling, so the deletion changes no test's behaviour.

### .NET 11 train, HtmlSanitizer 9 → 11, NuGet 7 → 8 — the platform 4.0 break

Measured 2026-11-12, as part of the declared break [Platform 4 on .NET 11](../Platform4Net11)
(policy `platform-4-net11`).

| Step | Result |
|---|---|
| Registry | `…/v3-flatcontainer/<id>/index.json` → newest stable `HtmlSanitizer` **11.0.26**, `NuGet.*` **8.0.0** (all six ids), every `Microsoft.Extensions.*` / `System.*` / `Microsoft.AspNetCore.TestHost` **11.0.0** (released 2026-11-10 with the runtime). |
| Licence | **MIT at both ends** for HtmlSanitizer, **Apache-2.0 at both ends** for NuGet.Protocol (nuspec `<license type="expression">`). `check-licenses.py`: 133 shipping packages, passed. |
| API removals we touch | **None.** All 61 projects build `-c Release -warnaserror` on SDK 11.0.100 with 0 warnings. The one source change came from an ADDITION: Primitives 11 overloads `ChangeToken.OnChange`, which made a `<see cref="ChangeToken.OnChange{TState}"/>` ambiguous (`CS0419`, `FeatureFlags.cs`). The cref now names the overload the code calls. |
| Behaviour | HtmlSanitizer is the mail sanitizer (`MailHtml`). `MeshWeaver.Graph.Test` MailHtml, NuGet resolution, deps-closure and module-pack classes: **138 passed, 0 failed**. |
| Suites (local, macOS arm64, net11.0) | Messaging.Hub 796/0 failed · Data 622/0 · Layout 1145/0 · Updates 22/0 · Documentation 854/0 · Hosting.Orleans 453/**3 failed**. The three failures (`IoPoolSiloTeardownTest` ×2, `BlockedThreadStacksThreadExitTest`) are thread-dump readings: the parked thread showed no managed frame. Run alone on the same net11 build they pass 13/13 in 3 s. In the failing run they took 20 s and 1 m 34 s, while four parallel builds loaded the machine. NOT established: whether main fails the same way under the same load. CI's full run is the verdict. |
