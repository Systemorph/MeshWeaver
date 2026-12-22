using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// Deterministic repro + spec for the owner-side MONOTONIC-TRIGGER merge
/// (<see cref="DataExtensions.RebaseMonotonicTriggers"/> composed into
/// <see cref="DataExtensions.ApplyMeshNodeMerge"/> — the exact seam the
/// <c>PatchDataRequest</c> handler runs for a cross-hub MeshNode write).
///
/// <para>Incident pinned (memex-cloud 2026-07-20, Store/Plugin): during a GitSync burst every
/// mirror's cached base lags the owner, so an EXPLICIT compile trigger — a cross-hub
/// <c>stream.Update</c> stamping a NEW (strictly larger) <c>RequestedReleaseAt</c> — arrived
/// with <c>base ≠ live</c>. The generic three-way merge treats every conflicting scalar as
/// non-mergeable and REFUSES it, keeping the live value: the user's compile request was
/// silently LOST ("[MergeGuard] refused stale/reordered cross-hub write"), and the stuck
/// NodeType could never be re-triggered remotely. For the contractually strictly-increasing
/// trigger the conflict IS mergeable — the newest instant wins — so the merge must land a
/// FORWARD trigger (rebasing the writer's stale base) while still dropping a BACKWARD (flapped)
/// one and still refusing every other conflicting scalar.</para>
/// </summary>
public class MonotonicTriggerMergeTest
{
    private static readonly JsonSerializerOptions Options = new();

    private const string HubPath = "Store/Plugin";

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-07-20T21:40:00Z");
    private static readonly DateTimeOffset T1 = DateTimeOffset.Parse("2026-07-20T21:41:00Z");
    private static readonly DateTimeOffset T2 = DateTimeOffset.Parse("2026-07-20T21:43:00Z");
    private static readonly DateTimeOffset T3 = DateTimeOffset.Parse("2026-07-20T21:45:00Z");

    private static JsonObject Node(params (string Key, JsonNode? Value)[] contentFields)
    {
        var content = new JsonObject();
        foreach (var (k, v) in contentFields)
            content[k] = v;
        return new JsonObject { ["Content"] = content };
    }

    private static JsonNode Instant(DateTimeOffset at) => JsonValue.Create(at.ToString("o"));

    private static JsonObject Merge(JsonObject live, JsonObject patch, JsonObject baseValues)
    {
        var message = new PatchDataRequest(new MeshNodeReference(), new RawJson(patch.ToJsonString(Options)))
        {
            BaseValues = new RawJson(baseValues.ToJsonString(Options))
        };
        DataExtensions.ApplyMeshNodeMerge(
            live, patch, isMeshNode: true, message, Options, logger: null, HubPath);
        return live;
    }

    private static DateTimeOffset ReadTrigger(JsonObject live) =>
        DateTimeOffset.Parse(live["Content"]!["RequestedReleaseAt"]!.GetValue<string>());

    /// <summary>
    /// THE incident case: the writer's mirror lagged the owner (base=T1 while live already
    /// advanced to T2), and the writer stamps a genuinely NEWER trigger T3. The generic
    /// scalar-conflict refusal silently swallowed T3 → the explicit compile trigger produced no
    /// compile, ever. The monotonic merge must land T3: a strictly-increasing trigger merges by
    /// "newest instant wins" regardless of the writer's base.
    /// </summary>
    [Fact]
    public void ForwardTrigger_OverStaleBase_LandsNewerTrigger()
    {
        var live = Node(("RequestedReleaseAt", Instant(T2)));
        var @base = Node(("RequestedReleaseAt", Instant(T1)));
        var patch = Node(("RequestedReleaseAt", Instant(T3)));

        Merge(live, patch, @base);

        Assert.Equal(T3, ReadTrigger(live));
    }

    /// <summary>
    /// The original flap guard stays intact: a reordered/stale patch carrying an OLDER trigger
    /// (T0 &lt; live T2) must never move the trigger backward — the live value is kept.
    /// </summary>
    [Fact]
    public void BackwardTrigger_OverStaleBase_KeepsLive()
    {
        var live = Node(("RequestedReleaseAt", Instant(T2)));
        var @base = Node(("RequestedReleaseAt", Instant(T1)));
        var patch = Node(("RequestedReleaseAt", Instant(T0)));

        Merge(live, patch, @base);

        Assert.Equal(T2, ReadTrigger(live));
    }

