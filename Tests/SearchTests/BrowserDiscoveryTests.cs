using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class BrowserDiscoveryTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("Search-discovery-");
    private string Local => Path.Combine(scratch.FullName, "Local");
    private string Roaming => Path.Combine(scratch.FullName, "Roaming");
    public void Dispose() => scratch.Delete(recursive: true);

    private static string Write(string root, string folder, string file, string content = "{}")
    {
        var path = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        File.WriteAllText(Path.Combine(path, file), content);
        return path;
    }

    [Fact]
    public void AdditionalChromiumAndGeckoProfilesAppearOnceWithTheirActualData()
    {
        var chromium = new Dictionary<string, string>
        {
            ["Naver Whale"] = "Naver/Whale/User Data/Default",
            ["Thorium"] = "Thorium/Default",
            ["Yandex"] = "Yandex/YandexBrowser/User Data/Default",
            ["Island"] = "Island/User Data/Default",
            ["ChatGPT Atlas"] = "com.openai.atlas/browser-data/host/user-abc123"
        };
        var gecko = new Dictionary<string, string>
        {
            ["Zen"] = "zen/Profiles/one.Default (release)",
            ["LibreWolf"] = "LibreWolf/Profiles/lw.default",
            ["Floorp"] = "Floorp/Profiles/fp.default",
            ["Waterfox"] = "Waterfox/wf.default",
            ["Mullvad Browser"] = "MullvadBrowser/Profiles/mb.default-release"
        };
        foreach (var folder in chromium.Values) Write(Local, folder, "Bookmarks");
        foreach (var folder in gecko.Values) Write(Roaming, folder, "places.sqlite", "");
        var sources = ImportBrowsers.Discover(Local, Roaming).ToDictionary(source => source.Name);
        Assert.Equal(chromium.Count + gecko.Count, sources.Count);
        foreach (var (name, folder) in chromium.Concat(gecko))
        {
            var profile = Assert.Single(sources[name].Profiles);
            Assert.Equal(Path.GetFileName(folder), profile.Id);
            Assert.NotNull(profile.Bookmarks);
            Assert.Equal(gecko.ContainsKey(name), profile.History != null);
            Assert.Equal(profile, sources[name].MostRecent);
        }
        Assert.DoesNotContain("Vivaldi", sources.Keys);
    }

    [Fact]
    public void ZenIncludesSessionOnlyProfilesAndHonorsTheChosenProfile()
    {
        Write(Roaming, "zen/Profiles/first", "places.sqlite", "");
        Write(Roaming, "zen/Profiles/second", "sessionstore.jsonlz4", "");
        Write(Roaming, "zen", "profiles.ini", """
            [Profile1]
            Name=Work
            Path=Profiles/second
            Default=1
            """);
        var zen = Assert.Single(ImportBrowsers.Discover(Local, Roaming));
        Assert.Equal("Zen", zen.Name);
        Assert.Equal(2, zen.Profiles.Count);
        Assert.Equal("Work", zen.MostRecent.Name);
        Assert.True(zen.MostRecent.HasSession);
        Assert.Null(zen.MostRecent.Bookmarks);
    }

    [Fact]
    public void ExtensionOnlyProfileRequiresStoreMetadataBeforeOfferingAnExtension()
    {
        const string id = "dfpnncgnidnmgipnpgfgfdmanngkhblg";
        Directory.CreateDirectory(Path.Combine(Local, "Default", "Extensions", id));
        var profile = Assert.Single(ImportBrowsers.InFolder("Fixture", Local)!.Profiles);
        Assert.Equal("Default", profile.Id);
        Assert.True(profile.HasExtensions);
        Assert.Empty(ImportBrowsers.ExtensionIds(profile));
        Write(Local, "Default", "Preferences", $$$"""
            {"extensions":{"settings":{"{{{id}}}":{"from_webstore":true} } } }
            """);
        Assert.Equal([id], ImportBrowsers.ExtensionIds(profile));
    }

    [Fact]
    public void SelectingACopiedFolderNeverChangesAutomaticDiscovery()
    {
        var copy = Write(scratch.FullName, "other-browser/Default", "Bookmarks");
        Assert.NotNull(ImportBrowsers.InFolder("Chrome", copy));
        Assert.Empty(ImportBrowsers.Discover(Local, Roaming));
        var installed = Write(Local, "Google/Chrome/User Data/Profile 2", "Bookmarks");
        Assert.Equal(installed, Assert.Single(ImportBrowsers.Discover(Local, Roaming)).MostRecent.Folder);
    }

    [Fact]
    public void EmptyAndMissingFoldersHaveDifferentResultsAndRetryReadsFreshData()
    {
        Directory.CreateDirectory(Path.Combine(Local, "Default"));
        Write(Local, "", "Local State");
        var empty = ImportBrowsers.DiscoverFolder("Fixture", Local);
        Assert.Null(empty.Source);
        Assert.Null(empty.Error);
        Assert.Contains("No browser profile", empty.Message);
        var missing = ImportBrowsers.DiscoverFolder("Fixture", Roaming);
        Assert.Null(missing.Source);
        Assert.True(missing.Error is FileNotFoundException or DirectoryNotFoundException);
        Assert.Contains("data folder was not found", missing.Message);
        Write(Roaming, "Default", "Bookmarks");
        var restored = ImportBrowsers.DiscoverFolder("Fixture", Roaming);
        Assert.Null(restored.Error);
        Assert.Null(restored.Message);
        Assert.Equal("Default", Assert.Single(restored.Source!.Profiles).Id);
    }

    // Simulate denied directory listings without changing any Windows permissions.
    private ImportBrowsers.FolderDiscovery DenyingListing(string blocked) =>
        ImportBrowsers.DiscoverFolder("Fixture", Local, false, (directory, options) =>
            directory.FullName == blocked ? throw new UnauthorizedAccessException() :
                directory.EnumerateFileSystemInfos("*", options));

    [Fact]
    public void DeniedRootReportsAccessAndRecoversWithoutRememberingTheFailure()
    {
        Write(Local, "Default", "Bookmarks");
        var denied = DenyingListing(Local);
        Assert.Null(denied.Source);
        Assert.IsType<UnauthorizedAccessException>(denied.Error);
        Assert.Contains("Check access", denied.Message);
        var recovered = ImportBrowsers.DiscoverFolder("Fixture", Local);
        Assert.Null(recovered.Error);
        Assert.Equal("Default", Assert.Single(recovered.Source!.Profiles).Id);
    }

    [Fact]
    public void AFailedProfileDoesNotHideItsReadableSibling()
    {
        var blocked = Directory.CreateDirectory(Path.Combine(Local, "Default")).FullName;
        Write(Local, "Profile 1", "Bookmarks");
        var partial = DenyingListing(blocked);
        Assert.Equal("Profile 1", Assert.Single(partial.Source!.Profiles).Id);
        Assert.IsType<UnauthorizedAccessException>(partial.Error);
        Assert.Contains("Some profiles", partial.Message);
        Write(Local, "Default", "Bookmarks");
        var recovered = ImportBrowsers.DiscoverFolder("Fixture", Local);
        Assert.Null(recovered.Error);
        Assert.Equal(["Default", "Profile 1"], recovered.Source!.Profiles.Select(profile => profile.Id));
    }

    [Fact]
    public void KnownReadableFilesRemainAvailableInAnUnlistableProfile()
    {
        var profile = Write(Local, "Default", "Bookmarks");
        var discovery = DenyingListing(profile);
        Assert.IsType<UnauthorizedAccessException>(discovery.Error);
        var path = Assert.Single(discovery.Source!.Profiles).Bookmarks!;
        Assert.Equal("{}"u8.ToArray(), ImportFile.Read(path));
    }

    [Fact]
    public void OverlappingRootsAndReservedProfileNamesDoNotDuplicateChoices()
    {
        Write(Roaming, "LibreWolf/Profiles", "places.sqlite", "");
        Write(Local, "Google/Chrome/User Data/System Profile", "Bookmarks");
        Write(Local, "Google/Chrome/User Data/guest profile", "Bookmarks");
        var source = Assert.Single(ImportBrowsers.Discover(Local, Roaming));
        Assert.Equal("LibreWolf", source.Name);
        Assert.Equal("Profiles", Assert.Single(source.Profiles).Id);
    }
}
