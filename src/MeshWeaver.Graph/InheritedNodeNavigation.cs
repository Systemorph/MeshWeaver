using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph;

/// <summary>The index one page shows.</summary>
/// <param name="Navigation">The index built on the page's own hub, or null.</param>
/// <param name="Supplier">The page that supplies the index instead — the rail then embeds that
/// page's <see cref="MarkdownOverviewLayoutArea.SuppliedNavArea"/>.</param>
internal sealed record PageIndex(NodeNavigation? Navigation, string? Supplier = null)
{
    /// <summary>No index (yet): the page renders alone.</summary>
    public static readonly PageIndex None = new((NodeNavigation?)null);

    /// <summary>Whether there is a rail to draw.</summary>
    public bool HasRail => Supplier is not null || Navigation is { Entries.Count: > 0 };
}

/// <summary>
/// Which page supplies the index of a page whose OWN type supplies none (MeshWeaver.Plugins#6800).
///
/// <para>An <see cref="INodeNavigationProvider"/> is registered per node type, so a course page of
/// another type — a plain Markdown page in a handbook — fell back to the default index: the reader
/// clicked one entry and the whole index was swapped, re-ordered and re-sectioned by node type. A type
/// therefore declares that it supplies an index (<see cref="NodeTypeDefinition.SuppliesIndex"/>), and
/// the nearest page above that has one supplies it: that page itself when its type declares it, or
/// else one of its direct children — a course root is a plain Space or Store page, and it is its
/// lessons that make it a course.</para>
///
/// <para>The supplier still decides: a provider that declines the page leaves the default index.</para>
/// </summary>
internal static class InheritedNodeNavigation
{
    /// <summary>
    /// The supplier for <paramref name="page"/> among the rows its default index already loaded, so
    /// ordinary pages pay for no further read. <c>Decided</c> is false while a type that could still
    /// win has not been looked up. Pure.
    /// </summary>
    /// <param name="page">The page being read.</param>
    /// <param name="rows">The loaded rows: the path to the page, and the levels along it.</param>
    /// <param name="declared">The types looked up so far, and whether each supplies an index.</param>
    internal static (bool Decided, string? Supplier) Resolve(
        string page, IReadOnlyCollection<MeshNode> rows, IReadOnlyDictionary<string, bool> declared)
    {
        foreach (var ancestor in Ancestors(page))
        {
            var candidates = rows.Where(r => string.Equals(r.Path, ancestor, StringComparison.Ordinal))
                .Concat(rows
                    .Where(r => string.Equals(ParentOf(r.Path), ancestor, StringComparison.Ordinal)
                                && !string.Equals(r.Path, page, StringComparison.Ordinal))
                    .OrderBy(r => r.Order ?? int.MaxValue)
                    .ThenBy(r => r.Path, StringComparer.Ordinal));
            foreach (var row in candidates)
            {
                if (string.IsNullOrEmpty(row.NodeType))
                    continue;
                if (!declared.TryGetValue(row.NodeType, out var supplies))
                    return (false, null);
                if (supplies)
                    return (true, row.Path);
            }
        }
        return (true, null);
    }

    /// <summary>
    /// The index of a page whose own type supplies none: the nearest supplier's, or
    /// <paramref name="defaultIndex"/>. Nothing is shown until that is decided, so the reader never
    /// sees the default index flash up and be replaced; a lookup that fails counts as "supplies none".
    /// </summary>
    internal static IObservable<PageIndex> Observe(LayoutAreaHost host, IObservable<NodeNavigation?> defaultIndex)
    {
        var page = host.Hub.Address.ToString();
        var logger = host.Hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.NodeNavigation");
        return defaultIndex.Publish(index => index.CombineLatest(
                index
                    .SelectMany(navigation => (navigation?.LoadedRows ?? [])
                        .Select(row => row.NodeType)
                        .OfType<string>()
                        .Where(type => type.Length > 0))
                    .Distinct()
                    .SelectMany(type => SuppliesIndex(host, type, logger).Select(supplies => (type, supplies)))
                    .Scan(ImmutableDictionary<string, bool>.Empty, (map, t) => map.SetItem(t.type, t.supplies))
                    .StartWithInline(ImmutableDictionary<string, bool>.Empty),
                (navigation, declared) =>
                {
                    if (navigation is null)
                        return PageIndex.None;
                    var (decided, supplier) = Resolve(page, navigation.LoadedRows, declared);
                    return !decided ? null
                        : supplier is null ? new PageIndex(navigation)
                        : new PageIndex(null, supplier);
                }))
            // Undecided keeps what is shown: a level that arrives later never blanks the rail.
            .Scan(PageIndex.None, (shown, next) => next ?? shown)
            .DistinctUntilChanged();
    }

    /// <summary>
    /// Whether <paramref name="nodeType"/> declares <see cref="NodeTypeDefinition.SuppliesIndex"/> —
    /// answered once, bounded by <see cref="ReadBudget.Default"/>. Read as the system: a learner may read a course without holding the package its
    /// types come from, and only this one flag leaves the read. The index itself is rendered for the
    /// viewer, by a page the viewer's own query returned.
    /// </summary>
    private static IObservable<bool> SuppliesIndex(LayoutAreaHost host, string nodeType, ILogger? logger)
    {
        var services = host.Hub.ServiceProvider;
        var options = host.Hub.JsonSerializerOptions;
        if (services.FindStaticNode(nodeType) is { } registered)
            return Observable.Return(registered.ContentAs<NodeTypeDefinition>(options)?.SuppliesIndex == true);
        // Only the characters of a node path reach the query text, so a type name is always one path term.
        if (services.GetService<IMeshService>() is not { } mesh
            || !nodeType.All(c => char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '.'))
            return Observable.Return(false);
        var request = MeshQueryRequest.FromQuery($"path:{nodeType} nodeType:{MeshNode.NodeTypePath}")
            with { UserId = WellKnownUsers.System };
        return mesh.Query<MeshNode>(request)
            .Where(change => change.ChangeType is QueryChangeType.Initial or QueryChangeType.Reset)
            .Take(1)
            .Select(change => (change.Items ?? [])
                .Any(node => node.ContentAs<NodeTypeDefinition>(options)?.SuppliesIndex == true))
            .DefaultIfEmpty(false)
            // A type that does not answer must not cost the page its index: the default one shows, and
            // a late answer still lands.
            .DegradeIfNoFirstEmission(false,
                failure => logger?.LogWarning(
                    "Whether {NodeType} supplies an index has no answer yet — showing the default index. {Reason}",
                    nodeType, failure.Message),
                host.Hub, nodeType, "whether the type supplies an index")
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "Whether {NodeType} supplies an index could not be read — the page keeps the default index", nodeType);
                return Observable.Return(false);
            });
    }

    private static IEnumerable<string> Ancestors(string page)
    {
        for (var parent = ParentOf(page); parent is not null; parent = ParentOf(parent))
            yield return parent;
    }

    private static string? ParentOf(string path)
        => path.LastIndexOf('/') is var slash and > 0 ? path[..slash] : null;
}
