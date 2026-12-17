using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// A multi-silo test cluster over the in-memory store has the shape production has over
/// PostgreSQL: ONE store every silo reads, and ONE change feed every silo hears (LISTEN/NOTIFY).
///
/// <para>Before this, each silo's <see cref="InMemoryStorageAdapter"/> was a private DI singleton,
/// so a commit made through silo 0 existed only in silo 0's store and a live query on silo 1 never
/// saw it — a configuration production refuses at silo start (#4802). That is what made the
/// two-silo Service identities tab "flaky" (Memex#1384): it listed nothing whenever Orleans placed
/// its grain on the other silo.</para>
/// </summary>
public class TwoSilosShareOneStoreTest(ITestOutputHelper output) : OrleansMeshTestBase(output)
{
    /// <inheritdoc />
    protected override IMeshBootstrap Bootstrap => MeshBootstrap.Orleans(o => o.WithSilos(2));

    private IServiceProvider Silo(int index) => Cluster.SiloServices(index);

    /// <summary>A row committed through one silo is read by the other.</summary>
    [Fact(Timeout = 60000)]
    public async Task ARowCommittedOnOneSilo_IsReadOnTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"TwoSiloStore/read-{Guid.NewGuid():N}";
        var options = Silo(0).GetRequiredService<IMessageHub>().JsonSerializerOptions;

        await Silo(0).GetRequiredService<InMemoryStorageAdapter>()
            .Write(MeshNode.FromPath(path) with { Name = "committed on silo 0" }, options)
            .Should().Emit("the write on silo 0 commits", ct);

        var read = await Silo(1).GetRequiredService<InMemoryStorageAdapter>()
            .Read(path, options).Should().Emit("silo 1 reads the shared store", ct);
        read.Should().NotBeNull("both silos read ONE store, as every replica reads one PostgreSQL database");
        read!.Name.Should().Be("committed on silo 0");
    }

    /// <summary>A live query held on one silo hears a commit made on the other.</summary>
    [Fact(Timeout = 60000)]
    public async Task ALiveQueryOnOneSilo_HearsACommitOnTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = $"TwoSiloStore/q{Guid.NewGuid():N}";
        var path = $"{ns}/row";
        var silo1Mesh = Silo(1).GetRequiredService<IMessageHub>();

        // Opened BEFORE the write, so only the change feed can bring the row in.
        var live = silo1Mesh.GetWorkspace().GetQuery($"two-silo-store:{ns}", $"namespace:{ns}");
        await live.Should().Within(TestTimeouts.Convergence)
            .Match(nodes => !nodes.Any(), "the namespace starts empty", ct);

        await Silo(0).GetRequiredService<InMemoryStorageAdapter>()
            .Write(MeshNode.FromPath(path) with { Name = "committed on silo 0" },
                Silo(0).GetRequiredService<IMessageHub>().JsonSerializerOptions)
            .Should().Emit("the write on silo 0 commits", ct);

        await live.Should().Within(TestTimeouts.Convergence)
            .Match(nodes => nodes.Any(n => n.Path == path),
                "silo 1's live query hears silo 0's commit, as LISTEN/NOTIFY delivers it in production", ct);
    }
}
