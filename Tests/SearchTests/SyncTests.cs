using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SyncTests
{
    private const double Now = 1_800_000_000;

    [Fact]
    public void MissingCatalogRowsFromAnOlderCheckpointDoNotBecomeDeletions()
    {
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var home = new Workspace { Profile = profile, IsProfileHome = true };
        var unseen = new Workspace { Profile = profile, Name = "Unopened", Tabs =
            [new Tab { Pinned = true, Url = "https://example.test/" }] };
        var library = new Library();
        var agreed = SyncItems.ProfileItems([unseen, home], profile, library, new Dictionary<string, string>());
        var baseline = Pass(agreed, null, "peer", Now);
        var catalog = SyncItems.ProfileItems([home], profile, library, agreed, catalogOnly: true);
        Assert.True(SyncMerge.Same(baseline, Pass(catalog, baseline, "local", Now + 1)));
        var open = SyncItems.ProfileItems([home], profile, library, agreed);
        var removed = Pass(open, baseline, "local", Now + 1);
        Assert.Null(removed["space:" + unseen.Id.ToString("D").ToUpperInvariant()].Value);
    }

    [Fact]
    public void DormantProfilePinsSurviveDiskWithoutSavingOpenPagesOrPrivateTabs()
    {
        using var sandbox = new Sandbox();
        var store = new Store(sandbox.Data("dormant"));
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var folder = new TabGroup { PinFolder = true, Name = "Reference" };
        var pin = new Tab
        {
            Pinned = true, PinHome = "https://pin.test/", Url = "https://away.test/",
            PinTitle = "Saved", Title = "Current document", GroupId = folder.Id
        };
        var home = new Workspace { Profile = profile, IsProfileHome = true };
        var away = new Workspace
        {
            Profile = profile, SeparateSignIns = true, Groups = [folder],
            Tabs = [pin, new Tab { Private = true, Pinned = true, Url = "https://private.test/" },
                new Tab { Url = "https://unsaved.test/" }]
        };
        var saved = StoredProfile.Capture([home, away], away.Id).Single();
        var library = new Library();
        var live = SyncItems.ProfileItems([home, away], profile, library, new Dictionary<string, string>());
        live["future:key"] = "opaque";
        live["pin:" + Guid.NewGuid() + ":" + Guid.NewGuid()] = """{"home":"file:///invalid"}""";
        Assert.True(SyncItems.KeepProfilePins(library, live));
        Assert.False(SyncItems.KeepProfilePins(library, live));
        store.Write("library-" + profile, library);
        var restored = store.Read("library-" + profile, () => new Library());
        var records = Assert.IsType<Dictionary<string, string>>(restored.SyncProfilePins);
        var json = JsonSerializer.Serialize(records);
        foreach (var excluded in new[] { "away.test", "Current document", "private.test", "unsaved.test", "invalid", "opaque" })
            Assert.DoesNotContain(excluded, json);
        var session = Assert.IsType<WindowSession>(saved.Open(true));
        SyncItems.RestoreProfilePins(session, records);
        SyncItems.RestoreProfilePins(session, records);
        Assert.Empty(session.Spaces[0].Tabs);
        var reopened = Assert.Single(session.Spaces[1].Tabs);
        Assert.Equal("https://pin.test/", reopened.Url);
        Assert.Equal("Saved", reopened.PinTitle);
        Assert.Equal(folder.Id, reopened.GroupId);
        Assert.True(SyncItems.KeepProfilePins(restored, new Dictionary<string, string>()));
        Assert.Null(restored.SyncProfilePins);
    }

    [Fact]
    public void ConcurrentItemsMergeAndAnEditAfterSeeingTheWinnerBeatsAClockAhead()
    {
        var first = Pass(new() { ["a"] = "original" }, null, "first", Now);
        Assert.Equal(Now, first["a"].Stamp);
        var emptyPeer = new Dictionary<string, SyncEntry>();
        Assert.Equal(0, Pass(new() { ["a"] = "original" }, null, "joining", Now, emptyPeer)["a"].Stamp);
        var second = Pass(new() { ["a"] = "original", ["b"] = "new" }, null, "second", Now + 30, first);
        Assert.Equal("original", second["a"].Value);
        Assert.Equal(0, second["b"].Stamp);
        var left = Pass(new() { ["a"] = "left" }, first, "first", Now + 10);
        var right = Pass(new() { ["a"] = "right", ["b"] = "new" }, second, "second", Now + 11);
        var merged = SyncMerge.Merge([left, right]);
        Assert.True(SyncMerge.Same(merged, SyncMerge.Merge([right, left])));
        Assert.Equal("right", merged["a"].Value);
        Assert.Equal("new", merged["b"].Value);
        var backwards = Pass(new() { ["a"] = "next", ["b"] = "new" }, merged, "first", Now - 60);
        Assert.Equal("next", backwards["a"].Value);
        Assert.True(backwards["a"].Stamp > merged["a"].Stamp);
        Assert.True(SyncMerge.Same(backwards, Pass(SyncMerge.Live(backwards), backwards, "second", Now + 100)));
    }

    [Fact]
    public void DeletesTravelJoiningDoesNotResurrectAndExplicitLaterEditCanRestore()
    {
        var first = Pass(new() { ["a"] = "initial" }, null, "first", Now);
        var deleted = Pass([], first, "first", Now + 1);
        Assert.Null(deleted["a"].Value);
        Assert.Null(Pass(new() { ["a"] = "stale" }, null, "joining", Now + 2, deleted)["a"].Value);
        var restored = Pass(new() { ["a"] = "explicit" }, deleted, "second", Now - 1);
        Assert.Equal("explicit", restored["a"].Value);
        Assert.Empty(Pass([], deleted, "second", Now + SyncMerge.TombstoneLife + 2));
        var tie = new SyncEntry("text", Now, "first");
        Assert.True(SyncMerge.Wins(tie with { Value = null }, tie));
        Assert.True(SyncMerge.Wins(tie with { Author = "second" }, tie with { Value = null }));
    }

    [Fact]
    public void ResetGuardAndUnreadEntriesSurviveWithoutMakingTombstones()
    {
        var baseline = Enumerable.Range(1, 5).ToDictionary(index => $"pin:{index}", _ => new SyncEntry("pin", Now, "device"));
        baseline["infolder:example"] = new("folder", Now, "device");
        baseline["unknown:future"] = new("value", Now, "future");
        var result = SyncMerge.Pass(new Dictionary<string, string> { ["unknown:future"] = "fallback" },
            baseline, [], "device", Now + 1, (key, _) => key != "unknown:future");
        Assert.True(SyncMerge.Same(baseline, result));
        var edited = Pass(new() { ["pin:1"] = "pin" }, baseline, "device", Now + 1);
        Assert.Null(edited["pin:2"].Value);
    }

    [Fact]
    public void SwiftKeysTombstonesAndUnknownKindsRoundTripAndBadFilesAreIgnored()
    {
        const string id = "918E1B80-2F98-4C48-9366-BAC481FEEAA4";
        const string json = """
            {"device":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","format":1,"items":{
            "future:key":{"d":"old","t":17,"v":"[]"},"set:look":{"d":"old","t":18},
            "bad":{"d":"old","t":-1}},"name":"Other device","scope":"app","written":20}
            """;
        var decoded = Assert.IsType<SyncFile>(SyncMerge.Decode(Encoding.UTF8.GetBytes(json), "app"));
        Assert.Equal(id, decoded.Device);
        Assert.Equal("[]", decoded.Items["future:key"].Value);
        Assert.Null(decoded.Items["set:look"].Value);
        Assert.False(decoded.Items.ContainsKey("bad"));
        Assert.True(SyncMerge.Same(decoded.Items, SyncMerge.Decode(SyncMerge.Encode(decoded), "app")!.Items));
        Assert.Null(SyncMerge.Decode(SyncMerge.Encode(decoded), SyncFolder.ProfileScope(SyncFolder.Personal)));
        Assert.Null(SyncMerge.Decode(SyncMerge.Encode(decoded with { Format = 2 }), "app"));
        Assert.Null(SyncMerge.Decode("{"u8, "app"));
    }

    [Fact]
    public void SyncSettingsUseAnAllowlistAndOnlyExplicitSearches()
    {
        var source = new Preferences
        {
            Look = Look.Dark, SiteIcons = true, GlobalPrivacyControl = true, DownloadFolder = @"W:\private",
            SavePasswords = true, Engine = new SearchEngine("Example", "https://example.test/search?q=%s")
        };
        var personal = new Library { SiteSearches = new() { ["docs"] = "https://docs.test/?q=%s" } };
        personal.LearnedSearches.Add(new SearchSite("Private", "private.test", "https://private.test/?q=%s"));
        var live = SyncSettings.Items(source, personal, new Dictionary<string, string>());
        var target = new Preferences { DownloadFolder = @"W:\local", SavePasswords = false };
        var targetLibrary = new Library();
        Assert.True(SyncSettings.Apply(live, target, targetLibrary));
        Assert.Equal(Look.Dark, target.Look);
        Assert.True(target.SiteIcons);
        Assert.True(target.GlobalPrivacyControl);
        Assert.Equal(source.Engine.Template, target.Engine.Template);
        Assert.Equal(personal.SiteSearches["docs"], targetLibrary.SiteSearches["docs"]);
        Assert.Empty(targetLibrary.LearnedSearches);
        Assert.DoesNotContain("private", string.Join(" ", live.Values), StringComparison.Ordinal);
        Assert.Equal(@"W:\local", target.DownloadFolder);
        Assert.False(target.SavePasswords);
        Assert.False(SyncSettings.Apply(live, target, targetLibrary));
    }

    [Fact]
    public void SwiftSearchSettingsKeepCustomFieldsWhileUsingABuiltInEngine()
    {
        const string mac = "918E1B80-2F98-4C48-9366-BAC481FEEAA4";
        // Format 1 and item values follow the release SyncFile, SyncSettings and Keyword Codable shapes.
        const string snapshot = """
            {"device":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","format":1,"items":{
            "set:glyph":{"d":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","t":1800000000,"v":"\"letters\""},
            "set:pins.home":{"d":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","t":1800000000,"v":"true"},
            "set:search.custom":{"d":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","t":1800000000,"v":"\"https:\/\/finder.test\/%s?q=%s\""},
            "set:search.customSuggest":{"d":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","t":1800000000,"v":"\"https:\/\/suggest.test\/?q=%s\""},
            "set:search.engine":{"d":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","t":1800000000,"v":"\"bing\""},
            "set:search.keywords":{"d":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","t":1800000000,"v":"[{\"id\":\"A18E1B80-2F98-4C48-9366-BAC481FEEAA4\",\"keyword\":\"docs\",\"template\":\"https:\/\/docs.test\/?q=%s\"}]"},
            "set:tabs.close.after":{"d":"918E1B80-2F98-4C48-9366-BAC481FEEAA4","t":1800000000,"v":"168"}},
            "name":"Fixture Mac","scope":"app","written":1800000000}
            """;
        using var sandbox = new Sandbox();
        var directory = Path.Combine(sandbox.Share, SyncFolder.Inside, SyncFolder.AppScope);
        Directory.CreateDirectory(directory);
        var macFile = Path.Combine(directory, mac + ".json");
        File.WriteAllText(macFile, snapshot);
        var windows = sandbox.Device("windows");
        var read = windows.Read(SyncFolder.AppScope);
        var fixture = Assert.Single(read.Peers);
        var agreed = SyncMerge.Live(fixture.Items);
        var prefs = new Preferences { PinsGoHome = false };
        var personal = new Library();
        Assert.True(prefs.SiteIcons);
        Assert.Equal(agreed["set:glyph"], SyncSettings.Items(prefs, personal, agreed)["set:glyph"]);
        Assert.Equal(agreed["set:search.custom"], SyncSettings.Items(prefs, personal, agreed)["set:search.custom"]);

        Assert.True(SyncSettings.Apply(agreed, prefs, personal));
        Assert.Equal("Bing", prefs.Engine.Name);
        Assert.Equal("https://finder.test/%s?q=%s", prefs.CustomEngine().Template);
        Assert.Equal("https://suggest.test/?q=%s", prefs.CustomEngine().Suggestions);
        Assert.False(prefs.SiteIcons);
        Assert.False(prefs.PinsGoHome); // Retired settings preserve local choices.
        Assert.Equal((int)TabLife.Week, prefs.CloseAfterHours);
        Assert.False(SyncSettings.Apply(agreed, prefs, personal));
        var captured = SyncSettings.Items(prefs, personal, agreed);
        foreach (var (key, value) in agreed)
            Assert.Equal(key == "set:pins.home" ? "false" : value, captured[key]);

        prefs.ChooseSearchEngine(prefs.CustomEngine());
        prefs.SiteIcons = true;
        captured = SyncSettings.Items(prefs, personal, agreed);
        Assert.Equal("\"custom\"", captured["set:search.engine"]);
        Assert.Equal("\"icons\"", captured["set:glyph"]);
        Assert.Equal(agreed["set:search.custom"], captured["set:search.custom"]);
        Assert.Equal(agreed["set:search.customSuggest"], captured["set:search.customSuggest"]);

        windows.Publish(read, fixture.Items, Now + 1);
        Publish(windows, SyncFolder.AppScope, captured, Now + 2);
        using (var published = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, windows.Device + ".json"))))
        {
            var file = published.RootElement;
            Assert.Equal(1, file.GetProperty("format").GetInt32());
            Assert.Equal(windows.Device, file.GetProperty("device").GetString());
            Assert.Equal("app", file.GetProperty("scope").GetString());
            var items = file.GetProperty("items");
            Assert.Equal("\"custom\"", items.GetProperty("set:search.engine").GetProperty("v").GetString());
            Assert.Equal(windows.Device, items.GetProperty("set:search.engine").GetProperty("d").GetString());
            Assert.Equal(Now + 2, items.GetProperty("set:search.engine").GetProperty("t").GetDouble());
            Assert.Equal("false", items.GetProperty("set:pins.home").GetProperty("v").GetString());
            Assert.Equal(mac, items.GetProperty("set:search.custom").GetProperty("d").GetString());
        }
        Assert.Equal(snapshot, File.ReadAllText(macFile));

        Assert.True(SyncSettings.Apply(new Dictionary<string, string> { ["set:search.custom"] = "\"\"" }, prefs, personal));
        Assert.True(prefs.Engine.IsCustom());
        Assert.Equal(SearchEngine.BuiltIn[0].Template, prefs.Engine.Template);
        Assert.Equal("https://suggest.test/?q=%s", prefs.Engine.Suggestions);
        captured = SyncSettings.Items(prefs, personal, agreed);
        Assert.Equal("\"custom\"", captured["set:search.engine"]);
        Assert.Equal("\"\"", captured["set:search.custom"]);
        Assert.False(SyncSettings.Apply(new Dictionary<string, string> { ["set:tabs.close.after"] = "48" }, prefs, personal));
        Assert.Equal((int)TabLife.Week, prefs.CloseAfterHours);
    }

    [Fact]
    public void GlyphChoiceSurvivesSavingAndReadsAnExistingWindowsPreference()
    {
        using var sandbox = new Sandbox();
        var directory = sandbox.Data("settings");
        var store = new Store(directory);
        var agreed = new Dictionary<string, string> { ["set:glyph"] = "\"letters\"" };
        store.Write("preferences", new Preferences());
        var prefs = store.Read("preferences", () => new Preferences());
        Assert.Equal("\"letters\"", SyncSettings.Items(prefs, new Library(), agreed)["set:glyph"]);
        prefs.SiteIcons = true;
        store.Write("preferences", prefs);
        prefs = store.Read("preferences", () => new Preferences());
        Assert.Equal("\"icons\"", SyncSettings.Items(prefs, new Library(), agreed)["set:glyph"]);
        File.WriteAllText(Path.Combine(directory, "preferences.json"), """{"SiteIcons":false}""");
        prefs = store.Read("preferences", () => new Preferences());
        Assert.False(prefs.SiteIcons);
        Assert.Equal("\"letters\"", SyncSettings.Items(prefs, new Library(), new Dictionary<string, string>())["set:glyph"]);
    }

    [Fact]
    public void SwiftProfileItemsKeepTheirWireTextAfterWindowsAdoptsThem()
    {
        const string space = "00000000-0000-0000-0000-000000000001";
        const string folder = "A18E1B80-2F98-4C48-9366-BAC481FEEAA1";
        const string feed = "A18E1B80-2F98-4C48-9366-BAC481FEEAA2";
        const string pin = "A18E1B80-2F98-4C48-9366-BAC481FEEAA3";
        const string shared = "A18E1B80-2F98-4C48-9366-BAC481FEEAA4";
        const string bookmark = "A18E1B80-2F98-4C48-9366-BAC481FEEAA5";
        // These are the item values produced by the release shapes with sorted keys and unescaped slashes.
        var swift = new Dictionary<string, string>
        {
            ["space:" + space] = """{"colour":2,"icon":"briefcase","name":"Work","sharesSignIns":false}""",
            ["gradient:" + space] = """{"angle":135,"colours":["#4285f5","#33a873"],"grain":true}""",
            ["strength:" + space] = "\"bold\"",
            ["order:spaces"] = $"""["{space}"]""",
            ["pinfolders:" + space] = $"""["{folder}","{feed}"]""",
            ["pinfolder:" + space + ":" + folder] = """{"color":3,"name":"Reading"}""",
            ["pinfolder:" + space + ":" + feed] = $$"""{"feed":"https://feed.test","name":"Feed","parent":"{{folder}}"}""",
            ["pin:" + space + ":" + pin] = """{"home":"https://docs.test","letter":"D"}""",
            ["title:pin:" + pin] = "\"Docs\"",
            ["infolder:" + pin] = "\"" + folder + "\"",
            ["order:pins:" + space] = $"""["{pin}"]""",
            ["pin:shared:" + shared] = """{"home":"https://shared.test","letter":"S","listed":false}""",
            ["title:pin:" + shared] = "\"Shared\"",
            ["order:pins:shared"] = $"""["{shared}"]""",
            ["bm:" + bookmark] = """{"title":"Bookmark","url":"https://bookmark.test"}""",
            ["kids:root"] = $"""["{bookmark}"]"""
        };
        using var sandbox = new Sandbox();
        var scope = SyncFolder.ProfileScope(SyncFolder.Personal);
        var directory = Path.Combine(sandbox.Share, SyncFolder.Inside, scope);
        Directory.CreateDirectory(directory);
        const string mac = "918E1B80-2F98-4C48-9366-BAC481FEEAA4";
        var source = swift.ToDictionary(pair => pair.Key, pair => new SyncEntry(pair.Value, Now, mac));
        source["future:layout"] = new("{}", Now, mac);
        source["bm:A18E1B80-2F98-4C48-9366-BAC481FEEAA6"] = new(null, Now, mac);
        var macFile = Path.Combine(directory, mac + ".json");
        File.WriteAllBytes(macFile, JsonSerializer.SerializeToUtf8Bytes(new
        {
            device = mac, format = 1, items = source.ToDictionary(pair => pair.Key,
                pair => new { d = pair.Value.Author, t = pair.Value.Stamp, v = pair.Value.Value }),
            name = "Fixture Mac", scope, written = Now
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        var device = sandbox.Device("windows");
        var read = device.Read(scope);
        var merged = SyncMerge.Pass(new Dictionary<string, string>(), null, read.Peers.Select(file => file.Items),
            device.Device, Now + 1, SyncItems.Understood);
        var live = SyncMerge.Live(merged);
        var local = new Workspace { Id = Guid.Parse(space) };
        var library = new Library();
        Assert.True(SyncItems.ApplySpace(local, local.Id, live));
        Assert.True(SyncItems.ApplyPins(local, local.Id, live, merged));
        Assert.True(SyncItems.ApplySharedPins(library, live, merged));
        Assert.True(SyncItems.ApplyBookmarks(library, live, merged));
        Assert.Equal(Guid.Parse(folder), Assert.Single(local.Tabs).GroupId);
        var sharedPin = Assert.Single(library.SharedPins);
        Assert.Equal("Shared", sharedPin.Title);
        Assert.Equal("S", sharedPin.Letter);
        Assert.Equal("https://bookmark.test", Assert.Single(library.Bookmarks).Url);

        // A pre-upgrade Windows checkpoint may have used the original spelling here.
        library.SyncBookmarkIds = new() { ["s:https://bookmark.test\n\n0"] = Guid.Parse(bookmark) };
        var current = SyncItems.ProfileItems([local], "Default", library, live);
        foreach (var (key, value) in swift) Assert.Equal(value, current[key]);
        device.Publish(read, merged, Now + 1);
        var windowsFile = Path.Combine(directory, device.Device + ".json");
        var written = File.ReadAllBytes(windowsFile);
        var snapshot = Assert.IsType<SyncFile>(SyncMerge.Decode(written, scope));
        Assert.Equal(Environment.MachineName, snapshot.Name);
        Assert.True(SyncMerge.Same(source, snapshot.Items));
        var next = Publish(device, scope, current, Now + 2);
        Assert.True(SyncMerge.Same(source, next));
        Assert.Equal(written, File.ReadAllBytes(windowsFile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingTheLocalTabKeepsItsPublishedPinIdentityAndAllowsClearingItsLetter(bool previousWindowsVersion)
    {
        var pin = new Tab
        {
            Pinned = true, LivePinId = Guid.NewGuid(), PinHome = "https://pin.test/",
            Url = "https://current.test/live-page", PinTitle = "Pin at home", PinLetter = "P"
        };
        var workspace = new Workspace { Tabs = [pin], ActiveId = pin.Id };
        var browser = new Browser(new WindowSession { SpaceId = workspace.Id, Spaces = [workspace] }, new Preferences());
        var library = new Library();
        var owner = workspace.Id.ToString("D").ToUpperInvariant();
        var oldId = pin.Id.ToString("D").ToUpperInvariant();
        var stableId = pin.LivePinId.Value.ToString("D").ToUpperInvariant();
        var baseline = SyncItems.ProfileItems([workspace], "Default", library, new Dictionary<string, string>());
        if (previousWindowsVersion)
        {
            baseline = baseline.ToDictionary(pair => pair.Key.Replace(stableId, oldId, StringComparison.Ordinal),
                pair => pair.Value.Replace(stableId, oldId, StringComparison.Ordinal));
            baseline = SyncItems.ProfileItems([workspace], "Default", library, baseline);
        }
        var pinKey = $"pin:{owner}:{(previousWindowsVersion ? oldId : stableId)}";
        Assert.Contains(pinKey, baseline.Keys);
        var replacement = Assert.IsType<Tab>(browser.ControlClickPin(pin));
        Assert.NotEqual(pin.Id, replacement.Id);
        Assert.False(pin.Pinned);
        Assert.Equal("https://current.test/live-page", pin.Url);
        var restored = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(workspace))!;
        var unchanged = SyncItems.ProfileItems([restored], "Default", library, baseline);
        Assert.Equal(baseline.OrderBy(pair => pair.Key), unchanged.OrderBy(pair => pair.Key));

        var restoredPin = Assert.Single(restored.Tabs, tab => tab.Pinned);
        restoredPin.PinLetter = null;
        var edited = SyncItems.ProfileItems([restored], "Default", library, baseline);
        Assert.Contains("\"letter\":\"\"", edited[pinKey], StringComparison.Ordinal);
        var before = Pass(baseline, null, "mac", Now);
        var after = Pass(edited, before, "windows", Now + 1);
        Assert.Equal(pinKey, Assert.Single(after, pair => pair.Value.Author == "windows").Key);
    }

    [Fact]
    public void AnAgreedPinCanReturnWhileItsUnpinnedPageIsStillOpen()
    {
        var tab = new Tab { Pinned = true, PinHome = "https://pin.test/", Url = "https://current.test/" };
        var space = new Workspace { Tabs = [tab], ActiveId = tab.Id };
        var library = new Library();
        var original = SyncItems.ProfileItems([space], "Default", library, new Dictionary<string, string>());
        var restored = Pass(original, null, "mac", Now);
        tab.SetPin(false);

        Assert.True(SyncItems.ApplyPins(space, space.Id, original, restored));
        var returned = Assert.Single(space.Tabs, candidate => candidate.Pinned);
        Assert.NotEqual(tab.Id, returned.Id);
        Assert.Equal(tab.Id, returned.LivePinId);
        Assert.Equal("https://current.test/", tab.Url);
        Assert.Equal(tab.Id, space.ActiveId);
        Assert.Equal(original.OrderBy(pair => pair.Key),
            SyncItems.ProfileItems([space], "Default", library, original).OrderBy(pair => pair.Key));
    }

    [Fact]
    public void ReleaseSharedPinEditsKeepTheExistingWindowsPageAndItsPinIdentity()
    {
        var id = Guid.Parse("A18E1B80-2F98-4C48-9366-BAC481FEEAA4");
        var key = "pin:shared:" + id.ToString("D").ToUpperInvariant();
        var tab = new Tab { SharedPinUrl = "https://shared.test/", Url = "https://current.test/" };
        var space = new Workspace { Tabs = [tab], ActiveId = tab.Id };
        var library = new Library
        {
            SharedPins = [new("Shared", tab.SharedPinUrl)],
            SyncSharedPinIds = new() { [tab.SharedPinUrl] = id }
        };
        var live = new Dictionary<string, string>
        {
            [key] = """{"home":"https://shared.test/renamed","letter":"S","name":"Shared"}"""
        };
        var incoming = Pass(live, null, "mac", Now);
        var priorShared = library.SyncSharedPinIds;
        Assert.True(SyncItems.ApplySharedPins(library, live, incoming));
        Assert.Equal("https://shared.test/renamed", Assert.Single(library.SharedPins).Url);
        Assert.True(SyncItems.ApplyPins(space, space.Id, live, incoming, priorShared));
        Assert.Equal("S", tab.PinLetter);
        Assert.Equal("https://shared.test/renamed", tab.SharedPinUrl);
        Assert.Equal("https://current.test/", tab.Url);
        Assert.Equal(live[key], SyncItems.ProfileItems([space], "Default", library, live)[key]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReleaseSpacesUseTheSharedStoreChoiceOnlyWhenFirstCreated(bool share)
    {
        var local = new Workspace { SeparateSignIns = share };
        var key = "space:" + local.Id.ToString("D").ToUpperInvariant();
        var live = new Dictionary<string, string>
        {
            [key] = $$"""{"colour":0,"name":"Research","sharesSignIns":{{(share ? "true" : "false")}}}"""
        };
        var created = new Workspace { Id = local.Id };
        Assert.True(SyncItems.ApplySpace(local, local.Id, live));
        Assert.True(SyncItems.ApplySpace(created, created.Id, live, newlyAdded: true));
        Assert.Equal(share, local.SeparateSignIns);
        Assert.Equal(!share, created.SeparateSignIns);
        var library = new Library();
        Assert.Equal(live[key], SyncItems.ProfileItems([local], "Default", library, live)[key]);
        using var first = JsonDocument.Parse(SyncItems.ProfileItems([local], "Default", library, new Dictionary<string, string>())[key]);
        Assert.Equal(!share, first.RootElement.GetProperty("sharesSignIns").GetBoolean());
    }

    [Fact]
    public void PinsFoldersAndSpaceAppearanceTravelWhileLocalSessionDataStays()
    {
        var outer = new TabGroup { PinFolder = true, Name = "Folder" };
        var feed = new TabGroup { PinFolder = true, Name = "Feed", ParentId = outer.Id, FeedUrl = "https://feed.test/rss" };
        var pin = new Tab
        {
            Pinned = true, Url = "https://visited.test/private", PinHome = "https://pin.test/", Name = "Pinned",
            PinTitle = "Original title", PinnedAsRow = true, GroupId = outer.Id
        };
        var workspace = new Workspace
        {
            Name = "Research", Color = SpacePalette.Colour(2), Strength = SpaceStrength.Bold,
            Gradient = SpaceGradient.From(["#4285F5", "#33A873"]), LandHere = ["https://route.test/"],
            Tabs = [pin, new() { Url = "https://normal.test/" },
                new() { Pinned = true, Private = true, Url = "https://private.test/" },
                new() { Pinned = true, PinHome = "https://user:password@credentials.test/" }],
            Groups = [outer, feed, new() { Name = "A local tab group" }]
        };
        var source = new Library();
        var current = SyncItems.ProfileItems([workspace], "Default", source, new Dictionary<string, string>());
        var text = string.Join(" ", current.Values);
        foreach (var excluded in new[] { "visited.test", "route.test", "normal.test", "private.test", "credentials.test", "A local tab group" })
            Assert.DoesNotContain(excluded, text, StringComparison.Ordinal);
        var targetPin = new Tab { Id = pin.Id, Pinned = true, Url = "https://same-device.test/", PinTitle = "Local title" };
        var regular = new Tab { Url = "https://local.test/" };
        var targetFolder = new TabGroup { Id = outer.Id, PinFolder = true, Collapsed = true };
        var target = new Workspace { Id = workspace.Id, Tabs = [targetPin, regular], Groups = [targetFolder],
            Splits = [[targetPin.Id, regular.Id]], ActiveId = regular.Id };
        var merged = Pass(current, null, "source", Now);
        Assert.True(SyncItems.ApplySpace(target, target.Id, current));
        Assert.True(SyncItems.ApplyPins(target, target.Id, current, merged));
        Assert.Equal(workspace.Name, target.Name);
        Assert.Equal(SpaceStrength.Bold, target.Strength);
        Assert.Equal(workspace.Gradient!.Colours, target.Gradient!.Colours);
        Assert.Equal("https://same-device.test/", targetPin.Url);
        Assert.Equal("Local title", targetPin.PinTitle);
        Assert.Equal(outer.Id, targetPin.GroupId);
        Assert.True(targetFolder.Collapsed);
        Assert.Equal(outer.Id, target.Groups.Single(group => group.Id == feed.Id).ParentId);
        Assert.Equal(regular.Id, target.ActiveId);
        Assert.Equal(2, Assert.Single(target.Splits).Count);
        pin.SetPin(false);
        var edited = Pass(SyncItems.ProfileItems([workspace], "Default", source, current), merged, "source", Now + 1);
        SyncItems.ApplyPins(target, target.Id, SyncMerge.Live(edited), edited);
        Assert.False(targetPin.IsPin);
        Assert.Contains(targetPin, target.Tabs);
        Assert.Equal(2, Assert.Single(target.Splits).Count);
    }

    [Fact]
    public void BookmarkOrphansAndCyclesKeepTheirPagesAndHistoryDoesNotTravel()
    {
        var library = new Library();
        library.Bookmarks = [new Bookmark("Page", "https://bookmark.test/", "Parent" + " / " + "Child")];
        library.History.Add(new Visit("Private history", "https://history.test/", DateTimeOffset.UtcNow));
        var items = SyncItems.ProfileItems([], "Default", library, new Dictionary<string, string>());
        var bookmark = Assert.Single(items, pair => pair.Value.Contains("bookmark.test", StringComparison.Ordinal));
        var folders = items.Where(pair => pair.Key.StartsWith("bm:", StringComparison.Ordinal) && pair.Key != bookmark.Key).ToArray();
        Assert.Equal(2, folders.Length);
        items["kids:root"] = "[]";
        items["kids:" + folders[0].Key[3..]] = SyncMerge.Text(new[] { folders[1].Key[3..] });
        items["kids:" + folders[1].Key[3..]] = SyncMerge.Text(new[] { folders[0].Key[3..], bookmark.Key[3..] });
        var target = new Library();
        var merged = Pass(items, null, "first", Now);
        Assert.True(SyncItems.ApplyBookmarks(target, items, merged));
        Assert.Equal("https://bookmark.test/", Assert.Single(target.Bookmarks).Url);
        Assert.Equal(2, target.BookmarkFolders.Count);
        Assert.Empty(target.History);
        Assert.False(SyncItems.ApplyBookmarks(target, items, merged));
    }

    [Fact]
    public void JoiningAPeerKeepsOmittedFoldersEvenWhenTheChildSortsFirst()
    {
        const string page = "00000000-0000-0000-0000-000000000001";
        const string parent = "00000000-0000-0000-0000-000000000003";
        const string folder = "00000000-0000-0000-0000-000000000002";
        var items = new Dictionary<string, string>
        {
            ["bm:" + parent] = SyncMerge.Text(new { title = "Parent" }),
            ["bm:" + folder] = SyncMerge.Text(new { title = "Child" }),
            ["bm:" + page] = SyncMerge.Text(new { title = "Page", url = "https://bookmark.test/" }),
            ["kids:root"] = "[]",
            ["kids:" + parent] = SyncMerge.Text(new[] { folder }),
            ["kids:" + folder] = SyncMerge.Text(new[] { page })
        };
        var target = new Library();
        var merged = Pass(items, null, "first", Now);
        Assert.True(SyncItems.ApplyBookmarks(target, items, merged));
        Assert.Equal("Parent / Child", Assert.Single(target.Bookmarks).Folder);
        Assert.False(SyncItems.ApplyBookmarks(target, items, merged));
    }

    [Fact]
    public void EditingANativeBookmarkAndRenamingItsFolderKeepTheirSharedIds()
    {
        var library = new Library();
        var parent = Assert.IsType<string>(library.AddBookmarkFolder("Parent"));
        var bookmark = Assert.IsType<Bookmark>(library.AddBookmark("Old", "https://old.test/", parent));
        var before = SyncItems.ProfileItems([], "Default", library, new Dictionary<string, string>());
        var bookmarkKey = Assert.Single(before, pair => pair.Value.Contains("old.test", StringComparison.Ordinal)).Key;
        var folderKey = Assert.Single(before, pair => pair.Value.Contains("Parent", StringComparison.Ordinal)).Key;
        Assert.True(library.EditBookmark(bookmark, "New", "https://new.test/", parent));
        Assert.True(library.RenameBookmarkFolder(parent, "Renamed"));
        var after = SyncItems.ProfileItems([], "Default", library, before);
        Assert.Contains("new.test", after[bookmarkKey], StringComparison.Ordinal);
        Assert.Contains("Renamed", after[folderKey], StringComparison.Ordinal);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
    }

    [Fact]
    public void TwoDevicesUseRealFilesAndOnlyRemoveTheirOwnSnapshots()
    {
        using var sandbox = new Sandbox();
        var first = sandbox.Device("first");
        var second = sandbox.Device("second");
        var left = Publish(first, SyncFolder.AppScope, new() { ["set:look"] = "\"dark\"" }, Now);
        var right = Publish(second, SyncFolder.AppScope, new() { ["set:look"] = "\"light\"", ["set:spaces"] = "true" }, Now + 1);
        Assert.Equal(left["set:look"], right["set:look"]);
        var merged = Publish(first, SyncFolder.AppScope, SyncMerge.Live(left), Now + 2);
        Assert.Equal("true", merged["set:spaces"].Value);
        var folder = Path.Combine(sandbox.Share, SyncFolder.Inside, SyncFolder.AppScope);
        var ownPath = Path.Combine(folder, first.Device + ".json");
        var ownBytes = File.ReadAllBytes(ownPath);
        Publish(first, SyncFolder.AppScope, SyncMerge.Live(merged), Now + 10);
        Assert.Equal(ownBytes, File.ReadAllBytes(ownPath));
        Assert.Empty(first.Read(SyncFolder.ProfileScope(Guid.NewGuid())).Peers);
        first.Leave();
        Assert.False(File.Exists(ownPath));
        Assert.True(File.Exists(Path.Combine(folder, second.Device + ".json")));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public void TamperedAndUnavailableFoldersNeverOverwriteAnExistingSnapshot()
    {
        using var sandbox = new Sandbox();
        var device = sandbox.Device("device");
        Publish(device, SyncFolder.AppScope, new() { ["set:spaces"] = "true" }, Now);
        var reading = device.Read(SyncFolder.AppScope);
        var path = Path.Combine(sandbox.Share, SyncFolder.Inside, SyncFolder.AppScope, device.Device + ".json");
        File.WriteAllText(path, "changed");
        Assert.Throws<IOException>(() => device.Read(SyncFolder.AppScope));
        Assert.Throws<IOException>(() => device.Publish(reading, new() { ["set:spaces"] = new("false", Now + 1, device.Device) }, Now + 1));
        Assert.Throws<IOException>(device.Leave);
        Assert.Equal("changed", File.ReadAllText(path));
        Directory.Move(sandbox.Share, sandbox.Share + "-offline");
        Assert.Throws<IOException>(() => device.Read(SyncFolder.AppScope));
        Assert.False(Directory.Exists(sandbox.Share));
    }

    [Fact]
    public void CopiedEnrollmentHasNoAuthorityInAnotherDataDirectory()
    {
        using var sandbox = new Sandbox();
        var first = sandbox.Data("first");
        var copied = sandbox.Data("copy");
        var enrollment = SyncFolder.Join(sandbox.Share, first);
        Assert.True(SyncFolder.IsLocalEnrollment(enrollment, first));
        Assert.False(SyncFolder.IsLocalEnrollment(enrollment, copied));
        Assert.Throws<IOException>(() => SyncFolder.Join(sandbox.Share, Path.Combine(sandbox.Share, SyncFolder.Inside)));
    }

    [Fact]
    public void AnInterruptedPublishRetainsTheLocalCheckpointAndRetriesWithoutAFalseEdit()
    {
        using var sandbox = new Sandbox();
        var device = sandbox.Device("device");
        var original = Publish(device, SyncFolder.AppScope, new() { ["set:spaces"] = "false" }, Now);
        var reading = device.Read(SyncFolder.AppScope);
        var next = Pass(new() { ["set:spaces"] = "true" }, original, device.Device, Now + 1);
        Directory.Move(sandbox.Share, sandbox.Share + "-offline");
        Assert.Throws<IOException>(() => device.Publish(reading, next, Now + 1));
        Directory.Move(sandbox.Share + "-offline", sandbox.Share);
        var interrupted = device.Read(SyncFolder.AppScope);
        Assert.True(SyncMerge.Same(next, interrupted.State!.Items));
        Assert.True(SyncMerge.Same(original, interrupted.Own!.Items));
        var retried = Publish(device, SyncFolder.AppScope, new() { ["set:spaces"] = "true" }, Now + 100);
        Assert.True(SyncMerge.Same(next, retried));
        Assert.True(SyncMerge.Same(next, device.Read(SyncFolder.AppScope).Own!.Items));
    }

    private static Dictionary<string, SyncEntry> Pass(Dictionary<string, string> here, Dictionary<string, SyncEntry>? baseline,
        string name, double now, params Dictionary<string, SyncEntry>[] peers) =>
        SyncMerge.Pass(here, baseline, peers, name, now, (_, _) => true);

    private static Dictionary<string, SyncEntry> Publish(SyncFolder device, string scope, Dictionary<string, string> here, double now)
    {
        var reading = device.Read(scope);
        var merged = SyncMerge.Pass(here, reading.State?.Items, reading.Peers.Select(peer => peer.Items),
            device.Device, now, SyncItems.Understood);
        device.Publish(reading, merged, now);
        return merged;
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "search-folder-sync-" + Guid.NewGuid().ToString("N"));
        public string Share { get; }
        public Sandbox()
        {
            Share = Path.Combine(root, "share");
            Directory.CreateDirectory(Share);
        }

        public SyncFolder Device(string label)
        {
            var data = Data(label);
            return new SyncFolder(data, SyncFolder.Join(Share, data));
        }

        public string Data(string label) => Path.Combine(root, label);

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
