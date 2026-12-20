using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Documentation.Test;

/// <summary>
/// 🚨 <b>A run on <c>main</c> must never be cancelled by the next merge</b> (#2412).
///
/// <para><b>Why this is correctness, not runner-minute tuning.</b> Cancelling a superseded run is
/// the right default on a PR branch — the later push tests a strict successor of what was killed,
/// and that is where #2316's ~28% of runner demand is saved. On <c>main</c> the same setting
/// destroys two different things, and neither is recoverable by re-running later:</para>
///
/// <list type="number">
///   <item><description><b>Nothing builds the combination that LANDED.</b> The repo runs
///   <c>strict: false</c> branch protection, so each PR is tested against the <c>main</c> it
///   branched from — the MERGED tree is first compiled by main's own run. Cancel that and a
///   semantic conflict between two independently-green PRs ships unbuilt. On 2026-08-26 five
///   merges inside fifteen seconds put <c>CS0246: 'MeshOperations' could not be found</c> on
///   main exactly this way.</description></item>
///   <item><description><b>Nothing publishes.</b> <c>main-cd.yml</c> gates delivery on the
///   required check <c>Consolidate test results</c> reaching <c>success</c> FOR THAT SHA. CD does
///   still wake on a cancelled run — it subscribes with <c>types: [completed]</c> and cancelled
///   counts as completed — it simply finds no success to act on. A burst of merges therefore
///   publishes nothing, leaving the tail to the hourly reconciler.</description></item>
/// </list>
///
/// <para>Both failures are silent in the same way the rest of this repo's worst bugs are: a
/// cancelled run and a run that was never needed look identical in the runs list, so "main is
/// quiet" reads as healthy. Measured the day the guard was written, main's five consecutive runs
/// between 20:28 and 20:38 were ALL <c>cancelled</c>, each by the next merge.</para>
///
/// <para>🚨 <b>This guard EVALUATES the expression; it does not pattern-match it.</b> The first
/// version asserted only that the text mentioned <c>refs/heads/main</c> — which
/// <c>${{ github.ref == 'refs/heads/main' }}</c> satisfies while cancelling on main, the exact
/// opposite of the intent. That is this repo's standing lesson applied to a gate's own code: a
/// verification step that cannot fail is not a verification step, and a spelling check is not a
/// semantic one. <see cref="Evaluate"/> is a small evaluator for the GitHub expression subset,
/// with its own self-test rows in <see cref="TheEvaluator_IsItselfCorrect"/> — including that
/// counterexample.</para>
/// </summary>
public class MainRunsAreNeverCancelledGuard
{
    private const string Workflow = ".github/workflows/dotnet-test.yml";

    /// <summary>
    /// Both halves of the intent are pinned. Cancelling must be OFF for a push to main (the
    /// correctness half) and must stay ON for a pull-request run (the cost half — silently
    /// disabling superseding everywhere would hand back #2316's ~28% saving with nobody noticing).
    /// </summary>
    [Fact]
    public void BuildAndTest_CancelsOnPrBranches_ButNeverOnMain()
    {
        var body = File.ReadAllText(Path.Combine(RepoPaths.Root, Workflow));

        var cancel = Regex.Match(body, @"^\s*cancel-in-progress:\s*(?<value>.+?)\s*$", RegexOptions.Multiline);

        Assert.True(cancel.Success,
            $"{Workflow} no longer declares cancel-in-progress. If concurrency was removed entirely "
            + "that is fine for main, but this guard can no longer see it — re-point or delete it "
            + "deliberately rather than letting it rot.");

        var expression = cancel.Groups["value"].Value;

        var onMain = Evaluate(expression, new Dictionary<string, string>
        {
            ["github.event_name"] = "push",
            ["github.ref"] = "refs/heads/main",
        });

        Assert.False(onMain,
            $"{Workflow} cancels in-progress runs on main: '{expression}' evaluates TRUE for a push "
            + "to refs/heads/main. Each merge then kills the run for the merge before it, so nothing "
            + "compiles the tree that landed (strict: false means the merged combination is first "
            + "built by main's own run — this is how CS0246 reached main on 2026-08-26) and nothing "
            + "publishes (CD gates on 'Consolidate test results' reaching success for that SHA, "
            + "which a cancelled run never produces). See #2412.");

        // 🚨 EVERY DELIVERY LINE is a `main` here (policy `major-lines-run-separately`): `main3`
        // delivers from its own branch, gated on the same required check for the same SHA.
        var onMain3 = Evaluate(expression, new Dictionary<string, string>
        {
            ["github.event_name"] = "push",
            ["github.ref"] = "refs/heads/main3",
        });

        Assert.False(onMain3,
            $"{Workflow} cancels in-progress runs on the main3 delivery line: '{expression}' evaluates "
            + "TRUE for a push to refs/heads/main3. main3's CD ships only a commit whose 'Consolidate "
            + "test results' succeeded, so a cancelled main3 run is an undeliverable commit (#2412).");

        var onPullRequest = Evaluate(expression, new Dictionary<string, string>
        {
            ["github.event_name"] = "pull_request",
            ["github.ref"] = "refs/pull/2447/merge",
        });

        Assert.True(onPullRequest,
            $"{Workflow} no longer supersedes runs on PR branches: '{expression}' evaluates FALSE "
            + "for a pull_request run. That is the half worth keeping — a later push to a PR tests a "
            + "strict successor of what was cancelled, and it is where #2316's ~28% of runner demand "
            + "is saved. Exclude main specifically, not every ref.");
    }

