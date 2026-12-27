using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SplitManyTests
{
    private static Browser Open(out Tab[] tabs)
    {
        tabs = Enumerable.Range(0, 5).Select(i => new Tab { Url = $"https://example.test/{i}", Name = $"Tab {i}" }).ToArray();
        var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[0].Id };
        var browser = new Browser(new WindowSession { SpaceId = space.Id, Spaces = [space] }, new Preferences());
        browser.Restore();
        return browser;
    }

    private static void MakeThree(Browser browser, Tab[] tabs)
    {
        Assert.True(browser.DropOnPane(tabs[2], tabs[1], SplitEdge.Right));
        Assert.True(browser.DropOnPane(tabs[3], tabs[2], SplitEdge.Right));
    }

    [Fact]
    public void InsertingMakesTheLanesEvenAndStopsAtFour()
    {
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var pair = SplitShape.Row(ids[..2], [.3, .7]);
        Assert.Null(pair.Insert(ids[0], ids[1], SplitEdge.Right));
        var three = Assert.IsType<SplitShape>(pair.Insert(ids[2], ids[0], SplitEdge.Right));
        Assert.Equal([ids[0], ids[2], ids[1]], three.Tabs);
        Assert.All(three.Along, share => Assert.Equal(1d / 3, share, 8));
        var four = Assert.IsType<SplitShape>(three.Insert(ids[3], ids[0], SplitEdge.Left));
        Assert.Equal([ids[3], ids[0], ids[2], ids[1]], four.Tabs);
        Assert.Equal([.25, .25, .25, .25], four.Along);
        Assert.Null(four.Insert(ids[4], ids[0], SplitEdge.Right));
    }

    [Fact]
    public void ClosingTheFocusedPageKeepsTheSurvivorsSharesAndFocusesItsPartner()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);
        Assert.True(browser.ResizeSplit([.5, .3, .2]));
        browser.Select(t[2]);
        browser.CloseOne(t[2]);

        Assert.Equal([t[1].Id, t[3].Id], Assert.Single(browser.Space.Splits));
        var remaining = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(.5 / .7, remaining.Along[0], 8);
        Assert.Equal(1, remaining.Along.Sum(), 8);
        Assert.Equal(t[3].Id, Assert.Single(browser.Space.SplitFocus));
        Assert.Same(t[3], browser.Active);

        browser.CloseOne(t[3]);
        Assert.Empty(browser.Space.Splits);
        Assert.Empty(browser.Space.SplitFocus);
        Assert.Empty(browser.Space.SplitWidths);
        Assert.Equal([t[1].Id], browser.Space.Panes);
        Assert.Same(t[1], browser.Active);
    }

    [Theory]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    [InlineData(3, 0, 1)]
    [InlineData(3, 1, 2)]
    [InlineData(3, 2, 1)]
    public void ClosingAPaneChoosesTheNextNeighbourOrThePreviousOneAtTheEnd(int count, int close, int next)
    {
        var browser = Open(out var t);
        for (var i = 1; i < count; i++) Assert.True(browser.DropOnPane(t[i], t[i - 1], SplitEdge.Right));
        browser.Select(t[close]);

        browser.CloseOne(t[close]);

        Assert.Same(t[next], browser.Active);
    }

    [Fact]
    public void ClampKeepsEveryPageVisible()
    {
        var shares = SplitLayout.Clamp([.9, .05, .05]);
        Assert.Equal(1, shares.Sum(), 8);
        Assert.All(shares, share => Assert.True(share >= .1 - 1e-8));
        Assert.Equal(.8, shares[0], 8);

        var two = SplitLayout.Clamp([.95, .05]);
        Assert.Equal(.8, two[0], 8);
        Assert.Equal(.2, two[1], 8);
    }

    [Theory]
    [InlineData(false, .5)]
    [InlineData(true, .3)]
    public void OlderTwoPageWorkspacesStillRestore(bool withWidths, double firstShare)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var widths = withWidths ? $$""", "SplitWidths": { "{{a}}": 0.3, "{{b}}": 0.7 }""" : "";
        var json = $$"""
            {
                "Tabs": [
                    { "Id": "{{a}}", "Url": "https://a.test/", "Name": "A" },
                    { "Id": "{{b}}", "Url": "https://b.test/", "Name": "B" }
                ],
                "ActiveId": "{{b}}",
                "Splits": [["{{a}}", "{{b}}"]]
                {{widths}}
            }
            """;
        var space = JsonSerializer.Deserialize<Workspace>(json)!;
        var browser = new Browser(new WindowSession { SpaceId = space.Id, Spaces = [space] }, new Preferences());
        browser.Restore();

        Assert.Equal([a, b], Assert.Single(browser.Space.Splits));
        Assert.Equal([a, b], browser.Space.Panes);
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.True(shape.IsRow);
        Assert.Equal(firstShare, shape.Along[0], 8);
        Assert.Equal(1 - firstShare, shape.Along[1], 8);
        Assert.Equal(b, browser.Active?.Id);
    }

    [Fact]
    public void TheWorkspaceWritesAndRestoresEveryPageAndItsShare()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);
        Assert.True(browser.ResizeSplit([.5, .25, .25]));
        browser.Select(t[2]);
        var json = JsonSerializer.Serialize(browser.Session.Snapshot());
        var session = JsonSerializer.Deserialize<WindowSession>(json)!;
        var saved = Assert.Single(session.Spaces);
        var ids = t[1..4].Select(tab => tab.Id).ToArray();
        Assert.Equal(ids, Assert.Single(saved.Splits));
        Assert.Equal(3, saved.SplitWidths.Count);
        Assert.Equal(t[2].Id, Assert.Single(saved.SplitFocus));

        var restored = new Browser(session, new Preferences());
        restored.Restore();
        Assert.Equal(ids, restored.Space.Panes);
        Assert.Equal([.5, .25, .25], restored.Space.ShapeFor(restored.Space.Panes).Along);
        Assert.Equal(t[2].Id, restored.Active?.Id);
    }

    [Fact]
    public void JoiningAPageUsesOneContiguousSplitAndFocusesTheNewMember()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);

        var ids = t[1..4].Select(tab => tab.Id).ToArray();
        Assert.Equal(t, browser.Space.Tabs);
        Assert.Equal(ids, Assert.Single(browser.Space.Splits));
        Assert.Equal(ids, browser.Space.Panes);
        Assert.All(browser.Space.ShapeFor(browser.Space.Panes).Along, share => Assert.Equal(1d / 3, share, 8));
        Assert.Same(t[3], browser.Active);
    }

    [Fact]
    public void DroppingToTheLeftOfASplitMemberMovesThePageInTheRowToo()
    {
        var browser = Open(out var t);
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Right));
        Assert.True(browser.DropOnPane(t[4], t[1], SplitEdge.Left));

        Assert.Equal([t[4].Id, t[1].Id, t[2].Id], Assert.Single(browser.Space.Splits));
        Assert.Equal([t[0], t[4], t[1], t[2], t[3]], browser.Space.Tabs);
    }

    [Fact]
    public void AFullSplitRejectsDropsPairingAndNewPages()
    {
        var browser = Open(out var t);
        for (var i = 1; i < 4; i++) Assert.True(browser.DropOnPane(t[i], t[i - 1], SplitEdge.Right));

        Assert.Null(browser.PreviewPaneDrop(t[4], t[3], SplitEdge.Right));
        Assert.False(browser.DropOnPane(t[4], t[3], SplitEdge.Right));
        Assert.False(browser.PairTabs(t[3], t[4], beside: true));
        Assert.False(browser.CanAddSplitPane(t[3]));
        Assert.False(browser.SplitWithNewTab(t[3]));
        Assert.Equal(t[..4].Select(tab => tab.Id), Assert.Single(browser.Space.Splits));
        Assert.Equal(t, browser.Space.Tabs);
    }

    [Fact]
    public void ReopenReturnsTheClosedMiddlePageToItsPlace()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);
        browser.CloseOne(t[2]);
        Assert.Equal([t[1].Id, t[3].Id], Assert.Single(browser.Space.Splits));

        Assert.Equal(t[2].Url, browser.Reopen()?.Url);

        Assert.Equal(t[1..4].Select(tab => tab.Id), Assert.Single(browser.Space.Splits));
        Assert.Equal(t, browser.Space.Tabs);
    }

    [Fact]
    public void ReopeningOneClosedHalfRejoinsItsOriginalPartner()
    {
        var browser = Open(out var tabs);
        Assert.True(browser.PairTabs(tabs[1], tabs[2]));
        browser.CloseOne(tabs[2]);
        Assert.Empty(browser.Space.Splits);
        Assert.Same(tabs[2], browser.Reopen());
        Assert.Equal([tabs[1].Id, tabs[2].Id], browser.Space.Panes);
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Empty(browser.RecentlyClosed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CloseBothRestoresOnePairItsDividerAndThePaneWithKeyboardFocus(int focused)
    {
        var browser = Open(out var tabs);
        Assert.True(browser.PairTabs(tabs[1], tabs[2]));
        Assert.True(browser.ResizeSplit([.35, .65]));
        browser.Select(tabs[focused]);
        browser.CloseTogether(() =>
        {
            browser.CloseOne(tabs[3 - focused]);
            browser.CloseOne(tabs[focused]);
        }, TabCloseAction.Selected);

        Assert.Equal([tabs[0], tabs[3], tabs[4]], browser.Space.Tabs);
        var entry = Assert.Single(browser.RecentlyClosed);
        Assert.Equal("2 Closed Tabs", entry.Title);
        Assert.Equal(2, entry.Count);
        Assert.NotNull(browser.Reopen());
        Assert.Equal(tabs, browser.Space.Tabs);
        Assert.Equal([tabs[1].Id, tabs[2].Id], browser.Space.Panes);
        Assert.Equal(.35, browser.Space.PaneShare(tabs[1].Id), 6);
        Assert.Same(tabs[focused], browser.Active);
        Assert.Empty(browser.RecentlyClosed);
        Assert.Null(browser.Reopen());
    }

    [Fact]
    public void ClosingAllPagesCreatesOneEntryThatReopensInOrder()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);
        browser.CloseTogether(() =>
        {
            foreach (var tab in t[1..4]) browser.CloseOne(tab);
        }, TabCloseAction.Selected);

        Assert.Equal([t[0], t[4]], browser.Space.Tabs);
        Assert.Equal(3, Assert.Single(browser.RecentlyClosed).Count);
        Assert.NotNull(browser.Reopen());
        Assert.Equal(t[1..4].Select(tab => tab.Id), Assert.Single(browser.Space.Splits));
        Assert.Equal(t, browser.Space.Tabs);
        Assert.Same(t[3], browser.Active);
    }

    [Fact]
    public void AddingABlankPageInsertsItBesideTheFocusedPane()
    {
        var browser = Open(out var t);
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Right));
        browser.Select(t[1]);
        Assert.True(browser.CanAddSplitPane(t[1]));
        Assert.True(browser.SplitWithNewTab(t[1]));

        var blank = Assert.IsType<Tab>(browser.Active);
        Assert.Equal(Address.Blank, blank.Url);
        Assert.Equal([t[1].Id, blank.Id, t[2].Id], browser.Space.Panes);
        Assert.Equal([t[0], t[1], blank, t[2], t[3], t[4]], browser.Space.Tabs);
    }

    [Fact]
    public void AddingPagesGrowsTheSplitAndSeparateKeepsEveryTab()
    {
        var browser = Open(out var t);
        browser.Select(t[1]);
        Assert.Empty(browser.Space.Splits);
        for (var count = 2; count <= 4; count++)
        {
            Assert.True(browser.SplitWithNewTab(Assert.IsType<Tab>(browser.Active)));
            Assert.Equal(count, Assert.Single(browser.Space.Splits).Count);
            Assert.Equal(Address.Blank, browser.Active?.Url);
        }
        Assert.False(browser.SplitWithNewTab(Assert.IsType<Tab>(browser.Active)));
        Assert.Equal(4, Assert.Single(browser.Space.Splits).Count);

        var before = browser.Space.Tabs.ToArray();
        browser.Separate();
        Assert.Empty(browser.Space.Splits);
        Assert.Equal(before, browser.Space.Tabs);
    }

    [Fact]
    public void FocusMovesOnePageAtATimeAndWrapsOnlyWhenRequested()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);
        browser.Select(t[1]);
        Assert.Null(browser.PaneToFocus(-1));
        Assert.Same(t[2], browser.PaneToFocus(1));
        browser.Select(browser.PaneToFocus(1)!);
        Assert.Same(t[3], browser.PaneToFocus(1));
        browser.Select(browser.PaneToFocus(1)!);
        Assert.Null(browser.PaneToFocus(1));
        Assert.Same(t[1], browser.PaneToFocus(1, wrap: true));
        Assert.Same(t[2], browser.PaneToFocus(-1));
        Assert.Equal(t[1..4].Select(tab => tab.Id), browser.Space.Panes);
    }

    [Fact]
    public void LeavingTheSplitKeepsTheOtherPagesTogetherAndSeparateKeepsThemAll()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);
        Assert.True(browser.LeaveSplit(t[1]));
        Assert.Equal([t[2].Id, t[3].Id], Assert.Single(browser.Space.Splits));
        Assert.Equal(t, browser.Space.Tabs);

        Assert.True(browser.DropOnPane(t[1], t[2], SplitEdge.Left));
        Assert.True(browser.SeparateSplit(t[2]));
        Assert.Empty(browser.Space.Splits);
        Assert.Equal(t, browser.Space.Tabs);
    }

    [Fact]
    public void ResizingIgnoresTheWrongCountAndEvenOutResetsEveryShare()
    {
        var browser = Open(out var t);
        MakeThree(browser, t);
        Assert.True(browser.ResizeSplit([.5, .3, .2]));
        Assert.False(browser.ResizeSplit([.5, .5]));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(.5, shape.Along[0], 8);
        Assert.Equal(.3, shape.Along[1], 8);
        Assert.Equal(.2, shape.Along[2], 8);

        Assert.True(browser.ResizeSplit(shape.EvenOut()));
        Assert.All(browser.Space.ShapeFor(browser.Space.Panes).Along, share => Assert.Equal(1d / 3, share, 8));
    }

    [Fact]
    public void FourPickedTabsGoSideBySideInRowOrder()
    {
        var browser = Open(out var t);
        browser.Select(t[0]);
        foreach (var tab in t[1..4]) browser.ExtendSelection(tab, range: false);
        Assert.Equal(4, browser.SplitSelectionCount(t[0]));
        Assert.True(browser.SplitSelection());
        Assert.Equal(t[..4].Select(tab => tab.Id), Assert.Single(browser.Space.Splits));
        Assert.True(browser.Space.ShapeFor(browser.Space.Panes).IsRow);
        Assert.Empty(browser.Selection);
    }
}
