using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// One line of a role lookup: a subject's assignment of a role on a scope, and whether that subject HOLDS the role
/// where the lookup asks — the verdict of <see cref="HubPermissionExtensions.HoldsRole(IMessageHub,string,string,string)"/>,
/// the same fold as the permissions. A group's grant is listed once for the group and once per member
/// (<see cref="Via"/> names the group); a denial is listed as such (<see cref="Denied"/>).
/// </summary>
public sealed record RoleHolding
{
    /// <summary>The user or group the assignment names (a member, when <see cref="Via"/> is set).</summary>
    public string Subject { get; init; } = "";

    /// <summary>The role id.</summary>
    public string Role { get; init; } = "";

    /// <summary>The scope the assignment sits on (<c>""</c> is the mesh root).</summary>
    public string AssignedOn { get; init; } = "";

    /// <summary>How the subject comes by it: <c>Direct</c>, <c>Inherited</c> (assigned on an ancestor of the asked
    /// scope) or <c>Via group {group}</c>.</summary>
    public string How { get; init; } = "";

    /// <summary>The group the subject holds it through, when it does; <c>null</c> for a direct assignment.</summary>
    public string? Via { get; init; }

    /// <summary>The assignment DENIES the role (it removes it from the scope down).</summary>
    public bool Denied { get; init; }

    /// <summary>Whether the subject holds the role at the scope the lookup is about, after every grant and deny.</summary>
    public bool Holds { get; init; }
}

/// <summary>
/// A role lookup's answer: the rows, or nothing at all when the viewer may not see access assignments there
/// (<see cref="Visible"/> false). Membership is never leaked: a viewer without the manage-access right on a scope
/// (Delete — the right the Access Control page itself demands) sees no row of it, not even a count.
/// </summary>
public sealed record RoleHoldersView
{
    /// <summary>The viewer may see who holds roles here.</summary>
    public bool Visible { get; init; }

    /// <summary>The rows (empty when not visible).</summary>
    public ImmutableList<RoleHolding> Rows { get; init; } = [];
}

internal static partial class PermissionEvaluator
{
    private const string AllAssignmentsQueryId = SecurityQueries.QueryIdPrefix + "assignments-all";

    /// <summary>
    /// Every AccessAssignment in the mesh, explicitly across partitions. 🚨 NOT a fold read and deliberately not in
    /// <see cref="SecurityQueries.AllShapes"/>: this shape fans out across every partition schema (measured on
    /// memex-cloud as <c>nodeType:AccessAssignment path:- scope:Subtree</c>), so the permission fold must never issue
    /// it. Only the on-demand role LOOKUPS read it — a Role node's page and a user's Roles page — through one
    /// process-wide cached subscription, and nothing else may.
    /// </summary>
    private static string AllAssignments => SecurityQueries.Global(SecurityCollections.AccessAssignmentNodeType);

    /// <summary>
    /// Who holds roles at <paramref name="scope"/>: every assignment on the scope's chain (the scope and its ancestors)
    /// naming a role (<paramref name="roleId"/>, or any), each group grant expanded to the group's members, each row's
    /// <see cref="RoleHolding.Holds"/> decided by <see cref="HoldsRole"/>. Visible only to a viewer with the manage-access
    /// right on the scope. Live.
    /// </summary>
    public static IObservable<RoleHoldersView> ObserveRoleHolders(IMessageHub hub, string scope, string viewerId, string? roleId)
    {
        var path = ToMeshPath(scope);
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = hub.JsonSerializerOptions;
        var staticNodes = CollectStaticAccessAssignments(hub);
        var chain = GetScopeHierarchy(path).ToImmutableHashSet(StringComparer.Ordinal);

        var rows = ObserveEffectiveAssignments(hub, cache, path, staticNodes)
            .CombineLatest(ObserveAllMembershipNodes(cache, options), (nodes, memberships) =>
                Assignments(nodes.Concat(staticNodes), options)
                    .Where(a => chain.Contains(a.Scope) && (roleId is null || a.Role == roleId))
                    .SelectMany(a => Expand(a, memberships, options)
                        .Select(row => row with
                        {
                            How = row.Via is { } g ? $"Via group {g}" : a.Scope == path ? "Direct" : "Inherited",
                        }))
                    .Distinct()
                    .ToImmutableList())
            .DistinctUntilChanged(RowsEquality.Instance)
            .Select(found => WithVerdicts(hub, path, found))
            .Switch();

        return Visibility(hub, path, viewerId)
            .Select(visible => visible
                ? rows.Select(r => new RoleHoldersView { Visible = true, Rows = r })
                : Observable.Return(new RoleHoldersView()))
            .Switch()
            .DistinctUntilChanged();
    }

    /// <summary>
    /// Which roles <paramref name="userId"/> is assigned where — directly, or through a group they belong to — mesh-wide,
    /// each with whether they hold it on that scope (<see cref="HoldsRole"/>). A row is shown only when the viewer IS the
    /// user or may manage access on its scope; the rest are left out. Live.
    /// </summary>
    public static IObservable<ImmutableList<RoleHolding>> ObserveRolesOf(IMessageHub hub, string userId, string viewerId)
    {
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = hub.JsonSerializerOptions;
        var staticNodes = CollectStaticAccessAssignments(hub);
        return SecurityQuery(cache, AllAssignmentsQueryId, options, AllAssignments)
            .CombineLatest(ObserveAllMembershipNodes(cache, options), (nodes, memberships) =>
            {
                var groups = ResolveUserGroups(userId, memberships, options);
                return Assignments(nodes.Concat(staticNodes), options)
                    .Where(a => a.Subject == userId || groups.Contains(a.Subject))
                    .Select(a => new RoleHolding
                    {
                        Subject = userId, Role = a.Role, AssignedOn = a.Scope, Denied = a.Denied,
                        Via = a.Subject == userId ? null : a.Subject,
                        How = a.Subject == userId ? "Direct" : $"Via group {a.Subject}",
                    })
                    .Distinct()
                    .ToImmutableList();
            })
            .DistinctUntilChanged(RowsEquality.Instance)
            .Select(found => VisibleWithVerdicts(hub, found, viewerId, userId))
            .Switch()
            .DistinctUntilChanged(RowsEquality.Instance);
    }