    /// <summary>
    /// 🅿️ EVERY COMMIT THAT LANDS ON MAIN GETS ITS OWN CONCURRENCY GROUP.
    ///
    /// <para>🚨 <c>cancel-in-progress: false</c> is NOT sufficient, which is why this test exists
    /// beside the one above rather than inside it. GitHub keeps exactly ONE PENDING run per
    /// concurrency group: <c>false</c> protects the run that is already executing, but a third
    /// arrival still EVICTS the queued one, and an evicted run reports <c>cancelled</c> having
    /// never run a single step. So while the guard above was green, three commits were cancelled
    /// on main inside twenty minutes (2026-08-30: dca02bdd7, 57de73c45, 637ee3921 — each cancelled
    /// 1-2 seconds after the next push was created), producing exactly the two failures the guard
    /// above says it prevents: nothing built the tree that landed, and CD published nothing.</para>
    ///
    /// <para>The invariant is therefore about the GROUP, not the flag: two different main commits
    /// must never share a group, so they can never contend for that single slot. A PR must keep
    /// sharing one, because superseding a PR branch is the saving worth having.</para>
    /// </summary>
    [Fact]
    public void BuildAndTest_GivesEveryMainCommitItsOwnGroup_SoNoneCanBeEvicted()
    {
        var body = File.ReadAllText(Path.Combine(RepoPaths.Root, Workflow));

        var group = Regex.Match(body, @"^\s*group:\s*(?<value>.+?)\s*$", RegexOptions.Multiline);
        Assert.True(group.Success,
            $"{Workflow} no longer declares a concurrency group — this guard can no longer see it.");

        var expression = group.Groups["value"].Value;

        string GroupFor(string eventName, string @ref, string sha) => EvaluateValue(expression,
            new Dictionary<string, string>
            {
                ["github.event_name"] = eventName,
                ["github.ref"] = @ref,
                ["github.sha"] = sha,
                ["github.run_id"] = "1001",
            });

        var first = GroupFor("push", "refs/heads/main", "aaaaaaaaaaaa");
        var second = GroupFor("push", "refs/heads/main", "bbbbbbbbbbbb");

        Assert.True(first != second,
            $"{Workflow} puts every main commit in ONE concurrency group ('{expression}' yields "
            + $"'{first}' for two different commits). GitHub holds a single PENDING run per group, "
            + "so a burst of merges evicts the queued ones and they report 'cancelled' without "
            + "running a step — the tree that landed is never built, and CD never sees the "
            + "'Consolidate test results' success it gates delivery on. cancel-in-progress: false "
            + "does not prevent this; only a per-commit group does.");

        var main3First = GroupFor("push", "refs/heads/main3", "aaaaaaaaaaaa");
        var main3Second = GroupFor("push", "refs/heads/main3", "bbbbbbbbbbbb");

        Assert.True(main3First != main3Second && main3First != second,
            $"{Workflow} does not give every main3 commit its own group ('{expression}' yields "
            + $"'{main3First}' / '{main3Second}', main: '{second}'). main3 is a delivery line "
            + "(policy `major-lines-run-separately`): its landed commits must never evict each other "
            + "or a main run from the single pending slot.");

        var pr1 = GroupFor("pull_request", "refs/pull/2447/merge", "aaaaaaaaaaaa");
        var pr2 = GroupFor("pull_request", "refs/pull/2447/merge", "bbbbbbbbbbbb");

        Assert.True(pr1 == pr2,
            $"{Workflow} now gives each PR COMMIT its own group ('{expression}'), which disables "
            + "superseding on PR branches — that is #2316's ~28% runner saving handed back. A PR's "
            + "group must depend on the ref only.");
    }

    private const string DeliveryWorkflow = ".github/workflows/main-cd.yml";

