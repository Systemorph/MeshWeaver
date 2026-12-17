using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 A reboot that is RUNNING is the remedy, not an alarm (MeshWeaver#8970, recurrence of #7468).
///
/// <para><b>The incident.</b> One minute after every self-reboot the watchdog's next pass saw the same
/// evidence (the reboot had not finished — it was never going to within a minute) and logged, at
/// <c>Critical</c>, <c>[RebootWatchdog] WEDGED, self-reboot NOT taken — rate-limited: this process filed a
/// self-reboot at … a person must act</c>. Telemetry reported that line as its own error signature
/// (<c>539a0e5858843b06</c>) on every instance whose watchdog ever fired, about the reboot the same
/// process had just filed.</para>
///
/// <para>Now: while the reboot this process filed is open and not stalled, the pass waits for it — said
/// once at <c>Warning</c>, <see cref="RebootWatchdogPass.Alarm"/> false. Once that reboot has ENDED and
/// the evidence still holds, a person must act — <c>Critical</c>, as before (the negative control inside
/// the test). The hub is real (hosted on the monolith test mesh); its logger is a recording factory the
/// hub resolves, so the LEVEL of each line is what is asserted.</para>
/// </summary>
public class RebootWatchdogInFlightIsNotAnAlarmTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                // A restart path that was asked and has not come back yet: the request waits in
                // AwaitingRestart, exactly where a real reboot sits until its process is replaced.
                .AddSingleton<IInstanceRebootActivation>(new PendingRestart())
                .AddSingleton(new InstanceRebootOptions
            {
                // No critical namespaces: the thread-start leg alone decides, so the evidence is the test's.
                CriticalNamespaces = ImmutableArray<string>.Empty,
                WatchdogEnabled = true,
                // Never armed on a timer here: each pass is driven by the test.
                WatchdogInterval = TimeSpan.Zero,
            }));

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <summary>The mesh hub the watchdog runs on in production, with a recording provider added to its
    /// own logger factory — the watchdog creates its logger per pass, so every pass is recorded.</summary>
    private (IMessageHub Hub, RecordingLoggerProvider Log) WatchdogHub()
    {
        var log = new RecordingLoggerProvider();
        Mesh.ServiceProvider.GetRequiredService<ILoggerFactory>().AddProvider(log);
        return (Mesh, log);
    }

    private void Wedge(IMessageHub hub)
    {
        for (var i = 0; i < 3; i++)
            hub.ReportWedgeFault(WedgeSignalKinds.ThreadStart, "Hosting/TriageIntake",
                new MissingMethodException("MeshWeaver.AI.ThreadPreparation", "set_Group")).Should().BeTrue();
    }

    private sealed class PendingRestart : IInstanceRebootActivation
    {
        public IObservable<RebootImageChoice> SelectImage(bool wedged) =>
            Observable.Return(new RebootImageChoice("test", null, "restart on the running image"));

        public IObservable<RebootActivationOutcome> Activate(RebootImageChoice choice, string reason) =>
            Observable.Never<RebootActivationOutcome>();
    }

    private Task<InstanceRebootRequest> Read(string path, Func<InstanceRebootRequest, bool> until, System.Threading.CancellationToken ct) =>
        Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path))
            .Select(n => n.ContentAs<InstanceRebootRequest>(Mesh.JsonSerializerOptions))
            .Where(r => r is not null && until(r))
            .Select(r => r!)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>Moves the filed request to a state the test chooses, through its owner's stream.</summary>
    private Task<InstanceRebootRequest> Set(string path, Func<InstanceRebootRequest, InstanceRebootRequest> change, Func<InstanceRebootRequest, bool> until)
    {
        var ct = TestContext.Current.CancellationToken;
        return Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path).Update<InstanceRebootRequest>(change))
            .Take(1)
            .SelectMany(_ => Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path))
                .Select(n => n.ContentAs<InstanceRebootRequest>(Mesh.JsonSerializerOptions))
                .Where(r => r is not null && until(r))
                .Select(r => r!)
                .FirstAsync())
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);
    }

    private static Task<RebootWatchdogPass> Pass(RebootWatchdog watchdog, IMessageHub hub, System.Threading.CancellationToken ct) =>
        watchdog.Evaluate(hub).Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>
    /// Fire → the next pass while the reboot runs is a Warning, not an alarm → the reboot ends with the
    /// evidence still there → Critical, a person must act. On unfixed code the second pass logged the
    /// Critical "NOT taken … a person must act" line about the reboot it had filed a pass earlier.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task ThePassAfterASelfReboot_WaitsWhileItRuns_AndAlarmsOnceItEndedWithTheWedgeStillThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var (hub, log) = WatchdogHub();
        var watchdog = new RebootWatchdog();
        Wedge(hub);

        var fired = await Pass(watchdog, hub, ct);
        fired.Decision.Should().Be(RebootWatchdogDecision.Fired, fired.Detail);
        fired.Alarm.Should().BeTrue("a self-reboot is the event an operator must see");
        var path = fired.Path!;

        // The reboot is running: it asked for its restart and waits for the process to be replaced.
        await Read(path, r => r.Status == InstanceRebootStatus.AwaitingRestart, ct);

        var waiting = await Pass(watchdog, hub, ct);
        waiting.Decision.Should().Be(RebootWatchdogDecision.Suppressed, waiting.Detail);
        waiting.Alarm.Should().BeFalse(waiting.Detail);
        waiting.Detail.Should().Contain("still in progress").And.Contain(path);
        log.Recorded.Where(l => l.Message.Contains("NOT taken")).Should().BeEmpty(
            "the reboot this process filed is running — the remedy, not a reason for a person to act");
        log.Recorded.Should().ContainSingle(l => l.Level == LogLevel.Warning && l.Message.Contains("self-reboot in progress"));
        log.Recorded.Where(l => l.Level == LogLevel.Critical).Should().ContainSingle(
            "only the firing itself was Critical").Which.Message.Should().Contain("SELF-REBOOT filed");

        // A second pass on the same running reboot says nothing new.
        (await Pass(watchdog, hub, ct)).Alarm.Should().BeFalse();
        log.Recorded.Count(l => l.Message.Contains("self-reboot in progress")).Should().Be(1, "said once per distinct sentence");

        // Negative control: the reboot ENDED and the evidence survived it — a person must act, Critical.
        await Set(path, r => r with { Status = InstanceRebootStatus.Failed, CompletedAt = DateTimeOffset.UtcNow, Failure = "the restart did not clear it" },
            r => InstanceRebootStatus.IsTerminal(r.Status));
        var ended = await Pass(watchdog, hub, ct);
        ended.Decision.Should().Be(RebootWatchdogDecision.Suppressed, ended.Detail);
        ended.Alarm.Should().BeTrue(ended.Detail);
        ended.Detail.Should().Contain("a person must act");
        log.Recorded.Should().Contain(l => l.Level == LogLevel.Critical && l.Message.Contains("NOT taken") && l.Message.Contains("rate-limited"));
    }

    /// <summary>
    /// Another reboot is open and progressing (a person's, its restart re-armed a minute ago): the wedge
    /// waits for it — Suppressed, Warning, no alarm. On unfixed code this pass logged the Critical
    /// "NOT taken — a reboot is already in progress" line.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task AnotherRebootInProgress_IsAWarning_NotAnAlarm()
    {
        var ct = TestContext.Current.CancellationToken;
        var (hub, log) = WatchdogHub();
        // The boot reconcile pass re-arms a due Faulted request; let it finish before the request exists.
        await Mesh.ServiceProvider.GetRequiredService<RegistryUpdateReconciler>().BootReconciled
            .DefaultIfEmpty().Timeout(TestTimeouts.Convergence).Await(ct);
        var faultedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var node = new MeshNode("person-8970", InstanceRebootRequest.Namespace)
        {
            Name = "Reboot",
            NodeType = InstanceRebootRequest.NodeType,
            Content = new InstanceRebootRequest
            {
                Reason = "a person's reboot, its restart re-armed",
                RequestedBy = "operator",
                RequestedAt = faultedAt.AddMinutes(-5),
                Status = InstanceRebootStatus.Faulted,
                FaultedAt = faultedAt,
                ProgressAt = faultedAt,
                Failure = "the restart request faulted: the hand-over failed",
                ExecutionWindow = TimeSpan.FromHours(3),
                Steps = InstanceReboot.FreshSteps(),
            },
        };
        await Access.RunAsSystem(() => Mesh.ServiceProvider.GetRequiredService<MeshWeaver.Mesh.Services.IMeshService>().CreateNode(node))
            .Timeout(TestTimeouts.Convergence).Await(ct);

        Wedge(hub);
        var pass = await Pass(new RebootWatchdog(), hub, ct);
        pass.Decision.Should().Be(RebootWatchdogDecision.Suppressed, pass.Detail);
        pass.Detail.Should().Contain("already in progress").And.Contain(node.Path);
        pass.Alarm.Should().BeFalse(pass.Detail);
        log.Recorded.Where(l => l.Level == LogLevel.Critical).Should().BeEmpty("the reboot in progress is the remedy");
        log.Recorded.Should().ContainSingle(l => l.Level == LogLevel.Warning && l.Message.Contains("a reboot is in progress"));
    }

    private sealed record LogLine(LogLevel Level, string Message);

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private ImmutableList<LogLine> recorded = ImmutableList<LogLine>.Empty;

        /// <summary>Every [RebootWatchdog] line recorded so far.</summary>
        public ImmutableList<LogLine> Recorded => System.Threading.Volatile.Read(ref recorded)
            .Where(l => l.Message.Contains("[RebootWatchdog]")).ToImmutableList();

        public ILogger CreateLogger(string categoryName) => new Recorder(this);

        public void Dispose() { }

        private sealed class Recorder(RecordingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => ImmutableInterlocked.Update(ref owner.recorded, l => l.Add(new LogLine(logLevel, formatter(state, exception))));
        }
    }
}
