using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Counts the routing work this silo has ACCEPTED and not yet LANDED — every route leg
/// <see cref="RoutingGrain"/> dispatched off its turn, and every <c>DeliveryFailure</c> NACK it
/// is carrying — so the silo stop can hold until that work has terminated
/// (<see cref="RoutingQuiescenceSiloParticipant"/>). Issue #2638.
///
/// <para><b>Why nothing else measures this.</b> <c>RoutingGrain.RouteMessage</c> does O(1) work
/// and returns <c>Forwarded</c> (issue #1028), so from Orleans' point of view the routing grain
/// never has a request in flight: <c>Catalog.DeactivateAllActivations</c> deactivates it
/// instantly, and the <c>DeactivationTimeout</c> it waits on in-flight requests with never
/// applies. The leg itself runs on the routing <c>IIoPool</c>, but
/// <c>SubscribeThroughPool</c> holds its permit for the SUBSCRIBE window only — so
/// <c>IoPoolSiloTeardown</c>'s join at the end of the silo stop sees nothing once the leg has
/// continued past its subscribe (the same gap <see cref="MeshWeaver.Mesh.ActivityTracker"/>
/// closes for activities). And the per-node grain delivery used to be DETACHED from the leg
/// entirely — subscribed inside a <c>Select</c> with its subscription discarded — so its retry
/// timers and its NACK ran under no drain at all. The prod incident is exactly that tail
/// executing after the host had disposed its root container: <c>GetGrain</c> resolving a codec
/// provider from a dead <c>LifetimeScope</c>.</para>
///
/// <para><b>Hold, do not cancel.</b> A message already accepted for routing must still land
/// (<c>OrleansRoutingService.GrainWhileRunning</c> documents why the drain is deliberately
/// ungated). The hold sits at <see cref="ServiceLifecycleStage.Active"/> — BEFORE membership
/// announces <c>ShuttingDown</c> and BEFORE the catalog deactivates a single grain — so a leg
/// finishes against live local hubs, a live transport and a live container, and its NACK, if it
/// needs one, is carried while there is still something to carry it. Bounded: a leg that cannot
/// land inside the budget is reported as the defect it is, and the silo proceeds.</para>
///
/// <para>Same reactive shape as <see cref="MeshWeaver.Mesh.ActivityTracker"/>: deltas in, running
/// count out, serialised by QUEUEING onto one scheduler — no lock, no <c>Interlocked</c>, no
/// async gate. Instance state owned by the mesh (never <c>static</c>).</para>
/// </summary>
public sealed class RoutingQuiescence : IDisposable
{
    private readonly Subject<int> deltas = new();
    // 🚨 Started FLOW-FREE: Rx starts an event loop's thread on its first Schedule, and that
    // thread keeps the starting flow's ExecutionContext for life. This singleton is first
    // touched inside some request, so every count, and every subscriber continuation it emits
    // on, would otherwise run as that request's user (FlowFree.EventLoop).
    private readonly EventLoopScheduler scheduler = FlowFree.EventLoop("RoutingQuiescence");
    private readonly IConnectableObservable<int> counts;
    // Owns the counts connection: released in Dispose(), through the one sanctioned spelling for a
    // rooted connection (ConnectOwnedBy) so the ratchet can see it is owned.
    private readonly CompositeDisposable connections = new();
    private int disposed;

    // 🚨 What is in flight, not just HOW MANY. The count alone made the shutdown residual
    // undiagnosable: #2833 reports one leg outliving the budget and says so itself — "the message
    // names no target, sender, or delivery id and carries no exception or stack", so the confidence
    // was "high on the class of defect, low on the specific leg". A leg that cannot be named cannot
    // be found, and this participant only runs at silo stop, so the occurrence is not reproducible
    // on demand: whatever the log did not say is lost until the next shutdown.
    //
    // Instance state on a mesh-scoped singleton (never static), and a ConcurrentDictionary because
    // legs enter and leave from many threads — the one sanctioned mutable collection, as an
    // instance field.
    private readonly ConcurrentDictionary<long, TrackedLeg> inFlightLegs = new();
    private long ticket;