    /// <summary>
    /// 🚚 <b>DELIVERY is the mirror image of Build and Test, on purpose</b> — and a "tidy-up" that
    /// makes the two workflows agree breaks one of them.
    ///
    /// <para><c>main-cd.yml</c> keeps ONE concurrency group on the ref for its push lane, so GitHub
    /// itself applies the supersede rule: the run in flight — past its gates by construction, mid
    /// image push or mid seal — is never touched (<c>cancel-in-progress: false</c>), and a run that
    /// is still WAITING is replaced by the next arrival, reporting <c>cancelled</c> with zero jobs.
    /// Measured 2026-09-08 09:00–10:09Z: seven such evictions (3ee8dda6e ×3, 4e1a1b633 ×2,
    /// 1c61ed3ae, 6b2fe2a10), each 1–2 s after the next arrival was created, while both in-flight
    /// runs (765fb7f52, 60449106f) ran to their seal. Read as "CD keeps getting killed" it held a
    /// roll for a morning; it is the designed shape, and this guard holds its three halves:</para>
    /// <list type="number">
    ///   <item><description><c>cancel-in-progress</c> is false for EVERY event that reaches this
    ///   workflow — a killed in-flight run leaves a torn image set or an unsealed publication, the
    ///   very state the reconciler exists to repair.</description></item>
    ///   <item><description>The reconcile (<c>schedule</c>) has its OWN group — sharing the push
    ///   lane's slot starved it (#2490: six no-op push runs held the slot and the cron never
    ///   fired).</description></item>
    ///   <item><description>Two push-lane deliveries share ONE group — a per-commit group (the
    ///   Build and Test shape above) would let two CD runs publish the same framework identity
    ///   concurrently, the overlap #3461 describes, on every merge burst.</description></item>
    /// </list>
    /// </summary>
    [Fact]
    public void Delivery_NeverKillsTheRunInFlight_AndKeepsTheReconcileInItsOwnLane()
    {
        var body = File.ReadAllText(Path.Combine(RepoPaths.Root, DeliveryWorkflow));

        var problems = DeliveryConcurrencyProblems(
            ExtractConcurrencyValue(body, "cancel-in-progress"),
            ExtractConcurrencyValue(body, "group"));

        Assert.True(problems.Count == 0, $"{DeliveryWorkflow}: {string.Join(" | ", problems)}");
    }

    /// <summary>
    /// 🚨 The control arm for the delivery invariant: each half, mutated the way a rewrite would
    /// plausibly mutate it, must FIRE — and the shipped pair must stay silent. Without these rows
    /// the fact above could pass on a helper that finds no problem in anything.
    /// </summary>
    [Theory]
    // The shipped pair: silent.
    [InlineData("false", "main-cd-${{ (github.event_name == 'schedule' || github.event_name == 'push' || (github.event_name == 'workflow_dispatch' && !inputs.rebuild)) && format('reconcile-{0}', github.ref_name) || (github.event_name == 'workflow_dispatch' && inputs.rebuild) && format('rebuild-{0}', github.ref_name) || github.ref }}", "")]
    // 🚨 The pre-#9321 shape: a `rebuild` dispatch falls to the ref arm, the PUSH lane, where a
    // workflow_run arrival replaces it while it is pending and the survivor carries rebuild=false.
    [InlineData("false", "main-cd-${{ (github.event_name == 'schedule' || github.event_name == 'push' || (github.event_name == 'workflow_dispatch' && !inputs.rebuild)) && format('reconcile-{0}', github.ref_name) || github.ref }}", "#9321")]
    // The flag flipped, as a literal and as an expression that spares only the reconcile.
    [InlineData("true", "main-cd-${{ (github.event_name == 'schedule' || github.event_name == 'push' || (github.event_name == 'workflow_dispatch' && !inputs.rebuild)) && format('reconcile-{0}', github.ref_name) || github.ref }}", "run in flight")]
    [InlineData("${{ github.event_name != 'schedule' }}", "main-cd-${{ (github.event_name == 'schedule' || github.event_name == 'push' || (github.event_name == 'workflow_dispatch' && !inputs.rebuild)) && format('reconcile-{0}', github.ref_name) || github.ref }}", "run in flight")]
    // The reconcile folded back into the push lane's group (#2490's shape).
    [InlineData("false", "main-cd-${{ github.ref }}", "reconcile")]
    // 🚨 ONE reconcile lane for every line (the pre-`major-lines-run-separately` shape): main3's
    // hourly dispatch and main's tick evict each other from the single pending slot.
    [InlineData("false", "main-cd-${{ (github.event_name == 'schedule' || github.event_name == 'push' || (github.event_name == 'workflow_dispatch' && !inputs.rebuild)) && 'reconcile' || github.ref }}", "share a reconcile lane")]
    // A main3 push outside main3's reconcile lane: it is a reconcile (Build-and-Test has not
    // vouched for the pushed commit yet), and in the push lane it would contend with a rebuild.
    [InlineData("false", "main-cd-${{ (github.event_name == 'schedule' || (github.event_name == 'workflow_dispatch' && !inputs.rebuild)) && format('reconcile-{0}', github.ref_name) || github.ref }}", "push to a non-default line")]
    // A per-run or per-commit group: serializes nothing, every delivery publishes concurrently.
    [InlineData("false", "main-cd-${{ github.run_id }}", "its own group")]
    [InlineData("false", "main-cd-${{ github.sha }}", "its own group")]
    // 🚨 The pre-#4652 shape: a DEFAULT dispatch falls to the ref arm, i.e. into the push lane,
    // where a merge discards the handoff's publisher before it runs a step.
    [InlineData("false", "main-cd-${{ (github.event_name == 'schedule' || github.event_name == 'push') && format('reconcile-{0}', github.ref_name) || github.ref }}", "DEFAULT workflow_dispatch outside the reconcile lane")]
    // 🚨 …and its over-correction, which #4656's review caught: EVERY dispatch in the reconcile
    // lane drops the operator's explicit rebuild into a slot the next tick overwrites.
    [InlineData("false", "main-cd-${{ (github.event_name == 'schedule' || github.event_name == 'push' || github.event_name == 'workflow_dispatch') && format('reconcile-{0}', github.ref_name) || github.ref }}", "operator's `rebuild` dispatch")]
    public void DeliveryGuard_FiresOnEachMutation_AndStaysSilentOnTheShippedShape(string cancel, string group, string expectedProblem)
    {
        var problems = DeliveryConcurrencyProblems(cancel, group);

        if (expectedProblem.Length == 0)
            Assert.Empty(problems);
        else
            Assert.Contains(problems, p => p.Contains(expectedProblem, StringComparison.Ordinal));
    }

