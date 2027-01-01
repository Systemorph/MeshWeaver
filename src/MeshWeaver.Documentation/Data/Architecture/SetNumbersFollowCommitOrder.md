---
Name: Set Numbers Follow Commit Order
Category: Architecture
Description: A platform set's number is fixed when its delivery run is created, but its commit is chosen when the run starts, so a run that waited could publish newer code under a lower number. Who reads the number, what an inversion costs each of them, the options compared, and the rule that prevents it.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 6h7"/><path d="M4 12h7"/><path d="M4 18h7"/><path d="M17 4v16"/><path d="m14 17 3 3 3-3"/></svg>
---

# Set Numbers Follow Commit Order

A platform set is called `<major>.<minor>.<run>`, where `<run>` is the number of the `main-cd` run
that built it ([Platform Versioning](../PlatformVersioning)). Everything that wants "the newest
platform" takes the highest number. That is only right if a higher number never carries older code.

**The rule:** a delivery run may publish under its number only while no higher-numbered run that is
publishing chose its commit first. An overtaken run publishes nothing and hands its delivery to a
fresh run, which gets a new number.

## How the order inverted

GitHub gives a run its number when the run is **created**. The run chooses its commit later, when its
`gate` job **starts**. The push, reconcile and rebuild lanes queue separately, so a run can wait in
its own lane while a run created after it starts in another.

Measured on 2026-12-22 (UTC):

| Set | Run created | Commit chosen | Commit | Promoted |
|---|---|---|---|---|
| 4.0.16524 | 13:20:08 | **13:34:43** | `81e9d6292e`, the newest | 13:56:35 |
| 4.0.16525 | 13:24:50 | 13:25:07 | `bb8cec5fed`, an ancestor | 13:44:32 |
| 4.0.16527 | 13:31:16 | 13:31:55 | `179ec5c5d7`, an ancestor | 13:49:57 |

Run 16524 was a rebuild request that waited 14 minutes behind another rebuild. The next set with its
commit was 4.0.16532, promoted at 14:31:22. Among the 221 sets promoted from 15690 to 16564, 16525
and 16527 are the only ones that lack a commit a lower-numbered set has.

The older check, `cd-superseded.py` in `gate`, does not see this. It refuses a commit that is older than the
newest **published** set. Here the older commits were published first, so nothing was superseded.

## Who reads the number, and what an inversion costs

| Reader | What it does | When the order is inverted |
|---|---|---|
| Platform resolver (`resolve-platform.py`) | takes the newest sealed set by run number | CI builds and tests against older core code. A change that needs the newer commit goes red although a set has it |
| Floors (`derive-requires-floors.py`, and the package floors in MeshWeaver.Plugins) | name the first set that has an API, and treat every higher number as having it | the floor admits a set without the API. The two scripts that place floors are being fixed separately |
| Module compatibility on an instance (`PlatformFloor`) | compares a module's floor with the running number | an instance on 16527 satisfies a floor of 16524 and loads a module whose API it does not have |
| Hand-over to control (`arm-promoted-set.py control-first`) | announces a build unless control's repository already has a higher number | the newest code is not handed over. Measured: 16524 was tagged with `announce: false` because 16527 existed |
| Arming the fleet (`arm-promoted-set.py select`) | arms the newest green set, never one at or below the last armed number | once the higher number is armed, the newer code can no longer be armed |
| Self-update (`VersionSelect`, `PlatformReleaseOrder`) | rolls to the highest number above the running one | see below |
| Never-backwards guards (line pointers, the roll lane) | refuse a lower number | they refuse the newer code and admit the older |
| `publish-on-latest.py` in MeshWeaver.Plugins | asks whether main has published on the declared `latest` set, and compares majors only | it follows whatever `latest` names. It adds no error of its own |

**Can an instance move to older code?** Yes, if the lower number finishes first: the instance takes
it, then the higher number appears with older code, and every guard calls that an update. It stays
there until the next set. That did not happen on 2026-12-22, because both older sets finished first.
What happened is the milder half: the newest code was offered to nobody for about half an hour. Until
16532 was promoted, the fleet gate offered none of the three sets, because it was waiting for
control. Control itself was handed 16525 and 16527, not 16524.

## A set is a state its line really had

