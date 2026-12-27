using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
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

    private string OldType => $"{package}/Old";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services.AddSingleton<INodeValidator>(refusal));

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
        if (incremental)
            await Run(PackageInstaller.InstallNodeRepoDelta(Mesh, Manifest("v3"), Lock("v3", Files(true)), [OldTypeFile()], [], "v3"));
        else
            await Install("v3", withOldType: true);
        await Definition(d => d.PendingRetirement is null, "the package ships it again");
    }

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

    private Task Install(string version, bool withOldType)
    {
        var files = Files(withOldType);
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
