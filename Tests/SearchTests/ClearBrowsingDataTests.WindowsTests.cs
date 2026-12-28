using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseClearBrowsingData(App app, CancellationToken token)
    {
        Check(app.IsTest, "History controls require a disposable profile.");
        var saved = (app.Prefs.SettingsPage, app.Prefs.SpacesSpreadPages);
        app.Prefs.SpacesSpreadPages = false;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        var visit = new Visit("Keep this visit", "https://history.invalid/", DateTimeOffset.UtcNow);
        window.Library.ImportHistory([visit]);
        bool Visible<T>(string name) where T : FrameworkElement => VisualChildren(window).OfType<T>()
            .Count(item => item.IsVisible && AutomationProperties.GetName(item) == name) == 1;
        async Task CheckHistory(bool clearing)
        {
            await Idle(window, token);
            Check(window.Active?.Url == Address.History && space.Tabs.Count(tab => tab.Url == Address.History) == 1,
                "The command brings one History tab forward.");
            Check(Visible<ComboBox>("Clear history time range") == clearing &&
                Visible<Button>("Confirm clear history") == clearing && Visible<Button>("Clear history") != clearing,
                "History shows the requested list or clearing controls.");
            Check(window.Library.History.Contains(visit), "Opening the clearing controls never deletes a visit.");
        }
        try
        {
            PresentTwinWindow(window);
            window.ShowSettingsCategory("Privacy");
            await Idle(window, token);
            Check(Visible<Button>("Export History…") && Visible<Button>("Clear History…"),
                "Privacy offers export and clear together.");
            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            var search = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");
            search.Text = "clear browsing data";
            await WaitForSettingsSearch(window, view, search.Text, token);
            Check(!space.Tabs.Any(tab => tab.Url == Address.History), "History starts closed.");
            Invoke(window, "Clear History…");
            await CheckHistory(true);
            var history = window.Active!;
            window.ShowClearHistory();
            await CheckHistory(true);
            Check(window.Active == history, "Repeated requests keep the original History page.");
            Invoke(window, "Back to history");
            await CheckHistory(false);
            Check(window.RunShortcut(Key.Delete, ModifierKeys.Control | ModifierKeys.Shift),
                "Ctrl+Shift+Delete invokes Clear Browsing Data.");
            await CheckHistory(true);
            window.ExecuteCommand("closeTab");
            await Idle(window, token);
            window.ExecuteCommand("history");
            await CheckHistory(false);
        }
        finally
        {
            window.CloseRequested();
            (app.Prefs.SettingsPage, app.Prefs.SpacesSpreadPages) = saved;
        }
    }
}
