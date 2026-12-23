using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Writes Orleans' own <c>Orleans.Messaging</c> "Failed to address message" record at
/// <see cref="LogLevel.Warning"/> instead of <see cref="LogLevel.Error"/> when it says that THIS silo is
/// stopping and therefore places nothing any more (#9152).
///
/// <para><b>Why.</b> A silo that stops ends its placements and logs, for each message it could therefore
/// not address, <c>Orleans.Messaging[100071] Failed to address message</c> at Error. The reading on
/// #9152: 109 of 109 occurrences in 24 h fell in the last two minutes of a pod that was shutting down,
/// none in steady state. Nothing is lost silently: a request is answered with the same exception, which
/// the routers send again (<c>OrleansRoutingService.IsResendableDeliveryFailure</c>), and a sender whose
/// retries run out is told <c>ShuttingDown</c>. A shutdown is pod lifecycle, not a delivery fault, so it
/// is a Warning — the same rule as a render failed by a host shutdown (#9861).</para>
///
/// <para>🚨 <b>The record carries a <see cref="SiloUnavailableException"/>, never a cancellation.</b>
/// Orleans' placement service turns every cancellation its own stop causes into
/// <c>Silo '{address}' is shutting down.</c> The first version of this filter asked for an
/// <see cref="OperationCanceledException"/>, so it never matched a stop. What an
/// <see cref="OperationCanceledException"/> on this record does say is that the message EXPIRED before
/// it could be placed — a stall, which stays an Error whether or not the host is stopping.</para>
///
/// <para><b>Narrow on purpose.</b> All four must hold: the category is <c>Orleans.Messaging</c>, the
/// event id is 100071, the exception is exactly that refusal naming the LOCAL silo, and
/// <see cref="IHostApplicationLifetime.ApplicationStopping"/> has fired. Another silo's refusal, any
/// other Orleans error, the same error in steady state, and every non-Orleans record keep their level.
/// The wording is Orleans'; <c>APlacementRefusedByTheStoppingSiloTest</c> takes it from a real stop, so
/// an upgrade that changes it turns that test red instead of leaving this filter inert again.</para>
///
/// <para>The lifetime and the silo's address are resolved LAZILY, on the first record that matches the
/// other conditions: the application lifetime itself takes a logger, so resolving it while loggers are created would be
/// a dependency cycle.</para>
/// </summary>
internal static class ShutdownPlacementLogLevel
{
    /// <summary>The Orleans category that logs "Failed to address message".</summary>
    internal const string MessagingCategory = "Orleans.Messaging";

    /// <summary>Orleans' event id for "Failed to address message".</summary>
    internal const int FailedToAddressMessage = 100071;

    /// <summary>
    /// Decorates the container's <see cref="ILoggerFactory"/> with
    /// <see cref="ShutdownPlacementLoggerFactory"/>. Idempotent.
    /// </summary>
    internal static IServiceCollection AddShutdownPlacementLogLevel(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(Marker)))
            return services;
        services.AddSingleton<Marker>();
        services.AddLogging();

        var existing = services.Last(d => d.ServiceType == typeof(ILoggerFactory) && !d.IsKeyedService);
        services.Remove(existing);
        services.AddSingleton<ILoggerFactory>(sp =>
        {
            var (inner, owned) = existing switch
            {
                { ImplementationInstance: ILoggerFactory instance } => (instance, false),
                { ImplementationFactory: { } factory } => ((ILoggerFactory)factory(sp), true),
                { ImplementationType: { } type } => ((ILoggerFactory)ActivatorUtilities.CreateInstance(sp, type), true),
                _ => throw new InvalidOperationException(
                    "The ILoggerFactory registration names no instance, factory or type, so "
                    + "ShutdownPlacementLogLevel has nothing to decorate."),
            };
            return new ShutdownPlacementLoggerFactory(
                inner, owned, () => IsHostStopping(sp), () => LocalSilo(sp));
        });
        return services;
    }

    private static bool IsHostStopping(IServiceProvider services)
    {
        try
        {
            return services.GetService<IHostApplicationLifetime>()?.ApplicationStopping.IsCancellationRequested ?? false;
        }
        catch (ObjectDisposedException)
        {
            // The container is already being disposed: the host is past stopping.
            return true;
        }
    }

    // Null only when the container is already gone; the record then keeps its level.
    private static SiloAddress? LocalSilo(IServiceProvider services)
    {
        try
        {
            return services.GetService<ILocalSiloDetails>()?.SiloAddress;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="exception"/> is the placement service's refusal because
    /// <paramref name="localSilo"/> — this silo — is stopping.
    /// </summary>
    /// <param name="exception">The exception the record carries.</param>
    /// <param name="localSilo">This silo's address.</param>
    internal static bool IsRefusalByTheStoppingSilo(Exception? exception, SiloAddress? localSilo) =>
        exception is SiloUnavailableException
        && localSilo is not null
        && string.Equals(exception.Message, $"Silo '{localSilo}' is shutting down.", StringComparison.Ordinal);

    private sealed class Marker;
}

/// <summary>
/// The <see cref="ILoggerFactory"/> decorator <see cref="ShutdownPlacementLogLevel"/> installs. Every
/// record passes through unchanged except an <c>Orleans.Messaging</c> 100071 Error by which the stopping
/// silo refuses a placement, which is written at Warning.
/// </summary>
/// <param name="inner">The factory the records go to.</param>
/// <param name="ownsInner">Whether disposing this factory disposes <paramref name="inner"/>.</param>
/// <param name="isHostStopping">Reads whether the host has begun stopping.</param>
/// <param name="localSilo">Reads this silo's address.</param>
internal sealed class ShutdownPlacementLoggerFactory(
    ILoggerFactory inner, bool ownsInner, Func<bool> isHostStopping, Func<SiloAddress?> localSilo) : ILoggerFactory
{
    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        var logger = inner.CreateLogger(categoryName);
        return categoryName == ShutdownPlacementLogLevel.MessagingCategory
            ? new Messaging(logger, isHostStopping, localSilo)
            : logger;
    }

    /// <inheritdoc />
    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    /// <inheritdoc />
    public void Dispose()
    {
        if (ownsInner)
            inner.Dispose();
    }

    private sealed class Messaging(ILogger inner, Func<bool> isHostStopping, Func<SiloAddress?> localSilo) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var level = logLevel == LogLevel.Error
                        && eventId.Id == ShutdownPlacementLogLevel.FailedToAddressMessage
                        && exception is SiloUnavailableException
                        && isHostStopping()
                        && ShutdownPlacementLogLevel.IsRefusalByTheStoppingSilo(exception, localSilo())
                ? LogLevel.Warning
                : logLevel;
            inner.Log(level, eventId, state, exception, formatter);
        }
    }
}
