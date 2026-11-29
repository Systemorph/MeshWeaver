using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// 🔒 <b>Which <c>Role</c> node defines the role a grant names</b> — decided by the PATH of the
/// declaring node, never by the first node anywhere in the mesh whose content id matches.
///
/// <para>A <c>Role</c> node may be created wherever its creator may create nodes, a user's own home
/// included. Resolving a role id against every Role node in the mesh therefore let a same-id copy in
/// any writable partition decide what a role confers for every holder. The rule here makes a
/// duplicate unable to change the resolution: a declaration counts only from a position its author
/// could not have reached without authority over the role, and among the positions that count the
/// most authoritative one wins.</para>
///
/// <para>A role reference (<see cref="RoleAssignment.Role"/>) resolves as follows:</para>
/// <list type="number">
///   <item><b>A built-in id</b> (Admin, Editor, Viewer, Commenter, PlatformAdmin) is the built-in
///     role. No node can redefine it.</item>
///   <item><b>A reference that contains <c>/</c></b> is the PATH of the declaring Role node, and
///     resolves to that node alone.</item>
///   <item><b>A bare id</b> resolves to the first of these tiers that declares it:
///     <list type="bullet">
///       <item>the platform role namespace <c>Role/{id}</c> (read-only for every role);</item>
///       <item>a Role node declared AT OR ABOVE the grant's scope (its namespace is the scope or an
///         ancestor of it), the SHALLOWEST first: writing there takes authority over the whole
///         scope the grant sits in.</item>
///     </list>
///     A declaration anywhere else, a user's home on another branch for instance, never resolves.
///     A role a package declares in its own partition and grants elsewhere is therefore named by its
///     path (<c>"TimeTracking/TimeTrackingRecorder"</c>).</item>
/// </list>
/// <para>🚨 There is deliberately NO "written by the platform" tier: an import writes every node it
/// imports under the system identity, including from a repository the partition's owner controls,
/// so <see cref="MeshNode.LastModifiedBy"/> says nothing about who authored a Role definition.</para>
/// <para>Ties inside a tier fall to the ordinal path order, so the answer never depends on the order
/// a query returned the nodes in. When more than one node declares the same id, a warning names the
/// chosen path and every other one, once per distinct set of declarations.</para>
/// </summary>
internal static class RoleResolution
{
    /// <summary>The platform role namespace: <c>Role/{id}</c>. Capped read-only by its own <c>_Policy</c>.</summary>
    public const string PlatformRoleNamespace = "Role";


    /// <summary>
    /// The role <paramref name="roleRef"/> names for a grant made at <paramref name="grantScope"/>,
    /// resolved from <paramref name="roleNodes"/> by the rules above; null when nothing declares it
    /// in a position that counts (an undeclared role confers nothing).
    /// </summary>
    /// <param name="roleNodes">Every Role node the catalogue holds.</param>
    /// <param name="deserialize">Reads a node's content as a <see cref="Role"/> in whatever shape it arrives; null when it is not one.</param>
    /// <param name="roleRef">The role reference the grant carries: a built-in id, a bare id or a Role node's path.</param>
    /// <param name="grantScope">The scope the grant sits at; null when the caller asks without a grant
    /// (then only the platform tiers count).</param>
    /// <param name="builtIns">The built-in roles by id.</param>
    /// <param name="logger">Where an ambiguous id is reported.</param>
    /// <param name="warnings">The mesh's record of warnings already given (<see cref="RoleAmbiguityWarnings"/>),
    /// so the fold — which resolves on every emission — warns once per declaration set; null warns every time.</param>
    public static Role? Resolve(
        IReadOnlyList<MeshNode> roleNodes,
        Func<MeshNode, Role?> deserialize,
        string roleRef,
        string? grantScope,
        IReadOnlyDictionary<string, Role> builtIns,
        ILogger? logger,
        RoleAmbiguityWarnings? warnings = null)
    {
        if (string.IsNullOrWhiteSpace(roleRef))
            return null;
        if (builtIns.TryGetValue(roleRef, out var builtIn))
            return builtIn;

        if (roleRef.Contains('/'))
        {
            var path = roleRef.Trim('/');
            foreach (var node in roleNodes)
                if (string.Equals(node.Path?.Trim('/'), path, StringComparison.Ordinal)
                    && deserialize(node) is { } byPath)
                    return byPath;
            return null;
        }

        (Role Role, int Tier, int Depth, string Path)? best = null;
        List<string>? declarers = null;
        foreach (var node in roleNodes)
        {
            var role = deserialize(node);
            if (role is null || !string.Equals(role.Id, roleRef, StringComparison.Ordinal))
                continue;
            var path = node.Path ?? "";
            (declarers ??= []).Add(path);
            if (Rank(node, grantScope) is not { } rank)
                continue;
            var candidate = (role, rank.Tier, rank.Depth, path);
            if (best is null || IsBetter(candidate, best.Value))
                best = candidate;
        }

        if (declarers is { Count: > 1 })
            WarnAmbiguous(roleRef, best?.Path, declarers, logger, warnings);
        return best?.Role;
    }

