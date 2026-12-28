using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting.Persistence.Http;

/// <summary>
/// The logger factory <see cref="McpRemoteMeshClient"/> hands the MCP SDK for one connection. While the connect
/// handshake runs, a record the SDK writes at <see cref="LogLevel.Error"/> or <see cref="LogLevel.Critical"/> is
/// written at <see cref="LogLevel.Debug"/>: a failed connect is reported by the client itself, once, at Warning,
/// with the exception (Plugins#7427, #7428, #7711 — the SDK's own record made one unreachable remote an Error
/// signature per failing frame). Once <see cref="EndConnect"/> is called every record passes through unchanged,
/// so an Error the SDK logs later in the session stays an Error. A connect that FAILED never ends the phase:
/// there is no session, and a record the SDK writes late still belongs to the failure already reported.
/// </summary>
/// <param name="inner">The factory the records go to. Not owned: disposing this wrapper does not dispose it.</param>
internal sealed class ConnectPhaseLoggerFactory(ILoggerFactory inner) : ILoggerFactory
{
    private volatile bool connecting = true;

    /// <summary>Ends the connect phase: from now on every record keeps its level.</summary>
    public void EndConnect() => connecting = false;

    /// <summary>Runs one connect and ends the phase when, and only when, it succeeds.</summary>
    public async Task<T> EndAfter<T>(Func<Task<T>> connect)
    {
        var connected = await connect().ConfigureAwait(false);
        EndConnect();
        return connected;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new Phased(inner.CreateLogger(categoryName), this);

    /// <inheritdoc />
    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    /// <summary>Does nothing: the wrapped factory belongs to whoever created it.</summary>
    public void Dispose() { }

    private LogLevel Level(LogLevel level) =>
        connecting && level is LogLevel.Error or LogLevel.Critical ? LogLevel.Debug : level;

    private sealed class Phased(ILogger inner, ConnectPhaseLoggerFactory phase) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(phase.Level(logLevel));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => inner.Log(phase.Level(logLevel), eventId, state, exception, formatter);
    }
}
