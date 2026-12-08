using System.Collections.Immutable;
using System.Diagnostics;
using System.Reactive.Disposables;
using System.Reflection;

namespace MeshWeaver.Messaging;

/// <summary>
/// A disposable that can say which of its parts is disposing right now. A disposal-stall verdict reads
/// it so that it can name the blocking part, not only the container.
/// </summary>
public interface IReportsRunningDisposal
{
    /// <summary>
    /// Describes the entry whose <c>Dispose</c> is running at this instant, including the entry it is
    /// itself disposing when it reports too, or <c>null</c> between entries and outside disposal.
    /// Safe to call from any thread.
    /// </summary>
    /// <returns>A one-line description, or <c>null</c>.</returns>
    string? DescribeRunningEntry();
}

/// <summary>
/// A <see cref="CompositeDisposable"/> with the same contract that also records which entry it is
/// disposing, so a 7314 verdict names that ENTRY instead of the container's type.
///
/// <para>🚨 <b>Why (triage finding fb-5fda895c, after #6888).</b> A synchronization stream registers
/// its whole lifetime on its <c>sync/{id}</c> hub as ONE composite. Production's 7314 lines then read
/// <c>DisposingRegistrant(System.Reactive.Disposables.CompositeDisposable, 16003ms)</c> on eleven hubs
/// at once and named nothing a reader could open. The verdict now appends
/// <c>→ entry 2/9: &lt;type&gt;(&lt;DeclaringType&gt;.&lt;Method&gt;), 16001ms</c>, recursing into a nested
/// tracked composite.</para>
///
/// <para>🚨 <b>The contract is Rx's, on purpose, because callers depend on it.</b>
/// <see cref="IsDisposed"/> turns true BEFORE any entry is disposed. <c>OwnedConnectionExtensions</c>
/// reads that inside an entry's own <c>Dispose</c> to tell an owner release from a terminated chain.
/// <see cref="Add"/> on a disposed composite disposes the item on the spot. <see cref="Remove"/>
/// disposes what it removes and returns <c>false</c> on a disposed composite. Entries are disposed in
/// the order they were added, each exactly once. Walking a composite entry by entry from outside with
/// <c>Remove</c> was tried first and broke the first rule
/// (<c>InFlightCollectionReleasedWithItsHubTest</c>).</para>
///
/// <para>One difference: an entry that throws does not end the walk. Every entry still runs, and the
/// first exception (an <see cref="AggregateException"/> for several) is rethrown afterwards, so a
/// caller that logs a fault still sees it. Rx's own walk ended on the first throw and silently skipped
/// every entry after it.</para>
///
/// <para>State is one immutable record swapped by compare-and-exchange, so no lock is involved.</para>
/// </summary>
public sealed class TrackedCompositeDisposable : ICancelable, IReportsRunningDisposal
{
    private sealed record State(ImmutableList<IDisposable> Items, bool Disposed);

    /// <summary>The entry being disposed, captured before it ran.</summary>
    /// <param name="Index">1-based position in the composite, which is the order it was added in.</param>
    /// <param name="Count">How many entries the walk disposes.</param>
    /// <param name="Name">The entry's description, read before it ran (see <see cref="Describe"/>).</param>
    /// <param name="Item">The entry, for a nested report.</param>
    /// <param name="StartedAt">A <see cref="Stopwatch.GetTimestamp"/> reading.</param>
    private sealed record RunningEntry(int Index, int Count, string Name, IDisposable Item, long StartedAt);

    private State state = new(ImmutableList<IDisposable>.Empty, false);
    private volatile RunningEntry? running;

    /// <summary>Creates an empty composite.</summary>
    public TrackedCompositeDisposable() { }

    /// <summary>Creates a composite holding <paramref name="items"/>, in that order.</summary>
    /// <param name="items">The initial entries.</param>
    public TrackedCompositeDisposable(params IDisposable[] items)
    {
        ArgumentNullException.ThrowIfNull(items);
        state = new State(ImmutableList.CreateRange(items), false);
    }

