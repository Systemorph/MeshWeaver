using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 A package installed from the registry whose update waits for the platform lands with the roll,
/// exactly like a git sync declined for a floor. The assembler read only the sync half, so dependents
/// were composed at their newest beside dependencies at their old installed version, and the unmet
/// <c>requires</c> read as Reds of the candidate (2026-12-22, nine of thirteen).
/// </summary>
public sealed class ComboVerifiesAHeldPackageAtWhatTheRollLandsTest : IDisposable
{
    private const string Repo = "https://github.com/Systemorph/ComboFixture";
    private static readonly string InstalledCommit = new('1', 40);
    private static readonly string ReleasedCommit = new('2', 40);
    private static readonly string HeadCommit = new('3', 40);
    private const string InstalledVersion = "aaaaaaaaaaaaaaaa";

    private readonly string workRoot = Path.Combine(
        Path.GetTempPath(), $"combo-held-{Guid.NewGuid():N}"[..33]);

    public void Dispose()
    {
        if (Directory.Exists(workRoot))
            Directory.Delete(workRoot, recursive: true);
    }

    [Fact]
    public async Task AHeldPackage_IsVerifiedAtTheNewest_WhenTheCandidateMeetsTheFloor()
    {
        var module = await Assemble("4.0.200", heldFloor: "4.0.150", headFloor: "4.0.150");

        module.ResolvedCommit.Should().Be(HeadCommit);
        module.Pin.Should().Be(MaterializationPin.Moving);
    }

    [Theory]
    [InlineData("4.0.140")] // below the held floor: the roll keeps holding it
    [InlineData(null)]      // candidate unknown: never guessed
    public async Task AHeldPackage_StaysAtTheInstalledCommit_WhenTheCandidateDoesNotMeetTheFloor(
        string? candidate)
    {
        var module = await Assemble(candidate, heldFloor: "4.0.150", headFloor: "4.0.150");

        module.ResolvedCommit.Should().Be(InstalledCommit);
        module.Pin.Should().Be(MaterializationPin.ExactCommit);
    }

    /// <summary>The head moved past the candidate, while the registry still serves the held release.</summary>
    [Fact]
    public async Task AHeadAboveTheCandidate_IsVerifiedAtTheReleaseTheHoldNames()
    {
        var module = await Assemble("4.0.200", heldFloor: "4.0.150", headFloor: "4.0.201");

        module.Status.Should().Be(ModuleAssemblyStatus.Materialized, module.Error ?? "");
        module.RequestedRef.Should().Be("Widget/v4.3.1");
        module.ResolvedCommit.Should().Be(ReleasedCommit);
        Directory.EnumerateFiles(workRoot, "index.json", SearchOption.AllDirectories)
            .Select(File.ReadAllText).Should().ContainSingle()
            .Which.Should().Contain("4.0.150");
    }

    /// <summary>A release that cannot be read is a named failure, never the head and never the
    /// installed version passed off as what lands.</summary>
    [Fact]
    public async Task AReleaseThatCannotBeRead_FailsTheModuleByName()
    {
        var module = await Assemble("4.0.200", heldFloor: "4.0.150", headFloor: "4.0.201", tagExists: false);

        module.Status.Should().Be(ModuleAssemblyStatus.Failed);
        module.Error.Should().Contain("Widget/v4.3.1");
    }

    /// <summary>A sync declined for a floor names no release, so the installed commit stays.</summary>
    [Fact]
    public async Task ADeclinedSyncWhoseHeadIsAboveTheCandidate_LeavesTheInstalledCommitVerified()
    {
        var module = await Assemble("4.0.200", heldFloor: "4.0.150", headFloor: "4.0.201", gitSynced: true);

        module.Status.Should().Be(ModuleAssemblyStatus.Materialized, module.Error ?? "");
        module.ResolvedCommit.Should().Be(InstalledCommit);
        module.Pin.Should().Be(MaterializationPin.ExactCommit);
        // What was written is the installed tree, not the refused head.
        Directory.EnumerateFiles(workRoot, "index.json", SearchOption.AllDirectories)
            .Select(File.ReadAllText).Should().ContainSingle()
            .Which.Should().Contain("4.0.100");
    }

    /// <summary>A head that declares no floor holds nothing: it is what the roll lands.</summary>
    [Fact]
    public async Task AHeadWithoutADeclaredFloor_IsVerifiedAtTheHead()
    {
        var module = await Assemble("4.0.200", heldFloor: "4.0.150", headFloor: "");

        module.ResolvedCommit.Should().Be(HeadCommit);
    }

