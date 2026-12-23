namespace MeshWeaver.Hosting;

/// <summary>
/// Tuning knobs for <see cref="MeshNodeStreamCache"/>'s idle release of per-path READ
/// streams. Optional — when not registered in DI the defaults below apply. The values
/// mirror the cache's WRITE-side queue retention (<c>_updateQueues</c>' 10-minute
/// sliding expiration): a read entry whose shared stream has had no subscriber and no
/// read/write hit for <see cref="ReadStreamIdleExpiration"/> is released — its upstream
/// <c>SubscribeRequest</c> is closed (the owner-side mirror unsubscribes and the 45s
/// sync-stream heartbeat dies) and the next read transparently re-opens it. An entry
/// with a live subscriber is NEVER released, regardless of age.
/// </summary>
public sealed record MeshNodeStreamCacheOptions
{
    /// <summary>
    /// Sliding idle window for a cached read stream. Every <c>GetStream</c> subscription,
    /// unsubscription and <c>Update</c> on the path refreshes the window; only an entry
    /// with ZERO live subscribers that stayed untouched for the whole window is released.
    /// Matches the write-queue sliding expiration (10 minutes).
    /// </summary>
    public TimeSpan ReadStreamIdleExpiration { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How often the idle sweep scans the read cache. The sweep only ever CLOSES idle
    /// entries — it never re-subscribes anything (the 2026-06-08 rule); re-opening is
    /// always driven by the next natural read.
    /// </summary>
    public TimeSpan ReadStreamSweepInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How many UNWATCHED read streams stay open for reuse inside
    /// <see cref="ReadStreamIdleExpiration"/>. Past it the least recently used are released early.
    ///
    /// <para>🚨 The window alone bounds the TIME a mirror is kept, never the NUMBER. Each mirror keeps
    /// its owner's per-node hub alive with four to six stream hubs, so a caller that reads many distinct
    /// nodes once (an agent, a sweep) held all of them for ten minutes: 200 reads take a few seconds, and
    /// a few thousand fill a replica. Reuse is worth keeping for the nodes that are read again, and
    /// those are the most recently used ones.</para>
    ///
    /// <para><b>What a lower number costs.</b> A node read again after its mirror was released is
    /// activated again, which reads the store. Only a process that uses more distinct unwatched nodes
    /// than this inside the window pays that. Measured in Doc/Architecture/SyncHubPopulation §11.</para>
    /// </summary>
    public int MaxUnwatchedReadStreams { get; init; } = 256;

    /// <summary>
    /// How often <see cref="MaxUnwatchedReadStreams"/> is enforced, and how long an entry stays untouched
    /// before it may be released for the bound. Far shorter than <see cref="ReadStreamSweepInterval"/>
    /// because a burst opens thousands of streams between two idle sweeps.
    /// </summary>
    public TimeSpan ReadStreamTrimInterval { get; init; } = TimeSpan.FromSeconds(5);
}
