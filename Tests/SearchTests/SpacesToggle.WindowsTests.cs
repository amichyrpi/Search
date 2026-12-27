using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSpacesToggle(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.UsesSpaces, prefs.SettingsPage, prefs.ProfilesInOneWindow, prefs.SpaceButtons);
        prefs.UsesSpaces = prefs.SpaceButtons = true;
        prefs.ProfilesInOneWindow = false;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var homeTab = new Tab { Name = "Home document", Url = origin + "/space-toggle-home" };
        var awayTab = new Tab { Name = "Parked document", Url = origin + "/space-toggle-away" };
        var home = new Workspace { IsProfileHome = true, Name = "First space", Profile = profile, Tabs = [homeTab], ActiveId = homeTab.Id };
        var away = new Workspace { Name = "Second space", Profile = profile, Tabs = [awayTab], ActiveId = awayTab.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = away.Id, Spaces = [away, home] });
        BrowserWindow? reopened = null;
        try
        {
            await WaitFor(window.GetPage(awayTab), "/space-toggle-away", token);
            window.ShowSettingsCategory("Spaces & Pins");
            await Toggle(window, false);
            Check(!prefs.UsesSpaces && window.ActiveProfileSpace == home && window.Active == homeTab &&
                away.Tabs.Contains(awayTab) && window.SpaceRows.Contains(away),
                "Turning off Spaces returns to the profile's moved home and retains the parked tab row.");

            await CheckSwitcher(expectAway: false);

            var session = window.Capture();
            session.SpaceId = away.Id;
            reopened = app.RestoreOneWindowSessions([session], show: false);
            Check(reopened?.ActiveProfileSpace.Id == home.Id && reopened.SpaceRows[0].Id == away.Id && reopened.ActiveProfileSpace.IsProfileHome,
                "A session reopened with Spaces off starts in the home space and still retains its other spaces.");
            reopened!.CloseRequested();
            reopened = null;

            window.ShowSettingsCategory("Spaces & Pins");
            await Toggle(window, true);
            Check(prefs.UsesSpaces && window.ActiveProfileSpace == home &&
                VisualChildren(window).OfType<Button>().Any(button => button.IsVisible &&
                    AutomationProperties.GetName(button) == away.Name),
                "Turning Spaces back on restores its navigation without changing the foreground space.");
            await CheckSwitcher(expectAway: true);
            window.ChangeSpace(away, taking: awayTab);
            await WaitFor(window.GetPage(awayTab), "/space-toggle-away", token);
            Check(window.Active == awayTab, "The retained page is still available in its original space.");
        }
        finally
        {
            reopened?.CloseRequested();
            window.CloseRequested();
            (prefs.UsesSpaces, prefs.SettingsPage, prefs.ProfilesInOneWindow, prefs.SpaceButtons) = saved;
            app.PreferencesChanged();
        }

        async Task CheckSwitcher(bool expectAway)
        {
            Check(window.RunShortcut(Key.K, ModifierKeys.Control), "Ctrl+K opens the tab switcher.");
            await Idle(window, token);
            var editor = VisualChildren(window).OfType<TextBox>().Single(box =>
                AutomationProperties.GetAutomationId(box) == "AddressEditor");
            editor.Text = awayTab.Name!;
            await Idle(window, token);
            var otherSpaceOffer = VisualChildren(window).OfType<ListBoxItem>().Any(item =>
                AutomationProperties.GetName(item) == awayTab.Name &&
                AutomationProperties.GetHelpText(item) == Address.Pretty(awayTab.Url));
            Check(otherSpaceOffer == expectAway, "The switcher can offer parked tabs only while Spaces is enabled.");
            Check(window.RunShortcut(Key.Escape, ModifierKeys.None), "Escape dismisses the tab switcher.");
            await Idle(window, token);
        }

        async Task Toggle(BrowserWindow owner, bool enabled)
        {
            await Idle(owner, token);
            var choice = VisualChildren(owner).OfType<CheckBox>().Single(box =>
                box.IsVisible && AutomationProperties.GetName(box) == "Spaces");
            choice.IsChecked = enabled;
            choice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(owner, token);
        }
    }
}