    /// <summary>
    /// One tracked leg: what it is, and WHEN it was accepted.
    ///
    /// <para>🚨 The timestamp is the whole reason this is a struct and not the bare label it used to
    /// be. The label answers <i>which</i> leg (#2833); the start answers <i>how long</i>, and only
    /// the second separates a busy silo from a leaked slot — see
    /// <see cref="OldestInFlight"/>.</para>
    ///
    /// <para><see cref="Stopwatch.GetTimestamp"/>, never a wall clock: this is an ELAPSED time on one
    /// process, so it must not move when the clock is stepped. Same choice, for the same reason, as
    /// <c>IoPool</c>'s own queue-wait measurement.</para>
    ///
    /// <para>🚨 <b>Accepted is not dispatched (#5703).</b> A stream-routed leg is accepted at ENQUEUE and
    /// may then wait behind every earlier leg of its own stream before its own timeouts even start, so
    /// its age since acceptance is the sum of its predecessors' running times plus its own — sixty
    /// healthy two-second round trips make a 120 s leg that nothing is wrong with. Measuring a leak
    /// on that age filed a Critical "leaked slot or starved silo" for ordinary head-of-line load
    /// (prod 2026-10-05: oldest leg 124 863 ms with 61 legs queued on one stream channel).
    /// <see cref="TrackedLeg.DispatchedTimestamp"/> is therefore stamped separately, when the ordered
    /// channel hands the leg to the routing pool, and is <c>0</c> while it is still queued. It is
    /// deliberately NOT the moment the pool subscribes it: a leg waiting for a pool thread has had its
    /// turn and is not waiting on any other leg, so that wait stays inside the age — it is the
    /// "starved silo" half of the Critical verdict, which must stay visible.</para>
    /// </summary>
    private readonly record struct TrackedLeg(string Label, long StartedTimestamp, long DispatchedTimestamp)
    {
        public bool IsDispatched => DispatchedTimestamp != 0;
    }

    /// <summary>Initializes a new instance of the <see cref="RoutingQuiescence"/> class.</summary>
    public RoutingQuiescence()
    {
        // Replay(1) so a late subscriber (the silo stop) sees the CURRENT count immediately rather
        // than waiting for the next change — a stop on an idle silo must not wait at all.
        counts = deltas
            .ObserveOn(scheduler)
            .Scan(0, (running, delta) => running + delta)
            .StartWithInline(0)
            .Replay(1);
        counts.ConnectOwnedBy(connections);
    }

    /// <summary>
    /// Live count of routing work in flight, starting with the current value. Emits on every
    /// dispatch and every termination, so a consumer waits for zero without polling.
    /// </summary>
    public IObservable<int> InFlightChanges => counts;

    /// <summary>
    /// Completes once no routing work is in flight. Emits immediately when the silo is already idle.
    /// </summary>
    public IObservable<Unit> WhenIdle =>
        counts.Where(running => running == 0).Take(1).Select(_ => Unit.Default);

    /// <summary>
    /// Registers one piece of routing work as in flight. Dispose the returned handle when it
    /// TERMINATES — landed, NACK'd, or faulted — never when it was merely dispatched. A double
    /// dispose does not double-decrement.
    /// </summary>
    public IDisposable Track() => Track("unlabelled");

    /// <summary>
    /// Registers one piece of routing work as in flight, under a label that identifies it if it
    /// fails to land. Dispose the returned handle when it TERMINATES — landed, NACK'd, or faulted —
    /// never when it was merely dispatched. A double dispose does not double-decrement.
    ///
    /// <para>🚨 Pass something that identifies the LEG — a target path, a delivery id, a transport
    /// — because this label is the only thing the shutdown residual can name (#2833). The count
    /// tells you a leg is stuck; the label tells you which.</para>
    /// </summary>
    /// <param name="label">Identity of the work, e.g. <c>"pod-hub → acme/Foo (delivery abc123)"</c>.</param>
    /// <returns>A handle whose disposal marks the work terminated.</returns>
    public IDisposable Track(string label)
    {
        var now = Stopwatch.GetTimestamp();
        return Release(Admit(new TrackedLeg(label, now, now)));
    }

    /// <summary>
    /// Registers one piece of routing work that is ACCEPTED now but only DISPATCHED later — a leg
    /// queued behind earlier legs of its own ordered channel. Call
    /// <see cref="QueuedRoutingLeg.MarkDispatched"/> when the channel hands it to the pool, and dispose
    /// the handle when it terminates, exactly as for <see cref="Track(string)"/>.
    ///
    /// <para>🚨 The distinction is what keeps a QUEUE WAIT from reading as a LEAK (#5703): until it
    /// is dispatched, the leg counts as in flight (the silo stop still holds for it, #2638) but is excluded
    /// from <see cref="OldestInFlight"/> and reported by <see cref="OldestQueued"/> instead.</para>
    /// </summary>
    /// <param name="label">Identity of the work — see <see cref="Track(string)"/>.</param>
    /// <returns>A handle that marks the leg dispatched and, on disposal, terminated.</returns>
    public QueuedRoutingLeg TrackQueued(string label)
    {
        var id = Admit(new TrackedLeg(label, Stopwatch.GetTimestamp(), 0));
        return new QueuedRoutingLeg(() => MarkDispatched(id), Release(id));
    }

