using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class GeckoTabsTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("Search-Firefox-");
    public void Dispose() => scratch.Delete(recursive: true);

    private string Write(string path, string json)
    {
        var file = Path.Combine(scratch.FullName, "profile", path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, ZenImportTests.Pack(json));
        return file;
    }

    private ImportBrowsers.Profile Profile() =>
        Assert.Single(ImportBrowsers.InFolder("Firefox", scratch.FullName, gecko: true)!.Profiles);

    [Fact]
    public void FirefoxSessionOnlyProfilePreservesGroupsPinsAndSelectedEntries()
    {
        Write("sessionstore.jsonlz4", """
        {"windows":[
          {"tabs":[
            {"entries":[{"url":"https://pin.example/"}],"pinned":true,"groupId":"a"},
            {"entries":[{"url":"https://first.example/"},{"url":"https://one.example/","title":"One"}],"index":2,"groupId":"a"},
            {"entries":[{"url":"https://two.example/","title":""}],"groupId":"a"},
            {"entries":[{"url":"https://three.example/"}],"groupId":"b"},
            {"entries":[{"url":"about:preferences"}]},
            {"entries":[{"url":"https://earlier.example/"},{"url":"https://later.example/"}],"index":1}],
           "groups":[{"id":"a","name":"Trip","collapsed":true},{"id":"b","name":""}]},
          {"isPopup":true,"tabs":[{"entries":[{"url":"https://popup.example/"}]}]},
          {"isPrivate":true,"tabs":[{"entries":[{"url":"https://private.example/"}]}]},
          {"tabs":[{"entries":[{"url":"https://second.example/"}],"groupId":"a"}],
           "groups":[{"id":"a","name":"Work"}]}
        ],"_closedWindows":[{"tabs":[{"entries":[{"url":"https://closed.example/"}]}]}]}
        """);
        var profile = Profile();
        Assert.True(profile.HasSession);
        Assert.False(profile.HasExtensions);
        var snapshot = profile.ReadSession();
        Assert.Equal(6, snapshot.Found);
        Assert.Equal(["pin.example","one.example","two.example","three.example","earlier.example","second.example"],
            snapshot.Pages.Select(page => page.Url.Host));
        Assert.True(snapshot.Pages[0].Pinned);
        Assert.Null(snapshot.Pages[0].Group);
        Assert.Equal("two.example", snapshot.Pages[2].Title);
        Assert.Equal(snapshot.Pages[1].Group, snapshot.Pages[2].Group);
        Assert.NotEqual(snapshot.Pages[1].Group, snapshot.Pages[5].Group);
        Assert.Equal(new ImportSession.Group("Trip", true), snapshot.Groups[snapshot.Pages[1].Group!.Value]);
        Assert.Equal("Group 1", snapshot.Groups[snapshot.Pages[3].Group!.Value].Title);
        var space = new Workspace();
        Assert.Equal(new ImportSession.Added(1, 5, 3), ImportSession.Bring([snapshot], space));
        Assert.Equal(default, ImportSession.Bring([snapshot], space));
        var limited = profile.ReadSession(2);
        Assert.Equal(6, limited.Found);
        Assert.Equal(2, limited.Pages.Count);
        Assert.Single(limited.Groups);
    }

    [Fact]
    public void NewestValidStoreWinsIncludingAnEmptySession()
    {
        var old = Write("sessionstore.jsonlz4", """
            {"windows":[{"tabs":[{"entries":[{"url":"https://old.example/"}]}]}]}
            """);
        var live = Write("sessionstore-backups/recovery.jsonlz4", """
            {"windows":[],"_closedWindows":[
              {"isPrivate":true,"tabs":[{"entries":[{"url":"https://private.example/"}]}]},
              {"tabs":[{"entries":[{"url":"https://new.example/"}]}]}]}
            """);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        var profile = Profile();
        Assert.Equal("new.example", Assert.Single(profile.ReadSession().Pages).Url.Host);
        File.WriteAllBytes(live, "mozLz40"u8.ToArray());
        Assert.Equal("old.example", Assert.Single(profile.ReadSession().Pages).Url.Host);
        Write("sessionstore-backups/recovery.jsonlz4", """{"windows":[]}""");
        Assert.Empty(profile.ReadSession().Pages);
    }

    [Fact]
    public void ZenSessionKeepsSpaceNamesAndSeparatesPinnedPages()
    {
        Write("zen-sessions.jsonlz4", """
            {"spaces":[{"uuid":"s","name":"Work"}],
             "groups":[{"id":"g","name":"Reading"}],
             "tabs":[{"pinned":true,"zenWorkspace":"s","entries":[{"url":"https://pin.example/"}]},
                     {"zenWorkspace":"s","groupId":"g","entries":[{"url":"https://open.example/"}]}]}
            """);
        var zen = ImportZen.PreviewProfiles([new(Path.Combine(scratch.FullName, "profile"), "Zen", null)]);
        Assert.Equal(1, zen.PinnedCount);
        var open = Assert.Single(zen.OpenTabs);
        Assert.Equal(("Work", "https://open.example/", "Reading"), (open.SpaceName, open.Tab.Url, open.Group?.Name));
    }
}
