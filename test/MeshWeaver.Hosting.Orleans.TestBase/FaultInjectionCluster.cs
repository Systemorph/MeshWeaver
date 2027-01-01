using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Layout;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// "Start two processes and transfer from one to the other": an Orleans cluster of
/// <see cref="SiloCount"/> in-process silos that share ONE store of record, each silo's store
/// wrapped in its own <see cref="FaultInjectingStorageAdapter"/>, and a
/// <see cref="CrossProcessChangeRelay"/> between them that delivers every commit to every other silo
/// the way PostgreSQL LISTEN/NOTIFY does in production. On top of that, the silo faults:
///
/// <list type="bullet">
///   <item><see cref="Kill"/> — the SIGKILL / SIGSEGV shape: no graceful stop, no deactivation.</item>
///   <item><see cref="Drain"/> — the rolling-restart shape: SIGTERM, then a graceful stop.</item>
///   <item><see cref="HubBuilds"/> — a per-node grain's hub BUILD held on one silo, so every delivery
///     it accepts is parked on the unbuilt hub (#7470).</item>
///   <item><see cref="Linger"/> — the roll at its worst moment: the silo has been told to stop
///     (every grain on it now refuses deliveries as <c>ShuttingDown</c> and hands its address off)
///     and STAYS in the cluster until the returned handle is disposed.</item>
/// </list>
///
/// <para>Silo indices are stable for the life of the fixture: index 1 names the same silo after
/// index 0 has been killed. A test that removes a silo leaves the cluster changed, so each such
/// test class takes its own instance (<c>IClassFixture</c>), never a pooled mesh.</para>
///
/// <para>Death detection is fast and the held-stream heartbeat short (<see cref="Heartbeat"/>), so a
/// hand-off completes well inside a test budget; both are production mechanisms at test cadence.</para>
/// </summary>
public class FaultInjectionCluster : IAsyncLifetime, MeshWeaver.Fixture.ITimeoutTerminalSource
{
    /// <summary>The held sync stream's heartbeat cadence in this cluster.</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(1);

    private readonly OrleansTestBackingStore _backingStore = new();
    private OrleansTestClusterHost? _host;

    /// <summary>The timeout-terminal recorders of this cluster's silos and client host — the test's
    /// window folds them in (timeout == error, Doc/Architecture/TimeoutIsError).</summary>
    public IEnumerable<MeshWeaver.Fixture.TimeoutTerminalRecorder> TimeoutTerminalRecorders =>
        _host?.TimeoutTerminalRecorders ?? [];
    private ImmutableList<SiloHandle> _silos = ImmutableList<SiloHandle>.Empty;

    /// <summary>How many silos the cluster starts with. Two unless a derived fixture says otherwise.</summary>
    protected virtual int SiloCount => 2;

    /// <summary>The configurator every silo is built with; a module-owning repo supplies a derived one.</summary>
    protected virtual Type SiloConfiguratorType => typeof(FaultInjectionSiloConfigurator);

    /// <summary>
    /// Adds to the services of every silo, one that joins later included. Unlike the configurator, which
    /// Orleans creates by type, this runs on the fixture and can hand a silo what the test has decided.
    /// </summary>
    /// <param name="siloName">The silo's name.</param>
    /// <param name="services">The silo's services, after the fixture's own registrations.</param>
    protected virtual void ConfigureSiloServices(string siloName, IServiceCollection services)
    {
    }

    /// <summary>
    /// Whether the silos run Orleans' <c>DistributedGrainDirectory</c> as their default grain directory.
    ///
    /// <para>🚨 <b>True is Orleans' TEST default, not production's</b> (#7842). <c>TestClusterBuilder</c>
    /// adds its own <c>ConfigureDistributedGrainDirectory</c> configurator to every test cluster, so an
    /// in-process cluster has always run the directory that hands partitions over when a silo leaves,
    /// while a production silo (<c>ConfigureMeshWeaverServer</c>) runs Orleans' default
    /// <c>LocalGrainDirectory</c>, which does not. A case about what the DIRECTORY does on a leave must
    /// therefore say which one it measures; <see cref="DefaultDirectoryIsDistributed"/> reads the
    /// answer off each silo. False removes the test harness's configurator, so the silos run
    /// production's directory.</para>
    /// </summary>
    protected virtual bool UsesDistributedGrainDirectory => true;

