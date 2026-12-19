using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Application.Styles;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.GitSync;

/// <summary>
/// The "GitHub Sync" settings tab — the GUI for the whole feature. The feature acts on a
/// whole Space, so the tab appears on the Settings page of EVERY node within a Space (always
/// referring to the containing Space), not just on the Space root. It is hidden outside a Space
/// (user/Admin partitions, etc.) and for users who lack Update on the Space. Three sections:
/// <list type="number">
///   <item><b>Your GitHub account</b> — per-user OAuth Connect (device flow) / Disconnect.</item>
///   <item><b>Repository</b> — repo URL, branch (+ create-branch / create-repo toggles), subdirectory.</item>
///   <item><b>Sync</b> — "Sync now" (export), the stored synced commit, and an editable
///     commit field with "Re-import at this commit" (re-import the Space to that state).</item>
/// </list>
/// Shape: form data via <c>host.UpdateData</c> + bound controls,
/// click actions calling <see cref="GitHubSyncService"/>/<see cref="GitHubOAuthService"/>,
/// a live HTML status area, and a databound connect-state body.
/// </summary>
public static class GitHubSyncSettingsTab
{
    /// <summary>The settings-menu item id for the GitHub Sync tab.</summary>
    public const string TabId = "GitHubSync";

    private const string ResultId = "ghSyncResult";
    private const string CommitFormId = "ghReimportForm";
    private const string AddSourceFormId = "ghAddSourceForm";
    // Holds the path of the PR draft the user is currently editing (empty = none yet).
    private const string PrPathId = "ghPrPath";
    // Holds the path of the currently-running operation activity (empty = none). The progress
    // panel binds to it; Cancel flips RequestedStatus on it.
    private const string ActivityPathId = "ghActivityPath";

