using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Hosting.Security;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting;

/// <summary>
/// Default <see cref="IMeshNodeStreamCache"/> — a per-path stream cache over
/// <c>workspace.GetMeshNodeStream(path)</c>. Holds ONE shared
/// <see cref="MeshNodeStreamHandle"/> per path in a concurrent dictionary.
/// Every consumer — the routing path, every per-instance hub of a NodeType,
/// <c>NodeTypeEnrichmentHelpers</c>, compile-activity hubs writing terminal
/// state, path-resolution lookups — goes through that ONE handle. Reads
/// (<c>GetStream</c>) and writes (<c>Update</c>) share the same
/// underlying stream, so an update becomes visible to every reader once the owner's
/// echo of it arrives — a read right after your own acknowledged write can still replay
/// the pre-write node; wait for the state you wrote (see <see cref="IMeshNodeStreamCache"/>, #9338).
///
/// <para>The handle is opened on the mesh hub's workspace under
/// <see cref="AccessService.ImpersonateAsSystem"/> — that's correct for the
/// system-internal infrastructure subscription. Per-user enforcement lives
/// at the <c>GetStream</c> seam: the cache evaluates the current user's
/// effective permissions on the path LOCALLY via the security service
/// (<c>hub.GetEffectivePermissions</c> → <c>PermissionEvaluator</c>), whose
/// scope walk picks up the access defined on the partition / main node (so
/// "who can read the main node can read all its satellites"); only when the
/// result carries <see cref="Permission.Read"/> does the gated observable
/// forward the upstream emissions. No round-trip to the leaf path's own hub —
/// a satellite / cell sub-path with no hub of its own no longer wedges the
/// subscription. Per-(path,user) results are cached for <see cref="AccessTtl"/>, and the
/// decision is FOLLOWED for the reader's whole subscription, not taken once: a revoked grant or
/// an added deny ends that reader's stream (<see cref="FollowStandingRead"/>,
/// Systemorph/MeshWeaver.Plugins#4418).</para>
///
/// <para><b>Never go around the cache.</b> An ad-hoc
/// <c>workspace.GetRemoteStream(...)</c> from some other hub is a SEPARATE
/// stream instance; updating it is "lost" — never seen by the readers of the
/// cached stream (this was the bug behind compile state never landing on a
/// NodeType's MeshNode). Non-owning hubs MUST use <c>Update</c>.</para>
///
/// <para><b>No side-effects on emission.</b> The cache does not kick
/// compilation — opening the stream activates the per-NodeType hub via the
/// <c>SubscribeRequest</c>, and that hub's OWN compile watcher
/// (<c>NodeTypeCompilationHelpers.InstallCompileWatcher</c>) flips
/// <c>CompilationStatus = Pending</c> on its OWN stream only on explicit
/// user-driven <c>RequestedReleaseAt</c> flips.</para>
///
/// <para><b>Idle release.</b> Read entries have the same sliding-expiration
/// semantics as the write-side update queues (<see cref="_updateQueues"/>): an
/// entry whose shared stream has had NO live subscriber and NO read/write hit
/// for <see cref="MeshNodeStreamCacheOptions.ReadStreamIdleExpiration"/> is
/// released — its upstream <c>SubscribeRequest</c> is closed (the owner-side
/// mirror unsubscribes, the 45s sync-stream heartbeat dies) and the NEXT read
/// transparently re-creates it. Without this, every path EVER read (GUI
/// navigation, per-URL path resolution, routing, NodeType activation, MCP
/// get/search, synced-query grain warming) kept a permanently-connected
/// JsonSynchronizationStream heartbeating for the process lifetime (~1,650
/// live streams / 37 heartbeats-per-second measured on a long-lived portal).
/// An entry with a live subscriber is NEVER released; the sweep only ever
/// CLOSES idle things — it never re-subscribes (the 2026-06-08 rule).</para>
///
/// <para><b>And a bound on how many.</b> The window limits how long an unwatched entry
/// stays, not how many there are, so the least recently used beyond
/// <see cref="MeshNodeStreamCacheOptions.MaxUnwatchedReadStreams"/> are released early
/// (<see cref="TrimUnwatchedReadStreams"/>).</para>
/// </summary>
internal sealed class MeshNodeStreamCache : IMeshNodeStreamCache, IDisposable
{
    // 0 = live, 1 = disposed. Dispose fires from BOTH the cacheHub disposal
    // hook (silo goes down → mesh hub disposes its hosted cache hub) AND the
    // DI container tearing down this singleton. Interlocked guard makes the
    // teardown idempotent so the second caller is a no-op.
    private int _disposed;

    /// <summary>True once <see cref="Dispose"/> has begun. Read by the teardown-order pin
    /// (#6078) to tell whether a hub-owned reader let go of its read while the cache was alive.</summary>
    internal bool IsDisposed => System.Threading.Volatile.Read(ref _disposed) != 0;

    /// <summary>One cache entry: the updatable handle, the raw replay-cached read
    /// view over the hydration subject (<see cref="Replay"/> — per-user access
    /// gating is applied in <c>GetStream</c> before each subscriber consumes it),
    /// and the live upstream subscription. Also carries the idle-release state: a
    /// live-subscriber refcount plus a sliding last-activity stamp, both guarded by
    /// a plain synchronous gate (held for nanoseconds around pure field updates —
    /// never across I/O, a hub post, or anything awaitable), so subscriber
    /// attach/detach is ATOMIC against the idle sweep's evict decision: an entry
    /// with a live subscriber can never be evicted, and a reader that just pinned
    /// the entry cannot lose it. Once <c>evicted</c> flips the entry is permanently
    /// dead — <see cref="TryTouch"/>/<see cref="TryAddSubscriber"/> fail and the
    /// caller transparently re-creates a fresh entry (same lifecycle as write-queue
    /// eviction — invisible to callers).</summary>
    private sealed class Entry(
        MeshNodeStreamHandle handle,
        IObservable<MeshNode> replay,
        IDisposable hydrationSub,
        IObserver<MeshNode> readers,
        HydrationTerminal hydrationTerminal)
    {
        private readonly object gate = new();
        private int subscribers;
        private long lastActiveAt = Environment.TickCount64; // monotonic ms
        private bool evicted;
        private bool faulted;
        private bool resolved;

        public MeshNodeStreamHandle Handle { get; } = handle;

        /// <summary>
        /// True when the entry was opened while its address carried a live delete tombstone
        /// (<see cref="IAddressTombstones.IsDeleted"/>): its upstream request went to a node that was
        /// gone, so whatever terminal it later receives belongs to that deleted incarnation. See
        /// <see cref="RetireEntryOpenedOnDeletedAddress"/>.
        /// </summary>
        public bool OpenedOnDeletedAddress { get; init; }

        /// <summary>Records that the hydration delivered a node (never cleared).</summary>
        public void MarkResolved() { lock (gate) resolved = true; }

        /// <summary>True once the hydration has delivered at least one node.</summary>
        public bool IsResolved { get { lock (gate) return resolved; } }

        /// <summary>
        /// Claims this entry for retirement (<see cref="RetireEntryOpenedOnDeletedAddress"/>), exclusively
        /// against the hydration forwarding its terminal (#8962): false when the entry delivered a node,
        /// or its hydration's terminal already reached the readers, or another retirement holds the claim.
        /// While the claim is held a terminal from the hydration is withheld, so the deleted incarnation's
        /// "no node found" cannot end the readers between the eligibility check and the teardown.
        /// </summary>
        public bool TryClaimRetirement() => !IsResolved && hydrationTerminal.TryClaimRetirement();

        /// <summary>Gives a retirement claim back when the entry was not retired after all; a terminal the
        /// hydration raised while the claim was held reaches the readers now.</summary>
        public void ReleaseRetirementClaim() => hydrationTerminal.ReleaseRetirementClaim();

        /// <summary>
        /// Moves every reader still attached to this RETIRED entry onto the path's current entry
        /// (<see cref="SharedView"/> re-attaches on <see cref="ReadEntryRetiredException"/>). Called
        /// after the entry was unlinked and its upstream torn down, so nothing else writes its subject.
        /// </summary>
        public void Retire(string path) => readers.OnError(new ReadEntryRetiredException(path));

        /// <summary>Raw replay view over the hydration subject. Internal plumbing —
        /// consumers attach via the refcounted wrapper (<see cref="SharedView"/>),
        /// which is what makes live subscribers visible to the idle sweep.</summary>
        public IObservable<MeshNode> Replay { get; } = replay;

        /// <summary>The upstream hydration subscription (+ storm-breaker bookkeeping).</summary>
        public IDisposable HydrationSub { get; } = hydrationSub;

        /// <summary>True while the entry is usable. Does NOT refresh the idle window.</summary>
        public bool IsLive { get { lock (gate) return !evicted; } }

        /// <summary>Marks the entry's hydration as terminally errored — its replay
        /// subject holds an OnError terminal, so every future subscriber would
        /// replay the stale failure. Set by the storm-breaker bookkeeping observer;
        /// consumed by TWO evict-only readers, both of which evict ONLY faulted
        /// entries (a healthy live entry must never be torn down): the change-feed
        /// invalidation reset (a routine post-commit Updated broadcast) and the
        /// faulted-entry guard in <c>GetStreamRaw</c>, which drops the entry on the
        /// next read whenever NO breaker window is open — without it a single owner
        /// fault poisons the path for the process lifetime (#1202).</summary>
        public void MarkFaulted() { lock (gate) faulted = true; }

        /// <summary>True when the entry's hydration terminated with an error.</summary>
        public bool IsFaulted { get { lock (gate) return faulted; } }

        /// <summary>Refreshes the sliding idle window (read/write activity hit).</summary>
        public void Touch() { lock (gate) lastActiveAt = Environment.TickCount64; }

        /// <summary>Atomically "still live + refresh the sliding window". False ⇒ the
        /// entry was evicted; the caller must drop it and re-create. A successful pin
        /// makes idle eviction impossible for a full idle window.</summary>
        public bool TryTouch()
        {
            lock (gate)
            {
                if (evicted) return false;
                lastActiveAt = Environment.TickCount64;
                return true;
            }
        }

        /// <summary>Registers a live subscriber (blocks idle eviction outright) and
        /// refreshes the window. False ⇒ evicted; caller re-resolves a fresh entry.</summary>
        public bool TryAddSubscriber()
        {
            lock (gate)
            {
                if (evicted) return false;
                subscribers++;
                lastActiveAt = Environment.TickCount64;
                return true;
            }
        }

        /// <summary>Releases a live subscriber. Also refreshes the window, so "idle"
        /// is measured from the LAST unsubscribe, not the last data emission.</summary>
        public void RemoveSubscriber()
        {
            lock (gate)
            {
                subscribers--;
                lastActiveAt = Environment.TickCount64;
            }
        }

        /// <summary>When the entry was last used, or null while a reader is attached (or it is
        /// evicted). Advisory, for ordering; the decision is <see cref="TryMarkIdleEvicted"/>.</summary>
        public long? UnwatchedSince
        {
            get { lock (gate) return evicted || subscribers > 0 ? null : lastActiveAt; }
        }

        /// <summary>Cheap advisory pre-check the sweep runs before detaching the path's
        /// upstreams. The authoritative decision is <see cref="TryMarkIdleEvicted"/>.</summary>
        public bool IsIdleCandidate(TimeSpan idleWindow)
        {
            lock (gate)
                return !evicted && subscribers == 0
                    && Environment.TickCount64 - lastActiveAt >= (long)idleWindow.TotalMilliseconds;
        }

        /// <summary>Authoritative evict decision: marks the entry evicted iff it has
        /// ZERO live subscribers AND stayed untouched for the full idle window —
        /// atomically against <see cref="TryTouch"/>/<see cref="TryAddSubscriber"/>.</summary>
        public bool TryMarkIdleEvicted(TimeSpan idleWindow)
        {
            lock (gate)
            {
                if (evicted || subscribers > 0
                    || Environment.TickCount64 - lastActiveAt < (long)idleWindow.TotalMilliseconds)
                    return false;
                evicted = true;
                return true;
            }
        }

        /// <summary>
        /// Ends every reader still subscribed to this entry with <paramref name="reason"/>. Called
        /// by the two FORCED teardowns that ignore the subscriber count — a committed node delete
        /// (<see cref="Invalidate"/>) and the cache's own <see cref="Dispose"/> — AFTER they have
        /// disposed the hydration and the upstream sync stream.
        ///
        /// <para>🚨 Issue #5011. Those teardowns stop the upstream's heartbeat, and nothing else
        /// ever writes this entry's replay subject again, so a reader left subscribed holds a
        /// stream that keeps nothing alive and never says so: no value, no error, no completion.
        /// A process-lifetime holder (the Hosting package's inbox anchor, which is what keeps the
        /// fleet watch's owner activated) then reads as holding while it holds nothing. The
        /// terminal is what lets a holder report the loss instead of wearing it silently.</para>
        ///
        /// <para>The storm-breaker bookkeeping observer is part of the hydration composite, which
        /// the caller has already disposed, so this terminal can never be recorded as a negative
        /// or a transient failure for the path.</para>
        /// </summary>
        /// <remarks>No catch here: every reader is attached through <c>SharedView</c>, which delivers
        /// the terminal to each reader in isolation, so one throwing reader cannot cut the others
        /// off.</remarks>
        public void EndReaders(Exception reason)
        {
            // Marked BEFORE the terminal goes out: SharedView reads it to send this terminal down
            // the shared release lane rather than the pool (see there).
            Volatile.Write(ref endedByForce, 1);
            readers.OnError(reason);
        }

        /// <summary>Whether this entry's terminal is a FORCED end (<see cref="EndReaders"/> — the
        /// cache's own teardown sweep, or a committed delete) rather than an upstream fault.</summary>
        public bool EndedByForce => Volatile.Read(ref endedByForce) == 1;

        private int endedByForce;

        /// <summary>Unconditional evict mark for the forced paths (node delete /
        /// storm-breaker stale entry / cache disposal). Idempotent.</summary>
        public bool MarkEvicted()
        {
            lock (gate)
            {
                if (evicted) return false;
                evicted = true;
                return true;
            }
        }
    }

    /// <summary>
    /// The one door through which an entry's hydration hands its TERMINAL (error or completion) to the
    /// entry's readers, mutually exclusive with a retirement claim (#8962). A recreate retires an entry
    /// opened on the deleted incarnation only while that entry has neither resolved nor received its
    /// terminal; without the exclusion, a "no node found" landing between that check and the teardown
    /// ended the readers with the deleted node's verdict, and the retirement that followed signalled an
    /// already-terminated subject — the readers stayed ended instead of moving to the recreated node.
    /// Created BEFORE the hydration subscribes, because a terminal can arrive inside that subscribe.
    /// </summary>
    private sealed class HydrationTerminal(IObserver<MeshNode> readers)
    {
        private readonly object gate = new();
        private bool retirementClaimed;
        private bool terminated;
        private System.Reactive.Notification<MeshNode>? withheld;

        /// <summary>Forwards the hydration's terminal to the readers — or, while a retirement claim is
        /// held, withholds it: the retirement owns the readers' ending.</summary>
        public void Forward(System.Reactive.Notification<MeshNode> terminal)
        {
            lock (gate)
            {
                if (terminated)
                    return;
                if (retirementClaimed)
                {
                    withheld ??= terminal;
                    return;
                }
                terminated = true;
            }
            terminal.Accept(readers);
        }

        /// <summary>See <see cref="Entry.TryClaimRetirement"/>.</summary>
        public bool TryClaimRetirement()
        {
            lock (gate)
            {
                if (terminated || retirementClaimed)
                    return false;
                retirementClaimed = true;
                return true;
            }
        }

        /// <summary>See <see cref="Entry.ReleaseRetirementClaim"/>.</summary>
        public void ReleaseRetirementClaim()
        {
            System.Reactive.Notification<MeshNode>? late;
            lock (gate)
            {
                if (!retirementClaimed)
                    return;
                retirementClaimed = false;
                late = withheld;
                withheld = null;
                if (late is not null)
                    terminated = true;
            }
            late?.Accept(readers);
        }
    }

    /// <summary>
    /// Validity window for a cached <c>(path,user) → Permission</c> result. A
    /// hit within this window short-circuits the local permission evaluation; a
    /// miss evaluates <c>hub.GetEffectivePermissions</c> and caches the result.
    /// 🚨 The TTL is NOT what keeps a verdict fresh: an entry is served only while the
    /// permission fold's inputs are unchanged (<see cref="AccessGeneration"/>), so a
    /// grant, deny, policy, membership or role change stops it being served the moment
    /// the fold can see that change — in both directions. The TTL bounds only what the
    /// fold's own queries do not carry (a node type's read rule, re-decided on a denial).
    /// </summary>
    private static readonly TimeSpan AccessTtl = TimeSpan.FromSeconds(30);

    private readonly IMessageHub meshHub;
    private readonly IMessageHub cacheHub;
    private readonly ILogger logger;

    // Mesh-wide $type→CLR-Type resolver (see IMeshContentTypeRegistry). The cache hub is
    // domain-type-agnostic, so a dynamic-node content type deserialises here to a bare
    // JsonElement; this registry lets the two degrade seams below re-type it on the
    // already-degraded path. Resolved once from the process-shared root provider.
    private readonly MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? contentTypeRegistry;
    // What this cache could not TYPE, kept for /health (2026-09-08) — see ContentDegradationRegistry.
    private readonly ContentDegradationRegistry? degradations;
    // 🚨 Plugins#2799 — a read of a type that is built but not registered here WAITS for its
    // (non-compiling) registration instead of answering untyped. Null on a host without
    // ContentTypeOnDemandRegistration: the seams then degrade exactly as before.
    private readonly Func<string, IObservable<ContentTypeRegistrationOutcome>>? ensureRegistered;

    /// <summary>
    /// The address types that route to a POD-PROCESS hub (<c>portal</c>, <c>cache</c>, <c>mesh</c>,
    /// <c>client</c>, module-declared ones) — the router's own set, so <see cref="GetStreamRaw"/>
    /// can answer a read of such an address without routing it (#5120; see
    /// <see cref="MeshConfiguration.IsPodHubAddress(string?)"/>).
    /// </summary>
    private readonly IReadOnlySet<string> podHubAddressTypes;

    // 🚨 Lazy<Entry> wraps the factory because ConcurrentDictionary.GetOrAdd
    // is NOT threadsafe for compound operations: under contention the factory
    // delegate runs more than once, the losing values are discarded, but any
    // side effects (here: opening an upstream SubscribeRequest +
    // ReplaySubject.Connect()) have already fired. The losing Entry's
    // subscription is orphaned and silently keeps consuming from the source.
    // Lazy<T>(ThreadSafety.ExecutionAndPublication) guarantees the factory
    // runs at most once per key, even when multiple GetOrAdd calls race.
    private readonly ConcurrentDictionary<string, Lazy<Entry>> _streams = new();
    private readonly ConcurrentDictionary<AccessCacheKey, AccessEntry> _access = new();

    /// <summary>
    /// The key of the permission-probe cache below.
    ///
    /// <para>🚨 <b>It carries every <see cref="AccessContext"/> dimension the evaluation READS,
    /// not just the identity.</b> <c>PermissionEvaluator.GetEffectivePermissions</c> is not a
    /// function of <c>(path, userId)</c> alone: it also reads <see cref="AccessContext.IsApiToken"/>
    /// and the token's claim roles (the API-token capability clamp, which zeroes the WHOLE
    /// permission set when a bearer context lacks <c>Api</c>), and <see cref="AccessContext.IsHub"/>
    /// (the hub-credential early return). Keying on <c>(path, userId)</c> alone made two contexts
    /// for the SAME person share one verdict, and the cache is a process-wide singleton, so the
    /// two surfaces really do meet in it:</para>
    ///
    /// <list type="bullet">
    /// <item><b>Too permissive (a capability bypass).</b> A portal read caches the unclamped
    /// permissions; an MCP/bearer read of the same node within the TTL takes that entry and
    /// never runs the API-token clamp at all — the token is admitted to the API surface the
    /// clamp exists to keep it off.</item>
    /// <item><b>Too restrictive (the reported symptom).</b> A bearer read the clamp zeroed caches
    /// <c>Permission.None</c>; the same user's PORTAL read within the TTL then fails with
    /// "lacks Read permission", on a node they are plainly granted.</item>
    /// </list>
    ///
    /// <para>Both directions are wrong ANSWERS rather than errors, which is why nothing logged
    /// and neither surface could be trusted to reproduce the other's result.</para>
    /// </summary>
    internal readonly record struct AccessCacheKey(
        string Path, string UserId, bool IsApiToken, bool IsHub, string ClaimRoles, string Scopes);

    /// <summary>
    /// Builds the probe key for a context. <paramref name="context"/>'s claim roles are folded in
    /// ORDER-INDEPENDENTLY (they are a set) so two equivalent tokens still share an entry, while
    /// two tokens whose claims genuinely differ — one carrying <c>Api</c>, one not — never do.
    /// </summary>
    internal static AccessCacheKey BuildAccessCacheKey(string path, AccessContext context) =>
        new(path,
            context.ObjectId,
            context.IsApiToken,
            context.IsHub,
            context.Roles is null || context.Roles.Count == 0
                ? string.Empty
                : string.Join('\u001f', context.Roles.OrderBy(r => r, StringComparer.Ordinal)),
            // 🛡️ The API-token scope cap (ApiTokenScope) is folded into the verdict, so it is a
            // dimension of the key: a scoped token must never take an unscoped session's entry for
            // the same person (a cap bypass), nor leave its capped verdict for that session.
            // Order-independent, like the roles; empty for an unscoped context. Each value is
            // LENGTH-PREFIXED: scope values are free strings from the token record, so a plain join
            // would let ["read\u001fwrite"] reproduce ["read", "write"]'s key, and [""] the unscoped
            // one — one capability served another's cached verdict.
            context.Scopes is null || context.Scopes.Count == 0
                ? string.Empty
                : string.Concat(context.Scopes
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .Select(s => $"{(s ?? string.Empty).Length}:{s}\u001f")));

    // 🚨 Idle release of read entries — the read-side counterpart of the write
    // cache's (_updateQueues) sliding expiration. Window/interval come from
    // MeshNodeStreamCacheOptions (10 min / 1 min by default; tests inject short
    // windows). The sweep subscription only ever CLOSES idle entries; re-opening
    // is always driven by the next natural read (never a timer — 2026-06-08 rule).
    private readonly TimeSpan readStreamIdleExpiration;
    private readonly TimeSpan readStreamSweepInterval;
    private readonly int maxUnwatchedReadStreams;
    private readonly TimeSpan readStreamTrimInterval;
    private readonly IDisposable idleSweep;
    private readonly IDisposable boundSweep;

    // 🚨 Invalidation signal: the SAME IMeshInvalidationFeed broadcast every write path
    // already publishes — post-commit storage writes (Created/Updated/Deleted) AND
    // the recycle operation (MeshOperations.RecycleCore publishes an Updated event
    // before posting DisposeRequest; other processes hear the commit through their own
    // storage change feed — PostgreSQL LISTEN/NOTIFY via StorageChangeFeedRelay, #4802).
    // On each event the
    // cache RESETS its failure state for that exact path: the storm-breaker
    // negative entry (error, fail count, backoff window) is dropped and a
    // terminally-FAULTED read entry is evicted, so the next natural read gets a
    // completely fresh resolution attempt. Without this, a recycle after a
    // compile-error era could never heal the path: the breaker's grown backoff
    // window (up to StormMaxCooldown) kept fast-failing every read/write and the
    // faulted entry replayed the stale error — only a pod restart cleared it
    // (memex-cloud 2026-07-19, AgenticEngineering/Install). EVICTION/RESET ONLY —
    // this never re-subscribes anything (2026-06-08 rule); re-probing is always
    // the next natural read.
    private readonly IDisposable? changeFeedReset;

    // Plugins#3000: the same reset, for EVERY path at once, when the feed declares a hole. The
    // per-path reset above relies on a change event naming the path; a commit made by another
    // process while this replica's cross-process channel was down names nothing, so without this
    // a negative window opened before the gap stayed open for its full back-off (up to
    // StormMaxCooldown) after the node had in fact been created.
    private readonly IDisposable? changeFeedGapReset;

    // Diagnostic/test seam: one event per released read entry (idle sweep,
    // Invalidate, storm-breaker stale removal). Subject.Synchronize because
    // releases fire from the sweep timer thread and hub threads concurrently.
    private readonly ISubject<ReadStreamEviction> readStreamEvictions =
        Subject.Synchronize(new Subject<ReadStreamEviction>());

    /// <summary>Emits one event per released read entry. Diagnostic/test seam —
    /// deterministic tests await the eviction of a specific path instead of polling.</summary>
    internal IObservable<ReadStreamEviction> ReadStreamEvictions => readStreamEvictions.AsObservable();

    /// <summary>True when a live (non-evicted) read entry exists for <paramref name="path"/>.
    /// Test seam — does NOT touch the entry's idle window.</summary>
    internal bool IsReadStreamLive(string path) =>
        _streams.TryGetValue(path, out var lazy) && lazy.IsValueCreated && lazy.Value.IsLive;

    /// <summary>
    /// True when the storm breaker's negative cache holds an OPEN window for
    /// <paramref name="path"/> — i.e. a point read or a write has minted a missing-node failure
    /// there and further reads on that path are being fast-failed; further WRITES are fast-failed
    /// only when a write minted it (see <c>_negative</c>, <c>NegativeEntry.MintedByWrite</c> and
    /// the write-side check in <c>UpdateRaw</c>).
    ///
    /// <para>Test seam, and the only DIRECT measurement of the half a log flood hides. A caller
    /// that must never open a window on an optional path — the node-bound GUI binding
    /// (<c>MeshNodeBindingExtensions.Bind</c>, Systemorph/MeshWeaver#3517) — is asserted against
    /// this rather than against the absence of a log line, because "it did not error" and "it did
    /// not suppress the write the form is about to make" are different claims.</para>
    /// </summary>
    internal bool IsStormWindowOpen(string path)
    {
        if (!_negative.TryGetValue(path, out var negative))
            return false;
        if (IsCurrentNegative(path, negative))
            return negative.OpenUntil > DateTimeOffset.UtcNow;
        _negative.TryRemove(new KeyValuePair<string, NegativeEntry>(path, negative));
        return false;
    }

    // 🚨 STORM BREAKER / negative cache. A read whose owner answers NotFound /
    // DeliveryFailure (the node does not exist) caches that FAILURE here with an
    // exponential-backoff window. While the window is OPEN, GetStreamRaw fast-fails
    // by replaying the cached error WITHOUT re-opening an upstream SubscribeRequest,
    // so a re-subscribing caller — a short-lived exec hub that bypasses the per-path
    // Lazy<Entry> dedup, or anything that re-reads an absent optional node on a loop —
    // can NOT hammer RoutingGrain with the same NotFound. That resubscribe-storm
    // starved the portal/<user> action block until unrelated SubscribeRequests went
    // stale >30s and the circuit FROZE (2026-06-09: AgentChatClient.Initialize re-read
    // {user}/_Provider/_Selection — absent for pre-existing users — every streaming
    // rebuild). The PRIMARY fix is to read optional nodes via GetQuery (empty-on-absent,
    // never NotFound); this breaker is the framework backstop so NO point-access can
    // storm, present or future.
    //
    // Self-healing, NEVER a watchdog: the window simply EXPIRES — the next NATURAL read
    // after it elapses re-probes the owner exactly once. There is NO timer that
    // re-subscribes on its own (an auto-resubscribe watchdog is exactly what caused the
    // 2026-06-08 prod outage; this only ever evicts, never re-subscribes). A successful
    // read clears the entry immediately, and so does a change-feed invalidation for the
    // path (recycle broadcast / post-commit write — see ResetFailureState: a real write
    // on the path is authoritative proof the cached failure is stale, so the window
    // closes and the counters reset instead of a healthy-again node fast-failing for
    // the remainder of a grown backoff window). Consecutive failures grow the window
    // (StormBaseCooldown · 2^(n-1), capped at StormMaxCooldown); crossing
    // StormFailThreshold logs ONE "[STORM-BREAKER] suppressing" warning so the storm is
    // visible in Grafana/Loki without the per-failure log flood.
    private readonly ConcurrentDictionary<string, NegativeEntry> _negative = new();
    // A read/write that can conclude "missing" claims the path BEFORE it opens its owner
    // round-trip. ResetFailureState invalidates the current claim, so a NotFound already in
    // flight cannot re-arm _negative after the authoritative change event has cleared it.
    // Successful/transient probes remove their claim; a missing result keeps it only for the
    // lifetime of the negative entry, so this registry has the same bounded cardinality as the
    // in-flight probes + _negative rather than growing once per path ever seen (#3954).
    internal sealed class NegativeProbeClaim(int priorFailCount)
    {
        private int invalidated;
        public int PriorFailCount { get; } = priorFailCount;
        public bool IsValid => Volatile.Read(ref invalidated) == 0;
        public void Invalidate() => Interlocked.Exchange(ref invalidated, 1);
    }
    private readonly ConcurrentDictionary<string, NegativeProbeClaim> _negativeClaims = new();
    // Reprobing: set true by the FIRST read past OpenUntil — that read drops the stale errored
    // entry and lets a fresh probe hydrate. Subsequent reads while that probe is IN FLIGHT must
    // NOT re-evict it (repeatedly tearing a still-hydrating entry down before it can resolve is a
    // churn/storm that never lets the negative entry clear). Reset whenever RecordNegative writes
    // a fresh window; FailCount is carried across the reprobe so a genuinely-missing node still
    // backs off further when the fresh probe re-errors.
    //
    // MintedByWrite: whether the verdict that opened this window came from a WRITE's owner
    // round-trip. Only such a window fast-fails a later write (see UpdateRaw). A READ's miss says
    // "absent when I looked"; a write is the caller asserting the node exists — typically right
    // after a create this process may not have heard about yet (#6045/#6046) — so it re-asks the
    // owner once instead of being answered from another caller's verdict.
    private sealed record NegativeEntry(Exception Error, int FailCount, DateTimeOffset OpenUntil,
        bool Reprobing = false, NegativeProbeClaim? Claim = null, bool MintedByWrite = false);
    private static readonly TimeSpan StormBaseCooldown = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StormMaxCooldown = TimeSpan.FromMinutes(5);
    private const int StormFailThreshold = 5;

    // 🚨 TRANSIENT-FAULT BREAKER. IsTransientOwnerFailure faults (reactivation reject /
    // hub-request timeout) are deliberately NEVER negative-cached — the just-idle-collected
    // grain reactivates and the very next probe lands on the fresh activation, so suppression
    // would break the "navigate to an idle page" case. But that clean-cache policy assumed the
    // fault is a ONE-OFF. A PERSISTENTLY faulting activation (2026-07-21: a poisoned
    // AgenticEngineering init replayed the same cached SubscribeRequest timeout into every
    // fresh activation) turns the policy into an unbounded instant-re-probe loop: every read
    // re-opens an upstream SubscribeRequest ~3/sec, each cycle allocates, and the silo leaked
    // 4→22 GiB in ~12 minutes while its action blocks starved — one broken hub degrading the
    // whole portal. This breaker keeps BOTH properties: the first TransientGraceFailures
    // consecutive transient faults stay exactly as before (clean cache, instant re-probe — the
    // idle-page case never sees it), but a streak beyond the grace is empirical proof the
    // "transient" claim is false, so re-probes back off exponentially
    // (TransientBaseCooldown · 2^(n-grace-1), capped at TransientMaxCooldown — a short cap,
    // because a recycle CAN heal these). Cleared instantly by a real resolution, a change-feed
    // invalidation (recycle / post-commit write), or a quiet period (a streak with no fault for
    // TransientStreakExpiry is stale — occasional blips over a long session never accumulate).
    // Reads only: writes already bound their owner wait (QueueAdvanceBound) and a write is
    // often the recycle that heals the path.
    private sealed record TransientStreak(Exception Error, int FailCount, DateTimeOffset OpenUntil,
        DateTimeOffset LastFailAt, bool Reprobing = false);
    private readonly ConcurrentDictionary<string, TransientStreak> _transientStreaks = new();
    private static readonly TimeSpan TransientBaseCooldown = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TransientMaxCooldown = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TransientStreakExpiry = TimeSpan.FromMinutes(5);
    private const int TransientGraceFailures = 3;

    // In-flight cross-hub write subscriptions that have OUTLIVED their queue slot. The
    // per-path Update queue advances on a bounded signal (QueueAdvanceBound) so a lost
    // owner response can't starve retries, but each write's subscription to the owner's
    // PatchDataResponse must keep running to deliver the real terminal (value / RLS
    // denial) to its caller. Tracked here so a mid-flight cache disposal tears them down;
    // each self-removes on its own terminal so this never accumulates.
    private readonly ConcurrentDictionary<IDisposable, byte> _inflightWrites = new();

    // 🚨 How long the per-path serial Update queue waits for the CURRENT write's first
    // owner signal before letting the NEXT queued write proceed. entry.Handle.Update is
    // UpdateRemote, which now bounds its OWN owner-response wait (UpdateResponseWaitBound,
    // ~2s) and falls back to an optimistic emit — so a healthy or busy-owner write always
    // produces a terminal quickly and the queue advances on that. This bound stays as a
    // backstop for the pathological case where the post itself stalls (a lost response —
    // the owner mid-dispose handled the patch but its reply never routed back — used to
    // block the queue for the full 30s and starve every retry: the ResubscribeOnOwnerDispose
    // deadlock). It sits above a normal owner round-trip (ms-to-low-seconds), so the queue
    // only "gives up waiting" for a genuinely stuck post. The caller's result is unaffected:
    // it receives the real terminal (value / fail-fast RLS denial / optimistic fallback).
    private static readonly TimeSpan QueueAdvanceBound = TimeSpan.FromSeconds(5);

    private readonly Action<TimeoutTerminal> reportTimeout;

    // 🚨 Per-path serial Update queue. Concurrent mirror-side Updates on the
    // SAME path race their `current` snapshot — each call's lambda runs against
    // the same initial state, so each computes a patch with field overrides
    // that REPLACE rather than merge. RFC 7396 merges JSON objects key-by-key
    // (safe for ImmutableDictionary), but REPLACES JSON arrays (catastrophic
    // for ImmutableList — the owner sees only the last patch's array value,
    // every earlier append lost). Symptom: 3 rapid SubmitMessage calls land
    // only 1 entry in MeshThread.UserMessageIds at the owner.
    //
    // Fix: serialize Update calls per path on the MIRROR side via Concat
    // over a Subject. Each call appends a cold observable; Concat subscribes
    // them serially — call N+1's Handle.Update only runs after call N's
    // Update completes, so call N+1's Take(1) on the remote stream sees call
    // N's echo (the cache's shared stream was updated by the patch landing on
    // the owner). Result: each lambda computes its diff against the freshest
    // state, and no two patches carry overlapping array replacements.
    //
    // Cost: per-path Update throughput drops from "parallel posts" to "one
    // round-trip per Update". Acceptable because (a) the OWNER serialized
    // anyway, so the apparent parallelism was illusory; (b) the only paths
    // with multi-write contention are thread/inbox nodes whose single-digit-
    // per-second write rate is far below the round-trip ceiling.
    //
    // Publish one Lazy per path atomically, exactly like _streams. MemoryCache.GetOrCreate
    // returns EACH racing factory's candidate, so Lazy alone did not prevent two live queues.
    // The existing idle sweep retires only queues with no accepted work, after ten quiet minutes.
    private readonly ConcurrentDictionary<string, Lazy<UpdateQueueEntry>> _updateQueues = new();
    private static readonly TimeSpan UpdateQueueSlidingExpiration = TimeSpan.FromMinutes(10);

