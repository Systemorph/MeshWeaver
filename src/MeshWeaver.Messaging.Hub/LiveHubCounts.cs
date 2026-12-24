namespace MeshWeaver.Messaging;

/// <summary>
/// How many hubs a mesh holds right now: the per-node hubs, and every other hub (the <c>sync/</c> hubs
/// of their streams, session, cache and execution hubs). Numbers only: which addresses they are is what
/// the <c>meshweaver.hubs.live</c> gauge (<see cref="PlatformMetrics"/>) splits by kind.
///
/// <para>Counted by walking the live tree, never by incrementing at add and remove sites, for the
/// reason <see cref="PlatformMetrics"/> states: a count kept beside the population can drift from it.</para>
/// </summary>
/// <param name="NodeHubs">Hubs that are the activation of a mesh node.</param>
/// <param name="OtherHubs">Every other hub in the tree, the root included.</param>
public sealed record LiveHubCounts(int NodeHubs, int OtherHubs)
{
    /// <summary>Counts the hubs alive under <paramref name="root"/>, the root included.</summary>
    /// <param name="root">The mesh's root hub.</param>
    /// <param name="isNodeHub">Tells a per-node hub from any other. The caller supplies it because the
    /// marker (<c>NodeTypePathHolder</c>) belongs to the mesh layer, above this one.</param>
    /// <returns>The two counts.</returns>
    public static LiveHubCounts Of(IMessageHub root, Func<IMessageHub, bool> isNodeHub)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(isNodeHub);
        var nodes = 0;
        var others = 0;
        foreach (var hub in root is MessageHub messageHub ? messageHub.LiveHubTree() : [root])
            if (isNodeHub(hub))
                nodes++;
            else
                others++;
        return new LiveHubCounts(nodes, others);
    }
}