    /// <summary>
    /// Unchanged-since-base fast path is untouched: base == live ⇒ the writer's forward value
    /// applies exactly as before (no conflict, no rebase needed).
    /// </summary>
    [Fact]
    public void ForwardTrigger_CleanBase_AppliesUnchanged()
    {
        var live = Node(("RequestedReleaseAt", Instant(T2)));
        var @base = Node(("RequestedReleaseAt", Instant(T2)));
        var patch = Node(("RequestedReleaseAt", Instant(T3)));

        Merge(live, patch, @base);

        Assert.Equal(T3, ReadTrigger(live));
    }

    /// <summary>
    /// The monotonic exception is scoped to the ONE contractually strictly-increasing trigger.
    /// Every other conflicting scalar (here CompilationStatus — the compile single-flight
    /// state) keeps the REFUSE semantics: a stale-based cross-hub status write must never
    /// clobber the owner's live state (that protection is what keeps a stale mirror from
    /// flipping Compiling back to Pending mid-compile).
    /// </summary>
    [Fact]
    public void NonMonotonicScalarConflict_StillRefused()
    {
        var live = Node(("CompilationStatus", JsonValue.Create("Compiling")),
            ("RequestedReleaseAt", Instant(T2)));
        var @base = Node(("CompilationStatus", JsonValue.Create("Ok")),
            ("RequestedReleaseAt", Instant(T1)));
        var patch = Node(("CompilationStatus", JsonValue.Create("Pending")),
            ("RequestedReleaseAt", Instant(T3)));

        Merge(live, patch, @base);

        Assert.Equal("Compiling", live["Content"]!["CompilationStatus"]!.GetValue<string>());
        // …while the monotonic trigger in the SAME patch still lands.
        Assert.Equal(T3, ReadTrigger(live));
    }

    // ═════════════════════════════════════════════════════════════════════════════
    // THE AUDIT STAMP IS NOT CALLER DATA — DataExtensions.RebaseAuditStamp
    //
    // MeshNodeStreamHandle stamps LastModified = UtcNow onto EVERY cross-hub patch itself, so
    // the second of two concurrent writers ALWAYS carries a base stamp the owner has already
    // moved past. Under the generic scalar rule that is a guaranteed refusal on every
    // concurrent write — and since a PARTIAL refusal nacks Conflict (#2463/#2840), a write that
    // fully landed is answered with "re-read and re-apply", re-running the caller's mutation.
    // LastModified is monotonic by construction, so it merges newest-wins like the release
    // trigger; LastModifiedBy travels with whichever stamp wins.
    // ═════════════════════════════════════════════════════════════════════════════

    private static JsonObject Stamped(DateTimeOffset at, string? by = null)
    {
        var o = new JsonObject { ["LastModified"] = Instant(at), ["Content"] = new JsonObject() };
        if (by is not null) o["LastModifiedBy"] = JsonValue.Create(by);
        return o;
    }

    private static int MergeCountingRefusals(JsonObject live, JsonObject patch, JsonObject baseValues)
    {
        var message = new PatchDataRequest(new MeshNodeReference(), new RawJson(patch.ToJsonString(Options)))
        {
            BaseValues = new RawJson(baseValues.ToJsonString(Options))
        };
        return DataExtensions.ApplyMeshNodeMerge(
            live, patch, isMeshNode: true, message, Options, logger: null, HubPath);
    }

    /// <summary>
    /// A mixed patch (MeshWeaver#9586): <c>Status</c> changed on the owner since the writer's base,
    /// <c>AcceptedAt</c> did not. An all-or-nothing patch leaves the owner's node unchanged, down to
    /// the order of its members. The default keeps the field that did not conflict (#2463, #2840).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMixedPatch_LeavesNothing_OnlyWhenItIsAllOrNothing(bool allOrNothing)
    {
        var live = Node(("Status", 2), ("AcceptedAt", null), ("Note", "kept"));
        var before = live.ToJsonString();
        var patch = Node(("Status", 1), ("AcceptedAt", Instant(T1)));
        var message = new PatchDataRequest(new MeshNodeReference(), new RawJson(patch.ToJsonString(Options)))
        {
            BaseValues = new RawJson(Node(("Status", 0), ("AcceptedAt", null)).ToJsonString(Options)),
            AllOrNothing = allOrNothing,
        };

        var refused = DataExtensions.ApplyMeshNodeMerge(
            live, patch, isMeshNode: true, message, Options, logger: null, HubPath);

        Assert.Equal(1, refused);
        if (allOrNothing)
            Assert.Equal(before, live.ToJsonString());
        else
        {
            Assert.Equal(2, live["Content"]!["Status"]!.GetValue<int>());
            Assert.NotNull(live["Content"]!["AcceptedAt"]);
        }
    }

