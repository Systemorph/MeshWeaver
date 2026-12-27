using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Messaging;

/// <summary>
/// Runs the rest of a delivery pipeline OFF the turn that received the delivery, and answers the
/// sender when that rest faults.
///
/// <para>A pipeline step that waits for a verdict (the access gate, the read validators) returns
/// <c>Forwarded</c> at once and invokes the next step when the verdict arrives. From then on no turn
/// observes the delivery: a fault in a later step reaches nobody but the step that invoked it. Logged
/// only, it left the sender without a handler, a refusal or a NACK, waiting out its whole request
/// budget.</para>
/// </summary>
public static class DetachedDeliveryExtensions
{
    /// <summary>
    /// Invokes <paramref name="next"/> for a delivery whose turn is already over. A fault, thrown or
    /// signalled, is answered through <see cref="AnswerPipelineFault"/>.
    /// </summary>
    /// <param name="next">The next pipeline step.</param>
    /// <param name="hub">The hub that accepted the delivery.</param>
    /// <param name="delivery">The delivery to run.</param>
    /// <param name="cancellationToken">The token the pipeline step was given.</param>
    /// <param name="logger">Where the fault is logged; optional.</param>
    public static void InvokeDetached(
        this AsyncDelivery next, IMessageHub hub, IMessageDelivery delivery,
        CancellationToken cancellationToken, ILogger? logger)
    {
        try
        {
            next.Invoke(delivery, cancellationToken).Subscribe(
                _ => { },
                ex => hub.AnswerPipelineFault(delivery, ex, logger));
        }
        catch (Exception ex)
        {
            hub.AnswerPipelineFault(delivery, ex, logger);
        }
    }

    /// <summary>
    /// Answers a delivery whose pipeline faulted, on its turn or after it. It is always a refusal, never a result:
    /// <list type="bullet">
    ///   <item><description>the hub is going away (<see cref="IsGoingAway"/>): the retryable
    ///     <see cref="ErrorType.ShuttingDown"/>, so the sender asks the next activation;</description></item>
    ///   <item><description>the hub is going away because its node was deleted:
    ///     <see cref="ErrorType.NotFound"/> with <see cref="DeliveryFailure.NodeAbsent"/>, because that
    ///     address does not come back;</description></item>
    ///   <item><description>anything else is a fault on a live hub: <see cref="ErrorType.Unknown"/>, as a
    ///     faulting handler is reported. "Ask again" would turn a defect into a retry loop.</description></item>
    /// </list>
    /// </summary>
    /// <param name="hub">The hub that accepted the delivery.</param>
    /// <param name="delivery">The delivery that is owed an answer.</param>
    /// <param name="fault">What went wrong.</param>
    /// <param name="logger">Where the fault is logged; optional.</param>
    public static void AnswerPipelineFault(
        this IMessageHub hub, IMessageDelivery delivery, Exception fault, ILogger? logger)
    {
        var messageType = delivery.Message.GetType().Name;
        DeliveryFailure answer;
        if (!hub.IsGoingAway(fault))
        {
            answer = new DeliveryFailure(delivery)
            {
                ErrorType = ErrorType.Unknown,
                Message = $"{messageType} could not be processed on '{hub.Address}': "
                          + $"{fault.GetType().Name}: {fault.Message}"
            };
        }
        else if (IsDeleted(hub))
        {
            answer = new DeliveryFailure(delivery)
            {
                ErrorType = ErrorType.NotFound,
                Message = DeletedAddressNack.Message(hub.Address.Path),
                NodeAbsent = true
            };
        }
        else
        {
            answer = new DeliveryFailure(delivery)
            {
                ErrorType = ErrorType.ShuttingDown,
                Message = ShutdownNack.RetryForTheAuthoritativeAnswer(
                    hub.Address,
                    $"RunLevel={hub.RunLevel}, {ShutdownNack.FormatActivationTag(hub)}",
                    $"{messageType} (id={delivery.Id}) was accepted but could not be finished "
                    + $"({fault.GetType().Name})")
            };
        }

        // Answer first: the sender must not lose its answer to a logger that throws during teardown.
        // Nobody waits on a DeliveryFailure or on lifecycle traffic; answering those feeds a storm.
        if (delivery.MayAnswer())
            hub.PostRefusal(delivery, answer, logger);
        if (answer.ErrorType == ErrorType.Unknown)
            logger?.LogError(fault,
                "{MessageType} (id={DeliveryId}) faulted in the delivery pipeline of {Hub}",
                messageType, delivery.Id, hub.Address);
        else
            logger?.LogDebug(fault,
                "{MessageType} (id={DeliveryId}) raced the teardown of {Hub}; answering {ErrorType}",
                messageType, delivery.Id, hub.Address, answer.ErrorType);
    }

