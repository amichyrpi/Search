using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class LooseRowTests
{
    [Fact]
    public void LooseRowsTrackMembershipVisibilityAndTheFirstMemberOfEachSplit()
    {
        var prefs = new Preferences { TabKeyPins = TabKeyPins.None };
        var reading = new TabGroup { Name = "Reading", Collapsed = true };
        var first = new Tab { Url = "https://first.example/" };
        var tab = new Tab { Url = "https://reading.example/" };
        var pin = new Tab { Url = "https://kept.example/", Pinned = true };
        var shared = new Tab { Url = "https://all.example/", SharedPinUrl = "https://all.example/" };
        var space = new Workspace { Groups = [reading], Tabs = [pin, first, shared, tab], ActiveId = first.Id };
        var browser = new Browser(new WindowSession { SpaceId = space.Id, Spaces = [space] }, prefs);
        void Expected(params Tab[] rows)
        {
            Assert.Equal(rows, browser.LooseRow);
            Assert.Equal(rows, browser.NumberedTabs().Where(target => !target.Page.IsPin && !target.Folded)
                .Select(target => target.Page));
        }
        Expected(first, tab);
        tab.GroupId = reading.Id;
        Expected(first);
        Assert.Null(browser.StepTab(1));
        prefs.UsesTabGroups = false;
        Expected(first, tab);
        Assert.Same(tab, browser.StepTab(1));
        Assert.DoesNotContain(tab, browser.Closing(TabCloseAction.Clear));
        Assert.Equal(reading.Id, tab.GroupId);
        Assert.True(JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!.UsesTabGroups);
        prefs.UsesTabGroups = true;
        Expected(first);
        tab.GroupId = Guid.NewGuid();
        Expected(first, tab);
        Assert.Contains(tab, browser.Closing(TabCloseAction.Clear));
        var other = browser.Open("https://second.example/");
        Assert.True(browser.PairTabs(tab, other));
        Assert.Equal(2, space.Panes.Count);
        Expected(first, tab);
        Assert.Contains(other, browser.Closing(TabCloseAction.Clear));
        Assert.True(browser.SeparateSplit(tab));
        Expected(first, tab, other);
    }
}
