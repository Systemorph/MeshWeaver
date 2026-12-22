using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9928 — a process that dies takes its error ledger with it, so the NEXT process of the same
/// host reports the end, from the boot record <see cref="BootProgress"/> already keeps. Pins what must
/// never be reported (every planned exit, a record that cannot say, a machine that restarted, a process
/// that still runs), and that a crash loop is one signature with a count.
/// </summary>
public class AProcessThatDiedIsReportedByTheNextOneTest : IDisposable
{
    private const string Host = "portal-1";
    private const string OutOfMemory = "System.OutOfMemoryException";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-22T17:00:00Z");
    private static readonly DateTimeOffset MachineStart = T0.AddDays(-3);

    private readonly string dir = Path.Combine(Path.GetTempPath(), "mw-end-" + Guid.NewGuid().ToString("N")[..8]);
    private string Record => Path.Combine(dir, Host + ".json");

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    /// <summary>A process of the host, up to the point where it read the record of the one before it.</summary>
    private async Task<(BootProgress Boot, ImmutableList<UncleanEnd> Found)> Start(DateTimeOffset at, string? build = "4.0.100")
    {
        var boot = new BootProgress(dir, IoPool.Unbounded, null, new FixedClock(at), Host, at, MachineStart);
        var found = await boot.UncleanEnds.Should().Within(TestTimeouts.Convergence)
            .Emit("the previous record is read, or known to be absent", TestContext.Current.CancellationToken);
        if (build is not null)
            boot.Arm(build);
        return (boot, found);
    }