    internal sealed class UpdateQueueEntry(ILogger logger)
    {
        // State-only lock, like the read Entry's subscriber pin: never held while dispatching,
        // subscribing, disposing or notifying a result. Concat still serializes the actual writes.
        private readonly object gate = new();
        private readonly Dictionary<ReplaySubject<MeshNode>, long> pendingResults = [];
        private long lastTurn;
        private long? pendingCommittedVersion;
        private int slots;
        private long lastActiveAt = Environment.TickCount64;
        private bool retired;
        private MeshNode? pendingSelfWrite;

        internal Subject<UpdateRequest> Subject { get; } = new();
        internal SingleAssignmentDisposable Subscription { get; } = new();
        internal CompositeDisposable Inflight { get; } = new();
        internal bool HasObservers => Subject.HasObservers;
        internal bool IsLive { get { lock (gate) return !retired; } }

        internal bool TryEnqueue(UpdateRequest request)
        {
            bool observeResult;
            lock (gate)
            {
                if (retired) return false;
                slots++;
                lastActiveAt = Environment.TickCount64;
                observeResult = pendingResults.TryAdd(request.Result, request.Seq);
            }
            // The result and the queue slot settle independently (an optimistic result may precede
            // the owner ACK). Pin BOTH; the same result also pins the existing delayed conflict retry.
            if (observeResult)
                request.Result.Subscribe(_ => { }, _ => ReleaseResult(request.Result),
                    () => ReleaseResult(request.Result));
            Subject.OnNext(request);
            return true;
        }

        /// <summary>Starts the turn of <paramref name="request"/> and says where it stands (#9206).</summary>
        internal QueuedWriteOrder BeginTurn(UpdateRequest request)
        {
            long turn;
            IObservable<bool>[] earlier;
            lock (gate)
            {
                turn = ++lastTurn;
                earlier = pendingResults
                    .Where(pending => pending.Value < request.Seq)
                    .Select(pending => pending.Key.Select(_ => true).LastOrDefaultAsync().Catch(Observable.Return(false)))
                    .ToArray();
            }
            return new QueuedWriteOrder(
                () => { lock (gate) return lastTurn != turn; },
                earlier.Length == 0 ? null : earlier.CombineLatest(all => all.All(stored => stored)).Take(1),
                request.EnteredAt);
        }

        private void ReleaseResult(ReplaySubject<MeshNode> result)
        {
            lock (gate)
            {
                pendingResults.Remove(result);
                lastActiveAt = Environment.TickCount64;
            }
        }

        internal void ReleaseSlot()
        {
            lock (gate)
            {
                slots--;
                lastActiveAt = Environment.TickCount64;
            }
        }

        internal bool TryMarkIdleRetired(TimeSpan idleWindow)
        {
            lock (gate)
            {
                if (retired || slots != 0 || pendingResults.Count != 0
                    || Environment.TickCount64 - lastActiveAt < idleWindow.TotalMilliseconds)
                    return false;
                retired = true;
                return true;
            }
        }

        // A base belongs only to this queue's successor. A late ACK from a retired queue must
        // neither seed a new queue nor erase that new queue's own handoff on eviction.
        internal (MeshNode? Node, long? CommittedVersion) TakePendingSelfWrite()
        {
            lock (gate)
            {
                var value = (pendingSelfWrite, pendingCommittedVersion);
                pendingSelfWrite = null;
                return value;
            }
        }

        internal void SetPendingSelfWrite(MeshNode node, long? committedVersion)
        {
            lock (gate)
                if (!retired) (pendingSelfWrite, pendingCommittedVersion) = (node, committedVersion);
        }

        internal void Stop(Exception error)
        {
            ReplaySubject<MeshNode>[] results;
            lock (gate)
            {
                retired = true;
                pendingSelfWrite = null;
                results = pendingResults.Keys.ToArray();
                pendingResults.Clear();
            }
            // Disposal is idempotent. First stop dispatch and in-flight writes, then terminate
            // every accepted caller, including requests still buffered inside Concat.
            DisposeOwned(Subscription);
            DisposeOwned(Inflight);
            Subject.OnCompleted();
            foreach (var result in results)
            {
                try { result.OnError(error); }
                catch (Exception ex) { logger.LogError(ex, "Update queue result observer threw during teardown"); }
            }
        }

        private void DisposeOwned(IDisposable disposable)
        {
            try { disposable.Dispose(); }
            catch (Exception ex) { logger.LogError(ex, "Update queue subscription threw during teardown"); }
        }
    }

    internal readonly record struct UpdateRequest(
        Func<MeshNode, MeshNode> Update,
        ReplaySubject<MeshNode> Result,
        string Path,
        long Seq,
        DateTimeOffset EnteredAt,
        // Non-null ⇒ this is an OVERWRITE (ChangeType.Full of the whole node), not a field-merge
        // Update. The Update func is ignored in that case. See Overwrite/OverwriteRaw.
        MeshNode? FullNode = null,
        // 🚨 issue #919 — THE ENQUEUER'S IDENTITY RIDES THE REQUEST, because the write does not run
        // on the enqueuer's thread. The per-path queue is a Concat: only the FIRST request is
        // subscribed synchronously inside Subject.OnNext (i.e. still inside the caller's
        // `using (ImpersonateAsSystem())`); every later one is subscribed when its PREDECESSOR
        // settles — on the owner's response thread, where that scope is long disposed and the
        // AsyncLocal AccessContext is whatever happened to be there. Both halves of the write read
        // the ambient identity at that moment (UpdateRemote captures it for the outbound
        // PatchDataRequest AND opens the initial-state SubscribeRequest under it), so a queued
        // write silently degraded to "no identity" / a leaked one. On a partition with no grants
        // that is fatal in the read direction: the initial state never arrives and the write dies
        // with "Update aborted: no initial state arrived for '…' within 30s" — the Store self-heal
        // deadlock, where the import's own progress log could not be written into the partition it
        // was repairing. Captured synchronously at ENQUEUE (the caller's thread, scope live) and
        // re-established around the dispatch below.
        AccessContext? Caller = null,
        // 🚨 Conflict-retry counter. A Conflict NACK from the owner means "re-read and re-apply";
        // this queue re-invokes Update on the CURRENT mirror on every attempt, so a bounded
        // re-enqueue IS that prescription. See the failure handler in BuildUpdateQueueObservable.
        int Attempt = 0,
        // UpdateAtomic: the owner commits all of the patch or none of it. Rides every retry with the
        // request (`req with { Attempt = … }`).
        bool AllOrNothing = false);

    /// <summary>
    /// Cached effective-permission probe with expiry, stamped with the fold-input
    /// <see cref="AccessGeneration"/> that was current when its evaluation STARTED.
    /// </summary>
    private sealed record AccessEntry(Permission Permissions, DateTimeOffset ValidUntil, AccessGeneration Generation,
        bool Undetermined = false, bool ViaRule = false);

    /// <summary>
    /// How many snapshots the permission fold's inputs have committed: the GLOBAL ones (root grants
    /// and policy, roles, memberships, gated nodes — any of them can change a verdict on any path)
    /// and the ones anchored to the verdict's own partition. Two verdicts computed under the same
    /// generation were computed from the same inputs.
    /// </summary>
    private readonly record struct AccessGeneration(long Global, long Partition);

    /// <summary>
    /// One scope's fold-input commit counters. <see cref="Generation"/> advances TWICE per committed
    /// snapshot — when the commit begins and when it ends — and <see cref="InFlight"/> counts the
    /// commits between those two points. Mutated only through <see cref="Interlocked"/>.
    /// </summary>
    private sealed class FoldInputCounters
    {
        public long Generation;
        public long InFlight;
    }

    // 🚨 A cached verdict is valid only while the fold's INPUTS are unchanged (a read of a page probed
    // a moment before its partition's PublicRead `_Policy` landed went on answering the denial computed
    // in that moment). Every `$security-*` query COMMITS each new snapshot in two phases around its
    // delivery (FoldInputReplay): begin (InFlight++, Generation++) → buffer + notify subscribers → end
    // (Generation++, InFlight--). See ReadAccessGeneration for why that makes a cached verdict safe to
    // serve from inside a subscriber's own change callback.
    private readonly FoldInputCounters _globalFoldInputs = new();
    private readonly ConcurrentDictionary<string, FoldInputCounters> _partitionFoldInputs = new(StringComparer.Ordinal);

    /// <summary>
    /// The generation a verdict for <paramref name="path"/> is evaluated under, and whether that
    /// verdict may be CACHED.
    ///
    /// <para>🚨 <b>The generations are read BEFORE the in-flight counts</b>, and a commit raises its
    /// in-flight count BEFORE its generation. So either this read sees the commit in flight (the verdict
    /// is answered but not cached — it may come from either snapshot), or the commit begins after the
    /// generations were read, which advances them and leaves anything stamped here stale on arrival.
    /// There is no third interleaving: an old-snapshot verdict can never be stored under a generation
    /// that a completed commit has not already moved past.</para>
    ///
    /// <para>That is what closes the in-callback read (review of #7046). A subscriber is notified
    /// INSIDE the commit, so a read it opens from that callback finds the generation already advanced
    /// — no verdict cached before the commit matches — and re-evaluates against a buffer that already
    /// holds the new snapshot. Advancing only after delivery let that read take the previous verdict;
    /// advancing only before buffering would pair the new generation with the old snapshot.</para>
    /// </summary>
    private (AccessGeneration Generation, bool Cacheable) ReadAccessGeneration(string path)
    {
        var partition = _partitionFoldInputs.TryGetValue(PartitionOf(path), out var p) ? p : null;
        var generation = new AccessGeneration(
            Interlocked.Read(ref _globalFoldInputs.Generation),
            partition is null ? 0 : Interlocked.Read(ref partition.Generation));
        var inFlight = Interlocked.Read(ref _globalFoldInputs.InFlight)
            + (partition is null ? 0 : Interlocked.Read(ref partition.InFlight));
        return (generation, inFlight == 0);
    }

    private static string PartitionOf(string path)
    {
        var trimmed = path.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        return slash < 0 ? trimmed : trimmed[..slash];
    }

    /// <summary>
    /// The counters a fold-input query commits against: its partition's for a partition-anchored
    /// read, the global ones otherwise (a global input can change a verdict on any path).
    /// </summary>
    private FoldInputCounters FoldInputCountersFor(object queryId)
        => SecurityQueries.TryGetAnchoredPartition(queryId, out var partition)
            ? _partitionFoldInputs.GetOrAdd(partition, static _ => new FoldInputCounters())
            : _globalFoldInputs;

    /// <summary>
    /// Every committed fold-input snapshot, after its commit ENDED: the partition it is anchored to,
    /// or <c>null</c> for a global input (root grants and policy, roles, memberships — any path).
    /// What an open per-user read follows its standing Read on (<see cref="FollowStandingRead"/>).
    /// Synchronized: fold-input queries commit from whatever thread their snapshot lands on.
    /// </summary>
    private readonly ISubject<string?> _foldInputCommits = Subject.Synchronize(new Subject<string?>());

    /// <summary>What following the open reads costs (#5388). Counts only; nothing here reads it.</summary>
    private readonly ReadRecheckCounters _readRechecks;

    /// <summary>
    /// <see cref="_foldInputCommits"/> as a read-only signal: what an OPEN secured query re-decides its
    /// rows on (MeshWeaver#7365, <see cref="Persistence.Query.SecuredQueryAccessFollow"/>), exactly as
    /// an open per-user read re-decides its standing Read on it.
    /// </summary>
    internal IObservable<string?> FoldInputCommits => _foldInputCommits.AsObservable();

    /// <summary>The announcement a fold-input query makes after each committed snapshot; see <see cref="_foldInputCommits"/>.</summary>
    private Action FoldInputCommitAnnouncer(object queryId)
    {
        var partition = SecurityQueries.TryGetAnchoredPartition(queryId, out var anchored) ? anchored : null;
        return () => _foldInputCommits.OnNext(partition);
    }

    private static void BeginFoldInputCommit(FoldInputCounters counters)
    {
        Interlocked.Increment(ref counters.InFlight);
        Interlocked.Increment(ref counters.Generation);
    }

    private static void EndFoldInputCommit(FoldInputCounters counters)
    {
        Interlocked.Increment(ref counters.Generation);
        Interlocked.Decrement(ref counters.InFlight);
    }

    /// <summary>
    /// <c>Replay(1)</c>'s subject with each snapshot COMMITTED in two phases around its delivery:
    /// the commit begins before the buffer takes the snapshot and notifies the subscribers, and ends
    /// after. Pure counter operations on the emitting thread — no I/O, nothing re-subscribed; the next
    /// read simply re-evaluates. See <see cref="ReadAccessGeneration"/> for why both phases are needed.
    /// </summary>
    private sealed class FoldInputReplay<T>(FoldInputCounters counters, Action committed, ReadRecheckCounters rechecks) : ISubject<T>
    {
        // O(1) subscribe and dispose — the global fold inputs are the most widely shared chains there are.
        private readonly LatestValueSubject<T> buffer = new();
        private bool answered;

        /// <summary>The query behind this input, asked only whether its snapshot repeated the data before (#5388).</summary>
        public global::MeshWeaver.Graph.SyncedQueryMeshNodes? Source { get; set; }

        /// <summary><c>true</c> while this input has been asked for and has not given its first answer.</summary>
        public bool IsAwaited => !Volatile.Read(ref answered) && buffer.ObserverCount > 0;

        public void OnNext(T value)
        {
            Volatile.Write(ref answered, true);
            BeginFoldInputCommit(counters);
            try
            {
                buffer.OnNext(value);
            }
            finally
            {
                // A subscriber that throws must not leave the scope "in flight" forever — that would
                // stop every later verdict in it from being cached, silently.
                EndFoldInputCommit(counters);
            }
            // Announced only once the commit has ENDED, so a follow that re-decides on it reads the
            // new snapshot and may cache what it reads (see FollowStandingRead).
            rechecks.Snapshot(Source?.RepeatedLastSnapshot ?? false, committed);
        }

        public void OnError(Exception error) => buffer.OnError(error);

        public void OnCompleted() => buffer.OnCompleted();

        public IDisposable Subscribe(IObserver<T> observer) => buffer.Subscribe(observer);
    }

    public MeshNodeStreamCache(
        IMessageHub meshHub,
        ILogger<MeshNodeStreamCache> logger,
        MeshNodeStreamCacheOptions? options = null)
    {
        this.meshHub = meshHub;
        this.logger = logger.NeverThrowing();
        // Resolved while the mesh hub is alive; the bounds below fire later
        // (timeout == error, Doc/Architecture/TimeoutIsError).
        reportTimeout = meshHub.ServiceProvider.TimeoutTerminalReporter();
        _readRechecks = meshHub.ServiceProvider.GetService<ReadRecheckCounters>() ?? new ReadRecheckCounters();
        contentTypeRegistry = meshHub.ServiceProvider.GetService<MeshWeaver.Mesh.Services.IMeshContentTypeRegistry>();
        degradations = meshHub.ServiceProvider.GetService<ContentDegradationRegistry>();
        var onDemand = meshHub.ServiceProvider.GetService<ContentTypeOnDemandRegistration>();
        ensureRegistered = onDemand is null ? null : nodeType => onDemand.EnsureRegistered(meshHub, nodeType);
        // Plugins#7536 — the read seams register a type on demand, so a $type some converter cannot
        // resolve while the node travels to them is not a verdict yet: it is written once the
        // attempt had its time, and only if the name still does not resolve.
        if (onDemand is not null && contentTypeRegistry is not null)
            meshHub.RegisterForDisposal(contentTypeRegistry.HoldUnresolvedWarnings(
                ContentTypeOnDemandRegistration.RecordReadBudget));
        podHubAddressTypes = meshHub.ServiceProvider.GetService<MeshConfiguration>()?.StreamRoutedAddressTypes
            ?? MeshConfiguration.DefaultStreamRoutedAddressTypes;
        _releaseLane = meshHub.ServiceProvider.GetRequiredService<ReleaseLane>();
        var opts = options ?? new MeshNodeStreamCacheOptions();
        readStreamIdleExpiration = opts.ReadStreamIdleExpiration;
        readStreamSweepInterval = opts.ReadStreamSweepInterval;
        maxUnwatchedReadStreams = opts.MaxUnwatchedReadStreams;
        readStreamTrimInterval = opts.ReadStreamTrimInterval;

        // 🚨 Dedicated cache hub at a PROCESS-UNIQUE address keyed by the
        // parent mesh hub's Address Id. The `cache` address-type is declared
        // as stream-routed at static-init time in
        // MeshConfiguration.DefaultStreamRoutedAddressTypes — silo's
        // RoutingGrain sees that and dispatches via memory stream rather
        // than grain activation. The cache hub follows the Portal pattern
        // (PortalApplication.DefaultPortalConfig) and registers itself
        // with the routing service in WithInitialization so its memory-
        // stream subscription wires up before any reader subscribes.
        //
        // 🚨 Process-uniqueness is critical: if the silo's and the client's
        // cache hubs share the same address (`cache/mesh-node-cache`), both
        // subscribe to the same cluster-wide Orleans memory stream — so a
        // silo-side response to a client-initiated SubscribeRequest may be
        // delivered to the silo's cache hub instead of the client's. The
        // wrong cache hub then has no sync sub-hub for the incoming
        // DataChangedEvent's StreamId, RouteStreamMessage returns
        // request.Ignored(), and the client times out. Keying by the mesh
        // hub's Id (a per-process guid) guarantees each process's cache hub
        // gets its own memory-stream subscription. See
        // Doc/Architecture/OrleansTestRoutingPattern.md.
        var routingService = meshHub.ServiceProvider.GetRequiredService<IRoutingService>();
        var cacheAddress = new Address(MeshNodeCacheIdentity.HubAddressType, meshHub.Address.Id);
        cacheHub = meshHub.GetHostedHub(
            cacheAddress,
            config => config
                // 🚨 Process-wide INFRASTRUCTURE hub (its own `cache/{meshId}` address, never a user).
                // It MUST post as System, not the default User (MessageHubConfiguration.PostingIdentity
                // = User). Its hosted sync sub-hubs inherit this identity (SynchronizationStream
                // .WithPostingIdentity(Host.Configuration.PostingIdentity)); without it their background
                // UpdateStreamRequest posts are "User but no user" → fail the never-null AccessContext
                // guard ("hub=sync/… UpdateStreamRequest … no AccessContext") in a storm. This is the
                // FALLBACK identity only — genuine user reads/writes still carry the real user (the write
                // primitive + JsonSynchronizationStream's `isRealUser ? SwitchAccessContext(ambient) :
                // ImpersonateAsSystem()`), so per-user RLS is unaffected. Same infra identity storage
                // declares (DataSourceWithStorage: WithPostingIdentity(PostingIdentity.System)).
                .WithPostingIdentity(PostingIdentity.System)
                // 🚨 Torn down AFTER every sibling the mesh hosts (#6078). Every per-node hub and
                // every other reader the mesh hosts sits beside this hub, and its ShutDown ends each
                // held read with the disposal terminal (#5011). Disposed in the same wave as them,
                // it raced readers still mid-turn or mid-quiesce and handed each a fault for its own
                // teardown — the outgoing pod of every roll logged it at Error. Readers first, then
                // the cache they read.
                .WithTeardownAfterSiblings()
                // 🚨 Cache hub is domain-type-agnostic by design: its TypeRegistry
                // knows ONLY framework types (MeshNode, MeshNodeReference inherited
                // from the parent mesh hub) and treats MeshNode.Content as
                // JsonElement. Callers that need typed Content pass their own
                // JsonSerializerOptions through the IMeshNodeStreamCache.GetStream /
                // Update overloads; the framework converts JsonElement ↔ typed
                // Content using the caller's polymorphic resolver. This decouples
                // the process-singleton cache from every domain type a tenant
                // happens to register.
                .AddData()  // IWorkspace registration so GetEntry can build the stream handle
                // 🚨 LATE owner-response seam. A PatchDataResponse whose 2s caller window
                // (UpdateRemote's bounded wait) already closed has no pending Observe callback,
                // so HandleCallbacks lets it fall through to this typed handler — the ONLY
                // place a post-optimistic-emit verdict (above all the OwnerDisposing disposal
                // NACK) can still be observed without holding a >2s responseSubjects entry
                // (which the Quiescing leak detector would flag at teardown). Dispatch is a
                // no-op for timely responses: the caller's bounded wait already disarmed the
                // registry entry synchronously inside the callback dispatch. See
                // LatePatchResponseRegistry.
                .WithHandler<PatchDataResponse>((hub, delivery) =>
                {
                    if (delivery.Properties.TryGetValue(PostOptions.RequestId, out var rid)
                        && rid?.ToString() is { Length: > 0 } requestId)
                        hub.ServiceProvider.GetService<LatePatchResponseRegistry>()
                            ?.Dispatch(requestId, delivery.Message);
                    return delivery.Processed();
                })
                // 🚨 The OTHER half of the late seam — issue #2661. A NACK is not always a
                // PatchDataResponse: the owner's RLS refusal is a DeliveryFailure{Unauthorized}
                // posted by AccessControlPipeline ahead of the owner's action block, correlated to
                // the SAME request id. With only the handler above, such a failure arriving after
                // UpdateRemote's bounded wait closed reached nobody — HandleCallbacks found no live
                // subject, logged "No subject found for response message", and marked it processed
                // — so the caller kept an optimistic SUCCESS for a write the owner had refused.
                // HandleCallbacks still runs first, so a TIMELY failure errors the caller's pending
                // callback and that callback disarms the registry entry synchronously; the dispatch
                // here is then a no-op, exactly as for PatchDataResponse.
                .WithHandler<DeliveryFailure>((hub, delivery) =>
                {
                    if (delivery.Properties.TryGetValue(PostOptions.RequestId, out var rid)
                        && rid?.ToString() is { Length: > 0 } requestId)
                        hub.ServiceProvider.GetService<LatePatchResponseRegistry>()
                            ?.DispatchFailure(requestId, delivery.Message);
                    return delivery.Processed();
                })
                .WithInitialization(hub =>
                    hub.RegisterForDisposal(routingService.RegisterStream(hub))),
            HostedHubCreation.Always)!;

        // 🚨 Idle sweep for the per-path READ cache. Periodic and EVICTION-ONLY: each
        // tick closes entries that have been subscriber-free AND untouched for the
        // full idle window; it NEVER re-subscribes anything (re-opening is always
        // the next natural read — the same lifecycle as _updateQueues' sliding
        // expiry, which this mirrors on the read side). Disposed FIRST in Dispose()
        // so no pass starts after teardown begins.
        // 🚨 Both arms, and they do DIFFERENT jobs — see #2666. Rx rethrows a throw out of an
        // onNext delegate onto the scheduler's thread, and an unhandled exception there takes the
        // xunit runner to Environment.Exit(2): the "Passed! - Failed: 0 and a non-zero exit" shard
        // this repo has chased repeatedly. A sweep tick resolving anything from a container that is
        // going away is precisely that shape.
        //
        // The per-tick try is what keeps the sweep ALIVE: onError is TERMINAL, so handling a tick's
        // fault by letting it reach the error arm would stop idle release for the life of the
        // process — trading "threw once" for "silently stopped forever", which is worse. The error
        // arm is for the SEQUENCE's own fault, and it only logs, because there is nothing left to
        // keep alive at that point and a silent death is the thing to avoid.
        // 🚨 A constructor that FAILS part-way owns what it already acquired. The hub registration
        // below is the last statement, so a throw from any acquisition in this block (a feed whose
        // Subscribe throws synchronously) would leave the sweep and any earlier feed subscription
        // holding a cache nobody can reach or dispose. The catch releases them and RETHROWS — the
        // resolution still fails loudly; it just leaves nothing behind. Pinned by
        // ACacheWhoseHubWentDownMidConstructionHoldsNothingTest.
        try
        {
            // Flow-free: a process singleton, resolved lazily — possibly inside a request — and
            // swept for the life of the process (FlowFree).
            idleSweep = Observable.Interval(readStreamSweepInterval, FlowFree.Default)
                .Subscribe(
                    _ =>
                    {
                        try
                        {
                            ReleaseIdleReadStreams();
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex,
                                "Idle read-stream sweep threw; skipping this pass. The sweep stays "
                                + "subscribed — a tick's fault must not end it.");
                        }
                    },
                    ex => logger.LogWarning(ex,
                        "Idle read-stream sweep sequence faulted and is no longer running. Read "
                        + "streams will no longer be evicted on idle in this process."));

            // The number bound, on its own cadence: a burst opens thousands of mirrors between two
            // idle sweeps. Same rules as the idle sweep above: flow-free, evict-only, and a pass that
            // throws costs that pass only.
            boundSweep = Observable.Interval(readStreamTrimInterval, FlowFree.Default)
                .Subscribe(
                    _ =>
                    {
                        try
                        {
                            TrimUnwatchedReadStreams();
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex,
                                "Releasing unwatched read streams over the bound threw; skipping this pass.");
                        }
                    },
                    ex => logger.LogWarning(ex,
                        "The bound on unwatched read streams faulted and is no longer enforced in this "
                        + "process; they are still released on idle."));

