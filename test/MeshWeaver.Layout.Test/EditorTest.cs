using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Domain;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

[Collection("EditorTests")]
public class EditorTest(ITestOutputHelper output) : HubTestBase(output)
{

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
    {
        return base.ConfigureClient(configuration).AddLayoutClient();
    }
    #region Calculator Domain
    public record Calculator
    {
        [Description("This is the X value")]
        public double X { get; init; }
        [Description("This is the Y value")]
        public double Y { get; init; }

    }


    /// <summary>A record with one numeric member declared as a slider (range, decimal step, format, unit).</summary>
    public record Tuned
    {
        [Description("The factor")]
        [Slider(0.5, 3.0, 0.01, Format = "0.00", Unit = "×")]
        public double Factor { get; init; } = 1.0;
    }

    private UiControl? SliderEditor(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new Tuned(), t => Controls.Markdown($"{t.Factor:0.00}"));

    /// <summary>A form with a node REFERENCE (Plugins#7064): the menu is a path picked from the mesh.</summary>
    public record QuoteRequest
    {
        public int Guests { get; init; } = 20;

        [MeshNode("nodeType:Demo/Menu sort:name", "namespace:{node.namespace} nodeType:Demo/Menu", DefaultToFirst = true)]
        public string? Menu { get; init; }
    }

    private UiControl? NodeReferenceEditor(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new QuoteRequest(), q => Controls.Markdown(q.Menu ?? "none"));

    private UiControl? NodeReferenceToolbar(LayoutAreaHost host, RenderingContext ctx) =>
        host.Toolbar(new QuoteRequest(), q => Controls.Markdown(q.Menu ?? "none"));

    /// <summary>A form with a FILE reference (MeshWeaver#9327): the attachment is a path in a collection.</summary>
    public record FileRequest
    {
        public int Copies { get; init; } = 1;

        [ContentItem("attachments")]
        [Required]
        public string? Attachment { get; init; }
    }

    private UiControl? ContentItemEditor(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new FileRequest(), f => Controls.Markdown(f.Attachment ?? "none"));

    private UiControl? ContentItemToolbar(LayoutAreaHost host, RenderingContext ctx) =>
        host.Toolbar(new FileRequest(), f => Controls.Markdown(f.Attachment ?? "none"));

    /// <summary>An element of the collection form below (MeshWeaver#9327).</summary>
    public record TeamMember
    {
        public string Name { get; init; } = "";
    }

    /// <summary>A form with a COLLECTION of node references (MeshWeaver#9327): the members are nodes picked from the mesh.</summary>
    public record TeamRequest
    {
        public int Seats { get; init; } = 2;

        [MeshNodeCollection("nodeType:User")]
        public IReadOnlyList<TeamMember> Members { get; init; } = [];
    }

    private UiControl? CollectionEditor(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new TeamRequest(), t => Controls.Markdown($"{t.Seats}"));

    /// <summary>The same form in the TOOLBAR - the unskinned dispatch (MeshWeaver#9327) - with one member already picked.</summary>
    private UiControl? CollectionToolbar(LayoutAreaHost host, RenderingContext ctx) =>
        host.Toolbar(new TeamRequest { Members = [new TeamMember { Name = "first" }] }, t => Controls.Markdown($"{t.Members.Count}"));

    /// <summary>The members as bare node PATHS - the shape Doc/GUI/Attributes shows - under a declared caption.</summary>
    public record PathTeamRequest
    {
        [Display(Name = "Crew")]
        [MeshNodeCollection("nodeType:User")]
        public IReadOnlyList<string> MemberPaths { get; init; } = ["User/first"];
    }

    private UiControl? PathCollectionEditor(LayoutAreaHost host, RenderingContext ctx) =>
        Opened(host).Edit(new PathTeamRequest(), t => Controls.Markdown(string.Join(",", t.MemberPaths)));

    private UiControl? CollectionRoundTripEditor(LayoutAreaHost host, RenderingContext ctx) =>
        Opened(host).Edit(new TeamRequest(), t => Controls.Markdown(string.Join(",", t.Members.Select(m => m.Name))));

    /// <summary>The owner's side of the area under test: a click must find the picked value there.</summary>
    private readonly System.Reactive.Subjects.ReplaySubject<LayoutAreaHost> opened = new(1);

    private LayoutAreaHost Opened(LayoutAreaHost host)
    {
        opened.OnNext(host);
        return host;
    }

    /// <summary>A collection the reader may not change.</summary>
    public record ReadOnlyTeamRequest
    {
        [Editable(false)]
        [MeshNodeCollection("nodeType:User")]
        public IReadOnlyList<TeamMember> Members { get; init; } = [new TeamMember { Name = "first" }];
    }

    private UiControl? ReadOnlyCollectionEditor(LayoutAreaHost host, RenderingContext ctx) =>
        host.Edit(new ReadOnlyTeamRequest(), t => Controls.Markdown($"{t.Members.Count}"));

    private UiControl? ReadOnlyCollectionToolbar(LayoutAreaHost host, RenderingContext ctx) =>
        host.Toolbar(new ReadOnlyTeamRequest(), t => Controls.Markdown($"{t.Members.Count}"));