    // Stamps a queued leg's dispatch, once; a leg that already terminated stays terminated.
    private void MarkDispatched(long id)
    {
        if (inFlightLegs.TryGetValue(id, out var leg) && !leg.IsDispatched)
            inFlightLegs.TryUpdate(id, leg with { DispatchedTimestamp = Stopwatch.GetTimestamp() }, leg);
    }

    private long Admit(TrackedLeg leg)
    {
        var id = Interlocked.Increment(ref ticket);
        inFlightLegs[id] = leg;
        Push(1);
        return id;
    }

    private IDisposable Release(long id) =>
        Disposable.Create(() =>
        {
            inFlightLegs.TryRemove(id, out _);
            Push(-1);
        });

    /// <summary>
    /// A snapshot of the work currently in flight — each entry the leg's label followed by how long
    /// it has been in flight — OLDEST FIRST, capped so a saturated silo cannot turn its own shutdown
    /// log into a flood. The cap is on the REPORT, not on the tracking.
    ///
    /// <para>🚨 <b>The age is what makes a named leg answerable</b> (#2833). The shutdown residual
    /// printed labels only, and every leg's own terminal bounds — <c>RoutingGrain.ResolveTimeout</c>
    /// (30 s), Orleans' <c>ResponseTimeout</c> per grain-call attempt (30 s), the memory-stream post's
    /// <c>StreamPostTimeout</c> (60 s) — are at least the 30 s hold budget. So a label at expiry
    /// could be either of two opposite facts: a leg accepted moments before the stop that is still
    /// inside its own bound (age ≈ the budget — "why is that bound not shorter than the stop" is the
    /// question), or a slot that stopped coming back long before the stop began (age of minutes —
    /// a leaked leg, and its label is the defect). The three populated occurrences on the issue
    /// could not be read either way. The same reading already separates load from leak on the
    /// saturation report (<see cref="OldestInFlight"/>); the residual now carries it too.</para>
    ///
    /// <para><b>Oldest first</b> because the cap decides what is printed: a leaked leg is by
    /// definition the oldest, and a report that happened to enumerate eleven young legs ahead of
    /// it would hide exactly the one that matters behind "(+N more)".</para>
    /// </summary>
    /// <param name="max">Maximum entries to return.</param>
    /// <returns>Up to <paramref name="max"/> entries (<c>"{label}, in flight {seconds}s"</c>),
    /// oldest first, and a count of any remainder.</returns>
    public (IReadOnlyList<string> Labels, int NotShown) InFlightSample(int max = 10)
    {
        // One read of each (label, start) pair — a leg may land mid-enumeration, and whatever is
        // named here WAS in flight with at least the age printed (same argument as OldestInFlight).
        // The clock is read AFTER the snapshot: a leg tracked during the enumeration must never be
        // measured against an earlier end and print a negative age.
        var legs = inFlightLegs.Values.ToArray();
        var now = Stopwatch.GetTimestamp();
        var all = legs
            .OrderBy(leg => leg.StartedTimestamp)
            .Select(leg => FormatLeg(leg, now))
            .ToArray();
        return all.Length <= max
            ? (all, 0)
            : (all.Take(max).ToArray(), all.Length - max);
    }

    // In flight is measured from ACCEPTANCE (what the silo stop held for); the bracket says how long
    // ago its channel dispatched it to the pool, or that it is still queued behind its channel (#5703).
    private static string FormatLeg(TrackedLeg leg, long nowTimestamp) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{leg.Label}, in flight {Stopwatch.GetElapsedTime(leg.StartedTimestamp, nowTimestamp).TotalSeconds:F1}s")
        + (leg.IsDispatched
            ? string.Create(CultureInfo.InvariantCulture,
                $" (dispatched {Stopwatch.GetElapsedTime(Math.Min(leg.DispatchedTimestamp, nowTimestamp), nowTimestamp).TotalSeconds:F1}s ago)")
            : " (queued, not dispatched)");

