using Xunit;
using MeshWeaver.Reactive.Assertions;

namespace MeshWeaver.Testing.Xunit.Test;

/// <summary>
/// The because-string contract of the in-house assertion library (#9813): a reason passed WITHOUT
/// becauseArgs is used verbatim, so a raw run log full of JSON braces can be the reason itself and a
/// failing assertion still reports the mismatch and the log. Only a reason WITH becauseArgs is
/// <c>string.Format</c>ted, and then the braces belong in the arguments. Tests such as
/// <c>GateServesTheImagesClosedTypeSetTest</c> embed their run log this way; a change that formatted
/// every reason would turn each of their failures into a <see cref="FormatException"/> that hides
/// the log they were written to show.
/// </summary>
public class BecauseStringContractTest
{
    private const string Log = "{\"$type\":\"MeshNode\",\"path\":\"Widget/Thing\"} {0 not a format item";

    [Fact]
    public void AReasonWithoutArgs_IsVerbatim_EvenWithBraces()
    {
        var failure = Record.Exception(() => ((string?)"boom").Should().BeNull($"the run must not fail; log:\n{Log}"));

        // IsType fails on a FormatException: a brace-bearing reason must never throw one.
        Assert.IsType<AssertionException>(failure).Message.Should()
            .Contain(Log, "the log is the diagnostic the reason carries");
    }

    [Fact]
    public void AReasonWithArgs_IsFormatted_AndTheArgsKeepTheirBraces()
    {
        var failure = Record.Exception(() => 1.Should().Be(0, "nothing is broken; log:\n{0}", Log));

        Assert.IsType<AssertionException>(failure).Message.Should().Contain(Log);
    }
}
