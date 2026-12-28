using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TabGroupDropTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScrolledFramesUseTheVisibleMidpointsAndExcludeTheCarriedTab(bool vertical)
    {
        var group = Guid.NewGuid();
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();
        var source = Guid.NewGuid();
        PinCell Box(double start, double length) => vertical ? new(10, start, 80, length) : new(start, 10, length, 80);
        RowFrame[] rows = [new(group, group, Box(-40, 20)), new(last, group, Box(30, 80)),
            new(first, group, Box(-10, 30)), new(source, group, Box(120, 30))];
        RowPlacement? At(double position) => RowPlacement.Resolve(rows, source,
            vertical ? 30 : position, vertical ? position : 30, vertical);
        Assert.Equal(new RowPlacement(new(group), last, true), At(-30));
        Assert.Equal(new RowPlacement(new(group, first), first, false), At(-5));
        Assert.Equal(new RowPlacement(new(group, last), last, false), At(25));
        Assert.Equal(new RowPlacement(new(group, last, true), last, true), At(100));
        Assert.Null(At(140));
        rows[0] = rows[0] with { Collapsed = true };
        Assert.Equal(new RowDestination(group), At(40)?.Destination);
    }

    [Fact]
    public void TheMemberGapGutterAndLooseRowsShowExactlyWhereTheTabWillLand()
    {
        var group = Guid.NewGuid();
        var first = Guid.NewGuid();
        var member = Guid.NewGuid();
        var last = Guid.NewGuid();
        var source = Guid.NewGuid();
        RowFrame[] rows = [new(group, group, new(0, 0, 100, 24)), new(member, group, new(14, 32, 86, 28)),
            new(last, null, new(0, 110, 100, 58)), new(first, null, new(0, 72, 100, 28))];
        RowPlacement? At(double x, double y) => RowPlacement.Resolve(rows, source, x, y, true, 14);
        Assert.Equal(new RowPlacement(new(group, member), member, false), At(50, 30));
        Assert.Equal(new RowPlacement(new(group), group, true), RowPlacement.Resolve(rows, member, 50, 30, true, 14));
        var outside = new RowPlacement(new(null, first), first, false);
        Assert.Equal(outside, At(6, 40));
        Assert.Equal(outside, At(50, 65));
        Assert.Null(At(120, 40));
        Assert.Equal(new RowPlacement(new(null, last), last, false), At(50, 105));
        Assert.Equal(new RowPlacement(new(null), last, true), At(50, 190));
        rows = rows[..2];
        Assert.Equal(new RowPlacement(new(null), member, true), At(6, 40));
    }

    [Fact]
    public void TheOnlyMemberDroppedJustAboveItselfStaysAheadOfLooseTabs()
    {
        var (browser, tabs, group) = Example();
        tabs[1].GroupId = tabs[2].GroupId = null;
        Assert.True(browser.PlaceTab(tabs[0], new(group.Id)));
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Equal(group.Id, tabs[0].GroupId);
    }

    [Fact]
    public void GroupMovesRetainFocusCleanUpOldGroupsAndRestoreTheRowAfterSplitting()
    {
        var (browser, tabs, group) = Example();
        var old = new TabGroup();
        browser.Space.Groups.Add(old);
        tabs[5].GroupId = old.Id;
        var active = browser.Active;
        Assert.True(browser.PlaceTab(tabs[3], new(group.Id, tabs[0].Id)));
        Assert.True(browser.PlaceTab(tabs[4], new(group.Id, tabs[1].Id)));
        Assert.True(browser.PlaceTab(tabs[5], new(group.Id, tabs[2].Id, true)));
        Assert.Equal([tabs[3], tabs[0], tabs[4], tabs[1], tabs[2], tabs[5]], browser.Space.Tabs);
        Assert.DoesNotContain(old, browser.Space.Groups);
        Assert.Same(active, browser.Active);
        Assert.True(browser.PlaceTab(tabs[3], new(group.Id, tabs[5].Id, true)));
        Assert.True(browser.PlaceTab(tabs[3], new(group.Id, tabs[0].Id)));
        Assert.True(browser.PlaceTab(tabs[4], new(group.Id, tabs[1].Id, true)));
        Assert.Equal([tabs[3], tabs[0], tabs[1], tabs[4], tabs[2], tabs[5]], browser.Space.Tabs);
        group.Collapsed = true;
        Assert.True(browser.PlaceTab(tabs[3], new(group.Id)));
        Assert.False(group.Collapsed);
        Assert.Same(tabs[3], browser.Space.Tabs.Last());
        Assert.True(browser.UndoTabMove());
        Assert.True(group.Collapsed);
        Assert.True(browser.DropTab(tabs[3], DropZone.Loose, int.MaxValue, group.Id));
        Assert.False(group.Collapsed);
        Assert.True(browser.PairTabs(tabs[0], tabs[1]));
        Assert.True(browser.PlaceTab(tabs[0], new(group.Id)));
        Assert.Equal([tabs[0], tabs[1]], browser.Space.Tabs.TakeLast(2));
        Assert.True(browser.MoveSplitRow(tabs[1], tabs[4], after: false, separate: true));
        Assert.Same(tabs[1], browser.Space.Tabs.First());
        Assert.Same(tabs[0], browser.Space.Tabs.Last());
        Assert.Empty(browser.Space.Splits);
        var saved = JsonSerializer.Serialize(browser.Space.Snapshot());
        var restored = JsonSerializer.Deserialize<Workspace>(saved)!;
        restored.Validate();
        Assert.Equal(browser.Space.Tabs.Select(t => (t.Url, t.GroupId)), restored.Tabs.Select(t => (t.Url, t.GroupId)));
    }

    [Fact]
    public void AChangedDestinationOrAnInvalidSourceCannotMoveTheRow()
    {
        var (browser, tabs, group) = Example();
        var place = new RowDestination(group.Id, tabs[0].Id);
        Assert.False(browser.PlaceTab(tabs[0], place));
        Assert.False(browser.PlaceTab(tabs[3], new(Guid.NewGuid())));
        Assert.False(browser.PlaceTab(tabs[3], new(group.Id, Guid.NewGuid())));
        Assert.False(browser.PlaceTab(new Tab(), place));
        tabs[3].Pinned = true;
        Assert.False(browser.PlaceTab(tabs[3], place));
        tabs[3].Pinned = false;
        tabs[0].GroupId = null;
        Assert.False(browser.PlaceTab(tabs[3], place));
        Assert.Equal(tabs, browser.Space.Tabs);
        browser.Space.Tabs.Remove(tabs[0]);
        Assert.False(browser.PlaceTab(tabs[3], place));
        Assert.Equal(tabs.Skip(1), browser.Space.Tabs);
    }

    [Fact]
    public void TheGuideFollowsAnAnchorThatMovedAndKeepsBothSplitsTogether()
    {
        var (browser, tabs, group) = Example();
        var place = new RowDestination(null, tabs[5].Id);
        Assert.True(browser.PairTabs(tabs[0], tabs[1]));
        Assert.True(browser.PairTabs(tabs[4], tabs[5]));
        Assert.True(browser.PlaceTab(tabs[3], new(group.Id, tabs[2].Id)));
        Assert.True(browser.PlaceTab(tabs[1], place));
        Assert.Equal([tabs[3], tabs[2], tabs[0], tabs[1], tabs[4], tabs[5]], browser.Space.Tabs);
        Assert.Null(tabs[0].GroupId);
        Assert.Null(tabs[1].GroupId);
        Assert.Equal(2, browser.Space.Splits.Count);
        Assert.True(browser.PlaceTab(tabs[2], new(null, tabs[4].Id, true)));
        Assert.Same(tabs[2], browser.Space.Tabs.Last());
    }

    private static (Browser Browser, Tab[] Tabs, TabGroup Group) Example()
    {
        var group = new TabGroup();
        var tabs = Enumerable.Range(0, 6).Select(i => new Tab { Url = $"https://{i}.example/",
            GroupId = i < 3 ? group.Id : null }).ToArray();
        var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[5].Id, Groups = [group] };
        var browser = new Browser(new WindowSession { SpaceId = space.Id, Spaces = [space] }, new());
        browser.Restore();
        return (browser, tabs, group);
    }
}