    /// <summary>
    /// The DISPATCHED leg that was dispatched LONGEST ago, and how long ago — or <c>null</c> when no leg
    /// is dispatched. A leg still queued behind its own channel is not counted here: it is waiting on
    /// the legs ahead of it, so its wait cannot say anything about a leak (#5703 — see
    /// <see cref="OldestQueued"/>, and <see cref="TrackedLeg.DispatchedTimestamp"/> for the
    /// production reading that made a queue wait file a Critical).
    ///
    /// <para>🚨 <b>This is the discriminator a saturation report cannot otherwise have, and the whole
    /// reason it exists.</b> <c>RoutingGrain</c>'s in-flight COUNT cannot tell a busy silo from one
    /// holding a slot that will never be released: 64 legs each a millisecond old and 64 legs one of
    /// which is twenty minutes old produce the same count, the same queue snapshot and the same pool
    /// gauges. The log site's own advice for telling them apart — <i>"a later line with a HIGHER
    /// episode on this activation means this episode drained"</i> — needs a SECOND sample, and the
    /// incident filer files per sample. So three readings (#5003, #5014, #5134) each captured a
    /// crossing that "excludes nothing", which is the one reading that would have turned a load
    /// ticket into a slot-leak ticket.</para>
    ///
    /// <para>An age answers it in ONE sample: every leg young is load the silo is absorbing; one leg
    /// minutes old is a slot that is not coming back, and <see cref="TrackedLeg.Label"/> names it. And
    /// it is answered by the state the process already holds — no timer, no poller and no watchdog,
    /// which this type deliberately does not have (the silo stop is the only thing that ever waits on
    /// it).</para>
    ///
    /// <para>O(n) over the legs currently in flight, called once per saturation EPISODE because the
    /// report latches — the same cost argument as <c>OrderedRouteDispatcher.QueueSnapshot</c>, never
    /// per route.</para>
    /// </summary>
    /// <returns>The oldest leg's label and age, or <c>null</c> when no leg is in flight.</returns>
    public (string Label, TimeSpan Age)? OldestInFlight() => Oldest(dispatched: true);

    /// <summary>
    /// The leg that has been QUEUED longest without starting — accepted, waiting behind an earlier leg
    /// of its own ordered channel — and for how long; or <c>null</c> when no leg is queued (#5703).
    ///
    /// <para>A queue wait is not a leak: the leg's own timeouts have not started, and the wait ends
    /// when the legs ahead of it do. It is printed so a deep same-stream backlog is visible — the
    /// producer to look at — and it never decides a level; <see cref="OldestInFlight"/> does.</para>
    /// </summary>
    /// <returns>The oldest queued leg's label and wait, or <c>null</c> when none is queued.</returns>
    public (string Label, TimeSpan Age)? OldestQueued() => Oldest(dispatched: false);

    private (string Label, TimeSpan Age)? Oldest(bool dispatched)
    {
        var oldest = long.MaxValue;
        string? label = null;
        // Enumerating a ConcurrentDictionary is a moving target — a leg may land or arrive mid-scan.
        // That is correct for a diagnostic and needs no lock: whatever it names WAS in flight, and the
        // age it reports is a lower bound on that leg's real age. The one thing it must not do is
        // report an age for a leg it did not see, which is why the label and the timestamp are read
        // as ONE value out of the dictionary rather than looked up twice.
        foreach (var leg in inFlightLegs.Values)
        {
            if (leg.IsDispatched != dispatched) continue;
            // A DISPATCHED leg's age runs from its dispatch — never from its acceptance (#5703).
            var since = dispatched ? leg.DispatchedTimestamp : leg.StartedTimestamp;
            if (since >= oldest) continue;
            oldest = since;
            label = leg.Label;
        }
        return label is null ? null : (label, Stopwatch.GetElapsedTime(oldest));
    }

    // 🚨 Tolerant of a straggler AFTER the mesh is gone. This singleton is disposed with the
    // container, and the one thing left that can still call Track()/release on it is precisely a
    // routing tail that outlived everything — the #2638 shape. There is nothing to count it
    // against any more, and the alternative (a disposed Subject throwing ObjectDisposedException
    // out of a Finally) would turn a leg's own bookkeeping into a second fault. The Subject is
    // never disposed for the same reason: with the connection gone it has no observers, so a late
    // push is a no-op rather than a throw.
    // 🚨 #7968 — the OWNER of every routing leg. A leg is a pooled subscription (RoutingGrain.Dispatch,
    // its NACKs, its refused-reply reports, OrderedRouteDispatcher's ordered legs) whose `.Finally`
    // releases bookkeeping: the in-flight route count, this gauge's slot, the ordered channel's FIFO.
    // Until #7968 that `.Finally` ran because the IoPool's drain COMPLETED the leg on its canceller
    // (#1789) — consumer code on the pool's thread, which a held consumer lock turned into a parked
    // cancel. The pool no longer delivers anything there; the leg's owner disposes it instead, and Rx
    // runs `.Finally` on dispose as well, on the disposer's thread. The grain cannot be the owner (a
    // StatelessWorker is recycled; its legs are not), so the silo-scoped gauge is: it already tracks
    // every leg from dispatch to termination, and it is released at the silo stage just before
    // IoPoolSiloTeardown (see RoutingQuiescenceSiloParticipant.Participate), after the hold and the
    // grain deactivations.
    private readonly ConcurrentDictionary<long, IDisposable> ownedLegs = new();
    private long ownedTicket;
    private int releasing;