    /// <summary>Waits until the armed record is on the volume, then kills: nothing more is written.</summary>
    private async Task Kill(BootProgress boot)
    {
        await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => ReadRecord()).Where(r => r?.Run is { } run && run == boot.Current.Run && r.ProcessStartedAt == boot.Current.ProcessStartedAt)
            .Should().Within(TestTimeouts.Convergence).Emit("the armed record is written", TestContext.Current.CancellationToken);
        boot.Dispose();
    }

    private BootProgressSnapshot? ReadRecord()
    {
        try
        {
            return File.Exists(Record)
                ? JsonSerializer.Deserialize<BootProgressSnapshot>(File.ReadAllText(Record), BootProgressReport.JsonOptions)
                : null;
        }
        catch (JsonException)
        {
            return null; // the unreadable record a case planted, not replaced yet
        }
    }

    [Fact]
    public async Task ACleanStopIsNeverReported()
    {
        var (first, _) = await Start(T0);
        first.Stopping();
        ReadRecord()!.Run!.StoppedAt.Should().Be(T0, "the stamp is on the volume before the call returns");
        first.Dispose();

        var (second, found) = await Start(T0.AddMinutes(5));
        using (second)
            found.Should().BeEmpty();
    }

    [Fact]
    public async Task AProcessKilledWithoutAWordIsReportedWithAnUnknownException()
    {
        await Kill((await Start(T0)).Boot);

        var (second, found) = await Start(T0.AddMinutes(5), "4.0.101");
        using (second)
            found.Should().Equal(new UncleanEnd(null, "4.0.100", 1, T0.AddMinutes(5), T0.AddMinutes(5)));
    }

    [Fact]
    public async Task AnUnhandledExceptionIsReportedWithItsTypeAndTimeAndNothingElse()
    {
        var (first, _) = await Start(T0);
        first.Faulted(new OutOfMemoryException("customer Jane Roe"));
        first.Stopping(); // a late stop does not turn the crash into a planned exit
        first.Dispose();
        (await File.ReadAllTextAsync(Record, TestContext.Current.CancellationToken)).Should().NotContain("Jane");

        var (second, found) = await Start(T0.AddMinutes(5));
        using (second)
            found.Should().Equal(new UncleanEnd(OutOfMemory, "4.0.100", 1, T0, T0));
    }

    [Fact]
    public async Task AFaultWhileStoppingStaysAPlannedExit()
    {
        var (first, _) = await Start(T0);
        first.Stopping();
        first.Faulted(new InvalidOperationException());
        first.Dispose();

        var (second, found) = await Start(T0.AddMinutes(5));
        using (second)
            found.Should().BeEmpty();
    }

    /// <summary>Four crashes across two builds, none of which lived long enough to report.</summary>
    [Fact]
    public async Task ACrashLoopIsOneSignatureWithACount()
    {
        for (var i = 0; i < 4; i++)
        {
            var (boot, _) = await Start(T0.AddMinutes(i), i < 2 ? "4.0.100" : "4.0.101");
            boot.Faulted(new OutOfMemoryException());
            boot.Dispose();
        }

        var (survivor, found) = await Start(T0.AddMinutes(9), "4.0.101");
        using (survivor)
            found.Should().Equal(new UncleanEnd(OutOfMemory, "4.0.101", 4, T0, T0.AddMinutes(3)));

        var collector = new ErrorSignatureCollector();
        var signature = collector.RecordUncleanEnd(found[0]);
        var reported = collector.Pending().Should().ContainSingle().Subject;
        reported.Count.Should().Be(4);
        reported.Level.Should().Be("Critical");
        reported.Template.Should().Be("A process of this instance ended without a clean shutdown (build 4.0.101)");
        new ErrorSignatureCollector().RecordUncleanEnd(found[0] with { Build = "4.0.100" })
            .Should().Be(signature, "a loop that spans two builds is still one signature");
    }

    [Fact]
    public async Task WhatARegistryAcceptedIsNotReportedAgainButTheNextCrashIs()
    {
        var (first, _) = await Start(T0);
        first.Faulted(new OutOfMemoryException());
        first.Dispose();
        var (second, _) = await Start(T0.AddMinutes(1));
        second.UncleanEndsReported(OutOfMemory, 1);
        second.Stopping();
        second.Dispose();

        var (third, afterCleanStop) = await Start(T0.AddMinutes(2));
        afterCleanStop.Should().ContainSingle(e => e.Count == 1 && e.ReportedCount == 1);
        third.Faulted(new OutOfMemoryException());
        third.Dispose();

        var (fourth, afterCrash) = await Start(T0.AddMinutes(3));
        using (fourth)
            afterCrash.Should().ContainSingle(e => e.Count == 2 && e.ReportedCount == 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ \"schema\": 1, \"run\": ")]
    [InlineData("null")]
    [InlineData("{ \"schema\": 1, \"host\": \"portal-1\", \"processStartedAt\": \"2026-12-22T16:00:00Z\" }")] // an older build's
    public async Task AMissingUnreadableOrOlderRecordReportsNothingAndIsReplaced(string? content)
    {
        if (content is not null)
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Record, content, TestContext.Current.CancellationToken);
        }

        var (boot, found) = await Start(T0);
        found.Should().BeEmpty();
        await Kill(boot);
        var (next, afterCrash) = await Start(T0.AddMinutes(1));
        using (next)
            afterCrash.Should().ContainSingle("the record works again from here on");
    }

    [Fact]
    public void AMachineRestartAndAProcessThatStillRunsAreNotCrashes()
    {
        var armed = new BootProgressSnapshot { ProcessStartedAt = T0, Run = new BootRun("4.0.100", 1) };

        BootProgress.CarryForward(armed, T0.AddHours(1), T0.AddMinutes(30), (_, _) => false).Should().BeEmpty();
        BootProgress.CarryForward(armed, T0.AddHours(1), MachineStart, (_, _) => true).Should().BeEmpty();
        BootProgress.CarryForward(armed, T0.AddHours(1), MachineStart, (_, _) => false).Should().ContainSingle();
    }

    [Fact]
    public void AHostArmsTheRecordAndItsStopStampsIt()
    {
        using var lifetime = new Lifetime();
        using var boot = new BootProgress();
        InstanceErrorReporter.ArmBoot(boot, lifetime, new Env(Environments.Production));
        boot.Current.Run.Should().NotBeNull();
        boot.Current.Run!.StoppedAt.Should().BeNull();
        lifetime.StopApplication();
        boot.Current.Run!.StoppedAt.Should().NotBeNull("SIGTERM, a rollout and a scale-down all arrive here");

        using var late = new BootProgress();
        InstanceErrorReporter.ArmBoot(late, lifetime, new Env(Environments.Production));
        late.Current.Run!.StoppedAt.Should().NotBeNull("a stop already under way is seen");
    }

    [Fact]
    public void NothingIsArmedWhereAPlannedExitCouldNotBeSeen()
    {
        using var lifetime = new Lifetime();
        using var boot = new BootProgress();
        InstanceErrorReporter.ArmBoot(boot, lifetime, new Env(Environments.Development));
        InstanceErrorReporter.ArmBoot(boot, null, new Env(Environments.Production));
        boot.Current.Run.Should().BeNull();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
        public void Dispose() => stopping.Dispose();
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary>
/// The delivery half of MeshWeaver#9928: the reporter sends an unclean end by itself, without waiting for
/// the default install, and records what the registry accepted for the next boot. Real resolver and real
/// HTTP stack; only the registry is a fake handler.
/// </summary>
public class AnUncleanEndReachesTheRegistryTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string RegistryUrl = "https://registry.example.com";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-22T17:00:00Z");
    private readonly string dir = Path.Combine(Path.GetTempPath(), "mw-end-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Registry registry = new();

    private string Record => Path.Combine(dir, "portal-1.json");

    /// <summary>The record is planted before the mesh exists: a boot reads it once, as it starts.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Record, JsonSerializer.Serialize(new BootProgressSnapshot
        {
            ProcessStartedAt = T0,
            Run = new BootRun("4.0.100", 1) { FaultedAt = T0.AddSeconds(30), ExceptionType = "System.OutOfMemoryException" },
            Errors = ["a line that stays here"],
        }, BootProgressReport.JsonOptions));
        return base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions
                {
                    InstallPreInstalledPackages = false,
                    Registries = [new PluginRegistryReference { Name = "fake", Url = RegistryUrl, Token = "mwi_registered-instance-key" }],
                })
                .AddSingleton(_ => new BootProgress(dir, IoPool.Unbounded, null, null, "portal-1", T0.AddMinutes(1), T0.AddDays(-1)))
                .AddSingleton<IHttpClientFactory>(new Factory(registry)));
    }

    [Fact(Timeout = 120_000)]
    public async Task TheNextProcessReportsItAndRemembersThatItDid()
    {
        var ct = TestContext.Current.CancellationToken;
        using var reporter = new InstanceErrorReporter(Mesh, new ErrorSignatureCollector(),
            Mesh.ServiceProvider.GetRequiredService<ILogger<InstanceErrorReporter>>());
        await reporter.StartAsync(ct);

        var body = await Poll(() => registry.Digests.FirstOrDefault())
            .Should().Within(TestTimeouts.Convergence).Emit("the unclean end is delivered", ct);
        var signature = JsonSerializer.Deserialize<ErrorDigestPayloads.Request>(body!, ErrorDigestPayloads.Json)!
            .Signatures.Should().ContainSingle().Subject;
        signature.ExceptionType.Should().Be("System.OutOfMemoryException");
        signature.Template.Should().Contain("build 4.0.100", "the build that died, not the one reporting it");
        signature.LastSeen.Should().Be(T0.AddSeconds(30));
        body.Should().NotContain("a line that stays here");

        await Poll(() => File.ReadAllText(Record).Contains("\"reportedCount\":1", StringComparison.Ordinal) ? "stored" : null)
            .Should().Within(TestTimeouts.Convergence).Emit("the acceptance is kept for the next boot", ct);
    }

    private static IObservable<string?> Poll(Func<string?> read) =>
        Observable.Interval(TimeSpan.FromMilliseconds(100)).Select(_ => read()).Where(value => value is not null).Take(1);

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    private sealed class Factory(Registry registry) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(registry, disposeHandler: false);
    }

    private sealed class Registry : HttpMessageHandler
    {
        private ImmutableList<string> digests = [];
        public IReadOnlyList<string> Digests => digests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == ErrorDigestPayloads.Route)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                ImmutableInterlocked.Update(ref digests, held => held.Add(body));
                return Json(JsonSerializer.Serialize(new ErrorDigestPayloads.Response(1, 1, 0, 0), ErrorDigestPayloads.Json));
            }
            return path == SyncTokenPayloads.Route
                ? Json(JsonSerializer.Serialize(new SyncTokenPayloads.Response("mwa_fake", "Bearer", 900, []), SyncTokenPayloads.Json))
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
