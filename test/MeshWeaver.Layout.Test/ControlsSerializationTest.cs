using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

public class ControlsSerializationTest(ITestOutputHelper output) : HubTestBase(output)
{
    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
    {
        return base.ConfigureHost(configuration).AddLayout(x => x);
    }


    private const string benchmark =
        $$$"""{"$type":"HtmlControl","data":"Hello World","moduleName":"{{{ModuleSetup.ModuleName}}}","apiVersion":"{{{ModuleSetup.ApiVersion}}}","skins":[]}""";
    [HubFact]
    public void BasicSerialization()
    {
        var host = GetHost();
        var serialized = JsonSerializer.Serialize(new HtmlControl("Hello World"), host.JsonSerializerOptions);
        serialized.Should().Be(benchmark);


    }

    /// <summary>
    /// <see cref="ButtonControl.OpenInNewTab"/> must cross the wire: the renderer decides between
    /// navigating the current tab and drawing a <c>target="_blank"</c> link from it, so a property
    /// dropped by serialization would silently send a payment page into the portal's own tab.
    /// Equality must see it too, or a diff that only flips it would never reach the client.
    /// </summary>
    [HubFact]
    public void ButtonOpenInNewTabSurvivesSerialization()
    {
        var host = GetHost();
        var button = Controls.Button("Open billing page")
            .WithNavigateToHref("https://billing.example.com/session/abc")
            .WithOpenInNewTab();

        var serialized = JsonSerializer.Serialize<UiControl>(button, host.JsonSerializerOptions);
        Output.WriteLine($"Serialized: {serialized}");
        serialized.Should().Contain("\"openInNewTab\":true");

        var deserialized = JsonSerializer.Deserialize<UiControl>(serialized, host.JsonSerializerOptions);
        var roundTripped = deserialized.Should().BeOfType<ButtonControl>().Subject;
        roundTripped.NavigateToHref.Should().Be("https://billing.example.com/session/abc");
        // An `object` property may come back as the CLR bool or as the JSON literal; the
        // renderer data-binds either, so both shapes are accepted — but it must read TRUE.
        (roundTripped.OpenInNewTab is true
            || roundTripped.OpenInNewTab is JsonElement { ValueKind: JsonValueKind.True })
            .Should().BeTrue($"OpenInNewTab came back as {roundTripped.OpenInNewTab?.GetType().Name ?? "null"}");

        var sameTab = button.WithOpenInNewTab(false);
        sameTab.Should().NotBe(button);
        Controls.Button("x").OpenInNewTab.Should().BeNull();
    }

    /// <summary>
    /// <see cref="ButtonControl.StatusPlacement"/> must cross the wire by NAME: a client that reads
    /// nothing keeps the status beside the button, so a dropped property would fail in silence.
    /// </summary>
    [HubFact]
    public void ButtonStatusPlacementSurvivesSerialization()
    {
        var host = GetHost();
        var button = Controls.Button("Approve selected").WithStatusPlacement(ButtonStatusPlacement.Below);

        var serialized = JsonSerializer.Serialize<UiControl>(button, host.JsonSerializerOptions);
        serialized.Should().Contain("\"statusPlacement\":\"Below\"");
        JsonSerializer.Deserialize<UiControl>(serialized, host.JsonSerializerOptions)
            .Should().BeOfType<ButtonControl>().Subject.StatusPlacement.Should().Be(ButtonStatusPlacement.Below);

        Controls.Button("x").StatusPlacement.Should().BeNull("an existing button says nothing and keeps its place");
    }

    /// <summary>
    /// <see cref="TextFieldControl.ColorPicker"/> must cross the wire under the name the renderers read: without it a
    /// colour choice is a plain text box (Memex#1410).
    /// </summary>
    [HubFact]
    public void TextFieldColorPickerSurvivesSerialization()
    {
        var host = GetHost();
        var field = Controls.Text("#2563eb").WithColorPicker();

        var serialized = JsonSerializer.Serialize<UiControl>(field, host.JsonSerializerOptions);
        serialized.Should().Contain("\"colorPicker\":true");
        JsonSerializer.Deserialize<UiControl>(serialized, host.JsonSerializerOptions)
            .Should().BeOfType<TextFieldControl>().Subject.ColorPicker.Should().BeTrue();

        Controls.Text("x").ColorPicker.Should().BeFalse("an ordinary text field stays one");
        field.WithColorPicker(false).ColorPicker.Should().BeFalse();
    }

