using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh.Services;

/// <summary>
/// Read-only presence check for stream-routed participant addresses (a co-deployed language gate on
/// the trusted loopback endpoint, or a token-authenticated participant) connected to THIS process.
/// </summary>
/// <remarks>
/// Implemented by the gRPC connection registry and resolved via
/// <c>hub.ServiceProvider.GetService&lt;IParticipantPresence&gt;()</c> — it is <b>absent</b> when the gRPC
/// transport is not hosted (e.g. a pure test mesh), in which case callers fall back to the normal
/// request/<c>DeliveryFailure</c> path.
///
/// <para>Presence is scoped to the local process. In the co-hosted portal topology every silo pod also
/// runs the gates as sidecars on its own loopback, so a per-node hub activated on that silo sees the
/// gate that would serve it. This is used to <b>fail a foreign-language Code run fast</b> when no worker
/// is connected: a post to a stream-routed address with no subscriber is silently absorbed by the
/// Orleans memory stream (no <c>DeliveryFailure</c> is produced), so without this check the run's
/// ActivityLog would stay <c>Running</c> forever.</para>
/// </remarks>
public interface IParticipantPresence
{
    /// <summary>
    /// True when a participant is currently connected to this process and owns <paramref name="address"/>
    /// (i.e. a language worker is registered at that address and can service a delivery to it).
    /// </summary>
    bool IsConnected(Address address);

    /// <summary>
    /// Identifies the connection that owns <paramref name="address"/> now: a different value once the
    /// participant has reconnected, null when nobody is connected or this implementation cannot tell.
    /// </summary>
    /// <remarks>
    /// A language gate answers a run on the connection it received it on, and reconnects under the same
    /// address within seconds. <see cref="IsConnected"/> is true again by then, although the run it was
    /// computing can never be answered (#9903). A caller may wait without a time limit only while this
    /// value is unchanged; null means it must keep its own bound.
    ///
    /// <para><b>An implementation must guarantee two things:</b> one connection owns an address at a time
    /// (the latest one to claim it), and its id stays the same for as long as that connection is open. An
    /// implementation that cannot returns null, or a healthy run would be given up.</para>
    /// </remarks>
    /// <param name="address">The participant's address.</param>
    string? ConnectionId(Address address) => null;
}
