using System;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// A delivery-pipeline step that faults on the delivery's own turn answers the sender. The fault used to
/// reach only the pump, which logged it, and the sender waited out its whole request budget.
/// </summary>
public class PipelineStepFaultIsAnsweredTest(ITestOutputHelper output) : HubTestBase(output)
{
    private record StepRequest(string Fault) : IRequest<StepResponse>;

    private record StepResponse;

    private static readonly Address Host = new("step-fault-host", "1");
    private static readonly Address Client = new("step-fault-client", "1");

    private static Exception FaultFor(string fault) => fault.EndsWith("stopping", StringComparison.Ordinal)
        ? new HubDisposingException(Host, "the step's machinery")
        : fault.EndsWith("unreadable", StringComparison.Ordinal)
            ? new UnreadableFault()
            : new InvalidOperationException("the step is broken");

    /// <summary>A fault that faults again when it is read, by the answer or by the logger.</summary>
    private sealed class UnreadableFault : Exception
    {
        public override string Message => throw new InvalidOperationException("the message cannot be read");
        public override string ToString() => throw new InvalidOperationException("the fault cannot be printed");
    }

    private static MessageHubConfiguration Types(MessageHubConfiguration c) => c
        .WithPostingIdentity(PostingIdentity.System)
        .WithTypes(typeof(StepRequest), typeof(StepResponse));

    /// <summary>Thrown and signalled faults, for a hub that is stopping and for one that is not.</summary>
    [Theory]
    [InlineData("throw:stopping", ErrorType.ShuttingDown)]
    [InlineData("signal:stopping", ErrorType.ShuttingDown)]
    [InlineData("throw:broken", ErrorType.Unknown)]
    [InlineData("signal:broken", ErrorType.Unknown)]
    [InlineData("throw:unreadable", ErrorType.Unknown)]
    [InlineData("signal:unreadable", ErrorType.Unknown)]
    public async Task TheSenderIsAnswered_AndTheHubGoesOn(string fault, ErrorType expected)
    {
        Mesh.GetHostedHub(Host, c => Types(c)
            .AddDeliveryPipeline(p => p.AddPipeline((delivery, ct, next) => delivery.Message switch
            {
                StepRequest { Fault: var f } when f.StartsWith("throw", StringComparison.Ordinal) => throw FaultFor(f),
                StepRequest { Fault: var f } when f.StartsWith("signal", StringComparison.Ordinal) =>
                    Observable.Throw<IMessageDelivery>(FaultFor(f)),
                _ => next.Invoke(delivery, ct)
            }))
            .WithHandler<StepRequest>((hub, request) =>
            {
                hub.Post(new StepResponse(), o => o.ResponseFor(request));
                return request.Processed();
            }), HostedHubCreation.Always).Should().NotBeNull();
        var client = Mesh.GetHostedHub(Client, Types, HostedHubCreation.Always);

        IObservable<string> Ask(string what) => (client ?? throw new InvalidOperationException("no client hub"))
            .Observe<StepResponse>(new StepRequest(what), o => o.WithTarget(Host))
            .Take(1)
            .Select(_ => "answered")
            .Catch((Exception ex) => Observable.Return(ex is DeliveryFailureException failure
                ? $"nack:{failure.Failure.ErrorType}"
                : $"error:{ex.GetType().Name}"));

        (await Ask(fault).Should().Within(TestTimeouts.Convergence).Emit("a faulting step is an answer, not a silence"))
            .Should().Be($"nack:{expected}");
        (await Ask("none").Should().Within(TestTimeouts.Convergence).Emit("the pump goes on with the next delivery"))
            .Should().Be("answered");
    }
}
