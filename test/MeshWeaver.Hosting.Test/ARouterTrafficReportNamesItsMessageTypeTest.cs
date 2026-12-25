using System;
using System.Linq;
using System.Text.Json;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// An instance's error digest names the message TYPE and the ROLE of a router-traffic report
/// (MeshWeaver#10150), and nothing else of it. Every report used to share one signature, so a report from
/// an instance nobody can read could not be told from the next one. Posts from the real mesh hub, through
/// the real detector, into the real collector.
/// </summary>
public class ARouterTrafficReportNamesItsMessageTypeTest : MonolithMeshTestBase
{
    private readonly ErrorSignatureCollector collector = new();

    /// <summary>Adds the digest's tap beside the test's own sink.</summary>
    public ARouterTrafficReportNamesItsMessageTypeTest(ITestOutputHelper output) : base(output) =>
        Services.AddLogging(l => l.Services.AddSingleton<ILoggerProvider>(new ErrorSignatureLoggerProvider(collector)));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).ConfigureHub(c => c.WithTypes(typeof(FirstProbe), typeof(SecondProbe)));

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration) =>
        base.ConfigureClient(configuration).WithTypes(typeof(FirstProbe), typeof(SecondProbe))
            .WithHandler<FirstProbe>((_, d) => d.Processed())
            .WithHandler<SecondProbe>((_, d) => d.Processed());

    private ErrorSignature[] Origins() => collector.Pending()
        .Where(s => s.Template.StartsWith("ROUTER_TRAFFIC ORIGIN: ", StringComparison.Ordinal)).ToArray();

    /// <summary>The origin report is made inside <c>Post</c>, so it is recorded when <c>Post</c> returns.</summary>
    [Fact(Timeout = 120_000)]
    public void TwoMessageTypes_AreTwoSignatures_AndNoValueLeaves()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var client = GetClient();
        Mesh.Post(new FirstProbe("payload-QXZW"), o => o.WithTarget(client.Address));
        Mesh.Post(new SecondProbe("payload-QXZW"), o => o.WithTarget(client.Address));

        var first = Origins().Should().ContainSingle(s => s.Template.StartsWith(
            "ROUTER_TRAFFIC ORIGIN: FirstProbe was POSTED with the mesh hub as sender (sender: {Sender}, target: {Target})",
            StringComparison.Ordinal)).Which;
        var second = Origins().Should().ContainSingle(s => s.Template.StartsWith(
            "ROUTER_TRAFFIC ORIGIN: SecondProbe was POSTED with the mesh hub as sender (sender: {Sender}",
            StringComparison.Ordinal)).Which;
        first.Signature.Should().NotBe(second.Signature);
        NothingButNames(client.Address);
    }

    /// <summary>
    /// The logged <c>{MessageType}</c> of a NACK holds two addresses and the failure reason. Only the two type
    /// names leave, and a payload's <c>$type</c> only once the hub's registry knows it.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public void ANack_NamesTheFailedType_NeverItsAddressesOrReason()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var client = GetClient();
        IMessageDelivery Failed(object message) => message is FirstProbe probe
            ? new MessageDelivery<FirstProbe>(Mesh.Address, client.Address, probe, Mesh.JsonSerializerOptions).Package()
            : new MessageDelivery<RawJson>(Mesh.Address, client.Address, (RawJson)message, Mesh.JsonSerializerOptions);

        Mesh.Post(new DeliveryFailure(Failed(new FirstProbe("payload-QXZW")), "reason QXZW"), o => o.WithTarget(client.Address));
        Mesh.Post(new DeliveryFailure(Failed(new RawJson("""{"$type":"GlobexQXZW"}""")), "reason QXZW"), o => o.WithTarget(client.Address));

        var nacks = Origins().Where(s => s.Template.Contains("DeliveryFailure", StringComparison.Ordinal)).ToArray();
        nacks.Should().HaveCount(2);
        nacks.Should().ContainSingle(s => s.Template.StartsWith("ROUTER_TRAFFIC ORIGIN: DeliveryFailure/FirstProbe was", StringComparison.Ordinal));
        nacks.Should().ContainSingle(s => s.Template.StartsWith("ROUTER_TRAFFIC ORIGIN: DeliveryFailure was", StringComparison.Ordinal),
            "a $type no registry knows is a value, not a type name");
        NothingButNames(client.Address);
    }

    /// <summary>Only a known role and plain identifiers are read back; the same type in two roles is two names.</summary>
    [Fact]
    public void TheEventName_CarriesOnlyARoleAndTypeNames()
    {
        RouterTrafficReport.Read(RouterTrafficReport.EventNameOf("sender AND target", typeof(DeliveryFailure), typeof(FirstProbe)))
            .Should().Be(("sender AND target", "DeliveryFailure/FirstProbe"));
        RouterTrafficReport.Read(RouterTrafficReport.EventNameOf("target", typeof(System.Collections.Generic.List<int>)))
            .Should().Be(("target", "List"));
        RouterTrafficReport.EventNameOf("sender", null).Should().BeNull();
        RouterTrafficReport.EventNameOf("mesh/6CuC", typeof(FirstProbe)).Should().BeNull();
        foreach (var value in new[]
                 {
                     "sender", "sender:", "admin:FirstProbe", "sender:mesh/a/b", "sender:a@example.com", "sender:two words",
                     "sender:6CuC", "sender:A:B", "sender:A/", "sender:{Sender}", "sender:" + new string('a', 121),
                 })
            RouterTrafficReport.Read(RouterTrafficReport.EventNamePrefix + value).Should().BeNull(value);
        RouterTrafficReport.Read("sender:FirstProbe").Should().BeNull();
        RouterTrafficReport.Read(null).Should().BeNull();
    }

    /// <summary>Names replace placeholders only on a record the detector marked: every other template keeps
    /// the signature it always had, even one that uses the same placeholder.</summary>
    [Fact]
    public void AnUnmarkedRecord_KeepsItsTemplate()
    {
        var logger = new ErrorSignatureLoggerProvider(collector).CreateLogger("Sample");
        logger.LogError("Handling {MessageType} failed as {Role}", "globex/a", "QXZW");
        var one = collector.Pending().Should().ContainSingle(s => s.Category == "Sample").Which;
        one.Template.Should().Be("Handling {MessageType} failed as {Role}");
        one.Signature.Should().Be(ErrorSignatureCollector.ComputeSignature("Sample", 0, one.Template, null, null));
    }

    private void NothingButNames(Address client)
    {
        foreach (var signature in collector.Pending().Where(s => s.Template.StartsWith("ROUTER_TRAFFIC", StringComparison.Ordinal)))
        {
            var wire = JsonSerializer.Serialize(signature.Bounded(), ErrorDigestPayloads.Json);
            Output.WriteLine(wire);
            wire.Should().NotContain("QXZW").And.NotContain(client.ToString()).And.NotContain(Mesh.Address.ToString())
                .And.NotContain(client.Id).And.NotContain(Mesh.Address.Id);
        }
    }

    /// <summary>A message the router posts.</summary>
    public sealed record FirstProbe(string Value);

    /// <summary>Another.</summary>
    public sealed record SecondProbe(string Value);
}
