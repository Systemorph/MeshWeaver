using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Application.Styles;
using MeshWeaver.Data;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Graph.Security;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataGrid;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Platform-admin surface for deciding what each registered <see cref="MeshWeaverInstance"/> may
/// pull from this registry — the authorization half of instance registration.
///
/// <para>🚨 Global-admin only, and the grants it writes live in the <b>Admin</b> partition
/// (<c>Admin/_PluginGrant/{instanceId}</c>), out of the instance owner's reach. Registration is
/// self-service precisely because granting is not: if an owner could write their own grant, the
/// registry would be back to serving its private sources to whoever asked.</para>
///
/// <para>A grant names a <b>source</b> and either one <b>package</b> or all of them
/// (<c>Plugins/*</c> vs <c>Reinsurance/UWDeepfield</c>). The source comes from a fixed list — the
/// registry's configured sources — and the package is checked against the live catalog before the
/// grant is written, because a typo'd name would otherwise be stored happily and silently authorize
/// nothing.</para>
/// </summary>
public static class InstanceGrantAdminSettingsTab
{
    /// <summary>Settings menu id.</summary>
    public const string TabId = "InstanceGrants";

    private const string FormDataId = "instanceGrantForm";
    private const string SourceOptionsDataId = "instanceGrantSourceOptions";
    private const string ResultDataId = "instanceGrantResult";
    private const string ListDataId = "instanceGrantList";
    private const string MintFormDataId = "registrationKeyMintForm";
    private const string MintResultDataId = "registrationKeyMintResult";
    private const string KeyListDataId = "registrationKeyList";
    private const string TierOptionsDataId = "registrationKeyTierOptions";
    private const string PlanFormDataId = "instancePlanForm";
    private const string PlanOptionsDataId = "instancePlanOptions";
    private const string PlanResultDataId = "instancePlanResult";

    /// <summary>Registers the instance-grants settings tab provider (global admins only).</summary>
    public static MessageHubConfiguration AddInstanceGrantAdminSettingsTab(
        this MessageHubConfiguration config)
        => config.AddSettingsMenuItems(new SettingsMenuItemProvider(Contribute)).RelocateSettingsTabsToAdminApp(TabId);

    /// <summary>
    /// Contributes the tab, but only once <c>IsGlobalAdmin</c> confirms POSITIVELY. Same shape as
    /// the other Administration tabs: start with nothing so the menu renders immediately, add the
    /// entry when the check comes back true, and on timeout/error stay hidden — a gate that fails
    /// open would be worse than a missing menu item.
    /// </summary>
    public static IObservable<IReadOnlyList<SettingsMenuItemDefinition>> Contribute(
        LayoutAreaHost host, RenderingContext ctx)
    {
        var tab = new SettingsMenuItemDefinition(
            Id: TabId,
            Label: "Instance grants",
            ContentBuilder: BuildContent,
            Group: AdminAppNodeType.CommercialGroup,
            Icon: FluentIcons.Shield(),
            GroupIcon: FluentIcons.Money(),
            Order: AdminAppNodeType.CommercialOrder + 10,
            Keywords: ["instance", "grant", "plugin", "registry", "entitlement", "authorize"])
        { LabelKey = "instanceGrants.title", GroupKey = AdminAppNodeType.CommercialGroupKey };

        // The Admin app is the tab's home (/Admin/Settings/InstanceGrants), for confirmed platform
        // admins only; everywhere else — a person's own settings page included — it contributes nothing.
        return AdminAppNodeType.AdminOnlyTab(host, tab);
    }

    internal static UiControl BuildContent(LayoutAreaHost host, StackControl stack, MeshNode? node)
    {
        stack = stack
            .WithView(Controls.Title(host.Localize("instanceGrants.title"), 2))
            .WithView(Controls.Markdown(host.Localize("instanceGrants.intro")));

        var sources = SourceNames(host);
        host.UpdateData(SourceOptionsDataId,
            sources.Select(s => new Option<string>(s, s)).ToArray());
        host.UpdateData(FormDataId, new Dictionary<string, object?>
        {
            ["instanceId"] = "",
            ["source"] = sources.FirstOrDefault() ?? "",
            ["packageId"] = PluginGrantEntry.AllPackages,
            ["tier"] = "",
        });

        stack = stack.WithView(GrantForm(host));

        stack = stack.WithView(host.Stream
            .GetDataStream<string>(ResultDataId)
            .StartWithInline("")
            .Select(md => string.IsNullOrEmpty(md) ? (UiControl)Controls.Stack : Controls.Markdown(md)));

        stack = stack.WithView(GrantList(host));

        stack = stack.WithView(PlanSection(host));

        return stack.WithView(RegistrationKeySection(host));
    }

