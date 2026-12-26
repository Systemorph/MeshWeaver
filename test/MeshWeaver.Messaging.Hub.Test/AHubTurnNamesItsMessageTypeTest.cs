using System;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// Work a turn starts, also on a pool, can name the message it was started for (MeshWeaver#9672):
/// the turn loop subscribes a handler's cold observable, so its stack names the loop, never the handler.
/// </summary>
public class AHubTurnNamesItsMessageTypeTest(ITestOutputHelper output) : HubTestBase(output)
{
    private sealed record First;
    private sealed record Second;

    private readonly ReplaySubject<(string Where, string? Name)> seen = new();

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => configuration
            .WithTypes(typeof(First), typeof(Second))
            .WithHandler<First>((_, request, ct) =>
            {
                seen.OnNext(("handler", HubTurn.MessageType));
                return Task.Run(() =>
                {
                    seen.OnNext(("pool", HubTurn.MessageType));
                    return request.Processed();
                }, ct);
            })
            .WithHandler<Second>((_, request) =>
            {
                seen.OnNext(("next turn", HubTurn.MessageType));
                return request.Processed();
            });

    [Fact]
    public async Task AHandlerAndItsPoolWork_CarryTheMessageType_AndTheNextTurnItsOwn()
    {
        var host = GetHost();
        var client = GetClient();
        client.Post(new First(), o => o.WithTarget(host.Address));
        client.Post(new Second(), o => o.WithTarget(host.Address));

        var all = await seen.Take(3).ToList().Timeout(20.Seconds()).Await(TestContext.Current.CancellationToken);

        all.Should().Equal([("handler", nameof(First)), ("pool", nameof(First)), ("next turn", nameof(Second))]);
        HubTurn.MessageType.Should().BeNull("the caller's own flow handles no message");
    }
}
