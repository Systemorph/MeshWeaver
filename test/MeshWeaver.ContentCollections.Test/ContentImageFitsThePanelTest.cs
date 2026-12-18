using MeshWeaver.Layout;
using Xunit;

namespace MeshWeaver.ContentCollections.Test;

/// <summary>
/// An uploaded picture opened from the file browser is drawn inside the panel, not at its natural
/// size: a phone screenshot at the column's width is several screens tall, and the reader had to
/// scroll to see it (MeshWeaver.Plugins#7190). The control is bounded in BOTH directions and keeps
/// its natural aspect inside the bounds.
/// </summary>
public class ContentImageFitsThePanelTest
{
    [Fact]
    public void AContentPicture_IsBoundedInWidthAndHeight()
    {
        var image = ContentLayoutArea.ContentImage("data:image/png;base64,AA==", "tall.png");

        Assert.Equal("100%", image.MaxWidth);
        Assert.Equal(ContentLayoutArea.ContentImageMaxHeight, image.MaxHeight);
        Assert.EndsWith("vh", ContentLayoutArea.ContentImageMaxHeight);
        Assert.Equal("tall.png", image.Alt);
    }
}
