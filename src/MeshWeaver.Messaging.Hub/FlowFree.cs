using System.Reactive.Concurrency;
using System.Reactive.Disposables;

namespace MeshWeaver.Messaging;

/// <summary>
/// Creates LONG-LIVED execution resources (timers, threads, event-loop schedulers, a periodic Rx
/// source) without the calling flow's <see cref="ExecutionContext"/>.
///
/// <para>🚨 <b>Why this exists.</b> <see cref="AccessService.Context"/> and
/// <see cref="AccessService.CircuitContext"/> are <c>AsyncLocal</c>s, so they travel with the
/// <see cref="ExecutionContext"/>. A <see cref="System.Threading.Timer"/>, a started
/// <see cref="Thread"/> and therefore an <see cref="EventLoopScheduler"/>'s thread CAPTURE the
/// context of the flow that created them and run every later callback under it. Created lazily
/// inside a user's request — a hub turn, a circuit event, the first call into a singleton — such a
/// resource runs FOREVER as that user, and a callback that posts with no identity of its own is
/// stamped with that user by the post pipeline (<c>Context ?? CircuitContext ?? standing</c>), on
/// behalf of whoever the callback is really serving. Rx's default schedulers sit on the same
/// timers, so <c>Observable.Interval</c> / <c>Timer</c> / <c>Throttle</c> / <c>Delay</c> on a
/// long-lived stream inherit the subscriber's flow the same way.</para>
///
/// <para><b>The rule.</b> Anything that outlives the request that created it is created here, and
/// a callback that must act as somebody names that identity explicitly
/// (<see cref="AccessService.ImpersonateAsSystem"/>, <c>ImpersonateAsHub</c>, a captured caller).
/// A per-request timer (a timeout, a retry delay inside that request's own chain) is the request's
/// and needs nothing: it serves the same caller. Pinned by
/// <c>ALongLivedTimerNeverActsAsTheUserWhoseFlowCreatedItTest</c>;
/// Doc/Architecture/AccessContextPropagation → "A long-lived timer inherits nothing".</para>
/// </summary>
public static class FlowFree
{
    /// <summary>
    /// Runs <paramref name="factory"/> with execution-context flow suppressed and returns its
    /// result: a timer, thread or task it starts captures NO ambient value of the caller. Flow is
    /// restored before returning; a caller that already suppressed it keeps it suppressed.
    /// </summary>
    public static T Create<T>(Func<T> factory)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return factory();
        using (ExecutionContext.SuppressFlow())
            return factory();
    }

    /// <summary>
    /// Runs <paramref name="action"/> with execution-context flow suppressed — see
    /// <see cref="Create{T}"/>.
    /// </summary>
    public static void Run(Action action)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            action();
            return;
        }
        using (ExecutionContext.SuppressFlow())
            action();
    }

    /// <summary>
    /// An <see cref="EventLoopScheduler"/> whose thread is started NOW, with no caller flow.
    ///
    /// <para>Rx starts the loop thread lazily, on the FIRST <c>Schedule</c>, and
    /// <see cref="Thread.Start()"/> captures the scheduling caller's context — so a scheduler held
    /// by a singleton ran every item for the rest of the process under the identity of whichever
    /// request first queued onto it. Starting the thread here, flow suppressed, fixes the thread's
    /// context once and empty.</para>
    /// </summary>
    public static EventLoopScheduler EventLoop(string? threadName = null)
    {
        var scheduler = new EventLoopScheduler(start => new Thread(start)
        {
            IsBackground = true,
            Name = threadName ?? "FlowFree.EventLoop",
        });
        Run(() => scheduler.Schedule(static () => { }));
        return scheduler;
    }

    /// <summary>
    /// Wraps <paramref name="inner"/> so every work item and every timer it schedules is created
    /// WITHOUT the scheduling caller's flow. Hand it to <c>Observable.Interval</c> /
    /// <c>Timer</c> / <c>Throttle</c> / <c>Delay</c> on a stream that outlives the request
    /// subscribing to it.
    /// </summary>
    public static IScheduler WithoutCallerFlow(this IScheduler inner) =>
        inner as FlowFreeScheduler ?? new FlowFreeScheduler(inner);

    /// <summary>The flow-free default scheduler: <see cref="DefaultScheduler.Instance"/>, wrapped.</summary>
    public static IScheduler Default { get; } = new FlowFreeScheduler(DefaultScheduler.Instance);

    private sealed class FlowFreeScheduler(IScheduler inner) : IScheduler
    {
        public DateTimeOffset Now => inner.Now;

        public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action)
            => Create(() => inner.Schedule(state, Wrap(action)));

        public IDisposable Schedule<TState>(TState state, TimeSpan dueTime,
            Func<IScheduler, TState, IDisposable> action)
            => Create(() => inner.Schedule(state, dueTime, Wrap(action)));

        public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime,
            Func<IScheduler, TState, IDisposable> action)
            => Create(() => inner.Schedule(state, dueTime, Wrap(action)));

        // A recursive schedule from inside the action goes through THIS wrapper again, never the
        // inner scheduler the callback is handed.
        private Func<IScheduler, TState, IDisposable> Wrap<TState>(Func<IScheduler, TState, IDisposable> action)
            => (_, s) => action(this, s) ?? Disposable.Empty;
    }
}
