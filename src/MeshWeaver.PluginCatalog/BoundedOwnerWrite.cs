using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>The waits between the attempts of a <see cref="BoundedOwnerWrite"/>. A service only so a
/// test can shorten them; production registers none and uses <see cref="Default"/>.</summary>
/// <param name="Delays">One wait per retry, so <c>Delays.Count + 1</c> attempts in all.</param>
internal sealed record OwnerWriteBackoff(ImmutableList<TimeSpan> Delays)
{
    /// <summary>Five attempts over 23 seconds — inside <see cref="InstallRecordGate.AnswerBudget"/>, so a
    /// writer that waits for the owner's answer hears the last attempt's verdict, not a timeout.</summary>
    public static readonly OwnerWriteBackoff Default = new(
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)]);
}

/// <summary>
/// 🚨 A write an owner makes on its OWN node because of what the node holds, retried a bounded number of
/// times. The owner's watcher looks again only when the pending facts CHANGE, so a write that failed and
/// was only logged left them pending until somebody stated another one. Each attempt re-runs the update
/// against the node as it is then, so a retry that finds the work done changes nothing.
///
/// <para>After the last attempt <c>giveUp</c> writes the reason on the node, once; if that fails too the
/// reason is in the log only. A hub that is going away, or a node that is being deleted, ends it at
/// once: the next activation, if there is one, reads the facts anew.</para>
/// </summary>
internal static class BoundedOwnerWrite
{
    /// <summary>Cold; never faults. Disposing it ends the retries.</summary>
    /// <param name="hub">The owning hub.</param>
    /// <param name="write">The update — a cold <c>stream.Update(…)</c>, subscribed once per attempt.</param>
    /// <param name="giveUp">The update that states, on the node, why the write did not happen.</param>
    /// <param name="what">What the write does, for the log.</param>
    /// <param name="logger">Diagnostics.</param>
    public static IObservable<Unit> Run(IMessageHub hub, IObservable<MeshNode> write,
        Func<Exception, IObservable<MeshNode>> giveUp, string what, ILogger? logger)
    {
        var delays = (hub.ServiceProvider.GetService<OwnerWriteBackoff>() ?? OwnerWriteBackoff.Default).Delays;
        return Attempt(0);

        IObservable<Unit> Attempt(int failed) => write.Take(1).Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                if (hub.IsShuttingDown || ActivityControlPlaneExtensions.IsOwnHubDisposing(ex, hub.Address)
                    || ex is SubtreeDeletionInFlightException)
                {
                    logger?.LogDebug(ex, "[OwnerWrite] {What} on {Address}: the owner is going away — not retried", what, hub.Address);
                    return Observable.Empty<Unit>();
                }
                if (failed < delays.Count)
                {
                    logger?.LogWarning(ex, "[OwnerWrite] {What} on {Address} failed — attempt {Attempt} of {Attempts}, again in {Delay}",
                        what, hub.Address, failed + 1, delays.Count + 1, delays[failed]);
                    return Observable.Timer(delays[failed], FlowFree.Default).SelectMany(_ => Attempt(failed + 1));
                }
                logger?.LogError(ex, "[OwnerWrite] {What} on {Address} failed {Attempts} times — given up; the reason goes on the node",
                    what, hub.Address, delays.Count + 1);
                return giveUp(ex).Take(1).Select(_ => Unit.Default)
                    .Catch((Exception unwritten) =>
                    {
                        logger?.LogError(unwritten, "[OwnerWrite] {What} on {Address}: the reason could not be written on the node either",
                            what, hub.Address);
                        return Observable.Empty<Unit>();
                    });
            });
    }
}