    /// <summary>With nothing refused, an all-or-nothing patch lands whole.</summary>
    [Fact]
    public void AnAllOrNothingPatchWithoutAConflict_Lands()
    {
        var live = Node(("Status", 0), ("AcceptedAt", null));
        var patch = Node(("Status", 1), ("AcceptedAt", Instant(T1)));
        var message = new PatchDataRequest(new MeshNodeReference(), new RawJson(patch.ToJsonString(Options)))
        {
            BaseValues = new RawJson(Node(("Status", 0), ("AcceptedAt", null)).ToJsonString(Options)),
            AllOrNothing = true,
        };

        Assert.Equal(0, DataExtensions.ApplyMeshNodeMerge(
            live, patch, isMeshNode: true, message, Options, logger: null, HubPath));
        Assert.Equal(1, live["Content"]!["Status"]!.GetValue<int>());
        Assert.NotNull(live["Content"]!["AcceptedAt"]);
    }

    /// <summary>
    /// The concurrent-write case, and the reason #1009's resubmit was re-run: the writer's base
    /// stamp (T1) is stale because another writer stamped T2 first, and this writer stamps T3.
    /// Refusing that would report a Conflict for a write with no disagreement in it at all.
    /// </summary>
    [Fact]
    public void ForwardAuditStamp_OverStaleBase_LandsAndIsNotRefused()
    {
        var live = Stamped(T2, "user-a");
        var @base = Stamped(T1, "user-b");
        var patch = Stamped(T3, "user-b");

        var refused = MergeCountingRefusals(live, patch, @base);

        Assert.Equal(0, refused);
        Assert.Equal(T3, DateTimeOffset.Parse(live["LastModified"]!.GetValue<string>()));
        Assert.Equal("user-b", live["LastModifiedBy"]!.GetValue<string>());
    }

    /// <summary>
    /// A stamp that arrives BEHIND the live one is superseded, not conflicting: drop it (with its
    /// author) and keep the newer live stamp. Still no refusal — nothing was lost that the newer
    /// write did not already replace.
    /// </summary>
    [Fact]
    public void BackwardAuditStamp_IsDroppedNotRefused()
    {
        var live = Stamped(T2, "user-a");
        var @base = Stamped(T0, "user-b");
        var patch = Stamped(T1, "user-b");

        var refused = MergeCountingRefusals(live, patch, @base);

        Assert.Equal(0, refused);
        Assert.Equal(T2, DateTimeOffset.Parse(live["LastModified"]!.GetValue<string>()));
        Assert.Equal("user-a", live["LastModifiedBy"]!.GetValue<string>());
    }

    /// <summary>
    /// Scoped exactly like the monotonic trigger: the audit stamp merging never softens the flap
    /// guard on a real content field carried in the SAME patch.
    /// </summary>
    [Fact]
    public void AuditStampMerge_DoesNotSoftenAConflictingContentScalar()
    {
        var live = Stamped(T2, "user-a");
        live["Content"]!["CompilationStatus"] = JsonValue.Create("Compiling");
        var @base = Stamped(T1, "user-b");
        @base["Content"]!["CompilationStatus"] = JsonValue.Create("Ok");
        var patch = Stamped(T3, "user-b");
        patch["Content"]!["CompilationStatus"] = JsonValue.Create("Pending");

        var refused = MergeCountingRefusals(live, patch, @base);

        Assert.Equal(1, refused);
        Assert.Equal("Compiling", live["Content"]!["CompilationStatus"]!.GetValue<string>());
        Assert.Equal(T3, DateTimeOffset.Parse(live["LastModified"]!.GetValue<string>()));
    }

