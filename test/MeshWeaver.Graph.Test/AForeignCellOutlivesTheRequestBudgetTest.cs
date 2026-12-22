using System;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Kernel;
using MeshWeaver.Kernel.Hub;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static MeshWeaver.Graph.Configuration.CodeNodeType;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// (#9204) A foreign-language cell may compute for longer than the dispatcher's request budget: the
/// elapsed budget is a notice while the worker is connected, and ends the run only once the worker is
/// gone. The worker is a real hub registered at the address the Python gate uses; only WHEN it answers
/// and whether it is connected are the test's.
/// </summary>
public class AForeignCellOutlivesTheRequestBudgetTest(ITestOutputHelper output) : CSharpCellRunTestBase(output)
{
    private static readonly TimeSpan ShortBudget = TimeSpan.FromSeconds(1);

    private sealed class Presence : IParticipantPresence
    {
        private volatile bool connected = true;
        public void Disconnect() => connected = false;
        public bool IsConnected(Address address) => connected;
    }

    private readonly Presence presence = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services => services.AddSingleton<IParticipantPresence>(presence))
            .ConfigureDefaultNodeHub(c =>
            {
                var address = c.Address.ToString();
                return address.Contains("/cell", StringComparison.Ordinal)
                       && !address.Contains("/_Activity/", StringComparison.Ordinal)
                    ? c.WithRequestTimeout(ShortBudget)
                    : c;
            });

    /// <summary>A worker that receives the submission and answers only when the test says so.</summary>
    private (IMessageHub Hub, Task<IMessageDelivery<SubmitCodeRequest>> Received) StartWorker()
    {
        var received = new TaskCompletionSource<IMessageDelivery<SubmitCodeRequest>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = Mesh.ServiceProvider.CreateMessageHub(ResolveKernelAddress("python", ""), c =>
        {
            c.TypeRegistry.WithType(typeof(SubmitCodeRequest), nameof(SubmitCodeRequest));
            c.TypeRegistry.WithType(typeof(SubmitCodeResponse), nameof(SubmitCodeResponse));
            return ConfigureClient(c).WithHandler<SubmitCodeRequest>((_, request) =>
            {
                received.TrySetResult(request);
                return request.Processed();
            });
        })!;
        return (hub, received.Task);
    }

    private async Task<string> CreatePythonCell(CancellationToken ct)
    {
        var path = await CreateCell("print(1)", ct);
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        await access.RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(path)
                .Update<CodeConfiguration>(code => code with { Language = "python" }))
            .FirstAsync().Timeout(Bound).Await(ct);
        return path;
    }

    private async Task<ActivityLog> When(string activity, Func<ActivityLog, bool> predicate, CancellationToken ct)
        => (await Mesh.GetWorkspace().GetMeshNodeStream(activity)
            .Select(node => node?.ContentAs<ActivityLog>(Mesh.JsonSerializerOptions))
            .Where(log => log is not null && predicate(log))
            .FirstAsync().Timeout(Bound).Await(ct))!;

    [Fact(Timeout = 180_000)]
    public async Task AConnectedWorkerKeepsItsRun_AndALostOneEndsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (worker, received) = StartWorker();
        using var _ = worker;
        var activity = await Run(await CreatePythonCell(ct), ct);
        await received.WaitAsync(Bound, ct);

        // The budget has elapsed (the notice says so) and the run is still the worker's. Before the fix
        // the same instant failed it: "python run failed: TimeoutException".
        var waiting = await When(activity,
            log => log.Status.IsTerminal() || log.Messages.Any(KernelReplyOverdue.IsNotice), ct);
        waiting.Status.Should().Be(ActivityStatus.Running, "a connected worker may compute for as long as it needs");

        presence.Disconnect();
        var ended = await When(activity, log => log.Status.IsTerminal(), ct);
        ended.Status.Should().Be(ActivityStatus.Failed, "a worker that is gone can never answer, so the run must end");
        ended.Messages.Should().Contain(m => m.MessageKey == "activity.codeRun.workerLost");
    }

    /// <summary>
    /// The worker settles the activity and then replies. When the connection drops between the two, the
    /// run is finished: nothing may be written on it any more, neither a lost worker nor an overdue notice.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ARunTheWorkerSettled_IsLeftAlone_WhenItsReplyIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var (worker, received) = StartWorker();
        using var _ = worker;
        var activity = await Run(await CreatePythonCell(ct), ct);
        await received.WaitAsync(Bound, ct);
        await When(activity, log => log.ReplyOverdueSince is not null, ct);

        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        await access.RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(activity)
                .Update<ActivityLog>(log => log with { Status = ActivityStatus.Succeeded, End = DateTime.UtcNow }))
            .FirstAsync().Timeout(Bound).Await(ct);
        var settled = await When(activity, log => log.Status == ActivityStatus.Succeeded, ct);
        presence.Disconnect();

        await Mesh.GetWorkspace().GetMeshNodeStream(activity)
            .Select(node => node?.ContentAs<ActivityLog>(Mesh.JsonSerializerOptions))
            .Where(log => log is not null
                          && (log.Status != ActivityStatus.Succeeded || log.ReplyOverdueSince != settled.ReplyOverdueSince))
            .Should().NotEmit(ShortBudget * 4, "a settled run is not touched by an elapsed budget");
    }

    [Fact]
    public void AWorkerIsLostOnlyAfterTwoAbsentBudgets_AndThatEndsTheWait()
    {
        var budget = new Subject<Unit>();
        var connected = true;
        var states = new System.Collections.Generic.List<ForeignRunWait>();
        var completed = false;
        using var subscription = ForeignRunWaits(budget.Take(1), () => connected)
            .Subscribe(states.Add, () => completed = true);

        void Elapse(bool isConnected) { connected = isConnected; budget.OnNext(Unit.Default); }

        Elapse(true);
        Elapse(false);
        Elapse(true); // reconnected in time: keeps its run
        Elapse(false);
        states.Should().OnlyContain(s => s == ForeignRunWait.Overdue);
        completed.Should().BeFalse();
        Elapse(false);
        states[^1].Should().Be(ForeignRunWait.WorkerLost);
        completed.Should().BeTrue();
        budget.HasObservers.Should().BeFalse("nothing keeps polling after the run ended");
    }
}
