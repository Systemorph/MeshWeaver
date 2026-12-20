using System;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Compiler;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A node-native NodeType can refuse a create with its own domain rule</b> (MeshWeaver#9803).
///
/// <para>A NodeType defined as data, its C# compiled live by the mesh, has no DI container of its own: the
/// create chain resolved <see cref="INodeValidator"/>s only from the hub EXECUTING the create, so a rule the
/// package wrote in its <c>Source/</c> could never take part, and a create that broke it was simply stored.
/// A validator in the type's source marked <see cref="NodeTypeValidatorAttribute"/> now joins the create
/// chain for nodes of that type once this process has loaded the type's build.</para>
///
/// <para>Real pieces, nothing mocked: the type is baked by the production compile, and the creates go through
/// <see cref="CreateNodeRequest"/> on the mesh. <b>SHOULD-FAIL-IF</b> the create chain ignores the type's
/// declared validator: the refused create is then stored (Success = true).</para>
/// </summary>
public class ANodeNativeTypesValidatorRefusesACreateTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan PerTypeBudget = TimeSpan.FromMinutes(3);

    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];
    private string TypeId => $"Ledger{suffix}";
    private string TypePath => $"{TestPartition}/{TypeId}";
    private string ContentTypeName => $"LedgerContent{suffix}";

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private string ValidatorSource => $$"""
        using System.Collections.Generic;
        using System.Reactive.Linq;
        using System.Text.Json;
        using MeshWeaver.Mesh;
        using MeshWeaver.Mesh.Security;
        using MeshWeaver.Mesh.Services;

        public record {{ContentTypeName}} { public string? Status { get; init; } }

        [NodeTypeValidator]
        public sealed class {{ContentTypeName}}StatusRule : INodeValidator
        {
            public IReadOnlyCollection<NodeOperation> SupportedOperations { get; } = [NodeOperation.Create];

            public System.IObservable<NodeValidationResult> Validate(NodeValidationContext context)
            {
                // Shape-tolerant: the content may arrive raw (JsonElement) or already typed.
                var e = context.Node.Content as JsonElement?
                        ?? JsonSerializer.SerializeToElement(context.Node.Content, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                var status = e.ValueKind == JsonValueKind.Object
                             && e.TryGetProperty("status", out var s) ? s.GetString() : null;
                return Observable.Return(status == "Invented"
                    ? NodeValidationResult.Invalid("status 'Invented' is not a declared status")
                    : NodeValidationResult.Valid());
            }
        }
        """;

    private async Task Seed(CancellationToken cancellationToken)
    {
        foreach (var node in new[]
                 {
                     new MeshNode(TypeId, TestPartition)
                     {
                         NodeType = MeshNode.NodeTypePath,
                         Name = TypeId,
                         State = MeshNodeState.Active,
                         Content = new NodeTypeDefinition
                         {
                             Configuration = $"config => config.WithContentType<{ContentTypeName}>()",
                         },
                     },
                     new MeshNode("Main", $"{TypePath}/Source")
                     {
                         NodeType = "Code",
                         State = MeshNodeState.Active,
                         Content = new CodeConfiguration { Language = "csharp", Code = ValidatorSource },
                     },
                 })
            await MeshService.CreateNode(node).Take(1)
                .Should().Within(TestTimeouts.Convergence)
                .Emit($"{node.Path} must exist before the bake reads it", cancellationToken);
    }

    private async Task<DynamicTypePreWarmer.DynamicTypes> Enumerate(
        Func<NodeTypeDefinition, bool> state, string because, CancellationToken cancellationToken)
        => await Observable.Interval(200.Milliseconds()).StartWith(0L)
            .SelectMany(_ => MeshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{TypePath}").AsSystem())
                .Take(1))
            .Select(change => DynamicTypePreWarmer.DynamicTypesOf(change.Items, Mesh.JsonSerializerOptions, null))
            .Where(types => types.Definitions.TryGetValue(TypePath, out var d) && d is not null && state(d))
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence).Emit(because, cancellationToken);

    /// <summary>Compiles the type the way the gated sweep does — the production compile, no hub activation.</summary>
    private async Task Bake(CancellationToken cancellationToken)
    {
        var enumerated = await Enumerate(_ => true, "the sweep enumerates the type", cancellationToken);
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var sets = await NodeTypeBatchBake
            .ResolveSources(MeshService, access, enumerated.Definitions, [TypePath], null)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the batched discovery pass must establish the source set", cancellationToken);
        var outcome = await NodeTypeBatchBake
            .BakeOne(Mesh, enumerated.Nodes[TypePath], sets.TryGetValue(TypePath, out var set) ? set : [],
                PerTypeBudget, null)
            .Should().Within(PerTypeBudget + TimeSpan.FromMinutes(1))
            .Emit("BakeOne always reaches exactly one outcome", cancellationToken);
        outcome.Status.Should().Be(PreWarmStatus.Compiled, outcome.Detail ?? "(no detail)");
    }

    private MeshNode Instance(string id, string status) => new(id, TestPartition)
    {
        NodeType = TypePath,
        State = MeshNodeState.Active,
        Content = JsonSerializer.Deserialize<JsonElement>(
            $$"""{"$type":"{{ContentTypeName}}","status":"{{status}}"}"""),
    };

    private Task<IMessageDelivery<CreateNodeResponse>> Create(MeshNode node, CancellationToken cancellationToken)
        => ObserveNodeOperation<CreateNodeResponse>(new CreateNodeRequest(node))
            .Should().Within(TestTimeouts.Convergence).Emit($"the create of {node.Path} is answered", cancellationToken);

    /// <summary>
    /// The create that breaks the type's declared rule is refused, naming the rule; the create that keeps it
    /// is stored (the positive control: the validator is not a blanket refusal).
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task ACreateBreakingTheTypesDeclaredRule_IsRefused_AndOneKeepingItIsStored()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Bake(ct);

        Mesh.ServiceProvider.GetRequiredService<NodeTypeValidatorRegistry>()
            .TryGet(TypePath, out var declared).Should().BeTrue("the bake loaded the type's build in this process");
        declared.Should().ContainSingle("the type's source declares exactly one create validator");

        var kept = await Create(Instance($"Kept{suffix}", "Open"), ct);
        kept.Message.Success.Should().BeTrue(kept.Message.Error ?? "(no error)");

        var broken = await Create(Instance($"Broken{suffix}", "Invented"), ct);
        broken.Message.Success.Should().BeFalse(
            "the type's own [NodeTypeValidator] refuses status 'Invented'; on main the create chain never "
            + "consulted a node-native type's validator and the node was stored");
        broken.Message.RejectionReason.Should().Be(NodeCreationRejectionReason.ValidationFailed);
        broken.Message.Error.Should().Contain("not a declared status");
    }
}
