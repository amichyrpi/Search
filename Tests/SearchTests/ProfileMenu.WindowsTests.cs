using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseProfilesMenu(App app, CancellationToken token)
    {
        Check(app.IsTest, "Profile ordering requires a disposable settings store.");
        var prefs = app.Prefs;
        var saved = (prefs.ProfilesInOneWindow, prefs.OneWindowProfileOrder, prefs.SettingsPage, prefs.UsesSpaces);
        var first = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var next = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var home = new Workspace { Profile = next.Profile, IsProfileHome = true };
        prefs.ProfilesInOneWindow = prefs.UsesSpaces = true;
        prefs.OneWindowProfileOrder = [first.Profile, next.Profile, "Default"];
        var host = app.OpenWindow(new WindowSession { Spaces = [first], SpaceId = first.Id });
        var other = app.OpenWindow(new WindowSession { Spaces = [next, home], SpaceId = next.Id });
        try
        {
            host.ShowSettingsCategory("General");
            await Idle(host, token);
            var tab = host.Active;
            var view = VisualChildren(host).OfType<WpfSettings>().Single();
            var search = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");
            search.Text = "dark";
            await WaitForSettingsSearch(host, view, search.Text, token);
            var menu = host.MakeProfilesMenu().Items.OfType<MenuItem>().ToArray();
            Check(menu[^2].Header is "New Profile…" && menu[^1].Header is "Manage Profiles…" &&
                menu.Any(item => Equals(item.Header, "Download folder for this profile…")),
                "The profile menu ends with New and Manage and keeps its download choices.");
            menu[^1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Idle(host, token);
            Check(host.Active == tab && tab?.Url == Address.Settings + Uri.EscapeDataString("Spaces & Pins") &&
                prefs.SettingsPage == "Spaces & Pins" && search.Text.Length == 0,
                "Manage Profiles reuses Settings, clears its prior search and records the Spaces & Pins page.");

            Button Order(string direction) => VisualChildren(view).OfType<Button>().Single(button =>
                AutomationProperties.GetAutomationId(button) == "ProfileOrder" + first.Profile + direction);
            Check(!Order("up").IsEnabled, "The first profile cannot move farther up.");
            Order("down").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(host, token);
            Check(app.OneWindowSpaces(host).Take(3).SequenceEqual([next, home, first]) && host.CurrentProfile == first.Profile,
                "A profile move updates merged navigation and retains the profile's internal order.");
            var store = new Store(app.DataPath);
            store.Write("profile-order-fixture", prefs);
            var restored = store.Read("profile-order-fixture", () => new Preferences());
            Check(restored.OneWindowProfileOrder.Take(2).SequenceEqual([next.Profile, first.Profile]),
                "The profile order survives the Windows settings store.");
            Order("up").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(host, token);
            Check(app.OneWindowSpaces(host).Take(3).SequenceEqual([first, next, home]),
                "Moving the same profile back restores the original navigation order.");
        }
        finally
        {
            if (!other.IsClosed) other.CloseRequested();
            if (!host.IsClosed) host.CloseRequested();
            (prefs.ProfilesInOneWindow, prefs.OneWindowProfileOrder, prefs.SettingsPage, prefs.UsesSpaces) = saved;
        }
    }
}
