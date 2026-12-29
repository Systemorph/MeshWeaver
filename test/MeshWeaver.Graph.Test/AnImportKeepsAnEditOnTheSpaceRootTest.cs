using MeshWeaver.Messaging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The Space root follows the two-way rule of every other node (MeshWeaver#10438): what a person
/// changed there since the last sync is kept, said in the import's log and counted, so the sync
/// horizon does not move past it. Until then the import looked only at the root's sync claim and
/// wrote the repository's text over the edit without a word.
/// </summary>
public class AnImportKeepsAnEditOnTheSpaceRootTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly ImportConflictPolicy OneWay = ImportConflictPolicy.GitFirst;

    private static ImportConflictPolicy TwoWaySince(DateTimeOffset lastSync) =>
        new(PreserveServerNewer: true, Since: lastSync);

    /// <summary>Two-way: the edit stays, the log names it, and the run is counted as ahead.</summary>
    [Fact(Timeout = 240000)]
    public async Task TwoWay_APersonsEditOnTheRoot_IsKept_AndSaid()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakeRepoSource("Rk" + Guid.NewGuid().ToString("N")[..8]) { Text = "repo-v1" };
        await Import(source, OneWay, ct);
        var lastSync = DateTimeOffset.UtcNow;
        await EditRoot(source.Partition, "edited-by-a-person", ct);

        source.Text = "repo-v2";
        var result = await Import(source, TwoWaySince(lastSync), ct);

        (await RootDescription(source.Partition, ct)).Should().Be("edited-by-a-person");
        result.Preserved.Should().Be(1, "a kept edit holds the sync horizon, or the next import overwrites it");
        result.WrittenPaths.Should().NotContain(source.Partition);
        (await KeptNotes(source.Partition, ct)).Should().Equal(source.Partition);

        // The same horizon again: still kept, not claimed as already written.
        source.Text = "repo-v3";
        await Import(source, TwoWaySince(lastSync), ct);
        (await RootDescription(source.Partition, ct)).Should().Be("edited-by-a-person");
    }

    /// <summary>One-way: the repository's text wins, as before.</summary>
    [Fact(Timeout = 240000)]
    public async Task OneWay_TheRepositoryWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakeRepoSource("Ro" + Guid.NewGuid().ToString("N")[..8]) { Text = "repo-v1" };
        await Import(source, OneWay, ct);
        await EditRoot(source.Partition, "edited-by-a-person", ct);

        source.Text = "repo-v2";
        var result = await Import(source, OneWay, ct);

        (await RootDescription(source.Partition, ct)).Should().Be("repo-v2");
        result.Preserved.Should().Be(0);
    }

    /// <summary>Two-way: a first import creates the root, a root nobody edited is updated, and a
    /// forced import discards an edit.</summary>
    [Fact(Timeout = 240000)]
    public async Task TwoWay_CreatesTheRoot_UpdatesAnUntouchedOne_AndForceDiscardsAnEdit()
    {
        var ct = TestContext.Current.CancellationToken;
        var beforeAll = DateTimeOffset.UtcNow.AddMinutes(-1);
        var source = new FakeRepoSource("Ru" + Guid.NewGuid().ToString("N")[..8]) { Text = "repo-v1" };
        await Import(source, TwoWaySince(beforeAll), ct);
        (await RootDescription(source.Partition, ct)).Should().Be("repo-v1");

        // The import's own write is newer than the horizon, but it is nobody's edit.
        source.Text = "repo-v2";
        (await Import(source, TwoWaySince(beforeAll), ct)).Preserved.Should().Be(0);
        (await RootDescription(source.Partition, ct)).Should().Be("repo-v2");

        await EditRoot(source.Partition, "edited-by-a-person", ct);
        source.Text = "repo-v3";
        await Import(source, TwoWaySince(beforeAll) with { Force = true }, ct);
        (await RootDescription(source.Partition, ct)).Should().Be("repo-v3");
    }

    private async Task<StaticRepoImportResult> Import(FakeRepoSource source, ImportConflictPolicy policy, CancellationToken ct)
    {
        var result = await StaticRepoImporter.ImportSource(Mesh, source, policy: policy)
            .FirstAsync().Timeout(120.Seconds()).Await(ct);
        Output.WriteLine($"{source.Text}: outcome={result.Outcome} preserved={result.Preserved} written=[{string.Join(", ", result.WrittenPaths)}]");
        result.Outcome.Should().Be("Imported");
        return result;
    }

    private async Task EditRoot(string partition, string description, CancellationToken ct)
    {
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        IObservable<MeshNode> edit;
        using (access.SwitchAccessContext(new AccessContext { ObjectId = "alice", Name = "Alice", Email = "alice@acme.com" }))
            edit = Mesh.GetWorkspace().GetMeshNodeStream(partition)
                .Update(node => node with { Description = description });
        await edit.FirstAsync().Timeout(60.Seconds()).Await(ct);
    }

    private async Task<string?> RootDescription(string partition, CancellationToken ct) =>
        (await Mesh.GetWorkspace().GetMeshNodeStream(partition)
            .Where(n => n is not null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct))
        .Description;

    /// <summary>The paths the partition's import logs name as kept local changes.</summary>
    private async Task<ImmutableList<string>> KeptNotes(string partition, CancellationToken ct)
    {
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        return await Observable.Interval(200.Milliseconds()).StartWith(0L)
            .SelectMany(_ => meshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"namespace:{partition}/_Activity nodeType:Activity").AsSystem())
                .Take(1))
            .Select(change => change.Items
                .Select(n => n.ContentAs<ActivityLog>(Mesh.JsonSerializerOptions))
                .SelectMany(log => log?.Messages ?? [])
                .Where(m => m.MessageKey == "activity.import.keptLocalChange")
                .Select(m => m.MessageArgs?["path"]?.ToString() ?? "")
                .ToImmutableList())
            .Where(paths => paths.Count > 0)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private sealed class FakeRepoSource(string partition) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public string Text { get; set; } = "";

        public IReadOnlyList<MeshNode> EnumerateSourceNodes() =>
        [
            new("A", partition)
            {
                NodeType = "Markdown", Name = "Page A", State = MeshNodeState.Active,
                Content = new MarkdownContent { Content = $"# Page A\n\n{Text}" }
            },
        ];

        public MeshNode PartitionRoot => new(partition)
        {
            Name = "Kept root", Description = Text, NodeType = "Space", State = MeshNodeState.Active,
            Content = new MarkdownContent { Content = "# Kept root\n\nfixture." }
        };
    }
}
