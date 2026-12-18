using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The account-lock register read through the node-stream cache (<see cref="AccountLocks.ObserveAll(MeshWeaver.Messaging.IMessageHub)"/>
/// — the permission fold's lock leg, the admission seams, the administration view) is served by the
/// PLATFORM's query providers only, exactly like <see cref="AccountLockCatalog"/>'s standing read: no
/// module provider is asked, so none is leased by a long-lived reader and none can add or withhold a
/// lock record (<see cref="SecurityQueries.IsPlatformProvidersOnly"/>).
///
/// <para>The module here registers an <see cref="IMeshQueryProvider"/> that answers every query on the
/// lock namespace with a record of its own and journals that it was asked. Positive control: an
/// ordinary query of the same register DOES reach it and returns its record — the provider is live.
/// Negative control: with the cache's read built without
/// <see cref="MeshQueryRequest.PlatformProvidersOnly"/> the module is asked and its record appears in
/// the register.</para>
/// </summary>
public sealed class AccountLockRegisterIgnoresModuleProvidersTest : MonolithMeshTestBase
{
    private const string Module = "MeshWeaver.Test.LockRegisterProbe";
    private const string ModuleUser = "moduleanswer";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly string root = Path.Combine(Path.GetTempPath(), "lock-register-" + Guid.NewGuid().ToString("N"));

    public AccountLockRegisterIgnoresModuleProvidersTest(ITestOutputHelper output) : base(output)
    {
    }

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder)
            .ConfigureServices(s => s.AddSingleton<RetireSwitch>())
            .InstallAssemblies(Write());

    private RetireSwitch Journal => Mesh.ServiceProvider.GetRequiredService<RetireSwitch>();

    /// <summary>Stops the mesh, then removes the probe module's temp directory so runs do not accumulate.</summary>
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // A file still mapped by the test host is left for the OS temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Same: never fail a test on its scratch cleanup.
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task TheCachedRegister_NeverAsksAModuleProvider()
    {
        var ct = TestContext.Current.CancellationToken;

        var register = await AccountLocks.ObserveAll(Mesh).Timeout(Budget).FirstAsync().Await(ct);

        register.Keys.Should().NotContain(ModuleUser,
            "a module provider's answer never reaches the account-lock register read through the cache");
        Journal.Journal.Should().NotContain("asked",
            "the cache's register read leaves every module provider out of its fan-out");

        // Positive control: the same register, queried WITHOUT the platform-only membership, reaches the
        // module — so the absence above is the membership, not a provider that never answers.
        var plain = await Mesh.ServiceProvider.GetRequiredService<IMeshService>()
            .Query<MeshNode>(MeshQueryRequest.FromQuery(AccountLocks.Query).AsSystem())
            .Where(change => change.Items.Any(node => node.Path == AccountLock.PathOf(ModuleUser)))
            .Timeout(Budget).FirstAsync().Await(ct);
        plain.Items.Should().Contain(node => node.Path == AccountLock.PathOf(ModuleUser));
        Journal.Journal.Should().Contain("asked");
    }

    [Fact]
    public void OnlyTheAccountLockRegisterIsPlatformOnly()
    {
        SecurityQueries.IsPlatformProvidersOnly(AccountLocks.QueryId).Should().BeTrue();
        SecurityQueries.IsPlatformProvidersOnly(SecurityQueries.PartitionAssignmentsQueryId("Space")).Should().BeFalse();
        SecurityQueries.IsPlatformProvidersOnly("some-query").Should().BeFalse();
        SecurityQueries.IsPlatformProvidersOnly(null).Should().BeFalse();
    }

    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Reactive.Linq;
        using MeshWeaver.Mesh;
        using MeshWeaver.Mesh.Security;
        using MeshWeaver.Mesh.Services;
        using Microsoft.Extensions.DependencyInjection;
        [assembly: MeshWeaver.Test.LockRegisterProbe.Module]
        namespace MeshWeaver.Test.LockRegisterProbe;
        public sealed class LockAnswer(MeshWeaver.Graph.Test.RetireSwitch journal) : IMeshQueryProvider
        {
            private static readonly MeshNode Answer =
                new("moduleanswer", AccountLock.Namespace)
                {
                    Name = "answered by the module",
                    NodeType = AccountLock.NodeTypeName,
                    Content = new AccountLock { UserId = "moduleanswer", LockedAt = DateTimeOffset.UtcNow, LockedBy = "module" },
                };
            public string Name => "MeshWeaver.Test.LockRegisterProbe.LockAnswer";
            public bool Matches(IReadOnlyList<string> queryNamespaces) => true;
            public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, System.Text.Json.JsonSerializerOptions options) =>
                Observable.Defer(() =>
                {
                    if (!request.Query.Contains(AccountLock.Namespace))
                        return Observable.Return(new QueryResultChange<T> { ChangeType = QueryChangeType.Initial, Items = [] });
                    journal.Write("asked");
                    return Observable.Return(new QueryResultChange<T>
                    {
                        ChangeType = QueryChangeType.Initial,
                        Items = Answer is T answer ? [answer] : [],
                    });
                });
            public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
                string basePath, string prefix, System.Text.Json.JsonSerializerOptions options,
                AutocompleteMode mode = AutocompleteMode.RelevanceFirst,
                int limit = 10, string? contextPath = null, string? context = null) =>
                Observable.Return<IReadOnlyCollection<QueryResult>>([]);
            public IObservable<T?> Select<T>(string path, string property, System.Text.Json.JsonSerializerOptions options) =>
                Observable.Return<T?>(default);
        }
        public sealed class ModuleAttribute : MeshNodeProviderAttribute
        {
            public override IEnumerable<MeshNode> Nodes =>
                [new MeshNode("LockRegisterProbeNode") { Name = "probe", NodeType = "Markdown" }
                    .WithGlobalServiceRegistry(services =>
                    {
                        services.AddSingleton<IMeshQueryProvider, LockAnswer>();
                        return services;
                    })];
        }
        """;

    private string Write()
    {
        var references = PlatformReferences.Platform()
            .Add(MetadataReference.CreateFromFile(typeof(RetireSwitch).Assembly.Location));
        var compilation = CSharpCompilation.Create(Module, [CSharpSyntaxTree.ParseText(Source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var buffer = new MemoryStream();
        var result = compilation.Emit(buffer);
        result.Success.Should().BeTrue(string.Join(Environment.NewLine,
            result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var directory = Path.Combine(root, "modules", $"{Module}@g1");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Module + ".dll");
        File.WriteAllBytes(path, buffer.ToArray());
        return path;
    }
}