    /// <summary>
    /// Whether silo <paramref name="index"/>'s DEFAULT grain directory is Orleans'
    /// <c>DistributedGrainDirectory</c> (registered as the keyed <c>"default"</c> directory) rather than
    /// the legacy <c>LocalGrainDirectory</c> (no keyed default). Orleans keeps both types internal, so
    /// the type is compared by name.
    /// </summary>
    /// <param name="index">The silo's index at deploy time.</param>
    /// <returns>True when the silo runs the distributed directory as its default.</returns>
    public bool DefaultDirectoryIsDistributed(int index) =>
        Silo(index).GetKeyedService<global::Orleans.GrainDirectory.IGrainDirectory>("default")?.GetType().Name
        == "DistributedGrainDirectory";

    /// <summary>The Orleans test cluster.</summary>
    public TestCluster Cluster => (_host ?? throw new InvalidOperationException(
        "The fault-injection cluster is not deployed yet — InitializeAsync has not run.")).Cluster;

    /// <summary>The cross-process change relay (the LISTEN/NOTIFY model), on by default.</summary>
    public CrossProcessChangeRelay Relay { get; } = new();

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _host = await OrleansTestCluster.DeployAsync(
            builder =>
            {
                builder.Options.InitialSilosCount = (short)SiloCount;
                builder.Options.SiloBuilderConfiguratorTypes.Add(SiloConfiguratorType.AssemblyQualifiedName
                    ?? throw new InvalidOperationException($"{SiloConfiguratorType} has no assembly-qualified name."));
                if (!UsesDistributedGrainDirectory)
                    builder.Options.SiloBuilderConfiguratorTypes.RemoveAll(
                        t => t?.Contains("ConfigureDistributedGrainDirectory", StringComparison.Ordinal) == true);
                // TestCluster's only silo-host hook; see TwoSiloCacheUpdateFixture for why the
                // shared store must be handed in here rather than registered by the configurator.
                builder.CreateSiloAsync = async (siloName, configuration) =>
                    await InProcessSiloHandle.CreateAsync(
                        siloName,
                        configuration,
                        hostBuilder => hostBuilder.ConfigureServices(services =>
                        {
                            _backingStore.Register(services);
                            WrapTheStore(services, siloName);
                            // The hub-build hold (#7470): the grain reads it as its IHubBuildSeam.
                            services.AddSingleton(new HubBuildHold(siloName));
                            services.AddSingleton<IHubBuildSeam>(sp => sp.GetRequiredService<HubBuildHold>());
                            // The relay IS the LISTEN/NOTIFY model, so this cluster has what a
                            // multi-silo host must declare (#4802).
                            services.DeclareCrossProcessChangeDelivery(
                                "test: CrossProcessChangeRelay (the PostgreSQL LISTEN/NOTIFY model)");
                            ConfigureSiloServices(siloName, services);
                        }));
            },
            withClient: false);
        _silos = Cluster.Silos.ToImmutableList();
        // The directory the fixture declared is the directory the silos run — a removal that silently
        // missed (Orleans renamed its configurator) would leave a "production directory" case measuring
        // the test default (#7842).
        for (var i = 0; i < _silos.Count; i++)
            DefaultDirectoryIsDistributed(i).Should().Be(UsesDistributedGrainDirectory,
                $"silo {i} must run the grain directory this fixture declares");
        // Resolve each silo's injector now, so every silo has joined the relay before the test's
        // first write — a silo that joined late would miss the commits made before it did.
        // And prove the injector is actually UNDER the silo's store — a fixture whose wrapping
        // silently missed would pass every case having injected nothing.
        for (var i = 0; i < _silos.Count; i++)
        {
            var injector = Storage(i);
            Silo(i).GetServices<IPartitionStorageProvider>()
                .Count(p => ReferenceEquals(p.Adapter, injector))
                .Should().Be(1, $"silo {i}'s writable in-memory store must be served through its fault injector");
            // And the silo's IStorageAdapter — under the platform's guard decorators — is the
            // partition router over those providers, never the raw in-memory adapter, which would
            // reach the store around every injected fault.
            Silo(i).GetRawStorageAdapter<PersistenceService>().Should().NotBeNull(
                $"silo {i}'s IStorageAdapter must route through its partition providers, where the injector sits");
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Relay.Dispose();
        if (_host is not null)
            OrleansClusterDisposal.DisposeInBackground(_host);
        return ValueTask.CompletedTask;
    }

