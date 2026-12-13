using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Systemorph/MeshWeaver#7464, the cross-replica half. Every replica of a portal runs one
/// <see cref="RegistryUpdateReconciler"/>, and all of them record onto the ONE node
/// <c>Plugins/_RegistryReconcileLedger</c>. Each used to write a FULL SNAPSHOT of its own in-memory
/// state, seeded empty at its boot: the last replica's view won the entry, a booting replica's first
/// mark put back a bare entry (no <c>Served</c>, no <c>LastReconciledAt</c>), and two replicas writing
/// within the mirror's lag answered each other with <c>[MergeGuard] … refused stale/reordered cross-hub
/// write to 'updatedAt'</c> and an <c>OWNER_NACK_REENQUEUE … code=Conflict</c> (counted in Loki on the
/// public instance and the cloud instance).
///
/// <para>Asserted: two replicas marking concurrently — one from a stale base, merged by the
/// framework's own three-way merge (<see cref="MeshNodePatchMerge"/>) — end with ONE entry carrying
/// both replicas' fields; a booting replica's "attempted" mark over an existing entry writes nothing;
/// and on a real mesh, two reconcilers marking the same entry keep each other's fields. Negative
/// control: the pre-fix projection of the second replica's state, written over the first replica's
/// entry, loses <c>Served</c> and <c>LastReconciledVia</c>.</para>
/// </summary>
public class TwoReplicasMarkingTheLedgerLoseNothingTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string Url = "https://registry.example.org";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 19, 0, 0, TimeSpan.Zero);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false }));

    private static LedgerMark Broadcast(DateTimeOffset at) => new(Url, "Plugins", "HEAD", e => e with
    {
        LastReconciledAt = at,
        LastReconciledVia = RegistryReconcileEntry.ViaBroadcast,
    });

    private static LedgerMark Attempted() => new(Url, "Plugins", "HEAD", e => e);

    private static LedgerMark Deferred(DateTimeOffset at) => new(Url, "Plugins", "HEAD", e => e with
    {
        Pending = true,
        PendingSince = at,
        LastFault = "503 from the registry",
    });

    private static RegistryReconcileLedger Reconciled() => new()
    {
        Registries =
        [
            new RegistryReconcileEntry
            {
                Url = Url,
                Name = "Plugins",
                Ref = "HEAD",
                LastReconciledAt = T0,
                LastReconciledVia = RegistryReconcileEntry.ViaBoot,
                Served = [new ServedPackage("AI", "4.7.3", "9c6bf63bffd9a3a2", "4.0.15494")],
                TargetPlatform = "4.0.15538",
            },
        ],
        UpdatedAt = T0,
    };

    [Fact]
    public void TwoReplicasFromAStaleBase_EndWithOneEntryCarryingBothMarks()
    {
        var l0 = Reconciled();
        var baseJson = ToJson(l0);

        // Replica A's broadcast mark lands first.
        var a = RegistryReconcileLedgerMarks.Apply(l0, [Broadcast(T0.AddMinutes(1))], T0.AddMinutes(1))!;
        var live = ToJson(a);

        // Replica B's mirror still holds l0: its boot "attempted" mark and its deferral, merged by the
        // owner against B's stale base.
        IReadOnlyList<LedgerMark> marksB = [Attempted(), Deferred(T0.AddMinutes(2))];
        var b = RegistryReconcileLedgerMarks.Apply(l0, marksB, T0.AddMinutes(2))!;
        var refused = new List<string>();
        MeshNodePatchMerge.Apply(live, Diff(baseJson, ToJson(b)), baseJson, refused.Add);
        refused.Should().Contain("updatedAt",
            "precondition: a write from a stale base is a conflict, which is what makes the writer re-apply");

        // The re-apply: B's marks again, on the state the owner now holds.
        var current = live.Deserialize<RegistryReconcileLedger>(Json)!;
        var retried = RegistryReconcileLedgerMarks.Apply(current, marksB, T0.AddMinutes(3))!;
        var retryRefused = new List<string>();
        var currentJson = ToJson(current);
        MeshNodePatchMerge.Apply(live, Diff(currentJson, ToJson(retried)), currentJson, retryRefused.Add);
        retryRefused.Should().BeEmpty("the re-applied write starts from the owner's state");

        var final = live.Deserialize<RegistryReconcileLedger>(Json)!;
        var entry = final.Registries.Should().ContainSingle("one entry per registry, whatever the merge appended").Subject;
        entry.LastReconciledVia.Should().Be(RegistryReconcileEntry.ViaBroadcast, "replica A's mark survives");
        entry.Pending.Should().BeTrue("replica B's mark lands");
        entry.LastFault.Should().Be("503 from the registry");
        entry.Served.Should().ContainSingle(s => s.PackageId == "AI", "what neither replica touched is kept");
        entry.TargetPlatform.Should().Be("4.0.15538");
    }

    [Fact]
    public void ThePreFixSnapshotOfAFreshReplica_ErasesWhatTheOtherReplicaRecorded()
    {
        // Negative control: the pre-fix write — the booting replica's own state, a seed entry with its
        // marks applied, projected as the whole ledger — over the entry replica A recorded.
        var a = RegistryReconcileLedgerMarks.Apply(Reconciled(), [Broadcast(T0.AddMinutes(1))], T0.AddMinutes(1))!;
        var seed = new RegistryReconcileEntry { Url = Url, Name = "Plugins", Ref = "HEAD" };
        var snapshot = new RegistryReconcileLedger
        {
            Registries = [Deferred(T0.AddMinutes(2)).Mutate(Attempted().Mutate(seed))],
            UpdatedAt = T0.AddMinutes(2),
        };
        var live = ToJson(a);
        MeshNodePatchMerge.Apply(live, Diff(live, ToJson(snapshot)), live.DeepClone().AsObject());
        var entry = live.Deserialize<RegistryReconcileLedger>(Json)!.Registries.Single();
        entry.Served.Should().BeNull("the snapshot carried none — what the other replica recorded is gone");
        entry.LastReconciledVia.Should().BeNull();
    }

    [Fact]
    public void AMarkThatChangesNothing_WritesNothing()
    {
        RegistryReconcileLedgerMarks.Apply(Reconciled(), [Attempted()], T0.AddHours(1))
            .Should().BeNull("a booting replica's 'attempted' mark over an existing entry is no write");
        RegistryReconcileLedgerMarks.Apply(null, [Attempted()], T0)!.Registries
            .Should().ContainSingle(e => e.Url == Url, "…but on a ledger with no entry it records the registry");
    }

    [Fact(Timeout = 120_000)]
    public async Task TwoReconcilersOnOneMesh_KeepEachOthersFields()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = new PluginRegistryReference { Name = "Plugins", Url = Url };
        using var first = new RegistryUpdateReconciler(Mesh, NullLogger<RegistryUpdateReconciler>.Instance);
        using var second = new RegistryUpdateReconciler(Mesh, NullLogger<RegistryUpdateReconciler>.Instance);

        first.Mark(registry, e => e with
        {
            LastReconciledAt = T0,
            LastReconciledVia = RegistryReconcileEntry.ViaBoot,
            Served = [new ServedPackage("AI", "4.7.3", "9c6bf63bffd9a3a2", "4.0.15494")],
        });
        await WaitFor(() => first.PendingLedgerMarks == 0, ct);
        var written = await Read(e => e.Served is { Count: 1 }, ct);

        // A replica that just booted marks the registry as attempted: nothing to write.
        second.Mark(registry, e => e);
        await WaitFor(() => second.PendingLedgerMarks == 0, ct);
        (await ReadNode(ct))!.Version.Should().Be(written.Version, "an 'attempted' mark over an existing entry writes nothing");

        // Both replicas mark at once.
        var marks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
        {
            if (i % 2 == 0)
                first.Mark(registry, e => e with { LastReconciledAt = T0.AddMinutes(i), LastReconciledVia = RegistryReconcileEntry.ViaBroadcast });
            else
                second.Mark(registry, e => e with { Pending = true, LastFault = "fault " + i });
        }, ct)).ToArray();
        await Task.WhenAll(marks);
        await WaitFor(() => first.PendingLedgerMarks == 0 && second.PendingLedgerMarks == 0, ct);

        var entry = (await Read(e => e.LastReconciledVia == RegistryReconcileEntry.ViaBroadcast && e.Pending, ct));
        var ledger = entry.ContentAs<RegistryReconcileLedger>(Mesh.JsonSerializerOptions)!;
        var only = ledger.Registries.Should().ContainSingle().Subject;
        only.Served.Should().ContainSingle(s => s.PackageId == "AI", "neither replica's marks may erase the boot's Served list");
        only.LastFault.Should().StartWith("fault ");
    }

    private async Task<MeshNode> Read(Func<RegistryReconcileEntry, bool> until, System.Threading.CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Convergence;
        while (true)
        {
            var node = await ReadNode(ct);
            var entries = node?.ContentAs<RegistryReconcileLedger>(Mesh.JsonSerializerOptions)?.Registries;
            if (node is not null && entries is { Count: > 0 } && entries.All(until))
                return node;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("the ledger never reached the expected entry: "
                    + (entries is null ? "no ledger" : JsonSerializer.Serialize(entries, Json)));
            await Task.Delay(50, ct);
        }
    }

    private Task<MeshNode?> ReadNode(System.Threading.CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() => Mesh.GetMeshNode(RegistryUpdateReconciler.LedgerPath, TimeSpan.FromSeconds(10)))
            .Take(1).Select(n => (MeshNode?)n).ToTask(ct);

    private static async Task WaitFor(Func<bool> condition, System.Threading.CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Convergence;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not reached");
            await Task.Delay(20, ct);
        }
    }

    private static JsonObject ToJson(RegistryReconcileLedger ledger) =>
        JsonSerializer.SerializeToNode(ledger, Json)!.AsObject();

    /// <summary>The top-level members that differ — the shape of the cross-hub merge patch.</summary>
    private static JsonObject Diff(JsonObject from, JsonObject to)
    {
        var patch = new JsonObject();
        foreach (var (key, value) in to)
            if (!JsonNode.DeepEquals(from[key], value))
                patch[key] = value?.DeepClone();
        return patch;
    }
}
