using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting.AspNetCore.Portal;

/// <summary>
/// The outcome of ONE email → mesh-user lookup, keeping "this user has no node" apart from
/// "the index cannot answer yet" (issue #974).
///
/// <para>A cold cache and an unknown user used to be the same <c>null</c>. That is the trap #637
/// opened: "user unknown" is exactly the input that drives onboarding and provisioning, so a
/// storage stall or a not-yet-hydrated index could route an already-onboarded user into sign-up.
/// The cache is the only party that knows whether it has ever received a snapshot, so it is the
/// only place that can tell the two apart.</para>
/// </summary>
/// <param name="Node">The mesh <c>User</c> node, or <c>null</c> when unknown/unavailable.</param>
/// <param name="UnavailableReason">Why no verdict was reached, or <c>null</c> when the index
/// answered (found OR definitively unknown).</param>
public readonly record struct UserIdentityLookup(MeshNode? Node, string? UnavailableReason)
{
    /// <summary>True when the index reached NO verdict — never evidence the user is unknown.</summary>
    public bool IsUnavailable => UnavailableReason is not null;

    /// <summary>The index answered and found the user's node.</summary>
    public static UserIdentityLookup Found(MeshNode node) => new(node, null);

    /// <summary>The index answered: no mesh <c>User</c> node carries this email. Definitive.</summary>
    public static UserIdentityLookup Unknown { get; } = new(null, null);

    /// <summary>The index could not answer — report unavailable, never "unknown user".</summary>
    public static UserIdentityLookup Unavailable(string reason) => new(null, reason);

    /// <summary>
    /// Why the index refuses to name an account for this address although it answered — today: the
    /// address is carried by more than one <c>User</c> node — or <c>null</c>. An INIT member, never a
    /// primary-constructor parameter, so binaries built against the two-parameter shape keep binding.
    /// </summary>
    public string? AmbiguousReason { get; init; }

    /// <summary>
    /// True when the address is carried by more than one account. A VERDICT (not a degradation) that
    /// resolves to NOBODY: never a pick, never "unknown user" for onboarding, never a local-part fallback.
    /// </summary>
    public bool IsAmbiguous => AmbiguousReason is not null;

    /// <summary>
    /// The index answered and the address names more than one account — resolve to nobody.
    ///
    /// <para>🚨 Shaped as <see cref="Node"/> = <c>null</c> and <see cref="UnavailableReason"/> =
    /// <c>null</c>, so a consumer built before this member existed reads it as <see cref="Unknown"/>.
    /// That is the deliberate choice: an older consumer then keeps the claims identity, whose
    /// email-shaped or colliding id it already refuses, and at worst offers onboarding to the proved
    /// owner of the address. Shaping it as <see cref="Unavailable"/> instead would send an older
    /// consumer down its degraded leg, which falls back to the address's local part as the account id
    /// without the ownership check — an id that may belong to someone else. And it is terminal for
    /// <see cref="UntilDetermined"/> for the same reason: it is an answer, and waiting for a different
    /// one would hang the caller.</para>
    /// </summary>
    public static UserIdentityLookup Ambiguous(string reason) => new(null, null) { AmbiguousReason = reason };

    /// <summary>
    /// The whole decision, as a PURE function of what the index knows — extracted so the
    /// cold-cache boundary is unit-testable without a mesh, a hub or a query subscription (the
    /// same reason <c>AreaErrorClassifier</c> is dependency-free). The cold leg is the one that
    /// matters and the one a live-mesh test cannot pin: by the time a test can observe a real
    /// cache, it has usually already hydrated.
    /// </summary>
    /// <param name="hit">The node found in the index, or <c>null</c> on a miss.</param>
    /// <param name="hydrated">Whether the first snapshot has been applied. A miss is only
    /// authoritative once this is true.</param>
    /// <param name="subscriptionFailure">Non-null once the backing query has faulted; such an
    /// index will never hydrate, so it can never honestly answer "unknown".</param>
    public static UserIdentityLookup Classify(MeshNode? hit, bool hydrated, string? subscriptionFailure)
        => ClassifySingle(hit, hydrated, subscriptionFailure);

    /// <summary>
    /// The same decision over EVERY account the index holds for the address: none or one is
    /// <see cref="Classify"/>; more than one is <see cref="Ambiguous"/> — it
    /// resolves to nobody, whatever the hydration state, because both nodes exist either way and which
    /// of them a read order would pick is not a decision anybody made.
    /// </summary>
    /// <param name="holders">Every node the index holds for the address.</param>
    /// <param name="hydrated">Whether the first snapshot has been applied.</param>
    /// <param name="subscriptionFailure">Non-null once the backing query has faulted.</param>
    public static UserIdentityLookup ClassifyHolders(
        System.Collections.Immutable.ImmutableArray<MeshNode> holders, bool hydrated, string? subscriptionFailure)
        => holders.Length > 1
            ? Ambiguous($"the address is carried by {holders.Length} accounts; an administrator must resolve it")
            : ClassifySingle(holders.IsDefaultOrEmpty ? null : holders[0], hydrated, subscriptionFailure);

    private static UserIdentityLookup ClassifySingle(MeshNode? hit, bool hydrated, string? subscriptionFailure)
    {
        if (hit is not null)
            return Found(hit);
        // The failure outranks hydration: a subscription that faulted AFTER its first snapshot has
        // both set, and "the index is broken" is the more useful and more honest answer — its
        // contents are now arbitrarily stale, so a miss is no longer evidence of anything.
        if (subscriptionFailure is not null)
            return Unavailable(subscriptionFailure);
        return hydrated
            ? Unknown
            : Unavailable("the mesh user index has not received its first snapshot yet");
    }

    /// <summary>
    /// Turns an <b>Unavailable</b> lookup back into a PENDING QUESTION instead of a verdict: emits
    /// the first <b>determinate</b> answer (Found or Unknown) and nothing before it.
    ///
    /// <para>🚨 This is the whole fix for the latched-degraded-identity defect. "The index cannot
    /// answer yet" is not a result to cache — and the thing being waited for is ALREADY an
    /// observable event, because the index is filled by a live <c>nodeType:User</c> query
    /// subscription. So the unavailable leg does not need a timer, a poll, a retry loop or a
    /// <c>Subject</c>: it falls through to the very same emission the success path rides
    /// (<see cref="UserIdentityCache.IndexChanged"/>) and re-asks the same
    /// <see cref="Classify"/> question. Same chain, one extra lap.</para>
    ///
    /// <para><b>🚨 Listen FIRST, then take the reading — never the other way round.</b> A caller
    /// reaches here BECAUSE its own <see cref="UserIdentityCache.Lookup"/> came back unavailable;
    /// between that call and this subscription the snapshot may already have landed, and
    /// <see cref="UserIdentityCache.IndexChanged"/> is a HOT, non-replaying stream, so that emission
    /// is simply gone. Re-asking at subscribe time is what covers that window — but only if the
    /// change feed is already subscribed when the re-ask happens.</para>
    /// <para>This used to be <c>indexChanged.Select(_ =&gt; lookup()).StartWith(lookup())</c>, which
    /// gets that order exactly backwards: <c>StartWith</c>'s argument is evaluated while the chain is
    /// being BUILT, and <c>Concat</c> only subscribes to the change feed after the prepended value has
    /// been delivered. So the window was never closed, merely moved — from "before the caller's own
    /// lookup" to "between the re-ask and the subscribe", a handful of instructions that one
    /// preemption on a loaded machine is enough to stretch across. Lose that emission and there is no
    /// second chance: the index fires once per applied snapshot, and a mesh that has finished writing
    /// never fires again. The observable then never emits — which is a 60 s
    /// <see cref="TimeoutException"/> at the caller and NOT a wrong answer, exactly the shape of
    /// #2031 / #2185 (full-assembly only, green in isolation).</para>
    /// <para>Hence <see cref="Observable.Create{TResult}(Func{IObserver{TResult}, IDisposable})"/>
    /// with the order spelled out rather than implied by an operator's argument-evaluation order:
    /// subscribe, then read. <c>Observer.Synchronize</c> serialises the two producers, since the
    /// index applies its snapshot on the query's thread while the reading is taken on this one.</para>
    ///
    /// <para><b><c>Take(1)</c> is sanctioned here</b> and is not the live-view mistake: this
    /// restores a ONE-SHOT resolution that the success path also performs exactly once. It is not
    /// feeding a data-bound view, and once the index is determinate the degraded state is over —
    /// any later refinement is an explicit write by whoever made it (onboarding calls
    /// <c>CircuitAccessHandler.UpdateUserContext</c>), never this chain firing again.</para>
    ///
    /// <para><b>Unknown terminates it too</b> — deliberately. "This email has no mesh User node" IS
    /// an answer, and the caller's seeded fallback is the correct response to it; continuing to
    /// listen would leave a subscription open for every never-onboarded visitor.</para>
    ///
    /// <para>Pure and dependency-free for the same reason <see cref="Classify"/> is: the temporal
    /// behaviour is testable with a virtual-time scheduler, no mesh, hub or query subscription
    /// required — and the unavailable window is exactly the window a live-mesh test cannot hold
    /// open.</para>
    /// </summary>
    /// <param name="indexChanged">Fires once per applied index snapshot/delta — for the real cache,
    /// <see cref="UserIdentityCache.IndexChanged"/>, which emits only AFTER the change is applied.</param>
    /// <param name="lookup">Re-asks the classified question. Called at subscribe time and once per
    /// <paramref name="indexChanged"/> emission.</param>
    public static IObservable<UserIdentityLookup> UntilDetermined(
        IObservable<Unit> indexChanged,
        Func<UserIdentityLookup> lookup)
    {
        ArgumentNullException.ThrowIfNull(indexChanged);
        ArgumentNullException.ThrowIfNull(lookup);
        return Observable
            .Create<UserIdentityLookup>(observer =>
            {
                // 🚨 The order of these two statements IS the fix — see the remarks. The change
                // feed is hot and fires once per applied snapshot, so an emission that lands
                // before the subscription exists is unrecoverable.
                var serialized = Observer.Synchronize(observer);
                var changes = indexChanged.Select(_ => lookup()).Subscribe(serialized);
                try
                {
                    serialized.OnNext(lookup());
                }
                catch (Exception ex)
                {
                    // Subscribing FIRST means the feed subscription already exists when the reading
                    // is taken, so a throwing lookup must not simply propagate out of this factory:
                    // `changes` would never be returned, and a live subscription to a hot,
                    // process-wide stream that nobody holds re-invokes `lookup()` for the life of
                    // the cache. Tear it down and report the fault as the sequence's own OnError,
                    // which is what the old Defer/StartWith shape got for free by not having
                    // subscribed yet.
                    changes.Dispose();
                    serialized.OnError(ex);
                    return Disposable.Empty;
                }
                return changes;
            })
            .Where(l => !l.IsUnavailable)
            .Take(1);
    }
}