    /// <summary>The services of silo <paramref name="index"/> (stable across kills).</summary>
    /// <param name="index">The silo's index at deploy time.</param>
    public IServiceProvider Silo(int index) => ((InProcessSiloHandle)_silos[index]).SiloHost.Services;

    /// <summary>The mesh hub of silo <paramref name="index"/>.</summary>
    /// <param name="index">The silo's index at deploy time.</param>
    public IMessageHub Hub(int index) => Silo(index).GetRequiredService<IMessageHub>();

    /// <summary>Silo <paramref name="index"/>'s storage injector.</summary>
    /// <param name="index">The silo's index at deploy time.</param>
    public FaultInjectingStorageAdapter Storage(int index) => Silo(index).GetRequiredService<FaultInjectingStorageAdapter>();

    /// <summary>Silo <paramref name="index"/>'s hub-build hold — see <see cref="HubBuildHold"/>.</summary>
    /// <param name="index">The silo's index at deploy time.</param>
    public HubBuildHold HubBuilds(int index) => Silo(index).GetRequiredService<HubBuildHold>();

    /// <summary>What the shared store of record holds for <paramref name="path"/>, bypassing every silo.</summary>
    /// <param name="path">The node path.</param>
    public MeshNode? Stored(string path) => _backingStore.TryGetNode(path, out var node) ? node : null;

    /// <summary>Kills silo <paramref name="index"/>: no graceful stop, no grain deactivation.</summary>
    /// <param name="index">The silo's index at deploy time.</param>
    public Task Kill(int index)
    {
        // The process is gone: whatever its own process carried dies with it (see
        // CrossProcessChangeRelay.HoldInWriter); the store's feed does not.
        Relay.Depart(Storage(index));
        return Cluster.KillSiloAsync(_silos[index]);
    }

    /// <summary>
    /// Drains silo <paramref name="index"/> the way a rolling restart does: the host is told to stop
    /// (SIGTERM → <c>StopApplication</c>), then the silo stops gracefully and its grains deactivate.
    /// </summary>
    /// <param name="index">The silo's index at deploy time.</param>
    public async Task Drain(int index)
    {
        Silo(index).GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await Cluster.StopSiloAsync(_silos[index]);
    }

    /// <summary>
    /// Tells silo <paramref name="index"/> to stop and KEEPS it in the cluster, lingering, until the
    /// returned handle is disposed — which stops it. Dispose it in a <c>finally</c> (<c>await using</c>).
    /// </summary>
    /// <param name="index">The silo's index at deploy time.</param>
    public LingeringSilo Linger(int index)
    {
        Silo(index).GetRequiredService<IHostApplicationLifetime>().StopApplication();
        return new LingeringSilo(() => Cluster.StopSiloAsync(_silos[index]), $"silo {index}");
    }

