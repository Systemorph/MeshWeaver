using System.Collections.Concurrent;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// Mesh-scoped resolver of named <see cref="IIoPool"/> instances. Registered as a
/// singleton in <c>MeshBuilder</c>, so its lifetime IS the mesh's: when the mesh
/// is disposed every pool (and its <see cref="SemaphoreSlim"/>) dies with it. No
/// static state — the backing dictionary is an instance field.
///
/// <para>Pools are created lazily on first use, so Wave-2/3 pool names
/// (<see cref="IoPoolNames.Http"/>, etc.) cost nothing until a leaf actually
/// touches that resource class.</para>
/// </summary>
public sealed class IoPoolRegistry : IDisposable
{
    private readonly ConcurrentDictionary<string, IoPool> _pools = new(StringComparer.Ordinal);
    // Serial write lanes (SerialWriteLane) by name — an instance field, so they die with the mesh.
    private readonly ConcurrentDictionary<string, SerialWriteLane> _lanes = new(StringComparer.Ordinal);
    // Set once DrainAll begins: every lane asked for after that is created CLOSED (GetSerialLane).
    private int _lanesDraining;
    // Set once a silo's stop waits for the accepted writes: a lane created after that overtakes too.
    private int _lanesOvertaking;
    private readonly IoPoolOptions _options;
    private readonly ILogger<IoPoolRegistry>? _logger;
    private int _disposing;
    private readonly System.Reactive.Subjects.AsyncSubject<int> _disposed = new();

    // The subscriptions owned for the MESH's lifetime (OwnUntilDrain, #7992) — instance fields on a
    // mesh-scoped singleton, never static. Released (disposed) by ReleaseOwnedUntilDrain, which every
    // drain entry point runs BEFORE it cancels a single pool. Set once, then enumerated: an Own that
    // reads the flag after adding releases its own entry, so none is missed by a racing release.
    private readonly ConcurrentDictionary<long, OwnedUntilDrain> _ownedUntilDrain = new();
    private long _nextOwnedTicket;
    private int _ownersReleasing;

    // Hub disposals the silo's stop must let finish BEFORE it disposes the lanes and pools
    // (TrackDisposalBeforeRelease, MeshWeaver#9543): an Orleans deactivation starts its hub's
    // dispose and returns at once, so the dispose flush is still queued when the catalog reports
    // every grain deactivated. Keyed by ticket; an entry removes itself when its disposal settles.
    private readonly ConcurrentDictionary<long, string> _pendingDisposals = new();
    private long _nextDisposalTicket;
    private long _settledDisposals;
    // Set once the stop's wait found nothing left to wait for, or gave up: from then on a
    // registration can no longer be waited for, so it is refused and COUNTED (LateDisposalRegistrations)
    // instead of recorded in a set nobody reads again.
    private int _disposalWaitClosed;
    private long _lateDisposalRegistrations;

    // 🚨 THE POOLS Dispose() IS WAITING ON, kept so the TIMEOUT path can still name them — issue
    // #2480. Dispose() clears _pools (a handed-out pool after disposal would never be joined by
    // anyone), so by the time a caller's bounded wait expires there was nothing left to enumerate
    // and the report named neither pool nor leaf. That is the whole reason #2480's 18 occurrences
    // are all the bare "pooled I/O did not finish within 00:00:30" line with nothing beside it.
    private volatile IReadOnlyList<KeyValuePair<string, IoPool>> _draining = [];

    // Which of _draining have completed their own Disposed. A pool that never unwinds never
    // reports, so this is what separates "joined" from "still holding a thread" WITHOUT waiting.
    private readonly ConcurrentDictionary<string, byte> _reported = new(StringComparer.Ordinal);

    /// <summary>
    /// Emits <c>0</c> once EVERY pool has been drained AND released, then completes: no pool thread
    /// is running any more, so collectible node ALCs may be unloaded and the owning scope released.
    /// The value is always <c>0</c> (see <see cref="IoPool.Disposed"/>): a pool whose leaf never
    /// unwinds makes this NEVER fire rather than fire non-zero, so the caller's bounded wait is the
    /// detector and <see cref="UnreportedResiduals"/> is the attribution.
    ///
    /// <para>🚨 This is what a silo must await before releasing — not <see cref="Dispose"/>'s
    /// return, and not <c>IMessageHub.DisposalCompleted</c> (which covers only action blocks and
    /// message round-trips, never the offloaded ThreadPool I/O). AsyncSubject, so a late
    /// subscriber still receives the report.</para>
    /// </summary>
    public IObservable<int> Disposed => _disposed.AsObservable();

    /// <summary>
    /// Creates the registry with the given per-resource-class concurrency options.
    /// </summary>
    /// <param name="options">Concurrency caps per pool name; defaults are used when null.</param>
    /// <param name="logger">
    /// Optional — resolved from DI when the mesh registers logging. Names the offending pool at
    /// <see cref="DrainAll()"/> time (issue #2480: the teardown report carried no pool name, exception,
    /// or stack, so a fingerprint could never be turned into a direct pointer to the leaf).
    /// </param>
    public IoPoolRegistry(IoPoolOptions? options = null, ILogger<IoPoolRegistry>? logger = null)
    {
        _options = options ?? new IoPoolOptions();
        _logger = logger;
    }

