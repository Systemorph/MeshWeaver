using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9415: the NodeType page's side menu links to the type's OWN areas
/// (<c>/{parent}/{Type}/$Model</c>, <c>/Configuration</c>, <c>/Releases</c>, …), but navigation's
/// type-node un-shadowing (<c>PathResolutionService.RewriteTypeNodeShadow</c>) handed EVERY
/// remainder under a NodeType definition node to its PARENT — so "Data model" opened area
/// <c>{Type}</c> with id <c>$Model</c> on the parent, which has no such area: a 404. The un-shadowing
/// exists for a parent AREA named like the type (the Store's <c>Catalog</c> area beside the
/// <c>Store/Catalog</c> type node), and that case must keep working.
/// <para>Drives the real <see cref="PathResolutionService"/> on a hosted hub with a query core that
/// answers the prefix set it is asked for (the same narrow seam <see cref="PathResolutionCachePoisonTest"/> uses).</para>
/// </summary>
public class ATypeNodesOwnAreaIsNotReparentedTest(ITestOutputHelper output) : HubTestBase(output)
{
    /// <summary>Answers a resolution's prefix query with the known nodes whose path it names.</summary>
    private sealed class PrefixAnsweringQueryCore(IReadOnlyList<MeshNode> nodes) : IMeshQueryCore
    {
        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        {
            var text = request.Query ?? string.Empty;
            var items = nodes.Where(n => text.Contains($"\"{n.Path}\"", StringComparison.Ordinal)).ToArray();
            QueryResultChange<MeshNode> snapshot = new() { ChangeType = QueryChangeType.Initial, Items = items };
            return (IObservable<QueryResultChange<T>>)(object)Observable.Return(snapshot)
                .Concat(Observable.Never<QueryResultChange<MeshNode>>());
        }
    }

    private PathResolutionService BuildResolver() =>
        new(Mesh.GetHostedHub(new Address($"pathres-{Guid.NewGuid():N}")),
            new PrefixAnsweringQueryCore(
            [
                new MeshNode("Space") { NodeType = "Group" },
                new MeshNode("Interaction", "Space") { NodeType = "NodeType" },
            ]),
            Array.Empty<IPartitionStorageProvider>());

    private static Task<AddressResolution?> Navigate(PathResolutionService resolver, string path,
        System.Threading.CancellationToken ct) =>
        resolver.ResolveNavigationPath(path).Take(1).Timeout(TimeSpan.FromSeconds(10)).Await(ct);

    /// <summary>Every side-menu target of the NodeType page stays on the type node.</summary>
    [Theory(Timeout = 30000)]
    [InlineData("$Model")]
    [InlineData("$Schema")]
    [InlineData("$Data")]
    [InlineData("Configuration")]
    [InlineData("Releases")]
    [InlineData("Search")]
    [InlineData("Overview")]
    [InlineData("Code/Space%2FInteraction%2FSource%2FX")]
    [InlineData("model")]
    [InlineData("area/Configuration")]
    [InlineData("$Model?leaf=Foo")]
    public async Task ATypeNodesOwnArea_ResolvesToTheTypeNode(string remainder)
    {
        var resolution = await Navigate(BuildResolver(), $"Space/Interaction/{remainder}",
            TestContext.Current.CancellationToken);

        Assert.NotNull(resolution);
        Assert.Equal("Space/Interaction", resolution!.Prefix);
        Assert.Equal(remainder, resolution.Remainder);
    }

    /// <summary>Positive control: a remainder that is NOT one of the type's areas is still a
    /// shadowed PARENT area and goes back to the parent (the Store catalog case).</summary>
    [Fact(Timeout = 30000)]
    public async Task AParentAreaShadowedByTheTypeNode_StillGoesToTheParent()
    {
        var resolution = await Navigate(BuildResolver(), "Space/Interaction/Interaction?category=x",
            TestContext.Current.CancellationToken);

        Assert.NotNull(resolution);
        Assert.Equal("Space", resolution!.Prefix);
        Assert.Equal("Interaction/Interaction?category=x", resolution.Remainder);
    }

    /// <summary>Routing and reads stay literal either way.</summary>
    [Fact(Timeout = 30000)]
    public async Task SharedResolvePath_IsLiteral()
    {
        var resolution = await BuildResolver().ResolvePath("Space/Interaction/Interaction")
            .Take(1).Timeout(TimeSpan.FromSeconds(10)).Await(TestContext.Current.CancellationToken);

        Assert.Equal("Space/Interaction", resolution!.Prefix);
    }

    [Theory]
    [InlineData("$Model", true)]
    [InlineData("model/Foo", true)]
    [InlineData("area/Releases", true)]
    [InlineData("Configuration?x=1", true)]
    [InlineData("Catalog", false)]
    [InlineData("Interaction/$Model", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void NamesTypeNodeOwnArea_ReadsEveryUrlForm(string? remainder, bool expected)
        => Assert.Equal(expected, PathResolutionService.NamesTypeNodeOwnArea(remainder));
}
