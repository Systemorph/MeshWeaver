---
Name: What a Pull Request Rebuilds
Category: Documentation
Description: How node-repo-scope.py decides which module bundles a pull request rebuilds and which module suites it runs — the two blind spots that made a one-file documentation diff cost 105 jobs and 345 job-minutes, and why a divergence now costs the divergent directory rather than the whole run.
---

# What a Pull Request Rebuilds

`.github/scripts/node-repo-scope.py` decides, for every node repository's `Module bundles` lane,
**which module bundles a pull request rebuilds and which module suites it runs.** It is the one
place in the fleet whose job is to say *no*, so it is written biased: every uncertainty resolves
to a FULL run, out loud, naming which uncertainty it was.

That bias is right and this page does not weaken it. What it documents is two places where the
script said "I cannot tell" about a file it *could* have classified, and one place where it
answered a disagreement by switching narrowing off entirely.

> Where the narrowing sits in the wider lane: [CI Content Bake](/Doc/Architecture/CiContentBake) §
> "Rebuild only what a change AFFECTS". What a green run does and does not prove:
> [Reading CI Signals](/Doc/Architecture/ReadingCiSignals).

## The classifier

Every changed path lands in exactly one bucket:

| the path looks like | bucket |
|---|---|
| `<node package>/…` (a top-level dir with an `index.json`) | the CONTENT half — the caller's `affected-modules.py` answers the closure |
| `src/<project>/…` | the COMPILED half — the caller's `project-closure.py` answers the closure |
| a top-level dir in **`NOOP_DIRS`** | reaches nothing this lane builds |
| a repo-root file in **`NOOP_FILES`** | reaches nothing any lane builds |
| a CI path — under **`.github/`** or **`scripts/`** (`CI_PATH_PREFIXES`) | the CALLER's selector decides, on a pull request and on a publication-narrowed main push — see [CI paths owe no module leg](#ci-paths-owe-no-module-leg) |
| **anything else** | EVERYTHING — the full set, naming the file |

The last row is the safety net, and every entry above it is a claim that a class of path cannot
change what a module builds.

## Blind spot 1 — a repo-root file has no top-level directory

`NOOP_DIRS` is matched as `"/" in f and top in NOOP_DIRS`. **A single-segment path takes neither
no-op branch**, so before 2026-09-08 every repo-root file fell through to EVERYTHING.

Measured on MeshWeaver.Plugins run 34158493654 — a pull request whose entire diff was one file:

```text
AGENTS.md  → EVERYTHING (tooling / repo-root / unknown scope)
scope: full — 1 changed file(s) reach the tooling/global scope — first: AGENTS.md.
34 of 34 selected module(s) still owe a test run: MeshWeaver.Graph.Views, …
```

**105 jobs. ~345 billable job-minutes. ~54 minutes of wall clock. For a documentation edit** — and
`AGENTS.md` is the file every agent session in this fleet edits. The `docs/` entry in `NOOP_DIRS`
was added for exactly this shape and could not cover it, because the fleet keeps its agent guidance
at the repository root rather than under `docs/`.

`NOOP_FILES` closes it, and **it is a closed list of names, never a pattern.** That is the whole
safety argument: a root file the list does not name is still UNKNOWN and still runs the full set.
Measured across the fleet, the root files that must stay on the loud path are `Directory.Build.props`,
`global.json`, and every satellite's gate allow files — `plugin-gate.allow`, `plugin-tests.allow`,
`cover-prose.allow`, `impersonation.allow`. A `*.md` glob, or "any dotfile", would have made the
inert claim for files nobody had read.

## Blind spot 2 — a disagreement answered by narrowing nothing

`NOOP_DIRS` is **hand-written in two repositories**: here, and in each caller's
`scripts/affected-modules.py`. The platform parses the caller's literal out of the source (importing
it would run its argparse) and compared the two for **equality** — and answered any difference with
a blanket full run.

That switched narrowing off, fleet-wide, invisibly. Measured 2026-09-07, MeshWeaver.SocialMedia run
34122662676:

```text
scope: full — this script's NOOP_DIRS has drifted from scripts/affected-modules.py's —
only theirs: (none); only ours: app.
```

…on **every pull request that repository ever opened** since `app` was added here — for a repository
that has no `app/` directory at all, so not one changed file could ever have been classified by the
entry the two sides disagreed about. MeshWeaver.Manufacturing and MeshWeaver.Reinsurance carry the
same divergence today, and it is dormant in both for the same reason.

The remedy is the **intersection**, which is safe in both directions where equality never was:

