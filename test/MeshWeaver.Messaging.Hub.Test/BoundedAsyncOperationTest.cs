using System;
using System.Collections.Generic;
using System.Reactive.Disposables;
using System.Threading;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// #9159: <see cref="MessageHubExtensions.BeginBoundedAsyncOperation"/> hands the operation's declared
/// bound to the grain (<see cref="GrainBoundedOperationCallback"/>), found up the parent chain exactly
/// like <see cref="MessageHubExtensions.BeginAsyncOperation"/>; on a grain that registers only the
/// unbounded callback it falls back to that hold; in-process it holds nothing and does not throw.
/// </summary>
public class BoundedAsyncOperationTest(ITestOutputHelper output) : HubTestBase(output)
{
    [Fact]
    public void TheDeclaredBound_ReachesTheGrain_FromAChildHub()
    {
        var bounds = new List<TimeSpan>();
        var released = 0;
        var unbounded = 0;
        var parent = Mesh.GetHostedHub(new Address("boundedgrain", "parent"),
            c => c
                .Set(new GrainLongRunningOperationCallback(() =>
                {
                    Interlocked.Increment(ref unbounded);
                    return Disposable.Empty;
                }))
                .Set(new GrainBoundedOperationCallback(bound =>
                {
                    bounds.Add(bound);
                    return Disposable.Create(() => Interlocked.Increment(ref released));
                })),
            HostedHubCreation.Always)!;
        var child = parent.GetHostedHub(new Address("boundedchild", "1"), x => x, HostedHubCreation.Always)!;

        var hold = child.BeginBoundedAsyncOperation(TimeSpan.FromMinutes(181));
        bounds.Should().Equal([TimeSpan.FromMinutes(181)]);
        unbounded.Should().Be(0, "a bounded operation takes the bounded hold, not the capped one");
        hold.Dispose();
        hold.Dispose();
        released.Should().Be(1);
    }

    [Fact]
    public void AGrainWithoutTheBoundedCallback_FallsBackToTheUnboundedHold()
    {
        var unbounded = 0;
        var hub = Mesh.GetHostedHub(new Address("oldgrain", "1"),
            c => c.Set(new GrainLongRunningOperationCallback(() =>
            {
                Interlocked.Increment(ref unbounded);
                return Disposable.Empty;
            })),
            HostedHubCreation.Always)!;

        using (hub.BeginBoundedAsyncOperation(TimeSpan.FromHours(3)))
            unbounded.Should().Be(1);
    }

    [Fact]
    public void InProcess_HoldsNoGrain_AndDoesNotThrow()
    {
        var hub = Mesh.GetHostedHub(new Address("plainbounded", "1"), x => x, HostedHubCreation.Always)!;
        using var hold = hub.BeginBoundedAsyncOperation(TimeSpan.FromHours(3));
        hold.Should().NotBeNull();
    }
}
