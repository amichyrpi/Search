using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TabTearOffTests
{
    private static Browser Row(params Tab[] tabs)
    {
        var space = new Workspace { Tabs = tabs.ToList(), ActiveId = tabs[0].Id };
        var browser = new Browser(new WindowSession { Spaces = [space], SpaceId = space.Id }, Preferences.FreshInstall());
        browser.Restore();
        return browser;
    }

    [Fact]
    public void LastPageCanMoveToANewWindow()
    {
        var page = new Tab { Url = "https://example.test/" };
        var browser = Row(page);
        Assert.Single(browser.DrawnTabs);
        Assert.True(browser.CanTearOff([page], existingWindow: false));
    }

    [Theory]
    [InlineData("")]
    [InlineData("an unfinished search")]
    public void LastBlankTabCanOnlyMoveToAnExistingWindow(string draft)
    {
        var blank = new Tab { Url = Address.Blank, Draft = draft };
        var browser = Row(blank);
        Assert.False(browser.CanTearOff([blank], existingWindow: false));
        Assert.True(browser.CanTearOff([blank], existingWindow: true));
    }

    [Fact]
    public void EveryTabPickedCanGoWhenOneIsAPage()
    {
        var page = new Tab { Url = "https://example.test/" };
        var blank = new Tab { Url = Address.Blank };
        var browser = Row(page, blank);
        Assert.True(browser.CanTearOff([page, blank], existingWindow: false));
        Assert.True(browser.CanTearOff([blank], existingWindow: false));
        page.Url = Address.Blank;
        Assert.False(browser.CanTearOff([page, blank], existingWindow: false));
    }

    [Fact]
    public void AHiddenPinDoesNotCountAsAnotherVisibleTab()
    {
        var pin = new Tab { Url = "https://example.test/", Pinned = true };
        var blank = new Tab { Url = Address.Blank };
        var browser = Row(blank, pin);
        Assert.True(browser.CanTearOff([blank], existingWindow: false));
        browser.Session.Pinless = true;
        Assert.False(browser.CanTearOff([blank], existingWindow: false));
    }
}