    /// <summary>
    /// True when <paramref name="fault"/> is this hub going away: it is shutting down, the fault is a
    /// <see cref="HubDisposingException"/>, or the hub's own service scope is already closed. An
    /// <see cref="ObjectDisposedException"/> from anything else on a live hub is a real fault.
    /// </summary>
    /// <param name="hub">The hub that accepted the delivery.</param>
    /// <param name="fault">The fault to classify.</param>
    public static bool IsGoingAway(this IMessageHub hub, Exception fault)
        => hub.IsShuttingDown
           || HubDisposingException.IsHubDisposal(fault)
           || hub.IsTerminatedByScopeTeardown(fault);

    /// <summary>
    /// Posts <paramref name="refusal"/> as the answer to <paramref name="delivery"/> through the hub's
    /// own <c>Post</c>, whose teardown guard carries a correlated answer further by itself. Only when
    /// that post THROWS (the scope closed before the hub reached
    /// <see cref="MessageHubRunLevel.DisposeHostedHubs"/>, so the post pipeline still ran and could not
    /// resolve) is a live parent used instead. Never throws; a refusal nobody can carry is logged.
    /// </summary>
    /// <param name="hub">The hub that owes the answer.</param>
    /// <param name="delivery">The delivery being answered.</param>
    /// <param name="refusal">The refusal to post.</param>
    /// <param name="logger">Where a lost refusal is logged; optional.</param>
    public static void PostRefusal(
        this IMessageHub hub, IMessageDelivery delivery, DeliveryFailure refusal, ILogger? logger)
    {
        try
        {
            hub.Post(refusal, o => o.ResponseFor(delivery));
            return;
        }
        catch (Exception postError)
        {
            logger?.LogDebug(postError,
                "{Hub} could not post its own refusal of {MessageType} (id={DeliveryId}); trying its parent",
                hub.Address, delivery.Message.GetType().Name, delivery.Id);
        }

        var parent = hub.Configuration.ParentHub;
        if (parent is not null && parent.RunLevel < MessageHubRunLevel.DisposeHostedHubs)
        {
            try
            {
                parent.Post(refusal, o => o.ResponseFor(delivery));
                return;
            }
            catch (Exception parentError)
            {
                logger?.LogDebug(parentError,
                    "The parent {Parent} of {Hub} could not carry the refusal either",
                    parent.Address, hub.Address);
            }
        }

        logger?.LogWarning(
            "The refusal of {MessageType} (id={DeliveryId}) by {Hub} is DROPPED: neither the hub nor its "
            + "parent (parent={Parent} at {ParentRunLevel}) could carry it; the requester learns of it only "
            + "from its own budget",
            delivery.Message.GetType().Name, delivery.Id, hub.Address, parent?.Address, parent?.RunLevel);
    }

    /// <summary>
    /// Whether the hub's node carries a live delete tombstone. The tombstones are a mesh singleton, so
    /// the nearest ancestor whose scope is still open can answer for a hub whose own scope is closed.
    /// None registered, or none reachable, reads as "not deleted": the retryable answer.
    /// </summary>
    private static bool IsDeleted(IMessageHub hub)
    {
        for (var current = hub; current is not null; current = current.Configuration.ParentHub)
        {
            try
            {
                return current.ServiceProvider.GetService<IAddressTombstones>()?.IsDeleted(hub.Address.Path) ?? false;
            }
            catch (ObjectDisposedException)
            {
                // This scope is closed; the next ancestor's may still be open.
            }
        }
        return false;
    }
}
