using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class BrowserBookmarkImportTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("Search-browser-bookmarks-");

    [Fact]
    public void EmptyReplacementOnlyRemovesBookmarksOwnedByTheSelectedProfile()
    {
        var first = Profile("Default", "first", "shared", "edited");
        var second = Profile("Profile 1", "second", "shared", "manual");
        var source = ImportBrowsers.InFolder("Chrome", scratch.FullName)!;
        var library = new Library();
        Assert.False(library.CanReplaceBrowserBookmarks(source.Profiles));
        Assert.Equal((3, 0, false), library.ImportBrowserBookmarks(source.Name, Read(source, first), replace: false));
        library.AddBookmark("Manually added", "https://manual.example/");
        Assert.Equal((1, 0, false), library.ImportBrowserBookmarks(source.Name, Read(source, second), replace: false));
        var edited = library.Bookmarks.Single(bookmark => bookmark.Title == "edited");
        Assert.True(library.EditBookmark(edited, "Renamed", edited.Url, ""));
        library = JsonSerializer.Deserialize<Library>(JsonSerializer.Serialize(library))!;
        var rediscovered = ImportBrowsers.InFolder("Chosen folder", scratch.FullName)!;

        Write(first);
        Assert.True(library.CanReplaceBrowserBookmarks(rediscovered.Profiles));
        Assert.Equal((0, 1, false), library.ImportBrowserBookmarks(rediscovered.Name, Read(rediscovered, first), replace: true));
        Assert.False(library.CanReplaceBrowserBookmarks(rediscovered.Profiles.Where(profile => profile.Folder == first)));
        Assert.Equal(["shared", "Renamed", "Manually added", "second"], library.Bookmarks.Select(item => item.Title));

        Write(second);
        Assert.Equal((0, 2, false), library.ImportBrowserBookmarks(rediscovered.Name, Read(rediscovered, second), replace: true));
        Assert.Equal(["Renamed", "Manually added"], library.Bookmarks.Select(item => item.Title));
    }

    [Theory]
    [InlineData("invalid JSON")]
    [InlineData("{\"roots\":{\"bookmark_bar\":{\"children\":null}}}")]
    [InlineData("{\"roots\":{\"bookmark_bar\":{\"children\":[{\"type\":\"url\",\"url\":\"invalid address\"}]}}}")]
    [InlineData(null)]
    public void IncompleteSelectionKeepsPreviousBookmarksWhileAddingReadableOnes(string? broken)
    {
        var first = Profile("Default", "original");
        var second = Profile("Profile 1", "previous");
        var source = ImportBrowsers.InFolder("Chrome", scratch.FullName)!;
        var library = new Library();
        Assert.Equal((2, 0, false), library.ImportBrowserBookmarks(source.Name, Read(source), replace: false));
        Write(first, "updated");
        if (broken == null) File.Delete(Path.Combine(second, "Bookmarks"));
        else File.WriteAllText(Path.Combine(second, "Bookmarks"), broken);

        Assert.Equal((1, 0, true), library.ImportBrowserBookmarks(source.Name, Read(source), replace: true));
        Assert.Equal(["original", "previous", "updated"], library.Bookmarks.Select(item => item.Title));
        Assert.True(library.CanReplaceBrowserBookmarks(source.Profiles.Where(profile => profile.Folder == second)));
        if (broken == null)
        {
            File.WriteAllText(Path.Combine(second, "History"), "fixture");
            var rediscovered = ImportBrowsers.InFolder("Chrome", scratch.FullName)!;
            Assert.Equal((0, 0, true), library.ImportBrowserBookmarks(rediscovered.Name, Read(rediscovered), replace: true));
        }
    }

    [Fact]
    public void OversizedOrRedirectedBookmarksCannotAuthorizeReplacement()
    {
        var folder = Profile("Default", "original");
        var source = ImportBrowsers.InFolder("Chrome", scratch.FullName)!;
        var library = new Library();
        library.ImportBrowserBookmarks(source.Name, Read(source), replace: false);
        var file = Path.Combine(folder, "Bookmarks");
        using (var stream = File.OpenWrite(file)) stream.SetLength(64L * 1024 * 1024 + 1);
        Assert.Equal((0, 0, true), library.ImportBrowserBookmarks(source.Name, Read(source), replace: true));

        File.Delete(file);
        var target = Path.Combine(scratch.FullName, "outside-bookmarks");
        File.WriteAllText(target, """{"roots":{"bookmark_bar":{"children":[]}}}""");
        try { File.CreateSymbolicLink(file, target); }
        catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xFFFF) == 1314)
        {
            Directory.CreateDirectory(file);
        }
        Assert.Equal((0, 0, true), library.ImportBrowserBookmarks(source.Name, Read(source), replace: true));
        Assert.Equal("original", Assert.Single(library.Bookmarks).Title);
    }

    [Fact]
    public void SyncKeepsLocalReplacementOwnershipOnlyWhileTheBookmarkMatches()
    {
        Profile("Default", "original");
        var source = ImportBrowsers.InFolder("Chrome", scratch.FullName)!;
        var library = new Library();
        library.ImportBrowserBookmarks(source.Name, Read(source), replace: false);
        var items = SyncItems.ProfileItems([], "Default", library, new Dictionary<string, string>());
        var bookmark = Assert.Single(items, pair => pair.Key.StartsWith("bm:", StringComparison.Ordinal));
        Assert.DoesNotContain(library.Bookmarks[0].BrowserImportProfiles!, bookmark.Value, StringComparison.Ordinal);
        Assert.False(SyncItems.ApplyBookmarks(library, items, new Dictionary<string, SyncEntry>()));
        Assert.True(library.CanReplaceBrowserBookmarks(source.Profiles));

        items[bookmark.Key] = """{"title":"Edited by a peer","url":"https://original.example/"}""";
        Assert.True(SyncItems.ApplyBookmarks(library, items, new Dictionary<string, SyncEntry>()));
        Assert.False(library.CanReplaceBrowserBookmarks(source.Profiles));
    }

    [Fact]
    public void FirefoxReplacementRequiresARecognizedBookmarkRoot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(scratch.FullName, "places.sqlite");
        const string schema = """
            CREATE TABLE moz_places (id INTEGER PRIMARY KEY, url TEXT);
            CREATE TABLE moz_bookmarks (id INTEGER PRIMARY KEY, type INTEGER, parent INTEGER, title TEXT, guid TEXT, fk INTEGER, position INTEGER);
            """;
        const string toolbar = """
            INSERT INTO moz_bookmarks VALUES (1, 2, 0, 'Toolbar', 'toolbar_____', NULL, 0);
            """;
        const string page = """
            INSERT INTO moz_places VALUES (1, 'https://firefox.example/');
            INSERT INTO moz_bookmarks VALUES (2, 1, 1, 'Firefox bookmark', NULL, 1, 0);
            """;
        var library = new Library();
        void Check(string sql, bool replace, (int Added, int Removed, bool Kept) expected) =>
            ZenImportTests.WithDatabase(path, sql, wal: true, () =>
            {
                var source = ImportBrowsers.InFolder("Firefox", scratch.FullName, gecko: true)!;
                Assert.Equal(expected, library.ImportBrowserBookmarks(source.Name, Read(source), replace));
            });
        Check(schema + toolbar + page, false, (1, 0, false));
        Check("DELETE FROM moz_bookmarks;", true, (0, 0, true));
        Check(toolbar, true, (0, 1, false));
    }

    private static ImportBrowsers.BookmarkRead[] Read(ImportBrowsers.Source source, string? folder = null) =>
        source.Profiles.Where(profile => folder == null || profile.Folder == folder).Select(profile => profile.ReadBookmarks()).ToArray();

    private string Profile(string name, params string[] labels)
    {
        var folder = scratch.CreateSubdirectory(name).FullName;
        Write(folder, labels);
        return folder;
    }

    private static void Write(string folder, params string[] labels) => File.WriteAllText(Path.Combine(folder, "Bookmarks"),
        JsonSerializer.Serialize(new { roots = new { bookmark_bar = new
        {
            children = labels.Select(label => new { type = "url", name = label, url = $"https://{label}.example/" })
        } } }));

    public void Dispose() => scratch.Delete(recursive: true);
}
