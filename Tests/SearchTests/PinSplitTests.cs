using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class PinSplitTests
{
    [Fact]
    public void PinningEitherPaneMakesOneSquareAndUnpinningKeepsTheSavedSplit()
    {
        var (browser, tabs) = Open();
        var (left, right) = (tabs[1], tabs[2]);
        Assert.False(browser.CanPinSplit(left));
        Assert.True(browser.PairTabs(left, right));
        Assert.True(browser.CanPinSplit(right));
        Assert.True(browser.SetPins([right], pinned: true));

        Assert.Equal([left, right], browser.Space.Tabs.Take(2));
        Assert.Equal([left, right], browser.PinUnit(right));
        Assert.All(browser.PinUnit(left), tab => Assert.True(tab.Pinned && !tab.PinnedAsRow));
        Assert.Same(left, Assert.Single(browser.TabKeyOrder(), tab => tab.IsPin));
        Assert.False(browser.CanPinSplit(left));

        browser.Select(tabs[0]);
        browser.PutDownPin(right);
        Assert.Same(tabs[0], browser.Active);
        Assert.All(browser.PinUnit(left), tab => Assert.True(tab.PutDown));
        var saved = JsonSerializer.Deserialize<WindowSession>(JsonSerializer.Serialize(browser.Session.Snapshot()))!;
        var reopened = new Browser(saved, new Preferences());
        reopened.Restore();
        var restoredLeft = reopened.Space.Tabs.Single(tab => tab.Id == left.Id);
        Assert.Equal([left.Id, right.Id], reopened.PinUnit(restoredLeft).Select(tab => tab.Id));

        Assert.True(browser.SetPins([right], pinned: false));
        Assert.DoesNotContain(browser.Space.Tabs, tab => tab.IsPin);
        Assert.Equal([left.Id, right.Id], Assert.Single(browser.Space.Snapshot().Splits));
    }

    [Fact]
    public void TwoPickedPinsMergeWithoutCreatingOrReplacingTabs()
    {
        var (browser, tabs) = Open();
        Assert.True(browser.SetPins([tabs[0]], pinned: true));
        Assert.True(browser.SetPins([tabs[1]], pinned: true, listed: true));
        var pinIds = tabs.Take(2).Select(PinId).ToArray();
        Assert.Single(browser.PinUnit(tabs[0]));
        browser.Select(tabs[0]);
        browser.ExtendSelection(tabs[1], range: false);
        Assert.True(browser.Selection.SetEquals([tabs[0].Id, tabs[1].Id]));

        Assert.True(browser.SplitSelection());

        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Equal(tabs.Take(2), browser.PinUnit(tabs[1]));
        Assert.Equal(pinIds, browser.PinUnit(tabs[0]).Select(PinId));
        Assert.All(browser.PinUnit(tabs[0]), tab => Assert.True(tab.Pinned && !tab.PinnedAsRow));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWholePinnedSplitChangesDisplayAndMovesByEitherPane(bool internalPage)
    {
        var (browser, tabs) = Open();
        if (internalPage) tabs[1].Url = Address.Settings;
        Assert.True(browser.PairTabs(tabs[0], tabs[1]));
        Assert.True(browser.SetPins([tabs[0]], pinned: true));
        Assert.True(browser.SetPins([tabs[2]], pinned: true));
        Assert.Equal([tabs[0], tabs[2]], browser.TabKeyOrder().Where(tab => tab.IsPin));

        Assert.True(browser.ChangePinDisplay(tabs[0], listed: true));
        Assert.All(browser.PinUnit(tabs[1]), tab => Assert.True(tab.PinnedAsRow));
        Assert.Equal([tabs[2], tabs[0], tabs[1]], browser.Space.Tabs.Take(3));
        Assert.False(browser.CanFilePinRows([tabs[1]]));
        Assert.True(browser.ChangePinDisplay(tabs[1], listed: false));
        Assert.All(browser.PinUnit(tabs[0]), tab => Assert.False(tab.PinnedAsRow));
        Assert.Equal([tabs[2], tabs[0], tabs[1]], browser.Space.Tabs.Take(3));
        Assert.True(browser.DropTab(tabs[1], DropZone.Squares, 0));
        Assert.Equal(tabs.Take(3), browser.Space.Tabs.Take(3));
        Assert.True(browser.DropTab(tabs[0], DropZone.Squares, 1));
        Assert.Equal([tabs[2], tabs[0], tabs[1]], browser.Space.Tabs.Take(3));

        Assert.True(browser.DropTab(tabs[1], DropZone.Loose, 0));
        Assert.False(tabs[0].IsPin);
        Assert.False(tabs[1].IsPin);
        Assert.True(tabs[2].IsPin);
        Assert.Equal([tabs[0].Id, tabs[1].Id], Assert.Single(browser.Space.Splits));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UsingAPinsPageInASplitKeepsItsSleepingReplacementAtHome(bool waiting)
    {
        var (browser, tabs) = Open();
        var pin = tabs[1];
        var folder = new TabGroup { PinFolder = true };
        browser.Space.Groups.Add(folder);
        Assert.True(browser.SetPins([tabs[0], pin], pinned: true, listed: true));
        pin.PinLetter = "T";
        pin.Name = "kept";
        pin.GroupId = folder.Id;
        pin.Waiting = waiting;
        if (waiting) pin.LivePinId = null;
        var home = pin.Url;
        pin.Url += "elsewhere";
        var pinIds = browser.Space.Tabs.Where(tab => tab.Pinned).Select(PinId).ToArray();

        Assert.True(browser.DropOnPane(tabs[2], pin, SplitEdge.Right));

        Assert.Equal([pin.Id, tabs[2].Id], Assert.Single(browser.Space.Splits));
        Assert.False(pin.IsPin);
        Assert.Null(pin.GroupId);
        Assert.Equal(home + "elsewhere", pin.Url);
        var pins = browser.Space.Tabs.Where(tab => tab.Pinned).ToArray();
        Assert.Equal(pinIds, pins.Select(PinId));
        var replacement = pins[1];
        Assert.NotSame(pin, replacement);
        Assert.Equal(home, replacement.PinHome);
        Assert.Equal(home, replacement.Url);
        Assert.Equal("T", replacement.PinLetter);
        Assert.Equal("kept", replacement.Name);
        Assert.Equal(folder.Id, replacement.GroupId);
        Assert.True(replacement.PinnedAsRow && replacement.Waiting);
        Assert.DoesNotContain(browser.Space.Splits, split => split.Contains(replacement.Id));
        Assert.True(browser.SetPins([pin], pinned: true));
        Assert.NotEqual(PinId(replacement), PinId(pin));
    }

    [Fact]
    public void StartingASplitOnALocalPinKeepsItsOriginalPageAndPinIdentity()
    {
        var (browser, tabs) = Open();
        var pin = tabs[0];
        Assert.True(browser.SetPins([pin], pinned: true));
        var id = PinId(pin);
        browser.Select(pin);

        Assert.True(browser.SplitWithNewTab(pin));

        Assert.Equal([pin.Id, browser.Active!.Id], browser.Space.Panes);
        Assert.Equal(Address.Blank, browser.Active.Url);
        Assert.False(pin.IsPin);
        var replacement = Assert.Single(browser.Space.Tabs, tab => tab.IsPin);
        Assert.Same(replacement, browser.Space.Tabs[0]);
        Assert.Equal(id, PinId(replacement));
        Assert.True(replacement.Waiting);
        Assert.NotNull(browser.UndoSplitEdit());
        Assert.Equal(id, PinId(pin));
        Assert.True(pin.IsPin);
    }

    [Fact]
    public void ALinkBesideAPinnedPaneKeepsTheOriginalPinnedSplitIntact()
    {
        var (browser, tabs) = Open();
        var pin = tabs[0];
        Assert.True(browser.PairTabs(pin, tabs[1]));
        Assert.True(browser.SetPins([pin], pinned: true));
        Assert.True(browser.ResizeSplit([.7, .3]));
        var shares = browser.Space.ShapeFor(browser.Space.Panes).Along;
        var id = PinId(pin);

        Assert.True(browser.PairTabs(pin, tabs[2], beside: true));

        var replacement = browser.Space.Tabs[0];
        Assert.NotSame(pin, replacement);
        Assert.False(pin.IsPin);
        Assert.Equal(id, PinId(replacement));
        Assert.Equal([replacement, tabs[1]], browser.PinUnit(tabs[1]));
        Assert.Equal(shares, browser.Space.ShapeFor([replacement.Id, tabs[1].Id]).Along);
        Assert.Equal([pin.Id, tabs[2].Id], browser.Space.Panes);
    }

    private static Guid PinId(Tab tab) => tab.LivePinId ?? tab.Id;

    private static (Browser Browser, Tab[] Tabs) Open()
    {
        var tabs = new[] { "one", "two", "three", "four" }
            .Select(name => new Tab { Url = $"https://{name}.example/", Title = name }).ToArray();
        var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[0].Id };
        var browser = new Browser(new WindowSession { SpaceId = space.Id, Spaces = [space] },
            new Preferences { Layout = TabLayout.Sidebar, ListPins = true, PinFolders = true });
        browser.Restore();
        return (browser, tabs);
    }
}
