using System;
using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// A removed node's hub ends its streams with a <see cref="StreamErrorEvent"/>. When the viewer has
/// closed the page as well, the refusal of that message has nobody to reach, and it was logged at Error
/// (MeshWeaver#10332). It is recorded at Debug; every other refusal to a sender without a node stays loud.
/// </summary>
public class AStreamErrorBetweenTwoGoneEndsIsDroppedTest
{
    private static readonly Address RemovedNode = new("Globex/content/_Documents/report.docx");
    private static readonly Address ClosedCircuit = new("portal", "closed-circuit");

    private static async Task<(int Loud, ImmutableList<(LogLevel Level, string Message)> Lines)> Answer(
        object message, bool packaged = true, bool senderResolved = true, bool targetUnserved = true,
        ErrorType errorType = ErrorType.NotFound)
    {
        // Packaged as a hub packages it, so the discriminator is the one production writes.
        var payload = packaged
            ? new RawJson(JsonSerializer.Serialize(message, message.GetType())
                .Insert(1, $"\"$type\":\"{message.GetType().Name}\","))
            : message;
        IMessageDelivery delivery = new MessageDelivery<object>(
            RemovedNode, ClosedCircuit, payload, JsonSerializerOptions.Default) with { Id = "d-10332" };
        var logger = new RecordingLogger();
        var loud = 0;

        await RoutingGrain.AnswerNackToSenderWithoutNode(
                new InvalidOperationException("no node"), senderResolved, delivery, errorType, targetUnserved,
                "its OWNER RELEASED the address",
                _ => { loud++; return Observable.Return(Unit.Default); }, logger)
            .Should().Within(TimeSpan.FromSeconds(5)).Emit("either way the NACK leg completes");
        return (loud, logger.Records);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ItIsRecordedOnceAtDebug(bool packaged)
    {
        var (loud, lines) = await Answer(new StreamErrorEvent("s1", "the node was deleted"), packaged);

        loud.Should().Be(0, "neither end of the stream exists any more");
        var line = lines.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Debug);
        line.Message.Should().Contain("d-10332").And.Contain(RemovedNode.ToString()).And.Contain(ClosedCircuit.ToString());
    }

    [Fact]
    public async Task AnyOtherMessage_StaysLoud()
    {
        // A request leaves its sender waiting.
        (await Answer(new UnsubscribeRequest("s1"))).Loud.Should().Be(1);
        // The type counts, never a mention of it inside the payload.
        (await Answer(new StreamEndedEvent(nameof(StreamErrorEvent)))).Loud.Should().Be(1);
    }

    [Fact]
    public async Task ARefusalThatIsNotFinal_OrASenderNobodyCouldResolve_StaysLoud()
    {
        var ended = new StreamErrorEvent("s1", "the node was deleted");
        (await Answer(ended, errorType: ErrorType.ShuttingDown)).Loud.Should().Be(1, "the subscriber may be back");
        (await Answer(ended, targetUnserved: false)).Loud.Should().Be(1, "a live hub gave that answer");
        (await Answer(ended, senderResolved: false)).Loud.Should().Be(1, "no answer says nothing about the node");
    }

    private sealed class RecordingLogger : ILogger
    {
        private ImmutableList<(LogLevel Level, string Message)> records = [];
        public ImmutableList<(LogLevel Level, string Message)> Records => records;
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => System.Reactive.Disposables.Disposable.Empty;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => ImmutableInterlocked.Update(ref records, r => r.Add((logLevel, formatter(state, exception))));
    }
}