    /// <summary>
    /// 🚨 The rows above are only controls if each MUTATION row is a different expression from the
    /// shipped one (review on #8141 asked exactly this). Read off the theory's own attributes: the one
    /// silent row must equal what the workflow ships, and every row expecting a problem must differ
    /// from it in its cancel or its group — a copy of the shipped row expecting a problem would be a
    /// control that cannot be told apart from a broken judge.
    /// </summary>
    // An InlineData cell the theory declares as a string: a row that carries anything else is a broken
    // fixture, named, never a null read past.
    private static string RowString(InlineDataAttribute row, int index) =>
        row.Data.Length > index && row.Data[index] is string value
            ? value
            : throw new InvalidOperationException($"an InlineData row of the delivery-guard theory has no string at position {index}");

    [Fact]
    public void DeliveryGuard_MutationRows_AreRealMutationsOfTheShippedShape()
    {
        var theory = typeof(MainRunsAreNeverCancelledGuard)
            .GetMethod(nameof(DeliveryGuard_FiresOnEachMutation_AndStaysSilentOnTheShippedShape));
        Assert.NotNull(theory);
        var rows = theory
            .GetCustomAttributes(typeof(InlineDataAttribute), false)
            .Cast<InlineDataAttribute>()
            .Select(a => (Cancel: RowString(a, 0), Group: RowString(a, 1), Expected: RowString(a, 2)))
            .ToList();

        var silent = Assert.Single(rows, r => r.Expected.Length == 0);
        var body = File.ReadAllText(Path.Combine(RepoPaths.Root, DeliveryWorkflow));
        Assert.Equal(ExtractConcurrencyValue(body, "cancel-in-progress"), silent.Cancel);
        Assert.Equal(ExtractConcurrencyValue(body, "group"), silent.Group);

        var copies = rows.Where(r => r.Expected.Length > 0 && r.Cancel == silent.Cancel && r.Group == silent.Group)
            .Select(r => r.Expected).ToList();
        Assert.True(copies.Count == 0,
            "mutation rows identical to the shipped shape (they can never fire): " + string.Join(", ", copies));

        // And each mutation really is judged differently from the shipped shape.
        foreach (var row in rows.Where(r => r.Expected.Length > 0))
            Assert.Contains(DeliveryConcurrencyProblems(row.Cancel, row.Group),
                p => p.Contains(row.Expected, StringComparison.Ordinal));
        Assert.Empty(DeliveryConcurrencyProblems(silent.Cancel, silent.Group));
    }

