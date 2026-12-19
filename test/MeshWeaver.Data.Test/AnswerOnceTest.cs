using System;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>A request the owner answers through <see cref="AnswerOnceExtensions.AnswerOnce{T}"/>.</summary>
public record AnswerOnceProbeRequest : IRequest<AnswerOnceProbeResponse>;

/// <summary>The answer to <see cref="AnswerOnceProbeRequest"/>.</summary>
public record AnswerOnceProbeResponse(int Value);

/// <summary>
/// #8979 / review on #9145: <see cref="AnswerOnceExtensions.AnswerOnce{T}"/> owes the caller exactly
/// ONE answer however the read ends — including when the owner is disposed WHILE the read is being
/// subscribed (the window between Subscribe and the disposal registration), and when the source
/// throws on Subscribe. A positive control answers with the value.
/// </summary>
public class AnswerOnceTest(ITestOutputHelper output) : HubTestBase(output)
{
    private Func<IMessageHub, IObservable<int>> source = _ => Observable.Return(42);

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration) =>
        base.ConfigureHost(configuration)
            .WithTypes(typeof(AnswerOnceProbeRequest), typeof(AnswerOnceProbeResponse))
            .WithHandler<AnswerOnceProbeRequest>((hub, request) =>
                hub.AnswerOnce(request, source(hub), v => new AnswerOnceProbeResponse(v), nameof(AnswerOnceProbeRequest)));

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration) =>
        base.ConfigureClient(configuration)
            .WithTypes(typeof(AnswerOnceProbeRequest), typeof(AnswerOnceProbeResponse));

    private Task<Notification<IMessageDelivery<AnswerOnceProbeResponse>>> Ask()
    {
        GetHost();
        return GetClient().Observe(new AnswerOnceProbeRequest(), o => o.WithTarget(CreateHostAddress()))
            .Materialize()
            .Should().Within(10.Seconds()).Match(n => n.Kind != NotificationKind.OnCompleted, "the caller is answered");
    }

    [HubFact]
    public async Task AValue_IsTheAnswer()
    {
        var n = await Ask();
        n.Kind.Should().Be(NotificationKind.OnNext);
        n.Value!.Message.Value.Should().Be(42);
    }

    /// <summary>The owner is disposed while the read is being SUBSCRIBED: still answered, ShuttingDown.</summary>
    [HubFact]
    public async Task OwnerDisposedDuringSubscribe_AnswersShuttingDown()
    {
        source = hub => Observable.Create<int>(_ =>
        {
            hub.Dispose();
            return Disposable.Empty;
        });
        var n = await Ask();
        n.Kind.Should().Be(NotificationKind.OnError);
        n.Exception.Should().BeOfType<DeliveryFailureException>()
            .Which.Failure.ErrorType.Should().Be(ErrorType.ShuttingDown);
    }

    /// <summary>A source that throws on Subscribe is answered with a failure, not left to the timeout.</summary>
    [HubFact]
    public async Task ASourceThatThrowsOnSubscribe_IsAnsweredWithAFailure()
    {
        source = _ => Observable.Create<int>((Func<IObserver<int>, IDisposable>)(_ => throw new InvalidOperationException("probe subscribe failed")));
        var n = await Ask();
        n.Kind.Should().Be(NotificationKind.OnError);
        n.Exception.Should().BeOfType<DeliveryFailureException>();
    }

    /// <summary>A read that completes empty is answered with a failure, never silence.</summary>
    [HubFact]
    public async Task AnEmptyRead_IsAnsweredWithAFailure()
    {
        source = _ => Observable.Empty<int>();
        var n = await Ask();
        n.Kind.Should().Be(NotificationKind.OnError);
    }
}
