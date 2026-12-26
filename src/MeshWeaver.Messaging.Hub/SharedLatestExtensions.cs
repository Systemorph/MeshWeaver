using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace MeshWeaver.Messaging;

/// <summary>
/// Shares one live subscription between readers that come and go: the first reader opens the source,
/// every reader gets the latest value at once, and the last one to leave releases the source. Use it
/// wherever <c>Replay(1).RefCount()</c> would stand and readers may leave while others arrive.
///
/// <para><b>The defect this replaces (MeshWeaver#10223).</b> <c>RefCount</c> decides under its lock that
/// the last reader has left, and releases the connection afterwards. A reader that arrives in between is
/// handed the connection that is closing. It gets the old value and then nothing more for as long as it
/// lives, with no error and no log line.</para>
///
/// <para><b>How.</b> Every opening of the source is an object of its own, with its own readers and its
/// own upstream. Whether a reader joins an opening or starts a new one is decided in the same step that
/// counts readers, so an opening that is being released can never be joined. 🚨 The lock covers that
/// count only. The source's subscribe and dispose, and every value, run outside it, so a slow source
/// holds up nobody but the reader that opened it.</para>
///
/// <para><b>What stays as with <c>Replay(1).RefCount()</c>.</b> A new opening starts with the last value
/// of the one before. A source that completed or failed is not asked again: later readers get its last
/// value and its end, so a cache that wants another attempt has to drop the shared stream. The upstream
/// belongs to its readers; each owns its subscription in the ordinary way.</para>
/// </summary>
public static class SharedLatestExtensions
{
    /// <summary>One subscription to <paramref name="source"/>, shared as the class describes.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="source">The source to share; subscribed when the first reader arrives.</param>
    public static IObservable<T> ShareLatest<T>(this IObservable<T> source)
    {
        var gate = new object();
        Opening<T>? current = null;
        return Observable.Create<T>(observer =>
        {
            Opening<T> opening;
            var opens = false;
            lock (gate)
            {
                if (current is null || current.Released)
                {
                    current = new Opening<T>(current);
                    opens = true;
                }
                opening = current;
                opening.Readers++;
            }

            var reader = opening.Values.Subscribe(observer);
            if (opens)
                opening.Open(source);

            return Disposable.Create(() =>
            {
                reader.Dispose();
                lock (gate)
                {
                    if (--opening.Readers > 0 || opening.Ended)
                        return;
                    opening.Released = true;
                }
                opening.Release();
            });
        });
    }

    /// <summary>One subscription to the source, from its first reader to its last.</summary>
    private sealed class Opening<T> : IObserver<T>
    {
        private readonly ReplaySubject<T> values = new(1);
        // Released while the source is still subscribing: the subscription is disposed on arrival.
        private readonly SingleAssignmentDisposable upstream = new();
        private volatile Latest? latest;
        private volatile bool ended;

        /// <summary>Starts with the last value of <paramref name="previous"/>; keeps nothing else of it.</summary>
        public Opening(Opening<T>? previous)
        {
            if (previous?.latest is not { } last)
                return;
            latest = last;
            values.OnNext(last.Value);
        }

        public IObservable<T> Values => values;

        /// <summary>The source completed or failed.</summary>
        public bool Ended => ended;

        /// <summary>How many readers it has. Guarded by the caller's lock.</summary>
        public int Readers { get; set; }

        /// <summary>The last reader left; nobody may join any more. Guarded by the caller's lock.</summary>
        public bool Released { get; set; }

        public void Open(IObservable<T> source) => upstream.Disposable = source.SubscribeSafe(this);

        public void Release() => upstream.Dispose();

        public void OnNext(T value)
        {
            latest = new Latest(value);
            values.OnNext(value);
        }

        public void OnError(Exception error)
        {
            ended = true;
            values.OnError(error);
        }

        public void OnCompleted()
        {
            ended = true;
            values.OnCompleted();
        }

        private sealed record Latest(T Value);
    }
}
