using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>What a silo stop waits for before it disposes the write lanes a grain's hub flushes through (MeshWeaver#9543, #9684).</summary>
internal static class MessageHubGrainDisposal
{
    /// <summary>
    /// Emits once and completes when <paramref name="hub"/> has reported its disposal AND every reactive dispose action it fired has
    /// terminated (<see cref="MessageHub.DisposeActionsSettled"/>) — the final flush writes are those actions. A hub that is not a
    /// <see cref="MessageHub"/> has no such actions to wait for. Faults when <see cref="IMessageHub.DisposalCompleted"/> faults.
    /// </summary>
    /// <param name="hub">The hub being disposed.</param>
    public static IObservable<Unit> UntilFlushed(IMessageHub hub)
    {
        var disposed = hub.DisposalCompleted.Take(1).IgnoreElements();
        var flushed = hub is MessageHub concrete
            ? concrete.DisposeActionsSettled.Take(1).IgnoreElements()
            : Observable.Empty<Unit>();
        // Merge completes only once BOTH have completed.
        return disposed.MergeInline(flushed).Concat(Observable.Return(Unit.Default));
    }
}