    /// <summary>
    /// Gets (creating on first use) the bounded pool for the given resource-class
    /// name. The cap comes from <see cref="IoPoolOptions.MaxConcurrencyFor"/>.
    /// </summary>
    public IIoPool Get(string name)
    {
        // 🚨 A pool handed out AFTER disposal began would never be cancelled or joined by anyone —
        // work issued on it runs unsupervised straight through the ALC unload, which is the exact
        // hole this whole teardown path exists to close. Dispose() snapshots and clears _pools, so
        // without this a racing Get() silently re-populates the dictionary with a live pool.
        // (Copilot review, #1887.)
        if (Volatile.Read(ref _disposing) != 0)
            return _refused.Value;

        // 🚨 A LOSING CANDIDATE MUST BE DISPOSED. ConcurrentDictionary.GetOrAdd does NOT promise the
        // value factory runs once: on concurrent first use of a name two pools are built and only
        // one is kept. The discarded one used to be garbage — a SemaphoreSlim and a scheduler nobody
        // referenced — so nothing noticed. It no longer is: a pool owns a started `IoPool-cancel`
        // thread from its constructor (#4448), and a thread is a GC ROOT that parks for the process's
        // life unless someone disposes the pool that owns it. So the factory records what it built
        // and anything that did not win the race is disposed, which wakes its canceller and lets it
        // exit. Same reason the refusal path below disposes `raced`.
        IoPool? candidate = null;
        var pool = _pools.GetOrAdd(name, n => candidate = new IoPool(_options.MaxConcurrencyFor(n), _options.DrainTimeout, _options.DrainGrace,
            // Every pool's blocking leaves run on threads of their own, never ThreadPool workers: a
            // blocking leaf holds its thread for as long as it blocks, and the ThreadPool is the one
            // the grain turns run on (#5388, Doc/Architecture/BlockingLeavesOffTheThreadPool). The name
            // only tells the CPU lane from the IO lanes in a dump.
            n == IoPoolNames.CompileCpu
                ? LimitedConcurrencyLevelTaskScheduler.DedicatedThreadName
                : LimitedConcurrencyLevelTaskScheduler.BlockingThreadName)
            {
                CaptureLeafOpeners = _options.CaptureLeafOpeners,
            });
        if (candidate is not null && !ReferenceEquals(pool, candidate))
            candidate.Dispose();

        // Re-check: disposal may have begun between the check above and the add, in which case our
        // pool went in after the snapshot was taken. Pull it back out and refuse — losing a pool
        // mid-shutdown is safe (its work is cancelled), whereas leaving one live is not.
        if (Volatile.Read(ref _disposing) != 0 && _pools.TryRemove(name, out var raced))
        {
            raced.Dispose();
            return _refused.Value;
        }

        return pool;
    }

    // An already-disposed pool: every entry point on it returns a cancelled observable, so a late
    // caller is refused loudly-but-gracefully instead of getting something that will outlive the
    // teardown. Instance, not static — it dies with the registry (NoStaticState).
    private readonly Lazy<IoPool> _refused = new(() =>
    {
        var pool = new IoPool(1);
        pool.Dispose();
        return pool;
    });

    /// <summary>
    /// Gets (creating on first use) the <see cref="SerialWriteLane"/> named <paramref name="name"/>,
    /// whose writes take slots of <paramref name="budget"/>. The registry owns it for the life of
    /// the mesh and reports it in <see cref="SerialLaneSnapshot"/>, which is what lets a delete
    /// queued in it earn queue credit (MeshWeaver#7464). Every caller asking for one name gets the
    /// same lane; the budget of the first caller is the one it keeps.
    /// </summary>
    /// <param name="name">The lane's name, e.g. <c>pg:Postgres:{schema}</c>.</param>
    /// <param name="budget">The bounded pool the lane's writes take slots of.</param>
    /// <returns>The lane.</returns>
    public SerialWriteLane GetSerialLane(string name, IIoPool budget)
    {
        // 🚨 Never repopulate a closed registry (the same two checks as Get): a lane added after
        // Dispose() cleared _lanes would be disposed by nobody. A refused caller gets a DISPOSED
        // lane, which answers every write with an ObjectDisposedException rather than running it.
        if (Volatile.Read(ref _disposing) != 0)
            return RefusedLane(name, budget);

        // A lane that loses the GetOrAdd race holds no thread and nothing queued; it is disposed.
        SerialWriteLane? candidate = null;
        var lane = _lanes.GetOrAdd(name, n => candidate = new SerialWriteLane(n, budget, _logger));
        if (candidate is not null && !ReferenceEquals(lane, candidate))
            candidate.Dispose();

        // A lane asked for while a DRAIN runs is closed at once: its writes are refused like any
        // write subscribed after the drain began, instead of running outside the drain.
        if (Volatile.Read(ref _lanesDraining) != 0)
            lane.CloseForDrain();

        // Asked for while a silo stop waits for the accepted writes (WhenAcceptedWritesSettled).
        if (Volatile.Read(ref _lanesOvertaking) != 0)
            lane.AllowOvertaking();

        // Re-check: disposal may have begun between the check above and the add, after its
        // snapshot of _lanes. Pull the lane back out and refuse.
        if (Volatile.Read(ref _disposing) != 0 && _lanes.TryRemove(name, out var raced))
        {
            raced.Dispose();
            return RefusedLane(name, budget);
        }

        return lane;
    }

    private SerialWriteLane RefusedLane(string name, IIoPool budget)
    {
        var refused = new SerialWriteLane(name, budget, _logger);
        refused.Dispose();
        return refused;
    }

    /// <summary>
    /// A reading of every serial write lane that EXISTS right now, creating none — the lanes'
    /// counterpart of <see cref="Snapshot"/>, read by a delete's queue credit.
    /// </summary>
    public IReadOnlyList<SerialWriteLaneReading> SerialLaneSnapshot() =>
        _lanes.Values.Select(lane => lane.Read()).ToArray();

    /// <summary>
    /// Total operations currently executing across every pool. Zero means no
    /// offloaded I/O continuation is in flight — the safe point at which the
    /// owning mesh's service scope may be torn down without a continuation
    /// resolving a disposed scope.
    /// </summary>
    public int TotalInFlight => _pools.Values.Sum(p => p.CurrentInFlight);

