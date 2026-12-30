using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Updates.Test;

/// <summary>
/// 🚨 Scenario — <b>a type a package dropped stays on the package's list until it is really gone</b>
/// (MeshWeaver#10356).
///
/// <para><b>The defect:</b> an update removes what the package no longer ships by comparing the new file
/// list with the one its install record holds. A type that still has instances is kept on purpose, and a
/// delete can fail. The update then recorded the NEW file list all the same, so the next update no longer
/// saw the type as dropped: it stayed for good, although the hold says the next update finishes it.</para>
/// </summary>
public class ADroppedTypeStaysListedUntilItIsGoneTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly string package = "Drop" + Guid.NewGuid().ToString("N")[..8];
    private readonly RefusesOneDelete refusal = new();
    private readonly AnswersInPart instances = new();
    private readonly SaysWhetherASourceSyncs tracking = new();

    private string OldType => $"{package}/Old";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .AddFaultInjectingStorageOverTheChain()
            .ConfigureServices(services => services.AddSingleton<INodeValidator>(refusal).AddSingleton<IMeshQueryProvider>(instances)
                .AddSingleton<IPartitionSourceTracking>(tracking));

    private FaultInjectingStorageAdapter Store => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATypeKeptForItsInstances_IsRemovedByTheNextUpdate(bool incremental)
    {
        await Install("v1", withOldType: true);
        var instance = await CreateInstance();

        await Update("v2", incremental, dropped: [OldType]);
        (await Definition(d => d.PendingRetirement is not null, "it still has an instance, so it is kept and marked"))
            .PendingRetirement.Should().Contain(instance);

        await DeleteInstance(instance);
        // The package dropped nothing NEW between these versions: only the list can still name the type.
        await Update("v3", incremental, dropped: []);
        (await Stored(OldType)).Should().BeNull("its last instance is gone, so the next update finishes the removal");
    }

    [Fact]
    public async Task ATypeWhoseDeleteFailed_IsRemovedByTheNextUpdate()
    {
        await Install("v1", withOldType: true);
        refusal.Path = OldType;
        await Update("v2", incremental: false, dropped: [OldType]);
        (await Stored(OldType)).Should().NotBeNull("the premise: the delete was refused");

        refusal.Path = null;
        await Update("v3", incremental: false, dropped: []);
        (await Stored(OldType)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATypeThePackageShipsAgain_IsNoLongerPendingRetirement(bool incremental)
    {
        await Install("v1", withOldType: true);
        await CreateInstance();
        await Update("v2", incremental, dropped: [OldType]);
        await Definition(d => d.PendingRetirement is not null, "the premise: kept and marked");

        // Byte for byte what was dropped, so the write itself has nothing to change on the node.
        await ShipAgain("v3", incremental);
        await Definition(d => d.PendingRetirement is null, "the package ships it again");
    }

    /// <summary>The mark comes off in a write of its own. When that write fails, the next update asks again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATypeShippedAgain_WhoseMarkCouldNotBeTakenOff_LosesItWithTheNextUpdate(bool incremental)
    {
        await Install("v1", withOldType: true);
        await CreateInstance();
        await Update("v2", incremental, dropped: [OldType]);
        await Definition(d => d.PendingRetirement is not null, "the premise: kept and marked");

        using (var refused = Store.RefuseWritesAsJudged(OldType))
        {
            await ShipAgain("v3", incremental);
            refused.ArrivalCount.Should().BeGreaterThan(0, "the premise: the write that takes the mark off was refused");
        }
        (await StoredMark()).Should().NotBeNull("the premise: the store still holds the mark");

        await ShipAgain("v4", incremental);
        (await StoredMark()).Should().BeNull("the package ships it, and this update could write");
    }

    /// <summary>An install record that could not be read says nothing about what is pending, so the update
    /// must not record "nothing".</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpdateThatCouldNotReadItsRecord_ForgetsNoPendingRemoval(bool incremental)
    {
        await Install("v1", withOldType: true);
        var instance = await CreateInstance();
        await Update("v2", incremental, dropped: [OldType]);
        await Definition(d => d.PendingRetirement is not null, "the premise: kept and marked");

        using (var failed = Store.FailOperations($"{PackageInstaller.InstalledPartition}/{package}", StorageLegs.Read, times: 1))
        {
            await Update("v3", incremental, dropped: []);
            failed.ArrivalCount.Should().Be(1, "the premise: the update met the failed read");
        }

        await DeleteInstance(instance);
        await Update("v4", incremental, dropped: []);
        (await Stored(OldType)).Should().BeNull("it was pending all along");
    }

    /// <summary>A type its user claimed is the user's (MeshWeaver#10363): no later update removes it, so it
    /// is neither listed nor marked with a text that promises the removal.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AClaimedTypeWithInstances_IsNeitherListedNorMarked(bool incremental, bool heldBeforeTheClaim)
    {
        await Install("v1", withOldType: true);
        await CreateInstance();
        if (heldBeforeTheClaim)
        {
            await Update("v2", incremental, dropped: [OldType]);
            (await StoredMark()).Should().NotBeNull("the premise: kept and marked");
        }
        await Claim(OldType);

        await Update("v3", incremental, dropped: heldBeforeTheClaim ? [] : [OldType]);
        (await StoredMark()).Should().BeNull("no update will remove what the user claimed");
        (await Listed()).Should().NotContain(OldType);
        (await Stored(OldType)).Should().NotBeNull();
    }

    /// <summary>The same without instances: the claim settles the path at once, and no delete is asked for.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClaimedTypeWithoutInstances_LeavesTheList(bool incremental)
    {
        await Install("v1", withOldType: true);
        refusal.Path = OldType;
        await Update("v2", incremental, dropped: [OldType]);
        (await Listed()).Should().Contain(OldType, "the premise: its delete was refused, so it is asked for again");
        await Claim(OldType);

        await Update("v3", incremental, dropped: []);
        (await Listed()).Should().NotContain(OldType);
        (await Stored(OldType)).Should().NotBeNull();
    }

    /// <summary>Two paths that differ only in how an accent is written are two nodes, and both stay listed.
    /// </summary>
    [Fact]
    public async Task PathsThatOnlyACultureCallsEqual_AreBothListed()
    {
        string composed = $"{package}/Caf\u00e9", decomposed = $"{package}/Cafe\u0301";
        string.Compare(composed, decomposed, StringComparison.CurrentCulture).Should().Be(0, "the premise: one path to a culture");
        using var refused = Store.FailOperations(p => p.Contains("/Caf", StringComparison.Ordinal), StorageLegs.Delete);
        await Install("v1", withOldType: false, TypeFile("Caf\u00e9"));
        await Update("v2", incremental: true, dropped: [composed]);
        (await Listed()).Should().Contain(composed, "the premise: its delete failed");

        var respelled = TypeFile("Cafe\u0301");
        await Run(PackageInstaller.InstallNodeRepoDelta(
            Mesh, Manifest("v3"), Lock("v3", [.. Files(false), respelled]), [respelled], [], "v3"));
        await Update("v4", incremental: true, dropped: [decomposed]);
        (await Listed()).Should().Contain(composed).And.Contain(decomposed);
    }

    /// <summary>A type dropped before the record kept a list of what is still to be removed: no list and no file
    /// comparison names it, only the delivered build it once took tells whose it was.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATypeDroppedBeforeThereWasAList_IsRemovedByTheNextUpdate(bool incremental)
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered: true);

        await Update("v2", incremental, dropped: []);
        (await Stored(OldType)).Should().BeNull("the package ships it no more and nothing uses it");
        (await Stored($"{package}/Kept")).Should().NotBeNull("the package ships it");
    }

    /// <summary>With instances it is kept and marked, so it is no longer reported as a missing build.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATypeDroppedBeforeThereWasAList_IsMarkedWhileItHasInstances(bool incremental)
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered: true);
        var instance = await CreateInstance();

        await Update("v2", incremental, dropped: []);
        (await Definition(d => d.PendingRetirement is not null, "it still has an instance"))
            .PendingRetirement.Should().Contain(instance);
        (await Listed()).Should().Contain(OldType);
    }

    /// <summary>What did not come with the package, was claimed, or may be another package's stays untouched.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task ATypeThatIsNotThisPackagesToRemove_Stays(bool delivered, bool claimed, bool sharedPartition)
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered);
        if (claimed)
            await Claim(OldType);
        if (sharedPartition)
            await CreateAsSystem(MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{package}Two") with
            {
                NodeType = PackageInstaller.PackageNodeType,
                Content = Manifest("v1") with { Id = package + "Two" },
            });

        await Update("v2", incremental: true, dropped: []);
        await Update("v3", incremental: false, dropped: []);
        (await Stored(OldType)).Should().NotBeNull();
        (await StoredMark()).Should().BeNull();
        (await Listed()).Should().NotContain(OldType);
    }

    /// <summary>
    /// The list of installed packages shows whether another one shares the partition. A list with a gap may
    /// leave that one out, so the type stays until the list is whole (MeshWeaver#10405).
    /// </summary>
    [Fact]
    public async Task ATypeDroppedBeforeThereWasAList_StaysWhileTheListOfPackagesIsIncomplete()
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered: true);

        var other = MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{package}Elsewhere") with
        {
            NodeType = PackageInstaller.PackageNodeType,
            Content = Manifest("v1") with { Id = package + "Elsewhere", TargetPartition = package + "Elsewhere" },
        };
        instances.Rows = [other, MeshNode.FromPath(other.Path.ToLowerInvariant()) with { NodeType = other.NodeType, Content = other.Content }];
        instances.Of = (PackageInstaller.PackageNodeType, Answer.TwoRowsOnOnePath);
        await Update("v2", incremental: true, dropped: []);
        (await Stored(OldType)).Should().NotBeNull("it may be another package's");

        instances.Of = null;
        await Update("v3", incremental: true, dropped: []);
        (await Stored(OldType)).Should().BeNull("this time the list was whole and names no other package");
    }

    /// <summary>
    /// "No instances" counts only when every provider answered. Otherwise the type
    /// stays, says why, and goes with the first update that gets a whole answer without instances.
    /// </summary>
    [Theory]
    [InlineData(Answer.Incomplete, false)]
    [InlineData(Answer.Incomplete, true)]
    [InlineData(Answer.None, false)]
    [InlineData(Answer.Fault, false)]
    public async Task ATypeWhoseInstancesCouldNotBeCounted_IsKept(Answer answer, bool incremental)
    {
        await Install("v1", withOldType: true);

        instances.Of = (OldType, answer);
        await Update("v2", incremental, dropped: [OldType]);
        (await Stored(OldType)).Should().NotBeNull("nobody knows whether it still has instances");
        (await Definition(d => d.PendingRetirement is not null, "it is kept and says why"))
            .PendingRetirement.Should().Contain("an unknown number of instances");

        instances.Of = null;
        await Update("v3", incremental, dropped: []);
        (await Stored(OldType)).Should().BeNull("this time every provider answered, and there are none");
    }

    /// <summary>A node that could not be read may be a type with instances, so it is not deleted unseen.</summary>
    [Fact]
    public async Task ATypeThatCouldNotBeRead_IsKeptAndAskedForAgain()
    {
        var below = $"{OldType}/Below";
        await Install("v1", withOldType: true, TypeFile("Old/Below"));
        var instance = await CreateInstance();

        using (var failed = Store.FailOperations(OldType, StorageLegs.Read, times: 2))
        {
            await Update("v2", incremental: true, dropped: [OldType, below]);
            failed.ArrivalCount.Should().Be(2, "the premise: the update reads the type twice before it decides, and both failed");
        }
        (await Stored(OldType)).Should().NotBeNull("it has an instance, and the read that would have shown it is a type failed");
        (await Stored(below)).Should().NotBeNull("what lies under it may be what it is built from");

        await DeleteInstance(instance);
        await Update("v3", incremental: true, dropped: []);
        (await Stored(OldType)).Should().BeNull();
        (await Stored(below)).Should().BeNull();
    }

    /// <summary>
    /// The package has no newer version, so no update ever looks for what an earlier one left behind. The
    /// start on a new platform build does, and it finds what the next update would find.
    /// </summary>
    [Fact]
    public async Task ATypeDroppedBeforeThereWasAList_IsRemovedByTheNextStart_WhenThePackageDidNotChange()
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered: true);
        await TheInstallIsLaterThanTheType();

        await Start("v1");
        (await Stored(OldType)).Should().BeNull("the package ships it no more and nothing uses it");
        (await Stored($"{package}/Kept")).Should().NotBeNull("the package ships it");
    }

    [Fact]
    public async Task AtAStart_ALeftoverTypeWithAnInstance_IsKeptMarkedAndListed()
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered: true);
        await TheInstallIsLaterThanTheType();
        var instance = await CreateInstance();

        await Start("v1");
        (await Definition(d => d.PendingRetirement is not null, "it still has an instance"))
            .PendingRetirement.Should().Contain(instance);
        (await Listed()).Should().Contain(OldType);
    }

    public enum Spared
    {
        WrittenHere, Claimed, SharedPartition, NewerThanTheInstall, AnotherVersionIsServed, Notify, Pinned, SyncedPartition, UnknownSync,
    }

    /// <summary>A start removes nothing that the next update would keep, or that no update would touch unattended.</summary>
    [Theory]
    [InlineData(Spared.WrittenHere)]
    [InlineData(Spared.Claimed)]
    [InlineData(Spared.SharedPartition)]
    [InlineData(Spared.NewerThanTheInstall)]
    [InlineData(Spared.AnotherVersionIsServed)]
    [InlineData(Spared.Notify)]
    [InlineData(Spared.Pinned)]
    [InlineData(Spared.SyncedPartition)]
    [InlineData(Spared.UnknownSync)]
    public async Task AtAStart_WhatTheNextUpdateWouldNotRemove_Stays(Spared why)
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered: why != Spared.WrittenHere);
        if (why != Spared.NewerThanTheInstall)
            await TheInstallIsLaterThanTheType();
        switch (why)
        {
            case Spared.Claimed:
                await Claim(OldType);
                break;
            case Spared.SharedPartition:
                await CreateAsSystem(MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{package}Two") with
                {
                    NodeType = PackageInstaller.PackageNodeType,
                    Content = Manifest("v1") with { Id = package + "Two" },
                });
                break;
            case Spared.Notify or Spared.Pinned:
                await UpdateRecord(r => r with
                {
                    UpdatePolicy = why == Spared.Notify ? PackageUpdatePolicy.Notify : PackageUpdatePolicy.None,
                    AutoUpdate = false,
                    // Chosen by a person. The repair pass turns a policy nobody chose into the automatic one.
                    UpdatePolicySetAt = DateTimeOffset.UtcNow,
                });
                break;
            case Spared.SyncedPartition or Spared.UnknownSync:
                tracking.Answer = why == Spared.SyncedPartition ? Observable.Return(true) : Observable.Empty<bool>();
                break;
        }

        await Start(why == Spared.AnotherVersionIsServed ? "v2" : "v1");
        (await Stored(OldType)).Should().NotBeNull();
        (await StoredMark()).Should().BeNull();
        (await Listed()).Should().NotContain(OldType);
    }

    /// <summary>A listing with a gap removes nothing, and does not count as the search of this start.</summary>
    [Theory]
    [InlineData(Answer.Incomplete)]
    [InlineData(Answer.Fault)]
    [InlineData(Answer.None)]
    public async Task AtAStart_AnIncompleteListing_RemovesNothing_AndTheNextPassAsksAgain(Answer answer)
    {
        await Install("v1", withOldType: false);
        await LeaveBehind(delivered: true);
        await TheInstallIsLaterThanTheType();

        instances.Of = (PackageInstaller.PackageNodeType, answer);
        await Start("v1");
        (await Stored(OldType)).Should().NotBeNull("it may be another package's");

        instances.Of = null;
        await Start("v1");
        (await Stored(OldType)).Should().BeNull("this time the list was whole and names no other package");
    }

    /// <summary>
    /// A file in a format this process has no parser for becomes no node here, but its name says which node it may
    /// hold. That type is not a leftover. Files that hold no type do not stop the search for the others.
    /// </summary>
    [Theory]
    [InlineData("Old.future", false)]
    [InlineData("Old.future", true)]
    [InlineData("old/index.future", false)]
    [InlineData("Old", false)]
    public async Task ATypeThatAnUnreadableFileMayHold_Stays_AndTheOthersGo(string file, bool byAnUpdate)
    {
        PackageFile[] more = [new($"{package}/{file}", "in a format of its own"), new($"{package}/logo.png", "a picture"), new($"{package}/LICENSE", "a text")];
        await Install("v1", withOldType: false, more);
        await LeaveBehind(delivered: true);
        await LeaveBehind(delivered: true, $"{package}/Older");
        await TheInstallIsLaterThanTheType();

        if (byAnUpdate)
        {
            await Run(PackageInstaller.InstallNodeRepoDelta(Mesh, Manifest("v2"), Lock("v2", [.. Files(false), .. more]), [], [], "v2"));
            await Install("v3", withOldType: false, more);
        }
        else
            await Start("v1");
        (await Stored(OldType)).Should().NotBeNull("the package may still ship it in that file");
        (await StoredMark()).Should().BeNull();
        (await Stored($"{package}/Older")).Should().BeNull("no file of the package can hold it");
    }

    /// <summary>The same for a type that is already listed for removal: it stays, and stays listed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListedTypeThatAnUnreadableFileMayHold_IsNotRemoved(bool incremental)
    {
        await Install("v1", withOldType: true);
        var instance = await CreateInstance();
        await Update("v2", incremental, dropped: [OldType]);
        (await Listed()).Should().Contain(OldType, "the premise: kept for its instance");
        await DeleteInstance(instance);

        PackageFile unreadable = new($"{package}/Old.future", "in a format of its own");
        await (incremental
            ? Run(PackageInstaller.InstallNodeRepoDelta(Mesh, Manifest("v3"), Lock("v3", [.. Files(false), unreadable]), [], [], "v3"))
            : Install("v3", withOldType: false, unreadable));
        (await Stored(OldType)).Should().NotBeNull("the package may ship it again in that file");
        (await Listed()).Should().Contain(OldType);

        await Update("v4", incremental, dropped: []);
        (await Stored(OldType)).Should().BeNull("no file of the package can hold it any more");
    }

    // What a starting portal does with an installed package: the repair pass over the install records, then the
    // reconcile against what the source serves.
    private async Task Start(string served)
    {
        await Mesh.ServiceProvider.GetRequiredService<InstalledPackageRepairService>().RunRepair()
            .Should().Within(TestTimeouts.CrossSilo).Emit(cancellationToken: TestContext.Current.CancellationToken);
        await Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => PackageUpdateReconciler.ReconcileInstalled(
                Mesh, new ServesNoFiles(), "HEAD", [Manifest(served) with { ModuleVersion = served }], "test",
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
            .Should().Within(TestTimeouts.CrossSilo).Emit(cancellationToken: TestContext.Current.CancellationToken);
    }

    // The record of an update that ran after the type was there and, before #10401, did not look for it.
    private Task TheInstallIsLaterThanTheType() => UpdateRecord(r => r with { InstalledAtUtc = DateTimeOffset.UtcNow.AddMinutes(1) });

    private async Task UpdateRecord(Func<PackageManifest, PackageManifest> change)
    {
        var path = $"{PackageInstaller.InstalledPartition}/{package}";
        await Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.GetMeshNodeStream(path).Update<PackageManifest>(change))
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the record is written", cancellationToken: TestContext.Current.CancellationToken);
    }

    private Task LeaveBehind(bool delivered, string? path = null) =>
        CreateAsSystem(MeshNode.FromPath(path ?? OldType) with
        {
            Name = "Old",
            NodeType = MeshNode.NodeTypePath,
            Content = new NodeTypeDefinition
            {
                Configuration = "config => config",
                AdoptedSourceFingerprint = delivered ? "from-an-earlier-version" : null,
            },
        });

    private Task CreateAsSystem(MeshNode node) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => NodeFactory.CreateNode(node))
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the node is written", cancellationToken: TestContext.Current.CancellationToken);

    private Task Claim(string path) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.GetMeshNodeStream(path).Update(n => n with { SyncBehavior = SyncBehavior.ExcludeThisOnly }))
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the claim is written", cancellationToken: TestContext.Current.CancellationToken);

    // Copied out, so that "contains" is asked of the paths and never of a set with a comparer of its own.
    private async Task<string[]> Listed() =>
        [.. (await Stored($"{PackageInstaller.InstalledPartition}/{package}"))
            ?.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions)?.PendingRemovals ?? []];

    private async Task<string?> StoredMark() =>
        (await Stored(OldType))?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)?.PendingRetirement;

    private Task ShipAgain(string version, bool incremental) =>
        incremental
            ? Run(PackageInstaller.InstallNodeRepoDelta(Mesh, Manifest(version), Lock(version, Files(true)), [OldTypeFile()], [], version))
            : Install(version, withOldType: true);

    private PackageManifest Manifest(string version) => new()
    {
        Id = package,
        Name = package,
        Kind = PackageKind.NodeRepo,
        TargetPartition = package,
        SourceFolder = package,
        Version = version,
    };

    private PackageFile OldTypeFile() => TypeFile("Old");

    private PackageFile TypeFile(string id) => new($"{package}/{id}.json", JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["$type"] = "MeshNode",
        ["id"] = id,
        ["namespace"] = package,
        ["name"] = id,
        ["nodeType"] = MeshNode.NodeTypePath,
        ["content"] = new Dictionary<string, object>
        {
            ["$type"] = "NodeTypeDefinition",
            ["configuration"] = "config => config",
        },
    }));

    private PackageFile[] Files(bool withOldType)
    {
        PackageFile root = new($"{package}/index.json", JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["$type"] = "MeshNode",
            ["id"] = package,
            ["namespace"] = "",
            ["name"] = package,
            ["nodeType"] = "Markdown",
            ["content"] = new Dictionary<string, object> { ["$type"] = "MarkdownContent", ["content"] = "# package" },
        }));
        return withOldType ? [root, TypeFile("Kept"), OldTypeFile()] : [root, TypeFile("Kept")];
    }

    private ModuleManifest Lock(string version, IEnumerable<PackageFile> files) =>
        ModuleManifest.TryParse(LockFile(version, files).Content)
        ?? throw new InvalidOperationException("the lock this test writes must parse");

    private PackageFile LockFile(string version, IEnumerable<PackageFile> files) =>
        new($"{package}/{ModuleManifest.FileName}", JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["module"] = package,
            ["moduleVersion"] = version,
            ["files"] = files.ToDictionary(f => f.RelativePath, f => f.Content.GetHashCode().ToString()),
        }));

    private Task Install(string version, bool withOldType, params PackageFile[] more)
    {
        PackageFile[] files = [.. Files(withOldType), .. more];
        return Run(PackageInstaller.Install(Mesh, Manifest(version), [.. files, LockFile(version, files)], version));
    }

    private Task Update(string version, bool incremental, string[] dropped) =>
        incremental
            ? Run(PackageInstaller.InstallNodeRepoDelta(Mesh, Manifest(version), Lock(version, Files(false)), [], dropped, version))
            : Install(version, withOldType: false);

    private static Task Run(IObservable<InstallResult> install) =>
        install.Take(1).Should().Within(TestTimeouts.CrossSilo).Emit("the install must complete",
            cancellationToken: TestContext.Current.CancellationToken);

    private async Task<string> CreateInstance()
    {
        var path = $"{TestPartition}/inst{package}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with { Name = "instance", NodeType = OldType })
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: TestContext.Current.CancellationToken);
        await Listed(items => items.Any(n => n.Path == path), "the premise: the type has an instance");
        return path;
    }

    private async Task DeleteInstance(string path)
    {
        await NodeFactory.DeleteNode(path)
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: TestContext.Current.CancellationToken);
        await Listed(items => items.All(n => n.Path != path), "the instance is gone from the listing the update asks");
    }

    private Task Listed(Func<IReadOnlyList<MeshNode>, bool> predicate, string because) =>
        Mesh.ServiceProvider.GetRequiredService<IMeshService>()
            .Query<MeshNode>(MeshQueryRequest.FromQuery($"namespace:{TestPartition} nodeType:{OldType}"))
            .Where(change => predicate(change.Items))
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit(because, cancellationToken: TestContext.Current.CancellationToken);

    private Task<NodeTypeDefinition> Definition(Func<NodeTypeDefinition, bool> predicate, string because) =>
        Mesh.GetMeshNodeStream(OldType)
            .Select(n => n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .OfType<NodeTypeDefinition>()
            .Where(predicate)
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit(because, cancellationToken: TestContext.Current.CancellationToken);

    private Task<MeshNode?> Stored(string path) =>
        Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>().Read(path, Mesh.JsonSerializerOptions)
            .DefaultIfEmpty()
            .Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: TestContext.Current.CancellationToken);

    public enum Answer { Incomplete, None, Fault, TwoRowsOnOnePath }

    /// <summary>One more query provider. For the instances of one type it does not give a whole answer.</summary>
    private sealed class AnswersInPart : IMeshQueryProvider
    {
        public (string Type, Answer Answer)? Of { get; set; }

        /// <summary>What <see cref="Answer.TwoRowsOnOnePath"/> returns.</summary>
        public IReadOnlyList<MeshNode> Rows { get; set; } = [];

        public string Name => nameof(AnswersInPart);

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        {
            var whole = new QueryResultChange<T> { ChangeType = QueryChangeType.Initial, Items = [], Timestamp = DateTimeOffset.UtcNow };
            if (Of is not { } of || !request.EffectiveQueries.Any(q => q.Contains($"nodeType:{of.Type}", StringComparison.Ordinal)))
                return Observable.Return(whole);
            return of.Answer switch
            {
                Answer.Incomplete => Observable.Return(whole with { SnapshotIncomplete = true }),
                Answer.TwoRowsOnOnePath => Observable.Return(whole with { Items = Rows.OfType<T>().ToList() }),
                Answer.None => Observable.Empty<QueryResultChange<T>>(),
                _ => Observable.Throw<QueryResultChange<T>>(new InvalidOperationException("the test's provider fails")),
            };
        }

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
            string basePath, string prefix, JsonSerializerOptions options, AutocompleteMode mode = AutocompleteMode.RelevanceFirst,
            int limit = 10, string? contextPath = null, string? context = null) =>
            Observable.Return<IReadOnlyCollection<QueryResult>>([]);

        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options) => Observable.Return<T?>(default);
    }

    private sealed class SaysWhetherASourceSyncs : IPartitionSourceTracking
    {
        public IObservable<bool> Answer { get; set; } = Observable.Return(false);

        public IObservable<bool> IsTracked(string partition) => Answer;
    }

    private sealed class ServesNoFiles : IPackageSource
    {
        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) => Observable.Return<IReadOnlyList<PackageManifest>>([]);

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Throw<IReadOnlyList<PackageFile>>(new InvalidOperationException("this source hands out no files"));
    }

    private sealed class RefusesOneDelete : INodeValidator
    {
        public string? Path { get; set; }

        public IReadOnlyCollection<NodeOperation> SupportedOperations { get; } = [NodeOperation.Delete];

        public IObservable<NodeValidationResult> Validate(NodeValidationContext context) =>
            Observable.Return(Path is { } path && string.Equals(context.Node.Path, path, StringComparison.OrdinalIgnoreCase)
                ? NodeValidationResult.Invalid("refused by the test")
                : NodeValidationResult.Valid());
    }
}
