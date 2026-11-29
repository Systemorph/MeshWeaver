using System.Collections.Immutable;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// Reports a role id that more than one Role node declares (<see cref="RoleResolution"/>), once per
/// distinct (role reference, chosen path, declaring paths) for the lifetime of THIS instance.
/// <para>One instance per mesh, registered as a singleton at the mesh root (<c>MeshBuilder</c>): the
/// fold resolves on every emission and is handed a fresh catalogue array each time, so without the
/// dedup every emission would repeat the warning. The state is instance-scoped, never static
/// (NoStaticState.md): two meshes in one process (test fixtures above all) never share it.</para>
/// <para>Bounded: the set is cleared when it grows past <see cref="Cap"/>, so a churning catalogue at
/// worst repeats a warning.</para>
/// </summary>
internal sealed class RoleAmbiguityLog(ILogger? logger)
{
    internal const int Cap = 4096;

    private readonly Lock gate = new();
    private ImmutableHashSet<string> warned = ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    /// <summary>Warns that <paramref name="roleRef"/> has several declarations, unless this exact set was already reported.</summary>
    /// <param name="roleRef">The role reference that was resolved.</param>
    /// <param name="chosen">The path it resolved to; null when none counts.</param>
    /// <param name="declarers">Every path that declares the id.</param>
    public void Report(string roleRef, string? chosen, List<string> declarers)
    {
        if (logger is null)
            return;
        declarers.Sort(StringComparer.Ordinal);
        var key = roleRef + "\n" + chosen + "\n" + string.Join("\n", declarers);
        lock (gate)
        {
            if (warned.Count > Cap)
                warned = warned.Clear();
            if (warned.Contains(key))
                return;
            warned = warned.Add(key);
        }
        logger.LogWarning(
            "Role id {RoleId} is declared by {Count} Role nodes ({Paths}); resolved to {Chosen}. A role is resolved by the path that declares it, so the others change nothing; reference a role by its path to name one explicitly.",
            roleRef, declarers.Count, string.Join(", ", declarers), chosen ?? "(none in a position that counts)");
    }
}
