using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #10411 — a create writes its node, then the additional nodes its post-creation handlers name
/// (<see cref="INodePostCreationHandler.GetAdditionalNodes"/>: a Space's partition definition, a new
/// user's default settings). A store that goes away between the two answered the create with success and
/// dropped the additional node behind a Warning: nothing wrote it again. It is now recorded in the
/// <see cref="PendingWriteLedger"/> and written once the store answers again.
/// </summary>
public class AnExtraNodeOfACreateSurvivesAStoreOutageTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string OwnerPrefix = "owner-of-extra-";
    private const string ExtraId = "extra";

    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private PendingWriteLedger Ledger => Mesh.ServiceProvider.GetRequiredService<PendingWriteLedger>();

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage())
            .ConfigureServices(services => services.AddSingleton<INodePostCreationHandler, ExtraNodeHandler>());

    private static string NewOwner() => $"{TestPartition}/{OwnerPrefix}{Guid.NewGuid().ToString("N")[..10]}";

    private Task<MeshNode> Create(string path) =>
        NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                NodeType = "Markdown",
                Name = "Owner",
                State = MeshNodeState.Active,
            })
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the create is answered with success", TestContext.Current.CancellationToken);

    private Task<MeshNode?> Stored(string path) =>
        Storage.Read(path, Mesh.JsonSerializerOptions)
            .Take(1).DefaultIfEmpty(null)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the store answers the read", TestContext.Current.CancellationToken);

    private void TheStoreAnswersAgain() =>
        Storage.DeliverChangeFeedGap(new ChangeFeedGap(
            "postgresql:mesh_node_changes", DateTimeOffset.UtcNow.AddSeconds(-40), DateTimeOffset.UtcNow,
            "the managed database failed over (#10411)"));

    /// <summary>Store away for the additional node → recorded before the create answers → written when it is back.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnExtraNodeTheStoreCouldNotTake_IsWritten_WhenTheStoreAnswersAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = NewOwner();
        var extra = $"{owner}/{ExtraId}";
        var outage = Storage.RefuseWritesAsUnreachable(extra);
        try
        {
            await Create(owner);
            (await Stored(extra)).Should().BeNull("the store was away for the additional node");
            Ledger.Pending.Should().Contain(w => w.Path == extra,
                "the create answered success, so the platform owes the additional node");
        }
        finally
        {
            outage.Release();
        }

        var settled = Ledger.Outcomes.Where(o => o.Write.Path == extra)
            .Should().Within(TestTimeouts.CrossSilo).Emit("the additional node is written again", ct);
        TheStoreAnswersAgain();
        var outcome = await settled;

        outcome.Verdict.Should().Be(PendingWriteVerdict.Landed, outcome.Detail ?? "");
        (await Stored(extra)).Should().NotBeNull("nothing of the create is lost");
    }

    /// <summary>The production case: a new Space whose partition definition the store could not take.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ANewSpacesPartitionDefinition_IsWritten_WhenTheStoreAnswersAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var space = $"extraspace{Guid.NewGuid().ToString("N")[..8]}";
        var definition = $"Admin/Partition/{space}";
        var outage = Storage.RefuseWritesAsUnreachable(definition);
        try
        {
            await NodeFactory.CreateNode(new MeshNode(space) { NodeType = "Space", Name = "Space", State = MeshNodeState.Active })
                .Should().Within(TestTimeouts.Convergence).Emit("the Space is created", ct);
            Ledger.Pending.Should().Contain(w => w.Path == definition, "the Space still owes its partition definition");
        }
        finally
        {
            outage.Release();
        }

        var settled = Ledger.Outcomes.Where(o => o.Write.Path == definition)
            .Should().Within(TestTimeouts.CrossSilo).Emit("the partition definition is written again", ct);
        TheStoreAnswersAgain();
        var outcome = await settled;

        outcome.Verdict.Should().Be(PendingWriteVerdict.Landed, outcome.Detail ?? "");
        (await Stored(definition)).Should().NotBeNull();
    }

    /// <summary>A refusal that is a judgement stays best-effort: only an outage is worth writing again.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnExtraNodeTheStoreRejected_IsNotWrittenAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = NewOwner();
        var extra = $"{owner}/{ExtraId}";
        var rejection = Storage.RefuseWritesAsJudged(extra);
        try
        {
            await Create(owner);
            await rejection.Arrivals.Should().Within(TestTimeouts.Convergence).Emit("the store refused the write", ct);
            Ledger.Pending.Should().NotContain(w => w.Path == extra, "the store answered, and its answer was no");
        }
        finally
        {
            rejection.Release();
        }
    }

    private sealed class ExtraNodeHandler : INodePostCreationHandler
    {
        public string NodeType => "Markdown";

        public bool Matches(MeshNode node) => node.Id.StartsWith(OwnerPrefix, StringComparison.Ordinal);

        public IObservable<Unit> Handle(MeshNode createdNode, string? createdBy) => Observable.Empty<Unit>();

        public IEnumerable<MeshNode> GetAdditionalNodes(MeshNode createdNode) =>
            [new MeshNode(ExtraId, createdNode.Path) { NodeType = "Markdown", Name = "Extra" }];
    }
}