    /// <summary>
    /// The silo a grain for <paramref name="path"/> on the LINGERING silo <paramref name="leaving"/>
    /// hands its address off to — computed by the production rule itself
    /// (<c>MessageHubGrain.AnotherActiveSilo</c> → <c>DrainHandOffTarget.Choose</c>: the other
    /// active silos that the leaving silo does not know to be draining, narrowed to the replacement build's
    /// cohort as the leaving silo's grain manifest names it (#8765), ranked by a FIXED hash of the
    /// key and each silo's identity, #6865). A case uses it to choose a path whose hand-off lands where
    /// the case needs it, and asserts the landing afterwards, so a change to the production rule shows
    /// up as a failed precondition rather than as a case that silently measures something else.
    /// </summary>
    /// <param name="path">The grain key (the node path).</param>
    /// <param name="leaving">The lingering silo's index.</param>
    /// <param name="active">The indices of the silos still active.</param>
    public int HandOffTarget(string path, int leaving, IReadOnlyCollection<int> active)
    {
        var draining = Silo(leaving).GetRequiredService<ClusterDrainRoster>().Current;
        var candidates = active.Where(i => i != leaving)
            .Select(i => (Index: i, Address: Silo(i).GetRequiredService<global::Orleans.Runtime.ILocalSiloDetails>()
                .SiloAddress))
            .Where(c => !draining.Contains(c.Address))
            .ToArray();
        var leavingSilo = Silo(leaving);
        var manifest = leavingSilo.GetRequiredService<global::Orleans.Runtime.IClusterManifestProvider>().Current;
        var grainType = leavingSilo.GetRequiredService<global::Orleans.Metadata.GrainTypeResolver>()
            .GetGrainType(typeof(MessageHubGrain));
        var target = DrainHandOffTarget.Choose(path, candidates.Select(c => c.Address),
                         silo => PlatformBuildGrainPropertyAttribute.BuildOf(manifest, silo, grainType))
                     ?? throw new InvalidOperationException(
                         $"no silo for '{path}' to be handed off to from silo {leaving}");
        return candidates.Single(c => c.Address.Equals(target)).Index;
    }

    /// <summary>
    /// Leaves a grain on silo <paramref name="leaving"/> with NOWHERE to hand its address off to: every
    /// other silo is recorded as draining in <paramref name="leaving"/>'s drain roster — the production
    /// shape of every peer draining at once (#6865). A lingering grain there then keeps its activation:
    /// no migration and no deactivation settle what it has parked, so whatever answers a parked delivery
    /// is the grain's own reaction to the stop (#7470).
    /// </summary>
    /// <param name="leaving">The silo whose grains must find no hand-off target.</param>
    public void LeaveNoHandOffTarget(int leaving)
    {
        var roster = Silo(leaving).GetRequiredService<ClusterDrainRoster>();
        for (var i = 0; i < _silos.Count; i++)
            if (i != leaving)
                roster.MarkDraining(Silo(i).GetRequiredService<global::Orleans.Runtime.ILocalSiloDetails>().SiloAddress);
    }

    /// <summary>
    /// Replaces the silo's in-memory partition provider with one whose adapter is this silo's
    /// <see cref="FaultInjectingStorageAdapter"/> over the shared store. The provider registrations
    /// are factories, so each one is wrapped rather than removed: whatever it builds is kept, except
    /// that the writable in-memory catch-all is handed the injector as its adapter.
    /// </summary>
    private void WrapTheStore(IServiceCollection services, string siloName)
    {
        services.AddSingleton(sp =>
        {
            var injector = new FaultInjectingStorageAdapter(sp.GetRequiredService<InMemoryStorageAdapter>(), siloName);
            Relay.Join(injector);
            return injector;
        });
        var providers = services.Where(d => d.ServiceType == typeof(IPartitionStorageProvider)).ToList();
        foreach (var descriptor in providers)
        {
            services.Remove(descriptor);
            services.AddSingleton<IPartitionStorageProvider>(sp =>
            {
                var built = Build(descriptor, sp);
                return built is InMemoryPartitionStorageProvider { IsReadOnly: false } inMemory
                       && ReferenceEquals(inMemory.Adapter, sp.GetRequiredService<InMemoryStorageAdapter>())
                    ? new FaultInjectingPartitionStorageProvider(inMemory, sp.GetRequiredService<FaultInjectingStorageAdapter>())
                    : built;
            });
        }
    }

    private static IPartitionStorageProvider Build(ServiceDescriptor descriptor, IServiceProvider sp)
        => (IPartitionStorageProvider)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType
                ?? throw new InvalidOperationException($"A partition provider registration has no implementation: {descriptor}")));
}

/// <summary>
/// A silo that has been told to stop and is still in the cluster. Disposing it completes the stop;
/// until then every grain on it refuses deliveries as <c>ShuttingDown</c> and hands its address off.
/// </summary>
public sealed class LingeringSilo : IAsyncDisposable
{
    private readonly Func<Task> _stop;
    private int _stopped;

