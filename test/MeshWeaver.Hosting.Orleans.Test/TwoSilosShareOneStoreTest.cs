#pragma warning disable CS1591

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// The rig a multi-silo suite stands on must be one LOGICAL store: production runs several silos
/// whose adapters all point at one PostgreSQL database, and a commit on one silo reaches every
/// silo's change feed through LISTEN/NOTIFY. A suite that asks for two silos
/// (<c>MeshBootstrap.Orleans(o =&gt; o.WithSilos(2))</c>) on the stock in-memory configurator
/// must therefore get the same two properties: a node one silo wrote is readable on the other,
/// and the write is heard on the other's <see cref="IStorageAdapter.Changes"/>.
///
/// <para>Both cases drive the silos' own <see cref="InMemoryStorageAdapter"/> singletons - the
/// store of record each silo's mesh reads and writes - and assert on nothing else, so a failure
/// names exactly which of the two properties the rig lacks.</para>
/// </summary>
public class TwoSilosShareOneStoreTest(ITestOutputHelper output) : OrleansMeshTestBase(output)
{
    protected override IMeshBootstrap Bootstrap => MeshBootstrap.Orleans(o => o.WithSilos(2));

    protected override Type SiloConfiguratorType => typeof(TestSiloConfigurator);

    private InMemoryStorageAdapter Adapter(int silo) =>
        SiloServices(silo).GetRequiredService<InMemoryStorageAdapter>();

    private static MeshNode NewProbeNode() =>
        new($"probe-{Guid.NewGuid():N}", "TwoSiloRigProbe") { Name = "rig probe" };

    [Fact]
    public async Task ANodeWrittenOnSilo0_IsReadOnSilo1()
    {
        var options = new JsonSerializerOptions();
        var node = NewProbeNode();

        await Adapter(0).Write(node, options).Should().Emit();

        var read = await Adapter(1).Read(node.Path, options).FirstAsync();
        read.Should().NotBeNull(
            "both silos of one cluster are one logical store, as every silo of a production "
            + "cluster points at the same PostgreSQL database; a node silo 0 wrote must resolve on silo 1");
    }

    [Fact]
    public async Task AWriteOnSilo0_IsHeardOnSilo1sChangeFeed()
    {
        var options = new JsonSerializerOptions();
        var node = NewProbeNode();
        var path = node.Path.Trim('/');
        var heard = new ConcurrentQueue<DataChangeNotification>();
        using var subscription = Adapter(1).Changes.Subscribe(change => heard.Enqueue(change));

        await Adapter(0).Write(node, options).Should().Emit();

        heard.Any(change => change.Path == path).Should().BeTrue(
            "a commit on one silo reaches every silo's change feed in production (PostgreSQL "
            + "LISTEN/NOTIFY); without it a live query on the other silo never re-emits");
    }
}
