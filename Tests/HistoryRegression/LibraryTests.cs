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

        var imported = new Library();
        imported.ImportHistory([new Visit("Imported", "http://route.example:8080/A?Q=One#later", DateTimeOffset.UtcNow, 4)]);
        Assert.Equal(4, Assert.Single(imported.History).Count);

        var local = new Library();
        foreach (var address in new[]
        {
            "http://localhost:3000/a", "http://localhost:4000/a",
            "http://localhost:3000/A", "http://localhost:4000/A"
        }) local.Record(new Tab { Url = address, Title = address });
        var localPages = local.History.Where(item => new Uri(item.Url).AbsolutePath != "/").ToArray();
        Assert.Equal(4, localPages.Length);
        Assert.Equal(4, localPages.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count());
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

        var visited = new Library();
        for (var n = 0; n < 5; n++) visited.Record(new Tab { Url = "https://x.com/", Title = "X" });
        visited.Record(new Tab { Url = "https://x.com/home", Title = "Home" });
        var options = History.Suggestions(visited.History, "x", 3);
        Assert.Equal("https://x.com/", options[0].Url);
        Assert.Equal(".com", History.Completion("x", options.Select(item => (item.Url, false)))?.Suffix);
        Assert.Null(History.Completion("x", options.Where(item => item.Url.EndsWith("/home", StringComparison.Ordinal))
            .Select(item => (item.Url, false))));
        Assert.Null(History.Completion("q", History.Suggestions([], "q", 3).Select(item => (item.Url, false))));
        Assert.Null(History.Completion("x", [("https://q-test.example/", true), (site, false)]));
        Assert.Equal("com", History.Completion("x.", options.Select(item => (item.Url, false)))?.Suffix);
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

        var legacy = new Library { History =
            [new Visit("Old", "https://user:secret@oldcred.example/page", DateTimeOffset.UtcNow, 4)] };
        legacy.LoadHistory();
        Assert.Equal(4, Assert.Single(legacy.History).Count);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(legacy));
    }

    [Fact]
    public void IdentityIgnoresCredentialsFragmentsAndTrailingSlashes()
    {
        Assert.Equal("https://example.test/team?q=abc", History.Identity("https://a:b@EXAMPLE.test/team///?q=abc#clip"));
        Assert.NotEqual(History.Identity("https://example.test/Page"), History.Identity("https://example.test/page"));
    }

    [Fact]
    public void RecordCreditsEachVisitedOriginAndDoesNotDuplicateDirectHomeVisits()
    {
        var library = new Library();
        foreach (var address in new[]
        {
            "http://origin.example.test:8080/page", "https://origin.example.test:8080/page",
            "https://origin.example.test:9090/page"
        }) library.Record(new Tab { Url = address, Title = "Page" });

        var roots = History.Suggestions(library.History, "origin.example.test", 50)
            .Select(item => new Uri(item.Url)).Where(uri => uri.AbsolutePath == "/").ToArray();
        Assert.Equal(new[] { "http:8080", "https:8080", "https:9090" },
            roots.Select(uri => $"{uri.Scheme}:{uri.Port}").Order(StringComparer.Ordinal));
        Assert.Equal(3, History.Everything(library.History).Count());

        var direct = new Library();
        direct.Record(new Tab { Url = "https://home.example.test/", Title = "Home" });
        direct.Record(new Tab { Url = "https://home.example.test/deep", Title = "Deep page" });
        var home = Assert.Single(direct.History, item => new Uri(item.Url).AbsolutePath == "/");
        Assert.Equal(2, home.Count);
        Assert.Equal("Home", home.Title);

        var canonical = new Library();
        canonical.Record(new Tab { Url = "HTTPS://Normalize.example.test", Title = "First form" });
        canonical.Record(new Tab { Url = "https://normalize.example.test/", Title = "Slash form" });
        var normalized = Assert.Single(canonical.History);
        Assert.Equal(2, normalized.Count);
        Assert.Equal("https://normalize.example.test", normalized.Key);
    }

    [Fact]
    public void LoadingLegacyHistoryRebuildsKeysMergesFragmentsAndMovesOldRootCredits()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(20_000);
        var library = new Library { History =
        [
            new("Upper", "https://legacy.example.test:8080/A?Q=One#first", now, 2),
            new("Lower", "https://legacy.example.test:8080/a?Q=One", now.AddSeconds(1), 3),
            new("Duplicate fragment", "https://legacy.example.test:8080/A?Q=One#again", now.AddSeconds(2), 7),
            new("", "https://site.example.test/", now, 5),
            new("A", "https://www.site.example.test/a", now, 3),
            new("B", "https://www.site.example.test/b", now, 2),
            new("", "https://localhost/", now, 4),
            new("App", "http://localhost:3000/app", now, 4),
            new("", "https://bare.example.test/", now, 6),
            new("X", "https://bare.example.test/x", now, 6),
            new("Titled", "https://titled.example.test/", now, 2),
            new("X", "https://www.titled.example.test/x", now, 2)
        ] };
        library.LoadHistory();

        var legacyPages = library.History.Where(item => new Uri(item.Url).Host == "legacy.example.test").ToArray();
        Assert.Equal(2, legacyPages.Length);
        Assert.Equal(9, Assert.Single(legacyPages, item => new Uri(item.Url).AbsolutePath == "/A").Count);
        Assert.Equal(3, Assert.Single(legacyPages, item => new Uri(item.Url).AbsolutePath == "/a").Count);
        Assert.All(legacyPages, page => Assert.Equal(History.Identity(page.Url), page.Key));

        Uri[] roots(string query) => History.Suggestions(library.History, query, 50).Select(item => new Uri(item.Url))
            .Where(uri => uri.AbsolutePath == "/").ToArray();
        Assert.Equal("www.site.example.test", Assert.Single(roots("site.example")).Host);
        Assert.Equal("http://localhost:3000/", Assert.Single(roots("localhost")).AbsoluteUri);
        Assert.Equal("bare.example.test", Assert.Single(roots("bare.example")).Host);
        Assert.Equal("titled.example.test", Assert.Single(roots("titled.example")).Host);
    }

    [Fact]
    public void SuggestionsKeepCaseSensitiveVariantsAndCompleteSafelyAcrossHostCaseAndWww()
    {
        var library = new Library();
        foreach (var address in new[]
        {
            "https://suggest.example.test/A?Q=One", "https://suggest.example.test/a?Q=One",
            "https://suggest.example.test/A?q=One"
        }) library.Record(new Tab { Url = address, Title = address });
        var options = History.Suggestions(library.History, "SUGGEST.EXAMPLE.TEST", 50);
        Assert.Contains(options, item => new Uri(item.Url).AbsolutePath == "/A");
        Assert.Equal(options.Count, options.Select(item => History.Identity(item.Url)).Distinct().Count());
        var upper = Assert.Single(options, item => new Uri(item.Url).AbsolutePath == "/A" && new Uri(item.Url).Query == "?Q=One");
        Assert.Equal("/A?Q=One", History.Completion("SUGGEST.EXAMPLE.TEST", [(upper.Url, false)])?.Suffix);
        Assert.Null(History.Completion("suggest.example.test/a?Q=", [(upper.Url, false)]));
        Assert.Null(History.Completion("suggest/A", [(upper.Url, false)]));

        var www = new Library();
        www.Record(new Tab { Url = "https://www.apple-test.example/iPhone", Title = "iPhone" });
        var wwwOptions = History.Suggestions(www.History, "apple-t", 3);
        Assert.Equal("est.example", History.Completion("apple-t", wwwOptions.Select(item => (item.Url, false)))?.Suffix);
        Assert.Equal("est.example", History.Completion("www.apple-t", wwwOptions.Select(item => (item.Url, false)))?.Suffix);
        var phone = Assert.Single(wwwOptions, item => new Uri(item.Url).AbsolutePath == "/iPhone");
        Assert.Equal("hone", History.Completion("apple-test.example/iP", [(phone.Url, false)])?.Suffix);
        Assert.Null(History.Completion("apple-test.example/ip", [(phone.Url, false)]));

        var schemes = new[] { "http://scheme-id.example.test:3000/a?Q=One", "https://scheme-id.example.test:3000/a?Q=One" };
        var schemeHistory = new Library();
        foreach (var address in schemes) schemeHistory.Record(new Tab { Url = address, Title = address });
        var schemeOptions = History.Suggestions(schemeHistory.History, "scheme-id.example.test", 50)
            .Where(item => new Uri(item.Url).AbsolutePath == "/a" && new Uri(item.Url).Query == "?Q=One").ToArray();
        Assert.Equal(2, schemeOptions.Select(item => new Uri(item.Url).Scheme).Distinct().Count());
        Assert.Equal(2, schemeOptions.Select(item => History.Identity(item.Url)).Distinct().Count());
        foreach (var candidate in schemeOptions)
        {
            var editable = Address.Editable(new Uri(candidate.Url));
            var typed = editable[..^1];
            var ending = History.Completion(typed, [(candidate.Url, false)]);
            Assert.NotNull(ending);
            Assert.True(Address.TryNavigate(typed + ending!.Suffix, out var completed));
            Assert.Equal(History.Identity(candidate.Url), History.Identity(completed.AbsoluteUri));
        }

        var plain = new Library();
        plain.Record(new Tab { Url = "http://www.plain-test.example/", Title = "Plain" });
        Assert.Null(History.Completion("plain-t", History.Suggestions(plain.History, "plain-t", 3).Select(item => (item.Url, false))));
        var visitedKnown = new Library();
        visitedKnown.Record(new Tab { Url = "https://github.com/", Title = "GitHub home" });
        Assert.DoesNotContain(History.Suggestions(visitedKnown.History, "github", 50), item => item.Label == "GitHub");
        Assert.Contains(History.Suggestions([], "githb", 5), item => item.Url == "https://github.com/");
    }

    [Fact]
    public void SuggestionSearchFindsTitlesPathsAndTyposAndRanksByFitAndPopularity()
    {
        var library = new Library();
        library.Record(new Tab { Url = "https://news.example-test.org/", Title = "Hacker Daily" });
        library.Record(new Tab { Url = "https://docs.example-test.org/guide/concurrency", Title = "Swift Guide" });
        for (var n = 0; n < 3; n++) library.Record(new Tab { Url = "https://hackerspace.example/", Title = "Space" });
        Assert.Contains(History.Suggestions(library.History, "daily", 5), item => new Uri(item.Url).Host == "news.example-test.org");
        Assert.Contains(History.Suggestions(library.History, "concurrency", 5), item => new Uri(item.Url).AbsolutePath == "/guide/concurrency");
        Assert.Contains(History.Suggestions(library.History, "concurency", 5), item => new Uri(item.Url).AbsolutePath == "/guide/concurrency");
        Assert.Contains(History.Suggestions(library.History, "guide swift", 5), item => new Uri(item.Url).AbsolutePath == "/guide/concurrency");
        Assert.DoesNotContain(History.Suggestions(library.History, "guide kotlin", 5), item => new Uri(item.Url).AbsolutePath == "/guide/concurrency");
        Assert.Equal("hackerspace.example", new Uri(History.Suggestions(library.History, "hacker", 5)[0].Url).Host);
        Assert.Null(History.Completion("daily", History.Suggestions(library.History, "daily", 5).Select(item => (item.Url, false))));
        Assert.DoesNotContain(History.Suggestions(library.History, "da", 5), item => item.Label.Contains("Daily", StringComparison.Ordinal));
        Assert.Contains(History.Suggestions(library.History, "dai", 5), item => item.Label.Contains("Daily", StringComparison.Ordinal));

        var slip = new Library();
        slip.Record(new Tab { Url = "https://wiki.example/notes", Title = "Pipline notes" });
        for (var n = 0; n < 40; n++) slip.Record(new Tab { Url = "https://git.example/team/api/-/pipelines", Title = "Pipelines" });
        Assert.Equal("https://git.example/team/api/-/pipelines", History.Suggestions(slip.History, "pipline", 5)[0].Url);

        var many = new Library();
        for (var n = 0; n < 50; n++) many.Record(new Tab { Url = "https://git.example/old/api" });
        for (var n = 0; n < 500; n++) many.Record(new Tab { Url = "https://git.example/team/api" });
        Assert.Equal("https://git.example/team/api", History.Suggestions(many.History, "api", 5)[0].Url);

        var fit = new Library();
        foreach (var page in new[] { "https://api.example/", "https://dev-api.example/", "https://git.example/team/api", "https://rapid.example/" })
            fit.Record(new Tab { Url = page });
        var ranked = History.Suggestions(fit.History, "api", 5).Select(item => item.Url).ToArray();
        Assert.StartsWith("https://api.example", ranked[0], StringComparison.Ordinal);
        Assert.StartsWith("https://dev-api.example", ranked[1], StringComparison.Ordinal);
        Assert.True(Array.IndexOf(ranked, "https://git.example/team/api") < Array.FindIndex(ranked, item => item.StartsWith("https://rapid", StringComparison.Ordinal)));

        var tie = new Library();
        tie.Record(new Tab { Url = "https://git.example/team/api/-/pipelines", Title = "" });
        tie.Record(new Tab { Url = "https://wiki.example/notes", Title = "Pipline" });
        Assert.Equal("https://wiki.example/notes", History.Suggestions(tie.History, "pipline", 5)[0].Url);

        var under = new Library();
        for (var n = 0; n < 5; n++) under.Record(new Tab { Url = "https://git.example/team/api", Title = "team / api" });
        for (var n = 0; n < 40; n++) under.Record(new Tab { Url = "https://git.example/team/api/-/merge_requests/1", Title = "Fix api" });
        for (var n = 0; n < 20; n++) under.Record(new Tab { Url = "https://git.example/team/api/-/pipelines/2", Title = "Pipeline · api" });
        under.Record(new Tab { Url = "https://git.example/team/api-old/-/merge_requests/9", Title = "Old api" });
        for (var n = 0; n < 5; n++) under.Record(new Tab { Url = "https://rapid.example/", Title = "Rapid" });
        var repo = History.Suggestions(under.History, "api", 3).Select(item => item.Url).ToArray();
        Assert.Equal("https://git.example/team/api", repo[0]);
        Assert.Equal("https://git.example/team/api/-/merge_requests/1", repo[1]);
    }

    [Fact]
    public void LoadingLegacyCountsClampsNegativeAndSaturatesOversizedHistory()
    {
        var now = DateTimeOffset.UtcNow;
        var library = new Library { History =
        [
            new("Big", "https://big.example.test/", now, int.MaxValue),
            new("Big duplicate", "https://big.example.test/#again", now.AddSeconds(1), int.MaxValue),
            new("Negative", "https://neg.example.test/", now, -5)
        ] };
        library.LoadHistory();
        library.Record(new Tab { Url = "https://big.example.test/", Title = "Big" });
        Assert.Equal(History.MostVisits, Assert.Single(library.History, item => new Uri(item.Url).Host == "big.example.test").Count);
        Assert.Equal(0, Assert.Single(library.History, item => new Uri(item.Url).Host == "neg.example.test").Count);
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
