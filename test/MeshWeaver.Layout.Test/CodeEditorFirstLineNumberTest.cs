using System;
using System.Text.Json;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// <see cref="CodeEditorControl.FirstLineNumber"/>: an excerpt numbers its gutter from where it stands in
/// its source. The renderers read the camelCase wire name <c>firstLineNumber</c>, so the option is
/// asserted on the wire as well as on the record; a number below 1 is refused at the builder.
/// </summary>
public class CodeEditorFirstLineNumberTest(ITestOutputHelper output) : HubTestBase(output)
{
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutTypes();

    [Fact]
    public void FirstLineNumber_RoundTripsUnderItsWireName()
    {
        var client = GetClient();
        var control = new CodeEditorControl().WithValue(".Move(Bind)\n    .Requires(R)").WithLineNumbers(true).WithFirstLineNumber(104);

        var serialized = JsonSerializer.Serialize<UiControl>(control, client.JsonSerializerOptions);

        using (var doc = JsonDocument.Parse(serialized))
            doc.RootElement.GetProperty("firstLineNumber").GetInt32().Should().Be(104, "the renderers read this exact name");

        var editor = JsonSerializer.Deserialize<UiControl>(serialized, client.JsonSerializerOptions)
            .Should().BeOfType<CodeEditorControl>().Subject;
        $"{editor.FirstLineNumber}".Should().Be("104", "the number comes back as it was sent");
    }

    [Fact]
    public void FirstLineNumber_IsUnsetByDefault()
    {
        var client = GetClient();
        var serialized = JsonSerializer.Serialize<UiControl>(new CodeEditorControl().WithValue("x"), client.JsonSerializerOptions);

        JsonSerializer.Deserialize<UiControl>(serialized, client.JsonSerializerOptions)
            .Should().BeOfType<CodeEditorControl>().Subject
            .FirstLineNumber.Should().BeNull("without the option the gutter starts at 1, as it always has");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void FirstLineNumber_BelowOne_IsRefused(int firstLine)
    {
        Action build = () => new CodeEditorControl().WithFirstLineNumber(firstLine);
        build.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void FirstLineNumber_One_IsAccepted()
        => new CodeEditorControl().WithFirstLineNumber(1).FirstLineNumber.Should().Be(1);
}
