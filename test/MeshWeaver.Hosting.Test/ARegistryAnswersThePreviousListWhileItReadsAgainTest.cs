using System;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver.Plugins#7719: right after a publish, the registry's index waited out a read of every
/// module's records on the share. When that took longer than the answer deadline the caller got a 503,
/// for a list the registry had known a moment before.
/// <see cref="ModuleLandingService.ServesPreviousListWhileReading"/> answers that list meanwhile.
///
/// <para>Deterministic: every read of the volume after the first is held at its publish point
/// until the test releases it, so "while it reads" is a state and not a race.</para>
/// </summary>
public class ARegistryAnswersThePreviousListWhileItReadsAgainTest : IDisposable
{
    private const string Module = "Acme.Served";
    private const string Platform = "plat-a";
    private static readonly byte[] Bytes = File.ReadAllBytes(typeof(ModuleLandingService).Assembly.Location);

    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-previous-" + Guid.NewGuid().ToString("N"));
    private readonly ReplaySubject<Unit> held = new();
    private int reads;
    private int released;

    public ARegistryAnswersThePreviousListWhileItReadsAgainTest() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        Volatile.Write(ref released, 1);
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* a temp directory that outlives the test is harmless */ }
        catch (UnauthorizedAccessException) { /* likewise */ }
        GC.SuppressFinalize(this);
    }

    private ModuleLandingService Registry(bool servesPrevious) => new(null, root, null, platformIdentity: Platform)
    {
        ServesPreviousListWhileReading = servesPrevious,
        BeforeServedPublish = _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
                return; // the list the registry knows before the publish under test
            held.OnNext(Unit.Default);
            SpinWait.SpinUntil(() => Volatile.Read(ref released) == 1, TestTimeouts.CrossSilo);
        },
    };

    /// <summary>The defect's shape: a poll that arrives while the read after a publish is running.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APollDuringTheRead_GetsThePreviousList_AndTheNewOneFollowsByItself()
    {
        var ct = TestContext.Current.CancellationToken;
        using var registry = Registry(servesPrevious: true);
        await Shelve(registry, "1.0.0");
        Assert.Equal("1.0.0", await ServedVersion(registry));

        await Shelve(registry, "2.0.0");
        await held.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        Assert.Equal("1.0.0", await ServedVersion(registry));

        Volatile.Write(ref released, 1);
        await Until(registry, "2.0.0");
    }

    /// <summary>Several publishes while one read is running share one further read, and the list ends on
    /// the newest of them.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWaveOfPublishes_CostsOneReadAtATime_AndEndsOnTheNewest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var registry = Registry(servesPrevious: true);
        await Shelve(registry, "1.0.0");
        Assert.Equal("1.0.0", await ServedVersion(registry));

        await Shelve(registry, "2.0.0");
        await held.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        foreach (var version in new[] { "3.0.0", "4.0.0", "5.0.0" })
        {
            await Shelve(registry, version);
            Assert.Equal("1.0.0", await ServedVersion(registry));
        }
        Assert.Equal(2, Volatile.Read(ref reads));

        Volatile.Write(ref released, 1);
        await Until(registry, "5.0.0");
        Assert.Equal(3, Volatile.Read(ref reads));
    }

    /// <summary>The compile half of the dependency floor must see this process's own writes, so its read
    /// waits although the registry's does not.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AReaderThatNeedsItsOwnWrites_StillWaitsForTheRead()
    {
        var ct = TestContext.Current.CancellationToken;
        using var registry = Registry(servesPrevious: true);
        await Shelve(registry, "1.0.0");
        Assert.Equal("1.0.0", await ServedVersion(registry));
        await Shelve(registry, "2.0.0");
        await held.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        using var answer = new ReplaySubject<string?>();
        using var _ = registry.GetServedActivationAfterOwnWrites().Select(VersionIn).Subscribe(answer);
        Volatile.Write(ref released, 1);

        Assert.Equal("2.0.0", await answer.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct));
    }

    /// <summary>Negative control: with the switch off, the read after a local write waits, as before.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WithoutTheSwitch_ThePollWaitsForTheNewList()
    {
        var ct = TestContext.Current.CancellationToken;
        using var registry = Registry(servesPrevious: false);
        await Shelve(registry, "1.0.0");
        Assert.Equal("1.0.0", await ServedVersion(registry));

        await Shelve(registry, "2.0.0");
        using var answer = new ReplaySubject<string?>();
        using var _ = registry.GetServedActivation().Select(VersionIn).Subscribe(answer);
        await held.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        Volatile.Write(ref released, 1);

        Assert.Equal("2.0.0", await answer.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string? VersionIn(ModuleActivationList list) =>
        list.Entries.SingleOrDefault(e => e.Name == Module)?.Version;

    private static Task<string?> ServedVersion(ModuleLandingService registry) =>
        registry.GetServedActivation().Select(VersionIn).Timeout(TestTimeouts.Convergence).Await(Ct);

    private static Task Until(ModuleLandingService registry, string version) =>
        Observable.Interval(TimeSpan.FromMilliseconds(50))
            .SelectMany(_ => registry.GetServedActivation())
            .FirstAsync(list => VersionIn(list) == version)
            .Timeout(TestTimeouts.Convergence).Await(Ct);

    private static Task Shelve(ModuleLandingService registry, string version) =>
        registry.ShelveModule(Module, [(Module + ".dll", Bytes)], Platform, "Plugins/" + Module, version,
                staticAssets: [("wwwroot/version.txt", Encoding.UTF8.GetBytes(version))])
            .Timeout(TestTimeouts.Convergence).Await(Ct);
}