            // Failure-state reset on the EXISTING invalidation broadcast (see the
            // changeFeedReset field doc). Optional service: minimal test fixtures
            // without AddMeshCatalog's feed registration simply have no reset seam.
            var invalidationFeed = meshHub.ServiceProvider.GetService<IMeshInvalidationFeed>();
            changeFeedReset = invalidationFeed is not null
                ? invalidationFeed.Subscribe(OnMeshChange)
                : meshHub.ServiceProvider.GetService<IMeshChangeFeed>()?.Subscribe(OnMeshChange);
            changeFeedGapReset = invalidationFeed?.Gaps.Subscribe(OnChangeFeedGap);
        }
        catch
        {
            Dispose();
            throw;
        }

        // Register full teardown on the cache hub so the cache releases ALL
        // its state at the hub's Shutdown entry (before Quiescing). The cache
        // hub owns the cache's lifetime; when the silo/mesh goes down it
        // disposes this hosted cache hub, which cancels every upstream
        // SubscribeRequest AND every per-path update-queue Concat subscription
        // the cache opened — so the leak detector sees a clean response-subjects
        // set at test-class dispose. The cache is ALSO IDisposable so the DI
        // container disposes it on container teardown; the _disposed guard
        // makes whichever fires second a no-op.
        //
        // 🚨 LAST statement of the constructor, after every resource Dispose() releases exists.
        // The cache hub can already be going down by the time it is handed back — a first-time
        // resolution overlapping a teardown makes it a LATE hub, which the owner disposes as soon
        // as its construction returns (#6078) — and a registrant added to a hub past ShutDown is
        // disposed on the spot. Registered first, that ran Dispose() while idleSweep and the
        // change-feed subscriptions were still unassigned; they were created a moment later on a
        // disposed cache, and nothing ever released them. Registered last, an early Dispose()
        // finds everything it has to release. Pinned by
        // ACacheWhoseHubWentDownMidConstructionHoldsNothingTest.
        cacheHub.RegisterForDisposal(_ => Dispose());
    }

    /// <summary>
    /// Change-feed GAP handler (see <see cref="ChangeFeedGap"/>): any path's cached failure state
    /// may now be stale and nothing will name which, so every path that HOLDS failure state — a
    /// storm-breaker negative entry, a transient-fault streak, or a terminally faulted read entry —
    /// gets the same <see cref="ResetFailureState"/> a change event would have given it.
    /// <para>Healthy live entries are untouched, exactly as on a per-path event: they are fed by
    /// the owner's sync stream, not by the change feed, so the gap did not starve them. Like
    /// <see cref="OnMeshChange"/> this only EVICTS — the next natural read re-probes; nothing is
    /// re-subscribed here.</para>
    /// </summary>
    internal void OnChangeFeedGap(ChangeFeedGap gap)
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return;
        var suspect = _negative.Keys
            .Concat(_transientStreaks.Keys)
            .Concat(_streams
                .Where(kv => kv.Value.IsValueCreated && kv.Value.Value.IsFaulted)
                .Select(kv => kv.Key))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var path in suspect)
        {
            try
            {
                ResetFailureState(path);
            }
            catch (Exception ex)
            {
                // Same rule as OnMeshChange: hygiene on the feed's publisher thread must never
                // break the publisher, and one path's fault must not keep the rest stale.
                logger.LogError(ex,
                    "MeshNodeStreamCache: failure-state reset after a change-feed gap faulted for {Path}", path);
            }
        }
        logger.LogInformation(
            "MeshNodeStreamCache: reset failure state of {Count} path(s) after change-feed gap on '{Source}' "
            + "({LostAt:O} → {ResumedAt:O})", suspect.Count, gap.Source, gap.LostAt, gap.ResumedAt);
    }

    /// <summary>
    /// Change-feed handler: a published change event for a path is authoritative
    /// proof of a real write / recycle on that path, so any cached FAILURE state
    /// for it is stale by definition — reset it (see <see cref="ResetFailureState"/>).
    /// Runs synchronously on the publisher's thread; pure dictionary ops plus
    /// disposing an already-terminated Rx subscription — no I/O, no hub post.
    /// </summary>
    private void OnMeshChange(MeshChangeEvent change)
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return;
        if (string.IsNullOrEmpty(change.Path))
            return;
        try
        {
            ResetFailureState(change.Path);
            // A committed write that is not a delete: the path exists again, so an entry opened on
            // its deleted incarnation is stale by construction — even one that has not faulted YET.
            if (change.Kind != MeshChangeKind.Deleted)
                RetireEntryOpenedOnDeletedAddress(change.Path);
        }
        catch (Exception ex)
        {
            // The feed's Subject.OnNext runs handlers synchronously on the
            // PUBLISHER's thread (a post-commit storage write / the recycle
            // operation) and an unhandled throw here would fault that pipeline
            // and starve the feed's remaining subscribers. The reset is state
            // hygiene — surface the fault loudly, never break the writer.
            logger.LogError(ex,
                "MeshNodeStreamCache: failure-state reset faulted for {Path}", change.Path);
        }
    }

    /// <summary>
    /// Gives <paramref name="path"/> a completely fresh resolution attempt:
    /// <list type="number">
    ///   <item>Drops the storm-breaker negative entry — cached error, fail count
    ///     AND backoff window (closed; counters back to zero).</item>
    ///   <item>Evicts the read entry IFF its hydration terminated with an error
    ///     (<see cref="Entry.IsFaulted"/>) — its Replay(1) would otherwise keep
    ///     replaying the stale terminal error to every future subscriber even
    ///     with the breaker cleared. A healthy live entry is left untouched: the
    ///     owner's sync stream already delivers routine updates, and tearing the
    ///     shared handle down on every post-commit broadcast would sever live
    ///     GUI subscribers.</item>
    /// </list>
    /// Same teardown as the storm-breaker's and the transient breaker's own re-probe
    /// evictions — literally the same method, <see cref="EvictFaultedEntry"/>, which
    /// DETACHES the path's upstream sync streams before it claims the entry and disposes
    /// them once the claim is won.
    ///
    /// <para>🚨 <b>This is the FOURTH faulted-entry eviction and it used to hand-roll its own
    /// teardown, disposing only the Rx hydration (#3110).</b> The prose here claimed that was
    /// safe because "a terminally errored upstream has already torn down its own keep-alive" —
    /// true only of a NotFound, which is the one fault class that disposes the stream's
    /// <c>keepAlive</c>. The class that actually matters is the TRANSIENT one — an
    /// idle-collected grain, a 60 s request timeout — where the node EXISTS and its stream
    /// stays live with the 45 s <c>HeartBeatEvent</c> running. Dropping the entry then orphans
    /// that stream in the cache hub's workspace, and BOTH reclaimers are keyed on the entry:
    /// the idle sweep ITERATES <c>_streams</c>, and <see cref="ReleaseIfUnwatched"/> — the
    /// event-driven release a terminal activity write fires (#1435/#1324) — LOOKS THE PATH UP
    /// in it. So nothing could ever reach the stream again unless that exact path was read
    /// once more. A finished <c>_Activity/compile-…</c> never is: a <c>HeartBeatEvent</c> was
    /// still routing to one 49 minutes after it succeeded, pinning its node hub and both
    /// <c>sync/</c> sub-hubs for the process lifetime, and every compile storm multiplied the
    /// set. Never re-open this by hand — the whole point of
    /// <see cref="EvictFaultedEntry"/> is that these four sites cannot drift.</para>
    ///
    /// <para>Disposing here is safe for the same reason it is safe in the other three: the
    /// detach happens FIRST, so a concurrent read builds a fresh stream and can never adopt
    /// the doomed one, and the <c>UnsubscribeRequest</c> a disposal posts carries the OLD
    /// StreamId — a mid-recycle owner cannot mistake it for its new activation's. A lost
    /// claim re-parks what it detached.</para>
    /// </summary>
    internal void ResetFailureState(string path)
    {
        var invalidatedClaim = InvalidateNegativeProbe(path);
        if (TryRemoveNegativeGeneration(path, invalidatedClaim, out var cleared))
        {
            // One line when a genuinely-suppressed storm is lifted (mirrors the
            // single "[STORM-BREAKER] suppressing" warning); routine clears stay at Debug.
            if (cleared.FailCount >= StormFailThreshold)
                logger.LogInformation(
                    "[STORM-BREAKER] Cleared '{Path}' on change-feed invalidation after {FailCount} recorded failures "
                    + "(window was open until {OpenUntil:O}) — next read re-probes fresh.",
                    path, cleared.FailCount, cleared.OpenUntil);
            else
                logger.LogDebug(
                    "MeshNodeStreamCache: cleared negative entry for {Path} on change-feed invalidation (failCount={FailCount})",
                    path, cleared.FailCount);
        }

        if (_transientStreaks.TryRemove(path, out var clearedStreak))
        {
            if (clearedStreak.FailCount > TransientGraceFailures)
                logger.LogInformation(
                    "[TRANSIENT-BREAKER] Cleared '{Path}' on change-feed invalidation after {FailCount} consecutive "
                    + "transient owner faults — next read re-probes fresh.",
                    path, clearedStreak.FailCount);
            else
                logger.LogDebug(
                    "MeshNodeStreamCache: cleared transient-fault streak for {Path} on change-feed invalidation (failCount={FailCount})",
                    path, clearedStreak.FailCount);
        }

        try
        {
            // The SHARED teardown, never a copy of it — see the remarks. EvictFaultedEntry
            // applies the same IsFaulted gate this site used to apply inline, and adds the two
            // things the copy was missing: the upstream detach + disposal (#3110) and the
            // pair-exact claim that re-parks on a lost race.
            EvictFaultedEntry(path, "invalidate");
        }
        catch (Exception ex)
        {
            // Eviction is state hygiene on the CHANGE FEED's publisher thread — a post-commit
            // storage write. It must never break the writer, and OnMeshChange's own catch logs
            // at Error, which would make a benign teardown hiccup look like a broken feed.
            logger.LogDebug(ex,
                "MeshNodeStreamCache: error evicting faulted entry for {Path} on change-feed invalidation", path);
        }
    }

    /// <summary>
    /// 🚨 <b>The one place that can say "this one never recovered" (#3645).</b> Emits one
    /// <see cref="MeshNodeContentUnresolvedException"/>-bearing record per node type this replica
    /// degraded and STILL cannot type, at the end of the cache's life.
    ///
    /// <para><b>Why here and not at the read.</b> The per-read warning
    /// (<see cref="MeshNodeContentDegradedException"/>) is emitted at an instant that cannot know
    /// whether the type registers a moment later — which is the ordinary boot race #2952 re-types
    /// live readers for. So it describes an EVENT and cannot answer the question the CI gate and
    /// <c>/health</c> both ask, which is about a STATE. The registry keeps the events;
    /// <c>Unresolved</c> re-asks the mesh-wide content-type registry about each one, by both routes
    /// <c>TryRecoverForNodeType</c> takes, and only what is still unresolvable reaches this log.
    /// A boot that read before its compile landed therefore produces nothing here.</para>
    ///
    /// <para>🚨 It runs FIRST in <see cref="Dispose"/>, before any teardown: the registry is a
    /// plain mesh-scoped record store, but the logger and the service provider are not guaranteed
    /// alive further down, and a verdict nobody can emit is the failure mode this whole gate exists
    /// to prevent (#3625). Everything is wrapped: a teardown must never fault on its own
    /// diagnostics.</para>
    ///
    /// <para>Level is <c>Warning</c>, which with a non-null exception is exactly the sink's
    /// predicate (<c>exception is not null &amp;&amp; logLevel &gt;= Warning</c>) — reaching the
    /// trace log is a property of the CALL, not of the wording.</para>
    /// </summary>
    private void ReportUnresolvedContentTypes()
    {
        try
        {
            if (degradations is null || degradations.IsEmpty)
                return;
            foreach (var degradation in degradations.Unresolved(contentTypeRegistry))
                logger.LogWarning(
                    new MeshNodeContentUnresolvedException(
                        degradation.NodeType, degradation.Discriminator, degradation.Count,
                        degradation.LastPath, degradation.Seam),
                    // 🚨 The gate's phrase stays CONTIGUOUS in one literal — see the same note on
                    // MeshNodeContentUnresolvedException's message. The guard greps this file line
                    // by line, so a split phrase retires the coupling silently.
                    "MeshNodeStreamCache: content for nodeType {NodeType} "
                    + "was NEVER resolvable on this replica — {Count} read(s) degraded and the type "
                    + "had still not registered when the mesh ended (last {Path}). This is not the "
                    + "transient boot race: the registry was re-asked just now and answered no.",
                    degradation.NodeType, degradation.Count, degradation.LastPath);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error reporting unresolved content types");
        }
    }

    /// <summary>
    /// Releases every subscription and rooted subject the cache holds. Fires
    /// when the silo/mesh goes down (cacheHub disposal) and on DI container
    /// teardown (IDisposable). Idempotent via the <see cref="_disposed"/> guard.
    /// </summary>
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
            return; // already torn down by the other disposal path

        // 0a. THE VERDICT, before anything is torn down (#3645). Everything recorded that is
        //     still unresolvable NOW never recovered, and this is the last moment anyone can say
        //     so — see ReportUnresolvedContentTypes.
        ReportUnresolvedContentTypes();

        // 0. Idle sweep FIRST — no new sweep pass may start once teardown begins
        //    (an in-flight pass is harmless: entry teardown is idempotent and the
        //    sync hubs are hosted by cacheHub, whose disposal reaps any stragglers).
        try { boundSweep?.Dispose(); }
        catch (Exception ex) { logger.LogDebug(ex, "MeshNodeStreamCache: error disposing the bound sweep"); }
        try { idleSweep.Dispose(); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error disposing idle sweep");
        }
        try { changeFeedReset?.Dispose(); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error disposing change-feed reset subscription");
        }
        try { changeFeedGapReset?.Dispose(); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error disposing change-feed gap subscription");
        }
        try { readStreamEvictions.OnCompleted(); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error completing eviction seam");
        }

        // 1. Per-path hydration: cancel the upstream SubscribeRequest so the
        //    owning node hub's response-subject is released. (The Entry's
        //    Handle is a stateless factory — it owns nothing; the HydrationSub
        //    IS the live subscription.) Without this every cache.GetStream(path)
        //    leaks a long-lived SubscribeRequest into the mesh hub's
        //    responseSubjects and the leak detector flags it at dispose. The
        //    upstream sync streams themselves are disposed with the cacheHub's
        //    workspace (they are cached there); MarkEvicted makes any straggling
        //    wrapper reference fail over instead of attaching to a dead subject.
        foreach (var (path, lazyEntry) in _streams)
        {
            if (!lazyEntry.IsValueCreated) continue;
            try
            {
                lazyEntry.Value.MarkEvicted();
                lazyEntry.Value.HydrationSub.Dispose();
                // Told, not abandoned (#5011): the upstream dies with the cache hub's workspace.
                lazyEntry.Value.EndReaders(DisposedRead(path));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex,
                    "MeshNodeStreamCache: error disposing hydration subscription for {Path}",
                    path);
            }
        }
        _streams.Clear();

        // 1b. Synced-query chains — the read side's OTHER upstream. Disposing the registry
        //     unsubscribes every connected SyncedQueryMeshNodes (releasing its provider and
        //     change-feed subscriptions on the cache hub's workspace) and CANCELS every connect
        //     still queued on the pool scheduler, so no Defer can run against this hub's scope
        //     after this point; a connect registered later is disposed as it is added. The
        //     dictionaries are reset so a straggling GetQuery cannot be handed a dead chain —
        //     it is refused at the disposed-cache guard instead.
        try { _queryConnections.Dispose(); }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error releasing synced-query connections");
        }
        _queries = System.Collections.Immutable.ImmutableDictionary<object, QueryCacheEntry>.Empty;
        _optionsWrappedQueries.Clear();

        // 2. Update queues — explicitly retire every materialized owner. An initializer that
        // overlaps this snapshot checks _disposed before handing its queue to a caller.
        foreach (var (path, lazy) in _updateQueues)
        {
            if (lazy.IsValueCreated)
                lazy.Value.Stop(new ObjectDisposedException(nameof(MeshNodeStreamCache)));
            _updateQueues.TryRemove(new KeyValuePair<string, Lazy<UpdateQueueEntry>>(path, lazy));
        }

        // 3. Permission probe cache — drop the cached (path,user,context)⇒Permission
        //    entries so nothing roots the disposed mesh's identities.
        _access.Clear();

        // 4. In-flight cross-hub write subscriptions that outlived their queue slot
        //    (awaiting a slow/lost owner PatchDataResponse). Each normally self-removes
        //    on its terminal; tear down any still pending so they don't root the disposed
        //    mesh past shutdown.
        foreach (var inflight in _inflightWrites.Keys)
        {
            try { inflight.Dispose(); } catch { /* best-effort */ }
        }
        _inflightWrites.Clear();

        // 5. Storm-breaker negative cache — drop the cached failure windows so
        //    nothing roots the disposed mesh's exceptions/identities.
        foreach (var claim in _negativeClaims.Values)
            claim.Invalidate();
        _negativeClaims.Clear();
        _negative.Clear();
        _transientStreaks.Clear();


    }

    /// <summary>
    /// Resolves the live entry for <paramref name="path"/>, creating it when absent —
    /// the same Lazy-in-ConcurrentDictionary dedup as before (factory side effects run
    /// at most once per key), now with a pin-or-recreate loop on top: <c>TryTouch</c>
    /// atomically verifies the entry is not evicted AND refreshes its sliding idle
    /// window, so a successfully returned entry cannot be idle-evicted for a full
    /// window — the caller's subsequent subscribe/write can never race the sweep. An
    /// evicted entry (idle sweep / Invalidate / storm breaker) is unlinked pair-exact
    /// (never a newer entry) and transparently re-created, exactly like a write after
    /// update-queue eviction.
    /// </summary>
    private Entry GetEntry(string path)
    {
        while (true)
        {
            // Read admission closes with the cache (#5011): an entry opened after Dispose's pass
            // would be dropped by its _streams.Clear() without its readers ever being ended.
            if (System.Threading.Volatile.Read(ref _disposed) != 0)
                throw DisposedRead(path);
            var lazy = _streams.GetOrAdd(path, p => new Lazy<Entry>(
                () => CreateEntry(p), LazyThreadSafetyMode.ExecutionAndPublication));
            var entry = lazy.Value;
            if (System.Threading.Volatile.Read(ref _disposed) != 0)
            {
                // The factory was already running when Dispose began, so Dispose's pass may have
                // missed it. Retire it the way Dispose retires every other entry. MarkEvicted is the
                // claim: an entry Dispose already ended answers false and is left alone.
                if (entry.MarkEvicted())
                {
                    _streams.TryRemove(new KeyValuePair<string, Lazy<Entry>>(path, lazy));
                    try { entry.HydrationSub.Dispose(); }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex,
                            "MeshNodeStreamCache: error disposing hydration subscription for {Path}", path);
                    }
                    entry.EndReaders(DisposedRead(path));
                }
                throw DisposedRead(path);
            }
            // A recreate whose change event landed while this entry's factory was still running found
            // the Lazy not yet created (RetireEntryOpenedOnDeletedAddress cannot block the change-feed
            // publisher on lazy.Value) and left a mark on it instead (#8957). Without this check the
            // entry would be published flagged OpenedOnDeletedAddress, unresolved and unfaulted, with
            // nothing left to retire it, and the deleted incarnation's late "no node found" would end
            // every reader attached to it. Every reader — the factory's own caller first — passes here.
            if (_recreatedDuringConstruction.TryGetValue(lazy, out _) && IsStaleDeletedIncarnation(entry))
            {
                RetireStaleDeletedIncarnation(path, lazy);
                continue;
            }
            if (entry.TryTouch())
                return entry;
            _streams.TryRemove(new KeyValuePair<string, Lazy<Entry>>(path, lazy));
        }
    }

    /// <summary>
    /// An entry opened on the path's deleted incarnation that has neither delivered a node nor received
    /// its terminal — the only entry a recreate retires (see <see cref="RetireEntryOpenedOnDeletedAddress"/>).
    /// </summary>
    private static bool IsStaleDeletedIncarnation(Entry entry) =>
        entry.OpenedOnDeletedAddress && !entry.IsResolved && !entry.IsFaulted;

    /// <summary>
    /// Read entries whose factory was still running when a non-delete change for their path was
    /// published (#8957) — the recreate <see cref="RetireEntryOpenedOnDeletedAddress"/> could not apply
    /// to an entry not yet built. Weakly keyed: a mark dies with its Lazy.
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Lazy<Entry>, object>
        _recreatedDuringConstruction = new();

    private static readonly object RecreateMark = new();

    /// <summary>Test seam: runs inside <c>CreateEntry</c> after the upstream opened, before the
    /// factory returns — the window in which a change event finds the entry's Lazy not yet created.</summary>
    internal Action<string>? EntryFactoryOpenedForTest { get; set; }

    /// <summary>Test seam: runs when an entry's hydration raises its terminal, before it is forwarded to
    /// (or withheld from) the readers (#8962).</summary>
    internal Action<string>? HydrationTerminalForTest { get; set; }

    /// <summary>Test seam: runs once a retirement has claimed a stale entry and before it tears it down —
    /// the window in which the deleted incarnation's terminal used to reach the readers first (#8962).</summary>
    internal Action<string>? RetirementClaimedForTest { get; set; }

    /// <summary>Test seams: run on a retired reader's lane right before and right after it re-attaches to
    /// the path's current entry — the window in which a cache disposal used to hand the reader its
    /// terminal off the release lane (#8962).</summary>
    internal Action<string>? ReattachStartingForTest { get; set; }

    /// <inheritdoc cref="ReattachStartingForTest"/>
    internal Action<string>? ReattachDoneForTest { get; set; }

    /// <summary>The terminal a read of <paramref name="path"/> receives once the cache is disposed.</summary>
    private static ObjectDisposedException DisposedRead(string path) =>
        new(nameof(MeshNodeStreamCache),
            $"The mesh-node cache was disposed; the read of '{path}' ended with it.");

    private Entry CreateEntry(string p)
    {
        logger.LogDebug("MeshNodeStreamCache: opening shared stream for {Path}", p);
        var negativeClaim = BeginNegativeProbe(p);
        try
        {
            // Read BEFORE the upstream opens: an address whose delete is not yet superseded by a
            // committed recreate can only answer this entry with its deleted incarnation's verdict
            // (see RetireEntryOpenedOnDeletedAddress). 🚨 The UNSUPERSEDED tombstone, never the
            // pipeline's "gone for good" (IAddressTombstones.IsDeleted): that one already answers no
            // while a recreate is admitted but not committed, and a read opened in that window still
            // has its route decided "no node found" against the absent row — so it, too, belongs to
            // the deleted incarnation and must be retired by the recreate's commit. Optional — a mesh
            // without tombstones flags nothing.
            var openedOnDeletedAddress =
                meshHub.ServiceProvider.GetService<RecentlyDeletedRegistry>() is { } recentlyDeleted
                    ? recentlyDeleted.IsRecentlyDeleted(p)
                    : meshHub.ServiceProvider.GetService<IAddressTombstones>()?.IsDeleted(p) == true;
            // 🚨 Bypass the cache when opening our OWN upstream — otherwise
            // GetMeshNodeStream(workspace, path) auto-redirects back into the
            // cache and we'd recurse forever waiting for ourselves. Use the
            // dedicated CACHE HUB's workspace so the SubscribeRequest's Sender
            // is `cache/mesh-node-cache` — a static stream-routed address the
            // silo's RoutingGrain delivers responses to via memory stream.
            var handle = cacheHub.GetWorkspace().GetMeshNodeStreamBypassCache(p);
            // Replay(1) + eager .Connect() under the sanctioned cache identity:
            // the upstream SubscribeRequest opens ONCE under
            // MeshNodeCacheIdentity.Address ("cache/mesh-node-cache"). The cache
            // is process-wide infrastructure serving every reader (routing,
            // NodeType activation, path-resolution, etc.) — none of them know
            // which user triggered the read, and the cache emission fans out
            // to subscribers who each apply their own AccessContext at
            // consumption time (this read is system-internal, not
            // user-attributable).
            //
            // The cache identity is granted ONLY Permission.Read by
            // SecurityService — it cannot Create / Update / Delete. Tests in
            // MeshWeaver.Security.Test/MeshNodeCacheIdentityTest verify that
            // writes under this identity are properly denied, so the narrow
            // grant survives future refactors.
            //
            // Why not ImpersonateAsSystem: system-security grants Permission.All
            // unconditionally, which is broader than the cache needs. The
            // dedicated identity narrows the bypass to exactly Read on the
            // cache's hydration path.
            // Why not ImpersonateAsHub(meshHub): stamps the mesh hub's own
            // address (mesh/{guid}) as the principal, but no AccessAssignment
            // grants that principal access to partition nodes — owners' RLS
            // would deny with "user 'mesh/{guid}' lacks Read permission".
            //
            // Eager hydration (vs AutoConnect(1)) keeps the upstream alive for
            // the ENTRY's lifetime — no per-consumer RefCount churn on the
            // upstream, identity captured deterministically at entry-creation
            // rather than at first random consumer. The entry's lifetime is
            // itself bounded: the idle sweep releases it (closing this
            // subscription AND the underlying sync stream) once the path has
            // had no subscriber and no read/write hit for the idle window —
            // the next read transparently re-runs this factory.
            // Build the cached subject explicitly so we can wrap it with
            // Subject.Synchronize — RX subjects are NOT threadsafe across
            // multiple producers (and even with one producer, race between
            // OnNext and Subscribe can be observed). Subject.Synchronize
            // gives a single per-subject gate that the framework relies on.
            var inner = new System.Reactive.Subjects.ReplaySubject<MeshNode>(1);
            var synced = System.Reactive.Subjects.Subject.Synchronize(inner);
            var accessService = meshHub.ServiceProvider.GetService<AccessService>();

            // Subscribe the upstream handle DIRECTLY to the shared subject — NO retry, NO Delay.
            // The old missing-node retry looped `Observable.Empty().Delay(200ms).Repeat()` up to
            // 30× on a transient "No node found" path-resolution lag; each Repeat re-ran the whole
            // SubscribeRequest round-trip, so under load it burned tens of seconds of dead air per
            // reader (the frozen-compile symptom: 30 × ~1.4s ≈ 42s). Reads are reactive end-to-end
            // — the handle replays the node the instant it resolves; a genuinely missing node
            // propagates OnError to subscribers immediately rather than after a polling budget.
            //
            // The hydration's TERMINAL goes through HydrationTerminal, never straight into the subject:
            // a retirement that has claimed the entry owns its readers' ending (#8962).
            var hydrationTerminal = new HydrationTerminal(synced);
            var hydration = System.Reactive.Observer.Create<MeshNode>(
                synced.OnNext,
                error =>
                {
                    HydrationTerminalForTest?.Invoke(p);
                    hydrationTerminal.Forward(System.Reactive.Notification.CreateOnError<MeshNode>(error));
                },
                () =>
                {
                    HydrationTerminalForTest?.Invoke(p);
                    hydrationTerminal.Forward(System.Reactive.Notification.CreateOnCompleted<MeshNode>());
                });
            IDisposable hydrationSub;
            if (accessService is not null)
            {
                using (accessService.SwitchAccessContext(MeshNodeCacheIdentity.Context))
                    hydrationSub = ((IObservable<MeshNode>)handle).Subscribe(hydration);
            }
            else
            {
                hydrationSub = ((IObservable<MeshNode>)handle).Subscribe(hydration);
            }
            // Storm-breaker bookkeeping: a lightweight second observer on the SAME
            // ReplaySubject (opens NO additional upstream). A node that actually
            // RESOLVED (non-null) ⇒ clear any negative-cache entry; terminal error ⇒
            // record the failure + grow the backoff via RecordNegative. Composed with
            // hydrationSub so both tear down together on eviction / mesh disposal.
            //
            // 🚨 Clear ONLY on a non-null resolution. A missing-node read can emit a
            // transient null/empty snapshot BEFORE its NotFound OnError; counting that
            // null as "resolved" wiped the negative entry every re-probe, so the next
            // OnError's FailCount reset to 1 and the backoff never grew past the 2 s
            // base — the path re-probed every ~2–4 s forever instead of decaying to the
            // 5 min cap (the prod `_Activity` / missing-node NotFound resubscribe storm
            // that saturated the action block and tripped the liveness probe). A real
            // resolution is a non-null node; nothing else clears the breaker.
            //
            // 🚨 Record ONLY a genuine missing-node failure — never a TRANSIENT owner miss.
            // A per-node grain that Orleans idle-collected answers the next read's
            // SubscribeRequest with a transient reactivation reject ("Forwarding failed …
            // to invalid activation. Rejecting now.") or a 60 s request timeout. Poisoning
            // the negative cache with THAT made the storm-breaker replay the raw Orleans
            // reject to every reader for the backoff window AND refuse to re-probe the grain
            // that already reactivated — so navigating to a just-idle page crashed until a
            // manual reload outlasted the window. The node exists; it is momentarily
            // unreachable. Forward the error to THIS subscriber (its caller / the area's
            // transient classifier retries) but leave the cache clean so the very next read
            // re-probes the fresh activation. Symmetric with the write path (see the
            // [UpdateQueue] FAILED branch), which already guards RecordNegative the same way.
            // Store the disposal on the Entry so the mesh hub's pre-Quiescing
            // disposal hook (registered in the ctor) can cancel it — and so the
            // idle sweep can close it when the path goes quiet. Without this,
            // every cache.GetStream(path) leaks a long-lived SubscribeRequest
            // into the mesh hub's responseSubjects and the test base's leak
            // detection flags it at dispose. The bookkeeping observer is attached
            // AFTER the Entry exists so a terminal error can flag the entry as
            // FAULTED (its ReplaySubject then holds an OnError terminal that
            // every later subscriber would replay) — the change-feed invalidation
            // reset (ResetFailureState) evicts exactly those entries. ReplaySubject
            // replays a terminal to late subscribers, so an error landing between
            // the hydration subscribe above and this attach is still observed.
            var disposal = new System.Reactive.Disposables.CompositeDisposable(hydrationSub);
            var entry = new Entry(handle, inner.AsObservable(), disposal, synced, hydrationTerminal)
            {
                OpenedOnDeletedAddress = openedOnDeletedAddress,
            };
            var bookkeeping = inner.AsObservable().Subscribe(
                node =>
                {
                    if (node is not null)
                    {
                        entry.MarkResolved();
                        TryRemoveNegativeGeneration(p, negativeClaim, out _);
                        CompleteNegativeProbe(p, negativeClaim);
                        _transientStreaks.TryRemove(p, out _);
                    }
                },
                ex =>
                {
                    entry.MarkFaulted();
                    if (IsMissingNodeFailure(ex))
                    {
                        if (!TryRecordNegative(p, ex, negativeClaim))
                            CompleteNegativeProbe(p, negativeClaim);
                    }
                    // Everything that is NOT a genuine missing node stays out of the negative
                    // cache (the node exists — see IsTransientOwnerFailure), but a STREAK of
                    // failures is the poisoned-activation loop; record it so re-probes back off
                    // past the grace.
                    //
                    // 🚨 The `else` is deliberately unconditional, not `else if
                    // (IsTransientOwnerFailure(ex))`. EVERY fault must land in exactly one
                    // breaker, because the faulted-entry guard in GetStreamRaw now re-probes any
                    // entry the breakers left unwindowed — an error class recorded by NEITHER
                    // breaker would re-probe once per read with no bound at all. That
                    // "un-broker'd" bucket is also what wedged memex on 2026-07-23 (an Npgsql
                    // connect failure fell through both predicates and replayed forever until a
                    // manual recycle); the classifier grew a marker list to plug that ONE class,
                    // and this closes the bucket in general. The transient breaker is the right
                    // home: its grace keeps the "clean cache, instant re-probe" contract for the
                    // first TransientGraceFailures faults of ANY class, then bounds a persistent
                    // one at ≤ TransientMaxCooldown. A successful read or a change-feed
                    // invalidation clears it immediately, exactly as before.
                    else
                    {
                        CompleteNegativeProbe(p, negativeClaim);
                        RecordTransient(p, ex);
                    }
                },
                () => CompleteNegativeProbe(p, negativeClaim));
            disposal.Add(bookkeeping);
            disposal.Add(System.Reactive.Disposables.Disposable.Create(
                () => CompleteNegativeProbeUnlessRetained(p, negativeClaim)));
            EntryFactoryOpenedForTest?.Invoke(p);
            return entry;
        }
        catch
        {
            CompleteNegativeProbe(p, negativeClaim);
            throw;
        }
    }

    /// <summary>
    /// The per-path shared read view handed to every consumer: a COLD wrapper that, at
    /// subscription time, pins the CURRENT live entry — registering on its subscriber
    /// refcount so the idle sweep can never release a stream that is actually being
    /// observed — and relays the entry's Replay(1) hydration. Unsubscribing releases
    /// the refcount and restarts the idle window. A wrapper reference held across an
    /// idle release transparently re-opens the path on its next subscription: the
    /// subscribe IS a read, exactly like a write after update-queue eviction.
    /// <para>A reader whose entry is RETIRED (<see cref="RetireEntryOpenedOnDeletedAddress"/>) is
    /// moved to the path's current entry instead of being ended: the retirement is the cache
    /// replacing an upstream that belonged to a deleted incarnation, not an answer about the node.</para>
    /// </summary>
    private IObservable<MeshNode> SharedView(string path) =>
        Observable.Create<MeshNode>(observer =>
        {
            var link = new SerialDisposable();
            Attach(path, observer, link, reattach: false);
            return link;
        });

    /// <summary>
    /// Installs one attachment attempt into <paramref name="link"/>. 🚨 The attempt's slot goes into
    /// the link BEFORE the attachment subscribes: a retirement can reach the new attachment while
    /// <see cref="AttachToCurrentEntry"/> is still running and install its successor; were the link
    /// assigned from the return value, that late assignment would dispose the successor (the live
    /// reader) and keep the retired attachment. Each attempt fills only its own slot, and a slot the
    /// link already replaced disposes its attachment the moment it is filled.
    /// </summary>
    /// <param name="reattach">True when a RETIRED reader is being moved (off the retiring turn, on its
    /// own lane); false for the reader's own subscribe call.</param>
    private void Attach(string path, IObserver<MeshNode> observer, SerialDisposable link, bool reattach)
    {
        var slot = new SingleAssignmentDisposable();
        link.Disposable = slot;
        slot.Disposable = AttachToCurrentEntry(path, observer, link, reattach);
    }

    /// <summary>
    /// One attachment of <paramref name="observer"/> to the path's CURRENT entry (see
    /// <see cref="SharedView"/>). <paramref name="link"/> holds the attachment; a retired entry
    /// replaces it with a new one, and disposing the link ends whichever is current.
    /// </summary>
    private IDisposable AttachToCurrentEntry(string path, IObserver<MeshNode> observer, SerialDisposable link, bool reattach)
    {
        while (true)
        {
            Entry entry;
            try
            {
                entry = GetEntry(path); // pins: live entry, idle window refreshed
            }
            catch (ObjectDisposedException disposed) when (reattach)
            {
                // 🚨 A RETIRED reader moved after the cache was disposed (#8962). The cache's teardown is
                // a forced end, and the retirement may have moved several readers at once, each on its own
                // lane: told inline here, their terminals ran CONCURRENTLY — the lock-order deadlock the
                // release lane exists to prevent for a consumer composing two node reads (review of
                // #7589). So the refusal goes down the release lane, one terminal at a time, and the
                // returned subscription cancels it if the reader leaves first.
                return _releaseLane.Refuse<MeshNode>(() => disposed).Subscribe(
                    _ => { },
                    error =>
                    {
                        try { observer.OnError(error); }
                        catch (Exception thrown)
                        {
                            logger.LogWarning(thrown,
                                "MeshNodeStreamCache: a reader of {Path} threw while receiving its terminal ({What})",
                                path, error.Message);
                        }
                    });
            }
            catch (ObjectDisposedException disposed)
            {
                // A read that arrives after the cache is disposed is told so (#5011) — inline, inside
                // the reader's own subscribe call.
                observer.OnError(disposed);
                return System.Reactive.Disposables.Disposable.Empty;
            }
            // Between GetEntry's pin and this refcount registration the sweep
            // cannot idle-evict (the pin just reset the window), but a FORCED
            // eviction (node delete / storm breaker) can still land — loop and
            // re-resolve; a fresh entry cannot be evicted before we register.
            if (!entry.TryAddSubscriber())
                continue;
            IDisposable sub;
            // Set when this reader unsubscribes, so a notification still on its way to the pool is
            // not delivered to an observer that has already left.
            var detached = 0;
            // 🚨 EVERY notification after the reader's own subscribe call reaches it OFF the turn
            // that produced it, in order, on the reader's own lane (#8057, the data half of #7548).
            //
            // A value arrives on the stream's own sync/{id} hub, inside SynchronizationStream
            // .UpdateStream → SetCurrent → Store.OnNext, and BEFORE that hub has opened its gate
            // (OpenGate runs after the fan-out). The entry's subject relays it to every reader in
            // turn, on that thread. So one reader whose OnNext did not return held every later
            // reader of the path untold, held the hub at Starting with its gate closed, and queued
            // every later frame, every write and the hub's ShutdownRequest behind the turn.
            // Production: memex, sync/Zz9… at Executing(DataChangedEvent, 5067432ms) with 31 turns
            // queued, until the pod's shutdown drain gave up on it. The terminal had already been
            // moved off that turn (#7548); the values had not.
            //
            // The lane is an ObserveOn over a per-reader subject: it keeps this reader's order (one
            // drain at a time) and runs it on the pool, so the producing turn returns at once and a
            // reader that blocks holds only itself. The values a reader is handed INSIDE its own
            // Subscribe call — the Replay(1) hydration, on the subscribing thread — stay inline,
            // exactly as before, so a reader still holds the current node when its subscribe
            // returns.
            //
            // Order across that switch: the entry's ReplaySubject hands this reader's notifications
            // to ONE scheduled observer, drained by one thread at a time, so inline and lane
            // deliveries never overlap within a drain. But a live value can be drained to the lane
            // by the producing thread and a LATER one drained by the subscribing thread before its
            // Subscribe returns (review of #8061). So the switch is one-way: once anything has gone
            // to the lane, everything after it goes to the lane too, behind it.
            var lane = new Subject<System.Reactive.Notification<MeshNode>>();
            var subscribingThread = Environment.CurrentManagedThreadId;
            var subscribing = 1;
            var laned = 0;

            // A reader that throws from ANY of its callbacks is named, never allowed to escape. On
            // the lane an escaping throw ends ObserveOn's drain inside a pool task, where it becomes
            // an unobserved task exception: nothing logs it, and this reader's lane is gone with it
            // (measured with the guard removed: the host survives, the throw leaves no trace). Every
            // arm goes through this one guard, so none can be left out.
            void Notify(string what, Action deliver)
            {
                try { deliver(); }
                catch (Exception thrown)
                {
                    logger.LogWarning(thrown,
                        "MeshNodeStreamCache: a reader of {Path} threw while receiving {What}; "
                        + "the other readers of the path are still told", path, what);
                }
            }

            void DeliverValue(MeshNode value) => Notify("a value", () => observer.OnNext(value));

            void DeliverTerminal(Exception error)
            {
                if (Volatile.Read(ref detached) != 0)
                    return;
                Notify($"its terminal ({error.Message})", () => observer.OnError(error));
            }

            // Runs on the reader's lane, off the producing turn, one notification at a time.
            //
            // 🚨 The TERMINAL is delivered in isolation (#5011): the entry's subject fans an error
            // out by calling each reader in turn, and a reader that throws from OnError (one
            // subscribed with no error handler rethrows) would abort that loop, leaving every
            // reader after it subscribed to a subject nothing writes again — the silent corpse
            // EndReaders exists to prevent. The throwing reader is named, not swallowed. It is
            // ordered behind every value the reader was handed before it, because it travels the
            // same lane.
            //
            // 🚨 A FORCED end goes down the shared release lane (review of #7589). The cache's
            // teardown ends every reader of every path in ONE sweep; delivered from each reader's
            // own lane those terminals would run CONCURRENTLY, and a consumer composing two node
            // reads would then take them on two threads at once — the Rx gate lock-order deadlock
            // ReleaseLane exists to prevent. On the release lane they run one at a time. Upstream
            // faults stay on the reader's own lane: one stream raises one, and a reader that blocks
            // in its error path must hold only itself, never the mesh's lane.
            void Dispatch(System.Reactive.Notification<MeshNode> notification)
            {
                if (Volatile.Read(ref detached) != 0)
                    return;
                switch (notification.Kind)
                {
                    case System.Reactive.NotificationKind.OnNext:
                        DeliverValue(notification.Value);
                        return;
                    case System.Reactive.NotificationKind.OnCompleted:
                        Notify("its completion", observer.OnCompleted);
                        return;
                    // A RETIRED entry is not an answer: move this reader to the current entry.
                    // Already off the retiring turn (the change feed's publisher), which matters
                    // because the attachment may open a fresh upstream, i.e. post a SubscribeRequest.
                    case System.Reactive.NotificationKind.OnError when notification.Exception is ReadEntryRetiredException:
                        ReattachStartingForTest?.Invoke(path);
                        Attach(path, observer, link, reattach: true);
                        ReattachDoneForTest?.Invoke(path);
                        return;
                    case System.Reactive.NotificationKind.OnError when notification.Exception is { } error:
                        if (entry.EndedByForce)
                            _releaseLane.Refuse<System.Reactive.Unit>(() => error).Subscribe(_ => { }, _ => DeliverTerminal(error));
                        else
                            DeliverTerminal(error);
                        return;
                }
            }

            var laneSub = lane.ObserveOn(TaskPoolScheduler.Default)
                .Subscribe(notification => Dispatch(notification));
            try
            {
                sub = entry.Replay.Subscribe(
                    value =>
                    {
                        if (Volatile.Read(ref subscribing) == 1
                            && Volatile.Read(ref laned) == 0
                            && Environment.CurrentManagedThreadId == subscribingThread)
                        {
                            DeliverValue(value);
                            return;
                        }
                        Volatile.Write(ref laned, 1);
                        lane.OnNext(System.Reactive.Notification.CreateOnNext(value));
                    },
                    error => lane.OnNext(System.Reactive.Notification.CreateOnError<MeshNode>(error)),
                    () => lane.OnNext(System.Reactive.Notification.CreateOnCompleted<MeshNode>()));
            }
            catch
            {
                laneSub.Dispose();
                entry.RemoveSubscriber();
                throw;
            }
            Volatile.Write(ref subscribing, 0);
            return System.Reactive.Disposables.Disposable.Create(() =>
            {
                Volatile.Write(ref detached, 1);
                sub.Dispose();
                laneSub.Dispose();
                // Refcount release ALSO restarts the idle window — "idle" is
                // measured from the last unsubscribe, never mid-subscription.
                entry.RemoveSubscriber();
            });
        }
    }

    /// <summary>
    /// One idle-sweep pass over the read cache: releases every entry whose shared
    /// stream has had NO live subscriber and NO read/write hit for the full idle
    /// window. Release = close the hydration subscription AND dispose the path's
    /// upstream sync streams (posting <c>UnsubscribeRequest</c> to the owner — the
    /// owner-side mirror unsubscribes and the 45s heartbeat dies), then drop the
    /// entry so the NEXT read transparently re-opens. 🚨 CLOSES ONLY — never
    /// re-subscribes (2026-06-08 rule; same discipline as the storm breaker).
    ///
    /// <para>The detach-then-mark protocol guarantees a mid-release concurrent read
    /// can neither adopt a doomed upstream nor lose a live subscription:</para>
    /// <list type="number">
    ///   <item>Advisory idle pre-check (<see cref="Entry.IsIdleCandidate"/>).</item>
    ///   <item>DETACH the path's upstream sync streams from the cacheHub workspace —
    ///     from this instant a concurrent read/write builds a FRESH upstream and can
    ///     no longer adopt a detached instance; the current entry's hydration stays
    ///     attached and live.</item>
    ///   <item>Authoritative <see cref="Entry.TryMarkIdleEvicted"/> under the entry
    ///     gate. LOST (a reader pinned/subscribed since the pre-check) ⇒ re-park the
    ///     detached streams (they stay live for the entry) and skip — the entry
    ///     survives untouched.</item>
    ///   <item>WON ⇒ nothing is attached (the refcount was zero for the whole
    ///     window): unlink the entry pair-exact, dispose the hydration subscription
    ///     FIRST (so upstream teardown can never surface into the storm-breaker
    ///     negative cache), then dispose the detached upstreams.</item>
    /// </list>
    /// </summary>
    private void ReleaseIdleReadStreams()
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            foreach (var (path, lazy) in _streams)
                TryReleaseUnwatched(path, lazy, readStreamIdleExpiration, "idle");
            foreach (var path in _updateQueues.Keys)
                TryReleaseUpdateQueue(path, UpdateQueueSlidingExpiration);
        }
        catch (Exception ex)
        {
            // Never let a sweep fault kill the interval subscription silently — the
            // leak would quietly return. Log loudly; the next tick runs a fresh pass.
            logger.LogError(ex, "MeshNodeStreamCache: idle read-stream sweep failed");
        }
    }

    /// <summary>
    /// Releases the least recently used UNWATCHED read entries beyond
    /// <see cref="MeshNodeStreamCacheOptions.MaxUnwatchedReadStreams"/>, through the same protocol as
    /// the idle sweep, so a reader that arrives meanwhile keeps its entry and the next read of a
    /// released path opens a fresh one.
    ///
    /// <para>Never released here: a watched entry, which the bound does not count either, because its
    /// readers bound it; one used within the last
    /// <see cref="MeshNodeStreamCacheOptions.ReadStreamTrimInterval"/>; and one whose path has an update
    /// queue, because an in-flight write uses the entry's upstream without subscribing to it. The last
    /// two do count: they take up room for reuse and keep the ordinary window.</para>
    ///
    /// <para>The queue check below needs no lock of its own. A write registers its queue BEFORE it pins
    /// the entry (<see cref="GetEntry"/>), so a queue this pass did not see yet belongs to a write whose
    /// pin comes later. That pin either refreshes the last use, which the evict decision re-reads under
    /// the entry's gate, or finds the entry evicted and opens a fresh one.</para>
    /// </summary>
    /// <returns>How many entries were released.</returns>
    internal int TrimUnwatchedReadStreams()
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0 || _streams.Count <= maxUnwatchedReadStreams)
            return 0;
        var unwatched = _streams
            .Where(kv => kv.Value.IsValueCreated)
            .Select(kv => (Path: kv.Key, Lazy: kv.Value, Since: kv.Value.Value.UnwatchedSince))
            .Where(e => e.Since is not null)
            .OrderBy(e => e.Since)
            .ToList();
        var excess = unwatched.Count - maxUnwatchedReadStreams;
        var released = 0;
        foreach (var (path, lazy, _) in unwatched)
        {
            if (released >= excess)
                break;
            if (!_updateQueues.ContainsKey(path)
                && TryReleaseUnwatched(path, lazy, readStreamTrimInterval, "over the bound"))
                released++;
        }
        if (released > 0)
            logger.LogDebug(
                "MeshNodeStreamCache: released {Released} unwatched read stream(s) over the bound of {Bound}",
                released, maxUnwatchedReadStreams);
        return released;
    }

    /// <summary>
    /// The detach-then-mark release protocol, shared by the timed idle sweep and the event-driven
    /// <see cref="ReleaseIfUnwatched"/>. The ONLY difference between the two callers is
    /// <paramref name="idleWindow"/> — the sweep waits out the ten-minute heuristic, a caller that
    /// KNOWS the node is final passes <see cref="TimeSpan.Zero"/>. The zero-subscriber guard is the
    /// same atomic one in both cases, so a live reader can never lose its subscription to either.
    /// </summary>
    /// <returns>True when this call claimed the entry and tore it down.</returns>
    private bool TryReleaseUnwatched(string path, Lazy<Entry> lazy, TimeSpan idleWindow, string reason)
    {
        if (!lazy.IsValueCreated)
            return false;
        var entry = lazy.Value;
        if (!entry.IsIdleCandidate(idleWindow))
            return false;

        var detached = entry.Handle.DetachUpstreams();
        if (!entry.TryMarkIdleEvicted(idleWindow))
        {
            // Lost the race — a consumer pinned the entry between the
            // pre-check and the mark. Hand the upstreams back; the entry
            // keeps serving them. (A later write may open a fresh upstream
            // alongside — the same benign divergence a change-feed evict
            // produces; both are reaped on the eventual release.)
            entry.Handle.ReparkUpstreams(detached);
            return false;
        }

        _streams.TryRemove(new KeyValuePair<string, Lazy<Entry>>(path, lazy));
        var upstreamReleased = TearDownEntry(path, entry, detached);
        logger.LogDebug(
            "MeshNodeStreamCache: released {Reason} read stream for {Path} (upstreams disposed: {Count})",
            reason, path, detached.Count);
        readStreamEvictions.OnNext(new ReadStreamEviction(path, upstreamReleased, reason));
        return true;
    }

    /// <inheritdoc />
    public bool ReleaseIfUnwatched(string path)
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return false;
        if (!_streams.TryGetValue(path, out var lazy))
            return false;
        try
        {
            // TimeSpan.Zero, not a shortened idle window: the CALLER supplied the event that makes
            // the entry provably dead (a terminal ActivityLog status), so there is no heuristic left
            // to wait out. Everything that protects the sweep still applies verbatim.
            return TryReleaseUnwatched(path, lazy, TimeSpan.Zero, "final");
        }
        catch (Exception ex)
        {
            // Releasing a warm cache entry is an optimisation, never a correctness step: the idle
            // sweep will get to it. Never fail the write that reported the terminal status.
            logger.LogDebug(ex, "MeshNodeStreamCache: releasing final read stream for {Path} failed", path);
            return false;
        }
    }

    /// <summary>
    /// Tears down an already-evicted, unlinked entry: disposes the hydration +
    /// storm-breaker bookkeeping FIRST (so upstream disposal can never surface a
    /// teardown error into the negative cache and poison the next natural read),
    /// then disposes the detached upstream sync streams — closing the
    /// SubscribeRequest at the owner and stopping the client-side heartbeat.
    /// Returns true when at least one upstream sync stream was disposed.
    /// </summary>
    private bool TearDownEntry(string path, Entry entry, IReadOnlyList<ISynchronizationStream> detached)
    {
        try
        {
            entry.HydrationSub.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex,
                "MeshNodeStreamCache: error disposing hydration subscription for {Path}", path);
        }
        var released = false;
        foreach (var stream in detached)
        {
            try
            {
                stream.Dispose();
                released = true;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex,
                    "MeshNodeStreamCache: error disposing upstream sync stream for {Path}", path);
            }
        }
        return released;
    }

    /// <summary>
    /// Drops the path's TERMINALLY-ERRORED read entry so the next resolution re-probes the owner
    /// for real. The single teardown behind all three re-probe triggers — the storm breaker's
    /// window expiry, the transient breaker's, and the faulted-entry guard — so they cannot drift.
    ///
    /// <para>🚨 It must detach the UPSTREAM, not just the cache entry. The poison is TWO layers
    /// deep: the cache's <c>Entry</c> holds the terminal on its <c>Replay(1)</c>, and the
    /// cacheHub WORKSPACE holds the errored <c>ISynchronizationStream</c> in its own
    /// <c>(owner, reference, identity)</c> cache. Dropping only the entry re-creates a fresh
    /// entry over the SAME dead stream — no <c>SubscribeRequest</c> is ever posted, and the
    /// reader gets the identical exception instance back. That is why the memex-cloud probes
    /// kept returning the byte-identical request id (#1202), and why the breakers' own
    /// "re-probe" branches only ever grew their backoff instead of reaching the owner.</para>
    ///
    /// <para>The protocol is the idle sweep's, for the same reason: DETACH first, so from that
    /// instant a concurrent read builds a FRESH stream (new StreamId) and can no longer adopt
    /// the doomed one; then CLAIM the entry pair-exact; only the winner tears down. This is what
    /// makes disposing safe here — the earlier "never dispose the upstream on a re-probe" rule
    /// guarded against disposing a stream the fresh subscribe could still adopt, which detaching
    /// first makes impossible (the <c>UnsubscribeRequest</c> carries the OLD StreamId). A loser
    /// re-parks what it detached, so a stream belonging to someone else's fresh entry is never
    /// disposed.</para>
    ///
    /// <para>Only a FAULTED entry qualifies. A healthy live entry is never torn down — the same
    /// rule <see cref="ResetFailureState"/> follows: a breaker record can outlive the fault that
    /// wrote it (the write path records too), and severing live GUI subscribers over a stale
    /// counter would be a regression, not a fix.</para>
    /// </summary>
    /// <returns>True when this caller claimed and tore the entry down.</returns>
    private bool EvictFaultedEntry(string path, string reason)
    {
        if (!_streams.TryGetValue(path, out var lazy) || !lazy.IsValueCreated || !lazy.Value.IsFaulted)
            return false;

        var stale = lazy.Value;
        IReadOnlyList<ISynchronizationStream> detached;
        try
        {
            detached = stale.Handle.DetachUpstreams();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error detaching upstreams for {Path}", path);
            detached = [];
        }

        // Pair-exact: never unlink an entry a concurrent reader has already replaced.
        if (!_streams.TryRemove(new KeyValuePair<string, Lazy<Entry>>(path, lazy)))
        {
            // Lost the claim — the detach above may have taken the WINNER's fresh stream with it
            // (DetachRemoteStreams scans by (owner, reference) across identities). Hand everything
            // back; the workspace re-owns the lifetime and the winner's probe keeps running.
            try { stale.Handle.ReparkUpstreams(detached); }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "MeshNodeStreamCache: error re-parking upstreams for {Path}", path);
            }
            return false;
        }

        stale.MarkEvicted();
        var released = TearDownEntry(path, stale, detached);
        readStreamEvictions.OnNext(new ReadStreamEviction(path, released, reason));
        logger.LogDebug(
            "MeshNodeStreamCache: evicted faulted read entry for {Path} ({Reason}; upstreams disposed: {Count}) "
            + "— the next resolution opens a fresh SubscribeRequest instead of replaying the stale terminal error",
            path, reason, detached.Count);
        return true;
    }

    /// <summary>
    /// Retires the path's read entry when it was opened on the path's DELETED incarnation
    /// (<see cref="Entry.OpenedOnDeletedAddress"/>) and has delivered no node, so the next read — and
    /// every reader still attached to it — goes to a fresh upstream. Called on every committed
    /// non-delete change for the path: the path exists again.
    ///
    /// <para>🚨 <b>The latch this closes</b> (seen as the inbox's
    /// <c>APreferencesNodeDeletedAndRecreated_NeverEndsTheFeed</c> timing out; pinned by
    /// <c>ARecreateRetiresTheReadOpenedOnTheDeletedNodeTest</c>). Anything that touches a path while
    /// its node is deleted — a background write (every write pins a read entry), a GUI binding —
    /// opens an entry whose <c>SubscribeRequest</c> goes to the old, disposing hub. That hub
    /// answers with the authoritative "the node was deleted, so this address will not reactivate",
    /// but the answer can be DELIVERED after the node was created again. Until it lands the entry is
    /// neither faulted nor resolved, so <see cref="ResetFailureState"/> leaves it alone (it evicts
    /// faulted entries only), and a reader that opens the node's stream because a listing just
    /// reported the recreated row JOINS that entry and receives the deleted incarnation's verdict.
    /// By the read contract that verdict is final: the reader stops, and nothing ever tells it the
    /// node exists.</para>
    ///
    /// <para>Scoped so it cannot churn a live path: only an entry opened while the address was
    /// tombstoned qualifies, never one that resolved a node (a healthy reader is never severed) and
    /// never a faulted one (its readers already have their terminal, and
    /// <see cref="EvictFaultedEntry"/> owns it). The teardown is <see cref="EvictFaultedEntry"/>'s
    /// detach-claim-dispose protocol; the readers are MOVED, not ended (<see cref="SharedView"/>).
    /// Eviction only, like every other reset here: the fresh upstream is opened by the next read or by
    /// a moved reader, never by a timer.</para>
    /// </summary>
    /// <returns>True when this caller retired the entry.</returns>
    private bool RetireEntryOpenedOnDeletedAddress(string path)
    {
        // 🚨 A Lazy whose factory is still running reports !IsValueCreated, so a recreate landing in
        // that window would be dropped here — blocking the change-feed publisher on lazy.Value is not an
        // option. The Lazy is marked instead and GetEntry retires the entry once built (#8957).
        if (!_streams.TryGetValue(path, out var lazy))
            return false;
        if (!lazy.IsValueCreated)
        {
            // Mark it for GetEntry, then look again: if the factory returned between the first look and
            // the mark, its GetEntry may already have checked for the mark — retire it here instead.
            _recreatedDuringConstruction.AddOrUpdate(lazy, RecreateMark);
            if (!lazy.IsValueCreated)
                return false;
        }
        return RetireStaleDeletedIncarnation(path, lazy);
    }

    /// <summary>
    /// Retires <paramref name="lazy"/>'s entry when it is still the path's current one and was opened on
    /// the deleted incarnation without resolving or faulting. Shared by the change-event path and the
    /// read-side check in <see cref="GetEntry"/>.
    /// </summary>
    private bool RetireStaleDeletedIncarnation(string path, Lazy<Entry> lazy)
    {
        if (!lazy.IsValueCreated)
            return false;
        var stale = lazy.Value;
        // 🚨 The eligibility check and the CLAIM are one step (#8962): from the claim on, a terminal the
        // deleted incarnation's hydration raises is withheld from the readers, so it can no longer end
        // them between this check and the teardown below — the retirement moves them instead.
        if (!IsStaleDeletedIncarnation(stale) || !stale.TryClaimRetirement())
            return false;
        RetirementClaimedForTest?.Invoke(path);

        IReadOnlyList<ISynchronizationStream> detached;
        try
        {
            detached = stale.Handle.DetachUpstreams();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "MeshNodeStreamCache: error detaching upstreams for {Path}", path);
            detached = [];
        }

        // Pair-exact, as in EvictFaultedEntry: never unlink an entry a concurrent reader replaced.
        if (!_streams.TryRemove(new KeyValuePair<string, Lazy<Entry>>(path, lazy)))
        {
            try { stale.Handle.ReparkUpstreams(detached); }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "MeshNodeStreamCache: error re-parking upstreams for {Path}", path);
            }
            // Not retired after all: a terminal withheld under the claim reaches the readers now.
            stale.ReleaseRetirementClaim();
            return false;
        }

        stale.MarkEvicted();
        var released = TearDownEntry(path, stale, detached);
        stale.Retire(path);
        readStreamEvictions.OnNext(new ReadStreamEviction(path, released, "recreated"));
        logger.LogDebug(
            "MeshNodeStreamCache: retired the read entry for {Path} opened on its deleted incarnation "
            + "(upstreams disposed: {Count}) — its readers move to a fresh upstream",
            path, detached.Count);
        return true;
    }

    /// <summary>
    /// Records an upstream read failure for <paramref name="path"/> in the storm
    /// breaker's negative cache with an exponential-backoff window
    /// (<see cref="StormBaseCooldown"/> · 2^(n-1), capped at
    /// <see cref="StormMaxCooldown"/>). Crossing <see cref="StormFailThreshold"/>
    /// consecutive failures logs ONE warning. Never re-subscribes — purely records
    /// state that <see cref="GetStreamRaw"/> consults to fast-fail.
    /// Internal as a test seam: the recycle-reset tests seed the grown failure
    /// history (a compile-error era's worth of consecutive activation failures)
    /// deterministically instead of waiting out real backoff windows.
    /// </summary>
    internal void RecordNegative(string path, Exception error) =>
        TryRecordNegative(path, error, claim: null);

    /// <summary>
    /// Production negative-cache admission. A claimed result is accepted only while the exact
    /// claim captured before its owner round-trip is still current. The post-write re-check closes
    /// the other interleaving: invalidation can land between the first check and the dictionary
    /// write, in which case the pair-exact removal retracts the stale entry. Readers also validate
    /// the claim, so even that short-lived entry can never fast-fail a caller (#3954).
    /// </summary>
    private bool TryRecordNegative(string path, Exception error, NegativeProbeClaim? claim) =>
        TryRecordNegative(path, error, claim, afterClaimCheck: null, mintedByWrite: false);

    /// <summary>Test seam for the one CAS interleaving that cannot be held from outside the
    /// dictionary: <paramref name="afterClaimCheck"/> runs after the final claim check and after
    /// the expected dictionary pair was captured, immediately before publication.</summary>
    internal bool TryRecordNegativeForTest(
        string path,
        Exception error,
        NegativeProbeClaim claim,
        Action afterClaimCheck) =>
        TryRecordNegative(path, error, claim, afterClaimCheck, mintedByWrite: false);

    /// <summary>The write-side admission stays a named seam so its independent use of the claim
    /// protocol is pinned without having to substitute a mesh owner. Its window is
    /// <see cref="NegativeEntry.MintedByWrite"/>: the one kind that fast-fails later writes.</summary>
    private bool TryRecordWriteNegative(string path, Exception error, NegativeProbeClaim claim) =>
        IsMissingNodeFailure(error)
        && TryRecordNegative(path, error, claim, afterClaimCheck: null, mintedByWrite: true);

    internal bool TryRecordWriteNegativeForTest(
        string path, Exception error, NegativeProbeClaim claim) =>
        TryRecordWriteNegative(path, error, claim);

    private bool TryRecordNegative(
        string path,
        Exception error,
        NegativeProbeClaim? claim,
        Action? afterClaimCheck,
        bool mintedByWrite)
    {
        while (true)
        {
            if (claim is not null && !ClaimStillHeld(path, claim))
                return false;

            var hasExisting = _negative.TryGetValue(path, out var existing);
            if (hasExisting && existing!.Claim is not null
                && !ReferenceEquals(existing.Claim, claim))
            {
                // A stale claimed entry is dead state and may be removed pair-exact. A CURRENT
                // different claim means this caller is stale (or is the claim-less test seam) and
                // must never overwrite the current probe's verdict.
                if (!IsCurrentNegative(path, existing))
                {
                    _negative.TryRemove(new KeyValuePair<string, NegativeEntry>(path, existing));
                    continue;
                }
                return false;
            }

            var priorFails = Math.Max(hasExisting ? existing!.FailCount : 0, claim?.PriorFailCount ?? 0);
            var failCount = priorFails + 1;
            // 2^(n-1) capped at 20 shifts (~12 days) before the Min — StormMaxCooldown
            // is the real ceiling; the cap just keeps the intermediate from overflowing.
            var backoffTicks = Math.Min(
                StormBaseCooldown.Ticks * (1L << Math.Min(failCount - 1, 20)),
                StormMaxCooldown.Ticks);
            var recorded = new NegativeEntry(
                error,
                failCount,
                DateTimeOffset.UtcNow + TimeSpan.FromTicks(backoffTicks),
                Claim: claim,
                MintedByWrite: mintedByWrite);

            if (claim is not null && !ClaimStillHeld(path, claim))
                return false;

            // Test-only rendezvous; production always passes null. It holds the exact race:
            // another probe can replace this claim and publish between validation and CAS.
            afterClaimCheck?.Invoke();
            afterClaimCheck = null;

            var published = hasExisting
                ? _negative.TryUpdate(path, recorded, existing!)
                : _negative.TryAdd(path, recorded);
            if (!published)
                continue;

            if (claim is not null && !ClaimStillHeld(path, claim))
            {
                _negative.TryRemove(new KeyValuePair<string, NegativeEntry>(path, recorded));
                return false;
            }
            if (failCount == StormFailThreshold)
                logger.LogWarning(
                    "[STORM-BREAKER] Suppressing re-probe of '{Path}' after {FailCount} consecutive access failures: {Error}. "
                    + "Reads AND writes fast-fail until the backoff window elapses. A point node-access to a node that does "
                    + "not exist is a defect — read optional nodes via GetQuery (empty-on-absent), not GetMeshNodeStream(exactPath); "
                    + "bring a new node into being with CreateNode, not Update.",
                    path, failCount, error.Message);
            return true;
        }
    }

    internal NegativeProbeClaim BeginNegativeProbe(string path)
    {
        while (true)
        {
            if (!_negativeClaims.TryGetValue(path, out var current))
            {
                // Claim-less entries exist only through the internal deterministic test seam.
                // Preserve their grown backoff when a real re-probe follows one.
                var prior = _negative.TryGetValue(path, out var unclaimed)
                    && unclaimed.Claim is null
                    ? unclaimed.FailCount
                    : 0;
                var claim = new NegativeProbeClaim(prior);
                if (_negativeClaims.TryAdd(path, claim))
                    return claim;
                continue;
            }
            var priorFailCount = _negative.TryGetValue(path, out var existing)
                                 && ReferenceEquals(existing.Claim, current)
                ? existing.FailCount
                : 0;
            var replacement = new NegativeProbeClaim(priorFailCount);
            if (!_negativeClaims.TryUpdate(path, replacement, current))
                continue;
            current.Invalidate();
            return replacement;
        }
    }

    private bool ClaimStillHeld(string path, NegativeProbeClaim claim) =>
        claim.IsValid
        && _negativeClaims.TryGetValue(path, out var current)
        && ReferenceEquals(current, claim);

    private bool IsCurrentNegative(string path, NegativeEntry negative) =>
        negative.Claim is null || ClaimStillHeld(path, negative.Claim);

    private void CompleteNegativeProbe(string path, NegativeProbeClaim claim)
    {
        if (_negativeClaims.TryRemove(new KeyValuePair<string, NegativeProbeClaim>(path, claim)))
            claim.Invalidate();
    }

    private void CompleteNegativeProbeUnlessRetained(string path, NegativeProbeClaim claim)
    {
        if (_negative.TryGetValue(path, out var negative)
            && ReferenceEquals(negative.Claim, claim)
            && ClaimStillHeld(path, claim))
            return;
        CompleteNegativeProbe(path, claim);
    }

    internal NegativeProbeClaim? InvalidateNegativeProbe(string path)
    {
        if (!_negativeClaims.TryGetValue(path, out var claim))
            return null;
        claim.Invalidate();
        _negativeClaims.TryRemove(new KeyValuePair<string, NegativeProbeClaim>(path, claim));
        return claim;
    }

    private bool TryRemoveNegativeGeneration(
        string path,
        NegativeProbeClaim? invalidatedClaim,
        out NegativeEntry removed)
    {
        while (_negative.TryGetValue(path, out var candidate))
        {
            // A claimed entry from a replacement probe began after this invalidation. Never let a
            // path-only clear erase that newer genuine miss and its backoff (#3954 review).
            if (candidate.Claim is not null
                && !ReferenceEquals(candidate.Claim, invalidatedClaim))
            {
                if (IsCurrentNegative(path, candidate))
                {
                    removed = null!;
                    return false;
                }
                // It belongs to an already-invalidated generation. Removing that dead pair is
                // safe and prevents an explicit clear from leaving stale state merely because
                // its claim had already been detached by another terminal path.
                if (_negative.TryRemove(new KeyValuePair<string, NegativeEntry>(path, candidate)))
                {
                    removed = candidate;
                    return true;
                }
                continue;
            }
            if (_negative.TryRemove(new KeyValuePair<string, NegativeEntry>(path, candidate)))
            {
                removed = candidate;
                return true;
            }
        }
        removed = null!;
        return false;
    }

    internal bool TryRemoveNegativeGenerationForTest(string path, NegativeProbeClaim? invalidatedClaim) =>
        TryRemoveNegativeGeneration(path, invalidatedClaim, out _);

    internal Exception? CurrentNegativeErrorForTest(string path) =>
        _negative.TryGetValue(path, out var negative) && IsCurrentNegative(path, negative)
            ? negative.Error
            : null;

    internal bool HasNegativeProbeClaimForTest(string path) => _negativeClaims.ContainsKey(path);

    /// <summary>
    /// Records an owner fault that is NOT a genuine missing node — the transient class
    /// (<see cref="IsTransientOwnerFailure"/>) and, since #1202, every other non-missing
    /// class too, so no fault is left un-broker'd — for <paramref name="path"/>. The first
    /// <see cref="TransientGraceFailures"/> consecutive faults open NO window (the ordinary
    /// just-idle reactivation miss keeps its instant re-probe); past the grace, each further
    /// fault opens an exponential-backoff window (<see cref="TransientBaseCooldown"/> ·
    /// 2^(n-grace-1), capped at <see cref="TransientMaxCooldown"/>) that
    /// <see cref="GetStreamRaw"/> fast-fails inside — breaking the poisoned-activation
    /// re-probe loop. A streak whose last fault is older than
    /// <see cref="TransientStreakExpiry"/> restarts from 1 (a blip an hour ago is not
    /// evidence about now). Crossing the grace logs ONE warning. Never re-subscribes —
    /// purely records state, mirroring <see cref="RecordNegative"/>.
    /// Internal as a test seam.
    /// </summary>
    internal void RecordTransient(string path, Exception error) =>
        RecordTransient(path, error, DateTimeOffset.UtcNow);

    /// <summary>Clock-injectable seam so the streak-expiry rule is testable without real waits.</summary>
    internal void RecordTransient(string path, Exception error, DateTimeOffset now)
    {
        var priorFails =
            _transientStreaks.TryGetValue(path, out var existing) && now - existing.LastFailAt < TransientStreakExpiry
                ? existing.FailCount
                : 0;
        var failCount = priorFails + 1;
        var openUntil = now;
        if (failCount > TransientGraceFailures)
        {
            var backoffTicks = Math.Min(
                TransientBaseCooldown.Ticks * (1L << Math.Min(failCount - TransientGraceFailures - 1, 20)),
                TransientMaxCooldown.Ticks);
            openUntil = now + TimeSpan.FromTicks(backoffTicks);
        }
        _transientStreaks[path] = new TransientStreak(error, failCount, openUntil, now);
        if (failCount == TransientGraceFailures + 1)
            logger.LogWarning(
                "[TRANSIENT-BREAKER] '{Path}' has faulted {FailCount} consecutive times with a non-missing-node "
                + "owner failure: {Error}. The fault is empirically NOT transient (a poisoned activation / wedged owner) — "
                + "re-probes now back off exponentially (cap {Cap}s) instead of hammering the owner. A recycle or a "
                + "successful resolution clears the streak immediately.",
                path, failCount, error.Message, TransientMaxCooldown.TotalSeconds);
    }

    /// <summary>
    /// True when an owner failure means the node/hub does not exist (NotFound / activation
    /// failed) — the only failure class the storm-breaker suppresses. RLS denials and
    /// <see cref="IsTransientOwnerFailure">transient routing errors</see> are excluded so an
    /// existing-but-busy (or a just-idle-collected, mid-reactivation) node is never falsely
    /// blocked from reads OR writes.
    ///
    /// <para>🚨 Transient takes PRECEDENCE. A grain that idle-collected and is mid-
    /// <c>DeactivateOnIdle</c> answers the next delivery with an Orleans forwarding-reject
    /// ("Forwarding failed … to invalid activation. Rejecting now.") or, if reactivation is
    /// slow, the 60&#160;s hub-request timeout ("… target hub was not found"). Without the
    /// transient guard first, that transient miss would be POISONED into the negative cache:
    /// the storm-breaker would then replay the raw Orleans reject to every reader for the whole
    /// backoff window and refuse to re-probe the grain that already reactivated — the exact
    /// "navigating to an idle page intermittently crashes; a manual reload fixes it" bug (the
    /// reload just outlasts the 2&#160;s window and the re-probe lands on the fresh activation).
    /// The <c>&amp;&amp; !IsTransientOwnerFailure</c> guard also protects the "activation failed"
    /// substring below — a transient activation miss must never be read as a permanent absence.
    /// The node exists; it is transiently unreachable — never suppress it.</para>
    /// </summary>
    internal static bool IsMissingNodeFailure(Exception error) =>
        !IsTransientOwnerFailure(error)
        && (error.Message.Contains("No node found", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("activation failed", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when an owner failure is TRANSIENT — the node exists but is momentarily
    /// unreachable, so a later read/write is likely to succeed and the storm-breaker must
    /// NEVER record it as a negative (missing-node) entry. Chiefly the Orleans grain-
    /// reactivation window: a per-node grain that Orleans idle-collected answers the next
    /// delivery with an <c>OrleansMessageRejectionException</c> ("… to invalid activation.
    /// Rejecting now.", surfaced through routing as a <c>DeliveryFailure{ErrorType.Failed}</c>
    /// whose message carries "Forwarding failed" / "invalid activation" / "Rejecting now"),
    /// or — when reactivation outruns the request budget — a <see cref="TimeoutException"/>
    /// ("No response received in hub …" / "target hub was not found" / "undeliverable").
    /// Each self-heals: the grain reactivates and the very next probe lands on the fresh
    /// instance, so the error is forwarded to the current subscriber (whose caller retries)
    /// but the cache stays clean. Mirrors <c>RoutingGrain.IsTransientFailure</c> and
    /// <c>AreaErrorClassifier.IsTransientHubFailure</c> so all three layers agree on which
    /// failures are worth a retry rather than a suppress.
    /// </summary>
    internal static bool IsTransientOwnerFailure(Exception? error)
        // A forwarder onto the ONE classifier (FaultClassifier): a timeout, a hub or scope teardown,
        // or a transient fault of the transport (the Orleans grain reject, "invalid activation",
        // "Rejecting now", "Forwarding failed", "target hub was not found", "undeliverable"), of the
        // store (typed, or flattened to the Npgsql/Postgres connect banners across the grain
        // boundary — memex AgenticEngineering, 2026-07-23) or of the network. A COOPERATIVE
        // cancellation is not an owner failure at all, and a fault stays a fault.
        => FaultClassifier.Classify(error).Kind is not (FaultKind.Fault or FaultKind.CooperativeCancel);

    /// <summary>
    /// Returns a per-user access-gated view of the cached shared stream. The
    /// gate is enforced by evaluating the current user's effective permissions
    /// on the path LOCALLY via the security service
    /// (<c>hub.GetEffectivePermissions</c>); the result is cached for
    /// <see cref="AccessTtl"/> per <c>(path,user)</c>. On
    /// <see cref="Permission.Read"/> ⇒ the upstream observable is returned
    /// directly; on missing Read ⇒ the observable terminates with
    /// <see cref="UnauthorizedAccessException"/>.
    ///
    /// <para>Authoritative source: the same <c>PermissionEvaluator</c> every
    /// other access decision uses. Its scope walk evaluates access defined on
    /// the partition / main node, which by design covers every satellite under
    /// it — so the gate never needs to reach the leaf path's own hub (which may
    /// not exist for a satellite / cell sub-path).</para>
    /// </summary>
    // 🚨 PRIVATE raw read — emits untyped JsonElement Content. The interface no
    // longer exposes a bare GetStream(string): callers MUST pass
    // JsonSerializerOptions (GetStream(path, options)) so Content is deserialized
    // to its domain type. A bare read fed `node.Content as MyType` → null and the
    // wedged-thread / never-dispatching-watcher bug class.
    private IObservable<MeshNode> GetStreamRaw(string path)
    {
        // ♻️ A TRANSIENT NODE PROBE HAS NO MESH NODE — and this is the SECOND of the THREE seams a
        // probe's own-address read arrives on. The first, MeshNodeStreamExtensions.GetMeshNodeOutcome,
        // has answered such a read `Absent` since #2468; the third is the own-node reduce behind
        // `workspace.GetMeshNodeStream()` (MeshNodeStreamHandle.Subscribe), which threw a causeless
        // "Failed to create stream" until #2990 and now also completes empty. This one had no guard
        // at all, and it is
        // the seam that in-mesh NodeType content actually reaches for, because reading the OWN
        // node through the process-wide cache is what the framework tells content to do (it is
        // also the only own-node read that works during initialization — the hub's own-node
        // stream only emits once the init gates open).
        //
        // A probe applies a NodeType's INSTANCE configuration, written for a REAL per-node hub
        // where the hub's address IS its mesh path. `cache.GetStream(hub.Address.ToString(), …)`
        // is therefore ordinary, correct content — and on the probe it collapses onto
        // `$model-probe/{guid}`, a path no node will ever occupy. Unguarded it produced BOTH
        // shapes reported in Systemorph/MeshWeaver#2894, from one line each:
        //   • the per-user gate below evaluates permissions on the synthetic path, finds none,
        //     and GateOnRead throws "User 'x' lacks Read permission on '$model-probe/…'";
        //   • past the gate, the upstream SubscribeRequest routes to a node that does not exist
        //     and the read dies on DeliveryFailure "No node found at '$model-probe/…'".
        // Either one faults the virtual type source's provider, so VirtualDataSource logs
        // "the provider for collection 'X' faulted … frozen at its last emission" and the probe
        // serves a data model with that collection missing. Live example: the Store catalog's
        // `store-packages` virtual source, whose provider reads its own node for the package
        // source list — every non-privileged user opening a NodeType's Data model hit it.
        //
        // An EMPTY stream is the truthful answer and the stream-shaped twin of GetMeshNodeOutcome's
        // `Absent`: no emission, because there is no node; immediate completion, because there
        // never will be one. It costs no permission probe, no upstream subscribe, no cache entry
        // and no breaker state — and it is scoped to the probe's synthetic address, so a probe
        // reading any REAL path is untouched.
        if (TransientProbeAddresses.IsProbeAddress(path))
        {
            logger.LogDebug(
                "MeshNodeStreamCache.GetStream('{Path}') reads a transient node probe's own "
                + "address — a probe has no mesh node, so this is answered with an empty stream "
                + "rather than gated and routed.",
                path);
            return Observable.Empty<MeshNode>();
        }

        // 🚪 A POD-HUB ADDRESS IS NOT A NODE PATH — Systemorph/MeshWeaver#5120. `portal/nodeops-…`,
        // `cache/{meshId}`, `mesh/{id}` and the other stream-routed address types route to a hub
        // hosted in some pod's process, never to a node, and none of those hubs owns a node: they
        // carry a workspace but no MeshNodeReference reducer, so the upstream SubscribeRequest
        // below reached them and was refused with a DataSourceConfigurationException logged at
        // Error ON THE TARGET POD, while the reader got a fault it could only report as "no
        // verdict". The producer measured in production was an MCP / API `get` of another pod's
        // cache address copied out of a log line — user input, which the mesh must answer
        // truthfully rather than route. Empty is that answer (the node does not exist and cannot),
        // the same one this method gives a transient probe's address just above, and it is
        // decided by the ROUTER's own set of pod-hub types, so the two cannot disagree. Logged at
        // Information with the path, so an INTERNAL caller that ever confuses a hub address with a
        // node path stays findable by name instead of being absorbed silently.
        if (MeshConfiguration.IsPodHubAddress(path, podHubAddressTypes))
        {
            logger.LogInformation(
                "MeshNodeStreamCache.GetStream('{Path}') was handed a pod-hub ADDRESS, not a mesh "
                + "node path — no node can exist there, so it is answered with an empty stream "
                + "rather than routed to a hub that owns no node (#5120).",
                path);
            return Observable.Empty<MeshNode>();
        }

        // STORM BREAKER: while this path's negative-cache window is open, fast-fail
        // by replaying the cached owner error WITHOUT opening an upstream
        // SubscribeRequest. See _negative. Once the window elapses, drop the errored
        // Entry so the NEXT read re-probes the owner EXACTLY ONCE (re-probe is driven
        // by a real read, never an auto-resubscribe). FailCount is retained so a
        // repeat failure backs off further; a success clears it (see GetEntry).
        //
        // 🚨 Two guards keep the re-probe from turning into a subscribe/unsubscribe storm
        // that wedges the owner hub (the DevLogin self-provision hang):
        //   1. Reprobing: only the FIRST read past the window evicts + reopens; while the
        //      fresh probe is IN FLIGHT, later reads fall through to SharedView and share
        //      it (the atomic TryUpdate lets exactly one reader win). Without this, every
        //      ~100ms read re-evicted the still-hydrating fresh probe before it resolved,
        //      so the negative entry never cleared.
        //   2. The stale-entry eviction (EvictFaultedEntry) DETACHES the upstream before it
        //      claims the entry, so the fresh probe builds a NEW sync stream and can never
        //      adopt the doomed one. That ordering is what makes the teardown safe: the old
        //      "dispose nothing, the change feed will reap it" rule was guarding against
        //      disposing a stream the fresh re-subscribe could still adopt (UnsubscribeRequest
        //      racing it wedges the owner's action block). It also left the errored stream in
        //      the WORKSPACE's remote-stream cache — so the "re-probe" re-created an entry over
        //      the same dead stream, posted no SubscribeRequest at all, and replayed the
        //      identical exception while the backoff grew. See EvictFaultedEntry (#1202).
        if (_negative.TryGetValue(path, out var neg))
        {
            if (!IsCurrentNegative(path, neg))
                _negative.TryRemove(new KeyValuePair<string, NegativeEntry>(path, neg));
            else if (neg.OpenUntil > DateTimeOffset.UtcNow)
                return Observable.Throw<MeshNode>(neg.Error);
            else if (!neg.Reprobing && _negative.TryUpdate(path, neg with { Reprobing = true }, neg))
                EvictFaultedEntry(path, "storm-breaker");
        }

        // TRANSIENT-FAULT BREAKER: same fast-fail + single-flight re-probe discipline as the
        // negative cache above, but for a persistent STREAK of "transient" owner faults (see
        // _transientStreaks). Within the grace no entry has an open window, so this block is a
        // no-op for the ordinary just-idle reactivation miss.
        if (_transientStreaks.TryGetValue(path, out var streak))
        {
            if (streak.OpenUntil > DateTimeOffset.UtcNow)
                return Observable.Throw<MeshNode>(streak.Error);
            if (streak.FailCount > TransientGraceFailures
                && !streak.Reprobing
                && _transientStreaks.TryUpdate(path, streak with { Reprobing = true }, streak))
                EvictFaultedEntry(path, "transient-breaker");
        }

        // 🚨 FAULTED-ENTRY GUARD (#1202). Reaching this line means NO breaker window is open
        // for the path — both branches above RETURN while theirs is. If the cached entry's
        // hydration nonetheless terminated with an ERROR, its Replay(1) holds that terminal
        // and would hand this reader — and every future one — the SAME exception INSTANCE,
        // i.e. the same failed SubscribeRequest id, forever. Nothing ever re-opens an
        // upstream, so the bookkeeping observer never fires again, the breakers' fail
        // counters stay frozen at the value the FIRST fault wrote, and their eviction
        // branches (which require a count past the grace) are dead BY CONSTRUCTION.
        //
        // That is the memex-cloud poison: one 60s owner timeout on `DataModeling/Formatting`
        // made the path permanently unreadable for the pod's lifetime, the decisive evidence
        // being the byte-identical request id `3kjIJ9lXPUCqPU5Zkgmhjw` returned by three
        // reads spanning eleven minutes. The only escapes were a change-feed invalidation
        // (ResetFailureState — a write on a read-only path never comes) and the 10-minute
        // idle sweep, whose sliding window every read's Touch() resets: the failure is
        // self-sustaining under exactly the load pattern that surfaces it.
        //
        // A fault that left NO window is either inside the transient grace — where the stated
        // contract is "clean cache, instant re-probe" — or a class no breaker records. Both
        // mean the same thing: PROBE AGAIN. So drop the errored entry and let SharedView below
        // open a fresh upstream.
        //
        // 🚨 Why here and NOT in GetEntry: GetEntry runs a pin-or-recreate LOOP, so evicting a
        // faulted entry there would spin forever on an entry that faults during creation
        // (create → faulted → evict → create → …). This guard runs once per read CALL, which
        // also bounds the re-probe rate: only a TERMINAL entry qualifies, so an upstream that
        // is still in flight is shared rather than torn down — one new probe per FAULT, never
        // one per read. And because a fresh probe re-runs the bookkeeping observer, the fail
        // counters finally advance, so the transient breaker's exponential backoff engages on
        // a persistently-failing path exactly as it was designed to.
        EvictFaultedEntry(path, "faulted");

        var shared = SharedView(path);

        var accessService = meshHub.ServiceProvider.GetService<AccessService>();
        if (accessService is null)
            return shared; // No AccessService (minimal test fixture) — pass-through.

        // RLS not installed on this mesh ⇒ no gate. The EffectivePermissionsDelegate
        // is wired up by AddRowLevelSecurity; without it GetEffectivePermissions has
        // no evaluator and the feature makes no sense.
        if (meshHub.Configuration.Get<EffectivePermissionsDelegate>() is null)
            return shared;

        // Capture the caller's identity synchronously, on the caller's thread,
        // before the cold pipeline runs. The CarryAccessContext wrap re-stamps
        // AsyncLocal on each emission so downstream Subscribe callbacks see
        // the same identity regardless of where the emission lands.
        var captured = accessService.Context ?? accessService.CircuitContext;
        // No REAL user identity ⇒ no per-user gate. Three cases pass through to the
        // cache's shared upstream (which already opened under the Read-only cache
        // identity — see GetEntry): (1) null/empty context (background / system path);
        // (2) a hub-shaped principal (sync/, mesh/, node/, activity/, portal/) that
        // LEAKED onto AsyncLocal from a workspace emission scheduler. A hub address is
        // NOT a user — evaluating its permissions yields Permission.None and
        // GateOnRead would throw "user 'sync/…' lacks Read", the symptom pinned by
        // SubscribeRequestIdentityRoutingTest.SubscribeRequest_FromSyncHubPrincipal_FallsBackToSystem.
        // This mirrors the SubscribeWith identity fallback (JsonSynchronizationStream)
        // and the SetContext leak guard: hub principals fall back to System, which the
        // cache upstream already represents. Per-user enforcement applies to genuine
        // users only; they still hit the gate below.
        if (captured is null || string.IsNullOrEmpty(captured.ObjectId)
            || AccessService.LooksLikeHubPrincipal(captured.ObjectId))
            return shared;

        // A path whose first segment is a NodeType name (e.g. "Thread",
        // "AccessAssignment") is a type-definition node, not user-partition data —
        // the per-user gate only makes sense for real partition-rooted node paths.
        // If the first segment is empty or matches a known NodeType name, skip the
        // gate entirely (pass through to the system-read shared upstream).
        // 🛡️ …but never for a token whose scopes allow no read (ApiTokenScope): the shortcut serves
        // the privileged shared upstream without asking the fold the cap lives in, so the cap is
        // applied here, ahead of it (review of #7585).
        if (!ApiTokenScope.AllowsPermission(captured, Permission.Read))
            return GateOnRead(Permission.None, shared, path, captured);
        if (LooksLikeNodeTypePath(path))
            return shared;

        return ProbeEffectivePermissions(path, captured)
            // This gate serves ONE node at its own path — a point read — so a type's DECLARED point
            // read may admit it, but only after a DEFINITIVE denial: an undetermined check (a type
            // rule that faulted or answered nothing) is refused here as everywhere else, never
            // re-decided. The declaration is never written into the per-(path,user) cache, and an
            // admitted stream is cut the moment the admission ends (AdmittedThroughDeclaration).
            //
            // 🚨 A STANDING grant is FOLLOWED for the whole subscription (Systemorph/MeshWeaver.Plugins#4418),
            // never decided once: `shared` runs under the privileged read identity, so a reader admitted
            // here would otherwise keep receiving every later revision after the grant was revoked or a
            // deny was added. See FollowStandingRead.
            .SelectMany(probe => probe.Permissions.HasFlag(Permission.Read)
                ? FollowStandingRead(path, captured, shared)
                : probe.Undetermined
                    // NO VERDICT is refused, never reported as a denial (MeshWeaver#7825).
                    ? Observable.Throw<MeshNode>(ReadVerdict.NoVerdict(
                        $"user '{captured.ObjectId}' may read '{path}'", null))
                    : AdmittedThroughDeclaration(path, captured, shared))
            .CarryAccessContext(accessService);
    }

    /// <summary>
    /// The shared node stream for a caller the standard check DEFINITIVELY denied, admitted by the
    /// node type's declared point read (<see cref="DeclaredPointRead"/>) — and ONLY for as long as
    /// that admission holds. <c>shared</c> runs under the privileged read identity, so an admission
    /// decided once would keep delivering every later revision after a revocation, an expiry or a
    /// removal from the audience; the live verdict is therefore followed for the whole subscription,
    /// and the stream faults with the read gate's own refusal when it turns false. The FIRST verdict
    /// is bounded by the permission-establishment budget; a stalled one is a refusal.
    ///
    /// <para>🚨 <b>Each revision is decided before it is forwarded</b> (MeshWeaver#4306, follow-up 1).
    /// A switch on one live verdict forwarded <c>shared</c> while the verdict was true, so the revision
    /// that ENDS the admission — a revocation stamp, a narrowed audience — reached the caller before
    /// the verdict could turn: for a stored type the declaration is looked up asynchronously, and the
    /// verdict only follows the node after the revision exists. Now every revision waits for its own
    /// verdict (<see cref="RevisionAdmission"/>.<c>AdmitEachRevision</c>): the declaration decided on that
    /// revision's content (<see cref="DeclaredPointRead.AdmitsRevision"/>) AND the live verdict from the
    /// owner's current state (<see cref="DeclaredPointRead.Admits"/>), so neither a lagging mirror nor
    /// a revoking revision is delivered. Nothing is dropped or reordered; a refused revision ends the
    /// stream.</para>
    /// </summary>
    private IObservable<MeshNode> AdmittedThroughDeclaration(string path, AccessContext captured, IObservable<MeshNode> shared)
        => Observable.Defer(() =>
        {
            var budget = (meshHub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
                .PermissionEstablishmentBudget;
            return shared.AdmitEachRevision(
                revision => DeclaredPointRead.AdmitsRevisionOrUndecided(meshHub, revision, captured)
                    .CombineLatest(DeclaredPointRead.AdmitsOrUndecided(meshHub, path, captured), (thisRevision, ownerCurrent) => thisRevision && ownerCurrent),
                budget,
                () => new UnauthorizedAccessException($"User '{captured.ObjectId}' lacks Read permission on '{path}'"),
                cause => ReadVerdict.NoVerdict($"user '{captured.ObjectId}' may keep reading '{path}'", cause));
        });

    /// <summary>
    /// The shared node stream for a caller the standard check GRANTED, served only for as long as that
    /// Read stands (Systemorph/MeshWeaver.Plugins#4418 — the cache half of what #7329 did for a direct
    /// owner-side subscription). The gate's own decision — the permission fold, else the type's read
    /// rule (<see cref="ProbeEffectivePermissions"/>) — is RE-TAKEN whenever one of its inputs may have
    /// moved, and every revision is forwarded only once the live verdict admits it
    /// (<see cref="RevisionAdmission"/>.<c>AdmitEachRevision</c>).
    ///
    /// <list type="bullet">
    ///   <item><description><b>What re-decides it — signals, never a timer.</b> A committed snapshot of
    ///     any permission-fold input query in this cache that can reach the decision (a global one, or one
    ///     anchored to the path's partition, to the partition of the MainNode the newest revision points
    ///     at, or to <c>Admin</c> — <see cref="_foldInputCommits"/>, announced after the commit ENDED, so
    ///     the re-check reads the new snapshot); an access commit on the invalidation feed that can reach
    ///     the path or that MainNode (<see cref="DeclaredPointRead.AffectsRead(MeshChangeEvent, ImmutableHashSet{string})"/> — the rule's inputs,
    ///     which the fold's queries do not carry); and every declared feed gap. A re-check triggered by
    ///     anything but a global or same-partition fold commit bypasses the per-(path,user) verdict
    ///     cache, whose generation does not move with those inputs.</description></item>
    ///   <item><description><b>Attached before it is re-taken.</b> The follow does not start from the
    ///     admission's verdict: it attaches its signals, then takes the verdict again (through the
    ///     cache, a hit only while the fold's inputs are unchanged), and every revision holds until that
    ///     answers — so a revocation that committed between the admission and the attach is not
    ///     missed.</description></item>
    ///   <item><description><b>A rule's grant is decided per revision.</b> When the fold denies and the
    ///     type's read rule grants, the rule rests on the node's own fields (a satellite's MainNode), so
    ///     it is asked about each revision itself — and again on every settled re-check — never carried
    ///     over from the node the probe read.</description></item>
    ///   <item><description><b>A re-check in flight HOLDS</b> (the <c>null</c> marker of
    ///     <see cref="DeclaredReadSubscriptionFollow.VerdictOf"/>): a revision that arrives while it runs
    ///     waits for the settled answer, so a revision written after the revocation committed is never
    ///     forwarded on the verdict from before it. The hold is bounded by the permission-establishment
    ///     budget; past it, it is a refusal.</description></item>
    ///   <item><description><b>Tri-state, as at admission.</b> A grant admits; an undetermined re-check
    ///     (a fault, a timeout, no answer) refuses; a DEFINITIVE denial hands the decision to the type's
    ///     declared point read, which admits only a caller it names — revision by revision, exactly as
    ///     <see cref="AdmittedThroughDeclaration"/> does.</description></item>
    ///   <item><description><b>Ended, not silenced.</b> The first refusal ends THIS reader's stream with
    ///     the gate's own <see cref="UnauthorizedAccessException"/>; the shared upstream and every other
    ///     reader are untouched.</description></item>
    /// </list>
    /// </summary>
    private IObservable<MeshNode> FollowStandingRead(string path, AccessContext captured, IObservable<MeshNode> shared)
        => Observable.Defer(() =>
        {
            var budget = (meshHub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
                .PermissionEstablishmentBudget;
            var partition = PartitionOf(path);
            // What the decision reads beyond the path itself: the MainNode the newest revision points
            // at (a satellite's rule reads Read THERE), tracked from the revisions as they arrive.
            var inputs = new FollowedReadInputs(path);
            // The signal says whether the re-check must bypass the verdict cache: the cached verdict's
            // generation counts only the path's partition and the global inputs, so a signal from
            // anywhere else (the MainNode's partition, Admin, a rule input on the feed) does not move it.
            var foldCommits = _foldInputCommits
                .Where(anchor => anchor is null
                    || string.Equals(anchor, partition, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(anchor, inputs.MainNodePartition, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(anchor, PermissionEvaluator.AdminScope, StringComparison.OrdinalIgnoreCase))
                .Select(anchor => anchor is not null && !string.Equals(anchor, partition, StringComparison.OrdinalIgnoreCase));
            var feed = meshHub.ServiceProvider.GetService<IMeshInvalidationFeed>();
            var accessCommits = feed is null
                ? Observable.Never<bool>()
                // The filter runs as an Rx operator, so a fault in it reaches this signal's OnError
                // (a refusal below) instead of being thrown into the feed's delivery callback. It reads
                // the CURRENT scopes, so a repointed MainNode's grants count from that revision on.
                : Observable.Create<MeshChangeEvent>(observer => feed.Subscribe(observer.OnNext))
                    .Where(change => DeclaredPointRead.AffectsRead(change, inputs.Scopes))
                    .Select(_ => true);
            var gaps = feed is null ? Observable.Never<bool>() : feed.Gaps.Select(_ => true);
            var signals = InlineRxOperators.MergeInline(
                foldCommits.Do(_ => _readRechecks.OnSnapshotSignal()),
                accessCommits.Do(_ => _readRechecks.OnCommitSignal()),
                gaps.Do(_ => _readRechecks.OnCommitSignal()));
            _readRechecks.QueuedOnOpen();

            var lifetime = new CompositeDisposable();
            // 🚨 The admission's verdict is NOT where the follow starts: a revocation that committed
            // after the admission's probe and before these signals were attached was never announced
            // to them. So the signals are attached FIRST and the verdict is then taken again, through
            // the verdict cache — a hit only while the fold's inputs are still the ones the admission
            // read — and every revision holds until that answer.
            var standing = ReDecisionTriggers(signals)
                .Select(bypassCache => Observable.Defer(() => ProbeEffectivePermissions(path, captured, bypassCache))
                    .MeasuredBy(_readRechecks)
                    .Take(1)
                    .Select(probe => new StandingRead(
                        probe.Permissions.HasFlag(Permission.Read)
                            ? PermissionCheckOutcome.Granted
                            : probe.Undetermined
                                ? PermissionCheckOutcome.Undetermined($"the Read check on '{path}' reached no verdict")
                                : PermissionCheckOutcome.Denied,
                        probe.Permissions.HasFlag(Permission.Read) && probe.ViaRule))
                    .Timeout(budget)
                    .Catch((Exception ex) =>
                    {
                        if (ex is TimeoutException)
                            reportTimeout(new TimeoutTerminal(TimeoutTerminalKinds.PermissionEstablishment, path,
                                $"the standing Read of '{path}' for '{captured.ObjectId}' was not re-decided within "
                                + $"{budget.TotalSeconds:0.#}s"));
                        logger.LogWarning(ex,
                            "MeshNodeStreamCache: the standing Read of {Path} for {User} could not be re-decided — undetermined, refused",
                            path, captured.ObjectId);
                        return Observable.Return(new StandingRead(PermissionCheckOutcome.Undetermined(
                            $"the Read check on '{path}' failed ({ex.GetType().Name})"), false));
                    })
                    .DefaultIfEmpty(new StandingRead(PermissionCheckOutcome.Undetermined($"the Read check on '{path}' answered nothing"), false))
                    // Off the signalling thread (a fold-input commit announces from inside the query's
                    // delivery); the pending marker is emitted ON it, so a revision that arrives after
                    // the commit already waits for the re-check.
                    .SubscribeOn(Scheduler.Default)
                    .StartWithInline(StandingRead.Pending))
                .Switch()
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "MeshNodeStreamCache: a signal of the standing Read of {Path} for {User} faulted — undetermined, refused",
                        path, captured.ObjectId);
                    return Observable.Return(new StandingRead(PermissionCheckOutcome.Undetermined(
                        $"the Read check on '{path}' lost its signals ({ex.GetType().Name})"), false));
                })
                .Replay(1)
                // Owned by THIS reader's subscription, released when it ends however it ends.
                .AutoConnectOwnedBy(lifetime, _releaseLane, nameof(MeshNodeStreamCache));
            // Connected now, before the first revision, so a revocation that commits before the first
            // revision arrives is still seen.
            lifetime.Add(standing.Subscribe(_ => { }, _ => { }));

            return shared
                .AdmitEachRevision(
                    revision =>
                    {
                        // Before the revision's verdict is taken, so a commit on its MainNode's scopes
                        // from now on re-decides it.
                        inputs.Saw(revision);
                        return DeclaredReadSubscriptionFollow.VerdictOf(
                            StandingReadOf(standing, revision, captured),
                            () => DeclaredPointRead.AdmitsRevisionOrUndecided(meshHub, revision, captured)
                                .CombineLatest(DeclaredPointRead.AdmitsOrUndecided(meshHub, path, captured), (thisRevision, ownerCurrent) => thisRevision && ownerCurrent),
                            budget,
                            Scheduler.Default);
                    },
                    budget,
                    () => new UnauthorizedAccessException($"User '{captured.ObjectId}' lacks Read permission on '{path}'"),
                    // A re-check that stalled, faulted or lost its signals reached NO verdict
                    // (MeshWeaver#7825) — the read ends, but not as withdrawn rights.
                    cause => ReadVerdict.NoVerdict($"user '{captured.ObjectId}' may keep reading '{path}'", cause))
                .Finally(lifetime.Dispose);
        });

    /// <summary>
    /// The standing Read as it applies to ONE revision — what <see cref="DeclaredReadSubscriptionFollow.VerdictOf"/>
    /// decides that revision on.
    ///
    /// <para>🚨 A grant the type's RULE gave (the fold denied) rests on the node's own fields — a
    /// satellite's <see cref="MeshNode.MainNode"/>, its <see cref="MeshNode.NodeType"/> — so it is
    /// decided on EACH revision, never carried over from the node the probe read: a satellite repointed
    /// at a MainNode the reader cannot read is refused on the revision that repoints it. Asked again on
    /// every settled re-check of the standing Read. A fold grant does not depend on the revision.</para>
    ///
    /// <para>🚨 The rule's answer is part of the ONE outcome stream, never a second verdict combined
    /// beside it (review of #7504, threads 4404991980 and 4404992100). Combined beside it, a pending
    /// marker was filtered out ahead of the rule's switch, so a rule check started under the grant
    /// stayed subscribed through the re-check a revocation began and could still admit the revision
    /// on its stale answer; and a rule check that never answered was bounded by nothing once the
    /// revision's first verdict was in. Here the pending marker reaches the switch and cancels that
    /// check, and a rule check in flight IS a pending marker — so it shares the unresolved transition's
    /// one deadline in <see cref="DeclaredReadSubscriptionFollow.VerdictOf"/>, and past it is a refusal.
    /// A rule refusal is a definitive denial, handed to the type's declared point read exactly as the
    /// admission does (<see cref="AdmittedThroughDeclaration"/>); a rule that faults or reaches no
    /// verdict is undetermined — refused.</para>
    /// </summary>
    private IObservable<PermissionCheckOutcome?> StandingReadOf(
        IObservable<StandingRead> standing, MeshNode revision, AccessContext captured)
        => standing
            .Select(read => read.Outcome is { IsGranted: true } && read.ViaRule
                ? Observable.Defer(() => ReadRuleVerdictOn(revision, captured))
                    .Take(1)
                    .Select(verdict => verdict switch
                    {
                        true => PermissionCheckOutcome.Granted,
                        false => PermissionCheckOutcome.Denied,
                        null => PermissionCheckOutcome.Undetermined(
                            $"the read rule reached no verdict on a revision of '{revision.Path}'"),
                    })
                    .Catch((Exception ex) =>
                    {
                        logger.LogWarning(ex,
                            "MeshNodeStreamCache: the read rule could not decide a revision of {Path} for {User} — undetermined, refused",
                            revision.Path, captured.ObjectId);
                        return Observable.Return(PermissionCheckOutcome.Undetermined(
                            $"the read rule failed on a revision of '{revision.Path}' ({ex.GetType().Name})"));
                    })
                    .DefaultIfEmpty(PermissionCheckOutcome.Undetermined(
                        $"the read rule answered nothing on a revision of '{revision.Path}'"))
                    .Select(outcome => (PermissionCheckOutcome?)outcome)
                    .StartWithInline((PermissionCheckOutcome?)null)
                : Observable.Return(read.Outcome))
            .Switch();

    /// <summary>
    /// What re-decides a followed standing Read (<see cref="FollowStandingRead"/>): the initial
    /// re-check (<c>false</c> — through the verdict cache) once <paramref name="signals"/> are
    /// ATTACHED, then every signal (<c>true</c> when it must bypass that cache).
    ///
    /// <para>🚨 <b>One at a time.</b> The signals commit on whatever thread their source runs on, and
    /// the initial re-check is emitted on the subscribing thread, so the two can arrive together.
    /// They are merged — Rx's <c>Merge</c> forwards under one gate — never written into the same
    /// observer from both threads. That observer feeds a <c>Switch</c>, which takes a new inner's id
    /// under its gate but swaps the inner subscription OUTSIDE it: two triggers delivered at once
    /// could leave the OLDER inner installed, disposing the newest re-check while ignoring the
    /// older one's answer, so the standing Read stayed pending until the permission-establishment
    /// budget refused a reader whose grant stood (MeshWeaver Graph.Test
    /// <c>OpenSubscriptionEndsWithTheReadTest</c>, refused exactly one budget after it opened).</para>
    ///
    /// <para><b>Attached first.</b> <c>Merge</c> subscribes its sources in order, so the signals are
    /// attached before the initial re-check is emitted: a commit that lands while that re-check
    /// reads is still announced. A <c>StartWith</c> would emit before attaching and lose it.</para>
    /// </summary>
    /// <param name="signals">The access signals; <c>true</c> when the re-check must bypass the verdict cache.</param>
    /// <returns>The serialized triggers, the initial one emitted after the signals are attached.</returns>
    internal static IObservable<bool> ReDecisionTriggers(IObservable<bool> signals)
        => InlineRxOperators.MergeInline(signals, Observable.Return(false));

    /// <summary>One settled (or, as <see cref="Pending"/>, in-flight) re-check of a followed standing Read.</summary>
    /// <param name="Outcome">The verdict; <c>null</c> while a re-check is in flight.</param>
    /// <param name="ViaRule">Whether the grant came from the node type's read rule rather than the permission fold.</param>
    private sealed record StandingRead(PermissionCheckOutcome? Outcome, bool ViaRule)
    {
        public static readonly StandingRead Pending = new(null, false);
    }

    /// <summary>
    /// The inputs of ONE followed read beyond its path: the scopes whose access commits can move it and
    /// the partition of the MainNode the newest revision points at. Written from the revision pipeline,
    /// read from the signal filters on whatever thread a signal arrives.
    /// </summary>
    private sealed class FollowedReadInputs(string path)
    {
        private volatile Holder current = new(null, DeclaredPointRead.ReadScopes(path), null);

        private sealed record Holder(string? MainNode, ImmutableHashSet<string> Scopes, string? MainNodePartition);

        public ImmutableHashSet<string> Scopes => current.Scopes;

        public string? MainNodePartition => current.MainNodePartition;

        public void Saw(MeshNode revision)
        {
            var mainNode = string.IsNullOrEmpty(revision.MainNode) ? null : revision.MainNode.Trim('/');
            if (string.Equals(current.MainNode, mainNode, StringComparison.OrdinalIgnoreCase))
                return;
            current = new Holder(mainNode, DeclaredPointRead.ReadScopes(path, mainNode),
                mainNode is null ? null : PartitionOf(mainNode));
        }
    }

    private static IObservable<MeshNode> GateOnRead(
        Permission perms, IObservable<MeshNode> shared, string path, AccessContext user)
    {
        if (perms.HasFlag(Permission.Read))
            return shared;
        return Observable.Throw<MeshNode>(new UnauthorizedAccessException(
            $"User '{user.ObjectId}' lacks Read permission on '{path}'"));
    }

    /// <summary>
    /// Evaluates <paramref name="captured"/>'s effective permissions on
    /// <paramref name="path"/> LOCALLY via the security service
    /// (<c>hub.GetEffectivePermissions</c> → <c>PermissionEvaluator</c>), cached per
    /// <c>(path,user)</c> for <see cref="AccessTtl"/>. Backs the read gate
    /// (<see cref="GetStreamRaw"/>); writes are gated separately by the owning hub's
    /// <c>[RequiresPermission(Update)]</c> on <c>PatchDataRequest</c>. No hub
    /// round-trip — the scope walk resolves access defined on the partition / main
    /// node, so a satellite / cell sub-path with no hub of its own can never wedge
    /// the gate.
    /// </summary>
    private IObservable<(Permission Permissions, bool Undetermined, bool ViaRule)> ProbeEffectivePermissions(
        string path, AccessContext captured, bool bypassCache = false)
    {
        var key = BuildAccessCacheKey(path, captured);
        return Observable.Defer(() =>
        {
            // The generation is read BEFORE the evaluation, so a fold input that commits while it
            // runs leaves the stored verdict stamped with the generation it was not computed from;
            // and a verdict evaluated while a commit is IN FLIGHT is answered but never cached (see
            // ReadAccessGeneration).
            var (generation, cacheable) = ReadAccessGeneration(path);

            // Cache hit ⇒ short-circuit the evaluation — only while the fold's inputs are the ones
            // the verdict was computed from (a grant, deny, policy, membership or role written since
            // makes it stale at once, in either direction) and within the TTL. The entry keeps
            // whether its denial was UNDETERMINED, so a cached "could not check" is never mistaken
            // for a definitive denial.
            if (!bypassCache
                && _access.TryGetValue(key, out var cached)
                && cached.Generation == generation
                && cached.ValidUntil > DateTimeOffset.UtcNow)
            {
                return Observable.Return((cached.Permissions, cached.Undetermined, cached.ViaRule));
            }

            // Miss ⇒ evaluate the user's effective permissions LOCALLY via the
            // security service (PermissionEvaluator), NOT a GetPermissionRequest
            // round-trip to the owning per-node hub.
            //
            // 🚨 Why local, not a hub probe: GetEffectivePermissions walks the
            // path's scope hierarchy — root, partition, every ancestor, the node
            // itself — so access defined on the MAIN node (the partition / owning
            // node where AccessAssignments live) covers every satellite under it:
            // "who can read the main node can read all its satellites." Asking the
            // security service for the PATH is therefore sufficient; there is no
            // need to first resolve the main node, and no need to reach the leaf's
            // own hub.
            //
            // The old GetPermissionRequest round-trip targeted new Address(path).
            // For a satellite / cell sub-path with no hub of its own — e.g.
            // {thread}/{messageId} the GUI subscribed to but that was never
            // persisted, or a brand-new thread — routing returns NotFound and
            // nothing answers, so the probe blocked the full 15s timeout and the
            // side-panel subscribe spun forever. Local evaluation has no such
            // dependency: it resolves from the cached AccessAssignment streams and
            // emits immediately (the partition owner gets Admin via the scope walk).
            //
            // Restore the caller's captured context across the SYNCHRONOUS evaluator
            // capture so claim-based (Bearer-token) roles on AccessContext.Roles
            // resolve — PermissionEvaluator snapshots accessService.Context on the
            // calling thread before any Rx scheduler hop.
            var accessService = meshHub.ServiceProvider.GetService<AccessService>();
            using (accessService?.SwitchAccessContext(captured)
                   ?? System.Reactive.Disposables.Disposable.Empty)
            {
                return meshHub.GetEffectivePermissions(path, captured.ObjectId)
                    .Take(1)
                    // The node type's own Read rule is the authority the RLS validator and the
                    // delivery gate already consult (#3061); this gate is the third read seam and
                    // must not answer differently. Asked ONLY on a fold denial, so a granted read
                    // never pays for the node read.
                    .SelectMany(perms => perms.HasFlag(Permission.Read)
                        ? Observable.Return((Permissions: perms, Undetermined: false, ViaRule: false))
                        : ReconsiderReadThroughNodeTypeRule(path, captured)
                            .Select(verdict => verdict == true
                                ? (Permissions: perms | Permission.Read, Undetermined: false, ViaRule: true)
                                : (Permissions: perms, Undetermined: verdict is null, ViaRule: false)))
                    .Do(probe =>
                    {
                        if (cacheable)
                            _access[key] = new AccessEntry(
                                probe.Permissions, DateTimeOffset.UtcNow + AccessTtl, generation, probe.Undetermined, probe.ViaRule);
                    });
            }
        });
    }

    /// <summary>
    /// Re-decides a DENIED read through the node's <see cref="INodeTypeAccessRule"/> for
    /// <see cref="NodeOperation.Read"/> — the same second opinion <c>RlsNodeValidator</c> and the
    /// <c>[RequiresPermission]</c> delivery gate take, through the same
    /// <see cref="NodeTypeAccessRuleGate"/> helpers, so a node type that DECLARES who may read it is
    /// readable through this cache exactly when it is readable through a query or a subscription.
    /// Without it a rule's read grant held at two seams and was refused at the third — the one every
    /// <c>GetMeshNodeStream</c> view goes through.
    ///
    /// <para>Emits <c>true</c> only on a rule GRANT. No node at the path, no rule for its type and a
    /// rule refusal emit <c>false</c> — a DEFINITIVE denial. A rule that faults or reaches no verdict
    /// emits <c>null</c> — UNDETERMINED, still refused, and never handed on to a declared point read
    /// as if it were a denial. Fail-closed either way.</para>
    /// </summary>
    private IObservable<bool?> ReconsiderReadThroughNodeTypeRule(string path, AccessContext captured)
        => NodeTypeAccessRuleGate.ReadSubjectNode(meshHub, path)
            .SelectMany(node => ReadRuleVerdictOn(node, captured))
            .Catch((Exception ex) =>
            {
                logger.LogDebug(ex,
                    "MeshNodeStreamCache: could not apply the node-type read rule at {Path} — the fold's denial stands, UNDETERMINED",
                    path);
                return Observable.Return<bool?>(null);
            });

    /// <summary>
    /// The node type's <see cref="NodeOperation.Read"/> rule asked about ONE node — a stored one
    /// (<see cref="ReconsiderReadThroughNodeTypeRule"/>) or a revision about to be forwarded
    /// (<see cref="FollowStandingRead"/>). <c>true</c> on a grant; <c>false</c> for no node, no rule or
    /// a refusal; <c>null</c> when the rule reached no verdict.
    /// </summary>
    private IObservable<bool?> ReadRuleVerdictOn(MeshNode? node, AccessContext captured)
    {
        if (node is null
            || NodeTypeAccessRuleGate.Find(meshHub, node.NodeType, NodeOperation.Read) is not { } rule)
            return Observable.Return<bool?>(false);
        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Read,
            Node = node,
            AccessContext = captured
        };
        // 🚨 Run AS the reader (review of #7504, thread 4404992039): setting the validation context's
        // AccessContext does not set the ambient one, and a rule that delegates to the permission fold
        // (SatelliteAccessRule → CheckPermission) is evaluated under the AMBIENT context — whose
        // IsApiToken drives the API-token clamp. Asked about a revision, this runs on whatever thread
        // delivered it (the shared stream's privileged identity), so without the switch a token
        // reader was decided as someone else. The same scope DeclaredPointRead's standard read uses.
        return meshHub.ServiceProvider.GetService<AccessService>()
            .RunAs(captured, () => NodeTypeAccessRuleGate.EvaluateUnlessLocked(meshHub, rule, context, captured.ObjectId, logger))
            .Select(outcome => outcome.IsGranted ? true : outcome.IsUndetermined ? (bool?)null : false);
    }

    // 🚨 PRIVATE raw write — does NOT deserialize JsonElement Content before the
    // lambda. The interface no longer exposes a bare Update(path, fn): callers
    // MUST pass JsonSerializerOptions (Update(path, fn, options)) so an update
    // reading `curr.Content as MyType` sees the real value instead of null (which
    // returned the node unchanged → the write silently no-opped).
    private IObservable<MeshNode> UpdateRaw(
        string path, Func<MeshNode, MeshNode> update, bool allOrNothing = false)
    {
        // The underlying MeshNodeStreamHandle.Update already wraps with
        // CarryAccessContext, so writes through the cache automatically carry
        // the caller's user identity into the partition write. No additional
        // wrap needed here. See AccessContextPropagation.md.
        //
        // Per-path mirror-side serialization: see the _updateQueues field
        // comment. Concurrent in-mirror Update calls would otherwise race
        // their `current` snapshot and emit overlapping array-replacement
        // patches that the RFC 7396 owner-side merge cannot resolve (lists
        // collapse to the last writer). Serializing per path makes each
        // lambda observe its predecessor's effect.
        // Late writes surface an observable terminal, including a Dispose racing admission.
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return Observable.Throw<MeshNode>(new ObjectDisposedException(nameof(MeshNodeStreamCache)));

        // STORM BREAKER (write side): if this path's owner is in a known missing-node failure
        // window, fast-fail rather than enqueue another PatchDataRequest the owner can't
        // activate. Same negative cache as the read-side GetStreamRaw breaker, so a missing-node
        // path can never storm the mesh from either direction. Only a real CreateNode brings a
        // non-existent node into being — an Update can't.
        //
        // 🚨 …but only a window a WRITE minted (#6045/#6046). A READ's miss is "absent when I
        // looked", and on a multi-replica mesh the one event that retracts it — the create's
        // change notification — reaches THIS process only when the cross-process relay
        // (PostgreSQL LISTEN) delivers it. Answering a write from that verdict made the first
        // write after another replica's ACKNOWLEDGED create fail "No node found" for as long as
        // the notification was late: the steward's exact line. A write is the caller asserting
        // the node exists, so it re-asks the OWNER once — the authoritative answer — and the
        // storm bound is kept by the write's own verdict: a write that still meets a missing
        // node records a MintedByWrite window, which fast-fails every later write as before.
        if (_negative.TryGetValue(path, out var negWrite)
            && IsCurrentNegative(path, negWrite)
            && negWrite.OpenUntil > DateTimeOffset.UtcNow
            && IsMissingNodeFailure(negWrite.Error))
        {
            if (negWrite.MintedByWrite)
                return Observable.Throw<MeshNode>(negWrite.Error);
            // The read's faulted entry replays its terminal to whoever reuses it, so drop it:
            // the write's dispatch then opens a FRESH upstream instead of failing on the read's
            // stale error. Same teardown the breaker's own re-probe uses (EvictFaultedEntry).
            EvictFaultedEntry(path, "write past a read-minted window");
        }

        var result = new ReplaySubject<MeshNode>();
        var seq = System.Threading.Interlocked.Increment(ref _updateSeq);
        logger.LogDebug(
            "[UpdateQueue] ENQUEUE path={Path} seq={Seq} enteredAt={EnteredAt}",
            path, seq, DateTimeOffset.UtcNow);
        EnqueueUpdate(new UpdateRequest(
            update, result, path, seq, DateTimeOffset.UtcNow, FullNode: null, Caller: CaptureCaller(),
            AllOrNothing: allOrNothing));
        return result;
    }

    /// <summary>
    /// The enqueuing thread's identity, read SYNCHRONOUSLY so it is still inside whatever scope the
    /// caller established (a user's <c>delivery.AccessContext</c>, or an infrastructure caller's
    /// <c>ImpersonateAsSystem</c>). Carried on <see cref="UpdateRequest"/> and re-established around
    /// the dispatch — see the <c>Caller</c> field's comment for why the dispatch cannot read it
    /// itself (issue #919).
    /// </summary>
    private AccessContext? CaptureCaller()
    {
        var accessService = meshHub.ServiceProvider.GetService<AccessService>();
        return accessService?.Context ?? accessService?.CircuitContext;
    }

    // Conflict-NACK retry policy: how many times a field-merge Update is re-enqueued after the

    // owner refused it on a stale base, and how long to wait so the mirror can catch the

    // intervening write. Measured 2026-08-27 on memex: two pods stamping compile status on the

    // SAME NodeType node ('Store/Plugin') conflicted, the surfaced NACK wedged type preparation,

    // and every course cover rendered the "build did not settle" fallback (#2463's class).

    internal const int MaxConflictRetries = 2;

    internal static readonly TimeSpan ConflictRetryDelay = TimeSpan.FromMilliseconds(400);

    private long _updateSeq;

    /// <summary>
    /// Atomically publishes one queue owner per path. Only the stored Lazy is initialized;
    /// losing candidates have no subscription to orphan or dispose. The optional internal seam
    /// lets the regression force two cold factories to overlap before either candidate is stored.
    /// </summary>
    internal UpdateQueueEntry GetOrCreateUpdateQueue(string path, Action? beforePublication = null)
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var lazy = _updateQueues.GetOrAdd(path, key =>
            {
                Lazy<UpdateQueueEntry>? candidate = null;
                candidate = new Lazy<UpdateQueueEntry>(() => CreateUpdateQueue(key, candidate!),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                beforePublication?.Invoke();
                return candidate;
            });
            var queue = lazy.Value;
            // Dispose can see an unpublished/uninitialized candidate. The initializer owns that
            // race: stop its materialized queue rather than leave it beyond the teardown snapshot.
            if (Volatile.Read(ref _disposed) != 0)
            {
                queue.Stop(new ObjectDisposedException(nameof(MeshNodeStreamCache)));
                _updateQueues.TryRemove(new KeyValuePair<string, Lazy<UpdateQueueEntry>>(path, lazy));
                throw new ObjectDisposedException(nameof(MeshNodeStreamCache));
            }
            if (queue.IsLive) return queue;
            _updateQueues.TryRemove(new KeyValuePair<string, Lazy<UpdateQueueEntry>>(path, lazy));
        }
    }

    private UpdateQueueEntry CreateUpdateQueue(string path, Lazy<UpdateQueueEntry> owner)
    {
        var queue = new UpdateQueueEntry(logger);
        queue.Subscription.Disposable = BuildUpdateQueueObservable(path, queue).Subscribe(
            _ => { },
            ex =>
            {
                logger.LogError(ex, "[UpdateQueue] queue pipeline FAULTED path={Path} — evicting dead queue", path);
                queue.Stop(ex);
                _updateQueues.TryRemove(new KeyValuePair<string, Lazy<UpdateQueueEntry>>(path, owner));
            });
        return queue;
    }

    private void EnqueueUpdate(UpdateRequest request)
    {
        try
        {
            // A stale reference can lose admission to retirement; only UNACCEPTED work re-resolves
            // the owner, like GetEntry's pin-or-recreate loop. Accepted work is never replayed here.
            while (!GetOrCreateUpdateQueue(request.Path).TryEnqueue(request)) { }
        }
        catch (ObjectDisposedException ex)
        {
            request.Result.OnError(ex);
        }
    }

    internal bool TryReleaseUpdateQueue(string path, TimeSpan idleWindow)
    {
        if (!_updateQueues.TryGetValue(path, out var lazy) || !lazy.IsValueCreated
            || !lazy.Value.TryMarkIdleRetired(idleWindow))
            return false;
        lazy.Value.Stop(new ObjectDisposedException("Idle update queue"));
        _updateQueues.TryRemove(new KeyValuePair<string, Lazy<UpdateQueueEntry>>(path, lazy));
        logger.LogDebug("[UpdateQueue] EVICTED path={Path} reason=Idle", path);
        return true;
    }

    /// <summary>
    /// Builds the per-path Concat pipeline that processes <see cref="UpdateRequest"/>s
    /// serially. Each request applies its patch through the local <c>Handle</c>
    /// (LOCAL_EMIT) and the CALLER's terminal is delivered there and then — it does NOT wait
    /// for the patch's echo from the owner. The former 3-second echo wait DEADLOCKED when the
    /// echo could never arrive (a write to a freshly-created node defers on the owner's
    /// [Initialize] gate; or the writing hub's own action block is the one that would deliver
    /// the echo) and otherwise serialised 3s per update. Per-stage timing logs:
    /// ENQUEUE → START → LOCAL_EMIT → COMPLETE; missing LOCAL_EMIT = Handle.Update hung, and
    /// ADVANCE_WITHOUT_HANDOFF = the slot was released on the bound rather than on a verdict.
    ///
    /// <para>🚨 This used to add: "the owning node hub's single-threaded action block already
    /// serialises patches, so the next queued Update sees post-patch state via the local Handle."
    /// The first clause is true and the second does not follow from it — and nothing delivered it.
    /// The owner serialises the APPLY; the successor reads this hub's MIRROR, which advances only on
    /// the echo this queue deliberately does not wait for. So under load write N+1 diffed against
    /// state older than write N's, shipped that as its base, and the owner refused the conflicting
    /// leaves of a write that nothing was concurrent with (#2305 / #2291). The invariant is now
    /// DELIVERED rather than asserted: the predecessor's locally-computed node is handed to the
    /// successor via <see cref="UpdateQueueEntry.TakePendingSelfWrite"/>, and <c>MeshNodeStreamHandle.PatchBaseSource</c>
    /// prefers it only while the mirror carries nothing newer.</para>
    ///
    /// <para>🚨 …and the SLOT is released by that hand-off, not by LOCAL_EMIT (#2346). For a busy
    /// owner LOCAL_EMIT is <c>UpdateRemote</c>'s optimistic snapshot, which says nothing about the
    /// node's state, so releasing on it re-opened the very hole the hand-off closes — on exactly the
    /// loaded runs where it matters. The caller still gets its terminal at LOCAL_EMIT; only the next
    /// QUEUED write waits.</para>
    /// </summary>
    private IObservable<MeshNode> BuildUpdateQueueObservable(string path, UpdateQueueEntry queue) =>
        queue.Subject
            .Select(req => Observable.Defer<MeshNode>(() =>
            {
                var waitedToStart = (DateTimeOffset.UtcNow - req.EnteredAt).TotalMilliseconds;
                logger.LogDebug(
                    "[UpdateQueue] START path={Path} seq={Seq} waitedInQueue={WaitedMs}ms",
                    path, req.Seq, waitedToStart);
                var entry = GetEntry(path);
                // 🚨 issue #919 — re-establish the ENQUEUER's identity for the whole dispatch. This
                // Defer is subscribed by the Concat, which for every request after the first runs on
                // the PREDECESSOR's settle thread, not the caller's: the caller's
                // `using (ImpersonateAsSystem())` / handler AccessContext is gone by then. Both
                // Handle.Update/Overwrite (UpdateRemote's eager capture for the outbound patch) AND
                // the initial-state SubscribeRequest it opens read the ambient identity right here,
                // so without this the queued write goes out unattributed and, on a partition whose
                // grants are missing, its initial-state read is refused → "Update aborted: no initial
                // state arrived … within 30s" (the Store self-heal deadlock: the repair could not
                // even record its own progress). Only re-stamp when the enqueuer HAD an identity —
                // a genuinely context-less caller keeps failing closed, as it must.
                var accessService = meshHub.ServiceProvider.GetService<AccessService>();
                using var callerScope = req.Caller is not null && accessService is not null
                    ? accessService.SwitchAccessContext(req.Caller)
                    : null;
                // 🚨 Consume the predecessor's locally-computed state from this queue owner. Taken
                // (and REMOVED) here rather than read in place so it can only ever inform the single
                // next write: if this one produces no local emit, the write after it reads the mirror.
                var (pendingSelfWrite, handedBaseVersion) = queue.TakePendingSelfWrite();
                long? committedVersion = null;
                var order = queue.BeginTurn(req) with
                {
                    HandedBaseVersion = handedBaseVersion,
                    Committed = version => committedVersion = version
                };

                // 🚨 THE QUEUE'S ADVANCE SIGNAL — issue #2346, and the residual half of #2305 / #2291.
                //
                // The queue exists so each write diffs against the state its predecessor produced.
                // That only holds if the successor starts after the predecessor's outcome is KNOWN,
                // and until now it did not: the slot was released by the caller's terminal, which for
                // a busy owner is UpdateRemote's OPTIMISTIC emit at UpdateResponseWaitBound (~2s) —
                // a signal that carries no information about the node's state at all. So on exactly
                // the runs where the owner is slow (a loaded CI runner; a grain still activating) the
                // hand-off below never happened, the successor fell back to `mirror.Take(1)` — the
                // node as it stood BEFORE its predecessor's patch — and the owner refused the
                // conflicting leaves of a write that nothing was concurrent with. #2305's fix closed
                // the fast path and left this one open, which is why the symptom it names came back
                // on a tree that already contained it.
                //
                // The slot is now released by the HAND-OFF: the owner's ack (early or late) publishing
                // the successor's base, a no-op, or a terminal error — never the optimistic emit. The
                // CALLER's terminal is untouched and still prompt (req.Result below is fed exactly as
                // before), so nothing regresses for the GUI; only the next QUEUED write waits, and it
                // waits for the one fact it cannot proceed correctly without.
                var handoff = new AsyncSubject<System.Reactive.Unit>();
                var handoffSettled = 0;
                void SettleHandoff()
                {
                    if (System.Threading.Interlocked.Exchange(ref handoffSettled, 1) != 0) return;
                    handoff.OnNext(System.Reactive.Unit.Default);
                    handoff.OnCompleted();
                }

                void Run(UpdateRequest req, MeshNode? pendingSelfWrite)
                {
                    var negativeClaim = BeginNegativeProbe(path);
                    // FullNode set ⇒ overwrite (ChangeType.Full wholesale replace); else field-merge.
                    var isOverwrite = req.FullNode is not null;
                    var update = isOverwrite
                        // An Overwrite asserts the whole node, so it needs no base and leaves none: the
                        // write after it re-reads the mirror, as it must. It publishes no hand-off either,
                        // so its slot is released by its own terminal (below) — an overwrite must never
                        // sit out the QueueAdvanceBound waiting for a signal that cannot come.
                        ? entry.Handle.Overwrite(req.FullNode!)
                        // 🚨 The successor's base is published by the write path itself, not read off the
                        // emission below: the emission has been re-typed for callers, and re-serialising a
                        // re-typed node need not reproduce the JSON the diff was built from. The callback
                        // fires only on the owner's ACK (or a no-op) — a rejected or retried write
                        // publishes nothing, so the entry stays removed and the next write reads the
                        // mirror, exactly as it did before this change.
                        : entry.Handle.UpdateQueued(
                            req.Update, pendingSelfWrite,
                            local =>
                            {
                                // null ⇒ the verdict is in but there is no base to hand forward (a
                                // re-enqueued attempt, a late terminal NACK). Release the slot; the
                                // successor re-reads the mirror, which is correct for those cases.
                                // A verdict that arrives after the next write started informs nobody:
                                // it is older than what that write hands forward.
                                if (local is not null && !order.Overtaken())
                                    queue.SetPendingSelfWrite(local, committedVersion);
                                SettleHandoff();
                            },
                            allOrNothing: req.AllOrNothing, order: order with { IsRepeat = req.Attempt > 0 });

                    // 🚨 Deliver the write's terminal to the caller's result on a subscription
                    // whose lifetime is INDEPENDENT of the queue slot. entry.Handle.Update is
                    // UpdateRemote, which now BOUNDS its wait for the owner's PatchDataResponse
                    // (UpdateResponseWaitBound, ~2s): it emits as soon as the activity is STARTED
                    // (the patch is accepted) and fails fast on a denial/rejection, but on a
                    // busy-owner timeout it falls back to the optimistic snapshot rather than
                    // wait for the round to finish — killing the old 30s "Response did not arrive
                    // in time" GUI stall. RLS is still enforced authoritatively by the owner and a
                    // genuine denial still surfaces fail-fast on the caller's OnError. Tracked in
                    // _inflightWrites for mid-flight cache disposal; self-removes on terminal so
                    // it never accumulates.
                    var inflight = new System.Reactive.Disposables.SingleAssignmentDisposable();
                    _inflightWrites[inflight] = 0;
                    queue.Inflight.Add(inflight);
                    var sawLocalEmit = false;
                    var keepNegativeClaim = 0;
                    void Settle()
                    {
                        if (Volatile.Read(ref keepNegativeClaim) == 0)
                            CompleteNegativeProbe(path, negativeClaim);
                        _inflightWrites.TryRemove(inflight, out _);
                        queue.Inflight.Remove(inflight);
                        try { inflight.Dispose(); } catch { /* best-effort */ }
                    }
                    inflight.Disposable = update.Finally(Settle).Subscribe(
                        node =>
                        {
                            logger.LogDebug(
                                "[UpdateQueue] LOCAL_EMIT path={Path} seq={Seq} elapsedFromStart={ElapsedMs}ms",
                                path, req.Seq, (DateTimeOffset.UtcNow - req.EnteredAt).TotalMilliseconds);
                            // A successful write proves the owner is live ⇒ clear any storm-breaker
                            // window so reads/writes re-probe normally.
                            var invalidatedClaim = InvalidateNegativeProbe(path);
                            TryRemoveNegativeGeneration(path, invalidatedClaim, out _);
                            // Write activity refreshes the read entry's idle window — GetEntry
                            // pinned it at write START; touching again on each terminal keeps
                            // an in-flight write's upstream out of the idle sweep's reach.
                            entry.Touch();
                            sawLocalEmit = true;
                            req.Result.OnNext(node);
                            // An Overwrite leaves no base, so its terminal IS its hand-off — see above.
                            if (isOverwrite) SettleHandoff();
                        },
                        ex =>
                        {
                            logger.LogWarning(ex,
                                "[UpdateQueue] FAILED path={Path} seq={Seq} elapsedMs={ElapsedMs}",
                                path, req.Seq, (DateTimeOffset.UtcNow - req.EnteredAt).TotalMilliseconds);
                            // Storm-breaker (write side): a terminal "node/hub does not exist" failure
                            // opens the negative-cache window so subsequent writes AND reads fast-fail
                            // instead of re-enqueueing doomed PatchDataRequests against a hub that can't
                            // activate. Only missing-node failures record (not RLS denial / transient),
                            // so a legitimately-existing node is never falsely suppressed.
                            if (TryRecordWriteNegative(path, ex, negativeClaim))
                                Volatile.Write(ref keepNegativeClaim, 1);
                            entry.Touch();
                            // 🚨 A Conflict NACK is the owner PRESCRIBING the remedy: "re-read and
                            // re-apply". This queue re-invokes the caller's mutation on the CURRENT
                            // mirror on every attempt, so a bounded, delayed re-enqueue IS that remedy —
                            // the delay lets the mirror catch the intervening write that staled the
                            // base. Only field-merge Updates retry; the caller's Result stays untouched
                            // until the retried attempt settles (same ReplaySubject rides along).
                            if (ShouldRetryConflict(ex, req.FullNode is not null, req.Attempt, MaxConflictRetries)
                                // Run again after a later write, it would replace that one (#9206) —
                                // unless it is an all-or-nothing update, whose own guard decides again.
                                && (req.AllOrNothing || !order.Overtaken())
                                && System.Threading.Volatile.Read(ref _disposed) == 0)
                            {
                                var retry = req with { Attempt = req.Attempt + 1, EnteredAt = DateTimeOffset.UtcNow };
                                logger.LogInformation(
                                    "[UpdateQueue] CONFLICT path={Path} seq={Seq} — re-reading and re-applying (attempt {Attempt}/{Max})",
                                    path, req.Seq, retry.Attempt, MaxConflictRetries);
                                // The retry keeps this write's turn: the hand-off stays open, so the next
                                // write starts after it — or on QueueAdvanceBound, and then this write has
                                // been overtaken and is not run again (#9206).
                                Settle();
                                var retryTimer = new SingleAssignmentDisposable();
                                queue.Inflight.Add(retryTimer);
                                retryTimer.Disposable = Observable.Timer(ConflictRetryDelay)
                                    .Finally(() => queue.Inflight.Remove(retryTimer))
                                    .Subscribe(_ =>
                                {
                                    try
                                    {
                                        // The unresolved result pins this owner throughout the delay.
                                        // A retired owner's already-failed write must never reappear on
                                        // a replacement queue after its caller has received a terminal.
                                        if (System.Threading.Volatile.Read(ref _disposed) == 0
                                            && queue.IsLive && (req.AllOrNothing || !order.Overtaken()))
                                        {
                                            // The timer's thread carries no identity (issue #919).
                                            using var retryScope = retry.Caller is not null && accessService is not null
                                                ? accessService.SwitchAccessContext(retry.Caller)
                                                : null;
                                            Run(retry, null);
                                            return;
                                        }
                                    }
                                    catch (Exception retryEx)
                                    {
                                        logger.LogWarning(retryEx,
                                            "[UpdateQueue] conflict retry could not run path={Path} seq={Seq} — surfacing the original conflict",
                                            path, req.Seq);
                                    }
                                    req.Result.OnError(ex);
                                    SettleHandoff();
                                });
                                return;
                            }
                            req.Result.OnError(ex);
                            // Nothing landed, so there is no base to hand forward and nothing to wait
                            // for: the successor must re-read the mirror, and must do it NOW.
                            SettleHandoff();
                            Settle();
                        },
                        () =>
                        {
                            logger.LogDebug(
                                "[UpdateQueue] COMPLETE path={Path} seq={Seq} totalElapsed={ElapsedMs}ms",
                                path, req.Seq, (DateTimeOffset.UtcNow - req.EnteredAt).TotalMilliseconds);
                            entry.Touch();
                            req.Result.OnCompleted();
                            // Backstop for a write that completed without ever emitting: there is no
                            // verdict coming, so releasing the slot on the QueueAdvanceBound would be a
                            // pure stall. A completion that FOLLOWS a local emit is deliberately NOT a
                            // hand-off — that emission is the optimistic one, which is the whole defect.
                            if (!sawLocalEmit) SettleHandoff();
                            Settle();
                        });
                }

                Run(req, pendingSelfWrite);

                // 🚨 Advance the per-path queue on the HAND-OFF, or on QueueAdvanceBound.
                // NOT on req.Result: for a busy owner that first signal is UpdateRemote's OPTIMISTIC
                // emit, which says nothing about the node's state, and releasing the slot on it is
                // what let the successor diff against a base its predecessor had already superseded
                // (#2346 / the residual of #2305 — see the hand-off comment above). The caller's
                // terminal stays exactly as prompt as before; only the next queued write waits.
                // QueueAdvanceBound remains the backstop for an owner that never answers at all:
                // there the successor genuinely cannot know, and falling back to the mirror is the
                // old behaviour — no worse, and loud.
                return handoff
                    .Materialize()
                    .Select(_ => System.Reactive.Unit.Default)
                    .Take(1)
                    .Timeout(QueueAdvanceBound, Observable.Defer(() =>
                    {
                        logger.LogWarning(
                            "[UpdateQueue] ADVANCE_WITHOUT_HANDOFF path={Path} seq={Seq} bound={BoundMs}ms — the "
                            + "owner never acknowledged this write inside the bound, so the next queued write "
                            + "diffs against the mirror, which may not yet carry this one. Overlapping leaves "
                            + "can be refused at the owner (see MergeGuard).",
                            path, req.Seq, QueueAdvanceBound.TotalMilliseconds);
                        return Observable.Return(System.Reactive.Unit.Default);
                    }))
                    .Take(1)
                    .SelectMany(_ => Observable.Empty<MeshNode>());
            }).Finally(queue.ReleaseSlot))
            .Concat();

    /// <summary>
    /// Caller-typed read: every emitted MeshNode's <c>Content</c> is round-tripped
    /// through <paramref name="options"/> so the caller sees a typed domain
    /// instance (<c>ModelProviderConfiguration</c>, etc.) rather than the raw
    /// <c>JsonElement</c> the cache hub stores. See
    /// <see cref="IMeshNodeStreamCache.GetStream(string, JsonSerializerOptions)"/>.
    /// </summary>
    public IObservable<MeshNode> GetStream(string path, JsonSerializerOptions options) =>
        AsTheReader(TypeStream(GetStreamRaw(path), options, logger, contentTypeRegistry, degradations, ensureRegistered));

    /// <summary>
    /// 🚨 SHARED EMISSIONS ARRIVE AS THE READER. Every reader of a path (or a query) shares ONE
    /// replayed entry, and a change reaches them all from one emission on one thread — under the
    /// writer's delivery identity, the cache's own plumbing identity, or (for an emission held for a
    /// type registration) the identity of whichever reader's registration attempt answered it. A
    /// DIRECT reader of this cache (in-mesh NodeType code reaches it without the
    /// <c>GetMeshNodeStream</c> handle's wrapper) whose continuation writes, posts or reads with a
    /// permission check would act as that identity. So a PERSON reading here gets its own view that
    /// restores it around every emission, outside every shared stage.
    ///
    /// <para>Only a person is restored (<see cref="AccessService.ReaderOf"/>): infrastructure and
    /// System readers keep the shared observable itself — reference-stable, which the memoised
    /// query wrappers rely on — exactly as the handle's own wrapper treats them. Pinned by
    /// ASharedNodeCacheAnswersEachReaderAsItselfTest; Doc/Architecture/AccessContextPropagation →
    /// "Shared emissions arrive as the reader".</para>
    /// </summary>
    private IObservable<T> AsTheReader<T>(IObservable<T> shared)
    {
        var access = meshHub.ServiceProvider.GetService<AccessService>();
        var reader = AccessService.ReaderOf(access?.Context ?? access?.CircuitContext);
        return reader is null ? shared : shared.CarryAccessContext(meshHub.ServiceProvider, reader);
    }

    /// <summary>
    /// The body of <see cref="GetStream(string, JsonSerializerOptions)"/>: each raw emission typed
    /// through <paramref name="options"/>. 🚨 Plugins#2799 — when the content's type is BUILT but not
    /// yet registered on this replica, the emission waits for
    /// <paramref name="ensureRegistered"/> (the non-compiling registration,
    /// <see cref="ContentTypeOnDemandRegistration"/>) and is typed after it, so a read at boot gets
    /// typed content instead of an untyped element and a late re-type. Order is preserved
    /// (<c>Concat</c>): an emission never overtakes one that is waiting. Only content that is still
    /// untyped after the registration reaches the degradation record and its warning.
    /// </summary>
    internal static IObservable<MeshNode> TypeStream(
        IObservable<MeshNode> raw,
        JsonSerializerOptions options,
        ILogger logger,
        MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? contentTypeRegistry,
        ContentDegradationRegistry? degradations,
        Func<string, IObservable<ContentTypeRegistrationOutcome>>? ensureRegistered)
    {
        if (ensureRegistered is null)
            return raw.Select(node => ConvertContentJsonElementToTyped(node, options, logger, contentTypeRegistry, degradations));
        return raw
            .Select(node => string.IsNullOrEmpty(node.NodeType)
                ? Observable.Return(ConvertContentJsonElementToTyped(node, options, logger, contentTypeRegistry, degradations))
                : TypedWithoutDegrading(node, options, contentTypeRegistry, degradations) is { } typed
                ? Observable.Return(typed)
                : ensureRegistered(node.NodeType!)
                    .Take(1)
                    .Select(_ => ConvertContentJsonElementToTyped(node, options, logger, contentTypeRegistry, degradations)))
            .Concat();
    }

    /// <summary>
    /// The GetStream seam's conversion with the degrade branch removed: the typed node, or
    /// <c>null</c> when the content stays untyped (the caller then waits for the registration and
    /// converts again through <see cref="ConvertContentJsonElementToTyped"/>, which records and
    /// warns if it is still untyped).
    /// </summary>
    private static MeshNode? TypedWithoutDegrading(
        MeshNode node, JsonSerializerOptions options,
        MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? contentTypeRegistry,
        ContentDegradationRegistry? degradations)
    {
        if (node.Content is not JsonElement je)
            return node;
        var deserialized = je.Deserialize<object>(options);
        if (deserialized is not JsonElement degraded)
        {
            degradations?.ClearAfterTypedRead(node.NodeType);   // #9141 — typed: it resolves now
            return node with { Content = deserialized };
        }
        var recovered = contentTypeRegistry?.TryRecoverForNodeType(node.NodeType, degraded, options);
        if (recovered is not null)
        {
            degradations?.Clear(node.NodeType);
            return node with { Content = recovered };
        }
        return null;
    }

    /// <summary>
    /// Caller-typed write: deserialises the current MeshNode's <c>Content</c>
    /// via <paramref name="options"/> before invoking <paramref name="update"/>,
    /// then re-serialises the lambda's returned <c>Content</c> back to a
    /// <c>JsonElement</c> (still using <paramref name="options"/> so the
    /// <c>$type</c> discriminator is written) before the framework computes the
    /// JSON-merge patch. The cache hub's own serializer stays domain-agnostic.
    /// </summary>
    public IObservable<MeshNode> Update(
        string path,
        Func<MeshNode, MeshNode> update,
        JsonSerializerOptions options)
        => UpdateTyped(path, update, options, allOrNothing: false);

    /// <inheritdoc />
    public IObservable<MeshNode> UpdateAtomic(
        string path,
        Func<MeshNode, MeshNode> update,
        JsonSerializerOptions options)
        => UpdateTyped(path, update, options, allOrNothing: true);

    private IObservable<MeshNode> UpdateTyped(
        string path,
        Func<MeshNode, MeshNode> update,
        JsonSerializerOptions options,
        bool allOrNothing)
    {
        Func<MeshNode, MeshNode> wrapped = node =>
        {
            var typed = ConvertContentJsonElementToTyped(node, options, logger, contentTypeRegistry, degradations);
            var updated = update(typed);
            return ConvertContentTypedToJsonElement(updated, options);
        };

        // RLS on the write is enforced authoritatively by the OWNER: the
        // [RequiresPermission(Permission.Update)] gate on PatchDataRequest posts
        // DeliveryFailure(Unauthorized) on denial, which UpdateRemote surfaces as
        // UnauthorizedAccessException on the caller's Rx OnError. The previous cache-only
        // client gate here was a stopgap for when UpdateRemote emitted purely optimistically
        // and swallowed the denial.
        //
        // 🚨 This used to add "the denial is posted by the pipeline gate ahead of the owner's
        // action block, so it returns within UpdateRemote's short response bound even while a
        // round is running". That was an ASSUMPTION, not a guarantee — the bound also covers
        // owner-hub activation and the pipeline's own permission fold, either of which can
        // dominate under load — and the whole of #2661 hung off it: when the denial lost that
        // race, UpdateRemote had already completed the caller as a success and nothing anywhere
        // observed the refusal. Correctness no longer depends on the denial being fast:
        // UpdateRemote settles the caller on the owner's verdict wherever it arrives, early or
        // late (LatePatchResponseRegistry now watches DeliveryFailure as well as
        // PatchDataResponse), and never on a bound expiring.
        return UpdateRaw(path, wrapped, allOrNothing);
    }

    /// <inheritdoc />
    public IObservable<MeshNode> Overwrite(string path, MeshNode node, JsonSerializerOptions options)
    {
        // Serialise typed Content → JsonElement via the CALLER's options (writes the $type
        // discriminator) before the node reaches the domain-agnostic cache hub — same outbound
        // conversion Update does. The owner reads it back as the registered typed Content.
        var jsonNode = ConvertContentTypedToJsonElement(node, options);
        return OverwriteRaw(path, jsonNode);
    }

    // 🚨 PRIVATE raw overwrite — enqueues a FULL-node write on the per-path serial queue so it
    // serialises against concurrent Updates on the same path (same queue as UpdateRaw). The
    // queued request carries the full node; BuildUpdateQueueObservable dispatches it to
    // Handle.Overwrite (ChangeType.Full) instead of Handle.Update.
    private IObservable<MeshNode> OverwriteRaw(string path, MeshNode node)
    {
        // Disposed-cache guard — see UpdateRaw. A late overwrite after Dispose() must not hit the
        // retired queue owner; return a graceful observed terminal, never a throw.
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return Observable.Throw<MeshNode>(new ObjectDisposedException(nameof(MeshNodeStreamCache)));

        var result = new ReplaySubject<MeshNode>();
        var seq = System.Threading.Interlocked.Increment(ref _updateSeq);
        logger.LogDebug(
            "[UpdateQueue] ENQUEUE-OVERWRITE path={Path} seq={Seq} enteredAt={EnteredAt}",
            path, seq, DateTimeOffset.UtcNow);
        // Update func is a placeholder (never invoked — the FullNode branch is taken).
        EnqueueUpdate(new UpdateRequest(
            static n => n, result, path, seq, DateTimeOffset.UtcNow, node, CaptureCaller()));
        return result;
    }


    /// <summary>
    /// TRUE when a failed queued write should be re-enqueued instead of surfaced: the owner
    /// answered with a Conflict NACK ("re-read and re-apply"), the request is a field-merge
    /// Update (an Overwrite carries no base — its conflicts mean something else), and the
    /// bounded retry budget is not exhausted. Pure, so the policy is pinned by a unit test.
    /// </summary>
    internal static bool ShouldRetryConflict(Exception ex, bool isOverwrite, int attempt, int maxRetries) =>
        ex is MeshNodeStreamException { Error.Code: MeshNodeErrorCode.Conflict }
        && !isOverwrite
        && attempt < maxRetries;

    // internal, not private: UntypedContentDegradationReachesTheTraceSinkTest drives THIS method —
    // the production emitter — rather than a copy of it, so the reachability control cannot pass
    // against a shape the product no longer has (#3625).
    internal static MeshNode ConvertContentJsonElementToTyped(
        MeshNode node, JsonSerializerOptions options, ILogger logger,
        MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? contentTypeRegistry,
        ContentDegradationRegistry? degradations = null)
    {
        // Only convert when the cache emitted a raw JsonElement (the cache hub
        // doesn't know domain types, so Content lands here as JsonElement). If
        // the cache somehow already has a typed value (e.g. a same-process
        // caller already converted), pass through.
        if (node.Content is JsonElement je)
        {
            var deserialized = je.Deserialize<object>(options);
            // 🚨 Bad-data tolerance: Deserialize<object> degrades to a JsonElement again
            // when the caller's TypeRegistry can't resolve the $type discriminator. The
            // node then crosses the GetStream/GetMeshNodeStream boundary STILL untyped,
            // so every downstream `Content is X` / `as X` silently fails (renders empty,
            // reactive waits time out with no visible cause).
            if (deserialized is JsonElement degraded)
            {
                // Self-heal: the mesh-wide content-type registry is the ONE $type→CLR-Type map for
                // dynamically-compiled NodeTypes, independent of this (frozen, domain-agnostic) cache
                // hub's options. When it names the discriminator, re-type on the already-degraded path
                // (no hot-path cost) — this is what cures the GitSync-reimport-renders-empty bug
                // WITHOUT waiting for a manual recycle. Only genuinely-unresolvable content falls
                // through to the loud warning below.
                var recovered = contentTypeRegistry?.TryRecoverForNodeType(node.NodeType, degraded, options);
                if (recovered is not null)
                {
                    degradations?.Clear(node.NodeType);
                    return node with { Content = recovered };
                }

                // 🚨 The EXCEPTION ARGUMENT is load-bearing and is not decoration (#3625). A CI
                // shard's authoritative sink takes a record if and only if
                // `exception is not null && logLevel >= Warning` (XUnitFileLogger.Log →
                // TestTraceLog.AppendFault), so without one this warning could reach
                // collected-logs/_meshweaver-test-trace.log by construction NEVER — and the shard
                // gate that greps that directory (check-untyped-content.sh) therefore had no way
                // to fire at all. The job log is not an equivalent sink: it carries only the output
                // of tests that FAILED, and a degradation is overwhelmingly logged under a test
                // that passes. Reaching the sink is a property of the CALL, not of the wording.
                // 🚨 Plugins#2799 — during the boot registration window the verdict is not yet
                // decidable: the read is RECORDED (so /health names it) and the registration pass
                // writes this warning for whatever is still untyped when it settles
                // (ContentDegradationRegistry.SettleDeferredWarnings). Record-and-answer is one
                // atomic step with the settle, so a read racing the close is warned exactly once.
                // #6674 — the cause is classified ONCE, before the record: the deferred entry carries
                // it (a bind failure must survive the settle, which re-asks only registrations), and
                // the line and its attached marker name the same one.
                var discriminator = Discriminator(degraded);
                var unbound = UnboundContentType(node.NodeType, degraded, contentTypeRegistry);
                var deferred = degradations?.RecordClassifiedDeferringWarning(
                    node.NodeType, node.Path, "MeshNodeStreamCache.GetStream", discriminator, unbound) == true;
                if (!deferred)
                {
                    var cause = ContentDegradationCauses.For(unbound);
                    // Shape, never values: this line ships to the central log store (see ContentShapes).
                    var shape = ContentShapes.Describe(je);
                    logger.LogWarning(
                        new MeshNodeContentDegradedException(
                            "MeshNodeStreamCache.GetStream", node.Path, node.NodeType, rawJson: null)
                        {
                            Cause = cause,
                            Shape = shape,
                        },
                        "MeshNodeStreamCache.GetStream: Content for {Path} (nodeType {NodeType}) "
                        + "stayed an untyped JsonElement after deserialization ({Cause}) — downstream "
                        + "'Content is X'/'as X' consumers will fail (renders empty, reactive waits time out). "
                        + "Shape: {ContentShape}",
                        node.Path, node.NodeType, cause, shape);
                }
            }
            else
                degradations?.ClearAfterTypedRead(node.NodeType);   // #9141 — typed: it resolves now
            return node with { Content = deserialized };
        }
        return node;
    }

    /// <summary>
    /// WHY a node's content stayed untyped: the name of the REGISTERED content type its stored JSON
    /// did not bind to, or <c>null</c> when nothing registered resolves (a missing registration).
    /// <see cref="ContentDegradationCauses.For"/> turns it into the words of the warning. Two
    /// causes reach the same seam and need opposite repairs: a <c>$type</c> nothing in this process
    /// can resolve (a missing registration — register the type on the reading hub), and a type this
    /// process DOES know whose stored JSON no longer binds to it (a missing <c>required</c> member,
    /// a value contradicting its declared type — the DATA, or the contract, is what to fix).
    ///
    /// <para>🚨 Systemorph/MeshWeaver#6639: the second cause used to be reported as the first. The
    /// serializer's own warning (<c>ObjectPolymorphicConverter</c>: "Content for '…' could not be
    /// deserialized") names the type and the member but CANNOT name the node — a converter has no
    /// view of the record it is nested in — and this line, the one that names the node, blamed a
    /// registration that was not missing, and unbindable <c>MarkdownContent</c> rows were
    /// reported as a type problem nobody could act on.</para>
    /// </summary>
    private static string? UnboundContentType(
        string? nodeType, JsonElement degraded,
        MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? contentTypeRegistry)
    {
        if (contentTypeRegistry is null)
            return null;
        // 🚨 #6674 — precedence: a PRESENT $type decides; the NodeType mapping is the fallback only
        // when it is absent. The NodeType's type is taken only where the stored $type ADMITS it —
        // the same ContentDiscriminator rule TryRecoverForNodeType applies, which also keeps a short
        // name two packages share exact — so a contradictory $type is judged on its own and reported
        // as what it is, never as a bind failure of the NodeType's type.
        if (!string.IsNullOrEmpty(nodeType)
            && contentTypeRegistry.TryResolveByNodeType(nodeType, out var mapped)
            && MeshWeaver.Mesh.Services.ContentDiscriminator.Admits(degraded, mapped))
            return mapped.Name;
        var discriminator = Discriminator(degraded);
        return discriminator is not null && contentTypeRegistry.TryResolveByDiscriminator(discriminator, out var named)
            ? named.Name
            : null;
    }

    /// <summary>The stored <c>$type</c> of a degraded element, or <c>null</c> when it carries
    /// none. Read ONCE at the degradation, so <c>ContentDegradationRegistry.Unresolved</c> can
    /// re-ask the content-type registry by NAME later without keeping the document (#3645).
    /// Content without a <c>$type</c> stays legal by design (ContentDiscriminatorValidator), so a
    /// null here is an ordinary state, not a fault.</summary>
    private static string? Discriminator(JsonElement content) =>
        content.ValueKind == JsonValueKind.Object
        && content.TryGetProperty("$type", out var type)
        && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    // Truncated raw JSON for diagnostics — bad-data warnings include the offending
    // content so the corrupt row is identifiable in Loki without flooding the log.

    private static MeshNode ConvertContentTypedToJsonElement(MeshNode node, JsonSerializerOptions options)
    {
        // Already a JsonElement (or null) — nothing to do; the cache hub's
        // serializer can faithfully serialise it on the outbound patch.
        if (node.Content is null or JsonElement)
            return node;
        // Caller-typed Content — serialise via the CALLER'S options so the
        // $type discriminator is written. This makes the JSON-merge patch the
        // framework computes self-describing on the wire; the silo's own
        // type-aware serializer reads it back as the same typed value.
        return node with
        {
            Content = JsonSerializer.SerializeToElement(node.Content, options)
        };
    }

    // Process-wide synced-query cache. Replaces the legacy
    // ConditionalWeakTable<IWorkspace, SyncedQueryRegistry> in
    // SyncedQueryDataSourceExtensions — one registry, one set of
    // upstream subscriptions, regardless of how many workspaces ask. The
    // SyncedQueryMeshNodes runs on the cache hub's workspace so its
    // SubscribeRequests carry MeshNodeCacheIdentity; the secured
    // query surface short-circuits to raw upstream and no per-hub
    // AsyncLocal AccessContext leaks in.
    //
    // Thread-safety contract for GetQuery():
    //
    //   1. CREATION is lock-free atomic-swap over an ImmutableDictionary.
    //      N concurrent threads racing for the same id each construct a
    //      fresh observable chain; exactly one CAS-winner installs into
    //      the map. Avoids the ConcurrentDictionary footgun where the
    //      value factory can be invoked multiple times concurrently and
    //      every loser's side-effects leak.
    //
    //   2. CAS-LOSERS DO NOT LEAK because AutoConnect(1) is lazy —
    //      the upstream IMeshQueryCore subscription only opens when a
    //      consumer attaches Subscribe. Losers' discarded chains have
    //      no subscribers and never connect.
    //
    //   3. SUBSCRIPTION is thread-safe via ReplaySubject's internal lock
    //      (which backs .Replay(1)). Multiple threads calling .Subscribe
    //      on the cached observable serialise through the subject's
    //      gate; each subscriber sees OnNext invocations serially within
    //      itself.
    //
    //   4. EMISSIONS are serialised through .Synchronized() after the
    //      Replay buffer — defence-in-depth so downstream observers that
    //      assume single-threaded callbacks (the common case) hold even
    //      under heavy concurrent emission load from the change feed.
    //
    //   5. EVENTUAL CONSISTENCY: the upstream stays connected for the
    //      cache singleton's lifetime (AutoConnect(1) never disconnects).
    //      Change-feed events flow into Replay(1) in real time, so new
    //      subscribers attaching at any later point see the current
    //      snapshot, not a stale Initial.
    /// <summary>
    /// Every synced query registered under ONE cache id, indexed by the QUERY SET it was built
    /// from, plus the most recently registered of them for the lookup-only overload.
    ///
    /// <para>🚨 <b>The id alone is not the cache key — assuming it was is issue #1311.</b>
    /// <see cref="GetQuery(object, JsonSerializerOptions, string[])"/> is a get-or-create, and on
    /// a hit the old code returned the existing entry and DISCARDED the <c>queries</c> argument:
    /// it answered a question nobody had asked, silently. That is only sound if every caller's id
    /// fully determines its query set, and the compiler's does not —
    /// <c>NodeSources.CacheId</c> is <c>nodetype-sources:{nodeTypePath}</c> while the queries are
    /// expanded from the NodeType's author-editable <c>Sources</c>/<c>Tests</c>. Adding a
    /// <c>shared=@Other/Type/Source</c> on a RUNNING portal therefore could not take effect: the
    /// entry materialised before the edit kept serving the OLD queries, so the compile's source
    /// snapshot came back established, authorised and TOO NARROW. Being non-empty it won
    /// <c>RaceSourceSnapshot</c> instantly (0 ms, measured on memex), the direct probe's correct
    /// wider answer was discarded, and Roslyn — shown a short set — emitted a completely
    /// genuine-looking <c>CS0103</c> about code that was fine. <c>InstallSourcesWatcher</c>'s
    /// <c>DistinctUntilChanged</c> on (Sources, Tests), whose entire purpose is to re-resolve when
    /// the declaration changes, was a no-op against the frozen entry.</para>
    ///
    /// <para><b>Why index instead of replace.</b> Each distinct query set is created at most once
    /// and keeps its own stable shared subscription, so a caller still holding the previous
    /// declaration and a caller holding the new one each get a correct, shared stream. Evicting
    /// on mismatch would let those two callers thrash — re-opening the upstream
    /// <c>SyncedQueryMeshNodes</c> on every alternating call, which is the subscription-storm
    /// shape this cache exists to prevent. The superseded entry stays connected (as it always
    /// has: <c>AutoConnect(1)</c> never disconnects), so the cost of a sources edit is one extra
    /// resident synced query for the life of the process — bounded by the number of distinct
    /// declarations authored, not by traffic.</para>
    ///
    /// <para><b>Latest is a SIGNATURE, not a second reference to the stream.</b> <c>BySignature</c>
    /// is the single source of truth, so <see cref="EvictFaultedQuery"/> (#1316) has exactly one
    /// place to remove from and cannot leave a dangling "latest" pointing at a chain it just
    /// dropped. When the evicted set WAS the latest, the lookup-only overload answers <c>null</c>
    /// until the next get-or-create re-registers it — the honest answer, and deliberately not the
    /// superseded set, which would be the #1311 bug in miniature.</para>
    /// </summary>
    private sealed record QueryCacheEntry(
        System.Collections.Immutable.ImmutableDictionary<string, QueryChain> BySignature,
        string LatestSignature);

    /// <summary>
    /// One registered query set: the shared observable callers get, paired with the OWNER of its
    /// upstream connection.
    ///
    /// <para>🚨 The owner is per-chain rather than the cache-wide <see cref="_queryConnections"/>
    /// so that an eviction can release THAT chain's upstream and nothing else. Without it an
    /// eviction could only forget the map entry: <c>AutoConnect(1)</c> never disconnects, so the
    /// forgotten chain would keep its <c>SyncedQueryMeshNodes</c>, its provider subscription and
    /// its change-feed subscription alive for the life of the process — over a partition whose
    /// store has been dropped, in the <see cref="InvalidatePartition"/> case. The per-chain owner
    /// is itself registered with <see cref="_queryConnections"/>, so cache disposal still releases
    /// every one of them in a single step.</para>
    ///
    /// <para>No caller ever holds the chain itself: what <see cref="GetQueryRaw"/> hands out is
    /// <see cref="QueryChain.Handle"/>, which resolves the registry's CURRENT chain on every
    /// subscription and follows a superseded one onto its successor (MeshWeaver#7719, see
    /// <c>FollowQuery</c>). <c>AutoConnectOwnedBy</c>'s refusal — an
    /// <see cref="ObjectDisposedException"/> naming the query id, which is why the owner name carries
    /// it — is therefore what a reader meets only when the CACHE itself is disposed.</para>
    /// </summary>
    private sealed class QueryChain(System.Reactive.Disposables.CompositeDisposable connection)
    {
        // Fired (value + completion) when an eviction REPLACES this chain while the cache lives on —
        // see Supersede. A follower that attaches after the fact is told at once. Every follower joins it
        // through its TakeUntil, so attaching must not copy the other followers: an AsyncSubject did, on
        // every subscribe and dispose (MeshWeaver#8869 — see LatestValueSubject).
        private readonly MeshWeaver.Messaging.OneShotSignal superseded = new();
        private int isSuperseded;

        /// <summary>The shared, connected chain itself (Replay(1) + owned AutoConnect + evict-on-fault).
        /// Never handed out: callers get <see cref="Handle"/>, which resolves the registry's CURRENT
        /// chain on every subscription.</summary>
        public IObservable<IEnumerable<MeshNode>> Connected { get; set; } = Observable.Empty<IEnumerable<MeshNode>>();

        /// <summary>This chain's replay when the query is a permission input, else <c>null</c>.</summary>
        public FoldInputReplay<IEnumerable<MeshNode>>? FoldInput { get; init; }

        /// <summary>What callers are handed for this (id, query set) — see <c>FollowQuery</c>.</summary>
        public IObservable<IEnumerable<MeshNode>> Handle { get; set; } = Observable.Empty<IEnumerable<MeshNode>>();

        /// <summary>The owner of this chain's upstream connection.</summary>
        public System.Reactive.Disposables.CompositeDisposable Connection { get; } = connection;

        /// <summary>Tells followers to move to the registry's next chain for the same key.</summary>
        public IObservable<System.Reactive.Unit> Superseded => superseded;

        /// <summary><c>true</c> once <see cref="Supersede"/> ran.</summary>
        public bool IsSuperseded => System.Threading.Volatile.Read(ref isSuperseded) != 0;

        /// <summary>Marks the chain replaced and hands its followers on — synchronously, so every
        /// follower has detached BEFORE the caller releases the connection, whose release terminal
        /// would otherwise reach them as an <see cref="ObjectDisposedException"/>.</summary>
        public void Supersede()
        {
            if (Interlocked.Exchange(ref isSuperseded, 1) != 0)
                return;
            superseded.Complete();
        }
    }

    private System.Collections.Immutable.ImmutableDictionary<object, QueryCacheEntry> _queries =
        System.Collections.Immutable.ImmutableDictionary<object, QueryCacheEntry>.Empty;

    // 🚨 Every synced-query chain's CONNECTION, so that Dispose() can release them — they were the
    // one thing this cache started that its teardown could not reach. `AutoConnect(1)` keeps the
    // handle `Connect()` returns to itself, and the connect it performs is NOT synchronous: the
    // chain is `Defer(…).SubscribeOn(TaskPoolScheduler.Default)`, so the first subscriber only
    // QUEUES the upstream subscribe on the pool. Nothing in the teardown joins that queue item —
    // `DisposalCompleted` covers the action blocks, `IoPoolRegistry.DrainAll` covers IIoPool leaves,
    // the AsyncDisposeQueue covers enqueued cleanup — so it ran whenever the pool got to it, and
    // when that was after the cache hub's scope had closed, the Defer resolved
    // `cacheHub.GetWorkspace()` from a disposed service scope. Measured on Plugins run 34222933802
    // (2026-09-08): 11 of the 11 disposed-scope stragglers captured across three suites are this one
    // Defer (`GetQueryRaw` → `GetWorkspace` / `SyncedQueryMeshNodes.BuildReadStreamCore`), the FutuRe
    // pair landing 4 ms after the mesh had reported `DISPOSE_DONE … teardown clean`.
    //
    // A `CompositeDisposable` rather than a bag: once it is disposed, an `Add` disposes the handle
    // on the spot, which is precisely the connect-after-teardown race — a Connect() that queued its
    // subscribe an instant before Dispose() ran is cancelled before the pool dequeues it (Rx's
    // scheduled work item checks its cancellation before invoking). The Defer's own guard below
    // covers the sliver in which the pool has already started it. The registration itself is
    // `OwnedConnectionExtensions.AutoConnectOwnedBy` — the one spelling for a rooted connection,
    // ratcheted by RootedRxConnectionRatchetGuard.
    private readonly System.Reactive.Disposables.CompositeDisposable _queryConnections = new();

    // The MESH's release lane: every query connection's release terminal is delivered on it, one at
    // a time. Disposing _queryConnections releases every query in one sweep, and the permission fold
    // composes several of them under nested CombineLatest/Zip — terminals delivered concurrently
    // deadlocked it (see ReleaseLane).
    private readonly ReleaseLane _releaseLane;

    /// <summary>Test probe: synced-query upstream connections this cache currently holds — one
    /// per registered query CHAIN, since each chain's connection is owned by its own
    /// <see cref="QueryChain.Connection"/> registered here (so an eviction can release one chain
    /// without touching its siblings). A chain evicted as faulted (<see cref="EvictFaultedQuery"/>)
    /// or as belonging to a torn-down partition (<see cref="InvalidatePartition"/>) drops out of
    /// the count with its owner.</summary>
    internal int LiveQueryConnections => _queryConnections.Count;

    /// <summary>Test probe: <c>true</c> once <see cref="Dispose"/> has released every synced-query
    /// connection — from then on a late connect is cancelled the instant it is registered.</summary>
    internal bool QueryConnectionsReleased => _queryConnections.IsDisposed;

    /// <summary>
    /// The identity of a query SET. Order- and duplicate-insensitive, because the synced
    /// collection is the UNION of its queries — two callers that ask for the same set written in
    /// a different order must share one subscription rather than open two.
    /// </summary>
    private static string QuerySetSignature(IReadOnlyList<string> queries) =>
        string.Join('\u001f', queries.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    // Memoised options-wrapped observables, keyed by (id, query-set signature, options). The
    // options overload wraps the raw cached stream in a content-deserialising
    // Select; without memoisation every call returns a FRESH Select instance,
    // so two infrastructure callers wrapped in ImpersonateAsSystem (which
    // short-circuit WrapWithPerUserRls straight to this upstream) would get
    // distinct references instead of the shared system-security cache entry.
    // Keyed on the caller's stable hub JsonSerializerOptions (one instance per
    // hub) so repeated GetQuery(id, options, …) calls reuse the same wrapper.
    // The SIGNATURE is part of the key for the same reason it is part of the raw key: without it
    // a widened query set would be handed the wrapper memoised over the narrower stream, and the
    // #1311 fix below would be undone one layer up.
    //
    // 🚨 The RAW stream the wrapper closed over is stored ALONGSIDE it, and the
    // options overload re-wraps whenever it no longer matches the current raw.
    // Without that, EvictFaultedQuery below would drop the poisoned entry from
    // _queries while this dictionary kept handing every caller a wrapper over the
    // dead chain — the eviction would be invisible from the public surface. Pairing
    // the raw with the wrapper also makes the repair race-free: there is no window
    // in which a concurrent GetQuery re-installs a wrapper over the raw that was
    // just evicted, because the check is against whatever raw the caller resolved.
    // The two mechanisms compose: the SIGNATURE selects WHICH query set's wrapper this
    // is, and the paired RAW detects that that set's chain has since been evicted.
    //
    // 🚨 The options are held WEAKLY. There is one instance per hub, it carries that hub's whole
    // serializer metadata cache, and the queries live as long as the process: a strong key kept the
    // metadata of every hub that ever read a query, long after the hub was disposed. A
    // ConditionalWeakTable lets the wrappers close over their options without keeping them alive,
    // so a hub's wrappers go with the hub (AHubsQueryWrappersGoWithItsOptionsTest).
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonSerializerOptions, OptionsWrappers>
        _optionsWrappedQueries = new();

    /// <summary>The memoised wrappers of ONE hub's options, keyed by (id, query-set signature).</summary>
    private sealed class OptionsWrappers : ConcurrentDictionary<(object Id, string Signature),
        (IObservable<IEnumerable<MeshNode>> Raw, IObservable<IEnumerable<MeshNode>> Wrapper)>;

    // Drops the wrappers of one evicted query from every hub's table. A table added while this
    // enumerates is not a gap: its wrapper pairs with the raw it resolved, and GetQuery re-wraps on
    // a raw that no longer matches.
    private void ForgetWrappers(object id, string? signature = null)
    {
        foreach (var (_, wrappers) in _optionsWrappedQueries)
            foreach (var key in wrappers.Keys)
                if (Equals(key.Id, id) && (signature is null || key.Signature == signature))
                    wrappers.TryRemove(key, out _);
    }

    // Raw builder — PRIVATE. The public surface (hub/workspace.GetQuery → the
    // internal options overload below) always injects the caller hub's
    // JsonSerializerOptions, so no caller can build a synced query whose Content
    // stays an untyped JsonElement. See IMeshNodeStreamCache.GetQuery doc.
    // Returns the signature alongside the stream so the options wrapper can key on it too.
    private (IObservable<IEnumerable<MeshNode>> Stream, string Signature) GetQueryRaw(
        object id, params string[] queries)
    {
        if (queries is null || queries.Length == 0)
            throw new ArgumentException("At least one query string is required.", nameof(queries));

        var signature = QuerySetSignature(queries);
        var chain = ResolveQueryChain(id, signature, queries);
        return (chain?.Handle ?? _releaseLane.Refuse<IEnumerable<MeshNode>>(
            () => new ObjectDisposedException(nameof(MeshNodeStreamCache))), signature);
    }

    /// <summary>
    /// What every caller of <see cref="GetQueryRaw"/> is handed for (<paramref name="id"/>,
    /// <paramref name="signature"/>): the registry's CURRENT chain for that key, resolved on EVERY
    /// subscription, and followed onto its successor when an eviction supersedes it.
    ///
    /// <para>🚨 <b>Why a handle and not the chain (MeshWeaver#7719, #7720).</b> The chain used to BE
    /// the handed-out observable, so whoever held it held that one chain for good. A partition
    /// teardown (<see cref="InvalidatePartition"/>, which a package uninstall runs) drops and releases
    /// every chain anchored to the partition — and every reader still on a released chain, attached or
    /// subscribing later through a reference composed earlier (the permission fold resolves its
    /// queries when it is COMPOSED, not when it is subscribed), was ended with
    /// <c>AutoConnectOwnedBy</c>'s <see cref="ObjectDisposedException"/>, "the owner is disposed".
    /// Measured on a production portal: a viewer confirmed the uninstall of the package whose
    /// partition they were looking at; within a second of the teardown the page's render failed with
    /// that exception naming <c>$security-access:{partition}</c>, a one-shot Read check answered
    /// "undetermined, refused", and the page's standing read follow — which treats a faulted verdict as
    /// a refusal — ended the layout stream with "Access denied … lacks Read permission" on every area
    /// element. The owner was NOT disposed: the cache was alive, and the honest answer was the
    /// partition's state AFTER the teardown, which only a fresh chain reads.</para>
    ///
    /// <para><b>What changes and what does not.</b> A follower moves to the next chain only when the
    /// cache SUPERSEDES its chain (<see cref="EvictQueryId"/>), and it is detached before that chain's
    /// connection is released, so the release terminal reaches nobody. A chain that FAULTED still
    /// delivers its real error to the readers attached to it (<see cref="EvictFaultedQuery"/>, #1316),
    /// and the cache's own disposal still terminates every reader with
    /// <see cref="ObjectDisposedException"/> (#5135) — a disposed cache has no next chain. The
    /// generations are a lazily enumerated <c>Concat</c>, so a reader that crosses several teardowns
    /// does not nest one subscription per crossing.</para>
    /// </summary>
    private IObservable<IEnumerable<MeshNode>> FollowQuery(object id, string signature, string[] queries)
        => Observable.Defer(() => Observable.Concat(QueryGenerations(id, signature, queries)));

    private IEnumerable<IObservable<IEnumerable<MeshNode>>> QueryGenerations(
        object id, string signature, string[] queries)
    {
        while (true)
        {
            // Resolved when Concat ADVANCES — on the subscribing thread for the first generation, on
            // the superseding thread for each later one — so every generation is the chain the
            // registry holds at that instant.
            var chain = ResolveQueryChain(id, signature, queries);
            if (chain is null)
            {
                yield return _releaseLane.Refuse<IEnumerable<MeshNode>>(
                    () => new ObjectDisposedException(nameof(MeshNodeStreamCache)));
                yield break;
            }
            yield return chain.Connected.TakeUntil(chain.Superseded);
            if (!chain.IsSuperseded)
                yield break; // the chain completed on its own — the reader's sequence completes with it
        }
    }

    /// <summary>
    /// Get-or-create of the registry's chain for (<paramref name="id"/>, <paramref name="signature"/>);
    /// <c>null</c> once the cache is disposed.
    /// </summary>
    private QueryChain? ResolveQueryChain(object id, string signature, string[] queries)
    {
        // DISPOSED-CACHE GUARD (query side) — the same rule UpdateRaw applies on the write side. A
        // query opened after teardown has begun must TERMINATE, never park: its connect would be
        // cancelled by the disposed _queryConnections below, so without this the subscriber would
        // wait on a Replay(1) that nothing will ever feed (the "burst then silence" shape).
        //
        // 🚨 Refused ON THE MESH'S RELEASE LANE, never with a synchronous Observable.Throw. This is
        // the same terminal the disposal's release delivers to the chains already attached, and a
        // consumer composing several queries (the permission fold) receives both: a refusal thrown on
        // the subscribing thread raced the lane's releases into the same SelectMany/Zip gates and
        // deadlocked them (see ReleaseLane).
        if (System.Threading.Volatile.Read(ref _disposed) != 0)
            return null;

        while (true)
        {
            var current = _queries;
            var hasEntry = current.TryGetValue(id, out var entry);
            if (hasEntry && entry!.BySignature.TryGetValue(signature, out var existing))
                return existing;

            // This chain's own connection owner — released by an eviction of THIS set alone, and
            // by the cache's disposal through _queryConnections (see QueryChain).
            //
            // 🚨 Rooted in the registry BEFORE the CAS publishes the chain, and removed again if
            // the CAS loses. The other order leaves a gap: between publishing the QueryChain and
            // registering its owner, a concurrent EvictQueryId can read the entry, call
            // Remove(owner) on an owner the composite does not hold yet — a silent no-op — and
            // this Add would then re-root a chain that has just been evicted, leaving it connected
            // to a dropped partition until cache disposal. Registering first makes "reachable in
            // _queries" imply "reachable in _queryConnections" at every instant.
            var connectionOwner = new System.Reactive.Disposables.CompositeDisposable();
            // On an already disposed registry Add disposes the owner on the spot, which cancels the
            // pool-queued connect — the same late-connect resolution AutoConnectOwnedBy performs.
            _queryConnections.Add(connectionOwner);

            // Deferred + thread-pool subscribe-on + Replay(1).RefCount: a
            // shared cached observable. The lambda inside Defer runs on the
            // first subscriber's thread (TaskPoolScheduler thanks to
            // SubscribeOn), constructs the SyncedQueryMeshNodes, and the
            // Replay(1) caches its emissions for all later subscribers.
            var foldInput = SecurityQueries.IsFoldInput(id)
                ? new FoldInputReplay<IEnumerable<MeshNode>>(FoldInputCountersFor(id), FoldInputCommitAnnouncer(id), _readRechecks)
                : null;
            var stream = Observable.Defer(() =>
                {
                    // 🚨 This factory runs on the POOL, whenever the pool gets to it — so it is the
                    // one place that can observe the cache's teardown having happened in between.
                    // Refuse here rather than resolve `cacheHub.GetWorkspace()` from a scope that
                    // Dispose() has since closed: that resolve is what every disposed-scope straggler
                    // in the 2026-09-08 CI captures was (Plugins run 34222933802). The refusal goes
                    // through the release lane like every other terminal of a released query, so
                    // the Replay(1) below hands it to its subscribers on the lane, not on this pool
                    // thread racing the lane (see the disposed-cache guard above).
                    if (System.Threading.Volatile.Read(ref _disposed) != 0)
                        return _releaseLane.Refuse<IEnumerable<MeshNode>>(
                            () => new ObjectDisposedException(nameof(MeshNodeStreamCache)));
                    // A platform register (the account-lock register) is read from the platform's own
                    // providers only — no module provider is leased by, or can answer for, its read
                    // (SecurityQueries.IsPlatformProvidersOnly). Decided by the id, so every chain of
                    // one id has one membership.
                    var typeSource = new global::MeshWeaver.Graph.SyncedQueryMeshNodes(
                        cacheHub.GetWorkspace(), id, queries, WellKnownUsers.System,
                        platformProvidersOnly: SecurityQueries.IsPlatformProvidersOnly(id));
                    if (foldInput is not null)
                    {
                        foldInput.Source = typeSource;
                        typeSource.OnRepeatDropped = _readRechecks.RepeatDropped;
                    }
                    // 🚨 A FRAME NOBODY ANSWERED IS NOT AN ANSWER, SO IT MUST NOT BE THE CACHED ONE
                    // (MeshWeaver#4557). `MeshQuery` counts a provider that completes without an
                    // Initial as an EMPTY Initial — deliberately, because the alternative starved
                    // the gate and hung every real-user search for 300 s — and everything below
                    // this line treats a first frame as durable truth: Replay(1) hands it to every
                    // later caller and AutoConnect never reconnects, while the only thing that
                    // would refresh it, a change notification for a matching path, never fires for
                    // the commonest writer (a reconcile re-writing an unchanged node is a NO-OP at
                    // the store, which publishes nothing). So a cold moment became a permanent
                    // false "absent": measured on memex-cloud 2026-09-16, the plugin gate read
                    // durably present grants and policies as missing for 24 minutes after a restart
                    // and alarmed them as lost writes.
                    //
                    // The frame is still DELIVERED — nothing hangs, which is the property the
                    // counted-as-empty rule exists for — but the chain is DROPPED from the registry,
                    // so the next GetQuery for this (id, query set) builds a fresh chain and asks
                    // again. Not an expiry timer and not a per-call-site bypass: the cache simply
                    // does not keep what nobody said. A genuine answer keeps its Replay(1).
                    connectionOwner.Add(typeSource.Unanswered
                        .Where(silent => silent.Count > 0)
                        .Take(1)
                        .Subscribe(
                            silent => EvictUnansweredQuery(id, signature, silent),
                            // The side-channel is a Subject the collection owns; a fault here is a
                            // defect in the fold, not a query failure, and must not be silent.
                            ex => logger.LogWarning(ex,
                                "MeshNodeStreamCache: the unanswered-frame probe for query "
                                + "'{QueryId}' faulted; a cold frame may stay cached.", id)));
                    var updates = typeSource.StreamUpdates();
                    // 🚨 Hold SYSTEM identity across this synced-query subscription — the SAME
                    // pattern (and for the SAME reason) as ChatClientCredentialResolver
                    // .RebuildSubscription. The .SubscribeOn(TaskPoolScheduler) below runs this
                    // Defer + StreamUpdates' cross-hub SubscribeRequests on a POOL thread where the
                    // caller's AsyncLocal AccessContext has NOT reliably flowed across the scheduler
                    // hop. SubscribeRequest is [RequiresPermission(Read)] — NOT [SystemMessage]-exempt
                    // — so a null-context one fails CLOSED at the owning partition, and the synced
                    // query then rides the 15s deadlock-guard timeout before recovering (the
                    // ProviderKeyEncryptionTest / ConnectStrategyTest "observable did not emit within
                    // 15s" flake — a freshly-provisioned partition under suite load). Setting the
                    // identity HERE, on the actual subscribe thread, guarantees coverage regardless of
                    // whether the caller's own identity flowed through SubscribeOn.
                    //
                    // 🚨🚨 It MUST be ImpersonateAsSystem (system-security), NOT
                    // SwitchAccessContext(MeshNodeCacheIdentity.Context). The cache hub is declared
                    // WithPostingIdentity(System) (see the cacheHub config in the ctor), so its sync
                    // sub-hubs already post as system-security. system-security therefore MATCHES the
                    // hub's posting identity: setting it on the AsyncLocal is consistent with the
                    // fallback (PostPipeline stamps the non-null Context, which equals what the System
                    // fallback would have stamped) — there is no divergent identity anywhere on the
                    // sync protocol. The previous code used cache/mesh-node-cache, a DIFFERENT
                    // (Read-only) identity that diverged from the hub's System posting identity; that
                    // divergence is what produced the constant DeliveryFailure storm on sync/<id>
                    // (db15ff014, observed ~540/min in prod). The query reads as System regardless
                    // (MeshQueryRequest carries WellKnownUsers.System and short-circuits the validator
                    // chain); per-user RLS is re-applied at the consumer (the GetQuery options
                    // overload's WrapWithPerUserRls), never here. See AccessContextPropagation.md.
                    var accessService = cacheHub.ServiceProvider.GetService<AccessService>();
                    return accessService is null
                        ? updates
                        : Observable.Using(() => accessService.ImpersonateAsSystem(), _ => updates);
                })
                .SubscribeOn(TaskPoolScheduler.Default)
                // A permission-fold input reports each committed snapshot, so verdicts cached from
                // the previous one stop being served (see AccessGeneration). Everything else is a
                // plain Replay(1).
                .Multicast((ISubject<IEnumerable<MeshNode>>?)foldInput
                    // Replay(1) whose subscribe and dispose are O(1): every reader of this chain attaches
                    // here, and Rx's ReplaySubject copied the whole reader list on each attach and detach —
                    // quadratic on a chain thousands of permission folds share (MeshWeaver#8869).
                    ?? new LatestValueSubject<IEnumerable<MeshNode>>())
                // AutoConnect(1): connect the upstream on the FIRST subscriber
                // and keep it alive thereafter (AutoConnect doesn't track
                // disconnect). Lazy connect matters under CAS contention —
                // every CAS retry below constructs a fresh observable; with
                // AutoConnect(0) every loser's chain Connect()s eagerly and
                // leaks an upstream IMeshQueryCore subscription. With
                // AutoConnect(1) the loser's discarded chain has no
                // subscribers and never connects.
                //
                // RefCount() was the wrong primitive here — when subscriber
                // count drops to 0 between calls the Replay buffer is
                // retained but the upstream is disconnected, so a subsequent
                // Take(1) / FirstAsync after a runtime AccessAssignment
                // write sees the STALE cached snapshot. AutoConnect(1)
                // keeps the upstream connected forever once first subscribed.
                //
                // 🚨 The connection is OWNED, not dropped (see _queryConnections): AutoConnect
                // itself never disposes it, and the connect it triggers is a pool-queued subscribe
                // that no teardown phase joins. AutoConnectOwnedBy registers the handle with the
                // cache's registry, drops it again when the chain terminates (a faulted-then-
                // rebuilt query never accumulates dead handles), disposes it on the spot when it
                // arrives after the cache's Dispose() — the late-connect race resolved by
                // construction — and refuses a subscriber that arrives after the release.
                .AutoConnectOwnedBy(connectionOwner, _releaseLane, $"{nameof(MeshNodeStreamCache)} query '{id}'");
                // The multicast subject (LatestValueSubject, or FoldInputReplay over one) already
                // serialises OnNext/Subscribe internally — no .Synchronize() needed.
                // Adding it would route every emission through an additional
                // gate lock, contending with concurrent subscribers under
                // load.

            // 🚨 EVICT ON FAULT (#1316). Everything above is exactly what makes a
            // TERMINAL fault permanent: ReplaySubject latches OnError and replays it
            // to every later subscriber, AutoConnect(1) never reconnects, and this
            // dictionary keeps the poisoned chain for the life of the process. One
            // transient upstream error therefore converts into a per-id outage that
            // only a pod restart clears — memex-cloud 2026-08-12, where an Npgsql
            // CONNECT timeout (15 s handshake budget) landed on
            // `nodetype-sources:Edu/Module`. From that instant the NodeType's sources
            // watcher re-established once a second onto an instantly-replayed
            // terminal, `CurrentSourceVersions` could never be written, and a null
            // snapshot classifies as gating PreWarmStatus.CompileError
            // (DynamicTypePreWarmer.ClassifyCompileFailure) — so a momentary database
            // blip blocked the rollout of a type whose sources were never even read.
            //
            // The per-PATH sibling cache already learned this exact lesson from this
            // exact error class — see EvictFaultedEntry: "an Npgsql connect failure …
            // replayed forever until a manual recycle". The query cache never got the
            // treatment. This is the same discipline, one dictionary over.
            //
            // `Do` (not a bookkeeping Subscribe) is deliberate: subscribing here would
            // be the AutoConnect(1) first subscriber and would connect every CAS
            // loser's discarded chain — the leak the AutoConnect comment above exists
            // to prevent. `Do` stays cold and runs per-subscriber, so the FIRST
            // consumer to observe the terminal evicts, and there is no eager connect.
            //
            // 🚨 Evicted pair-exact against (id, SIGNATURE) — the key this cache actually
            // uses since #1311. Keyed on the id alone the eviction would be wrong in both
            // directions once one id holds several query sets: it would MISS (the pair check
            // fails against a sibling set's chain, so the poisoned one is replayed forever —
            // #1316 undone) or OVER-EVICT (drop a healthy set that merely shares the id).
            var chain = new QueryChain(connectionOwner) { FoldInput = foldInput };
            // (The faulted chain's CONNECTION needs no release here: AutoConnectOwnedBy drops a
            // terminated chain's handle from _queryConnections itself, so the registry tracks
            // LIVE connections only.)
            chain.Connected = stream.Do(_ => { }, ex => EvictFaultedQuery(id, signature, chain, ex));
            chain.Handle = FollowQuery(id, signature, queries);

            // Index the new stream under its SIGNATURE and make it the id's latest. Existing
            // signatures are preserved, so a caller still holding the previous declaration keeps
            // its own shared subscription instead of being evicted (see QueryCacheEntry).
            var bySignature = hasEntry
                ? entry!.BySignature
                : System.Collections.Immutable.ImmutableDictionary<string, QueryChain>.Empty;
            var updated = current.SetItem(id,
                new QueryCacheEntry(
                    bySignature.SetItem(signature, chain), signature));
            if (Interlocked.CompareExchange(ref _queries, updated, current) == current)
                return chain;
            // CAS lost — another thread won concurrently. This chain was never handed to anyone
            // and AutoConnect(1) means it never connected, so releasing its owner disposes an
            // empty registration; leaving it would grow the registry by one per contended miss.
            _queryConnections.Remove(connectionOwner);
            // Retry the read.
        }
    }

    /// <summary>
    /// Drops the chain registered for (<paramref name="id"/>, <paramref name="signature"/>) because
    /// its complete-snapshot frame NAMED providers that never answered — see
    /// <see cref="QueryResultChange{T}.SilentProviders"/> and MeshWeaver#4557. The frame itself was
    /// already delivered to whoever is subscribed (a silent provider must not hang them); what this
    /// prevents is that frame becoming the process-lifetime replayed answer.
    ///
    /// <para>Pair-exact against (id, signature) for the same reason
    /// <see cref="EvictFaultedQuery"/> is: one id can hold several query sets since #1311, and
    /// evicting by id alone would either miss the cold set or drop a healthy sibling. Live
    /// subscribers keep the chain they hold — it is a real, running query whose next frame may well
    /// be complete; only the REGISTRY entry goes, so the next caller asks again instead of being
    /// handed an answer nobody gave.</para>
    /// </summary>
    private void EvictUnansweredQuery(object id, string signature, IReadOnlyList<string> silent)
    {
        while (true)
        {
            var current = _queries;
            if (!current.TryGetValue(id, out var entry)
                || !entry.BySignature.TryGetValue(signature, out var found))
                return; // already replaced or evicted — never touch a newer chain

            var remaining = entry.BySignature.Remove(signature);
            var updated = remaining.IsEmpty
                ? current.Remove(id)
                : current.SetItem(id, entry with { BySignature = remaining });
            if (Interlocked.CompareExchange(ref _queries, updated, current) != current)
                continue; // CAS lost — re-read and retry; nothing has been released yet.

            // 🚨 The chain's upstream is NOT released here, and that is the difference from
            // EvictFaultedQuery: a faulted chain is dead, this one is alive and its subscribers are
            // reading it. Releasing the connection would tear a live read out from under them to
            // save one subscription. The owner is still registered with _queryConnections, so cache
            // disposal still reaches it.
            //
            // Drop the memoised options wrappers for this id, or the eviction would be invisible
            // from the public surface (the #1316 lesson, same as EvictFaultedQuery).
            ForgetWrappers(id, signature);

            logger.LogWarning(
                "MeshNodeStreamCache: query '{QueryId}' (query set '{QuerySet}') answered its first "
                + "complete snapshot with provider(s) {Silent} having completed WITHOUT an Initial — "
                + "an EMPTY that nobody actually said. The frame stands for the readers that have it "
                + "(a silent provider must not hang them), but it is NOT kept as this id's cached "
                + "answer: the next read opens a fresh chain and asks again. Fix the provider — every "
                + "Query<T> observable must emit exactly one Initial.",
                id, signature, string.Join(", ", silent));
            return;
        }
    }

    /// <summary>
    /// Drops the TERMINALLY-ERRORED synced query registered for
    /// (<paramref name="id"/>, <paramref name="signature"/>) so the next
    /// <c>GetQuery(id, …)</c> builds a fresh chain and re-probes the providers for real,
    /// instead of replaying the latched terminal to every future subscriber (#1316).
    ///
    /// <para>The subscriber that observed the fault still SEES it — this is a cache-hygiene
    /// step, never a swallow and never a retry. Nothing re-subscribes on its own: the next
    /// caller decides, and the callers are already paced (a NodeType sources watcher
    /// re-establishes at 1 Hz; a render subscribes once per render). Concurrent callers cannot
    /// multiply the re-probe either — <c>AutoConnect(1)</c> means the first of them connects
    /// the single fresh upstream and the rest attach to its <c>Replay(1)</c>.</para>
    ///
    /// <para>Pair-exact on (id, signature), exactly like <see cref="EvictFaultedEntry"/> is on a
    /// path: a chain that some other caller has ALREADY replaced is left alone, so a late
    /// terminal arriving from the old chain can never evict the healthy new one. Since #1311 one
    /// id can hold SEVERAL query sets, so the signature is part of that check — matching on the
    /// id alone would evict whichever set happened to be stored, which is either a miss (the
    /// poisoned set survives and replays forever) or the collateral removal of a healthy
    /// sibling. Unlike the per-path entry there is no upstream to detach — the
    /// <c>SyncedQueryMeshNodes</c> instance is constructed INSIDE the <c>Observable.Defer</c>, so
    /// a fresh chain builds a genuinely fresh instance with fresh provider subscriptions, and the
    /// errored one's <c>Replay(1).RefCount()</c> has already disposed its own upstream.</para>
    /// </summary>
    private void EvictFaultedQuery(
        object id, string signature, QueryChain faulted, Exception ex)
    {
        while (true)
        {
            var current = _queries;
            if (!current.TryGetValue(id, out var entry)
                || !entry.BySignature.TryGetValue(signature, out var found)
                || !ReferenceEquals(found, faulted))
                return; // already replaced (or evicted) by another caller — never touch a newer chain

            // Drop only the faulted SET. Sibling sets registered under the same id are healthy
            // and keep their own subscriptions; the id's entry goes only when nothing is left.
            var remaining = entry.BySignature.Remove(signature);
            var updated = remaining.IsEmpty
                ? current.Remove(id)
                : current.SetItem(id, entry with { BySignature = remaining });
            if (Interlocked.CompareExchange(ref _queries, updated, current) == current)
            {
                // Release the dropped chain's connection owner so the registry keeps tracking LIVE
                // chains only. The faulted chain's own upstream is already gone (its terminal
                // dropped the handle from this owner), so this removes an EMPTY owner — but leaving
                // it would make LiveQueryConnections grow by one per fault for the life of the
                // process, which is exactly the accumulation AutoConnectOwnedBy exists to prevent.
                _queryConnections.Remove(found.Connection);
                break;
            }
        }

        logger.LogWarning(ex,
            "MeshNodeStreamCache: evicted faulted synced query '{QueryId}' (query set '{QuerySet}') — its "
            + "Replay(1) had latched the terminal error and would have replayed it to every future "
            + "subscriber for the life of the process. The next GetQuery('{QueryId}') for that query set "
            + "opens a fresh upstream instead.", id, signature, id);
    }

    /// <summary>
    /// Lookup-only: the most recently REGISTERED query set for this id. Normally there is exactly
    /// one; there is more than one only after a caller's declared query set changed (a NodeType's
    /// Sources edit — see <see cref="QueryCacheEntry"/>), and then the newest declaration is what
    /// a by-id lookup means. Answers <c>null</c> when that newest set has been evicted as faulted
    /// (#1316) rather than falling back to a superseded one.
    /// </summary>
    public IObservable<IEnumerable<MeshNode>>? GetQuery(object id)
        => _queries.TryGetValue(id, out var entry)
            && entry.BySignature.TryGetValue(entry.LatestSignature, out var latest)
                ? AsTheReader(latest.Handle)
                : null;

    /// <summary>
    /// The KINDS of permission input a row in one of <paramref name="partitions"/> is decided from that have
    /// been asked for and have not answered yet: the global ones, the Admin partition's (a rule may ask
    /// whether the reader administers the platform, wherever the row is) and those partitions' own. Read by
    /// the query fan-in's stall report only (Doc/Architecture/QueryFanInStallTerminal); it walks the registry
    /// once, so it is not for a normal read. Another partition's input is left out, and no partition is named.
    /// </summary>
    internal IReadOnlyCollection<string> UnansweredFoldInputs(IReadOnlySet<string> partitions)
        => _queries
            .Where(entry => entry.Value.BySignature.Values.Any(chain => chain.FoldInput is { IsAwaited: true }))
            .Where(entry => !SecurityQueries.TryGetAnchoredPartition(entry.Key, out var anchored)
                || string.Equals(anchored, PermissionEvaluator.AdminScope, StringComparison.OrdinalIgnoreCase)
                || partitions.Contains(anchored))
            .Select(entry => SecurityQueries.InputKind(entry.Key))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <inheritdoc />
    public void InvalidatePartition(string partition)
    {
        // 🚨 The set is ENUMERATED by the security layer, never inferred from the id's SHAPE. A
        // name test ("the id ends in `:{partition}`") is not a statement about anchoring: the
        // GLOBAL gated-node folds are spelled `$security-gated:{nodeType}`, and a NodeType name and
        // a partition name come from the same alphabet — so a Space called `Course` would have
        // evicted the mesh-wide gate fold for a NodeType called `Course`, by coincidence of naming.
        // SecurityQueries.PartitionAnchoredQueryIds mints its ids from the same helpers the fold
        // mints its own with, so what is created and what is dropped cannot drift.
        foreach (var id in MeshWeaver.Mesh.Security.SecurityQueries.PartitionAnchoredQueryIds(partition))
            EvictQueryId(id, partition);
        // The node streams too (MeshWeaver#9954): dropping a store deletes no node by node, so nobody calls
        // Invalidate per path, and the replay goes on answering with the node as it was.
        foreach (var path in _streams.Keys.Where(path =>
                     path.Equals(partition, StringComparison.OrdinalIgnoreCase)
                     || path.StartsWith(partition + "/", StringComparison.OrdinalIgnoreCase)))
            Invalidate(path);
    }

    /// <summary>
    /// Drops every query set registered under <paramref name="id"/> and releases each one's
    /// upstream connection. Unlike <see cref="EvictFaultedQuery"/> — which is pair-exact on
    /// (id, signature) because it reacts to ONE chain's terminal — this drops the id outright: the
    /// store the whole id reads has ceased to exist, so every signature registered under it is
    /// serving a fold of something that is gone.
    /// </summary>
    private void EvictQueryId(object id, string partition)
    {
        while (true)
        {
            var current = _queries;
            if (!current.TryGetValue(id, out var entry))
                return;

            var updated = current.Remove(id);
            if (Interlocked.CompareExchange(ref _queries, updated, current) != current)
                continue; // CAS lost — re-read and retry; nothing has been released yet.

            // Only the CAS winner releases, so a concurrent eviction can never tear down a chain a
            // competing snapshot still had in the map. The owner is registered BEFORE the chain is
            // published (see GetQueryRaw), so a chain reachable here is always reachable in the
            // registry too. Remove disposes what it removes; on an already disposed registry it is
            // a no-op, the cache teardown having got there first.
            //
            // 🚨 SUPERSEDE FIRST, THEN RELEASE (MeshWeaver#7719, #7720). The cache is alive — only
            // this id's store went — so a reader of a released chain is owed the partition's state
            // after the teardown, not "the owner is disposed". Supersede detaches every follower and
            // re-attaches it to a fresh chain (FollowQuery) synchronously, so by the time the release
            // below fires AutoConnectOwnedBy's terminal, nobody is attached to receive it.
            foreach (var chain in entry.BySignature.Values)
            {
                chain.Supersede();
                _queryConnections.Remove(chain.Connection);
            }

            // Drop the memoised option wrappers that closed over the released chains — otherwise
            // the eviction would be invisible from the public surface, exactly as #1316 documents
            // for the faulted case.
            ForgetWrappers(id);

            logger.LogDebug(
                "MeshNodeStreamCache: dropped query '{QueryId}' ({Count} query set(s)) after partition "
                + "'{Partition}' was torn down — the next read mints a fresh chain from the store "
                + "instead of serving a fold of a store that no longer exists.",
                id, entry.BySignature.Count, partition);
            return;
        }
    }

    public IObservable<IEnumerable<MeshNode>> GetQuery(object id, JsonSerializerOptions options, params string[] queries)
        => AsTheReader(GetQueryShared(id, options, queries));

    /// <inheritdoc cref="IMeshNodeStreamCache.GetSharedQuery"/>
    public IObservable<IEnumerable<MeshNode>> GetSharedQuery(object id, JsonSerializerOptions options, params string[] queries)
        => GetQueryShared(id, options, queries);

    private IObservable<IEnumerable<MeshNode>> GetQueryShared(object id, JsonSerializerOptions options, string[] queries)
    {
        var (raw, signature) = GetQueryRaw(id, queries);
        if (options is null) return raw;
        // 🚨 `content:stored` (ParsedQuery.StoredContent): the caller asked for content EXACTLY AS
        // STORED, so the round-trip below — which deserialises into the registered type, and so
        // loses "absent" vs "declared default" — must not run. The grant-rule check reads the
        // partition root this way so it matches the same JSON the Postgres projection matches
        // (MeshWeaver#7426). Raw is already the shared Replay(1) chain for (id, signature).
        if (queries.Any(ParsedQuery.AsksForStoredContent)) return raw;
        // Round-trip each emitted MeshNode's Content through the caller's
        // JsonSerializerOptions so consumers see typed domain instances
        // (AccessAssignment, PartitionAccessPolicy, etc.) rather than the
        // raw JsonElement the cache hub stores. Same shape as
        // GetStream(path, options).
        //
        // Memoise by (id, query-set signature, options) so the wrapper is
        // reference-stable across calls — infrastructure callers
        // (ImpersonateAsSystem) bypass the per-user RLS wrap and rely on getting
        // the SAME shared observable for the same id (perf shortcut for
        // SecurityService / NodeType compile
        // watchers). The factory may run more than once under a race, but each
        // candidate wraps the same cached raw stream — losers are inert (no
        // Subscribe), so there's no upstream leak.
        //
        // 🚨 AddOrUpdate, not GetOrAdd (#1316). After EvictFaultedQuery drops a
        // poisoned chain, `raw` above is a NEW observable while a memoised wrapper
        // still closes over the DEAD one. GetOrAdd would keep returning that wrapper
        // and the eviction would never be observable from the public surface — the
        // query would stay broken exactly as before the fix. Re-wrapping whenever the
        // stored raw is not the caller's current raw repairs it with no race: the
        // decision is made against the raw this caller actually resolved, so a
        // concurrent call can never re-install a wrapper over a raw that has since
        // been evicted (its own GetQueryRaw would have returned the replacement).
        return _optionsWrappedQueries.GetValue(options, static _ => new OptionsWrappers()).AddOrUpdate(
            (id, signature),
            static (_, state) => (state.raw, WrapWithOptions(state.raw, state.options, state.logger, state.registry, state.degradations, state.ensureRegistered, state.share)),
            static (_, existing, state) => ReferenceEquals(existing.Raw, state.raw)
                ? existing
                : (state.raw, WrapWithOptions(state.raw, state.options, state.logger, state.registry, state.degradations, state.ensureRegistered, state.share)),
            (raw, options, logger, registry: contentTypeRegistry, degradations, ensureRegistered,
                share: SecurityQueries.IsFoldInput(id) ? items => SharePermissionInput(id, items) : (Func<IEnumerable<MeshNode>, PermissionInputSnapshot?>?)null)).Wrapper;
    }

    // 🚨 A permission input is converted ONCE per snapshot, not once per reader (MeshWeaver#9614). The
    // wrapper below is a memoised OBSERVABLE: its Select still runs for every subscriber, so every
    // permission check parsed every membership, role and grant row of the snapshot again, and a change
    // that makes every open read re-check at once parsed them (open reads) times. Keyed weakly by the
    // snapshot the query's replay holds, so the converted rows go with it and a new snapshot is a new
    // entry: nothing here can serve an old one. That holds because the query emits a view over an
    // IMMUTABLE dictionary (SyncedQueryMeshNodes folds into one and emits its Values), a new view per
    // frame; a source that changed a collection it had already emitted would break it.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IEnumerable<MeshNode>, SharedInput>
        _sharedPermissionInputs = new();

    /// <summary>The shared conversion of one snapshot, or <c>null</c> inside when it cannot be shared.</summary>
    private sealed record SharedInput(PermissionInputSnapshot? Snapshot);

    /// <summary>
    /// The snapshot with every row converted by the MESH hub's options, or <c>null</c> when some row does not
    /// convert to one of the platform's permission types. The caller then converts for itself, exactly as
    /// before, with its own on-demand registrations and its own report of what did not convert.
    /// </summary>
    private PermissionInputSnapshot? SharePermissionInput(object id, IEnumerable<MeshNode> snapshot)
        => _sharedPermissionInputs.GetValue(snapshot, items =>
        {
            var rows = System.Collections.Immutable.ImmutableArray.CreateBuilder<MeshNode>();
            foreach (var node in items)
            {
                object? content;
                try
                {
                    content = node.Content switch
                    {
                        JsonElement { ValueKind: JsonValueKind.Object } el => el.Deserialize<object>(meshHub.JsonSerializerOptions),
                        System.Text.Json.Nodes.JsonObject jo => jo.Deserialize<object>(meshHub.JsonSerializerOptions),
                        var other => other,
                    };
                }
                catch (Exception ex)
                {
                    // Not swallowed: the per-reader conversion parses this row again and reports it.
                    return NotShared(node, ex);
                }
                if (!PermissionInputSnapshot.IsPlatformContent(content))
                    return NotShared(node, null);
                rows.Add(ReferenceEquals(content, node.Content) ? node : node with { Content = content });
            }
            return new SharedInput(new PermissionInputSnapshot(rows.ToImmutable()));

            // Said once per snapshot, because every check then pays for the whole input again. The kind only: a
            // row's path can name a person. Inputs made of other records (gated nodes, account locks) are
            // expected here and say nothing.
            SharedInput NotShared(MeshNode row, Exception? why)
            {
                if (PermissionInputSnapshot.IsPlatformRecord(row.NodeType))
                    logger.LogInformation(why,
                        "MeshNodeStreamCache: the permission input '{Input}' holds a {NodeType} row that does not convert, so every check converts the whole input for itself.",
                        SecurityQueries.InputKind(id), row.NodeType);
                return new SharedInput(null);
            }
        }).Snapshot;

    /// <summary>
    /// Round-trips each emitted node's Content through the caller's options — the body of the
    /// memoised wrapper built by <see cref="GetQuery(object, JsonSerializerOptions, string[])"/>.
    /// A snapshot <paramref name="share"/> answers for (a permission input,
    /// <see cref="SharePermissionInput"/>) is handed on as it is: converted once, by the mesh hub's options.
    ///
    /// <para>🚨 Plugins#2799 — when an emission holds content of types that are BUILT but not yet
    /// registered on this replica, the emission waits for those registrations
    /// (<paramref name="ensureRegistered"/>, one per distinct NodeType, non-compiling — see
    /// <see cref="ContentTypeOnDemandRegistration"/>) and is typed after them. A query has no late
    /// re-type: before this, a result set read at boot stayed untyped until the next change to it.
    /// Order is preserved (<c>Concat</c>); an emission that types cleanly is answered at once.</para>
    /// </summary>
    internal static IObservable<IEnumerable<MeshNode>> WrapWithOptions(
        IObservable<IEnumerable<MeshNode>> raw,
        JsonSerializerOptions options,
        ILogger logger,
        MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? registry,
        ContentDegradationRegistry? degradations = null,
        Func<string, IObservable<ContentTypeRegistrationOutcome>>? ensureRegistered = null,
        Func<IEnumerable<MeshNode>, PermissionInputSnapshot?>? share = null)
    {
        if (ensureRegistered is null)
            return raw.Select(items => share?.Invoke(items) ??
                (IEnumerable<MeshNode>)items.Select(node => DeserializeContent(node, options, logger, registry, degradations)).ToArray());
        return raw
            .Select(items =>
            {
                if (share?.Invoke(items) is { } shared)
                    return Observable.Return<IEnumerable<MeshNode>>(shared);
                var nodes = items.ToImmutableArray();
                // Typed where it types; null where the content waits on a registration.
                var typed = nodes
                    .Select(node => QueryTypedWithoutDegrading(node, options, logger, registry, degradations))
                    .ToImmutableArray();
                var awaited = nodes
                    .Where((_, i) => typed[i] is null)
                    .Select(node => node.NodeType!)
                    .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
                IEnumerable<MeshNode> Final() => nodes
                    .Select((node, i) => typed[i] ?? DeserializeContent(node, options, logger, registry, degradations))
                    .ToArray();
                return awaited.IsEmpty
                    ? Observable.Return(Final())
                    // ONE type at a time, in a deterministic order: a broad result set must not fan
                    // out into a burst of concurrent assembly loads and probes on the FileSystem
                    // pool — the registrar's own pass is sequential for the same reason.
                    : awaited.OrderBy(nodeType => nodeType, StringComparer.OrdinalIgnoreCase)
                        .Select(nodeType => ensureRegistered(nodeType).Take(1))
                        .Concat()
                        .ToList()
                        .Select(_ => Final());
            })
            .Concat();
    }

    /// <summary>
    /// The GetQuery seam's conversion with the degrade branch removed: the final node, or
    /// <c>null</c> when the content stays untyped AND names a NodeType a registration could resolve
    /// it under. Every other shape — no NodeType, a parse fault — goes through
    /// <see cref="DeserializeContent"/> unchanged, which records and warns as before.
    /// </summary>
    private static MeshNode? QueryTypedWithoutDegrading(
        MeshNode node, JsonSerializerOptions options, ILogger logger,
        MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? registry,
        ContentDegradationRegistry? degradations)
    {
        if (string.IsNullOrEmpty(node.NodeType)
            || node.Content is not JsonElement { ValueKind: JsonValueKind.Object }
                and not System.Text.Json.Nodes.JsonObject)
            return DeserializeContent(node, options, logger, registry, degradations);
        object? deserialized;
        try
        {
            deserialized = node.Content switch
            {
                JsonElement el => el.Deserialize<object>(options),
                System.Text.Json.Nodes.JsonObject jo => jo.Deserialize<object>(options),
                _ => null,
            };
        }
        catch (Exception)
        {
            // Not a missing registration — the parse itself failed. DeserializeContent, the
            // production seam, parses again and reports the fault with the degradation marker
            // (and keeps the query alive, as it always did); nothing is swallowed here.
            return DeserializeContent(node, options, logger, registry, degradations);
        }
        if (deserialized is null)
            return node;
        if (deserialized is not JsonElement degraded)
        {
            degradations?.ClearAfterTypedRead(node.NodeType);   // #9141 — typed: it resolves now
            return node with { Content = deserialized };
        }
        var recovered = registry?.TryRecoverForNodeType(node.NodeType, degraded, options);
        if (recovered is null)
            return null;
        degradations?.Clear(node.NodeType);
        return node with { Content = recovered };
    }

    // internal for the same reason as ConvertContentJsonElementToTyped above (#3625).
    internal static MeshNode DeserializeContent(
        MeshNode node, JsonSerializerOptions options, ILogger logger,
        MeshWeaver.Mesh.Services.IMeshContentTypeRegistry? contentTypeRegistry,
        ContentDegradationRegistry? degradations = null)
    {
        // Untyped JSON content arrives in TWO shapes: a JsonElement (storage read) or a JsonNode
        // (the AS-WRITTEN shape — application code builds content as JsonObject, and a change
        // notification's entity supplement forwards the written node verbatim). BOTH must be
        // round-tripped to a typed instance here; passing a JsonNode through untouched left
        // consumers' `Content is X` soft-casts silently failing (issue #889 — the buyer's
        // AccessAssignment folding to nothing).
        if (node.Content is not JsonElement { ValueKind: JsonValueKind.Object }
            and not System.Text.Json.Nodes.JsonObject)
            return node;
        try
        {
            // Read the JSON representation directly. A successful query read needs only the
            // materialized content; GetRawText/ToJsonString first creates another full UTF-16
            // payload. Diagnostic text belongs to the failure branches below.
            var deserialized = node.Content switch
            {
                JsonElement el => el.Deserialize<object>(options),
                System.Text.Json.Nodes.JsonObject jo => jo.Deserialize<object>(options),
                _ => null,
            };
            if (deserialized is null)
                return node;
            // 🚨 Bad-data tolerance: Deserialize<object> degrades BACK to a JsonElement when
            // the caller's TypeRegistry can't resolve the $type — the GetQuery resolution
            // boundary then hands consumers an untyped JsonElement and every `Content is X`
            // soft-cast silently fails.
            if (deserialized is JsonElement degraded)
            {
                // Self-heal via the mesh-wide content-type registry before warning — same cure as
                // the GetStream seam above: re-type a dynamically-compiled NodeType's content that
                // this domain-agnostic hub's frozen options can't resolve (reimport-renders-empty).
                var recovered = contentTypeRegistry?.TryRecoverForNodeType(node.NodeType, degraded, options);
                if (recovered is not null)
                {
                    degradations?.Clear(node.NodeType);
                    return node with { Content = recovered };
                }

                // 🚨 Carries the exception for the same reason the GetStream seam does — see there.
                // A record with no exception object cannot reach the trace log, which is the only
                // sink the untyped-content shard gate scans (#3625).
                // Plugins#2799 — deferred during the boot registration window, as at the GetStream seam.
                // #6674 — classified once, carried by the record and by the marker (see GetStream).
                var discriminator = Discriminator(degraded);
                var unbound = UnboundContentType(node.NodeType, degraded, contentTypeRegistry);
                if (degradations?.RecordClassifiedDeferringWarning(
                        node.NodeType, node.Path, "MeshNodeStreamCache.GetQuery", discriminator, unbound) == true)
                    return node;
                var shape = ContentShapes.Describe(node.Content);
                var cause = ContentDegradationCauses.For(unbound);
                logger.LogWarning(
                    new MeshNodeContentDegradedException(
                        "MeshNodeStreamCache.GetQuery", node.Path, node.NodeType, rawJson: null)
                    {
                        Cause = cause,
                        Shape = shape,
                    },
                    "MeshNodeStreamCache.GetQuery: Content for {Path} (nodeType {NodeType}) "
                    + "stayed an untyped JsonElement after deserialization ({Cause}) — downstream "
                    + "'Content is X'/'as X' consumers will fail (renders empty). Shape: {ContentShape}",
                    node.Path, node.NodeType, cause, shape);
                return node;
            }
            degradations?.ClearAfterTypedRead(node.NodeType);   // #9141 — typed: it resolves now
            return node with { Content = deserialized };
        }
        catch (Exception ex)
        {
            // Was a bare `catch { return node; }` — a swallowed deserialization fault at the
            // cross-hub GetQuery boundary that left Content an untyped JsonElement with NO
            // trace. Keep returning the node (a read must not fault the whole query) but make
            // the fault VISIBLE — this is the secretly-errors-as-a-timeout class.
            // 🚨 Wrapped in the degradation marker so this seam reaches the SAME gate key as the two
            // silent seams (#3625). It already carried an exception and so already reached the trace
            // sink — but its wording is "stays", not "stayed", so the phrase-grep the gate ran could
            // never match it either. Keying the gate on the exception TYPE rather than on prose is
            // what closes that third blind spot; `ex` rides along as the inner exception, so the
            // deserialization stack is still in the record.
            // No parsed element here — the parse is what failed — so the NodeType is the only key
            // Unresolved() can re-ask under, which is the exact route it prefers anyway.
            degradations?.Record(node.NodeType, node.Path, "MeshNodeStreamCache.GetQuery");
            var shape = ContentShapes.Describe(node.Content);
            logger.LogWarning(
                new MeshNodeContentDegradedException(
                    "MeshNodeStreamCache.GetQuery", node.Path, node.NodeType, rawJson: null, ex)
                {
                    Shape = shape,
                },
                "MeshNodeStreamCache.GetQuery: FAILED to deserialize Content for {Path} (nodeType {NodeType}) "
                + "— content stays an untyped JsonElement; downstream 'Content is X' will fail (renders "
                + "empty). Shape: {ContentShape}",
                node.Path, node.NodeType, shape);
            return node;
        }
    }

    /// <summary>
    /// Removes the cached entry for <paramref name="path"/> so the next
    /// <c>GetStream</c> call rebuilds a fresh stream. Called by
    /// <c>HandleDeleteNodeRequest</c> after the persistence delete commits —
    /// the Replay(1) cache otherwise holds the pre-delete MeshNode forever
    /// (the upstream observable doesn't emit "deleted" — the per-node hub is
    /// gone). Also drops the storm-breaker negative entry for the path — an
    /// invalidation means "give this path a completely fresh resolution attempt",
    /// so a stale failure window (error, fail count, backoff) must not outlive
    /// it; if the path is genuinely absent, the next read re-records. Idempotent.
    /// </summary>
    public void Invalidate(string path)
    {
        var invalidatedClaim = InvalidateNegativeProbe(path);
        TryRemoveNegativeGeneration(path, invalidatedClaim, out _);
        if (_streams.TryRemove(path, out var lazyEntry))
        {
            // Dispose the upstream SubscribeRequest so it doesn't dangle in
            // mesh hub's responseSubjects after the path is deleted — and
            // detach + dispose the underlying sync streams so nothing keeps
            // heartbeating a deleted owner. MarkEvicted makes any straggling
            // wrapper reference transparently re-resolve (and hit the deleted
            // node's NotFound → storm breaker) instead of attaching to a dead
            // subject. Skip for Lazy<Entry> that never ran its factory.
            if (lazyEntry.IsValueCreated)
            {
                try
                {
                    var entry = lazyEntry.Value;
                    var detached = entry.Handle.DetachUpstreams();
                    entry.MarkEvicted();
                    var released = TearDownEntry(path, entry, detached);
                    // Its readers are told, never left holding a subject nothing writes again
                    // (#5011). "No node found" is the text the missing-node classifiers match.
                    entry.EndReaders(new MeshNodeReadEndedWithDeleteException(path));
                    readStreamEvictions.OnNext(new ReadStreamEviction(path, released, "invalidate"));
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex,
                        "MeshNodeStreamCache: error disposing hydration subscription for {Path}",
                        path);
                }
            }
            logger.LogDebug("MeshNodeStreamCache: invalidated entry for {Path}", path);
        }
    }

    /// <summary>
    /// True when <paramref name="path"/> is empty or its first segment matches
    /// a known NodeType name (from <see cref="SatelliteTableMapping"/>).
    /// Used by <c>GetStream</c> to skip the access-check round-trip on
    /// non-partition-rooted paths, which previously triggered the prod
    /// 2026-05-21 regression where <c>PostgreSqlPathRoutingAdapter</c>
    /// lower-cased the segment as a schema name and blew up with
    /// <c>relation "thread.mesh_nodes" does not exist</c>.
    /// </summary>
    private static bool LooksLikeNodeTypePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        var slashIdx = path.IndexOf('/');
        var firstSegment = slashIdx < 0 ? path : path[..slashIdx];
        if (string.IsNullOrEmpty(firstSegment)) return true;
        // NodeTypeToSuffix is the canonical registry of "this is a NodeType
        // name, not a partition name". If the first segment is in here, the
        // path was never going to resolve as a partition path.
        return PartitionDefinition.IsSatelliteNodeType(firstSegment);
    }
}

