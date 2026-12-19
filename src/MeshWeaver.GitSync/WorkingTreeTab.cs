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
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.GitSync;

/// <summary>
/// The "Code workspace" settings tab — the GUI for the on-disk working tree
/// (<see cref="GitWorkingTreeService"/>). It checks out the Space's connected GitHub repo
/// (the <see cref="GitHubSyncConfig.RepositoryUrl"/> the GitHub-Sync tab configures), lists its
/// files, opens one in a Monaco editor, and commits + pushes the edit as the user. The same
/// per-user working tree is what the co-hosted AI CLIs operate on.
///
/// <para>Mirrors <see cref="GitHubSyncSettingsTab"/>: visible only inside a Space to users with
/// Update; form/selection state via <c>host.UpdateData</c> + data-bound sub-views; click actions
/// call the reactive service and Subscribe. The editor reuses the exact
/// <see cref="CodeEditorControl"/> data-binding pattern from <c>CodeLayoutAreas.Edit</c>.</para>
/// </summary>
public static class WorkingTreeTab
{
    /// <summary>The settings-menu item id for the Code-workspace tab.</summary>
    public const string TabId = "CodeWorkspace";

    private const string ResultId = "wtResult";
    private const string RefreshId = "wtRefresh";       // bumped after checkout/commit → re-queries status + file list
    private const string FilterId = "wtFilter";         // file-list filter text
    private const string SelectedFileId = "wtSelected"; // repo-relative path of the open file ("" = none)
    private const string EditorContentId = "wtContent"; // Monaco-bound editor value

