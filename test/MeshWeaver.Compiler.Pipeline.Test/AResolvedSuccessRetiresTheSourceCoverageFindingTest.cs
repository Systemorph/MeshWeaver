using System.Collections.Immutable;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// The contract handler's success write settles a record Ok, so it retires the source-coverage
/// finding of the failure it replaces, as the compile-success and adoption stamps do
/// (Systemorph/MeshWeaver.Plugins#7548).
/// </summary>
public class AResolvedSuccessRetiresTheSourceCoverageFindingTest
{
    private static GetCompilationPathResponse Response() =>
        new(Success: true,
            AssemblyLocation: typeof(NodeTypeContractHandler).Assembly.Location,
            Collection: "local",
            Version: "3",
            Error: null,
            HubConfiguration: null)
        { ContentPath = "T/v3-built.dll" };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASettledOkRecord_NamesNoFailedSourceQueries(bool freshCompile)
    {
        var failed = new NodeTypeDefinition
        {
            CompilationStatus = CompilationStatus.Error,
            FailedSourceQueries = ImmutableList.Create("shared=@Shared/Scope/Source"),
        };

        var stamped = NodeTypeContractHandler.ApplyResolvedSuccess(
            failed, Response(), freshCompile, new MeshNode("T", "P") { Content = failed });

        Assert.Equal(CompilationStatus.Ok, stamped.CompilationStatus);
        Assert.Null(stamped.FailedSourceQueries);
    }
}