    private record MyDimension([property: Key] int Code, string DisplayName) : INamed;
    private UiControl? EditorWithoutResult(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new Calculator(), "calc");
    private UiControl? EditorWithResult(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new Calculator(), c => Controls.Markdown($"{c.X + c.Y}"));
    private UiControl? EditorWithDelayedResult(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new Calculator(), c =>
        {
            Thread.Sleep(100);
            return Controls.Markdown($"{c.X + c.Y} @ {DateTime.UtcNow.Second}:{DateTime.UtcNow.Millisecond}");
        });
    #endregion

    private UiControl? EditorWithListFormProperties
    (LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new ListForms());


    [Fact]
    public async Task TestEditorWithoutResult()
    {
        var host = GetHost();
        var workspace = host.GetWorkspace();
        var area = workspace.GetStream(new LayoutAreaReference(nameof(EditorWithoutResult)));
        object? control;
        try
        {
            control = await area
                .GetControlStream(nameof(EditorWithoutResult))
                .Should().Within(10.Seconds()).Match(x => x is not null);
        }
        catch (ObservableAssertionException ex)
        {
            // Twice in CI this wait gave up with nothing matched, and nothing said where it stopped
            // (#3413, #9956). Each hub's run level, closed gates and queue tell the cases apart: a stream hub
            // still starting behind a gate, a turn never scheduled, or every hub idle and the frame lost; the
            // frame's version and keys tell a base frame whose area never came from no frame at all.
            throw new ObservableAssertionException(
                $"{ex.Message}\nThe area's stream holds {(area?.Current is null ? "NO frame" : "a frame")}. Frame: {DescribeFrame(area?.Current)}. Hubs:\n"
                + Mesh.GetDisposalDiagnostics());
        }

        var editor = control.Should().BeOfType<EditorControl>().Subject;
        editor.Areas.Should()
            .HaveCount(2)
            .And.AllSatisfy(e =>
            {
                var skin = e.Skins.OfType<PropertySkin>().Should().ContainSingle().Subject;
                skin.Label.Should().NotBeNull();
                skin.Description.Should().NotBeNull();
            });
        var editorAreas = await Task.WhenAll(editor.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(5.Seconds()).Match(x => x is not null)));

