namespace MeshWeaver.Messaging;

/// <summary>
/// Which message the current flow is working for: a name for diagnostics, never an input to a decision.
///
/// <para>A handler usually RETURNS its work as a cold observable, and the hub's turn loop subscribes to it.
/// A shared resource that looks at its caller's stack then finds the loop and not the handler, so a full
/// lane could only say "the message loop" (MeshWeaver#9672). The message's type name says which handler.</para>
///
/// <para>It lives in an <see cref="AsyncLocal{T}"/>, so work the turn hands to a pool still carries it. So
/// does a subscription the turn leaves behind: a timer started while handling a message keeps that message's
/// name. Read it as "started by a turn for", not "is being handled now".</para>
/// </summary>
public static class HubTurn
{
    // The NAME, not the Type: a flow can outlive the turn by hours, and a Type would keep a collectible
    // load context alive for as long.
    private static readonly AsyncLocal<string?> Ambient = new();

    /// <summary>The type name of the message this flow was started for, or null outside every turn.</summary>
    public static string? MessageType => Ambient.Value;

    internal static void Enter(IMessageDelivery delivery) => Ambient.Value = delivery.Message?.GetType().Name;

    internal static void Leave() => Ambient.Value = null;
}
