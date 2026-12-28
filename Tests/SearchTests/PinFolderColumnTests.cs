using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class PinFolderColumnTests
{
    private static (Browser Browser, Tab[] Pins, TabGroup Folder) Example(bool keepsOpen = false)
    {
        var browser = new Browser(new WindowSession(), new()
        {
            Layout = TabLayout.Sidebar, ListPins = true, PinFolders = true, PinFolderKeepsOpen = keepsOpen
        });
        browser.Restore();
        var pins = new[] { "one", "two", "three", "four" }.Select(name =>
            browser.Open($"https://{name}.example/", select: false)).ToArray();
        Assert.True(browser.SetPins(pins, pinned: true, listed: true));
        var folder = browser.NewPinFolder("Work")!;
        Assert.True(browser.FilePinRows([pins[1]], folder));
        return (browser, pins, folder);
    }

    private static PinTree.Line[] Lines(Browser browser) =>
        PinTree.Lines(browser.Space, browser.Space.Tabs.Where(tab => tab.PinnedAsRow),
            (pin, folder) => browser.ShowInFoldedFolder(pin, folder, item => !item.Waiting)).ToArray();

    private static string[] Rows(Browser browser) => Lines(browser)
        .Select(line => $"{line.Depth} {line.Folder?.Name ?? line.Post?.Title ?? new Uri(line.Pin!.Url).Host.Split('.')[0]}")
        .ToArray();

    [Fact]
    public void MovingAFoldedHeadingBelowTheLastPinSurvivesReopeningAndNewWindowTabIds()
    {
        var (browser, pins, work) = Example();
        var docs = browser.NewPinFolder("Docs", work.Id)!;
        Assert.True(browser.FilePinRows([pins[2]], docs));
        Assert.Equal(["0 Work", "1 Docs", "2 three", "1 two", "0 one", "0 four"], Rows(browser));
        work.Collapsed = true;
        Assert.True(browser.PlacePinFolder(work, null));
        Assert.Equal(["0 one", "0 four", "0 Work"], Rows(browser));
        Assert.Equal(pins[3].LivePinId, work.AfterPin);
        Assert.NotEqual(pins[3].Id, work.AfterPin);
        work.Collapsed = false;
        Assert.Equal(["0 one", "0 four", "0 Work", "1 Docs", "2 three", "1 two"], Rows(browser));
        Assert.Equal([pins[0], pins[3], pins[2], pins[1]], browser.Space.Tabs.Take(4));
        Assert.Equal(browser.Space.Tabs, browser.TabKeyOrder());

        var saved = JsonSerializer.Deserialize<WindowSession>(JsonSerializer.Serialize(browser.Session.Snapshot()))!;
        var reopened = new Browser(saved, new() { ListPins = true });
        reopened.Restore();
        Assert.Equal(Rows(browser), Rows(reopened));
        var copy = reopened.Space.CopyWindowPins();
        Assert.DoesNotContain(copy.Tabs, pin => pins.Any(previous => previous.Id == pin.Id));
        Assert.Equal(work.AfterPin, copy.Groups.Single(folder => folder.Id == work.Id).AfterPin);
        Assert.Equal(new[] { pins[0], pins[3], pins[2], pins[1] }.Select(pin => pin.LivePinId),
            PinTree.Ordered(copy, copy.Tabs).Select(pin => pin.LivePinId));
    }

    [Fact]
    public void HeadingFollowsTheGapAsPinsArriveLeaveAndUndo()
    {
        var (browser, pins, work) = Example();
        var (one, four) = (pins[0], pins[3]);
        Assert.True(browser.PlacePinFolder(work, null, beside: one, after: true));
        Assert.Equal(["0 one", "0 Work", "1 two", "0 three", "0 four"], Rows(browser));
        Assert.True(browser.DropTab(four, DropZone.Listed, 1, afterPin: one));
        Assert.Equal(["0 one", "0 four", "0 Work", "1 two", "0 three"], Rows(browser));
        Assert.Equal(four.LivePinId, work.AfterPin);
        Assert.True(browser.SetPins([four], pinned: false));
        Assert.Equal(one.LivePinId, work.AfterPin);
        Assert.True(browser.FilePinRows([one], work));
        Assert.Null(work.AfterPin);
        Assert.Equal(["0 Work", "1 two", "1 one", "0 three"], Rows(browser));
        Assert.True(browser.UndoTabMove());
        Assert.Equal(["0 one", "0 Work", "1 two", "0 three"], Rows(browser));
        Assert.Equal(one.LivePinId, work.AfterPin);
    }

    [Fact]
    public void GapsMergeInDisplayOrderWhenASelectionLeaves()
    {
        var (browser, pins, work) = Example();
        work.Collapsed = true;
        var a = browser.NewPinFolder("A")!;
        var b = browser.NewPinFolder("B")!;
        Assert.True(browser.PlacePinFolder(work, null, beside: pins[2], after: true));
        Assert.True(browser.PlacePinFolder(a, null, beside: pins[2]));
        Assert.True(browser.PlacePinFolder(b, null, beside: pins[0], after: true));
        Assert.Equal(["0 one", "0 B", "0 A", "0 three", "0 Work", "0 four"], Rows(browser));
        Assert.True(browser.SetPins([pins[2], pins[0]], pinned: false));
        Assert.Equal(["0 B", "0 A", "0 Work", "0 four"], Rows(browser));
        Assert.All(browser.Space.Groups, group => Assert.Null(group.AfterPin));
        Assert.False(browser.PlacePinFolder(a, null, beside: pins[0]));
    }

    [Fact]
    public void AFolderBesideEitherPaneStaysOutsideTheWholeSplit()
    {
        var (browser, pins, work) = Example();
        var left = browser.Open("https://left.example/");
        var right = browser.Open("https://right.example/");
        Assert.True(browser.PairTabs(left, right));
        Assert.True(browser.SetPins([right], pinned: true, listed: true));
        Assert.True(browser.PlacePinFolder(work, null, beside: left, after: true));
        Assert.Equal(right.LivePinId, work.AfterPin);
        Assert.Equal([pins[0], pins[2], pins[3], left, pins[1]], browser.TabKeyOrder().Where(tab => tab.Pinned));
        Assert.True(browser.PlacePinFolder(work, null, beside: right));
        Assert.Equal(pins[3].LivePinId, work.AfterPin);
        Assert.True(browser.UndoTabMove());
        Assert.Equal(right.LivePinId, work.AfterPin);
    }

    [Fact]
    public void LocalHeadingPositionDoesNotChangeTheOrderPublishedToOtherDevices()
    {
        var (browser, pins, work) = Example();
        var space = browser.Space;
        foreach (var pin in pins) pin.PinTitle = pin.Url;
        var data = new Library();
        var before = SyncItems.ProfileItems([space], space.Profile, data, new Dictionary<string, string>());
        Assert.True(browser.PlacePinFolder(work, null, beside: pins[2], after: true));
        var after = SyncItems.ProfileItems([space], space.Profile, data, before);
        Assert.Equal(before, after);
        var merged = SyncMerge.Pass(before, null, [], "peer", 1_800_000_000, SyncItems.Understood);
        var order = space.Tabs.ToArray();
        Assert.False(SyncItems.ApplyPins(space, space.Id, before, merged));
        Assert.Equal(order, space.Tabs);
        Assert.Equal(pins[2].LivePinId, work.AfterPin);
    }

    [Fact]
    public void VisibleAncestorsTintRowsThroughFoldingAndFeedPosts()
    {
        var (browser, pins, work) = Example();
        var docs = browser.NewPinFolder("Docs", work.Id)!;
        Assert.True(browser.FilePinRows([pins[0]], docs));
        var live = browser.NewPinFolder("News")!;
        live.FeedUrl = "https://example.test/feed";
        live.Items = [new(Guid.NewGuid(), "Post", "https://example.test/post")];
        work.FolderColour = live.FolderColour = 2;
        TabGroup?[] Tints() => Lines(browser).Select(line => line.Tint).ToArray();
        Assert.Equal([work, work, work, work, live, live, null, null], Tints());
        docs.FolderColour = 5;
        Assert.Equal([work, docs, docs, work, live, live, null, null], Tints());
        browser.Select(pins[0]);
        work.Collapsed = true;
        Assert.Equal([work, work, live, live, null, null], Tints());
        browser.Select(pins[3]);
        Assert.Equal([work, live, live, null, null], Tints());
        live.Collapsed = true;
        Assert.Equal([work, live, null, null], Tints());
        work.Collapsed = false;
        docs.FolderColour = null;
        Assert.Equal([work, work, work, work, live, null, null], Tints());
    }

    [Fact]
    public void SelectingAndPuttingAwayAnOpenPinLeavesTheFolderFolded()
    {
        var (browser, pins, work) = Example(keepsOpen: true);
        work.Collapsed = true;
        var closed = Rows(browser);
        browser.Select(pins[1]);
        pins[1].Waiting = false;
        pins[1].Url = Address.History;
        browser.Select(pins[3]);
        Assert.True(work.Collapsed);
        Assert.Contains(Lines(browser), line => line.Pin == pins[1]);
        browser.Select(pins[1]);
        browser.PutDownPin(pins[1]);
        Assert.Equal(closed, Rows(browser));
        Assert.Equal(work.Id, pins[1].GroupId);
        browser.Select(pins[1]);
        Assert.Contains(Lines(browser), line => line.Pin == pins[1]);
        Assert.True(work.Collapsed);
    }
}