    /// <summary>
    /// Whether <see cref="ReleaseOwnedLegs"/> has begun: no new routing leg may be started from here
    /// on — the pool drains next — and one handed to <see cref="Own"/> is disposed at once.
    /// </summary>
    public bool IsReleasing => Volatile.Read(ref releasing) != 0;

    /// <summary>
    /// Takes ownership of a routing leg's subscription until it terminates: the returned handle is
    /// disposed by the leg's own <c>.Finally</c> (which removes it), and <see cref="ReleaseOwnedLegs"/>
    /// disposes every leg still owned. Pass a <see cref="SingleAssignmentDisposable"/> created BEFORE
    /// subscribing, so a release that races the subscribe still reaches the subscription.
    /// </summary>
    /// <param name="leg">The leg's subscription (or the slot it will be assigned to).</param>
    /// <returns>
    /// The ownership handle — dispose it when the leg terminates — or <c>null</c> when the owner is
    /// already RELEASING: then <paramref name="leg"/> has been disposed and the caller must NOT start
    /// the routing work (it runs its bookkeeping instead; the pools drain next). A release that begins
    /// after this returned a handle still reaches the leg through <paramref name="leg"/>, whose later
    /// assignment then disposes the subscription at once.
    /// </returns>
    public IDisposable? Own(IDisposable leg)
    {
        var id = Interlocked.Increment(ref ownedTicket);
        ownedLegs[id] = leg;
        // Published-then-read, mirrored in ReleaseOwnedLegs (flag-then-enumerate): either the release
        // sees this entry or this sees the flag — a leg can never escape both.
        if (IsReleasing)
        {
            if (ownedLegs.TryRemove(id, out _))
                leg.Dispose();
            return null;
        }
        return Disposable.Create(() => ownedLegs.TryRemove(id, out _));
    }

    /// <summary>
    /// Disposes every routing leg still owned — their <c>.Finally</c> bookkeeping runs on THIS thread,
    /// the owner's — and refuses legs from now on. Called at the silo stage just before the pools drain
    /// (and again, idempotently, from <see cref="Dispose"/> for a container torn down without an
    /// orderly stop), so a leg is never left for the pool's cancel to find. EVERY leg is attempted; a
    /// leg whose teardown throws does not keep the rest attached — the failures are thrown together
    /// afterwards.
    /// </summary>
    /// <returns>The number of legs disposed.</returns>
    /// <exception cref="AggregateException">One or more legs' teardown threw; all were attempted.</exception>
    public int ReleaseOwnedLegs()
    {
        Interlocked.Exchange(ref releasing, 1);
        var released = 0;
        var failures = System.Collections.Immutable.ImmutableList<Exception>.Empty;
        foreach (var id in ownedLegs.Keys)
        {
            if (!ownedLegs.TryRemove(id, out var leg))
                continue;
            released++;
            try { leg.Dispose(); }
            catch (Exception ex) { failures = failures.Add(ex); }
        }
        if (!failures.IsEmpty)
            throw new AggregateException(
                $"RoutingQuiescence: {failures.Count} of {released} owned routing leg(s) threw while being released; every leg was attempted.",
                failures);
        return released;
    }

    private void Push(int delta)
    {
        if (Volatile.Read(ref disposed) != 0)
            return;
        deltas.OnNext(delta);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        // #7968: the gauge OWNS legs, so its disposal releases them — the orderly silo stop has
        // usually done this already (idempotent), but a container disposed without one (an aborted
        // startup goes straight to host disposal) must not leave legs attached for the pool to find.
        try { ReleaseOwnedLegs(); }
        finally
        {
            connections.Dispose();
            scheduler.Dispose();
        }
    }
}

