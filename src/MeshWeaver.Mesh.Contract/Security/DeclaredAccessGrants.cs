using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// One declared access grant, as the portal reads it from its deployment record
/// (<c>Access:DeclaredGrants:N:Scope|Role|User|Group|AllMembers</c>, Doc/Architecture/DeclaredAccessGrants).
/// </summary>
/// <param name="Index">The entry's position on the record (its address in a refusal).</param>
/// <param name="Scope">The normalised scope: <c>""</c> for the instance root, else a node path.</param>
/// <param name="Role">The role id.</param>
/// <param name="Subject">The <c>AccessObject</c>: a user id, a group path, or <see cref="WellKnownUsers.Public"/> for every member.</param>
public sealed record DeclaredAccessGrant(int Index, string Scope, string Role, string Subject);

/// <summary>
/// 🔑 DECLARED ACCESS GRANTS — a deployment record's <c>accessGrants</c>, rendered into the portal's configuration,
/// turned into COMPUTED <c>AccessAssignment</c> nodes (static nodes, never stored rows). The permission fold already
/// unions static assignments into every evaluation, so a declared grant is a grant like any other: inherited down the
/// scope, expanded through groups, subtracted by a <c>Denied</c> assignment, and answered by <c>HoldsRole</c> — the
/// one fold, no second evaluator.
///
/// <para><b>Declared, not derived</b> (policy <c>declared-not-derived</c>): the record is the source. Nothing is
/// written, so nothing can drift and nothing needs pruning — an entry the record drops is gone at the next read of the
/// configuration, and no hand-made or governed assignment is ever touched (the broad-grant guard's rule that a
/// platform sweep never WRITES a grant holds trivially). A grant to a role id no <c>Role</c> node declares confers
/// nothing (the fold ignores an undeclared role) and is reported by name (<see cref="ObserveProblems"/>); it is not
/// removed, because a role package installed later declares it.</para>
///
/// <para><b>Every member</b> (<c>allMembers</c>) is the <see cref="WellKnownUsers.Public"/> subject: every signed-in,
/// non-virtual user of THIS instance holds what it holds (the fold ORs the Public leg into every signed-in viewer),
/// and an anonymous visitor never does. It does not reach another instance: each portal reads only its own record.</para>
/// </summary>
public static class DeclaredAccessGrants
{
    /// <summary>The configuration section (<c>Access__DeclaredGrants</c> in the environment).</summary>
    public const string SectionKey = "Access:DeclaredGrants";

