using System.Collections.Immutable;
using System.Text.Json;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// 🚨 A bare <see cref="object"/> instance serializes as <c>{}</c> — it is not a cycle (#8746).
///
/// <para><c>SynchronizationStream</c> stamps each write it posts to itself with an own-write token,
/// a plain <c>new object()</c>, in the delivery's <c>Properties</c>. When the stream's hub is
/// already in <c>DisposeHostedHubs</c> the router hands that delivery to Orleans, whose deep copy
/// serializes the envelope. <see cref="MeshWeaver.Messaging.Serialization.ObjectPolymorphicConverter"/>
/// then serialized the token AS its runtime type, <see cref="object"/>, whose converter is the same
/// converter, so it re-entered itself with the same value until the depth guard threw
/// "Serialization depth 65 exceeds MaxDepth 64 while serializing 'System.Object' — the object graph
/// is self-referencing" (the public instance, 2026-11-11 and twice on 2026-12-02). No graph was
/// self-referencing; the converter was.</para>
/// </summary>
public class ABareObjectSerializesAsAnEmptyObjectTest(ITestOutputHelper output) : HubTestBase(output)
{
    /// <summary>The value on its own, typed as <see cref="object"/>, is written as an empty object.</summary>
    [Fact]
    public void ABareObject_IsWrittenAsAnEmptyObject()
    {
        var options = GetHost().JsonSerializerOptions;

        var json = JsonSerializer.Serialize<object>(new object(), options);

        json.Should().Be("{}", "a System.Object has no members to write");
    }

    /// <summary>The production shape: a delivery whose Properties carry a bare object, serialized as
    /// <see cref="IMessageDelivery"/> the way the Orleans deep copy does, then read back.</summary>
    [Fact]
    public void ADeliveryCarryingABareObjectProperty_CrossesTheWire()
    {
        var options = GetHost().JsonSerializerOptions;
        IMessageDelivery delivery = new MessageDelivery<RawJson>
        {
            Message = new RawJson("{}"),
            Sender = new Address("sync/sender"),
            Target = new Address("sync/sender"),
            Properties = ImmutableDictionary<string, object>.Empty
                .Add("SynchronizationStream.OwnWrite", new object()),
        };

        var json = JsonSerializer.Serialize(delivery, options);
        Output.WriteLine(json);
        var round = JsonSerializer.Deserialize<IMessageDelivery>(json, options)!;

        round.Target.Should().Be(delivery.Target);
        round.Properties.ContainsKey("SynchronizationStream.OwnWrite").Should().BeTrue(
            "the property crosses as an empty object; only its in-process identity is lost, which is "
            + "what makes the own-write proof unforgeable from another process");
    }

    /// <summary>A bare object nested under a typed value is written as <c>{}</c> in place, and its
    /// siblings are unaffected.</summary>
    [Fact]
    public void ABareObjectInsideACollection_IsWrittenInPlace()
    {
        var options = GetHost().JsonSerializerOptions;
        var bag = ImmutableDictionary<string, object>.Empty
            .Add("token", new object())
            .Add("name", "kept");

        var json = JsonSerializer.Serialize(bag, options);
        Output.WriteLine(json);
        using var doc = JsonDocument.Parse(json);

        doc.RootElement.GetProperty("token").ValueKind.Should().Be(JsonValueKind.Object);
        doc.RootElement.GetProperty("token").EnumerateObject().Should().BeEmpty();
        doc.RootElement.GetProperty("name").GetString().Should().Be("kept");
    }
}
