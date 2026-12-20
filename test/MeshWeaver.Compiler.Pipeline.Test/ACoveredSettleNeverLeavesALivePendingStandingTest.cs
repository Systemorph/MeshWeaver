using MeshWeaver.Graph.Configuration;
using Xunit;
using static MeshWeaver.Graph.Configuration.NodeTypeCompilationHelpers;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// MeshWeaver#9793: after the adoption gate completes with no answer, the covered settle asks the
/// registry again. Before this, a NOT-covered answer (a write between the wait and the re-ask) and an
/// own stream that completed with no record both left the Pending standing — the #9725 exhaustion
/// shape. On a live hub the first such answer takes the gate again; a second one, or a hub going down,
/// stands for the watchdog.
/// </summary>
public class ACoveredSettleNeverLeavesALivePendingStandingTest
{
    [Fact]
    public void ACoveredRecordThatSettled_IsSettled()
        => NextStepAfterCoveredSettle(covered: true, settled: true, shuttingDown: false, alreadyRejudged: false)
            .Should().Be(CoveredSettleStep.Settled);

    [Fact]
    public void ANotCoveredAnswerOnALiveHub_TakesTheGateAgain()
        => NextStepAfterCoveredSettle(covered: false, settled: false, shuttingDown: false, alreadyRejudged: false)
            .Should().Be(CoveredSettleStep.Rejudge,
                "the re-ask exists because the wait's emptiness is not a covering decision; a live uncovered "
                + "type left Pending walks into the same empty completion on every watchdog raise");

    [Fact]
    public void AnOwnStreamThatCompletedWithoutARecord_TakesTheGateAgain()
        => NextStepAfterCoveredSettle(covered: null, settled: false, shuttingDown: false, alreadyRejudged: false)
            .Should().Be(CoveredSettleStep.Rejudge, "no answer is never a silent end of the Pending");

    [Fact]
    public void ASecondNotCoveredAnswer_Stands_SoContradictingReadsCannotLoop()
        => NextStepAfterCoveredSettle(covered: false, settled: false, shuttingDown: false, alreadyRejudged: true)
            .Should().Be(CoveredSettleStep.Stand);

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public void AHubGoingDown_Stands(bool? covered, bool settled)
        => NextStepAfterCoveredSettle(covered, settled, shuttingDown: true, alreadyRejudged: false)
            .Should().Be(CoveredSettleStep.Stand);

    [Fact]
    public void ACoveredRecordNamingNoUsableBuild_Stands_NotSettledOnTheLedgersWord()
        => NextStepAfterCoveredSettle(covered: true, settled: false, shuttingDown: false, alreadyRejudged: false)
            .Should().Be(CoveredSettleStep.Stand);
}
