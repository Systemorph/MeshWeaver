using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A read of a dynamic type that is BUILT here must come back TYPED — even when nothing has
/// registered the type on this replica yet</b> (Systemorph/MeshWeaver.Plugins#2799,
/// <c>Doc/Architecture/DynamicContentTypeRegistration</c> → "A read never waits for the pass").
///
/// <para>Measured on memex-cloud (pod <c>884964bb7-6gv59</c>, 2026-10-09): 132 of 134 untyped reads
/// happened at 19:48:37.3, before the pre-warmer started, from the process's OWN boot-time readers —
/// of types whose bytes were all on the replica (<c>alreadyBaked=414</c>, <c>compiled=0</c>). The
/// registration-only pass ran minutes later; a query result read in that window stayed untyped
/// until something changed it.</para>
///
/// <para>This drives the real pieces, nothing mocked: the batch bake compiles the type WITHOUT
/// activating a hub (bytes and record present, nothing registered — the boot state), the instance
/// is written straight to the store (so no instance hub activates and registers it as a side
/// effect), and the production read seams type the read. <b>SHOULD-FAIL-IF</b> the seams stop
/// asking for the registration (the negative control — the same read with no on-demand
/// registration, which is current main — answers an untyped <see cref="JsonElement"/>), or if the
/// registration heals by COMPILING (the record's build stamp would move).</para>
/// </summary>
public class AReadAtBootIsTypedNotUntypedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan PerTypeBudget = TimeSpan.FromMinutes(3);

    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];
    private string TypeId => $"Widget{suffix}";
    private string TypePath => $"{TestPartition}/{TypeId}";
    private string ContentTypeName => $"WidgetContent{suffix}";
    private string InstancePath => $"{TestPartition}/Item{suffix}";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .ConfigureServices(services => services
            .AddSingleton<ContentTypeOnDemandRegistration>()
            .AddLogging(logging => logging.Services.AddSingleton<ILoggerProvider>(converterLines)));

    private readonly NotRegisteredLines converterLines = new();

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();
    private IMeshContentTypeRegistry Registry => Mesh.ServiceProvider.GetRequiredService<IMeshContentTypeRegistry>();
    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
    private ContentTypeOnDemandRegistration OnDemand => Mesh.ServiceProvider.GetRequiredService<ContentTypeOnDemandRegistration>();

    private MeshNode Instance => new($"Item{suffix}", TestPartition)
    {
        NodeType = TypePath,
        State = MeshNodeState.Active,
        Content = JsonSerializer.Deserialize<JsonElement>(
            $$"""{"$type":"{{ContentTypeName}}","label":"read at boot"}"""),
    };

    private async Task Seed(CancellationToken cancellationToken)
    {
        foreach (var node in new[]
                 {
                     new MeshNode(TypeId, TestPartition)
                     {
                         NodeType = MeshNode.NodeTypePath,
                         Name = TypeId,
                         State = MeshNodeState.Active,
                         Content = new NodeTypeDefinition
                         {
                             Configuration = $"config => config.WithContentType<{ContentTypeName}>()",
                         },
                     },
                     new MeshNode("Main", $"{TypePath}/Source")
                     {
                         NodeType = "Code",
                         State = MeshNodeState.Active,
                         Content = new CodeConfiguration
                         {
                             Language = "csharp",
                             Code = $"public record {ContentTypeName} {{ public string? Label {{ get; init; }} }}",
                         },
                     },
                 })
            await MeshService.CreateNode(node).Take(1)
                .Should().Within(TestTimeouts.Convergence)
                .Emit($"{node.Path} must exist before the bake reads it", cancellationToken);
    }

    private async Task<DynamicTypePreWarmer.DynamicTypes> Enumerate(
        Func<NodeTypeDefinition, bool> state, string because, CancellationToken cancellationToken)
        => await Observable.Interval(200.Milliseconds()).StartWith(0L)
            .SelectMany(_ => MeshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{TypePath}").AsSystem())
                .Take(1))
            .Select(change => DynamicTypePreWarmer.DynamicTypesOf(change.Items, Mesh.JsonSerializerOptions, null))
            .Where(types => types.Definitions.TryGetValue(TypePath, out var d) && d is not null && state(d))
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence).Emit(because, cancellationToken);

    /// <summary>Bakes the type the way the gated sweep does — a direct compile, no hub activation.</summary>
    private async Task Bake(CancellationToken cancellationToken)
    {
        var enumerated = await Enumerate(_ => true, "the sweep enumerates the type", cancellationToken);
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var sets = await NodeTypeBatchBake
            .ResolveSources(MeshService, access, enumerated.Definitions, [TypePath], null)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the batched discovery pass must establish the source set", cancellationToken);
        var outcome = await NodeTypeBatchBake
            .BakeOne(Mesh, enumerated.Nodes[TypePath], sets.TryGetValue(TypePath, out var set) ? set : [],
                PerTypeBudget, null)
            .Should().Within(PerTypeBudget + TimeSpan.FromMinutes(1))
            .Emit("BakeOne always reaches exactly one outcome", cancellationToken);
        outcome.Status.Should().Be(PreWarmStatus.Compiled, outcome.Detail ?? "(no detail)");
        await Enumerate(
            d => !string.IsNullOrEmpty(d.LatestAssemblyPath) && d.LastCompiledVersion is not null,
            "the bake's build stamp lands on the NodeType record", cancellationToken);
    }

    /// <summary>The NodeType's definition read straight from the store — the authority.</summary>
    private async Task<NodeTypeDefinition> Stored(CancellationToken cancellationToken)
    {
        var node = await Storage
            .Read(TypePath, Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the NodeType row is readable", cancellationToken);
        node.Should().NotBeNull();
        return node!.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)!;
    }

    private Func<string, IObservable<ContentTypeRegistrationOutcome>> Ensure =>
        nodeType => OnDemand.EnsureRegistered(Mesh, nodeType);

    /// <summary>
    /// 🚨 THE REPRO AND THE FIX, through the QUERY seam — the one with no late re-type, so an
    /// untyped answer at boot stayed untyped. Control first: the same read without on-demand
    /// registration (current main) answers untyped. Then the production seam answers typed on its
    /// FIRST emission, and the record's build stamp has not moved.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AQueryRead_OfABuiltButUnregisteredType_IsTypedOnItsFirstEmission()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Bake(ct);
        var before = await Stored(ct);
        before.LatestAssemblyPath.Should().NotBeNullOrEmpty("the store holds the bake's stamp");
        Registry.TryResolveByNodeType(TypePath, out _).Should().BeFalse(
            "CONTROL — bytes and record present, nothing registered: the boot state. If this ever "
            + "holds, the test no longer measures the gap.");

        var raw = Observable.Return<IEnumerable<MeshNode>>([Instance]);
        var withoutOnDemand = await MeshNodeStreamCache
            .WrapWithOptions(raw, Mesh.JsonSerializerOptions, NullLogger.Instance, Registry)
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence).Emit("the control read answers", ct);
        withoutOnDemand.Single().Content.Should().BeOfType<JsonElement>(
            "NEGATIVE CONTROL — without on-demand registration (current main) the boot read answers "
            + "an untyped element; if this is typed, the test no longer reproduces the defect");

        // End to end: the instance is in the store (written past every hub, so no activation
        // registers the type), and the REAL cache's query answers it.
        await Storage.Write(Instance, Mesh.JsonSerializerOptions).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the instance lands in the store", ct);
        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var first = await cache.GetQuery($"boot-read-{suffix}", Mesh.JsonSerializerOptions, $"path:{InstancePath}")
            .Where(nodes => nodes.Any())
            .FirstAsync()
            .Should().Within(PerTypeBudget).Emit("the query answers the stored instance", ct);

        var content = first.Single().Content;
        content.Should().NotBeOfType<JsonElement>("a read of a BUILT type must be typed on its first emission");
        content!.GetType().Name.Should().Be(ContentTypeName);
        content.GetType().Assembly.IsCollectible.Should().BeTrue(
            "the content is typed from the baked (collectible) assembly, not a stand-in");

        var after = await Stored(ct);
        after.LatestAssemblyPath.Should().Be(before.LatestAssemblyPath,
            "registration on a read must never heal by COMPILING — the unsafe shape");
        after.LastCompiledVersion.Should().Be(before.LastCompiledVersion);
        after.LastCompileSucceededAt.Should().Be(before.LastCompileSucceededAt);
    }

    /// <summary>The same property through the GetStream seam (a standing watch read at boot).</summary>
    [Fact(Timeout = 300_000)]
    public async Task AStreamRead_OfABuiltButUnregisteredType_IsTypedOnItsFirstEmission()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Bake(ct);
        Registry.TryResolveByNodeType(TypePath, out _).Should().BeFalse("CONTROL — the boot state");

        var control = await MeshNodeStreamCache
            .TypeStream(Observable.Return(Instance), Mesh.JsonSerializerOptions, NullLogger.Instance, Registry,
                degradations: null, ensureRegistered: null)
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence).Emit("the control read answers", ct);
        control.Content.Should().BeOfType<JsonElement>("NEGATIVE CONTROL — current main answers untyped");

        var typed = await MeshNodeStreamCache
            .TypeStream(Observable.Return(Instance), Mesh.JsonSerializerOptions, NullLogger.Instance, Registry,
                degradations: null, ensureRegistered: Ensure)
            .ToArray()
            .Should().Within(PerTypeBudget).Emit("the stream answers and completes with its source", ct);

        typed.Should().ContainSingle("one raw emission is one typed emission — never an untyped one first");
        typed[0].Content!.GetType().Name.Should().Be(ContentTypeName);
    }

    /// <summary>
    /// 🚨 CONTROL — a type with NO build is never compiled on a read: the registration answers
    /// NotBaked at once, the read degrades as before, and the record stays unbuilt.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AReadOfATypeWithNoBuild_DegradesAsBefore_AndCompilesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Enumerate(_ => true, "the type's record is listed", ct);

        var outcome = await OnDemand.EnsureRegistered(Mesh, TypePath)
            .Should().Within(TestTimeouts.Convergence).Emit("the attempt reaches one outcome", ct);
        outcome.Status.Should().Be(ContentTypeRegistrationStatus.NotBaked, outcome.Detail ?? "(no detail)");

        var read = await MeshNodeStreamCache
            .TypeStream(Observable.Return(Instance), Mesh.JsonSerializerOptions, NullLogger.Instance, Registry,
                degradations: null, ensureRegistered: Ensure)
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence).Emit("the read answers", ct);
        read.Content.Should().BeOfType<JsonElement>();
        Registry.TryResolveByNodeType(TypePath, out _).Should().BeFalse();
        (await Stored(ct)).LatestAssemblyPath.Should().BeNullOrEmpty("a read compiled nothing");
    }

    /// <summary>
    /// 🚨 #10280 — "no build yet" is an answer about the RECORD, and the record moves. A replica that
    /// starts on a new framework reads instances before the bake has built their types; that answer
    /// used to be kept for the life of the process, so once the bake had finished, and the replica
    /// was Ready, a read of the now BUILT type still answered untyped until the paced pass reached
    /// the type or an instance activated here.
    /// </summary>
    [Fact]
    public async Task ATypeReadBeforeItsBuild_IsTypedByTheFirstReadAfterIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Storage.Write(Instance, Mesh.JsonSerializerOptions).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the instance lands in the store", ct);

        var early = await ReadThroughTheCache("before-the-build", ct);
        early.Should().BeOfType<JsonElement>("CONTROL — nothing is built yet, and a read compiles nothing");

        await Bake(ct);
        Registry.TryResolveByNodeType(TypePath, out _).Should().BeFalse(
            "CONTROL — the bake registers nothing; only a read, the pass or an activation does");

        var late = await ReadThroughTheCache("after-the-build", ct);
        late.Should().NotBeOfType<JsonElement>("the type is built, so the read must register it");
        (late?.GetType().Name).Should().Be(ContentTypeName);
    }

    /// <summary>
    /// The other half of #10280: an answer stands for as long as nothing about the type changed, so
    /// a type that cannot be registered costs one attempt, not one per read.
    /// </summary>
    [Fact]
    public async Task ATypeWithNoBuild_IsNotAskedAgain_WhileItsRecordStands()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Enumerate(_ => true, "the type's record is listed", ct);

        var first = await Ensure(TypePath)
            .Should().Within(TestTimeouts.Convergence).Emit("the attempt reaches one outcome", ct);
        first.Status.Should().Be(ContentTypeRegistrationStatus.NotBaked, first.Detail ?? "(no detail)");
        // A change to some OTHER node is no news about this type.
        await Storage.Write(Instance, Mesh.JsonSerializerOptions).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("another node changes", ct);

        var second = await Ensure(TypePath)
            .Should().Within(TestTimeouts.Convergence).Emit("the second read is answered", ct);
        second.Should().BeSameAs(first, "the kept answer is handed on; the store is not read again");
    }

    /// <summary>
    /// A gap in the feed means changes made elsewhere were never announced here, and not which ones,
    /// so no kept answer survives it.
    /// </summary>
    [Fact]
    public async Task AGapInTheChangeFeed_EndsEveryKeptAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Enumerate(_ => true, "the type's record is listed", ct);
        using var feed = new FeedWithGaps();
        using var service = new ContentTypeOnDemandRegistration(
            NullLogger<ContentTypeOnDemandRegistration>.Instance, feed);

        var before = await service.EnsureRegistered(Mesh, TypePath)
            .Should().Within(TestTimeouts.Convergence).Emit("the attempt reaches one outcome", ct);
        var kept = await service.EnsureRegistered(Mesh, TypePath)
            .Should().Within(TestTimeouts.Convergence).Emit("the kept answer is handed on", ct);
        kept.Should().BeSameAs(before, "CONTROL — nothing was announced, so the answer stands");

        var now = DateTimeOffset.UtcNow;
        feed.Lose(new ChangeFeedGap("test", now, now));
        var after = await service.EnsureRegistered(Mesh, TypePath)
            .Should().Within(TestTimeouts.Convergence).Emit("a fresh attempt reaches one outcome", ct);
        after.Should().NotBeSameAs(before, "the answer predates changes this process never heard of");
    }

    private sealed class FeedWithGaps : IMeshInvalidationFeed, IDisposable
    {
        private readonly System.Reactive.Subjects.Subject<ChangeFeedGap> gaps = new();
        public IObservable<ChangeFeedGap> Gaps => gaps.AsObservable();
        public IDisposable Subscribe(Action<MeshChangeEvent> handler, MeshChangeKind? filter = null)
            => System.Reactive.Disposables.Disposable.Empty;
        public void Lose(ChangeFeedGap gap) => gaps.OnNext(gap);
        public void Dispose() => gaps.Dispose();
    }

    private async Task<object?> ReadThroughTheCache(string id, CancellationToken cancellationToken)
    {
        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var read = await cache.GetQuery($"{id}-{suffix}", Mesh.JsonSerializerOptions, $"path:{InstancePath}")
            .Where(nodes => nodes.Any())
            .FirstAsync()
            .Should().Within(PerTypeBudget).Emit("the query answers the stored instance", cancellationToken);
        return read.Single().Content;
    }

    /// <summary>
    /// 🚨 Plugins#7536 — a read that comes back TYPED says nothing about a missing registration. The
    /// converter meets the content before the seam registers the type, and used to write "NOT
    /// registered in this (receiving) hub … renders empty" about exactly this content. The type
    /// resolves within the hold, so ending the hold writes nothing either.
    /// </summary>
    [Fact]
    public async Task AReadThatIsAnsweredTyped_NeverSaysTheTypeIsNotRegistered()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Bake(ct);
        await Storage.Write(Instance, Mesh.JsonSerializerOptions).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the instance lands in the store", ct);
        Registry.TryResolveByNodeType(TypePath, out _).Should().BeFalse("CONTROL — the boot state");

        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var read = await cache.GetQuery($"typed-read-{suffix}", Mesh.JsonSerializerOptions, $"path:{InstancePath}")
            .Where(nodes => nodes.Any())
            .FirstAsync()
            .Should().Within(PerTypeBudget).Emit("the query answers the stored instance", ct);

        read.Single().Content!.GetType().Name.Should().Be(ContentTypeName);
        converterLines.For(ContentTypeName).Should().BeEmpty();
        // The verdict was held, not dropped: the name resolves, so nothing is owed.
        Registry.TryResolveByDiscriminator(ContentTypeName, out _).Should().BeTrue();
    }

    /// <summary>Every "NOT registered in this (receiving) hub" line the mesh writes.</summary>
    private sealed class NotRegisteredLines : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();

        public IReadOnlyList<string> For(string typeName) =>
            lines.Where(line => line.Contains(typeName, StringComparison.Ordinal)).ToArray();

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (line.Contains("NOT registered in this (receiving) hub", StringComparison.Ordinal))
                lines.Enqueue(line);
        }

        public void Dispose() { }
    }
}
