using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TidyTitlesSearchTests
{
    private const string Raw = "Screen sharing pill: add a ✕ to hide it by harshith-ashok · Pull Request #1592 · driceroland/Search";
    private const string PageUrl = "https://github.example/pull";

    [Fact]
    public void OpenTabRankingKeepsStableLimitsAndTracksNavigationAndRenames()
    {
        var now = DateTimeOffset.UtcNow;
        var tabs = Enumerable.Range(0, 60).Select(i => new Tab
        {
            Url = $"https://site{i}.example/page",
            Title = i % 3 == 0 ? "Test title" : "Another test",
            LastUsed = now.AddMinutes(-(i % 5)),
            Pinned = i % 2 == 0,
            Private = i % 7 == 0
        }).ToArray();
        foreach (var active in new[] { tabs[0], tabs[1] })
        {
            var ordered = tabs.Where(tab => tab != active && tab.Private == active.Private)
                .OrderByDescending(tab => tab.Title!.StartsWith("Test", StringComparison.Ordinal))
                .ThenByDescending(tab => tab.LastUsed).ToArray();
            Assert.Equal(ordered.Where(t => !t.IsPin).Take(3).Concat(ordered.Where(t => t.IsPin).Take(2)),
                History.TabOffers("test", tabs, active));
        }
        var target = tabs[2];
        Assert.Same(target, Assert.Single(History.TabOffers("site2.example", tabs, null)));
        target.Url = "https://changed.example/path";
        target.Name = "Fresh name";
        Assert.Empty(History.TabOffers("site2.example", tabs, null));
        Assert.Same(target, Assert.Single(History.TabOffers("changed.example", tabs, null)));
        Assert.Same(target, Assert.Single(History.TabOffers("fresh", tabs, null)));
        // A combining mark doesn't turn one letter into a two-character substring query.
        target.Name = "Cafe\u0301s";
        Assert.Equal(0, TidyTitles.Relevance(target, "e\u0301", ["e\u0301"]));
        Assert.Equal(1, TidyTitles.Relevance(target, "e\u0301s", ["e\u0301s"]));
    }

    [Fact]
    public async Task SearchFindsWordsCutByTidyTitle()
    {
        var tab = new Tab { Url = PageUrl, Title = Raw };
        var titles = FakeTidyTitles();
        titles.Turned(true, [tab]);
        try
        {
            await TidyTitlesTests.Until(() => tab.Label == "Tidy Screen sharing pill");
            Assert.DoesNotContain("1592", tab.Label);
            Assert.DoesNotContain("harshith", tab.Label, StringComparison.OrdinalIgnoreCase);
            Assert.True(TidyTitles.Relevance(tab, "1592", ["1592"]) > 0);
            Assert.True(TidyTitles.Relevance(tab, "harshith", ["harshith"]) > 0);
            Assert.True(TidyTitles.Relevance(tab, "screen 1592", ["screen", "1592"]) > 0);
            Assert.True(TidyTitles.Relevance(tab, "github.example/pull", ["github.example/pull"]) > 0);

            var byNumber = Assert.Single(History.TabOffers("1592", [tab], null));
            Assert.Equal(tab.Id, byNumber.Id);
            Assert.Equal("Tidy Screen sharing pill", byNumber.Label);
            Assert.Same(tab, Assert.Single(History.TabOffers("harshith", [tab], null)));

            tab.Name = "My PR";
            Assert.Equal(0, TidyTitles.Relevance(tab, "harshith", ["harshith"]));
            Assert.Empty(History.TabOffers("harshith", [tab], null));
            Assert.True(TidyTitles.Relevance(tab, "my pr", ["my", "pr"]) > 0);
            Assert.Same(tab, Assert.Single(History.TabOffers("github.example/pull", [tab], null)));
        }
        finally { titles.Turned(false, [tab]); }
    }

    [Fact]
    public async Task CopiedLinksAndNewTabTilesUseThePageTitle()
    {
        var tab = new Tab { Url = PageUrl, Title = Raw };
        var titles = FakeTidyTitles();
        titles.Turned(true, [tab]);
        try
        {
            await TidyTitlesTests.Until(() => tab.Label == "Tidy Screen sharing pill");
            Assert.Equal(Raw, tab.OwnTitle);

            var library = new Library();
            Assert.Null(library.SaveTile(tab.OwnTitle, tab.Url));
            var tile = Assert.Single(library.Tiles());
            Assert.Equal(TileName.Clean(Raw), tile.Title);
            Assert.NotEqual(TileName.Clean(tab.Label), tile.Title);
            Assert.Equal($"[{Raw}]({PageUrl})", TidyTitles.MarkdownLink(tab));

            tab.Name = "My [PR] \\ notes";
            Assert.Equal(tab.Name, tab.OwnTitle);
            Assert.Equal($"[My \\[PR\\] \\\\ notes]({PageUrl})", TidyTitles.MarkdownLink(tab));
        }
        finally { titles.Turned(false, [tab]); }
    }

    [Fact]
    public async Task SearchSiteTabsMatchTheirTermsAndUrlWithoutExposingQueryInPlace()
    {
        const string query = "sourdough recipe";
        const string url = "https://www.google.com/search?q=sourdough+recipe#results";
        var tab = new Tab { Url = url, Title = "Sourdough recipe for a naturally leavened country loaf - Google Search" };
        var titles = FakeTidyTitles("Country loaf");
        titles.Turned(true, [tab]);
        try
        {
            await TidyTitlesTests.Until(() => tab.Label == "Country loaf");
            Assert.Equal("www.google.com/search", TidyTitles.Place(new(url)));
            Assert.Same(tab, Assert.Single(History.TabOffers(query, [tab], null)));
            Assert.Same(tab, Assert.Single(History.TabOffers("google.com/search", [tab], null)));
            Assert.Same(tab, Assert.Single(History.TabOffers("naturally leavened", [tab], null)));
            Assert.Same(tab, Assert.Single(History.TabOffers("country loaf", [tab], null)));
            tab.Name = "Bread";
            Assert.Empty(History.TabOffers("naturally leavened", [tab], null));
            Assert.Same(tab, Assert.Single(History.TabOffers("google.com/search", [tab], null)));
        }
        finally { titles.Turned(false, [tab]); }
    }

    private static TidyTitles FakeTidyTitles(string answer = "Tidy Screen sharing pill") =>
        new((_, _, _) => Task.FromResult<string?>(answer), TimeSpan.FromMilliseconds(10));
}
