using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 The process-wide node cache answers each DIRECT reader as itself.
///
/// <para><see cref="IMeshNodeStreamCache.GetStream"/> hands every reader of a path the SAME
/// replayed entry, and a live change reaches all of them from ONE emission on ONE thread, under
/// whatever identity that thread carries (the writer's delivery, or the cache's own plumbing). A
/// reader whose continuation writes, posts or reads with a permission check must do it as ITSELF,
/// the same rule <c>PartitionRegistry.GetPartition</c> follows
/// (<c>ASharedPartitionLookupAnswersEachCallerAsItselfTest</c>). In-mesh NodeType code reaches the
/// cache directly, so the wrapper of <c>hub.GetMeshNodeStream</c> does not cover it.</para>
///
/// <para>Two readers, carol and bob, subscribe the same path; a third identity writes it. Each
/// reader records the ambient identity its own callback sees for the written revision.</para>
/// </summary>
public class ASharedNodeCacheAnswersEachReaderAsItselfTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private static readonly AccessContext Carol = new() { ObjectId = "carol", Name = "Carol" };
    private static readonly AccessContext Bob = new() { ObjectId = "bob", Name = "Bob" };

    /// <summary>Readers whose identity is their request's (a hub turn, an MCP call).</summary>
    [Fact]
    public Task Two_concurrent_request_readers_of_one_cached_path_each_continue_as_themselves()
        => RunAsync(circuit: false);

    /// <summary>
    /// Readers whose identity is their Blazor CIRCUIT's (a view reading the cache directly): the
    /// cache's own gate wraps only a request identity, so a circuit reader was handed the shared
    /// emission bare.
    /// </summary>
    [Fact]
    public Task Two_concurrent_circuit_readers_of_one_cached_path_each_continue_as_themselves()
        => RunAsync(circuit: true);

    private async Task RunAsync(bool circuit)
    {
        var ct = TestContext.Current.CancellationToken;
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var cache = Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = Mesh.JsonSerializerOptions;
        var ns = $"shared-read-{Guid.NewGuid():N}"[..24];
        var path = $"{ns}/Doc";

        await access.RunAsSystem(() => Mesh.ServiceProvider.GetRequiredService<IMeshService>().CreateNode(new MeshNode("Doc", ns)
            {
                NodeType = "Markdown",
                Name = "v1",
                State = MeshNodeState.Active,
            }))
            .Should().Within(TestTimeouts.Convergence).Emit("the probe node is created", ct);

        var seen = new ConcurrentDictionary<string, string?>();
        var both = new ReplaySubject<bool>(1);

        IDisposable Subscribe(AccessContext who) =>
            cache.GetStream(path, options)
                .Where(n => n.Name == "v2")
                .Take(1)
                .Subscribe(_ =>
                {
                    seen[who.ObjectId] = access.Context?.ObjectId;
                    if (seen.Count == 2) both.OnNext(true);
                });

        // A circuit identity lives in its own flow (an AsyncLocal), so each circuit reader
        // subscribes from a flow of its own.
        Task<IDisposable> ReadAs(AccessContext who) => circuit
            ? Task.Run(() =>
            {
                access.SetCircuitContext(who);
                try { return Subscribe(who); }
                finally { access.SetCircuitContext(null); }
            }, ct)
            : Task.FromResult(SubscribeSwitched(who));

        IDisposable SubscribeSwitched(AccessContext who)
        {
            using (access.SwitchAccessContext(who))
                return Subscribe(who);
        }

        using var carol = await ReadAs(Carol);
        using var bob = await ReadAs(Bob);

        await access.RunAsSystem(() => cache.Update(path, n => n with { Name = "v2" }, options))
            .Should().Within(TestTimeouts.Convergence).Emit("the write lands", ct);
        await both.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        seen["bob"].Should().Be("bob",
            because: "bob's continuation of the shared emission must run as bob. Any other identity " +
                     "here (the writer's, the cache's, carol's) is what a write or post in it would act as");
        seen["carol"].Should().Be("carol");
    }
}