    /// <summary>
    /// A reading of every pool that EXISTS right now — name, cap, in-flight, queue depth and the
    /// wait distribution — creating none.
    ///
    /// <para>🚨 <b>This is the only honest way to read a pool, and <see cref="Get"/> is not one.</b>
    /// <see cref="Get"/> is a resolver: handed a name no pool carries it MINTS one and hands it
    /// back, brand new and therefore reporting nothing. So a readout built on <see cref="Get"/>
    /// answers a typo, a renamed provider or a backend that is not wired at all with
    /// <c>Samples = 0</c> — indistinguishable from a real, idle pool, and it leaves a phantom in the
    /// registry besides. MeshWeaver#1198's whole history is instruments that answer confidently
    /// wrong; the reading that decides a cap must not be one of them, so it enumerates rather than
    /// asks.</para>
    ///
    /// <para>A point-in-time copy, ordered by name: the underlying dictionary is live and every
    /// counter is lock-free, so the readings are individually consistent and the set is not a
    /// transaction. That is the right trade for a diagnostic — a snapshot that took a lock would
    /// make reading the pools a way to stall them.</para>
    ///
    /// <para>Empty once disposal has begun (<see cref="Dispose"/> clears the pools), which reads
    /// correctly: a torn-down mesh has no pool queueing anybody.</para>
    /// </summary>
    public IReadOnlyList<IoPoolReading> Snapshot() =>
        _pools
            .Select(kv => new IoPoolReading(
                kv.Key,
                kv.Value.MaxConcurrency,
                kv.Value.CurrentInFlight,
                kv.Value.CurrentlyWaiting,
                kv.Value.QueueWait)
            {
                Admission = kv.Value.AdmissionReading
            })
            .OrderBy(r => r.Name, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// What every pool that EXISTS is running now, and the work that has held it longest, creating none
    /// (MeshWeaver#5388). Apart from <see cref="Snapshot"/> because it walks the running work.
    /// </summary>
    internal IReadOnlyList<IoPoolHolders> Holders() =>
        _pools.Select(pool => pool.Value.Holders(pool.Key)).ToArray();

    /// <summary>
    /// Completes once <see cref="TotalInFlight"/> reaches zero (polled), or after
    /// <paramref name="timeout"/> elapses — whichever comes first. This is the
    /// "wait for the I/O queue" half of mesh teardown: hub <c>DisposalCompleted</c>
    /// only drains the action blocks + message round-trips, but I/O offloaded onto
    /// the ThreadPool via <see cref="IIoPool"/> runs independently. If the service
    /// scope is disposed while such an operation is still running, its continuation
    /// (which may resolve a service) throws <see cref="ObjectDisposedException"/>
    /// from the dead service scope — surfacing as an unobserved "catastrophic"
    /// failure. Await this between <c>DisposalCompleted</c> and scope disposal.
    /// On timeout it completes anyway (a stuck slot is a separate bug the caller
    /// can surface from a non-zero <see cref="TotalInFlight"/>).
    /// </summary>
    public IObservable<Unit> WhenDrained(TimeSpan timeout) =>
        Observable.Interval(TimeSpan.FromMilliseconds(20))
            .StartWithInline(-1L)
            .Select(_ => TotalInFlight)
            .Where(inFlight => inFlight == 0)
            .Take(1)
            .Select(_ => Unit.Default)
            .Timeout(timeout)
            .Catch<Unit, Exception>(_ => Observable.Return(Unit.Default));

    /// <summary>
    /// Owns <paramref name="subscription"/> for the MESH's lifetime: it is disposed — its owner's
    /// release — before the pools it runs on are cancelled, by whichever drain comes first
    /// (<see cref="DrainAll()"/> in mesh teardown, <see cref="Dispose"/> at a silo's stop). Dispose the
    /// returned handle to end it earlier; that disposes <paramref name="subscription"/> and forgets it.
    ///
    /// <para><b>Who needs this (#7992).</b> A mesh-scoped service — a catalog, a standing watcher, a
    /// cache — that holds a pooled subscription for as long as the mesh lives. Its natural owner is the
    /// service container (or the mesh hub), and both end AFTER the pools: mesh teardown drains the
    /// pools before the container is disposed, and on a silo <c>IoPoolSiloTeardown</c> cancels them at
    /// the silo's stop, while the mesh hub and every singleton live on until the host's
    /// <c>StoppedAsync</c>. So such a subscription was still attached at every pool cancel and was
    /// reported as an unowned leak, with its <c>.Finally</c> never run. Owning it here puts its release
    /// where its pools end.</para>
    ///
    /// <para><b>Where it runs.</b> On the drain caller's thread, before any lane is closed or any pool
    /// is cancelled, outside every pool gate — the same step <c>RoutingQuiescence</c>'s release is for
    /// routing legs. The pool's cancel still runs no consumer code.</para>
    ///
    /// <para>Owned after the release has begun, <paramref name="subscription"/> is disposed at once and
    /// an empty handle is returned: nothing started on a mesh whose pools are going away outlives them.</para>
    /// </summary>
    /// <param name="subscription">The subscription to own.</param>
    /// <param name="owner">Who holds it, for the release's log line (e.g. the service's type name).</param>
    /// <returns>A handle that ends the subscription early.</returns>
    public IDisposable OwnUntilDrain(IDisposable subscription, string owner)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var ticket = Interlocked.Increment(ref _nextOwnedTicket);
        var owned = new OwnedUntilDrain(subscription, owner, this, ticket);
        _ownedUntilDrain[ticket] = owned;
        // Flag-then-enumerate on the release side, add-then-read here: either the release saw this
        // entry, or this sees the flag — and then whichever removes the entry first disposes it.
        if (Volatile.Read(ref _ownersReleasing) != 0 && _ownedUntilDrain.TryRemove(ticket, out _))
        {
            subscription.Dispose();
            return System.Reactive.Disposables.Disposable.Empty;
        }
        return owned;
    }

