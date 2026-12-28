using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#10132 in its measured shape: the hub of a NodeType node, configured by the mesh like
/// every other, asks other hubs for data with <c>hub.Observe(new GetDataRequest(…))</c>, lets go, and
/// is still starting when the <see cref="GetDataResponse"/>s arrive. On the build instance 510 of the
/// 512 deliveries parked on such a hub were these replies, and the hub then refused real requests.
///
/// <para>The rule under test spares a reply the hub has a handler for, so it helps here only if a
/// NodeType hub has none for <see cref="GetDataResponse"/>. The test asserts that on the real hub.</para>
/// </summary>
public class LateReadRepliesDoNotFillAStartingNodeTypeHubTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Gate = "test-still-starting";
    private const string TypeId = "LateReadReplyType";
    private const string TypePath = $"{TestPartition}/{TypeId}";

    /// <summary>Mirror of the internal <c>MessageService.MaxDeferredMessages</c>.</summary>
    private const int Cap = 512;

    /// <summary>Tells the other hub to answer every read it holds, then to send <see cref="Marker"/>.</summary>
    private record AnswerAll;

    /// <summary>Sent after every reply; the starting hub parks it.</summary>
    private record Marker;

    /// <summary>What the held gate was asked to park, by message type.</summary>
    private readonly ConcurrentDictionary<string, string> askedToPark = new();

    private readonly ReplaySubject<bool> markerParked = new(1);

    /// <summary>The reads that waited for the gate.</summary>
    private readonly ReplaySubject<string> readsParked = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureDefaultNodeHub(config => config.Address.ToString() == TypePath
                ? config.WithTypes(typeof(AnswerAll), typeof(Marker))
                    .WithHandler<Marker>((_, delivery) => delivery.Processed())
                    .WithInitializationGate(Gate, Park)
                : config);

    private bool Park(IMessageDelivery delivery)
    {
        askedToPark.TryAdd(delivery.Id, delivery.Message.GetType().Name);
        if (delivery.Message is Marker)
            markerParked.OnNext(true);
        if (delivery.Message is GetDataRequest)
            readsParked.OnNext(delivery.Id);
        return false;
    }

    private static int DeferredDepth(IMessageHub hub)
        => Regex.Matches(hub.GetDisposalDiagnostics(), @"deferred=(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value))
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>The message types the hub's configuration has handlers for. The list is internal.</summary>
    private static IReadOnlyCollection<Type> HandledTypes(IMessageHub hub)
    {
        var handlers = typeof(MessageHubConfiguration)
            .GetProperty("MessageHandlers", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetValue(hub.Configuration);
        return ((System.Collections.IEnumerable)handlers!).Cast<object>()
            .Select(item => (Type)item.GetType().GetProperty("MessageType")!.GetValue(item)!)
            .ToArray();
    }

    /// <summary>
    /// <b>Fail-without:</b> the replies are parked until the cap is full, and the read sent last is
    /// refused instead of answered.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task LateReadReplies_AreNotParked_AndAReadIsAnsweredOnceTheHubHasStarted()
    {
        var ct = TestContext.Current.CancellationToken;
        await NodeFactory.CreateNode(new MeshNode(TypeId, TestPartition)
            {
                Name = TypeId,
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition { Configuration = "config => config" },
            })
            .Should().Within(TestTimeouts.Convergence).Emit("the NodeType node must exist first", ct);

        // Touched only by the other hub's own turns, which run one at a time.
        var held = ImmutableList<IMessageDelivery<GetDataRequest>>.Empty;
        var other = Mesh.GetHostedHub(new Address("latereads", "1"), config => config
            .AddData()
            .WithTypes(typeof(AnswerAll), typeof(Marker))
            .WithHandler<GetDataRequest>((_, delivery) =>
            {
                held = held.Add(delivery);
                return delivery.Processed();
            })
            .WithHandler<AnswerAll>((hub, delivery) =>
            {
                foreach (var read in held)
                    hub.Post(new GetDataResponse(null, 1), o => o.ResponseFor(read));
                hub.Post(new Marker(), o => o.WithTarget(delivery.Sender));
                return delivery.Processed();
            }))!;

        // A read routed to the node activates its hub the production way. Asking the mesh hub to host
        // the address instead would build a bare hub with none of the node configuration.
        var reader = Mesh.ReadIssuingHub();
        using var activating = reader
            .Observe(new GetDataRequest(new MeshNodeReference()), o => o.WithTarget(new Address(TypePath)))
            .Subscribe(_ => { }, _ => { });
        await readsParked.Should().Within(TestTimeouts.Convergence).Emit("the node's hub is starting", ct);
        var typeHub = Mesh.GetHostedHub(new Address(TypePath), HostedHubCreation.Never)!;
        var handled = HandledTypes(typeHub);
        Output.WriteLine($"{TypePath} handles: {string.Join(", ", handled.Select(t => t.Name).Order())}");
        handled.Should().Contain(typeof(GetDataRequest), "the list is the one of a hub that serves data");
        handled.Where(type => type.IsAssignableFrom(typeof(GetDataResponse))).Should().BeEmpty(
            "a NodeType hub has no handler, not even a general one, for the reply to a read");

        for (var i = 0; i < Cap + 50; i++)
            typeHub.Observe(new GetDataRequest(new MeshNodeReference()), o => o.WithTarget(other.Address))
                .Subscribe(_ => { }, _ => { })
                .Dispose();
        typeHub.Post(new AnswerAll(), o => o.WithTarget(other.Address));
        await markerParked.Should().Within(TestTimeouts.Convergence)
            .Emit("the marker follows the replies and waits for the gate", ct);

        Output.WriteLine("asked to park: " + string.Join(", ",
            askedToPark.Values.GroupBy(name => name).Select(g => $"{g.Count()}x {g.Key}")));
        askedToPark.Values.Should().NotContain(nameof(GetDataResponse), "no late reply waits for the gate");
        DeferredDepth(typeHub).Should().BeLessThan(50, "the replies take no room from real requests");

        var answer = new ReplaySubject<GetDataResponse>();
        var parkedBefore = askedToPark.Values.Count(name => name == nameof(GetDataRequest));
        using var asked = reader
            .Observe(new GetDataRequest(new MeshNodeReference()), o => o.WithTarget(typeHub.Address))
            .Subscribe(d => answer.OnNext(d.Message), answer.OnError);
        await readsParked.Skip(parkedBefore).Should().Within(TestTimeouts.Convergence).Emit("the read waits for the gate", ct);
        typeHub.OpenGate(Gate).Should().BeTrue();
        (await answer.Should().Within(TestTimeouts.Convergence)
                .Emit("the read was parked, not refused, and is answered once the hub has started", ct))
            !.Error.Should().BeNull();
    }
}