/// <summary>
/// Hot, in-process index of mesh <c>User</c> nodes by email. Subscribes to
/// <see cref="IMeshService.Query{T}"/> at construction and maintains a
/// <see cref="UserEmailIndex"/> snapshot so the user-context
/// middleware can resolve <c>email → mesh user</c> synchronously without ever
/// awaiting on a hub-touching observable (which would deadlock).
///
/// <para>🚨 The index is EVENTUALLY populated, so a miss is ambiguous until the first snapshot
/// lands. <see cref="Lookup"/> reports that ambiguity instead of hiding it (issue #974); see
/// <see cref="UserIdentityLookup"/> for why a cold cache must never read as "user unknown".</para>
/// </summary>
public sealed class UserIdentityCache : IDisposable
{
    /// <summary>
    /// The SAME nodes keyed by their <c>Id</c> — the username, i.e. the partition key — with the
    /// email each carries. Answers the other direction of the question the email index answers:
    /// "who owns this id?", which is what stops a first-time sign-in from adopting a local part
    /// that already belongs to someone else (MeshWeaver#3561).
    /// </summary>
    ///
    /// <para>Both directions live in ONE <see cref="UserEmailIndex"/>: the email direction is derived
    /// from the per-account record, so an address an account no longer carries stops resolving to it,
    /// and an address carried by more than one account resolves to nobody (<see cref="Lookup"/>).</para>
    private readonly UserEmailIndex _index = new();
    // The directory query's connection and its fault watcher. Registered with the hub (released in
    // its ShutDown phase, strictly before any scope closes — the index cannot fill from a dead
    // container) AND disposed by this singleton's own Dispose(), whichever the container reaches
    // first; both are idempotent.
    private readonly CompositeDisposable _connections = new();
    // 🚨 The same connections, owned until the IoPool drain (#7992). The hub's ShutDown phase comes
    // too late on a silo: IoPoolSiloTeardown cancels the pools at the silo's stop, while the mesh hub
    // lives on until the host's StoppedAsync — so the directory read was still attached at the cancel
    // and was reported as an unowned leak. The registry disposes it before any pool is cancelled.
    private readonly IDisposable _ownedUntilIoDrain;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILogger<UserIdentityCache> _logger;

