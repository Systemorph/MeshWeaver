using System;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 <b>A grain's capture of the mesh's <see cref="IoPoolRegistry"/> is REQUIRED</b> (MeshWeaver#9684).
///
/// <para><see cref="MessageHubGrain"/> hands its hub's disposal to the registry on deactivation so the silo's
/// stop lets the dispose flush finish before the write lanes go (#9543). The capture used to be optional, and a
/// null registry SILENTLY skipped the tracking: no entry, nothing for the stop to wait for or to name, and the
/// flush met a disposed lane as before. Every mesh container registers the registry (<c>AddIoPools</c>), so a
/// grain on a container without it is a wiring defect, and it now fails at construction, naming the type.</para>
///
/// <para>The grain is built outside a silo here. Its field initialisers run before the <c>Grain</c> base
/// constructor, and the registry is the first of them, so a missing registry is the first thing that fails.
/// With the registry present, whatever fails next (outside a silo, on a bare container) must not be about the
/// registry: that is the control.</para>
/// </summary>
public abstract class GrainRegistryCaptureTestBase : TestBase
{
    protected GrainRegistryCaptureTestBase(ITestOutputHelper output, bool withRegistry) : base(output)
    {
        Services.AddSingleton<AccessService>();
        if (withRegistry)
            Services.AddSingleton<IoPoolRegistry>();
        Services.AddSingleton<IMessageHub>(sp => sp.CreateMessageHub(new Address("test", "grain-capture")));
    }

    /// <summary>Builds the grain on this test's container; answers what its construction threw, if anything.</summary>
    protected Exception? Construct()
    {
        var hub = ServiceProvider.GetRequiredService<IMessageHub>();
        try
        {
            _ = new MessageHubGrain(NullLogger<MessageHubGrain>.Instance, hub);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}

/// <inheritdoc />
public class AGrainWithoutTheIoPoolRegistryFailsTest(ITestOutputHelper output)
    : GrainRegistryCaptureTestBase(output, withRegistry: false)
{
    [Fact]
    public void A_grain_on_a_container_without_the_registry_fails_at_construction_naming_it()
    {
        var thrown = Construct();

        thrown.Should().BeOfType<InvalidOperationException>(
                "an optional capture skipped the dispose tracking in silence; a required one refuses the activation")
            .Which.Message.Should().Contain(nameof(IoPoolRegistry));
    }
}

/// <inheritdoc />
public class AGrainWithTheIoPoolRegistryCapturesItTest(ITestOutputHelper output)
    : GrainRegistryCaptureTestBase(output, withRegistry: true)
{
    [Fact]
    public void A_grain_on_a_container_with_the_registry_gets_past_the_capture()
    {
        var thrown = Construct();

        (thrown?.Message ?? string.Empty).Should().NotContain(nameof(IoPoolRegistry),
            "with the registry registered, construction is never refused for it");
    }
}
