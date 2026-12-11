using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reactive.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataBinding;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// MeshWeaver#8831: the generated edit form gave a free-text <see cref="TextFieldControl"/> to a property
/// whose value is a JSON OBJECT (on the portal: the <c>Composer</c> record every portal-started thread carries).
/// The Blazor TextFieldView is a string-typed input, so binding it to an object throws
/// <c>JsonException: The JSON value could not be converted to System.String</c> from
/// <c>FormComponentBase.ConversionToValue</c> ("Error setting node-bound property value in Area Edit/2/1/12/2"),
/// and with <c>Immediate = true</c> the first keystroke would overwrite the object with a string.
///
/// <para>
/// The cause is in <c>EditorExtensions.BuildEditControl</c>: after the branches for attributes, enums, numbers,
/// dates, booleans and collections (#777, #4284) the final <c>else</c> builds a <see cref="TextFieldControl"/>
/// for EVERY remaining property type — a record or class included. The rule pinned here: a property whose
/// value is an object is never given an editable text box; it is shown read-only, as a collection is (#777).
/// A string property keeps its text box (the regression twin).
/// </para>
/// </summary>
[Collection("ObjectValuedPropertyEditTests")]
public class ObjectValuedPropertyEditTest(ITestOutputHelper output) : HubTestBase(output)
{
    /// <summary>The shape of a thread's Composer: a nested record, serialized as a JSON object.</summary>
    public record ComposerSettings
    {
        public string Agent { get; init; } = string.Empty;
        public string Model { get; init; } = string.Empty;
    }

    public record ThreadLikeEntity
    {
        [Display(Name = "Title")]
        public string Title { get; init; } = string.Empty;

        [Display(Name = "Composer")]
        public ComposerSettings? Composer { get; init; }
    }

    private static ThreadLikeEntity TestData => new()
    {
        Title = "A chat",
        Composer = new ComposerSettings { Agent = "Researcher", Model = "some-model" }
    };

    private const string DataId = "object_valued_property_test";
    private const string FormView = nameof(FormView);

    private static readonly IReadOnlyList<string> FormProperties =
    [
        nameof(ThreadLikeEntity.Title),
        nameof(ThreadLikeEntity.Composer),
    ];

    private UiControl FormViewDefinition(LayoutAreaHost host, RenderingContext ctx)
    {
        host.UpdateData(DataId, TestData);

        var form = Controls.Stack.WithWidth("100%");
        foreach (var name in FormProperties)
        {
            var property = typeof(ThreadLikeEntity).GetProperty(name)
                ?? throw new InvalidOperationException($"{nameof(ThreadLikeEntity)} has no property {name}");
            // isToggleable: false — the form stays in edit mode, as the node Edit page's property grid does.
            form = form.WithView(host.Hub.ServiceProvider.MapToToggleableControl(
                property, DataId, canEdit: true, host, isToggleable: false));
        }

        return form;
    }

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
    {
        return base.ConfigureHost(configuration)
            .AddLayout(layout => layout.WithView(FormView, FormViewDefinition));
    }

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
    {
        return base.ConfigureClient(configuration).AddLayoutClient();
    }

    /// <summary>
    /// Renders the form and returns the EDIT control of the named property: the reactive view
    /// (second area) of that property's Label + view cell.
    /// </summary>
    private async Task<UiControl?> EditControlOf(string propertyName)
    {
        var cellIndex = FormProperties.ToList().IndexOf(propertyName);
        cellIndex.Should().BeGreaterThanOrEqualTo(0);

        var client = GetClient();
        var stream = client.GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(FormView));

        var form = await stream.GetControlStream(FormView)
            .Should().Within(10.Seconds()).Match(x => x is not null);
        var cellAreaId = form.Should().BeOfType<StackControl>().Subject
            .Areas.Skip(cellIndex).First().Area.ToString()
            ?? throw new InvalidOperationException($"Cell {cellIndex} of the form has no area id");

        var cell = await stream.GetControlStream(cellAreaId)
            .Should().Within(5.Seconds()).Match(x => x is not null);
        var reactiveAreaId = cell.Should().BeOfType<StackControl>().Subject
            .Areas.Skip(1).First().Area.ToString()
            ?? throw new InvalidOperationException("The reactive view of the cell has no area id");

        return await stream.GetControlStream(reactiveAreaId)
            .Should().Within(5.Seconds()).Match(x => x is not null);
    }

    /// <summary>
    /// Regression twin (green on main): a string property is still edited in a text box.
    /// </summary>
    [Fact]
    public async Task StringProperty_IsStillEditedInATextBox()
    {
        var control = await EditControlOf(nameof(ThreadLikeEntity.Title));

        control.Should().BeOfType<TextFieldControl>();
    }

    /// <summary>
    /// The reproducing test (MeshWeaver#8831): a property whose value is a JSON object must not be
    /// given an editable free-text box. On main the final <c>else</c> of BuildEditControl returns a
    /// <see cref="TextFieldControl"/> here — the control whose string conversion throws the logged JsonException.
    /// </summary>
    [Fact]
    public async Task ObjectValuedProperty_IsNotOfferedAFreeTextBox()
    {
        var control = await EditControlOf(nameof(ThreadLikeEntity.Composer));

        control.Should().NotBeOfType<TextFieldControl>(
            "a string-typed text box over a JSON object throws JsonException on bind, and one keystroke would overwrite the object with a string");
        control.Should().BeOfType<LabelControl>(
            "an object-valued property is shown read-only, as a collection is (#777)");
    }
}