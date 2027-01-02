using System;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A node hub knows which stored row its copy was built on (#9133), and every save keeps that knowledge up to
/// date. <see cref="IPostCommitFlush.Flush"/> names no owner: a hook wrapped around the real one may forward only
/// that, and a hub may call it for its own node. The hook then has to find the owner itself. If it did not, the
/// hub would take its own row for another hub's and merge its next save into it, one version too high.
/// </summary>
public class AFlushThatNamesNoOwnerTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>The save after such a flush is an ordinary one.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheNextSave_DoesNotMergeWithTheHubsOwnRow()
    {
        var ct = TestContext.Current.CancellationToken;
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var store = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var path = $"{TestPartition}/flush-{Guid.NewGuid().ToString("N")[..8]}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with
        {
            Name = "start", NodeType = "Markdown", State = MeshNodeState.Active,
        }).Should().Within(TestTimeouts.Convergence).Emit("the node", ct);
        // Starts the hub and leaves it with a saved state.
        await access.RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(path).Update(n => n with { Category = "warm" }))
            .Should().Within(TestTimeouts.Convergence).Emit("a first save", ct);
        var owner = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        Assert.NotNull(owner);
        IObservable<MeshNode> Update(string name) => access.RunAsSystem(() =>
            owner.GetWorkspace().GetMeshNodeStream().Update(n => n with { Name = name }));

        var flushed = await Update("flushed").Take(1)
            .SelectMany(n => Mesh.ServiceProvider.GetRequiredService<IPostCommitFlush>().Flush(n).Take(1).Select(_ => n))
            .Should().Within(TestTimeouts.Convergence).Emit("its own save, flushed without naming the owner", ct);
        var next = await Update("next").Should().Within(TestTimeouts.Convergence).Emit("the next save", ct);
        next.Version.Should().Be(flushed.Version + 1);

        var stored = await Observable.Interval(TimeSpan.FromMilliseconds(50))
            .SelectMany(_ => store.Read(path, Mesh.JsonSerializerOptions).Take(1))
            .Should().Within(TestTimeouts.Convergence).Match(n => n?.Name == "next", "the next save reaches the store", ct);
        stored!.Version.Should().Be(next.Version, "a merge would have stored it one version higher");
    }
}
