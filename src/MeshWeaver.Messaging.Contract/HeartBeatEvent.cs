namespace MeshWeaver.Messaging;

/// <summary>
/// Published by executing hubs (e.g., _Exec during AI streaming) to their parent hub
/// to signal that the grain should stay alive during long-running operations.
/// Handled by every mesh node hub — calls GrainKeepAliveCallback if registered.
/// <para>Marked <see cref="CanBeIgnoredAttribute"/> so hubs without a handler
/// (test clients, host hubs, monolith infrastructure) don't generate a
/// DeliveryFailure response — the heartbeat is fire-and-forget liveness
/// signal; the receiver's lack of handler is fine.</para>
/// </summary>
[SystemMessage]
[CanBeIgnored]
public record HeartBeatEvent
{
    /// <summary>
    /// The sync stream the sender holds on the target, when the heartbeat is a sync-stream
    /// keep-alive whose subscription the target has ACKNOWLEDGED; <c>null</c> for every other
    /// heartbeat. A target that serves no such stream for the sender (a fresh activation after a
    /// hand-off or recycle) answers with a stream-ended announcement so the sender re-subscribes
    /// instead of holding a read that receives nothing (#6047).
    /// </summary>
    public string? StreamId { get; init; }
}

/// <summary>
/// Registered on the hub configuration by the Orleans grain during activation.
/// Provides a bridge from the hub's HeartBeatEvent handler to the grain's DelayDeactivation.
/// In monolith mode, no callback is set — HeartBeatEvent is a no-op.
/// </summary>
public record GrainKeepAliveCallback(Action KeepAlive);

/// <summary>
/// Callback registered by Orleans grain to support long-running operations.
/// The hub calls BeginOperation before starting an async operation (AI streaming, etc.).
/// The returned IDisposable stops the keep-alive when disposed.
/// In monolith mode, no callback is set — returns a no-op disposable.
/// </summary>
public record GrainLongRunningOperationCallback(Func<IDisposable> BeginOperation);

/// <summary>
/// 🚨 <b>A long-running operation that DECLARES its own bound (#9159).</b> Registered by the Orleans
/// grain beside <see cref="GrainLongRunningOperationCallback"/>; <c>BeginBoundedAsyncOperation</c>
/// calls it with the longest the operation can legitimately run. The grain's keep-alive cap
/// (<c>MaxLongRunningOperationDuration</c>, 30 minutes, #147) exists to tear down a HUNG operation
/// with no bound of its own — an AI stream with no timeout. Applied to a control-plane wait that is
/// bounded by design (a roll's post-run verify waits up to the deployment's rollout budget, three
/// hours for one instance), it tore the activation down every ~31 minutes and a replacement re-adopted
/// the wait. A declared bound lets the run of operations it belongs to last that long, and no longer:
/// the grain still deactivates a run that outlives every bound it was given, and clamps a declared
/// bound to its own ceiling. A separate record, never a new parameter on the existing one — that would
/// replace its constructor and break every module compiled against it.
/// </summary>
/// <param name="BeginOperation">Starts one hold whose run may last up to the given bound; dispose to end it.</param>
public record GrainBoundedOperationCallback(Func<TimeSpan, IDisposable> BeginOperation);

/// <summary>
/// Registered on the hub configuration by the Orleans grain during activation. Every server-side
/// stream a hub of that activation serves to a subscriber holds one lease, taken when the stream is
/// registered and released when it is disposed, so the grain knows the moment its LAST subscriber
/// has gone (issue #6623).
/// <para>The grain uses that moment for an activation that has served nobody but the platform —
/// a boot sweep's System read, an install pass, a seal-arrival pass: with its last subscriber gone
/// nothing is left for it to do, so it asks Orleans to deactivate it instead of staying resident
/// until idle collection. An activation a person has used is not affected.</para>
/// <para>In monolith mode no callback is set and no lease is taken.</para>
/// </summary>
/// <param name="Acquire">Takes one subscriber lease; disposing the result releases it once. The
/// argument says whether the subscribe carried a PERSON's identity, which keeps the activation on
/// ordinary idle collection for the rest of its life.</param>
public record GrainSubscriberLeases(Func<bool, IDisposable> Acquire);

/// <summary>
/// Registered on the hub configuration by the Orleans grain during activation
/// (alongside <see cref="GrainKeepAliveCallback"/>). Requests IMMEDIATE grain
/// deactivation (<c>Grain.DeactivateOnIdle</c>) as an OUT-OF-BAND escape hatch that
/// does NOT ride the hub's message queue.
/// <para>WHY: the hosted hub's action block runs on the grain's
/// ActivationTaskScheduler. When a round wedges that scheduler (issue #147: an LLM
/// streaming continuation that never resumed occupied the single scheduler slot,
/// queueing 1376 messages), every rescue that is itself a hub message — including the
/// stuck-round watchdog's force-Idle <c>stream.Update</c> — joins the blocked backlog
/// and can never be processed. Invoking this callback deactivates the grain WITHOUT
/// going through the blocked action block; deactivation disposes the hub, which fires
/// the round's <c>executionCts.Cancel()</c> via <c>RegisterForDisposal</c>, tearing
/// down the stuck call. The next access re-activates the grain fresh.</para>
/// <para>In monolith mode, no callback is set — there is no grain scheduler to wedge,
/// so callers treat the absence as a no-op (see
/// <c>MessageHubExtensions.RequestGrainDeactivation</c>).</para>
/// </summary>
public record GrainDeactivateCallback(Action Invoke);
