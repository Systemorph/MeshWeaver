using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// #9276 — a render that failed because a hub it reads from is SHUTTING DOWN is pod lifecycle,
/// not a render fault. Measured 2026-12-15..17: every
/// <see cref="SyncStreamOwnerRefusedException"/> ("the ROUTE to it refused 17 re-subscribes as
/// ShuttingDown … Host is shutting down") that reached <c>LayoutAreaHost</c>'s top-level error arm
/// came during a pod shutdown and was logged as <c>Rendering failed for area</c> at Error, i.e.
/// filed as an incident for a routine roll. It must log at Warning; an ordinary fault stays Error.
/// </summary>
public class HubShutdownRenderLogLevelTest : HubTestBase
{
    private const string OwnerRefusedView = nameof(OwnerRefusedView);
    private const string ShuttingDownTextView = nameof(ShuttingDownTextView);
    private const string BrokenView = nameof(BrokenView);

    private readonly RenderFailureCapture capture = new();

    public HubShutdownRenderLogLevelTest(ITestOutputHelper output) : base(output)
    {
        Services.AddLogging(l => l.Services.AddSingleton<ILoggerProvider>(capture));
    }

    /// <summary>The production shape: the sync stream's terminal after the route kept refusing.
    /// Its text deliberately carries NO "is shutting down" so the typed match is what is tested.</summary>
    private static Exception OwnerRefused() =>
        new SyncStreamOwnerRefusedException("stream-1", "owner/path",
            "Stream stream-1: giving up on owner owner/path — the ROUTE to it refused 17 re-subscribes");

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .WithRoutes(r => r.RouteAddress(ClientType, (_, d) => d.Package()))
            .AddLayout(layout => layout
                .WithView(OwnerRefusedView, (LayoutAreaHost _, RenderingContext _)
                    => Observable.Throw<UiControl?>(new InvalidOperationException("wrapped", OwnerRefused())))
                .WithView(ShuttingDownTextView, (LayoutAreaHost _, RenderingContext _)
                    => Observable.Throw<UiControl?>(new InvalidOperationException("Host is shutting down")))
                .WithView(BrokenView, (LayoutAreaHost _, RenderingContext _)
                    => Observable.Throw<UiControl?>(new InvalidOperationException("BOOM_an_ordinary_defect"))));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .AddLayoutClient(d => d);

    /// <summary>Waiting for the rendered placeholder is the barrier: the host logs BEFORE it renders.</summary>
    private async Task<RenderFailureRecord> RenderAndCapture(string area)
    {
        var stream = GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(area));
        await stream.GetControlStream(area).Should().Within(10.Seconds()).Match(x => x is MarkdownControl);
        return Records().Should().ContainSingle(r => r.Area == area).Subject;
    }

    [HubFact]
    public async Task AnOwnerRefusedTerminal_LogsAtWarning_NotError()
        => (await RenderAndCapture(OwnerRefusedView)).Level.Should().Be(LogLevel.Warning,
            "a sync stream whose owner kept answering ShuttingDown is pod lifecycle (#9276)");

    [HubFact]
    public async Task AShuttingDownRefusal_LogsAtWarning_NotError()
        => (await RenderAndCapture(ShuttingDownTextView)).Level.Should().Be(LogLevel.Warning,
            "the messaging layer's 'is shutting down' NACK is the same lifecycle event");

    [HubFact]
    public async Task AnOrdinaryRenderFault_StaysAtError()
        => (await RenderAndCapture(BrokenView)).Level.Should().Be(LogLevel.Error,
            "the classification must not widen: a real defect still pages");

    [Fact]
    public void TheClassifier_MatchesShutdownShapes_AndNothingElse()
    {
        AreaErrorClassifier.IsHubShutdownLifecycle(OwnerRefused()).Should().BeTrue();
        AreaErrorClassifier.IsHubShutdownLifecycle(new InvalidOperationException("x", OwnerRefused())).Should().BeTrue();
        AreaErrorClassifier.IsHubShutdownLifecycle(new InvalidOperationException("Hub a/b is shutting down")).Should().BeTrue();
        AreaErrorClassifier.IsHubShutdownLifecycle(new InvalidOperationException("BOOM")).Should().BeFalse();
        AreaErrorClassifier.IsHubShutdownLifecycle(new TimeoutException()).Should().BeFalse();
        AreaErrorClassifier.IsHubShutdownLifecycle(null).Should().BeFalse();
    }

    private RenderFailureRecord[] Records()
    {
        var all = capture.Records;
        foreach (var record in all)
            Output.WriteLine($"LayoutAreaHost captured: {record}");
        return all;
    }

    private sealed record RenderFailureRecord(LogLevel Level, string? Area, Exception? Exception);

    /// <summary>
    /// Reads <c>LayoutAreaHost</c>'s render-failure report out of the logging pipeline, at Warning
    /// and above — i.e. exactly the levels that reach an error dashboard. Structured state, never
    /// the formatted prose.
    /// </summary>
    private sealed class RenderFailureCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<RenderFailureRecord> records = new();

        internal RenderFailureRecord[] Records => records.ToArray();

        public ILogger CreateLogger(string categoryName)
            => categoryName == typeof(LayoutAreaHost).FullName
                ? new CapturingLogger(records)
                : Silent.Instance;

        public void Dispose() { }

        private sealed class NullScope : IDisposable
        {
            internal static readonly NullScope Instance = new();
            public void Dispose() { }
        }

        private sealed class Silent : ILogger
        {
            internal static readonly Silent Instance = new();
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
            public bool IsEnabled(LogLevel logLevel) => false;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) { }
        }

        private sealed class CapturingLogger(ConcurrentQueue<RenderFailureRecord> sink) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Warning)
                    return;
                if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
                    return;
                if (exception is null)
                    return;
                var area = values.FirstOrDefault(v => v.Key == "Area");
                if (area.Key is null)
                    return;
                sink.Enqueue(new RenderFailureRecord(logLevel, area.Value?.ToString(), exception));
            }
        }
    }
}
