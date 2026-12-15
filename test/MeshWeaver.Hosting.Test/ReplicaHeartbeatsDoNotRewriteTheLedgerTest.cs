using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data.Serialization;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Systemorph/MeshWeaver#7464, the part the coalescing and mark fixes left: on a seven-replica portal
/// the registry reconcile ledger still logged 23 <c>[MergeGuard] … refused stale/reordered cross-hub
/// write to 'updatedAt'</c> and 21 <c>OWNER_NACK_REENQUEUE … code=Conflict</c> a day. Every replica's
/// safety-net pass (every 30 min) ended with a mark that moved <c>LastReconciledAt</c> to its own clock
/// and re-stated an unchanged <c>Served</c> list as a NEW list — so every pass of every replica
/// rewrote the ledger and its root <c>updatedAt</c>, and two of those writes meeting inside the owner's
/// acknowledgement window refused each other.
///
/// <para>Asserted: a mark that only advances <c>LastReconciledAt</c> within the liveness granularity
/// writes nothing; anything else still writes; seven replicas' heartbeats over an hour rewrite the
/// ledger about twice instead of fourteen times; and two replicas racing from one base conflict once
/// and the loser's re-apply writes nothing. Negative controls: the same scenarios with liveness zero
/// (the pre-fix behaviour) write every heartbeat and re-write after the conflict.</para>
/// </summary>
public class ReplicaHeartbeatsDoNotRewriteTheLedgerTest
{
    private const string Url = "https://registry.example.org";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The granularity production uses with the default 30-minute safety net.</summary>
    private static readonly TimeSpan Liveness = TimeSpan.FromMinutes(15);

    /// <summary>What a safety-net pass marks: a NEW Served list with the same rows, every time.</summary>
    private static LedgerMark SafetyNetPass(DateTimeOffset at, string aiVersion = "4.7.7") =>
        new(Url, "Plugins", "HEAD", e => e with
        {
            Pending = false,
            PendingSince = null,
            LastFault = null,
            LastReconciledAt = at,
            LastReconciledVia = RegistryReconcileEntry.ViaSafetyNet,
            UndeliveredModules = ImmutableList<UndeliveredModule>.Empty,
            Served = [new ServedPackage("AI", aiVersion, "b85cb3eadaf08dd4", "4.0.15603")],
            TargetPlatform = "4.0.15609",
        });

    private static RegistryReconcileLedger Reconciled(DateTimeOffset at) =>
        RegistryReconcileLedgerMarks.Seed([SafetyNetPass(at)], at);

    [Fact]
    public void AHeartbeatWithinTheGranularity_WritesNothing()
    {
        RegistryReconcileLedgerMarks.Apply(Reconciled(T0), [SafetyNetPass(T0.AddMinutes(14))], T0.AddMinutes(14), Liveness)
            .Should().BeNull("only LastReconciledAt moved, and by less than the granularity");
        RegistryReconcileLedgerMarks.Apply(Reconciled(T0), [SafetyNetPass(T0.AddMinutes(-3))], T0, Liveness)
            .Should().BeNull("an older clock never moves the ledger back");
    }

    [Fact]
    public void AHeartbeatPastTheGranularity_Writes()
    {
        var next = RegistryReconcileLedgerMarks.Apply(
            Reconciled(T0), [SafetyNetPass(T0.AddMinutes(15))], T0.AddMinutes(15), Liveness);
        next.Should().NotBeNull();
        next!.Registries.Single().LastReconciledAt.Should().Be(T0.AddMinutes(15));
    }

    [Fact]
    public void ARealChangeWithinTheGranularity_StillWrites()
    {
        var live = Reconciled(T0);

        RegistryReconcileLedgerMarks.Apply(live, [SafetyNetPass(T0.AddMinutes(1), aiVersion: "4.7.8")], T0.AddMinutes(1), Liveness)
            .Should().NotBeNull("a new version served is a change");

        RegistryReconcileLedgerMarks.Apply(live, [new LedgerMark(Url, "Plugins", "HEAD", e => e with
            {
                LastReconciledAt = T0.AddMinutes(1),
                LastReconciledVia = RegistryReconcileEntry.ViaBroadcast,
            })], T0.AddMinutes(1), Liveness)
            .Should().NotBeNull("the route a pass came by is a change");

        RegistryReconcileLedgerMarks.Apply(live, [new LedgerMark(Url, "Plugins", "HEAD", e => e with
            {
                UndeliveredModules = [new UndeliveredModule("Sonos", "Sonos", "MeshWeaver.Sonos", "72ccdde3ff36ff96")],
            })], T0.AddMinutes(1), Liveness)
            .Should().NotBeNull("an undelivered module is a change");

        RegistryReconcileLedgerMarks.Apply(live, [new LedgerMark(Url, "Plugins", "HEAD", e => e with
            {
                Pending = true,
                PendingSince = T0.AddMinutes(1),
                LastFault = "503 from the registry",
            })], T0.AddMinutes(1), Liveness)
            .Should().NotBeNull("a fault is a change");
    }

