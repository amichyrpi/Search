using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Prevention = Microsoft.Web.WebView2.Core.CoreWebView2TrackingPreventionLevel;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTracking(App app, BrowserWindow window, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback &&
            Path.GetFullPath(app.Runtime.UserDataFolder).Equals(Path.Combine(app.DataPath, "WebView2"), StringComparison.OrdinalIgnoreCase),
            "Cookie checks require the dedicated test environment and loopback server.");
        CheckCookiePolicies();
        var prefs = app.Prefs;
        var saved = prefs.KeepsSignIns;
        Check(Preferences.FreshInstall().KeepsSignIns, "The release starts with the tracker switch off for regular tabs.");
        prefs.KeepsSignIns = true;
        Workspace Sample(string path)
        {
            var tab = new Tab { Url = origin + path };
            return new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab], ActiveId = tab.Id };
        }
        var a = Sample("/profile-a");
        var b = Sample("/profile-b");
        var test = app.OpenWindow(new WindowSession { SpaceId = a.Id, Spaces = [a, b] });
        var archive = new SessionCookieArchive(app.DataPath);
        string SavedProfile(string name) => Path.Combine(app.DataPath, "SessionCookies", name + ".cookies");
        BrowserWindow? privateWindow = null;
        try
        {
            var first = test.GetPage(a.Tabs[0]);
            await WaitFor(first, "/profile-a", token);
            Check(first.Core!.Profile.PreferredTrackingPreventionLevel == Prevention.Balanced, "Regular tabs retain Windows' normal protection.");
            await first.Execute("document.cookie='onlyA=1; Path=/'");
            await ExerciseCookieWriteFailure(app, first, token);
            test.ChangeSpace(b);
            var second = test.GetPage(b.Tabs[0]);
            await WaitFor(second, "/profile-b", token);
            await second.Execute("document.cookie='onlyB=1; Path=/'; localStorage.setItem('test-item', 'kept')");
            Check(await second.Execute("document.cookie === 'onlyB=1'") == "true", "The two test profiles start isolated.");

            privateWindow = app.OpenPrivateWindow(b.Profile, origin + "/profile-private", focus: false);
            var page = privateWindow.GetPage(privateWindow.Active!);
            await WaitFor(page, "/profile-private", token);
            Check(page.Core!.Profile.PreferredTrackingPreventionLevel == Prevention.Strict &&
                await page.Execute("document.cookie === '' && localStorage.getItem('test-item') === null") == "true" &&
                !await privateWindow.ClearProfileCookies(b.Profile), "Private tabs isolate their data, enforce prevention and cannot clear regular profiles.");

            test.ShowSettingsCategory("Privacy");
            await Idle(test, token);
            void Toggle(bool on)
            {
                var control = VisualChildren(test).OfType<CheckBox>().Single(box =>
                    AutomationProperties.GetName(box) == "Stop trackers following you between sites");
                control.IsChecked = on;
                control.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            Toggle(true);
            await Idle(test, token);
            Check(!prefs.KeepsSignIns && first.Core.Profile.PreferredTrackingPreventionLevel == Prevention.Strict &&
                second.Core!.Profile.PreferredTrackingPreventionLevel == Prevention.Strict,
                "The privacy switch updates both open regular profiles.");
            Toggle(false);
            await Idle(test, token);
            Check(prefs.KeepsSignIns && second.Core!.Profile.PreferredTrackingPreventionLevel == Prevention.Balanced &&
                page.Core.Profile.PreferredTrackingPreventionLevel == Prevention.Strict,
                "Returning to Balanced leaves private tabs protected.");
            await archive.Save(first.Core!, token);
            await archive.Save(second.Core!, token);
            await archive.Save(page.Core!, token);
            Check(File.Exists(SavedProfile(a.Profile)) && File.Exists(SavedProfile(b.Profile)) &&
                !File.Exists(SavedProfile(page.Core!.Profile.ProfileName)), "Only regular profiles are archived.");
            Check(!await test.ClearProfileCookies(a.Profile), "A stale prompt cannot clear an unrelated profile.");
            Check(await test.ClearProfileCookies(b.Profile), "The selected profile accepts cookie clearing.");
            Check(File.Exists(SavedProfile(a.Profile)) && !File.Exists(SavedProfile(b.Profile)),
                "Clearing cookies removes the selected profile's session archive.");
            Check(await second.Execute("document.cookie === '' && localStorage.getItem('test-item') === 'kept'") == "true" &&
                await first.Execute("document.cookie === 'onlyA=1'") == "true",
                "Cookie clearing preserves local storage and the other profile's cookies.");
        }
        finally
        {
            prefs.KeepsSignIns = saved;
            archive.Forget(a.Profile);
            archive.Forget(b.Profile);
            if (privateWindow?.IsClosed == false) privateWindow.CloseRequested();
            if (!test.IsClosed) test.CloseRequested();
            app.ClearHistory(a.Profile);
            app.ClearHistory(b.Profile);
            app.PreferencesChanged();
        }

        await ExerciseLastPageCookieSave(app, origin, token);
        await ProbeSessionRestart(app, window, new Uri(origin + "/native-session"), token);
    }

    private static void CheckCookiePolicies()
    {
        var retries = new CookieWriteRetries();
        var now = DateTimeOffset.UtcNow;
        var polls = new CookiePolls();
        Check(polls.Idle && CookiePolls.Interval == TimeSpan.FromSeconds(5), "No polling before activity.");
        Check(polls.Arm("A", now, scroll: true) &&
            !polls.Arm("A", now.AddMilliseconds(10), scroll: true) &&
            !polls.Arm("A", now.AddMilliseconds(990), scroll: true) &&
            polls.Arm("A", now.AddSeconds(1), scroll: true) &&
            polls.Arm("A", now.AddSeconds(-5), scroll: true),
            "Scroll activity arms at most once a second and tolerates a clock moving backwards.");
        polls.Arm("B", now);
        polls.Expire(now.AddSeconds(60), _ => false);
        Check(polls.Contains("a") && !polls.Contains("b"), "An earlier timestamp cannot shorten the polling window.");
        polls.Arm("A", now.AddSeconds(60));
        polls.Arm("A", now.AddSeconds(60.5));
        polls.Expire(now.AddSeconds(120), _ => false);
        Check(polls.Contains("A"), "Non-scroll activity renews the full minute even during a burst.");
        polls.Expire(now.AddSeconds(120.5), _ => false);
        Check(polls.Idle, "Polling stops exactly a minute after the most recent event.");
        polls.Arm("A", now);
        polls.Expire(now.AddMinutes(2), _ => true);
        Check(!polls.Idle, "A pending write retry survives inactivity.");
        polls.Remove("A");
        Check(polls.Idle, "A forgotten store no longer polls.");
        Check(CookieRestoreSessions.RestoreLimit == TimeSpan.FromSeconds(1) &&
            CookieRestoreSessions.CloseLimit == TimeSpan.FromSeconds(3),
            "A page waits at most a second for sign-in replay, and the final read has a three-second budget.");
        Check(SessionCookieArchive.Fresh(TimeSpan.FromDays(14)) &&
            !SessionCookieArchive.Fresh(TimeSpan.FromDays(14).Add(TimeSpan.FromTicks(1))) &&
            SessionCookieArchive.Fresh(TimeSpan.FromSeconds(-60)) &&
            !SessionCookieArchive.Fresh(TimeSpan.FromSeconds(-61)), "Reject stale and future archives at the release boundaries.");
        foreach (var seconds in new[] { 5, 10, 20, 40, 80, 160, 300, 300, 300, 300 })
        {
            retries.Failed("one", now);
            Check(retries.Due("one") == now.AddSeconds(seconds), "Cookie write retries back off up to five minutes.");
        }
        retries.Failed("two", now);
        retries.Succeeded("one");
        Check(retries.Due("one") == null && retries.Due("two") == now.AddSeconds(5) &&
            CookieWriteRetries.Delay(10_000) == TimeSpan.FromMinutes(5) && CookieWriteRetries.Delay(0) == TimeSpan.Zero,
            "Each profile retries independently, without overflow.");
        retries.Failed("one", now);
        Check(retries.Due("one") == now.AddSeconds(5), "A successful write resets the retry interval.");
        static bool Together(string domain, string path, string host, string other) =>
            SessionCookieArchive.Overlaps(new("name", "value", domain, path, false, false, null), host, other);
        Check(Together(".ACCOUNTS.test", "/signin", "accounts.test", "/") &&
            Together("a.b.test", "/app", ".test", "/app/inbox") && Together("a.test", "", "a.test", "/x") &&
            !Together("a.test", "/one", "a.test", "/two") && !Together("a.test", "/app", "a.test", "/application") &&
            !Together("a.test", "/app//", "a.test", "/app/inbox") && !Together(".video.test", "/", "othervideo.test", "/"),
            "A stale session cookie must never accompany a newer cookie in an overlapping host and path scope.");
    }

    private static async Task ExerciseCookieWriteFailure(App app, TabPage page, CancellationToken token)
    {
        var root = Path.Combine(app.DataPath, "write-probe-" + Guid.NewGuid().ToString("N"));
        var archive = new SessionCookieArchive(root);
        var name = page.RuntimeProfile;
        var folder = Path.Combine(root, "SessionCookies");
        var path = Path.Combine(folder, name + ".cookies");
        await archive.Save(page.Core!, token);
        var before = File.ReadAllBytes(path);
        await archive.Save(page.Core!, token);
        Check(before.SequenceEqual(File.ReadAllBytes(path)), "An unchanged cookie jar keeps its encrypted file.");
        await page.Execute("document.cookie='writeProbe=2; Path=/'");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool reported = false;
            try { await archive.Save(page.Core!, token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { reported = true; }
            Check(reported && archive.Retries.Due(name) != null && before.SequenceEqual(File.ReadAllBytes(path)) &&
                Directory.GetFiles(folder).Length == 1, "A locked archive preserves the old value and leaves no partial file.");
        }
        await archive.Save(page.Core!, token);
        Check(archive.Retries.Due(name) == null && !before.SequenceEqual(File.ReadAllBytes(path)),
            "A failed replacement is written again even without another cookie change.");
        var leftover = Path.Combine(folder, $".{name}.cookies.{Guid.NewGuid():N}.writing");
        File.WriteAllBytes(leftover, before);
        archive.ClearLeftovers();
        Check(!File.Exists(leftover) && File.Exists(path), "Startup removes interrupted writes and preserves the archive.");
        archive.Forget(name);
        await page.Execute("document.cookie='writeProbe=; Max-Age=0; Path=/'");
    }

    private static async Task ExerciseLastPageCookieSave(App app, string origin, CancellationToken token)
    {
        var saved = (app.Prefs.KeepWindowOpen, app.Prefs.CloseWindowWithPage, app.Prefs.RestoreSession, app.Prefs.StartupMode);
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var tab = new Tab { Url = origin + "/last-cookie-page" };
        var space = new Workspace { Profile = profile, Tabs = [tab], ActiveId = tab.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] });
        try
        {
            app.Prefs.KeepWindowOpen = true;
            app.Prefs.RestoreSession = true;
            app.Prefs.StartupMode = StartupMode.ContinueLast;
            var page = window.GetPage(tab);
            await WaitFor(page, "/last-cookie-page", token);
            app.TestSessionSignIns = true;
            Check(await page.Execute("document.cookie='finalTabMarker=1; Path=/'; document.cookie.includes('finalTabMarker=1')") == "true",
                "The isolated last page has a new session cookie.");
            var file = Path.Combine(app.DataPath, "SessionCookies", profile + ".cookies");
            Check(!File.Exists(file) && window.RunShortcut(Key.W, ModifierKeys.Control),
                "Ctrl+W closes the last live cookie page before periodic capture has started.");
            await Idle(window, token);
            Check(page.IsDisposed, "The browser tears down the closed tab while finishing the cookie read.");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(file) && timer.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(20, token);
            Check(File.Exists(file), "The last live page archives its sign-in before the controller is disposed.");
        }
        finally
        {
            app.TestSessionSignIns = false;
            app.ForgetSessionSignIn(profile);
            if (!window.IsClosed) window.CloseRequested();
            app.Prefs.KeepWindowOpen = saved.KeepWindowOpen;
            if (saved.CloseWindowWithPage) app.Prefs.CloseWindowWithPage = true;
            app.Prefs.RestoreSession = saved.RestoreSession;
            app.Prefs.StartupMode = saved.StartupMode;
            app.ClearHistory(profile);
            app.PreferencesChanged();
        }
    }

    // Compare the runtime behavior and archive replay across cold WebView2
    // launches, each confined to a disposable environment.
    private static async Task ProbeSessionRestart(App app, BrowserWindow window, Uri address, CancellationToken token)
    {
        Check(app.IsTest && address.IsLoopback && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")),
            "The native session probe must use an isolated WebView2 folder.");
        for (var folder = new DirectoryInfo(app.DataPath); folder != null; folder = folder.Parent)
            Check(!folder.Attributes.HasFlag(FileAttributes.ReparsePoint), "The session probe root must not be redirected.");
        var root = Path.Combine(app.DataPath, "session-probe-" + Guid.NewGuid().ToString("N"));
        var hwnd = new WindowInteropHelper(window).EnsureHandle();

        var archive = new SessionCookieArchive(Path.Combine(root, "Archive"));
        var sessions = new CookieRestoreSessions();
        async Task<string?> Launch(bool seed, bool replay = false, bool rotate = false)
        {
            var session = await CoreWebView2Environment.CreateAsync(userDataFolder: root,
                options: new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = true }).WaitAsync(token);
            Check(Path.GetFullPath(session.UserDataFolder).Equals(root, StringComparison.OrdinalIgnoreCase),
                "The session probe never uses the app's active WebView2 environment.");
            var exited = new TaskCompletionSource<CoreWebView2BrowserProcessExitKind>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.BrowserProcessExited += (_, args) => exited.TrySetResult(args.BrowserProcessExitKind);
            var options = session.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "SessionProbe";
            var controller = await session.CreateCoreWebView2ControllerAsync(hwnd, options).WaitAsync(token);
            try
            {
                controller.IsVisible = false;
                var core = controller.CoreWebView2;
                Tracking.Apply(core.Profile, app.Prefs);
                if (rotate)
                {
                    var jar = core.Profile.CookieManager;
                    var newer = jar.CreateCookie("sessionMarker", "rotated", address.IdnHost, "/");
                    newer.Expires = DateTime.UtcNow.AddMinutes(10);
                    jar.AddOrUpdateCookie(newer);
                }
                if (replay)
                {
                    var first = sessions.BeforeLoad(core, archive, resume: false);
                    Check(ReferenceEquals(first, sessions.BeforeLoad(core, archive, resume: true)),
                        "Two tabs in the same process share one replay operation.");
                    Check(ReferenceEquals(sessions.Ready(core.Profile.ProfileName), first) &&
                        sessions.Ready("OtherProfile").IsCompletedSuccessfully,
                        "Only the restoring profile waits for its one shared restore deadline.");
                    await first.WaitAsync(token);
                }
                await core.AddScriptToExecuteOnDocumentCreatedAsync("window.cookieAtStart = document.cookie;");
                var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                core.NavigationCompleted += (_, args) => loaded.TrySetResult(args.IsSuccess && core.Source == address.AbsoluteUri);
                core.Navigate(address.AbsoluteUri);
                Check(await loaded.Task.WaitAsync(token), "The session probe loaded a loopback page.");
                if (seed)
                {
                    await core.ExecuteScriptAsync("""
                        document.cookie = 'sessionMarker=1; Path=/';
                        document.cookie = 'persistentMarker=1; Path=/; Max-Age=600';
                        localStorage.setItem('restartMarker','1');
                        """).WaitAsync(token);
                    if (replay)
                    {
                        var response = await core.CallDevToolsProtocolMethodAsync("Network.setCookie",
                            System.Text.Json.JsonSerializer.Serialize(new
                            {
                                name = "fixturePartition", value = "synthetic", url = address.AbsoluteUri,
                                secure = true, sameSite = "None",
                                partitionKey = new { topLevelSite = $"{address.Scheme}://{address.IdnHost}", hasCrossSiteAncestor = false }
                            })).WaitAsync(token);
                        using var result = System.Text.Json.JsonDocument.Parse(response);
                        Check(result.RootElement.GetProperty("success").GetBoolean() &&
                            (await core.Profile.CookieManager.GetCookiesAsync(null).WaitAsync(token))
                            .Any(cookie => cookie.Name == "fixturePartition"), "The disposable profile has a partitioned session cookie.");
                        await archive.Save(core, token);
                        var protectedFile = Path.Combine(root, "Archive", "SessionCookies", "SessionProbe.cookies");
                        var original = await File.ReadAllBytesAsync(protectedFile, token);
                        await archive.Save(core, token);
                        Check(original.SequenceEqual(await File.ReadAllBytesAsync(protectedFile, token)),
                            "An unchanged cookie jar keeps the original protected archive.");
                        Check(await core.ExecuteScriptAsync("""
                            document.cookie = 'sessionMarker=; Max-Age=0; Path=/';
                            !document.cookie.includes('sessionMarker=')
                            """).WaitAsync(token) == "true", "The page removed its own session marker.");
                        await sessions.BeforeLoad(core, archive, resume: true).WaitAsync(token);
                        Check(!(await core.Profile.CookieManager.GetCookiesAsync(address.AbsoluteUri).WaitAsync(token))
                            .Any(cookie => cookie.Name == "sessionMarker"),
                            "A second tab in the same process cannot undo a site sign-out.");
                        var file = Path.Combine(root, "Archive", "SessionCookies", "SessionProbe.cookies");
                        Check(File.Exists(file) && !System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file, token))
                            .Contains("sessionMarker", StringComparison.Ordinal), "The session archive protects its contents on disk.");
                    }
                }
                Check(await core.ExecuteScriptAsync("""
                    localStorage.getItem('restartMarker') === '1' &&
                        document.cookie.split('; ').includes('persistentMarker=1')
                    """).WaitAsync(token) == "true", "The native probe's persistent control survives a normal shutdown.");
                if (!seed && replay)
                {
                    Check(await core.ExecuteScriptAsync("!document.cookie.includes('fixturePartition')").WaitAsync(token) == "true",
                        "Restoration never broadens a partitioned cookie into a first-party cookie.");
                    return await core.ExecuteScriptAsync("window.cookieAtStart.split('; ').find(x => x.startsWith('sessionMarker=')) ?? null")
                        .WaitAsync(token);
                }
                return await core.ExecuteScriptAsync("document.cookie.split('; ').find(x => x.startsWith('sessionMarker=')) ?? null")
                    .WaitAsync(token);
            }
            finally
            {
                controller.Close();
                Check(await exited.Task.WaitAsync(TimeSpan.FromSeconds(15), token) == CoreWebView2BrowserProcessExitKind.Normal,
                    "The native session probe completed a clean browser-process shutdown.");
            }
        }

        Check(await Launch(true) == "\"sessionMarker=1\"", "The disposable session marker was present before shutdown.");
        var restored = await Launch(false) == "\"sessionMarker=1\"";
        await Launch(true, replay: true);
        Check(await Launch(false, replay: true) == "\"sessionMarker=1\"",
            "A clean WebView2 restart brings the saved session cookie back before document start.");
        Check(await Launch(false, replay: true, rotate: true) == "\"sessionMarker=rotated\"",
            "A newer overlapping cookie takes priority over an archived session value.");
        archive.ForgetAll();
        Check(!File.Exists(Path.Combine(root, "Archive", "SessionCookies", "SessionProbe.cookies")),
            "Starting fresh removes the saved session cookie archive.");
        var report = Path.Combine(app.DataPath, "session-cookie-probe.txt");
        Check(!File.Exists(report) || !File.GetAttributes(report).HasFlag(FileAttributes.ReparsePoint), "The test report cannot be redirected.");
        await File.WriteAllTextAsync(report, $"Native session cookie survived clean restart = {restored}\n", token);
    }
}
