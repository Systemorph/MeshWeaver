using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Deleting a node somebody has read sends nothing to the deleted address (found while reading the logs for MeshWeaver#10279).
///
/// <para>The shared stream cache drops its stream when it hears of the delete, and the stream's release
/// posted an <see cref="UnsubscribeRequest"/> to the owner. The owner was gone, so the router searched the
/// store and logged <c>[ROUTE] NotFound</c> once per deleted node. Imports that change nothing remove
/// their activity, so a portal logged dozens of such lines per sync.</para>
/// </summary>
public class ADeletedNodeIsNotSentAnUnsubscribeTest(ADeletedNodeIsNotSentAnUnsubscribeTest.Fixture fixture)
    : IClassFixture<ADeletedNodeIsNotSentAnUnsubscribeTest.Fixture>
{
    /// <summary>The delete sends nothing to the node; a message the cache's hub does send is seen.</summary>
    [Fact]
    public async Task DeletingANodeThatWasRead_SendsNothingToItsAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        var silo = ((InProcessSiloHandle)fixture.Cluster.Silos[0]).SiloHost.Services;
        var hub = silo.GetRequiredService<IMessageHub>();
        var access = silo.GetRequiredService<AccessService>();
        var mesh = silo.GetRequiredService<IMeshService>();
        var sent = silo.GetRequiredService<SentUnsubscribes>();
        var space = $"gone-{Guid.NewGuid():N}";
        var path = $"{space}/Read";
        var neverThere = $"{space}/NeverThere";

        await access.RunAsSystem(() => mesh.CreateNode(MeshNode.FromPath(path) with
            {
                Name = "Read, then deleted", NodeType = "Markdown", State = MeshNodeState.Active,
            }))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is created", ct);
        await access.RunAsSystem(() => silo.GetRequiredService<IMeshNodeStreamCache>().GetStream(path, hub.JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence).Match(node => node is not null, "the shared cache holds the node's stream", ct);

        var cacheHub = hub.GetHostedHub(
                new Address(MeshNodeCacheIdentity.HubAddressType, hub.Address.Id), HostedHubCreation.Never)
            ?? throw new InvalidOperationException("the read above created the cache's hub");
        // Taken out and put straight back: only to learn which hub runs the stream's release.
        var workspace = (Workspace)cacheHub.GetWorkspace();
        var held = workspace.DetachRemoteStreams(new Address(path), new MeshNodeReference());
        workspace.ParkRemoteStreams(held);
        var streamHub = held.Should().ContainSingle("the cache reads the node over one stream").Subject.Hub;

        await access.RunAsSystem(() => mesh.DeleteNode(path))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is deleted", ct);

        await streamHub.DisposalCompleted
            .Should().Within(TestTimeouts.Convergence).Emit("the cache dropped the stream, and its release has run", ct);

        // CONTROL, and the barrier: the release posts from this same hub, so this message follows it to the router.
        cacheHub.Post(new UnsubscribeRequest("none"), o => o.WithTarget(new Address(neverThere)));
        await sent.Targets.Should().Within(TestTimeouts.Convergence)
            .Match(target => target == neverThere, "the router sees what the cache's hub sends", ct);

        sent.Seen.Should().NotContain(path,
            "the owner and its subscriptions went with the node, so there is nobody to unsubscribe from");
    }

    /// <summary>Two silos over one store that record the unsubscribes their routers see.</summary>
    public class Fixture : TwoSiloCacheUpdateFixture
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(Configurator);
    }

    /// <summary>Registers the capture.</summary>
    public class Configurator : TwoSiloConfigurator
    {
        /// <inheritdoc />
        protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
            builder
                .ConfigureServices(services => services.AddSingleton<SentUnsubscribes>())
                .ConfigureHub(config => config.WithRoutes(routes => routes.WithHandler(delivery =>
                {
                    if (IsUnsubscribe(delivery.Message) && delivery.Target is { } target)
                        routes.Hub.ServiceProvider.GetRequiredService<SentUnsubscribes>().Record(target.Path);
                    return Observable.Return(delivery);
                })));

        /// <summary>By type, never by text: another message may mention the name in its payload.</summary>
        private static bool IsUnsubscribe(object message) =>
            // An earlier route handler may have packaged the message for the wire already.
            message is UnsubscribeRequest
            || message is RawJson raw
            && DeliveryPayloadBounds.Discriminator(raw.Content) == nameof(UnsubscribeRequest);
    }

    /// <summary>The targets of the <see cref="UnsubscribeRequest"/>s one silo's router was handed.</summary>
    public sealed class SentUnsubscribes
    {
        private readonly ConcurrentQueue<string> seen = new();
        private readonly ReplaySubject<string> targets = new();

        /// <summary>Every target, replayed.</summary>
        public IObservable<string> Targets => targets.AsObservable();

        /// <summary>The targets so far, in order.</summary>
        public string[] Seen => seen.ToArray();

        /// <summary>Adds one target.</summary>
        public void Record(string target)
        {
            seen.Enqueue(target);
            lock (targets)
                targets.OnNext(target);
        }
    }
}
