using System.Reactive.Subjects;
using System.Reactive;
using System;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Issue #7992 — after the mesh-lifetime readers were owned until the IoPool drain, silo stops on the
/// production portals still logged <c>IoPoolSiloTeardown: pool 'Layout' was cancelled with 2
/// subscription(s) still attached</c> (a <c>LayoutAreaHost.BuildInitialization</c> leg and a
/// <c>RenderArea</c> leg) and, at the same stop, <c>pool 'Query' was cancelled with 1 subscription(s)
/// still attached</c> — a <c>MeshQuery</c> fan-in opened at the same instant as the area's init leg
/// (both 321.0 s old), i.e. the query the area's view generator subscribed under its render.
///
/// <para><b>The defect.</b> A layout area's render subscriptions have an owner, the
/// <see cref="LayoutAreaHost"/>, but the host is disposed with its hub, and on a silo every hub lives on
/// past <c>IoPoolSiloTeardown</c>'s cancel of the pools. So every area open at a stop was reported as an
/// unowned leak on BOTH pools. This test reproduces that order on a real mesh: render an area whose view
/// is a live mesh query, dispose the registry while the area is still subscribed, and read the
/// registry's own leak report.</para>
///
/// <para><b>Not vacuous:</b> an UNOWNED control read, opened through the same mesh query, must be named by
/// the same report — so the instrument demonstrably sees pooled query legs here. <b>Negative control,
/// measured:</b> with <c>LayoutAreaHost.ScheduleRenderSubscribe</c> calling the one-argument
/// <c>SubscribeThroughPool</c> again, the report names the area's <c>BuildInitialization</c> leg —
/// <c>Defer&lt;EntityStoreAndUpdates&gt;</c>, the production line's shape — and this test fails. The
/// view's own query was NOT named in that run. The registry cancels its pools in no contracted order
/// (it enumerates a concurrent dictionary), so without the fix whether that leg is caught depends on
/// which pool goes first; in production it was caught mid-teardown, its <c>Switch</c> already disposed.
/// With the fix the render, and the query under it, is released before ANY pool is cancelled, so the
/// last assertion does not depend on that order — but it was not red in the measured negative run.</para>
///
/// <para><b>The data FEED bound to an area (#8430).</b> A control built with <c>BindMarkdown</c> or
/// <c>BindGrid</c> returns at once, and the host subscribes its feed beside the render, not under it. The
/// render legs were owned and the feeds were not, so every open area with bound data was still reported:
/// <c>FeedbackMineFeed.Rows</c>, twice in production, its chain ending in the area's <c>Replay(1)</c>.
/// <see cref="ASiloStop_FindsNoBoundFeedStillAttached_ButStillNamesAnUnownedRead"/> pins that shape.</para>
/// </summary>
public class LayoutRenderReleasedBeforeThePoolCancelTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string PageType = "PoolCancelLayoutProbeType";
    private const string Page = "PoolCancelLayoutProbe";
    private const string Area = "Live";
    private const string BoundArea = "Bound";
    private const string BoundId = "bound-count";
    private const string Query = $"namespace:{TestPartition} scope:children";

    private static TimeSpan Budget => TestTimeouts.Convergence;

    // Named selectors, so the leak line can be asserted to name (or not name) each read.
    private static QueryResultChange<MeshNode> AreaViewRead(QueryResultChange<MeshNode> change) => change;
    private static QueryResultChange<MeshNode> BoundFeedRead(QueryResultChange<MeshNode> change) => change;
    private static QueryResultChange<MeshNode> UnownedControlRead(QueryResultChange<MeshNode> change) => change;

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).AddMeshNodes(
            new MeshNode(PageType)
            {
                HubConfiguration = config => config.AddLayout(layout => layout
                    .WithView<MarkdownControl>(Area,
                        (host, _) => host.Hub.ServiceProvider.GetRequiredService<IMeshService>()
                            .Query<MeshNode>(MeshQueryRequest.FromQuery(Query))
                            .Select(AreaViewRead)
                            .Select(change => Controls.Markdown($"live {change.Items.Count}")))
                    // The control is returned at once and its data arrives through the bound feed, shared the way
                    // the pages share one query between their controls.
                    .WithView(BoundArea,
                        (host, _) => host.Hub.ServiceProvider.GetRequiredService<IMeshService>()
                            .Query<MeshNode>(MeshQueryRequest.FromQuery(Query))
                            .Select(BoundFeedRead)
                            .Replay(1).RefCount()
                            .Select(change => $"bound {change.Items.Count}")
                            .BindMarkdown(BoundId, "", _ => "failed")))
            },
            new MeshNode(Page) { NodeType = PageType });

    /// <summary>The render legs of an open area, and the query its view opened under them, are released first.</summary>
    /// <returns>The test's completion.</returns>
    [Fact]
    public async Task ASiloStop_FindsNoLiveAreaRenderStillAttached_ButStillNamesAnUnownedRead()
    {
        var leaks = await UnownedAtTheStop(Area, stream => stream.GetControlStream(Area)
            .Where(c => c is MarkdownControl).Select(_ => Unit.Default));

        leaks.Should().NotContain(s => s.Contains(nameof(LayoutAreaHost), StringComparison.Ordinal),
            "a layout area's render legs are owned until the IoPool drain, so the registry released them "
            + "before cancelling the Layout pool, although the area's hub outlives it (#7992)");
        leaks.Should().NotContain(s => s.Contains(nameof(AreaViewRead), StringComparison.Ordinal),
            "the query the area's view opened under its render is torn down with that render, before the "
            + "Query pool is cancelled (#7992)");
    }

    /// <summary>The data feed bound to an open area's control is released before the pools are cancelled.</summary>
    /// <returns>The test's completion.</returns>
    [Fact]
    public async Task ASiloStop_FindsNoBoundFeedStillAttached_ButStillNamesAnUnownedRead()
    {
        var leaks = await UnownedAtTheStop(BoundArea, stream => stream
            .GetDataStream<string>(new JsonPointerReference(LayoutAreaReference.GetDataPointer(BoundId)))
            .Where(text => text?.StartsWith("bound ", StringComparison.Ordinal) == true).Select(_ => Unit.Default));

        leaks.Should().NotContain(s => s.Contains(nameof(BoundFeedRead), StringComparison.Ordinal),
            "the feed bound to an area's control is owned until the IoPool drain, like the area's render legs, "
            + "although the area's hub outlives the stop (#8430)");
    }

    /// <summary>
    /// Opens <paramref name="area"/>, waits until <paramref name="live"/> says it is, opens an unowned control read,
    /// stops the pools in the silo's order and returns what the registry reports as unowned.
    /// </summary>
    private async Task<string[]> UnownedAtTheStop(
        string area, Func<ISynchronizationStream<JsonElement>, IObservable<Unit>> live)
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>();
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();

        // A live area: its view is a standing mesh query, so the area's render legs stay attached.
        var stream = GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address(Page), new LayoutAreaReference(area));
        await live(stream).Should().Within(Budget)
            .Emit("precondition: the area rendered its live view", cancellationToken: ct);

        // The control: the same kind of standing mesh query, owned by nobody.
        //
        // 🚨 ATTACHED, not merely subscribed: a pooled subscribe opens its source on a pool thread and the pool
        // names a leg as unowned only once that open has RETURNED. A SECOND query's answer proves nothing about
        // this one — under a loaded runner the control's open was still queued, the report was empty and the
        // precondition failed. Wait on the control's OWN first answer, then on the pools' in-flight count
        // reaching zero, the point at which every setup leaf has released.
        var controlAnswered = new AsyncSubject<Unit>();
        IDisposable control;
        using (access.ImpersonateAsSystem())
            control = meshService.Query<MeshNode>(MeshQueryRequest.FromQuery(Query))
                .Select(UnownedControlRead)
                .Subscribe(_ =>
                {
                    controlAnswered.OnNext(Unit.Default);
                    controlAnswered.OnCompleted();
                }, controlAnswered.OnError);
        try
        {
            await controlAnswered.Should().Within(Budget)
                .Emit("precondition: the unowned control read answered, so it is attached to the Query pool", cancellationToken: ct);
            await registry.WhenDrained(Budget).Should().Within(Budget)
                .Emit("precondition: every pooled subscribe has returned, so the control's open is complete", cancellationToken: ct);

            // The silo's stop: IoPoolSiloTeardown disposes the registry while the mesh — and the area's
            // hub, which owns the area — lives on.
            registry.Dispose();
            await registry.Disposed.Should().Within(Budget)
                .Emit("every pool reported once its cancel returned", cancellationToken: ct);

            var leaks = registry.UnownedLeaks().SelectMany(r => r.Sites).ToArray();
            Output.WriteLine($"unowned at the cancel ({leaks.Length}):\n  " + string.Join("\n  ", leaks));

            leaks.Should().Contain(s => s.Contains(nameof(UnownedControlRead), StringComparison.Ordinal),
                "precondition: the report sees a pooled query leg nobody owns — otherwise its silence about "
                + "the area below would prove nothing");
            return leaks;
        }
        finally
        {
            control.Dispose();
        }
    }
}
