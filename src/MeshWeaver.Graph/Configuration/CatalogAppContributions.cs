using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Layout;
using MeshWeaver.Data;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// One tab a package contributes to another package's catalog app (<see cref="UiContribution.AppTabContext"/>),
/// as <see cref="UiContributionProjection.ProjectAppTabs"/> projects it: the stable id (the contribution node's
/// id), the label and icon, the hub and area its body embeds, its order, the permission floor on the host
/// node, and whether the viewer must hold Read on <paramref name="Address"/> before it shows.
/// </summary>
internal sealed record AppTab(
    string Id,
    string Label,
    string? Icon,
    string Address,
    string Area,
    int Order,
    Permission RequiredPermission,
    bool RequireAddressAccess);

/// <summary>
/// The graph's <see cref="ICatalogAppContributions"/>: the <see cref="UiContribution.AppTabContext"/> entries of
/// the shared <see cref="UiContributionCatalog"/> whose Host is the node rendering the app, LIVE — projected
/// through the closed gate vocabulary (<see cref="UiContributionProjection.ProjectAppTabs"/>), filtered by the
/// viewer's live permissions on the host node, and, for an entry demanding
/// <see cref="UiContributionGates.RequireAddressAccess"/>, held back until the viewer's Read verdict on the
/// embedded address is GRANTED (the person-app lane's fold, <see cref="SettingsMenuItemsExtensions.ApplyAddressAccess"/>).
/// Each tab is a <see cref="CatalogCategory"/> whose <see cref="CatalogCategory.Body"/> embeds the contributing
/// package's own area through <see cref="LayoutAreaControl"/>, in the viewer's context, with its own checks.
/// Fails closed for an anonymous or virtual viewer: no contributed tabs.
/// </summary>
internal sealed class CatalogAppContributions(UiContributionCatalog catalog) : ICatalogAppContributions
{
    /// <inheritdoc />
    public IObservable<IReadOnlyList<CatalogCategory>> TabsFor(LayoutAreaHost host)
    {
        // Bound on the render turn: the viewer is the one captured for THIS render.
        if (host.ViewerContext is not { IsVirtual: false, ObjectId: { Length: > 0 } viewerId })
            return Observable.Return<IReadOnlyList<CatalogCategory>>([]);
        var hostPath = host.Hub.Address.ToString();
        var adminVerdict = AdminAppNodeType.LiveAdminVerdict(host.Hub, viewerId);
        var logger = host.Hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.Configuration.AppTabs");
        return Observable.Defer(() =>
        {
            // The host node's SHAPE for the gates: the tabs never wait on it (an entry whose gates need it
            // is held back by the projection until it arrives), and a fault narrows rather than breaks.
            var hostNode = host.Workspace.GetMeshNodeStream()
                .Select(node => (MeshNode?)node)
                .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null))
                .StartWithInline((MeshNode?)null);
            return catalog.Contributions
                .CombineLatest(adminVerdict, hostNode, host.Hub.GetEffectivePermissions(hostPath, viewerId),
                    (contributions, isAdmin, node, permissions) => UiContributionProjection.FilterAppTabs(
                        UiContributionProjection.ProjectAppTabs(contributions, hostPath, node, isAdmin, viewerId), permissions))
                .DistinctUntilChanged(Key, StringComparer.Ordinal)
                .Select(tabs => ApplyAddressAccess(tabs,
                    address => host.Hub.CheckPermissionOutcome(address, viewerId, Permission.Read),
                    (address, reason) => logger?.LogWarning(
                        "App tab hidden: no verdict on Read of '{Address}' for viewer {Viewer} (degraded dependency): {Reason}",
                        address, viewerId, reason)))
                .Switch()
                .Select(tabs => (IReadOnlyList<CatalogCategory>)[.. tabs.Select(Category)]);
        });
    }

    /// <summary>What makes two projections the same menu: every tab's id, address, area and order. Pure.</summary>
    internal static string Key(IReadOnlyList<AppTab> tabs)
        => string.Join('\n', tabs.Select(t => $"{t.Id}|{t.Address}|{t.Area}|{t.Order}|{t.Label}|{t.RequireAddressAccess}"));

    /// <summary>The tabs that pass <see cref="UiContributionGates.RequireAddressAccess"/>: a tab with no probe as is,
    /// a probed one only on a GRANTED Read verdict on its address — pending and undetermined hide it (fail closed;
    /// the undetermined reason is logged). The person-app lane's fold, for this record.</summary>
    internal static IObservable<IReadOnlyList<AppTab>> ApplyAddressAccess(
        IReadOnlyList<AppTab> tabs,
        Func<string, IObservable<PermissionCheckOutcome>> outcomeOf,
        Action<string, string>? onUndetermined = null)
    {
        if (tabs.Count == 0)
            return Observable.Return<IReadOnlyList<AppTab>>([]);
        var verdicts = tabs.Select(tab => !tab.RequireAddressAccess
                ? Observable.Return(true)
                : Observable.Defer(() => outcomeOf(tab.Address))
                    .Do(outcome =>
                    {
                        if (outcome is { UndeterminedReason: { } reason })
                            onUndetermined?.Invoke(tab.Address, reason);
                    })
                    .Select(outcome => outcome.IsGranted)
                    .StartWithInline(false)
                    .DistinctUntilChanged())
            .ToList();
        return Observable.CombineLatest(verdicts)
            .Select(passes => (IReadOnlyList<AppTab>)[.. tabs.Where((_, i) => passes[i])]);
    }

    /// <summary>One projected tab as a catalog category: no searches, its body the embedded area. Pure.</summary>
    internal static CatalogCategory Category(AppTab tab) =>
        new(tab.Id, tab.Label, ImmutableList<CatalogSearch>.Empty)
        {
            Body = Controls.LayoutArea(new Address(tab.Address), tab.Area),
        };
}