    // The mesh, kept so the directory read can be RE-OPENED after a terminal (see
    // OpenDirectorySubscription). Held as an instance field on a mesh-scoped singleton, never static.
    private readonly IMeshService _mesh;

    // The hot, non-replaying index-change feed. It is an instance Subject rather than the query
    // chain's own multicast so that (a) IndexChanged is a STABLE identity while the chain behind it
    // can be replaced, and (b) a chain's TERMINAL is never replayed to later waiters — a replayed
    // terminal is precisely what made one transient read failure permanent.
    private readonly Subject<Unit> _indexChanged = new();

    // Single-flight gate for opening the directory read: 1 while a chain is open (or opening), 0
    // when the last one terminated and the next caller may open a replacement. An int and
    // Interlocked, never a SemaphoreSlim — nothing waits on it; a caller that loses simply proceeds,
    // because the winner's chain is the one that fills the index.
    private int _opening;

    /// <summary>
    /// Fires once per index snapshot/delta, AFTER it has been applied to <see cref="_index"/>.
    ///
    /// <para>This is the observable event that makes an UNAVAILABLE lookup recoverable without any
    /// new machinery: the index is filled by a live query subscription, so "ask again when the
    /// index learns something" is already an event this object receives. Callers compose it via
    /// <see cref="UserIdentityLookup.UntilDetermined"/> rather than re-subscribing the query.</para>
    ///
    /// <para>🚨 <c>Apply</c> runs INSIDE the multicast source (a <c>Select</c> ahead of
    /// <see cref="Observable.Publish{TSource}(IObservable{TSource})"/>), not in a subscriber. That
    /// is what guarantees every observer of this stream sees an index that ALREADY contains the
    /// change it is being told about — an ordering that a second <c>Subscribe</c> alongside the
    /// cache's own could not promise. It also keeps the upstream at exactly ONE subscription no
    /// matter how many circuits are waiting.</para>
    /// </summary>
    public IObservable<Unit> IndexChanged { get; }