    [Fact]
    public void LivenessZero_RecordsEveryHeartbeat()
    {
        // Negative control: the pre-fix behaviour.
        RegistryReconcileLedgerMarks.Apply(Reconciled(T0), [SafetyNetPass(T0.AddMinutes(1))], T0.AddMinutes(1))
            .Should().NotBeNull("with no granularity every pass rewrites the ledger");
    }

    [Theory]
    [InlineData(15, 2, 4)]
    [InlineData(0, 14, 14)]
    public void SevenReplicasOverOneHour_RewriteTheLedgerOnlyPerGranularity(int livenessMinutes, int atLeast, int atMost)
    {
        // Seven replicas, safety net every 31 minutes (the interval plus the pass), booted at
        // staggered minutes — the cadence the company instance's Loki shows for the ledger writes.
        var liveness = TimeSpan.FromMinutes(livenessMinutes);
        var passes = Enumerable.Range(0, 7)
            .SelectMany(replica => new[] { 0, 31 }.Select(offset => T0.AddMinutes(replica * 4 + offset + 1)))
            .OrderBy(at => at)
            .ToList();

        var live = Reconciled(T0);
        var writes = 0;
        foreach (var at in passes)
        {
            var next = RegistryReconcileLedgerMarks.Apply(live, [SafetyNetPass(at)], at, liveness);
            if (next is null)
                continue;
            writes++;
            live = next;
        }

        writes.Should().BeInRange(atLeast, atMost);
        (live.Registries.Single().LastReconciledAt >= passes[^1] - liveness).Should().BeTrue(
            "the ledger still says the installation reconciled within one granularity");
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(0, true)]
    public void TwoReplicasRacingFromOneBase_ConflictOnceAndTheRetryWritesNothing(int livenessMinutes, bool retryWrites)
    {
        var liveness = TimeSpan.FromMinutes(livenessMinutes);
        var l0 = Reconciled(T0);
        var baseJson = ToJson(l0);

        // Both replicas' passes end within the owner's acknowledgement window; each diffs against the
        // same mirror state, 20 minutes after the last recorded pass.
        var a = RegistryReconcileLedgerMarks.Apply(l0, [SafetyNetPass(T0.AddMinutes(20))], T0.AddMinutes(20), liveness);
        var b = RegistryReconcileLedgerMarks.Apply(l0, [SafetyNetPass(T0.AddMinutes(20).AddSeconds(2))], T0.AddMinutes(20).AddSeconds(2), liveness);
        // 20 minutes since the last recorded pass is past the granularity, so both replicas write.
        Assert.NotNull(a);
        Assert.NotNull(b);

        // A lands at the owner first.
        var live = baseJson.DeepClone().AsObject();
        var refusedA = new List<string>();
        MeshNodePatchMerge.Apply(live, Diff(baseJson, ToJson(a)), baseJson, refusedA.Add);
        refusedA.Should().BeEmpty();

        // B's patch from the same base is refused on 'updatedAt' — the conflict Loki counted.
        var probe = live.DeepClone().AsObject();
        var refusedB = new List<string>();
        MeshNodePatchMerge.Apply(probe, Diff(baseJson, ToJson(b)), baseJson, refusedB.Add);
        refusedB.Should().Contain("updatedAt");

        // The framework re-runs B's update on the owner's state.
        var current = live.Deserialize<RegistryReconcileLedger>(Json)!;
        var retried = RegistryReconcileLedgerMarks.Apply(current, [SafetyNetPass(T0.AddMinutes(20).AddSeconds(2))], T0.AddMinutes(20).AddSeconds(3), liveness);
        (retried is not null).Should().Be(retryWrites,
            retryWrites
                ? "pre-fix: the loser rewrites the ledger once more, widening the window for the next replica"
                : "the winner's pass already says the installation reconciled 2 s ago — nothing to write");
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
