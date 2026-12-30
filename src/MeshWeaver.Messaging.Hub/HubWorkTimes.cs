namespace MeshWeaver.Messaging;

/// <summary>
/// How long the hubs of one process held pool threads, and which message types held one for more than
/// <see cref="LongerThan"/> (MeshWeaver#5388). The process heartbeat prints it beside a ThreadPool pause.
///
/// <para><b>What is timed.</b> One drain of a hub's queue: the work item a hub puts on the pool, which runs
/// up to 64 short turns. A turn above the limit is counted under its message type; the rest of a drain that is
/// above the limit without them is counted as <see cref="Batch"/>. A turn whose handler goes on
/// asynchronously is timed until it gives the thread back. Drains on the disposal lane have threads of their
/// own and are not timed.</para>
///
/// <para><b>What it costs.</b> A turn below the limit costs one timestamp and a few writes to a slot only its
/// own drain writes: no allocation, no lock. Above the limit it takes the window's lock. Nothing here throws
/// into delivery. A process that does not register it pays one null check.</para>
///
/// <para>It names message types of platform assemblies only; every other type is <see cref="Other"/>. It
/// holds no address, no path and no user. Measurement only: it never delays, drops or reorders a turn.</para>
/// </summary>
/// <remarks>Public for the process heartbeat and its tests; applications never construct it.</remarks>
public sealed class HubWorkTimes
{
    /// <summary>The time from which work is named by its message type.</summary>
    public static readonly TimeSpan LongerThan = TimeSpan.FromMilliseconds(50);

    /// <summary>The kind of a drain that is long although none of its turns is.</summary>
    public const string Batch = "batch";

    /// <summary>The kind of a message whose type is not the platform's own, and of every kind past the table's bound.</summary>
    public const string Other = "other";

    /// <summary>The kinds one window keeps apart.</summary>
    public const int MaxKinds = 64;

    /// <summary>The drains timed at the same moment; one more is counted in <see cref="HubWorkReading.Untimed"/>.</summary>
    public const int MaxDrains = 512;

    private readonly TimeProvider clock;
    private readonly long longTicks;
    private readonly Drain[] drains;
    private Window window;
    private long untimed;

    /// <summary>Creates the table and opens the first window.</summary>
    /// <param name="clock">The clock.</param>
    public HubWorkTimes(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        this.clock = clock;
        longTicks = (long)(LongerThan.TotalSeconds * clock.TimestampFrequency);
        drains = new Drain[MaxDrains];
        for (var i = 0; i < drains.Length; i++)
            drains[i] = new Drain(this);
        window = new Window(clock.GetTimestamp(), 0, 0);
    }

    /// <summary>Opens a new window: <see cref="Read"/> answers for the time from here on.</summary>
    public void Restart()
    {
        var now = clock.GetTimestamp();
        Volatile.Write(ref window, new Window(now, HeldTicks(now), Interlocked.Read(ref untimed)));
    }

    /// <summary>What the hubs did in the window up to now, work that is still running included.</summary>
    /// <returns>The reading.</returns>
    public HubWorkReading Read()
    {
        var now = clock.GetTimestamp();
        var current = Volatile.Read(ref window);
        Dictionary<HubWorkKind, HubWorkTime> kinds;
        // A long turn ends under this lock, so it is seen either as running or in the table, never as both.
        lock (current)
        {
            kinds = new(current.Kinds);
            foreach (var drain in drains)
                drain.AddRunning(current, now, kinds);
        }

        return new HubWorkReading(
            Duration(Math.Max(0, HeldTicks(now) - current.HeldBefore)),
            [.. kinds.Select(entry => new HubWorkEntry(
                    entry.Key, entry.Value.Count, Duration(entry.Value.Ticks), Duration(entry.Value.Longest)))
                .OrderByDescending(entry => entry.Total)
                .ThenBy(entry => entry.Kind.Message, StringComparer.Ordinal)],
            Interlocked.Read(ref untimed) - current.UntimedBefore);
    }

