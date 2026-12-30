using System.Linq;
using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// Regression for the "Settings in AgenticPension throws 'Q' is an invalid start of a value" crash.
///
/// <para>A node-bound DataContext (<c>/$meshNode/{base64url(path)}/{c|n}</c>) must resolve its field
/// against the <see cref="MeshNode"/>, NOT the layout-area <c>/data</c> store. The Monaco editor views
/// used to read their <c>Value</c> through <c>Stream.DataBind</c>, which feeds the Base64Url path
/// segment (for <c>AgenticPension</c>: <c>QWdlbnRpY1BlbnNpb24</c>) to
/// <c>JsonSerializer.Deserialize&lt;string&gt;</c> in <c>LayoutExtensions.GetStream&lt;T&gt;</c> — a bare
/// Base64Url token is not a JSON-quoted string, so it threw and tore down the Blazor circuit. The fix
/// routes node-bound values through <see cref="MeshNodeBindingExtensions"/> (a control-level static
/// extension next to <c>GetMeshNodeStream</c>), reading the field straight off the node.</para>
///
/// <para>These are pure unit tests of that static extension — no Blazor render host, no live mesh.</para>
/// </summary>
public class MeshNodeBindingExtensionsTest
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public void AgenticPension_NodeBoundContext_IsTheQCrashTrigger()
    {
        // This is exactly the DataContext the Settings → Display Description editor binds with.
        var ctx = LayoutAreaReference.GetMeshNodeDataContext("AgenticPension", bindContent: false);
        ctx.Should().Contain("QWdlbnRpY1BlbnNpb24",
            "the node-bound DataContext embeds the Base64Url of the node path");

        // The bare Base64Url segment the OLD layout read path handed to JsonSerializer is NOT valid
        // JSON — this is the 'Q' crash that killed the circuit.
        const string idSegment = "QWdlbnRpY1BlbnNpb24";
        idSegment[0].Should().Be('Q');
        var deserializeIdSegment = () => { JsonSerializer.Deserialize<string>(idSegment); };
        deserializeIdSegment.Should().Throw<JsonException>(
            "a bare Base64Url node-path segment is not valid JSON — this is the crash the seam avoids");
    }

    [Fact]
    public void IsNodeBound_TrueForNodeBoundContext_FalseForData()
    {
        var nodeCtx = LayoutAreaReference.GetMeshNodeDataContext("AgenticPension", bindContent: false);
        MeshNodeBindingExtensions.IsNodeBound(nodeCtx, new JsonPointerReference("Description"))
            .Should().BeTrue();

        MeshNodeBindingExtensions.IsNodeBound("/data/foo", new JsonPointerReference("Description"))
            .Should().BeFalse("an ordinary /data context is resolved through Stream.DataBind, not the node");

        // An absolute pointer is a layout-area path even under a node-bound context.
        MeshNodeBindingExtensions.IsNodeBound(nodeCtx, new JsonPointerReference("/data/foo"))
            .Should().BeFalse();
    }

    [Fact]
    public void DeleteRecovery_OnlyAcceptsTheBoundPathsOwnDefinitiveMissingSignal()
    {
        const string path = "Document/_Comment/removed";
        MeshNodeBindingExtensions.IsDeletedBoundNode(
            new MeshNodeReadEndedWithDeleteException(path), path).Should().BeTrue();
        MeshNodeBindingExtensions.IsDeletedBoundNode(
            new MeshNodeReadEndedWithDeleteException("Document/_Comment/other"), path).Should().BeFalse();

        var routingMiss = new DeliveryFailureException(new DeliveryFailure(null!,
            $"No node found at '{path}'. Closest ancestor is 'Document'")
        {
            ErrorType = ErrorType.NotFound,
        });
        MeshNodeBindingExtensions.IsDeletedBoundNode(routingMiss, path).Should().BeTrue();
        MeshNodeBindingExtensions.IsDeletedBoundNode(routingMiss, "Document/_Comment/remove")
            .Should().BeFalse("a prefix of the missing path is a different node");

        var unavailable = new DeliveryFailureException(new DeliveryFailure(null!,
            $"No node found at '{path}'") { ErrorType = ErrorType.Failed });
        MeshNodeBindingExtensions.IsDeletedBoundNode(unavailable, path).Should().BeFalse(
            "a failed route carrying similar text is not an authoritative NotFound");
        MeshNodeBindingExtensions.IsDeletedBoundNode(
            new InvalidOperationException($"No node found at '{path}'"), path).Should().BeFalse(
            "an unrelated exception with similar text must still reach the error surface");
    }

    [Fact]
    public void DeleteAndRecreateCoalescedIntoUpdated_ReattachesWithoutAnObservedAbsence()
    {
        const string path = "Document/_Comment/recreated";
        using var presence = new Subject<bool>();
        var reads = new List<Subject<object?>>();
        var values = new List<object?>();
        var errors = new List<Exception>();

        using var binding = MeshNodeBindingExtensions.BindObserved(presence, () =>
        {
            var read = new Subject<object?>();
            reads.Add(read);
            return read;
        }, path).Subscribe(values.Add, errors.Add);

        presence.OnNext(true);
        reads.Should().HaveCount(1);
        reads[0].OnNext("before");

        // The owner's cache reports deletion before the query provider publishes its next frame.
        // Hold that re-query: no false presence is delivered to this binding.
        reads[0].OnError(new MeshNodeReadEndedWithDeleteException(path));
        values.Should().Equal("before", null);
        errors.Should().BeEmpty();

        // The provider coalesces delete + recreate between snapshots into one Updated frame,
        // whose folded presence is still true. It must attach a new owner read anyway.
        presence.OnNext(true);
        reads.Should().HaveCount(2);
        reads[1].OnNext("after");
        values.Should().Equal("before", null, "after");

        presence.OnNext(true);
        reads.Should().HaveCount(2, "an ordinary update does not restart a healthy live read");
        errors.Should().BeEmpty();
    }

    [Fact]
    public void ResolveField_WholeNode_ReadsTopLevelDescription()
    {
        // The Settings Display Description editor: bindContent:false, pointer "Description".
        var node = MeshNode.FromPath("AgenticPension") with { Name = "AP", Description = "# Hello" };

        var value = MeshNodeBindingExtensions.ResolveField(
            node, bindContent: false, subPath: null,
            new JsonPointerReference(nameof(MeshNode.Description)), Options);

        value.Should().NotBeNull();
        value!.Value.GetString().Should().Be("# Hello");
    }

    [Fact]
    public void ResolveField_Content_ReadsField_CaseInsensitively_AndUnderSubPath()
    {
        var content = JsonSerializer.Deserialize<JsonElement>(
            """{ "body": "hello", "composer": { "harness": "agentic" } }""");
        var node = MeshNode.FromPath("Space1") with { Content = content };

        // Case-insensitive: a PascalCase pointer matches the camelCase JSON key.
        MeshNodeBindingExtensions.ResolveField(
                node, bindContent: true, subPath: null, new JsonPointerReference("Body"), Options)
            !.Value.GetString().Should().Be("hello");

        // SubPath nests the binding root: "harness" resolves under content/composer.
        MeshNodeBindingExtensions.ResolveField(
                node, bindContent: true, subPath: "composer", new JsonPointerReference("harness"), Options)
            !.Value.GetString().Should().Be("agentic");
    }

    // ---- #3862: a node-bound write through an ARRAY must not flatten it -------------------------
    //
    // Reproduced on a live portal (3.0.0-ci.8195) while editing an Edu assessment: a TextAreaControl
    // bound to `courses/0/notes` turned
    //     "courses": [ { "course": "DataModeling", "notes": "" } ]
    // into
    //     "courses": { "0": { "notes": "…" } }
    // The array — and every sibling element — was gone, and the node then failed to deserialize back
    // into ImmutableList<LearningCourse>, so the saved curriculum disappeared entirely.

    private static JsonObject Curriculum() => (JsonObject)JsonNode.Parse(
        """
        {
          "title": "Journey",
          "courses": [
            { "course": "DataModeling", "notes": "" },
            { "course": "Scopes",       "notes": "keep" }
          ]
        }
        """)!;

    [Fact]
    public void SetField_ThroughAnArrayIndex_WritesTheElement_AndKeepsEverySibling()
    {
        var root = Curriculum();

        MeshNodeBindingExtensions.SetField(root, "courses/0/notes", JsonValue.Create("edited"));

        var courses = root["courses"].Should().BeOfType<JsonArray>().Subject;
        courses.Count.Should().Be(2, "the array must survive the write, not be replaced by an object");

        courses[0]!["notes"]!.GetValue<string>().Should().Be("edited");
        courses[0]!["course"]!.GetValue<string>().Should().Be("DataModeling",
            "a sibling FIELD of the edited element is preserved");
        courses[1]!["course"]!.GetValue<string>().Should().Be("Scopes",
            "a sibling ELEMENT is preserved — this is the data the old code destroyed");
        courses[1]!["notes"]!.GetValue<string>().Should().Be("keep");
        root["title"]!.GetValue<string>().Should().Be("Journey");
    }

    [Fact]
    public void EvaluateField_ReadsThroughAnArrayIndex()
    {
        var node = MeshNode.FromPath("Space1") with
        {
            Content = JsonSerializer.Deserialize<JsonElement>(Curriculum().ToJsonString()),
        };

        MeshNodeBindingExtensions.ResolveField(
                node, bindContent: true, subPath: null,
                new JsonPointerReference("courses/1/course"), Options)
            !.Value.GetString().Should().Be("Scopes",
                "a pointer through an array index must READ, not report the field absent");
    }

    [Fact]
    public void SetField_RoundTripsThroughTheArrayItWrote()
    {
        var root = Curriculum();
        MeshNodeBindingExtensions.SetField(root, "courses/1/notes", JsonValue.Create("second"));

        // The write and the read agree — the shape a reload would deserialize is still a list.
        MeshNodeBindingExtensions.EvaluateField(root, "courses/1/notes")
            !.Value.GetString().Should().Be("second");
        root["courses"]!.GetValueKind().Should().Be(JsonValueKind.Array);
    }

    [Theory]
    [InlineData("courses/2/notes")]   // out of range
    [InlineData("courses/-1/notes")]  // negative
    [InlineData("courses/x/notes")]   // not an index
    public void SetField_InvalidArrayIndex_Throws_RatherThanReplacingTheArray(string pointer)
    {
        var root = Curriculum();

        var write = () => MeshNodeBindingExtensions.SetField(root, pointer, JsonValue.Create("v"));

        write.Should().Throw<InvalidOperationException>(
            "refusing is the point — the old code replaced the array and lost every element");
        root["courses"].Should().BeOfType<JsonArray>().Which.Count.Should().Be(2,
            "a refused write must leave the document untouched");
    }

    [Fact]
    public void SetField_ThroughAScalar_Throws_RatherThanReplacingTheValue()
    {
        var root = Curriculum();

        var write = () => MeshNodeBindingExtensions.SetField(root, "title/nested", JsonValue.Create("v"));

        write.Should().Throw<InvalidOperationException>();
        root["title"]!.GetValue<string>().Should().Be("Journey");
    }

    [Fact]
    public void SetField_StillCreatesMissingIntermediateObjects()
    {
        // The pre-existing create path must be unchanged: an ABSENT intermediate is still made.
        var root = new JsonObject();

        MeshNodeBindingExtensions.SetField(root, "composer/harness", JsonValue.Create("agentic"));

        root["composer"]!["harness"]!.GetValue<string>().Should().Be("agentic");
    }

    /// <summary>
    /// A field still UNSET on the node has no key to match (the serializer omits null members), and a
    /// form binds with the CLR name (<c>nameof(MeshNode.Order)</c>). The key is created under its
    /// serialized name, so the case-sensitive deserialize back picks it up; before, <c>Order</c> was
    /// written beside the camelCase members and the first edit of an unset field was lost.
    /// </summary>
    [Fact]
    public void SetField_AnAbsentKey_IsCreatedUnderItsSerializedName()
    {
        // The hub's shape: camelCase members, null members omitted, case-SENSITIVE reads.
        var hubLike = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        var node = MeshNode.FromPath("acme/Widget") with { Name = "Widget" };
        var root = (JsonObject)JsonSerializer.SerializeToNode(node, hubLike)!;
        root.ContainsKey("order").Should().BeFalse("precondition: an unset Order is not serialized at all");

        MeshNodeBindingExtensions.SetField(root, nameof(MeshNode.Order), JsonValue.Create(7), hubLike.PropertyNamingPolicy, typeof(MeshNode));
        MeshNodeBindingExtensions.SetField(root, nameof(MeshNode.Name), JsonValue.Create("Widget 2"), hubLike.PropertyNamingPolicy, typeof(MeshNode));

        var written = JsonSerializer.Deserialize<MeshNode>(root.ToJsonString(), hubLike)!;
        written.Order.Should().Be(7, "the new key carries the serialized name, so the deserializer reads it");
        written.Name.Should().Be("Widget 2", "an existing key is still matched case-insensitively");
        root.ContainsKey(nameof(MeshNode.Order)).Should().BeFalse("no PascalCase duplicate is added");
    }

    /// <summary>Typed content carrying a dictionary, for the dictionary-key arms below.</summary>
    public record SettingsContent
    {
        /// <summary>A typed member that may be unset.</summary>
        public string? DisplayLabel { get; init; }

        /// <summary>A dictionary whose keys are data, not member names.</summary>
        public System.Collections.Generic.Dictionary<string, object>? DefaultValues { get; init; }
    }

    /// <summary>
    /// A key that is DATA — a dictionary key — is written verbatim on its first write, even when it
    /// is absent and mixed-case, while the typed member above it is still named by the serializer.
    /// Renaming <c>CustomKey</c> to <c>customKey</c> would store the value where a case-sensitive
    /// lookup never finds it.
    /// </summary>
    [Fact]
    public void SetField_AnAbsentDictionaryKey_IsWrittenVerbatim()
    {
        var policy = JsonNamingPolicy.CamelCase;
        var withDictionary = JsonNode.Parse("""{"defaultValues":{}}""")!.AsObject();
        MeshNodeBindingExtensions.SetField(withDictionary, "DefaultValues/CustomKey", JsonValue.Create("v"), policy, typeof(SettingsContent));
        withDictionary["defaultValues"]!.AsObject().ContainsKey("CustomKey").Should().BeTrue("a dictionary key is data: verbatim");
        withDictionary["defaultValues"]!.AsObject().ContainsKey("customKey").Should().BeFalse();

        var empty = new JsonObject();
        MeshNodeBindingExtensions.SetField(empty, "DefaultValues/CustomKey", JsonValue.Create("v"), policy, typeof(SettingsContent));
        empty.ContainsKey("defaultValues").Should().BeTrue("the missing typed member is created under its serialized name");
        empty["defaultValues"]!.AsObject().ContainsKey("CustomKey").Should().BeTrue("the missing dictionary key below it stays verbatim");

        MeshNodeBindingExtensions.SetField(empty, nameof(SettingsContent.DisplayLabel), JsonValue.Create("x"), policy, typeof(SettingsContent));
        empty.ContainsKey("displayLabel").Should().BeTrue("control arm: an unset typed member is named by the serializer");
    }

    /// <summary>Untyped content (raw JSON, or no root type known) keeps every missing key verbatim.</summary>
    [Fact]
    public void SetField_UntypedRoot_KeepsMissingKeysVerbatim()
    {
        var root = new JsonObject();
        MeshNodeBindingExtensions.SetField(root, "Settings/CustomKey", JsonValue.Create(1), JsonNamingPolicy.CamelCase, rootType: null);
        root.ContainsKey("Settings").Should().BeTrue("no CLR type says this is a member — the key is kept as written");
        root["Settings"]!.AsObject().ContainsKey("CustomKey").Should().BeTrue();
    }

    /// <summary>Typed content with a map to a non-nullable number, keyed by an id that carries a slash.</summary>
    public record WindowContent
    {
        /// <summary>A map whose values cannot be null.</summary>
        public System.Collections.Immutable.ImmutableDictionary<string, int> Windows { get; init; } =
            System.Collections.Immutable.ImmutableDictionary<string, int>.Empty;

        /// <summary>A member that can be null.</summary>
        public int? Rank { get; init; }
    }

    /// <summary>
    /// A number field over one entry of a map: setting it writes the entry, clearing it removes the entry
    /// and leaves its neighbours (MeshWeaver.Plugins#6818). A stored null cannot be read back into the
    /// map, so clearing one entry failed the read of the WHOLE content.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClearingANumberInAMap_RemovesTheEntry_AndTheContentStillReads(bool typeKnown)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var root = JsonNode.Parse("{\"windows\":{\"z-ai/glm\":100,\"other\":5},\"rank\":3}")!.AsObject();
        var type = typeKnown ? typeof(WindowContent) : null;

        MeshNodeBindingExtensions.SetField(root, "windows/z-ai~1new", JsonValue.Create(7), options.PropertyNamingPolicy, type);
        MeshNodeBindingExtensions.SetField(root, "windows/z-ai~1glm", null, options.PropertyNamingPolicy, type);
        MeshNodeBindingExtensions.SetField(root, "windows/never-set", null, options.PropertyNamingPolicy, type);
        MeshNodeBindingExtensions.SetField(root, "rank", null, options.PropertyNamingPolicy, type);

        var read = root.Deserialize<WindowContent>(options)!;
        string.Join(";", read.Windows.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => $"{w.Key}={w.Value}"))
            .Should().Be("other=5;z-ai/new=7");
        read.Rank.Should().BeNull();
    }

    /// <summary>Clearing a text member stays a null under its key, typed or not — only entries that cannot be null go.</summary>
    [Fact]
    public void ClearingAText_KeepsItsKey()
    {
        var root = JsonNode.Parse("{\"displayLabel\":\"a\",\"defaultValues\":{\"k\":\"v\"}}")!.AsObject();
        MeshNodeBindingExtensions.SetField(root, "displayLabel", null, JsonNamingPolicy.CamelCase, typeof(SettingsContent));
        MeshNodeBindingExtensions.SetField(root, "defaultValues/k", null, JsonNamingPolicy.CamelCase, rootType: null);

        root.ToJsonString().Should().Be("{\"displayLabel\":null,\"defaultValues\":{\"k\":null}}");
    }

    [Fact]
    public void ResolveField_AbsentField_ReturnsNull()
    {
        var node = MeshNode.FromPath("AgenticPension") with { Name = "AP" };

        MeshNodeBindingExtensions.ResolveField(
                node, bindContent: false, subPath: null,
                new JsonPointerReference("DoesNotExist"), Options)
            .Should().BeNull();
    }
}