    /// <summary>
    /// Set once the first <c>Initial</c>/<c>Reset</c> snapshot has been applied. Until then the
    /// index is EMPTY BUT NOT AUTHORITATIVE, and a miss means "ask again", not "no such user".
    /// Instance field, written from the query subscription and read from request threads —
    /// <see cref="Volatile"/> so the flip is visible without a lock.
    /// </summary>
    private bool _hydrated;

    /// <summary>
    /// Set the first time ANY snapshot is applied, and never cleared — unlike
    /// <see cref="_hydrated"/>, which a <c>Reset</c> or a re-open lowers again. It is what tells
    /// "this process has never been able to identify anybody" (the boot state readiness gates on,
    /// #6850) from "the directory is being rebuilt after it had already answered" (a transient that
    /// <see cref="Lookup"/> already reports as Unavailable and repairs on its own).
    /// </summary>
    private bool _everHydrated;

    /// <summary>
    /// Set when the backing query subscription FAILS. A faulted index never hydrates, so every
    /// later lookup is unavailable rather than silently, permanently "unknown" — which would make
    /// a dead subscription look exactly like an empty user directory.
    /// </summary>
    private string? _subscriptionFailure;

    /// <summary>
    /// The directory read this index is built from — exposed so its two non-negotiable properties
    /// are assertable without a mesh (see the 🚨 note in the constructor for what each one costs).
    ///
    /// <list type="bullet">
    ///   <item><b>Complete</b> — an ENUMERATION, not a search page. The query is unpinned, so on
    ///     Postgres a request that states no limit is answered with the 50 most recently modified
    ///     matches and the caller cannot tell.</item>
    ///   <item><b>System</b> — a process-wide directory, resolved once, used to answer "who is the
    ///     caller"; it must not inherit the permissions of whoever happened to construct it.</item>
    /// </list>
    /// </summary>
    public static MeshQueryRequest DirectoryQuery { get; } =
        MeshQueryRequest.FromQuery("nodeType:User").AsSystem().Complete();