    /// <summary>True once <see cref="Dispose"/> has begun, before any entry is disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref state).Disposed;

    /// <summary>The number of entries held; 0 once disposal has begun.</summary>
    public int Count => Volatile.Read(ref state).Items.Count;

    /// <summary>Adds <paramref name="item"/>, or disposes it at once when this composite is disposed.</summary>
    /// <param name="item">The entry to add.</param>
    public void Add(IDisposable item)
    {
        ArgumentNullException.ThrowIfNull(item);
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (current.Disposed)
            {
                item.Dispose();
                return;
            }
            if (ReferenceEquals(Interlocked.CompareExchange(ref state,
                    current with { Items = current.Items.Add(item) }, current), current))
                return;
        }
    }

    /// <summary>Removes the first occurrence of <paramref name="item"/> and disposes it.</summary>
    /// <param name="item">The entry to remove.</param>
    /// <returns><c>false</c> when the entry is not held or the composite is disposed; nothing is disposed then.</returns>
    public bool Remove(IDisposable item)
    {
        ArgumentNullException.ThrowIfNull(item);
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (current.Disposed)
                return false;
            var index = current.Items.IndexOf(item);
            if (index < 0)
                return false;
            if (!ReferenceEquals(Interlocked.CompareExchange(ref state,
                    current with { Items = current.Items.RemoveAt(index) }, current), current))
                continue;
            item.Dispose();
            return true;
        }
    }

    /// <summary>
    /// Marks the composite disposed, then disposes every entry in order, recording the running one.
    /// Idempotent.
    /// </summary>
    public void Dispose()
    {
        State current;
        do
        {
            current = Volatile.Read(ref state);
            if (current.Disposed)
                return;
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref state,
                     new State(ImmutableList<IDisposable>.Empty, true), current), current));

        var items = current.Items;
        var faults = ImmutableList<Exception>.Empty;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            running = new RunningEntry(i + 1, items.Count, Describe(item), item, Stopwatch.GetTimestamp());
            try
            {
                item.Dispose();
            }
            catch (Exception e)
            {
                faults = faults.Add(e);
            }
        }
        running = null;
        if (faults.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(faults[0]);
        if (faults.Count > 1)
            throw new AggregateException(faults);
    }

    /// <inheritdoc />
    public string? DescribeRunningEntry()
    {
        var entry = running;
        if (entry is null)
            return null;
        var line = $"entry {entry.Index}/{entry.Count}: {entry.Name}, "
                   + $"{(long)Stopwatch.GetElapsedTime(entry.StartedAt).TotalMilliseconds}ms";
        return entry.Item is IReportsRunningDisposal nested && nested.DescribeRunningEntry() is { } inner
            ? $"{line} → {inner}"
            : line;
    }

    /// <summary>
    /// Names an entry: a reporting container by its type, and any other disposable by its type plus the
    /// FIRST delegate-typed field it holds. <c>Disposable.Create(action)</c> and
    /// <c>MeshWeaver.Utils.AnonymousDisposable</c> keep their action in a field, and the action's
    /// declaring type and method are what a reader can open. It is a heuristic: exact for those
    /// single-action disposables, while a type holding several delegates may be named by one that is
    /// not its cleanup, so read the type beside it. Read BEFORE the entry runs, because Rx's anonymous
    /// disposable clears its action as it runs it.
    /// </summary>
    /// <param name="entry">The entry to describe.</param>
    /// <returns>A one-line description; never null.</returns>
    internal static string Describe(IDisposable entry)
    {
        var type = entry.GetType();
        var typeName = type.FullName ?? type.Name;
        try
        {
            for (var t = type; t is not null && t != typeof(object); t = t.BaseType)
                foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic
                                                  | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (typeof(Delegate).IsAssignableFrom(field.FieldType)
                        && field.GetValue(entry) is Delegate action)
                        return $"{typeName}({action.Method.DeclaringType?.FullName ?? "?"}.{action.Method.Name})";
            return typeName;
        }
        catch (Exception e)
        {
            return $"{typeName} (description failed: {e.GetType().Name})";
        }
    }
}
