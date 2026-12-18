using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.ContentCollections;

/// <summary>
/// 🚨 A content collection's FOLDERS can be named after NODES — and a node's name is not the
/// collection owner's to show (MeshWeaver#9602).
///
/// <para><b>Why folders are node names.</b> A Space's <c>content</c> collection is mounted once on the
/// partition root and inherited by every descendant (<c>ExposeInChildren</c>); a descendant's files
/// land at <c>{descendant-relative path}/{file}</c> inside it (<see cref="ContentFileResolver.CombineOwnerRelative"/>).
/// A per-node mapping such as <c>attachments/{nodePath}</c> nests the same way: node <c>A/B</c>'s
/// folder is the sub-folder <c>B</c> of <c>A</c>'s. Every listing of that collection — the Files page,
/// <c>ContentList</c> over MCP and REST, the <c>content:</c> completion, an export — was checked only
/// against Read on the collection's OWNER, so a viewer who may read the Space but not
/// <c>Space/Secret</c> saw a folder named <c>Secret</c> (and could fetch the files in it through the
/// owner's collection URL), while opening <c>Space/Secret</c> answered not-found.</para>
///
/// <para><b>The rule.</b> A collection-relative path <c>s1/s2/…</c> under owner <c>O</c> passes the
/// scopes <c>O/s1</c>, <c>O/s1/s2</c>, …. A scope the viewer holds no Read on is absent: its folder is not
/// listed and nothing below it resolves. "Holds Read" is the permission fold
/// (<c>hub.CheckPermission(path, viewer, Permission.Read)</c>) — the
/// SAME check the point read (<c>GetMeshNodeStream</c>) applies before it answers, so a folder and the
/// node it names agree by construction. A folder that names no node inherits the owner's grants through
/// the fold and is therefore governed by the owner, exactly as before.</para>
///
/// <para><b>Fail-closed.</b> A check that faults, completes without a verdict or stalls past the bound
/// withholds every candidate: a listing then shows fewer folders rather than possibly a forbidden one.</para>
///
/// <para><b>Not covered here:</b> a node-type access rule that refuses a read the grants would allow is
/// decided by the point read alone; the fold does not see it.</para>
/// </summary>
public static class NodeFolderAccess
{
    /// <summary>Bound on one decision.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The node paths a collection-relative path passes through under <paramref name="owner"/>:
    /// <c>O/s1</c>, <c>O/s1/s2</c>, … — one per segment. Blank segments are dropped. Pure.
    /// </summary>
    /// <param name="owner">The node the collection belongs to.</param>
    /// <param name="relativePath">The collection-relative path (folders only, or including a file name).</param>
    public static ImmutableList<string> NodePathsAlong(string owner, string? relativePath)
    {
        var root = owner.Trim('/');
        var segments = (relativePath ?? "").Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var builder = ImmutableList.CreateBuilder<string>();
        var current = root;
        foreach (var segment in segments)
        {
            current = current.Length == 0 ? segment : $"{current}/{segment}";
            builder.Add(current);
        }
        return builder.ToImmutable();
    }

    /// <summary>
    /// The viewer the gate decides for: the caller when one is given, otherwise the ambient identity
    /// (the same one an unstamped post would carry). Null when neither is known.
    /// </summary>
    /// <param name="hub">The hub whose access service carries the ambient identity.</param>
    /// <param name="caller">An explicit caller, or null.</param>
    public static string? ViewerOf(IMessageHub hub, AccessContext? caller)
    {
        if (caller is not null)
            return caller.ObjectId ?? "";
        var access = hub.ServiceProvider.GetService<AccessService>();
        return (access?.Context ?? access?.CircuitContext)?.ObjectId;
    }

