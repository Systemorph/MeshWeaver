using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Hosting.Persistence.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Plugins#7427, #7428, #7711: a remote mesh that cannot be reached at connect time is an expected, retried
/// condition — the caller owns the verdict and the client dials again on the next call. The MCP SDK logged
/// its own failed handshake at Error, once per failing frame, so one remote restart became three Error
/// signatures. The client now reports it once, at Warning, naming the endpoint, and nothing reaches Error.
/// </summary>
public class McpRemoteMeshClientUnreachableTest
{
    [Fact]
    public async Task AnUnreachableRemote_FaultsTheCall_AndLogsNothingAtError()
    {
        var port = RefusedPort();
        var logs = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        await using var client = new McpRemoteMeshClient($"http://127.0.0.1:{port}", "token", new JsonSerializerOptions(), factory);

        var fault = await client.Get("a/b")
            .Select(_ => (Exception?)null)
            .Catch((Exception ex) => Observable.Return<Exception?>(ex))
            .Should().Emit();

        fault.Should().NotBeNull("nothing listens on the port, so the call must fault");
        logs.Records.Where(r => r.Level >= LogLevel.Error).Should().BeEmpty(
            "an unreachable remote is reported by the caller, not as an Error of this process");
        var warning = logs.Records.Where(r => r.Category == typeof(McpRemoteMeshClient).FullName && r.Level == LogLevel.Warning)
            .Should().ContainSingle().Subject;
        warning.Message.Should().Contain($"127.0.0.1:{port}");
        logs.Records.Where(r => r.Level >= LogLevel.Warning).Should().ContainSingle(
            "the client's Warning is the one record a failed connect leaves at Warning or above");
    }

    [Fact]
    public async Task TheNextCall_DialsAgain_AndReportsAgain()
    {
        var port = RefusedPort();
        var logs = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        await using var client = new McpRemoteMeshClient($"http://127.0.0.1:{port}", "token", new JsonSerializerOptions(), factory);

        for (var i = 0; i < 2; i++)
            await client.Get("a/b").Select(_ => 0).Catch((Exception _) => Observable.Return(1)).Should().Emit();

        logs.Records.Count(r => r.Category == typeof(McpRemoteMeshClient).FullName && r.Level == LogLevel.Warning)
            .Should().Be(2, "a failed handshake is evicted, so each call dials and reports once");
        logs.Records.Where(r => r.Level >= LogLevel.Error).Should().BeEmpty();
    }

    [Theory]
    [InlineData(LogLevel.Critical, LogLevel.Debug)]
    [InlineData(LogLevel.Error, LogLevel.Debug)]
    [InlineData(LogLevel.Warning, LogLevel.Warning)]
    [InlineData(LogLevel.Information, LogLevel.Information)]
    [InlineData(LogLevel.Debug, LogLevel.Debug)]
    public void DuringTheConnect_OnlyErrorAndCriticalAreLowered(LogLevel written, LogLevel recorded)
    {
        var logs = new RecordingLoggerProvider();
        using var inner = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        var sdk = new ConnectPhaseLoggerFactory(inner).CreateLogger("ModelContextProtocol.Client.McpClient");

        sdk.Log(written, new EventId(1), "{EndpointName} client initialization error.", "x");

        logs.Records.Should().ContainSingle().Which.Level.Should().Be(recorded);
    }

    [Theory]
    [InlineData(LogLevel.Critical)]
    [InlineData(LogLevel.Error)]
    public void AfterTheConnect_AnSdkErrorKeepsItsLevel(LogLevel written)
    {
        var logs = new RecordingLoggerProvider();
        using var inner = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        var phase = new ConnectPhaseLoggerFactory(inner);
        var sdk = phase.CreateLogger("ModelContextProtocol.Client.McpClient");

        phase.EndConnect();
        sdk.Log(written, new EventId(2), "a protocol error in the session");

        logs.Records.Should().ContainSingle().Which.Level.Should().Be(written);
    }

    /// <summary>#9723: a refused token is not an unreachable remote; the Warning must not send the reader to the network.</summary>
    [Fact]
    public async Task ARefusedToken_IsNotCalledUnreachable()
    {
        var port = RefusedPort();
        using var remote = new HttpListener();
        remote.Prefixes.Add($"http://127.0.0.1:{port}/");
        remote.Start();
        var refusing = RefuseEveryCall(remote);
        var logs = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        await using var client = new McpRemoteMeshClient($"http://127.0.0.1:{port}", "token", new JsonSerializerOptions(), factory);

        await client.Get("a/b").Select(_ => 0).Catch((Exception _) => Observable.Return(1)).Should().Emit();
        remote.Stop();
        await refusing;

        var warning = logs.Records.Where(r => r.Category == typeof(McpRemoteMeshClient).FullName && r.Level == LogLevel.Warning)
            .Should().ContainSingle().Subject;
        warning.Message.Should().Contain("401");
        warning.Message.Should().NotContain("reached");
        logs.Records.Where(r => r.Level >= LogLevel.Error).Should().BeEmpty();
    }

    /// <summary>
    /// #9723: a record the SDK writes AFTER a failed connect belongs to the failure the client already reported.
    /// The control is the connect that succeeded: there the record is about the session.
    /// </summary>
    [Theory]
    [InlineData(true, LogLevel.Debug)]
    [InlineData(false, LogLevel.Error)]
    public async Task AnSdkErrorWrittenAfterTheConnect_KeepsItsLevelOnlyWhenTheConnectSucceeded(bool fails, LogLevel recorded)
    {
        var logs = new RecordingLoggerProvider();
        using var inner = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        var phase = new ConnectPhaseLoggerFactory(inner);
        var sdk = phase.CreateLogger("ModelContextProtocol.Client.McpClient");

        var connect = phase.EndAfter(() => fails ? Task.FromException<int>(new HttpRequestException("refused")) : Task.FromResult(1));
        if (fails)
            await Assert.ThrowsAsync<HttpRequestException>(() => connect);
        else
            await connect;
        sdk.Log(LogLevel.Error, new EventId(3), "written late");

        logs.Records.Should().ContainSingle().Which.Level.Should().Be(recorded);
    }

    private static async Task RefuseEveryCall(HttpListener remote)
    {
        try
        {
            while (true)
            {
                var call = await remote.GetContextAsync();
                call.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                call.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // Stopped by the test.
        }
    }

    private static int RefusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record LogRecord(string Category, LogLevel Level, string Message);

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogRecord> records = new();
        public LogRecord[] Records => records.ToArray();
        public ILogger CreateLogger(string categoryName) => new Recorder(categoryName, records);
        public void Dispose() { }

        private sealed class Recorder(string category, ConcurrentQueue<LogRecord> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => sink.Enqueue(new LogRecord(category, logLevel, formatter(state, exception)));
        }
    }
}