    /// <summary>
    /// The instance's PLAN — the licence every fetch is decided against (#2804). One field on the
    /// instance record, set here by a global admin; the options are the registry's own ladder,
    /// never free text, so an unknown plan cannot be stored as one that licenses nothing.
    /// </summary>
    private static UiControl PlanSection(LayoutAreaHost host)
    {
        host.UpdateData(PlanFormDataId, new Dictionary<string, object?>
        {
            ["instanceId"] = "",
            ["plan"] = PlanTierRanks.BaselinePlan,
        });
        host.UpdateData(PlanOptionsDataId,
            new[] { new Option<string>(PlanTierRanks.BaselinePlan, PlanTierRanks.BaselinePlan) });
        host.Hub.ServiceProvider.GetService<PlanTierLadder>()?.Read().Take(1)
            .Subscribe(ranks => host.UpdateData(PlanOptionsDataId,
                (ranks.Ids.Count == 0 ? [PlanTierRanks.BaselinePlan] : ranks.Ids)
                    .Select(id => new Option<string>(id, id)).ToArray()));

        var dataContext = LayoutAreaReference.GetDataPointer(PlanFormDataId);
        var row = Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithStyle("gap: 12px; align-items: flex-end; flex-wrap: wrap;")
            .WithView(new TextFieldControl(new JsonPointerReference("instanceId"))
            {
                Label = host.Localize("instanceGrants.field.instance"),
                DataContext = dataContext,
            }.WithWidth("200px"))
            .WithView(new SelectControl(
                new JsonPointerReference("plan"),
                new JsonPointerReference(LayoutAreaReference.GetDataPointer(PlanOptionsDataId)))
            {
                Label = host.Localize("instancePlan.field.plan"),
                DataContext = dataContext,
            }.WithWidth("180px"))
            .WithView(Controls.Button(host.Localize("instancePlan.promote"))
                .WithAppearance(Appearance.Accent)
                .WithReactiveClickAction(ctx =>
                {
                    return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(PlanFormDataId)
                        .Take(1)
                        .Do(data => Promote(ctx.Host, host, data))
                        .Select(_ => System.Reactive.Unit.Default);
                }));

        return Controls.Stack
            .WithView(Controls.Title(host.Localize("instancePlan.heading"), 3))
            .WithView(Controls.Markdown(host.Localize("instancePlan.hint")))
            .WithView(row)
            .WithView(host.Stream
                .GetDataStream<string>(PlanResultDataId)
                .StartWithInline("")
                .Select(md => string.IsNullOrEmpty(md) ? (UiControl)Controls.Stack : Controls.Markdown(md)))
            .WithStyle("padding: 16px; background: var(--neutral-layer-2); border-radius: 8px; "
                       + "gap: 12px; margin-bottom: 24px;");
    }

    private static void Promote(LayoutAreaHost target, LayoutAreaHost host, Dictionary<string, object?>? data)
    {
        var instanceId = data?.GetValueOrDefault("instanceId")?.ToString()?.Trim() ?? "";
        var plan = PlanTierRanks.Canonical(data?.GetValueOrDefault("plan")?.ToString());
        if (instanceId.Length == 0 || plan.Length == 0)
        {
            target.UpdateData(PlanResultDataId, host.Localize("instanceGrants.error.incomplete"));
            return;
        }

        var service = host.Hub.ServiceProvider.GetRequiredService<InstancePlanService>();
        var ladder = host.Hub.ServiceProvider.GetService<PlanTierLadder>();
        // The baseline is always a legal answer — it is what an instance with no plan already
        // reads as — every other id must be one the registry's ladder ranks (fail closed).
        var known = plan == PlanTierRanks.BaselinePlan
            ? Observable.Return(true)
            : ladder?.Read().Take(1).Select(ranks => ranks.RankOf(plan) is not null)
              ?? Observable.Return(false);

        target.UpdateData(PlanResultDataId, host.Localize("instanceGrants.applying"));

        known
            .SelectMany(ok => ok
                ? service.FindInstancePath(instanceId)
                : Observable.Throw<string?>(new ArgumentException(host.Localize("instanceGrants.error.unknownTier"))))
            .SelectMany(path => path is null
                ? Observable.Throw<MeshNode>(new ArgumentException(host.Localize("instancePlan.error.unknownInstance")))
                : service.SetPlan(path, plan))
            .Subscribe(
                _ => target.UpdateData(PlanResultDataId,
                    $"{host.Localize("instancePlan.promoted")} **{instanceId}** → `{plan}`"),
                ex => target.UpdateData(PlanResultDataId,
                    $"{host.Localize("instanceGrants.error.failed")} {ex.Message}"));
    }

