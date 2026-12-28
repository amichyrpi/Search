using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseProfileRemoval(App app, string origin, CancellationToken token)
    {
        var data = new DirectoryInfo(app.DataPath);
        var webData = Path.Combine(data.FullName, "WebView2");
        Check(app.IsTest && new Uri(origin).IsLoopback &&
            app.Runtime.UserDataFolder.Equals(webData, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")),
            "Profile deletion requires an explicit disposable WebView2 test environment and a loopback server.");
        for (var folder = new DirectoryInfo(webData); folder != null; folder = folder.Parent)
            Check(!folder.Exists || !folder.Attributes.HasFlag(FileAttributes.ReparsePoint),
                "The profile deletion fixture cannot use a redirected folder.");

        var checkProcessExit = app.Windows.Count == 0;
        var exited = new TaskCompletionSource<CoreWebView2BrowserProcessExitKind>(TaskCreationOptions.RunContinuationsAsynchronously);
        void RecordExit(object? sender, CoreWebView2BrowserProcessExitedEventArgs args) => exited.TrySetResult(args.BrowserProcessExitKind);
        if (checkProcessExit) app.Runtime.BrowserProcessExited += RecordExit;

        var prefs = app.Prefs;
        var saved = (prefs.Welcomed, prefs.UsesSpaces, prefs.ProfilesInOneWindow,
            prefs.RestoreSession, prefs.SaveHistory, prefs.OneWindowProfileOrder, prefs.SpaceRoutes, prefs.LinkChoices,
            prefs.SpaceForOtherLinks, app.TestSessionSignIns);
        prefs.Welcomed = prefs.UsesSpaces = prefs.RestoreSession = prefs.SaveHistory = true;
        prefs.ProfilesInOneWindow = app.TestSessionSignIns = false;
        var target = "Profile-" + Guid.NewGuid().ToString("N");
        var other = "Profile-" + Guid.NewGuid().ToString("N");
        var personal = Space("Default", "personal");
        var selected = Space(target, "selected");
        var separate = Space(target, "separate");
        separate.SeparateSignIns = true;
        var mixedTarget = Space(target, "mixed-selected");
        var mixedOther = Space(other, "mixed-kept");
        var retained = Space(other, "kept");
        var separateStore = separate.SignInStore(target);
        var windows = new List<BrowserWindow>();
        var archive = new SessionCookieArchive(data.FullName);
        var files = new Store(data.FullName);
        const string TargetLabel = "Delete this fixture";
        var targetLibrary = app.Library(target);
        var otherLibrary = app.Library(other);
        string ArchivePath(string profile) => Path.Combine(data.FullName, "SessionCookies", profile + ".cookies");
        string LibraryPath(string profile) => Path.Combine(data.FullName, "library-" + profile + ".json");
        Guid? closedEntry = null;
        try
        {
            var personalWindow = Open(personal);
            var otherWindow = Open(retained);
            var mixedWindow = Open(mixedOther, mixedTarget);
            var targetWindow = Open(selected, separate);
            var personalPage = await Seed(personalWindow, personal, "personal");
            var otherPage = await Seed(otherWindow, retained, "kept");
            var mixedPage = await Seed(mixedWindow, mixedOther, "kept");
            await mixedPage.Execute("window.profileRemovalDocument = 'mixed-kept'").WaitAsync(token);
            mixedWindow.ChangeSpace(mixedTarget);
            await Seed(mixedWindow, mixedTarget, "mixed-selected");
            var primaryPage = await Seed(targetWindow, selected, "selected");
            var primaryPath = NativePath(primaryPage);
            await archive.Save(primaryPage.Core!, token);
            targetWindow.ChangeSpace(separate);
            var separatePage = await Seed(targetWindow, separate, "separate");
            var separatePath = NativePath(separatePage);
            var otherPath = NativePath(otherPage);
            await archive.Save(separatePage.Core!, token);
            await archive.Save(otherPage.Core!, token);
            Check(File.Exists(ArchivePath(target)) && File.Exists(ArchivePath(separateStore)) &&
                File.Exists(ArchivePath(other)), "The selected primary and separate stores and the retained store have real session archives.");
            var otherArchive = await File.ReadAllBytesAsync(ArchivePath(other), token);

            targetLibrary.ProfileLabel = TargetLabel;
            otherLibrary.ProfileLabel = "Keep this fixture";
            targetLibrary.ArchiveTab(primaryPage.Tab, DateTimeOffset.UtcNow);
            otherLibrary.ArchiveTab(otherPage.Tab, DateTimeOffset.UtcNow);
            files.Write("library-" + target, targetLibrary);
            files.Write("library-" + target, targetLibrary);
            files.Write("library-" + other, otherLibrary);
            var abandoned = LibraryPath(target) + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(abandoned, "{", token);
            File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddHours(-1));
            Check(File.Exists(LibraryPath(target) + ".bak"), "The selected profile has a library recovery copy.");
            prefs.OneWindowProfileOrder = [.. saved.OneWindowProfileOrder, target, other];
            prefs.SpaceRoutes = [.. saved.SpaceRoutes, new("delete.example", separate.Id), new("keep.example", retained.Id)];
            prefs.LinkChoices = [.. saved.LinkChoices, new("delete.example", selected.Id), new("keep.example", retained.Id)];
            prefs.SpaceForOtherLinks = selected.Id;
            app.RecentlyClosedWindows.Remember(new WindowSession
            {
                Spaces = [selected], SpaceId = selected.Id,
                MergedWindows = [new WindowSession { Spaces = [retained], SpaceId = retained.Id }]
            }, target);
            var remembered = app.RecentlyClosedWindows.Entries[0].Id;
            closedEntry = remembered;

            await app.RemoveProfileAsync(personalWindow, "Default", "Personal", retry: false).WaitAsync(token);
            Check(!personalWindow.IsClosed && !personalPage.IsDisposed && app.PendingProfileRemovals.Count == 0,
                "The deletion entry point refuses Personal.");

            using (File.Open(ArchivePath(separateStore), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { await app.RemoveProfileAsync(targetWindow, target, TargetLabel, retry: false).WaitAsync(token); }
                catch (IOException) { }
                Check(app.PendingProfileRemovals.Count == 1 && app.PendingProfileRemovals[0].Profile == target &&
                    files.Read<List<ProfileRemoval>>("profile-removals", () => []).Single().Profile == target,
                    "A locked archive leaves a durable retry for the selected profile.");
            }
            await app.RemoveProfileAsync(otherWindow, target, TargetLabel, retry: true).WaitAsync(token);
            Check(app.PendingProfileRemovals.Count == 0 && files.Read<List<ProfileRemoval>>("profile-removals", () => []).Count == 0,
                "Retry finishes the saved deletion.");
            Check(targetWindow.IsClosed && !personalWindow.IsClosed && !otherWindow.IsClosed &&
                !mixedWindow.IsClosed && mixedWindow.SpaceRows.SequenceEqual([mixedOther]) && mixedWindow.GetPage(mixedOther.Active!) == mixedPage,
                "Deletion closes the selected windows and detaches only the selected spaces from an older mixed window.");
            Check(!File.Exists(ArchivePath(target)) && !File.Exists(ArchivePath(separateStore)) &&
                otherArchive.SequenceEqual(await File.ReadAllBytesAsync(ArchivePath(other), token)),
                "Deletion erases both selected archives and preserves the other archive byte for byte.");
            Check(!File.Exists(abandoned) && !File.Exists(LibraryPath(target)) && !File.Exists(LibraryPath(target) + ".bak") &&
                File.Exists(LibraryPath(other)) && app.Library(other).ProfileLabel == "Keep this fixture",
                "Deletion removes the selected library and recovery copy.");
            Check(app.Library(target).ArchivedTabs.Count == 0 &&
                files.Read("library-" + other, () => new Library()).ArchivedTabs.Single().Url == otherPage.Tab.Url,
                "Deleting a profile retires its archive and preserves the other profile's archived tab on disk.");
            var survivingHistory = files.Read("closed-windows", () => new ClosedWindows()).Entries.Single(entry => entry.Id == remembered);
            Check(survivingHistory.Profile == other && survivingHistory.Session.Spaces.Single().Id == retained.Id &&
                !prefs.OneWindowProfileOrder.Contains(target) && prefs.OneWindowProfileOrder.Contains(other) &&
                prefs.SpaceRoutes.All(route => route.Space != separate.Id) && prefs.SpaceRoutes.Any(route => route.Space == retained.Id) &&
                prefs.LinkChoices.All(choice => choice.Space != selected.Id) && prefs.LinkChoices.Any(choice => choice.Space == retained.Id) &&
                prefs.SpaceForOtherLinks == null, "Deletion removes only the selected session and preference references.");
            await AssertPendingNativeDeletion(personalWindow, target);
            await AssertPendingNativeDeletion(personalWindow, separateStore);
            Check(await Marker(personalPage, "personal") && await Marker(otherPage, "kept") &&
                await mixedPage.Execute("window.profileRemovalDocument === 'mixed-kept'").WaitAsync(token) == "true",
                "Personal and the other profile retain their cookies, storage and live pages.");

            // The focused run owns every window. The full suite still owns its shared browser process.
            if (checkProcessExit)
            {
                foreach (var window in windows.Where(window => !window.IsClosed)) window.CloseRequested();
                Check(await exited.Task.WaitAsync(TimeSpan.FromSeconds(20), token) == CoreWebView2BrowserProcessExitKind.Normal,
                    "The disposable WebView2 process shuts down cleanly.");
                Check(!Directory.Exists(primaryPath) && !Directory.Exists(separatePath) && Directory.Exists(otherPath),
                    "WebView2 erases only the selected profile directories after the browser process exits.");
            }
        }
        finally
        {
            if (checkProcessExit) app.Runtime.BrowserProcessExited -= RecordExit;
            foreach (var window in windows.Where(window => !window.IsClosed)) window.CloseRequested();
            if (closedEntry is Guid id) _ = app.RecentlyClosedWindows.Take(id, other) ?? app.RecentlyClosedWindows.Take(id, target);
            archive.Forget(other);
            (prefs.Welcomed, prefs.UsesSpaces, prefs.ProfilesInOneWindow,
                prefs.RestoreSession, prefs.SaveHistory, prefs.OneWindowProfileOrder, prefs.SpaceRoutes, prefs.LinkChoices,
                prefs.SpaceForOtherLinks, app.TestSessionSignIns) = saved;
        }

        Workspace Space(string profile, string path)
        {
            var tab = new Tab { Url = origin + "/profile-removal/" + path };
            return new Workspace { Name = path, Profile = profile, Tabs = [tab], ActiveId = tab.Id };
        }

        BrowserWindow Open(params Workspace[] spaces)
        {
            var window = app.OpenWindow(new WindowSession { Spaces = [.. spaces], SpaceId = spaces[0].Id }, show: false);
            windows.Add(window);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.Show();
            return window;
        }

        async Task<TabPage> Seed(BrowserWindow window, Workspace space, string marker)
        {
            var page = window.GetPage(space.Active!);
            await WaitFor(page, "/profile-removal/" + space.Name, token);
            Check(page.Core!.Profile.ProfileName == space.SignInStore(space.Profile), "The fixture uses the expected WebView2 store.");
            await page.Execute($$"""
                document.cookie = 'profileRemovalSession={{marker}}; Path=/profile-removal/';
                document.cookie = 'profileRemovalPersistent={{marker}}; Path=/profile-removal/; Max-Age=600';
                localStorage.setItem('profileRemovalMarker', '{{marker}}');
                window.profileRemovalDocument = '{{marker}}';
                """).WaitAsync(token);
            Check(await Marker(page, marker), "The fixture seeds real cookies and local storage.");
            return page;
        }

        async Task<bool> Marker(TabPage page, string marker) => await page.Execute($$"""
            document.cookie.includes('profileRemovalSession={{marker}}') &&
            document.cookie.includes('profileRemovalPersistent={{marker}}') &&
            localStorage.getItem('profileRemovalMarker') === '{{marker}}' &&
            window.profileRemovalDocument === '{{marker}}'
            """).WaitAsync(token) == "true";

        string NativePath(TabPage page)
        {
            var path = Path.GetFullPath(page.Core!.Profile.ProfilePath);
            Check(path.StartsWith(webData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(path),
                "The fixture verifies native profiles created inside the disposable data directory.");
            return path;
        }

        async Task AssertPendingNativeDeletion(BrowserWindow host, string profile)
        {
            var options = app.Runtime.CreateCoreWebView2ControllerOptions();
            options.ProfileName = profile;
            try
            {
                var controller = await app.Runtime.CreateCoreWebView2CompositionControllerAsync(new WindowInteropHelper(host).EnsureHandle(), options)
                    .WaitAsync(token);
                controller.Close();
            }
            catch (Exception error) when (error.HResult == unchecked((int)0x8007012F)) { return; }
            Check(false, "WebView2 must reject reopening a store marked for deletion.");
        }
    }
}