    /// <summary>Starts timing one drain on the calling thread.</summary>
    /// <param name="onGrain">Whether the hub drains on a scheduler of its own (an Orleans activation) and not on the pool directly.</param>
    /// <returns>The drain, to be closed with <see cref="Drain.Leave"/>; null when <see cref="MaxDrains"/> are timed already.</returns>
    public Drain? Enter(bool onGrain)
    {
        var thread = Environment.CurrentManagedThreadId;
        for (var i = 0; i < drains.Length; i++)
        {
            var drain = drains[(thread + i) % drains.Length];
            if (!drain.TryTake())
                continue;
            drain.Begin(onGrain, thread, clock.GetTimestamp());
            return drain;
        }

        Interlocked.Increment(ref untimed);
        return null;
    }

    private long HeldTicks(long now)
    {
        var held = 0L;
        foreach (var drain in drains)
            held += drain.HeldTicks(now);
        return held;
    }

    private TimeSpan Duration(long ticks) => clock.GetElapsedTime(0, ticks);

    private static string NameOf(Type? message) =>
        message is not null
        && message.Assembly.GetName().Name?.StartsWith("MeshWeaver.", StringComparison.Ordinal) == true
        && !InMeshImpersonationGuard.IsInMeshAssembly(message.Assembly)
            ? message.Name
            : Other;

    private static void Add(Dictionary<HubWorkKind, HubWorkTime> kinds, HubWorkKind kind, long ticks)
    {
        if (!kinds.ContainsKey(kind) && kinds.Count >= MaxKinds)
            kind = kind with { Message = Other };
        var known = kinds.GetValueOrDefault(kind);
        kinds[kind] = new(known.Count + 1, known.Ticks + ticks, Math.Max(known.Longest, ticks));
    }

    internal readonly record struct HubWorkTime(int Count, long Ticks, long Longest);

    /// <summary>One window's start and its table; the table is read and written under a lock on the window.</summary>
    internal sealed class Window(long start, long heldBefore, long untimedBefore)
    {
        public long Start { get; } = start;
        public long HeldBefore { get; } = heldBefore;
        public long UntimedBefore { get; } = untimedBefore;
        public Dictionary<HubWorkKind, HubWorkTime> Kinds { get; } = [];
    }

    /// <summary>
    /// The timing of one running drain. The slots are allocated once and reused; between
    /// <see cref="Enter"/> and <see cref="Leave"/> only the drain that took the slot writes it.
    /// </summary>
    public sealed class Drain
    {
        private readonly HubWorkTimes owner;
        private int taken;
        // Odd while the fields below are being changed, so a reader on another thread can tell.
        private int version;
        private bool running;
        private bool onGrain;
        private int thread;
        private long started;
        private long turnStarted;
        private Type? message;
        private long held;
        // The long turns of this drain already in the table of `counted`; what is left of the drain is its batch.
        private long countedTicks;
        private Window? counted;

        internal Drain(HubWorkTimes owner) => this.owner = owner;

        /// <summary>Ends the turn before, if any, and starts the next.</summary>
        /// <param name="next">The type of its message, as far as it is known.</param>
        public void NextTurn(Type? next)
        {
            var now = owner.clock.GetTimestamp();
            if (now - turnStarted <= owner.longTicks)
                StartTurn(now, next);
            else
                EndLong(now, next, leave: false);
        }

        /// <summary>
        /// Corrects the message type of the running turn: a message from another process is unpacked only inside
        /// its turn. Ignored on any other thread, where the turn has gone on asynchronously.
        /// </summary>
        /// <param name="type">The unpacked type.</param>
        public void Name(Type type)
        {
            if (thread == Environment.CurrentManagedThreadId)
                Volatile.Write(ref message, type);
        }

        /// <summary>Ends the drain and gives the slot back.</summary>
        public void Leave()
        {
            var now = owner.clock.GetTimestamp();
            if (now - started <= owner.longTicks)
                Stop(now);
            else
                EndLong(now, null, leave: true);
            Volatile.Write(ref taken, 0);
        }

        internal bool TryTake() =>
            Volatile.Read(ref taken) == 0 && Interlocked.CompareExchange(ref taken, 1, 0) == 0;

        internal void Begin(bool grain, int threadId, long now)
        {
            Interlocked.Increment(ref version);
            onGrain = grain;
            thread = threadId;
            started = turnStarted = now;
            message = null;
            counted = null;
            countedTicks = 0;
            running = true;
            Interlocked.Increment(ref version);
        }

