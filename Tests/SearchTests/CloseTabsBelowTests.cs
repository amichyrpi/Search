using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class CloseTabsBelowTests
{
    private static (Browser Browser, Tab[] Tabs) Ready(int count, Preferences? prefs = null)
    {
        var tabs = Enumerable.Range(1, count).Select(i => new Tab { Url = "https://example.test/" + i, Name = "Tab " + i }).ToArray();
        var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[0].Id };
        var browser = new Browser(new WindowSession { Spaces = [space], SpaceId = space.Id }, prefs ?? new());
        browser.Restore();
        return (browser, tabs);
    }

    [Fact]
    public void ClosingRelativeToABackgroundTabRestoresOriginalFocusAndWholeBatch()
    {
        var (browser, tabs) = Ready(5);
        browser.Select(tabs[4]);
        Assert.Empty(browser.Closing(TabCloseAction.Below, tabs[4]));
        Assert.Empty(browser.Closing(TabCloseAction.Below, new Tab()));
        Assert.Equal(tabs[2..], browser.CloseTabs(TabCloseAction.Below, tabs[1]));
        Assert.Equal(tabs[..2], browser.Space.Tabs);
        Assert.Same(tabs[1], browser.Active);
        Assert.Equal("3 Closed Tabs", Assert.Single(browser.RecentlyClosed).Title);
        browser.Reopen();
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Same(tabs[4], browser.Active);
        Assert.Empty(browser.RecentlyClosed);
    }

    [Fact]
    public void AboveAndBelowKeepBothHalvesOfASplitAndAllPins()
    {
        var (browser, tabs) = Ready(7);
        tabs[0].SetPin(true);
        tabs[6].SetPin(true);
        browser.Split(tabs[2], tabs[4]);
        foreach (var member in new[] { tabs[2], tabs[4] })
        {
            Assert.Equal([tabs[1]], browser.Closing(TabCloseAction.Above, member));
            Assert.Equal([tabs[5]], browser.Closing(TabCloseAction.Below, member));
        }
        browser.CloseTabs(TabCloseAction.Above, tabs[4]);
        Assert.Equal([tabs[0], tabs[2], tabs[3], tabs[4], tabs[5], tabs[6]], browser.Space.Tabs);
        browser.Reopen();
        Assert.Equal(tabs, browser.Space.Tabs);
    }

    [Fact]
    public void MultipleGroupsAndSplitsAreRestoredByIdEvenWhenAnotherActionIsNewer()
    {
        var (browser, tabs) = Ready(9);
        var full = new TabGroup { Name = "Work", Collapsed = true };
        var half = new TabGroup { Name = "Messages" };
        browser.Space.Groups.AddRange([full, half]);
        tabs[6].GroupId = tabs[7].GroupId = full.Id;
        tabs[3].GroupId = tabs[4].GroupId = half.Id;
        browser.Split(tabs[4], tabs[5]);
        browser.Split(tabs[6], tabs[7]);
        browser.Select(tabs[1]);
        full.Collapsed = true;
        browser.CloseTabs(TabCloseAction.Below, tabs[3]);
        Assert.Equal([half], browser.Space.Groups);
        var id = Assert.Single(browser.RecentlyClosed).Id;
        browser.CloseOne(tabs[2]);
        Assert.NotNull(browser.Reopen(id));
        Assert.Equal([full, half], browser.Space.Groups);
        Assert.True(full.Collapsed);
        Assert.Equal(2, browser.Space.Splits.Count);
        Assert.Contains(browser.Space.Splits, pair => pair.SequenceEqual(new[] { tabs[4].Id, tabs[5].Id }));
        Assert.Contains(browser.Space.Splits, pair => pair.SequenceEqual(new[] { tabs[6].Id, tabs[7].Id }));
        Assert.Same(tabs[1], browser.Active);
        Assert.Same(tabs[2], browser.Reopen());
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Null(browser.Reopen(id));
    }

    [Fact]
    public void LargeBatchCountsOnceAndAnAbortedDocumentReviewChangesNothing()
    {
        var (browser, tabs) = Ready(200);
        Assert.Empty(browser.CloseTabs(TabCloseAction.Below, tabs[0], tab => tab != tabs[145]));
        Assert.Empty(browser.RecentlyClosed);
        Assert.Equal(tabs, browser.Space.Tabs);
        browser.CloseTabs(TabCloseAction.Below, tabs[0]);
        Assert.Equal(199, Assert.Single(browser.RecentlyClosed).Count);
        browser.Reopen();
        Assert.Equal(tabs, browser.Space.Tabs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClearKeepsPickedTabsAndTheFrontSplitOnlyWhenAsked(bool keep)
    {
        var (browser, tabs) = Ready(6, new Preferences { ClearKeepsFront = keep });
        browser.Split(tabs[1], tabs[2]);
        browser.ExtendSelection(tabs[4], true);
        browser.CloseTabs(TabCloseAction.Clear);
        if (keep)
        {
            Assert.Equal(tabs[1..5], browser.Space.Tabs);
            Assert.Equal("2 Cleared Tabs", Assert.Single(browser.RecentlyClosed).Title);
            browser.CloseTabs(TabCloseAction.Clear);
        }
        Assert.Equal(Address.Blank, Assert.Single(browser.Space.Tabs).Url);
        browser.Reopen();
        if (keep) browser.Reopen();
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Same(tabs[2], browser.Active);
        Assert.Equal([tabs[1].Id, tabs[2].Id], browser.Space.Panes);
    }

    [Fact]
    public void FoldedGroupsFollowDisplayOrderAndRestoreTheirNamesAndPositions()
    {
        var (browser, tabs) = Ready(6);
        var first = new TabGroup { Name = "First" };
        var research = new TabGroup { Name = "Research", Collapsed = true };
        var last = new TabGroup { Name = "Later" };
        browser.Space.Groups.AddRange([research, first, last]);
        tabs[0].GroupId = tabs[1].GroupId = research.Id;
        tabs[2].GroupId = tabs[3].GroupId = first.Id;
        tabs[4].GroupId = last.Id;
        browser.Select(tabs[5]);
        Assert.True(browser.MoveTabGroup(first, 0));
        Assert.Equal([tabs[2], tabs[3], tabs[0], tabs[1], tabs[4], tabs[5]], browser.Space.Tabs);

        Assert.Equal([tabs[3], tabs[0], tabs[1], tabs[4], tabs[5]], browser.CloseTabs(TabCloseAction.Below, tabs[2]));
        Assert.Same(first, Assert.Single(browser.Space.Groups));
        Assert.Same(tabs[2], browser.Active);
        Assert.Equal("5 Closed Tabs", Assert.Single(browser.RecentlyClosed).Title);
        browser.Reopen();
        Assert.Equal([first, research, last], browser.Space.Groups);
        Assert.Equal(["First", "Research", "Later"], browser.Space.Groups.Select(group => group.Name));
        Assert.True(research.Collapsed);
        Assert.Equal([tabs[2], tabs[3], tabs[0], tabs[1], tabs[4], tabs[5]], browser.Space.Tabs);
        Assert.Same(tabs[5], browser.Active);
    }

    [Fact]
    public void ARecentlyClosedBatchCanReopenBetweenTwoSingleCloses()
    {
        var (browser, tabs) = Ready(6);
        browser.Select(tabs[4]);
        browser.CloseOne(tabs[5]);
        browser.CloseTabs(TabCloseAction.Below, tabs[1]);
        browser.CloseOne(tabs[0]);
        Assert.Equal(["Tab 1", "3 Closed Tabs", "Tab 6"], browser.RecentlyClosed.Select(item => item.Title));

        browser.Reopen(browser.RecentlyClosed[1].Id);
        Assert.Equal(tabs[1..5], browser.Space.Tabs);
        Assert.Same(tabs[4], browser.Active);
        Assert.Equal(["Tab 1", "Tab 6"], browser.RecentlyClosed.Select(item => item.Title));
    }

    [Fact]
    public void CloseOthersKeepsEveryPickAndItsPairInOneReopenableBatch()
    {
        var (browser, tabs) = Ready(6);
        Assert.True(browser.PairTabs(tabs[1], tabs[2]));
        browser.Select(tabs[1]);
        browser.ExtendSelection(tabs[4], false);
        Assert.Equal([tabs[0], tabs[3], tabs[5]], browser.CloseTabs(TabCloseAction.Others, tabs[4]));
        Assert.Equal([tabs[1], tabs[2], tabs[4]], browser.Space.Tabs);
        Assert.Same(tabs[1], browser.Active);
        Assert.Equal("3 Closed Tabs", Assert.Single(browser.RecentlyClosed).Title);
        browser.Reopen();
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Equal([tabs[1].Id, tabs[2].Id], Assert.Single(browser.Space.Splits));
        Assert.Same(tabs[1], browser.Active);
    }

    [Fact]
    public void CloseOthersFallsBackToTheFirstPickWhenTheFrontIsOutsideTheSelection()
    {
        var (browser, tabs) = Ready(5);
        browser.ExtendSelection(tabs[1], false);
        browser.ExtendSelection(tabs[0], false);
        browser.ExtendSelection(tabs[3], false);
        browser.CloseTabs(TabCloseAction.Others, tabs[3]);
        Assert.Equal([tabs[1], tabs[3]], browser.Space.Tabs);
        Assert.Same(tabs[1], browser.Active);
        browser.Reopen();
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Same(tabs[1], browser.Active);
    }

    [Fact]
    public void AOneItemGroupAndAClearRemainBatchesEvenWhenTheirTitlesLookLikePageNames()
    {
        var (browser, tabs) = Ready(2);
        var group = new TabGroup { Name = "Only one" };
        browser.Space.Groups.Add(group);
        tabs[0].GroupId = group.Id;
        tabs[1].Name = "Closed Group";
        browser.CloseTabs(TabCloseAction.Clear);
        browser.CloseTabs(TabCloseAction.Group, tabs[0]);
        Assert.Equal(["Closed Group", "Cleared Tab"], browser.RecentlyClosed.Select(item => item.Title));
        Assert.All(browser.RecentlyClosed, item => Assert.True(item.IsBatch));
        browser.Reopen();
        browser.Reopen();
        Assert.Equal(tabs, browser.Space.Tabs.Where(tab => tab.Url != Address.Blank));
        browser.CloseOne(tabs[1]);
        Assert.False(Assert.Single(browser.RecentlyClosed).IsBatch);
    }

    [Fact]
    public void CancellingTheSecondGroupedDocumentReviewRetainsBothDocuments()
    {
        var (browser, tabs) = Ready(3);
        var group = new TabGroup { Name = "Notes" };
        browser.Space.Groups.Add(group);
        tabs[0].GroupId = tabs[1].GroupId = group.Id;
        browser.Select(tabs[2]);
        var reviewed = new List<Tab>();
        Assert.Empty(browser.CloseTabs(TabCloseAction.Group, tabs[0], tab =>
        {
            reviewed.Add(tab);
            return tab != tabs[1];
        }));
        Assert.Equal(tabs[..2], reviewed);
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Same(group, Assert.Single(browser.Space.Groups));
        Assert.Empty(browser.RecentlyClosed);
    }

    [Fact]
    public void ClearNeverRemovesPinsOrNamedGroupsAndOthersKeepsPickedSplits()
    {
        var (browser, tabs) = Ready(8);
        tabs[0].SetPin(true);
        var group = new TabGroup();
        browser.Space.Groups.Add(group);
        tabs[1].GroupId = group.Id;
        browser.Split(tabs[2], tabs[3]);
        browser.ExtendSelection(tabs[5], false);
        Assert.Equal([tabs[1], tabs[4], tabs[6], tabs[7]], browser.Closing(TabCloseAction.Others, tabs[3]));
        browser.CloseTabs(TabCloseAction.Clear);
        Assert.Equal(tabs[..2], browser.Space.Tabs.Where(tab => tab.Url != Address.Blank));
        Assert.Equal(Address.Blank, browser.Active!.Url);
        browser.CloseTabs(TabCloseAction.Group, tabs[1]);
        Assert.Equal("Closed Group", browser.RecentlyClosed[0].Title);
        browser.Reopen();
        Assert.Equal(group, Assert.Single(browser.Space.Groups));
    }
}
