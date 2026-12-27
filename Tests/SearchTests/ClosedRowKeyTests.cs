using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ClosedRowKeyTests
{
    [Fact]
    public void ClosingLooseTabsDropsTheirKeysButKeepsTheOtherRows()
    {
        var browser = new Browser(new WindowSession(), Preferences.FreshInstall());
        browser.Restore();
        var original = Assert.Single(browser.DrawnTabs);
        var key = original.Id;
        var seen = new HashSet<Guid> { key };
        for (var index = 0; index < 8; index++)
        {
            var tab = browser.Open("about:blank#row");
            Assert.Same(tab, browser.Active);
            Assert.True(seen.Add(tab.Id));
            Assert.Contains(tab, browser.DrawnTabs);
            browser.Close(tab);
            Assert.DoesNotContain(browser.Space.Tabs, row => row.Id == tab.Id);
            Assert.Same(original, Assert.Single(browser.DrawnTabs));
            Assert.Equal(key, browser.Active?.Id);
        }
    }
}
