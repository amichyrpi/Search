using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseClosedProfiles(App app, CancellationToken token)
    {
        Check(app.IsTest, "Only use a disposable profile for the profile catalog fixture.");
        var prefs = app.Prefs;
        var saved = (prefs.SaveHistory, prefs.RestoreSession, prefs.UsesSpaces, prefs.ProfilesInOneWindow,
            prefs.SettingsPage, prefs.OneWindowProfileOrder);
        prefs.SaveHistory = prefs.RestoreSession = prefs.ProfilesInOneWindow = false;
        prefs.UsesSpaces = true;
        var host = app.OpenWindow(new WindowSession { Spaces = [new Workspace()] });
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var home = new Workspace { Profile = profile, Name = "My home", IsProfileHome = true };
        var away = new Workspace { Profile = profile, Name = "Travel", SeparateSignIns = true };
        var tab = new Tab { Name = "unsaved closed document" };
        away.Tabs.Add(tab);
        away.ActiveId = tab.Id;
        BrowserWindow? secondary = null;
        try
        {
            app.Library(profile).ProfileLabel = "Dormant";
            secondary = app.OpenWindow(new WindowSession { Spaces = [away, home], SpaceId = away.Id });
            await Idle(secondary, token);
            secondary.CloseRequested();
            app.SaveProfileLayouts();
            app.LoadProfileLayouts([]);
            Check(!app.LinkSpaces().Any(space => space.Profile == profile) &&
                app.ManagedProfileSpaces().Count(space => space.Profile == profile) == 2,
                "A closed profile remains available without exposing its spaces to routing.");
            host.ShowSettingsCategory("Spaces & Pins");
            await Idle(host, token);
            var open = VisualChildren(host).OfType<Button>().Single(button =>
                AutomationProperties.GetAutomationId(button) == "OpenProfile" + profile);
            Check(AutomationProperties.GetName(open) == "Open Dormant", "Settings retains the profile name.");
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            secondary = app.NextRegularWindow(profile);
            Check(secondary != null && secondary.ActiveProfileSpace.Id == away.Id &&
                secondary.ActiveProfileSpace.SeparateSignIns && secondary.SpaceRows.Last().Id == home.Id &&
                secondary.SpaceRows.SelectMany(space => space.Tabs).All(item => item.Id != tab.Id),
                "Opening from Settings restores space order and selection without reopening closed documents.");
            secondary!.CloseRequested();
            prefs.UsesSpaces = false;
            app.ActivateProfile(profile);
            secondary = app.NextRegularWindow(profile);
            Check(secondary?.ActiveProfileSpace.Id == home.Id, "Spaces off opens a dormant profile on its moved home.");
            secondary!.CloseRequested();
            await app.RemoveProfileAsync(host, profile, "Dormant", retry: false).WaitAsync(token);
            app.LoadProfileLayouts([]);
            Check(!app.ManagedProfileSpaces().Any(space => space.Profile == profile) &&
                new Store(app.DataPath).Read<List<StoredProfile>>("profiles", () => []).All(row => row.Profile != profile),
                "Deleting a closed profile purges its layout from the catalog.");
        }
        finally
        {
            if (secondary is { IsClosed: false }) secondary.CloseRequested();
            host.CloseRequested();
            (prefs.SaveHistory, prefs.RestoreSession, prefs.UsesSpaces, prefs.ProfilesInOneWindow,
                prefs.SettingsPage, prefs.OneWindowProfileOrder) = saved;
        }
    }
}
