namespace MeshWeaver.Mesh.Security;

/// <summary>
/// Whether two contents of a permission input (<see cref="SecurityQueries.IsFoldInput"/>) hold the same data,
/// asked without allocating. The records' own equality compares their lists by reference, so the same grant
/// read twice counts as two different ones.
/// </summary>
internal static class PermissionInputData
{
    /// <summary>
    /// True when both hold the same data. Any type but the platform's permission records is compared by its
    /// own equality. Every property counts; <c>PermissionInputDataTest</c> fails when one is added and
    /// not compared here.
    /// </summary>
    /// <param name="held">One content.</param>
    /// <param name="next">The other.</param>
    public static bool HasSameDataAs(this object? held, object? next) => (held, next) switch
    {
        _ when ReferenceEquals(held, next) => true,
        (AccessAssignment a, AccessAssignment b) =>
            a.AccessObject == b.AccessObject && a.DisplayName == b.DisplayName && a.GovernedBy == b.GovernedBy
            && SameItems(a.Roles, b.Roles),
        (GroupMembership a, GroupMembership b) =>
            a.Member == b.Member && a.DisplayName == b.DisplayName && SameItems(a.Groups, b.Groups),
        (Role a, Role b) =>
            a.Id == b.Id && a.DisplayName == b.DisplayName && a.Description == b.Description
            && a.Permissions == b.Permissions && a.IsInheritable == b.IsInheritable
            && SameItems(a.UsagesFrom, b.UsagesFrom),
        (PartitionAccessPolicy a, PartitionAccessPolicy b) =>
            a.GovernedBy == b.GovernedBy && a.Read == b.Read && a.Create == b.Create && a.Update == b.Update
            && a.Delete == b.Delete && a.Comment == b.Comment && a.Execute == b.Execute && a.Thread == b.Thread
            && a.Api == b.Api && a.PublicRead == b.PublicRead && a.BreaksInheritance == b.BreaksInheritance
            && a.RedirectOnDenied == b.RedirectOnDenied && a.PublicPreview == b.PublicPreview
            && SameItems(a.Audience, b.Audience),
        _ => held is not null && held.Equals(next)
    };

    private static bool SameItems<T>(IReadOnlyList<T>? held, IReadOnlyList<T>? next)
    {
        if (ReferenceEquals(held, next))
            return true;
        if (held is null || next is null || held.Count != next.Count)
            return false;
        for (var i = 0; i < held.Count; i++)
            if (!EqualityComparer<T>.Default.Equals(held[i], next[i]))
                return false;
        return true;
    }
}
