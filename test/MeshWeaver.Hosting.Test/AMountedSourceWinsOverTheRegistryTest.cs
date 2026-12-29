using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9447: an instance mounts its own repository for a package and follows a registry that
/// lists the same package id. The registry pass took its own build, removed the nodes only the mounted
/// repository ships and recorded the registry as the origin, so the mount never got the package back.
///
/// <para>The rule under test: a repository the configuration still mounts wins; one it no longer mounts
/// is a former source, and the registry takes over. Observed as the first thing an apply does, which is
/// to fetch the candidate's files, and as the install record.</para>
/// </summary>
public class AMountedSourceWinsOverTheRegistryTest(ITestOutputHelper output)
    : MeshWeaver.Hosting.Monolith.TestBase.MonolithMeshTestBase(output)
{
    private const string MountedUrl = "https://github.com/example/own-packages.git";
    private const string Mounted = "github.com/example/own-packages";
    private const string NoLongerMounted = "github.com/example/former-packages";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddPluginCatalog()
        .ConfigureServices(services => services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PluginCatalog:Sources:0:RepoPath"] = MountedUrl,
                ["PluginCatalog:Sources:0:Subdir"] = "",
                ["PluginCatalog:Sources:0:Format"] = "node",
                ["PluginCatalog:Sources:0:Name"] = "Own",
            })
            .Build()));

    private sealed class Registry : IPackageSource
    {
        private int fetches;

        public int Fetches => Volatile.Read(ref fetches);

        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
            Observable.Return((IReadOnlyList<PackageManifest>)[]);

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Defer(() =>
            {
                Interlocked.Increment(ref fetches);
                return Observable.Throw<IReadOnlyList<PackageFile>>(new InvalidOperationException("the apply got this far"));
            });
    }

    private static PackageManifest Package(string id, string version) => new()
    {
        Id = id, Name = id, Source = "Own", Version = version, TargetPartition = id, Kind = PackageKind.NodeRepo,
        ModuleVersion = $"hash-of-{version}", UpdatePolicy = PackageUpdatePolicy.Auto, AutoUpdate = true,
    };

    private async Task<(int Fetches, PackageManifest Record)> RegistryPass(string id, string installedFrom, CancellationToken ct)
    {
        var path = $"{PackageInstaller.InstalledPartition}/{id}";
        await InstallRecordGate.Write(Mesh, MeshNode.FromPath(path) with
            {
                NodeType = PackageInstaller.PackageNodeType, Name = id, State = MeshNodeState.Active,
                Content = Package(id, "4.22.0") with { Origin = installedFrom },
            }, PackageRecordWriteIntent.CreateAllowed, NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);

        var registry = new Registry();
        var mounted = Mesh.ServiceProvider.GetRequiredService<RegistryUpdateReconciler>().MountedOrigins();
        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                PackageUpdateReconciler.ReconcileInstalled(Mesh, registry, "HEAD", [Package(id, "4.23.1")],
                    "Served by registry 'test'", NullLogger.Instance, mounted: mounted))
            .Timeout(TestTimeouts.Convergence).Await(ct);

        var node = await Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>()
            .Read(path, Mesh.JsonSerializerOptions).Take(1).Timeout(TestTimeouts.Convergence).Await(ct);
        var record = node?.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions);
        Assert.NotNull(record);
        return (registry.Fetches, record);
    }

    /// <summary>The reported case: the mounted repository keeps its package.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APackageFromAMountedRepository_IsLeftToThatMount()
    {
        var (fetches, record) = await RegistryPass("OwnPackage", Mounted, TestContext.Current.CancellationToken);

        Assert.Equal(0, fetches);
        Assert.Equal("4.22.0", record.Version);
        Assert.Equal(Mounted, record.Origin);
        Assert.Null(record.HeldUpdate);
    }

    /// <summary>Control: the repository a package used to come from is no longer mounted, so the registry
    /// takes the package over, as when a package moves.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APackageFromARepositoryNoLongerMounted_FollowsTheRegistry() =>
        Assert.NotEqual(0, (await RegistryPass(
            "MovedPackage", NoLongerMounted, TestContext.Current.CancellationToken)).Fetches);

    /// <summary>Control: a package installed from the registry keeps updating from it, whatever is mounted.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APackageFromTheRegistry_FollowsTheRegistry() =>
        Assert.NotEqual(0, (await RegistryPass("RegistryPackage",
            InstallOrigin.ForRegistry("https://registry.example.com"), TestContext.Current.CancellationToken)).Fetches);

    /// <summary>What counts as declared: every listed source, or the single legacy one when none is listed.</summary>
    [Fact]
    public void TheDeclaredOrigins_AreTheListedSources_ElseTheLegacyOne()
    {
        static IConfiguration Config(params (string Key, string Value)[] values) => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => $"PluginCatalog:{v.Key}", v => (string?)v.Value)).Build();
        var legacy = ("SourceRepoPath", "https://github.com/example/legacy");

        Assert.Empty(PackageSources.DeclaredOrigins(Config()));
        Assert.Equal(["github.com/example/legacy#catalog"], PackageSources.DeclaredOrigins(Config(legacy)));
        Assert.Equal([Mounted + "#packages"], PackageSources.DeclaredOrigins(
            Config(legacy, ("Sources:0:RepoPath", MountedUrl), ("Sources:0:Subdir", "packages"))));
    }
}