    private static string ExtractConcurrencyValue(string body, string key)
    {
        var match = Regex.Match(body, @"^\s*" + Regex.Escape(key) + @":\s*(?<value>.+?)\s*$", RegexOptions.Multiline);

        Assert.True(match.Success,
            $"{DeliveryWorkflow} no longer declares concurrency.{key} — this guard can no longer see "
            + "it; re-point or delete it deliberately rather than letting it rot.");

        return match.Groups["value"].Value;
    }

    /// <summary>
    /// The delivery invariant as a pure function of the two expressions, so the fact reads the
    /// real file and the theory feeds it mutations — one judge, two arms.
    /// </summary>
    private static List<string> DeliveryConcurrencyProblems(string cancelExpression, string groupExpression)
    {
        var problems = new List<string>();

        foreach (var (eventName, line) in new[] { ("workflow_run", "main"), ("schedule", "main"),
                     ("workflow_dispatch", "main"), ("push", "main3"), ("workflow_dispatch", "main3") })
        {
            var cancels = Evaluate(cancelExpression, new Dictionary<string, string>
            {
                ["github.event_name"] = eventName,
                ["github.ref"] = "refs/heads/" + line,
                ["github.ref_name"] = line,
                ["inputs.rebuild"] = "",
            });

            if (cancels)
                problems.Add(
                    $"cancel-in-progress '{cancelExpression}' evaluates TRUE for a {eventName} run — the "
                    + "run in flight (mid image push or mid seal) would be killed, leaving a torn set");
        }

        // 🚨 `inputs.rebuild` is modelled as ""/"true", NEVER "false". `Truthy` here reads any
        // NON-EMPTY string as true, so the string "false" would model the exact opposite of what
        // GitHub does with a `type: boolean` input — the unticked box would come out true and every
        // assertion below would be about the wrong lane. Absent (`workflow_run`, `schedule`: the
        // `inputs` context is empty) and unticked are both "".
        // 🚨 `line` is the branch whose copy of the file runs (policy `major-lines-run-separately`):
        // a workflow_run and a schedule always run the default branch's (`main`), a push or a
        // dispatch the copy at its ref — which is how `main3` delivers.
        string GroupFor(string eventName, string sha, string runId, string rebuild = "", string line = "main") =>
            EvaluateValue(groupExpression,
                new Dictionary<string, string>
                {
                    ["github.event_name"] = eventName,
                    ["github.ref"] = "refs/heads/" + line,
                    ["github.ref_name"] = line,
                    ["github.sha"] = sha,
                    ["github.run_id"] = runId,
                    ["inputs.rebuild"] = rebuild,
                });

        var firstDelivery = GroupFor("workflow_run", "aaaaaaaaaaaa", "1001");
        var secondDelivery = GroupFor("workflow_run", "bbbbbbbbbbbb", "1002");
        var reconcile = GroupFor("schedule", "aaaaaaaaaaaa", "1003");
        var plainDispatch = GroupFor("workflow_dispatch", "aaaaaaaaaaaa", "1004");
        var rebuildDispatch = GroupFor("workflow_dispatch", "aaaaaaaaaaaa", "1005", rebuild: "true");

        if (reconcile == firstDelivery)
            problems.Add(
                $"group '{groupExpression}' puts the reconcile in the push lane's group ('{reconcile}') — "
                + "six no-op push runs held that slot on 2026-08-27 and the cron never fired (#2490)");

        // 🚨 A DEFAULT dispatch is how the lane's handoff creates a publisher for a HEAD that has
        // none (`delivery-verdict`'s `handoff` step, MeshWeaver#4652). In the push lane the next
        // merge's arrival replaces it in the single pending slot before it runs a step — a
        // publisher GitHub may delete is not a publisher, and the hole the handoff closes reopens.
        if (plainDispatch != reconcile)
            problems.Add(
                $"group '{groupExpression}' leaves a DEFAULT workflow_dispatch outside the reconcile "
                + $"lane ('{plainDispatch}' vs '{reconcile}') — it lands in the push lane, where the "
                + "next merge evicts it before it runs a job, so the handoff's publisher can be "
                + "discarded and delivery is back to waiting on the hourly tick (#4652)");

        // 🚨 …and a `rebuild: true` dispatch is the OPPOSITE case. It is the operator's explicit
        // override (#2622) carrying an input no other entry reproduces, so it must not go in the
        // reconcile lane's single pending slot: the next schedule tick replaces it, the survivor
        // takes rebuild=false, finds the set complete and no-ops — the button appears to work and
        // does nothing. (Caught in review on #4656.)
        if (rebuildDispatch == reconcile)
            problems.Add(
                $"group '{groupExpression}' puts an operator's `rebuild` dispatch in the reconcile "
                + $"lane ('{rebuildDispatch}') — the next schedule tick replaces it in the single "
                + "pending slot, the survivor carries rebuild=false and no-ops on a complete set, so "
                + "the explicit rebuild is dropped SILENTLY while the button reports success (#2622)");

        // 🚨 …and NOT in the push lane either (MeshWeaver#9321). There it shares the single pending
        // slot with every workflow_run arrival: a core merge landing while the rebuild waits replaces
        // it, and the survivor carries rebuild=false — measured 2026-12-19/20, three rebuild
        // dispatches cancelled with zero jobs that way. When the surviving commit changes no image
        // input, the Plugins host change the rebuild asked for is never built.
        if (rebuildDispatch == firstDelivery)
            problems.Add(
                $"group '{groupExpression}' puts an operator's `rebuild` dispatch in the push lane "
                + $"('{rebuildDispatch}') — a workflow_run arrival replaces it in the single pending slot, "
                + "the survivor carries rebuild=false, and a host-only change goes unbuilt (#9321)");

        // ── the second line: `main3` delivers beside `main`, from its own branch ──
        var main3Push = GroupFor("push", "cccccccccccc", "1006", line: "main3");
        var main3Dispatch = GroupFor("workflow_dispatch", "cccccccccccc", "1007", line: "main3");
        var main3Rebuild = GroupFor("workflow_dispatch", "cccccccccccc", "1008", rebuild: "true", line: "main3");
        var mainGroups = new[] { firstDelivery, reconcile, rebuildDispatch };

        if (mainGroups.Contains(main3Dispatch) || mainGroups.Contains(main3Rebuild) || mainGroups.Contains(main3Push))
            problems.Add(
                $"group '{groupExpression}' makes the main3 and main lines share a reconcile lane or a "
                + $"push lane (main3: '{main3Push}' / '{main3Dispatch}' / '{main3Rebuild}'; main: "
                + $"'{string.Join("' / '", mainGroups)}') — each evicts the other's pending run, so one "
                + "line's hourly dispatch starves the other's delivery (#2490, per line)");

        if (main3Push != main3Dispatch)
            problems.Add(
                $"group '{groupExpression}' leaves a push to a non-default line outside that line's "
                + $"reconcile lane ('{main3Push}' vs '{main3Dispatch}') — the push run IS a reconcile "
                + "(Build-and-Test has not vouched for the pushed commit), so two of them are "
                + "interchangeable, while sharing the push lane with a `rebuild` can drop the rebuild");

        if (main3Rebuild == main3Dispatch)
            problems.Add(
                $"group '{groupExpression}' puts main3's `rebuild` dispatch in main3's reconcile lane "
                + $"('{main3Rebuild}') — the next tick's dispatch would replace it silently (#2622)");

        if (firstDelivery != secondDelivery)
            problems.Add(
                $"group '{groupExpression}' gives every delivery its own group ('{firstDelivery}' vs "
                + $"'{secondDelivery}') — two CD runs would publish one framework identity concurrently "
                + "on every merge burst (#3461)");

        return problems;
    }