    /// <summary>The built-in roles a record may never declare: they administer, and administration has its own owners.</summary>
    public static readonly ImmutableHashSet<string> PrivilegedRoles = ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "Admin", "PlatformAdmin");

    /// <summary>The <c>governedBy</c> provenance every computed assignment carries: the record entry it came from.</summary>
    public const string ProvenancePrefix = "record:Access:DeclaredGrants:";

    /// <summary>The entries of <paramref name="configuration"/>, and every entry refused with the reason, by index: no role, not
    /// exactly one subject, a scope that is not '/' or a plain node path ('.', '..', '_' segments refused), Anonymous, an
    /// administering role (<see cref="PrivilegedRoles"/>) or the Admin partition. Pure.</summary>
    public static (ImmutableList<DeclaredAccessGrant> Grants, ImmutableList<string> Problems) Read(IConfiguration? configuration)
    {
        var grants = ImmutableList<DeclaredAccessGrant>.Empty;
        var problems = ImmutableList<string>.Empty;
        if (configuration is null)
            return (grants, problems);
        foreach (var entry in configuration.GetSection(SectionKey).GetChildren()
                     .OrderBy(c => int.TryParse(c.Key, out var n) ? n : int.MaxValue))
        {
            if (!int.TryParse(entry.Key, out var index))
            {
                problems = problems.Add($"Access:DeclaredGrants:{entry.Key}: not an indexed entry");
                continue;
            }
            var role = entry["Role"]?.Trim() ?? "";
            var user = entry["User"]?.Trim();
            var group = entry["Group"]?.Trim();
            var all = string.Equals(entry["AllMembers"]?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            var subjects = new[] { string.IsNullOrEmpty(user) ? null : user, string.IsNullOrEmpty(group) ? null : group,
                    all ? WellKnownUsers.Public : null }
                .OfType<string>().ToList();
            var scope = NormaliseScope(entry["Scope"]);
            string? why = role.Length == 0 ? "names no role"
                : subjects.Count != 1 ? "must name exactly one subject: a user, a group, or allMembers"
                : scope is null ? $"scope '{entry["Scope"]}' is not '/' or a node path"
                : subjects[0] == WellKnownUsers.Anonymous ? "may not grant to anonymous visitors"
                : (!all && subjects[0] == WellKnownUsers.Public) ? "names Public as a user or group — every member is declared with allMembers"
                : subjects[0] == WellKnownUsers.System || ServiceIdentity.IsServiceObjectId(subjects[0])
                    ? $"may not grant to the system or a service identity ('{subjects[0]}') — a record declares roles for people and groups"
                : PrivilegedRoles.Contains(role) ? $"may not grant '{role}': administration is never declared on a record (Auth:GlobalAdmins and governed activities own it)"
                : scope == PermissionEvaluator.AdminScope || scope!.StartsWith(PermissionEvaluator.AdminScope + "/", StringComparison.Ordinal)
                    ? "may not grant on the Admin partition"
                : null;
            if (why is not null)
                problems = problems.Add($"Access:DeclaredGrants:{index}: {why}");
            else
                grants = grants.Add(new DeclaredAccessGrant(index, scope!, role, subjects[0]));
        }
        return (grants, problems);
    }

    /// <summary>The computed <c>AccessAssignment</c> node of a grant: at <c>{scope}/_Access</c> (<c>_Access</c> for the
    /// root), its <c>governedBy</c> the record entry. Pure.</summary>
    public static MeshNode ToNode(DeclaredAccessGrant grant)
    {
        var ns = grant.Scope.Length == 0 ? "_Access" : $"{grant.Scope}/_Access";
        var safe = new string(grant.Subject.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        return new MeshNode($"{safe}_{grant.Role}_Declared{grant.Index}", ns)
        {
            NodeType = SecurityCollections.AccessAssignmentNodeType,
            Name = $"{(grant.Subject == WellKnownUsers.Public ? "Every member" : grant.Subject)} — {grant.Role} (declared by the deployment record)",
            MainNode = grant.Scope,
            Content = new AccessAssignment
            {
                AccessObject = grant.Subject,
                DisplayName = grant.Subject == WellKnownUsers.Public ? "Every member" : grant.Subject,
                Roles = [new RoleAssignment { Role = grant.Role }],
                GovernedBy = ProvenancePrefix + grant.Index,
            },
        };
    }

    /// <summary>Whether an assignment was computed from the record (rather than made by a person or a governed activity).</summary>
    public static bool IsRecordOwned(AccessAssignment assignment)
        => assignment.GovernedBy?.StartsWith(ProvenancePrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// LIVE: every declared entry refused by name — a malformed entry, and a grant to a role id that is neither built in
    /// nor declared by a <c>Role</c> node (re-evaluated as the role catalog changes, so installing the role package
    /// clears it). Empty: every declared grant confers its role.
    /// </summary>
    public static IObservable<ImmutableList<string>> ObserveProblems(IMessageHub hub)
    {
        var (grants, problems) = Read(hub.ServiceProvider.GetService<IConfiguration>());
        if (grants.IsEmpty)
            return Observable.Return(problems);
        return PermissionEvaluator.ObserveRoleCatalog(hub)
            .Select(nodes =>
            {
                var declared = nodes.Select(n => n.ContentAs<Role>(hub.JsonSerializerOptions))
                    .OfType<Role>().Select(r => r.Id).ToImmutableHashSet(StringComparer.Ordinal);
                return problems.AddRange(grants
                    .Where(g => !PermissionEvaluator.IsBuiltInRole(g.Role) && !declared.Contains(g.Role))
                    .Select(g => $"Access:DeclaredGrants:{g.Index}: role '{g.Role}' is declared by no Role node, so the grant confers nothing until one is"));
            })
            .DistinctUntilChanged(ListEquality.Instance);
    }

    private static string? NormaliseScope(string? scope)
    {
        var s = (scope ?? "/").Trim();
        if (s is "" or "/")
            return "";
        s = s.Trim('/');
        var segments = s.Split('/');
        return segments.Any(x => x.Length == 0 || x.StartsWith('_') || x.Contains(' ') || x is "." or "..") ? null : s;
    }

    private sealed class ListEquality : IEqualityComparer<ImmutableList<string>>
    {
        public static readonly ListEquality Instance = new();
        public bool Equals(ImmutableList<string>? x, ImmutableList<string>? y) => x is null ? y is null : y is not null && x.SequenceEqual(y);
        public int GetHashCode(ImmutableList<string> obj) => obj.Count;
    }
}
