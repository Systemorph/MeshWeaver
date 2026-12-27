using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Logon;

/// <summary>
/// Gives the background refreshes of sign-ins their turn: one at a time per process, first come, first served.
///
/// <para>A refresh searches every partition. The storage layer admits only a few such searches at once and refuses
/// one that waited 10 s (MeshWeaver.Plugins#7326). A rolling update signs many people in again within seconds, so
/// their refreshes competed for those slots and were refused in a row. Taking turns here keeps at most ONE slot
/// busy with refreshes, whatever the size of the burst; the limit of the storage layer is unchanged.</para>
///
/// <para>🚨 A refresh that does not happen is always a Warning: no turn within <see cref="DefaultMaxWait"/>, a
/// refresh that failed, or a process that stopped with refreshes waiting. The lists stay as they are in each case.</para>
///
/// <para>Mesh-scoped singleton. It never blocks a thread: a waiting refresh is one that nobody has subscribed yet.</para>
/// </summary>
public sealed class SignInRefreshQueue : IDisposable
{
    /// <summary>How long a refresh may wait for its turn before it is given up, and said so.</summary>
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMinutes(10);

    /// <summary>How long one refresh may keep its turn. Its reads have bounds of their own; this one keeps a
    /// refresh that never ends from holding up everybody behind it.</summary>
    internal static readonly TimeSpan MaxTurn = TimeSpan.FromMinutes(5);

    private readonly object _lock = new();
    private readonly LinkedList<Waiting> _waiting = new();
    private readonly SerialDisposable _current = new();
    private readonly ILogger? _logger;
    private readonly IScheduler _scheduler;
    private readonly TimeSpan _maxWait;
    private bool _running;
    private bool _disposed;

    /// <summary>Creates the queue a mesh uses.</summary>
    /// <param name="logger">Where a refresh that did not happen is reported.</param>
    public SignInRefreshQueue(ILogger<SignInRefreshQueue>? logger = null) : this(logger, Scheduler.Default, DefaultMaxWait) { }

    internal SignInRefreshQueue(ILogger? logger, IScheduler scheduler, TimeSpan maxWait)
    {
        _logger = logger;
        _scheduler = scheduler;
        _maxWait = maxWait;
    }

    /// <summary>
    /// Queues <paramref name="refresh"/> and returns at once. A person whose refresh is already waiting is not
    /// queued again: the one waiting has read nothing yet, so it answers for both.
    /// </summary>
    /// <param name="user">Whose refresh it is.</param>
    /// <param name="refresh">The refresh; subscribed when its turn comes.</param>
    public void Enqueue(string user, Func<IObservable<Unit>> refresh)
    {
        var entry = new Waiting(user, refresh);
        lock (_lock)
        {
            if (_disposed || _waiting.Any(w => string.Equals(w.User, user, StringComparison.OrdinalIgnoreCase)))
                return;
            _waiting.AddLast(entry);
            // Under the lock, so the bound is in place before the entry can be taken from the line.
            entry.Bound.Disposable = _scheduler.Schedule(_maxWait, () => GiveUp(entry));
        }
        Next();
    }

    private void Next()
    {
        Waiting entry;
        lock (_lock)
        {
            if (_disposed || _running || _waiting.First is not { } first)
                return;
            _waiting.RemoveFirst();
            _running = true;
            entry = first.Value;
        }
        entry.Bound.Dispose();
        // Scheduled, never run in place: the caller is a sign-in, or the end of the refresh before.
        _scheduler.Schedule(() => Take(entry));
    }

    private void Take(Waiting entry)
    {
        // Held before it is subscribed: a refresh that ends at once starts the next one, whose hold must not be replaced.
        var run = new SingleAssignmentDisposable();
        _current.Disposable = run;
        run.Disposable = Observable.Defer(entry.Refresh)
            .IgnoreElements()
            .Timeout(MaxTurn, _scheduler)
            .Subscribe(
                _ => { },
                ex =>
                {
                    // The type only: the text of a refused or stalled query names the person it was asked for.
                    // The whole fault is on the Debug line.
                    _logger?.LogWarning(
                        "Sign-in refresh: the home page lists of {User} were not refreshed ({Fault}); the previous lists stay until the next sign-in",
                        entry.User, ex.GetType().Name);
                    _logger?.LogDebug(ex, "Sign-in refresh: the fault behind the warning for {User}", entry.User);
                    Done();
                },
                Done);
    }

    private void Done()
    {
        lock (_lock)
            _running = false;
        Next();
    }

    private void GiveUp(Waiting entry)
    {
        int left;
        lock (_lock)
        {
            if (!_waiting.Remove(entry))
                return;
            left = _waiting.Count;
        }
        _logger?.LogWarning(
            "Sign-in refresh: the home page lists of {User} were not refreshed — no turn within {MaxWait} min, {Waiting} still waiting; the previous lists stay until the next sign-in",
            entry.User, _maxWait.TotalMinutes, left);
    }

    /// <summary>Stops the refresh that is running and says how many never ran.</summary>
    public void Dispose()
    {
        Waiting[] left;
        bool running;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            running = _running;
            left = [.. _waiting];
            _waiting.Clear();
        }
        foreach (var entry in left)
            entry.Bound.Dispose();
        _current.Dispose();
        if (left.Length > 0 || running)
            _logger?.LogWarning(
                "Sign-in refresh: the process stopped with {Waiting} refresh(es) waiting and {Running} running; those home page lists stay as they were until the next sign-in",
                left.Length, running ? 1 : 0);
    }

    private sealed class Waiting(string user, Func<IObservable<Unit>> refresh)
    {
        public string User { get; } = user;
        public Func<IObservable<Unit>> Refresh { get; } = refresh;
        public SingleAssignmentDisposable Bound { get; } = new();
    }
}