    /// <summary>
    /// 🚨 The evaluator is code, so it gets the same treatment every gate here does: rows that
    /// prove it can return BOTH answers, including the inverted expression that defeated the
    /// original substring check, and the shapes a "tidy-up" would most plausibly introduce.
    /// </summary>
    [Theory]
    // The shipped expression: off for main, on for a PR.
    [InlineData("${{ github.event_name != 'workflow_dispatch' && github.ref != 'refs/heads/main' }}", "push", "refs/heads/main", false)]
    [InlineData("${{ github.event_name != 'workflow_dispatch' && github.ref != 'refs/heads/main' }}", "pull_request", "refs/pull/1/merge", true)]
    // The pre-fix expression, and a bare literal: both cancel on main.
    [InlineData("${{ github.event_name != 'workflow_dispatch' }}", "push", "refs/heads/main", true)]
    [InlineData("true", "push", "refs/heads/main", true)]
    // 🚨 Copilot's counterexample on this PR: mentions refs/heads/main, still cancels there.
    [InlineData("${{ github.ref == 'refs/heads/main' }}", "push", "refs/heads/main", true)]
    // A disjunct is not a conjunct — `||` re-admits main whenever the other side is true.
    [InlineData("${{ github.event_name != 'workflow_dispatch' || github.ref != 'refs/heads/main' }}", "push", "refs/heads/main", true)]
    // Negation and parentheses, the two shapes a rewrite reaches for.
    [InlineData("${{ !(github.ref == 'refs/heads/main') }}", "push", "refs/heads/main", false)]
    [InlineData("${{ !(github.ref == 'refs/heads/main') }}", "pull_request", "refs/pull/1/merge", true)]
    [InlineData("false", "pull_request", "refs/pull/1/merge", false)]
    public void TheEvaluator_IsItselfCorrect(string expression, string eventName, string @ref, bool expected)
        => Assert.Equal(expected, Evaluate(expression, new Dictionary<string, string>
        {
            ["github.event_name"] = eventName,
            ["github.ref"] = @ref,
        }));

