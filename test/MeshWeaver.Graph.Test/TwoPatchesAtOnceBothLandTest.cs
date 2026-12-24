using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.AI;   // MeshOperations — its namespace is a frozen binary contract (#2370)
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A patch writes only the keys its caller named, onto the node as it is when the write runs</b>
/// (Systemorph/MeshWeaver.Plugins#6864).
///
/// <para><c>Patch</c> read the node, merged the delta onto that read, checked the result, and then wrote the WHOLE
/// merged node. A second patch that landed during the check was undone: its member was missing from the older read,
/// so writing that read back deleted it. Both callers were told "Patched:". Two post-deploy verifiers that each
/// added their own verdict left one.</para>
///
/// <para>The window is made exact rather than raced: a validator runs between the read and the write of the first
/// patch, and it lands the second write there. <b>SHOULD-FAIL-IF</b> the write uses the node composed from the
/// read.</para>
/// </summary>
public class TwoPatchesAtOnceBothLandTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string PageType = "PatchedAtOncePage";
    private const string OtherType = "PatchedAtOnceOtherPage";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    /// <summary>A page two writers share: one member per verdict, and a note.</summary>
    public record SharedPage
    {
        /// <summary>One member per verdict.</summary>
        public ImmutableDictionary<string, string> Verdicts { get; init; } = ImmutableDictionary<string, string>.Empty;

        /// <summary>A plain field.</summary>
        public string? Note { get; init; }
    }

    /// <summary>Runs the armed write once, between the next update's read and its write.</summary>
    private sealed class WriteInBetween : INodeValidator
    {
        private Func<IObservable<string>>? armed;

        public IReadOnlyCollection<NodeOperation> SupportedOperations { get; } = [NodeOperation.Update];

        /// <summary>What the write in between answered.</summary>
        public string? Answer { get; private set; }

        public void Arm(Func<IObservable<string>> write) => Volatile.Write(ref armed, write);

        public IObservable<NodeValidationResult> Validate(NodeValidationContext context) =>
            Interlocked.Exchange(ref armed, null) is { } write
                ? write().Take(1).Do(answer => Answer = answer).Select(_ => NodeValidationResult.Valid())
                : Observable.Return(NodeValidationResult.Valid());
    }

    private readonly WriteInBetween between = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services => services.AddSingleton<INodeValidator>(between))
            .AddMeshNodes(TypeNode(PageType), TypeNode(OtherType));

    private static MeshNode TypeNode(string id) => new(id)
    {
        Name = id,
        HubConfiguration = config => config.AddMeshDataSource(source => source.WithContentType<SharedPage>()),
    };

    private async Task<string> CreatePage(CancellationToken ct)
    {
        var id = "page" + Guid.NewGuid().ToString("N")[..8];
        await Mesh.ServiceProvider.GetRequiredService<IMeshService>()
            .CreateNode(new MeshNode(id, TestPartition)
            {
                Name = "Shared page",
                NodeType = PageType,
                State = MeshNodeState.Active,
                Content = JsonSerializer.Deserialize<JsonElement>("""{"verdicts":{"first":"verified"},"note":"created"}"""),
            })
            .Take(1).Should().Within(Budget).Emit("the page must exist first", cancellationToken: ct);
        return $"{TestPartition}/{id}";
    }

    private async Task<string> Patch(string path, string fields, CancellationToken ct)
    {
        var answer = await new MeshOperations(Mesh).Patch(path, fields)
            .FirstAsync().Timeout(Budget).Await(ct);
        Output.WriteLine($"in between: {between.Answer}\nanswer: {answer}");
        return answer;
    }

    private async Task<(MeshNode Node, SharedPage Page)> Read(string path, CancellationToken ct)
    {
        var node = await ReadNode(path).Timeout(Budget).Await(ct);
        return (node!, node!.ContentAs<SharedPage>(Mesh.JsonSerializerOptions)!);
    }

    [Fact(Timeout = 180_000)]
    public async Task AMemberAddedDuringTheCheck_IsKept()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await CreatePage(ct);
        between.Arm(() => new MeshOperations(Mesh).Patch(path, """{"content":{"verdicts":{"theirs":"failed"}}}"""));

        (await Patch(path, """{"content":{"verdicts":{"mine":"verified"}}}""", ct)).Should().StartWith("Patched:");

        between.Answer.Should().StartWith("Patched:", "the control: the other write really landed in between");
        var (_, page) = await Read(path, ct);
        page.Verdicts.Keys.Order(StringComparer.Ordinal).Should().Equal(["first", "mine", "theirs"],
            "each writer added its own member, and neither named the other's");
        page.Note.Should().Be("created");
    }

    [Fact(Timeout = 180_000)]
    public async Task APatchOfTheName_DoesNotPutOlderContentBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await CreatePage(ct);
        between.Arm(() => new MeshOperations(Mesh).Patch(path, """{"content":{"note":"theirs"}}"""));

        (await Patch(path, """{"name":"Mine"}""", ct)).Should().StartWith("Patched:");

        between.Answer.Should().StartWith("Patched:");
        var (node, page) = await Read(path, ct);
        node.Name.Should().Be("Mine");
        page.Note.Should().Be("theirs", "a patch that names only the name writes no content");
    }

    [Fact(Timeout = 180_000)]
    public async Task ANullMember_StillDeletesOnlyThatMember_AndASharedKeyGoesToTheLastWriter()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await CreatePage(ct);
        between.Arm(() => new MeshOperations(Mesh).Patch(path, """{"content":{"verdicts":{"theirs":"failed"},"note":"theirs"}}"""));

        (await Patch(path, """{"content":{"verdicts":{"first":null},"note":"mine"}}""", ct)).Should().StartWith("Patched:");

        var (_, page) = await Read(path, ct);
        page.Verdicts.Keys.Order(StringComparer.Ordinal).Should().Equal(["theirs"], "null deletes the member it names, on the live node");
        page.Note.Should().Be("mine", "a key both writers named goes to the later write");
    }

    [Fact(Timeout = 180_000)]
    public async Task ATypeChangedDuringTheCheck_RefusesThePatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await CreatePage(ct);
        between.Arm(() => Mesh.GetMeshNodeStream(path)
            .Update(live => live with { NodeType = OtherType }).Take(1).Select(node => $"now {node.NodeType}"));

        var answer = await Patch(path, """{"content":{"note":"mine"}}""", ct);

        between.Answer.Should().Be($"now {OtherType}", "the control: the type really changed in between");
        answer.Should().StartWith("Error:").And.Contain("type changed").And.Contain("Nothing was written");
        (await Read(path, ct)).Page.Note.Should().Be("created", "the content was checked against the old type");
    }
}