    /// <summary>
    /// Registers a hub disposal that is still running, so the silo's stop lets it finish before it
    /// disposes the serial write lanes and the pools (MeshWeaver#9543).
    ///
    /// <para><b>Why.</b> <c>MessageHubGrain.OnDeactivateAsync</c> starts its hub's dispose and returns
    /// at once (it must not park the grain turn). The hub's dispose flush — the final save of state
    /// that a failed or sampled save left pending — runs on these lanes after that return. On a silo
    /// stop the catalog therefore reported every grain deactivated while their flushes were still
    /// queued, and <c>IoPoolSiloTeardown</c> disposed the lanes under them: every flush answered
    /// <see cref="ObjectDisposedException"/> ("was disposed before this write's turn") and the pending
    /// state was lost. Measured on the control instance: about 33,000 such refusals in 24 h, in one
    /// burst per pod stop.</para>
    ///
    /// <para>The entry removes itself when <paramref name="disposalCompleted"/> emits, completes or
    /// faults. Registering once the stop's wait has closed (<see cref="WhenTrackedDisposalsSettled"/>)
    /// or after <see cref="Dispose"/> has begun records nothing — nothing can wait for it any more —
    /// and is counted in <see cref="LateDisposalRegistrations"/> so the stop can say so.</para>
    /// </summary>
    /// <param name="disposalCompleted">The hub's <c>DisposalCompleted</c>.</param>
    /// <param name="owner">Who is disposing (the hub address), for the stop's report.</param>
    public void TrackDisposalBeforeRelease(IObservable<Unit> disposalCompleted, string owner)
    {
        ArgumentNullException.ThrowIfNull(disposalCompleted);
        if (Volatile.Read(ref _disposing) != 0 || Volatile.Read(ref _disposalWaitClosed) != 0)
        {
            Interlocked.Increment(ref _lateDisposalRegistrations);
            return;
        }
        var ticket = Interlocked.Increment(ref _nextDisposalTicket);
        _pendingDisposals[ticket] = owner;

        // 🚨 Insert, THEN re-read the close flag, with a full fence between — the waiter closes, THEN
        // re-reads the dictionary. Either the waiter sees this entry and keeps waiting for it, or this
        // registration sees the close and withdraws itself as late. Never neither: that was the window
        // in which an entry landed after the wait's last look and its flush met a disposed lane.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _disposalWaitClosed) != 0 && _pendingDisposals.TryRemove(ticket, out _))
        {
            Interlocked.Increment(ref _lateDisposalRegistrations);
            return;
        }

        disposalCompleted
            .Take(1)
            .IgnoreElements()
            .Catch<Unit, Exception>(_ => Observable.Empty<Unit>())
            .Subscribe(_ => { }, () =>
            {
                if (_pendingDisposals.TryRemove(ticket, out _))
                    Interlocked.Increment(ref _settledDisposals);
            });
    }

    // Closes every lane to writes subscribed from now on; those already queued keep running in turn. The
    // flag comes BEFORE the snapshot: a lane created from here on is closed by GetSerialLane.
    private SerialWriteLane[] CloseLanesForDrain()
    {
        Volatile.Write(ref _lanesDraining, 1);
        var lanes = _lanes.Values.ToArray();
        foreach (var lane in lanes)
            lane.CloseForDrain();
        return lanes;
    }

    /// <summary>How many tracked hub disposals are still running (<see cref="TrackDisposalBeforeRelease"/>).</summary>
    public int PendingDisposalCount => _pendingDisposals.Count;

    /// <summary>
    /// How many hub disposals registered after the stop's wait had closed or the registry had begun
    /// disposing — disposals nothing waited for, whose dispose flush may have met a disposed lane.
    /// </summary>
    public long LateDisposalRegistrations => Interlocked.Read(ref _lateDisposalRegistrations);

