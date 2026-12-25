using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>A PLATFORM class a module registers as a singleton: the assembly that declares it is bound by the
/// image, as the content indexing observer's is.</summary>
public sealed class SharedWorker : IDisposable
{
    /// <summary>Whether its owner disposed it.</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc />
    public void Dispose() => Disposed = true;
}

/// <summary>A PLATFORM interface the same module serves over its worker.</summary>
public interface ISharedWorkerView
{
    /// <summary>The worker the serving generation holds.</summary>
    SharedWorker Worker { get; }
}

/// <summary>
/// 🚨 <b>A generation a live swap builds holds its OWN instance of a platform class it registers</b>
/// (MeshWeaver.Plugins#8524). The module registers <see cref="SharedWorker"/> and, over it,
/// <see cref="ISharedWorkerView"/>. Inside the module the worker is held under an index key, so the view's
/// factory reaches it through the root's forwarder, which answers from the CURRENT generation: while N+1 is
/// built, that is N. N+1's view captured N's worker, N was retired and disposed it, and N+1 served a disposed
/// worker until the process ended. A real module emitted by Roslyn into a real mesh; nothing is mocked.
/// </summary>
public sealed class AStagedGenerationHoldsItsOwnPlatformServiceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Module = "MeshWeaver.Test.SharedWorkerModule";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly string root = Path.Combine(Path.GetTempPath(), "staged-own-service-" + Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).InstallAssemblies(Write(Module, "g1", Source));

    private SharedWorker Served => Mesh.ServiceProvider.GetRequiredService<ISharedWorkerView>().Worker;
    private SharedWorker Registered => Mesh.ServiceProvider.GetRequiredService<SharedWorker>();

    [Fact(Timeout = 180_000)]
    public async Task AfterEveryLiveSwap_TheServedWorkerIsTheNewGenerationsOwn_AndAlive()
    {
        var ct = TestContext.Current.CancellationToken;
        var updater = Mesh.ServiceProvider.GetRequiredService<ModuleLiveUpdater>();
        var before = Served;
        before.Disposed.Should().BeFalse("the boot generation serves its own worker");
        before.Should().BeSameAs(Registered, "at boot the view and the registration are one worker");

        foreach (var generation in new[] { "g2", "g3" })
        {
            var outcome = await updater.Swap(Write(Module, generation, Source), "test: staged own service")
                .Timeout(Budget).Await(ct);

            outcome.Kind.Should().Be(ModuleSwapKind.Live, outcome.Reason);
            before.Disposed.Should().BeTrue("the replaced generation is retired and disposes its worker");
            var served = Served;
            served.Disposed.Should().BeFalse($"{generation} must not serve the worker its predecessor disposed");
            served.Should().BeSameAs(Registered, $"{generation}'s view holds {generation}'s own registration");
            before = served;
        }
    }

    [Fact]
    public void AScopeThatResolvedTheWorkerAndEnds_LeavesItAlive()
    {
        using (var scope = Mesh.ServiceProvider.CreateScope())
            scope.ServiceProvider.GetRequiredService<SharedWorker>().Should().BeSameAs(Served);
        Served.Disposed.Should().BeFalse("the module's generation owns the worker, not the scope that asked for it");
    }

    /// <summary>Disposes the mesh first, then deletes the emitted generations' directory.</summary>
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // A collectible context may still map a dll on some hosts; the temp root is unique per run.
        }
        catch (UnauthorizedAccessException)
        {
            // As above.
        }
    }

    private const string Source = """
        using System.Collections.Generic;
        using MeshWeaver.Graph.Test;
        using Microsoft.Extensions.DependencyInjection;
        [assembly: MeshWeaver.Test.SharedWorkerModule.Module]
        namespace MeshWeaver.Test.SharedWorkerModule;
        public sealed class View(SharedWorker worker) : ISharedWorkerView { public SharedWorker Worker { get; } = worker; }
        public sealed class ModuleAttribute : MeshWeaver.Mesh.MeshNodeProviderAttribute
        {
            public override IEnumerable<MeshWeaver.Mesh.MeshNode> Nodes =>
                [new MeshWeaver.Mesh.MeshNode("SharedWorkerProbe") { Name = "worker", NodeType = "Markdown" }
                    .WithGlobalServiceRegistry(services => services
                        .AddSingleton<SharedWorker>(_ => new SharedWorker())
                        .AddSingleton<ISharedWorkerView>(sp => new View(sp.GetRequiredService<SharedWorker>())))];
        }
        """;

    private string Write(string module, string generation, string source)
    {
        var references = PlatformReferences.Platform()
            .Add(MetadataReference.CreateFromFile(typeof(ISharedWorkerView).Assembly.Location));
        var compilation = CSharpCompilation.Create(module, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var buffer = new MemoryStream();
        var result = compilation.Emit(buffer);
        result.Success.Should().BeTrue(string.Join(Environment.NewLine,
            result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var directory = Path.Combine(root, "modules", $"{module}@{generation}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, module + ".dll");
        File.WriteAllBytes(path, buffer.ToArray());
        return path;
    }
}