    /// <summary>
    /// Who is assigned <paramref name="roleId"/> anywhere in the mesh — users and groups, group grants expanded to their
    /// members, denials shown as such — each with whether the subject holds it on the scope it was assigned on
    /// (<see cref="HoldsRole"/>). A row is shown only on a scope the viewer may manage access on. Live.
    /// </summary>
    public static IObservable<ImmutableList<RoleHolding>> ObserveHoldersOfRole(IMessageHub hub, string roleId, string viewerId)
    {
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = hub.JsonSerializerOptions;
        var staticNodes = CollectStaticAccessAssignments(hub);
        return SecurityQuery(cache, AllAssignmentsQueryId, options, AllAssignments)
            .CombineLatest(ObserveAllMembershipNodes(cache, options), (nodes, memberships) =>
                Assignments(nodes.Concat(staticNodes), options)
                    .Where(a => a.Role == roleId)
                    .SelectMany(a => Expand(a, memberships, options))
                    .Select(row => row with { How = row.Via is { } g ? $"Via group {g}" : "Direct" })
                    .Distinct()
                    .ToImmutableList())
            .DistinctUntilChanged(RowsEquality.Instance)
            .Select(found => VisibleWithVerdicts(hub, found, viewerId, userId: null))
            .Switch()
            .DistinctUntilChanged(RowsEquality.Instance);
    }

    /// <summary>Each row with its Holds verdict on its own scope, kept only where the viewer may see it.</summary>
    private static IObservable<ImmutableList<RoleHolding>> VisibleWithVerdicts(
        IMessageHub hub, ImmutableList<RoleHolding> rows, string viewerId, string? userId)
        => rows.IsEmpty
            ? Observable.Return(ImmutableList<RoleHolding>.Empty)
            : rows.Select(row => (userId is not null && viewerId == userId ? Observable.Return(true) : Visibility(hub, row.AssignedOn, viewerId))
                    .CombineLatest(HoldsRole(hub, row.AssignedOn, row.Subject, row.Role), (visible, holds) => (visible, row: row with { Holds = holds })))
                .CombineLatest(all => all.Where(x => x.visible).Select(x => x.row).ToImmutableList());

    /// <summary>The manage-access right on a scope: what it takes to see who holds roles there.</summary>
    private static IObservable<bool> Visibility(IMessageHub hub, string scope, string viewerId)
        => viewerId == WellKnownUsers.System
            ? Observable.Return(true)
            : HasPermission(hub, string.IsNullOrEmpty(scope) ? AdminScope : scope, viewerId, Permission.Delete)
                .Catch<bool, Exception>(_ => Observable.Return(false))
                .DistinctUntilChanged();

    private static IObservable<ImmutableList<RoleHolding>> WithVerdicts(IMessageHub hub, string path, ImmutableList<RoleHolding> rows)
        => rows.IsEmpty
            ? Observable.Return(rows)
            : rows.Select(r => HoldsRole(hub, path, r.Subject, r.Role).Select(h => r with { Holds = h }))
                .CombineLatest(all => all.ToImmutableList());

    private sealed record AssignmentRow(string Subject, string Role, string Scope, bool Denied);

    private static IEnumerable<AssignmentRow> Assignments(IEnumerable<MeshNode> nodes, System.Text.Json.JsonSerializerOptions options)
    {
        foreach (var node in nodes)
        {
            if (node.NodeType != SecurityCollections.AccessAssignmentNodeType)
                continue;
            var ns = node.Namespace ?? "";
            var scope = ns.EndsWith("/_Access", StringComparison.Ordinal) ? ns[..^"/_Access".Length]
                : ns == "_Access" ? "" : null;
            if (scope is null || DeserializeAssignment(node, options) is not { } assignment
                || string.IsNullOrEmpty(assignment.AccessObject))
                continue;
            foreach (var ra in assignment.Roles)
                if (!string.IsNullOrEmpty(ra.Role))
                    yield return new AssignmentRow(assignment.AccessObject, ra.Role, scope, ra.Denied);
        }
    }

    /// <summary>The assignment's own row, plus one per member of the group it names (transitively).</summary>
    private static IEnumerable<RoleHolding> Expand(AssignmentRow a, IEnumerable<MeshNode> memberships, System.Text.Json.JsonSerializerOptions options)
    {
        yield return new RoleHolding { Subject = a.Subject, Role = a.Role, AssignedOn = a.Scope, Denied = a.Denied };
        var members = memberships
            .Select(m => DeserializeMembership(m, options)?.Member)
            .OfType<string>()
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal);
        foreach (var member in members)
            if (ResolveUserGroups(member, memberships, options).Contains(a.Subject))
                yield return new RoleHolding { Subject = member, Role = a.Role, AssignedOn = a.Scope, Denied = a.Denied, Via = a.Subject };
    }

    private sealed class RowsEquality : IEqualityComparer<ImmutableList<RoleHolding>>
    {
        public static readonly RowsEquality Instance = new();
        public bool Equals(ImmutableList<RoleHolding>? x, ImmutableList<RoleHolding>? y)
            => x is null ? y is null : y is not null && x.SequenceEqual(y);
        public int GetHashCode(ImmutableList<RoleHolding> obj) => obj.Count;
    }
}
