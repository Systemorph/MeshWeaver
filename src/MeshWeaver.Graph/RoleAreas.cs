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
        => host.Workspace.GetMeshNodeStream()
            .Select(node => node?.ContentAs<Role>(host.Hub.JsonSerializerOptions))
            .DistinctUntilChanged()
            .Select(role => role is null
                ? (UiControl?)Controls.Markdown(host.Localize("roles.noRole"))
                : RoleTemplate(host, role));

    private static UiControl RoleTemplate(LayoutAreaHost host, Role role)
    {
        var rowsId = $"{RowsId}_{role.Id}";
        host.RegisterForDisposal(host.Hub.GetHoldersOfRole(role.Id, ViewerOf(host))
            .Subscribe(rows => host.UpdateData(rowsId, rows.ToArray()),
                ex => host.UpdateData(rowsId, Array.Empty<RoleHolding>())));

        var head = $"# {role.DisplayName ?? role.Id}\n\n{role.Description}\n\n"
                   + host.Localize("roles.permissions", role.Permissions.ToString(),
                       role.IsInheritable ? host.Localize("roles.inheritable") : host.Localize("roles.notInheritable"));
        var stack = Controls.Stack.WithWidth("100%")
            .WithView(Controls.Markdown(head), "Head")
            .WithView(Controls.Markdown("## " + host.Localize("roles.mayDo")), "MayDoHead");
        stack = role.UsagesFrom.Length == 0
            ? stack.WithView(Controls.Markdown(host.Localize("roles.noUsages")), "NoUsages")
            : role.UsagesFrom.Aggregate(stack, (s, source) =>
                s.WithView(Controls.LayoutArea(new Address(source), new LayoutAreaReference(UsagesArea) { Id = role.Id })
                    .WithShowProgress(false), $"Usages_{source.Replace('/', '_')}"));
        return stack
            .WithView(Controls.Markdown("## " + host.Localize("roles.whoHolds") + "\n\n" + host.Localize("roles.whoHoldsHint")), "WhoHead")
            .WithView(HoldingsGrid(host, rowsId, withRole: false), "Holders");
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
