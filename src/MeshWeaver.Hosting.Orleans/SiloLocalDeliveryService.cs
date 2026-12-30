using MeshWeaver.Connection.Orleans;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Runtime.Services;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// The silo side of <see cref="ISiloLocalDeliveryService"/> (#7842): hands a delivery to a hub THIS
/// silo hosts, through the same local route table <see cref="PodHubGrain"/> delivers through, without
/// any grain-directory lookup of the hub's own address. See the interface for why a grain service.
///
/// <para>Holds no state. Each call is one synchronous route lookup and an O(1) hand-off into the
/// target hub's own queue — the hand-off <see cref="PodHubGrain.Deliver"/> makes, for the same reasons
/// (never hold the turn for the hub's processing). The mesh hub and its routing service are resolved
/// on the first call, not at construction: grain services are built while the silo starts, before the
/// mesh hub necessarily exists.</para>
/// </summary>
internal sealed class SiloLocalDeliveryService : GrainService, ISiloLocalDeliveryService
{
    private readonly IServiceProvider services;
    private readonly ILogger<SiloLocalDeliveryService> logger;
    private OrleansRoutingService? localRoutes;

    /// <summary>Built by Orleans' grain-service factory at silo start.</summary>
    /// <param name="grainId">The service's id, supplied by Orleans.</param>
    /// <param name="silo">The silo hosting it.</param>
    /// <param name="loggerFactory">Logger factory.</param>
    /// <param name="services">The silo's services, for the mesh hub's routing service.</param>
    public SiloLocalDeliveryService(
        GrainId grainId, Silo silo, ILoggerFactory loggerFactory, IServiceProvider services)
        : base(grainId, silo, loggerFactory)
    {
        this.services = services;
        logger = loggerFactory.CreateLogger<SiloLocalDeliveryService>();
    }

    /// <inheritdoc />
    public Task<bool> DeliverToLocalRoute(IMessageDelivery delivery)
    {
        if (delivery.Target is not { } target)
            return Task.FromResult(false);
        var host = RoutingGrain.GetHostAddress(target);
        if (LocalRoutes?.TryGetLocalRoute(host) is not { } route)
            return Task.FromResult(false);

        // #8891: this carrier is called ONLY for a reply a router refused because the grain directory
        // did not lead to this hub. So the claim of the address is not what the directory holds, and
        // the owner re-asserts it now rather than at the next membership change (which, on
        // 2026-12-16, came 1 h 52 min later). Bounded per address by the claim itself.
        LocalRoutes?.ReportRefusedReply(host);

        // HAND OFF, DO NOT AWAIT THE HUB — PodHubGrain.Deliver's rule and reasons. A faulted hand-off
        // is a lost message, so it is loud.
        route.Invoke(delivery, CancellationToken.None)
            .Subscribe(
                _ => { },
                ex => logger.LogError(ex,
                    "[POD-HUB] Local delivery of {Payload} ({Id}) to {Target} faulted — message dropped",
                    DeliveryPayloadBounds.Quote(DeliveryPayloadBounds.Preview(delivery)), delivery.Id, delivery.Target));
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task<string[]> HostedAmong(string[] addressPaths)
    {
        // Without the route table this silo does not KNOW. "None" would end live subscriptions.
        if (LocalRoutes is not { } routes)
            return Task.FromException<string[]>(new InvalidOperationException(
                "This silo's route table is not available, so it cannot say which addresses it hosts."));
        return Task.FromResult(addressPaths.Where(path => routes.TryGetLocalRoute(new Address(path)) is not null).ToArray());
    }

    /// <inheritdoc />
    public Task ReassertClaims(string[] addressPaths)
    {
        foreach (var path in addressPaths)
            LocalRoutes?.ReportRefusedReply(new Address(path));
        return Task.CompletedTask;
    }

    private OrleansRoutingService? LocalRoutes =>
        localRoutes ??= services.GetService<IMessageHub>()?.ServiceProvider.GetService<IRoutingService>()
            as OrleansRoutingService;
}

/// <summary>
/// Addresses <see cref="ISiloLocalDeliveryService"/> on a NAMED silo — the one thing
/// <see cref="GrainServiceClient{TGrainService}"/> exposes only to a derived type. A silo-only
/// singleton (registered by <c>ConfigureMeshWeaverServer</c>).
/// </summary>
/// <param name="serviceProvider">The silo's services.</param>
internal sealed class SiloLocalDeliveryClient(IServiceProvider serviceProvider)
    : GrainServiceClient<ISiloLocalDeliveryService>(serviceProvider)
{
    private readonly IClusterManifestProvider manifests = serviceProvider.GetRequiredService<IClusterManifestProvider>();
    private readonly GrainInterfaceType grainInterface = serviceProvider.GetRequiredService<GrainInterfaceTypeResolver>()
        .GetGrainInterfaceType(typeof(ISiloLocalDeliveryService));

    /// <summary>The carrier on <paramref name="silo"/>, addressed directly — no directory, no placement.</summary>
    /// <param name="silo">The silo to address.</param>
    /// <returns>A reference to that silo's service.</returns>
    public ISiloLocalDeliveryService On(SiloAddress silo) => GetGrainService(silo);

    /// <summary>
    /// The carrier on <paramref name="silo"/>, or null when that silo's build did not publish
    /// <paramref name="method"/>: it could not decode the call, so nothing is sent to it (#10454).
    /// </summary>
    /// <param name="silo">The silo to address.</param>
    /// <param name="method">The name of the method that is going to be called.</param>
    /// <returns>A reference to that silo's service, or null.</returns>
    public ISiloLocalDeliveryService? OnIfItHas(SiloAddress silo, string method) =>
        PublishesMethodsAttribute.Has(
            manifests.Current, silo, grainInterface,
            typeof(ISiloLocalDeliveryService).GetMethod(method)
            ?? throw new ArgumentException($"{nameof(ISiloLocalDeliveryService)} has no method {method}.", nameof(method)))
            ? On(silo)
            : null;
}
