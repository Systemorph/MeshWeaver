using System;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// MeshWeaver#10132: a hub that is still starting holds a mirror of another hub's data. Every frame
/// reaches the mirror's <c>sync/{id}</c> sub-hub at once, and none may stay parked on the starting
/// hub, where it would count against the deferral cap.
/// </summary>
public class FramesForAMirrorDoNotParkOnItsStartingHubTest(ITestOutputHelper output) : HubTestBase(output)
{
    public record FrameItem(string Id, int Value);

    private const int Changes = 5;

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddData(data => data.AddSource(src => src
                .WithType<FrameItem>(t => t.WithInitialData(
                    _ => Observable.Return(new[] { new FrameItem("one", 0) }.AsEnumerable())))));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .WithTypes(typeof(FrameItem))
            .AddData()
            .WithInitializationGate("test-still-starting", _ => false);

    private static int DeferredDepth(IMessageHub hub)
        => Regex.Matches(hub.GetDisposalDiagnostics(), @"deferred=(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value))
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>
    /// <b>Fail-without:</b> the mirror has every value, and the starting hub holds one parked copy
    /// per frame.
    /// </summary>
    [Fact]
    public async Task EveryFrameReachesTheMirror_AndNoneIsParkedOnTheStartingHub()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = GetHost();
        var client = GetClient();
        var values = new ReplaySubject<int>();
        using var held = client.GetWorkspace()
            .GetRemoteStream<InstanceCollection, CollectionReference>(
                CreateHostAddress(), new CollectionReference(nameof(FrameItem)))
            .Select(change => change.Value?.Instances.Values.OfType<FrameItem>().SingleOrDefault())
            .Where(item => item is not null)
            .Subscribe(item => values.OnNext(item!.Value), values.OnError);

        for (var i = 0; i <= Changes; i++)
        {
            var expected = i;
            if (i > 0)
                host.Post(DataChangeRequest.Update([new FrameItem("one", i)]), o => o.WithTarget(host.Address));
            await values.Where(v => v == expected).Should().Within(TestTimeouts.Convergence)
                .Emit($"the mirror receives value {expected} while its hub is still starting", ct);
        }

        DeferredDepth(client).Should().Be(0, "each frame was handed to its mirror and is finished on this hub");
    }
}
