using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class BlankAheadTests
{
    [Fact]
    public void AnUnclaimedBlankStaysOutOfTheSessionUntilTheSameTabLands()
    {
        var home = new Workspace();
        var other = new Workspace();
        var saved = new WindowSession { Spaces = [home, other], SpaceId = home.Id };
        var browser = new Browser(saved, new Preferences { UsesSpaces = true });
        browser.Restore();
        var previous = browser.Active;
        var first = browser.ArrivingTab(other);
        Assert.Equal(Address.Blank, first?.Url);
        Assert.Same(first, browser.ArrivingTab(other));
        Assert.Same(previous, browser.Active);
        Assert.Empty(saved.Snapshot().Spaces[1].Tabs);
        browser.SwitchSpace(other);
        Assert.Same(first, browser.Active);
        Assert.Same(first, Assert.Single(other.Tabs));
        other.Tabs.Clear();
        other.ActiveId = null;
        Assert.NotSame(first, browser.ArrivingTab(other));
    }

    [Fact]
    public void ARemovedSpaceOnlyLosesItsOwnPreviewAndANewActivePageWins()
    {
        var gone = new Workspace();
        var kept = new Workspace();
        var session = new WindowSession { Spaces = [new Workspace(), gone, kept] };
        var browser = new Browser(session, new Preferences { UsesSpaces = true });
        browser.Restore();
        var preview = browser.ArrivingTab(kept);
        var removed = browser.ArrivingTab(gone);
        session.Spaces.Remove(gone);
        Assert.Null(browser.ArrivingTab(gone));
        Assert.Same(preview, browser.ArrivingTab(kept));
        session.Spaces.Add(gone);
        Assert.NotSame(removed, browser.ArrivingTab(gone));
        var settings = new Tab { Url = Address.Settings };
        kept.Tabs.Add(settings);
        kept.ActiveId = settings.Id;
        Assert.Same(settings, browser.ArrivingTab(kept));
        browser.SwitchSpace(kept);
        Assert.Same(settings, browser.Active);
        Assert.Single(kept.Tabs);
    }
}
