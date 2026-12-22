using System.Reactive.Linq;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using static MeshWeaver.PluginCatalog.InstanceRebootLayoutAreas;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The pages of an <c>Admin/_PackageUninstall/{id}</c> and an <c>Admin/_ModuleReload/{id}</c> request
/// (MeshWeaver#9116), built as <see cref="InstanceRebootLayoutAreas"/> is: the platform's controls, bound to
/// the request's own node stream. The outcome sentences (<see cref="PackageUninstallRequest.ModuleOutcome"/> and
/// the two <c>Failure</c>s) are rendered in the VIEWER's language from the keyed form stored beside them, and as
/// written when there is none that reproduces them. The log is the audit trail and stays English.
/// </summary>
public static class PackageRequestLayoutAreas
{
    /// <summary>Registers the uninstall request's page as the node's Overview.</summary>
    /// <param name="configuration">The request node's hub configuration.</param>
    /// <returns>The configuration with the page registered.</returns>
    public static MessageHubConfiguration AddPackageUninstallViews(this MessageHubConfiguration configuration)
        => configuration.AddLayout(layout => layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea,
            (host, _) => Page<PackageUninstallRequest>(host, Render)));

    /// <summary>Registers the reload request's page as the node's Overview.</summary>
    /// <param name="configuration">The request node's hub configuration.</param>
    /// <returns>The configuration with the page registered.</returns>
    public static MessageHubConfiguration AddModuleReloadRequestViews(this MessageHubConfiguration configuration)
        => configuration.AddLayout(layout => layout.WithNodePage(MeshNodeLayoutAreas.OverviewArea,
            (host, _) => Page<ModuleReloadRequest>(host, Render)));

    private static IObservable<UiControl?> Page<TRequest>(LayoutAreaHost host, Func<TRequest, string?, UiControl> render) where TRequest : class
    {
        // Captured at entry: the stream below emits on whichever turn the node changes on.
        var locale = host.ViewerLocale();
        var options = host.Hub.JsonSerializerOptions;
        return host.Workspace.GetMeshNodeStream()
            .SelectMany(node => node?.ContentAs<TRequest>(options) is { } request ? new[] { request } : [])
            .Select(request => (UiControl?)render(request, locale));
    }

    /// <summary>The uninstall page for <paramref name="request"/> in <paramref name="locale"/>. Pure.</summary>
    /// <param name="request">The request.</param>
    /// <param name="locale">The viewer's language tag.</param>
    /// <returns>The page.</returns>
    public static UiControl Render(PackageUninstallRequest request, string? locale)
    {
        string T(string key) => LocalizationCatalog.GetNamed(key, locale, null);
        var status = LocalizationCatalog.GetNamed($"uninstall.status.{request.Status}", locale, null, fallback: request.Status);

        var page = Controls.Stack.WithWidth("100%").WithVerticalGap(12)
            .WithView(Controls.H2($"{T("uninstall.view.title")} — {status}"))
            .WithView(Facts(locale,
                ("uninstall.view.package", request.Package),
                ("reboot.view.reason", request.Reason),
                ("reboot.view.requestedBy", request.RequestedBy),
                ("reboot.view.requestedAt", InstanceReboot.Stamp(request.RequestedAt)),
                ("uninstall.view.supersededBy", request.SupersededBy),
                ("uninstall.view.retiredByFlag", request.RetiredByFlag),
                ("reboot.view.module", request.Module),
                ("uninstall.view.confirmationRequired", request.ConfirmationRequired),
                ("uninstall.view.confirmedBy", request.ConfirmedBy),
                ("uninstall.view.completedAt", At(request.CompletedAt))));

        page = Sentence(page, T("reboot.view.failure"), KeyedSentence.Localize(request.Failure, request.FailureText, locale));
        page = Sentence(page, T("uninstall.view.moduleOutcome"), KeyedSentence.Localize(request.ModuleOutcome, request.ModuleOutcomeText, locale));
        page = Sentence(page, T("uninstall.view.confirmationRefusal"), request.ConfirmationRefusal);

        if (!request.Partitions.IsEmpty)
            page = page
                .WithView(Controls.H3(T("uninstall.view.partitions")))
                .WithView(Grid(
                    request.Partitions.Select(p => new PartitionRow(
                        p.Partition,
                        string.Join(", ", p.RowsByTable.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}")),
                        string.Join("; ", p.Unmeasured),
                        p.TornDown ? p.TeardownOutcome ?? "✓" : "—")).ToArray(),
                    (nameof(PartitionRow.Partition), T("uninstall.view.partition")),
                    (nameof(PartitionRow.Rows), T("uninstall.view.rows")),
                    (nameof(PartitionRow.NotCounted), T("uninstall.view.notCounted")),
                    (nameof(PartitionRow.Dropped), T("uninstall.view.dropped"))));

        return Log(page, request.Log, locale);
    }

    /// <summary>The reload page for <paramref name="request"/> in <paramref name="locale"/>. Pure.</summary>
    /// <param name="request">The request.</param>
    /// <param name="locale">The viewer's language tag.</param>
    /// <returns>The page.</returns>
    public static UiControl Render(ModuleReloadRequest request, string? locale)
    {
        string T(string key) => LocalizationCatalog.GetNamed(key, locale, null);
        var status = LocalizationCatalog.GetNamed($"reload.status.{request.Status}", locale, null, fallback: request.Status);

        var page = Controls.Stack.WithWidth("100%").WithVerticalGap(12)
            .WithView(Controls.H2($"{T("reload.view.title")} — {status}"))
            .WithView(Facts(locale,
                ("reboot.view.module", request.Module ?? T("reload.view.everyModule")),
                ("reboot.view.reason", request.Reason),
                ("reboot.view.requestedBy", request.RequestedBy),
                ("reboot.view.requestedAt", InstanceReboot.Stamp(request.RequestedAt)),
                ("uninstall.view.completedAt", At(request.CompletedAt))));

        page = Sentence(page, T("reboot.view.failure"), KeyedSentence.Localize(request.Failure, request.FailureText, locale));

        if (!request.Items.IsEmpty)
            page = page
                .WithView(Controls.H3(T("reboot.view.modules")))
                .WithView(Grid(
                    request.Items.Select(i => new ItemRow(
                        i.Module, i.RunningVersion ?? "", i.TargetVersion ?? "", i.Landed ? "✓" : "—", i.Failure ?? i.Decision ?? "")).ToArray(),
                    (nameof(ItemRow.Module), T("reboot.view.module")),
                    (nameof(ItemRow.Running), T("reload.view.running")),
                    (nameof(ItemRow.Version), T("reboot.view.version")),
                    (nameof(ItemRow.Landed), T("reboot.view.landed")),
                    (nameof(ItemRow.Detail), T("reboot.view.detail"))));

        return Log(page, request.Log, locale);
    }

    private static string? At(DateTimeOffset? at) => at is { } v ? InstanceReboot.Stamp(v) : null;

    /// <summary>The facts that are set, one row each.</summary>
    private static UiControl Facts(string? locale, params (string Key, string? Value)[] facts) => Grid(
        facts.SelectMany(f => string.IsNullOrEmpty(f.Value)
            ? Array.Empty<RebootFactRow>()
            : [new RebootFactRow(LocalizationCatalog.GetNamed(f.Key, locale, null), f.Value)]).ToArray(),
        (nameof(RebootFactRow.Property), LocalizationCatalog.GetNamed("reboot.view.property", locale, null)),
        (nameof(RebootFactRow.Value), LocalizationCatalog.GetNamed("reboot.view.value", locale, null)));

    private static StackControl Sentence(StackControl page, string title, string? text) => string.IsNullOrEmpty(text)
        ? page
        : page.WithView(Controls.H3(title)).WithView(Controls.Body(text));

    private static StackControl Log(StackControl page, IEnumerable<string> lines, string? locale)
    {
        var title = LocalizationCatalog.GetNamed("reboot.view.log", locale, null);
        return page
            .WithView(Controls.H3(title))
            .WithView(Grid(lines.Select(line => new RebootLogRow(line)).ToArray(), (nameof(RebootLogRow.Line), title)));
    }

    /// <summary>One partition the uninstall covers, as the viewer reads it.</summary>
    public sealed record PartitionRow(string Partition, string Rows, string NotCounted, string Dropped);

    /// <summary>One module the reload covers, as the viewer reads it.</summary>
    public sealed record ItemRow(string Module, string Running, string Version, string Landed, string Detail);
}