    /// <summary>Registers the GitHub Sync settings tab provider (shown on the Space root).</summary>
    public static MessageHubConfiguration AddGitHubSyncSettingsTab(this MessageHubConfiguration config)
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
            Label: "GitHub Sync",
            ContentBuilder: BuildContent,
            Group: "Integration",
            Icon: FluentIcons.Document(),
            GroupIcon: FluentIcons.Document(),
            Order: 250,
            // Visibility AND the permission check are gated on the CONTAINING SPACE below — not on
            // the current node. The feature rewrites/exports the whole Space, so the right gate is
            // Update on the Space (or platform admin), regardless of which node's Settings page
            // we're on.
            RequiredPermission: Permission.None);

        // GitHub Sync acts on the whole Space, so the tab appears on the Space ROOT's settings page
        // only (RestrictSettingsTabsToPartitionRoot, above) and refers to that Space. Spaces are top-level (a Space's
        // path IS its id — see SpaceNodeType), so the first segment of the current node's path is its
        // containing partition root. Gate on (that root is a Space) AND (the user may Update it).
        var spaceRoot = SpaceRootPath(host.Hub.Address.ToString());
        if (string.IsNullOrEmpty(spaceRoot))
            return Observable.Return(none);

        return host.Workspace.GetMeshNodeStream(spaceRoot)
            .Select(node => string.Equals(node?.NodeType, GitHubSyncService.SpaceNodeType, StringComparison.Ordinal))
            .CombineLatest(
                host.Hub.GetEffectivePermissions(spaceRoot),
                // Update on the Space OR platform admin. A GitSynced Space is system-owned — no
                // real principal holds Update there — and the deploy persona is a platform admin,
                // who is deliberately NOT a data superuser and may hold no per-space permission at
                // all (the same OR the sync trigger's authorization applies). Entitlement-only
                // readers keep the node menu's Check/Update; the setup surface stays hidden from
                // them — its config writes require what they don't hold.
                host.Hub.IsGlobalAdmin(),
                (isSpace, perms, isAdmin) => isSpace && (perms.HasFlag(Permission.Update) || isAdmin))
            .DistinctUntilChanged()
            .Select(show => show ? (IReadOnlyList<SettingsMenuItemDefinition>)new[] { tab } : none)
            .Catch<IReadOnlyList<SettingsMenuItemDefinition>, Exception>(_ => Observable.Return(none))
            .StartWithInline(none);
    }

    /// <summary>The partition root for a node path — its first segment. Spaces are top-level (their
    /// path IS their id), so the first segment of any node's path is its containing Space's path
    /// (when that partition is a Space). Empty for a null/empty path.</summary>
    private static string SpaceRootPath(string? path) =>
        string.IsNullOrEmpty(path) ? "" : path.Split('/', 2)[0];

    internal static UiControl BuildContent(LayoutAreaHost host, StackControl stack, MeshNode? node)
    {
        var sp = host.Hub.ServiceProvider;
        var sync = sp.GetRequiredService<GitHubSyncService>();
        var oauth = sp.GetRequiredService<GitHubOAuthService>();
        var creds = sp.GetRequiredService<GitHubCredentialService>();
        var prService = sp.GetRequiredService<PullRequestService>();
        var userId = sp.GetService<AccessService>()?.Context?.ObjectId ?? "";
        // The tab can render on ANY node within a Space (see GetTab); it always acts on the
        // CONTAINING Space. spacePath = the partition root (first path segment, where the _GitSync
        // config + all sync operations live); currentPath = the node whose Settings page we're on
        // (used only for the OAuth "return here" redirect so Connect brings the user back to this tab).
        var currentPath = node?.Path ?? "";
        var spacePath = SpaceRootPath(currentPath);

        if (string.IsNullOrEmpty(spacePath))
            return stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.tab.onlyInSpace")));

        stack = stack.WithView(Controls.H2(host.Localize("ui.githubSync")).WithStyle("margin: 0 0 8px 0;"));
        stack = stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.tab.intro")));

        // Surface the OAuth connect outcome. The callback redirects back here with
        // ?connect=github-ok | github-error&reason=... (the query rides on host.Reference.Id);
        // show the REAL reason instead of silently bouncing the user back not-connected.
        var connectBanner = ConnectBanner(host.Reference.Id?.ToString(), host.ViewerLocale());
        if (connectBanner is not null)
            stack = stack.WithView(connectBanner);

        // ── 1. Your GitHub account ────────────────────────────────────────────
        stack = stack.WithView(GitSyncViews.Section(host.Localize("ui.gitSync.tab.section.account")));
        if (string.IsNullOrEmpty(userId))
            stack = stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.tab.signInToConnect")));
        else
            // Live-bind to the user's credential stream so the state flips to "Connected" the instant
            // the OAuth callback's saved credential syncs in. (A one-shot read grabbed the synced
            // query's empty pre-sync snapshot and showed "Not connected" right after connecting.)
            stack = stack.WithView((h, _) => creds.GetStream(userId)
                .Select(c => (UiControl?)RenderConnect(creds, userId, currentPath, c, oauth.IsConfigured, locale: host.ViewerLocale()))
                .StartWithInline(GitSyncViews.Hint(host.Localize("ui.gitSync.tab.checkingConnection"))));

        // ── 2. Repository ─────────────────────────────────────────────────────
        // The GitHub settings ARE a mesh node ({space}/_GitSync, GitHubSyncConfig). Edit it through
        // the STANDARD node-content editor, which binds the GUI client DIRECTLY to the node stream
        // (IMeshNodeStreamCache) and writes edits back via stream.Update — NO /data replica, NO save
        // subscription, NO Save button. Ensure the node exists first (create-on-absent), then just
        // DECLARE the editor bound to its path; all value resolution + persistence happen GUI-side.
        stack = stack.WithView(GitSyncViews.Section(host.Localize("ui.gitSync.tab.section.repository")));
        // Robust create-on-absent: gate the editor's render on EnsureConfigNode so a Space that was
        // NEVER configured gets its {space}/_GitSync node auto-created (via the safe GetQuery+CreateNode
        // path) BEFORE the editor binds to it — the editor then binds to an existing node instead of
        // spinning on (or storm-breaking against) an absent path. Any creation failure surfaces inline.
        stack = stack.WithView((h, _) => sync.EnsureConfigNode(spacePath)
            .Select(_ => (UiControl?)MeshNodeContentEditorControl.ForType(
                GitHubSyncService.ConfigPath(spacePath), typeof(GitHubSyncConfig)))
            .Catch<UiControl?, Exception>(ex => Observable.Return((UiControl?)ActionNotice.Error(
                host.Localize("ui.gitSync.tab.initFailed", GitSyncRefusalException.Localize(ex, host.ViewerLocale()))).ToControl()))
            .StartWithInline(GitSyncViews.Hint(host.Localize("ui.gitSync.loadingRepoSettings"))));

        // Which hosting service the URL names (MeshWeaver#5248) — derived from the URL, live, so the
        // line follows an edit of the Repository URL above.
        stack = stack.WithView((h, _) => sync.WatchConfig(spacePath)
            .Select(cfg => (UiControl?)ProviderLine(h, cfg))
            .StartWithInline((UiControl?)Controls.Stack.WithWidth("100%")));

        // ── 3. Sync + re-import ───────────────────────────────────────────────
        // Every long-running GitHub op runs as an ACTIVITY (Doc/Architecture/ActivityControlPlane):
        // the click calls the unified hub extension, which creates an activity + returns its path;
        // we stash the path so the progress panel below binds to it (live Messages/Status + Cancel).
        // The button row is direction-aware: an import-only source offers no commit, an
        // export-only source no checkout (the service enforces the same rule server-side).
        stack = stack.WithView(GitSyncViews.Section(host.Localize("ui.gitSync.tab.section.sync")));
        stack = stack.WithView((h, _) => sync.WatchConfig(spacePath)
            .Select(cfg => (UiControl?)BuildSyncButtons(spacePath, userId, sourceId: null,
                cfg?.Direction ?? SyncDirection.Bidirectional, host.ViewerLocale()))
            .StartWithInline((UiControl?)Controls.Stack.WithWidth("100%")));

        // Live activity progress panel: binds to the running operation's activity node — its
        // Messages stream live, the terminal Status shows the outcome, and Cancel flips
        // RequestedStatus = Cancelled (Activity Control Plane). Empty until an op starts.
        stack = stack.WithView((h, _) => h.Stream.GetDataStream<string>(ActivityPathId)
            .Select(path => (UiControl?)BuildActivityPanel(path))
            .StartWithInline((UiControl?)Controls.Stack.WithWidth("100%")));

        // Last-synced status (live — re-renders after each sync via the authoritative cache stream).
        stack = stack.WithView((h, _) => sync.WatchConfig(spacePath)
            .Select(cfg => (UiControl?)GitSyncViews.Hint(LastSyncedText(cfg, h.ViewerLocale())))
            .StartWithInline(GitSyncViews.Hint("…")));

        // Editable commit + re-import. Prefill from the Space's saved config once it arrives (same
        // synced-query empty-first-emission caveat as the repo form).
        host.UpdateData(CommitFormId, new Dictionary<string, object?> { ["commit"] = "main" });
        // ReplaceDisposable (not the appending RegisterForDisposal) — BuildContent runs per render,
        // and a synthetic key like this is never reaped by the area teardown (issue #606).
        host.ReplaceDisposable("gh-commit-prefill", sync.WatchConfig(spacePath)
            .Where(c => c is not null)
            .Take(1)
            .Subscribe(cfg => host.UpdateData(CommitFormId, new Dictionary<string, object?>
            {
                ["commit"] = cfg!.LastSyncCommitSha ?? cfg.Branch ?? "main",
            })));
        stack = stack.WithView(BuildReimportForm(spacePath, userId, locale: host.ViewerLocale()));

        // ── 4. Additional sync sources ────────────────────────────────────────
        // The Repository above is the PRIMARY sync source ({space}/_GitSync). A Space can sync
        // with MORE repositories: each additional source is its own config node
        // ({space}/_GitSync/{sourceId}) with its own repo, branch and direction, edited through
        // the same standard node-content editor (bound directly to the node stream).
        stack = stack.WithView(GitSyncViews.Section(host.Localize("ui.gitSync.tab.section.additionalSources")));
        stack = stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.tab.additionalSourcesHint")));
        stack = stack.WithView((h, _) => sync.WatchConfigNodes(spacePath)
            .Select(nodes => (UiControl?)BuildAdditionalSources(h, sync, spacePath, userId, nodes))
            .StartWithInline((UiControl?)Controls.Stack.WithWidth("100%")));
        host.UpdateData(AddSourceFormId, new Dictionary<string, object?> { ["name"] = "" });
        stack = stack.WithView(BuildAddSourceForm(sync, spacePath, locale: host.ViewerLocale()));

        // ── 5. Pull request (AI-drafted → user edits the bound node → submit) ──
        stack = stack.WithView(GitSyncViews.Section(host.Localize("ui.gitSync.tab.section.pullRequest")));
        // The draft row stays a STATIC part of the tab, exactly as it rendered before Azure Repos
        // existed: the GitHub path's render shape is unchanged (MeshWeaver.Plugins' settings-tab suite
        // pins it). A hosting provider that does not offer pull requests (Azure Repos) is enforced
        // where it cannot be bypassed — PullRequestService refuses every pull-request operation on
        // such a source, in the viewer's language — and the live notice below tells its viewer so
        // before they click.
        foreach (var control in BuildDraftPullRequest(host, prService, spacePath))
            stack = stack.WithView(control);
        // 🚨 The refusal is caught INSIDE the per-config Select, as ProviderLine does (#8952): a
        // Catch on the stream completed it on an ambiguous URL, so a later config edit was never
        // observed until the tab was reopened.
        stack = stack.WithView((h, _) => sync.WatchConfig(spacePath)
            .Select(cfg => PullRequestOffer(sync.HostingProviders, cfg?.RepositoryUrl) switch
            {
                { Ambiguous: { } ambiguous } => (UiControl?)Controls.Markdown(ambiguous.Render(h.ViewerLocale())),
                { NotOffered: true } => (UiControl?)Controls.Markdown(h.Localize("ui.gitSync.pullRequestsNotOffered")),
                _ => (UiControl?)Controls.Stack.WithWidth("100%"),
            })
            .StartWithInline((UiControl?)Controls.Stack.WithWidth("100%")));

        // The PR editor + status, bound to the draft path the button stashes. Re-renders whenever
        // PrPathId changes (a new draft) — the node-content editor itself live-binds to the node
        // stream for Title/Body, and the status/link row binds to the same node's content.
        stack = stack.WithView((h, _) => h.Stream.GetDataStream<string>(PrPathId)
            .Select(prPath => (UiControl?)BuildPullRequestEditor(prService, spacePath, prPath, userId, locale: host.ViewerLocale()))
            .StartWithInline((UiControl?)Controls.Stack.WithWidth("100%")));

        // ── Result area ───────────────────────────────────────────────────────
        stack = stack.WithView((h, _) => h.NoticeView(ResultId));

        return stack;
    }

    /// <summary>The pull-request draft row (description + "Draft pull request" button), added as
    /// direct children of the tab's stack — the shape it has always had.</summary>
    private static IEnumerable<UiControl> BuildDraftPullRequest(LayoutAreaHost host, PullRequestService prService, string spacePath)
    {
        yield return GitSyncViews.Hint(host.Localize("ui.gitSync.tab.draftPrHint"));

        // "Draft pull request" — AI drafts title+body and creates a draft PR node, then we point
        // the editor at that node by stashing its path in the PrPathId data id.
        yield return Controls.Button(host.Localize("ui.draftPrWithAi"))
            .WithAppearance(Appearance.Accent)
            .WithClickAction(ctx =>
            {
                ctx.Host.UpdateData(ResultId, ActionNotice.Info(LocalizationCatalog.Get("ui.gitSync.tab.draftingPr", ctx.Host.ViewerLocale())));
                prService.CreateDraft(spacePath, headBranch: null, baseBranch: "main").Subscribe(
                    prNode =>
                    {
                        ctx.Host.UpdateData(PrPathId, prNode.Path);
                        ctx.Host.UpdateData(ResultId, ActionNotice.Success(LocalizationCatalog.Get("ui.gitSync.tab.draftCreated", ctx.Host.ViewerLocale())));
                    },
                    ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(GitSyncRefusalException.Localize(ex, ctx.Host.ViewerLocale()))));
                return Task.CompletedTask;
            });
    }

    // ── Connect (OAuth authorization-code / callback flow) ─────────────────────

    private static UiControl RenderConnect(
        GitHubCredentialService creds, string userId, string returnNodePath, GitHubCredential? cred, bool isConfigured, string? locale = null)
    {
        if (cred is { AccessToken.Length: > 0 } || cred is { GitHubLogin.Length: > 0 })
        {
            var connected = string.IsNullOrEmpty(cred!.GitHubLogin)
                ? LocalizationCatalog.Get("ui.gitSync.tab.connected", locale)
                : LocalizationCatalog.Get("ui.gitSync.tab.connectedAs", locale, cred.GitHubLogin);
            var body = Controls.Stack.WithOrientation(Orientation.Horizontal).WithStyle("gap:16px;align-items:center;");
            body = body.WithView(Controls.Badge(connected)
                .WithBackgroundColor("var(--success, #107c10)")
                .WithColor("var(--foreground-on-accent-rest, white)"));
            body = body.WithView(Controls.Spacer);
            body = body.WithView(Controls.Button(LocalizationCatalog.Get("ui.disconnect", locale))
                .WithAppearance(Appearance.Outline)
                .WithClickAction(ctx =>
                {
                    // The connect-state view live-binds to creds.GetStream(userId); deleting the
                    // credential re-emits null and the body flips to "Not connected" on its own.
                    creds.Delete(userId).Subscribe(
                        _ => { },
                        ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(GitSyncRefusalException.Localize(ex, ctx.Host.ViewerLocale()))));
                    return Task.CompletedTask;
                }));
            return body;
        }

        if (!isConfigured)
            return GitSyncViews.Note(LocalizationCatalog.Get("ui.gitSync.tab.oauthNotConfigured", locale));

        // The OAuth flow is a browser redirect to the server endpoint /connect/github, which posts
        // back to /connect/github/callback, stores the token, and returns here. This MUST be a full
        // browser navigation — a plain in-app link is intercepted by the Blazor router and resolved
        // as a mesh path ("page not found"). target="_top" opts the anchor out of Blazor's link
        // interception so the browser does a real navigation to the minimal-API endpoint (the same
        // intent as NavigateTo(forceLoad:true) used by the login button).
        var returnPath = $"/{returnNodePath}/Settings/{TabId}";
        var connectUrl = $"/connect/github?returnPath={Uri.EscapeDataString(returnPath)}";
        return Controls.MessageBar(
                LocalizationCatalog.Get("ui.gitSync.tab.notConnected", locale))
            .WithAction(Controls.Link(LocalizationCatalog.Get("ui.gitSync.tab.connectGitHub", locale), connectUrl).WithTarget("_top"));
    }

    // ── Provider (MeshWeaver#5248) ──

    /// <summary>
    /// Whether a source's hosting provider offers pull requests, for ONE config value: never throws,
    /// so the notice stream that maps every config through it survives an ambiguous URL (#8952).
    /// </summary>
    /// <param name="providers">The registered hosting providers.</param>
    /// <param name="repositoryUrl">The source's repository URL.</param>
    /// <returns><c>NotOffered</c> when the claiming provider refuses pull requests; <c>Ambiguous</c>
    /// carrying the refusal when two providers claim the URL.</returns>
    internal static (bool NotOffered, GitSyncRefusal? Ambiguous) PullRequestOffer(
        GitHostingProviders providers, string? repositoryUrl)
    {
        try
        {
            return (providers.Refuse(repositoryUrl, GitHostingOperation.PullRequest) is not null, null);
        }
        catch (GitSyncRefusalException ambiguous)
        {
            return (false, ambiguous.Refusal);
        }
    }

    /// <summary>
    /// One line naming the hosting service a source syncs with, derived from its repository URL
    /// (<see cref="GitHostingProviders.Classify"/>): a hosting provider's own description
    /// (<see cref="IGitHostingProvider.DisplayNameKey"/>), which says what it does not offer.
    /// Nothing when no URL is set yet; a URL two providers claim shows that refusal.
    /// </summary>
    internal static UiControl ProviderLine(LayoutAreaHost host, GitHubSyncConfig? config)
    {
        if (config?.RepositoryUrl is not { Length: > 0 } url)
            return Controls.Stack.WithWidth("100%");
        try
        {
            return Controls.Markdown(host.Localize(
                ProviderKey(host.Hub.ServiceProvider.GetRequiredService<GitHostingProviders>(), url)));
        }
        catch (GitSyncRefusalException ambiguous)
        {
            return Controls.Markdown(ambiguous.Refusal.Render(host.ViewerLocale()));
        }
    }

    /// <summary>The localization key of <see cref="ProviderLine"/> for a repository URL.</summary>
    internal static string ProviderKey(GitHostingProviders providers, string repositoryUrl)
        => providers.For(repositoryUrl) is { } provider
            ? provider.DisplayNameKey
            : providers.Classify(repositoryUrl) == GitRepositoryProvider.GitHub
                ? "ui.gitSync.provider.GitHub"
                : "ui.gitSync.provider.Git";

    // ── Sync buttons (direction-aware, shared by the primary + additional sources) ──

    /// <summary>
    /// Builds the sync action row for one source, offering only the operations the source's
    /// <see cref="SyncDirection"/> allows: commit for export-capable sources, checkout for
    /// import-capable ones (the service enforces the same rule — this just hides what would
    /// be rejected). All operations run as activities feeding the shared progress panel.
    /// </summary>
    private static UiControl BuildSyncButtons(string spacePath, string userId, string? sourceId, SyncDirection direction, string? locale)
    {
        // Settings = SETUP only. The one-click GitHub actions (Sync now / Update to latest / Check
        // branch) moved to the dedicated "GitHub" node-menu dropdown once a repository is configured
        // — direction-gated there the same way. Re-import at a specific commit + the pull-request
        // workflow (input-driven) stay in this tab below. See GitHubSyncMenuProvider / GitHubActionArea.
        _ = (spacePath, userId, sourceId, direction);
        return Controls.Markdown(LocalizationCatalog.Get("ui.gitSync.tab.syncActionsInMenu", locale));
    }

    // ── Additional sync sources (one config node per source under {space}/_GitSync/) ──

    /// <summary>
    /// Renders every ADDITIONAL sync source ({space}/_GitSync/{sourceId}) — the primary
    /// (path == {space}/_GitSync) is skipped, it has its own Repository section above. Each
    /// source shows the standard node-content editor (bound directly to its node stream) plus
    /// its direction-aware sync buttons and a Remove button.
    /// </summary>
    private static UiControl BuildAdditionalSources(
        LayoutAreaHost host, GitHubSyncService sync, string spacePath, string userId,
        IReadOnlyList<MeshNode> nodes)
    {
        var primaryPath = GitHubSyncService.ConfigPath(spacePath);
        var stack = Controls.Stack.WithWidth("100%").WithStyle("gap:16px;");
        var any = false;
        foreach (var node in nodes)
        {
            if (string.Equals(node.Path, primaryPath, StringComparison.OrdinalIgnoreCase))
                continue;
            any = true;
            var sourceId = node.Id;
            var config = node.ContentAs<GitHubSyncConfig>(host.Hub.JsonSerializerOptions);
            var source = Controls.Stack.WithWidth("100%")
                .WithStyle("padding:12px;background:var(--neutral-layer-2);border-radius:8px;gap:8px;");
            source = source.WithView(Controls.Subject(node.Name ?? sourceId));
            source = source.WithView(
                MeshNodeContentEditorControl.ForType(node.Path, typeof(GitHubSyncConfig)));
            source = source.WithView(ProviderLine(host, config));
            source = source.WithView(BuildSyncButtons(
                spacePath, userId, sourceId, config?.Direction ?? SyncDirection.Bidirectional, host.ViewerLocale()));
            source = source.WithView(Controls.Button(host.Localize("ui.removeSource"))
                .WithAppearance(Appearance.Outline)
                .WithClickAction(ctx =>
                {
                    // The source list live-binds to WatchConfigNodes; the delete re-emits
                    // and the removed source disappears on its own.
                    sync.RemoveSyncSource(spacePath, sourceId).Subscribe(
                        _ => { },
                        ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(GitSyncRefusalException.Localize(ex, ctx.Host.ViewerLocale()))));
                    return Task.CompletedTask;
                }));
            stack = stack.WithView(source);
        }
        if (!any)
            stack = stack.WithView(GitSyncViews.Hint(host.Localize("ui.gitSync.tab.noAdditionalSources")));
        return stack;
    }

    private static UiControl BuildAddSourceForm(GitHubSyncService sync, string spacePath, string? locale = null)
    {
        var row = Controls.Stack.WithOrientation(Orientation.Horizontal).WithStyle("gap:8px;align-items:flex-end;");
        row = row.WithView(new TextFieldControl(new JsonPointerReference("name"))
        {
            Label = LocalizationCatalog.Get("ui.gitSync.tab.newSourceName", locale),
            Placeholder = LocalizationCatalog.Get("ui.gitSync.tab.newSourcePlaceholder", locale),
            DataContext = LayoutAreaReference.GetDataPointer(AddSourceFormId),
        }.WithWidth("320px"));
        row = row.WithView(Controls.Button(LocalizationCatalog.Get("ui.addSyncSource", locale))
            .WithAppearance(Appearance.Outline)
            .WithReactiveClickAction(ctx =>
            {
                return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(AddSourceFormId).Take(1).Do(d =>
                {
                    var name = Str(d, "name");
                    if (string.IsNullOrEmpty(name))
                    {
                        ctx.Host.UpdateData(ResultId, ActionNotice.Error(LocalizationCatalog.Get("ui.gitSync.tab.enterSourceName", ctx.Host.ViewerLocale())));
                        return;
                    }
                    sync.AddSyncSource(spacePath, name).Subscribe(
                        node => ctx.Host.UpdateData(ResultId,
                            ActionNotice.Success(LocalizationCatalog.Get("ui.gitSync.tab.sourceAdded", ctx.Host.ViewerLocale(), name))),
                        ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(GitSyncRefusalException.Localize(ex, ctx.Host.ViewerLocale()))));
                }).Select(_ => System.Reactive.Unit.Default);
            }));
        return row;
    }

    // ── Re-import form (transient action input — a commit/branch to import to, not node content) ──

    private static UiControl BuildReimportForm(string spacePath, string userId, string? locale = null)
    {
        var row = Controls.Stack.WithOrientation(Orientation.Horizontal).WithStyle("gap:8px;align-items:flex-end;");
        row = row.WithView(new TextFieldControl(new JsonPointerReference("commit"))
        {
            Label = LocalizationCatalog.Get("ui.gitSync.tab.commitToImport", locale),
            Placeholder = LocalizationCatalog.Get("ui.gitSync.tab.commitPlaceholder", locale),
            DataContext = LayoutAreaReference.GetDataPointer(CommitFormId),
        }.WithWidth("320px"));
        row = row.WithView(Controls.Button(LocalizationCatalog.Get("ui.reimportAtCommit", locale))
            .WithAppearance(Appearance.Outline)
            .WithReactiveClickAction(ctx =>
            {
                return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(CommitFormId).Take(1).Do(d =>
                {
                    var commit = Str(d, "commit");
                    if (string.IsNullOrEmpty(commit))
                    {
                        ctx.Host.UpdateData(ResultId, ActionNotice.Error(LocalizationCatalog.Get("ui.gitSync.tab.enterCommit", ctx.Host.ViewerLocale())));
                        return;
                    }
                    // Runs as an activity (progress + cancel via the panel above).
                    ctx.Host.Hub.ReimportFromGitHub(spacePath, commit, userId,
                            onActivityCreated: path => ctx.Host.UpdateData(ActivityPathId, path))
                        .Subscribe(_ => { }, ex => ctx.Host.UpdateData(ResultId, ActionNotice.Error(GitSyncRefusalException.Localize(ex, ctx.Host.ViewerLocale()))));
                }).Select(_ => System.Reactive.Unit.Default);
            }));
        return row;
    }

    // ── Activity progress panel (binds to the running operation's activity node) ──

    /// <summary>
    /// Builds the live progress panel for the running operation at <paramref name="activityPath"/>.
    /// A TEMPLATE (Doc/GUI/DataBinding → "Templates first, data later"): it embeds the activity
    /// node's OWN <see cref="ActivityLayoutAreas.ProgressArea"/> — the platform's progress view,
    /// rendered by the activity's hub: its <see cref="MeshWeaver.Data.LogMessage"/> lines in the
    /// viewer's language, the terminal <see cref="MeshWeaver.Data.ActivityStatus"/>, and the Cancel
    /// button that flips <c>RequestedStatus = Cancelled</c> (Activity Control Plane) while it runs.
    /// Nothing is read here; the slot shows a skeleton until the activity's first frame arrives.
    /// Empty until an op starts.
    /// </summary>
    internal static UiControl BuildActivityPanel(string? activityPath)
    {
        var stack = Controls.Stack.WithWidth("100%");
        if (string.IsNullOrEmpty(activityPath))
            return stack;

        return stack.WithView(new LayoutAreaControl(
                new Address(activityPath),
                new LayoutAreaReference(ActivityLayoutAreas.ProgressArea))
            .WithSpinnerType(SpinnerType.Skeleton)
            .WithStyle("padding: 8px 12px; background: var(--neutral-layer-2); border-radius: 6px; min-height: 48px;"));
    }

    // ── Pull-request editor (the draft node IS the binding anchor) ──────────────

    /// <summary>
    /// Builds the PR editor for the draft at <paramref name="prPath"/>: the standard
    /// node-content editor (Title/Body, bound DIRECTLY to the node stream — no /data replica,
    /// no save subscription), a Submit button that opens the PR on GitHub and writes back ONLY the
    /// immutable handle (number + url), a "Check status on GitHub" button that asks GitHub LIVE
    /// (status is never stored — never replicated), and a link row bound to the node's handle.
    /// Empty until a draft is created.
    /// </summary>
    internal static UiControl BuildPullRequestEditor(
        PullRequestService prService, string spacePath, string? prPath, string userId, string? locale = null,
        string activityPathId = ActivityPathId, string resultId = ResultId)
    {
        var stack = Controls.Stack.WithWidth("100%").WithStyle("gap:12px;");
        if (string.IsNullOrEmpty(prPath))
            return stack;

        // Title + Body editable fields, bound directly to the PR node stream.
        stack = stack.WithView(
            MeshNodeContentEditorControl.ForType(prPath, typeof(GitHubPullRequest)));

        // Action row: Submit (open on GitHub) + Check status (asks GitHub live).
        var actions = Controls.Stack.WithOrientation(Orientation.Horizontal).WithStyle("gap:8px;align-items:center;");
        actions = actions.WithView(Controls.Button(LocalizationCatalog.Get("ui.submitPr", locale))
            .WithAppearance(Appearance.Accent)
            .WithClickAction(ctx =>
            {
                // Runs as an activity (progress + cancel shown in the Sync section's activity panel).
                ctx.Host.Hub.OpenPullRequestOnGitHub(spacePath, prPath, userId,
                        onActivityCreated: path => ctx.Host.UpdateData(activityPathId, path))
                    .Subscribe(_ => { }, ex => ctx.Host.UpdateData(resultId, ActionNotice.Error(GitSyncRefusalException.Localize(ex, ctx.Host.ViewerLocale()))));
                return Task.CompletedTask;
            }));
        // Status is GitHub-owned: we ASK GitHub live, never store/replicate it.
        actions = actions.WithView(Controls.Button(LocalizationCatalog.Get("ui.checkStatusGitHub", locale))
            .WithAppearance(Appearance.Outline)
            .WithClickAction(ctx =>
            {
                ctx.Host.UpdateData(resultId, ActionNotice.Info(LocalizationCatalog.Get("ui.gitSync.tab.askingPrStatus", ctx.Host.ViewerLocale())));
                prService.AskStatus(spacePath, prPath, userId).Subscribe(
                    info => ctx.Host.UpdateData(resultId, ActionNotice.Success(LocalizationCatalog.Get("ui.gitSync.tab.prStatus", ctx.Host.ViewerLocale(), info.Status))),
                    ex => ctx.Host.UpdateData(resultId, ActionNotice.Error(GitSyncRefusalException.Localize(ex, ctx.Host.ViewerLocale()))));
                return Task.CompletedTask;
            }));
        stack = stack.WithView(actions);

        // Link row, bound to the PR node's immutable handle (number + url). The status is NOT shown
        // from a stored field — use "Check status on GitHub" to read it live.
        stack = stack.WithView((h, _) => prService.WatchPullRequest(prPath)
            .Select(pr => (UiControl?)PullRequestLink(pr, locale))
            .StartWithInline((UiControl?)Controls.Stack.WithWidth("100%")));
        return stack;
    }

    private static UiControl PullRequestLink(GitHubPullRequest? pr, string? locale)
    {
        if (pr is null) return Controls.Stack.WithWidth("100%");
        if (pr.Number is { } n && pr.Url is { Length: > 0 } url)
            return Controls.Stack.WithOrientation(Orientation.Horizontal).WithStyle("gap:6px;align-items:baseline;flex-wrap:wrap;")
                .WithView(Controls.Body(LocalizationCatalog.Get("ui.gitSync.tab.section.pullRequest", locale)))
                .WithView(Controls.Link($"#{n} ↗", url).WithOpenInNewTab())
                .WithView(Controls.Body(LocalizationCatalog.Get("ui.gitSync.tab.prOpened", locale)));
        return GitSyncViews.Hint(LocalizationCatalog.Get("ui.gitSync.tab.prDraftNotOpened", locale));
    }

    // ── small helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// 🚨 <b>The recency line reads the RECENCY field, never the conflict horizon</b> (issue #3581).
    /// It used to print <c>LastSyncedAt</c> beside <c>LastSyncCommitSha</c> as if the two named one
    /// event. They do not: the horizon is deliberately held back by a no-op update, by an import
    /// that preserved server-newer nodes, and by one that landed nothing (#675 / #677 / #2229
    /// item C), while the commit advances on the first of those. So a partition syncing every day
    /// rendered a contradiction — measured 2026-09-07, <c>Edu/_GitSync</c> showed a July (memex) or
    /// August (memex-cloud) date beside a sha from that morning — and a reader's only recourse was
    /// to compare node timestamps against pair tags in a container registry.
    ///
    /// <para>What is shown now: WHEN a sync last ran, WHAT it concluded, and WHICH commit the mesh
    /// has reached — three facts, labelled as three facts. A source whose last sync predates the
    /// recency field carries no <c>LastSyncAttemptAt</c>, so it renders the commit alone rather than
    /// inventing a date for it.</para>
    /// </summary>
    internal static string LastSyncedText(GitHubSyncConfig? cfg, string? locale)
    {
        if (cfg is null || (cfg.LastSyncCommitSha is not { Length: > 0 } && cfg.LastSyncAttemptAt is null))
            return LocalizationCatalog.Get("ui.gitSync.neverSynced", locale);

        var parts = new[]
        {
            cfg.LastSyncAttemptAt is { } at
                ? LocalizationCatalog.GetNamed("ui.gitSync.lastRun", locale,
                    new Dictionary<string, object> { ["when"] = at.UtcDateTime })
                : null,
            cfg.LastSyncOutcome is { Length: > 0 } outcome
                // An unrecognised outcome falls back to the WIRE literal rather than to a blank, so
                // a new one reads as itself until it is translated.
                ? LocalizationCatalog.GetNamed(
                    "ui.gitSync.outcome." + outcome, locale, args: null, fallback: outcome)
                : null,
            cfg.LastSyncCommitSha is { Length: > 0 } sha
                ? LocalizationCatalog.Get("ui.gitSync.atCommit", locale) + " " + sha
                : null,
            // 🚨 #3945 — a SETTLED source stops attempting, so without this line its recency stamp
            // simply freezes and the reader has no way to tell "the webhook stopped arriving" from
            // "the webhook arrives and is deliberately skipped". Rendered only in the settled state,
            // which is exactly when the frozen dates need explaining. 🚨 #4499 — asked through the
            // triggers' own predicate, so a source whose settings were edited since that verdict
            // (and will therefore be re-attempted) is not labelled settled.
            GitHubSyncService.HasFinalVerdictAt(cfg, cfg.LastAttemptedCommitSha)
                ? LocalizationCatalog.Get("ui.gitSync.settled", locale)
                : null,
            // 🚨 #3845 hole 4 — the NodeTypes whose sources are HELD for their bundle. Rendered
            // beside the commit, because the two belong together: the Space is at that commit
            // EXCEPT for these types, and a reader shown only the commit would conclude the
            // partition is whole. Named, not counted alone: "which type is behind" is the question
            // an operator actually has.
            cfg.BundleHeldNodeTypes is { IsEmpty: false } bundleHeld
                ? LocalizationCatalog.GetNamed("ui.gitSync.bundleHeld", locale,
                    new Dictionary<string, object>
                    {
                        ["count"] = bundleHeld.Count,
                        ["paths"] = string.Join(", ", bundleHeld.Select(h => h.Path)),
                    })
                : null,
            // Policy module-sync-per-manifest-hash — per MODULE: which modules were declined (a
            // declared platform floor above the running one), and which were unchanged by their
            // manifest hash. A declined module never held its siblings, so it is named, not the Space.
            cfg.ModuleOutcomes?.Where(m => m.Outcome == ModuleSyncOutcomeKind.Declined && !m.FloorUnverified).ToList()
                is { Count: > 0 } declinedModules
                ? LocalizationCatalog.GetNamed("ui.gitSync.modulesDeclined", locale,
                    new Dictionary<string, object>
                    {
                        ["count"] = declinedModules.Count,
                        ["running"] = PrebuiltAdoptionPolicy.RunningPlatformVersion ?? "?",
                        ["modules"] = string.Join(", ", declinedModules.Select(m => $"{m.Module} (≥ {m.Floor})")),
                    })
                : null,
            // A module held because its floor is not stamped for these sources declares NO newer
            // platform, so it is never listed as "≥ floor" — it waits for the stamp or the roll.
            cfg.ModuleOutcomes?.Where(m => m.FloorUnverified).ToList()
                is { Count: > 0 } unverifiedFloorModules
                ? LocalizationCatalog.GetNamed("ui.gitSync.modulesFloorUnverified", locale,
                    new Dictionary<string, object>
                    {
                        ["count"] = unverifiedFloorModules.Count,
                        ["running"] = PrebuiltAdoptionPolicy.RunningPlatformVersion ?? "?",
                        ["available"] = unverifiedFloorModules[0].AvailablePlatform ?? "?",
                        ["modules"] = string.Join(", ", unverifiedFloorModules.Select(m => m.Module)),
                    })
                : null,
            cfg.ModuleOutcomes?.Where(m => m.Outcome == ModuleSyncOutcomeKind.Unchanged).ToList()
                is { Count: > 0 } unchangedModules
                ? LocalizationCatalog.GetNamed("ui.gitSync.modulesUnchanged", locale,
                    new Dictionary<string, object>
                    {
                        ["count"] = unchangedModules.Count,
                        ["modules"] = string.Join(", ", unchangedModules.Select(m => m.Module)),
                    })
                : null,
        };
        return string.Join(" — ", parts.Where(x => x is not null));
    }

    private static string? Str(Dictionary<string, object?> d, string key)
    {
        var v = d.GetValueOrDefault(key);
        var s = v is JsonElement je && je.ValueKind == JsonValueKind.String ? je.GetString() : v?.ToString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    /// <summary>Renders a banner for the OAuth connect outcome carried on the area id's query
    /// (<c>?connect=github-ok|github-error&amp;reason=...</c>), or null when there's no connect result.</summary>
    private static UiControl? ConnectBanner(string? referenceId, string? locale)
    {
        if (string.IsNullOrEmpty(referenceId) || !referenceId.Contains('?')) return null;
        var query = System.Web.HttpUtility.ParseQueryString(referenceId[(referenceId.IndexOf('?') + 1)..]);
        return query["connect"] switch
        {
            "github-ok" => ActionNotice.Success(LocalizationCatalog.Get("ui.gitSync.tab.connectOk", locale)).ToControl(),
            "github-error" => ActionNotice.Error(string.IsNullOrEmpty(query["reason"])
                ? LocalizationCatalog.Get("ui.gitSync.tab.connectFailed", locale)
                : LocalizationCatalog.Get("ui.gitSync.tab.connectFailedReason", locale, query["reason"])).ToControl(),
            _ => null,
        };
    }

    private static string Short(string sha) => string.IsNullOrEmpty(sha) ? "" : sha[..Math.Min(8, sha.Length)];

}
