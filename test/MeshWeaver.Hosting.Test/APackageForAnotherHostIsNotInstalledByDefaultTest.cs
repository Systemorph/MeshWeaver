using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The default install skips a package whose declared hosts exclude the host this deployment states
/// (MeshWeaver#9199), whichever lane selected it. Driven through the real pass over a source that records
/// what it is asked to deliver: a package that is never fetched is never installed. The packages that name
/// no host, or this one, are the control. A deployment that states no host is the derived class.
/// </summary>
public class APackageForAnotherHostIsNotInstalledByDefaultTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>What the deployment states as its host.</summary>
    protected virtual string? HostPlatform => "linux";

    /// <summary>What the pass must ask for.</summary>
    protected virtual IReadOnlyList<string> Expected => ["AnyHost", "ThisHost"];

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddPluginCatalog()
        .ConfigureServices(services => services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [PackageHosts.ConfigurationKey] = HostPlatform })
            .Build()));

    [Fact(Timeout = 240_000)]
    public async Task TheDefaultInstall_AsksOnlyForWhatRunsHere()
    {
        var source = new RecordingSource(
        [
            Package("AnyHost", preInstalled: true),
            Package("ThisHost", preInstalled: true, "mac", "Linux"),
            Package("OtherBaseline", preInstalled: true, "mac"),
            Package("OtherNamed", preInstalled: false, "mac"),
        ]);

        await Mesh.ServiceProvider.GetRequiredService<InstanceAutoRegistrationService>()
            .InstallFrom([new ConfiguredPackageSource(source, "HEAD", "Plugins")], baseline: true,
                wanted: [new PluginGrantEntry { Source = "Plugins", PackageId = "OtherNamed" }])
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        Assert.Equal(Expected, source.Asked.Order(StringComparer.Ordinal));
    }

    /// <summary>A record that names a package its host cannot run is told so at Error; any other skip is Information.</summary>
    [Theory]
    [InlineData(true, LogLevel.Error)]
    [InlineData(false, LogLevel.Information)]
    public void ASkipIsAnErrorOnlyWhenTheRecordNamesThePackage(bool named, LogLevel level)
    {
        var log = new CapturingLogger();

        Assert.False(InstanceAutoRegistrationService.RunsHere(log, Package("OtherNamed", false, "mac"), "linux", named));

        Assert.Single(log.Lines);
        Assert.Equal(level == LogLevel.Error ? 1 : 0, log.Errors.Count);
    }

    private static PackageManifest Package(string id, bool preInstalled, params string[] hosts) => new()
    {
        Id = id, Name = id, Source = "Plugins", Version = "1.0.0", TargetPartition = id, Tier = "free",
        PreInstalled = preInstalled, Hosts = hosts.Length == 0 ? null : [.. hosts],
    };

    /// <summary>Lists the given packages and records the ids whose files are asked for.</summary>
    private sealed class RecordingSource(IReadOnlyList<PackageManifest> packages) : IPackageSource
    {
        private ImmutableHashSet<string> asked = [];

        public IReadOnlyCollection<string> Asked => asked;

        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) => Observable.Return(packages);

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Defer(() =>
            {
                ImmutableInterlocked.Update(ref asked, set => set.Add(package.Id));
                return Observable.Return((IReadOnlyList<PackageFile>)[]);
            });
    }
}

/// <summary>A deployment that states no host installs what it installed before the gate existed.</summary>
public class ADeploymentThatStatesNoHostInstallsAsBeforeTest(ITestOutputHelper output)
    : APackageForAnotherHostIsNotInstalledByDefaultTest(output)
{
    /// <inheritdoc />
    protected override string? HostPlatform => null;

    /// <inheritdoc />
    protected override IReadOnlyList<string> Expected => ["AnyHost", "OtherBaseline", "OtherNamed", "ThisHost"];
}
