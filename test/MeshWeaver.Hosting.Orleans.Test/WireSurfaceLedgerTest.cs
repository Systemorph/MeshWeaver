using System;
using System.Linq;
using System.Reflection;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using Orleans;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 Everything our own silos send each other by Orleans type: grain methods and serialized types. During
/// a rolling update the previous build receives it too, and it cannot decode what it does not have
/// (#6189, #10454). So an addition is a decision, and this test makes it visible.
///
/// <para><b>When it fails on something you added.</b> Mark the interface with
/// <see cref="PublishesMethodsAttribute"/>, call the method only on a silo that published it (as
/// <c>SiloLocalDeliveryClient.OnIfItHas</c> does), handle the silo that did not, and add the method to
/// <see cref="SentOnlyToASiloThatHasIt"/>. Or ship the receiver alone first, and add it to
/// <see cref="KnownToEveryBuild"/> in the later change that starts to send it. A changed parameter list is
/// a new method. See Doc/Architecture/RollingUpdateBuildTolerance.</para>
/// </summary>
public class WireSurfaceLedgerTest
{
    private static readonly string[] KnownToEveryBuild =
    [
        "IMessageHubGrain.DeliverMessage(MeshWeaver.Messaging.IMessageDelivery)",
        "IPodHubGrain.Attach()",
        "IPodHubGrain.Deliver(MeshWeaver.Messaging.IMessageDelivery)",
        "IPodHubGrain.Detach()",
        "IRoutingGrain.RouteMessage(MeshWeaver.Messaging.IMessageDelivery)",
        "ISiloDrainNoticeGrain.Draining(System.String)",
        "ISiloLocalDeliveryService.DeliverToLocalRoute(MeshWeaver.Messaging.IMessageDelivery)",
        "PodHubNotHereException",
    ];

    private static readonly string[] SentOnlyToASiloThatHasIt =
    [
        "ISiloLocalDeliveryService.HostedAmong(System.String[])",
        "ISiloLocalDeliveryService.ReassertClaims(System.String[])",
    ];

    private static readonly Type[] WireTypes =
        new[] { typeof(IPodHubGrain).Assembly, typeof(OrleansServerRegistryExtensions).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => t.Namespace?.StartsWith("MeshWeaver", StringComparison.Ordinal) == true)
            .ToArray();

    [Fact]
    public void NothingIsAddedToTheWire_WithoutDecidingWhatThePreviousBuildDoesWithIt()
    {
        var methods = WireTypes.Where(t => t.IsInterface && typeof(IAddressable).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods().Select(m => $"{t.Name}.{PublishesMethodsAttribute.SignatureOf(m)}"));
        var types = WireTypes.Where(t => t.IsDefined(typeof(GenerateSerializerAttribute), false)).Select(t => t.Name);

        methods.Concat(types).Order(StringComparer.Ordinal).Should().Equal(
            KnownToEveryBuild.Concat(SentOnlyToASiloThatHasIt).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AMethodSentOnlyToASiloThatHasIt_IsPublished() =>
        SentOnlyToASiloThatHasIt.Select(m => m[..m.IndexOf('.')]).Distinct()
            .Where(name => !WireTypes.Single(t => t.Name == name).IsDefined(typeof(PublishesMethodsAttribute), false))
            .Should().BeEmpty("a silo can only be recognised as having the method when its interface publishes it");
}
