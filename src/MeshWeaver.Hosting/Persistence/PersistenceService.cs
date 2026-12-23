using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.Logging;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting.Persistence;

/// <summary>
/// Pure-delegation <see cref="IStorageAdapter"/> facade. Implements the
/// no-<c>Matches</c> contract:
///
/// <list type="bullet">
///   <item><b>Read</b> — try each provider's adapter <c>Read</c> in registration
///     order, take the first non-null result. Read-only providers (Embedded,
///     Static) and writable providers participate equally.</item>
///   <item><b>Write</b> — try writable providers only (<see cref="IPartitionStorageProvider.IsReadOnly"/> = false).
///     Each adapter's <see cref="IStorageAdapter.Write"/> returns <c>null</c>
///     when the path isn't theirs; the chain moves on to the next provider.
///     First non-null result wins. Throw if no writable accepts.</item>
///   <item><b>Delete</b> — fan out across <i>every</i> writable provider in
///     parallel; each self-checks containment (read-or-not) and deletes if
///     owned. Multiple owners (rare, but possible during cache races) each
///     delete their copy. The user-facing emit is the deleted path.
///     🚨 Read spans MORE providers than Delete can reach, so "readable" and
///     "deletable" are not the same predicate; <see cref="FindDeleteBlockingProvider"/>
///     is how a caller asks the DELETE question before it starts removing
///     things, and Delete classifies rather than blanket-refusing when nothing
///     was removed (#1433).</item>
///   <item><b>Exists</b> — fan-out OR; any provider reporting true wins.</item>
/// </list>
///
/// <para>Routing is implicit — there's no central "where does this path live?"
/// predicate. Each adapter knows its own scope (via its own cache, partition
/// catalog, dictionary contents) and short-circuits when the path isn't its.</para>
/// </summary>
public sealed class PersistenceService : IStorageAdapter
{
    private readonly IReadOnlyList<IPartitionStorageProvider> _allOrdered;
    private readonly IReadOnlyList<IPartitionStorageProvider> _writable;
    // The complement of _writable, in read order. A path only THIS set serves is readable but
    // structurally undeletable — see FindDeleteBlockingProvider / Delete (#1433).
    private readonly IReadOnlyList<IPartitionStorageProvider> _readOnly;
    private readonly ILogger<PersistenceService>? _logger;

    /// <summary>
    /// Builds the ordered provider chain: fixed-namespace ("specific") providers
    /// iterate before wildcard ones, each band sorted by descending
    /// <c>Priority</c> (registration order breaks ties). Caches the writable
    /// subset and merges every provider's <c>Changes</c> feed into one stream.
    /// </summary>
    /// <param name="providers">All registered partition storage providers.</param>
    /// <param name="logger">Optional logger for write-claim diagnostics; may be <c>null</c>.</param>
    public PersistenceService(
        IEnumerable<IPartitionStorageProvider> providers,
        ILogger<PersistenceService>? logger = null)
    {
        _logger = logger;
        // Specific (fixed-namespace) providers iterate first so a /Doc/...
        // path lands on EmbeddedResource before any wildcard gets asked.
        // Within bands, higher IPartitionStorageProvider.Priority claims first
        // (durable backends = 100, in-memory catch-all = 0); ties preserve
        // registration order (OrderByDescending is stable). Without the
        // priority sort, the in-memory wildcard that AddOrleansMeshServices
        // registers as a baseline claimed every write ahead of a Postgres
        // provider registered later — the prod 2026-06-11 silent create-loss.
        var all = providers.ToList();
        var specific = all
            .Where(p => p.PartitionDefinition != null
                        && !string.IsNullOrEmpty(p.PartitionDefinition.Namespace))
            .OrderByDescending(p => p.Priority)
            .ToList();
        var wildcard = all
            .Where(p => p.PartitionDefinition == null
                        || string.IsNullOrEmpty(p.PartitionDefinition.Namespace))
            .OrderByDescending(p => p.Priority)
            .ToList();
        _allOrdered = specific.Concat(wildcard).ToList();
        _writable = _allOrdered.Where(p => !p.IsReadOnly).ToList();
        _readOnly = _allOrdered.Where(p => p.IsReadOnly).ToList();

        // Surface the union of every provider's Changes feed so consumers
        // that subscribe to IStorageAdapter.Changes see writes from any
        // provider (per-node hub reconciliation in MeshDataSource etc.).
        _changes = InlineRxOperators.MergeInline(_allOrdered.Select(p => p.Adapter.Changes));
        // …and the union of their declared gaps: a gap in ANY provider's cross-process feed is a
        // gap in this feed (Plugins#3000). A provider without one contributes Never.
        _changeFeedGaps = InlineRxOperators.MergeInline(_allOrdered.Select(p => p.Adapter.ChangeFeedGaps));

        // Probed once, replayed to every later consult (see LegacyPartitionExists).
        _legacyPartitionExists = Observable
            .Defer(() => _allOrdered.Count == 0
                ? Observable.Return<bool?>(null)
                : InlineRxOperators
                    .MergeInline(_allOrdered.Select(p =>
                        // 🚨 Defer + Take(1) + Timeout + Catch — the same shape as
                        // PartitionWriteGuardValidator, and every part of it is load-bearing on a
                        // READ path that a partition-root miss runs through:
                        //   Defer   — a provider that throws SYNCHRONOUSLY when called would throw
                        //             inside this Select, before any observable exists, so the
                        //             Catch below could never see it and the whole probe would
                        //             fault. Deferring turns that into an OnError in the stream.
                        //   Take(1) — the fold is ToList(), which needs every source to COMPLETE.
                        //             A provider that emits and stays open would hang the probe,
                        //             and with it every partition-root read, forever.
                        //   Timeout — a backend that never answers at all is the same wedge. The
                        //             bound is not a tuning knob: the contract already has a word
                        //             for "no answer", and it is `null` = indeterminate. This
                        //             converts a hang into that defined answer instead of silence.
                        Observable.Defer(() => p.PartitionExists(LegacyUserPartitionRepair.LegacyPartition))
                            .Take(1)
                            .Timeout(LegacyProbeTimeout)
                            .Catch((Exception ex) =>
                            {
                                // A provider that cannot answer is INDETERMINATE, never "absent" —
                                // answering false here would disable healing on a genuinely legacy
                                // store because one backend was unreachable.
                                _logger?.LogDebug(ex,
                                    "[Persistence] Legacy-partition probe failed on {Provider}; "
                                    + "treating its answer as indeterminate.", p.GetType().Name);
                                return Observable.Return<bool?>(null);
                            })))
                    .ToList()
                    .Select(answers => answers.Any(a => a is true)
                        ? true
                        : answers.All(a => a is false) ? false : (bool?)null))
            .Replay(1)
            .RefCount();
    }