    /// <summary>
    /// Subscribes to the live <c>nodeType:User</c> query and builds the email-to-node index.
    /// The index is ready as soon as the first query emission arrives.
    /// </summary>
    /// <param name="mesh">Mesh service used to subscribe to the synced user-node query.</param>
    /// <param name="hub">Hub whose JSON serializer options are used when deserializing node content.</param>
    /// <param name="logger">Logger for subscription failures and deserialization warnings.</param>
    public UserIdentityCache(IMeshService mesh, IMessageHub hub, ILogger<UserIdentityCache> logger)
    {
        _jsonOptions = hub.JsonSerializerOptions;
        _logger = logger;
        // Post-v10: each User node lives at the root of its own partition
        // (path = ObjectId, namespace = ""). The legacy `namespace:User` filter
        // matched only the old `User/{id}` layout and missed every per-user
        // partition — so email→User resolution returned null and Index.razor
        // routed to the raw email ("No node found at 'rbuergi@systemorph.com'").
        // Drop the namespace constraint and fan out across user partitions.
        // Apply sits INSIDE the multicast source so the index is updated before ANY observer is
        // notified, and so the upstream query keeps exactly one subscription however many waiters
        // (see IndexChanged). Publish + Connect, not Publish().RefCount(): the cache's connection
        // is unconditional and lives for the object's lifetime, so the index keeps filling even
        // while nobody is waiting on it — a RefCount that dropped to zero would tear the query down.
        //
        // 🚨 Complete() + AsSystem() are BOTH load-bearing, and each on its own is the whole bug
        // (#1936). This query is the portal's USER DIRECTORY: a row that is missing from it does
        // not shorten a list, it changes who the portal thinks you are.
        //
        //   • Complete() — the query is UNPINNED (no path:/namespace:), so on Postgres it is
        //     served by the cross-schema fan-out. When that fan-out substituted a 50-row default
        //     for a request stating no limit, every user outside the 50 most recently modified
        //     matches fell out of the index — and because a User node's last_modified only moves
        //     when the PROFILE is written, the omission was self-reinforcing: the longer you went
        //     without editing your profile, the more certainly you were missing (the identical
        //     shape as #1216 and #1326).
        //     🚨 That default is GONE (#2048 deleted the paging fan-out shape, which no runtime
        //     caller could reach), so this call no longer changes what THIS query returns — and
        //     saying so is the point, because a call credited with a truncation the runtime does
        //     not perform is one nobody can test. It stays because it is the DECLARATION that this
        //     read is an enumeration: it overrides any limit that reaches the request, and it is
        //     what a future bound would have to honour. UserDirectoryCompletenessTests pins it as
        //     a property of the query, which is where it is falsifiable.
        //   • AsSystem() — the directory is process-wide and is consumed to resolve the CALLING
        //     user's own identity, so it must not be scoped to whichever caller happened to
        //     resolve this singleton first. MeshService.StampViewer pins the viewer from the
        //     ambient AccessContext at CALL time; on a portal that is whoever hit it first after a
        //     restart, and off a circuit's own call tree it is nobody at all — an index built as
        //     Anonymous hydrates EMPTY and answers "no such user" about everyone, forever. Reading
        //     it as System is the framework-plumbing case AsSystem() exists for; it discloses
        //     nothing, because every consumer looks up the AUTHENTICATED caller's OWN email
        //     (UserContextMiddleware, ResolveHttpCaller, CircuitAccessHandler) and reads only
        //     Id / Name / TimeZoneId / Locale off the result.
        //
        // What either omission COSTS, and why it was invisible: a missing row makes Lookup answer
        // a DETERMINATE Unknown — the index is hydrated, so "not here" reads as "no such user".
        // Both context builders then keep the claims SEED, which carries no TimeZoneId and no
        // Locale, so every timestamp renders UTC and every string English; CircuitAccessHandler
        // does not even start its identity repair, because that runs only on Unavailable. Nothing
        // is logged, and ObjectId / Email / IsVirtual all still look correct.
        _mesh = mesh;
        IndexChanged = _indexChanged.AsObservable();
        hub.RegisterForDisposal(_connections);
        _ownedUntilIoDrain = hub.OwnUntilIoDrain(_connections, nameof(UserIdentityCache));
        OpenDirectorySubscription();
    }

