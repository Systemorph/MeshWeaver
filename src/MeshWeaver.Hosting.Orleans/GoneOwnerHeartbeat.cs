using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// The router's half of the sync-stream liveness check: a heartbeat that names a stream
/// (<see cref="HeartBeatEvent.StreamId"/>) and is addressed to a node that does not exist is answered with
/// that stream's end.
///
/// <para><b>Why the router has to say it.</b> An owner answers a heartbeat for a stream it does not serve, but a
/// removed node has no owner left to answer, and a heartbeat is never NACKed. A holder that heard no change
/// event for the removal — a partition teardown drops the store without announcing a row — therefore kept its
/// last value and beat on the missing address every 34-45 s for as long as the stream was held
/// (MeshWeaver.Plugins#7486).</para>
///
/// <para>The answer is <see cref="StreamEndedEvent"/>, never a <see cref="DeliveryFailure"/>: the holder re-asks
/// once, the refusal of that re-ask is the authoritative "no node found", and it stops its keep-alive. If the
/// node is back by then the re-ask simply re-opens the stream. A heartbeat without a stream id, and every other
/// fire-and-forget message, stays unanswered.</para>
/// </summary>
internal static class GoneOwnerHeartbeat
{
    /// <summary>
    /// Tells the sender of <paramref name="delivery"/> that the stream its heartbeat names has ended. Does nothing
    /// for any other message. Call only where path resolution found no node at the exact target path.
    /// </summary>
    /// <param name="meshHub">The mesh hub of the router that refused the delivery.</param>
    /// <param name="delivery">The refused delivery, packaged or not.</param>
    internal static void AnnounceEnd(IMessageHub meshHub, IMessageDelivery delivery)
    {
        if (delivery.Sender is not { } holder
            || StreamIdOf(delivery.Message) is not { } streamId
            || meshHub.RunLevel > MessageHubRunLevel.Started)
            return;
        // From the stream seam, like the owner's own answer: the root mesh hub must not originate stream traffic.
        meshHub.StreamSubscribingHub().Post(new StreamEndedEvent(streamId), o => o.WithTarget(holder));
    }

    /// <summary>The stream a heartbeat names, or null when <paramref name="message"/> is anything else. A routed
    /// message is already <see cref="RawJson"/>, so the payload is read, on the refusal path only.</summary>
    internal static string? StreamIdOf(object? message)
    {
        if (message is HeartBeatEvent heartbeat)
            return string.IsNullOrEmpty(heartbeat.StreamId) ? null : heartbeat.StreamId;
        if (message is not RawJson { Content: { } content }
            || !content.Contains(nameof(HeartBeatEvent), StringComparison.Ordinal))
            return null;
        try
        {
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("$type", out var type)
                || type.ValueKind != JsonValueKind.String
                || type.GetString() is not { } name
                || !(name == nameof(HeartBeatEvent) || name == typeof(HeartBeatEvent).FullName))
                return null;
            foreach (var property in json.RootElement.EnumerateObject())
                if (string.Equals(property.Name, nameof(HeartBeatEvent.StreamId), StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is { Length: > 0 } streamId)
                    return streamId;
            return null;
        }
        catch (JsonException)
        {
            // Not a readable heartbeat, so it names no stream: the delivery stays refused and unanswered, as before.
            return null;
        }
    }
}
