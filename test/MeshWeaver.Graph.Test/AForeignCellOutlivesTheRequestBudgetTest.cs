using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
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
        private volatile string? connection = "first";
        private volatile bool namesConnections = true;
        public void Disconnect() => connection = null;
        public void Reconnect() => connection = "second";
        public void HideConnections() => namesConnections = false;
        public bool IsConnected(Address address) => connection is not null;
        public string? ConnectionId(Address address) => namesConnections ? connection : null;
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
    /// (#9903) A gate that crashed is back at the same address within seconds. It is connected again, but
    /// it never saw the old run through, so the run must end instead of staying Running for good.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task AWorkerThatReconnected_DoesNotKeepTheRunItLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var (worker, received) = StartWorker();
        using var _ = worker;
        var activity = await Run(await CreatePythonCell(ct), ct);
        await received.WaitAsync(Bound, ct);

        presence.Reconnect();
        var ended = await When(activity, log => log.Status.IsTerminal(), ct);
        ended.Status.Should().Be(ActivityStatus.Failed);
        ended.Messages.Should().Contain(m => m.MessageKey == "activity.codeRun.workerLost");
    }

    /// <summary>
    /// (#9903) Where nobody can tell whether the worker is still there, the request budget is the only
    /// thing that can end a silent run.
    /// </summary>
    [Fact(Timeout = 180_000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.RequestTimeout,
        "the request budget ending the run is the behaviour under test")]
    public async Task ARunWhoseConnectionIsUnknown_EndsWithTheRequestBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        presence.HideConnections();
        var (worker, received) = StartWorker();
        using var _ = worker;
        var activity = await Run(await CreatePythonCell(ct), ct);
        await received.WaitAsync(Bound, ct);

        var ended = await When(activity, log => log.Status.IsTerminal(), ct);
        ended.Status.Should().Be(ActivityStatus.Failed);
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

    /// <summary>
    /// (#9903) When the cell's hub goes away mid-run, its worker usually goes with it, so the run ends. A
    /// worker that lives on settles it after all: its result, which carries no base values, wins.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ARunWhoseHubGoesAway_Ends_AndALivingWorkersResultStillWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var (worker, received) = StartWorker();
        using var _ = worker;
        var cell = await CreatePythonCell(ct);
        var activity = await Run(cell, ct);
        await received.WaitAsync(Bound, ct);

        var cellHub = Mesh.GetHostedHub(new Address(cell), HostedHubCreation.Never);
        Assert.NotNull(cellHub);
        cellHub.Dispose();
        (await When(activity, log => log.Status.IsTerminal(), ct)).Status.Should().Be(ActivityStatus.Failed);

        // Exactly what the Python and Node workers post when a script ends.
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        await access.RunAsSystem(() => RequestHub.Observe(
                new PatchDataRequest(new MeshNodeReference(),
                    new RawJson("""{"content":{"status":"Succeeded","returnValue":42}}""")),
                o => o.WithTarget(new Address(activity))))
            .FirstAsync().Timeout(Bound).Await(ct);
        await When(activity, log => log.Status == ActivityStatus.Succeeded, ct);
    }

    /// <summary>
    /// (#9903) The dispatcher may still see the run as Running when it gives the worker up. Its write is
    /// then merged by the owner against the settled run, and must not change the worker's verdict.
    /// </summary>
    [Fact]
    public void ALostWorkerWrittenFromAStaleCopy_DoesNotChangeASettledStatus()
    {
        var options = Mesh.JsonSerializerOptions;
        JsonObject Json(ActivityLog log) => Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(log, options));
        var running = new ActivityLog(ActivityCategory.Unknown) { Status = ActivityStatus.Running };
        var stale = Json(running);
        var given = Json(running.Append(WorkerLost("python", "py/python-kernel")) with
        {
            Status = ActivityStatus.Failed, End = DateTime.UtcNow,
        });
        var patch = new JsonObject(given.Where(field => !JsonNode.DeepEquals(field.Value, stale[field.Key]))
            .Select(field => KeyValuePair.Create(field.Key, field.Value?.DeepClone())));
        var live = Json(running with { Status = ActivityStatus.Succeeded, End = DateTime.UtcNow.AddSeconds(-1) });

        patch.ContainsKey("status").Should().BeTrue("the write under test does change the status");
        MeshNodePatchMerge.Apply(live, patch, MeshNodePatchMerge.ExtractBaseValues(stale, patch));

        var settled = live.Deserialize<ActivityLog>(options);
        Assert.NotNull(settled);
        settled.Status.Should().Be(ActivityStatus.Succeeded);
    }

    [Fact]
    public void AWorkerIsLostOnlyAfterTwoAbsentBudgets_AndThatEndsTheWait()
    {
        var budget = new Subject<Unit>();
        var connected = true;
        var states = new List<ForeignRunWait>();
        var completed = false;
        using var subscription = ForeignRunWaits(budget.Take(1), () => connected)
            .Subscribe(states.Add, () => completed = true);

        void Elapse(bool isConnected) { connected = isConnected; budget.OnNext(Unit.Default); }

        Elapse(true);
        Elapse(false);
        Elapse(true);
        Elapse(false);
        states.Should().OnlyContain(s => s == ForeignRunWait.Overdue);
        completed.Should().BeFalse();
        Elapse(false);
        states[^1].Should().Be(ForeignRunWait.WorkerLost);
        completed.Should().BeTrue();
        budget.HasObservers.Should().BeFalse("nothing keeps polling after the run ended");
    }
}
