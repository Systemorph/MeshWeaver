using System;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// A stalled <see cref="LayoutAreaHost"/> disposal names the AREA and the cleanup that blocks it (#9554).
///
/// <para><b>The reading.</b> On 2026-12-16 the disposal watchdog logged ~38,000 7313/7314 lines on two
/// instances, every one ending in <c>DisposingRegistrant(TrackedCompositeDisposable → entry 2/11:
/// MeshWeaver.Layout.Composition.LayoutAreaHost, 119987ms)</c>: the synchronization stream's composite
/// named its entry (#8810), but the entry was the whole layout-area host, and nothing said which of its
/// registrations was waiting. The host now reports its running entry the same way the composite does,
/// and the composite's report recurses into it.</para>
/// </summary>
public class LayoutAreaHostNamesItsBlockingEntryTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string ProbeView = nameof(ProbeView);
    private const string BlockedArea = ProbeView + "/issue9554";

    private readonly ReplaySubject<LayoutAreaHost> renderedHost = new(1);
    private ISynchronizationStream<EntityStore>? areaStream;

    private UiControl RenderProbe(LayoutAreaHost host, RenderingContext ctx)
    {
        renderedHost.OnNext(host);
        return Controls.Html("probe");
    }

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddLayout(layout => layout.WithView(ProbeView, RenderProbe));

    private async Task<LayoutAreaHost> RenderProbeAreaAsync()
    {
        areaStream = GetHost().GetWorkspace().GetStream(new LayoutAreaReference(ProbeView));
        await areaStream!.GetControlStream(ProbeView)
            .Should().Within(10.Seconds()).Match(c => c is not null,
                cancellationToken: TestContext.Current.CancellationToken);
        return await renderedHost.Should().Within(10.Seconds())
            .Emit(cancellationToken: TestContext.Current.CancellationToken);
    }

    // A method group, so the report can name it: the delegate is what a reader opens.
    private sealed class Parker
    {
        private int entered;
        private int release;
        public bool Entered => Volatile.Read(ref entered) == 1;
        public void Release() => Volatile.Write(ref release, 1);
        public void ParkUntilReleased()
        {
            Volatile.Write(ref entered, 1);
            SpinWait.SpinUntil(() => Volatile.Read(ref release) == 1, TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// The host's teardown is parked inside one area's cleanup. Its report names that area, the entry's
    /// position and the cleanup delegate; a composite holding the host (the sync hub's registrant)
    /// recurses into it; and once the teardown finishes there is nothing left to report.
    /// </summary>
    [HubFact]
    public async Task AHostParkedInAnAreaCleanup_NamesTheAreaAndTheDelegate_ThroughTheComposite()
    {
        var host = await RenderProbeAreaAsync();
        host.Should().BeAssignableTo<IReportsRunningDisposal>(
            "a 7314 verdict can only name what blocks a host's disposal if the host says what it is disposing (#9554)");
        var reporting = (IReportsRunningDisposal)host;

        var parker = new Parker();
        host.RegisterForDisposal(BlockedArea, Disposable.Create(parker.ParkUntilReleased));

        // The sync hub registers the stream's lifetime as ONE tracked composite holding the host.
        var composite = new TrackedCompositeDisposable(Disposable.Empty, host);

        var teardownOutcome = new AsyncSubject<Exception?>();
        var teardown = new Thread(() =>
        {
            Exception? fault = null;
            try { composite.Dispose(); }
            catch (Exception ex) { fault = ex; }
            teardownOutcome.OnNext(fault);
            teardownOutcome.OnCompleted();
        }) { IsBackground = true, Name = "issue9554-teardown" };

        string? hostReport, compositeReport;
        try
        {
            teardown.Start();
            SpinWait.SpinUntil(() => parker.Entered, TimeSpan.FromSeconds(10))
                .Should().BeTrue("the teardown must reach the parked cleanup for this test to measure anything");
            hostReport = reporting.DescribeRunningEntry();
            compositeReport = composite.DescribeRunningEntry();
        }
        finally
        {
            parker.Release();
        }

        hostReport.Should().NotBeNull("the host is disposing an entry right now");
        hostReport!.Should().Contain($"area '{BlockedArea}'", "the area is what a reader looks up first");
        hostReport.Should().Contain($"{nameof(Parker)}.{nameof(Parker.ParkUntilReleased)}", "the cleanup delegate is what a reader opens");
        hostReport.Should().MatchRegex(@"entry \d+/\d+: ", "the position says how far the drain got");

        compositeReport.Should().NotBeNull();
        compositeReport!.Should().Contain("entry 2/2: MeshWeaver.Layout.Composition.LayoutAreaHost");
        compositeReport.Should().Contain($"→ area '{BlockedArea}'",
            "the sync hub's verdict recurses into the host — the line production stopped at");

        var outcome = await teardownOutcome.Should().Within(10.Seconds())
            .Emit(cancellationToken: TestContext.Current.CancellationToken);
        outcome.Should().BeNull("naming the running entry must not change what the drain does");
        reporting.DescribeRunningEntry().Should().BeNull("nothing is being disposed once the teardown finished");
    }
}