    /// <summary>
    /// Registration bootstrap keys (<c>mwr_…</c>) — what a NEW deployment presents on first startup
    /// to auto-register itself (<c>POST /api/instances/register</c>). Minted here so provisioning a
    /// new environment needs no per-instance token copying; instances registered with a key are
    /// owned by the admin who minted it, and revoking the key stops further registrations without
    /// touching the instances it already created.
    /// </summary>
    private static UiControl RegistrationKeySection(LayoutAreaHost host)
    {
        host.UpdateData(MintFormDataId, new Dictionary<string, object?>
        {
            ["description"] = "",
            ["expiresDays"] = "",
            ["maxUsages"] = "",
            ["keyId"] = "",
            ["tier"] = "",
        });
        // The plan a key enrols its instances into is a SELECT over the registry's own ladder
        // (Admin/Tiers/*), never free text: a plan the ladder does not know licenses nothing, so a
        // typo would mint a key whose every registration installs nothing. "No plan" stays first —
        // the DefaultGrants-only key every registration before plans existed is.
        var none = new Option<string>("", host.Localize("registrationKeys.tier.none"));
        host.UpdateData(TierOptionsDataId, new[] { none });
        host.Hub.ServiceProvider.GetService<PlanTierLadder>()?.Read()
            .Take(1)
            .Subscribe(ranks => host.UpdateData(TierOptionsDataId,
                new[] { none }.Concat(ranks.Ids.Select(id => new Option<string>(id, id))).ToArray()));

        return Controls.Stack
            .WithView(Controls.Title(host.Localize("registrationKeys.heading"), 3))
            .WithView(Controls.Markdown(host.Localize("registrationKeys.hint")))
            .WithView(MintForm(host))
            .WithView(host.Stream
                .GetDataStream<string>(MintResultDataId)
                .StartWithInline("")
                .Select(md => string.IsNullOrEmpty(md) ? (UiControl)Controls.Stack : Controls.Markdown(md)))
            .WithView(KeyList(host))
            .WithStyle("margin-top: 24px; gap: 8px;");
    }

    private static UiControl MintForm(LayoutAreaHost host)
    {
        var dataContext = LayoutAreaReference.GetDataPointer(MintFormDataId);

        return Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithStyle("gap: 12px; align-items: flex-end; flex-wrap: wrap;")
            .WithView(new TextFieldControl(new JsonPointerReference("description"))
            {
                Label = host.Localize("registrationKeys.field.description"),
                DataContext = dataContext,
            }.WithWidth("260px"))
            .WithView(new TextFieldControl(new JsonPointerReference("expiresDays"))
            {
                Label = host.Localize("registrationKeys.field.expiresDays"),
                Placeholder = "∞",
                DataContext = dataContext,
            }.WithWidth("110px"))
            // A usage limit makes the key a COUPON — "1" registers exactly one deployment on the
            // key's plan and is then spent (RegistrationKey.MaxUsages). Empty = unlimited.
            .WithView(new TextFieldControl(new JsonPointerReference("maxUsages"))
            {
                Label = host.Localize("registrationKeys.field.maxUsages"),
                Placeholder = "∞",
                DataContext = dataContext,
            }.WithWidth("110px"))
            .WithView(new SelectControl(
                new JsonPointerReference("tier"),
                new JsonPointerReference(LayoutAreaReference.GetDataPointer(TierOptionsDataId)))
            {
                Label = host.Localize("registrationKeys.field.tier"),
                DataContext = dataContext,
            }.WithWidth("220px"))
            .WithView(Controls.Button(host.Localize("registrationKeys.mint"))
                .WithAppearance(Appearance.Accent)
                .WithReactiveClickAction(ctx =>
                {
                    return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(MintFormDataId)
                        .Take(1)
                        .Do(data => Mint(ctx.Host, host, data))
                        .Select(_ => System.Reactive.Unit.Default);
                }))
            .WithView(new TextFieldControl(new JsonPointerReference("keyId"))
            {
                Label = host.Localize("registrationKeys.field.keyId"),
                DataContext = dataContext,
            }.WithWidth("160px"))
            .WithView(Controls.Button(host.Localize("registrationKeys.revoke"))
                .WithAppearance(Appearance.Outline)
                .WithReactiveClickAction(ctx =>
                {
                    return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(MintFormDataId)
                        .Take(1)
                        .Do(data => Revoke(ctx.Host, host, data, revoked: true))
                        .Select(_ => System.Reactive.Unit.Default);
                }))
            .WithView(Controls.Button(host.Localize("registrationKeys.restore"))
                .WithAppearance(Appearance.Outline)
                .WithReactiveClickAction(ctx =>
                {
                    return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(MintFormDataId)
                        .Take(1)
                        .Do(data => Revoke(ctx.Host, host, data, revoked: false))
                        .Select(_ => System.Reactive.Unit.Default);
                }));
    }

