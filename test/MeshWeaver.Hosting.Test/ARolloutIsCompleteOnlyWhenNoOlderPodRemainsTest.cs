using System;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.SelfUpdate;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <see cref="RolloutStatusReading.Complete"/> is the Prometheus-independent witness a self-roll's
/// verification reads off the Kubernetes API: complete by the rule <c>kubectl rollout status</c> applies —
/// the controller observed the current generation, every desired replica is updated, ready and available,
/// and no pod of an older ReplicaSet remains.
/// </summary>
public class ARolloutIsCompleteOnlyWhenNoOlderPodRemainsTest
{
    private static RolloutStatusReading Reading(
        long? generation = 2133, long? observed = 2133, int? desired = 3, int? replicas = 3, int? updated = 3,
        int? ready = 3, int? available = 3) =>
        new("control", "memex-portal-deployment", generation, observed, desired, replicas, updated, ready, available,
            "registry.example/memex-control:4.0.16402", DateTimeOffset.UnixEpoch);

    [Fact]
    public void EveryReplicaUpdatedReadyAndAvailable_AtTheObservedGeneration_IsComplete() =>
        Reading().Complete.Should().BeTrue();

    [Fact]
    public void AnOlderPodStillOwned_IsNotComplete() =>
        Reading(replicas: 4).Complete.Should().BeFalse("a pod of the previous ReplicaSet is still a member");

    [Fact]
    public void AGenerationTheControllerHasNotObserved_IsNotComplete() =>
        Reading(observed: 2132).Complete.Should().BeFalse("the counts describe the previous generation");

    [Fact]
    public void ANewPodNotReadyOrNotAvailable_IsNotComplete()
    {
        Reading(ready: 2).Complete.Should().BeFalse();
        Reading(available: 2).Complete.Should().BeFalse();
        Reading(updated: 2, replicas: 2).Complete.Should().BeFalse("only two of three desired replicas exist");
    }

    [Fact]
    public void AnOmittedGeneration_IsNeverComplete()
    {
        Reading(generation: null).Complete.Should().BeFalse();
        Reading(observed: null).Complete.Should().BeFalse();
    }

    [Fact]
    public void ADeploymentScaledToZero_DeliveredNothing_AndIsNeverComplete() =>
        Reading(desired: 0, replicas: 0, updated: 0, ready: 0, available: 0).Complete
            .Should().BeFalse("zero pods serve no image, so the reading witnesses no delivered roll");

    [Fact]
    public void AnOmittedDesiredCount_IsKubernetesDefaultOfOne() =>
        Reading(desired: null, replicas: 1, updated: 1, ready: 1, available: 1).Complete.Should().BeTrue();

    [Fact]
    public void OmittedCountsReadAsZero_AsKubernetesMeansThem() =>
        Reading(ready: null).Complete.Should().BeFalse("Kubernetes omits a zero readyReplicas");
}
