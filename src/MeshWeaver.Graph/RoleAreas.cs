using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataGrid;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;

namespace MeshWeaver.Graph;

/// <summary>
/// The role pages (Doc/Architecture/RoleChecks): a <c>Role</c> node's page says what the role is and what it may do,
/// and who holds it; every node's settings carry a <b>Roles</b> tab listing who holds roles on that scope; a user's
/// <b>Roles</b> area lists which roles they hold where. Every list is the live <c>GetRoleHolders</c> /
/// <c>GetHoldersOfRole</c> / <c>GetRolesOf</c> answer — the same fold as <c>HoldsRole</c> — bound to a
/// <see cref="DataGridControl"/>, and shown only where the viewer may manage access.
/// </summary>
public static class RoleAreas
{
    /// <summary>The Role node's page.</summary>
    public const string RolePageArea = "Role";

    /// <summary>A user's roles, by scope.</summary>
    public const string UserRolesArea = "Roles";

    /// <summary>The area a usage source publishes for one role id (<see cref="Role.UsagesFrom"/>).</summary>
    public const string UsagesArea = "RoleUsages";

    private const string RowsId = "roleRows";
    private const string NoticeId = "roleNotice";

    /// <summary>
    /// The page of a <c>Role</c> node: name and description, its permissions and whether it is inherited, WHAT IT MAY
    /// DO (the <see cref="UsagesArea"/> of each <see cref="Role.UsagesFrom"/> source, generated from their definitions),
    /// and WHO HOLDS IT (shown only on scopes the viewer may manage access on).
    /// </summary>
    public static IObservable<UiControl?> RolePage(LayoutAreaHost host, RenderingContext _)
    {
        // Template first, data later (policy: no data baked into controls): the page's texts and grid rows are DATA,
        // fed from the node and the holders lookup; the controls only point at them.
        var headId = $"{RowsId}_rolehead";
        var rowsId = $"{RowsId}_roleholders";
        var noRole = host.Localize("roles.noRole");
        var mayDo = host.Localize("roles.mayDo");
        var noUsages = host.Localize("roles.noUsages");
        var inheritable = host.Localize("roles.inheritable");
        var permissions = host.Localize("roles.permissions", "{0}", "{1}");
        var notInheritable = host.Localize("roles.notInheritable");
        var viewer = ViewerOf(host);
        var roles = RoleAreaFeeds.RoleOfNode(host);
        host.RegisterForDisposal(roles.Subscribe(
            role => host.UpdateData(headId, role is null ? noRole : RoleText(role, permissions, mayDo, noUsages, inheritable, notInheritable)),
            _ => host.UpdateData(headId, noRole)));
        host.RegisterForDisposal(roles
            .Select(role => role is null ? Observable.Return(ImmutableList<RoleHolding>.Empty) : host.Hub.GetHoldersOfRole(role.Id, viewer))
            .Switch()
            .Subscribe(rows => host.UpdateData(rowsId, rows.ToArray()),
                _ => host.UpdateData(rowsId, Array.Empty<RoleHolding>())));
        return Observable.Return<UiControl?>(Controls.Stack.WithWidth("100%")
            .WithView(Controls.Markdown(new JsonPointerReference(LayoutAreaReference.GetDataPointer(headId))), "Head")
            .WithView(Controls.Markdown("## " + host.Localize("roles.whoHolds") + "\n\n" + host.Localize("roles.whoHoldsHint")), "WhoHead")
            .WithView(HoldingsGrid(host, rowsId, withRole: false), "Holders"));
    }

    /// <summary>The role page's text: name, description, permissions, and what it may do — each declared usage source's
    /// <see cref="UsagesArea"/> embedded with the role id. Pure: every text arrives localized.</summary>
    private static string RoleText(Role role, string permissions, string mayDo, string noUsages, string inheritable, string notInheritable)
    {
        var text = $"# {role.DisplayName ?? role.Id}\n\n{role.Description}\n\n"
                   + string.Format(System.Globalization.CultureInfo.InvariantCulture, permissions, role.Permissions, role.IsInheritable ? inheritable : notInheritable)
                   + $"\n\n## {mayDo}\n\n";
        return role.UsagesFrom.Length == 0
            ? text + noUsages
            : text + string.Join("\n\n", role.UsagesFrom.Select(source => $"@@(\"/{source.TrimStart('/')}/area/{UsagesArea}/{role.Id}\")"));
    }