/// <summary>
/// One released read entry of <see cref="MeshNodeStreamCache"/> — emitted on
/// <c>ReadStreamEvictions</c> for diagnostics and deterministic tests.
/// <paramref name="UpstreamReleased"/> is true when at least one upstream sync
/// stream (the <c>SubscribeRequest</c> client whose 45s heartbeat kept the
/// owner-side mirror alive) was actually disposed as part of the release.
/// <paramref name="Reason"/> ∈ { "idle", "invalidate", "storm-breaker", "transient-breaker",
/// "faulted", "recreated" } — "storm-breaker", "transient-breaker" and "faulted" all come from
/// <c>EvictFaultedEntry</c>, distinguished by which re-probe trigger claimed the entry; "recreated" is
/// <c>RetireEntryOpenedOnDeletedAddress</c>.
/// </summary>
internal sealed record ReadStreamEviction(string Path, bool UpstreamReleased, string Reason);

/// <summary>
/// The cache's own signal that a read entry was RETIRED because it was opened on its path's deleted
/// node and the path has been written again (<c>MeshNodeStreamCache.RetireEntryOpenedOnDeletedAddress</c>).
/// Never delivered to a reader: <c>SharedView</c> intercepts it and moves the reader to the path's
/// current entry. It is an exception only because a subject's terminal is the one notification every
/// attached reader is guaranteed to receive.
/// </summary>
internal sealed class ReadEntryRetiredException(string path)
    : InvalidOperationException($"The read entry for '{path}' was opened on its deleted node and retired when the node was written again.")
{
    /// <summary>The retired entry's path.</summary>
    public string Path { get; } = path;
}
