using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ClearRecentlyClosedTests
{
    [Fact]
    public void ClearingOnlyRecentEntriesLeavesOlderOnes()
    {
        var browser = new Browser(new WindowSession(), new());
        browser.Restore();
        var old = browser.Open("https://old.test/");
        browser.CloseOne(old);
        var cutoff = browser.RecentlyClosed[0].At.AddTicks(1);
        var anchor = browser.Open("https://kept.test/");
        browser.Open("https://new.test/one");
        browser.Open("https://new.test/two");
        Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow >= cutoff, 1000));
        Assert.Equal(2, browser.CloseTabs(TabCloseAction.Below, anchor).Length);
        Assert.Equal(2, browser.RecentlyClosed.Count);
        Assert.NotNull(browser.LastCloseToUndo);

        browser.ForgetClosedPages("Default", cutoff);

        Assert.Single(browser.RecentlyClosed);
        Assert.Null(browser.LastCloseToUndo);
        Assert.Same(old, browser.Reopen());
        Assert.Null(browser.Reopen());
    }

    [Fact]
    public void ClearingAllHistoryRemovesClosedTabsAndTheirUndo()
    {
        var browser = new Browser(new WindowSession(), new());
        browser.Restore();
        var anchor = browser.Open("https://kept.test/");
        var one = browser.Open("https://gone.test/first");
        browser.CloseOne(one);
        browser.Open("https://gone.test/second");
        browser.Open("https://gone.test/third");
        Assert.Equal(2, browser.CloseTabs(TabCloseAction.Below, anchor).Length);
        Assert.Equal(2, browser.RecentlyClosed.Count);
        Assert.NotNull(browser.LastCloseToUndo);

        browser.ForgetClosedPages("Default", DateTimeOffset.MinValue);

        Assert.Empty(browser.RecentlyClosed);
        Assert.Null(browser.LastCloseToUndo);
        var current = browser.Space.Tabs.ToArray();
        Assert.Null(browser.Reopen());
        Assert.Equal(current, browser.Space.Tabs.ToArray());
    }

    [Fact]
    public void ClearingProfileHistoryOmitsOtherProfilesAndPrivateTabs()
    {
        var browser = new Browser(new WindowSession(), new());
        browser.Restore();
        var first = browser.Space;
        browser.CloseOne(browser.Open("https://example.org/"));
        browser.CloseOne(browser.Open("https://private.test/", isPrivate: true));
        Assert.Single(browser.RecentlyClosed);
        browser.NewSpace("Other", true);
        Assert.Empty(browser.RecentlyClosed);
        var other = browser.Open("https://other.test/");
        browser.CloseOne(other);
        browser.ForgetClosedPages(first.Profile, DateTimeOffset.MinValue);
        Assert.Same(other, browser.Reopen());
        browser.SwitchSpace(first);
        Assert.Empty(browser.RecentlyClosed);
        Assert.Null(browser.Reopen());
    }
}
