using System;
using System.IO;
using System.Linq;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Documentation.Test;

/// <summary>
/// <c>CreateOrUpdateNodeRequest.ShippedNodeTypes</c> tells the NodeType check of one write which types a
/// package brings itself (#9830). Only the package installer may say so: any other writer that finds its
/// type missing has to write the type first. A new site in <c>src/</c>, <c>tools/</c> or <c>samples/</c>
/// fails here, and so does a listed file that no longer mentions the member.
/// </summary>
public class ShippedNodeTypesGuard(ITestOutputHelper output)
{
    private const string Marker = "ShippedNodeTypes";

    private static readonly string[] ScannedRoots = ["src", "tools", "samples"];

    /// <summary>The declaration, the one reader, and the one writer.</summary>
    private static readonly string[] SanctionedFiles =
    [
        "src/MeshWeaver.Mesh.Contract/CreateNodeRequest.cs",
        "src/MeshWeaver.Mesh.Contract/MeshExtensions.cs",
        "src/MeshWeaver.PluginCatalog/PackageInstaller.cs",
    ];

    [Fact]
    public void OnlyThePackageInstallerNamesShippedNodeTypes()
    {
        var root = RepoPaths.Root;
        var found = SourceScan.SourceFiles(root, ScannedRoots)
            .Where(f => File.ReadAllText(f).Contains(Marker, StringComparison.Ordinal))
            .Where(f => SourceScan.MaskCommentsAndStrings(File.ReadAllText(f)).Contains(Marker, StringComparison.Ordinal))
            .Select(f => SourceScan.Relative(root, f))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        output.WriteLine($"{Marker} sites: {string.Join(", ", found)}");
        Assert.Equal(SanctionedFiles, found);
    }
}