    internal LingeringSilo(Func<Task> stop, string name)
    {
        _stop = stop;
        Name = name;
    }

    /// <summary>Which silo lingers.</summary>
    public string Name { get; }

    /// <summary>Completes the stop. Idempotent.</summary>
    public ValueTask DisposeAsync()
        => System.Threading.Interlocked.Exchange(ref _stopped, 1) == 0
            ? new ValueTask(_stop())
            : ValueTask.CompletedTask;
}

/// <summary>An in-memory partition provider whose adapter is the silo's fault injector.</summary>
internal sealed class FaultInjectingPartitionStorageProvider(
    IPartitionStorageProvider inner, IStorageAdapter injector) : IPartitionStorageProvider
{
    public string Name => inner.Name;
    public bool IsReadOnly => inner.IsReadOnly;
    public IStorageAdapter Adapter => injector;
    public PartitionDefinition? PartitionDefinition => inner.PartitionDefinition;
    public int Priority => inner.Priority;
    public ImmutableHashSet<string> Contexts => inner.Contexts;
    public IStorageAdapter CreateAdapterForTable(PartitionDefinition def, string table) => injector;
    public IObservable<System.Reactive.Unit> EnsurePartitionProvisioned(string @namespace) => inner.EnsurePartitionProvisioned(@namespace);
    public IObservable<bool?> PartitionExists(string @namespace) => inner.PartitionExists(@namespace);
    public IObservable<System.Reactive.Unit> DeletePartition(string @namespace) => inner.DeletePartition(@namespace);
}

/// <summary>
/// The silo configurator of a <see cref="FaultInjectionCluster"/>: the portal mesh, fast death
/// detection and a short held-stream heartbeat, so a hand-off completes inside a test budget.
/// </summary>
public class FaultInjectionSiloConfigurator : ISiloConfigurator, IHostConfigurator
{
    /// <summary>Registrations a module-owning repo adds to every silo.</summary>
    /// <param name="builder">The mesh builder.</param>
    protected virtual MeshBuilder ConfigureAdditional(MeshBuilder builder) => builder;

    /// <summary>
    /// The durable PubSubStore a MULTI-SILO host supplies, or null for the default single-process
    /// shape. Non-null makes every silo of this cluster configure itself exactly as a multi-silo
    /// portal does — and since #4802 that means NO Orleans memory stream, so every cross-silo leg is
    /// a directed grain call. In-process, any store will do: what is under test is the shape the
    /// marker selects, not the store's durability.
    /// </summary>
    protected virtual Action<ISiloBuilder>? PubSubStore => null;

    /// <inheritdoc />
    public virtual void Configure(ISiloBuilder siloBuilder)
    {
        siloBuilder.ConfigureMeshWeaverServer(PubSubStore)
            .AddMemoryGrainStorageAsDefault()
            .ConfigureLogging(logging => logging.AddXUnitLogger());
        siloBuilder.Configure<ClusterMembershipOptions>(o =>
        {
            o.ProbeTimeout = TimeSpan.FromSeconds(1);
            o.NumMissedProbesLimit = 2;
            o.NumVotesForDeathDeclaration = 1;
            o.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(5);
        });
    }

    /// <inheritdoc />
    public virtual void Configure(IHostBuilder hostBuilder)
    {
        // The SAME store marker on the host path as on the silo path above: both run
        // ConfigureMeshWeaverServer, and a null here would register the memory stream that the
        // multi-silo shape deliberately omits.
        var configured = hostBuilder.UseOrleansMeshServer(PubSubStore)
            .ConfigurePortalMesh()
            .AddGraph()
            .ConfigureServices(services => services.Configure<SyncStreamOptions>(o =>
            {
                o.HeartbeatInterval = FaultInjectionCluster.Heartbeat;
                o.FirstHeartbeat = FaultInjectionCluster.Heartbeat;
            }));
        ConfigureAdditional(configured)
            .ConfigureDefaultNodeHub(config => config.AddDefaultLayoutAreas());
    }
}