    private static void Mint(
        LayoutAreaHost target, LayoutAreaHost host, Dictionary<string, object?>? data)
    {
        var accessService = host.Hub.ServiceProvider.GetService<AccessService>();
        var context = accessService?.Context ?? accessService?.CircuitContext;
        if (context?.ObjectId is not { Length: > 0 } userId)
        {
            target.UpdateData(MintResultDataId, host.Localize("registrationKeys.error.failed"));
            return;
        }

        DateTimeOffset? expiresAt = null;
        var daysText = data?.GetValueOrDefault("expiresDays")?.ToString()?.Trim();
        if (!string.IsNullOrEmpty(daysText))
        {
            if (!int.TryParse(daysText, out var days) || days <= 0)
            {
                target.UpdateData(MintResultDataId, host.Localize("registrationKeys.error.expiry"));
                return;
            }
            expiresAt = DateTimeOffset.UtcNow.AddDays(days);
        }

        int? maxUsages = null;
        var usesText = data?.GetValueOrDefault("maxUsages")?.ToString()?.Trim();
        if (!string.IsNullOrEmpty(usesText))
        {
            if (!int.TryParse(usesText, out var uses) || uses <= 0)
            {
                target.UpdateData(MintResultDataId, host.Localize("registrationKeys.error.maxUsages"));
                return;
            }
            maxUsages = uses;
        }

        var tier = data?.GetValueOrDefault("tier")?.ToString()?.Trim() ?? "";
        var service = host.Hub.ServiceProvider.GetRequiredService<RegistrationKeyService>();
        service.Mint(
                userId, context.Name ?? "", context.Email ?? "",
                data?.GetValueOrDefault("description")?.ToString()?.Trim() ?? "", expiresAt, tier, maxUsages)
            .Subscribe(
                result => target.UpdateData(MintResultDataId,
                    $"{host.Localize("registrationKeys.minted")}\n\n```\n{result.RawKey}\n```\n\n"
                    + host.Localize("registrationKeys.keyShownOnce")
                    + (result.Key.Tier is { } plan
                        ? $"\n\n{host.Localize("registrationKeys.mintedPlan")} **{plan}**"
                        : "")),
                ex => target.UpdateData(MintResultDataId,
                    $"{host.Localize("registrationKeys.error.failed")} {ex.Message}"));
    }

    private static void Revoke(
        LayoutAreaHost target, LayoutAreaHost host, Dictionary<string, object?>? data, bool revoked)
    {
        var keyId = data?.GetValueOrDefault("keyId")?.ToString()?.Trim() ?? "";
        var accessService = host.Hub.ServiceProvider.GetService<AccessService>();
        var context = accessService?.Context ?? accessService?.CircuitContext;
        if (keyId.Length == 0 || context?.ObjectId is not { Length: > 0 } userId)
        {
            target.UpdateData(MintResultDataId, host.Localize("registrationKeys.error.keyId"));
            return;
        }

        // The key node lives in the MINTER's partition, so revocation runs under the viewing
        // admin's own identity and applies to keys they minted — platform admin is not a data
        // superuser (AccessControl.md), and another admin's key is theirs to revoke.
        var service = host.Hub.ServiceProvider.GetRequiredService<RegistrationKeyService>();
        service.SetRevoked($"{userId}/{RegistrationKeyService.KeyNamespace}/{keyId}", revoked)
            .Subscribe(
                _ => target.UpdateData(MintResultDataId,
                    $"{host.Localize(revoked ? "registrationKeys.revoked" : "registrationKeys.restored")} `{keyId}`"),
                ex => target.UpdateData(MintResultDataId,
                    $"{host.Localize("registrationKeys.error.failed")} {ex.Message}"));
    }

    /// <summary>
    /// The registration-key list — a TEMPLATE (Doc/GUI/DataBinding → "Templates first, data
    /// later"): the grid is declared at once and fed by <see cref="KeyRowsFeed"/>.
    /// </summary>
    private static UiControl KeyList(LayoutAreaHost host)
        => KeyRowsFeed(host)
            .BindGrid(KeyListDataId, host.Localize("registrationKeys.none"),
                message => $"{host.Localize("registrationKeys.error.failed")} {message}")
            .WithColumn(new PropertyColumnControl<string>
            { Property = nameof(KeyRow.KeyId).ToCamelCase() }
                .WithTitle(host.Localize("registrationKeys.column.id")))
            .WithColumn(new PropertyColumnControl<string>
            { Property = nameof(KeyRow.Description).ToCamelCase() }
                .WithTitle(host.Localize("registrationKeys.column.description")))
            .WithColumn(new PropertyColumnControl<string>
            { Property = nameof(KeyRow.Path).ToCamelCase() }
                .WithTitle(host.Localize("registrationKeys.column.owner")));

