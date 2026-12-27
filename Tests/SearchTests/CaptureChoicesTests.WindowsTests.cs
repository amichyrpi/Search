using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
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
            // The profile stores a single canonical origin even when a caller
            // supplies the default port explicitly. A non-default port stays separate.
            await profile.SetPermissionStateAsync(Kind.Camera, other, State.Allow).WaitAsync(token);
            await profile.SetPermissionStateAsync(Kind.Camera, other + ":443", State.Deny).WaitAsync(token);
            await profile.SetPermissionStateAsync(Kind.Camera, other + ":8443", State.Allow).WaitAsync(token);
            await profile.SetPermissionStateAsync(Kind.Geolocation, origin, State.Deny).WaitAsync(token);

            T? Find<T>(string name) where T : FrameworkElement => VisualChildren(window).OfType<T>()
                .SingleOrDefault(item => item.IsVisible && AutomationProperties.GetName(item) == name);
            VerifyConnectionStates();
            window.ExecuteCommand("site");
            await Idle(window, token);
            Find<Button>("Connection is not secure")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(Find<Button>("Show Certificate…") == null && VisualChildren(window).OfType<TextBlock>()
                .Any(item => item.IsVisible && item.Text == SiteConnection.Plain.Detail),
                "A plain HTTP page explains the risk without a certificate command.");
            Find<Button>("Back")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(Find<Button>("Site Permissions") != null, "Connection details return to the same site card.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);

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

            Check(Read(Kind.Camera, other + ":8443") == State.Allow, "A distinct port retains its own choice.");
            await profile.SetPermissionStateAsync(Kind.Camera, other, State.Default).WaitAsync(token);
            decisions = await profile.GetNonDefaultPermissionSettingsAsync().WaitAsync(token);
            Check(Read(Kind.Camera, other + ":443") == State.Default && Read(Kind.Camera, other + ":8443") == State.Allow,
                "Clearing the canonical origin clears the explicit default port only.");

            Find<Button>("Back")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(Find<Button>("Site Permissions") != null, "Back returns to the original site card.");
            prefs.SiteNotifications = true;
            await Open();
            Check((await Picker("Camera")).SelectedIndex == 0 && (await Picker("Microphone")).SelectedIndex == 1 &&
                ((ComboBoxItem)(await Picker("Notifications")).Items[1]).IsEnabled, "Reopening reads the profile again.");
            await Set(await Picker("Notifications"), 2);
            await Set(await Picker("Location"), 0);
            await Set(await Picker("Camera"), 1);
            await Set(await Picker("Microphone"), 2);
            decisions = await profile.GetNonDefaultPermissionSettingsAsync().WaitAsync(token);
            Check(Read(Kind.Notifications, origin) == State.Deny && Read(Kind.Geolocation, origin) == State.Default &&
                Read(Kind.Camera, origin) == State.Allow && Read(Kind.Microphone, origin) == State.Deny,
                "The four controls update independently in the current site's real profile.");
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

    private static SiteConnection VerifyConnectionStates()
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=example.test", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        var site = new Uri("https://example.test/");
        JsonElement StateFor(string level, string? problem = null, params string[] issues) =>
            JsonSerializer.SerializeToElement(new
            {
                securityState = level, securityStateIssueIds = issues,
                certificateSecurityState = new { certificate = new[] { cert.RawData }, certificateNetworkError = problem }
            });
        var secure = StateFor("secure");
        var info = SiteConnection.Read(site, secure);
        Check(info.Title == "Connection is secure" && cert.RawData.SequenceEqual(info.Certificate!),
            "Only the certificate reported for the current host reaches the native viewer.");
        Check(SiteConnection.Read(new Uri("https://another.test"), secure) == SiteConnection.Unknown &&
            SiteConnection.Read(site, JsonSerializer.SerializeToElement(new { securityState = "secure" })) == SiteConnection.Unknown,
            "Missing and previous-host certificate details cannot claim a secure page.");
        Check(SiteConnection.Read(site, StateFor("neutral", null, "mixed-content")).Title == "Connection is not secure" &&
            SiteConnection.Read(site, StateFor("insecure", "net::ERR_CERT_DATE_INVALID")).Title == "Connection is not secure",
            "Mixed content and certificate errors never carry the secure label.");
        return info;
    }
}