        editorAreas.Should().HaveCount(2);
        editorAreas.Should()
            .AllBeOfType<NumberFieldControl>()
            ;

    }
    [Fact]
    public async Task TestEditorWithResult()
    {
        var client = GetClient();

        var workspace = client.GetWorkspace();
        var area = workspace.GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(),
            new LayoutAreaReference(nameof(EditorWithResult)));
        var control = await area
            .GetControlStream(nameof(EditorWithResult))
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var stack = control.Should().BeOfType<StackControl>().Subject;
        control = await area
            .GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var editor = control.Should().BeOfType<EditorControl>().Subject;
        editor.Areas.Should()
            .HaveCount(2)
            .And.AllSatisfy(e =>
            {
                var skin = e.Skins.OfType<PropertySkin>().Should().ContainSingle().Subject;
                skin.Label.Should().NotBeNull();
                skin.Description.Should().NotBeNull();
            });
        var editorAreas = await Task.WhenAll(editor.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(5.Seconds()).Match(x => x is not null)));

        editorAreas.Should().HaveCount(2);
        editorAreas.Should()
            .AllBeOfType<NumberFieldControl>()
            ;

        control = await area
            .GetControlStream(stack.Areas.Last().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null);

        control.Should().BeOfType<MarkdownControl>().Subject.Markdown.Should().Be("0");

        // update once ==> will issue "add", as 0 was not there
        area.UpdatePointer(1, editor.DataContext!, new("x"));
        control = await area
            .GetControlStream(stack.Areas.Last().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is MarkdownControl { Markdown: not "0" });

        control.Should().BeOfType<MarkdownControl>().Subject.Markdown.Should().Be("1");

        // update once ==> will issue "replace"
        area.UpdatePointer(2, editor.DataContext, new("x"));
        control = await area
            .GetControlStream(stack.Areas.Last().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is MarkdownControl { Markdown: not "1" });

        control.Should().BeOfType<MarkdownControl>().Subject.Markdown.Should().Be("2");
    }
    /// <summary>
    /// Plugins#7064: a <c>string</c> declared <see cref="MeshNodeAttribute"/> is a node REFERENCE, so
    /// the Edit macro renders the node PICKER over the declared queries — never a free-text box,
    /// where a learner typed the menu's display name and the dependent read answered "Missing
    /// reference". Also pins that the picker carries the declared options, the resolved
    /// <c>{node.namespace}</c> template, an accessible name, and that a picked path round-trips.
    /// </summary>
    [Fact]
    public async Task MeshNodeReferenceProperty_RendersTheNodePicker_NotATextField()
    {
        var client = GetClient();
        var area = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(nameof(NodeReferenceEditor)));

        var stack = (await area.GetControlStream(nameof(NodeReferenceEditor))
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>().Subject;
        var editor = (await area.GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<EditorControl>().Subject;
        editor.Areas.Should().HaveCount(2);

        var menuArea = editor.Areas.Single(a => Equals(a.Skins.OfType<PropertySkin>().Single().Name, "menu"));
        var menuField = await area.GetControlStream(menuArea.Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var picker = menuField.Should().BeOfType<MeshNodePickerControl>(
            "a [MeshNode] string is a node reference; a text box lets the viewer type a name that resolves to nothing").Subject;
        picker.Queries.Should().Equal(
            "nodeType:Demo/Menu sort:name",
            $"namespace:{CreateHostAddress()} nodeType:Demo/Menu");
        picker.DefaultToFirst.Should().BeTrue();
        picker.AriaLabel.Should().NotBeNull("the generated input must carry its accessible name (#3863)");
        picker.Data.Should().BeOfType<JsonPointerReference>().Which.Pointer.Should().Be("menu");

        // The number beside it is untouched.
        var guestsArea = editor.Areas.Single(a => Equals(a.Skins.OfType<PropertySkin>().Single().Name, "guests"));
        (await area.GetControlStream(guestsArea.Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<NumberFieldControl>();

        // A picked PATH reaches the edited record — the value the dependent read resolves.
        area.UpdatePointer("Demo/Menus/WinterFeast", editor.DataContext!, new("menu"));
        var result = await area.GetControlStream(stack.Areas.Last().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is MarkdownControl { Markdown: "Demo/Menus/WinterFeast" });
        result.Should().BeOfType<MarkdownControl>();
    }

    /// <summary>
    /// MeshWeaver#9327: a <c>string</c> declared <see cref="ContentItemAttribute"/> renders, in the Edit
    /// macro, the same field + Browse row the content editor renders — never a bare text box with no
    /// way to pick the file. The field is bound to the property, carries its accessible name, and a
    /// value written through it reaches the edited record.
    /// </summary>
    [Fact]
    public async Task ContentItemProperty_RendersTheFieldWithBrowse_NotABareTextField()
    {
        var client = GetClient();
        var area = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(nameof(ContentItemEditor)));

        var stack = (await area.GetControlStream(nameof(ContentItemEditor))
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>().Subject;
        var editor = (await area.GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<EditorControl>().Subject;
        editor.Areas.Should().HaveCount(2, "both properties are fields — none is dropped");

        var fileArea = editor.Areas.Single(a => Equals(a.Skins.OfType<PropertySkin>().Single().Name, "attachment"));
        var row = (await area.GetControlStream(fileArea.Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>(
                "a [ContentItem] string is the field + Browse row, not a bare TextFieldControl").Subject;
        var parts = await Task.WhenAll(row.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(10.Seconds()).Match(x => x is not null)));
        var field = parts.OfType<TextFieldControl>().Should().ContainSingle().Subject;
        field.Data.Should().BeOfType<JsonPointerReference>().Which.Pointer.Should().Be("attachment");
        field.AriaLabel.Should().NotBeNull("the generated input must carry its accessible name (#3863)");
        field.Required.Should().Be(true, "a [Required] file reference keeps its required flag, as in the content editor");
        parts.OfType<ButtonControl>().Should().ContainSingle("the Browse button opens the collection's file browser");

        area.UpdatePointer("reports/q3.pdf", editor.DataContext!, new("attachment"));
        (await area.GetControlStream(stack.Areas.Last().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is MarkdownControl { Markdown: "reports/q3.pdf" }))
            .Should().BeOfType<MarkdownControl>();
    }

    /// <summary>
    /// MeshWeaver#9327: a collection declared <see cref="MeshNodeCollectionAttribute"/> is a FIELD of the
    /// Edit macro's form - the collection section (caption, the items, the add button) - never silently
    /// left out of it, as the macro's per-property dispatch had no branch for it.
    /// </summary>
    [Fact]
    public async Task MeshNodeCollectionProperty_RendersTheCollectionSection_NotDropped()
    {
        var client = GetClient();
        var area = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(nameof(CollectionEditor)));

        var stack = (await area.GetControlStream(nameof(CollectionEditor))
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>().Subject;
        var editor = (await area.GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<EditorControl>().Subject;
        editor.Areas.Should().HaveCount(2, "both properties are fields - the collection is not dropped");

        var collectionArea = editor.Areas.Single(a => Equals(a.Skins.OfType<PropertySkin>().Single().Name, "members"));
        var section = (await area.GetControlStream(collectionArea.Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>(
                "a [MeshNodeCollection] list is the collection section, not a text box").Subject;
        var parts = await Task.WhenAll(section.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(10.Seconds()).Match(x => x is not null)));
        parts.OfType<ButtonControl>().Should().ContainSingle("the section offers the add button");
    }

    /// <summary>
    /// MeshWeaver#9327: the UNSKINNED dispatch (the toolbar) renders a <see cref="MeshNodeCollectionAttribute"/>
    /// list as the collection section too - never silently left out of it - bound to the toolbar's own data id:
    /// the section paints its own caption (no property skin paints it here), lists the edited record's items and
    /// offers the add button.
    /// </summary>
    [Fact]
    public async Task MeshNodeCollectionProperty_InTheToolbar_IsTheBoundCollectionSection_NotDropped()
    {
        var client = GetClient();
        var area = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(nameof(CollectionToolbar)));

        var stack = (await area.GetControlStream(nameof(CollectionToolbar))
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>().Subject;
        var toolbar = (await area.GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<ToolbarControl>().Subject;
        toolbar.Areas.Should().HaveCount(2, "both properties are fields - the collection is not dropped from the toolbar");

        var fields = await Task.WhenAll(toolbar.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(10.Seconds()).Match(x => x is not null)));
        var section = fields.OfType<StackControl>().Should().ContainSingle(
            "a [MeshNodeCollection] list is the collection section on the unskinned path too").Subject;
        section.Areas.Should().HaveCount(3, "the caption, the items and the add button");
        var parts = await Task.WhenAll(section.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(10.Seconds()).Match(x => x is not null)));
        parts.OfType<ButtonControl>().Should().ContainSingle("the section offers the add button");

        // The section reads the WHOLE edited object at the toolbar's data id: the record's one member is listed.
        // Bound to any other id the items would never render.
        parts.OfType<StackControl>().Should().ContainSingle("the items of the edited record are listed")
            .Which.Areas.Should().ContainSingle("the edited record has one member");
    }

    /// <summary>
    /// MeshWeaver#9327: "+ Add" and "x" work in the Edit macro's form. The picked node is listed under its
    /// path (never as "(empty)"), reaches the edited record, and removing it takes it out again.
    /// </summary>
    [Fact]
    public Task MeshNodeCollectionProperty_InTheEditMacro_AddsAndRemovesRecords()
        => AddThenRemove(nameof(CollectionRoundTripEditor), "members", "Members", before: []);

    /// <summary>The same round trip for a list of bare node paths, which has no property to read a label from.</summary>
    [Fact]
    public Task MeshNodeCollectionProperty_InTheEditMacro_AddsAndRemovesPaths()
        => AddThenRemove(nameof(PathCollectionEditor), "memberPaths", "Crew", before: ["User/first"]);

    private async Task AddThenRemove(string view, string property, string caption, string[] before)
    {
        const string picked = "User/second";
        var client = GetClient();
        var area = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(view));
        var stack = (StackControl)await Rendered(area, view, c => c is StackControl);
        var editor = (EditorControl)await Rendered(area, stack.Areas.First().Area.ToString()!, c => c is EditorControl);
        var result = stack.Areas.Last().Area.ToString()!;
        var field = editor.Areas.Single(a => Equals(a.Skins.OfType<PropertySkin>().Single().Name, property));
        var section = (StackControl)await Rendered(area, field.Area.ToString()!, c => c is StackControl);
        var items = section.Areas.First().Area.ToString()!;
        (await ChipLabels(area, items, before.Length)).Should().Equal(before);

        // "+ Add" opens the picker dialog, captioned with the field's own caption.
        await Click(client, area, section.Areas.Last().Area.ToString()!);
        var dialog = (DialogControl)await Rendered(area, DialogControl.DialogArea, c => c is DialogControl);
        dialog.Title.Should().Be($"Add: {caption}");
        var pickerArea = await FindArea(area, DialogControl.DialogArea, c => c is MeshNodePickerControl);
        var picker = (MeshNodePickerControl)await Rendered(area, pickerArea, c => c is MeshNodePickerControl);
        picker.Label.Should().Be(caption);
        area.UpdatePointer(picked, picker.DataContext!, (JsonPointerReference)picker.Data!);
        // The pick travels to the owner as its own message; the click below reads it there.
        var owner = await opened.Should().Within(10.Seconds()).Emit("the host rendered the area");
        var formId = JsonSerializer.Deserialize<string>(picker.DataContext![LayoutAreaReference.GetDataPointer("").IndexOf('"')..])!;
        await owner.Stream.GetDataStream<JsonElement>(formId).Should().Within(10.Seconds())
            .Match(form => form.GetProperty("selectedItem").GetString() == picked, "the pick reached the owner");
        await Click(client, area, await FindArea(area, DialogControl.DialogArea, c => c is ButtonControl { Data: "Add" }));

        string[] after = [.. before, picked];
        await Rendered(area, result, c => c is MarkdownControl { Markdown: string text } && text == string.Join(",", after));
        (await ChipLabels(area, items, after.Length)).Should().Equal(after);

        // The last chip's "x" takes the item out of the edited record again.
        var chips = (StackControl)await Rendered(area, items, c => c is StackControl s && s.Areas.Count == after.Length);
        var chip = (StackControl)await Rendered(area, chips.Areas.Last().Area.ToString()!, c => c is StackControl);
        var removeArea = chip.Areas.Last().Area.ToString()!;
        ((ButtonControl)await Rendered(area, removeArea, c => c is ButtonControl)).Label
            .Should().Be($"Remove: {picked}", "a glyph-only button needs a name, and the item's own");
        await Click(client, area, removeArea);
        await Rendered(area, result, c => c is MarkdownControl { Markdown: string text } && text == string.Join(",", before));
    }

    /// <summary>MeshWeaver#9327: a collection that may not be edited lists its items with neither "x" nor "+ Add".</summary>
    [Theory]
    [InlineData(nameof(ReadOnlyCollectionEditor))]
    [InlineData(nameof(ReadOnlyCollectionToolbar))]
    public async Task MeshNodeCollectionProperty_NotEditable_OffersNoAddAndNoRemove(string view)
    {
        var area = GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(view));
        var stack = (StackControl)await Rendered(area, view, c => c is StackControl);
        var form = (IContainerControl)await Rendered(area, stack.Areas.First().Area.ToString()!, c => c is IContainerControl);
        var section = (StackControl)await Rendered(area, form.Areas.Single().Area.ToString()!, c => c is StackControl);
        // The items are the last part: no "+ Add" follows them, and each item is the bare badge.
        var chips = (StackControl)await Rendered(area, section.Areas.Last().Area.ToString()!, c => c is StackControl);
        await Rendered(area, chips.Areas.Single().Area.ToString()!, c => c is BadgeControl { Data: "first" });
    }

    private static async Task<UiControl> Rendered(
        ISynchronizationStream<JsonElement> area, string name, Func<UiControl?, bool> match)
        => (await area.GetControlStream(name).Should().Within(10.Seconds()).Match(c => match(c)))!;

    private static async Task Click(IMessageHub client, ISynchronizationStream<JsonElement> area, string button)
        => await client.Observe<UserActionAccepted>(
                new ClickedEvent(button, area.StreamId), o => o.WithTarget(CreateHostAddress()))
            .Should().Within(10.Seconds()).Emit("the click is accepted");

    private static async Task<string[]> ChipLabels(ISynchronizationStream<JsonElement> area, string items, int count)
    {
        if (count == 0)
            return [];
        var chips = (StackControl)await Rendered(area, items, c => c is StackControl s && s.Areas.Count == count);
        return await Task.WhenAll(chips.Areas.Select(async chip =>
        {
            var row = (StackControl)await Rendered(area, chip.Area.ToString()!, c => c is StackControl);
            return ((BadgeControl)await Rendered(area, row.Areas.First().Area.ToString()!, c => c is BadgeControl)).Data.ToString()!;
        }));
    }

    /// <summary>The first area below <paramref name="root"/> whose control matches; a dialog's parts are found by what they are.</summary>
    private static async Task<string> FindArea(
        ISynchronizationStream<JsonElement> area, string root, Func<UiControl, bool> match)
    {
        var found = await area.Select(change => change.Value.TryGetProperty(LayoutAreaReference.Areas, out var areas)
                ? areas.EnumerateObject().Select(a => JsonSerializer.Deserialize<string>(a.Name)!)
                    .Where(a => a.StartsWith(root + "/", StringComparison.Ordinal)).ToArray()
                : [])
            .SelectMany(names => names.ToObservable()
                .SelectMany(name => area.GetControlStream(name).Take(1).Where(c => c is not null && match(c)).Select(_ => name)))
            .Should().Within(10.Seconds()).Emit($"a matching control is rendered under {root}");
        return found;
    }

    /// <summary>The UNSKINNED dispatch (the toolbar) renders the same row, with the field painting its own caption.</summary>
    [Fact]
    public async Task ContentItemProperty_InTheToolbar_IsALabelledFieldWithBrowse()
    {
        var client = GetClient();
        var area = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(nameof(ContentItemToolbar)));

        var stack = (await area.GetControlStream(nameof(ContentItemToolbar))
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>().Subject;
        var toolbar = (await area.GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<ToolbarControl>().Subject;

        var fields = await Task.WhenAll(toolbar.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(10.Seconds()).Match(x => x is not null)));
        var row = fields.OfType<StackControl>().Should().ContainSingle(
            "the [ContentItem] string renders the field + Browse row on the unskinned path too").Subject;
        var parts = await Task.WhenAll(row.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(10.Seconds()).Match(x => x is not null)));
        var toolbarField = parts.OfType<TextFieldControl>().Should().ContainSingle().Subject;
        toolbarField.Label.Should().Be("Attachment");
        toolbarField.Required.Should().Be(true);
        parts.OfType<ButtonControl>().Should().ContainSingle();
    }

    /// <summary>
    /// The UNSKINNED dispatch (the toolbar) has no <see cref="PropertySkin"/> to paint the caption, so
    /// the picker carries its own visible label there — the same split <c>RenderControl</c> makes for
    /// every other field. Without it the toolbar's node picker had neither a caption nor a name.
    /// </summary>
    [Fact]
    public async Task MeshNodeReferenceProperty_InTheToolbar_IsALabelledPicker()
    {
        var client = GetClient();
        var area = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(nameof(NodeReferenceToolbar)));

        var stack = (await area.GetControlStream(nameof(NodeReferenceToolbar))
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<StackControl>().Subject;
        var toolbar = (await area.GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null)).Should().BeOfType<ToolbarControl>().Subject;

        var fields = await Task.WhenAll(toolbar.Areas
            .Select(a => area.GetControlStream(a.Area.ToString()!).Should().Within(10.Seconds()).Match(x => x is not null)));
        var picker = fields.OfType<MeshNodePickerControl>().Should().ContainSingle(
            "the [MeshNode] string renders the node picker on the unskinned path too").Subject;
        picker.Label.Should().Be("Menu", "with no PropertySkin around it, the picker paints its own caption");
        picker.Queries.Should().Contain("nodeType:Demo/Menu sort:name");
        picker.DefaultToFirst.Should().BeTrue();
    }

    /// <summary>
    /// A numeric property declared <see cref="SliderAttribute"/> renders as a BOUND slider (range, step,
    /// format, unit and the number input from the attribute), and a value written through its binding
    /// reaches the edited record — the round trip a renderer's slide or typed number takes.
    /// </summary>
    [Fact]
    public async Task SliderProperty_RendersABoundSlider_AndAValueRoundTrips()
    {
        var client = GetClient();
        var workspace = client.GetWorkspace();
        var area = workspace.GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(),
            new LayoutAreaReference(nameof(SliderEditor)));
        var control = await area
            .GetControlStream(nameof(SliderEditor))
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var stack = control.Should().BeOfType<StackControl>().Subject;
        control = await area
            .GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null);
        var editor = control.Should().BeOfType<EditorControl>().Subject;

        var field = await area.GetControlStream(editor.Areas.Single().Area.ToString()!)
            .Should().Within(5.Seconds()).Match(x => x is not null);
        var slider = field.Should().BeOfType<SliderControl>().Subject;
        slider.Min.Should().Be(0.5);
        slider.Max.Should().Be(3.0);
        slider.Step.Should().Be(0.01);
        slider.Format.Should().Be("0.00");
        slider.Unit.Should().Be("×");
        slider.ShowNumberInput.Should().BeTrue();
        slider.Data.Should().BeOfType<JsonPointerReference>();

        area.UpdatePointer(1.25, editor.DataContext!, new("factor"));
        control = await area
            .GetControlStream(stack.Areas.Last().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is MarkdownControl { Markdown: "1.25" });
    }

    /// <summary>The shared number rules: clamp into the range, snap to the step from the minimum with
    /// the binary noise rounded away, and refuse text that is not a finite number.</summary>
    [Fact]
    public void SliderValues_ClampSnapAndParse()
    {
        SliderValues.Normalize(0.30000000000000004, 0, 1, 0.1).Should().Be(0.3);
        SliderValues.Normalize(5, 0.5, 3, 0.01).Should().Be(3);
        SliderValues.Normalize(-5, 0.5, 3, 0.01).Should().Be(0.5);
        SliderValues.Normalize(2.996, 0.5, 3, 0.01).Should().Be(3);
        SliderValues.Normalize(double.NaN, 0.5, 3, 0.01).Should().Be(0.5);
        SliderValues.Normalize(7.3, 0, 30, 0.1).Should().Be(7.3);
        Controls.Slider(0, 100, 5).Normalize(42).Should().Be(40);
        SliderValues.Parse("1.5").Should().Be(1.5);
        SliderValues.Parse("abc").Should().BeNull();
        SliderValues.Parse("NaN").Should().BeNull();
        SliderValues.Parse("  ").Should().BeNull();
    }

    [Fact]
    public async Task TestEditorWithDelayed()
    {
        var client = GetClient();

        var workspace = client.GetWorkspace();
        var area = workspace.GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(),
            new LayoutAreaReference(nameof(EditorWithDelayedResult)));
        var control = await area
            .GetControlStream(nameof(EditorWithDelayedResult))
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var stack = control.Should().BeOfType<StackControl>().Subject;
        control = await area
            .GetControlStream(stack.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var editor = control.Should().BeOfType<EditorControl>().Subject;


        var controlStream = area
            .GetControlStream(stack.Areas.Last().Area.ToString()!)
            .TakeUntil(x => x is MarkdownControl { Markdown: var data } && data.ToString()!.StartsWith("5"));


        // update once ==> will issue "replace"
        for (var i = 1; i <= 5; i++)
        {
            area.UpdatePointer(i, editor.DataContext!, new("x"));
        }

        // Wait for the stream to reach the final "5" render — five sequential UpdatePointer
        // round-trips through the remote JsonElement sync stream, each render blocked by
        // Thread.Sleep(100) plus serialization.
        //
        // 🚨 TestTimeouts.Convergence, never a 30 s literal (#2819). This test HAD one, and it is the
        // failure the ratchet guard's own docstring predicts: 30 s is below the framework's write
        // bound (LateResponseWatchBound 30 s + VerdictBoundGrace 1 s), and CI is ~1.7× slower than
        // the box the number was chosen on — so under runner contention it gave up at exactly 30 s
        // with "the observable emitted nothing at all", a failure that cannot say why. Observed on
        // MeshWeaver#2994, shard 5.
        var controls = await controlStream.Where(x => x is not null).ToArray()
            .Should().Within(TestTimeouts.Convergence).Emit();
        // The NUMBER of intermediate emissions is timing-dependent: the delayed editor coalesces updates
        // that arrive during a render, so a fast box sees ~2 while a slow CI runner — where the updates
        // spread past the 100ms render window — sees more. Asserting a count (was `<= 3`) races CI load;
        // assert only the deterministic invariant: the FINAL render reflects the last update ("5").
        // (WritingTests.md: never assert an exact change-event count on a race-prone feed.)
        controls.Should().NotBeEmpty();
        controls.Last().Should().BeOfType<MarkdownControl>().Which.Markdown.ToString().Should().StartWith("5");
    }
    private record ListForms
    {
        [Dimension<MyDimension>()]
        public string Dimension { get; init; } = null!;
        [Dimension<MyDimension>(Options = "stream")]
        public string DimensionWithStream { get; init; } = null!;
        [UiControl<RadioGroupControl>(Options = new[] { "chart", "table" })]
        public string Display { get; init; } = null!;
    }

    private record ListPropertyBenchmark<T>(string Data, Option[]? Options, string? OptionPointer = null);

    private static MyDimension[] Dimensions { get; } = [new(1, "One"), new(2, "Two")];

    private static readonly object[] ListPropertyBenchmarks =
    [
        new ListPropertyBenchmark<SelectControl>("dimension", Dimensions.Select(x => (Option)new Option<int>(x.Code,x.DisplayName)).ToArray()),
        new ListPropertyBenchmark<SelectControl>("dimensionWithStream", null, LayoutAreaReference.GetDataPointer("stream")),
        new ListPropertyBenchmark<RadioGroupControl>("display", [new Option<string>("chart", "chart"), new Option<string>("table", "table")])
    ];


    private async Task ValidateListBenchmark<TControl>(ISynchronizationStream<JsonElement> stream, TControl control, ListPropertyBenchmark<TControl> benchmark)
        where TControl : ListControlBase<TControl>
    {
        control.Data.Should().BeOfType<JsonPointerReference>().Subject.Pointer.Should().Be(benchmark.Data);

        var options = control.Options as IReadOnlyCollection<Option>;

        if (control.Options is JsonPointerReference pointer)
        {
            if (benchmark.OptionPointer != null)
                pointer.Pointer.Should().Be(benchmark.OptionPointer);
            else
                pointer.Pointer.Should().StartWith("/data/");

            if (benchmark.Options is not null)
            {
                options = await stream.Reduce(pointer)!
                    .Select(p =>
                    {
                        var valueString = p.Value.ToString();
                        if (string.IsNullOrWhiteSpace(valueString))
                            return null;
                        return JsonNode.Parse(valueString)
                            .Deserialize<IReadOnlyCollection<Option>>(stream.Hub.JsonSerializerOptions);
                    })
                    .Where(x => x is not null)
                    .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
            }
        }

        if (benchmark.Options is null)
            options.Should().BeNull();
        else
            options.Should().BeEquivalentTo(benchmark.Options, stream.Hub.JsonSerializerOptions);
    }

    [Fact]
    public async Task TestEditorWithListFormProperties()
    {
        var client = GetClient();
        var workspace = client.GetWorkspace();
        var stream = workspace
            .GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(),
            new LayoutAreaReference(nameof(EditorWithListFormProperties)));

        var control = await stream
            .GetControlStream(nameof(EditorWithListFormProperties))
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var editor = control.Should().BeOfType<EditorControl>().Subject;

        var controls = await Task.WhenAll(editor.Areas
            .Select(a => stream.GetControlStream(a.Area.ToString()!).Should().Within(5.Seconds()).Match(x => x is not null)));

        controls.Should().HaveCount(ListPropertyBenchmarks.Length);
        for (int i = 0; i < controls.Length; i++)
            await ValidateListBenchmark(stream, (dynamic)controls[i]!, (dynamic)ListPropertyBenchmarks[i]);
    }


    #region Accessible names (#3863)

    /// <summary>
    /// The shape MeshWeaver#3863 was reported on: an assessment form whose questions are declared
    /// with <see cref="DisplayNameAttribute"/> and rendered through an explicit
    /// <c>[UiControl&lt;TextAreaControl&gt;]</c>.
    /// </summary>
    private record AssessmentForm
    {
        [DisplayName("1. What topics do you want to cover?")]
        [Description("The learner's own words")]
        [UiControl<TextAreaControl>]
        public string Topics { get; init; } = null!;

        [DisplayName("2. How much time can you invest each week?")]
        [Description("Hours per week")]
        public string Commitment { get; init; } = null!;
    }

    private UiControl? AssessmentEditor(LayoutAreaHost host, RenderingContext ctx) =>
        host.Hub.Edit(new AssessmentForm(), "assessment");

    /// <summary>
    /// The generated input must carry the question as its ACCESSIBLE name, and must still NOT carry
    /// it as a visible <c>Label</c>.
    ///
    /// <para>
    /// Both halves matter and they pull against each other, which is exactly how #3863 was created:
    /// <c>MapToControl</c> passes <c>label = null</c> to the control on purpose, because the caption
    /// is already painted by the surrounding <see cref="PropertySkin"/> (the <c>&lt;dt&gt;</c>) and
    /// setting it twice would render it twice. The consequence nobody accounted for is that the
    /// input was then left with NO accessible name at all — Playwright's
    /// <c>getByRole('textbox', { name: question })</c> matched nothing on a live portal.
    /// </para>
    ///
    /// <para>
    /// 🚨 This asserts the VIEW MODEL, which is all core can see: core ships no renderer. It is the
    /// INPUT to the accessibility guarantee, not the guarantee — the markup control lives beside the
    /// Blazor views in MeshWeaver.Plugins (<c>PropertyViewLabelTest</c>), where a real
    /// <c>HtmlRenderer</c> asserts the <c>aria-label</c> actually emitted. Read the two together.
    /// </para>
    /// </summary>
    [Fact]
    public async Task GeneratedFieldsCarryTheirQuestionAsAccessibleName()
    {
        var host = GetHost();
        var workspace = host.GetWorkspace();
        var area = workspace.GetStream(new LayoutAreaReference(nameof(AssessmentEditor)));

        var control = await area
            .GetControlStream(nameof(AssessmentEditor))
            .Should().Within(10.Seconds()).Match(x => x is not null);

        var editor = control.Should().BeOfType<EditorControl>().Subject;
        editor.Areas.Should().HaveCount(2);

        foreach (var namedArea in editor.Areas)
        {
            var skin = namedArea.Skins.OfType<PropertySkin>().Should().ContainSingle().Subject;
            skin.Label.Should().BeOfType<string>();
            var question = (string)skin.Label!;

            var field = await area
                .GetControlStream(namedArea.Area.ToString()!)
                .Should().Within(10.Seconds()).Match(x => x is not null);

            field.Should().BeAssignableTo<IFormControl>();
            var formControl = (IFormControl)field!;

            // The accessible name — absent before #3863, which is what left the textbox unnamed.
            formControl.AriaLabel.Should().Be(question,
                "the generated input must expose the question as its accessible name (#3863)");

            // …and NOT a second visible label: the caption is the PropertySkin's <dt>.
            formControl.Label.Should().BeNull(
                "the visible caption is rendered by the PropertySkin, so duplicating it on the control would paint it twice");
        }

        // The declared control type is honoured — this is the exact shape reported on the portal.
        var topics = await area
            .GetControlStream(editor.Areas.First().Area.ToString()!)
            .Should().Within(10.Seconds()).Match(x => x is not null);
        topics.Should().BeOfType<TextAreaControl>()
            .Which.AriaLabel.Should().Be("1. What topics do you want to cover?");
    }

    #endregion


    /// <summary>
    /// What the area's stream held when the wait in TestEditorWithoutResult gave up (#9956): the frame's
    /// version, change type and author, then each collection with its keys and the type (or text) of each
    /// value. Diagnostics only: it reads the frame on the failure path and changes nothing.
    /// </summary>
    private static string DescribeFrame(object? current)
    {
        if (current is null)
            return "none";
        if (current is not ChangeItem<EntityStore> item)
            return "of type " + current.GetType().Name;
        var head = "v" + item.Version + " " + item.ChangeType + " by " + (item.ChangedBy ?? "-");
        if (item.Value is not { } store)
            return head + ", no store";
        if (store.Collections.IsEmpty)
            return head + ", no collections";
        return head + ", " + string.Join("; ", store.Collections
            .OrderBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => c.Key + ": [" + string.Join(", ", c.Value.Instances
                .Select(i => i.Key + "=" + DescribeValue(i.Value))
                .OrderBy(s => s, StringComparer.Ordinal)
                .Take(20)) + (c.Value.Instances.Count > 20 ? ", ..." : "") + "]"));
    }

    private static string DescribeValue(object? value) => value switch
    {
        null => "null",
        string text => Quote(text),
        MarkdownControl markdown => "Markdown " + Quote(markdown.Markdown?.ToString()),
        { } other => other.GetType().Name
    };

    private static string Quote(string? text) =>
        text is null ? "null" : "'" + (text.Length > 120 ? text[..120] + "..." : text) + "'";

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
    {
        return base.ConfigureHost(configuration).AddLayout(layout => layout
            .WithView(nameof(EditorWithoutResult), EditorWithoutResult)
            .WithView(nameof(SliderEditor), SliderEditor)
            .WithView(nameof(EditorWithResult), EditorWithResult)
            .WithView(nameof(EditorWithDelayedResult), EditorWithDelayedResult)
            .WithView(nameof(EditorWithListFormProperties), EditorWithListFormProperties)
            .WithView(nameof(AssessmentEditor), AssessmentEditor)
            .WithView(nameof(NodeReferenceEditor), NodeReferenceEditor)
            .WithView(nameof(NodeReferenceToolbar), NodeReferenceToolbar)
            .WithView(nameof(ContentItemEditor), ContentItemEditor)
            .WithView(nameof(ContentItemToolbar), ContentItemToolbar)
            .WithView(nameof(CollectionEditor), CollectionEditor)
            .WithView(nameof(CollectionToolbar), CollectionToolbar)
            .WithView(nameof(CollectionRoundTripEditor), CollectionRoundTripEditor)
            .WithView(nameof(PathCollectionEditor), PathCollectionEditor)
            .WithView(nameof(ReadOnlyCollectionEditor), ReadOnlyCollectionEditor)
            .WithView(nameof(ReadOnlyCollectionToolbar), ReadOnlyCollectionToolbar)
        ).AddData(data => data
            .AddSource(source =>
                source.WithType<MyDimension>(type => type.WithInitialData(Dimensions))));
    }


}
