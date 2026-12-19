using System.Reactive.Linq;
using MeshWeaver.ContentCollections;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// The <see cref="IFileActionSource"/> over the <see cref="UiContribution"/> catalog — the
/// <see cref="UiContribution.FileContext"/> lane (<c>Doc/GUI/FileActions</c>). It composes the live
/// inputs — the catalog, the viewer's admin verdict, the viewer's effective permissions on the node
/// that holds the file and, for an entry that asks for it, the viewer's Read verdict on the package's
/// address — and hands them to the pure <see cref="UiContributionProjection.ProjectFileActions"/> /
/// <see cref="UiContributionProjection.FilterFileActions"/>. Every missing piece of evidence narrows:
/// an anonymous or virtual viewer gets no actions, and a pending or undetermined address probe hides
/// the action (the undetermined one is logged as a degraded dependency).
/// </summary>
internal sealed class UiContributionFileActions : IFileActionSource
{
    /// <inheritdoc />
    public IObservable<IReadOnlyList<FileAction>> For(LayoutAreaHost host, string nodePath, string collection, string filePath)
    {
        var none = Observable.Return<IReadOnlyList<FileAction>>([]);
        var hub = host.Hub;
        if (hub.ServiceProvider.GetService<UiContributionCatalog>() is not { } catalog)
            return none;
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var viewer = accessService?.Context ?? accessService?.CircuitContext;
        if (viewer is not { ObjectId: { Length: > 0 } viewerObjectId, IsVirtual: false })
            return none;
        var viewerId = accessService.ViewerId();
        // Bound on the render turn, never inside a long-lived selector.
        var adminVerdict = AdminAppNodeType.LiveAdminVerdict(hub, viewerObjectId);
        var permissions = hub.GetEffectivePermissions(nodePath, viewerObjectId);
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.Configuration.FileActions");

        return catalog.Contributions
            .CombineLatest(adminVerdict, permissions, (contributions, isAdmin, perms) =>
                UiContributionProjection.FilterFileActions(
                    UiContributionProjection.ProjectFileActions(contributions, nodePath, collection, filePath, isAdmin, viewerId),
                    perms))
            .DistinctUntilChanged(Key, StringComparer.Ordinal)
            .Select(entries => WithAddressAccess(entries,
                address => hub.CheckPermissionOutcome(address, viewerObjectId, Permission.Read),
                (address, reason) => logger?.LogWarning(
                    "File action hidden: no verdict on Read of '{Address}' for viewer {Viewer} (degraded dependency): {Reason}",
                    address, viewerObjectId, reason)))
            .Switch()
            .Select(entries => (IReadOnlyList<FileAction>)[.. entries.Select(e => new FileAction(
                e.Id, Label(host, e), e.Icon, e.Href))]);
    }

    /// <summary>
    /// Folds the live address probes: an entry without one passes; a probed one passes only on a
    /// GRANTED Read verdict. Seeded with every probe false, so the page never waits on a probe and a
    /// pending one hides the action.
    /// </summary>
    internal static IObservable<IReadOnlyList<UiContributionProjection.FileActionEntry>> WithAddressAccess(
        IReadOnlyList<UiContributionProjection.FileActionEntry> entries,
        Func<string, IObservable<PermissionCheckOutcome>> outcomeOf,
        Action<string, string>? onUndetermined = null)
    {
        if (entries.Count == 0)
            return Observable.Return<IReadOnlyList<UiContributionProjection.FileActionEntry>>([]);
        var verdicts = entries.Select(entry => entry.AccessAddress is not { Length: > 0 } address
                ? Observable.Return(true)
                : Observable.Defer(() => outcomeOf(address))
                    .Do(outcome =>
                    {
                        if (outcome is { UndeterminedReason: { } reason })
                            onUndetermined?.Invoke(address, reason);
                    })
                    .Select(outcome => outcome.IsGranted)
                    .StartWithInline(false))
            .ToList();
        return verdicts.CombineLatest()
            .Select(granted => (IReadOnlyList<UiContributionProjection.FileActionEntry>)
                [.. entries.Where((_, i) => granted[i])]);
    }

    private static string Key(IReadOnlyList<UiContributionProjection.FileActionEntry> entries)
        => string.Join('\n', entries.Select(e => $"{e.Id}|{e.Href}|{e.Label}|{e.LabelKey}|{e.Icon}|{e.AccessAddress}|{e.Order}|{e.RequiredPermission}"));

    private static string Label(LayoutAreaHost host, UiContributionProjection.FileActionEntry entry)
        => entry.LabelKey is { Length: > 0 } key && LocalizationCatalog.ContainsKey(key) ? host.Localize(key) : entry.Label;
}