    /// <summary>
    /// <c>format()</c> is evaluated, not pattern-matched: both lines' lanes must come out as the
    /// strings GitHub would key on, and an unbalanced call must throw rather than pass.
    /// </summary>
    [Theory]
    [InlineData("x-${{ format('reconcile-{0}', github.ref_name) }}", "main", "x-reconcile-main")]
    [InlineData("x-${{ format('reconcile-{0}', github.ref_name) }}", "main3", "x-reconcile-main3")]
    [InlineData("x-${{ format('{1}-{0}', github.ref_name, 'lane') }}", "main3", "x-lane-main3")]
    [InlineData("x-${{ github.ref_name == 'main' && format('r-{0}', github.ref_name) || 'other' }}", "main3", "x-other")]
    public void TheEvaluator_FormatsLikeActions(string expression, string refName, string expected)
        => Assert.Equal(expected, EvaluateValue(expression, new Dictionary<string, string>
        {
            ["github.ref_name"] = refName,
        }));

    [Fact]
    public void TheEvaluator_RefusesAnUnclosedFormat()
        => Assert.Throws<InvalidOperationException>(() => EvaluateValue(
            "x-${{ format('r-{0}', github.ref_name }}",
            new Dictionary<string, string> { ["github.ref_name"] = "main" }));

    /// <summary>
    /// A recursive-descent evaluator for the slice of the GitHub expression language a
    /// <c>cancel-in-progress</c> value can reasonably use: <c>&amp;&amp;</c>, <c>||</c>, <c>!</c>,
    /// parentheses, <c>==</c>/<c>!=</c>, single-quoted strings, <c>true</c>/<c>false</c>, and
    /// context lookups. Precedence is <c>!</c> &gt; comparison &gt; <c>&amp;&amp;</c> &gt;
    /// <c>||</c>, as in Actions. Truthiness follows Actions: a non-empty string is true.
    ///
    /// <para>Anything outside that subset throws rather than guessing — an unparseable expression
    /// must fail the guard loudly, never silently evaluate to "fine".</para>
    /// </summary>
    private static bool Evaluate(string raw, IReadOnlyDictionary<string, string> context)
    {
        var text = raw.Trim();
        var wrapped = Regex.Match(text, @"^\$\{\{(?<inner>.*)\}\}$", RegexOptions.Singleline);
        if (wrapped.Success)
            text = wrapped.Groups["inner"].Value;
        // A bare scalar may be YAML-quoted (`cancel-in-progress: "true"`); the expression form
        // never is. Strip only a matched pair of double quotes, so a single-quoted GitHub string
        // literal is left for the tokenizer.
        if (text.Length > 1 && text[0] == '"' && text[^1] == '"')
            text = text[1..^1];

        var tokens = Tokenize(text);
        var position = 0;
        var value = ParseOr(tokens, ref position, context);

        if (position != tokens.Count)
            throw new InvalidOperationException(
                $"could not fully parse the cancel-in-progress expression '{raw}' (stopped at token "
                + $"{position} of {tokens.Count}). Extend this evaluator deliberately rather than "
                + "letting the guard pass on an expression it does not understand.");

        return Truthy(value);
    }

