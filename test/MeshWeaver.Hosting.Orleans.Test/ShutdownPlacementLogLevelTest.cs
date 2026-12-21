using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Hosting;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Pins #9152: Orleans' <c>Orleans.Messaging</c> "Failed to address message" record, logged at Error
/// when a placement is CANCELLED, is written at Warning once the host is stopping — and only then.
/// Steady state, other exceptions and other categories keep their level. The last test resolves the
/// factory from a silo configured by <c>ConfigureMeshWeaverServer</c>, as production hosts do; before
/// #9152 it fails because the record arrives at Error.
/// </summary>
public class ShutdownPlacementLogLevelTest
{
    private static readonly Exception CancelledPlacement =
        new InvalidOperationException("wrapper", new OperationCanceledException());

    [Fact]
    public void CancelledPlacementWhileStopping_IsWarning()
    {
        var (factory, sink) = Create(stopping: true);
        Log(factory, ShutdownPlacementLogLevel.MessagingCategory, CancelledPlacement);
        Assert.Equal(LogLevel.Warning, Assert.Single(sink.Records).Level);
    }

    [Fact]
    public void CancelledPlacementInSteadyState_StaysError()
    {
        var (factory, sink) = Create(stopping: false);
        Log(factory, ShutdownPlacementLogLevel.MessagingCategory, CancelledPlacement);
        Assert.Equal(LogLevel.Error, Assert.Single(sink.Records).Level);
    }

    [Fact]
    public void OtherFaultWhileStopping_StaysError()
    {
        var (factory, sink) = Create(stopping: true);
        Log(factory, ShutdownPlacementLogLevel.MessagingCategory, new InvalidOperationException("no route"));
        Assert.Equal(LogLevel.Error, Assert.Single(sink.Records).Level);
    }

    [Fact]
    public void OtherMessagingEventWhileStopping_StaysError()
    {
        var (factory, sink) = Create(stopping: true);
        factory.CreateLogger(ShutdownPlacementLogLevel.MessagingCategory)
            .Log(LogLevel.Error, new EventId(100070), CancelledPlacement, "another messaging record");
        Assert.Equal(LogLevel.Error, Assert.Single(sink.Records).Level);
    }

    [Fact]
    public void OtherCategoryWhileStopping_StaysError()
    {
        var (factory, sink) = Create(stopping: true);
        Log(factory, "Orleans.Runtime.Catalog", CancelledPlacement);
        Assert.Equal(LogLevel.Error, Assert.Single(sink.Records).Level);
    }

    [Fact]
    public void CancellationInsideAggregate_IsRecognised()
    {
        Assert.True(ShutdownPlacementLogLevel.IsCancellation(
            new AggregateException(new InvalidOperationException(), new TaskCanceledException())));
        Assert.False(ShutdownPlacementLogLevel.IsCancellation(new InvalidOperationException()));
        Assert.False(ShutdownPlacementLogLevel.IsCancellation(null));
    }

    [Fact]
    public void MeshWeaverSilo_LogsCancelledPlacementAtWarningOnceStopping()
    {
        var sink = new Sink();
        var builder = global::Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(
            new HostApplicationBuilderSettings());
        builder.Logging.AddProvider(sink);
        builder.UseOrleans(silo => silo.ConfigureMeshWeaverServer());
        using var provider = builder.Services.BuildServiceProvider();

        var factory = provider.GetRequiredService<ILoggerFactory>();
        Log(factory, ShutdownPlacementLogLevel.MessagingCategory, CancelledPlacement);
        provider.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Log(factory, ShutdownPlacementLogLevel.MessagingCategory, CancelledPlacement);

        Assert.Equal([LogLevel.Error, LogLevel.Warning], sink.Records.Select(r => r.Level));
    }

    private static (ILoggerFactory Factory, Sink Sink) Create(bool stopping)
    {
        var sink = new Sink();
        var inner = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(sink));
        return (new ShutdownPlacementLoggerFactory(inner, ownsInner: true, () => stopping), sink);
    }

    private static void Log(ILoggerFactory factory, string category, Exception exception)
        => factory.CreateLogger(category).Log(LogLevel.Error, new EventId(ShutdownPlacementLogLevel.FailedToAddressMessage), exception,
            "Failed to address message {Message}", "m");

    private sealed record Record(string Category, LogLevel Level);

    private sealed class Sink : ILoggerProvider
    {
        private readonly List<Record> records = [];
        public IReadOnlyList<Record> Records
        {
            get { lock (records) return [.. records.Where(r => r.Category == ShutdownPlacementLogLevel.MessagingCategory
                                                              || r.Category == "Orleans.Runtime.Catalog")]; }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(Sink sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (sink.records) sink.records.Add(new Record(category, logLevel));
            }
        }
    }
}
