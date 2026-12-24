using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using System.Text.Json;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MeshWeaver.ContentCollections;
using MeshWeaver.Data;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.AI;

public partial class MeshOperations
{
    /// <summary>The most links one write checks; the answer says how many were left out.</summary>
    internal const int MaxCheckedLinks = 40;

    /// <summary>How long a write's answer may wait for the link check. What is undecided then is not reported.</summary>
    private static readonly TimeSpan LinkCheckBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// A link of a Markdown page: <paramref name="Url"/> as written, <paramref name="Target"/> the mesh path it
    /// opens (resolved as the page renders it), and whether it was written with a leading <c>@</c>, which always
    /// means a mesh path and never a page of the portal itself (<c>/login</c>, <c>/search</c>).
    /// </summary>
    internal sealed record PageLink(string Url, string Target, bool IsMeshReference);

    /// <summary>
    /// Appends to <paramref name="answer"/> the links of <paramref name="after"/> that lead nowhere, when it is a
    /// Markdown page and there are any. The write has landed: this is a report, never a refusal, because a page
    /// may be written before the page it links to.
    ///
    /// <para>Only links that <paramref name="before"/> did not already hold are looked at, so an edit elsewhere on
    /// a page costs nothing and repeats nothing. What could not be decided (a timeout, a fault) is not reported:
    /// a false "dead link" would have the author remove a link that works.</para>
    /// </summary>
    private IObservable<string> WithDeadLinks(string answer, MeshNode after, MeshNode? before, AccessContext caller)
    {
        if (MarkdownBodyOf(after) is not { } body)
            return Observable.Return(answer);

        var known = (before is null ? null : MarkdownBodyOf(before)) is { } earlier
            ? MeshLinksOf(earlier, after.Path).Select(link => link.Target).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase)
            : ImmutableHashSet<string>.Empty;
        var links = MeshLinksOf(body, after.Path)
            .Where(link => !known.Contains(link.Target))
            .DistinctBy(link => link.Target, StringComparer.OrdinalIgnoreCase)
            .ToImmutableList();
        if (links.IsEmpty)
            return Observable.Return(answer);

