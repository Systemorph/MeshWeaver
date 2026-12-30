using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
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
/// A FRESH host that serves a closed type set (<c>Mesh:ClosedTypeSet=true</c>) installs a package
/// whose partition ROOT is typed by the package's OWN NodeType row. The closed set withholds that row
/// (<c>ClosedTypeSetPackageRows</c>), and <c>Doc/Architecture/ClosedTypeSet</c> → "Package installs"
/// says everything else — the package root first — installs exactly as on an open mesh.
///
/// <para>Measured in combo-verify run 50707162167, slot 1: <c>Install of 'Store' failed: NodeType
/// 'Store/Catalog' is not registered</c> — the root's own create is refused, because the row that
/// would register its type is the very one this host withholds. Instances typed by a withheld row
/// already install through the bulk lane; the root is the one node that did not.</para>
/// </summary>
public class AFreshClosedHostInstallsAPackageRootTypedByItsOwnWithheldRowTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private readonly string package = "Pkg" + Guid.NewGuid().ToString("N")[..8];

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).WithClosedTypeSet().AddPluginCatalog();

    private PackageManifest Manifest => new()
    {
        Id = package,
        Name = package,
        Kind = PackageKind.NodeRepo,
        TargetPartition = package,
        SourceFolder = package,
        Version = "1.0.0",
    };

    private static string NodeJson(string id, string ns, string nodeType, object content) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["$type"] = "MeshNode",
            ["id"] = id,
            ["namespace"] = ns,
            ["name"] = id,
            ["nodeType"] = nodeType,
            ["content"] = content,
        });

    /// <summary>Content every host can read: the cases are about the node's type, not about its content.</summary>
    private static Dictionary<string, object> Content(string text) => new()
    {
        ["$type"] = "MarkdownContent",
        ["content"] = text,
    };

    /// <summary>The package root: typed by <c>{package}/Catalog</c>, the NodeType row the package ships.</summary>
    private PackageFile SelfTypedRoot() => new($"{package}/index.json",
        NodeJson(package, "", $"{package}/Catalog", Content("a root typed by the package's own NodeType")));

    /// <summary>The package's own NodeType row — the one a closed type set withholds.</summary>
    private PackageFile CatalogTypeRow() => new($"{package}/Catalog.json",
        NodeJson("Catalog", package, MeshNode.NodeTypePath, new Dictionary<string, object>
        {
            ["$type"] = "NodeTypeDefinition",
            ["description"] = "The package's own catalog type — a row a closed type set does not hold.",
        }));

    /// <summary>An ordinary node of the package, typed by <paramref name="nodeType"/>.</summary>
    private PackageFile Instance(string id, string nodeType) => new($"{package}/{id}.json",
        NodeJson(id, package, nodeType, Content(id)));

    private IObservable<(Exception? Failure, InstallResult? Installed)> Install(params PackageFile[] files) =>
        PackageInstaller.Install(Mesh, Manifest, files, "fresh")
            .Take(1)
            .Select(result => (Failure: (Exception?)null, Installed: (InstallResult?)result))
            .Catch<(Exception? Failure, InstallResult? Installed), Exception>(failure =>
                Observable.Return((Failure: (Exception?)failure, Installed: (InstallResult?)null)));

    private IObservable<MeshNode?> Stored(string path) =>
        Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>()
            .Read(path, Mesh.JsonSerializerOptions).Take(1).DefaultIfEmpty(null);

    [Fact(Timeout = 180_000)]
    public async Task ARootTypedByThePackagesOwnWithheldNodeType_IsInstalled_NotRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var files = new[] { SelfTypedRoot(), CatalogTypeRow(), Instance("Entry", $"{package}/Catalog") };

        var outcome = await Install(files).Should().Within(Budget).Emit("the install answers", ct);

        Assert.True(outcome.Failure is null,
            "a fresh closed host must install a package whose root is typed by the package's own NodeType row "
            + "(the row itself is withheld, as the closed type set requires), but the install failed with "
            + $"{outcome.Failure?.GetType().Name}: {outcome.Failure?.Message}");
        var root = await Stored(package).Should().Within(Budget).Emit("the root is read", ct);
        Assert.Equal($"{package}/Catalog", root?.NodeType);
        var entry = await Stored($"{package}/Entry").Should().Within(Budget).Emit("the instance is read", ct);
        Assert.Equal($"{package}/Catalog", entry?.NodeType);
        var row = await Stored($"{package}/Catalog").Should().Within(Budget).Emit("the type row is read", ct);
        Assert.True(row is null, "the closed type set still holds no NodeType definition row");

        var again = await Install(files).Should().Within(Budget).Emit("the second install answers", ct);
        Assert.True(again is { Failure: null, Installed.Written: 0 },
            $"installing the same package again must write nothing, but it answered {again}");
    }

    /// <summary>
    /// Only the package's OWN type is admitted. A type of another package is refused although this
    /// package ships a withheld type too, and so is a type nobody declares, on the root and on an instance.
    /// </summary>
    [Theory(Timeout = 180_000)]
    [InlineData("AnotherPackage/Catalog", true)]
    [InlineData("AnotherPackage/Catalog", false)]
    [InlineData("NobodyDeclaresThis", true)]
    [InlineData("NobodyDeclaresThis", false)]
    public async Task ATypeThePackageDoesNotShip_StaysRefused(string foreignType, bool onTheRoot)
    {
        var ct = TestContext.Current.CancellationToken;
        var files = onTheRoot
            ? new[]
            {
                new PackageFile($"{package}/index.json", NodeJson(package, "", foreignType,
                    Content("typed by a type this package does not ship"))),
                CatalogTypeRow(),
            }
            : [SelfTypedRoot(), CatalogTypeRow(), Instance("Stray", foreignType)];

        var outcome = await Install(files).Should().Within(Budget).Emit("the install answers", ct);

        var refusal = Assert.IsType<NodeTypeNotRegisteredException>(outcome.Failure);
        Assert.Contains(foreignType, refusal.TypeNames);
        var stray = onTheRoot ? package : $"{package}/Stray";
        var stored = await Stored(stray).Should().Within(Budget).Emit("the refused node is read", ct);
        Assert.True(stored?.NodeType != foreignType, $"'{stray}' must not be stored as '{foreignType}'");
    }

    /// <summary>
    /// The type list a request carries is believed from System only. The same request, sent by a signed-in
    /// person who may edit the node, changes nothing; sent as System it is accepted, so the sender decides.
    /// </summary>
    [Theory(Timeout = 180_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AShippedTypeNamedByThePersonWhoSends_IsRefused_AndBySystemIsAccepted(bool asSystem)
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedTopLevel(new MeshNode(package) { Name = package, NodeType = "Space" });
        var type = new MeshNode("Catalog", package) { NodeType = MeshNode.NodeTypePath };
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var request = new CreateOrUpdateNodeRequest(
            new MeshNode(package) { Name = "Renamed", NodeType = type.Path }) { ShippedNodeTypes = [type] };

        IObservable<CreateOrUpdateNodeResponse> Send() =>
            Mesh.NodeOperationIssuingHub().Observe<CreateOrUpdateNodeResponse>(request).Take(1).Select(d => d.Message);
        var sender = (access.Context ?? access.CircuitContext)?.ObjectId;
        Assert.False(string.IsNullOrEmpty(sender) || sender == WellKnownUsers.System,
            $"the case needs a signed-in person as its sender, but it runs as '{sender}'");
        // The person may edit this very node: the refusal below is about the type, not about access.
        var edited = await Mesh.NodeOperationIssuingHub()
            .Observe<CreateOrUpdateNodeResponse>(new CreateOrUpdateNodeRequest(
                new MeshNode(package) { Name = "Edited", NodeType = "Space" }))
            .Take(1).Should().Within(Budget).Emit("the plain edit answers", ct);
        Assert.True(edited.Message.Success, edited.Message.Error);

        var answer = await (asSystem ? access.RunAsSystem(Send) : Send())
            .Should().Within(Budget).Emit("the retype answers", ct);

        var stored = await Stored(package).Should().Within(Budget).Emit("the root is read", ct);
        if (asSystem)
        {
            Assert.True(answer.Success, answer.Error);
            Assert.Equal(type.Path, stored?.NodeType);
            return;
        }
        Assert.False(answer.Success, "a person cannot vouch for a type");
        Assert.Contains($"NodeType '{type.Path}' is not registered", answer.Error);
        Assert.Equal("Space", stored?.NodeType);
        Assert.Equal("Edited", stored?.Name);
    }
}

/// <summary>On a host WITHOUT a closed type set the list has no effect, System or not: the type row is written first there.</summary>
public class AnOpenHostIgnoresShippedNodeTypesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    [Fact(Timeout = 180_000)]
    public async Task ATypeNotStored_StaysRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var package = "Pkg" + Guid.NewGuid().ToString("N")[..8];
        await SeedTopLevel(new MeshNode(package) { Name = package, NodeType = "Space" });
        var type = new MeshNode("Catalog", package) { NodeType = MeshNode.NodeTypePath };

        var answer = await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                Mesh.NodeOperationIssuingHub().Observe<CreateOrUpdateNodeResponse>(
                    new CreateOrUpdateNodeRequest(new MeshNode(package) { NodeType = type.Path }) { ShippedNodeTypes = [type] })
                .Take(1))
            .Should().Within(TimeSpan.FromSeconds(90)).Emit("the retype answers", ct);

        Assert.False(answer.Message.Success, "an open host stores its type rows, so an absent one is refused");
        Assert.Contains("is not registered", answer.Message.Error);
    }
}
