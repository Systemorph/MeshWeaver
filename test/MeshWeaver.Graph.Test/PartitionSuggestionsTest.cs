using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data.Completion;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// What a person is offered after typing <c>@/</c> and a part of a partition's name, on a mesh with more partitions
/// than one list of suggestions shows.
/// </summary>
public class PartitionSuggestionsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const int Others = 150;

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddMeshNodes([.. Enumerable.Range(0, Others).Select(i => Partition($"Bulk{i:D3}")), Partition("Zulu")]);

    private static MeshNode Partition(string name) => new(name, "Admin/Partition")
    {
        Name = name,
        NodeType = "Partition",
        Content = new PartitionDefinition { Namespace = name },
    };

    /// <summary>The name is looked for among ALL partitions: one that comes late in the list is offered as well.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APartitionLateInTheList_IsOffered()
        => Assert.Contains("Zulu", await Offered("@/zul", TestContext.Current.CancellationToken));

    /// <summary>With nothing typed yet the list stays short.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheListItself_StaysShort()
        => Assert.Equal(100, (await Offered("@/", TestContext.Current.CancellationToken)).Length);

    private async Task<string[]> Offered(string typed, CancellationToken ct)
    {
        var batches = await Mesh.ServiceProvider.GetRequiredService<IChatCompletionOrchestrator>()
            .GetCompletions(typed, null)
            .ToList()
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);
        return [.. batches.SelectMany(batch => batch.Items).Select(item => item.Label)];
    }
}
