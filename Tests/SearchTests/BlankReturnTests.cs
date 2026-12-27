using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class BlankReturnTests
{
    [Fact]
    public void EscapeSkipsSleepingPinsWithoutClosingTheLastAvailableTab()
    {
        var blank = new Tab();
        var space = new Workspace { Tabs = [blank], ActiveId = blank.Id };
        var browser = new Browser(new WindowSession { Spaces = [space], SpaceId = space.Id }, new Preferences());
        Assert.Null(browser.EscapeDestination());
        var pin = new Tab { Pinned = true, Url = "https://pin.test/", PutDown = true, Waiting = false };
        var shared = new Tab { SharedPinUrl = "https://shared.test/", Url = "https://shared.test/", Waiting = true };
        space.Tabs.AddRange([pin, shared]);
        Assert.Null(browser.EscapeDestination());
        var older = new Tab { Url = "https://older.test/", LastUsed = DateTimeOffset.UtcNow.AddHours(-2) };
        var recent = new Tab { Url = "https://recent.test/", LastUsed = DateTimeOffset.UtcNow.AddHours(-1) };
        space.Tabs.AddRange([recent, older]);
        Assert.Same(recent, browser.EscapeDestination());
        pin.PutDown = false;
        pin.Suspended = true;
        Assert.Same(recent, browser.EscapeDestination());
        pin.Suspended = false;
        Assert.Same(pin, browser.EscapeDestination());
        blank.Draft = "unfinished";
        Assert.Null(browser.EscapeDestination());
    }
}