    // ═════════════════════════════════════════════════════════════════════════════
    // #9600: the writer's base may LACK the stamp or the trigger altogether. The absence marker
    // makes "owner gained the field since" a conflict for ordinary fields — but these two are
    // monotonic and must still merge newest-wins, never refuse, when the base lacked them.
    // ═════════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ForwardAuditStamp_OverABaseThatLackedTheStamp_LandsAndIsNotRefused()
    {
        var live = Stamped(T2, "user-a");
        var writerBase = new JsonObject { ["Content"] = new JsonObject() };
        var patch = Stamped(T3, "user-b");
        patch.Remove("Content");

        var refused = MergeCountingRefusals(live, patch,
            Serialization.MeshNodePatchMerge.ExtractBaseValues(writerBase, patch)!);

        Assert.Equal(0, refused);
        Assert.Equal(T3, DateTimeOffset.Parse(live["LastModified"]!.GetValue<string>()));
        Assert.Equal("user-b", live["LastModifiedBy"]!.GetValue<string>());
    }

    [Fact]
    public void ForwardTrigger_OverABaseThatLackedTheTrigger_LandsNewerTrigger()
    {
        var live = Node(("RequestedReleaseAt", Instant(T2)));
        var writerBase = Node();
        var patch = Node(("RequestedReleaseAt", Instant(T3)));

        var refused = MergeCountingRefusals(live, patch,
            Serialization.MeshNodePatchMerge.ExtractBaseValues(writerBase, patch)!);

        Assert.Equal(0, refused);
        Assert.Equal(T3, ReadTrigger(live));
    }

    [Fact]
    public void ForwardTrigger_OverABaseThatLackedTheWholeContent_LandsNewerTrigger()
    {
        var live = Node(("RequestedReleaseAt", Instant(T2)));
        var writerBase = new JsonObject { ["Name"] = "type" };
        var patch = Node(("RequestedReleaseAt", Instant(T3)));

        var refused = MergeCountingRefusals(live, patch,
            Serialization.MeshNodePatchMerge.ExtractBaseValues(writerBase, patch)!);

        Assert.Equal(0, refused);
        Assert.Equal(T3, ReadTrigger(live));
    }

    [Fact]
    public void AbsentAtBase_OrdinaryContentField_GainedByTheOwner_IsRefused()
    {
        // The #9600 shape through the owner's real seam: the base lacked Body, the owner gained it.
        var live = Node(("Body", "corrected"));
        var writerBase = Node();
        var patch = Node(("Body", "stale"));

        var refused = MergeCountingRefusals(live, patch,
            Serialization.MeshNodePatchMerge.ExtractBaseValues(writerBase, patch)!);

        Assert.Equal(1, refused);
        Assert.Equal("corrected", live["Content"]!["Body"]!.GetValue<string>());
    }

    [Fact]
    public void AbsentAtBase_OwnerUnmovedSinceTheBase_AppliesEvenOverAnExplicitDefault()
    {
        // Same version on both sides: the owner has not changed since the writer read, so a live
        // value the writer's base lacked is representation (an explicit default the writer's
        // serializer omits — an enum's first member), never a gain. Refusing it would loop forever,
        // because every re-run would diff against the same base.
        var live = Node(("Policy", "Continuous"));
        live["Version"] = 7;
        var writerBase = Node();
        writerBase["Version"] = 7;
        var patch = Node(("Policy", "Stable"));

        var refused = MergeCountingRefusals(live, patch,
            Serialization.MeshNodePatchMerge.ExtractBaseValues(writerBase, patch, "Version")!);

        Assert.Equal(0, refused);
        Assert.Equal("Stable", live["Content"]!["Policy"]!.GetValue<string>());
    }

    [Fact]
    public void AbsentAtBase_OwnerMovedSinceTheBase_RefusesTheGainedValue()
    {
        var live = Node(("Policy", "Pinned"));
        live["Version"] = 8;
        var writerBase = Node();
        writerBase["Version"] = 7;
        var patch = Node(("Policy", "Stable"));

        var refused = MergeCountingRefusals(live, patch,
            Serialization.MeshNodePatchMerge.ExtractBaseValues(writerBase, patch, "Version")!);

        Assert.Equal(1, refused);
        Assert.Equal("Pinned", live["Content"]!["Policy"]!.GetValue<string>());
    }
}
