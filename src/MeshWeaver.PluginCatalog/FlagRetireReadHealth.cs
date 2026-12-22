namespace MeshWeaver.PluginCatalog;

/// <summary>
/// How long this process has been unable to read the flag retirements in flight
/// (<see cref="DeclaredDisabledRetirement.RetiringInstalls"/>), so ONE missed read and a process that
/// updates nothing at all are not reported alike (#9466).
///
/// <para>The read fails closed: every unattended writer is held for that pass, and the next pass reads
/// again. Several instances each reported a single such miss at Error, and each became its own ticket,
/// while the hold had already ended. The hold itself is unchanged — only an outage that lasts
/// <see cref="EscalateAfter"/> is an Error.</para>
///
/// <para>Process-wide singleton, registered by <c>AddPluginCatalog</c>; lock-free, because the passes
/// that share it (the update watcher, the registry reconciler, the package repair) run
/// concurrently.</para>
/// </summary>
/// <param name="clock">The clock the outage is measured on.</param>
public sealed class FlagRetireReadHealth(TimeProvider clock)
{
    /// <summary>How long the reads may keep failing before a failure is reported at Error.</summary>
    public static readonly TimeSpan EscalateAfter = TimeSpan.FromMinutes(30);

    // UTC ticks of the first failure since the last read that answered; 0 while the reads answer.
    private long failingSince;

    /// <summary>A read answered: the outage, if there was one, is over.</summary>
    public void Answered() => Interlocked.Exchange(ref failingSince, 0);

    /// <summary>A read failed.</summary>
    /// <returns>How long the reads have been failing without one answering; zero for the first failure.</returns>
    public TimeSpan Failed()
    {
        var now = clock.GetUtcNow().UtcTicks;
        var since = Interlocked.CompareExchange(ref failingSince, now, 0);
        return since == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Max(0, now - since));
    }
}
