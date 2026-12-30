using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The pure rules behind <see cref="GitHubSyncConfig.LastContentCommitSha"/> (#9390): which import
/// earns it, and what every later conclusion does to it. The end-to-end half is
/// <c>ASyncedPartitionDoesNotGrowWithoutBoundTest.AHeldRetirement_…</c>.
/// </summary>
public class AContentCommitDescribesTheMeshTest
{
    private static StaticRepoImportResult Result(int preserved, params string[] held) =>
        new("Space", "f", "Imported", 3, preserved) { HeldNodeTypePaths = [.. held] };

    [Fact]
    public void OnlyHeldRetirements_DescribeTheContent()
    {
        GitHubSyncService.HoldsOnlyRetirements(Result(1, "Space/Gadget")).Should().BeTrue();
        GitHubSyncService.HoldsOnlyRetirements(Result(2, "Space/Gadget")).Should().BeFalse(
            "a server-side edit was kept as well, so the commit does not describe the mesh");
        GitHubSyncService.HoldsOnlyRetirements(Result(0)).Should().BeFalse("nothing is held: the baseline advances");
        GitHubSyncService.HoldsOnlyRetirements(Result(1, "Space/Gadget") with { Failed = 1, Outcome = "ImportedWithErrors" })
            .Should().BeFalse("a node did not land");
        GitHubSyncService.HoldsOnlyRetirements(Result(1, "Space/Gadget") with { PruneRefused = true })
            .Should().BeFalse("the mesh keeps more than the held type");
    }

    [Theory]
    [InlineData("Imported", "c2", "c2", null, null)]  // the baseline advanced: it names the content itself
    [InlineData("Imported", null, "c2", "c2", "c2")]  // only a retirement is held
    [InlineData("Skipped", null, "c2", null, "c1")]   // nothing was written
    [InlineData("Held", null, null, null, "c1")]      // no attempt ran
    [InlineData("Imported", null, "c2", null, null)]  // something else was left undone
    [InlineData("Failed", null, "c2", null, null)]
    [InlineData("Declined", null, "c2", null, "c1")]          // held for its floor: nothing was written
    [InlineData("RequirementUnmet", null, "c2", null, "c1")]  // held for a dependency: nothing was written
    public void EveryConclusion_LeavesTheRightContentCommit(
        string outcome, string? seen, string? attempted, string? content, string? expected)
        => GitHubSyncService.ContentCommitAfter("c1", outcome, seen, attempted, content).Should().Be(expected);

    /// <summary>What an older commit must contain before it may be imported in place of a held one
    /// (MeshWeaver#10258). An empty answer means that nothing may be.</summary>
    [Theory]
    [InlineData("a", null, "a", "a")]        // the last attempt is what the mesh holds
    [InlineData("a", "a", "h", "a")]
    [InlineData("a", "c", "h", "a,c")]       // an import of c began to write and did not land whole
    [InlineData("a", null, "h", "")]         // an old record that does not show what was written since
    [InlineData(null, "c", "c", "")]         // nothing ever landed
    public void AnOlderCommit_MustContainEverythingTheMeshWasGiven(
        string? baseline, string? written, string? attempted, string expected)
        => string.Join(",", GitHubSyncService.MustContain(new GitHubSyncConfig
        {
            LastSyncCommitSha = baseline,
            LastWriteCommitSha = written,
            LastAttemptedCommitSha = attempted,
        })).Should().Be(expected);
}
