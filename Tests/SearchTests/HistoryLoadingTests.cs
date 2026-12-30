using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class HistoryLoadingTests : IDisposable
{
    private const string Profile = "library-Default";
    private readonly string directory = Directory.CreateTempSubdirectory("search-history-").FullName;
    private string FileName => Path.Combine(directory, Profile + ".json");

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private static Library Open(Store store)
    {
        var library = store.Read(Profile, () => new Library());
        library.LoadHistory();
        return library;
    }

    [Fact]
    public void RebuiltSuggestionsTrackTitlesWeightsDeletionAndSameLengthReplacement()
    {
        var now = DateTimeOffset.UtcNow;
        var library = new Library();
        const string url = "https://address.test/projects";
        library.History =
        [
            new("Old heading", url, now, 3),
            new("A project", url + "/project#one", now),
            new("More projects", "https://project.test/", now, 2),
            new("", "https://other.test/projects", now)
        ];
        CheckIndex();
        library.Retitle(url, "New heading");
        library.Record(new Tab { Title = "A project", Url = url + "/project#two" });
        CheckIndex();
        library.History.Reverse();
        library.History[0] = new("Replacement", "https://changed.test/projects", now, 100);
        CheckIndex();
        library.ForgetHistory([History.Identity(url)]);
        CheckIndex();
        library.ForgetHistorySince(null);
        CheckIndex();

        void CheckIndex()
        {
            foreach (var query in new[] { "addr", "project", "heading", "new", "replacement", "changed", "projetc" })
                Assert.Equal(History.Suggestions(library.History, query, 3), library.HistorySuggestions(query));
        }
    }

    [Fact]
    public void LoadingRechecksCopiedUrlsAndStillCleansNoncanonicalVisits()
    {
        var now = DateTimeOffset.UtcNow;
        var original = new Visit("Original", "https://first.example/", now);
        var library = new Library
        {
            History =
            [
                original,
                original with { Url = "https://second.example/" },
                new("Third", "https://name:password@third.example/path", now, -5),
                new("Invalid", "file:///example", now)
            ]
        };
        library.LoadHistory();
        Assert.Equal(3, library.History.Count);
        Assert.Equal(3, library.History.Select(item => item.Key).Distinct().Count());
        Assert.All(library.History, item => Assert.Equal(History.Identity(item.Url), item.Key));
        Assert.Equal(0, library.History.Single(item => item.Url == "https://third.example/path").Count);
    }

    [Fact]
    public void FirstEditsToAFullProfileSurviveSavingAndReindexing()
    {
        var now = DateTimeOffset.UtcNow;
        static string Page(int index) => $"https://site{index}.example/article/{index}";
        var seed = new Library();
        seed.ImportHistory(Enumerable.Range(0, 2000).Select(index =>
            new Visit($"Page {index} " + new string('x', 350), Page(index), now.AddDays(-1))));
        var store = new Store(directory);
        store.Write(Profile, seed);
        var library = Open(store);
        Assert.Contains(library.Offers("site1999.example"), row => row.Url == Page(1999));
        library.Record(new Tab { Url = Page(0), Title = "Again" }, now);
        library.ImportHistory([new Visit("Imported", Page(1), now, 30)]);
        library.Retitle(Page(2), "Renamed");
        library.ForgetHistory([History.Identity(Page(3))]);
        const string early = "https://early.example/";
        library.Record(new Tab { Url = early, Title = "Early" }, now);
        store.Write(Profile, library, keepBackup: false);

        var reopened = Open(new Store(directory));
        Assert.Equal(2, reopened.History.Single(row => row.Url == Page(0)).Count);
        Assert.Equal(30, reopened.History.Single(row => row.Url == Page(1)).Count);
        Assert.Equal("Renamed", reopened.History.Single(row => row.Url == Page(2)).Title);
        Assert.DoesNotContain(reopened.History, row => row.Url == Page(3));
        Assert.Contains(reopened.Offers("early.example"), row => row.Url == early);
    }

    [Fact]
    public void ClearingAtOpenKeepsOnlyTheNextVisitAndPurgesRecoveryData()
    {
        var store = new Store(directory);
        var seed = new Library();
        seed.Record(new Tab { Url = "https://before-clear.example/", Title = "Before" });
        seed.HistoryFor(Guid.NewGuid()).Record(new Tab { Url = "https://independent.example/", Title = "Independent" });
        store.Write(Profile, seed);
        store.Write(Profile, seed);
        var library = Open(store);
        library.ForgetHistorySince(null);
        library.Record(new Tab { Url = "https://after-clear.example/", Title = "After clear" });
        store.Write(Profile, library, keepBackup: false);

        Assert.Equal("After clear", Assert.Single(Open(new Store(directory)).HistoryAcrossSpaces()).Title);
        Assert.False(File.Exists(FileName + ".bak"));
    }

    [Fact]
    public void RemovingTheLastPageClearsItsCompletionButKeepsTheImportedSiteIconOnDisk()
    {
        var store = new Store(directory);
        var library = new Library();
        var home = new Uri("https://glacier-notes.example/");
        var page = new Uri(home, "walk?day=1#map");
        var pixels = new byte[Library.TileIconBytes];
        pixels[0] = 45;
        library.RememberImportedFavicon(home, pixels);
        library.Record(new Tab { Url = page.AbsoluteUri, Title = "Walking notes" });
        store.Write(Profile, library);
        library = Open(store);
        const string typed = "glacier-not";
        History.Ending? Completion() =>
            History.Completion(typed, library.Offers(typed).Select(row => (row.Url, false)));

        Assert.NotNull(Completion());
        var key = Assert.Single(History.Everything(library.History)).Key;
        library.ForgetHistory([key]);
        Assert.Empty(library.Offers(typed));
        Assert.Null(Completion());
        Assert.Equal(pixels, library.ImportedFavicon(home));
        store.Write(Profile, library, keepBackup: false);
        library = Open(new Store(directory));
        Assert.Empty(library.History);
        Assert.Null(Completion());
        Assert.Equal(pixels, library.ImportedFavicon(home));
    }

    [Fact]
    public void DeletingTheFirstNewPageKeepsTheExplicitSavedHome()
    {
        const string home = "https://glacier-notes.example/";
        const string page = home + "trip";
        var store = new Store(directory);
        var saved = new Library();
        saved.Record(new Tab { Url = home, Title = "Glacier Notes" });
        store.Write(Profile, saved);

        var library = Open(store);
        library.Record(new Tab { Url = page, Title = "Trip" });
        Assert.Equal(1, library.ForgetHistory([History.Identity(page)]));
        Assert.Equal(home, Assert.Single(History.Everything(library.History)).Url);
        Assert.Equal(home, Assert.Single(library.Offers("glacier-not")).Url);
        store.Write(Profile, library, keepBackup: false);

        var restored = Open(new Store(directory));
        Assert.Equal(home, Assert.Single(History.Everything(restored.History)).Url);
        Assert.Equal(home, Assert.Single(restored.Offers("glacier-not")).Url);
    }

    [Fact]
    public void DeletingSelectedPagesKeepsOtherPagesAndExplicitHomesInSuggestions()
    {
        const string first = "https://glacier-notes.example/one";
        const string second = "https://glacier-notes.example/two";
        const string explicitHome = "https://coastal-walk.example/";
        const string trip = explicitHome + "trip";
        var library = new Library();
        foreach (var address in new[] { first, second, explicitHome, trip })
            library.Record(new Tab { Url = address, Title = "Walk" });

        library.ForgetHistory([History.Identity(first)]);
        Assert.Equal(new[] { "https://glacier-notes.example/", second }.Order(),
            library.Offers("glacier-not").Select(item => item.Url).Order());

        library.ForgetHistory([History.Identity(second), History.Identity(trip)]);
        Assert.Empty(library.Offers("glacier-not"));
        Assert.Equal(explicitHome, Assert.Single(library.Offers("coastal-walk")).Url);
    }

    [Fact]
    public void FirstSaveAfterCorruptionPreservesUnreadableBytesWhenThereIsNoBackup()
    {
        File.WriteAllText(FileName, "not json");
        var store = new Store(directory);
        var library = Open(store);
        Assert.Contains(Profile, store.ReadWarning);
        library.Record(new Tab { Url = "https://early.example/", Title = "Early" });
        store.Write(Profile, library);
        Assert.Equal("not json", File.ReadAllText(FileName + ".bak"));
        Assert.Equal("Early", Assert.Single(Open(new Store(directory)).History).Title);
    }

    [Fact]
    public void ARecoveredProfileRetainsItsReadableBackupUntilTheNextSuccessfulRotation()
    {
        var store = new Store(directory);
        var seed = new Library();
        seed.Record(new Tab { Url = "https://saved.example/", Title = "Saved" });
        store.Write(Profile, seed);
        store.Write(Profile, seed);
        File.WriteAllText(FileName, "{");

        var recovered = Open(store);
        recovered.Record(new Tab { Url = "https://early.example/", Title = "Early" });
        store.Write(Profile, recovered);
        Assert.Equal("Saved", Assert.Single(store.ReadBackup(Profile, () => new Library()).History).Title);
        store.Write(Profile, recovered);
        Assert.Equal(2, store.ReadBackup(Profile, () => new Library()).History.Count);
        File.WriteAllText(FileName, "{");
        var again = Open(store);
        Assert.Equal(2, again.History.Count);
        again.ForgetHistorySince(null);
        store.Write(Profile, again, keepBackup: false);
        Assert.False(File.Exists(FileName + ".bak"));
        Assert.Empty(Open(new Store(directory)).History);
    }

    [Theory]
    [InlineData(Profile)]
    [InlineData("session")]
    [InlineData("closed-windows")]
    [InlineData("preferences")]
    public void PrivacySaveOnlyPrunesAbandonedWritesForThisRecord(string name)
    {
        var store = new Store(directory);
        string Stray(string key, int age, string? suffix = null)
        {
            var path = Path.Combine(directory, key + ".json." + (suffix ?? Guid.NewGuid().ToString("N")) + ".tmp");
            File.WriteAllText(path, "{");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-age));
            return path;
        }
        var abandoned = Stray(name, 3600);
        var recent = Stray(name, 0);
        var adjacent = Stray(name + "-other", 3600);
        var unrelated = Stray(name, 3600, new string('z', 32));
        store.Write(name, new[] { "before" });
        Assert.True(File.Exists(abandoned));
        store.Write(name, Array.Empty<string>(), keepBackup: false);
        Assert.False(File.Exists(abandoned));
        Assert.False(File.Exists(Path.Combine(directory, name + ".json.bak")));
        foreach (var retained in new[] { recent, adjacent, unrelated }) Assert.True(File.Exists(retained));
    }

    [Fact]
    public void TruncatedSessionDoesNotOverwriteItsLastReadableCopy()
    {
        var store = new Store(directory);
        var saved = new WindowSession { Width = 1024 };
        store.Write("session", new[] { saved });
        store.Write("session", new[] { saved });
        var path = Path.Combine(directory, "session.json");
        File.WriteAllText(path, "[{");
        var restored = store.Read("session", () => new List<WindowSession>());
        Assert.Equal(1024, Assert.Single(restored).Width);
        restored[0].Width = 1280;
        store.Write("session", restored);
        Assert.Equal(1024, Assert.Single(store.ReadBackup("session", () => new List<WindowSession>())).Width);
        store.Write("session", restored);
        Assert.Equal(1280, Assert.Single(store.ReadBackup("session", () => new List<WindowSession>())).Width);
    }

    [Fact]
    public void LegacyCountersCannotOverflowOrInvalidateOtherProfileData()
    {
        File.WriteAllText(FileName, """
            {"ProfileLabel":"Personal","History":[
               {"Url":"https://big.example/","Title":"Big","Count":9223372036854775807},
               {"Url":"https://big.example/#again","Title":"Big","Count":9223372036854775807},
               {"Url":"https://negative.example/","Title":"Negative","Count":-9}
            ]}
            """);
        var store = new Store(directory);
        var library = Open(store);
        Assert.Null(store.ReadWarning);
        Assert.Equal("Personal", library.ProfileLabel);
        library.Record(new Tab { Url = "https://big.example/", Title = "Big" });
        Assert.Equal(History.MostVisits, library.History.Single(row => row.Title == "Big").Count);
        Assert.Equal(0, library.History.Single(row => row.Title == "Negative").Count);
    }
}