    /// <summary>
    /// The rank of a declaring node for a grant at <paramref name="grantScope"/> — lower wins — or
    /// null when the node's position does not count. Tier 0: <c>Role/</c>; tier 1: at or above the
    /// grant scope, by depth.
    /// </summary>
    internal static (int Tier, int Depth)? Rank(MeshNode node, string? grantScope)
    {
        var ns = (node.Namespace ?? "").Trim('/');
        if (string.Equals(ns, PlatformRoleNamespace, StringComparison.Ordinal))
            return (0, 0);
        if (grantScope is null)
            return null;
        var scope = grantScope.Trim('/');
        var onChain = ns.Length == 0
                      || string.Equals(ns, scope, StringComparison.Ordinal)
                      || scope.StartsWith(ns + "/", StringComparison.Ordinal);
        return onChain ? (1, Depth(ns)) : null;
    }

    /// <summary>
    /// The order a role catalogue LISTING prefers declarations in, so a listing shows the same
    /// definition a scope-less resolution picks: tier first, then depth, then path.
    /// </summary>
    internal static IEnumerable<MeshNode> InPreferenceOrder(IEnumerable<MeshNode> roleNodes)
        => roleNodes
            .Select(n => (Node: n, Rank: Rank(n, grantScope: null) ?? (2, Depth((n.Namespace ?? "").Trim('/')))))
            .OrderBy(x => x.Rank.Item1)
            .ThenBy(x => x.Rank.Item2)
            .ThenBy(x => x.Node.Path, StringComparer.Ordinal)
            .Select(x => x.Node);

    private static bool IsBetter((Role Role, int Tier, int Depth, string Path) a, (Role Role, int Tier, int Depth, string Path) b)
        => a.Tier != b.Tier ? a.Tier < b.Tier
            : a.Depth != b.Depth ? a.Depth < b.Depth
            : string.CompareOrdinal(a.Path, b.Path) < 0;

    private static int Depth(string ns)
        => ns.Length == 0 ? 0 : ns.Count(c => c == '/') + 1;

    private static void WarnAmbiguous(
        string roleRef, string? chosen, List<string> declarers, ILogger? logger, RoleAmbiguityWarnings? warnings)
    {
        if (logger is null)
            return;
        declarers.Sort(StringComparer.Ordinal);
        var key = roleRef + "\n" + chosen + "\n" + string.Join("\n", declarers);
        if (warnings is not null && !warnings.FirstTime(key))
            return;
        logger.LogWarning(
            "Role id {RoleId} is declared by {Count} Role nodes ({Paths}); resolved to {Chosen}. A role is resolved by the path that declares it, so the others change nothing; reference a role by its path to name one explicitly.",
            roleRef, declarers.Count, string.Join(", ", declarers), chosen ?? "(none in a position that counts)");
    }
}

/// <summary>
/// One ambiguous-role warning per distinct (role reference, chosen path, declaring paths) per MESH:
/// the permission fold resolves on every emission and is handed a fresh catalogue array each time.
/// A mesh-root singleton (registered by <c>MeshBuilder</c>), never a static — two meshes in one
/// process must not silence each other's warnings (NoStaticState). Bounded: cleared when it grows
/// past <see cref="Cap"/>, so a churning catalogue at worst repeats a warning.
/// </summary>
internal sealed class RoleAmbiguityWarnings
{
    private const int Cap = 4096;
    private readonly ConcurrentDictionary<string, byte> given = new(StringComparer.Ordinal);

    /// <summary>True the first time <paramref name="key"/> is seen (the warning is to be given).</summary>
    public bool FirstTime(string key)
    {
        if (given.Count > Cap)
            given.Clear();
        return given.TryAdd(key, 0);
    }
}