    /// <summary>
    /// The same parse as <see cref="Evaluate"/>, but returning the VALUE rather than its
    /// truthiness — what a <c>group:</c> expression selects. Interpolated back into the literal
    /// text around it, so the comparison is on the group string GitHub would actually key on.
    /// </summary>
    private static string EvaluateValue(string raw, IReadOnlyDictionary<string, string> context)
        => Regex.Replace(raw.Trim(), @"\$\{\{(?<inner>.*?)\}\}", match =>
        {
            var tokens = Tokenize(match.Groups["inner"].Value);
            var position = 0;
            var value = ParseOr(tokens, ref position, context);
            if (position != tokens.Count)
                throw new InvalidOperationException(
                    $"could not fully parse the group expression '{raw}' (stopped at token "
                    + $"{position} of {tokens.Count}). Extend this evaluator deliberately rather "
                    + "than letting the guard pass on an expression it does not understand.");
            return value as string ?? value.ToString()!;
        }, RegexOptions.Singleline);

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '\'')
            {
                var end = text.IndexOf('\'', i + 1);
                if (end < 0) throw new InvalidOperationException($"unterminated string literal in '{text}'");
                tokens.Add(text[i..(end + 1)]);
                i = end + 1;
                continue;
            }

            if (i + 1 < text.Length && text[i..(i + 2)] is "&&" or "||" or "==" or "!=")
            {
                tokens.Add(text[i..(i + 2)]);
                i += 2;
                continue;
            }

            if (c is '(' or ')' or '!' or ',')
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }

            var start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '.' or '-')) i++;
            if (i == start)
                throw new InvalidOperationException($"unexpected character '{c}' in expression '{text}'");
            tokens.Add(text[start..i]);
        }

        return tokens;
    }

    private static object ParseOr(List<string> tokens, ref int position, IReadOnlyDictionary<string, string> context)
    {
        var left = ParseAnd(tokens, ref position, context);
        while (position < tokens.Count && tokens[position] == "||")
        {
            position++;
            var right = ParseAnd(tokens, ref position, context);
            // 🚨 Actions' `||` returns an OPERAND, not a bool: `a || b` is `a` when `a` is truthy,
            // else `b`. Collapsing it to a bool was harmless while this evaluator only ever read
            // `cancel-in-progress` (which Truthy()s the result anyway) — but `group` SELECTS a
            // string with exactly these operators, so the value has to survive.
            left = Truthy(left) ? left : right;
        }
        return left;
    }

    private static object ParseAnd(List<string> tokens, ref int position, IReadOnlyDictionary<string, string> context)
    {
        var left = ParseComparison(tokens, ref position, context);
        while (position < tokens.Count && tokens[position] == "&&")
        {
            position++;
            var right = ParseComparison(tokens, ref position, context);
            // Actions' `&&` returns an OPERAND too: `a && b` is `b` when `a` is truthy, else `a`.
            left = Truthy(left) ? right : left;
        }
        return left;
    }

    private static object ParseComparison(List<string> tokens, ref int position, IReadOnlyDictionary<string, string> context)
    {
        var left = ParseUnary(tokens, ref position, context);
        if (position < tokens.Count && tokens[position] is "==" or "!=")
        {
            var op = tokens[position++];
            var right = ParseUnary(tokens, ref position, context);
            var equal = string.Equals(Stringify(left), Stringify(right), StringComparison.Ordinal);
            return op == "==" ? equal : !equal;
        }
        return left;
    }

    private static object ParseUnary(List<string> tokens, ref int position, IReadOnlyDictionary<string, string> context)
    {
        if (position < tokens.Count && tokens[position] == "!")
        {
            position++;
            return !Truthy(ParseUnary(tokens, ref position, context));
        }
        return ParsePrimary(tokens, ref position, context);
    }

    private static object ParsePrimary(List<string> tokens, ref int position, IReadOnlyDictionary<string, string> context)
    {
        if (position >= tokens.Count)
            throw new InvalidOperationException("expression ended where a value was expected");

        var token = tokens[position++];

        if (token == "(")
        {
            var inner = ParseOr(tokens, ref position, context);
            if (position >= tokens.Count || tokens[position] != ")")
                throw new InvalidOperationException("missing closing parenthesis");
            position++;
            return inner;
        }

        // `format('…{0}…', a, …)` — the one function a `group:` value uses (per-line lanes, policy
        // `major-lines-run-separately`). Every argument is a full expression; `{n}` is replaced by
        // the n-th one's string value, as Actions does.
        if (token == "format" && position < tokens.Count && tokens[position] == "(")
        {
            position++;
            var args = new List<object> { ParseOr(tokens, ref position, context) };
            while (position < tokens.Count && tokens[position] == ",")
            {
                position++;
                args.Add(ParseOr(tokens, ref position, context));
            }
            if (position >= tokens.Count || tokens[position] != ")")
                throw new InvalidOperationException("missing closing parenthesis after format(");
            position++;
            var formatted = Stringify(args[0]);
            for (var i = 1; i < args.Count; i++)
                formatted = formatted.Replace("{" + (i - 1) + "}", Stringify(args[i]), StringComparison.Ordinal);
            return formatted;
        }

        if (token.StartsWith('\'')) return token.Trim('\'');
        if (token == "true") return true;
        if (token == "false") return false;

        return context.TryGetValue(token, out var value)
            ? value
            : throw new InvalidOperationException(
                $"the expression reads context value '{token}', which this guard does not model. "
                + "Add it to the contexts under test rather than loosening the assertion.");
    }

    private static bool Truthy(object value) => value switch
    {
        bool b => b,
        string s => s.Length > 0,
        _ => throw new InvalidOperationException($"cannot take the truth value of '{value}'"),
    };

    private static string Stringify(object value) => value switch
    {
        bool b => b ? "true" : "false",
        string s => s,
        _ => value.ToString() ?? string.Empty,
    };

}
