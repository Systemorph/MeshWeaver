using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>A PLATFORM interface the declaring module implements over the account copies its dependents
/// contribute — the shape of Mail.MicrosoftGraph's <c>IMailCopySwitch</c> over <c>IMailAccountCopy</c>.</summary>
public interface ICopySwitchView
{
    /// <summary>Every account copy the switch was given, in order, each naming the engine it runs on.</summary>
    IReadOnlyList<string> Copies { get; }
}

/// <summary>
/// 🚨 <b>A contributor resolves its OWN contribution of another module's type</b> (MeshWeaver#9539).
/// Mail.Gmail registers the Mail.MicrosoftGraph-declared <c>MailCopyEngine</c> (a <i>contribution</i>:
/// held in Gmail's container under its index key) and, in the next registration, an
/// <c>IMailAccountCopy</c> whose factory asks its own container for <c>MailCopyEngine</c> — unkeyed. The
/// unkeyed resolve missed the keyed registration, and the cross-container fallback skipped the
/// requester's own contributions ("its container registers itself"), so nothing answered: the
/// Mail.MicrosoftGraph generation's switch could not be built and every live swap of it — and of
/// MeshWeaver.AI, which re-binds it as a dependent — failed with "The requested service
/// 'MeshWeaver.Mail.MailCopy.MailCopyEngine' has not been registered" (memex-cloud, 667 lines in 24 h,
/// 2026-12-18). Two real modules emitted by Roslyn into a real mesh; nothing is mocked.
/// Negative control: without the requester's own contributions in <c>ModuleServices.ElsewhereSeenFrom</c>
/// the swap test is red with exactly that message; the boot test pins that the boot answer (which the
/// root's stand-in used to give) does not change.
/// </summary>
public sealed class AContributorResolvesItsOwnContributionTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Declaring = "MeshWeaver.Test.CopyDeclaring";
    private const string Contributor = "MeshWeaver.Test.CopyContributor";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly string root = Path.Combine(Path.GetTempPath(), "own-contribution-" + Guid.NewGuid().ToString("N"));
    private string? declaringV1;
    private string DeclaringV1 => declaringV1 ??= Write(Declaring, "g1", DeclaringSource, []);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        var contributor = Write(Contributor, "g1", ContributorSource, [MetadataReference.CreateFromFile(DeclaringV1)]);
        return base.ConfigureMesh(builder).InstallAssemblies(DeclaringV1, contributor);
    }

    private ModuleContexts Contexts => Mesh.ServiceProvider.GetRequiredService<ModuleContexts>();

    [Fact]
    public void AtBoot_TheContributedCopyResolvesTheEngineItsModuleContributed()
    {
        Mesh.ServiceProvider.GetServices<IncompatibleModule>()
            .Where(m => m.Name is Declaring or Contributor)
            .Select(m => $"{m.Name}: {m.Error}")
            .Should().BeEmpty("both modules' shared instances can be built");
        Mesh.ServiceProvider.GetRequiredService<ICopySwitchView>().Copies.Should().Equal(["own", "contributed on contributor-engine"],
            "the contributor's account copy resolves the engine the SAME module contributed, unkeyed");
    }

    [Fact(Timeout = 180_000)]
    public async Task ALiveSwapOfTheDeclaringModule_BuildsTheContributorsCopy_AndGoesLive()
    {
        var ct = TestContext.Current.CancellationToken;
        var declaring = Contexts.Current(Declaring);
        declaring.Should().NotBeNull("the declaring module is loaded at boot");
        declaring?.Services.Should().NotBeNull("the declaring module's services live in a container of their own — the shape under test");
        var updater = Mesh.ServiceProvider.GetRequiredService<ModuleLiveUpdater>();

        var outcome = await updater.Swap(Write(Declaring, "g2", DeclaringSource, []), "test: own contribution")
            .Timeout(Budget).Await(ct);

        outcome.Kind.Should().Be(ModuleSwapKind.Live, outcome.Reason);
        Mesh.ServiceProvider.GetRequiredService<ICopySwitchView>().Copies.Should().Equal(["own", "contributed on contributor-engine"],
            "after the swap the re-bound contributor still serves its copy over its own engine");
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

    private const string DeclaringSource = """
        using System.Collections.Generic;
        using System.Linq;
        using Microsoft.Extensions.DependencyInjection;
        [assembly: MeshWeaver.Test.CopyDeclaring.Module]
        namespace MeshWeaver.Test.CopyDeclaring;
        public sealed class Engine(string name) { public string Name { get; } = name; }
        public interface IAccountCopy { string Describe(); }
        public sealed class OwnCopy : IAccountCopy { public string Describe() => "own"; }
        public sealed class CopySwitch(IEnumerable<IAccountCopy> copies) : MeshWeaver.Graph.Test.ICopySwitchView
        {
            public IReadOnlyList<string> Copies { get; } = copies.Select(c => c.Describe()).ToArray();
        }
        public sealed class ModuleAttribute : MeshWeaver.Mesh.MeshNodeProviderAttribute
        {
            public override IEnumerable<MeshWeaver.Mesh.MeshNode> Nodes =>
                [new MeshWeaver.Mesh.MeshNode("CopyDeclaringProbe") { Name = "declaring", NodeType = "Markdown" }
                    .WithGlobalServiceRegistry(services => services
                        .AddSingleton<IAccountCopy, OwnCopy>()
                        .AddSingleton<MeshWeaver.Graph.Test.ICopySwitchView, CopySwitch>())];
        }
        """;

    private const string ContributorSource = """
        using System.Collections.Generic;
        using Microsoft.Extensions.DependencyInjection;
        using MeshWeaver.Test.CopyDeclaring;
        [assembly: MeshWeaver.Test.CopyContributor.Module]
        namespace MeshWeaver.Test.CopyContributor;
        public sealed class ContributedCopy(Engine engine) : IAccountCopy { public string Describe() => "contributed on " + engine.Name; }
        public sealed class ModuleAttribute : MeshWeaver.Mesh.MeshNodeProviderAttribute
        {
            public override IEnumerable<MeshWeaver.Mesh.MeshNode> Nodes =>
                [new MeshWeaver.Mesh.MeshNode("CopyContributorProbe") { Name = "contributor", NodeType = "Markdown" }
                    .WithGlobalServiceRegistry(services => services
                        .AddSingleton(_ => new Engine("contributor-engine"))
                        .AddSingleton<IAccountCopy>(sp => new ContributedCopy(sp.GetRequiredService<Engine>())))];
        }
        """;

    private string Write(string module, string generation, string source, MetadataReference[] extra)
    {
        var references = PlatformReferences.Platform()
            .Add(MetadataReference.CreateFromFile(typeof(ICopySwitchView).Assembly.Location))
            .AddRange(extra);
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
