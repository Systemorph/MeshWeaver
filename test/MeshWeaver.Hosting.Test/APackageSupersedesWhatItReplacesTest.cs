using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A package that DECLARES it supersedes others retires them</b> (<c>Doc/Architecture/PackageSupersession</c>).
/// The pure decision is pinned here; the retirement runs against a real mesh below.
/// </summary>
public class PackageSupersessionDecisionTest
{
    private static PackageManifest Pkg(string id, string source = "PartnerRe", params string[] supersedes) =>
        new() { Id = id, Name = id, Source = source, Version = "4.10", TargetPartition = id, Supersedes = [.. supersedes] };

    [Fact]
    public void ADeclaration_RetiresEachNamedId()
    {
        var esl = Pkg("Esl", "PartnerRe", "EslOfficeSync", "EslUnderwriting");
        var (retire, refused) = PackageSupersession.Decide([esl], [esl]);
        Assert.Empty(refused);
        Assert.Equal(["EslOfficeSync", "EslUnderwriting"], retire.Select(r => r.Superseded));
        Assert.All(retire, r => Assert.Equal("Esl", r.SupersededBy));
    }

    /// <summary>The negative control: no declaration, nothing retired — however much it looks like a leftover.</summary>
    [Fact]
    public void NoDeclaration_RetiresNothing()
    {
        var (retire, refused) = PackageSupersession.Decide([Pkg("Esl")], [Pkg("Esl"), Pkg("EslOfficeSync")]);
        Assert.Empty(retire);
        Assert.Empty(refused);
    }

    [Fact]
    public void ItselfAMalformedIdAndAnotherSourcesPackage_AreRefused()
    {
        var b = Pkg("B", "PartnerRe", "B", "a/b", " Padded", "Crm");
        var (retire, refused) = PackageSupersession.Decide([b], [b, Pkg("Crm", "Plugins")]);
        Assert.Empty(retire);
        Assert.Equal(4, refused.Count);
        Assert.Contains(refused, r => r.Contains("installed from the source Plugins"));
    }

    [Fact]
    public void TheRequestId_IsStablePerVersion_AndNewForANewVersion()
    {
        var one = new PackageSupersession.Retirement("EslOfficeSync", "Esl", "4.10");
        Assert.Equal(PackageSupersession.RequestIdFor(one), PackageSupersession.RequestIdFor(one with { }));
        Assert.NotEqual(PackageSupersession.RequestIdFor(one), PackageSupersession.RequestIdFor(one with { Version = "4.11" }));
        Assert.StartsWith("supersede-EslOfficeSync-by-Esl-", PackageSupersession.RequestIdFor(one));
    }
}