        return links.Take(MaxCheckedLinks)
            .Select(link => LeadsNowhere(link, caller)
                .Take(1)
                .Catch((Exception ex) =>
                {
                    logger.LogDebug(ex, "Link check of {Target} reached no verdict", link.Target);
                    return Observable.Return(false);
                })
                .Where(dead => dead)
                .Select(_ => link))
            .MergeBounded(8)
            .TakeUntil(Observable.Timer(LinkCheckBudget))
            .ToList()
            .Select(dead => dead.Count == 0
                ? answer
                : DeadLinksMessage(answer, links.Where(dead.Contains).ToImmutableList(), links.Count - MaxCheckedLinks))
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Link check of {Path} failed; the write itself landed", after.Path);
                return Observable.Return(answer);
            });
    }

    private static string DeadLinksMessage(string answer, ImmutableList<PageLink> dead, int unchecked_) =>
        $"{answer}\nWarning: {dead.Count} link{(dead.Count == 1 ? "" : "s")} on this page {(dead.Count == 1 ? "leads" : "lead")} nowhere you can open:\n"
        + string.Join("\n", dead.Select(link => $"- {link.Url} (/{link.Target})"))
        + "\nThe page was saved. Link a path that a tool returned and that Get resolves, never one composed from a "
        + "name; if the target is a page you are about to create, create it."
        + (unchecked_ > 0 ? $" {unchecked_} further links were not checked." : "");

    /// <summary>The text of a Markdown page, typed or stored untyped; null for every other node.</summary>
    private static string? MarkdownBodyOf(MeshNode node) =>
        node.Content is MarkdownContent md ? md.Content : UntypedMarkdownSource(node)?.Text;

    private static readonly MarkdownPipeline LinkPipeline = new MarkdownPipelineBuilder().Build();

    /// <summary>
    /// The links of <paramref name="markdown"/> into the mesh, resolved against <paramref name="nodePath"/> as
    /// <see cref="LinkUrlCleanupExtension"/> resolves them when the page renders. Text inside code is no link;
    /// external addresses, anchors and pictures are left out. Pure.
    /// </summary>
    internal static ImmutableList<PageLink> MeshLinksOf(string markdown, string nodePath) =>
        Markdig.Markdown.Parse(markdown, LinkPipeline)
            .Descendants<LinkInline>()
            .Where(link => link is { IsImage: false, Url.Length: > 0 })
            .SelectMany(link => ToPageLink(link.Url ?? "", nodePath) is { } page ? [page] : Array.Empty<PageLink>())
            .ToImmutableList();

    private static PageLink? ToPageLink(string url, string nodePath)
    {
        var path = url.TrimStart('@');
        // `mailto:`, `https:`, … — a scheme is a colon before any slash; `//host` has no scheme but leaves the portal.
        var colon = path.IndexOf(':');
        var slash = path.IndexOf('/');
        if (path.StartsWith("//", StringComparison.Ordinal) || (colon >= 0 && (slash < 0 || colon < slash)))
            return null;
        var end = path.IndexOfAny(['#', '?']);
        if (end >= 0)
            path = path[..end];
        if (path.Length == 0)
            return null;
        var target = string.Join('/', PathUtils.ResolveRelativePath(path, nodePath)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString));
        return target.Length == 0 ? null : new PageLink(url, target, url.StartsWith('@'));
    }

    /// <summary>
    /// Whether <paramref name="link"/> definitely opens nothing for <paramref name="caller"/>. A target the caller
    /// may not read counts as nothing: naming the difference would tell them that it exists.
    ///
    /// <para>Without the <c>@</c>, a path whose first segment is nothing the caller can read may be a page of the
    /// portal itself, which no node stands for (<c>/login</c>). It is not judged, whether a hidden node stands
    /// there or none does: the two must read alike.</para>
    /// </summary>
    private IObservable<bool> LeadsNowhere(PageLink link, AccessContext caller)
    {
        return hub.ServiceProvider.GetRequiredService<IPathResolver>().ResolveNavigationPath(link.Target)
            .Take(1)
            .SelectMany(resolution => resolution is null
                ? NothingThere()
                : FetchNode(resolution.Prefix, caller).SelectMany(owner =>
                    owner.IsUnavailable ? Observable.Return(false)
                    : owner.Node is null ? NothingThere()
                    : RemainderLeadsNowhere(resolution, caller)));

        IObservable<bool> NothingThere() => link.IsMeshReference
            ? Observable.Return(true)
            : FetchNode(link.Target.Split('/')[0], caller).Select(root => root.Node is not null);
    }

    /// <summary>
    /// What stands behind the part of the path no node has: a content file (<c>content/…</c>) or an area. The
    /// reserved forms (<c>data/…</c>, <c>schema/…</c>, <c>$Area</c>, <c>_Satellite</c>) are not judged.
    /// </summary>
    private IObservable<bool> RemainderLeadsNowhere(AddressResolution resolution, AccessContext caller)
    {
        var parts = (resolution.Remainder ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return Observable.Return(false);
        if (parts[0] == ContentCollectionsExtensions.DefaultCollectionName)
            return parts.Length == 1
                ? Observable.Return(false)
                : ContentFileIsGone(resolution.Prefix, parts[0], string.Join('/', parts.Skip(1)), caller);
        if (parts[0][0] is '_' or '$' || parts[0].Contains(':') || UcrPrefixResolver.PrefixToAreaMap.ContainsKey(parts[0])
            || parts[0] == "layoutAreas")
            return Observable.Return(false);
        return ReadAs(caller, () => HasNoArea(resolution.Prefix, parts[0]))
            // A named collection of the node reads like an unknown area: `{node}/{collection}/{file}`.
            .SelectMany(noArea => !noArea || parts.Length == 1
                ? Observable.Return(noArea)
                : ContentFileIsGone(resolution.Prefix, parts[0], string.Join('/', parts.Skip(1)), caller));
    }

    /// <summary>Whether <paramref name="nodePath"/> itself answers that it has no area <paramref name="area"/>.</summary>
    private IObservable<bool> HasNoArea(string nodePath, string area) => Observable.Defer(() =>
    {
        var stream = hub.StreamSubscribingHub().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address(nodePath), new LayoutAreaReference(area));
        return stream.GetControlStream(area)
            .Where(control => control is not null && !AreaFrameClassifier.IsTransientFrame(control))
            .Take(1)
            .Select(AreaFrameClassifier.IsAreaNotFound)
            .DefaultIfEmpty(false)
            .Finally(stream.Dispose);
    });

    /// <summary>
    /// Whether the collection <paramref name="collectionName"/> of <paramref name="nodePath"/> answers that it
    /// holds neither a file nor a folder at <paramref name="file"/>. The bytes are never read. A path inside a
    /// folder that stands for a node the caller may not read is answered as gone, as the folder listing does.
    /// </summary>
    /// <param name="nodePath">The node the link names.</param>
    /// <param name="collectionName">The collection on it.</param>
    /// <param name="file">The path within the collection.</param>
    /// <param name="caller">Who wrote the page.</param>
    private IObservable<bool> ContentFileIsGone(
        string nodePath, string collectionName, string file, AccessContext caller)
    {
        if (hub.ServiceProvider.GetService<IContentService>() is not { } contentService)
            return Observable.Return(false);
        var qualifiedName = $"{nodePath}/{collectionName}";
        var address = new Address(nodePath);
        return ReadHub.Observe(
                new GetDataRequest(new ContentCollectionReference([collectionName])),
                o => o.WithTarget(address).WithAccessContext(caller))
            .Take(1)
            .SelectMany(response =>
            {
                if (response.Message is not GetDataResponse { Error: null } answer)
                    return Observable.Return(false);
                var configs = answer.Data switch
                {
                    JsonElement json => JsonSerializer.Deserialize<ContentCollectionConfig[]>(json, hub.JsonSerializerOptions),
                    IReadOnlyCollection<ContentCollectionConfig> direct => direct,
                    _ => null,
                };
                if (configs is null)
                    return Observable.Return(false);
                if (configs.FirstOrDefault(c => c.Name == collectionName) is not { } config)
                    return Observable.Return(true);
                contentService.AddConfiguration(config.Borrowed(qualifiedName, address));
                var folder = Path.GetDirectoryName(file)?.Replace('\\', '/') ?? "";
                return NodeFolderAccess.IsReadable(
                        hub, config.Address?.ToString() ?? nodePath, folder, NodeFolderAccess.ViewerOf(hub, caller))
                    .SelectMany(readable => !readable
                        ? Observable.Return(true)
                        : contentService.GetCollection(qualifiedName).Take(1).SelectMany(collection => collection is null
                            ? Observable.Return(false)
                            : collection.GetContentSize(file).SelectMany(size => size is not null
                                ? Observable.Return(false)
                                : IsNoFolder(collection, folder, Path.GetFileName(file)))));
            });
    }

    /// <summary>The path is no file; whether it is no folder either. A name with an extension is never taken for one.</summary>
    private static IObservable<bool> IsNoFolder(ContentCollection collection, string parent, string name) =>
        Path.HasExtension(name)
            ? Observable.Return(true)
            : collection.GetFolders(parent)
                .Any(folder => string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase))
                .Select(found => !found);
}
