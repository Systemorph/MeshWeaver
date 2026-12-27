using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;

namespace MeshWeaver.Graph.Security;

/// <summary>
/// Which instance may sign in as a service identity (<see cref="ServiceIdentity.InstancePath"/>) is decided by
/// a platform administrator and by nobody else, on every route that commits into the record.
///
/// <para>🚨 Only System commits a change of the link. Being able to edit the Admin partition is not the same as
/// being a platform administrator, and telling them apart is a read, which a commit guard may not make. So the
/// verb that links checks the caller and then writes as System. Removing a link is open to every writer of the
/// record: it only takes access away. See <c>Doc/Architecture/InstanceIdentity</c>.</para>
/// </summary>
public sealed class ServiceIdentityLinkCommitGuard : IEntityCommitGuard
{
    /// <summary>What a refused writer is told.</summary>
    public const string Reason =
        "Only a platform admin can link an instance to a service identity. Use Registered instance on the identity's page.";

    /// <inheritdoc />
    public string? Refusal(string collection, object? before, object after, string ownerPath,
        AccessContext? writer, JsonSerializerOptions options)
    {
        if (!string.Equals(collection, nameof(MeshNode), StringComparison.Ordinal)
            || string.Equals(writer?.ObjectId, WellKnownUsers.System, StringComparison.Ordinal))
            return null;
        var link = LinkOf(after.As<MeshNode>(options), options);
        return link.Length > 0
               && !string.Equals(link, LinkOf(before?.As<MeshNode>(options), options), StringComparison.Ordinal)
            ? Reason
            : null;
    }

    /// <summary>The instance a service identity record is linked to, or empty. Pure.</summary>
    /// <param name="node">The record, or any other node.</param>
    /// <param name="options">The serializer options.</param>
    /// <returns>The instance record's path, or an empty string.</returns>
    internal static string LinkOf(MeshNode? node, JsonSerializerOptions options) =>
        string.Equals(node?.NodeType, ServiceIdentity.NodeType, StringComparison.OrdinalIgnoreCase)
            ? (node.ContentAs<ServiceIdentity>(options)?.InstancePath ?? "").Trim()
            : "";
}