    /// <summary><see cref="MeshSearchControl.ItemHref"/> must cross the wire: a client without it opens the result's own page.</summary>
    [HubFact]
    public void MeshSearchItemHrefSurvivesSerialization()
    {
        var host = GetHost();
        var search = Controls.MeshSearch.WithItemHref("/Explorer/Type/{path}");

        var serialized = JsonSerializer.Serialize<UiControl>(search, host.JsonSerializerOptions);
        serialized.Should().Contain("\"itemHref\":\"/Explorer/Type/{path}\"");
        JsonSerializer.Deserialize<UiControl>(serialized, host.JsonSerializerOptions)
            .Should().BeOfType<MeshSearchControl>().Subject.ItemHref.Should().Be("/Explorer/Type/{path}");

        Controls.MeshSearch.ItemHref.Should().BeNull();
    }

    /// <summary>The path is ONE encoded segment, so a path with separators, spaces or query characters stays a path.</summary>
    [Theory]
    [InlineData("Acme/Order", "/Explorer/Type/Acme%2FOrder")]
    [InlineData("Acme/A b?c#d&e", "/Explorer/Type/Acme%2FA%20b%3Fc%23d%26e")]
    public void MeshSearchItemHrefEncodesThePath(string path, string expected)
        => MeshSearchControl.ResolveItemHref("/Explorer/Type/{path}", path).Should().Be(expected);

    /// <summary>A template that leaves the portal, or that would send every result to one place, is refused where it is written and ignored where it is read.</summary>
    [Theory]
    [InlineData("https://example.com/{path}")]
    [InlineData("//example.com/{path}")]
    [InlineData("/\\example.com/{path}")]
    [InlineData("/\t/example.com/{path}")]
    [InlineData("javascript:alert('{path}')")]
    [InlineData("{path}")]
    [InlineData("/Explorer/Type")]
    [InlineData("")]
    public void MeshSearchItemHrefStaysInThePortal(string template)
    {
        MeshSearchControl.ResolveItemHref(template, "Acme/Order").Should().BeNull();
        Action write = () => Controls.MeshSearch.WithItemHref(template);
        write.Should().Throw<ArgumentException>();
    }

    /// <summary>No template: the result keeps its own link.</summary>
    [Fact]
    public void MeshSearchWithoutItemHrefKeepsTheResultsOwnLink()
        => MeshSearchControl.ResolveItemHref(null, "Acme/Order").Should().BeNull();

    /// <summary>
    /// <see cref="MeshSearchControl.ViewModes"/> must cross the wire by NAME, beside the columns the
    /// Table choice shows: the renderer builds its View selector from exactly this list.
    /// </summary>
    [HubFact]
    public void MeshSearchViewModesSurviveSerialization()
    {
        var host = GetHost();
        var search = Controls.MeshSearch
            .WithViewModes(MeshSearchRenderMode.Flat, MeshSearchRenderMode.Table)
            .WithColumns(new MeshSearchColumn("Name", "name"));

        var serialized = JsonSerializer.Serialize<UiControl>(search, host.JsonSerializerOptions);
        Output.WriteLine($"Serialized: {serialized}");
        serialized.Should().Contain("\"viewModes\":[\"Flat\",\"Table\"]");

        var roundTripped = JsonSerializer.Deserialize<UiControl>(serialized, host.JsonSerializerOptions)
            .Should().BeOfType<MeshSearchControl>().Subject;
        roundTripped.ViewModes.Should().Equal(MeshSearchRenderMode.Flat, MeshSearchRenderMode.Table);
        Controls.MeshSearch.ViewModes.Should().BeNull();
    }

