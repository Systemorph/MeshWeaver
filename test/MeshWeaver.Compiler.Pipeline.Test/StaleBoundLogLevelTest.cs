using MeshWeaver.Compiler;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.Logging;
using Xunit;
using static MeshWeaver.Graph.Configuration.PrebuiltAssemblySeeder;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🚨 MeshWeaver#8744 / #8745 — the stale-adoption bound (Memex#668) is reported at the level its
/// CONSEQUENCE earns (<see cref="PrebuiltAssemblySeeder.StaleBoundLogLevel"/>), never at Error
/// before the consequence is known.
///
/// <para>Measured 2026-12-02 on one instance: 741 Error lines in five hours under two logger
/// categories (the bundle client and the shipped-bundle consumer both pass their logger to the
/// seeder), every one followed by "compiling instead", none unservable. The bound refuses only
/// ONE thing — adopting the bytes as the last build — so it changes the outcome only where
/// <see cref="PrebuiltAssemblySeeder.DecideAfterStaleDecline"/> would otherwise have adopted.</para>
/// </summary>
public class StaleBoundLogLevelTest
{
    private static NodeTypeDefinition ClaimingABuild(CompilationStatus status = CompilationStatus.Ok) => new()
    {
        CompilationStatus = status,
        LastCompiledVersion = 5,
        LatestAssemblyCollection = FileSystemAssemblyStore.FileSystemCollectionName,
        LatestAssemblyPath = "Type_Stale/v5-dead.dll",
        CompiledFrameworkVersion = "s0000000000000000000000000000000f",
    };

    /// <summary>THE MEASURED CASE: the live build serves here, so the bundle was never going to be
    /// adopted — the bound changed nothing and earns no line beyond the decline's own.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveBuildServesHere_TheBoundChangesNothing_NoLine(bool canCompileLocally)
        => Assert.Equal(LogLevel.None,
            StaleBoundLogLevel(ClaimingABuild(), liveBuildResolvesHere: true, canCompileLocally));

    /// <summary>A compile is already in flight on a compiling mesh: the bundle would not have been
    /// stamped over it either way.</summary>
    [Theory]
    [InlineData(CompilationStatus.Pending)]
    [InlineData(CompilationStatus.Compiling)]
    public void CompileInFlight_OnACompilingMesh_NoLine(CompilationStatus status)
        => Assert.Equal(LogLevel.None,
            StaleBoundLogLevel(ClaimingABuild(status), liveBuildResolvesHere: false, canCompileLocally: true));

    /// <summary>The bound DID refuse an adoption and a compile of the current source follows: the
    /// type converges — a Warning, not an Error.</summary>
    [Fact]
    public void BoundRefusedAnAdoption_CompileFollows_Warning()
        => Assert.Equal(LogLevel.Warning,
            StaleBoundLogLevel(ClaimingABuild(), liveBuildResolvesHere: false, canCompileLocally: true));

    /// <summary>A non-compiling mesh with a compile record in flight keeps the record: still a
    /// refused adoption, still not unservable.</summary>
    [Fact]
    public void BoundRefusedAnAdoption_InFlightOnANonCompilingMesh_Warning()
        => Assert.Equal(LogLevel.Warning,
            StaleBoundLogLevel(ClaimingABuild(CompilationStatus.Compiling),
                liveBuildResolvesHere: false, canCompileLocally: false));

    /// <summary>A record that claims no build, on a compiling mesh: within the bound the bundle
    /// WOULD have been adopted, so the bound refused an adoption — a Warning; the record is left
    /// and the source compile path builds it.</summary>
    [Fact]
    public void NoBuildClaimed_BoundRefusedAnAdoption_Warning()
        => Assert.Equal(LogLevel.Warning,
            StaleBoundLogLevel(new NodeTypeDefinition { CompilationStatus = CompilationStatus.Ok },
                liveBuildResolvesHere: false, canCompileLocally: true));

    /// <summary>Nothing can serve the type: the one case that stays at Critical (said by the
    /// unservable branch with the bound's reason).</summary>
    [Fact]
    public void BoundLeavesTheTypeUnservable_Critical()
        => Assert.Equal(LogLevel.Critical,
            StaleBoundLogLevel(ClaimingABuild(), liveBuildResolvesHere: false, canCompileLocally: false));

    /// <summary>No level ever returned is Error — the level the issues measured as noise.</summary>
    [Fact]
    public void NoCombination_IsSaidAtError()
    {
        foreach (var status in Enum.GetValues<CompilationStatus>())
            foreach (var resolves in new[] { true, false })
                foreach (var compiles in new[] { true, false })
                {
                    Assert.NotEqual(LogLevel.Error,
                        StaleBoundLogLevel(ClaimingABuild(status), resolves, compiles));
                    Assert.NotEqual(LogLevel.Error,
                        StaleBoundLogLevel(new NodeTypeDefinition { CompilationStatus = status }, resolves, compiles));
                }
    }
}
