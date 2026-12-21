using System;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A move's copy leg is one rung INSIDE the move</b> (MeshWeaver#9855, a recurrence of #9035).
///
/// <para>The move's copy leg used to run under the SAME bound as the move (<c>MeshOperationOptions.Timeout</c>),
/// started after the pre-flight — so the copy's own verdict could never fire first (the #1198
/// equal-rungs defect), and a copy that was merely SLOW landed near the end of the move's budget. The
/// delete leg then had only the remainder, the move's deadline fired inside it, and the move answered
/// <c>[MoveNode] … reached no verdict … stalled at stage delete-source</c> — Unknown, with the subtree
/// at BOTH paths: the outcome telemetry reported from a live instance.</para>
///
/// <para><b>The forced interleaving:</b> the target's write is held (the copy is slow) and released
/// after most of the move's budget has passed, and the source's delete is held (the delete leg cannot
/// finish in what is left). Unfixed, the held write is released at <see cref="SlowCopyRelease"/>, the
/// copy lands, the delete leg reaches the held delete and the move stalls at <c>delete-source</c>.
/// Fixed, the copy runs under a bound nested inside what is left of the move's
/// (<see cref="MeshOperationOptions.Nest"/>: 3 s of a 6 s budget), so it answers in the copy stage
/// first, the delete leg never runs, and the source is untouched.</para>
///
/// <para><b>Control:</b> the same holds released promptly — the move relocates.</para>
/// </summary>
public class ASlowMoveCopyLegLeavesTheDeleteItsShareTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(6);

    /// <summary>The move's verdict arrives by its deadline; the slack covers its propagation.</summary>
    private static readonly TimeSpan Window = Budget + TimeSpan.FromSeconds(8);

    /// <summary>
    /// When the slow copy's held write is released: after the nested copy bound (3 s at this budget)
    /// and well before the move's own (6 s), so an un-nested copy lands and leaves the delete leg 1.5 s.
    /// </summary>
    private static readonly TimeSpan SlowCopyRelease = TimeSpan.FromSeconds(4.5);

    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage())
            .ConfigureServices(services => services.AddSingleton(new MeshOperationOptions { Timeout = Budget }));

    [Fact(Timeout = 60_000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled,
        "the copy leg's nested deadline answering a slow copy is the behaviour under test")]
    public async Task ASlowCopyLeg_IsAnsweredInTheCopyStage_AndTheDeleteNeverRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        var (source, target) = await Seed("slow", ct);

        using var deletes = Storage.HoldDeletes(source);
        using var writes = Storage.HoldWrites(target);
        var answered = Move(source, target, ct);
        await writes.Arrivals.FirstAsync().Should().Within(TestTimeouts.Convergence)
            .Emit("the premise: the copy leg reached the target's write and is held there", ct);

        // The slow copy: its write is let through once most of the move's budget has gone — or as soon
        // as the move has answered, whichever comes first.
        using var release = Observable.Timer(SlowCopyRelease)
            .Select(_ => System.Reactive.Unit.Default)
            .Amb(answered.ToObservable().Select(_ => System.Reactive.Unit.Default))
            .Subscribe(_ => writes.Release());

        var response = await answered;
        response.Success.Should().BeFalse("the copy did not land inside its share of the move's budget");
        response.Error.Should().NotContain("delete-source",
            "a slow COPY must be answered in the copy stage, never as a delete leg starved of time");
        response.RejectionReason.Should().NotBe(NodeMoveRejectionReason.Unknown,
            "nothing at the source was touched, so the answer is never 'where the data is is unknown'");
        deletes.ArrivalCount.Should().Be(0, "the delete leg runs only after a copy that landed in time");
        (await Storage.Inner.Read(source, Mesh.JsonSerializerOptions).DefaultIfEmpty(null)
                .Should().Within(TestTimeouts.Convergence).Emit("the store answers", ct))
            .Should().NotBeNull("a move whose copy did not land leaves its source where it is");
    }

    /// <summary>The control: the same holds released promptly — the move relocates.</summary>
    [Fact(Timeout = 60_000)]
    public async Task APromptCopyLeg_StillRelocates()
    {
        var ct = TestContext.Current.CancellationToken;
        var (source, target) = await Seed("prompt", ct);

        var deletes = Storage.HoldDeletes(source);
        var writes = Storage.HoldWrites(target);
        var answered = Move(source, target, ct);
        await writes.Arrivals.FirstAsync().Should().Within(TestTimeouts.Convergence)
            .Emit("the copy leg reached the target's write", ct);
        writes.Release();
        await deletes.Arrivals.FirstAsync().Should().Within(TestTimeouts.Convergence)
            .Emit("the copy landed and the delete leg reached the store", ct);
        deletes.Release();

        var response = await answered;
        response.Success.Should().BeTrue(response.Error ?? "both legs finished inside their shares");
    }

    private async Task<(string Source, string Target)> Seed(string name, CancellationToken ct)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var source = $"{TestPartition}/{name}-{suffix}";
        await Access.RunAsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(source) with
            {
                NodeType = "Markdown", Name = "source", State = MeshNodeState.Active,
            }))
            .Should().Within(TestTimeouts.Convergence).Emit("the source exists first", ct);
        return (source, $"{TestPartition}/{name}-landed-{suffix}");
    }

    private Task<MoveNodeResponse> Move(string source, string target, CancellationToken ct)
        => ObserveNodeOperation(new MoveNodeRequest(source, target))
            .Select(d => d.Message)
            .Do(r => Output.WriteLine($"MOVE {source} -> {target}: success={r.Success} reason={r.RejectionReason} error={r.Error}"))
            .Should().Within(Window).Emit("the move reaches a verdict by its deadline", ct);
}
