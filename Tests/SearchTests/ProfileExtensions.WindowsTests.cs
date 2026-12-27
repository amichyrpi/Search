using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseProfileExtensions(App app, CancellationToken token)
    {
        Check(app.IsTest, "Only use synthetic profiles for extension isolation tests.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        token = limit.Token;
        var saved = (app.Prefs.UsesSpaces, app.Prefs.ProfilesInOneWindow, app.Prefs.SettingsPage);
        app.Prefs.UsesSpaces = true;
        app.Prefs.ProfilesInOneWindow = false;
        var home = new Workspace();
        var separate = new Workspace { Name = "Separate sign-ins", SeparateSignIns = true };
        var account = new Workspace { Name = "Work", Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var host = app.OpenWindow(new WindowSession { Spaces = [home, separate], SpaceId = home.Id });
        var work = app.OpenWindow(new WindowSession { Spaces = [account] });
        var unpacked = Directory.CreateDirectory(Path.Combine(app.DataPath, "profile-extensions-" + Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(unpacked.FullName, "manifest.json"), """
            {"manifest_version":3,"name":"Profile scope fixture","version":"1",
             "action":{"default_popup":"popup.html"}}
            """);
        File.WriteAllText(Path.Combine(unpacked.FullName, "popup.html"), "<!doctype html><title>Fixture</title>");
        try
        {
            host.ShowSettingsCategory("Spaces & Pins");
            await Idle(host, token);
            var settings = VisualChildren(host).OfType<WpfSettings>().Single();
            var separation = VisualChildren(settings).OfType<TextBlock>().Single(item =>
                AutomationProperties.GetAutomationId(item) == "profiles.extensions");
            Check(separation.Text == "Always separate" && AutomationProperties.GetHelpText(separation).Contains("WebView2") &&
                VisualChildren(settings).OfType<Button>().Any(item => AutomationProperties.GetName(item) == "New profile space"),
                "The Windows separation status is under Profiles without displacing the New Profile action.");
            var search = VisualChildren(settings).OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Find a setting");
            search.Text = "Separate extensions";
            while (VisualChildren(settings).Contains(separation)) await Task.Delay(20, token);
            Check(VisualChildren(settings).OfType<TextBlock>().Any(item => item.IsVisible &&
                AutomationProperties.GetAutomationId(item) == "profiles.extensions"),
                "Find a setting finds Separate extensions by profile.");
            search.Text = "";

            var homeRuntime = await host.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("Missing Personal profile.");
            var workRuntime = await work.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("Missing Work profile.");
            var first = await homeRuntime.AddBrowserExtensionAsync(unpacked.FullName).WaitAsync(token);
            var id = first.Id;
            var homeCatalog = host.CurrentExtensions;
            var workCatalog = work.CurrentExtensions;
            app.RegisterExtension(homeCatalog, first, unpacked.FullName);
            homeCatalog.PinExtension(id, true);
            try
            {
                Check(!ReferenceEquals(homeCatalog, workCatalog) &&
                    (await workRuntime.GetBrowserExtensionsAsync().WaitAsync(token)).All(item => item.Id != id),
                    "Installing in Personal leaves Work's WebView2 profile and catalog untouched.");

                host.ChangeSpace(separate);
                var separateRuntime = await host.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("Missing separate sign-in store.");
                var separateCatalog = host.CurrentExtensions;
                Check(separateRuntime.ProfileName == separate.SignInStore("Default") && !ReferenceEquals(homeCatalog, separateCatalog) &&
                    !separateCatalog.ExtensionPages.ContainsKey(id) &&
                    (await separateRuntime.GetBrowserExtensionsAsync().WaitAsync(token)).All(item => item.Id != id),
                    "Separate sign-ins keep their own native extension installs and pin metadata.");
                var second = await separateRuntime.AddBrowserExtensionAsync(unpacked.FullName).WaitAsync(token);
                try
                {
                    Check(second.Id == id, "The same synthetic extension ID can be installed independently in separate stores.");
                    app.RegisterExtension(separateCatalog, second, unpacked.FullName);
                    await host.ShowExtension(id, false).WaitAsync(token);
                    Check(host.OpenExtensionPopup?.Control.CoreWebView2?.Profile.ProfileName == separateRuntime.ProfileName,
                        "A popup opens in the WebView2 profile where its extension is installed.");
                    host.RunShortcut(Key.Escape, ModifierKeys.None);
                    await second.EnableAsync(false).WaitAsync(token);
                    separateCatalog.ExtensionPages[id].Enabled = false;

                    var restored = JsonSerializer.Deserialize<Library>(JsonSerializer.Serialize(app.Library("Default")))!;
                    var restoredSeparate = restored.ExtensionsFor("Default", separateRuntime.ProfileName);
                    Check(restored.ExtensionPages[id] is { Enabled: true, Pinned: true } &&
                        restoredSeparate.ExtensionPages[id] is { Enabled: false, Pinned: false } &&
                        (await homeRuntime.GetBrowserExtensionsAsync().WaitAsync(token)).Single(item => item.Id == id).IsEnabled,
                        "Enablement and pin state persist independently for each extension store.");
                }
                finally
                {
                    await second.RemoveAsync();
                    separateCatalog.ForgetExtension(id);
                }
            }
            finally
            {
                await first.RemoveAsync();
                homeCatalog.ForgetExtension(id);
            }
        }
        finally
        {
            work.CloseRequested();
            host.CloseRequested();
            (app.Prefs.UsesSpaces, app.Prefs.ProfilesInOneWindow, app.Prefs.SettingsPage) = saved;
        }
    }
}
