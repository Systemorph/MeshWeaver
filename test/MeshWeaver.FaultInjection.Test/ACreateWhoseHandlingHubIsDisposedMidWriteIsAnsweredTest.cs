using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// <b>A create whose handling hub is disposed while its write is in flight is still answered</b>
/// (MeshWeaver#9250).
///
/// <para>The create handler's post-creation leg runs in the OnNext of the store write. It used to
/// resolve its timeout reporter from the handling hub's container THERE. When that hub was disposed
/// while the write was in flight, the resolve threw <see cref="ObjectDisposedException"/> out of the
/// observer: on Postgres the serial write lane logged
/// <c>[SerialWriteLane] the caller of a write on lane … threw while receiving its OnNext</c> at Error
/// (74 times on the control instance by 2026-12-20, stack: <c>HandleCreateNodeRequest</c> →
/// <c>TimeoutTerminalReporter</c> → <c>MeshServiceProvider.Resolve</c>), and the requester was never
/// answered. The reporter is now resolved once, on the handler's turn.</para>
///
/// <para><b>The forced interleaving.</b> <see cref="FaultInjectingStorageAdapter.HoldWrites"/> holds the
/// create's write after it reached the store; the handling hub is disposed and the test waits for it to
/// be DEAD; only then is the write released. Two positive signals: the requester is answered (the
/// disposal arm's "disposed before the create chain reached a verdict"), and releasing the write
/// delivers it to the create chain's observer without that observer throwing. Without the fix the
/// release throws the same <see cref="ObjectDisposedException"/>, from the same frames, as production
/// logged.</para>
/// </summary>
public class ACreateWhoseHandlingHubIsDisposedMidWriteIsAnsweredTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage());

    [Fact(Timeout = 120_000)]
    public async Task TheRequesterIsAnswered_AfterTheHandlingHubIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestPartition}/cdm{Guid.NewGuid().ToString("N")[..10]}";
        var handler = Mesh.GetHostedHub(
            new Address("create-handler", Guid.NewGuid().ToString("N")[..8]),
            c => c.WithNodeOperationHandlers());

        using var hold = Storage.HoldWrites(path);
        var answered = new ReplaySubject<Notification<CreateNodeResponse>>();
        using var create = Access.RunAsSystem(() => Mesh.NodeOperationIssuingHub().Observe<CreateNodeResponse>(
                new CreateNodeRequest(MeshNode.FromPath(path) with
                {
                    NodeType = "Markdown", Name = "held", State = MeshNodeState.Active,
                }),
                o => o.WithTarget(handler.Address)).Select(d => d.Message))
            .Materialize()
            .Subscribe(answered);
        await hold.Arrivals.Should().Within(TestTimeouts.Convergence)
            .Emit("the create was admitted and its write reached the store", ct);

        // Recorded from BEFORE the dispose, and read once more after the feed ends: a fast teardown may
        // complete the feed without this test ever seeing the Dead transition on it.
        var levels = new ReplaySubject<MessageHubRunLevel>();
        using var levelFeed = handler.RunLevelChanged.Subscribe(levels);
        handler.Dispose();
        await levels.Concat(Observable.Defer(() => Observable.Return(handler.RunLevel)))
            .Where(level => level >= MessageHubRunLevel.Dead)
            .Should().Within(TestTimeouts.Convergence).Emit("the premise: the handling hub is gone before its write returns", ct);

        // The write returns into the create chain's OnNext on this thread: an observer that throws
        // surfaces here (in production, the serial write lane catches it and logs it at Error).
        Exception? thrownByTheObserver = null;
        try
        {
            hold.Release();
        }
        catch (ObjectDisposedException e)
        {
            thrownByTheObserver = e;
        }
        thrownByTheObserver.Should().BeNull(
            $"the create chain's observer resolves nothing from the disposed hub ({thrownByTheObserver?.Message})");

        var outcome = await answered.Where(n => n.Kind != NotificationKind.OnCompleted)
            .Should().Within(TestTimeouts.Convergence).Emit("the requester is answered", ct);
        outcome.Kind.Should().Be(NotificationKind.OnNext, $"the requester gets a response ({outcome.Exception?.Message})");
        var stored = await Storage.Inner.Read(path, Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the released write lands", ct);
        stored.Should().NotBeNull("the write the dead hub issued still reached the store");
    }

    /// <summary>
    /// 🚨 A create that ARRIVES while its handling hub is in <c>DisposeHostedHubs</c> is refused, not
    /// left silent, and nothing is written (MeshWeaver#9563). It is sent from the teardown of a hub the
    /// handling hub hosts, and that teardown does not end before the answer is in: so the handling hub
    /// is in that phase both when the create arrives and when it is answered.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ACreateArrivingInDisposeHostedHubs_IsRefused_AndNothingIsWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestPartition}/cdd{Guid.NewGuid().ToString("N")[..10]}";
        var handler = Mesh.GetHostedHub(
            new Address("create-handler", Guid.NewGuid().ToString("N")[..8]),
            c => c.WithNodeOperationHandlers());
        var hosted = handler.GetHostedHub(new Address("hosted", Guid.NewGuid().ToString("N")[..8]), c => c);

        var readings = new ReplaySubject<(MessageHubRunLevel AtSend, MessageHubRunLevel AtAnswer, Notification<CreateNodeResponse>? Answer)>();
        hosted.RegisterForDisposal((IMessageHub _) =>
        {
            var atSend = handler.RunLevel;
            Notification<CreateNodeResponse>? answer = null;
            using var create = Access.RunAsSystem(() => Mesh.NodeOperationIssuingHub().Observe<CreateNodeResponse>(
                    new CreateNodeRequest(MeshNode.FromPath(path) with
                    {
                        NodeType = "Markdown", Name = "late", State = MeshNodeState.Active,
                    }),
                    o => o.WithTarget(handler.Address)).Select(d => d.Message))
                .Materialize()
                .Subscribe(n => Interlocked.CompareExchange(ref answer, n, null));
            SpinWait.SpinUntil(() => Volatile.Read(ref answer) is not null, TestTimeouts.Convergence);
            readings.OnNext((atSend, handler.RunLevel, Volatile.Read(ref answer)));
        });
        handler.Dispose();

        var reading = await readings.Should().Within(2 * TestTimeouts.Convergence).Emit("the hosted hub's teardown ran", ct);
        Output.WriteLine($"sent at {reading.AtSend}, answered at {reading.AtAnswer}: {reading.Answer}");
        reading.AtSend.Should().Be(MessageHubRunLevel.DisposeHostedHubs, "the premise: the handling hub waits for its hosted hub");
        reading.Answer.Should().NotBeNull("the requester is answered while the hub is still leaving");
        reading.AtAnswer.Should().Be(MessageHubRunLevel.DisposeHostedHubs, "the answer did not wait for the hub to be gone");
        (reading.Answer!.Kind == NotificationKind.OnError || !reading.Answer.Value.Success)
            .Should().BeTrue("a hub that is leaving refuses the create");
        var stored = await Storage.Inner.Read(path, Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the store answers", ct);
        stored.Should().BeNull("a refused create wrote nothing");
    }
}
