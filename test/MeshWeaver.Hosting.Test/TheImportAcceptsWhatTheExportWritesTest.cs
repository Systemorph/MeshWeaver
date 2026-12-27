using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Deployment;
using MeshWeaver.Domain;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A repository import may be as strict as it likes, as long as it accepts what the export writes.</b>
///
/// <para>A strict import rule once shipped one build before its tolerance for the platform's own
/// <c>$type</c> marker: every record with a nested sealed object was refused, and a control plane went on
/// reading old records (#10197). The tests that came with the tolerance pin two hand-written files. This one
/// asks the question a NEW rule has to answer: it takes every content type the mesh registers, fills every
/// member the serializer knows, writes the node with the export's own code and reads it back with the
/// import's own code. A rule that refuses any of it is red here, in the pull request that adds the rule.</para>
///
/// <para>Each type is written in the forms a stored node reaches the export in: typed; as raw JSON with a
/// <c>$type</c> on every object (content the exporting hub does not hold as its type is written as it
/// stands — this is the form that was refused), once as the platform wrote it and once as a client
/// authored it; and with its members in the order the database returns them, where <c>$type</c> is not
/// first.</para>
/// </summary>
public class TheImportAcceptsWhatTheExportWritesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Space = "RoundTrip";
    private const string Marker = "$type";

    private readonly List<string> otherFiles = [];
    private readonly SortedSet<string> unwritten = new(StringComparer.Ordinal);
    private int jsonFiles;

    /// <summary>Every position a nested object can take, each with a sealed and an open record.</summary>
    private sealed record EveryPosition(
        SealedPart Sealed, OpenPart Open, ValuePart Value, object Anything,
        ImmutableList<SealedPart> SealedItems, OpenPart[] OpenItems,
        ImmutableDictionary<string, SealedPart> SealedEntries, ImmutableDictionary<string, object> AnyEntries)
    {
        /// <summary>A computed getter is written by the export and has no setter on the way back.</summary>
        public string Computed => Sealed.Name + "!";
    }

    private sealed record SealedPart(string Name, SealedLeaf Leaf);
    private sealed record SealedLeaf(int Count);
    private record OpenPart(string Name, SealedLeaf Leaf);
    private readonly record struct ValuePart(string Name);

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddGitHubSyncTypes()
        .WithMeshType<DeploymentContent>()
        .WithMeshType<EveryPosition>()
        .WithMeshType<SealedPart>()
        .ConfigureServices(services => services.AddGitHubSyncServices());

    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();
    private JsonSerializerOptions Options => Mesh.JsonSerializerOptions;

    [Fact(Timeout = 120_000)]
    public async Task EveryRegisteredContentType_InEveryStoredForm_IsAccepted()
    {
        var ct = TestContext.Current.CancellationToken;
        var refused = new List<string>();
        var unsampled = new List<string>();
        var types = ContentTypes();
        foreach (var type in types)
        {
            object typed;
            JsonNode? sample;
            try
            {
                sample = Sample(type, []);
                typed = Set(sample.Deserialize(type, Options), "the typed sample");
            }
            catch (Exception ex)
            {
                unsampled.Add($"{type.FullName}: {ex.GetBaseException().Message}");
                continue;
            }
            var typedJson = JsonSerializer.SerializeToNode(typed, typeof(object), Options);
            var marked = Set(Marked(typedJson, type), "the marked form");
            foreach (var (form, content) in new (string, object)[]
                     {
                         ("typed", typed),
                         ("raw", marked.Deserialize<JsonElement>()),
                         ("raw, as authored", Set(Marked(sample, type), "the authored form").Deserialize<JsonElement>()),
                         ("raw, database order", Set(DatabaseOrder(marked), "the database form").Deserialize<JsonElement>()),
                     })
            {
                if (await RoundTrip(content, ct) is { } problem)
                    refused.Add($"{type.Name} ({form}): {problem}");
            }
        }

        Output.WriteLine($"{types.Length} types, {jsonFiles} JSON files, {otherFiles.Count} others, {refused.Count} refused, {unsampled.Count} not sampled");
        foreach (var line in unwritten) Output.WriteLine("NOT WRITTEN " + line);
        foreach (var line in unsampled) Output.WriteLine("NOT SAMPLED " + line);
        foreach (var line in refused) Output.WriteLine("REFUSED " + line);
        refused.Should().BeEmpty("the import must accept every file the export writes");
        unsampled.Should().BeEmpty("a type nobody could write is a type nobody checked");
        unwritten.Should().BeEmpty("a member left out of the sample is a member nobody checked");
        // The strict rule reads JSON. A page (.md) never meets it, so the samples must not turn into pages.
        otherFiles.Count.Should().BeLessThan(jsonFiles / 20, "only page content is written in another format: "
            + string.Join(", ", otherFiles.Distinct()));
    }

    /// <summary>The node around the content: every member a node file can carry, set.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ANodeWithEveryMemberSet_IsAccepted()
    {
        var sample = Set(Sample(typeof(MeshNode), []), "the node").AsObject();
        Output.WriteLine($"{sample.Count} members: {string.Join(", ", sample.Select(m => m.Key))}");
        sample.Count.Should().BeGreaterThan(20, "the sample must hold the node's members, or this checks nothing");
        var node = Set(sample.Deserialize<MeshNode>(Options), "the node") with { Id = "node", Namespace = Space };

        (await RoundTrip(node, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    /// <summary>The control on the generator: the raw form really carries a marker at every position,
    /// sealed objects included. Without them the round trip above would pass under the rule that refused.</summary>
    [Fact]
    public void TheRawForm_CarriesAMarkerAtEveryPosition()
    {
        var sample = Sample(typeof(EveryPosition), []);
        var authored = Marked(sample, typeof(EveryPosition));
        var typed = Set(sample.Deserialize<EveryPosition>(Options), "the sample");
        var raw = Marked(JsonSerializer.SerializeToNode<object>(typed, Options), typeof(EveryPosition));
        Output.WriteLine(raw?.ToJsonString() ?? "null");

        foreach (var (position, type) in new[]
                 {
                     (raw?["sealed"], nameof(SealedPart)), (raw?["sealed"]?["leaf"], nameof(SealedLeaf)),
                     (raw?["open"], nameof(OpenPart)), (raw?["open"]?["leaf"], nameof(SealedLeaf)),
                     (raw?["anything"], nameof(SealedPart)),
                     (raw?["sealedItems"]?[0], nameof(SealedPart)), (raw?["openItems"]?[0], nameof(OpenPart)),
                     (raw?["sealedEntries"]?["key"], nameof(SealedPart)), (authored?["anyEntries"]?["key"], nameof(SealedPart)),
                 })
            (position?[Marker]?.ToString()).Should().Be(type);
    }

    private static T Set<T>(T? value, string what) where T : class =>
        value ?? throw new InvalidOperationException($"{what} is null");

    private Task<string?> RoundTrip(object content, CancellationToken ct) => RoundTrip(
        new MeshNode("node", Space) { Name = "Node", NodeType = "RoundTrip/Record", Content = content }, ct);

    private async Task<string?> RoundTrip(MeshNode node, CancellationToken ct)
    {
        var file = await Sync.SerializeOne(node, Space, [node.Path]).FirstAsync().Await(ct);
        if (file is null) return "the export wrote no file";
        if (file.Path.EndsWith(".json", StringComparison.Ordinal)) jsonFiles++;
        else otherFiles.Add($"{node.Content?.GetType().Name}: {file.Path}");
        var read = await Sync.ParseFile(file, Space).FirstAsync().Await(ct);
        if (read.Problem is not null) return read.Problem;
        if (read.Node is null) return "no node was read";
        // A reader that cannot bind a value may keep the raw JSON instead of refusing it; that is no acceptance.
        return read.Node.Content is JsonElement ? $"the content of {file.Path} came back untyped" : null;
    }

    private Type[] ContentTypes() => Mesh.TypeRegistry.Types.Select(t => t.Value.Type).Distinct()
        .Where(t => t.Namespace?.StartsWith("MeshWeaver", StringComparison.Ordinal) == true
                    && !t.IsAbstract && !t.ContainsGenericParameters && !t.IsEnum
                    && Options.GetTypeInfo(t).Kind == JsonTypeInfoKind.Object)
        .OrderBy(t => t.FullName, StringComparer.Ordinal).ToArray();

    /// <summary>A JSON value with every member of <paramref name="type"/> the serializer can read set.</summary>
    private JsonNode? Sample(Type type, ImmutableList<Type> within)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(object))
            return Tagged(typeof(SealedPart), Sample(typeof(SealedPart), within.Add(type)));
        if (type == typeof(JsonElement) || typeof(JsonNode).IsAssignableFrom(type))
            return new JsonObject { ["any"] = "value" };
        if (type.IsEnum)
            return JsonSerializer.SerializeToNode(Enum.GetValues(type).Cast<object>().Last(), type, Options);
        // A type inside itself: the outer one already carries its members, so nothing goes unchecked.
        if (within.Contains(type)) return null;
        var inner = within.Add(type);
        if (EntryOf(type) is { } entryType)
            return Sample(entryType, inner) is { } entry
                ? new JsonObject { [KeyOf(Options.GetTypeInfo(type).KeyType ?? typeof(string))] = entry } : new JsonObject();
        if (ItemOf(type) is { } itemType)
            return Sample(itemType, inner) is { } item ? new JsonArray(item) : new JsonArray();
        var info = Options.GetTypeInfo(type);
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object when type.IsAbstract || type.IsInterface:
                var concrete = info.PolymorphismOptions?.DerivedTypes.Select(d => d.DerivedType)
                    .Where(d => !inner.Contains(d)).OrderBy(d => d.FullName, StringComparer.Ordinal).FirstOrDefault();
                if (concrete is null) unwritten.Add($"{within.LastOrDefault()?.Name} -> {type.Name}: no concrete type");
                return concrete is null ? null : Tagged(concrete, Sample(concrete, inner));
            case JsonTypeInfoKind.Object:
                var sample = new JsonObject();
                foreach (var member in info.Properties)
                    if ((member.Set is not null || member.AssociatedParameter is not null) && !member.IsExtensionData
                        && !typeof(Delegate).IsAssignableFrom(member.PropertyType) // no serializer writes one
                        && Sample(member.PropertyType, inner) is { } value)
                        sample[member.Name] = value;
                return sample;
            default:
                return Scalar(type);
        }
    }

    // The hub's own converters read some collections, and those report no element type of their own.
    private Type? EntryOf(Type type)
    {
        var info = Options.GetTypeInfo(type);
        if (info.Kind == JsonTypeInfoKind.Dictionary) return info.ElementType;
        return info.Kind == JsonTypeInfoKind.None && Enumerated(type) is { IsGenericType: true } pair
               && pair.GetGenericTypeDefinition() == typeof(KeyValuePair<,>) && Reads("{}", type)
            ? pair.GetGenericArguments()[1] : null;
    }

    private Type? ItemOf(Type type)
    {
        var info = Options.GetTypeInfo(type);
        if (info.Kind == JsonTypeInfoKind.Enumerable) return info.ElementType;
        return info.Kind == JsonTypeInfoKind.None && EntryOf(type) is null && Reads("[]", type) ? Enumerated(type) : null;
    }

    private static Type? Enumerated(Type type) => type == typeof(string) ? null : type.GetInterfaces().Prepend(type)
        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];

    private bool Reads(string json, Type type)
    {
        try
        {
            return JsonSerializer.Deserialize(json, type, Options) is not null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private string KeyOf(Type type) => type == typeof(string) ? "key" : Set(Scalar(type), "the key").ToString();

    private JsonNode? Scalar(Type type)
    {
        var json = new[]
        {
            "\"sample\"", "7", "true", "\"2026-01-02T03:04:05Z\"", "\"2026-01-02\"", "\"03:04:05\"",
            "\"0b7f4a52-7a5c-4b8e-9a55-0d4f1c1c2f10\"", "\"3.1\"", "\"AQI=\"", "\"a\"", "{}",
        }.FirstOrDefault(candidate => Reads(candidate, type));
        return json is not null ? JsonNode.Parse(json)
            : throw new NotSupportedException($"no sample value for {type.FullName}");
    }

    private JsonNode? Tagged(Type type, JsonNode? value)
    {
        if (value is not JsonObject members) return value;
        var tagged = new JsonObject { [Marker] = Mesh.TypeRegistry.GetOrAddType(type) };
        foreach (var (name, member) in members.Where(m => m.Key != Marker).ToArray())
            tagged[name] = member?.DeepClone();
        return tagged;
    }

    /// <summary>The same value with a marker on every typed object, sealed ones included.</summary>
    private JsonNode? Marked(JsonNode? value, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (value is JsonObject own && own[Marker] is JsonValue marker
            && Mesh.TypeRegistry.GetType(marker.ToString()) is { } actual && type.IsAssignableFrom(actual))
            type = actual;
        if (type == typeof(object) || value is null) return value?.DeepClone();
        var info = Options.GetTypeInfo(type);
        switch (value)
        {
            case JsonArray items when ItemOf(type) is { } itemType:
                return new JsonArray(items.Select(i => Marked(i, itemType)).ToArray());
            case JsonObject entries when EntryOf(type) is { } entryType:
                return new JsonObject(entries.Select(e => KeyValuePair.Create(e.Key, Marked(e.Value, entryType))));
            case JsonObject members when info.Kind == JsonTypeInfoKind.Object:
                var types = info.Properties.ToDictionary(p => p.Name, p => p.PropertyType);
                var marked = new JsonObject(members.Select(m => KeyValuePair.Create(m.Key,
                    types.TryGetValue(m.Key, out var member) ? Marked(m.Value, member) : m.Value?.DeepClone())));
                return type.IsValueType ? marked : Tagged(type, marked); // nothing writes a marker on a struct
            default:
                return value.DeepClone();
        }
    }

    /// <summary>jsonb keeps an object's keys by length, then by bytes.</summary>
    private static JsonNode? DatabaseOrder(JsonNode? value) => value switch
    {
        JsonObject members => new JsonObject(members.OrderBy(m => m.Key.Length).ThenBy(m => m.Key, StringComparer.Ordinal)
            .Select(m => KeyValuePair.Create(m.Key, DatabaseOrder(m.Value)))),
        JsonArray items => new JsonArray(items.Select(DatabaseOrder).ToArray()),
        _ => value?.DeepClone(),
    };
}