    /// <summary>
    /// Opens the directory read and feeds the index — and is RE-openable, which is the whole reason
    /// it is a method rather than three lines in the constructor.
    ///
    /// <para>🚨 <b>A terminal must not be permanent.</b> The directory read is the query fan-in,
    /// which TERMINATES a stalled provider with
    /// <see cref="MeshWeaver.Mesh.QueryProviderStalledException"/> (policy
    /// <c>query-fanin-stall-terminal</c>) — and any provider fault reaches here too. This
    /// subscription used to be opened exactly once in the constructor over a <c>Publish()</c>, so
    /// ONE such terminal set <see cref="_subscriptionFailure"/> for the life of the PROCESS: every
    /// later <see cref="Lookup"/> answered <c>Unavailable</c>, every <see cref="WhenDetermined"/>
    /// waited on a snapshot that could never arrive, and only a pod restart cleared it. That is the
    /// #1316 lesson — a <c>Replay</c>/<c>Publish</c> latch turns one transient read failure into a
    /// per-process outage — one class over, and this was the one latch on the fan-in with no repair
    /// path at all.</para>
    ///
    /// <para><b>The repair is that same discipline, and it is NOT a retry.</b> No timer, no poller,
    /// no backoff, nothing re-subscribes on its own: the dead chain is dropped and the NEXT CALLER
    /// re-opens it. Every consumer reaches this cache through <see cref="Lookup"/>
    /// (<c>UserContextMiddleware</c>, <c>ResolveHttpCaller</c>, <c>CircuitAccessHandler</c>), so on
    /// a live portal the next request or circuit start does that within milliseconds, and the fresh
    /// chain's first snapshot un-parks whoever was already waiting on
    /// <see cref="UserIdentityLookup.UntilDetermined"/>. <see cref="_opening"/> makes it
    /// single-flight, so a burst of concurrent lookups opens exactly ONE upstream.</para>
    ///
    /// <para><b>What did NOT change:</b> <c>Apply</c> still runs ahead of the
    /// <see cref="_indexChanged"/> push, so every observer still sees an index that ALREADY contains
    /// the change it is being told about; the upstream still carries exactly ONE subscription
    /// however many waiters there are; and it is still unconditional and owned (released with
    /// <see cref="_connections"/>), never a <c>RefCount</c> that would tear the directory read down
    /// whenever nobody happens to be waiting. <see cref="IndexChanged"/> is now a stable façade over
    /// an instance <c>Subject</c> instead of the multicast chain itself — deliberately, because a
    /// chain that can be replaced must not be the identity callers hold, and because a
    /// <c>Publish</c> subject's replayed TERMINAL is exactly what made the old shape permanent.</para>
    /// </summary>
    private void OpenDirectorySubscription()
    {
        if (_connections.IsDisposed)
            return;
        if (Interlocked.CompareExchange(ref _opening, 1, 0) != 0)
            return;   // another caller is already opening this chain
        // 🚨 DOWN FIRST, CLEAR, THEN un-fail — the same order, and for the same reason, as
        // Apply's Initial/Reset arm. All three writes are observable by a concurrent Lookup, and two
        // of the six orderings answer a LIE:
        //
        //  • un-fail before going down → the reader sees failure==null AND hydrated==true over the
        //    DEAD chain's index, so a MISS is a definitive "no such user" — the false, actionable
        //    verdict #974/#637 exist to prevent, and the exact input that drives onboarding.
        //  • go down but keep the rows → Classify answers Found(hit) BEFORE it consults either flag
        //    (a hit outranks both, by design), so a user deleted or renamed since the terminal is
        //    still served off a snapshot that has stopped learning. Retaining the unavailable state
        //    does NOT close this one: the hit wins over that too. Only clearing does.
        //
        // In this order the worst a concurrent reader observes is Unavailable, which
        // UntilDetermined turns into a pending question that the replacement chain's first snapshot
        // resolves. Found by review on #5048.
        Volatile.Write(ref _hydrated, false);
        _index.Clear();
        Volatile.Write(ref _subscriptionFailure, null);
        var subscription = new SingleAssignmentDisposable();
        _connections.Add(subscription);
        subscription.Disposable = _mesh
            .Query<MeshNode>(DirectoryQuery)
            // 🚨 A snapshot that is a FLOOR is not a snapshot (#6850 review). The fan-in folds a
            // provider that completed without answering, and a provider's own dropped read
            // (SnapshotIncomplete), into SilentProviders; Apply would treat such an Initial/Reset
            // as authoritative, raise _hydrated/_everHydrated and release readiness while users
            // may be missing — and a miss off it is a definitive "no such user", the false verdict
            // #974 exists to prevent. Refuse it HERE, in the pipeline, so it reaches the error
            // handler below: the failure is recorded and named, the chain is dropped, and the
            // next lookup or readiness probe opens a fresh read.
            .SelectMany(change => RejectIncompleteSnapshot(change))
            .Subscribe(
                change =>
                {
                    Apply(change);
                    _indexChanged.OnNext(Unit.Default);
                },
                ex =>
                {
                    // Record the fault so lookups report UNAVAILABLE rather than answering
                    // "unknown user" off an index that has not filled (#974) — logged, a
                    // classification and never a swallow — and then DROP this chain so the next
                    // caller opens a fresh one. The ORDER matters: the reason is published before
                    // the gate is released, so no caller can observe "not opening, not failed".
                    Volatile.Write(ref _subscriptionFailure,
                        $"user index subscription failed: {ex.GetType().Name}: {ex.Message}");
                    _logger.LogWarning(ex,
                        "UserIdentityCache subscription failed — dropped, so the next lookup opens a "
                        + "fresh directory read");
                    ReleaseSubscription(subscription);
                },
                () =>
                {
                    // A COMPLETED directory read is the same defect wearing a quieter face: the
                    // index stops learning and nothing would ever open another one.
                    Volatile.Write(ref _subscriptionFailure,
                        "user index subscription completed — the directory read is no longer live");
                    _logger.LogWarning(
                        "UserIdentityCache subscription COMPLETED, so the index would stop learning "
                        + "— dropped, so the next lookup opens a fresh directory read");
                    ReleaseSubscription(subscription);
                });
    }

    /// <summary>
    /// Passes every frame through EXCEPT an <c>Initial</c>/<c>Reset</c> that is a floor — one naming
    /// <see cref="QueryResultChange{T}.SilentProviders"/> or carrying
    /// <see cref="QueryResultChange{T}.SnapshotIncomplete"/> — which becomes an error, so the
    /// directory never hydrates off a snapshot that may be missing users.
    /// </summary>
    internal static IObservable<QueryResultChange<MeshNode>> RejectIncompleteSnapshot(
        QueryResultChange<MeshNode> change)
    {
        if (change.ChangeType is not (QueryChangeType.Initial or QueryChangeType.Reset))
            return Observable.Return(change);
        if (change.SilentProviders is { Count: > 0 } silent)
            return Observable.Throw<QueryResultChange<MeshNode>>(new InvalidOperationException(
                $"the directory snapshot is INCOMPLETE: query provider(s) [{string.Join(", ", silent)}] "
                + $"did not answer, so its {change.Items.Count} user(s) are a floor and a miss would "
                + "be a false \"no such user\""));
        if (change.SnapshotIncomplete)
            return Observable.Throw<QueryResultChange<MeshNode>>(new InvalidOperationException(
                $"the directory snapshot is INCOMPLETE: a provider dropped part of its read, so its "
                + $"{change.Items.Count} user(s) are a floor and a miss would be a false \"no such user\""));
        return Observable.Return(change);
    }

