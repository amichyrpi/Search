using System.Windows.Automation;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // Exercise the real card with recording callbacks. Never call a browser
    // sensor API, a Windows permission API or the screen picker in this test.
    private static async Task ExercisePageQuestions(App app, string origin, CancellationToken token)
    {
        var site = new Uri(origin);
        Check(app.IsTest && site.IsLoopback, "Page questions need a disposable loopback profile.");
        var prefs = app.Prefs;
        var before = (prefs.SiteNotifications, prefs.PrivateTabsInSeparateWindow);
        prefs.SiteNotifications = true;
        prefs.PrivateTabsInSeparateWindow = false;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var tab = window.OpenTab(origin + "/page-questions");
            var page = window.GetPage(tab);
            await WaitFor(page, "/page-questions", token);
            await Idle(window, token);
            var answers = new List<(bool Allow, bool Keep)>();
            void Record(bool allow, bool keep) => answers.Add((allow, keep));
            void Expect(bool allow, bool keep)
            {
                Check(answers.SequenceEqual([(allow, keep)]), $"Expected exactly one answer ({allow}, {keep}).");
                answers.Clear();
            }
            Button? Choice(string name) => VisualChildren(page.View).OfType<Button>()
                .SingleOrDefault(item => AutomationProperties.GetName(item) == name);
            async Task Choose(string name)
            {
                var button = await Poll(() => Choice(name) is { IsEnabled: true } choice ? choice : null, token,
                    "The prompt did not enable " + name);
                window.Activate();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!page.PermissionPending, "A decision dismisses the card.");
            }

            var otherPort = new UriBuilder(site) { Port = site.Port == 8800 ? 8801 : 8800 }.Uri;
            foreach (var other in new[] { otherPort, new Uri("https://elsewhere.test/"), new Uri("file:///example") })
            foreach (var kind in new[] { Kind.Geolocation, Kind.Notifications })
            {
                page.AskPermission(other, kind, Record);
                Expect(false, false);
                Check(!page.PermissionPending, "Another origin cannot ask on this page's behalf.");
            }

            page.AskPermission(site, Kind.Geolocation, Record);
            window.UpdateLayout();
            var once = Choice("Allow once")!;
            Check(!once.IsEnabled && Choice("Always allow") != null && Choice("Don't allow") != null &&
                VisualChildren(page.View).OfType<Border>().Any(item => AutomationProperties.GetName(item) ==
                    site.GetLeftPart(UriPartial.Authority) + " wants to know your location"),
                "The location question identifies the requesting origin and delays all answers.");
            once.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(page.PermissionPending && answers.Count == 0, "A click timed to hit the new prompt has no effect.");
            page.AskPermission(site, Kind.Camera, Record);
            Expect(false, false);
            await Choose("Allow once");
            once.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Expect(true, false);
            page.AskPermission(site, Kind.Geolocation, Record);
            await Choose("Always allow");
            Expect(true, true);
            page.AskPermission(site, Kind.Geolocation, Record);
            await Choose("Don't allow");
            Expect(false, true);

            page.View.Width = 220;
            page.AskPermission(site, Kind.Microphone, Record);
            await Idle(window, token);
            foreach (var name in new[] { "Don't allow", "Allow once", "Always allow" })
            {
                var button = Choice(name)!;
                var start = button.TranslatePoint(new Point(), page.View);
                Check(start.X >= 0 && start.X + button.ActualWidth <= page.View.ActualWidth + 1,
                    "The microphone actions wrap inside a popup-sized view.");
            }
            page.CancelPermission();
            Expect(false, false);
            page.View.Width = double.NaN;
            page.AskPermission(site, Kind.Camera, Record);
            page.Navigate(new Uri(site, "/question-navigation"));
            await WaitFor(page, "/question-navigation", token);
            Expect(false, false);
            page.AskPermission(site, null, Record);
            await Idle(window, token);
            Check(Choice("Always allow") == null && Choice("Allow once") == null,
                "A screen permission can only open the next picker.");
            await Choose("Choose what to share…");
            Expect(true, false);
            page.AskPermission(site, Kind.Notifications, Record);
            prefs.SiteNotifications = false;
            window.RefreshPreferences();
            Expect(false, false);
            page.AskPermission(site, Kind.Notifications, Record);
            Expect(false, false);
            prefs.SiteNotifications = true;
            page.AskPermission(site, Kind.Geolocation, Record);
            var privateTab = window.OpenTab(origin + "/private-questions", isPrivate: true);
            var privatePage = window.GetPage(privateTab);
            await WaitFor(privatePage, "/private-questions", token);
            Expect(false, false);
            page.AskPermission(site, Kind.Geolocation, Record);
            Expect(false, false);
            page = privatePage;
            page.AskPermission(site, Kind.Notifications, Record);
            Expect(false, false);
            page.AskPermission(site, Kind.Geolocation, Record);
            await Idle(window, token);
            Check(Choice("Always allow") == null, "Private tabs cannot keep a location decision.");
            await Choose("Allow once");
            Expect(true, false);
            page.AskPermission(site, Kind.Geolocation, Record);
            await Choose("Don't allow");
            Expect(false, false);
            page.AskPermission(site, null, Record);
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            Expect(false, false);
            window.Select(tab, focus: false);
            window.ShowSettingsCategory("Privacy");
            await Poll(() => VisualChildren(window).OfType<Button>().FirstOrDefault(button =>
                AutomationProperties.GetName(button) == "Open Windows location settings"), token,
                "The permission list links to Windows location settings.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.SiteNotifications, prefs.PrivateTabsInSeparateWindow) = before;
        }
    }
}
