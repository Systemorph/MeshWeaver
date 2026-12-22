using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Security;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using MeshWeaver.ServiceProvider;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A System create at <c>User/{id}/…</c> is refused by name when no store holds that partition</b>
/// (MeshWeaver#9123).
///
/// <para>System passes the partition write guard, so such a create went to the store and came back as
/// <c>42P01 relation "user.mesh_nodes" does not exist</c>, logged at Error as an unexpected failure.
/// The guard now asks the writable providers first. It refuses only on a certain "not there", so a
/// store that still has the legacy layout, or cannot tell, is not affected.</para>
/// </summary>
public class ASystemCreateUnderTheRetiredUserPartitionIsRefusedTest
{
    private static readonly AccessContext System = new() { ObjectId = WellKnownUsers.System, Name = "System" };

    [Theory(Timeout = 60_000)]
    // The incident: the only writable store says "no User partition"; the read-only seed has no vote.
    [InlineData("User/system-security/transport-probe", "absent,read-only-unknown", false)]
    [InlineData("user/system-security/_Thread/probe", "absent", false)]
    // A legacy store that still holds the partition keeps its writes.
    [InlineData("User/someone/note", "present", true)]
    // One store cannot tell, so nothing is certain.
    [InlineData("User/someone/note", "absent,unknown", true)]
    [InlineData("User/someone/note", "absent,faulted", true)]
    [InlineData("User/someone/note", "absent,silent", true)]
    // Only the retired partition is judged: System still writes everywhere else, provisioned or not.
    [InlineData("Auth/someone", "absent", true)]
    [InlineData("UserGuide/page", "absent", true)]
    public async Task TheVerdictFollowsTheWritableStores(string path, string stores, bool accepted)
    {
        var verdict = await Judge(path, stores, NodeOperation.Create).Should().Within(TestTimeouts.Quick)
            .Emit("the guard always answers", cancellationToken: TestContext.Current.CancellationToken);

        verdict.IsValid.Should().Be(accepted);
        if (accepted)
            return;
        verdict.Reason.Should().Be(NodeRejectionReason.InvalidPath);
        verdict.ErrorMessage.Should().Contain(path).And.Contain("no 'User' partition");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnUpdateIsNotJudged()
    {
        var verdict = await Judge("User/someone/note", "absent", NodeOperation.Update).Should().Within(TestTimeouts.Quick)
            .Emit("the guard always answers", cancellationToken: TestContext.Current.CancellationToken);
        verdict.IsValid.Should().BeTrue("an update targets a node that is already stored");
    }

    /// <summary>Asks the guard on a real hub whose container holds exactly <paramref name="stores"/>.</summary>
    private static IObservable<NodeValidationResult> Judge(string path, string stores, NodeOperation operation) =>
        Observable.Using(
            () =>
            {
                IServiceCollection services = new ServiceCollection().AddLogging().AddOptions();
                foreach (var store in stores.Split(','))
                    services = services.AddSingleton<IPartitionStorageProvider>(new Store(store));
                return services.CreateMeshWeaverServiceProvider()
                    .CreateMessageHub(new Address("guard", Guid.NewGuid().ToString("N")));
            },
            hub => new PartitionWriteGuardValidator(hub, NullLogger<PartitionWriteGuardValidator>.Instance)
                .Validate(new NodeValidationContext
                {
                    Operation = operation,
                    Node = MeshNode.FromPath(path) with { NodeType = "Markdown" },
                    AccessContext = System,
                }));

    private sealed class Store(string kind) : IPartitionStorageProvider
    {
        public string Name => kind;
        public bool IsReadOnly => kind.StartsWith("read-only", StringComparison.Ordinal);
        public IStorageAdapter Adapter => throw new NotSupportedException("the guard only probes");

        public IObservable<bool?> PartitionExists(string @namespace) => kind switch
        {
            "absent" => Observable.Return<bool?>(false),
            "present" => Observable.Return<bool?>(true),
            "faulted" => throw new InvalidOperationException("the store is unreachable"),
            "silent" => Observable.Empty<bool?>(),
            _ => Observable.Return<bool?>(null),
        };
    }
}
