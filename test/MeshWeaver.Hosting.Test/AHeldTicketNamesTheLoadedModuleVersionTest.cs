using System.Collections.Generic;
using System.Collections.Immutable;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 A held package update reports the version that KEEPS RUNNING from the module this process
/// LOADED, not from the install record (Systemorph/Memex#1312).
///
/// <para><b>The incident.</b> On the public instance (2026-12-08) the control item for a held AI
/// update said <c>installedVersion 1.36.9</c> and "until then AI 1.36.9 keeps running"; the install
/// record <c>Plugins/AI</c> said version 4.5.2 (releasedVersion 1.36.9, stale since a renumbering);
/// and every pod logged <c>[ModuleLoad] MeshWeaver.AI</c> at 4.5.4 — a live module reload had moved
/// the module and, by design, left the record alone. Anyone reading the ticket concluded the instance
/// ran a four-day-old AI.</para>
///
/// <para><b>The rule pinned here.</b> <see cref="PackagePlatformFloorGate.Ticket(PackageManifest,
/// PackageManifest, PlatformFloorVerdict, string?)"/> names the loaded module's version
/// (read by <see cref="ModuleActivationStatus.RunningVersion"/> — the head's version when the head is
/// loaded, the previous generation's when that is) in both <c>installedVersion</c> and the "keeps
/// running" clause, and falls back to the record only when nothing loaded can be named.</para>
/// </summary>
public class AHeldTicketNamesTheLoadedModuleVersionTest
{
    private const string Module = "MeshWeaver.AI";

    private static readonly ModuleActivationList Activation = new()
    {
        Entries =
        [
            new ModuleActivationEntry
            {
                Name = Module,
                Directory = "MeshWeaver.AI@g454",
                Version = "4.5.4",
                PreviousDirectory = "MeshWeaver.AI@g452",
                PreviousVersion = "4.5.2",
            },
        ],
    };

    private static PackageManifest Record() => new()
    {
        Id = "AI",
        Version = "4.5.2",
        ReleasedVersion = "1.36.9",
        ModuleVersion = "a636f90cd6155a66",
        Module = Module,
    };

    private static PackageManifest Candidate() => new()
    {
        Id = "AI",
        ReleasedVersion = "4.5.5",
        MinMeshVersion = "4.0.15172",
    };

    private static PlatformFloorVerdict Held() => PlatformFloor.Evaluate("4.0.15172", "4.0.15170");

    [Fact]
    public void TheLoadedHeadGeneration_IsWhatKeepsRunning()
    {
        var loaded = ModuleActivationStatus.RunningVersion(
            Module, Activation, new Dictionary<string, string> { [Module] = "MeshWeaver.AI@g454" });
        loaded.Should().Be("4.5.4");

        var ticket = PackagePlatformFloorGate.Ticket(Candidate(), Record(), Held(), loaded);

        ticket.InstalledVersion.Should().Be("4.5.4",
            "the loaded module runs, not the install record's stale releasedVersion 1.36.9");
        ticket.Unblocks.Should().Contain("until then AI 4.5.4 keeps running")
            .And.Contain("(it runs 4.0.15170)")
            .And.NotContain("1.36.9");
        ticket.HeldVersion.Should().Be("4.5.5");
    }

    [Fact]
    public void ThePreviousGeneration_WhenThatIsWhatLoaded()
    {
        // A restart-path landing moved the head to 4.5.4 while this process still runs 4.5.2.
        ModuleActivationStatus.RunningVersion(
                Module, Activation, new Dictionary<string, string> { [Module] = "MeshWeaver.AI@g452" })
            .Should().Be("4.5.2", "the head is not what is loaded, so its version would claim the code live a restart early");
    }

    [Fact]
    public void NothingLoadedFromALandedGeneration_FallsBackToTheRecord()
    {
        // The image's own copy (a leaf no entry names), no loaded copy at all, no activation record, no module.
        ModuleActivationStatus.RunningVersion(
            Module, Activation, new Dictionary<string, string> { [Module] = "bin" }).Should().BeNull();
        ModuleActivationStatus.RunningVersion(Module, Activation, ImmutableDictionary<string, string>.Empty).Should().BeNull();
        ModuleActivationStatus.RunningVersion(
            Module, null, new Dictionary<string, string> { [Module] = "MeshWeaver.AI@g454" }).Should().BeNull();
        ModuleActivationStatus.RunningVersion(
            null, Activation, new Dictionary<string, string> { [Module] = "MeshWeaver.AI@g454" }).Should().BeNull();

        var ticket = PackagePlatformFloorGate.Ticket(Candidate(), Record(), Held(), loadedModuleVersion: null);
        ticket.InstalledVersion.Should().Be("1.36.9", "without a loaded reading the record is all there is");
        PackagePlatformFloorGate.Ticket(Candidate(), Record(), Held()).InstalledVersion.Should().Be("1.36.9",
            "the reading-less overload is the same ticket with no loaded version");
        PackagePlatformFloorGate.InstalledVersionOf(Record(), "  ").Should().Be("1.36.9", "a blank reading is no reading");
        PackagePlatformFloorGate.InstalledVersionOf(Record() with { ReleasedVersion = null }, null).Should().Be("4.5.2");
    }
}
