using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 MeshWeaver#9684: the silo stop waited for each grain hub's <see cref="IMessageHub.DisposalCompleted"/> before disposing the serial
/// write lanes (#9543) — but a hub's final flush is a REACTIVE dispose action, fire-and-forget by design, and
/// <see cref="IMessageHub.DisposalCompleted"/> fires without it. So the wait settled while the flushes were still queued, the lanes were
/// disposed under them, and every one was refused at the same millisecond ("Write lane 'pg:Postgres:…' was disposed before this write's
/// turn") — control, 2026-12-21 07:29Z and 07:59Z, on a build that carried #9543. What the grain registers now
/// (<see cref="MessageHubGrainDisposal.UntilFlushed"/>) settles only once the dispose actions have terminated.
/// </summary>
public class DisposeActionFlushBeforeLaneDisposalTest(ITestOutputHelper output) : HubTestBase(output)
{
    /// <summary>
    /// THE REGRESSION PIN, with a real hub: its dispose action is a write that reaches the lane only after the hub has reported itself
    /// disposed. The tracked disposal must still be pending then, and settle only once the write has run.
    /// </summary>
    [Fact]
    public async Task TheTrackedDisposal_WaitsForTheHubsReactiveDisposeAction()
    {
        using var registry = new IoPoolRegistry();
        var lane = registry.GetSerialLane("pg:test:triage", registry.Get(IoPoolNames.FileSystem));
        var release = new AsyncSubject<Unit>();
        var wrote = 0;
        var hub = GetHost();
        // The flush: a write on the lane, issued once the test lets it (i.e. after DisposalCompleted).
        hub.RegisterForDisposal(_ => release.SelectMany(_ => lane.Run(_ =>
        {
            Volatile.Write(ref wrote, 1);
            return Task.FromResult(Unit.Default);
        })));

        hub.Dispose();
        registry.TrackDisposalBeforeRelease(MessageHubGrainDisposal.UntilFlushed(hub), hub.Address.ToString());
        await hub.DisposalCompleted.Timeout(TestTimeouts.Convergence).FirstOrDefaultAsync().RunAsync(TestContext.Current.CancellationToken);

        registry.PendingDisposalCount.Should().Be(1,
            "the hub reported itself disposed but its dispose-action flush has not run: the stop must still wait for it — settling here is "
            + "the burst of refusals of #9684");

        release.OnNext(Unit.Default);
        release.OnCompleted();
        var stillRunning = await registry.WhenTrackedDisposalsSettled(TestTimeouts.Convergence)
            .Timeout(TestTimeouts.Convergence).FirstAsync().RunAsync(TestContext.Current.CancellationToken);

        stillRunning.Should().BeEmpty("the flush ran, so the disposal settled inside the budget");
        Volatile.Read(ref wrote).Should().Be(1, "the flush's write ran before anything disposed the lane");
        registry.PendingDisposalCount.Should().Be(0);
    }

    /// <summary>Control: a hub with no reactive dispose action settles as soon as it reports itself disposed.</summary>
    [Fact]
    public async Task AHubWithoutDisposeActions_SettlesWithItsDisposal()
    {
        var hub = GetHost();
        hub.Dispose();
        var settled = await MessageHubGrainDisposal.UntilFlushed(hub)
            .Timeout(TestTimeouts.Convergence).FirstAsync().RunAsync(TestContext.Current.CancellationToken);
        settled.Should().Be(Unit.Default);
    }

    /// <summary>Control: a dispose action that FAULTS still settles the wait (it is logged as [DISPOSE-ACTION]); it must not hold the stop.</summary>
    [Fact]
    public async Task AFaultingDisposeAction_StillSettles()
    {
        var hub = GetHost();
        hub.RegisterForDisposal(_ => Observable.Throw<Unit>(new InvalidOperationException("flush refused")));
        hub.Dispose();
        var settled = await MessageHubGrainDisposal.UntilFlushed(hub)
            .Timeout(TestTimeouts.Convergence).FirstAsync().RunAsync(TestContext.Current.CancellationToken);
        settled.Should().Be(Unit.Default);
    }
}
