using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// The built-in <c>Redirect</c> node type — a tombstone left at a path that MOVED, whose content is
/// a <see cref="NodeRedirect"/> naming the new location.
///
/// <para>Declaring one is pure data. A repo commits a node file at the retired path; no framework
/// change, no configuration lambda, and re-importing the same file is idempotent:</para>
///
/// <code>
/// {
///   "id": "UWDeepfield",
///   "namespace": "Reinsurance",
///   "nodeType": "Redirect",
///   "name": "UW Deepfield",
///   "content": {
///     "$type": "NodeRedirect",
///     "targetPath": "Reinsurance/Underwriting",
///     "scope": "Subtree",
///     "reason": "Merged into Underwriting"
///   }
/// }
/// </code>
///
/// <para>Browsing to <c>Reinsurance/UWDeepfield/Pricing/Rates</c> then lands on
/// <c>Reinsurance/Underwriting/Pricing/Rates</c>. The view below is what a viewer sees when the
/// redirect is NOT followed — an <see cref="RedirectScope.Exact"/> declaration reached by a deep
/// link, a cycle, the hop cap, or a target that no longer exists. It names the destination and links
/// to it rather than dead-ending, which is the whole point of leaving the tombstone behind.</para>
///
/// <para>Any OTHER area asked of the tombstone comes from a view that was open while the node moved;
/// it is answered with that area of the target (<see cref="MovedArea"/>).</para>
/// </summary>
public static class RedirectNodeType
{
    /// <summary>The NodeType value used to identify redirect declarations.</summary>
    public const string NodeType = NodeRedirectRules.NodeTypeName;

    /// <summary>Registers the built-in "Redirect" MeshNode on the mesh builder.</summary>
    public static TBuilder AddRedirectType<TBuilder>(this TBuilder builder) where TBuilder : MeshBuilder
    {
        builder.AddMeshNodes(CreateMeshNode());
        return builder;
    }

    /// <summary>Creates the MeshNode definition for the Redirect node type.</summary>
    public static MeshNode CreateMeshNode() => new(NodeType)
    {
        Name = "Redirect",
        Icon = "/static/NodeTypeIcons/link.svg",
        HubConfiguration = config => config
            .AddRedirectViews()
            .AddMeshDataSource(source => source
                .WithContentType<NodeRedirect>())
    };

    /// <summary>Registers the Redirect node's layout areas.</summary>
    public static MessageHubConfiguration AddRedirectViews(this MessageHubConfiguration configuration)
        => configuration
            .AddLayout(layout =>
            {
                var named = layout
                    .WithDefaultArea(MeshNodeLayoutAreas.OverviewArea)
                    // The "this moved" page draws the standard header itself (BuildOverview →
                    // MeshNodeLayoutAreas.BuildHeader), so the framework adds no second line (#4500).
                    .WithNodePage(MeshNodeLayoutAreas.OverviewArea, Overview,
                        NodePageProvenance.RenderedByThePage)
                    .WithView(MeshNodeLayoutAreas.CreateNodeArea, CreateLayoutArea.Create);
                // Never an area a named renderer owns, and never a framework slot ($Menu, $Dialog):
                // every renderer matching an area first removes that area's content.
                return named.WithView(
                    ctx => !string.IsNullOrEmpty(ctx.Area)
                           && !ctx.Area.StartsWith('$')
                           && !named.HasNamedRenderer(ctx.Area),
                    // The null passes the store through at once, so the node menu composed with this
                    // renderer never waits for the resolution below.
                    (host, ctx) => MovedArea(host, ctx).StartWithInline((UiControl?)null));
            });

    /// <summary>
    /// An area the moved node used to serve, asked of the tombstone. A view that was open while the
    /// node moved (an embed in a chat reply, a dialog) stays bound to the old address and never
    /// navigates, so nothing else follows the declaration for it. The answer is the same area of the
    /// target, mounted by the VIEWER under their own rights: the tombstone reads none of it and grants
    /// nothing.
    /// </summary>
    private static IObservable<UiControl?> MovedArea(LayoutAreaHost host, RenderingContext context)
        => ObserveMountedAddress(host)
            .Select(address => address is null
                ? Overview(host, context)
                : Observable.Return<UiControl?>(new LayoutAreaControl(new Address(address), host.Reference)))
            .Switch();

    /// <summary>The address this tombstone's areas are mounted at (<see cref="MountedAddress"/>), live on
    /// the declaration. An address only: nothing of the target is read here.</summary>
    private static IObservable<string?> ObserveMountedAddress(LayoutAreaHost host)
        => host.Workspace.GetMeshNodeStream()
            .Select(node => NodeRedirectRules.Normalize(
                node.ContentAs<NodeRedirect>(host.Hub.JsonSerializerOptions)?.TargetPath))
            .DistinctUntilChanged()
            .Select(target => target.Length == 0
                ? Observable.Return<string?>(null)
                : host.Hub.ServiceProvider.GetRequiredService<IPathResolver>()
                    .ResolveNavigationPath(target)
                    .Take(1)
                    .Select(resolution => MountedAddress(target, resolution)))
            .Switch();

    /// <summary>
    /// Where a moved area is mounted: the END of the redirect chain, so tombstones never mount each
    /// other, or null (the "this moved" page) when the chain loops or is too long. A target that is not
    /// there yet is mounted at its own address, never at the ancestor the resolver falls back to: a
    /// target can be written after its tombstone, and the view opens when it is. Pure.
    /// </summary>
    /// <param name="target">The normalized target of this tombstone.</param>
    /// <param name="resolution">What navigation resolves <paramref name="target"/> to.</param>
    internal static string? MountedAddress(string target, AddressResolution? resolution) => resolution switch
    {
        { RedirectDiagnostic: RedirectDiagnostic.Loop or RedirectDiagnostic.DepthExceeded } => null,
        { RedirectDiagnostic: null } when string.IsNullOrEmpty(resolution.Remainder) => resolution.Prefix,
        _ => target,
    };

    /// <summary>
    /// The "this moved" page. Reached only when navigation did NOT follow the declaration, so it has
    /// to answer the viewer's question by itself: where did this go, and can I get there from here.
    /// </summary>
    public static IObservable<UiControl?> Overview(LayoutAreaHost host, RenderingContext _)
        => host.Workspace.GetMeshNodeStream()
            .Select(node => (UiControl?)BuildOverview(host, node));

    private static UiControl BuildOverview(LayoutAreaHost host, MeshNode? node)
    {
        var container = Controls.Stack.WithWidth("100%")
            .WithStyle(MeshNodeLayoutAreas.GetContainerStyle(host))
            .WithView(MeshNodeLayoutAreas.BuildHeader(host, node, false));

        var redirect = node.ContentAs<NodeRedirect>(host.Hub.JsonSerializerOptions);
        var target = NodeRedirectRules.Normalize(redirect?.TargetPath);

        if (target.Length == 0)
        {
            // A declaration with no target is inert. Say so rather than rendering an empty page —
            // an author looking at this needs to know the node is the problem.
            return container.WithView(Controls.Markdown(host.Localize("redirect.noTarget")));
        }

        container = container.WithView(Controls.Markdown(
            $"{host.Localize("redirect.movedTo")}\n\n### [{target}](/{target})"));

        if (!string.IsNullOrWhiteSpace(redirect!.Reason))
            container = container.WithView(Controls.Markdown(redirect.Reason!));

        if (redirect.Scope == RedirectScope.Exact)
            container = container.WithView(Controls.Markdown(host.Localize("redirect.exactScopeHint")));

        return container;
    }
}
