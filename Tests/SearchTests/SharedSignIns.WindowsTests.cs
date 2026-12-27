using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSharedSignIns(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest, "Only disposable profiles can run shared sign-in checks.");
        var saved = (app.Prefs.UsesSpaces, app.Prefs.PrivateTabsInSeparateWindow);
        app.Prefs.PrivateTabsInSeparateWindow = false;
        app.Prefs.UsesSpaces = true;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var first = new Workspace { Profile = profile, Name = "Personal" };
        var apart = new Workspace { Profile = profile, Name = "Studio", SeparateSignIns = true };
        var other = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = first.Id, Spaces = [first, apart, other] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        const string site = "example.com";
        const string host = "login.example.com";
        const string url = "https://" + host + "/app";
        const string otherSite = "example.org";
        try
        {
            await Idle(window, token);
            var home = window.GetPage(window.OpenTab(origin + "/first-store"));
            await WaitFor(home, "/first-store", token);
            await home.Execute("localStorage.setItem('test-isolated', 'first')");
            var main = (await window.BrowserProfile())!;
            var a = main.CookieManager;
            void Set(CoreWebView2CookieManager manager, string name, string value, string domain)
            {
                var item = manager.CreateCookie(name, value, domain, "/");
                item.IsSecure = item.IsHttpOnly = true;
                item.SameSite = CoreWebView2CookieSameSiteKind.Strict;
                manager.AddOrUpdateCookie(item);
            }
            Set(a, "example", "first", host);
            Set(a, "unrelated", "separate", otherSite);
            window.ChangeSpace(apart);
            var studio = window.GetPage(window.OpenTab(origin + "/second-store"));
            await WaitFor(studio, "/second-store", token);
            var secondary = (await window.BrowserProfile())!;
            Check(studio.Core!.Profile.ProfileName == secondary.ProfileName &&
                home.Core!.Profile.ProfileName == main.ProfileName,
                "The displayed tabs use their own WebView2 profiles within a single logical profile.");
            Check(await studio.Execute("localStorage.getItem('test-isolated') === null") == "true",
                "The local fixture's storage is isolated between the two spaces.");
            var b = secondary.CookieManager;
            Check(main.ProfileName != secondary.ProfileName && window.CurrentProfile == profile &&
                (await b.GetCookiesAsync(url)).Count == 0, "A separate space starts signed out in the same logical profile.");
            var rows = await window.SignInSitesAsync();
            Check(rows.Single(row => row.Site == site) is { CookieCount: 1, Shared: false } row &&
                row.Places.SequenceEqual(["Personal"]), "The picker groups cookie metadata by registrable site and space.");
            Check(!await window.SetSharedSignInAsync("example", true), "A public suffix cannot be shared.");
            var stale = a.CreateCookie("stale", "signed-out-marker", host, "/");
            a.AddOrUpdateCookie(stale);
            await a.GetCookiesAsync(url);
            Set(b, "example", "studio", host);
            var persistent = b.CreateCookie("persistent", "setting", ".example.com", "/settings");
            persistent.Expires = DateTime.UtcNow.Date.AddDays(1);
            b.AddOrUpdateCookie(persistent);
            await b.GetCookiesAsync(url);
            async Task<CheckBox?> OpenCard(TabPage page)
            {
                var core = page.Core!;
                core.AddWebResourceRequestedFilter("https://login.example.com/*", CoreWebView2WebResourceContext.All,
                    CoreWebView2WebResourceRequestSourceKinds.All);
                core.WebResourceRequested += (_, args) =>
                {
                    if (new Uri(args.Request.Uri).Host != host) return;
                    args.Response = core.Environment.CreateWebResourceResponse(
                        new MemoryStream("<!doctype html><title>Local sign-in fixture</title>"u8.ToArray()),
                        200, "OK", "Content-Type: text/html");
                };
                page.Navigate(new Uri(url));
                await WaitFor(page, "/app", token);
                window.ExecuteCommand("site");
                await Idle(window, token);
                Check(VisualChildren(window).OfType<CheckBox>().Any(box => box.IsVisible &&
                    AutomationProperties.GetName(box) == "Block Ads and Trackers"), "The site card opened.");
                return VisualChildren(window).OfType<CheckBox>().SingleOrDefault(box => box.IsVisible &&
                    AutomationProperties.GetName(box) == "Share This Sign-In");
            }
            var share = await OpenCard(studio) ?? throw new InvalidOperationException("Sharing switch missing.");
            Check(share is { IsChecked: false, IsEnabled: true }, "Sign-in sharing starts off.");
            var peer = new CheckBoxAutomationPeer(share);
            ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
            while (!share.IsEnabled) await Task.Delay(20, token);
            Check(share.IsChecked == true && app.SharedSites(profile).Contains(site),
                "The site card shares the current space's sign-in.");
            var copy = (await b.GetCookiesAsync(url)).Single();
            Check(copy.Value == "studio" && (await a.GetCookiesAsync(url)).Single().Value == "studio" &&
                copy.IsSecure && copy.IsHttpOnly && copy.IsSession &&
                copy.SameSite == CoreWebView2CookieSameSiteKind.Strict &&
                (await b.GetCookiesAsync("https://" + otherSite)).Count == 0 &&
                (await b.GetCookiesAsync("https://sub." + host)).Count == 0,
                "The foreground sign-in replaces the stale profile jar, preserving its attributes and host-only scope.");
            var copiedPersistent = (await a.GetCookiesAsync("https://sibling.example.com/settings")).Single();
            Check(copiedPersistent.Domain == ".example.com" && copiedPersistent.Path == "/settings" &&
                !copiedPersistent.IsSession && copiedPersistent.Expires == persistent.Expires,
                "A copied domain cookie preserves its path and exact expiry.");
            Check(await window.SetSharedSignInAsync(site, false) && share.IsChecked == false &&
                await window.SetSharedSignInAsync(site, true) && share.IsChecked == true,
                "The open card follows changes from shared sign-in management.");
            await ExerciseSharedSignInsEntryPoint(window, site, token);
            window.Select(studio.Tab);
            var hidden = window.GetPage(window.OpenTab(origin + "/sign-in-private", isPrivate: true));
            await WaitFor(hidden, "/sign-in-private", token);
            Check(await OpenCard(hidden) == null, "Private tabs hide sign-in sharing even for a shared site.");
            Check(hidden.Core!.Profile.IsInPrivateModeEnabled &&
                (await hidden.Core.CookieManager.GetCookiesAsync(url)).Count == 0 &&
                (await window.SignInSitesAsync()).Count == 0 && !await window.SetSharedSignInAsync(site, false),
                "A private tab neither participates in sharing nor changes site choices.");
            window.Select(studio.Tab);
            window.ChangeSpace(other);
            var otherManager = (await window.BrowserProfile())!.CookieManager;
            Check((await otherManager.GetCookiesAsync(url)).Count == 0 &&
                (await window.SignInSitesAsync()).Count == 0, "Sharing never crosses logical profiles.");
            Set(otherManager, "example", "other-profile", host);
            await otherManager.GetCookiesAsync(url);
            window.ChangeSpace(apart);
            Set(b, "example", "renewed", host);
            await window.PrepareSharedSignInsAsync(profile, secondary.ProfileName);
            Check((await a.GetCookiesAsync(url)).Single().Value == "renewed", "A later change follows in either direction.");
            await app.SignInGate.WaitAsync(token);
            try
            {
                Set(a, "example", "personal-conflict", host);
                Set(b, "example", "studio-conflict", host);
                await a.GetCookiesAsync(url);
                await b.GetCookiesAsync(url);
            }
            finally { app.SignInGate.Release(); }
            await window.PrepareSharedSignInsAsync(profile, secondary.ProfileName);
            Check((await b.GetCookiesAsync(url)).Single().Value == "personal-conflict",
                "When a poll sees two changes at once, the profile store wins.");
            a.DeleteAllCookies();
            Check((await a.GetCookiesAsync(url)).Count == 0, "Sign-out removed the chosen sign-in at its origin.");
            await window.PrepareSharedSignInsAsync(profile, profile);
            Check((await b.GetCookiesAsync(url)).Count == 0, "Sign-out removes the other space's copy.");
            Set(a, "example", "another", host);
            await window.PrepareSharedSignInsAsync(profile, profile);
            Check(await window.SetSharedSignInAsync(site, false), "Stop sharing.");
            b.DeleteAllCookies();
            await window.PrepareSharedSignInsAsync(profile, secondary.ProfileName);
            Check((await a.GetCookiesAsync(url)).Single().Value == "another", "Unshared stores retain independent sign-ins.");
            Check((await otherManager.GetCookiesAsync(url)).Single().Value == "other-profile",
                "Sharing, sign-out and conflict resolution leave the same site's cookies in another profile intact.");
        }
        finally
        {
            (app.Prefs.UsesSpaces, app.Prefs.PrivateTabsInSeparateWindow) = saved;
            if (!window.IsClosed) window.CloseRequested();
        }
        await ExerciseInactiveSharedSignIns(app, origin, token);
    }

    private static async Task ExerciseInactiveSharedSignIns(App app, string origin, CancellationToken token)
    {
        var (spaces, history, restore, startup, testCookies) = (app.Prefs.UsesSpaces, app.Prefs.SaveHistory,
            app.Prefs.RestoreSession, app.Prefs.StartupMode, app.TestSessionSignIns);
        app.Prefs.UsesSpaces = app.Prefs.SaveHistory = app.Prefs.RestoreSession = app.TestSessionSignIns = true;
        app.Prefs.StartupMode = StartupMode.ContinueLast;
        app.StartSessionSignIns(restoringWindows: true);
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var home = new Workspace { Profile = profile, Name = "Home" };
        var front = new Workspace { Profile = profile, Name = "Current", SeparateSignIns = true };
        var away = new Workspace
        {
            Profile = profile, Name = "Inactive", SeparateSignIns = true,
            Tabs = [new Tab { Url = "https://fixture.example/" }]
        };
        var store = away.SignInStore(profile);
        var window = app.OpenWindow(new WindowSession { SpaceId = front.Id, Spaces = [home, front] }, show: false);
        var options = app.Runtime.CreateCoreWebView2ControllerOptions();
        options.ProfileName = store;
        const string site = "fixture.example";
        const string url = "https://" + site + "/";
        const string unrelated = "https://unrelated.example/";
        var archive = new SessionCookieArchive(app.DataPath);
        try
        {
            // Write a disposable prior-session archive without opening an
            // app window or registering a controller for this space.
            var fixture = await app.Runtime.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(window).EnsureHandle(), options);
            fixture.IsVisible = false;
            try
            {
                var core = fixture.CoreWebView2;
                var cookies = core.CookieManager;
                cookies.AddOrUpdateCookie(cookies.CreateCookie("fixture", "inactive", site, "/"));
                cookies.AddOrUpdateCookie(cookies.CreateCookie("keep", "unrelated", "unrelated.example", "/"));
                Check((await cookies.GetCookiesAsync(null)).Count == 2, "The fixture has only its two synthetic cookies.");
                await archive.Save(core, token);
                cookies.DeleteAllCookies();
                var cleared = false;
                for (var attempt = 0; attempt < 10 && !cleared; attempt++)
                {
                    if (attempt > 0) await Task.Delay(20, token);
                    cleared = (await cookies.GetCookiesAsync(null)).Count == 0;
                }
                Check(cleared, "The inactive fixture exists only in its synthetic session archive.");
            }
            finally { fixture.Close(); }
            app.RecentlyClosedWindows.Remember(new WindowSession { SpaceId = away.Id, Spaces = [away] }, profile);
            using (var result = JsonDocument.Parse(await AddPartitionedCookie()))
                Check(result.RootElement.GetProperty("success").GetBoolean(), "The fixture seeds a partitioned cookie.");

            var rows = await window.SignInSitesAsync();
            Check(rows.Single(row => row.Site == site) is { CookieCount: 1, Shared: false } inactive &&
                inactive.Places.SequenceEqual(["Inactive"]) && window.SpaceRows.All(space => space.Id != away.Id),
                "Management restores the inactive sign-in beside a partitioned cookie with the same identity.");
            Check(await window.SetSharedSignInAsync(site, true), "An inactive sign-in can be the source.");
            var here = (await window.BrowserProfile())!.CookieManager;
            Check((await here.GetCookiesAsync(null)).Single().Value == "inactive",
                "Only the inactive source's unpartitioned cookie reaches the current space.");

            var keeper = await window.SignInKeeperAsync(site);
            Check(keeper == new SignInKeeper(front.SignInStore(profile), "Current"), "Separation chooses the current space first.");
            window.ChangeSpace(home);
            Check(await window.SetSharedSignInAsync(site, false, keeper!.Store), "Separate Spaces clears every other store.");
            var primary = (await window.BrowserProfile())!.CookieManager;
            Check((await primary.GetCookiesAsync(url)).Count == 0 &&
                (await here.GetCookiesAsync(url)).Single().Value == "inactive",
                "Separation keeps the confirmed store even when the profile store is visible.");

            var reopened = await app.Runtime.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(window).EnsureHandle(), options);
            try
            {
                reopened.IsVisible = false;
                var core = reopened.CoreWebView2;
                await new SessionCookieArchive(app.DataPath).Restore(core, token);
                using var result = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Network.getAllCookies", "{}"));
                var siteCookies = result.RootElement.GetProperty("cookies").EnumerateArray()
                    .Where(cookie => cookie.GetProperty("domain").GetString() == site).ToArray();
                Check(siteCookies.Length == 1 && siteCookies[0].TryGetProperty("partitionKey", out _),
                    "Separation clears the inactive copy and its archive, while leaving its partitioned cookie.");
                Check((await core.CookieManager.GetCookiesAsync(unrelated)).Single().Value == "unrelated",
                    "Separation leaves the unrelated cookie in the inactive store.");
            }
            finally { reopened.Close(); }
            var listed = (await window.SignInSitesAsync()).Single(row => row.Site == site);
            Check(!listed.Shared && listed.CookieCount == 1 && listed.Places.SequenceEqual(["Current"]),
                "The refreshed list counts just the retained unpartitioned cookie.");

            Check(await window.SetSharedSignInAsync(site, true), "The retained store is available as a source again.");
            primary.DeleteCookie((await primary.GetCookiesAsync(url)).Single());
            for (var attempt = 0; attempt < 10 && (await primary.GetCookiesAsync(url)).Count > 0; attempt++)
                await Task.Delay(20, token);
            await window.PrepareSharedSignInsAsync(profile, profile);
            Check((await here.GetCookiesAsync(url)).Count == 0, "Sign-out reaches an already seeded space.");

            var late = new Workspace { Profile = profile, Name = "Later", SeparateSignIns = true };
            options.ProfileName = late.SignInStore(profile);
            var stale = await app.Runtime.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(window).EnsureHandle(), options);
            try
            {
                stale.IsVisible = false;
                var cookies = stale.CoreWebView2.CookieManager;
                cookies.AddOrUpdateCookie(cookies.CreateCookie("fixture", "stale", site, "/"));
                cookies.AddOrUpdateCookie(cookies.CreateCookie("keep", "local", "unrelated.example", "/"));
                Check((await cookies.GetCookiesAsync(null)).Count == 2, "The new store holds its stale synthetic copy.");
                var lateWindow = app.OpenWindow(new WindowSession { SpaceId = late.Id, Spaces = [late] }, show: false);
                try
                {
                    lateWindow.ShowActivated = lateWindow.ShowInTaskbar = false;
                    lateWindow.WindowStartupLocation = WindowStartupLocation.Manual;
                    lateWindow.Left = lateWindow.Top = -30000;
                    lateWindow.Show();
                    var page = lateWindow.GetPage(lateWindow.OpenTab(origin + "/late-sign-in-store"));
                    using var loading = CancellationTokenSource.CreateLinkedTokenSource(token);
                    loading.CancelAfter(TimeSpan.FromSeconds(15));
                    await WaitFor(page, "/late-sign-in-store", loading.Token);
                    Check((await page.Core!.CookieManager.GetCookiesAsync(url)).Count == 0 &&
                        (await primary.GetCookiesAsync(url)).Count == 0 &&
                        (await page.Core.CookieManager.GetCookiesAsync(unrelated)).Single().Value == "local",
                        "A space's first load discards its stale shared copy without reviving the profile's sign-in.");
                }
                finally { if (!lateWindow.IsClosed) lateWindow.CloseRequested(); }
            }
            finally { stale.Close(); }

            const string empty = "empty.example";
            Check(await window.SetSharedSignInAsync(empty, true) &&
                (await window.SignInSitesAsync()).Single(row => row.Site == empty) is { Shared: true, CookieCount: 0 },
                "A shared site remains listed while its stores have no cookies.");
            here.AddOrUpdateCookie(here.CreateCookie("fixture", "first", empty, "/"));
            await here.GetCookiesAsync("https://" + empty);
            await window.PrepareSharedSignInsAsync(profile, front.SignInStore(profile));
            Check((await primary.GetCookiesAsync("https://" + empty)).Single().Value == "first",
                "The first sign-in to an initially empty shared site follows.");

            async Task<string> AddPartitionedCookie()
            {
                var controller = await app.Runtime.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(window).EnsureHandle(), options);
                try
                {
                    return await controller.CoreWebView2.CallDevToolsProtocolMethodAsync("Network.setCookie", JsonSerializer.Serialize(new
                    {
                        name = "fixture", value = "partition-only", url, secure = true, sameSite = "None",
                        expires = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(),
                        partitionKey = new { topLevelSite = "https://embedder.example", hasCrossSiteAncestor = true }
                    }));
                }
                finally { controller.Close(); }
            }
        }
        finally
        {
            app.RecentlyClosedWindows.Forget(profile, DateTimeOffset.MinValue);
            if (!window.IsClosed) window.CloseRequested();
            (app.Prefs.UsesSpaces, app.Prefs.SaveHistory, app.Prefs.RestoreSession, app.Prefs.StartupMode, app.TestSessionSignIns) =
                (spaces, history, restore, startup, testCookies);
        }
    }
}
