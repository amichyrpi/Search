using System.Windows.Automation;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;
using State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseCaptureChoices(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest, "Only a disposable permission store may be changed.");
        var prefs = app.Prefs;
        var before = (prefs.SiteNotifications, prefs.PrivateTabsInSeparateWindow);
        prefs.SiteNotifications = prefs.PrivateTabsInSeparateWindow = false;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/capture-choices"));
            await WaitFor(page, "/capture-choices", token);
            var profile = page.Core!.Profile;
            const string other = "https://example.test";
            await profile.SetPermissionStateAsync(Kind.Camera, other + ":443", State.Deny).WaitAsync(token);
            await profile.SetPermissionStateAsync(Kind.Geolocation, origin, State.Deny).WaitAsync(token);

            T? Find<T>(string name) where T : FrameworkElement => VisualChildren(window).OfType<T>()
                .SingleOrDefault(item => item.IsVisible && AutomationProperties.GetName(item) == name);
            async Task Open()
            {
                window.ExecuteCommand("site");
                await Idle(window, token);
                (await Poll(() => Find<Button>("Site Permissions"), token, "Site permissions row missing."))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
            }
            async Task<ComboBox> Picker(string name) =>
                await Poll(() => Find<ComboBox>(name), token, "Missing permission choice for " + name);

            await Open();
            var camera = await Picker("Camera");
            var microphone = await Picker("Microphone");
            var location = await Picker("Location");
            var notices = await Picker("Notifications");
            Check(camera.SelectedIndex == 0 && microphone.SelectedIndex == 0 && location.SelectedIndex == 2 &&
                !((ComboBoxItem)notices.Items[1]).IsEnabled, "The site shows saved state and respects global notification refusal.");

            async Task Set(ComboBox picker, int choice)
            {
                picker.SelectedIndex = choice;
                await Poll(() => picker.IsEnabled ? picker : null, token, "The profile accepted the permission.");
                await Idle(window, token);
            }
            await Set(camera, 1);
            await Set(microphone, 1);
            await Set(camera, 0);
            var decisions = await profile.GetNonDefaultPermissionSettingsAsync().WaitAsync(token);
            State Read(Kind kind, string site) => decisions.SingleOrDefault(item =>
                item.PermissionKind == kind && new Uri(item.PermissionOrigin) == new Uri(site))?.PermissionState ?? State.Default;
            Check(Read(Kind.Camera, origin) == State.Default && Read(Kind.Microphone, origin) == State.Allow &&
                Read(Kind.Geolocation, origin) == State.Deny && Read(Kind.Camera, other) == State.Deny,
                "Resetting camera never restores a combined grant, changes another device, or crosses origins.");

            Find<Button>("Back")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(Find<Button>("Site Permissions") != null, "Back returns to the original site card.");
            prefs.SiteNotifications = true;
            await Open();
            Check((await Picker("Camera")).SelectedIndex == 0 && (await Picker("Microphone")).SelectedIndex == 1 &&
                ((ComboBoxItem)(await Picker("Notifications")).Items[1]).IsEnabled, "Reopening reads the profile again.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            var privatePage = window.GetPage(window.OpenTab(origin + "/private-choices", isPrivate: true));
            await WaitFor(privatePage, "/private-choices", token);
            await Open();
            Check(Find<ComboBox>("Camera") == null && VisualChildren(window).OfType<TextBlock>()
                .Any(text => text.IsVisible && text.Text == "Permissions aren't saved in a private tab."),
                "Private tabs never expose persistent permission controls.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.SiteNotifications, prefs.PrivateTabsInSeparateWindow) = before;
        }
    }
}
