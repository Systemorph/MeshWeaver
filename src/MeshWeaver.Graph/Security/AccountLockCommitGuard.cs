using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;

namespace MeshWeaver.Graph.Security;

/// <summary>
/// 🛡️ The writer rule of an <see cref="AccountLock"/> record at the owner's COMMIT point — the one
/// check every write that commits into an owner meets (<see cref="IEntityCommitGuard"/>): a merge patch
/// (<c>GetMeshNodeStream(path).Update</c>, <c>IMeshService.UpdateNode</c>, the upsert's update branch),
/// a <c>DataChangeRequest</c>, and an own write on the owning hub.
///
/// <para><b>Only System commits a change to a lock record</b> — on either side of the commit, so a
/// rewrite of one, a retype INTO one and a retype AWAY from one are all judged. The platform's writers
/// are the verbs <see cref="AccountLocks.Lock"/> and <see cref="AccountLocks.Unlock"/>, which authorize
/// the caller as a platform administrator and then write as System.</para>
///
/// <para><b>Why System and not "a platform administrator".</b> A commit guard is synchronous and reads
/// nothing, and platform administration is a read. The create and delete chains keep
/// <see cref="AccountLockWriteGuard"/>, which does read it; this guard covers the routes that chain
/// never sees, so a grant on the Admin partition short of platform administration cannot change or
/// lift a lock there either. See <c>Doc/Architecture/AccountLockout</c>.</para>
/// </summary>
public sealed class AccountLockCommitGuard : IEntityCommitGuard
{
    /// <inheritdoc />
    public string? Refusal(string collection, object? before, object after, string ownerPath,
        AccessContext? writer, JsonSerializerOptions options)
    {
        if (!string.Equals(collection, nameof(MeshNode), StringComparison.Ordinal)
            || string.Equals(writer?.ObjectId, WellKnownUsers.System, StringComparison.Ordinal))
            return null;
        var next = after.As<MeshNode>(options);
        var previous = before?.As<MeshNode>(options);
        if (!IsLockRecord(next) && !IsLockRecord(previous))
            return null;
        return LocalizationCatalog.Get("accountLock.refused.commit", writer?.Locale,
            next?.Path ?? previous?.Path ?? ownerPath);
    }

    private static bool IsLockRecord(MeshNode? node)
        => string.Equals(node?.NodeType, AccountLock.NodeTypeName, StringComparison.Ordinal);
}
