using System.Reactive.Linq;
using MeshWeaver.Application.Styles;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataGrid;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using MeshWeaver.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.GitSync;

/// <summary>A DataGrid row for a synced GitHub issue (plain, camel-cased for the grid binding).</summary>
public record GitHubIssueRow(int Number, string Title, string State, string Author, string Labels, int Comments, string Updated);

/// <summary>A DataGrid row for a live GitHub pull request summary.</summary>
public record GitHubPrRow(int Number, string Title, string Author, string Status, string Draft, string Branches, string Updated);

/// <summary>
/// The "GitHub Issues &amp; PRs" settings tab — the browse/act surface for the issue + pull-request
/// integration (the sync/commit/PR-draft flow lives in the "GitHub Sync" tab). Appears on the
/// Settings page of any node within a Space (always acting on the containing Space), gated on
/// Update, exactly like <see cref="GitHubSyncSettingsTab"/>.
///
/// <para>🚨 Structured data is rendered with <see cref="DataGridControl"/> bound to plain row
/// records — NEVER hand-built HTML. Issues are mesh nodes, so their grid binds to a LIVE synced
/// query (<see cref="IssueService.WatchIssueNodes"/>) and refreshes itself after a sync or webhook.
/// Pull requests are read LIVE from GitHub (never persisted), pushed into the grid on load / refresh.</para>
/// </summary>
public static class GitHubIssuesTab
{
    /// <summary>The settings-menu item id for the GitHub Issues &amp; PRs tab.</summary>
    public const string TabId = "GitHubIssues";

    private const string ResultId = "ghIssuesResult";
    private const string ActivityPathId = "ghIssuesActivityPath";
    private const string NewIssueFormId = "ghNewIssueForm";
    private const string MergeFormId = "ghMergeForm";
    private const string IssuesGridId = "ghIssuesGrid";
    private const string PrGridId = "ghPrGrid";

    /// <summary>Registers the GitHub Issues &amp; PRs settings tab provider (shown on the Space root).</summary>
    public static MessageHubConfiguration AddGitHubIssuesTab(this MessageHubConfiguration config)
        => config.AddSettingsMenuItems(new SettingsMenuItemProvider(GetTab))
            // It acts on the whole Space, so it is offered on the Space ROOT's settings only — never
            // on every node below it; a descendant's old link redirects to the root's tab.
            .RestrictSettingsTabsToPartitionRoot(TabId);

    private static IObservable<IReadOnlyList<SettingsMenuItemDefinition>> GetTab(
        LayoutAreaHost host, RenderingContext ctx)
    {
        IReadOnlyList<SettingsMenuItemDefinition> none = Array.Empty<SettingsMenuItemDefinition>();
        var tab = new SettingsMenuItemDefinition(
            Id: TabId,
            Label: "GitHub Issues & PRs",
            ContentBuilder: BuildContent,
            Group: "Integration",
            Icon: FluentIcons.Document(),
            GroupIcon: FluentIcons.Document(),
            Order: 260,
            RequiredPermission: Permission.None);

        var spaceRoot = SpaceRootPath(host.Hub.Address.ToString());
        if (string.IsNullOrEmpty(spaceRoot))
            return Observable.Return(none);

        return host.Workspace.GetMeshNodeStream(spaceRoot)
            .Select(node => string.Equals(node?.NodeType, GitHubSyncService.SpaceNodeType, StringComparison.Ordinal))
            .CombineLatest(
                host.Hub.GetEffectivePermissions(spaceRoot),
                (isSpace, perms) => isSpace && perms.HasFlag(Permission.Update))
            .DistinctUntilChanged()
            .Select(show => show ? (IReadOnlyList<SettingsMenuItemDefinition>)new[] { tab } : none)
            .Catch<IReadOnlyList<SettingsMenuItemDefinition>, Exception>(_ => Observable.Return(none))
            .StartWithInline(none);
    }

    private static string SpaceRootPath(string? path) =>
        string.IsNullOrEmpty(path) ? "" : path.Split('/', 2)[0];