    /// <summary>The feed half of the key list: every registration key as a row, live. Builds no
    /// control.</summary>
    internal static IObservable<IReadOnlyList<KeyRow>> KeyRowsFeed(LayoutAreaHost host)
        => host.Hub.ServiceProvider.GetRequiredService<IMeshService>()
            .Query(new MeshQueryRequest
            {
                // Keys live under their owners; the admin view lists them all (#3202 — fan-out
                // is opt-in, so the mesh-wide read says so).
                Query = MeshWideQuery.OfType(MeshWeaverInstanceNodeType.RegistrationKeyNodeType),
            })
            .Select(results => (IReadOnlyList<KeyRow>)results
                // The node type covers keys AND their routing-index rows; the index rows live
                // under the top-level instance-credential namespace and are not keys.
                .Where(r => !r.Path.StartsWith(
                    MeshWeaverInstanceNodeType.IndexNamespace + "/", StringComparison.Ordinal))
                .Select(r => new KeyRow(r.Id ?? r.Path.Split('/').Last(), r.Name ?? "", r.Path))
                .OrderBy(r => r.KeyId, StringComparer.Ordinal)
                .ToList());

    /// <summary>Plain row record bound into the registration-key <see cref="DataGridControl"/>.</summary>
    internal record KeyRow(string KeyId, string Description, string Path);

    /// <summary>The registry's configured source names — the only values a grant's Source may take.</summary>
    private static IReadOnlyList<string> SourceNames(LayoutAreaHost host)
    {
        var config = host.Hub.ServiceProvider.GetRequiredService<IConfiguration>();
        var names = config.GetSection("PluginCatalog:Sources").GetChildren()
            .Select(s => s["Name"])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList();
        return names;
    }

    private static UiControl GrantForm(LayoutAreaHost host)
    {
        var dataContext = LayoutAreaReference.GetDataPointer(FormDataId);
        var sources = SourceNames(host);

        var row = Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithStyle("gap: 12px; align-items: flex-end; flex-wrap: wrap;");

        row = row
            .WithView(new TextFieldControl(new JsonPointerReference("instanceId"))
            {
                Label = host.Localize("instanceGrants.field.instance"),
                DataContext = dataContext,
            }.WithWidth("200px"))
            // Source is a SELECT over the configured sources, not free text: an unknown source name
            // is unmatchable, so it would store cleanly and grant nothing. Options travel through
            // their own data id, the way EditorExtensions builds every list control.
            .WithView(new SelectControl(
                new JsonPointerReference("source"),
                new JsonPointerReference(LayoutAreaReference.GetDataPointer(SourceOptionsDataId)))
            {
                Label = host.Localize("instanceGrants.field.source"),
                DataContext = dataContext,
            }.WithWidth("180px"))
            .WithView(new TextFieldControl(new JsonPointerReference("packageId"))
            {
                Label = host.Localize("instanceGrants.field.package"),
                Placeholder = PluginGrantEntry.AllPackages,
                DataContext = dataContext,
            }.WithWidth("220px"))
            // The PLAN the entry is scoped to — optional; Apply refuses an id the registry's own
            // ladder does not know, so a typo cannot be stored as a plan that licenses nothing.
            .WithView(new TextFieldControl(new JsonPointerReference("tier"))
            {
                Label = host.Localize("instanceGrants.field.tier"),
                Placeholder = "*",
                DataContext = dataContext,
            }.WithWidth("130px"))
            .WithView(Controls.Button(host.Localize("instanceGrants.grant"))
                .WithAppearance(Appearance.Accent)
                .WithReactiveClickAction(ctx =>
                {
                    return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(FormDataId)
                        .Take(1)
                        .Do(data => Apply(ctx.Host, host, data, revoke: false))
                        .Select(_ => System.Reactive.Unit.Default);
                }))
            .WithView(Controls.Button(host.Localize("instanceGrants.revoke"))
                .WithAppearance(Appearance.Outline)
                .WithReactiveClickAction(ctx =>
                {
                    return ctx.Host.Stream.GetDataStream<Dictionary<string, object?>>(FormDataId)
                        .Take(1)
                        .Do(data => Apply(ctx.Host, host, data, revoke: true))
                        .Select(_ => System.Reactive.Unit.Default);
                }));

        return Controls.Stack
            .WithView(Controls.Title(host.Localize("instanceGrants.formHeading"), 3))
            .WithView(Controls.Markdown(host.Localize("instanceGrants.formHint")))
            .WithView(Controls.Markdown(host.Localize("instanceGrants.tierHint")))
            .WithView(row)
            .WithStyle("padding: 16px; background: var(--neutral-layer-2); border-radius: 8px; "
                       + "gap: 12px; margin-bottom: 24px;");
    }

