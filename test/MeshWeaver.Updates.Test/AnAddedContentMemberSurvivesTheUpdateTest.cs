using System;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Updates.Test;

/// <summary>
/// MeshWeaver#9604. A package update ADDS a member to a content record and, in the same release,
/// writes data for that member into an EXISTING node. The installer writes that node through the
/// upsert (<c>CreateOrUpdateNodeRequest</c>), which routes the write to the node's own hub, and that
/// hub is still the activation bound to build N. It knows the record WITHOUT the member. The member's
/// data must survive anyway, in storage and on the next read. An old build that cannot represent a
/// member must never be the thing that decides the member does not exist.
/// <para><b>SHOULD-FAIL-IF</b> the owner re-types the incoming content through its own (older) CLR
/// type when it applies the write: the stored row then lacks <c>addedMember</c>, which is the data
/// loss the issue measured, silently and with a successful response.</para>
/// </summary>
public class AnAddedContentMemberSurvivesTheUpdateTest(ITestOutputHelper output) : UpdateScenarioBase(output)
{
    private string ContentType => $"Tables{Suffix}";

    private string TablesCode(string marker, bool withAddedMember) => $$"""
        using MeshWeaver.Layout.Composition;
        public record {{ContentType}}
        {
            public string? Source { get; init; }
            {{(withAddedMember ? "public int[]? AddedMember { get; init; }" : "")}}
        }
        public static class UpdateProbeAreas
        {
            public static UiControl Overview(LayoutAreaHost host, RenderingContext _)
                => Controls.Html("<div id='marker'>MARKER_{{marker}}</div>");
        }
        """;

    private string TablesConfiguration =>
        $"config => config.WithContentType<{ContentType}>().AddDefaultLayoutAreas()"
        + ".AddLayout(layout => layout.WithView(\"Overview\", UpdateProbeAreas.Overview))";

