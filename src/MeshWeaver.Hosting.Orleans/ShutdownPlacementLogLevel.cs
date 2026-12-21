using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Writes Orleans' own <c>Orleans.Messaging</c> "Failed to address message" record at
/// <see cref="LogLevel.Warning"/> instead of <see cref="LogLevel.Error"/> when it is a placement
/// CANCELLED by this host's shutdown (#9152).
///
/// <para><b>Why.</b> When a silo stops, Orleans cancels the placements still in flight, and for each
/// message it could therefore not address it logs <c>Orleans.Messaging[100071] Failed to address
/// message</c> at Error with an <see cref="OperationCanceledException"/> from
/// <c>PlacementWorker.GetOrPlaceActivationAsync</c>. The reading on #9152: 109 of 109 occurrences in
/// 24 h fell in the last two minutes of a pod that was shutting down, none in steady state. A
/// shutdown is pod lifecycle, not a delivery fault, so it is a Warning — the same rule as a render
/// failed by a host shutdown (#9861). <c>OrleansRoutingService</c> already stops ASKING for
/// placements once the host is stopping (the reason most 100071 records are gone); what remains is
/// Orleans' own traffic, whose level only the logger can change.</para>
///
/// <para><b>Narrow on purpose.</b> All four must hold: the category is <c>Orleans.Messaging</c>, the
/// event id is 100071, the exception chain carries an <see cref="OperationCanceledException"/>, and
/// <see cref="IHostApplicationLifetime.ApplicationStopping"/> has fired. Any other Orleans error, the
/// same error in steady state, and every non-Orleans record keep their level.</para>
///
/// <para>The lifetime is resolved LAZILY, on the first record that matches the other two conditions:
/// the application lifetime itself takes a logger, so resolving it while loggers are created would be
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
            return new ShutdownPlacementLoggerFactory(inner, owned, () => IsHostStopping(sp));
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

    /// <summary>True when <paramref name="exception"/> or any exception it wraps is a cancellation.</summary>
    internal static bool IsCancellation(Exception? exception) => exception switch
    {
        null => false,
        OperationCanceledException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsCancellation),
        _ => IsCancellation(exception.InnerException),
    };

    private sealed class Marker;
}

/// <summary>
/// The <see cref="ILoggerFactory"/> decorator <see cref="ShutdownPlacementLogLevel"/> installs. Every
/// record passes through unchanged except an <c>Orleans.Messaging</c> 100071 Error carrying a
/// cancellation while the host is stopping, which is written at Warning.
/// </summary>
/// <param name="inner">The factory the records go to.</param>
/// <param name="ownsInner">Whether disposing this factory disposes <paramref name="inner"/>.</param>
/// <param name="isHostStopping">Reads whether the host has begun stopping.</param>
internal sealed class ShutdownPlacementLoggerFactory(
    ILoggerFactory inner, bool ownsInner, Func<bool> isHostStopping) : ILoggerFactory
{
    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        var logger = inner.CreateLogger(categoryName);
        return categoryName == ShutdownPlacementLogLevel.MessagingCategory
            ? new Messaging(logger, isHostStopping)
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

    private sealed class Messaging(ILogger inner, Func<bool> isHostStopping) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var level = logLevel == LogLevel.Error
                        && eventId.Id == ShutdownPlacementLogLevel.FailedToAddressMessage
                        && ShutdownPlacementLogLevel.IsCancellation(exception)
                        && isHostStopping()
                ? LogLevel.Warning
                : logLevel;
            inner.Log(level, eventId, state, exception, formatter);
        }
    }
}
