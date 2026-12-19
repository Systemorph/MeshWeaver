using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// <see cref="ContentMemberCoverage.Undeclared"/> answers "which members would this type drop".
/// Review of MeshWeaver#9632: a type whose JSON shape is NOT an object — serialised by its own
/// <c>[JsonConverter]</c>, or a dictionary — has no member contract, and must not read as dropping
/// every member (its content would then be kept as raw JSON on every write and read, forever).
/// </summary>
public class ContentMemberCoverageTest
{
    private static readonly JsonElement Content =
        JsonSerializer.Deserialize<JsonElement>("""{"$type":"X","name":"n","extra":1}""");

    /// <summary>A record that owns its own JSON shape.</summary>
    [JsonConverter(typeof(SelfConverter))]
    public sealed record SelfSerialised(string Name);

    /// <summary>Writes and reads <see cref="SelfSerialised"/> its own way.</summary>
    public sealed class SelfConverter : JsonConverter<SelfSerialised>
    {
        /// <inheritdoc />
        public override SelfSerialised Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return new SelfSerialised(doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");
        }

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, SelfSerialised value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("name", value.Name);
            writer.WriteEndObject();
        }
    }

    /// <summary>An ordinary object-shaped record that lacks <c>extra</c>.</summary>
    public sealed record Plain(string? Name);

    /// <summary><b>SHOULD-FAIL-IF</b> a non-object contract is read as "declares nothing".</summary>
    [Fact(Timeout = 60_000)]
    public void ATypeWithItsOwnConverter_DropsNothing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        ContentMemberCoverage.Undeclared(Content, typeof(SelfSerialised), JsonSerializerOptions.Web)
            .Should().BeEmpty("the type serialises through its own converter; no member contract can say it drops one");
    }

    /// <summary><b>SHOULD-FAIL-IF</b> a dictionary contract is read as "declares nothing".</summary>
    [Fact(Timeout = 60_000)]
    public void ADictionaryType_DropsNothing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        ContentMemberCoverage.Undeclared(Content, typeof(Dictionary<string, object>), JsonSerializerOptions.Web)
            .Should().BeEmpty("a dictionary carries every member");
    }

    /// <summary>The positive control: an object-shaped type that lacks a member names exactly it.</summary>
    [Fact(Timeout = 60_000)]
    public void AnObjectTypeThatLacksAMember_NamesIt()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        ContentMemberCoverage.Undeclared(Content, typeof(Plain), JsonSerializerOptions.Web)
            .Should().Equal("extra");
    }
}