    private JsonElement Content(string source, string? addedMember = null) =>
        JsonSerializer.Deserialize<JsonElement>(addedMember is null
            ? $$"""{"$type":"{{ContentType}}","source":"{{source}}"}"""
            : $$"""{"$type":"{{ContentType}}","source":"{{source}}","addedMember":{{addedMember}}}""");

    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    /// <summary>The stored row's content as JSON, once the row carries <paramref name="source"/>.</summary>
    private Task<JsonElement> StoredContentOnce(string path, string source)
        => Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => Storage.Read(path, Mesh.JsonSerializerOptions).Take(1))
            .Where(n => n?.Content is not null)
            .Select(n => JsonSerializer.SerializeToElement(n!.Content, n.Content!.GetType(), Mesh.JsonSerializerOptions))
            .Where(c => c.TryGetProperty("source", out var s) && s.GetString() == source)
            .Take(1)
            .Should().Within(Step).Emit($"the row at '{path}' must persist source={source}",
                cancellationToken: TestContext.Current.CancellationToken);

    /// <summary>Writes <paramref name="content"/> the way the package installer does.</summary>
    private async Task Upsert(string path, string id, JsonElement content)
    {
        var answer = await ObserveNodeOperation(new CreateOrUpdateNodeRequest(new MeshNode(id, path[..path.LastIndexOf('/')])
            {
                Name = id,
                NodeType = path[..path.LastIndexOf('/')],
                Content = content,
            }))
            .Should().Within(Step).Emit("the upsert answers", cancellationToken: TestContext.Current.CancellationToken);
        answer.Message.Success.Should().BeTrue($"the installer's upsert must land: {answer.Message.Error}");
    }

    private async Task<string> AnInstanceLiveOnBuildN()
    {
        var (typePath, n) = await CreateType("N", TablesCode("N", withAddedMember: false), TablesConfiguration);
        var instance = await CreateInstance(typePath, "rating", Content("v1"));
        // Activate the instance hub on build N: it binds the record WITHOUT the member.
        await AssertServes(instance, "N", "the instance is live on build N");
        // N+1 adds the member and is published, but nothing recycles the live activation — the
        // state of every instance the installer writes before its NodeType's recompile reaches it.
        await EditSource(typePath, TablesCode("N1", withAddedMember: true));
        await Publish(typePath, n);
        await AssertServes(instance, "N", "the live activation keeps build N until a dispose");
        return instance;
    }

    [Fact(Timeout = 240_000)]
    public async Task TheAddedMembersData_IsStored_WhenAnotherMemberChangesToo()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var instance = await AnInstanceLiveOnBuildN();

        await Upsert(instance, "rating", Content("v2", "[1,2,3]"));

        var stored = await StoredContentOnce(instance, "v2");
        stored.TryGetProperty("addedMember", out var member).Should()
            .BeTrue($"the package's data for the added member must be stored, not dropped by build N: {stored}");
        member.GetRawText().Should().Be("[1,2,3]");
    }

    [Fact(Timeout = 240_000)]
    public async Task TheAddedMembersData_IsStored_WhenTheWriteLandsBeforeTheNewBuildIsPublished()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var (typePath, _) = await CreateType("N", TablesCode("N", withAddedMember: false), TablesConfiguration);
        var instance = await CreateInstance(typePath, "rating", Content("v1"));
        await AssertServes(instance, "N", "the instance is live on build N");
        // N+1 exists as SOURCE only: edited, never published. The package installer writes an instance
        // of a type in this state when it writes the instances before it requests the type's release.
        await EditSource(typePath, TablesCode("N1", withAddedMember: true));
        await AssertServes(instance, "N", "an unpublished source edit changes nothing the live activation serves");

        await Upsert(instance, "rating", Content("v2", "[1,2,3]"));

        var stored = await StoredContentOnce(instance, "v2");
        stored.TryGetProperty("addedMember", out var member).Should()
            .BeTrue($"the data of a member the next build adds must be stored although that build is not yet published: {stored}");
        member.GetRawText().Should().Be("[1,2,3]");
    }

    [Fact(Timeout = 240_000)]
    public async Task TheAddedMembersData_IsStored_WhenItIsTheOnlyChange()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var instance = await AnInstanceLiveOnBuildN();

        // Mark the write with a source change first, then change ONLY the added member.
        await Upsert(instance, "rating", Content("v2"));
        await StoredContentOnce(instance, "v2");
        await Upsert(instance, "rating", Content("v2", "[4,5]"));

        var stored = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => Storage.Read(instance, Mesh.JsonSerializerOptions).Take(1))
            .Select(n => JsonSerializer.SerializeToElement(n!.Content, n.Content!.GetType(), Mesh.JsonSerializerOptions))
            .Where(c => c.TryGetProperty("addedMember", out _))
            .Take(1)
            .Should().Within(Step).Emit("a change in ONLY the added member must still be stored",
                cancellationToken: TestContext.Current.CancellationToken);
        stored.GetProperty("addedMember").GetRawText().Should().Be("[4,5]");
    }

    /// <summary>
    /// The read half: before anything recycles, the mesh still holds build N's record for the type.
    /// A read must not answer with that narrowed record; it keeps the stored JSON, so a reader on the
    /// newer build (<c>ContentAs</c> with its own type) still finds the member.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task BeforeAnyDispose_AMeshReadKeepsTheAddedMember()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var instance = await AnInstanceLiveOnBuildN();
        await Upsert(instance, "rating", Content("v2", "[1,2,3]"));
        await StoredContentOnce(instance, "v2");

        var read = await Mesh.GetWorkspace().GetMeshNodeStream(instance)
            .Where(n => n?.Content is not null)
            .Select(n => JsonSerializer.SerializeToElement(n!.Content, n.Content!.GetType(), Mesh.JsonSerializerOptions))
            .Where(c => c.TryGetProperty("source", out var s) && s.GetString() == "v2")
            .Take(1)
            .Should().Within(Step).Emit("the node reads back", cancellationToken: TestContext.Current.CancellationToken);
        read.TryGetProperty("addedMember", out var member).Should()
            .BeTrue($"a read must not narrow through the older build's record: {read}");
        member.GetRawText().Should().Be("[1,2,3]");
    }

    [Fact(Timeout = 240_000)]
    public async Task AfterTheDispose_TheNewBuildReadsTheAddedMember()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var instance = await AnInstanceLiveOnBuildN();
        await Upsert(instance, "rating", Content("v2", "[1,2,3]"));
        await StoredContentOnce(instance, "v2");

        await Recycle(instance);
        await AssertServes(instance, "N1", "the dispose binds the newest build");

        var read = await Mesh.GetWorkspace().GetMeshNodeStream(instance)
            .Where(n => n?.Content is not null)
            .Select(n => JsonSerializer.SerializeToElement(n!.Content, n.Content!.GetType(), Mesh.JsonSerializerOptions))
            .Where(c => c.TryGetProperty("source", out var s) && s.GetString() == "v2")
            .Take(1)
            .Should().Within(Step).Emit("the node reads back", cancellationToken: TestContext.Current.CancellationToken);
        read.TryGetProperty("addedMember", out var member).Should()
            .BeTrue($"a read after the update must carry the added member: {read}");
        member.GetRawText().Should().Be("[1,2,3]");
    }
}
