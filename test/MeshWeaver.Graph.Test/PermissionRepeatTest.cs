using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Monolith;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Live queries re-run only when something changed: an input written again unchanged sets nothing off, and
/// what arrives during a first read costs one re-run. The decision itself is unchanged (MeshWeaver#10462).
/// </summary>
public class PermissionRepeatTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Viewer = "viewer1";
    private const int Partitions = 12;
    private readonly RereadingStore store = new(Partitions, grants: 3, nodes: 3, Viewer);
    private readonly HeldPolicyProvider held = new();

    protected override IMeshBootstrap Bootstrap => new StoreBootstrap(store);

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => ConfigureMeshBase(builder)
        .ConfigureServices(s => s.AddSingleton<ReadRecheckCounters>().AddSingleton<IMeshQueryProvider>(held));

    private ReadRecheckCounters Counters => Mesh.ServiceProvider.GetRequiredService<ReadRecheckCounters>();

    [Fact(Timeout = 120000)]
    public async Task AnUnrelatedWrite_AnnouncesNoChange()
    {
        var ct = TestContext.Current.CancellationToken;
        using var open = Mesh.GetEffectivePermissions("p0/n0", Viewer).Subscribe();
        await Settle(ct);
        var (before, dropped) = (Counters.Snapshots, Counters.DroppedRepeats);

        for (var i = 0; i < 5; i++) { store.Announce("p0/n0", null); await Settle(ct); }

        Counters.Snapshots.Should().Be(before, "no input changed");
        Counters.DroppedRepeats.Should().BeGreaterThan(dropped, "the writes did re-read the inputs");
    }

    [Theory(Timeout = 120000)]
    [InlineData("grant removed")]
    [InlineData("role changed")]
    [InlineData("role denied")]
    [InlineData("policy caps read")]
    [InlineData("group membership removed")]
    public async Task AChangedInput_StillReachesTheRead_AndTheListing(string how)
    {
        var ct = TestContext.Current.CancellationToken;
        MeshNode Assignment(string subject, string role, string deny = "false") => new("g0", "p0/_Access")
        {
            NodeType = "AccessAssignment", MainNode = "p0",
            Content = RereadingStore.Json($$"""{"$type":"AccessAssignment","accessObject":"{{subject}}","roles":[{"role":"{{role}}","denied":{{deny}}}]}"""),
        };
        MeshNode Member(string groups) => new("m0", "p0")
        {
            NodeType = "GroupMembership",
            Content = RereadingStore.Json($$"""{"$type":"GroupMembership","member":"{{Viewer}}","groups":[{{groups}}]}"""),
        };
        if (how.StartsWith("group", StringComparison.Ordinal))
        {
            store.Change(Assignment("p0/team", "Viewer"));
            store.Change(Member("""{"group":"p0/team"}"""));
        }

        var reads = Mesh.GetEffectivePermissions("p0/n0", Viewer).Select(p => p.HasFlag(Permission.Read)).Replay(1);
        using var open = reads.Connect();
        await reads.Where(r => r).Take(1).Should().Within(TestTimeouts.Convergence).Emit("the viewer reads before", cancellationToken: ct);
        var listed = Listing().Replay(1);
        using var openListing = listed.Connect();
        await listed.Where(l => l.Contains("p0/n1")).Take(1).Should().Within(TestTimeouts.Convergence).Emit("the row is listed before", cancellationToken: ct);
        for (var i = 0; i < 3; i++) { store.Announce("p0/n0", null); await Settle(ct); }

        switch (how)
        {
            case "grant removed": store.Remove("p0/_Access/g0"); break;
            case "role changed": store.Change(Assignment(Viewer, "NoSuchRole")); break;
            case "role denied": store.Change(Assignment(Viewer, "Viewer", "true")); break;
            case "policy caps read": store.Change(Policy("p0", read: false)); break;
            default: store.Change(Member("")); break;
        }

        await reads.Where(r => !r).Take(1).Should().Within(TestTimeouts.Convergence).Emit($"{how}: the read follows", cancellationToken: ct);
        await listed.Where(l => !l.Contains("p0/n1") && l.Contains("p1/n1")).Take(1).Should().Within(TestTimeouts.Convergence)
            .Emit($"{how}: the row leaves the listing, the others stay", cancellationToken: ct);
    }

    /// <summary>One re-run for everything that arrived during the first read, never one per entry.</summary>
    [Fact(Timeout = 120000)]
    public async Task ABacklog_CostsOneReRun_NotOnePerEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = store.Walks;
        var listed = Listing().Replay(1);
        using var open = listed.Connect();
        await listed.Where(l => l.Count == Partitions).Take(1).Should().Within(TestTimeouts.Convergence).Emit("every partition is listed", cancellationToken: ct);
        await Settle(ct);
        await Settle(ct);

        Output.WriteLine($"walks={store.Walks - before} snapshots={Counters.Snapshots}");
        Counters.Snapshots.Should().BeGreaterThan(Partitions * 2, "each partition's inputs answered");
        (store.Walks - before).Should().BeInRange(2, Partitions, "the first run, then the answers together");
    }

    /// <summary>A listing waits for the first answer of each input.</summary>
    [Theory(Timeout = 120000)]
    [InlineData("denies", false)]
    [InlineData("fails", false)]
    [InlineData("allows", true)]
    public async Task AListing_WaitsForTheFirstAnswerOfAnInput(string answer, bool shown)
    {
        var ct = TestContext.Current.CancellationToken;
        store.Remove("p0/_Policy"); // the held answer is the only one
        held.Hold("p0");
        var everListed = ImmutableHashSet<string>.Empty;
        var listed = Listing().Do(l => ImmutableInterlocked.Update(ref everListed, set => set.Union(l))).Replay(1);
        using var open = listed.Connect();
        await held.Asked.Take(1).Should().Within(TestTimeouts.Convergence).Emit("the listing asks for the partition's policy", cancellationToken: ct);
        await Settle(ct);
        Volatile.Read(ref everListed).Should().NotContain("p0/n1", "the answer is still missing");

        if (answer == "fails") held.Fail(); else held.Answer(Policy("p0", read: answer != "denies"));

        await listed.Should().Within(TestTimeouts.Convergence)
            .Match(l => l.Contains("p1/n1") && l.Contains("p0/n1") == shown, "the other partitions are listed", cancellationToken: ct);
        await Settle(ct);
        Volatile.Read(ref everListed).Contains("p0/n1").Should().Be(shown);
    }

    /// <summary>An input that changes during the first read is in the result.</summary>
    [Fact(Timeout = 120000)]
    public async Task AnInputChangedDuringTheFirstRead_IsInTheResult()
    {
        var ct = TestContext.Current.CancellationToken;
        held.Hold("p1");
        var listed = Listing().Replay(1);
        using var open = listed.Connect();
        await held.Asked.Take(1).Should().Within(TestTimeouts.Convergence).Emit("the listing is opening", cancellationToken: ct);

        store.Remove("p0/_Access/g0");
        held.Answer(Policy("p1", read: true));

        await listed.Where(l => l.Contains("p1/n1")).Take(1).Should().Within(TestTimeouts.Convergence).Emit("the listing opened", cancellationToken: ct);
        await listed.Where(l => !l.Contains("p0/n1")).Take(1).Should().Within(TestTimeouts.Convergence).Emit("the change is in the result", cancellationToken: ct);
        await Settle(ct);
        await listed.Take(1).Should().Within(TestTimeouts.Convergence).Match(l => !l.Contains("p0/n1"), "it stays that way", cancellationToken: ct);
    }

    /// <summary>Every value of a node is compared, except the three every write moves.</summary>
    [Fact]
    public void AFrameIsDropped_OnlyWhenNothingButItsWriteStampsChanged()
    {
        var node = new MeshNode("g", "p/_Access") { NodeType = "AccessAssignment", Content = Grant("Viewer") };
        var state = SyncedQueryFold.Apply(SyncedQueryFold.Seed(false), Frame(QueryChangeType.Initial, node));
        ImmutableHashSet<string> stamps = [nameof(MeshNode.Version), nameof(MeshNode.LastModified), nameof(MeshNode.LastModifiedBy)];
        ImmutableHashSet<string> wiring = [nameof(MeshNode.HubConfiguration), nameof(MeshNode.GlobalServiceConfigurations)];

        SyncedQueryFold.WritesNothingNew(state, Frame(QueryChangeType.Updated, node with { Content = Grant("Viewer") })).Should().BeTrue();
        foreach (var property in typeof(MeshNode).GetProperties().Where(p => p.CanWrite && !wiring.Contains(p.Name)))
        {
            var changed = node with { Content = Grant("Viewer") };
            property.SetValue(changed, Other(property.PropertyType, property.GetValue(node)));
            SyncedQueryFold.WritesNothingNew(state, Frame(QueryChangeType.Updated, changed)).Should().Be(stamps.Contains(property.Name), property.Name);
        }
    }

    /// <summary>An answer, a removal, a frame before the first answer and an unreadable content always pass.</summary>
    [Fact]
    public void AnAnswer_ARemoval_AndAnUnreadableContent_AreNeverDropped()
    {
        var document = JsonDocument.Parse("{}");
        var node = new MeshNode("g", "p/_Access") { NodeType = "AccessAssignment", Content = Grant("Viewer") };
        var seed = SyncedQueryFold.Seed(false);
        var state = SyncedQueryFold.Apply(seed, Frame(QueryChangeType.Initial, node));
        foreach (var type in new[] { QueryChangeType.Initial, QueryChangeType.Reset, QueryChangeType.Removed })
            SyncedQueryFold.WritesNothingNew(state, Frame(type, node)).Should().BeFalse($"{type}");
        SyncedQueryFold.WritesNothingNew(SyncedQueryFold.Apply(seed, Frame(QueryChangeType.Added, node)), Frame(QueryChangeType.Added, node))
            .Should().BeFalse("nothing has answered yet");
        SyncedQueryFold.WritesNothingNew(state, Frame(QueryChangeType.Updated, node, new MeshNode("h", "p/_Access"))).Should().BeFalse("one row is new");
        SyncedQueryFold.WritesNothingNew(state, Frame(QueryChangeType.Updated, node, new MeshNode("", ""))).Should().BeFalse("a row without an address cannot be compared");

        var unreadable = SyncedQueryFold.Apply(seed, Frame(QueryChangeType.Initial, node with { Content = document.RootElement }));
        document.Dispose();
        SyncedQueryFold.WritesNothingNew(unreadable, Frame(QueryChangeType.Updated, node with { Content = Grant("Viewer") with { } })).Should().BeFalse();
        SyncedQueryFold.WritesNothingNew(unreadable, Frame(QueryChangeType.Updated, node with { Content = document.RootElement })).Should().BeFalse();
    }

    /// <summary>The decision must not read what the comparison leaves out. A new read fails here.</summary>
    [Fact]
    public void TheDecision_ReadsNothingTheComparisonLeavesOut()
    {
        var read = NodeValuesReadIn("MeshWeaver.Mesh.Security");
        Output.WriteLine(string.Join(Environment.NewLine, read.Select(r => $"{r.Type}: {r.Property}").Distinct().Order()));

        read.Select(r => r.Property).Should().Contain(nameof(MeshNode.Content), "the scan must see the reads it judges");
        ImmutableHashSet<string> leftOut = [nameof(MeshNode.Version), nameof(MeshNode.LastModified), nameof(MeshNode.LastModifiedBy),
            nameof(MeshNode.HubConfiguration), nameof(MeshNode.GlobalServiceConfigurations)];
        // These two judge ONE node, read from its own stream; they never see a permission query's rows.
        ImmutableHashSet<string> judgeOneNode = [nameof(DeclaredPointRead), nameof(AccessContextScope)];
        read.Where(r => leftOut.Contains(r.Property) && !judgeOneNode.Contains(r.Type)).Select(r => $"{r.Type}: {r.Property}").Distinct().Should().BeEmpty();
    }

    private static List<(string Type, string Property)> NodeValuesReadIn(string ns)
    {
        using var pe = new PEReader(File.OpenRead(typeof(PermissionEvaluator).Assembly.Location));
        var md = pe.GetMetadataReader();
        string? Outer(TypeDefinitionHandle h)
        {
            var type = md.GetTypeDefinition(h);
            while (!type.GetDeclaringType().IsNil) type = md.GetTypeDefinition(type.GetDeclaringType());
            return md.GetString(type.Namespace) == ns ? md.GetString(type.Name) : null;
        }
        var getters = md.MethodDefinitions
            .Where(h => md.GetString(md.GetTypeDefinition(md.GetMethodDefinition(h).GetDeclaringType()).Name) == nameof(MeshNode)
                        && md.GetString(md.GetMethodDefinition(h).Name).StartsWith("get_", StringComparison.Ordinal))
            .ToDictionary(h => MetadataTokens.GetToken(h), h => md.GetString(md.GetMethodDefinition(h).Name)[4..]);
        var found = new List<(string, string)>();
        foreach (var handle in md.MethodDefinitions)
        {
            var method = md.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0 || Outer(method.GetDeclaringType()) is not { } owner) continue;
            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes() ?? [];
            // call (0x28) or callvirt (0x6F) followed by the token of a MeshNode getter.
            for (var i = 0; i + 4 < il.Length; i++)
                if (il[i] is 0x28 or 0x6F && getters.TryGetValue(BitConverter.ToInt32(il, i + 1), out var name))
                    found.Add((owner, name));
        }
        return found;
    }

    private static object Other(Type declared, object? now)
    {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;
        return type switch
        {
            _ when type == typeof(string) => "other",
            _ when type == typeof(bool) => now is not true,
            _ when type == typeof(int) => 77,
            _ when type == typeof(long) => 77L,
            _ when type == typeof(DateTimeOffset) => DateTimeOffset.UnixEpoch.AddDays(3),
            _ when type == typeof(object) => Grant("Editor"),
            _ when type == typeof(IReadOnlyCollection<string>) => new[] { "search" },
            _ when type.IsEnum => Enum.GetValues(type).Cast<object>().First(v => !v.Equals(now)),
            _ => throw new NotSupportedException($"{type}: say here what another value of it is"),
        };
    }

    private static AccessAssignment Grant(string role) => new() { AccessObject = Viewer, Roles = [new RoleAssignment { Role = role }] };

    private static QueryResultChange<MeshNode> Frame(QueryChangeType type, params MeshNode[] items) => new() { ChangeType = type, Items = items };

    private static MeshNode Policy(string partition, bool read) => new("_Policy", partition)
    {
        NodeType = "PartitionAccessPolicy", State = MeshNodeState.Active,
        Content = new PartitionAccessPolicy { Read = read ? null : false },
    };

    /// <summary>The viewer's open listing over every partition, as the set of paths it shows.</summary>
    private IObservable<ImmutableHashSet<string>> Listing()
        => Mesh.ServiceProvider.GetRequiredService<IMeshService>()
            .Query<MeshNode>(MeshQueryRequest.FromQueries(["nodeType:Markdown partitions:all scope:subtree name:*n1*"], Viewer))
            .Scan(ImmutableHashSet<string>.Empty, (all, change) => change.ChangeType == QueryChangeType.Removed
                ? all.Except(change.Items.Select(n => n.Path))
                : all.Union(change.Items.Select(n => n.Path)));

    /// <summary>Quiet: no store read and only stray pool items for two samples in a row.</summary>
    private async Task Settle(CancellationToken ct)
    {
        var quiet = 0;
        while (quiet < 2)
        {
            var (r, w) = (store.Reads, ThreadPool.CompletedWorkItemCount);
            await Task.Delay(75, ct);
            quiet = store.Reads == r && ThreadPool.CompletedWorkItemCount - w < 12 ? quiet + 1 : 0;
        }
    }

    private sealed class StoreBootstrap(IStorageAdapter store) : IMeshBootstrap
    {
        public string Name => "monolith-rereading";
        public MeshBuilder Bootstrap(MeshBuilder builder) => builder.UseMonolithMesh()
            .ConfigureServices(s => s.AddPersistence(store)).RegisterMeshQueryCoreOnMeshHub();
    }

    /// <summary>Withholds the first answer to ONE partition's policy read until the test gives it.</summary>
    private sealed class HeldPolicyProvider : IMeshQueryProvider
    {
        private readonly ReplaySubject<QueryResultChange<MeshNode>> answer = new();
        private readonly ReplaySubject<bool> asked = new();
        private string? partition;

        public string Name => nameof(HeldPolicyProvider);
        public IObservable<bool> Asked => asked;
        public void Hold(string name) => partition = name;
        public void Fail() => answer.OnError(new InvalidOperationException("the policy cannot be read"));
        public void Answer(MeshNode policy) => answer.OnNext(new QueryResultChange<MeshNode>
            { ChangeType = QueryChangeType.Initial, Items = [policy], Timestamp = DateTimeOffset.UtcNow });

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        {
            if (partition is { } p && request.EffectiveQueries.Any(q => q.Contains($"path:{p} ", StringComparison.Ordinal)
                                                                      && q.Contains("id:_Policy", StringComparison.Ordinal)))
            {
                asked.OnNext(true);
                return answer.Select(c => new QueryResultChange<T>
                    { ChangeType = c.ChangeType, Items = c.Items.Cast<T>().ToArray(), Timestamp = c.Timestamp });
            }
            return Observable.Return(new QueryResultChange<T>
                { ChangeType = QueryChangeType.Initial, Items = [], Timestamp = DateTimeOffset.UtcNow });
        }

        public IObservable<IReadOnlyCollection<QueryResult>> Query(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Return((IReadOnlyCollection<QueryResult>)[]);
        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(string basePath, string prefix, JsonSerializerOptions options,
            AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10, string? contextPath = null, string? context = null)
            => Observable.Return((IReadOnlyCollection<QueryResult>)[]);
        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options) => Observable.Return<T?>(default);
    }
}
