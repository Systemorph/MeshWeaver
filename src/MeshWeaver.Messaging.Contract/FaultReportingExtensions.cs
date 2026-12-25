using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Messaging;

/// <summary>Reporting a fault from a place that still owes something after the report.</summary>
public static class FaultReportingExtensions
{
    /// <summary>
    /// The same logger, except that writing to it never throws. Use it where work stands behind the log call that a
    /// throw would lose: the other subscribers of a stream, a re-open, an answer to a caller (MeshWeaver#10149).
    /// <para>
    /// <c>ILogger.Log</c> does throw: a provider can fail, and so can the text of the exception being logged. The
    /// factory's logger writes to every provider before it throws, so the record is lost only where writing it failed.
    /// Resolving a logger from a container that is gone throws before there is a logger; that stays the caller's.
    /// </para>
    /// </summary>
    /// <param name="logger">The logger to write to; null stays null.</param>
    [return: NotNullIfNotNull(nameof(logger))]
    public static ILogger? NeverThrowing(this ILogger? logger) =>
        logger is null or Guarded ? logger : new Guarded(logger);

    private sealed class Guarded(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            try { return inner.BeginScope(state); }
            catch (Exception) { return null; }
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            try { return inner.IsEnabled(logLevel); }
            catch (Exception) { return false; }
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            try
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
            catch (Exception)
            {
                // Only the failure to WRITE is dropped, never the fault being reported: that one still goes to
                // whoever is owed it. There is no safer place left to tell this one.
            }
        }
    }
}