/// <summary>
/// The handle of a routing leg tracked by <see cref="RoutingQuiescence.TrackQueued"/>: accepted when
/// it was created, DISPATCHED once <see cref="MarkDispatched"/> is called, terminated when disposed (#5703).
/// </summary>
public sealed class QueuedRoutingLeg : IDisposable
{
    private readonly Action markRunning;
    private readonly IDisposable release;

    internal QueuedRoutingLeg(Action markRunning, IDisposable release)
    {
        this.markRunning = markRunning;
        this.release = release;
    }

    /// <summary>
    /// Marks the leg dispatched — call it when its ordered channel hands it to the routing pool, i.e.
    /// when it stops waiting on any other leg. Idempotent; a no-op once the leg has terminated.
    /// </summary>
    public void MarkDispatched() => markRunning();

    /// <summary>Marks the leg terminated. A double dispose does not double-decrement.</summary>
    public void Dispose() => release.Dispose();
}

/// <summary>
/// Holds the silo stop, at <see cref="ServiceLifecycleStage.Active"/>, until the routing work
/// this silo accepted has terminated — see <see cref="RoutingQuiescence"/> for what is counted
/// and why nothing else drains it. Issue #2638.
///
/// <para><b>Stage, and why it is the FIRST thing the stop does.</b> Orleans stops observers in
/// DESCENDING stage order, and <see cref="ServiceLifecycleStage.Active"/> is the highest stage a
/// running silo has started, so this runs before <c>MembershipAgent</c> announces
/// <c>ShuttingDown</c> (<see cref="ServiceLifecycleStage.BecomeActive"/>), before
/// <c>Catalog.DeactivateAllActivations</c> (<see cref="ServiceLifecycleStage.GrainDeactivation"/>),
/// before the message centre stops accepting application messages
/// (<see cref="ServiceLifecycleStage.RuntimeServices"/>) and long before the host disposes its
/// root container. Every leg therefore finishes against exactly what it was dispatched against:
/// live local hubs, a live transport, a live DI container. Held any later, a leg could only be
/// re-placed on another silo (after grain deactivation), or fail (after the transport stopped) —
/// and a NACK attempted after the container is gone is the very incident.</para>
///
/// <para><b>What makes the wait converge.</b> The host fires
/// <c>IHostApplicationLifetime.ApplicationStopping</c> BEFORE it stops any hosted service, and the
/// silo is a hosted service — so by the time this runs, <c>OrleansRoutingService.DeliverMessage</c>
/// already refuses new dispatches as <c>ShuttingDown</c>. The count is monotone non-increasing
/// from here, and on a healthy silo it reaches zero in milliseconds; only a leg that is genuinely
/// not terminating burns the budget, and that is the defect the residual line names.</para>
///
/// <para><b>No deadlock.</b> The wait belongs to the silo lifecycle's own thread-pool task and
/// parks nothing a leg needs: legs run on pool and thread-pool threads, their grain calls are
/// answered by a scheduler that is still fully running, their NACKs land on hubs that are still
/// alive. The Task handed to Orleans is a subscription bridged ONCE at the boundary, exactly like
/// <c>IoPoolSiloTeardown.OnStop</c>. A non-graceful stop (the token already cancelled — Orleans'
/// own <c>OnActiveStop</c> returns immediately on that) holds nothing.</para>
/// </summary>
public sealed class RoutingQuiescenceSiloParticipant
    : ILifecycleParticipant<ISiloLifecycle>, ILifecycleObserver
{
    /// <summary>
    /// The hold budget. Matches <c>MeshTeardownHostedService</c> and <c>IoPoolSiloTeardown</c>:
    /// a leg's own bounds are of this order (<c>RoutingGrain.ResolveTimeout</c> is 30 s), so a leg
    /// still in flight at expiry is one that would not have landed in time anyway.
    /// </summary>
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(30);

    private readonly RoutingQuiescence quiescence;
    private readonly ILogger<RoutingQuiescenceSiloParticipant> logger;
    private readonly TimeSpan budget;

    /// <summary>Creates the participant with the production budget.</summary>
    /// <param name="quiescence">The mesh-scoped routing gauge the stop holds on.</param>
    /// <param name="logger">Logger for the hold's outcome lines.</param>
    public RoutingQuiescenceSiloParticipant(
        RoutingQuiescence quiescence,
        ILogger<RoutingQuiescenceSiloParticipant> logger)
        : this(quiescence, logger, DefaultBudget)
    {
    }

    /// <summary>Test seam: the same participant with an explicit budget.</summary>
    internal RoutingQuiescenceSiloParticipant(
        RoutingQuiescence quiescence,
        ILogger<RoutingQuiescenceSiloParticipant> logger,
        TimeSpan budget)
    {
        this.quiescence = quiescence;
        this.logger = logger;
        this.budget = budget;
    }

    /// <inheritdoc />
    public void Participate(ISiloLifecycle observer)
    {
        // Active ⇒ the LAST stage to start and the FIRST to stop (Orleans stops in descending
        // stage order). See the type remarks for why it must be this early.
        observer.Subscribe(nameof(RoutingQuiescenceSiloParticipant), ServiceLifecycleStage.Active, this);
        // #7968: the gauge OWNS the legs, so it disposes them — after the hold above and after every
        // grain has deactivated (each leg got its whole chance to land), and BEFORE IoPoolSiloTeardown
        // (ServiceLifecycleStage.First, which stops last) cancels the pools. A leg left for the pool's
        // cancel would be torn down with no terminal and named as an unowned leak.
        observer.Subscribe(nameof(RoutingLegRelease), ServiceLifecycleStage.First + 1,
            new RoutingLegRelease(quiescence, logger));
    }

    /// <summary>
    /// The owner's release of every routing leg still in flight, at the silo stage just before the
    /// pools drain (#7968). Synchronous: disposing a leg runs only its own bookkeeping.
    /// </summary>
    private sealed class RoutingLegRelease(RoutingQuiescence quiescence, ILogger logger) : ILifecycleObserver
    {
        public Task OnStart(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task OnStop(CancellationToken cancellationToken)
        {
            int released;
            try { released = quiescence.ReleaseOwnedLegs(); }
            catch (AggregateException ex)
            {
                // Every leg was attempted; the stop proceeds — the pool drain names anything left.
                logger.LogError(ex, "RoutingQuiescence: releasing the owned routing legs threw — every leg was "
                    + "attempted, and the silo stop proceeds to the pool drain");
                return Task.CompletedTask;
            }
            if (released > 0)
                logger.LogWarning(
                    "RoutingQuiescence: released {Released} routing leg(s) still in flight before the pools "
                    + "drain — they did not land during the hold or the grain deactivations; their owner "
                    + "disposed them so the pool's cancel finds none (#7968)", released);
            return Task.CompletedTask;
        }
    }

    Task ILifecycleObserver.OnStart(CancellationToken cancellationToken) => Task.CompletedTask;

    // 🚨 NOT `async`, and nothing here awaits — the composition is handed back as ONE Task at the
    // boundary Orleans demands, and the completion arrives on whichever thread the last leg
    // unwinds on. Same argument, same shape, as IoPoolSiloTeardown.OnStop.
    //
    // 🚨 Bridged with ReactiveCompletion.ObserveCompletion, never `.ToTask()`. The gauge signals
    // idle on its own event-loop thread; `.ToTask()` would resume Orleans' LifecycleSubject.OnStop
    // INLINE there, and every lower stage's synchronous prologue — membership, the catalog, the
    // pool drain — would then run on the one thread the gauge needs to count anything at all.
    // ObserveCompletion completes with RunContinuationsAsynchronously, so the silo stop continues
    // on the thread pool and the gauge's thread goes straight back to counting.
    Task ILifecycleObserver.OnStop(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            // A non-graceful stop: Orleans' own Active-stage stop returns immediately on this, and
            // so does the hold. Whatever is in flight is reported, not waited for.
            return quiescence.InFlightChanges
                .Take(1)
                .Do(inFlight =>
                {
                    if (inFlight != 0)
                        logger.LogWarning(
                            "RoutingQuiescence: the silo is stopping NON-gracefully with {InFlight} route "
                            + "leg(s) in flight — not holding; they will be abandoned by the pool drain.",
                            inFlight);
                })
                .Select(_ => Unit.Default)
                .ObserveCompletion(ReportLateFault);
        }

        var started = Stopwatch.GetTimestamp();
        return quiescence.InFlightChanges
            .Take(1)
            .SelectMany(inFlight =>
            {
                if (inFlight == 0)
                {
                    logger.LogInformation(
                        "RoutingQuiescence: no routing work in flight — the silo may deactivate its grains");
                    return Observable.Return(Unit.Default);
                }

                logger.LogInformation(
                    "RoutingQuiescence: holding the silo stop while {InFlight} route leg(s) land "
                    + "(budget {Budget}) — before membership announces ShuttingDown and before any "
                    + "grain deactivates, so each lands or is NACK'd over a live transport",
                    inFlight, budget);

                var landed = quiescence.WhenIdle
                    .Do(_ => logger.LogInformation(
                        "RoutingQuiescence: routing work landed after {Elapsed} ms — the silo may deactivate its grains",
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds))
                    .Timeout(budget)
                    // Expiry is DATA, not silence: read the residual off the gauge and name it. The
                    // silo proceeds — a stop that never releases is worse than one that releases
                    // loudly — and the leg that would not land is the defect to fix. Never widen
                    // the budget.
                    .Catch<Unit, TimeoutException>(_ => quiescence.InFlightChanges
                        .Take(1)
                        .Do(residual =>
                        {
                            // 🚨 Name the legs. This participant runs ONLY at silo stop, so an
                            // occurrence is not reproducible on demand — whatever this line does not
                            // say is lost until the next shutdown. #2833 is exactly that: one leg
                            // outlived the budget and the report could say nothing about which,
                            // leaving "high confidence on the class, low on the specific leg".
                            var (labels, notShown) = quiescence.InFlightSample();
                            logger.LogError(
                                "RoutingQuiescence: {Residual} route leg(s) did not land within {Budget} — "
                                + "the silo is proceeding to deactivate its grains over them. Each will now "
                                + "fail on its own bound against a stopping transport, and its NACK may be "
                                + "undeliverable. A leg that cannot land in {Budget} is stuck; find it, do "
                                + "not widen the budget. Stuck leg(s): {StuckLegs}{More}",
                                residual, budget, budget,
                                labels.Count == 0 ? "(none recorded)" : string.Join(" | ", labels),
                                notShown == 0 ? string.Empty : $" (+{notShown} more)");
                        })
                        .Select(_ => Unit.Default));

                // The host's own shutdown budget can expire mid-hold (HostOptions.ShutdownTimeout).
                // Orleans keeps stopping through stages on a cancelled token and so must this: a
                // registration on the token is the reactive bridge, and Amb takes whichever ends
                // the hold first.
                var hostGaveUp = Observable.Create<Unit>(observer =>
                        cancellationToken.Register(() => observer.OnNext(Unit.Default)))
                    .Take(1)
                    .SelectMany(_ => quiescence.InFlightChanges.Take(1))
                    .Do(residual =>
                    {
                        // Same reasoning as the budget-expiry arm: this is the other way the hold
                        // ends over live work, and it is just as unreproducible.
                        var (labels, notShown) = quiescence.InFlightSample();
                        logger.LogWarning(
                            "RoutingQuiescence: the host's shutdown budget expired with {Residual} route "
                            + "leg(s) still in flight after {Elapsed} ms — releasing the silo stop over "
                            + "them. Still in flight: {StuckLegs}{More}",
                            residual, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                            labels.Count == 0 ? "(none recorded)" : string.Join(" | ", labels),
                            notShown == 0 ? string.Empty : $" (+{notShown} more)");
                    })
                    .Select(_ => Unit.Default);

                return landed.Amb(hostGaveUp);
            })
            .FirstAsync()
            .ObserveCompletion(ReportLateFault);
    }

    // The gauge is a replayed Scan over a Subject — it cannot fault after emitting — so this arm
    // exists for the contract, not for a case anyone expects; if it ever fires, say so.
    private void ReportLateFault(Exception ex) =>
        logger.LogError(ex,
            "RoutingQuiescence: the routing gauge faulted AFTER the silo stop had stopped waiting on it");
}

/// <summary>DI wiring for <see cref="RoutingQuiescence"/> and its silo lifecycle participant.</summary>
public static class RoutingQuiescenceExtensions
{
    /// <summary>
    /// Registers the mesh-scoped <see cref="RoutingQuiescence"/> gauge and the silo lifecycle
    /// participant that holds the silo stop on it (issue #2638). Idempotent. On an Orleans CLIENT
    /// host the participant is registered but never enumerated — a client has no silo lifecycle —
    /// so the registration is inert there, exactly like <c>IoPoolSiloTeardown</c>'s.
    /// </summary>
    /// <param name="services">The service collection to add the gauge and participant to.</param>
    /// <returns>The same service collection for further chaining.</returns>
    public static IServiceCollection AddRoutingQuiescence(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(RoutingQuiescence)))
            return services;
        services.AddSingleton<RoutingQuiescence>();
        services.AddSingleton<RoutingQuiescenceSiloParticipant>();
        services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(sp =>
            sp.GetRequiredService<RoutingQuiescenceSiloParticipant>());
        return services;
    }
}