    /// <summary>A hold for another reason says nothing about the platform.</summary>
    [Fact]
    public async Task AHoldThatIsNotAPlatformFloor_LeavesTheInstalledCommit()
    {
        var module = await Assemble("4.0.200", heldFloor: null, headFloor: "4.0.150");

        module.ResolvedCommit.Should().Be(InstalledCommit);
    }

    [Fact]
    public void TheFloorIsReadBackFromTheSentenceTheGateWrites()
    {
        var verdict = PlatformFloor.Evaluate("4.0.150", "4.0.100");
        var sentence = PackagePlatformFloorGate.HeldSentence(
            new PackageManifest { Id = "Widget", Version = "4.3.1" }, verdict);

        PackagePlatformFloorGate.HeldFloorOf(sentence).Should().Be("4.0.150");
        PackagePlatformFloorGate.HeldVersionOf(sentence).Should().Be("4.3.1");
        PackagePlatformFloorGate.HeldVersionOf(sentence.Replace("4.3.1", "0a8ac47d9dee326f")).Should().BeNull();
        PackagePlatformFloorGate.HeldVersionOf(null).Should().BeNull();
        PackagePlatformFloorGate.HeldFloorOf("held: 4.3.1 is kept by its sync source").Should().BeNull();
        PackagePlatformFloorGate.HeldFloorOf(null).Should().BeNull();
    }

    private async Task<ModuleAssembly> Assemble(
        string? candidate, string? heldFloor, string headFloor, bool gitSynced = false,
        bool tagExists = true)
    {
        RepoSnapshot Tree(string gitRef, string? subdirectory)
        {
            var installed = gitRef == InstalledCommit;
            var released = gitRef == "Widget/v4.3.1";
            var prefix = subdirectory is null ? "Widget/" : "";
            return new RepoSnapshot(installed ? InstalledCommit : released ? ReleasedCommit : HeadCommit,
            [
                new RepoFile($"{prefix}index.json", $$"""
                    { "id": "Widget", "nodeType": "Space", "name": "Widget",
                      "content": { "minMeshVersion": "{{(installed ? "4.0.100" : released ? "4.0.150" : headFloor)}}" } }
                    """),
                new RepoFile($"{prefix}{ModuleManifest.FileName}", $$"""
                    { "module": "Widget", "moduleVersion": "{{(installed ? InstalledVersion : "bbbbbbbbbbbbbbbb")}}", "version": "1.0.0", "files": {} }
                    """),
            ]);
        }

        var assembler = new InstanceComboAssembler(
            (_, gitRef, subdirectory, _) => !tagExists && gitRef.Contains("/v")
                ? Observable.Throw<RepoSnapshot>(new InvalidOperationException("no such ref"))
                : Observable.Return(Tree(gitRef, subdirectory)),
            IoPool.Unbounded,
            new ComboAssemblyOptions { DefaultSourceRepository = Repo, CandidatePlatform = candidate });
        var combo = new InstanceCombo
        {
            ReadAt = DateTimeOffset.UtcNow,
            Modules =
            [
                gitSynced
                    ? new ModuleCoordinate
                    {
                        ModuleId = "Widget",
                        GitSync = new GitSyncCoordinate
                        {
                            ConfigPath = "Widget/_GitSync",
                            RepositoryUrl = Repo,
                            Branch = "main",
                            Subdirectory = "Widget",
                            LastSyncCommitSha = InstalledCommit,
                            DeclinedCommitSha = HeadCommit,
                            DeclinedFloor = heldFloor,
                        },
                    }
                    : new ModuleCoordinate
                    {
                        ModuleId = "Widget",
                        Package = new PackageCoordinate
                        {
                            PackageId = "Widget",
                            SourceName = "Plugins",
                            Version = "4.2.0",
                            ModuleVersion = InstalledVersion,
                            InstalledFromRef = InstalledCommit,
                            HeldUpdate = heldFloor is null
                                ? "held: 4.3.1 is kept by its sync source"
                                : $"held: 4.3.1 needs platform ≥ {heldFloor}, running 4.0.100 — updates when the platform rolls",
                        },
                    },
            ],
        };
        var report = await assembler.Assemble(combo, workRoot)
            .Timeout(TimeSpan.FromSeconds(60))
            .Await(TestContext.Current.CancellationToken);
        return report.Modules.Single();
    }
}
