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

    [Theory]
    [InlineData(10, 7, ExtensionCardEdge.Right, 5, 37)]
    [InlineData(614, 7, ExtensionCardEdge.Left, 445, 37)]
    [InlineData(10, 367, ExtensionCardEdge.Right, 5, 213)]
    [InlineData(614, 367, ExtensionCardEdge.Left, 445, 213)]
    [InlineData(10, 26, ExtensionCardEdge.Right, 40, 5)]
    [InlineData(10, 25, ExtensionCardEdge.Right, 5, 55)]
    public void PopoverTurnsWhenTheSafeAttachmentWouldMissTheButton(
        double x, double y, ExtensionCardEdge edge, double left, double top)
    {
        Assert.Equal((left, top), ExtensionCardPlacement.At(650, 400, 200, 150, new ExtensionCell(x, y, 26, 26), edge));
    }

    [Fact]
    public void PopoverKeepsItsSideWhenThereIsNoVerticalRoom()
    {
        var anchor = new ExtensionCell(10, 7, 26, 26);
        Assert.Equal((40d, 5d), ExtensionCardPlacement.At(650, 100, 200, 90, anchor, ExtensionCardEdge.Right));
        Assert.Equal((40d, 5d), ExtensionCardPlacement.At(650, 400, 200, 385, anchor, ExtensionCardEdge.Right));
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
    [InlineData(16, "action-16.png", "action-24.png", "action-32.png")]
    [InlineData(20, "action-24.png", "action-32.png", "action-16.png")]
    [InlineData(32, "action-32.png", "action-24.png", "action-16.png")]
    [InlineData(48, "action-32.png", "action-24.png", "action-16.png")]
    public void ActionIconVariantsFollowTheDisplaySize(int pixels, string first, string second, string third)
    {
        Assert.Equal([first, second, third, "package.png"], ExtensionEntry.IconPaths("""
            { "action": { "default_icon": { "16": "action-16.png", "24": "action-24.png", "32": "action-32.png" } },
              "icons": { "32": "package.png" } }
            """, pixels));
    }

    [Fact]
    public void SidePanelArtworkUsesThePackageIcon()
    {
        Assert.Equal(["package-16.png", "package-32.png"], ExtensionEntry.IconPaths("""
            { "action": { "default_icon": "action.png" },
              "icons": { "16": "package-16.png", "32": "package-32.png" } }
            """, 14, actionArtwork: false));
        Assert.Empty(ExtensionEntry.IconPaths("""{ "action": { "default_icon": "action.png" } }""", 14, actionArtwork: false));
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
