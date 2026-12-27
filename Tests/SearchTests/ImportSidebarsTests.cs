using System.Text;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ImportSidebarsTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("Search-sidebars-");
    public void Dispose() => scratch.Delete(recursive: true);

    private string Write(string name, string json)
    {
        var path = Path.Combine(scratch.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void ArdiaKeepsProfilesParkedPinsAndDeepestFoldersInFocusedWindowOrder()
    {
        var input = """
            {"profileOrder":["default","p-work"],"profiles":{
              "default":{"name":"Home","color":"green","icon":"symbol:house"},
              "p-work":{"name":"Work","dataId":"p-work","icon":"💼"},
              "p-side":{"name":"Side","dataId":"default"}},
             "windows":[{"id":"other","tabIds":["t7"]},{"id":"w1","tabIds":["t1","t2","t3","t4","t5","t6","t7","t8"]}],
             "focusedWindowId":"w1",
             "tabs":[{"id":"t1","profileId":"default","pin":{"as":"tile"},"pinnedUrl":"https://mail.example/","url":"https://mail.example/x","title":"Mail"},
               {"id":"t2","profileId":"default","pin":{"as":"row"},"pinnedUrl":"https://docs.example/","title":"Docs","customTitle":"My docs","pinKey":"docs"},
               {"id":"t3","profileId":"default","url":"https://deep.example/","title":"Deep"},
               {"id":"t4","profileId":"default","url":"https://today.example/","title":"Not pinned"},
               {"id":"t5","profileId":"p-work","pin":{"as":"row"},"url":"javascript:alert(1)","title":"Dropped"},
               {"id":"t6","profileId":"p-work","pin":{"as":"row"},"url":"https://user:pw@jira.example/","title":"Jira"},
               {"id":"t7","profileId":"default","pin":{"as":"row"},"url":"https://top.example/","title":"In top"},
               {"id":"t8","profileId":"default","pin":{"as":"row"},"pinKey":"docs","url":"https://duplicate.example/"}],
             "groups":[{"id":"g1","name":"Reading","pinned":true,"tabIds":["t3","t7"]},
               {"id":"g2","name":"Deeper","pinned":true,"parentId":"g1","tabIds":["t3"]}],
             "parkedPins":{"p-side":{"tabs":[{"id":"s1","pin":{"as":"row"},"url":"https://side.example/","title":"Side pin","groupId":"pg"}],
               "groups":[{"id":"pg","name":"Parked folder","pinned":true}]}}}
            """u8.ToArray();
        var result = ImportSidebars.Ardia(input);
        Assert.Equal(["Home", "Work", "Side"], result.Spaces.Select(space => space.Name));
        var home = result.Spaces[0];
        Assert.Equal("Default", home.Profile);
        Assert.Equal("house", home.Icon);
        Assert.Equal(SpacePalette.Colour(2), home.Color);
        Assert.Equal(["Mail", "My docs", "Deep", "In top"], home.Tabs.Select(tab => tab.Title));
        Assert.False(home.Tabs[0].PinnedAsRow);
        Assert.Equal("https://mail.example/", home.Tabs[0].PinHome);
        var outer = Assert.Single(home.Groups, group => group.Name == "Reading");
        var inner = Assert.Single(home.Groups, group => group.ParentId == outer.Id);
        Assert.Equal("Deeper", inner.Name);
        Assert.Equal(inner.Id, home.Tabs[2].GroupId);
        Assert.Equal(outer.Id, home.Tabs[3].GroupId);
        var work = result.Spaces[1];
        Assert.Equal("Work", result.ProfileNames![work.Profile]);
        Assert.Equal("briefcase", work.Icon);
        Assert.Equal("https://jira.example/", Assert.Single(work.Tabs).Url);
        var side = result.Spaces[2];
        Assert.Equal("Default", side.Profile);
        Assert.Equal("Parked folder", Assert.Single(side.Groups).Name);
        Assert.Equal("Side pin", Assert.Single(side.Tabs).Title);
        Assert.Equal("Work", Assert.Single(ImportSidebars.Ardia(input, "Profile p-work").Spaces).Name);
        Assert.Throws<InvalidDataException>(() => ImportSidebars.Ardia("{}"u8.ToArray()));
    }

    [Fact]
    public void YabUsesHomeUrlsFolderPathsAndSharedOrSeparateTiles()
    {
        var list = Write("spaces.json", """
            [{"id":"00000000-0000-0000-0000-000000000001","name":"Personal","icon":"🏠"},
             {"id":"aaaa","name":"Work","icon":"terminal","ownSignIns":true,"paint":{"swatch":"coral"}},
             {"id":"../outside","name":"Invalid"}]
            """);
        Write("session.json", """
            {"tabs":[{"pin":"tile","home":"https://mail.example/","url":"https://mail.example/inbox","homeTitle":"Mail"},
              {"kept":true,"home":"https://a.example/","homeTitle":"A","folder":"f2","folderName":"Inner",
                "folderPath":[{"id":"f1","name":"Outer"}]},
              {"kept":true,"url":"https://b.example/","title":"B","name":"Bee"},
              {"url":"https://today.example/","title":"Today"}]}
            """);
        Write("session-AAAA.json", """{"tabs":[{"kept":true,"url":"https://w.example/","title":"W","folder":"f9","folderName":"Tools"}]}""");
        Write("session-" + ImportSidebars.YabShared + ".json", """{"tabs":[{"pin":"tile","url":"https://shared.example/","title":"Shared"}]}""");
        Write("ChromiumProfiles/" + ImportSidebars.YabFirst + "-shared.json", """{"physical":"shared"}""");
        scratch.CreateSubdirectory("Chromium/space-AAAA");

        var own = ImportSidebars.Yab(list);
        Assert.Equal(["Personal", "Work"], own.Spaces.Select(space => space.Name));
        var personal = own.Spaces[0];
        Assert.Equal(["Mail", "A", "Bee"], personal.Tabs.Select(tab => tab.Title));
        Assert.Equal("https://mail.example/", personal.Tabs[0].Url);
        Assert.Equal("house", personal.Icon);
        var inner = Assert.Single(personal.Groups, group => group.Id == personal.Tabs[1].GroupId);
        Assert.Equal("Inner", inner.Name);
        Assert.Equal("Outer", Assert.Single(personal.Groups, group => group.Id == inner.ParentId).Name);
        var work = own.Spaces[1];
        Assert.Equal("terminal", work.Icon);
        Assert.Equal(SpacePalette.Colour(4), work.Color);
        Assert.Equal("Work", own.ProfileNames![work.Profile]);
        Write("settings.json", """{"pins.everySpace":true}""");
        var shared = ImportSidebars.Yab(list);
        Assert.Equal("Shared", Assert.Single(shared.Spaces[0].Tabs, tab => !tab.PinnedAsRow).Title);
        Assert.DoesNotContain(shared.Spaces[1].Tabs, tab => !tab.PinnedAsRow);
        Assert.Equal("Personal", Assert.Single(ImportSidebars.Yab(list, "space-SHARED").Spaces).Name);
        Assert.Equal("Work", Assert.Single(ImportSidebars.Yab(list, "space-AAAA").Spaces).Name);
    }

    private const string ArcData = """
        {"sidebar":{"containers":["id",{"spaces":["first",
           {"title":"Office","containerIDs":["unpinned","today","pinned","rows"],"profile":{"custom":{"directoryBasename":"Profile 2"}}},
           {"title":"Home","profile":{"default":{}},"newContainerIDs":[{"pinned":{}},"rows2"]}],
          "topAppsContainerIDs":[{"default":{}},"tiles",{"custom":{"_0":{"directoryBasename":"Profile 2"}}},"tiles2"],
          "items":["rows",{"id":"rows","childrenIds":["folder","link"]},
           {"id":"folder","title":"Projects","data":{"list":{}},"childrenIds":["folder","link"]},
           {"id":"link","title":"Written name","data":{"tab":{"savedURL":"https://work.example/"}}},
           {"id":"today","childrenIds":["ignored"]},{"id":"ignored","data":{"tab":{"savedURL":"https://ignored.example/"}}},
           {"id":"tiles","childrenIds":["mail"]},{"id":"mail","data":{"tab":{"savedURL":"https://mail.example/"}}},
           {"id":"tiles2","childrenIds":["work"]},{"id":"work","data":{"tab":{"savedURL":"https://office.example/"}}},
           {"id":"rows2","childrenIds":["link","file"]},{"id":"file","data":{"tab":{"savedURL":"file:///local"}}}]}]}}
        """;

    [Fact]
    public void ArcReadsBothContainerLabelsFiltersProfilesAndDoesNotDuplicateReferences()
    {
        var path = Write("StorableSidebar.json", ArcData);
        Write("User Data/Local State", """{"profile":{"info_cache":{"Profile 2":{"name":"  Team  "}}}}""");
        var sidebar = ImportArc.ReadFile(path);
        Assert.Equal(["Office", "Home"], sidebar.Spaces.Select(space => space.Name));
        var work = sidebar.Spaces[0];
        Assert.Equal("Team", sidebar.ProfileNames![work.Profile]);
        Assert.Equal(["https://office.example/", "https://work.example/"], work.Tabs.Select(tab => tab.Url));
        Assert.Equal("Written name", work.Tabs[1].Name);
        Assert.Equal("Projects", Assert.Single(work.Groups).Name);
        Assert.Equal("https://mail.example/", Assert.Single(sidebar.Spaces[1].Tabs).Url);
        Assert.Equal("Office", Assert.Single(ImportArc.Read(Encoding.UTF8.GetBytes(ArcData), "Profile 2")).Name);
    }

    [Theory]
    [InlineData("Profile 2", "Default", "Profile 2")]
    [InlineData("Profile 99", "Profile 2", "Profile 2")]
    [InlineData("Guest Profile", "Profile 99", null)]
    public void ArcPreviewUsesRecencyOnlyForProfilesInTheSidebar(string last, string active, string? recent)
    {
        var path = Write("StorableSidebar.json", ArcData);
        Write("User Data/Local State", JsonSerializer.Serialize(new
        {
            profile = new
            {
                last_used = last, last_active_profiles = new[] { null, active },
                info_cache = new Dictionary<string, object>
                {
                    ["Default"] = new { name = "Personal Arc" },
                    ["Profile 2"] = new { name = " Team " },
                    ["Profile 99"] = new { name = "Unused" }
                }
            }
        }));
        var preview = ImportArc.PreviewFile(path);
        Assert.Equal([new("Default", "Personal Arc"), new("Profile 2", "Team")], preview.Profiles);
        Assert.Equal(recent, preview.MostRecent);
        Assert.Equal(recent ?? "Default", preview.DefaultProfile);
        Assert.Equal("Team", preview.Select("Profile 2").Sidebar.ProfileNames!.Values.Single());
        Assert.False(preview.Select("Profile 99").HasContent);
    }

    [Fact]
    public void ArcPreviewFallsBackToProfileFileTimestampsWhenLocalStateHasNoRecency()
    {
        var path = Write("StorableSidebar.json", ArcData);
        var personal = Write("User Data/Default/Bookmarks", "synthetic");
        var team = Write("User Data/Profile 2/History", "synthetic");
        var unused = Write("User Data/Guest Profile/Login Data", "synthetic");
        var oldest = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(personal, oldest);
        File.SetLastWriteTimeUtc(team, oldest.AddDays(1));
        File.SetLastWriteTimeUtc(unused, oldest.AddDays(2));
        Assert.Equal("Profile 2", ImportArc.PreviewFile(path).MostRecent);
    }

    [Fact]
    public void ArcPreviewIncludesChromiumOnlyProfilesAndShowsTheirEmptySidebar()
    {
        var path = Write("StorableSidebar.json", ArcData);
        Write("User Data/Local State", """
            {"profile":{"last_used":"Profile 3","info_cache":{"Profile 3":{"name":"Browsing only"},"Profile 4":{"name":"Stale"}}}}
            """);
        Write("User Data/Profile 3/Extensions/id/manifest.json", "{}");
        Write("User Data/Guest Profile/History", "synthetic");
        Write("User Data/System Profile/Bookmarks", "synthetic");
        var preview = ImportArc.PreviewFile(path);
        Assert.Equal([new("Default", "Default"), new("Profile 2", "Profile 2"), new("Profile 3", "Browsing only")], preview.Profiles);
        Assert.Equal("Profile 3", preview.MostRecent);
        Assert.Equal("Profile 3", preview.DefaultProfile);
        var onlyChromium = preview.Select(preview.DefaultProfile);
        Assert.Equal((0, 0, false), (onlyChromium.SpaceCount, onlyChromium.PinnedCount, onlyChromium.HasContent));
        var all = preview.Select(null);
        Assert.Equal((2, 3), (all.SpaceCount, all.PinnedCount));
    }

    [Fact]
    public void ArcPreviewCountsSourceFavoritesOnceAndImportsOnlyTheSelectedSnapshot()
    {
        var path = Write("Arc copy.json", ArcData.Replace("\"spaces\":[\"first\",",
            "\"spaces\":[{\"title\":\"Side Project\",\"profile\":{\"custom\":{\"directoryBasename\":\"Profile 2\"}}},\"first\","));
        var preview = ImportArc.PreviewFile(path);
        Assert.Equal("Default", preview.DefaultProfile);
        File.Delete(path);

        var all = preview.Select(null);
        Assert.Equal((3, 3), (all.SpaceCount, all.PinnedCount));
        var work = preview.Select("Profile 2");
        Assert.Equal((2, 2), (work.SpaceCount, work.PinnedCount));
        Assert.Equal(["Side Project", "Office"], work.Sidebar.Spaces.Select(space => space.Name));
        Assert.All(work.Sidebar.Spaces, space => Assert.Contains(space.Tabs, tab => tab.Url == "https://office.example/"));
        Assert.DoesNotContain(work.Sidebar.Spaces.SelectMany(space => space.Tabs), tab => tab.Url == "https://mail.example/");
        var home = preview.Select("Default");
        Assert.Equal((1, 2), (home.SpaceCount, home.PinnedCount));
        Assert.Equal("Home", Assert.Single(home.Sidebar.Spaces).Name);

        var current = new Workspace { Name = "Already here" };
        var destination = new WindowSession { Spaces = [current], SpaceId = current.Id };
        var libraries = new Dictionary<string, Library>();
        Library Get(string id) => libraries.TryGetValue(id, out var item) ? item : libraries[id] = new();
        var result = ImportSidebars.BrowserSpaces(work.Sidebar, destination, [], Get, new Preferences { ListPins = true, PinFolders = true });
        Assert.Equal((2, 3, 0), (result.Spaces, result.Pins, result.Tabs));
        Assert.Equal(new[] { "Already here", "Side Project", "Office" }, destination.Spaces.Select(space => space.Name));
    }

    [Fact]
    public void ArcPreviewHandlesEmptyUnreadableAndFavoritesOnlySidebars()
    {
        var empty = ImportArc.PreviewFile(Write("empty.json", """{"sidebar":{"containers":[{"spaces":[]}]}}"""));
        Assert.Empty(empty.Profiles);
        Assert.False(empty.Select(null).HasContent);
        Assert.Throws<InvalidDataException>(() => ImportArc.PreviewFile(Write("wrong.json", "{}")));
        var path = Write("favorites.json", """
            {"sidebar":{"containers":[{"spaces":[],"topAppsContainerIDs":[{"default":{}},"top"],
             "items":[{"id":"top","childrenIds":["fav"]},{"id":"fav","title":"Arc favorite",
             "data":{"tab":{"savedURL":"https://favorite.test/","savedTitle":"Favorite"}}}]}]}}
            """);
        var selected = ImportArc.PreviewFile(path).Select("Default");
        Assert.Equal((0, 1, true), (selected.SpaceCount, selected.PinnedCount, selected.HasContent));
        var current = new Workspace { Name = "Here" };
        var destination = new WindowSession { Spaces = [current], SpaceId = current.Id };
        var prefs = new Preferences();
        ImportSidebars.SpacesResult Bring() => ImportSidebars.BrowserSpaces(selected.Sidebar, destination, [], _ => new(), prefs);
        Assert.Equal(1, Bring().Pins);
        Assert.Equal(0, Bring().Pins);
        Assert.Same(current, Assert.Single(destination.Spaces));
        Assert.False(prefs.UsesSpaces);
        var favorite = Assert.Single(current.Tabs);
        Assert.True(favorite.Pinned);
        Assert.False(favorite.PinnedAsRow);
        Assert.Equal("Arc favorite", favorite.Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ArcAllProfilesUsesTheCombinedFavoritesOnlyWhereASpaceLacksItsOwn(bool homeHasFavorite)
    {
        const string input = """
            {"sidebar":{"containers":[{"spaces":[{"title":"Home"},
               {"title":"Office","profile":{"custom":{"directoryBasename":"Profile 2"}}}],
             "topAppsContainerIDs":[{"default":{}},"home",{"custom":{"directoryBasename":"Profile 2"}},"work",
               {"custom":{"directoryBasename":"Profile 3"}},"other"],
             "items":[{"id":"home","childrenIds":["HOME_FAVORITE"]},{"id":"work","childrenIds":["w"]},
               {"id":"other","childrenIds":["o1","o2"]},
               {"id":"h","data":{"tab":{"savedURL":"https://home.example/"}}},
               {"id":"w","data":{"tab":{"savedURL":"https://work.example/"}}},
               {"id":"o1","data":{"tab":{"savedURL":"https://other.example/"}}},
               {"id":"o2","data":{"tab":{"savedURL":"https://elsewhere.example/"}}}]}]}}
            """;
        var path = Write("StorableSidebar.json", input.Replace("HOME_FAVORITE", homeHasFavorite ? "h" : "unused"));
        var preview = ImportArc.PreviewFile(path);
        var all = preview.Select(null);
        Assert.Equal((2, homeHasFavorite ? 2 : 3), (all.SpaceCount, all.PinnedCount));
        var current = new Workspace { Name = "Existing" };
        var window = new WindowSession { Spaces = [current], SpaceId = current.Id };
        var libraries = new Dictionary<string, Library>();
        Library Get(string id) => libraries.TryGetValue(id, out var item) ? item : libraries[id] = new();
        var result = ImportSidebars.BrowserSpaces(all.Sidebar, window, [], Get, new Preferences { UsesSpaces = true });
        Assert.Equal(homeHasFavorite ? 2 : 4, result.Pins);
        Assert.Equal(homeHasFavorite ? ["https://home.example/"] : ["https://work.example/", "https://other.example/", "https://elsewhere.example/"],
            Assert.Single(window.Spaces, space => space.Name == "Home").Tabs.Select(tab => tab.Url));
        Assert.Equal("https://work.example/", Assert.Single(Assert.Single(window.Spaces, space => space.Name == "Office").Tabs).Url);
        var onlyOther = preview.Select("Profile 3");
        Assert.Equal((0, 2), (onlyOther.SpaceCount, onlyOther.PinnedCount));
        Assert.Equal(2, ImportSidebars.BrowserSpaces(onlyOther.Sidebar, window, [], Get, new Preferences { UsesSpaces = true }).Pins);
        Assert.Equal(["https://other.example/", "https://elsewhere.example/"], current.Tabs.Select(tab => tab.Url));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ArcFaviconsFollowTheirSourceProfileAndLandedSpace(bool wal)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Write("Arc/StorableSidebar.json", """
            {"sidebar":{"containers":[{"spaces":[{"title":"Home","containerIDs":["pinned","home"]},
              {"title":"Office","profile":{"custom":{"directoryBasename":"Profile 2"}},"containerIDs":["pinned","work"]}],
              "topAppsContainerIDs":[{"custom":{"directoryBasename":"Profile 2"}},"top"],
              "items":[{"id":"home","childrenIds":["h","root"]},{"id":"work","childrenIds":["w","missing"]},
                {"id":"top","childrenIds":["fav"]},
                {"id":"h","data":{"tab":{"savedURL":"https://same.example/page"}}},
                {"id":"w","data":{"tab":{"savedURL":"https://same.example/page"}}},
                {"id":"root","data":{"tab":{"savedURL":"https://root.example/article"}}},
                {"id":"missing","data":{"tab":{"savedURL":"https://default-only.example/page"}}},
                {"id":"fav","data":{"tab":{"savedURL":"https://favorite.example/"}}}]}]}}
            """);
        Write("Arc/User Data/Local State", """{"profile":{"info_cache":{"Profile 2":{"name":"Team"}}}}""");
        const string schema = """
            CREATE TABLE icon_mapping (page_url TEXT, icon_id INTEGER);
            CREATE TABLE favicon_bitmaps (icon_id INTEGER, width INTEGER, height INTEGER, image_data BLOB);
            """;
        string SqlBitmap(byte marker) => "X'" + Convert.ToHexString(Enumerable.Repeat(marker, 64).ToArray()) + "'";
        var home = Directory.CreateDirectory(Path.Combine(scratch.FullName, "Arc", "User Data", "Default"));
        var work = Directory.CreateDirectory(Path.Combine(scratch.FullName, "Arc", "User Data", "Profile 2"));
        ZenImportTests.WithDatabase(Path.Combine(home.FullName, "Favicons"), schema + $"""
            INSERT INTO icon_mapping VALUES ('https://same.example/page', 1), ('https://same.example/', 2),
              ('https://root.example/', 3), ('https://default-only.example/page', 4), ('https://favorite.example/', 5);
            INSERT INTO favicon_bitmaps VALUES (1, 16, 16, {SqlBitmap(1)}), (1, 32, 32, {SqlBitmap(2)}),
              (1, 300, 300, {SqlBitmap(9)}), (2, 64, 64, {SqlBitmap(3)}), (3, 32, 32, {SqlBitmap(4)}),
              (4, 32, 32, {SqlBitmap(5)}), (5, 32, 32, {SqlBitmap(9)});
            """, wal, () =>
        ZenImportTests.WithDatabase(Path.Combine(work.FullName, "Favicons"), schema + $"""
            INSERT INTO icon_mapping VALUES ('https://same.example/page', 1), ('https://favorite.example/', 2),
              ('https://unrelated.example/', 3);
            INSERT INTO favicon_bitmaps VALUES (1, 32, 32, {SqlBitmap(6)}), (2, 32, 32, {SqlBitmap(7)}),
              (3, 32, 32, {SqlBitmap(8)});
            """, wal, () =>
        {
            var preview = ImportArc.PreviewFile(path);
            var chosen = preview.Select("Profile 2");
            Assert.Equal(new byte[] { 6, 7 }, preview.ReadFavicons(chosen).Select(icon => icon.Bitmap[0]));
            Assert.Equal(new byte[] { 2, 4 }, preview.ReadFavicons(preview.Select("Default")).Select(icon => icon.Bitmap[0]));

            var all = preview.Select(null);
            var icons = preview.ReadFavicons(all).ToLookup(icon => icon.Space);
            var current = new Workspace { Name = "Existing", Profile = "destination-home" };
            var team = new Workspace { Name = "Office", Profile = "destination-team" };
            var destination = new WindowSession { Spaces = [current], SpaceId = current.Id };
            var libraries = new Dictionary<string, Library> { [team.Profile] = new() { ProfileLabel = "Team" } };
            Library Get(string id) => libraries.TryGetValue(id, out var item) ? item : libraries[id] = new();
            var landed = new Dictionary<string, (Uri Page, byte Marker)[]>();
            ImportSidebars.BrowserSpaces(all.Sidebar, destination, [team], Get, new Preferences { UsesSpaces = true },
                (source, target) => landed.Add(target.Profile, icons[source].Select(icon => (icon.Page, icon.Bitmap[0])).ToArray()));
            Assert.Equal(new byte[] { 2, 4, 7 }, landed[current.Profile].Select(icon => icon.Marker));
            Assert.Equal("https://root.example/article", landed[current.Profile][1].Page.AbsoluteUri);
            Assert.Equal(new byte[] { 6, 7 }, landed[team.Profile].Select(icon => icon.Marker));
        }));
    }

    [Fact]
    public void ArcFaviconsTreatLooseFavoritesAndUnreadableOrDetachedCachesAsOptional()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Write("StorableSidebar.json", """
            {"sidebar":{"containers":[{"spaces":[],"topAppsContainerIDs":[{"custom":{"directoryBasename":"Profile 2"}},"top"],
             "items":[{"id":"top","childrenIds":["fav"]},{"id":"fav","data":{"tab":{"savedURL":"https://favorite.example/"}}}]}]}}
            """);
        var db = Write("User Data/Profile 2/Favicons", "not a database");
        var preview = ImportArc.PreviewFile(path);
        Assert.Empty(preview.ReadFavicons(preview.Select("Profile 2")));
        File.Delete(db);
        ZenImportTests.WithDatabase(db, """
            CREATE TABLE icon_mapping (page_url TEXT, icon_id INTEGER);
            CREATE TABLE favicon_bitmaps (icon_id INTEGER, width INTEGER, height INTEGER, image_data BLOB);
            INSERT INTO icon_mapping VALUES ('https://favorite.example/', 1);
            INSERT INTO favicon_bitmaps VALUES (1, 32, 32, zeroblob(64));
            """, false, () =>
        {
            var selection = preview.Select("Profile 2");
            var icon = Assert.Single(preview.ReadFavicons(selection));
            Assert.Null(icon.Space);
            var current = new Workspace { Name = "Existing" };
            var destination = new WindowSession { Spaces = [current], SpaceId = current.Id };
            var result = ImportSidebars.BrowserSpaces(selection.Sidebar, destination, [], _ => new(), new Preferences(),
                (source, target) => { Assert.Same(icon.Space, source); Assert.Same(current, target); });
            Assert.Equal(1, result.Pins);
            var detached = ImportArc.PreviewFile(Write("Copy.json", File.ReadAllText(path)));
            Assert.Empty(detached.ReadFavicons(detached.Select("Profile 2")));
        });
    }

    [Fact]
    public void FindsTheMostRecentReadableArcSidebarAcrossWindowsInstallations()
    {
        Assert.Null(ImportArc.FindWindowsSidebar(scratch.FullName));
        var direct = Write("Arc/StorableSidebar.json", ArcData);
        var packaged = Write("Packages/TheBrowserCompany.Arc_example/LocalCache/Local/Arc/StorableSidebar.json", ArcData);
        var other = Write("Packages/AnotherCompany.Arc_example/LocalCache/Local/Arc/StorableSidebar.json", ArcData);
        var empty = Write("Packages/TheBrowserCompany.Arc_empty/LocalCache/Local/Arc/StorableSidebar.json", "");
        var when = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(direct, when);
        File.SetLastWriteTimeUtc(packaged, when.AddDays(1));
        File.SetLastWriteTimeUtc(other, when.AddDays(2));
        File.SetLastWriteTimeUtc(empty, when.AddDays(3));

        var suggested = ImportArc.FindWindowsSidebar(scratch.FullName);
        Assert.Equal(Path.GetFullPath(packaged), suggested);
        Assert.Equal(["Office", "Home"], ImportArc.ReadFile(suggested!).Spaces.Select(space => space.Name));
        File.Delete(packaged);
        Assert.Equal(Path.GetFullPath(direct), ImportArc.FindWindowsSidebar(scratch.FullName));
    }

    [Fact]
    public void ReimportReusesProfilesAndFoldersAndRespectsPinnedRowPreferences()
    {
        var path = Write("StorableSidebar.json", ArcData);
        var libraries = new Dictionary<string, Library>();
        Library Get(string id) => libraries.TryGetValue(id, out var item) ? item : libraries[id] = new();
        foreach (var rows in new[] { true, false })
        {
            var current = new Workspace { Name = "Existing", Profile = "Default", Tabs = [new Tab { Url = "https://existing.example/" }] };
            var window = new WindowSession { Spaces = [current], SpaceId = current.Id };
            var prefs = new Preferences { ListPins = rows, PinFolders = true, UsesSpaces = true };
            ImportSidebars.SpacesResult Bring() => ImportSidebars.BrowserSpaces(ImportArc.ReadFile(path), window, [], Get, prefs);
            var first = Bring();
            Assert.Equal(2, first.Spaces);
            Assert.Equal(rows ? 3 : 2, first.Pins);
            Assert.Equal(rows ? 0 : 1, first.Tabs);
            var work = Assert.Single(window.Spaces, item => item.Name == "Office");
            Assert.Equal("Profile 2", Get(work.Profile).ProfileLabel);
            var named = Assert.Single(work.Tabs, tab => tab.Name == "Written name");
            Assert.Equal(rows, named.PinnedAsRow);
            var group = Assert.Single(work.Groups);
            Assert.Equal(group.Id, named.GroupId);
            Assert.Equal(rows, group.PinFolder);
            var second = Bring();
            Assert.Equal((0, 0, 0), (second.Spaces, second.Pins, second.Tabs));
            Assert.Single(work.Groups);
            Assert.Equal(2, work.Tabs.Count);
            Assert.Equal(3, window.Spaces.Count);
        }
    }

    [Fact]
    public void ZenMergedIntoAWindowKeepsFolderCollapseAndStaticLabels()
    {
        var file = Write("zen-sessions.json", """
            {"spaces":[{"uuid":"s","name":"Study"}],
             "groups":[{"id":"g","name":"TODO","collapsed":true}],
             "tabs":[{"zenWorkspace":"s","groupId":"g","zenStaticLabel":"Mine","entries":[{"url":"https://learn.example/","title":"Lesson"}]}]}
            """);
        var current = new Workspace();
        var window = new WindowSession { Spaces = [current], SpaceId = current.Id };
        ImportSidebars.BrowserSpaces(new(ImportZen.ReadFile(file)), window, [], _ => new Library(), new Preferences());
        Assert.Equal("Study", Assert.Single(window.Spaces).Name);
        var tab = Assert.Single(current.Tabs);
        Assert.Equal("Mine", tab.Name);
        Assert.Equal("Lesson", tab.Title);
        Assert.True(tab.Waiting);
        Assert.True(Assert.Single(current.Groups).Collapsed);
    }

    [Fact]
    public void ChromiumBookmarksKeepRootOrderNestedFoldersAndConcurrentEdits()
    {
        var path = Write("Bookmarks", """
            {"roots":{
              "synced":{"children":[{"type":"url","name":"Phone","url":"https://phone.test/"}]},
              "other":{"children":[{"type":"url","name":"Other copy","url":"https://home.test/"}]},
              "bookmark_bar":{"children":[
                {"type":"url","name":"Home","url":"https://home.test/"},
                {"type":"folder","name":"Work","children":[{"type":"folder","name":"Articles","children":[
                  {"type":"url","name":"Story","url":"https://user:pw@news.test/1"},
                  {"type":"url","name":"Not a web address","url":"javascript:alert(1)"}]}]},
                {"type":"url","name":"Duplicate","url":"https://home.test/"}]}}}
            """);
        var incoming = ImportFile.BrowserBookmarks(path);
        Assert.Equal(["Home", "Story", "Duplicate", "Other copy", "Phone"], incoming.Select(bookmark => bookmark.Title));
        Assert.Equal(["", "Work / Articles", "", "Other", "Mobile"], incoming.Select(bookmark => bookmark.Folder));
        Assert.Equal("https://news.test/1", incoming[1].Url);
        List<Bookmark> destination = [new Bookmark("Changed while reading", "https://home.test/")];
        Assert.Equal(3, ImportFile.MergeBookmarks(incoming, destination));
        Assert.Equal(0, ImportFile.MergeBookmarks(incoming, destination));
        Assert.Equal("Changed while reading", destination[0].Title);
        Assert.Throws<InvalidDataException>(() => ImportFile.BrowserBookmarks(Write("not-bookmarks.json", "{}")));
    }

    [Fact]
    public void ChromiumTreeImportRetainsEmptyAndSameNameFoldersWhenMerged()
    {
        var path = Write("Bookmarks", """
            {"roots":{
              "bookmark_bar":{"children":[
                {"type":"folder","name":"Reading / Later","children":[{"type":"url","name":"One","url":"https://one.test/"}]},
                {"type":"folder","name":"Reading / Later","children":[]},
                {"type":"folder","name":"Reading / Later","children":[{"type":"url","name":"Two","url":"https://two.test/"}]}]},
              "other":{"children":[{"type":"folder","name":"Empty","children":[]}]},
              "synced":{"children":[]}}}
            """);
        var incoming = ImportFile.BrowserBookmarkTree(path);
        var library = new Library();
        library.AddBookmark("Already here", "existing.test");
        Assert.Equal(2, library.MergeBookmarks(incoming));
        Assert.Equal(0, library.MergeBookmarks(incoming));
        var rows = library.BookmarkTree();
        Assert.Equal(["Already here", "Reading / Later", "Reading / Later", "Reading / Later", "Other"],
            rows.Select(node => node.Label));
        Assert.Equal("One", Assert.Single(rows[1].Children).Label);
        Assert.Empty(rows[2].Children);
        Assert.Equal("Two", Assert.Single(rows[3].Children).Label);
        Assert.Equal("Empty", Assert.Single(rows[4].Children).Label);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirefoxBookmarksUseToolbarMenuOtherAndMobileWithoutTagsOrSeparators(bool wal)
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Path.Combine(scratch.FullName, "places.sqlite");
        ZenImportTests.WithDatabase(file, """
            CREATE TABLE moz_places (id INTEGER PRIMARY KEY, url TEXT);
            CREATE TABLE moz_bookmarks (id INTEGER PRIMARY KEY, type INTEGER, parent INTEGER, title TEXT, guid TEXT, fk INTEGER, position INTEGER);
            INSERT INTO moz_places VALUES (1,'https://toolbar.test/'), (2,'https://menu.test/'),
                (3,'https://other.test/'), (4,'https://mobile.test/'), (5,'file:///not-a-web-page'), (6,'https://tags.test/');
            INSERT INTO moz_bookmarks VALUES
                (1,2,0,'Toolbar','toolbar_____',NULL,1),(2,2,0,'Menu','menu________',NULL,0),
                (3,2,0,'Other','unfiled_____',NULL,2),(4,2,0,'Mobile','mobile______',NULL,3),
                (5,2,1,'Tags','tags________',NULL,0),(6,2,1,'News',NULL,NULL,1),(7,2,6,'Daily',NULL,NULL,0),
                (8,1,7,'Headlines',NULL,1,0),(9,1,2,'Menu link',NULL,2,0),
                (10,1,3,'Other link',NULL,3,0),(11,1,4,'Phone link',NULL,4,0),
                (12,1,1,'Invalid',NULL,5,0),(13,1,5,'Bookkeeping',NULL,6,0),(14,3,2,NULL,NULL,NULL,1),
                (15,2,6,'Daily',NULL,NULL,1),(16,2,2,'Empty',NULL,NULL,2);
            """, wal, () =>
        {
            var imported = ImportFile.BrowserBookmarks(file);
            Assert.Equal(["Headlines", "Menu link", "Other link", "Phone link"], imported.Select(item => item.Title));
            Assert.Equal(["News / Daily", "", "Other", "Mobile"], imported.Select(item => item.Folder));
            var tree = ImportFile.BrowserBookmarkTree(file);
            Assert.Equal(["News", "Menu link", "Empty", "Other", "Mobile"], tree.Select(node => node.Label));
            Assert.Equal(["Daily", "Daily"], tree[0].Children.Select(node => node.Label));
            Assert.Empty(tree[0].Children[1].Children);
            Assert.Empty(tree[2].Children);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DiaSQLiteExportKeepsFavoritesNestedGroupsAndMultiplePanesButOmitsDeletedAndLooseTabs(bool wal)
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Path.Combine(scratch.FullName, "tabs.db");
        ZenImportTests.WithDatabase(file, """
            CREATE TABLE spaces (id TEXT PRIMARY KEY, title TEXT, creation_date TEXT, theme TEXT);
            CREATE TABLE nodes (id INTEGER PRIMARY KEY, kind TEXT, entity_id TEXT, parent_id INTEGER, "order" INTEGER, deleted_at TEXT, space_id TEXT);
            CREATE TABLE tab_groups (id TEXT PRIMARY KEY, title TEXT);
            CREATE TABLE content_panes (id TEXT PRIMARY KEY, custom_title TEXT);
            CREATE TABLE web_contents (id INTEGER PRIMARY KEY, content_pane_id TEXT, url TEXT, title TEXT);
            INSERT INTO spaces VALUES ('work','Work','2026-10-02','neutral'),('home','Home','2026-10-01','yellow');
            INSERT INTO nodes VALUES (1,'pinned_container','pc1',NULL,0,NULL,'home'),(2,'pinned_container','pc2',NULL,1,NULL,'work'),
                (3,'favorites','fav1',NULL,2,NULL,'home'),(4,'tab','t1',3,0,NULL,'home'),(5,'content_pane','p1',4,0,NULL,'home'),
                (6,'tab','t2',1,0,NULL,'home'),(7,'content_pane','p2',6,0,NULL,'home'),(8,'group','g1',1,1,NULL,'home'),
                (9,'tab','t3',8,0,NULL,'home'),(10,'content_pane','p3',9,0,NULL,'home'),(11,'content_pane','p4',9,1,NULL,'home'),
                (12,'group','g2',8,1,NULL,'home'),(13,'tab','t4',12,0,NULL,'home'),(14,'content_pane','p5',13,0,NULL,'home'),
                (15,'tab','t5',1,2,'2026-10-20','home'),(16,'content_pane','p6',15,0,NULL,'home'),
                (17,'tab','t6',2,0,NULL,'work'),(18,'content_pane','p7',17,0,NULL,'work'),
                (19,'window','w1',NULL,3,NULL,'home'),(20,'tab','t7',19,0,NULL,'home'),(21,'content_pane','p8',20,0,NULL,'home');
            INSERT INTO tab_groups VALUES ('g1','Reading'),('g2','Deep');
            INSERT INTO content_panes VALUES ('p1',NULL),('p2','My docs'),('p3',NULL),('p4',NULL),('p5',NULL),('p6',NULL),('p7',NULL),('p8',NULL);
            INSERT INTO web_contents (content_pane_id,url,title) VALUES ('p1','https://mail.example/','Mail'),('p2','https://docs.example/','Docs'),
                ('p3','https://left.example/','Left'),('p4','https://right.example/','Right'),('p5','https://deep.example/','Deep read'),
                ('p6','https://gone.example/','Deleted'),('p7','https://ci.example/','CI'),('p8','https://open.example/','Open');
            """, wal, () =>
        {
            var result = ImportSidebars.Dia(file);
            Assert.Equal(["Home", "Work"], result.Spaces.Select(space => space.Name));
            var home = result.Spaces[0];
            Assert.Equal(SpacePalette.Colour(3), home.Color);
            Assert.Equal(["Mail", "My docs", "Left", "Right", "Deep read"], home.Tabs.Select(tab => tab.Title));
            Assert.False(home.Tabs[0].PinnedAsRow);
            Assert.True(home.Tabs[1].PinnedAsRow);
            var reading = Assert.Single(home.Groups, group => group.Name == "Reading");
            Assert.Equal(reading.Id, home.Tabs[2].GroupId);
            Assert.Equal(reading.Id, home.Tabs[3].GroupId);
            Assert.Equal(reading.Id, Assert.Single(home.Groups, group => group.Name == "Deep").ParentId);
            Assert.Equal("CI", Assert.Single(result.Spaces[1].Tabs).Title);
        });
    }

    [Fact]
    public void NonSQLiteDiaInputIsRejectedWithoutAnyModification()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Write("tabs.db", "Not a readable SQLite file");
        var error = Assert.Throws<InvalidDataException>(() => ImportSidebars.Dia(file));
        Assert.Contains("unencrypted SQLite export", error.Message);
        Assert.Equal("Not a readable SQLite file", File.ReadAllText(file));
    }
}
