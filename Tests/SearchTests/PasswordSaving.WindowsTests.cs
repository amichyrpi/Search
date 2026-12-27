using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePasswordSaving(App app, string origin, bool enabledAtStartup, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Password saving requires a disposable loopback profile.");
        Check(app.Prefs.SavePasswords == enabledAtStartup, "The startup preference matches the fixture.");
        app.Prefs.Welcomed = true;
        app.Prefs.NativeAutofill = true;
        app.Prefs.PrivateTabsInSeparateWindow = false;
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 750 });
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var panelWindow = app.OpenWindow(new WindowSession { Width = 1040, Height = 750, SpaceId = space.Id, Spaces = [space] });
        const string path = "/password-saving";
        var url = origin + path;
        try
        {
            var tab = window.OpenTab(url);
            var page = window.GetPage(tab);
            await WaitFor(page, path, token);
            var regular = page.Core!.Profile;
            var privatePage = window.GetPage(window.OpenTab(url, isPrivate: true));
            await WaitFor(privatePage, path, token);
            var privateProfile = privatePage.Core!.Profile;

            // Give the side panel its own profile with no website tab to update it indirectly.
            panelWindow.Library.LastPanelSite = url;
            panelWindow.WebPanelCommands().Single(command => command.Item1 == "Show Side Panel").Item2!();
            var panel = (await WaitForPanel()).Profile;
            Check(!regular.IsInPrivateModeEnabled && privateProfile.IsInPrivateModeEnabled &&
                !panel.IsInPrivateModeEnabled && panel.ProfileName == space.Profile && regular.ProfileName != panel.ProfileName,
                "The fixture has independent regular, private and side panel profiles.");
            CheckProfiles(enabledAtStartup);

            window.Select(tab, focus: false);
            window.ShowSettingsCategory("Passwords");
            await Idle(window, token);
            Check(SaveSwitch().IsChecked == enabledAtStartup, "Settings displays the loaded preference.");
            if (!enabledAtStartup) await SetSaving(true);
            await SetSaving(false);
            await SetSaving(true);

            void CheckProfiles(bool enabled)
            {
                Check(regular.IsPasswordAutosaveEnabled == enabled, "The regular tab tracks the save switch.");
                Check(panel.IsPasswordAutosaveEnabled == enabled, "The open side panel tracks the save switch in its own profile.");
                Check(!privateProfile.IsPasswordAutosaveEnabled, "The private tab keeps password saving off.");
                Check(app.Prefs.FillsPasswords && regular.IsGeneralAutofillEnabled && panel.IsGeneralAutofillEnabled &&
                    !privateProfile.IsGeneralAutofillEnabled, "Password saving preserves separate filling and autofill options.");
            }

            CheckBox SaveSwitch() => VisualChildren(window).OfType<WpfSettings>()
                .SelectMany(view => VisualChildren(view).OfType<CheckBox>())
                .Single(item => AutomationProperties.GetName(item) == "Offer to save sign-ins");

            async Task SetSaving(bool enabled)
            {
                var item = SaveSwitch();
                Check(item.IsEnabled && item.IsChecked != enabled, "The password-saving switch can be changed.");
                item.IsChecked = enabled;
                item.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Idle(window, token);
                Check(SaveSwitch().IsChecked == enabled && app.Prefs.SavePasswords == enabled,
                    "Toggling Settings updates the password-saving preference.");
                CheckProfiles(enabled);
            }

            async Task<CoreWebView2> WaitForPanel()
            {
                while (true)
                {
                    var panelView = VisualChildren(panelWindow).OfType<DockPanel>().FirstOrDefault(view =>
                        AutomationProperties.GetAutomationId(view) == "WebsiteSidePanel");
                    if (panelView != null && VisualChildren(panelView).OfType<WebView2CompositionControl>().Single().CoreWebView2 is { } core &&
                        core.Source == url && await core.ExecuteScriptAsync("document.readyState") == "\"complete\"") return core;
                    await Task.Delay(60, token);
                }
            }
        }
        finally
        {
            panelWindow.CloseRequested();
            window.CloseRequested();
        }
    }
}
