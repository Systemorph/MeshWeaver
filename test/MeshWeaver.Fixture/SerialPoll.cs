using System;
using System.Reactive.Concurrency;
using System.Reactive.Linq;

namespace MeshWeaver.Fixture;

/// <summary>
/// Re-reads a source that has no stream to subscribe to (a request/response read, a query snapshot),
/// one read at a time.
///
/// <para>🚨 Use this instead of <c>Observable.Interval(pause).StartWith(0L).SelectMany(_ =&gt; read())</c>.
/// That shape starts a read on every tick, whether or not the last one has finished. When a read ends in
/// an operator that locks while it is torn down (<c>Zip</c>, <c>CombineLatest</c>), two overlapping reads
/// can deadlock: the first match holds the <c>SelectMany</c> gate while its teardown waits for the gate
/// of the other read, whose thread waits for the <c>SelectMany</c> gate. The test then hangs until its
/// per-test bound and names nothing (MeshWeaver.Plugins#7119, measured on a loaded CI runner).</para>
///
/// <para>The caller's assertion owns the condition and the deadline:</para>
/// <code>
/// var match = await SerialPoll.Every(50.Milliseconds(), () =&gt; ReadNode(path))
///     .Should().Within(10.Seconds()).Match(n =&gt; n?.Name == "Updated");
/// </code>
/// </summary>
public static class SerialPoll
{
    /// <summary>
    /// Runs <paramref name="read"/>, waits <paramref name="pause"/> after it COMPLETED, and repeats, for as
    /// long as someone is subscribed. Emits everything every read emits.
    /// </summary>
    /// <typeparam name="T">What a read answers.</typeparam>
    /// <param name="pause">The time between the end of one read and the start of the next.</param>
    /// <param name="read">Starts one read. It must complete: a live stream never does, and is awaited directly.</param>
    /// <param name="scheduler">Times the pause; the default scheduler when omitted.</param>
    /// <returns>The answers, in order. A read that fails ends the poll with its error.</returns>
    public static IObservable<T> Every<T>(TimeSpan pause, Func<IObservable<T>> read, IScheduler? scheduler = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        // The pause sits in the re-subscribe itself, so a read that completes at once cannot turn this into a busy loop.
        return Observable.Defer(read)
            .RepeatWhen(completed => completed.Delay(pause, scheduler ?? DefaultScheduler.Instance));
    }
}
