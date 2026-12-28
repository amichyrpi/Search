using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SpaceWashTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(int.MaxValue)]
    public void MissingAndUnknownColoursLeaveTheWindowUntinted(int index)
    {
        var space = new Workspace { Color = SpacePalette.Colour(index), Strength = SpaceStrength.Bold };
        var browser = new Browser(new WindowSession { Spaces = [space], SpaceId = space.Id }, new Preferences { UsesSpaces = true });
        Assert.Null(browser.WashSpace());
    }

    [Fact]
    public void EveryColourHasAFaintWashWithMoreColourInDarkMode()
    {
        var space = new Workspace();
        var browser = new Browser(new WindowSession { Spaces = [space], SpaceId = space.Id }, new Preferences { UsesSpaces = true });
        for (var index = 1; index < SpacePalette.Names.Length; index++)
        {
            space.Color = SpacePalette.Colour(index);
            var active = Assert.IsType<Workspace>(browser.WashSpace());
            Assert.Equal(index, SpacePalette.Index(active.Color));
            Assert.Equal(.07, active.Strength.Opacity(false));
            Assert.Equal(.11, active.Strength.Opacity(true));
            Assert.True(active.Strength.Opacity(true) > active.Strength.Opacity(false));
            Assert.InRange(active.Strength.Opacity(true), 0, .15);
        }
    }

    [Fact]
    public void OnlyTheSpaceCurrentlyShownCanTintTheWindow()
    {
        var first = new Workspace();
        var second = new Workspace { Color = SpacePalette.Colour(2) };
        var prefs = new Preferences { UsesSpaces = true };
        var session = new WindowSession { Spaces = [first, second], SpaceId = first.Id };
        var browser = new Browser(session, prefs);
        browser.Restore();
        Assert.Null(browser.WashSpace());
        browser.SwitchSpace(second);
        Assert.Equal(2, SpacePalette.Index(browser.WashSpace()!.Color));
        second.Color = SpacePalette.Colour(4);
        Assert.Equal(4, SpacePalette.Index(browser.WashSpace()!.Color));
        second.Color = SpacePalette.Colour(0);
        Assert.Null(browser.WashSpace());
        second.Color = SpacePalette.Colour(4);
        Assert.Null(browser.WashSpace(makingSpace: true));
        Assert.Same(second, browser.WashSpace());
        prefs.UsesSpaces = false;
        Assert.Null(browser.WashSpace());
        prefs.UsesSpaces = true;
        Assert.Same(second, browser.WashSpace());
        browser.SwitchSpace(first);
        Assert.Null(browser.WashSpace());
    }

    [Fact]
    public void GradientsFollowTheSameVisibilityRulesWithoutLosingTheirStoredLook()
    {
        var gradient = SpaceGradient.Presets["Lagoon"];
        var space = new Workspace { Gradient = gradient };
        var prefs = new Preferences { UsesSpaces = true };
        var session = new WindowSession { Spaces = [space], SpaceId = space.Id };
        var browser = new Browser(session, prefs);
        Assert.Same(gradient, browser.WashSpace()!.Gradient);
        Assert.Null(browser.WashSpace(makingSpace: true));
        prefs.UsesSpaces = false;
        Assert.Null(browser.WashSpace());
        prefs.UsesSpaces = true;
        session.PrivateWindow = true;
        Assert.Null(browser.WashSpace());
        session.PrivateWindow = false;
        Assert.Same(gradient, browser.WashSpace()!.Gradient);
        space.Gradient = new SpaceGradient(["#abcabc", "invalid"]);
        Assert.Null(browser.WashSpace());
    }
}
