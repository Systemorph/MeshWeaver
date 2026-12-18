using System;
using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Compiler;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>An ADOPTED build retires the source-coverage finding of the failure it replaces —
/// Systemorph/MeshWeaver.Plugins#7548.</b>
///
/// <para><b>What was measured.</b> On a client instance a NodeType that shares two
/// <c>shared=@…/Source</c> queries from another package read <c>CompilationStatus: Ok</c>,
/// <c>BuildProvenance: AdoptedVerified</c>, and a <c>CompiledSources</c> map that listed every node
/// those two queries match — and still <c>FailedSourceQueries</c> naming exactly those two queries.
/// The record contradicted itself: the type had failed once, before the shared package's sources
/// landed, and the prebuilt ADOPTION that settled it Ok cleared the error text, the diagnostics, the
/// import refusals and the failed-input token, but not the finding that had explained the failure.
/// <see cref="NodeTypeCompilationHelpers"/>' compile-success stamp has always cleared it (#3903);
/// the adoption stamp in <see cref="PrebuiltAssemblySeeder"/> did not.</para>
/// </summary>
public class AnAdoptedBuildRetiresTheSourceCoverageFindingTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private static byte[] BundleBytes() =>
        File.ReadAllBytes(typeof(AnAdoptedBuildRetiresTheSourceCoverageFindingTest).Assembly.Location);

    private static readonly ImmutableList<string> Unmatched =
        ImmutableList.Create("shared=@Shared/RuleBook/Source", "shared=@Shared/Scope/Source");

    private NodeTypeDefinition? Read(MeshNode? n) => n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions);

    [Fact(Timeout = 90_000)]
    public async Task AdoptionOverAStandingFailure_ClearsFailedSourceQueries()
    {
        var id = $"Adopted{suffix}";
        var typePath = $"{TestPartition}/{id}";
        await MeshService.CreateNode(new MeshNode(id, TestPartition)
            {
                Name = "Adopted",
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition
                {
                    // The standing failure: compiled once while the shared package had not landed.
                    CompilationStatus = CompilationStatus.Error,
                    CompilationError = "declared source queries matched nothing",
                    FailedSourceQueries = Unmatched,
                },
            })
            .Should().Within(20.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        await Mesh.GetMeshNodeStream(typePath).Should().Within(20.Seconds())
            .Match(n => Read(n)?.FailedSourceQueries is { Count: 2 },
                "precondition — the record carries the failure's finding",
                TestContext.Current.CancellationToken);

        var adopted = await PrebuiltAssemblySeeder.Seed(
                Mesh, typePath, BundleBytes(), pdbBytes: null,
                frameworkMvid: PrebuiltAssemblySeeder.LiveFrameworkMvid,
                logger: null, dependencies: null, sourceFingerprint: null)
            .Should().Within(20.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        adopted.Should().BeTrue("precondition — the bundle is adopted for this framework");

        var settled = await Mesh.GetMeshNodeStream(typePath).Should().Within(20.Seconds())
            .Match(n => Read(n)?.CompilationStatus == CompilationStatus.Ok,
                "the adoption settles the record Ok",
                TestContext.Current.CancellationToken);
        var def = Read(settled)!;
        def.CompilationError.Should().BeNull("the adoption retires the failure's error text");
        def.FailedSourceQueries.Should().BeNull(
            "an Ok record must not keep naming declared queries as failed — the finding explained a "
            + "failure this record no longer holds (#7548)");
    }
}
