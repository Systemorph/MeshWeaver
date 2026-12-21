using System;
using System.Collections.Generic;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// MeshWeaver#9870 / #9871: a mirror whose <see cref="DataChangeRequest"/> the owner REFUSED for lack of
/// permission logged that refusal as an Error with the stack trace, once per queued change (17 records in
/// 4 ms on the public instance), and raised it as an unclassified <see cref="InvalidOperationException"/>.
/// A refusal the mesh decided is an answer (Doc/Architecture/DenialIsAnAnswer): a Warning, raised as the
/// denial kind views classify. Every other fault keeps its Error.
/// </summary>
public class ARefusedChangeRequestIsADenialNotAnErrorTest
{
    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception)> Records { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Records.Add((logLevel, exception));
    }

    private static DeliveryFailureException Refusal(ErrorType errorType) =>
        new(new DeliveryFailure(
            new MessageDelivery<DataChangeRequest>
            {
                Message = new DataChangeRequest(),
                Sender = new Address("sync/mirror"),
                Target = new Address("Some/Node"),
            },
            "Access denied: user 'reader' lacks Update permission on 'Some/Node'")
        {
            ErrorType = errorType
        });

    /// <summary>The owner's access pipeline refuses with Unauthorized (and Forbidden is the same verdict).</summary>
    [Theory]
    [InlineData(ErrorType.Unauthorized)]
    [InlineData(ErrorType.Forbidden)]
    public void AnAccessRefusal_IsAWarningAndADenial(ErrorType errorType)
    {
        var logger = new RecordingLogger();

        var raised = JsonSynchronizationStream.ReportChangeRequestFault(logger, "stream-1", Refusal(errorType));

        // a view classifies a refused write as a denial
        Assert.IsType<UnauthorizedAccessException>(raised);
        Assert.Contains("lacks Update permission", raised.Message);
        // the owner decided the refusal; it is an answer, not an instance error, and carries no stack
        // (the stack goes to Debug only, so a debugging session still has it)
        Assert.DoesNotContain(logger.Records, r => r.Level >= LogLevel.Error);
        var warning = Assert.Single(logger.Records, r => r.Level == LogLevel.Warning);
        Assert.Null(warning.Exception);
        Assert.Contains(logger.Records, r => r.Level == LogLevel.Debug && r.Exception is DeliveryFailureException);
    }

    /// <summary>NEGATIVE CONTROL: a delivery failure that is not a refusal stays an Error.</summary>
    [Theory]
    [InlineData(ErrorType.NotFound)]
    [InlineData(ErrorType.Unavailable)]
    [InlineData(ErrorType.Exception)]
    public void AnyOtherDeliveryFailure_StaysAnError(ErrorType errorType)
    {
        var logger = new RecordingLogger();

        var raised = JsonSynchronizationStream.ReportChangeRequestFault(logger, "stream-1", Refusal(errorType));

        Assert.IsType<InvalidOperationException>(raised);
        Assert.IsType<DeliveryFailureException>(raised.InnerException);
        Assert.Equal(LogLevel.Error, Assert.Single(logger.Records).Level);
    }

    /// <summary>NEGATIVE CONTROL: a non-delivery fault (a teardown) keeps the wrapping FaultClassifier walks.</summary>
    [Fact]
    public void ATeardown_KeepsItsWrapping()
    {
        var logger = new RecordingLogger();
        var teardown = new ObjectDisposedException("hub", "Hub client/1 was disposed before the response arrived.");

        var raised = JsonSynchronizationStream.ReportChangeRequestFault(logger, "stream-1", teardown);

        Assert.Same(teardown, Assert.IsType<InvalidOperationException>(raised).InnerException);
        Assert.Equal(LogLevel.Error, Assert.Single(logger.Records).Level);
    }
}
