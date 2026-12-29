using System.Reactive.Concurrency;
using System.Reactive.Disposables;

namespace MeshWeaver.Hosting.Monolith.TestBase;

/// <summary>
/// A virtual-time scheduler made safe to share with a running mesh: every upsert in the mesh
/// schedules its verdict bounds here, from whichever thread handles it, while the test thread
/// advances the clock — and a virtual-time scheduler's queue is not thread-safe on its own. Every
/// call is serialised on one monitor; nothing here awaits, and the actions run under it only post
/// (non-blocking), so it cannot park a hub. Register it as the mesh's <c>CreateVerdictClock</c> to
/// drive a production bound without shortening it and without waiting it out.
/// </summary>
public sealed class SerializedVirtualClock : IScheduler
{
    private readonly HistoricalScheduler inner = new();
    private readonly object gate = new();

    /// <inheritdoc />
    public DateTimeOffset Now
    {
        get { lock (gate) return inner.Now; }
    }

    /// <summary>Moves the clock forward and runs everything that became due.</summary>
    /// <param name="time">How far to move the clock.</param>
    public void AdvanceBy(TimeSpan time)
    {
        lock (gate)
            inner.AdvanceBy(time);
    }

    /// <inheritdoc />
    public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action)
    {
        lock (gate)
            return Guard(inner.Schedule(state, (_, s) => action(this, s)));
    }

    /// <inheritdoc />
    public IDisposable Schedule<TState>(TState state, TimeSpan dueTime,
        Func<IScheduler, TState, IDisposable> action)
    {
        lock (gate)
            return Guard(inner.Schedule(state, dueTime, (_, s) => action(this, s)));
    }

    /// <inheritdoc />
    public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime,
        Func<IScheduler, TState, IDisposable> action)
    {
        lock (gate)
            return Guard(inner.Schedule(state, dueTime, (_, s) => action(this, s)));
    }

    private IDisposable Guard(IDisposable scheduled)
        => Disposable.Create(() =>
        {
            lock (gate)
                scheduled.Dispose();
        });
}
