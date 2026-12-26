using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🚨 Systemorph/MeshWeaver#6195 (review of #7876) — <b>a compile that runs out of its CPU-lane bound
/// is retried by the type's own watchers until it settles, through every path that can produce
/// one.</b> The unit half (<see cref="LaneExpiryIsNotACompileVerdictTest"/>) pins the predicates;
/// this pins the watchers that consume them, against the real compile service and the real bound.
///
/// <para>The one seam is the emit's own start (<see cref="MeshNodeCompilationService.OnEmitStarting"/>):
/// while <see cref="expireRemaining"/> is positive, the emit holds its lane thread for longer than
/// the bound, exactly as a starved compile does, so the bound expires and cancels it. The bound is
/// not raised anywhere: the slow emit is the subject.</para>
///
/// <list type="number">
/// <item><b>Consecutive expiries.</b> The failed-verdict re-drive's de-duplication used to key on
/// (status, inputs, platform) only. Its filter drops the Pending/Compiling emissions in between, so a
/// retry that expired AGAIN arrived with the same key and was swallowed: the type sat at Unavailable
/// without reaching the retry cap or its give-up line.</item>
/// <item><b>Old build → framework-stale rebuild → expiry.</b> The framework-stale kickoff is one-shot
/// (<c>Take(1)</c>), and a failed rebuild keeps the old coordinates and framework stamp, so the state
/// it leaves is still "stale". The re-drive declined it as the kickoff's case while the kickoff had
/// already unsubscribed: nothing retried it.</item>
/// </list>
/// </summary>
public class ALaneExpiryIsRetriedByTheWatcherTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    // Emits still to be held past the bound, and emits started — written by the emit thread.
    private int expireRemaining;
    private int emitsStarted;

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services =>
                services.Configure<CompilationCacheOptions>(o => o.RoslynCompileTimeout = Bound));

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private NodeTypeDefinition Definition(MeshNode node) =>
        node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)!;

    private void HoldNextEmitsPastTheBound(int count)
    {
        Volatile.Write(ref expireRemaining, count);
        Mesh.ServiceProvider.GetRequiredService<MeshNodeCompilationService>().OnEmitStarting = _ =>
        {
            Interlocked.Increment(ref emitsStarted);
            if (Interlocked.Decrement(ref expireRemaining) >= 0)
                // A starved emit: still working when its bound fires. Bounded, so it always ends.
                SpinWait.SpinUntil(() => false, Bound + TimeSpan.FromSeconds(1));
        };
    }

    private Task<MeshNode> Settled(string typePath, Func<NodeTypeDefinition, bool> predicate, string because) =>
        Settled(Mesh.GetMeshNodeStream(typePath), predicate, because);

    private Task<MeshNode> Settled(IObservable<MeshNode> stream, Func<NodeTypeDefinition, bool> predicate, string because) =>
        stream
            .Should().Within(TestTimeouts.CrossSilo)
            .Match(n => n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions) is { } d && predicate(d),
                because, cancellationToken: TestContext.Current.CancellationToken);

    private Task CreateType(string typePath, string contentType, string code) =>
        MeshService.CreateNode(MeshNode.FromPath(typePath) with
            {
                Name = contentType,
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition { Configuration = $"config => config.WithContentType<{contentType}>()" },
            })
            .SelectMany(_ => MeshService.CreateNode(new MeshNode("api", $"{typePath}/Source")
            {
                NodeType = "Code",
                Name = "api",
                State = MeshNodeState.Active,
                Content = new CodeConfiguration { Language = "csharp", Code = code },
            }))
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: TestContext.Current.CancellationToken);

    [Fact(Timeout = 300_000)]
    public async Task TwoConsecutiveExpiries_AreBothRetried_AndTheTypeSettlesOk()
    {
        const string TypePath = "type/LaneExpiresTwice";
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        HoldNextEmitsPastTheBound(2);
        try
        {
            await CreateType(TypePath, "LaneExpiresTwiceContent",
                "public record LaneExpiresTwiceContent { public string Title { get; init; } = \"\"; }");

            var settled = Definition(await Settled(TypePath, d => d.CompilationStatus == CompilationStatus.Ok,
                "🚨 the second expiry must be re-driven too — before the fix it was de-duplicated away and the "
                + "type stayed Unavailable (#6195 review)"));
            settled.LatestAssemblyPath.Should().NotBeNullOrEmpty();
            Volatile.Read(ref emitsStarted).Should().BeGreaterThanOrEqualTo(3,
                "two held emits expired and a third compiled — or this test proves nothing");
        }
        finally
        {
            Mesh.ServiceProvider.GetRequiredService<MeshNodeCompilationService>().OnEmitStarting = null;
        }
    }

    /// <summary>
    /// The stale rebuild that expires is retried. 🚨 Settled on the REBUILD's identity, never on
    /// "Ok on the live framework" (core PR #8682, run 46308182450, shard 3: <i>"Expected 1 to be less
    /// than 0"</i>, 219 ms end to end, no expiry logged — so no emit ran after the hold was armed).
    /// The record as it stood before the stamp is also Ok on the live framework, and the stamp's
    /// acknowledgement is the OWNER's ack, not the echo: a read opened right after it can still be
    /// answered from the replay that holds the pre-stamp record. The old settle check matched that
    /// record, the test asserted before any rebuild ran, and the hold was never consumed. So the
    /// settle below reads the pre-stamp record FIRST, on purpose — the worst case of that window,
    /// every run — and must still wait for the build of the edited source.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AStaleRebuildThatExpires_IsRetried_AfterTheOneShotKickoffIsSpent()
    {
        const string TypePath = "type/StaleRebuildExpires";
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await CreateType(TypePath, "StaleRebuildExpiresContent",
            "public record StaleRebuildExpiresContent { public string Title { get; init; } = \"\"; }");
        var good = Definition(await Settled(TypePath,
            d => d.CompilationStatus is CompilationStatus.Ok or CompilationStatus.Error, "the first build settles"));
        good.CompilationStatus.Should().Be(CompilationStatus.Ok, $"the source compiles. Error: {good.CompilationError}");

        // A new source, so the rebuild below compiles something the good build did not.
        await Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.GetMeshNodeStream($"{TypePath}/Source/api").Update(current => current with
            {
                Content = new CodeConfiguration
                {
                    Language = "csharp",
                    Code = "public record StaleRebuildExpiresContent { public string Title { get; init; } = \"\"; public int N { get; init; } }",
                },
            }))
            .Take(1)
            .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: TestContext.Current.CancellationToken);

        // The edit is acknowledged by the SOURCE node's owner; the type's record learns of it from its
        // own sources watcher a moment later. Wait for that, so the version the rebuild must compile
        // is known — and so the stamp below does not race the watcher's write on the same record.
        var preStamp = await Settled(TypePath,
            d => SourceVersion(d.CurrentSourceVersions, TypePath) is { } v && v != SourceVersion(good.CompiledSources, TypePath),
            "the type's own record names the edited source before the build is made stale");
        var editedVersion = SourceVersion(Definition(preStamp).CurrentSourceVersions, TypePath);

        HoldNextEmitsPastTheBound(1);
        try
        {
            // The retained build turns stale on this replica: the one-shot framework-stale kickoff
            // rebuilds it, and that rebuild expires.
            await Mesh.ServiceProvider.GetRequiredService<AccessService>()
                .RunAsSystem(() => Mesh.GetMeshNodeStream(TypePath).Update(current => current with
                {
                    Content = Definition(current) with
                    {
                        CompiledFrameworkVersion = "a-framework-of-another-generation",
                        LastCompiledVersion = 987_654_321,
                    },
                }))
                .Take(1)
                .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: TestContext.Current.CancellationToken);

            // 🚨 The pre-stamp record first: it is Ok on the live framework, and it must NOT settle this.
            var recovered = Definition(await Settled(
                Observable.Return(preStamp).Concat(Mesh.GetMeshNodeStream(TypePath)),
                d => IsTheRebuildOf(d, TypePath, editedVersion),
                "🚨 the expired stale rebuild must be retried once the one-shot kickoff has acted — before the fix "
                + "it was left to a kickoff that had already unsubscribed (#6195 review)"));
            recovered.LatestAssemblyPath.Should().NotBeNullOrEmpty();
            recovered.LatestAssemblyMvid.Should().NotBe(good.LatestAssemblyMvid,
                "the build served is the rebuild of the edited source, not the good build's bytes");
            Volatile.Read(ref expireRemaining).Should().BeLessThan(0,
                "the held emit expired and a later one compiled — or this test proves nothing");
        }
        finally
        {
            Mesh.ServiceProvider.GetRequiredService<MeshNodeCompilationService>().OnEmitStarting = null;
        }
    }

    /// <summary>
    /// The settle check: a build Ok on the live framework that COMPILED the edited source. The
    /// framework half alone is what the record carried before the stamp, so it identifies nothing.
    /// </summary>
    private static bool IsTheRebuildOf(NodeTypeDefinition d, string typePath, long? editedVersion) =>
        d.CompilationStatus == CompilationStatus.Ok
        && string.Equals(d.CompiledFrameworkVersion, NodeTypeCompilationHelpers.FrameworkVersion, StringComparison.Ordinal)
        && editedVersion is not null
        && SourceVersion(d.CompiledSources, typePath) == editedVersion;

    private static long? SourceVersion(IReadOnlyDictionary<string, long>? versions, string typePath) =>
        versions is not null && versions.TryGetValue($"{typePath}/Source/api", out var v) ? v : null;
}
