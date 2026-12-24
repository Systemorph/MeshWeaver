using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Pins #9152: Orleans' <c>Orleans.Messaging</c> "Failed to address message" record is written at Warning
/// when it says that THIS silo is stopping, once the host is stopping — and only then. Steady state,
/// another silo, an expired message, other exceptions and other categories keep their level. The refusal
/// itself is taken from a real stop by <see cref="APlacementRefusedByTheStoppingSiloTest"/>; these cases
/// pin the edges of the filter.
/// </summary>
public class ShutdownPlacementLogLevelTest
{
    private static readonly SiloAddress Local = SiloAddress.New(System.Net.IPAddress.Loopback, 11111, 7);
    private static readonly SiloAddress Other = SiloAddress.New(System.Net.IPAddress.Loopback, 11112, 7);

    private static Exception RefusalBy(SiloAddress silo) =>
        new SiloUnavailableException($"Silo '{silo}' is shutting down.");

    private static LogLevel LevelOf(
        Exception exception, bool stopping = true, SiloAddress? local = null,
        string category = ShutdownPlacementLogLevel.MessagingCategory,
        int eventId = ShutdownPlacementLogLevel.FailedToAddressMessage)
    {
        var sink = new Sink();
        using var factory = new ShutdownPlacementLoggerFactory(
            LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(sink)),
            ownsInner: true, () => stopping, () => local ?? Local);
        Log(factory, category, exception, eventId);
        return Assert.Single(sink.Records).Level;
    }

    [Fact]
    public void TheStoppingSilosOwnRefusal_IsWarning() =>
        Assert.Equal(LogLevel.Warning, LevelOf(RefusalBy(Local)));

    [Fact]
    public void TheSameRefusalInSteadyState_StaysError() =>
        Assert.Equal(LogLevel.Error, LevelOf(RefusalBy(Local), stopping: false));

    [Fact]
    public void AnotherSilosRefusal_StaysError() =>
        Assert.Equal(LogLevel.Error, LevelOf(RefusalBy(Other)));

    [Fact]
    public void AnUnavailableSiloForAnotherReason_StaysError() =>
        Assert.Equal(LogLevel.Error, LevelOf(new SiloUnavailableException("no compatible silo")));

    /// <summary>
    /// 🚨 Orleans' only cancellation on this record: the message outlived its time to live. A stall is a
    /// defect during a stop too, and the filter's first version would have lowered it.
    /// </summary>
    [Fact]
    public void AnExpiredMessageWhileStopping_StaysError() =>
        Assert.Equal(LogLevel.Error, LevelOf(
            new OperationCanceledException("Message expired before placement could complete for grain x.")));

    [Fact]
    public void OtherFaultWhileStopping_StaysError() =>
        Assert.Equal(LogLevel.Error, LevelOf(new InvalidOperationException("no route")));

    [Fact]
    public void OtherMessagingEventWhileStopping_StaysError() =>
        Assert.Equal(LogLevel.Error, LevelOf(RefusalBy(Local), eventId: 100070));

    [Fact]
    public void OtherCategoryWhileStopping_StaysError() =>
        Assert.Equal(LogLevel.Error, LevelOf(RefusalBy(Local), category: "Orleans.Runtime.Catalog"));

    private static void Log(ILoggerFactory factory, string category, Exception exception, int eventId)
        => factory.CreateLogger(category).Log(LogLevel.Error, new EventId(eventId), exception,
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