    /// <summary>
    /// Emits once every tracked hub disposal has settled — the owners still running when
    /// <paramref name="budget"/> expired, or an empty list — and completes. Never faults: a disposal
    /// that never finishes is REPORTED by the caller, it must not hold a silo stop forever.
    ///
    /// <para>🚨 It does not wait on ONE snapshot. A disposal registered while an earlier pass is
    /// waiting is picked up by the next pass, and the wait only finishes once a pass finds the set
    /// empty AFTER closing registration — so nothing registered before the close escapes it, and
    /// anything registered after is counted in <see cref="LateDisposalRegistrations"/>. The budget
    /// spans every pass. This is the silo stop's wait: call it once, right before
    /// <see cref="Dispose"/>.</para>
    /// </summary>
    /// <param name="budget">How long to wait for the tracked disposals, across every pass.</param>
    public IObservable<IReadOnlyList<string>> WhenTrackedDisposalsSettled(TimeSpan budget) =>
        PollStop<IReadOnlyList<string>>(() =>
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            return () => AllDisposalsSettled() || elapsed.Elapsed >= budget ? StillRunningOwners() : null;
        });

    /// <summary>
    /// The silo stop's wait (MeshWeaver#9543, #9684): emits once every write this process ACCEPTED has had
    /// its turn — every tracked hub disposal has settled (<see cref="TrackDisposalBeforeRelease"/>), and
    /// then every write already queued on a serial lane has run — or once it gives up, naming what is
    /// left. It has nothing to fault on: a look only reads counters and snapshots of the two dictionaries
    /// (#10030). A subscriber's own fault is the subscriber's to handle. Call it once, right before
    /// <see cref="Dispose"/>, which refuses whatever is still queued.
    ///
    /// <para>🚨 <b>It gives up on a STANDSTILL, not on a clock.</b> The hubs of one partition flush
    /// through one lane, one write at a time, so the time a stop needs is the length of that queue times
    /// the store's latency. The flat 15 s this replaces refused every write still queued when it ran out,
    /// while the lane was working through them: acknowledged state that nothing else held. Now the wait
    /// goes on while a disposal settles or a lane starts or finishes a write, ends after
    /// <paramref name="standstill"/> in which neither happened, and never outlasts
    /// <paramref name="cap"/>.</para>
    ///
    /// <para>🚨 <b>A write that is EXECUTING is not a standstill</b>, and it holds up nobody it has nothing
    /// to do with. The store has it and will answer: on the control instance single statements read from
    /// disk for 15 to 26 s, and a stop that gave up at 15 s cancelled each of them just before its answer
    /// and refused whatever was queued behind it. So while a lane has a write on the store the wait runs to
    /// <paramref name="cap"/>, and from its start every lane lets writes of unrelated paths pass
    /// (<see cref="SerialWriteLane.AllowOvertaking"/>).</para>
    ///
    /// <para><b>And the lanes themselves are waited for</b>, not only the hubs: the flush of a patch
    /// another process sent is queued on the lane by the post-commit flush, and a hub whose own final
    /// flush finds that claim has nothing left to write and settles while the patch is still queued.
    /// Once the disposals are over the lanes are closed to new writes, so this part of the wait cannot be
    /// fed by traffic that is still arriving.</para>
    /// </summary>
    /// <param name="standstill">How long to wait without a disposal settling, a lane advancing or a write executing.</param>
    /// <param name="cap">How long to wait at all.</param>
    /// <returns>What was left when the wait ended.</returns>
    public IObservable<StopSettlement> WhenAcceptedWritesSettled(TimeSpan standstill, TimeSpan cap) =>
        PollStop<StopSettlement>(() =>
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var mark = StopProgress();
            var markedAt = TimeSpan.Zero;
            var lanesClosed = false;
            // The flag before the snapshot, as in CloseLanesForDrain: GetSerialLane covers the later ones.
            Volatile.Write(ref _lanesOvertaking, 1);
            foreach (var lane in _lanes.Values.ToArray())
                lane.AllowOvertaking();
            return () =>
            {
                var now = elapsed.Elapsed;
                var progress = StopProgress();
                if (progress != mark)
                    (mark, markedAt) = (progress, now);
                var givingUp = now >= cap
                    || (now - markedAt >= standstill && !_lanes.Values.Any(lane => lane.Read().InFlight > 0));

                if (!lanesClosed)
                {
                    if (!AllDisposalsSettled() && !givingUp)
                        return null;
                    // From here on nothing new is waited for: a disposal that registers now is counted
                    // as late, and a write that arrives now is refused at its turn.
                    Interlocked.Exchange(ref _disposalWaitClosed, 1);
                    CloseLanesForDrain();
                    lanesClosed = true;
                }

                var held = _lanes.Values.Where(lane => !lane.IsDrained).ToArray();
                return held.Length == 0 || givingUp
                    ? new StopSettlement(StillRunningOwners(), held.Select(lane => lane.Read()).ToArray(), now)
                    {
                        HeldPaths = held.SelectMany(lane => lane.HeldPaths()).ToArray(),
                    }
                    : null;
            };
        });

    /// <summary>
    /// How a silo stop's wait for accepted writes ended (<see cref="WhenAcceptedWritesSettled"/>).
    /// </summary>
    /// <param name="StillRunning">The hubs whose disposal had not settled.</param>
    /// <param name="HeldLanes">The lanes that still held accepted writes.</param>
    /// <param name="Waited">How long the wait took.</param>
    public sealed record StopSettlement(
        IReadOnlyList<string> StillRunning, IReadOnlyList<SerialWriteLaneReading> HeldLanes, TimeSpan Waited)
    {
        /// <summary>The paths whose accepted writes were not over, as far as their callers named them.</summary>
        public IReadOnlyList<string> HeldPaths { get; init; } = [];
    }

    // One look every 20 ms (as WhenDrained), the first at once. `start` runs per subscription and returns
    // the look, which answers null while the wait goes on.
    private static IObservable<T> PollStop<T>(Func<Func<T?>> start) where T : class =>
        Observable.Defer(() =>
        {
            var look = start();
            return Observable.Interval(TimeSpan.FromMilliseconds(20))
                .StartWithInline(-1L)
                .SelectMany(_ => look() is { } result ? Observable.Return(result) : Observable.Empty<T>())
                .Take(1);
        });

    // Close, then look again (see TrackDisposalBeforeRelease for the other half): an entry that landed
    // before the close is still waited for, one that lands after it withdraws itself as late.
    private bool AllDisposalsSettled()
    {
        if (!_pendingDisposals.IsEmpty)
            return false;
        Interlocked.Exchange(ref _disposalWaitClosed, 1);
        return _pendingDisposals.IsEmpty;
    }

    // Grows exactly when a tracked disposal settles or a lane starts or ends a write's turn — never
    // because something new arrived.
    private long StopProgress() =>
        Interlocked.Read(ref _settledDisposals)
        + _lanes.Values.Sum(lane => lane.DrainProgress.Admitted + lane.DrainProgress.Finished + lane.Overtaken);

    private string[] StillRunningOwners() => _pendingDisposals.Values.ToArray();

    /// <summary>How many subscriptions are owned until the drain right now (<see cref="OwnUntilDrain"/>).</summary>
    public int OwnedUntilDrainCount => _ownedUntilDrain.Count;

    /// <summary>
    /// Disposes every subscription owned until the drain, on this thread, and refuses new ones. A
    /// subscription whose dispose throws is reported at Error and does not stop the others: every one
    /// is attempted, and the drain that follows still runs.
    /// </summary>
    private void ReleaseOwnedUntilDrain(string prefix)
    {
        if (Interlocked.Exchange(ref _ownersReleasing, 1) != 0)
            return;
        var released = new List<string>();
        foreach (var ticket in _ownedUntilDrain.Keys.ToArray())
        {
            if (!_ownedUntilDrain.TryRemove(ticket, out var owned))
                continue;
            released.Add(owned.Owner);
            try
            {
                owned.Subscription.Dispose();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex,
                    "{Prefix}: releasing the subscription owned by {Owner} before the pools drain threw — "
                    + "the other owned subscriptions are still released and the drain still runs",
                    prefix, owned.Owner);
            }
        }
        if (released.Count > 0)
            _logger?.LogInformation(
                "{Prefix}: released {Count} subscription(s) owned for the mesh's lifetime before cancelling "
                + "the pools: {Owners}",
                prefix, released.Count,
                string.Join(", ", released.GroupBy(o => o, StringComparer.Ordinal)
                    .Select(g => g.Count() == 1 ? g.Key : $"{g.Key}×{g.Count()}")));
    }

    /// <summary>One subscription owned until the drain, and the handle that ends it early.</summary>
    private sealed class OwnedUntilDrain(IDisposable subscription, string owner, IoPoolRegistry registry, long ticket)
        : IDisposable
    {
        public IDisposable Subscription { get; } = subscription;
        public string Owner { get; } = owner;

        public void Dispose()
        {
            // Only the side that removes the entry disposes it: an early dispose racing the release
            // disposes the subscription exactly once.
            if (registry._ownedUntilDrain.TryRemove(ticket, out _))
                Subscription.Dispose();
        }
    }

    /// <summary>
    /// Synchronously drains every created pool: cancels all in-flight leaves and JOINS (blocks until
    /// they have unwound) — see <see cref="IoPool.Drain"/>. Unlike <see cref="WhenDrained"/> (which
    /// only WAITS, so a live change-feed subscription never reaches zero and it times out), this
    /// CANCELS the work so it actually stops. Call it between the hub's <c>DisposalCompleted</c>
    /// and service-scope disposal so no pooled I/O thread is still executing a collectible node ALC's
    /// compiled types when that scope disposes and unloads them (the teardown use-after-unload SIGSEGV).
    /// </summary>
    /// <returns>
    /// The total number of leaves across all pools that did NOT unwind within the drain budget
    /// (see <see cref="IoPool.Drain"/>). <c>0</c> means the join is real and the caller may proceed
    /// to scope disposal / ALC unload. Non-zero means live work survives teardown — surface it.
    /// </returns>
    public int DrainAll() => DrainAll(out _);

    /// <summary>
    /// <see cref="DrainAll()"/>, but also handing back WHICH pool leaked and how much.
    ///
    /// <para>🚨 <b>Why the ILogger warning was not enough.</b> The residual warning added for
    /// #2480 goes to <see cref="ILogger"/>, and <c>DrainAll</c> runs during mesh teardown — after
    /// the mesh's log sink has stopped capturing. Measured on the #2616 shard-2 trx: of <b>294</b>
    /// <c>Mesh.Dispose() invoking</c> windows, <b>zero</b> contain a single ILogger line at any
    /// level, while the same trx carries 84 <c>[Warning] [SynchronizationStream]</c> and 76
    /// <c>[Warning] [RoutingServiceBase]</c> records from BEFORE dispose. So the one diagnostic
    /// written to name the offending pool is structurally invisible in exactly the window it
    /// exists for: two occurrences of the drain flake (#2578, #2616) and the leaf is still an
    /// anonymous <c>"1"</c>.</para>
    ///
    /// <para>The residual therefore has to travel back as a RETURN VALUE, so the caller can put it
    /// somewhere that survives dispose — <c>TestPhaseTrace</c> in the test base, the
    /// <c>TeardownReport</c> in production. A diagnostic that can only be read where nobody is
    /// listening is the same defect as no diagnostic at all.</para>
    /// </summary>
    /// <param name="byPool">
    /// One entry per pool that did NOT fully unwind, in drain order. Empty on a clean drain.
    /// </param>
    public int DrainAll(out IReadOnlyList<PoolResidual> byPool) => DrainAll(out byPool, out _);

    /// <summary>
    /// <see cref="DrainAll(out IReadOnlyList{PoolResidual})"/>, also handing back the leaves each pool
    /// had to CANCEL because they outlived the drain grace with the pool making no further progress
    /// (<see cref="IoPool.LeavesCancelledAfterGrace"/>). Those leaves unwound — they are not a
    /// residual — but each is a unit of work that did not finish its job; the teardown report names
    /// them so a wedged write, read or compile is a visible finding rather than a silent kill.
    /// </summary>
    /// <param name="byPool">One entry per pool that did NOT fully unwind, in drain order.</param>
    /// <param name="cancelledByPool">One entry per pool that had to cancel a wedged leaf, in drain order.</param>
    public int DrainAll(out IReadOnlyList<PoolResidual> byPool, out IReadOnlyList<PoolResidual> cancelledByPool)
    {
        // 🚨 THE OWNERS FIRST (#7992): what is owned for the mesh's lifetime is disposed here, on this
        // caller's thread, before any lane closes or any pool is cancelled — so its bookkeeping runs as
        // an owner's release, never as a leak the cancel tears down with no terminal.
        ReleaseOwnedUntilDrain("IoPoolDrain");
        var leaked = 0;
        var residuals = new List<PoolResidual>();
        var cancelled = new List<PoolResidual>();

        // 🚨 THE LANES FIRST, while the budget pools still admit (MeshWeaver#7464). A serial lane
        // has only its head admitted to a pool; draining the pool first would refuse every write
        // queued behind it instead of giving that backlog the drain's grace. So every lane is CLOSED
        // to new writes at once, and then all of them are watched TOGETHER under ONE stall bound: the
        // wait goes on while any lane's writes advance and ends after one DrainGrace in which none
        // did — never a fresh grace per lane, which would multiply the bound by the lane count.
        var lanes = CloseLanesForDrain();
        while (lanes.Where(lane => !lane.IsDrained).ToArray() is { Length: > 0 } pending)
        {
            // Only lanes that still hold pre-drain work are watched: a drained lane's late refusals
            // are not progress, and must not restart the grace for a lane that is stuck.
            var marks = pending.Select(lane => lane.DrainProgress).ToArray();
            var progressed = SpinWait.SpinUntil(
                () => pending.Where((lane, i) => lane.IsDrained || lane.DrainProgress != marks[i]).Any(),
                _options.DrainGrace);
            if (!progressed)
                break;
        }
        // A lane still holding accepted writes now is STALLED: its head is stuck, or waits on a
        // budget that no other lane released. Named here, as a warning — not added to the cancelled
        // set: those writes are not cancelled by this step (the pool drain below cancels a stuck head
        // and counts it there once; the writes behind it are refused when their turn comes).
        foreach (var lane in lanes.Where(lane => !lane.IsDrained))
        {
            var reading = lane.Read();
            _logger?.LogWarning(
                "IoPoolDrain: write lane '{Lane}' made no progress within the {Grace} drain grace with "
                + "{Held} accepted write(s) not yet run — the pool drain below cancels its head and the "
                + "writes behind it are refused. Find why the lane stalled; do not widen the grace.",
                lane.Name, _options.DrainGrace, reading.InFlight + reading.Waiting);
        }

        foreach (var kvp in _pools)
        {
            // Read the sites BEFORE the drain returns nothing to name: Drain() joins, so by the
            // time it hands back a residual the surviving leaves are exactly the ones still
            // registered — but a leaf that unwinds during the join must not be reported, so this
            // is read after Drain and reflects what is genuinely still running.
            var residual = kvp.Value.Drain();
            ReportUnownedLeaks(kvp.Key, kvp.Value, "IoPoolDrain");
            var wedged = kvp.Value.LeavesCancelledAfterGrace;
            if (wedged != 0)
            {
                cancelled.Add(new PoolResidual(kvp.Key, wedged) { Sites = kvp.Value.CancelledLeafSites });
                _logger?.LogWarning(
                    "IoPoolDrain: pool '{PoolName}' had to CANCEL {Wedged} leaf(es) that made no progress "
                    + "within the {Grace} drain grace — that work did not finish its job. Find why it stalled; "
                    + "do not widen the grace. Cancelled: {Sites}", kvp.Key, wedged, _options.DrainGrace,
                    kvp.Value.CancelledLeafSites.Count == 0
                        ? "(no site captured)"
                        : string.Join(" | ", kvp.Value.CancelledLeafSites));
            }
            if (residual != 0)
                residuals.Add(new PoolResidual(kvp.Key, residual) { Sites = kvp.Value.PendingLeafSites });
            if (residual != 0)
                // 🚨 "IoPoolDrain", not "IoPoolSiloTeardown" (Copilot review, PR #2598): DrainAll()
                // is the generic mesh-teardown phase 2 (MeshTeardownExtensions AND
                // MonolithMeshTestBase.DisposeAsync both call it), not just the Orleans silo path —
                // the earlier prefix mislabeled every non-silo residual as if it came from
                // IoPoolSiloTeardown specifically. That class's own Dispose()/Disposed path below
                // keeps the "IoPoolSiloTeardown" prefix; it is where that name is accurate.
                _logger?.LogWarning(
                    "IoPoolDrain: pool '{PoolName}' did not finish {Residual} leaf(es) within "
                    + "the drain budget — a leaf ignored its cancellation token; fix the leaf, do not "
                    + "widen the budget. Still running: {Sites}", kvp.Key, residual,
                    kvp.Value.PendingLeafSites.Count == 0
                        ? "(no site captured)"
                        : string.Join(" | ", kvp.Value.PendingLeafSites));
            leaked += residual;
        }
        byPool = residuals;
        cancelledByPool = cancelled;
        return leaked;
    }

    /// <summary>
    /// The pools whose cancel found subscriptions still attached (<see cref="IoPool.UnownedLeaks"/>),
    /// each with the leak lines as its sites. Empty on a clean teardown. Read-only.
    /// </summary>
    public IReadOnlyList<PoolResidual> UnownedLeaks() =>
        // After Dispose() the pools live on in _draining only (Dispose clears _pools).
        (_draining.Count > 0 ? _draining : _pools.ToArray())
            .Where(kvp => kvp.Value.UnownedLeaks > 0)
            .Select(kvp => new PoolResidual(kvp.Key, kvp.Value.UnownedLeaks) { Sites = kvp.Value.UnownedLeakSites })
            .ToArray();

    /// <summary>
    /// Says, at Error, every subscription <paramref name="pool"/>'s cancel found still attached — a
    /// subscription its owner never disposed, torn down with NO terminal because the pool never runs
    /// consumer code on its canceller (#7968). Error, not Warning: the consumer's own teardown
    /// (its <c>.Finally</c>, its bookkeeping) did not run, and the line names the code to give an owner.
    /// </summary>
    internal void ReportUnownedLeaks(string poolName, IoPool pool, string prefix)
    {
        var leaks = pool.UnownedLeakSites;
        if (leaks.Count == 0)
            return;
        _logger?.LogError(
            "{Prefix}: pool '{PoolName}' was cancelled with {Count} subscription(s) still attached — their "
            + "owners never disposed them, so the pool tore down its side and delivered NO terminal (the "
            + "pool runs no consumer code on its canceller, #7968). Give each an owner that disposes it "
            + "before the pool drains. Unowned: {Leaks}",
            prefix, poolName, leaks.Count, string.Join(" | ", leaks));
    }

    /// <summary>
    /// One pool's unfinished-leaf count from <see cref="DrainAll(out IReadOnlyList{PoolResidual})"/>.
    /// <see cref="ToString"/> is the wire format the teardown traces embed, so a residual reads as
    /// <c>Query=1</c> rather than as a bare <c>1</c>.
    /// </summary>
    public readonly record struct PoolResidual(string Pool, int Residual)
    {
        /// <summary>
        /// The call sites of the leaves that did not unwind — a lambda's compiler-generated name
        /// carries its ENCLOSING method, so this points at the operation to fix. Empty when the
        /// pool could not offer them.
        ///
        /// <para>🚨 Without this the residual is an anonymous <c>AgentStore=1</c>: enough to know a
        /// pool did not drain, never enough to act. #2480 added the POOL NAME and stopped one level
        /// short — measured 2026-08-30, three dirty teardowns in 20 loaded runs of
        /// MeshWeaver.AI.Test named AgentStore, Query and FileSystem on different runs, and none of
        /// the three could be chased any further.</para>
        /// </summary>
        public IReadOnlyList<string> Sites { get; init; } = [];

        /// <summary>
        /// The residual's SYNCHRONOUS leaves — a blocking leaf or a <c>SubscribeThroughPool</c>
        /// subscribe — with the managed thread each one is still holding, so a caller whose join
        /// expired can read that thread's stack (#7277). Not part of <see cref="ToString"/>: the
        /// sites already name them there.
        /// </summary>
        public IReadOnlyList<SynchronousLeaf> SynchronousLeaves { get; init; } = [];

        /// <inheritdoc />
        public override string ToString() =>
            Sites.Count == 0
                ? $"{Pool}={Residual}"
                : $"{Pool}={Residual} [{string.Join(" | ", Sites)}]";
    }

    /// <summary>
    /// One synchronous leaf still in flight: its site (as <see cref="PoolResidual.Sites"/> names it)
    /// and the managed thread it holds until it returns.
    /// </summary>
    /// <param name="Site">The leaf's call site.</param>
    /// <param name="ManagedThreadId">The managed thread the leaf started on and is still holding.</param>
    /// <param name="Ticket">The leaf's own ticket in its pool — unique for the pool's life, unlike the
    /// thread id, which the thread takes on to its next work item once the leaf returns.</param>
    public readonly record struct SynchronousLeaf(string Site, int ManagedThreadId, long Ticket);

    /// <summary>
    /// Whether the synchronous leaf <paramref name="leaf"/> of the draining pool <paramref name="pool"/>
    /// is still in flight. A stack read between two readings that both say yes belongs to that leaf;
    /// once it says no, the thread may already be running unrelated work (#7277).
    /// </summary>
    /// <param name="pool">The pool's name, as <see cref="PoolResidual.Pool"/> carries it.</param>
    /// <param name="leaf">The leaf, as <see cref="PoolResidual.SynchronousLeaves"/> carries it.</param>
    public bool IsLeafInFlight(string pool, SynchronousLeaf leaf) =>
        _draining.Any(kvp => string.Equals(kvp.Key, pool, StringComparison.Ordinal)
                             && kvp.Value.IsLeafInFlight(leaf.Ticket));

    /// <summary>
    /// The budget a host's terminal drain holds shutdown for while waiting on <see cref="Disposed"/>
    /// — see <see cref="IoPoolOptions.SiloJoinBudget"/>. Read from the registry so the waiter needs
    /// no DI resolution of its own: <c>IoPoolSiloTeardown</c> captures this registry while the
    /// container is provably alive and its stop must resolve NOTHING (#1898/#1899).
    /// </summary>
    public TimeSpan SiloJoinBudget => _options.SiloJoinBudget;

    /// <summary>
    /// The pools that <see cref="Dispose"/> asked to unwind and which have NOT reported yet — name,
    /// how many leaves are still in flight, and WHERE those leaves are — readable at ANY moment
    /// after disposal began, without waiting for anything.
    ///
    /// <para>🚨 <b>This is the attribution the TIMEOUT path needs, and it exists because the other
    /// one cannot reach it</b> (issue #2480). <see cref="Dispose"/> subscribes a per-pool warning to
    /// each pool's own <c>Disposed</c>, and that is sound for a pool that unwinds LATE — but a pool
    /// whose leaf never unwinds never completes <c>Disposed</c> at all, so on the one path this
    /// issue ever fires on the per-pool line is never written. The residual attribution was
    /// published on the SUCCESS signal, which is the #4466 inversion pointed at a report: the
    /// failure case is exactly the case that names nothing. Measured: all 18 occurrences of #2480
    /// are the bare <c>pooled I/O did not finish within 00:00:30</c> line, over three weeks, with no
    /// pool, no site and no stack — so "fix the leaf" could never be acted on because nothing ever
    /// said WHICH leaf.</para>
    ///
    /// <para>Empty before <see cref="Dispose"/> is called, and empty once every pool has reported —
    /// so a non-empty result means live pool work outlived the caller's join, which is the finding.
    /// Reads lock-free counters and a <see cref="ConcurrentDictionary{TKey,TValue}"/> only: a
    /// diagnostic must never be the reason a teardown blocks.</para>
    /// </summary>
    public IReadOnlyList<PoolResidual> UnreportedResiduals() =>
        _draining
            .Where(kvp => !_reported.ContainsKey(kvp.Key))
            .Select(kvp => new PoolResidual(kvp.Key, kvp.Value.UnreleasedWork)
            {
                Sites = kvp.Value.PendingLeafSites,
                SynchronousLeaves = kvp.Value.PendingSynchronousLeaves,
            })
            .ToArray();

    /// <summary>Disposes every created pool and clears the registry; called when the mesh is torn down.</summary>
    public void Dispose()
    {
        // Idempotent, and only the first caller reports.
        if (Interlocked.CompareExchange(ref _disposing, 1, 0) != 0) return;

        // 🚨 THE OWNERS FIRST (#7992) — the same step DrainAll opens with. On a silo this Dispose runs
        // at the silo's stop (IoPoolSiloTeardown), while the mesh hub and every mesh-scoped service
        // live on until the host's StoppedAsync: without this, everything those own on the pools is
        // still attached at the cancel below and is torn down as an unowned leak.
        ReleaseOwnedUntilDrain("IoPoolSiloTeardown");

        // The serial lanes hold no thread; their in-flight writes are leaves of the budget pools
        // drained below. Disposing a lane answers every write that has not started with an
        // ObjectDisposedException at its turn, so no caller is left without a verdict.
        foreach (var lane in _lanes.Values)
            lane.Dispose();
        _lanes.Clear();

        // 🚨 NON-BLOCKING. Each pool.Dispose() cancels its leaves and completes its own Disposed
        // when the last one unwinds — nothing here waits. A blocking join belongs nowhere near a
        // Dispose(): `using var pool = …` in an async method runs it on a ThreadPool thread, and
        // parking one there while the leaves it waits for need pool threads starves into a
        // deadlock on a small runner. The WAIT lives on Disposed, awaited asynchronously.
        var pools = _pools.ToArray();
        _pools.Clear();
        // Published BEFORE anything is cancelled, so a caller whose join expires can always
        // enumerate what it was waiting on — _pools is now empty and would name nothing (#2480).
        _draining = pools;
        if (pools.Length == 0)
        {
            _disposed.OnNext(0);
            _disposed.OnCompleted();
            return;
        }

        // Per-pool JOIN record (issue #2480: the silo-teardown report named neither pool nor leaf).
        // Recorded the moment EACH pool's own Disposed fires — independent of the Zip below, and of
        // whether the caller's own bounded wait has already given up — because
        // UnreportedResiduals() subtracts this set: it is what lets the TIMEOUT path name exactly
        // the pools still holding a leaf. There is deliberately no residual-count arm here: a
        // pool's Disposed carries 0 by construction (it fires only once its last leaf unwound), so
        // a "left N leaves" warning on it could never fire (MeshWeaver.Feedback#24). A leaf that
        // never unwinds shows up as a pool MISSING from this set, which is the attribution.
        foreach (var kvp in pools)
        {
            var name = kvp.Key;
            var pool = kvp.Value;
            // The unowned leaks this pool's cancel found (#7968) are said when its Disposed fires —
            // by then the cancel has returned, so the list is complete.
            pool.Disposed.Subscribe(_ =>
            {
                _reported[name] = 0;
                ReportUnownedLeaks(name, pool, "IoPoolSiloTeardown");
            });
        }

        // Zip: one emission once EVERY pool has reported. A pool whose leaf never unwinds never
        // reports, so this never fires — and the caller's bounded wait surfaces that as the timeout
        // it is, rather than a false all-clear.
        Observable.Zip(pools.Select(kvp => kvp.Value.Disposed))
            .Take(1)
            .Subscribe(
                _ => { _disposed.OnNext(0); _disposed.OnCompleted(); },
                _ => { _disposed.OnNext(0); _disposed.OnCompleted(); });

        foreach (var kvp in pools)
            kvp.Value.Dispose();
    }
}