    /// <summary>The settings tab of any node: who holds roles on this scope (assigned here or above, via groups too).</summary>
    public static UiControl ScopeRolesTab(LayoutAreaHost host, StackControl stack, MeshNode? node)
    {
        var scope = host.Hub.Address.ToString();
        var rowsId = $"{RowsId}_{scope.Replace('/', '_')}";
        var noticeId = $"{NoticeId}_{scope.Replace('/', '_')}";
        var hidden = host.Localize("roles.hidden");
        var none = host.Localize("roles.none");
        host.RegisterForDisposal(host.Hub.GetRoleHolders(scope, ViewerOf(host), roleId: null)
            .Subscribe(view =>
            {
                host.UpdateData(rowsId, view.Rows.ToArray());
                host.UpdateData(noticeId, !view.Visible ? hidden : view.Rows.IsEmpty ? none : "");
            }, _ =>
            {
                host.UpdateData(rowsId, Array.Empty<RoleHolding>());
                host.UpdateData(noticeId, hidden);
            }));
        return stack
            .WithView(Controls.H2(host.Localize("settings.roles")).WithStyle("margin: 0 0 16px 0;"))
            .WithView(Controls.Markdown(host.Localize("roles.scopeIntro")))
            .WithView(Controls.Markdown(new JsonPointerReference(LayoutAreaReference.GetDataPointer(noticeId))))
            .WithView(HoldingsGrid(host, rowsId, withRole: true));
    }

    /// <summary>A user's roles: which roles they are assigned where, and whether they hold each there.</summary>
    public static IObservable<UiControl?> UserRoles(LayoutAreaHost host, RenderingContext _)
    {
        var userId = host.Hub.Address.ToString();
        var rowsId = $"{RowsId}_user";
        host.RegisterForDisposal(host.Hub.GetRolesOf(userId, ViewerOf(host))
            .Subscribe(rows => host.UpdateData(rowsId, rows.ToArray()),
                _ => host.UpdateData(rowsId, Array.Empty<RoleHolding>())));
        return Observable.Return<UiControl?>(Controls.Stack.WithWidth("100%")
            .WithView(Controls.Markdown($"## {host.Localize("roles.ofUser")}\n\n{host.Localize("roles.ofUserHint")}"), "Head")
            .WithView(HoldingsGrid(host, rowsId, withRole: true, withSubject: false), "Roles"));
    }

    private static UiControl HoldingsGrid(LayoutAreaHost host, string rowsId, bool withRole, bool withSubject = true)
    {
        var grid = Controls.DataGrid(new JsonPointerReference(LayoutAreaReference.GetDataPointer(rowsId)));
        if (withSubject)
            grid = grid.WithColumn(new PropertyColumnControl<string> { Property = "subject" }.WithTitle(host.Localize("roles.colSubject")));
        if (withRole)
            grid = grid.WithColumn(new PropertyColumnControl<string> { Property = "role" }.WithTitle(host.Localize("roles.colRole")));
        return grid
            .WithColumn(new PropertyColumnControl<string> { Property = "assignedOn" }.WithTitle(host.Localize("roles.colAssignedOn")))
            .WithColumn(new PropertyColumnControl<string> { Property = "how" }.WithTitle(host.Localize("roles.colHow")))
            .WithColumn(new PropertyColumnControl<bool> { Property = "denied" }.WithTitle(host.Localize("roles.colDenied")))
            .WithColumn(new PropertyColumnControl<bool> { Property = "holds" }.WithTitle(host.Localize("roles.colHolds")));
    }

    private static string ViewerOf(LayoutAreaHost host)
        => host.ViewerContext is { ObjectId: { Length: > 0 } id, IsVirtual: false } ? id : WellKnownUsers.Anonymous;
}