The order of numbers is only half of the promise. The other half is what a set is built **from**
([MeshWeaver#10114](https://github.com/Systemorph/MeshWeaver/issues/10114)).

The reconcile delivers the newest commit whose required check is green. It used to take the candidates
from `commits?sha=main`, which lists every commit *reachable* from main. Right after a merge that list
offers the merged branch's own head, already green from its pull request run, before the previous state
of main. That tree was never main, and it can lack commits main already had.

Measured from 2026-12-22 21:05 to 2026-12-24 21:20 (UTC): 13 of the 55 sets the reconcile built came
from a branch head. Two of them were followed by a higher number without their change:

| Lower number | Built from | Next number | Built from | What the higher number lacked |
|---|---|---|---|---|
| 4.0.16659 | `bef7788e6`, a branch head | 4.0.16663 | `e4e19a3d8`, main before that merge | the branch's change |
| 4.0.16748 | `718436202`, a branch head | 4.0.16751 | `1d625f568`, main before that merge | the branch's change |

Three rules prevent it, each with a self-test that runs on every pull request:

1. **Only first parents are candidates.** `cd-target.py` starts at the line's tip and follows first
   parents. Each of those commits is a state the line had.
2. **A set contains the newest set before it.** `cd-superseded.py` compares with the highest-numbered
   published set *of the same line*. A commit that is older than it, or has diverged from it, is not
   published.
3. **The question is asked again before anything is tagged.** Another lane may publish while a run
   builds, so `promote` and `control-promote` ask against the last three sets below their number. An
   unreadable registry refuses here, and so does a line none of whose sets names its commit. In `gate` it does not, because nothing has been written yet.

### When no commit of the line is green

Nothing newer is delivered. The run says how long the oldest commit has been waiting. The check needs
about 15 minutes, so after 120 minutes a run that publishes nothing is **red** and files the usual
delivery alert. The cure is a green check on the tip, never a branch head in its place.

A check that is green must also be *found* green
([MeshWeaver#10511](https://github.com/Systemorph/MeshWeaver/issues/10511)). GitHub's list of a commit's
check runs covers only the 1,000 most recent check suites. Every scheduled run adds one to the tip of
main, so on a tip that stays the tip for about a day and a half the green check drops out of the list and
reads as "never ran". Measured on 2027-01-01: 1,248 suites on a tip whose check had been green for 43
hours, and a standstill alarm although everything was delivered. So `gate` and `delivery-verdict` ask
`cd-target.py`, which finds the Build-and-Test runs of the commit and reads the check in each run's own
suite. A list that is unreadable or incomplete never counts as green.

The cost of the rule is that wait: a merged change ships once main's own check on the merge is green,
not on the strength of the pull request's run.

## Options compared

| | 1. Take a new number when overtaken (chosen) | 2. Number from the commit's position on main | 3. Consumers order by commit ancestry |
|---|---|---|---|
| Overlapping runs | the overtaken run never publishes | correct by construction | correct |
| Cancelled runs | a cancelled run has published nothing and is ignored | correct | correct |
| Re-run of an old run | it finds the newer publisher and takes a new number | same commit, same number | correct |
| Rebuild of the same commit | new number, as today | **breaks**: the same commit has one position, so a rebuild for new portal hosts would reuse a published version | two sets of one commit have no order |
| Numbers already published | keeps the counter, so it cannot go backwards | **breaks** without an offset: main has about 4,000 first-parent commits and published numbers are above 16,500. The offset would have to hold for every line | not affected |
| Build time | about 10 minutes more for an overtaken delivery, none for the others | none | none |
| Reach | one check in `gate`, one dispatch in `delivery-verdict` | every place that maps a number to its run, in three repositories | every consumer, including instances already installed that have no access to the repository |

A single queue for all lanes was also considered. It does not help by itself: a waiting run still
holds its old number. It would also bring back lost rebuild requests, because GitHub keeps only one
pending run per group ([The Continuous Delivery Contract](../ContinuousDeliveryContract)).

## How it works

1. **`gate` asks after it has decided to publish.** `cd-overtaken.py` lists the higher-numbered runs
   of the same line. A run counts when its gate started earlier and it did not decline to publish. A
   run that has not started has chosen nothing, so it does not count.
2. **An overtaken run publishes nothing.** All image, promote and control jobs depend on the gate's
   one `publish` output, so no half-published set can result. That includes the control image tags, which do not wait
   for `promote`. `test-cd-steps.py` fails if a job is added that an overtaken run could still start.
3. **`delivery-verdict` dispatches a fresh run**, with the same `rebuild` request. It does so in one
   of the last jobs, so the lane is free again almost at once. If the dispatch is refused, the run is
   red, names the commit, and files the usual CD alert.
4. **The fresh run chooses the newest green commit itself.**

No run waits for another run to succeed, and the highest-numbered run is never overtaken, so there
is always one that publishes. A delivery changes its number at most three times; after that it
publishes out of order with a warning. An unreadable run list also publishes, with a warning.

Replayed on the 94 publishing runs between 16335 and 16569 (about 41 hours), the rule would have
moved nine to a new number. Only 16524 was a real inversion; the other eight would have paid the
delay for nothing. They cannot be told apart cheaply, because a run does not record which commit it chose
until it is promoted.

## What this does not cover

A push run delivers the commit whose tests triggered it, not the newest one. If a lower-numbered run
is already building a newer commit when such a push run starts, the push run still publishes older
code under the higher number. `cd-superseded.py` refuses it at the latest before it is tagged, provided
the newer set is published by then. In
the same 94 runs a push run started eight times while a lower-numbered run was still publishing, and
none of the eight produced an inversion. If one does, the same hand-over fits: a push run whose
commit is behind the newest green commit gives its delivery to a fresh run.

Two runs in different lanes can also publish side by side in the right order, and the newer one can
finish its platform bake first. The older run then seals no platform content, because it never seals
backwards, but its images are promoted and the set is complete. On 2026-12-23 that was 4.0.16609,
overtaken by 4.0.16610 while both were baking. The resolver reads such a set in two ways:

- **Looking for the newest set**, it passes the older one over and says so.
- **Given the set by name** (a freeze, or the channel of the build servers), it takes exactly that
  set and says that a newer publication of the same framework identity holds the platform content.
  Every set reaches that state as soon as the next one bakes, so it is no reason to refuse one that
  control and the fleet already run. A receipt that does not verify is still refused.

A rule applies to a line once that line's copy of `main-cd.yml` carries it. The renumbering is on `main`
only. The rules of *A set is a state its line really had* are for every line: `main` in
[#10116](https://github.com/Systemorph/MeshWeaver/pull/10116), `main3` in
[#10117](https://github.com/Systemorph/MeshWeaver/pull/10117).

## See also

- [The Continuous Delivery Contract](../ContinuousDeliveryContract)
- [Platform Versioning](../PlatformVersioning)
- [Major Lines Run Separately](../MajorLinesRunSeparately)
