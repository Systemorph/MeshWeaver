using MeshWeaver.Messaging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// The ONE answer to "a step the platform runs once per start met a store fault: is it tried again,
/// and when?" — shared by the self-typed declaration repair and the dependency-edge writer. Both used
/// to give up on the first fault, so a database that was away for a few seconds left a row unhealed,
/// or a build without its edges, until the next start of the process (#8935, #9054).
///
/// <para>Only a fault the platform's own classifier calls transient
/// (<see cref="InfrastructureFault.IsTransient"/>: the store could not be reached, contention, the
/// network) is worth another attempt. Anything else — a missing relation, a refused value, a
/// defect — would only repeat, so it is reported at once, as before.</para>
/// </summary>
internal static class StartupStepRetry
{
    /// <summary>How many times a step is tried again after its first attempt. With
    /// <see cref="Gap"/> the last attempt starts about two minutes after the first fault; an outage
    /// that outlasts that is reported at Error, not hidden.</summary>
    internal const int MaxRetries = 5;

    /// <summary>The wait before retry number <paramref name="retry"/> (1-based); it grows with each.</summary>
    /// <param name="retry">The retry about to be made, counted from 1.</param>
    internal static TimeSpan Gap(int retry) => retry switch
    {
        <= 1 => TimeSpan.FromSeconds(2),
        2 => TimeSpan.FromSeconds(5),
        3 => TimeSpan.FromSeconds(15),
        4 => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromSeconds(60),
    };

    /// <summary>Whether <paramref name="fault"/> earns retry number <paramref name="retry"/>.</summary>
    /// <param name="fault">What the attempt before it met.</param>
    /// <param name="retry">The retry that would be made, counted from 1.</param>
    internal static bool IsWorthRetry(Exception fault, int retry) =>
        retry <= MaxRetries && InfrastructureFault.IsTransient(fault);
}