    internal static UiControl BuildContent(LayoutAreaHost host, StackControl stack, MeshNode? node)
    {
        var sp = host.Hub.ServiceProvider;
        var issues = sp.GetRequiredService<IssueService>();
        var prs = sp.GetRequiredService<PullRequestService>();
        var userId = sp.GetService<AccessService>()?.Context?.ObjectId ?? "";
        // Capture the viewer's zone HERE, on the render turn. Both grids are filled from
        // later emissions (a synced query, an HTTP PR list) where the AsyncLocal access
        // context may no longer flow, so resolving it inside the mapper would silently
        // fall back to UTC.
        var viewerZoneId = sp.GetService<AccessService>().ViewerZoneId();
        var spacePath = SpaceRootPath(node?.Path ?? "");

        if (string.IsNullOrEmpty(spacePath))
            return stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.issues.onlyInSpace")));

        stack = stack.WithView(Controls.H2(host.Localize("ui.githubIssuesPrs")).WithStyle("margin:0 0 8px 0;"));
        stack = stack.WithView(GitSyncViews.Note(host.Localize("ui.gitSync.issues.intro")));

        // ── Issues ─────────────────────────────────────────────────────────────
        stack = stack.WithView(GitSyncViews.Section(host.Localize("ui.gitSync.issues.section.issues")));
        stack = stack.WithView(Controls.Button(host.Localize("ui.syncIssues"))
            .WithAppearance(Appearance.Accent)
            .WithClickAction(c =>
            {
                c.Host.UpdateData(ResultId, ActionNotice.Info(LocalizationCatalog.Get("ui.gitSync.issues.syncing", c.Host.ViewerLocale())));
                c.Host.Hub.SyncIssuesFromGitHub(spacePath, userId,
                        onActivityCreated: p => c.Host.UpdateData(ActivityPathId, p))
                    .Subscribe(_ => { }, ex => c.Host.UpdateData(ResultId, ActionNotice.Error(ex.Message)));
                return Task.CompletedTask;
            }));

        // Seeded at render: a data id that was never written emits nothing and never completes, so
        // the button's one-off read would leave the click unanswered (and the "enter a title"
        // message unreachable) until the person had typed into the form.
        host.UpdateData(NewIssueFormId, new Dictionary<string, object?> { ["title"] = "", ["body"] = "" });
        stack = stack.WithView(BuildNewIssueForm(issues, spacePath, userId, locale: host.ViewerLocale()));

        // Live issues grid — binds to the synced query, refreshes itself as issues land.
        host.RegisterForDisposal(issues.WatchIssueNodes(spacePath)
            .Select(nodes => MapIssues(host, nodes, viewerZoneId))
            .Subscribe(
                rows => host.UpdateData(IssuesGridId, rows),
                // Surface a faulted synced query instead of a silently-frozen grid.
                ex => host.UpdateData(ResultId, ActionNotice.Error(host.Localize("ui.gitSync.issues.listStopped", ex.Message)))));
        stack = stack.WithView(new DataGridControl(new JsonPointerReference(LayoutAreaReference.GetDataPointer(IssuesGridId)))
            .WithColumn(new PropertyColumnControl<int> { Property = nameof(GitHubIssueRow.Number).ToCamelCase() }.WithTitle("#"))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubIssueRow.Title).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.title")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubIssueRow.State).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.state")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubIssueRow.Author).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.author")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubIssueRow.Labels).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.labels")))
            .WithColumn(new PropertyColumnControl<int> { Property = nameof(GitHubIssueRow.Comments).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.comments")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubIssueRow.Updated).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.updated")))
            .WithItemSize(36)
            .Resizable());

        // ── Pull requests ────────────────────────────────────────────────────
        stack = stack.WithView(GitSyncViews.Section(host.Localize("ui.gitSync.issues.section.prs")));
        stack = stack.WithView(Controls.Button(host.Localize("ui.refreshPrs"))
            .WithAppearance(Appearance.Outline)
            .WithClickAction(c =>
            {
                PushPrs(prs, spacePath, userId, viewerZoneId,
                    rows => c.Host.UpdateData(PrGridId, rows),
                    err => c.Host.UpdateData(ResultId, ActionNotice.Error(err)));
                return Task.CompletedTask;
            }));

        // Seeded at render, for the same reason as the new-issue form above.
        host.UpdateData(MergeFormId, new Dictionary<string, object?> { ["prNumber"] = "" });
        stack = stack.WithView(BuildMergeForm(spacePath, userId, host.ViewerLocale()));

        // Initial PR load (live from GitHub, never persisted).
        host.RegisterForDisposal(prs.ListAll(spacePath, null, userId)
            .Select(rows => MapPrs(rows, viewerZoneId))
            .Catch<IReadOnlyList<GitHubPrRow>, Exception>(_ =>
                Observable.Return((IReadOnlyList<GitHubPrRow>)Array.Empty<GitHubPrRow>()))
            .Subscribe(rows => host.UpdateData(PrGridId, rows), _ => { }));
        stack = stack.WithView(new DataGridControl(new JsonPointerReference(LayoutAreaReference.GetDataPointer(PrGridId)))
            .WithColumn(new PropertyColumnControl<int> { Property = nameof(GitHubPrRow.Number).ToCamelCase() }.WithTitle("#"))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubPrRow.Title).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.title")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubPrRow.Author).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.author")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubPrRow.Status).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.status")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubPrRow.Draft).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.draft")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubPrRow.Branches).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.branches")))
            .WithColumn(new PropertyColumnControl<string> { Property = nameof(GitHubPrRow.Updated).ToCamelCase() }.WithTitle(host.Localize("ui.gitSync.issues.col.updated")))
            .WithItemSize(36)
            .Resizable());

        // ── Result area ─────────────────────────────────────────────────────
        stack = stack.WithView((h, _) => h.NoticeView(ResultId));

        return stack;
    }

    // ── Forms ──────────────────────────────────────────────────────────────────

    private static UiControl BuildNewIssueForm(IssueService issues, string spacePath, string userId, string? locale = null)
    {
        var row = Controls.Stack.WithOrientation(Orientation.Horizontal).WithStyle("gap:8px;align-items:flex-end;flex-wrap:wrap;");
        row = row.WithView(new TextFieldControl(new JsonPointerReference("title"))
        {
            Label = LocalizationCatalog.Get("ui.gitSync.issues.newTitle", locale),
            Placeholder = LocalizationCatalog.Get("ui.gitSync.issues.newTitlePlaceholder", locale),
            DataContext = LayoutAreaReference.GetDataPointer(NewIssueFormId),
        }.WithWidth("320px"));
        row = row.WithView(new TextFieldControl(new JsonPointerReference("body"))
        {
            Label = LocalizationCatalog.Get("ui.gitSync.issues.body", locale),
            Placeholder = LocalizationCatalog.Get("ui.gitSync.issues.bodyPlaceholder", locale),
            DataContext = LayoutAreaReference.GetDataPointer(NewIssueFormId),
        }.WithWidth("320px"));
        row = row.WithView(Controls.Button(LocalizationCatalog.Get("ui.createIssue", locale))
            .WithAppearance(Appearance.Outline)
            .WithReactiveClickAction(c =>
            {
                return c.Host.Stream.GetDataStream<Dictionary<string, object?>>(NewIssueFormId).Take(1).Do(d =>
                {
                    var title = Str(d, "title");
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        c.Host.UpdateData(ResultId, ActionNotice.Error(LocalizationCatalog.Get("ui.gitSync.issues.enterTitle", c.Host.ViewerLocale())));
                        return;
                    }
                    issues.CreateIssue(spacePath, title, Str(d, "body"), null, userId).Subscribe(
                        n => c.Host.UpdateData(ResultId, ActionNotice.Success(LocalizationCatalog.Get("ui.gitSync.issues.created", c.Host.ViewerLocale(), n.Name))),
                        ex => c.Host.UpdateData(ResultId, ActionNotice.Error(ex.Message)));
                }).Select(_ => System.Reactive.Unit.Default);
            }));
        return row;
    }

    private static UiControl BuildMergeForm(string spacePath, string userId, string? locale)
    {
        var row = Controls.Stack.WithOrientation(Orientation.Horizontal).WithStyle("gap:8px;align-items:flex-end;flex-wrap:wrap;");
        row = row.WithView(new TextFieldControl(new JsonPointerReference("prNumber"))
        {
            Label = LocalizationCatalog.Get("ui.gitSync.issues.mergeNumber", locale),
            Placeholder = LocalizationCatalog.Get("ui.gitSync.issues.mergePlaceholder", locale),
            DataContext = LayoutAreaReference.GetDataPointer(MergeFormId),
        }.WithWidth("200px"));
        row = row.WithView(MergeButton(LocalizationCatalog.Get("ui.gitSync.issues.mergeCommit", locale), GitHubMergeMethod.Merge, spacePath, userId));
        row = row.WithView(MergeButton(LocalizationCatalog.Get("ui.gitSync.issues.squashMerge", locale), GitHubMergeMethod.Squash, spacePath, userId));
        return row;
    }

    private static UiControl MergeButton(string label, GitHubMergeMethod method, string spacePath, string userId) =>
        Controls.Button(label)
            .WithAppearance(Appearance.Outline)
            .WithReactiveClickAction(c =>
            {
                return c.Host.Stream.GetDataStream<Dictionary<string, object?>>(MergeFormId).Take(1).Do(d =>
                {
                    if (!int.TryParse(Str(d, "prNumber"), out var number) || number <= 0)
                    {
                        c.Host.UpdateData(ResultId, ActionNotice.Error(LocalizationCatalog.Get("ui.gitSync.issues.enterNumber", c.Host.ViewerLocale())));
                        return;
                    }
                    c.Host.UpdateData(ResultId, ActionNotice.Info(LocalizationCatalog.Get("ui.gitSync.issues.merging", c.Host.ViewerLocale(), number, method)));
                    c.Host.Hub.MergePullRequestOnGitHub(spacePath, number, method, userId,
                            onActivityCreated: p => c.Host.UpdateData(ActivityPathId, p))
                        .Subscribe(_ => { }, ex => c.Host.UpdateData(ResultId, ActionNotice.Error(ex.Message)));
                }).Select(_ => System.Reactive.Unit.Default);
            });

    // ── Mapping ──────────────────────────────────────────────────────────────

    private static IReadOnlyList<GitHubIssueRow> MapIssues(LayoutAreaHost host, IReadOnlyList<MeshNode> nodes, string? zoneId)
    {
        var opts = host.Hub.JsonSerializerOptions;
        return nodes
            .Select(n => n.ContentAs<GitHubIssue>(opts))
            .Where(i => i is not null).Select(i => i!)
            .OrderByDescending(i => i.Number)
            .Select(i => new GitHubIssueRow(
                i.Number, i.Title ?? "", i.State.ToString(), i.AuthorLogin ?? "",
                string.Join(", ", i.Labels), i.CommentsCount,
                // A UTC instant late in the day is already "tomorrow" in the viewer's zone —
                // convert before formatting, even for a date-only column.
                i.UpdatedAt is { } u ? DisplayTimeExtensions.ToDisplayTime(u, zoneId).ToString("yyyy-MM-dd") : ""))
            .ToList();
    }

    private static IReadOnlyList<GitHubPrRow> MapPrs(IReadOnlyList<GitHubPullRequestSummary> prs, string? zoneId) =>
        prs.OrderByDescending(p => p.Number)
            .Select(p => new GitHubPrRow(
                p.Number, p.Title, p.AuthorLogin ?? "", p.Status.ToString(),
                p.Draft ? "draft" : "", $"{p.HeadBranch} → {p.BaseBranch}",
                p.UpdatedAt is { } u ? DisplayTimeExtensions.ToDisplayTime(u, zoneId).ToString("yyyy-MM-dd") : ""))
            .ToList();

    private static void PushPrs(
        PullRequestService prs, string spacePath, string userId, string? zoneId,
        Action<IReadOnlyList<GitHubPrRow>> onRows, Action<string> onError)
    {
        prs.ListAll(spacePath, null, userId).Select(rows => MapPrs(rows, zoneId)).Subscribe(onRows, ex => onError(ex.Message));
    }

    // ── Small view helpers ─────────────────────────────────────────────────────

    private static string Str(Dictionary<string, object?>? d, string key) =>
        d is not null && d.TryGetValue(key, out var v) && v is not null ? v.ToString() ?? "" : "";
}