    /// <summary>
    /// <see cref="MeshSearchColumn.ShowsNodeName"/> and <see cref="MeshSearchControl.GroupOptions"/> must
    /// cross the wire under their camelCase names — the renderer resolves names and builds its Group-by
    /// dropdown from exactly these — and a <c>false</c> must come back false.
    /// </summary>
    [HubFact]
    public void MeshSearchNodeNameColumnsAndGroupOptionsSurviveSerialization()
    {
        var host = GetHost();
        var search = Controls.MeshSearch
            .WithColumns(
                new MeshSearchColumn("Deal", "name"),
                new MeshSearchColumn("Client", "namespace") { ShowsNodeName = true })
            .WithGroupOptions(
                new MeshSearchGroupOption("Client", "namespace") { ShowsNodeName = true },
                new MeshSearchGroupOption("State", "content.state"));

        var serialized = JsonSerializer.Serialize<UiControl>(search, host.JsonSerializerOptions);
        Output.WriteLine($"Serialized: {serialized}");
        serialized.Should().Contain("\"showsNodeName\":true").And.Contain("\"groupOptions\":[");

        var roundTripped = JsonSerializer.Deserialize<UiControl>(serialized, host.JsonSerializerOptions)
            .Should().BeOfType<MeshSearchControl>().Subject;
        roundTripped.Columns!.Select(c => c.ShowsNodeName).Should().Equal(false, true);
        roundTripped.GroupOptions!.Select(o => (o.Label, o.Property, o.ShowsNodeName)).Should().Equal(
            ("Client", "namespace", true), ("State", "content.state", false));
    }

    /// <summary>
    /// #6954: a navigating chip is a <see cref="BadgeControl"/> with <c>Href</c>, <c>Tooltip</c> and
    /// <c>MaxWidth</c>. All three must cross the wire under their camelCase names — the Blazor and
    /// React renderers read exactly those — and equality must see them, or a diff that only changes
    /// where a chip points would never reach the client.
    /// </summary>
    [HubFact]
    public void BadgeHrefTooltipAndMaxWidthSurviveSerialization()
    {
        var host = GetHost();
        var badge = Controls.Badge("Qualified — awaiting the second review")
            .WithHref("/Crm/Journey/abc")
            .WithTooltip("Qualified — awaiting the second review")
            .WithMaxWidth("160px")
            .WithBackgroundColor("var(--accent-fill-rest)");

        var serialized = JsonSerializer.Serialize<UiControl>(badge, host.JsonSerializerOptions);
        Output.WriteLine($"Serialized: {serialized}");
        serialized.Should().Contain("\"href\":\"/Crm/Journey/abc\"");
        serialized.Should().Contain("\"tooltip\":");
        serialized.Should().Contain("\"maxWidth\":\"160px\"");

        var roundTripped = JsonSerializer.Deserialize<UiControl>(serialized, host.JsonSerializerOptions)
            .Should().BeOfType<BadgeControl>().Subject;
        // Not `?.`: a short-circuit would skip the assertion on exactly the null it must catch.
        (roundTripped.Href?.ToString()).Should().Be("/Crm/Journey/abc");
        (roundTripped.Tooltip?.ToString()).Should().Be("Qualified — awaiting the second review");
        (roundTripped.MaxWidth?.ToString()).Should().Be("160px");

        badge.WithHref("/Crm/Journey/other").Should().NotBe(badge,
            "a chip that points somewhere else is a different control, so the diff must reach the client");
    }

    /// <summary>A badge without <c>Href</c> stays a plain pill: none of the new fields is written.</summary>
    [HubFact]
    public void PlainBadgeCarriesNoNavigationFields()
    {
        var host = GetHost();
        var serialized = JsonSerializer.Serialize<UiControl>(Controls.Badge("Draft"), host.JsonSerializerOptions);
        serialized.Should().NotContain("\"href\"");
        serialized.Should().NotContain("\"maxWidth\"");
    }

    [HubFact]
    public void OptionCollectionSerialization()
    {
        var host = GetHost();

        // Create a collection of Option<int> objects
        var options = new List<Option>
        {
            new Option<int>(1, "One"),
            new Option<int>(2, "Two"),
            new Option<int>(3, "Three")
        };

        IReadOnlyCollection<Option> readOnlyOptions = options.AsReadOnly();

        // Serialize the collection
        var serialized = JsonSerializer.Serialize(readOnlyOptions, host.JsonSerializerOptions);
        Output.WriteLine($"Serialized: {serialized}");

        // Deserialize back to IReadOnlyCollection<Option>
        var deserialized = JsonSerializer.Deserialize<IReadOnlyCollection<Option>>(serialized, host.JsonSerializerOptions);

        // Verify the results
        deserialized.Should().NotBeNull();
        deserialized.Should().HaveCount(3);

        var deserializedList = deserialized!.ToList();
        deserializedList[0].Should().BeOfType<Option<int>>();
        deserializedList[0].Text.Should().Be("One");
        ((Option<int>)deserializedList[0]).Item.Should().Be(1);

        deserializedList[1].Should().BeOfType<Option<int>>();
        deserializedList[1].Text.Should().Be("Two");
        ((Option<int>)deserializedList[1]).Item.Should().Be(2);

        deserializedList[2].Should().BeOfType<Option<int>>();
        deserializedList[2].Text.Should().Be("Three");
        ((Option<int>)deserializedList[2]).Item.Should().Be(3);
    }

