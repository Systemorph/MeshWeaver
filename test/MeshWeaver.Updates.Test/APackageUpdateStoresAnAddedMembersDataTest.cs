using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Updates.Test;

/// <summary>
/// MeshWeaver#9604 driven through the installer itself. One package version adds a member to a
/// content record and ships data for it in a node that ALREADY EXISTS and is live. The installer
/// writes the source, then the node, and requests the release last, so the node is always written
/// while the older build is the only one the mesh holds.
/// <para><b>SHOULD-FAIL-IF</b> the update does not hold the package's content types
/// (<c>IMeshContentTypeRegistry.HoldForUpdate</c>) and the source watcher has not reported yet: the
/// stored row then lacks the member while the install reports success.</para>
/// </summary>
public class APackageUpdateStoresAnAddedMembersDataTest(ITestOutputHelper output) : UpdateScenarioBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).AddPluginCatalog();

    private string Package => $"Pkg{Suffix}";
    private string TypePath => $"{Package}/Tables";
    private string InstancePath => $"{TypePath}/rating";
    private string ContentType => $"Tables{Suffix}";

    private PackageManifest Manifest(string version) => new()
    {
        Id = Package,
        Name = Package,
        Kind = PackageKind.NodeRepo,
        TargetPartition = Package,
        SourceFolder = Package,
        Version = version,
    };

    private static PackageFile Node(string id, string ns, string nodeType, Dictionary<string, object> content) =>
        new($"{(ns.Length == 0 ? id + "/index" : ns + "/" + id)}.json",
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["$type"] = "MeshNode",
                ["id"] = id,
                ["namespace"] = ns,
                ["name"] = id,
                ["nodeType"] = nodeType,
                ["content"] = content,
            }));

    private PackageFile Root() => Node(Package, "", "Markdown",
        new() { ["$type"] = "MarkdownContent", ["content"] = "# probe package" });

    private PackageFile TypeNode() => Node("Tables", Package, MeshNode.NodeTypePath, new()
    {
        ["$type"] = "NodeTypeDefinition",
        ["description"] = "Updates-suite probe: a content record a later version adds a member to.",
        ["configuration"] = $"config => config.WithContentType<{ContentType}>().AddDefaultLayoutAreas()"
            + ".AddLayout(layout => layout.WithView(\"Overview\", UpdateProbeAreas.Overview))",
    });

    private PackageFile Source(string marker, bool withAddedMember) => Node("code", $"{TypePath}/Source", "Code", new()
    {
        ["$type"] = "CodeConfiguration",
        ["language"] = "csharp",
        ["code"] = Code(marker) + $$"""

            public record {{ContentType}}
            {
                public string? Source { get; init; }
                {{(withAddedMember ? "public int[]? AddedMember { get; init; }" : "")}}
            }
            """,
    });

    private PackageFile Instance(string source, int[]? addedMember)
    {
        var content = new Dictionary<string, object> { ["$type"] = ContentType, ["source"] = source };
        if (addedMember is not null)
            content["addedMember"] = addedMember;
        return Node("rating", TypePath, TypePath, content);
    }

    private async Task InstallAndActivateN()
    {
        PackageFile[] files = [Root(), TypeNode(), Source("N", withAddedMember: false), Instance("v1", null)];
        await PackageInstaller.Install(Mesh, Manifest("1.0.0"), files, "n")
            .Take(1)
            .Should().Within(Step + Step).Emit("the initial install must complete",
                cancellationToken: TestContext.Current.CancellationToken);
        await DefinitionWhere(TypePath,
            d => d.CompilationStatus == CompilationStatus.Ok && !string.IsNullOrEmpty(d.LatestAssemblyPath),
            "the installed type must compile");
        await AssertServes(InstancePath, "N", "the instance is live on build N");
    }

    private async Task AssertAddedMemberStored()
    {
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var stored = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => storage.Read(InstancePath, Mesh.JsonSerializerOptions).Take(1))
            .Where(n => n?.Content is not null)
            .Select(n => JsonSerializer.SerializeToElement(n!.Content, n.Content!.GetType(), Mesh.JsonSerializerOptions))
            .Where(c => c.TryGetProperty("source", out var s) && s.GetString() == "v2")
            .Take(1)
            .Should().Within(Step).Emit("the update must persist the node it ships",
                cancellationToken: TestContext.Current.CancellationToken);
        stored.TryGetProperty("addedMember", out var member).Should()
            .BeTrue($"after an update the stored content equals the package's, added members included: {stored}");
        member.GetRawText().Should().Be("[1,2,3]");
    }

    [Fact(Timeout = 300_000)]
    public async Task AFullUpdate_StoresTheDataOfTheMemberItAdds()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await InstallAndActivateN();

        PackageFile[] files = [Root(), TypeNode(), Source("N1", withAddedMember: true), Instance("v2", [1, 2, 3])];
        await PackageInstaller.Install(Mesh, Manifest("1.1.0"), files, "n1")
            .Take(1)
            .Should().Within(Step + Step).Emit("the full update must complete",
                cancellationToken: TestContext.Current.CancellationToken);

        await AssertAddedMemberStored();
    }

    [Fact(Timeout = 300_000)]
    public async Task AnIncrementalUpdate_StoresTheDataOfTheMemberItAdds()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await InstallAndActivateN();

        PackageFile[] changed = [Source("N1", withAddedMember: true), Instance("v2", [1, 2, 3])];
        var manifest = new ModuleManifest
        {
            ModuleVersion = "v2",
            Files = changed.Append(Root()).Append(TypeNode()).ToImmutableSortedDictionary(
                f => f.RelativePath, f => $"v2:{f.RelativePath}", StringComparer.Ordinal),
        };
        await PackageInstaller.InstallNodeRepoDelta(Mesh, Manifest("1.1.0"), manifest, changed, [], "n1")
            .Take(1)
            .Should().Within(Step + Step).Emit("the incremental update must complete",
                cancellationToken: TestContext.Current.CancellationToken);

        await AssertAddedMemberStored();
    }
}