- a directory only the platform calls inert — the caller believes it reaches its gate, so the
  platform must not skip it: the intersection drops it, and it goes to EVERYTHING;
- a directory only the caller calls inert — the platform believes it reaches a module, so it must
  not skip it: the intersection drops it, and it goes to EVERYTHING.

Either way the divergent directory is **over-built, out loud, and every other directory keeps
narrowing.** "The two must classify a top-level directory identically" was the right requirement
expressed as the wrong remedy: they need only agree *where it matters*, and the intersection makes
them agree by construction.

**One thing is still a refusal, and must stay one.** A caller whose `NOOP_DIRS` literal cannot be
READ — renamed, moved, reformatted onto several lines — leaves the platform unable to know what the
caller believes, and "cannot verify" has exactly one honest answer: the full set.

## A declared home for dev tools — `devtools/`

`scripts/` is the gates' directory, so a change there used to be EVERYTHING — a gate script
genuinely changes what a run proves (since policy `ci-paths-owe-no-module-leg` the CALLER's selector
decides it on a pull request, below). But it left a script that NO lane runs — a local dev
loop, a triage helper — with nowhere to live except the gates' directory. Measured on
MeshWeaver.Plugins run 34618468550 (#1668, 2026-09-11): a one-line edit to
`scripts/run-node-tests.py`, which no workflow references, selected **52 of 52** compiled projects
and every module suite — about 89 runner-minutes of portal-host shards and 200 of module tests,
15:50Z → 18:45Z — while the same diff without that one file selected **1 of 52**.

`devtools` is therefore in `NOOP_DIRS` (2026-09-11). Two choices in that are deliberate:

- **A new name, not `tools/`.** MeshWeaver.Plugins has a `tools/` directory and it is **not**
  inert there: `src/Directory.Build.targets` and two test projects read it (the Monaco bundle and
  the Memex template pack). Declaring it a no-op would have under-built them.
- **The platform declares it first.** No repository in the fleet had a `devtools/` directory, so
  `check-noop-scope-parity.py` reports the new name as *dormant* in every caller and nothing turns
  red. A caller then adds `devtools` to its own `scripts/affected-modules.py` literal in the same
  change that creates the directory, and from that commit the two sets agree about a directory
  that exists. The reverse order would red that caller's `Validate node repos` for the whole gap.

A file placed under `devtools/` claims that no compiled project, no module content and no gate
reads it. If that stops being true, the file belongs back in `scripts/`.

## Both denominators, printed

`selected` answers what is BUILT. A floor-only entry — one the caller's gates compose on every run,
which this diff does not reach — is built and deliberately **not tested**, so "how many suites will
run" is a different number. A reader who sees only the first cannot tell *nothing needed testing*
from *the filter is broken and matched nothing*. Both are now stated, with names, at the point the
decision is made and again in the job summary:

```text
scope: narrowed — 4 of 4 module bundle(s) are reachable from this diff (1 file(s));
                  0 of those owe a test run.
built 4 of 4 bundle(s): MeshWeaver.AI, MeshWeaver.Maps, MeshWeaver.Markdown.Collaboration, MeshWeaver.Payments.Stripe
tested 0 of 4 selected bundle(s): <none> — no selected bundle owes a test run
```

## What this does NOT touch, and why

**A skipped module suite still cannot be mistaken for a passed one.** Nothing here changes the
structure that guarantees it, and that structure is not an `if:` — it is receipts. The pack leg
records in its own receipt which lane owns each module's suite (`none` / `inline` / `lane`), the
tests lane drops a receipt of its own, and `node-repo-pack-verify.py` — read by `verify`, the
lane's one stable required context `All selected bundles built`, which runs `always()` — fails the
run when a module the pack leg DELEGATED has no test receipt, or when a test receipt arrives for a
module that delegated nothing. Two mutually exclusive `if:`s can both be false; the receipts are
what make that impossible to do quietly. Moving an entry from tested to untested moves it through
that same accounting, not around it.

**`clients/` is the caller's call since 2026-11-08** (see *Owned elsewhere* below). It is still
absent from `NOOP_DIRS`, because *a client asset can be embedded by a host* and that set feeds the
mesh gate and the bake too. Instead, a pull request now hands it to the caller's selector, which
answers whether any MSBuild file reads it. Before that rule it was the largest remaining full-set
bucket after `.github/`: measured over 120 first-parent merges to MeshWeaver.Plugins' `main`, 45
took the full-set fallback, and the first global path was `.github/` in 25 of them and `clients/`
in 11.

**`.github/workflows/ci.yml` is the caller's call on a pull request AND on a main push** (policy
`ci-paths-owe-no-module-leg`, below). It once stayed on the loud path of every main push because it
carried the platform pin and both image digests. Nothing is pinned any more: every run RESOLVES the
platform, and a platform move since the publication baseline is caught by the publication TOOLCHAIN
check, which rebuilds every module whatever the diff says. Since 2026-12-17 a CI-path change is
verified against every module by the daily full `schedule` run (below).