/// <summary>
/// The retirement against a real mesh: a rename A→B whose B declares <c>supersedes: [A]</c> retires A —
/// install record and partition — and the orphan a consolidation leaves (partition and package root,
/// NO install record, a type that can never compile) goes the same way; user data refuses it; a
/// re-run writes nothing; and nothing happens without the declaration.
/// </summary>
public class APackageSupersedesWhatItReplacesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder).AddPluginCatalog();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();
    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
    private ILogger Log => Mesh.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger<APackageSupersedesWhatItReplacesTest>()
                           ?? NullLogger<APackageSupersedesWhatItReplacesTest>.Instance;

    private Task Record(string id, CancellationToken ct, string[]? supersedes = null, string[]? requires = null) =>
        Access.RunAsSystem(() => NodeFactory.CreateOrUpdateNode(MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{id}") with
            {
                NodeType = PackageInstaller.PackageNodeType,
                Name = id,
                State = MeshNodeState.Active,
                Content = new PackageManifest
                {
                    Id = id, Name = id, Source = "PartnerRe", Version = "4.10", TargetPartition = id,
                    InstalledAtUtc = new DateTimeOffset(2026, 10, 12, 19, 44, 0, TimeSpan.Zero),
                    Supersedes = [.. supersedes ?? []],
                    Requires = [.. requires ?? []],
                },
            })).Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>The package's own seed, written as the installer writes it (System), with a NodeType whose
    /// configuration can never compile and a node typed by it — the incident's <c>EslOfficeSync/Connection</c>
    /// shape, whose hub never answers a recursive delete's validation.</summary>
    private Task Seed(string partition, CancellationToken ct, string? userNodeBy = null)
    {
        MeshNode Sys(MeshNode n) => n with { CreatedBy = WellKnownUsers.System, State = MeshNodeState.Active };
        var nodes = new List<MeshNode>
        {
            Sys(MeshNode.FromPath(partition) with { NodeType = PackageUninstallExecutor.SupersededRootNodeType, Name = partition }),
            Sys(MeshNode.FromPath($"{partition}/README") with { NodeType = "Markdown", Name = "README" }),
            Sys(MeshNode.FromPath($"{partition}/Connection") with
            {
                NodeType = "NodeType",
                Name = "Connection",
                Content = new NodeTypeDefinition { Configuration = "this is not C# and never compiles" },
            }),
            Sys(MeshNode.FromPath($"{partition}/Connections/AzureSql") with { NodeType = $"{partition}/Connection", Name = "AzureSql" }),
        };
        if (userNodeBy is not null)
            nodes.Add(MeshNode.FromPath($"{partition}/Notes") with { NodeType = "Markdown", Name = "Notes", CreatedBy = userNodeBy, State = MeshNodeState.Active });
        return Storage.WriteMany(nodes, Mesh.JsonSerializerOptions).Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private Task<bool> Exists(string path, CancellationToken ct) =>
        Storage.Read(path, Mesh.JsonSerializerOptions).Take(1).DefaultIfEmpty(null)
            .Select(n => n is not null).Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<PackageUninstallRequest> Settled(string path, CancellationToken ct) =>
        Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path))
            .Select(n => n.ContentAs<PackageUninstallRequest>(Mesh.JsonSerializerOptions))
            .OfType<PackageUninstallRequest>()
            .Where(r => PackageUninstallStatus.IsTerminal(r.Status) || r.Status == PackageUninstallStatus.AwaitingConfirmation)
            .Select(KeyedOutcome.Of)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>Rename A→B: B's install record declares <c>supersedes: [A]</c>; A's install record and its
    /// partition (uncompilable leftover type included) are gone, B is untouched, and a re-run writes nothing.</summary>
    [Fact(Timeout = 240_000)]
    public async Task ARename_RetiresTheOldPackage_RecordAndPartition_AndIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed("OldName", ct);
        await Record("OldName", ct);
        await Record("NewName", ct, supersedes: ["OldName"]);

        var outcome = await PackageSupersession.Retire(Mesh, Log).Timeout(TestTimeouts.Convergence).Await(ct);
        var path = Assert.Single(outcome.Requested);
        var request = await Settled(path, ct);

        Assert.True(request.Status == PackageUninstallStatus.Done, $"{request.Status}: {request.Failure} | {string.Join(" / ", request.Log)}");
        Assert.Equal("NewName", request.SupersededBy);
        Assert.False(await Exists($"{PackageInstaller.InstalledPartition}/OldName", ct), "the old install record is removed");
        Assert.False(await Exists("OldName/Connections/AzureSql", ct), "a node of a type that never compiles does not block the teardown");
        Assert.False(await Exists("OldName", ct), "the old partition root is gone");
        Assert.True(await Exists($"{PackageInstaller.InstalledPartition}/NewName", ct), "the superseding package is untouched");

        var again = await PackageSupersession.Retire(Mesh, Log).Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.Empty(again.Requested);
        Assert.Equal(["OldName"], again.NotHere);
    }

    /// <summary>The orphan seen on partnerre-test: partition, package root and an uncompilable type, but NO
    /// install record — <c>uninstall_package</c> refuses it; the declaration retires it.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AnOrphanWithoutAnInstallRecord_IsRetiredByTheDeclaration()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed("EslOfficeSync", ct);
        await Record("Esl", ct, supersedes: ["EslOfficeSync"]);

        var outcome = await PackageSupersession.Retire(Mesh, Log).Timeout(TestTimeouts.Convergence).Await(ct);
        var request = await Settled(Assert.Single(outcome.Requested), ct);

        Assert.True(request.Status == PackageUninstallStatus.Done, $"{request.Status}: {request.Failure} | {string.Join(" / ", request.Log)}");
        Assert.False(await Exists("EslOfficeSync/Connections/AzureSql", ct));
        Assert.False(await Exists("EslOfficeSync/Connection", ct), "the leftover NodeType goes with its partition");
        Assert.False(await Exists("EslOfficeSync", ct));
    }

    /// <summary>User data refuses the retirement by name, and nothing is touched — not the record, not a node.</summary>
    [Fact(Timeout = 240_000)]
    public async Task UserDataInTheOldPartition_RefusesByName_AndTouchesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed("OldName", ct, userNodeBy: "alice");
        await Record("OldName", ct);
        await Record("NewName", ct, supersedes: ["OldName"]);

        var outcome = await PackageSupersession.Retire(Mesh, Log).Timeout(TestTimeouts.Convergence).Await(ct);
        var request = await Settled(Assert.Single(outcome.Requested), ct);

        Assert.Equal(PackageUninstallStatus.Failed, request.Status);
        Assert.Contains("created by people", request.Failure ?? "");
        Assert.Contains("OldName/Notes by alice", request.Failure ?? "");
        Assert.True(await Exists($"{PackageInstaller.InstalledPartition}/OldName", ct), "the install record stays");
        Assert.True(await Exists("OldName/Notes", ct), "the user's node stays");
        Assert.True(await Exists("OldName/README", ct), "the seed stays");
    }

    /// <summary>Another installed package still requires the old one: refused by name, nothing touched.</summary>
    [Fact(Timeout = 240_000)]
    public async Task ARequiredPackage_IsRefusedByName()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed("OldName", ct);
        await Record("OldName", ct);
        await Record("NewName", ct, supersedes: ["OldName"]);
        await Record("Dependent", ct, requires: ["OldName@^1.0.0"]);

        var outcome = await PackageSupersession.Retire(Mesh, Log).Timeout(TestTimeouts.Convergence).Await(ct);
        var request = await Settled(Assert.Single(outcome.Requested), ct);

        Assert.Equal(PackageUninstallStatus.Failed, request.Status);
        Assert.Contains("required by the installed package(s) Dependent", request.Failure ?? "");
        Assert.True(await Exists($"{PackageInstaller.InstalledPartition}/OldName", ct));
        Assert.True(await Exists("OldName/README", ct));
    }

    /// <summary>The negative control: the same leftover, no declaration — nothing is requested and nothing moves.</summary>
    [Fact(Timeout = 240_000)]
    public async Task WithoutTheDeclaration_NothingHappens()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed("OldName", ct);
        await Record("OldName", ct);
        await Record("NewName", ct);

        var outcome = await PackageSupersession.Retire(Mesh, Log).Timeout(TestTimeouts.Convergence).Await(ct);

        Assert.Empty(outcome.Requested);
        Assert.True(await Exists($"{PackageInstaller.InstalledPartition}/OldName", ct));
        Assert.True(await Exists("OldName/README", ct));
    }
}
