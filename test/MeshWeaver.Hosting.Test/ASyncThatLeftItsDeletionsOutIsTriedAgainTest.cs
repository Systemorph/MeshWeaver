using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A pass that deleted nothing because the partition's node list had gaps must not count as "at this
/// commit": every later trigger would skip the commit, and the deletions would never happen (MeshWeaver#10356).
/// </summary>
public class ASyncThatLeftItsDeletionsOutIsTriedAgainTest
{
    [Theory]
    [InlineData("Imported")]
    [InlineData(StaticRepoImporter.RetiredOutcome)]
    public void TheCommitStaysOpen_AndTheNoteSaysWhy(string outcome)
    {
        var whole = new StaticRepoImportResult("Space", "f", outcome);
        GitHubSyncService.MayAdvanceBaseline(whole).Should().BeTrue("the control: nothing was left out");
        GitHubSyncService.PartitionListNote(whole).Should().BeNull();

        var inPart = whole with { PruneRefused = true, PartitionListGap = "no answer from a provider" };
        GitHubSyncService.MayAdvanceBaseline(inPart).Should().BeFalse();
        inPart.VerdictIsFinal.Should().BeFalse("the next trigger may try the same commit");
        inPart.Converged.Should().BeFalse("the import marker must not let the next pass skip");
        GitHubSyncService.PartitionListNote(inPart).Should().Contain("no answer from a provider");
        GitHubSyncService.RetiredNote(inPart).Should().BeNull("nothing was retired on this pass");
    }
}
