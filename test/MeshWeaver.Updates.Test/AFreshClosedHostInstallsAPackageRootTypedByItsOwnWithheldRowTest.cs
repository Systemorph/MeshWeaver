using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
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

    /// <summary>The package root: typed by <c>{package}/Catalog</c>, the NodeType row the package ships.</summary>
    private PackageFile SelfTypedRoot() => new($"{package}/index.json",
        NodeJson(package, "", $"{package}/Catalog", new Dictionary<string, object>
        {
            ["note"] = "a root typed by the package's own NodeType",
        }));

    /// <summary>The package's own NodeType row — the one a closed type set withholds.</summary>
    private PackageFile CatalogTypeRow() => new($"{package}/Catalog.json",
        NodeJson("Catalog", package, MeshNode.NodeTypePath, new Dictionary<string, object>
        {
            ["$type"] = "NodeTypeDefinition",
            ["description"] = "The package's own catalog type — a row a closed type set does not hold.",
        }));

    [Fact(Timeout = 180_000)]
    public async Task ARootTypedByThePackagesOwnWithheldNodeType_IsInstalled_NotRefused()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        var outcome = await PackageInstaller
            .Install(Mesh, Manifest, new[] { SelfTypedRoot(), CatalogTypeRow() }, "fresh")
            .Take(1)
            .Select(result => (Failure: (Exception?)null, Installed: (InstallResult?)result))
            .Catch<(Exception? Failure, InstallResult? Installed), Exception>(failure =>
                Observable.Return((Failure: (Exception?)failure, Installed: (InstallResult?)null)))
            .Timeout(Budget);

        Assert.True(outcome.Failure is null,
            "a fresh closed host must install a package whose root is typed by the package's own NodeType row "
            + "(the row itself is withheld, as the closed type set requires), but the install failed with "
            + $"{outcome.Failure?.GetType().Name}: {outcome.Failure?.Message}");
        Assert.True(outcome.Installed is { Written: > 0 },
            "the install must have written the package's nodes, the root among them");
    }
}
