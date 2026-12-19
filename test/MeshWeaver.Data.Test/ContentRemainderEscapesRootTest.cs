using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// 🛡️ Review of #9645: <see cref="DataExtensions.EscapesContentRoot"/> decides, the same on every OS,
/// which content remainders a store that combines them onto its root would resolve OUTSIDE the
/// collection. Pinned here directly because on Linux a drive or UNC remainder is not rooted, so the
/// end-to-end read answers "not found" with or without the guard.
/// </summary>
public class ContentRemainderEscapesRootTest
{
    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("reports/../..")]
    [InlineData("reports\\..\\..")]
    [InlineData("%2e%2e")]
    [InlineData("..%20")]
    [InlineData(".. ")]
    [InlineData("...")]
    [InlineData(". .")]
    [InlineData("reports/.. /secrets")]
    [InlineData("C:")]
    [InlineData("C:\\Windows")]
    [InlineData("c:/Windows")]
    [InlineData("%43%3A%5CWindows")]
    [InlineData("\\\\server\\share")]
    [InlineData("%5C%5Cserver%5Cshare")]
    [InlineData("collection/C:\\Windows")]
    [InlineData("collection/\\\\server\\share")]
    public void ARemainderThatLeavesTheRoot_Escapes(string remainder)
        => DataExtensions.EscapesContentRoot(remainder).Should().BeTrue();

    [Theory]
    [InlineData("readme.md")]
    [InlineData("reports")]
    [InlineData("reports/2024/summary.md")]
    [InlineData("collection@partition/file.md")]
    [InlineData("notes..md")]
    [InlineData(".hidden")]
    [InlineData("my notes.md")]
    [InlineData("v1.. ")]
    [InlineData("2024-01-01T10:00.md")]
    public void AnOrdinaryKey_DoesNotEscape(string remainder)
        => DataExtensions.EscapesContentRoot(remainder).Should().BeFalse();
}