    /// <summary>Registers the Code-workspace settings tab provider (shown on the Space root).</summary>
    public static MessageHubConfiguration AddWorkingTreeTab(this MessageHubConfiguration config)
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
            Label: "Code workspace",
            ContentBuilder: BuildContent,
            Group: "Integration",
            Icon: FluentIcons.Code(),
            GroupIcon: FluentIcons.Document(),
            Order: 260,
            RequiredPermission: Permission.None);

        // Same gate as GitHub Sync: visible inside a Space to users who may Update it.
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

    internal static string SpaceRootPath(string? path) =>
        string.IsNullOrEmpty(path) ? "" : path.Split('/', 2)[0];

    internal static UiControl BuildContent(LayoutAreaHost host, StackControl stack, MeshNode? node)
    {
        var sp = host.Hub.ServiceProvider;
        var workingTrees = sp.GetRequiredService<GitWorkingTreeService>();
        var sync = sp.GetRequiredService<GitHubSyncService>();
        var userId = sp.GetService<AccessService>()?.Context?.ObjectId ?? "";
        var spacePath = SpaceRootPath(node?.Path ?? "");

        if (string.IsNullOrEmpty(spacePath))
            return stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.workspace.onlyInSpace")));
        if (string.IsNullOrEmpty(userId))
            return stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.workspace.signIn")));

        // Seed the selection/refresh state once so the sub-views below have a stream to bind to.
        host.UpdateData(RefreshId, "0");
        host.UpdateData(FilterId, "");
        host.UpdateData(SelectedFileId, "");
        // 🚨 The Save button reads this id ONCE and returns the read to the click. An id that was
        // never written emits nothing, so that read would never complete and the button would stay
        // pending (Doc/GUI/ButtonPendingState; ClickReadIdIsSeededGuard). Opening a file overwrites it.
        host.UpdateData(EditorContentId, "");

        stack = stack.WithView(Controls.H2(host.Localize("ui.codeWorkspace")).WithStyle("margin:0 0 8px 0;"));
        stack = stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.workspace.intro")));

        // Everything depends on the Space's connected repo (RepositoryUrl + Branch) from the GitHub-Sync config.
        stack = stack.WithView((h, _) => sync.WatchConfig(spacePath)
            .Select(cfg => (UiControl?)BuildWorkspace(workingTrees, userId, GitSyncLine.Effective(host.Hub.ServiceProvider, cfg), host.ViewerLocale()))
            .StartWithInline((UiControl?)GitSyncViews.Hint(host.Localize("ui.gitSync.loadingRepoSettings"))));

        // Result/status line.
        stack = stack.WithView((h, _) => h.NoticeView(ResultId));

        return stack;
    }

    private static UiControl BuildWorkspace(GitWorkingTreeService wt, string userId, GitHubSyncConfig? cfg, string? locale)
    {
        var repoFullName = RepoFullName(cfg?.RepositoryUrl);
        if (repoFullName is null)
            return GitSyncViews.Hint(LocalizationCatalog.Get("ui.gitSync.workspace.connectFirst", locale));

        var repoSlug = RepoSlug(repoFullName);
        var branch = GitSyncLine.StoredBranchOf(cfg!);

        var stack = Controls.Stack.WithWidth("100%").WithStyle("gap:12px;");

        // Checkout / pull.
        stack = stack.WithView(Controls.Button(LocalizationCatalog.Get("ui.gitSync.workspace.checkOut", locale, repoFullName, branch))
            .WithAppearance(Appearance.Accent)
            .WithIconStart(FluentIcons.ArrowDownload())
            .WithClickAction(ctx =>
            {
                ctx.Host.UpdateData(ResultId, ActionNotice.Info(LocalizationCatalog.Get("ui.gitSync.workspace.checkingOut", ctx.Host.ViewerLocale(), repoFullName)));
                wt.Checkout(userId, repoFullName, branch).Subscribe(
                    tree =>
                    {
                        ctx.Host.UpdateData(ResultId, ActionNotice.Success(LocalizationCatalog.Get("ui.gitSync.workspace.checkedOut", ctx.Host.ViewerLocale(), repoFullName, tree.Branch)));
                        ctx.Host.UpdateData(RefreshId, Guid.NewGuid().ToString("N"));
                    },
                    ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(ex.Message)));
                return Task.CompletedTask;
            }));

        // Live status (branch + pending changes), re-queried on each refresh.
        stack = stack.WithView((h, _) => h.Stream.GetDataStream<string>(RefreshId)
            .SelectMany(_ => wt.Status(userId, repoSlug)
                .Select(s => (UiControl?)StatusView(s, h.ViewerLocale()))
                .Catch<UiControl?, Exception>(_ => Observable.Return((UiControl?)GitSyncViews.Hint(
                    LocalizationCatalog.Get("ui.gitSync.workspace.notCheckedOut", locale)))))
            .StartWithInline(GitSyncViews.Hint("…")));

        // File filter.
        stack = stack.WithView(new TextFieldControl(new JsonPointerReference(""))
            .WithPlaceholder(LocalizationCatalog.Get("ui.gitSync.workspace.filter", locale))
            .WithImmediate(true) with
        { DataContext = LayoutAreaReference.GetDataPointer(FilterId) });

        // File list (clickable) — re-queried on refresh, filtered live by the filter box.
        stack = stack.WithView((h, _) => h.Stream.GetDataStream<string>(RefreshId)
            .SelectMany(_ => wt.ListFiles(userId, repoSlug)
                .Catch<IReadOnlyList<string>, Exception>(_ => Observable.Return((IReadOnlyList<string>)Array.Empty<string>())))
            .CombineLatest(h.Stream.GetDataStream<string>(FilterId).StartWithInline(""), (files, filter) => (files, filter))
            .Select(x => (UiControl?)BuildFileList(wt, userId, repoSlug, x.files, x.filter, locale))
            .StartWithInline((UiControl?)GitSyncViews.Hint(LocalizationCatalog.Get("ui.gitSync.workspace.loadingFiles", locale))));

        // Editor pane for the selected file (re-renders when a different file is opened).
        stack = stack.WithView((h, _) => h.Stream.GetDataStream<string>(SelectedFileId)
            .Select(path => (UiControl?)(string.IsNullOrEmpty(path)
                ? GitSyncViews.Hint(LocalizationCatalog.Get("ui.gitSync.workspace.selectFile", locale))
                : BuildEditorPane(wt, userId, repoSlug, branch, path, locale)))
            .StartWithInline((UiControl?)GitSyncViews.Hint(LocalizationCatalog.Get("ui.gitSync.workspace.selectFile", locale))));

        return stack;
    }

    private static UiControl BuildFileList(
        GitWorkingTreeService wt, string userId, string repoSlug, IReadOnlyList<string> files, string? filter, string? locale)
    {
        const int cap = 200;
        var matched = string.IsNullOrWhiteSpace(filter)
            ? files
            : files.Where(f => f.Contains(filter!, StringComparison.OrdinalIgnoreCase)).ToArray();

        var list = Controls.Stack.WithWidth("100%")
            .WithStyle("max-height:240px;overflow:auto;gap:2px;border:1px solid var(--neutral-stroke-rest);border-radius:6px;padding:6px;");

        if (matched.Count == 0)
        {
            return list.WithView(GitSyncViews.Hint(files.Count == 0
                ? LocalizationCatalog.Get("ui.gitSync.workspace.noFiles", locale)
                : LocalizationCatalog.Get("ui.gitSync.workspace.noMatch", locale)));
        }

        foreach (var file in matched.Take(cap))
        {
            var path = file; // capture per-iteration for the click closure
            list = list.WithView(Controls.Button(path)
                .WithAppearance(Appearance.Stealth)
                .WithStyle("justify-content:flex-start;font-family:monospace;font-size:0.8rem;")
                .WithClickAction(ctx =>
                {
                    // Read the file, seed the editor content, THEN flip the selected path so the editor
                    // pane re-renders with the content already in place.
                    wt.ReadFile(userId, repoSlug, path).Subscribe(
                        content =>
                        {
                            ctx.Host.UpdateData(EditorContentId, content);
                            ctx.Host.UpdateData(SelectedFileId, path);
                        },
                        ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(ex.Message)));
                    return Task.CompletedTask;
                }));
        }

        if (matched.Count > cap)
            list = list.WithView(GitSyncViews.Hint(LocalizationCatalog.Get("ui.gitSync.workspace.moreFiles", locale, matched.Count - cap)));

        return list;
    }

    private static UiControl BuildEditorPane(
        GitWorkingTreeService wt, string userId, string repoSlug, string branch, string path, string? locale = null)
    {
        var stack = Controls.Stack.WithWidth("100%").WithStyle("gap:8px;");
        stack = stack.WithView(Controls.Subject(path));

        // Monaco editor bound to the editor-content data id (same pattern as CodeLayoutAreas.Edit).
        var editor = new CodeEditorControl()
            .WithLanguage(LanguageFor(path))
            .WithHeight("500px")
            .WithLineNumbers(true)
            .WithMinimap(false)
            .WithWordWrap(false) with
        {
            DataContext = LayoutAreaReference.GetDataPointer(EditorContentId),
            Value = new JsonPointerReference(""),
        };
        stack = stack.WithView(editor);

        stack = stack.WithView(Controls.Button(LocalizationCatalog.Get("ui.commitAndPush", locale))
            .WithAppearance(Appearance.Accent)
            .WithIconStart(FluentIcons.Save())
            .WithReactiveClickAction(ctx =>
            {
                return ctx.Host.Stream.GetDataStream<string>(EditorContentId).Take(1).Do(content =>
                {
                    ctx.Host.UpdateData(ResultId, ActionNotice.Info(LocalizationCatalog.Get("ui.gitSync.workspace.committing", ctx.Host.ViewerLocale(), path)));
                    wt.WriteFile(userId, repoSlug, path, content ?? "")
                        .SelectMany(_ => wt.CommitAndPush(userId, repoSlug, $"Edit {path} (via portal)", branch))
                        .Subscribe(
                            r =>
                            {
                                ctx.Host.UpdateData(ResultId, r.Ok
                                    ? ActionNotice.Success(LocalizationCatalog.Get("ui.gitSync.workspace.committed", ctx.Host.ViewerLocale(), path))
                                    : ActionNotice.Error(r.Message));
                                ctx.Host.UpdateData(RefreshId, Guid.NewGuid().ToString("N"));
                            },
                            ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(ex.Message)));
                }).Select(_ => System.Reactive.Unit.Default);
            }));

        return stack;
    }

    // ── small helpers ─────────────────────────────────────────────────────────

    /// <summary>The working tree's branch and, when it is dirty, its first pending changes as a grid.</summary>
    internal static UiControl StatusView(WorkingTreeStatus s, string? locale = null)
    {
        if (s.IsClean)
            return GitSyncViews.Hint(LocalizationCatalog.Get("gitSync.tree.clean", locale, s.Branch));
        return Controls.Stack.WithWidth("100%").WithVerticalGap(4)
            .WithView(Controls.Body(LocalizationCatalog.Get("gitSync.tree.pending", locale, s.Branch, s.Changes.Count)))
            .WithView(Controls.DataGrid(s.Changes.Take(20)
                    .Select(c => new PendingChangeRow(c.Status, c.Path)).ToArray())
                .WithColumn(new PropertyColumnControl<string> { Property = "status" }.WithTitle(LocalizationCatalog.Get("gitSync.changes.status", locale)))
                .WithColumn(new PropertyColumnControl<string> { Property = "path" }.WithTitle(LocalizationCatalog.Get("gitSync.changes.path", locale))));
    }

    /// <summary>One pending change in <see cref="StatusView"/>'s grid.</summary>
    public sealed record PendingChangeRow(string Status, string Path);

    /// <summary>Monaco language id from a file extension.</summary>
    internal static string LanguageFor(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".cs" => "csharp",
            ".ts" => "typescript",
            ".js" => "javascript",
            ".json" => "json",
            ".md" => "markdown",
            ".css" => "css",
            ".html" or ".cshtml" or ".razor" => "html",
            ".xml" or ".csproj" or ".props" or ".targets" or ".slnx" => "xml",
            ".yml" or ".yaml" => "yaml",
            ".sh" => "shell",
            ".sql" => "sql",
            ".py" => "python",
            _ => "plaintext",
        };
    }

    /// <summary>Parses an <c>owner/repo</c> full name from a GitHub repo URL.</summary>
    internal static string? RepoFullName(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var u = url.Trim();
        var idx = u.IndexOf("github.com/", StringComparison.OrdinalIgnoreCase);
        var rest = (idx >= 0 ? u[(idx + "github.com/".Length)..] : u).TrimEnd('/');
        if (rest.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) rest = rest[..^4];
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : null;
    }

    internal static string RepoSlug(string repoFullName)
    {
        var slash = repoFullName.LastIndexOf('/');
        return slash >= 0 ? repoFullName[(slash + 1)..] : repoFullName;
    }

}
