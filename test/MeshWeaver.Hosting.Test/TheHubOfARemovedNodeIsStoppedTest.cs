using System;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The wiring of the step a delete and a move share, on real hubs: the hub at the removed path is stopped,
/// none is built for a cold path, and the hub that runs the removal is left to its caller.
/// </summary>
public class TheHubOfARemovedNodeIsStoppedTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string Path = "removed/node";

    private IMessageHub Activate() => Mesh.GetHostedHub(new Address(Path), c => c, HostedHubCreation.Always)
        ?? throw new InvalidOperationException("no hub");

    [Fact]
    public void TheHubAtThePath_IsStopped()
    {
        var hub = Activate();

        Mesh.RetireHubAt(Path, "DeleteNode", NullLogger.Instance).Should().BeFalse();

        hub.IsShuttingDown.Should().BeTrue();
    }

    [Fact]
    public void TheHubRunningTheRemoval_IsLeftToItsCaller()
    {
        var hub = Activate();

        Mesh.RetireHubAt(Path, "MoveNode", NullLogger.Instance, hub).Should().BeTrue();

        hub.IsShuttingDown.Should().BeFalse();
    }

    [Fact]
    public void AColdPath_GetsNoHub()
    {
        Mesh.RetireHubAt(Path, "DeleteNode", NullLogger.Instance).Should().BeFalse();

        Mesh.GetHostedHub(new Address(Path), HostedHubCreation.Never).Should().BeNull();
    }
}