        /// <summary>What drains on this slot held since the process started, a running one up to <paramref name="now"/>.</summary>
        internal long HeldTicks(long now)
        {
            var wait = new SpinWait();
            while (true)
            {
                var before = Volatile.Read(ref version);
                var ticks = held + (running ? Math.Max(0, now - started) : 0);
                Interlocked.MemoryBarrier();
                if ((before & 1) == 0 && before == Volatile.Read(ref version))
                    return ticks;
                wait.SpinOnce();
            }
        }

        /// <summary>Adds the running turn and the running batch when they are long already. Under the window's lock.</summary>
        internal void AddRunning(Window current, long now, Dictionary<HubWorkKind, HubWorkTime> kinds)
        {
            var wait = new SpinWait();
            while (true)
            {
                var before = Volatile.Read(ref version);
                var (isRunning, grain, drainStart, turnStart, type) = (running, onGrain, started, turnStarted, message);
                var alreadyCounted = ReferenceEquals(counted, current) ? countedTicks : 0;
                Interlocked.MemoryBarrier();
                if ((before & 1) != 0 || before != Volatile.Read(ref version))
                {
                    wait.SpinOnce();
                    continue;
                }

                if (!isRunning)
                    return;
                var turn = now - Math.Max(turnStart, current.Start);
                if (turn > owner.longTicks)
                {
                    Add(kinds, new(NameOf(type), grain), turn);
                    alreadyCounted += turn;
                }

                var batch = now - Math.Max(drainStart, current.Start) - alreadyCounted;
                if (batch > owner.longTicks)
                    Add(kinds, new(Batch, grain), batch);
                return;
            }
        }

        private void StartTurn(long now, Type? next)
        {
            Interlocked.Increment(ref version);
            turnStarted = now;
            message = next;
            Interlocked.Increment(ref version);
        }

        private void Stop(long now)
        {
            Interlocked.Increment(ref version);
            held += now - started;
            running = false;
            // A type of a collectible assembly must not outlive its turn here.
            message = null;
            counted = null;
            Interlocked.Increment(ref version);
        }

        private void EndLong(long now, Type? next, bool leave)
        {
            var current = Volatile.Read(ref owner.window);
            lock (current)
            {
                try
                {
                    Count(current, now, leave);
                }
                catch
                {
                    // A turn that cannot be named is a missing number, never a failed delivery.
                }

                if (leave)
                    Stop(now);
                else
                    StartTurn(now, next);
            }
        }

        private void Count(Window current, long now, bool leave)
        {
            if (!ReferenceEquals(counted, current))
            {
                counted = current;
                countedTicks = 0;
            }

            var turn = now - Math.Max(turnStarted, current.Start);
            if (turn > owner.longTicks)
            {
                Add(current.Kinds, new(NameOf(message), onGrain), turn);
                countedTicks += turn;
            }

            var batch = now - Math.Max(started, current.Start) - countedTicks;
            if (leave && batch > owner.longTicks)
                Add(current.Kinds, new(Batch, onGrain), batch);
        }
    }
}

/// <summary>A kind of hub work.</summary>
/// <param name="Message">The message type's name, <see cref="HubWorkTimes.Batch"/> or <see cref="HubWorkTimes.Other"/>.</param>
/// <param name="OnGrain">Whether the hub drains on a scheduler of its own (an Orleans activation).</param>
public readonly record struct HubWorkKind(string Message, bool OnGrain);

/// <summary>The long work of one kind inside a window.</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Count">How many.</param>
/// <param name="Total">Their time inside the window.</param>
/// <param name="Longest">The longest one's time inside the window.</param>
public sealed record HubWorkEntry(HubWorkKind Kind, int Count, TimeSpan Total, TimeSpan Longest);

/// <summary>What the hubs did inside a window.</summary>
/// <param name="Held">How long all timed drains together held their threads.</param>
/// <param name="Long">The kinds of work above <see cref="HubWorkTimes.LongerThan"/>, most time first.</param>
/// <param name="Untimed">Drains that found no free slot and are in neither number.</param>
public sealed record HubWorkReading(TimeSpan Held, IReadOnlyList<HubWorkEntry> Long, long Untimed);