    private static void Apply(
        LayoutAreaHost target, LayoutAreaHost host, Dictionary<string, object?>? data, bool revoke)
    {
        var instanceId = data?.GetValueOrDefault("instanceId")?.ToString()?.Trim() ?? "";
        var source = data?.GetValueOrDefault("source")?.ToString()?.Trim() ?? "";
        var packageId = data?.GetValueOrDefault("packageId")?.ToString()?.Trim() is { Length: > 0 } p
            ? p
            : PluginGrantEntry.AllPackages;

        if (string.IsNullOrEmpty(instanceId) || string.IsNullOrEmpty(source))
        {
            target.UpdateData(ResultDataId, host.Localize("instanceGrants.error.incomplete"));
            return;
        }
        if (!SourceNames(host).Contains(source, StringComparer.OrdinalIgnoreCase))
        {
            target.UpdateData(ResultDataId, host.Localize("instanceGrants.error.unknownSource"));
            return;
        }
        var tier = PlanTierRanks.Canonical(data?.GetValueOrDefault("tier")?.ToString());
        if (tier == PluginGrantEntry.AllPackages)
            tier = "";   // the placeholder, typed literally: every tier

        var entry = new PluginGrantEntry
        {
            Source = source, PackageId = packageId, Tier = tier.Length > 0 ? tier : null,
        };
        var accessService = host.Hub.ServiceProvider.GetService<AccessService>();
        var adminId = accessService?.Context?.ObjectId ?? "";

        target.UpdateData(ResultDataId, host.Localize("instanceGrants.applying"));

        // A plan is validated against the registry's OWN ladder before anything is written — an
        // unknown plan would store cleanly and license nothing (PlanTierRanks fails closed), the
        // same silent shape an unknown source has. Revoking never needs the check: the pair is
        // what is removed.
        var ladder = host.Hub.ServiceProvider.GetService<PlanTierLadder>();
        var planKnown = entry.IsPlanScoped && !revoke && ladder is not null
            ? ladder.Read().Take(1).Select(ranks => ranks.RankOf(entry.Tier) is not null)
            : Observable.Return(!entry.IsPlanScoped || revoke);

        planKnown
            .SelectMany(known => known
                ? WriteGrant(host.Hub, instanceId, entry, revoke, adminId)
                : Observable.Throw<GrantWriteOutcome>(new ArgumentException(
                    host.Localize("instanceGrants.error.unknownTier"))))
            .Subscribe(
                outcome => target.UpdateData(ResultDataId, GrantResultMessage(host, outcome, entry, instanceId)),
                ex => target.UpdateData(ResultDataId,
                    $"{host.Localize("instanceGrants.error.failed")} {ex.Message}"));
    }

    /// <summary>
    /// What a Grant or Withdraw did: the entry was written, and — for a Grant — whether an
    /// installation with that ID has registered. <see cref="Registered"/> is <c>null</c> for a
    /// withdrawal (nothing to confirm) and when the registration lookup could not answer
    /// (<see cref="LookupError"/> says why).
    /// </summary>
    public sealed record GrantWriteOutcome(bool Revoked, bool? Registered, string? LookupError = null);

