using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class HistoryCapTests
{
    [Theory]
    [InlineData("serch", "searching", true)]
    [InlineData("seearch", "searching", true)]
    [InlineData("serach", "searching", true)]
    [InlineData("esarch", "searching", true)]
    [InlineData("seorch", "searching", true)]
    [InlineData("seorhc", "searching", false)]
    [InlineData("café", "cafés", true)]
    [InlineData("café", "caéf", true)]
    public void ShortSearchAllowsOneEditAtTheStartOfAWord(string query, string text, bool expected) =>
        Assert.Equal(expected, Fuzzy.Nearly(query, text));

    [Theory]
    [InlineData("igthub projzects")]
    [InlineData("github zprojects")]
    [InlineData("GitHub projects")]
    [InlineData("github café")]
    public void HistoryPrefilterPreservesWordMatchesAndSpellingCorrections(string query)
    {
        const string url = "https://example.test/work";
        var now = DateTimeOffset.UtcNow;
        var title = query.Contains("café") ? "GitHub café" : "GitHub projects";
        var words = query.ToLowerInvariant().Split(' ');
        var matches = Fuzzy.Match(words, title.ToLowerInvariant() + " example.test/work") != null;
        var results = History.Suggestions([new Visit(title, url, now)], query, 10, now);
        Assert.Equal(matches, results.Any(item => item.Url == url));
    }

    [Fact]
    public void NewTabRecentsKeepStableOrderDuplicatesAndTheEightPageCutoff()
    {
        var time = DateTimeOffset.UtcNow;
        var visits = Enumerable.Range(0, 25).Select(n =>
            new Visit($"Page {n}", $"https://reading.test/page-{n}", time.AddMinutes(-n / 3))).ToList();
        visits.Insert(0, new Visit("Invalid", "file:///example", time));
        visits.Insert(0, new Visit("", "https://credit.test/", time));
        visits.Add(new Visit("New title", "https://reading.test/page-12#new", time));
        visits.Add(new Visit("Duplicate", "https://reading.test/page-12/", time));
        visits.Add(new Visit("Newest", "https://reading.test/page-21", time.AddMinutes(1)));
        var ordered = History.Everything(visits).Take(8).ToList();
        for (var skip = 0; skip <= 8; skip++)
        {
            var tabs = ordered.Take(skip).Select(visit => new Tab { Url = visit.Url }).ToArray();
            Assert.Equal(ordered.Skip(skip).Take(3), History.Recent(visits, tabs, false));
            Assert.Empty(History.Recent(visits, tabs, true));
        }
    }

    [Theory]
    [InlineData("musiic", "the music store")]
    [InlineData("githbu web", "github web site")]
    [InlineData("zx", "alphabet")]
    [InlineData("browsr", "browser browser")]
    [InlineData("photographer", "photography")]
    [InlineData("search", "search engine")]
    [InlineData("caf\u00e9", "caf\u00e9 cr\u00e8me")]
    [InlineData("orderr", "ord\u00e9r and order")]
    [InlineData("isuses", "miscellaneous: issues")]
    [InlineData("odcumnet", "text in document")]
    [InlineData("xample", "an example")]
    [InlineData("githbu", "abcggithub gjthub github")]
    [InlineData("ab-cd", "ab.cd abcdef")]
    [InlineData("acheivemnet", "archives: achievement")]
    public void HistoryMatchPreservesExactAndApproximateScores(string query, string text)
    {
        var words = query.Split(' ');
        Assert.Equal(Fuzzy.Match(words, text), Fuzzy.MatchLowercase(words, text, System.Text.Ascii.IsValid(query)));
    }

    [Fact]
    public void FrequentAndRecentPagesSurvivePruningWhileDiskUsesTheScore()
    {
        var library = new Library();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 10; index++)
            for (var repeat = 0; repeat < 5; repeat++)
                library.Record(new Tab { Title = "Favourite", Url = $"https://site{index}.example/" }, now.AddHours(-1));
        for (var index = 10; index < History.Cap + History.Slack + 610; index++)
            library.Record(new Tab { Title = "Once", Url = $"https://site{index}.example/" }, now.AddTicks(index));
        Assert.InRange(library.History.Count, History.Cap, History.Cap + History.Slack);
        Assert.Equal(History.Cap, library.SavedHistory.Count);
        Assert.Equal(10, library.SavedHistory.Count(item => item.Title == "Favourite"));
        Assert.Equal("https://site3.example/", library.Offers("site3.example").First().Url);
    }

    [Fact]
    public void TheNewestPageSurvivesTheCutEvenWhenOlderOnesAreMorePopular()
    {
        var library = new Library();
        var now = DateTimeOffset.UtcNow;
        library.ImportHistory(Enumerable.Range(0, History.Cap + History.Slack)
            .Select(index => new Visit("Old", $"https://site{index}.example/", now.AddDays(-1), 3)));
        Assert.Equal(History.Cap + History.Slack, library.History.Count);
        library.Record(new Tab { Title = "Fresh", Url = "https://fresh.example/" }, now);
        Assert.Equal(History.Cap, library.History.Count);
        Assert.Equal("Fresh", History.Recent(library.History, [], false).First().Title);
        Assert.Equal("Fresh", History.Everything(library.History).First().Title);
        Assert.Equal("Fresh", library.Offers("fresh.exa").First().Label);
    }

    [Fact]
    public void CountsDecayAndUnusedPrefixCreditsDisappear()
    {
        var library = new Library();
        var now = DateTimeOffset.UtcNow;
        library.ImportHistory([
            new Visit("Busy", "https://busy.example/", now.AddDays(-7), 20),
            new Visit("Busyish", "https://busyish.example/", now, 2),
            new Visit("Former", "https://busyformer.example/", now.AddDays(-365), 500)
        ]);
        Assert.Equal(["Busy", "Busyish", "Former"], library.Offers("busy").Select(item => item.Label));
        library.ForgetHistory(library.History.Select(item => item.Key));
        Assert.Empty(library.Offers("busy"));
    }

    [Fact]
    public void MultipleShortcutsShareVisitTotalsIncludingSubdomainsAndPathBoundaries()
    {
        Visit[] history = [
            new("Base", "https://www.atlas.example/maps", DateTimeOffset.UtcNow, 2),
            new("Route", "https://atlas.example/maps/routes", DateTimeOffset.UtcNow, 6),
            new("Not a map", "https://atlas.example/mapspro", DateTimeOffset.UtcNow, 7),
            new("Subdomain", "https://mail.atlas.example/maps", DateTimeOffset.UtcNow, 10)
        ];
        var counts = History.Visits(history, ["atlas.example", "atlas.example/maps", "atlas.example", "other.example"]);
        Assert.Equal(25, counts["atlas.example"]);
        Assert.Equal(8, counts["atlas.example/maps"]);
        Assert.Equal(0, counts["other.example"]);
        var shortcuts = new Dictionary<string, string>
        {
            ["zqz"] = "https://first.example/?q=%s", ["zqsecond"] = "https://atlas.example/?q=%s",
            ["zqthird"] = "https://atlas.example/other?q=%s"
        };
        Assert.Equal("atlas.example", SiteSearch.Match("zq", shortcuts, history)?.Host);
        Assert.Equal("first.example", SiteSearch.Match("zqz", shortcuts, history)?.Host);
    }

    [Fact]
    public void SuggestionScoringCombinesWordsPrefixPopularityTyposAndTitleChanges()
    {
        var library = new Library();
        var now = DateTimeOffset.UtcNow;
        library.ImportHistory([
            new Visit("team / api", "https://git.example/team/api", now, 5),
            new Visit("Fix api", "https://git.example/team/api/-/merge_requests/1", now, 40),
            new Visit("Pipeline · api", "https://git.example/team/api/-/pipelines/2", now, 20),
            new Visit("Old api", "https://git.example/team/api-old/-/merge_requests/9", now),
            new Visit("Rapid", "https://rapid.example/", now, 5),
            new Visit("Swift · Daily", "https://news.example/guide/concurrency", now)
        ]);
        var offers = library.Offers("api").ToArray();
        Assert.Equal("team / api", offers[0].Label);
        Assert.Equal("Fix api", offers[1].Label);
        Assert.Contains(library.Offers("guide swift"), item => item.Label == "Swift · Daily");
        Assert.Contains(library.Offers("concurency"), item => item.Label == "Swift · Daily");
        Assert.DoesNotContain(library.Offers("da"), item => item.Label == "Swift · Daily");
        Assert.Contains(library.Offers("dai"), item => item.Label == "Swift · Daily");
        library.Retitle("https://news.example/guide/concurrency", "Async");
        Assert.DoesNotContain(library.Offers("daily"), item => item.Url.Contains("news.example"));
        Assert.Contains(library.Offers("async"), item => item.Label == "Async");
        Assert.Contains(library.Offers("githb"), item => item.Url == "https://github.com/");
    }
}
