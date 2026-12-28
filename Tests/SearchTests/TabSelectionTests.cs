using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TabSelectionTests
{
    private static (Browser Browser, Tab[] Tabs) Open(TabLayout layout)
    {
        var tabs = new[] { "one", "two", "three", "four" }
            .Select(name => new Tab { Title = name, Url = $"https://{name}.example/" }).ToArray();
        var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[3].Id };
        var browser = new Browser(new WindowSession { Spaces = [space], SpaceId = space.Id }, new() { Layout = layout });
        browser.Restore();
        return (browser, tabs);
    }

    [Theory]
    [InlineData(TabLayout.Sidebar)]
    [InlineData(TabLayout.AcrossTop)]
    public void CarryNonAdjacentPicksInRowOrderFromEitherEnd(TabLayout layout)
    {
        var (browser, tabs) = Open(layout);
        browser.ExtendSelection(tabs[0], false);
        browser.ExtendSelection(tabs[3], false);
        browser.ExtendSelection(tabs[2], false);
        Assert.True(browser.Selection.SetEquals([tabs[0].Id, tabs[2].Id]));

        Assert.True(browser.DropTab(tabs[0], DropZone.Loose, 3));
        Assert.Equal([tabs[1], tabs[3], tabs[0], tabs[2]], browser.Space.Tabs);
        Assert.True(browser.DropTab(tabs[2], DropZone.Loose, 0));
        Assert.Equal([tabs[0], tabs[2], tabs[1], tabs[3]], browser.Space.Tabs);
        Assert.True(browser.Selection.SetEquals([tabs[0].Id, tabs[2].Id]));
        Assert.Same(tabs[3], browser.Active);
    }

    [Theory]
    [InlineData(TabLayout.Sidebar)]
    [InlineData(TabLayout.AcrossTop)]
    public void CarryUnpickedTabAlone(TabLayout layout)
    {
        var (browser, tabs) = Open(layout);
        browser.ExtendSelection(tabs[1], false);
        browser.ExtendSelection(tabs[2], false);
        Assert.True(browser.Selection.SetEquals([tabs[1].Id, tabs[2].Id, tabs[3].Id]));

        Assert.True(browser.DropTab(tabs[0], DropZone.Loose, 2));
        Assert.Equal([tabs[1], tabs[2], tabs[0], tabs[3]], browser.Space.Tabs);
    }

    [Fact]
    public void ReorderingLoosePicksLeavesSelectedPinsInPlaceAndUndoesAsOneMove()
    {
        var (browser, tabs) = Open(TabLayout.Sidebar);
        Assert.True(browser.SetPins([tabs[0]], pinned: true));
        browser.ExtendSelection(tabs[0], false);
        browser.ExtendSelection(tabs[1], false);
        Assert.True(browser.DropTab(tabs[1], DropZone.Loose, 2));
        Assert.Equal([tabs[0], tabs[2], tabs[1], tabs[3]], browser.Space.Tabs);
        Assert.True(browser.Selection.SetEquals([tabs[0].Id, tabs[1].Id, tabs[3].Id]));
        Assert.True(tabs[0].Pinned);
        Assert.True(browser.UndoTabMove());
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.True(tabs[0].Pinned);
        Assert.Same(tabs[3], browser.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PickedSplitTravelsWithTheOtherRowEvenWhenLiftedByItsSecondPane(bool liftBySplit)
    {
        var (browser, tabs) = Open(TabLayout.Sidebar);
        Assert.True(browser.PairTabs(tabs[0], tabs[1]));
        browser.Select(tabs[2]);
        browser.ExtendSelection(tabs[1], false);
        Assert.True(browser.Selection.SetEquals([tabs[1].Id, tabs[2].Id]));
        Assert.True(liftBySplit
            ? browser.MoveSplitRow(tabs[1], tabs[3], after: true)
            : browser.DropTab(tabs[2], DropZone.Loose, 3));
        Assert.Equal([tabs[3], tabs[0], tabs[1], tabs[2]], browser.Space.Tabs);
        Assert.Equal([tabs[0].Id, tabs[1].Id], Assert.Single(browser.Space.Splits));
        Assert.True(browser.Selection.SetEquals([tabs[1].Id, tabs[2].Id]));
    }
}
