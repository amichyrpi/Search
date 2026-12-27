namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseFolderSync(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Folder sync uses an isolated app and a loopback origin.");
        var root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(app.DataPath))!,
            "folder-sync-smoke-" + Guid.NewGuid().ToString("N"));
        var shared = Path.Combine(root, "shared");
        var remoteData = Path.Combine(root, "peer");
        var sync = app.FolderSync;
        var library = app.Library("Default");
        var beforeLook = app.Prefs.Look;
        var beforeEngine = app.Prefs.Engine;
        var beforeCustom = app.Prefs.SavedCustomEngine;
        var beforeBookmarks = library.Bookmarks.ToList();
        var beforeFolders = library.BookmarkFolders.ToList();
        var beforeIdentities = library.SyncBookmarkIds;
        var beforeSpace = library.SyncHomeSpace;
        var beforeSharedPins = library.SyncSharedPinIds;
        var beforeLocalSpaces = library.SyncRetainedSpaces;
        Directory.CreateDirectory(shared);
        try
        {
            Check(!sync.Enabled && !await sync.SyncNowAsync() && !Directory.EnumerateFileSystemEntries(shared).Any(),
                "Sync starts off and a pass leaves the folder alone.");
            Check(!await sync.EnableAsync(Path.Combine(root, "missing")) && !sync.Enabled,
                "An unavailable selection does not enable sync or create that folder.");
            var peer = new SyncFolder(remoteData, SyncFolder.Join(shared, remoteData));
            var appScope = SyncFolder.AppScope;
            var personalScope = SyncFolder.ProfileScope(SyncFolder.Personal);
            var remoteLook = beforeLook == Look.Dark ? Look.Light : Look.Dark;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            peer.Publish(peer.Read(appScope), new Dictionary<string, SyncEntry>
            {
                ["set:look"] = new(SyncMerge.Text(remoteLook.ToString().ToLowerInvariant()), now, peer.Device),
                ["set:search.engine"] = new("\"bing\"", now, peer.Device),
                ["set:search.custom"] = new("\"https://fixture.test/find?q=%s\"", now, peer.Device),
                ["set:search.customSuggest"] = new("\"https://suggest.fixture.test/?q=%s\"", now, peer.Device)
            }, now, token);
            var bookmark = Guid.NewGuid().ToString("D").ToUpperInvariant();
            var remoteAddress = origin + "/folder-sync-bookmark";
            peer.Publish(peer.Read(personalScope), new Dictionary<string, SyncEntry>
            {
                ["bm:" + bookmark] = new(SyncMerge.Text(new { title = "Folder sync bookmark", url = remoteAddress }), now, peer.Device),
                ["kids:root"] = new(SyncMerge.Text(new[] { bookmark }), now, peer.Device)
            }, now, token);
            Check(await sync.EnableAsync(shared) && sync.Enabled && sync.LastSynced != null && sync.Problem == null,
                "Selecting a folder immediately completes a real pass and reports its status.");
            Check(app.Prefs.Look == remoteLook, $"Expected peer appearance {remoteLook}, found {app.Prefs.Look}.");
            Check(app.Prefs.Engine.Name == "Bing" && app.Prefs.CustomEngine().Template == "https://fixture.test/find?q=%s" &&
                app.Prefs.CustomEngine().Suggestions == "https://suggest.fixture.test/?q=%s",
                "Choose the incoming search engine and keep its separate custom settings available.");
            Check(library.Bookmarks.Any(site => site.Url == remoteAddress), "Add the remote bookmark on join.");
            Check(beforeBookmarks.All(site => library.Bookmarks.Contains(site)),
                "Joining a peer keeps all previous bookmarks. Missing: " +
                string.Join(", ", beforeBookmarks.Except(library.Bookmarks)));
            Check(sync.Others.Count == 1, "The Settings status reports the peer after reading both of its scopes.");
            var scope = Path.Combine(shared, SyncFolder.Inside, appScope);
            var file = Directory.GetFiles(scope, "*.json").Single(path => !path.EndsWith(peer.Device + ".json", StringComparison.OrdinalIgnoreCase));
            var stable = File.ReadAllBytes(file);
            Check(await sync.SyncNowAsync() && stable.SequenceEqual(File.ReadAllBytes(file)),
                "A pass with no changes keeps the existing serialized snapshot.");

            var snapshot = peer.Read(personalScope);
            var deleted = new Dictionary<string, SyncEntry>(snapshot.Own!.Items)
            {
                ["bm:" + bookmark] = new(null, now + 5, peer.Device)
            };
            peer.Publish(snapshot, deleted, now + 5, token);
            Check(await sync.SyncNowAsync() && library.Bookmarks.All(site => site.Url != remoteAddress),
                "A serialized peer tombstone is applied to the live Windows library.");
            Check(await sync.DisableAsync() && !sync.Enabled && !File.Exists(file) &&
                File.Exists(Path.Combine(scope, peer.Device + ".json")) && app.Prefs.Look == remoteLook,
                "Turning sync off removes this app's copy, keeps the peer's copy, and keeps the local setting.");
            await ExerciseDormantFolderSync(app, root, origin, token);
        }
        finally
        {
            if (sync.Enabled) await sync.DisableAsync();
            app.Prefs.Look = beforeLook;
            app.Prefs.Engine = beforeEngine;
            app.Prefs.SavedCustomEngine = beforeCustom;
            library.Bookmarks = beforeBookmarks;
            library.BookmarkFolders = beforeFolders;
            library.SyncBookmarkIds = beforeIdentities;
            library.SyncHomeSpace = beforeSpace;
            library.SyncSharedPinIds = beforeSharedPins;
            library.SyncRetainedSpaces = beforeLocalSpaces;
            app.PreferencesChanged();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ExerciseDormantFolderSync(App app, string root, string origin, CancellationToken token)
    {
        var sync = app.FolderSync;
        var shared = Directory.CreateDirectory(Path.Combine(root, "pairing")).FullName;
        var id = Guid.NewGuid();
        var profile = "Profile-" + id.ToString("N");
        var scope = SyncFolder.ProfileScope(id);
        var personal = app.Library("Default");
        var settings = (app.Prefs.UsesSpaces, app.Prefs.ProfilesInOneWindow, app.Prefs.SaveHistory);
        app.Prefs.UsesSpaces = true;
        app.Prefs.ProfilesInOneWindow = app.Prefs.SaveHistory = false;
        var home = new Workspace { Id = id, Profile = profile, Name = "Work", IsProfileHome = true };
        var away = new Workspace { Profile = profile, Name = "Separate", SeparateSignIns = true };
        var loose = new Tab { Name = "Unsaved local draft" };
        away.Tabs.Add(loose);
        away.ActiveId = loose.Id;
        var work = app.OpenWindow(new WindowSession { Spaces = [home, away], SpaceId = away.Id });
        var disk = new Store(app.DataPath);
        try
        {
            await Idle(work, token);
            work.CloseRequested();
            app.SaveProfileLayouts();
            app.LoadProfileLayouts([]);
            Check(app.NextRegularWindow(profile) == null && await sync.EnableAsync(shared) && sync.Others.Count == 0,
                "The first device publishes while the work profile has no windows.");
            var remote = Path.Combine(root, "late-peer");
            var peer = new SyncFolder(remote, SyncFolder.Join(shared, remote));
            var snapshot = peer.Read(scope);
            var first = snapshot.Peers.Single();
            var awayId = Key(away.Id);
            var added = Guid.NewGuid();
            var pin = Guid.NewGuid();
            var folder = Guid.NewGuid();
            var address = origin + "/work-pin";
            var bookmark = origin + "/work-bookmark";
            Check(first.Device != peer.Device && first.Items.ContainsKey("space:" + awayId) &&
                first.Items.Values.All(item => item.Value?.Contains(loose.Name!) != true),
                "A later device reads the unopened profile's layout without the closed document.");
            var stamp = first.Written + 5;
            var items = new Dictionary<string, SyncEntry>(first.Items)
            {
                ["space:" + awayId] = Value(new { name = "Renamed", colour = 2, sharesSignIns = true }),
                ["space:" + Key(added)] = Value(new { name = "Incoming", colour = 3, sharesSignIns = false }),
                ["order:spaces"] = Value(new[] { Key(added), awayId, Key(home.Id) }),
                ["pin:" + awayId + ":" + Key(pin)] = Value(new { home = address, name = "Reference", letter = "R" }),
                ["pinfolder:" + awayId + ":" + Key(folder)] = Value(new { name = "Reading" }),
                ["infolder:" + Key(pin)] = Value(Key(folder)),
                ["bm:" + Key(Guid.NewGuid())] = Value(new { title = "Work only", url = bookmark })
            };
            peer.Publish(snapshot, items, stamp, token);
            // No manual pass. This must arrive through the live folder watcher before the 30s poll.
            await Until(() => sync.Others.Count == 1 && app.Library(profile).Bookmarks.Any(site => site.Url == bookmark));
            Check(sync.Problem == null && app.NextRegularWindow(profile) == null &&
                personal.Bookmarks.All(site => site.Url != bookmark) && !app.LinkSpaces().Any(space => space.Profile == profile),
                "Peer discovery and bookmark updates neither open a window nor leak into Personal or routing.");
            app.SaveProfileLayouts();
            app.LoadProfileLayouts([]);
            var saved = disk.Read<List<StoredProfile>>("profiles", () => []).Single(layout => layout.Profile == profile);
            Check(saved.Selected == away.Id && saved.Spaces.Select(space => space.Name).SequenceEqual(["Incoming", "Renamed", "Work"]) &&
                saved.Spaces[0].SeparateSignIns && saved.Spaces[1].SeparateSignIns,
                "Reordered and renamed dormant spaces persist, preserving the selected space and existing sign-in choice.");
            Check(await sync.SyncNowAsync() && peer.Read(scope).Peers.Single().Items["pin:" + awayId + ":" + Key(pin)].Value != null,
                "A second pass cannot interpret a closed profile's empty tab list as deletion of its pins.");
            app.ActivateProfile(profile);
            work = app.NextRegularWindow(profile) ?? throw new InvalidOperationException("The dormant profile did not open.");
            await Idle(work, token);
            var selected = work.ActiveProfileSpace;
            Check(selected.Id == away.Id && selected.Name == "Renamed" && selected.SeparateSignIns &&
                selected.Tabs.Any(tab => tab.Pinned && tab.PinHome == address && tab.GroupId == folder) &&
                selected.Groups.Any(group => group.Id == folder && group.Name == "Reading") &&
                work.SpaceRows.SelectMany(space => space.Tabs).All(tab => tab.Id != loose.Id),
                "Opening the profile restores the peer's pin and folder without reviving closed documents.");
            selected.Name = "Edited here";
            Check(await sync.SyncNowAsync() && peer.Read(scope).Peers.Single().Items["space:" + awayId].Value!.Contains("Edited here"),
                "A local edit after opening makes the return trip to the paired device.");

            SyncEntry Value<T>(T value) => new(SyncMerge.Text(value), stamp, peer.Device);
            static string Key(Guid value) => value.ToString("D").ToUpperInvariant();
            async Task Until(Func<bool> ready)
            {
                var start = Environment.TickCount64;
                while (!ready() && Environment.TickCount64 - start < 12000) await Task.Delay(50, token);
                Check(ready(), "Live folder updates did not arrive. " + sync.Summary);
            }
        }
        finally
        {
            if (sync.Enabled) await sync.DisableAsync();
            if (!work.IsClosed) work.CloseRequested();
            (app.Prefs.UsesSpaces, app.Prefs.ProfilesInOneWindow, app.Prefs.SaveHistory) = settings;
        }
    }
}