    /// <summary>Retires a terminated directory chain and re-arms <see cref="_opening"/> so the next
    /// <see cref="Lookup"/> can open a replacement. Removing it from <see cref="_connections"/>
    /// keeps that registry tracking LIVE chains only, exactly as
    /// <c>MeshNodeStreamCache.EvictFaultedQuery</c> does with its own.</summary>
    private void ReleaseSubscription(IDisposable subscription)
    {
        _connections.Remove(subscription);
        Volatile.Write(ref _opening, 0);
    }

    private void Apply(QueryResultChange<MeshNode> change)
    {
        switch (change.ChangeType)
        {
            case QueryChangeType.Initial:
            case QueryChangeType.Reset:
                // 🚨 UNHYDRATED while the snapshot is rebuilt. A Reset lands on an index that was
                // already authoritative; clearing it with the flag still up would let a concurrent
                // lookup read the half-built index as a definitive "no such user" — the cold-cache
                // ambiguity #974 exists to prevent — and OwnerEmailOf as "nobody owns this id".
                // Down first, rebuild, then up again LAST (below).
                Volatile.Write(ref _hydrated, false);
                _index.Clear();
                foreach (var node in change.Items)
                    if (TryGetEmail(node, out var email))
                        _index.Upsert(node, email);
                // The index is authoritative from here on: a miss now genuinely means "no mesh
                // User node carries this email". Set LAST, after the snapshot is applied, so a
                // concurrent reader never sees "hydrated" over a half-built index.
                Volatile.Write(ref _hydrated, true);
                Volatile.Write(ref _everHydrated, true);
                break;
            case QueryChangeType.Added:
            case QueryChangeType.Updated:
                // Upsert REPLACES the account's previous address: one whose address changed (or was
                // cleared) stops resolving under the old one — it used to keep resolving until the
                // next Reset.
                foreach (var node in change.Items)
                    _index.Upsert(node, TryGetEmail(node, out var email) ? email : null);
                break;
            case QueryChangeType.Removed:
                // Removes THIS account only: another account carrying the same address stays.
                foreach (var node in change.Items)
                    _index.Remove(node);
                break;
        }
    }

    /// <summary>
    /// Synchronous, CLASSIFIED lookup (issue #974): the mesh <c>User</c> node for
    /// <paramref name="email"/>, a definitive "no such user", or "the index cannot answer".
    ///
    /// <para>The three legs, and why each is what it is:
    /// <list type="bullet">
    ///   <item><description>A hit on exactly ONE account is <b>Found</b>.</description></item>
    ///   <item><description>An address carried by MORE than one account is <b>Ambiguous</b> — it
    ///     resolves to nobody, whatever the hydration state (both nodes exist either way).</description></item>
    ///   <item><description>A miss on a HYDRATED index is <b>Unknown</b> — the snapshot has landed,
    ///     so the absence is a fact about the directory.</description></item>
    ///   <item><description>A miss BEFORE the first snapshot, or after the subscription faulted, is
    ///     <b>Unavailable</b>. The index is empty because it has not filled, not because the user
    ///     does not exist, and "user unknown" is precisely the input that drives onboarding and
    ///     provisioning.</description></item>
    /// </list></para>
    ///
    /// <para>An empty email is <b>Unknown</b>, not unavailable: there is nothing to look up, which
    /// is a fact about the input rather than a degradation.</para>
    /// </summary>
    public UserIdentityLookup Lookup(string email)
    {
        if (string.IsNullOrEmpty(email))
            return UserIdentityLookup.Unknown;

        // 🚨 The repair point. A directory read that TERMINATED released the single-flight gate, and
        // this is the call every consumer of the cache makes — so the next lookup after a failure
        // opens a fresh read instead of the failure standing for the life of the process. A no-op
        // whenever a chain is live, which is every ordinary call. See OpenDirectorySubscription: no
        // timer and no retry loop, the caller IS the trigger.
        EnsureOpen();

        var holders = _index.Resolve(email);
        var lookup = UserIdentityLookup.ClassifyHolders(
            holders,
            Volatile.Read(ref _hydrated),
            Volatile.Read(ref _subscriptionFailure));
        if (lookup.IsAmbiguous)
            // The address is not logged; the count is.
            _logger.LogWarning(
                "UserIdentityCache: an address is carried by {Count} User nodes — resolving it to no account. "
                + "An administrator must leave the address on one account.",
                holders.Length);
        return lookup;
    }

