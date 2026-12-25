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
    private readonly CountingPool pool = new();
    private string Record => Path.Combine(dir, Host + ".json");

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    /// <summary>A process of the host, up to the point where it read the record of the one before it.</summary>
    private async Task<(BootProgress Boot, ImmutableList<UncleanEnd> Found)> Start(
        DateTimeOffset at, string? build = "4.0.100", Func<bool?>? atMemoryLimit = null)
    {
        var boot = new BootProgress(dir, pool, null, new FixedClock(at), Host, at, MachineStart,
            atMemoryLimit ?? (() => null));
        var found = await boot.UncleanEnds.Should().Within(TestTimeouts.Convergence)
            .Emit("the previous record is read, or known to be absent", TestContext.Current.CancellationToken);
        if (build is not null)
            boot.Arm(build);
        return (boot, found);
    }

    /// <summary>Waits until the armed record is on the volume, then kills: nothing more is written.</summary>
    private async Task Kill(BootProgress boot)
    {
        await Written(boot);
        await Gone(boot);
    }

    /// <summary>
    /// Ends the recorder and waits for the work it had running. A killed process takes its half-done write with it;
    /// a disposed recorder does not, and that write would land under the next process (MeshWeaver#10133).
    /// </summary>
    private async Task Gone(BootProgress boot)
    {
        boot.Dispose();
        await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L).Where(_ => pool.CurrentInFlight == 0)
            .Should().Within(TestTimeouts.Convergence).Emit("nothing of the ended process runs on", TestContext.Current.CancellationToken);
    }

    /// <summary>Waits until the volume holds the record as it is now. That does not mean no write is in flight: an
    /// older record can look the same.</summary>
    private async Task Written(BootProgress boot) =>
        await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => ReadRecord()).Where(r => r?.Run is { } run && run == boot.Current.Run && r.ProcessStartedAt == boot.Current.ProcessStartedAt)
            .Should().Within(TestTimeouts.Convergence).Emit("the armed record is written", TestContext.Current.CancellationToken);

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

    /// <summary>
    /// MeshWeaver#10025: the kernel kills a container over its memory limit without a word, and the container
    /// that replaces it cannot read that it happened. The record says the process was at the limit.
    /// </summary>
    [Fact]
    public async Task AProcessKilledAtItsMemoryLimitSaysSo()
    {
        var (first, _) = await Start(T0, atMemoryLimit: () => true);
        await first.Changed.Select(_ => first.Current).StartWith(first.Current).Where(s => s.Run!.AtMemoryLimit)
            .Should().Within(TestTimeouts.Convergence).Emit("the reading is recorded", TestContext.Current.CancellationToken);
        await Kill(first);

        var (second, found) = await Start(T0.AddMinutes(5));
        second.UncleanEndsReported(found[0]);
        second.Current.UncleanEnds!.Should().ContainSingle(e => e.ReportedCount == 1);
        await Kill(second);
        found.Should().Equal(new UncleanEnd(null, "4.0.100", 1, T0.AddMinutes(5), T0.AddMinutes(5))
            { Cause = UncleanEndCauses.ContainerMemoryLimit });

        // The next one dies away from its limit: another way to end, counted by itself.
        var (third, both) = await Start(T0.AddMinutes(9));
        using (third)
            both.Select(e => (e.Cause, e.Count)).Should().Equal((null, 1L), (UncleanEndCauses.ContainerMemoryLimit, 1L));

        var collector = new ErrorSignatureCollector();
        var unexplained = collector.RecordUncleanEnd(both[0]);
        collector.RecordUncleanEnd(both[1]).Should().NotBe(unexplained, "it names a cause, so it is its own signature");
        collector.Pending().Select(s => s.Template).Should().Contain(
            "A process of this instance ended without a clean shutdown, while its container was at its memory limit (build 4.0.100)");
    }

    [Fact]
    public async Task ALimitLeftAgainAndAPlannedStopAtTheLimitAreNotPutDownToMemory()
    {
        var atLimit = true;
        var (first, _) = await Start(T0, atMemoryLimit: () => Volatile.Read(ref atLimit));
        IObservable<bool> Recorded() => first.Changed.Select(_ => first.Current).StartWith(first.Current)
            .Select(s => s.Run!.AtMemoryLimit);
        await Recorded().Where(at => at).Should().Within(TestTimeouts.Convergence).Emit("at the limit", TestContext.Current.CancellationToken);
        Volatile.Write(ref atLimit, false);
        await Recorded().Where(at => !at).Should().Within(TestTimeouts.Convergence).Emit("and away from it again", TestContext.Current.CancellationToken);
        await Kill(first);

        var (second, found) = await Start(T0.AddMinutes(5), atMemoryLimit: () => true);
        found.Should().ContainSingle(e => e.Cause == null);
        await second.Changed.Select(_ => second.Current).StartWith(second.Current).Where(s => s.Run!.AtMemoryLimit)
            .Should().Within(TestTimeouts.Convergence).Emit("at the limit", TestContext.Current.CancellationToken);
        await Written(second);
        second.Stopping();
        await Gone(second);

        var (third, after) = await Start(T0.AddMinutes(9));
        using (third)
            after.Should().ContainSingle("a planned stop is never an unclean end").Which.Count.Should().Be(1);
    }

    [Fact]
    public async Task OneReadingThatFailsDoesNotEndTheWatch()
    {
        var readings = 0;
        var (boot, _) = await Start(T0, atMemoryLimit: () => Interlocked.Increment(ref readings) switch { 1 => false, 2 => null, _ => true });
        using (boot)
            await boot.Changed.Select(_ => boot.Current).Where(s => s.Run!.AtMemoryLimit)
                .Should().Within(TestTimeouts.Convergence).Emit("the watch went on", TestContext.Current.CancellationToken);
    }

    /// <summary>MeshWeaver#10126: hovering at the mark is one warning an hour; the record follows every crossing.</summary>
    [Fact]
    public void HoveringAtTheLimitWarnsOnceAnHour()
    {
        var clock = new FixedClock(T0);
        var log = new Warnings();
        using var boot = new BootProgress(null, null, log, clock);
        boot.Arm("4.0.100");
        for (var i = 0; i < 10; i++)
        {
            boot.MemoryRead(true);
            boot.Current.Run!.AtMemoryLimit.Should().BeTrue();
            boot.MemoryRead(false);
            boot.Current.Run!.AtMemoryLimit.Should().BeFalse();
            clock.Now += BootProgress.MemoryInterval;
        }
        log.Count.Should().Be(1);

        clock.Now = T0 + BootProgress.MemoryWarningInterval;
        boot.MemoryRead(true);
        log.Count.Should().Be(2, "it is still worth saying after an hour");
    }

    [Theory]
    [InlineData("95", "100", "inactive_file 0", true)]
    [InlineData("89", "100", "inactive_file 0", false)]
    [InlineData("100\n", "100\n", "anon 40\ninactive_file 60\n", false)] // the kernel takes file cache back by itself
    [InlineData("95", "max", "inactive_file 0", null)] // no limit
    [InlineData("", "", "", null)]
    public void TheContainersOwnAccountingDecides(string current, string max, string stat, bool? expected) =>
        ContainerMemory.IsAtLimit(current, max, stat).Should().Be(expected);

    [Fact]
    public void WithoutAControlGroupNothingIsClaimed() =>
        ContainerMemory.IsAtLimit(Path.Combine(dir, "none")).Should().BeNull();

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

    /// <summary>The unbounded pool, counting the blocking work that is running (the only kind the recorder uses).</summary>
    private sealed class CountingPool : IIoPool
    {
        private int running;
        public int CurrentInFlight => Volatile.Read(ref running);
        public IObservable<T> InvokeBlocking<T>(Func<CancellationToken, T> work) => IoPool.Unbounded.InvokeBlocking(ct =>
        {
            Interlocked.Increment(ref running);
            try
            {
                ct.ThrowIfCancellationRequested();
                return work(ct);
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        });
        public IObservable<T> Invoke<T>(Func<CancellationToken, Task<T>> io) => IoPool.Unbounded.Invoke(io);
        public IObservable<T> InvokeStream<T>(Func<CancellationToken, IAsyncEnumerable<T>> source) => IoPool.Unbounded.InvokeStream(source);
        public IObservable<T> SubscribeThroughPool<T>(IObservable<T> source) => IoPool.Unbounded.SubscribeThroughPool(source);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Warnings : ILogger
    {
        public int Count { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Count += logLevel == LogLevel.Warning ? 1 : 0;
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
