using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionControlsTests
{
    [Fact]
    public void HeaderPopupsHangBelowAndFlipAboveWhenTheyWouldClip()
    {
        var anchor = new ExtensionCell(30, 40, 26, 26);
        Assert.Equal((30d, 70d), ExtensionCardPlacement.At(650, 400, 200, 150, anchor, ExtensionCardEdge.Below));
        Assert.Equal((30d, 176d), ExtensionCardPlacement.At(650, 400, 200, 150, anchor with { Y = 330 }, ExtensionCardEdge.Below));
    }

    [Fact]
    public void FooterPopupsOpenTowardThePageAndStayInsideTheWindow()
    {
        var left = new ExtensionCell(30, 330, 26, 26);
        var right = left with { X = 590 };
        Assert.Equal((60d, 245d), ExtensionCardPlacement.At(650, 400, 200, 150, left, ExtensionCardEdge.Right));
        Assert.Equal((386d, 245d), ExtensionCardPlacement.At(650, 400, 200, 150, right, ExtensionCardEdge.Left));
        Assert.Equal((225d, 33d), ExtensionCardPlacement.At(650, 400, 200, 150, null, ExtensionCardEdge.Below));
    }

    [Fact]
    public void ActionIconsPreferAHighResolutionSourceAndFallBackToManifestIcons()
    {
        Assert.Equal(["32.png", "128.png", "16.png", "old.png", "extension.png"], ExtensionEntry.IconPaths("""
            { "action": { "default_icon": { "16": "16.png", "128": "128.png", "32": "32.png", "broken": "x.png" } },
              "browser_action": { "default_icon": "old.png" }, "icons": { "16": "extension.png" } }
            """));
        Assert.Equal(["icons", "32.png"], Assert.IsType<string[]>(ExtensionEntry.IconParts("/icons/32.png")));
    }

    [Theory]
    [InlineData("../icon.png")]
    [InlineData("icons/../icon.png")]
    [InlineData("//server/icon.png")]
    [InlineData("https://example.test/icon.png")]
    [InlineData("C:/icon.png")]
    [InlineData("icons\\icon.png")]
    [InlineData("local.png:stream")]
    [InlineData("icons/.. /icon.png")]
    public void IconLookupsStayInTheExtensionFolder(string path) => Assert.Null(ExtensionEntry.IconParts(path));
}
