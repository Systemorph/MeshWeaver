using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// One snapshot of a permission input (<see cref="SecurityQueries.IsFoldInput"/>) with every row's content
/// converted, shared by every reader of that snapshot (MeshWeaver#9614).
///
/// <para>The rows are the ones the store answered; nothing is filtered, and no verdict lives here. What is
/// shared is the work that depends on the snapshot alone: the conversion of the content, and the graph of
/// who is a member of which group. Both used to be redone by every permission check, so a change that made
/// every open read re-check at once cost (open reads) x (rows in the mesh).</para>
///
/// <para>A snapshot is only ever built from rows whose content is one of <see cref="IsPlatformContent"/>'s
/// types, so it cannot hold a type compiled in the mesh past that type's next build. A new snapshot of the
/// query is a new instance: there is nothing to invalidate.</para>
/// </summary>
internal sealed class PermissionInputSnapshot : ReadOnlyCollection<MeshNode>
{
    private readonly Lazy<FrozenDictionary<string, ImmutableArray<string>>> groupsByMember;

    /// <summary>Wraps rows whose content is already converted.</summary>
    /// <param name="rows">The converted rows, in the store's order.</param>
    public PermissionInputSnapshot(ImmutableArray<MeshNode> rows) : base(rows)
        => groupsByMember = new(() => IndexGroups(rows.Select(Membership)));

    /// <summary>The groups each member is DIRECTLY in, built on the first question and kept.</summary>
    public FrozenDictionary<string, ImmutableArray<string>> GroupsByMember => groupsByMember.Value;

    /// <summary>
    /// Whether <paramref name="content"/> may be shared: exactly one of the platform's own permission
    /// record types, or nothing at all.
    /// </summary>
    /// <param name="content">A row's converted content.</param>
    public static bool IsPlatformContent(object? content)
        => content is null
           || content.GetType() is var type
           && (type == typeof(GroupMembership) || type == typeof(Role)
               || type == typeof(AccessAssignment) || type == typeof(PartitionAccessPolicy));

    /// <summary>Whether a node of this type is supposed to hold one of those records.</summary>
    /// <param name="nodeType">A row's node type.</param>
    public static bool IsPlatformRecord(string? nodeType)
        => nodeType is nameof(GroupMembership) or nameof(Role) or nameof(AccessAssignment) or nameof(PartitionAccessPolicy);

    /// <summary>Indexes memberships by member. A row that is no usable membership contributes nothing.</summary>
    /// <param name="memberships">The memberships, <c>null</c> for a row that is none.</param>
    public static FrozenDictionary<string, ImmutableArray<string>> IndexGroups(IEnumerable<GroupMembership?> memberships)
        => memberships
            .OfType<GroupMembership>()
            .Where(m => !string.IsNullOrEmpty(m.Member) && m.Groups is not null)
            .SelectMany(m => m.Groups
                .Where(entry => !string.IsNullOrEmpty(entry.Group))
                .Select(entry => (m.Member, entry.Group)))
            .GroupBy(edge => edge.Member, edge => edge.Group, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.ToImmutableArray(), StringComparer.Ordinal);

    private static GroupMembership? Membership(MeshNode node)
        => node.NodeType == SecurityQueries.GroupMembershipNodeType ? node.Content as GroupMembership : null;
}
