#pragma warning disable CS1591

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Graph.ControlLane;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The control→instance lane end to end, over TWO meshes (Doc/Architecture/ControlLane): THIS test's
/// mesh is the CONTROL instance — it holds the target's own key as
/// <c>Hosting:PlatformWebhookSecret:lane-target</c> and receives reports in a real, signed webhook
/// inbox — and <see cref="TargetMesh"/> is the TARGET, with <c>ControlLane:Key</c> armed and the
/// platform's operations registered. Requests travel through <see cref="ControlLaneClient.Send"/>
/// into the target's <see cref="ControlLaneReceiver"/> (the same code the HTTP endpoint calls), and
/// reports travel back through <see cref="WebhookInbox.Deliver"/> on the control mesh, where they
/// must verify as the target's OWN key.
///
/// <para>🚨 The negatives are the point: a bad signature, a replay, an expired request, a request
/// for another deployment and a plan that is not the approved one must each touch NOTHING.</para>
/// </summary>
public class ControlLaneTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Deployment = "lane-target";
    private const string LaneKey = "lane-target-own-key-7f3c1b9e";
    private const string FleetSecret = "the-fleet-wide-inbox-secret";
    private const string OtherDeploymentKey = "another-deployments-own-key";
    private const string ControlInbox = "TestData/LaneInbox";
    private const string ControlAction = "Ops/Actions/lane-test";
    private const string EventInbox = "TestData/LaneEvents";

    private static readonly Uri Endpoint = ControlLaneClient.EndpointOf("lane-target.example")!;

    private TargetMesh? target;

    /// <summary>Every report the control inbox ACCEPTED and verified as the target's own key.</summary>
    private readonly ReplaySubject<ControlLaneReport> reports = new();

    private static IConfiguration ControlConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ControlLaneKeys.ControlKeySection] = FleetSecret,
            [ControlLaneKeys.ControlKeyOf(Deployment)] = LaneKey,
            [ControlLaneKeys.ControlKeyOf("other-deployment")] = OtherDeploymentKey,
            ["WebhookInbox:Targets:0"] = ControlInbox,
            ["WebhookInbox:Targets:0:SecretConfigKey"] = ControlLaneKeys.ControlKeySection,
        }).Build();

    private static IConfiguration TargetConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ControlLaneKeys.DeploymentKey] = Deployment,
            [ControlLaneKeys.TargetKey] = LaneKey,
            // The target's OWN inbox verifies with the fleet secret — the shape of a fleet portal.
            [ControlLaneKeys.ControlKeySection] = FleetSecret,
            ["WebhookInbox:Targets:0"] = "TestData/OwnInbox",
            ["WebhookInbox:Targets:0:SecretConfigKey"] = ControlLaneKeys.ControlKeySection,
            // The ONE local inbox this target accepts forwarded events into.
            [ControlLaneEvents.TargetsSection + ":0"] = EventInbox,
        }).Build();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddWebhookInbox()
            .AddControlLane()
            .ConfigureServices(services => services
                .AddSingleton(ControlConfiguration())
                .AddSingleton<IControlLaneTransport>(new InProcessTransport(this)));

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await AsSystem(Mesh, () => MeshQuery.CreateOrUpdateNode(new MeshNode(ControlInbox)
        {
            Name = "Lane inbox", NodeType = "Markdown", Content = new MarkdownContent { Content = "# inbox" },
        }));
        target = new TargetMesh(Output, this);
        await target.InitializeAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        if (target is not null)
            await target.DisposeAsync();
        reports.Dispose();
        await base.DisposeAsync();
    }

    // ───────────────────────────── the happy paths ─────────────────────────────

    [Fact(Timeout = 120000)]
    public async Task DeleteSpace_DryRunThenApprovedPlan_DeletesTheSpaceOnTheTarget_AndReportsSigned()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedSpace("Doomed");

        var dry = Request(ControlLaneOperation.DeleteSpace, "Doomed", dryRun: true);
        (await Send(dry, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var planned = await Terminal(dry, ct);
        planned.Status.Should().Be(ControlLaneStatus.Planned, planned.Message);
        planned.Plan.Should().NotBeNull();
        planned.Plan!.Steps.Select(s => s.Name).Should().Contain("Tear down the partition",
            "a space's content goes with its store in ONE teardown, never a per-node delete (policy governed-action-preflight)");
        planned.Plan.Steps.Select(s => s.Name).Should().NotContain("Delete content");
        planned.PlanDigest.Should().Be(planned.Plan.Digest());
        planned.Plan.Steps.Should().NotContain(s => s.Command.Contains("Doomed/Page"),
            "a plan never contains a listing — the sets are queries with counts");
        planned.Plan.Steps.Single(s => s.Name == "Tear down the partition").Targets
            .Should().Contain(t => t.Query == "path:Doomed scope:subtree" && t.Count == null,
                "the subtree is a query and deliberately uncounted");
        (await target.Exists("Doomed/Page")).Should().BeTrue("a dry run changes nothing");

        var real = Request(ControlLaneOperation.DeleteSpace, "Doomed", dryRun: false, planned.PlanDigest);
        (await Send(real, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var done = await Terminal(real, ct);
        done.Status.Should().Be(ControlLaneStatus.Done, done.Message);
        (await ReportsOf(real, ct)).Should().Contain(r => r.Status == ControlLaneStatus.Progress && r.Message.Contains("[DeleteSpace]"),
            "the verified deletion's audit line travels back to the control action");

        (await target.Exists("Doomed/Page")).Should().BeFalse();
        (await target.Exists("Doomed")).Should().BeFalse();
        var ledger = await target.Ledger(real.RequestId);
        ledger.Should().NotBeNull("the target keeps its own audit record of every request");
        ledger!.Status.Should().Be(ControlLaneStatus.Done);
        ledger.Request.ApprovedBy.Should().Be("approver@example.com");
        ledger.Log.Should().Contain(l => l.Contains("[DeleteSpace]"));
    }

    [Fact(Timeout = 120000)]
    public async Task Recycle_ThroughTheLane_RecyclesTheAddressOnTheTarget()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedPage("TestData/Recyclable");

        var dry = Request(ControlLaneOperation.Recycle, "TestData/Recyclable", dryRun: true);
        (await Send(dry, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var planned = await Terminal(dry, ct);
        planned.Status.Should().Be(ControlLaneStatus.Planned, planned.Message);

        var real = Request(ControlLaneOperation.Recycle, "TestData/Recyclable", dryRun: false, planned.PlanDigest);
        (await Send(real, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var done = await Terminal(real, ct);
        done.Status.Should().Be(ControlLaneStatus.Done, done.Message);
        (await ReportsOf(real, ct)).Should().Contain(r => r.Message.Contains("FRESH activation"));
    }

    [Fact(Timeout = 120000)]
    public async Task DeleteSpaceInventoryReadsRootAndPartitionDefinitionFromTheirLiveStreams()
    {
        var ct = TestContext.Current.CancellationToken;
        const string space = "LiveInventory";
        await target!.SeedSpace(space);

        await AsSystem(target.Hub, () => target.Hub.GetMeshNodeStream(space)
            .Update(root => root with { Name = "current-root-name" }));

        var seededRecord = PartitionOwnership.PartitionDefinitionNode(new MeshNode(space) { Name = space }, "stream-read test");
        var seededDefinition = (PartitionDefinition)seededRecord.Content!;
        var currentRecord = seededRecord with { Content = seededDefinition with { Table = "current_rows" } };
        await AsSystem(target.Hub, () => target.Hub.ServiceProvider.GetRequiredService<IMeshService>().CreateOrUpdateNode(currentRecord));

        var inventory = await SpaceDeletion.Inventory(target.Hub, space)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        inventory.Root.Should().NotBeNull();
        inventory.Root!.Name.Should().Be("current-root-name");
        inventory.Tables.Should().ContainSingle(table => table.Table == "current_rows" && table.Rows == 2,
            "the partition definition's live table mapping is part of the approved inventory");
        inventory.Unread.Should().BeEmpty();
    }

    // ───────────────────────────── the negatives ─────────────────────────────

    [Fact(Timeout = 120000)]
    public async Task ABadSignature_IsRefused_AndRecordsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedSpace("Kept1");
        var request = Request(ControlLaneOperation.DeleteSpace, "Kept1", dryRun: true);
        var body = ControlLaneWire.Body(request);

        foreach (var wrongKey in new[] { "not-the-key", FleetSecret, OtherDeploymentKey })
        {
            var receipt = await target.Receiver.Receive(body, ControlLaneWire.Sign(body, wrongKey))
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
            receipt.Verdict.Should().Be(ControlLaneVerdict.SignatureInvalid,
                "only this deployment's own key commands it — not the fleet secret, not another deployment's key");
        }
        var unsigned = await target.Receiver.Receive(body, null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        unsigned.Verdict.Should().Be(ControlLaneVerdict.SignatureInvalid);

        (await target.Ledger(request.RequestId)).Should().BeNull("a refused delivery leaves no record behind");
        (await target.Exists("Kept1/Page")).Should().BeTrue();
    }

    [Fact(Timeout = 120000)]
    public async Task AReplayedRequest_IsRefused_TheSecondTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedSpace("Kept2");
        var request = Request(ControlLaneOperation.DeleteSpace, "Kept2", dryRun: true);

        (await Send(request, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var replay = await Send(request, ct);
        replay.Verdict.Should().Be(ControlLaneVerdict.Replayed, replay.Why ?? "");
        replay.Why.Should().Contain("409");
        (await Terminal(request, ct)).Status.Should().Be(ControlLaneStatus.Planned);
    }

    [Fact(Timeout = 120000)]
    public async Task AnExpiredRequest_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedSpace("Kept3");
        var now = DateTimeOffset.UtcNow;
        var expired = Request(ControlLaneOperation.DeleteSpace, "Kept3", dryRun: true) with
        {
            IssuedAt = now.AddMinutes(-12),
            ExpiresAt = now.AddMinutes(-2),
        };
        var tooLong = Request(ControlLaneOperation.DeleteSpace, "Kept3", dryRun: true) with
        {
            ExpiresAt = now.AddHours(2),
        };

        (await Send(expired, ct)).Verdict.Should().Be(ControlLaneVerdict.Expired);
        (await Send(tooLong, ct)).Verdict.Should().Be(ControlLaneVerdict.Expired,
            "a request is valid for at most the lane's maximum lifetime, however it is signed");
        (await target.Ledger(expired.RequestId)).Should().BeNull();
        (await target.Exists("Kept3/Page")).Should().BeTrue();
    }

    [Fact(Timeout = 120000)]
    public async Task APlanThatIsNotTheApprovedOne_IsRefused_AndTouchesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedSpace("Kept4");
        var request = Request(ControlLaneOperation.DeleteSpace, "Kept4", dryRun: false,
            "sha256:" + new string('0', 64));

        (await Send(request, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted,
            "the request is authentic — it is the PLAN that does not match");
        var outcome = await Terminal(request, ct);
        outcome.Status.Should().Be(ControlLaneStatus.Refused);
        outcome.Message.Should().Contain("is not the plan that was approved");
        (await target.Exists("Kept4/Page")).Should().BeTrue("a plan mismatch touches nothing");
        (await target.Ledger(request.RequestId))!.Status.Should().Be(ControlLaneStatus.Refused);
    }

    [Fact(Timeout = 120000)]
    public async Task ARequestForAnotherDeployment_OrWithoutApproval_OrForAProtectedPartition_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var elsewhere = Request(ControlLaneOperation.Recycle, "TestData", dryRun: true) with { Deployment = "other-deployment" };
        var body = ControlLaneWire.Body(elsewhere);
        (await target!.Receiver.Receive(body, ControlLaneWire.Sign(body, LaneKey))
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken))
            .Verdict.Should().Be(ControlLaneVerdict.WrongDeployment);

        (await Send(Request(ControlLaneOperation.DeleteSpace, "Admin", dryRun: false, "sha256:" + new string('a', 64)) with
            { ApprovedBy = null }, ct))
            .Verdict.Should().Be(ControlLaneVerdict.Refused, "a real run needs an approver");
        (await Send(Request("Shell", "TestData", dryRun: true), ct))
            .Verdict.Should().Be(ControlLaneVerdict.Refused, "an operation no registered executor claims is refused by name");
        (await Send(Request(ControlLaneOperation.DeleteSpace, "Kept5", dryRun: true) with { Confirmation = "kept5" }, ct))
            .Verdict.Should().Be(ControlLaneVerdict.Refused, "a space deletion names its target twice, exactly");

        var admin = Request(ControlLaneOperation.DeleteSpace, "Admin", dryRun: true);
        (await Send(admin, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var refused = await Terminal(admin, ct);
        refused.Status.Should().Be(ControlLaneStatus.Refused);
        refused.Message.Should().Contain("system or fleet partition");
    }

    /// <summary>
    /// #7325: a space whose root is a <c>Store/Plugin</c> but which NO install record targets — a
    /// Store/Provision install — has no other governed removal path (the Store uninstall refuses for
    /// want of a <c>Plugins/{id}</c> record), and nothing re-installs it. It is planned like any space.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task DeleteSpace_OfAPackagePartitionNoInstallRecordTargets_IsPlanned()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedPackageSpace("Provisioned");

        var dry = Request(ControlLaneOperation.DeleteSpace, "Provisioned", dryRun: true);
        (await Send(dry, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var planned = await Terminal(dry, ct);
        planned.Status.Should().Be(ControlLaneStatus.Planned,
            "with no install record the Store uninstall cannot remove the space and nothing re-installs it — " + planned.Message);
        planned.Plan!.Steps.Select(s => s.Name).Should().Contain("Tear down the partition");
    }

    /// <summary>
    /// #7325, the other half: while an install record targets the space — by its id, or by a declared
    /// target partition — the Store uninstall IS the path, and the deletion is refused naming the record.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task DeleteSpace_OfAPackagePartitionAnInstallRecordTargets_IsRefused_NamingTheRecord()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedPackageSpace("Installed");
        await target.SeedPackageSpace("Retargeted");
        await target.SeedInstallRecord("Installed", targetPartition: null);
        await target.SeedInstallRecord("retarget-pkg", targetPartition: "Retargeted");

        foreach (var (space, record) in new[] { ("Installed", "Plugins/Installed"), ("Retargeted", "Plugins/retarget-pkg") })
        {
            var dry = Request(ControlLaneOperation.DeleteSpace, space, dryRun: true);
            (await Send(dry, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
            var refused = await Terminal(dry, ct);
            refused.Status.Should().Be(ControlLaneStatus.Refused, refused.Message);
            refused.Message.Should().Contain("uninstall the package through the Store").And.Contain(record);
            (await target.Exists($"{space}/Page")).Should().BeTrue();
        }
    }

    /// <summary>
    /// #7325 review: a COMMITTED install record the query index has not reached yet still blocks the
    /// deletion. The listing here is a complete answer that omits the record — exactly what an index
    /// trailing the store returns — and the ledger is still read from the storage seam's own child
    /// enumeration, so the record is found. A listing that is not an answer leaves the ledger unknown.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task InstallRecords_FindsACommittedRecordTheQueryIndexHasNotReached()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await target!.SeedPackageSpace("Lagged");
        await target.SeedInstallRecord("lagged-pkg", targetPartition: "Lagged");
        var query = SpaceDeletion.InstallRecordsQuery();

        (await target.InstallRecordsOver("Lagged", new MeshReading(query, [], true, null, [])))
            .Should().Equal(["Plugins/lagged-pkg"], "the store enumeration has no index lag");
        (await target.InstallRecordsOver("Lagged", new MeshReading(query, [], false, null, [])))
            .Should().BeNull("negative control: a listing that is not an answer never reads as 'no record'");
    }

    /// <summary>
    /// #7325 review: a STORAGE FAULT on the ledger's enumeration leaves the ledger unknown, even when
    /// the query listing is a complete answer that omits the record (an index trailing the store). The
    /// store is read through the production composite (<see cref="PersistenceService"/>) with the fault
    /// injected under it. Its child listing used to turn a provider fault into an EMPTY listing, so the
    /// ledger could not be read through it; it now reports the fault (MeshWeaver#9995).
    /// Controls: the same composite faults <c>ListChildPaths</c> while the fault is armed, the fault is proven injected by its arrivals,
    /// and with the fault released the very same composite finds the committed record.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task InstallRecords_AStorageFaultWithACompleteButEmptyListing_LeavesTheLedgerUnknown()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await target!.SeedPackageSpace("Faulted");
        await target.SeedInstallRecord("faulted-pkg", targetPartition: "Faulted");
        var completeButEmpty = new MeshReading(SpaceDeletion.InstallRecordsQuery(), [], true, null, []);
        var injector = new FaultInjectingStorageAdapter(target.Hub.ServiceProvider.GetRequiredService<IStorageAdapter>(), "ledger");
        IStorageAdapter composite = new PersistenceService([new WritableProvider(injector)]);

        using (var fault = injector.FailOperations(SpaceDeletion.InstalledPackagesPartition, StorageLegs.Enumerate))
        {
            (await target.InstallRecordsOver("Faulted", composite, completeButEmpty))
                .Should().BeNull("a store that could not be enumerated never reads as 'no install record'");
            fault.ArrivalCount.Should().BeGreaterThan(0, "the fault must actually have been injected");
            var listing = () => composite.ListChildPaths(SpaceDeletion.InstalledPackagesPartition).Take(1)
                .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
            (await Assert.ThrowsAsync<ChildListingIncompleteException>(listing)).NodePaths.Should().BeEmpty(
                "the composite's child listing reports the same fault, never an empty answer");
        }

        (await target.InstallRecordsOver("Faulted", composite, completeButEmpty))
            .Should().Equal(["Plugins/faulted-pkg"], "positive control: the same composite, unfaulted, finds the record");
    }

    /// <summary>A writable partition provider over one adapter — the composite's input.</summary>
    private sealed class WritableProvider(IStorageAdapter adapter) : IPartitionStorageProvider
    {
        public string Name => "ledger";
        public bool IsReadOnly => false;
        public IStorageAdapter Adapter => adapter;
    }

    // ───────────────────────────── forwarded events ─────────────────────────────

    [Fact(Timeout = 120000)]
    public async Task AForwardedEvent_IsStoredVerbatim_InTheDeclaredInbox_Once()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedPage(EventInbox);
        const string payload = "{\"action\":\"completed\",\"repository\":{\"full_name\":\"o/r\"},\"check_suite\":{\"pull_requests\":[{\"number\":7}]}}";
        var evt = ControlLaneClient.NewEvent(Deployment, ControlLaneEventSource.GitHub, "check_suite", EventInbox, payload, DateTimeOffset.UtcNow);

        (await Forward(evt, ct)).Verdict.Should().Be(ControlLaneVerdict.Accepted);
        var stored = await target.Stored(evt.EventId);
        stored.Should().NotBeNull("the event lands at {target}/_Inbox/{eventId}");
        stored!.Body.Should().Be(payload, "the payload is stored verbatim — the consumer re-reads live state from it");
        stored.Headers[ControlLaneEvents.GitHubEventHeader].Should().Be("check_suite");
        stored.Headers[ControlLaneEvents.EventIdHeader].Should().Be(evt.EventId);
        stored.Headers.ContainsKey(ControlLaneWire.SignatureHeader).Should().BeFalse(
            "it carries no inbox signature, so a consumer that verifies one (the platform-build watcher) drops it");

        var replay = await Forward(evt, ct);
        replay.Verdict.Should().Be(ControlLaneVerdict.Replayed, replay.Why ?? "");
        (await target.Ledger(evt.EventId)).Should().BeNull("an event runs nothing, so it writes no operation ledger");
    }

    [Fact(Timeout = 120000)]
    public async Task AForwardedEvent_ForAnUndeclaredInbox_OrAnotherDeployment_OrBadlySigned_IsRefused_AndStoresNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await target!.SeedPage(EventInbox);
        await target.SeedPage("TestData/OwnInbox");
        var now = DateTimeOffset.UtcNow;

        var undeclared = ControlLaneClient.NewEvent(Deployment, ControlLaneEventSource.GitHub, "pull_request", "TestData/OwnInbox", "{}", now);
        var refused = await Forward(undeclared, ct);
        refused.Verdict.Should().Be(ControlLaneVerdict.Refused,
            "the lane stores only into an inbox the target declared for it — not even its own public webhook inbox");
        (await target.AnyStored(undeclared.EventId, "TestData/OwnInbox")).Should().BeFalse();

        var elsewhere = ControlLaneClient.NewEvent("other-deployment", ControlLaneEventSource.GitHub, "pull_request", EventInbox, "{}", now);
        var body = ControlLaneWire.Body(elsewhere);
        (await target.Receiver.Receive(body, ControlLaneWire.Sign(body, LaneKey)).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct))
            .Verdict.Should().Be(ControlLaneVerdict.WrongDeployment);

        var forged = ControlLaneClient.NewEvent(Deployment, ControlLaneEventSource.GitHub, "pull_request", EventInbox, "{}", now);
        var forgedBody = ControlLaneWire.Body(forged);
        foreach (var wrongKey in new[] { FleetSecret, OtherDeploymentKey })
            (await target.Receiver.Receive(forgedBody, ControlLaneWire.Sign(forgedBody, wrongKey)).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct))
                .Verdict.Should().Be(ControlLaneVerdict.SignatureInvalid, "only this deployment's own key forwards to it");
        (await target.AnyStored(forged.EventId)).Should().BeFalse();

        var stale = ControlLaneClient.NewEvent(Deployment, ControlLaneEventSource.GitHub, "pull_request", EventInbox, "{}", now.AddMinutes(-20));
        (await Forward(stale, ct)).Verdict.Should().Be(ControlLaneVerdict.Expired);
    }

    [Fact]
    public void AnEvent_IsNeitherARequestNorAReport_AndNeitherIsAnEvent()
    {
        var evt = ControlLaneClient.NewEvent(Deployment, ControlLaneEventSource.GitHub, "pull_request", EventInbox, "{}", DateTimeOffset.UtcNow);
        var body = ControlLaneWire.Body(evt);
        ControlLaneWire.ParseEvent(body).Should().NotBeNull();
        ControlLaneWire.ParseRequest(body).Should().BeNull("an event must never parse as a command");
        ControlLaneWire.ParseReport(body).Should().BeNull();
        ControlLaneWire.ParseEvent(ControlLaneWire.Body(Request(ControlLaneOperation.Recycle, "X", true))).Should().BeNull(
            "a request must never be stored as an event");
        ControlLaneEvents.Admit(evt, Deployment, DateTimeOffset.UtcNow, []).Verdict.Should().Be(ControlLaneVerdict.Refused,
            "an armed lane with no declared event inbox accepts none");
    }

    /// <summary>
    /// #9540: a store whose create reached no verdict in time (a <see cref="TimeoutException"/> — the
    /// stalled lifecycle verdict is one by type) was answered as a 422 REFUSAL, though nothing refused
    /// the event and whether it lands later is unknown. It is an availability answer (503) the sender
    /// retries. Controls: an existing inbox node is still a replay, and any other fault still refuses.
    /// </summary>
    [Fact]
    public void AStalledStore_IsUnavailable_NotRefused()
    {
        var stalled = ControlLaneEvents.ReceiptForStoreFault(
            new TimeoutException("CreateNode of 'X/_Inbox/e' reached no verdict within 30s: it was still waiting at stage 'write'."),
            "e1");
        stalled.Verdict.Should().Be(ControlLaneVerdict.Unavailable, "a stall is not a refusal");
        stalled.StatusCode.Should().Be(503);
        stalled.RequestId.Should().Be("e1");

        // The shape a REAL stall reaches Store in: the create handler answers its stalled verdict as a
        // failed response typed Unavailable, and the create surface throws it through ToException —
        // an InvalidOperationException with the typed reason on Data, not a TimeoutException.
        var handlerAnswer = CreateNodeResponse
            .Fail("CreateNode of 'X/_Inbox/e' reached no verdict within 30s: it was still waiting at stage 'write'.",
                NodeCreationRejectionReason.Unavailable)
            .ToException("X/_Inbox/e");
        handlerAnswer.Should().NotBeOfType<TimeoutException>("the create surface does not rethrow a stall as a timeout");
        var answered = ControlLaneEvents.ReceiptForStoreFault(handlerAnswer, "e3");
        answered.Verdict.Should().Be(ControlLaneVerdict.Unavailable, "the handler typed the stall Unavailable");
        answered.StatusCode.Should().Be(503);

        var other = ControlLaneEvents.ReceiptForStoreFault(new InvalidOperationException("validator said no"), "e2");
        other.Verdict.Should().Be(ControlLaneVerdict.Refused, "a genuine store fault still refuses");
        other.StatusCode.Should().Be(422);
    }

    private Task<ControlLaneReceipt> Forward(ControlLaneEvent evt, CancellationToken ct) =>
        ControlLaneClient.Forward(Mesh, evt, Endpoint)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    // ───────────────────────────── the keys (pure) ─────────────────────────────

    [Fact]
    public void TheLane_RefusesToArm_WithoutItsOwnKey_OrWithAnInboxSecret()
    {
        ControlLaneKeys.ArmingRefusal(TargetConfiguration()).Should().BeNull();
        ControlLaneKeys.ArmingRefusal(Config((ControlLaneKeys.DeploymentKey, Deployment)))
            .Should().Contain(ControlLaneKeys.TargetKey);
        ControlLaneKeys.ArmingRefusal(Config((ControlLaneKeys.TargetKey, LaneKey)))
            .Should().Contain(ControlLaneKeys.DeploymentKey);
        ControlLaneKeys.ArmingRefusal(Config(
                (ControlLaneKeys.DeploymentKey, Deployment), (ControlLaneKeys.TargetKey, FleetSecret),
                ("WebhookInbox:Targets:0", "Hosting/PlatformBuilds"),
                ("WebhookInbox:Targets:0:SecretConfigKey", ControlLaneKeys.ControlKeySection),
                (ControlLaneKeys.ControlKeySection, FleetSecret)))
            .Should().Contain("REFUSES to arm", "a lane armed with an inbox secret would take commands from every sender of it");
    }

    [Fact]
    public void TheControlSide_SignsOnlyWithTheDeploymentsOwnKey()
    {
        ControlLaneKeys.ControlKeyFor(ControlConfiguration(), Deployment).Key.Should().Be(LaneKey);
        ControlLaneKeys.ControlKeyFor(ControlConfiguration(), "never-provisioned").Refusal
            .Should().Contain("never the fleet-wide inbox secret");
        ControlLaneKeys.ControlKeyFor(Config(
                (ControlLaneKeys.ControlKeySection, FleetSecret), (ControlLaneKeys.ControlKeyOf(Deployment), FleetSecret)),
                Deployment).Refusal
            .Should().Contain("equals the fleet-wide inbox secret");
    }

    /// <summary>
    /// 🚨 PRE-FLIGHT AT PARK (policy governed-action-preflight): the incident's 31,065-row space plans ONE
    /// teardown and passes; the one per-node leg (GitSync) and the no-store sweep are bounded, and a plan over
    /// either bound is refused before it is offered.
    /// </summary>
    [Fact]
    public void ALargeSpace_IsOneTeardown_AndAnOversizedLeg_IsRefusedAtPark()
    {
        var large = new SpaceDeletionInventory
        {
            Space = "UWDeepfield", Schema = "uwdeepfield", StoreExists = true,
            Tables = [new SpaceTableCount("mesh_nodes", 15780), new SpaceTableCount("activities", 14514), new SpaceTableCount("threads", 771)],
        };
        SpaceDeletion.PreflightRefusal(large).Should().BeNull("a reported store is one drop, whatever its size");
        var (steps, notes) = SpaceDeletion.PlanSteps(large);
        steps.Select(s => s.Name).Should().Contain("Tear down the partition");
        steps.Select(s => s.Name).Should().NotContain("Delete content");
        notes.Should().Contain(n => n.StartsWith("PRE-FLIGHT"));

        SpaceDeletion.PreflightRefusal(large with { GitSyncRows = SpaceDeletion.PerNodeDeleteBound + 1 })
            .Should().Contain("Refused at park");
        var hugeNoStore = large with { StoreExists = null, Tables = [new SpaceTableCount("mesh_nodes", SpaceDeletion.SweepBound + 1)] };
        SpaceDeletion.PreflightRefusal(hugeNoStore).Should().Contain("sweep bound");
        SpaceDeletion.TeardownCommand(large with { StoreExists = null }).Should().Contain("swept below the pipeline");
    }

    /// <summary>
    /// 🚨 A PLAN TARGET IS TESTED BY RUNNING ITS QUERY (#6040). The GitSync removal is issued for every
    /// row <see cref="SpaceDeletion.IsGitSync"/> names — typed, or at or beneath a <c>_GitSync</c>
    /// segment — and the plan used to bind THAT count beside a query selecting the typed rows alone.
    /// Each target's count is now the number of rows its own predicate selects.
    /// </summary>
    [Fact]
    public void AGitSyncTarget_CountsTheRowsItsOwnQuerySelects()
    {
        static MeshNode Row(string path, string? nodeType = null) => MeshNode.FromPath(path) with { Name = path, NodeType = nodeType };
        var rows = new[]
        {
            Row("S/_GitSync", SpaceDeletion.GitSyncNodeType),        // typed and named: the usual shape
            Row("S/_GitSync/state"), Row("S/_GitSync/state/x"),      // beneath it: neither typed nor named
            Row("S/Sub/_GitSync", "Markdown"),                       // named, otherwise typed
            Row("S/Elsewhere/Sync", SpaceDeletion.GitSyncNodeType),  // typed, not named
            Row("S/Gone/_GitSync/state"), Row("S/Gone/_GitSync/state/x"), // beneath a segment that holds no node
            Row("S/Gone/_GitSync/_Activity/a", "Activity"),               // …and a satellite row there: no untyped query reads its table
            Row("S/Page", "Markdown"),
        };
        var inventory = SpaceDeletion.Fold("S", null, rows, recordExists: true, storeExists: true, [], []);

        inventory.GitSync.Should().HaveCount(8, "the removal is still issued for every row the predicate names");
        inventory.GitSyncRows.Should().Be(8, "the command's row count covers the satellite row no untyped target can");
        var targets = SpaceDeletion.PlanSteps(inventory).Steps.Single(s => s.Name == "Remove GitSync configuration").Targets;
        targets.Should().HaveCount(3);
        foreach (var planTarget in targets)
        {
            Func<MeshNode, bool> selects = planTarget.Query == SpaceDeletion.GitSyncQuery("S")
                ? SpaceDeletion.IsGitSyncTyped
                // The two untyped queries read no satellite table, so neither may count a row in one.
                : planTarget.Query == SpaceDeletion.GitSyncNamedQuery("S")
                    ? row => SpaceDeletion.IsGitSyncNamed(row) && !SatelliteTableMapping.IsSatellitePath(row.Path)
                    : planTarget.Query == SpaceDeletion.GitSyncBeneathQuery("S/Gone/_GitSync")
                        ? row => row.Path.StartsWith("S/Gone/_GitSync/", StringComparison.Ordinal)
                                 && !SatelliteTableMapping.IsSatellitePath(row.Path)
                        : throw new InvalidOperationException($"unexpected GitSync target query '{planTarget.Query}'");
            planTarget.Count.Should().Be(rows.Count(selects), $"'{planTarget.Query}' must count exactly what it selects");
        }
        // 🚨 Every row the removal is issued for is in a target, or beneath a row one selects — the plan
        // never authorizes a delete of rows no target names. The segment with no node of its own is the
        // case that had none: its rows were deleted under a placeholder that selected nothing.
        var roots = rows.Where(r => SpaceDeletion.IsGitSyncTyped(r) || SpaceDeletion.IsGitSyncNamed(r)).Select(r => r.Path)
            .Concat(SpaceDeletion.UnselectedGitSyncSegments(inventory)).ToArray();
        inventory.GitSync.Should().OnlyContain(
            path => roots.Any(root => path == root || path.StartsWith(root + "/", StringComparison.Ordinal)));
        targets.Should().NotContain(t => t.Count == 0, "a target that selects nothing names no set the step acts on");
        targets.Single(t => t.Label == SpaceDeletion.TargetGitSyncBeneath).Count.Should().Be(2,
            "the satellite row beneath the segment is in the command's row count, never in an untyped query's");

        // The ordinary space — one typed `_GitSync`, rows beneath it — keeps ONE target, and its count
        // is the one row the typed query selects, never the three rows the removal covers.
        var ordinary = SpaceDeletion.Fold("S", null, rows.Take(3), recordExists: true, storeExists: true, [], []);
        var only = SpaceDeletion.GitSyncTargets(ordinary).Should().ContainSingle().Subject;
        only.Query.Should().Be(SpaceDeletion.GitSyncQuery("S"));
        only.Count.Should().Be(1);
        ordinary.GitSyncRows.Should().Be(3);
    }

    /// <summary>
    /// 🚨 EVERYTHING STAYS COMPATIBLE: a copy of the inventory record that predates the per-query split
    /// round-trips <see cref="SpaceDeletionInventory.GitSync"/> alone (MeshWeaver.Plugins'
    /// DeleteSpaceRunner does, through its own inventory record). That field keeps the meaning it had —
    /// every row typed as a GitSync configuration or at or beneath a <c>_GitSync</c> segment — and such
    /// an inventory is planned exactly as before: ONE <c>gitsync</c> target counting it. Read as
    /// "no split", never as "no GitSync rows", which dropped the target from every such plan.
    /// </summary>
    [Fact]
    public void AnInventoryWithoutTheSplit_KeepsTheLegacyGitSyncTarget()
    {
        static MeshNode Row(string path, string? nodeType = null) => MeshNode.FromPath(path) with { Name = path, NodeType = nodeType };
        var rows = new[]
        {
            Row("S/_GitSync", SpaceDeletion.GitSyncNodeType), Row("S/_GitSync/state"),
            Row("S/Sub/_GitSync", "Markdown"), Row("S/Elsewhere/Sync", SpaceDeletion.GitSyncNodeType),
            Row("S/Gone/_GitSync/_Activity/a", "Activity"), Row("S/Page", "Markdown"),
        };
        var folded = SpaceDeletion.Fold("S", null, rows, recordExists: true, storeExists: true, [], []);

        // The legacy field is the union the code before the split produced, row for row.
        var legacyUnion = rows
            .Where(r => r.NodeType == SpaceDeletion.GitSyncNodeType || r.Path.Split('/').Contains("_GitSync"))
            .Select(r => r.Path).OrderBy(p => p, StringComparer.Ordinal);
        folded.GitSync.Should().Equal(legacyUnion);
        folded.HasGitSyncSplit.Should().BeTrue("Fold always reads the split");
        folded.GitSync.Should().Equal(
            folded.GitSyncTyped!.Union(folded.GitSyncNamed!).Union(folded.GitSyncContent!)
                .Union(rows.Where(r => SatelliteTableMapping.IsSatellitePath(r.Path) && SpaceDeletion.IsGitSync(r)).Select(r => r.Path))
                .OrderBy(p => p, StringComparer.Ordinal),
            "the split partitions what the legacy field names; it never adds a row to it");

        // What a mirror that predates the split hands back: every field it knows, none of the three new ones.
        var mirrored = new SpaceDeletionInventory
        {
            Space = folded.Space, Schema = folded.Schema, StoreExists = folded.StoreExists, RecordExists = folded.RecordExists,
            Tables = folded.Tables, Grants = folded.Grants, GitSync = folded.GitSync, GitSyncRows = folded.GitSyncRows,
            NodeTypes = folded.NodeTypes, ContentRoots = folded.ContentRoots,
        };
        mirrored.HasGitSyncSplit.Should().BeFalse();
        var step = SpaceDeletion.PlanSteps(mirrored).Steps.Single(s => s.Name == "Remove GitSync configuration");
        var only = step.Targets.Should().ContainSingle().Subject;
        only.Label.Should().Be(SpaceDeletion.TargetGitSync);
        only.Query.Should().Be(SpaceDeletion.GitSyncQuery("S"));
        only.Count.Should().Be(folded.GitSync.Count, "the target and count the plan bound before the split");
        SpaceDeletion.UnselectedGitSyncSegments(mirrored).Should().BeEmpty();
    }

    /// <summary>
    /// The reader's own test, run against a real mesh: every GitSync target's query, executed as
    /// system, returns exactly the count the plan binds — for a space holding an untyped
    /// <c>_GitSync</c> with a row beneath it and a second one deeper down (#6040).
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task EveryGitSyncTargetQuery_ReturnsTheCountThePlanBinds()
    {
        const string space = "Sync6040";
        var instance = target!;
        // Seeded with a split (namespace, id), as a real `_GitSync` node is: the query's `id:` filter
        // reads the node id, and SeedPage's single-argument MeshNode keeps the whole path as its id.
        foreach (var path in new[] { $"{space}/_GitSync", $"{space}/_GitSync/state", $"{space}/Sub/_GitSync", $"{space}/Page" })
            await instance.Seed(MeshNode.FromPath(path) with
            {
                Name = path, NodeType = "Markdown", Content = new MarkdownContent { Content = "# page" },
            });

        // The inventory lists through the index, which trails the creates: wait for the reading that
        // holds both `_GitSync` rows and the row beneath the first.
        var inventory = await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => SpaceDeletion.Inventory(instance.Hub, space)).Concat()
            .Where(i => i.GitSync.Count == 3)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        var targets = SpaceDeletion.GitSyncTargets(inventory);
        var named = targets.Should().ContainSingle("no row is typed as a GitSync configuration, so only the named target is offered").Subject;
        named.Count.Should().Be(2);
        (await instance.Selects(named.Query)).Should().Be(2,
            $"running '{named.Query}' is how a reader tests the bound count");
        (await instance.Selects(SpaceDeletion.GitSyncQuery(space))).Should().Be(0,
            "the typed query selects none of these rows, which is why the predicate's count beside it could not be tested");
    }

    /// <summary>
    /// 🚨 Rows beneath a <c>_GitSync</c> segment that holds NO node — what a half-removed space leaves —
    /// are a target of their own, and its query selects exactly them on a real mesh. The removal is
    /// issued for each of these rows; before, the plan stated them as a query that selected nothing.
    /// </summary>
    [Fact(Timeout = 120000)]
    public async Task RowsBeneathAGitSyncSegmentWithNoNode_AreATargetWhoseQuerySelectsThem()
    {
        const string space = "Sync6040Gone";
        var instance = target!;
        foreach (var path in new[] { $"{space}/Deep/_GitSync/state", $"{space}/Deep/_GitSync/state/x", $"{space}/Page" })
            await instance.Seed(MeshNode.FromPath(path) with
            {
                Name = path, NodeType = "Markdown", Content = new MarkdownContent { Content = "# page" },
            });

        var inventory = await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => SpaceDeletion.Inventory(instance.Hub, space)).Concat()
            .Where(i => i.GitSync.Count == 2)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        var beneath = SpaceDeletion.GitSyncTargets(inventory).Should().ContainSingle(
            "neither the typed nor the named query selects a row here, so the segment itself is the target").Subject;
        beneath.Label.Should().Be(SpaceDeletion.TargetGitSyncBeneath);
        beneath.Query.Should().Be(SpaceDeletion.GitSyncBeneathQuery($"{space}/Deep/_GitSync"));
        beneath.Count.Should().Be(2);
        (await instance.Selects(beneath.Query)).Should().Be(2,
            $"running '{beneath.Query}' is how a reader tests the bound count");
        (await instance.Selects(SpaceDeletion.GitSyncNamedQuery(space))).Should().Be(0,
            "no row is named _GitSync, which is why the named query could not stand for these rows");
    }

    [Fact]
    public void TwoExecutorsClaimingOneOperation_AreRefusedAtConstruction()
    {
        var act = () => new ControlLaneReceiver(Mesh, [new DeleteSpaceOperation(), new DeleteSpaceOperation()],
            new InboxSink(this), Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlLaneReceiver>.Instance);
        var refused = Record.Exception(act);
        refused.Should().BeOfType<InvalidOperationException>();
        refused!.Message.Should().Contain("claimed by 2 executors");
    }

    [Fact]
    public void TheRecord_MustClaimTheLaneKey_AndOneKeySlotPerDeployment()
    {
        ControlLaneKeys.BindingRefusal(Deployment, null, null).Should().Contain("declares no controlLaneKeySecret");
        ControlLaneKeys.BindingRefusal(Deployment, "x-ControlLaneKey", null).Should().BeNull();
        ControlLaneKeys.BindingRefusal(Deployment, "x-Key", "x-Key").Should().BeNull();
        ControlLaneKeys.BindingRefusal(Deployment, "x-ControlLaneKey", "x-AnnouncementKey")
            .Should().Contain("ONE key per deployment");
    }

    [Fact]
    public void AReport_CannotBeReadAsARequest_AndVerifiesOnlyWithItsOwnDeploymentsKey()
    {
        var report = new ControlLaneReport
        {
            Deployment = Deployment, RequestId = ControlLaneClient.NewRequestId(), Action = ControlAction,
            Operation = ControlLaneOperation.DeleteSpace, Target = "X", Status = ControlLaneStatus.Done, At = DateTimeOffset.UtcNow,
        };
        var body = ControlLaneWire.Body(report);
        ControlLaneWire.ParseRequest(body).Should().BeNull("one key serves both directions, so the body says which it is");
        ControlLaneWire.ParseReport(ControlLaneWire.Body(Request(ControlLaneOperation.Recycle, "X", true))).Should().BeNull();

        ControlLaneClient.VerifyReport(ControlConfiguration(), ControlLaneWire.Sign(body, LaneKey), body).Report.Should().NotBeNull();
        ControlLaneClient.VerifyReport(ControlConfiguration(), ControlLaneWire.Sign(body, FleetSecret), body).Refusal
            .Should().Contain("does not verify with that deployment's own key");
        ControlLaneClient.VerifyReport(ControlConfiguration(), ControlLaneWire.Sign(body, OtherDeploymentKey), body).Refusal
            .Should().Contain("does not verify with that deployment's own key");

        var drifted = report with
        {
            Plan = ControlLanePlan.Of(ControlLaneOperation.DeleteSpace, Deployment, [("Step", "command", true)]),
            PlanDigest = "sha256:" + new string('b', 64),
        };
        var driftedBody = ControlLaneWire.Body(drifted);
        ControlLaneClient.VerifyReport(ControlConfiguration(), ControlLaneWire.Sign(driftedBody, LaneKey), driftedBody).Refusal
            .Should().Contain("drifted");
    }

    [Fact]
    public void ThePlanDigest_IsTheActionPlanV1Encoding()
    {
        // Pinned against the in-mesh ActionPlanSnapshot.Digest (MeshWeaver.Plugins) for the same inputs:
        // kind, deployment, no namespace, no image, executor, one step. Both sides must agree byte for byte.
        var plan = ControlLanePlan.Of("Recycle", "memex-cloud", [("Recycle", "hub.RecycleNode(\"A\", reason) as system", false)]);
        plan.Digest().Should().Be(Sha("action-plan/v1;7:Recycle;11:memex-cloud;~;~;12:control-lane;1:1;1:1;4:safe;7:Recycle;"
                                      + "38:hub.RecycleNode(\"A\", reason) as system;"));
    }

    [Fact]
    public void APlanWithTargets_IsTheActionPlanV2Encoding()
    {
        // Pinned against the in-mesh ActionPlanSnapshot.Digest (MeshWeaver.Plugins) for a structured
        // step: after each step, the target count, then each target's query and count (never its label).
        var plan = ControlLanePlan.OfSteps("DeleteSpace", "memex-cloud",
        [
            new ControlLanePlanStep
            {
                Name = "Delete content", Command = "del", Destructive = true,
                Targets =
                [
                    new ControlLanePlanTarget { Label = "content-roots", Query = "path:X", Count = 1 },
                    new ControlLanePlanTarget { Label = "subtree", Query = "path:X scope:subtree", Count = null },
                ],
            },
        ]);
        plan.Digest().Should().Be(Sha("action-plan/v2;11:DeleteSpace;11:memex-cloud;~;~;12:control-lane;1:1;"
                                      + "1:1;11:destructive;14:Delete content;3:del;1:2;6:path:X;1:1;20:path:X scope:subtree;~;"));
        (plan with { Steps = [plan.Steps[0] with { Targets = [plan.Steps[0].Targets[0] with { Label = "renamed" }, plan.Steps[0].Targets[1]] }] })
            .Digest().Should().Be(plan.Digest(), "a target's label is shown, never bound");
    }

    [Fact]
    public void SpaceDeletionExistenceQueriesDoNotProjectRootOrPartitionContent()
    {
        SpaceDeletion.ParentListingQuery("TestData/Recyclable").Should().Be("path:TestData scope:children select:path");
        SpaceDeletion.RootQuery("LiveInventory").Should().Be("path:LiveInventory select:path",
            "a space root is read exactly in its own partition — never listed through the empty root, "
            + "which names no partition and UNIONs every schema (#5508)");
        new QueryParser().Parse(SpaceDeletion.RootQuery("LiveInventory")).IsSufficientlySpecified()
            .Should().BeTrue("the existence read of a space root must anchor to a partition (#5508)");
        new QueryParser().Parse("path: scope:children select:path").IsSufficientlySpecified()
            .Should().BeFalse("negative control: the previous root listing names no partition");
        SpaceDeletion.RecordQuery("LiveInventory").Should().Be("path:Admin/Partition scope:children select:path");
        SpaceDeletion.InventoryQueries("LiveInventory").First().Should().Be(SpaceDeletion.RootQuery("LiveInventory"));
    }

    /// <summary>
    /// #7325 review: an install record's manifest is matched whatever shape its content arrives in.
    /// The catalog writes a TYPED manifest, and a <c>ContentAs</c> into a differently-named local
    /// projection answers null for it — which ignored the declared target and let the space of a
    /// retargeted package read as "no record targets it". An unreadable manifest leaves the whole
    /// ledger unknown (null), never "not this one".
    /// </summary>
    [Fact]
    public void InstallRecordsTargeting_ReadsATypedManifest_AndAnUnreadableOneLeavesTheLedgerUnknown()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        MeshNode Record(string id, object? content) => new(id, "Plugins") { NodeType = "Package", Content = content };
        var typed = Record("retarget-pkg", new TypedManifest { Id = "retarget-pkg", TargetPartition = "Retargeted" });
        var json = Record("other", System.Text.Json.JsonSerializer.SerializeToElement(new { id = "other", targetPartition = (string?)null }));
        var node = Record("noded", System.Text.Json.Nodes.JsonNode.Parse("""{"Id":"noded","TargetPartition":"Retargeted"}"""));

        SpaceDeletion.InstallRecordsTargeting("Retargeted", [typed, json, node], options)
            .Should().Equal("Plugins/noded", "Plugins/retarget-pkg");
        SpaceDeletion.InstallRecordsTargeting("retarget-pkg", [typed], options)
            .Should().BeEmpty("a declared target partition wins over the id");
        SpaceDeletion.InstallRecordsTargeting("other", [typed, json], options).Should().Equal("Plugins/other");
        // The fallback is the RECORD's id, never the manifest's (PackageInstaller.TargetPartitionOf).
        var renamed = Record("Installed", System.Text.Json.JsonSerializer.SerializeToElement(new { id = "Other", targetPartition = (string?)null }));
        SpaceDeletion.InstallRecordsTargeting("Installed", [renamed], options).Should().Equal("Plugins/Installed");
        SpaceDeletion.InstallRecordsTargeting("Other", [renamed], options)
            .Should().BeEmpty("the manifest's own id is not where the installer put the package");
        SpaceDeletion.InstallRecordsTargeting("Retargeted", [typed, Record("broken", 42)], options)
            .Should().BeNull("a record whose target cannot be read may be the one naming this space");
        SpaceDeletion.InstallRecordsTargeting("Retargeted", [Record("empty", null)], options).Should().BeNull();
        new MeshNode("x") { Content = new TypedManifest { Id = "x", TargetPartition = "Retargeted" } }
            .ContentAs<TypedManifestProbe>(options)
            .Should().BeNull("negative control: a differently-named CLR type is never recovered by ContentAs");
    }

    /// <summary>A typed manifest, as the catalog materializes one (a CLR type the Graph assembly does not know).</summary>
    private sealed record TypedManifest
    {
        public string Id { get; init; } = "";
        public string? TargetPartition { get; init; }
    }

    /// <summary>The install manifest the target mesh's records carry — a stand-in for the PluginCatalog's own type, registered under the same name.</summary>
    public sealed record PackageManifest
    {
        public string Id { get; init; } = "";
        public string? TargetPartition { get; init; }
    }

    /// <summary>A differently-named projection with the same fields — the shape the previous code read through.</summary>
    private sealed record TypedManifestProbe
    {
        public string? Id { get; init; }
        public string? TargetPartition { get; init; }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static string Sha(string text) =>
        "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static ControlLaneRequest Request(string operation, string targetPath, bool dryRun, string? digest = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new ControlLaneRequest
        {
            Kind = ControlLaneRequest.RequestKind,
            RequestId = ControlLaneClient.NewRequestId(),
            Deployment = Deployment,
            Operation = operation,
            Target = targetPath,
            Confirmation = targetPath,
            DryRun = dryRun,
            PlanDigest = digest,
            Reason = "control lane test",
            RequestedBy = "requester@example.com",
            ApprovedBy = dryRun ? null : "approver@example.com",
            ApprovedAt = dryRun ? null : now,
            Action = ControlAction,
            IssuedAt = now,
            ExpiresAt = now + ControlLaneClient.DefaultLifetime,
        };
    }

    private Task<ControlLaneReceipt> Send(ControlLaneRequest request, CancellationToken ct) =>
        ControlLaneClient.Send(Mesh, request, Endpoint)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<ControlLaneReport> Terminal(ControlLaneRequest request, CancellationToken ct) =>
        reports.Where(r => r.RequestId == request.RequestId && ControlLaneStatus.IsTerminal(r.Status, request.DryRun))
            .FirstAsync().Timeout(TimeSpan.FromSeconds(60)).Await(ct);

    private Task<IList<ControlLaneReport>> ReportsOf(ControlLaneRequest request, CancellationToken ct) =>
        reports.Where(r => r.RequestId == request.RequestId).TakeUntil(r => ControlLaneStatus.IsTerminal(r.Status, request.DryRun))
            .ToList().Timeout(TimeSpan.FromSeconds(60)).Await(ct);

    // The work is COMPOSED inside the system scope: a write primitive captures the caller's identity
    // when it is called, not when it is subscribed.
    private static Task<T> AsSystem<T>(IMessageHub hub, Func<IObservable<T>> work) =>
        hub.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(work)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    /// <summary>Hands the signed body to the TARGET's receiver and answers exactly as the endpoint does.</summary>
    private sealed class InProcessTransport(ControlLaneTest test) : IControlLaneTransport
    {
        public IObservable<ControlLaneAnswer> Post(Uri endpoint, string body, string signature) =>
            test.target!.Receiver.Receive(body, signature)
                .Select(receipt => ControlLaneReceiver.Answer(receipt, TargetConfiguration()));
    }

    /// <summary>Delivers the target's reports into the CONTROL mesh's real, signed webhook inbox.</summary>
    private sealed class InboxSink(ControlLaneTest test) : IControlLaneReportSink
    {
        public IObservable<System.Reactive.Unit> Send(IMessageHub hub, ControlLaneReport report, string body, string signature)
        {
            var configuration = ControlConfiguration();
            return WebhookInbox.Deliver(test.Mesh, WebhookInbox.ReadTargets(configuration), ControlInbox, "application/json",
                    [new(ControlLaneWire.SignatureHeader, signature)], body)
                .Take(1)
                .Select(result =>
                {
                    if (result.Status != WebhookInbox.DeliveryStatus.Accepted || !result.SignatureVerified
                        || result.SenderKey != Deployment)
                        throw new InvalidOperationException(
                            $"the control inbox did not accept the report as '{Deployment}''s own: {result.Status}, sender {result.SenderKey}");
                    var (verified, refusal) = ControlLaneClient.VerifyReport(configuration, signature, body);
                    if (verified is null)
                        throw new InvalidOperationException(refusal);
                    test.reports.OnNext(verified);
                    return System.Reactive.Unit.Default;
                });
        }
    }

    /// <summary>The TARGET instance: a second, independent mesh with the lane armed.</summary>
    private sealed class TargetMesh(ITestOutputHelper output, ControlLaneTest control) : MonolithMeshTestBase(output)
    {
        public IMessageHub Hub => Mesh;

        protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
            => base.ConfigureMesh(builder)
                .AddWebhookInbox()
                .AddControlLane()
                // The two NodeTypes a package partition and its install record carry (#7325).
                .AddMeshNodes(
                    new MeshNode("Plugin", "Store") { Name = "Plugin" },
                    new MeshNode("Package") { Name = "Package" })
                .ConfigureHub(config => config.WithType<PackageManifest>(nameof(PackageManifest)))
                .ConfigureServices(services => services
                    .AddSingleton(TargetConfiguration())
                    .AddSingleton<IControlLaneReportSink>(new InboxSink(control)));

        public ControlLaneReceiver Receiver => Mesh.ServiceProvider.GetRequiredService<ControlLaneReceiver>();

        public async Task SeedSpace(string space)
        {
            await SeedTopLevel(new MeshNode(space) { Name = space, NodeType = "Space" });
            await SeedPage($"{space}/Page");
        }

        /// <summary>A space rooted in a <c>Store/Plugin</c> (a package partition), with one page.</summary>
        public async Task SeedPackageSpace(string space)
        {
            await SeedTopLevel(new MeshNode(space) { Name = space, NodeType = SpaceDeletion.PackageRootNodeType });
            await SeedPage($"{space}/Page");
        }

        /// <summary>
        /// An install record <c>Plugins/{id}</c>, carrying a TYPED, REGISTERED manifest as the
        /// PluginCatalog writes one. Never an untyped JSON element: the record is read from its
        /// owning stream, and content no registered type can read degrades there (the shard gate
        /// <c>check-untyped-content.sh</c> reports it), which is not the shape production writes.
        /// </summary>
        public Task SeedInstallRecord(string id, string? targetPartition) =>
            Seed(new MeshNode(id, "Plugins")
            {
                Name = id,
                NodeType = "Package",
                Content = new PackageManifest { Id = id, TargetPartition = targetPartition },
            });

        public Task Seed(MeshNode node) => AsSystem(Mesh, () => MeshQuery.CreateOrUpdateNode(node));

        /// <summary>The install records targeting <paramref name="space"/>, with <paramref name="listing"/> standing in for the query index.</summary>
        public Task<ImmutableList<string>?> InstallRecordsOver(string space, MeshReading listing) =>
            AsSystem(Mesh, () => SpaceDeletion.InstallRecords(Mesh, space, Observable.Return(listing)));

        /// <summary>As above, enumerating the ledger through <paramref name="storage"/>.</summary>
        public Task<ImmutableList<string>?> InstallRecordsOver(string space, IStorageAdapter storage, MeshReading listing) =>
            AsSystem(Mesh, () => SpaceDeletion.InstallRecords(Mesh, space, storage, Observable.Return(listing)));

        public Task SeedPage(string path) =>
            AsSystem(Mesh, () => MeshQuery.CreateOrUpdateNode(new MeshNode(path)
            {
                Name = path, NodeType = "Markdown", Content = new MarkdownContent { Content = "# page" },
            }));

        /// <summary>How many rows a query selects, read as system and asserted to be an answer.</summary>
        public async Task<int> Selects(string query)
        {
            var reading = await AsSystem(Mesh, () => MeshReading.Read(MeshQuery, query));
            reading.IsAnswer.Should().BeTrue(reading.WhyNotAnAnswer ?? "");
            return reading.Rows.Count;
        }

        public async Task<bool> Exists(string path)
        {
            var reading = await AsSystem(Mesh, () => MeshReading.Read(MeshQuery, $"path:{path} limit:1"));
            reading.IsAnswer.Should().BeTrue(reading.WhyNotAnAnswer ?? "");
            return reading.Rows.Any(r => r.Path == path);
        }

        /// <summary>An ACCEPTED event's stored node, read through its own authoritative stream (never the index, which may lag the create).</summary>
        public Task<WebhookEvent?> Stored(string eventId, string inbox = EventInbox) =>
            AsSystem(Mesh, () => Mesh.GetMeshNodeStream($"{inbox}/{WebhookInbox.InboxContainer}/{eventId}")
                .Where(node => node is not null)
                .Select(node => node!.ContentAs<WebhookEvent>(Mesh.JsonSerializerOptions)));

        /// <summary>Whether a REFUSED event left anything behind — a listing of the inbox, asserted to be an answer.</summary>
        public async Task<bool> AnyStored(string eventId, string inbox = EventInbox)
        {
            var reading = await AsSystem(Mesh, () => MeshReading.Read(MeshQuery, $"path:{inbox}/{WebhookInbox.InboxContainer} scope:children"));
            reading.IsAnswer.Should().BeTrue(reading.WhyNotAnAnswer ?? "");
            return reading.Rows.Any(r => r.Id == eventId);
        }

        public async Task<ControlLaneRecord?> Ledger(string requestId)
        {
            var path = ControlLaneAdmission.LedgerPath(requestId);
            var reading = await AsSystem(Mesh, () => MeshReading.Read(MeshQuery, $"path:{path} limit:1"));
            return reading.Rows.FirstOrDefault(r => r.Path == path)?.ContentAs<ControlLaneRecord>(Mesh.JsonSerializerOptions);
        }
    }

    /// <summary>#9206: a report added to the record after the one that ended the request does not take the end back.</summary>
    [Theory]
    [InlineData(ControlLaneStatus.Accepted, ControlLaneStatus.Planned, ControlLaneStatus.Planned)]
    [InlineData(ControlLaneStatus.Progress, ControlLaneStatus.Done, ControlLaneStatus.Done)]
    [InlineData(ControlLaneStatus.Done, ControlLaneStatus.Progress, ControlLaneStatus.Done)]
    [InlineData(ControlLaneStatus.Failed, ControlLaneStatus.Planned, ControlLaneStatus.Failed)]
    [InlineData(ControlLaneStatus.Done, ControlLaneStatus.Failed, ControlLaneStatus.Failed)]
    [InlineData(ControlLaneStatus.Progress, null, ControlLaneStatus.Progress)]
    public void AnEndIsNotTakenBackByAnEarlierReport(string stored, string? reported, string expected) =>
        ControlLaneStatus.After(stored, reported).Should().Be(expected);
}