## CI paths owe no module leg

Policy [`ci-paths-owe-no-module-leg`](../PolicyNotProse): in a node repo, **a pull request whose diff
is limited to CI and script paths (`.github/`, `scripts/`) runs only the CI checks and their
self-tests.** It owes no module compile-check, no bundle and no realm-gate leg; the daily full run
covers those.

**A main push is narrowed the same way (owner, 2026-12-17, change 1 of MeshWeaver.Plugins'
`Hosting/CiOverBuildAudit-2026-12`).** Until then a CI path in a main push's diff since its baseline
made the whole push FULL — change set, module lane and every portal-host and gate leg — because the
pull request had skipped the modules *for* it. Measured over 24 h on MeshWeaver.Plugins: 1,107
runner-minutes, 260–304 per occurrence. The daily `schedule` run rebuilds, retests and republishes
every module anyway, so it now does that job: a main push narrows by the rest of its diff, hands the
CI path to the caller's selector exactly as a pull request does, and its log says `CI path changed
— verified by the daily full run, not forcing full` where it used to go full. The cost is latency: a
CI-path change that breaks a module surfaces on the next daily run instead of the next push.

Before this rule `node-repo-scope.py` classified both prefixes as EVERYTHING *before* it asked the
caller's selector, so no caller could narrow them: MeshWeaver.Plugins#4187 taught its
`scripts/affected-modules.py` the policy and its `Module bundles` lane still packed every module
(review thread 4370061382 on that pull request).

The shape is **"respect the caller's selector"**, never "these paths are inert". A path under
`CI_PATH_PREFIXES` is handed to the caller's `affected-modules.py` beside the node-package paths,
and the caller answers whether it reaches a module:

| the caller | a CI-only pull request |
|---|---|
| ships no `scripts/affected-modules.py` | the full set — unchanged, checked before classification |
| has a selector that predates the policy (it answers `runAll` for a CI path) | the full set, and the reason names the policy |
| has a selector that knows the policy (`affected: []` for a CI path) | **0 bundles, 0 suites** — only the caller's `--always` floor, built and not tested |

So no satellite has to change in step with core, and a caller that wants `ci.yml` kept loud says so
in its own selector. A CI path beside a module path adds nothing to that module's selection.

Three things stay EVERYTHING whatever any selector answers:

- **`tools/`** — not a CI path. MeshWeaver.Plugins' `src/Directory.Build.targets` and two test
  projects read it, so it is build input.
- **any other path the build reads** — an unnamed repo-root file, a top-level dir that does not
  EXIST at the tree (a deleted package), a file directly under `src/` — the classifier's catch-all.
- **a publication-reach question (`--publication-reach`)** — the newest-wins check of
  `node-repo-module-pack.yml` (`publish-newest-only`) asks whether a NEWER trunk commit reaches a
  module before publishing it, and it calls the script with `--event pull_request`. The policy
  narrows a pull request's BUILD SELECTION only. A newer CI-only commit changes the workflow and
  build inputs that commit's own run packs with, so here it reaches every module, and the older run
  stands down instead of publishing over the newer one.

## Owned elsewhere — a non-package top-level dir is the caller's call too (2026-11-08)

A path under an **existing** top-level dir is handed to the caller's selector on a pull request,
exactly like a CI path. The dir must be no node package and not `.github/`, `scripts/`, `tools/`,
`src/` or `test/` (`NOT_OWNABLE_TOPS`). Examples are `clients/` and `deploy/`. MeshWeaver.Plugins'
`affected-modules.py` already answers that question
(Plugins `Hosting/CiAffectedClosure.md` → *Owned elsewhere*):

- `[]` when a lane other than a module leg owns the path: ci.yml's `rn-app` leg for `clients/`, or a
  workflow whose `pull_request.paths` filter claims it;
- **ALL** the moment any MSBuild file under `src/` or at the root references the path.

A selector that predates the rule answers ALL, which is a full run here, and the reason says so.
Pushes, publication diffs and `--publication-reach` never defer.

**Measured** on MeshWeaver.Plugins #5177, run 42470623788. That pull request had the shape of #5100:
one Razor file in `MeshWeaver.Blazor.Views` and one `clients/react` file. The change set selected
0 of 80 realms and 0 compile-check units. Its Tests-area gate ran in 24 s on an empty mount. Yet
this script ruled `clients/react/…` EVERYTHING, so the module lane packed **42 of 42** bundles behind
an 11.8-minute workspace build. Replayed locally with the same matrix, the same floor and the same
ABI verdict against that head, the rule selects **4 of 42**: the four floor bundles. Of those,
`MeshWeaver.AI` is tested, because `MeshWeaver.Hosting.Blazor`, an InternalsVisibleTo friend of
`MeshWeaver.Blazor.Views`, sits in its closure.

## The guards

Two, and each was made to fail before it was believed.

**`node-repo-scope.py --self-test`** runs unconditionally in the `select` job of every satellite's
every run, next to the answer it produces, and again in core's own `dotnet-test.yml`. 82 cases (2026-10-25).
The load-bearing ones for this change:

- every name in `NOOP_FILES` narrows to nothing on its own — asserted by iterating the set itself,
  so a name cannot be added without an assertion;
- 🚨 **and the set's own denominator is asserted beside them.** Iterating `NOOP_FILES` means
  DELETING a name would delete its case and the sweep would stay green having stopped covering it
  — the "a guard whose subject moved while its roots did not" shape. One extra case pins the names
  that were measured, so a removal turns that case red instead of quietly shrinking the population;
- an UNNAMED root file — a build input, a gate allow file, something nobody has classified yet —
  still runs the full set;
- both divergence directions narrow on the agreed directories while the divergent one is
  EVERYTHING;
- a RENAMED `NOOP_DIRS` literal still refuses to narrow at all;
- a CI-only diff packs zero bundles, a CI path beside a module path selects exactly that module,
  `tools/` (alone or beside a CI path) still selects everything, and a selector that predates
  `ci-paths-owe-no-module-leg`, a missing selector and a `--publication-reach` question each keep a
  CI path on the full set, while a publication-narrowed main push defers it to the selector (and its
  pre-policy negative control stays full).

**`check-noop-scope-parity.py`** runs in `node-repo-validate.yml`, so it reaches every satellite at
that satellite's `platform-ref`. It imports the platform's sets from `node-repo-scope.py` rather
than re-declaring them — a third hand-copy is the defect it exists to find — and it reds when:

- the caller's `NOOP_DIRS` literal cannot be parsed (narrowing is off in that repository and
  nothing else anywhere says so);
- a top-level directory **the caller's tree actually has** is classified differently by the two
  sets. Scoped to what exists on purpose: `app` missing from three satellites' copies is reported
  as *dormant*, not red, because none of them has an `app/` and a gate that reds about nothing is
  one people learn to ignore.

It reads two files and a directory listing — no network, no credential, no secret — so it runs on
fork pull requests exactly as it does anywhere else.

### Falsification

Each mechanism was reverted and the suite observed to go red before being restored:

| broken | red cases |
|---|---|
| the `NOOP_FILES` branch deleted from the classifier | 12 |
| `AGENTS.md` removed from `NOOP_FILES` | 4, including the denominator case |
| the intersection reverted to the old equality refusal | 2 |
| the closed list widened to "any root file" | 5, including the gate allow file |
| the parity guard's own six branches | each observed red on its own fixture |
| the CI-path branch deleted (CI paths EVERYTHING again) | 6 |
| `tools/` added to `CI_PATH_PREFIXES` | 3 |
| CI paths declared inert outright, the caller's selector not asked | 1 — the pre-policy selector case |
| the publication-narrowed main push NOT deferring CI paths (the rule before 2026-12-17) | 2 — the push case and its pre-policy control |
| the gate lane's push forcing a CI path full again (`test-gate-affected-closure.py`) | 3 |
| the publication-reach question deferring CI paths too | 1 |

## Measured effect

For the diff that prompted this — MeshWeaver.Plugins run 34158493654, `AGENTS.md` alone:

| | before | after |
|---|---:|---:|
| jobs | 105 | 31 |
| job-minutes | 344.9 | ~130.7 |
| `Module bundles / Module tests (…)` | 34 jobs · 152.1 min | 0 |
| `Module bundles / Module bundle (…)` | 34 jobs · 34.4 min | 0 |
| `Module bundles (floor) / Module tests (…)` | 4 jobs · 19.2 min | 0 |
| `Module bundles (floor) / Module bundle (…)` | 4 jobs · 3.0 min | 4 jobs · 3.0 min — the gates compose them |
| `Portal hosts (shard N)` | 4 jobs · 90.5 min | 4 jobs · 90.5 min — unchanged, and now the critical path |

A module-touching pull request is **unchanged**: `src/MeshWeaver.Teams/…` selected 1 of 34 and
tested 1 before this change and after it.

`Portal hosts` is the largest remaining per-PR cost and does not narrow at all — it builds the three
moved portal hosts and runs 48 platform suites on every pull request regardless of the diff. That is
a separate decision, on a job whose suites cover the platform pin rather than this repository's
modules.


## Separate compiled validation from content publication (2026-09-09)

A node-only lesson change does not require rebuilding portal hosts or running unrelated storage,
AI and Blazor suites. `node-repo-project-scope.py` selects host builds and tests from the caller's
project graph, linked content and explicit runtime-input prefixes. The caller retains its project
inventory as policy. A source-scanning guard declares the paths it reads; a linked content folder
is an input even when it lives outside `src/`. Unknown paths, absent graphs and missing diffs run
full validation; malformed or missing inventory entries fail. Selection and execution must be
reconciled by the caller's stable required check.

Three precisions keep the selection to what a change can actually reach (2026-10-03, measured on
MeshWeaver.Plugins#2734, which changed only a vendored Monaco bundle under
`src/MeshWeaver.Blazor/wwwroot/` and owed 14 portal-host suites, four 22-minute Blazor legs among them):

- **An input or a linked include may be a glob.** `**/` spans zero or more directories, `**` anything,
  `*` and `?` stay inside one path segment; a pattern without a wildcard is the prefix it always was. A
  linked `../X/**/*.razor` reads Razor markup, not `X/wwwroot/`; an input `src/**/*.cs` is a census of
  C# files, not of every vendored asset. A linked `Include` holding several `;`-separated patterns is
  read as each of them.
- **A static web asset of an image-shipped project reaches no referencing project.** A file under
  `<project>/wwwroot/` is read by no compiler; when the caller declares the project image-shipped (its
  `project-closure.py` `platform_shipped`, from `src/platform-shipped.txt`) no module bundle carries it
  either. Such a path selects only the owner, its sibling `<owner>.Test`, and an entry that links it or
  declares it as an input. A caller without that helper keeps the plain closure rule.

- **A linked file is not its whole project** (2026-12-26, MeshWeaver.Plugins#8811).
  `<Compile Include="../X/F.cs"/>` reads one file, which the rule above matches. The caller's `graph_of`
  also makes it an edge to all of X, because a module's version must move with every byte it may carry. A
  caller whose `project-closure.py` has a `selection_graph` answers the closure without the link edges
  that match covers. It may only remove edges: an absent, failing or differently shaped answer keeps
  `graph_of`. The caller must then declare what a suite reads as text from a project it only linked;
  MeshWeaver.Plugins refuses a suite whose code names an uncovered path under `src/`.

The caller's own declared selector (MeshWeaver.Plugins `scripts/ci-tests.py`) applies the same three rules
with the same grammar, so the reconcile agrees by construction. The per-PR analysis is the caller's
page `Hosting/CiAffectedClosure`.

The module lane accepts an optional `publication-base` on main pushes. Obtain it only from
`node-repo-publication-base.py`, naming the caller's complete publishing workflow. It reads a
successful completed **main push**, verifies that commit is an ancestor, and otherwise supplies
no baseline. Manual runs cannot advance it. A newer failed, cancelled, active or release-follow
publication forces a full build: its partial writes may have used a different toolchain override,
which a source diff cannot see. Successful runs record their actual resolved platform ref and
image digests in `publication-inputs`; a missing or differing receipt also forces a full build.
The registry's package version and `github.event.before` are not publication evidence.

Selection takes the **union of paths changed by all intervening commits**, not just the net diff.
A failed run can publish some bundles before it fails; if a later commit reverts that change,
those bundles must be republished even when HEAD equals the successful baseline. The history union
retains that repair. A missing baseline or an empty/unreadable history selects everything. A
workflow/tooling/platform-pin change also selects everything. Release-follow events remain full.
Floor bundles required by compilation and the sealed bake remain selected; suites run only for
entries actually affected. `publication-run` pairs the attested baseline with its successful run.
Unchanged floor entries reuse that run's still-live module artifacts through the existing reuse
and receipt path. Missing artifacts retain the normal build leg; affected entries never reuse on
this proof. The module-pack tool is not rebuilt when all selected bundles are reused. The existing receipt verification and supported publication endpoint
are unchanged. No registry credential or mutable publication ref is introduced.

This is deliberately a conservative first separation. A chronically failing publishing workflow
forces full builds until a successful publication restores the baseline. The content-addressed module ledger remains the mechanism for coordinating concurrent builds and
reusing results across arbitrary runs; the caller must provision its credential before enabling
it. Successful-publication reuse needs only the existing GitHub Actions read permission. Do not substitute the bake's two-module composition
index for evidence that the whole compiled catalogue was published.


### Pull requests reuse the baseline's bundles too (2026-10-28)

A pull request publishes nothing, but its lane still composes the always-built floor bundles, and
on MeshWeaver.Plugins that meant select → warm → workspace build (6.5 min of compile) → pack on
every content-only pull request. Two rules let it reuse the baseline's bundles instead.

- **Only the baseline's own toolchain is checked** (`node-repo-publication-base.py`,
  `reuse_only`). The runs newer than the baseline are walked on a publishing event, so a narrowed
  push cannot miss what a later run published with another toolchain. A pull request or merge
  group publishes nothing, so those runs cannot change what the baseline built. Before this rule,
  a single pending main run with no attestation yet forced a full build on every pull request
  (Plugins run 40629844509).
- **The source is the newest green main publication on the pull request's OWN toolchain**
  (`reuse_baseline`). Taking only the newest green main push, and refusing it when its toolchain
  differed, reused nothing all day on 2026-10-28: all 62 Plugins pull-request runs printed
  `publication toolchain changed since the baseline run`. The `latest` platform set moved five
  times that day, and main's newest green push was always on the set before. For example, PR run
  40743963637 resolved 3.1.11913, while its baseline, main run 40688826732, had published on
  3.1.11899. Main run 40743626120, on 3.1.11913, was still running. The walk now reads up to ten
  green main runs, newest first, and takes the first whose attested toolchain (platform, images,
  set, recipe) equals the pull request's. A run of the daily `schedule` poll or a publication
  `repository_dispatch` counts as well as a push, because each one publishes. Every candidate
  passed over is logged with the fields that differ (`set 3.1.11899 → 3.1.11913`). A bundle is
  therefore reused only from a run that built it against this pull request's platform. A push is
  unchanged: it narrows by its newest green push and goes full on a moved toolchain.
- **Every reused entry is keyed at the baseline and at HEAD** (`node-repo-publication-reuse.py
  --event`). A push narrows by the baseline, so `test: false` there means unchanged since the
  baseline. A pull request diffs its merge-base, so it means only that the pull request did not
  touch the entry. The reuse step therefore checks out the baseline sha in a worktree,
  materializes its main-owned locks with the same generator, and compares two things on both
  trees: `module-build-key.py`'s content address, and the package's release `version`. The
  version matters because a change that main made and then reverted leaves the content equal
  while the version has advanced. An entry is reused only when both agree.

  The caller's shelf and build extension are evaluated by MSBuild. Their inputs (linked files,
  explicit imports, property-resolved references) cannot be listed by a static walk. So when
  either is named, any change outside the node-package directories since the baseline
  (`.github/` and `.claude/` aside) withdraws every reuse.

  Both trees are keyed with HEAD's matrix entry, so the entry's compiler (`build`, `accept`)
  reads the same on both sides even when main switched it after the baseline. That switch lives
  in the caller's workflow, so any change under `.github/` since the baseline also withdraws every
  reuse: a module main moved from `sdk` to `container` is never served the old SDK bundle.

  An entry that cannot be keyed is built, and a comparison that fails keeps every normal build.


`build-logic-ref` opts the module call into these selectors at an immutable core commit, separately
from `platform-ref` (the framework source against which compiled suites run). A workflow update
must not silently advance that source pin. Existing callers without the new input keep their
previous selector and do not invoke the new helpers. The publication-input receipt includes both
resolved framework source and build-logic pins, as well as the image digests.

The reusable lane accepts the baseline only as a pair: a numeric `publication-run` and a full
source SHA with `build-logic-ref` enabled. An absent run or malformed pair keeps broad publishing.
If the compiled-project selector cannot load its scope helper or project graph, it validates the
entire declared policy; a missing or syntactically invalid helper is covered by its self-test.
The ledger lane guard verifies that publication reuse receives both ledger outputs and that its
final build subset feeds the build and postcondition together.