    /// <summary>
    /// Writes (or withdraws) one grant entry at <c>Admin/_PluginGrant/{instanceId}</c> and, for a
    /// grant, asks the plan setter's own lookup (<see cref="InstancePlanService.FindInstancePath"/>)
    /// whether an installation with that ID has registered (#9424).
    ///
    /// <para>🚨 The entry is written either way: registration merges into an existing grant node
    /// (<c>SeedDefaultGrants</c>), so a grant staged before the installation registers applies the
    /// moment it does. What must not happen is the surface answering a bare "Granted" for an ID no
    /// installation carries — that reads as "the installation now has it" when nothing received it.
    /// The lookup runs as System, exactly as the plan setter's does; this widens no read.</para>
    /// </summary>
    public static IObservable<GrantWriteOutcome> WriteGrant(
        IMessageHub hub, string instanceId, PluginGrantEntry entry, bool revoke, string adminId)
    {
        var path = MeshWeaverInstanceNodeType.GrantPath(instanceId);
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();

        // 🚨 Read-then-CreateOrUpdate, NOT stream.Update. An instance's FIRST grant has no node yet,
        // and Update on a path that does not exist aborts with "no initial state arrived for … within
        // 30s" — so the very first grant for every instance failed (observed live 2026-08-06 while
        // rolling this out). CreateOrUpdateNode covers both create and update in one call.
        //
        // The prior read is a one-shot by exact path — never a query, which is eventually consistent
        // and would happily drop an entry another admin just added.
        var written = hub.GetMeshNode(path, TimeSpan.FromSeconds(10)).Take(1)
            .SelectMany(existing =>
            {
                var grant = existing?.ContentAs<PluginGrant>(hub.JsonSerializerOptions)
                            ?? new PluginGrant { InstanceId = instanceId };
                // Drop any identical entry first, so Grant is idempotent and Revoke is a removal.
                var entries = grant.Entries
                    .Where(e => !(string.Equals(e.Source, entry.Source, StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(e.PackageId, entry.PackageId, StringComparison.Ordinal)))
                    .ToList();
                if (!revoke)
                    entries.Add(entry);

                var node = new MeshNode(instanceId, MeshWeaverInstanceNodeType.GrantNamespace)
                {
                    Name = $"Plugin grant: {instanceId}",
                    NodeType = MeshWeaverInstanceNodeType.GrantNodeType,
                    State = MeshNodeState.Active,
                    Content = grant with
                    {
                        InstanceId = instanceId,
                        Entries = entries,
                        GrantedByUserId = adminId,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                };
                return meshService.CreateOrUpdateNode(node);
            });

        if (revoke)
            return written.Select(_ => new GrantWriteOutcome(Revoked: true, Registered: null));

        var plans = hub.ServiceProvider.GetRequiredService<InstancePlanService>();
        return written.SelectMany(_ => plans.FindInstancePath(instanceId)
            .Select(found => new GrantWriteOutcome(Revoked: false, Registered: found is not null))
            // The grant is stored; a lookup that cannot answer must not turn that into a failure,
            // and must not be read as "registered" either — it is said as what it is.
            .Catch<GrantWriteOutcome, Exception>(ex => Observable.Return(
                new GrantWriteOutcome(Revoked: false, Registered: null, LookupError: ex.Message))));
    }

    /// <summary>The result line the Grant surface shows for <paramref name="outcome"/> (#9424).</summary>
    internal static string GrantResultMessage(
        LayoutAreaHost host, GrantWriteOutcome outcome, PluginGrantEntry entry, string instanceId) =>
        GrantResultMessage(key => host.Localize(key), outcome, entry, instanceId);

    /// <summary>The result line for <paramref name="outcome"/>, over any string lookup — the seam
    /// the pin tests without a layout host.</summary>
    public static string GrantResultMessage(
        Func<string, string> localize, GrantWriteOutcome outcome, PluginGrantEntry entry, string instanceId)
    {
        if (outcome.Revoked)
            return $"{localize("instanceGrants.revoked")} `{entry}` → **{instanceId}**";
        return outcome.Registered switch
        {
            true => $"{localize("instanceGrants.granted")} `{entry}` → **{instanceId}**",
            false => $"{localize("instanceGrants.notRegistered")} `{entry}` → **{instanceId}**",
            null => $"{localize("instanceGrants.registrationUnknown")} {outcome.LookupError} "
                    + $"`{entry}` → **{instanceId}**",
        };
    }

    /// <summary>
    /// The registered-instance list — a TEMPLATE: the grid is declared at once and fed by
    /// <see cref="GrantRowsFeed"/>.
    /// </summary>
    private static UiControl GrantList(LayoutAreaHost host)
    {
        // The viewer's zone is resolved ONCE, on the render turn: the feed below hops pools, where the
        // ambient access context reads silently UTC (AGENTS.md — render a stored timestamp in the
        // viewer's zone).
        var zoneId = host.Hub.ServiceProvider.GetService<AccessService>().ViewerZoneId();
        // The viewer's WORDING is resolved once here too: the feed below re-projects on a timer, where
        // no viewer context is ambient, so the three sentences are captured as formats on the render
        // turn and only formatted later.
        var wording = new LastSeenStrings(
            host.Localize("instanceGrants.lastSeen.never"),
            host.Localize("instanceGrants.lastSeen.online", "{0}", "{1}"),
            host.Localize("instanceGrants.lastSeen.offline", "{0}", "{1}"));
        return Controls.Stack
            .WithView(Controls.Title(host.Localize("instanceGrants.registered"), 3))
            .WithView(GrantRowsFeed(host.Hub, zoneId, wording)
                .BindGrid(ListDataId, host.Localize("instanceGrants.noInstances"),
                    message => $"{host.Localize("instanceGrants.error.failed")} {message}")
                .WithColumn(new PropertyColumnControl<string>
                { Property = nameof(GrantRow.InstanceId).ToCamelCase() }
                    .WithTitle(host.Localize("instanceGrants.column.instance")))
                .WithColumn(new PropertyColumnControl<string>
                { Property = nameof(GrantRow.DisplayName).ToCamelCase() }
                    .WithTitle(host.Localize("instanceGrants.column.name")))
                .WithColumn(new PropertyColumnControl<string>
                { Property = nameof(GrantRow.Plan).ToCamelCase() }
                    .WithTitle(host.Localize("instanceGrants.column.plan")))
                .WithColumn(new PropertyColumnControl<string>
                { Property = nameof(GrantRow.Version).ToCamelCase() }
                    .WithTitle(host.Localize("instanceGrants.column.version")))
                .WithColumn(new PropertyColumnControl<string>
                { Property = nameof(GrantRow.LastOnline).ToCamelCase() }
                    .WithTitle(host.Localize("instanceGrants.column.lastOnline")))
                .WithColumn(new PropertyColumnControl<string>
                { Property = nameof(GrantRow.Path).ToCamelCase() }
                    .WithTitle(host.Localize("instanceGrants.column.owner"))));
    }

    /// <summary>The feed half of the instance list: every registered instance as a row, live, most
    /// recently seen first (Doc/Architecture/InstanceTelemetry). Builds no control.</summary>
    /// <param name="hub">The rendering host's hub - the only part of the host the feed reads, so a test drives this very method.</param>
    /// <param name="zoneId">The viewer's IANA zone, resolved on the render turn; <c>null</c> renders UTC.</param>
    /// <param name="wording">The viewer's three last-seen sentences, resolved on the render turn.</param>
    internal static IObservable<IReadOnlyList<GrantRow>> GrantRowsFeed(IMessageHub hub, string? zoneId, LastSeenStrings wording)
    {
        var options = hub.JsonSerializerOptions;
        var instances = hub.ServiceProvider.GetRequiredService<IMeshService>()
            .Query<MeshNode>(new MeshQueryRequest
            {
                // Instances live under whichever user registered them (#3202 — see above).
                Query = MeshWideQuery.OfType(MeshWeaverInstanceNodeType.NodeType),
            })
            // The query emits DELTAS after its first frame, never whole snapshots; the grid is the
            // accumulated set — the same Reset / Removed / upsert fold the coupon list uses.
            .Scan(ImmutableDictionary<string, MeshNode>.Empty, CouponAdminSettingsTab.Accumulate)
            // Let the chunked first snapshot settle instead of re-emitting per chunk.
            .Throttle(TimeSpan.FromMilliseconds(300));
        // "12 min ago" and the one-day offline boundary are functions of the CLOCK as much as of the
        // data: re-project every minute, so an instance that fell silent crosses the boundary on an
        // open page without waiting for another query emission.
        return instances
            .CombineLatest(Observable.Timer(TimeSpan.Zero, TimeSpan.FromMinutes(1)), (map, _) => map)
            .Select(map => Rows(map.Values, options, DateTimeOffset.UtcNow, zoneId, wording));
    }

    /// <summary>
    /// The rows of the instance list from the instance nodes — the routing-index rows (which share
    /// the node type and live under the top-level credential namespace) dropped, the record read in
    /// whatever shape it arrives, sorted most recently seen first, then never-seen by id.
    /// </summary>
    internal static IReadOnlyList<GrantRow> Rows(
        IEnumerable<MeshNode> nodes, System.Text.Json.JsonSerializerOptions options, DateTimeOffset now, string? zoneId,
        LastSeenStrings wording)
        => nodes
            .Where(node => !node.Path.StartsWith(MeshWeaverInstanceNodeType.IndexNamespace + "/", StringComparison.Ordinal))
            .Select(node =>
            {
                var instance = node.ContentAs<MeshWeaverInstance>(options);
                var reading = LastSeenWording.Describe(instance?.LastSeenAt, now, zoneId);
                var lastOnline = reading.Kind switch
                {
                    LastSeenWording.Online => string.Format(System.Globalization.CultureInfo.InvariantCulture, wording.OnlineFormat, reading.When, reading.Age),
                    LastSeenWording.Offline => string.Format(System.Globalization.CultureInfo.InvariantCulture, wording.OfflineFormat, reading.When, reading.Age),
                    _ => wording.Never,
                };
                return (Row: new GrantRow(
                    node.Id ?? node.Path.Split('/').Last(),
                    node.Name ?? "",
                    node.Path,
                    instance?.Plan is { Length: > 0 } plan ? plan : PlanTierRanks.BaselinePlan,
                    instance?.LastSeenVersion ?? "",
                    lastOnline), LastSeen: instance?.LastSeenAt);
            })
            .OrderByDescending(entry => entry.LastSeen ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.Row.InstanceId, StringComparer.Ordinal)
            .Select(entry => entry.Row)
            .ToList();

    /// <summary>The viewer's last-seen sentences, resolved once on the render turn — a localized
    /// <c>never</c>, and two <c>string.Format</c> templates taking the instant and the age.</summary>
    internal sealed record LastSeenStrings(string Never, string OnlineFormat, string OfflineFormat);

    /// <summary>Plain row record bound into the instance <see cref="DataGridControl"/>.</summary>
    /// <param name="InstanceId">The logical App ID.</param>
    /// <param name="DisplayName">The registrant's name for it.</param>
    /// <param name="Path">The record's node path — the owner's partition.</param>
    /// <param name="Plan">The instance's plan; the baseline when the record carries none.</param>
    /// <param name="Version">The platform version it last reported, empty when none.</param>
    /// <param name="LastOnline">The localized last-seen sentence (<see cref="LastSeenWording"/>).</param>
    internal record GrantRow(string InstanceId, string DisplayName, string Path, string Plan, string Version, string LastOnline);
}
