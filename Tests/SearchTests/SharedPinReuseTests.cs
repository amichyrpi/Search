using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SharedPinReuseTests
{
    [Fact]
    public void ThePlayingDocumentFollowsItsSelectedSlotAndLeavesAnUnopenedPinAtHome()
    {
        const string home = "https://player.example/home";
        const string watch = "https://player.example/watch";
        var pin = new Tab
        {
            Url = watch, SharedPinUrl = home, Name = "Music", PinTitle = "Player", Title = "Current video",
            PinLetter = "M", PinnedAsRow = true, Waiting = false, ScrollY = 180, PlayingAudio = true
        };
        var first = new Workspace { Tabs = [pin], ActiveId = pin.Id };
        var other = new Tab { Url = "https://other.example/" };
        var second = new Workspace { Tabs = [other], ActiveId = other.Id };
        var browser = new Browser(new WindowSession { SpaceId = first.Id, Spaces = [first, second] },
            new() { UsesSpaces = true, PinsSameTab = true, FloatsOnLeave = true });
        browser.Restore(resetPins: false);
        var displaced = new List<Tab>();
        browser.SharedPinDisplaced += displaced.Add;
        browser.SwitchSpace(second);
        Assert.Same(other, browser.Active);
        Assert.Contains(pin, second.Tabs);
        var atHome = Assert.Single(first.Tabs);
        Assert.Same(atHome, first.Active);
        Assert.True(atHome.Waiting && atHome.PinnedAsRow && !atHome.PlayingAudio);
        Assert.Equal((home, "Music", "Player", "M"), (atHome.Url, atHome.Name, atHome.Title, atHome.PinLetter));
        Assert.Equal(0, atHome.ScrollY);

        browser.Select(pin);
        foreach (var destination in new[] { first, second, first })
        {
            browser.SwitchSpace(destination);
            Assert.Same(pin, browser.Active);
            Assert.Equal([pin.Id], destination.Panes);
            Assert.Same(pin, Assert.Single(destination.Tabs, tab => tab.IsPin));
            Assert.True(pin.PlayingAudio && !pin.Waiting && !pin.Suspended);
            Assert.Equal((watch, "Current video", 180d), (pin.Url, pin.Title, pin.ScrollY));
            Assert.Empty(displaced);
        }
    }
}
