using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MeshWeaver.Plugin.Build;
using MeshWeaver.Plugin.Packaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// <c>module-fetch</c> tells a large healthy bundle from a stalled registry (#10187). One clock over
/// the headers and the whole body used to cut both off with the same <c>TaskCanceledException</c>, which
/// named neither the stage nor how much had arrived. Every case here talks to a real socket.
/// </summary>
public class ModuleFetchTransferTest
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpStatusCode Status, byte[] Body)> Receive(
        Registry registry, long? byteBound = null, CancellationToken? ct = null)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        if (byteBound is { } bound)
            http.MaxResponseContentBufferSize = bound;
        return await ModuleFetchCommand.ReceiveAsync(
            http, registry.Url, "Bundle for Edu@1.0.0", registry.Url, Silence, ct ?? Ct);
    }

    [Fact]
    public async Task ABundleThatKeepsArriving_IsNeverCutOff_HoweverLongItTakes()
    {
        // Six chunks, one per second: three times the silence budget in total, never silent for it.
        await using var registry = new Registry(async (stream, ct) =>
        {
            await Send(stream, "HTTP/1.1 200 OK\r\nContent-Length: 60\r\n\r\n", ct);
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(Silence / 2, ct);
                await Send(stream, "0123456789", ct);
            }
        });

        var clock = Stopwatch.StartNew();
        var (status, body) = await Receive(registry);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(60, body.Length);
        Assert.True(clock.Elapsed > Silence, $"the transfer took {clock.Elapsed} — it never outlasted the budget");
    }

    [Fact]
    public async Task ARegistryThatNeverAnswers_IsRefusedAsNoResponse()
    {
        await using var registry = new Registry((_, ct) => Task.Delay(Timeout.Infinite, ct));

        var refused = await Assert.ThrowsAsync<ModuleFetchException>(() => Receive(registry));

        Assert.Equal(ModuleFetchStage.NoResponse, refused.Stage);
        Assert.Equal(0, refused.Received);
        Assert.Contains("did not begin a response", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABodyThatGoesQuiet_IsRefusedAsStalled_WithTheBytesThatArrived()
    {
        await using var registry = new Registry(async (stream, ct) =>
        {
            await Send(stream, "HTTP/1.1 200 OK\r\nContent-Length: 60\r\n\r\n0123456789", ct);
            await Task.Delay(Timeout.Infinite, ct);
        });

        var refused = await Assert.ThrowsAsync<ModuleFetchException>(() => Receive(registry));

        Assert.Equal(ModuleFetchStage.StalledMidBody, refused.Stage);
        Assert.Equal(10, refused.Received);
        Assert.Contains("10 of 60 byte(s)", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Content-Length: 60\r\n", 0)]
    [InlineData("Connection: close\r\n", 60)]
    public async Task ABodyOverTheByteBound_IsRefusedAsOverSize_DeclaredOrNot(string header, long received)
    {
        await using var registry = new Registry((stream, ct) =>
            Send(stream, $"HTTP/1.1 200 OK\r\n{header}\r\n{new string('x', 60)}", ct));

        var refused = await Assert.ThrowsAsync<ModuleFetchException>(() => Receive(registry, byteBound: 20));

        Assert.Equal(ModuleFetchStage.OverSize, refused.Stage);
        Assert.Contains("larger than the 20 byte(s)", refused.Message, StringComparison.Ordinal);
        // An undeclared body is refused by the chunk that crosses the bound, whatever its size.
        Assert.True(received == 0 ? refused.Received == 0 : refused.Received is > 20 and <= 60, $"{refused.Received}");
    }

    [Fact]
    public async Task TheCallersOwnCancellation_IsNotReportedAsAStall()
    {
        await using var registry = new Registry((_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        caller.CancelAfter(Silence / 4);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Receive(registry, ct: caller.Token));
    }

    [Fact]
    public async Task TheCommand_ExitsAsARefusedRegistry_WhenTheTransferStalls()
    {
        await using var registry = new Registry((_, ct) => Task.Delay(Timeout.Infinite, ct));

        var exit = await ModuleFetchCommand.RunAsync(
            ["Edu", "--registry", registry.Url, "--key", "mwi_probe", "--version", "1.0.0"], Silence, Ct);

        Assert.Equal(3, exit);
    }

    [Fact]
    public async Task TheCommand_ExitsAsARefusedRegistry_WhenNothingListens()
    {
        var registry = new Registry((_, _) => Task.CompletedTask);
        var url = registry.Url;
        await registry.DisposeAsync();

        var exit = await ModuleFetchCommand.RunAsync(
            ["Edu", "--registry", url, "--key", "mwi_probe", "--version", "1.0.0"], Silence, Ct);

        Assert.Equal(3, exit);
    }

    [Fact]
    public async Task AConnectionLostMidBody_IsRefusedAsConnectionFailed_WithTheBytesThatArrived()
    {
        await using var registry = new Registry((stream, ct) =>
            Send(stream, "HTTP/1.1 200 OK\r\nContent-Length: 60\r\n\r\n0123456789", ct));

        var refused = await Assert.ThrowsAsync<ModuleFetchException>(() => Receive(registry));

        Assert.Equal(ModuleFetchStage.ConnectionFailed, refused.Stage);
        Assert.Equal(10, refused.Received);
    }

    [Theory]
    [InlineData("1.0.0")]   // the bundle is not an archive
    [InlineData(null)]      // the index is not JSON
    public async Task TheCommand_ExitsAsARefusedRegistry_WhenThePayloadIsCorrupt(string? version)
    {
        await using var registry = new Registry((stream, ct) =>
            Send(stream, "HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nnot a load", ct));
        string[] args = ["Edu", "--registry", registry.Url, "--key", "mwi_probe"];

        var exit = await ModuleFetchCommand.RunAsync(
            version is null ? args : [.. args, "--version", version], Silence, Ct);

        Assert.Equal(3, exit);
    }

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("../../escaped.txt")]
    [InlineData("Sub/../../escaped.txt")]
    [InlineData("..\\escaped.txt")]
    [InlineData("<absolute>")]
    public async Task ABundleThatDeclaresAPathOutsideItsFolder_IsRefused_AndNothingIsWritten(string declared)
    {
        var sandbox = Directory.CreateTempSubdirectory("mw-fetch-escape-").FullName;
        try
        {
            var output = Path.Combine(sandbox, "a", "out");
            if (declared == "<absolute>")
                declared = Path.Combine(sandbox, "escaped.txt").Replace('\\', '/');
            // The harmless file comes FIRST: it must not be written either.
            var bundle = Bundle("index.json", declared);
            await using var registry = new Registry(async (stream, ct) =>
            {
                await Send(stream, $"HTTP/1.1 200 OK\r\nContent-Length: {bundle.Length}\r\n\r\n", ct);
                await stream.WriteAsync(bundle, ct);
            });

            var exit = await ModuleFetchCommand.RunAsync(
                ["Edu", "--registry", registry.Url, "--key", "mwi_probe", "--version", "1.0.0", "--out", output],
                Silence, Ct);

            Assert.Equal(3, exit);
            Assert.Empty(Directory.EnumerateFileSystemEntries(sandbox, "*", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(sandbox, recursive: true);
        }
    }

    [Fact]
    public async Task TheSameBundle_WithoutTheEscapingPath_IsWritten()
    {
        var output = Directory.CreateTempSubdirectory("mw-fetch-ok-").FullName;
        try
        {
            var bundle = Bundle("index.json", "Sub/inside.txt");
            await using var registry = new Registry(async (stream, ct) =>
            {
                await Send(stream, $"HTTP/1.1 200 OK\r\nContent-Length: {bundle.Length}\r\n\r\n", ct);
                await stream.WriteAsync(bundle, ct);
            });

            var exit = await ModuleFetchCommand.RunAsync(
                ["Edu", "--registry", registry.Url, "--key", "mwi_probe", "--version", "1.0.0", "--out", output],
                Silence, Ct);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(Path.Combine(output, "Edu", "Sub", "inside.txt")));
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    private static byte[] Bundle(params string[] declared)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }

            Add(NuGetPackageWriter.ManifestEntry, JsonSerializer.Serialize(new { version = "1.0.0", content = declared }));
            foreach (var path in declared)
                Add($"{NuGetPackageWriter.ContentFolder}/{path}", "{}");
        }

        return buffer.ToArray();
    }

    private static async Task Send(Stream stream, string text, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>One connection on a loopback socket: reads the request, then does what the case says.</summary>
    private sealed class Registry : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task serving;

        public Registry(Func<Stream, CancellationToken, Task> answer)
        {
            listener.Start();
            serving = Serve(answer);
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

        private async Task Serve(Func<Stream, CancellationToken, Task> answer)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                await using var stream = client.GetStream();
                var request = new StringBuilder();
                var buffer = new byte[4096];
                while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, stop.Token);
                    if (read == 0)
                        return;
                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                await answer(stream, stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // The case is over, or the client under test hung up on purpose.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            await serving;
            stop.Dispose();
        }
    }
}
