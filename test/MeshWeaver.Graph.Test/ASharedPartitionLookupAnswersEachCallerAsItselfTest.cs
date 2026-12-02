using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 A SHARED, replayed lookup answers each caller as ITSELF.
///
/// <para><see cref="PartitionRegistry.GetPartition"/> is one <c>Replay(1).RefCount()</c> query per
/// namespace, shared by every caller. Two callers in flight at once are both answered by ONE
/// emission on ONE thread. The continuation each caller hangs on it (a script dispatch creates its
/// Activity and posts its <c>SubmitCodeRequest</c> there) must run under that caller's identity,
/// not under the identity of whichever flow produced the emission.</para>
///
/// <para>Deterministic: both callers subscribe before the shared query answers, and the answer is
/// emitted from a flow running as carol. Each subscriber records the ambient identity its own
/// callback sees.</para>
/// </summary>
public class ASharedPartitionLookupAnswersEachCallerAsItselfTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private static readonly AccessContext Carol = new() { ObjectId = "carol", Name = "Carol" };
    private static readonly AccessContext Bob = new() { ObjectId = "bob", Name = "Bob" };

    [Fact]
    public void Two_concurrent_callers_each_continue_as_themselves()
    {
        var upstream = new Subject<QueryResultChange<MeshNode>>();
        var registry = new PartitionRegistry(Mesh) { OpenQueryOverride = () => upstream };
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var seen = new ConcurrentDictionary<string, string?>();

        IDisposable SubscribeAs(AccessContext who)
        {
            using (access.SwitchAccessContext(who))
                return registry.GetPartition("Acme")
                    .Subscribe(_ => seen[who.ObjectId] = access.Context?.ObjectId);
        }

        using var carol = SubscribeAs(Carol);
        using var bob = SubscribeAs(Bob);

        // The shared query answers once, on a flow running as carol.
        using (access.SwitchAccessContext(Carol))
            upstream.OnNext(new QueryResultChange<MeshNode>
            {
                ChangeType = QueryChangeType.Initial,
                Items = [new MeshNode("Acme", "Admin/Partition") { Content = new PartitionDefinition { Namespace = "Acme" } }]
            });

        seen.Should().ContainKey("bob");
        seen["bob"].Should().Be("bob",
            because: "bob's continuation of the shared emission must run as bob. Running as carol " +
                     "(the emitting flow) would make every write or post in it act with carol's rights");
        seen["carol"].Should().Be("carol");
    }

    /// <summary>A caller with NO identity is answered with none, never the emitter's.</summary>
    [Fact]
    public void A_caller_without_identity_does_not_borrow_the_emitters()
    {
        var upstream = new Subject<QueryResultChange<MeshNode>>();
        var registry = new PartitionRegistry(Mesh) { OpenQueryOverride = () => upstream };
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        string? seen = "unset";

        IDisposable subscription;
        using (access.SwitchAccessContext(null))
            subscription = registry.GetPartition("Acme").Subscribe(_ => seen = access.Context?.ObjectId);
        using (subscription)
        using (access.SwitchAccessContext(Carol))
            upstream.OnNext(new QueryResultChange<MeshNode> { ChangeType = QueryChangeType.Initial, Items = [] });

        seen.Should().BeNull(because: "fail closed: a caller with no identity must not continue as carol");
    }
}
