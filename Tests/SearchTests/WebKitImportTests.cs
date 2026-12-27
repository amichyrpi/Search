using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class WebKitImportTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("Search-webkit-import-");
    public void Dispose() => scratch.Delete(recursive: true);

    // Python plistlib binary serializations of the release's synthetic bookmark
    // trees, including a non-ASCII Reading List title and a self-linked folder.
    private const string SafariBookmarks = """
        YnBsaXN0MDDTAQIDBCsYWENoaWxkcmVuVVRpdGxlXxAPV2ViQm9va21hcmtUeXBlpAUIGiTSAgMGB1dIaXN0b3J5XxAUV2Vi
        Qm9va21hcmtUeXBlUHJveHnTAQIDCRkYogoS0wsMAw0QEV1VUklEaWN0aW9uYXJ5WVVSTFN0cmluZ9EOD1V0aXRsZVVBcHBs
        ZV8QFmh0dHBzOi8vYXBwbGUuZXhhbXBsZS9fEBNXZWJCb29rbWFya1R5cGVMZWFm0wECAxMWGKEU0wsMAxUXEdEOFlRXb3Jr
        XxAdaHR0cHM6Ly91c2VyOnB3QHdvcmsuZXhhbXBsZS9fEBNXZWJCb29rbWFya1R5cGVMaXN0XEJvb2ttYXJrc0JhctMBAgMb
        IxiiHB/TAgwDHR4RWU1lbnUgcGFnZV8QFWh0dHBzOi8vbWVudS5leGFtcGxlL9MLDAMgIhHRDiFbQm9va21hcmtsZXRfEBNq
        YXZhc2NyaXB0OmFsZXJ0KDEpXUJvb2ttYXJrc01lbnXTAQIDJSoYoSbTCwwDJykR0Q4oZwBMAGEAdABlAHIAICAmXxAWaHR0
        cHM6Ly9sYXRlci5leGFtcGxlL18QFWNvbS5hcHBsZS5SZWFkaW5nTGlzdFAACAAPABgAHgAwADUAOgBCAFkAYABjAGoAeACC
        AIUAiwCRAKoAwADHAMkA0ADTANgA+AEOARsBIgElASwBNgFOAVUBWAFkAXoBiAGPAZEBmAGbAaoBwwHbAAAAAAAAAgEAAAAA
        AAAALAAAAAAAAAAAAAAAAAAAAdw=
        """;
    private const string OrionFavourites = """
        YnBsaXN0MDDYAQIDBAUGBwgJFBgbHyIlKFViLWJhZFZiLWRvY3NWYi1rYWdpV2ItbG9vc2VVZi1iYXJXZi1lbXB0eVZmLWxv
        b3BWZi13b3Jr1QoLDA0ODxAREhNVaW5kZXhYcGFyZW50SWRVdGl0bGVUdHlwZVN1cmwQAlRyb290U0JhZFhib29rbWFya18Q
        EmphdmFzY3JpcHQ6dm9pZCgwKdUKCwwNDhUIFhIXEABURG9jc18QFWh0dHBzOi8vZG9jcy5leGFtcGxlL9UKCwwNDhUFGRIa
        VEthZ2lfEBVodHRwczovL2thZ2kuZXhhbXBsZS/VCgsMDQ4cEB0SHhABUF8QFmh0dHBzOi8vbG9vc2UuZXhhbXBsZS/UCgsM
        DRUQICFZRmF2b3JpdGVzVmZvbGRlctQKCwwNIxAkIRADVUVtcHR51AoLDA0mBychEARUTG9vcNQKCwwNHAUpIVRXb3JrAAgA
        GQAfACYALQA1ADsAQwBKAFEAXABiAGsAcQB2AHoAfACBAIUAjgCjAK4AsAC1AM0A2ADdAPUBAAECAQMBHAElAS8BNgE/AUEB
        RwFQAVIBVwFgAAAAAAAAAgEAAAAAAAAAKgAAAAAAAAAAAAAAAAAAAWU=
        """;

    [Fact]
    public void OrionProfilesRebuildFoldersAndUseTheirOwnNamesAndHistory()
    {
        var orion = Directory.CreateDirectory(Path.Combine(scratch.FullName, "Orion")).FullName;
        var defaults = Directory.CreateDirectory(Path.Combine(orion, "Defaults")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(orion, "A1B2-PROFILE")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(orion, "bk_2026")).FullName;
        var path = Path.Combine(defaults, "favourites.plist");
        File.WriteAllBytes(path, Convert.FromBase64String(OrionFavourites));
        File.Copy(path, Path.Combine(backup, "favourites.plist"));
        File.WriteAllText(Path.Combine(orion, "profiles"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><array><dict>
              <key>defaults</key><dict><key>name</key><string>Personal</string></dict>
              <key>profiles</key><array><dict><key>identifier</key><string>A1B2-PROFILE</string>
                <key>name</key><string>Work</string></dict></array>
            </dict></array></plist>
            """);
        File.WriteAllBytes(Path.Combine(other, "history"), []);
        var source = Assert.Single(ImportBrowsers.Discover(scratch.FullName, scratch.FullName));
        Assert.Equal("Orion", source.Name);
        Assert.Equal(["Defaults", "A1B2-PROFILE"], source.Profiles.Select(item => item.Id));
        Assert.Equal(["Personal", "Work"], source.Profiles.Select(item => item.Name));
        Assert.Null(source.MostRecent.History);
        Assert.Null(source.Profiles[1].Bookmarks);
        Assert.Equal(Path.Combine(other, "history"), source.Profiles[1].History);
        Assert.All(source.Profiles, profile => Assert.False(profile.HasSession || profile.HasExtensions));
        var read = source.MostRecent.ReadBookmarks();
        Assert.Null(read.Error);
        var tree = read.Nodes!;
        Assert.Equal(["Favorites", "loose.example"], tree.Select(item => item.Label));
        Assert.Equal(["Kagi", "Work"], tree[0].Children.Select(item => item.Label));
        Assert.Equal("https://docs.example/", Assert.Single(tree[0].Children[1].Children).Site!.Url);
        Assert.Equal("https://loose.example/", tree[1].Site!.Url);
        Assert.Equal(3, ImportFile.BrowserBookmarks(path).Count);
        Assert.Equal(3, ImportWebKit.InFolder(defaults)!.MostRecent.ReadBookmarks().Nodes!.SelectMany(
            item => item.Descendants().Prepend(item)).Count(item => !item.IsFolder));
    }

    [Fact]
    public void OrionFlattensOnlyTheUntitledBarAndOrdersTheOtherFolders()
    {
        var path = Path.Combine(scratch.FullName, "favourites.plist");
        File.WriteAllText(path, """
            <plist><array>
              <dict><key>id</key><string>root</string><key>type</key><string>folder</string><key>title</key><string> </string></dict>
              <dict><key>id</key><string>news</string><key>type</key><string>folder</string><key>title</key><string>News</string>
                <key>index</key><integer>1</integer><key>parentId</key><string>root</string></dict>
              <dict><key>id</key><string>one</string><key>type</key><string>bookmark</string><key>title</key><string>One</string>
                <key>url</key><string>https://one.example/</string><key>parentId</key><string>root</string></dict>
              <dict><key>id</key><string>two</string><key>type</key><string>bookmark</string>
                <key>url</key><string>https://two.example/</string><key>parentId</key><string>news</string></dict>
              <dict><key>id</key><string>out</string><key>type</key><string>bookmark</string><key>title</key><string>Out</string>
                <key>url</key><string>https://out.example/</string><key>index</key><integer>1</integer></dict>
            </array></plist>
            """);
        var tree = ImportFile.BrowserBookmarkTree(path);
        Assert.Equal(["One", "News", "Out"], tree.Select(item => item.Label));
        Assert.Equal("https://two.example/", Assert.Single(tree[1].Children).Site!.Url);
    }

    [Fact]
    public void SafariRequiresReadableFilesAndPreservesTheBarMenuAndReadingList()
    {
        var safari = Directory.CreateDirectory(Path.Combine(scratch.FullName, "Safari")).FullName;
        var marks = Path.Combine(safari, "Bookmarks.plist");
        Assert.Empty(ImportWebKit.Discover(scratch.FullName, scratch.FullName));
        File.WriteAllBytes(marks, Convert.FromBase64String(SafariBookmarks));
        if (OperatingSystem.IsWindows())
        {
            using var locked = File.Open(marks, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Empty(ImportWebKit.Discover(scratch.FullName, scratch.FullName));
        }
        var source = Assert.Single(ImportWebKit.Discover(scratch.FullName, scratch.FullName));
        Assert.Equal("Safari", source.Name);
        var profile = Assert.Single(source.Profiles);
        var read = profile.ReadBookmarks();
        Assert.Null(read.Error);
        var tree = read.Nodes!;
        Assert.Equal(["Apple", "Work", "Bookmarks Menu", "Reading List"], tree.Select(item => item.Label));
        Assert.Equal("https://work.example/", Assert.Single(tree[1].Children).Site!.Url);
        Assert.Equal("Menu page", Assert.Single(tree[2].Children).Label);
        Assert.Equal("Later …", Assert.Single(tree[3].Children).Label);
        var library = new Library();
        Assert.Equal(4, library.ImportBrowserBookmarks("Safari", [read], false).Added);
        File.WriteAllText(marks, "<plist><dict><key>Children</key><string>broken</string></dict></plist>");
        Assert.True(library.ImportBrowserBookmarks("Safari", [profile.ReadBookmarks()], true).Kept);
        File.WriteAllText(marks, "<plist><dict/></plist>");
        Assert.True(library.ImportBrowserBookmarks("Safari", [profile.ReadBookmarks()], true).Kept);
        Assert.Equal(4, library.Bookmarks.Count);
    }

    [Fact]
    public void DamagedOrRecursivePropertyListsCannotAuthorizeReplacement()
    {
        var path = Path.Combine(scratch.FullName, "Bookmarks.plist");
        File.WriteAllBytes(path, Convert.FromBase64String(SafariBookmarks));
        var profile = ImportWebKit.InFolder(scratch.FullName)!.MostRecent;
        var bytes = Convert.FromBase64String(SafariBookmarks);
        foreach (var length in new[] { 0, 7, 8, 39, 40, bytes.Length - 1 })
        {
            File.WriteAllBytes(path, bytes[..length]);
            Assert.NotNull(profile.ReadBookmarks().Error);
        }
        // One array referring to itself, followed by its offset and the binary trailer.
        File.WriteAllBytes(path, [.. "bplist00"u8, 0xA1, 0, 8, .. new byte[6], 1, 1, .. new byte[7], 1,
            .. new byte[8], .. new byte[7], 10]);
        Assert.NotNull(profile.ReadBookmarks().Error);
        File.WriteAllText(path, "<!DOCTYPE plist [<!ENTITY x SYSTEM 'file:///nonexistent'>]><plist><string>&x;</string></plist>");
        Assert.NotNull(profile.ReadBookmarks().Error);
        using (var file = File.Create(path)) file.SetLength(64L * 1024 * 1024 + 1);
        Assert.NotNull(profile.ReadBookmarks().Error);
        Assert.Null(ImportWebKit.InFolder(scratch.FullName));
    }

    [Fact]
    public void SafariHistoryKeepsTheLatestTitleAndTimeForEachPage()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(scratch.FullName, "History.db");
        ZenImportTests.WithDatabase(path, """
            CREATE TABLE history_items (id INTEGER PRIMARY KEY, url TEXT, visit_count INTEGER);
            CREATE TABLE history_visits (id INTEGER PRIMARY KEY, history_item INTEGER, visit_time REAL, title TEXT);
            INSERT INTO history_items VALUES (1, 'https://often.example/', 7), (2, 'https://once.example/', 1);
            INSERT INTO history_visits VALUES (1, 1, 780000000.5, 'Old title'), (2, 1, 790000000.0, 'New title'),
                (3, 2, 785000000.25, 'Once');
            """, true, () =>
        {
            var places = ImportHistory.Read(path);
            Assert.Equal(["New title", "Once"], places.Select(page => page.Title));
            Assert.Equal(new Visit("New title", "https://often.example/",
                DateTimeOffset.FromUnixTimeSeconds(790000000 + 978307200), 7), places[0]);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(785000000 + 978307200).AddMilliseconds(250), places[1].At);
        });
    }

    [Fact]
    public void OrionHistoryOrdersWrittenAndNumericAppleTimestampsTogether()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(scratch.FullName, "history");
        ZenImportTests.WithDatabase(path, """
            CREATE TABLE history_items (ID INTEGER PRIMARY KEY, URL TEXT, TITLE TEXT, VISIT_COUNT INTEGER, LAST_VISIT_TIME);
            INSERT INTO history_items VALUES (1, 'https://old.example/', 'Old', 3, 700000000);
            INSERT INTO history_items VALUES (2, 'https://new.example/', 'New', 1, '2026-11-01 10:00:00');
            INSERT INTO history_items VALUES (3, 'file:///local', 'File', 9, 800000000);
            """, false, () =>
        {
            var places = ImportHistory.Read(path);
            Assert.Equal(["https://new.example/", "https://old.example/"], places.Select(page => page.Url));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(700000000 + 978307200), places[1].At);
            Assert.Equal("New", Assert.Single(ImportHistory.Read(path, limit: 1)).Title);
        });
    }

    [Fact]
    public void OrionWrittenDates()
    {
        var stamp = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(stamp, ImportHistory.WebKitDate("2026-11-01T10:00:00Z"));
        Assert.Equal(stamp, ImportHistory.WebKitDate("2026-11-01T11:00:00+01:00"));
        Assert.Equal(stamp, ImportHistory.WebKitDate("2026-11-01 10:00:00"));
        Assert.Equal(stamp.AddMilliseconds(120), ImportHistory.WebKitDate("2026-11-01 10:00:00.120"));
        Assert.Null(ImportHistory.WebKitDate("0.0"));
        Assert.Null(ImportHistory.WebKitDate("yesterday"));
    }
}