    private readonly IObservable<DataChangeNotification> _changes;

    /// <inheritdoc />
    public IObservable<DataChangeNotification> Changes => _changes;

    private readonly IObservable<ChangeFeedGap> _changeFeedGaps;

    /// <inheritdoc />
    public IObservable<ChangeFeedGap> ChangeFeedGaps => _changeFeedGaps;

    /// <summary>
    /// Try each adapter's Read in order; emit the first non-null result, or
    /// null if no adapter has the path. <see cref="Observable.Concat{TSource}(IObservable{IObservable{TSource}})"/> with
    /// <see cref="Observable.FirstOrDefaultAsync{TSource}(IObservable{TSource})"/> keeps the chain lazy —
    /// later adapters aren't queried once a hit lands. A miss on a bare partition-root path runs
    /// the legacy-user repair (see <see cref="LegacyUserPartitionRepair"/>) before giving up.
    /// </summary>
    public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options)
        => LegacyUserPartitionRepair.ReadWithRepair(
            path,
            p => ReadCore(p, options),
            n => Write(n, options).Select(saved => (MeshNode?)saved),
            _logger,
            LegacyPartitionExists);

    /// <summary>
    /// Does the legacy <c>User</c> partition exist? OR-folded across providers — one definite
    /// <c>true</c> wins, all-<c>false</c> answers <c>false</c>, and anything indeterminate stays
    /// <see langword="null"/> (the same fold <c>PartitionWriteGuardValidator</c> applies).
    ///
    /// <para>Answered ONCE per service and replayed: the repair consults this on every
    /// partition-root miss, and a schema probe per miss would put a round-trip in front of the
    /// hot read path. Instance field, so the cache dies with the mesh.</para>
    /// </summary>
    private IObservable<bool?> LegacyPartitionExists() => _legacyPartitionExists;

    /// <summary>How long one provider's legacy-partition existence probe may take before it
    /// counts as indeterminate. Same bound as <c>PartitionWriteGuardValidator</c>.</summary>
    private static readonly TimeSpan LegacyProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly IObservable<bool?> _legacyPartitionExists;

    private IObservable<MeshNode?> ReadCore(string path, JsonSerializerOptions options)
        => _allOrdered
            .Select(p => p.Adapter.Read(path, options))
            .Concat()
            .Where(node => node is not null)
            .DefaultIfEmpty(default(MeshNode?))
            .FirstAsync();

    /// <inheritdoc />
    /// <remarks>
    /// 🚨 <b>The facade FORWARDS the batch; it must never degrade it into N point reads.</b>
    /// Without this override the interface DEFAULT applies —
    /// <c>Observable.Merge(paths.Select(p =&gt; Read(p, options)))</c> — and because this type is the
    /// <see cref="IStorageAdapter"/> every host resolves from DI (the guard decorators above it
    /// both delegate <c>ReadMany</c> straight through), <b>every</b> batched read in the platform
    /// silently became one unbounded-concurrency point read per path, and a backend's batched
    /// override was unreachable from the facade. Callers that say in so many words that they are
    /// doing ONE batched read — <c>InstallCompleteness.Observe</c>, <c>StaleMainNodeRepair</c>,
    /// <c>StorageAdapterMeshQueryProvider</c>'s exact-path probe — were doing the opposite.
    ///
    /// <para>🚨 It is not only round-trips. A point read and a batched read <b>do not fail the same
    /// way</b>: <c>PostgreSqlStorageAdapter.Read</c> catches <c>42P01 undefined_table</c> (a
    /// half-provisioned partition whose satellite table was never created) and answers <c>null</c>
    /// — indistinguishable from "no such node" — while its batched path lets that fault
    /// propagate. Under the degraded default, therefore, "this partition's table does not exist"
    /// was spelled exactly like "this node is absent", and a completeness sweep turned it into an
    /// ABSENT name for a healthy node instead of the honest "the mesh could not be read"
    /// (#4200).</para>
    ///
    /// <para><b>Semantics are <see cref="ReadCore"/>'s, applied to a set:</b> providers are tried
    /// in <c>_allOrdered</c> order and the FIRST provider that has a path wins. Provider <c>i + 1</c>
    /// is asked ONLY for the paths still unanswered, and only after provider <c>i</c> has
    /// completed — a <c>Concat</c>-shaped walk, never a <c>Merge</c> across providers, so a later
    /// provider can never answer for a path an earlier one already owns. Order of the emitted
    /// sequence is NOT part of the contract ("Order is not guaranteed; missing paths are simply
    /// absent"), and nothing here adds one.</para>
    ///
    /// <para><b>No legacy-partition repair, deliberately.</b> <see cref="Read"/> wraps
    /// <see cref="ReadCore"/> in <see cref="LegacyUserPartitionRepair.ReadWithRepair"/>; this does
    /// not, and the single-<see cref="Read"/> path is unchanged. That repair fires on a miss for a
    /// BARE PARTITION-ROOT path (<c>{id}</c>, one segment) whose legacy <c>User/{id}</c> twin holds
    /// the real user. A batch is a set of DECLARED CHILD paths — an install manifest, a stale-main
    /// sweep, a query's exact-path probe — so it is not that shape, and running the repair per
    /// element would put a legacy-twin probe plus a durable WRITE behind every bulk miss.</para>
    /// </remarks>
    public IObservable<MeshNode> ReadMany(IReadOnlyCollection<string> paths, JsonSerializerOptions options)
        => paths.Count == 0
            ? Observable.Empty<MeshNode>()
            : ReadManyFrom(
                paths.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase), options, 0);

    /// <summary>
    /// One step of the provider walk: ask provider <paramref name="index"/> for everything still
    /// unanswered, emit what it has, and hand the REMAINDER to the next provider once it
    /// completes.
    ///
    /// <para><c>Publish</c> shares the provider's answers between the two consumers that both need
    /// them — the caller (which gets each node) and the fold that computes what is left — so the
    /// remaining-path set is a running accumulator over a bounded PATH set rather than a
    /// materialised list of nodes, and the provider is subscribed once. <c>Defer</c> is
    /// load-bearing: an adapter that throws SYNCHRONOUSLY from <c>ReadMany</c> (a shape
    /// <c>StorageAdapterMeshQueryProvider</c> guards against explicitly) would otherwise throw out
    /// of the composition instead of arriving as an <c>OnError</c> — and a FAULT must reach the
    /// caller, never be quietly read as "these paths are absent".</para>
    /// </summary>
    private IObservable<MeshNode> ReadManyFrom(
        ImmutableHashSet<string> remaining, JsonSerializerOptions options, int index)
        => index >= _allOrdered.Count || remaining.IsEmpty
            ? Observable.Empty<MeshNode>()
            : Observable.Defer(() => _allOrdered[index].Adapter.ReadMany(remaining, options))
                .Publish(answers => answers.MergeInline(
                    answers
                        .Aggregate(remaining, (rest, node) => rest.Remove(node.Path))
                        .SelectMany(rest => ReadManyFrom(rest, options, index + 1))));

    /// <summary>
    /// Try-then-claim: each writable provider's <see cref="IStorageAdapter.Write"/>
    /// emits the saved node on accept or <c>null</c> on decline. We walk the
    /// chain sequentially (<see cref="Observable.Concat{TSource}(System.Collections.Generic.IEnumerable{IObservable{TSource}})"/>)
    /// and take the FIRST non-null result; if every adapter returned null,
    /// no one saved → throw "couldn't save". This is the canonical pattern
    /// for "must always know where to save" without a central registry.
    /// </summary>
    public IObservable<MeshNode> Write(MeshNode node, JsonSerializerOptions options)
        => TryWriteFrom(node, options, 0)
            .SelectMany(n => n is not null
                ? Observable.Return(n)
                : Observable.Throw<MeshNode>(new InvalidOperationException(
                    $"Could not save '{node.Path}': no writable storage provider accepted the node.")));

    /// <summary>
    /// Sequential try-then-claim, race-free: provider <c>i + 1</c> is subscribed
    /// ONLY after provider <c>i</c> explicitly declined (emitted null / completed
    /// empty). The previous <c>Concat + Take(1)</c> shape advanced to the next
    /// provider on the claimer's synchronous OnCompleted before Take's
    /// unsubscribe landed — a synchronously-emitting claimer (InMemory) raced a
    /// second provider into a DOUBLE WRITE.
    /// </summary>
    private IObservable<MeshNode?> TryWriteFrom(MeshNode node, JsonSerializerOptions options, int index)
        => index >= _writable.Count
            ? Observable.Return<MeshNode?>(null)
            : Observable.Defer(() => _writable[index].Adapter.Write(node, options))
                .Take(1)
                .DefaultIfEmpty()
                .SelectMany(n =>
                {
                    if (n is null)
                        return TryWriteFrom(node, options, index + 1);
                    // Claim diagnostics: which provider actually persisted the
                    // node. Debug-level — flip MeshWeaver...PersistenceService to
                    // Debug to see where a write lands (essential when a wrong
                    // provider claims a path into a non-durable store).
                    var p = _writable[index];
                    _logger?.LogDebug(
                        "[Persistence] write {Path} claimed by {Provider} (adapter {Adapter})",
                        node.Path, p.GetType().Name, p.Adapter.GetType().Name);
                    return Observable.Return<MeshNode?>(n);
                });

    /// <summary>
    /// Sequential try-then-claim for the compare-and-set write, mirroring
    /// <see cref="TryWriteFrom"/>: provider <c>i + 1</c> is asked only after provider <c>i</c>
    /// declined with <c>null</c> ("not my path"). A <c>true</c>/<c>false</c> from a provider is its
    /// VERDICT on the row and ends the walk — a refusal must never be retried against another
    /// store, which would be two chances at a claim that is meant to be exclusive.
    /// Nobody owns the path ⇒ <c>null</c>, which callers read as "no durable arbiter here".
    /// </summary>
    public IObservable<bool?> WriteIfVersion(
        MeshNode node, long expectedVersion, JsonSerializerOptions options)
        => TryWriteIfVersionFrom(node, expectedVersion, options, 0);

    private IObservable<bool?> TryWriteIfVersionFrom(
        MeshNode node, long expectedVersion, JsonSerializerOptions options, int index)
        => index >= _writable.Count
            ? Observable.Return<bool?>(null)
            : Observable.Defer(() => _writable[index].Adapter.WriteIfVersion(node, expectedVersion, options))
                .Take(1)
                .DefaultIfEmpty()
                .SelectMany(applied => applied is null
                    ? TryWriteIfVersionFrom(node, expectedVersion, options, index + 1)
                    : Observable.Return(applied));

    /// <summary>
    /// Fan out across every writable adapter: each self-checks containment
    /// (Read returns non-null) and deletes if owned. Aggregates into the
    /// deleted-path emit.
    ///
    /// <para>🚨 When nothing was deleted, the outcome is CLASSIFIED rather than blanket-refused
    /// (#1433). The old shape threw one <c>InvalidOperationException</c> for two states that mean
    /// opposite things — and, because <see cref="Read"/> consults EVERY provider while this
    /// consults only the writable ones, it threw it for a delete whose requested end state
    /// already held:</para>
    /// <list type="bullet">
    ///   <item><b>Nothing anywhere has the path</b> → it is gone; the delete's requested end state
    ///     HOLDS, so this completes with the path. The caller's existence gate is what answers
    ///     "did this node exist" (<c>HandleDeleteNodeRequest</c> stage 1 →
    ///     <c>NodeNotFound</c>); by the time a commit runs, the row having vanished in between is
    ///     a benign race — a parallel prune, another replica — not a failure. Every concurrent
    ///     delete pruning the same subtree hit this: an ERROR-level "no writable storage provider
    ///     has this node" that reads like a routing bug, for a path that is correctly gone. The
    ///     recursive-delete drain pass already models it exactly this way, with
    ///     <see cref="IStorageAdapter.DeleteIfExists"/>.</item>
    ///   <item><b>A READ-ONLY provider serves it</b> → genuinely undeletable, and now SAID so:
    ///     the refusal names the provider instead of claiming nothing has the node.</item>
    /// </list>
    ///
    /// <para>🚨 What this does NOT do: widen what gets removed. The delete fan-out is still
    /// <see cref="_writable"/> only, still gated on that provider's own containment read — a
    /// read-only provider is never asked to delete, so shipped documentation and static nodes
    /// cannot be tombstoned. The only case that newly SUCCEEDS is the one in which zero bytes are
    /// removed, because there was nothing anywhere to remove.</para>
    /// </summary>
    public IObservable<string> Delete(string path)
        => _writable
            .Select(p => p.Adapter.Read(path, JsonSerializerOptionsCache)
                .SelectMany(existing => existing is null
                    ? Observable.Return(false)
                    : p.Adapter.Delete(path).Select(_ => true)))
            .MergeInline()
            .Aggregate(false, (any, deleted) => any || deleted)
            .SelectMany(any => any
                ? Observable.Return(path)
                // No writable provider held it. Ask ONLY the read-only set here: the writable
                // answer is the one we just computed, and re-probing it would let a concurrent
                // RE-CREATE turn this into a false "deleted" for a node that now exists.
                : FindServingReadOnlyProvider(path).SelectMany(blocking => blocking is null
                    ? Observable.Return(path)
                    : Observable.Throw<string>(new InvalidOperationException(
                        $"Cannot delete '{path}': it is served by the READ-ONLY storage provider "
                        + $"'{blocking}', which no delete can remove from. The node is readable but "
                        + "not stored in any writable provider — remove it at its source, or "
                        + "override it in a writable partition first."))));

    /// <inheritdoc />
    /// <remarks>
    /// One batch per WRITABLE provider, unioned — never one probe-then-delete per path per
    /// provider, which is what made a subtree delete O(paths × providers) round-trips. A provider
    /// reports only what it actually removed, so the union is exactly the set that left storage
    /// and a path no writable provider held is simply absent (the same tolerance
    /// <see cref="Delete"/> has, without its read-only refusal — a bulk delete is a commit-time
    /// operation and the read-only refusal is a PRE-FLIGHT question, already answered by
    /// <see cref="FindDeleteBlockingProvider"/>). A provider that fails part-way fails the batch
    /// with a <see cref="BatchDeletePartiallyAppliedException"/> naming every path no writable
    /// provider still holds, so the caller can retire exactly the paths that are gone.
    /// </remarks>
    public IObservable<IReadOnlyList<string>> DeleteMany(IReadOnlyCollection<string> paths)
        => paths.Count == 0
            ? Observable.Return<IReadOnlyList<string>>([])
            // A provider that fails part-way does not hide what the others removed: every provider
            // is heard to the end, and a failure carries the union (#7396).
            : StorageBatchDelete.Union(paths, _writable.Select(p => new BatchDeleteStore(
                () => p.Adapter.DeleteMany(paths),
                path => p.Adapter.Read(path, JsonSerializerOptionsCache).Select(node => node is not null))));

    /// <inheritdoc />
    /// <remarks>
    /// A WRITABLE holder wins: a path served by BOTH a read-only provider and a writable one (a
    /// db-synced override of a shipped node) is deletable — the delete removes the writable copy —
    /// so only "no writable provider has it, and a read-only one does" blocks.
    /// </remarks>
    public IObservable<string?> FindDeleteBlockingProvider(string path)
        => _readOnly.Count == 0
            // Nothing read-only is registered, so nothing can block. No probe at all — this runs
            // on every user-initiated delete and must cost nothing on the common configuration.
            ? Observable.Return<string?>(null)
            : AnyWritableHas(path).SelectMany(writable => writable
                ? Observable.Return<string?>(null)
                : FindServingReadOnlyProvider(path));

    /// <summary>
    /// The first READ-ONLY provider (in the same order <see cref="Read"/> consults) whose adapter
    /// holds <paramref name="path"/>, or <c>null</c>. A pure read — it never mutates anything.
    /// </summary>
    private IObservable<string?> FindServingReadOnlyProvider(string path)
        => _readOnly.Count == 0
            ? Observable.Return<string?>(null)
            : _readOnly
                .Select(p => p.Adapter.Read(path, JsonSerializerOptionsCache)
                    .Select(node => node is null ? null : DescribeProvider(p)))
                .Concat()
                .Where(name => name is not null)
                .DefaultIfEmpty(null)
                .FirstAsync();

    /// <summary>Fan-out OR: does any WRITABLE provider hold <paramref name="path"/>?</summary>
    private IObservable<bool> AnyWritableHas(string path)
        => _writable.Count == 0
            ? Observable.Return(false)
            : _writable
                .Select(p => p.Adapter.Read(path, JsonSerializerOptionsCache)
                    .Select(node => node is not null))
                .MergeInline()
                .Aggregate(false, (any, has) => any || has);

    private static string DescribeProvider(IPartitionStorageProvider provider)
        => provider.PartitionDefinition?.DataSource is { Length: > 0 } source
            ? $"{provider.Name} ({source})"
            : provider.Name;

    /// <summary>
    /// Shared JsonSerializerOptions instance for containment-check reads
    /// inside <see cref="Delete"/>. Adapters that don't honour custom
    /// options for a presence check are fine with defaults.
    /// </summary>
    private static readonly JsonSerializerOptions JsonSerializerOptionsCache = new();

    /// <summary>
    /// Fan-out OR across every writable provider's <see cref="IStorageAdapter.DeleteIfExists"/>.
    /// Unlike <see cref="Delete"/> (read-then-delete containment probe), this
    /// delegates the atomicity to each adapter — Postgres answers via the DELETE
    /// row count, in-memory via TryRemove — so concurrent single-use consumers
    /// racing across replicas get exactly one <c>true</c>. Never throws on a
    /// missing node: absent everywhere simply emits <c>false</c>.
    /// </summary>
    public IObservable<bool> DeleteIfExists(string path)
        => _writable
            .Select(p => p.Adapter.DeleteIfExists(path))
            .MergeInline()
            .Aggregate(false, (any, deleted) => any || deleted);

    /// <summary>
    /// Fans <see cref="IStorageAdapter.DeleteIfVersionAtMost"/> out to every writable provider
    /// (#6856). Each provider decides atomically for the row it holds. Answers <c>true</c> only when
    /// at least one provider removed a row AND no provider still holds one: a provider whose refusal
    /// left a NEWER row in place must not be hidden by another provider's removal, or the caller
    /// would announce a delete of a node that still exists. A provider that answered <c>false</c> is
    /// asked once whether it still holds the row — that tells "nothing there" from "refused".
    ///
    /// <para>🚨 <b>A copy newer than the limit refuses the WHOLE delete before any copy is
    /// removed.</b> Each provider's removal publishes <c>Deleted</c> on its own feed, which this
    /// composite merges into <see cref="Changes"/>; removing an older copy while a newer one survives
    /// announced a delete of a node that still exists, and a live owner marks its own node deleted on
    /// that event. So every writable provider is read first, and a newer copy anywhere answers
    /// <c>false</c> with nothing removed. The read and the per-provider removals are separate steps —
    /// a newer copy written into a SECOND provider between them is still refused by that provider and
    /// reported by the aggregate below, but the older copy's removal is not undone. Atomicity across
    /// providers is beyond what separate stores can give.</para>
    /// </summary>
    public IObservable<bool> DeleteIfVersionAtMost(string path, long maxVersion, JsonSerializerOptions options)
        => DeleteCopiesIf(path, maxVersion, incarnation: null, options);

    /// <inheritdoc />
    /// <remarks>The same fan-out as <see cref="DeleteIfVersionAtMost"/>; a copy that is newer OR another
    /// incarnation anywhere refuses the whole delete before any copy is removed (#6856).</remarks>
    public IObservable<bool> DeleteIfIncarnationAtMost(
        string path, long maxVersion, DateTimeOffset incarnation, JsonSerializerOptions options)
        => DeleteCopiesIf(path, maxVersion, incarnation, options);

    private IObservable<bool> DeleteCopiesIf(
        string path, long maxVersion, DateTimeOffset? incarnation, JsonSerializerOptions options)
        // Deferred: provider reads may start eagerly, and the probe must read storage as it is when
        // the delete RUNS (see the interface default).
        => Observable.Defer(() => _writable
            .Select(p => p.Adapter.Read(path, options).Take(1).DefaultIfEmpty(null))
            .MergeInline()
            .Any(stored => stored is not null
                && (stored.Version > maxVersion
                    || (incarnation is { } expected && !StorageIncarnation.Matches(stored, expected))))
            .SelectMany(refusedSomewhere => refusedSomewhere
                ? Observable.Return(false)
                : RemoveCopiesAtMost(path, maxVersion, incarnation, options)));

    private IObservable<bool> RemoveCopiesAtMost(
        string path, long maxVersion, DateTimeOffset? incarnation, JsonSerializerOptions options)
        => _writable
            .Select(p => (incarnation is { } expected
                    ? p.Adapter.DeleteIfIncarnationAtMost(path, maxVersion, expected, options)
                    : p.Adapter.DeleteIfVersionAtMost(path, maxVersion, options))
                .Take(1)
                .SelectMany(removed => removed
                    ? Observable.Return((Removed: true, Survives: false))
                    : p.Adapter.Read(path, options)
                        .Take(1)
                        .DefaultIfEmpty(null)
                        .Select(stored => (Removed: false, Survives: stored is not null))))
            .MergeInline()
            .Aggregate((Removed: false, Survives: false),
                (acc, one) => (acc.Removed || one.Removed, acc.Survives || one.Survives))
            .Select(outcome => outcome.Removed && !outcome.Survives);

    /// <summary>
    /// Fan-out OR: any adapter reporting true wins. Implemented via
    /// <see cref="Observable.Any{TSource}(IObservable{TSource})"/> over the merged stream so the chain
    /// completes as soon as the first true lands.
    /// </summary>
    public IObservable<bool> Exists(string path)
        => _allOrdered
            .Select(p => p.Adapter.Exists(path))
            .MergeInline()
            .Any(b => b);

    /// <inheritdoc />
    /// <remarks>
    /// Fan-out OR across the WRITABLE providers only — the same set, and the same reason, as
    /// <see cref="ListDescendantPaths"/>: this answers "did the delete actually remove the row",
    /// and a read-only provider can neither be deleted from nor leave a survivor behind. Consulting
    /// every provider (what <see cref="Exists"/> does) would report a writable override of a
    /// shipped node as still present forever after the override was removed.
    /// </remarks>
    public IObservable<bool> ExistsInWritableStorage(string path)
        => _writable.Count == 0
            ? Observable.Return(false)
            : _writable
                .Select(p => p.Adapter.ExistsInWritableStorage(path))
                .MergeInline()
                .Any(b => b);

    /// <summary>
    /// Deepest prefix across all adapters. Each emits its best prefix; we
    /// pick the one with the largest <c>MatchedSegments</c> (ties broken by
    /// registration order).
    /// </summary>
    public IObservable<(MeshNode? Node, int MatchedSegments)> FindBestPrefixMatch(
        string fullPath, JsonSerializerOptions options)
        => _allOrdered
            .Select(p => p.Adapter.FindBestPrefixMatch(fullPath, options))
            .MergeInline()
            .Aggregate(
                seed: ((MeshNode?)null, MatchedSegments: 0),
                accumulator: (best, current) =>
                    current.MatchedSegments > best.MatchedSegments
                        ? ((MeshNode?)current.Node, current.MatchedSegments)
                        : best);

    /// <summary>
    /// Same fan-out as <see cref="FindBestPrefixMatch"/> but delegates to
    /// each adapter's overridden <see cref="IStorageAdapter.ResolvePath"/>
    /// (Postgres uses a satellite UNION). Deepest match wins.
    /// </summary>
    public IObservable<(MeshNode? Node, int MatchedSegments)> ResolvePath(
        string fullPath, JsonSerializerOptions options)
        => _allOrdered
            .Select(p => p.Adapter.ResolvePath(fullPath, options))
            .MergeInline()
            .Aggregate(
                seed: ((MeshNode?)null, MatchedSegments: 0),
                accumulator: (best, current) =>
                    current.MatchedSegments > best.MatchedSegments
                        ? ((MeshNode?)current.Node, current.MatchedSegments)
                        : best);

    /// <summary>
    /// Union of every provider's child listing: root-level listings fan out to every adapter, and
    /// non-root listings ask each adapter (per-adapter scoping answers empty for paths it doesn't own).
    ///
    /// <para>🚨 A provider that faults, or completes without emitting, faults the listing with
    /// <see cref="ChildListingIncompleteException"/>, which carries the rows the other providers
    /// returned (MeshWeaver#9995). It used to count as an empty answer, so callers that decide on the
    /// ABSENCE of children decided on a storage fault. "There is nothing under this parent" (a missing
    /// table, schema or directory included) is answered by the adapter itself, as an empty listing.</para>
    ///
    /// <para>Not a missing answer: a provider that does not support ROOT-level listing
    /// (<see cref="NotSupportedException"/>: its roots are a query concern), and a fault of a provider
    /// whose declared partition cannot contain <paramref name="parentPath"/>. A teardown cancellation
    /// propagates unchanged, so a walk over a draining pool stops instead of recording a fault.</para>
    /// </summary>
    public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)>
        ListChildPaths(string? parentPath)
        => _allOrdered
            .ToInlineObservable()
            .SelectMany(p => ListChildPathsOf(p, parentPath))
            .Aggregate(
                seed: (Nodes: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                       Dirs: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                       Failed: (string?)null, Fault: (Exception?)null),
                accumulator: (acc, level) =>
                {
                    foreach (var n in level.NodePaths) acc.Nodes.Add(n);
                    foreach (var d in level.DirectoryPaths) acc.Dirs.Add(d);
                    return acc.Fault is null && level.Fault is not null
                        ? acc with { Failed = level.Provider, Fault = level.Fault }
                        : acc;
                })
            .SelectMany(acc => acc is { Failed: { } failed, Fault: { } fault }
                ? Observable.Throw<(IEnumerable<string>, IEnumerable<string>)>(
                    new ChildListingIncompleteException(parentPath, failed, acc.Nodes, acc.Dirs, fault))
                : Observable.Return(((IEnumerable<string>)acc.Nodes, (IEnumerable<string>)acc.Dirs)));

    /// <summary>One provider's share of <see cref="ListChildPaths"/>: its rows, or the fault that kept it from answering.</summary>
    private IObservable<(string Provider, IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths, Exception? Fault)>
        ListChildPathsOf(IPartitionStorageProvider provider, string? parentPath)
    {
        var who = DescribeProvider(provider);
        // Defer: an adapter that throws when CALLED faults this share like one that faults when subscribed.
        return Observable.Defer(() => provider.Adapter.ListChildPaths(parentPath))
            .RequireAnswer(who, parentPath)
            .Select(level => (who, level.NodePaths ?? [], level.DirectoryPaths ?? [], (Exception?)null))
            .Catch<(string, IEnumerable<string>, IEnumerable<string>, Exception?), Exception>(ex =>
            {
                if (FaultClassifier.Classify(ex).IsCancellation)
                    return Observable.Throw<(string, IEnumerable<string>, IEnumerable<string>, Exception?)>(ex);

                var holdsNothingHere = string.IsNullOrEmpty(parentPath)
                    ? ex is NotSupportedException
                    : !CanContain(provider, parentPath);
                if (holdsNothingHere)
                    _logger?.LogDebug(ex,
                        "[Persistence] {Provider} does not serve the child listing of '{Parent}'.", who, parentPath);

                return Observable.Return<(string, IEnumerable<string>, IEnumerable<string>, Exception?)>(
                    (who, [], [], holdsNothingHere ? null : ex));
            });
    }

    /// <summary>
    /// Whether <paramref name="provider"/> can hold children of <paramref name="parentPath"/>: always
    /// for a provider without a declared namespace, otherwise only where the two paths lie on one line.
    /// </summary>
    private static bool CanContain(IPartitionStorageProvider provider, string parentPath)
        => provider.PartitionDefinition?.Namespace is not { Length: > 0 } served
           || IsAtOrUnder(parentPath, served)
           || IsAtOrUnder(served, parentPath);

    private static bool IsAtOrUnder(string path, string root)
        => path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
           && (path.Length == root.Length || path[root.Length] == '/');

    /// <summary>
    /// Authoritative subtree enumeration for the recursive-delete planner and its
    /// post-delete verification: union of every WRITABLE provider's
    /// <see cref="IStorageAdapter.ListDescendantPaths"/>. Writable-only is deliberate —
    /// the set answers "what must a recursive delete remove / what survived it", and
    /// read-only providers (Embedded, Static) can neither be deleted from nor leak
    /// survivors. Errors propagate: an enumeration that fails must fail the delete
    /// loudly instead of reporting a drained subtree it never actually saw.
    ///
    /// <para>🚨 So does a MISSING answer (MeshWeaver#7461): the union below is SEEDED, so a provider
    /// that completed without emitting would contribute nothing and the union would still emit —
    /// "no answer" read as "no descendants". Each provider's enumeration is therefore required to
    /// answer BEFORE the fold, and an empty completion faults with
    /// <see cref="SubtreeEnumerationUnansweredException"/> naming that provider. A provider with
    /// nothing under the root answers with an empty collection, which is an answer.</para>
    /// </summary>
    public IObservable<IReadOnlyCollection<string>> ListDescendantPaths(string rootPath)
        => _writable
            .Select(p => p.Adapter.ListDescendantPaths(rootPath)
                .RequireAnswer(DescribeProvider(p), rootPath))
            .MergeInline()
            .Aggregate(
                seed: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                accumulator: (acc, paths) =>
                {
                    foreach (var path in paths ?? Array.Empty<string>()) acc.Add(path);
                    return acc;
                })
            .Select(acc => (IReadOnlyCollection<string>)acc);

    /// <inheritdoc />
    public IObservable<IEnumerable<string>> ListPartitionSubPaths(string nodePath)
        => _allOrdered
            .Select(p => p.Adapter.ListPartitionSubPaths(nodePath))
            .MergeInline()
            .Aggregate(
                seed: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                accumulator: (acc, paths) =>
                {
                    foreach (var path in paths ?? Enumerable.Empty<string>()) acc.Add(path);
                    return acc;
                })
            .Select(acc => (IEnumerable<string>)acc);

    /// <inheritdoc />
    public IObservable<object> GetPartitionObjects(
        string nodePath, string? subPath, JsonSerializerOptions options)
        => _allOrdered
            .ToInlineObservable()
            .SelectMany(p => p.Adapter.GetPartitionObjects(nodePath, subPath, options)
                .Catch<object, Exception>(_ => Observable.Empty<object>()));

    /// <inheritdoc />
    public IObservable<Unit> SavePartitionObjects(
        string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
        => _writable
            .Select(p => p.Adapter.SavePartitionObjects(nodePath, subPath, objects, options))
            .Concat()
            .Take(1)
            .DefaultIfEmpty(Unit.Default);

    /// <inheritdoc />
    public IObservable<Unit> DeletePartitionObjects(string nodePath, string? subPath = null)
        => _writable
            .Select(p => p.Adapter.DeletePartitionObjects(nodePath, subPath))
            .MergeInline()
            .Aggregate(Unit.Default, (acc, _) => acc);

    /// <inheritdoc />
    public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null)
        => _allOrdered
            .Select(p => p.Adapter.GetPartitionMaxTimestamp(nodePath, subPath))
            .MergeInline()
            .Aggregate(default(DateTimeOffset?), (best, current) =>
                current.HasValue && (!best.HasValue || current.Value > best.Value)
                    ? current
                    : best);
}
