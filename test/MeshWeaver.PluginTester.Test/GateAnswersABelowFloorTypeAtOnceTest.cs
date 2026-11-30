using System;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.PluginTester;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// 🚨 A TYPE THE MESH WILL NOT LOAD IS ANSWERED AT ONCE (Systemorph/MeshWeaver#8504).
///
/// <para>Measured on the combo-verify lane, 2026-11-29/30: an instance's package set held
/// <c>TimeTracking</c> (requires <c>Crm@^4.2.0</c>) beside <c>Crm 4.0.0</c>, and another held
/// <c>AgenticBusiness</c> (requires <c>AI@^1.0.0</c>) beside <c>AI 4.2</c>. The gate's mesh
/// refused each such type's load (<see cref="DependencyFloorUnmetException"/>), but the type's
/// record still read <c>Ok</c> from the bake, so the gate went on to render it and to execute its
/// Tests area on a probe instance that could never bind — up to 2 + 10 minutes per type. The run
/// was killed at its budget with NO verdict, the instance recorded <c>NotVerifiable</c>, and the
/// third one in a row logged <c>[ComboGate] ALARM</c> in <c>ReleaseGateEndpoints</c>.</para>
///
/// <para>The gate now asks the mesh's own floor rule first. Every assertion is two-sided: the
/// answer must name the requirement AND must not send the reader to the type's source; an
/// abstaining or silent rule must leave the gate exactly as it was.</para>
/// </summary>
public class GateAnswersABelowFloorTypeAtOnceTest
{
    private const string TypePath = "TimeTracking/AbsenceStep";

    private const string Unmet =
        "package 'TimeTracking' requires Crm@^4.2.0, but this mesh holds package 'Crm' at 4.0.0 "
        + "(content only — no module), which does not satisfy it";

    /// <summary>A floor rule that answers what the test gives it and counts the calls.</summary>
    private sealed class Floor(Func<string, IObservable<string?>> unmet) : INodeTypeDependencyFloor
    {
        /// <summary>How many times the gate asked.</summary>
        public int Calls { get; private set; }

        /// <inheritdoc />
        public IObservable<string?> Unmet(string nodeTypePath)
        {
            Calls++;
            return unmet(nodeTypePath);
        }
    }

    private static Task<string?> Ask(INodeTypeDependencyFloor? floor, TimeSpan budget) =>
        PluginGateRunner.UnmetDependencyFloor(floor, TypePath, budget).FirstAsync().Await();

    /// <summary>An unmet floor comes back verbatim, from one call.</summary>
    [Fact]
    public async Task An_unmet_floor_is_returned_verbatim()
    {
        var floor = new Floor(path => Observable.Return<string?>(path == TypePath ? Unmet : null));

        Assert.Equal(Unmet, await Ask(floor, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, floor.Calls);
    }

    /// <summary>A met floor and an absent rule both abstain.</summary>
    [Fact]
    public async Task A_met_floor_and_an_absent_rule_both_abstain()
    {
        Assert.Null(await Ask(new Floor(_ => Observable.Return<string?>(null)), TimeSpan.FromSeconds(5)));
        Assert.Null(await Ask(null, TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// A rule that never answers, answers nothing or faults must not become a new way for the gate
    /// to hang or fail: it abstains, and the type is judged exactly as before.
    /// </summary>
    [Fact]
    public async Task A_silent_empty_or_faulting_rule_abstains_within_its_budget()
    {
        var started = DateTime.UtcNow;
        Assert.Null(await Ask(new Floor(_ => Observable.Never<string?>()), TimeSpan.FromMilliseconds(200)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10),
            "a silent floor rule must be bounded by the budget the gate gives it");

        Assert.Null(await Ask(new Floor(_ => Observable.Empty<string?>()), TimeSpan.FromSeconds(5)));
        Assert.Null(await Ask(
            new Floor(_ => Observable.Throw<string?>(new InvalidOperationException("read failed"))),
            TimeSpan.FromSeconds(5)));
    }

    /// <summary>The result for a below-floor type: Failed, the requirement named, render and Tests skipped.</summary>
    [Fact]
    public void A_below_floor_type_fails_its_compile_check_naming_the_requirement()
    {
        var result = PluginGateRunner.BelowDependencyFloor(
            new NodeTypeResult(TypePath, "TimeTracking"), declaresTestsArea: true, Unmet);

        // A determined verdict, not a timeout: Failed, never Inconclusive.
        Assert.Equal(CheckOutcome.Failed, result.Compile);
        Assert.True(result.Compile.Fails());
        Assert.False(result.Success);
        Assert.Equal(CheckOutcome.Skipped, result.Render);
        Assert.Equal(CheckOutcome.Skipped, result.Tests);

        Assert.Contains("requires Crm@^4.2.0", result.CompileDetail);
        Assert.Contains("`requires`", result.CompileDetail);
        Assert.Contains("source was not judged", result.CompileDetail);
        Assert.DoesNotContain("TIMEOUT", result.CompileDetail);
    }
}
