using System.Reactive.Disposables;
using System.Reactive.Linq;
using MeshWeaver.Messaging;

namespace MeshWeaver.Data;

/// <summary>
/// The one shape for a request handler whose answer OUTLIVES its turn — it is posted once a
/// read (an XML-doc file on the I/O edge, say) has completed.
/// </summary>
public static class AnswerOnceExtensions
{
    /// <summary>
    /// Answers <paramref name="request"/> from the first value of <paramref name="source"/>, with
    /// two guarantees the caller is owed (#7386, #8979):
    /// <list type="bullet">
    /// <item>ONE answer — a single CAS'd claim shared by the value, error, completion and disposal
    /// arms;</item>
    /// <item>an answer even when the hub is disposed while the read is still queued — an
    /// <see cref="ErrorType.ShuttingDown"/> failure, posted through this hub while it can still post
    /// and through its parent after that, so a recycle never leaves the caller waiting out its
    /// timeout.</item>
    /// </list>
    /// A source that completes without a value is answered with a failure, never with silence.
    /// </summary>
    /// <typeparam name="T">The element type of <paramref name="source"/>.</typeparam>
    /// <param name="hub">The answering hub.</param>
    /// <param name="request">The request to answer.</param>
    /// <param name="source">The (cold) read whose first value becomes the answer.</param>
    /// <param name="toResponse">Maps the value to the response message.</param>
    /// <param name="what">Names the request in a failure message (e.g. <c>GetLayoutAreasRequest</c>).</param>
    /// <returns><paramref name="request"/>, processed.</returns>
    public static IMessageDelivery AnswerOnce<T>(
        this IMessageHub hub,
        IMessageDelivery request,
        IObservable<T> source,
        Func<T, object> toResponse,
        string what)
    {
        var answered = 0;
        bool TryClaim() => Interlocked.CompareExchange(ref answered, 1, 0) == 0;

        // Captured on the handler's turn, while the scope is provably alive — the disposal arm runs
        // where re-resolving the parent can throw, and the parent post is then the only route left.
        var parentHub = hub.Configuration.ParentHub;
        var detach = new SingleAssignmentDisposable();

        var subscription = source
            .Take(1)
            // Runs after the observer's terminal arm has claimed the answer (or on dispose).
            .Finally(() =>
            {
                if (Volatile.Read(ref answered) != 0)
                    detach.Dispose();
            })
            .Subscribe(
                value =>
                {
                    if (TryClaim())
                        hub.Post(toResponse(value), o => o.ResponseFor(request));
                },
                ex =>
                {
                    if (TryClaim())
                        hub.Post(DeliveryFailure.FromException(request, ex), o => o.ResponseFor(request));
                },
                () =>
                {
                    if (TryClaim())
                        hub.Post(new DeliveryFailure(request, $"{what} at '{hub.Address}': the read completed without an answer."),
                            o => o.ResponseFor(request));
                });

        // The registration comes after Subscribe, and a hub disposed in between is still answered:
        // a hub already disposing disposes a late registrant on Add (MessageHub.RegisterForDisposalDetachable),
        // so the arm below runs at once and NACKs. Pinned by AnswerOnceTest.OwnerDisposedDuringSubscribe_AnswersShuttingDown.
        detach.Disposable = hub.RegisterForDisposalDetachable(Disposable.Create(() =>
        {
            subscription.Dispose();
            if (TryClaim())
                DataExtensions.NackShuttingDown(hub, parentHub, request,
                    $"{what} at '{hub.Address}': the owning hub was disposed while the answer was still "
                    + "being read — it is shutting down and never answered. Retry against the fresh activation.");
        }));
        return request.Processed();
    }
}
