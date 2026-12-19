using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting.Persistence.Http;

/// <summary>
/// A logger factory for a third-party client whose failures its CALLER reports: every record it writes at
/// <see cref="LogLevel.Error"/> or <see cref="LogLevel.Critical"/> is written at <see cref="LogLevel.Warning"/>
/// instead, with its category, template, arguments and exception unchanged. Lower levels pass through.
/// <para>Used by <see cref="McpRemoteMeshClient"/>: the MCP SDK logs its own failed handshake at Error, which
/// made an unreachable remote — an expected, retried condition — an Error signature per failing frame
/// (Plugins#7427, #7428, #7711).</para>
/// </summary>
/// <param name="inner">The factory the records go to. Not owned: disposing this wrapper does not dispose it.</param>
internal sealed class WarningCappedLoggerFactory(ILoggerFactory inner) : ILoggerFactory
{
    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new Capped(inner.CreateLogger(categoryName));

    /// <inheritdoc />
    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    /// <summary>Does nothing: the wrapped factory belongs to whoever created it.</summary>
    public void Dispose() { }

    internal static LogLevel Cap(LogLevel level) =>
        level is LogLevel.Error or LogLevel.Critical ? LogLevel.Warning : level;

    private sealed class Capped(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(Cap(logLevel));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => inner.Log(Cap(logLevel), eventId, state, exception, formatter);
    }
}