    /// <summary>
    /// Emits ONCE: the subset of <paramref name="candidates"/> <paramref name="viewerId"/> holds no Read on. Empty input answers empty without a read.
    /// </summary>
    /// <param name="hub">The hub holding the mesh service.</param>
    /// <param name="candidates">Node paths to judge.</param>
    /// <param name="viewerId">The reader; null when none is known (nothing is withheld then).</param>
    public static IObservable<ImmutableHashSet<string>> Unreadable(
        IMessageHub hub, IReadOnlyCollection<string> candidates, string? viewerId)
    {
        var all = candidates.Where(p => !string.IsNullOrEmpty(p))
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        if (all.IsEmpty)
            return Observable.Return(ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase));
        if (viewerId == WellKnownUsers.System)
            return Observable.Return(ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase));

        // No identity to decide for: the caller's own read (the owner's config lookup) carried the
        // ambient one, and nothing narrower is known — leave the listing as that read decided it.
        if (viewerId is null)
            return Observable.Return(ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase));

        var legs = all.Select(path => Judge(hub, path, viewerId)).ToList();
        return legs.CombineLatest()
            .Select(answers => answers.Where(a => !a.Readable).Select(a => a.Path)
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase))
            // The fold answers synchronously, inside its own gate; whatever the caller chains onto this
            // verdict (a listing, a file read, the next mesh operation) must not run inside it (#899).
            .TakeDecisionOutsideGate()
            // A check that completes without a verdict withholds, like one that faults.
            .DefaultIfEmpty(all)
            .Timeout(Budget)
            .Catch((Exception ex) =>
            {
                hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(NodeFolderAccess))
                    .LogWarning(ex, "The node-folder read check over {Count} path(s) reached no verdict — every one is withheld", all.Count);
                return Observable.Return(all);
            });
    }

    /// <summary>
    /// Emits ONCE whether every node along <paramref name="relativePath"/> under
    /// <paramref name="owner"/> is readable to <paramref name="viewerId"/> (segments that name no node
    /// do not count). The last segment counts too, so a file named like a node is judged as that node.
    /// </summary>
    /// <param name="hub">The hub holding the mesh service.</param>
    /// <param name="owner">The collection's owner.</param>
    /// <param name="relativePath">The collection-relative path.</param>
    /// <param name="viewerId">The reader; null when none is known.</param>
    public static IObservable<bool> IsReadable(IMessageHub hub, string owner, string? relativePath, string? viewerId)
        => Unreadable(hub, NodePathsAlong(owner, relativePath), viewerId).Select(set => set.IsEmpty);

    /// <summary>
    /// Emits ONCE: <paramref name="items"/> without those whose collection-relative path passes a node
    /// <paramref name="viewerId"/> cannot read. Order is kept.
    /// </summary>
    /// <typeparam name="T">The listed item.</typeparam>
    /// <param name="hub">The hub holding the mesh service.</param>
    /// <param name="owner">The collection's owner.</param>
    /// <param name="items">The listing.</param>
    /// <param name="relativePathOf">The item's collection-relative path.</param>
    /// <param name="viewerId">The reader; null when none is known.</param>
    /// <param name="isFile">Whether an item is a file (judged by its folders only); null = every item is a folder.</param>
    public static IObservable<IReadOnlyList<T>> Filter<T>(
        IMessageHub hub, string owner, IReadOnlyList<T> items, Func<T, string?> relativePathOf, string? viewerId,
        Func<T, bool>? isFile = null)
    {
        // A file is judged by the folders it sits in — its own name is a file, not a scope — so a level
        // of N files costs the checks of its folder chain, not N.
        var along = items.Select(item =>
        {
            var paths = NodePathsAlong(owner, relativePathOf(item));
            return (Item: item, Paths: isFile?.Invoke(item) == true && paths.Count > 0 ? paths.RemoveAt(paths.Count - 1) : paths);
        }).ToList();
        var candidates = along.SelectMany(a => a.Paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return Unreadable(hub, candidates, viewerId)
            .Select(hidden => (IReadOnlyList<T>)along
                .Where(a => !a.Paths.Any(hidden.Contains))
                .Select(a => a.Item)
                .ToList());
    }

    /// <summary>One scope: whether the viewer holds Read there (the fold the point read asks).</summary>
    private static IObservable<(string Path, bool Readable)> Judge(IMessageHub hub, string path, string viewerId)
        => hub.CheckPermission(path, viewerId, Permission.Read)
            .Take(1)
            .Select(readable => (path, readable));
}
