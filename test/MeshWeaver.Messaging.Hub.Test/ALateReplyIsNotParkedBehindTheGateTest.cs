using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// MeshWeaver#10132: a reply whose asker has stopped waiting must not be parked behind the hub's
/// initialization gates.
///
/// <para>Measured on a starting NodeType hub: 510 of the 512 parked deliveries were
/// <c>GetDataResponse</c>. A reply to a request made with <c>hub.Observe</c> passes the gate while
/// its callback is registered. When the caller had already let go, the same reply was parked,
/// although it has nothing left to do: once the gate opens it finds no callback and ends there.
/// Enough of them filled the deferral cap, and the hub then refused real requests.</para>
/// </summary>
public class ALateReplyIsNotParkedBehindTheGateTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string Gate = "test-gate";

    /// <summary>Mirror of the internal <c>MessageService.MaxDeferredMessages</c>.</summary>
    private const int Cap = 512;

    /// <summary>Asked by the starting hub; answered only on <see cref="AnswerAll"/>.</summary>
    private record Question(int N, bool ForAHandler = false) : IRequest<Reply>;

    private record Reply(int N);

    /// <summary>A reply the starting hub has a handler for.</summary>
    private record HandledReply(int N) : Reply(N);

    /// <summary>Tells the other hub to answer every question it holds, then to send <see cref="Plain"/>.</summary>
    private record AnswerAll;

    /// <summary>Waits for the gate.</summary>
    private record Plain;

    /// <summary>A request that waits for the gate and is then answered.</summary>
    private record Ask : IRequest<Answer>;

    private record Answer;

    private readonly ReplaySubject<int> handledReplies = new();

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => configuration
            .WithTypes(typeof(Question), typeof(Reply), typeof(HandledReply), typeof(AnswerAll), typeof(Plain), typeof(Ask), typeof(Answer))
            .WithInitializationGate(Gate, _ => false)
            .WithHandler<HandledReply>((_, delivery) =>
            {
                handledReplies.OnNext(delivery.Message.N);
                return delivery.Processed();
            })
            .WithHandler<Plain>((_, delivery) => delivery.Processed())
            .WithHandler<Ask>((hub, delivery) =>
            {
                hub.Post(new Answer(), o => o.ResponseFor(delivery));
                return delivery.Processed();
            });

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
    {
        // Touched only by this hub's own turns, which run one at a time.
        var held = ImmutableList<IMessageDelivery<Question>>.Empty;
        return configuration
            .WithTypes(typeof(Question), typeof(Reply), typeof(HandledReply), typeof(AnswerAll), typeof(Plain), typeof(Ask), typeof(Answer))
            .WithHandler<Question>((_, delivery) =>
            {
                held = held.Add(delivery);
                return delivery.Processed();
            })
            .WithHandler<AnswerAll>((hub, delivery) =>
            {
                foreach (var question in held)
                    hub.Post(question.Message.ForAHandler ? new HandledReply(question.Message.N) : new Reply(question.Message.N),
                        o => o.ResponseFor(question));
                hub.Post(new Plain(), o => o.WithTarget(delivery.Sender));
                return delivery.Processed();
            });
    }

    private static int DeferredDepth(IMessageHub hub)
        => Regex.Matches(hub.GetDisposalDiagnostics(), @"deferred=(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value))
            .DefaultIfEmpty(0)
            .Max();

    private static async Task WaitForDepth(IMessageHub hub, int depth)
        => await Observable.Interval(TestTimeouts.Quick / 100)
            .StartWith(0L)
            .Select(_ => DeferredDepth(hub))
            .Where(current => current >= depth)
            .Take(1)
            .Timeout(TestTimeouts.Quick)
            .Await(TestContext.Current.CancellationToken);

    /// <summary>
    /// More late replies than the cap holds, then one request. The request must wait for the gate and
    /// be answered when it opens.
    ///
    /// <para><b>Fail-without:</b> the late replies fill the cap, and the request is refused with
    /// <c>Unavailable</c>.</para>
    /// </summary>
    [Fact]
    public async Task LateReplies_DoNotUseUpTheCap_AndARequestIsAnsweredWhenTheGateOpens()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = GetHost();
        var client = GetClient();
        for (var i = 0; i < Cap + 50; i++)
            host.Observe<Reply>(new Question(i), o => o.WithTarget(client.Address))
                .Subscribe(_ => { })
                .Dispose();
        host.Post(new AnswerAll(), o => o.WithTarget(client.Address));

        // Sent after every reply, so once it is parked all the replies have had their turn.
        await WaitForDepth(host, 1);
        DeferredDepth(host).Should().Be(1, "only the plain message waits for the gate; no reply does");

        var answer = new ReplaySubject<Answer>();
        using var asked = host.Observe<Answer>(new Ask(), o => o.WithTarget(host.Address))
            .Subscribe(d => answer.OnNext(d.Message), answer.OnError);
        await WaitForDepth(host, 2);

        host.OpenGate(Gate).Should().BeTrue();
        await answer.Should().Within(TestTimeouts.Quick)
            .Emit("the request was parked, not refused, and the gate is open", ct);
    }

    /// <summary>
    /// The other side of the rule: a reply that still has something to do waits for the gate. That is
    /// one the hub has a handler for, whether its asker let go or never registered a callback.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplyWithAHandler_StillWaitsForTheGate(bool askedWithObserve)
    {
        var ct = TestContext.Current.CancellationToken;
        var host = GetHost();
        var client = GetClient();
        if (askedWithObserve)
            host.Observe<Reply>(new Question(7, true), o => o.WithTarget(client.Address)).Subscribe(_ => { }).Dispose();
        else
            host.Post(new Question(7, true), o => o.WithTarget(client.Address));
        host.Post(new AnswerAll(), o => o.WithTarget(client.Address));

        await WaitForDepth(host, 2);
        DeferredDepth(host).Should().Be(2, "the reply and the plain message both wait for the gate");

        host.OpenGate(Gate).Should().BeTrue();
        await handledReplies.Where(n => n == 7).Should().Within(TestTimeouts.Quick)
            .Emit("the handler sees the reply once the gate is open", ct);
    }

    /// <summary>
    /// A handler added to the running hub counts like a configured one, in every form the hub offers
    /// (MeshWeaver#10408): dispatch reaches it, so its reply must wait. Once it is removed, the next
    /// late reply of that type ends at the gate again.
    ///
    /// <para><b>Fail-without:</b> only the configured handlers are asked, and the reply is lost.</para>
    /// </summary>
    [Theory]
    [InlineData("typed")]
    [InlineData("by type")]
    [InlineData("inherited")]
    [InlineData("base type")]
    [InlineData("every message")]
    public async Task AReplyWithAHandlerAddedAtRunTime_StillWaitsForTheGate(string form)
    {
        var ct = TestContext.Current.CancellationToken;
        var host = GetHost();
        var client = GetClient();
        var taken = new ReplaySubject<int>();
        IMessageDelivery Take(IMessageDelivery delivery)
        {
            if (delivery.Message is Reply reply) taken.OnNext(reply.N);
            return delivery;
        }
        IDisposable Register() => form switch
        {
            "typed" => host.Register<Reply>(delivery => Take(delivery)),
            "by type" => host.Register(typeof(Reply), (delivery, _) => Observable.Return(Take(delivery))),
            "inherited" => host.RegisterInherited<Reply>(delivery => Take(delivery)),
            "base type" => host.Register<object>(delivery => Take(delivery)),
            _ => host.Register(Take),
        };
        void AskAndLetGo(int n)
        {
            host.Observe<Reply>(new Question(n), o => o.WithTarget(client.Address)).Subscribe(_ => { }).Dispose();
            host.Post(new AnswerAll(), o => o.WithTarget(client.Address));
        }

        // Removed again before the first reply: that reply has no handler and ends at the gate.
        Register().Dispose();
        AskAndLetGo(1);
        await WaitForDepth(host, 1);
        DeferredDepth(host).Should().Be(1, "a removed handler takes nothing; only the plain message waits");

        // The other hub answers every question it holds, so the first one is answered twice.
        using var handler = Register();
        AskAndLetGo(7);
        await WaitForDepth(host, 4);
        DeferredDepth(host).Should().Be(4, "both replies and both plain messages wait");

        host.OpenGate(Gate).Should().BeTrue();
        await taken.Where(n => n == 7).Should().Within(TestTimeouts.Quick)
            .Emit("the handler sees the reply once the gate is open", ct);
    }

    /// <summary>
    /// A reply to a plain <c>Post</c> waits even without a handler: whoever posted may still start to
    /// observe the request.
    /// </summary>
    [Fact]
    public async Task AReplyToAPlainPost_StillWaitsForTheGate()
    {
        var host = GetHost();
        var client = GetClient();
        host.Post(new Question(7), o => o.WithTarget(client.Address));
        host.Post(new AnswerAll(), o => o.WithTarget(client.Address));

        await WaitForDepth(host, 2);
        DeferredDepth(host).Should().Be(2, "the reply and the plain message both wait for the gate");
    }
}
