using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class LibraryTests
{
    [Fact]
    public void SchemesPortsPathAndQueryCaseRemainIndependentThroughRetitleAndRemoval()
    {
        var library = new Library();
        string[] urls = [
            "https://route.example:8080/A?Q=One", "http://route.example:8080/A?Q=One",
            "https://route.example:9090/A?Q=One", "https://route.example:8080/a?Q=One",
            "https://route.example:8080/A?q=One", "https://route.example:8080/A?Q=one"
        ];
        foreach (var url in urls) library.Record(new Tab { Title = "Original", Url = url });
        library.Record(new Tab { Title = "Repeated", Url = urls[0] + "#section" });
        library.Retitle(urls[1], "HTTP");
        var visible = History.Everything(library.History).ToDictionary(page => page.Key);
        Assert.Equal(6, visible.Count);
        Assert.Equal(2, visible[urls[0]].Count);
        Assert.Equal("Repeated", visible[urls[0]].Title);
        Assert.Equal("HTTP", visible[urls[1]].Title);
        var roots = History.Suggestions(library.History, "ROUTE.EXAMPLE", 50)
            .Select(item => new Uri(item.Url)).Where(uri => uri.AbsolutePath == "/").ToArray();
        Assert.Equal(3, roots.Distinct().Count());
        library.ForgetHistory([urls[1]]);
        Assert.DoesNotContain(library.History, row => row.Url.StartsWith("http://", StringComparison.Ordinal));
        Assert.Equal(5, History.Everything(library.History).Count());
    }

    [Fact]
    public void TrailingSlashesFoldIntoTheLatestAddressWithoutReplacingANonemptyTitle()
    {
        const string page = "https://slash.example/team/api";
        var now = DateTimeOffset.UtcNow;
        var library = new Library { History = [
            new("Repo", page, now.AddMinutes(-1), 7), new("", page + "/", now, 6)
        ] };
        library.LoadHistory();
        var merged = Assert.Single(library.History);
        Assert.Equal(page, merged.Key);
        Assert.Equal(page + "/", merged.Url);
        Assert.Equal("Repo", merged.Title);
        Assert.Equal(13, merged.Count);
        foreach (var suffix in new[] { "?tab=1", "/?tab=1" })
            library.Record(new Tab { Url = page + suffix, Title = "Details" });
        Assert.Equal(2, library.History.Single(row => row.Key == page + "?tab=1").Count);
    }

    [Fact]
    public void OneLetterCanOnlyFinishTheFirstVisitedHomeAndLongerPrefixesKeepRouteCase()
    {
        const string site = "https://x.com/";
        Assert.Equal(".com", History.Completion("X", [(site, false)])?.Suffix);
        Assert.Null(History.Completion("x", [(site + "home", false), (site, false)]));
        Assert.Null(History.Completion("x", [("https://q.example/", true), (site, false)]));
        const string page = "https://www.route.example/A?Q=One";
        Assert.Equal("/A?Q=One", History.Completion("ROUTE.EXAMPLE", [(page, false)])?.Suffix);
        Assert.Null(History.Completion("route.example/a?Q=", [(page, false)]));
        Assert.Null(History.Completion("route.example/A?q=", [(page, false)]));
        Assert.Null(History.Completion("route/A", [(page, false)]));
        Assert.Null(History.Completion("plain-t", [("http://www.plain-test.example/", false)]));
    }

    [Fact]
    public void CredentialsAreRemovedFromImportedRecordedAndRetitledAddresses()
    {
        const string url = "https://user:secret@cred.example/page";
        var library = new Library();
        library.Record(new Tab { Url = url, Title = "First" });
        library.Retitle(url, url);
        var other = url + "-other";
        library.ImportHistory([new Visit(other, other, DateTimeOffset.UtcNow)]);
        Assert.Equal(2, History.Everything(library.History).Count());
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(library));
        Assert.All(library.Offers("cred.example"), item => Assert.DoesNotContain("secret", item.Label));
    }

    [Fact]
    public void IdentityIgnoresCredentialsFragmentsAndTrailingSlashes()
    {
        Assert.Equal("https://example.test/team?q=abc", History.Identity("https://a:b@EXAMPLE.test/team///?q=abc#clip"));
        Assert.NotEqual(History.Identity("https://example.test/Page"), History.Identity("https://example.test/page"));
    }

    [Fact]
    public void RecentPlacesExcludeOpenPagesDuplicatesAndPrivateTabs()
    {
        var tabs = new[] { new Tab { Url = "https://example.test/open#heading" } };
        var visits = new[] { "open", "one", "one/", "two", "three", "four" }
            .Select((name, n) => new Visit(name, "https://example.test/" + name, DateTimeOffset.UtcNow.AddMinutes(-n))).ToList();
        Assert.Equal(["one", "two", "three"], History.Recent(visits, tabs, false).Select(visit => visit.Title));
        Assert.Empty(History.Recent(visits, tabs, true));
    }

    [Fact]
    public void MatchingOpenTabsRankWordStartsAndCapPinsSeparately()
    {
        var tabs = Enumerable.Range(0, 10).Select(n => new Tab { Title = "Main notes " + n,
            Url = $"https://example.test/{n}", Pinned = n > 4, LastUsed = DateTimeOffset.UnixEpoch.AddDays(n) }).ToArray();
        tabs[8].Private = true;
        tabs[0].Name = "Notes first";
        Assert.Equal([tabs[0], tabs[3], tabs[2], tabs[9], tabs[7]], History.TabOffers("notes", tabs, tabs[4]));
        Assert.Empty(History.TabOffers("x", tabs, tabs[4]));
        Assert.Empty(History.TabOffers("notes", tabs, tabs[8]));
    }

    [Fact]
    public void BookmarkHtmlRoundTripsFoldersAndRejectsUnsafeSchemes()
    {
        const string input = """
            <DL><p><DT><H3>Search &amp; Work</H3><DL><p>
            <DT><A HREF="https://example.test/?a=1&amp;b=2">One &lt; Two</A>
            <DT><A HREF="javascript:alert(1)">Unsafe</A>
            <DT><A HREF="file:///C:/test">File</A></DL><p></DL><p>
            """;
        var bookmark = Assert.Single(Library.ImportBookmarks(input));
        Assert.Equal(new Bookmark("One < Two", "https://example.test/?a=1&b=2", "Search & Work"), bookmark);
        Assert.Equal(bookmark, Assert.Single(Library.ImportBookmarks(Library.ExportBookmarks([bookmark]))));
    }

    [Fact]
    public void HistoryDoesNotRecordPrivateLocalOrBlankTabs()
    {
        var library = new Library();
        library.Record(new Tab { Private = true, Url = "https://private.example/" });
        library.Record(new Tab { Url = "file:///C:/file.html" });
        library.Record(new Tab());
        library.Record(new Tab { Url = "https://one.example/", Title = "One" });
        library.Record(new Tab { Url = "https://one.example/", Title = "Updated" });
        Assert.Equal("Updated", Assert.Single(library.History).Title);
        Assert.Equal("https://one.example/", Assert.Single(library.Offers("Updated")).Url);
    }

    [Fact]
    public void AddressOffersPreferExactMatchesAndForgiveTypos()
    {
        var library = new Library { Bookmarks = [new Bookmark("Downloads", "https://example.test/downloads")] };
        Assert.Equal("Downloads", Assert.Single(library.Offers("dwonloads")).Label);
        Assert.Equal("Downloads", Assert.Single(library.Offers("dwn")).Label);
        Assert.Empty(library.Offers("qz"));
    }

    [Fact]
    public void NetworkBlockerRespectsDomainBoundariesAndFirstPartyPages()
    {
        var tracker = new Uri("https://stats.doubleclick.net/track");
        Assert.True(Shield.Blocks(tracker, new Uri("https://example.org")));
        Assert.False(Shield.Blocks(tracker, new Uri("https://doubleclick.net")));
        Assert.False(Shield.Blocks(new Uri("https://not-doubleclick.net/a"), new Uri("https://example.org")));
        Assert.Contains(".adsbygoogle", Shield.Cosmetics);
    }

    [Theory]
    [InlineData("https://example.test/?a=1&utm_source=test&gclid=2&b=a%2Fb#part", "https://example.test/?a=1&b=a%2Fb#part")]
    [InlineData("https://example.test/?utm_source=test&sig=keep", "https://example.test/?utm_source=test&sig=keep")]
    [InlineData("https://youtu.be/watch?si=who", "https://youtu.be/watch")]
    [InlineData("https://example.test/?si=value", "https://example.test/?si=value")]
    public void CleanAddressDoesNotChangeFunctionalParametersOrSignedUrls(string input, string expected) =>
        Assert.Equal(expected, Shield.CleanLink(new Uri(input)).AbsoluteUri);

    [Fact]
    public void StoreKeepsTheLastReadableVersionAfterAFailedRead()
    {
        var directory = Path.Combine(Path.GetTempPath(), "search-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Store(directory);
            Assert.Equal(Look.System, store.Read("preferences", () => new Preferences()).Look);
            store.Write("preferences", new Preferences { Look = Look.Dark });
            store.Write("preferences", new Preferences { Look = Look.Light });
            File.WriteAllText(Path.Combine(directory, "preferences.json"), "{");
            Assert.Equal(Look.Dark, store.Read("preferences", () => new Preferences()).Look);
            Assert.Contains("preferences", store.ReadWarning);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
