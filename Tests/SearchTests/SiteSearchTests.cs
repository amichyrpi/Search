using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SiteSearchTests
{
    [Fact]
    public void DescriptionCanOnlyNameItsOwnSiteAndUsesTheVerifiedHostForTheLabel()
    {
        var page = new Uri("https://www.example.org/");
        var site = SiteSearch.ParseDescription(page, Description("https://search.example.org/find?q={searchTerms}&amp;lang={language?}"));
        Assert.NotNull(site);
        Assert.Equal("example.org", site.Name);
        Assert.Equal("https://search.example.org/find?q=%s&lang=", site.Template);
        foreach (var template in new[] { "https://different.example/?q={searchTerms}", "https://example.org/?q={other}",
            "https://example.org/?q={searchTerms}&amp;title={title}", "https://example.org/?q={searchTerms}{searchTerms}" })
            Assert.Null(SiteSearch.ParseDescription(page, Description(template)));
        Assert.Null(SiteSearch.ParseDescription(page, Description(site.Template, "POST")));
        Assert.Null(SiteSearch.ParseDescription(page, new byte[65537]));
        Assert.Null(SiteSearch.ParseDescription(page, "<!DOCTYPE a><a/>"u8.ToArray()));
        Assert.False(SiteSearch.CanDiscover(new Uri("http://atlas.example/"), []));
        Assert.False(SiteSearch.CanDiscover(new Uri("https://atlas.example/posts"), []));
        Assert.False(SiteSearch.CanDiscover(new Uri("https://www.youtube.com/"), []));
        Assert.False(SiteSearch.CanDiscover(page, [site]));
        Assert.False(SiteSearch.SameSite("alpha.github.io", new Uri("https://beta.github.io/")));
        Assert.False(SiteSearch.SameSite("atlas.example", new Uri("https://search.atlas.example/")));
    }

    [Fact]
    public async Task DiscoveryChecksEveryRedirectBeforeSendingAnotherRequest()
    {
        var page = new Uri("https://atlas.example/");
        var requests = new List<Uri>();
        var site = await SiteSearch.Discover(page, new Uri(page, "/description"), Fetch, CancellationToken.None);
        Assert.Equal("atlas.example", site?.Host);
        Assert.Equal([new Uri(page, "/description"), new Uri(page, "/result")], requests);
        Assert.Null(await SiteSearch.Discover(page, new Uri(page, "/outside"), Fetch, CancellationToken.None));
        Assert.Equal(3, requests.Count);
        Assert.Null(await SiteSearch.Discover(page, new Uri("http://atlas.example/"), Fetch, CancellationToken.None));
        Assert.Null(await SiteSearch.Discover(page, new Uri("/description", UriKind.Relative), Fetch, CancellationToken.None));
        Assert.Equal(3, requests.Count);

        Task<SearchResponse?> Fetch(Uri target, string? accept, int limit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Null(accept);
            Assert.Equal(64 * 1024, limit);
            requests.Add(target);
            return Task.FromResult<SearchResponse?>(target.AbsolutePath switch
            {
                "/result" => new(200, null, Description("https://atlas.example/?q={searchTerms}")),
                "/outside" => new(302, new Uri("https://different.example/"), []),
                _ => new(307, new Uri("/result", UriKind.Relative), [])
            });
        }
    }

    [Fact]
    public void RecentLearnedSitesReplaceTheOldestAndCannotClaimAnotherName()
    {
        var library = new Library();
        for (var n = 0; n < 42; n++)
            library.KeepSearch(new SearchSite("Other", $"site{n}.example", $"https://site{n}.example/?q=%s"));
        Assert.Equal(40, library.LearnedSearches.Count);
        Assert.Equal("site2.example", library.LearnedSearches[0].Name);
        library.KeepSearch(new SearchSite("Fake", "site2.example", "https://site2.example/other?q=%s"));
        Assert.Equal("https://site2.example/?q=%s", library.LearnedSearches[0].Template);
    }

    private static byte[] Description(string template, string method = "GET") => System.Text.Encoding.UTF8.GetBytes($"""
        <OpenSearchDescription xmlns="http://a9.com/-/spec/opensearch/1.1/">
          <ShortName>Someone else's name</ShortName>
          <Url type="text/html" method="{method}" template="{template}"/>
        </OpenSearchDescription>
        """);

    [Fact]
    public void KeywordSiteShortcutCanBeOfferedByItsKeyword()
    {
        var shortcuts = new Dictionary<string, string> { ["grk"] = "https://grok.com/?q=%s" };
        var site = SiteSearch.Match("gr", shortcuts);
        Assert.NotNull(site);
        Assert.Equal("Grok", site.Name);
        Assert.Equal("grok.com", site.Host);
        Assert.Equal(shortcuts["grk"], site.Template);
        Assert.Equal(["grk"], site.Aliases);
    }

    [Theory]
    [InlineData("AC%2FDC", "AC/DC")]
    [InlineData("daft%20punk", "daft punk")]
    [InlineData("a/b", null)]
    public void PathSearchDecodesOnlyOneSegment(string path, string? expected)
    {
        var site = SiteSearch.BuiltIn.Single(item => item.Host == "open.spotify.com");
        Assert.Equal(expected, SiteSearch.Words(new Uri("https://open.spotify.com/search/" + path), site.Template));
    }

    [Fact]
    public void GeneratedSitesAndAliasesMatchTheRelease()
    {
        Assert.Equal(16, SiteSearch.BuiltIn.Count);
        Assert.Equal("youtube.com", SiteSearch.Match("yt", [])?.Host);
        Assert.Equal("Google Maps", SiteSearch.Match("google m", [])?.Name);
        Assert.Equal("Figma Community", SiteSearch.Match("figma com", [])?.Name);
        Assert.Null(SiteSearch.Match("red panda", []));
        Assert.Null(SiteSearch.Match("g", []));
        Assert.Null(SiteSearch.Match("git/", []));
        Assert.Null(SiteSearch.Match("bank", [], learned: [new SearchSite("Bank", "example.com", "https://example.com/?q=%s")]));
    }

    [Fact]
    public void QuerySearchHonorsTheSitePortAndPathAndDeduplicatesPastSearches()
    {
        const string template = "https://www.example.org/search?q=%s";
        var site = new SearchSite("Example", "example.org", template);
        Assert.Equal("one two+three", SiteSearch.Words(new Uri("https://example.org/search/?q=one+two%2Bthree"), template));
        Assert.Null(SiteSearch.Words(new Uri("https://example.org:8080/search?q=cat"), template));
        Assert.Null(SiteSearch.Words(new Uri("https://example.org/other?q=cat"), template));
        Assert.Null(SiteSearch.Words(new Uri("https://another.org/search?q=cat"), template));
        Assert.Null(SiteSearch.Words(new Uri("https://example.org/search?q=a%0Ab"), template));
        var visits = new[] { "red+panda", "RED%20panda", "red+fox" }.Select((query, index) =>
            new Visit("Result", "https://example.org/search?q=" + query, DateTimeOffset.UnixEpoch.AddDays(-index)));
        Assert.Equal(["red panda", "red fox"], SiteSearch.Past(site, visits));
        var emoji = string.Concat(Enumerable.Repeat("🍵", 200));
        Assert.Equal(emoji, SiteSearch.Words(site.Url(emoji)!, template));
        Assert.Null(SiteSearch.Words(site.Url(emoji + "🍵")!, template));
    }

    [Fact]
    public void PastSearchesAreScopedToTheTemplateAndCurrentHistory()
    {
        var library = new Library();
        var site = new SearchSite("Docs", "docs.example", "https://docs.example/search?q=%s");
        var other = new SearchSite("Docs", "docs.example", "https://docs.example/read?q=%s");
        library.History.Add(new Visit("Docs", site.Url("first")!.AbsoluteUri, DateTimeOffset.UtcNow));
        var words = library.PastSearches(site);
        Assert.Equal(["first"], words);
        Assert.Same(words, library.PastSearches(site));
        Assert.Empty(library.HistoryFor(Guid.NewGuid()).PastSearches(site));
        library.History[0] = new Visit("Docs", site.Url("second")!.AbsoluteUri, DateTimeOffset.UtcNow);
        Assert.Equal(["second"], library.PastSearches(site));
        Assert.Empty(library.PastSearches(other));
        Assert.Equal(["second"], library.PastSearches(site));
        library.ForgetVisitsSince(null);
        Assert.Empty(library.PastSearches(site));
    }

    [Fact]
    public void PastSearchesReadTheReleaseRedditGoogleAndSpotifyExamples()
    {
        var reddit = SiteSearch.Match("reddit", [])!;
        var visits = Visits("https://www.reddit.com/search/?q=naruto%20ending&type=link",
            "https://reddit.com/search?q=naruto+vs+one+piece", "https://www.reddit.com/r/Naruto/search/?q=naruto%20art",
            "https://www.reddit.com/search/?q=Naruto%20ending", "https://www.reddit.com/search/?q=boruto",
            "https://evil.example/search/?q=naruto%20elsewhere", "https://www.reddit.com/search/?q=naruto");
        Assert.Equal(["naruto ending", "naruto vs one piece", "boruto", "naruto"], SiteSearch.Past(reddit, visits));
        Assert.Null(SiteSearch.Words(new Uri("https://www.reddit.com/r/Naruto/"), reddit.Template));
        Assert.Equal("naruto shippuden", SiteSearch.Words(new Uri("https://www.google.com/search?q=naruto+shippuden&sca_esv=1"),
            SearchEngine.BuiltIn[0].Template));
        Assert.Equal(["daft punk"], SiteSearch.Past(SiteSearch.Match("spotify", [])!,
            Visits("https://open.spotify.com/search/daft%20punk", "https://open.spotify.com/search/daft%20punk/albums")));

        static IEnumerable<Visit> Visits(params string[] urls) => urls.Select((url, index) =>
            new Visit("Result", url, DateTimeOffset.UnixEpoch.AddDays(-index)));
    }
}
