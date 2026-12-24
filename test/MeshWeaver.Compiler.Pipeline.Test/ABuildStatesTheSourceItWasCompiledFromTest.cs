using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Compiler;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🚨 MeshWeaver#9409 — a registry serves its OWN build of a NodeType to every other instance. When
/// it compiled that type itself (the source synced ahead of the sealed bake) the record named no
/// fingerprint for the bytes, the bundle went out as a legacy one, and every consumer holding a
/// fingerprinted build refused it. A compile now records the fingerprint of exactly the input it
/// consumed, keyed to the bytes' MVID. These cases run the REAL compiler and the real success stamp.
/// </summary>
public class ABuildStatesTheSourceItWasCompiledFromTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly string typePath = "type/BuiltSourceFingerprint" + Guid.NewGuid().ToString("N");

    private IMeshNodeCompilationService Compiler =>
        Mesh.ServiceProvider.GetRequiredService<IMeshNodeCompilationService>();

    private static readonly NodeTypeDefinition Definition = new()
    {
        Configuration = "config => config.WithContentType<BuiltFrom>()",
        BuildProvenance = BuildProvenance.StaleAdopted,
        AdoptedSourceFingerprint = "the-previous-bundle",
        LatestAssemblyMvid = "00000000-0000-0000-0000-0000000000a1",
        BuiltModuleVersionMvid = "00000000-0000-0000-0000-0000000000a1",
    };

    private MeshNode TypeNode(DateTimeOffset modified) => MeshNode.FromPath(typePath) with
    {
        NodeType = MeshNode.NodeTypePath,
        LastModified = modified,
        Content = Definition,
    };

    private MeshNode Source(DateTimeOffset modified, string code) => new("Probe", typePath + "/Source")
    {
        NodeType = "Code",
        LastModified = modified,
        Content = new CodeConfiguration { Language = "csharp", Code = code },
    };

    private static string Code(int answer) => $$"""
        public record BuiltFrom { public string Title { get; init; } = ""; }
        public static class BuiltFromApi { public static int Answer() => {{answer}}; }
        """;

    private async Task<NodeCompilationResult> Compile(DateTimeOffset modified, MeshNode source, CancellationToken ct)
    {
        var result = await Compiler.CompileAndGetConfigurations(TypeNode(modified), [source])
            .Take(1).Should().Within(TestTimeouts.Convergence)
            .Emit(cancellationToken: ct);
        var compiled = Assert.IsType<NodeCompilationResult>(result);
        Assert.NotNull(compiled.AssemblyLocation);
        return compiled;
    }

    private static NodeTypeDefinition Settle(NodeCompilationResult result) =>
        NodeTypeCompilationHelpers.ApplyCompileSuccess(
            Definition, result, currentNodeVersion: 3, activityPath: null, releasePath: null,
            compiledInput: Definition);

    private static string Transcript(NodeCompilationResult result) =>
        string.Join(" | ", result.Log?.Messages.Select(m => m.Message) ?? []);

    [Fact(Timeout = 300_000)]
    public async Task ACompiledBuild_StatesTheFingerprintABakeOfTheSameSourceWouldRecord()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var source = Source(at, Code(42));

        var settled = Settle(await Compile(at, source, TestContext.Current.CancellationToken));

        Assert.Equal(BuildProvenance.Compiled, settled.BuildProvenance);
        Assert.Equal(
            NodeTypeSourceFingerprint.Compute([source], typePath),
            PrebuiltAssemblySeeder.SourceFingerprintOfBuild(settled));
    }

    [Fact(Timeout = 300_000)]
    public async Task ACacheHit_StatesTheSameFingerprintAsTheEmit()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var source = Source(at, Code(42));

        var emitted = await Compile(at, source, TestContext.Current.CancellationToken);
        var reused = await Compile(at, source, TestContext.Current.CancellationToken);

        Transcript(reused).Should().Contain("Cache hit", "otherwise this case measures a second emit");
        Assert.NotNull(emitted.SourceFingerprint);
        Assert.Equal(emitted.SourceFingerprint, reused.SourceFingerprint);
    }

    /// <summary>The claim is about the BYTES: a source that moves afterwards, a delivery hold that
    /// relabels the provenance, and a writer that names other bytes.</summary>
    [Fact(Timeout = 300_000)]
    public async Task TheClaimFollowsTheBytes_NotTheLiveSourceAndNotTheProvenance()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var settled = Settle(await Compile(at, Source(at, Code(42)), TestContext.Current.CancellationToken));
        var built = PrebuiltAssemblySeeder.SourceFingerprintOfBuild(settled);
        Assert.NotNull(built);

        var sourceMoved = settled with { CurrentSourceFingerprint = "moved" };
        Assert.Equal(built, PrebuiltAssemblySeeder.SourceFingerprintOfBuild(sourceMoved));

        var held = sourceMoved with { BuildProvenance = BuildProvenance.StaleAdopted };
        Assert.Equal(built, PrebuiltAssemblySeeder.SourceFingerprintOfBuild(held));

        var otherBytes = settled with { LatestAssemblyMvid = "00000000-0000-0000-0000-0000000000b2" };
        Assert.Null(PrebuiltAssemblySeeder.SourceFingerprintOfBuild(otherBytes));
    }

    [Fact]
    public void AnInputThatIsNotEstablished_StatesNothing()
    {
        var source = Source(DateTimeOffset.UtcNow, "public record A;\n\n@@Widget/Snippets/Greeting");
        var raw = (CodeConfiguration)source.Content!;
        var none = ImmutableDictionary<string, string>.Empty;

        // The directive is still verbatim: the include did not resolve.
        Assert.Null(MeshNodeCompilationService.SourceFingerprintOfCompile([source], typePath, [raw], none));
        // Nothing matched: the empty hash measures nothing.
        Assert.Null(MeshNodeCompilationService.SourceFingerprintOfCompile([], typePath, [], none));

        // Resolved: the closure is part of the value, exactly as a bake folds it.
        const string greeting = "public static class Greeting { }";
        var closure = none.Add("Widget/Snippets/Greeting", greeting);
        Assert.Equal(
            NodeTypeSourceFingerprint.Compute([source], typePath, closure),
            MeshNodeCompilationService.SourceFingerprintOfCompile(
                [source], typePath, [raw with { Code = "public record A;\n\n" + greeting }], closure));
    }

    /// <summary>
    /// Review of #10121: the contract handler's resolve write can compile locally, name the new bytes
    /// and keep the adopted provenance. The producer's fingerprint must not pass to those bytes — for a
    /// record adopted before the pair existed, and for one that carries it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALocalResolveOverAnAdoptedRecord_DoesNotInheritTheProducersFingerprint(bool carriesThePair)
    {
        var adopted = Definition with
        {
            BuildProvenance = BuildProvenance.AdoptedVerified,
            AdoptedModuleVersion = "1.0.1",
            BuiltModuleVersion = "1.0.1",
            BuiltSourceFingerprint = carriesThePair ? Definition.AdoptedSourceFingerprint : null,
            BuiltSourceFingerprintMvid = carriesThePair ? Definition.LatestAssemblyMvid : null,
        };
        Assert.Equal("the-previous-bundle", PrebuiltAssemblySeeder.SourceFingerprintOfBuild(adopted));

        var resolved = NodeTypeContractHandler.ApplyResolvedSuccess(
            adopted,
            new GetCompilationPathResponse(
                Success: true, AssemblyLocation: typeof(BuildDeliveryHold).Assembly.Location,
                Collection: "local", Version: "3", Error: null, HubConfiguration: null)
                { ContentPath = "T/v3-built.dll" },
            freshCompile: true, new MeshNode("T", "P") { Content = adopted });

        Assert.NotEqual(adopted.LatestAssemblyMvid, resolved.LatestAssemblyMvid);
        Assert.Equal(BuildProvenance.AdoptedVerified, resolved.BuildProvenance);
        Assert.Null(PrebuiltAssemblySeeder.SourceFingerprintOfBuild(resolved));
    }

    [Fact]
    public void AnAdoptedRecord_StatesItsProducersFingerprint_OnlyWhenVerified()
    {
        var adopted = Definition with { BuildProvenance = BuildProvenance.AdoptedVerified };

        Assert.Equal("the-previous-bundle", PrebuiltAssemblySeeder.SourceFingerprintOfBuild(adopted));
        Assert.Null(PrebuiltAssemblySeeder.SourceFingerprintOfBuild(Definition));
        Assert.Null(PrebuiltAssemblySeeder.SourceFingerprintOfBuild(
            adopted with { LatestAssemblyMvid = "00000000-0000-0000-0000-0000000000b2" }));
    }
}