    [HubFact]
    public void OptionReadOnlyListSerialization()
    {
        var host = GetHost();

        // Create a collection of mixed Option types
        var options = new List<Option>
        {
            new Option<string>("hello", "Hello"),
            new Option<int>(42, "Forty-Two"),
            new Option<bool>(true, "True")
        };

        IReadOnlyList<Option> readOnlyList = options.AsReadOnly();

        // Serialize the list
        var serialized = JsonSerializer.Serialize(readOnlyList, host.JsonSerializerOptions);
        Output.WriteLine($"Serialized: {serialized}");

        // Deserialize back to IReadOnlyList<Option>
        var deserialized = JsonSerializer.Deserialize<IReadOnlyList<Option>>(serialized, host.JsonSerializerOptions);

        // Verify the results
        deserialized.Should().NotBeNull();
        deserialized.Should().HaveCount(3);

        deserialized![0].Should().BeOfType<Option<string>>();
        deserialized[0].Text.Should().Be("Hello");
        ((Option<string>)deserialized[0]).Item.Should().Be("hello");

        deserialized[1].Should().BeOfType<Option<int>>();
        deserialized[1].Text.Should().Be("Forty-Two");
        ((Option<int>)deserialized[1]).Item.Should().Be(42);

        deserialized[2].Should().BeOfType<Option<bool>>();
        deserialized[2].Text.Should().Be("True");
        ((Option<bool>)deserialized[2]).Item.Should().Be(true);
    }

    [HubFact]
    public void OptionEnumerableSerialization()
    {
        var host = GetHost();

        // Create an enumerable of Option objects
        var options = new[]
        {
            new Option<int>(100, "One Hundred"),
            new Option<int>(200, "Two Hundred")
        }.AsEnumerable();

        IEnumerable<Option> enumerable = options;

        // Serialize the enumerable
        var serialized = JsonSerializer.Serialize(enumerable, host.JsonSerializerOptions);
        Output.WriteLine($"Serialized: {serialized}");

        // Deserialize back to IEnumerable<Option>
        var deserialized = JsonSerializer.Deserialize<IEnumerable<Option>>(serialized, host.JsonSerializerOptions);
        // Verify the results
        deserialized.Should().NotBeNull();
        var deserializedArray = deserialized!.ToArray();
        deserializedArray.Should().HaveCount(2);

        deserializedArray[0].Should().BeOfType<Option<int>>();
        deserializedArray[0].Text.Should().Be("One Hundred");
        ((Option<int>)deserializedArray[0]).Item.Should().Be(100);

        deserializedArray[1].Should().BeOfType<Option<int>>();
        deserializedArray[1].Text.Should().Be("Two Hundred");
        ((Option<int>)deserializedArray[1]).Item.Should().Be(200);
    }

    [HubFact]
    public void SingleOptionSerialization()
    {
        var host = GetHost();

        // Create a single Option<int> object
        var option = new Option<int>(42, "Forty-Two");

        // Serialize the single option
        var serialized = JsonSerializer.Serialize(option, host.JsonSerializerOptions);
        Output.WriteLine($"Single Option Serialized: {serialized}");

        // Deserialize back to Option
        var deserialized = JsonSerializer.Deserialize<Option>(serialized, host.JsonSerializerOptions);

        // Verify the results
        deserialized.Should().NotBeNull();
        deserialized.Should().BeOfType<Option<int>>();
        deserialized!.Text.Should().Be("Forty-Two");
        ((Option<int>)deserialized).Item.Should().Be(42);
    }
}
