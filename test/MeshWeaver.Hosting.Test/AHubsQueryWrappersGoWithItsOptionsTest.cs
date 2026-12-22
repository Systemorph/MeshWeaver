using System;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The shared query cache lives as long as the process and memoises, per query, one wrapper for each caller
/// hub's <see cref="JsonSerializerOptions"/>. Those options carry the hub's whole serializer metadata cache, so
/// holding them strongly kept a few hundred KiB for EVERY hub that ever read a query, long after the hub was
/// disposed. A hub's wrappers must go with the hub's options.
/// </summary>
public class AHubsQueryWrappersGoWithItsOptionsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Id = "wrappers-go-with-options";

    private MeshNodeStreamCache Cache =>
        (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();

    private static string Query => $"nodeType:Markdown namespace:{TestPartition}";

    // Not inlined: no local of the caller's frame may keep the options alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> ReadAsAHubThatThenGoes(CancellationToken ct)
    {
        var options = new JsonSerializerOptions(Mesh.JsonSerializerOptions);
        await Cache.GetSharedQuery(Id, options, Query).Take(1).Should().Within(TestTimeouts.Convergence)
            .Emit("the query answers this hub", ct);
        return new WeakReference(options);
    }

    /// <summary>
    /// One reader's options are dropped and must be collected while the query itself stays cached and connected;
    /// the reader that is still there keeps the SAME memoised wrapper across the collection (the control: a cache
    /// that simply forgot its wrappers would pass the first half).
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task DroppedOptionsAreCollected_AndALiveReaderKeepsItsWrapper()
    {
        var ct = TestContext.Current.CancellationToken;
        var kept = Mesh.JsonSerializerOptions;
        var wrapper = Cache.GetSharedQuery(Id, kept, Query);
        await wrapper.Take(1).Should().Within(TestTimeouts.Convergence).Emit("the query answers the reader that stays", ct);

        var dropped = await ReadAsAHubThatThenGoes(ct);
        await Collected.Of(dropped).Should().Within(TestTimeouts.Convergence).Emit(
            "nothing but the process-wide query cache knew these options, so they must be collectable", ct);

        Cache.LiveQueryConnections.Should().BeGreaterThan(0, "the query stays connected — only the departed reader's wrapper goes");
        ReferenceEquals(wrapper, Cache.GetSharedQuery(Id, kept, Query)).Should().BeTrue(
            "a live reader keeps getting the memoised wrapper");
    }
}
