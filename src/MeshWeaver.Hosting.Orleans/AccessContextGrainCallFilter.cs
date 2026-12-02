using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Incoming grain call filter: traces application grain calls at Debug and absorbs the shutdown
/// <see cref="NullReferenceException"/> of Orleans' own streaming grains.
///
/// <para>🚨 It reads NO identity. The caller's identity rides the delivery envelope
/// (<c>IMessageDelivery.AccessContext</c>); an Orleans <c>RequestContext</c> value belongs to the
/// calling flow and may be left over from an earlier call, so nothing in the mesh writes or trusts
/// one for identity (ARemoteGrainCallCarriesOnlyItsOwnIdentityTest).</para>
/// </summary>
public class AccessContextGrainCallFilter(ILogger<AccessContextGrainCallFilter> logger)
    : IIncomingGrainCallFilter
{
    /// <inheritdoc />
    public async Task Invoke(IIncomingGrainCallContext context)
    {
        try
        {
            // Skip Orleans system grains — they fire continuously (memorystreamqueue Dequeue,
            // sys.svc.stream.agent InvokeCallbackAsync) and would drown the application traces.
            if (logger.IsEnabled(LogLevel.Debug) && !IsSystemGrain(context))
                logger.LogDebug("GrainCallFilter: grain={Grain}, method={Method}",
                    context.TargetId, context.MethodName);

            await context.Invoke();
        }
        catch (NullReferenceException) when (context.MethodName is "Stop" or "Close")
        {
            // Orleans internal streaming grains (PersistentStreamPullingManager) can throw
            // NullReferenceException during shutdown. Swallow to prevent test/startup failures.
            logger.LogDebug("GrainCallFilter: swallowed NullReferenceException in {Method} on {Grain}",
                context.MethodName, context.TargetId);
        }
    }

    /// <summary>
    /// True for Orleans system grains that fire continuously — memory-stream pulling agents, queue grains, lifecycle
    /// grains. Filter skips logging these to keep Debug traces readable.
    /// </summary>
    private static bool IsSystemGrain(IIncomingGrainCallContext context)
    {
        var targetId = context.TargetId.ToString();
        return targetId.StartsWith("sys.", StringComparison.Ordinal)
            || targetId.StartsWith("memorystreamqueue/", StringComparison.Ordinal)
            || targetId.StartsWith("manifestsystemtarget/", StringComparison.Ordinal);
    }
}
