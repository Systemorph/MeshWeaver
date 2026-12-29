using System.Text.Json;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// The theme control reaches its renderer as JSON: the light/dark button must arrive as asked for, and a
/// control written before the button existed must still be the whole panel.
/// </summary>
public class AppearanceControlSerializationTest(ITestOutputHelper output) : HubTestBase(output)
{
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutTypes();

    private AppearanceControl Read(string json) => JsonSerializer
        .Deserialize<UiControl>(json, GetClient().JsonSerializerOptions)
        .Should().BeOfType<AppearanceControl>().Subject;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToggleOnly_SurvivesTheWire(bool toggleOnly)
    {
        var json = JsonSerializer.Serialize<UiControl>(
            new AppearanceControl().WithToggleOnly(toggleOnly), GetClient().JsonSerializerOptions);

        Read(json).ToggleOnly.Should().Be(toggleOnly);
    }

    [Fact]
    public void AControlWithoutTheProperty_IsTheWholePanel()
        => Read("""{"$type":"AppearanceControl"}""").ToggleOnly.Should().BeFalse();
}