    /// <summary>
    /// Re-opens the directory read when the last one TERMINATED; a no-op while a read is live.
    /// <see cref="Lookup"/> calls it on every question, and readiness
    /// (<c>UserDirectoryReadiness</c> (MeshWeaver.Plugins)) calls it on every probe — a pod held out of the
    /// Service receives no lookups, so without the probe a read that failed before its first
    /// snapshot would never be retried. No timer and no retry loop: a caller is the trigger.
    /// </summary>
    public void EnsureOpen()
    {
        if (Volatile.Read(ref _subscriptionFailure) is not null)
            OpenDirectorySubscription();
    }

    /// <summary>
    /// What the directory can answer RIGHT NOW, as one consistent reading — for readiness
    /// (<c>UserDirectoryReadiness</c> (MeshWeaver.Plugins)), never for a lookup decision: a caller resolving a user
    /// asks <see cref="Lookup"/>, which classifies the same fields per question.
    /// </summary>
    public UserDirectoryReading Reading => new(
        Hydrated: Volatile.Read(ref _hydrated),
        EverHydrated: Volatile.Read(ref _everHydrated),
        Failure: Volatile.Read(ref _subscriptionFailure),
        IndexedUsers: _index.AddressCount);

    /// <summary>
    /// The email of the mesh <c>User</c> node whose <c>Id</c> is <paramref name="id"/>, or
    /// <c>null</c> when no such node is indexed — or when the index has not hydrated, since an
    /// answer off an empty index would be a guess. The caller compares it with the signing-in
    /// email: a different owner means the id is TAKEN and must not be adopted as a partition key
    /// (MeshWeaver#3561 — two accounts whose emails differ only by domain shared one home).
    /// </summary>
    public string? OwnerEmailOf(string? id)
    {
        if (string.IsNullOrEmpty(id) || !Volatile.Read(ref _hydrated))
            return null;
        return _index.EmailOf(id);
    }

    /// <summary>
    /// Presence-only lookup for callers that genuinely cannot act on the distinction — they have a
    /// correct fallback for BOTH "unknown" and "cannot answer" and take the same branch either way.
    ///
    /// <para>🚨 Do NOT use this to decide anything a user is told or that provisions/onboards
    /// them: it re-collapses the tri-state that <see cref="Lookup"/> exists to preserve. Call
    /// <see cref="Lookup"/> and branch on <see cref="UserIdentityLookup.IsUnavailable"/> instead.</para>
    /// </summary>
    public MeshNode? TryGetByEmail(string email) => Lookup(email).Node;

    /// <summary>
    /// The node's profile email — the index KEY.
    ///
    /// <para>🚨 Read through <see cref="MeshNodeContentExtensions.ContentAs{T}"/>, never a bare
    /// <c>is JsonElement</c> probe plus reflection. Content arrives typed on the hub that owns the
    /// type, as a <see cref="JsonElement"/> when it degraded at a query seam, and as a
    /// <c>JsonNode</c> from the node builders — and the old shape test handled only the first two,
    /// so any other shape silently dropped the user from the directory. A dropped user is not a
    /// shorter list here: <see cref="Lookup"/> then answers a DETERMINATE "no such user", both
    /// context builders keep the claims seed, and that seed has no TimeZoneId and no Locale
    /// (#1936). Same rule, same failure mode, as the <c>_Policy</c> write storm and #189.</para>
    /// </summary>
    private bool TryGetEmail(MeshNode node, out string email)
    {
        email = "";
        if (node.Content is null) return false;
        try
        {
            var value = node.ContentAs<User>(_jsonOptions, _logger)?.Email;
            if (!string.IsNullOrEmpty(value))
            {
                email = value;
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "UserIdentityCache failed to extract email for {Path}", node.Path);
        }
        return false;
    }

    /// <summary>
    /// Waits for the index to reach a VERDICT for <paramref name="email"/> — Found or a definitive
    /// Unknown — and emits it exactly once. Nothing is emitted while the answer is merely
    /// unavailable; see <see cref="UserIdentityLookup.UntilDetermined"/> for why that is the whole
    /// point and why it needs no timer or retry loop.
    /// </summary>
    /// <param name="email">The email whose mesh <c>User</c> node is being resolved.</param>
    public IObservable<UserIdentityLookup> WhenDetermined(string email) =>
        UserIdentityLookup.UntilDetermined(IndexChanged, () => Lookup(email));

    /// <summary>Disposes the underlying query subscription, stopping further cache updates.</summary>
    public void Dispose()
    {
        _ownedUntilIoDrain.Dispose();
        _connections.Dispose();
    }
}
